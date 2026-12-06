using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetDash.Core;

namespace NetDash.UniFi;

/// <summary>
/// UniFi Network local APIs (X-API-KEY auth). Reads clients, history and schedules;
/// the only writes are the app's own temporary "pause" rules (see UniFiProvider.Pause.cs).
/// Unlike the local scan, this sees every VLAN on the network.
/// </summary>
public sealed partial class UniFiProvider : IRouterProvider, IDisposable
{
    private static readonly TimeSpan HistoryWindow = TimeSpan.FromDays(30);
    private static readonly TimeSpan HistoryCacheFor = TimeSpan.FromMinutes(15);

    private readonly HttpClient _http;
    private readonly string _root;
    private readonly string? _pinnedSha256;
    private string? _siteId, _siteName;
    private IReadOnlyList<KnownClient>? _history;
    private DateTimeOffset _historyFetched;

    /// <summary>Certificate fingerprint seen on the last connection; save it to pin future connections.</summary>
    public string? ObservedCertSha256 { get; private set; }

    public string DisplayName => "UniFi";
    public RouterCapabilities Capabilities =>
        RouterCapabilities.ListClients | RouterCapabilities.ClientHistory | RouterCapabilities.ReadSchedules
        | RouterCapabilities.PauseClient;

    private IReadOnlyList<RouterSchedule>? _schedules;
    private IReadOnlyList<ActivePause> _pauses = [];
    private string? _internalZoneId, _externalZoneId;
    private DateTimeOffset _schedulesFetched;
    private static readonly TimeSpan ScheduleCacheFor = TimeSpan.FromMinutes(5);

    public UniFiProvider(string host, string apiKey, string? pinnedCertSha256)
    {
        _pinnedSha256 = pinnedCertSha256;
        _root = $"https://{host.Trim().TrimEnd('/')}/";
        var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = ValidateCert };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri(_root + "proxy/network/integration/v1/"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        _http.DefaultRequestHeaders.Add("X-API-KEY", apiKey);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    // UniFi consoles ship a self-signed cert. Trust-on-first-use: accept and remember its
    // fingerprint the first time, then refuse anything else (protects the API key).
    private bool ValidateCert(HttpRequestMessage _, System.Security.Cryptography.X509Certificates.X509Certificate2? cert,
        System.Security.Cryptography.X509Certificates.X509Chain? __, SslPolicyErrors errors)
    {
        if (cert is null) return false;
        ObservedCertSha256 = cert.GetCertHashString(HashAlgorithmName.SHA256);
        if (errors == SslPolicyErrors.None) return true;
        return _pinnedSha256 is null || string.Equals(_pinnedSha256, ObservedCertSha256, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<RouterClient>> GetClientsAsync(CancellationToken ct = default)
    {
        _siteId ??= await GetDefaultSiteIdAsync(ct);
        var result = new List<RouterClient>();
        const int pageSize = 200;
        for (int offset = 0; ; offset += pageSize)
        {
            var page = await GetAsync<Page<ClientDto>>($"sites/{_siteId}/clients?offset={offset}&limit={pageSize}", ct);
            foreach (var c in page.Data)
            {
                if (string.IsNullOrEmpty(c.MacAddress)) continue;
                result.Add(new RouterClient(c.MacAddress, c.Name, c.IpAddress, MapType(c.Type), c.ConnectedAt));
            }
            if (page.Data.Count < pageSize || offset + page.Data.Count >= page.TotalCount) break;
        }
        return result;
    }

    private async Task<string> GetDefaultSiteIdAsync(CancellationToken ct)
    {
        var sites = await GetAsync<Page<SiteDto>>("sites", ct);
        var site = sites.Data.FirstOrDefault(s => s.InternalReference == "default") ?? sites.Data.FirstOrDefault()
            ?? throw new InvalidOperationException("No sites found on the console.");
        _siteName = site.InternalReference ?? "default";
        return site.Id;
    }

    /// <summary>
    /// Every client seen in the last 30 days (online or not), from the classic Network API
    /// (stat/alluser). The Integration API only lists currently connected clients.
    /// Cached for 15 minutes because history changes slowly.
    /// </summary>
    public async Task<IReadOnlyList<KnownClient>> GetKnownClientsAsync(CancellationToken ct = default)
    {
        if (_history is not null && DateTimeOffset.Now - _historyFetched < HistoryCacheFor) return _history;
        _siteId ??= await GetDefaultSiteIdAsync(ct);

        var hours = (int)HistoryWindow.TotalHours;
        using var doc = await GetAsync<JsonDocument>($"{_root}proxy/network/api/s/{_siteName}/stat/alluser?within={hours}", ct);
        var cutoff = DateTimeOffset.UtcNow - HistoryWindow;
        var list = new List<KnownClient>();
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in data.EnumerateArray())
            {
                if (Str(c, "mac") is not { } mac) continue;
                var lastSeen = Time(c, "last_seen");
                if (lastSeen is null || lastSeen < cutoff) continue; // in case "within" isn't honored
                var name = Str(c, "name") ?? (Str(c, "hostname") is { } h ? $"{h} {mac[^5..]}" : null); // matches UniFi's own style
                var conn = c.TryGetProperty("is_wired", out var w) && w.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? (w.GetBoolean() ? ConnectionKind.Wired : ConnectionKind.Wireless) : ConnectionKind.Unknown;
                list.Add(new KnownClient(mac, name, Str(c, "last_ip") ?? Str(c, "ip"), conn,
                    Time(c, "first_seen") ?? lastSeen.Value, lastSeen.Value));
            }
        }
        _history = list;
        _historyFetched = DateTimeOffset.Now;
        return list;

        static string? Str(JsonElement e, string p) =>
            e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
        static DateTimeOffset? Time(JsonElement e, string p) =>
            e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var secs) && secs > 0
                ? DateTimeOffset.FromUnixTimeSeconds(secs) : null;
    }

    /// <summary>
    /// User-created, time-based firewall policies (zone-based firewall, v2 API). Read-only.
    /// Zone and network ids are translated to names so rules can be described in plain English.
    /// </summary>
    public async Task<IReadOnlyList<RouterSchedule>> GetSchedulesAsync(CancellationToken ct = default)
    {
        if (_schedules is not null && DateTimeOffset.Now - _schedulesFetched < ScheduleCacheFor) return _schedules;
        _siteId ??= await GetDefaultSiteIdAsync(ct);
        var v2 = $"{_root}proxy/network/v2/api/site/{_siteName}/";

        using var policies = await GetAsync<JsonDocument>(v2 + "firewall-policies", ct);
        using var zones = await GetAsync<JsonDocument>(v2 + "firewall/zone", ct);
        using var networks = await GetAsync<JsonDocument>($"{_root}proxy/network/api/s/{_siteName}/rest/networkconf", ct);

        var zoneById = new Dictionary<string, (string Name, string? Key)>();
        foreach (var z in Items(zones.RootElement))
        {
            var info = (Str(z, "name") ?? "zone", Str(z, "zone_key"));
            foreach (var idProp in new[] { "_id", "external_id" })
                if (Str(z, idProp) is { } id) zoneById[id] = info;
            // Policies reference zones by internal _id; remember the two a pause rule needs.
            if (info.Item2 == "internal") _internalZoneId = Str(z, "_id");
            if (info.Item2 == "external") _externalZoneId = Str(z, "_id");
        }
        var networkName = Items(networks.RootElement)
            .Where(n => Str(n, "_id") is not null)
            .ToDictionary(n => Str(n, "_id")!, n => Str(n, "name") ?? "network");

        var list = new List<RouterSchedule>();
        var pauses = new List<ActivePause>();
        var scheduleTargets = new Dictionary<string, (JsonElement, JsonElement)>();
        foreach (var p in Items(policies.RootElement))
        {
            if (Bool(p, "predefined")) continue;
            if (TryParsePause(p) is { } pause) { pauses.Add(pause); continue; } // shown separately, not as a schedule
            if (!p.TryGetProperty("schedule", out var sch) || Str(sch, "mode") is not { } mode || mode == "ALWAYS") continue;

            p.TryGetProperty("source", out var src);
            p.TryGetProperty("destination", out var dst);
            var srcZone = Str(src, "zone_id") is { } sz && zoneById.TryGetValue(sz, out var szi) ? szi.Name : null;
            var policyId = Str(p, "_id") ?? Str(p, "id") ?? Guid.NewGuid().ToString();
            // Keep the exact source/destination so "start early"/"end later" rules target the same things.
            if (src.ValueKind == JsonValueKind.Object && dst.ValueKind == JsonValueKind.Object)
                scheduleTargets[policyId] = (src.Clone(), dst.Clone());

            list.Add(new RouterSchedule
            {
                Id = policyId,
                Name = Str(p, "name") ?? "Unnamed rule",
                Enabled = Bool(p, "enabled"),
                Blocks = Str(p, "action") is not "ALLOW",
                SourceNetworks = Strings(src, "network_ids").Select(id => networkName.GetValueOrDefault(id, "Unknown")).ToList(),
                SourceMacs = Strings(src, "client_macs"),
                SourceIps = Strings(src, "ips"),
                SourceZone = srcZone,
                Destination = DescribeDestination(dst, zoneById),
                Kind = mode switch
                {
                    "EVERY_WEEK" or "EVERY_DAY" => ScheduleKind.Weekly,
                    "ONE_TIME_ONLY" => ScheduleKind.OneTime,
                    _ => ScheduleKind.Unsupported,
                },
                Days = mode == "EVERY_DAY" ? Enum.GetValues<DayOfWeek>().ToHashSet() : Strings(sch, "repeat_on_days").Select(ParseDay).OfType<DayOfWeek>().ToHashSet(),
                AllDay = Bool(sch, "time_all_day"),
                Start = ParseTime(Str(sch, "time_range_start")),
                End = ParseTime(Str(sch, "time_range_end")),
                DateStart = DateOnly.TryParse(Str(sch, "date_start"), out var ds) ? ds : null,
                DateEnd = DateOnly.TryParse(Str(sch, "date_end"), out var de) ? de : null,
            });
        }
        _schedules = list;
        _pauses = pauses;
        _scheduleTargets = scheduleTargets;
        _schedulesFetched = DateTimeOffset.Now;
        return list;

        static string DescribeDestination(JsonElement d, Dictionary<string, (string Name, string? Key)> zones)
        {
            var zone = Str(d, "zone_id") is { } id && zones.TryGetValue(id, out var z) ? z : ("another zone", null);
            string what = Str(d, "matching_target") switch
            {
                "IP" => string.Join(", ", Strings(d, "ips")),
                "REGION" => "some countries",
                _ => zone.Key == "external" ? "the internet" : $"the {zone.Name} zone",
            };
            return Str(d, "port") is { } port ? $"{what} (ports {port})" : what;
        }
        static DayOfWeek? ParseDay(string s) => s.ToLowerInvariant() switch
        {
            "mon" => DayOfWeek.Monday, "tue" => DayOfWeek.Tuesday, "wed" => DayOfWeek.Wednesday, "thu" => DayOfWeek.Thursday,
            "fri" => DayOfWeek.Friday, "sat" => DayOfWeek.Saturday, "sun" => DayOfWeek.Sunday, _ => null,
        };
        static TimeOnly ParseTime(string? s) => TimeOnly.TryParse(s, out var t) ? t : default;
    }

    // v2 endpoints return a bare array; the classic API wraps results in {"data": [...]}.
    private static IEnumerable<JsonElement> Items(JsonElement root) =>
        root.ValueKind == JsonValueKind.Array ? root.EnumerateArray()
        : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array ? d.EnumerateArray()
        : [];
    private static string? Str(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
    private static bool Bool(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.True;
    private static List<string> Strings(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : [];

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try { resp = await _http.GetAsync(path, ct); }
        catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
        {
            throw new InvalidOperationException("Console certificate changed since first connect. If you replaced or reset the console, re-enter it in Settings.");
        }
        catch (HttpRequestException ex) { throw new InvalidOperationException($"Can't reach console ({ex.Message})"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new InvalidOperationException("Console didn't respond (timeout)"); }

        using (resp)
        {
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException("API key rejected. Keys must be created on the console itself, not at unifi.ui.com.");
            if (resp.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException("Not found on the console. UniFi Network may need an update.");
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadFromJsonAsync<T>(ct) ?? throw new InvalidOperationException("Empty response from console");
        }
    }

    private static ConnectionKind MapType(string? t) => t?.ToUpperInvariant() switch
    {
        "WIRED" => ConnectionKind.Wired,
        "WIRELESS" => ConnectionKind.Wireless,
        "VPN" => ConnectionKind.Vpn,
        _ => ConnectionKind.Unknown,
    };

    public void Dispose() => _http.Dispose();

    private sealed class Page<T>
    {
        [JsonPropertyName("totalCount")] public int TotalCount { get; set; }
        [JsonPropertyName("data")] public List<T> Data { get; set; } = [];
    }

    private sealed class SiteDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("internalReference")] public string? InternalReference { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
    }

    private sealed class ClientDto
    {
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("ipAddress")] public string? IpAddress { get; set; }
        [JsonPropertyName("macAddress")] public string? MacAddress { get; set; }
        [JsonPropertyName("connectedAt")] public DateTimeOffset? ConnectedAt { get; set; }
    }
}

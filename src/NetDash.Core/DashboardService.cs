using System.Diagnostics;

namespace NetDash.Core;

/// <summary>
/// One refresh = local scan + router plugin (if configured), merged by MAC,
/// compared against remembered devices to flag new arrivals.
/// </summary>
public sealed class DashboardService
{
    private readonly NetworkScanner _scanner = new();
    private readonly DeviceStore _store;
    private OuiDatabase _oui = OuiDatabase.Empty;

    public IRouterProvider? Router { get; set; }

    public DashboardService(DeviceStore store) => _store = store;

    public async Task InitializeAsync(CancellationToken ct = default) => _oui = await OuiDatabase.LoadAsync(ct);

    public int VendorCount => _oui.Count;

    public async Task<RefreshResult> RefreshAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var now = DateTimeOffset.Now;
        bool firstRun = _store.Devices.Count == 0;
        // Stores from before this field existed: monitoring began with the earliest device the app recorded.
        _store.MonitoringSince ??= firstRun ? now : _store.Devices.Values.Min(k => k.FirstSeen);
        var monitoringSince = _store.MonitoringSince.Value;

        var scanTask = _scanner.ScanAsync(ct);
        var routerTask = FetchRouterAsync(ct);
        await Task.WhenAll(scanTask, routerTask);
        var scan = scanTask.Result;
        var (routerClients, routerStatus, routerOk) = routerTask.Result;

        IReadOnlyList<KnownClient> history = [];
        if (routerOk && Router is not null && Router.Capabilities.HasFlag(RouterCapabilities.ClientHistory))
        {
            try { history = await Router.GetKnownClientsAsync(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { routerStatus += $" (device history unavailable: {ex.Message})"; }
        }

        IReadOnlyList<RouterSchedule> schedules = [];
        string? scheduleError = null;
        if (routerOk && Router is not null && Router.Capabilities.HasFlag(RouterCapabilities.ReadSchedules))
        {
            try { schedules = await Router.GetSchedulesAsync(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { scheduleError = ex.Message; }
        }

        IReadOnlyList<ActivePause> pauses = [];
        if (routerOk && Router is not null && Router.Capabilities.HasFlag(RouterCapabilities.PauseClient) && scheduleError is null)
        {
            try { pauses = await Router.GetPausesAsync(ct); } // also cleans up expired pauses
            catch (Exception ex) when (!ct.IsCancellationRequested) { scheduleError = ex.Message; }
        }

        var devices = new Dictionary<string, DeviceInfo>();
        DeviceInfo Row(string mac) => devices.TryGetValue(mac, out var d) ? d
            : devices[mac] = new DeviceInfo { Mac = mac, IsOnline = true };

        foreach (var c in routerClients)
        {
            if (MacAddress.Normalize(c.Mac) is not { } mac) continue;
            var d = Row(mac);
            d.SeenByRouter = true;
            d.RouterName = string.IsNullOrWhiteSpace(c.Name) ? null : c.Name;
            d.IpAddress = c.IpAddress;
            d.Connection = c.Connection;
        }

        var gateways = NetworkScanner.GetGatewayIps();
        foreach (var hit in scan)
        {
            var d = Row(hit.Mac);
            d.SeenByScan = true;
            d.IsThisPc = hit.IsThisPc;
            d.IsGateway = gateways.Contains(hit.IpAddress);
            d.IpAddress ??= hit.IpAddress;
        }

        // Reverse-DNS only for devices the router didn't already name.
        await Task.WhenAll(devices.Values
            .Where(d => d.RouterName is null && d.IpAddress is not null)
            .Select(async d => d.HostName = await NetworkScanner.TryResolveHostNameAsync(d.IpAddress!, TimeSpan.FromSeconds(1.5))));

        foreach (var d in devices.Values)
        {
            d.Vendor = d.IsRandomizedMac ? null : _oui.Lookup(d.Mac);
            if (!_store.Devices.TryGetValue(d.Mac, out var known))
            {
                // First launch establishes the baseline, so the user isn't greeted by 40 "new" devices.
                known = new DeviceStore.KnownDevice { FirstSeen = now, Acknowledged = firstRun || d.IsThisPc || d.IsGateway };
                _store.Devices[d.Mac] = known;
            }
            known.LastSeen = now;
            known.LastIp = d.IpAddress;
            known.LastName = d.RouterName ?? d.HostName ?? known.LastName;
            if (d.RouterName is not null) known.LastRouterName = d.RouterName;
            known.Vendor = d.Vendor ?? known.Vendor;
            if (d.Connection != ConnectionKind.Unknown) known.Connection = d.Connection;
            Apply(d, known);
        }

        // Router history: devices seen while the app wasn't running, and how long the router has
        // known each one. Anything the router saw before monitoring began isn't "new".
        foreach (var h in history)
        {
            if (MacAddress.Normalize(h.Mac) is not { } mac) continue;
            bool online = devices.TryGetValue(mac, out var d);
            if (!_store.Devices.TryGetValue(mac, out var k))
            {
                k = new DeviceStore.KnownDevice { FirstSeen = h.FirstSeen, LastSeen = h.LastSeen };
                _store.Devices[mac] = k;
            }
            if (!online && h.LastSeen > k.LastSeen) k.LastSeen = h.LastSeen;
            if (h.FirstSeen < k.FirstSeen) k.FirstSeen = h.FirstSeen; // router has known it longer than the app
            if (k.FirstSeen < monitoringSince) k.Acknowledged = true;
            if (h.Name is not null) { k.LastRouterName ??= h.Name; k.LastName ??= h.Name; }
            k.LastIp ??= h.LastIp;
            if (k.Connection == ConnectionKind.Unknown) k.Connection = h.Connection;
            if (online) Apply(d!, k);
        }
        if (history.Count > 0) routerStatus += $", {history.Count} remembered (last 30 days)";

        // Remembered devices not seen this round are shown as offline.
        foreach (var (mac, known) in _store.Devices)
        {
            if (devices.ContainsKey(mac)) continue;
            var d = new DeviceInfo
            {
                Mac = mac, IsOnline = false, IpAddress = known.LastIp, RouterName = known.LastName,
                Vendor = known.Vendor, Connection = known.Connection,
            };
            Apply(d, known);
            devices[mac] = d;
        }

        foreach (var p in pauses)
            if (MacAddress.Normalize(p.Mac) is { } pm && devices.TryGetValue(pm, out var pd)) pd.Pause = p;

        _store.Save();
        var ordered = devices.Values
            .OrderByDescending(d => d.IsNew).ThenByDescending(d => d.IsGateway).ThenByDescending(d => d.IsOnline)
            .ThenBy(d => d.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        var subnets = NetworkScanner.GetLocalSubnets().Select(s => s.ToString()).ToList();
        return new RefreshResult(ordered, subnets, routerStatus, routerOk, sw.Elapsed, schedules, scheduleError, pauses);
    }

    private static void Apply(DeviceInfo d, DeviceStore.KnownDevice known)
    {
        d.CustomName = known.CustomName;
        d.IsWatched = known.Watch;
        d.FirstSeen = known.FirstSeen;
        d.LastSeen = known.LastSeen;
        d.IsNew = !known.Acknowledged;
        d.DisplayName = known.CustomName ?? (d.IsGateway ? "Your router" : null)
            ?? d.RouterName ?? known.LastRouterName ?? d.HostName
            ?? (d.IsThisPc ? "This PC" : null)
            ?? (d.Vendor is not null ? $"{d.Vendor} device" : null)
            ?? (d.IsRandomizedMac ? "Phone/tablet (private address)" : "Unknown device");
    }

    /// <summary>Sets (or clears, if blank) a custom name and updates the row's display name in place.</summary>
    public void Rename(DeviceInfo d, string? name)
    {
        if (!_store.Devices.TryGetValue(d.Mac, out var k)) return;
        k.CustomName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        _store.Save();
        Apply(d, k);
    }

    public bool CanPause => Router?.Capabilities.HasFlag(RouterCapabilities.PauseClient) == true;

    public Task PauseAsync(DeviceInfo d, DateTime until, CancellationToken ct = default) =>
        Router?.PauseClientAsync(d.Mac, d.DisplayName, until, ct) ?? throw new InvalidOperationException("No router connected.");

    public Task ExtendAsync(RouterSchedule s, ScheduleChanges.Choice c, CancellationToken ct = default) =>
        Router?.ExtendScheduleAsync(s, c.Kind, c.Start, c.Until, ct) ?? throw new InvalidOperationException("No router connected.");

    public Task ResumeAsync(ActivePause p, CancellationToken ct = default) =>
        Router?.ResumeAsync(p, ct) ?? throw new InvalidOperationException("No router connected.");

    public void SetWatched(DeviceInfo d, bool watch)
    {
        if (!_store.Devices.TryGetValue(d.Mac, out var k)) return;
        k.Watch = d.IsWatched = watch;
        _store.Save();
    }

    public void Acknowledge(IEnumerable<string> macs)
    {
        foreach (var mac in macs)
            if (_store.Devices.TryGetValue(mac, out var k)) k.Acknowledged = true;
        _store.Save();
    }

    private async Task<(IReadOnlyList<RouterClient>, string, bool)> FetchRouterAsync(CancellationToken ct)
    {
        if (Router is null) return ([], "No router connected (local scan only)", false);
        try
        {
            var clients = await Router.GetClientsAsync(ct);
            return (clients, $"{Router.DisplayName}: connected, {clients.Count} clients", true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return ([], $"{Router.DisplayName}: {ex.Message}", false);
        }
    }
}

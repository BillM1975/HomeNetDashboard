using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetDash.Core;

namespace NetDash.UniFi;

/// <summary>
/// Temporary rules: "pause internet" for a device, and one-off changes to a schedule. Each is
/// its own firewall policy with a start and end time; the user's existing rules (like BedTime)
/// are never edited. The router enforces the end time itself, so a temporary rule ends on time
/// even if this PC is off.
///
/// Stricter changes (pause, start early, end later) are BLOCK rules. Easing changes (start
/// later, end early, skip tonight) are ALLOW rules, which only work if the router checks them
/// before the schedule. UniFi checks rules in order, and new rules go last, so after creating
/// an ALLOW rule the app moves it to just above its schedule, and moves the schedule below any
/// other blocking rules next to it (Block-then-Block order doesn't matter, so this changes
/// nothing else). Net effect: an exception lifts only that schedule; device pauses and the
/// other blocking rules near it still apply. If the router doesn't confirm the new order, the
/// ALLOW rule is deleted again: failing closed, the schedule stays in force.
///
/// Schedules use the same weekly format as the user's existing rules (one day only), because
/// that format is known to work on this console. Consequence: a temporary rule that's never
/// cleaned up would fire again at the same time next week, so the app deletes expired ones on
/// every refresh. Temporary rules are tagged in their description so the app only ever
/// deletes rules it created.
/// </summary>
public sealed partial class UniFiProvider
{
    private const string TempMarker = "[netdash-pause]";
    private static readonly Regex TempInfo = new(
        @"kind=(?<kind>\S+) start=(?<start>\S+) until=(?<until>\S+) target=(?<target>\S+) label=(?<label>.*?) \|", RegexOptions.Compiled);

    private Dictionary<string, (JsonElement Source, JsonElement Destination)> _scheduleTargets = new();

    private static ActivePause? TryParsePause(JsonElement policy)
    {
        if (Str(policy, "description") is not { } desc || !desc.StartsWith(TempMarker)) return null;
        var m = TempInfo.Match(desc);
        if (!m.Success || !Enum.TryParse<TempRuleKind>(m.Groups["kind"].Value, out var kind)
            || !DateTime.TryParse(m.Groups["start"].Value, out var start) || !DateTime.TryParse(m.Groups["until"].Value, out var until))
            return null;
        var id = PolicyId(policy);
        return id is null ? null : new ActivePause(id, kind, m.Groups["target"].Value, m.Groups["label"].Value, start, until);
    }

    private static string? PolicyId(JsonElement p) => Str(p, "_id") ?? Str(p, "id");

    public async Task<IReadOnlyList<ActivePause>> GetPausesAsync(CancellationToken ct = default)
    {
        await GetSchedulesAsync(ct); // refreshes _pauses when the cache is stale
        var now = DateTime.Now;
        var expired = _pauses.Where(p => p.Until <= now).ToList();
        foreach (var p in expired)
        {
            try { await DeletePolicyAsync(p.Id, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* try again next refresh */ }
        }
        if (expired.Count > 0) _pauses = _pauses.Except(expired).ToList();
        return _pauses;
    }

    public async Task PauseClientAsync(string mac, string deviceName, DateTime until, CancellationToken ct = default)
    {
        var now = DateTime.Now;
        var start = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);
        _schedules = null; // fresh read: need current zone ids and existing temporary rules
        await GetSchedulesAsync(ct);
        if (_internalZoneId is null || _externalZoneId is null)
            throw new InvalidOperationException("Couldn't find the router's Internal and External firewall zones.");

        var source = new Dictionary<string, object?>
        {
            ["zone_id"] = _internalZoneId,
            ["matching_target"] = "CLIENT",
            ["matching_target_type"] = "SPECIFIC",
            ["port_matching_type"] = "ANY",
            ["client_macs"] = new[] { mac },
        };
        var destination = new Dictionary<string, object?>
        {
            ["zone_id"] = _externalZoneId,
            ["matching_target"] = "ANY",
            ["port_matching_type"] = "ANY",
        };
        await CreateTempRuleAsync(TempRuleKind.Pause, mac, deviceName, $"Paused: {deviceName} until {until:h:mm tt}",
            start, until, source, destination, ct);
        await OrderAfterBlockAsync(ct);
    }

    /// <summary>A new blocking rule lands last; if a schedule exception exists, move the block ahead of it.</summary>
    private async Task OrderAfterBlockAsync(CancellationToken ct)
    {
        try { await KeepBlocksAheadOfExceptionsAsync(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("The rule was added, but the router didn't accept the rule order, so it may not " +
                $"apply while a schedule is skipped or shortened. ({ex.Message})");
        }
    }

    public async Task ExtendScheduleAsync(RouterSchedule schedule, TempRuleKind kind, DateTime start, DateTime until, CancellationToken ct = default)
    {
        if (kind == TempRuleKind.Pause) throw new ArgumentException("Use PauseClientAsync for device pauses.");
        _schedules = null;
        await GetSchedulesAsync(ct);
        if (!_scheduleTargets.TryGetValue(schedule.Id, out var targets))
            throw new InvalidOperationException($"Couldn't find \"{schedule.Name}\" on the router anymore.");

        var name = kind switch
        {
            TempRuleKind.StartEarly => $"{schedule.Name}: early start at {start:h:mm tt}",
            TempRuleKind.EndLate => $"{schedule.Name}: extended until {until:h:mm tt}",
            TempRuleKind.StartLate => $"{schedule.Name}: off until {until:h:mm tt}",
            TempRuleKind.EndEarly => $"{schedule.Name}: ends early at {start:h:mm tt}",
            TempRuleKind.SkipTonight => $"{schedule.Name}: skipped {start:h:mm tt}-{until:h:mm tt}",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var description = await CreateTempRuleAsync(kind, schedule.Id, schedule.Name, name, start, until,
            WithoutNulls(targets.Source), WithoutNulls(targets.Destination), ct);

        if (!kind.IsException())
        {
            await OrderAfterBlockAsync(ct);
            return;
        }
        try
        {
            await KeepBlocksAheadOfExceptionsAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Fail closed: without the right order the exception might not work (or might
            // bypass something it shouldn't), so take it back out.
            try { await DeleteByDescriptionAsync(description, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* reported below */ }
            _schedules = null;
            throw new InvalidOperationException(
                $"The router didn't accept the rule order needed for this change, so it was undone and {schedule.Name} is unchanged. ({ex.Message})");
        }
    }

    /// <returns>The new rule's description (unique: it contains the kind, times and target).</returns>
    private async Task<string> CreateTempRuleAsync(TempRuleKind kind, string target, string label, string name,
        DateTime start, DateTime until, object source, object destination, CancellationToken ct)
    {
        start = new DateTime(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0);
        var now = DateTime.Now;
        if (until <= now.AddMinutes(1) || until <= start) throw new ArgumentException("The end time must be later than the start, and in the future.");
        if (start < now.AddMinutes(-1).AddSeconds(-now.Second)) throw new ArgumentException("The start time is in the past.");
        if (until - start >= TimeSpan.FromHours(23)) throw new ArgumentException("Temporary rules can last up to 23 hours.");

        // One rule per device (pause) or per schedule+kind, and no contradicting changes: replace rather than stack.
        var replaces = kind.Replaces().ToHashSet();
        foreach (var old in _pauses.Where(p => replaces.Contains(p.Kind) && string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase)).ToList())
            await DeletePolicyAsync(old.Id, ct);

        bool allow = kind.IsException();
        var description = $"{TempMarker} kind={kind} start={start:yyyy-MM-ddTHH:mm} until={until:yyyy-MM-ddTHH:mm} target={target} label={label} | " +
                          "Temporary rule from Home Network Dashboard. It deletes itself after it ends; safe to delete by hand.";
        var body = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["description"] = description,
            ["action"] = allow ? "ALLOW" : "BLOCK",
            ["enabled"] = true,
            ["protocol"] = "all",
            ["ip_version"] = "BOTH",
            ["connection_state_type"] = "ALL",
            ["connection_states"] = Array.Empty<string>(),
            // Must be false: the router rejects true for BLOCK rules, and for ALLOW rules too
            // (api.err.FirewallPolicyCreateRespondTrafficPolicyNotAllowed). Replies to allowed
            // outbound traffic get back in anyway via the router's built-in return-traffic handling.
            ["create_allow_respond"] = false,
            ["source"] = source,
            ["destination"] = destination,
            ["schedule"] = new Dictionary<string, object?>
            {
                ["mode"] = "EVERY_WEEK",
                ["time_all_day"] = false,
                ["time_range_start"] = start.ToString("HH:mm"),
                ["time_range_end"] = until.ToString("HH:mm"),
                ["repeat_on_days"] = new[] { DayToken(start.DayOfWeek) },
            },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, V2Url("firewall-policies")) { Content = JsonContent.Create(body) };
        await SendWriteAsync(req, ct);
        _schedules = null; // show the new rule on the next refresh
        return description;
    }

    // ---- Rule order ----

    private sealed record PolicyRef(string Id, string Action, bool Predefined, long Index, string? SrcZone, string? DstZone, string? ExceptionFor);

    private async Task<List<PolicyRef>> ReadPolicyOrderAsync(CancellationToken ct)
    {
        using var doc = await GetAsync<JsonDocument>(V2Url("firewall-policies"), ct);
        var list = new List<PolicyRef>();
        foreach (var p in Items(doc.RootElement))
        {
            if (PolicyId(p) is not { } id) continue;
            p.TryGetProperty("source", out var src);
            p.TryGetProperty("destination", out var dst);
            long index = p.TryGetProperty("index", out var ix) && ix.TryGetInt64(out var v) ? v : long.MaxValue;
            var temp = TryParsePause(p);
            list.Add(new PolicyRef(id, Str(p, "action") ?? "", Bool(p, "predefined"), index, Str(src, "zone_id"), Str(dst, "zone_id"),
                temp is { } t && t.Kind.IsException() ? t.Target : null));
        }
        return list;
    }

    /// <summary>
    /// Makes sure every exception (ALLOW) rule from this app sits directly above its schedule,
    /// with all blocking rules adjacent to that schedule ahead of it. No-op if there are no
    /// exceptions or the order is already right. Throws if the router won't take the new order.
    /// </summary>
    private async Task KeepBlocksAheadOfExceptionsAsync(CancellationToken ct)
    {
        var all = await ReadPolicyOrderAsync(ct);
        foreach (var pair in all.Where(p => p.ExceptionFor is not null).Select(p => (p.SrcZone, p.DstZone)).Distinct().ToList())
        {
            var inPair = all.Where(p => p.SrcZone == pair.SrcZone && p.DstZone == pair.DstZone).ToList();
            var firstPredefined = inPair.Where(p => p.Predefined).Select(p => p.Index).DefaultIfEmpty(long.MaxValue).Min();
            var custom = inPair.Where(p => !p.Predefined).OrderBy(p => p.Index).ToList();
            var before = custom.Where(p => p.Index < firstPredefined).ToList();
            var after = custom.Where(p => p.Index >= firstPredefined).ToList();
            if (after.Any(p => p.ExceptionFor is not null))
                throw new InvalidOperationException("A temporary rule ended up below the router's built-in rules.");

            var desired = Arrange(before);
            if (desired.Select(p => p.Id).SequenceEqual(before.Select(p => p.Id))) continue;

            var body = new Dictionary<string, object?>
            {
                ["source_zone_id"] = pair.SrcZone,
                ["destination_zone_id"] = pair.DstZone,
                ["before_predefined_ids"] = desired.Select(p => p.Id).ToArray(),
                ["after_predefined_ids"] = after.Select(p => p.Id).ToArray(),
            };
            using var req = new HttpRequestMessage(HttpMethod.Put, V2Url("firewall-policies/batch-reorder")) { Content = JsonContent.Create(body) };
            await SendWriteAsync(req, ct);

            // Trust, but verify: read the order back.
            var check = (await ReadPolicyOrderAsync(ct))
                .Where(p => !p.Predefined && p.SrcZone == pair.SrcZone && p.DstZone == pair.DstZone && p.Index < firstPredefined)
                .OrderBy(p => p.Index).Select(p => p.Id).ToList();
            if (!check.SequenceEqual(desired.Select(p => p.Id)))
                throw new InvalidOperationException("The router reported a different rule order than requested.");
        }
        _schedules = null;
    }

    /// <summary>
    /// Pure ordering logic. For each schedule with exceptions: take the run of consecutive
    /// blocking rules that contains it, move the schedule to the end of that run, and put its
    /// exceptions immediately before it. Other rules keep their relative order.
    /// </summary>
    private static List<PolicyRef> Arrange(List<PolicyRef> rules)
    {
        var exceptions = rules.Where(p => p.ExceptionFor is not null).ToList();
        var rest = rules.Where(p => p.ExceptionFor is null).ToList();
        foreach (var group in exceptions.GroupBy(p => p.ExceptionFor!))
        {
            int si = rest.FindIndex(p => p.Id == group.Key);
            if (si < 0) { rest.AddRange(group); continue; } // schedule gone: lowest priority; cleanup deletes it when it ends
            int end = si;
            while (end + 1 < rest.Count && IsBlocking(rest[end + 1])) end++;
            var schedule = rest[si];
            rest.RemoveAt(si);
            rest.InsertRange(end, group.Append(schedule)); // `end` now points just past the rest of the run
        }
        return rest;

        static bool IsBlocking(PolicyRef p) => p.Action is "BLOCK" or "REJECT";
    }

    private async Task DeleteByDescriptionAsync(string description, CancellationToken ct)
    {
        using var doc = await GetAsync<JsonDocument>(V2Url("firewall-policies"), ct);
        var ids = Items(doc.RootElement).Where(p => Str(p, "description") == description).Select(PolicyId).OfType<string>().ToList();
        foreach (var id in ids) await DeletePolicyAsync(id, ct);
    }

    // Copied match targets carry explicit nulls; send only the fields that are set.
    private static Dictionary<string, JsonElement> WithoutNulls(JsonElement obj) =>
        obj.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).ToDictionary(p => p.Name, p => p.Value.Clone());

    public async Task ResumeAsync(ActivePause pause, CancellationToken ct = default)
    {
        await DeletePolicyAsync(pause.Id, ct);
        _schedules = null;
    }

    private async Task DeletePolicyAsync(string id, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, V2Url($"firewall-policies/{Uri.EscapeDataString(id)}"));
        await SendWriteAsync(req, ct, notFoundIsOk: true);
    }

    private string V2Url(string path) => $"{_root}proxy/network/v2/api/site/{_siteName ?? "default"}/{path}";

    private async Task SendWriteAsync(HttpRequestMessage req, CancellationToken ct, bool notFoundIsOk = false)
    {
        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req, ct); }
        catch (HttpRequestException ex) { throw new InvalidOperationException($"Can't reach the router ({ex.Message})"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new InvalidOperationException("The router didn't respond (timeout)"); }

        using (resp)
        {
            if (resp.IsSuccessStatusCode || (notFoundIsOk && resp.StatusCode == HttpStatusCode.NotFound)) return;
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException("The API key isn't allowed to change router settings.");
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (text.Length > 300) text = text[..300] + "…";
            throw new InvalidOperationException($"The router refused the change ({(int)resp.StatusCode}): {text}");
        }
    }

    private static string DayToken(DayOfWeek d) => d.ToString()[..3].ToLowerInvariant(); // "wed"

    /// <summary>Test hook for the ordering logic: (id, action, exceptionFor) in router order → new order of ids.</summary>
    public static IReadOnlyList<string> ArrangeForTest(IEnumerable<(string Id, string Action, string? ExceptionFor)> rules) =>
        Arrange(rules.Select((r, i) => new PolicyRef(r.Id, r.Action, false, i, "in", "out", r.ExceptionFor)).ToList()).Select(p => p.Id).ToList();
}

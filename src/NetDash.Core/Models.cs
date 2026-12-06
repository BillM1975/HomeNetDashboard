namespace NetDash.Core;

public enum ConnectionKind { Unknown, Wired, Wireless, Vpn }

/// <summary>What a router plugin can do. v1 plugins only list clients; pausing etc. comes later.</summary>
[Flags]
public enum RouterCapabilities
{
    None = 0,
    ListClients = 1,
    PauseClient = 2,
    BandwidthLimits = 4,
    ClientHistory = 8,
    ReadSchedules = 16,
}

/// <summary>A device the router remembers, whether or not it's connected now.</summary>
public sealed record KnownClient(
    string Mac,
    string? Name,
    string? LastIp,
    ConnectionKind Connection,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen);

/// <summary>A device as reported by a router plugin.</summary>
public sealed record RouterClient(
    string Mac,
    string? Name,
    string? IpAddress,
    ConnectionKind Connection,
    DateTimeOffset? ConnectedAt);

/// <summary>
/// One implementation per router brand (UniFi, OpenWrt, ...). The dashboard works
/// without any provider (local scan only); a provider adds whole-network visibility.
/// </summary>
public interface IRouterProvider
{
    string DisplayName { get; }
    RouterCapabilities Capabilities { get; }
    Task<IReadOnlyList<RouterClient>> GetClientsAsync(CancellationToken ct = default);

    /// <summary>
    /// Devices the router has seen recently, including ones that are offline now. Lets the app
    /// show offline devices from day one. Optional: routers without history return nothing.
    /// </summary>
    Task<IReadOnlyList<KnownClient>> GetKnownClientsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<KnownClient>>([]);

    /// <summary>Time-based rules on the router (bedtimes etc.). Optional; read-only.</summary>
    Task<IReadOnlyList<RouterSchedule>> GetSchedulesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RouterSchedule>>([]);

    // ---- Pausing (requires RouterCapabilities.PauseClient) ----

    /// <summary>Pauses made by this app that still exist on the router (expired ones are cleaned up).</summary>
    Task<IReadOnlyList<ActivePause>> GetPausesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ActivePause>>([]);

    /// <summary>Blocks one device's internet until <paramref name="until"/> (enforced by the router).</summary>
    Task PauseClientAsync(string mac, string deviceName, DateTime until, CancellationToken ct = default) =>
        throw new NotSupportedException("This router doesn't support pausing.");

    /// <summary>Removes a temporary rule (pause or schedule extension) made by this app.</summary>
    Task ResumeAsync(ActivePause pause, CancellationToken ct = default) =>
        throw new NotSupportedException("This router doesn't support pausing.");

    /// <summary>
    /// Adds a temporary rule with the same targets as <paramref name="schedule"/>, from
    /// <paramref name="start"/> to <paramref name="until"/> (start it early / end it later).
    /// The schedule itself is not modified.
    /// </summary>
    Task ExtendScheduleAsync(RouterSchedule schedule, TempRuleKind kind, DateTime start, DateTime until, CancellationToken ct = default) =>
        throw new NotSupportedException("This router doesn't support schedule changes.");
}

/// <summary>
/// Pause / StartEarly / EndLate add blocking time. StartLate / EndEarly / SkipTonight are
/// exceptions: they allow traffic during part (or all) of a schedule's window.
/// </summary>
public enum TempRuleKind { Pause, StartEarly, EndLate, StartLate, EndEarly, SkipTonight }

public static class TempRuleKinds
{
    /// <summary>True for rules that allow traffic (exceptions to a blocking schedule).</summary>
    public static bool IsException(this TempRuleKind k) => k is TempRuleKind.StartLate or TempRuleKind.EndEarly or TempRuleKind.SkipTonight;

    /// <summary>
    /// Existing changes a new one replaces, so they can't contradict each other. A rule of
    /// the same kind is always replaced; skipping tonight also cancels everything else.
    /// </summary>
    public static IEnumerable<TempRuleKind> Replaces(this TempRuleKind k) => k switch
    {
        TempRuleKind.SkipTonight => [TempRuleKind.SkipTonight, TempRuleKind.StartEarly, TempRuleKind.EndLate, TempRuleKind.StartLate, TempRuleKind.EndEarly],
        TempRuleKind.StartLate => [TempRuleKind.StartLate, TempRuleKind.StartEarly, TempRuleKind.SkipTonight],
        TempRuleKind.EndEarly => [TempRuleKind.EndEarly, TempRuleKind.EndLate, TempRuleKind.SkipTonight],
        TempRuleKind.StartEarly => [TempRuleKind.StartEarly, TempRuleKind.StartLate, TempRuleKind.SkipTonight],
        TempRuleKind.EndLate => [TempRuleKind.EndLate, TempRuleKind.EndEarly, TempRuleKind.SkipTonight],
        _ => [k],
    };
}

/// <summary>
/// A temporary rule created by this app: a device pause (Target = MAC) or a one-off
/// extension of a schedule (Target = schedule id).
/// </summary>
public sealed record ActivePause(string Id, TempRuleKind Kind, string Target, string Label, DateTime Start, DateTime Until)
{
    public string? Mac => Kind == TempRuleKind.Pause ? Target : null;
}

/// <summary>A device found by the local network scan.</summary>
public sealed record ScanHit(string Mac, string IpAddress, bool IsThisPc);

/// <summary>A merged row shown in the dashboard.</summary>
public sealed class DeviceInfo
{
    public required string Mac { get; init; }
    public string DisplayName { get; set; } = "";
    public string? CustomName { get; set; }
    public string? RouterName { get; set; }
    public string? HostName { get; set; }
    public string? Vendor { get; set; }
    public string? IpAddress { get; set; }
    public ConnectionKind Connection { get; set; }
    public bool IsOnline { get; set; }
    public bool IsNew { get; set; }
    public bool IsThisPc { get; set; }
    /// <summary>The router itself. Routers don't list themselves as clients, so it's excluded from counts.</summary>
    public bool IsGateway { get; set; }
    /// <summary>User wants arrived/left alerts for this device.</summary>
    public bool IsWatched { get; set; }
    /// <summary>Set while this app has the device's internet paused.</summary>
    public ActivePause? Pause { get; set; }
    public bool SeenByScan { get; set; }
    public bool SeenByRouter { get; set; }
    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public bool IsRandomizedMac => MacAddress.IsRandomized(Mac);
}

public sealed record RefreshResult(
    IReadOnlyList<DeviceInfo> Devices,
    IReadOnlyList<string> ScannedSubnets,
    string RouterStatus,
    bool RouterOk,
    TimeSpan Elapsed,
    IReadOnlyList<RouterSchedule> Schedules,
    string? ScheduleError,
    IReadOnlyList<ActivePause> Pauses);

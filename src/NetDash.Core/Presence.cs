namespace NetDash.Core;

public enum PresenceEventKind { NewDevice, Arrived, Left, Paused, Resumed, RuleChanged }

public sealed record PresenceEvent(DateTimeOffset Time, PresenceEventKind Kind, string Mac, string Name, string? Detail)
{
    public string Summary => Kind switch
    {
        PresenceEventKind.NewDevice => $"New device joined: {Name}",
        PresenceEventKind.Arrived => $"{Name} arrived",
        PresenceEventKind.Left => $"{Name} left",
        PresenceEventKind.Paused => $"Internet paused for {Name}",
        PresenceEventKind.Resumed => $"Internet resumed for {Name}",
        PresenceEventKind.RuleChanged => Name, // already a full sentence
        _ => Name,
    };
}

/// <summary>
/// Turns successive refreshes into arrived/left/new events.
/// Phones drop off Wi-Fi while asleep, so "left" only fires after a device has been
/// gone continuously for <see cref="AwayAfter"/>; brief blips produce no events at all.
/// The first refresh only establishes the starting state (no events).
/// </summary>
public sealed class PresenceTracker
{
    private sealed class State
    {
        public bool Home;
        public DateTimeOffset LastOnline;
    }

    private readonly Dictionary<string, State> _states = new();
    private bool _primed;

    public TimeSpan AwayAfter { get; set; } = TimeSpan.FromMinutes(10);

    public IReadOnlyList<PresenceEvent> Update(IEnumerable<DeviceInfo> devices, DateTimeOffset now)
    {
        var events = new List<PresenceEvent>();
        foreach (var d in devices)
        {
            if (d.IsGateway || d.IsThisPc) continue;
            if (!_states.TryGetValue(d.Mac, out var st))
            {
                _states[d.Mac] = new State { Home = d.IsOnline, LastOnline = d.IsOnline ? now : d.LastSeen };
                if (_primed && d.IsOnline)
                    events.Add(new PresenceEvent(now, d.IsNew ? PresenceEventKind.NewDevice : PresenceEventKind.Arrived,
                        d.Mac, d.DisplayName, Describe(d)));
                continue;
            }

            if (d.IsOnline)
            {
                st.LastOnline = now;
                if (!st.Home)
                {
                    st.Home = true;
                    events.Add(new PresenceEvent(now, PresenceEventKind.Arrived, d.Mac, d.DisplayName, Describe(d)));
                }
            }
            else if (st.Home && now - st.LastOnline >= AwayAfter)
            {
                st.Home = false;
                // Report when it was actually last seen, not when the grace period ran out.
                events.Add(new PresenceEvent(st.LastOnline, PresenceEventKind.Left, d.Mac, d.DisplayName, null));
            }
        }
        _primed = true;
        return events;
    }

    private static string? Describe(DeviceInfo d)
    {
        var parts = new List<string>();
        if (d.Vendor is not null) parts.Add(d.Vendor);
        if (d.IpAddress is not null) parts.Add(d.IpAddress);
        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }
}

/// <summary>Persistent activity timeline (most recent first), capped in size.</summary>
public sealed class ActivityLog
{
    private const int MaxEvents = 1000;
    public List<PresenceEvent> Events { get; set; } = new();

    private static string FilePath => Path.Combine(AppPaths.DataDir, "activity.json");
    public static ActivityLog Load() => Json.LoadOrNew<ActivityLog>(FilePath);

    public void Add(IEnumerable<PresenceEvent> events)
    {
        Events.InsertRange(0, events.OrderByDescending(e => e.Time));
        if (Events.Count > MaxEvents) Events.RemoveRange(MaxEvents, Events.Count - MaxEvents);
        Json.Save(FilePath, this);
    }
}

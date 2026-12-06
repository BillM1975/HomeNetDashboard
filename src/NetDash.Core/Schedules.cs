namespace NetDash.Core;

/// <summary>A time-based rule on the router (e.g. "BedTime"), in router-neutral form.</summary>
public sealed class RouterSchedule
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool Enabled { get; init; }
    /// <summary>True = blocks traffic; false = allows it.</summary>
    public bool Blocks { get; init; } = true;

    // Who it applies to
    public IReadOnlyList<string> SourceNetworks { get; init; } = [];
    public IReadOnlyList<string> SourceMacs { get; init; } = [];
    public IReadOnlyList<string> SourceIps { get; init; } = [];
    public string? SourceZone { get; init; }

    /// <summary>Plain-English destination, e.g. "the internet".</summary>
    public string Destination { get; init; } = "the internet";

    // When
    public ScheduleKind Kind { get; init; }
    public IReadOnlySet<DayOfWeek> Days { get; init; } = new HashSet<DayOfWeek>();
    public bool AllDay { get; init; }
    public TimeOnly Start { get; init; }
    public TimeOnly End { get; init; }
    public DateOnly? DateStart { get; init; }
    public DateOnly? DateEnd { get; init; }

    public bool Overnight => !AllDay && End <= Start;

    public string WhoText(Func<string, string?>? macToName = null)
    {
        var parts = new List<string>();
        parts.AddRange(SourceNetworks.Select(n => $"{n} network"));
        parts.AddRange(SourceMacs.Select(m => macToName?.Invoke(m) ?? m));
        parts.AddRange(SourceIps);
        if (parts.Count == 0) parts.Add(SourceZone is null ? "All devices" : $"All devices in {SourceZone}");
        return string.Join(", ", parts);
    }

    public string WhenText()
    {
        if (Kind == ScheduleKind.Unsupported) return "Custom schedule (see UniFi)";
        var hours = AllDay ? "all day" : $"{Fmt(Start)} – {Fmt(End)}";
        if (Kind == ScheduleKind.OneTime)
            return $"{hours}, {DateStart:MMM d}" + (DateEnd is { } e && e != DateStart ? $" – {e:MMM d}" : "");
        return $"{hours}, {DaysText(Days)}";
    }

    public string Describe(Func<string, string?>? macToName = null) =>
        $"{WhoText(macToName)}: {Destination} {(Blocks ? "blocked" : "allowed")} {WhenText()}";

    // ---- Is it in effect, and when does that change? ----

    /// <summary>Start of the window that contains <paramref name="now"/>, if any.</summary>
    public (DateTime Start, DateTime End)? CurrentWindow(DateTime now)
    {
        // A window that started yesterday can still be running (overnight rules).
        foreach (var day in new[] { now.Date.AddDays(-1), now.Date })
            if (WindowOn(day) is { } w && now >= w.Start && now < w.End) return w;
        return null;
    }

    public DateTime? NextStart(DateTime now)
    {
        for (int i = 0; i <= 8; i++)
            if (WindowOn(now.Date.AddDays(i)) is { } w && w.Start > now) return w.Start;
        return null;
    }

    /// <summary>All of this schedule's windows that touch the period from yesterday to a week ahead.</summary>
    public IEnumerable<(DateTime Start, DateTime End)> WindowsAround(DateTime now)
    {
        for (int i = -1; i <= 8; i++)
            if (WindowOn(now.Date.AddDays(i)) is { } w) yield return w;
    }

    /// <summary>The window beginning on <paramref name="day"/>, if the rule runs that day.</summary>
    private (DateTime Start, DateTime End)? WindowOn(DateTime day)
    {
        switch (Kind)
        {
            case ScheduleKind.Weekly when !Days.Contains(day.DayOfWeek): return null;
            case ScheduleKind.OneTime when DateStart is null: return null;
            case ScheduleKind.OneTime when DateOnly.FromDateTime(day) < DateStart || DateOnly.FromDateTime(day) > (DateEnd ?? DateStart): return null;
            case ScheduleKind.Unsupported: return null;
        }
        if (AllDay) return (day, day.AddDays(1));
        var start = day + Start.ToTimeSpan();
        var end = day + End.ToTimeSpan();
        if (end <= start) end = end.AddDays(1); // overnight: ends the next morning
        return (start, end);
    }

    // ---- Formatting ----

    public static string Fmt(TimeOnly t) => t.ToString(t.Minute == 0 ? "h tt" : "h:mm tt");

    private static readonly DayOfWeek[] Week =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    public static string DaysText(IReadOnlySet<DayOfWeek> days)
    {
        if (days.Count == 7) return "every day";
        var weekdays = Week.Take(5).ToHashSet();
        if (days.SetEquals(weekdays)) return "weekdays";
        if (days.SetEquals([DayOfWeek.Saturday, DayOfWeek.Sunday])) return "weekends";
        if (days.Count == 6 && Week.Single(d => !days.Contains(d)) is var missing) return $"every day except {missing}s";
        return string.Join(", ", Week.Where(days.Contains).Select(d => d.ToString()[..3]));
    }
}

public enum ScheduleKind { Weekly, OneTime, Unsupported }

/// <summary>One-off "start early" / "end later" choices for a schedule's current or next window.</summary>
public static class ScheduleChanges
{
    public sealed record Choice(string Label, TempRuleKind Kind, DateTime Start, DateTime Until);

    /// <summary>The schedule's own window that's running now, or else the next one.</summary>
    public static (DateTime Start, DateTime End)? CurrentOrNext(RouterSchedule s, DateTime now) =>
        s.CurrentWindow(now) ?? s.WindowsAround(now).Where(w => w.Start > now).OrderBy(w => w.Start).Cast<(DateTime, DateTime)?>().FirstOrDefault();

    public static IEnumerable<Choice> StartEarly(RouterSchedule s, DateTime now)
    {
        if (!s.Enabled || !s.Blocks || s.Kind == ScheduleKind.Unsupported) yield break;
        if (CurrentOrNext(s, now) is not { } w || w.Start <= now) yield break;       // already running
        if (w.Start - now > TimeSpan.FromHours(23)) yield break;                         // not today/tonight
        var floor = now.AddSeconds(-now.Second).AddMilliseconds(-now.Millisecond);
        if (w.Start - floor >= TimeSpan.FromMinutes(2))
            yield return new($"Start now  (instead of {RouterSchedule.Fmt(TimeOnly.FromDateTime(w.Start))})", TempRuleKind.StartEarly, floor, w.Start);
        foreach (var (label, by) in new[] { ("30 minutes early", TimeSpan.FromMinutes(30)), ("1 hour early", TimeSpan.FromHours(1)) })
            if (w.Start - by > now.AddMinutes(1))
                yield return new($"{label}  (at {RouterSchedule.Fmt(TimeOnly.FromDateTime(w.Start - by))})", TempRuleKind.StartEarly, w.Start - by, w.Start);
    }

    public static IEnumerable<Choice> EndLater(RouterSchedule s, DateTime now)
    {
        if (!s.Enabled || !s.Blocks || s.Kind == ScheduleKind.Unsupported) yield break;
        if (CurrentOrNext(s, now) is not { } w || w.Start - now > TimeSpan.FromHours(23)) yield break;
        foreach (var (label, by) in new[] { ("30 minutes", TimeSpan.FromMinutes(30)), ("1 hour", TimeSpan.FromHours(1)), ("2 hours", TimeSpan.FromHours(2)) })
            yield return new($"{label} later  (until {RouterSchedule.Fmt(TimeOnly.FromDateTime(w.End + by))})", TempRuleKind.EndLate, w.End, w.End + by);
    }

    // ---- Easing up: these allow traffic during part or all of the window ----

    private static readonly (string Label, TimeSpan By)[] Steps =
        [("30 minutes", TimeSpan.FromMinutes(30)), ("1 hour", TimeSpan.FromHours(1)), ("2 hours", TimeSpan.FromHours(2))];

    private static DateTime Floor(DateTime t) => t.AddSeconds(-t.Second).AddMilliseconds(-t.Millisecond);
    private static string T(DateTime t) => RouterSchedule.Fmt(TimeOnly.FromDateTime(t));

    /// <summary>The window an easing change would apply to: running now, or starting within 23 hours.</summary>
    private static (DateTime Start, DateTime End)? EasableWindow(RouterSchedule s, DateTime now)
    {
        if (!s.Enabled || !s.Blocks || s.Kind == ScheduleKind.Unsupported) return null;
        if (CurrentOrNext(s, now) is not { } w || w.Start - now > TimeSpan.FromHours(23)) return null;
        if (w.End - Floor(now) < TimeSpan.FromMinutes(2)) return null; // about to end anyway
        return w;
    }

    /// <summary>Delay the start: internet stays on until the later time.</summary>
    public static IEnumerable<Choice> StartLater(RouterSchedule s, DateTime now)
    {
        if (EasableWindow(s, now) is not { } w) yield break;
        var from = w.Start > now ? w.Start : Floor(now);
        foreach (var (label, by) in Steps)
        {
            var until = w.Start + by;
            if (until >= w.End || until <= now.AddMinutes(1)) continue;
            yield return new($"{label} later  (starts {T(until)})", TempRuleKind.StartLate, from, until);
        }
    }

    /// <summary>End sooner: internet comes back before the usual end time.</summary>
    public static IEnumerable<Choice> EndEarly(RouterSchedule s, DateTime now)
    {
        if (EasableWindow(s, now) is not { } w) yield break;
        if (w.Start <= now)
            yield return new($"End now  (instead of {T(w.End)})", TempRuleKind.EndEarly, Floor(now), w.End);
        foreach (var (label, by) in Steps)
        {
            var from = w.End - by;
            if (from <= w.Start || from <= now.AddMinutes(1)) continue;
            yield return new($"{label} early  (ends {T(from)})", TempRuleKind.EndEarly, from, w.End);
        }
    }

    /// <summary>Skip the whole window (or the rest of it, if it's already running).</summary>
    public static Choice? SkipTonight(RouterSchedule s, DateTime now)
    {
        if (EasableWindow(s, now) is not { } w) return null;
        return w.Start <= now
            ? new($"Turn off now  (until {T(w.End)})", TempRuleKind.SkipTonight, Floor(now), w.End)
            : new($"Skip it  ({T(w.Start)} – {T(w.End)})", TempRuleKind.SkipTonight, w.Start, w.End);
    }

    /// <summary>Plain-English line for a change that's in place, shown under the schedule.</summary>
    public static string Describe(TempRuleKind kind, DateTime start, DateTime until, DateTime now) => kind switch
    {
        TempRuleKind.StartEarly => $"Starting early: {ScheduleStatus.WhenText(start, now)} (normally {T(until)})",
        TempRuleKind.EndLate => $"Extended: ends {ScheduleStatus.WhenText(until, now)} instead of {T(start)}",
        TempRuleKind.StartLate => $"Starting later: {ScheduleStatus.WhenText(until, now)} instead of {T(start)}",
        TempRuleKind.EndEarly => $"Ending early: {ScheduleStatus.WhenText(start, now)} instead of {T(until)}",
        TempRuleKind.SkipTonight => start <= now
            ? $"Off until {ScheduleStatus.WhenText(until, now)}"
            : $"Skipped: {ScheduleStatus.WhenText(start, now)} – {T(until)}",
        _ => kind.ToString(),
    };
}

/// <summary>Live status of a schedule for display.</summary>
public sealed record ScheduleStatus(bool InEffect, string Text)
{
    /// <param name="extras">
    /// Temporary windows that extend the schedule (start early / end later). They're merged
    /// with the schedule's own windows, so "ends at" reflects the true combined end time.
    /// </param>
    /// <param name="exceptions">
    /// Temporary windows where the schedule is lifted (start later / end early / skip).
    /// They're cut out of the schedule's own windows. Extras still apply during them, which
    /// matches the router: the app keeps its blocking rules ahead of its allowing ones.
    /// </param>
    public static ScheduleStatus For(RouterSchedule s, DateTime now, IEnumerable<(DateTime Start, DateTime End)>? extras = null,
        IEnumerable<(DateTime Start, DateTime End)>? exceptions = null)
    {
        if (!s.Enabled) return new(false, "Turned off in the router");
        if (s.Kind == ScheduleKind.Unsupported) return new(false, "Status unknown (custom schedule)");

        var own = Subtract(s.WindowsAround(now), (exceptions ?? []).ToList());
        var windows = Merge(own.Concat(extras ?? [])).Where(w => w.End > now).ToList();
        var current = windows.FirstOrDefault(w => w.Start <= now);
        if (current != default)
        {
            var end = current.End; // merged, so this already follows back-to-back windows
            var verb = s.Blocks ? "In effect now" : "Allowed now";
            return new(true, s.AllDay && end - now >= TimeSpan.FromDays(1)
                ? $"{verb} · until {When(end, now)}"
                : $"{verb} · ends {When(end, now)} ({Until(end - now)})");
        }
        return windows.Count > 0
            ? new(false, $"Starts {When(windows[0].Start, now)} ({Until(windows[0].Start - now)})")
            : new(false, "No upcoming times");
    }

    public static string WhenText(DateTime t, DateTime now) => When(t, now);

    /// <summary>Sorted, with overlapping or touching windows joined.</summary>
    private static List<(DateTime Start, DateTime End)> Merge(IEnumerable<(DateTime Start, DateTime End)> windows)
    {
        var result = new List<(DateTime Start, DateTime End)>();
        foreach (var w in windows.Where(w => w.End > w.Start).OrderBy(w => w.Start))
        {
            if (result.Count > 0 && w.Start <= result[^1].End)
                result[^1] = (result[^1].Start, w.End > result[^1].End ? w.End : result[^1].End);
            else result.Add(w);
        }
        return result;
    }

    /// <summary>The parts of <paramref name="windows"/> not covered by any of <paramref name="cuts"/>.</summary>
    private static IEnumerable<(DateTime Start, DateTime End)> Subtract(IEnumerable<(DateTime Start, DateTime End)> windows,
        List<(DateTime Start, DateTime End)> cuts)
    {
        foreach (var w in windows)
        {
            var pieces = new List<(DateTime Start, DateTime End)> { w };
            foreach (var c in cuts)
                pieces = pieces.SelectMany(p => c.End <= p.Start || c.Start >= p.End
                    ? new[] { p }
                    : new[] { (p.Start, c.Start), (c.End, p.End) }.Where(x => x.Item2 > x.Item1)).ToList();
            foreach (var p in pieces) yield return p;
        }
    }

    private static string When(DateTime t, DateTime now)
    {
        var time = RouterSchedule.Fmt(TimeOnly.FromDateTime(t));
        if (t.Date == now.Date) return $"today at {time}";
        if (t.Date == now.Date.AddDays(1)) return $"tomorrow at {time}";
        return $"{t:dddd} at {time}";
    }

    private static string Until(TimeSpan d)
    {
        if (d.TotalMinutes < 60) return $"in {Math.Max(1, (int)Math.Ceiling(d.TotalMinutes))} min";
        if (d.TotalHours < 24) return d.Minutes == 0 ? $"in {d.Hours}h" : $"in {d.Hours}h {d.Minutes}m";
        return d.Hours == 0 ? $"in {d.Days}d" : $"in {d.Days}d {d.Hours}h";
    }
}

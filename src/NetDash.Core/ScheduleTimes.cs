using System.Text.RegularExpressions;

namespace NetDash.Core;

/// <summary>Lets a one-off schedule change use an exact time ("10:45 PM") instead of a preset step.</summary>
public static partial class ScheduleTimes
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    /// <summary>Temporary rules must be shorter than 23 hours, so a time of day only ever fits a range once.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromHours(23) - Minute;

    /// <summary>Earliest and latest times (inclusive) that can be picked, or null if the change isn't possible now.</summary>
    public static (DateTime Min, DateTime Max)? Range(RouterSchedule s, TempRuleKind kind, DateTime now)
    {
        if (!s.Enabled || !s.Blocks || s.Kind == ScheduleKind.Unsupported) return null;
        if (ScheduleChanges.CurrentOrNext(s, now) is not { } w || w.Start - now > TimeSpan.FromHours(23)) return null;

        var soonest = Floor(now) + 2 * Minute; // leaves time to confirm
        var (min, max) = kind switch
        {
            TempRuleKind.StartEarly => (soonest, w.Start - Minute),
            TempRuleKind.EndLate => (Later(w.End + Minute, soonest), Sooner(w.End + Longest, NextStart(s, w.End, now))),
            TempRuleKind.StartLate => (Later(w.Start + Minute, soonest), Sooner(w.End - Minute, Later(w.Start, Floor(now)) + Longest)),
            TempRuleKind.EndEarly => (Later(Later(w.Start + Minute, soonest), w.End - Longest), w.End - Minute),
            _ => (DateTime.MaxValue, DateTime.MinValue),
        };
        return min <= max ? (min, max) : null;
    }

    /// <summary>Quarter-hour suggestions inside the allowed range.</summary>
    public static IEnumerable<DateTime> Suggestions((DateTime Min, DateTime Max) range)
    {
        var step = TimeSpan.FromMinutes(15);
        var t = new DateTime((range.Min.Ticks + step.Ticks - 1) / step.Ticks * step.Ticks);
        for (; t <= range.Max; t += step) yield return t;
    }

    /// <summary>Turns typed text into a change, or explains what's wrong with it.</summary>
    public static (ScheduleChanges.Choice? Choice, string? Problem) Resolve(RouterSchedule s, TempRuleKind kind, string text, DateTime now)
    {
        if (Range(s, kind, now) is not { } range) return (null, "This change isn't available right now.");
        var allowed = $"Choose a time from {ScheduleStatus.WhenText(range.Min, now)} to {ScheduleStatus.WhenText(range.Max, now)}.";
        if (string.IsNullOrWhiteSpace(text)) return (null, allowed);

        var times = Parse(text);
        if (times.Count == 0) return (null, "Type a time like 10:45 PM.");
        var fits = times.Select(t => OnTheClock(t, range)).OfType<DateTime>().ToList();
        if (fits.Count == 0) return (null, allowed);
        if (fits.Count > 1) return (null, "Add AM or PM.");

        var picked = fits[0];
        var w = ScheduleChanges.CurrentOrNext(s, now)!.Value;
        var label = RouterSchedule.Fmt(TimeOnly.FromDateTime(picked));
        return (kind switch
        {
            TempRuleKind.StartEarly => new ScheduleChanges.Choice(label, kind, picked, w.Start),
            TempRuleKind.EndLate => new ScheduleChanges.Choice(label, kind, w.End, picked),
            TempRuleKind.StartLate => new ScheduleChanges.Choice(label, kind, Later(w.Start, Floor(now)), picked),
            _ => new ScheduleChanges.Choice(label, kind, picked, w.End),
        }, null);
    }

    /// <summary>Reads "10:45 PM", "10:45p", "1045", "22:45" or "7". Without AM/PM, both readings come back.</summary>
    private static List<TimeOnly> Parse(string text)
    {
        var m = TimeText().Match(text.Trim());
        if (!m.Success) return [];
        int hour = int.Parse(m.Groups["h"].Value), minute = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value) : 0;
        if (hour > 23 || minute > 59) return [];
        if (m.Groups["ap"].Success)
        {
            if (hour is < 1 or > 12) return [];
            bool pm = m.Groups["ap"].Value is "p" or "P";
            return [new TimeOnly(hour % 12 + (pm ? 12 : 0), minute)];
        }
        return hour is 0 or > 12
            ? [new TimeOnly(hour, minute)]
            : [new TimeOnly(hour % 12, minute), new TimeOnly(hour % 12 + 12, minute)];
    }

    [GeneratedRegex(@"^(?<h>[0-9]{1,2})(?:[:.]?(?<m>[0-9]{2}))?\s*(?:(?<ap>[ap])\.?(?:m\.?)?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimeText();

    /// <summary>The date and time at which <paramref name="t"/> falls in the range (this handles times after midnight).</summary>
    private static DateTime? OnTheClock(TimeOnly t, (DateTime Min, DateTime Max) range)
    {
        for (var day = range.Min.Date; day <= range.Max.Date; day = day.AddDays(1))
            if (day + t.ToTimeSpan() is var at && at >= range.Min && at <= range.Max) return at;
        return null;
    }

    /// <summary>When the schedule runs again after <paramref name="end"/>; extending past that would do nothing.</summary>
    private static DateTime NextStart(RouterSchedule s, DateTime end, DateTime now) =>
        s.WindowsAround(now).Select(w => w.Start).Where(t => t >= end).DefaultIfEmpty(DateTime.MaxValue).Min();

    private static DateTime Floor(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0);
    private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;
    private static DateTime Sooner(DateTime a, DateTime b) => a < b ? a : b;
}

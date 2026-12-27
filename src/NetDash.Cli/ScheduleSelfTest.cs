using NetDash.Core;

/// <summary>Checks schedule math (overnight windows, day boundaries) at simulated times.</summary>
static class ScheduleSelfTest
{
    public static int Run()
    {
        int failures = 0;
        void Check(string name, string actual, string expected)
        {
            bool ok = actual == expected;
            if (!ok) failures++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
            if (!ok) Console.WriteLine($"      expected: {expected}\n      got:      {actual}");
        }

        var all = Enum.GetValues<DayOfWeek>().ToHashSet();
        // Same settings as the real "BedTime" rule.
        var bed = new RouterSchedule
        {
            Id = "1", Name = "BedTime", Enabled = true, SourceNetworks = ["Liam/Xbox"],
            Kind = ScheduleKind.Weekly, Days = all, Start = new(22, 25), End = new(6, 30),
        };
        DateTime At(int day, int h, int m = 0) => new(2026, 11, day, h, m, 0); // Nov 25, 2026 is a Wednesday
        string S(RouterSchedule s, DateTime t) => ScheduleStatus.For(s, t).Text;

        Check("plain English", bed.Describe(), "Liam/Xbox network: the internet blocked 10:25 PM – 6:30 AM, every day");
        Check("Wed 9:00 PM: before", S(bed, At(25, 21)), "Starts today at 10:25 PM (in 1h 25m)");
        Check("Wed 10:20 PM: 5 min before", S(bed, At(25, 22, 20)), "Starts today at 10:25 PM (in 5 min)");
        Check("Wed 11:00 PM: in effect", S(bed, At(25, 23)), "In effect now · ends tomorrow at 6:30 AM (in 7h 30m)");
        Check("Thu 2:00 AM: still in effect (started last night)", S(bed, At(26, 2)), "In effect now · ends today at 6:30 AM (in 4h 30m)");
        Check("Thu 6:30 AM: just ended", S(bed, At(26, 6, 30)), "Starts today at 10:25 PM (in 15h 55m)");

        var weeknights = new RouterSchedule
        {
            Id = "2", Name = "School nights", Enabled = true, Kind = ScheduleKind.Weekly,
            Days = new HashSet<DayOfWeek> { DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday },
            Start = new(21, 0), End = new(7, 0),
        };
        Check("school nights text", weeknights.WhenText(), "9 PM – 7 AM, Mon, Tue, Wed, Thu, Sun");
        Check("Fri 2:00 AM: Thursday night's window still running", S(weeknights, At(27, 2)), "In effect now · ends today at 7 AM (in 5h)");
        Check("Fri 10:00 PM: no Friday window", S(weeknights, At(27, 22)), "Starts Sunday at 9 PM (in 1d 23h)");

        var weekdaysOnly = new RouterSchedule { Id = "3", Name = "x", Enabled = true, Kind = ScheduleKind.Weekly,
            Days = new HashSet<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday },
            Start = new(15, 0), End = new(17, 30) };
        Check("weekdays label", weekdaysOnly.WhenText(), "3 PM – 5:30 PM, weekdays");

        var off = new RouterSchedule { Id = "4", Name = "off", Enabled = false, Kind = ScheduleKind.Weekly, Days = all, Start = new(22, 0), End = new(6, 0) };
        Check("disabled rule", S(off, At(25, 23)), "Turned off in the router");

        // ---- Start early / end later ----
        string Labels(IEnumerable<ScheduleChanges.Choice> cs) => string.Join(" | ", cs.Select(c => $"{c.Label} [{c.Start:ddd HH:mm}-{c.Until:ddd HH:mm}]"));
        Check("start-early choices at Wed 7 PM", Labels(ScheduleChanges.StartEarly(bed, At(25, 19))),
            "Start now  (instead of 10:25 PM) [Wed 19:00-Wed 22:25] | 30 minutes early  (at 9:55 PM) [Wed 21:55-Wed 22:25] | 1 hour early  (at 9:25 PM) [Wed 21:25-Wed 22:25]");
        Check("start-early at Wed 10 PM: 30 min left, so no '1 hour early'", Labels(ScheduleChanges.StartEarly(bed, At(25, 22))),
            "Start now  (instead of 10:25 PM) [Wed 22:00-Wed 22:25]");
        Check("start-early while already in effect: none", Labels(ScheduleChanges.StartEarly(bed, At(25, 23))), "");
        Check("end-later choices at Wed 7 PM (tomorrow morning)", Labels(ScheduleChanges.EndLater(bed, At(25, 19))),
            "30 minutes later  (until 7 AM) [Thu 06:30-Thu 07:00] | 1 hour later  (until 7:30 AM) [Thu 06:30-Thu 07:30] | 2 hours later  (until 8:30 AM) [Thu 06:30-Thu 08:30]");
        Check("end-later at Thu 2 AM uses tonight's window", Labels(ScheduleChanges.EndLater(bed, At(26, 2))).Split(" | ")[0],
            "30 minutes later  (until 7 AM) [Thu 06:30-Thu 07:00]");

        // ---- Status with extensions merged ----
        var early = (At(25, 21, 25), At(25, 22, 25));
        var late = (At(26, 6, 30), At(26, 7, 30));
        Check("status before early start", ScheduleStatus.For(bed, At(25, 21), [early, late]).Text, "Starts today at 9:25 PM (in 25 min)");
        Check("status during early start: true end includes late extension", ScheduleStatus.For(bed, At(25, 21, 30), [early, late]).Text,
            "In effect now · ends tomorrow at 7:30 AM (in 10h)");
        Check("status Thu 7:00 AM: in the 'end later' part", ScheduleStatus.For(bed, At(26, 7), [early, late]).Text,
            "In effect now · ends today at 7:30 AM (in 30 min)");
        Check("status Thu 7:30 AM: all over", ScheduleStatus.For(bed, At(26, 7, 30), [early, late]).Text,
            "Starts today at 10:25 PM (in 14h 55m)");

        // ---- Easing up: start later / end early / skip ----
        Check("start-later choices at Wed 7 PM", Labels(ScheduleChanges.StartLater(bed, At(25, 19))),
            "30 minutes later  (starts 10:55 PM) [Wed 22:25-Wed 22:55] | 1 hour later  (starts 11:25 PM) [Wed 22:25-Wed 23:25] | 2 hours later  (starts 12:25 AM) [Wed 22:25-Thu 00:25]");
        Check("start-later while in effect (Wed 11 PM): lift from now, only future end times", Labels(ScheduleChanges.StartLater(bed, At(25, 23))),
            "1 hour later  (starts 11:25 PM) [Wed 23:00-Wed 23:25] | 2 hours later  (starts 12:25 AM) [Wed 23:00-Thu 00:25]");
        Check("end-early choices at Wed 7 PM", Labels(ScheduleChanges.EndEarly(bed, At(25, 19))),
            "30 minutes early  (ends 6 AM) [Thu 06:00-Thu 06:30] | 1 hour early  (ends 5:30 AM) [Thu 05:30-Thu 06:30] | 2 hours early  (ends 4:30 AM) [Thu 04:30-Thu 06:30]");
        Check("end-early at Thu 5:45 AM: 'end now' + 30 min early only", Labels(ScheduleChanges.EndEarly(bed, At(26, 5, 45))),
            "End now  (instead of 6:30 AM) [Thu 05:45-Thu 06:30] | 30 minutes early  (ends 6 AM) [Thu 06:00-Thu 06:30]");
        Check("skip at Wed 7 PM", Labels([ScheduleChanges.SkipTonight(bed, At(25, 19))!]), "Skip it  (10:25 PM – 6:30 AM) [Wed 22:25-Thu 06:30]");
        Check("skip while in effect = turn off now", Labels([ScheduleChanges.SkipTonight(bed, At(26, 1))!]), "Turn off now  (until 6:30 AM) [Thu 01:00-Thu 06:30]");
        Check("no easing on a disabled rule", (ScheduleChanges.SkipTonight(off, At(25, 23)) is null).ToString(), "True");

        var skip = (At(25, 22, 25), At(26, 6, 30));
        Check("status with tonight skipped", ScheduleStatus.For(bed, At(25, 21), null, [skip]).Text, "Starts tomorrow at 10:25 PM (in 1d 1h)");
        Check("status during skipped window", ScheduleStatus.For(bed, At(25, 23), null, [skip]).Text, "Starts tomorrow at 10:25 PM (in 23h 25m)");
        var later = (At(25, 22, 25), At(25, 23, 25));
        Check("status with 1-hour late start", ScheduleStatus.For(bed, At(25, 21), null, [later]).Text, "Starts today at 11:25 PM (in 2h 25m)");
        var earlyEnd = (At(26, 5, 30), At(26, 6, 30));
        Check("status with 1-hour early end", ScheduleStatus.For(bed, At(26, 2), null, [earlyEnd]).Text, "In effect now · ends today at 5:30 AM (in 3h 30m)");
        Check("extension still applies over an exception", ScheduleStatus.For(bed, At(26, 2), [late], [earlyEnd]).Text,
            "In effect now · ends today at 5:30 AM (in 3h 30m)");

        // ---- Exact times ----
        string Pick(RouterSchedule s, TempRuleKind k, string text, DateTime now) =>
            ScheduleTimes.Resolve(s, k, text, now) is { Choice: { } c } ? $"{c.Start:ddd HH:mm}-{c.Until:ddd HH:mm}" : ScheduleTimes.Resolve(s, k, text, now).Problem!;
        Check("start early at 9:10 PM", Pick(bed, TempRuleKind.StartEarly, "9:10 PM", At(25, 19)), "Wed 21:10-Wed 22:25");
        Check("start later at 11:40 PM", Pick(bed, TempRuleKind.StartLate, "11:40 pm", At(25, 19)), "Wed 22:25-Wed 23:40");
        Check("start later, after midnight", Pick(bed, TempRuleKind.StartLate, "12:15 AM", At(25, 19)), "Wed 22:25-Thu 00:15");
        Check("start later while in effect: lifts from now", Pick(bed, TempRuleKind.StartLate, "11:40 PM", At(25, 23)), "Wed 23:00-Wed 23:40");
        Check("end early at 5:50 AM", Pick(bed, TempRuleKind.EndEarly, "5:50 AM", At(25, 19)), "Thu 05:50-Thu 06:30");
        Check("end later at 9:20 AM", Pick(bed, TempRuleKind.EndLate, "9:20a", At(25, 19)), "Thu 06:30-Thu 09:20");
        Check("AM/PM left off, only one fits", Pick(bed, TempRuleKind.StartEarly, "910", At(25, 19)), "Wed 21:10-Wed 22:25");
        Check("AM/PM left off, both fit", Pick(bed, TempRuleKind.EndLate, "8:00", At(25, 19)), "Add AM or PM.");
        Check("24-hour time", Pick(bed, TempRuleKind.StartLate, "23:40", At(25, 19)), "Wed 22:25-Wed 23:40");
        Check("out of range", Pick(bed, TempRuleKind.StartEarly, "11 PM", At(25, 19)), "Choose a time from today at 7:02 PM to today at 10:24 PM.");
        Check("end-later range stops when the schedule next starts", Pick(bed, TempRuleKind.EndLate, "", At(25, 19)),
            "Choose a time from tomorrow at 6:31 AM to tomorrow at 10:25 PM.");
        foreach (var bad in new[] { "bedtime", "10:75 PM", "25:00", "13 PM", "0 AM" })
            Check($"not a time: {bad}", Pick(bed, TempRuleKind.StartLate, bad, At(25, 19)), "Type a time like 10:45 PM.");
        Check("start early while in effect: unavailable", (ScheduleTimes.Range(bed, TempRuleKind.StartEarly, At(25, 23)) is null).ToString(), "True");
        Check("disabled rule: unavailable", (ScheduleTimes.Range(off, TempRuleKind.StartLate, At(25, 19)) is null).ToString(), "True");
        Check("suggestions are quarter hours", string.Join(",", ScheduleTimes.Suggestions((At(25, 21, 40), At(25, 22, 24))).Select(t => $"{t:HH:mm}")), "21:45,22:00,22:15");

        // ---- Router rule order (exception must land right above its schedule, after adjacent blocks) ----
        string Order(params (string, string, string?)[] rules) => string.Join(",", NetDash.UniFi.UniFiProvider.ArrangeForTest(rules));
        Check("this console: exception goes after the DNS/Telegram blocks, right above BedTime",
            Order(("Bed", "BLOCK", null), ("CDNS", "BLOCK", null), ("LDNS", "BLOCK", null), ("Tel", "BLOCK", null), ("Skip", "ALLOW", "Bed")),
            "CDNS,LDNS,Tel,Skip,Bed");
        Check("already right: unchanged",
            Order(("CDNS", "BLOCK", null), ("LDNS", "BLOCK", null), ("Tel", "BLOCK", null), ("Skip", "ALLOW", "Bed"), ("Bed", "BLOCK", null)),
            "CDNS,LDNS,Tel,Skip,Bed");
        Check("new pause moves ahead of the exception",
            Order(("CDNS", "BLOCK", null), ("Skip", "ALLOW", "Bed"), ("Bed", "BLOCK", null), ("Pause", "BLOCK", null)),
            "CDNS,Pause,Skip,Bed");
        Check("a user's ALLOW rule stops the run (its order is kept)",
            Order(("Bed", "BLOCK", null), ("UserAllow", "ALLOW", null), ("X", "BLOCK", null), ("Skip", "ALLOW", "Bed")),
            "Skip,Bed,UserAllow,X");
        Check("two exceptions for one schedule",
            Order(("Bed", "BLOCK", null), ("A", "BLOCK", null), ("Late", "ALLOW", "Bed"), ("Early", "ALLOW", "Bed")),
            "A,Late,Early,Bed");

        Console.WriteLine(failures == 0 ? "\nAll schedule tests passed." : $"\n{failures} test(s) FAILED.");
        return failures == 0 ? 0 : 1;
    }
}

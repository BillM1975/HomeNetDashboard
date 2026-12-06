using NetDash.Core;

/// <summary>Simulated timelines for PresenceTracker; no network needed.</summary>
static class PresenceSelfTest
{
    static readonly DateTimeOffset T0 = new(2026, 11, 25, 12, 0, 0, TimeSpan.FromHours(-5));

    public static int Run()
    {
        int failures = 0;
        void Check(string name, IReadOnlyList<PresenceEvent> actual, params string[] expected)
        {
            var got = actual.Select(e => $"{e.Kind}:{e.Name}@{e.Time:HH:mm}").ToArray();
            bool ok = got.SequenceEqual(expected);
            if (!ok) failures++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
            if (!ok) Console.WriteLine($"      expected [{string.Join(", ", expected)}]\n      got      [{string.Join(", ", got)}]");
        }

        DeviceInfo Dev(string name, bool online, bool isNew = false) =>
            new() { Mac = "aa:00:00:00:00:" + ((uint)name.GetHashCode() % 256).ToString("x2"), DisplayName = name,
                    IsOnline = online, IsNew = isNew, LastSeen = T0 };
        IReadOnlyList<PresenceEvent> Tick(PresenceTracker t, int minute, params DeviceInfo[] ds) => t.Update(ds, T0.AddMinutes(minute));

        // 1. First refresh is silent.
        var t = new PresenceTracker();
        Check("first refresh produces no events", Tick(t, 0, Dev("Phone", true), Dev("TV", false)));

        // 2. Phone naps for 3 minutes: no left, no arrived.
        t = new PresenceTracker();
        Tick(t, 0, Dev("Phone", true));
        Check("3-min blip: nothing at minute 3", Tick(t, 3, Dev("Phone", false)));
        Check("3-min blip: nothing on return", Tick(t, 4, Dev("Phone", true)));

        // 3. Real departure: last seen 12:05, gone; "left" fires once grace passes, stamped 12:05.
        t = new PresenceTracker();
        Tick(t, 0, Dev("Phone", true));
        Tick(t, 5, Dev("Phone", true));
        Check("gone 9 min: not yet", Tick(t, 14, Dev("Phone", false)));
        Check("gone 10 min: left, stamped last-seen time", Tick(t, 15, Dev("Phone", false)), "Left:Phone@12:05");
        Check("still gone: no repeat", Tick(t, 30, Dev("Phone", false)));
        Check("comes back: arrived", Tick(t, 90, Dev("Phone", true)), "Arrived:Phone@13:30");
        Check("stays: no repeat", Tick(t, 91, Dev("Phone", true)));

        // 4. Unknown device appears after startup.
        t = new PresenceTracker();
        Tick(t, 0, Dev("Phone", true));
        Check("stranger joins: new-device event", Tick(t, 2, Dev("Phone", true), Dev("Stranger", true, isNew: true)), "NewDevice:Stranger@12:02");

        // 5. Device that was offline at startup arrives.
        t = new PresenceTracker();
        Tick(t, 0, Dev("Wife's iPhone", false));
        Check("offline at start, then arrives", Tick(t, 20, Dev("Wife's iPhone", true)), "Arrived:Wife's iPhone@12:20");

        // 6. Router and this PC never generate events.
        t = new PresenceTracker();
        var gw = Dev("Router", true); gw.IsGateway = true;
        Tick(t, 0, gw);
        var gwOff = Dev("Router", false); gwOff.IsGateway = true;
        Check("router ignored", Tick(t, 30, gwOff));

        Console.WriteLine(failures == 0 ? "\nAll presence tests passed." : $"\n{failures} test(s) FAILED.");
        return failures == 0 ? 0 : 1;
    }
}

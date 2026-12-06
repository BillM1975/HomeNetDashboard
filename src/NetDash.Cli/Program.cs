using NetDash.Core;
using NetDash.UniFi;

// Test harness: runs one refresh with the same engine the app uses and prints a table.
// UniFi is enabled when UNIFI_HOST and UNIFI_API_KEY environment variables are set.

if (args.Contains("--selftest-presence")) return PresenceSelfTest.Run();
if (args.Contains("--selftest-schedule")) return ScheduleSelfTest.Run();

var store = DeviceStore.Load();
var service = new DashboardService(store);

Console.Write("Loading vendor database... ");
await service.InitializeAsync();
Console.WriteLine(service.VendorCount > 0 ? $"{service.VendorCount:N0} vendors" : $"unavailable ({OuiDatabase.LastError})");

var host = Environment.GetEnvironmentVariable("UNIFI_HOST");
var key = Environment.GetEnvironmentVariable("UNIFI_API_KEY");
UniFiProvider? unifi = null;
if (!string.IsNullOrEmpty(host) && !string.IsNullOrEmpty(key))
    service.Router = unifi = new UniFiProvider(host, key, pinnedCertSha256: null);

Console.WriteLine("Scanning...");
var r = await service.RefreshAsync();

Console.WriteLine($"Subnets scanned: {string.Join(", ", r.ScannedSubnets)}");
Console.WriteLine($"Router: {r.RouterStatus}");
if (unifi?.ObservedCertSha256 is { } fp) Console.WriteLine($"Console cert SHA-256: {fp[..16]}...");
Console.WriteLine($"Took {r.Elapsed.TotalSeconds:F1}s\n");

Console.WriteLine($"{"",2} {"Name",-34} {"IP",-15} {"Conn",-8} {"Src",-5} {"Vendor",-28} MAC");
foreach (var d in r.Devices)
{
    var flag = d.IsNew ? "N" : d.IsOnline ? "*" : " ";
    var src = (d.SeenByScan ? "S" : "") + (d.SeenByRouter ? "R" : "");
    Console.WriteLine($"{flag,2} {Trim(d.DisplayName, 34),-34} {d.IpAddress,-15} {d.Connection,-8} {src,-5} {Trim(d.Vendor ?? (d.IsRandomizedMac ? "(private MAC)" : "-"), 28),-28} {d.Mac}");
}
Console.WriteLine($"\n{r.Devices.Count(d => d.IsOnline)} online, {r.Devices.Count(d => d.IsNew)} new, {r.Devices.Count(d => !d.IsOnline)} offline.  (* online, N new; Src: S=scan R=router)");

return 0;

static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

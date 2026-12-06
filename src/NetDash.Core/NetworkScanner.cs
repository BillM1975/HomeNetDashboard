using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace NetDash.Core;

/// <summary>
/// Router-independent discovery: ping-sweep the local subnet(s), then read the
/// Windows ARP table. Devices that ignore ping still answer ARP, so the sweep
/// populates the table even when the pings themselves "fail".
/// Limitation: only sees the VLAN/subnet this PC is on.
/// </summary>
public sealed class NetworkScanner
{
    private const int MaxHostsPerSubnet = 1024; // refuse to sweep anything bigger than a /22
    private const int PingTimeoutMs = 750;
    private const int MaxConcurrentPings = 128;

    public sealed record LocalSubnet(IPAddress LocalIp, int PrefixLength, uint Network, uint Mask, string? LocalMac)
    {
        public override string ToString() => $"{ToIp(Network)}/{PrefixLength}";
        public bool Contains(IPAddress ip) => (ToUInt(ip) & Mask) == Network;
    }

    public static IReadOnlyList<LocalSubnet> GetLocalSubnets()
    {
        var result = new List<LocalSubnet>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var props = nic.GetIPProperties();
            if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork)) continue;

            var mac = nic.GetPhysicalAddress().GetAddressBytes();
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var prefix = ua.PrefixLength;
                if (prefix is < 8 or > 30) continue;
                var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
                var network = ToUInt(ua.Address) & mask;
                result.Add(new LocalSubnet(ua.Address, prefix, network, mask,
                    mac.Length == 6 ? MacAddress.FromBytes(mac) : null));
            }
        }
        return result;
    }

    /// <summary>IPv4 default gateways of active adapters (i.e. the router's address on this subnet).</summary>
    public static IReadOnlySet<string> GetGatewayIps() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().GatewayAddresses)
            .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
            .Select(g => g.Address.ToString())
            .ToHashSet();

    public async Task<IReadOnlyList<ScanHit>> ScanAsync(CancellationToken ct = default)
    {
        var subnets = GetLocalSubnets();
        var hits = new Dictionary<string, ScanHit>();

        foreach (var subnet in subnets)
        {
            var hostCount = (int)Math.Min(~subnet.Mask - 1, MaxHostsPerSubnet);
            if (hostCount <= 0) continue;

            using var gate = new SemaphoreSlim(MaxConcurrentPings);
            var tasks = Enumerable.Range(1, hostCount).Select(async i =>
            {
                var ip = ToIp(subnet.Network + (uint)i);
                if (ip.Equals(subnet.LocalIp)) return;
                await gate.WaitAsync(ct);
                try
                {
                    using var ping = new Ping();
                    await ping.SendPingAsync(ip, TimeSpan.FromMilliseconds(PingTimeoutMs), cancellationToken: ct);
                }
                catch (PingException) { /* unreachable is fine; ARP is what we want */ }
                finally { gate.Release(); }
            });
            await Task.WhenAll(tasks);

            foreach (var (ip, mac) in ReadArpTable())
            {
                if (!subnet.Contains(ip)) continue;
                hits[mac] = new ScanHit(mac, ip.ToString(), false);
            }

            if (subnet.LocalMac is { } self)
                hits[self] = new ScanHit(self, subnet.LocalIp.ToString(), true);
        }
        return hits.Values.ToList();
    }

    public static async Task<string?> TryResolveHostNameAsync(string ip, TimeSpan timeout)
    {
        try
        {
            var lookup = Dns.GetHostEntryAsync(ip);
            if (await Task.WhenAny(lookup, Task.Delay(timeout)) != lookup) return null;
            var name = lookup.Result.HostName;
            if (string.IsNullOrWhiteSpace(name) || name == ip) return null;
            return name.Split('.')[0]; // "connors-pc.localdomain" -> "connors-pc"
        }
        catch { return null; }
    }

    // ---- ARP table via iphlpapi GetIpNetTable ----

    // MIB_IPNETROW: dwIndex(4) dwPhysAddrLen(4) bPhysAddr[8] dwAddr(4) dwType(4) = 24 bytes
    private const int RowSize = 24;
    private const int ErrorInsufficientBuffer = 122;
    private const int TypeDynamic = 3, TypeStatic = 4;

    [DllImport("iphlpapi.dll")]
    private static extern int GetIpNetTable(IntPtr pIpNetTable, ref int pdwSize, bool bOrder);

    private static List<(IPAddress Ip, string Mac)> ReadArpTable()
    {
        var entries = new List<(IPAddress, string)>();
        int size = 0;
        int rc = GetIpNetTable(IntPtr.Zero, ref size, false);
        for (int attempt = 0; attempt < 3 && rc == ErrorInsufficientBuffer; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                rc = GetIpNetTable(buffer, ref size, false);
                if (rc != 0) continue; // table grew; retry with the new size
                int count = Marshal.ReadInt32(buffer);
                for (int i = 0; i < count; i++)
                {
                    var row = buffer + 4 + i * RowSize;
                    int macLen = Marshal.ReadInt32(row, 4);
                    int type = Marshal.ReadInt32(row, 20);
                    if (macLen != 6 || (type != TypeDynamic && type != TypeStatic)) continue;

                    var mac = new byte[6];
                    Marshal.Copy(row + 8, mac, 0, 6);
                    if (!MacAddress.IsUsableUnicast(mac)) continue;

                    var ip = new byte[4];
                    Marshal.Copy(row + 16, ip, 0, 4);
                    entries.Add((new IPAddress(ip), MacAddress.FromBytes(mac)));
                }
                return entries;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return entries;
    }

    private static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    private static IPAddress ToIp(uint v) =>
        new([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
}

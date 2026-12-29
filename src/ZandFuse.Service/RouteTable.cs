using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ZandFuse.Service;

/// <summary>
/// Reads Windows' own routing table. Anything more specific than "the whole internet" (home network,
/// office VPN, localhost) must keep winning over our steering, so those routes are mirrored on top.
/// </summary>
internal static unsafe partial class RouteTable
{
    internal readonly record struct Entry(IPAddress Network, int Prefix, ulong Luid, uint Metric);

    [LibraryImport("iphlpapi.dll")] private static partial uint GetIpForwardTable2(ushort family, out byte* table);
    [LibraryImport("iphlpapi.dll")] private static partial void FreeMibTable(byte* table);

    private const int RowSize = 104;

    public static List<Entry> Specific(bool v6, Func<ulong, bool> isPrimary)
    {
        var best = new Dictionary<(IPAddress, int), Entry>();
        if (GetIpForwardTable2((ushort)(v6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork), out byte* table) != 0) return [];
        try
        {
            uint count = *(uint*)table;
            for (uint i = 0; i < count; i++)
            {
                byte* row = table + 8 + i * RowSize;
                ulong luid = *(ulong*)row;
                int prefix = row[40];
                uint metric = *(uint*)(row + 84);
                IPAddress network = v6 ? new IPAddress(new ReadOnlySpan<byte>(row + 12 + 8, 16)) : new IPAddress(new ReadOnlySpan<byte>(row + 12 + 4, 4));
                byte head = network.GetAddressBytes()[0];
                if (prefix == 0) continue;
                if (v6 ? (head & 0xE0) != 0x20 : head >= 224) continue;      // v6 steering only touches 2000::/3; skip multicast and broadcast
                var entry = new Entry(network, prefix, luid, metric);
                if (!best.TryGetValue((network, prefix), out var known) || (isPrimary(luid) && !isPrimary(known.Luid)) || (isPrimary(luid) == isPrimary(known.Luid) && metric < known.Metric))
                    best[(network, prefix)] = entry;
            }
        }
        finally { FreeMibTable(table); }
        return [.. best.Values.OrderBy(e => e.Prefix).ThenBy(e => e.Network.ToString(), StringComparer.Ordinal)];
    }

    /// <summary>Private ranges that have no specific route still belong to the main connection's network.</summary>
    public static readonly (IPAddress network, int prefix)[] PrivateV4 =
    [
        (IPAddress.Parse("10.0.0.0"), 8), (IPAddress.Parse("172.16.0.0"), 12), (IPAddress.Parse("192.168.0.0"), 16),
        (IPAddress.Parse("100.64.0.0"), 10), (IPAddress.Parse("169.254.0.0"), 16),
    ];

    public static bool IsPrivate(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b.Length == 4 && (b[0] is 10 or 127 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] is >= 64 and < 128) || (b[0] == 169 && b[1] == 254));
    }
}

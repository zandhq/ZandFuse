using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ZandFuse.Core.Links;

public enum LinkKind { Ethernet, WiFi, Phone, Cellular, Vpn, Other }

public enum LinkHealth { Checking, Online, SignInNeeded, Offline }

/// <summary>One way out to the internet: an adapter that is up and has a gateway.</summary>
public sealed record Link
{
    /// <summary>Adapter GUID. Stable across reboots and reconnects.</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? NetworkName { get; init; }
    public string Description { get; init; } = "";
    public LinkKind Kind { get; init; }
    public int IfIndex { get; init; }
    public ulong Luid { get; init; }
    public required IPAddress IPv4 { get; init; }
    public IPAddress? IPv6 { get; init; }
    public IPAddress? Gateway { get; init; }
    public IPAddress[] Dns { get; init; } = [];
    public bool Metered { get; init; }
    public bool CaptivePortal { get; init; }
    public long SpeedBitsPerSecond { get; init; }

    /// <summary>For screenshots: titles leave out the name of the network.</summary>
    public static bool HideNetworkNames { get; set; }

    public string Title => HideNetworkNames || string.IsNullOrWhiteSpace(NetworkName) || NetworkName == Name ? Name : $"{NetworkName} ({Name})";

    /// <summary>A title that was written down earlier, without the network's name if names are hidden now.</summary>
    public static string Shown(string title) => HideNetworkNames && title.EndsWith(')') && title.LastIndexOf(" (", StringComparison.Ordinal) is > 0 and var at ? title[(at + 2)..^1] : title;

    /// <summary>Changes whenever sockets bound to the old addresses can no longer be trusted.</summary>
    public string BindingKey => $"{Id}|{IfIndex}|{IPv4}|{IPv6}";
}

public static partial class LinkDiscovery
{
    [LibraryImport("iphlpapi.dll")]
    private static partial uint ConvertInterfaceIndexToLuid(uint index, out ulong luid);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetBestInterface(uint destination, out uint index);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint SendARP(uint destination, uint source, Span<byte> mac, ref uint length);

    public static IReadOnlyList<Link> Scan()
    {
        var profiles = ReadProfiles();
        var links = new List<Link>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var ip = ni.GetIPProperties();
                var v4 = ip.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocal(a.Address))?.Address;
                if (v4 is null) continue;

                var kind = Classify(ni);
                var gateway = ip.GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
                // VPN tunnels route without a gateway address; anything else without one is just a LAN.
                if (gateway is null && kind != LinkKind.Vpn) continue;

                int index = ip.GetIPv4Properties().Index;
                if (ConvertInterfaceIndexToLuid((uint)index, out ulong luid) != 0) continue;

                bool hasV6Gateway = ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetworkV6);
                var v6 = hasV6Gateway
                    ? ip.UnicastAddresses.Select(a => a.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6 && (a.GetAddressBytes()[0] & 0xE0) == 0x20)
                    : null;

                string id = NormalizeId(ni.Id);
                profiles.TryGetValue(id, out var profile);
                links.Add(new Link
                {
                    Id = id,
                    Name = ni.Name,
                    NetworkName = kind is LinkKind.WiFi or LinkKind.Cellular ? profile?.Name : null,
                    Description = ni.Description,
                    Kind = kind,
                    IfIndex = index,
                    Luid = luid,
                    IPv4 = v4,
                    IPv6 = v6,
                    Gateway = gateway,
                    Dns = [.. ip.DnsAddresses.Where(d => d.AddressFamily == AddressFamily.InterNetwork)],
                    Metered = profile?.Metered ?? false,
                    CaptivePortal = profile?.Captive ?? false,
                    SpeedBitsPerSecond = ni.Speed,
                });
            }
            catch (NetworkInformationException) { /* adapter vanished while we were reading it */ }
        }
        return [.. links.OrderBy(l => l.Kind).ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The adapter Windows would use on its own for ordinary traffic.</summary>
    public static int PrimaryIfIndex() => GetBestInterface(0x08080808, out uint index) == 0 ? (int)index : -1;

    /// <summary>
    /// Groups links that sit behind the same router, which means they share one internet line
    /// and combining them cannot go faster than that line.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<Link>> SharedRouters(IEnumerable<Link> links)
    {
        var byRouter = new Dictionary<string, List<Link>>();
        Span<byte> mac = stackalloc byte[8];
        foreach (var link in links)
        {
            if (link.Gateway is null || link.Kind == LinkKind.Vpn) continue;
            uint length = 6;
            uint result = SendARP(BitConverter.ToUInt32(link.Gateway.GetAddressBytes()), BitConverter.ToUInt32(link.IPv4.GetAddressBytes()), mac, ref length);
            if (result != 0 || length < 6) continue;
            string key = Convert.ToHexString(mac[..6]);
            if (!byRouter.TryGetValue(key, out var group)) byRouter[key] = group = [];
            group.Add(link);
        }
        return [.. byRouter.Values.Where(g => g.Count > 1)];
    }

    public static string NormalizeId(string id) => id.Trim('{', '}').ToUpperInvariant();

    private static bool IsLinkLocal(IPAddress a) { var b = a.GetAddressBytes(); return b[0] == 169 && b[1] == 254; }

    private static readonly string[] PhoneMarks = ["Remote NDIS", "Apple Mobile Device", "UsbNcm", "Android", "RNDIS", "Samsung Mobile USB", "iPhone"];
    private static readonly string[] VpnMarks = ["WireGuard", "Wintun", "WireSock", "TAP-", "OpenVPN", "Tailscale", "ZeroTier", "NordLynx", "Mullvad", "ProtonVPN", "VPN", "Cloudflare WARP", "AnyConnect", "Fortinet"];

    private static LinkKind Classify(NetworkInterface ni)
    {
        string text = ni.Description + " " + ni.Name;
        if (VpnMarks.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase))) return LinkKind.Vpn;
        if (PhoneMarks.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase))) return LinkKind.Phone;
        return ni.NetworkInterfaceType switch
        {
            NetworkInterfaceType.Wireless80211 => LinkKind.WiFi,
            NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => LinkKind.Cellular,
            NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel or (NetworkInterfaceType)53 => LinkKind.Vpn,
            NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet => LinkKind.Ethernet,
            _ => LinkKind.Other,
        };
    }

    private sealed record Profile(string? Name, bool Metered, bool Captive);

    private static Dictionary<string, Profile> ReadProfiles()
    {
        var map = new Dictionary<string, Profile>();
        try
        {
            foreach (var p in Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles())
            {
                try
                {
                    // The list includes every saved Wi-Fi network; only a connected one describes the link.
                    var level = p.GetNetworkConnectivityLevel();
                    if (p.NetworkAdapter is null || level == Windows.Networking.Connectivity.NetworkConnectivityLevel.None) continue;
                    var cost = p.GetConnectionCost();
                    bool metered = cost is not null && cost.NetworkCostType is Windows.Networking.Connectivity.NetworkCostType.Fixed or Windows.Networking.Connectivity.NetworkCostType.Variable;
                    bool captive = level == Windows.Networking.Connectivity.NetworkConnectivityLevel.ConstrainedInternetAccess;
                    map[NormalizeId(p.NetworkAdapter.NetworkAdapterId.ToString())] = new Profile(p.ProfileName, metered, captive);
                }
                catch (Exception e) when (e is COMException or InvalidOperationException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is COMException or TypeInitializationException or UnauthorizedAccessException) { /* names and cost are cosmetic */ }
        return map;
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ZandFuse.Core.Links;

/// <summary>Opens sockets that are guaranteed to leave through one chosen link.</summary>
public static class LinkSocket
{
    private const int IP_UNICAST_IF = 31, IPV6_UNICAST_IF = 31;

    public static Socket Create(Link link, AddressFamily family, SocketType type, ProtocolType protocol)
    {
        var socket = new Socket(family, type, protocol);
        try
        {
            if (family == AddressFamily.InterNetwork)
            {
                // Network byte order for IPv4, host byte order for IPv6. Not a typo: that is the API.
                socket.SetRawSocketOption(0, IP_UNICAST_IF, BitConverter.GetBytes(IPAddress.HostToNetworkOrder(link.IfIndex)));
                socket.Bind(new IPEndPoint(link.IPv4, 0));
            }
            else
            {
                socket.SetRawSocketOption(41, IPV6_UNICAST_IF, BitConverter.GetBytes(link.IfIndex));
                socket.Bind(new IPEndPoint(link.IPv6 ?? throw new SocketException((int)SocketError.AddressFamilyNotSupported), 0));
            }
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    public static async Task<Socket> ConnectAsync(Link link, string host, int port, CancellationToken ct)
    {
        var addresses = await LinkDns.ResolveAsync(link, host, ct).ConfigureAwait(false);
        Exception? last = null;
        foreach (var address in addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork || link.IPv6 is not null || IPAddress.IsLoopback(a)).Take(4))
        {
            Socket? socket = null;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(6));
            try
            {
                // This PC itself is not reachable from a network card, so such an address needs an ordinary socket.
                bool here = IPAddress.IsLoopback(address) && !IPAddress.IsLoopback(link.IPv4);
                socket = here ? new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) : Create(link, address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                socket.NoDelay = true;
                await socket.ConnectAsync(new IPEndPoint(address, port), attempt.Token).ConfigureAwait(false);
                return socket;
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException)
            {
                socket?.Dispose();
                ct.ThrowIfCancellationRequested();
                last = e;
            }
        }
        throw last as SocketException ?? new SocketException((int)(last is null ? SocketError.HostNotFound : SocketError.TimedOut));
    }
}

/// <summary>
/// Resolves names through the DNS servers of the link itself, so a CDN hands out a server that is
/// close to that link, and a dead main connection cannot stall lookups for the healthy ones.
/// </summary>
public static class LinkDns
{
    private static readonly ConcurrentDictionary<(string link, string host), (IPAddress[] addresses, long expires)> Cache = new();

    public static async Task<IPAddress[]> ResolveAsync(Link link, string host, CancellationToken ct)
    {
        host = host.Trim('[', ']');
        if (IPAddress.TryParse(host, out var literal)) return [literal];
        var key = (link.BindingKey, host.ToLowerInvariant());
        if (Cache.TryGetValue(key, out var hit) && hit.expires > Environment.TickCount64) return hit.addresses;

        var found = new List<IPAddress>();
        int ttl = 60;
        if (host.Contains('.') && !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var server in link.Dns.Take(2))
            {
                try
                {
                    var (a, seconds) = await QueryAsync(link, server, host, 1, ct).ConfigureAwait(false);
                    if (link.IPv6 is not null)
                    {
                        try { found.AddRange((await QueryAsync(link, server, host, 28, ct).ConfigureAwait(false)).addresses); }
                        catch (Exception e) when (e is SocketException or OperationCanceledException or InvalidDataException) { ct.ThrowIfCancellationRequested(); }
                    }
                    found.AddRange(a);
                    ttl = seconds;
                    if (found.Count > 0) break;
                }
                catch (Exception e) when (e is SocketException or OperationCanceledException or InvalidDataException) { ct.ThrowIfCancellationRequested(); }
            }
        }
        if (found.Count == 0) found.AddRange(await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false));

        var result = found.Distinct().ToArray();
        Cache[key] = (result, Environment.TickCount64 + Math.Clamp(ttl, 20, 300) * 1000L);
        return result;
    }

    private static async Task<(List<IPAddress> addresses, int ttl)> QueryAsync(Link link, IPAddress server, string host, ushort type, CancellationToken ct)
    {
        ushort id = (ushort)RandomNumberGenerator.GetInt32(1, 65536);
        byte[] query = BuildQuery(id, new System.Globalization.IdnMapping().GetAscii(host), type);
        using var socket = LinkSocket.Create(link, AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await socket.ConnectAsync(new IPEndPoint(server, 53), ct).ConfigureAwait(false);
        var buffer = new byte[1500];
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await socket.SendAsync(query, ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(1200);
            try
            {
                while (true)
                {
                    int n = await socket.ReceiveAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (n > 12 && (buffer[0] << 8 | buffer[1]) == id) return Parse(buffer.AsSpan(0, n), type);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt == 0) { }
        }
        throw new SocketException((int)SocketError.TimedOut);
    }

    internal static byte[] BuildQuery(ushort id, string host, ushort type)
    {
        var m = new MemoryStream();
        m.Write([(byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
        foreach (string label in host.TrimEnd('.').Split('.'))
        {
            byte[] b = Encoding.ASCII.GetBytes(label);
            if (b.Length is 0 or > 63) throw new InvalidDataException("Bad host name");
            m.WriteByte((byte)b.Length);
            m.Write(b);
        }
        m.Write([0, (byte)(type >> 8), (byte)type, 0, 1]);
        return m.ToArray();
    }

    internal static (List<IPAddress>, int) Parse(ReadOnlySpan<byte> p, ushort type)
    {
        try
        {
            if ((p[3] & 0x0F) != 0) throw new InvalidDataException("DNS error " + (p[3] & 0x0F));
            int questions = p[4] << 8 | p[5], answers = p[6] << 8 | p[7], o = 12, ttl = 300;
            for (int i = 0; i < questions; i++) o = SkipName(p, o) + 4;
            var list = new List<IPAddress>();
            for (int i = 0; i < answers; i++)
            {
                o = SkipName(p, o);
                int t = p[o] << 8 | p[o + 1];
                int seconds = p[o + 4] << 24 | p[o + 5] << 16 | p[o + 6] << 8 | p[o + 7];
                int length = p[o + 8] << 8 | p[o + 9];
                o += 10;
                if (t == type && length is 4 or 16) { list.Add(new IPAddress(p.Slice(o, length))); ttl = Math.Min(ttl, Math.Max(0, seconds)); }
                o += length;
            }
            return (list, ttl);
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException) { throw new InvalidDataException("Malformed DNS reply", e); }
    }

    private static int SkipName(ReadOnlySpan<byte> p, int o)
    {
        while (true)
        {
            byte n = p[o];
            if (n == 0) return o + 1;
            if ((n & 0xC0) == 0xC0) return o + 2;
            o += n + 1;
        }
    }
}

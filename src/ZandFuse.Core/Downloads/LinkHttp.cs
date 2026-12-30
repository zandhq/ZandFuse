using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using ZandFuse.Core.Links;

namespace ZandFuse.Core.Downloads;

/// <summary>HTTP over a chosen link: one client per link, every socket pinned to that adapter.</summary>
public sealed class LinkHttp : IDisposable
{
    public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) ZandFuse/1.3";

    private readonly ConcurrentDictionary<string, HttpClient> _clients = new();

    private HttpClient Client(Link link) => _clients.GetOrAdd(link.BindingKey, _ =>
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,             // followed by hand so cookies never reach another site
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = int.MaxValue,
            MaxResponseDrainSize = 64 << 10,       // the default downloads up to 1 MB for nothing after every request that is cut short
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            ConnectCallback = async (context, ct) =>
            {
                var socket = await LinkSocket.ConnectAsync(link, context.DnsEndPoint.Host, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    });

    /// <summary>
    /// Sends a GET and returns once headers are in. <paramref name="to"/> is exclusive.
    /// <paramref name="origin"/> is the site the headers belong to: cookies and sign-ins go there and nowhere else,
    /// also when <paramref name="uri"/> is an address remembered from an earlier redirect.
    /// </summary>
    public async Task<(HttpResponseMessage response, Uri final)> GetAsync(Link link, Uri origin, Uri uri, IReadOnlyDictionary<string, string>? headers, long? from, long? to, CancellationToken ct)
    {
        var client = Client(link);
        for (int hop = 0; hop < 12; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "*/*");
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            if (headers is not null)
            {
                bool sameSite = uri.Host.Equals(origin.Host, StringComparison.OrdinalIgnoreCase) && (uri.Port == origin.Port || (origin.IsDefaultPort && uri.IsDefaultPort)) && (uri.Scheme == origin.Scheme || uri.Scheme == Uri.UriSchemeHttps);
                foreach (var (name, value) in headers)
                {
                    if (!sameSite && (name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))) continue;
                    request.Headers.Remove(name);
                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }
            if (from is not null) request.Headers.Range = new RangeHeaderValue(from, to is null ? null : to - 1);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            HttpResponseMessage response;
            try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The server did not answer in time."); }

            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                response.Dispose();
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) throw new HttpRequestException("The server redirected to an unsupported address.");
                continue;
            }
            return (response, uri);
        }
        throw new HttpRequestException("The server keeps redirecting in circles.");
    }

    /// <summary>Drops clients of links that are gone or changed address.</summary>
    public void Trim(IEnumerable<Link> current)
    {
        var keep = current.Select(l => l.BindingKey).ToHashSet();
        foreach (var key in _clients.Keys) if (!keep.Contains(key) && _clients.TryRemove(key, out var old)) old.Dispose();
    }

    public void Dispose() { foreach (var c in _clients.Values) c.Dispose(); _clients.Clear(); }
}

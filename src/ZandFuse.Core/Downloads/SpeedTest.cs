using System.Diagnostics;
using System.Net.Sockets;
using ZandFuse.Core.Links;

namespace ZandFuse.Core.Downloads;

/// <summary>Where the speed test gets its data. Several files are used side by side.</summary>
public sealed record SpeedServer(string Id, string Name, string Group, params Uri[] Files)
{
    public string Hosts => string.Join(", ", Files.Select(f => f.Host).Distinct());
}

/// <summary>A server the person added: any large file on the web.</summary>
public sealed record CustomServer
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Url { get; init; }
}

public static class SpeedServers
{
    public const string World = "Worldwide", Iran = "Iran", Own = "Your servers";

    /// <summary>Smaller files end before a fast line has reached its full speed.</summary>
    public const long SmallestFile = 5_000_000;

    private static readonly Uri Cloudflare = new("https://speed.cloudflare.com/__down?bytes=25000000"), Hetzner = new("https://fsn1-speed.hetzner.com/100MB.bin");
    private static readonly Uri[] Google = [new("https://dl.google.com/linux/direct/google-chrome-stable_current_amd64.deb"), new("https://redirector.gvt1.com/edgedl/android/repository/commandlinetools-win-11076708_latest.zip")];
    // Public Ubuntu mirrors inside Iran. Each one keeps this large index file at the same place.
    private static readonly Uri Arvan = new("https://mirror.arvancloud.ir/ubuntu/ls-lR.gz"), Fama = new("https://mirror.famaserver.com/archive/ls-lR.gz"), Mobin = new("https://ubuntu.mobinhost.com/ubuntu/ls-lR.gz"), Sindad = new("https://ir.ubuntu.sindad.cloud/ubuntu/ls-lR.gz");

    public static readonly IReadOnlyList<SpeedServer> BuiltIn =
    [
        // Some internet lines stall on particular networks, so one server alone could make a good line look dead.
        new("auto", "Automatic", World, Cloudflare, Hetzner, Google[0]),
        new("google", "Google", World, Google),
        new("cloudflare", "Cloudflare", World, Cloudflare),
        new("hetzner", "Hetzner, Germany", World, Hetzner),
        new("iran", "Iran (automatic)", Iran, Arvan, Fama, Mobin, Sindad),
        new("ir-arvan", "ArvanCloud", Iran, Arvan),
        new("ir-fama", "FamaServer", Iran, Fama),
        new("ir-mobin", "MobinHost", Iran, Mobin),
        new("ir-sindad", "Sindad", Iran, Sindad),
        new("ir-pars", "Pars.host", Iran, new Uri("https://ubuntu.pars.host/ls-lR.gz")),
        new("ir-parsvds", "ParsVDS", Iran, new Uri("https://ubuntu.parsvds.com/ubuntu/ls-lR.gz")),
        new("ir-amin", "AminIDC", Iran, new Uri("https://mirror.aminidc.com/ubuntu/ls-lR.gz")),
    ];

    public static IEnumerable<SpeedServer> All(IEnumerable<CustomServer> own) =>
        BuiltIn.Concat(own.Where(o => IsWebAddress(o.Url)).Select(o => new SpeedServer(o.Id, o.Name, Own, new Uri(o.Url))));

    /// <summary>The chosen server, or the automatic one if that server no longer exists.</summary>
    public static SpeedServer Find(string? id, IEnumerable<CustomServer> own) => All(own).FirstOrDefault(s => s.Id == id) ?? BuiltIn[0];

    public static bool IsWebAddress(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";
}

public sealed record SpeedResult(string LinkId, string Title, double BytesPerSecond);

/// <summary>Measures each link alone, then all of them together.</summary>
public static class SpeedTest
{
    public static async Task<(List<SpeedResult> each, double combined)> RunAsync(IReadOnlyList<Link> links, SpeedServer server, IProgress<(string stage, double bytesPerSecond)>? progress, CancellationToken ct, double seconds = 4)
    {
        using var http = new LinkHttp();
        // One short round nobody sees. Without it the first line would be measured cold (name lookups, empty server caches)
        // and "all together" warm, which makes combining look better than it is.
        await MeasureAsync(http, links, server, "Getting ready", null, 0.4, ct).ConfigureAwait(false);
        var each = new List<SpeedResult>();
        foreach (var link in links) each.Add(new SpeedResult(link.Id, link.Title, await MeasureAsync(http, [link], server, link.Title, progress, seconds, ct).ConfigureAwait(false)));
        double combined = links.Count > 1 ? await MeasureAsync(http, links, server, "All together", progress, seconds, ct).ConfigureAwait(false) : each.Sum(e => e.BytesPerSecond);
        return (each, combined);
    }

    /// <summary>Milliseconds until the server answers a connection, over whichever link is quickest. Null when it does not.</summary>
    public static async Task<double?> PingAsync(IReadOnlyList<Link> links, SpeedServer server, CancellationToken ct)
    {
        var tries = links.SelectMany(link => server.Files.Select(file => TryAsync(link, file))).ToList();
        var times = await Task.WhenAll(tries).ConfigureAwait(false);
        return times.Where(t => t is not null).Min();

        async Task<double?> TryAsync(Link link, Uri file)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(4000);
            try
            {
                await LinkDns.ResolveAsync(link, file.IdnHost, timeout.Token).ConfigureAwait(false); // the name lookup is not part of the distance
                double best = double.MaxValue;
                for (int i = 0; i < 2; i++)
                {
                    var clock = Stopwatch.StartNew();
                    using var socket = await LinkSocket.ConnectAsync(link, file.IdnHost, file.Port, timeout.Token).ConfigureAwait(false);
                    best = Math.Min(best, clock.Elapsed.TotalMilliseconds);
                }
                return best;
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or IOException) { return null; }
        }
    }

    private static async Task<double> MeasureAsync(LinkHttp http, IReadOnlyList<Link> links, SpeedServer server, string stage, IProgress<(string, double)>? progress, double seconds, CancellationToken ct)
    {
        long bytes = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int perLink = (int)Math.Ceiling(8.0 / server.Files.Length) * server.Files.Length; // the same number for every file
        var workers = links.SelectMany(link => Enumerable.Range(0, perLink).Select(worker => Task.Run(async () =>
        {
            var buffer = new byte[128 << 10];
            var source = server.Files[worker % server.Files.Length];
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var (response, _) = await http.GetAsync(link, source, source, null, null, null, stop.Token).ConfigureAwait(false);
                    using (response)
                    {
                        if (!response.IsSuccessStatusCode) { await Task.Delay(500, stop.Token).ConfigureAwait(false); continue; }
                        await using var body = await response.Content.ReadAsStreamAsync(stop.Token).ConfigureAwait(false);
                        int n;
                        while ((n = await body.ReadAsync(buffer, stop.Token).ConfigureAwait(false)) > 0) Interlocked.Add(ref bytes, n);
                    }
                }
                catch (Exception e) when (e is IOException or HttpRequestException or SocketException) { try { await Task.Delay(300, stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { } }
                catch (OperationCanceledException) { }
            }
        }, CancellationToken.None))).ToArray();
        double result = 0;
        try
        {
            await Task.Delay(seconds < 1 ? 600 : 2000, ct).ConfigureAwait(false); // let the connections reach full speed first
            long begin = Interlocked.Read(ref bytes);
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                result = (Interlocked.Read(ref bytes) - begin) / clock.Elapsed.TotalSeconds;
                progress?.Report((stage, result));
            }
        }
        finally { stop.Cancel(); await Task.WhenAll(workers).ConfigureAwait(false); }
        return result;
    }
}

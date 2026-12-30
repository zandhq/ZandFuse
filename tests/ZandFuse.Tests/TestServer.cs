using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ZandFuse.Core.Downloads;
using ZandFuse.Core.Links;

namespace ZandFuse.Tests;

/// <summary>
/// A small HTTP server that treats every client address as a separate internet line with its own
/// speed cap. The fake links connect from 127.0.0.2, 127.0.0.3, ... so each one is told apart.
/// </summary>
internal sealed class TestServer : IDisposable
{
    public sealed class Line { public readonly RateLimiter Rate = new(); public long Bytes; public int Open, MaxOpen; public volatile bool Dead; public string? ETag; public volatile bool Stall; }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<string, Line> _lines = new();
    private readonly CancellationTokenSource _stop = new();

    public byte[] Data { get; }
    public bool Ranges = true;
    public bool SendLength = true;
    public int ConnectionLimit = int.MaxValue;
    public string ETag = "\"v1\"";
    public string? Disposition;
    public string? RedirectTo;
    public int FailFirst;
    public int Port { get; }
    public ConcurrentQueue<string> Requests { get; } = new();
    private int _open;

    public string Url(string path = "/file.bin", string host = "127.0.0.1") => $"http://{host}:{Port}{path}";
    public Line this[string address] => _lines.GetOrAdd(address, _ => new Line());
    public long TotalBytes => _lines.Values.Sum(l => l.Bytes);

    public TestServer(int size, int seed = 1) : this(Noise(size, seed)) { }

    private static byte[] Noise(int size, int seed) { var b = new byte[size]; new Random(seed).NextBytes(b); return b; }

    public TestServer(byte[] data)
    {
        Data = data;
        _listener.Start(200);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try { while (true) { var c = await _listener.AcceptTcpClientAsync(_stop.Token); _ = Task.Run(() => ServeAsync(c)); } }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var line = this[((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString()];
        Interlocked.Increment(ref _open);
        int now = Interlocked.Increment(ref line.Open);
        if (now > line.MaxOpen) line.MaxOpen = now;
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.Latin1, false, 4096, true);
                while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } first)
                {
                    if (line.Dead) return;
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } h) { int c = h.IndexOf(':'); headers[h[..c]] = h[(c + 1)..].Trim(); }
                    Requests.Enqueue($"{first} host={headers.GetValueOrDefault("Host")} cookie={headers.GetValueOrDefault("Cookie")} auth={headers.GetValueOrDefault("Authorization")}");
                    if (!await AnswerAsync(stream, line, headers)) return;
                }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
        finally { Interlocked.Decrement(ref _open); Interlocked.Decrement(ref line.Open); }
    }

    private async Task<bool> AnswerAsync(NetworkStream stream, Line line, Dictionary<string, string> headers)
    {
        async Task Send(string head) => await stream.WriteAsync(Encoding.UTF8.GetBytes(head + "\r\n"), _stop.Token);
        if (RedirectTo is not null) { await Send($"HTTP/1.1 302 Found\r\nLocation: {RedirectTo}\r\nContent-Length: 0\r\n"); return true; }
        if (Volatile.Read(ref _open) > ConnectionLimit) { await Send("HTTP/1.1 429 Too Many Requests\r\nRetry-After: 1\r\nContent-Length: 0\r\nConnection: close\r\n"); return false; }
        if (Interlocked.Decrement(ref FailFirst) >= 0) { await Send("HTTP/1.1 500 Oops\r\nContent-Length: 0\r\n"); return true; }

        long from = 0, to = Data.Length;
        bool partial = false;
        if (Ranges && headers.TryGetValue("Range", out var range))
        {
            var p = range["bytes=".Length..].Split('-');
            from = long.Parse(p[0]);
            if (p[1].Length > 0) to = Math.Min(Data.Length, long.Parse(p[1]) + 1);
            partial = true;
        }
        string extra = $"ETag: {line.ETag ?? ETag}\r\n" + (Disposition is null ? "" : $"Content-Disposition: {Disposition}\r\n");
        bool close = !SendLength;
        if (partial) await Send($"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {from}-{to - 1}/{Data.Length}\r\nContent-Length: {to - from}\r\n{extra}");
        else await Send("HTTP/1.1 200 OK\r\n" + (SendLength ? $"Content-Length: {Data.Length}\r\n" : "Connection: close\r\n") + extra);

        while (from < to)
        {
            if (line.Dead) return false;
            while (line.Stall) await Task.Delay(50, _stop.Token);
            int n = (int)Math.Min(16 << 10, to - from);
            await line.Rate.TakeAsync(n, _stop.Token);
            await stream.WriteAsync(Data.AsMemory((int)from, n), _stop.Token);
            Interlocked.Add(ref line.Bytes, n);
            from += n;
        }
        return !close;
    }

    public void Dispose() { _stop.Cancel(); _listener.Stop(); }
}

/// <summary>A download manager wired to simulated links and a temporary folder.</summary>
internal sealed class Rig : IAsyncDisposable
{
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "zandfuse-tests", Guid.NewGuid().ToString("N")[..8]);
    public LinkMonitor Links { get; }
    public DownloadManager Manager { get; private set; }
    public ZandFuse.Core.Routing.RoutingConfig Config { get; set; } = new();
    /// <summary>Bytes per line this month.</summary>
    public ConcurrentDictionary<string, long> Used { get; } = new();
    public long UsedBy(string link) => Used.GetValueOrDefault(link);
    private volatile Link[] _present;
    private readonly DownloadSettings _settings;

    public Rig(int links = 2, Func<DownloadSettings, DownloadSettings>? change = null)
    {
        Directory.CreateDirectory(Folder);
        _present = [.. Enumerable.Range(0, links).Select(Fake)];
        Links = new LinkMonitor(() => _present, probe: false);
        _settings = new DownloadSettings { Folder = Folder, SortIntoFolders = false };
        if (change is not null) _settings = change(_settings);
        Manager = Create();
    }

    public static Link Fake(int i) => new() { Id = $"00000000-0000-0000-0000-00000000000{i + 1}", Name = $"Line {i + 1}", IPv4 = IPAddress.Parse($"127.0.0.{i + 2}"), IfIndex = 1 };
    private DownloadManager Create() => new(Links, () => Config, _settings, Path.Combine(Folder, "state", "downloads.json"), UsedBy);
    public void Present(params int[] links) { _present = [.. links.Select(Fake)]; Links.Rescan(); }
    public async Task RestartAsync() { await Manager.DisposeAsync(); Manager = Create(); }

    public async Task<DownloadState> WaitAsync(DownloadItem item, double seconds = 30)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end && item.State is not (DownloadState.Completed or DownloadState.Failed)) await Task.Delay(30);
        return item.State;
    }

    public async ValueTask DisposeAsync()
    {
        await Manager.DisposeAsync();
        Links.Dispose();
        try { Directory.Delete(Folder, true); } catch (IOException) { }
    }
}

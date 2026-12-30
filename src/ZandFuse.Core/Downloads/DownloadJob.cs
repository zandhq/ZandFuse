using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using ZandFuse.Core.Links;

namespace ZandFuse.Core.Downloads;

/// <summary>A problem worth showing to the person as is.</summary>
public sealed class DownloadException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>This link cannot serve this download (the others still can).</summary>
internal sealed class LinkRefusedException(string message) : Exception(message);

internal sealed class ServerBusyException(TimeSpan? retryAfter) : Exception("The server asked for fewer connections.") { public TimeSpan? RetryAfter { get; } = retryAfter; }

public sealed record ProbeResult(Uri Final, string FileName, long? Size, bool Resumable, string? ETag, DateTimeOffset? LastModified, string? ContentType);

/// <summary>Runs one download from start to finished file.</summary>
internal sealed partial class DownloadJob(DownloadItem item, LinkHttp http, Func<DownloadItem, IReadOnlyList<LinkState>> pool, Func<int> connectionsPerLink, RateLimiter shared, Action save, Action<string> realName)
{
    private sealed class LinkWork
    {
        public required LinkState State;
        public readonly List<(Task task, CancellationTokenSource stop)> Workers = [];
        public int Target = 2;
        public int Cap = int.MaxValue;
        public int Failures;
        public long PauseUntil;
        public string? Refused;
        /// <summary>Where redirects ended for this link. Never shared: signed addresses can be tied to a public IP.</summary>
        public Uri? Final;
        public long Bytes;
        public double Speed;
        public long LastBytes;
    }

    private readonly Dictionary<string, LinkWork> _links = [];
    private readonly RateLimiter _own = new();
    private SegmentMap? _map;
    private SafeFileHandle? _file;
    private long _lastProgress = Environment.TickCount64;
    private string? _lastError;

    public static async Task<ProbeResult> ProbeAsync(LinkHttp http, IReadOnlyList<LinkState> links, string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) throw new DownloadException("That is not a web address (http or https).");
        if (links.Count == 0) throw new DownloadException("No internet connection is available right now.");
        Exception? last = null;
        foreach (var link in links.OrderBy(l => l.LatencyMs ?? 9999))
        {
            try
            {
                var (response, final) = await http.GetAsync(link.Link, uri, uri, headers, 0, 1, ct).ConfigureAwait(false);
                using (response)
                {
                    var h = response.Content.Headers;
                    long? size = null;
                    bool resumable = false;
                    if (response.StatusCode == HttpStatusCode.PartialContent) { size = h.ContentRange?.Length; resumable = size is > 0; }
                    else if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { size = h.ContentRange?.Length; if (size is not 0) throw new DownloadException("The server rejected the request."); }
                    else if (response.IsSuccessStatusCode) size = h.ContentLength;
                    else throw new DownloadException(Explain(response.StatusCode));
                    return new ProbeResult(final, FileNames.From(h, final, uri), size, resumable, response.Headers.ETag is { IsWeak: false } tag ? tag.Tag : null, h.LastModified, h.ContentType?.MediaType);
                }
            }
            catch (Exception e) when (e is HttpRequestException or SocketException or IOException or DownloadException) { last = e; }
        }
        throw last as DownloadException ?? new DownloadException(Friendly(last!), last);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        item.Error = null;
        item.State = DownloadState.Connecting;

        while (pool(item).Count == 0) { item.State = DownloadState.WaitingForInternet; await Task.Delay(1000, ct).ConfigureAwait(false); }
        item.State = DownloadState.Connecting;
        if (!item.Probed)
        {
            var p = await ProbeAsync(http, pool(item), item.Url, item.Headers, ct).ConfigureAwait(false);
            (item.Size, item.Resumable, item.ETag, item.LastModified, item.Probed) = (p.Size, p.Resumable, p.ETag, p.LastModified, true);
            if (item.NameIsGuess && !File.Exists(item.PartPath)) realName(p.FileName);
            item.NameIsGuess = false;
        }

        Directory.CreateDirectory(item.Folder);
        bool fresh = item.Missing is null || !File.Exists(item.PartPath) || !item.Resumable;
        if (fresh) { item.Missing = null; item.Downloaded = 0; item.LinkBytes = []; Array.Clear(item.Map); }
        if (item.Size is { } need)
        {
            long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(item.Folder))!).AvailableFreeSpace;
            if (free < need - item.Downloaded + (16 << 20)) throw new DownloadException($"Not enough disk space: {Format.Bytes(need - item.Downloaded)} needed, {Format.Bytes(free)} free.");
        }

        _file = File.OpenHandle(item.PartPath, fresh ? FileMode.Create : FileMode.Open, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
        try
        {
            if (item.Resumable && item.Size is { } size) await SegmentedAsync(size, ct).ConfigureAwait(false);
            else await SingleAsync(ct).ConfigureAwait(false);
            RandomAccess.FlushToDisk(_file);
        }
        finally { _file.Dispose(); }
        await FinishAsync(ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- many connections over many links

    private async Task SegmentedAsync(long size, CancellationToken ct)
    {
        MarkSparse(_file!);
        RandomAccess.SetLength(_file!, size);
        _map = new SegmentMap(size, item.Missing?.Select(m => (m[0], m[1])));
        item.Downloaded = _map.Done;
        PaintEarlier();
        using var all = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long lastSave = Environment.TickCount64, lastRamp = 0, lastStat = Stopwatch.GetTimestamp();
        try
        {
            while (!_map.Finished)
            {
                ct.ThrowIfCancellationRequested();
                Supervise(all.Token, ref lastRamp);
                await Task.Delay(100, ct).ConfigureAwait(false);

                double seconds = Stopwatch.GetElapsedTime(lastStat).TotalSeconds;
                if (seconds >= 0.5) { lastStat = Stopwatch.GetTimestamp(); Measure(seconds); }
                if (Environment.TickCount64 - lastSave > 5000) { lastSave = Environment.TickCount64; Checkpoint(flush: true); }
                if (_links.Count > 0 && _links.Values.All(l => l.Refused is not null) && _links.Values.All(l => l.Workers.All(w => w.task.IsCompleted)) && pool(item).All(s => _links.ContainsKey(s.Link.Id)))
                    throw new DownloadException(_lastError ?? "The server refused the download.");
                if (Environment.TickCount64 - _lastProgress > 90_000 && item.State != DownloadState.WaitingForInternet && _links.Values.Sum(l => l.Failures) >= 6)
                    throw new DownloadException(_lastError ?? "The download stopped making progress.");
            }
        }
        finally
        {
            all.Cancel();
            await Task.WhenAll(_links.Values.SelectMany(l => l.Workers).Select(w => w.task)).ConfigureAwait(false);
            foreach (var w in _links.Values.SelectMany(l => l.Workers)) w.stop.Dispose();
            Measure(Math.Max(0.1, Stopwatch.GetElapsedTime(lastStat).TotalSeconds)); // count what arrived since the last look
            Checkpoint(flush: true);
            item.Speed = 0;
            item.LinkSpeeds = [];
            item.LinkConnections = [];
        }
    }

    /// <summary>Keeps the right number of workers on every usable link: new links join, dead ones are let go.</summary>
    private void Supervise(CancellationToken ct, ref long lastRamp)
    {
        var usable = pool(item);
        long now = Environment.TickCount64;
        _own.BytesPerSecond = item.SpeedLimit; // also wakes up whoever is waiting under the old one
        bool ramp = now - lastRamp > 400;
        if (ramp) lastRamp = now;
        int wanted = Math.Clamp(item.ConnectionsPerLink ?? connectionsPerLink(), 1, 32);
        long remaining = _map!.Size - _map.Done;

        foreach (var (id, work) in _links)
        {
            var state = usable.FirstOrDefault(u => u.Link.Id == id);
            // Gone, or back with a new address: sockets on the old one are useless.
            if (state is null || state.Link.BindingKey != work.State.Link.BindingKey) foreach (var w in work.Workers) w.stop.Cancel();
            if (state is not null) work.State = state;
            foreach (var done in work.Workers.Where(w => w.task.IsCompleted).ToList()) { done.stop.Dispose(); work.Workers.Remove(done); }
        }
        foreach (var state in usable)
        {
            if (!_links.TryGetValue(state.Link.Id, out var work))
            {
                lock (_links) _links[state.Link.Id] = work = new LinkWork { State = state };
                item.LinkNames[state.Link.Id] = state.Link.Title;
                if (!item.LinkSlots.Contains(state.Link.Id)) item.LinkSlots.Add(state.Link.Id);
            }
            // Fewer parts were chosen in the settings: the rest of their pieces goes to the others.
            foreach (var w in work.Workers.Where(w => !w.stop.IsCancellationRequested).Skip(wanted)) w.stop.Cancel();
            if (work.Refused is not null || now < work.PauseUntil) continue;
            if (ramp && work.Target < wanted) work.Target++;
            int limit = (int)Math.Min(Math.Min(Math.Min(work.Target, wanted), work.Cap), Math.Max(1, remaining / (512 << 10) / Math.Max(1, usable.Count) + 1));
            while (work.Workers.Count < limit)
            {
                var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var chosen = work;
                work.Workers.Add((Task.Run(() => WorkAsync(chosen, stop.Token), CancellationToken.None), stop));
            }
        }
        if (usable.Count == 0) { item.State = DownloadState.WaitingForInternet; _lastProgress = now; }
        else item.State = _map.Done > 0 || item.Speed > 0 ? DownloadState.Downloading : DownloadState.Connecting;
    }

    private async Task WorkAsync(LinkWork work, CancellationToken ct)
    {
        double speed = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(128 << 10);
        try
        {
            while (!ct.IsCancellationRequested && !_map!.Finished)
            {
                var segment = _map.Take(work.State.Link.Id, speed);
                if (segment is null) { await Task.Delay(150, ct).ConfigureAwait(false); continue; }
                try
                {
                    await FetchAsync(work, segment, buffer, ct).ConfigureAwait(false);
                    speed = segment.Speed;
                    work.Failures = 0;
                }
                catch (LinkRefusedException e)
                {
                    work.Refused = _lastError = e.Message;
                    lock (item.LinkNotes) item.LinkNotes[work.State.Link.Id] = e.Message;
                    return;
                }
                catch (ServerBusyException e)
                {
                    // Fewer connections, a short break, then carry on.
                    _lastError = e.Message;
                    work.Failures++;
                    work.Cap = Math.Max(1, Math.Min(work.Cap, work.Workers.Count) - 1);
                    work.PauseUntil = Environment.TickCount64 + (long)Math.Clamp(e.RetryAfter?.TotalMilliseconds ?? 1000, 500, 30_000);
                    return;
                }
                catch (Exception e) when (e is IOException or HttpRequestException or SocketException or OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) return;
                    if (IsDiskFull(e)) throw;
                    _lastError = Friendly(e);
                    speed = 0;
                    _map.Return(segment); // before waiting, so a healthy link can have it right away
                    int n = Interlocked.Increment(ref work.Failures);
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(250 * Math.Pow(2, Math.Min(n, 6)), 12_000)), ct).ConfigureAwait(false);
                }
                finally { _map.Return(segment); }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException e) { work.Refused = _lastError = Friendly(e); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task FetchAsync(LinkWork work, SegmentMap.Segment segment, byte[] buffer, CancellationToken ct)
    {
        var link = work.State.Link;
        var (from, to) = _map!.Range(segment);
        if (from >= to) return; // a faster worker took all of it over before we could ask for it
        var known = work.Final;
        var (response, final) = await http.GetAsync(link, new Uri(item.Url), known ?? new Uri(item.Url), item.Headers, from, to, ct).ConfigureAwait(false);
        using (response)
        {
            int code = (int)response.StatusCode;
            if (code is 401 or 403 or 404 or 410 && known is not null)
            {
                // Signed addresses expire; start again from the original link next time.
                work.Final = null;
                throw new IOException(Explain(response.StatusCode));
            }
            if (code is 429 or 503) throw new ServerBusyException(response.Headers.RetryAfter?.Delta);
            if (code >= 500 || code == 408) throw new IOException(Explain(response.StatusCode));
            if (code != 206) throw new LinkRefusedException(code == 200 ? "The server stopped supporting partial downloads on this connection." : Explain(response.StatusCode));
            var range = response.Content.Headers.ContentRange;
            if (range?.From != from || (range.Length is { } total && total != item.Size)) throw new LinkRefusedException("The server offers a different file on this connection.");
            if (item.ETag is not null && response.Headers.ETag is { IsWeak: false } tag && tag.Tag != item.ETag) throw new LinkRefusedException("The file on the server has changed.");
            if (item.ETag is null && item.LastModified is { } was && response.Content.Headers.LastModified is { } now && now != was) throw new LinkRefusedException("The file on the server has changed.");
            work.Final = final;

            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            long started = Stopwatch.GetTimestamp(), got = 0;
            int slot = item.LinkSlots.IndexOf(link.Id) + 1;
            while (true)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(20));
                int n;
                try { n = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The connection stalled."); }
                if (n == 0) throw new IOException("The server closed the connection early.");
                idle.CancelAfter(Timeout.Infinite);
                await ThrottleAsync(n, ct).ConfigureAwait(false);

                int mine = _map.Reserve(segment, n);
                if (mine == 0) return; // taken over by a faster link
                long at = segment.Start;
                await RandomAccess.WriteAsync(_file!, buffer.AsMemory(0, mine), at, ct).ConfigureAwait(false);
                bool complete = _map.Commit(segment, mine);

                got += mine;
                double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
                if (seconds > 0.2) segment.Speed = got / seconds;
                Interlocked.Add(ref work.Bytes, mine);
                _lastProgress = Environment.TickCount64;
                Paint(at, mine, slot);
                if (complete) return;
            }
        }
    }

    private async ValueTask ThrottleAsync(int bytes, CancellationToken ct)
    {
        _own.BytesPerSecond = item.SpeedLimit; // may change while we run
        await shared.TakeAsync(bytes, ct).ConfigureAwait(false);
        await _own.TakeAsync(bytes, ct).ConfigureAwait(false);
    }

    private void Paint(long at, int bytes, int slot)
    {
        var map = item.Map;
        double scale = (double)map.Length / _map!.Size;
        int last = Math.Min(map.Length - 1, (int)((at + bytes - 1) * scale));
        for (int i = (int)(at * scale); i <= last; i++) map[i] = (byte)slot;
    }

    /// <summary>After a restart nobody remembers which link brought the finished parts; 255 = done earlier.</summary>
    private void PaintEarlier()
    {
        var map = item.Map;
        if (_map!.Done == 0) return;
        double scale = (double)map.Length / _map.Size;
        var open = new bool[map.Length];
        foreach (var (from, to) in _map.Missing()) for (int i = (int)(from * scale); i <= Math.Min(map.Length - 1, (int)((to - 1) * scale)); i++) open[i] = true;
        for (int i = 0; i < map.Length; i++) if (!open[i] && map[i] == 0) map[i] = 255; else if (open[i]) map[i] = 0;
    }

    // ---------------------------------------------------------------- servers without range support

    private async Task SingleAsync(CancellationToken ct)
    {
        var buffer = new byte[128 << 10];
        for (int attempt = 0; ; attempt++)
        {
            var state = pool(item).OrderByDescending(s => s.PeakDown).FirstOrDefault();
            if (state is null) { item.State = DownloadState.WaitingForInternet; await Task.Delay(1000, ct).ConfigureAwait(false); continue; }
            var link = state.Link;
            try
            {
                item.Downloaded = 0;
                item.LinkBytes = [];
                item.LinkNames[link.Id] = link.Title;
                if (!item.LinkSlots.Contains(link.Id)) item.LinkSlots.Add(link.Id);
                var (response, _) = await http.GetAsync(link, new Uri(item.Url), new Uri(item.Url), item.Headers, null, null, ct).ConfigureAwait(false);
                using (response)
                {
                    if (!response.IsSuccessStatusCode) throw (int)response.StatusCode is 429 or >= 500 ? new IOException(Explain(response.StatusCode)) : new DownloadException(Explain(response.StatusCode));
                    item.Size = response.Content.Headers.ContentLength ?? null;
                    item.State = DownloadState.Downloading;
                    await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    long mark = Stopwatch.GetTimestamp(), since = 0;
                    while (true)
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(30));
                        int n;
                        try { n = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The connection stalled."); }
                        if (n == 0) break;
                        idle.CancelAfter(Timeout.Infinite);
                        await ThrottleAsync(n, ct).ConfigureAwait(false);
                        await RandomAccess.WriteAsync(_file!, buffer.AsMemory(0, n), item.Downloaded, ct).ConfigureAwait(false);
                        item.Downloaded += n;
                        item.LinkBytes[link.Id] = item.Downloaded;
                        since += n;
                        double seconds = Stopwatch.GetElapsedTime(mark).TotalSeconds;
                        if (seconds >= 0.5)
                        {
                            item.Speed = item.Speed * 0.5 + since / seconds * 0.5;
                            item.LinkSpeeds = new() { [link.Id] = item.Speed };
                            item.LinkConnections = new() { [link.Id] = 1 };
                            (mark, since) = (Stopwatch.GetTimestamp(), 0);
                        }
                        if (item.Size is > 0) item.Map.AsSpan(0, (int)Math.Min(item.Map.Length, item.Downloaded * item.Map.Length / item.Size.Value)).Fill((byte)(item.LinkSlots.IndexOf(link.Id) + 1));
                    }
                    if (item.Size is { } expected && expected != item.Downloaded) throw new IOException("The server closed the connection early.");
                    RandomAccess.SetLength(_file!, item.Downloaded);
                    item.Size = item.Downloaded;
                    return;
                }
            }
            catch (Exception e) when (e is IOException or HttpRequestException or SocketException && attempt < 4 && !IsDiskFull(e))
            {
                _lastError = Friendly(e);
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct).ConfigureAwait(false);
            }
            finally { item.Speed = 0; item.LinkSpeeds = []; item.LinkConnections = []; }
        }
    }

    // ---------------------------------------------------------------- bookkeeping

    private void Measure(double seconds)
    {
        double total = 0;
        var speeds = new Dictionary<string, double>();
        var connections = new Dictionary<string, int>();
        foreach (var (id, work) in _links)
        {
            long bytes = Interlocked.Read(ref work.Bytes);
            double now = (bytes - work.LastBytes) / seconds;
            work.LastBytes = bytes;
            work.Speed = work.Speed == 0 ? now : work.Speed * 0.6 + now * 0.4;
            total += work.Speed;
            speeds[id] = work.Speed;
            connections[id] = work.Workers.Count(w => !w.task.IsCompleted);
        }
        item.Speed = total;
        item.LinkSpeeds = speeds;
        item.LinkConnections = connections;
        item.Downloaded = _map!.Done;
        foreach (var (id, work) in _links) item.LinkBytes = With(item.LinkBytes, id, work);
    }

    private readonly Dictionary<string, long> _counted = [];

    private Dictionary<string, long> With(Dictionary<string, long> current, string id, LinkWork work)
    {
        long delta = work.LastBytes - _counted.GetValueOrDefault(id);
        if (delta == 0) return current;
        _counted[id] = work.LastBytes;
        return new(current) { [id] = current.GetValueOrDefault(id) + delta }; // replaced, not edited: the UI reads it
    }

    /// <summary>What is recorded as done must really be on disk, even after a power cut.</summary>
    private void Checkpoint(bool flush)
    {
        if (_map is null) return;
        var missing = _map.Missing();
        long done = _map.Done;
        if (flush) try { RandomAccess.FlushToDisk(_file!); } catch (IOException) { return; }
        item.Missing = [.. missing.Select(m => new[] { m.from, m.to })];
        item.Downloaded = done;
        save();
    }

    private async Task FinishAsync(CancellationToken ct)
    {
        item.Downloaded = item.Size ?? item.Downloaded;
        if (!string.IsNullOrWhiteSpace(item.ExpectedSha256))
        {
            item.State = DownloadState.Verifying;
            await using var stream = new FileStream(item.PartPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
            item.Sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            if (!item.Sha256.Equals(item.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                item.Missing = null; // nothing in it can be trusted; a retry starts over
                throw new DownloadException("The file does not match its SHA-256 checksum. It may be damaged or altered.");
            }
        }
        for (int i = 0; ; i++)
        {
            string part = item.PartPath, name = FileNames.Unique(item.Folder, item.FileName);
            try
            {
                File.Move(part, Path.Combine(item.Folder, name));
                item.FileName = name;
                break;
            }
            catch (IOException) when (i < 20) { await Task.Delay(300, ct).ConfigureAwait(false); } // antivirus still looking at it, or the name was just taken
        }
        MarkFromInternet(item.FinalPath, new Uri(item.Url));
        item.Missing = [];
        item.Headers = [];
        item.Finished = DateTimeOffset.Now;
        item.State = DownloadState.Completed;
    }

    /// <summary>The same mark browsers set, so SmartScreen and Office still protect the person when opening the file.</summary>
    private static void MarkFromInternet(string path, Uri source)
    {
        try { File.WriteAllText(path + ":Zone.Identifier", $"[ZoneTransfer]\r\nZoneId=3\r\nHostUrl={source.GetLeftPart(UriPartial.Path)}\r\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { /* FAT and network drives cannot store it */ }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle file, uint code, nint input, uint inputSize, nint output, uint outputSize, out uint returned, nint overlapped);

    /// <summary>Without this, writing near the end of a big file makes Windows fill everything before it with zeros first.</summary>
    private static void MarkSparse(SafeFileHandle file) => DeviceIoControl(file, 0x000900C4, 0, 0, 0, 0, out _, 0);

    internal static bool IsDiskFull(Exception e) => e is IOException { HResult: unchecked((int)0x80070070) or unchecked((int)0x80070027) };

    internal static string Friendly(Exception e) => e switch
    {
        DownloadException => e.Message,
        _ when IsDiskFull(e) => "The disk is full.",
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => "The server's name could not be found.",
        HttpRequestException { InnerException: SocketException s } => Friendly(s),
        HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException } => "The server's security certificate is not valid.",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "The server refused the connection.",
        SocketException { SocketErrorCode: SocketError.TimedOut } => "The server did not answer in time.",
        SocketException => "The connection was interrupted.",
        UnauthorizedAccessException => "Windows does not allow saving in that folder.",
        _ => e.Message,
    };

    private static string Explain(HttpStatusCode code) => (int)code switch
    {
        401 or 407 => "The server wants you to sign in first.",
        403 => "The server refused access (403).",
        404 => "The file was not found on the server (404).",
        410 => "The file is no longer on the server (410).",
        429 => "The server says there were too many requests (429).",
        >= 500 => $"The server has a problem ({(int)code}).",
        _ => $"The server answered with {(int)code}.",
    };
}

public static class Format
{
    public static string Bytes(double b)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int u = 0;
        while (b >= 1000 && u < units.Length - 1) { b /= 1000; u++; }
        return u == 0 ? $"{b:0} B" : b >= 100 ? $"{b:0} {units[u]}" : $"{b:0.0} {units[u]}";
    }

    public static string Speed(double bytesPerSecond) => Bytes(bytesPerSecond) + "/s";

    public static string Bits(double bytesPerSecond)
    {
        double m = bytesPerSecond * 8 / 1e6;
        return m >= 1000 ? $"{m / 1000:0.00} Gbps" : m >= 100 ? $"{m:0} Mbps" : $"{m:0.0} Mbps";
    }

    public static string Time(TimeSpan t) => t.TotalDays >= 1 ? $"{(int)t.TotalDays} d {t.Hours} h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s" : $"{Math.Max(1, (int)t.TotalSeconds)} s";
}

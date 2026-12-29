using System.Net.Sockets;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;

namespace ZandFuse.Core.Downloads;

public sealed record NewDownload
{
    public required string Url { get; init; }
    public Dictionary<string, string> Headers { get; init; } = [];
    public string? FileName { get; init; }
    public string? Folder { get; init; }
    /// <summary>Instead of <see cref="Folder"/>: sort by type into folders below this one.</summary>
    public string? SortBelow { get; init; }
    public List<string>? LinkIds { get; init; }
    public int? ConnectionsPerLink { get; init; }
    public long SpeedLimit { get; init; }
    public string? Sha256 { get; init; }
    public ProbeResult? Probe { get; init; }
    public bool StartNow { get; init; } = true;
    /// <summary>Shared by downloads that were added together.</summary>
    public string? Batch { get; init; }
}

/// <summary>The download list: queue, schedule, limits and saving everything to disk.</summary>
public sealed class DownloadManager : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly LinkMonitor _links;
    private readonly Func<RoutingConfig> _config;
    private readonly LinkHttp _http = new();
    private readonly RateLimiter _limit = new();
    private readonly List<DownloadItem> _items;
    private readonly Dictionary<string, (CancellationTokenSource stop, Task task)> _running = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pump;
    private DownloadSettings _settings;
    private volatile bool _dirty;

    /// <summary>An item was added, removed or changed state.</summary>
    public event Action? Changed;
    public event Action<DownloadItem>? Completed;
    public event Action<DownloadItem>? Failed;

    public DownloadManager(LinkMonitor links, Func<RoutingConfig> config, DownloadSettings settings, string path)
    {
        (_links, _config, _settings, _path) = (links, config, settings, path);
        _limit.BytesPerSecond = settings.SpeedLimit;
        _items = Json.Load<List<DownloadItem>>(path) ?? [];
        foreach (var item in _items)
        {
            // Whatever was running when the app closed simply continues.
            if (item.IsActive) item.State = DownloadState.Queued;
        }
        _links.Changed += OnLinksChanged;
        _pump = Task.Run(PumpAsync);
    }

    public DownloadSettings Settings
    {
        get => _settings;
        set { _settings = value; _limit.BytesPerSecond = value.SpeedLimit; _limit.Reset(); }
    }

    public IReadOnlyList<DownloadItem> Items { get { lock (_gate) return [.. _items]; } }
    public double TotalSpeed { get { lock (_gate) return _items.Sum(i => i.Speed); } }

    private void OnLinksChanged() => _http.Trim(_links.States.Select(s => s.Link));

    private IReadOnlyList<LinkState> PoolFor(DownloadItem item) => item.LinkIds is { Count: > 0 } ids
        ? [.. _links.States.Where(s => s.Health == LinkHealth.Online && ids.Contains(s.Link.Id))]
        : LinkPool.Usable(_links.States, _config());

    public async Task<ProbeResult> ProbeAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        // Right after the start the connections are still being checked. "No internet" would be wrong then.
        for (int i = 0; i < 40 && LinkPool.Usable(_links.States, _config()).Count == 0 && _links.States.Any(s => s.Health == LinkHealth.Checking); i++) await Task.Delay(250, ct).ConfigureAwait(false);
        return await DownloadJob.ProbeAsync(_http, LinkPool.Usable(_links.States, _config()), url.Trim(), headers, ct).ConfigureAwait(false);
    }

    public DownloadItem Add(NewDownload request)
    {
        var item = Insert(request, 0, DateTimeOffset.Now);
        Notify();
        return item;
    }

    /// <summary>Adds a whole list at once. It keeps its order, on screen and in the queue. Returns how many were accepted.</summary>
    public int AddMany(IEnumerable<NewDownload> requests)
    {
        var now = DateTimeOffset.Now;
        int n = 0;
        foreach (var request in requests)
        {
            try { Insert(request, n, now.AddTicks(n)); n++; }
            catch (DownloadException) { /* not a web address */ }
        }
        if (n > 0) Notify();
        return n;
    }

    private DownloadItem Insert(NewDownload request, int position, DateTimeOffset added)
    {
        string url = request.Url.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) throw new DownloadException("That is not a web address (http or https).");
        string name = FileNames.Clean(request.FileName ?? request.Probe?.FileName ?? FileNames.From(null, uri, uri));
        string? sortBelow = request.Folder is not null ? null : request.SortBelow ?? (_settings.SortIntoFolders ? _settings.Folder : null);
        string folder = request.Folder ?? (sortBelow is null ? _settings.Folder : Path.Combine(sortBelow, FileNames.Category(name)));
        DownloadItem item;
        lock (_gate)
        {
            name = FreeName(folder, name, null);
            item = new DownloadItem
            {
                Added = added, Batch = request.Batch, NameIsGuess = request.FileName is null && request.Probe is null, SortBelow = sortBelow,
                Url = url, Headers = request.Headers, FileName = name, Folder = folder, LinkIds = request.LinkIds, ConnectionsPerLink = request.ConnectionsPerLink,
                SpeedLimit = request.SpeedLimit, ExpectedSha256 = string.IsNullOrWhiteSpace(request.Sha256) ? null : request.Sha256.Trim(),
                State = request.StartNow ? DownloadState.Queued : DownloadState.Paused,
            };
            if (request.Probe is { } p) (item.Size, item.Resumable, item.ETag, item.LastModified, item.Probed) = (p.Size, p.Resumable, p.ETag, p.LastModified, true);
            _items.Insert(Math.Min(position, _items.Count), item);
        }
        return item;
    }

    /// <summary>A name that neither the folder nor another unfinished download uses. Call with the lock held.</summary>
    private string FreeName(string folder, string name, DownloadItem? self) =>
        FileNames.Unique(folder, name, n => _items.Any(i => i != self && i.State != DownloadState.Completed && i.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase) && i.FileName.Equals(n, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The server told the real name of a file that was queued under a name guessed from its link.</summary>
    private void Rename(DownloadItem item, string name)
    {
        var uri = new Uri(item.Url);
        if (name == FileNames.Clean(FileNames.From(null, uri, uri))) return; // the guess was right, and may already carry a "(2)"
        lock (_gate)
        {
            string folder = item.SortBelow is { } below ? Path.Combine(below, FileNames.Category(name)) : item.Folder;
            (item.FileName, item.Folder) = (FreeName(folder, name, item), folder);
        }
    }

    public string FolderFor(string fileName) => _settings.SortIntoFolders ? Path.Combine(_settings.Folder, FileNames.Category(fileName)) : _settings.Folder;

    public void Resume(DownloadItem item)
    {
        if (item.IsActive || item.State is DownloadState.Completed or DownloadState.Queued) return;
        // A file that changed on the server cannot be continued, only fetched again.
        if (item.State == DownloadState.Failed && item.Error is { } e && e.Contains("changed", StringComparison.Ordinal)) { item.Probed = false; item.Missing = null; }
        item.Error = null;
        item.State = DownloadState.Queued;
        Notify();
    }

    public void Pause(DownloadItem item)
    {
        if (item.State is DownloadState.Completed or DownloadState.Failed) return;
        lock (_gate) if (_running.TryGetValue(item.Id, out var run)) { run.stop.Cancel(); return; }
        item.State = DownloadState.Paused;
        Notify();
    }

    public void PauseAll() { foreach (var i in Items) Pause(i); }
    public void ResumeAll() { foreach (var i in Items) if (i.State == DownloadState.Paused) Resume(i); }

    public async Task RemoveAsync(DownloadItem item, bool deleteFile)
    {
        Task? running = null;
        lock (_gate) if (_running.TryGetValue(item.Id, out var run)) { run.stop.Cancel(); running = run.task; }
        if (running is not null) await running.ConfigureAwait(false);
        lock (_gate) _items.Remove(item);
        try
        {
            if (item.State != DownloadState.Completed) File.Delete(item.PartPath); // our own temporary file
            else if (deleteFile) File.Delete(item.FinalPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Notify();
    }

    public void RetryFailed() { foreach (var i in Items) if (i.State == DownloadState.Failed) Resume(i); }
    public Task RemoveManyAsync(Func<DownloadItem, bool> which) => Task.WhenAll(Items.Where(which).Select(i => RemoveAsync(i, false)));
    public void ClearCompleted() { lock (_gate) _items.RemoveAll(i => i.State == DownloadState.Completed); Notify(); }

    private void Notify() { _dirty = true; Changed?.Invoke(); }

    private async Task PumpAsync()
    {
        long lastSave = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                bool open = _settings.ScheduleOpen(DateTime.Now.TimeOfDay);
                List<DownloadItem> start = [];
                lock (_gate)
                {
                    if (!open && _settings.UseSchedule)
                        foreach (var i in _items) if (_running.TryGetValue(i.Id, out var run) && !run.stop.IsCancellationRequested) { i.Error = "schedule"; run.stop.Cancel(); }
                    int room = Math.Clamp(_settings.MaxActive, 1, 20) - _running.Count;
                    // First come, first served, whatever the order on screen.
                    if (open && room > 0) start.AddRange(_items.Where(i => i.State == DownloadState.Queued && !_running.ContainsKey(i.Id)).OrderBy(i => i.Added).Take(room));
                    foreach (var item in start)
                    {
                        var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                        item.State = DownloadState.Connecting;
                        _running[item.Id] = (stop, Task.Run(() => RunAsync(item, stop)));
                    }
                }
                if (start.Count > 0) Notify();
                if (_dirty && Environment.TickCount64 - lastSave > 700) { lastSave = Environment.TickCount64; _dirty = false; Save(); }
                await Task.Delay(250, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunAsync(DownloadItem item, CancellationTokenSource stop)
    {
        try
        {
            await new DownloadJob(item, _http, PoolFor, () => _settings.ConnectionsPerLink, _limit, () => _dirty = true, name => Rename(item, name)).RunAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Closing the app or leaving the schedule window keeps the item queued; a click pauses it.
            item.State = _stop.IsCancellationRequested || item.Error == "schedule" ? DownloadState.Queued : DownloadState.Paused;
            item.Error = null;
        }
        catch (Exception e) when (e is DownloadException or IOException or HttpRequestException or SocketException or UnauthorizedAccessException or OperationCanceledException or ArgumentException)
        {
            item.Error = DownloadJob.Friendly(e);
            item.State = DownloadState.Failed;
        }
        item.Speed = 0;
        lock (_gate) _running.Remove(item.Id);
        stop.Dispose();
        Notify();
        if (item.State == DownloadState.Completed) Completed?.Invoke(item);
        else if (item.State == DownloadState.Failed) Failed?.Invoke(item);
    }

    private void Save()
    {
        lock (_gate)
        {
            try { Json.SaveAtomic(_path, _items); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { _dirty = true; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _links.Changed -= OnLinksChanged;
        _stop.Cancel();
        Task[] running;
        lock (_gate) running = [.. _running.Values.Select(r => r.task)];
        await Task.WhenAny(Task.WhenAll([_pump, .. running]), Task.Delay(8000)).ConfigureAwait(false);
        Save();
        _http.Dispose();
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ZandFuse.Core.Links;

/// <summary>What we currently know about a link. Values are refreshed about once a second.</summary>
public sealed class LinkState(Link link)
{
    public Link Link { get; internal set; } = link;
    public LinkHealth Health { get; internal set; } = LinkHealth.Checking;
    public double? LatencyMs { get; internal set; }
    public double DownBytesPerSecond { get; internal set; }
    public double UpBytesPerSecond { get; internal set; }
    public long TotalDown { get; internal set; }
    public long TotalUp { get; internal set; }
    /// <summary>Best download rate seen lately; fades slowly so an old peak does not mislead forever.</summary>
    public double PeakDown { get; internal set; }

    internal NetworkInterface? Adapter;
    internal long LastDown = -1, LastUp = -1, LastStamp;
    internal int Failures;
    internal long NextProbe;
    internal bool Probing;
}

/// <summary>Tracks which links exist, whether they really reach the internet, and how busy they are.</summary>
public sealed class LinkMonitor : IDisposable
{
    private static readonly IPEndPoint[] ProbeTargets =
    [
        new(IPAddress.Parse("1.1.1.1"), 443), new(IPAddress.Parse("8.8.8.8"), 443), new(IPAddress.Parse("9.9.9.9"), 443),
    ];

    private readonly CancellationTokenSource _stop = new();
    private readonly Func<IReadOnlyList<Link>> _scan;
    private readonly bool _probe;
    private volatile LinkState[] _states = [];
    private volatile bool _rescan = true;
    private int _primary = -1;

    /// <summary>Topology or health changed.</summary>
    public event Action? Changed;
    /// <summary>Fresh speed numbers, about once a second.</summary>
    public event Action? Tick;

    public LinkMonitor(Func<IReadOnlyList<Link>>? scan = null, bool probe = true)
    {
        _scan = scan ?? LinkDiscovery.Scan;
        _probe = probe;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        Refresh();
        _ = Task.Run(LoopAsync);
    }

    public IReadOnlyList<LinkState> States => _states;
    public IEnumerable<Link> Online => _states.Where(s => s.Health == LinkHealth.Online).Select(s => s.Link);
    public LinkState? Find(string id) => _states.FirstOrDefault(s => s.Link.Id == id);
    public bool IsPrimary(Link link) => link.IfIndex == _primary;
    /// <summary>True when a VPN owns the main route. Steering other apps around it would leak their traffic.</summary>
    public bool VpnIsPrimary => _states.Any(s => s.Link.Kind == LinkKind.Vpn && s.Link.IfIndex == _primary);

    /// <summary>Look again at the next beat instead of waiting for Windows to report a change.</summary>
    public void Rescan() => _rescan = true;

    private void OnNetworkChanged(object? sender, EventArgs e) => _rescan = true;

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        int beat = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                try
                {
                    if (_rescan || ++beat % 10 == 0) { _rescan = false; Refresh(); }
                    Measure();
                    if (_probe) foreach (var s in _states) if (!s.Probing && Environment.TickCount64 >= s.NextProbe) _ = ProbeAsync(s);
                    Tick?.Invoke();
                }
                catch (Exception e) when (e is NetworkInformationException or InvalidOperationException or IOException) { Debug.WriteLine(e); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Refresh()
    {
        var found = _scan();
        int primary = LinkDiscovery.PrimaryIfIndex();
        var old = _states;
        bool changed = primary != _primary || found.Count != old.Length;
        _primary = primary;

        var adapters = NetworkInterface.GetAllNetworkInterfaces().ToDictionary(n => LinkDiscovery.NormalizeId(n.Id), n => n);
        var next = new List<LinkState>();
        foreach (var link in found)
        {
            var state = old.FirstOrDefault(s => s.Link.Id == link.Id);
            if (state is null || state.Link.BindingKey != link.BindingKey)
            {
                changed = true;
                state = new LinkState(link) { Health = _probe ? LinkHealth.Checking : LinkHealth.Online };
            }
            else if (!SameLook(state.Link, link)) { changed = true; state.Link = link; }
            state.Adapter = adapters.GetValueOrDefault(link.Id);
            next.Add(state);
        }
        _states = [.. next];
        if (changed) Changed?.Invoke();
    }

    private static bool SameLook(Link a, Link b) => a.Name == b.Name && a.NetworkName == b.NetworkName && a.Metered == b.Metered && a.CaptivePortal == b.CaptivePortal && Equals(a.Gateway, b.Gateway);

    private void Measure()
    {
        foreach (var s in _states)
        {
            if (s.Adapter is null) continue;
            IPInterfaceStatistics stats;
            try { stats = s.Adapter.GetIPStatistics(); } catch (NetworkInformationException) { _rescan = true; continue; }
            long now = Stopwatch.GetTimestamp();
            if (s.LastDown >= 0)
            {
                double seconds = Stopwatch.GetElapsedTime(s.LastStamp, now).TotalSeconds;
                if (seconds < 0.2) continue;
                s.DownBytesPerSecond = Math.Max(0, stats.BytesReceived - s.LastDown) / seconds;
                s.UpBytesPerSecond = Math.Max(0, stats.BytesSent - s.LastUp) / seconds;
                s.TotalDown += Math.Max(0, stats.BytesReceived - s.LastDown);
                s.TotalUp += Math.Max(0, stats.BytesSent - s.LastUp);
                s.PeakDown = Math.Max(s.PeakDown * 0.9995, s.DownBytesPerSecond);
            }
            s.LastDown = stats.BytesReceived;
            s.LastUp = stats.BytesSent;
            s.LastStamp = now;
        }
    }

    private async Task ProbeAsync(LinkState s)
    {
        s.Probing = true;
        var link = s.Link;
        try
        {
            double? best = null;
            foreach (var target in ProbeTargets)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    timeout.CancelAfter(2500);
                    using var socket = LinkSocket.Create(link, AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    long start = Stopwatch.GetTimestamp();
                    await socket.ConnectAsync(target, timeout.Token).ConfigureAwait(false);
                    best = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    break;
                }
                catch (Exception e) when (e is SocketException or OperationCanceledException) { if (_stop.IsCancellationRequested) return; }
            }

            var before = s.Health;
            if (best is not null)
            {
                s.Failures = 0;
                s.LatencyMs = s.LatencyMs is { } old ? old * 0.6 + best * 0.4 : best;
                s.Health = link.CaptivePortal ? LinkHealth.SignInNeeded : LinkHealth.Online;
            }
            else if (++s.Failures >= 2 || before == LinkHealth.Checking)
            {
                s.LatencyMs = null;
                s.Health = link.CaptivePortal ? LinkHealth.SignInNeeded : LinkHealth.Offline;
            }
            // Check a doubtful link again quickly; leave a metered one mostly alone.
            s.NextProbe = Environment.TickCount64 + (s.Failures == 1 ? 1000 : link.Metered ? 15000 : 5000);
            if (s.Health != before) Changed?.Invoke();
        }
        finally { s.Probing = false; }
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _stop.Cancel();
    }
}

using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;

namespace ZandFuse.Service;

/// <summary>
/// Turns the user's choices into kernel routing rules and keeps them right as links come and go.
/// The kernel picks a route once, when a connection opens. So "combined" simply points the rule at
/// a different link every few milliseconds: each new connection lands on the next link, while
/// connections that are already open stay exactly where they are.
/// UDP has no connections, and calls or games would stutter if they hopped between links, so there
/// each destination network is given one link and keeps it.
/// </summary>
internal sealed class Steering : IDisposable
{
    // Higher wins. Sockets that chose their own address are always respected first.
    // Then come Windows' own specific routes (home network, office VPN), then apps, then everything else.
    private const ulong WeightBound = 1UL << 40, WeightSpecific = 1UL << 36, WeightPrivate = 1UL << 34, WeightApp = 1UL << 30, WeightDefault = 1UL << 10;

    private readonly object _gate = new();
    private readonly LinkMonitor _links;
    private readonly TrafficWatcher _traffic;
    private readonly UsageLedger _usage;
    private readonly WeightedPicker _picker = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(Guid key, bool block)> _fixed = [];
    private readonly List<Guid> _rotating = [];
    private readonly Dictionary<string, HashSet<string>> _seenPaths = [];
    private WfpEngine? _wfp;
    private bool _routePoliciesWereOff;
    private RoutingConfig _config;
    private string _applied = "";
    private List<LinkState> _pool = [];
    private List<Condition.App> _combinedApps = [];
    private bool _combineDefault;
    private string? _current;
    private volatile bool _dirty = true;

    public string? Error { get; private set; }

    public Steering(RoutingConfig config, LinkMonitor links, TrafficWatcher traffic, UsageLedger usage)
    {
        (_config, _links, _traffic, _usage) = (config, links, traffic, usage);
        _links.Changed += () => _dirty = true;
    }

    public void Start()
    {
        EnableRoutePolicies();
        _wfp = new WfpEngine();
        ScanProcesses();
        Reconcile();
        new Thread(Loop) { IsBackground = true, Name = "steering", Priority = ThreadPriority.AboveNormal }.Start();
    }

    public RoutingConfig Config
    {
        get { lock (_gate) return _config; }
        set { lock (_gate) { _config = value; } ScanProcesses(); Reconcile(); }
    }

    public (bool active, List<string> combining, bool vpn) State
    {
        get
        {
            lock (_gate)
            {
                bool combining = _combineDefault || _combinedApps.Count > 0;
                return (_config.Enabled && _wfp is not null, combining ? [.. _pool.Select(p => p.Link.Id)] : [], _config.Enabled && _config.Default.Kind != TargetKind.Windows && _links.VpnIsPrimary);
            }
        }
    }

    private void Loop()
    {
        long lastConnects = 0, busyUntil = 0, nextScan = 0, nextCheck = 0;
        while (!_stop.IsCancellationRequested)
        {
            long now = Environment.TickCount64;
            try
            {
                if (now >= nextScan) { nextScan = now + 2000; if (ScanProcesses()) _dirty = true; }
                if (_dirty || now >= nextCheck) { nextCheck = now + 5000; _dirty = false; Reconcile(); }
                Rotate();
                Error = null;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                if (Error != e.Message) Log.Write("steering: " + e.Message);
                Error = e.Message;
                lock (_gate) _applied = "";
                _stop.Token.WaitHandle.WaitOne(1000);
            }
            // Flip quickly while apps are opening connections, idle along otherwise.
            long connects = _traffic.Connects;
            if (connects != lastConnects) { lastConnects = connects; busyUntil = now + 5000; }
            _stop.Token.WaitHandle.WaitOne(now < busyUntil ? 25 : 150);
        }
    }

    /// <summary>Recomputes the rules; touches the kernel only when the outcome differs.</summary>
    private void Reconcile()
    {
        lock (_gate)
        {
            if (_wfp is null) return;
            var states = _links.States;
            _traffic.SetLocalAddresses(states.SelectMany(s => s.Link.IPv6 is { } v6 ? new[] { s.Link.IPv4, v6 } : [s.Link.IPv4]));

            var routes = new List<(ulong luid, bool v6, ulong weight, List<Condition> conditions)>();
            var blocks = new List<List<Condition>>();
            var v6Blocks = new List<List<Condition>>();
            var combined = new List<Condition.App>();
            bool combineDefault = false;
            var pool = _config.Enabled ? LinkPool.Usable(states, _config, _usage.ThisMonth) : [];

            if (_config.Enabled)
            {
                foreach (var s in states)
                {
                    routes.Add((s.Link.Luid, false, WeightBound, [new Condition.LocalAddress(s.Link.IPv4)]));
                    if (s.Link.IPv6 is { } v6) routes.Add((s.Link.Luid, true, WeightBound, [new Condition.LocalAddress(v6)]));
                }
                // With a VPN in charge, moving everything else around it would leak. Rules for single apps still apply.
                bool vpn = _links.VpnIsPrimary;
                var primary = states.FirstOrDefault(s => _links.IsPrimary(s.Link))?.Link;

                foreach (var group in _config.Apps.GroupBy(a => AppIdentity.Key(a.Path)))
                {
                    var target = group.Last().Target;
                    foreach (var app in PathsOf(group.Key, group.Select(g => g.Path))) Apply(target, app);
                }
                if (!vpn) Apply(_config.Default, null);
                if (combineDefault) combined.Clear(); // already covered by the rule for everything

                if (combineDefault) SpreadUdp(null, 6);
                foreach (var app in combined) SpreadUdp(app, 4);
                if (combineDefault || combined.Count > 0 || routes.Any(r => r.weight < WeightPrivate)) Shield();

                void Apply(RouteTarget target, Condition.App? app)
                {
                    ulong weight = app is null ? WeightDefault : WeightApp;
                    switch (target.Kind)
                    {
                        case TargetKind.Combined when app is null: combineDefault = pool.Count > 0; break;
                        case TargetKind.Combined: combined.Add(app!); break;
                        case TargetKind.Blocked when app is not null: blocks.Add([app, new Condition.PublicInternet()]); break;
                        case TargetKind.Windows when app is not null && _config.Default.Kind != TargetKind.Windows && !vpn:
                            // Keep this app out of the "everything" rule by naming the main link explicitly.
                            if (primary is not null) Route(primary);
                            break;
                        case TargetKind.Link:
                            var state = states.FirstOrDefault(s => s.Link.Id == target.LinkId);
                            if (state is { Health: not LinkHealth.Offline }) Route(state.Link);
                            else if (target.Strict && app is not null) blocks.Add([app, new Condition.PublicInternet()]);
                            else if (app is null) combineDefault = pool.Count > 0; // the chosen link is down: any working one will do
                            else combined.Add(app);
                            break;
                    }

                    void Route(Link link)
                    {
                        List<Condition> v4 = [new Condition.Unicast()], v6 = [new Condition.PublicInternet()];
                        if (app is not null) { v4.Add(app); v6.Add(app); }
                        routes.Add((link.Luid, false, weight, v4));
                        // Without IPv6 on that link, IPv6 attempts must fail rather than slip out elsewhere.
                        if (link.IPv6 is not null) routes.Add((link.Luid, true, weight, v6));
                        else if (app is not null && states.Any(s => s.Link.IPv6 is not null)) v6Blocks.Add(v6);
                    }
                }

                void SpreadUdp(Condition.App? app, int prefix)
                {
                    if (pool.Count == 0) return;
                    for (int bucket = 0; bucket < 224 >> (8 - prefix); bucket++)
                    {
                        var network = new IPAddress([(byte)(bucket << (8 - prefix)), 0, 0, 0]);
                        var link = StableChoice.Pick(network.ToString(), pool, s => s.Link.Id, s => Math.Max(250_000, _config.Preference(s.Link.Id).MeasuredDown)).Link;
                        List<Condition> conditions = [new Condition.RemoteNetwork(network, prefix), new Condition.Unicast(), Condition.Protocol.Udp];
                        if (app is not null) conditions.Add(app);
                        routes.Add((link.Luid, false, app is null ? WeightDefault : WeightApp, conditions));
                    }
                    if (!pool.All(p => p.Link.IPv6 is not null)) return;
                    var six = StableChoice.Pick("v6", pool, s => s.Link.Id, _ => 1).Link;
                    routes.Add((six.Luid, true, app is null ? WeightDefault : WeightApp, app is null ? [new Condition.PublicInternet(), Condition.Protocol.Udp] : [new Condition.PublicInternet(), Condition.Protocol.Udp, app]));
                }

                // Mirror Windows' specific routes above our rules, so only true internet traffic is steered.
                void Shield()
                {
                    var vpnLuids = states.Where(s => s.Link.Kind == LinkKind.Vpn).Select(s => s.Link.Luid).ToHashSet();
                    bool IsPrimary(ulong luid) => primary is not null && luid == primary.Luid;
                    foreach (bool v6 in new[] { false, true })
                        foreach (var e in RouteTable.Specific(v6, IsPrimary).Take(400))
                        {
                            // A full-tunnel VPN spells "everything" as a pile of public routes; app rules must beat those.
                            if (vpn && vpnLuids.Contains(e.Luid) && !RouteTable.IsPrivate(e.Network)) continue;
                            routes.Add((e.Luid, v6, WeightSpecific + (ulong)e.Prefix, [new Condition.RemoteNetwork(e.Network, e.Prefix)]));
                        }
                    if (primary is not null)
                        foreach (var (network, prefix) in RouteTable.PrivateV4) routes.Add((primary.Luid, false, WeightPrivate, [new Condition.RemoteNetwork(network, prefix)]));
                }
            }
            string signature = string.Join('\n', routes.Select(r => $"{r.luid}|{r.v6}|{r.weight}|{string.Join(',', r.conditions)}"))
                + "#" + string.Join('\n', blocks.Select(b => string.Join(',', b)))
                + "#" + string.Join('\n', v6Blocks.Select(b => string.Join(',', b)))
                + "#" + string.Join(',', combined) + combineDefault + "#" + string.Join(',', pool.Select(p => p.Link.BindingKey));
            if (signature == _applied) { _pool = pool; return; }

            _wfp.Transaction(() =>
            {
                foreach (var (key, block) in _fixed) { if (block) _wfp.RemoveBlock(key); else _wfp.RemoveRoute(key); }
                foreach (var key in _rotating) _wfp.RemoveRoute(key);
                _fixed.Clear();
                _rotating.Clear();
                foreach (var r in routes) TryAdd(() => _fixed.Add((_wfp.AddRoute(r.luid, r.v6, r.weight, r.conditions), false)));
                foreach (var b in blocks) { TryAdd(() => _fixed.Add((_wfp.AddBlock(false, b), true))); TryAdd(() => _fixed.Add((_wfp.AddBlock(true, b), true))); }
                foreach (var b in v6Blocks) TryAdd(() => _fixed.Add((_wfp.AddBlock(true, b), true)));
            });
            (_pool, _combinedApps, _combineDefault, _current, _applied) = (pool, combined, combineDefault, null, signature);
            Log.Write($"rules applied: {routes.Count} routes, {blocks.Count} blocked, combined apps {combined.Count}, combine all {combineDefault}, links [{string.Join(", ", pool.Select(p => p.Link.Name))}]");
        }
        Rotate();
    }

    // A program that was uninstalled must not take the other rules down with it.
    private static void TryAdd(Action add) { try { add(); } catch (FileNotFoundException) { } }

    /// <summary>Points the combined rules at the next link.</summary>
    private void Rotate()
    {
        lock (_gate)
        {
            if (_wfp is null || _pool.Count == 0 || (!_combineDefault && _combinedApps.Count == 0)) return;
            var next = _pool.Count == 1 ? _pool[0] : _picker.Pick(_pool, s => s.Link.Id, s => LinkPool.Weight(s, _config));
            if (next.Link.Id == _current) return;
            var old = _rotating.ToArray();
            var added = new List<Guid>();
            _wfp.Transaction(() =>
            {
                foreach (var key in old) _wfp.RemoveRoute(key);
                // IPv6 only takes part when every link has it; otherwise half the traffic would pile onto one link.
                bool v6 = _pool.All(p => p.Link.IPv6 is not null);
                foreach (var app in _combinedApps) TryAdd(() =>
                {
                    added.Add(_wfp.AddRoute(next.Link.Luid, false, WeightApp, [app, new Condition.Unicast(), Condition.Protocol.Tcp]));
                    if (v6) added.Add(_wfp.AddRoute(next.Link.Luid, true, WeightApp, [app, new Condition.PublicInternet(), Condition.Protocol.Tcp]));
                });
                if (_combineDefault)
                {
                    added.Add(_wfp.AddRoute(next.Link.Luid, false, WeightDefault, [new Condition.Unicast(), Condition.Protocol.Tcp]));
                    if (v6) added.Add(_wfp.AddRoute(next.Link.Luid, true, WeightDefault, [new Condition.PublicInternet(), Condition.Protocol.Tcp]));
                }
            });
            _rotating.Clear();
            _rotating.AddRange(added);
            _current = next.Link.Id;
        }
    }

    private List<Condition.App> PathsOf(string key, IEnumerable<string> configured)
    {
        var paths = new HashSet<string>(configured.Where(File.Exists), StringComparer.OrdinalIgnoreCase);
        if (_seenPaths.TryGetValue(key, out var seen)) paths.UnionWith(seen.Where(File.Exists));
        return [.. paths.Order(StringComparer.OrdinalIgnoreCase).Select(p => new Condition.App(p))];
    }

    /// <summary>Spots updated copies of a program that a rule names (new version folder). True if any is new.</summary>
    private bool ScanProcesses()
    {
        HashSet<string> wanted;
        lock (_gate) wanted = [.. _config.Apps.Select(a => AppIdentity.Key(a.Path))];
        if (wanted.Count == 0) return false;
        bool changed = false;
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (_traffic.PathOf((uint)p.Id) is not { } path) continue;
                string key = AppIdentity.Key(path);
                if (!wanted.Contains(key)) continue;
                lock (_gate)
                {
                    if (!_seenPaths.TryGetValue(key, out var set)) _seenPaths[key] = set = new(StringComparer.OrdinalIgnoreCase);
                    changed |= set.Add(path);
                }
            }
        }
        return changed;
    }

    private void EnableRoutePolicies()
    {
        // "active" keeps the switch out of the registry: a reboot always returns Windows to normal.
        string before = Netsh("int ipv4 show global");
        var line = Regex.Match(before, @"^\s*Route Polic\w*\s*:\s*(\w+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        _routePoliciesWereOff = line.Success && line.Groups[1].Value.StartsWith("dis", StringComparison.OrdinalIgnoreCase);
        Netsh("int ipv4 set global routepolicies=enabled store=active");
        Netsh("int ipv6 set global routepolicies=enabled store=active");
    }

    private static string Netsh(string arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var p = Process.Start(info)!;
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10_000);
        return text;
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_gate) { _wfp?.Dispose(); _wfp = null; }
        if (_routePoliciesWereOff)
        {
            Netsh("int ipv4 set global routepolicies=disabled store=active");
            Netsh("int ipv6 set global routepolicies=disabled store=active");
        }
    }
}

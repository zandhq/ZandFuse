using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;

namespace ZandFuse.Service;

/// <summary>
/// Turns the user's choices into kernel routing rules and keeps them right as links come and go.
/// The kernel picks a route once, when a connection opens, and open connections stay exactly where they are.
/// Windows numbers new connections one after another, and "combined" gives each link its share of these numbers
/// (see <see cref="PortShare"/>). So even connections that an app opens in the same instant spread over the links.
/// UDP has no connections, and calls or games would stutter if they hopped between links, so there
/// each destination network is given one link and keeps it.
/// </summary>
internal sealed class Steering : IDisposable
{
    // Higher wins. Sockets that chose their own address are always respected first.
    // Then come Windows' own specific routes (home network, office VPN), then apps, then everything else.
    private const ulong WeightBound = 1UL << 40, WeightSpecific = 1UL << 36, WeightPrivate = 1UL << 34, WeightApp = 1UL << 30, WeightDefault = 1UL << 10;

    /// <summary>Puts the self-test's rules above those of an installed service.</summary>
    internal const ulong Lift = 1UL << 32;

    private readonly object _gate = new();
    private readonly LinkMonitor _links;
    private readonly TrafficWatcher _traffic;
    private readonly UsageLedger _usage;
    private readonly CancellationTokenSource _stop = new();
    private List<(Guid key, bool block)> _fixed = [];
    private readonly Dictionary<string, HashSet<string>> _seenPaths = [];
    /// <summary>For the self-test: only these programs exist, so nothing else on the PC is steered.</summary>
    private readonly IReadOnlyList<Condition.App>? _only;
    private WfpEngine? _wfp;
    private bool _routePoliciesWereOff;
    private RoutingConfig _config;
    private string _applied = "";
    private List<LinkState> _pool = [];
    private List<Condition.App> _combinedApps = [];
    private bool _combineDefault;
    private volatile bool _dirty = true;

    // How new connections are shared at the moment.
    private const int CalmMs = 15_000;
    private readonly Dictionary<string, double> _smooth = [];
    private (int first, int count) _ports = (49152, 16384), _ports6 = (49152, 16384);
    private List<Guid> _spread = [];
    private string _spreadFor = "";
    private int[] _slots = [];
    private long _spreadNext;

    public string? Error { get; private set; }

    public Steering(RoutingConfig config, LinkMonitor links, TrafficWatcher traffic, UsageLedger usage, IReadOnlyList<Condition.App>? only = null)
    {
        (_config, _links, _traffic, _usage, _only) = (config, links, traffic, usage, only);
        _links.Changed += () => _dirty = true;
    }

    public void Start()
    {
        EnableRoutePolicies();
        (_ports, _ports6) = (PortsFor("ipv4"), PortsFor("ipv6"));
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
        long nextScan = 0, nextCheck = 0;
        while (!_stop.IsCancellationRequested)
        {
            long now = Environment.TickCount64;
            try
            {
                if (now >= nextScan) { nextScan = now + 2000; if (ScanProcesses()) _dirty = true; }
                if (_dirty || now >= nextCheck) { nextCheck = now + 5000; _dirty = false; Reconcile(); }
                Spread();
                Error = null;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                if (Error != e.Message) Log.Write("steering: " + e.Message);
                Error = e.Message;
                lock (_gate) _applied = _spreadFor = "?";
                _stop.Token.WaitHandle.WaitOne(1000);
            }
            _stop.Token.WaitHandle.WaitOne(250);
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
                + "#" + string.Join('\n', v6Blocks.Select(b => string.Join(',', b)));
            if (signature != _applied)
            {
                // Swapped in only after Windows took them: if it does not, the old rules are still there and still known.
                var added = new List<(Guid, bool)>();
                _wfp.Transaction(() =>
                {
                    foreach (var (key, block) in _fixed) { if (block) _wfp.RemoveBlock(key); else _wfp.RemoveRoute(key); }
                    foreach (var r in routes) TryAdd(() => added.AddRange(AddRoute(r.luid, r.v6, r.weight, r.conditions).Select(k => (k, false))));
                    foreach (var b in blocks) { TryAdd(() => added.Add((_wfp.AddBlock(false, b), true))); TryAdd(() => added.Add((_wfp.AddBlock(true, b), true))); }
                    foreach (var b in v6Blocks) TryAdd(() => added.Add((_wfp.AddBlock(true, b), true)));
                });
                (_fixed, _applied) = (added, signature);
                Log.Write($"rules applied: {routes.Count} routes, {blocks.Count} blocked, combined apps {combined.Count}, combine all {combineDefault}, links [{string.Join(", ", pool.Select(p => p.Link.Name))}]");
            }
            (_pool, _combinedApps, _combineDefault) = (pool, combined, combineDefault);
            Spread();
        }
    }

    private List<Guid> AddRoute(ulong luid, bool v6, ulong weight, List<Condition> conditions)
    {
        if (_only is null || weight >= WeightPrivate) return [_wfp!.AddRoute(luid, v6, weight, conditions)];
        if (conditions.Any(c => c is Condition.App)) return [_wfp!.AddRoute(luid, v6, weight + Lift, conditions)];
        return [.. _only.Select(app => _wfp!.AddRoute(luid, v6, weight + Lift, [.. conditions, app]))];
    }

    // A program that was uninstalled must not take the other rules down with it.
    private static void TryAdd(Action add) { try { add(); } catch (FileNotFoundException) { } }

    /// <summary>Gives every link its share of new connections, and a new share when what the links can carry has changed.</summary>
    private void Spread()
    {
        lock (_gate)
        {
            if (_wfp is null) return;
            bool wanted = _pool.Count > 0 && (_combineDefault || _combinedApps.Count > 0);
            var weights = LinkPool.Weights(_pool, _config);
            // A moment's rush should not count for much.
            for (int i = 0; i < weights.Count; i++) weights[i] = _smooth[_pool[i].Link.Id] = _smooth.TryGetValue(_pool[i].Link.Id, out double old) ? old + (weights[i] - old) * 0.05 : weights[i];
            string who = wanted ? string.Join(',', _pool.Select(p => p.Link.BindingKey)) + "#" + string.Join(',', _combinedApps) + _combineDefault + string.Join(',', _pool.Select(p => _config.Preference(p.Link.Id).MeasuredDown)) : "";
            long now = Environment.TickCount64;
            if (who == _spreadFor && (!wanted || now < _spreadNext || !PortShare.WorthChanging(_slots, weights))) return;
            _spreadNext = now + CalmMs;
            int[] slots = wanted ? PortShare.Slots(weights) : [];

            // IPv6 only takes part when every link has it; otherwise half the traffic would pile onto one link.
            bool v6 = wanted && _pool.All(p => p.Link.IPv6 is not null);
            List<Condition.App?> owners = _combineDefault ? [null] : [.. _combinedApps];
            var added = new List<Guid>();
            var clock = Stopwatch.StartNew();
            _wfp.Transaction(() =>
            {
                foreach (var key in _spread) _wfp.RemoveRoute(key);
                if (wanted) foreach (var app in owners) TryAdd(() => { Share(app, false); if (v6) Share(app, true); });
            });
            (_spread, _spreadFor, _slots) = (added, who, slots);
            if (wanted) Log.Write($"sharing: {string.Join(", ", _pool.Select((p, i) => $"{p.Link.Name} {slots.Count(s => s == i)}/{slots.Length}"))}, {added.Count} rules in {clock.ElapsedMilliseconds} ms");

            void Share(Condition.App? app, bool six)
            {
                ulong weight = app is null ? WeightDefault : WeightApp;
                List<Condition> all = [six ? new Condition.PublicInternet() : new Condition.Unicast(), Condition.Protocol.Tcp];
                if (app is not null) all.Add(app);
                added.AddRange(AddRoute(_pool[PortShare.Main(slots)].Link.Luid, six, weight, all));
                var (first, count) = six ? _ports6 : _ports;
                foreach (var (line, from, to) in PortShare.Ranges(slots, first, count, owners.Count * (v6 ? 2 : 1) * (_only?.Count ?? 1)))
                    added.AddRange(AddRoute(_pool[line].Link.Luid, six, weight * 2, [.. all, new Condition.LocalPorts(from, to)]));
            }
        }
    }

    /// <summary>The choices in force right now and the links that share the work.</summary>
    public (RoutingConfig config, List<string> pool) Now
    {
        get { lock (_gate) return (_links.VpnIsPrimary || !_config.Enabled ? _config with { Default = RouteTarget.Windows } : _config, [.. _pool.Select(p => p.Link.Id)]); }
    }

    /// <summary>Closes the open connections of a program that do not follow its present choice, so that it opens new ones. Returns how many.</summary>
    public int Reconnect(string path)
    {
        string key = AppIdentity.Key(path);
        var (config, pool) = Now;
        var target = config.Apps.LastOrDefault(a => AppIdentity.Key(a.Path) == key)?.Target ?? config.Default;
        if (target.Kind is not (TargetKind.Combined or TargetKind.Link)) return 0;
        var states = _links.States;
        // With all connections together any of them is right, and the point is to deal them out again.
        var keep = target.Kind == TargetKind.Link ? states.FirstOrDefault(s => s.Link.Id == target.LinkId)?.Link.IPv4 : null;
        var ours = states.Select(s => s.Link.IPv4).ToHashSet();
        return Connections.Open().Count(c => ours.Contains(c.Local) && !c.Local.Equals(keep) && _traffic.PathOf(c.Pid) is { } program && AppIdentity.Key(program) == key && Connections.Close(c));
    }

    /// <summary>The numbers Windows gives to outgoing connections.</summary>
    private static (int first, int count) PortsFor(string family)
    {
        var found = Regex.Matches(Netsh($"int {family} show dynamicport tcp"), @":\s*(\d+)");
        return found.Count >= 2 && int.TryParse(found[0].Groups[1].Value, out int first) && int.TryParse(found[1].Groups[1].Value, out int count) && first is > 1023 and < 65536 && count >= 255 && first + count <= 65536 ? (first, count) : (49152, 16384);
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

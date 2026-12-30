using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ZandFuse.Core.Links;

namespace ZandFuse.Core.Routing;

public enum TargetKind
{
    /// <summary>Leave it to Windows (its main connection).</summary>
    Windows,
    /// <summary>Spread new connections over every link that is switched on.</summary>
    Combined,
    /// <summary>One chosen link.</summary>
    Link,
    /// <summary>No internet at all; the local network still works.</summary>
    Blocked,
}

public sealed record RouteTarget
{
    public TargetKind Kind { get; init; }
    public string? LinkId { get; init; }
    /// <summary>When the chosen link is down: true = stay offline, false = use another connection.</summary>
    public bool Strict { get; init; }

    public static readonly RouteTarget Windows = new();
    public static readonly RouteTarget Combined = new() { Kind = TargetKind.Combined };
    public static readonly RouteTarget Blocked = new() { Kind = TargetKind.Blocked };
    public static RouteTarget To(string linkId, bool strict = false) => new() { Kind = TargetKind.Link, LinkId = linkId, Strict = strict };
}

public sealed record AppRule
{
    public required string Path { get; init; }
    public string Name { get; init; } = "";
    public RouteTarget Target { get; init; } = RouteTarget.Windows;
}

public enum LinkRole { Normal, Backup, Off }

public sealed record LinkPreference
{
    public required string Id { get; init; }
    public LinkRole Role { get; init; }
    /// <summary>Measured by the speed test, in bytes per second. 0 = not measured.</summary>
    public double MeasuredDown { get; init; }
    /// <summary>Monthly allowance in bytes. 0 = unlimited.</summary>
    public long MonthlyLimit { get; init; }
}

public sealed record RoutingConfig
{
    public bool Enabled { get; init; } = true;
    public RouteTarget Default { get; init; } = RouteTarget.Windows;
    public List<AppRule> Apps { get; init; } = [];
    public List<LinkPreference> Links { get; init; } = [];
    public bool KeepWifiWithCable { get; init; }

    public LinkPreference Preference(string linkId) => Links.FirstOrDefault(l => l.Id == linkId) ?? new LinkPreference { Id = linkId };

    /// <summary>Throws when a config coming over the pipe is malformed.</summary>
    public void Validate()
    {
        if (Apps is null || Links is null || Default is null) throw new InvalidDataException("Missing section");
        if (Apps.Count > 2000 || Links.Count > 200) throw new InvalidDataException("Too many entries");
        foreach (var app in Apps)
        {
            if (app?.Target is null || string.IsNullOrWhiteSpace(app.Path) || app.Path.Length > 1000 || !System.IO.Path.IsPathFullyQualified(app.Path) || app.Path.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidDataException("Bad app path");
        }
        foreach (var target in Apps.Select(a => a.Target).Append(Default))
            if (!Enum.IsDefined(target.Kind) || (target.Kind == TargetKind.Link && !Guid.TryParse(target.LinkId, out _))) throw new InvalidDataException("Bad target");
        foreach (var link in Links)
            if (link is null || !Guid.TryParse(link.Id, out _) || !Enum.IsDefined(link.Role) || !double.IsFinite(link.MeasuredDown) || link.MonthlyLimit < 0) throw new InvalidDataException("Bad link");
    }
}

/// <summary>Why no link is left to use.</summary>
public enum NoLine { NoInternet, SwitchedOff, LimitReached }

/// <summary>Picks which links share the work, honouring roles, health and data limits.</summary>
public static class LinkPool
{
    public static List<LinkState> Usable(IEnumerable<LinkState> states, RoutingConfig config, Func<string, long>? monthlyUse = null)
    {
        bool Allowed(LinkState s, LinkRole role)
        {
            var p = config.Preference(s.Link.Id);
            return s.Health == LinkHealth.Online && s.Link.Kind != LinkKind.Vpn && p.Role == role
                && (p.MonthlyLimit == 0 || monthlyUse is null || monthlyUse(s.Link.Id) < p.MonthlyLimit);
        }
        var all = states.ToList();
        var normal = all.Where(s => Allowed(s, LinkRole.Normal)).ToList();
        return normal.Count > 0 ? normal : [.. all.Where(s => Allowed(s, LinkRole.Backup))];
    }

    public static NoLine WhyNone(IEnumerable<LinkState> states, RoutingConfig config, Func<string, long>? monthlyUse = null)
    {
        var online = states.Where(s => s.Health == LinkHealth.Online && s.Link.Kind != LinkKind.Vpn).ToList();
        if (online.Count == 0) return NoLine.NoInternet;
        return online.All(s => config.Preference(s.Link.Id).Role == LinkRole.Off) ? NoLine.SwitchedOff : NoLine.LimitReached;
    }

    public static string Explain(NoLine why) => why switch
    {
        NoLine.SwitchedOff => "Every connection that is online is set to \"Don't use\" on the MultiNet page.",
        NoLine.LimitReached => "Every connection that is online has reached its monthly data limit.",
        _ => "No internet connection is available right now.",
    };

    /// <summary>Relative share of new connections for each of these links: capacity, reduced while a link is already busy.</summary>
    public static List<double> Weights(IReadOnlyList<LinkState> pool, RoutingConfig config)
    {
        double Known(LinkState s) => Math.Clamp(Math.Max(config.Preference(s.Link.Id).MeasuredDown, s.PeakDown), 250_000, 1_000_000_000);
        double best = pool.Count == 0 ? 0 : pool.Max(Known);
        return [.. pool.Select(s =>
        {
            // A link nobody measured yet may only look slow because it was idle so far.
            double capacity = config.Preference(s.Link.Id).MeasuredDown > 0 ? Known(s) : Math.Max(Known(s), best / 4);
            return capacity * (1 - 0.7 * Math.Clamp(s.DownBytesPerSecond / capacity, 0, 1));
        })];
    }
}

/// <summary>
/// Windows numbers new connections one after another (local ports 50001, 50002, ...). Each line owns its share of
/// these numbers, so connections spread by themselves, even a bunch that an app opens in the same instant.
/// </summary>
public static class PortShare
{
    /// <summary>Windows looks through all of these for every new connection; 4000 take about 0.15 ms.</summary>
    public const int MostRules = 6000;

    /// <summary>The repeating pattern: which line owns each slot. No line is left out completely.</summary>
    public static int[] Slots(IReadOnlyList<double> weights)
    {
        int lines = weights.Count, period = 8;
        double total = weights.Sum(w => Math.Max(1e-9, w));
        var share = weights.Select(w => Math.Max(1e-9, w) / total).ToArray();
        // A far slower line needs a longer pattern to get little enough.
        while (period < 32 && (share.Min() * period < 0.75 || lines * 2 > period)) period *= 2;
        period = Math.Max(period, lines);
        var count = share.Select(s => Math.Max(1, (int)(s * period))).ToArray();
        while (count.Sum() < period) count[Enumerable.Range(0, lines).MaxBy(i => share[i] * period - count[i])]++;
        while (count.Sum() > period) count[Enumerable.Range(0, lines).Where(i => count[i] > 1).MaxBy(i => count[i] - share[i] * period)]--;

        // Two rounds where possible, so that three or four connections meet both lines too.
        int rounds = lines == 2 && count.Min() > 1 ? 2 : 1;
        var slots = new List<int>();
        for (int r = 0; r < rounds; r++)
            for (int i = 0; i < lines; i++) slots.AddRange(Enumerable.Repeat(i, count[i] * (r + 1) / rounds - count[i] * r / rounds));
        return [.. slots];
    }

    /// <summary>The line with most slots. It gets one rule for everything; only the others need rules per port.</summary>
    public static int Main(int[] slots) => slots.GroupBy(s => s).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;

    /// <summary>Port ranges, both ends included, of every line but the main one.</summary>
    /// <param name="copies">How many programs need their own set of these rules.</param>
    public static List<(int line, ushort from, ushort to)> Ranges(int[] slots, int first, int count, int copies)
    {
        int main = Main(slots), runs = Enumerable.Range(0, slots.Length).Count(i => slots[i] != main && (i == 0 || slots[i - 1] != slots[i]));
        int wide = Math.Max(1, (int)Math.Ceiling((double)count / slots.Length * runs * copies / Math.Max(slots.Length * copies, MostRules - slots.Length * copies)));
        var ranges = new List<(int, ushort, ushort)>();
        for (int at = 0, end; at < count; at = end)
        {
            int line = slots[at / wide % slots.Length];
            for (end = at + 1; end < count && slots[end / wide % slots.Length] == line; end++) { }
            if (line != main) ranges.Add((line, (ushort)(first + at), (ushort)(first + end - 1)));
        }
        return ranges;
    }

    /// <summary>True when the pattern no longer fits what the lines can carry now.</summary>
    public static bool WorthChanging(int[] slots, IReadOnlyList<double> weights)
    {
        double total = weights.Sum(w => Math.Max(1e-9, w));
        return Enumerable.Range(0, weights.Count).Any(i =>
        {
            double now = slots.Count(s => s == i) / (double)slots.Length, wanted = weights[i] / total;
            return Math.Abs(now - wanted) > 0.1 || (now > 2.5 * wanted && now > 0.04) || wanted > 2.5 * now;
        });
    }
}

/// <summary>
/// An open connection cannot move to another line. This notices apps whose connections are older than the choice
/// that applies to them now, so the person can have them reconnect.
/// </summary>
public sealed class StuckApps
{
    private const int Enough = 16, Most = 28, Gone = 8;
    private const long Busy = 500_000;
    private static readonly long Rest = (long)TimeSpan.FromMinutes(30).TotalMilliseconds;

    private enum Seen { Fine, Quiet, Stuck }

    // Two points for every second on the wrong line, one less for every quiet second: eight busy seconds are enough.
    // Downloads arrive in bursts, and Steam pauses while it writes to the disk, so a short silence says little.
    private readonly Dictionary<string, (int points, bool shown, long speed)> _watched = [];
    private readonly Dictionary<string, (long at, RouteTarget target)> _tried = [];
    private RoutingConfig _config = new();

    /// <summary>The app was made to reconnect. If that changes nothing, it chooses its line itself: do not ask again soon, unless the person chooses something else for it.</summary>
    public void Tried(string path) { lock (_watched) { _tried[path] = (Environment.TickCount64, _config.Apps.LastOrDefault(a => AppIdentity.Key(a.Path) == AppIdentity.Key(path))?.Target ?? _config.Default); _watched.Remove(path); } }

    /// <summary>Call once a second. <paramref name="pool"/> are the lines that share the work. Returns paths, the busiest first.</summary>
    public IReadOnlyList<string> Update(RoutingConfig config, IReadOnlyCollection<string> pool, IEnumerable<AppTraffic> apps)
    {
        lock (_watched) return Look(config, pool, apps);
    }

    private IReadOnlyList<string> Look(RoutingConfig config, IReadOnlyCollection<string> pool, IEnumerable<AppTraffic> apps)
    {
        _config = config;
        var rules = config.Apps.GroupBy(a => AppIdentity.Key(a.Path)).ToDictionary(g => g.Key, g => g.Last().Target);
        var now = apps.GroupBy(a => a.Path).ToDictionary(g => g.Key, g => g.First());
        foreach (string path in now.Keys.Union(_watched.Keys).ToList())
        {
            var target = rules.GetValueOrDefault(AppIdentity.Key(path), config.Default);
            if (_tried.TryGetValue(path, out var last)) if (last.target == target && Environment.TickCount64 - last.at < Rest) continue; else _tried.Remove(path);
            var app = now.GetValueOrDefault(path) ?? new AppTraffic { Path = path };
            var (points, shown, speed) = _watched.GetValueOrDefault(path);
            switch (Judge(target, pool, app))
            {
                case Seen.Fine: _watched.Remove(path); continue;
                case Seen.Stuck: points = Math.Min(points + 2, Most); speed = app.Tcp.Values.Sum(); break;
                default: points--; break;
            }
            shown = points >= Enough || shown && points > Gone;
            if (points <= 0) _watched.Remove(path); else _watched[path] = (points, shown, speed);
        }
        return [.. _watched.Where(w => w.Value.shown).OrderByDescending(w => w.Value.speed).Select(w => w.Key)];
    }

    private static Seen Judge(RouteTarget target, IReadOnlyCollection<string> pool, AppTraffic app)
    {
        long all = app.Tcp.Values.Sum();
        switch (target.Kind)
        {
            case TargetKind.Combined:
                if (pool.Count < 2 || app.Open.Count(o => o.Value > 0) > 1) return Seen.Fine;
                // A single connection can never be shared, and two may be a coincidence.
                return all >= Busy && app.Open.Values.Sum() >= 3 ? Seen.Stuck : Seen.Quiet;
            case TargetKind.Link when pool.Contains(target.LinkId!):
                long wrong = app.Tcp.Where(t => t.Key != target.LinkId && app.Open.GetValueOrDefault(t.Key) > 0).Sum(t => t.Value);
                return wrong >= Busy / 5 ? Seen.Stuck : all >= Busy / 5 ? Seen.Fine : Seen.Quiet;
            default: return Seen.Fine;
        }
    }
}

/// <summary>
/// Weighted rendezvous hashing: the same key always gets the same link, and when a link appears or
/// goes away only the keys that must move do.
/// </summary>
public static class StableChoice
{
    public static T Pick<T>(string key, IReadOnlyList<T> items, Func<T, string> id, Func<T, double> weight)
    {
        T best = items[0];
        double bestScore = double.MinValue;
        foreach (var item in items)
        {
            byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key + "|" + id(item)));
            double unit = (BitConverter.ToUInt32(hash) + 0.5) / (uint.MaxValue + 1.0);
            double score = -Math.Max(1e-9, weight(item)) / Math.Log(unit);
            if (score > bestScore) { bestScore = score; best = item; }
        }
        return best;
    }
}

/// <summary>
/// Many apps put their version in the folder name (Discord, Store apps...). Two paths with the same
/// key are the same app before and after an update, so a rule keeps working.
/// </summary>
public static partial class AppIdentity
{
    [GeneratedRegex(@"\\(?<name>[^\\_]+)_(?<ver>[\d.]+)_(?<arch>[^\\_]*)_(?<res>[^\\_]*)_(?<pub>[a-z0-9]{13})\\", RegexOptions.IgnoreCase)]
    private static partial Regex StorePackage();

    [GeneratedRegex(@"\\(?<pre>app-|v|version-)?\d+(\.\d+){1,4}(?<post>[-+][^\\]*)?(?=\\)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionFolder();

    public static string Key(string path)
    {
        string p = StorePackage().Replace(path, @"\${name}_*_${pub}\");
        p = VersionFolder().Replace(p, @"\${pre}*");
        return p.ToLowerInvariant();
    }
}

public sealed record AppTraffic
{
    public required string Path { get; init; }
    public long DownPerSecond { get; init; }
    public long UpPerSecond { get; init; }
    /// <summary>Link id → bytes per second, both directions.</summary>
    public Dictionary<string, long> PerLink { get; init; } = [];
    /// <summary>The part of it that belongs to connections (TCP), which stay on their link until they close.</summary>
    public Dictionary<string, long> Tcp { get; init; } = [];
    /// <summary>Link id → open connections to the internet. Only filled in for busy apps.</summary>
    public Dictionary<string, int> Open { get; init; } = [];
}

public sealed record RoutingStatus
{
    public string Version { get; init; } = "";
    public bool Active { get; init; }
    /// <summary>Links currently sharing the combined traffic.</summary>
    public List<string> Combining { get; init; } = [];
    public bool PausedForVpn { get; init; }
    public string? Error { get; init; }
    public List<AppTraffic> Apps { get; init; } = [];
    /// <summary>Link id → bytes this month.</summary>
    public Dictionary<string, long> MonthlyUse { get; init; } = [];
    /// <summary>Programs whose open connections are older than the choice that applies to them now, the busiest first.</summary>
    public List<string> Stuck { get; init; } = [];
}

public sealed record PipeRequest
{
    public string Op { get; init; } = "status";
    public RoutingConfig? Config { get; init; }
    /// <summary>For "reconnect": the program whose open connections are closed, so that it opens new ones.</summary>
    public string? App { get; init; }
}

public sealed record PipeReply
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public RoutingStatus? Status { get; init; }
    /// <summary>How many connections "reconnect" closed.</summary>
    public int Closed { get; init; }
}

public static class Json
{
    public const string PipeName = "ZandFuse.Routing.v1";
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    public static readonly JsonSerializerOptions Pretty = new(Options) { WriteIndented = true };

    /// <summary>Writes through a temp file so a crash can never leave a half-written one.</summary>
    public static void SaveAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, Pretty);
            stream.Flush(true);
        }
        File.Move(temp, path, true);
    }

    public static T? Load<T>(string path) where T : class
    {
        try { using var s = File.OpenRead(path); return JsonSerializer.Deserialize<T>(s, Options); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (JsonException) { try { File.Copy(path, path + ".broken", true); } catch (IOException) { } return null; }
    }
}

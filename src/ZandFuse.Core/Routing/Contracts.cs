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

    /// <summary>Relative share of new connections: capacity, reduced while a link is already busy.</summary>
    public static double Weight(LinkState s, RoutingConfig config)
    {
        double capacity = Math.Max(config.Preference(s.Link.Id).MeasuredDown, s.PeakDown);
        capacity = Math.Clamp(capacity, 250_000, 1_000_000_000);
        double busy = Math.Clamp(s.DownBytesPerSecond / capacity, 0, 1);
        return capacity * (1 - 0.7 * busy);
    }
}

/// <summary>Smooth weighted round robin: proportional shares without long runs on one link.</summary>
public sealed class WeightedPicker
{
    private readonly Dictionary<string, double> _credit = [];

    public T Pick<T>(IReadOnlyList<T> items, Func<T, string> id, Func<T, double> weight)
    {
        double total = 0;
        T best = items[0];
        double bestCredit = double.MinValue;
        foreach (var item in items)
        {
            double w = Math.Max(1e-9, weight(item));
            total += w;
            double credit = _credit.GetValueOrDefault(id(item)) + w;
            _credit[id(item)] = credit;
            if (credit > bestCredit) { bestCredit = credit; best = item; }
        }
        _credit[id(best)] -= total;
        // Weights move with load; keep stale credit from dominating after a big change.
        foreach (var key in _credit.Keys.ToArray()) _credit[key] = Math.Clamp(_credit[key], -2 * total, 2 * total);
        return best;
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
}

public sealed record PipeRequest
{
    public string Op { get; init; } = "status";
    public RoutingConfig? Config { get; init; }
}

public sealed record PipeReply
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public RoutingStatus? Status { get; init; }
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

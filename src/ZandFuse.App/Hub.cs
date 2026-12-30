using System.Diagnostics;
using System.Security.Principal;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using ZandFuse.Core.Downloads;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;
using Windows.UI;

namespace ZandFuse.App;

public sealed record AppSettings
{
    public RoutingConfig Routing { get; init; } = new();
    public DownloadSettings Downloads { get; init; } = new();
    public string Theme { get; init; } = "System";
    public bool KeepRunning { get; init; } = true;
    public bool WatchClipboard { get; init; }
    public bool CheckForUpdates { get; init; } = true;
    /// <summary>For screenshots: no network names and no addresses on any page.</summary>
    public bool HideNames { get; init; }
    /// <summary>Id of the server the speed test uses.</summary>
    public string SpeedServer { get; init; } = "auto";
    public List<CustomServer> OwnServers { get; init; } = [];
    /// <summary>Each connection keeps its color for good, whatever else comes and goes.</summary>
    public Dictionary<string, int> LinkColors { get; init; } = [];
    /// <summary>Names of connections seen before, so a rule can name one that is unplugged right now.</summary>
    public Dictionary<string, string> LinkNames { get; init; } = [];
}

public enum ServiceState { Unknown, Missing, Stopped, NoAccess, Running }

/// <summary>Everything the pages share. Created once at start-up, lives as long as the app.</summary>
public static class Hub
{
    public static readonly string Folder = Environment.GetEnvironmentVariable("ZANDFUSE_DATA") is { Length: > 0 } custom
        ? custom : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZandFuse");

    /// <summary>A copy with its own data folder (for testing) runs beside the normal one and leaves this PC's routing alone.</summary>
    public static readonly bool Separate = Environment.GetEnvironmentVariable("ZANDFUSE_DATA") is { Length: > 0 };

    private static readonly string SettingsPath = Path.Combine(Folder, "settings.json");
    private static readonly RoutingClient Client = new();
    private static DispatcherQueue _ui = null!;
    private static DispatcherQueueTimer _timer = null!;
    private static bool _pushed, _asking;

    public static AppSettings Settings { get; private set; } = new();
    public static LinkMonitor Links { get; private set; } = null!;
    public static DownloadManager Downloads { get; private set; } = null!;
    public static RoutingStatus? Status { get; private set; }
    public static ServiceState Service { get; private set; }
    /// <summary>The links that share the work: switched on, online and below their data limit.</summary>
    public static List<LinkState> Usable => LinkPool.Usable(Links.States, Settings.Routing, Used);

    // The service counts. While it cannot be asked, its last word stands.
    private static volatile Dictionary<string, long> _used = [];
    /// <summary>Bytes this month.</summary>
    public static long Used(string linkId) => _used.GetValueOrDefault(linkId);

    /// <summary>Once a second on the UI thread, with fresh numbers.</summary>
    public static event Action? Beat;
    /// <summary>Connections, routing or the service changed. UI thread.</summary>
    public static event Action? Changed;

    public static void Start(DispatcherQueue ui)
    {
        _ui = ui;
        if (!Separate) AdoptOldName();
        Settings = Json.Load<AppSettings>(SettingsPath) ?? new AppSettings();
        try { Settings.Routing.Validate(); } catch (InvalidDataException) { Settings = Settings with { Routing = new() }; }
        Link.HideNetworkNames = Settings.HideNames;
        Links = new LinkMonitor();
        Links.Changed += () => _ui.TryEnqueue(() => { RememberLinks(); Changed?.Invoke(); });
        Downloads = new DownloadManager(Links, () => Settings.Routing, Settings.Downloads, Path.Combine(Folder, "downloads.json"), Used);
        RememberLinks();
        _timer = _ui.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += async (_, _) => await TickAsync();
        _timer.Start();
        _ = TickAsync();
    }

    private static async Task TickAsync()
    {
        if (!_asking)
        {
            _asking = true;
            try { await AskServiceAsync(); } finally { _asking = false; }
        }
        Beat?.Invoke();
    }

    private static async Task AskServiceAsync()
    {
        var before = Look();
        // The app holds the person's choices; hand them over whenever we (re)connect.
        var reply = await Client.SendAsync(_pushed || Separate ? new PipeRequest() : new PipeRequest { Op = "configure", Config = Settings.Routing });
        if (reply?.Status is { } status) { (_pushed, Status, Service, _used) = (true, status, ServiceState.Running, status.MonthlyUse); }
        else { _pushed = false; Status = null; Service = QueryService(); }
        if (before != Look()) Changed?.Invoke();

        // What the pages show besides the running numbers.
        static (ServiceState, bool?, bool?, string?, string, string) Look() => (Service, Status?.Active, Status?.PausedForVpn, Status?.Error, Status is null ? "" : string.Join(',', Status.Combining), string.Join('|', Status?.Stuck ?? []) + string.Join(',', Usable.Select(s => s.Link.Id)));
    }

    /// <summary>Closes the open connections of a program that do not follow its present choice; it then opens new ones. Returns how many.</summary>
    public static async Task<int> ReconnectAsync(string path)
    {
        if (Separate) return 0;
        var reply = await Client.SendAsync(new PipeRequest { Op = "reconnect", App = path });
        if (reply?.Status is { } status) { Status = status; Changed?.Invoke(); }
        return reply?.Closed ?? 0;
    }

    private static ServiceState QueryService()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ZandMultiNet");
        if (key is null) return ServiceState.Missing;
        return Process.GetProcessesByName("ZandFuse.Service").Length > 0 ? ServiceState.NoAccess : ServiceState.Stopped;
    }

    /// <summary>Changes a routing choice, saves it and sends it to the service.</summary>
    public static void Route(Func<RoutingConfig, RoutingConfig> change)
    {
        Settings = Settings with { Routing = change(Settings.Routing) };
        Save();
        _pushed = false;
        Changed?.Invoke();
        _ = TickAsync();
    }

    public static void Change(Func<AppSettings, AppSettings> change)
    {
        Settings = change(Settings);
        Downloads.Settings = Settings.Downloads;
        Save();
    }

    public static void HideNames(bool hide)
    {
        Link.HideNetworkNames = hide;
        Change(s => s with { HideNames = hide });
        RememberLinks();
        Changed?.Invoke();
    }

    public static void Save()
    {
        try { Json.SaveAtomic(SettingsPath, Settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Debug.WriteLine(e); }
    }

    public static async Task StopAsync()
    {
        _timer.Stop();
        await Downloads.DisposeAsync();
        Links.Dispose();
        Client.Dispose();
    }

    // ------------------------------------------------------------ rules

    public static RouteTarget? RuleFor(string path)
    {
        string key = AppIdentity.Key(path);
        return Settings.Routing.Apps.LastOrDefault(a => AppIdentity.Key(a.Path) == key)?.Target;
    }

    public static void SetRule(string path, string name, RouteTarget? target)
    {
        string key = AppIdentity.Key(path);
        Route(c => c with { Apps = [.. c.Apps.Where(a => AppIdentity.Key(a.Path) != key), .. target is null ? Array.Empty<AppRule>() : [new AppRule { Path = path, Name = name, Target = target }]] });
    }

    public static void SetPreference(string linkId, Func<LinkPreference, LinkPreference> change) =>
        Route(c => c with { Links = [.. c.Links.Where(l => l.Id != linkId), change(c.Preference(linkId))] });

    public static string Describe(RouteTarget? t) => t?.Kind switch
    {
        null => "Same as other apps",
        TargetKind.Combined => "All connections together",
        TargetKind.Link => LinkName(t.LinkId!),
        TargetKind.Blocked => "No internet",
        _ => "Windows chooses",
    };

    public static string Glyph(RouteTarget? t) => t?.Kind switch
    {
        null => "\uE8FD",
        TargetKind.Combined => "\uEA3C",
        TargetKind.Link => Links.Find(t.LinkId!) is { } s ? Glyph(s.Link.Kind) : "\uE71B",
        TargetKind.Blocked => "\uE733",
        _ => "\uE770",
    };

    // ------------------------------------------------------------ links

    public static string LinkName(string id) => Links.Find(id)?.Link.Title ?? Link.Shown(Settings.LinkNames.GetValueOrDefault(id, "Unknown connection"));

    public static string Glyph(LinkKind kind) => kind switch
    {
        LinkKind.Ethernet => "\uE839", LinkKind.WiFi => "\uE701", LinkKind.Phone => "\uE8EA", LinkKind.Cellular => "\uEC3B", LinkKind.Vpn => "\uE705", _ => "\uE774",
    };

    private static void RememberLinks()
    {
        bool changed = false;
        var colors = new Dictionary<string, int>(Settings.LinkColors);
        var names = new Dictionary<string, string>(Settings.LinkNames);
        foreach (var s in Links.States)
        {
            if (!colors.ContainsKey(s.Link.Id)) { colors[s.Link.Id] = Enumerable.Range(0, 1000).First(i => !colors.ContainsValue(i)); changed = true; }
            if (names.GetValueOrDefault(s.Link.Id) != s.Link.Title) { names[s.Link.Id] = s.Link.Title; changed = true; }
        }
        if (!changed) return;
        Settings = Settings with { LinkColors = colors, LinkNames = names };
        Save();
    }

    // Fixed order, checked for color-blind separation in light and dark. Never re-sorted or cycled.
    private static readonly Color[] Light = [Hex(0x257de0), Hex(0xf47230), Hex(0x00b894), Hex(0xf2a600), Hex(0xee7fac), Hex(0x008a17), Hex(0x6a4ce2), Hex(0xec4647)];
    private static readonly Color[] Dark = [Hex(0x338ced), Hex(0xe76624), Hex(0x00a888), Hex(0xd28e05), Hex(0xe24d8b), Hex(0x0aac23), Hex(0x9887ef), Hex(0xeb6263)];

    private static Color Hex(int rgb) => ColorHelper.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    public static Color ColorOf(string linkId, ElementTheme theme)
    {
        var set = theme == ElementTheme.Dark ? Dark : Light;
        return Settings.LinkColors.TryGetValue(linkId, out int slot) && slot < set.Length ? set[slot] : Hex(0x8a8a8a);
    }

    public static SolidColorBrush BrushOf(string linkId, ElementTheme theme) => new(ColorOf(linkId, theme));

    // ------------------------------------------------------------ service control

    /// <summary>Runs the service program elevated (Windows asks first). True when it reports success.</summary>
    public static async Task<bool> RunServiceToolAsync(string verb)
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "ZandFuse.Service.exe");
        if (!File.Exists(exe)) return false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            using var p = Process.Start(new ProcessStartInfo(exe, $"{verb} {identity.User}") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            if (p is null) return false;
            await p.WaitForExitAsync();
            _ = TickAsync();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; } // the prompt was declined
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // Task Manager and Windows Settings keep their own switch for each entry. An odd first byte means "off".
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public static bool StartsWithWindows
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            return k?.GetValue("ZandFuse") is string && !(approved?.GetValue("ZandFuse") is byte[] { Length: > 0 } state && (state[0] & 1) == 1);
        }
        set
        {
            using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, true)) approved?.DeleteValue("ZandFuse", false);
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue("ZandFuse", $"\"{Environment.ProcessPath}\" --background"); else k.DeleteValue("ZandFuse", false);
        }
    }

    /// <summary>Up to version 1.1.3 the app had another name. Takes over what that left for this person; the setup does the rest.</summary>
    private static void AdoptOldName()
    {
        try
        {
            using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true))
                if (run?.GetValue("ZandDM") is not null) { StartsWithWindows = true; run.DeleteValue("ZandDM", false); }
            foreach (string browser in new[] { @"Google\Chrome", @"Microsoft\Edge", @"BraveSoftware\Brave-Browser", "Chromium" })
                Registry.CurrentUser.DeleteSubKeyTree($@"Software\{browser}\NativeMessagingHosts\com.zanddm.host", false);
            string old = Path.Combine(Path.GetDirectoryName(Folder)!, "Zand Download Manager");
            if (!Directory.Exists(old)) return;
            Directory.CreateDirectory(Folder);
            foreach (string name in new[] { "settings.json", "downloads.json" })
                if (File.Exists(Path.Combine(old, name)) && !File.Exists(Path.Combine(Folder, name))) File.Copy(Path.Combine(old, name), Path.Combine(Folder, name));
            Directory.Delete(old, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { } // an update may still run from there: next start
    }
}

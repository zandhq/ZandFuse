using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using ZandFuse.Core.Downloads;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;

namespace ZandFuse.App.Pages;

public abstract class Row : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string name = "") { if (!EqualityComparer<T>.Default.Equals(field, value)) { field = value; Raise(name); } }
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new(name));
}

public sealed partial class AppRow(string path) : Row
{
    private string _speed = "", _detail = "", _choice = "", _glyph = "";
    private BitmapImage? _icon;
    private bool _strict;
    private Visibility _strictVisible = Visibility.Collapsed, _stuckVisible = Visibility.Collapsed;

    public string Path { get; } = path;
    public string Key { get; } = AppIdentity.Key(path);
    public string Name { get; } = AppInfo.Name(path);
    public string Speed { get => _speed; set => Set(ref _speed, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public string Choice { get => _choice; set { Set(ref _choice, value); Raise(nameof(ChoiceLabel)); } }
    public string ChoiceLabel => $"Connection for {Name}: {Choice}";
    public string Glyph { get => _glyph; set => Set(ref _glyph, value); }
    public bool Strict { get => _strict; set => Set(ref _strict, value); }
    public Visibility StrictVisible { get => _strictVisible; set => Set(ref _strictVisible, value); }
    public Visibility StuckVisible { get => _stuckVisible; set => Set(ref _stuckVisible, value); }
    public string ReconnectLabel => "Reconnect " + Name;
    public BitmapImage? Icon { get => _icon; set { Set(ref _icon, value); Raise(nameof(NoIcon)); } }
    public Visibility NoIcon => _icon is null ? Visibility.Visible : Visibility.Collapsed;
}

public sealed partial class AppsPage : Page
{
    private readonly ObservableCollection<AppRow> _shown = [];
    private readonly List<AppRow> _all = [];

    public AppsPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        List.ItemsSource = _shown;
        Loaded += (_, _) => { Hub.Beat += Refresh; Hub.Changed += Refresh; Arrange(); Refresh(); };
        Unloaded += (_, _) => { Hub.Beat -= Refresh; Hub.Changed -= Refresh; };
    }

    /// <summary>Sorted when the page opens, then left alone so rows do not jump under the pointer.</summary>
    private void Arrange()
    {
        Collect();
        var speed = (Hub.Status?.Apps ?? []).GroupBy(a => AppIdentity.Key(a.Path)).ToDictionary(g => g.Key, g => g.Sum(a => a.DownPerSecond + a.UpPerSecond));
        var sorted = _all.OrderByDescending(r => Hub.RuleFor(r.Path) is not null).ThenByDescending(r => speed.GetValueOrDefault(r.Key)).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        _all.Clear();
        _all.AddRange(sorted);
        Filter();
    }

    private void Collect()
    {
        var known = _all.Select(r => r.Key).ToHashSet();
        var paths = Hub.Settings.Routing.Apps.Select(a => a.Path).Concat((Hub.Status?.Apps ?? []).Select(a => a.Path)).Concat(WindowedPrograms.List());
        foreach (string path in paths)
        {
            if (path == "System" || !known.Add(AppIdentity.Key(path))) continue;
            var row = new AppRow(path);
            _all.Add(row);
            if (Matches(row)) _shown.Add(row);
            _ = LoadIconAsync(row);
        }
    }

    private static async Task LoadIconAsync(AppRow row) => row.Icon = await AppInfo.IconAsync(row.Path);

    private bool Matches(AppRow r) => string.IsNullOrWhiteSpace(Search.Text) || r.Name.Contains(Search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase) || System.IO.Path.GetFileName(r.Path).Contains(Search.Text.Trim(), StringComparison.OrdinalIgnoreCase);
    private void Filter() { _shown.Clear(); foreach (var r in _all.Where(Matches)) _shown.Add(r); }
    private void OnSearch(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => Filter();

    private void Refresh()
    {
        Bar.IsOpen = Hub.Service != ServiceState.Running && Hub.Service != ServiceState.Unknown;
        List.IsEnabled = DefaultButton.IsEnabled = Hub.Service == ServiceState.Running;
        Collect();
        var traffic = (Hub.Status?.Apps ?? []).GroupBy(a => AppIdentity.Key(a.Path)).ToDictionary(g => g.Key);
        var stuck = (Hub.Status?.Stuck ?? []).Select(AppIdentity.Key).ToHashSet();
        foreach (var row in _all)
        {
            row.StuckVisible = stuck.Contains(row.Key) ? Visibility.Visible : Visibility.Collapsed;
            var rule = Hub.RuleFor(row.Path);
            (row.Choice, row.Glyph) = (Hub.Describe(rule), Hub.Glyph(rule));
            row.StrictVisible = rule?.Kind == TargetKind.Link ? Visibility.Visible : Visibility.Collapsed;
            row.Strict = rule?.Strict ?? false;
            if (traffic.TryGetValue(row.Key, out var t))
            {
                row.Speed = Format.Bits(t.Sum(a => a.DownPerSecond + a.UpPerSecond));
                var used = t.SelectMany(a => a.PerLink.Keys).Distinct().Select(Hub.LinkName).ToList();
                row.Detail = used.Count > 0 ? (stuck.Contains(row.Key) ? "Still using " : "Using ") + string.Join(" and ", used) + (stuck.Contains(row.Key) ? " until it reconnects" : "") : System.IO.Path.GetFileName(row.Path);
            }
            else { row.Speed = ""; row.Detail = rule?.Kind == TargetKind.Link && Hub.Links.Find(rule.LinkId!) is null ? (rule.Strict ? "Offline until that connection is back" : "That connection is away; using another one") : System.IO.Path.GetFileName(row.Path); }
        }
        var all = Hub.Settings.Routing.Default;
        DefaultButton.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { new FontIcon { Glyph = Hub.Glyph(all), FontSize = 16 }, new TextBlock { Text = Hub.Describe(all), MaxWidth = 170, TextTrimming = TextTrimming.CharacterEllipsis } } };
    }

    // ------------------------------------------------------------ choosing

    private static MenuFlyout Menu(RouteTarget? current, bool forDefault, Action<RouteTarget?> pick)
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        void Add(RouteTarget? target, string text)
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "route", IsChecked = target?.Kind == current?.Kind && target?.LinkId == current?.LinkId, Icon = new FontIcon { Glyph = Hub.Glyph(target) } };
            item.Click += (_, _) => pick(target);
            menu.Items.Add(item);
        }
        if (!forDefault) { Add(null, "Same as other apps"); menu.Items.Add(new MenuFlyoutSeparator()); }
        Add(RouteTarget.Combined, "All connections together");
        foreach (var s in Hub.Links.States) Add(RouteTarget.To(s.Link.Id), s.Link.Title);
        if (current?.Kind == TargetKind.Link && Hub.Links.Find(current.LinkId!) is null) Add(RouteTarget.To(current.LinkId!), Hub.LinkName(current.LinkId!) + " (not connected)");
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(RouteTarget.Windows, "Windows chooses");
        if (!forDefault) Add(RouteTarget.Blocked, "No internet");
        return menu;
    }

    private void OnChoose(object sender, RoutedEventArgs e)
    {
        var button = (DropDownButton)sender;
        var row = (AppRow)button.Tag;
        var now = Hub.RuleFor(row.Path);
        // Choosing the same connection again keeps "only this one" as it is.
        Menu(now, false, t => { if (t is null || t.Kind != TargetKind.Link || t.LinkId != now?.LinkId) Hub.SetRule(row.Path, row.Name, t); Refresh(); }).ShowAt(button);
    }

    private void OnDefault(object sender, RoutedEventArgs e) => Menu(Hub.Settings.Routing.Default, true, t => { Hub.Route(c => c with { Default = t! }); Refresh(); }).ShowAt(DefaultButton);

    private void OnStrict(object sender, RoutedEventArgs e)
    {
        var button = (Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)sender;
        var row = (AppRow)button.Tag;
        if (Hub.RuleFor(row.Path) is { Kind: TargetKind.Link } rule) Hub.SetRule(row.Path, row.Name, rule with { Strict = button.IsChecked == true });
    }

    private async void OnReconnect(object sender, RoutedEventArgs e)
    {
        var row = (AppRow)((Button)sender).Tag;
        if (Hub.Status?.Stuck.FirstOrDefault(p => AppIdentity.Key(p) == row.Key) is { } path) await Reconnect.AskAsync(this, path);
        Refresh();
    }

    private async void OnAddApp(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Desktop };
        picker.FileTypeFilter.Add(".exe");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.Window.Handle);
        if (await picker.PickSingleFileAsync() is not { } file) return;
        Search.Text = "";
        var row = _all.FirstOrDefault(r => r.Key == AppIdentity.Key(file.Path));
        if (row is null) { row = new AppRow(file.Path); _ = LoadIconAsync(row); } else _all.Remove(row);
        _all.Insert(0, row);
        Filter();
        Refresh();
        List.ScrollIntoView(row);
    }
}

/// <summary>Programs with a visible window: the ones a person thinks of as "my apps", even before they send anything.</summary>
internal static unsafe partial class WindowedPrograms
{
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial nint OpenProcess(uint access, int inherit, uint pid);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial int CloseHandle(nint h);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial int QueryFullProcessImageNameW(nint h, uint flags, char* name, ref uint size);

    [System.Runtime.InteropServices.LibraryImport("ntdll.dll")] private static partial int NtQueryInformationProcess(nint h, int kind, nint* info, int size, int* got);

    private static List<string> _last = [];
    private static long _next;

    public static List<string> List()
    {
        if (Environment.TickCount64 < _next) return _last;
        _next = Environment.TickCount64 + 5000;
        var found = new List<string>();
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            using (p)
            {
                try { if (p.MainWindowHandle == 0 || p.Id == Environment.ProcessId) continue; } catch (InvalidOperationException) { continue; }
                if (Look((uint)p.Id, out uint parent) is not { } path) continue;
                found.Add(path);
                // Steam shows its window through a helper in a folder below its own, but loads games itself. Both belong in the list.
                if (Look(parent, out _) is { } main && Path.GetDirectoryName(main) is { Length: > 3 } folder && path.StartsWith(folder + '\\', StringComparison.OrdinalIgnoreCase)) found.Add(main);
            }
        }
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return _last = [.. found.Distinct(StringComparer.OrdinalIgnoreCase).Where(f => !f.StartsWith(windows, StringComparison.OrdinalIgnoreCase))];
    }

    /// <summary>Where a running program is, and which one started it.</summary>
    private static string? Look(uint id, out uint parent)
    {
        parent = 0;
        nint h = id == 0 ? 0 : OpenProcess(0x1000, 0, id);
        if (h == 0) return null;
        char* name = stackalloc char[1024];
        uint size = 1024;
        string? path = QueryFullProcessImageNameW(h, 0, name, ref size) != 0 ? new string(name, 0, (int)size) : null;
        nint* basic = stackalloc nint[6]; // PROCESS_BASIC_INFORMATION; the last field is the parent
        if (NtQueryInformationProcess(h, 0, basic, 6 * sizeof(nint), null) == 0) parent = (uint)basic[5];
        CloseHandle(h);
        return path;
    }
}
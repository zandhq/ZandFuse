using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using ZandFuse.Core.Downloads;
using ZandFuse.Core.Routing;
using Windows.ApplicationModel.DataTransfer;

namespace ZandFuse.App.Pages;

public sealed partial class DownloadRow(DownloadItem item) : Row
{
    private string _name = "", _status = "", _glyph = "", _mainGlyph = "", _mainName = "";
    private (DownloadState, string?, long, long?, string, bool, bool) _last;
    private int _tick;

    public DownloadItem Item { get; } = item;
    /// <summary>Goes up whenever the drawn parts of the row need a fresh look.</summary>
    public int Tick { get => _tick; set => Set(ref _tick, value); }
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public string Glyph { get => _glyph; set => Set(ref _glyph, value); }
    public string MainGlyph { get => _mainGlyph; set => Set(ref _mainGlyph, value); }
    public string MainName { get => _mainName; set => Set(ref _mainName, value); }

    public static string GlyphFor(string fileName) => FileNames.Category(fileName) switch { "Video" => "\uE8B2", "Music" => "\uE8D6", "Pictures" => "\uE8B9", "Documents" => "\uE8A5", "Programs" => "\uECAA", "Archives" => "\uF012", _ => "\uE7C3" };

    /// <param name="open">Downloads may run at this hour.</param>
    public void Refresh(bool open)
    {
        var i = Item;
        var now = (i.State, i.Error, i.Downloaded, i.Size, i.FileName, open, Hub.Settings.HideNames);
        if (!i.IsActive && now == _last) return;
        _last = now;
        Name = i.FileName;
        Glyph = GlyphFor(i.FileName);
        (MainGlyph, MainName) = i.State switch
        {
            DownloadState.Completed => ("\uE8E5", "Open file"),
            DownloadState.Paused => ("\uE768", "Resume"),
            DownloadState.Failed => ("\uE72C", "Try again"),
            _ => ("\uE769", "Pause"),
        };
        string size = i.Size is { } s ? $"{Format.Bytes(i.Downloaded)} of {Format.Bytes(s)}" : Format.Bytes(i.Downloaded);
        Status = i.State switch
        {
            DownloadState.Downloading => $"{(i.Size is null ? "" : $"{i.Progress:P0} · ")}{size} · {Format.Speed(i.Speed)}" + (i.Remaining is { } t ? $" · {Format.Time(t)} left" : ""),
            DownloadState.Connecting => "Connecting...",
            DownloadState.WaitingForInternet => $"{Waiting(i)} · {size}",
            DownloadState.Verifying => "Checking the file...",
            DownloadState.Queued => open ? "Waiting for its turn" : $"Starts at {Hub.Settings.Downloads.ScheduleFrom:hh\\:mm}",
            DownloadState.Paused => $"Paused · {size}" + (i.Probed && !i.Resumable ? " · this server cannot resume, it will start over" : ""),
            DownloadState.Failed => "Failed: " + i.Error,
            _ => $"{Format.Bytes(i.Size ?? i.Downloaded)} · {i.Finished:g}" + (i.Sha256 is null ? "" : " · checksum OK"),
        };
        Tick++;
    }

    private static string Waiting(DownloadItem i) => i.LinkIds is { Count: > 0 } ? "Waiting for the chosen connection" : Hub.Downloads.WhyNone switch
    {
        NoLine.SwitchedOff => "Waiting: every connection is set to \"Don't use\"",
        NoLine.LimitReached => "Waiting: the monthly data limit is reached",
        _ => "Waiting for internet",
    };
}

public sealed partial class DownloadsPage : Page
{
    private ObservableCollection<DownloadRow> _rows = [];
    private int _refreshing;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private string _tab = "all";

    public DownloadsPage()
    {
        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        List.ItemsSource = _rows;
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { _timer.Start(); Hub.Downloads.Changed += OnListChanged; Refresh(); };
        Unloaded += (_, _) => { _timer.Stop(); Hub.Downloads.Changed -= OnListChanged; };
    }

    /// <summary>Pausing hundreds of downloads reports hundreds of changes; one refresh covers them.</summary>
    private void OnListChanged() { if (Interlocked.Exchange(ref _refreshing, 1) == 0) DispatcherQueue.TryEnqueue(() => { _refreshing = 0; Refresh(); }); }

    private void Refresh()
    {
        var items = Hub.Downloads.Items;
        var wanted = items.Where(i => _tab switch { "open" => i.State != DownloadState.Completed, "done" => i.State == DownloadState.Completed, _ => true }).ToList();
        if (Math.Abs(wanted.Count - _rows.Count) > 40)
        {
            var have = _rows.ToDictionary(r => r.Item);
            List.ItemsSource = _rows = new(wanted.Select(i => have.GetValueOrDefault(i) ?? new DownloadRow(i)));
        }
        else
        {
            var keep = wanted.ToHashSet();
            for (int i = _rows.Count - 1; i >= 0; i--) if (!keep.Contains(_rows[i].Item)) _rows.RemoveAt(i);
            for (int i = 0; i < wanted.Count; i++) if (i >= _rows.Count || _rows[i].Item != wanted[i]) _rows.Insert(i, new DownloadRow(wanted[i]));
            while (_rows.Count > wanted.Count) _rows.RemoveAt(_rows.Count - 1);
        }
        bool open = Hub.Settings.Downloads.ScheduleOpen(DateTime.Now.TimeOfDay);
        foreach (var row in _rows) row.Refresh(open);
        Empty.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int active = items.Count(i => i.IsActive);
        int waiting = items.Count(i => i.State == DownloadState.Queued);
        Summary.Text = (active > 0 ? $"{active} running at {Format.Speed(items.Sum(i => i.Speed))} ({Format.Bits(items.Sum(i => i.Speed))})" : "") + (waiting == 0 ? "" : active > 0 ? $" · {waiting} waiting" : $"{waiting} waiting");
    }

    private void OnTab(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) { _tab = sender.SelectedItem?.Tag as string ?? "all"; if (List is not null) Refresh(); }
    private void OnAdd(object sender, RoutedEventArgs e) => _ = Intake.ShowAsync(XamlRoot);
    private async void OnAddMany(object sender, RoutedEventArgs e) => await Intake.ShowAsync(XamlRoot, many: await Intake.ReadClipboardAsync());
    private void OnRetryFailed(object sender, RoutedEventArgs e) => Hub.Downloads.RetryFailed();
    private void OnRemoveFailed(object sender, RoutedEventArgs e) => _ = ConfirmRemoveManyAsync("failed", i => i.State == DownloadState.Failed);
    private void OnRemoveOpen(object sender, RoutedEventArgs e) => _ = ConfirmRemoveManyAsync("unfinished", i => i.State != DownloadState.Completed);

    private async Task ConfirmRemoveManyAsync(string which, Func<DownloadItem, bool> filter)
    {
        var items = Hub.Downloads.Items.Where(filter).ToList();
        if (items.Count == 0) { await Say($"No {which} downloads", "There is nothing to remove."); return; }
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, CloseButtonText = "Keep", DefaultButton = ContentDialogButton.Close, PrimaryButtonText = $"Remove {items.Count}",
            Title = $"Remove {(items.Count == 1 ? $"1 {which} download" : $"{items.Count} {which} downloads")}?",
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"The {Format.Bytes(items.Sum(i => i.Downloaded))} fetched so far for them will be deleted. Finished files stay." },
        };
        var ids = items.ToHashSet();
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) await Hub.Downloads.RemoveManyAsync(i => ids.Contains(i) && filter(i));
    }
    private void OnPauseAll(object sender, RoutedEventArgs e) => Hub.Downloads.PauseAll();
    private void OnResumeAll(object sender, RoutedEventArgs e) => Hub.Downloads.ResumeAll();
    private void OnClear(object sender, RoutedEventArgs e) => Hub.Downloads.ClearCompleted();

    private static DownloadItem Of(object sender) => ((DownloadRow)((FrameworkElement)sender).Tag).Item;

    private void OnMain(object sender, RoutedEventArgs e)
    {
        var item = Of(sender);
        if (item.State == DownloadState.Completed) Open(item);
        else if (item.State is DownloadState.Paused or DownloadState.Failed) Hub.Downloads.Resume(item);
        else Hub.Downloads.Pause(item);
        Refresh();
    }

    private async void Open(DownloadItem item)
    {
        if (!File.Exists(item.FinalPath)) { await Say("The file is gone", "It was moved or deleted."); return; }
        try { Process.Start(new ProcessStartInfo(item.FinalPath) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void OnFolder(object sender, RoutedEventArgs e)
    {
        var item = Of(sender);
        string path = item.State == DownloadState.Completed ? item.FinalPath : item.PartPath;
        string explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (File.Exists(path)) Process.Start(explorer, $"/select,\"{path}\"");
        else if (Directory.Exists(item.Folder)) Process.Start(explorer, $"\"{item.Folder}\"");
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        var item = Of(sender);
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Action run) { var m = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } }; m.Click += (_, _) => run(); menu.Items.Add(m); }
        Add("Copy link", "\uE8C8", () => { var d = new DataPackage(); d.SetText(item.Url); Clipboard.SetContent(d); });
        if (item.State != DownloadState.Completed)
        {
            var limit = new MenuFlyoutSubItem { Text = "Speed limit", Icon = new FontIcon { Glyph = "\uEC4A" } };
            foreach (var (text, value) in new[] { ("No limit", 0L), ("500 KB/s", 500_000), ("1 MB/s", 1_000_000), ("5 MB/s", 5_000_000), ("10 MB/s", 10_000_000) })
            {
                var r = new RadioMenuFlyoutItem { Text = text, GroupName = "limit", IsChecked = item.SpeedLimit == value };
                r.Click += (_, _) => Hub.Downloads.LimitSpeed(item, value);
                limit.Items.Add(r);
            }
            menu.Items.Add(limit);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        if (item.State == DownloadState.Completed) Add("Remove from list", "\uE711", () => _ = Hub.Downloads.RemoveAsync(item, false));
        Add(item.State == DownloadState.Completed ? "Delete file..." : "Cancel and remove...", "\uE74D", () => _ = ConfirmRemoveAsync(item));
        menu.ShowAt((FrameworkElement)sender);
    }

    private async Task ConfirmRemoveAsync(DownloadItem item)
    {
        bool done = item.State == DownloadState.Completed;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, CloseButtonText = "Keep", DefaultButton = ContentDialogButton.Close, PrimaryButtonText = done ? "Delete file" : "Remove",
            Title = done ? "Delete this file?" : "Remove this download?",
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = done ? $"{item.FileName} will be deleted from {item.Folder}. This cannot be undone." : $"{item.FileName}: the {Format.Bytes(item.Downloaded)} fetched so far will be deleted." },
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) await Hub.Downloads.RemoveAsync(item, done);
    }

    private async Task Say(string title, string text) => await new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = title, Content = text, CloseButtonText = "OK" }.ShowAsync();
}

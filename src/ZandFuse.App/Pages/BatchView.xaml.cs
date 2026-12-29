using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using ZandFuse.Core.Downloads;

namespace ZandFuse.App.Pages;

/// <summary>One link in the list.</summary>
public sealed partial class BatchRow : Row
{
    private const string Pages = "Web pages";
    private string _name, _detail, _size = "", _glyph = "";
    private bool _chosen, _touched;

    public string Url { get; }
    public string Site { get; }
    public string Name { get => _name; private set => Set(ref _name, value); }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string Size { get => _size; private set => Set(ref _size, value); }
    public string Glyph { get => _glyph; private set => Set(ref _glyph, value); }
    /// <summary>Ticked. Once the person has decided, the lookup no longer changes it.</summary>
    public bool Chosen { get => _chosen; set { if (value == _chosen) return; _touched = true; Set(ref _chosen, value); } } // a check box also reports the value it was just given
    public string Kind { get; private set; }
    public ProbeResult? Probe { get; private set; }
    public bool Known { get; }
    public bool Checked { get; private set; }
    public bool Failed { get; private set; }

    public BatchRow(string url, bool known)
    {
        var uri = new Uri(url);
        (Url, Known, Site) = (url, known, uri.Host);
        _name = FileNames.From(null, uri, uri);
        Kind = FileNames.Category(_name);
        _glyph = DownloadRow.GlyphFor(_name);
        _detail = known ? $"{Site} · already in your downloads" : $"{Site} · waiting to be checked";
        // A link that does not look like a file is only ticked once the server confirms that it is one.
        _chosen = !known && Kind != "Other";
    }

    public void Start() { Failed = Checked = false; Detail = $"{Site} · checking..."; }

    public void Found(ProbeResult probe, string folder, bool sort)
    {
        bool page = probe.ContentType is "text/html" or "application/xhtml+xml" && !Url.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && !Url.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
        (Probe, Checked, Name) = (probe, true, probe.FileName);
        Kind = page ? Pages : FileNames.Category(Name);
        Glyph = page ? "\uE774" : DownloadRow.GlyphFor(Name);
        Size = page ? "" : probe.Size is { } s ? Format.Bytes(s) : "Size unknown";
        var there = new FileInfo(Path.Combine(sort ? Path.Combine(folder, FileNames.Category(Name)) : folder, Name));
        bool have = !page && probe.Size is not null && there.Exists && there.Length == probe.Size;
        Detail = Site + (Known ? " · already in your downloads" : page ? " · a web page, not a file" : have ? " · you already have this file" : !probe.Resumable ? " · one connection only, no resume" : "");
        Suggest(!Known && !page && !have);
    }

    public void NotFound(string why)
    {
        (Checked, Failed, Glyph, Detail) = (true, true, "\uE7BA", $"{Site} · {why.TrimEnd('.')}");
        Suggest(false);
    }

    private void Suggest(bool on) { if (!_touched) Set(ref _chosen, on, nameof(Chosen)); }
}

/// <summary>The menu for many links at once: what was found, what it is, how big it is, and what to do with it.</summary>
public sealed partial class BatchView : UserControl
{
    private readonly List<BatchRow> _rows = [];
    private readonly Dictionary<string, BatchRow> _byUrl = [];
    private readonly HashSet<string> _known;
    private readonly SemaphoreSlim _lookups = new(6);
    private readonly CancellationTokenSource _closed = new();
    private readonly LinkChoice _links = new(Orientation.Horizontal);
    private ObservableCollection<BatchRow> _shown = [];
    private ContentDialog _dialog = null!;
    private string _kind = "", _counts = "";
    private int _unsupported;
    private bool _updating, _filling;

    /// <summary>The open list, which takes in further pasted or dropped links.</summary>
    public static BatchView? Current { get; private set; }

    public BatchView()
    {
        InitializeComponent();
        _known = [.. Hub.Downloads.Items.Select(i => i.Url)];
        FolderBox.Text = Hub.Settings.Downloads.Folder;
        Sort.IsChecked = Hub.Settings.Downloads.SortIntoFolders;
        LinksHost.Content = _links.Panel;
        List.ItemsSource = _shown;
    }

    public static async Task RunAsync(XamlRoot root, FoundLinks found)
    {
        var view = new BatchView();
        var dialog = view._dialog = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = ((FrameworkElement)root.Content).ActualTheme, Title = "Add many links", Content = view, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            PrimaryButtonText = "Download", SecondaryButtonText = "Add paused", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 1000.0;
        dialog.Resources["ContentDialogMaxHeight"] = 1000.0;
        void Fit()
        {
            view.Width = Math.Clamp(root.Size.Width - 120, 560, 880);
            view.Height = Math.Clamp(root.Size.Height - 230, 300, 640);
        }
        void OnSize(XamlRoot r, XamlRootChangedEventArgs e) => Fit();
        Fit();
        root.Changed += OnSize;
        Current = view;
        try
        {
            view.Append(found);
            var answer = await dialog.ShowAsync();
            if (answer != ContentDialogResult.None) await view.AddAsync(answer == ContentDialogResult.Primary);
        }
        finally { Current = null; root.Changed -= OnSize; view._closed.Cancel(); }
    }

    public void Append(FoundLinks found)
    {
        var fresh = new List<BatchRow>();
        foreach (string url in found.Links)
        {
            if (_byUrl.ContainsKey(url) || _rows.Count >= LinkFinder.Most) continue;
            var row = _byUrl[url] = new BatchRow(url, _known.Contains(url));
            row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(BatchRow.Chosen)) Later(); };
            _rows.Add(row);
            fresh.Add(row);
        }
        _unsupported += found.Unsupported;
        Show();
        _ = LookAsync(fresh);
    }

    private async Task LookAsync(IReadOnlyList<BatchRow> rows)
    {
        try { await Task.WhenAll(rows.Select(LookAsync)); }
        catch (OperationCanceledException) { /* the menu was closed */ }
    }

    private async Task LookAsync(BatchRow row)
    {
        await _lookups.WaitAsync(_closed.Token);
        try
        {
            row.Start();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(20_000);
            try { row.Found(await Hub.Downloads.ProbeAsync(row.Url, null, limit.Token), FolderBox.Text, Sort.IsChecked == true); }
            catch (DownloadException e) { row.NotFound(e.Message); }
            catch (OperationCanceledException) when (!_closed.IsCancellationRequested) { row.NotFound("the server did not answer"); }
        }
        finally { _lookups.Release(); }
        Later();
    }

    /// <summary>Hundreds of rows can change in one go; the totals are worked out once.</summary>
    private void Later()
    {
        if (_updating) return;
        _updating = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { _updating = false; Update(); });
    }

    // ------------------------------------------------------------ what is shown

    private bool Matches(BatchRow r) => (_kind.Length == 0 || r.Kind == _kind) && Filter.Text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).All(w => r.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase) || r.Site.Contains(w, StringComparison.OrdinalIgnoreCase));

    private void Show()
    {
        var wanted = _rows.Where(Matches).ToList();
        if (!wanted.SequenceEqual(_shown)) List.ItemsSource = _shown = new(wanted);
        Update();
    }

    private void Update()
    {
        ShowKinds();
        // Rows can move to another type once they are looked up.
        if (_kind.Length > 0 && _rows.Count(Matches) != _shown.Count) { Show(); return; }

        var chosen = _rows.Where(r => r.Chosen).ToList();
        int waiting = _rows.Count(r => !r.Checked), failed = _rows.Count(r => r.Failed), unknown = chosen.Count(r => r.Probe?.Size is null), shownOn = _shown.Count(r => r.Chosen);
        long total = chosen.Sum(r => r.Probe?.Size ?? 0);
        All.IsChecked = shownOn == 0 ? false : shownOn == _shown.Count ? true : null;
        All.IsEnabled = _shown.Count > 0;
        Summary.Text = _rows.Count == 0 ? "" : $"{chosen.Count} of {_rows.Count} selected" + (total > 0 ? $" · {Format.Bytes(total)}" + (unknown > 0 ? " or more" : "") : "");

        var notes = new List<string>();
        if (waiting > 0) notes.Add($"Checking {waiting} more, you can start without waiting.");
        if (failed > 0) notes.Add($"{failed} did not work" + (_rows.Any(r => r.Failed && r.Chosen) ? "." : $" and {(failed == 1 ? "is" : "are")} not selected."));
        if (_unsupported > 0) notes.Add($"{_unsupported} magnet or FTP {(_unsupported == 1 ? "link was" : "links were")} left out.");
        if (_rows.Count >= LinkFinder.Most) notes.Add($"The list holds {LinkFinder.Most} links at most.");
        if (Free() is { } free && total > free) notes.Insert(0, $"Not enough space: {Format.Bytes(free)} free on this drive.");
        Note.Text = string.Join(" ", notes);
        Note.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        (Ring.IsActive, Ring.Visibility) = (waiting > 0, waiting > 0 ? Visibility.Visible : Visibility.Collapsed);
        Retry.Visibility = failed > 0 && waiting == 0 ? Visibility.Visible : Visibility.Collapsed;

        Empty.Visibility = _shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        (EmptyTitle.Text, EmptyText.Text) = _rows.Count > 0 ? ("Nothing matches the filter", "") : ("Paste or drop your links here", "Copy a list of links, a message, or part of a web page and press Ctrl+V. You can also drop text, links, or a text file. ZandFuse finds every link in it.");
        _dialog.Title = _rows.Count == 0 ? "Add many links" : _rows.Count == 1 ? "1 link found" : $"{_rows.Count} links found";
        _dialog.PrimaryButtonText = chosen.Count == 0 ? "Download" : $"Download {chosen.Count}";
        _dialog.IsPrimaryButtonEnabled = _dialog.IsSecondaryButtonEnabled = chosen.Count > 0;
    }

    private void ShowKinds()
    {
        var kinds = _rows.GroupBy(r => r.Kind).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => (g.Key, Text: $"{g.Key} ({g.Count()})")).Prepend(("", Text: $"All types ({_rows.Count})")).ToList();
        string counts = string.Join('|', kinds.Select(k => k.Text));
        if (counts == _counts || Kinds.IsDropDownOpen) return;
        _counts = counts;
        _filling = true;
        Kinds.Items.Clear();
        if (kinds.All(k => k.Item1 != _kind)) _kind = "";
        foreach (var (key, text) in kinds)
        {
            var item = new ComboBoxItem { Content = text, Tag = key };
            Kinds.Items.Add(item);
            if (key == _kind) Kinds.SelectedItem = item;
        }
        _filling = false;
    }

    private long? Free()
    {
        try { return new DriveInfo(Path.GetPathRoot(FolderBox.Text)!).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; } // network folder
    }

    // ------------------------------------------------------------ what the person does

    private void OnAll(object sender, RoutedEventArgs e)
    {
        bool on = !_shown.All(r => r.Chosen);
        foreach (var r in _shown) r.Chosen = on;
        Update();
    }

    private void OnRow(object sender, ItemClickEventArgs e) { if (e.ClickedItem is BatchRow r) r.Chosen = !r.Chosen; }
    private void OnKind(object sender, SelectionChangedEventArgs e) { if (!_filling && (Kinds.SelectedItem as ComboBoxItem)?.Tag is string kind) { _kind = kind; Show(); } }
    private void OnFilter(object sender, TextChangedEventArgs e) => Show();
    private void OnRetry(object sender, RoutedEventArgs e) { var failed = _rows.Where(r => r.Failed).ToList(); foreach (var r in failed) r.Start(); Update(); _ = LookAsync(failed); }
    private async void OnPaste(object sender, RoutedEventArgs e) => Append(await Intake.ReadClipboardAsync());
    private async void OnPasteKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        if (ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), Filter)) return; // handled below
        e.Handled = true;
        Append(await Intake.ReadClipboardAsync());
    }

    /// <summary>Links pasted into the filter box are meant for the list.</summary>
    private async void OnFilterPaste(object sender, TextControlPasteEventArgs e)
    {
        e.Handled = true;
        var found = await Intake.ReadClipboardAsync();
        if (found.Links.Count > 0) { Append(found); return; }
        Filter.SelectedText = await AddDialog.ClipboardLineAsync();
        Filter.Select(Filter.SelectionStart + Filter.SelectionLength, 0);
    }
    private void OnDragOver(object sender, DragEventArgs e) { if (Intake.Accepts(e.DataView)) { e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy; e.DragUIOverride.Caption = "Add to this list"; e.Handled = true; } }
    private async void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var wait = e.GetDeferral();
        try { Append(await Intake.ReadAsync(e.DataView)); } finally { wait.Complete(); }
    }

    private async void OnBrowse(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.Window.Handle);
        if (await picker.PickSingleFolderAsync() is not { } folder) return;
        FolderBox.Text = folder.Path;
        Sort.IsChecked = false; // someone who picks a folder for this list wants the files in it
        Update();
    }

    private async Task AddAsync(bool start)
    {
        string folder = FolderBox.Text, batch = Guid.NewGuid().ToString("N");
        bool sort = Sort.IsChecked == true;
        var ids = _links.Ids;
        var requests = _rows.Where(r => r.Chosen).Select(r => new NewDownload { Url = r.Url, Probe = r.Probe, Folder = sort ? null : folder, SortBelow = sort ? folder : null, LinkIds = ids, StartNow = start, Batch = batch }).ToList();
        await Task.Run(() => Hub.Downloads.AddMany(requests));
        App.Window.Go("downloads");
    }
}

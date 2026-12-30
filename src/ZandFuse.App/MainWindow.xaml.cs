using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using ZandFuse.App.Pages;
using ZandFuse.Core.Downloads;
using ZandFuse.Core.Routing;

namespace ZandFuse.App;

public sealed partial class MainWindow : Window
{
    private readonly TrayIcon _tray;
    private bool _exiting, _toldAboutTray, _updateLater;
    private readonly DispatcherTimer _hideMessage = new() { Interval = TimeSpan.FromSeconds(6) };
    private string? _lastClip;

    public nint Handle { get; }

    public MainWindow()
    {
        InitializeComponent();
        Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(Bar);
        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "ZandFuse.ico");
        AppWindow.SetIcon(icon);
        double scale = GetDpiForWindow(Handle) / 96.0;
        // Windows picks the corner without looking at the size, so the lower buttons could end up behind the taskbar.
        var free = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        int width = Math.Min((int)(1120 * scale), free.Width), height = Math.Min((int)(800 * scale), free.Height);
        AppWindow.MoveAndResize(new(free.X + (free.Width - width) / 2, free.Y + (free.Height - height) / 2, width, height));
        if (AppWindow.Presenter is OverlappedPresenter p) { p.PreferredMinimumWidth = Math.Min((int)(860 * scale), free.Width); p.PreferredMinimumHeight = Math.Min((int)(560 * scale), free.Height); }
        ApplyTheme();
        Nav.SelectedItem = Nav.MenuItems[0];

        _tray = new TrayIcon(Handle, icon, ShowWindow, () =>
        [
            ("Open ZandFuse", ShowWindow),
            (Combining ? "Stop combining connections" : "Combine all connections", () => { bool on = Combining; Hub.Route(c => c with { Default = on ? RouteTarget.Windows : RouteTarget.Combined }); }),
            ("Pause all downloads", Hub.Downloads.PauseAll),
            ("Resume all downloads", Hub.Downloads.ResumeAll),
            ("-", () => { }),
            ("Exit", () => _ = ExitAsync()),
        ]);
        AppWindow.Closing += OnClosing;
        Hub.Beat += OnBeat;
        Hub.Downloads.Completed += i => DispatcherQueue.TryEnqueue(() => Announce(i));
        Hub.Downloads.Failed += i => DispatcherQueue.TryEnqueue(() => Announce(i));
        Updater.Changed += ShowUpdate;
        Updater.Discovered += v =>
        {
            _updateLater = false;
            ShowUpdate();
            if (!AppWindow.IsVisible) _tray.Notify($"Version {v.Version} is available", "Click to see what is new and to update.", () => { ShowWindow(); _ = Updater.OfferAsync(Root.XamlRoot); });
        };
        _hideMessage.Tick += (_, _) => { _hideMessage.Stop(); Message.IsOpen = false; };
        Activated += (_, e) => { if (e.WindowActivationState != WindowActivationState.Deactivated) _ = CheckClipboardAsync(); };
        _ = SingleInstance.ListenAsync(m => DispatcherQueue.TryEnqueue(() => Receive(m)));
        if (Program.FromCommandLine() is { } request) Root.Loaded += (_, _) => Receive(request);
        else Root.Loaded += (_, _) => _ = CheckClipboardAsync(); // the first activation comes before there is anything to show a dialog in
    }

    private static bool Combining => Hub.Settings.Routing.Default.Kind == TargetKind.Combined;

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    public void ApplyTheme() => (Root.RequestedTheme, AppWindow.TitleBar.PreferredTheme) = Hub.Settings.Theme switch
    {
        "Light" => (ElementTheme.Light, TitleBarTheme.Light), "Dark" => (ElementTheme.Dark, TitleBarTheme.Dark), _ => (ElementTheme.Default, TitleBarTheme.UseDefaultAppMode),
    };

    public void ShowWindow()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        TrayIcon.SetForegroundWindow(Handle);
    }

    public void Go(string page) => Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string)i.Tag == page) ?? Nav.SettingsItem;

    private void OnNavigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var page = args.IsSettingsSelected ? typeof(SettingsPage) : (args.SelectedItem as NavigationViewItem)?.Tag switch { "apps" => typeof(AppsPage), "downloads" => typeof(DownloadsPage), _ => typeof(OverviewPage) };
        if (Host.CurrentSourcePageType != page) Host.Navigate(page, null, new EntranceNavigationTransitionInfo());
    }

    private async void Receive(Handover m)
    {
        if (_exiting) return;
        if (m.Exit) { await ExitAsync(); return; }
        ShowWindow();
        if (m.Url is null && m.Text is null) return;
        Go("downloads");
        for (int i = 0; i < 50 && Root.XamlRoot is null; i++) await Task.Delay(50);
        if (Root.XamlRoot is not { } root) return;
        if (m.Text is { } text) await Intake.OfferAsync(root, LinkFinder.Find(text)); else await Intake.ShowAsync(root, m);
    }

    /// <summary>One message per download, or one for a whole list that was added together.</summary>
    private void Announce(DownloadItem item)
    {
        void Tell(string title, string text) => _tray.Notify(title, text, () => { ShowWindow(); Go("downloads"); });
        var batch = item.Batch is null ? [] : Hub.Downloads.Items.Where(i => i.Batch == item.Batch).ToList();
        if (batch.Count < 2)
        {
            if (item.State == DownloadState.Completed) Tell("Download finished", item.FileName);
            else if (item.State == DownloadState.Failed) Tell("Download failed", $"{item.FileName}: {item.Error}");
            return;
        }
        if (batch.Any(i => i.IsActive || i.State == DownloadState.Queued)) return;
        int done = batch.Count(i => i.State == DownloadState.Completed), failed = batch.Count(i => i.State == DownloadState.Failed);
        Tell(failed == 0 ? "Your list is finished" : "Your list is through", failed == 0 ? $"{done} files downloaded" : $"{done} files downloaded, {failed} failed");
    }

    /// <summary>A short message at the bottom of the window that goes away by itself.</summary>
    public void Say(string title, string text)
    {
        (Message.Title, Message.Message, Message.IsOpen) = (title, text, true);
        _hideMessage.Stop();
        _hideMessage.Start();
    }

    // ------------------------------------------------------------ updates

    private void ShowUpdate()
    {
        var (state, v) = (Updater.State, Updater.Found);
        bool loading = state == UpdateState.Downloading;
        UpdateProgress.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgress.Value = Updater.Progress;
        if (v is null || state is not (UpdateState.Available or UpdateState.Downloading or UpdateState.Starting)) { UpdateBar.IsOpen = false; return; }
        UpdateBar.Severity = Updater.Problem is null ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        UpdateBar.IsClosable = state == UpdateState.Available;
        UpdateButton.Visibility = state == UpdateState.Starting ? Visibility.Collapsed : Visibility.Visible;
        UpdateButton.Content = loading ? "Cancel" : Updater.Problem is null ? "See what is new" : "Try again";
        (UpdateBar.Title, UpdateBar.Message) = state switch
        {
            UpdateState.Downloading => ($"Downloading version {v.Version}", $"{Updater.Progress:P0} of {Format.Bytes(v.Size)}"),
            UpdateState.Starting => ($"Starting the update to {v.Version}", "Approve the Windows prompt. The app opens again by itself."),
            _ => Updater.Problem is { } p ? ("The update did not work", p) : ($"Version {v.Version} is available", ""),
        };
        UpdateBar.IsOpen = state != UpdateState.Available || Updater.Problem is not null || !_updateLater;
    }

    private void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (Updater.State == UpdateState.Downloading) Updater.Cancel(); else _ = Updater.OfferAsync(Root.XamlRoot);
    }

    private void OnUpdateBarClosed(InfoBar sender, InfoBarClosedEventArgs args) { if (args.Reason == InfoBarCloseReason.CloseButton) _updateLater = true; }

    // ------------------------------------------------------------ links from anywhere

    private async void OnPaste(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        // In a text field Ctrl+V keeps its usual meaning.
        if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox or RichEditBox or PasswordBox) return;
        e.Handled = true;
        if (OtherDialogOpen()) return;
        var found = await Intake.ReadClipboardAsync();
        _lastClip = string.Join('\n', found.Links);
        await Intake.OfferAsync(Root.XamlRoot, found);
    }

    /// <summary>A question such as "Delete this file?" is up. Links must wait until it is answered.</summary>
    private bool OtherDialogOpen() => !Intake.IsOpen && Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot).Any(p => p.Child is ContentDialog);

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!Intake.Accepts(e.DataView)) return;
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Download";
        DropHint.Visibility = Visibility.Visible;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    private async void OnDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (OtherDialogOpen()) return;
        FoundLinks found;
        var wait = e.GetDeferral();
        try { found = await Intake.ReadAsync(e.DataView); } finally { wait.Complete(); } // the source program waits for this
        await Intake.OfferAsync(Root.XamlRoot, found);
    }

    /// <summary>Opt-in: offer a freshly copied file link when the window opens or comes to the front.</summary>
    private async Task CheckClipboardAsync()
    {
        if (!Hub.Settings.WatchClipboard || !AppWindow.IsVisible || Root.XamlRoot is null || Intake.IsOpen || OtherDialogOpen()) return;
        var found = await Intake.ReadClipboardAsync();
        string all = string.Join('\n', found.Links);
        if (all.Length == 0 || all == _lastClip) return;
        _lastClip = all;
        var known = Hub.Downloads.Items.Select(i => i.Url).ToHashSet();
        var files = found.Links.Where(l => FileNames.Category(new Uri(l).AbsolutePath) != "Other" && !known.Contains(l)).ToList();
        if (files.Count == 0) return;
        Go("downloads");
        await Intake.OfferAsync(Root.XamlRoot, new FoundLinks(files, 0));
    }

    private void OnBeat()
    {
        int active = Hub.Downloads.Items.Count(i => i.IsActive);
        Badge.Value = active;
        Badge.Visibility = active > 0 ? Visibility.Visible : Visibility.Collapsed;
        // A VPN's traffic also travels over a real connection.
        var real = Hub.Links.States.Where(s => s.Link.Kind != ZandFuse.Core.Links.LinkKind.Vpn).ToList();
        double down = real.Sum(s => s.DownBytesPerSecond), up = real.Sum(s => s.UpBytesPerSecond);
        _tray.SetTip($"ZandFuse\nDown {Format.Bits(down)}  Up {Format.Bits(up)}" + (active > 0 ? $"\n{active} downloading" : ""));
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exiting) return;
        args.Cancel = true;
        if (!Hub.Settings.KeepRunning) { _ = ExitAsync(); return; }
        AppWindow.Hide();
        if (!_toldAboutTray) { _toldAboutTray = true; _tray.Notify("ZandFuse keeps running", "Downloads continue. Use this icon to open it again or to exit."); }
    }

    private async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        SingleInstance.StopListening();
        AppWindow.Hide();
        _tray.Dispose();
        await Hub.StopAsync();
        Application.Current.Exit();
    }
}

using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using ZandFuse.Core.Downloads;

namespace ZandFuse.App.Pages;

public sealed partial class SettingsPage : Page
{
    private readonly TextBlock _service = new(), _folder = new();
    private readonly Button _serviceButton = new(), _updateButton = new();
    private readonly TextBlock _update = new();

    public SettingsPage()
    {
        InitializeComponent();
        var s = Hub.Settings;

        Section("Connections");
        _serviceButton.Click += async (_, _) => { _serviceButton.IsEnabled = false; await Hub.RunServiceToolAsync(Hub.Service == ServiceState.Running ? "--uninstall" : "--install"); _serviceButton.IsEnabled = true; };
        Item("Background service", _service, _serviceButton);
        Item("Keep Wi-Fi on while a cable is plugged in", "Windows normally drops Wi-Fi when Ethernet is connected. Needs the background service. Takes effect after the next restart.", Toggle(s.Routing.KeepWifiWithCable, v => Hub.Route(c => c with { KeepWifiWithCable = v })));

        Section("Downloads");
        var change = new Button { Content = "Change" };
        change.Click += async (_, _) =>
        {
            var picker = new Windows.Storage.Pickers.FolderPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.Window.Handle);
            if (await picker.PickSingleFolderAsync() is { } f) { Set(d => d with { Folder = f.Path }); _folder.Text = f.Path; }
        };
        _folder.Text = s.Downloads.Folder;
        Item("Save files in", _folder, change);
        Item("Sort into folders by type", "Video, Music, Documents, Programs and so on", Toggle(s.Downloads.SortIntoFolders, v => Set(d => d with { SortIntoFolders = v })));
        Item("Downloads at the same time", "The rest wait in line", Number(s.Downloads.MaxActive, 1, 20, v => Set(d => d with { MaxActive = (int)v })));
        Item("Parallel parts per connection", "More can be faster with slow servers; some servers refuse too many", Number(s.Downloads.ConnectionsPerLink, 1, 32, v => Set(d => d with { ConnectionsPerLink = (int)v })));
        Item("Speed limit in MB/s", "For all downloads together. 0 means no limit.", Number(s.Downloads.SpeedLimit / 1e6, 0, 10_000, v => Set(d => d with { SpeedLimit = (long)(v * 1e6) })));

        var from = new TimePicker { Time = s.Downloads.ScheduleFrom, ClockIdentifier = "24HourClock", MinWidth = 0, Width = 170 };
        var to = new TimePicker { Time = s.Downloads.ScheduleTo, ClockIdentifier = "24HourClock", MinWidth = 0, Width = 170 };
        AutomationProperties.SetName(from, "Start time");
        AutomationProperties.SetName(to, "End time");
        from.TimeChanged += (_, e) => Set(d => d with { ScheduleFrom = e.NewTime });
        to.TimeChanged += (_, e) => Set(d => d with { ScheduleTo = e.NewTime });
        var times = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { from, new TextBlock { Text = "to", VerticalAlignment = VerticalAlignment.Center }, to }, Visibility = s.Downloads.UseSchedule ? Visibility.Visible : Visibility.Collapsed };
        var hours = Toggle(s.Downloads.UseSchedule, v => { times.Visibility = v ? Visibility.Visible : Visibility.Collapsed; Set(d => d with { UseSchedule = v }); });
        AutomationProperties.SetName(hours, "Only download at set hours");
        Item("Only download at set hours", "Useful when your plan is free at night", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { times, hours } });
        Item("Offer copied links", "When you open or return to ZandFuse with file links on the clipboard, offer to download them", Toggle(s.WatchClipboard, v => Hub.Change(x => x with { WatchClipboard = v })));

        Section("Browser");
        var extension = new Button { Content = "Set up" };
        extension.Click += async (_, _) => await SetUpBrowserAsync();
        Item("Catch downloads from Chrome, Edge or Brave", "A small extension hands downloads over to ZandFuse", extension);

        Section("App");
        Item("Start with Windows", "Starts quietly in the notification area", Toggle(Hub.StartsWithWindows, v => Hub.StartsWithWindows = v));
        Item("Keep running when the window is closed", "Downloads continue in the background", Toggle(s.KeepRunning, v => Hub.Change(x => x with { KeepRunning = v })));
        var theme = new ComboBox { MinWidth = 150, ItemsSource = new[] { "System", "Light", "Dark" }, SelectedItem = s.Theme };
        AutomationProperties.SetName(theme, "Appearance");
        theme.SelectionChanged += (_, _) => { Hub.Change(x => x with { Theme = (string)theme.SelectedItem }); App.Window.ApplyTheme(); };
        Item("Appearance", "", theme);
        Item("Hide network names", "For screenshots: your Wi-Fi name and addresses are not shown", Toggle(s.HideNames, Hub.HideNames));
        _updateButton.Click += async (_, _) => { if (Updater.State == UpdateState.Available) await Updater.OfferAsync(XamlRoot); else if (Updater.State == UpdateState.Downloading) Updater.Cancel(); else await Updater.CheckAsync(true); };
        Item("Version " + Updates.Current, _update, _updateButton);
        Item("Look for updates by itself", "Asks GitHub for the newest version, at the start and twice a day. Nothing is installed without your click.", Toggle(s.CheckForUpdates, v => Hub.Change(x => x with { CheckForUpdates = v })));
        Item("Private by design", "No account, no ads, no tracking. The app only contacts the servers you download from, the speed test server you choose, GitHub for updates, and a small connection check.", new Grid());

        Loaded += (_, _) => { Hub.Changed += ShowService; Updater.Changed += ShowUpdate; ShowService(); ShowUpdate(); };
        Unloaded += (_, _) => { Hub.Changed -= ShowService; Updater.Changed -= ShowUpdate; };
    }

    private void ShowService()
    {
        (_service.Text, _serviceButton.Content) = Hub.Service switch
        {
            ServiceState.Running => ("Running. Combines connections and applies your choices per app.", "Remove"),
            ServiceState.Stopped => ("Installed but stopped.", "Start"),
            ServiceState.NoAccess => ("Belongs to another Windows account.", "Set up again"),
            _ => ("Not set up. Needed for combining connections and choosing one per app.", "Set up"),
        };
    }

    private void ShowUpdate()
    {
        _update.Visibility = Visibility.Visible;
        _updateButton.IsEnabled = Updater.State is not (UpdateState.Checking or UpdateState.Starting);
        (_update.Text, _updateButton.Content) = Updater.State switch
        {
            UpdateState.Checking => ("Looking for a new version...", "Check now"),
            UpdateState.UpToDate => ("This is the newest version.", "Check again"),
            UpdateState.Available => (Updater.Problem ?? $"Version {Updater.Found?.Version} is available.", "Update"),
            UpdateState.Downloading => ($"Downloading version {Updater.Found?.Version}, {Updater.Progress:P0}", "Cancel"),
            UpdateState.Starting => ("Starting the update...", "Update"),
            _ => (Updater.Problem ?? "Free and open source, by Zand.", "Check for updates"),
        };
    }

    private static void Set(Func<DownloadSettings, DownloadSettings> change) => Hub.Change(s => s with { Downloads = change(s.Downloads) });

    private void Section(string title) => Body.Children.Add(new TextBlock { Text = title, Style = (Style)Resources["Section"] });

    private void Item(string title, string text, FrameworkElement control) => Item(title, new TextBlock { Text = text }, control);

    private void Item(string title, TextBlock text, FrameworkElement control)
    {
        text.Style = (Style)Application.Current.Resources["Quiet"];
        text.TextWrapping = TextWrapping.Wrap;
        if (text.Text.Length == 0 && text != _service && text != _update) text.Visibility = Visibility.Collapsed;
        if (control is ToggleSwitch or NumberBox) AutomationProperties.SetName(control, title);
        control.VerticalAlignment = VerticalAlignment.Center;
        var grid = new Grid { ColumnSpacing = 24 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = title }, text } });
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        Body.Children.Add(new Border { Style = (Style)Resources["Item"], Child = grid });
    }

    private static ToggleSwitch Toggle(bool value, Action<bool> set)
    {
        var t = new ToggleSwitch { IsOn = value, OnContent = "On", OffContent = "Off", MinWidth = 0 };
        t.Toggled += (_, _) => set(t.IsOn);
        return t;
    }

    private static NumberBox Number(double value, double min, double max, Action<double> set)
    {
        var n = new NumberBox { Value = value, Minimum = min, Maximum = max, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 150 };
        n.ValueChanged += (_, e) => { if (double.IsNaN(e.NewValue)) n.Value = e.OldValue; else set(e.NewValue); };
        return n;
    }

    // ------------------------------------------------------------ browser extension

    /// <summary>Fixed by the public key in the extension's manifest, so the browser only lets our extension talk to us.</summary>
    private static string ExtensionId => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "extension", "id.txt")).Trim();

    private async Task SetUpBrowserAsync()
    {
        string source = Path.Combine(AppContext.BaseDirectory, "extension");
        string manifest = Path.Combine(Hub.Folder, "browser-host.json");
        Directory.CreateDirectory(Hub.Folder);
        File.WriteAllText(manifest, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["name"] = "com.zandfuse.host", ["description"] = "ZandFuse", ["path"] = Environment.ProcessPath!, ["type"] = "stdio", ["allowed_origins"] = new[] { $"chrome-extension://{ExtensionId}/" },
        }));
        foreach (string browser in new[] { @"Google\Chrome", @"Microsoft\Edge", @"BraveSoftware\Brave-Browser", "Chromium" })
        {
            using var key = Registry.CurrentUser.CreateSubKey($@"Software\{browser}\NativeMessagingHosts\com.zandfuse.host");
            key.SetValue(null, manifest);
        }
        var steps = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            Text = "ZandFuse is ready for your browser. Add the extension once:\n\n1. Open chrome://extensions (or edge://extensions).\n2. Turn on Developer mode.\n3. Choose \"Load unpacked\" and pick the folder below.\n\nAfter that, downloads open in ZandFuse. Click the extension's icon to switch it off and on.\n\n" + source,
        };
        var dialog = new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = "Add the browser extension", Content = steps, PrimaryButtonText = "Open the folder", CloseButtonText = "Done", DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{source}\"");
    }
}

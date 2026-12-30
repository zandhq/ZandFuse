using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ZandFuse.Core.Downloads;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;

namespace ZandFuse.App.Pages;

public sealed partial class OverviewPage : Page
{
    private sealed class LinkCard
    {
        public required Border Root;
        public required TextBlock Title, Detail, Down, Up, Usage;
        public required Rectangle Key;
        public required FontIcon Icon;
        public required ComboBox Role;
    }

    private readonly Dictionary<string, LinkCard> _cards = [];
    private IReadOnlyList<IReadOnlyList<Link>> _shared = [];
    private CancellationTokenSource? _test;
    private Func<Task>? _share;
    /// <summary>The program the notice offers to reconnect, and those the person does not want to hear about.</summary>
    private string? _stuck;
    private readonly HashSet<(string path, RouteTarget choice)> _notNow = [];
    private static RouteTarget ChoiceFor(string path) => Hub.RuleFor(path) ?? Hub.Settings.Routing.Default;
    private bool _syncing;
    private readonly ServerPicker _servers;

    public OverviewPage()
    {
        InitializeComponent();
        _servers = new ServerPicker(ServerButton, ShowServer);
        ShowServer();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        Loaded += (_, _) => { Hub.Beat += OnBeat; Hub.Changed += OnChanged; OnChanged(); OnBeat(); };
        Unloaded += (_, _) => { Hub.Beat -= OnBeat; Hub.Changed -= OnChanged; };
        ActualThemeChanged += (_, _) => OnChanged();
    }

    private static Style Named(string key) => (Style)Application.Current.Resources[key];

    private void OnBeat()
    {
        // A VPN's traffic also travels over a real connection; counting both would show it twice.
        var states = Hub.Links.States;
        var real = states.Where(s => s.Link.Kind != LinkKind.Vpn).ToList();
        Total.Text = Format.Bits(real.Sum(s => s.DownBytesPerSecond));
        Upload.Text = "Upload " + Format.Bits(real.Sum(s => s.UpBytesPerSecond));
        Chart.Push([.. real.Select(s => (s.Link.Id, s.DownBytesPerSecond))]);
        foreach (var s in states) if (_cards.TryGetValue(s.Link.Id, out var card)) Fill(card, s);
    }

    private async void OnChanged()
    {
        ShowState();
        ShowCards();
        foreach (var row in TestRows.Children.OfType<Grid>()) if (row.Tag is string id) ((TextBlock)row.Children[0]).Text = Hub.LinkName(id);
        var links = Hub.Links.States.Select(s => s.Link).ToList();
        _shared = await Task.Run(() => LinkDiscovery.SharedRouters(links));
        ShowNotice();
    }

    private void ShowState()
    {
        var routing = Hub.Settings.Routing;
        var usable = Hub.Usable;
        bool ready = Hub.Service == ServiceState.Running, on = routing.Default.Kind == TargetKind.Combined;
        _syncing = true;
        Combine.IsOn = on && ready;
        Combine.IsEnabled = ready;
        _syncing = false;

        ServiceBar.IsOpen = Hub.Service is ServiceState.Missing or ServiceState.Stopped or ServiceState.NoAccess;
        (ServiceBar.Title, ServiceBar.Message, ServiceButton.Content) = Hub.Service switch
        {
            ServiceState.Stopped => ("Routing is stopped", "Start the background service to combine connections and choose one per app. Downloads work without it.", "Start"),
            ServiceState.NoAccess => ("Routing belongs to another account", "Set it up again to control it from this Windows account.", "Set up again"),
            _ => ("One step left", "Combining connections and choosing one per app needs a small background service. Windows asks for permission once. Downloads already use every connection.", "Set up"),
        };

        string names = string.Join(usable.Count == 2 ? " and " : ", ", usable.Select(u => u.Link.Title));
        (CombineTitle.Text, CombineText.Text) = (ready && on, usable.Count) switch
        {
            (_, 0) => LinkPool.WhyNone(Hub.Links.States, routing, Hub.Used) switch
            {
                NoLine.SwitchedOff => ("No connection is in use", "Every connection below is set to \"Don't use\". Allow at least one for combining and downloads."),
                NoLine.LimitReached => ("Monthly data limit reached", "Every connection that is online has used up its limit. Raise a limit below or connect another one."),
                _ => ("No internet right now", "Connect a cable, a Wi-Fi network or a phone."),
            },
            (_, 1) when Resting() is { } rest => (ready && on ? "MultiNet has only one connection to use" : "Combine all connections with MultiNet", $"Only {names} takes part. {rest}"),
            (true, 1) => ("MultiNet is waiting for a second connection", $"Everything uses {names} for now. Another one joins as soon as you connect it."),
            (true, _) => ("MultiNet is on: your connections share the work", $"New connections of every app are shared between {names}. What was already open stays where it is."),
            (false, 1) => ("Combine all connections with MultiNet", "Connect a second one (Wi-Fi, cable or a phone with USB tethering) to go faster."),
            _ => ("Combine all connections with MultiNet", $"Share the traffic of every app between {names}. A single big file gets the full combined speed in Downloads."),
        };

        // Another connection is there, but a choice below keeps it out.
        string? Resting()
        {
            var other = Hub.Links.States.FirstOrDefault(s => s.Health == LinkHealth.Online && s.Link.Kind != LinkKind.Vpn && usable.All(u => u.Link.Id != s.Link.Id));
            if (other is null) return null;
            return other.Link.Title + routing.Preference(other.Link.Id).Role switch
            {
                LinkRole.Backup => " only steps in when the others fail, because it is set to \"Backup only\" below.",
                LinkRole.Off => " is set to \"Don't use\" below.",
                _ => " has reached its monthly data limit.",
            };
        }
    }

    private void ShowNotice()
    {
        var pool = Hub.Usable.Select(s => s.Link.Id).ToHashSet();
        _stuck = Hub.Status?.Stuck.FirstOrDefault(p => !_notNow.Contains((p, ChoiceFor(p))));
        var shared = _shared.FirstOrDefault(g => g.Count(l => pool.Contains(l.Id)) > 1);
        if (Hub.Status?.Error is { } error) Set("Routing has a problem", error, InfoBarSeverity.Error);
        else if (Hub.Status?.PausedForVpn == true) Set("Paused for your VPN", "A VPN carries your traffic, so ZandFuse leaves other apps alone to keep it private. Rules for single apps still work.", InfoBarSeverity.Warning);
        else if (_stuck is not null) SetStuck(_stuck);
        else if (shared is not null) Set("Same router, same internet line", $"{string.Join(" and ", shared.Select(l => l.Title))} go through one router, so together they cannot be faster than that line. Add a phone or another network for real extra speed.", InfoBarSeverity.Informational);
        else Notice.IsOpen = false;

        void Set(string title, string message, InfoBarSeverity severity, bool reconnect = false)
        {
            (Notice.Title, Notice.Message, Notice.Severity, Notice.IsClosable) = (title, message, severity, reconnect);
            NoticeButton.Visibility = reconnect ? Visibility.Visible : Visibility.Collapsed;
            Notice.IsOpen = true;
        }

        void SetStuck(string path)
        {
            string name = AppInfo.Name(path), on = string.Join(" and ", (Hub.Status!.Apps.FirstOrDefault(a => a.Path == path)?.Open ?? []).Where(o => o.Value > 0).Select(o => Hub.LinkName(o.Key)));
            var target = ChoiceFor(path);
            string to = target.Kind == TargetKind.Link ? Hub.LinkName(target.LinkId!) : "all connections";
            Set($"{name} still uses {(target.Kind == TargetKind.Link ? "" : "only ")}{(on.Length > 0 ? on : "one connection")}", $"Connections that are already open cannot move. After reconnecting, {name} uses {to}.", InfoBarSeverity.Informational, true);
        }
    }

    private async void OnReconnect(object sender, RoutedEventArgs e) { if (_stuck is { } path) await Reconnect.AskAsync(this, path); }
    private void OnNoticeClosed(InfoBar sender, object args) { if (_stuck is { } path) _notNow.Add((path, ChoiceFor(path))); }

    private void ShowCards()
    {
        var states = Hub.Links.States;
        if (Cards.Children.Count == 0 || !states.Select(s => s.Link.Id).SequenceEqual(_cards.Keys))
        {
            Cards.Children.Clear();
            _cards.Clear();
            foreach (var s in states) { var c = Create(s); _cards[s.Link.Id] = c; Cards.Children.Add(c.Root); }
            if (states.Count == 0) Cards.Children.Add(new TextBlock { Text = "Nothing connected yet.", Style = Named("Quiet") });
        }
        foreach (var s in states) Fill(_cards[s.Link.Id], s);
    }

    private LinkCard Create(LinkState s)
    {
        string id = s.Link.Id;
        var card = new LinkCard
        {
            Root = new Border { Style = Named("Card"), Padding = new Thickness(16, 12, 16, 12) },
            Title = new TextBlock { Style = Named("BodyStrongTextBlockStyle"), TextTrimming = TextTrimming.CharacterEllipsis },
            Detail = new TextBlock { Style = Named("Quiet") }, Usage = new TextBlock { Style = Named("Quiet") },
            Down = new TextBlock { FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right },
            Up = new TextBlock { Style = Named("Quiet"), HorizontalAlignment = HorizontalAlignment.Right },
            Key = new Rectangle { Width = 4, RadiusX = 2, RadiusY = 2 },
            Icon = new FontIcon { FontSize = 20 },
            Role = new ComboBox { MinWidth = 150, VerticalAlignment = VerticalAlignment.Center },
        };
        foreach (string choice in new[] { "Use", "Backup only", "Don't use" }) card.Role.Items.Add(choice);
        AutomationProperties.SetName(card.Role, "How to use " + s.Link.Title);
        card.Role.SelectionChanged += (_, _) =>
        {
            if (_syncing || card.Role.SelectedIndex < 0) return;
            var role = (LinkRole)card.Role.SelectedIndex;
            if (Hub.Settings.Routing.Preference(id).Role != role) Hub.SetPreference(id, p => p with { Role = role });
        };
        var limit = new Button { Style = Named("IconButton"), Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(limit, "Data limit for " + s.Link.Title);
        ToolTipService.SetToolTip(limit, "Monthly data limit");
        limit.Click += async (_, _) => await AskLimitAsync(id);

        var grid = new Grid { ColumnSpacing = 14 };
        foreach (var w in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { card.Title, card.Detail, card.Usage } };
        var speed = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinWidth = 120, Children = { card.Down, card.Up } };
        FrameworkElement[] parts = [card.Key, card.Icon, text, speed, card.Role, limit];
        for (int i = 0; i < parts.Length; i++) { Grid.SetColumn(parts[i], i); grid.Children.Add(parts[i]); }
        card.Root.Child = grid;
        return card;
    }

    private void Fill(LinkCard c, LinkState s)
    {
        c.Key.Fill = Hub.BrushOf(s.Link.Id, ActualTheme);
        c.Icon.Glyph = Hub.Glyph(s.Link.Kind);
        c.Title.Text = s.Link.Title;
        string health = s.Health switch
        {
            LinkHealth.Online => s.LatencyMs is { } ms ? $"Online, {ms:0} ms" : "Online",
            LinkHealth.Offline => "Connected, but no internet",
            LinkHealth.SignInNeeded => "Needs sign-in: open a browser",
            _ => "Checking...",
        };
        c.Detail.Text = health + (Hub.Links.IsPrimary(s.Link) ? " · Windows' main connection" : "") + (s.Link.Metered ? " · metered" : "") + (Hub.Settings.HideNames ? "" : $" · {s.Link.IPv4}");
        c.Down.Text = Format.Bits(s.DownBytesPerSecond);
        c.Up.Text = "Up " + Format.Bits(s.UpBytesPerSecond);
        var p = Hub.Settings.Routing.Preference(s.Link.Id);
        long used = Hub.Used(s.Link.Id);
        c.Usage.Text = p.MonthlyLimit > 0 ? $"{Format.Bytes(used)} of {Format.Bytes(p.MonthlyLimit)} used this month" + (used >= p.MonthlyLimit ? ". Limit reached: MultiNet and downloads no longer use it" : "") : used > 0 ? $"{Format.Bytes(used)} this month" : "";
        c.Usage.Visibility = c.Usage.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        c.Role.Visibility = s.Link.Kind == LinkKind.Vpn ? Visibility.Collapsed : Visibility.Visible;
        if (c.Role.SelectedIndex != (int)p.Role && !c.Role.IsDropDownOpen) { _syncing = true; c.Role.SelectedIndex = (int)p.Role; _syncing = false; }
    }

    private async Task AskLimitAsync(string id)
    {
        var p = Hub.Settings.Routing.Preference(id);
        var box = new NumberBox { Header = "Gigabytes per month (0 = no limit)", Value = p.MonthlyLimit / 1e9, Minimum = 0, Maximum = 100_000, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, SmallChange = 1 };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = "Data limit for " + Hub.LinkName(id), PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 12, Children = { box, new TextBlock { Text = "When it is reached, MultiNet and downloads stop using this connection until next month. Only what you tie to it yourself goes on. Useful for phones." + (Hub.Service == ServiceState.Running ? "" : "\n\nThe background service does the counting, and it is not running."), TextWrapping = TextWrapping.Wrap } } },
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !double.IsNaN(box.Value)) Hub.SetPreference(id, x => x with { MonthlyLimit = (long)(box.Value * 1e9) });
    }

    private void OnCombine(object sender, RoutedEventArgs e)
    {
        if (!_syncing) Hub.Route(c => c with { Default = Combine.IsOn ? RouteTarget.Combined : RouteTarget.Windows });
    }

    private async void OnSetUpService(object sender, RoutedEventArgs e)
    {
        ServiceButton.IsEnabled = false;
        bool ok = await Hub.RunServiceToolAsync("--install");
        ServiceButton.IsEnabled = true;
        if (!ok) (ServiceBar.Severity, ServiceBar.Message) = (InfoBarSeverity.Warning, "The service could not be set up. Run the ZandFuse installer again and approve the Windows prompt.");
    }

    private void ShowServer() => ServerLabel.Text = "Server: " + ServerPicker.Chosen.Name;

    private async void OnSpeedTest(object sender, RoutedEventArgs e)
    {
        if (_test is not null) { _test.Cancel(); return; }
        var links = Hub.Usable.Select(s => s.Link).ToList();
        if (links.Count == 0) { App.Window.Say("Nothing to test", LinkPool.Explain(LinkPool.WhyNone(Hub.Links.States, Hub.Settings.Routing, Hub.Used))); return; }
        _test = new CancellationTokenSource();
        var server = ServerPicker.Chosen;
        ServerButton.IsEnabled = false;
        TestLabel.Text = "Stop";
        TestCard.Visibility = Visibility.Visible;
        TestRows.Children.Clear();
        ShareButton.Visibility = Visibility.Collapsed;
        TestNote.Text = $"Downloads test data from {server.Hosts}. A fast line can use several hundred megabytes.";
        try
        {
            bool finished = false;
            var progress = new Progress<(string stage, double speed)>(p => { if (!finished) TestTitle.Text = $"{p.stage}: {Format.Bits(p.speed)}"; });
            TestTitle.Text = "Testing...";
            var (each, combined) = await SpeedTest.RunAsync(links, server, progress, _test.Token);
            finished = true;
            double best = each.Max(r => r.BytesPerSecond), top = Math.Max(best, combined);
            foreach (var r in each) TestRows.Children.Add(Row(r.Title, r.BytesPerSecond, top, Hub.BrushOf(r.LinkId, ActualTheme), r.LinkId));
            if (each.Count > 1) TestRows.Children.Add(Row("All together", combined, top, null));
            double gain = best > 0 ? combined / best - 1 : 0;
            // With only one line delivering, a higher combined number is just that line varying.
            bool one = each.Count(r => r.BytesPerSecond > best * 0.03) < 2;
            TestTitle.Text = best == 0 ? $"{server.Name} did not answer" : each.Count < 2 ? $"Speed to {server.Name}" : one ? "Only one connection delivered data" : gain > 0.1 ? $"Together {gain:P0} faster than the best one alone" : "Combining adds no speed here";
            TestNote.Text = best == 0 ? "Choose another server and test again." : each.Count < 2 ? "Connect a second one to see the combined speed." : (one ? "The others may be blocked or slowed on the way to the test servers. Try again later." : gain > 0.1 ? "ZandFuse now shares new connections in line with these speeds."
                : _shared.Count > 0 ? "These connections share one router and one internet line. Use a phone or a second line for a real gain." : "The connections may share a bottleneck, or the test server was the limit. Another server can tell.") + $" Measured with {server.Name}.";
            if (!one && gain > 0.1)
            {
                var shown = each.Select(r => (links.First(l => l.Id == r.LinkId).Kind, Hub.ColorOf(r.LinkId, ElementTheme.Dark), r.BytesPerSecond)).ToList();
                _share = () => ShareCard.ShowAsync(this, shown, combined, server.Id == "auto" ? "several servers" : server.Name);
                ShareButton.Visibility = Visibility.Visible;
            }
            Hub.Route(c => c with { Links = [.. c.Links.Where(l => each.All(r => r.LinkId != l.Id)), .. each.Select(r => c.Preference(r.LinkId) with { MeasuredDown = r.BytesPerSecond > 0 ? r.BytesPerSecond : c.Preference(r.LinkId).MeasuredDown })] });
        }
        catch (OperationCanceledException) { TestCard.Visibility = Visibility.Collapsed; }
        finally { _test.Dispose(); _test = null; TestLabel.Text = "Test speed"; ServerButton.IsEnabled = true; }
    }

    private async void OnShare(object sender, RoutedEventArgs e) { if (_share is not null) await _share(); }

    private static Grid Row(string name, double value, double top, Brush? fill, string? id = null)
    {
        var grid = new Grid { ColumnSpacing = 12, Tag = id };
        foreach (var w in new[] { new GridLength(200), new GridLength(1, GridUnitType.Star), new GridLength(100) }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        var label = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis };
        var bar = new ProgressBar { Maximum = Math.Max(1, top), Value = value, Style = Named(fill is null ? "TogetherBar" : "DefaultProgressBarStyle"), MinHeight = 8, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
        if (fill is not null) bar.Foreground = fill;
        AutomationProperties.SetName(bar, $"{name}: {Format.Bits(value)}");
        var number = new TextBlock { Text = Format.Bits(value), HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(bar, 1);
        Grid.SetColumn(number, 2);
        grid.Children.Add(label);
        grid.Children.Add(bar);
        grid.Children.Add(number);
        return grid;
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using ZandFuse.Core.Downloads;
using ZandFuse.Core.Routing;

namespace ZandFuse.App.Pages;

/// <summary>The list behind the "Server" button: where the speed test measures, and how quickly each place answers.</summary>
internal sealed class ServerPicker
{
    private readonly DropDownButton _button;
    private readonly Action _changed;
    private readonly Flyout _flyout;
    private readonly ListView _list = new() { SelectionMode = ListViewSelectionMode.Single, SingleSelectionFollowsFocus = false, Width = 400, MaxHeight = 420 };
    private readonly Dictionary<string, double?> _pings = [];
    private CancellationTokenSource? _asking;
    private bool _filling;

    public static SpeedServer Chosen => SpeedServers.Find(Hub.Settings.SpeedServer, Hub.Settings.OwnServers);

    public ServerPicker(DropDownButton button, Action changed)
    {
        (_button, _changed) = (button, changed);
        AutomationProperties.SetName(_list, "Speed test servers");
        _list.Resources["ListViewItemDisabledThemeOpacity"] = 1.0; // group titles are not choices, but should stay readable
        var add = new Button { Content = "Add your own server...", HorizontalAlignment = HorizontalAlignment.Stretch };
        add.Click += async (_, _) => { _flyout!.Hide(); await AddAsync(); };
        _flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight, Content = new StackPanel { Spacing = 12, Children = { _list, add } } };
        _flyout.Opening += (_, _) => { Fill(); _ = AskAllAsync(); };
        _flyout.Closed += (_, _) => _asking?.Cancel();
        _list.SelectionChanged += (_, _) =>
        {
            if (_filling || (_list.SelectedItem as ListViewItem)?.Tag is not SpeedServer server) return;
            Choose(server.Id);
            _flyout.Hide();
        };
        _button.Flyout = _flyout;
    }

    private void Choose(string id) { Hub.Change(s => s with { SpeedServer = id }); _changed(); }

    private static Style Named(string key) => (Style)Application.Current.Resources[key];

    private void Fill()
    {
        _filling = true;
        _list.Items.Clear();
        string group = "", chosen = Chosen.Id;
        foreach (var server in SpeedServers.All(Hub.Settings.OwnServers))
        {
            if (server.Group != group)
            {
                group = server.Group;
                _list.Items.Add(new ListViewItem { Content = new TextBlock { Text = group, Style = Named("BodyStrongTextBlockStyle") }, IsEnabled = false, MinHeight = 36, Padding = new Thickness(12, 8, 12, 0) });
            }
            var item = new ListViewItem { Tag = server, Content = Line(server), HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 6, 8, 6) };
            AutomationProperties.SetName(item, server.Name);
            _list.Items.Add(item);
            if (server.Id == chosen) _list.SelectedItem = item;
        }
        _filling = false;
        if (_list.SelectedItem is { } now) _list.ScrollIntoView(now);
    }

    private Grid Line(SpeedServer server)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        foreach (var w in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, new GridLength(Hub.Settings.OwnServers.Count > 0 ? 36 : 0) }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        var ping = new TextBlock { Style = Named("Quiet"), VerticalAlignment = VerticalAlignment.Center, Tag = server.Id, Text = PingText(server.Id) };
        Grid.SetColumn(ping, 1);
        grid.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = server.Name, TextTrimming = TextTrimming.CharacterEllipsis }, new TextBlock { Text = server.Hosts, Style = Named("Quiet"), TextWrapping = TextWrapping.NoWrap } } });
        grid.Children.Add(ping);
        if (server.Group == SpeedServers.Own)
        {
            var remove = new Button { Style = Named("IconButton"), Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 } };
            AutomationProperties.SetName(remove, "Remove " + server.Name);
            ToolTipService.SetToolTip(remove, "Remove this server");
            remove.Click += (_, _) => { Hub.Change(s => s with { OwnServers = [.. s.OwnServers.Where(o => o.Id != server.Id)] }); Fill(); _changed(); };
            Grid.SetColumn(remove, 2);
            grid.Children.Add(remove);
        }
        return grid;
    }

    private string PingText(string id) => _pings.TryGetValue(id, out var ms) ? ms is { } t ? $"{Math.Max(1, t):0} ms" : "No answer" : "";

    private async Task AskAllAsync()
    {
        _asking?.Cancel();
        var mine = _asking = new CancellationTokenSource();
        var links = LinkPool.Usable(Hub.Links.States, Hub.Settings.Routing).Select(s => s.Link).ToList();
        if (links.Count == 0) return;
        await Task.WhenAll(SpeedServers.All(Hub.Settings.OwnServers).ToList().Select(async server =>
        {
            double? ms = await Task.Run(() => SpeedTest.PingAsync(links, server, mine.Token));
            if (mine.IsCancellationRequested) return;
            _pings[server.Id] = ms;
            foreach (var item in _list.Items.OfType<ListViewItem>())
                if ((item.Content as Grid)?.Children.OfType<TextBlock>().FirstOrDefault(t => (string?)t.Tag == server.Id) is { } text) text.Text = PingText(server.Id);
        }));
    }

    /// <summary>Any large file on the web can serve as a test server. It is checked before it is added.</summary>
    private async Task AddAsync()
    {
        var link = new TextBox { Header = "Link to a large file", PlaceholderText = "https://" };
        var name = new TextBox { Header = "Name (optional)", PlaceholderText = "My provider" };
        var note = new TextBlock { Style = Named("Quiet"), TextWrapping = TextWrapping.Wrap, Text = "Many providers and hosting companies offer a test file. It needs at least 5 MB; 100 MB or more is better for fast lines." };
        var dialog = new ContentDialog
        {
            XamlRoot = _button.XamlRoot, RequestedTheme = _button.ActualTheme, Title = "Add a speed test server", Content = new StackPanel { Spacing = 12, Width = 420, Children = { link, name, note } },
            PrimaryButtonText = "Add", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += async (_, e) =>
        {
            var wait = e.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            note.Text = "Checking the server...";
            try
            {
                if (await CheckAsync(link.Text, name.Text) is { } problem) { note.Text = problem; e.Cancel = true; }
            }
            finally { dialog.IsPrimaryButtonEnabled = true; wait.Complete(); }
        };
        try { await dialog.ShowAsync(); } catch (System.Runtime.InteropServices.COMException) { /* another dialog is up */ }
    }

    private async Task<string?> CheckAsync(string text, string name)
    {
        if (LinkFinder.Find(text).Links.FirstOrDefault() is not { } url) return "Enter a full link that starts with http:// or https://";
        if (SpeedServers.All(Hub.Settings.OwnServers).FirstOrDefault(s => s.Files.Length == 1 && s.Files[0] == new Uri(url)) is { } known) { Choose(known.Id); return null; }
        try
        {
            using var limit = new CancellationTokenSource(20_000);
            var file = await Hub.Downloads.ProbeAsync(url, null, limit.Token);
            if (file.ContentType == "text/html") return "This link opens a web page. Use the link of a file, such as 100MB.bin.";
            if (file.Size < SpeedServers.SmallestFile) return $"This file is only {Format.Bytes(file.Size.Value)}. The test would end before your line reaches full speed. Use one with at least 5 MB.";
        }
        catch (DownloadException e) { return e.Message; }
        catch (OperationCanceledException) { return "The server did not answer in time."; }
        string id = "own-" + Guid.NewGuid().ToString("N")[..8], title = name.Trim();
        Hub.Change(s => s with { OwnServers = [.. s.OwnServers, new CustomServer { Id = id, Name = title.Length > 0 ? title : new Uri(url).Host, Url = url }] });
        Choose(id);
        return null;
    }
}

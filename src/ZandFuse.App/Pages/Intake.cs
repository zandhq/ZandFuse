using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ZandFuse.Core.Downloads;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace ZandFuse.App.Pages;

/// <summary>Where links come in: Ctrl+V, drag and drop, the browser, copied links. One link opens the small dialog, several open the list.</summary>
internal static class Intake
{
    private static readonly HashSet<string> Readable = new(StringComparer.OrdinalIgnoreCase) { ".txt", ".url", ".website", ".html", ".htm", ".csv", ".md", ".log", ".m3u", ".ef2" };
    private static readonly Queue<Handover> Waiting = new();
    private static readonly FoundLinks Nothing = new([], 0);
    private static bool _open;

    /// <summary>Shows the right dialog. Only one can be up, so the browser's requests wait in line and more links join the open list.</summary>
    public static async Task ShowAsync(XamlRoot root, Handover? one = null, FoundLinks? many = null)
    {
        if (_open)
        {
            if (many is not null) { if (BatchView.Current is { } list) list.Append(many); else if (many.Links.Count > 1) AddDialog.SwitchToList?.Invoke(many); }
            else if (one?.Url is not null) Waiting.Enqueue(one);
            return;
        }
        _open = true;
        try
        {
            many ??= await AddDialog.RunAsync(root, one);
            if (many is not null) await BatchView.RunAsync(root, many);
        }
        catch (COMException) { /* some other dialog is up */ }
        finally { _open = false; }
        if (Waiting.TryDequeue(out var next)) await ShowAsync(root, next);
    }

    public static bool IsOpen => _open;

    /// <summary>For pasted and dropped content.</summary>
    public static Task OfferAsync(XamlRoot root, FoundLinks found)
    {
        if (found.Links.Count == 0 && BatchView.Current is null)
        {
            App.Window.Say(found.Unsupported > 0 ? "Magnet and FTP links are not supported" : "No links found", found.Unsupported > 0 ? "ZandFuse downloads links that start with http:// or https://" : "Copy one or more links, or text that contains them.");
            return Task.CompletedTask;
        }
        return found.Links.Count == 1 && BatchView.Current is null ? ShowAsync(root, new Handover { Url = found.Links[0] }) : ShowAsync(root, many: found);
    }

    public static bool Accepts(DataPackageView data) => data.Contains(StandardDataFormats.WebLink) || data.Contains(StandardDataFormats.Text) || data.Contains(StandardDataFormats.Html) || data.Contains(StandardDataFormats.StorageItems);

    public static async Task<FoundLinks> ReadClipboardAsync()
    {
        try { return await ReadAsync(Clipboard.GetContent()); }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException) { return Nothing; } // another program is using it
    }

    public static async Task<FoundLinks> ReadAsync(DataPackageView data)
    {
        var text = new StringBuilder();
        string? html = null;
        try
        {
            if (data.Contains(StandardDataFormats.StorageItems))
            {
                foreach (var file in (await data.GetStorageItemsAsync()).OfType<StorageFile>().Where(f => Readable.Contains(f.FileType) && f.Path.Length > 0))
                {
                    if (new FileInfo(file.Path).Length > 8 << 20) continue;
                    string content = await File.ReadAllTextAsync(file.Path);
                    // A shortcut also names its icon, which is not what the person dropped.
                    if (file.FileType.ToLowerInvariant() is ".url" or ".website") content = string.Join('\n', content.Split('\n').Where(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)));
                    else if (file.FileType.ToLowerInvariant() is ".html" or ".htm") content = string.Join('\n', LinkFinder.Find(null, content).Links.Select(l => new Uri(l).AbsoluteUri));
                    text.AppendLine(content);
                }
            }
            if (data.Contains(StandardDataFormats.Html)) html = await data.GetHtmlFormatAsync();
            if (data.Contains(StandardDataFormats.Text)) text.AppendLine(await data.GetTextAsync());
            if (text.Length == 0 && data.Contains(StandardDataFormats.WebLink)) text.AppendLine((await data.GetWebLinkAsync())?.AbsoluteUri);
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException) { /* use what could be read */ }
        string all = text.ToString();
        return await Task.Run(() => LinkFinder.Find(all, html));
    }
}

/// <summary>"Download through": one check box per connection. Follows connections that come and go while it is on screen.</summary>
internal sealed class LinkChoice
{
    private readonly Dictionary<string, CheckBox> _boxes = [];
    private readonly HashSet<string> _touched = [];
    private HashSet<string> _usable = [];

    public StackPanel Panel { get; }

    public LinkChoice(Orientation orientation)
    {
        bool row = orientation == Orientation.Horizontal;
        Panel = new StackPanel { Orientation = orientation, Spacing = row ? 16 : 0 };
        Panel.Children.Add(new TextBlock { Text = "Download through", Margin = new Thickness(0, 0, 0, row ? 0 : 4), VerticalAlignment = VerticalAlignment.Center });
        Panel.Loaded += (_, _) => { Hub.Changed += Fill; Fill(); };
        Panel.Unloaded += (_, _) => Hub.Changed -= Fill;
        Fill();
    }

    private void Fill()
    {
        _usable = Hub.Usable.Select(s => s.Link.Id).ToHashSet();
        var states = Hub.Links.States.Where(s => s.Link.Kind != LinkKind.Vpn || s.Health == LinkHealth.Online).ToDictionary(s => s.Link.Id);
        foreach (string gone in _boxes.Keys.Where(id => !states.ContainsKey(id)).ToList()) { Panel.Children.Remove(_boxes[gone]); _boxes.Remove(gone); }
        foreach (var (id, s) in states)
        {
            if (!_boxes.TryGetValue(id, out var box))
            {
                _boxes[id] = box = new CheckBox { MinWidth = 0 };
                box.Click += (_, _) =>
                {
                    _touched.Add(id);
                    if (!_boxes.Values.Any(b => b.IsEnabled && b.IsChecked == true)) box.IsChecked = true; // a download needs at least one
                };
                Panel.Children.Add(box);
            }
            box.Content = s.Link.Title;
            box.IsEnabled = s.Health == LinkHealth.Online;
            if (!_touched.Contains(id)) box.IsChecked = _usable.Contains(id);
        }
    }

    /// <summary>Everything ticked means "all connections" (null), including ones that join later.</summary>
    public List<string>? Ids
    {
        get
        {
            var ids = _boxes.Where(b => b.Value.IsChecked == true).Select(b => b.Key).ToList();
            return ids.Count == 0 || _usable.SetEquals(ids) ? null : ids;
        }
    }
}

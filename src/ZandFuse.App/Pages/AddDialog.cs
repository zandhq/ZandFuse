using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using ZandFuse.Core.Downloads;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;
using Windows.ApplicationModel.DataTransfer;

namespace ZandFuse.App.Pages;

/// <summary>"Add download": looks the link up while the person is still reading, so name and size are filled in.</summary>
internal static class AddDialog
{
    /// <summary>While the dialog is up: closes it and opens the list instead.</summary>
    public static Action<FoundLinks>? SwitchToList { get; private set; }

    /// <summary>Returns several links when the person pasted a list into it, otherwise null.</summary>
    public static async Task<FoundLinks?> RunAsync(XamlRoot root, Handover? from)
    {
        FoundLinks? list = null;
        var quiet = (Style)Application.Current.Resources["Quiet"];
        var url = new TextBox { Header = "Link", PlaceholderText = "https://", Text = from?.Url ?? await ClipboardLinkAsync() ?? "", TextWrapping = TextWrapping.NoWrap };
        var info = new TextBlock { Style = quiet, TextWrapping = TextWrapping.Wrap };
        var ring = new ProgressRing { Width = 16, Height = 16, IsActive = false, Visibility = Visibility.Collapsed };
        void Busy(bool on) => (ring.IsActive, ring.Visibility) = (on, on ? Visibility.Visible : Visibility.Collapsed);
        var name = new TextBox { Header = "Save as" };
        var folder = new TextBox { Header = "Folder", IsReadOnly = true, Text = Hub.Settings.Downloads.Folder, HorizontalAlignment = HorizontalAlignment.Stretch };
        var browse = new Button { Content = "Change", VerticalAlignment = VerticalAlignment.Bottom };
        var sum = new TextBox { Header = "SHA-256 checksum (optional)", PlaceholderText = "Checked when the download is finished" };
        var per = new NumberBox { Header = "Parallel parts per connection", Value = Hub.Settings.Downloads.ConnectionsPerLink, Minimum = 1, Maximum = 32, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        bool ownFolder = false, ownName = from?.FileName is not null;
        if (from?.FileName is { } given) { name.Text = FileNames.Clean(given); folder.Text = Hub.Downloads.FolderFor(name.Text); }

        var links = new LinkChoice(Orientation.Vertical);
        var several = new HyperlinkButton { Padding = new Thickness(0), Visibility = Visibility.Collapsed };

        var folderRow = new Grid { ColumnSpacing = 8 };
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(browse, 1);
        folderRow.Children.Add(folder);
        folderRow.Children.Add(browse);
        var more = new Expander { Header = "More options", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = new StackPanel { Spacing = 12, Children = { per, sum } } };
        var body = new StackPanel { Spacing = 12, Width = 460, Children = { url, several, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { ring, info } }, name, folderRow, links.Panel, more } };
        var dialog = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = ((FrameworkElement)root.Content).ActualTheme, Title = "Add download", Content = new ScrollViewer { Content = body, Padding = new Thickness(0, 0, 16, 0) },
            PrimaryButtonText = "Download", SecondaryButtonText = "Add paused", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
        };

        ProbeResult? probe = null;
        string probed = "";
        bool validLink = false;
        void Allow()
        {
            bool sumOk = string.IsNullOrWhiteSpace(sum.Text) || DownloadManager.FindSha256(sum.Text) is not null;
            sum.Description = sumOk ? null : DownloadManager.BadSha256;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = validLink && sumOk;
        }
        sum.TextChanged += (_, _) => Allow();
        CancellationTokenSource? looking = null;
        async void Look()
        {
            looking?.Cancel();
            var mine = looking = new CancellationTokenSource();
            string text = url.Text.Trim();
            (probe, probed) = (null, text);
            bool valid = Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";
            validLink = valid;
            Allow();
            Busy(false);
            info.Text = text.Length == 0 || valid ? "" : "Links start with http:// or https://";
            if (!valid) return;
            try
            {
                await Task.Delay(350, mine.Token);
                Busy(true);
                info.Text = "Looking up the file...";
                var found = await Hub.Downloads.ProbeAsync(text, from?.Url == text ? from.Headers : null, mine.Token);
                if (mine.IsCancellationRequested) return;
                probe = found;
                if (!ownName) name.Text = found.FileName;
                if (!ownFolder) folder.Text = Hub.Downloads.FolderFor(name.Text);
                info.Text = (found.Size is { } s ? Format.Bytes(s) : "Size unknown") + (found.Resumable ? " · uses all chosen connections, can be paused" : " · this server allows only one connection and no resume");
                if (found.ContentType == "text/html" && !text.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) info.Text += "\nThis is a web page, not a file. Copy the download button's link instead.";
            }
            catch (OperationCanceledException) { return; }
            catch (DownloadException e) { info.Text = e.Message; }
            Busy(false);
        }
        void Switch(FoundLinks found) { list = found; dialog.Hide(); }
        async Task OfferCopiedAsync()
        {
            if (from is not null || await Intake.ReadClipboardAsync() is not { Links.Count: > 1 } copied) return;
            several.Content = $"Add the {copied.Links.Count} links you copied";
            several.Visibility = Visibility.Visible;
            several.Click += (_, _) => Switch(copied);
        }
        url.Paste += async (_, e) =>
        {
            e.Handled = true; // the box holds one line, so a pasted list would lose everything after the first link
            var found = await Intake.ReadClipboardAsync();
            if (found.Links.Count > 1) { Switch(found); return; }
            url.SelectedText = await ClipboardLinkAsync() ?? found.Links.FirstOrDefault() ?? await ClipboardLineAsync();
            url.Select(url.SelectionStart + url.SelectionLength, 0);
        };
        url.TextChanged += (_, _) => { if (url.Text.Trim() != probed) Look(); };
        name.BeforeTextChanging += (_, _) => { if (name.FocusState != FocusState.Unfocused) ownName = true; };
        browse.Click += async (_, _) =>
        {
            var picker = new Windows.Storage.Pickers.FolderPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.Window.Handle);
            if (await picker.PickSingleFolderAsync() is { } chosen) { folder.Text = chosen.Path; ownFolder = true; }
        };
        Look();
        _ = OfferCopiedAsync();
        SwitchToList = Switch;
        ContentDialogResult answer;
        try { answer = await dialog.ShowAsync(); }
        finally { SwitchToList = null; looking?.Cancel(); }
        if (answer == ContentDialogResult.None) return list;

        try
        {
            Hub.Downloads.Add(new NewDownload
            {
                Url = url.Text, FileName = string.IsNullOrWhiteSpace(name.Text) ? null : name.Text, Folder = ownFolder ? folder.Text : null, Headers = from?.Url == url.Text.Trim() ? from.Headers ?? [] : [],
                LinkIds = links.Ids,
                ConnectionsPerLink = double.IsNaN(per.Value) || (int)per.Value == Hub.Settings.Downloads.ConnectionsPerLink ? null : (int)per.Value,
                Sha256 = sum.Text, Probe = probe, StartNow = answer == ContentDialogResult.Primary,
            });
        }
        catch (DownloadException e) { await new ContentDialog { XamlRoot = root, Title = "Cannot add this", Content = e.Message, CloseButtonText = "OK" }.ShowAsync(); }
        return null;
    }

    public static async Task<string> ClipboardLineAsync()
    {
        try { var view = Clipboard.GetContent(); return view.Contains(StandardDataFormats.Text) ? (await view.GetTextAsync()).Trim().Split('\r', '\n')[0] : ""; }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { return ""; }
    }

    public static async Task<string?> ClipboardLinkAsync()
    {
        try
        {
            var view = Clipboard.GetContent();
            if (!view.Contains(StandardDataFormats.Text)) return null;
            string text = (await view.GetTextAsync()).Trim();
            return text.Length < 4000 && !text.Contains('\n') && Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? text : null;
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { return null; }
    }
}
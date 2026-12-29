using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using ZandFuse.Core.Downloads;
using ZandFuse.Core.Links;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace ZandFuse.App;

/// <summary>
/// Turns a speed test into a picture to post. It names connections by kind only: the name of
/// somebody's Wi-Fi or their addresses never end up in it.
/// </summary>
internal static class ShareCard
{
    // Laid out at the size of the picture, so text stays sharp; the dialog shows it smaller.
    private const double CardWidth = 1200, CardHeight = 630, Shown = 480;

    private static SolidColorBrush Ink(byte r, byte g, byte b) => new(Color.FromArgb(255, r, g, b));

    public static string KindName(LinkKind kind) => kind switch { LinkKind.Ethernet => "Cable", LinkKind.WiFi => "Wi-Fi", LinkKind.Phone => "Phone", LinkKind.Cellular => "Mobile data", _ => "Connection" };

    /// <summary>Numbers a kind that occurs more than once: "Phone 1", "Phone 2".</summary>
    private static List<string> NamesOf(IReadOnlyList<LinkKind> kinds) =>
        [.. kinds.Select((k, i) => kinds.Count(x => x == k) == 1 ? KindName(k) : $"{KindName(k)} {kinds.Take(i + 1).Count(x => x == k)}")];

    public static async Task ShowAsync(FrameworkElement from, IReadOnlyList<(LinkKind Kind, Color Color, double Speed)> each, double combined, string server)
    {
        var card = Build(each, combined, server);
        var note = new TextBlock { Text = "Copied. Paste it with Ctrl+V.", Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetLiveSetting(note, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var dialog = new ContentDialog
        {
            XamlRoot = from.XamlRoot, RequestedTheme = from.ActualTheme, Title = "Share your result", Content = new StackPanel { Children = { new Viewbox { Child = card, Width = Shown, HorizontalAlignment = HorizontalAlignment.Left }, note } },
            PrimaryButtonText = "Copy picture", SecondaryButtonText = "Save picture", CloseButtonText = "Close", DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += (_, e) => Run(e, async () =>
        {
            var data = new DataPackage();
            data.SetBitmap(RandomAccessStreamReference.CreateFromStream(await PictureAsync(card)));
            Clipboard.SetContent(data);
            Clipboard.Flush(); // stays there after the app closes
            return "Copied. Paste it with Ctrl+V.";
        });
        dialog.SecondaryButtonClick += (_, e) => Run(e, async () =>
        {
            string folder = Hub.Settings.Downloads.Folder;
            Directory.CreateDirectory(folder);
            string path = Enumerable.Range(1, 1000).Select(i => System.IO.Path.Combine(folder, i == 1 ? "ZandFuse speed.png" : $"ZandFuse speed {i}.png")).First(p => !File.Exists(p));
            using var picture = await PictureAsync(card);
            using (var file = File.Create(path)) await picture.AsStreamForRead().CopyToAsync(file);
            return "Saved: " + path;
        });
        await dialog.ShowAsync();

        async void Run(ContentDialogButtonClickEventArgs e, Func<Task<string>> work)
        {
            e.Cancel = true; // the dialog stays open and says how it went
            try { note.Text = await work(); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { note.Text = "That did not work: " + x.Message; }
            note.Visibility = Visibility.Visible;
        }
    }

    private static Border Build(IReadOnlyList<(LinkKind Kind, Color Color, double Speed)> each, double combined, string server)
    {
        var names = NamesOf([.. each.Select(l => l.Kind)]);
        double best = each.Max(l => l.Speed);
        var white = Ink(255, 255, 255);
        var quiet = Ink(178, 186, 198);

        bool many = each.Count > 2;
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20, Children =
        {
            new Image { Source = new BitmapImage(new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Logo.png"))), Width = 56, Height = 56 },
            new TextBlock { Text = "ZandFuse", FontSize = 38, FontWeight = FontWeights.SemiBold, Foreground = white, VerticalAlignment = VerticalAlignment.Center },
        } };
        var head = new StackPanel { Margin = new Thickness(0, many ? 14 : 24, 0, many ? 18 : 30), Children =
        {
            new TextBlock { Text = Format.Bits(combined), FontSize = many ? 88 : 112, LineHeight = many ? 100 : 128, FontWeight = FontWeights.Bold, Foreground = white },
            new TextBlock { Text = $"{each.Count} connections at once, {combined / best - 1:P0} faster than my best one", FontSize = 32, Foreground = quiet, TextTrimming = TextTrimming.CharacterEllipsis },
        } };
        var bars = new StackPanel { Spacing = many ? 6 : 18 };
        for (int i = 0; i < Math.Min(each.Count, 4); i++) bars.Children.Add(Bar(names[i], each[i].Speed, new SolidColorBrush(each[i].Color)));
        bars.Children.Add(Bar("Together", combined, white));

        var foot = new Grid { Children =
        {
            new TextBlock { Text = $"Measured with {server}", FontSize = 26, Foreground = quiet, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left },
            new TextBlock { Text = "github.com/zandhq/ZandFuse", FontSize = 26, Foreground = quiet, HorizontalAlignment = HorizontalAlignment.Right },
        } };

        var layout = new Grid { Padding = new Thickness(60, 44, 60, 38) };
        foreach (var h in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) layout.RowDefinitions.Add(new RowDefinition { Height = h });
        FrameworkElement[] parts = [brand, head, bars, foot];
        for (int i = 0; i < parts.Length; i++) { Grid.SetRow(parts[i], i == 3 ? 4 : i); layout.Children.Add(parts[i]); }

        var card = new Border { Width = CardWidth, Height = CardHeight, Background = Ink(24, 27, 33), Child = layout };
        AutomationProperties.SetName(card, $"Picture: {Format.Bits(combined)} with {string.Join(" and ", names)} together");
        return card;

        Grid Bar(string name, double value, Brush fill)
        {
            var row = new Grid { ColumnSpacing = 24 };
            foreach (var w in new[] { new GridLength(210), new GridLength(1, GridUnitType.Star), new GridLength(190) }) row.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
            double part = Math.Clamp(value / Math.Max(combined, best), 0.01, 1);
            var track = new Grid { Height = 20, VerticalAlignment = VerticalAlignment.Center };
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(part, GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - part, GridUnitType.Star) });
            track.Children.Add(new Rectangle { Fill = fill, RadiusX = 10, RadiusY = 10 });
            var number = new TextBlock { Text = Format.Bits(value), FontSize = 32, Foreground = white, HorizontalAlignment = HorizontalAlignment.Right };
            row.Children.Add(new TextBlock { Text = name, FontSize = 32, Foreground = white });
            Grid.SetColumn(track, 1); row.Children.Add(track);
            Grid.SetColumn(number, 2); row.Children.Add(number);
            return row;
        }
    }
    private static async Task<InMemoryRandomAccessStream> PictureAsync(UIElement card)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(card);
        byte[] pixels = (await bitmap.GetPixelsAsync()).ToArray();
        var stream = new InMemoryRandomAccessStream();
        var png = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        png.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await png.FlushAsync();
        stream.Seek(0);
        return stream;
    }
}

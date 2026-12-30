using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ZandFuse.Core.Downloads;
using Windows.Foundation;

namespace ZandFuse.App;

/// <summary>The last minute of download speed, one stacked band per connection.</summary>
public sealed partial class SpeedChart : Grid
{
    private const int Points = 61;
    private const double Axis = 74, Bottom = 22;

    private readonly Canvas _plot = new();
    private readonly Canvas _hover = new() { IsHitTestVisible = false };
    private readonly List<(string id, double[] values)> _series = [];
    private double _hoverX = -1;

    public SpeedChart()
    {
        Background = new SolidColorBrush(Colors.Transparent);
        Children.Add(_plot);
        Children.Add(_hover);
        SizeChanged += (_, _) => Draw();
        ActualThemeChanged += (_, _) => Draw();
        PointerMoved += (_, e) => { _hoverX = e.GetCurrentPoint(this).Position.X; DrawHover(); };
        PointerExited += (_, _) => { _hoverX = -1; DrawHover(); };
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    public void Push(IReadOnlyList<(string id, double value)> now)
    {
        foreach (var (id, _) in now) if (_series.All(s => s.id != id)) _series.Add((id, new double[Points]));
        foreach (var (id, values) in _series)
        {
            Array.Copy(values, 1, values, 0, Points - 1);
            values[^1] = now.FirstOrDefault(n => n.id == id).value;
        }
        _series.RemoveAll(s => s.values.All(v => v == 0) && now.All(n => n.id != s.id));
        AutomationProperties.SetName(this, "Download speed over the last minute. Now " + string.Join(", ", now.Select(n => $"{Hub.LinkName(n.id)} {Format.Bits(n.value)}")));
        Draw();
    }

    private double Max
    {
        get
        {
            double top = 0;
            for (int i = 0; i < Points; i++) top = Math.Max(top, _series.Sum(s => s.values[i]));
            // Axis in clean megabit steps, never below 1 Mbps so idle noise stays flat.
            double mbps = Math.Max(1, top * 8 / 1e6), step = Math.Pow(10, Math.Floor(Math.Log10(mbps)));
            foreach (double m in new[] { 1.0, 2, 4, 5, 10 }) if (m * step >= mbps) return m * step * 1e6 / 8;
            return 10 * step * 1e6 / 8;
        }
    }

    private static Style Named(string key) => (Style)Application.Current.Resources[key];
    private double X(int i) => Axis + (ActualWidth - Axis - 6) * i / (Points - 1);
    private double Y(double v, double max) => 8 + (ActualHeight - Bottom - 8) * (1 - v / max);

    private void Draw()
    {
        _plot.Children.Clear();
        if (ActualWidth < 120 || ActualHeight < 60) return;
        double max = Max;
        foreach (double part in new[] { 0, 0.5, 1 })
        {
            double y = Y(max * part, max);
            _plot.Children.Add(new Line { X1 = Axis, X2 = ActualWidth - 6, Y1 = y, Y2 = y, Style = Named("ChartGrid") });
            var label = new TextBlock { Text = part == 0 ? "0" : Tick(max * part), Style = Named("ChartLabel"), Width = Axis - 10, TextAlignment = TextAlignment.Right };
            Canvas.SetTop(label, y - 8);
            _plot.Children.Add(label);
        }
        foreach (var (text, i, align) in new[] { ("1 min ago", 0, TextAlignment.Left), ("30 s", 30, TextAlignment.Center), ("now", 60, TextAlignment.Right) })
        {
            var label = new TextBlock { Text = text, Style = Named("ChartLabel"), Width = 80, TextAlignment = align };
            Canvas.SetLeft(label, X(i) - (align == TextAlignment.Left ? 0 : align == TextAlignment.Center ? 40 : 80));
            Canvas.SetTop(label, ActualHeight - Bottom + 5);
            _plot.Children.Add(label);
        }
        var floor = new double[Points];
        var lines = new List<Polyline>();
        foreach (var (id, values) in _series)
        {
            var color = Hub.ColorOf(id, ActualTheme);
            var area = new Polygon { Fill = new SolidColorBrush(color) { Opacity = 0.18 } };
            Polyline? line = null;
            for (int i = 0; i < Points; i++)
            {
                var p = new Point(X(i), Y(floor[i] + values[i], max));
                area.Points.Add(p);
                // An idle connection has no band, so its line must not cover the one below it.
                bool Busy(int at) => at >= 0 && at < Points && values[at] > max * 0.006;
                if (!Busy(i - 1) && !Busy(i) && !Busy(i + 1)) { line = null; continue; }
                if (line is null) lines.Add(line = new Polyline { Stroke = new SolidColorBrush(color), StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round });
                line.Points.Add(p);
            }
            for (int i = Points - 1; i >= 0; i--) area.Points.Add(new Point(X(i), Y(floor[i], max)));
            for (int i = 0; i < Points; i++) floor[i] += values[i];
            _plot.Children.Add(area);
        }
        foreach (var line in lines) _plot.Children.Add(line);
        DrawHover();
    }

    private static string Tick(double bytes) { double m = bytes * 8 / 1e6; return m >= 1000 ? $"{m / 1000:0.##} Gbps" : $"{m:0.##} Mbps"; }

    private void DrawHover()
    {
        _hover.Children.Clear();
        if (_hoverX < Axis || _series.Count == 0) return;
        int i = Math.Clamp((int)Math.Round((_hoverX - Axis) / (ActualWidth - Axis - 6) * (Points - 1)), 0, Points - 1);
        double x = X(i);
        _hover.Children.Add(new Line { X1 = x, X2 = x, Y1 = 8, Y2 = ActualHeight - Bottom, Style = Named("ChartCursor") });
        var rows = new StackPanel { Spacing = 2 };
        rows.Children.Add(new TextBlock { Text = i == Points - 1 ? "Now" : $"{Points - 1 - i} s ago", Style = Named("ChartLabel") });
        foreach (var (id, values) in Enumerable.Reverse(_series)) rows.Children.Add(Row(Hub.BrushOf(id, ActualTheme), Format.Bits(values[i]), Hub.LinkName(id)));
        if (_series.Count > 1) rows.Children.Add(Row(null, Format.Bits(_series.Sum(s => s.values[i])), "Together"));
        var box = new Border { Child = rows, Style = Named("ChartTip") };
        box.Measure(new Size(400, 400));
        Canvas.SetLeft(box, x + 12 + box.DesiredSize.Width > ActualWidth ? x - 12 - box.DesiredSize.Width : x + 12);
        Canvas.SetTop(box, 10);
        _hover.Children.Add(box);

        StackPanel Row(Brush? key, string value, string name)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new Rectangle { Width = 12, Height = 3, RadiusX = 1.5, RadiusY = 1.5, Fill = key ?? new SolidColorBrush(Colors.Transparent), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = value, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12 });
            row.Children.Add(new TextBlock { Text = name, Style = Named("Quiet") });
            return row;
        }
    }
}

/// <summary>Download progress drawn as the file itself: each finished part wears the color of the connection that brought it.</summary>
public sealed partial class SegmentBar : Canvas
{
    public SegmentBar()
    {
        Height = 8;
        SizeChanged += (_, _) => Draw();
        ActualThemeChanged += (_, _) => Draw();
    }

    private DownloadItem? _item;
    private int _tick;

    // The list reuses its row controls while scrolling, so both the item and the "something changed" counter are bound.
    /// <summary>A DownloadItem. Typed as object because the XAML compiler would otherwise try to create one itself.</summary>
    public object? Item { get => _item; set { _item = value as DownloadItem; Show(); } }
    public int Tick { get => _tick; set { _tick = value; Show(); } }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    private void Show() { if (_item is not null) AutomationProperties.SetName(this, $"{_item.Progress:P0} done"); Draw(); }

    private void Draw()
    {
        Children.Clear();
        double width = ActualWidth;
        if (width < 10 || _item is null) return;
        var track = new Rectangle { Width = width, Height = 8, RadiusX = 4, RadiusY = 4, Style = (Style)Application.Current.Resources["ProgressTrack"] };
        Children.Add(track);
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, 8) };
        if (_item.State == DownloadState.Completed)
        {
            // Finished: how much each connection contributed.
            double total = Math.Max(1, _item.LinkBytes.Values.Sum()), x = 0;
            foreach (var (id, bytes) in _item.LinkBytes.OrderByDescending(b => b.Value)) { double w = width * bytes / total; Add(x, w, id); x += w; }
            if (_item.LinkBytes.Count == 0) Add(0, width, null);
            return;
        }
        var map = _item.Map;
        for (int i = 0; i < map.Length;)
        {
            int j = i;
            while (j < map.Length && map[j] == map[i]) j++;
            if (map[i] != 0) Add(width * i / map.Length, width * (j - i) / map.Length, map[i] <= _item.LinkSlots.Count ? _item.LinkSlots[map[i] - 1] : null);
            i = j;
        }

        void Add(double x, double w, string? link)
        {
            if (w < 0.5) return;
            var r = new Rectangle { Width = Math.Max(1, w - (w > 6 ? 1.5 : 0)), Height = 8, RadiusX = w > 8 ? 3 : 0, RadiusY = w > 8 ? 3 : 0, Style = (Style)Application.Current.Resources["ProgressFill"] };
            if (link is not null) r.Fill = Hub.BrushOf(link, ActualTheme);
            SetLeft(r, x);
            Children.Add(r);
        }
    }
}

/// <summary>Under each download: what every connection is doing, or how much it brought.</summary>
public sealed partial class LinkLabels : StackPanel
{
    private DownloadItem? _item;
    private int _tick;

    public LinkLabels()
    {
        (Orientation, Spacing) = (Orientation.Horizontal, 16);
        ActualThemeChanged += (_, _) => Show();
    }

    /// <summary>A DownloadItem. Typed as object because the XAML compiler would otherwise try to create one itself.</summary>
    public object? Item { get => _item; set { _item = value as DownloadItem; Show(); } }
    public int Tick { get => _tick; set { _tick = value; Show(); } }

    private void Show()
    {
        Children.Clear();
        if (_item is { State: DownloadState.Completed } done)
        {
            double total = done.LinkBytes.Values.Sum();
            if (total > 0) foreach (var (id, bytes) in done.LinkBytes.OrderByDescending(b => b.Value)) Add(id, $"{NameOf(done, id)} {bytes / total:P0}");
        }
        else if (_item is { IsActive: true } now)
        {
            Dictionary<string, string> notes;
            lock (now.LinkNotes) notes = new(now.LinkNotes);
            foreach (var (id, speed) in now.LinkSpeeds)
                Add(id, notes.TryGetValue(id, out var note) ? $"{NameOf(now, id)}: {note}" : $"{NameOf(now, id)} {Format.Speed(speed)} · {now.LinkConnections.GetValueOrDefault(id)} connections");
        }
        Visibility = Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string NameOf(DownloadItem item, string id) => ZandFuse.Core.Links.Link.Shown(item.LinkNames.GetValueOrDefault(id, "?"));

    private void Add(string id, string text) => Children.Add(new StackPanel
    {
        Orientation = Orientation.Horizontal, Spacing = 6,
        Children = { new Ellipse { Width = 8, Height = 8, Fill = Hub.BrushOf(id, ActualTheme), VerticalAlignment = VerticalAlignment.Center }, new TextBlock { Text = text, Style = (Style)Application.Current.Resources["Quiet"] } },
    });
}

using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ZandFuse.Core.Downloads;

namespace ZandFuse.App;

public enum UpdateState { Unknown, Checking, UpToDate, Available, Downloading, Starting }

/// <summary>Looks for new versions, shows what is new and hands over to the installer. UI thread only.</summary>
public static partial class Updater
{
    private static readonly string Folder = Path.Combine(Hub.Folder, "updates");
    private static Updates? _source;
    private static CancellationTokenSource? _download;
    private static DispatcherQueueTimer? _timer;
    private static bool _asking;

    public static UpdateState State { get; private set; }
    public static NewVersion? Found { get; private set; }
    public static double Progress { get; private set; }
    /// <summary>Why the last attempt did not work, for the person.</summary>
    public static string? Problem { get; private set; }
    public static event Action? Changed;
    /// <summary>An automatic check found a version that was not known before.</summary>
    public static event Action<NewVersion>? Discovered;

    private static bool Installed => File.Exists(Path.Combine(AppContext.BaseDirectory, "Uninstall.exe"));

    public static void Start(DispatcherQueue ui)
    {
        if (Updates.DefaultFeed is not { } feed) return;
        _source = new Updates(Hub.Links, () => Hub.Settings.Routing, Folder, feed, Hub.Used);
        _ = Task.Run(_source.CleanUp);
        _timer = ui.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(10); // let the connections come up first
        _timer.Tick += async (t, _) => { t.Interval = TimeSpan.FromHours(12); if (Hub.Settings.CheckForUpdates) await CheckAsync(false); };
        _timer.Start();
    }

    private static void Set(UpdateState state, string? problem = null) { (State, Problem) = (state, problem); Changed?.Invoke(); }

    public static async Task CheckAsync(bool byHand)
    {
        if (_source is null || State is UpdateState.Checking or UpdateState.Downloading or UpdateState.Starting) return;
        var before = Found;
        Set(UpdateState.Checking);
        try
        {
            Found = await _source.CheckAsync(CancellationToken.None);
            Set(Found is null ? UpdateState.UpToDate : UpdateState.Available);
            if (!byHand && Found is { } f && f.Version != before?.Version) Discovered?.Invoke(f);
        }
        // An automatic check that fails stays quiet; the next one follows by itself.
        catch (DownloadException e) { Set(Found is null ? UpdateState.Unknown : UpdateState.Available, byHand ? e.Message : null); }
    }

    /// <summary>Shows what is new and updates when the person agrees.</summary>
    public static async Task OfferAsync(XamlRoot root)
    {
        if (Found is not { } v || State != UpdateState.Available || _asking) return;
        _asking = true;
        try
        {
            string notes = Plain(v.Notes);
            var text = new StackPanel { Spacing = 12, Children = { new TextBlock { Text = $"You have {Updates.Current}. The download is {Format.Bytes(v.Size)}.", Style = (Style)Application.Current.Resources["Quiet"] } } };
            if (notes.Length > 0) text.Children.Add(new TextBlock { Text = notes, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            text.Children.Add(new TextBlock { Text = "The app closes for a moment and opens again. Running downloads continue where they stopped. Windows asks for permission once.", Style = (Style)Application.Current.Resources["Quiet"], TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog
            {
                XamlRoot = root, RequestedTheme = ((FrameworkElement)root.Content).ActualTheme, Title = $"Version {v.Version} is available",
                Content = new ScrollViewer { Content = text, MaxHeight = 380, Padding = new Thickness(0, 0, 16, 0) },
                PrimaryButtonText = Installed ? "Update now" : "Open the download page", CloseButtonText = "Later", DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        catch (System.Runtime.InteropServices.COMException) { return; } // another question is open
        finally { _asking = false; }
        if (Installed) await InstallAsync(v);
        else Process.Start(new ProcessStartInfo(v.Page.AbsoluteUri) { UseShellExecute = true });
    }

    private static async Task InstallAsync(NewVersion v)
    {
        if (_source is null || State != UpdateState.Available) return;
        using var stop = _download = new CancellationTokenSource();
        Progress = 0;
        Set(UpdateState.Downloading);
        try
        {
            string file = await _source.FetchAsync(v, new Progress<double>(p => { if (State != UpdateState.Downloading) return; Progress = p; Changed?.Invoke(); }), stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            Set(UpdateState.Starting);
            // The installer closes this app itself, so running downloads are saved the usual way.
            await Updates.StartCheckedAsync(file, v.Sha256, () => Process.Start(new ProcessStartInfo(file, "/update") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(file) })?.Dispose());
            await Task.Delay(TimeSpan.FromSeconds(60)); // still here? then the update was given up
            Set(UpdateState.Available);
        }
        catch (OperationCanceledException) { Set(UpdateState.Available); }
        catch (Exception e) when (e is DownloadException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Set(UpdateState.Available, e.Message); }
        finally { _download = null; }
    }

    public static void Cancel() => _download?.Cancel();

    /// <summary>Release notes are written in Markdown; the few marks they use are turned into plain text.</summary>
    private static string Plain(string markdown)
    {
        string t = markdown.Replace("\r\n", "\n");
        t = Images().Replace(t, "");
        t = Links().Replace(t, "$1");
        t = Headings().Replace(t, "");
        t = Bullets().Replace(t, "\u2022 ");
        return t.Replace("**", "").Replace("`", "").Trim();
    }

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)|<[^>\n]+>")] private static partial Regex Images();
    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")] private static partial Regex Links();
    [GeneratedRegex(@"^#{1,6}\s*", RegexOptions.Multiline)] private static partial Regex Headings();
    [GeneratedRegex(@"^\s*[-*]\s+", RegexOptions.Multiline)] private static partial Regex Bullets();
}

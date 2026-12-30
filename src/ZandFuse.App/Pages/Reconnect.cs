using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ZandFuse.App.Pages;

/// <summary>An open connection cannot move to another line. This closes a program's old ones, but only after asking.</summary>
internal static class Reconnect
{
    public static async Task AskAsync(FrameworkElement page, string path)
    {
        string name = AppInfo.Name(path);
        var dialog = new ContentDialog
        {
            XamlRoot = page.XamlRoot, RequestedTheme = page.ActualTheme, Title = $"Reconnect {name}?", PrimaryButtonText = "Reconnect", CloseButtonText = "Not now", DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Its open connections are closed. Most programs open new ones at once, and downloads continue where they were. A call, a game or an upload can be interrupted." },
        };
        try { if (await dialog.ShowAsync() != ContentDialogResult.Primary) return; }
        catch (System.Runtime.InteropServices.COMException) { return; } // another question is open
        int closed = await Hub.ReconnectAsync(path);
        if (closed > 0) App.Window.Say($"{name} is reconnecting", $"{closed} {(closed == 1 ? "connection was" : "connections were")} closed. Give it a few seconds.");
        else App.Window.Say("Nothing to reconnect", $"{name} has no old connections any more.");
    }
}

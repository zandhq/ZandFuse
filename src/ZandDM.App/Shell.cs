using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml.Media.Imaging;
using ZandDM.Core.Routing;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace ZandDM.App;

/// <summary>Notification-area icon: keeps downloads going with the window closed.</summary>
internal sealed unsafe partial class TrayIcon : IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public uint Size; public nint Window; public uint Id, Flags, Message; public nint Icon;
        public fixed char Tip[128]; public uint State, StateMask; public fixed char Info[256]; public uint Version; public fixed char Title[64];
        public uint InfoFlags; public Guid Guid; public nint BalloonIcon;
    }

    [LibraryImport("shell32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool Shell_NotifyIconW(uint message, IconData* data);
    [LibraryImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> proc, nuint id, nuint data);
    [LibraryImport("comctl32.dll")] private static partial nint DefSubclassProc(nint window, uint message, nuint w, nint l);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial nint LoadImageW(nint module, string name, uint type, int cx, int cy, uint flags);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterWindowMessageW(string name);
    [LibraryImport("user32.dll")] private static partial nint CreatePopupMenu();
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AppendMenuW(nint menu, uint flags, nuint id, string? text);
    [LibraryImport("user32.dll")] private static partial int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint window, nint rect);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyMenu(nint menu);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorPos(out long point);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool SetForegroundWindow(nint window);

    private const uint Callback = 0x8001;
    private static TrayIcon? _current;
    private static uint _taskbarCreated;
    private readonly nint _window, _icon;
    private readonly Func<IReadOnlyList<(string text, Action run)>> _menu;
    private readonly Action _open;
    private Action? _balloonClick;

    public TrayIcon(nint window, string iconPath, Action open, Func<IReadOnlyList<(string, Action)>> menu)
    {
        (_window, _open, _menu, _current) = (window, open, menu, this);
        _icon = LoadImageW(0, iconPath, 1, 32, 32, 0x10);
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        SetWindowSubclass(window, &OnMessage, 1, 0);
        Send(0, 0x7, "Zand Download Manager");
    }

    private void Send(uint message, uint flags, string tip, string title = "", string text = "")
    {
        var d = new IconData { Size = (uint)sizeof(IconData), Window = _window, Id = 1, Flags = flags, Message = Callback, Icon = _icon };
        Copy(tip, d.Tip, 128); Copy(title, d.Title, 64); Copy(text, d.Info, 256);
        Shell_NotifyIconW(message, &d);
        static void Copy(string s, char* to, int max) { int n = Math.Min(s.Length, max - 1); for (int i = 0; i < n; i++) to[i] = s[i]; }
    }

    public void SetTip(string tip) => Send(1, 0x4, tip);

    public void Notify(string title, string text, Action? click = null) { _balloonClick = click; Send(1, 0x10, "", title, text); }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint OnMessage(nint window, uint message, nuint w, nint l, nuint id, nuint data)
    {
        try
        {
            if (_current is { } me)
            {
                if (message == Callback)
                {
                    switch ((uint)l & 0xFFFF)
                    {
                        case 0x202: me._open(); break;                         // left click
                        case 0x205: me.ShowMenu(); break;                      // right click
                        case 0x405: (me._balloonClick ?? me._open)(); break;   // notification clicked
                    }
                    return 0;
                }
                if (message == _taskbarCreated) me.Send(0, 0x7, "Zand Download Manager");   // Explorer restarted
            }
        }
        catch (Exception) { /* must not unwind into Windows */ }
        return DefSubclassProc(window, message, w, l);
    }

    private void ShowMenu()
    {
        var entries = _menu();
        nint menu = CreatePopupMenu();
        for (int i = 0; i < entries.Count; i++) AppendMenuW(menu, entries[i].text == "-" ? 0x800u : 0, (nuint)(i + 1), entries[i].text);
        GetCursorPos(out long p);
        SetForegroundWindow(_window);
        int chosen = TrackPopupMenu(menu, 0x100 | 0x2, (int)(p & 0xFFFFFFFF), (int)(p >> 32), 0, _window, 0);
        DestroyMenu(menu);
        if (chosen > 0) entries[chosen - 1].run();
    }

    public void Dispose() { Send(2, 0, ""); _current = null; }
}

/// <summary>A download handed over by the browser or a second copy of the app.</summary>
public sealed record Handover
{
    public string? Url { get; init; }
    public string? FileName { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    /// <summary>Several links at once, from the command line.</summary>
    public string? Text { get; init; }
    public bool Show { get; init; }
    /// <summary>The installer asks the app to close properly before it replaces files.</summary>
    public bool Exit { get; init; }
}

/// <summary>Only one Zand DM runs per person; later starts pass their request to it.</summary>
internal static partial class SingleInstance
{
    private static readonly string Own = Hub.Separate ? "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(Hub.Folder).ToUpperInvariant())))[..12] : "";
    private static string PipeName { get { using var id = WindowsIdentity.GetCurrent(); return "ZandDM.App." + id.User + Own; } }
    private static Mutex? _mutex;

    public static bool TryBecomeFirst()
    {
        using var id = WindowsIdentity.GetCurrent();
        _mutex = new Mutex(true, @"Local\ZandDM.App." + id.User + Own, out bool first);
        return first;
    }

    /// <summary>
    /// Gives the request to the copy that is already running and returns true. Returns false when that copy
    /// was just closing and is gone now: then this one takes its place.
    /// </summary>
    public static bool HandOver(Handover message)
    {
        var limit = TimeSpan.FromSeconds(message.Exit ? 3 : 15);
        for (var time = System.Diagnostics.Stopwatch.StartNew(); time.Elapsed < limit;)
        {
            if (SendAsync(message, 300).GetAwaiter().GetResult()) return true;
            if (message.Exit) continue;
            try { if (_mutex!.WaitOne(200)) return false; }
            catch (AbandonedMutexException) { return false; } // it ended without letting go; the place is ours
        }
        return true;
    }

    private static readonly CancellationTokenSource Closing = new();

    /// <summary>A closing app takes no more requests, so that the next copy waits for its turn instead.</summary>
    public static void StopListening() => Closing.Cancel();

    public static async Task<bool> SendAsync(Handover message, int timeout = 3000)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout);
            await pipe.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(message, Json.Options));
            return true;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { return false; }
    }

    public static async Task ListenAsync(Action<Handover> received)
    {
        while (!Closing.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(Closing.Token);
                using var limited = new MemoryStream();
                var buffer = new byte[8192];
                int n;
                while ((n = await pipe.ReadAsync(buffer)) > 0 && limited.Length < 1 << 20) limited.Write(buffer, 0, n);
                if (JsonSerializer.Deserialize<Handover>(limited.ToArray(), Json.Options) is { } message)
                {
                    // Only what a download needs, never a header that could change the request itself.
                    var headers = message.Headers?.Where(h => h.Key is "Cookie" or "Referer" or "User-Agent" && h.Value is not null && !h.Value.AsSpan().ContainsAny('\r', '\n')).ToDictionary();
                    received(message with { Headers = headers });
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { await Task.Delay(200); }
        }
    }
}

/// <summary>
/// Speaks the browsers' "native messaging" protocol on stdin/stdout. The extension sends one download
/// at a time; it is passed on to the running app (started if needed).
/// </summary>
internal static class BrowserHost
{
    public static async Task<int> RunAsync()
    {
        await using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        var head = new byte[4];
        while (await input.ReadAtLeastAsync(head, 4, false) == 4)
        {
            int length = BitConverter.ToInt32(head);
            if (length is <= 0 or > 1 << 20) return 1;
            var body = new byte[length];
            await input.ReadExactlyAsync(body);
            bool ok = false;
            try
            {
                if (JsonSerializer.Deserialize<Handover>(body, Json.Options) is { } message && (message.Url is null || Uri.TryCreate(message.Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"))
                {
                    if (message.Url is null) ok = true; // "are you there?"
                    else
                    {
                        message = new Handover { Url = message.Url, FileName = message.FileName, Headers = message.Headers };
                        ok = await SingleInstance.SendAsync(message, 400);
                        if (!ok)
                        {
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--background") { UseShellExecute = true });
                            ok = await SingleInstance.SendAsync(message, 10_000);
                        }
                    }
                }
            }
            catch (JsonException) { }
            byte[] reply = Encoding.UTF8.GetBytes(ok ? "{\"ok\":true}" : "{\"ok\":false}");
            await output.WriteAsync(BitConverter.GetBytes(reply.Length));
            await output.WriteAsync(reply);
            await output.FlushAsync();
        }
        return 0;
    }
}

/// <summary>Program names and icons, looked up once each.</summary>
internal static class AppInfo
{
    private static readonly Dictionary<string, (string name, BitmapImage? icon)> Known = new(StringComparer.OrdinalIgnoreCase);

    public static string Name(string path)
    {
        if (path == "System") return "Windows system";
        if (Known.TryGetValue(path, out var hit)) return hit.name;
        string name = Path.GetFileNameWithoutExtension(path);
        try
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            if (!string.IsNullOrWhiteSpace(info.FileDescription) && info.FileDescription.Length < 60) name = info.FileDescription.Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        Known[path] = (name, null);
        return name;
    }

    public static async Task<BitmapImage?> IconAsync(string path)
    {
        if (path == "System") return null;
        if (Known.TryGetValue(path, out var hit) && hit.icon is not null) return hit.icon;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 32, ThumbnailOptions.UseCurrentScale);
            if (thumbnail is null) return null;
            var image = new BitmapImage();
            await image.SetSourceAsync(thumbnail);
            Known[path] = (Name(path), image);
            return image;
        }
        catch (Exception) { return null; } // protected or removed program: a generic glyph is shown instead
    }
}

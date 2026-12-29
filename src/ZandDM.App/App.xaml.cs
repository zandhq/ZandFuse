using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ZandDM.App;

public partial class App : Application
{
    public static MainWindow Window { get; private set; } = null!;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            try { File.AppendAllText(Path.Combine(Hub.Folder, "app.log"), $"{DateTime.Now:s} {e.Exception}\n"); } catch (IOException) { }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Hub.Start(DispatcherQueue.GetForCurrentThread());
        Window = new MainWindow();
        Updater.Start(DispatcherQueue.GetForCurrentThread());
        if (!Environment.GetCommandLineArgs().Contains("--background")) Window.Activate();
    }
}

public static class Program
{
    private static string[] Links(string[] args) => [.. args.Where(a => a.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || a.StartsWith("https://", StringComparison.OrdinalIgnoreCase))];

    private static Handover? Request(string[] urls) => urls.Length switch { 0 => null, 1 => new Handover { Url = urls[0] }, _ => new Handover { Text = string.Join('\n', urls) } };

    /// <summary>The links this copy was started with.</summary>
    public static Handover? FromCommandLine() => Request(Links(Environment.GetCommandLineArgs()[1..]));

    [STAThread]
    private static int Main(string[] args)
    {
        // Browsers start the host with the extension's address as the first argument.
        if (args.Any(a => a.StartsWith("chrome-extension://", StringComparison.Ordinal))) return BrowserHost.RunAsync().GetAwaiter().GetResult();
        var urls = Links(args);
        bool exit = args.Contains("--exit"), first = SingleInstance.TryBecomeFirst();
        if (exit && first) return 0;
        if (!first)
        {
            SingleInstance.SendAsync((Request(urls) ?? new Handover { Show = true }) with { Exit = exit }).GetAwaiter().GetResult();
            return 0;
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(start =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
        return 0;
    }
}

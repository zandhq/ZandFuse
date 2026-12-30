using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using ZandFuse.Core.Links;
using ZandFuse.Core.Routing;

namespace ZandFuse.Service;

internal static class Log
{
    private static readonly object Gate = new();
    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ZandFuse");
    public static bool ToConsole;

    public static void Write(string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
        lock (Gate)
        {
            if (ToConsole) { Console.WriteLine(line); return; }
            try
            {
                string path = Path.Combine(Folder, "service.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Move(path, path + ".old", true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (IOException) { }
        }
    }
}

/// <summary>Counts bytes per link per month, for data limits on phones and mobile plans.</summary>
internal sealed class UsageLedger(string path)
{
    public sealed record Data { public string Month { get; init; } = ""; public Dictionary<string, long> Bytes { get; init; } = []; }

    private readonly object _gate = new();
    private readonly Dictionary<string, long> _seen = [];
    private Data _data = Json.Load<Data>(path) ?? new Data();
    private long _nextSave;

    public long ThisMonth(string link) { lock (_gate) return _data.Bytes.GetValueOrDefault(link); }
    public Dictionary<string, long> Snapshot() { lock (_gate) return new(_data.Bytes); }

    public void Update(IEnumerable<LinkState> states)
    {
        lock (_gate)
        {
            string month = DateTime.Now.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
            if (_data.Month != month) _data = new Data { Month = month };
            foreach (var s in states)
            {
                long total = s.TotalDown + s.TotalUp;
                long delta = total - _seen.GetValueOrDefault(s.Link.Id);
                _seen[s.Link.Id] = total;
                // The monitor starts over when a link reconnects.
                _data.Bytes[s.Link.Id] = _data.Bytes.GetValueOrDefault(s.Link.Id) + (delta >= 0 ? delta : total);
            }
            if (Environment.TickCount64 < _nextSave) return;
            _nextSave = Environment.TickCount64 + 60_000;
            Save();
        }
    }

    public void Save() { lock (_gate) try { Json.SaveAtomic(path, _data); } catch (IOException e) { Log.Write("usage: " + e.Message); } }
}

/// <summary>Everything the service runs, from start to clean stop.</summary>
internal sealed class Host : IDisposable
{
    private readonly string _configPath = Path.Combine(Log.Folder, "routing.json");
    private readonly CancellationTokenSource _stop = new();
    private readonly LinkMonitor _links;
    private readonly TrafficWatcher _traffic = new();
    private readonly UsageLedger _usage;
    private readonly Steering _steering;
    private readonly SecurityIdentifier? _owner;
    private readonly StuckApps _watch = new();
    private volatile List<AppTraffic> _apps = [];
    private volatile IReadOnlyList<string> _stuck = [];
    private long _lastTake = Environment.TickCount64;

    public Host()
    {
        SecureFolder();
        _usage = new UsageLedger(Path.Combine(Log.Folder, "usage.json"));
        var config = Json.Load<RoutingConfig>(_configPath) ?? new RoutingConfig();
        try { config.Validate(); } catch (InvalidDataException e) { Log.Write("saved config ignored: " + e.Message); config = new RoutingConfig(); }
        _owner = ReadOwner();
        _links = new LinkMonitor();
        try { _traffic.Start(); } catch (System.ComponentModel.Win32Exception e) { Log.Write(e.Message); }
        _steering = new Steering(config, _links, _traffic, _usage);
        _steering.Start();
        _links.Tick += OnTick;
        WifiPolicy.Apply(config.KeepWifiWithCable);
        _ = Task.Run(ListenAsync);
        Log.Write("service started");
    }

    /// <summary>Settings steer the whole PC's traffic, so only administrators may write the files directly.</summary>
    private static void SecureFolder()
    {
        var rules = new DirectorySecurity();
        rules.SetAccessRuleProtection(true, false);
        foreach (var who in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var folder = new DirectoryInfo(Log.Folder);
        if (folder.Exists)
        {
            // Anyone can create folders in ProgramData. One that somebody else made first stays under their control, so do not use it.
            var maker = folder.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (maker is null || !(maker.IsWellKnown(WellKnownSidType.LocalSystemSid) || maker.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)))
            {
                Directory.Move(Log.Folder, $"{Log.Folder}.untrusted-{DateTime.Now:yyyyMMddHHmmss}");
                folder.Refresh();
            }
        }
        if (!folder.Exists) folder.Create(rules); else folder.SetAccessControl(rules);
    }

    private static SecurityIdentifier? ReadOwner()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ZandFuse");
        try { return key?.GetValue("Owner") is string s ? new SecurityIdentifier(s) : null; } catch (ArgumentException) { return null; }
    }

    private void OnTick()
    {
        long now = Environment.TickCount64;
        double seconds = Math.Max(0.5, (now - _lastTake) / 1000.0);
        _lastTake = now;
        var apps = _traffic.Take(seconds, LinkOf);
        if (apps.Any(a => a.Tcp.Values.Sum() > 50_000)) CountOpen(apps);
        KeepRecent(apps, now);
        var (config, pool) = _steering.Now;
        // Our own downloads pick their line themselves.
        _stuck = _watch.Update(config, pool, apps.Where(a => !a.Path.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)));
        _apps = apps;
        _usage.Update(_links.States);
    }

    private readonly Dictionary<string, (AppTraffic app, long seen)> _recent = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>An app that is silent for a moment stays in the list, with what was last known about its connections.</summary>
    private void KeepRecent(List<AppTraffic> apps, long now)
    {
        for (int i = 0; i < apps.Count; i++)
        {
            if (apps[i].Open.Count == 0 && _recent.TryGetValue(apps[i].Path, out var before)) apps[i] = apps[i] with { Open = before.app.Open };
            _recent[apps[i].Path] = (apps[i], now);
        }
        foreach (var (path, (app, seen)) in _recent.Where(r => r.Value.seen != now).ToList())
        {
            if (now - seen > 6000) _recent.Remove(path);
            else apps.Add(app with { DownPerSecond = 0, UpPerSecond = 0, PerLink = app.PerLink.ToDictionary(l => l.Key, _ => 0L), Tcp = app.Tcp.ToDictionary(l => l.Key, _ => 0L) });
        }
    }

    private string? LinkOf(IPAddress address) => _links.States.FirstOrDefault(s => s.Link.IPv4.Equals(address) || address.Equals(s.Link.IPv6))?.Link.Id;

    private void CountOpen(List<AppTraffic> apps)
    {
        var byPath = apps.ToDictionary(a => a.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var c in Connections.Open())
            if (_traffic.PathOf(c.Pid) is { } path && byPath.TryGetValue(path, out var app) && LinkOf(c.Local) is { } link) app.Open[link] = app.Open.GetValueOrDefault(link) + 1;
    }

    private async Task ListenAsync()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        if (_owner is not null) security.AddAccessRule(new PipeAccessRule(_owner, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        bool first = true;
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                // FirstPipeInstance: refuse to run behind an impostor that grabbed the name before us.
                pipe = NamedPipeServerStreamAcl.Create(Json.PipeName, PipeDirection.InOut, 8, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : 0), 16384, 16384, security);
                first = false;
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                _ = ServeAsync(pipe);
            }
            catch (OperationCanceledException) { pipe?.Dispose(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                pipe?.Dispose();
                Log.Write("pipe: " + e.Message);
                try { await Task.Delay(2000, _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
        {
            var buffer = new byte[2 * 1024 * 1024];
            int have = 0;
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    int newline = Array.IndexOf(buffer, (byte)'\n', 0, have);
                    if (newline < 0)
                    {
                        if (have == buffer.Length) return; // no honest request is this long
                        int n = await pipe.ReadAsync(buffer.AsMemory(have), _stop.Token).ConfigureAwait(false);
                        if (n == 0) return;
                        have += n;
                        continue;
                    }
                    PipeReply reply;
                    try { reply = Answer(JsonSerializer.Deserialize<PipeRequest>(buffer.AsSpan(0, newline), Json.Options) ?? new PipeRequest()); }
                    catch (Exception e) when (e is JsonException or InvalidDataException or IOException or System.ComponentModel.Win32Exception) { reply = new PipeReply { Error = e.Message }; }
                    have -= newline + 1;
                    Buffer.BlockCopy(buffer, newline + 1, buffer, 0, have);
                    byte[] line = [.. JsonSerializer.SerializeToUtf8Bytes(reply, Json.Options), (byte)'\n'];
                    await pipe.WriteAsync(line, _stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private PipeReply Answer(PipeRequest request)
    {
        switch (request.Op)
        {
            case "status": return new PipeReply { Ok = true, Status = Status() };
            case "configure" when request.Config is { } config:
                config.Validate();
                Json.SaveAtomic(_configPath, config);
                _steering.Config = config;
                WifiPolicy.Apply(config.KeepWifiWithCable);
                return new PipeReply { Ok = true, Status = Status() };
            case "reconnect" when request.App is { Length: > 0 and < 1000 } app:
                int closed = _steering.Reconnect(app);
                _watch.Tried(app);
                _stuck = [.. _stuck.Where(s => !s.Equals(app, StringComparison.OrdinalIgnoreCase))];
                Log.Write($"reconnect: closed {closed} connections of {Path.GetFileName(app)}");
                return new PipeReply { Ok = true, Closed = closed, Status = Status() };
            default: return new PipeReply { Error = "Unknown request" };
        }
    }

    private RoutingStatus Status()
    {
        var (active, combining, vpn) = _steering.State;
        return new RoutingStatus
        {
            Version = typeof(Host).Assembly.GetName().Version!.ToString(3),
            Active = active, Combining = combining, PausedForVpn = vpn, Error = _steering.Error, Apps = _apps, MonthlyUse = _usage.Snapshot(), Stuck = [.. _stuck],
        };
    }

    public void Dispose()
    {
        _stop.Cancel();
        _links.Tick -= OnTick;
        _steering.Dispose();
        _traffic.Dispose();
        _links.Dispose();
        _usage.Save();
        Log.Write("service stopped");
    }
}

/// <summary>
/// By default Windows drops Wi-Fi when a cable is plugged in. This policy tells it to keep both.
/// The value found before the first change is remembered and put back.
/// </summary>
internal static class WifiPolicy
{
    private const string Policy = @"SOFTWARE\Policies\Microsoft\Windows\WcmSvc\GroupPolicy", Value = "fMinimizeConnections", Own = @"SOFTWARE\ZandFuse";

    public static void Apply(bool keepBoth)
    {
        try
        {
            using var own = Registry.LocalMachine.CreateSubKey(Own);
            bool changed = own.GetValue("WifiPolicyBefore") is not null;
            if (keepBoth && !changed)
            {
                using var policy = Registry.LocalMachine.CreateSubKey(Policy);
                own.SetValue("WifiPolicyBefore", policy.GetValue(Value) is int v ? v : -1, RegistryValueKind.DWord);
                policy.SetValue(Value, 0, RegistryValueKind.DWord);
            }
            else if (!keepBoth && changed)
            {
                using var policy = Registry.LocalMachine.CreateSubKey(Policy);
                if (own.GetValue("WifiPolicyBefore") is int before and not -1) policy.SetValue(Value, before, RegistryValueKind.DWord);
                else policy.DeleteValue(Value, false);
                own.DeleteValue("WifiPolicyBefore", false);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { Log.Write("wifi policy: " + e.Message); }
    }
}

internal static unsafe partial class Program
{
    private const string ServiceName = "ZandMultiNet";

    [StructLayout(LayoutKind.Sequential)] private struct ServiceStatusInfo { public uint Type, State, Accepts, ExitCode, Specific, CheckPoint, WaitHint; }
    [StructLayout(LayoutKind.Sequential)] private struct TableEntry { public char* Name; public delegate* unmanaged[Stdcall]<uint, char**, void> Main; }

    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool StartServiceCtrlDispatcherW(TableEntry* table);
    [LibraryImport("advapi32.dll", SetLastError = true)] private static partial nint RegisterServiceCtrlHandlerExW(char* name, delegate* unmanaged[Stdcall]<uint, uint, void*, void*, uint> handler, void* context);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetServiceStatus(nint handle, ServiceStatusInfo* status);

    private static readonly ManualResetEventSlim StopSignal = new();
    private static nint _handle;

    private static int Main(string[] args)
    {
        if (args.Contains("--selftest")) return SelfTest.Run(args);
        if (args.Contains("--child")) return SelfTest.Child(args);
        if (args.Contains("--install")) return Installer.Install(args.FirstOrDefault(a => a.StartsWith("S-1-", StringComparison.Ordinal)));
        if (args.Contains("--uninstall")) return Installer.Uninstall();
        if (args.Contains("--console"))
        {
            Log.ToConsole = true;
            using var host = new Host();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; StopSignal.Set(); };
            StopSignal.Wait();
            return 0;
        }
        fixed (char* name = ServiceName)
        {
            TableEntry* table = stackalloc TableEntry[2];
            table[0] = new TableEntry { Name = name, Main = &ServiceMain };
            table[1] = default;
            return StartServiceCtrlDispatcherW(table) ? 0 : Marshal.GetLastPInvokeError();
        }
    }

    private static void Report(uint state, uint exit = 0)
    {
        var s = new ServiceStatusInfo { Type = 0x10, State = state, Accepts = state == 4 ? 0x5u : 0, ExitCode = exit, WaitHint = state is 2 or 3 ? 15000u : 0 };
        SetServiceStatus(_handle, &s);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static void ServiceMain(uint count, char** args)
    {
        fixed (char* name = ServiceName) _handle = RegisterServiceCtrlHandlerExW(name, &OnControl, null);
        Report(2);
        try
        {
            using (var host = new Host())
            {
                Report(4);
                StopSignal.Wait();
                Report(3);
            }
            Report(1);
        }
        catch (Exception e)
        {
            Log.Write("fatal: " + e);
            Report(1, 1);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static uint OnControl(uint control, uint type, void* data, void* context)
    {
        if (control is 1 or 5) { Report(3); StopSignal.Set(); } // stop, shutdown
        return 0;
    }
}

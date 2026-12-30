using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using ZandFuse.Core.Routing;

namespace ZandFuse.Service;

/// <summary>
/// Per-app traffic, read from the kernel's own network events (the source Resource Monitor uses).
/// Only sizes and addresses are seen, never contents.
/// </summary>
internal sealed unsafe partial class TrafficWatcher(string session = "ZandFuse-Traffic") : IDisposable
{
    private readonly string _name = session;
    private static readonly Guid KernelNetwork = new("7dd42a49-5329-4832-8dfd-43d979153a88");

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial uint StartTraceW(out ulong handle, string name, void* properties);
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial uint ControlTraceW(ulong handle, string? name, void* properties, uint code);
    [LibraryImport("advapi32.dll")] private static partial uint EnableTraceEx2(ulong handle, Guid* provider, uint code, byte level, ulong any, ulong all, uint timeout, void* parameters);
    [LibraryImport("advapi32.dll", SetLastError = true)] private static partial ulong OpenTraceW(void* logfile);
    [LibraryImport("advapi32.dll")] private static partial uint ProcessTrace(ulong* handles, uint count, void* start, void* end);
    [LibraryImport("advapi32.dll")] private static partial uint CloseTrace(ulong handle);
    [LibraryImport("kernel32.dll", SetLastError = true)] private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint h);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool QueryFullProcessImageNameW(nint h, uint flags, char* name, ref uint size);

    private sealed class Counter { public long Down, Up; }

    private readonly ConcurrentDictionary<(uint pid, IPAddress local, bool udp), Counter> _bytes = new();
    private readonly ConcurrentDictionary<uint, (string? path, long expires)> _paths = new();
    private ulong _session, _trace;
    private Thread? _thread;
    private GCHandle _self;
    private volatile HashSet<IPAddress> _locals = [];
    private readonly ConcurrentDictionary<uint, IPAddress> _v4 = new();

    /// <summary>Test hook: (udp, local address) for every datagram or segment sent.</summary>
    internal Action<uint, bool, IPAddress, int>? Sent;

    public void SetLocalAddresses(IEnumerable<IPAddress> addresses) => _locals = [.. addresses];

    public void Start()
    {
        byte* properties = stackalloc byte[512];
        Fill(properties);
        ControlTraceW(0, _name, properties, 1); // a session left behind by a crash
        Fill(properties);
        uint r = StartTraceW(out _session, _name, properties);
        if (r != 0) throw new System.ComponentModel.Win32Exception((int)r, "Could not start traffic measurement.");
        Guid provider = KernelNetwork;
        r = EnableTraceEx2(_session, &provider, 1, 4, 0x30, 0, 0, null);
        if (r != 0) throw new System.ComponentModel.Win32Exception((int)r, "Could not enable traffic measurement.");

        _self = GCHandle.Alloc(this);
        fixed (char* name = _name)
        {
            byte* log = stackalloc byte[448];
            new Span<byte>(log, 448).Clear();
            *(char**)(log + 8) = name;
            *(uint*)(log + 28) = 0x100 | 0x10000000; // real time, EVENT_RECORD callbacks
            *(nint*)(log + 424) = (nint)(delegate* unmanaged[Stdcall]<byte*, void>)&OnEvent;
            *(nint*)(log + 440) = GCHandle.ToIntPtr(_self);
            _trace = OpenTraceW(log);
        }
        if (_trace is ulong.MaxValue) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "Could not read traffic events.");
        _thread = new Thread(() => { ulong h = _trace; ProcessTrace(&h, 1, null, null); }) { IsBackground = true, Name = "traffic" };
        _thread.Start();
    }

    private static void Fill(byte* p)
    {
        new Span<byte>(p, 512).Clear();
        *(uint*)p = 512;
        *(uint*)(p + 40) = 1;         // QPC clock
        *(uint*)(p + 44) = 0x20000;   // WNODE_FLAG_TRACED_GUID
        *(uint*)(p + 48) = 128;       // KB per buffer
        *(uint*)(p + 52) = 8;
        *(uint*)(p + 56) = 64;
        *(uint*)(p + 64) = 0x100;     // EVENT_TRACE_REAL_TIME_MODE
        *(uint*)(p + 68) = 1;         // flush each second
        *(uint*)(p + 116) = 120;      // logger name offset
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static void OnEvent(byte* record)
    {
        try { ((TrafficWatcher)GCHandle.FromIntPtr(*(nint*)(record + 104)).Target!).Handle(record); }
        catch (Exception) { /* never let an exception cross into the ETW thread */ }
    }

    private void Handle(byte* record)
    {
        ushort id = *(ushort*)(record + 40);
        ushort length = *(ushort*)(record + 86);
        byte* d = *(byte**)(record + 96);
        // 10/11 TCP v4 send/receive, 42/43 UDP v4, +16 for the v6 versions
        bool v6 = id is 26 or 27 or 58 or 59, udp = id is 42 or 43 or 58 or 59;
        bool sent = id is 10 or 26 or 42 or 58;
        if (!sent && id is not (11 or 27 or 43 or 59)) return;
        int addressSize = v6 ? 16 : 4;
        if (length < 8 + 2 * addressSize) return;

        uint pid = *(uint*)d, size = *(uint*)(d + 4);
        // Which side is "source" differs between send and receive, so look for our own address.
        var first = Address(d + 8, v6);
        var second = Address(d + 8 + addressSize, v6);
        var locals = _locals;
        var local = locals.Contains(second) ? second : locals.Contains(first) ? first : null;
        if (local is null) return;
        if (!_bytes.TryGetValue((pid, local, udp), out var counter))
        {
            PathOf(pid); // look the program up now; it may be gone by the time the numbers are read
            counter = _bytes.GetOrAdd((pid, local, udp), static _ => new Counter());
        }
        if (sent) { Interlocked.Add(ref counter.Up, size); Sent?.Invoke(pid, udp, local, (int)size); }
        else Interlocked.Add(ref counter.Down, size);
    }

    private IPAddress Address(byte* p, bool v6)
    {
        if (v6) return new IPAddress(new ReadOnlySpan<byte>(p, 16));
        uint raw = *(uint*)p;
        if (_v4.Count > 20000) _v4.Clear();
        return _v4.GetOrAdd(raw, static r => new IPAddress((long)r));
    }

    /// <summary>Traffic since the previous call, per program.</summary>
    public List<AppTraffic> Take(double seconds, Func<IPAddress, string?> linkOf)
    {
        var apps = new Dictionary<string, (long down, long up, Dictionary<string, long> links, Dictionary<string, long> tcp)>(StringComparer.OrdinalIgnoreCase);
        foreach (var ((pid, local, udp), counter) in _bytes)
        {
            long down = Interlocked.Exchange(ref counter.Down, 0), up = Interlocked.Exchange(ref counter.Up, 0);
            if (down + up == 0) { _bytes.TryRemove(new((pid, local, udp), counter)); continue; }
            string path = PathOf(pid) ?? "System";
            var entry = apps.TryGetValue(path, out var e) ? e : (0, 0, [], []);
            if (linkOf(local) is { } link)
            {
                long speed = (long)((down + up) / seconds);
                entry.links[link] = entry.links.GetValueOrDefault(link) + speed;
                if (!udp) entry.tcp[link] = entry.tcp.GetValueOrDefault(link) + speed;
            }
            apps[path] = (entry.down + down, entry.up + up, entry.links, entry.tcp);
        }
        return [.. apps.Select(a => new AppTraffic { Path = a.Key, DownPerSecond = (long)(a.Value.down / seconds), UpPerSecond = (long)(a.Value.up / seconds), PerLink = a.Value.links, Tcp = a.Value.tcp })
            .OrderByDescending(a => a.DownPerSecond + a.UpPerSecond).Take(200)];
    }

    public string? PathOf(uint pid)
    {
        if (pid <= 4) return null;
        if (_paths.TryGetValue(pid, out var hit) && hit.expires > Environment.TickCount64) return hit.path;
        string? path = QueryPath(pid);
        if (path is null && hit.path is not null) return hit.path; // it just exited; its last bytes still belong to it
        if (_paths.Count > 5000) _paths.Clear();
        _paths[pid] = (path, Environment.TickCount64 + 30_000);
        return path;
    }

    internal static string? QueryPath(uint pid)
    {
        nint h = OpenProcess(0x1000, false, pid);
        if (h == 0) return null;
        try
        {
            char* buffer = stackalloc char[1024];
            uint size = 1024;
            return QueryFullProcessImageNameW(h, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally { CloseHandle(h); }
    }

    public void Dispose()
    {
        if (_trace is not 0 and not ulong.MaxValue) CloseTrace(_trace);
        if (_session != 0) { byte* p = stackalloc byte[512]; Fill(p); ControlTraceW(_session, null, p, 1); }
        _thread?.Join(3000);
        _session = _trace = 0;
    }
}

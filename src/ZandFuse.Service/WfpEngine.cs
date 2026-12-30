using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ZandFuse.Service;

/// <summary>Unmanaged scratch memory for the nested pointers WFP wants; freed in one go.</summary>
internal sealed unsafe class NativeArena : IDisposable
{
    private readonly List<nint> _blocks = [];
    public byte* Alloc(int size) { byte* p = (byte*)NativeMemory.AllocZeroed((nuint)size); _blocks.Add((nint)p); return p; }
    public char* Text(string s) { char* p = (char*)Alloc((s.Length + 1) * 2); s.AsSpan().CopyTo(new Span<char>(p, s.Length)); return p; }
    public void Dispose() { foreach (nint b in _blocks) NativeMemory.Free((void*)b); _blocks.Clear(); }
}

/// <summary>
/// A match condition; all of them must hold. Block rules may repeat a field to mean "any of these",
/// route rules may not (Windows rejects them), so each route rule names one app and one network.
/// </summary>
internal abstract record Condition
{
    public sealed record App(string Path) : Condition;
    public sealed record LocalAddress(IPAddress Address) : Condition;
    public sealed record PublicInternet : Condition;
    public sealed record RemoteNetwork(IPAddress Network, int Prefix) : Condition;
    /// <summary>Leaves multicast and broadcast (device discovery, casting) alone.</summary>
    public sealed record Unicast : Condition;
    /// <summary>The number Windows gave our side of the connection. Both ends included.</summary>
    public sealed record LocalPorts(ushort From, ushort To) : Condition;
    public sealed record Protocol(byte Number) : Condition
    {
        public static readonly Protocol Tcp = new(6), Udp = new(17);
    }
}

/// <summary>
/// Thin wrapper over the Windows Filtering Platform. Uses a dynamic session, so if this process
/// stops or crashes for any reason Windows removes every rule by itself.
/// </summary>
internal sealed unsafe partial class WfpEngine : IDisposable
{
    [LibraryImport("fwpuclnt.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial uint FwpmEngineOpen0(string? server, uint auth, nint identity, void* session, out nint engine);
    [LibraryImport("fwpuclnt.dll")] private static partial uint FwpmEngineClose0(nint engine);
    [LibraryImport("fwpuclnt.dll")] private static partial uint FwpmTransactionBegin0(nint engine, uint flags);
    [LibraryImport("fwpuclnt.dll")] private static partial uint FwpmTransactionCommit0(nint engine);
    [LibraryImport("fwpuclnt.dll")] private static partial uint FwpmTransactionAbort0(nint engine);
    [LibraryImport("fwpuclnt.dll")] private static partial uint FwpmConnectionPolicyAdd0(nint engine, void* context, int ipVersion, ulong weight, uint count, void* conditions, nint sd);
    [LibraryImport("fwpuclnt.dll")] private static partial uint FwpmConnectionPolicyDeleteByKey0(nint engine, Guid* key);
    [LibraryImport("fwpuclnt.dll")] private static partial uint FwpmFilterAdd0(nint engine, void* filter, nint sd, ulong* id);
    [LibraryImport("fwpuclnt.dll")] private static partial uint FwpmFilterDeleteByKey0(nint engine, Guid* key);
    [LibraryImport("fwpuclnt.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial uint FwpmGetAppIdFromFileName0(string file, out nint blob);
    [LibraryImport("fwpuclnt.dll")] private static partial void FwpmFreeMemory0(ref nint p);

    private static readonly Guid AppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
    private static readonly Guid LocalAddr = new("d9ee00de-c1ef-4617-bfe3-ffd8f5a08957");
    private static readonly Guid RemoteAddr = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
    private static readonly Guid IpProtocol = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7");
    private static readonly Guid LocalPort = new("0c1ba1af-5765-453f-af22-a8f791ac775b");
    private static readonly Guid DestinationType = new("1ec1b7c9-4eea-4f5e-b9ef-76beaaaf17ee");
    private static readonly Guid LayerConnectV4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82");
    private static readonly Guid LayerConnectV6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");

    /// <summary>Public IPv4 space. Everything left out (home network, CGNAT/Tailscale, multicast) is never steered.</summary>
    private static readonly (uint low, uint high)[] PublicV4 =
    [
        (0x01000000, 0x09FFFFFF), (0x0B000000, 0x643FFFFF), (0x64800000, 0x7EFFFFFF), (0x80000000, 0xA9FDFFFF),
        (0xA9FF0000, 0xAC0FFFFF), (0xAC200000, 0xC0A7FFFF), (0xC0A90000, 0xDFFFFFFF),
    ];

    private nint _engine;
    /// <summary>Names of programs as the kernel knows them. Kept for one transaction, which may use each of them thousands of times.</summary>
    private readonly Dictionary<string, nint> _apps = new(StringComparer.OrdinalIgnoreCase);

    public WfpEngine()
    {
        using var arena = new NativeArena();
        byte* session = arena.Alloc(72);
        *(char**)(session + 16) = arena.Text("Zand MultiNet");
        *(uint*)(session + 32) = 1; // FWPM_SESSION_FLAG_DYNAMIC
        *(uint*)(session + 36) = 5000;
        Check(FwpmEngineOpen0(null, 10, 0, session, out _engine), "open the filtering engine");
    }

    public void Transaction(Action body)
    {
        Check(FwpmTransactionBegin0(_engine, 0), "begin");
        try { body(); Check(FwpmTransactionCommit0(_engine), "commit"); }
        catch { FwpmTransactionAbort0(_engine); throw; }
        finally
        {
            foreach (nint blob in _apps.Values) { nint p = blob; if (p != 0) FwpmFreeMemory0(ref p); }
            _apps.Clear();
        }
    }

    /// <summary>0 when the program does not exist or cannot be read.</summary>
    private nint NameOf(string path)
    {
        if (!_apps.TryGetValue(path, out nint blob)) _apps[path] = blob = FwpmGetAppIdFromFileName0(path, out nint found) == 0 ? found : 0;
        return blob;
    }

    /// <summary>Sends matching new connections out through the interface with this LUID. Only inside a transaction.</summary>
    public Guid AddRoute(ulong luid, bool v6, ulong weight, IReadOnlyList<Condition> conditions)
    {
        using var arena = new NativeArena();
        var key = Guid.NewGuid();
        ulong* target = (ulong*)arena.Alloc(8);
        *target = luid;
        byte* setting = arena.Alloc(24);
        *(uint*)setting = 1;                  // FWP_NETWORK_CONNECTION_POLICY_NEXT_HOP_INTERFACE
        *(uint*)(setting + 8) = 4;            // FWP_UINT64
        *(ulong**)(setting + 16) = target;
        byte* settings = arena.Alloc(16);
        *(uint*)settings = 1;
        *(byte**)(settings + 8) = setting;
        byte* context = arena.Alloc(88);
        *(Guid*)context = key;
        *(char**)(context + 16) = arena.Text("Zand MultiNet route");
        *(uint*)(context + 64) = 13;          // FWPM_NETWORK_CONNECTION_POLICY_CONTEXT
        *(byte**)(context + 72) = settings;
        byte* list = Build(arena, conditions, v6, out uint count);
        Check(FwpmConnectionPolicyAdd0(_engine, context, v6 ? 1 : 0, weight, count, list, 0), "add a route rule");
        return key;
    }

    public void RemoveRoute(Guid key) => FwpmConnectionPolicyDeleteByKey0(_engine, &key);

    /// <summary>Refuses matching connections. Only inside a transaction.</summary>
    public Guid AddBlock(bool v6, IReadOnlyList<Condition> conditions)
    {
        using var arena = new NativeArena();
        var key = Guid.NewGuid();
        byte* list = Build(arena, conditions, v6, out uint count);
        byte* filter = arena.Alloc(200);
        *(Guid*)filter = key;
        *(char**)(filter + 16) = arena.Text("Zand MultiNet block");
        *(Guid*)(filter + 64) = v6 ? LayerConnectV6 : LayerConnectV4;
        *(uint*)(filter + 112) = count;
        *(byte**)(filter + 120) = list;
        *(uint*)(filter + 128) = 0x1001;      // FWP_ACTION_BLOCK
        ulong id;
        Check(FwpmFilterAdd0(_engine, filter, 0, &id), "add a block rule");
        return key;
    }

    public void RemoveBlock(Guid key) => FwpmFilterDeleteByKey0(_engine, &key);

    private byte* Build(NativeArena arena, IReadOnlyList<Condition> conditions, bool v6, out uint count)
    {
        bool named = false;
        var raw = new List<(Guid field, int match, uint type, ulong value)>();
        foreach (var c in conditions)
        {
            switch (c)
            {
                case Condition.App app:
                    // Uninstalled or unreadable: skip it. The caller makes sure at least one app remains.
                    if (NameOf(app.Path) is not (not 0 and var blob)) continue;
                    named = true;
                    raw.Add((AppId, 0, 12, (ulong)blob));
                    break;
                case Condition.LocalPorts ports when ports.From == ports.To:
                    raw.Add((LocalPort, 0, 2, ports.From));
                    break;
                case Condition.LocalPorts ports:
                    raw.Add((LocalPort, 5, 0x102, Range(arena, 2, ports.From, ports.To)));
                    break;
                case Condition.LocalAddress local when local.Address.AddressFamily == AddressFamily.InterNetwork:
                    raw.Add((LocalAddr, 0, 3, HostOrder(local.Address)));
                    break;
                case Condition.LocalAddress local:
                    byte* a16 = arena.Alloc(16);
                    local.Address.GetAddressBytes().CopyTo(new Span<byte>(a16, 16));
                    raw.Add((LocalAddr, 0, 11, (ulong)a16));
                    break;
                case Condition.PublicInternet when v6:
                    byte* net = arena.Alloc(24);  // 2000::/3
                    net[0] = 0x20; net[16] = 3;
                    raw.Add((RemoteAddr, 0, 0x101, (ulong)net));
                    break;
                case Condition.PublicInternet:
                    foreach (var (low, high) in PublicV4) raw.Add((RemoteAddr, 5, 0x102, Range(arena, 3, low, high)));
                    break;
                case Condition.RemoteNetwork remote when remote.Network.AddressFamily == AddressFamily.InterNetwork:
                    byte* v4Net = arena.Alloc(8);
                    uint mask = remote.Prefix == 0 ? 0 : uint.MaxValue << (32 - remote.Prefix);
                    *(uint*)v4Net = HostOrder(remote.Network) & mask;
                    *(uint*)(v4Net + 4) = mask;
                    raw.Add((RemoteAddr, 0, 0x100, (ulong)v4Net));
                    break;
                case Condition.RemoteNetwork remote:
                    byte* v6Net = arena.Alloc(24);
                    remote.Network.GetAddressBytes().CopyTo(new Span<byte>(v6Net, 16));
                    v6Net[16] = (byte)remote.Prefix;
                    raw.Add((RemoteAddr, 0, 0x101, (ulong)v6Net));
                    break;
                case Condition.Protocol p:
                    raw.Add((IpProtocol, 0, 1, p.Number));
                    break;
                case Condition.Unicast:
                    raw.Add((DestinationType, 0, 1, 1)); // NlatUnicast
                    break;
            }
        }
        if (conditions.Any(c => c is Condition.App) && !named) throw new FileNotFoundException("None of the rule's programs exist any more.");
        byte* list = arena.Alloc(Math.Max(1, raw.Count) * 40);
        for (int i = 0; i < raw.Count; i++)
        {
            byte* at = list + i * 40;
            *(Guid*)at = raw[i].field;
            *(int*)(at + 16) = raw[i].match;
            *(uint*)(at + 24) = raw[i].type;
            *(ulong*)(at + 32) = raw[i].value;
        }
        count = (uint)raw.Count;
        return list;
    }

    private static ulong Range(NativeArena arena, uint type, uint low, uint high)
    {
        byte* r = arena.Alloc(32);
        *(uint*)r = type; *(ulong*)(r + 8) = low;
        *(uint*)(r + 16) = type; *(ulong*)(r + 24) = high;
        return (ulong)r;
    }

    private static uint HostOrder(IPAddress a) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(a.GetAddressBytes());

    private static void Check(uint code, string what)
    {
        if (code != 0) throw new Win32Exception((int)code, $"Could not {what} (0x{code:X8}).");
    }

    public void Dispose()
    {
        if (_engine != 0) FwpmEngineClose0(_engine);
        _engine = 0;
    }
}

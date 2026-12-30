using System.Net;
using System.Runtime.InteropServices;

namespace ZandFuse.Service;

/// <summary>The connections (TCP, IPv4) that programs have open to the internet right now.</summary>
internal static unsafe partial class Connections
{
    /// <summary>One row of Windows' table. The first five fields are what <see cref="SetTcpEntry"/> wants back.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Row
    {
        public uint State, LocalAddress, LocalPort, RemoteAddress, RemotePort, Pid;
        public readonly IPAddress Local => new((long)LocalAddress);
        public readonly IPAddress Remote => new((long)RemoteAddress);
    }

    private const uint Established = 5, Delete = 12;

    [LibraryImport("iphlpapi.dll")] private static partial uint GetExtendedTcpTable(void* table, ref uint size, [MarshalAs(UnmanagedType.Bool)] bool sorted, uint family, uint kind, uint reserved);
    [LibraryImport("iphlpapi.dll")] private static partial uint SetTcpEntry(Row* row);

    public static List<Row> Open()
    {
        uint size = 64 << 10;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var buffer = new byte[size += 8 << 10]; // it may grow between two calls
            fixed (byte* p = buffer)
            {
                uint result = GetExtendedTcpTable(p, ref size, false, 2, 4, 0); // IPv4, connections with their process
                if (result == 122) continue;
                if (result != 0) return [];
                var rows = new List<Row>();
                foreach (var row in new ReadOnlySpan<Row>(p + 4, *(int*)p))
                    if (row.State == Established && !RouteTable.IsPrivate(row.Remote)) rows.Add(row);
                return rows;
            }
        }
        return [];
    }

    /// <summary>Closes a connection. Its program sees it break and usually opens a new one.</summary>
    public static bool Close(Row row) { row.State = Delete; return SetTcpEntry(&row) == 0; }
}

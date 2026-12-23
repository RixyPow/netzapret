using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using NetZapret.Core.Connections;

namespace NetZapret.Etw;

/// <summary>
/// Одна строка таблицы TCP-соединений ОС из <c>MIB_TCPROW_OWNER_PID</c> или
/// <c>MIB_TCP6ROW_OWNER_PID</c>. Порты уже переведены в порядок байтов хоста.
/// </summary>
public readonly record struct TcpRow(
    IPAddress LocalAddress,
    ushort LocalPort,
    IPAddress RemoteAddress,
    ushort RemotePort,
    int State,
    int ProcessId);

/// <summary>
/// Снимок уже открытых TCP-соединений ОС через документированный Win32 API
/// <c>iphlpapi.dll!GetExtendedTcpTable</c> (<c>TCP_TABLE_OWNER_PID_CONNECTIONS</c>).
/// </summary>
/// <remarks>
/// ETW-наблюдение видит только новые соединения, поэтому долгие сокеты (например,
/// YouTube SABR, открытые до старта <c>capture_watch</c>) давали 0 событий (отчёт 17.12.2026).
/// Сбой чтения таблицы не роняет наблюдение — возвращается всё, что удалось прочитать.
/// </remarks>
public static class ActiveTcpConnections
{
    /// <summary><c>MIB_TCP_STATE_ESTAB</c>.</summary>
    public const int StateEstablished = 5;

    private const int ErrorCodeSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;
    private const int TcpTableOwnerPidConnections = 4;
    private const uint Reserved = 0;

    private const int HeaderSize = sizeof(int);
    private const int Ipv4RowSize = 24;
    private const int Ipv6RowSize = 56;
    private const int MaxResizeAttempts = 3;
    private const int MaxTableBytes = 64 * 1024 * 1024;

    private const int V4State = 0;
    private const int V4LocalAddress = 4;
    private const int V4LocalPort = 8;
    private const int V4RemoteAddress = 12;
    private const int V4RemotePort = 16;
    private const int V4OwningPid = 20;

    private const int V6LocalAddress = 0;
    private const int V6LocalPort = 20;
    private const int V6RemoteAddress = 24;
    private const int V6RemotePort = 44;
    private const int V6State = 48;
    private const int V6OwningPid = 52;

    private static readonly int AfInet = (int)AddressFamily.InterNetwork;
    private static readonly int AfInet6 = (int)AddressFamily.InterNetworkV6;
    private static readonly IReadOnlySet<int> DefaultAllowedStates = new HashSet<int> { StateEstablished };

    /// <summary>
    /// Снимает текущую таблицу установленных TCP-соединений ОС и строит события наблюдения.
    /// </summary>
    public static IReadOnlyList<ConnectionEvent> Snapshot(
        IHostnameSource? hostnames = null,
        ProcessImageResolver? processResolver = null,
        bool skipLoopback = true,
        int maxEntries = 512,
        DateTimeOffset? now = null)
    {
        var resolver = processResolver ?? new ProcessImageResolver();
        return BuildEvents(ReadSystemRows(), resolver.Resolve, hostnames, skipLoopback, maxEntries, now);
    }

    /// <summary>
    /// Чистая проекция строк таблицы TCP в <see cref="ConnectionEvent"/> — выделена для юнит-тестов.
    /// </summary>
    public static IReadOnlyList<ConnectionEvent> BuildEvents(
        IEnumerable<TcpRow> rows,
        Func<int, string?> resolveExecutablePath,
        IHostnameSource? hostnames = null,
        bool skipLoopback = true,
        int maxEntries = 512,
        DateTimeOffset? now = null,
        IReadOnlySet<int>? allowedStates = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(resolveExecutablePath);

        var states = allowedStates ?? DefaultAllowedStates;
        var timestamp = now ?? DateTimeOffset.Now;
        var result = new List<ConnectionEvent>();
        var seen = new HashSet<(int ProcessId, IPAddress RemoteAddress, int RemotePort)>();

        foreach (var row in rows)
        {
            if (result.Count >= maxEntries)
                break;

            if (!states.Contains(row.State) || row.RemotePort == 0)
                continue;

            var local = Normalize(row.LocalAddress);
            var remote = Normalize(row.RemoteAddress);

            if (remote.Equals(IPAddress.Any) || remote.Equals(IPAddress.IPv6Any))
                continue;

            bool isLoopback = IPAddress.IsLoopback(remote);
            if (skipLoopback && isLoopback)
                continue;

            // Десятки параллельных сокетов одного процесса к одному адресу схлопываем,
            // чтобы снимок не захламлял выдачу наблюдения.
            if (!seen.Add((row.ProcessId, remote, row.RemotePort)))
                continue;

            result.Add(new ConnectionEvent
            {
                Timestamp = timestamp,
                Protocol = ProtocolKind.Tcp,
                LocalAddress = local,
                LocalPort = row.LocalPort,
                RemoteAddress = remote,
                RemotePort = row.RemotePort,
                ProcessId = row.ProcessId > 0 ? row.ProcessId : null,
                ExecutablePath = row.ProcessId > 0 ? resolveExecutablePath(row.ProcessId) : null,
                Hostname = hostnames?.Resolve(remote),
                Direction = ConnectionDirection.Outbound,
                IsLoopback = isLoopback,
                Verdict = ObservedVerdict.Allowed,
            });
        }

        return result;
    }

    private static IPAddress Normalize(IPAddress? address) =>
        address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address ?? IPAddress.None;

    private static IReadOnlyList<TcpRow> ReadSystemRows()
    {
        var rows = new List<TcpRow>(capacity: 256);

        try { rows.AddRange(ReadAddressFamily(AfInet)); }
        catch (Exception) { }

        try { rows.AddRange(ReadAddressFamily(AfInet6)); }
        catch (Exception) { }

        return rows;
    }

    private static List<TcpRow> ReadAddressFamily(int addressFamily)
    {
        var rows = new List<TcpRow>();
        int size = 0;
        int status = GetExtendedTcpTable(IntPtr.Zero, ref size, false, addressFamily, TcpTableOwnerPidConnections, Reserved);
        if (status != ErrorInsufficientBuffer || size <= 0)
            return rows;

        IntPtr buffer = IntPtr.Zero;
        try
        {
            // Таблица соединений меняется на лету — при росте буфера повторяем ограниченно.
            for (int attempt = 0; attempt < MaxResizeAttempts; attempt++)
            {
                if (size <= 0 || size > MaxTableBytes - 1024)
                    return rows;

                int alloc = size + 1024;
                buffer = Marshal.AllocHGlobal(alloc);
                int requestSize = alloc;

                status = GetExtendedTcpTable(buffer, ref requestSize, false, addressFamily, TcpTableOwnerPidConnections, Reserved);
                if (status == ErrorInsufficientBuffer)
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                    size = Math.Max(requestSize, alloc);
                    continue;
                }

                if (status == ErrorCodeSuccess)
                    ParseTable(rows, buffer, alloc, addressFamily);

                return rows;
            }
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                Marshal.FreeHGlobal(buffer);
        }

        return rows;
    }

    private static void ParseTable(List<TcpRow> rows, IntPtr buffer, int bufferSize, int addressFamily)
    {
        if (bufferSize < HeaderSize)
            return;

        int entryCount = Marshal.ReadInt32(buffer);
        int rowSize = addressFamily == AfInet ? Ipv4RowSize : Ipv6RowSize;

        for (int index = 0; index < entryCount; index++)
        {
            long offset = HeaderSize + (index * (long)rowSize);
            if (offset + rowSize > bufferSize)
                break;

            IntPtr row = buffer + (int)offset;
            rows.Add(addressFamily == AfInet ? ParseIpv4Row(row) : ParseIpv6Row(row));
        }
    }

    private static TcpRow ParseIpv4Row(IntPtr row) => new(
        FromNetworkOrderV4(unchecked((uint)Marshal.ReadInt32(row, V4LocalAddress))),
        ReadPortWord(row, V4LocalPort),
        FromNetworkOrderV4(unchecked((uint)Marshal.ReadInt32(row, V4RemoteAddress))),
        ReadPortWord(row, V4RemotePort),
        Marshal.ReadInt32(row, V4State),
        Marshal.ReadInt32(row, V4OwningPid));

    private static TcpRow ParseIpv6Row(IntPtr row) => new(
        ReadAddress128(row, V6LocalAddress),
        ReadPortWord(row, V6LocalPort),
        ReadAddress128(row, V6RemoteAddress),
        ReadPortWord(row, V6RemotePort),
        Marshal.ReadInt32(row, V6State),
        Marshal.ReadInt32(row, V6OwningPid));

    private static ushort ReadPortWord(IntPtr row, int offset)
    {
        int raw = Marshal.ReadInt32(row, offset);
        return (ushort)(((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF));
    }

    private static IPAddress FromNetworkOrderV4(uint value) =>
        // Конструктор IPAddress(long) принимает IPv4 в сетевом порядке байтов (как в MIB_TCPROW)
        // без промежуточного выделения byte[4] на каждую строку таблицы.
        new((long)value);

    private static IPAddress ReadAddress128(IntPtr row, int offset)
    {
        Span<byte> bytes = stackalloc byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes, Marshal.ReadInt64(row, offset));
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes[8..], Marshal.ReadInt64(row, offset + 8));
        return new IPAddress(bytes);
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int ulTableClass,
        uint ulReserved);
}

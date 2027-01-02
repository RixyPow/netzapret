using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using NetZapret.Zapret.Orchestra;

namespace NetZapret.Supervisor.Orchestra;

/// <summary>Одна строка системной таблицы TCP для поиска зависших соединений <c>SYN_SENT</c>.</summary>
public readonly record struct TcpSynRow(int State, string RemoteAddress, int RemotePort, int LocalPort, int ProcessId);

/// <summary>
/// Наблюдатель за соединениями TCP, застрявшими в состоянии <c>SYN_SENT</c> (бан по IP,
/// аналог <c>unanswered_watch.py</c> в Zapret GUI).
/// Когда провайдер режет сам IP до получения SYN-ACK, браузер не отправляет ClientHello и
/// <c>winws2</c> такого соединения не видит. Чтение таблицы TCP Windows раз в 2 с замечает
/// зависание >= 7 с и выпускает событие <c>unreach</c>.
/// </summary>
public sealed class OrchestraUnansweredWatch
{
    public const int SynSentState = 3; // MIB_TCP_STATE_SYN_SENT
    public const double MinWaitSeconds = 7.0;
    public const double RepeatAfterSeconds = 600.0;
    public const int NetworkDownThreshold = 8;

    private readonly Func<IReadOnlyList<TcpSynRow>> _tableReader;
    private readonly Func<string, IReadOnlyList<string>> _namesFor;
    private readonly Func<int, string> _processNameFor;
    private readonly Action<OrchestraEvent> _emit;
    private readonly int _ownPid;
    private readonly Func<double> _monotonic;
    private readonly Func<DateTimeOffset> _wall;

    private Dictionary<(string Remote, int RemotePort, int LocalPort), double> _firstSeen = new();
    private readonly Dictionary<string, double> _reported = new(StringComparer.OrdinalIgnoreCase);

    public OrchestraUnansweredWatch(
        Func<IReadOnlyList<TcpSynRow>> tableReader,
        Func<string, IReadOnlyList<string>> namesFor,
        Action<OrchestraEvent> emit,
        int? ownPid = null,
        Func<int, string>? processNameFor = null,
        Func<double>? monotonicClock = null,
        Func<DateTimeOffset>? wallClock = null)
    {
        _tableReader = tableReader;
        _namesFor = namesFor;
        _emit = emit;
        _ownPid = ownPid ?? Environment.ProcessId;
        _processNameFor = processNameFor ?? DefaultProcessName;
        _monotonic = monotonicClock ?? (() => Environment.TickCount64 / 1000.0);
        _wall = wallClock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Выполняет один проход по таблице TCP и выпускает события <c>unreach</c> для зависших адресов.</summary>
    public IReadOnlyList<OrchestraEvent> Scan()
    {
        double now = _monotonic();
        var current = new HashSet<(string Remote, int RemotePort, int LocalPort)>();
        var pids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in _tableReader())
        {
            if (row.State != SynSentState
                || (row.RemotePort != 80 && row.RemotePort != 443)
                || row.ProcessId == _ownPid
                || !OrchestraAddressProbe.IsProbeableGlobalIp(row.RemoteAddress))
            {
                continue;
            }

            current.Add((row.RemoteAddress, row.RemotePort, row.LocalPort));
            pids[row.RemoteAddress] = row.ProcessId;
        }

        var nextFirst = new Dictionary<(string Remote, int RemotePort, int LocalPort), double>(current.Count);
        foreach (var key in current)
            nextFirst[key] = _firstSeen.TryGetValue(key, out var since) ? since : now;
        _firstSeen = nextFirst;

        var waiting = new Dictionary<(string Remote, int Port), int>();
        foreach (var ((remote, port, _), since) in _firstSeen)
        {
            if (now - since >= MinWaitSeconds)
            {
                waiting.TryGetValue((remote, port), out var count);
                waiting[(remote, port)] = count + 1;
            }
        }

        int distinctIps = waiting.Keys.Select(k => k.Remote).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (distinctIps >= NetworkDownThreshold)
            return [];

        var emitted = new List<OrchestraEvent>();
        foreach (var ((remote, port), count) in waiting)
        {
            if (_reported.TryGetValue(remote, out var lastAt) && now - lastAt < RepeatAfterSeconds)
                continue;

            _reported[remote] = now;

            IReadOnlyList<string> names;
            try { names = _namesFor(remote); }
            catch (Exception) { names = []; }

            string app = string.Empty;
            if (pids.TryGetValue(remote, out int pid) && pid > 0)
            {
                try { app = _processNameFor(pid); }
                catch (Exception) { app = string.Empty; }
            }

            var ev = new OrchestraEvent(
                Timestamp: _wall(),
                Event: "unreach",
                Pool: OrchestraCatalog.PoolTls,
                Host: names.Count > 0 ? names[0] : string.Empty,
                Strategy: string.Empty,
                Ok: 0,
                Fail: 0,
                Count: count,
                Ip: remote,
                Port: port,
                App: string.IsNullOrWhiteSpace(app) ? null : app,
                Why: "addr_down",
                LatencyMs: null,
                SpeedMbit: null,
                RawLine: string.Empty);

            emitted.Add(ev);
            _emit(ev);
        }

        return emitted;
    }

    private static string DefaultProcessName(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.ProcessName + ".exe";
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>Читает системную таблицу TCP Windows (<c>GetExtendedTcpTable</c>, IPv4 + IPv6).</summary>
    public static IReadOnlyList<TcpSynRow> ReadWindowsTcpTable()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        var rows = new List<TcpSynRow>();
        ReadWindowsTableV4(rows);
        ReadWindowsTableV6(rows);
        return rows;
    }

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int dwOutBufLen,
        bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcp6RowOwnerPid
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] RemoteAddr;
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }

    private static int NetworkOrderPort(uint raw) =>
        (int)(((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF));

    private static void ReadWindowsTableV4(List<TcpSynRow> target)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, sort: false, AfInet, TcpTableOwnerPidAll, 0);
        if (size <= 4)
            return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, sort: false, AfInet, TcpTableOwnerPidAll, 0) != 0)
                return;

            int count = Marshal.ReadInt32(buf);
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            IntPtr ptr = buf + 4;

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(ptr);
                ptr += rowSize;

                if (row.State != SynSentState)
                    continue;

                var remoteIp = new IPAddress(row.RemoteAddr).ToString();
                target.Add(new TcpSynRow(
                    (int)row.State,
                    remoteIp,
                    NetworkOrderPort(row.RemotePort),
                    NetworkOrderPort(row.LocalPort),
                    (int)row.OwningPid));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void ReadWindowsTableV6(List<TcpSynRow> target)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, sort: false, AfInet6, TcpTableOwnerPidAll, 0);
        if (size <= 4)
            return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, sort: false, AfInet6, TcpTableOwnerPidAll, 0) != 0)
                return;

            int count = Marshal.ReadInt32(buf);
            int rowSize = Marshal.SizeOf<MibTcp6RowOwnerPid>();
            IntPtr ptr = buf + 4;

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcp6RowOwnerPid>(ptr);
                ptr += rowSize;

                if (row.State != SynSentState || row.RemoteAddr is null || row.RemoteAddr.Length != 16)
                    continue;

                var remoteIp = new IPAddress(row.RemoteAddr).ToString();
                target.Add(new TcpSynRow(
                    (int)row.State,
                    remoteIp,
                    NetworkOrderPort(row.RemotePort),
                    NetworkOrderPort(row.LocalPort),
                    (int)row.OwningPid));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}

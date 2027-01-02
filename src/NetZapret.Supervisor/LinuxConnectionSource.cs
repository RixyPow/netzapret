using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Proxy;

namespace NetZapret.Supervisor;

/// <summary>
/// Строка таблицы <c>/proc/net/tcp</c> или <c>/proc/net/tcp6</c> на Linux.
/// </summary>
internal readonly record struct LinuxProcNetRow(
    IPAddress LocalAddress,
    ushort LocalPort,
    IPAddress RemoteAddress,
    ushort RemotePort,
    int State,
    long Inode);

/// <summary>
/// Кроссплатформенный источник событий наблюдения на Linux: объединяет
/// <c>Clash API (/connections)</c> работающего <c>sing-box</c> (точные доменные имена,
/// маршруты и процессы внутри TUN) и чтение <c>/proc/net/tcp[6]</c> (работает и в чистом
/// режиме «Десинк» без <c>sing-box</c> и без прав <c>root</c>).
/// </summary>
internal sealed class LinuxConnectionSource : IConnectionEventSource
{
    /// <summary>Состояние <c>TCP_ESTABLISHED</c> в <c>/proc/net/tcp</c>.</summary>
    internal const int ProcTcpEstablished = 0x01;

    private readonly TimeSpan _pollInterval;
    private readonly bool _skipLoopback;
    private readonly Func<CancellationToken, Task<string?>> _fetchClashJson;
    private readonly HashSet<string> _knownHostnames = new(StringComparer.OrdinalIgnoreCase);

    public LinuxConnectionSource(
        bool skipLoopback = true,
        TimeSpan? pollInterval = null,
        Func<CancellationToken, Task<string?>>? fetchClashJson = null)
    {
        _skipLoopback = skipLoopback;
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(750);
        _fetchClashJson = fetchClashJson ?? FetchDefaultClashConnectionsAsync;
    }

    public string Name => "Linux (Clash API + /proc/net)";

    public int NamesKnown
    {
        get
        {
            lock (_knownHostnames)
                return _knownHostnames.Count;
        }
    }

    /// <summary>Разовый снимок уже открытых соединений (Clash API + <c>/proc/net/tcp[6]</c>).</summary>
    public async Task<IReadOnlyList<ConnectionEvent>> SnapshotAsync(CancellationToken cancellationToken)
    {
        var result = new List<ConnectionEvent>();
        var seenEndpoints = new HashSet<(IPAddress? Remote, ushort Port, ProtocolKind Proto)>();

        var json = await _fetchClashJson(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(json))
        {
            foreach (var (_, evt) in ParseClashConnectionsJson(json, _skipLoopback))
            {
                RecordHost(evt.Hostname);
                seenEndpoints.Add((evt.RemoteAddress, evt.RemotePort, evt.Protocol));
                result.Add(evt);
            }
        }

        if (OperatingSystem.IsLinux())
        {
            foreach (var evt in ReadProcNetSnapshot(_skipLoopback))
            {
                if (seenEndpoints.Add((evt.RemoteAddress, evt.RemotePort, evt.Protocol)))
                    result.Add(evt);
            }
        }

        return result;
    }

    public async IAsyncEnumerable<ConnectionEvent> ReadEventsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var seenClashIds = new HashSet<string>(StringComparer.Ordinal);
        var seenProcKeys = new HashSet<(ushort LocalPort, IPAddress Remote, ushort RemotePort)>();

        while (!cancellationToken.IsCancellationRequested)
        {
            var batch = new List<ConnectionEvent>();

            try
            {
                var json = await _fetchClashJson(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var currentIds = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var (id, evt) in ParseClashConnectionsJson(json, _skipLoopback))
                    {
                        currentIds.Add(id);
                        if (seenClashIds.Add(id))
                        {
                            RecordHost(evt.Hostname);
                            batch.Add(evt);
                        }
                    }

                    // Сбрасываем закрытые id, чтобы множество не росло бесконечно при долгом наблюдении.
                    if (seenClashIds.Count > 4096)
                        seenClashIds.IntersectWith(currentIds);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                yield break;
            }
            catch (Exception)
            {
            }

            if (OperatingSystem.IsLinux())
            {
                try
                {
                    var currentKeys = new HashSet<(ushort LocalPort, IPAddress Remote, ushort RemotePort)>();
                    foreach (var evt in ReadProcNetSnapshot(_skipLoopback))
                    {
                        if (evt.RemoteAddress is null)
                            continue;

                        var key = (evt.LocalPort, evt.RemoteAddress, evt.RemotePort);
                        currentKeys.Add(key);
                        if (seenProcKeys.Add(key))
                            batch.Add(evt);
                    }

                    if (seenProcKeys.Count > 4096)
                        seenProcKeys.IntersectWith(currentKeys);
                }
                catch (Exception)
                {
                }
            }

            foreach (var evt in batch)
                yield return evt;

            try
            {
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void RecordHost(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname))
            return;

        lock (_knownHostnames)
        {
            if (_knownHostnames.Count < 8192)
                _knownHostnames.Add(hostname);
        }
    }

    private static async Task<string?> FetchDefaultClashConnectionsAsync(CancellationToken ct)
    {
        try
        {
            using var api = new ClashApi();
            return await api.ReadConnectionsJsonAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Разбирает JSON ответа <c>GET /connections</c> Clash API <c>sing-box</c>.</summary>
    internal static IReadOnlyList<(string Id, ConnectionEvent Event)> ParseClashConnectionsJson(
        string json,
        bool skipLoopback = true,
        DateTimeOffset? now = null)
    {
        var list = new List<(string, ConnectionEvent)>();
        if (string.IsNullOrWhiteSpace(json))
            return list;

        var fallbackTime = now ?? DateTimeOffset.Now;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("connections", out var connections)
                || connections.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var item in connections.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(id))
                    continue;

                if (!item.TryGetProperty("metadata", out var meta) || meta.ValueKind != JsonValueKind.Object)
                    continue;

                var network = ReadString(meta, "network");
                var protocol = network?.ToLowerInvariant() switch
                {
                    "tcp" => ProtocolKind.Tcp,
                    "udp" => ProtocolKind.Udp,
                    "icmp" => ProtocolKind.Icmp,
                    "icmpv6" => ProtocolKind.IcmpV6,
                    _ => ProtocolKind.Unknown,
                };

                var srcIp = TryParseIp(ReadString(meta, "sourceIP"));
                var dstIp = TryParseIp(ReadString(meta, "destinationIP"));
                ushort srcPort = TryParsePort(meta, "sourcePort");
                ushort dstPort = TryParsePort(meta, "destinationPort");

                var host = ReadString(meta, "host")?.Trim().TrimEnd('.');
                if (string.IsNullOrWhiteSpace(host))
                    host = null;

                bool isLoopback = dstIp is not null && IPAddress.IsLoopback(dstIp);
                if (skipLoopback && isLoopback)
                    continue;

                var exePath = ReadString(meta, "processPath");
                if (string.IsNullOrWhiteSpace(exePath))
                    exePath = ReadString(meta, "process");

                var startText = ReadString(item, "start");
                var timestamp = DateTimeOffset.TryParse(startText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                    ? parsed.ToLocalTime()
                    : fallbackTime;

                var evt = new ConnectionEvent
                {
                    Timestamp = timestamp,
                    Protocol = protocol,
                    LocalAddress = srcIp,
                    LocalPort = srcPort,
                    RemoteAddress = dstIp,
                    RemotePort = dstPort,
                    Hostname = host,
                    ExecutablePath = string.IsNullOrWhiteSpace(exePath) ? null : exePath,
                    Direction = ConnectionDirection.Outbound,
                    IsLoopback = isLoopback,
                    Verdict = ObservedVerdict.Allowed,
                };

                list.Add((id, evt));
            }
        }
        catch (JsonException)
        {
        }

        return list;
    }

    private static IReadOnlyList<ConnectionEvent> ReadProcNetSnapshot(bool skipLoopback)
    {
        var rows = new List<LinuxProcNetRow>();

        TryReadProcFile("/proc/net/tcp", ipv6: false, rows);
        TryReadProcFile("/proc/net/tcp6", ipv6: true, rows);

        if (rows.Count == 0)
            return [];

        var inodeToPid = MapSocketInodesToPids();
        var now = DateTimeOffset.Now;
        var result = new List<ConnectionEvent>(rows.Count);

        foreach (var row in rows)
        {
            if (row.State != ProcTcpEstablished || row.RemotePort == 0)
                continue;

            var remote = row.RemoteAddress.IsIPv4MappedToIPv6
                ? row.RemoteAddress.MapToIPv4()
                : row.RemoteAddress;

            if (remote.Equals(IPAddress.Any) || remote.Equals(IPAddress.IPv6Any))
                continue;

            bool isLoopback = IPAddress.IsLoopback(remote);
            if (skipLoopback && isLoopback)
                continue;

            int? pid = row.Inode > 0 && inodeToPid.TryGetValue(row.Inode, out int foundPid) ? foundPid : null;
            string? exe = pid is { } p ? ProcessSnapshot.TryGetExecutablePath(p) : null;

            result.Add(new ConnectionEvent
            {
                Timestamp = now,
                Protocol = ProtocolKind.Tcp,
                LocalAddress = row.LocalAddress.IsIPv4MappedToIPv6 ? row.LocalAddress.MapToIPv4() : row.LocalAddress,
                LocalPort = row.LocalPort,
                RemoteAddress = remote,
                RemotePort = row.RemotePort,
                ProcessId = pid,
                ExecutablePath = exe,
                Direction = ConnectionDirection.Outbound,
                IsLoopback = isLoopback,
                Verdict = ObservedVerdict.Allowed,
            });
        }

        return result;
    }

    private static void TryReadProcFile(string path, bool ipv6, List<LinuxProcNetRow> target)
    {
        try
        {
            if (!File.Exists(path))
                return;

            var content = File.ReadAllText(path);
            target.AddRange(ParseProcNetTcp(content, ipv6));
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Разбирает таблицу <c>/proc/net/tcp</c> (IPv4) или <c>/proc/net/tcp6</c> (IPv6).</summary>
    internal static IReadOnlyList<LinuxProcNetRow> ParseProcNetTcp(string content, bool ipv6)
    {
        var result = new List<LinuxProcNetRow>();
        if (string.IsNullOrWhiteSpace(content))
            return result;

        var lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 1; i < lines.Length; i++)
        {
            var cols = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 10)
                continue;

            if (!TryParseProcEndpoint(cols[1], ipv6, out var localIp, out ushort localPort))
                continue;

            if (!TryParseProcEndpoint(cols[2], ipv6, out var remoteIp, out ushort remotePort))
                continue;

            if (!int.TryParse(cols[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int state))
                continue;

            long.TryParse(cols[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out long inode);
            result.Add(new LinuxProcNetRow(localIp, localPort, remoteIp, remotePort, state, inode));
        }

        return result;
    }

    private static bool TryParseProcEndpoint(string token, bool ipv6, out IPAddress address, out ushort port)
    {
        address = IPAddress.None;
        port = 0;

        int colon = token.IndexOf(':');
        if (colon <= 0 || colon >= token.Length - 1)
            return false;

        var ipHex = token[..colon];
        var portHex = token[(colon + 1)..];

        if (!ushort.TryParse(portHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out port))
            return false;

        if (!ipv6)
        {
            if (ipHex.Length != 8 || !uint.TryParse(ipHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint raw))
                return false;

            // В /proc/net/tcp на little-endian x86_64 адрес записан как uint32 в сетевом порядке байт.
            address = new IPAddress(raw);
            return true;
        }

        if (ipHex.Length != 32)
            return false;

        Span<byte> bytes = stackalloc byte[16];
        for (int word = 0; word < 4; word++)
        {
            var slice = ipHex.AsSpan(word * 8, 8);
            if (!uint.TryParse(slice, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint w))
                return false;

            int offset = word * 4;
            bytes[offset] = (byte)(w & 0xFF);
            bytes[offset + 1] = (byte)((w >> 8) & 0xFF);
            bytes[offset + 2] = (byte)((w >> 16) & 0xFF);
            bytes[offset + 3] = (byte)((w >> 24) & 0xFF);
        }

        address = new IPAddress(bytes);
        return true;
    }

    private static Dictionary<long, int> MapSocketInodesToPids()
    {
        var map = new Dictionary<long, int>();
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/proc"))
            return map;

        try
        {
            foreach (var procDir in Directory.EnumerateDirectories("/proc"))
            {
                var name = Path.GetFileName(procDir);
                if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
                    continue;

                var fdDir = Path.Combine(procDir, "fd");
                IEnumerable<string> fds;
                try { fds = Directory.EnumerateFiles(fdDir); }
                catch (Exception) { continue; }

                foreach (var fd in fds)
                {
                    try
                    {
                        var target = File.ResolveLinkTarget(fd, returnFinalTarget: false)?.Name;
                        if (target is null
                            || !target.StartsWith("socket:[", StringComparison.Ordinal)
                            || !target.EndsWith(']'))
                        {
                            continue;
                        }

                        var inodeSpan = target.AsSpan(8, target.Length - 9);
                        if (long.TryParse(inodeSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out long inode) && inode > 0)
                            map.TryAdd(inode, pid);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }
        catch (Exception)
        {
        }

        return map;
    }

    private static string? ReadString(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var value))
            return null;

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static ushort TryParsePort(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var value))
            return 0;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt16(out ushort num))
            return num;

        if (value.ValueKind == JsonValueKind.String
            && ushort.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort parsed))
        {
            return parsed;
        }

        return 0;
    }

    private static IPAddress? TryParseIp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        return IPAddress.TryParse(text.Trim(), out var ip) ? ip : null;
    }
}

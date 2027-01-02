using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NetZapret.Zapret.Orchestra;

/// <summary>Сводка файла российских сетей (<c>lists/ipset-ru-white.txt</c>).</summary>
public sealed record OrchestraHomeSummary(
    bool Found,
    string Path,
    int IPv4Count,
    int IPv6Count,
    string Updated,
    IReadOnlyList<(string Label, int Count)> Sources);

/// <summary>Результат проверки адреса или домена на принадлежность к российским сетям.</summary>
public sealed record OrchestraHomeCheckResult(string Address, bool IsHome);

/// <summary>
/// Быстрый поиск принадлежности IPv4/IPv6 к сетям российских сервисов (<c>lists/ipset-ru-white.txt</c>,
/// аналог <c>home_networks.py</c> в Zapret GUI). Используется сторожем провайдера, пробой закрытых
/// адресов и инструментом проверки на вкладке настроек оркестратора.
/// </summary>
public sealed class OrchestraHomeNetworks
{
    public const string DefaultFileName = "ipset-ru-white.txt";

    private readonly uint[] _v4Starts;
    private readonly uint[] _v4Ends;
    private readonly UInt128[] _v6Starts;
    private readonly UInt128[] _v6Ends;

    public static OrchestraHomeNetworks Empty { get; } = new([], [], [], []);

    private OrchestraHomeNetworks(uint[] v4Starts, uint[] v4Ends, UInt128[] v6Starts, UInt128[] v6Ends)
    {
        _v4Starts = v4Starts;
        _v4Ends = v4Ends;
        _v6Starts = v6Starts;
        _v6Ends = v6Ends;
    }

    public int IPv4RangeCount => _v4Starts.Length;
    public int IPv6RangeCount => _v6Starts.Length;
    public bool IsEmpty => _v4Starts.Length == 0 && _v6Starts.Length == 0;

    /// <summary>Находит актуальный файл российских сетей (<c>ipset-ru-white.txt</c> с откатом на <c>nz-ipset-ru.txt</c>/<c>ipset-ru.txt</c>).</summary>
    public static string? ResolvePath(string? zapretRoot = null)
    {
        var root = zapretRoot ?? ZapretPaths.Discover()?.Root;
        if (!string.IsNullOrWhiteSpace(root))
        {
            foreach (var name in new[] { DefaultFileName, "nz-ipset-ru.txt", "ipset-ru.txt" })
            {
                var full = Path.Combine(root, "lists", name);
                if (File.Exists(full))
                    return full;
            }
        }

        // Резервный поиск в vendor/config (для тестов и работы без engines/zapret).
        var fallbackVendor = Path.GetFullPath(Path.Combine("vendor", "zapret-gui", "lists", DefaultFileName));
        if (File.Exists(fallbackVendor))
            return fallbackVendor;

        var fallbackConfig = Path.GetFullPath(Path.Combine("config", "lists", "ipset-ru.txt"));
        return File.Exists(fallbackConfig) ? fallbackConfig : null;
    }

    /// <summary>Читает метаданные и число подсетей из файла без построения индекса.</summary>
    public static OrchestraHomeSummary ReadSummary(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new OrchestraHomeSummary(false, path ?? string.Empty, 0, 0, string.Empty, []);

        int v4 = 0, v6 = 0;
        var updated = string.Empty;
        var sources = new List<(string Label, int Count)>();

        try
        {
            foreach (var raw in File.ReadLines(path, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0)
                    continue;

                if (line.StartsWith("# updated:", StringComparison.OrdinalIgnoreCase))
                {
                    updated = line[10..].Trim();
                }
                else if (line.StartsWith("# source:", StringComparison.OrdinalIgnoreCase))
                {
                    var body = line[9..].Trim();
                    var sep = body.LastIndexOf(':');
                    if (sep > 0 && int.TryParse(body[(sep + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int cnt))
                        sources.Add((body[..sep].Trim(), cnt));
                    else
                        sources.Add((body, 0));
                }
                else if (!line.StartsWith('#'))
                {
                    if (line.Contains(':')) v6++;
                    else v4++;
                }
            }
        }
        catch (IOException)
        {
            return new OrchestraHomeSummary(false, path, 0, 0, string.Empty, []);
        }

        return new OrchestraHomeSummary(true, path, v4, v6, updated, sources);
    }

    /// <summary>Загружает CIDR-список в объединённые отсортированные интервалы с поиском O(log N).</summary>
    public static OrchestraHomeNetworks Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return Empty;

        try
        {
            return ParseLines(File.ReadLines(path, Encoding.UTF8));
        }
        catch (IOException)
        {
            return Empty;
        }
    }

    /// <summary>Разбирает CIDR/IP-строки в индексированное множество (публично для тестов).</summary>
    public static OrchestraHomeNetworks ParseLines(IEnumerable<string> lines)
    {
        var v4 = new List<(uint Start, uint End)>();
        var v6 = new List<(UInt128 Start, UInt128 End)>();

        foreach (var raw in lines)
        {
            var comment = raw.IndexOf('#');
            var line = (comment >= 0 ? raw[..comment] : raw).Trim();
            if (line.Length == 0)
                continue;

            if (TryParseNetwork(line, out var v4Range, out var v6Range))
            {
                if (v4Range is { } r4)
                    v4.Add(r4);
                else if (v6Range is { } r6)
                    v6.Add(r6);
            }
        }

        var (s4, e4) = MergeV4(v4);
        var (s6, e6) = MergeV6(v6);
        return new OrchestraHomeNetworks(s4, e4, s6, e6);
    }

    /// <summary>Проверяет, входит ли IP-адрес (строкой) в российские сети.</summary>
    public bool Contains(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return false;

        var clean = address.Trim().Trim('[', ']');
        return IPAddress.TryParse(clean, out var ip) && Contains(ip);
    }

    /// <summary>Проверяет, входит ли <see cref="IPAddress"/> в российские сети.</summary>
    public bool Contains(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (_v4Starts.Length == 0)
                return false;

            var value = ToUInt32(ip);
            int idx = UpperBound(_v4Starts, value) - 1;
            return idx >= 0 && value <= _v4Ends[idx];
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (_v6Starts.Length == 0)
                return false;

            var value = ToUInt128(ip);
            int idx = UpperBound(_v6Starts, value) - 1;
            return idx >= 0 && value <= _v6Ends[idx];
        }

        return false;
    }

    /// <summary>Проверяет IP-адрес или доменное имя (с разрешением через системный DNS).</summary>
    public async Task<IReadOnlyList<OrchestraHomeCheckResult>> CheckAsync(
        string? query,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var clean = query.Trim().ToLowerInvariant();
        if (clean.StartsWith("https://", StringComparison.Ordinal))
            clean = clean[8..];
        else if (clean.StartsWith("http://", StringComparison.Ordinal))
            clean = clean[7..];

        var slash = clean.IndexOf('/');
        if (slash >= 0)
            clean = clean[..slash];

        clean = clean.Trim();
        if (clean.Length == 0)
            return [];

        var trimmedIp = clean.Trim('[', ']');
        if (IPAddress.TryParse(trimmedIp, out var literalIp))
            return [new OrchestraHomeCheckResult(literalIp.ToString(), Contains(literalIp))];

        // Убираем необязательный порт для домена (site.ru:443).
        var colon = clean.IndexOf(':');
        if (colon > 0)
            clean = clean[..colon];

        try
        {
            var ips = resolver is not null
                ? await resolver(clean, ct).ConfigureAwait(false)
                : await Dns.GetHostAddressesAsync(clean, ct).ConfigureAwait(false);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<OrchestraHomeCheckResult>(ips.Length);

            foreach (var ip in ips)
            {
                var normalized = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
                var text = normalized.ToString();
                if (seen.Add(text))
                    list.Add(new OrchestraHomeCheckResult(text, Contains(normalized)));
            }

            return list;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return [];
        }
    }

    private static bool TryParseNetwork(string text, out (uint Start, uint End)? v4, out (UInt128 Start, UInt128 End)? v6)
    {
        v4 = null;
        v6 = null;

        int slash = text.IndexOf('/');
        string addrPart = slash >= 0 ? text[..slash] : text;
        if (!IPAddress.TryParse(addrPart, out var ip))
            return false;

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            int prefix = 32;
            if (slash >= 0 && (!int.TryParse(text[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out prefix) || prefix < 0 || prefix > 32))
                return false;

            uint raw = ToUInt32(ip);
            uint mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
            uint start = raw & mask;
            uint end = start | ~mask;
            v4 = (start, end);
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            int prefix = 128;
            if (slash >= 0 && (!int.TryParse(text[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out prefix) || prefix < 0 || prefix > 128))
                return false;

            UInt128 raw = ToUInt128(ip);
            UInt128 mask = prefix == 0 ? UInt128.Zero : UInt128.MaxValue << (128 - prefix);
            UInt128 start = raw & mask;
            UInt128 end = start | ~mask;
            v6 = (start, end);
            return true;
        }

        return false;
    }

    private static (uint[] Starts, uint[] Ends) MergeV4(List<(uint Start, uint End)> ranges)
    {
        if (ranges.Count == 0)
            return ([], []);

        ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(uint Start, uint End)>(ranges.Count);

        foreach (var (lo, hi) in ranges)
        {
            if (merged.Count > 0 && (merged[^1].End == uint.MaxValue || lo <= merged[^1].End + 1))
            {
                if (hi > merged[^1].End)
                    merged[^1] = (merged[^1].Start, hi);
            }
            else
            {
                merged.Add((lo, hi));
            }
        }

        var starts = new uint[merged.Count];
        var ends = new uint[merged.Count];
        for (int i = 0; i < merged.Count; i++)
        {
            starts[i] = merged[i].Start;
            ends[i] = merged[i].End;
        }
        return (starts, ends);
    }

    private static (UInt128[] Starts, UInt128[] Ends) MergeV6(List<(UInt128 Start, UInt128 End)> ranges)
    {
        if (ranges.Count == 0)
            return ([], []);

        ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(UInt128 Start, UInt128 End)>(ranges.Count);

        foreach (var (lo, hi) in ranges)
        {
            if (merged.Count > 0 && (merged[^1].End == UInt128.MaxValue || lo <= merged[^1].End + 1))
            {
                if (hi > merged[^1].End)
                    merged[^1] = (merged[^1].Start, hi);
            }
            else
            {
                merged.Add((lo, hi));
            }
        }

        var starts = new UInt128[merged.Count];
        var ends = new UInt128[merged.Count];
        for (int i = 0; i < merged.Count; i++)
        {
            starts[i] = merged[i].Start;
            ends[i] = merged[i].End;
        }
        return (starts, ends);
    }

    private static uint ToUInt32(IPAddress ip)
    {
        Span<byte> buf = stackalloc byte[4];
        ip.TryWriteBytes(buf, out _);
        return BinaryPrimitives.ReadUInt32BigEndian(buf);
    }

    private static UInt128 ToUInt128(IPAddress ip)
    {
        Span<byte> buf = stackalloc byte[16];
        ip.TryWriteBytes(buf, out _);
        return BinaryPrimitives.ReadUInt128BigEndian(buf);
    }

    private static int UpperBound<T>(T[] sorted, T value) where T : IComparable<T>
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (sorted[mid].CompareTo(value) <= 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }
}

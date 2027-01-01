using System.Globalization;
using System.Net;
using NetZapret.Core.Services;

namespace NetZapret.Zapret;

/// <summary>Секция пресета, которая берёт соединение к адресу ещё на SYN, и часть «Маршрутов» с её списком.</summary>
/// <param name="Section">Имя секции (<c>--name</c>).</param>
/// <param name="List">Файл списка адресов, в котором нашёлся адрес.</param>
/// <param name="Service">Сервис части с тем же списком; <c>null</c> — в «Маршрутах» такой части нет.</param>
/// <param name="Part">Часть «Маршрутов» с тем же списком.</param>
public sealed record SynSection(string Section, string List, string? Service, ServicePart? Part);

/// <summary>
/// Какая секция пресета забирает соединение к адресу до того, как в нём появится имя.
/// </summary>
/// <remarks>
/// <para>
/// Обсуждение №52: у двоих «Сайт не открывается?» на все имена Discord ответил
/// «порт 443 закрыт» и посоветовал VPN, а порт закрывала наша же секция
/// «discord.com (IP fallback)» — её подделка SYN (<c>send</c> + <c>syndata</c>)
/// по <c>ipset-discord</c> глушила TCP к 162.159.x. Пробный winws2 без пресета
/// тот же discord.com открывал.
/// </para>
/// <para>
/// На SYN имени нет, поэтому его берут только секции по адресам: секция со
/// списком имён без имени не совпадает, щит «напрямую» — тоже. winws2 отдаёт
/// пакет первому совпавшему профилю, значит ответ — первая по порядку секция,
/// у которой адрес в списке, порт в <c>--filter-tcp</c> и нет фильтра по
/// протоколу (<c>--filter-l7</c> на SYN не известен). Секция <c>pass</c> первой —
/// соединение берёт она и десинк не трогает: ответ «никакая».
/// </para>
/// </remarks>
public static class SynSections
{
    private const int MaxFileCacheEntries = 64;
    private const int MaxInlineCacheEntries = 128;

    private sealed class CachedFileOwners(DateTime writeTimeUtc, long length, AddressOwners owners, long lastUsed)
    {
        public DateTime WriteTimeUtc { get; } = writeTimeUtc;
        public long Length { get; } = length;
        public AddressOwners Owners { get; } = owners;
        public long LastUsed = lastUsed;
    }

    private sealed class CachedInlineOwners(AddressOwners owners, long lastUsed)
    {
        public AddressOwners Owners { get; } = owners;
        public long LastUsed = lastUsed;
    }

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, CachedFileOwners> FileOwnersCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, CachedInlineOwners> InlineOwnersCache = new(StringComparer.OrdinalIgnoreCase);
    private static long _cacheClock;

    internal static int CachedFileCount
    {
        get { lock (CacheLock) return FileOwnersCache.Count; }
    }

    internal static int CachedInlineCount
    {
        get { lock (CacheLock) return InlineOwnersCache.Count; }
    }

    internal static void ClearCache()
    {
        lock (CacheLock)
        {
            FileOwnersCache.Clear();
            InlineOwnersCache.Clear();
        }
    }

    private static AddressOwners OwnersForFile(string list, string? zapretRoot)
    {
        var path = ResolveListPath(list, zapretRoot);
        if (path is null)
            return AddressOwners.None;

        FileInfo info;
        try
        {
            info = new FileInfo(path);
            info.Refresh();
            if (!info.Exists)
                return AddressOwners.None;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AddressOwners.None;
        }

        var full = info.FullName;
        var writeUtc = info.LastWriteTimeUtc;
        var length = info.Length;

        lock (CacheLock)
        {
            if (FileOwnersCache.TryGetValue(full, out var hit)
                && hit.WriteTimeUtc == writeUtc
                && hit.Length == length)
            {
                hit.LastUsed = ++_cacheClock;
                return hit.Owners;
            }
        }

        var ranges = AddressListReader.Expand([full], null, out _);
        var built = ranges.Count == 0 ? AddressOwners.None : AddressOwners.From(("list", ranges.ToArray()));

        // Как в HostListReader и AddressListReader: только что записанный файл (< 2 с)
        // не кэшируем, чтобы быстрая перезапись той же длины в тот же штамп не отдала старые сети.
        if (DateTime.UtcNow - writeUtc > TimeSpan.FromSeconds(2))
        {
            lock (CacheLock)
            {
                if (FileOwnersCache.Count >= MaxFileCacheEntries && !FileOwnersCache.ContainsKey(full))
                {
                    string? oldest = null;
                    long oldestTick = long.MaxValue;
                    foreach (var (key, entry) in FileOwnersCache)
                    {
                        if (entry.LastUsed < oldestTick)
                        {
                            oldestTick = entry.LastUsed;
                            oldest = key;
                        }
                    }

                    if (oldest is not null)
                        FileOwnersCache.Remove(oldest);
                }

                FileOwnersCache[full] = new CachedFileOwners(writeUtc, length, built, ++_cacheClock);
            }
        }

        return built;
    }

    private static AddressOwners OwnersForInline(IReadOnlyList<string> items)
    {
        if (items.Count == 0)
            return AddressOwners.None;

        var key = string.Join(',', items);

        lock (CacheLock)
        {
            if (InlineOwnersCache.TryGetValue(key, out var hit))
            {
                hit.LastUsed = ++_cacheClock;
                return hit.Owners;
            }
        }

        // Инлайн-списки (--ipset-ip= / --ipset-exclude-ip=) содержат только IP/CIDR
        // и не зависят от файловой системы или zapretRoot.
        var built = AddressOwners.From(("list", items.ToArray()));

        lock (CacheLock)
        {
            if (InlineOwnersCache.Count >= MaxInlineCacheEntries && !InlineOwnersCache.ContainsKey(key))
            {
                string? oldest = null;
                long oldestTick = long.MaxValue;
                foreach (var (k, entry) in InlineOwnersCache)
                {
                    if (entry.LastUsed < oldestTick)
                    {
                        oldestTick = entry.LastUsed;
                        oldest = k;
                    }
                }

                if (oldest is not null)
                    InlineOwnersCache.Remove(oldest);
            }

            InlineOwnersCache[key] = new CachedInlineOwners(built, ++_cacheClock);
        }

        return built;
    }

    private static string? ResolveListPath(string entry, string? zapretRoot)
    {
        var trimmed = entry.Trim().Trim('"');
        if (trimmed.Length == 0)
            return null;

        try
        {
            if (Path.IsPathRooted(trimmed))
                return File.Exists(trimmed) ? Path.GetFullPath(trimmed) : null;

            var relative = trimmed.Replace('/', Path.DirectorySeparatorChar);

            if (!string.IsNullOrEmpty(zapretRoot))
            {
                var underRoot = Path.Combine(zapretRoot, relative);
                if (File.Exists(underRoot))
                    return Path.GetFullPath(underRoot);
            }

            if (HostListReader.ResolveAppPath(trimmed) is { } underApp && File.Exists(underApp))
                return Path.GetFullPath(underApp);

            var underCwd = Path.Combine(Directory.GetCurrentDirectory(), relative);
            return File.Exists(underCwd) ? Path.GetFullPath(underCwd) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Первая секция, которая возьмёт SYN к <paramref name="address"/> на <paramref name="port"/>; <c>null</c> — никакая.</summary>
    public static SynSection? Find(ZapretPreset preset, string? zapretRoot, IPAddress address, int port)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        string text = address.ToString();

        foreach (var section in preset.Sections)
        {
            if (section.HostListPaths.Count > 0 || section.InlineDomains.Count > 0)
                continue;

            var inlineIps = section.RawArguments
                .Where(a => a.StartsWith("--ipset-ip=", StringComparison.OrdinalIgnoreCase))
                .SelectMany(a => a["--ipset-ip=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .ToList();

            if (section.IpSetPaths.Count == 0 && inlineIps.Count == 0)
                continue;

            if (!section.CarriesTcp || section.RawArguments.Any(a => a.StartsWith("--filter-l7=", StringComparison.OrdinalIgnoreCase)))
                continue;

            if (section.TcpPorts is { } ports && !PortsInclude(ports, port))
                continue;

            // Исключения --ipset-exclude и --ipset-exclude-ip снимают секцию с адреса.
            if (IsExcluded(section, zapretRoot, text))
                continue;

            foreach (var list in section.IpSetPaths)
            {
                if (OwnersForFile(list, zapretRoot).Of(text) is null)
                    continue;

                if (section.IsPassThrough)
                    return null;

                var (service, part) = PartOf(list);

                return new SynSection(section.Name, Path.GetFileName(list.Replace('\\', '/')), service, part);
            }

            if (inlineIps.Count > 0)
            {
                if (OwnersForInline(inlineIps).Of(text) is not null)
                {
                    if (section.IsPassThrough)
                        return null;

                    return new SynSection(section.Name, "--ipset-ip", null, null);
                }
            }
        }

        return null;
    }

    private static bool IsExcluded(ZapretSection section, string? zapretRoot, string addressText)
    {
        foreach (var arg in section.RawArguments)
        {
            if (arg.StartsWith("--ipset-exclude=", StringComparison.OrdinalIgnoreCase))
            {
                var path = arg["--ipset-exclude=".Length..].Trim().Trim('"');
                if (path.Length == 0)
                    continue;

                if (OwnersForFile(path, zapretRoot).Of(addressText) is not null)
                    return true;
            }
            else if (arg.StartsWith("--ipset-exclude-ip=", StringComparison.OrdinalIgnoreCase))
            {
                var items = arg["--ipset-exclude-ip=".Length..]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (items.Length == 0)
                    continue;

                if (OwnersForInline(items).Of(addressText) is not null)
                    return true;
            }
        }

        return false;
    }

    /// <summary>Часть «Маршрутов» по адресам с тем же файлом списка (наш <c>nz-</c> — тот же).</summary>
    public static (string? Service, ServicePart? Part) PartOf(string list)
    {
        var bare = Bare(list);

        foreach (var service in ServiceCatalog.All)
        {
            foreach (var part in service.Parts.Where(p => p.ByAddress))
            {
                if (Bare(part.List).Equals(bare, StringComparison.OrdinalIgnoreCase))
                    return (service.Name, part);
            }
        }

        return (null, null);
    }

    /// <summary>Входит ли порт в запись <c>--filter-tcp</c> вида <c>80,443-65535</c> (с учётом <c>*</c> и отрицаний <c>~порт</c>).</summary>
    public static bool PortsInclude(string spec, int port)
    {
        if (port is < 1 or > 65535)
            return false;

        bool hasPositive = false;
        bool matchedPositive = false;
        bool hasNegative = false;

        foreach (var raw in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            bool negated = raw.StartsWith('~');
            var token = negated ? raw[1..].Trim() : raw;

            if (token.Length == 0)
                continue;

            bool matches = PortMatchesToken(token, port);

            if (negated)
            {
                hasNegative = true;
                if (matches)
                    return false;
            }
            else
            {
                hasPositive = true;
                if (matches)
                    matchedPositive = true;
            }
        }

        return hasPositive ? matchedPositive : hasNegative;
    }

    private static bool PortMatchesToken(string token, int port)
    {
        if (token == "*")
            return true;

        int dash = token.IndexOf('-');

        if (dash < 0)
            return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int single) && single == port;

        return int.TryParse(token[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out int from)
            && int.TryParse(token[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int to)
            && port >= from && port <= to;
    }

    private static string Bare(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/'));
        return name.StartsWith("nz-", StringComparison.OrdinalIgnoreCase) ? name[3..] : name;
    }
}

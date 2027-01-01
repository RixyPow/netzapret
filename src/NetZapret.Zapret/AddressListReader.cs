using System.Globalization;
using System.Net;

namespace NetZapret.Zapret;

/// <summary>
/// Разворачивает записи секции <c>capture</c> в список префиксов.
/// </summary>
/// <remarks>
/// Запись — либо готовый CIDR, либо путь к файлу списка Zapret. Второе
/// избавляет от копирования сотен диапазонов в свой конфиг и от их
/// устаревания: списки обновляются вместе с Zapret.
/// </remarks>
public static class AddressListReader
{
    private sealed record CachedFile(DateTime WriteTimeUtc, long Length, WeakReference<IReadOnlyList<string>> Cidrs);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedFile> FileCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Разворачивает записи в префиксы.
    /// </summary>
    /// <param name="entries">CIDR либо пути к спискам.</param>
    /// <param name="zapretRoot">Корень Zapret для относительных путей.</param>
    /// <param name="problems">Записи, которые не удалось разобрать.</param>
    public static IReadOnlyList<string> Expand(
        IReadOnlyList<string> entries,
        string? zapretRoot,
        out IReadOnlyList<string> problems)
    {
        // Частый случай — правило ссылается на один файл списка адресов:
        // возвращаем сам закэшированный список, чтобы ConditionalWeakTable
        // в RoutingRule.LoadIpSet переиспользовала уже разобранные IpCidrRange.
        if (entries.Count == 1)
        {
            var single = entries[0].Trim();

            if (single.Length > 0 && NormalizeCidr(single) is null && ResolvePath(single, zapretRoot) is { } singlePath)
            {
                var cached = ReadNormalizedList(singlePath);

                if (cached.Count == 0)
                {
                    problems = [$"{single}: список пуст или не содержит адресов"];
                    return [];
                }

                problems = [];
                return cached;
            }
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failures = new List<string>();

        foreach (var raw in entries)
        {
            var entry = raw.Trim();

            if (entry.Length == 0)
                continue;

            var cidr = NormalizeCidr(entry);

            if (cidr is not null)
            {
                if (seen.Add(cidr))
                    result.Add(cidr);

                continue;
            }

            var path = ResolvePath(entry, zapretRoot);

            if (path is null)
            {
                failures.Add($"{entry}: не CIDR и файл не найден");
                continue;
            }

            int added = 0;

            foreach (var parsed in ReadNormalizedList(path))
            {
                if (seen.Add(parsed))
                {
                    result.Add(parsed);
                    added++;
                }
            }

            if (added == 0)
                failures.Add($"{entry}: список пуст или не содержит адресов");
        }

        problems = failures;
        return result;
    }

    private static IReadOnlyList<string> ReadNormalizedList(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var info = new FileInfo(full);
            info.Refresh();

            if (!info.Exists)
                return [];

            if (FileCache.TryGetValue(full, out var hit)
                && hit.WriteTimeUtc == info.LastWriteTimeUtc
                && hit.Length == info.Length
                && hit.Cidrs.TryGetTarget(out var cached))
            {
                return cached;
            }

            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var line in ReadList(full))
            {
                if (NormalizeCidr(line) is { } parsed && seen.Add(parsed))
                    list.Add(parsed);
            }

            if (FileCache.Count > 256)
                FileCache.Clear();

            // Только что записанный файл не кэшируем (как HostListReader):
            // две быстрые записи подряд могут получить одинаковую отметку времени и длину.
            if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromSeconds(2))
                FileCache[full] = new CachedFile(info.LastWriteTimeUtc, info.Length, new WeakReference<IReadOnlyList<string>>(list));

            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string? ResolvePath(string entry, string? zapretRoot)
    {
        var candidates = new List<string>();

        if (Path.IsPathRooted(entry))
        {
            candidates.Add(entry);
        }
        else
        {
            var relative = entry.Replace('/', Path.DirectorySeparatorChar);

            if (!string.IsNullOrEmpty(zapretRoot))
                candidates.Add(Path.Combine(zapretRoot, relative));

            if (HostListReader.ResolveAppPath(entry) is { } mapped)
                candidates.Add(mapped);

            candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), relative));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static IEnumerable<string> ReadList(string path)
    {
        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();

            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            int comment = line.IndexOf('#');
            if (comment > 0)
                line = line[..comment].Trim();

            if (line.Length > 0)
                yield return line;
        }
    }

    /// <summary>
    /// Приводит запись к виду CIDR; <c>null</c>, если это не адрес.
    /// </summary>
    private static string? NormalizeCidr(string value)
    {
        var text = value.Trim();

        if (text.Length == 0 || text.Contains('%'))
            return null;

        int slash = text.IndexOf('/');
        var addrPart = slash < 0 ? text : text[..slash];

        if (!IPAddress.TryParse(addrPart, out var addr))
            return null;

        // Отсекаем сокращённые IPv4 вроде «42» или «1.2.3» (как в AddressOwners / WinwsOptimizer).
        if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && addrPart.Count(c => c == '.') != 3)
            return null;

        int max = addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;

        if (slash >= 0)
        {
            if (!int.TryParse(text[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int prefix)
                || prefix < 0 || prefix > max)
            {
                return null;
            }

            return $"{addr}/{prefix}";
        }

        // route_address принимает только префиксы, а в списках Zapret
        // встречаются голые адреса.
        return $"{addr}/{max}";
    }
}

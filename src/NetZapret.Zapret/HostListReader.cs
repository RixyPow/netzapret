using NetZapret.Core;

namespace NetZapret.Zapret;

/// <summary>
/// Читает доменные списки Zapret — те же файлы, что получает winws2.
/// </summary>
/// <remarks>
/// <para>
/// Читаются как есть и не копируются: списки собраны проектом Zapret
/// и обновляются вместе с ним, а копия у нас устареет молча.
/// </para>
/// <para>
/// Формат простой: одно имя в строке, пустые строки и начинающиеся с решётки
/// пропускаются. Встречаются записи с ведущей точкой (<c>.example.com</c>) —
/// точка убирается, зоной имя считается и без неё.
/// </para>
/// </remarks>
public static class HostListReader
{
    /// <summary>
    /// Загружает домены из списка.
    /// </summary>
    /// <param name="path">Путь, обычно вида <c>lists/discord-media.txt</c>.</param>
    /// <param name="zapretRoot">Корень установки; относительно него разрешается путь.</param>
    /// <param name="problems">Что не так со списком — пусто, если всё в порядке.</param>
    public static IReadOnlyList<string> Read(
        string path,
        string? zapretRoot,
        out IReadOnlyList<string> problems)
    {
        var found = new List<string>();
        var issues = new List<string>();
        problems = issues;

        var full = Resolve(path, zapretRoot);

        if (full is null)
        {
            issues.Add($"список доменов не найден: {path}");
            return found;
        }

        // Прочитанный и не изменившийся с тех пор файл — тот же список, а не
        // копия: правила, щит, подписи «Маршрутов» и «Наблюдение» читают одни
        // и те же файлы, и реестр блокировок (117 тысяч имён) лежал в окне
        // копией на каждого — замер 15.10: 7 МБ за чтение. С одним экземпляром
        // и множество зон у правил одно (RoutingRule.LoadHostList).
        FileInfo info;
        try
        {
            info = new FileInfo(full);
            info.Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add($"{path}: {ex.Message}");
            return found;
        }

        var key = Path.GetFullPath(full);

        if (Kept.TryGetValue(key, out var kept) && kept.Written == info.LastWriteTimeUtc && kept.Length == info.Length
            && kept.Names.TryGetTarget(out var shared))
        {
            if (shared.Length == 0)
                issues.Add($"{path}: список пуст");

            return shared;
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add($"{path}: {ex.Message}");
            return found;
        }

        var names = Parse(lines);

        if (names.Length == 0)
            issues.Add($"{path}: список пуст");

        // Только что записанный файл не запоминается: две записи подряд могут
        // лечь в одну отметку времени при той же длине, и вторая читалась бы
        // как первая. Свой список, правленный окном, перечитается и так.
        if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromSeconds(2))
        {
            TrimCacheIfNeeded();
            Kept[key] = new KeptList(info.LastWriteTimeUtc, info.Length, new WeakReference<string[]>(names));
        }

        return names;
    }

    private const int MaxKeptEntries = 256;

    private static void TrimCacheIfNeeded()
    {
        if (Kept.Count < MaxKeptEntries)
            return;

        foreach (var entry in Kept)
        {
            if (!entry.Value.Names.TryGetTarget(out _))
                Kept.TryRemove(entry.Key, out _);
        }

        if (Kept.Count >= MaxKeptEntries)
            Kept.Clear();
    }

    /// <summary>
    /// Разбирает строки списка доменов в формате <c>winws2</c>.
    /// </summary>
    /// <remarks>
    /// Пропускает пустые строки и комментарии с <c>#</c> (в том числе в конце
    /// строки), снимает ведущие <c>.</c> и <c>^</c> (точное совпадение без
    /// поддоменов в <c>winws2</c>), а строки с <c>!</c> трактует как локальное
    /// исключение внутри этого списка (с версии <c>zapret2 v1.0.6-49</c>).
    /// </remarks>
    public static string[] Parse(IEnumerable<string> lines)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? excluded = null;

        foreach (var raw in lines)
        {
            var line = raw.Trim();

            int comment = line.IndexOf('#');
            if (comment >= 0)
                line = line[..comment].Trim();

            if (line.Length == 0)
                continue;

            if (line.StartsWith('!'))
            {
                var off = NormalizeDomain(line[1..]);
                if (off.Length > 0)
                    (excluded ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(off);
                continue;
            }

            var domain = NormalizeDomain(line);
            if (domain.Length > 0 && seen.Add(domain))
                candidates.Add(domain);
        }

        if (excluded is null)
            return candidates.ToArray();

        return candidates.Where(d => !excluded.Contains(d)).ToArray();
    }

    private static string NormalizeDomain(string value)
    {
        var cleaned = value.Trim().TrimStart('^', '.').TrimEnd('.');
        if (cleaned.Length == 0)
            return string.Empty;

        // Быстрый путь для ASCII: списки на десятки тысяч строк не трогают IdnMapping.
        foreach (var ch in cleaned)
        {
            if (ch > 127)
                return Core.Rules.DomainInput.ToAsciiPattern(cleaned) ?? string.Empty;
        }

        return cleaned;
    }

    /// <summary>
    /// Прочитанный файл: когда он был записан, сколько весил и что в нём.
    /// </summary>
    /// <remarks>
    /// Список — слабой ссылкой: один на всех, пока он кому-то нужен, и не
    /// держится, когда не нужен никому. Окно в трее с 15.10 закрывается
    /// по-настоящему, и сильная ссылка оставила бы за процессом реестр
    /// блокировок с его множествами (~25 МБ, замер того же дня) навсегда.
    /// </remarks>
    private sealed record KeptList(DateTime Written, long Length, WeakReference<string[]> Names);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, KeptList> Kept =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Разрешает путь: сперва относительно корня Zapret, затем как есть.
    /// </summary>
    /// <remarks>
    /// Пути в правилах пишутся как в пресетах — <c>lists/имя.txt</c>, и это
    /// путь от корня установки. Проверка «как есть» оставлена ради своих
    /// списков, лежащих рядом с конфигом.
    /// </remarks>
    private static string? Resolve(string path, string? zapretRoot)
    {
        if (!string.IsNullOrEmpty(zapretRoot))
        {
            var candidate = Path.Combine(zapretRoot, path);
            if (File.Exists(candidate))
                return candidate;
        }

        if (ResolveAppPath(path) is { } mapped && File.Exists(mapped))
            return mapped;

        return File.Exists(path) ? path : null;
    }

    internal static string? ResolveAppPath(string path)
    {
        if (Path.IsPathRooted(path))
            return null;

        var normalized = path.Replace('\\', '/');

        if (normalized.StartsWith("config/", StringComparison.OrdinalIgnoreCase))
            return AppPaths.ConfigPath(normalized["config/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries));

        if (normalized.StartsWith("runtime/", StringComparison.OrdinalIgnoreCase))
            return AppPaths.RuntimePath(normalized["runtime/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries));

        if (normalized.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
            return AppPaths.ModsPath(normalized["mods/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries));

        return null;
    }
}

using System.Text;
using System.Text.RegularExpressions;

namespace NetZapret.Proxy;

/// <summary>Краткий снимок одного сохранённого отчёта <c>reports\blockcheck-*.txt</c>.</summary>
public sealed record ParsedBlockCheckReport(
    string? Stamp,
    string? Scope,
    IReadOnlyDictionary<string, string> Verdicts,
    string? YoutubeSummary);

/// <summary>Сравнение текущего прогона проверки блокировок с прошлым сохранённым отчётом.</summary>
public sealed record BlockCheckComparison(
    string? PreviousStamp,
    IReadOnlyList<string> Opened,
    IReadOnlyList<string> Broken,
    IReadOnlyList<string> Changed,
    int CommonHosts,
    string? YoutubeDelta)
{
    public bool HasChanges => Opened.Count > 0 || Broken.Count > 0 || Changed.Count > 0 || YoutubeDelta is not null;

    /// <summary>Короткая строка для карточки итога в окне и заголовка в отчёте.</summary>
    public string SummaryLine
    {
        get
        {
            var when = string.IsNullOrWhiteSpace(PreviousStamp) ? string.Empty : $" ({PreviousStamp})";
            if (!HasChanges)
                return $"По сравнению с прошлым прогоном{when}: без изменений по {CommonHosts} общим именам.";

            var parts = new List<string>();
            if (Opened.Count > 0)
                parts.Add($"+{Opened.Count} открылось");
            if (Broken.Count > 0)
                parts.Add($"−{Broken.Count} сломалось");
            if (Changed.Count > 0)
                parts.Add($"{Changed.Count} сменили причину");
            if (YoutubeDelta is not null)
                parts.Add("YouTube изменился");

            return $"По сравнению с прошлым прогоном{when}: {string.Join(", ", parts)}.";
        }
    }

    /// <summary>Подробный список изменений для панели итога и файла отчёта.</summary>
    public string Describe(int maxPerGroup = 12)
    {
        var sb = new StringBuilder();
        sb.AppendLine(SummaryLine);

        AppendGroup(sb, "Открылись:", Opened, maxPerGroup);
        AppendGroup(sb, "Сломались:", Broken, maxPerGroup);
        AppendGroup(sb, "Сменили вердикт:", Changed, maxPerGroup);

        if (YoutubeDelta is not null)
        {
            sb.AppendLine();
            sb.AppendLine("YouTube: " + YoutubeDelta);
        }

        return sb.ToString().TrimEnd();
    }

    private static void AppendGroup(StringBuilder sb, string title, IReadOnlyList<string> items, int max)
    {
        if (items.Count == 0)
            return;

        sb.AppendLine();
        sb.AppendLine(title);
        foreach (var item in items.Take(max))
            sb.AppendLine("  " + item);

        if (items.Count > max)
            sb.AppendLine($"  … и ещё {items.Count - max}");
    }
}

/// <summary>
/// Разбор сохранённых отчётов <c>reports\blockcheck-*.txt</c> и сравнение «было → стало».
/// Позволяет сравнивать пресеты и настройки без ручной сверки 170 строк.
/// </summary>
public static class BlockCheckDiff
{
    private static readonly Regex TableRow = new(
        @"^(?<host>[a-zA-Z0-9._-]+)(?:\s+\[[^\]]+\])?\s+(?<tcp>\S+)\s+(?<tls>\S+)\s+(?<http>\S+)\s+(?<data>\S+)\s+(?<verdict>.+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    /// <summary>Разбирает текст файла <c>blockcheck-*.txt</c>.</summary>
    public static ParsedBlockCheckReport Parse(string text)
    {
        var verdicts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? stamp = null;
        string? scope = null;
        string? youtubeSummary = null;

        bool inTable = false;
        bool inYoutube = false;

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();

            if (stamp is null && line.StartsWith("Проверка блокировок — ", StringComparison.Ordinal))
            {
                stamp = line["Проверка блокировок — ".Length..].Trim();
                continue;
            }

            if (scope is null && line.StartsWith("Охват:", StringComparison.Ordinal))
            {
                scope = line["Охват:".Length..].Trim();
                continue;
            }

            if (line.StartsWith("ИМЯ", StringComparison.Ordinal) && line.Contains("ВЕРДИКТ", StringComparison.Ordinal))
            {
                inTable = true;
                inYoutube = false;
                continue;
            }

            if (line.Equals("ЗАРУБЕЖНЫЕ УЗЛЫ ВИДЕО YOUTUBE", StringComparison.Ordinal))
            {
                inTable = false;
                inYoutube = true;
                continue;
            }

            if (line is "ПОЧЕМУ" or "ЧТО С ЭТИМ ДЕЛАТЬ" or "СРАВНЕНИЕ С ПРОШЛЫМ ПРОГОНОМ" or "DISCORD И TELEGRAM")
            {
                inTable = false;
                inYoutube = false;
                continue;
            }

            if (inTable)
            {
                if (line.Length == 0)
                {
                    if (verdicts.Count > 0)
                        inTable = false;
                    continue;
                }

                if (line.StartsWith("---", StringComparison.Ordinal))
                    continue;

                var m = TableRow.Match(line);
                if (m.Success)
                {
                    var host = m.Groups["host"].Value.Trim();
                    var verdict = m.Groups["verdict"].Value.Trim();
                    if (host.Contains('.') && verdict.Length > 0)
                        verdicts[host] = verdict;
                }
            }
            else if (inYoutube && line.StartsWith("Итог:", StringComparison.Ordinal))
            {
                youtubeSummary = line["Итог:".Length..].Trim();
            }
        }

        return new ParsedBlockCheckReport(stamp, scope, verdicts, youtubeSummary);
    }

    /// <summary>Сравнивает текущий прогон с прошлым отчётом.</summary>
    public static BlockCheckComparison Compare(
        ParsedBlockCheckReport previous,
        IReadOnlyList<TargetReport> current,
        VideoNodesReport? currentVideo = null)
    {
        var opened = new List<string>();
        var broken = new List<string>();
        var changed = new List<string>();
        int common = 0;

        foreach (var item in current)
        {
            if (!previous.Verdicts.TryGetValue(item.Host, out var prevVerdict))
                continue;

            common++;
            var nowVerdict = item.Describe();
            bool prevOpen = IsOpenVerdict(prevVerdict);
            bool nowOpen = item.Opens;

            if (!prevOpen && nowOpen)
                opened.Add($"{item.Host}: было «{prevVerdict}» → доступен");
            else if (prevOpen && !nowOpen)
                broken.Add($"{item.Host}: был доступен → «{nowVerdict}»");
            else if (!prevOpen && !nowOpen && !string.Equals(prevVerdict, nowVerdict, StringComparison.OrdinalIgnoreCase))
                changed.Add($"{item.Host}: «{prevVerdict}» → «{nowVerdict}»");
        }

        string? ytDelta = null;
        var nowYt = currentVideo?.Summary;
        if (!string.IsNullOrWhiteSpace(previous.YoutubeSummary)
            && !string.IsNullOrWhiteSpace(nowYt)
            && !string.Equals(previous.YoutubeSummary, nowYt, StringComparison.OrdinalIgnoreCase))
        {
            ytDelta = $"было «{previous.YoutubeSummary}» → стало «{nowYt}»";
        }

        return new BlockCheckComparison(previous.Stamp, opened, broken, changed, common, ytDelta);
    }

    /// <summary>Находит и читает самый свежий сохранённый отчёт в <paramref name="directory"/> (кроме <paramref name="excludePath"/>).</summary>
    public static ParsedBlockCheckReport? LoadLatest(string directory = "reports", string? excludePath = null)
    {
        try
        {
            var dir = new DirectoryInfo(directory);
            if (!dir.Exists)
                return null;

            string? skip = string.IsNullOrWhiteSpace(excludePath) ? null : Path.GetFullPath(excludePath);
            var latest = dir.GetFiles("blockcheck-*.txt")
                .Where(f => skip is null || !string.Equals(f.FullName, skip, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();

            if (latest is null)
                return null;

            return Parse(File.ReadAllText(latest.FullName, Encoding.UTF8));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsOpenVerdict(string verdict) =>
        verdict.StartsWith("доступен", StringComparison.OrdinalIgnoreCase)
        || verdict.StartsWith("открывается", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Сравнивает парный A/B-прогон «без обхода (порты пробы) → с обходом» по одним и тем же целям.
    /// </summary>
    public static AbComparison CompareAb(
        IReadOnlyList<TargetReport> withoutBypass,
        IReadOnlyList<TargetReport> withBypass)
    {
        var beforeByHost = new Dictionary<string, TargetReport>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in withoutBypass)
            beforeByHost.TryAdd(item.Host, item);

        var openedByBypass = new List<string>();
        var brokenByBypass = new List<string>();
        var stillClosed = new List<string>();
        var openBoth = new List<string>();
        var changed = new List<string>();
        int total = 0;

        foreach (var after in withBypass)
        {
            if (!beforeByHost.TryGetValue(after.Host, out var before))
                continue;

            // Пропускаем маркеры без A-записи и не-HTTPS узлы, если они не открылись ни там, ни там.
            if (!before.Opens && !after.Opens
                && before.Kind is BlockKind.NoAddress or BlockKind.NotHttps or BlockKind.Handshake
                && after.Kind is BlockKind.NoAddress or BlockKind.NotHttps or BlockKind.Handshake)
            {
                continue;
            }

            total++;
            var beforeText = before.Describe();
            var afterText = after.Describe();
            var ipNote = FormatAbIps(before, after);

            if (!before.Opens && after.Opens)
            {
                openedByBypass.Add($"{after.Host}{ipNote}: «{beforeText}» → {afterText}");
            }
            else if (before.Opens && !after.Opens)
            {
                brokenByBypass.Add($"{after.Host}{ipNote}: {beforeText} → «{afterText}»");
            }
            else if (before.Opens && after.Opens)
            {
                openBoth.Add(after.Host);
            }
            else
            {
                stillClosed.Add($"{after.Host}{ipNote}: «{beforeText}» → «{afterText}»");
                if (!string.Equals(beforeText, afterText, StringComparison.OrdinalIgnoreCase))
                    changed.Add($"{after.Host}{ipNote}: «{beforeText}» → «{afterText}»");
            }
        }

        return new AbComparison(
            OpenedByBypass: openedByBypass,
            BrokenByBypass: brokenByBypass,
            StillClosed: stillClosed,
            OpenBoth: openBoth,
            Changed: changed,
            Total: total);
    }

    private static string FormatAbIps(TargetReport before, TargetReport after)
    {
        var bIp = before.Answered ?? before.Addresses.FirstOrDefault();
        var aIp = after.Tunnelled ? "VPN" : (after.Answered ?? after.Addresses.FirstOrDefault());

        if (string.IsNullOrWhiteSpace(bIp) && string.IsNullOrWhiteSpace(aIp))
            return string.Empty;

        if (string.Equals(bIp, aIp, StringComparison.OrdinalIgnoreCase))
            return $" ({bIp})";

        return $" ({bIp ?? "—"} → {aIp ?? "—"})";
    }
}

/// <summary>Итог парного A/B-прогона «без обхода → с обходом».</summary>
public sealed record AbComparison(
    IReadOnlyList<string> OpenedByBypass,
    IReadOnlyList<string> BrokenByBypass,
    IReadOnlyList<string> StillClosed,
    IReadOnlyList<string> OpenBoth,
    IReadOnlyList<string> Changed,
    int Total)
{
    public int ClosedWithoutBypass => OpenedByBypass.Count + StillClosed.Count;

    public string SummaryLine
    {
        get
        {
            if (Total == 0)
                return "A/B-сравнение: нет общих проверяемых целей.";

            var parts = new List<string>
            {
                $"без обхода закрыто {ClosedWithoutBypass}",
                $"с обходом открылось {OpenedByBypass.Count}",
            };

            if (BrokenByBypass.Count > 0)
                parts.Add($"сломалось обходом {BrokenByBypass.Count}");

            if (StillClosed.Count > 0)
                parts.Add($"осталось закрыто {StillClosed.Count}");

            return $"A/B ({Total} имён): {string.Join(", ", parts)} (открыты в обоих: {OpenBoth.Count}).";
        }
    }

    public string Describe(int maxPerGroup = 15)
    {
        var sb = new StringBuilder();
        sb.AppendLine(SummaryLine);

        AppendGroup(sb, "Открылись с обходом:", OpenedByBypass, maxPerGroup);
        AppendGroup(sb, "Сломались с обходом (мешает секция/маршрут):", BrokenByBypass, maxPerGroup);
        AppendGroup(sb, "Остались закрыты:", StillClosed, maxPerGroup);

        return sb.ToString().TrimEnd();
    }

    private static void AppendGroup(StringBuilder sb, string title, IReadOnlyList<string> items, int max)
    {
        if (items.Count == 0)
            return;

        sb.AppendLine();
        sb.AppendLine(title);
        foreach (var item in items.Take(max))
            sb.AppendLine("  " + item);

        if (items.Count > max)
            sb.AppendLine($"  … и ещё {items.Count - max}");
    }
}

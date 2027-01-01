using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using NetZapret.Core;

namespace NetZapret.Zapret;

/// <summary>
/// Файловый список, оставшийся на диске после <see cref="WinwsOptimizer.Apply"/>, и причина,
/// почему его не перенесли в память (для <c>supervisor.log</c> и <c>winws2-optimizer.txt</c>).
/// </summary>
public sealed record WinwsRemainingFile(string Flag, string Path, string Reason, long? SizeBytes);

/// <summary>
/// Группа чистых доменных профилей, объединённых оптимизатором в один профиль.
/// </summary>
public sealed record WinwsMergedGroup(string Name, int MergedCount, int DomainCount);

/// <summary>
/// Итоги оптимизации командной строки <c>winws2.exe</c> (<see cref="WinwsOptimizer.Apply"/>).
/// </summary>
public sealed record WinwsOptimizationSummary
{
    public int ProfilesBefore { get; init; }
    public int ProfilesAfter { get; init; }
    public int FileListsBefore { get; init; }
    public int FileListsAfter { get; init; }
    public int InlinedLists { get; init; }
    public int RemovedBlobs { get; init; }
    public int StrippedScaleRamps { get; init; }
    public int PrunedShadowedProfiles { get; init; }
    public int PrunedShadowedDomains { get; init; }
    public bool AddedConntrackTimeouts { get; init; }
    public bool ConntrackDisabled { get; init; }
    public bool ConntrackAlreadySet { get; init; }
    public bool SkippedOrchestrator { get; init; }
    public bool SkippedTemplatesOrSkip { get; init; }
    public int CommandLineLengthBefore { get; init; }
    public int CommandLineLengthAfter { get; init; }
    public int MaxCommandLineLength { get; init; } = WinwsOptimizer.DefaultMaxCommandLineLength;
    public int ElapsedMs { get; init; }
    public IReadOnlyList<WinwsRemainingFile> RemainingFiles { get; init; } = [];
    public IReadOnlyList<WinwsMergedGroup> MergedGroups { get; init; } = [];

    /// <summary>Были ли внесены хоть какие-то изменения в строку запуска.</summary>
    public bool Changed =>
        ProfilesAfter != ProfilesBefore
        || InlinedLists > 0
        || RemovedBlobs > 0
        || StrippedScaleRamps > 0
        || PrunedShadowedProfiles > 0
        || PrunedShadowedDomains > 0
        || AddedConntrackTimeouts;

    /// <summary>Краткая строка для журнала супервизора.</summary>
    public string FormatLogLine()
    {
        var parts = new List<string>();

        if (ProfilesAfter != ProfilesBefore)
            parts.Add($"профилей {ProfilesBefore} → {ProfilesAfter}");

        if (FileListsAfter != FileListsBefore)
            parts.Add($"файлов списков {FileListsBefore} → {FileListsAfter}");

        if (RemovedBlobs > 0)
            parts.Add($"лишних образцов −{RemovedBlobs}");

        if (StrippedScaleRamps > 0)
            parts.Add($"лишних ramp −{StrippedScaleRamps}");

        if (PrunedShadowedDomains > 0)
            parts.Add($"перекрытых доменов −{PrunedShadowedDomains}");

        if (AddedConntrackTimeouts)
            parts.Add($"ctrack {WinwsOptimizer.DefaultConntrackTimeouts}");

        parts.Add($"строка {CommandLineLengthBefore} → {CommandLineLengthAfter} знаков");
        parts.Add($"{ElapsedMs} мс");
        return "Оптимизация winws2: " + string.Join(", ", parts) + ".";
    }

    /// <summary>
    /// Компактный перечень файлов списков, оставшихся на диске, с причиной по каждому —
    /// для журнала супервизора. Пусто, если файлов не осталось.
    /// </summary>
    public string FormatRemainingFilesLine()
    {
        if (RemainingFiles.Count == 0)
            return string.Empty;

        var items = RemainingFiles.Select(f =>
            f.SizeBytes is { } bytes
                ? $"{f.Path} [{f.Reason}, {FormatSize(bytes)}]"
                : $"{f.Path} [{f.Reason}]");

        return $"Оптимизация winws2 — оставшиеся файлы ({RemainingFiles.Count}): {string.Join(", ", items)}.";
    }

    internal static string FormatSize(long bytes) =>
        bytes >= 1024
            ? $"{Math.Max(1, (bytes + 512) / 1024)} КБ"
            : $"{bytes} Б";
}

/// <summary>
/// Оптимизирует собранную командную строку <c>winws2.exe</c> без изменения файлов пресетов.
/// </summary>
/// <remarks>
/// <para>
/// Замер 12.12.2026 на <c>Universal V14</c> (<c>winws2 v1.0.8-128-g43b95e9-native</c>):
/// 90,6 % процессорного времени однопоточного <c>winws2</c> приходилось на ядро Windows,
/// а регулярные 1,7–2,5-секундные залипания (100 % ядра, шипы пинга Discord 1000–2700 мс
/// при 0 % потерь) коррелировали с 28–57 тысячами <c>OtherOps/с</c> (~184 на пакет).
/// Причина — сочетание двух свойств движка <c>zapret2</c>:
/// </para>
/// <list type="number">
/// <item>
/// При каждом поиске профиля (<c>dp_find</c>) <c>winws2</c> вызывает
/// <c>file_mod_signature()</c> (<c>CreateFileW</c> + <c>GetFileInformationByHandleEx</c>)
/// для каждого файлового <c>--hostlist=</c> и <c>--ipset=</c> подходящих профилей без
/// ограничения частоты и ещё до проверки наличия имени хоста. В <c>Universal V14</c> один
/// проход на TCP:443 делал 72 таких системных вызова (~224 <c>OtherOps</c>).
/// </item>
/// <item>
/// В <c>conntrack</c> запись TCP создаётся только по <c>SYN</c>/<c>SYN-ACK</c>, а таймаут
/// простоя <c>ESTABLISHED</c> по умолчанию — 300 с (<c>CTRACK_T_EST</c>). Долгоживущие
/// TCP-соединения (Chrome, Discord, Spotify, WebSocket), пережившие 5 мин тишины или
/// открытые до перезапуска <c>winws2</c>, остаются без записи в <c>conntrack</c> и
/// вызывают <c>dp_find</c> на каждом исходящем пакете.
/// </item>
/// </list>
/// <para>
/// В коде <c>bol-van/zapret2</c> (<c>hostlist.c:129</c>, <c>ipset.c:141</c>,
/// <c>nfqws.c:2655</c>) встроенные списки <c>--hostlist-domains=</c> и <c>--ipset-ip=</c>
/// хранятся в тех же структурах (<c>uthash</c> с раскрытием поддоменов и <c>kavl</c>),
/// но имеют <c>filename == NULL</c> и не делают ни одного вызова <c>stat()</c>.
/// </para>
/// <para>
/// Запускается финальным проходом после <see cref="WinwsCommandLine.Build"/>,
/// <see cref="FakeChoice.Apply"/> и хуков модов, чтобы не ломать поиск секций по имени,
/// выбор подделок и обратную совместимость пресетов.
/// </para>
/// </remarks>
public static class WinwsOptimizer
{
    /// <summary>
    /// Таймауты <c>conntrack</c> (<c>SYN:ESTABLISHED:FIN:UDP</c>, в секундах):
    /// 12 часов для установленных TCP-соединений вместо штатных 5 минут и 5 минут для UDP.
    /// Закрытые по <c>FIN</c>/<c>RST</c> соединения по-прежнему удаляются через 60 с.
    /// </summary>
    public const string DefaultConntrackTimeouts = "60:43200:60:300";

    /// <summary>
    /// Безопасный потолок длины командной строки Windows (лимит <c>CreateProcessW</c> — 32 767 знаков;
    /// с учётом запаса <see cref="ExecutablePathReserve"/> остаётся ~2 КБ запаса даже на длинных путях).
    /// </summary>
    public const int DefaultMaxCommandLineLength = 30_800;

    /// <summary>
    /// Потолок длины аргументов при запуске <c>winws2.exe</c> через <c>WinwsService</c>, который
    /// автоматически переключается на файл ответов <c>@runtime\winws2-launch.args</c> свыше 31 000 знаков.
    /// Проверено 25.12.2026 на <c>winws2 v1.0.9-136-g6f1382e-native</c>: <c>@file</c> принимает десятки
    /// мегабайт; 256 КБ хватает, чтобы перенести в память все статические списки &lt;=64 КБ во всех пресетах
    /// (включая <c>Default v1</c> с 70 файлами) и убрать оставшиеся системные вызовы <c>stat()</c> на пакетах.
    /// </summary>
    public const int ResponseFileMaxCommandLineLength = 256_000;

    /// <summary>
    /// Максимальный размер одного файла списка, который вообще рассматривается для переноса
    /// в память (<c>--hostlist-domains=</c> / <c>--ipset-ip=</c>): отсекает гигантские списки
    /// вроде <c>russia-blacklist.txt</c> (1,7 МБ) и <c>ipset-amazon.txt</c> (125 КБ) без чтения.
    /// </summary>
    private const long MaxCandidateFileBytes = 64 * 1024;

    /// <summary>Путь файла диагностического отчёта оптимизатора (попадает в архив отчёта).</summary>
    public static string DefaultReportPath => AppPaths.RuntimePath("winws2-optimizer.txt");

    /// <summary>Запас под путь к исполняемому файлу <c>winws2.exe</c> в оценке длины строки.</summary>
    private const int ExecutablePathReserve = 512;

    private static readonly string[] GlobalPrefixes =
    [
        "--blob=",
        "--lua-init=",
        "--lua-gc=",
        "--wf-",
        "--ipcache-",
        "--ctrack-",
        "--debug",
        "--writable",
        "--ssid-filter",
        "--nlm-filter",
        "--nlm-list",
        "--applist=",
        "--payload-disable",
        "--reasm-disable",
        "--server",
        "--comment",
        "--intercept",
        "--interpreter",
        "--daemon",
        "--chdir",
        "--pidfile",
        "--hostlist-auto-debug",
        "--version",
        "--dry-run",
    ];

    private static readonly string[] AlwaysDynamicFileNames =
    [
        "desync-exclude.txt",
        "desync-keep.txt",
    ];

    private static readonly string[] DynamicOrchestratorMarkers =
    [
        "strategies.lua",
        "combined-detector.lua",
        "strategy-lock-manager.lua",
    ];

    /// <summary>
    /// Оптимизирует список аргументов <c>winws2.exe</c> на месте.
    /// </summary>
    /// <param name="arguments">Готовая строка запуска (после Build, FakeChoice и хуков модов).</param>
    /// <param name="zapretRoot">Рабочий каталог <c>winws2</c> — от него считаются относительные пути списков.</param>
    /// <param name="dynamicFiles">
    /// Файлы, которые могут меняться на лету и обязаны оставаться файловыми (живой щит
    /// <c>desync-exclude.txt</c> / <c>desync-keep.txt</c>).
    /// </param>
    /// <param name="maxCommandLineLength">Потолок длины командной строки для жадного инлайна списков.</param>
    public static WinwsOptimizationSummary Apply(
        List<string> arguments,
        string? zapretRoot,
        IEnumerable<string>? dynamicFiles = null,
        int maxCommandLineLength = DefaultMaxCommandLineLength)
    {
        if (arguments.Count == 0)
            return new WinwsOptimizationSummary { MaxCommandLineLength = maxCommandLineLength };

        var sw = Stopwatch.StartNew();

        // Режим конфиг-файла (@file / $file) не разбираем.
        if (arguments.Count == 1 && (arguments[0].StartsWith('@') || arguments[0].StartsWith('$')))
        {
            int singleLen = EstimateCommandLineLength(arguments);
            return new WinwsOptimizationSummary
            {
                CommandLineLengthBefore = singleLen,
                CommandLineLengthAfter = singleLen,
                MaxCommandLineLength = maxCommandLineLength,
                ElapsedMs = (int)sw.ElapsedMilliseconds,
            };
        }

        int lengthBefore = EstimateCommandLineLength(arguments);
        int fileListsBefore = CountFileLists(arguments);

        // 1. Убираем лишний nz_first2:ramp с непересекающихся адресных/не-443 TCP-секций.
        //    StripRedundant не меняет число профилей, поэтому Split достаточно вызвать один раз.
        int strippedRamps = ScaleRamp.StripRedundant(arguments, zapretRoot);

        // 2. Разбираем строку на глобальные ключи и профили.
        var (globals, profiles, emptyHead) = Split(arguments);
        int profilesBefore = profiles.Count;

        // 3. Продлеваем таймаут ESTABLISHED в conntrack, если он не выключен и не задан явно.
        bool conntrackDisabled = globals.Any(a =>
            a.Equals("--ctrack-disable", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--ctrack-disable=1", StringComparison.OrdinalIgnoreCase));
        bool conntrackAlreadySet = !conntrackDisabled
            && globals.Any(a => a.StartsWith("--ctrack-timeouts=", StringComparison.OrdinalIgnoreCase));
        bool addedTimeouts = EnsureConntrackTimeouts(globals);

        // 4. Вырезаем неиспользуемые --blob= (если пресет не использует динамический оркестратор).
        bool hasOrchestrator = HasDynamicOrchestrator(globals, profiles);
        int removedBlobs = StripUnusedBlobs(globals, profiles);

        // 5. Нормализуем дублирующиеся диапазоны портов (--filter-tcp=80,443-65535,443 → 80,443-65535),
        //    чтобы одинаковые профили могли слиться.
        NormalizeProfilePorts(profiles);

        // Собираем множество динамических файлов, которые нельзя переносить в память.
        var protectedPaths = BuildProtectedPaths(dynamicFiles, profiles, zapretRoot);

        bool hasTemplatesOrSkip = profiles.Any(p => p.Any(a =>
            a.Equals("--skip", StringComparison.OrdinalIgnoreCase)
            || a.StartsWith("--template", StringComparison.OrdinalIgnoreCase)
            || a.StartsWith("--import=", StringComparison.OrdinalIgnoreCase)));

        int inlinedLists = 0;
        int prunedShadowedProfiles = 0;
        int prunedShadowedDomains = 0;
        var mergedGroups = new List<WinwsMergedGroup>();

        // Кэш чтения файлов списков на один запуск Apply: один и тот же файл списка
        // проверяется на этапе отсева перекрытых доменов, слияния профилей, при инлайне и в остатке.
        var fileCache = new StaticFileCache();

        // 5б. Убираем из нижних чистых доменных профилей домены, уже полностью перекрытые
        //     безусловным верхним доменным профилем того же транспорта с надмножеством портов/L3/L7
        //     (например, дубли секций пресета ниже пользовательских профилей «Выбрано»).
        //     Если в нижнем профиле не осталось ни одного домена — убираем мёртвый профиль целиком.
        if (!hasTemplatesOrSkip && !hasOrchestrator && !string.IsNullOrWhiteSpace(zapretRoot))
            inlinedLists += PruneShadowedDomains(globals, profiles, emptyHead, zapretRoot, protectedPaths, maxCommandLineLength, fileCache, out prunedShadowedProfiles, out prunedShadowedDomains);

        // 6. Слияние однотипных чистых доменных профилей (с сохранением приоритета first-match).
        //    При динамическом оркестраторе (circular/shadow_probe) профили не сливаем: их состояние
        //    привязано к экземпляру профиля.
        if (!hasTemplatesOrSkip && !hasOrchestrator && !string.IsNullOrWhiteSpace(zapretRoot))
            inlinedLists += CoalescePureDomainProfiles(globals, profiles, emptyHead, zapretRoot, protectedPaths, maxCommandLineLength, mergedGroups, fileCache);

        // 7. Жадный инлайн оставшихся статических --hostlist= / --ipset= / --ipset-exclude=
        //    в пределах безопасного бюджета длины командной строки Windows.
        var budgetSkippedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(zapretRoot))
            inlinedLists += InlineRemainingStaticLists(globals, profiles, emptyHead, zapretRoot, protectedPaths, maxCommandLineLength, budgetSkippedPaths, fileCache);

        // 8. Склеиваем несколько однотипных встроенных списков внутри одного профиля.
        CompactInlineLists(profiles);

        // Собираем обратно.
        var rebuilt = Join(globals, profiles, emptyHead);
        arguments.Clear();
        arguments.AddRange(rebuilt);

        int lengthAfter = EstimateCommandLineLength(arguments);
        int fileListsAfter = CountFileLists(arguments);
        var remaining = CollectRemainingFiles(arguments, zapretRoot, protectedPaths, budgetSkippedPaths, fileCache);
        sw.Stop();

        return new WinwsOptimizationSummary
        {
            ProfilesBefore = profilesBefore,
            ProfilesAfter = profiles.Count,
            FileListsBefore = fileListsBefore,
            FileListsAfter = fileListsAfter,
            InlinedLists = inlinedLists,
            RemovedBlobs = removedBlobs,
            StrippedScaleRamps = strippedRamps,
            PrunedShadowedProfiles = prunedShadowedProfiles,
            PrunedShadowedDomains = prunedShadowedDomains,
            AddedConntrackTimeouts = addedTimeouts,
            ConntrackDisabled = conntrackDisabled,
            ConntrackAlreadySet = conntrackAlreadySet,
            SkippedOrchestrator = hasOrchestrator,
            SkippedTemplatesOrSkip = hasTemplatesOrSkip,
            CommandLineLengthBefore = lengthBefore,
            CommandLineLengthAfter = lengthAfter,
            MaxCommandLineLength = maxCommandLineLength,
            ElapsedMs = (int)sw.ElapsedMilliseconds,
            RemainingFiles = remaining,
            MergedGroups = mergedGroups,
        };
    }

    /// <summary>
    /// Форматирует подробный отчёт работы оптимизатора (<c>runtime/winws2-optimizer.txt</c>)
    /// для включения в архив отчёта пользователя (без секретов и личных путей).
    /// </summary>
    public static string FormatReport(
        string presetName,
        bool enabled,
        WinwsOptimizationSummary? summary,
        string? error = null,
        DateTime? when = null)
    {
        var stamp = when ?? DateTime.Now;
        var sb = new StringBuilder();
        sb.AppendLine($"Пресет: {presetName}");
        sb.AppendLine($"Собран: {stamp:dd.MM.yyyy HH:mm:ss}");

        if (!enabled)
        {
            sb.AppendLine("Состояние: выключена в настройках");
            return sb.ToString();
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            sb.AppendLine("Состояние: ошибка оптимизатора (запущено без оптимизации)");
            sb.AppendLine($"Ошибка: {error}");
            return sb.ToString();
        }

        if (summary is null)
        {
            sb.AppendLine("Состояние: не запускалась");
            return sb.ToString();
        }

        sb.AppendLine($"Состояние: включена ({summary.ElapsedMs} мс)");
        sb.AppendLine($"Профили: {summary.ProfilesBefore} → {summary.ProfilesAfter} (слито {Math.Max(0, summary.ProfilesBefore - summary.ProfilesAfter)})");
        sb.AppendLine($"Файлы списков: {summary.FileListsBefore} → {summary.FileListsAfter} (перенесено в память: {summary.InlinedLists})");

        sb.AppendLine(summary.SkippedOrchestrator
            ? "Неиспользуемые образцы (--blob): не трогались (динамический оркестратор)"
            : $"Неиспользуемые образцы (--blob): −{summary.RemovedBlobs}");

        sb.AppendLine($"Лишние nz_first2:ramp: −{summary.StrippedScaleRamps}");

        if (summary.PrunedShadowedDomains > 0 || summary.PrunedShadowedProfiles > 0)
            sb.AppendLine($"Перекрытые домены в нижних профилях: −{summary.PrunedShadowedDomains} (убрано пустых профилей: {summary.PrunedShadowedProfiles})");

        sb.AppendLine(summary.AddedConntrackTimeouts
            ? $"Conntrack: добавлен --ctrack-timeouts={DefaultConntrackTimeouts}"
            : summary.ConntrackDisabled
                ? "Conntrack: выключен в пресете (--ctrack-disable)"
                : summary.ConntrackAlreadySet
                    ? "Conntrack: таймауты уже заданы в пресете"
                    : "Conntrack: без изменений");

        if (summary.MaxCommandLineLength <= 32_767)
        {
            int headroom = 32_767 - summary.CommandLineLengthAfter;
            sb.AppendLine(
                $"Длина командной строки: {summary.CommandLineLengthBefore} → {summary.CommandLineLengthAfter} знаков " +
                $"(потолок {summary.MaxCommandLineLength}, лимит Windows 32767, запас {headroom})");
        }
        else
        {
            var mode = summary.CommandLineLengthAfter > 31_000
                ? "запуск через @winws2-launch.args"
                : "прямая строка <=31000";
            sb.AppendLine(
                $"Длина командной строки: {summary.CommandLineLengthBefore} → {summary.CommandLineLengthAfter} знаков " +
                $"(потолок {summary.MaxCommandLineLength}, {mode})");
        }

        if (summary.SkippedTemplatesOrSkip)
            sb.AppendLine("Примечание: слияние профилей пропущено из-за --skip/--template/--import.");

        sb.AppendLine();
        sb.AppendLine($"Оставшиеся файловые списки ({summary.RemainingFiles.Count}):");

        if (summary.RemainingFiles.Count == 0)
        {
            sb.AppendLine("  нет");
        }
        else
        {
            foreach (var f in summary.RemainingFiles)
            {
                var size = f.SizeBytes is { } b ? $" ({WinwsOptimizationSummary.FormatSize(b)})" : string.Empty;
                sb.AppendLine($"  {f.Flag}{f.Path} — {f.Reason}{size}");
            }
        }

        if (summary.MergedGroups.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Слитые доменные группы ({summary.MergedGroups.Count}):");

            foreach (var g in summary.MergedGroups)
                sb.AppendLine($"  {g.Name} — профилей: {g.MergedCount}, доменов: {g.DomainCount}");
        }

        return sb.ToString();
    }

    /// <summary>Сохраняет <c>runtime/winws2-optimizer.txt</c>; ошибка записи не мешает запуску.</summary>
    public static void WriteReport(
        string presetName,
        bool enabled,
        WinwsOptimizationSummary? summary,
        string? error = null,
        string? path = null)
    {
        try
        {
            NetZapret.Core.AtomicFile.WriteAllText(
                path ?? DefaultReportPath,
                FormatReport(presetName, enabled, summary, error));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Короткая однострочная выжимка из текста <c>winws2-optimizer.txt</c> для <c>summary.txt</c>.
    /// </summary>
    public static string? SummarizeReportText(string? reportText)
    {
        if (string.IsNullOrWhiteSpace(reportText))
            return null;

        string? state = null;
        string? profiles = null;
        string? files = null;
        string? length = null;
        string? error = null;

        foreach (var raw in reportText.Split('\n'))
        {
            var line = raw.Trim();

            if (line.StartsWith("Состояние:", StringComparison.Ordinal))
                state = line["Состояние:".Length..].Trim();
            else if (line.StartsWith("Профили:", StringComparison.Ordinal))
                profiles = line["Профили:".Length..].Trim();
            else if (line.StartsWith("Файлы списков:", StringComparison.Ordinal))
                files = line["Файлы списков:".Length..].Trim();
            else if (line.StartsWith("Длина командной строки:", StringComparison.Ordinal))
                length = line["Длина командной строки:".Length..].Trim();
            else if (line.StartsWith("Ошибка:", StringComparison.Ordinal))
                error = line["Ошибка:".Length..].Trim();
        }

        if (state is null)
            return null;

        if (!string.IsNullOrWhiteSpace(error))
            return $"{state} — {error}";

        var parts = new List<string> { state };

        if (profiles is not null)
            parts.Add($"профили {profiles}");
        if (files is not null)
            parts.Add($"файлы {files}");
        if (length is not null)
        {
            int paren = length.IndexOf('(');
            parts.Add("строка " + (paren > 0 ? length[..paren].Trim() : length));
        }

        return string.Join("; ", parts);
    }

    /// <summary>
    /// Оценивает длину командной строки <c>CreateProcessW</c> (в знаках) с учётом кавычек,
    /// пробелов и запаса под путь к <c>winws2.exe</c>.
    /// </summary>
    public static int EstimateCommandLineLength(IReadOnlyList<string> arguments)
    {
        int total = ExecutablePathReserve;

        foreach (var arg in arguments)
        {
            total += 1 + QuotedLength(arg);
        }

        return total;
    }

    private static int QuotedLength(string arg)
    {
        if (arg.Length == 0)
            return 2;

        bool needsQuotes = false;
        int extra = 0;
        int backslashes = 0;

        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];

            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c is ' ' or '\t' or '\n' or '\v')
            {
                needsQuotes = true;
            }
            else if (c == '"')
            {
                needsQuotes = true;
                // В правилах CommandLineToArgvW все '\' непосредственно перед '"' удваиваются, плюс '\' перед самой кавычкой.
                extra += backslashes + 1;
            }

            backslashes = 0;
        }

        if (!needsQuotes)
            return arg.Length;

        return arg.Length + 2 + extra + backslashes;
    }

    private static int CountFileLists(IReadOnlyList<string> arguments)
    {
        int count = 0;

        foreach (var arg in arguments)
        {
            if (arg.StartsWith("--hostlist=", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--hostlist-exclude=", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--hostlist-auto=", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--ipset=", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--ipset-exclude=", StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }

        return count;
    }

    private static (List<string> Globals, List<List<string>> Profiles, bool EmptyHead) Split(IReadOnlyList<string> arguments)
    {
        var globals = new List<string>();
        var profiles = new List<List<string>>();
        var firstProfile = new List<string>();
        bool seenNew = false;
        List<string>? current = null;

        foreach (var arg in arguments)
        {
            if (arg.Equals("--new", StringComparison.OrdinalIgnoreCase))
            {
                if (!seenNew)
                {
                    seenNew = true;

                    if (firstProfile.Count > 0)
                        profiles.Add(firstProfile);
                }

                current = [];
                profiles.Add(current);
                continue;
            }

            if (!seenNew)
            {
                if (IsGlobalKey(arg))
                    globals.Add(arg);
                else
                    firstProfile.Add(arg);
            }
            else
            {
                current!.Add(arg);
            }
        }

        bool emptyHead = false;

        if (!seenNew)
        {
            if (firstProfile.Count > 0)
                profiles.Add(firstProfile);
        }
        else if (firstProfile.Count == 0)
        {
            emptyHead = true;
        }

        return (globals, profiles, emptyHead);
    }

    private static List<string> Join(List<string> globals, List<List<string>> profiles, bool emptyHead)
    {
        var result = new List<string>(globals.Count + profiles.Sum(p => p.Count + 1));
        result.AddRange(globals);

        for (int i = 0; i < profiles.Count; i++)
        {
            if (i > 0 || emptyHead)
                result.Add("--new");

            result.AddRange(profiles[i]);
        }

        return result;
    }

    internal static bool IsGlobalKey(string arg) =>
        GlobalPrefixes.Any(prefix => arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool EnsureConntrackTimeouts(List<string> globals)
    {
        bool disabled = globals.Any(a =>
            a.Equals("--ctrack-disable", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--ctrack-disable=1", StringComparison.OrdinalIgnoreCase));

        if (disabled)
            return false;

        if (globals.Any(a => a.StartsWith("--ctrack-timeouts=", StringComparison.OrdinalIgnoreCase)))
            return false;

        // Ставим рядом с --ctrack-disable=0, если он есть, иначе в конец глобальных ключей.
        int idx = globals.FindIndex(a => a.StartsWith("--ctrack-disable", StringComparison.OrdinalIgnoreCase));
        var flag = $"--ctrack-timeouts={DefaultConntrackTimeouts}";

        if (idx >= 0)
            globals.Insert(idx + 1, flag);
        else
            globals.Add(flag);

        return true;
    }

    private static int StripUnusedBlobs(List<string> globals, List<List<string>> profiles)
    {
        if (HasDynamicOrchestrator(globals, profiles))
            return 0;

        // Тексты, которые могут ссылаться на имена блобов: все аргументы профилей
        // (кроме --name=), а также встроенный Lua-код (--lua-init= без @).
        var searchTexts = new List<string>();

        foreach (var g in globals)
        {
            if (g.StartsWith("--lua-init=", StringComparison.OrdinalIgnoreCase)
                && !g["--lua-init=".Length..].TrimStart().StartsWith('@'))
            {
                searchTexts.Add(g["--lua-init=".Length..]);
            }
        }

        foreach (var profile in profiles)
        {
            foreach (var arg in profile)
            {
                if (!arg.StartsWith("--name=", StringComparison.OrdinalIgnoreCase))
                    searchTexts.Add(arg);
            }
        }

        int removed = 0;

        for (int i = globals.Count - 1; i >= 0; i--)
        {
            var g = globals[i];

            if (!g.StartsWith("--blob=", StringComparison.OrdinalIgnoreCase))
                continue;

            var spec = g["--blob=".Length..];
            int colon = spec.IndexOf(':');

            if (colon <= 0)
                continue;

            var name = spec[..colon].Trim();

            if (name.Length == 0)
                continue;

            if (!searchTexts.Any(t => ContainsIdentifier(t, name)))
            {
                globals.RemoveAt(i);
                removed++;
            }
        }

        return removed;
    }

    private static bool HasDynamicOrchestrator(List<string> globals, List<List<string>> profiles)
    {
        foreach (var g in globals)
        {
            if (g.StartsWith("--lua-init=", StringComparison.OrdinalIgnoreCase)
                && DynamicOrchestratorMarkers.Any(m => g.Contains(m, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        foreach (var profile in profiles)
        {
            foreach (var arg in profile)
            {
                if (!arg.StartsWith("--lua-desync=", StringComparison.OrdinalIgnoreCase))
                    continue;

                var body = arg["--lua-desync=".Length..];

                if (body.StartsWith("circular", StringComparison.OrdinalIgnoreCase)
                    || body.StartsWith("shadow_probe", StringComparison.OrdinalIgnoreCase)
                    || body.StartsWith("orchestra", StringComparison.OrdinalIgnoreCase)
                    || body.Contains(":strategy=", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ContainsIdentifier(string text, string identifier)
    {
        int start = 0;

        while (true)
        {
            int idx = text.IndexOf(identifier, start, StringComparison.Ordinal);

            if (idx < 0)
                return false;

            bool leftOk = idx == 0 || !IsIdentChar(text[idx - 1]);
            int end = idx + identifier.Length;
            bool rightOk = end == text.Length || !IsIdentChar(text[end]);

            if (leftOk && rightOk)
                return true;

            start = idx + 1;
        }
    }

    private static bool IsIdentChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c == '_';

    private static void NormalizeProfilePorts(List<List<string>> profiles)
    {
        foreach (var profile in profiles)
        {
            for (int i = 0; i < profile.Count; i++)
            {
                var arg = profile[i];

                if (arg.StartsWith("--filter-tcp=", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryNormalizePortSpec(arg["--filter-tcp=".Length..], out var normalized))
                        profile[i] = "--filter-tcp=" + normalized;
                }
                else if (arg.StartsWith("--filter-udp=", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryNormalizePortSpec(arg["--filter-udp=".Length..], out var normalized))
                        profile[i] = "--filter-udp=" + normalized;
                }
            }
        }
    }

    /// <summary>
    /// Убирает дублирующиеся и вложенные положительные диапазоны портов
    /// (например, <c>80,443-65535,443</c> → <c>80,443-65535</c>).
    /// Выражения с <c>*</c> и <c>~</c> оставляет нетронутыми.
    /// </summary>
    private static bool TryNormalizePortSpec(string spec, out string normalized)
    {
        normalized = spec;

        if (string.IsNullOrWhiteSpace(spec) || spec.Contains('*') || spec.Contains('~'))
            return false;

        var parts = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ranges = new List<(int First, int Last)>(parts.Length);

        foreach (var part in parts)
        {
            var bounds = part.Split('-');

            if (bounds.Length == 1
                && int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out int one)
                && one is >= 1 and <= 65535)
            {
                ranges.Add((one, one));
            }
            else if (bounds.Length == 2
                && int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out int low)
                && int.TryParse(bounds[1], NumberStyles.None, CultureInfo.InvariantCulture, out int high)
                && low is >= 1 and <= 65535
                && high is >= 1 and <= 65535
                && low <= high)
            {
                ranges.Add((low, high));
            }
            else
            {
                return false;
            }
        }

        if (ranges.Count <= 1)
            return false;

        ranges.Sort((a, b) => a.First != b.First ? a.First.CompareTo(b.First) : a.Last.CompareTo(b.Last));

        var merged = new List<(int First, int Last)>(ranges.Count);

        foreach (var range in ranges)
        {
            // Сливаем только перекрывающиеся/вложенные диапазоны, не склеивая соседние
            // отдельные порты вроде 80,81, чтобы не менять читаемость списков без нужды.
            if (merged.Count > 0 && range.First <= merged[^1].Last)
            {
                if (range.Last > merged[^1].Last)
                    merged[^1] = (merged[^1].First, range.Last);
            }
            else
            {
                merged.Add(range);
            }
        }

        var result = string.Join(',', merged.Select(r => r.First == r.Last ? $"{r.First}" : $"{r.First}-{r.Last}"));

        if (string.Equals(result, spec, StringComparison.Ordinal))
            return false;

        normalized = result;
        return true;
    }

    private static HashSet<string> BuildProtectedPaths(
        IEnumerable<string>? dynamicFiles,
        List<List<string>> profiles,
        string? zapretRoot)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (dynamicFiles is not null)
        {
            foreach (var path in dynamicFiles)
            {
                if (!string.IsNullOrWhiteSpace(path))
                    set.Add(SafeFullPath(path, zapretRoot));
            }
        }

        // Любой файл, используемый как --hostlist-auto=, обновляется движком на диске.
        foreach (var profile in profiles)
        {
            foreach (var arg in profile)
            {
                if (arg.StartsWith("--hostlist-auto=", StringComparison.OrdinalIgnoreCase))
                {
                    var path = arg["--hostlist-auto=".Length..].Trim().Trim('"');

                    if (path.Length > 0)
                        set.Add(SafeFullPath(path, zapretRoot));
                }
            }
        }

        return set;
    }

    private static bool IsProtectedFile(string fullPath, HashSet<string> protectedPaths)
    {
        if (protectedPaths.Contains(fullPath))
            return true;

        var fileName = Path.GetFileName(fullPath);
        return AlwaysDynamicFileNames.Any(n => string.Equals(fileName, n, StringComparison.OrdinalIgnoreCase));
    }

    private enum TransportKind { TcpOnly, UdpOnly, Other }

    private static TransportKind GetTransportKind(List<string> profile)
    {
        bool hasTcp = profile.Any(a => a.StartsWith("--filter-tcp=", StringComparison.OrdinalIgnoreCase));
        bool hasUdp = profile.Any(a => a.StartsWith("--filter-udp=", StringComparison.OrdinalIgnoreCase));
        bool hasOtherL4 = profile.Any(a =>
            a.StartsWith("--filter-icmp=", StringComparison.OrdinalIgnoreCase)
            || a.StartsWith("--filter-ipp=", StringComparison.OrdinalIgnoreCase)
            || a.StartsWith("--filter-ipproto=", StringComparison.OrdinalIgnoreCase));

        if (hasOtherL4 || (hasTcp && hasUdp))
            return TransportKind.Other;

        if (hasTcp)
            return TransportKind.TcpOnly;

        if (hasUdp)
            return TransportKind.UdpOnly;

        // Чисто голосовые/UDP L7-фильтры (stun, discord, quic, wireguard, dht, dtls, utp_bt)
        // никогда не совпадают с TCP-трафиком и не мешают слиянию TCP-профилей.
        var l7 = profile.FirstOrDefault(a => a.StartsWith("--filter-l7=", StringComparison.OrdinalIgnoreCase));

        if (l7 is not null)
        {
            var protos = l7["--filter-l7=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (protos.Length > 0 && protos.All(IsUdpOnlyL7))
                return TransportKind.UdpOnly;
        }

        return TransportKind.Other;
    }

    private static bool IsUdpOnlyL7(string proto) =>
        proto.Equals("quic", StringComparison.OrdinalIgnoreCase)
        || proto.Equals("stun", StringComparison.OrdinalIgnoreCase)
        || proto.Equals("discord", StringComparison.OrdinalIgnoreCase)
        || proto.Equals("wireguard", StringComparison.OrdinalIgnoreCase)
        || proto.Equals("dht", StringComparison.OrdinalIgnoreCase)
        || proto.Equals("dtls", StringComparison.OrdinalIgnoreCase)
        || proto.Equals("utp_bt", StringComparison.OrdinalIgnoreCase);

    private sealed class ShadowPortFilter
    {
        public bool IsWildcard { get; init; }
        public string Raw { get; init; } = string.Empty;
        public List<(int First, int Last)>? MergedRanges { get; init; }

        public static ShadowPortFilter All { get; } = new() { IsWildcard = true, Raw = "*" };

        public static ShadowPortFilter Parse(string spec)
        {
            var trimmed = spec.Trim();
            if (trimmed == "*")
                return All;

            if (TryParsePositivePortRanges(trimmed, out var ranges))
                return new ShadowPortFilter { Raw = trimmed, MergedRanges = ranges };

            return new ShadowPortFilter { Raw = trimmed };
        }

        public bool Covers(ShadowPortFilter other)
        {
            if (IsWildcard)
                return true;
            if (other.IsWildcard)
                return false;

            if (MergedRanges is not null && other.MergedRanges is not null)
            {
                foreach (var (oFirst, oLast) in other.MergedRanges)
                {
                    bool covered = false;
                    foreach (var (tFirst, tLast) in MergedRanges)
                    {
                        if (tFirst <= oFirst && tLast >= oLast)
                        {
                            covered = true;
                            break;
                        }
                    }

                    if (!covered)
                        return false;
                }

                return true;
            }

            return string.Equals(Raw, other.Raw, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryParsePositivePortRanges(string spec, out List<(int First, int Last)> merged)
        {
            merged = [];
            if (string.IsNullOrWhiteSpace(spec) || spec.Contains('*') || spec.Contains('~'))
                return false;

            var parts = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
                return false;

            var ranges = new List<(int First, int Last)>(parts.Length);
            foreach (var part in parts)
            {
                var bounds = part.Split('-');
                if (bounds.Length == 1
                    && int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out int one)
                    && one is >= 1 and <= 65535)
                {
                    ranges.Add((one, one));
                }
                else if (bounds.Length == 2
                    && int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out int low)
                    && int.TryParse(bounds[1], NumberStyles.None, CultureInfo.InvariantCulture, out int high)
                    && low is >= 1 and <= 65535
                    && high is >= 1 and <= 65535
                    && low <= high)
                {
                    ranges.Add((low, high));
                }
                else
                {
                    return false;
                }
            }

            ranges.Sort((a, b) => a.First != b.First ? a.First.CompareTo(b.First) : a.Last.CompareTo(b.Last));
            foreach (var range in ranges)
            {
                // Сливаем и смежные диапазоны (80,81 -> 80-81), чтобы проверка надмножества была точной.
                if (merged.Count > 0 && range.First <= merged[^1].Last + 1)
                {
                    if (range.Last > merged[^1].Last)
                        merged[^1] = (merged[^1].First, range.Last);
                }
                else
                {
                    merged.Add(range);
                }
            }

            return merged.Count > 0;
        }
    }

    private sealed class ShadowProfileInfo
    {
        public required TransportKind Transport { get; init; }
        public required ShadowPortFilter Ports { get; init; }
        public HashSet<string>? L3 { get; init; }
        public HashSet<string>? L7 { get; init; }
        public required List<string> Domains { get; set; }
        public required HashSet<string> SuffixDomains { get; set; }
        public required HashSet<string> ExactDomains { get; set; }
        public int SourceFileCount { get; init; }
    }

    private static int PruneShadowedDomains(
        List<string> globals,
        List<List<string>> profiles,
        bool emptyHead,
        string zapretRoot,
        HashSet<string> protectedPaths,
        int maxCommandLineLength,
        StaticFileCache fileCache,
        out int prunedProfiles,
        out int prunedDomains)
    {
        prunedProfiles = 0;
        prunedDomains = 0;
        int inlinedFiles = 0;
        int currentLen = EstimateCommandLineLength(Join(globals, profiles, emptyHead));
        var shadowers = new List<ShadowProfileInfo>();
        var keptProfiles = new List<List<string>>(profiles.Count);

        foreach (var profile in profiles)
        {
            var info = AnalyzeForShadowing(profile, zapretRoot, protectedPaths, fileCache);
            if (info is null)
            {
                keptProfiles.Add(profile);
                continue;
            }

            var remaining = new List<string>(info.Domains.Count);
            int removedHere = 0;

            foreach (var domain in info.Domains)
            {
                if (IsCoveredByAnyShadower(domain, info, shadowers))
                    removedHere++;
                else
                    remaining.Add(domain);
            }

            if (removedHere > 0)
            {
                if (remaining.Count == 0)
                {
                    // Все домены профиля полностью перекрыты верхними безусловными профилями:
                    // до него в dp_find() ни один пакет не дойдёт — удаляем мёртвый профиль целиком.
                    currentLen -= ProfileLength(profile) + 1 + QuotedLength("--new");
                    prunedProfiles++;
                    prunedDomains += removedHere;
                    continue;
                }

                var rewritten = RewriteDomainProfile(profile, remaining);
                int delta = ProfileLength(rewritten) - ProfileLength(profile);

                if (delta <= 0 || currentLen + delta <= maxCommandLineLength)
                {
                    profile.Clear();
                    profile.AddRange(rewritten);
                    currentLen += delta;
                    inlinedFiles += info.SourceFileCount;
                    prunedDomains += removedHere;

                    info.Domains = remaining;
                    BuildDomainSets(remaining, out var suffix, out var exact);
                    info.SuffixDomains = suffix;
                    info.ExactDomains = exact;
                }
            }

            keptProfiles.Add(profile);
            shadowers.Add(info);
        }

        if (prunedProfiles > 0)
        {
            profiles.Clear();
            profiles.AddRange(keptProfiles);
        }

        return inlinedFiles;
    }

    private static ShadowProfileInfo? AnalyzeForShadowing(
        List<string> profile,
        string zapretRoot,
        HashSet<string> protectedPaths,
        StaticFileCache fileCache)
    {
        var transport = GetTransportKind(profile);
        if (transport == TransportKind.Other)
            return null;

        ShadowPortFilter? ports = null;
        HashSet<string>? l3 = null;
        HashSet<string>? l7 = null;
        bool hasIncludeHostlist = false;
        var domains = new List<string>();
        int fileCount = 0;

        foreach (var arg in profile)
        {
            if (arg.StartsWith("--name=", StringComparison.OrdinalIgnoreCase))
                continue;

            if (arg.StartsWith("--hostlist-exclude", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--hostlist-auto", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--ipset", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--cookie", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--filter-applist", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--filter-app-status", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--filter-ssid", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--filter-nlm", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (arg.StartsWith("--filter-tcp=", StringComparison.OrdinalIgnoreCase))
            {
                if (transport != TransportKind.TcpOnly || ports is not null)
                    return null;
                ports = ShadowPortFilter.Parse(arg["--filter-tcp=".Length..]);
                continue;
            }

            if (arg.StartsWith("--filter-udp=", StringComparison.OrdinalIgnoreCase))
            {
                if (transport != TransportKind.UdpOnly || ports is not null)
                    return null;
                ports = ShadowPortFilter.Parse(arg["--filter-udp=".Length..]);
                continue;
            }

            if (arg.StartsWith("--filter-l3=", StringComparison.OrdinalIgnoreCase))
            {
                var tokens = ParseFilterTokens(arg["--filter-l3=".Length..]);
                if (tokens is null || l3 is not null)
                    return null;
                l3 = tokens;
                continue;
            }

            if (arg.StartsWith("--filter-l7=", StringComparison.OrdinalIgnoreCase))
            {
                var tokens = ParseFilterTokens(arg["--filter-l7=".Length..]);
                if (tokens is null || l7 is not null)
                    return null;
                l7 = tokens;
                continue;
            }

            // Неизвестный --filter-* может ограничивать срабатывание профиля — не считаем его безусловным.
            if (arg.StartsWith("--filter-", StringComparison.OrdinalIgnoreCase))
                return null;

            if (arg.StartsWith("--hostlist=", StringComparison.OrdinalIgnoreCase))
            {
                hasIncludeHostlist = true;
                var rawPath = arg["--hostlist=".Length..].Trim().Trim('"');
                if (!TryReadStaticHostlist(rawPath, zapretRoot, protectedPaths, allowExemptions: false, fileCache, out var parsed))
                    return null;

                fileCount++;
                domains.AddRange(parsed);
                continue;
            }

            if (arg.StartsWith("--hostlist-domains=", StringComparison.OrdinalIgnoreCase))
            {
                hasIncludeHostlist = true;
                var raw = arg["--hostlist-domains=".Length..];
                foreach (var item in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (item.Contains('!'))
                        return null;
                    domains.Add(item.ToLowerInvariant());
                }

                continue;
            }
        }

        if (!hasIncludeHostlist || domains.Count == 0)
            return null;

        var unique = new List<string>(domains.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in domains)
        {
            if (seen.Add(d))
                unique.Add(d);
        }

        BuildDomainSets(unique, out var suffix, out var exact);
        return new ShadowProfileInfo
        {
            Transport = transport,
            Ports = ports ?? ShadowPortFilter.All,
            L3 = l3,
            L7 = l7,
            Domains = unique,
            SuffixDomains = suffix,
            ExactDomains = exact,
            SourceFileCount = fileCount,
        };
    }

    private static HashSet<string>? ParseFilterTokens(string raw)
    {
        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return null;

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in parts)
            set.Add(p);
        return set;
    }

    private static void BuildDomainSets(List<string> domains, out HashSet<string> suffix, out HashSet<string> exact)
    {
        suffix = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in domains)
        {
            // Для удаления нижнего домена нужно точное знание семантики winws2 (hostlist.c):
            // спецсимволы вроде '*' или ведущей '.' в winws2 не работают как маска поддоменов
            // (в отличие от барьера в Coalesce, где перестраховка безопасна). Такие записи
            // никогда не считаем перекрывающими другие домены.
            bool isExact = d.StartsWith('^');
            var raw = isExact ? d[1..] : d;
            if (!IsPlainHostToken(raw))
                continue;

            var normalized = raw.ToLowerInvariant();
            if (isExact)
                exact.Add(normalized);
            else
                suffix.Add(normalized);
        }
    }

    private static bool IsPlainHostToken(string token)
    {
        if (token.Length == 0 || token[0] == '.' || token[^1] == '.')
            return false;

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
                return false;
            if (c == '.' && i > 0 && token[i - 1] == '.')
                return false;
        }

        return true;
    }

    private static bool IsCoveredByAnyShadower(string domain, ShadowProfileInfo target, List<ShadowProfileInfo> shadowers)
    {
        bool isExact = domain.StartsWith('^');
        var raw = isExact ? domain[1..] : domain;
        if (!IsPlainHostToken(raw))
            return false;

        var bare = raw.ToLowerInvariant();

        foreach (var upper in shadowers)
        {
            if (upper.Transport != target.Transport)
                continue;
            if (!upper.Ports.Covers(target.Ports))
                continue;
            if (!FilterSetCovers(upper.L3, target.L3, isL3: true))
                continue;
            if (!FilterSetCovers(upper.L7, target.L7, isL3: false))
                continue;

            if (IsDomainCovered(bare, isExact, upper.SuffixDomains, upper.ExactDomains))
                return true;
        }

        return false;
    }

    private static bool FilterSetCovers(HashSet<string>? upper, HashSet<string>? lower, bool isL3)
    {
        if (upper is null || upper.Count == 0 || upper.Contains("all"))
            return true;
        if (isL3 && upper.Contains("ipv4") && upper.Contains("ipv6"))
            return true;
        if (lower is null || lower.Count == 0)
            return false;
        return lower.IsSubsetOf(upper);
    }

    private static bool IsDomainCovered(
        string bare,
        bool isExact,
        HashSet<string> upperSuffix,
        HashSet<string> upperExact)
    {
        // Запись без '^' в верхнем профиле покрывает сам домен и все его поддомены
        // (включая точные '^sub.example.com' в нижнем профиле).
        if (upperSuffix.Contains(bare))
            return true;

        int dot = bare.IndexOf('.');
        while (dot >= 0 && dot + 1 < bare.Length)
        {
            if (upperSuffix.Contains(bare[(dot + 1)..]))
                return true;
            dot = bare.IndexOf('.', dot + 1);
        }

        // Точная запись '^example.com' в верхнем профиле покрывает только '^example.com',
        // но не 'example.com' (иначе поддомены '*.example.com' потеряли бы нижний профиль).
        return isExact && upperExact.Contains(bare);
    }

    private static List<string> RewriteDomainProfile(List<string> profile, List<string> remainingDomains)
    {
        var result = new List<string>(profile.Count);
        bool inserted = false;

        foreach (var arg in profile)
        {
            if (arg.StartsWith("--hostlist=", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--hostlist-domains=", StringComparison.OrdinalIgnoreCase))
            {
                if (!inserted)
                {
                    result.Add("--hostlist-domains=" + string.Join(',', remainingDomains));
                    inserted = true;
                }

                continue;
            }

            result.Add(arg);
        }

        return result;
    }

    private sealed class CoalesceEntry
    {
        public required List<string> Profile { get; init; }
        public required TransportKind Transport { get; init; }
        public bool Mergeable { get; set; }
        public string? Signature { get; init; }
        public List<string>? SignatureArgs { get; init; }
        public string Name { get; init; } = string.Empty;
        public int MergedCount { get; set; } = 1;
        public List<string>? Domains { get; init; }
        public HashSet<string>? ExactEntries { get; init; }
        public HashSet<string>? ExactBare { get; init; }
        public int SourceFileCount { get; set; }
        public bool Modified { get; set; }
    }

    private static int CoalescePureDomainProfiles(
        List<string> globals,
        List<List<string>> profiles,
        bool emptyHead,
        string zapretRoot,
        HashSet<string> protectedPaths,
        int maxCommandLineLength,
        List<WinwsMergedGroup> mergedGroups,
        StaticFileCache fileCache)
    {
        var entries = new List<CoalesceEntry>(profiles.Count);
        int currentLen = EstimateCommandLineLength(Join(globals, profiles, emptyHead));
        int inlinedFiles = 0;

        foreach (var profile in profiles)
        {
            var entry = AnalyzeForCoalesce(profile, zapretRoot, protectedPaths, fileCache);

            if (!entry.Mergeable)
            {
                entries.Add(entry);
                continue;
            }

            CoalesceEntry? target = null;

            for (int i = 0; i < entries.Count; i++)
            {
                var candidate = entries[i];

                if (!candidate.Mergeable
                    || candidate.Transport != entry.Transport
                    || !string.Equals(candidate.Signature, entry.Signature, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!HasBarrierBetween(entries, i + 1, entry))
                {
                    target = candidate;
                    break;
                }
            }

            if (target is null)
            {
                entries.Add(entry);
                continue;
            }

            // Оцениваем, не выйдет ли слияние за бюджет командной строки (на практике оно обычно
            // уменьшает строку, так как убирает весь дубль профиля вместе с длинными --lua-desync).
            var newDomains = entry.Domains!.Where(d => !target.ExactEntries!.Contains(d)).ToList();
            var combinedDomains = new List<string>(target.Domains!.Count + newDomains.Count);
            combinedDomains.AddRange(target.Domains);
            combinedDomains.AddRange(newDomains);

            var mergedProfile = BuildMergedDomainProfile(
                target.Name, target.MergedCount + 1, target.SignatureArgs!, combinedDomains);

            int oldCost = ProfileLength(target.Profile) + 1 + QuotedLength("--new") + ProfileLength(entry.Profile);
            int newCost = ProfileLength(mergedProfile);
            int delta = newCost - oldCost;

            if (delta > 0 && currentLen + delta > maxCommandLineLength)
            {
                entries.Add(entry);
                continue;
            }

            // Применяем слияние.
            int filesConsumed = entry.SourceFileCount + (target.Modified ? 0 : target.SourceFileCount);
            inlinedFiles += filesConsumed;

            target.Domains.AddRange(newDomains);

            foreach (var d in newDomains)
            {
                target.ExactEntries!.Add(d);
                target.ExactBare!.Add(BareHost(d));
            }

            target.MergedCount++;
            target.Modified = true;
            target.Profile.Clear();
            target.Profile.AddRange(mergedProfile);
            currentLen += delta;
        }

        profiles.Clear();

        foreach (var entry in entries)
        {
            profiles.Add(entry.Profile);

            if (entry.MergedCount > 1 && entry.Domains is not null)
            {
                var label = string.IsNullOrWhiteSpace(entry.Name)
                    ? $"(без имени) (+{entry.MergedCount - 1})"
                    : $"{entry.Name} (+{entry.MergedCount - 1})";
                mergedGroups.Add(new WinwsMergedGroup(label, entry.MergedCount, entry.Domains.Count));
            }
        }

        return inlinedFiles;
    }

    private static CoalesceEntry AnalyzeForCoalesce(
        List<string> profile,
        string zapretRoot,
        HashSet<string> protectedPaths,
        StaticFileCache fileCache)
    {
        var transport = GetTransportKind(profile);

        if (transport == TransportKind.Other)
            return new CoalesceEntry { Profile = profile, Transport = transport, Mergeable = false };

        bool hasIncludeHostlist = false;
        var domains = new List<string>();
        var sigArgs = new List<string>();
        string name = string.Empty;
        int fileCount = 0;

        foreach (var arg in profile)
        {
            if (arg.StartsWith("--name=", StringComparison.OrdinalIgnoreCase))
            {
                name = arg["--name=".Length..];
                continue;
            }

            if (arg.StartsWith("--hostlist-exclude", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--hostlist-auto", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--ipset", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--cookie", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--filter-applist", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--filter-app-status", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--filter-ssid", StringComparison.OrdinalIgnoreCase))
            {
                return new CoalesceEntry { Profile = profile, Transport = transport, Mergeable = false };
            }

            if (arg.StartsWith("--hostlist=", StringComparison.OrdinalIgnoreCase))
            {
                hasIncludeHostlist = true;
                var rawPath = arg["--hostlist=".Length..].Trim().Trim('"');

                if (!TryReadStaticHostlist(rawPath, zapretRoot, protectedPaths, allowExemptions: false, fileCache, out var parsed))
                    return new CoalesceEntry { Profile = profile, Transport = transport, Mergeable = false };

                fileCount++;
                domains.AddRange(parsed);
                continue;
            }

            if (arg.StartsWith("--hostlist-domains=", StringComparison.OrdinalIgnoreCase))
            {
                hasIncludeHostlist = true;
                var raw = arg["--hostlist-domains=".Length..];

                foreach (var item in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (item.Contains('!'))
                        return new CoalesceEntry { Profile = profile, Transport = transport, Mergeable = false };

                    domains.Add(item.ToLowerInvariant());
                }

                continue;
            }

            sigArgs.Add(arg);
        }

        if (!hasIncludeHostlist || domains.Count == 0)
            return new CoalesceEntry { Profile = profile, Transport = transport, Mergeable = false };

        var unique = new List<string>(domains.Count);
        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bare = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in domains)
        {
            if (exact.Add(d))
            {
                unique.Add(d);
                bare.Add(BareHost(d));
            }
        }

        return new CoalesceEntry
        {
            Profile = profile,
            Transport = transport,
            Mergeable = true,
            Signature = string.Join('\0', sigArgs),
            SignatureArgs = sigArgs,
            Name = name,
            Domains = unique,
            ExactEntries = exact,
            ExactBare = bare,
            SourceFileCount = fileCount,
        };
    }

    private static bool HasBarrierBetween(List<CoalesceEntry> entries, int fromIndex, CoalesceEntry moving)
    {
        for (int i = fromIndex; i < entries.Count; i++)
        {
            var mid = entries[i];

            // Другой транспортный протокол (например, UDP-профиль на пути TCP-профиля) не мешает.
            if (mid.Transport != TransportKind.Other && mid.Transport != moving.Transport)
                continue;

            // Любой не-сливаемый профиль того же протокола (ipset, щит, большой файл) — жёсткий барьер.
            if (!mid.Mergeable)
                return true;

            // Другой доменный профиль — барьер, только если зоны его доменов пересекаются с переносимым.
            if (DomainsOverlap(moving, mid))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Проверяет пересечение двух множеств доменных правил по семантике <c>SearchHostList</c>
    /// в <c>winws2</c> (каждое имя покрывает себя и все поддомены, включая одноуровневые зоны).
    /// </summary>
    private static bool DomainsOverlap(CoalesceEntry left, CoalesceEntry right) =>
        HasSuffixOverlap(left.ExactBare!, right.ExactBare!)
        || HasSuffixOverlap(right.ExactBare!, left.ExactBare!);

    private static bool HasSuffixOverlap(HashSet<string> sources, HashSet<string> targets)
    {
        foreach (var bare in sources)
        {
            if (targets.Contains(bare))
                return true;

            int dot = bare.IndexOf('.');
            while (dot >= 0 && dot + 1 < bare.Length)
            {
                if (targets.Contains(bare[(dot + 1)..]))
                    return true;

                dot = bare.IndexOf('.', dot + 1);
            }
        }

        return false;
    }

    private static string BareHost(string entry) => entry.TrimStart('^', '!', '*', '.').ToLowerInvariant();

    private static List<string> BuildMergedDomainProfile(
        string baseName,
        int mergedCount,
        List<string> signatureArgs,
        List<string> domains)
    {
        var result = new List<string>(signatureArgs.Count + 2);

        if (!string.IsNullOrWhiteSpace(baseName))
        {
            var label = mergedCount > 1 ? $"{baseName} (+{mergedCount - 1})" : baseName;
            result.Add($"--name={label}");
        }

        // Вставляем --hostlist-domains= сразу после --filter-* (до --out-range/--lua-desync),
        // сохраняя привычный порядок ключей профиля.
        int insertAt = 0;

        while (insertAt < signatureArgs.Count
            && signatureArgs[insertAt].StartsWith("--filter-", StringComparison.OrdinalIgnoreCase))
        {
            result.Add(signatureArgs[insertAt]);
            insertAt++;
        }

        result.Add("--hostlist-domains=" + string.Join(',', domains));

        for (int i = insertAt; i < signatureArgs.Count; i++)
            result.Add(signatureArgs[i]);

        return result;
    }

    private static int ProfileLength(IReadOnlyList<string> profile)
    {
        int sum = 0;

        foreach (var arg in profile)
            sum += 1 + QuotedLength(arg);

        return sum;
    }

    private sealed class InlineCandidate
    {
        public required string Key { get; init; }
        public required string ReplacementArg { get; init; }
        public required List<(int ProfileIndex, int ArgIndex, int OldCost)> Sites { get; init; }
        public int TotalDelta { get; init; }
    }

    private static int InlineRemainingStaticLists(
        List<string> globals,
        List<List<string>> profiles,
        bool emptyHead,
        string zapretRoot,
        HashSet<string> protectedPaths,
        int maxCommandLineLength,
        HashSet<string> budgetSkippedPaths,
        StaticFileCache fileCache)
    {
        int currentLen = EstimateCommandLineLength(Join(globals, profiles, emptyHead));
        var byFile = new Dictionary<string, (string InlineArg, List<(int P, int A, int OldCost)> Sites)>(StringComparer.OrdinalIgnoreCase);

        for (int p = 0; p < profiles.Count; p++)
        {
            var profile = profiles[p];

            for (int a = 0; a < profile.Count; a++)
            {
                var arg = profile[a];
                string? rawPath = null;
                string? targetPrefix = null;
                bool isHostlist = false;

                if (arg.StartsWith("--hostlist=", StringComparison.OrdinalIgnoreCase))
                {
                    rawPath = arg["--hostlist=".Length..].Trim().Trim('"');
                    targetPrefix = "--hostlist-domains=";
                    isHostlist = true;
                }
                else if (arg.StartsWith("--hostlist-exclude=", StringComparison.OrdinalIgnoreCase))
                {
                    rawPath = arg["--hostlist-exclude=".Length..].Trim().Trim('"');
                    targetPrefix = "--hostlist-exclude-domains=";
                    isHostlist = true;
                }
                else if (arg.StartsWith("--ipset=", StringComparison.OrdinalIgnoreCase))
                {
                    rawPath = arg["--ipset=".Length..].Trim().Trim('"');
                    targetPrefix = "--ipset-ip=";
                }
                else if (arg.StartsWith("--ipset-exclude=", StringComparison.OrdinalIgnoreCase))
                {
                    rawPath = arg["--ipset-exclude=".Length..].Trim().Trim('"');
                    targetPrefix = "--ipset-exclude-ip=";
                }
                else
                {
                    continue;
                }

                if (string.IsNullOrEmpty(rawPath))
                    continue;

                var full = SafeFullPath(rawPath, zapretRoot);
                var cacheKey = targetPrefix + full;

                if (!byFile.TryGetValue(cacheKey, out var bucket))
                {
                    List<string> entries;

                    if (isHostlist)
                    {
                        if (!TryReadStaticHostlist(rawPath, zapretRoot, protectedPaths, allowExemptions: true, fileCache, out entries))
                            continue;
                    }
                    else
                    {
                        if (!TryReadStaticIpset(rawPath, zapretRoot, protectedPaths, fileCache, out entries))
                            continue;
                    }

                    var inlineArg = targetPrefix + string.Join(',', entries);
                    bucket = (inlineArg, new List<(int, int, int)>());
                    byFile[cacheKey] = bucket;
                }

                bucket.Sites.Add((p, a, QuotedLength(arg)));
            }
        }

        var candidates = new List<InlineCandidate>(byFile.Count);

        foreach (var (key, bucket) in byFile)
        {
            int newCostEach = QuotedLength(bucket.InlineArg);
            int delta = 0;

            foreach (var site in bucket.Sites)
                delta += newCostEach - site.OldCost;

            candidates.Add(new InlineCandidate
            {
                Key = key,
                ReplacementArg = bucket.InlineArg,
                Sites = bucket.Sites,
                TotalDelta = delta,
            });
        }

        // Сначала — файлы, которые уменьшают строку или стоят меньше всего знаков на один
        // убранный stat() (так максимум файлов переедет в память внутри бюджета).
        candidates.Sort((x, y) =>
        {
            double rx = (double)x.TotalDelta / x.Sites.Count;
            double ry = (double)y.TotalDelta / y.Sites.Count;
            int cmp = rx.CompareTo(ry);
            return cmp != 0 ? cmp : x.TotalDelta.CompareTo(y.TotalDelta);
        });

        int inlined = 0;

        foreach (var cand in candidates)
        {
            if (cand.TotalDelta > 0 && currentLen + cand.TotalDelta > maxCommandLineLength)
            {
                budgetSkippedPaths.Add(cand.Key);
                continue;
            }

            foreach (var (p, a, _) in cand.Sites)
                profiles[p][a] = cand.ReplacementArg;

            currentLen += cand.TotalDelta;
            inlined += cand.Sites.Count;
        }

        return inlined;
    }

    private static List<WinwsRemainingFile> CollectRemainingFiles(
        IReadOnlyList<string> arguments,
        string? zapretRoot,
        HashSet<string> protectedPaths,
        HashSet<string> budgetSkippedPaths,
        StaticFileCache fileCache)
    {
        var result = new List<WinwsRemainingFile>();

        foreach (var arg in arguments)
        {
            string? flag = null;
            string? targetPrefix = null;

            if (arg.StartsWith("--hostlist=", StringComparison.OrdinalIgnoreCase))
            {
                flag = "--hostlist=";
                targetPrefix = "--hostlist-domains=";
            }
            else if (arg.StartsWith("--hostlist-exclude=", StringComparison.OrdinalIgnoreCase))
            {
                flag = "--hostlist-exclude=";
                targetPrefix = "--hostlist-exclude-domains=";
            }
            else if (arg.StartsWith("--hostlist-auto=", StringComparison.OrdinalIgnoreCase))
            {
                flag = "--hostlist-auto=";
            }
            else if (arg.StartsWith("--ipset=", StringComparison.OrdinalIgnoreCase))
            {
                flag = "--ipset=";
                targetPrefix = "--ipset-ip=";
            }
            else if (arg.StartsWith("--ipset-exclude=", StringComparison.OrdinalIgnoreCase))
            {
                flag = "--ipset-exclude=";
                targetPrefix = "--ipset-exclude-ip=";
            }
            else
            {
                continue;
            }

            var rawPath = arg[flag.Length..].Trim().Trim('"');
            var full = SafeFullPath(rawPath, zapretRoot);
            var display = FormatDisplayPath(rawPath, full, zapretRoot);
            var (reason, size) = ClassifyRemainingReason(flag, targetPrefix, full, zapretRoot, protectedPaths, budgetSkippedPaths, fileCache);
            result.Add(new WinwsRemainingFile(flag, display, reason, size));
        }

        return result;
    }

    private static (string Reason, long? SizeBytes) ClassifyRemainingReason(
        string flag,
        string? targetPrefix,
        string fullPath,
        string? zapretRoot,
        HashSet<string> protectedPaths,
        HashSet<string> budgetSkippedPaths,
        StaticFileCache fileCache)
    {
        var probe = fileCache.Inspect(fullPath);

        if (flag.Equals("--hostlist-auto=", StringComparison.OrdinalIgnoreCase))
            return ("автосписок", probe.SizeBytes);

        if (IsProtectedFile(fullPath, protectedPaths))
            return ("живой щит", probe.SizeBytes);

        if (string.IsNullOrWhiteSpace(zapretRoot))
            return ("не задан корень движка", probe.SizeBytes);

        if (!probe.Exists)
            return ("отсутствует на диске", null);

        if (probe.IsGzip)
            return ("gzip", probe.SizeBytes);

        if (probe.SizeBytes == 0)
            return ("пустой", 0);

        if (probe.SizeBytes > MaxCandidateFileBytes)
            return ("крупный >64 КБ", probe.SizeBytes);

        if (targetPrefix is not null && budgetSkippedPaths.Contains(targetPrefix + fullPath))
            return ("бюджет строки", probe.SizeBytes);

        return ("пустой или нестандартный формат", probe.SizeBytes);
    }

    private static string FormatDisplayPath(string rawPath, string fullPath, string? zapretRoot)
    {
        // Не тащим абсолютные пути профиля пользователя в сводку: для файлов из корня движка
        // оставляем относительный вид (lists/...), для внешних — короткое имя файла.
        if (!Path.IsPathRooted(rawPath))
            return rawPath.Replace('\\', '/');

        if (!string.IsNullOrWhiteSpace(zapretRoot))
        {
            try
            {
                var rel = Path.GetRelativePath(zapretRoot, fullPath);

                if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
                    return rel.Replace('\\', '/');
            }
            catch (Exception)
            {
            }
        }

        return Path.GetFileName(fullPath);
    }

    private static void CompactInlineLists(List<List<string>> profiles)
    {
        foreach (var profile in profiles)
        {
            CompactInlinePrefix(profile, "--hostlist-domains=");
            CompactInlinePrefix(profile, "--hostlist-exclude-domains=");
            CompactInlinePrefix(profile, "--ipset-ip=");
            CompactInlinePrefix(profile, "--ipset-exclude-ip=");
        }
    }

    private static void CompactInlinePrefix(List<string> profile, string prefix)
    {
        int first = -1;
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int extraCount = 0;

        bool checkExemptions = prefix.StartsWith("--hostlist", StringComparison.OrdinalIgnoreCase);

        for (int i = 0; i < profile.Count; i++)
        {
            if (!profile[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            if (first < 0)
                first = i;
            else
                extraCount++;

            foreach (var token in profile[i][prefix.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // В --hostlist-domains= порядок исключений с '!' значим (winws2): не склеиваем такие списки.
                if (checkExemptions && token.Contains('!'))
                    return;

                if (seen.Add(token))
                    items.Add(token);
            }
        }

        if (extraCount == 0 || first < 0)
            return;

        profile[first] = prefix + string.Join(',', items);

        for (int i = profile.Count - 1; i > first; i--)
        {
            if (profile[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                profile.RemoveAt(i);
        }
    }

    private static bool TryReadStaticHostlist(
        string rawPath,
        string zapretRoot,
        HashSet<string> protectedPaths,
        bool allowExemptions,
        StaticFileCache fileCache,
        out List<string> domains)
    {
        domains = [];

        var fullPath = SafeFullPath(rawPath, zapretRoot);
        if (IsProtectedFile(fullPath, protectedPaths))
            return false;

        var probe = fileCache.Inspect(fullPath);
        if (!probe.CanInline || probe.Lines is null)
            return false;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in probe.Lines)
        {
            var line = rawLine.TrimStart(' ', '\t');

            if (line.Length == 0 || line[0] is '#' or ';' or '/')
                continue;

            // Как в hostlist.c:31 — до первого пробела/таба, остаток строки игнорируется.
            int end = 0;

            while (end < line.Length && line[end] is not (' ' or '\t' or '\r' or '\n'))
                end++;

            var token = line[..end];

            if (token.Length == 0)
                continue;

            // Запятая, кавычка, '#' без пробела и управляющие символы поломали бы --hostlist-domains=.
            if (token.Contains(',') || token.Contains('"') || token.Contains('#') || token.Any(char.IsControl))
                return false;

            if (!allowExemptions && token.Contains('!'))
                return false;

            var lowered = token.ToLowerInvariant();

            if (seen.Add(lowered))
                domains.Add(lowered);
        }

        return domains.Count > 0;
    }

    private static bool TryReadStaticIpset(
        string rawPath,
        string zapretRoot,
        HashSet<string> protectedPaths,
        StaticFileCache fileCache,
        out List<string> cidrs)
    {
        cidrs = [];

        var fullPath = SafeFullPath(rawPath, zapretRoot);
        if (IsProtectedFile(fullPath, protectedPaths))
            return false;

        var probe = fileCache.Inspect(fullPath);
        if (!probe.CanInline || probe.Lines is null)
            return false;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in probe.Lines)
        {
            var line = rawLine.TrimStart(' ', '\t');

            if (line.Length == 0 || line[0] is '#' or ';' or '/')
                continue;

            int end = 0;

            while (end < line.Length && line[end] is not (' ' or '\t' or '\r' or '\n'))
                end++;

            var token = line[..end];

            if (token.Length == 0)
                continue;

            if (token.Contains(',') || token.Contains('"') || !IsValidIpOrCidr(token))
                return false;

            if (seen.Add(token))
                cidrs.Add(token);
        }

        return cidrs.Count > 0;
    }

    /// <summary>
    /// Одноразовый кэш обследования статических списков в пределах одного вызова <see cref="Apply"/>:
    /// открывает каждый подходящий файл ровно один раз (проверка размера, заголовка gzip и чтение строк
    /// в одном дескрипторе) и запоминает отрицательные итоги (>64 КБ, gzip, отсутствует на диске).
    /// </summary>
    private sealed class StaticFileCache
    {
        public readonly record struct FileProbe(bool Exists, long? SizeBytes, bool IsGzip, bool CanInline, IReadOnlyList<string>? Lines);

        private readonly Dictionary<string, FileProbe> _cache = new(StringComparer.OrdinalIgnoreCase);

        public FileProbe Inspect(string fullPath)
        {
            if (_cache.TryGetValue(fullPath, out var cached))
                return cached;

            var probe = ProbeCore(fullPath);
            _cache[fullPath] = probe;
            return probe;
        }

        private static FileProbe ProbeCore(string fullPath)
        {
            bool exists = false;
            long? size = null;

            try
            {
                var info = new FileInfo(fullPath);
                exists = info.Exists;

                if (!exists)
                    return new FileProbe(false, null, false, false, null);

                size = info.Length;

                if (fullPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
                    return new FileProbe(true, size, true, false, null);

                if (size == 0 || size > MaxCandidateFileBytes)
                    return new FileProbe(true, size, false, false, null);

                // Один FileStream для проверки заголовка gzip (0x1f 0x8b) и чтения строк UTF-8.
                using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                int b0 = stream.ReadByte();
                int b1 = stream.ReadByte();

                if (b0 == 0x1F && b1 == 0x8B)
                    return new FileProbe(true, size, true, false, null);

                stream.Position = 0;
                var lines = new List<string>();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

                while (reader.ReadLine() is { } line)
                    lines.Add(line);

                return new FileProbe(true, size, false, true, lines);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return new FileProbe(exists, size, false, false, null);
            }
        }
    }

    private static bool IsValidIpOrCidr(string token)
    {
        if (token.Contains('%'))
            return false;

        int slash = token.IndexOf('/');
        var addrPart = slash < 0 ? token : token[..slash];

        if (!IPAddress.TryParse(addrPart, out var addr))
            return false;

        // Отсекаем сокращённые IPv4 вроде «42» или «1.2.3»: .NET превращает их в 0.0.0.42,
        // а winws2 отвергает с «bad ip or subnet» и оставляет --ipset-ip= пустым.
        if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && addrPart.Count(c => c == '.') != 3)
            return false;

        if (slash < 0)
            return true;

        if (!int.TryParse(token[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int bits))
            return false;

        int max = addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
        return bits >= 0 && bits <= max;
    }

    private static string SafeFullPath(string path, string? zapretRoot)
    {
        var cleaned = path.Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar);

        if (!Path.IsPathRooted(cleaned) && !string.IsNullOrWhiteSpace(zapretRoot))
            cleaned = Path.Combine(zapretRoot, cleaned);

        try
        {
            return Path.GetFullPath(cleaned);
        }
        catch (Exception)
        {
            return cleaned;
        }
    }
}

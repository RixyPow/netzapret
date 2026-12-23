using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NetZapret.AdBlockMod;

/// <summary>Вердикт проверки одного домена по текущим правилам AdBlock.</summary>
internal enum AdBlockVerdict
{
    Invalid,
    Disabled,
    AllowedByUserException,
    AllowedByListException,
    BlockedByCustomRule,
    BlockedByFilterList,
    NotMatched,
}

/// <summary>Результат проверки домена в UI.</summary>
internal sealed record AdBlockCheckResult(
    AdBlockVerdict Verdict,
    string NormalizedDomain,
    string? MatchedRule,
    string Description);

/// <summary>Итог компиляции списков в файлы rule_set.</summary>
internal sealed record AdBlockBuildResult(
    bool Ok,
    string Format,
    int BlockedCount,
    int ListAllowedCount,
    int UserExceptionsCount,
    string? Error);

/// <summary>
/// Загрузка списков по HTTPS, кэширование, разбор, компиляция в бинарный <c>.srs</c>
/// через <c>sing-box rule-set compile</c> и атомарная подмена для горячей перезагрузки.
/// </summary>
internal sealed class AdBlockCompiler
{
    /// <summary>
    /// Валидный пустой rule_set v2 (14 байт), проверенный на sing-box 1.14.6-extended-2.7.4:
    /// позволяет мгновенно создавать пустой <c>.srs</c> и выключать AdBlock без запуска sing-box.exe.
    /// </summary>
    internal static readonly byte[] EmptySrsBytes =
        [0x53, 0x52, 0x53, 0x02, 0x78, 0xDA, 0x62, 0x00, 0x0C, 0x00, 0x00, 0x01, 0x00, 0x01];

    private const int MaxListBytes = 32 * 1024 * 1024;

    /// <summary>Таймаут тишины на каждое чтение тела списка фильтров (после ResponseHeadersRead).</summary>
    internal static TimeSpan ReadStallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private readonly object _indexSync = new();
    private readonly object _hookFileSync = new();
    private HashSet<string> _blockedFromLists = new(StringComparer.Ordinal);
    private HashSet<string> _allowedFromLists = new(StringComparer.Ordinal);
    private HashSet<string> _customBlocked = new(StringComparer.Ordinal);
    private HashSet<string> _userExceptions = new(StringComparer.Ordinal);
    private int _collapsedBlockedCount;
    private bool _enabled = true;
    private bool _indexLoaded;

    public static string ListsDirectory(string dataDir) => Path.Combine(dataDir, "lists");

    public static string SourceCachePath(string dataDir, string sourceId) =>
        Path.Combine(ListsDirectory(dataDir), SanitizeFileId(sourceId) + ".txt");

    public static string BlockSrsPath(string dataDir) => Path.Combine(dataDir, "adblock.srs");

    public static string AllowSrsPath(string dataDir) => Path.Combine(dataDir, "adblock-allow.srs");

    public static string BlockJsonPath(string dataDir) => Path.Combine(dataDir, "adblock.json");

    public static string AllowJsonPath(string dataDir) => Path.Combine(dataDir, "adblock-allow.json");

    public static string StampPath(string dataDir) => Path.Combine(dataDir, "adblock.stamp");

    /// <summary>Ищет <c>sing-box.exe</c> в штатных каталогах NetZapret.</summary>
    public static string? FindSingBoxExe()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "engines", "sing-box", "sing-box.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "engines", "sing-box", "sing-box.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "build", "engines", "sing-box", "sing-box.exe"),
        ];

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return Path.GetFullPath(path);
        }

        var enginesDir = Path.Combine(AppContext.BaseDirectory, "engines");
        if (Directory.Exists(enginesDir))
        {
            var found = Directory.EnumerateFiles(enginesDir, "sing-box.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (found is not null)
                return Path.GetFullPath(found);
        }

        return null;
    }

    /// <summary>
    /// Гарантирует, что на диске существуют валидные файлы rule_set (даже до первого скачивания списков),
    /// чтобы хук мог подключить их к <c>singbox.json</c> сразу, а все дальнейшие правки шли горячо.
    /// </summary>
    public AdBlockHookFiles EnsureHookFiles(string dataDir, bool blockInRoute, string? singBoxExe = null)
    {
        lock (_hookFileSync)
        {
            Directory.CreateDirectory(dataDir);
            singBoxExe ??= FindSingBoxExe();

            var blockSrs = BlockSrsPath(dataDir);
            var allowSrs = AllowSrsPath(dataDir);

            if (singBoxExe is not null || (File.Exists(blockSrs) && File.Exists(allowSrs)))
            {
                if (!File.Exists(blockSrs))
                    WriteBytesAtomic(blockSrs, EmptySrsBytes);
                if (!File.Exists(allowSrs))
                    WriteBytesAtomic(allowSrs, EmptySrsBytes);

                return new AdBlockHookFiles(blockSrs, allowSrs, "binary", blockInRoute);
            }

            // Резервный режим без sing-box.exe: source JSON (формат поддерживается движком напрямую).
            var blockJson = BlockJsonPath(dataDir);
            var allowJson = AllowJsonPath(dataDir);
            if (!File.Exists(blockJson))
                WriteSourceJsonAtomic(blockJson, []);
            if (!File.Exists(allowJson))
                WriteSourceJsonAtomic(allowJson, []);

            return new AdBlockHookFiles(blockJson, allowJson, "source", blockInRoute);
        }
    }

    /// <summary>
    /// Загружает по HTTPS все включённые источники списков в <c>data\lists\</c>.
    /// Для каждого списка сначала пробует основной и резервные адреса напрямую (включая
    /// авто-зеркало jsDelivr для <c>raw.githubusercontent.com</c>), а при отказе и доступном
    /// туннеле (<paramref name="tunnelProvider"/>) — через <c>health-in</c>.
    /// При временной недоступности одного источника сохраняет его прошлый кэш и продолжает.
    /// </summary>
    public async Task<(AdBlockSettings UpdatedSettings, int Succeeded, int Failed, string Summary, IReadOnlyDictionary<string, ParsedFilterList> PreParsed)> FetchSourcesAsync(
        string dataDir,
        AdBlockSettings settings,
        HttpClient httpClient,
        Action<string>? log = null,
        CancellationToken cancellationToken = default,
        Func<IWebProxy?>? tunnelProvider = null)
    {
        Directory.CreateDirectory(ListsDirectory(dataDir));

        var updatedSources = new List<AdBlockSource>(settings.Sources.Count);
        var preParsed = new Dictionary<string, ParsedFilterList>(StringComparer.OrdinalIgnoreCase);
        int succeeded = 0;
        int failed = 0;
        string? firstError = null;
        HttpClient? tunnelHttp = null;

        try
        {
            foreach (var source in settings.Sources)
            {
                if (!source.Enabled)
                {
                    updatedSources.Add(source);
                    continue;
                }

                if (!Uri.TryCreate(source.Url, UriKind.Absolute, out var primaryUri) ||
                    !string.Equals(primaryUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                {
                    failed++;
                    var err = "Допускаются только адреса https://";
                    firstError ??= $"{source.Name}: {err}";
                    updatedSources.Add(source with { LastError = err });
                    continue;
                }

                var candidates = BuildCandidateUris(primaryUri, source.FallbackUrls);
                string? downloadedText = null;
                string? lastError = null;
                bool viaMirror = false;
                bool viaTunnel = false;

                // Фаза 1 — напрямую по основному и резервным адресам.
                for (int i = 0; i < candidates.Count; i++)
                {
                    var (text, err) = await TryFetchUriAsync(httpClient, candidates[i], cancellationToken).ConfigureAwait(false);
                    if (text is not null)
                    {
                        downloadedText = text;
                        viaMirror = i > 0;
                        break;
                    }

                    lastError = err;
                }

                // Фаза 2 — если напрямую ни один адрес не ответил, повторяем через туннель health-in.
                if (downloadedText is null && tunnelProvider is not null)
                {
                    IWebProxy? proxy = null;
                    try
                    {
                        proxy = tunnelProvider();
                    }
                    catch (Exception)
                    {
                    }

                    if (proxy is not null)
                    {
                        tunnelHttp ??= CreateTunnelHttpClient(proxy);
                        for (int i = 0; i < candidates.Count; i++)
                        {
                            var (text, err) = await TryFetchUriAsync(tunnelHttp, candidates[i], cancellationToken).ConfigureAwait(false);
                            if (text is not null)
                            {
                                downloadedText = text;
                                viaMirror = i > 0;
                                viaTunnel = true;
                                break;
                            }

                            lastError = err ?? lastError;
                        }
                    }
                }

                if (downloadedText is not null)
                {
                    var parsed = AdBlockListParser.ParseFilterText(downloadedText);
                    preParsed[source.Id] = parsed;

                    var cachePath = SourceCachePath(dataDir, source.Id);
                    WriteTextAtomic(cachePath, downloadedText);

                    succeeded++;
                    var how = (viaTunnel, viaMirror) switch
                    {
                        (true, true) => " (резерв, через туннель)",
                        (true, false) => " (через туннель)",
                        (false, true) => " (резерв)",
                        _ => string.Empty,
                    };
                    log?.Invoke($"обновлён список «{source.Name}»{how}: {parsed.Blocked.Count} доменов, {parsed.Allowed.Count} исключений");

                    updatedSources.Add(source with
                    {
                        LastDomainCount = parsed.Blocked.Count,
                        LastFetchedUtc = DateTimeOffset.UtcNow,
                        LastError = null,
                    });
                }
                else
                {
                    failed++;
                    var msg = lastError ?? "сеть не ответила";
                    firstError ??= $"{source.Name}: {msg}";
                    log?.Invoke($"не удалось загрузить «{source.Name}»: {msg}");
                    updatedSources.Add(source with { LastError = msg });
                }
            }
        }
        finally
        {
            tunnelHttp?.Dispose();
        }

        var next = settings with
        {
            Sources = updatedSources,
            LastUpdatedUtc = succeeded > 0 ? DateTimeOffset.UtcNow : settings.LastUpdatedUtc,
            LastError = failed > 0 ? firstError : null,
        };

        var summary = succeeded > 0 && failed == 0
            ? $"Обновлено списков: {succeeded}."
            : succeeded > 0
                ? $"Обновлено: {succeeded}, с ошибкой: {failed} ({firstError})."
                : failed > 0
                    ? $"Не удалось загрузить списки ({firstError})."
                    : "Нет включённых источников списков.";

        return (next, succeeded, failed, summary, preParsed);
    }

    /// <summary>
    /// Проверяет актуальность уже собранных файлов <c>rule_set</c> по штампу источников и настроек.
    /// Если файлы уже свежие — только прогревает индекс в памяти без повторного запуска <c>sing-box compile</c>
    /// и записи многомегабайтного JSON на диск (убирает фризы старта окна).
    /// </summary>
    public AdBlockBuildResult EnsureUpToDate(
        string dataDir,
        AdBlockSettings settings,
        string? singBoxExe = null,
        Action<string>? log = null)
    {
        Directory.CreateDirectory(dataDir);
        singBoxExe ??= FindSingBoxExe();

        var expectedStamp = ComputeStamp(dataDir, settings, singBoxExe is not null);
        if (HasMatchingCompiledFiles(dataDir, expectedStamp, singBoxExe is not null))
        {
            var (blockedCount, listAllowedCount, userExCount) = LoadIndexFromDisk(dataDir, settings, preParsed: null, log);
            var format = singBoxExe is not null ? "binary" : "source";
            log?.Invoke($"rule_set актуален ({format}): блокировок={blockedCount}, исключений={listAllowedCount + userExCount} (без перекомпиляции)");
            return new AdBlockBuildResult(true, format, blockedCount, listAllowedCount, userExCount, null);
        }

        return RebuildAll(dataDir, settings, singBoxExe, log);
    }

    /// <summary>
    /// Пересобирает оба файла (<c>adblock</c> и <c>adblock-allow</c>) из кэша списков и настроек.
    /// Атомарно заменяет <c>.srs</c> на диске, чтобы <c>sing-box</c> перечитал их без перезапуска.
    /// </summary>
    public AdBlockBuildResult RebuildAll(
        string dataDir,
        AdBlockSettings settings,
        string? singBoxExe = null,
        Action<string>? log = null,
        IReadOnlyDictionary<string, ParsedFilterList>? preParsed = null)
    {
        Directory.CreateDirectory(dataDir);
        singBoxExe ??= FindSingBoxExe();

        var (collapsedBlocked, collapsedAllowed, listAllowedCount, userExceptionsCount) =
            BuildAndStoreIndex(dataDir, settings, preParsed, log);

        // Если AdBlock выключен — пишем пустой список блокировки, чтобы sing-box
        // горячо снял фильтрацию без перезапуска движков и разрыва VPN.
        var activeBlocked = settings.Enabled ? collapsedBlocked : [];
        var activeAllowed = settings.Enabled ? collapsedAllowed : [];

        var result = WriteRuleSets(
            dataDir,
            activeBlocked,
            activeAllowed,
            collapsedBlocked.Count,
            listAllowedCount,
            userExceptionsCount,
            singBoxExe,
            log);

        if (result.Ok)
            TryWriteStamp(dataDir, ComputeStamp(dataDir, settings, singBoxExe is not null));

        return result;
    }

    private (int BlockedCount, int ListAllowedCount, int UserExceptionsCount) LoadIndexFromDisk(
        string dataDir,
        AdBlockSettings settings,
        IReadOnlyDictionary<string, ParsedFilterList>? preParsed,
        Action<string>? log)
    {
        var (collapsedBlocked, _, listAllowedCount, userExceptionsCount) =
            BuildAndStoreIndex(dataDir, settings, preParsed, log);
        return (collapsedBlocked.Count, listAllowedCount, userExceptionsCount);
    }

    private (List<string> CollapsedBlocked, List<string> CollapsedAllowed, int ListAllowedCount, int UserExceptionsCount) BuildAndStoreIndex(
        string dataDir,
        AdBlockSettings settings,
        IReadOnlyDictionary<string, ParsedFilterList>? preParsed,
        Action<string>? log)
    {
        var listBlocked = new HashSet<string>(StringComparer.Ordinal);
        var listAllowed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var source in settings.Sources)
        {
            if (!source.Enabled)
                continue;

            if (preParsed is not null && preParsed.TryGetValue(source.Id, out var ready))
            {
                listBlocked.UnionWith(ready.Blocked);
                listAllowed.UnionWith(ready.Allowed);
                continue;
            }

            var cachePath = SourceCachePath(dataDir, source.Id);
            if (!File.Exists(cachePath))
                continue;

            try
            {
                var content = File.ReadAllText(cachePath, Encoding.UTF8);
                var parsed = AdBlockListParser.ParseFilterText(content);
                listBlocked.UnionWith(parsed.Blocked);
                listAllowed.UnionWith(parsed.Allowed);
            }
            catch (Exception ex)
            {
                log?.Invoke($"ошибка чтения кэша «{source.Name}»: {ex.GetBaseException().Message}");
            }
        }

        var customBlocked = new HashSet<string>(settings.CustomBlocked, StringComparer.Ordinal);
        var userExceptions = new HashSet<string>(settings.Exceptions, StringComparer.Ordinal);

        // Избегаем повторного прогона CollapseSubdomains на 100k–200k доменов,
        // когда пользовательские списки пусты, и сортируем не более одного раза.
        List<string> collapsedBlocked;
        HashSet<string> collapsedListBlocked;
        if (customBlocked.Count == 0)
        {
            collapsedBlocked = AdBlockListParser.CollapseSubdomains(listBlocked);
            collapsedListBlocked = new HashSet<string>(collapsedBlocked, StringComparer.Ordinal);
        }
        else
        {
            collapsedListBlocked = new HashSet<string>(AdBlockListParser.CollapseSubdomainsUnsorted(listBlocked), StringComparer.Ordinal);
            var combinedBlocked = new HashSet<string>(collapsedListBlocked, StringComparer.Ordinal);
            combinedBlocked.UnionWith(customBlocked);
            collapsedBlocked = AdBlockListParser.CollapseSubdomains(combinedBlocked);
        }

        List<string> collapsedAllowed;
        HashSet<string> collapsedListAllowed;
        if (userExceptions.Count == 0)
        {
            collapsedAllowed = AdBlockListParser.CollapseSubdomains(listAllowed);
            collapsedListAllowed = new HashSet<string>(collapsedAllowed, StringComparer.Ordinal);
        }
        else
        {
            collapsedListAllowed = new HashSet<string>(AdBlockListParser.CollapseSubdomainsUnsorted(listAllowed), StringComparer.Ordinal);
            var combinedAllowed = new HashSet<string>(collapsedListAllowed, StringComparer.Ordinal);
            combinedAllowed.UnionWith(userExceptions);
            collapsedAllowed = AdBlockListParser.CollapseSubdomains(combinedAllowed);
        }

        lock (_indexSync)
        {
            _blockedFromLists = collapsedListBlocked;
            _allowedFromLists = collapsedListAllowed;
            _customBlocked = customBlocked;
            _userExceptions = userExceptions;
            _collapsedBlockedCount = collapsedBlocked.Count;
            _enabled = settings.Enabled;
            _indexLoaded = true;
        }

        return (collapsedBlocked, collapsedAllowed, listAllowed.Count, userExceptions.Count);
    }

    /// <summary>
    /// Быстрая пересборка только файла исключений (<c>adblock-allow.srs</c>) — не трогает
    /// большой список блокировки на 80–100 тыс. доменов и срабатывает за доли секунды.
    /// </summary>
    public AdBlockBuildResult RebuildAllowlistOnly(
        string dataDir,
        AdBlockSettings settings,
        string? singBoxExe = null,
        Action<string>? log = null)
    {
        Directory.CreateDirectory(dataDir);
        singBoxExe ??= FindSingBoxExe();

        // Если пользователь успел поменять исключения до завершения фонового прогрева индекса,
        // сначала догружаем исключения @@|| из кэша списков с диска, чтобы не затереть их.
        bool needLoad;
        lock (_indexSync)
            needLoad = !_indexLoaded;

        if (needLoad)
            LoadIndexFromDisk(dataDir, settings, preParsed: null, log);

        HashSet<string> listAllowed;
        int blockedCount;

        lock (_indexSync)
        {
            listAllowed = new HashSet<string>(_allowedFromLists, StringComparer.Ordinal);
            _userExceptions = new HashSet<string>(settings.Exceptions, StringComparer.Ordinal);
            _enabled = settings.Enabled;
            blockedCount = _collapsedBlockedCount > 0
                ? _collapsedBlockedCount
                : _blockedFromLists.Count + _customBlocked.Count;
        }

        var combinedAllowed = new HashSet<string>(listAllowed, StringComparer.Ordinal);
        combinedAllowed.UnionWith(settings.Exceptions);

        var collapsedAllowed = settings.Enabled ? AdBlockListParser.CollapseSubdomains(combinedAllowed) : [];

        try
        {
            var allowJson = AllowJsonPath(dataDir);
            WriteSourceJsonAtomic(allowJson, collapsedAllowed);

            string format = "source";
            if (singBoxExe is not null)
            {
                CompileOrWriteEmptySrs(singBoxExe, allowJson, AllowSrsPath(dataDir), collapsedAllowed.Count);
                format = "binary";
            }

            TryWriteStamp(dataDir, ComputeStamp(dataDir, settings, singBoxExe is not null));
            log?.Invoke($"обновлены исключения ({settings.Exceptions.Count} пользовательских, всего {collapsedAllowed.Count})");
            return new AdBlockBuildResult(true, format, blockedCount, listAllowed.Count, settings.Exceptions.Count, null);
        }
        catch (Exception ex)
        {
            var err = ex.GetBaseException().Message;
            log?.Invoke($"ошибка сборки исключений: {err}");
            return new AdBlockBuildResult(false, "source", blockedCount, listAllowed.Count, settings.Exceptions.Count, err);
        }
    }

    /// <summary>Проверяет конкретный домен (или URL) по загруженному индексу и объясняет результат.</summary>
    public AdBlockCheckResult CheckDomain(string rawInput)
    {
        if (!AdBlockListParser.TryNormalizeDomain(rawInput, out var domain))
            return new AdBlockCheckResult(AdBlockVerdict.Invalid, rawInput.Trim(), null, "Введите корректное имя домена (например, ads.example.com).");

        lock (_indexSync)
        {
            if (!_enabled)
                return new AdBlockCheckResult(AdBlockVerdict.Disabled, domain, null, "AdBlock сейчас выключен — домен пропускается.");

            if (AdBlockListParser.MatchSuffix(domain, _userExceptions) is { } userEx)
            {
                return new AdBlockCheckResult(
                    AdBlockVerdict.AllowedByUserException,
                    domain,
                    userEx,
                    $"Разрешён вашим исключением «{AdBlockListParser.FormatForDisplay(userEx)}» (не блокируется, сохраняет обычный маршрут NetZapret).");
            }

            if (AdBlockListParser.MatchSuffix(domain, _allowedFromLists) is { } listEx)
            {
                return new AdBlockCheckResult(
                    AdBlockVerdict.AllowedByListException,
                    domain,
                    listEx,
                    $"Разрешён исключением из фильтра «{AdBlockListParser.FormatForDisplay(listEx)}».");
            }

            if (AdBlockListParser.MatchSuffix(domain, _customBlocked) is { } customRule)
            {
                return new AdBlockCheckResult(
                    AdBlockVerdict.BlockedByCustomRule,
                    domain,
                    customRule,
                    $"Заблокирован вашим правилом «{AdBlockListParser.FormatForDisplay(customRule)}» (ответ NXDOMAIN).");
            }

            if (AdBlockListParser.MatchSuffix(domain, _blockedFromLists) is { } listRule)
            {
                return new AdBlockCheckResult(
                    AdBlockVerdict.BlockedByFilterList,
                    domain,
                    listRule,
                    $"Заблокирован фильтром по домену «{AdBlockListParser.FormatForDisplay(listRule)}» (ответ NXDOMAIN).");
            }

            return new AdBlockCheckResult(
                AdBlockVerdict.NotMatched,
                domain,
                null,
                "Домен не найден в списках блокировки — разрешается обычным способом.");
        }
    }

    private static AdBlockBuildResult WriteRuleSets(
        string dataDir,
        List<string> activeBlocked,
        List<string> activeAllowed,
        int totalBlockedCount,
        int listAllowedCount,
        int userExceptionsCount,
        string? singBoxExe,
        Action<string>? log)
    {
        try
        {
            var blockJson = BlockJsonPath(dataDir);
            var allowJson = AllowJsonPath(dataDir);

            WriteSourceJsonAtomic(blockJson, activeBlocked);
            WriteSourceJsonAtomic(allowJson, activeAllowed);

            string format = "source";
            if (singBoxExe is not null)
            {
                CompileOrWriteEmptySrs(singBoxExe, blockJson, BlockSrsPath(dataDir), activeBlocked.Count);
                CompileOrWriteEmptySrs(singBoxExe, allowJson, AllowSrsPath(dataDir), activeAllowed.Count);
                format = "binary";
            }

            log?.Invoke($"собран rule_set ({format}): блокировок={activeBlocked.Count}, исключений={activeAllowed.Count}");
            return new AdBlockBuildResult(true, format, totalBlockedCount, listAllowedCount, userExceptionsCount, null);
        }
        catch (Exception ex)
        {
            var err = ex.GetBaseException().Message;
            log?.Invoke($"ошибка сборки rule_set: {err}");
            return new AdBlockBuildResult(false, "source", totalBlockedCount, listAllowedCount, userExceptionsCount, err);
        }
    }

    private static void CompileOrWriteEmptySrs(string singBoxExe, string sourceJsonPath, string targetSrsPath, int domainCount)
    {
        if (domainCount == 0)
        {
            WriteBytesAtomic(targetSrsPath, EmptySrsBytes);
            return;
        }

        var tmpSrs = UniqueTmpPath(targetSrsPath);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = singBoxExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("rule-set");
            psi.ArgumentList.Add("compile");
            psi.ArgumentList.Add(sourceJsonPath);
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(tmpSrs);

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Не удалось запустить sing-box.exe для компиляции .srs.");

            var stderrTask = proc.StandardError.ReadToEndAsync();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();

            if (!proc.WaitForExit(30_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch (Exception) { }
                throw new TimeoutException("sing-box rule-set compile превысил таймаут 30 с.");
            }

            var err = stderrTask.GetAwaiter().GetResult().Trim();
            var std = stdoutTask.GetAwaiter().GetResult().Trim();

            if (proc.ExitCode != 0 || !File.Exists(tmpSrs))
            {
                var detail = !string.IsNullOrEmpty(err) ? err : !string.IsNullOrEmpty(std) ? std : $"пустой вывод (json={new FileInfo(sourceJsonPath).Length} Б, доменов={domainCount})";
                throw new InvalidOperationException($"sing-box compile вернул код {proc.ExitCode}: {detail}");
            }

            MoveWithRetry(tmpSrs, targetSrsPath);
        }
        finally
        {
            TryDeleteQuiet(tmpSrs);
        }
    }

    private static void WriteSourceJsonAtomic(string targetPath, IReadOnlyList<string> domainSuffixes)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = UniqueTmpPath(targetPath);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 64 * 1024))
            using (var writer = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = false }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 3);
                writer.WritePropertyName("rules");
                writer.WriteStartArray();

                if (domainSuffixes.Count > 0)
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName("domain_suffix");
                    writer.WriteStartArray();
                    for (int i = 0; i < domainSuffixes.Count; i++)
                        writer.WriteStringValue(domainSuffixes[i]);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            MoveWithRetry(tmp, targetPath);
        }
        finally
        {
            TryDeleteQuiet(tmp);
        }
    }

    internal static void WriteTextAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = UniqueTmpPath(path);
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            MoveWithRetry(tmp, path);
        }
        finally
        {
            TryDeleteQuiet(tmp);
        }
    }

    private static void WriteBytesAtomic(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = UniqueTmpPath(path);
        try
        {
            File.WriteAllBytes(tmp, bytes);
            MoveWithRetry(tmp, path);
        }
        finally
        {
            TryDeleteQuiet(tmp);
        }
    }

    private static string UniqueTmpPath(string targetPath) =>
        $"{targetPath}.{Guid.NewGuid():N}.tmp";

    private static void MoveWithRetry(string tmpPath, string targetPath)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmpPath, targetPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(40 * (attempt + 1));
            }
        }
    }

    private static void TryDeleteQuiet(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
        }
    }

    private static string ComputeStamp(string dataDir, AdBlockSettings settings, bool binary)
    {
        var sb = new StringBuilder(512);
        sb.Append("v1|").Append(binary ? 'B' : 'S').Append('|').Append(settings.Enabled ? '1' : '0').Append('\n');

        foreach (var src in settings.Sources.OrderBy(s => s.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (!src.Enabled)
                continue;

            var cachePath = SourceCachePath(dataDir, src.Id);
            var info = new FileInfo(cachePath);
            sb.Append("S:").Append(src.Id).Append(':');
            if (info.Exists)
                sb.Append(info.Length).Append(':').Append(info.LastWriteTimeUtc.Ticks);
            else
                sb.Append("missing");
            sb.Append('\n');
        }

        foreach (var ex in settings.Exceptions)
            sb.Append("E:").Append(ex).Append('\n');

        foreach (var cb in settings.CustomBlocked)
            sb.Append("C:").Append(cb).Append('\n');

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    private static bool HasMatchingCompiledFiles(string dataDir, string expectedStamp, bool binary)
    {
        try
        {
            var stampPath = StampPath(dataDir);
            if (!File.Exists(stampPath))
                return false;

            var actualStamp = File.ReadAllText(stampPath, Encoding.UTF8).Trim();
            if (!string.Equals(actualStamp, expectedStamp, StringComparison.Ordinal))
                return false;

            var blockPath = binary ? BlockSrsPath(dataDir) : BlockJsonPath(dataDir);
            var allowPath = binary ? AllowSrsPath(dataDir) : AllowJsonPath(dataDir);
            var bInfo = new FileInfo(blockPath);
            var aInfo = new FileInfo(allowPath);
            return bInfo.Exists && bInfo.Length > 0 && aInfo.Exists && aInfo.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryWriteStamp(string dataDir, string stamp)
    {
        try
        {
            WriteTextAtomic(StampPath(dataDir), stamp);
        }
        catch (Exception)
        {
        }
    }

    internal static IReadOnlyList<Uri> BuildCandidateUris(Uri primaryUri, IReadOnlyList<string>? fallbackUrls)
    {
        var list = new List<Uri> { primaryUri };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primaryUri.AbsoluteUri };

        void TryAdd(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;
            if (Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)
                && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && seen.Add(uri.AbsoluteUri))
            {
                list.Add(uri);
            }
        }

        if (fallbackUrls is not null)
        {
            foreach (var raw in fallbackUrls)
                TryAdd(raw);
        }

        TryAdd(TryBuildJsDelivrMirror(primaryUri));
        return list;
    }

    internal static string? TryBuildJsDelivrMirror(Uri uri)
    {
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4)
            return null;

        var owner = segments[0];
        var repo = segments[1];
        string gitRef;
        int pathStart;

        if (segments.Length >= 6
            && string.Equals(segments[2], "refs", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(segments[3], "heads", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[3], "tags", StringComparison.OrdinalIgnoreCase)))
        {
            gitRef = segments[4];
            pathStart = 5;
        }
        else
        {
            gitRef = segments[2];
            pathStart = 3;
        }

        if (pathStart >= segments.Length)
            return null;

        var filePath = string.Join('/', segments.Skip(pathStart));
        return $"https://cdn.jsdelivr.net/gh/{owner}/{repo}@{gitRef}/{filePath}";
    }

    internal static HttpClient CreateDirectHttpClient() =>
        new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = SafeConnectAsync,
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };

    private static async ValueTask<Stream> SafeConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);

        if (addresses.Length == 0)
            throw new HttpRequestException($"Не удалось разрешить адрес {host}.");

        foreach (var addr in addresses)
        {
            if (IsLocalOrPrivateAddress(addr) && !IsSingBoxFakeIp(addr))
                throw new HttpRequestException($"Подключение к локальному или частному адресу {addr} запрещено.");
        }

        var ordered = addresses
            .OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();

        Exception? last = null;
        foreach (var addr in ordered)
        {
            var socket = new System.Net.Sockets.Socket(
                addr.AddressFamily,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Tcp)
            {
                NoDelay = true,
            };

            try
            {
                await socket.ConnectAsync(new IPEndPoint(addr, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                last = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw last ?? new HttpRequestException($"Не удалось подключиться к {host}.");
    }

    private static bool IsSingBoxFakeIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return b[0] == 198 && (b[1] & 0xFE) == 18; // 198.18.0.0/15

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return b[0] == 0xFC && (b[1] & 0xC0) == 0; // fc00::/18

        return false;
    }

    private static HttpClient CreateTunnelHttpClient(IWebProxy proxy) =>
        new(new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = true,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };

    private const int MaxRedirects = 5;

    internal static bool IsSafeRemoteHttpsUri(Uri uri)
    {
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        var host = uri.IdnHost;
        if (string.IsNullOrWhiteSpace(host))
            return false;

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
            return !IsLocalOrPrivateAddress(ip);

        return true;
    }

    private static bool IsLocalOrPrivateAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return true;

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] is 0 or 10 or 127
                || (b[0] == 100 && (b[1] & 0xC0) == 64)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || b[0] >= 224;
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (b[0] & 0xFE) == 0xFC;
        }

        return true;
    }

    private static async Task<(string? Text, string? Error)> TryFetchUriAsync(
        HttpClient httpClient,
        Uri uri,
        CancellationToken cancellationToken)
    {
        try
        {
            var current = uri;
            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!IsSafeRemoteHttpsUri(current))
                    return (null, "Допускаются только внешние адреса https:// (без localhost и частных IP).");

                using var req = new HttpRequestMessage(HttpMethod.Get, current);
                req.Headers.UserAgent.ParseAdd("NetZapret-AdBlockMod/1.0");

                using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                int status = (int)resp.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } loc)
                {
                    if (hop == MaxRedirects)
                        return (null, "Слишком много перенаправлений при загрузке списка.");

                    var nextUri = loc.IsAbsoluteUri
                        ? loc
                        : Uri.TryCreate(current, loc, out var resolved) ? resolved : null;
                    if (nextUri is null || !IsSafeRemoteHttpsUri(nextUri))
                        return (null, "Сервер перенаправил загрузку на небезопасный адрес (не внешний HTTPS).");

                    current = nextUri;
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                    return (null, $"HTTP {status} {resp.ReasonPhrase}");

                if (resp.RequestMessage?.RequestUri is { } finalUri && !IsSafeRemoteHttpsUri(finalUri))
                    return (null, "Сервер перенаправил загрузку на небезопасный адрес (не внешний HTTPS).");

                if (resp.Content.Headers.ContentLength is > MaxListBytes)
                    return (null, "Список превышает предел 32 МБ.");

                var text = await ReadLimitedUtf8Async(resp.Content, MaxListBytes, cancellationToken).ConfigureAwait(false);
                return (text, null);
            }

            return (null, "Слишком много перенаправлений при загрузке списка.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, ex.GetBaseException().Message);
        }
    }

    private static async Task<string> ReadLimitedUtf8Async(HttpContent content, int maxBytes, CancellationToken ct)
    {
        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int total = 0;

        while (true)
        {
            using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stallCts.CancelAfter(ReadStallTimeout);

            int read;
            try
            {
                read = await stream.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Сервер списка фильтров перестал отдавать данные.");
            }

            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException("Список превышает предел 32 МБ.");

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static string SanitizeFileId(string id)
    {
        var sb = new StringBuilder(id.Length);
        foreach (char c in id)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? char.ToLowerInvariant(c) : '_');
        return sb.Length == 0 ? "list" : sb.ToString();
    }
}

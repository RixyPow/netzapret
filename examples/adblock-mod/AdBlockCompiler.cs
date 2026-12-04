using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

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

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private readonly object _indexSync = new();
    private HashSet<string> _blockedFromLists = new(StringComparer.Ordinal);
    private HashSet<string> _allowedFromLists = new(StringComparer.Ordinal);
    private HashSet<string> _customBlocked = new(StringComparer.Ordinal);
    private HashSet<string> _userExceptions = new(StringComparer.Ordinal);
    private bool _enabled = true;

    public static string ListsDirectory(string dataDir) => Path.Combine(dataDir, "lists");

    public static string SourceCachePath(string dataDir, string sourceId) =>
        Path.Combine(ListsDirectory(dataDir), SanitizeFileId(sourceId) + ".txt");

    public static string BlockSrsPath(string dataDir) => Path.Combine(dataDir, "adblock.srs");

    public static string AllowSrsPath(string dataDir) => Path.Combine(dataDir, "adblock-allow.srs");

    public static string BlockJsonPath(string dataDir) => Path.Combine(dataDir, "adblock.json");

    public static string AllowJsonPath(string dataDir) => Path.Combine(dataDir, "adblock-allow.json");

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

    /// <summary>
    /// Загружает по HTTPS все включённые источники списков в <c>data\lists\</c>.
    /// При временной недоступности одного источника сохраняет его прошлый кэш и продолжает.
    /// </summary>
    public async Task<(AdBlockSettings UpdatedSettings, int Succeeded, int Failed, string Summary)> FetchSourcesAsync(
        string dataDir,
        AdBlockSettings settings,
        HttpClient httpClient,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(ListsDirectory(dataDir));

        var updatedSources = new List<AdBlockSource>(settings.Sources.Count);
        int succeeded = 0;
        int failed = 0;
        string? firstError = null;

        foreach (var source in settings.Sources)
        {
            if (!source.Enabled)
            {
                updatedSources.Add(source);
                continue;
            }

            if (!Uri.TryCreate(source.Url, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                failed++;
                var err = "Допускаются только адреса https://";
                firstError ??= $"{source.Name}: {err}";
                updatedSources.Add(source with { LastError = err });
                continue;
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.UserAgent.ParseAdd("NetZapret-AdBlockMod/1.0");

                using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");

                if (resp.Content.Headers.ContentLength is > MaxListBytes)
                    throw new InvalidOperationException("Список превышает предел 32 МБ.");

                var text = await ReadLimitedUtf8Async(resp.Content, MaxListBytes, cancellationToken).ConfigureAwait(false);
                var parsed = AdBlockListParser.ParseFilterText(text);

                var cachePath = SourceCachePath(dataDir, source.Id);
                WriteTextAtomic(cachePath, text);

                succeeded++;
                log?.Invoke($"обновлён список «{source.Name}»: {parsed.Blocked.Count} доменов, {parsed.Allowed.Count} исключений");

                updatedSources.Add(source with
                {
                    LastDomainCount = parsed.Blocked.Count,
                    LastFetchedUtc = DateTimeOffset.UtcNow,
                    LastError = null,
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                var msg = ex.GetBaseException().Message;
                firstError ??= $"{source.Name}: {msg}";
                log?.Invoke($"не удалось загрузить «{source.Name}»: {msg}");
                updatedSources.Add(source with { LastError = msg });
            }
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

        return (next, succeeded, failed, summary);
    }

    /// <summary>
    /// Пересобирает оба файла (<c>adblock</c> и <c>adblock-allow</c>) из кэша списков и настроек.
    /// Атомарно заменяет <c>.srs</c> на диске, чтобы <c>sing-box</c> перечитал их без перезапуска.
    /// </summary>
    public AdBlockBuildResult RebuildAll(
        string dataDir,
        AdBlockSettings settings,
        string? singBoxExe = null,
        Action<string>? log = null)
    {
        Directory.CreateDirectory(dataDir);
        singBoxExe ??= FindSingBoxExe();

        var listBlocked = new HashSet<string>(StringComparer.Ordinal);
        var listAllowed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var source in settings.Sources)
        {
            if (!source.Enabled)
                continue;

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

        var combinedBlocked = new HashSet<string>(listBlocked, StringComparer.Ordinal);
        combinedBlocked.UnionWith(customBlocked);

        var combinedAllowed = new HashSet<string>(listAllowed, StringComparer.Ordinal);
        combinedAllowed.UnionWith(userExceptions);

        var collapsedBlocked = AdBlockListParser.CollapseSubdomains(combinedBlocked);
        var collapsedAllowed = AdBlockListParser.CollapseSubdomains(combinedAllowed);

        lock (_indexSync)
        {
            _blockedFromLists = new HashSet<string>(AdBlockListParser.CollapseSubdomains(listBlocked), StringComparer.Ordinal);
            _allowedFromLists = new HashSet<string>(AdBlockListParser.CollapseSubdomains(listAllowed), StringComparer.Ordinal);
            _customBlocked = customBlocked;
            _userExceptions = userExceptions;
            _enabled = settings.Enabled;
        }

        // Если AdBlock выключен — пишем пустой список блокировки, чтобы sing-box
        // горячо снял фильтрацию без перезапуска движков и разрыва VPN.
        var activeBlocked = settings.Enabled ? collapsedBlocked : [];
        var activeAllowed = settings.Enabled ? collapsedAllowed : [];

        return WriteRuleSets(dataDir, activeBlocked, activeAllowed, collapsedBlocked.Count, listAllowed.Count, userExceptions.Count, singBoxExe, log);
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

        HashSet<string> listAllowed;
        int blockedCount;

        lock (_indexSync)
        {
            listAllowed = new HashSet<string>(_allowedFromLists, StringComparer.Ordinal);
            _userExceptions = new HashSet<string>(settings.Exceptions, StringComparer.Ordinal);
            _enabled = settings.Enabled;
            blockedCount = _blockedFromLists.Count + _customBlocked.Count;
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

        var tmpSrs = targetSrsPath + ".tmp";
        try
        {
            if (File.Exists(tmpSrs))
                File.Delete(tmpSrs);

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
                throw new InvalidOperationException($"sing-box compile вернул код {proc.ExitCode}: {(string.IsNullOrEmpty(err) ? std : err)}");

            File.Move(tmpSrs, targetSrsPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmpSrs))
                    File.Delete(tmpSrs);
            }
            catch (Exception)
            {
            }
        }
    }

    private static void WriteSourceJsonAtomic(string targetPath, IReadOnlyList<string> domainSuffixes)
    {
        var rules = new JsonArray();
        if (domainSuffixes.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var d in domainSuffixes)
                arr.Add(d);

            rules.Add(new JsonObject
            {
                ["domain_suffix"] = arr,
            });
        }

        var root = new JsonObject
        {
            ["version"] = 3,
            ["rules"] = rules,
        };

        WriteTextAtomic(targetPath, root.ToJsonString(JsonOptions));
    }

    private static void WriteTextAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void WriteBytesAtomic(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }

    private static async Task<string> ReadLimitedUtf8Async(HttpContent content, int maxBytes, CancellationToken ct)
    {
        using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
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

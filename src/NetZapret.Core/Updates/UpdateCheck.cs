using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetZapret.Core.Updates;

/// <summary>Что известно про доступный выпуск.</summary>
public sealed record ReleaseInfo
{
    public required string Version { get; init; }

    public required string Tag { get; init; }

    /// <summary>Ссылка на архив.</summary>
    public required string ArchiveUrl { get; init; }

    public long ArchiveSize { get; init; }

    /// <summary>SHA-256 архива по GitHub (поле <c>digest</c> файла), строчными; нет — null.</summary>
    public string? ArchiveSha256 { get; init; }

    /// <summary>Описание изменений — то, ради чего человек и решает, обновляться ли.</summary>
    public string? Notes { get; init; }

    public DateTimeOffset? Published { get; init; }
}

/// <summary>
/// Узнаёт, вышла ли версия новее нашей.
/// </summary>
/// <remarks>
/// <para>
/// Толчок был конкретный: правки, чинившие Steam, Roblox и распознавание
/// отказа по стране, дошли не до всех, кто на них жаловался. Обновление
/// целиком ручное, о выпуске человек узнаёт, только если сам зайдёт
/// на страницу релизов, — а не зайдёт, останется на версии без починок.
/// </para>
/// <para>
/// Только проверка и только по спросу. Установка — отдельный шаг с отдельным
/// согласием: подменять работающий обход молча нельзя, человек мог остаться
/// на старой версии намеренно.
/// </para>
/// </remarks>
public static class UpdateCheck
{
    public const string Repository = "RixyPow/netzapret";

    /// <summary>
    /// Спрашивает GitHub про последний выпуск.
    /// </summary>
    /// <returns><c>null</c>, если узнать не удалось.</returns>
    /// <remarks>
    /// Отказ здесь не ошибка программы: сеть может быть закрыта, GitHub
    /// недоступен, лимит запросов исчерпан. Молчание в таком случае честнее
    /// сообщения о поломке — обновление не состоялось, только и всего.
    /// </remarks>
    private static readonly Regex TagFromUrl = new(
        @"/releases/tag/([^/?#\s]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Sha256Hex = new(
        @"\b([0-9a-fA-F]{64})\b",
        RegexOptions.Compiled);

    private static readonly HttpClient SharedHttp = CreateHttpClient(proxy: null, allowAutoRedirect: true);
    private static readonly HttpClient SharedNoRedirectHttp = CreateHttpClient(proxy: null, allowAutoRedirect: false);

    private static HttpClient CreateHttpClient(IWebProxy? proxy, bool allowAutoRedirect, TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = allowAutoRedirect,
        };

        if (proxy is not null)
        {
            handler.Proxy = proxy;
            handler.UseProxy = true;
        }

        var http = new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(proxy is null ? 10 : 15),
            MaxResponseContentBufferSize = 4 * 1024 * 1024,
        };

        // GitHub отклоняет запросы без User-Agent.
        http.DefaultRequestHeaders.Add("User-Agent", "NetZapret");
        http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        return http;
    }

    /// <summary>
    /// Спрашивает GitHub про последний выпуск: сначала напрямую (REST API, затем 302-редирект
    /// <c>/releases/latest</c> без обращения к <c>api.github.com</c>), а при отказе и доступном
    /// туннеле (<paramref name="tunnelProvider"/>) — тем же порядком через <c>health-in</c>.
    /// </summary>
    public static Task<ReleaseInfo?> LatestAsync(
        CancellationToken cancellationToken,
        Func<IWebProxy?>? tunnelProvider = null) =>
        LatestCoreAsync(
            (proxy, redirect) => proxy is null
                ? (redirect ? SharedHttp : SharedNoRedirectHttp)
                : CreateHttpClient(proxy, redirect),
            ownsClient: proxy => proxy is not null,
            tunnelProvider,
            cancellationToken);

    internal static async Task<ReleaseInfo?> LatestCoreAsync(
        Func<IWebProxy?, bool, HttpClient> clientFactory,
        Func<IWebProxy?, bool> ownsClient,
        Func<IWebProxy?>? tunnelProvider,
        CancellationToken cancellationToken)
    {
        var direct = await TryFetchLatestViaClientAsync(clientFactory, ownsClient, proxy: null, cancellationToken)
            .ConfigureAwait(false);

        if (direct is not null)
            return direct;

        var tunnel = SafeResolveTunnel(tunnelProvider);
        if (tunnel is null)
            return null;

        return await TryFetchLatestViaClientAsync(clientFactory, ownsClient, tunnel, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<ReleaseInfo?> TryFetchLatestViaClientAsync(
        Func<IWebProxy?, bool, HttpClient> clientFactory,
        Func<IWebProxy?, bool> ownsClient,
        IWebProxy? proxy,
        CancellationToken cancellationToken)
    {
        var http = clientFactory(proxy, true);
        var noRedirect = clientFactory(proxy, false);
        bool dispose = ownsClient(proxy);

        try
        {
            // 1. Основной путь — REST API: даёт полный чейнджлог, размер и digest.
            try
            {
                var json = await http.GetStringAsync(
                    $"https://api.github.com/repos/{Repository}/releases/latest",
                    cancellationToken).ConfigureAwait(false);

                using var document = JsonDocument.Parse(json);

                if (Read(document.RootElement) is { ArchiveUrl.Length: > 0 } release)
                    return release;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Переходим на резерв без api.github.com (спасает при 403 по лимиту или блокировке API).
            }

            // 2. Резерв без api.github.com — узнаём тег по 302-редиректу /releases/latest.
            return await TryFetchLatestViaRedirectAsync(http, noRedirect, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (dispose)
            {
                http.Dispose();
                if (!ReferenceEquals(noRedirect, http))
                    noRedirect.Dispose();
            }
        }
    }

    private static async Task<ReleaseInfo?> TryFetchLatestViaRedirectAsync(
        HttpClient http,
        HttpClient noRedirect,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await noRedirect.GetAsync(
                $"https://github.com/{Repository}/releases/latest",
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            var location = response.Headers.Location?.ToString();
            if (string.IsNullOrWhiteSpace(location))
                return null;

            var match = TagFromUrl.Match(location);
            if (!match.Success)
                return null;

            var tag = Uri.UnescapeDataString(match.Groups[1].Value);
            var version = tag.TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(version) || Parse(version) is null)
                return null;

            var archiveName = $"NetZapret-{version}.zip";
            var archiveUrl = $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(archiveName)}";
            var htmlUrl = $"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(tag)}";

            // Пробуем вытащить SHA-256 со страницы тега (подвал примечаний).
            string? sha256 = null;
            try
            {
                var html = await http.GetStringAsync(htmlUrl, cancellationToken).ConfigureAwait(false);
                sha256 = ExtractSha256FromText(html, archiveName);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Если страница тега не отдалась, архив всё равно проверим по структуре при распаковке.
            }

            return new ReleaseInfo
            {
                Version = version,
                Tag = tag,
                ArchiveUrl = archiveUrl,
                ArchiveSize = 0,
                ArchiveSha256 = sha256,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Извлекает SHA-256 архива из текста примечаний или HTML страницы тега
    /// (строка вида <c>NetZapret-1.11.0.zip   &lt;64 hex&gt;</c> в подвале выпуска).
    /// </summary>
    internal static string? ExtractSha256FromText(string? text, string archiveName)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(archiveName))
            return null;

        int idx = text.IndexOf(archiveName, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            int start = idx + archiveName.Length;
            int len = Math.Min(120, text.Length - start);
            if (len > 0)
            {
                var m = Sha256Hex.Match(text, start, len);
                if (m.Success)
                    return m.Groups[1].Value.ToLowerInvariant();
            }

            idx = text.IndexOf(archiveName, start, StringComparison.OrdinalIgnoreCase);
        }

        return null;
    }

    /// <summary>
    /// Последние выпуски с их примечаниями — для «Что нового» за все пропущенные версии.
    /// </summary>
    /// <returns>Пусто, если узнать не удалось.</returns>
    /// <remarks>
    /// Владелец 06.10, по образцу Zapret GUI: окно обновления показывает
    /// чейнджлог каждой версии между установленной и новой, а не одной
    /// последней. Выпуски выходят по нескольку в день, и человек с 0.12.0
    /// иначе не узнал бы, что пришло в 0.12.1–0.13.0. Тридцати хватает
    /// с запасом: столько выходит недели за три.
    /// </remarks>
    public static Task<IReadOnlyList<ReleaseInfo>> ReleasesAsync(
        CancellationToken cancellationToken,
        Func<IWebProxy?>? tunnelProvider = null) =>
        ReleasesCoreAsync(
            proxy => proxy is null ? SharedHttp : CreateHttpClient(proxy, allowAutoRedirect: true),
            ownsClient: proxy => proxy is not null,
            tunnelProvider,
            cancellationToken);

    internal static async Task<IReadOnlyList<ReleaseInfo>> ReleasesCoreAsync(
        Func<IWebProxy?, HttpClient> clientFactory,
        Func<IWebProxy?, bool> ownsClient,
        Func<IWebProxy?>? tunnelProvider,
        CancellationToken cancellationToken)
    {
        var direct = await TryFetchReleasesViaClientAsync(clientFactory, ownsClient, proxy: null, cancellationToken)
            .ConfigureAwait(false);

        if (direct.Count > 0)
            return direct;

        var tunnel = SafeResolveTunnel(tunnelProvider);
        if (tunnel is null)
            return [];

        return await TryFetchReleasesViaClientAsync(clientFactory, ownsClient, tunnel, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ReleaseInfo>> TryFetchReleasesViaClientAsync(
        Func<IWebProxy?, HttpClient> clientFactory,
        Func<IWebProxy?, bool> ownsClient,
        IWebProxy? proxy,
        CancellationToken cancellationToken)
    {
        var http = clientFactory(proxy);
        bool dispose = ownsClient(proxy);

        try
        {
            var json = await http.GetStringAsync(
                $"https://api.github.com/repos/{Repository}/releases?per_page=30",
                cancellationToken).ConfigureAwait(false);

            return FromReleases(json);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return [];
        }
        finally
        {
            if (dispose)
                http.Dispose();
        }
    }

    internal static IWebProxy? SafeResolveTunnel(Func<IWebProxy?>? tunnelProvider)
    {
        if (tunnelProvider is null)
            return null;

        try
        {
            return tunnelProvider();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Разбирает ответ GitHub со списком выпусков; черновики и предварительные — мимо.</summary>
    public static IReadOnlyList<ReleaseInfo> FromReleases(string json)
    {
        using var document = JsonDocument.Parse(json);

        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<ReleaseInfo>();

        foreach (var item in document.RootElement.EnumerateArray())
        {
            bool skipped = item.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True
                || item.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;

            if (!skipped && Read(item) is { } release)
                result.Add(release);
        }

        return result;
    }

    /// <summary>
    /// Нижняя граница версий для отката из окна: с 1.5.0 форматы настроек,
    /// подписок и маршрутов совместимы с текущим окном и сохраняются целиком.
    /// </summary>
    public const string MinRollbackVersion = "1.5.0";

    /// <summary>Сколько последних прошлых выпусков предлагать для отката.</summary>
    public const int MaxRollbackVersions = 15;

    /// <summary>
    /// Выпуски новее установленного и не новее найденного — от нового к старому.
    /// </summary>
    public static IReadOnlyList<ReleaseInfo> Between(IEnumerable<ReleaseInfo> releases, string current, string latest) =>
        releases
            .Where(r => IsNewer(r.Version, current) && !IsNewer(r.Version, latest))
            .GroupBy(r => r.Version, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(r => r.Version, Order)
            .ToList();

    /// <summary>
    /// Прошлые стабильные выпуски, пригодные для отката из программы:
    /// строго старше <paramref name="current"/>, не старше <paramref name="minVersion"/>,
    /// с готовым архивом — от свежих к более старым, не больше <paramref name="limit"/>.
    /// </summary>
    public static IReadOnlyList<ReleaseInfo> RollbackCandidates(
        IEnumerable<ReleaseInfo> releases,
        string current,
        string minVersion = MinRollbackVersion,
        int limit = MaxRollbackVersions)
    {
        if (limit <= 0)
            return [];

        return releases
            .Where(r => !string.IsNullOrWhiteSpace(r.ArchiveUrl)
                && IsOlder(r.Version, current)
                && !IsOlder(r.Version, minVersion))
            .GroupBy(r => r.Version, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(r => r.Version, Order)
            .Take(limit)
            .ToList();
    }

    /// <summary>Один выпуск из ответа GitHub; архива нет — пустая ссылка.</summary>
    private static ReleaseInfo? Read(JsonElement root)
    {
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;

        if (tag is null)
            return null;

        string url = string.Empty;
        long size = 0;
        string? sha256 = null;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;

                if (name is null || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    continue;

                url = asset.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String
                    ? u.GetString() ?? string.Empty
                    : string.Empty;
                size = asset.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var parsedSize)
                    ? parsedSize
                    : 0;
                sha256 = Sha256(asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null);
                break;
            }
        }

        return new ReleaseInfo
        {
            Version = tag.TrimStart('v', 'V'),
            Tag = tag,
            ArchiveUrl = url,
            ArchiveSize = size,
            ArchiveSha256 = sha256,
            Notes = root.TryGetProperty("body", out var b) ? b.GetString() : null,
            Published = root.TryGetProperty("published_at", out var p) && p.TryGetDateTimeOffset(out var when)
                ? when
                : null,
        };
    }

    /// <summary>
    /// Хэш из поля <c>digest</c> GitHub («sha256:…») — 64 шестнадцатеричных знака
    /// строчными; другой алгоритм или порча — null, тогда сверяется только размер.
    /// </summary>
    /// <remarks>
    /// GitHub считает хэш файла при загрузке сам (у 1.2.0–1.2.2 поле есть, сверено
    /// 29.10 с <c>distNetZapret-1.2.2.zip</c>). Вики zapret.moe (раздел «virus»,
    /// август 2026) — о поддельных сборках обходов: контрольные суммы спасают,
    /// только если их сверять, а мы сверяли один размер.
    /// </remarks>
    internal static string? Sha256(string? digest)
    {
        const string Prefix = "sha256:";

        if (digest is null || !digest.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var hex = digest[Prefix.Length..].Trim().ToLowerInvariant();

        return hex.Length == 64 && hex.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? hex : null;
    }

    /// <summary>
    /// Новее ли найденный выпуск, чем идущий сейчас.
    /// </summary>
    /// <remarks>
    /// Сравнение по номерам, а не по строкам: «0.10.0» больше «0.9.0», хотя
    /// как строка меньше. Неразобранная версия считается не новее — ошибиться
    /// в эту сторону безопаснее, чем предлагать откат, приняв мусор за номер.
    /// </remarks>
    public static bool IsNewer(string candidate, string current) =>
        Parse(candidate) is { } newer && Parse(current) is { } running && Compare(newer, running) > 0;

    /// <summary>Старше ли выпуск, чем идущий сейчас; неразобранная версия не считается старше.</summary>
    public static bool IsOlder(string candidate, string current) =>
        Parse(candidate) is { } older && Parse(current) is { } running && Compare(older, running) < 0;

    /// <summary>
    /// Порядок версий от старой к новой — для лент выпусков; неразобранные — первыми.
    /// </summary>
    public static IComparer<string> Order { get; } = Comparer<string>.Create((a, b) =>
        (Parse(a), Parse(b)) switch
        {
            ({ } x, { } y) => Compare(x, y),
            (null, null) => 0,
            (null, _) => -1,
            _ => 1,
        });

    /// <summary>
    /// Номер и суффикс предварительной версии: «v1.0.0-pre.1» → (1.0.0, «pre», 1).
    /// </summary>
    /// <remarks>
    /// С 19.10 версия бывает и с суффиксом (владелец: «поменяй версию на pre1
    /// 1.0.0» — записано по SemVer, 1.0.0-pre.1). Прежний разбор брал только
    /// числа и на «0-pre» отказывал: такой выпуск никогда не был бы новее,
    /// а установленный 1.0.0-pre.1 считался бы 1.0.0, и сам 1.0.0 ему не
    /// предложился бы. Метаданные после «+» (хеш коммита у InformationalVersion)
    /// в сравнение не идут.
    /// </remarks>
    private static (Version Number, string? Label, int Step)? Parse(string value)
    {
        var text = value.Trim().TrimStart('v', 'V').Split('+')[0];
        int dash = text.IndexOf('-');
        var number = dash < 0 ? text : text[..dash];

        if (!Version.TryParse(Normalise(number), out var parsed))
            return null;

        if (dash < 0)
            return (parsed, null, 0);

        // «pre.1», «pre1», «rc.2»: буквы — метка, хвостовые цифры — шаг.
        var suffix = text[(dash + 1)..];
        int digits = suffix.Length;

        while (digits > 0 && char.IsAsciiDigit(suffix[digits - 1]))
            digits--;

        var label = suffix[..digits].TrimEnd('.', '-').ToLowerInvariant();
        int step = digits < suffix.Length && int.TryParse(suffix[digits..], out var n) ? n : 0;

        return (parsed, label, step);
    }

    /// <summary>
    /// Числа первыми; при равных числах окончательная новее предварительной
    /// (1.0.0 &gt; 1.0.0-pre.1, как в SemVer), предварительные — по метке и шагу.
    /// </summary>
    private static int Compare((Version Number, string? Label, int Step) a, (Version Number, string? Label, int Step) b)
    {
        int byNumber = a.Number.CompareTo(b.Number);

        if (byNumber != 0)
            return byNumber;

        if (a.Label is null || b.Label is null)
            return (a.Label is null ? 1 : 0) - (b.Label is null ? 1 : 0);

        int byLabel = string.CompareOrdinal(a.Label, b.Label);

        return byLabel != 0 ? byLabel : a.Step.CompareTo(b.Step);
    }

    /// <summary>Приводит «v0.3.2», «1.8» и «0.3.2.0» к 4-компонентному виду, чтобы Version не путал -1 и 0.</summary>
    private static string Normalise(string value)
    {
        var trimmed = value.Trim().TrimStart('v', 'V');
        var parts = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
            return trimmed;

        // В .NET Version(1, 8) имеет Build=-1, Revision=-1 и считается МЕНЬШЕ Version(1, 8, 0).
        // Добиваем нулями до 4 компонент, чтобы «1.8» и «1.8.0» сравнивались как равные.
        var padded = new string[4];
        for (int i = 0; i < 4; i++)
            padded[i] = i < parts.Length ? parts[i] : "0";

        return string.Join('.', padded);
    }

    /// <summary>Версия, которая работает прямо сейчас.</summary>
    public static string Current
    {
        get
        {
            // InformationalVersion несёт суффикс («1.0.0-pre.1»), а номер сборки —
            // только числа: по нему 1.0.0-pre.1 выглядел бы как 1.0.0, и сам 1.0.0
            // не предложился бы обновлением.
            var informational = typeof(UpdateCheck).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion.Split('+')[0];

            if (!string.IsNullOrWhiteSpace(informational) && Parse(informational) is not null)
                return informational;

            var version = typeof(UpdateCheck).Assembly.GetName().Version;
            return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }
}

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

    /// <summary>Страница выпуска в браузере (GitHub или зеркало Codeberg); <c>null</c> — по умолчанию GitHub.</summary>
    public string? PageUrl { get; init; }

    /// <summary>Площадка, с которой получены сведения о выпуске («GitHub» или «Codeberg»).</summary>
    public string Source { get; init; } = "GitHub";

    /// <summary>Запасные HTTPS-ссылки на тот же архив (например, на зеркале Codeberg).</summary>
    public IReadOnlyList<string> FallbackArchiveUrls { get; init; } = [];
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

    public const string MirrorHost = "codeberg.org";

    public const string MirrorRepository = "RixyPow/netzapret";

    public static string BuildGitHubArchiveUrl(string tag, string archiveName) =>
        $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(archiveName)}";

    public static string BuildCodebergArchiveUrl(string tag, string archiveName) =>
        $"https://{MirrorHost}/{MirrorRepository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(archiveName)}";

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

    private static readonly HttpClient SharedHttp = CreateHttpClient(proxy: null, allowAutoRedirect: false);
    private static readonly HttpClient SharedNoRedirectHttp = CreateHttpClient(proxy: null, allowAutoRedirect: false);

    private static HttpClient CreateHttpClient(IWebProxy? proxy, bool allowAutoRedirect, TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // Редиректы обрабатываются вручную с запретом понижения HTTPS -> HTTP и SSRF.
            AllowAutoRedirect = false,
        };

        var http = new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(proxy is null ? 10 : 15),
            MaxResponseContentBufferSize = MaxResponseBytes,
        };

        // GitHub отклоняет запросы без User-Agent.
        http.DefaultRequestHeaders.Add("User-Agent", "NetZapret");
        http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        return http;
    }

    private const int MaxRedirects = 5;
    internal const int MaxResponseBytes = 4 * 1024 * 1024;

    internal static async Task<string> GetStringSafeHttpsAsync(
        HttpClient http,
        string url,
        CancellationToken cancellationToken,
        string? acceptHeader = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var current)
            || !string.Equals(current.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !UpdateDownloader.IsPublicRedirectHost(current))
        {
            throw new InvalidOperationException("Запрос обновлений допускается только по внешнему HTTPS.");
        }

        var expectedHost = current.IdnHost;

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (!string.IsNullOrEmpty(acceptHeader))
                request.Headers.TryAddWithoutValidation("Accept", acceptHeader);

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                && response.Headers.Location is { } location)
            {
                if (hop == MaxRedirects)
                    throw new HttpRequestException("Слишком много перенаправлений при проверке обновлений.");

                var next = location.IsAbsoluteUri
                    ? location
                    : Uri.TryCreate(current, location, out var resolved) ? resolved : null;

                // Метаданные релизов и страница тега не имеют права перенаправлять на сторонний домен.
                if (next is null
                    || !string.Equals(next.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    || !UpdateDownloader.IsPublicRedirectHost(next)
                    || !string.Equals(next.IdnHost, expectedHost, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Перенаправление проверки обновлений на небезопасный или сторонний адрес отклонено.");
                }

                current = next;
                continue;
            }

            response.EnsureSuccessStatusCode();

            if (response.RequestMessage?.RequestUri is { } finalUri
                && (!string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    || !UpdateDownloader.IsPublicRedirectHost(finalUri)
                    || !string.Equals(finalUri.IdnHost, expectedHost, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("Перенаправление проверки обновлений на небезопасный или сторонний адрес отклонено.");
            }

            return await ReadLimitedStringAsync(response.Content, MaxResponseBytes, cancellationToken)
                .ConfigureAwait(false);
        }

        throw new HttpRequestException("Слишком много перенаправлений при проверке обновлений.");
    }

    private static async Task<string> ReadLimitedStringAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
            throw new InvalidDataException($"Ответ сервера обновлений ({contentLength} Б) превышает лимит {maxBytes} Б.");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var bufferStream = new MemoryStream();
        var chunk = new byte[16384];
        int total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
                break;

            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"Ответ сервера обновлений превышает лимит {maxBytes} Б.");

            bufferStream.Write(chunk, 0, read);
        }

        bufferStream.Position = 0;
        var encoding = ResolveEncoding(content.Headers.ContentType?.CharSet);
        using var reader = new StreamReader(bufferStream, encoding, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static System.Text.Encoding ResolveEncoding(string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return System.Text.Encoding.GetEncoding(charset.Trim().Trim('"'));
            }
            catch (ArgumentException)
            {
            }
        }

        return System.Text.Encoding.UTF8;
    }

    /// <summary>
    /// Спрашивает последний выпуск: сначала напрямую (GitHub API → GitHub 302 → зеркало Codeberg API → Codeberg 303),
    /// а при отказе и доступном туннеле (<paramref name="tunnelProvider"/>) — тем же порядком через <c>health-in</c>.
    /// К зеркалу Codeberg обращение идёт только если GitHub не ответил.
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
            // 1. Основной путь — GitHub REST API: даёт полный чейнджлог, размер и digest.
            try
            {
                var json = await GetStringSafeHttpsAsync(
                    http,
                    $"https://api.github.com/repos/{Repository}/releases/latest",
                    cancellationToken).ConfigureAwait(false);

                using var document = JsonDocument.Parse(json);

                if (!IsDraftOrPrerelease(document.RootElement)
                    && Read(document.RootElement, source: "GitHub") is { ArchiveUrl.Length: > 0 } release)
                {
                    return release;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Переходим на резерв без api.github.com (спасает при 403 по лимиту или блокировке API).
            }

            // 2. Резерв без api.github.com — узнаём тег по 302-редиректу github.com/.../releases/latest.
            var viaGitHubRedirect = await TryFetchLatestViaRedirectAsync(
                http, noRedirect, host: "github.com", repo: Repository, source: "GitHub", cancellationToken)
                .ConfigureAwait(false);
            if (viaGitHubRedirect is not null)
                return viaGitHubRedirect;

            // 3. Зеркало Codeberg REST API (формат Forgejo/Gitea совпадает с GitHub API).
            try
            {
                var json = await GetJsonAsync(
                    http,
                    $"https://{MirrorHost}/api/v1/repos/{MirrorRepository}/releases/latest",
                    cancellationToken).ConfigureAwait(false);

                using var document = JsonDocument.Parse(json);

                if (!IsDraftOrPrerelease(document.RootElement)
                    && Read(document.RootElement, source: "Codeberg") is { ArchiveUrl.Length: > 0 } mirrorRelease)
                {
                    return mirrorRelease;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Пробуем 303-редирект на самом Codeberg.
            }

            // 4. Резерв без API Codeberg — 303-редирект /releases/latest на Codeberg.
            return await TryFetchLatestViaRedirectAsync(
                http, noRedirect, host: MirrorHost, repo: MirrorRepository, source: "Codeberg", cancellationToken)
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

    private static Task<string> GetJsonAsync(HttpClient http, string url, CancellationToken cancellationToken) =>
        GetStringSafeHttpsAsync(http, url, cancellationToken, acceptHeader: "application/json");

    private static async Task<ReleaseInfo?> TryFetchLatestViaRedirectAsync(
        HttpClient http,
        HttpClient noRedirect,
        string host,
        string repo,
        string source,
        CancellationToken cancellationToken)
    {
        try
        {
            var latestUri = new Uri($"https://{host}/{repo}/releases/latest");
            using var response = await noRedirect.GetAsync(
                latestUri,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            var location = response.Headers.Location;
            if (location is null)
                return null;

            var resolved = location.IsAbsoluteUri
                ? location
                : Uri.TryCreate(latestUri, location, out var combined) ? combined : null;

            // Редирект обязан оставаться на том же HTTPS-хосте и в том же репозитории.
            if (resolved is null
                || !string.Equals(resolved.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(resolved.Host, host, StringComparison.OrdinalIgnoreCase)
                || !resolved.AbsolutePath.StartsWith($"/{repo}/releases/tag/", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var match = TagFromUrl.Match(resolved.AbsolutePath);
            if (!match.Success)
                return null;

            var tag = Uri.UnescapeDataString(match.Groups[1].Value);
            var version = tag.TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(version) || Parse(version) is null)
                return null;

            var archiveName = $"NetZapret-{version}.zip";
            var archiveUrl = $"https://{host}/{repo}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(archiveName)}";
            var htmlUrl = $"https://{host}/{repo}/releases/tag/{Uri.EscapeDataString(tag)}";

            // Пробуем вытащить SHA-256 со страницы тега (подвал примечаний).
            string? sha256 = null;
            try
            {
                var html = await GetStringSafeHttpsAsync(http, htmlUrl, cancellationToken).ConfigureAwait(false);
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

            IReadOnlyList<string> fallbacks = string.Equals(source, "Codeberg", StringComparison.OrdinalIgnoreCase)
                ? [BuildGitHubArchiveUrl(tag, archiveName)]
                : [BuildCodebergArchiveUrl(tag, archiveName)];

            return new ReleaseInfo
            {
                Version = version,
                Tag = tag,
                ArchiveUrl = archiveUrl,
                ArchiveSize = 0,
                ArchiveSha256 = sha256,
                PageUrl = htmlUrl,
                Source = source,
                FallbackArchiveUrls = fallbacks,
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
            // 1. Основной путь — GitHub REST API.
            try
            {
                var json = await GetStringSafeHttpsAsync(
                    http,
                    $"https://api.github.com/repos/{Repository}/releases?per_page=30",
                    cancellationToken).ConfigureAwait(false);

                var github = FromReleases(json, source: "GitHub");
                if (github.Count > 0)
                    return github;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Переходим на зеркало Codeberg.
            }

            // 2. Зеркало Codeberg (Forgejo API использует параметр limit вместо per_page).
            try
            {
                var json = await GetJsonAsync(
                    http,
                    $"https://{MirrorHost}/api/v1/repos/{MirrorRepository}/releases?limit=30",
                    cancellationToken).ConfigureAwait(false);

                return FromReleases(json, source: "Codeberg");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return [];
            }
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
    public static IReadOnlyList<ReleaseInfo> FromReleases(string json) => FromReleases(json, source: "GitHub");

    /// <summary>Разбирает ответ GitHub или Codeberg со списком выпусков; черновики и предварительные — мимо.</summary>
    public static IReadOnlyList<ReleaseInfo> FromReleases(string json, string source)
    {
        using var document = JsonDocument.Parse(json);

        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<ReleaseInfo>();

        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (!IsDraftOrPrerelease(item) && Read(item, source) is { } release)
                result.Add(release);
        }

        return result;
    }

    private static bool IsDraftOrPrerelease(JsonElement item) =>
        (item.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True)
        || (item.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True);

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

    /// <summary>Один выпуск из ответа GitHub или Codeberg; архива нет — пустая ссылка.</summary>
    private static ReleaseInfo? Read(JsonElement root, string source = "GitHub")
    {
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;

        if (tag is null)
            return null;

        var notes = root.TryGetProperty("body", out var b) ? b.GetString() : null;
        string url = string.Empty;
        string? archiveName = null;
        long size = 0;
        string? sha256 = null;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;

                if (name is null || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    continue;

                var rawUrl = asset.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String
                    ? u.GetString() ?? string.Empty
                    : string.Empty;

                if (rawUrl.Length > 0 && !IsSafeHttpsUrl(rawUrl))
                    continue;

                archiveName = name;
                url = rawUrl;
                size = asset.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var parsedSize)
                    ? parsedSize
                    : 0;
                sha256 = Sha256(asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null)
                    ?? ExtractSha256FromText(notes, name);
                break;
            }
        }

        bool isCodeberg = string.Equals(source, "Codeberg", StringComparison.OrdinalIgnoreCase);
        var host = isCodeberg ? MirrorHost : "github.com";
        var repo = isCodeberg ? MirrorRepository : Repository;
        var expectedPrefix = $"https://{host}/{repo}/";
        var rawHtmlUrl = root.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String
            ? h.GetString()
            : null;
        var pageUrl = !string.IsNullOrWhiteSpace(rawHtmlUrl)
            && rawHtmlUrl.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)
            ? rawHtmlUrl
            : $"https://{host}/{repo}/releases/tag/{Uri.EscapeDataString(tag)}";

        IReadOnlyList<string> fallbacks = archiveName is not null && url.Length > 0
            ? [isCodeberg ? BuildGitHubArchiveUrl(tag, archiveName) : BuildCodebergArchiveUrl(tag, archiveName)]
            : [];

        return new ReleaseInfo
        {
            Version = tag.TrimStart('v', 'V'),
            Tag = tag,
            ArchiveUrl = url,
            ArchiveSize = size,
            ArchiveSha256 = sha256,
            Notes = notes,
            Published = root.TryGetProperty("published_at", out var p) && p.TryGetDateTimeOffset(out var when)
                ? when
                : null,
            PageUrl = pageUrl,
            Source = isCodeberg ? "Codeberg" : "GitHub",
            FallbackArchiveUrls = fallbacks,
        };
    }

    private static bool IsSafeHttpsUrl(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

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

    /// <summary>Проверяет, является ли строка корректным номером версии (например, <c>1.14.0</c> или <c>1.14</c>).</summary>
    public static bool IsValidVersion(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Parse(value) is not null;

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
        int step = 0;
        if (digits < suffix.Length)
        {
            if (!int.TryParse(suffix[digits..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out step))
                return null;
        }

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
        var parts = trimmed.Split('.');

        if (parts.Length is 0 or > 4 || parts.Any(p => p.Length == 0))
            return string.Empty;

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

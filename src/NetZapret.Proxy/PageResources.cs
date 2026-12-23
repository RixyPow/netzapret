using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using NetZapret.Core.Connections;

namespace NetZapret.Proxy;

/// <summary>Роль стороннего ресурса, найденного в разметке страницы.</summary>
public enum PageResourceKind
{
    /// <summary>Скрипт (<c>&lt;script src&gt;</c> или <c>modulepreload</c>).</summary>
    Script,

    /// <summary>Стили и шрифты (<c>&lt;link rel="stylesheet"&gt;</c>).</summary>
    Style,

    /// <summary>Встроенный фрейм (<c>&lt;iframe src&gt;</c> — плееры, капчи, виджеты).</summary>
    Frame,

    /// <summary>Картинки, видео, аудио (<c>&lt;img&gt;</c>, <c>&lt;source&gt;</c>, <c>&lt;video&gt;</c>, <c>&lt;audio&gt;</c>).</summary>
    Media,

    /// <summary>Предварительное подключение (<c>preload</c>, <c>preconnect</c>, <c>dns-prefetch</c>).</summary>
    Hint,
}

/// <summary>Один сторонний домен, найденный в HTML главной страницы.</summary>
/// <param name="Host">Конкретный хост из ссылки — именно его проверяет <see cref="BlockCheck"/>.</param>
/// <param name="Kind">Главная роль ресурса (если встретился в нескольких тегах — самая критичная).</param>
/// <param name="Occurrences">Сколько ссылок на странице ведут на этот хост/зону.</param>
/// <param name="SampleUrl">
/// Пример конкретного URL ресурса с путём (не корень <c>/</c>), чтобы перепроверить
/// CDN, отвечающий 403 на корневой запрос <c>GET /</c>.
/// </param>
public sealed record PageResourceRef(
    string Host,
    PageResourceKind Kind,
    int Occurrences = 1,
    string? SampleUrl = null)
{
    public string KindLabel => Kind switch
    {
        PageResourceKind.Script => "скрипты",
        PageResourceKind.Style => "стили",
        PageResourceKind.Frame => "встройки",
        PageResourceKind.Media => "медиа",
        _ => "ресурсы",
    };
}

/// <summary>Результат разбора разметки страницы на сторонние ресурсы.</summary>
public sealed record PageResourceList(
    IReadOnlyList<PageResourceRef> Resources,
    int TotalFound,
    int SkippedTrackers);

/// <summary>Проверенный сторонний ресурс страницы.</summary>
public sealed record PageResourceCheck(
    string Host,
    PageResourceKind Kind,
    int Occurrences,
    TargetReport Report)
{
    public string KindLabel => Kind switch
    {
        PageResourceKind.Script => "скрипты",
        PageResourceKind.Style => "стили",
        PageResourceKind.Frame => "встройки",
        PageResourceKind.Media => "медиа",
        _ => "ресурсы",
    };

    /// <summary>
    /// Ресурс закрыт или работает с ограничениями и его есть смысл чинить.
    /// <see cref="BlockKind.Forbidden"/> (403 на корне <c>/</c> без отказа по стране)
    /// для сторонних CDN и S3/CloudFront — нормальное запрещение листинга, не блокировка.
    /// </summary>
    public bool Broken => Report.Actionable
        && Report.Kind != BlockKind.Forbidden
        && Report.Reach is Reach.Closed or Reach.Limited;
}

/// <summary>Итог проверки сторонних ресурсов страницы.</summary>
public sealed record PageResourcesReport(
    string Host,
    string FinalHost,
    IReadOnlyList<PageResourceCheck> Items,
    int TotalFound,
    int SkippedTrackers,
    string? PageError = null)
{
    public IReadOnlyList<PageResourceCheck> Broken =>
        Items.Where(i => i.Broken).ToList();

    public int OpenCount => Items.Count(i => !i.Broken);

    public bool HasProblems => Items.Any(i => i.Broken);
}

/// <summary>
/// Проверяет сторонние домены, которые тянет главная страница сайта
/// (скрипты, стили, картинки, фреймы) — первый уровень HTML без обхода ссылок.
/// </summary>
/// <remarks>
/// Решает случай «сайт отвечает 200, но открывается криво»: сама страница
/// проходит, а картинки, шрифты, капча или скрипты лежат на другом домене
/// (например, <c>image.tmdb.org</c> у <c>seriesgraph.com</c>). Известные
/// счётчики и рекламные сети отсеиваются заранее, чтобы не предлагать
/// пользователю «чинить» трекеры.
/// </remarks>
public static partial class PageResources
{
    /// <summary>Сколько сторонних доменов проверять за один прогон.</summary>
    public const int DefaultLimit = 12;

    /// <summary>Сколько проверок запускать параллельно — меньше, чем в полном блокчеке, чтобы не будить ТСПУ.</summary>
    private const int Concurrency = 4;

    /// <summary>
    /// Сколько байт HTML читать: современные SSR-страницы (YouTube ~960 КБ,
    /// GitHub и SeriesGraph ~540 КБ) держат часть скриптов и встроек во второй половине.
    /// </summary>
    private const int HtmlLimit = 1024 * 1024;

    /// <summary>Сколько байт читать при допроверке конкретного файла на CDN с 403 на корне (выше окна заморозки 16–26 КБ).</summary>
    private const int SampleAssetLimit = 64 * 1024;

    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SampleIdleTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Полноценный браузерный User-Agent: на урезанную строку без Chrome/Safari
    /// YouTube отдаёт пустую заглушку без ссылок на скрипты и ресурсы (замер 10.12).
    /// </summary>
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    /// <summary>
    /// Извлекает сторонние хосты из HTML 1-го уровня, отсеивая трекеры и рекламу,
    /// и сортирует по важности (скрипты и стили первыми).
    /// </summary>
    public static PageResourceList Extract(string pageHost, string html, int limit = DefaultLimit)
    {
        if (string.IsNullOrWhiteSpace(pageHost) || string.IsNullOrWhiteSpace(html) || limit <= 0)
            return new([], 0, 0);

        var cleanPageHost = pageHost.Trim().TrimEnd('.');
        if (!Uri.TryCreate($"https://{cleanPageHost}/", UriKind.Absolute, out var baseUri))
            return new([], 0, 0);

        var barePage = StripWww(cleanPageHost.ToLowerInvariant());

        // Вырезаем HTML-комментарии (в т. ч. условные <!--[if lt IE 9]>), чтобы
        // старые отключённые скрипты и CDN не съедали слоты и не звали чинить мёртвые домены.
        string cleanHtml;
        try
        {
            cleanHtml = HtmlComments().Replace(html, " ");
        }
        catch (RegexMatchTimeoutException)
        {
            cleanHtml = html;
        }

        var byKey = new Dictionary<string, (string Host, PageResourceKind Kind, int Count, string? SampleUrl)>(StringComparer.OrdinalIgnoreCase);
        var trackerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Collect(string raw, PageResourceKind kind)
        {
            var parsed = ExtractUri(baseUri, raw);
            if (parsed is null)
                return;

            var (host, sampleUrl) = parsed.Value;

            // Саму страницу (и её www-пару) не дублируем — она уже проверена.
            if (StripWww(host).Equals(barePage, StringComparison.OrdinalIgnoreCase))
                return;

            if (IsTracker(host))
            {
                trackerKeys.Add(DedupKey(host, barePage));
                return;
            }

            var key = DedupKey(host, barePage);

            if (byKey.TryGetValue(key, out var prev))
            {
                var betterKind = kind < prev.Kind ? kind : prev.Kind;
                // Если ранее был только preconnect без SampleUrl (например i1.ytimg.com),
                // а на другом шарде той же зоны нашёлся реальный файл (i2.ytimg.com/...),
                // переходим на шард с файлом — иначе допроверка 403 CDN не сработает.
                var chosenHost = prev.Host;
                var keptSample = prev.SampleUrl;
                if (keptSample is null && sampleUrl is not null)
                {
                    chosenHost = host;
                    keptSample = sampleUrl;
                }

                byKey[key] = (chosenHost, betterKind, prev.Count + 1, keptSample);
            }
            else
            {
                byKey[key] = (host, kind, 1, sampleUrl);
            }
        }

        try
        {
            // 1. Скрипты.
            foreach (Match m in ScriptSrc().Matches(cleanHtml))
                Collect(m.Groups[1].Value, PageResourceKind.Script);

            // 2. <link rel=... href=...> — стили, предзагрузка модулей, preconnect.
            foreach (Match m in LinkTag().Matches(cleanHtml))
            {
                var tag = m.Value;
                var href = HrefAttr().Match(tag);
                if (!href.Success)
                    continue;

                if (ModulePreloadRel().IsMatch(tag))
                    Collect(href.Groups[1].Value, PageResourceKind.Script);
                else if (StylesheetRel().IsMatch(tag))
                    Collect(href.Groups[1].Value, PageResourceKind.Style);
                else if (PreloadOrConnectRel().IsMatch(tag))
                    Collect(href.Groups[1].Value, PageResourceKind.Hint);
            }

            // 3. Фреймы (плееры, капчи, виджеты).
            foreach (Match m in IframeSrc().Matches(cleanHtml))
                Collect(m.Groups[1].Value, PageResourceKind.Frame);

            // 4. Медиа: img/source/video/audio (src, srcset, poster).
            foreach (Match m in MediaSrc().Matches(cleanHtml))
                Collect(m.Groups[1].Value, PageResourceKind.Media);

            foreach (Match m in MediaPoster().Matches(cleanHtml))
                Collect(m.Groups[1].Value, PageResourceKind.Media);

            foreach (Match m in SrcSetAttr().Matches(cleanHtml))
            {
                foreach (var part in m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var url = part.Split(' ', '\t', '\r', '\n')[0];
                    if (url.Length > 0)
                        Collect(url, PageResourceKind.Media);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Аномальная разметка с катастрофическим откатом — возвращаем уже найденные ресурсы.
        }

        AddSteamAkamaiMirrors(byKey);

        var ordered = byKey.Values
            .OrderBy(v => v.Kind)
            .ThenByDescending(v => v.Count)
            .ThenBy(v => v.Host, StringComparer.OrdinalIgnoreCase)
            .Select(v => new PageResourceRef(v.Host, v.Kind, v.Count, v.SampleUrl))
            .ToList();

        var capped = ordered.Count <= limit ? ordered : ordered.Take(limit).ToList();
        return new PageResourceList(capped, ordered.Count, trackerKeys.Count);
    }

    /// <summary>
    /// Если страница Steam без браузерных кук отдала Fastly CDN
    /// (<c>store/shared/community.fastly.steamstatic.com</c>), дописывает
    /// парные хосты Akamai — в браузере Steam часто закрепляет именно Akamai,
    /// и его пулы могут не отвечать при живом Fastly (замер 15.12).
    /// </summary>
    private static void AddSteamAkamaiMirrors(
        Dictionary<string, (string Host, PageResourceKind Kind, int Count, string? SampleUrl)> byKey)
    {
        const string fastlySuffix = ".fastly.steamstatic.com";
        const string akamaiSuffix = ".akamai.steamstatic.com";

        var mirrors = new List<(string Key, string Host, PageResourceKind Kind, string? SampleUrl)>();

        foreach (var entry in byKey.Values)
        {
            if (!entry.Host.EndsWith(fastlySuffix, StringComparison.OrdinalIgnoreCase))
                continue;

            var prefix = entry.Host[..^fastlySuffix.Length];
            if (!prefix.Equals("store", StringComparison.OrdinalIgnoreCase)
                && !prefix.Equals("shared", StringComparison.OrdinalIgnoreCase)
                && !prefix.Equals("community", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var mirrorHost = prefix + akamaiSuffix;
            if (byKey.ContainsKey(mirrorHost))
                continue;

            string? mirrorSample = entry.SampleUrl is { Length: > 0 } url
                ? url.Replace(fastlySuffix, akamaiSuffix, StringComparison.OrdinalIgnoreCase)
                    .Replace("_cdn=fastly", "_cdn=akamai", StringComparison.OrdinalIgnoreCase)
                : null;

            mirrors.Add((mirrorHost, mirrorHost, entry.Kind, mirrorSample));
        }

        foreach (var m in mirrors)
            byKey.TryAdd(m.Key, (m.Host, m.Kind, 1, m.SampleUrl));
    }

    /// <summary>
    /// Скачивает главную страницу <paramref name="host"/> и проверяет найденные
    /// сторонние ресурсы через <see cref="BlockCheck.CheckAsync"/>.
    /// </summary>
    /// <param name="throughTunnelFor">
    /// Определяет для каждого хоста, должен ли он по правилам идти через туннель
    /// (для точной маркировки <see cref="TargetReport.ExpectedTunnel"/>).
    /// </param>
    public static Task<PageResourcesReport> ScanAsync(
        string host,
        Func<string, bool>? throughTunnelFor = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        int limit = DefaultLimit) =>
        ScanAsync(host, throughTunnelFor, progress, cancellationToken, limit, session: null);

    /// <summary>
    /// Перегрузка <see cref="ScanAsync(string, Func{string, bool}?, IProgress{string}?, CancellationToken, int)"/>
    /// с переданной сессией <see cref="BlockCheck.Session"/> для кэширования проб по общим IP и сверки <c>NotHttps</c>.
    /// </summary>
    public static async Task<PageResourcesReport> ScanAsync(
        string host,
        Func<string, bool>? throughTunnelFor,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        int limit,
        BlockCheck.Session? session)
    {
        var clean = host.Trim().ToLowerInvariant().TrimEnd('.');
        progress?.Report($"Загружаю страницу {clean}…");

        var (html, finalHost, error) = await FetchHtmlAsync(clean, cancellationToken).ConfigureAwait(false);
        if (html is null)
            return new PageResourcesReport(clean, finalHost ?? clean, [], 0, 0, error ?? "страницу не удалось прочитать");

        var effectiveHost = finalHost ?? clean;
        var extracted = Extract(effectiveHost, html, limit);

        if (extracted.Resources.Count == 0)
        {
            if (LooksLikeBotChallenge(html))
            {
                return new PageResourcesReport(
                    clean, effectiveHost, [], 0, extracted.SkippedTrackers,
                    "страница ответила проверкой на робота — список её ресурсов недоступен");
            }

            return new PageResourcesReport(clean, effectiveHost, [], 0, extracted.SkippedTrackers);
        }

        progress?.Report($"Проверяю сторонние ресурсы ({extracted.Resources.Count})…");

        // Общая сессия блокчека на прогон ресурсов: если несколько доменов сидят на одном IP CDN,
        // пробы чужих имён (example.com / 4pda.to) и короткого приветствия выполняются один раз на IP.
        var checkSession = session ?? new BlockCheck.Session(cancellationToken);

        var results = new PageResourceCheck?[extracted.Resources.Count];
        using var gate = new SemaphoreSlim(Concurrency);
        int done = 0;

        var tasks = extracted.Resources.Select(async (res, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                bool tunnel = throughTunnelFor?.Invoke(res.Host) ?? false;
                var report = await BlockCheck.CheckAsync(res.Host, null, cancellationToken, throughTunnel: tunnel, session: checkSession)
                    .ConfigureAwait(false);

                // CDN и S3/CloudFront часто отдают 403 на корне GET /, хотя сам файл из HTML
                // отдаётся с кодом 200 (замер 10.12: static.itch.io, cdn.discordapp.com,
                // artworks.thetvdb.com, cloudfront.net). Если есть конкретный URL ресурса —
                // допроверяем его: подтверждаем 200 или ловим заморозку потока > 16 КБ.
                if (report.Kind == BlockKind.Forbidden && res.SampleUrl is { Length: > 0 } sampleUrl)
                {
                    report = await VerifySampleAssetAsync(report, sampleUrl, effectiveHost, cancellationToken)
                        .ConfigureAwait(false);
                }

                results[index] = new PageResourceCheck(res.Host, res.Kind, res.Occurrences, report);

                int now = Interlocked.Increment(ref done);
                progress?.Report($"Проверено ресурсов: {now} из {extracted.Resources.Count}…");
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Сломанные — первыми, дальше рабочие в порядке важности и частоты.
        var ordered = results
            .Where(r => r is not null)
            .Select(r => r!)
            .OrderByDescending(r => r.Broken)
            .ThenBy(r => !r.Broken ? 2 : r.Report.Reach == Reach.Closed ? 0 : 1)
            .ThenBy(r => r.Kind)
            .ThenByDescending(r => r.Occurrences)
            .ToList();

        return new PageResourcesReport(clean, effectiveHost, ordered, extracted.TotalFound, extracted.SkippedTrackers);
    }

    /// <summary>Относится ли домен к известным счётчикам, рекламе и телеметрии.</summary>
    public static bool IsTracker(string host)
    {
        var h = host.Trim().ToLowerInvariant().TrimEnd('.');
        if (h.Length == 0)
            return false;

        foreach (var suffix in TrackerDomains)
        {
            if (h.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                || h.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<(string? Html, string? FinalHost, string? Error)> FetchHtmlAsync(
        string host,
        CancellationToken cancellationToken)
    {
        using var handler = CreateSafeHandler(TimeSpan.FromSeconds(5));

        using var client = new HttpClient(handler)
        {
            Timeout = FetchTimeout,
            MaxResponseContentBufferSize = HtmlLimit,
        };

        try
        {
            var initialUri = new Uri($"https://{host}/");
            using var response = await SendFollowingSafeRedirectsAsync(
                client,
                initialUri,
                maxRedirects: 3,
                configure: req =>
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
                    req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                    req.Headers.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,en;q=0.8");
                },
                cancellationToken).ConfigureAwait(false);

            var finalHost = response.RequestMessage?.RequestUri?.IdnHost?.ToLowerInvariant().TrimEnd('.') ?? host;
            int status = (int)response.StatusCode;

            if (status is >= 300 and < 400)
                return (null, finalHost, $"слишком много переадресаций (код {status}) — список ресурсов не получен");

            if (status >= 400)
            {
                // Не парсим страницу ошибки/капчи 403/503 как «0 сторонних ресурсов» (замер 10.12: fandom.com, canva.com).
                var snippet = await ReadSnippetAsync(response.Content, 16 * 1024, cancellationToken).ConfigureAwait(false);
                var reason = LooksLikeBotChallenge(snippet)
                    ? $"страница ответила проверкой на робота (код {status}) — список её ресурсов недоступен"
                    : $"страница ответила кодом {status} — получить список её ресурсов не удалось";
                return (null, finalHost, reason);
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;

            if (mediaType is not null
                && !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)
                && !mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase))
            {
                return (null, finalHost, $"ответ не HTML ({mediaType}) — сторонних ресурсов в разметке нет");
            }

            var text = await ReadSnippetAsync(response.Content, HtmlLimit, cancellationToken).ConfigureAwait(false);
            return (text, finalHost, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (null, host, $"страница не ответила за {(int)FetchTimeout.TotalSeconds} с");
        }
        catch (Exception ex)
        {
            return (null, host, $"не удалось загрузить HTML ({ex.GetBaseException().Message})");
        }
    }

    private static async Task<string> ReadSnippetAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[16 * 1024];
        using var memory = new MemoryStream();

        while (memory.Length < limit)
        {
            int read = await stream.ReadAsync(
                buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - memory.Length)),
                cancellationToken).ConfigureAwait(false);

            if (read <= 0)
                break;

            memory.Write(buffer, 0, read);
        }

        return System.Text.Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    private static async Task<TargetReport> VerifySampleAssetAsync(
        TargetReport original,
        string sampleUrl,
        string pageHost,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(sampleUrl, UriKind.Absolute, out var initialUri)
            || (initialUri.Scheme != Uri.UriSchemeHttps && initialUri.Scheme != Uri.UriSchemeHttp))
        {
            return original;
        }

        using var handler = CreateSafeHandler(SampleTimeout);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(SampleTimeout);

        int received = 0;
        bool readingBody = false;

        try
        {
            using var response = await SendFollowingSafeRedirectsAsync(
                client,
                initialUri,
                maxRedirects: 2,
                configure: req =>
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
                    req.Headers.TryAddWithoutValidation("Accept", "*/*");
                    req.Headers.TryAddWithoutValidation("Referer", $"https://{pageHost}/");
                },
                linked.Token).ConfigureAwait(false);

            int status = (int)response.StatusCode;
            Uri? location = null;
            if (response.Headers.Location is { } rawLoc)
            {
                if (rawLoc.IsAbsoluteUri)
                    location = rawLoc;
                else if (response.RequestMessage?.RequestUri is { } baseReqUri)
                    Uri.TryCreate(baseReqUri, rawLoc, out location);
            }

            string? bodySnippet = status == 403
                ? await ReadSnippetAsync(response.Content, 16 * 1024, linked.Token).ConfigureAwait(false)
                : null;

            if (BlockCheck.DetectGeoRefusal(status, location, bodySnippet) is { } geoRefusal)
            {
                return original with
                {
                    Kind = BlockKind.GeoBlock,
                    Data = original.Data with { Ok = false, Refused = true, Forbidden = false, StatusCode = status, Detail = geoRefusal },
                };
            }

            // Незавершённая цепочка редиректов (3xx сверх лимита) или 4xx/5xx — не засчитываем ресурс рабочим.
            if (status >= 300)
                return original;

            readingBody = true;
            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            var buffer = new byte[16 * 1024];

            while (received < SampleAssetLimit)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                idle.CancelAfter(SampleIdleTimeout);

                int read = await stream.ReadAsync(
                    buffer.AsMemory(0, Math.Min(buffer.Length, SampleAssetLimit - received)),
                    idle.Token).ConfigureAwait(false);

                if (read <= 0)
                    break;

                received += read;
            }

            if (received == 0 && response.Content.Headers.ContentLength is > 0)
            {
                return original with
                {
                    Kind = BlockKind.Stall,
                    Data = original.Data with
                    {
                        Ok = false,
                        Forbidden = false,
                        Started = true,
                        Received = 0,
                        Detail = $"поток ресурса оборвался на 0 из {response.Content.Headers.ContentLength} Б",
                    },
                };
            }

            return original with
            {
                Kind = BlockKind.None,
                Data = original.Data with { Ok = true, Forbidden = false, StatusCode = status, Received = received, Detail = null },
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (readingBody || received > 0)
        {
            // Файл начал скачиваться (или завис сразу после HTTP 200) — реальная заморозка потока на CDN.
            return original with
            {
                Kind = BlockKind.Stall,
                Data = original.Data with
                {
                    Ok = false,
                    Forbidden = false,
                    Started = true,
                    Received = received,
                    Detail = $"поток ресурса замер на {received} Б",
                },
            };
        }
        catch (IOException ex) when (readingBody || received > 0)
        {
            return original with
            {
                Kind = BlockKind.Stall,
                Data = original.Data with
                {
                    Ok = false,
                    Forbidden = false,
                    Started = true,
                    Received = received,
                    Reset = true,
                    Detail = $"обрыв ресурса на {received} Б ({ex.GetBaseException().Message})",
                },
            };
        }
        catch (Exception)
        {
            // Если допроверка не удалась без частичного чтения (например, строгий TLS/Referer),
            // оставляем исходный вердикт Forbidden (он не считается сломанным).
            return original;
        }
    }

    internal static bool LooksLikeBotChallenge(string html)
    {
        if (string.IsNullOrEmpty(html))
            return false;

        return html.Contains("<title>Just a moment", StringComparison.OrdinalIgnoreCase)
            || html.Contains("cf-chl-", StringComparison.OrdinalIgnoreCase)
            || html.Contains("/cdn-cgi/challenge-platform/", StringComparison.OrdinalIgnoreCase)
            || html.Contains("Attention Required! | Cloudflare", StringComparison.OrdinalIgnoreCase)
            || html.Contains("Checking your browser", StringComparison.OrdinalIgnoreCase)
            || html.Contains("DDoS-Guard", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Host, string? SampleUrl)? ExtractUri(Uri baseUri, string raw)
    {
        var text = WebUtility.HtmlDecode(raw.Trim());

        if (text.Length == 0
            || text.StartsWith('#')
            || text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (text.StartsWith("//", StringComparison.Ordinal))
            text = "https:" + text;

        if (!Uri.TryCreate(baseUri, text, out var uri))
            return null;

        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            return null;

        var host = uri.IdnHost.ToLowerInvariant().TrimEnd('.');
        if (host.Length == 0 || !host.Contains('.') || IPAddress.TryParse(host, out _))
            return null;

        // Конкретный файл/путь (не голый корень «/» из preconnect/dns-prefetch).
        string? sampleUrl = uri.AbsolutePath.Length > 1
            ? uri.GetLeftPart(UriPartial.Query)
            : null;

        return (host, sampleUrl);
    }

    /// <summary>
    /// Ключ дедупликации: чужие шарды одной зоны сводятся к сайту (чтобы
    /// i1/i2/i3.ytimg.com проверялись один раз), но общие облачные хостинги
    /// и поддомены самого сайта (cdn.site.com) остаются отдельными хостами.
    /// </summary>
    private static string DedupKey(string host, string barePage)
    {
        var site = WatchEntry.SiteOf(host);

        if (site.Equals(WatchEntry.SiteOf(barePage), StringComparison.OrdinalIgnoreCase))
            return host;

        if (SharedHosts.Contains(site))
            return host;

        return site;
    }

    internal static string StripWww(string host)
    {
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            var rest = host[4..];
            if (rest.Contains('.'))
                return rest;
        }

        return host;
    }

    /// <summary>Общие площадки, где разные поддомены — это разные сервисы и их нельзя склеивать.</summary>
    private static readonly HashSet<string> SharedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cloudflare.com", "googleapis.com", "gstatic.com", "cloudfront.net",
        "amazonaws.com", "akamaized.net", "akamaihd.net", "fastly.net",
        "steamstatic.com",
        "azureedge.net", "b-cdn.net", "r2.dev", "pages.dev", "workers.dev",
        "netlify.app", "vercel.app", "github.io", "githubusercontent.com",
    };

    /// <summary>Заведомые трекеры, счётчики и рекламные сети — чинить их пользователю незачем.</summary>
    private static readonly string[] TrackerDomains =
    [
        "google-analytics.com",
        "googletagmanager.com",
        "googlesyndication.com",
        "googleadservices.com",
        "doubleclick.net",
        "adservice.google.com",
        "mc.yandex.ru",
        "mc.yandex.com",
        "mc.yandex.by",
        "metrika.yandex.ru",
        "mc.webvisor.org",
        "an.yandex.ru",
        "bs.yandex.ru",
        "awaps.yandex.net",
        "yandexadexchange.net",
        "adfox.ru",
        "adriver.ru",
        "skcrtxr.com",
        "cloudflareinsights.com",
        "top-fwz1.mail.ru",
        "top.mail.ru",
        "counter.yadro.ru",
        "top100.rambler.ru",
        "connect.facebook.net",
        "hotjar.com",
        "clarity.ms",
        "sentry.io",
        "amplitude.com",
        "mixpanel.com",
        "segment.io",
        "segment.com",
        "hs-analytics.net",
        "hs-scripts.com",
        "criteo.com",
        "criteo.net",
        "taboola.com",
        "outbrain.com",
        "mgid.com",
        "adsrvr.org",
        "adnxs.com",
        "pubmatic.com",
        "rubiconproject.com",
        "openx.net",
        "casalemedia.com",
        "indexww.com",
        "bidswitch.net",
        "adform.net",
        "teads.tv",
        "smartadserver.com",
        "yieldmo.com",
        "gumgum.com",
        "sovrn.com",
        "lijit.com",
        "sharethrough.com",
        "33across.com",
        "doubleverify.com",
        "moatads.com",
        "adsafeprotected.com",
        "amazon-adsystem.com",
        "scorecardresearch.com",
        "quantserve.com",
        "newrelic.com",
        "nr-data.net",
        "datadoghq.com",
        "bugsnag.com",
        "analytics.tiktok.com",
    ];

    internal static SocketsHttpHandler CreateSafeHandler(TimeSpan connectTimeout) =>
        new()
        {
            // Прямая диагностика не должна идти через системный прокси Windows:
            // мёртвый локальный прокси (127.0.0.1:xxxx) иначе попадает в ConnectCallback
            // и обрывает сканирование ресурсов запретом локального адреса (как в NZ-1A360B).
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = false,
            ConnectTimeout = connectTimeout,
            ConnectCallback = async (context, ct) =>
            {
                // Блокируем SSRF на локальные и внутрисетевые адреса (Clash API, health-in, роутер)
                // при перенаправлениях или вредоносных ссылках из HTML; fakeip (198.18.0.0/15) разрешён,
                // т. к. через него работает туннель sing-box.
                var host = context.DnsEndPoint.Host;
                IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
                    ? [literal]
                    : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

                var allowed = new List<IPAddress>(addresses.Length);
                foreach (var addr in addresses)
                {
                    if (IsForbiddenLocalAddress(addr))
                        throw new HttpRequestException("перенаправление на локальный или частный адрес запрещено");

                    allowed.Add(addr);
                }

                if (allowed.Count == 0)
                    throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound);

                // IPv4 пробуем раньше IPv6 (по одному IP из разных /24 сначала) и даём каждому адресу подбюджет (до 2,5 с),
                // чтобы один мёртвый адрес пула не съедал весь ConnectTimeout на остальные.
                var v4 = OrderByDistinctSubnet(
                    allowed.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).ToList());
                var v6 = allowed.Where(a => a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork);
                var ordered = v4.Concat(v6).Take(4).ToList();
                var perAddressTimeout = ordered.Count > 1
                    ? TimeSpan.FromMilliseconds(Math.Clamp(connectTimeout.TotalMilliseconds / 2, 1200, 2500))
                    : connectTimeout;

                static List<IPAddress> OrderByDistinctSubnet(IReadOnlyList<IPAddress> list)
                {
                    var primary = new List<IPAddress>(list.Count);
                    var rest = new List<IPAddress>();
                    var seenSubnets = new HashSet<int>();
                    foreach (var ip in list)
                    {
                        var b = ip.GetAddressBytes();
                        int subnet = b.Length == 4 ? (b[0] << 16) | (b[1] << 8) | b[2] : ip.GetHashCode();
                        if (seenSubnets.Add(subnet))
                            primary.Add(ip);
                        else
                            rest.Add(ip);
                    }
                    primary.AddRange(rest);
                    return primary;
                }

                Exception? lastError = null;
                foreach (var target in ordered)
                {
                    ct.ThrowIfCancellationRequested();
                    var socket = new System.Net.Sockets.Socket(target.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                    try
                    {
                        using var perIp = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        perIp.CancelAfter(perAddressTimeout);
                        await socket.ConnectAsync(target, context.DnsEndPoint.Port, perIp.Token).ConfigureAwait(false);
                        return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        socket.Dispose();
                        lastError = ex;
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }

                throw lastError ?? new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostUnreachable);
            },
        };

    internal static bool IsForbiddenLocalAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        // fakeip туннеля sing-box (198.18.0.0/15, fc00::/18) не блокируем: внешние имена
        // при работающем TUN разрешаются именно в него.
        if (TunnelHealth.IsFakeIp(address))
            return false;

        if (DnsSpoof.IsSinkhole(address) || DnsSpoof.IsPrivate(address))
            return true;

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
                return true;

            var b = address.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC)
                return true;
        }

        return false;
    }

    private static async Task<HttpResponseMessage> SendFollowingSafeRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        int maxRedirects,
        Action<HttpRequestMessage> configure,
        CancellationToken cancellationToken)
    {
        var current = initialUri;
        bool requireHttps = current.Scheme == Uri.UriSchemeHttps;

        for (int hop = 0; ; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            configure(req);

            var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            int code = (int)response.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308
                && response.Headers.Location is { } location
                && hop < maxRedirects)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();

                if (next.Scheme != Uri.UriSchemeHttps && (requireHttps || next.Scheme != Uri.UriSchemeHttp))
                    throw new HttpRequestException("перенаправление на небезопасную схему запрещено");

                if (next.Scheme == Uri.UriSchemeHttps)
                    requireHttps = true;

                current = next;
                continue;
            }

            return response;
        }
    }

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HtmlComments();

    [GeneratedRegex(@"<script\b[^>]*?\ssrc\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ScriptSrc();

    [GeneratedRegex(@"<link\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LinkTag();

    [GeneratedRegex(@"\srel\s*=\s*[""']?[^""'>]*\bstylesheet\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex StylesheetRel();

    [GeneratedRegex(@"\srel\s*=\s*[""']?[^""'>]*\bmodulepreload\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ModulePreloadRel();

    [GeneratedRegex(@"\srel\s*=\s*[""']?[^""'>]*\b(?:preload|preconnect|dns-prefetch)\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PreloadOrConnectRel();

    [GeneratedRegex(@"\shref\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HrefAttr();

    [GeneratedRegex(@"<iframe\b[^>]*?\ssrc\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex IframeSrc();

    [GeneratedRegex(@"<(?:img|source|video|audio)\b[^>]*?\ssrc\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MediaSrc();

    [GeneratedRegex(@"<video\b[^>]*?\sposter\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MediaPoster();

    [GeneratedRegex(@"<(?:img|source)\b[^>]*?\ssrcset\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SrcSetAttr();
}

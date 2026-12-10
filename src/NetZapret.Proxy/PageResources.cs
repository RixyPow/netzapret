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
public sealed record PageResourceRef(string Host, PageResourceKind Kind, int Occurrences = 1)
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

    /// <summary>Ресурс закрыт или работает с ограничениями и его есть смысл чинить.</summary>
    public bool Broken => Report.Actionable && Report.Reach is Reach.Closed or Reach.Limited;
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

    public int OpenCount => Items.Count(i => i.Report.Reach == Reach.Open);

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

    /// <summary>Сколько байт HTML читать: ссылки на ресурсы стоят в разметке одной страницы.</summary>
    private const int HtmlLimit = 512 * 1024;

    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Извлекает сторонние хосты из HTML 1-го уровня, отсеивая трекеры и рекламу,
    /// и сортирует по важности (скрипты и стили первыми).
    /// </summary>
    public static PageResourceList Extract(string pageHost, string html, int limit = DefaultLimit)
    {
        if (string.IsNullOrWhiteSpace(pageHost) || string.IsNullOrWhiteSpace(html) || limit <= 0)
            return new([], 0, 0);

        var barePage = StripWww(pageHost.Trim().ToLowerInvariant().TrimEnd('.'));
        var baseUri = new Uri($"https://{pageHost.Trim().TrimEnd('.')}/");

        var byKey = new Dictionary<string, (string Host, PageResourceKind Kind, int Count)>(StringComparer.OrdinalIgnoreCase);
        var trackerKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Collect(string raw, PageResourceKind kind)
        {
            var host = ExtractHost(baseUri, raw);
            if (host is null)
                return;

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
                byKey[key] = (prev.Host, betterKind, prev.Count + 1);
            }
            else
            {
                byKey[key] = (host, kind, 1);
            }
        }

        // 1. Скрипты.
        foreach (Match m in ScriptSrc().Matches(html))
            Collect(m.Groups[1].Value, PageResourceKind.Script);

        // 2. <link rel=... href=...> — стили, предзагрузка модулей, preconnect.
        foreach (Match m in LinkTag().Matches(html))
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
        foreach (Match m in IframeSrc().Matches(html))
            Collect(m.Groups[1].Value, PageResourceKind.Frame);

        // 4. Медиа: img/source/video/audio (src, srcset, poster).
        foreach (Match m in MediaSrc().Matches(html))
            Collect(m.Groups[1].Value, PageResourceKind.Media);

        foreach (Match m in MediaPoster().Matches(html))
            Collect(m.Groups[1].Value, PageResourceKind.Media);

        foreach (Match m in SrcSetAttr().Matches(html))
        {
            foreach (var part in m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var url = part.Split(' ', '\t', '\r', '\n')[0];
                if (url.Length > 0)
                    Collect(url, PageResourceKind.Media);
            }
        }

        var ordered = byKey.Values
            .OrderBy(v => v.Kind)
            .ThenByDescending(v => v.Count)
            .ThenBy(v => v.Host, StringComparer.OrdinalIgnoreCase)
            .Select(v => new PageResourceRef(v.Host, v.Kind, v.Count))
            .ToList();

        var capped = ordered.Count <= limit ? ordered : ordered.Take(limit).ToList();
        return new PageResourceList(capped, ordered.Count, trackerKeys.Count);
    }

    /// <summary>
    /// Скачивает главную страницу <paramref name="host"/> и проверяет найденные
    /// сторонние ресурсы через <see cref="BlockCheck.CheckAsync"/>.
    /// </summary>
    /// <param name="throughTunnelFor">
    /// Определяет для каждого хоста, должен ли он по правилам идти через туннель
    /// (для точной маркировки <see cref="TargetReport.ExpectedTunnel"/>).
    /// </param>
    public static async Task<PageResourcesReport> ScanAsync(
        string host,
        Func<string, bool>? throughTunnelFor = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        int limit = DefaultLimit)
    {
        var clean = host.Trim().ToLowerInvariant().TrimEnd('.');
        progress?.Report($"Загружаю страницу {clean}…");

        var (html, finalHost, error) = await FetchHtmlAsync(clean, cancellationToken).ConfigureAwait(false);
        if (html is null)
            return new PageResourcesReport(clean, finalHost ?? clean, [], 0, 0, error ?? "страницу не удалось прочитать");

        var effectiveHost = finalHost ?? clean;
        var extracted = Extract(effectiveHost, html, limit);

        if (extracted.Resources.Count == 0)
            return new PageResourcesReport(clean, effectiveHost, [], 0, extracted.SkippedTrackers);

        progress?.Report($"Проверяю сторонние ресурсы ({extracted.Resources.Count})…");

        var results = new PageResourceCheck?[extracted.Resources.Count];
        using var gate = new SemaphoreSlim(Concurrency);
        int done = 0;

        var tasks = extracted.Resources.Select(async (res, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                bool tunnel = throughTunnelFor?.Invoke(res.Host) ?? false;
                var report = await BlockCheck.CheckAsync(res.Host, null, cancellationToken, throughTunnel: tunnel)
                    .ConfigureAwait(false);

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

        // Сломанные и с ограничениями — первыми, дальше рабочие в порядке важности.
        var ordered = results
            .Where(r => r is not null)
            .Select(r => r!)
            .OrderByDescending(r => r.Broken)
            .ThenBy(r => r.Report.Reach == Reach.Closed ? 0 : r.Report.Reach == Reach.Limited ? 1 : 2)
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
        using var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };

        using var client = new HttpClient(handler)
        {
            Timeout = FetchTimeout,
            MaxResponseContentBufferSize = HtmlLimit,
        };

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/");
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml;q=0.9,*/*;q=0.1");
        request.Headers.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,en;q=0.8");

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            var finalHost = response.RequestMessage?.RequestUri?.IdnHost?.ToLowerInvariant().TrimEnd('.') ?? host;
            var mediaType = response.Content.Headers.ContentType?.MediaType;

            if (mediaType is not null
                && !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)
                && !mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase))
            {
                return (null, finalHost, $"ответ не HTML ({mediaType}) — сторонних ресурсов в разметке нет");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[16 * 1024];
            using var memory = new MemoryStream();

            while (memory.Length < HtmlLimit)
            {
                int read = await stream.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(buffer.Length, HtmlLimit - memory.Length)),
                    cancellationToken).ConfigureAwait(false);

                if (read <= 0)
                    break;

                memory.Write(buffer, 0, read);
            }

            var text = System.Text.Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
            return (text, finalHost, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, host, $"не удалось загрузить HTML ({ex.GetBaseException().Message})");
        }
    }

    private static string? ExtractHost(Uri baseUri, string raw)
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

        return host;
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

    private static string StripWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;

    /// <summary>Общие площадки, где разные поддомены — это разные сервисы и их нельзя склеивать.</summary>
    private static readonly HashSet<string> SharedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cloudflare.com", "googleapis.com", "gstatic.com", "cloudfront.net",
        "amazonaws.com", "akamaized.net", "akamaihd.net", "fastly.net",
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
        "metrika.yandex.ru",
        "an.yandex.ru",
        "top-fwz1.mail.ru",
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
        "criteo.com",
        "criteo.net",
        "taboola.com",
        "outbrain.com",
        "adsrvr.org",
        "adnxs.com",
        "pubmatic.com",
        "rubiconproject.com",
        "openx.net",
        "amazon-adsystem.com",
        "scorecardresearch.com",
        "quantserve.com",
        "newrelic.com",
        "nr-data.net",
        "datadoghq.com",
        "bugsnag.com",
        "analytics.tiktok.com",
    ];

    [GeneratedRegex(@"<script\b[^>]*?\ssrc\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptSrc();

    [GeneratedRegex(@"<link\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LinkTag();

    [GeneratedRegex(@"\srel\s*=\s*[""']?[^""'>]*\bstylesheet\b", RegexOptions.IgnoreCase)]
    private static partial Regex StylesheetRel();

    [GeneratedRegex(@"\srel\s*=\s*[""']?[^""'>]*\bmodulepreload\b", RegexOptions.IgnoreCase)]
    private static partial Regex ModulePreloadRel();

    [GeneratedRegex(@"\srel\s*=\s*[""']?[^""'>]*\b(?:preload|preconnect|dns-prefetch)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PreloadOrConnectRel();

    [GeneratedRegex(@"\shref\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase)]
    private static partial Regex HrefAttr();

    [GeneratedRegex(@"<iframe\b[^>]*?\ssrc\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex IframeSrc();

    [GeneratedRegex(@"<(?:img|source|video|audio)\b[^>]*?\ssrc\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MediaSrc();

    [GeneratedRegex(@"<video\b[^>]*?\sposter\s*=\s*[""']?([^""'\s>]+)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MediaPoster();

    [GeneratedRegex(@"<(?:img|source)\b[^>]*?\ssrcset\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SrcSetAttr();
}

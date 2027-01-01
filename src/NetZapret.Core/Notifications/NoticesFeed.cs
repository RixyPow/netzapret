using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using NetZapret.Core.Updates;

namespace NetZapret.Core.Notifications;

/// <summary>Итог загрузки ленты объявлений.</summary>
public sealed record NoticesFetchResult(
    bool Ok,
    IReadOnlyList<NoticeItem> Items,
    string? Source = null,
    bool ViaTunnel = false,
    string? Error = null);

/// <summary>
/// Загружает и проверяет статическую ленту объявлений <c>docs/notices.json</c>
/// по цепочке зеркал (GitHub → Codeberg → jsDelivr → Cloudflare Worker),
/// с откатом через работающий туннель (<c>health-in</c>).
/// </summary>
public static class NoticesFeed
{
    /// <summary>Максимальный размер файла ленты (128 КБ — защита от подмены и лишней памяти).</summary>
    public const int MaxBytes = 128 * 1024;

    private const int MaxItems = 50;

    /// <summary>Зеркала ленты объявлений в порядке опроса.</summary>
    public static readonly IReadOnlyList<(string Name, string Url)> DefaultMirrors =
    [
        ("GitHub", $"https://raw.githubusercontent.com/{UpdateCheck.Repository}/master/docs/notices.json"),
        ("Codeberg", $"https://{UpdateCheck.MirrorHost}/{UpdateCheck.MirrorRepository}/raw/branch/master/docs/notices.json"),
        ("jsDelivr", $"https://cdn.jsdelivr.net/gh/{UpdateCheck.Repository}@master/docs/notices.json"),
        ("Worker", "https://reports.abaztu9.workers.dev/notices"),
    ];

    private static readonly HttpClient DirectHttp = CreateClient(proxy: null);

    private static HttpClient CreateClient(IWebProxy? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(proxy is null ? 6 : 10),
        };

        var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(proxy is null ? 8 : 14),
            MaxResponseContentBufferSize = MaxBytes,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NetZapret");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return http;
    }

    /// <summary>
    /// Загружает ленту объявлений по цепочке зеркал: сперва напрямую,
    /// при отказе всех прямых зеркал — через работающий туннель (<paramref name="tunnelProxy"/>).
    /// </summary>
    public static async Task<NoticesFetchResult> FetchAsync(
        CancellationToken cancellationToken,
        IWebProxy? tunnelProxy = null,
        IReadOnlyList<(string Name, string Url)>? mirrorsOverride = null,
        string? currentVersion = null,
        DateTimeOffset? now = null,
        Func<string, IWebProxy?, CancellationToken, Task<string?>>? fetcherOverride = null)
    {
        var mirrors = mirrorsOverride ?? DefaultMirrors;
        var version = currentVersion ?? UpdateCheck.Current;
        var timestamp = now ?? DateTimeOffset.UtcNow;
        string? lastError = null;

        // 1. Прямой путь по всем зеркалам.
        foreach (var (name, url) in mirrors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var body = fetcherOverride is not null
                    ? await fetcherOverride(url, null, cancellationToken).ConfigureAwait(false)
                    : await GetStringAsync(DirectHttp, url, cancellationToken).ConfigureAwait(false);

                if (body is not null)
                {
                    if (TryParse(body, version, timestamp, out var items, out var parseErr))
                        return new NoticesFetchResult(true, items, Source: name, ViaTunnel: false);

                    lastError = parseErr ?? $"{name}: ошибка разбора";
                }
                else
                {
                    lastError = $"{name}: пустой ответ";
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = $"{name}: {ex.GetBaseException().Message}";
            }
        }

        // 2. Резерв через туннель (если поднят) — спасает при полной блокировке прямых зеркал.
        if (tunnelProxy is not null)
        {
            using var tunnelHttp = fetcherOverride is null ? CreateClient(tunnelProxy) : null;
            foreach (var (name, url) in mirrors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var body = fetcherOverride is not null
                        ? await fetcherOverride(url, tunnelProxy, cancellationToken).ConfigureAwait(false)
                        : await GetStringAsync(tunnelHttp!, url, cancellationToken).ConfigureAwait(false);

                    if (body is not null)
                    {
                        if (TryParse(body, version, timestamp, out var items, out var parseErr))
                            return new NoticesFetchResult(true, items, Source: name, ViaTunnel: true);

                        lastError = parseErr ?? $"{name} (туннель): ошибка разбора";
                    }
                    else
                    {
                        lastError = $"{name} (туннель): пустой ответ";
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = $"{name} (туннель): {ex.GetBaseException().Message}";
                }
            }
        }

        return new NoticesFetchResult(false, [], Error: lastError ?? "Не удалось загрузить объявления.");
    }

    /// <summary>Разбирает и фильтрует <c>notices.json</c> (строгая валидация URL, разделов, версий и сроков).</summary>
    public static bool TryParse(
        string json,
        string currentVersion,
        DateTimeOffset now,
        out IReadOnlyList<NoticeItem> items,
        out string? error)
    {
        items = [];
        error = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "пустой ответ";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
        {
            error = "файл объявлений больше 128 КБ";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "ожидается JSON-объект";
                return false;
            }

            if (doc.RootElement.TryGetProperty("format", out var fmtProp)
                && fmtProp.ValueKind == JsonValueKind.Number
                && fmtProp.TryGetInt32(out int fmt)
                && fmt > 1)
            {
                // Неизвестный будущий формат не считаем сбоем — просто берём всё, что понимаем.
            }

            if (!doc.RootElement.TryGetProperty("notices", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                error = "в файле отсутствует массив notices";
                return false;
            }

            var list = new List<NoticeItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var elem in arr.EnumerateArray())
            {
                if (list.Count >= MaxItems)
                    break;

                if (elem.ValueKind != JsonValueKind.Object)
                    continue;

                var id = NoticeSafety.Clamp(GetString(elem, "id"), NoticeSafety.MaxIdChars);
                var title = NoticeSafety.Clamp(GetString(elem, "title"), NoticeSafety.MaxTitleChars);
                var body = NoticeSafety.Clamp(GetString(elem, "body"), NoticeSafety.MaxBodyChars);

                if (id.Length == 0 || title.Length == 0 || body.Length == 0 || !seen.Add(id))
                    continue;

                var published = ParseDate(GetString(elem, "date") ?? GetString(elem, "publishedAt")) ?? now;
                var expires = ParseDate(GetString(elem, "expiresAt"));

                if (NoticeSafety.IsExpired(expires, now))
                    continue;

                var minVer = NullIfEmpty(GetString(elem, "minVersion"));
                var maxVer = NullIfEmpty(GetString(elem, "maxVersion"));
                if (!NoticeSafety.MatchesVersion(currentVersion, minVer, maxVer))
                    continue;

                var level = ParseLevel(GetString(elem, "level"));
                var section = NoticeSafety.NormalizeSection(GetString(elem, "section"));
                var url = NoticeSafety.NormalizeHttpsUrl(GetString(elem, "url"));
                var actionLabel = NullIfEmpty(NoticeSafety.Clamp(GetString(elem, "actionLabel"), NoticeSafety.MaxActionLabelChars));

                if (elem.TryGetProperty("action", out var actObj) && actObj.ValueKind == JsonValueKind.Object)
                {
                    section ??= NoticeSafety.NormalizeSection(GetString(actObj, "section"));
                    url ??= NoticeSafety.NormalizeHttpsUrl(GetString(actObj, "url"));
                    actionLabel ??= NullIfEmpty(NoticeSafety.Clamp(GetString(actObj, "label"), NoticeSafety.MaxActionLabelChars));
                }

                string? secondaryUrl = null;
                string? secondaryLabel = null;

                if (elem.TryGetProperty("secondaryAction", out var secObj) && secObj.ValueKind == JsonValueKind.Object)
                {
                    secondaryUrl = NoticeSafety.NormalizeHttpsUrl(GetString(secObj, "url"));
                    secondaryLabel = NullIfEmpty(NoticeSafety.Clamp(GetString(secObj, "label"), NoticeSafety.MaxActionLabelChars));

                    // Без подписи или без безопасной ссылки второй кнопки нет вовсе.
                    if (secondaryUrl is null || secondaryLabel is null)
                    {
                        secondaryUrl = null;
                        secondaryLabel = null;
                    }
                }

                list.Add(new NoticeItem
                {
                    Id = id,
                    Kind = NoticeKind.Announcement,
                    Level = level,
                    Title = title,
                    Body = body,
                    PublishedAt = published,
                    ExpiresAt = expires,
                    MinVersion = minVer,
                    MaxVersion = maxVer,
                    ActionLabel = actionLabel,
                    ActionSection = section,
                    Url = url,
                    SecondaryLabel = secondaryLabel,
                    SecondaryUrl = secondaryUrl,
                });
            }

            items = list;
            return true;
        }
        catch (JsonException ex)
        {
            error = "некорректный JSON: " + ex.Message;
            return false;
        }
    }

    private static async Task<string?> GetStringAsync(HttpClient http, string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !UpdateDownloader.IsPublicRedirectHost(uri))
        {
            return null;
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Add("X-NetZapret-Client", "1");

        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)res.StatusCode}");

        await using var stream = await res.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var ms = new MemoryStream(4096);
        var buf = new byte[4096];
        int total = 0;

        while (true)
        {
            int n = await stream.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
            if (n == 0)
                break;

            total += n;
            if (total > MaxBytes)
                throw new InvalidOperationException("ответ превышает 128 КБ");

            ms.Write(buf, 0, n);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static NoticeLevel ParseLevel(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "urgent" or "critical" => NoticeLevel.Urgent,
        "important" or "warn" or "warning" => NoticeLevel.Important,
        "release" or "update" => NoticeLevel.Release,
        _ => NoticeLevel.Info,
    };

    private static DateTimeOffset? ParseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed;

        return null;
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

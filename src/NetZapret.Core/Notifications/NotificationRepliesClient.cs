using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace NetZapret.Core.Notifications;

/// <summary>Итог проверки ответов по отправленным обращениям.</summary>
public sealed record RepliesFetchResult(
    bool Checked,
    IReadOnlyList<NoticeItem> Replies,
    string? Error = null);

/// <summary>
/// Запрашивает у Cloudflare Worker анонимные ответы разработчика по обращениям,
/// отправленным с этого ПК. При отсутствии открытых обращений не делает ни одного запроса.
/// </summary>
public static class NotificationRepliesClient
{
    public const string DefaultRepliesEndpoint = "https://reports.abaztu9.workers.dev/replies";
    public const string ReportEndpointEnvVar = "NETZAPRET_REPORT_ENDPOINT";
    private const int MaxBodyBytes = 128 * 1024;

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
            MaxResponseContentBufferSize = MaxBodyBytes,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NetZapret");
        return http;
    }

    /// <summary>Вычисляет URL конечной точки <c>/replies</c> из адреса воркера отчётов.</summary>
    public static string? ResolveEndpoint(string? explicitEndpoint = null)
    {
        var raw = explicitEndpoint ?? Environment.GetEnvironmentVariable(ReportEndpointEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultRepliesEndpoint;

        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return null;

        var builder = new UriBuilder(uri);
        var path = builder.Path.TrimEnd('/');
        if (path.EndsWith("/report", StringComparison.OrdinalIgnoreCase))
            builder.Path = path[..^"/report".Length] + "/replies";
        else if (!path.EndsWith("/replies", StringComparison.OrdinalIgnoreCase))
            builder.Path = path + "/replies";

        builder.Query = string.Empty;
        return builder.Uri.AbsoluteUri;
    }

    /// <summary>
    /// Опрашивает воркер по всем активным обращениям. Если список пуст — возвращается
    /// мгновенно без сетевых запросов.
    /// </summary>
    public static async Task<RepliesFetchResult> FetchAsync(
        IReadOnlyList<SubmittedTicket> activeTickets,
        IWebProxy? tunnelProxy,
        CancellationToken cancellationToken,
        string? endpointOverride = null,
        Func<string, string, IWebProxy?, CancellationToken, Task<string?>>? fetcherOverride = null)
    {
        if (activeTickets.Count == 0)
            return new RepliesFetchResult(Checked: false, Replies: []);

        var baseEndpoint = ResolveEndpoint(endpointOverride);
        if (baseEndpoint is null)
            return new RepliesFetchResult(Checked: false, Replies: [], Error: "Адрес приёмника ответов не задан.");

        var collected = new List<NoticeItem>();
        string? lastError = null;
        bool anySucceeded = false;

        using var tunnelHttp = tunnelProxy is not null && fetcherOverride is null ? CreateClient(tunnelProxy) : null;

        foreach (var ticket in activeTickets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var ticketId = NoticeSafety.NormalizeTicketId(ticket.TicketId);
            if (ticketId is null || string.IsNullOrWhiteSpace(ticket.ReplyToken))
                continue;

            var url = $"{baseEndpoint}?id={Uri.EscapeDataString(ticketId)}";
            string? body = null;

            try
            {
                body = fetcherOverride is not null
                    ? await fetcherOverride(url, ticket.ReplyToken, null, cancellationToken).ConfigureAwait(false)
                    : await GetAsync(DirectHttp, url, ticket.ReplyToken, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex.GetBaseException().Message;
            }

            if (body is null && tunnelProxy is not null)
            {
                try
                {
                    body = fetcherOverride is not null
                        ? await fetcherOverride(url, ticket.ReplyToken, tunnelProxy, cancellationToken).ConfigureAwait(false)
                        : await GetAsync(tunnelHttp!, url, ticket.ReplyToken, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.GetBaseException().Message;
                }
            }

            if (body is null)
                continue;

            if (TryParseReplies(body, ticketId, ticket.Summary, out var parsed))
            {
                anySucceeded = true;
                collected.AddRange(parsed);
            }
        }

        return new RepliesFetchResult(anySucceeded, collected, anySucceeded ? null : lastError);
    }

    /// <summary>Разбирает JSON-ответ воркера <c>{"ok":true,"replies":[...]}</c> в элементы ленты.</summary>
    public static bool TryParseReplies(
        string json,
        string ticketId,
        string? ticketSummary,
        out IReadOnlyList<NoticeItem> replies)
    {
        replies = [];

        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (!doc.RootElement.TryGetProperty("ok", out var okProp) || okProp.ValueKind != JsonValueKind.True)
                return false;

            if (!doc.RootElement.TryGetProperty("replies", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return true;

            var list = new List<NoticeItem>();
            int seq = 0;

            foreach (var elem in arr.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                    continue;

                var text = NoticeSafety.Clamp(GetString(elem, "text"), NoticeSafety.MaxBodyChars);
                if (text.Length == 0)
                    continue;

                seq++;
                var rawId = NoticeSafety.Clamp(GetString(elem, "id"), 48);
                var noticeId = string.IsNullOrEmpty(rawId)
                    ? $"reply:{ticketId}:{seq}"
                    : $"reply:{ticketId}:{rawId}";

                var at = DateTimeOffset.TryParse(
                    GetString(elem, "at"),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var parsedAt)
                    ? parsedAt
                    : DateTimeOffset.UtcNow;

                var fromRaw = GetString(elem, "from");
                bool fromUser = string.Equals(fromRaw, "user", StringComparison.OrdinalIgnoreCase);

                var section = fromUser ? null : NoticeSafety.NormalizeSection(GetString(elem, "section"));
                var url = fromUser ? null : NoticeSafety.NormalizeHttpsUrl(GetString(elem, "url"));
                var title = fromUser
                    ? $"Ваш новый отчёт по {ticketId}"
                    : string.IsNullOrWhiteSpace(ticketSummary)
                        ? $"Ответ по обращению {ticketId}"
                        : $"Ответ по {ticketId} · {NoticeSafety.Clamp(ticketSummary, 64)}";

                list.Add(new NoticeItem
                {
                    Id = noticeId,
                    Kind = NoticeKind.ReportReply,
                    Level = fromUser ? NoticeLevel.Info : NoticeLevel.Important,
                    Title = NoticeSafety.Clamp(title, NoticeSafety.MaxTitleChars),
                    Body = text,
                    PublishedAt = at,
                    ActionSection = section,
                    ActionLabel = section is not null ? NoticeSafety.DefaultSectionLabel(section) : null,
                    Url = url,
                    TicketId = ticketId,
                    FromUser = fromUser,
                });
            }

            replies = list;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<string?> GetAsync(HttpClient http, string url, string replyToken, CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("X-NetZapret-Client", "1");
        req.Headers.Add("X-Ticket-Token", replyToken);

        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // Тикет истёк на стороне воркера либо токен не подошёл — повтор через туннель не нужен.
            return """{"ok":true,"replies":[]}""";
        }

        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)res.StatusCode}");

        await using var stream = await res.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var ms = new MemoryStream(2048);
        var buf = new byte[2048];
        int total = 0;

        while (true)
        {
            int n = await stream.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
            if (n == 0)
                break;

            total += n;
            if (total > MaxBodyBytes)
                throw new InvalidOperationException("ответ воркера превышает 128 КБ");

            ms.Write(buf, 0, n);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}

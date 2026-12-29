using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetZapret.Supervisor;

/// <summary>Краткие сведения об отчёте, прочитанные из его архива (без секретов и IP).</summary>
public sealed record ReportMeta(string? Version, string? Mode, string? Isp, string? ErrorCodes);

/// <summary>Данные для отправки отчёта разработчику через воркер.</summary>
public sealed record ReportSubmission(
    string ArchivePath,
    string Description,
    string? Contact = null,
    string? Version = null,
    string? Mode = null,
    string? Isp = null,
    string? ErrorCodes = null,
    string? TicketId = null,
    string? ReplyToken = null);

/// <summary>Итог отправки отчёта разработчику.</summary>
public sealed record ReportSendResult(
    bool Sent,
    bool ViaTunnel,
    string Message,
    string? TicketId = null,
    string? ReplyToken = null,
    bool Continued = false,
    string? FollowUpId = null);

/// <summary>
/// Отправляет собранный архив отчёта (<see cref="SupportReport"/>) и описание проблемы
/// разработчику через Cloudflare Worker: сперва напрямую, при недоступности — через
/// работающий туннель (<c>health-in</c>), а без туннеля возвращает понятную ошибку.
/// </summary>
/// <remarks>
/// Отправка запускается только вручную по действию пользователя — никаких фоновых
/// запросов. Токен Telegram-бота хранится исключительно в секретах воркера и в клиент
/// не попадает.
/// </remarks>
public static partial class ReportSender
{
    /// <summary>
    /// Адрес Cloudflare Worker приёмника отчётов (<c>tools/report-worker</c>).
    /// Переопределяется переменной окружения <see cref="EndpointEnvVar"/> при отладке.
    /// </summary>
    public const string DefaultEndpoint = "https://reports.abaztu9.workers.dev/report";

    /// <summary>Переменная окружения для переопределения адреса приёмника при отладке.</summary>
    public const string EndpointEnvVar = "NETZAPRET_REPORT_ENDPOINT";

    /// <summary>Предел размера отправляемого архива (10 МБ — совпадает с пределом воркера).</summary>
    public const long MaxArchiveBytes = 10 * 1024 * 1024;

    public const int MaxDescriptionChars = 2000;
    public const int MaxContactChars = 120;

    private static readonly TimeSpan DefaultDirectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultTunnelTimeout = TimeSpan.FromSeconds(25);

    /// <summary>Итоговый адрес приёмника с учётом явного аргумента и переменной окружения.</summary>
    public static string? ResolveEndpoint(string? explicitEndpoint = null)
    {
        var raw = explicitEndpoint is not null
            ? explicitEndpoint
            : Environment.GetEnvironmentVariable(EndpointEnvVar) is { Length: > 0 } fromEnv
                ? fromEnv
                : DefaultEndpoint;

        var trimmed = raw.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? uri.ToString()
                : null;
    }

    /// <summary>
    /// Читает версию, режим, оператора и найденные коды <c>NZ-*</c> из готового архива отчёта.
    /// </summary>
    public static ReportMeta ExtractMeta(string archivePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
                return new ReportMeta(null, null, null, null);

            using var zip = ZipFile.OpenRead(archivePath);
            var summary = ReadEntry(zip, "summary.txt");
            var errors = ReadEntry(zip, "errors.txt");

            string? version = null;
            string? mode = null;
            string? isp = null;

            if (summary is not null)
            {
                foreach (var raw in summary.Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.Length == 0)
                        continue;

                    if (version is null && line.StartsWith("NetZapret ", StringComparison.Ordinal))
                        version = line;
                    else if (mode is null && line.StartsWith("Режим:", StringComparison.Ordinal))
                        mode = line["Режим:".Length..].Trim();
                    else if (isp is null && line.StartsWith("Оператор:", StringComparison.Ordinal))
                        isp = line["Оператор:".Length..].Trim();
                }
            }

            var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in new[] { errors, summary })
            {
                if (source is null)
                    continue;

                foreach (Match match in ErrorCodePattern().Matches(source))
                    codes.Add(match.Value.ToUpperInvariant());
            }

            var codeList = codes.Count == 0 ? null : string.Join(", ", codes.OrderBy(c => c, StringComparer.Ordinal).Take(8));
            return new ReportMeta(version, mode, isp, codeList);
        }
        catch (Exception)
        {
            return new ReportMeta(null, null, null, null);
        }
    }

    /// <summary>
    /// Отправляет отчёт напрямую; при недоступности приёмника повторяет через туннель,
    /// а если туннеля нет или оба пути отказали — возвращает ошибку.
    /// </summary>
    public static async Task<ReportSendResult> SendAsync(
        ReportSubmission submission,
        IWebProxy? tunnelProxy,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        string? endpoint = null,
        TimeSpan? directTimeout = null,
        TimeSpan? tunnelTimeout = null)
    {
        var target = ResolveEndpoint(endpoint);
        if (target is null)
        {
            return new ReportSendResult(
                Sent: false,
                ViaTunnel: false,
                Message: "Адрес приёмника отчётов ещё не настроен в этой сборке. Архив сохранён в папке reports — отправьте его в чат поддержки вручную.");
        }

        var rawDescription = (submission.Description ?? string.Empty).Trim();
        if (rawDescription.Length == 0)
        {
            return new ReportSendResult(
                Sent: false,
                ViaTunnel: false,
                Message: "Опишите проблему хотя бы в нескольких словах — без этого по одному архиву сложно понять, что именно не работает.");
        }

        if (string.IsNullOrWhiteSpace(submission.ArchivePath) || !File.Exists(submission.ArchivePath))
        {
            return new ReportSendResult(
                Sent: false,
                ViaTunnel: false,
                Message: "Файл отчёта не найден на диске. Соберите отчёт заново.");
        }

        byte[] archiveBytes;
        try
        {
            var info = new FileInfo(submission.ArchivePath);
            if (info.Length <= 4)
                return new ReportSendResult(false, false, "Файл отчёта пуст. Соберите отчёт заново.");
            if (info.Length > MaxArchiveBytes)
                return new ReportSendResult(false, false, "Архив отчёта больше 10 МБ — для автоматической отправки слишком велик. Отправьте его в чат вручную из папки reports.");

            archiveBytes = await File.ReadAllBytesAsync(submission.ArchivePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new ReportSendResult(false, false, "Не удалось прочитать файл отчёта: " + ex.GetBaseException().Message);
        }

        if (archiveBytes.Length < 4 || archiveBytes[0] != (byte)'P' || archiveBytes[1] != (byte)'K'
            || archiveBytes[2] != 0x03 || archiveBytes[3] != 0x04)
        {
            return new ReportSendResult(false, false, "Файл отчёта повреждён (не похож на ZIP). Соберите отчёт заново.");
        }

        var extracted = ExtractMeta(submission.ArchivePath);
        var knownSecrets = SupportReport.CollectKnownSecrets();
        // Вычищаем секреты ДО обрезки по длине, иначе длинное описание разрежет ключ/ссылку на границе 2000 символов.
        var scrubbedDescription = Clamp(SupportReport.Redact(rawDescription, knownSecrets), MaxDescriptionChars);
        var scrubbedContact = NullIfEmpty(Clamp(
            submission.Contact is null ? null : SupportReport.Redact(submission.Contact, knownSecrets),
            MaxContactChars));
        string? ScrubMeta(string? value) =>
            NullIfEmpty(value is null ? null : SupportReport.Redact(value, knownSecrets));
        var prepared = submission with
        {
            Description = string.IsNullOrWhiteSpace(scrubbedDescription) ? "(описание очищено)" : scrubbedDescription,
            Contact = scrubbedContact,
            Version = ScrubMeta(NullIfEmpty(submission.Version) ?? extracted.Version),
            Mode = ScrubMeta(NullIfEmpty(submission.Mode) ?? extracted.Mode),
            Isp = ScrubMeta(NullIfEmpty(submission.Isp) ?? extracted.Isp),
            ErrorCodes = ScrubMeta(NullIfEmpty(submission.ErrorCodes) ?? extracted.ErrorCodes),
        };
        var fileName = Path.GetFileName(submission.ArchivePath);
        // Один 128-битный ключ на обе попытки (напрямую и через туннель): если прямой запрос
        // успел дойти до Telegram, но его ответ оборвался по таймауту, воркер на повторе
        // вернёт готовый результат вместо отправки дубликата в Telegram (29.12, NZ-8FAB2E).
        var submissionId = Guid.NewGuid().ToString("N");

        // Шаг 1: напрямую, чтобы не зависеть от туннеля, если воркер доступен сам.
        progress?.Report("Отправляю отчёт разработчику…");
        var direct = await TryPostAsync(target, prepared, fileName, archiveBytes, submissionId, proxy: null, directTimeout ?? DefaultDirectTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (direct.Ok)
            return Success(viaTunnel: false, direct.TicketId, direct.ReplyToken, direct.Continued, direct.FollowUpId);

        // Приёмник ответил осознанным отказом клиента (4xx: лимит, размер, неверный запрос) —
        // повтор через туннель ничего не изменит.
        if (!direct.ShouldRetryViaTunnel)
            return new ReportSendResult(false, false, direct.Error);

        // Шаг 2: воркер напрямую недоступен — пробуем через работающий туннель (health-in).
        if (tunnelProxy is null)
        {
            return new ReportSendResult(
                Sent: false,
                ViaTunnel: false,
                Message: $"Не удалось связаться с приёмником отчётов напрямую ({direct.Error}), а туннель VPN сейчас не запущен. Запустите туннель или отправьте архив вручную из папки reports.");
        }

        progress?.Report("Напрямую приёмник не ответил — пробую через туннель…");
        var viaTunnel = await TryPostAsync(target, prepared, fileName, archiveBytes, submissionId, tunnelProxy, tunnelTimeout ?? DefaultTunnelTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (viaTunnel.Ok)
            return Success(viaTunnel: true, viaTunnel.TicketId, viaTunnel.ReplyToken, viaTunnel.Continued, viaTunnel.FollowUpId);

        return new ReportSendResult(
            Sent: false,
            ViaTunnel: true,
            Message: $"Не удалось отправить отчёт ни напрямую ({direct.Error}), ни через туннель ({viaTunnel.Error}). Архив сохранён в папке reports — отправьте его в чат вручную.");
    }

    private static ReportSendResult Success(bool viaTunnel, string? ticketId, string? replyToken, bool continued, string? followUpId)
    {
        var route = viaTunnel ? " (через туннель)" : string.Empty;
        var replyHint = !string.IsNullOrWhiteSpace(ticketId) && !string.IsNullOrWhiteSpace(replyToken)
            ? " Ответ разработчика придёт в колокольчик «Уведомления»."
            : string.Empty;

        var message = continued && !string.IsNullOrWhiteSpace(ticketId)
            ? $"Новый отчёт добавлен к обращению {ticketId}{route}.{replyHint} Копия архива также сохранена в папке reports."
            : $"Отчёт отправлен разработчику{route}.{(string.IsNullOrWhiteSpace(ticketId) ? string.Empty : $" Номер обращения: {ticketId}.")}{replyHint} Копия архива также сохранена в папке reports.";

        return new ReportSendResult(
            Sent: true,
            ViaTunnel: viaTunnel,
            Message: message,
            TicketId: ticketId,
            ReplyToken: replyToken,
            Continued: continued,
            FollowUpId: followUpId);
    }

    private readonly record struct PostOutcome(
        bool Ok,
        bool ShouldRetryViaTunnel,
        string Error,
        string? TicketId,
        string? ReplyToken = null,
        bool Continued = false,
        string? FollowUpId = null);

    private static async Task<PostOutcome> TryPostAsync(
        string endpoint,
        ReportSubmission submission,
        string fileName,
        byte[] archiveBytes,
        string submissionId,
        IWebProxy? proxy,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);

        using var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(Math.Min(10, Math.Max(3, timeout.TotalSeconds / 2))),
        };

        using var http = new HttpClient(handler) { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NetZapret");

        // Cloudflare Workers (workerd) в request.formData() отклоняет boundary в кавычках
        // (по умолчанию .NET шлёт boundary="guid") и требует кавычки вокруг name/filename
        // в Content-Disposition (RFC 7578). Проверено вживую 08.12 на workers.dev.
        var boundary = "nz-" + Guid.NewGuid().ToString("N");
        using var form = new MultipartFormDataContent(boundary);
        form.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");

        AddFormField(form, "description", submission.Description);

        if (submission.Contact is not null)
            AddFormField(form, "contact", submission.Contact);
        if (submission.Version is not null)
            AddFormField(form, "version", submission.Version);
        if (submission.Mode is not null)
            AddFormField(form, "mode", submission.Mode);
        if (submission.Isp is not null)
            AddFormField(form, "isp", submission.Isp);
        if (submission.ErrorCodes is not null)
            AddFormField(form, "errors", submission.ErrorCodes);

        var continueId = Core.Notifications.NoticeSafety.NormalizeTicketId(submission.TicketId);
        var continueToken = submission.ReplyToken?.Trim();
        if (continueId is not null && !string.IsNullOrEmpty(continueToken))
            AddFormField(form, "ticketId", continueId);

        var fileContent = new ByteArrayContent(archiveBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "\"report\"",
            FileName = $"\"{SanitizeHeaderFileName(fileName)}\"",
        };
        form.Add(fileContent);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
        request.Headers.Add("X-NetZapret-Client", "1");
        request.Headers.Add("X-Report-Id", submissionId);
        if (continueId is not null && !string.IsNullOrEmpty(continueToken))
            request.Headers.Add("X-Ticket-Token", continueToken);

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            var body = await ReadBodyCappedAsync(response.Content, 64 * 1024, limit.Token).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                if (!TryParseAccepted(body, out var ticketId, out var replyToken, out var continued, out var followUpId, out var acceptedError))
                {
                    // HTTP 200 без JSON {"ok": true} приходит от captive-порталов и провайдерских заглушек —
                    // пробуем отправить через туннель, а не рапортуем ложный успех.
                    return new PostOutcome(false, true, acceptedError ?? "неожиданный ответ приёмника (не JSON)", null);
                }

                return new PostOutcome(true, false, string.Empty, ticketId, replyToken, continued, followUpId);
            }

            int code = (int)response.StatusCode;
            var serverError = ParseErrorMessage(body);

            if (code == 429)
                return new PostOutcome(false, false, serverError ?? "Слишком много отправок подряд — попробуйте через несколько минут.", null);
            if (code == 413)
                return new PostOutcome(false, false, serverError ?? "Архив слишком большой для приёмника — отправьте его в чат вручную.", null);
            if (code is >= 400 and < 500 && code != 403 && code != 408)
                return new PostOutcome(false, false, serverError ?? $"Приёмник отклонил отчёт (HTTP {code}).", null);

            // 403/408/5xx могут приходить от провайдерской заглушки или сбоя узла — пробуем через туннель.
            return new PostOutcome(false, true, serverError is null ? $"HTTP {code}" : $"HTTP {code}: {serverError}", null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new PostOutcome(false, true, "нет ответа по таймауту", null);
        }
        catch (Exception ex)
        {
            return new PostOutcome(false, true, ShortError(ex), null);
        }
    }

    private static void AddFormField(MultipartFormDataContent form, string name, string value)
    {
        var part = new StringContent(value, Encoding.UTF8);
        part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = $"\"{name}\"",
        };
        form.Add(part);
    }

    private static string SanitizeHeaderFileName(string? fileName)
    {
        var raw = string.IsNullOrWhiteSpace(fileName) ? "report.zip" : Path.GetFileName(fileName);
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '.' or '_' or '-')
                sb.Append(ch);
            else
                sb.Append('_');
        }

        return sb.Length == 0 ? "report.zip" : sb.ToString();
    }

    private static bool TryParseAccepted(
        string body,
        out string? ticketId,
        out string? replyToken,
        out bool continued,
        out string? followUpId,
        out string? error)
    {
        ticketId = null;
        replyToken = null;
        continued = false;
        followUpId = null;
        error = null;

        if (string.IsNullOrWhiteSpace(body))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (!doc.RootElement.TryGetProperty("ok", out var okProp) || okProp.ValueKind != JsonValueKind.True)
            {
                if (doc.RootElement.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String)
                {
                    var err = errProp.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(err))
                        error = Clamp(err, 240);
                }

                return false;
            }

            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
            {
                var id = idProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(id))
                    ticketId = Clamp(id, 40);
            }

            if (doc.RootElement.TryGetProperty("replyToken", out var tokProp) && tokProp.ValueKind == JsonValueKind.String)
            {
                var tok = tokProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(tok) && tok.Length >= 8)
                    replyToken = Clamp(tok, 128);
            }

            if (doc.RootElement.TryGetProperty("continued", out var contProp) && contProp.ValueKind == JsonValueKind.True)
                continued = true;

            if (doc.RootElement.TryGetProperty("followUpId", out var fidProp) && fidProp.ValueKind == JsonValueKind.String)
            {
                var fid = fidProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(fid))
                    followUpId = Clamp(fid, 48);
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<string> ReadBodyCappedAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream(Math.Min(maxBytes, 4096));
        var chunk = new byte[4096];
        int total = 0;

        while (total < maxBytes)
        {
            int toRead = Math.Min(chunk.Length, maxBytes - total);
            int got = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (got == 0)
                break;

            buffer.Write(chunk, 0, got);
            total += got;
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static string? ParseErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var errProp)
                && errProp.ValueKind == JsonValueKind.String)
            {
                var err = errProp.GetString()?.Trim();
                return string.IsNullOrEmpty(err) ? null : Clamp(err, 240);
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string ShortError(Exception ex)
    {
        var text = LogSecrets.Scrub(ex.GetBaseException().Message.Trim());
        return text.Length > 160 ? text[..160] + "…" : text;
    }

    private static string? ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        if (entry is null || entry.Length > 512 * 1024)
            return null;

        using var reader = new StreamReader(entry.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string Clamp(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var trimmed = text.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private static string? NullIfEmpty(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    [GeneratedRegex(@"\bNZ-[A-Z0-9-]{3,32}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex ErrorCodePattern();
}

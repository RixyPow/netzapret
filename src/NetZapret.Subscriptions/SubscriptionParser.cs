using System.Globalization;
using NetZapret.Core;

namespace NetZapret.Subscriptions;

/// <summary>
/// Разбирает тело подписки и её заголовки.
/// </summary>
public static class SubscriptionParser
{
    /// <summary>Сообщение об ошибке, когда по ссылке подписки пришла HTML-страница (отчёт NZ-B990A9, 12.12).</summary>
    public const string HtmlBodyError =
        "сервер вернул веб-страницу (HTML) вместо подписки — проверьте, что вставлена прямая ссылка подписки, а не страница сайта или редирект";

    /// <summary>
    /// Разбирает тело: либо список ссылок по строке на каждую, либо base64
    /// от такого списка. Формат определяется автоматически.
    /// </summary>
    public static (IReadOnlyList<ProxyServer> Servers, IReadOnlyList<string> Errors) ParseBody(string body)
    {
        var (servers, errors) = ParseRaw(body);

        // Описание, приклеенное к имени панелью, — отдельно (ServerDescription):
        // здесь, а не в каждом разборщике, — хвост бывает и у ссылок, и у
        // имён в документе Xray.
        return ([.. servers.Select(s => ServerDescription.Split(s.Tag) is var (name, description) && description is not null
            ? s with { Tag = name, Description = description }
            : s)], errors);
    }

    private static (IReadOnlyList<ProxyServer> Servers, IReadOnlyList<string> Errors) ParseRaw(string body)
    {
        var servers = new List<ProxyServer>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(body))
            return (servers, errors);

        var text = body.Trim().TrimStart('\uFEFF').Trim();

        // Конфиг распознаётся до всего остального. Часть поставщиков отдаёт
        // готовый документ Xray, и серверы в нём лежат в outbounds: ссылок нет
        // вовсе. Ставить проверку ниже нельзя — документ без «://» внутри
        // уходит в разбор base64, не проходит его и объявляется испорченным.
        if (XrayConfigParser.LooksLikeConfig(text))
            return XrayConfigParser.Parse(text);

        // Конфиг mihomo / Clash Meta (YAML с разделом proxies: — обсуждение №87):
        // проверять до «://», потому что в proxy-groups / rule-providers бывают URL.
        if (MihomoConfigParser.LooksLikeConfig(text))
            return MihomoConfigParser.Parse(text);

        // HTML-страница (сайт, редирект, личный кабинет) часто содержит «https://» внутри
        // атрибутов тегов (отчёт NZ-B990A9, 12.12: <meta ...><input id="redir" value="https://...">).
        // Отсекаем до построчного разбора ссылок, чтобы не выдавать сырой HTML и не светить
        // скрытые адреса редиректа в тексте ошибки.
        if (LooksLikeHtml(text))
        {
            errors.Add(HtmlBodyError);
            return (servers, errors);
        }

        // Признак открытого вида — наличие схемы. Пробовать base64 первым нельзя:
        // список ссылок иногда случайно проходит проверку на base64-алфавит.
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            var decoded = Base64.DecodeToString(text);
            if (decoded is null)
            {
                errors.Add("тело подписки не разбирается: ни ссылок, ни корректного base64");
                return (servers, errors);
            }

            text = decoded.Trim().TrimStart('\uFEFF').Trim();

            // И ещё раз после раскодирования: конфиг попадается и запакованным
            // в base64, как обычный список ссылок.
            if (XrayConfigParser.LooksLikeConfig(text))
                return XrayConfigParser.Parse(text);

            if (MihomoConfigParser.LooksLikeConfig(text))
                return MihomoConfigParser.Parse(text);

            if (LooksLikeHtml(text))
            {
                errors.Add(HtmlBodyError);
                return (servers, errors);
            }
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = ProxyUriParser.CleanInput(rawLine);

            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            if (ProxyUriParser.TryParse(line, out var server, out var error))
            {
                servers.Add(server!);
                continue;
            }

            // В публичных списках и постах Telegram в одной строке может быть текст/разметка
            // вокруг ссылки или сразу несколько ссылок: пробуем вытянуть известные схемы.
            var extracted = ProxyUriParser.ExtractLinks(rawLine);
            if (extracted.Count > 0)
            {
                foreach (var candidate in extracted)
                {
                    if (ProxyUriParser.TryParse(candidate, out var parsed, out var candidateError))
                        servers.Add(parsed!);
                    else
                        errors.Add($"{Preview(candidate)}: {candidateError}");
                }

                continue;
            }

            errors.Add($"{Preview(line)}: {error}");
        }

        return (servers, errors);
    }

    /// <summary>Похож ли ответ панели на HTML-разметку вместо списка серверов.</summary>
    internal static bool LooksLikeHtml(string text)
    {
        if (text.Length < 4 || text[0] != '<')
            return false;

        if (text.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<head", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<meta", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<body", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<script", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<title", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<div", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<form", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<center", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<h1", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<style", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<link", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("<pre", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return text.StartsWith("<!--", StringComparison.Ordinal)
            && (text.Contains("<html", StringComparison.OrdinalIgnoreCase)
                || text.Contains("<meta", StringComparison.OrdinalIgnoreCase)
                || text.Contains("<body", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Собирает метаданные подписки из заголовков ответа.
    /// </summary>
    /// <param name="userInfo">Заголовок <c>subscription-userinfo</c>.</param>
    /// <param name="title">Заголовок <c>profile-title</c>.</param>
    /// <param name="updateInterval">Заголовок <c>profile-update-interval</c>.</param>
    /// <param name="extra">
    /// Остальные заголовки поставщика по имени (<c>support-url</c>, <c>announce</c>…);
    /// <c>null</c> — их нет. Те же, что читает Happ (владелец 15.10: «делай»).
    /// </param>
    public static SubscriptionInfo BuildInfo(
        IReadOnlyList<ProxyServer> servers,
        IReadOnlyList<string> errors,
        string? userInfo,
        string? title,
        string? updateInterval,
        Func<string, string?>? extra = null)
    {
        var fields = ParseUserInfo(userInfo);

        long Field(string name) =>
            fields.TryGetValue(name, out var value)
            && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
                ? parsed
                : 0;

        long expire = Field("expire");

        // Верхняя граница DateTimeOffset.MaxValue в секундах (9999-12-31T23:59:59Z):
        // часть панелей шлёт «безлимит» огромным числом или в миллисекундах, и
        // FromUnixTimeSeconds без проверки ронял чтение подписки целиком.
        const long maxUnixSeconds = 253_402_300_799;

        return new SubscriptionInfo
        {
            Servers = servers,
            Errors = errors,
            Title = DecodeTitle(title),
            UploadBytes = Field("upload"),
            DownloadBytes = Field("download"),
            TotalBytes = Field("total"),
            ExpiresAt = expire is > 0 and <= maxUnixSeconds ? DateTimeOffset.FromUnixTimeSeconds(expire) : null,
            UpdateIntervalHours = double.TryParse(updateInterval, NumberStyles.Float, CultureInfo.InvariantCulture, out var hours)
                && double.IsFinite(hours) && hours > 0
                ? hours
                : null,
            SupportUrl = WebLink(extra?.Invoke("support-url")),
            WebPageUrl = WebLink(extra?.Invoke("profile-web-page-url")),
            Announce = DecodeAnnounce(extra?.Invoke("announce")),
            FallbackUrl = PanelLink(extra?.Invoke("fallback-url")),
            NewUrl = PanelLink(extra?.Invoke("new-url")),
        };
    }

    /// <summary>
    /// Адрес панели от самой панели — только https.
    /// </summary>
    /// <remarks>
    /// По нему уйдёт сама подписка, то есть пароль: по открытому http его
    /// прочитал бы любой на пути, а переносом подписки панель могла бы
    /// незаметно понизить защиту навсегда.
    /// </remarks>
    internal static string? PanelLink(string? value) =>
        WebLink(value) is { } link && link.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? link : null;

    /// <summary>Сколько знаков объявления показывать — столько же пускает Happ.</summary>
    public const int AnnounceLimit = 200;

    /// <summary>
    /// Ссылка от панели — только http или https.
    /// </summary>
    /// <remarks>
    /// Кнопки «Поддержка» и «Сайт» открывают её системой, а система откроет
    /// и <c>file:</c>, и <c>ms-settings:</c>, и путь к программе. Панель —
    /// чужой сервер, и запускать по её слову что-то, кроме страницы, нельзя.
    /// Ссылки Telegram у поставщиков — <c>https://t.me/…</c>, их это пропускает.
    /// </remarks>
    internal static string? WebLink(string? value)
    {
        var text = value?.Trim();

        if (string.IsNullOrEmpty(text) || text.Length > 2048 || text.Any(char.IsWhiteSpace))
            return null;

        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && !string.IsNullOrEmpty(uri.Host)
                ? text
                : null;
    }

    /// <summary>
    /// Объявление: открытым текстом или с <c>base64:</c>, одной строкой и не длиннее <see cref="AnnounceLimit"/>.
    /// </summary>
    /// <remarks>
    /// Управляющие знаки вычищаются: строка встаёт в карточку подписки,
    /// и перевод строки или знак направления письма из чужого ответа
    /// разламывал бы её.
    /// </remarks>
    internal static string? DecodeAnnounce(string? value)
    {
        var text = DecodeTitle(value);

        if (text is null)
            return null;

        var clean = new string(text.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? ' ' : c).ToArray());
        clean = string.Join(' ', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        if (clean.Length == 0)
            return null;

        return clean.Length > AnnounceLimit ? clean[..(AnnounceLimit - 1)] + "…" : clean;
    }

    /// <summary>
    /// Разбирает <c>upload=0; download=123; total=456; expire=1790693959</c>.
    /// </summary>
    private static Dictionary<string, string> ParseUserInfo(string? header)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(header))
            return result;

        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = part.IndexOf('=');
            if (equals < 0)
                continue;

            result[part[..equals].Trim()] = part[(equals + 1)..].Trim();
        }

        return result;
    }

    /// <summary>
    /// Название приходит либо открытым текстом, либо с префиксом <c>base64:</c>.
    /// </summary>
    private static string? DecodeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;

        var text = title.Trim();

        const string prefix = "base64:";
        if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return Base64.DecodeToString(text[prefix.Length..]) ?? text;

        return text;
    }

    /// <summary>
    /// Обрезает строку для сообщения об ошибке: в ней учётные данные,
    /// и печатать её целиком в лог не стоит.
    /// </summary>
    private static string Preview(string line)
    {
        int schemeEnd = line.IndexOf("://", StringComparison.Ordinal);
        var scheme = schemeEnd > 0 ? line[..schemeEnd] : "?";

        // Любая ссылка со схемой, '@', '=' или ':' может содержать учётку/токен даже при длине ≤ 24 симв.
        if (schemeEnd > 0 || line.IndexOfAny(['@', '=', ':']) >= 0)
            return $"{scheme}://… ({line.Length} симв.)";

        return line.Length <= 24 ? line : $"{scheme}://… ({line.Length} симв.)";
    }
}

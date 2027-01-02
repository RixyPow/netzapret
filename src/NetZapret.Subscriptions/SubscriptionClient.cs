using System.Net;

namespace NetZapret.Subscriptions;

/// <summary>
/// Скачивает подписку по ссылке.
/// </summary>
/// <remarks>
/// <para>
/// Заголовок User-Agent имеет значение: многие панели отдают разный формат
/// в зависимости от клиента, а некоторые вовсе отказывают неизвестным.
/// </para>
/// <para>
/// Представляемся движком, который ведём. Замер 2026-09-11 на двух живых
/// подписках: под видом Happ одна панель отдаёт готовый конфиг Xray — без имён
/// серверов, с тегами proxy, proxy-2 и повторами, двадцать один вместо
/// двенадцати. Она же под видом sing-box отдаёт обычный список ссылок
/// с флагами и названиями стран. Вторая подписка на оба заголовка отвечает
/// одинаково, так что терять нечего.
/// </para>
/// <para>
/// Своё имя пробовать нельзя: на NetZapret/0.5.3 первая панель ответила
/// отказом. Незнакомых там не любят.
/// </para>
/// <para>
/// Отказ под именем sing-box — повод спросить ещё раз под именем Happ.
/// Замер 24.09 на подписке пользователя, которую поддержка провайдера
/// назвала «работает только в Happ»: sing-box с номером устройства — 404,
/// Happ без номера — 404, Happ с номером — 200 и подписка на 175 КБ.
/// Первым остаётся sing-box: панели, что отвечают обоим, под ним отдают
/// список лучше (замер 11.09 выше).
/// </para>
/// </remarks>
public sealed class SubscriptionClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    /// <summary>
    /// Сколько ждать панель подписки.
    /// </summary>
    /// <remarks>
    /// Было тридцать секунд, и это много для действия, на которое смотрят.
    /// Подписки читаются по очереди, и при трёх ссылках зависшая панель
    /// держала надпись «Читаю подписки…» полторы минуты без единого признака
    /// жизни. Хуже того, запрос уходит через туннель, и когда выход мёртв —
    /// а мёртвым он бывает ровно тогда, когда человек лезет за серверами, —
    /// ждать полную минуту не за чем: ответа не будет.
    /// </remarks>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(12);

    /// <summary>Каким именем назваться панели, если первым она отказала.</summary>
    public const string FallbackUserAgent = "Happ/3.4.0";

    private readonly string[] _userAgents;
    private readonly string _memory;
    private readonly IReadOnlyDictionary<string, string>? _extraHeaders;
    private readonly bool _useAgentMemory;

    /// <param name="memoryPath">Файл памяти имён (<see cref="AgentMemory"/>); <c>null</c> — обычный.</param>
    /// <param name="extraHeaders">Дополнительные HTTP-заголовки запроса (например, заголовки Mikan/Kabosu).</param>
    /// <param name="allowFallback">Переключаться ли на <see cref="FallbackUserAgent"/> при отказе или заглушке.</param>
    public SubscriptionClient(
        HttpClient? http = null,
        string userAgent = "sing-box/1.14.0",
        string? memoryPath = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        bool allowFallback = true)
    {
        _memory = memoryPath ?? AgentMemory.DefaultPath;
        _extraHeaders = extraHeaders is { Count: > 0 } ? extraHeaders : null;
        _useAgentMemory = allowFallback;

        _ownsClient = http is null;
        _http = http ?? new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        }) { Timeout = DefaultTimeout };

        // Имя — на каждый запрос, а не в заголовки клиента: при отказе
        // спрашиваем ещё раз под другим. Заголовки устройства тоже ставятся на
        // каждый запрос, чтобы не мутировать переданный извне HttpClient.
        _userAgents = !allowFallback || string.Equals(userAgent, FallbackUserAgent, StringComparison.OrdinalIgnoreCase)
            ? [userAgent]
            : [userAgent, FallbackUserAgent];
    }

    /// <summary>Создаёт клиент с учётом выбранного пресета <c>User-Agent</c> конкретной подписки.</summary>
    public static SubscriptionClient Create(
        SubscriptionFetchProfile? profile,
        HttpClient? http = null,
        string? memoryPath = null)
    {
        var (isAuto, fixedUa, extraHeaders) = SubscriptionUserAgent.Resolve(profile);
        return isAuto
            ? new SubscriptionClient(http, SubscriptionUserAgent.DefaultSingBoxUserAgent, memoryPath)
            : new SubscriptionClient(http, fixedUa!, memoryPath, extraHeaders, allowFallback: false);
    }

    private const int MaxBodyBytes = 5 * 1024 * 1024;

    /// <summary>
    /// Скачивает и разбирает подписку.
    /// </summary>
    /// <exception cref="HttpRequestException">Если сервер вернул ошибку.</exception>
    public async Task<SubscriptionInfo> FetchAsync(Uri subscriptionUrl, CancellationToken cancellationToken)
    {
        // Ссылки вида happ://add/https://... — обёртка клиента вокруг обычного URL.
        var target = Unwrap(subscriptionUrl);
        WentAroundTunnel = false;

        try
        {
            return await FetchWithAsync(_http, target, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (Unreached(ex, cancellationToken))
        {
            // Через туннель панель не ответила — спросить мимо него (PanelBypass).
            // Не вышло и так — отказ прежний: он про то, что видит человек.
            if (!await PanelBypass.TunnelledAsync(target.Host, cancellationToken).ConfigureAwait(false)
                || PanelBypass.Client(_http.Timeout == Timeout.InfiniteTimeSpan ? DefaultTimeout : _http.Timeout) is not { } direct)
            {
                throw;
            }

            using (direct)
            {
                try
                {
                    var info = await FetchWithAsync(direct, target, cancellationToken).ConfigureAwait(false);
                    WentAroundTunnel = true;
                    return info;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex);
                    throw;
                }
            }
        }
    }

    /// <summary>Прочитана ли подписка последним разом мимо туннеля (<see cref="PanelBypass"/>).</summary>
    public bool WentAroundTunnel { get; private set; }

    /// <summary>Панель не ответила вовсе — а не ответила отказом: такое лечится другой дорогой.</summary>
    private static bool Unreached(Exception ex, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && ex is TaskCanceledException or HttpRequestException { StatusCode: null };

    /// <summary>
    /// Выполняет GET-запрос подписки с ручным проходом редиректов (до 5 шагов),
    /// запрещая понижение HTTPS → HTTP (иначе ссылка-токен и заголовки устройства ушли бы открыто).
    /// </summary>
    private static async Task<HttpResponseMessage> SendPreservingHttpsAsync(
        HttpClient http,
        Uri initialUri,
        string agent,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken cancellationToken)
    {
        var current = initialUri;
        bool startedHttps = string.Equals(initialUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

        for (int hop = 0; hop <= 5; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);

            if (!request.Headers.UserAgent.TryParseAdd(agent))
                request.Headers.TryAddWithoutValidation("User-Agent", agent);

            // Номер устройства — на каждый запрос: заранее не узнать, какая
            // панель с привязкой к устройству, а лишний заголовок обычной
            // панели ничего не стоит (DeviceIdentity).
            foreach (var (name, value) in DeviceIdentity.Headers())
                request.Headers.TryAddWithoutValidation(name, value);

            if (extraHeaders is not null)
            {
                foreach (var (name, value) in extraHeaders)
                {
                    if (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                        continue;

                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }

            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                && response.Headers.Location is { } location)
            {
                if (hop == 5)
                {
                    response.Dispose();
                    throw new HttpRequestException(
                        "Слишком много перенаправлений панели подписки.",
                        inner: null,
                        statusCode: response.StatusCode);
                }

                Uri? next = location.IsAbsoluteUri
                    ? location
                    : Uri.TryCreate(current, location, out var resolved) ? resolved : null;

                if (next is null
                    || (!string.Equals(next.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(next.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
                {
                    response.Dispose();
                    throw new HttpRequestException(
                        "Панель подписки вернула некорректный адрес перенаправления.",
                        inner: null,
                        statusCode: response.StatusCode);
                }

                if (startedHttps && !string.Equals(next.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    response.Dispose();
                    throw new HttpRequestException(
                        "Перенаправление подписки на небезопасный HTTP отклонено.",
                        inner: null,
                        statusCode: response.StatusCode);
                }

                response.Dispose();
                current = next;
                continue;
            }

            return response;
        }

        throw new HttpRequestException("Слишком много перенаправлений панели подписки.");
    }

    private async Task<SubscriptionInfo> FetchWithAsync(HttpClient http, Uri target, CancellationToken cancellationToken)
    {
        HttpResponseMessage? response = null;

        try
        {
            // Запомненное имя — первым: подписка «только для Happ» иначе
            // начинала каждое чтение с заведомого 404 под именем sing-box.
            // При явно выбранном пользователем User-Agent память авто-режима не используется.
            var remembered = _useAgentMemory ? AgentMemory.Get(target, _memory) : null;
            var agents = remembered is not null && _userAgents.Contains(remembered)
                ? _userAgents.Where(a => a == remembered).Concat(_userAgents.Where(a => a != remembered)).ToArray()
                : _userAgents;

            string? used = null;

            // Заглушка, полученная под одним именем, — на случай, если под
            // другими ничего лучше не выйдет: тогда отдаём её, как прежде.
            (SubscriptionInfo Info, string Body, string Agent)? stub = null;

            for (int i = 0; i < agents.Length; i++)
            {
                var agent = agents[i];
                used = agent;

                response?.Dispose();

                response = await SendPreservingHttpsAsync(http, target, agent, _extraHeaders, cancellationToken).ConfigureAwait(false);

                // Отказ «такого нет» или «не для тебя» — пробуем другое имя;
                // сбой самой панели (5xx) другим именем не лечится.
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                    continue;

                response.EnsureSuccessStatusCode();

                var info = await ParseAsync(response, cancellationToken).ConfigureAwait(false);

                // Панель ответила «200», но пустым/неразбираемым телом без серверов (например,
                // HTML-страница или пустое тело на незнакомый User-Agent — обсуждение №80) или заглушкой
                // (список на один адрес без шифрования: замер 28.09, Trust — под sing-box
                // 48 «серверов» на convert-flow.net:443 без TLS, под Happ — 123 настоящих
                // с Reality). Пробуем следующий User-Agent, сохраняя первый ответ на случай,
                // если лучше ничего не вернётся.
                if ((info.Servers.Count == 0 || LooksLikeStub(info)) && i < agents.Length - 1)
                {
                    stub ??= (info, LastBody ?? string.Empty, agent);
                    continue;
                }

                // Последний агент тоже вернул пустоту или заглушку — отдаём первый ответ
                // и не запоминаем запасной User-Agent: он ничем не помог.
                if ((info.Servers.Count == 0 || LooksLikeStub(info)) && stub is { } emptyFallback)
                {
                    LastBody = emptyFallback.Body;
                    return emptyFallback.Info;
                }

                // Сработало не имя по умолчанию — запомнить; сработало оно —
                // забыть: панель могла снова начать отвечать обоим. Пустой ответ
                // или заглушку в память не пишем, чтобы не закреплять неудачный User-Agent.
                if (_useAgentMemory && info.Servers.Count > 0 && !LooksLikeStub(info))
                    AgentMemory.Set(target, agent == _userAgents[0] ? null : agent, _memory);
                return info;
            }

            if (stub is { } fallback)
            {
                LastBody = fallback.Body;
                return fallback.Info;
            }

            response!.EnsureSuccessStatusCode();

            if (_useAgentMemory)
                AgentMemory.Set(target, used == _userAgents[0] ? null : used, _memory);
            return await ParseAsync(response, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            response?.Dispose();
        }
    }

    /// <summary>
    /// Похож ли ответ на заглушку для нелюбимого клиента.
    /// </summary>
    /// <remarks>
    /// Несколько серверов, все на одном адресе и порту, и ни у одного нет
    /// шифрования (ни TLS, ни Reality). Настоящая подписка так не выглядит:
    /// разные страны — разные адреса, а голый VLESS на 443 ТСПУ узнаёт
    /// с первого пакета. Один сервер заглушкой не считается — бывают
    /// подписки из одного.
    /// </remarks>
    internal static bool LooksLikeStub(SubscriptionInfo info) =>
        info.Servers.Count > 1
        && info.Servers.Select(s => $"{s.Host}:{s.Port}").Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
        && info.Servers.All(s => string.IsNullOrEmpty(s.Security) || string.Equals(s.Security, "none", StringComparison.OrdinalIgnoreCase));

    /// <summary>Тело последнего удачного ответа — для запаса пула (<see cref="SubscriptionPool"/>).</summary>
    /// <remarks>Пароль, как и ссылка: не печатается и не пишется в журнал.</remarks>
    public string? LastBody { get; private set; }

    private async Task<SubscriptionInfo> ParseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await ReadBodyCappedAsync(response.Content, cancellationToken).ConfigureAwait(false);
        LastBody = body;
        var (servers, errors) = SubscriptionParser.ParseBody(body);

        return SubscriptionParser.BuildInfo(
            servers,
            errors,
            Header(response, "subscription-userinfo"),
            Header(response, "profile-title"),
            Header(response, "profile-update-interval"),
            name => Header(response, name));
    }

    /// <summary>Читает тело ответа не больше <see cref="MaxBodyBytes"/> (5 МБ), чтобы мусорный поток не съел память.</summary>
    private static async Task<string> ReadBodyCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > MaxBodyBytes)
            throw new InvalidDataException($"ответ панели превышает допустимый размер ({MaxBodyBytes / (1024 * 1024)} МБ)");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;

            total += read;
            if (total > MaxBodyBytes)
                throw new InvalidDataException($"ответ панели превышает допустимый размер ({MaxBodyBytes / (1024 * 1024)} МБ)");

            buffer.Write(chunk, 0, read);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>Пояснение для шифрованных ссылок Happ (<c>happ://crypt…</c>).</summary>
    public const string EncryptedHappMessage =
        "Шифрованная ссылка happ://crypt… работает только в клиенте Happ — расшифровать её другие программы не могут. "
        + "Попросите у продавца обычную ссылку подписки (https://…).";

    /// <summary>Шифрованная ссылка Happ (<c>happ://crypt…</c>), которую может открыть только сам Happ.</summary>
    public static bool IsEncryptedHapp(string? text) =>
        text is not null && text.TrimStart().StartsWith("happ://crypt", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Разворачивает ссылку-обёртку клиента (<c>happ://</c>, <c>kabosu://</c>,
    /// <c>clash://</c>, <c>mihomo://</c>, <c>v2raytun://</c>, <c>sing-box://</c>, <c>sn://</c>)
    /// в обычный HTTP/HTTPS-адрес.
    /// </summary>
    public static Uri Unwrap(Uri url) =>
        TryUnwrap(url.OriginalString, out var unwrapped) && unwrapped is not null ? unwrapped : url;

    /// <summary>
    /// Разворачивает строковую ссылку или обёртку клиента (до 3 вложенных слоёв)
    /// в валидный <c>http://</c> или <c>https://</c> URI.
    /// </summary>
    /// <remarks>
    /// Работает со строкой до <see cref="Uri.TryCreate"/>, потому что обёртки вида
    /// <c>kabosu://https://panel.example/sub</c> содержат второе двоеточие в authority
    /// и отклоняются парсером URI целиком. (Поддержка <c>kabosu://</c>, <c>v2raytun://</c>
    /// и <c>sing-box://</c> перенесена с учётом Aclerr/netzapret-sub-ua-bridge, MIT.)
    /// </remarks>
    public static bool TryUnwrap(string? rawInput, out Uri? unwrapped)
    {
        unwrapped = null;

        if (string.IsNullOrWhiteSpace(rawInput))
            return false;

        var candidate = rawInput.Trim().Trim('"', '\'', '<', '>');
        if (candidate.Length == 0 || candidate.Any(char.IsControl))
            return false;

        for (int depth = 0; depth < 3; depth++)
        {
            var next = UnwrapSingleLayer(candidate);
            if (next is null || string.Equals(next, candidate, StringComparison.Ordinal))
                break;

            candidate = next.Trim();
        }

        if (Uri.TryCreate(candidate, UriKind.Absolute, out var parsed) && IsHttpUri(parsed))
        {
            unwrapped = parsed;
            return true;
        }

        return false;
    }

    private static string? UnwrapSingleLayer(string text)
    {
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        // Обёртки с query-параметром ?url= или ?sub= (clash, mihomo, sn, kabosu, happ, v2raytun, sing-box).
        if (TryExtractWrappedQueryUrl(text, out var queryTarget))
            return queryTarget;

        // Префиксные обёртки: здесь внутренний URL идёт путём целиком — обрезать по '&' нельзя,
        // иначе потеряются query-параметры самой подписки (?token=x&flag=1).
        ReadOnlySpan<string> prefixes =
        [
            "happ://add/",
            "kabosu://add/",
            "kabosu://import/",
            "kabosu://",
            "v2raytun://import/",
            "clash://install-config/",
            "mihomo://install-config/",
        ];

        foreach (var prefix in prefixes)
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var rest = text[prefix.Length..].Trim();
            if (rest.Length == 0)
                return null;

            if (rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || rest.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                return rest;
            }

            if (rest.StartsWith("https%3A", StringComparison.OrdinalIgnoreCase)
                || rest.StartsWith("http%3A", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var decoded = Uri.UnescapeDataString(rest);
                    if (decoded.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        || decoded.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    {
                        return decoded;
                    }
                }
                catch (UriFormatException)
                {
                    return null;
                }
            }

            // Часть клиентов Mikan/Kabosu опускает схему после kabosu:// (например, kabosu://panel.example/sub/token).
            if (prefix.Equals("kabosu://", StringComparison.OrdinalIgnoreCase)
                && !rest.Contains("://", StringComparison.Ordinal))
            {
                var withoutLeadingSlash = rest.TrimStart('/');
                if (withoutLeadingSlash.Length > 0 && !withoutLeadingSlash.Contains(' '))
                    return "https://" + withoutLeadingSlash;
            }
        }

        return null;
    }

    private static bool TryExtractWrappedQueryUrl(string text, out string? target)
    {
        target = null;

        int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
            return false;

        var scheme = text[..schemeEnd].ToLowerInvariant();
        if (scheme is not ("clash" or "mihomo" or "sn" or "kabosu" or "happ" or "v2raytun" or "sing-box"))
            return false;

        int queryStart = text.IndexOf('?', schemeEnd + 3);
        if (queryStart < 0 || queryStart >= text.Length - 1)
            return false;

        var query = text[(queryStart + 1)..];
        int hashIdx = query.IndexOf('#');
        if (hashIdx >= 0)
            query = query[..hashIdx];

        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0)
                continue;

            var key = part[..eq].Trim();
            if (!key.Equals("url", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("sub", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rawVal = part[(eq + 1)..];
            try
            {
                var decoded = Uri.UnescapeDataString(rawVal.Replace('+', ' ')).Trim();
                if (decoded.Length > 0)
                {
                    target = decoded;
                    return true;
                }
            }
            catch (UriFormatException)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsHttpUri(Uri uri) =>
        uri.IsAbsoluteUri
        && (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        && !string.IsNullOrEmpty(uri.Host);

    private static string? Header(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out var values))
            return values.FirstOrDefault();

        if (response.Content.Headers.TryGetValues(name, out var contentValues))
            return contentValues.FirstOrDefault();

        return null;
    }

    public void Dispose()
    {
        if (_ownsClient)
            _http.Dispose();
    }
}

namespace NetZapret.ModApi;

/// <summary>
/// Разобранный кандидат VPN-сервера, возвращаемый хостом из <see cref="IModProxyTools.ParseContent"/>.
/// Поле <see cref="RawPayload"/> содержит исходную ссылку или JSON исходящего и является секретом —
/// его нельзя писать в журналы и сообщения об ошибках.
/// </summary>
public sealed record ModProxyCandidate
{
    /// <summary>Исходная строка ссылки (<c>scheme://…</c>) или санитизированный JSON исходящего <c>sing-box</c>. Секрет.</summary>
    public required string RawPayload { get; init; }

    /// <summary><c>true</c>, если <see cref="RawPayload"/> — URI-ссылка; <c>false</c>, если JSON исходящего <c>sing-box</c>.</summary>
    public required bool IsUri { get; init; }

    /// <summary>Необратимый хэш-идентификатор подключения для дедупликации (без ключей и паролей).</summary>
    public required string Identity { get; init; }

    /// <summary>Исходное имя (тег) сервера.</summary>
    public required string Tag { get; init; }

    /// <summary>Название протокола (<c>vless</c>, <c>trojan</c>, <c>hysteria2</c>, <c>shadowsocks</c>, <c>vmess</c>, <c>tuic</c>, <c>anytls</c>, <c>wireguard</c> и др.).</summary>
    public required string Protocol { get; init; }

    /// <summary>Защита транспорта (<c>reality</c>, <c>tls</c>, <c>none</c>).</summary>
    public required string Security { get; init; }

    /// <summary>Транспорт (<c>tcp</c>, <c>ws</c>, <c>grpc</c>, <c>xhttp</c>, <c>udp</c>, <c>mkcp</c> и др.).</summary>
    public required string Transport { get; init; }

    /// <summary>Хост (домен или IP) сервера.</summary>
    public required string Host { get; init; }

    /// <summary>Порт сервера.</summary>
    public required int Port { get; init; }

    /// <summary>Пригоден ли сервер для компиляции в <c>sing-box</c>.</summary>
    public required bool IsUsable { get; init; }

    /// <summary>Причина пропуска, если <see cref="IsUsable"/> равен <c>false</c>.</summary>
    public string? UnusableReason { get; init; }

    /// <summary>Указывает ли ссылка/конфиг на постквантовый REALITY (<c>pqv</c>/<c>mldsa65Verify</c>/<c>support_x25519mlkem768</c>).</summary>
    public bool RealityMlkemHint { get; init; }
}

/// <summary>Итог разбора текста подписки или набора ссылок.</summary>
/// <param name="Candidates">Разобранные кандидаты серверов.</param>
/// <param name="ErrorCount">Сколько строк или записей не удалось разобрать.</param>
/// <param name="UnknownQueryKeys">Безопасные канонические имена незнакомых параметров ссылок (без значений).</param>
public sealed record ModProxyParseResult(
    IReadOnlyList<ModProxyCandidate> Candidates,
    int ErrorCount,
    IReadOnlyList<string> UnknownQueryKeys);

/// <summary>Параметры проверки списка кандидатов через временный <c>sing-box</c>.</summary>
public sealed record ModProxyProbeOptions
{
    /// <summary>Максимум одновременных проб (хост ограничивает 1..12 в одиночном и 1..32 в пакетном режиме).</summary>
    public int MaxParallelism { get; init; } = 6;

    /// <summary>Таймаут одного HTTP-запроса проверки связности, мс (1000..10000).</summary>
    public int RequestTimeoutMs { get; init; } = 3000;

    /// <summary>Общий бюджет времени на один сервер, мс (2000..20000).</summary>
    public int TotalTimeoutMs { get; init; } = 8000;

    /// <summary>Определять двухбуквенный код страны выхода через Cloudflare trace (без сохранения IP).</summary>
    public bool DetectCountry { get; init; } = true;

    /// <summary>Выполнять лёгкий тест скорости скачивания для живых серверов.</summary>
    public bool MeasureSpeed { get; init; }

    /// <summary>Размер тестового скачивания в байтах (хост ограничивает 64 КБ .. 2 МБ).</summary>
    public int SpeedTestBytes { get; init; } = 524_288;

    /// <summary>Свой адрес проверки связности (HTTP 204/2xx); <c>null</c> — стандартный список NetZapret.</summary>
    public string? ConnectivityUrl { get; init; }

    /// <summary>
    /// Проверять кандидатов пачками (до 80 серверов в одном процессе <c>sing-box</c> с разводкой по <c>auth_user</c>)
    /// вместо отдельного процесса на каждый сервер — в 5–10 раз быстрее на больших списках.
    /// </summary>
    public bool UseBatchEngine { get; init; }

    /// <summary>
    /// В пакетном режиме заранее отсеивать недоступные TCP-порты быстрым параллельным подключением
    /// (UDP-протоколы вроде Hysteria2/TUIC не затрагиваются).
    /// </summary>
    public bool TcpPrecheck { get; init; }

    /// <summary>
    /// Обязательная проверка скачивания реального объёма данных в байтах (<c>0</c> — выключено; иначе 64 КБ .. 2 МБ).
    /// Отсекает узлы с заморозкой ТСПУ на 16–32 КБ и сразу вычисляет <see cref="ModProxyProbeItemResult.DownloadMbps"/>.
    /// </summary>
    public int VerifyPayloadBytes { get; init; }
}

/// <summary>Итог проверки одного кандидата через временный <c>sing-box</c>.</summary>
public sealed record ModProxyProbeItemResult
{
    /// <summary>Проверявшийся кандидат.</summary>
    public required ModProxyCandidate Candidate { get; init; }

    /// <summary>Прошёл ли сервер проверку реальным запросом.</summary>
    public required bool Alive { get; init; }

    /// <summary>Время отклика в миллисекундах (если <see cref="Alive"/>).</summary>
    public int? LatencyMs { get; init; }

    /// <summary>Оценка скорости скачивания в Мбит/с (если включался замер скорости).</summary>
    public double? DownloadMbps { get; init; }

    /// <summary>Двухбуквенный ISO-код страны выхода (например, <c>"DE"</c>, <c>"NL"</c>, <c>"RU"</c>).</summary>
    public string? CountryCode { get; init; }

    /// <summary>Краткая причина отказа без секретов (если не <see cref="Alive"/>).</summary>
    public string? Error { get; init; }

    /// <summary>Понадобился ли серверу REALITY постквантовый режим <c>support_x25519mlkem768</c>.</summary>
    public bool? RealityMlkemUsed { get; init; }
}

/// <summary>Сведения о собственной локальной подписке мода на вкладке «VPN».</summary>
/// <param name="Exists">Существует ли сейчас подписка мода в книге подписок и на диске.</param>
/// <param name="LocalUrl">Локальный адрес (<c>local://…</c>), если подписка существует.</param>
/// <param name="Name">Название подписки на вкладке «VPN».</param>
/// <param name="InPool">Включена ли подписка в рабочий пул движка.</param>
/// <param name="ServerCount">Число серверов в файле подписки.</param>
/// <param name="UpdatedAt">Время последнего обновления файла.</param>
public sealed record ModSubscriptionInfo(
    bool Exists,
    string? LocalUrl,
    string Name,
    bool InPool,
    int ServerCount,
    DateTimeOffset? UpdatedAt);

/// <summary>Итог записи или обновления собственной локальной подписки мода.</summary>
/// <param name="Ok">Удалось ли сохранить подписку.</param>
/// <param name="Message">Читаемый итог операции.</param>
/// <param name="SavedCount">Сколько серверов сохранено в подписку.</param>
/// <param name="Info">Актуальные сведения о подписке после сохранения.</param>
public sealed record ModSubscriptionWriteResult(
    bool Ok,
    string Message,
    int SavedCount,
    ModSubscriptionInfo? Info);

/// <summary>Итог сборки проверенного тела подписки через <c>sing-box check</c>.</summary>
/// <param name="Body">Готовое тело подписки (список URI или JSON <c>sing-box</c>).</param>
/// <param name="ValidCount">Сколько серверов прошло проверку.</param>
/// <param name="RejectedCount">Сколько серверов отсеял <c>sing-box check</c>.</param>
public sealed record ModValidatedSubscriptionBody(
    string Body,
    int ValidCount,
    int RejectedCount);

/// <summary>
/// Безопасный фасад парсера ссылок, пробника серверов и собственных локальных подписок
/// для C#-модов NetZapret (например, коллекторов бесплатных конфигураций).
/// </summary>
/// <remarks>
/// Мод пользуется единым парсером, дедупликацией, пробником <c>sing-box</c> и валидатором
/// NetZapret без дублирования кода. Доступ к подпискам строго изолирован: мод может читать,
/// обновлять и удалять только собственные локальные подписки (<c>local://…</c>) и не видит
/// личные подписки и ключи пользователя.
/// </remarks>
public interface IModProxyTools
{
    /// <summary>Найден ли рядом с программой <c>sing-box.exe</c> для живой проверки серверов.</summary>
    bool IsProbeAvailable { get; }

    /// <summary>
    /// Разбирает произвольный текст (URI-ссылки, base64, Markdown/Telegram-посты,
    /// Xray JSON, sing-box JSON, Mihomo YAML) единым парсером NetZapret.
    /// </summary>
    ModProxyParseResult ParseContent(string content, bool deduplicate = true);

    /// <summary>Извлекает прокси-ссылки из произвольного текста (посты, Markdown, склеенные строки).</summary>
    IReadOnlyList<string> ExtractLinks(string text);

    /// <summary>Заменяет или удаляет название (<c>#fragment</c>) у прокси-ссылки, не ломая сырые <c>#</c> в пароле.</summary>
    string ReplaceFragment(string uri, string? newTag);

    /// <summary>
    /// Проверяет кандидатов через временные изолированные процессы <c>sing-box</c> без TUN:
    /// быстрый пинг, опционально определение страны выхода и лёгкий замер скорости.
    /// </summary>
    Task<IReadOnlyList<ModProxyProbeItemResult>> ProbeManyAsync(
        IReadOnlyList<ModProxyCandidate> candidates,
        ModProxyProbeOptions options,
        Action<ModProxyProbeItemResult>? onProgress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Собирает итоговое тело локальной подписки с переименованием тегов и защитной проверкой
    /// через <c>sing-box check</c> (невалидные исходящие отбрасываются).
    /// </summary>
    Task<ModValidatedSubscriptionBody> BuildValidatedSubscriptionBodyAsync(
        IReadOnlyList<(ModProxyCandidate Candidate, string Tag)> items,
        CancellationToken cancellationToken = default);

    /// <summary>Возвращает состояние собственной локальной подписки этого мода в слоте <paramref name="slot"/>.</summary>
    ModSubscriptionInfo GetOwnSubscription(string slot = "default");

    /// <summary>
    /// Возвращает разобранные серверы из собственной локальной подписки этого мода
    /// (строго из своего слота, без доступа к личным подпискам и ключам пользователя).
    /// </summary>
    IReadOnlyList<ModProxyCandidate> ReadOwnSubscription(string slot = "default") => [];

    /// <summary>
    /// Создаёт или обновляет собственную локальную подписку мода (<c>local://…</c>)
    /// в <c>config\subscriptions\</c> и регистрирует её в книге подписок вкладки «VPN».
    /// </summary>
    ModSubscriptionWriteResult SaveOwnSubscription(
        string name,
        string body,
        bool enableInPool,
        string slot = "default");

    /// <summary>Удаляет собственную локальную подписку мода из книги подписок и с диска.</summary>
    bool RemoveOwnSubscription(string slot = "default");

    /// <summary>
    /// Возвращает растровую иконку флага страны (<c>Assets\flags\&lt;code&gt;.png</c>)
    /// по двухбуквенному ISO-коду (например, <c>"DE"</c>, <c>"NL"</c>); <c>null</c>, если картинки нет.
    /// </summary>
    ModIcon? GetCountryFlagIcon(string? countryCode) => null;
}

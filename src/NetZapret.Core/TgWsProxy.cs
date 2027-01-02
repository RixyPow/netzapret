using System.Security.Cryptography;

namespace NetZapret.Core;

/// <summary>
/// Прокси для Telegram Desktop без VPN — tg-ws-proxy-rs третьим движком.
/// </summary>
/// <remarks>
/// <para>
/// Порт на Rust (valnesfjord/tg-ws-proxy-rs, MIT) программы Flowseal
/// tg-ws-proxy (MIT): локальный прокси MTProto, который ведёт трафик Telegram
/// через WebSocket по TLS — к веб-адресам самого Telegram или через домены
/// за Cloudflare. Владелец 07.10: «я хочу готовый прокси как экзешник» —
/// и из двух готовых выбран порт: он консольный и встаёт под надзор, как
/// winws2 и sing-box, а у оригинала под Windows есть только программа
/// с треем и окнами.
/// </para>
/// <para>
/// Замер 07.10 у владельца, «Десинк», туннеля нет (sing-box не запущен,
/// из адаптеров один Wi-Fi), Telegram Desktop на 127.0.0.1:1443. Без
/// <c>--default-domains</c> — переписка шла (DC2 и DC4 через WebSocket),
/// медиа нет: DC203 не знает адреса WebSocket и падал на прямом TCP,
/// 29 таймаутов из 35. С ним — «всё идеально грузит»: DC203 через
/// Cloudflare 14 раз из 14. Список доменов берётся с GitHub, а не ответил —
/// зашитый в сам прокси.
/// </para>
/// <para>
/// Только на этой машине: <c>--host 127.0.0.1</c> — без него прокси слушает
/// все адреса, если видит локальную сеть, — и <c>--link-ip 127.0.0.1</c>:
/// без него в ссылку попадал адрес нашего TUN (172.19.0.1, тот же замер).
/// </para>
/// </remarks>
public static class TgWsProxy
{
    public const int DefaultPort = 1443;

    /// <summary>Порт входа SOCKS5 у самого tg-ws-proxy-rs по умолчанию.</summary>
    public const int DefaultSocksPort = 1080;

    /// <summary>Переменная, из которой прокси берёт секрет, — чтобы его не было в командной строке.</summary>
    public const string SecretVariable = "TG_SECRET";

    /// <summary>Строка вывода, после которой прокси принимает соединения.</summary>
    public const string ListeningMarker = "Listening on";

    /// <summary>Где движок лежит в поставке.</summary>
    public static string Executable(string? baseDirectory = null) =>
        Path.Combine(
            baseDirectory ?? AppPaths.ProgramDirectory,
            "engines",
            "tg-ws-proxy",
            OperatingSystem.IsWindows() ? "tg-ws-proxy.exe" : "tg-ws-proxy");

    /// <summary>Новый секрет — 16 случайных байтов, 32 шестнадцатеричных знака.</summary>
    public static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>Годится ли строка в секрет прокси.</summary>
    public static bool IsSecret(string? secret) =>
        secret is { Length: 32 } && secret.All(Uri.IsHexDigit);

    /// <summary>
    /// Ссылка для Telegram Desktop: щелчок по ней добавляет прокси.
    /// </summary>
    /// <remarks>
    /// Секрет с приставкой <c>dd</c> — режим «padded», в котором прокси
    /// принимает соединения (его вывод: «Inbound mode: padded MTProto dd»).
    /// </remarks>
    public static string Link(int port, string secret, string server = "127.0.0.1") =>
        $"tg://proxy?server={server}&port={port}&secret=dd{secret}";

    /// <summary>Адрес входа SOCKS5 для клиентов и утилит.</summary>
    public static string SocksAddress(int port, string server = "127.0.0.1") =>
        $"socks5://{server}:{port}";

    /// <summary>Порт входа SOCKS5 в допустимых пределах и не совпадающий с портом MTProto.</summary>
    public static int SocksPort(int port, int mtprotoPort = DefaultPort)
    {
        int valid = port is >= 1024 and <= 65535 ? port : DefaultSocksPort;
        return valid == mtprotoPort
            ? (valid == DefaultSocksPort ? DefaultSocksPort + 1 : DefaultSocksPort)
            : valid;
    }

    /// <summary>Не спорит ли порт SOCKS5 прокси Telegram с локальным прокси VPN.</summary>
    public static string? SocksProblem(AppSettings settings)
    {
        int port = SocksPort(settings.TelegramProxySocksPort, settings.TelegramProxyPort);

        if (settings.LocalProxyActive && port == settings.LocalProxyPort)
            return $"Порт {port} занят локальным прокси VPN — смените его порт в «Настройках туннеля».";

        return null;
    }

    /// <summary>
    /// Настройки с включённым или выключенным прокси.
    /// </summary>
    /// <remarks>
    /// Секрет создаётся при первом включении и дальше не меняется: Telegram
    /// помнит прокси с ним, и новый секрет на каждое включение заставлял бы
    /// подключать его заново. Одно место для вкладки «TG Proxy» и мастера.
    /// </remarks>
    public static AppSettings Switch(AppSettings settings, bool on) => settings with
    {
        TelegramProxy = on,
        TelegramProxySecret = on && !IsSecret(settings.TelegramProxySecret)
            ? NewSecret()
            : settings.TelegramProxySecret,
    };

    /// <summary>Ключи запуска; секрет — не здесь, а в <see cref="SecretVariable"/>.</summary>
    /// <remarks>
    /// <para>
    /// <c>--default-domains</c> — ради медиа: без него DC203 и прочие дата-центры
    /// без прямого адреса шли на голый TCP и падали (замер 07.10, 29 таймаутов
    /// из 35). Но этот ключ молча снимает и прямые адреса по умолчанию (DC2 и DC4
    /// → 149.154.167.220): в шапке запуска «Target DC IPs:» пусто у 2.5.2, 2.5.4
    /// и 2.5.6, и весь Telegram шёл через домены Cloudflare общего списка. 21.10
    /// у владельца из них жили два, и те через раз: за 3,5 ч 321 соединение,
    /// 292 ответа 503 и 20 таймаутов на пути, 80 сеансов Telegram закрыл сам без
    /// единого байта — «работает нестабильно». Поэтому прямые адреса задаются
    /// явно (<see cref="TgWsProxyRoutes"/>), а Cloudflare остаётся запасным путём, —
    /// выключателями на вкладке «TG Proxy», по умолчанию выключенными (владелец 21.10).
    /// </para>
    /// <para>
    /// <c>--no-h2</c> — медиа через Cloudflare по WebSocket, как до 2.7.0. С 2.7.0
    /// прокси по умолчанию шлёт их запросами HTTP/2 к <c>/api</c>, и у владельца
    /// 05.11 картинки в Telegram перестали грузиться: прямой адрес ушёл
    /// в «остывание», все 180 сеансов медиа по HTTP/2 (stopblocking, nebally,
    /// sadnews…) повисли — ни одного закрытия, ни байта, Telegram открывал новые
    /// каждые 0,25 с. На 2.6.0 те же домены по WebSocket отдали медиа 101 МБ.
    /// Откат на WebSocket при неудаче HTTP/2 у прокси есть, но висящий сеанс
    /// неудачей не считается.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<string> Arguments(int port, TgWsProxyRoutes? routes = null)
    {
        routes ??= new TgWsProxyRoutes();

        var arguments = new List<string>
        {
            // Доступ из локальной сети (обсуждение №70) — все адреса машины, чтобы
            // телефон в том же Wi-Fi подключился по домашнему адресу. Ссылку прокси
            // по-прежнему с 127.0.0.1: свою ссылку для телефона окно собирает само
            // (Link с PhysicalNetwork.LocalAddress), а адрес в ссылке прокси — это
            // и был бы адрес TUN.
            "--host", routes.Lan ? "0.0.0.0" : "127.0.0.1",
            "--link-ip", "127.0.0.1",
            "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--default-domains",
            "--no-h2",
        };

        if (routes.DirectMain)
        {
            foreach (var target in DirectMain)
                arguments.AddRange(["--dc-ip", target]);
        }

        if (routes.DirectOther)
        {
            foreach (var target in DirectOther)
                arguments.AddRange(["--dc-ip", target]);
        }

        // Рабочие домены Cloudflare по замеру автонастройки — первыми: прокси
        // ставит --cf-domain перед общим списком --default-domains (2.6.0, 03.11),
        // и мёртвые 503 из его начала дальше не перебираются первыми.
        if (routes.CfDomains is { Count: > 0 } domains)
            arguments.AddRange(["--cf-domain", string.Join(",", domains)]);

        // Проверенные адреса IPv4 Cloudflare — из автонастройки (02.12).
        // tg-ws-proxy-rs 2.7.2 подключается через tokio TcpStream::connect((host, port))
        // без Happy Eyeballs и предпочтения IPv4: на системах с link-local IPv6 DNS и
        // без глобального IPv6 (отчёт 27.11) все 599 попыток уходили на AAAA и падали
        // по таймауту, хотя IPv4 отвечал за ~130 мс. --cf-ip заставляет стучаться прямо
        // на рабочий крайний IPv4 Cloudflare, сохраняя реальные SNI и Host.
        if (routes.CfIps is { Count: > 0 } ips)
            arguments.AddRange(["--cf-ip", string.Join(",", ips)]);

        int timeout = CfTimeout(routes.CfConnectTimeout);

        if (timeout != DefaultCfConnectTimeout)
        {
            arguments.AddRange(["--cf-connect-timeout",
                timeout.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        // Обсуждение №50 (23.12): у части провайдеров TLS-рукопожатие к Cloudflare
        // рвётся или зависает, тогда как WebSocket по открытому HTTP на порту 80
        // проходит. В tg-ws-proxy-rs ключи действуют только на cfproxy и cfworker —
        // прямой путь к DC Telegram всегда остаётся на TLS.
        if (routes.CfTls == TgCfTlsMode.NoTls)
            arguments.Add("--cf-disable-tls");
        else if (routes.CfTls == TgCfTlsMode.HttpFallback)
            arguments.Add("--cf-http-fallback");

        // Свои воркеры — ступенью cfworker между прямым WebSocket и общими
        // доменами (порядок ступеней у прокси по умолчанию: ws, cfworker,
        // cfproxy, mtproto, tcp — docs/Fallbacks.md). Воркер по коду Flowseal
        // принимает WebSocket на /apiws и открывает TCP к DC, которого ему
        // назвали в запросе; своего домена не требует — workers.dev.
        var workers = WorkerDomains(routes.WorkerDomains);

        if (workers.Count > 0)
            arguments.AddRange(["--cf-worker-domain", string.Join(",", workers)]);

        // Отдельный SOCKS5-вход только к DC Telegram (обсуждение №70). Слушает
        // ту же область, что и MTProto: только 127.0.0.1 или 0.0.0.0 при Lan.
        if (routes.Socks)
        {
            arguments.AddRange([
                "--socks-enabled",
                "--socks-host", routes.Lan ? "0.0.0.0" : "127.0.0.1",
                "--socks-port", SocksPort(routes.SocksPort, port).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ]);
        }

        return arguments;
    }

    /// <summary>Как завести свой воркер — инструкция Flowseal с кодом воркера.</summary>
    public const string WorkerGuideUrl = "https://github.com/Flowseal/tg-ws-proxy/blob/main/docs/RU/CfWorker.md";

    /// <summary>
    /// Домены воркеров из строки настроек: по одному, без схемы и пути,
    /// без повторов; негодное отброшено.
    /// </summary>
    /// <remarks>
    /// Человек вставляет то, что скопировал из панели Cloudflare: то голый домен
    /// <c>random-1234.user.workers.dev</c>, то адрес с <c>https://</c> и косой
    /// чертой. Прокси ждёт домен, и ключ с мусором уронил бы его при запуске.
    /// </remarks>
    public static IReadOnlyList<string> WorkerDomains(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var result = new List<string>();

        foreach (var piece in text.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = piece.Trim();

            if (Uri.TryCreate(candidate.Contains("://", StringComparison.Ordinal) ? candidate : "https://" + candidate,
                    UriKind.Absolute, out var uri)
                && uri.HostNameType == UriHostNameType.Dns
                && uri.Host.Contains('.'))
            {
                var host = uri.Host.ToLowerInvariant();

                if (!result.Contains(host))
                    result.Add(host);
            }
        }

        return result;
    }

    /// <summary>
    /// Прямые адреса DC2 и DC4 — те, что прокси берёт по умолчанию без
    /// <c>--default-domains</c>.
    /// </summary>
    /// <remarks>
    /// Самопроверка прокси 21.10 у владельца (<c>--check-listener</c>, настоящий
    /// <c>req_pq_multi</c> к DC2): только Cloudflare — 185, 372 и 406 мс, с этими
    /// адресами — 101–112 мс, «DC2 → WS connected via 149.154.167.220».
    /// </remarks>
    public static IReadOnlyList<string> DirectMain { get; } = ["2:149.154.167.220", "4:149.154.167.220"];

    /// <summary>
    /// Прямые адреса DC1, DC3 и DC5 — веб-входы Telegram по честному DoH
    /// (kws1 и kws3.web.telegram.org — 149.154.174.100, kws5 — 149.154.170.100).
    /// </summary>
    /// <remarks>
    /// 21.10 в сети владельца все три отвечали по TLS за 0,56–0,68 с. Самопроверка
    /// прокси ходит только в DC2, и рабочий ли это путь для настоящих соединений,
    /// не проверено — поэтому выключено по умолчанию.
    /// </remarks>
    public static IReadOnlyList<string> DirectOther { get; } =
        ["1:149.154.174.100", "3:149.154.174.100", "5:149.154.170.100"];

    /// <summary>Ожидание домена Cloudflare по умолчанию у самого прокси, секунды.</summary>
    public const int DefaultCfConnectTimeout = 10;

    /// <summary>Ожидание домена Cloudflare в разумных пределах.</summary>
    public static int CfTimeout(int seconds) => seconds is >= 1 and <= 30 ? seconds : DefaultCfConnectTimeout;

    /// <summary>Короткое описание режима TLS для Cloudflare — для журнала, отчёта и списка изменений.</summary>
    public static string DescribeCfTls(TgCfTlsMode mode) => mode switch
    {
        TgCfTlsMode.HttpFallback => "откат на HTTP (порт 80) при таймауте",
        TgCfTlsMode.NoTls => "без TLS (порт 80)",
        _ => "TLS (порт 443)",
    };
}

/// <summary>
/// Режим TLS для ступеней Cloudflare (<c>cfproxy</c> и <c>cfworker</c>) в <c>tg-ws-proxy-rs</c>.
/// Прямой WebSocket к дата-центрам Telegram всегда идёт по TLS.
/// </summary>
public enum TgCfTlsMode
{
    /// <summary>Стандартный <c>wss://</c> на порту 443.</summary>
    Tls = 0,

    /// <summary>Сначала <c>wss://</c> (443), при таймауте откат на <c>ws://</c> (80) — ключ <c>--cf-http-fallback</c>.</summary>
    HttpFallback = 1,

    /// <summary>Сразу <c>ws://</c> (80) без TLS для CF-прокси и CF-воркера — ключ <c>--cf-disable-tls</c>.</summary>
    NoTls = 2,
}

/// <summary>Пути прокси к Telegram — настройки вкладки «TG Proxy» (владелец 21.10).</summary>
/// <param name="DirectMain">Прямой путь к DC2 и DC4 (<see cref="TgWsProxy.DirectMain"/>).</param>
/// <param name="DirectOther">Прямой путь к DC1, DC3 и DC5 (<see cref="TgWsProxy.DirectOther"/>).</param>
/// <param name="CfConnectTimeout">Сколько ждать один домен Cloudflare, секунды.</param>
/// <param name="WorkerDomains">Свои воркеры Cloudflare через запятую (<see cref="TgWsProxy.WorkerDomains"/>); пусто — нет.</param>
/// <param name="CfDomains">Домены Cloudflare первыми, перед общим списком, — по замеру автонастройки.</param>
/// <param name="Lan">Принимать соединения из локальной сети, а не только с этой машины.</param>
/// <param name="Socks">Поднимать отдельный вход SOCKS5 только к дата-центрам Telegram.</param>
/// <param name="SocksPort">Порт входа SOCKS5 (<see cref="TgWsProxy.DefaultSocksPort"/>).</param>
/// <param name="CfIps">Проверенные крайние адреса IPv4 Cloudflare (<c>--cf-ip</c>), чтобы не виснуть на нерабочем IPv6.</param>
/// <param name="CfTls">Режим TLS для CF-прокси и CF-воркера (<c>--cf-disable-tls</c> / <c>--cf-http-fallback</c>).</param>
public sealed record TgWsProxyRoutes(
    bool DirectMain = false,
    bool DirectOther = false,
    int CfConnectTimeout = TgWsProxy.DefaultCfConnectTimeout,
    string? WorkerDomains = null,
    IReadOnlyList<string>? CfDomains = null,
    bool Lan = false,
    bool Socks = false,
    int SocksPort = TgWsProxy.DefaultSocksPort,
    IReadOnlyList<string>? CfIps = null,
    TgCfTlsMode CfTls = TgCfTlsMode.Tls)
{
    public static TgWsProxyRoutes From(AppSettings settings) => new(
        settings.TelegramProxyDirect,
        settings.TelegramProxyDirectOther,
        settings.TelegramProxyCfTimeout,
        settings.TelegramProxyWorkerDomains,
        Lan: settings.TelegramProxyLan,
        Socks: settings.TelegramProxySocks,
        SocksPort: settings.TelegramProxySocksPort,
        CfTls: settings.TelegramProxyCfTls);
}

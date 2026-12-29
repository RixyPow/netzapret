namespace NetZapret.Subscriptions;

/// <summary>Протокол прокси-сервера.</summary>
public enum ProxyProtocol
{
    Vless,
    Vmess,
    Trojan,
    Shadowsocks,
    Hysteria2,

    /// <summary>TUIC v5 — поверх QUIC, ключ из UUID и пароля.</summary>
    Tuic,

    /// <summary>Hysteria первой версии: скорость канала задаётся в ссылке.</summary>
    Hysteria,

    /// <summary>AnyTLS — поверх TLS на TCP, ключ — пароль.</summary>
    AnyTls,

    /// <summary>
    /// WireGuard и AmneziaWG. Так подключается WARP и так же — ключи
    /// <c>wireguard://</c> и файлы <c>.conf</c>.
    /// </summary>
    /// <remarks>
    /// Стоит особняком не названием, а местом в конфиге: sing-box собирает
    /// его не исходящим, а <c>endpoint</c>'ом, то есть сетевым интерфейсом
    /// со своим адресом. Разница видна в генераторе, а для остальной программы
    /// это такой же сервер, как прочие. AmneziaWG — тот же WireGuard с
    /// маскировкой рукопожатия, см. <see cref="ProxyServer.AmneziaOptions"/>.
    /// </remarks>
    Wireguard,

    /// <summary>
    /// MASQUE — тот же WARP, поверх HTTP/2 на 443 порту.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Второй особенный: у него нет ни адреса, ни ключей, ни учётных данных.
    /// Движок в поставке несёт готовый клиент Cloudflare — при первом
    /// соединении сам идёт регистрироваться и сам хранит запись. Из настроек
    /// он принимает только через что дозваниваться, и это единственное,
    /// что мы ему даём.
    /// </para>
    /// <para>
    /// Смысл в транспорте: WireGuard узнаётся по первому же пакету, а MASQUE
    /// идёт внутри обычного TLS на 443 — оператору он неотличим от веба.
    /// Сперва он шёл по QUIC, и 23.09 по QUIC узел Cloudflare молчал,
    /// а по HTTP/2 отвечал за 173 мс; WireGuard в тот же день по-прежнему
    /// проходил рукопожатие и глох на данных, и с маскировкой AmneziaWG тоже.
    /// </para>
    /// </remarks>
    Masque,

    /// <summary>
    /// Обычный прокси SOCKS (5, а по ссылке <c>socks4://</c> — 4 и 4a).
    /// </summary>
    /// <remarks>
    /// Обсуждение №35 (22.10), владелец: «делай их поддержку». Нужен для
    /// прокси, которые поднимает у себя другая программа (<c>127.0.0.1:порт</c>),
    /// и для простых прокси продавцов. Шифрования у него нет: оператору виден
    /// и адрес назначения, и сам трафик, если он не TLS. Имя пользователя —
    /// в <see cref="ProxyServer.Credential"/> (бывает пустым), пароль —
    /// в <see cref="ProxyServer.Password"/>.
    /// </remarks>
    Socks,

    /// <summary>
    /// Прокси HTTP (метод CONNECT); <c>https://</c> — тот же, но с TLS до прокси.
    /// </summary>
    /// <remarks>
    /// Тогда же и так же, как <see cref="Socks"/>: учётные данные там же.
    /// </remarks>
    Http,
}

/// <summary>
/// Один сервер из подписки, приведённый к общему виду.
/// </summary>
/// <remarks>
/// Намеренно не повторяет структуру исходной ссылки: у vmess это base64 от JSON,
/// у vless — query-параметры, у ss пароль зашит в часть до <c>@</c>. Разбор
/// приводит их к одной модели, из которой генератор собирает outbound.
/// </remarks>
public sealed record ProxyServer
{
    public required ProxyProtocol Protocol { get; init; }

    /// <summary>Имя из фрагмента ссылки; используется как тег outbound'а.</summary>
    public required string Tag { get; init; }

    /// <summary>Описание от панели — «Для WiFi (не тратит ГБ)»; в имя не входит (<see cref="Core.ServerDescription"/>).</summary>
    public string? Description { get; init; }

    public required string Host { get; init; }

    public required ushort Port { get; init; }

    /// <summary>UUID для vless/vmess, пароль для trojan/ss/hysteria2.</summary>
    public required string Credential { get; init; }

    /// <summary>tcp, ws, grpc, http, httpupgrade, xhttp, mkcp — после <see cref="StreamTransports.Normalize"/>.</summary>
    public string Transport { get; init; } = "tcp";

    /// <summary>
    /// Почему транспорт не повезти, узнанное при разборе: маски mKCP, маскировка TCP.
    /// Незнакомое имя транспорта сюда не пишется — его видно и так (<see cref="TransportProblem"/>).
    /// </summary>
    public string? TransportRefusal { get; init; }

    /// <summary>Настройки mKCP объектом JSON в именах sing-box (<see cref="MkcpSettings"/>).</summary>
    /// <remarks>Строкой по той же причине, что <see cref="XhttpOptions"/>.</remarks>
    public string? KcpOptions { get; init; }

    /// <summary>none, tls, reality.</summary>
    public string Security { get; init; } = "none";

    public string? Sni { get; init; }

    /// <summary>Отпечаток uTLS: chrome, firefox, safari и т.п.</summary>
    public string? Fingerprint { get; init; }

    public IReadOnlyList<string> Alpn { get; init; } = Array.Empty<string>();

    /// <summary>xtls-rprx-vision для vless.</summary>
    public string? Flow { get; init; }

    /// <summary>Шифрование VLESS (<c>encryption</c>); пусто или «none» — без него. См. <see cref="VlessEncryption"/>.</summary>
    public string? Encryption { get; init; }

    /// <summary>
    /// Кодирование UDP-пакетов VLESS (<c>packet_encoding</c>): <c>xudp</c>, <c>packetaddr</c>
    /// или <c>none</c>; <c>null</c> — по умолчанию <c>xudp</c> (<see cref="VlessPacketEncoding"/>).
    /// </summary>
    public string? PacketEncoding { get; init; }

    /// <summary>Публичный ключ REALITY (<c>pbk</c>).</summary>
    public string? RealityPublicKey { get; init; }

    /// <summary>Короткий идентификатор REALITY (<c>sid</c>).</summary>
    public string? RealityShortId { get; init; }

    /// <summary>
    /// Явная подсказка из ссылки или конфига (<c>pqv</c>, <c>mldsa65Verify</c>, <c>support_x25519mlkem768</c>),
    /// что сервер использует постквантовый REALITY и требует <c>support_x25519mlkem768: true</c> сразу.
    /// </summary>
    public bool RealityMlkemHint { get; init; }

    /// <summary>
    /// Параметр ECH из ссылки/конфига (<c>ech</c> / <c>echConfigList</c>): base64 ECHConfigList, PEM
    /// либо «true»/«1» для динамического ECH в TLS.
    /// </summary>
    public string? EchConfig { get; init; }

    /// <summary>
    /// SHA-256 отпечаток публичного ключа сертификата сервера (<c>pcs</c> / <c>pinnedPeerCertSha256</c> /
    /// <c>certificate_public_key_sha256</c>), base64 или hex.
    /// </summary>
    public string? CertPublicKeySha256 { get; init; }

    /// <summary>
    /// Санитизированный сырой JSON-объект outbound из готового конфига <c>sing-box</c>
    /// (без чужих полей маршрутизации/интерфейсов) — для сквозной передачи новых полей движка
    /// без потери при пересборке. Секрет: не логируется и не попадает в отчёты.
    /// </summary>
    public string? RawSingBoxOutboundJson { get; init; }

    /// <summary>Путь для ws / xhttp / httpupgrade.</summary>
    public string? Path { get; init; }

    /// <summary>Заголовок Host для ws и подобных.</summary>
    public string? HostHeader { get; init; }

    /// <summary>Имя сервиса для grpc.</summary>
    public string? ServiceName { get; init; }

    /// <summary>Режим XHTTP: auto, packet-up, stream-up, stream-one.</summary>
    public string? XhttpMode { get; init; }

    /// <summary>
    /// Прочие настройки XHTTP — объектом JSON, уже в именах sing-box.
    /// </summary>
    /// <remarks>
    /// Строкой, а не словарём: сервер служит ключом при сборке конфига,
    /// и сравниваться он должен по содержимому. Что сюда попадает и почему
    /// без этого XHTTP молчит — см. <see cref="XhttpSettings"/>.
    /// </remarks>
    public string? XhttpOptions { get; init; }

    /// <summary>Метод шифрования Shadowsocks.</summary>
    public string? Method { get; init; }

    /// <summary>Альтернативный идентификатор vmess.</summary>
    public int AlterId { get; init; }

    public bool AllowInsecure { get; init; }

    /// <summary>
    /// Обфускация Hysteria2: <c>salamander</c> либо ничего.
    /// </summary>
    /// <remarks>
    /// Пропустить её нельзя. Сервер, ожидающий обфускацию, не отвечает
    /// на обычные пакеты вовсе — не ошибкой, а молчанием, — и снаружи это
    /// неотличимо от мёртвого сервера. Подписка из одиннадцати серверов,
    /// где обфускация стояла у всех, выглядела полностью нерабочей.
    /// </remarks>
    public string? ObfsType { get; init; }

    /// <summary>Пароль обфускации; отдельный от пароля подключения.</summary>
    public string? ObfsPassword { get; init; }

    /// <summary>
    /// Порты смены у Hysteria2 в записи движка: <c>20000:50000</c>, несколько —
    /// через запятую; <c>null</c> — без смены. Откуда и зачем — <see cref="PortHopping"/>.
    /// </summary>
    /// <remarks>
    /// Строкой, а не списком, по той же причине, что <see cref="XhttpOptions"/>.
    /// При смене движок <see cref="Port"/> не берёт вовсе — и первый порт у него
    /// случайный из этих (sing-quic, HopConn); <see cref="Port"/> остаётся
    /// окну и узнаванию сервера.
    /// </remarks>
    public string? HopPorts { get; init; }

    /// <summary>
    /// Пароль TUIC: ключ у него из двух частей, UUID лежит в <see cref="Credential"/>.
    /// У SOCKS и HTTP — пароль прокси, а имя пользователя — в <see cref="Credential"/>.
    /// </summary>
    public string? Password { get; init; }

    /// <summary>Версия SOCKS: <c>5</c>, <c>4</c> или <c>4a</c>; у прочих протоколов пусто.</summary>
    public string? SocksVersion { get; init; }

    /// <summary>Управление перегрузкой TUIC: <c>bbr</c>, <c>cubic</c>, <c>new_reno</c>.</summary>
    public string? CongestionControl { get; init; }

    /// <summary>Как TUIC везёт UDP: <c>native</c> или <c>quic</c>.</summary>
    public string? UdpRelayMode { get; init; }

    /// <summary>Скорость отдачи для Hysteria первой версии, Мбит/с.</summary>
    /// <remarks>
    /// Без неё движок не соберёт исходящий вовсе («missing upload speed»),
    /// и одна такая ссылка уронила бы весь конфиг. Отсюда запасные значения
    /// при разборе — см. <c>ProxyUriParser</c>.
    /// </remarks>
    public int UpMbps { get; init; }

    /// <summary>Скорость скачивания для Hysteria первой версии, Мбит/с.</summary>
    public int DownMbps { get; init; }

    /// <summary>Открытый ключ узла WireGuard.</summary>
    public string? PeerPublicKey { get; init; }

    /// <summary>Общий ключ пира WireGuard (PresharedKey), если задан.</summary>
    public string? PreSharedKey { get; init; }

    /// <summary>
    /// Маскировка AmneziaWG — объектом JSON в именах sing-box, или <c>null</c>.
    /// </summary>
    /// <remarks>
    /// Строкой по той же причине, что <see cref="XhttpOptions"/>: сервер
    /// служит ключом при сборке конфига и сравниваться должен по содержимому.
    /// Что и каких типов сюда кладётся — см. <c>AmneziaSettings</c>.
    /// </remarks>
    public string? AmneziaOptions { get; init; }

    /// <summary>
    /// Адреса нашего конца туннеля WireGuard, с маской: <c>172.16.0.2/32</c>.
    /// </summary>
    /// <remarks>
    /// У прочих протоколов такого нет вовсе: там мы клиент и своего адреса
    /// внутри не имеем. WireGuard — сеть, и без выданного адреса из неё
    /// не ответят.
    /// </remarks>
    public IReadOnlyList<string> LocalAddresses { get; init; } = Array.Empty<string>();

    /// <summary>
    /// MTU туннеля WireGuard.
    /// </summary>
    /// <remarks>
    /// 1280 — наименьший, обязательный для IPv6, и потому проходящий везде.
    /// Считать его от внешнего интерфейса можно было бы точнее, но туннель
    /// внутри туннеля: наш TUN отдаёт 1400, заголовок WireGuard съедает
    /// до восьмидесяти, и запас в сорок байт дешевле, чем разбирательство,
    /// почему грузятся мелкие страницы и не грузятся крупные.
    /// </remarks>
    public int Mtu { get; init; } = 1280;

    /// <summary>Как часто слать пустые пакеты, чтобы NAT не закрыл проход.</summary>
    public int KeepaliveSeconds { get; init; } = 30;

    /// <summary>Остальные параметры ссылки — чтобы ничего не терять при разборе.</summary>
    public IReadOnlyDictionary<string, string> Extra { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Схема пользовательского протокола, зарегистрированного модом (например, <c>"myproto"</c>); <c>null</c> у встроенных.</summary>
    public string? CustomProtocolScheme { get; init; }

    /// <summary>Отображаемое название протокола мода для вкладки «VPN» (например, <c>"MyProto"</c>).</summary>
    public string? CustomProtocolName { get; init; }

    /// <summary>Отображаемое описание транспорта/эшелонов мода для карточки сервера.</summary>
    public string? CustomTransportLabel { get; init; }

    /// <summary>Отображаемый адрес сервера для вкладки «VPN» (например, адрес VPS вместо локального порта SOCKS5).</summary>
    public string? CustomDisplayAddress { get; init; }

    /// <summary>Исходная строка ключа пользовательского протокола — секрет, не логируется и не пишется в singbox.json.</summary>
    public string? CustomRawKey { get; init; }

    /// <summary>Отпечаток ключа (SHA-256) для различения разных ключей одного протокола мода в пуле.</summary>
    public string? CustomKeyIdentity { get; init; }

    /// <summary>Имена клиентских процессов мода для обхода TUN.</summary>
    public IReadOnlyList<string> CustomBypassProcessNames { get; init; } = Array.Empty<string>();

    /// <summary>Внешние IP/подсети и домены сервера этого ключа для обхода TUN и bootstrap DNS.</summary>
    public IReadOnlyList<string> CustomBypassHosts { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Собирается ли этот сервер в раздел <c>endpoints</c>, а не в исходящие.
    /// </summary>
    public bool IsEndpoint => Protocol == ProxyProtocol.Wireguard;

    /// <summary>
    /// Заводит ли движок учётную запись для него сам.
    /// </summary>
    /// <remarks>
    /// Такому серверу нужен путь до регистрации, а не ключи, — и до первой
    /// удачной регистрации он не работает вовсе.
    /// </remarks>
    public bool IsSelfRegistering => Protocol == ProxyProtocol.Masque;

    /// <summary>
    /// Можно ли замерить его отдельным пробником.
    /// </summary>
    /// <remarks>
    /// Пробник поднимает свой экземпляр движка, а запись MASQUE лежит в кэше
    /// работающего, и файл кэша занят им же — bbolt держит его под замком.
    /// Значит, пробник обязан регистрироваться заново, а дозвониться до
    /// регистрации ему не через что. Отказ вышел бы не измерением, а
    /// особенностью замера, и подписать сервер «не отвечает» на этом
    /// основании — соврать.
    /// </remarks>
    public bool IsMeasurable => Protocol != ProxyProtocol.Masque && CustomProtocolScheme is null;

    /// <summary>Движок, способный обслужить этот сервер.</summary>
    /// <remarks>
    /// <para>
    /// По протоколу и транспорту отсеивать больше нечего. Транспорт xhttp —
    /// придумка Xray, и до перехода на сборку extended серверы с ним
    /// приходилось пропускать: подписка из семнадцати серверов показывала
    /// четырнадцать, а целиком построенная на xhttp — ноль. Замер 2026-09-11:
    /// extended разбирает такой конфиг, обычный 1.13.19 отказывается.
    /// Остаётся шифр Shadowsocks: незнакомый sing-box ронял весь конфиг
    /// (обсуждение №38, «unknown method: chacha20-poly1305»), поэтому сервер
    /// с ним пропускается — <see cref="ShadowsocksMethods"/>.
    /// </para>
    /// <para>
    /// И REALITY без годного открытого ключа. Там же, в №38, 25.10: публичная
    /// подписка на ~11 800 серверов роняла туннель целиком — «initialize
    /// outbound[198]: invalid public_key». Замер 27.10 по этой подписке: из 2 602
    /// ссылок с REALITY у двух нет <c>pbk</c> вовсе, и генератор включал REALITY
    /// без ключа. Ключ — base64url 32 байт (x25519); иной sing-box отвергает
    /// так же, поэтому мерится декодированием, а не наличием.
    /// </para>
    /// <para>
    /// И незнакомый flow VLESS: та же подписка 27.10, уже без серверов REALITY
    /// без ключа, падала на «unsupported flow: xtls-rprx-vision-udp443» —
    /// <see cref="VlessFlows"/>.
    /// </para>
    /// <para>
    /// И путь транспорта с битым %-кодом: №38, 28.10, подписка на 8 028 серверов —
    /// «create client transport: xhttp: invalid URL escape "%2" parse path».
    /// ws, httpupgrade и http движок роняет так же, и даже на <c>sing-box check</c>
    /// (замер 28.10, 2.7.3: «/a%2», «/a%zz», «/a%» — отказ, «/a%2Fb» — нет).
    /// </para>
    /// <para>
    /// И транспорт, которого движок не повезёт, — <see cref="TransportProblem"/>.
    /// </para>
    /// </remarks>
    public bool IsSupportedBySingBox =>
        (Protocol != ProxyProtocol.Shadowsocks || ShadowsocksMethods.ForSingBox(Method) is not null)
        && (Protocol != ProxyProtocol.Vless || VlessFlows.ForSingBox(Flow) is not null)
        && (Protocol != ProxyProtocol.Vless || VlessEncryption.ForSingBox(Encryption) is not null)
        && (!Security.Equals("reality", StringComparison.OrdinalIgnoreCase) || IsRealityKey(RealityPublicKey))
        && !HasBrokenEscape(Path)
        && TransportProblem is null;

    /// <summary>
    /// Почему транспорт не повезти; <c>null</c> — повезёт или его у протокола нет.
    /// </summary>
    /// <remarks>
    /// Транспорт выбирают только VLESS, VMess и Trojan; у прочих он встроен,
    /// и в <see cref="Transport"/> лежит служебное «udp», «tcp» или «h2».
    /// </remarks>
    public string? TransportProblem =>
        Protocol is not (ProxyProtocol.Vless or ProxyProtocol.Vmess or ProxyProtocol.Trojan) ? null
        : StreamTransports.Problem(Transport) ?? TransportRefusal;

    /// <summary>«%», за которым не две шестнадцатеричные цифры: такой путь движок не разбирает.</summary>
    internal static bool HasBrokenEscape(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        var span = path.AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != '%')
                continue;

            if (i + 2 >= span.Length || !char.IsAsciiHexDigit(span[i + 1]) || !char.IsAsciiHexDigit(span[i + 2]))
                return true;

            i += 2;
        }

        return false;
    }

    /// <summary>Открытый ключ REALITY: base64 (обычный или url) от 32 байт.</summary>
    internal static bool IsRealityKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;

        var text = key.Trim().TrimEnd('=').Replace('-', '+').Replace('_', '/');
        int padding = text.Length % 4;

        if (padding == 1)
            return false;

        if (padding > 0)
            text = text.PadRight(text.Length + (4 - padding), '=');

        Span<byte> bytes = stackalloc byte[64];
        return Convert.TryFromBase64String(text, bytes, out int written) && written == 32;
    }

    /// <summary>
    /// Адрес, в который вообще можно дозвониться.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Неопределённый адрес — <c>0.0.0.0</c> и <c>::</c> — это не «любой»,
    /// а «никакой»: он годится, чтобы слушать, но не чтобы соединяться.
    /// Нулевой порт и пустое имя — тем более.
    /// </para>
    /// <para>
    /// Нужно затем, что поставщики кладут в подписку разделители: строки
    /// вида «🛜 Wi-FI сервера» и «📶 Обходы ниже», чтобы чужой клиент
    /// нарисовал ими заголовки групп. Сервером такая строка не является,
    /// но по виду ссылки неотличима от него — те же <c>vless://</c> и тот же
    /// набор полей, только адрес нулевой.
    /// </para>
    /// <para>
    /// Стоило дня разбирательства, замер 2026-09-16. Две такие записи попали
    /// в группу автоподбора — одиннадцать выходов из пятнадцати, — и когда
    /// выбор падал на них, соединение обрывалось мгновенно:
    /// <c>dial tcp 0.0.0.0:1337: connectex: No connection could be made</c>.
    /// В отчёте это выходило как «туннель не доставил» у scdn.co,
    /// spotifycdn.com, whatsapp.com и whatsapp.net — при том что сами сайты
    /// открывались, потому что живые программы пробуют снова и попадают
    /// на рабочий выход, а проба делает два захода и сдаётся.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Фиктивные зоны доменов, которыми панели оформляют информационные баннеры вместо
    /// реального сервера (например, <c>app.deprecated</c> в отчёте NZ-463EED, 10.12).
    /// </summary>
    private static readonly string[] PlaceholderTlds =
    [
        "deprecated",
        "expired",
        "placeholder",
        "none",
        "null",
    ];

    /// <summary>Является ли имя хоста фиктивной заглушкой-баннером вроде <c>app.deprecated</c>.</summary>
    public static bool IsPlaceholderHost(string? host)
    {
        var clean = host?.Trim().Trim('[', ']').TrimEnd('.');

        if (string.IsNullOrEmpty(clean))
            return true;

        foreach (var tld in PlaceholderTlds)
        {
            if (clean.Equals(tld, StringComparison.OrdinalIgnoreCase)
                || clean.EndsWith("." + tld, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Разрешён ли локальный адрес петли (<c>127.0.0.0/8</c>, <c>::1</c>, <c>localhost</c>):
    /// обычные прокси SOCKS/HTTP и локальные выходы транспортных модов могут работать
    /// на этой же машине (обсуждение №35), а для VPN-протоколов из подписок (<c>vless</c>,
    /// <c>vmess</c>, <c>trojan</c>, <c>ss</c>, <c>hysteria2</c> и т. д.) петля означает
    /// заглушку истёкшей подписки или баннер панели (отчёт NZ-26E47D, 29.12: 498 записей
    /// на <c>127.0.0.1:1</c> проходили как «годные»).
    /// </summary>
    private bool AllowsLoopbackAddress =>
        Protocol is ProxyProtocol.Socks or ProxyProtocol.Http
        || !string.IsNullOrWhiteSpace(CustomProtocolScheme);

    private static bool IsUnspecifiedAddress(System.Net.IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            return address.TryWriteBytes(bytes, out int written) && written == 4 && bytes[0] == 0;
        }

        return address.Equals(System.Net.IPAddress.IPv6Any);
    }

    private static bool IsLoopbackAddress(System.Net.IPAddress address) =>
        System.Net.IPAddress.IsLoopback(address)
        || (address.IsIPv4MappedToIPv6 && System.Net.IPAddress.IsLoopback(address.MapToIPv4()));

    public bool HasDialableAddress
    {
        get
        {
            var host = Host.Trim();

            if (host.Length == 0 || Port == 0)
                return false;

            var bare = host.Trim('[', ']');

            if (System.Net.IPAddress.TryParse(bare, out var address))
            {
                if (IsUnspecifiedAddress(address))
                    return false;

                if (IsLoopbackAddress(address) && !AllowsLoopbackAddress)
                    return false;

                return true;
            }

            if (!AllowsLoopbackAddress
                && bare.TrimEnd('.').Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Фиктивные домены-баннеры вроде app.deprecated / *.invalid не разрешаются никогда
            // и не должны попадать в конфиг sing-box и выбор выхода (NZ-463EED, 10.12).
            return !IsPlaceholderHost(host);
        }
    }

    /// <summary>
    /// Годится ли как исходящий: и движок умеет, и дозвониться есть куда.
    /// </summary>
    /// <remarks>
    /// Единая проверка на оба вопроса. Врозь их держать нельзя: отсев идёт
    /// в восьми местах, и забытое в одном из них означало бы разделитель
    /// в конфиге при чистом списке на экране.
    /// </remarks>
    public bool IsUsableOutbound => IsSupportedBySingBox && HasDialableAddress;

    /// <summary>
    /// Почему сервер не идёт в конфиг — словами; годится — <c>null</c>.
    /// </summary>
    /// <remarks>
    /// Для отчёта (27.10, DxHell): Happ ходил на адреса, которых у нас не было
    /// ни в замерах, ни в движке, и из отчёта нельзя было сказать, нет ли их
    /// в подписке или они отброшены. Причины — те же, что у <see cref="IsUsableOutbound"/>.
    /// Ни ключа, ни шифра пароля здесь нет: шифр — название, а не секрет.
    /// </remarks>
    public string? Unusable =>
        !HasDialableAddress ? "адреса нет — разделитель или заглушка"
        : Protocol == ProxyProtocol.Shadowsocks && ShadowsocksMethods.ForSingBox(Method) is null ? $"незнакомый шифр Shadowsocks «{Method}»"
        : Protocol == ProxyProtocol.Vless && VlessFlows.ForSingBox(Flow) is null ? $"незнакомый flow «{Flow}»"
        : Protocol == ProxyProtocol.Vless && VlessEncryption.ForSingBox(Encryption) is null ? "шифрование VLESS в виде, которого движок не разбирает"
        : Security.Equals("reality", StringComparison.OrdinalIgnoreCase) && !IsRealityKey(RealityPublicKey) ? "у REALITY нет годного открытого ключа"
        : HasBrokenEscape(Path) ? "битый %-код в пути транспорта"
        : TransportProblem;

    /// <summary>
    /// Протокол словом — для окна.
    /// </summary>
    /// <remarks>
    /// Прежние показываются как и были (имя значения), а новые — как их
    /// пишут люди: «AnyTls» и «Wireguard» у AmneziaWG выглядели бы ошибкой.
    /// </remarks>
    public string ProtocolName =>
        !string.IsNullOrWhiteSpace(CustomProtocolName) ? CustomProtocolName
        : Protocol switch
        {
            ProxyProtocol.Tuic => "TUIC",
            ProxyProtocol.AnyTls => "AnyTLS",
            ProxyProtocol.Wireguard => AmneziaOptions is null ? "WireGuard" : "AmneziaWG",
            ProxyProtocol.Socks => SocksVersion is null or "5" ? "SOCKS5" : "SOCKS" + SocksVersion,
            ProxyProtocol.Http => Security.Equals("tls", StringComparison.OrdinalIgnoreCase) ? "HTTPS" : "HTTP",
            _ => Protocol.ToString(),
        };

    public override string ToString() =>
        $"{Protocol.ToString().ToLowerInvariant()} {Host}:{Port} [{Transport}/{Security}] {Tag}";
}

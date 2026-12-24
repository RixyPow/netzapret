using System.Globalization;
using System.Text;
using System.Text.Json;

namespace NetZapret.Subscriptions;

/// <summary>
/// Разбирает ссылки на прокси-серверы.
/// </summary>
/// <remarks>
/// Единый разборщик вместо интерфейса на протокол: различия между схемами
/// сводятся к тому, как трактовать часть до <c>@</c>, и городить ради этого
/// пять классов с фабрикой было бы дороже, чем польза.
/// </remarks>
public static class ProxyUriParser
{
    public static bool TryParse(string uri, out ProxyServer? server, out string? error)
    {
        server = null;
        error = null;

        if (string.IsNullOrWhiteSpace(uri))
        {
            error = "пустая строка";
            return false;
        }

        var text = CleanInput(uri);
        int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);

        if (schemeEnd <= 0)
        {
            error = "не похоже на ссылку: нет '://'";
            return false;
        }

        var scheme = text[..schemeEnd].ToLowerInvariant();
        var rest = text[(schemeEnd + 3)..];

        try
        {
            server = scheme switch
            {
                "vless" => ParseUserInfoForm(scheme, rest, ProxyProtocol.Vless),
                "trojan" => ParseUserInfoForm(scheme, rest, ProxyProtocol.Trojan),
                "hysteria2" or "hy2" => ParseHysteria2(scheme, rest),
                "vmess" => ParseVmess(rest),
                "ss" => ParseShadowsocks(rest),
                "tuic" => ParseTuic(scheme, rest),
                "hysteria" => ParseHysteria(scheme, rest),
                "anytls" => ParseAnyTls(scheme, rest),
                "wireguard" or "wg" => ParseWireGuard(scheme, rest),
                "socks" or "socks5" or "socks5h" => ParseSocks(scheme, rest, "5"),
                "socks4" => ParseSocks(scheme, rest, "4"),
                "socks4a" => ParseSocks(scheme, rest, "4a"),
                "http" => ParseHttp(scheme, rest, tls: false),
                "https" => ParseHttp(scheme, rest, tls: true),
                _ => null,
            };

            if (server is null)
            {
                if (CustomKeyProtocols.TryParse(scheme, text, out var custom, out var customError))
                    server = custom;
                else
                    error = customError ?? $"неподдерживаемая схема '{scheme}'";
            }
        }
        catch (Exception ex)
        {
            error = PanelError.SanitizeFallback(ex.Message);
            server = null;
        }

        return server is not null;
    }

    /// <summary>
    /// Общая форма <c>схема://credential@host:port?params#name</c> — vless и trojan.
    /// </summary>
    private static ProxyServer ParseUserInfoForm(string scheme, string rest, ProxyProtocol protocol)
    {
        var parts = UriParts.Split(scheme, rest);

        if (parts.UserInfo is null)
            throw new FormatException("отсутствует часть до '@' с учётными данными");

        var credential = UnescapeLenient(parts.UserInfo);
        if (string.IsNullOrWhiteSpace(credential))
            throw new FormatException("пустые учётные данные до '@'");

        var q = parts.Query;
        var cq = new CanonicalQuery(q);
        var transport = StreamTransports.Normalize(cq.Get("type"));
        var kcp = transport == "mkcp" ? MkcpSettings.FromLink(q) : null;
        var flow = cq.Get("flow");
        var security = (cq.Get("security") ?? "none").ToLowerInvariant();

        return new ProxyServer
        {
            Protocol = protocol,
            Tag = parts.Fragment ?? $"{parts.Host}:{parts.Port}",
            Host = parts.Host,
            Port = parts.Port,
            Credential = credential,
            Transport = transport,
            KcpOptions = kcp?.Options,
            TransportRefusal = kcp?.Refusal ?? StreamTransports.Problem(
                transport,
                cq.Get("headertype"),
                protocol == ProxyProtocol.Vless ? flow : null),
            Security = security,
            Sni = ReadSni(cq),
            Fingerprint = cq.Get("fp", "fingerprint"),
            Alpn = SplitAlpn(cq.Get("alpn")),
            Flow = flow,
            Encryption = cq.Get("encryption"),
            PacketEncoding = protocol == ProxyProtocol.Vless
                ? VlessPacketEncoding.Normalize(cq.Get("packetencoding"))
                : null,
            RealityPublicKey = cq.Get("pbk"),
            RealityShortId = cq.Get("sid"),
            RealityMlkemHint = security == "reality" && ReadRealityMlkemHint(cq),
            EchConfig = security != "reality" ? ReadEchConfig(cq) : null,
            CertPublicKeySha256 = security != "reality" ? ReadCertPinSha256(cq) : null,
            Path = cq.Get("path"),
            HostHeader = cq.Get("host"),
            ServiceName = cq.Get("servicename"),
            XhttpMode = XhttpSettings.Mode(cq.Get("mode")),
            XhttpOptions = XhttpSettings.FromXrayText(cq.Get("extra")),
            AllowInsecure = ReadAllowInsecure(cq),
            Extra = q,
        };
    }

    /// <summary>
    /// Hysteria2 — та же форма, но транспорт и TLS у него встроенные,
    /// а между портом и query почти всегда стоит '/'.
    /// </summary>
    /// <remarks>
    /// Порт бывает и списком — смена портов, см. <see cref="PortHopping"/>:
    /// «443,20000-50000» прочий разбор за порт не примет.
    /// </remarks>
    private static ProxyServer ParseHysteria2(string scheme, string rest)
    {
        var (body, addressPorts) = PortHopping.FromAddress(rest);
        var parts = UriParts.Split(scheme, body);

        if (parts.UserInfo is null)
            throw new FormatException("отсутствует пароль до '@'");

        var credential = UnescapeLenient(parts.UserInfo);
        if (string.IsNullOrWhiteSpace(credential))
            throw new FormatException("пустой пароль до '@'");

        var q = parts.Query;
        var cq = new CanonicalQuery(q);

        return new ProxyServer
        {
            Protocol = ProxyProtocol.Hysteria2,
            Tag = parts.Fragment ?? $"{parts.Host}:{parts.Port}",
            Host = parts.Host,
            Port = parts.Port,
            Credential = credential,
            Transport = "udp",
            Security = "tls",
            Sni = ReadSni(cq),
            Alpn = SplitAlpn(cq.Get("alpn")),
            AllowInsecure = ReadAllowInsecure(cq),
            EchConfig = ReadEchConfig(cq),
            CertPublicKeySha256 = ReadCertPinSha256(cq),

            // Обфускация читается наравне с паролем, а не складывается в Extra.
            // Сервер, который её ждёт, на обычные пакеты не отвечает ничем —
            // ни отказом, ни сбросом, — и подписка выглядит мёртвой целиком.
            ObfsType = cq.Get("obfs"),
            ObfsPassword = cq.Get("obfspassword"),
            HopPorts = PortHopping.Join(addressPorts, PortHopping.FromParameter(cq.Get("mport"))),
            Extra = q,
        };
    }

    /// <summary>
    /// TUIC v5: <c>tuic://uuid:пароль@host:port?congestion_control=bbr&amp;alpn=h3&amp;sni=…</c>.
    /// </summary>
    /// <remarks>
    /// Пароль бывает и параметром (<c>?password=</c>) — так пишут часть панелей.
    /// Значения управления перегрузкой и пересылки UDP пропускаются только
    /// известные движку: незнакомое слово уронило бы весь конфиг.
    /// </remarks>
    private static ProxyServer ParseTuic(string scheme, string rest)
    {
        var parts = UriParts.Split(scheme, rest);

        if (parts.UserInfo is null)
            throw new FormatException("отсутствует UUID до '@'");

        var q = parts.Query;
        var cq = new CanonicalQuery(q);
        var user = UnescapeLenient(parts.UserInfo);
        int colon = user.IndexOf(':');

        var uuid = colon >= 0 ? user[..colon] : user;
        var password = colon >= 0 ? user[(colon + 1)..] : cq.Get("password");

        if (string.IsNullOrWhiteSpace(uuid))
            throw new FormatException("у TUIC не указан UUID");

        if (string.IsNullOrWhiteSpace(password))
            throw new FormatException("у TUIC не указан пароль");

        return new ProxyServer
        {
            Protocol = ProxyProtocol.Tuic,
            Tag = parts.Fragment ?? $"{parts.Host}:{parts.Port}",
            Host = parts.Host,
            Port = parts.Port,
            Credential = uuid,
            Password = password,
            Transport = "udp",
            Security = "tls",
            Sni = ReadSni(cq),
            Alpn = SplitAlpn(cq.Get("alpn")),
            AllowInsecure = ReadAllowInsecure(cq),
            EchConfig = ReadEchConfig(cq),
            CertPublicKeySha256 = ReadCertPinSha256(cq),
            CongestionControl = Known(cq.Get("congestioncontrol"), "bbr", "cubic", "new_reno"),
            UdpRelayMode = Known(cq.Get("udprelaymode"), "native", "quic"),
            Extra = q,
        };
    }

    /// <summary>
    /// Hysteria первой версии:
    /// <c>hysteria://host:port?auth=…&amp;peer=…&amp;upmbps=50&amp;downmbps=100&amp;obfsParam=…</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Скорость обязательна: без неё движок не соберёт исходящий вовсе
    /// («missing upload speed»), и одна такая ссылка уронила бы весь конфиг.
    /// Нет в ссылке — ставим осторожные 10 и 50 Мбит/с, чтобы не забить канал;
    /// эти числа не замерены.
    /// </para>
    /// <para>
    /// Протокол бывает и не UDP (<c>faketcp</c>, <c>wechat-video</c>) — движок
    /// их не умеет, и такая ссылка отвергается здесь, а не в конфиге.
    /// </para>
    /// </remarks>
    private static ProxyServer ParseHysteria(string scheme, string rest)
    {
        var parts = UriParts.Split(scheme, rest);
        var q = parts.Query;
        var cq = new CanonicalQuery(q);

        var protocol = cq.Get("protocol");
        if (protocol is not null && !protocol.Equals("udp", StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"протокол Hysteria «{protocol}» движок не поддерживает");

        var auth = parts.UserInfo is { } user
            ? UnescapeLenient(user)
            : cq.Get("auth", "authstr") ?? string.Empty;

        return new ProxyServer
        {
            Protocol = ProxyProtocol.Hysteria,
            Tag = parts.Fragment ?? $"{parts.Host}:{parts.Port}",
            Host = parts.Host,
            Port = parts.Port,
            Credential = auth,
            Transport = "udp",
            Security = "tls",
            Sni = cq.Get("peer", "sni", "servername"),
            Alpn = SplitAlpn(cq.Get("alpn")),
            AllowInsecure = ReadAllowInsecure(cq),
            EchConfig = ReadEchConfig(cq),
            CertPublicKeySha256 = ReadCertPinSha256(cq),
            UpMbps = Mbps(cq.Get("upmbps", "up")) ?? 10,
            DownMbps = Mbps(cq.Get("downmbps", "down")) ?? 50,
            ObfsType = cq.Get("obfs"),
            ObfsPassword = cq.Get("obfsparam", "obfspassword"),
            Extra = q,
        };
    }

    /// <summary>AnyTLS: <c>anytls://пароль@host:port?sni=…</c>.</summary>
    private static ProxyServer ParseAnyTls(string scheme, string rest)
    {
        var parts = UriParts.Split(scheme, rest);

        if (parts.UserInfo is null)
            throw new FormatException("отсутствует пароль до '@'");

        var credential = UnescapeLenient(parts.UserInfo);
        if (string.IsNullOrWhiteSpace(credential))
            throw new FormatException("пустой пароль до '@'");

        var q = parts.Query;
        var cq = new CanonicalQuery(q);

        return new ProxyServer
        {
            Protocol = ProxyProtocol.AnyTls,
            Tag = parts.Fragment ?? $"{parts.Host}:{parts.Port}",
            Host = parts.Host,
            Port = parts.Port,
            Credential = credential,
            Transport = "tcp",
            Security = "tls",
            Sni = ReadSni(cq),
            Fingerprint = cq.Get("fp", "fingerprint"),
            Alpn = SplitAlpn(cq.Get("alpn")),
            AllowInsecure = ReadAllowInsecure(cq),
            EchConfig = ReadEchConfig(cq),
            CertPublicKeySha256 = ReadCertPinSha256(cq),
            Extra = q,
        };
    }

    /// <summary>
    /// SOCKS: <c>socks5://имя:пароль@host:port#название</c>; учётных данных может не быть.
    /// </summary>
    /// <remarks>
    /// v2rayN и Hiddify пишут учётные данные иначе — base64 от «имя:пароль»
    /// (<c>socks://dXNlcjpwYXNz@…</c>); понимаются обе формы
    /// (<see cref="SplitUserPassword"/>). <c>socks5h</c> — та же пятая версия:
    /// sing-box и так отдаёт прокси имя, а не адрес.
    /// </remarks>
    private static ProxyServer ParseSocks(string scheme, string rest, string version)
    {
        var parts = UriParts.Split(scheme, rest);
        var (user, password) = SplitUserPassword(parts.UserInfo);

        return new ProxyServer
        {
            Protocol = ProxyProtocol.Socks,
            Tag = parts.Fragment ?? $"SOCKS {parts.Host}:{parts.Port}",
            Host = parts.Host,
            Port = parts.Port,
            Credential = user,
            Password = password,
            SocksVersion = version,
            Transport = "tcp",
            Security = "none",
            Extra = parts.Query,
        };
    }

    /// <summary>
    /// HTTP-прокси: <c>http://имя:пароль@host:port#название</c>, с TLS до прокси — <c>https://</c>.
    /// </summary>
    /// <remarks>
    /// Схема та же, что у ссылки на подписку, и подписку прокси считать нельзя:
    /// вставленная ссылка панели ушла бы в «Отдельные ключи» мёртвым сервером.
    /// Прокси — только с явным портом, без пути и без query
    /// (<see cref="LooksLikeHttpProxy"/>); у подписок путь есть всегда.
    /// </remarks>
    private static ProxyServer ParseHttp(string scheme, string rest, bool tls)
    {
        if (!LooksLikeHttpProxy(rest))
            throw new FormatException("похоже на адрес сайта или подписки, а не на прокси: у прокси есть порт и нет пути");

        var parts = UriParts.Split(scheme, rest);
        var (user, password) = SplitUserPassword(parts.UserInfo);

        return new ProxyServer
        {
            Protocol = ProxyProtocol.Http,
            Tag = parts.Fragment ?? $"{(tls ? "HTTPS" : "HTTP")} {parts.Host}:{parts.Port}",
            Host = parts.Host,
            Port = parts.Port,
            Credential = user,
            Password = password,
            Transport = "tcp",
            Security = tls ? "tls" : "none",
            Sni = tls ? parts.Host : null,
            Extra = parts.Query,
        };
    }

    /// <summary>
    /// Похожа ли ссылка <c>http(s)://</c> на прокси, а не на сайт или подписку.
    /// </summary>
    /// <param name="link">Ссылка целиком или её часть после <c>://</c>.</param>
    public static bool LooksLikeHttpProxy(string link)
    {
        var text = CleanInput(link);
        int scheme = text.IndexOf("://", StringComparison.Ordinal);

        if (scheme >= 0)
        {
            var name = text[..scheme];
            if (!name.Equals("http", StringComparison.OrdinalIgnoreCase) && !name.Equals("https", StringComparison.OrdinalIgnoreCase))
                return false;

            text = text[(scheme + 3)..];
        }

        int hash = FindFragmentStart("http", text);
        if (hash >= 0)
            text = text[..hash];

        if (text.Contains('?'))
            return false;

        // Один завершающий «/» допустим: так ссылку дописывают браузеры.
        if (text.EndsWith('/'))
            text = text[..^1];

        if (text.Contains('/'))
            return false;

        int at = text.LastIndexOf('@');
        var hostPort = at >= 0 ? text[(at + 1)..] : text;

        // Порт обязателен: адрес без него — сайт, а не прокси.
        int close = hostPort.LastIndexOf(']');
        int colon = hostPort.LastIndexOf(':');

        return colon > close
            && ushort.TryParse(hostPort[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            && port > 0;
    }

    /// <summary>
    /// «имя:пароль» из части до <c>@</c>: открытым текстом или в base64.
    /// </summary>
    private static (string User, string? Password) SplitUserPassword(string? userInfo)
    {
        if (string.IsNullOrEmpty(userInfo))
            return (string.Empty, null);

        // Двоеточие до раскодирования — открытая форма: пароль сам может
        // содержать что угодно, кроме сырого «:» в имени.
        int colon = userInfo.IndexOf(':');
        if (colon >= 0)
            return (UnescapeLenient(userInfo[..colon]), UnescapeLenient(userInfo[(colon + 1)..]));

        // Имя без пароля тоже бывает «похожим на base64» — верим раскодированному,
        // только если это читаемый текст с двоеточием.
        var decoded = Base64.DecodeToString(UnescapeLenient(userInfo));
        if (decoded is not null
            && decoded.IndexOf(':') is var inner and >= 0
            && decoded.All(c => !char.IsControl(c) && c != '�'))
        {
            return (decoded[..inner], decoded[(inner + 1)..]);
        }

        return (UnescapeLenient(userInfo), null);
    }

    /// <summary>
    /// WireGuard и AmneziaWG:
    /// <c>wireguard://закрытый-ключ@host:port?publickey=…&amp;address=10.0.0.2/32&amp;jc=4…</c>.
    /// </summary>
    /// <remarks>
    /// Форма ссылки — как у v2rayN и Hiddify; имена ключей у клиентов разнятся,
    /// поэтому читаются все встречающиеся. Параметры AmneziaWG (Jc, S1, H1, I1…)
    /// в той же строке — см. <see cref="AmneziaSettings"/>.
    /// </remarks>
    private static ProxyServer ParseWireGuard(string scheme, string rest)
    {
        // Закрытый ключ — base64, и «/» в нём примерно у каждого второго.
        // Общий разбор отрезает путь по первой «/» раньше, чем отделяет
        // ключ, и ключ обрывался бы. Ищем «@» строго в части authority (до «?» и «#»),
        // чтобы «@» в параметрах или теге не ломал адрес.
        int authorityEnd = rest.IndexOfAny(['?', '#']);
        int at = authorityEnd >= 0 ? rest.AsSpan(0, authorityEnd).IndexOf('@') : rest.IndexOf('@');
        if (at > 0)
            rest = rest[..at].Replace("/", "%2F", StringComparison.Ordinal) + rest[at..];

        var parts = UriParts.Split(scheme, rest);

        if (parts.UserInfo is null)
            throw new FormatException("отсутствует закрытый ключ до '@'");

        var credential = UnescapeLenient(parts.UserInfo);
        if (string.IsNullOrWhiteSpace(credential))
            throw new FormatException("пустой закрытый ключ до '@'");

        var q = parts.Query;
        var cq = new CanonicalQuery(q);

        var publicKey = cq.Get("publickey", "peerpublickey", "pbk")
            ?? throw new FormatException("у WireGuard не указан открытый ключ сервера (publickey)");

        var addresses = WireGuardConf.Addresses(cq.Get("address", "ip", "localaddress"));

        if (addresses.Count == 0)
            throw new FormatException("у WireGuard не указан свой адрес в туннеле (address)");

        return new ProxyServer
        {
            Protocol = ProxyProtocol.Wireguard,
            Tag = parts.Fragment ?? $"{parts.Host}:{parts.Port}",
            Host = parts.Host,
            Port = parts.Port,
            Credential = credential,
            Transport = "udp",
            PeerPublicKey = publicKey,
            PreSharedKey = cq.Get("presharedkey", "psk"),
            LocalAddresses = addresses,
            Mtu = int.TryParse(cq.Get("mtu"), NumberStyles.None, CultureInfo.InvariantCulture, out var mtu)
                && mtu is >= 576 and <= 9000 ? mtu : 1280,
            KeepaliveSeconds = int.TryParse(cq.Get("keepalive", "persistentkeepalive"),
                NumberStyles.None, CultureInfo.InvariantCulture, out var keep)
                && keep > 0 ? keep : 30,
            AmneziaOptions = AmneziaSettings.From(key => cq.Get(CanonicalKey(key))),
            Extra = q,
        };
    }

    /// <summary>Значение, если оно из известных движку; иначе <c>null</c> — движок возьмёт своё.</summary>
    private static string? Known(string? value, params string[] allowed) =>
        value is not null && allowed.Contains(value.Trim().ToLowerInvariant())
            ? value.Trim().ToLowerInvariant()
            : null;

    /// <summary>Мбит/с из «50» или «50 Mbps»; <c>null</c> — не задано или не число.</summary>
    private static int? Mbps(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var digits = new string(value.Trim().TakeWhile(char.IsDigit).ToArray());

        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var mbps) && mbps > 0 ? mbps : null;
    }

    /// <summary>vmess — base64 от JSON, без query-параметров вовсе.</summary>
    private static ProxyServer ParseVmess(string rest)
    {
        var json = Base64.DecodeToString(StripFragment("vmess", rest, out var fragment))
            ?? throw new FormatException("тело vmess не декодируется из base64");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("в vmess ожидается JSON-объект");

        string? Field(string name) =>
            root.TryGetProperty(name, out var value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString()
                : null;

        var host = Field("add")?.Trim();
        if (string.IsNullOrWhiteSpace(host))
            throw new FormatException("в vmess нет поля 'add'");

        var portText = Field("port")?.Trim();
        if (string.IsNullOrWhiteSpace(portText))
            throw new FormatException("в vmess нет поля 'port'");

        if (!ushort.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
            throw new FormatException($"порт '{portText}' не разбирается");

        var id = Field("id")?.Trim();
        if (string.IsNullOrWhiteSpace(id))
            throw new FormatException("в vmess нет поля 'id'");

        var tls = Field("tls");
        var transport = StreamTransports.Normalize(Field("net"));

        // У v2rayN поле type — маскировка транспорта (TCP или mKCP), а seed mKCP
        // лежит в path.
        var kcp = transport == "mkcp" ? MkcpSettings.FromVmess(Field("type"), Field("path")) : null;

        return new ProxyServer
        {
            Protocol = ProxyProtocol.Vmess,
            Tag = fragment ?? Field("ps") ?? $"{host}:{port}",
            Host = host,
            Port = port,
            Credential = id,
            Transport = transport,
            KcpOptions = kcp?.Options,
            TransportRefusal = kcp?.Refusal ?? StreamTransports.Problem(transport, Field("type")),
            Security = string.IsNullOrWhiteSpace(tls) ? "none" : tls.Trim().ToLowerInvariant(),
            Sni = Field("sni"),
            Path = kcp is null ? Field("path") : null,
            HostHeader = Field("host"),
            Fingerprint = Field("fp"),
            Alpn = SplitAlpn(Field("alpn")),
            AllowInsecure = IsTruthy(Field("allowInsecure")) || IsTruthy(Field("allow_insecure"))
                || IsTruthy(Field("insecure")) || IsTruthy(Field("skip-cert-verify")),
            EchConfig = NormalizeEchValue(Field("ech") ?? Field("echConfigList")),
            CertPublicKeySha256 = NonEmptyTrim(Field("pcs") ?? Field("pinnedPeerCertSha256")),
            AlterId = int.TryParse(Field("aid"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var aid) && aid > 0 ? aid : 0,
            Extra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// Shadowsocks. Две формы: <c>ss://base64(method:pass)@host:port</c> и
    /// полностью закодированная <c>ss://base64(method:pass@host:port)</c>.
    /// </summary>
    private static ProxyServer ParseShadowsocks(string rest)
    {
        var body = StripFragment("ss", rest, out var fragment);

        // Отделяем query, если он есть (плагины).
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int queryStart = body.IndexOf('?');
        if (queryStart >= 0)
        {
            query = UriParts.ParseQuery(body[(queryStart + 1)..]);
            body = body[..queryStart];
        }

        string method;
        string password;
        string hostPort;

        int at = body.LastIndexOf('@');
        if (at >= 0)
        {
            // SIP002 допускает percent-кодирование символов base64 (%3D, %2B, %2F):
            // сначала снимаем %-кодирование, затем пробуем base64.
            var raw = UnescapeLenient(body[..at]);
            var userInfo = Base64.DecodeToString(raw) ?? raw;
            hostPort = body[(at + 1)..];
            (method, password) = SplitMethodPassword(userInfo);
        }
        else
        {
            var decoded = Base64.DecodeToString(body)
                ?? throw new FormatException("тело ss не декодируется из base64");

            int decodedAt = decoded.LastIndexOf('@');
            if (decodedAt < 0)
                throw new FormatException("в декодированном ss нет '@'");

            (method, password) = SplitMethodPassword(decoded[..decodedAt]);
            hostPort = decoded[(decodedAt + 1)..];

            // У части старых ссылок query-параметры (?plugin=…) закодированы внутри base64.
            int innerQuery = hostPort.IndexOf('?');
            if (innerQuery >= 0)
            {
                foreach (var (k, v) in UriParts.ParseQuery(hostPort[(innerQuery + 1)..]))
                    query.TryAdd(k, v);
                hostPort = hostPort[..innerQuery];
            }
        }

        // Ключи Outline пишут косую черту перед query: «…@адрес:45907/?outline=1».
        // Путь у Shadowsocks ничего не значит, а с ним порт не разбирался вовсе
        // (обсуждение №41, 28.10: «порт '45907/' не разбирается»).
        int slash = hostPort.IndexOf('/');
        if (slash >= 0)
            hostPort = hostPort[..slash];

        var (host, port) = UriParts.SplitHostPort(hostPort);

        return new ProxyServer
        {
            Protocol = ProxyProtocol.Shadowsocks,
            Tag = fragment ?? $"{host}:{port}",
            Host = host,
            Port = port,
            Credential = password,
            Method = method,
            Transport = "tcp",
            Security = "none",
            Extra = query,
        };
    }

    private static (string Method, string Password) SplitMethodPassword(string userInfo)
    {
        int colon = userInfo.IndexOf(':');
        if (colon <= 0)
            throw new FormatException("ожидается 'метод:пароль'");

        var method = userInfo[..colon].Trim();
        if (method.Length == 0)
            throw new FormatException("у Shadowsocks не указан метод шифрования");

        return (method, userInfo[(colon + 1)..]);
    }

    /// <summary>
    /// Очищает строку от BOM, невидимых символов форматирования (zero-width, мягкий перенос,
    /// маркеры направления) и обрамляющих Markdown-кавычек/скобок.
    /// </summary>
    public static string CleanInput(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        StringBuilder? sb = null;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (IsInvisibleFormatChar(c))
            {
                sb ??= new StringBuilder(value, 0, i, value.Length);
                continue;
            }

            sb?.Append(c);
        }

        var cleaned = (sb?.ToString() ?? value).Trim();

        // Снимаем парную обёртку из чатов и Markdown: `vless://…`, <vless://…>, "vless://…", 'vless://…'.
        while (cleaned.Length >= 2)
        {
            char first = cleaned[0];
            char last = cleaned[^1];
            bool paired = (first == '`' && last == '`')
                || (first == '<' && last == '>')
                || (first == '"' && last == '"')
                || (first == '\'' && last == '\'');
            if (!paired)
                break;

            cleaned = cleaned[1..^1].Trim();
        }

        return cleaned;
    }

    private static bool IsInvisibleFormatChar(char c) =>
        c is '\uFEFF' or '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\u00AD' or '\u200E' or '\u200F';

    /// <summary>
    /// Мягко раскодирует percent-escape (<c>%XX</c> → UTF-8), оставляя битые <c>%</c>
    /// (например «#USA 100%» или «/path%2») как есть вместо <see cref="UriFormatException"/>.
    /// </summary>
    public static string UnescapeLenient(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains('%'))
            return value;

        var result = new StringBuilder(value.Length);
        List<byte>? bytes = null;
        int i = 0;

        void FlushBytes()
        {
            if (bytes is not { Count: > 0 })
                return;

            result.Append(Encoding.UTF8.GetString(bytes.ToArray()));
            bytes.Clear();
        }

        while (i < value.Length)
        {
            if (value[i] == '%'
                && i + 2 < value.Length
                && TryHexValue(value[i + 1], out int hi)
                && TryHexValue(value[i + 2], out int lo))
            {
                bytes ??= new List<byte>(16);
                bytes.Add((byte)((hi << 4) | lo));
                i += 3;
                continue;
            }

            FlushBytes();
            result.Append(value[i]);
            i++;
        }

        FlushBytes();
        return result.ToString();
    }

    private static bool TryHexValue(char c, out int value)
    {
        if (c is >= '0' and <= '9') { value = c - '0'; return true; }
        if (c is >= 'a' and <= 'f') { value = c - 'a' + 10; return true; }
        if (c is >= 'A' and <= 'F') { value = c - 'A' + 10; return true; }
        value = 0;
        return false;
    }

    /// <summary>
    /// Каноническое имя параметра query: убирает <c>-</c> и <c>_</c> и приводит ASCII к нижнему регистру.
    /// Позволяет читать <c>allowInsecure</c>, <c>allow_insecure</c> и <c>allow-insecure</c> одним ключом.
    /// </summary>
    public static string CanonicalKey(string key)
    {
        if (string.IsNullOrEmpty(key))
            return string.Empty;

        var sb = new StringBuilder(key.Length);
        foreach (var c in key)
        {
            if (c is '-' or '_')
                continue;

            sb.Append(c is >= 'A' and <= 'Z' ? (char)(c + ('a' - 'A')) : char.ToLowerInvariant(c));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Находит индекс <c>#</c>, с которого начинается название (fragment) ссылки,
    /// не путая его с сырым <c>#</c> внутри пароля до <c>@host:port</c>.
    /// </summary>
    internal static int FindFragmentStart(string scheme, string rest)
    {
        int firstHash = IndexOfRealHash(rest);
        if (firstHash < 0)
            return -1;

        if (scheme is "vmess" or "wireguard" or "wg")
            return firstHash;

        // Если до первого '#' уже есть '@' или '?' — '#' стоит после учётных данных или в query.
        var beforeHash = rest.AsSpan(0, firstHash);
        if (beforeHash.IndexOf('@') >= 0 || beforeHash.IndexOf('?') >= 0)
            return firstHash;

        // Ищем '@' после '#' (без пробелов, переводов строк и '?' между началом и '@'),
        // за которым сразу стоит валидный host:port — значит '#' был частью пароля.
        int search = firstHash + 1;
        while (search < rest.Length)
        {
            int at = rest.IndexOf('@', search);
            if (at < 0)
                break;

            var candidateUser = rest.AsSpan(0, at);
            if (candidateUser.IndexOfAny([' ', '\t', '\r', '\n', '?']) >= 0)
                break;

            if (LooksLikeAuthorityAt(rest, at + 1, allowPortHopping: scheme is "hysteria2" or "hy2"))
                return IndexOfRealHash(rest, at + 1);

            search = at + 1;
        }

        return firstHash;
    }

    private static int IndexOfRealHash(string text, int startIndex = 0)
    {
        int pos = startIndex;
        while (pos < text.Length)
        {
            int hash = text.IndexOf('#', pos);
            if (hash < 0)
                return -1;

            // Пропускаем HTML-сущности &#38; и &#x26; (экранированный '&' в query).
            if (hash > 0 && text[hash - 1] == '&')
            {
                var tail = text.AsSpan(hash);
                if (tail.StartsWith("#38;", StringComparison.Ordinal)
                    || tail.StartsWith("#x26;", StringComparison.OrdinalIgnoreCase))
                {
                    pos = hash + 1;
                    continue;
                }
            }

            return hash;
        }

        return -1;
    }

    private static bool LooksLikeAuthorityAt(string text, int start, bool allowPortHopping)
    {
        if (start >= text.Length)
            return false;

        int end = text.AsSpan(start).IndexOfAny(['/', '?', '#']);
        var authority = end >= 0 ? text.AsSpan(start, end) : text.AsSpan(start);
        if (authority.IsEmpty || authority.IndexOf('@') >= 0)
            return false;

        foreach (char c in authority)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
                return false;
        }

        if (authority[0] == '[')
        {
            int close = authority.IndexOf(']');
            if (close <= 1 || close + 2 >= authority.Length || authority[close + 1] != ':')
                return false;

            return IsValidPortSpec(authority[(close + 2)..], allowPortHopping);
        }

        int colon = authority.LastIndexOf(':');
        if (colon <= 0 || colon + 1 >= authority.Length)
            return false;

        return IsValidPortSpec(authority[(colon + 1)..], allowPortHopping);
    }

    private static bool IsValidPortSpec(ReadOnlySpan<char> spec, bool allowPortHopping)
    {
        if (ushort.TryParse(spec, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port > 0)
            return true;

        if (!allowPortHopping)
            return false;

        int sep = spec.IndexOfAny([',', '-']);
        return sep > 0
            && ushort.TryParse(spec[..sep], NumberStyles.None, CultureInfo.InvariantCulture, out var first)
            && first > 0;
    }

    /// <summary>
    /// Заменяет или добавляет название (fragment) ссылки, не ломая сырые <c>#</c> в пароле.
    /// При пустом <paramref name="newTag"/> удаляет фрагмент.
    /// </summary>
    public static string ReplaceFragment(string uri, string? newTag)
    {
        var cleaned = CleanInput(uri);
        int schemeEnd = cleaned.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
            return cleaned;

        var scheme = cleaned[..schemeEnd].ToLowerInvariant();
        var rest = cleaned[(schemeEnd + 3)..];
        int hash = FindFragmentStart(scheme, rest);
        var withoutFragment = hash >= 0 ? cleaned[..(schemeEnd + 3 + hash)] : cleaned;

        return string.IsNullOrWhiteSpace(newTag)
            ? withoutFragment
            : withoutFragment + "#" + Uri.EscapeDataString(newTag.Trim());
    }

    private static readonly string[] BuiltInSchemesByLength =
    [
        "wireguard", "hysteria2", "hysteria", "socks5h", "socks4a", "anytls",
        "trojan", "socks5", "socks4", "vless", "vmess", "socks", "https",
        "tuic", "http", "hy2", "wg", "ss",
    ];

    /// <summary>
    /// Извлекает прокси-ссылки из произвольного текста (посты Telegram, Markdown,
    /// склеенные без переносов строки из <c>PasswordBox</c>).
    /// Обычные веб-адреса <c>http(s)://</c> отсеиваются через <see cref="LooksLikeHttpProxy"/>.
    /// </summary>
    public static IReadOnlyList<string> ExtractLinks(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var customSchemes = CustomKeyProtocols.Schemes;
        string[] schemes = customSchemes.Count == 0
            ? BuiltInSchemesByLength
            : BuiltInSchemesByLength
                .Concat(customSchemes)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(s => s.Length)
                .ToArray();

        // Находим начала всех ссылок за один линейный проход по "://" (без ReDoS).
        var starts = new List<(int Start, string Scheme)>();
        int pos = 0;
        while (pos < text.Length)
        {
            int sep = text.IndexOf("://", pos, StringComparison.Ordinal);
            if (sep < 0)
                break;

            string? matched = null;
            foreach (var scheme in schemes)
            {
                if (sep >= scheme.Length
                    && text.AsSpan(sep - scheme.Length, scheme.Length).Equals(scheme, StringComparison.OrdinalIgnoreCase))
                {
                    matched = scheme;
                    break;
                }
            }

            if (matched is not null)
                starts.Add((sep - matched.Length, matched));

            pos = sep + 3;
        }

        if (starts.Count == 0)
            return [];

        var result = new List<string>(starts.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < starts.Count; i++)
        {
            int start = starts[i].Start;
            int limit = i + 1 < starts.Count ? starts[i + 1].Start : text.Length;

            // Обрезаем до первого пробела/перевода строки внутри сегмента.
            int end = start;
            while (end < limit && !char.IsWhiteSpace(text[end]))
                end++;

            var candidate = TrimExtractedToken(CleanInput(text[start..end]));
            if (candidate.Length <= starts[i].Scheme.Length + 3)
                continue;

            var scheme = starts[i].Scheme;
            if ((scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                    || scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                && !LooksLikeHttpProxy(candidate))
            {
                continue;
            }

            if (seen.Add(candidate))
                result.Add(candidate);
        }

        return result;
    }

    private static string TrimExtractedToken(string token)
    {
        int end = token.Length;
        while (end > 0)
        {
            char c = token[end - 1];
            if (c is '`' or '"' or '\'' or ',' or ';')
            {
                end--;
                continue;
            }

            // Закрывающую скобку/уголок снимаем только если она непарная в самой ссылке,
            // чтобы теги вида «#DE (1)» или «#EU [2]» не теряли скобку.
            if (c == ')' && HasExcessClosing(token, end, '(', ')'))
            {
                end--;
                continue;
            }

            if (c == ']' && HasExcessClosing(token, end, '[', ']'))
            {
                end--;
                continue;
            }

            if (c == '>' && HasExcessClosing(token, end, '<', '>'))
            {
                end--;
                continue;
            }

            break;
        }

        return end == token.Length ? token : token[..end];
    }

    private static bool HasExcessClosing(string text, int length, char open, char close)
    {
        int opens = 0, closes = 0;
        for (int i = 0; i < length; i++)
        {
            if (text[i] == open) opens++;
            else if (text[i] == close) closes++;
        }

        return closes > opens;
    }

    private static string StripFragment(string scheme, string text, out string? fragment)
    {
        int hash = FindFragmentStart(scheme, text);
        if (hash < 0)
        {
            fragment = null;
            return text;
        }

        fragment = UnescapeLenient(text[(hash + 1)..]).Trim();
        if (fragment.Length == 0)
            fragment = null;

        return text[..hash];
    }

    private static string? ReadSni(CanonicalQuery cq) =>
        cq.Get("sni", "servername", "peer");

    private static bool ReadAllowInsecure(CanonicalQuery cq) =>
        IsTruthy(cq.Get("allowinsecure", "insecure", "skipcertverify"));

    private static bool ReadRealityMlkemHint(CanonicalQuery cq)
    {
        var value = cq.Get("pqv", "mldsa65verify", "mlkem", "supportx25519mlkem768");
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        return !trimmed.Equals("0", StringComparison.Ordinal)
            && !trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Equals("none", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadEchConfig(CanonicalQuery cq) =>
        NormalizeEchValue(cq.Get("ech", "echconfiglist", "echconfig"));

    private static string? NormalizeEchValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (trimmed.Equals("0", StringComparison.Ordinal)
            || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed;
    }

    private static string? ReadCertPinSha256(CanonicalQuery cq) =>
        NonEmptyTrim(cq.Get(
            "pcs",
            "pinnedpeercertsha256",
            "pinnedpeercertificatechainsha256",
            "certificatepublickeysha256",
            "pinsha256"));

    private static string? NonEmptyTrim(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IReadOnlyList<string> SplitAlpn(string? alpn) =>
        string.IsNullOrWhiteSpace(alpn)
            ? Array.Empty<string>()
            : alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool IsTruthy(string? value) =>
        value is not null && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>Словарь параметров query по каноническим ключам (<see cref="CanonicalKey"/>).</summary>
    private readonly struct CanonicalQuery
    {
        private readonly Dictionary<string, string> _map;

        public CanonicalQuery(IReadOnlyDictionary<string, string> query)
        {
            _map = new Dictionary<string, string>(query.Count, StringComparer.Ordinal);
            foreach (var (key, value) in query)
            {
                if (string.IsNullOrEmpty(value))
                    continue;

                var canonical = CanonicalKey(key);
                if (canonical.Length > 0)
                    _map.TryAdd(canonical, value);
            }
        }

        public string? Get(string canonicalKey) =>
            _map.TryGetValue(canonicalKey, out var value) && value.Length > 0 ? value : null;

        public string? Get(string k1, string k2) => Get(k1) ?? Get(k2);

        public string? Get(string k1, string k2, string k3) => Get(k1) ?? Get(k2) ?? Get(k3);

        public string? Get(params string[] keys)
        {
            foreach (var key in keys)
            {
                if (Get(key) is { } value)
                    return value;
            }

            return null;
        }
    }

    /// <summary>Разложенная на части ссылка.</summary>
    private readonly record struct UriParts(
        string? UserInfo,
        string Host,
        ushort Port,
        Dictionary<string, string> Query,
        string? Fragment)
    {
        public static UriParts Split(string scheme, string rest)
        {
            var body = StripFragment(scheme, rest, out var fragment);

            var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int queryStart = body.IndexOf('?');
            if (queryStart >= 0)
            {
                query = ParseQuery(body[(queryStart + 1)..]);
                body = body[..queryStart];
            }

            // Сначала отделяем учётные данные до '@', и только потом отрезаем путь
            // по '/': иначе '/' в пароле (base64 и т. п.) обрезал ссылку до '@'.
            string? userInfo = null;
            int at = body.LastIndexOf('@');
            if (at >= 0)
            {
                userInfo = body[..at];
                body = body[(at + 1)..];
            }

            // Путь отрезаем ПОСЛЕ '@' и query: у hysteria2 ссылка выглядит как
            // hysteria2://pass@host:443/?sni=... — без этого порт получится "443/".
            int pathStart = body.IndexOf('/');
            if (pathStart >= 0)
                body = body[..pathStart];

            var (host, port) = SplitHostPort(body);
            return new UriParts(userInfo, host, port, query, fragment);
        }

        public static Dictionary<string, string> ParseQuery(string query)
        {
            var normalized = NormalizeHtmlAmpersands(query);
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var pair in normalized.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=');

                if (equals < 0)
                {
                    result[UnescapeLenient(pair)] = string.Empty;
                    continue;
                }

                var key = UnescapeLenient(pair[..equals]);
                result[key] = UnescapeLenient(pair[(equals + 1)..]);
            }

            return result;
        }

        /// <summary>
        /// В публичных списках и HTML-страницах ссылки часто содержат <c>&amp;amp;</c>
        /// вместо <c>&amp;</c> — без этого следующий ключ читается как <c>amp;security</c>.
        /// </summary>
        private static string NormalizeHtmlAmpersands(string query)
        {
            if (!query.Contains("&amp;", StringComparison.OrdinalIgnoreCase)
                && !query.Contains("&#38;", StringComparison.Ordinal)
                && !query.Contains("&#x26;", StringComparison.OrdinalIgnoreCase))
            {
                return query;
            }

            var current = query;
            for (int pass = 0; pass < 3; pass++)
            {
                var next = current
                    .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
                    .Replace("&#38;", "&", StringComparison.Ordinal)
                    .Replace("&#x26;", "&", StringComparison.OrdinalIgnoreCase);

                if (ReferenceEquals(next, current) || next.Equals(current, StringComparison.Ordinal))
                    break;

                current = next;
            }

            return current;
        }

        public static (string Host, ushort Port) SplitHostPort(string hostPort)
        {
            var text = hostPort.Trim();

            if (text.Length == 0)
                throw new FormatException("пустой адрес сервера");

            // IPv6 в квадратных скобках: [::1]:443
            if (text.StartsWith('['))
            {
                int close = text.IndexOf(']');
                if (close < 0)
                    throw new FormatException("незакрытая скобка в адресе IPv6");

                var address = text[1..close].Trim();
                if (address.Length == 0)
                    throw new FormatException("пустой адрес сервера");

                if (address.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                    throw new FormatException("некорректный адрес сервера");

                var tail = text[(close + 1)..];

                if (tail.StartsWith(':')
                    && ushort.TryParse(tail[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var v6Port)
                    && v6Port > 0)
                {
                    return (address, v6Port);
                }

                throw new FormatException("у адреса IPv6 не указан порт");
            }

            int colon = text.LastIndexOf(':');
            if (colon < 0)
                throw new FormatException("в адресе сервера не указан порт");

            if (!ushort.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
                throw new FormatException("порт в адресе сервера не разбирается");

            var host = text[..colon].Trim();
            if (host.Length == 0)
                throw new FormatException("пустой адрес сервера");

            if (host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                throw new FormatException("некорректный адрес сервера");

            return (host, port);
        }
    }
}

/// <summary>Base64 в вариантах, которые встречаются в подписках.</summary>
public static class Base64
{
    /// <summary>
    /// Декодирует строку, терпимо относясь к URL-safe алфавиту и отсутствию
    /// выравнивающих символов — подписки то и другое допускают.
    /// Возвращает <c>null</c>, если строка не base64.
    /// </summary>
    public static string? DecodeToString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        // Убираем BOM и все пробелы/переносы строк до подсчёта остатка % 4:
        // многострочный base64 (переносы каждые 76 знаков, стандарт MIME) раньше
        // считал \r\n в длину, дописывал лишние '=' и падал в FormatException (№80).
        var buffer = new StringBuilder(value.Length);

        foreach (var ch in value)
        {
            if (ch == '\uFEFF' || char.IsWhiteSpace(ch))
                continue;

            buffer.Append(ch switch
            {
                '-' => '+',
                '_' => '/',
                _ => ch,
            });
        }

        if (buffer.Length == 0)
            return null;

        int padding = buffer.Length % 4;
        if (padding == 1)
            return null;
        if (padding > 0)
            buffer.Append('=', 4 - padding);

        try
        {
            var bytes = Convert.FromBase64String(buffer.ToString());
            return Encoding.UTF8.GetString(bytes);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

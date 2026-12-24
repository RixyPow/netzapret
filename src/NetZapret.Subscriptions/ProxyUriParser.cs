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

        var text = uri.Trim();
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
                "vless" => ParseUserInfoForm(rest, ProxyProtocol.Vless),
                "trojan" => ParseUserInfoForm(rest, ProxyProtocol.Trojan),
                "hysteria2" or "hy2" => ParseHysteria2(rest),
                "vmess" => ParseVmess(rest),
                "ss" => ParseShadowsocks(rest),
                "tuic" => ParseTuic(rest),
                "hysteria" => ParseHysteria(rest),
                "anytls" => ParseAnyTls(rest),
                "wireguard" or "wg" => ParseWireGuard(rest),
                "socks" or "socks5" or "socks5h" => ParseSocks(rest, "5"),
                "socks4" => ParseSocks(rest, "4"),
                "socks4a" => ParseSocks(rest, "4a"),
                "http" => ParseHttp(rest, tls: false),
                "https" => ParseHttp(rest, tls: true),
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
    private static ProxyServer ParseUserInfoForm(string rest, ProxyProtocol protocol)
    {
        var parts = UriParts.Split(rest);

        if (parts.UserInfo is null)
            throw new FormatException("отсутствует часть до '@' с учётными данными");

        var credential = Uri.UnescapeDataString(parts.UserInfo);
        if (string.IsNullOrWhiteSpace(credential))
            throw new FormatException("пустые учётные данные до '@'");

        var q = parts.Query;
        var transport = StreamTransports.Normalize(Get(q, "type"));
        var kcp = transport == "mkcp" ? MkcpSettings.FromLink(q) : null;
        var flow = Get(q, "flow");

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
                Get(q, "headerType"),
                protocol == ProxyProtocol.Vless ? flow : null),
            Security = (Get(q, "security") ?? "none").ToLowerInvariant(),
            Sni = Get(q, "sni") ?? Get(q, "peer"),
            Fingerprint = Get(q, "fp"),
            Alpn = SplitAlpn(Get(q, "alpn")),
            Flow = flow,
            Encryption = Get(q, "encryption"),
            PacketEncoding = protocol == ProxyProtocol.Vless
                ? VlessPacketEncoding.Normalize(Get(q, "packetEncoding") ?? Get(q, "packet_encoding") ?? Get(q, "packet-encoding"))
                : null,
            RealityPublicKey = Get(q, "pbk"),
            RealityShortId = Get(q, "sid"),
            Path = Get(q, "path"),
            HostHeader = Get(q, "host"),
            ServiceName = Get(q, "serviceName") ?? Get(q, "servicename"),
            XhttpMode = XhttpSettings.Mode(Get(q, "mode")),
            XhttpOptions = XhttpSettings.FromXrayText(Get(q, "extra")),
            // Часть панелей и сборок (например 3x-ui / Remnawave) пишет insecure=1 или allow_insecure=1
            // в vless:// и trojan:// наравне с Hysteria2/TUIC (отчёт NZ-1D9723, 20.12.2026).
            AllowInsecure = IsTruthy(Get(q, "allowInsecure"))
                || IsTruthy(Get(q, "insecure"))
                || IsTruthy(Get(q, "allow_insecure")),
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
    private static ProxyServer ParseHysteria2(string rest)
    {
        var (body, addressPorts) = PortHopping.FromAddress(rest);
        var parts = UriParts.Split(body);

        if (parts.UserInfo is null)
            throw new FormatException("отсутствует пароль до '@'");

        var credential = Uri.UnescapeDataString(parts.UserInfo);
        if (string.IsNullOrWhiteSpace(credential))
            throw new FormatException("пустой пароль до '@'");

        var q = parts.Query;

        return new ProxyServer
        {
            Protocol = ProxyProtocol.Hysteria2,
            Tag = parts.Fragment ?? $"{parts.Host}:{parts.Port}",
            Host = parts.Host,
            Port = parts.Port,
            Credential = credential,
            Transport = "udp",
            Security = "tls",
            Sni = Get(q, "sni") ?? Get(q, "peer"),
            Alpn = SplitAlpn(Get(q, "alpn")),
            AllowInsecure = IsTruthy(Get(q, "allow_insecure")) || IsTruthy(Get(q, "insecure"))
                || IsTruthy(Get(q, "allowInsecure")),

            // Обфускация читается наравне с паролем, а не складывается в Extra.
            // Сервер, который её ждёт, на обычные пакеты не отвечает ничем —
            // ни отказом, ни сбросом, — и подписка выглядит мёртвой целиком.
            ObfsType = Get(q, "obfs"),
            ObfsPassword = Get(q, "obfs-password") ?? Get(q, "obfsPassword") ?? Get(q, "obfs_password"),
            HopPorts = PortHopping.Join(addressPorts, PortHopping.FromParameter(Get(q, "mport"))),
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
    private static ProxyServer ParseTuic(string rest)
    {
        var parts = UriParts.Split(rest);

        if (parts.UserInfo is null)
            throw new FormatException("отсутствует UUID до '@'");

        var q = parts.Query;
        var user = Uri.UnescapeDataString(parts.UserInfo);
        int colon = user.IndexOf(':');

        var uuid = colon >= 0 ? user[..colon] : user;
        var password = colon >= 0 ? user[(colon + 1)..] : Get(q, "password");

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
            Sni = Get(q, "sni") ?? Get(q, "peer"),
            Alpn = SplitAlpn(Get(q, "alpn")),
            AllowInsecure = IsTruthy(Get(q, "allow_insecure")) || IsTruthy(Get(q, "insecure"))
                || IsTruthy(Get(q, "allowInsecure")),
            CongestionControl = Known(Get(q, "congestion_control") ?? Get(q, "congestion-control"),
                "bbr", "cubic", "new_reno"),
            UdpRelayMode = Known(Get(q, "udp_relay_mode") ?? Get(q, "udp-relay-mode"), "native", "quic"),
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
    private static ProxyServer ParseHysteria(string rest)
    {
        var parts = UriParts.Split(rest);
        var q = parts.Query;

        var protocol = Get(q, "protocol");
        if (protocol is not null && !protocol.Equals("udp", StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"протокол Hysteria «{protocol}» движок не поддерживает");

        var auth = parts.UserInfo is { } user
            ? Uri.UnescapeDataString(user)
            : Get(q, "auth") ?? Get(q, "auth_str") ?? string.Empty;

        return new ProxyServer
        {
            Protocol = ProxyProtocol.Hysteria,
            Tag = parts.Fragment ?? $"{parts.Host}:{parts.Port}",
            Host = parts.Host,
            Port = parts.Port,
            Credential = auth,
            Transport = "udp",
            Security = "tls",
            Sni = Get(q, "peer") ?? Get(q, "sni"),
            Alpn = SplitAlpn(Get(q, "alpn")),
            AllowInsecure = IsTruthy(Get(q, "allow_insecure")) || IsTruthy(Get(q, "insecure"))
                || IsTruthy(Get(q, "allowInsecure")),
            UpMbps = Mbps(Get(q, "upmbps") ?? Get(q, "up_mbps") ?? Get(q, "up")) ?? 10,
            DownMbps = Mbps(Get(q, "downmbps") ?? Get(q, "down_mbps") ?? Get(q, "down")) ?? 50,
            ObfsType = Get(q, "obfs"),
            ObfsPassword = Get(q, "obfsParam") ?? Get(q, "obfs-password") ?? Get(q, "obfs_password"),
            Extra = q,
        };
    }

    /// <summary>AnyTLS: <c>anytls://пароль@host:port?sni=…</c>.</summary>
    private static ProxyServer ParseAnyTls(string rest)
    {
        var parts = UriParts.Split(rest);

        if (parts.UserInfo is null)
            throw new FormatException("отсутствует пароль до '@'");

        var credential = Uri.UnescapeDataString(parts.UserInfo);
        if (string.IsNullOrWhiteSpace(credential))
            throw new FormatException("пустой пароль до '@'");

        var q = parts.Query;

        return new ProxyServer
        {
            Protocol = ProxyProtocol.AnyTls,
            Tag = parts.Fragment ?? $"{parts.Host}:{parts.Port}",
            Host = parts.Host,
            Port = parts.Port,
            Credential = credential,
            Transport = "tcp",
            Security = "tls",
            Sni = Get(q, "sni") ?? Get(q, "peer"),
            Fingerprint = Get(q, "fp"),
            Alpn = SplitAlpn(Get(q, "alpn")),
            AllowInsecure = IsTruthy(Get(q, "allow_insecure")) || IsTruthy(Get(q, "insecure"))
                || IsTruthy(Get(q, "allowInsecure")),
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
    private static ProxyServer ParseSocks(string rest, string version)
    {
        var parts = UriParts.Split(rest);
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
    private static ProxyServer ParseHttp(string rest, bool tls)
    {
        if (!LooksLikeHttpProxy(rest))
            throw new FormatException("похоже на адрес сайта или подписки, а не на прокси: у прокси есть порт и нет пути");

        var parts = UriParts.Split(rest);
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
        var text = link.Trim();
        int scheme = text.IndexOf("://", StringComparison.Ordinal);

        if (scheme >= 0)
        {
            var name = text[..scheme];
            if (!name.Equals("http", StringComparison.OrdinalIgnoreCase) && !name.Equals("https", StringComparison.OrdinalIgnoreCase))
                return false;

            text = text[(scheme + 3)..];
        }

        int hash = text.IndexOf('#');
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
            return (Uri.UnescapeDataString(userInfo[..colon]), Uri.UnescapeDataString(userInfo[(colon + 1)..]));

        // Имя без пароля тоже бывает «похожим на base64» — верим раскодированному,
        // только если это читаемый текст с двоеточием.
        var decoded = Base64.DecodeToString(Uri.UnescapeDataString(userInfo));
        if (decoded is not null
            && decoded.IndexOf(':') is var inner and >= 0
            && decoded.All(c => !char.IsControl(c) && c != '�'))
        {
            return (decoded[..inner], decoded[(inner + 1)..]);
        }

        return (Uri.UnescapeDataString(userInfo), null);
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
    private static ProxyServer ParseWireGuard(string rest)
    {
        // Закрытый ключ — base64, и «/» в нём примерно у каждого второго.
        // Общий разбор отрезает путь по первой «/» раньше, чем отделяет
        // ключ, и ключ обрывался бы. Ищем «@» строго в части authority (до «?» и «#»),
        // чтобы «@» в параметрах или теге не ломал адрес.
        int authorityEnd = rest.IndexOfAny(['?', '#']);
        int at = authorityEnd >= 0 ? rest.AsSpan(0, authorityEnd).IndexOf('@') : rest.IndexOf('@');
        if (at > 0)
            rest = rest[..at].Replace("/", "%2F", StringComparison.Ordinal) + rest[at..];

        var parts = UriParts.Split(rest);

        if (parts.UserInfo is null)
            throw new FormatException("отсутствует закрытый ключ до '@'");

        var credential = Uri.UnescapeDataString(parts.UserInfo);
        if (string.IsNullOrWhiteSpace(credential))
            throw new FormatException("пустой закрытый ключ до '@'");

        var q = parts.Query;

        var publicKey = Get(q, "publickey") ?? Get(q, "public_key") ?? Get(q, "peer_public_key") ?? Get(q, "pbk")
            ?? throw new FormatException("у WireGuard не указан открытый ключ сервера (publickey)");

        var addresses = WireGuardConf.Addresses(Get(q, "address") ?? Get(q, "ip") ?? Get(q, "local_address"));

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
            PreSharedKey = Get(q, "presharedkey") ?? Get(q, "pre_shared_key") ?? Get(q, "psk"),
            LocalAddresses = addresses,
            Mtu = int.TryParse(Get(q, "mtu"), NumberStyles.None, CultureInfo.InvariantCulture, out var mtu)
                && mtu is >= 576 and <= 9000 ? mtu : 1280,
            KeepaliveSeconds = int.TryParse(Get(q, "keepalive") ?? Get(q, "persistent_keepalive"),
                NumberStyles.None, CultureInfo.InvariantCulture, out var keep)
                && keep > 0 ? keep : 30,
            AmneziaOptions = AmneziaSettings.From(key => Get(q, key)),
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
        var json = Base64.DecodeToString(StripFragment(rest, out var fragment))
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
        var body = StripFragment(rest, out var fragment);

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
            var raw = Uri.UnescapeDataString(body[..at]);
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

    private static string StripFragment(string text, out string? fragment)
    {
        int hash = text.IndexOf('#');
        if (hash < 0)
        {
            fragment = null;
            return text;
        }

        fragment = Uri.UnescapeDataString(text[(hash + 1)..]).Trim();
        if (fragment.Length == 0)
            fragment = null;

        return text[..hash];
    }

    private static string? Get(IReadOnlyDictionary<string, string> query, string key) =>
        query.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    private static IReadOnlyList<string> SplitAlpn(string? alpn) =>
        string.IsNullOrWhiteSpace(alpn)
            ? Array.Empty<string>()
            : alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool IsTruthy(string? value) =>
        value is not null && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>Разложенная на части ссылка.</summary>
    private readonly record struct UriParts(
        string? UserInfo,
        string Host,
        ushort Port,
        Dictionary<string, string> Query,
        string? Fragment)
    {
        public static UriParts Split(string rest)
        {
            var body = StripFragment(rest, out var fragment);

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
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=');

                if (equals < 0)
                {
                    result[Uri.UnescapeDataString(pair)] = string.Empty;
                    continue;
                }

                var key = Uri.UnescapeDataString(pair[..equals]);
                result[key] = Uri.UnescapeDataString(pair[(equals + 1)..]);
            }

            return result;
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

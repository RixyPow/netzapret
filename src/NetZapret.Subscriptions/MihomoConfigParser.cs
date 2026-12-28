using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace NetZapret.Subscriptions;

/// <summary>Внешняя подписка из раздела <c>proxy-providers:</c> конфига mihomo / Clash Meta.</summary>
/// <param name="Name">Ключ провайдера в YAML (используется как имя подписки).</param>
/// <param name="Url">Проверенная HTTP/HTTPS-ссылка подписки (обёртки клиентов развёрнуты).</param>
public sealed record MihomoProxyProvider(string Name, string Url);

/// <summary>Полный итог разбора YAML-конфига mihomo / Clash Meta.</summary>
/// <param name="Servers">Серверы из <c>proxies:</c> и встроенных <c>proxy-providers</c> (<c>type: inline</c>).</param>
/// <param name="Providers">Внешние ссылки подписок из <c>proxy-providers:</c> (<c>type: http</c>).</param>
/// <param name="Errors">Ошибки и предупреждения разбора (без секретов и ссылок).</param>
public sealed record MihomoParseResult(
    IReadOnlyList<ProxyServer> Servers,
    IReadOnlyList<MihomoProxyProvider> Providers,
    IReadOnlyList<string> Errors);

/// <summary>
/// Достаёт серверы и внешние подписки из конфига формата mihomo / Clash Meta
/// (YAML с разделами <c>proxies:</c> и/или <c>proxy-providers:</c>).
/// </summary>
/// <remarks>
/// Обсуждение №87 (25.11): часть поставщиков отдаёт подписку готовым YAML-конфигом
/// mihomo / Clash Meta. Отдельный движок mihomo для этого не нужен — серверы из
/// <c>proxies:</c> (и <c>proxy-providers</c> с <c>type: inline</c>) приводятся к общему
/// <see cref="ProxyServer"/> и идут в <c>sing-box</c>, ссылки из <c>proxy-providers</c>
/// (<c>type: http</c>) извлекаются как отдельные подписки, а чужие <c>proxy-groups</c>,
/// <c>dns</c> и <c>rules</c> намеренно пропускаются (как в <see cref="XrayConfigParser"/>).
/// </remarks>
public static class MihomoConfigParser
{
    private static readonly Regex DigitsRegex = new(
        @"\d+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    private static readonly HashSet<string> KnownUtlsFingerprints = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "firefox", "safari", "ios", "android", "edge", "360", "qq", "random", "randomized",
    };

    /// <summary>
    /// Корневые секции mihomo, которые не несут серверов и не нужны для разбора.
    /// При синтаксической ошибке или дубле ключа в чужих секциях резервный проход
    /// отбрасывает их, сохраняя <c>proxies</c>, <c>proxy-providers</c> и пользовательские якоря.
    /// </summary>
    private static readonly HashSet<string> IgnoredRootSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "rules", "rule-providers", "sub-rules", "proxy-groups", "dns", "tun", "sniffer",
        "listeners", "tunnels", "ntp", "profile", "geox-url", "experimental", "hosts",
        "ebpf", "iptables", "external-ui", "external-ui-url", "external-ui-name",
        "external-controller", "external-controller-tls", "external-controller-unix",
        "external-controller-pipe", "secret", "authentication", "skip-auth-prefixes",
        "lan-allowed-ips", "lan-disallowed-ips", "geodata-mode", "geodata-loader",
        "geo-auto-update", "geo-update-interval", "unified-delay", "tcp-concurrent",
        "find-process-mode", "global-client-fingerprint", "keep-alive-idle",
        "keep-alive-interval", "disable-keep-alive", "interface-name", "routing-mark",
    };

    /// <summary>
    /// Похоже ли тело на YAML-конфиг mihomo / Clash Meta
    /// (корневые разделы <c>proxies:</c> или <c>proxy-providers:</c>).
    /// </summary>
    public static bool LooksLikeConfig(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return false;

        var clean = body.TrimStart('\uFEFF');
        var trimmed = clean.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('[') || trimmed.StartsWith('<'))
            return false;

        foreach (var raw in clean.Split('\n'))
        {
            if (TryExtractRootKey(raw, out var key)
                && (key.Equals("proxies", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("proxy-providers", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    public static (IReadOnlyList<ProxyServer> Servers, IReadOnlyList<string> Errors) Parse(string body)
    {
        var detailed = ParseDetailed(body);
        if (detailed.Servers.Count == 0 && detailed.Providers.Count > 0)
        {
            var errors = new List<string>(detailed.Errors)
            {
                "в конфиге mihomo нет готовых серверов в proxies — серверы указаны ссылками в proxy-providers (добавьте файл через «Добавить подписку»)",
            };
            return (detailed.Servers, errors);
        }

        return (detailed.Servers, detailed.Errors);
    }

    /// <summary>
    /// Полный разбор YAML-конфига mihomo / Clash Meta: возвращает и готовые серверы,
    /// и внешние ссылки подписок из <c>proxy-providers:</c>.
    /// </summary>
    public static MihomoParseResult ParseDetailed(string body)
    {
        var servers = new List<ProxyServer>();
        var providers = new List<MihomoProxyProvider>();
        var errors = new List<string>();

        if (!TryLoadYamlRoot(body, out var root, out var loadError))
        {
            errors.Add("конфиг mihomo не разбирается как YAML: " + PanelError.SanitizeFallback(loadError!));
            return new(servers, providers, errors);
        }

        if (root is null)
        {
            errors.Add("конфиг mihomo пуст или не является YAML-объектом");
            return new(servers, providers, errors);
        }

        bool hasProxiesKey = TryGet(root, "proxies", out var proxiesNode);
        bool hasProvidersKey = TryGet(root, "proxy-providers", out var providersNode);

        if (!hasProxiesKey && !hasProvidersKey)
        {
            errors.Add("в конфиге mihomo нет разделов proxies и proxy-providers");
            return new(servers, providers, errors);
        }

        if (hasProxiesKey && proxiesNode is YamlSequenceNode proxies)
            ReadProxySequence(proxies, servers, errors);

        int fileOnlyProviders = 0;
        int invalidUrlProviders = 0;
        if (hasProvidersKey && providersNode is YamlMappingNode providersMap)
            ReadProxyProviders(providersMap, servers, providers, errors, ref fileOnlyProviders, ref invalidUrlProviders);

        if (servers.Count == 0 && providers.Count == 0 && errors.Count == 0)
        {
            if (fileOnlyProviders > 0 && invalidUrlProviders == 0)
            {
                errors.Add("в конфиге mihomo нет готовых серверов в proxies, а proxy-providers ссылаются только на локальные файлы без URL подписки");
            }
            else if (invalidUrlProviders > 0)
            {
                errors.Add("в конфиге mihomo нет готовых серверов (раздел proxies пуст, а в proxy-providers не указана рабочая ссылка http/https)");
            }
            else if (hasProxiesKey && !hasProvidersKey)
            {
                errors.Add("в конфиге mihomo нет ни одного сервера: раздел proxies пуст");
            }
            else
            {
                errors.Add("в конфиге mihomo нет ни серверов в proxies, ни ссылок подписок в proxy-providers");
            }
        }

        return new(servers, providers, errors);
    }

    private static void ReadProxySequence(YamlSequenceNode proxies, List<ProxyServer> servers, List<string> errors)
    {
        foreach (var item in proxies.Children)
        {
            if (item is not YamlMappingNode rawMap)
                continue;

            var map = Flatten(rawMap);
            if (TryRead(map, out var server, out var problem))
                servers.Add(server!);
            else if (problem is not null)
                errors.Add(problem);
        }
    }

    private static void ReadProxyProviders(
        YamlMappingNode providersMap,
        List<ProxyServer> servers,
        List<MihomoProxyProvider> providers,
        List<string> errors,
        ref int fileOnlyProviders,
        ref int invalidUrlProviders)
    {
        var seenUrls = new HashSet<string>(StringComparer.Ordinal);
        var flattenedRoot = Flatten(providersMap);

        foreach (var (providerName, node) in flattenedRoot)
        {
            if (node is not YamlMappingNode rawProvider)
                continue;

            var map = Flatten(rawProvider);
            var type = Text(map, "type")?.ToLowerInvariant();

            // Встроенный провайдер (type: inline + payload: [...]) содержит готовые серверы прямо в файле.
            if (type == "inline" && map.TryGetValue("payload", out var payloadNode) && payloadNode is YamlSequenceNode inlineSeq)
            {
                ReadProxySequence(inlineSeq, servers, errors);
                continue;
            }

            var rawUrl = Text(map, "url");
            if (string.IsNullOrEmpty(rawUrl))
            {
                if (type == "file" || !string.IsNullOrEmpty(Text(map, "path")))
                    fileOnlyProviders++;
                continue;
            }

            if (type is not (null or "" or "http" or "https"))
            {
                fileOnlyProviders++;
                continue;
            }

            if (SubscriptionClient.IsEncryptedHapp(rawUrl))
            {
                errors.Add($"{providerName}: {SubscriptionClient.EncryptedHappMessage}");
                continue;
            }

            if (rawUrl.Contains(' ') || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            {
                invalidUrlProviders++;
                continue;
            }

            var unwrapped = SubscriptionClient.Unwrap(uri);
            if ((unwrapped.Scheme != Uri.UriSchemeHttp && unwrapped.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrEmpty(unwrapped.Host))
            {
                invalidUrlProviders++;
                continue;
            }

            var normalized = unwrapped.AbsoluteUri;
            if (seenUrls.Add(normalized))
                providers.Add(new MihomoProxyProvider(providerName.Trim(), normalized));
        }
    }

    private static bool TryLoadYamlRoot(string body, out YamlMappingNode? root, out string? error)
    {
        if (TryLoadYamlStream(body, out root, out error))
            return true;

        // Резервный проход: в собранных вручную YAML нередко встречаются дубли ключей
        // или нестрогий синтаксис в rules:/dns:/proxy-groups:, которые NetZapret не использует.
        // Вырезаем неиспользуемые корневые разделы, сохраняя proxies, proxy-providers и якоря.
        var sliced = ExtractRelevantSections(body);
        if (!string.IsNullOrWhiteSpace(sliced) && !string.Equals(sliced, body, StringComparison.Ordinal))
        {
            if (TryLoadYamlStream(sliced, out root, out _))
            {
                error = null;
                return true;
            }
        }

        return false;
    }

    private static bool TryLoadYamlStream(string text, out YamlMappingNode? root, out string? error)
    {
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            root = stream.Documents.Count > 0 ? stream.Documents[0].RootNode as YamlMappingNode : null;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is YamlException or InvalidOperationException or ArgumentException or FormatException)
        {
            root = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Оставляет корневые разделы <c>proxies</c>, <c>proxy-providers</c> и шаблоны якорей,
    /// пропуская неиспользуемые секции (<c>rules</c>, <c>dns</c>, <c>proxy-groups</c> и др.).
    /// </summary>
    internal static string ExtractRelevantSections(string body)
    {
        var clean = body.TrimStart('\uFEFF');
        var sb = new StringBuilder(Math.Min(clean.Length, 65_536));
        bool keeping = true;

        foreach (var raw in clean.Split('\n'))
        {
            var line = raw.TrimEnd('\r');

            if (line.Length == 0 || line[0] == '#')
            {
                if (keeping)
                    sb.Append(line).Append('\n');
                continue;
            }

            if (line is "---" or "...")
            {
                sb.Append(line).Append('\n');
                keeping = true;
                continue;
            }

            if (!char.IsWhiteSpace(line[0]) && line[0] != '-')
            {
                if (TryExtractRootKey(line, out var key))
                    keeping = !IgnoredRootSections.Contains(key);
                else
                    keeping = true;
            }

            if (keeping)
                sb.Append(line).Append('\n');
        }

        return sb.ToString();
    }

    private static bool TryExtractRootKey(string rawLine, out string key)
    {
        key = string.Empty;
        var line = rawLine.TrimEnd('\r');
        if (line.Length == 0 || line[0] == '#' || char.IsWhiteSpace(line[0]) || line[0] == '-')
            return false;

        if (line is "---" or "...")
            return false;

        int colon = line.IndexOf(':');
        if (colon <= 0)
            return false;

        // После «:» в корневом ключе YAML должен идти конец строки, пробел, таб, «[», «{», «#» или «&».
        if (colon + 1 < line.Length && line[colon + 1] is not (' ' or '\t' or '[' or '{' or '#' or '&'))
            return false;

        var rawKey = line[..colon].Trim();
        if (rawKey.Length >= 2 && ((rawKey[0] == '"' && rawKey[^1] == '"') || (rawKey[0] == '\'' && rawKey[^1] == '\'')))
            rawKey = rawKey[1..^1].Trim();

        if (rawKey.Length == 0)
            return false;

        key = rawKey;
        return true;
    }

    private static bool TryRead(Dictionary<string, YamlNode> map, out ProxyServer? server, out string? problem)
    {
        server = null;
        problem = null;

        var type = Text(map, "type")?.ToLowerInvariant();
        if (string.IsNullOrEmpty(type))
            return false;

        // Служебные псевдо-выходы Clash/mihomo — не серверы.
        if (type is "direct" or "reject" or "reject-drop" or "pass" or "compatible" or "dns")
            return false;

        var tag = Text(map, "name") ?? Text(map, "server") ?? type;
        var host = Text(map, "server") ?? string.Empty;
        ushort port = PortOf(map, "port");

        // У WireGuard в mihomo адрес и порт узла могут лежать внутри списка peers[0].
        if (type == "wireguard" && (string.IsNullOrWhiteSpace(host) || port == 0))
        {
            if (FirstSubMap(map, "peers") is { } firstPeer)
            {
                if (string.IsNullOrWhiteSpace(host))
                    host = Text(firstPeer, "server") ?? string.Empty;
                if (port == 0)
                    port = PortOf(firstPeer, "port");
            }
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            problem = $"{tag}: у {type} нет адреса server";
            return false;
        }

        if (port == 0 && type != "hysteria2")
        {
            problem = $"{tag}: у {type} не задан порт";
            return false;
        }

        switch (type)
        {
            case "vless":
                return ReadVless(map, tag, host, port, out server, out problem);
            case "vmess":
                return ReadVmess(map, tag, host, port, out server, out problem);
            case "trojan":
                return ReadTrojan(map, tag, host, port, out server, out problem);
            case "ss":
            case "shadowsocks":
                return ReadShadowsocks(map, tag, host, port, out server, out problem);
            case "hysteria2":
                return ReadHysteria2(map, tag, host, port, out server, out problem);
            case "hysteria":
                return ReadHysteria(map, tag, host, port, out server, out problem);
            case "tuic":
                return ReadTuic(map, tag, host, port, out server, out problem);
            case "anytls":
                return ReadAnyTls(map, tag, host, port, out server, out problem);
            case "wireguard":
                return ReadWireGuard(map, tag, host, port, out server, out problem);
            case "socks5":
            case "socks":
                return ReadSocks(map, tag, host, port, out server, out problem);
            case "http":
                return ReadHttp(map, tag, host, port, defaultTls: false, out server, out problem);
            case "https":
                return ReadHttp(map, tag, host, port, defaultTls: true, out server, out problem);
            default:
                problem = $"{tag}: неподдерживаемый тип mihomo «{type}»";
                return false;
        }
    }

    private static bool ReadVless(Dictionary<string, YamlNode> map, string tag, string host, ushort port,
        out ProxyServer? server, out string? problem)
    {
        var uuid = Text(map, "uuid");
        if (string.IsNullOrEmpty(uuid))
        {
            server = null;
            problem = $"{tag}: у vless нет uuid";
            return false;
        }

        var flow = Text(map, "flow");
        var (security, sni, pbk, sid, mlkemHint, ech) = ReadTlsAndReality(map, defaultTls: false);
        var (transport, path, hostHeader, serviceName, xhttpMode, xhttpOptions) = ReadTransport(map);

        server = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = tag,
            Host = host,
            Port = port,
            Credential = uuid,
            Flow = flow,
            Encryption = Text(map, "encryption"),
            PacketEncoding = VlessPacketEncoding.Normalize(
                Text(map, "packet-encoding") ?? Text(map, "packet_encoding") ?? Text(map, "packetEncoding")),
            Transport = transport,
            TransportRefusal = StreamTransports.Problem(transport, flow: flow),
            Path = path,
            HostHeader = hostHeader,
            ServiceName = serviceName,
            XhttpMode = xhttpMode,
            XhttpOptions = xhttpOptions,
            Security = security,
            Sni = sni,
            RealityPublicKey = pbk,
            RealityShortId = sid,
            RealityMlkemHint = mlkemHint,
            EchConfig = ech,
            Fingerprint = ReadClientFingerprint(map),
            Alpn = List(map, "alpn"),
            AllowInsecure = ReadAllowInsecure(map),
        };
        problem = null;
        return true;
    }

    private static bool ReadVmess(Dictionary<string, YamlNode> map, string tag, string host, ushort port,
        out ProxyServer? server, out string? problem)
    {
        var uuid = Text(map, "uuid");
        if (string.IsNullOrEmpty(uuid))
        {
            server = null;
            problem = $"{tag}: у vmess нет uuid";
            return false;
        }

        var (security, sni, pbk, sid, mlkemHint, ech) = ReadTlsAndReality(map, defaultTls: false);
        var (transport, path, hostHeader, serviceName, xhttpMode, xhttpOptions) = ReadTransport(map);

        server = new ProxyServer
        {
            Protocol = ProxyProtocol.Vmess,
            Tag = tag,
            Host = host,
            Port = port,
            Credential = uuid,
            AlterId = Math.Max(0, Int(map, "alterId") ?? Int(map, "alter-id") ?? 0),
            Method = Text(map, "cipher"),
            Transport = transport,
            TransportRefusal = StreamTransports.Problem(transport),
            Path = path,
            HostHeader = hostHeader,
            ServiceName = serviceName,
            XhttpMode = xhttpMode,
            XhttpOptions = xhttpOptions,
            Security = security,
            Sni = sni,
            RealityPublicKey = pbk,
            RealityShortId = sid,
            RealityMlkemHint = mlkemHint,
            EchConfig = ech,
            Fingerprint = ReadClientFingerprint(map),
            Alpn = List(map, "alpn"),
            AllowInsecure = ReadAllowInsecure(map),
        };
        problem = null;
        return true;
    }

    private static bool ReadTrojan(Dictionary<string, YamlNode> map, string tag, string host, ushort port,
        out ProxyServer? server, out string? problem)
    {
        var password = Text(map, "password");
        if (string.IsNullOrEmpty(password))
        {
            server = null;
            problem = $"{tag}: у trojan нет password";
            return false;
        }

        var (security, sni, pbk, sid, mlkemHint, ech) = ReadTlsAndReality(map, defaultTls: true);
        var (transport, path, hostHeader, serviceName, xhttpMode, xhttpOptions) = ReadTransport(map);

        server = new ProxyServer
        {
            Protocol = ProxyProtocol.Trojan,
            Tag = tag,
            Host = host,
            Port = port,
            Credential = password,
            Transport = transport,
            TransportRefusal = StreamTransports.Problem(transport),
            Path = path,
            HostHeader = hostHeader,
            ServiceName = serviceName,
            XhttpMode = xhttpMode,
            XhttpOptions = xhttpOptions,
            Security = security,
            Sni = sni,
            RealityPublicKey = pbk,
            RealityShortId = sid,
            RealityMlkemHint = mlkemHint,
            EchConfig = ech,
            Fingerprint = ReadClientFingerprint(map),
            Alpn = List(map, "alpn"),
            AllowInsecure = ReadAllowInsecure(map),
        };
        problem = null;
        return true;
    }

    private static bool ReadShadowsocks(Dictionary<string, YamlNode> map, string tag, string host, ushort port,
        out ProxyServer? server, out string? problem)
    {
        var method = Text(map, "cipher");
        var password = Text(map, "password") ?? string.Empty;
        if (string.IsNullOrEmpty(method))
        {
            server = null;
            problem = $"{tag}: у ss нет cipher";
            return false;
        }

        server = new ProxyServer
        {
            Protocol = ProxyProtocol.Shadowsocks,
            Tag = tag,
            Host = host,
            Port = port,
            Method = method,
            Credential = password,
            Transport = "tcp",
            Security = "none",
        };
        problem = null;
        return true;
    }

    private static bool ReadHysteria2(Dictionary<string, YamlNode> map, string tag, string host, ushort port,
        out ProxyServer? server, out string? problem)
    {
        var password = Text(map, "password") ?? Text(map, "auth");
        if (string.IsNullOrEmpty(password))
        {
            server = null;
            problem = $"{tag}: у hysteria2 нет password";
            return false;
        }

        var portsRaw = Text(map, "ports") ?? (List(map, "ports") is { Count: > 0 } portsList ? string.Join(",", portsList) : null);
        var hopPorts = PortHopping.Normalize(portsRaw);
        if (port == 0 && hopPorts is not null)
            port = PortHopping.First(hopPorts);

        if (port == 0)
        {
            server = null;
            problem = $"{tag}: у hysteria2 не задан порт";
            return false;
        }

        server = new ProxyServer
        {
            Protocol = ProxyProtocol.Hysteria2,
            Tag = tag,
            Host = host,
            Port = port,
            Credential = password,
            Transport = "udp",
            Security = "tls",
            Sni = Text(map, "sni") ?? Text(map, "servername") ?? Text(map, "server-name"),
            Alpn = List(map, "alpn"),
            AllowInsecure = ReadAllowInsecure(map),
            ObfsType = Text(map, "obfs"),
            ObfsPassword = Text(map, "obfs-password") ?? Text(map, "obfs_password"),
            HopPorts = hopPorts,
            UpMbps = ParseMbps(Text(map, "up")),
            DownMbps = ParseMbps(Text(map, "down")),
        };
        problem = null;
        return true;
    }

    private static bool ReadHysteria(Dictionary<string, YamlNode> map, string tag, string host, ushort port,
        out ProxyServer? server, out string? problem)
    {
        var auth = Text(map, "auth-str") ?? Text(map, "auth_str") ?? Text(map, "auth") ?? string.Empty;
        int up = ParseMbps(Text(map, "up"));
        int down = ParseMbps(Text(map, "down"));

        server = new ProxyServer
        {
            Protocol = ProxyProtocol.Hysteria,
            Tag = tag,
            Host = host,
            Port = port,
            Credential = auth,
            Transport = "udp",
            Security = "tls",
            Sni = Text(map, "sni") ?? Text(map, "servername") ?? Text(map, "server-name"),
            Alpn = List(map, "alpn"),
            AllowInsecure = ReadAllowInsecure(map),
            ObfsPassword = Text(map, "obfs"),
            UpMbps = up > 0 ? up : 50,
            DownMbps = down > 0 ? down : 200,
        };
        problem = null;
        return true;
    }

    private static bool ReadTuic(Dictionary<string, YamlNode> map, string tag, string host, ushort port,
        out ProxyServer? server, out string? problem)
    {
        var uuid = Text(map, "uuid");
        if (string.IsNullOrEmpty(uuid))
        {
            server = null;
            problem = $"{tag}: у tuic нет uuid";
            return false;
        }

        server = new ProxyServer
        {
            Protocol = ProxyProtocol.Tuic,
            Tag = tag,
            Host = host,
            Port = port,
            Credential = uuid,
            Password = Text(map, "password"),
            Transport = "udp",
            Security = "tls",
            Sni = Text(map, "sni") ?? Text(map, "servername") ?? Text(map, "server-name"),
            Alpn = List(map, "alpn"),
            AllowInsecure = ReadAllowInsecure(map),
            CongestionControl = Text(map, "congestion-controller")?.ToLowerInvariant() is "bbr" or "cubic" or "new_reno"
                ? Text(map, "congestion-controller")!.ToLowerInvariant()
                : null,
            UdpRelayMode = Text(map, "udp-relay-mode")?.ToLowerInvariant() is "native" or "quic"
                ? Text(map, "udp-relay-mode")!.ToLowerInvariant()
                : null,
        };
        problem = null;
        return true;
    }

    private static bool ReadAnyTls(Dictionary<string, YamlNode> map, string tag, string host, ushort port,
        out ProxyServer? server, out string? problem)
    {
        var password = Text(map, "password");
        if (string.IsNullOrEmpty(password))
        {
            server = null;
            problem = $"{tag}: у anytls нет password";
            return false;
        }

        server = new ProxyServer
        {
            Protocol = ProxyProtocol.AnyTls,
            Tag = tag,
            Host = host,
            Port = port,
            Credential = password,
            Transport = "tcp",
            Security = "tls",
            Sni = Text(map, "sni") ?? Text(map, "servername") ?? Text(map, "server-name"),
            Fingerprint = ReadClientFingerprint(map),
            Alpn = List(map, "alpn"),
            AllowInsecure = ReadAllowInsecure(map),
        };
        problem = null;
        return true;
    }

    private static bool ReadWireGuard(Dictionary<string, YamlNode> map, string tag, string host, ushort port,
        out ProxyServer? server, out string? problem)
    {
        var firstPeer = FirstSubMap(map, "peers");
        var privateKey = Text(map, "private-key") ?? Text(map, "private_key");
        var publicKey = Text(map, "public-key") ?? Text(map, "public_key")
            ?? (firstPeer is not null ? Text(firstPeer, "public-key") ?? Text(firstPeer, "public_key") : null);
        if (string.IsNullOrEmpty(privateKey) || string.IsNullOrEmpty(publicKey))
        {
            server = null;
            problem = $"{tag}: у wireguard нет private-key или public-key";
            return false;
        }

        var local = new List<string>();
        foreach (var addr in List(map, "ip"))
            local.AddRange(WireGuardConf.Addresses(addr));
        foreach (var addr in List(map, "ipv6"))
            local.AddRange(WireGuardConf.Addresses(addr));

        if (local.Count == 0)
        {
            server = null;
            problem = $"{tag}: у wireguard не указан локальный ip/ipv6";
            return false;
        }

        string? amneziaOptions = null;
        var awgSource = SubMap(map, "amnezia-wg-option") ?? SubMap(map, "amnezia_wg_option") ?? map;
        try
        {
            amneziaOptions = AmneziaSettings.From(key =>
                Text(awgSource, key) ?? Text(awgSource, key.Replace('_', '-')));
        }
        catch (FormatException ex)
        {
            server = null;
            problem = $"{tag}: {ex.Message}";
            return false;
        }

        int rawMtu = Int(map, "mtu") ?? 1280;
        int mtu = rawMtu is >= 576 and <= 9000 ? rawMtu : 1280;
        int keepalive = Int(map, "persistent-keepalive")
            ?? (firstPeer is not null ? Int(firstPeer, "persistent-keepalive") : null)
            ?? 30;

        server = new ProxyServer
        {
            Protocol = ProxyProtocol.Wireguard,
            Tag = tag,
            Host = host,
            Port = port,
            Credential = privateKey,
            PeerPublicKey = publicKey,
            PreSharedKey = Text(map, "pre-shared-key") ?? Text(map, "preshared-key")
                ?? (firstPeer is not null ? Text(firstPeer, "pre-shared-key") ?? Text(firstPeer, "preshared-key") : null),
            AmneziaOptions = amneziaOptions,
            LocalAddresses = local,
            Mtu = mtu,
            KeepaliveSeconds = keepalive is >= 0 and <= 3600 ? keepalive : 30,
            Transport = "udp",
            Security = "none",
        };
        problem = null;
        return true;
    }

    private static bool ReadSocks(Dictionary<string, YamlNode> map, string tag, string host, ushort port,
        out ProxyServer? server, out string? problem)
    {
        server = new ProxyServer
        {
            Protocol = ProxyProtocol.Socks,
            Tag = tag,
            Host = host,
            Port = port,
            Credential = Text(map, "username") ?? string.Empty,
            Password = Text(map, "password"),
            SocksVersion = "5",
            Transport = "tcp",
            Security = Bool(map, "tls") ? "tls" : "none",
            Sni = Text(map, "sni") ?? Text(map, "servername") ?? Text(map, "server-name"),
            AllowInsecure = ReadAllowInsecure(map),
        };
        problem = null;
        return true;
    }

    private static bool ReadHttp(Dictionary<string, YamlNode> map, string tag, string host, ushort port,
        bool defaultTls, out ProxyServer? server, out string? problem)
    {
        bool tls = map.ContainsKey("tls") ? Bool(map, "tls") : defaultTls;
        server = new ProxyServer
        {
            Protocol = ProxyProtocol.Http,
            Tag = tag,
            Host = host,
            Port = port,
            Credential = Text(map, "username") ?? string.Empty,
            Password = Text(map, "password"),
            Transport = "tcp",
            Security = tls ? "tls" : "none",
            Sni = Text(map, "sni") ?? Text(map, "servername") ?? Text(map, "server-name"),
            AllowInsecure = ReadAllowInsecure(map),
        };
        problem = null;
        return true;
    }

    private static string? ReadClientFingerprint(Dictionary<string, YamlNode> map)
    {
        if ((Text(map, "client-fingerprint") ?? Text(map, "client_fingerprint")) is { } cfp)
            return cfp;

        // Часть панелей по ошибке пишет uTLS-отпечаток в fingerprint вместо client-fingerprint.
        // SHA-256 сертификата сюда не берём — он относится к проверке сертификата, а не к uTLS.
        if (Text(map, "fingerprint") is { } fp && KnownUtlsFingerprints.Contains(fp))
            return fp.ToLowerInvariant();

        return null;
    }

    private static bool ReadAllowInsecure(Dictionary<string, YamlNode> map) =>
        Bool(map, "skip-cert-verify")
        || Bool(map, "skip_cert_verify")
        || Bool(map, "allow-insecure")
        || Bool(map, "allow_insecure")
        || Bool(map, "insecure");

    private static (string Security, string? Sni, string? PublicKey, string? ShortId, bool MlkemHint, string? Ech) ReadTlsAndReality(
        Dictionary<string, YamlNode> map, bool defaultTls)
    {
        string? sni = Text(map, "servername") ?? Text(map, "sni") ?? Text(map, "server-name");

        if ((SubMap(map, "reality-opts") ?? SubMap(map, "reality_opts")) is { } reality
            && (Text(reality, "public-key") ?? Text(reality, "public_key")) is { Length: > 0 } pbk)
        {
            bool mlkem = Bool(reality, "support-x25519mlkem768")
                || Bool(reality, "support_x25519mlkem768")
                || !string.IsNullOrWhiteSpace(Text(reality, "mldsa65-verify"))
                || !string.IsNullOrWhiteSpace(Text(reality, "mldsa65_verify"))
                || !string.IsNullOrWhiteSpace(Text(reality, "pqv"));
            return ("reality", sni, pbk, Text(reality, "short-id") ?? Text(reality, "short_id"), mlkem, null);
        }

        string? ech = null;
        if ((SubMap(map, "ech-opts") ?? SubMap(map, "ech_opts")) is { } echOpts && Bool(echOpts, "enable"))
            ech = Text(echOpts, "config") ?? Text(echOpts, "ech-config") ?? "true";

        bool tls = map.ContainsKey("tls") ? Bool(map, "tls") : defaultTls;
        return (tls ? "tls" : "none", sni, null, null, false, ech);
    }

    private static (string Transport, string? Path, string? HostHeader, string? ServiceName, string? XhttpMode, string? XhttpOptions)
        ReadTransport(Dictionary<string, YamlNode> map)
    {
        var transport = StreamTransports.Normalize(Text(map, "network"));
        string? path = null;
        string? hostHeader = null;
        string? serviceName = null;
        string? xhttpMode = null;
        string? xhttpOptions = null;

        switch (transport)
        {
            case "ws":
                if ((SubMap(map, "ws-opts") ?? SubMap(map, "ws_opts")) is { } ws)
                {
                    path = Text(ws, "path");
                    hostHeader = HeaderHost(ws);
                }
                else
                {
                    // Старые ключи Clash до появления ws-opts.
                    path = Text(map, "ws-path");
                    if (SubMap(map, "ws-headers") is { } wsHeaders)
                        hostHeader = FirstOf(wsHeaders, "Host") ?? FirstOf(wsHeaders, "host");
                }
                break;

            case "grpc":
                if ((SubMap(map, "grpc-opts") ?? SubMap(map, "grpc_opts")) is { } grpc)
                {
                    serviceName = Text(grpc, "grpc-service-name")
                        ?? Text(grpc, "service-name")
                        ?? Text(grpc, "serviceName");
                }
                break;

            case "http":
                if ((SubMap(map, "h2-opts") ?? SubMap(map, "h2_opts")) is { } h2)
                {
                    path = Text(h2, "path");
                    hostHeader = FirstOf(h2, "host") ?? HeaderHost(h2);
                }
                else if ((SubMap(map, "http-opts") ?? SubMap(map, "http_opts")) is { } http)
                {
                    path = FirstOf(http, "path");
                    hostHeader = HeaderHost(http);
                }
                break;

            case "httpupgrade":
                if ((SubMap(map, "httpupgrade-opts") ?? SubMap(map, "httpupgrade_opts")) is { } hu)
                {
                    path = Text(hu, "path");
                    hostHeader = Text(hu, "host") ?? HeaderHost(hu);
                }
                break;

            case "xhttp":
                if ((SubMap(map, "xhttp-opts") ?? SubMap(map, "xhttp_opts") ?? SubMap(map, "splithttp-opts")) is { } xhttp)
                {
                    path = Text(xhttp, "path");
                    hostHeader = Text(xhttp, "host") ?? HeaderHost(xhttp);
                    xhttpMode = XhttpSettings.Mode(Text(xhttp, "mode"));
                    xhttpOptions = ReadXhttpOptions(xhttp);
                }
                break;
        }

        return (transport, path, hostHeader, serviceName, xhttpMode, xhttpOptions);
    }

    private static string? ReadXhttpOptions(Dictionary<string, YamlNode> xhttp)
    {
        // В mihomo параметры XHTTP встречаются и в kebab-case (x-padding-bytes), и в camelCase (xPaddingBytes),
        // и внутри вложенного блока extra. Переводим в JSON и прогоняем через XhttpSettings.
        var json = ToJsonObject(xhttp, normalizeKebabToCamel: true, depth: 0);
        if (json is null || json.Count == 0)
            return null;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json.ToJsonString());
            return XhttpSettings.FromXraySection(doc.RootElement);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static JsonObject? ToJsonObject(Dictionary<string, YamlNode> map, bool normalizeKebabToCamel, int depth)
    {
        if (depth > 4)
            return null;

        var obj = new JsonObject();
        foreach (var (rawKey, node) in map)
        {
            var key = normalizeKebabToCamel ? KebabToCamel(rawKey) : rawKey;
            if (ToJsonNode(node, normalizeKebabToCamel, depth + 1) is { } converted)
                obj[key] = converted;
        }

        return obj;
    }

    private static JsonNode? ToJsonNode(YamlNode node, bool normalizeKebabToCamel, int depth)
    {
        if (depth > 5)
            return null;

        switch (node)
        {
            case YamlScalarNode { Value: { } text }:
                if (bool.TryParse(text, out bool b))
                    return JsonValue.Create(b);
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                    return JsonValue.Create(l);
                return JsonValue.Create(text);

            case YamlMappingNode mapNode:
                return ToJsonObject(Flatten(mapNode), normalizeKebabToCamel, depth);

            case YamlSequenceNode seqNode:
                var arr = new JsonArray();
                foreach (var child in seqNode.Children)
                {
                    if (ToJsonNode(child, normalizeKebabToCamel, depth + 1) is { } item)
                        arr.Add(item);
                }
                return arr;

            default:
                return null;
        }
    }

    private static string KebabToCamel(string key)
    {
        if (key.Equals("no-grpc-header", StringComparison.OrdinalIgnoreCase))
            return "noGRPCHeader";
        if (key.Equals("no-sse-header", StringComparison.OrdinalIgnoreCase))
            return "noSSEHeader";
        if (key.Equals("uplink-http-method", StringComparison.OrdinalIgnoreCase))
            return "uplinkHTTPMethod";

        if (!key.Contains('-') && !key.Contains('_'))
            return key;

        var sb = new StringBuilder(key.Length);
        bool upperNext = false;
        foreach (char c in key)
        {
            if (c is '-' or '_')
            {
                upperNext = sb.Length > 0;
                continue;
            }

            sb.Append(upperNext ? char.ToUpperInvariant(c) : c);
            upperNext = false;
        }

        return sb.ToString();
    }

    private static string? HeaderHost(Dictionary<string, YamlNode> opts) =>
        SubMap(opts, "headers") is { } headers
            ? FirstOf(headers, "Host") ?? FirstOf(headers, "host")
            : null;

    /// <summary>Разворачивает YAML-слияние <c>&lt;&lt;: *anchor</c>, если оно есть в записи.</summary>
    private static Dictionary<string, YamlNode> Flatten(YamlMappingNode node)
    {
        int budget = 256;
        return Flatten(node, new HashSet<YamlNode>(ReferenceEqualityComparer.Instance), 0, ref budget);
    }

    private static Dictionary<string, YamlNode> Flatten(
        YamlMappingNode node,
        HashSet<YamlNode> visited,
        int depth,
        ref int budget)
    {
        var result = new Dictionary<string, YamlNode>(StringComparer.OrdinalIgnoreCase);

        // Защита от циклов и экспоненциального раздувания DAG-якорей («billion laughs»).
        if (depth > 16 || budget <= 0 || !visited.Add(node))
            return result;

        budget--;

        try
        {
            if (TryGet(node, "<<", out var merged))
            {
                if (merged is YamlMappingNode single)
                {
                    foreach (var kv in Flatten(single, visited, depth + 1, ref budget))
                        result[kv.Key] = kv.Value;
                }
                else if (merged is YamlSequenceNode seq)
                {
                    foreach (var child in seq.Children.OfType<YamlMappingNode>())
                    {
                        if (budget <= 0)
                            break;

                        foreach (var kv in Flatten(child, visited, depth + 1, ref budget))
                            result[kv.Key] = kv.Value;
                    }
                }
            }

            foreach (var entry in node.Children)
            {
                if (entry.Key is YamlScalarNode { Value: { Length: > 0 } key } && key != "<<")
                    result[key] = entry.Value;
            }
        }
        finally
        {
            visited.Remove(node);
        }

        return result;
    }

    private static bool TryGet(YamlMappingNode map, string key, out YamlNode? value)
    {
        foreach (var entry in map.Children)
        {
            if (entry.Key is YamlScalarNode { Value: { } k } && k.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                value = entry.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static Dictionary<string, YamlNode>? SubMap(Dictionary<string, YamlNode> map, string key) =>
        map.TryGetValue(key, out var node) && node is YamlMappingNode sub ? Flatten(sub) : null;

    private static Dictionary<string, YamlNode>? FirstSubMap(Dictionary<string, YamlNode> map, string key) =>
        map.TryGetValue(key, out var node) && node is YamlSequenceNode seq
        && seq.Children.OfType<YamlMappingNode>().FirstOrDefault() is { } first
            ? Flatten(first)
            : null;

    private static string? Text(Dictionary<string, YamlNode> map, string key) =>
        map.TryGetValue(key, out var node) && node is YamlScalarNode { Value: { } val } && val.Trim().Length > 0
            ? val.Trim()
            : null;

    private static string? FirstOf(Dictionary<string, YamlNode> map, string key)
    {
        if (!map.TryGetValue(key, out var node))
            return null;

        if (node is YamlScalarNode { Value: { } scalar } && scalar.Trim().Length > 0)
            return scalar.Trim();

        if (node is YamlSequenceNode seq)
        {
            foreach (var child in seq.Children)
            {
                if (child is YamlScalarNode { Value: { } s } && s.Trim().Length > 0)
                    return s.Trim();
            }
        }

        return null;
    }

    private static IReadOnlyList<string> List(Dictionary<string, YamlNode> map, string key)
    {
        if (!map.TryGetValue(key, out var node))
            return Array.Empty<string>();

        if (node is YamlSequenceNode seq)
        {
            return seq.Children
                .OfType<YamlScalarNode>()
                .Select(n => n.Value?.Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .Cast<string>()
                .ToList();
        }

        if (node is YamlScalarNode { Value: { } scalar } && scalar.Trim().Length > 0)
            return [scalar.Trim()];

        return Array.Empty<string>();
    }

    private static bool Bool(Dictionary<string, YamlNode> map, string key) =>
        Text(map, key) is { } val && (val.Equals("true", StringComparison.OrdinalIgnoreCase) || val == "1");

    private static int? Int(Dictionary<string, YamlNode> map, string key) =>
        Text(map, key) is { } val && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
            ? n
            : null;

    private static ushort PortOf(Dictionary<string, YamlNode> map, string key) =>
        Text(map, key) is { } val && ushort.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out ushort p)
            ? p
            : (ushort)0;

    /// <summary>Из строк вида <c>100 Mbps</c> или <c>50</c> берёт число Мбит/с.</summary>
    private static int ParseMbps(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return 0;

        var match = DigitsRegex.Match(value);
        return match.Success && int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int n)
            ? n
            : 0;
    }
}

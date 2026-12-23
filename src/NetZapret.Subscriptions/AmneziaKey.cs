using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NetZapret.Subscriptions;

/// <summary>
/// Ключ AmneziaVPN <c>vpn://…</c> — в серверы WireGuard и AmneziaWG.
/// </summary>
/// <remarks>
/// <para>
/// Обсуждение №40 (27.10): «Поделиться» в AmneziaVPN по умолчанию выдаёт
/// не файл .conf, а свой ключ <c>vpn://</c>, и вставить его было некуда —
/// схемы такой разбор ссылок не знал. Внутри — base64url от <c>qCompress</c>
/// Qt (четыре байта длины big-endian и поток zlib), под ним JSON сервера:
/// <c>containers</c> по протоколу, у каждого <c>last_config</c> строкой.
/// Клиент Amnezia читает и несжатый JSON — так же и здесь.
/// </para>
/// <para>
/// Берутся WireGuard и AmneziaWG: у них в <c>last_config</c> лежит готовый
/// текст .conf (поле <c>config</c>), и дальше он идёт тем же путём, что
/// файл (<see cref="WireGuardConf"/>). Без текста — собирается из полей
/// ключа (<c>client_priv_key</c>, <c>server_pub_key</c>…). XRay, OpenVPN,
/// Cloak в ключе пропускаются с объяснением: ссылки для них из ключа
/// не построить, а для XRay в «Поделиться» есть свой формат.
/// </para>
/// <para>
/// Ключ — пароль: в сообщениях об ошибках его текста нет.
/// </para>
/// </remarks>
public static class AmneziaKey
{
    public const string Scheme = "vpn://";

    /// <summary>
    /// Предел распакованного ключа. Настоящий — несколько килобайт; предел
    /// не даёт вставленному мусору с огромной длиной в заголовке съесть память.
    /// </summary>
    private const int MaxUnpacked = 4 * 1024 * 1024;

    /// <summary>Протоколы, которые в ключе бывают, а серверами у нас не становятся.</summary>
    private static readonly Dictionary<string, string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        ["xray"] = "XRay",
        ["openvpn"] = "OpenVPN",
        ["cloak"] = "Cloak",
        ["shadowsocks"] = "Shadowsocks",
        ["ikev2"] = "IKEv2",
        ["sftp"] = "SFTP",
        ["socks5proxy"] = "SOCKS5",
    };

    private static readonly string[] AmneziaFields =
        ["Jc", "Jmin", "Jmax", "S1", "S2", "S3", "S4", "H1", "H2", "H3", "H4", "I1", "I2", "I3", "I4", "I5"];

    /// <summary>Есть ли во вставленном ключ Amnezia.</summary>
    public static bool Looks(string text) => text.Contains(Scheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>Ключи <c>vpn://</c> из текста — по одному на строку или через пробел.</summary>
    public static IReadOnlyList<string> Find(string text) =>
        text.Split(['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <param name="key">Ключ целиком, со схемой.</param>
    /// <param name="name">Имя сервера; <c>null</c> — из описания ключа.</param>
    public static bool TryParse(string key, string? name, out IReadOnlyList<ProxyServer> servers, out string? error)
    {
        servers = [];
        error = null;

        try
        {
            servers = Parse(key, name);
            return true;
        }
        catch (FormatException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static List<ProxyServer> Parse(string key, string? name)
    {
        var root = Decode(key);
        var title = string.IsNullOrWhiteSpace(name) ? Text(root, "description") ?? Text(root, "hostName") : name.Trim();

        if (root["containers"] is not JsonArray { Count: > 0 } containers)
        {
            // У ключей Amnezia Premium и Free серверов внутри нет: клиент
            // получает их от закрытого шлюза Amnezia (libagw) по выданному доступу.
            bool serviceKey = root.ContainsKey("api_config")
                || root.ContainsKey("auth_data")
                || root.ContainsKey("api_endpoint")
                || root.ContainsKey("service_type")
                || root.ContainsKey("subscription");

            throw new FormatException(serviceKey
                ? "это ключ сервиса Amnezia (Premium или Free) — внутри нет готового конфига сервера, он работает только в официальном приложении AmneziaVPN"
                : "в ключе vpn:// нет ни одного сервера");
        }

        var servers = new List<ProxyServer>();
        var skipped = new SortedSet<string>(StringComparer.Ordinal);
        string? problem = null;

        foreach (var container in containers.OfType<JsonObject>())
        {
            foreach (var (protocol, value) in container)
            {
                if (value is not JsonObject settings)
                    continue;

                if (protocol.Equals("wireguard", StringComparison.OrdinalIgnoreCase)
                    || protocol.Equals("awg", StringComparison.OrdinalIgnoreCase))
                {
                    if (Server(settings, root, title, out var server, out var why))
                        servers.Add(server!);
                    else
                        problem ??= why;
                }
                else if (Skipped.TryGetValue(protocol, out var shown))
                {
                    skipped.Add(shown);
                }
            }
        }

        if (servers.Count > 1)
        {
            // Два протокола на одном сервере — одно имя у обоих путало бы.
            servers = servers.Select(s => s with { Tag = $"{s.Tag} — {s.ProtocolName}" }).ToList();
        }

        if (servers.Count > 0)
            return servers;

        if (problem is not null)
            throw new FormatException(problem);

        throw new FormatException(skipped.Count > 0
            ? $"в ключе Amnezia только {string.Join(", ", skipped)} — из ключа NetZapret берёт WireGuard и AmneziaWG"
            : "в ключе vpn:// нет ни WireGuard, ни AmneziaWG");
    }

    private static bool Server(JsonObject settings, JsonObject root, string? title, out ProxyServer? server, out string? error)
    {
        server = null;
        error = "в ключе нет настроек подключения (last_config)";

        if (Text(settings, "last_config") is not { Length: > 0 } last)
            return false;

        // Старые ключи кладут в last_config сам текст .conf, новые — JSON
        // с ним в поле config и теми же значениями отдельными полями.
        // JSON отличается по первой скобке: «[Interface]» внутри него тоже
        // есть, и проверка на текст .conf приняла бы его за файл.
        if (!last.TrimStart().StartsWith('{') && WireGuardConf.Looks(last))
            return WireGuardConf.TryParse(last, title, out server, out error);

        JsonObject fields;

        try
        {
            fields = JsonNode.Parse(last) as JsonObject
                ?? throw new FormatException();
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            error = "настройки подключения в ключе не читаются";
            return false;
        }

        if (Text(fields, "config") is { } conf && WireGuardConf.Looks(conf))
            return WireGuardConf.TryParse(conf, title, out server, out error);

        return WireGuardConf.TryParse(Conf(fields, settings, root), title, out server, out error);
    }

    /// <summary>
    /// Текст .conf из полей ключа — когда готового текста в нём нет.
    /// </summary>
    /// <remarks>
    /// Недостающее поле не подставляется: разбор файла сам скажет, чего нет.
    /// Параметры маскировки ищутся и в <c>last_config</c>, и уровнем выше —
    /// клиент Amnezia хранит их в обоих местах.
    /// </remarks>
    private static string Conf(JsonObject fields, JsonObject settings, JsonObject root)
    {
        string? Field(string name) => Text(fields, name) ?? Text(settings, name);

        var text = new StringBuilder();
        text.AppendLine("[Interface]");
        Line(text, "PrivateKey", Field("client_priv_key"));
        Line(text, "Address", Field("client_ip"));
        Line(text, "MTU", Field("mtu"));

        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in AmneziaFields)
        {
            emitted.Add(key);
            Line(text, key, Field(key));
        }

        // AmneziaWG 3 (в JSON — через «_») движок знает; незнакомую маскировку —
        // тоже переносим: разбор файла её назовёт, а не потеряет. Ищем и в fields,
        // и в settings (клиент Amnezia хранит их в обоих местах).
        foreach (var source in new[] { fields, settings })
        {
            foreach (var (key, _) in source)
            {
                if (!emitted.Contains(key) && (AmneziaSettings.IsGeneration3(key) || AmneziaSettings.Unsupported([key]).Count > 0))
                {
                    emitted.Add(key);
                    Line(text, key, Text(source, key));
                }
            }
        }

        text.AppendLine("[Peer]");
        Line(text, "PublicKey", Field("server_pub_key"));
        Line(text, "PresharedKey", Field("psk_key"));
        Line(text, "PersistentKeepalive", Field("persistent_keep_alive"));

        var host = Field("hostName") ?? Text(root, "hostName");
        var port = Field("port");

        if (host is not null && port is not null)
        {
            var trimmedHost = host.Trim();
            var formattedHost = trimmedHost.StartsWith('[') || !trimmedHost.Contains(':')
                ? trimmedHost
                : $"[{trimmedHost}]";
            Line(text, "Endpoint", $"{formattedHost}:{port.Trim()}");
        }

        return text.ToString();
    }

    private static void Line(StringBuilder text, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        // Убираем переводы строк, чтобы значение из JSON не могло внедрить
        // лишние директивы или секции в собираемый файл WireGuard.
        var clean = value.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (clean.Length > 0)
            text.Append(key).Append(" = ").AppendLine(clean);
    }

    private static JsonObject Decode(string key)
    {
        var body = key.Trim();

        if (body.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            body = body[Scheme.Length..];

        // Ключи из Telegram и чатов нередко вставляют с переносами строк и пробелами.
        if (body.Any(char.IsWhiteSpace))
            body = string.Concat(body.Where(c => !char.IsWhiteSpace(c)));

        var text = body.TrimEnd('=').Replace('-', '+').Replace('_', '/');

        if (text.Length % 4 == 1)
            throw new FormatException("ключ vpn:// обрезан: так base64 не кончается");

        if (text.Length % 4 > 0)
            text = text.PadRight(text.Length + 4 - text.Length % 4, '=');

        byte[] bytes;

        try
        {
            bytes = Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            throw new FormatException("ключ vpn:// не читается: внутри не base64");
        }

        // Ни ключа, ни его кусков в причине нет: только размеры, место сбоя и
        // служебные байты формата (длина qCompress, заголовок zlib).
        var size = $"ключ из {body.Length} знаков, после base64 {bytes.Length} байт";
        var unpacked = Unpack(bytes, out var whyNotPacked);

        if (unpacked is not null)
        {
            return Json(unpacked, out var at) ?? throw new FormatException(
                $"ключ vpn:// не читается: {size}, распаковано {unpacked.Length} байт, но это не объект JSON{at}");
        }

        if (bytes.Length == 0)
            throw new FormatException($"ключ vpn:// не читается: {size}, пустое содержимое");

        return Json(bytes, out var plainAt) ?? throw new FormatException(
            $"ключ vpn:// не читается: {size}. Как сжатый — {whyNotPacked}; как простой JSON — "
            + (bytes[0] == (byte)'{' ? $"сбой{plainAt}" : $"первый байт {bytes[0]:X2}, а не «{{»"));
    }

    /// <summary>Объект JSON из байтов; не JSON — <c>null</c> и место сбоя для причины.</summary>
    private static JsonObject? Json(byte[] bytes, out string at)
    {
        at = string.Empty;

        try
        {
            return JsonNode.Parse(bytes) as JsonObject;
        }
        catch (JsonException ex)
        {
            at = ex.BytePositionInLine is { } position
                ? $" (сбой на {(ex.LineNumber ?? 0) + 1}-й строке, {position + 1}-м байте)"
                : string.Empty;

            return null;
        }
    }

    /// <summary>
    /// <c>qUncompress</c> Qt (длина big-endian и поток zlib) либо новый формат Amnezia
    /// с сигнатурой <c>00 00 00 FF</c> (без длины, zlib до конца потока); <c>null</c> — не сжато, и почему.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Почему — словами для человека (обсуждение №48, 31.10): его ключ не прочёлся
    /// с общим «ни сжатого, ни простого JSON», а сам ключ — пароль, и просить
    /// его нельзя. Разный сбой — разная беда: длина в заголовке не та — это не
    /// qCompress; распаковалось меньше заявленного — ключ обрезан при копировании
    /// (вставка разбивает его по переносам строк).
    /// </para>
    /// <para>
    /// Сигнатура <c>00 00 00 FF</c> (<c>AMNEZIA_CONFIG_SIGNATURE</c> в <c>apiUtils.cpp</c>
    /// клиента AmneziaVPN, выпуск 07.12, issue #94): клиент отрезает 4 байта длины
    /// у <c>qCompress</c> и ставит на их место <c>00 00 00 FF</c>. Прежде <see cref="Unpack"/>
    /// читал это как длину 255, обрывал распаковку на 255-м байте и падал с «не объект JSON»
    /// ещё до проверки на ключ Amnezia Premium/Free. Распаковка до конца потока безопасно
    /// покрывает и обычный 255-байтный <c>qCompress</c>.
    /// </para>
    /// </remarks>
    private static byte[]? Unpack(byte[] bytes, out string why)
    {
        if (bytes.Length < 6)
        {
            why = "для сжатого слишком короткий";
            return null;
        }

        long length = (long)bytes[0] << 24 | (long)bytes[1] << 16 | (long)bytes[2] << 8 | bytes[3];
        bool signature = length == 0xFF;

        if (length is 0 or > MaxUnpacked)
        {
            why = $"в заголовке длина {length}, так qCompress не пишет";
            return null;
        }

        if (bytes[4] != 0x78)
        {
            why = $"заявлено {length} байт, но после длины {bytes[4]:X2} {bytes[5]:X2}, а поток zlib начинается с 78";
            return null;
        }

        if (signature)
            return UnpackToEnd(bytes, out why);

        // Распаковываем порциями, не выделяя сразу буфер на заявленную длину (до 4 МБ):
        // битый или поддельный заголовок не тратит мегабайты памяти до отказа zlib.
        using var output = new MemoryStream((int)Math.Min(length, 8192));
        var buffer = new byte[8192];
        int read = 0;

        try
        {
            using var zlib = new ZLibStream(new MemoryStream(bytes, 4, bytes.Length - 4), CompressionMode.Decompress);

            while (read < length)
            {
                int toRead = (int)Math.Min(buffer.Length, length - read);
                int got = zlib.Read(buffer, 0, toRead);

                if (got == 0)
                    break;

                output.Write(buffer, 0, got);
                read += got;
            }
        }
        catch (InvalidDataException)
        {
            why = $"заявлено {length} байт, поток zlib битый после {read}";
            return null;
        }

        if (read < length)
        {
            why = $"распаковано {read} из заявленных {length} байт — ключ, похоже, обрезан";
            return null;
        }

        why = string.Empty;
        return output.ToArray();
    }

    /// <summary>Распаковывает поток zlib после 4-байтовой сигнатуры <c>00 00 00 FF</c> до конца (не больше <see cref="MaxUnpacked"/>).</summary>
    private static byte[]? UnpackToEnd(byte[] bytes, out string why)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];

        try
        {
            using var zlib = new ZLibStream(new MemoryStream(bytes, 4, bytes.Length - 4), CompressionMode.Decompress);

            while (true)
            {
                int got = zlib.Read(buffer, 0, buffer.Length);

                if (got == 0)
                    break;

                if (output.Length + got > MaxUnpacked)
                {
                    why = $"распакованный поток больше предела {MaxUnpacked} байт";
                    return null;
                }

                output.Write(buffer, 0, got);
            }
        }
        catch (InvalidDataException)
        {
            why = $"сигнатура 000000FF, поток zlib битый после {output.Length}";
            return null;
        }

        if (output.Length == 0)
        {
            why = "сигнатура 000000FF, поток zlib пустой";
            return null;
        }

        why = string.Empty;
        return output.ToArray();
    }

    /// <summary>Строка или число поля как текст (без учёта регистра имени поля); пустое — <c>null</c>.</summary>
    private static string? Text(JsonObject from, string name)
    {
        var node = from[name];

        if (node is null)
        {
            foreach (var (key, candidate) in from)
            {
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                {
                    node = candidate;
                    break;
                }
            }
        }

        if (node is not JsonValue value)
            return null;

        var text = value.TryGetValue<string>(out var s) ? s : value.ToJsonString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}

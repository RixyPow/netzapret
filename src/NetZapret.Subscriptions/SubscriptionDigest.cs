using System.Text;

namespace NetZapret.Subscriptions;

/// <summary>
/// Серверы подписок из запаса — словами, без ключей: для отчёта.
/// </summary>
/// <remarks>
/// <para>
/// Отчёт DxHell 27.10: «в приложении всё красное, в Happ всё в порядке».
/// «Наблюдение» показало, что Happ ходит в основном на 103.24.207.40–44,
/// а наш движок и замер не подключались к ним ни разу. Нет ли их в нашей
/// подписке, или они в ней есть и отброшены, — из отчёта было не сказать:
/// он знал только серверы, которые уже проверялись.
/// </para>
/// <para>
/// Пишется имя, описание от панели, протокол, защита и транспорт, адрес
/// и порт, а у отброшенного — причина. Ключ, UUID, пароль, открытый ключ
/// REALITY и путь не пишутся: по ним к серверу подключился бы кто угодно.
/// Адрес не секрет — его видит провайдер и пишет журнал движка.
/// </para>
/// </remarks>
public static class SubscriptionDigest
{
    /// <summary>По подписке на ссылку из книги, по порядку; запаса нет — так и сказано.</summary>
    public static string Describe(IReadOnlyList<string> urls, string? reserveDirectory = null, string? localDirectory = null)
    {
        var text = new StringBuilder();

        text.AppendLine("Серверы подписок — из запаса, то есть из последнего ответа панели; ключей здесь нет");

        if (urls.Count == 0)
            text.AppendLine("  подписок нет");

        for (int i = 0; i < urls.Count; i++)
        {
            text.AppendLine();

            bool local = LocalSubscriptions.IsLocal(urls[i]);

            if (SubscriptionPool.Kept(urls[i], reserveDirectory, localDirectory) is not { } kept)
            {
                text.AppendLine(local
                    ? $"Подписка {i + 1}: локальный файл не найден"
                    : $"Подписка {i + 1}: запаса нет — панель ни разу не ответила или подписку только добавили");
                continue;
            }

            var servers = kept.Info.Servers;
            var title = string.IsNullOrWhiteSpace(kept.Info.Title) ? string.Empty : $" «{kept.Info.Title.Trim()}»";
            var kind = local ? "локальный файл от" : "запас от";

            text.AppendLine($"Подписка {i + 1}{title}: {kind} {kept.At.ToLocalTime():dd.MM HH:mm}, "
                + $"серверов {servers.Count}, годных {servers.Count(s => s.IsUsableOutbound)}");

            foreach (var server in servers)
                text.AppendLine("  " + Line(server));

            if (UnknownQueryKeys(servers) is { Count: > 0 } unknown)
            {
                var summary = string.Join(", ", unknown.Take(12).Select(kv => $"{kv.Key} ({kv.Value})"));
                text.AppendLine($"  неизвестные параметры ссылок (только имена): {summary}");
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// Известные канонизированные имена query-ключей (без <c>-</c>/<c>_</c>, в нижнем регистре).
    /// Всё сверх этого попадает в сводку неизвестных параметров (только имена, без значений).
    /// </summary>
    private static readonly HashSet<string> KnownCanonicalQueryKeys = new(StringComparer.Ordinal)
    {
        "type", "security", "sni", "peer", "servername", "fp", "fingerprint", "alpn",
        "flow", "encryption", "packetencoding", "pbk", "sid", "spx", "pqv", "mldsa65verify", "mlkem",
        "x25519mlkem768", "supportx25519mlkem768", "ech", "echconfiglist", "echconfig",
        "pcs", "vcn", "certsha256", "pinnedpeercertsha256", "pinnedpeercertificatechainsha256",
        "certificatepublickeysha256", "pinsha256", "path", "host", "servicename", "mode",
        "extra", "headertype", "seed", "allowinsecure", "insecure", "skipcertverify",
        "obfs", "obfspassword", "obfsparam", "mport", "password", "congestioncontrol",
        "udprelaymode", "protocol", "auth", "authstr", "upmbps", "downmbps", "up", "down",
        "publickey", "peerpublickey", "address", "ip", "localaddress", "presharedkey", "psk",
        "mtu", "keepalive", "persistentkeepalive", "reserved", "jc", "jmin", "jmax",
        "s1", "s2", "s3", "s4", "h1", "h2", "h3", "h4", "i1", "i2", "i3", "i4", "i5",
        "outline", "plugin", "authority", "multimode", "xver", "fastopen", "tfo",
    };

    /// <summary>
    /// Собирает частоту неизвестных query-ключей (строго только безопасные ASCII-имена, никогда значения),
    /// чтобы в отчёте сразу было видно новые параметры панелей.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, int>> UnknownQueryKeys(IReadOnlyList<ProxyServer> servers)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var server in servers)
        {
            if (server.Extra.Count == 0)
                continue;

            var seenOnServer = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in server.Extra.Keys)
            {
                var trimmed = key.Trim();
                if (trimmed.Length == 0 || trimmed.Length > 40)
                    continue;

                if (!IsSafeKeyName(trimmed))
                    continue;

                var canonical = ProxyUriParser.CanonicalKey(trimmed);
                if (canonical.Length == 0 || KnownCanonicalQueryKeys.Contains(canonical))
                    continue;

                if (seenOnServer.Add(canonical))
                    counts[canonical] = counts.TryGetValue(canonical, out int c) ? c + 1 : 1;
            }
        }

        return counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsSafeKeyName(string key)
    {
        foreach (char ch in key)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.'))
                return false;
        }

        return char.IsAsciiLetter(key[0]);
    }

    /// <summary>Строка сервера: имя, описание, протокол, адрес — и причина, если отброшен.</summary>
    public static string Line(ProxyServer server)
    {
        var parts = new List<string> { server.Tag };

        if (!string.IsNullOrWhiteSpace(server.Description))
            parts.Add(server.Description.Trim());

        parts.Add(Kind(server));
        parts.Add($"{server.Host}:{server.Port}");

        if (server.Unusable is { } why)
            parts.Add("отброшен: " + why);

        return string.Join(" · ", parts);
    }

    private static string Kind(ProxyServer server)
    {
        var words = new List<string> { server.ProtocolName };

        if (!string.IsNullOrWhiteSpace(server.Security) && !server.Security.Equals("none", StringComparison.OrdinalIgnoreCase))
            words.Add(server.Security.ToLowerInvariant());

        if (server.AllowInsecure)
            words.Add("insecure");

        if (!string.IsNullOrWhiteSpace(server.Transport))
            words.Add(server.Transport.ToLowerInvariant());

        if (!string.IsNullOrWhiteSpace(server.XhttpMode))
            words.Add("mode " + server.XhttpMode);

        if (!string.IsNullOrWhiteSpace(server.Flow))
            words.Add(server.Flow);

        if (!string.IsNullOrWhiteSpace(server.Fingerprint))
            words.Add("fp " + server.Fingerprint);

        if (!string.IsNullOrWhiteSpace(server.Sni))
            words.Add("sni " + server.Sni);

        return string.Join(' ', words);
    }
}

namespace NetZapret.Subscriptions;

/// <summary>Отдельный ключ и сервер, который из него разобран.</summary>
/// <param name="Key">Сама строка ключа — пароль: не печатается и не пишется в журнал.</param>
public sealed record KeyServer(string Key, ProxyServer Server);

/// <summary>
/// Отдельные ключи — серверы, выданные не подпиской, а строкой: vless://…
/// </summary>
/// <remarks>
/// <para>
/// Заведено для 0.9.0 (владелец, 28.09): бот Zapret KVN и многие продавцы
/// раздают не ссылку на подписку, а ключ, и вкладка VPN такие отбивала:
/// «нужна http, https либо обёртка». Разбирать их программа умела всегда —
/// подписки из них и состоят; не было входа.
/// </para>
/// <para>
/// Ключи — ещё один источник пула рядом с подписками (<see cref="SubscriptionPool"/>),
/// под именем <see cref="Name"/>: метки пула и двойники считаются так же.
/// </para>
/// </remarks>
public static class KeyRing
{
    /// <summary>Имя источника в пуле и папки на вкладке VPN.</summary>
    public const string Name = "Отдельные ключи";

    /// <summary>Схемы, которые разбирает <see cref="ProxyUriParser"/>.</summary>
    /// <remarks>
    /// Держать в согласии с разборщиком: 01.10 он научился TUIC, Hysteria,
    /// AnyTLS и WireGuard, а здесь список остался прежним — и такие ключи
    /// отбрасывались бы при вставке как «не ключ», молча.
    /// </remarks>
    private static readonly string[] Schemes =
    [
        "vless://", "trojan://", "hysteria2://", "hy2://", "vmess://", "ss://",
        "tuic://", "hysteria://", "anytls://", "wireguard://", "wg://",
        "socks://", "socks5://", "socks5h://", "socks4://", "socks4a://",
    ];

    /// <summary>Похоже ли на ключ, а не на ссылку подписки.</summary>
    /// <remarks>
    /// <c>http(s)://</c> — ключ, только если похож на прокси: с портом и без
    /// пути (<see cref="ProxyUriParser.LooksLikeHttpProxy"/>). Иначе
    /// вставленная ссылка на подписку стала бы «ключом» (обсуждение №35, 22.10).
    /// </remarks>
    public static bool IsKey(string text)
    {
        var trimmed = text.TrimStart();
        if (Schemes.Any(s => trimmed.StartsWith(s, StringComparison.OrdinalIgnoreCase))
            || ProxyUriParser.LooksLikeHttpProxy(text))
            return true;

        foreach (var custom in CustomKeyProtocols.Schemes)
        {
            if (trimmed.StartsWith(custom + "://", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Ключи из вставленного текста: по одному на строку, через пробел,
    /// склеенные в одну строку или окружённые текстом/разметкой.
    /// </summary>
    public static IReadOnlyList<string> Split(string text) =>
        ProxyUriParser.ExtractLinks(text);

    /// <summary>
    /// Разбирает ключи по одному, чтобы у каждого сервера остался его ключ:
    /// по нему ключ и убирают.
    /// </summary>
    public static (IReadOnlyList<KeyServer> Servers, IReadOnlyList<string> Errors) Parse(IEnumerable<string> keys)
    {
        var servers = new List<KeyServer>();
        var errors = new List<string>();

        foreach (var key in keys)
        {
            if (ProxyUriParser.TryParse(key.Trim(), out var server, out var error) && server is not null)
                servers.Add(new KeyServer(key, server));
            else
                errors.Add(error ?? "ключ не разбирается");
        }

        return (servers, errors);
    }
}

using System.Text.RegularExpressions;

namespace NetZapret.Subscriptions;

/// <summary>
/// Реестр пользовательских схем ключей, добавленных активными модами
/// (например, <c>myproto://</c>), чтобы они нативно разбирались в <see cref="KeyRing"/>,
/// <see cref="KeyImport"/>, <see cref="ProxyUriParser"/> и <see cref="SubscriptionPool"/>.
/// </summary>
public static class CustomKeyProtocols
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Func<string, (ProxyServer? Server, string? Error)>> Parsers =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex ValidScheme = new(
        @"^[a-z][a-z0-9+\-.]{1,23}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    private static readonly HashSet<string> BuiltInSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "vless", "trojan", "hysteria2", "hy2", "vmess", "ss",
        "tuic", "hysteria", "anytls", "wireguard", "wg",
        "socks", "socks5", "socks5h", "socks4", "socks4a",
        "http", "https", "warp", "vpn", "file",
    };

    /// <summary>Регистрирует разборщик для сторонней схемы URI (не встроенной).</summary>
    public static bool Register(string scheme, Func<string, (ProxyServer? Server, string? Error)> parser)
    {
        if (string.IsNullOrWhiteSpace(scheme) || parser is null)
            return false;

        var clean = scheme.Trim().ToLowerInvariant();
        if (!ValidScheme.IsMatch(clean) || BuiltInSchemes.Contains(clean))
            return false;

        lock (Sync)
            Parsers[clean] = parser;

        return true;
    }

    /// <summary>Снимает регистрацию схемы (при выключении или выгрузке мода).</summary>
    public static void Unregister(string scheme)
    {
        if (string.IsNullOrWhiteSpace(scheme))
            return;

        lock (Sync)
            Parsers.Remove(scheme.Trim());
    }

    /// <summary>Текущий снимок зарегистрированных пользовательских схем (без <c>"://"</c>).</summary>
    public static IReadOnlyList<string> Schemes
    {
        get
        {
            lock (Sync)
                return Parsers.Keys.ToList();
        }
    }

    /// <summary>Пытается разобрать URI с помощью зарегистрированного мода.</summary>
    public static bool TryParse(string scheme, string uri, out ProxyServer? server, out string? error)
    {
        server = null;
        error = null;

        Func<string, (ProxyServer? Server, string? Error)>? parser;
        lock (Sync)
            Parsers.TryGetValue(scheme, out parser);

        if (parser is null)
            return false;

        try
        {
            (server, error) = parser(uri);
            if (server is null && string.IsNullOrWhiteSpace(error))
                error = $"ключ '{scheme}://' не разобрался";
            return server is not null;
        }
        catch (Exception ex)
        {
            server = null;
            error = ex.GetBaseException().Message;
            return false;
        }
    }
}

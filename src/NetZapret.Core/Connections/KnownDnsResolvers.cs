using System.Net;
using System.Text.Json;

namespace NetZapret.Core.Connections;

/// <summary>
/// Известные публичные и настроенные DNS/DoH/DoT-резолверы, которые автопополнение маршрутов
/// программ (<see cref="ProgramRouteLearner"/>) не должно заучивать в списки VPN.
/// </summary>
/// <remarks>
/// Отчёт 20.12.2026: при включённом автопополнении <c>ChatGPT.exe</c> наблюдение увидело
/// фоновые обращения приложения к резолверу Quad9 (<c>9.9.9.10</c>, <c>149.112.112.10</c>,
/// <c>dns10.quad9.net</c>) и записало в его списки <c>9.9.9.0/24</c>, <c>149.112.112.0/24</c>
/// и <c>dns10.quad9.net</c>. При следующем запуске <c>sing-box</c> добавил эти сети в
/// <c>tun-in.route_address</c> и <c>route.rules → proxy</c>, а домен резолвера — в
/// <c>dns.rules → fake</c>, сломав прямой DoH-апстрим движка.
/// </remarks>
public static class KnownDnsResolvers
{
    /// <summary>
    /// Выделенные адреса публичных DNS-резолверов (синхронизировано с встроенным каталогом <c>DnsSurvey</c>).
    /// Адреса посредников на общих CDN (например Cloudflare <c>104.21.x</c>) сюда намеренно не входят —
    /// они учитываются динамически, только если выбраны в настройках или <c>config/dns.user.json</c>.
    /// </summary>
    private static readonly string[] BuiltInAddresses =
    [
        // Google
        "8.8.8.8", "8.8.4.4", "2001:4860:4860::8888", "2001:4860:4860::8844",
        // Cloudflare
        "1.1.1.1", "1.0.0.1", "1.1.1.2", "1.0.0.2", "1.1.1.3", "1.0.0.3",
        "2606:4700:4700::1111", "2606:4700:4700::1001",
        "2606:4700:4700::1112", "2606:4700:4700::1002",
        "2606:4700:4700::1113", "2606:4700:4700::1003",
        // Quad9
        "9.9.9.9", "9.9.9.10", "9.9.9.11", "9.9.9.12",
        "149.112.112.9", "149.112.112.10", "149.112.112.11", "149.112.112.12", "149.112.112.112",
        "2620:fe::fe", "2620:fe::9", "2620:fe::10", "2620:fe::fe:10", "2620:fe::11", "2620:fe::fe:11",
        // Yandex
        "77.88.8.8", "77.88.8.1", "77.88.8.88", "77.88.8.2", "77.88.8.7", "77.88.8.3",
        "2a02:6b8::feed:0ff", "2a02:6b8:0:1::feed:0ff",
        "2a02:6b8::feed:bad", "2a02:6b8:0:1::feed:bad",
        "2a02:6b8::feed:a11", "2a02:6b8:0:1::feed:a11",
        // AdGuard
        "94.140.14.14", "94.140.15.15", "94.140.14.15", "94.140.15.16", "94.140.14.140", "94.140.14.141",
        "2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff",
        "2a10:50c0::bad1:ff", "2a10:50c0::bad2:ff",
        // OpenDNS
        "208.67.222.222", "208.67.220.220", "208.67.222.123", "208.67.220.123", "146.112.41.2",
        "2620:119:35::35", "2620:119:53::53",
        // Control D
        "76.76.2.0", "76.76.10.0", "76.76.2.2", "76.76.10.2",
        "2606:1a40::", "2606:1a40:1::", "2606:1a40::2", "2606:1a40:1::2",
        // NextDNS
        "45.90.28.0", "45.90.30.0", "2a07:a8c0::", "2a07:a8c1::",
        // Alibaba
        "223.5.5.5", "223.6.6.6", "2400:3200::1", "2400:3200:baba::1",
        // DNS.SB
        "185.222.222.222", "45.11.45.11", "2a09::", "2a11::",
        // DNS4EU
        "86.54.11.1", "86.54.11.201", "86.54.11.100", "86.54.11.200",
        "2a13:1001::86:54:11:1", "2a13:1001::86:54:11:201",
        "2a13:1001::86:54:11:100", "2a13:1001::86:54:11:200",
        // CleanBrowsing
        "185.228.168.9", "185.228.169.9", "2a0d:2a00:1::2", "2a0d:2a00:2::2",
        // Mullvad
        "194.242.2.2", "194.242.2.3", "194.242.2.4", "2a07:e340::2",
        // CIRA / CZ.NIC / BI.ZONE / Gcore / Freifunk / StormyCloud / dnsforge / Surfshark / Wikimedia / DNS.Watch / UltraDNS / RU
        "149.112.121.10", "149.112.122.10", "2620:10a:80bb::10", "2620:10a:80bc::10",
        "193.17.47.1", "185.43.135.1", "2001:148f:ffff::1", "2001:148f:fffe::1",
        "185.191.32.7", "185.191.32.8",
        "95.85.95.85", "2.56.220.2", "2a03:90c0:999d::1", "2a03:90c0:9992::1",
        "5.1.66.255", "185.150.99.255", "2001:678:e68:f000::", "2001:678:ed0:f000::",
        "23.128.248.2", "23.128.248.4", "2602:fc05::2", "2602:fc05::4",
        "176.9.93.198", "176.9.1.117", "49.12.67.122", "2a01:4f8:151:34aa::198", "2a01:4f8:141:316d::117",
        "194.169.169.169", "2a09:a707:169::",
        "185.71.138.138",
        "194.180.189.33",
        "84.200.69.80", "84.200.70.40", "2001:1608:10:25::1c04:b12f", "2001:1608:10:25::9249:d69b",
        "64.6.64.6", "64.6.65.6", "2620:74:1b::1:1", "2620:74:1c::2:2",
        "62.76.76.62", "62.76.62.76",
        "195.208.4.1", "195.208.5.1",
    ];

    /// <summary>Доменные имена известных DoH/DoT-резолверов (из <c>DnsSurvey</c> и браузерного DoH).</summary>
    private static readonly string[] BuiltInDomains =
    [
        "dns.google", "dns.google.com",
        "cloudflare-dns.com", "mozilla.cloudflare-dns.com", "security.cloudflare-dns.com",
        "family.cloudflare-dns.com", "chrome.cloudflare-dns.com", "one.one.one.one",
        "dns.quad9.net", "dns9.quad9.net", "dns10.quad9.net", "dns11.quad9.net", "dns12.quad9.net",
        "dns.adguard-dns.com", "family.adguard-dns.com", "unfiltered.adguard-dns.com", "dns.adguard.com",
        "doh.opendns.com", "dns.opendns.com",
        "common.dot.dns.yandex.net", "safe.dot.dns.yandex.net", "family.dot.dns.yandex.net", "dns.yandex.ru",
        "public.sdns.bi.zone",
        "protective.joindns4.eu", "unfiltered.joindns4.eu",
        "doh.cleanbrowsing.org",
        "freedns.controld.com", "dns.controld.com",
        "doh.sb", "dns.sb",
        "dnsdoh.art",
        "gcoredns.com",
        "odvr.nic.cz",
        "private.canadianshield.cira.ca",
        "doh.ffmuc.net",
        "dns.stormycloud.org",
        "dnsforge.de",
        "dns.surfsharkdns.com",
        "wikimedia-dns.org",
        "dns.nextdns.io",
        "dns.alidns.com",
        "dns.mullvad.net", "doh.mullvad.net",
        "dns.zapret.moe",
        "dns.comss.one",
        "dns.astracat.network",
        "geohide.ru", "eu.geohide.ru", "us.geohide.ru",
        "dns.malw.link",
        "dns.bezmezhau.com",
        "dns.dns-ai.ru",
        "xbox-dns.ru",
    ];

    private static readonly HashSet<string> BuiltInNetworkSet = BuildBuiltInNetworks();

    private static HashSet<string> BuildBuiltInNetworks()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in BuiltInAddresses)
        {
            if (IPAddress.TryParse(raw, out var ip))
                set.Add(ProgramRouteLearner.Network(ip));
        }

        return set;
    }

    /// <summary>
    /// Собирает множества сетей (<c>/24</c> и <c>/64</c>) и доменов DoH/DoT-резолверов:
    /// встроенные публичные резолверы, выбранные в <paramref name="settings"/> и пользовательские из <c>dns.user.json</c>.
    /// </summary>
    public static (HashSet<string> Networks, HashSet<string> Domains) Collect(
        AppSettings settings,
        string? customDnsPath = null)
    {
        var networks = new HashSet<string>(BuiltInNetworkSet, StringComparer.OrdinalIgnoreCase);
        var domains = new HashSet<string>(BuiltInDomains, StringComparer.OrdinalIgnoreCase);

        AddEndpoint(settings.DnsServer, networks, domains);
        AddEndpoint(settings.DirectDnsServer, networks, domains);
        AddEndpoint(settings.TunnelDnsServer, networks, domains);
        AddEndpoint(settings.SpareDnsServer, networks, domains);
        AddEndpoint(settings.RouterDnsAddress, networks, domains);

        foreach (var profile in settings.DnsProfiles)
        {
            AddEndpoint(profile.Server, networks, domains);
            AddHost(profile.ServerName, domains);
        }

        if (settings.ModDnsActive is { } modDns)
        {
            AddEndpoint(modDns.Host, networks, domains);
            AddHost(modDns.ServerName, domains);
            foreach (var bypass in modDns.BypassHosts)
                AddEndpoint(bypass, networks, domains);
        }

        if (!string.IsNullOrWhiteSpace(customDnsPath))
            ReadCustomDnsFile(customDnsPath, networks, domains);

        return (networks, domains);
    }

    private static void ReadCustomDnsFile(string path, HashSet<string> networks, HashSet<string> domains)
    {
        try
        {
            if (!File.Exists(path))
                return;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                if (item.TryGetProperty("Address", out var addr) && addr.ValueKind == JsonValueKind.String)
                    AddEndpoint(addr.GetString(), networks, domains);

                if (item.TryGetProperty("Secondary", out var sec) && sec.ValueKind == JsonValueKind.String)
                    AddEndpoint(sec.GetString(), networks, domains);

                if (item.TryGetProperty("DohName", out var doh) && doh.ValueKind == JsonValueKind.String)
                    AddHost(doh.GetString(), domains);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Битый или недоступный dns.user.json не мешает автопополнению: встроенные и AppSettings уже собраны.
        }
    }

    private static void AddEndpoint(string? raw, HashSet<string> networks, HashSet<string> domains)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return;

        var trimmed = raw.Trim();
        int slash = trimmed.IndexOf('/');
        var candidate = slash > 0 && !trimmed.Contains("://", StringComparison.Ordinal)
            ? trimmed[..slash]
            : trimmed;

        if (IPAddress.TryParse(candidate, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();

            networks.Add(ProgramRouteLearner.Network(ip));
            return;
        }

        AddHost(trimmed, domains);
    }

    private static void AddHost(string? raw, HashSet<string> domains)
    {
        var host = ExtractHost(raw);
        if (host is not null)
            domains.Add(host);
    }

    /// <summary>Выделяет доменное имя из голого хоста или URL вида <c>https://dns.example.com/dns-query</c>.</summary>
    internal static string? ExtractHost(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var text = raw.Trim();
        if (text.Contains("://", StringComparison.Ordinal)
            && Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            text = uri.Host;
        }
        else
        {
            int slash = text.IndexOf('/');
            if (slash >= 0)
                text = text[..slash];

            int colon = text.LastIndexOf(':');
            if (colon > 0 && text.IndexOf(':') == colon)
                text = text[..colon];
        }

        var host = text.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || IPAddress.TryParse(host, out _) || !host.Contains('.'))
            return null;

        return host;
    }
}

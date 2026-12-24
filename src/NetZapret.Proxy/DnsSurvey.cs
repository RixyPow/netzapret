using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace NetZapret.Proxy;

/// <summary>Провайдер DNS и то, как до него достучаться.</summary>
/// <param name="Udp">Адреса для обычного DNS на 53 порту.</param>
/// <param name="TlsAddress">Адрес для DoT и DoH; <c>null</c> — шифрованного нет.</param>
/// <param name="TlsName">Имя в SNI и сертификате.</param>
/// <param name="DohPath">Путь DoH; <c>null</c> — только DoT.</param>
/// <param name="Note">Чем он отличается от прочих — для списка выбора.</param>
/// <param name="ForTunnel">
/// Предлагать ли в DNS туннеля. Нет — у посредников вроде XBOX DNS: они
/// отдают на закрытые сайты адреса своих прокси в России, а туннелю, чей
/// выход и так за границей, такой ответ только вредит.
/// </param>
/// <param name="Own">Добавлен человеком (<see cref="CustomDns"/>), а не вписан в код.</param>
/// <param name="Group">Раздел списка на вкладке DNS.</param>
/// <param name="Services">
/// Сайты сервисов, которые посредник открывает своим прокси, — их значки
/// на карточке; у прочих пусто.
/// </param>
/// <param name="AddressesByName">
/// Адреса сервера меняются без новой версии: программа сама узнаёт актуальный
/// IPv4 по <paramref name="TlsName"/> через эталонный DoH и проверяет его
/// сертификатом (<see cref="DnsProviderAddresses"/>).
/// </param>
/// <param name="FormerAddresses">
/// Прежние адреса DoH этого провайдера: по ним программа узнаёт старый выбор
/// в настройках и переводит на актуальный адрес.
/// </param>
/// <param name="UdpV6">
/// Адреса IPv6 для обычного DNS на 53 порту: вписываются в адаптер (<see cref="AdapterDns"/>),
/// когда в сети есть глобальный IPv6, чтобы роутер не перебивал выбранный резолвер своим IPv6 DNS.
/// </param>
/// <param name="Intermediary">
/// Использовать свой резолвер как живого DoH-посредника в «Маршрутах» → «Пин посредника»
/// и в автозамене пинов (<see cref="IntermediaryDns"/>), не переводя на него весь DNS.
/// </param>
/// <param name="IsRussian">
/// Российский резолвер: исключается из авто-десинка прямого DoH (<c>DohDesync</c>),
/// так как десинк SNI ему не нужен и способен нарушать рукопожатие.
/// </param>
public sealed record DnsProvider(
    string Name,
    IReadOnlyList<string> Udp,
    string? TlsAddress = null,
    string? TlsName = null,
    string? DohPath = "/dns-query",
    string? Note = null,
    bool ForTunnel = true,
    bool Own = false,
    DnsGroup Group = DnsGroup.Popular,
    IReadOnlyList<string>? Services = null,
    bool AddressesByName = false,
    IReadOnlyList<string>? FormerAddresses = null,
    IReadOnlyList<string>? UdpV6 = null,
    bool Intermediary = false,
    bool IsRussian = false)
{
    /// <summary>
    /// Годится ли в DNS туннеля: у sing-box апстрим — DoH по адресу.
    /// </summary>
    public bool Choosable => ForTunnel && TlsAddress is not null && TlsName is not null && DohPath is not null;
}

/// <summary>
/// Раздел списка резолверов — как у Zapret GUI (04.11): посредники наверху,
/// дальше популярные, без фильтрации, с фильтрацией, шифрованные и свои.
/// </summary>
public enum DnsGroup
{
    /// <summary>Отдают на закрытые по стране сервисы адреса своих прокси.</summary>
    Intermediary,
    Popular,
    Open,
    Filtering,

    /// <summary>DNSCrypt и ODoH через <c>dnscrypt-proxy</c>.</summary>
    Encrypted,

    /// <summary>Пользовательские DNS-резолверы, зарегистрированные активными модами.</summary>
    Mod,
    Own,
}

/// <summary>Что выяснилось про одного провайдера.</summary>
public sealed record DnsSurveyRow
{
    public required DnsProvider Provider { get; init; }

    /// <summary>Лучшая задержка; <c>null</c> — не мерили или не прошло.</summary>
    public double? DohMs { get; init; }

    public double? DotMs { get; init; }

    public double? UdpMs { get; init; }

    /// <summary>Почему не прошло: «SYN DROP», «TLS DROP», «CERT», «FW BLOCK», «ADDR ERR», «TIMEOUT»; пусто — прошло или не мерили.</summary>
    public string DohFailure { get; init; } = string.Empty;

    public string DotFailure { get; init; } = string.Empty;

    public string UdpFailure { get; init; } = string.Empty;

    /// <summary>Сколько адресов UDP ответили из скольких.</summary>
    public int UdpAnswered { get; init; }

    /// <summary>
    /// Адрес, с которого на самом деле ходит наружу тот, кто ответил на UDP.
    /// </summary>
    /// <remarks>
    /// Спрашивается <c>whoami.akamai.net</c>: авторитетный сервер Akamai
    /// отвечает адресом того, кто к нему пришёл. Если на запрос к 8.8.8.8
    /// пришёл резолвер российской сети — запрос перехвачен по дороге.
    /// </remarks>
    public string? RealResolver { get; init; }

    /// <summary>Сеть этого адреса по данным Team Cymru.</summary>
    public string? RealNetwork { get; init; }

    /// <summary>Сколько проверочных имён резолвер подменил, из скольких спрошенных.</summary>
    public int Spoofed { get; init; }

    public int SpoofChecked { get; init; }

    /// <summary>Перехвачен ли UDP по дороге: ответил не тот, кого спрашивали.</summary>
    public bool Intercepted { get; init; }
}

/// <summary>
/// Обзор резолверов: задержка DoH, DoT и UDP, кто отвечает на самом деле
/// и подменяет ли он ответы.
/// </summary>
/// <remarks>
/// <para>
/// Заведено 23.09 по снимку владельца — таблица из чужого инструмента,
/// где у Google и Cloudflare по UDP «реальный резолвер» оказался российским
/// (RIPN-RU-RND, RELARN), а подмена — пять из пяти. Такое не видно ни
/// по задержке, ни по тому, отвечает ли резолвер: он отвечает, только
/// не он.
/// </para>
/// <para>
/// Сокеты привязаны к физическому адаптеру (<c>IP_UNICAST_IF</c>), как
/// привязывает свои и sing-box. Иначе при работающем движке запросы
/// к системным резолверам уходили бы в TUN, и мерился бы наш движок,
/// а не сеть провайдера.
/// </para>
/// <para>
/// DoH и DoT — по адресу, с именем только в SNI: системный резолвер для
/// этого не спрашивается, иначе обзор резолверов зависел бы от одного из них.
/// </para>
/// </remarks>
public static class DnsSurvey
{
    /// <summary>
    /// Провайдеры обзора.
    /// </summary>
    /// <remarks>
    /// Шифрованные адреса взяты только там, где сертификат по этому адресу
    /// выписан на названное имя. Где не уверены — шифрованного нет, и строка
    /// честно меряет один UDP.
    /// </remarks>
    public static readonly IReadOnlyList<DnsProvider> Providers =
    [
        // Популярные (как в Zapret GUI 21.1.7.314). Шифрованный Google — на 8.8.4.4:
        // 8.8.8.8 часть операторов закрыла по TCP.
        new("Google", ["8.8.8.8", "8.8.4.4"], "8.8.4.4", "dns.google",
            Note: "надёжный, без фильтрации",
            UdpV6: ["2001:4860:4860::8888", "2001:4860:4860::8844"]),
        new("Cloudflare", ["1.1.1.1", "1.0.0.1"], "1.1.1.1", "cloudflare-dns.com",
            Note: "быстрый, без фильтрации",
            UdpV6: ["2606:4700:4700::1111", "2606:4700:4700::1001"]),
        new("Yandex", ["77.88.8.8", "77.88.8.1"], "77.88.8.8", "common.dot.dns.yandex.net",
            Note: "российский, быстрый",
            UdpV6: ["2a02:6b8::feed:0ff", "2a02:6b8:0:1::feed:0ff"],
            IsRussian: true),

        // С фильтрацией («Безопасные» в Zapret GUI 21.1.7.314).
        new("Quad9", ["9.9.9.9", "149.112.112.112"], "9.9.9.9", "dns.quad9.net",
            Note: "отсекает вредоносные домены", Group: DnsGroup.Filtering,
            UdpV6: ["2620:fe::fe", "2620:fe::9"]),
        new("AdGuard", ["94.140.14.14", "94.140.15.15"], "94.140.14.14", "dns.adguard-dns.com",
            Note: "отсекает рекламу и слежку", Group: DnsGroup.Filtering,
            UdpV6: ["2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff"]),
        // Замер 26.11: 94.140.14.15 молчит по TCP 443, а 94.140.15.16 отвечает по DoH (h2).
        new("AdGuard Семейный", ["94.140.14.15", "94.140.15.16"], "94.140.15.16", "family.adguard-dns.com",
            Note: "отсекает рекламу и сайты 18+", Group: DnsGroup.Filtering,
            FormerAddresses: ["94.140.14.15"],
            UdpV6: ["2a10:50c0::bad1:ff", "2a10:50c0::bad2:ff"]),
        new("OpenDNS", ["208.67.222.222", "208.67.220.220"], "208.67.222.222", "doh.opendns.com",
            Note: "фильтрация по категориям", Group: DnsGroup.Filtering,
            FormerAddresses: ["146.112.41.2"],
            UdpV6: ["2620:119:35::35", "2620:119:53::53"]),
        new("Яндекс Безопасный", ["77.88.8.88", "77.88.8.2"], "77.88.8.88", "safe.dot.dns.yandex.net",
            Note: "антивирус, российский", Group: DnsGroup.Filtering,
            UdpV6: ["2a02:6b8::feed:bad", "2a02:6b8:0:1::feed:bad"],
            IsRussian: true),
        new("Яндекс Семейный", ["77.88.8.7", "77.88.8.3"], "77.88.8.7", "family.dot.dns.yandex.net",
            Note: "без 18+, российский", Group: DnsGroup.Filtering,
            UdpV6: ["2a02:6b8::feed:a11", "2a02:6b8:0:1::feed:a11"],
            IsRussian: true),
        // BI.ZONE (21.1.7.314): шаблон public.sdns.bi.zone; замер 26.11 — .32.7 молчит на 443, .32.8 отвечает (h2).
        new("BI.ZONE", ["185.191.32.7", "185.191.32.8"], "185.191.32.8",
            "public.sdns.bi.zone", "/9c0205cf-e32e-418e-adc0-e2575ebcf394",
            Note: "антивирус, российский", Group: DnsGroup.Filtering,
            AddressesByName: true, FormerAddresses: ["185.191.32.7"],
            IsRussian: true),
        new("DNS4EU Защитный", ["86.54.11.1", "86.54.11.201"], "86.54.11.1", "protective.joindns4.eu",
            Note: "антивирус, Евросоюз", Group: DnsGroup.Filtering,
            UdpV6: ["2a13:1001::86:54:11:1", "2a13:1001::86:54:11:201"]),
        new("CleanBrowsing", ["185.228.168.9", "185.228.169.9"], "185.228.168.9",
            "doh.cleanbrowsing.org", "/doh/security-filter/",
            Note: "отсекает вредоносные и фишинговые", Group: DnsGroup.Filtering,
            UdpV6: ["2a0d:2a00:1::2", "2a0d:2a00:2::2"]),
        new("Control D без рекламы", ["76.76.2.2", "76.76.10.2"], "76.76.2.2", "freedns.controld.com", "/p2",
            Note: "отсекает рекламу и слежку", Group: DnsGroup.Filtering,
            UdpV6: ["2606:1a40::2", "2606:1a40:1::2"]),
        new("Cloudflare Security", ["1.1.1.2", "1.0.0.2"], "1.1.1.2", "security.cloudflare-dns.com",
            Note: "как Cloudflare, отсекает вредоносные", Group: DnsGroup.Filtering,
            UdpV6: ["2606:4700:4700::1112", "2606:4700:4700::1002"]),

        // Без фильтрации и малоизвестные («Малоизвестные» в Zapret GUI 21.1.7.314).
        new("DNS.SB", ["185.222.222.222", "45.11.45.11"], "185.222.222.222", "doh.sb",
            Note: "без цензуры", Group: DnsGroup.Open,
            UdpV6: ["2a09::", "2a11::"]),
        new("dnsdoh.art", ["194.180.189.33"], "194.180.189.33", "dnsdoh.art",
            Note: "без рекламы и записи", Group: DnsGroup.Open),
        new("ControlD", ["76.76.2.0", "76.76.10.0"], "76.76.2.0", "freedns.controld.com", "/p0",
            Note: "без фильтрации и записи", Group: DnsGroup.Open,
            UdpV6: ["2606:1a40::", "2606:1a40:1::"]),
        new("DNS4EU", ["86.54.11.100", "86.54.11.200"], "86.54.11.100", "unfiltered.joindns4.eu",
            Note: "без фильтров, Евросоюз", Group: DnsGroup.Open,
            UdpV6: ["2a13:1001::86:54:11:100", "2a13:1001::86:54:11:200"]),
        // Gcore: замер 26.11 — 95.85.95.85 не проходит TLS на 443, а 2.56.220.2 отвечает (h2).
        new("Gcore", ["95.85.95.85", "2.56.220.2"], "2.56.220.2", "gcoredns.com",
            Note: "быстрый, без записи", Group: DnsGroup.Open,
            AddressesByName: true, FormerAddresses: ["95.85.95.85"],
            UdpV6: ["2a03:90c0:999d::1", "2a03:90c0:9992::1"]),
        new("CZ.NIC", ["193.17.47.1", "185.43.135.1"], "193.17.47.1", "odvr.nic.cz",
            Note: "без фильтров, Чехия", Group: DnsGroup.Open,
            UdpV6: ["2001:148f:ffff::1", "2001:148f:fffe::1"]),
        new("CIRA Canadian Shield", ["149.112.121.10", "149.112.122.10"], "149.112.121.10",
            "private.canadianshield.cira.ca",
            Note: "без фильтров, Канада", Group: DnsGroup.Open,
            UdpV6: ["2620:10a:80bb::10", "2620:10a:80bc::10"]),
        new("Freifunk München", ["5.1.66.255", "185.150.99.255"], "5.1.66.255", "doh.ffmuc.net",
            Note: "без цензуры и записи", Group: DnsGroup.Open,
            UdpV6: ["2001:678:e68:f000::", "2001:678:ed0:f000::"]),
        // StormyCloud: шифрованный DNS принимает только 23.128.248.2 (.4 отвечает только по 53).
        new("StormyCloud", ["23.128.248.2", "23.128.248.4"], "23.128.248.2", "dns.stormycloud.org",
            Note: "без цензуры и записи", Group: DnsGroup.Open,
            UdpV6: ["2602:fc05::2", "2602:fc05::4"]),
        new("dnsforge.de", ["176.9.93.198", "176.9.1.117"], "49.12.67.122", "dnsforge.de",
            Note: "без рекламы и записи", Group: DnsGroup.Open,
            AddressesByName: true, FormerAddresses: ["176.9.93.198", "176.9.1.117", "91.99.154.175"],
            UdpV6: ["2a01:4f8:151:34aa::198", "2a01:4f8:141:316d::117"]),
        new("Surfshark DNS", ["194.169.169.169"], "194.169.169.169", "dns.surfsharkdns.com",
            Note: "без записи запросов", Group: DnsGroup.Open,
            UdpV6: ["2a09:a707:169::"]),
        // Wikimedia DNS: обычный DNS на порту 53 закрыт намеренно (encrypted_only).
        new("Wikimedia DNS", [], "185.71.138.138", "wikimedia-dns.org",
            Note: "без фильтров, Википедия", Group: DnsGroup.Open),
        new("NextDNS", ["45.90.28.0", "45.90.30.0"], "45.90.28.0", "dns.nextdns.io",
            Note: "без фильтрации, пока не заведён свой профиль", Group: DnsGroup.Open,
            UdpV6: ["2a07:a8c0::", "2a07:a8c1::"]),
        new("Quad9 без фильтра", ["9.9.9.10", "149.112.112.10"], "9.9.9.10", "dns10.quad9.net",
            Note: "как Quad9, но ничего не отсекает", Group: DnsGroup.Open,
            UdpV6: ["2620:fe::10", "2620:fe::fe:10"]),
        new("Alibaba", ["223.5.5.5", "223.6.6.6"], "223.5.5.5", "dns.alidns.com",
            Note: "китайский, без фильтрации", Group: DnsGroup.Open,
            UdpV6: ["2400:3200::1", "2400:3200:baba::1"]),

        // Посредники («Для ИИ» в Zapret GUI 22.0.1.95 — все девять серверов с обновлением по имени DoH;
        // стартовые IP сверены живыми A-записями и DoH-пробами 24.12).
        new("Zapret DNS", [], "188.114.97.1", "dns.zapret.moe",
            Note: "сервер проекта Zapret, нейросети и Spotify — через его прокси",
            Group: DnsGroup.Intermediary,
            Services: ["chatgpt.com", "claude.ai", "gemini.google.com", "open.spotify.com", "grok.com", "twitch.tv"],
            AddressesByName: true,
            FormerAddresses: ["188.114.96.1", "104.21.15.208", "172.67.164.60", "144.31.82.230", "83.217.211.149", "38.180.241.191"]),
        new("Comss.one", ["94.250.253.55", "91.107.124.176"], "94.250.253.55", "dns.comss.one",
            Note: "нейросети, без рекламы", Group: DnsGroup.Intermediary,
            AddressesByName: true, FormerAddresses: ["91.107.124.176", "45.8.146.108", "141.133.183.77", "141.133.184.24", "83.220.169.155", "212.109.195.93", "155.212.172.101"]),
        new("AstraCat", ["135.106.217.200", "135.106.197.22"], "135.106.217.200", "dns.astracat.network",
            Note: "ChatGPT, без рекламы", Group: DnsGroup.Intermediary,
            AddressesByName: true, FormerAddresses: ["135.106.197.22"]),
        new("GeoHide", ["143.20.64.192", "5.83.158.212"], "143.20.64.192", "geohide.ru",
            Note: "ChatGPT, Grok, Notion", Group: DnsGroup.Intermediary,
            AddressesByName: true, FormerAddresses: ["5.83.158.212", "37.230.192.51", "193.233.112.67", "193.233.112.68", "193.233.112.88"]),
        new("GeoHide EU", ["37.221.93.128", "45.131.64.204"], "37.221.93.128", "eu.geohide.ru",
            Note: "ChatGPT, узлы в Европе", Group: DnsGroup.Intermediary,
            AddressesByName: true, FormerAddresses: ["45.131.64.204", "5.175.161.40", "5.175.161.3", "37.221.93.141", "45.13.237.213"]),
        new("GeoHide US", ["192.255.159.240", "192.255.159.241"], "192.255.159.240", "us.geohide.ru",
            Note: "ChatGPT, узлы в США", Group: DnsGroup.Intermediary,
            AddressesByName: true, FormerAddresses: ["192.255.159.241", "192.3.233.253"]),
        new("Malw.link", ["179.254.166.171", "164.5.224.81"], "179.254.166.171", "dns.malw.link",
            Note: "нейросети и сайты", Group: DnsGroup.Intermediary,
            AddressesByName: true, FormerAddresses: ["164.5.224.81"],
            UdpV6: ["2a12:bec4:1bb0:27dd::2", "2a13:82c0:0:d::3"]),
        // Bezmezhau: 24.12 в A-записи и по DoH отвечает 143.20.64.55 (238 мс); 31.58.216.201 молчит по DoH.
        new("Bezmezhau", ["143.20.64.55", "31.58.216.201"], "143.20.64.55", "dns.bezmezhau.com",
            Note: "ChatGPT и Claude", Group: DnsGroup.Intermediary,
            AddressesByName: true, FormerAddresses: ["31.58.216.201"]),
        // DNS-AI: обычный DNS наружу не отдаёт (encrypted_only); актуальная A-запись 24.12 — 45.15.184.29.
        new("DNS-AI", [], "45.15.184.29", "dns.dns-ai.ru",
            Note: "нейросети, без рекламы", Group: DnsGroup.Intermediary,
            AddressesByName: true, FormerAddresses: ["194.87.196.13", "45.151.102.219", "192.144.59.14", "186.246.49.127"],
            UdpV6: ["2a0d:8480:0:67c::14", "2a0a:2b41:0:500d::53"]),
        // MagicDNS (замер 24.12): порт 53 отключён (encrypted_only); DoH (:443) и DoT (:853)
        // отвечают на обоих узлах dns.magicdns.ru (217.144.190.216 и 109.120.187.249) с валидным
        // сертификатом на dns.magicdns.ru; проксирует ~60 сервисов ИИ и Spotify, режет рекламу (AdGuard).
        new("MagicDNS", [], "217.144.190.216", "dns.magicdns.ru",
            Note: "нейросети, Spotify, без рекламы", Group: DnsGroup.Intermediary,
            AddressesByName: true, FormerAddresses: ["109.120.187.249"]),

        // Только для обзора открытого DNS (без DoH или не годятся в апстрим туннеля).
        new("DNS.Watch", ["84.200.69.80", "84.200.70.40"],
            Note: "без цензуры и записи", Group: DnsGroup.Open,
            UdpV6: ["2001:1608:10:25::1c04:b12f", "2001:1608:10:25::9249:d69b"]),
        new("UltraDNS", ["64.6.64.6", "64.6.65.6"],
            Note: "надёжный, без фильтров", Group: DnsGroup.Open,
            UdpV6: ["2620:74:1b::1:1", "2620:74:1c::2:2"]),
        new("XBOX DNS", ["111.88.96.54", "111.88.96.55"], "111.88.96.54", "xbox-dns.ru",
            Note: "российский посредник: ИИ отключён с 08.10",
            ForTunnel: false, Group: DnsGroup.Intermediary, IsRussian: true),
        new("MSK-IX", ["62.76.76.62", "62.76.62.76"], IsRussian: true),
        new("НСДИ", ["195.208.4.1", "195.208.5.1"], IsRussian: true),
    ];

    /// <summary>
    /// Встроенные и свои (<see cref="CustomDns"/>) — всё, что меряет обзор
    /// и из чего выбирают апстрим.
    /// </summary>
    /// <remarks>
    /// Свои — в конце: встроенный с тем же адресом DoH находится первым,
    /// и выбор, записанный до появления своего, читается как прежде.
    /// </remarks>
    public static IReadOnlyList<DnsProvider> All
    {
        get
        {
            var learned = DnsProviderAddresses.Load();
            return [.. Providers.Select(p => DnsProviderAddresses.Apply(p, learned)), .. CustomDns.Load()];
        }
    }

    /// <summary>Провайдер по адресу DoH из настроек; <c>null</c> — не наш.</summary>
    /// <remarks>
    /// По всему списку, со своими: иначе выбранный свой резолвер туннель
    /// получал бы без имени для сертификата — и DoH к нему не поднимался.
    /// Если адрес в настройках устарел (провайдер переехал), ищется также
    /// среди его прежних адресов (<see cref="DnsProviderAddresses.Matches"/>)
    /// и возвращается запись уже с актуальным <see cref="DnsProvider.TlsAddress"/>.
    /// </remarks>
    public static DnsProvider? ByAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return null;

        var clean = address.Trim().Trim('[', ']');
        var all = All;

        return all.FirstOrDefault(p => p.Choosable && string.Equals(p.TlsAddress, clean, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(p => p.Choosable && DnsProviderAddresses.Matches(p, clean))
            ?? all.FirstOrDefault(p => p.Choosable && p.Udp.Contains(clean, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Имена для проверки подмены: закрыты в России давно и адрес у них
    /// устойчивый, так что расхождение с честным ответом значит подмену,
    /// а не другой узел сети доставки.
    /// </summary>
    public static readonly IReadOnlyList<string> SpoofProbes =
    [
        "rutracker.org",
        "nnmclub.to",
        "rutor.info",
        "kinozal.tv",
        "linkedin.com",
    ];

    private const string WhoAmI = "whoami.akamai.net";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>Сколько раз мерить; берётся лучшее.</summary>
    private const int Tries = 3;

    /// <summary>
    /// Индекс физического адаптера с маршрутом по умолчанию; <c>null</c> — не нашли.
    /// </summary>
    public static int? PhysicalInterface() => Core.PhysicalNetwork.Interface();

    /// <summary>Привязывает сокет к адаптеру: исходящие пойдут через него, мимо TUN.</summary>
    internal static void Bind(Socket socket, int? index) =>
        Core.PhysicalNetwork.BindSocket(socket, index);

    /// <summary>Разрешает адрес резолвера: IP-литерал напрямую или доменное имя через системный DNS.</summary>
    private static async Task<IPAddress?> ResolveEndpointAddressAsync(string server, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(server, out var parsed))
            return parsed;

        try
        {
            var found = await Dns.GetHostAddressesAsync(server, cancellationToken).ConfigureAwait(false);
            return found.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !TunnelHealth.IsFakeIp(a))
                ?? found.FirstOrDefault(a => !TunnelHealth.IsFakeIp(a));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Один запрос по UDP; ответ и время, либо причина отказа.</summary>
    public static async Task<(DnsWire.Answer? Answer, double Ms, string Failure)> UdpAsync(
        string server, string name, ushort type, int? nic, CancellationToken cancellationToken, int port = 53)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);

        var address = await ResolveEndpointAddressAsync(server, limit.Token).ConfigureAwait(false);
        if (address is null)
            return (null, 0, "TIMEOUT");

        using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        Bind(socket, nic);

        var query = DnsWire.Query(name, type);
        var txId = BinaryPrimitives.ReadUInt16BigEndian(query);
        var buffer = new byte[4096];
        var watch = Stopwatch.StartNew();

        try
        {
            var endpoint = new IPEndPoint(address, port);
            await socket.SendToAsync(query, SocketFlags.None, endpoint, limit.Token).ConfigureAwait(false);
            var any = address.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;

            // Сверяем источник пакета и TxID: случайные или подброшенные UDP-ответы с другого адреса/ID отбрасываются.
            for (int tries = 0; tries < 4; tries++)
            {
                var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(any, 0), limit.Token).ConfigureAwait(false);
                if (received.RemoteEndPoint is not IPEndPoint src
                    || !src.Address.Equals(address)
                    || src.Port != port)
                {
                    continue;
                }

                var parsed = DnsWire.Parse(buffer.AsSpan(0, received.ReceivedBytes), txId);
                if (parsed is not null)
                    return (parsed, watch.Elapsed.TotalMilliseconds, string.Empty);
            }

            return (null, 0, "TIMEOUT");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, 0, "TIMEOUT");
        }
        catch (SocketException ex)
        {
            return (null, 0, IsFirewallBlocked(ex) ? FirewallBlocked
                : IsAddressNotAvailable(ex) ? AddressNotAvailable
                : "TIMEOUT");
        }
    }

    /// <summary>Один запрос по TCP, порт 53; ответ либо <c>null</c>.</summary>
    /// <remarks>
    /// Запасной путь к честному ответу. По вики Zapret GUI, с августа 2026
    /// у части абонентов шифрованный DNS режут по имени сервера (dns.google,
    /// cloudflare-dns.com, dns.quad9.net), а UDP к 8.8.8.8 и 1.1.1.1
    /// заворачивают на резолверы НСДИ. Обычный DNS по TCP при этом, как
    /// правило, проходит — им вики и советует добывать адрес вручную
    /// (<c>nslookup -vc</c>). Сокет привязан к физическому адаптеру: иначе
    /// при работающих движках ответил бы наш собственный fakeip.
    /// </remarks>
    public static async Task<DnsWire.Answer?> TcpAsync(
        string server, string name, ushort type, int? nic, CancellationToken cancellationToken, int port = 53) =>
        (await TcpDetailedAsync(server, name, type, nic, cancellationToken, port).ConfigureAwait(false)).Answer;

    internal static async Task<(DnsWire.Answer? Answer, string Failure)> TcpDetailedAsync(
        string server, string name, ushort type, int? nic, CancellationToken cancellationToken, int port = 53)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);

        var address = await ResolveEndpointAddressAsync(server, limit.Token).ConfigureAwait(false);
        if (address is null)
            return (null, "TIMEOUT");

        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        Bind(socket, nic);

        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), limit.Token).ConfigureAwait(false);

            var query = DnsWire.Query(name, type);
            var txId = BinaryPrimitives.ReadUInt16BigEndian(query);
            var framed = new byte[query.Length + 2];
            framed[0] = (byte)(query.Length >> 8);
            framed[1] = (byte)query.Length;
            query.CopyTo(framed, 2);

            await socket.SendAsync(framed, SocketFlags.None, limit.Token).ConfigureAwait(false);

            var head = new byte[2];
            await ReceiveExactlyAsync(socket, head, limit.Token).ConfigureAwait(false);

            var body = new byte[(head[0] << 8) | head[1]];
            await ReceiveExactlyAsync(socket, body, limit.Token).ConfigureAwait(false);

            var parsed = DnsWire.Parse(body, txId);
            return (parsed, parsed is null ? "TIMEOUT" : string.Empty);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, IsFirewallBlocked(ex) ? FirewallBlocked
                : IsAddressNotAvailable(ex) ? AddressNotAvailable
                : "TIMEOUT");
        }
    }

    private static async Task ReceiveExactlyAsync(Socket socket, byte[] buffer, CancellationToken cancellationToken)
    {
        int got = 0;

        while (got < buffer.Length)
        {
            int read = await socket.ReceiveAsync(buffer.AsMemory(got), SocketFlags.None, cancellationToken);

            if (read == 0)
                throw new IOException("резолвер закрыл соединение");

            got += read;
        }
    }

    /// <summary>Короткая метка для отказа <c>SocketError.AccessDenied</c> (WSAEACCES / 10013).</summary>
    public const string FirewallBlocked = "FW BLOCK";

    /// <summary>Короткая метка для отказа <c>SocketError.AddressNotAvailable</c> (WSAEADDRNOTAVAIL / 10049).</summary>
    public const string AddressNotAvailable = "ADDR ERR";

    /// <summary>Короткая метка для ошибки проверки X.509-сертификата (подмена TLS / captive portal).</summary>
    public const string CertError = "CERT";

    /// <summary>Отклонено ли соединение на локальном уровне брандмауэром, WFP или сторонним VPN (WSAEACCES / 10013).</summary>
    internal static bool IsFirewallBlocked(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException se && se.SocketErrorCode == SocketError.AccessDenied)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Отклонён ли локальный адрес или привязка сокета к интерфейсу (WSAEADDRNOTAVAIL / 10049 —
    /// например, из-за сетевого фильтра антивируса вроде Dr.Web WFP или устаревшего индекса адаптера;
    /// отчёт NZ-D670AC, 23.12). Отличается от сетевой блокировки провайдером (<c>SYN DROP</c>).
    /// </summary>
    internal static bool IsAddressNotAvailable(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException se && se.SocketErrorCode == SocketError.AddressNotAvailable)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Указывает, что TLS-рукопожатие упало именно на проверке сертификата (подмена сертификата
    /// провайдером, роутером или антивирусом — как в отчёте NZ-2C3C98, 14.12), а не на обрыве соединения.
    /// </summary>
    internal static bool IsCertificateError(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Security.Authentication.AuthenticationException
                && (e.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("x509", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("сертификат", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Соединение TLS до адреса с именем в SNI.</summary>
    private static async Task<(SslStream? Stream, string Failure)> TlsAsync(
        string address, int port, string name, int? nic, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);

        var ip = await ResolveEndpointAddressAsync(address, limit.Token).ConfigureAwait(false);
        if (ip is null)
            return (null, "SYN DROP");

        var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

        try
        {
            Bind(socket, nic);
            await socket.ConnectAsync(ip, port, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            return (null, IsFirewallBlocked(ex) ? FirewallBlocked
                : IsAddressNotAvailable(ex) ? AddressNotAvailable
                : "SYN DROP");
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        var stream = new SslStream(new NetworkStream(socket, ownsSocket: true));

        try
        {
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = name,
            }, limit.Token).ConfigureAwait(false);

            return (stream, string.Empty);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            stream.Dispose();
            return (null, IsCertificateError(ex) ? CertError : ex is OperationCanceledException ? "TIMEOUT" : "TLS DROP");
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>DoT: лучшая задержка запроса по одному соединению.</summary>
    public static async Task<(double? Ms, string Failure)> DotAsync(
        DnsProvider provider, int? nic, CancellationToken cancellationToken, int? port = null, int tries = Tries)
    {
        if (provider.TlsAddress is null || provider.TlsName is null)
            return (null, string.Empty);

        var (stream, failure) = await TlsAsync(provider.TlsAddress, port ?? 853, provider.TlsName, nic, cancellationToken);

        if (stream is null)
            return (null, failure);

        await using (stream)
        {
            double? best = null;
            int count = Math.Max(1, tries);

            for (int i = 0; i < count; i++)
            {
                var query = DnsWire.Query(DnsProbeName, DnsWire.TypeA);
                var txId = BinaryPrimitives.ReadUInt16BigEndian(query);
                var framed = new byte[query.Length + 2];
                framed[0] = (byte)(query.Length >> 8);
                framed[1] = (byte)query.Length;
                query.CopyTo(framed, 2);

                var watch = Stopwatch.StartNew();

                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    limit.CancelAfter(Timeout);

                    await stream.WriteAsync(framed, limit.Token);

                    var head = new byte[2];
                    await stream.ReadExactlyAsync(head, limit.Token);
                    var body = new byte[(head[0] << 8) | head[1]];
                    await stream.ReadExactlyAsync(body, limit.Token);

                    if (DnsWire.Parse(body, txId) is not null)
                        best = Math.Min(best ?? double.MaxValue, watch.Elapsed.TotalMilliseconds);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    return (best, best is null ? "TIMEOUT" : string.Empty);
                }
            }

            return (best, string.Empty);
        }
    }

    /// <summary>
    /// Клиент HTTP, который ходит по названному адресу и через физический
    /// адаптер, а имя держит только в SNI и заголовке Host.
    /// </summary>
    /// <remarks>
    /// Через HttpClient, а не вручную: часть серверов DoH говорит только
    /// HTTP/2 — Quad9 отвечал на HTTP/1.1 кодом 505, Mullvad и Alibaba рвали
    /// рукопожатие, не найдя h2 в ALPN.
    /// </remarks>
    internal static HttpClient DohClient(string address, int? nic, TimeSpan? timeout = null) =>
        new(CreateDohHandler(address, nic, timeout))
        {
            Timeout = timeout ?? Timeout,
            MaxResponseContentBufferSize = 64 * 1024,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

    internal static SocketsHttpHandler CreateDohHandler(string address, int? nic, TimeSpan? timeout = null) =>
        new()
        {
            // Системный прокси Windows нельзя пускать в ConnectCallback: при UseProxy = true
            // SocketsHttpHandler передаёт порт прокси (например, 127.0.0.1:9697), и прямой сокет
            // бьёт на 1.1.1.2:9697 вместо 443 → вечный TIMEOUT сторожа DNS (отчёт NZ-1A360B, 20.12).
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = timeout ?? Timeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var ip = await ResolveEndpointAddressAsync(address, cancellationToken).ConfigureAwait(false)
                    ?? throw new SocketException((int)SocketError.HostNotFound);
                var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

                try
                {
                    Bind(socket, nic);
                    await socket.ConnectAsync(ip, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };

    /// <summary>DoH: POST в проводном формате, лучшее из нескольких по одному клиенту.</summary>
    public static async Task<(double? Ms, string Failure)> DohAsync(
        DnsProvider provider, int? nic, CancellationToken cancellationToken, int? port = null, int tries = Tries)
    {
        if (provider.TlsAddress is null || provider.TlsName is null || provider.DohPath is null)
            return (null, string.Empty);

        using var http = DohClient(provider.TlsAddress, nic);
        var hostAuthority = port is > 0 and <= 65535 and not 443
            ? $"{provider.TlsName}:{port.Value}"
            : provider.TlsName;
        var url = $"https://{hostAuthority}{provider.DohPath}";
        double? best = null;
        int count = Math.Max(1, tries);

        for (int i = 0; i < count; i++)
        {
            var watch = Stopwatch.StartNew();

            try
            {
                using var content = new ByteArrayContent(DnsWire.Query(DnsProbeName, DnsWire.TypeA));
                content.Headers.ContentType = new("application/dns-message");

                // Версия — на самом запросе: DefaultRequestVersion клиента
                // действует только на то, что он строит сам, и собранный
                // вручную запрос уходил по HTTP/1.1 — отсюда 505 от Quad9.
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = content,
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                };
                request.Headers.Accept.Add(new("application/dns-message"));

                using var response = await http.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);

                if (response.IsSuccessStatusCode && DnsWire.Parse(body) is not null)
                    best = Math.Min(best ?? double.MaxValue, watch.Elapsed.TotalMilliseconds);
                else if (best is null)
                    return (null, $"HTTP {(int)response.StatusCode}");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (best is not null)
                    break;

                return (null, Classify(ex));
            }
        }

        return (best, string.Empty);
    }

    /// <summary>
    /// Один вопрос по DoH к названному адресу сервера; ответ или <c>null</c>,
    /// если сервер не ответил или ответил не DNS.
    /// </summary>
    /// <remarks>
    /// По HTTP/2, как <see cref="DohAsync"/>: DNS-AI и dns.malw.link на HTTP/1.1
    /// отвечают кодом 505 (замер 03.11).
    /// </remarks>
    public static async Task<DnsWire.Answer?> DohQueryAsync(
        string address, string tlsName, string path, string name, ushort type, int? nic, CancellationToken cancellationToken)
    {
        using var http = DohClient(address, nic);

        return await DohQueryAsync(http, tlsName, path, name, type, cancellationToken);
    }

    internal static async Task<DnsWire.Answer?> DohQueryAsync(
        string address, string tlsName, string path, string name, ushort type, int? nic, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var http = DohClient(address, nic, timeout);

        return await DohQueryAsync(http, tlsName, path, name, type, cancellationToken);
    }

    /// <summary>
    /// Тот же вопрос через готовый клиент (<see cref="DohClient"/>): многие вопросы
    /// к одному серверу идут одним соединением HTTP/2, а не рукопожатием на каждый.
    /// </summary>
    /// <remarks>
    /// Ради автозамены пинов (05.11): она спрашивает сервер посредника о каждом
    /// имени блока, и по клиенту на вопрос это были бы сотни соединений TLS к одному
    /// имени за секунды — по «июньской» схеме ТСПУ (больше трёх сессий к имени за
    /// 60 с) это повод заморозить само имя DoH.
    /// </remarks>
    internal static async Task<DnsWire.Answer?> DohQueryAsync(
        HttpClient http, string tlsName, string path, string name, ushort type, CancellationToken cancellationToken)
    {
        try
        {
            using var content = new ByteArrayContent(DnsWire.Query(name, type));
            content.Headers.ContentType = new("application/dns-message");

            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{tlsName}{path}")
            {
                Content = content,
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            request.Headers.Accept.Add(new("application/dns-message"));

            using var response = await http.SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
                return null;

            return DnsWire.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Отказ словами таблицы: соединение, сертификат, рукопожатие, запрет WFP или молчание.</summary>
    internal static string Classify(Exception ex)
    {
        if (IsCertificateError(ex))
            return CertError;

        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Security.Authentication.AuthenticationException)
                return "TLS DROP";

            if (e is SocketException se)
            {
                return se.SocketErrorCode switch
                {
                    SocketError.AccessDenied => FirewallBlocked,
                    SocketError.AddressNotAvailable => AddressNotAvailable,
                    _ => "SYN DROP",
                };
            }
        }

        return "TIMEOUT";
    }

    /// <summary>Имя для замера задержки: короткое и заведомо существующее.</summary>
    private const string DnsProbeName = "example.com";

    /// <summary>
    /// Сеть адреса по Team Cymru, через честный DoH; <c>null</c> — не выяснилось.
    /// </summary>
    public static Task<string?> NetworkOfAsync(IPAddress address, int? nic, CancellationToken cancellationToken) =>
        NetworkOfAsync(address, nic, session: null, cancellationToken);

    private static async Task<string?> NetworkOfAsync(
        IPAddress address, int? nic, HonestSession? session, CancellationToken cancellationToken)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return null;

        if (session is not null)
            return await session.NetworkOfAsync(address, cancellationToken).ConfigureAwait(false);

        return await LookupNetworkUncachedAsync(address, nic, session: null, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> LookupNetworkUncachedAsync(
        IPAddress address, int? nic, HonestSession? session, CancellationToken cancellationToken)
    {
        var octets = address.GetAddressBytes();
        if (octets.Length != 4)
            return null;

        var origin = $"{octets[3]}.{octets[2]}.{octets[1]}.{octets[0]}.origin.asn.cymru.com";

        var first = await HonestTxtAsync(origin, nic, session, cancellationToken).ConfigureAwait(false);

        if (first is null || ParseCymruAsn(first) is not { } asn)
            return null;

        var second = await HonestTxtAsync($"AS{asn}.asn.cymru.com", nic, session, cancellationToken).ConfigureAwait(false);

        return second is null ? $"AS{asn}" : ParseCymruName(second) ?? $"AS{asn}";
    }

    /// <summary>
    /// Общие HTTP/2-клиенты к эталонным DoH и кэш Team Cymru на время одного прогона обзора:
    /// убирает ~160 лишних TLS-рукопожатий к 1.1.1.1 и повторные запросы одних и тех же IP.
    /// </summary>
    private sealed class HonestSession(int? nic) : IDisposable
    {
        private readonly object _clientsLock = new();
        private readonly Dictionary<string, HttpClient> _clients = new(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<IPAddress, Task<string?>> _networks = new();
        private readonly CancellationTokenSource _sessionCts = new();

        public HttpClient ClientFor(string address)
        {
            lock (_clientsLock)
            {
                if (!_clients.TryGetValue(address, out var client))
                    _clients[address] = client = DohClient(address, nic);

                return client;
            }
        }

        public async Task<string?> NetworkOfAsync(IPAddress address, CancellationToken cancellationToken)
        {
            var task = _networks.GetOrAdd(address, ip => LookupNetworkUncachedAsync(ip, nic, this, _sessionCts.Token));
            try
            {
                return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                if (task.IsFaulted || task.IsCanceled)
                    _networks.TryRemove(KeyValuePair.Create(address, task));
                throw;
            }
        }

        public void Dispose()
        {
            // Отменяем без Dispose на _sessionCts без таймера: кэшированные задачи
            // LookupNetworkUncachedAsync могли быть отцеплены по WaitAsync и ещё обращаться к токену.
            try { _sessionCts.Cancel(); }
            catch (ObjectDisposedException) { }

            lock (_clientsLock)
            {
                foreach (var client in _clients.Values)
                    client.Dispose();

                _clients.Clear();
            }
        }
    }

    /// <summary>
    /// Номер сети из ответа <c>origin.asn.cymru.com</c>:
    /// «15169 | 8.8.8.0/24 | US | arin | 2000-03-30».
    /// </summary>
    public static string? ParseCymruAsn(string text)
    {
        var first = text.Split('|')[0].Trim().Split(' ')[0];

        return first.Length > 0 && first.All(char.IsDigit) ? first : null;
    }

    /// <summary>
    /// Имя сети из ответа <c>asn.cymru.com</c>:
    /// «15169 | US | arin | 2000-03-30 | GOOGLE, US» — берётся «GOOGLE».
    /// </summary>
    public static string? ParseCymruName(string text)
    {
        var parts = text.Split('|');

        if (parts.Length < 5)
            return null;

        var name = parts[4].Trim();
        int comma = name.LastIndexOf(',');

        if (comma > 0)
            name = name[..comma];

        // «RIPN-RU-RND RIPN ...» — первое слово и есть имя в реестре.
        int space = name.IndexOf(' ');

        return (space > 0 ? name[..space] : name).Trim();
    }

    /// <summary>
    /// Эталонные резолверы для служебных вопросов: Cloudflare, Google, Quad9 по DoH.
    /// </summary>
    /// <remarks>
    /// Не один Cloudflare: у части провайдеров 1.1.1.1 закрыт, и на одном эталоне
    /// перестают работать и узнавание адресов по имени, и опрос посредников.
    /// Запасные идут по очереди — на чистой линии срабатывает первый.
    /// </remarks>
    private static readonly DnsProvider[] HonestChain =
    [
        Providers.First(p => p.Name == "Cloudflare"),
        Providers.First(p => p.Name == "Google"),
        Providers.First(p => p.Name == "Quad9"),
    ];

    /// <summary>Запрос TXT через честный DoH.</summary>
    private static async Task<string?> HonestTxtAsync(string name, int? nic, HonestSession? session, CancellationToken cancellationToken)
    {
        var answer = await HonestAsync(name, DnsWire.TypeTxt, nic, session, cancellationToken).ConfigureAwait(false);

        return answer?.Texts.FirstOrDefault();
    }

    /// <summary>Один запрос через честный DoH (по цепочке эталонов).</summary>
    public static Task<DnsWire.Answer?> HonestAsync(
        string name, ushort type, int? nic, CancellationToken cancellationToken) =>
        HonestAsync(name, type, nic, session: null, cancellationToken);

    private static async Task<DnsWire.Answer?> HonestAsync(
        string name, ushort type, int? nic, HonestSession? session, CancellationToken cancellationToken)
    {
        foreach (var resolver in HonestChain)
        {
            if (resolver.TlsAddress is null || resolver.TlsName is null || resolver.DohPath is null)
                continue;

            var answer = session is not null
                ? await DohQueryAsync(session.ClientFor(resolver.TlsAddress), resolver.TlsName, resolver.DohPath, name, type, cancellationToken).ConfigureAwait(false)
                : await DohQueryAsync(resolver.TlsAddress, resolver.TlsName, resolver.DohPath, name, type, nic, cancellationToken).ConfigureAwait(false);

            if (answer is not null)
                return answer;
        }

        return null;
    }

    /// <summary>
    /// Подменён ли ответ по имени.
    /// </summary>
    /// <remarks>
    /// Подмена — когда ответ не пересекается с честным и при этом выдаёт себя:
    /// пуст, указывает в служебную или частную сеть, либо одинаков для разных
    /// закрытых имён (заглушка оператора одна на всех). Одно расхождение
    /// адресов подменой не считается: у сетей доставки узлов десятки, и
    /// честные ответы двух резолверов законно разные.
    /// </remarks>
    public static bool IsSpoofed(
        IReadOnlyList<IPAddress> answer,
        IReadOnlyList<IPAddress> honest,
        IReadOnlySet<IPAddress> sharedAcrossNames)
    {
        if (honest.Count == 0)
            return false;

        if (answer.Count == 0)
            return true;

        if (answer.Any(honest.Contains))
            return false;

        return answer.Any(a => DnsSpoof.IsSinkhole(a) || DnsSpoof.IsPrivate(a) || sharedAcrossNames.Contains(a));
    }

    /// <summary>Обзор одного провайдера.</summary>
    public static Task<DnsSurveyRow> SurveyAsync(
        DnsProvider provider,
        IReadOnlyDictionary<string, IReadOnlyList<IPAddress>> honest,
        int? nic,
        CancellationToken cancellationToken) =>
        SurveyAsync(provider, honest, nic, session: null, cancellationToken);

    private static async Task<DnsSurveyRow> SurveyAsync(
        DnsProvider provider,
        IReadOnlyDictionary<string, IReadOnlyList<IPAddress>> honest,
        int? nic,
        HonestSession? session,
        CancellationToken cancellationToken)
    {
        var doh = DohAsync(provider, nic, cancellationToken);
        var dot = DotAsync(provider, nic, cancellationToken);

        double? udpBest = null;
        string udpFailure = string.Empty;
        int answered = 0;
        string? workingUdp = null;
        string? real = null;
        string? network = null;
        bool intercepted = false;
        int spoofed = 0;
        int checkedNames = 0;

        try
        {
            foreach (var server in provider.Udp)
            {
                bool ok = false;

                for (int i = 0; i < Tries; i++)
                {
                    var (answer, ms, failure) = await UdpAsync(server, DnsProbeName, DnsWire.TypeA, nic, cancellationToken).ConfigureAwait(false);

                    if (answer is null)
                    {
                        udpFailure = failure;
                        continue;
                    }

                    ok = true;
                    workingUdp ??= server;
                    udpBest = Math.Min(udpBest ?? double.MaxValue, ms);
                }

                if (ok)
                    answered++;
            }

            if (answered > 0)
            {
                udpFailure = string.Empty;
                var server = workingUdp ?? provider.Udp[0];

                // Кто на самом деле ходит наружу за этот UDP.
                var (who, _, _) = await UdpAsync(server, WhoAmI, DnsWire.TypeA, nic, cancellationToken).ConfigureAwait(false);

                if (who?.Addresses.FirstOrDefault() is { } egress)
                {
                    real = egress.ToString();
                    network = await NetworkOfAsync(egress, nic, session, cancellationToken).ConfigureAwait(false);

                    // Ответил не сам провайдер, если его выход в чужой сети.
                    // Бывает и законно — Quad9 ходит наружу через партнёров, —
                    // поэтому это признак для глаза, а не вердикт; вердикт —
                    // подмена ниже.
                    var own = IPAddress.TryParse(server, out var serverIp)
                        ? await NetworkOfAsync(serverIp, nic, session, cancellationToken).ConfigureAwait(false)
                        : null;
                    intercepted = network is not null && own is not null
                        && !string.Equals(network, own, StringComparison.OrdinalIgnoreCase);
                }

                // Подмена: те же закрытые имена, что у честного, — параллельно по UDP.
                var probeTasks = SpoofProbes
                    .Select(async name => (Name: name, Result: await UdpAsync(server, name, DnsWire.TypeA, nic, cancellationToken).ConfigureAwait(false)))
                    .ToArray();
                var probed = await Task.WhenAll(probeTasks).ConfigureAwait(false);

                var answers = new Dictionary<string, IReadOnlyList<IPAddress>>();
                foreach (var (name, res) in probed)
                {
                    if (res.Answer is not null)
                        answers[name] = res.Answer.Addresses;
                }

                var shared = answers.Values
                    .SelectMany(a => a.Distinct())
                    .GroupBy(a => a)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key)
                    .ToHashSet();

                foreach (var (name, answer) in answers)
                {
                    if (!honest.TryGetValue(name, out var truth) || truth.Count == 0)
                        continue;

                    checkedNames++;

                    if (IsSpoofed(answer, truth, shared))
                        spoofed++;
                }
            }
        }
        catch
        {
            // При отмене во время UDP-проб наблюдаем параллельные задачи DoH/DoT,
            // чтобы их исключения не остались ненаблюдёнными.
            _ = doh.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = dot.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }

        var (dohMs, dohFailure) = await doh.ConfigureAwait(false);
        var (dotMs, dotFailure) = await dot.ConfigureAwait(false);

        // Провайдер, чей адрес живёт на имени DoH (Comss, Zapret DNS): если
        // текущий адрес замолчал или пора перепроверить раз в сутки — узнаём
        // свежий по имени и перемеряем на нём.
        if (provider.AddressesByName
            && (dohMs is null || DnsProviderAddresses.IsDue(provider, DateTimeOffset.Now)))
        {
            var (updated, changed) = await DnsProviderAddresses.RefreshAsync(provider, nic, cancellationToken).ConfigureAwait(false);

            if (changed)
            {
                provider = updated;
                (dohMs, dohFailure) = await DohAsync(provider, nic, cancellationToken).ConfigureAwait(false);
                (dotMs, dotFailure) = await DotAsync(provider, nic, cancellationToken).ConfigureAwait(false);
            }
        }

        return new DnsSurveyRow
        {
            Provider = provider,
            DohMs = dohMs,
            DohFailure = dohFailure,
            DotMs = dotMs,
            DotFailure = dotFailure,
            UdpMs = udpBest,
            UdpFailure = provider.Udp.Count == 0 ? string.Empty : udpFailure,
            UdpAnswered = answered,
            RealResolver = real,
            RealNetwork = network,
            Intercepted = intercepted,
            Spoofed = spoofed,
            SpoofChecked = checkedNames,
        };
    }

    /// <summary>
    /// Честные ответы по проверочным именам — один раз на весь обзор.
    /// </summary>
    public static Task<IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>> HonestAnswersAsync(
        int? nic, CancellationToken cancellationToken) =>
        HonestAnswersAsync(nic, session: null, cancellationToken);

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>> HonestAnswersAsync(
        int? nic, HonestSession? session, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, IReadOnlyList<IPAddress>>();

        // Один клиент на рабочий эталон: все 5 проверочных имён идут по одному
        // соединению HTTP/2 вместо пяти отдельных TLS-рукопожатий.
        foreach (var resolver in HonestChain)
        {
            if (resolver.TlsAddress is null || resolver.TlsName is null || resolver.DohPath is null)
                continue;

            HttpClient? owned = session is null ? DohClient(resolver.TlsAddress, nic) : null;
            var http = owned ?? session!.ClientFor(resolver.TlsAddress);

            try
            {
                if (SpoofProbes.Count == 0)
                    return result;

                // Первый запрос подтверждает, что этот эталон отвечает; остальные 4 идут параллельно по тому же HTTP/2.
                var firstName = SpoofProbes[0];
                var first = await DohQueryAsync(http, resolver.TlsName, resolver.DohPath, firstName, DnsWire.TypeA, cancellationToken).ConfigureAwait(false);
                if (first is null)
                    continue;

                result[firstName] = first.Addresses;

                if (SpoofProbes.Count > 1)
                {
                    var restTasks = SpoofProbes
                        .Skip(1)
                        .Select(async name => (Name: name, Answer: await DohQueryAsync(http, resolver.TlsName, resolver.DohPath, name, DnsWire.TypeA, cancellationToken).ConfigureAwait(false)))
                        .ToArray();

                    foreach (var (name, answer) in await Task.WhenAll(restTasks).ConfigureAwait(false))
                    {
                        if (answer is not null)
                            result[name] = answer.Addresses;
                    }
                }

                return result;
            }
            finally
            {
                owned?.Dispose();
            }
        }

        return result;
    }

    /// <summary>
    /// Быстрейший резолвер, годный в апстрим туннеля; <c>null</c> — таких не ответило.
    /// </summary>
    /// <remarks>
    /// Меряется по DoH, потому что апстрим sing-box — DoH: быстрый UDP
    /// здесь ничего не говорит, а у части операторов UDP к тому же подменяют.
    /// Берутся только те, что годятся в туннель (<see cref="DnsProvider.Choosable"/>):
    /// посредники вроде XBOX DNS отдают адреса своих прокси, и быстрота их
    /// ответа — не достоинство. Поэтому и годные в туннель посредники
    /// (Comss, Zapret DNS) автовыбор не берёт — только выбор человека.
    /// </remarks>
    public static DnsProvider? Fastest(IEnumerable<DnsSurveyRow> rows) =>
        rows
            .Where(r => r.Provider.Choosable && r.Provider.Group != DnsGroup.Intermediary && r.DohMs is not null)
            .OrderBy(r => r.DohMs)
            .Select(r => r.Provider)
            .FirstOrDefault();

    /// <summary>Обзор всех провайдеров, по нескольку разом.</summary>
    public static async Task<IReadOnlyList<DnsSurveyRow>> SurveyAllAsync(
        IReadOnlyList<DnsProvider>? providers = null,
        IProgress<DnsSurveyRow>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var list = providers ?? All;
        var nic = PhysicalInterface();
        using var session = new HonestSession(nic);
        var honest = await HonestAnswersAsync(nic, session, cancellationToken).ConfigureAwait(false);

        using var slots = new SemaphoreSlim(8);

        var tasks = list.Select(async provider =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                var row = await SurveyAsync(provider, honest, nic, session, cancellationToken).ConfigureAwait(false);
                progress?.Report(row);
                return row;
            }
            finally
            {
                slots.Release();
            }
        });

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }
}

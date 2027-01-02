using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Subscriptions;

namespace NetZapret.Proxy;

public sealed class SingBoxOptions
{
    /// <summary>
    /// Метка исходящих сокетов <c>sing-box</c> на Linux (<c>route.default_mark</c>),
    /// чтобы <c>nftables</c> (Kill Switch и защита DNS) пропускал собственный трафик движка.
    /// </summary>
    public const uint LinuxDefaultMark = 0x20000000;

    /// <summary>Имя TUN-интерфейса.</summary>
    public string TunInterfaceName { get; init; } = "netzapret0";

    /// <summary>
    /// Метка <c>SO_MARK</c> в секции <c>route.default_mark</c> (<c>0</c> — не задавать).
    /// На Linux по умолчанию <see cref="LinuxDefaultMark"/>; на Windows <c>0</c>.
    /// </summary>
    public uint DefaultMark { get; init; } = OperatingSystem.IsLinux() ? LinuxDefaultMark : 0;

    /// <summary>Адрес TUN-интерфейса.</summary>
    public string TunAddress { get; init; } = "172.19.0.1/30";

    /// <summary>
    /// MTU туннеля.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Задаётся явно, потому что без этого адаптер поднимался с MTU 65535 при
    /// физическом интерфейсе в 1500. Приложение отдавало в туннель огромные
    /// сегменты, наружу они уходили по пути с обычным MTU и рассыпались:
    /// мелкие запросы проходили, крупные загрузки — нет. В Telegram это
    /// выглядело так, что переписка работает, а фотографии и видео не грузятся
    /// вовсе, и на маршруты это не походило совершенно.
    /// </para>
    /// <para>
    /// 1400 с запасом: из 1500 вычитаются заголовки IP и UDP плюс обвязка
    /// QUIC у Hysteria2 — около восьмидесяти байт. У TCP-транспортов
    /// накладные расходы меньше, так что значение годится и им.
    /// </para>
    /// </remarks>
    public int TunMtu { get; init; } = 1400;

    /// <summary>Стек TUN-адаптера: <c>gvisor</c>, <c>mixed</c> или <c>system</c>.</summary>
    public TunStack TunStack { get; init; } = TunStack.Gvisor;

    /// <summary>Адрес TUN-интерфейса для IPv6.</summary>
    /// <remarks>
    /// Без него <c>auto_route</c> не ставит ни одного маршрута IPv6, и всё,
    /// что перечислено в <c>route_address</c> из адресов IPv6, туда не
    /// попадает. На практике это означало, что резолвер провайдера
    /// (адрес вида <c>fd7d:…::1</c>) оставался вне туннеля и отвечал
    /// настоящими адресами в обход fakeip — то есть выборочный перехват
    /// обходился через IPv6, даже когда с IPv4 всё было верно.
    /// Диапазон взят из документации sing-box.
    /// </remarks>
    public string TunAddressV6 { get; init; } = "fdfe:dcba:9876::1/126";

    /// <summary>
    /// Есть ли в Windows IPv6 для нашего TUN; нет — туннель только IPv4.
    /// </summary>
    /// <remarks>
    /// Без IPv6 в системе (<see cref="NetZapret.Core.Diagnostics.WindowsIpv6"/>)
    /// sing-box не может дать адаптеру <see cref="TunAddressV6"/> и падает
    /// при запуске — issue №34, 22.10. Тогда нет ни адреса IPv6, ни диапазона
    /// fakeip IPv6: подставной адрес, которым некуда соединиться, хуже, чем
    /// никакого. Обходить перехват через IPv6 в такой системе тоже нечем.
    /// </remarks>
    public bool Ipv6 { get; init; } = true;

    /// <summary>Диапазон fakeip для IPv4 — по умолчанию зарезервированный под тесты.</summary>
    public string FakeIpV4Range { get; init; } = "198.18.0.0/15";

    public string FakeIpV6Range { get; init; } = "fc00::/18";

    public string ClashApiListen { get; init; } = "127.0.0.1:9090";

    /// <summary>
    /// Пароли служебных входов: секрет Clash API и учётка <c>health-in</c>;
    /// <c>null</c> — без паролей, как было до 27.09.
    /// </summary>
    /// <remarks>
    /// Без них любая программа на машине пользуется входами движка —
    /// см. <see cref="EngineKeys"/>. Необязательны, чтобы сборки для проверок
    /// и тестов не таскали пароли, которые некому предъявлять.
    /// </remarks>
    public EngineKeys? Keys { get; init; }

    /// <summary>
    /// Куда движок кладёт своё: учётную запись MASQUE и выбор в селекторе.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Рядом с прочим рантаймом, а не в корне рабочего каталога, куда движок
    /// положил бы <c>cache.db</c> по умолчанию. Файл появляется у тех,
    /// у кого включён MASQUE или память подставных адресов
    /// (<see cref="StoreFakeIp"/>), — остальным он не нужен и не заводится.
    /// </para>
    /// <para>
    /// В конфиг уходит полным путём, и это не придирка к аккуратности.
    /// Относительный решается от текущего каталога <b>движка</b>, а не
    /// нашего, и каталога <c>runtime</c> там может не оказаться вовсе —
    /// сам движок его не создаёт. Стоило включить MASQUE, как sing-box падал
    /// на старте с «cannot find the path specified», унося с собой весь
    /// туннель: не запасной выход отваливался, а основной.
    /// </para>
    /// </remarks>
    public string CachePath { get; init; } = AppPaths.RuntimePath("engine-cache.db");

    /// <summary>
    /// Хранить таблицу подставных адресов (fakeip → имя) в файле кэша,
    /// чтобы после перезапуска имена получали те же адреса.
    /// </summary>
    /// <remarks>
    /// Выключено по умолчанию: это настройка человека
    /// (<c>AppSettings.FakeIpMemory</c>), а не свойство конфига, и сборки
    /// для проверок и тестов файл кэша заводить не должны. Поле sing-box —
    /// <c>store_fakeip</c>; принято движком 1.14.3 (проверка 20.10).
    /// </remarks>
    public bool StoreFakeIp { get; init; }

    /// <summary>
    /// Выдавать подставные адреса (FakeIP) в режиме полного туннеля (<see cref="TunnelScope.Everything"/>).
    /// По умолчанию <c>true</c>; при <c>false</c> в полном TUN отдаются настоящие IP от DNS-резолвера.
    /// </summary>
    public bool FakeIpInFullTunnel { get; init; } = true;

    /// <summary>
    /// Апстрим DNS. Указывается адресом, а не именем: имя потребовало бы
    /// отдельного резолвера для его собственного разрешения.
    /// </summary>
    public string DnsServer { get; init; } = NetZapret.Core.AppSettings.GoogleDns;

    public string DnsServerType { get; init; } = "https";

    /// <summary>
    /// Порт апстрима, если не стандартный: у dnscrypt-proxy на петле
    /// (<see cref="NetZapret.Core.DnsCrypt.Port"/>); <c>null</c> — порт протокола.
    /// </summary>
    public int? DnsServerPort { get; init; }

    /// <summary>Апстрим — dnscrypt-proxy на петле: его собственные запросы идут мимо туннеля.</summary>
    public bool DnsCrypt { get; init; }

    /// <summary>
    /// Апстрим — локальный DNS-прокси на петле от мода: как и <see cref="DnsCrypt"/>,
    /// не идёт через туннель и не заводит <c>dns-path</c> / <c>bootstrap</c>,
    /// а обход своих процессов задаёт через <see cref="DirectProcessNames"/>.
    /// </summary>
    public bool LocalDnsProxy { get; init; }

    internal bool IsLocalDnsUpstream => DnsCrypt || LocalDnsProxy;

    /// <summary>Включён встроенный прокси Telegram (tg-ws-proxy): его соединения идут мимо туннеля.</summary>
    public bool TelegramProxy { get; init; }

    /// <summary>
    /// Имена процессов транспортных модов (например, <c>molt.exe</c>), чей собственный
    /// исходящий трафик и DNS-запросы идут мимо TUN во избежание петли маршрутизации.
    /// </summary>
    public IReadOnlyList<string> DirectProcessNames { get; init; } = [];

    /// <summary>
    /// Внешние IP-адреса и подсети транспортных модов (например, VPS, edge или relay),
    /// которые идут строго напрямую мимо TUN и исключаются из маршрутов TUN.
    /// </summary>
    public IReadOnlyList<string> DirectBypassIps { get; init; } = [];

    /// <summary>
    /// Домены серверов транспортных модов: во всех режимах (включая ProxyStrict)
    /// разрешаются мимо FakeIP и идут строго напрямую, чтобы транспорт не зациклился.
    /// </summary>
    public IReadOnlyList<string> DirectBypassDomains { get; init; } = [];

    public bool RouterDns { get; init; }
    public string? RouterDnsInterface { get; init; }

    /// <summary>
    /// Имя в сертификате апстрима; <c>null</c> — сертификат выписан на сам адрес.
    /// </summary>
    /// <remarks>
    /// Обращение идёт по адресу, а сертификат у части резолверов выписан
    /// только на имя: у Яндекса — common.dot.dns.yandex.net, у Comss.one —
    /// dns.comss.one. Без имени проверка сертификата по адресу не пройдёт,
    /// и разрешение имён умрёт целиком.
    /// </remarks>
    public string? DnsServerName { get; init; }

    /// <summary>Путь DoH; <c>null</c> — умолчание движка, /dns-query.</summary>
    public string? DnsServerPath { get; init; }

    /// <summary>
    /// Разрешать имена через туннель, а не напрямую.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ответ на блокировку DoH и DoT у российских операторов: запрос,
    /// уходящий внутри туннеля, для провайдера неотличим от прочего трафика,
    /// и перекрыть его отдельно нельзя.
    /// </para>
    /// <para>
    /// По умолчанию выключено, и намеренно. Включённое, оно ставит разрешение
    /// имён в зависимость от туннеля: пока тот не поднялся или лёг, не
    /// открывается вообще ничего, включая то, что прекрасно работало
    /// на десинке. Это хуже исходной беды, поэтому включать стоит тогда,
    /// когда прямой DoH уже перестал отвечать, а не заранее.
    /// </para>
    /// <para>
    /// При включении добавляется отдельный резолвер <c>bootstrap</c> для имён
    /// самих серверов подписки — иначе получается замкнутый круг: чтобы
    /// разрешить имя сервера, нужен туннель, а чтобы поднять туннель, нужно
    /// разрешить имя.
    /// </para>
    /// </remarks>
    public bool DnsThroughTunnel { get; init; }

    /// <summary>
    /// «Авто»: резолвер ходит через переключатель пути DNS (<c>dns-path</c>) —
    /// напрямую при запуске, через туннель, когда надзор увидит, что прямой
    /// путь лежит, а туннель жив.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Переключает надзор через Clash API (SingBoxService), а не пересборкой:
    /// пересборка значила бы перезапуск движка. Имена серверов подписки и
    /// панелей разрешаются через <c>bootstrap</c>, как при «через туннель».
    /// </para>
    /// <para>
    /// Между «напрямую» и «туннель» — ступень «тот же резолвер по TCP, порт 53»
    /// (20.10): сервер <see cref="DnsTcpTag"/> и правило DNS по режиму
    /// <see cref="DnsTcpMode"/>, который надзор ставит через Clash API
    /// (<c>PATCH /configs</c>). Замер 20.10 у владельца: UDP к 8.8.4.4 и 1.1.1.1
    /// заворачивается на НСДИ (whoami — 193.232.93.x, закрытые имена — отказ),
    /// TCP к тем же адресам отвечает честно за 10–60 мс; на ntc.party то же
    /// у Дом.ру (DoH-ветка, №188–193). Режим движок проверяет на каждый запрос,
    /// в отличие от <c>fallback</c> форка, который платит за молчащий DoH 5 с
    /// на каждое имя (опыт 20.10). Только при DoH с адресом: по TCP идёт тот же
    /// адрес, а DNS роутера и UDP этой ступени не нужны.
    /// </para>
    /// </remarks>
    public bool DnsViaAuto { get; init; }

    /// <summary>Тег переключателя пути DNS при «авто».</summary>
    public const string DnsPathTag = "dns-path";

    /// <summary>Тег прямого DNS-сервера в режиме <see cref="Core.DnsMode.Split"/>.</summary>
    public const string DnsDirectTag = "dns-direct";

    /// <summary>Тег туннельного DNS-сервера (через VPN) в режиме <see cref="Core.DnsMode.Split"/>.</summary>
    public const string DnsTunnelTag = "dns-tunnel";

    /// <summary>Тег DNS-сервера роутера в LAN для локальных зон (<c>.lan</c>, <c>.local</c>).</summary>
    public const string DnsRouterTag = "dns-router";

    /// <summary>Префикс тегов пользовательских именованных профилей DNS (Этап 2).</summary>
    public const string DnsProfilePrefix = "dns-profile-";

    /// <summary>Режим Clash API для шифрованного аварийного отката прямого DNS в туннель при <see cref="Core.DnsMode.Split"/>.</summary>
    public const string DnsTunnelFallbackMode = "dns-tunnel-fallback";

    /// <summary>Тег резолвера по TCP при «авто» — тот же адрес, порт 53.</summary>
    public const string DnsTcpTag = "remote-tcp";

    /// <summary>Режим Clash API, в котором имена спрашиваются по TCP (<see cref="DnsTcpTag"/>).</summary>
    public const string DnsTcpMode = "dns-tcp";

    /// <summary>Режим Clash API по умолчанию: правило TCP не действует.</summary>
    public const string DnsRuleMode = "Rule";

    /// <summary>
    /// Режим маршрутизации DNS (<see cref="Core.DnsMode"/>); <c>null</c> — прежний режим
    /// сборки по флагам <see cref="DnsThroughTunnel"/> и <see cref="DnsViaAuto"/>.
    /// </summary>
    public DnsMode? DnsMode { get; init; }

    /// <summary>Отдельный адрес прямого DNS в режиме <see cref="Core.DnsMode.Split"/>; <c>null</c> — <see cref="DnsServer"/>.</summary>
    public string? DirectDnsServer { get; init; }

    /// <summary>Тип прямого DNS (<c>https</c>, <c>tls</c>, <c>udp</c>, <c>tcp</c>); <c>null</c> — <see cref="DnsServerType"/>.</summary>
    public string? DirectDnsServerType { get; init; }

    /// <summary>TLS SNI прямого DNS; <c>null</c> — <see cref="DnsServerName"/> (при совпадении с <see cref="DnsServer"/>).</summary>
    public string? DirectDnsServerName { get; init; }

    /// <summary>Путь DoH прямого DNS.</summary>
    public string? DirectDnsServerPath { get; init; }

    /// <summary>Порт прямого DNS (если нестандартный).</summary>
    public int? DirectDnsServerPort { get; init; }

    /// <summary>Отдельный адрес туннельного DNS в режиме <see cref="Core.DnsMode.Split"/>; <c>null</c> — <see cref="DnsServer"/>.</summary>
    public string? TunnelDnsServer { get; init; }

    /// <summary>Тип туннельного DNS; <c>null</c> — <see cref="DnsServerType"/>.</summary>
    public string? TunnelDnsServerType { get; init; }

    /// <summary>TLS SNI туннельного DNS.</summary>
    public string? TunnelDnsServerName { get; init; }

    /// <summary>Путь DoH туннельного DNS.</summary>
    public string? TunnelDnsServerPath { get; init; }

    /// <summary>Порт туннельного DNS (если нестандартный).</summary>
    public int? TunnelDnsServerPort { get; init; }

    /// <summary>
    /// Направлять DNS-запросы доменов категории <c>desync</c> через <see cref="DnsTunnelTag"/>
    /// вместо <see cref="DnsDirectTag"/> в режиме <see cref="Core.DnsMode.Split"/>.
    /// </summary>
    public bool DesyncDnsViaTunnel { get; init; }

    /// <summary>
    /// Разрешить нешифрованный откат на <c>TCP:53</c> (<see cref="DnsTcpTag"/>).
    /// По умолчанию выключено (аудит 17.12.2026): в режиме <see cref="DnsMode"/> при <c>false</c>
    /// <c>remote-tcp</c> не добавляется в конфиг вовсе.
    /// </summary>
    public bool AllowPlaintextTcpFallback { get; init; }

    /// <summary>
    /// Обрабатывать локальные зоны (<c>.lan</c>, <c>.local</c>, <c>.home.arpa</c>):
    /// через <see cref="LocalZonesRouterAddress"/>, если задан, либо <c>NXDOMAIN</c>.
    /// </summary>
    public bool HandleLocalZones { get; init; }

    /// <summary>LAN IPv4 роутера для локальных зон (<see cref="DnsRouterTag"/>).</summary>
    public string? LocalZonesRouterAddress { get; init; }

    /// <summary>Имя физического сетевого интерфейса для <see cref="DnsRouterTag"/> (<c>bind_interface</c>).</summary>
    public string? LocalZonesRouterInterface { get; init; }

    /// <summary>Именованные пользовательские профили DNS для per-rule переопределений (Этап 2).</summary>
    public IReadOnlyList<DnsProfile> DnsProfiles { get; init; } = [];

    /// <summary>Игнорировать персональные настройки <c>dns:</c> в правилах маршрутов.</summary>
    public bool IgnoreRouteDns { get; init; }

    /// <summary>
    /// Включить ступень <see cref="DnsTcpTag"/> (TCP/53 к тому же резолверу, если DoH/443 не отвечает)
    /// даже без <see cref="DnsViaAuto"/> — для прежних вызовов без <see cref="DnsMode"/>.
    /// </summary>
    public bool DnsTcpFallback { get; init; }

    internal string EffectiveDirectDnsAddress =>
        string.IsNullOrWhiteSpace(DirectDnsServer) ? DnsServer : DirectDnsServer.Trim();

    internal string EffectiveDirectDnsType =>
        string.IsNullOrWhiteSpace(DirectDnsServerType) ? DnsServerType : DirectDnsServerType.Trim();

    internal string? EffectiveDirectDnsName =>
        string.IsNullOrWhiteSpace(DirectDnsServer)
            ? (DirectDnsServerName ?? DnsServerName)
            : DirectDnsServerName;

    internal string? EffectiveDirectDnsPath =>
        string.IsNullOrWhiteSpace(DirectDnsServer)
            ? (DirectDnsServerPath ?? DnsServerPath)
            : DirectDnsServerPath;

    internal int? EffectiveDirectDnsPort =>
        string.IsNullOrWhiteSpace(DirectDnsServer)
            ? (DirectDnsServerPort ?? DnsServerPort)
            : DirectDnsServerPort;

    internal string EffectiveTunnelDnsAddress =>
        string.IsNullOrWhiteSpace(TunnelDnsServer) ? DnsServer : TunnelDnsServer.Trim();

    internal string EffectiveTunnelDnsType =>
        string.IsNullOrWhiteSpace(TunnelDnsServerType) ? DnsServerType : TunnelDnsServerType.Trim();

    internal string? EffectiveTunnelDnsName =>
        string.IsNullOrWhiteSpace(TunnelDnsServer)
            ? (TunnelDnsServerName ?? DnsServerName)
            : TunnelDnsServerName;

    internal string? EffectiveTunnelDnsPath =>
        string.IsNullOrWhiteSpace(TunnelDnsServer)
            ? (TunnelDnsServerPath ?? DnsServerPath)
            : TunnelDnsServerPath;

    internal int? EffectiveTunnelDnsPort =>
        string.IsNullOrWhiteSpace(TunnelDnsServer)
            ? (TunnelDnsServerPort ?? DnsServerPort)
            : TunnelDnsServerPort;

    internal bool IsSplitDns(bool haveServers) =>
        !RouterDns && !IsLocalDnsUpstream && DnsMode == Core.DnsMode.Split && haveServers;

    /// <summary>Отправлять ли локальные зоны (<c>.lan</c>, <c>.local</c>) на роутер вместо <c>NXDOMAIN</c>.</summary>
    public bool RouteLocalZonesToRouter { get; init; } = true;

    internal bool HasLocalZonesRouter =>
        !RouterDns
        && !string.IsNullOrWhiteSpace(LocalZonesRouterAddress)
        && !string.IsNullOrWhiteSpace(LocalZonesRouterInterface);

    /// <summary>Есть ли в этом конфиге ступень TCP (<see cref="DnsTcpTag"/>).</summary>
    internal bool DnsTcpStep =>
        !RouterDns && !IsLocalDnsUpstream
        && (DnsMode is not null
            ? AllowPlaintextTcpFallback && DnsMode != Core.DnsMode.Tunnel
            : (DnsViaAuto || DnsTcpFallback || AllowPlaintextTcpFallback) && !DnsThroughTunnel)
        && EffectiveDirectDnsType == "https"
        && System.Net.IPAddress.TryParse(EffectiveDirectDnsAddress, out _);

    /// <summary>
    /// Запасной резолвер (<see cref="Proxy.DnsSpare"/>): сервер <see cref="DnsSpareTag"/>
    /// и правило DNS по режиму <see cref="DnsSpareMode"/>, который надзор ставит,
    /// когда выбранный резолвер не отвечает; <c>null</c> — без запасного.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Тем же рычагом, что ступень TCP: режим Clash API движок проверяет на каждый
    /// запрос, а <c>fallback</c> форка платит за молчащий резолвер 5 с на каждое имя
    /// (опыт 20.10). При любом пути — «напрямую», «авто» и «раздельный», — кроме «через туннель»:
    /// там резолвер ходит через выход, и мерить его прямой путь бессмысленно.
    /// Запасной идёт прямым путём, без detour.
    /// </para>
    /// <para>
    /// Не покрывает <c>default_domain_resolver</c> — им движок разрешает имена
    /// своих серверов: там сервер назван прямо, мимо правил. При «авто» и «раздельном» это
    /// <c>bootstrap</c>, при «напрямую» — выбранный резолвер, и сервер подписки,
    /// заданный именем, при мёртвом резолвере не найдётся и с запасным.
    /// </para>
    /// </remarks>
    public DnsProvider? DnsSpare { get; init; }

    /// <summary>Тег запасного резолвера.</summary>
    public const string DnsSpareTag = "remote-spare";

    /// <summary>Режим Clash API, в котором имена спрашиваются у запасного (<see cref="DnsSpareTag"/>).</summary>
    public const string DnsSpareMode = "dns-spare";

    /// <summary>Есть ли в этом конфиге запасной резолвер (<see cref="DnsSpareTag"/>).</summary>
    internal bool DnsSpareStep =>
        !RouterDns && !IsLocalDnsUpstream
        && DnsSpare is { TlsAddress: { } address, TlsName: not null }
        && !(DnsThroughTunnel || DnsMode == Core.DnsMode.Tunnel)
        && !string.Equals(address, EffectiveDirectDnsAddress, StringComparison.Ordinal);

    /// <summary>
    /// Имена панелей подписок: при <see cref="DnsThroughTunnel"/> они
    /// разрешаются через <c>bootstrap</c>, в обход туннеля.
    /// </summary>
    /// <remarks>
    /// Имена серверов bootstrap обходил и прежде — через
    /// <c>default_domain_resolver</c>, которым sing-box разрешает адреса своих
    /// исходящих. Панель же спрашивает программа, её запрос приходит в DNS
    /// sing-box снаружи и шёл в туннель. См. <c>SubscriptionHosts</c>.
    /// </remarks>
    public IReadOnlyList<string> PanelHosts { get; init; } = [];

    /// <summary>Тег селектора, к которому обращаются правила с <c>server: auto</c>.</summary>
    public string SelectorTag { get; init; } = "auto";

    /// <summary>
    /// Не пускать отечественные серверы в автоподбор.
    /// </summary>
    /// <remarks>
    /// Автоподбор идёт по задержке, а меньше всего она у ближайшего сервера —
    /// своего же. Для обхода блокировок оператора он годится, а для сервисов,
    /// закрывающихся от страны, бесполезен: адрес остаётся отечественным.
    /// Закрепить конкретный сервер вручную это не мешает — селектор
    /// по-прежнему знает их все.
    /// </remarks>
    public bool ForeignExitsOnly { get; init; }

    /// <summary>
    /// Адреса для имён, у которых своего адреса нет.
    /// </summary>
    /// <remarks>
    /// Отвечает наш собственный резолвер, системный <c>hosts</c> не трогается.
    /// Разница существенная: hosts требует прав администратора, переживает
    /// удаление программы и виден всем приложениям, а это — одна строка
    /// в нашем конфиге, снимаемая вместе с ним.
    /// </remarks>
    public IReadOnlyDictionary<string, string> AddressOverrides { get; init; } =
        new Dictionary<string, string>();

    /// <summary>
    /// Адрес для замера задержки. Запрос уходит через сам прокси, поэтому
    /// проверяется не доступность сайта, а работоспособность сервера.
    /// </summary>
    public string LatencyTestUrl { get; init; } = "https://www.gstatic.com/generate_204";

    /// <summary>Фрагментация рукопожатия TLS с серверами (<see cref="SingBoxConfigCompiler.Fragment"/>).</summary>
    public TlsFragment TlsFragment { get; init; }

    /// <summary>
    /// Включать постквантовый обмен ключами (<c>support_x25519mlkem768</c>) для всех
    /// серверов REALITY (<see cref="AppSettings.RealityMlkem"/>).
    /// </summary>
    public bool RealityMlkem { get; init; }

    /// <summary>
    /// Теги серверов REALITY, для которых автоподбор запомнил необходимость
    /// <c>support_x25519mlkem768: true</c> (когда общий <see cref="RealityMlkem"/> выключен).
    /// </summary>
    public IReadOnlySet<string> RealityMlkemTags { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Как часто перезамерять задержку.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Было три минуты, 20.09 стала одна: после смерти выбранного сервера
    /// туннель молчал до следующего замера.
    /// </para>
    /// <para>
    /// С 28.09 — пять минут (решение владельца). Замер бьёт по всем серверам
    /// группы разом: 24 соединения в минуту, из них 16 в один вход Trust
    /// с одним ключом, круглые сутки, — и в тот же день вход Trust на минуту
    /// перестал принимать даже TCP. Смерть выбранного теперь ловит сторож
    /// движка (<c>SingBoxService</c>): текущий сервер раз в полминуты, промах —
    /// перепроверка через 5 с, второй промах — перезамер группы. Здесь же
    /// остаётся то, чего сторож не делает: переход на более быстрый сервер.
    /// </para>
    /// </remarks>
    public string LatencyTestInterval { get; init; } = "5m";

    /// <summary>
    /// Через сколько безуспешных проверок подряд сервер выводится
    /// из автоподбора.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Мёртвый сервер в группе не бесплатен: движок опрашивает его наравне
    /// с живыми, а селектор может на нём осесть. У владельца 20.09 таких
    /// было семеро из девяти — подписка при этом работала, но еле-еле.
    /// </para>
    /// <para>
    /// Порог не единица: разовый отказ случается и у исправного сервера,
    /// и выводить его по одной неудаче значило бы разбрасываться теми
    /// немногими, что ещё живы.
    /// </para>
    /// </remarks>
    public int DeadAfterFailures { get; init; } = 3;

    /// <summary>
    /// Теги серверов, выводимых из автоподбора как заведомо мёртвые.
    /// </summary>
    /// <remarks>
    /// Заполняется тем, кто собирает конфиг, из <see cref="ServerHealthCache"/>:
    /// сама сборка в сеть не ходит и судить о живости не может. Пусто —
    /// значит замеров ещё не было, и это нормальное состояние первого запуска.
    /// </remarks>
    public IReadOnlySet<string> DeadServerTags { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Сколько серверов с одного входа (адрес:порт) берёт автоподбор; 0 — без предела.
    /// </summary>
    /// <remarks>См. <c>CapPerEntry</c>: 16 серверов Trust на одном входе били его пачкой.</remarks>
    public int AutoPickPerEntry { get; init; } = 2;

    /// <summary>Последние замеры по тегам, мс: какие два с одного входа брать.</summary>
    public IReadOnlyDictionary<string, double> KnownLatency { get; init; } =
        new Dictionary<string, double>(StringComparer.Ordinal);

    /// <summary>
    /// Отвечающие через раз (<see cref="ServerHealth.Flaky"/>): в автоподборе,
    /// но место из двух с одного входа достаётся им после стабильных.
    /// </summary>
    /// <remarks>
    /// До 27.10 они шли в <see cref="DeadServerTags"/> и автоподбор не видел их
    /// вовсе. Порядок между стабильными и мигающими держит надзор
    /// (<see cref="ServerHealthCache.PickOrder"/>): urltest движка порядка
    /// не знает, а после прогрева селектор и так стоит прямо на сервере.
    /// </remarks>
    public IReadOnlySet<string> FlakyServerTags { get; init; } =
        new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// На сколько миллисекунд новый сервер должен опережать текущий,
    /// чтобы произошло переключение.
    /// </summary>
    /// <remarks>
    /// Без допуска соединения перескакивали бы между серверами при каждом
    /// колебании сети, обрывая уже установленные сессии.
    /// </remarks>
    public int LatencyTolerance { get; init; } = 50;

    /// <summary>
    /// Закреплённый сервер: селектор будет указывать на него, а не на автоподбор.
    /// <c>null</c> — выбирать по задержке.
    /// </summary>
    public string? PreferredServerTag { get; init; }

    /// <summary>
    /// Пулы серверов (<see cref="ServerPools"/>): своя группа выбора у каждого,
    /// на который ссылается хоть одно правило.
    /// </summary>
    public IReadOnlyList<ServerPool> Pools { get; init; } = [];

    public string LogLevel { get; init; } = "warn";

    /// <summary>
    /// Поднимать TUN. Если выключено, вместо туннеля создаётся локальный
    /// инбаунд <c>mixed</c> на <see cref="LocalListenPort"/>.
    /// </summary>
    /// <remarks>
    /// Режим без TUN нужен для проверки и отладки: он не требует прав
    /// администратора и не трогает маршруты. Правила маршрутизации при этом
    /// работают ровно те же, так что поведение движка можно проверить
    /// до того, как поднимать туннель.
    /// </remarks>
    public bool UseTun { get; init; } = true;

    public int LocalListenPort { get; init; } = 21080;

    /// <summary>
    /// Порт локального входа для глубокой проверки супервизора.
    /// </summary>
    /// <remarks>
    /// Намеренно не совпадает с <see cref="LocalListenPort"/>: замер серверов
    /// занимает 21080 и раздаёт параллельным замерам соседние порты, а проверка
    /// живёт одновременно с туннелем. Общий порт означал бы, что «Замерить все»
    /// при поднятом туннеле не стартует.
    /// </remarks>
    public const int DefaultHealthPort = 21090;

    /// <summary>
    /// Порт служебного входа <c>health-in</c>. По умолчанию <see cref="DefaultHealthPort"/>,
    /// но может быть сдвинут (<see cref="EnginePorts.Pick"/>), если порт попал в резерв Hyper-V/WinNAT (#85).
    /// </summary>
    public int HealthPort { get; init; } = DefaultHealthPort;

    /// <summary>
    /// Поднимать рядом с TUN локальный инбаунд <c>mixed</c> на
    /// <see cref="DefaultHealthPort"/> для глубокой проверки.
    /// </summary>
    /// <remarks>
    /// Инбаунды TUN и локальный прокси взаимоисключающи по построению, поэтому
    /// с туннелем проверять проход трафика было не через что: супервизор
    /// стучался на несуществующий порт, получал отказ и убивал исправный движок
    /// по кругу, пока не исчерпывал попытки перезапуска.
    /// </remarks>
    public bool HealthInbound { get; init; }

    /// <summary>Тег входа локального прокси для программ человека.</summary>
    public const string LocalProxyTag = "local-proxy";

    /// <summary>
    /// Порт локального прокси (<c>mixed</c>), который программы человека
    /// прописывают у себя сами; <c>null</c> — прокси нет.
    /// </summary>
    /// <remarks>
    /// Обсуждение №42 и идея №18 (<c>docs/ideas.md</c>): «несистемный прокси» —
    /// его видят только программы, где он указан явно. Всё, что пришло в него,
    /// идёт в туннель мимо правил маршрутов: прокси указывают ради VPN.
    /// Без пароля — браузеры SOCKS с паролем не умеют; по умолчанию слушает
    /// только петлю (<see cref="LocalProxyLan"/> открывает <c>0.0.0.0</c>).
    /// </remarks>
    public int? LocalProxyPort { get; init; }

    /// <summary>
    /// Принимать соединения локального прокси из локальной сети (<c>0.0.0.0</c>)
    /// вместо только петли (<c>127.0.0.1</c>) — обсуждение №70.
    /// </summary>
    public bool LocalProxyLan { get; init; }

    /// <summary>
    /// Пул локального прокси — значением поля сервера правила (<c>pool:ключ</c>);
    /// <c>null</c> — пул по умолчанию.
    /// </summary>
    public string? LocalProxyServer { get; init; }

    /// <summary>Группа выбора локального прокси.</summary>
    /// <remarks>
    /// Своя, а не <see cref="SelectorTag"/>: в той есть прямой выход, и в обход
    /// туннеля (<c>TunnelBypass</c>) надзор ставит её туда. Прокси прописывают
    /// ради VPN, и уведённый в обход он отдавал бы программе домашний адрес
    /// молча (06.11, найдено чтением кода). Здесь только серверы: выходы молчат —
    /// прокси не соединит. Куда поставить, надзор берёт у группы-источника
    /// (<c>SupervisedService</c>, зеркало выбора), кроме прямого выхода.
    /// </remarks>
    public const string ProxyExitTag = "proxy-exit";

    /// <summary>Что именно заводить в туннель.</summary>
    public TunnelScope Scope { get; init; } = TunnelScope.Everything;

    /// <summary>
    /// Адреса резолверов, которые нужно завести в туннель при
    /// <see cref="TunnelScope.ProxyOnly"/>.
    /// </summary>
    /// <remarks>
    /// Без них fakeip не работает: чтобы подменить ответ, sing-box должен
    /// увидеть запрос, а при выборочном перехвате запросы к резолверу
    /// в туннель не попадают. Заводим только сами адреса резолверов —
    /// перехват остаётся выборочным.
    /// </remarks>
    public IReadOnlyList<string> DnsServerAddresses { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Подсети, покрытые десинком: они выводятся из туннеля через
    /// <c>route_exclude_address</c>. Источник — файлы <c>--ipset</c> пресета.
    /// </summary>
    public IReadOnlyList<string> DesyncAddresses { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Адреса, прибитые в hosts к доменам с правилом <c>mode: proxy</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Заводятся в туннель <b>и</b> получают правило на прокси — оба вместе,
    /// одним полем, потому что порознь получается хуже, чем ничего.
    /// </para>
    /// <para>
    /// Так и вышло в первой редакции: адрес заводился в перехват, правила
    /// ему не доставалось, и он уходил в <c>direct</c> по умолчанию. То есть
    /// трафик входил в туннель и выходил из него переоткрытым сокетом —
    /// до VPN не доезжал, а десинк ломался, потому что WinDivert видел уже
    /// не исходный поток приложения. Canva в логе давала на этом сотни
    /// оборванных соединений подряд.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> PinnedProxyAddresses { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Имена, ради которых <see cref="PinnedProxyAddresses"/> заведены в туннель.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Заданы — правило на прокси берёт соединение, только если совпали
    /// и адрес, и имя. Адрес пина часто общий: посредник XBOX DNS
    /// 87.228.47.204 держит в hosts все имена Claude, а на VPN из них 23.09
    /// стояло одно — downloads.claude.ai. Правило по одному адресу увело
    /// в туннель весь Claude, стоявший «напрямую», и с поднятыми движками
    /// он не работал. Прочие имена на том же адресе теперь идут дальше,
    /// к своим правилам.
    /// </para>
    /// <para>
    /// Пусто — правило по одному адресу, как прежде.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> PinnedProxyNames { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Дополнительные префиксы для перехвата: развёрнутая секция <c>capture</c>
    /// из конфига правил.
    /// </summary>
    public IReadOnlyList<string> CaptureAddresses { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Домены из списков программ «Через VPN» в режиме «Гибрид» (<c>config/lists/own/programs/*.domains.txt</c>):
    /// в DNS получают FakeIP после всех явных правил маршрутов, чтобы соединения этих программ попадали
    /// в узкий TUN без полного перехвата, но в <c>route.rules</c> направляются в VPN только правилом процесса.
    /// </summary>
    public IReadOnlyList<string> HybridProcessCaptureDomains { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Адреса и подсети из списков программ «Через VPN» в режиме «Гибрид» (<c>*.addresses.txt</c>):
    /// добавляются в <c>route_address</c> узкого TUN, чтобы трафик по голым IP доходил до правила процесса.
    /// </summary>
    public IReadOnlyList<string> HybridProcessCaptureAddresses { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Какой трафик перехватывает TUN.
/// </summary>
public enum TunnelScope
{
    /// <summary>
    /// Весь трафик, дальше решают правила маршрутизации.
    /// </summary>
    /// <remarks>
    /// Простой вариант, но именно он ломает часть рецептов Zapret: трафик
    /// десинка проходит через туннель и выходит переоткрытым сокетом sing-box,
    /// а WinDivert рассчитывает увидеть исходный поток приложения.
    /// </remarks>
    Everything,

    /// <summary>
    /// Только то, что идёт в прокси.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Реализовано инверсией: вместо «исключить весь десинк» — «завести только
    /// прокси». Опирается на fakeip: адрес из диапазона fakeip выдаётся лишь
    /// доменам, у которых правило <c>mode: proxy</c>, а <c>route_address</c>
    /// у TUN ограничен этим диапазоном. Всё прочее туннеля не касается вовсе,
    /// и WinDivert видит исходные потоки.
    /// </para>
    /// <para>
    /// Почему не через <c>route_exclude_address</c> по спискам пресета: из
    /// 20 секций Universal V6 с рецептом <c>fake</c> четырнадцать сопоставляются
    /// только по доменам, а поле принимает лишь адреса. Разрешать 117 тысяч
    /// доменов заранее неосуществимо. Подробнее — docs/coexistence.md.
    /// </para>
    /// </remarks>
    ProxyOnly,
}

/// <summary>
/// Собирает конфиг sing-box из правил NetZapret и списка серверов.
/// </summary>
/// <remarks>
/// <para>
/// Здесь встречаются две половины системы: правила, которыми владеет NetZapret,
/// и транспорт, которым владеет sing-box. Соответствие режимов:
/// </para>
/// <list type="bullet">
/// <item><see cref="RoutingMode.Proxy"/> — outbound с тегом сервера либо селектор.</item>
/// <item><see cref="RoutingMode.Direct"/> — outbound <c>direct</c>.</item>
/// <item><see cref="RoutingMode.Desync"/> — тоже <c>direct</c>: трафик выходит
/// обычным сокетом на реальном интерфейсе, где его и видит WinDivert.
/// Различие между ними станет содержательным, когда потребуется уводить
/// такой трафик мимо TUN целиком.</item>
/// </list>
/// <para>
/// Серверы, которые движок обслужить не может, пропускаются; их список
/// возвращается в <see cref="CompilationResult.SkippedServers"/>. Xhttp
/// в их число больше не входит — сборка extended его знает.
/// </para>
/// </remarks>
public sealed class SingBoxConfigCompiler
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        // Кириллица и флаги стран в тегах серверов должны остаться читаемыми,
        // а не превратиться в \uXXXX.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // Обязателен: инициализатор коллекции JsonArray выбирает обобщённый
        // Add<T>, а он оборачивает даже строки в JsonValueCustomized<T>,
        // сериализация которого без резолвера типов падает.
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public CompilationResult Compile(RuleSet ruleSet, IReadOnlyList<ProxyServer> servers, SingBoxOptions options)
    {
        if (options.RouterDns && (options.DnsServerType != "udp"
            || !RouterDnsSettings.TryNormalize(options.DnsServer, out _)
            || string.IsNullOrWhiteSpace(options.RouterDnsInterface)))
            throw new ArgumentException("DNS роутера требует LAN IPv4, UDP и физический LAN-интерфейс.");
        var usable = servers.Where(s => s.IsUsableOutbound).ToList();
        var skipped = servers.Where(s => !s.IsUsableOutbound).ToList();

        var tags = AssignUniqueTags(usable, options);

        var poolsInUse = PoolsInUse(ruleSet, options);
        var dns = BuildDns(options, tags.Count > 0, ruleSet);
        var route = BuildRoute(ruleSet, tags, options, poolsInUse);
        DeduplicateLargeDomainLists(dns, route);

        var droppedTunRoutes = new List<string>();
        var root = new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = options.LogLevel },
            ["certificate"] = Certificates(),
            ["dns"] = dns,
            ["inbounds"] = BuildInbounds(options, CollectProxyAddresses(ruleSet), droppedTunRoutes),
            ["outbounds"] = BuildOutbounds(usable, tags, options, poolsInUse),
            ["route"] = route,
            ["experimental"] = new JsonObject
            {
                ["clash_api"] = new JsonObject { ["external_controller"] = options.ClashApiListen },
            },
        };

        // Секрет Clash API: без него любая программа на машине переключает
        // выход, читает список соединений и просит замерить задержку выхода
        // до своего сервера — а тот видит адрес VPN (см. EngineKeys).
        if (options.Keys is { ClashSecret.Length: > 0 } keys)
            ((JsonObject)root["experimental"]!["clash_api"]!)["secret"] = keys.ClashSecret;

        // Раздел заводится только при надобности: пустой массив endpoints
        // движок принимает, но лишняя секция в конфиге — лишний повод
        // разбираться, откуда она взялась.
        var endpoints = BuildEndpoints(usable, tags);

        if (endpoints.Count > 0)
            root["endpoints"] = endpoints;

        // Кэш движка нужен двоим. MASQUE: движок заводит себе учётную запись
        // Cloudflare сам и хранит её там; без кэша он регистрировался бы
        // заново при каждом запуске, плодя записи и теряя единственное, ради
        // чего всё затевалось, — работать, когда подписки уже нет. И память
        // подставных адресов (с 20.10, по выключателю): без неё после
        // перезапуска имена «через VPN» получают другие fakeip, а браузер
        // со старыми в кэше упирается в отказ. Иначе файл не заводится:
        // он переживает удаление программы и хранит ещё и выбор в селекторе.
        bool masque = usable.Any(s => s.IsSelfRegistering);
        bool useFakeIp = options.Scope == TunnelScope.ProxyOnly || options.FakeIpInFullTunnel;
        bool storeFakeIp = options.StoreFakeIp && useFakeIp;

        if (masque || storeFakeIp)
        {
            var cache = Path.GetFullPath(options.CachePath);

            // Каталог заводим мы: движок его не создаёт и просто падает,
            // а падение на старте — это весь туннель, а не один выход.
            var directory = Path.GetDirectoryName(cache);

            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var cacheFile = new JsonObject
            {
                ["enabled"] = true,
                ["path"] = cache,
            };

            if (masque)
                cacheFile["store_masque_config"] = true;

            if (storeFakeIp)
                cacheFile["store_fakeip"] = true;

            ((JsonObject)root["experimental"]!)["cache_file"] = cacheFile;
        }

        bool preferredMissing = usable.Count > 0
            && !string.IsNullOrWhiteSpace(options.PreferredServerTag)
            && !usable.Any(s => tags[s].Equals(options.PreferredServerTag, StringComparison.OrdinalIgnoreCase));

        var missingPools = new List<MissingPoolPreferred>();
        foreach (var pool in poolsInUse)
        {
            if (string.IsNullOrWhiteSpace(pool.Preferred))
                continue;

            var members = PoolMembers(pool, usable, tags);
            bool matched = members.Any(s =>
                tags[s].Equals(pool.Preferred, StringComparison.OrdinalIgnoreCase)
                || s.Tag.Equals(pool.Preferred, StringComparison.OrdinalIgnoreCase));
            if (!matched)
                missingPools.Add(new MissingPoolPreferred(pool.Id, pool.Name, pool.Preferred));
        }

        return new CompilationResult
        {
            Json = root.ToJsonString(SerializerOptions),
            UsedServers = usable,
            SkippedServers = skipped,
            ServerTags = tags,
            PreferredServerMissing = preferredMissing,
            MissingPoolPreferred = missingPools,
            DroppedTunRoutes = droppedTunRoutes,
        };
    }

    /// <summary>
    /// Устойчивый маркер в сообщении <see cref="DescribeNoUsableServers"/>, когда панель подписки
    /// вместо рабочих VPN-серверов прислала только сообщения-заглушки (отчёт NZ-771601, 28.12).
    /// </summary>
    public const string PanelStubsErrorMarker = "панель подписки вместо рабочих VPN-серверов прислала сообщения (заглушка)";

    /// <summary>
    /// Понятное объяснение, почему в конфиге туннеля не осталось ни одного рабочего VPN-выхода
    /// (отчёты NZ-7C5F6D, 14.12 и NZ-771601, 28.12: подписка отдала заглушки вроде
    /// «Limit of devices reached» / «Достигнут лимит устройств» на 0.0.0.0).
    /// </summary>
    public static string DescribeNoUsableServers(IReadOnlyList<ProxyServer> skipped)
    {
        if (skipped.Count == 0)
            return "Конфиг не собрался: среди полученных записей нет ни одного рабочего VPN-сервера.";

        if (skipped.All(s => !s.HasDialableAddress))
        {
            var notes = skipped
                .Select(s => string.IsNullOrWhiteSpace(s.Tag) ? "(без имени)" : s.Tag.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var shown = notes.Take(5).ToList();
            var moreStubs = notes.Count > 5 ? $" и ещё {notes.Count - 5}" : string.Empty;
            var msg = $"Конфиг не собрался: {PanelStubsErrorMarker}: {string.Join("; ", shown)}{moreStubs}.";

            if (LooksLikeDeviceLimitNotice(notes))
            {
                msg += " Удалите лишнее привязанное устройство в личном кабинете или боте вашего VPN-провайдера "
                    + "(другой VPN-клиент на этом ПК, например Happ, считается отдельным устройством) "
                    + "и обновите подписку на вкладке «VPN».";
            }
            else if (LooksLikeExpiredNotice(notes))
            {
                msg += " Похоже, срок действия подписки закончился — продлите её у вашего VPN-провайдера "
                    + "или отключите на вкладке «VPN».";
            }

            return msg;
        }

        var details = skipped
            .Take(5)
            .Select(s =>
            {
                var tag = string.IsNullOrWhiteSpace(s.Tag) ? "(без имени)" : s.Tag.Trim();
                var reason = s.Unusable;
                return string.IsNullOrWhiteSpace(reason) ? tag : $"{tag} ({reason})";
            })
            .ToList();

        var more = skipped.Count > 5 ? $" и ещё {skipped.Count - 5}" : string.Empty;
        return $"Конфиг не собрался: среди полученных записей нет ни одного рабочего VPN-сервера "
            + $"(отброшено {skipped.Count}: {string.Join("; ", details)}{more}).";
    }

    internal static bool LooksLikeExpiredNotice(IEnumerable<string> notes)
    {
        foreach (var note in notes)
        {
            if (note.Contains("подписка закончилась", StringComparison.OrdinalIgnoreCase)
                || note.Contains("подписка истекла", StringComparison.OrdinalIgnoreCase)
                || note.Contains("подписка неактивна", StringComparison.OrdinalIgnoreCase)
                || note.Contains("срок подписки", StringComparison.OrdinalIgnoreCase)
                || note.Contains("продлите подписку", StringComparison.OrdinalIgnoreCase)
                || note.Contains("subscription expired", StringComparison.OrdinalIgnoreCase)
                || note.Contains("subscription ended", StringComparison.OrdinalIgnoreCase)
                || note.Contains("plan expired", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool LooksLikeDeviceLimitNotice(IEnumerable<string> notes)
    {
        foreach (var note in notes)
        {
            if (note.Contains("лимит устройств", StringComparison.OrdinalIgnoreCase)
                || note.Contains("лимита устройств", StringComparison.OrdinalIgnoreCase)
                || note.Contains("превышен лимит", StringComparison.OrdinalIgnoreCase)
                || note.Contains("limit of devices", StringComparison.OrdinalIgnoreCase)
                || note.Contains("device limit", StringComparison.OrdinalIgnoreCase)
                || note.Contains("devices limit", StringComparison.OrdinalIgnoreCase)
                || note.Contains("hwid limit", StringComparison.OrdinalIgnoreCase)
                || note.Contains("too many devices", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Чем движок проверяет сертификаты: встроенным списком корней Mozilla,
    /// а не хранилищем Windows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// sing-box падал сам с 0xc0000005 в <c>crypto/x509</c> (<c>systemVerify</c>) —
    /// <c>root_windows.go</c>, <c>CertFreeCertificateChain</c>: 11.10, 12.10
    /// и ещё четыре раза в журнале владельца к 19.10; надзор поднимал его
    /// за 2–10 с, и туннель на это время пропадал. Своим списком Go проверяет цепочку сам и к
    /// Windows не обращается вовсе — тот путь, где падало, не вызывается.
    /// </para>
    /// <para>
    /// Цена: корни, поставленные в Windows руками, движок больше не знает.
    /// Это корпоративный перехват и проверка HTTPS антивирусом, если она
    /// перехватывает и сам sing-box, — тогда его DoH и серверы с настоящим
    /// TLS не пройдут проверку. Серверы REALITY и с <c>insecure</c> сертификат
    /// так не проверяют и не заденутся. Вживую не проверено (19.10).
    /// </para>
    /// </remarks>
    private static JsonObject Certificates() => new() { ["store"] = "mozilla" };

    /// <summary>
    /// Собирает минимальный конфиг для проверки одного сервера.
    /// </summary>
    /// <remarks>
    /// Ни TUN, ни fakeip, ни маршрутов: только локальный инбаунд <c>mixed</c>
    /// (он же SOCKS, он же HTTP-прокси) и один исходящий. Такой конфиг
    /// запускается без прав администратора и не трогает систему — именно то,
    /// что нужно, чтобы отделить неисправность транспорта от проблем
    /// маршрутизации.
    /// </remarks>
    private const string ProbeDnsServer = "8.8.8.8";

    /// <summary>Тег автоподбора по задержке; спрятан за селектором.</summary>
    private const string LatencyTag = "auto-latency";

    /// <summary>Резолвер для имён самих серверов подписки, всегда в обход туннеля.</summary>
    private const string BootstrapTag = "bootstrap";

    private const string OverrideTag = "pinned";

    /// <summary>Имя-сигнал Mozilla: NXDOMAIN на него выключает DoH Firefox по умолчанию.</summary>
    internal const string FirefoxCanary = "use-application-dns.net";

    /// <param name="resolvedAddress">
    /// Адрес сервера, выясненный заранее и в обход системного резолвера.
    /// <c>null</c> — оставить имя, пусть разрешает сам sing-box.
    /// </param>
    /// <param name="keys">
    /// Учётка входа пробника; <c>null</c> — без пароля. Пробник живёт секунды,
    /// но замер подписки из десятков серверов держит входы открытыми минутами,
    /// и каждый из них — прямой путь через сервер подписки (см. EngineKeys).
    /// </param>
    public string CompileProbeConfig(
        ProxyServer server,
        int listenPort,
        string? logPath,
        string logLevel = "debug",
        string? resolvedAddress = null,
        EngineKeys? keys = null,
        TlsFragment fragment = TlsFragment.Off,
        bool realityMlkem = false)
    {
        var log = new JsonObject { ["level"] = logLevel, ["timestamp"] = true };

        if (!string.IsNullOrEmpty(logPath))
            log["output"] = Path.GetFullPath(logPath);

        var probe = new JsonObject
        {
            ["type"] = "mixed",
            ["tag"] = "probe-in",
            ["listen"] = "127.0.0.1",
            ["listen_port"] = listenPort,
        };

        if (keys is { User.Length: > 0 })
        {
            probe["users"] = new JsonArray
            {
                new JsonObject { ["username"] = keys.User, ["password"] = keys.Password },
            };
        }

        var root = new JsonObject
        {
            ["log"] = log,

            // Тем же, что у движка: замер сервера обязан проверять его
            // сертификат так же, как потом будет проверять туннель.
            ["certificate"] = Certificates(),
            ["inbounds"] = new JsonArray { probe },
            ["outbounds"] = server.IsEndpoint
                ? new JsonArray { new JsonObject { ["type"] = "direct", ["tag"] = "direct" } }
                : new JsonArray
                {
                    Fragment(PinAddress(BuildOutbound(server, "probe-out", realityMlkem), server, resolvedAddress), fragment),
                    new JsonObject { ["type"] = "direct", ["tag"] = "direct" },
                },
            ["route"] = new JsonObject
            {
                ["rules"] = new JsonArray
                {
                    // Запросы к резолверу обязаны идти мимо прокси. Иначе выходит
                    // замкнутый круг: чтобы разрешить имя сервера, нужен прокси,
                    // а чтобы поднять прокси — разрешить имя.
                    //
                    // Через detour у DNS-сервера это не выражается: sing-box 1.13
                    // отвергает detour в пустой direct-исходящий с формулировкой
                    // «makes no sense». Поэтому развязка сделана правилом маршрута.
                    new JsonObject
                    {
                        ["ip_cidr"] = new JsonArray { ProbeDnsServer + "/32" },
                        ["outbound"] = "direct",
                    },
                },
                ["final"] = "probe-out",
                ["auto_detect_interface"] = true,
                ["default_domain_resolver"] = new JsonObject { ["server"] = "probe-dns" },
            },
            ["dns"] = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["tag"] = "probe-dns",
                        ["type"] = "udp",
                        ["server"] = ProbeDnsServer,
                    },
                },
            },
        };

        // Endpoint проверяется ровно так же, как исходящий: разница только
        // в том, каким разделом он описан. Без этого «Замерить все» молча
        // объявляло бы WARP мёртвым — конфиг проверки собирался бы с исходящим,
        // которого для WireGuard не бывает. Для WireGuard также подставляем
        // заранее разрешённый адрес, если он передан (у MASQUE узла нет).
        if (server.IsEndpoint)
        {
            var probeServer = server.Protocol == ProxyProtocol.Wireguard
                && !string.IsNullOrEmpty(resolvedAddress)
                && !string.Equals(resolvedAddress, server.Host, StringComparison.OrdinalIgnoreCase)
                    ? server with { Host = resolvedAddress }
                    : server;

            root["endpoints"] = BuildEndpoints(
                [probeServer],
                new Dictionary<ProxyServer, string>(ReferenceEqualityComparer.Instance) { [probeServer] = "probe-out" });
        }

        return root.ToJsonString(SerializerOptions);
    }

    /// <summary>
    /// Запись одного исходящего сервера в пакетном конфиге пробника
    /// (<see cref="CompileBatchProbeConfig"/>).
    /// </summary>
    public sealed record BatchProbeEntry(
        ProxyServer Server,
        string OutboundTag,
        string AuthUser,
        string? ResolvedAddress = null,
        bool RealityMlkem = false);

    /// <summary>
    /// Собирает конфиг одного временного <c>sing-box</c> без TUN для пакетной проверки
    /// десятков серверов разом: один локальный SOCKS5-вход на петле с общим случайным
    /// паролем и разводкой каждого сервера по <c>auth_user</c>.
    /// </summary>
    /// <remarks>
    /// Вместо запуска десятков отдельных процессов <c>sing-box.exe</c> (каждый по ~0,5–1 с
    /// старта и проверке антивирусом) один процесс поднимается за ~0,5 с и позволяет
    /// проверять 24–32 сервера одновременно через <c>socks5://uN:pass@127.0.0.1:port</c>.
    /// Записи с <see cref="ProxyServer.IsEndpoint"/> пропускаются (их проверяют одиночной пробой).
    /// Порядок в <c>outbounds</c>: индекс <c>0</c> всегда <c>"direct"</c>, далее non-endpoint записи по порядку.
    /// </remarks>
    public string CompileBatchProbeConfig(
        IReadOnlyList<BatchProbeEntry> entries,
        int listenPort,
        string password,
        string? logPath,
        string logLevel = "error",
        TlsFragment fragment = TlsFragment.Off)
    {
        var log = new JsonObject { ["level"] = logLevel, ["timestamp"] = true };
        if (!string.IsNullOrEmpty(logPath))
            log["output"] = Path.GetFullPath(logPath);

        var users = new JsonArray();
        var outbounds = new JsonArray
        {
            new JsonObject { ["type"] = "direct", ["tag"] = "direct" },
        };
        var rules = new JsonArray
        {
            new JsonObject
            {
                ["ip_cidr"] = new JsonArray { ProbeDnsServer + "/32" },
                ["outbound"] = "direct",
            },
        };

        foreach (var entry in entries)
        {
            if (entry.Server.IsEndpoint)
                continue;

            users.Add(new JsonObject
            {
                ["username"] = entry.AuthUser,
                ["password"] = password,
            });
            outbounds.Add(Fragment(
                PinAddress(BuildOutbound(entry.Server, entry.OutboundTag, entry.RealityMlkem), entry.Server, entry.ResolvedAddress),
                fragment));
            rules.Add(new JsonObject
            {
                ["auth_user"] = new JsonArray { entry.AuthUser },
                ["outbound"] = entry.OutboundTag,
            });
        }

        var inbound = new JsonObject
        {
            ["type"] = "socks",
            ["tag"] = "batch-in",
            ["listen"] = "127.0.0.1",
            ["listen_port"] = listenPort,
            ["users"] = users,
        };

        var root = new JsonObject
        {
            ["log"] = log,
            ["certificate"] = Certificates(),
            ["inbounds"] = new JsonArray { inbound },
            ["outbounds"] = outbounds,
            ["route"] = new JsonObject
            {
                ["rules"] = rules,
                ["final"] = "direct",
                ["auto_detect_interface"] = true,
                ["default_domain_resolver"] = new JsonObject { ["server"] = "probe-dns" },
            },
            ["dns"] = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["tag"] = "probe-dns",
                        ["type"] = "udp",
                        ["server"] = ProbeDnsServer,
                    },
                },
            },
        };

        return root.ToJsonString(SerializerOptions);
    }

    /// <summary>
    /// Пишет конфиг на диск в UTF-8 <b>без BOM</b>.
    /// </summary>
    /// <remarks>
    /// Существенно: разборщик JSON в Go спотыкается о метку порядка байт и
    /// падает с «invalid character 'ï' looking for beginning of value».
    /// </remarks>
    public static void WriteToFile(string path, string json)
    {
        AtomicFile.WriteAllText(path, json);
        // Сбрасываем in-process кэши сразу после записи: быстрый перезапуск в ту же миллисекунду
        // с одинаковой длиной файла (смена секрета той же длины) иначе вернул бы старые пароли.
        EngineKeys.Invalidate(path);
        EnginePorts.Invalidate(path);
        TunnelEndpoints.Invalidate(path);
        WriteStamp(path);
    }

    /// <summary>Путь к отметке о том, кто собрал конфиг.</summary>
    public static string StampPathFor(string configPath) => configPath + ".built-by";

    /// <summary>
    /// Оставляет рядом с конфигом отметку о собравшей его версии.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отдельным файлом, а не полем внутри: sing-box разбирает свой конфиг
    /// строго и на незнакомый ключ ругается.
    /// </para>
    /// <para>
    /// Заведено потому, что развёрнутых копий бывает несколько, и старая молча
    /// пересобирает конфиг по-своему. Трижды за один день выходило так, что
    /// исправление внесено, конфиг свежий по времени, а собрала его прошлая
    /// версия — и поле, которого она не знает, в файл не попадало. По времени
    /// это не видно никак: конфиг пересобирается при каждом запуске.
    /// </para>
    /// </remarks>
    private static void WriteStamp(string configPath)
    {
        try
        {
            var version = typeof(SingBoxConfigCompiler).Assembly.GetName().Version?.ToString() ?? "неизвестна";

            AtomicFile.WriteAllText(
                StampPathFor(configPath),
                $"{version}\n{DateTimeOffset.Now:O}\n");
        }
        catch (Exception)
        {
            // Отметка — удобство, а не условие работы.
        }
    }

    /// <summary>
    /// Теги должны быть уникальны — sing-box адресует outbound'ы по ним, а имена
    /// серверов в подписках повторяются.
    /// </summary>
    private static Dictionary<ProxyServer, string> AssignUniqueTags(IReadOnlyList<ProxyServer> servers, SingBoxOptions options)
    {
        // Сравнение по ссылке: две одинаковые по полям записи ProxyServer не должны
        // перезаписывать друг друга в словаре тегов.
        var tags = new Dictionary<ProxyServer, string>(ReferenceEqualityComparer.Instance);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "direct",
            "auto",
            options.SelectorTag,
            LatencyTag,
            SingBoxOptions.DnsPathTag,
            SingBoxOptions.ProxyExitTag,
        };

        foreach (var pool in options.Pools)
        {
            used.Add(ServerPools.SelectorTag(pool.Id));
            used.Add(ServerPools.LatencyTag(pool.Id));
        }

        foreach (var server in servers)
        {
            var baseTag = string.IsNullOrWhiteSpace(server.Tag) ? $"{server.Host}:{server.Port}" : server.Tag.Trim();
            var tag = baseTag;

            for (int suffix = 2; !used.Add(tag); suffix++)
                tag = $"{baseTag} #{suffix}";

            tags[server] = tag;
        }

        return tags;
    }

    /// <summary>Адрес — сетью: «35.190.80.1» → «35.190.80.1/32»; сеть и не адрес — как есть.</summary>
    /// <remarks>
    /// <c>route_address</c> и <c>route_exclude_address</c> sing-box принимает
    /// только с маской, а без неё отвергает весь конфиг: туннель не поднимается
    /// вовсе. 13.10 у владельца так лёг туннель от одного своего адреса
    /// «через VPN» из «Маршрутов» — AddressInput хранит одиночный адрес без
    /// маски, и с 12.10 (0.15.2) он шёл в конфиг как есть. Моя ошибка: проверял
    /// подсети, а не адрес. В <c>ip_cidr</c> правил — тем же видом, для единообразия.
    /// </remarks>
    public static string Prefix(string value)
    {
        var text = value.Trim();

        // Канонизируем CIDR с обнулением хостовых битов (1.2.3.4/24 → 1.2.3.0/24)
        // и разворачиванием IPv4-mapped IPv6 (отчёт NZ-3756A5, 26.12).
        if (AddressInput.Normalize(text) is { } clean)
        {
            if (clean.Contains('/'))
                return clean;

            return clean + (clean.Contains(':') ? "/128" : "/32");
        }

        if (text.Contains('/') || !IPAddress.TryParse(text, out var address))
            return text;

        return text + (address.AddressFamily == AddressFamily.InterNetworkV6 ? "/128" : "/32");
    }

    private static IReadOnlyList<string> CollectProxyAddresses(RuleSet ruleSet)
    {
        if (ruleSet.Operating != OperatingMode.Selective)
            return Array.Empty<string>();

        var proxied = ruleSet.Rules.Where(r => r.Enabled && !r.Off && r.Mode == RoutingMode.Proxy);

        // Список адресов — то же правило по адресу, только файлом. До 01.10
        // сюда шли одни одиночные адреса, и часть «Звук голоса (адреса)»
        // через VPN в туннель ничего не заводила: правило в маршрутах
        // движка стояло, а пакеты до TUN не доходили.
        return proxied
            .Where(r => r.Match == MatchKind.Ip)
            .Select(r => r.Value)
            .Concat(proxied
                .Where(r => r.Match == MatchKind.IpSet)
                .SelectMany(r => r.IpSetCidrs))
            .Concat(proxied
                .Where(r => r.Match == MatchKind.HostList)
                .SelectMany(r => r.HostListCidrs))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static JsonObject BuildDns(
        SingBoxOptions options,
        bool haveServers, RuleSet ruleSet)
    {
        // В ProxyStrict нет прямых маршрутов и исключений, поэтому раздельный DNS сводится к туннельному.
        bool splitDns = options.IsSplitDns(haveServers) && ruleSet.Operating != OperatingMode.ProxyStrict;
        bool useFakeIp = options.Scope == TunnelScope.ProxyOnly || options.FakeIpInFullTunnel;
        var servers = new JsonArray();

        bool throughTunnel = !options.RouterDns && !options.IsLocalDnsUpstream
            && (options.DnsThroughTunnel
                || options.DnsMode == Core.DnsMode.Tunnel
                || (options.IsSplitDns(haveServers) && ruleSet.Operating == OperatingMode.ProxyStrict))
            && haveServers;
        bool viaPath = !splitDns && !options.RouterDns && !options.IsLocalDnsUpstream
            && options.DnsViaAuto && !throughTunnel && haveServers;

        var primaryAddress = throughTunnel ? options.EffectiveTunnelDnsAddress : options.EffectiveDirectDnsAddress;
        if (options.IsLocalDnsUpstream && string.Equals(primaryAddress, "localhost", StringComparison.OrdinalIgnoreCase))
            primaryAddress = "127.0.0.1";

        bool directNeedsResolve = !options.RouterDns && !options.IsLocalDnsUpstream
            && !IPAddress.TryParse(options.EffectiveDirectDnsAddress, out _);
        bool tunnelNeedsResolve = splitDns && !IPAddress.TryParse(options.EffectiveTunnelDnsAddress, out _);
        bool localPrimaryNeedsResolve = !splitDns && options.IsLocalDnsUpstream && !IPAddress.TryParse(primaryAddress, out _);

        // Имена серверов подписки, панелей и доменных DNS-серверов — мимо туннеля.
        bool primaryNeedsBootstrap = splitDns || throughTunnel || viaPath
            || directNeedsResolve || tunnelNeedsResolve || localPrimaryNeedsResolve;
        bool bootstrap = primaryNeedsBootstrap;

        if (splitDns)
        {
            var dnsTunnel = BuildDnsServerNode(
                SingBoxOptions.DnsTunnelTag,
                options.EffectiveTunnelDnsType,
                options.EffectiveTunnelDnsAddress,
                options.EffectiveTunnelDnsPort,
                options.EffectiveTunnelDnsName,
                options.EffectiveTunnelDnsPath,
                detour: options.SelectorTag,
                domainResolver: tunnelNeedsResolve ? BootstrapTag : null);
            servers.Add(dnsTunnel);

            var dnsDirect = BuildDnsServerNode(
                SingBoxOptions.DnsDirectTag,
                options.EffectiveDirectDnsType,
                options.EffectiveDirectDnsAddress,
                options.EffectiveDirectDnsPort,
                options.EffectiveDirectDnsName,
                options.EffectiveDirectDnsPath,
                detour: null,
                domainResolver: directNeedsResolve ? BootstrapTag : null);
            servers.Add(dnsDirect);
        }
        else
        {
            var primaryType = throughTunnel ? options.EffectiveTunnelDnsType : options.EffectiveDirectDnsType;
            var primaryName = throughTunnel ? options.EffectiveTunnelDnsName : options.EffectiveDirectDnsName;
            var primaryPath = throughTunnel ? options.EffectiveTunnelDnsPath : options.EffectiveDirectDnsPath;
            var primaryPort = throughTunnel ? options.EffectiveTunnelDnsPort : options.EffectiveDirectDnsPort;

            var remote = BuildDnsServerNode(
                "remote",
                options.RouterDns ? "udp" : primaryType,
                options.RouterDns ? options.DnsServer : primaryAddress,
                options.RouterDns ? 53 : primaryPort,
                options.RouterDns ? null : primaryName,
                options.RouterDns ? null : primaryPath,
                detour: throughTunnel ? options.SelectorTag : viaPath ? SingBoxOptions.DnsPathTag : null,
                domainResolver: !options.RouterDns && !IPAddress.TryParse(primaryAddress, out _)
                    ? BootstrapTag
                    : null,
                bindInterface: options.RouterDns ? options.RouterDnsInterface : null);
            servers.Add(remote);
        }

        // Именованные пользовательские профили DNS и inline-выбор из PathWindow (direct:<ip> / tunnel:<ip>):
        // добавляем только те серверы, на которые реально ссылаются активные правила, чтобы не раздувать singbox.json.
        var compiledProfiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usedDnsTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "remote",
            "fake",
            BootstrapTag,
            OverrideTag,
            SingBoxOptions.DnsDirectTag,
            SingBoxOptions.DnsTunnelTag,
            SingBoxOptions.DnsRouterTag,
            SingBoxOptions.DnsTcpTag,
            SingBoxOptions.DnsSpareTag,
        };
        bool anyProfileNeedsBootstrap = false;
        bool anyRuleNeedsRouter = false;
        bool anyRuleHasDns = false;
        bool extraDirect = false;
        bool extraTunnel = false;

        if (!options.IgnoreRouteDns && !options.RouterDns && !options.IsLocalDnsUpstream
            && ruleSet.Operating != OperatingMode.ProxyStrict)
        {
            var referenced = ruleSet.Rules
                .Where(r => r.Enabled && !r.Off && r.Match is MatchKind.Domain or MatchKind.HostList && !string.IsNullOrWhiteSpace(r.Dns))
                .Select(r => DnsProfiles.NormalizeId(r.Dns)!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            anyRuleHasDns = referenced.Count > 0;
            anyRuleNeedsRouter = referenced.Contains(DnsProfiles.Router);

            // В простых режимах (Напрямую / Через туннель) отдельные серверы dns-direct / dns-tunnel
            // поднимаются по требованию, если на них ссылаются активные правила маршрутов.
            if (!splitDns && throughTunnel && referenced.Contains(DnsProfiles.Direct))
            {
                extraDirect = true;
                bool extraDirectNeedsResolve = !IPAddress.TryParse(options.EffectiveDirectDnsAddress, out _);
                if (extraDirectNeedsResolve)
                    anyProfileNeedsBootstrap = true;

                servers.Add(BuildDnsServerNode(
                    SingBoxOptions.DnsDirectTag,
                    options.EffectiveDirectDnsType,
                    options.EffectiveDirectDnsAddress,
                    options.EffectiveDirectDnsPort,
                    options.EffectiveDirectDnsName,
                    options.EffectiveDirectDnsPath,
                    detour: null,
                    domainResolver: extraDirectNeedsResolve ? BootstrapTag : null));
            }

            if (!splitDns && !throughTunnel && haveServers && referenced.Contains(DnsProfiles.Tunnel))
            {
                extraTunnel = true;
                bool extraTunnelNeedsResolve = !IPAddress.TryParse(options.EffectiveTunnelDnsAddress, out _);
                anyProfileNeedsBootstrap = true;

                servers.Add(BuildDnsServerNode(
                    SingBoxOptions.DnsTunnelTag,
                    options.EffectiveTunnelDnsType,
                    options.EffectiveTunnelDnsAddress,
                    options.EffectiveTunnelDnsPort,
                    options.EffectiveTunnelDnsName,
                    options.EffectiveTunnelDnsPath,
                    detour: options.SelectorTag,
                    domainResolver: extraTunnelNeedsResolve ? BootstrapTag : null));
            }

            foreach (var profile in options.DnsProfiles)
            {
                if (!referenced.Contains(profile.Id) || !DnsProfiles.TryNormalize(profile, out var clean, out _) || clean is null)
                    continue;

                if (compiledProfiles.ContainsKey(clean.Id))
                    continue;

                var known = DnsSurvey.ByAddress(clean.Server);
                var serverAddress = known?.TlsAddress ?? clean.Server;
                var serverName = clean.ServerName ?? known?.TlsName;
                var dohPath = clean.Path ?? known?.DohPath;
                bool needsResolve = !IPAddress.TryParse(serverAddress, out _);
                bool profileViaTunnel = clean.ViaTunnel && haveServers;
                if (needsResolve || profileViaTunnel)
                    anyProfileNeedsBootstrap = true;

                var tag = SingBoxOptions.DnsProfilePrefix + clean.Id;
                usedDnsTags.Add(tag);
                compiledProfiles[clean.Id] = tag;
                servers.Add(BuildDnsServerNode(
                    tag,
                    clean.Type,
                    serverAddress,
                    clean.Port,
                    serverName,
                    dohPath,
                    detour: profileViaTunnel ? options.SelectorTag : null,
                    domainResolver: needsResolve ? BootstrapTag : null));
            }

            foreach (var key in referenced)
            {
                if (compiledProfiles.ContainsKey(key) || !DnsProfiles.TryParseCustom(key, out var customServer, out var customViaTunnel))
                    continue;

                var known = DnsSurvey.ByAddress(customServer);
                var serverAddress = known?.TlsAddress ?? customServer;
                var serverName = known?.TlsName;
                var dohPath = known?.DohPath;
                bool needsResolve = !IPAddress.TryParse(serverAddress, out _);
                bool viaTunnel = customViaTunnel && haveServers;
                if (needsResolve || viaTunnel)
                    anyProfileNeedsBootstrap = true;

                var tag = CustomDnsTag(key, usedDnsTags);
                compiledProfiles[key] = tag;
                servers.Add(BuildDnsServerNode(
                    tag,
                    "https",
                    serverAddress,
                    port: null,
                    serverName,
                    dohPath,
                    detour: viaTunnel ? options.SelectorTag : null,
                    domainResolver: needsResolve ? BootstrapTag : null));
            }
        }

        // При throughTunnel (включая ProxyStrict + Split-DNS) прямые failover-ступени запрещены:
        // иначе сторож переключит clash_mode на dns-spare/dns-tcp и пустит DNS мимо VPN.
        bool dnsTcpStep = !throughTunnel && options.DnsTcpStep;
        bool dnsSpareStep = !throughTunnel && options.DnsSpareStep;
        bool spareNeedsResolve = dnsSpareStep && !IPAddress.TryParse(options.DnsSpare!.TlsAddress, out _);

        bootstrap = bootstrap || anyProfileNeedsBootstrap || spareNeedsResolve;

        bool localZonesUseRouter = options.HandleLocalZones && options.RouteLocalZonesToRouter && options.HasLocalZonesRouter;
        bool emitRouterServer = (localZonesUseRouter || anyRuleNeedsRouter) && options.HasLocalZonesRouter;

        if (emitRouterServer)
        {
            servers.Add(new JsonObject
            {
                ["tag"] = SingBoxOptions.DnsRouterTag,
                ["type"] = "udp",
                ["server"] = options.LocalZonesRouterAddress!,
                ["server_port"] = 53,
                ["bind_interface"] = options.LocalZonesRouterInterface!,
            });
        }

        if (useFakeIp)
        {
            var fake = new JsonObject
            {
                ["tag"] = "fake",
                ["type"] = "fakeip",
                ["inet4_range"] = options.FakeIpV4Range,
            };

            if (options.Ipv6)
                fake["inet6_range"] = options.FakeIpV6Range;

            servers.Add(fake);
        }

        // Ступень «по TCP» (только при явном разрешении AllowPlaintextTcpFallback или прежнем DnsViaAuto).
        if (dnsTcpStep)
        {
            servers.Add(new JsonObject
            {
                ["tag"] = SingBoxOptions.DnsTcpTag,
                ["type"] = "tcp",
                ["server"] = options.EffectiveDirectDnsAddress,
            });
        }

        // Запасной шифрованный резолвер — прямым путём, без detour; включается режимом Clash API.
        if (dnsSpareStep)
        {
            var spare = new JsonObject
            {
                ["tag"] = SingBoxOptions.DnsSpareTag,
                ["type"] = "https",
                ["server"] = options.DnsSpare!.TlsAddress,
                ["tls"] = new JsonObject { ["server_name"] = options.DnsSpare.TlsName },
            };

            if (spareNeedsResolve)
                spare["domain_resolver"] = BootstrapTag;

            if (options.DnsSpare.DohPath is { } path && path != "/dns-query")
                spare["path"] = path;

            servers.Add(spare);
        }

        if (bootstrap)
        {
            // Имена самих серверов подписки разрешаются в обход туннеля,
            // иначе замкнутый круг: чтобы поднять туннель, нужно разрешить
            // имя сервера, а чтобы разрешить — уже иметь туннель.
            servers.Add(new JsonObject
            {
                ["tag"] = BootstrapTag,
                ["type"] = "local",
            });
        }

        // Подставленные адреса идут отдельным резолвером типа hosts. Первым
        // правилом, раньше fakeip: у такого имени настоящего адреса нет,
        // и отдать вместо него fakeip значило бы завести соединение в туннель,
        // где его точно так же не с кем установить.
        if (options.AddressOverrides.Count > 0)
        {
            var predefined = new JsonObject();

            foreach (var (host, address) in options.AddressOverrides)
                predefined[host] = new JsonArray { address };

            servers.Add(new JsonObject
            {
                ["tag"] = OverrideTag,
                ["type"] = "hosts",
                ["predefined"] = predefined,
            });
        }

        // independent_cache не пишется: в 1.14.0 он объявлен устаревшим, а в
        // 1.16.0 будет убран, и кэш там разделяется сам по резолверам. Держать
        // ключ до последнего значило бы чинить его по чужому расписанию —
        // в тот день, когда движок обновится и конфиг перестанет собираться.
        var dns = new JsonObject
        {
            ["servers"] = servers,
        };

        // Fakeip выдаёт каждому домену собственный адрес, поэтому соответствие
        // «адрес → домен» точное 1:1, и доменные правила работают без догадок
        // по реальным адресам CDN.
        var rules = new JsonArray
        {
            // Сигнал Firefox: «в этой сети свой DoH не включать». Firefox,
            // которому DoH не включали руками, спрашивает это имя у системного
            // резолвера и при NXDOMAIN ходит в DNS Windows — то есть к нам.
            // Иначе он разрешал имена сам, по DoH мимо движка: имена «через VPN»
            // получали настоящие адреса вместо fakeip и в «Гибриде» шли мимо
            // туннеля (замер 04.10). Включённый руками DoH сигнал не слушает —
            // про него говорит «Диагностика» (BrowserDoh).
            new JsonObject
            {
                ["domain"] = new JsonArray { FirefoxCanary },
                ["action"] = "predefined",
                ["rcode"] = "NXDOMAIN",
            },
        };

        if (options.AddressOverrides.Count > 0)
        {
            var names = new JsonArray();

            foreach (var host in options.AddressOverrides.Keys)
                names.Add(host);

            rules.Add(new JsonObject
            {
                ["domain"] = names,
                ["server"] = OverrideTag,
            });
        }

        bool remoteTcpStep = !splitDns && dnsTcpStep;
        bool remoteSpareStep = !splitDns && dnsSpareStep;

        // Инфраструктурные домены транспортных модов (реле, брокеры) обязаны
        // получать настоящий адрес, а не FakeIP, во всех режимах — включая
        // ProxyStrict, ProxyAll и ProxyOnly, иначе процесс транспорта не
        // поднимет соединение сам с собой.
        var directBypassDomains = NormalizeDirectBypassDomains(options.DirectBypassDomains);
        if (directBypassDomains.Count > 0)
        {
            var bypassRule = PanelDnsRule(directBypassDomains, primaryNeedsBootstrap ? BootstrapTag : "remote");
            foreach (var rule in ExpandFailoverRules([bypassRule], "remote", remoteTcpStep, remoteSpareStep, tunnelFallback: false))
                rules.Add(rule);
        }

        // Локальные зоны домашней сети (.lan, .local, .home.arpa и др.):
        // при включённом dnsLeakGuard уходят в dns-router (если задан в LAN)
        // или получают быстрый NXDOMAIN, не утекая в публичные DNS-резолверы.
        if (options.HandleLocalZones && !options.RouterDns && !options.IsLocalDnsUpstream)
        {
            var localSuffixes = new JsonArray();
            foreach (var suffix in DnsProfiles.LocalZoneSuffixes)
                localSuffixes.Add(suffix);

            rules.Add(localZonesUseRouter
                ? new JsonObject
                {
                    ["domain_suffix"] = localSuffixes,
                    ["server"] = SingBoxOptions.DnsRouterTag,
                }
                : new JsonObject
                {
                    ["domain_suffix"] = localSuffixes,
                    ["action"] = "predefined",
                    ["rcode"] = "NXDOMAIN",
                });
        }

        var directPanels = options.Scope != TunnelScope.ProxyOnly && ruleSet.Operating != OperatingMode.ProxyStrict
            ? DirectPanelHosts(options.PanelHosts, ruleSet)
            : [];

        string finalTag;

        if (splitDns)
        {
            bool fullTunnelDefault = ruleSet.Operating is OperatingMode.ProxyAll or OperatingMode.ProxyStrict
                || (ruleSet.Operating == OperatingMode.Selective && ruleSet.DefaultMode == RoutingMode.Proxy);
            finalTag = fullTunnelDefault
                ? SingBoxOptions.DnsTunnelTag
                : ruleSet.Operating == OperatingMode.Selective
                    && ruleSet.DefaultMode == RoutingMode.Desync
                    && options.DesyncDnsViaTunnel
                        ? SingBoxOptions.DnsTunnelTag
                        : SingBoxOptions.DnsDirectTag;

            if (ruleSet.Operating == OperatingMode.Selective)
            {
                if (options.Scope != TunnelScope.ProxyOnly && directPanels.Count > 0)
                    rules.Add(PanelDnsRule(directPanels, BootstrapTag));

                foreach (var rule in ExpandFailoverRules(
                    Merged(OrderedSplitDomainRules(
                        ruleSet,
                        haveServers,
                        useFakeIp,
                        options,
                        finalTag,
                        compiledProfiles,
                        proxyGlobs: options.Scope != TunnelScope.ProxyOnly,
                        hasRouterServer: emitRouterServer)),
                    SingBoxOptions.DnsDirectTag,
                    dnsTcpStep,
                    dnsSpareStep,
                    tunnelFallback: haveServers))
                {
                    rules.Add(rule);
                }

                if (options.Scope != TunnelScope.ProxyOnly && useFakeIp)
                {
                    rules.Add(new JsonObject
                    {
                        ["query_type"] = new JsonArray { "A", "AAAA" },
                        ["server"] = "fake",
                    });

                    rules.Add(new JsonObject
                    {
                        ["query_type"] = new JsonArray { "HTTPS", "SVCB" },
                        ["action"] = "predefined",
                        ["rcode"] = "NOERROR",
                    });
                }
            }
            else if (options.Scope != TunnelScope.ProxyOnly)
            {
                // Прямые панели подписок — ДО преобразованных ForProxyAll правил десинка
                // (как в BuildRoute), иначе панель в реестре получит FakeIP при прямом маршруте.
                if (directPanels.Count > 0)
                    rules.Add(PanelDnsRule(directPanels, BootstrapTag));

                if (ruleSet.Operating == OperatingMode.ProxyAll)
                {
                    // В «Всё через VPN» прямые исключения (*.ru, банки) обязаны резолвиться
                    // через dns-direct ДО общего fakeip, чтобы российские сайты не уходили на VPN-ноду.
                    foreach (var rule in ExpandFailoverRules(
                        Merged(OrderedSplitDomainRules(
                            ruleSet,
                            haveServers,
                            useFakeIp,
                            options,
                            finalTag,
                            compiledProfiles,
                            proxyGlobs: true,
                            hasRouterServer: emitRouterServer)),
                        SingBoxOptions.DnsDirectTag,
                        dnsTcpStep,
                        dnsSpareStep,
                        tunnelFallback: haveServers))
                    {
                        rules.Add(rule);
                    }
                }

                if (useFakeIp)
                {
                    rules.Add(new JsonObject
                    {
                        ["query_type"] = new JsonArray { "A", "AAAA" },
                        ["server"] = "fake",
                    });

                    rules.Add(new JsonObject
                    {
                        ["query_type"] = new JsonArray { "HTTPS", "SVCB" },
                        ["action"] = "predefined",
                        ["rcode"] = "NOERROR",
                    });
                }
            }

            if (options.PanelHosts.Count > 0 && options.Scope == TunnelScope.ProxyOnly)
                rules.Add(PanelDnsRule(options.PanelHosts, BootstrapTag));

            // Общие failover-ступени внизу списка нужны только когда final = dns-direct:
            // при final = dns-tunnel явные direct-правила уже закрыты выше через ExpandDirectFailoverRules,
            // а общее правило dns-spare перед final = dns-tunnel увело бы туннельные домены в прямой запасной.
            if (finalTag == SingBoxOptions.DnsDirectTag)
            {
                if (dnsTcpStep)
                {
                    rules.Add(new JsonObject
                    {
                        ["clash_mode"] = SingBoxOptions.DnsTcpMode,
                        ["server"] = SingBoxOptions.DnsTcpTag,
                    });
                }

                if (dnsSpareStep)
                {
                    rules.Add(new JsonObject
                    {
                        ["clash_mode"] = SingBoxOptions.DnsSpareMode,
                        ["server"] = SingBoxOptions.DnsSpareTag,
                    });
                }

                // Шифрованный аварийный откат прямого DNS в туннель, когда и основной, и запасной DoH лежат.
                if (haveServers)
                {
                    rules.Add(new JsonObject
                    {
                        ["clash_mode"] = SingBoxOptions.DnsTunnelFallbackMode,
                        ["server"] = SingBoxOptions.DnsTunnelTag,
                    });
                }
            }
        }
        else
        {
            finalTag = "remote";

            if (options.RouterDns)
            {
                // Панели подписок — до доменных правил и общего fakeip полного перехвата,
                // иначе при мёртвом выходе обновление подписки уходит в тот же мёртвый туннель (26.11).
                if (directPanels.Count > 0)
                    rules.Add(PanelDnsRule(directPanels, primaryNeedsBootstrap ? BootstrapTag : "remote"));

                if (useFakeIp)
                {
                    // Сохраняем порядок доменных правил: прямым доменам нужны реальные ответы роутера,
                    // в том числе прямым исключениям полного туннеля; проксируемым оставляем FakeIP.
                    var hybridCapture = options.Scope == TunnelScope.ProxyOnly ? options.HybridProcessCaptureDomains : null;
                    foreach (var rule in OrderedDomainRules(ruleSet, haveServers, hybridProcessCaptureDomains: hybridCapture)) rules.Add(rule);
                }

                if (useFakeIp && options.Scope != TunnelScope.ProxyOnly && haveServers)
                {
                    rules.Add(new JsonObject { ["query_type"] = new JsonArray { "A", "AAAA" }, ["server"] = "fake" });
                    rules.Add(new JsonObject
                    {
                        ["query_type"] = new JsonArray { "HTTPS", "SVCB" },
                        ["action"] = "predefined",
                        ["rcode"] = "NOERROR",
                    });
                }
            }
            else if (ruleSet.Operating == OperatingMode.Selective && options.Scope == TunnelScope.ProxyOnly)
            {
                // Явные правила «server: remote» (прямые/десинк-исключения выше VPN-правил)
                // стоят выше общих правил clash_mode внизу списка: без локальных ступеней
                // failover при падении основного DoH они продолжали биться в мёртвый remote
                // даже после переключения сторожа на dns-spare / dns-tcp (замер 18.12).
                foreach (var rule in ExpandFailoverRules(
                    Merged(OrderedDomainRules(
                        ruleSet,
                        haveServers,
                        useFakeIp: useFakeIp,
                        proxyGlobs: false,
                        compiledProfiles: compiledProfiles,
                        hasRouter: emitRouterServer,
                        hasDirectTag: extraDirect,
                        hasTunnelTag: extraTunnel,
                        ignoreRouteDns: options.IgnoreRouteDns,
                        hybridProcessCaptureDomains: options.HybridProcessCaptureDomains)),
                    "remote",
                    remoteTcpStep,
                    remoteSpareStep,
                    tunnelFallback: false))
                {
                    rules.Add(rule);
                }
            }
            else if (ruleSet.Operating == OperatingMode.DesyncOnly)
            {
                // Режим «Десинк» + DNS-движок: VPN нет, FakeIP не используется,
                // но точечные per-rule dns: обязаны работать и участвовать в failover.
                if (!options.IgnoreRouteDns && anyRuleHasDns)
                {
                    foreach (var rule in ExpandFailoverRules(
                        Merged(OrderedDomainRules(
                            ruleSet,
                            haveServers: false,
                            useFakeIp: false,
                            proxyGlobs: true,
                            compiledProfiles: compiledProfiles,
                            hasRouter: emitRouterServer,
                            hasDirectTag: extraDirect,
                            hasTunnelTag: false,
                            ignoreRouteDns: false)),
                        "remote",
                        remoteTcpStep,
                        remoteSpareStep,
                        tunnelFallback: false))
                    {
                        rules.Add(rule);
                    }
                }
            }
            else if (options.Scope != TunnelScope.ProxyOnly)
            {
                if (directPanels.Count > 0)
                {
                    var panelRule = PanelDnsRule(directPanels, primaryNeedsBootstrap ? BootstrapTag : "remote");
                    foreach (var rule in ExpandFailoverRules([panelRule], "remote", remoteTcpStep, remoteSpareStep, tunnelFallback: false))
                        rules.Add(rule);
                }

                if (!options.IgnoreRouteDns
                    && ruleSet.Operating is OperatingMode.ProxyAll or OperatingMode.Selective
                    && anyRuleHasDns)
                {
                    foreach (var rule in ExpandFailoverRules(
                        Merged(OrderedDomainRules(
                            ruleSet,
                            haveServers,
                            useFakeIp: useFakeIp,
                            proxyGlobs: true,
                            compiledProfiles: compiledProfiles,
                            hasRouter: emitRouterServer,
                            hasDirectTag: extraDirect,
                            hasTunnelTag: extraTunnel,
                            ignoreRouteDns: false)),
                        "remote",
                        remoteTcpStep,
                        remoteSpareStep,
                        tunnelFallback: false))
                    {
                        rules.Add(rule);
                    }
                }

                if (useFakeIp)
                {
                    rules.Add(new JsonObject
                    {
                        ["query_type"] = new JsonArray { "A", "AAAA" },
                        ["server"] = "fake",
                    });

                    if (haveServers)
                    {
                        rules.Add(new JsonObject
                        {
                            ["query_type"] = new JsonArray { "HTTPS", "SVCB" },
                            ["action"] = "predefined",
                            ["rcode"] = "NOERROR",
                        });
                    }
                }
            }

            if (primaryNeedsBootstrap && options.PanelHosts.Count > 0 && options.Scope == TunnelScope.ProxyOnly)
                rules.Add(PanelDnsRule(options.PanelHosts, BootstrapTag));

            if (dnsTcpStep)
            {
                rules.Add(new JsonObject
                {
                    ["clash_mode"] = SingBoxOptions.DnsTcpMode,
                    ["server"] = SingBoxOptions.DnsTcpTag,
                });
            }

            if (dnsSpareStep)
            {
                rules.Add(new JsonObject
                {
                    ["clash_mode"] = SingBoxOptions.DnsSpareMode,
                    ["server"] = SingBoxOptions.DnsSpareTag,
                });
            }
        }

        dns["rules"] = rules;
        dns["final"] = finalTag;

        // Без FakeIP и без IPv6 на TUN не отдаём реальные AAAA от DoH,
        // иначе приложения получают IPv6, по которому TUN не ходит.
        if (!useFakeIp && !options.Ipv6)
            dns["strategy"] = "ipv4_only";

        return dns;
    }

    private static JsonObject BuildDnsServerNode(
        string tag,
        string type,
        string server,
        int? port,
        string? serverName,
        string? path,
        string? detour,
        string? domainResolver,
        string? bindInterface = null)
    {
        var node = new JsonObject
        {
            ["tag"] = tag,
            ["type"] = type,
            ["server"] = server,
        };

        if (port is { } p)
            node["server_port"] = p;

        if (!string.IsNullOrEmpty(bindInterface))
            node["bind_interface"] = bindInterface;

        if (type is "https" or "tls" or "quic" or "h3")
        {
            if (!string.IsNullOrEmpty(serverName))
                node["tls"] = new JsonObject { ["server_name"] = serverName };

            if (type is "https" or "h3" && !string.IsNullOrEmpty(path) && path != "/dns-query")
                node["path"] = path;
        }

        if (!string.IsNullOrEmpty(domainResolver))
            node["domain_resolver"] = domainResolver;

        if (!string.IsNullOrEmpty(detour))
            node["detour"] = detour;

        return node;
    }

    /// <summary>
    /// Доменные правила DNS для <see cref="DnsMode.Split"/> в строгом порядке очереди маршрутов:
    /// <list type="bullet">
    /// <item><c>proxy</c>: <c>A/AAAA → fake</c>, <c>HTTPS/SVCB → NOERROR</c>, реальный резолв (в том числе для WireGuard/AmneziaWG) → <c>dns-tunnel</c>;</item>
    /// <item><c>desync</c>: <c>dns-direct</c> (по умолчанию, с авто-десинком SNI) либо <c>dns-tunnel</c>;</item>
    /// <item><c>direct</c> (включая <c>*.ru</c>): <c>dns-direct</c>.</item>
    /// </list>
    /// </summary>
    private const int LargeRuleSetThreshold = 256;

    /// <summary>
    /// Для каждого явного правила с <c>server == <paramref name="targetServer"/></c>
    /// добавляет перед ним точечные failover-правила по <c>clash_mode</c>, чтобы при
    /// отказе основного прямого резолвера исключения выше <c>fake</c> и общих правил
    /// внизу (<c>*.ru</c>, <c>google.com</c>, панели, инфраструктурные домены модов)
    /// не оставались на мёртвом резолвере и уходили на резерв.
    /// </summary>
    private static IEnumerable<JsonObject> ExpandFailoverRules(
        IEnumerable<JsonObject> rules,
        string targetServer,
        bool tcpStep,
        bool spareStep,
        bool tunnelFallback)
    {
        bool needAny = tcpStep || spareStep || tunnelFallback;

        foreach (var rule in rules)
        {
            if (needAny
                && string.Equals((string?)rule["server"], targetServer, StringComparison.Ordinal)
                && !rule.ContainsKey("clash_mode"))
            {
                if (tcpStep)
                    yield return CloneWithClashMode(rule, SingBoxOptions.DnsTcpMode, SingBoxOptions.DnsTcpTag);

                if (spareStep)
                    yield return CloneWithClashMode(rule, SingBoxOptions.DnsSpareMode, SingBoxOptions.DnsSpareTag);

                if (tunnelFallback)
                    yield return CloneWithClashMode(rule, SingBoxOptions.DnsTunnelFallbackMode, SingBoxOptions.DnsTunnelTag);
            }

            yield return rule;
        }
    }

    private static JsonObject CloneWithClashMode(JsonObject source, string clashMode, string serverTag)
    {
        var clone = new JsonObject();

        foreach (var kv in source)
        {
            if (kv.Key == "server")
                continue;

            clone[kv.Key] = kv.Value?.DeepClone();
        }

        clone["clash_mode"] = clashMode;
        clone["server"] = serverTag;
        return clone;
    }

    /// <summary>
    /// Выносит повторяющиеся крупные списки <c>domain_suffix</c> (например, <c>russia-blacklist</c>)
    /// в один встроенный <c>route.rule_set</c> (<c>type: inline</c>), чтобы <c>singbox.json</c>
    /// не раздувался вчетверо между <c>route.rules</c> и <c>dns.rules</c>.
    /// </summary>
    private static void DeduplicateLargeDomainLists(JsonObject dns, JsonObject route)
    {
        var candidates = new List<(JsonObject Rule, JsonArray Suffixes, string Key)>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        void Scan(JsonArray? rules)
        {
            if (rules is null)
                return;

            foreach (var node in rules)
            {
                if (node is not JsonObject rule)
                    continue;

                if (rule.ContainsKey("domain") || rule.ContainsKey("domain_regex") || rule.ContainsKey("rule_set"))
                    continue;

                if (rule["domain_suffix"] is not JsonArray suffixes || suffixes.Count < LargeRuleSetThreshold)
                    continue;

                var key = FingerprintSuffixes(suffixes);
                candidates.Add((rule, suffixes, key));
                counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
            }
        }

        Scan(route["rules"] as JsonArray);
        Scan(dns["rules"] as JsonArray);

        if (!counts.Values.Any(c => c >= 2))
            return;

        if (route["rule_set"] is not JsonArray ruleSets)
        {
            ruleSets = new JsonArray();
            route["rule_set"] = ruleSets;
        }

        var tagsByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        int seq = 0;

        foreach (var (rule, suffixes, key) in candidates)
        {
            if (counts[key] < 2)
                continue;

            if (!tagsByKey.TryGetValue(key, out var tag))
            {
                tag = $"nz-list-{++seq}";
                tagsByKey[key] = tag;

                var copy = new JsonArray();
                foreach (var item in suffixes)
                    copy.Add(item!.GetValue<string>());

                ruleSets.Add(new JsonObject
                {
                    ["tag"] = tag,
                    ["type"] = "inline",
                    ["rules"] = new JsonArray
                    {
                        new JsonObject { ["domain_suffix"] = copy },
                    },
                });
            }

            rule.Remove("domain_suffix");
            rule["rule_set"] = new JsonArray { tag };
        }
    }

    private static string FingerprintSuffixes(JsonArray suffixes)
    {
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        ReadOnlySpan<byte> sep = "\n"u8;

        // Один арендованный буфер на весь массив суффиксов: на реестре из 117 тыс. имён
        // убирает сотни тысяч мелких аллокаций byte[] на каждой компиляции конфига.
        byte[] buffer = ArrayPool<byte>.Shared.Rent(512);
        try
        {
            foreach (var item in suffixes)
            {
                var s = item!.GetValue<string>();
                int maxBytes = Encoding.UTF8.GetMaxByteCount(s.Length);
                if (maxBytes > buffer.Length)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = ArrayPool<byte>.Shared.Rent(maxBytes);
                }

                int written = Encoding.UTF8.GetBytes(s.AsSpan(), buffer);
                sha.AppendData(buffer.AsSpan(0, written));
                sha.AppendData(sep);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static IEnumerable<JsonObject> OrderedSplitDomainRules(
        RuleSet ruleSet,
        bool haveServers,
        bool useFakeIp,
        SingBoxOptions options,
        string finalTag,
        IReadOnlyDictionary<string, string> compiledProfiles,
        bool proxyGlobs,
        bool hasRouterServer)
    {
        var applicable = (ruleSet.Operating switch
        {
            OperatingMode.Selective => ruleSet.Rules.AsEnumerable(),
            OperatingMode.ProxyAll => ForProxyAll(
                ruleSet.Rules,
                keepDistinctExit: r => !options.IgnoreRouteDns && !string.IsNullOrWhiteSpace(r.Dns)),
            _ => Enumerable.Empty<RoutingRule>(),
        }).Where(r => r.Enabled && !r.Off).ToArray();

        bool bottomNeedsFake = useFakeIp && (ruleSet.Operating == OperatingMode.ProxyAll
            || (ruleSet.Operating == OperatingMode.Selective && options.Scope != TunnelScope.ProxyOnly));
        var laterDifferent = new DomainOverlapIndex();
        var laterDifferentReal = new DomainOverlapIndex();
        var entries = new List<(JsonObject Node, bool NeedsFake, string RealServer, bool NeedsRealResolve)>();

        // Домены программ «Через VPN» в «Гибриде» встают самым нижним уровнем FakeIP-захвата
        // (до обратного разворота списка — в начало entries): все явные direct/desync правила выше
        // увидят пересечение в laterDifferent и получат настоящий адрес.
        if (haveServers
            && ruleSet.Operating == OperatingMode.Selective
            && options.Scope == TunnelScope.ProxyOnly
            && options.HybridProcessCaptureDomains is { Count: > 0 })
        {
            var captureNames = new JsonArray();
            var captureSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in options.HybridProcessCaptureDomains)
            {
                var name = raw.Trim().TrimEnd('.');
                if (name.StartsWith("*.", StringComparison.Ordinal))
                    name = name[2..];
                else if (name.StartsWith('.'))
                    name = name[1..];

                if (name.Length == 0 || name.IndexOfAny(['*', '?']) >= 0)
                    continue;

                if (captureSeen.Add(name))
                {
                    captureNames.Add(name);
                    laterDifferent.Add(name, suffix: true, glob: false);
                    if (!string.Equals(SingBoxOptions.DnsTunnelTag, finalTag, StringComparison.Ordinal))
                        laterDifferentReal.Add(name, suffix: true, glob: false);
                }
            }

            if (captureNames.Count > 0)
            {
                bool captureNeedsReal = !string.Equals(SingBoxOptions.DnsTunnelTag, finalTag, StringComparison.Ordinal);
                entries.Add((new JsonObject { ["domain_suffix"] = captureNames }, useFakeIp, SingBoxOptions.DnsTunnelTag, captureNeedsReal));
            }
        }

        // Идём с конца, чтобы отсекать правила, совпадающие с нижним итогом режима
        // (fake/realServer) и не перекрывающие нижележащие правила с другим резолвером.
        foreach (var rule in applicable.Reverse())
        {
            bool isProxy = haveServers && rule.Mode == RoutingMode.Proxy;
            bool needsFake = useFakeIp && isProxy;
            string defaultServer = isProxy
                ? SingBoxOptions.DnsTunnelTag
                : rule.Mode == RoutingMode.Desync && options.DesyncDnsViaTunnel
                    ? SingBoxOptions.DnsTunnelTag
                    : SingBoxOptions.DnsDirectTag;
            string realServer = ResolvePerRuleDns(
                rule.Dns, defaultServer, hasDirectTag: true, hasTunnelTag: haveServers, hasRouterServer, compiledProfiles, options.IgnoreRouteDns);
            bool differsFromBottom = (needsFake != bottomNeedsFake)
                || !string.Equals(realServer, finalTag, StringComparison.Ordinal);
            bool realDiffersFromFinal = !string.Equals(realServer, finalTag, StringComparison.Ordinal);
            bool needsRealResolve = realDiffersFromFinal;

            var node = new JsonObject();
            if (rule.Match == MatchKind.Domain)
            {
                if (!TryNormalizeDomainPattern(rule.Value, out var normalizedValue, out var name, out var suffix, out var glob))
                    continue;
                if (needsFake && glob && !proxyGlobs)
                    continue;

                if (!differsFromBottom && !laterDifferent.Overlaps(name, suffix, glob))
                    continue;

                if (!needsRealResolve && needsFake && laterDifferentReal.Overlaps(name, suffix, glob))
                    needsRealResolve = true;

                node[glob ? "domain_regex" : suffix ? "domain_suffix" : "domain"] =
                    new JsonArray { glob ? GlobToRegex(normalizedValue) : name };
                if (differsFromBottom)
                    laterDifferent.Add(name, suffix, glob);
                if (realDiffersFromFinal)
                    laterDifferentReal.Add(name, suffix, glob);
            }
            else if (rule.Match == MatchKind.HostList && rule.HostListDomains.Count > 0)
            {
                var names = new JsonArray();
                foreach (var entry in rule.HostListDomains)
                {
                    if (!TryNormalizeHostListSuffix(entry, out var name))
                        continue;

                    if (!differsFromBottom && !laterDifferent.Overlaps(name, suffix: true, glob: false))
                        continue;

                    if (!needsRealResolve && needsFake && laterDifferentReal.Overlaps(name, suffix: true, glob: false))
                        needsRealResolve = true;

                    names.Add(name);
                    if (differsFromBottom)
                        laterDifferent.Add(name, suffix: true, glob: false);
                    if (realDiffersFromFinal)
                        laterDifferentReal.Add(name, suffix: true, glob: false);
                }

                if (names.Count == 0)
                    continue;

                node["domain_suffix"] = names;
            }
            else
            {
                continue;
            }

            entries.Add((node, needsFake, realServer, needsRealResolve));
        }

        entries.Reverse();

        var result = new List<JsonObject>(entries.Count * 2);
        var pendingFake = new List<(JsonObject Rule, string RealServer, bool NeedsRealResolve)>();

        static bool IsLargeSuffixRule(JsonObject rule) =>
            rule["domain_suffix"] is JsonArray arr && arr.Count >= LargeRuleSetThreshold;

        void FlushPendingFake()
        {
            if (pendingFake.Count == 0)
                return;

            // Крупные списки (>= LargeRuleSetThreshold) держим отдельно от мелких соседей,
            // чтобы их массивы совпадали 1-в-1 с route.rules и схлопывались в один inline rule_set.
            var small = pendingFake.Where(p => !IsLargeSuffixRule(p.Rule)).ToList();
            var large = pendingFake.Where(p => IsLargeSuffixRule(p.Rule)).ToList();

            if (small.Count > 0 && WithoutAddressHints(small.Select(p => p.Rule)) is { } smallHints)
                result.Add(smallHints);

            foreach (var item in large)
            {
                if (WithoutAddressHints([item.Rule]) is { } largeHints)
                    result.Add(largeHints);
            }

            // Сразу за fake + HTTPS/SVCB пишем реальный резолвер для тех же проксируемых доменов:
            // сохраняем точный порядок правил, объединяя только смежные мелкие записи с одним RealServer
            // (иначе GroupBy или перенос large вниз перетасуют приоритеты перекрывающихся доменов).
            var run = new List<JsonObject>();
            string? runServer = null;

            void FlushRealRun()
            {
                if (run.Count > 0 && runServer is not null && RealResolveRule(run, runServer) is { } realRule)
                    result.Add(realRule);

                run.Clear();
                runServer = null;
            }

            foreach (var item in pendingFake)
            {
                if (!item.NeedsRealResolve)
                    continue;

                if (IsLargeSuffixRule(item.Rule))
                {
                    FlushRealRun();
                    if (RealResolveRule([item.Rule], item.RealServer) is { } largeReal)
                        result.Add(largeReal);
                }
                else
                {
                    if (runServer is not null && !string.Equals(runServer, item.RealServer, StringComparison.Ordinal))
                        FlushRealRun();

                    runServer = item.RealServer;
                    run.Add(item.Rule);
                }
            }

            FlushRealRun();

            pendingFake.Clear();
        }

        foreach (var (node, needsFake, realServer, needsRealResolve) in entries)
        {
            if (needsFake)
            {
                node["server"] = "fake";
                node["query_type"] = new JsonArray { "A", "AAAA" };
                pendingFake.Add((node, realServer, needsRealResolve));
                result.Add(node);
            }
            else
            {
                FlushPendingFake();
                node["server"] = realServer;
                result.Add(node);
            }
        }

        FlushPendingFake();
        return result;
    }

    private static string CustomDnsTag(string key, HashSet<string> usedTags)
    {
        var chars = key.Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray();
        var candidate = SingBoxOptions.DnsProfilePrefix + "custom-" + new string(chars);
        if (usedTags.Add(candidate))
            return candidate;

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..8].ToLowerInvariant();
        var disambiguated = $"{candidate}-{hash}";
        int suffix = 2;
        while (!usedTags.Add(disambiguated))
            disambiguated = $"{candidate}-{hash}-{suffix++}";

        return disambiguated;
    }

    private static string ResolvePerRuleDns(
        string? ruleDns,
        string fallbackServer,
        bool hasDirectTag,
        bool hasTunnelTag,
        bool hasRouter,
        IReadOnlyDictionary<string, string>? compiledProfiles,
        bool ignoreRouteDns = false)
    {
        if (ignoreRouteDns)
            return fallbackServer;

        var key = DnsProfiles.NormalizeId(ruleDns);
        if (key is null)
            return fallbackServer;

        if (key == DnsProfiles.Direct)
            return hasDirectTag ? SingBoxOptions.DnsDirectTag : "remote";

        if (key == DnsProfiles.Tunnel)
            return hasTunnelTag ? SingBoxOptions.DnsTunnelTag : fallbackServer;

        if (key == DnsProfiles.Router)
            return hasRouter ? SingBoxOptions.DnsRouterTag : fallbackServer;

        if (compiledProfiles is not null && compiledProfiles.TryGetValue(key, out var tag))
            return tag;

        return fallbackServer;
    }

    /// <summary>
    /// Объединяет поля совпадения серии <c>fake</c>-правил в правило реального резолва
    /// (<c>dns-tunnel</c> или выбранный профиль) для WireGuard/AmneziaWG и запросов вне A/AAAA.
    /// </summary>
    private static JsonObject? RealResolveRule(IEnumerable<JsonObject> fakeRules, string serverTag)
    {
        var fields = new[] { "domain", "domain_suffix", "domain_regex" };
        var rule = new JsonObject();

        foreach (var source in fakeRules)
        {
            foreach (var field in fields)
            {
                if (source[field] is not JsonArray names)
                    continue;

                if (rule[field] is not JsonArray into)
                    rule[field] = into = new JsonArray();

                foreach (var name in names)
                    into.Add(name!.GetValue<string>());
            }
        }

        if (rule.Count == 0)
            return null;

        rule["server"] = serverTag;
        return rule;
    }

    private static JsonObject PanelDnsRule(IReadOnlyList<string> hosts, string server)
    {
        var domains = new JsonArray();
        foreach (var host in hosts)
            domains.Add(host);

        return new JsonObject
        {
            ["domain"] = domains,
            ["server"] = server,
        };
    }

    private static List<string> NormalizeDirectBypassDomains(IReadOnlyList<string> rawDomains)
    {
        if (rawDomains.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(rawDomains.Count);

        foreach (var raw in rawDomains)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var host = raw.Trim().TrimEnd('.').ToLowerInvariant();
            if (host.Length == 0 || IPAddress.TryParse(host, out _))
                continue;

            if (seen.Add(host))
                result.Add(host);
        }

        return result;
    }

    /// <summary>
    /// Панели подписок, которые человек не отправил в VPN явным доменным правилом
    /// (учитывается первое совпадение в очереди правил).
    /// </summary>
    private static List<string> DirectPanelHosts(IReadOnlyList<string> panelHosts, RuleSet ruleSet)
    {
        if (panelHosts.Count == 0)
            return [];

        var activeRules = ruleSet.Rules
            .Where(r => r.Enabled && !r.Off && r.Match is MatchKind.Domain or MatchKind.HostList)
            .ToArray();

        var result = new List<string>(panelHosts.Count);

        foreach (var host in panelHosts)
        {
            var matched = activeRules.FirstOrDefault(r => PanelRuleMatches(r, host));

            if (matched is not { Mode: RoutingMode.Proxy })
                result.Add(host);
        }

        return result;
    }

    private static bool PanelRuleMatches(RoutingRule rule, string host)
    {
        if (rule.Match == MatchKind.Domain)
            return DomainRuleMatches(rule.Value, host);

        if (rule.Match == MatchKind.HostList && rule.HostListDomains.Count > 0)
        {
            foreach (var entry in rule.HostListDomains)
            {
                var trimmed = entry.Trim().TrimEnd('.');
                if (trimmed.Length == 0)
                    continue;

                // Записи в списках Zapret — зоны (покрывают домен и поддомены).
                var suffix = trimmed.StartsWith("*.", StringComparison.Ordinal) ? trimmed[2..]
                    : trimmed.StartsWith('.') ? trimmed[1..]
                    : trimmed;

                if (suffix.Length > 0 && suffix.IndexOfAny(['*', '?']) < 0
                    && (host.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                        || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryNormalizeDomainPattern(
        string raw,
        out string normalizedValue,
        out string name,
        out bool suffix,
        out bool glob)
    {
        normalizedValue = raw.Trim().TrimEnd('.');
        name = string.Empty;
        suffix = false;
        glob = false;

        if (normalizedValue.Length == 0)
            return false;

        if (normalizedValue.StartsWith("*.", StringComparison.Ordinal))
        {
            suffix = true;
            name = normalizedValue[2..];
        }
        else if (normalizedValue.StartsWith('.'))
        {
            suffix = true;
            name = normalizedValue[1..];
            normalizedValue = "*." + name;
        }
        else
        {
            name = normalizedValue;
        }

        if (name.Length == 0)
            return false;

        glob = name.IndexOfAny(['*', '?']) >= 0;
        return true;
    }

    private static bool TryNormalizeHostListSuffix(string raw, out string suffix)
    {
        var trimmed = raw.Trim().TrimEnd('.');
        if (trimmed.StartsWith("*.", StringComparison.Ordinal))
            trimmed = trimmed[2..];
        else if (trimmed.StartsWith('.'))
            trimmed = trimmed[1..];

        if (trimmed.Length == 0 || trimmed.IndexOfAny(['*', '?']) >= 0)
        {
            suffix = string.Empty;
            return false;
        }

        suffix = trimmed;
        return true;
    }

    private static bool DomainRuleMatches(string pattern, string host)
    {
        var value = pattern.Trim().TrimEnd('.');
        if (value.Length == 0)
            return false;

        var normalizedHost = host.Trim().TrimEnd('.');
        if (normalizedHost.Length == 0)
            return false;

        if (value.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = value[2..];
            if (suffix.Length == 0)
                return false;

            if (suffix.IndexOfAny(['*', '?']) >= 0)
                return GlobMatcher.Compile(value).IsMatch(normalizedHost);

            return normalizedHost.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                || normalizedHost.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase);
        }

        if (value.StartsWith('.'))
        {
            var suffix = value[1..];
            if (suffix.Length == 0)
                return false;

            if (suffix.IndexOfAny(['*', '?']) >= 0)
                return GlobMatcher.Compile("*" + value).IsMatch(normalizedHost);

            return normalizedHost.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                || normalizedHost.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase);
        }

        if (value.IndexOfAny(['*', '?']) >= 0)
            return GlobMatcher.Compile(value).IsMatch(normalizedHost);

        return normalizedHost.Equals(value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Доменные правила DNS в очереди маршрутов: VPN — fakeip, а правило выше,
    /// пересекающееся с VPN ниже, — настоящий адрес.
    /// </summary>
    /// <param name="proxyGlobs">Давать ли fakeip именам с маской посередине (регуляркой).</param>
    private static IEnumerable<JsonObject> OrderedDomainRules(
        RuleSet ruleSet,
        bool haveServers,
        bool useFakeIp = true,
        bool proxyGlobs = true,
        IReadOnlyDictionary<string, string>? compiledProfiles = null,
        bool hasRouter = false,
        bool hasDirectTag = false,
        bool hasTunnelTag = false,
        bool ignoreRouteDns = false,
        IReadOnlyList<string>? hybridProcessCaptureDomains = null)
    {
        var applicable = (ruleSet.Operating switch
        {
            OperatingMode.Selective => ruleSet.Rules.AsEnumerable(),
            OperatingMode.DesyncOnly => ruleSet.Rules.AsEnumerable(),
            // Как в маршрутах: VPN-имена перед нижестоящим direct, затем
            // прямые исключения и общий FakeIP. Удерживаем и правила с явным dns:.
            OperatingMode.ProxyAll => ForProxyAll(
                ruleSet.Rules,
                keepDistinctExit: r => !ignoreRouteDns && !string.IsNullOrWhiteSpace(r.Dns)),
            _ => Enumerable.Empty<RoutingRule>(),
        }).Where(r => r.Enabled && !r.Off).ToArray();
        var laterProxy = new DomainOverlapIndex();
        var laterCustomReal = new DomainOverlapIndex();
        var entries = new List<(JsonObject Node, bool NeedsFake, string RealServer, bool NeedsRealResolve)>();

        // Домены программ «Через VPN» в «Гибриде» встают самым нижним уровнем FakeIP-захвата
        // (до обратного разворота списка — в начало entries): все явные direct/desync правила выше
        // увидят пересечение в laterProxy и получат настоящий адрес, а сами домены попадут в TUN
        // без полного перехвата, где в VPN их направит только правило процесса.
        if (haveServers && useFakeIp && ruleSet.Operating == OperatingMode.Selective && hybridProcessCaptureDomains is { Count: > 0 })
        {
            var captureNames = new JsonArray();
            var captureSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in hybridProcessCaptureDomains)
            {
                var name = raw.Trim().TrimEnd('.');
                if (name.StartsWith("*.", StringComparison.Ordinal))
                    name = name[2..];
                else if (name.StartsWith('.'))
                    name = name[1..];

                if (name.Length == 0 || name.IndexOfAny(['*', '?']) >= 0)
                    continue;

                if (captureSeen.Add(name))
                {
                    captureNames.Add(name);
                    laterProxy.Add(name, suffix: true, glob: false);
                }
            }

            if (captureNames.Count > 0)
            {
                entries.Add((new JsonObject
                {
                    ["domain_suffix"] = captureNames,
                    ["server"] = "fake",
                    ["query_type"] = new JsonArray { "A", "AAAA" },
                }, true, "remote", false));
            }
        }
        // В гибриде и DesyncOnly remote уже является умолчанием. Запись remote нужна только
        // раньше пересекающегося fake-правила (или при явном per-rule dns:), а не для всего реестра.
        bool pruneSameAsRemote = ruleSet.Operating is OperatingMode.Selective or OperatingMode.DesyncOnly
            || (ruleSet.Operating == OperatingMode.ProxyAll && !useFakeIp);
        foreach (var rule in applicable.Reverse())
        {
            bool proxy = haveServers && rule.Mode == RoutingMode.Proxy;
            bool needsFake = useFakeIp && proxy;
            string targetServer = ResolvePerRuleDns(
                rule.Dns, "remote", hasDirectTag, hasTunnelTag, hasRouter, compiledProfiles, ignoreRouteDns);
            bool hasCustomDns = !string.Equals(targetServer, "remote", StringComparison.Ordinal);
            bool differs = needsFake || hasCustomDns;
            bool needsRealResolve = hasCustomDns;
            var node = new JsonObject();
            if (rule.Match == MatchKind.Domain)
            {
                if (!TryNormalizeDomainPattern(rule.Value, out var normalizedValue, out var name, out var suffix, out var glob))
                    continue;
                if (needsFake && glob && !proxyGlobs) continue;
                if (!differs && pruneSameAsRemote
                    && !laterProxy.Overlaps(name, suffix, glob)) continue;
                if (!needsRealResolve && needsFake && laterCustomReal.Overlaps(name, suffix, glob))
                    needsRealResolve = true;
                node[glob ? "domain_regex" : suffix ? "domain_suffix" : "domain"] =
                    new JsonArray { glob ? GlobToRegex(normalizedValue) : name };
                if (differs) laterProxy.Add(name, suffix, glob);
                if (hasCustomDns) laterCustomReal.Add(name, suffix, glob);
            }
            else if (rule.Match == MatchKind.HostList && rule.HostListDomains.Count > 0)
            {
                var names = new JsonArray();
                foreach (var entry in rule.HostListDomains)
                {
                    // domain_suffix звёздочку и '?' посередине не понимает: такая строка
                    // молча не совпала бы ни с чем (так же отбрасывал прежний сбор).
                    if (!TryNormalizeHostListSuffix(entry, out var name)) continue;
                    if (!differs && pruneSameAsRemote
                        && !laterProxy.Overlaps(name, suffix: true, glob: false)) continue;
                    if (!needsRealResolve && needsFake && laterCustomReal.Overlaps(name, suffix: true, glob: false))
                        needsRealResolve = true;
                    names.Add(name);
                    if (differs) laterProxy.Add(name, suffix: true, glob: false);
                    if (hasCustomDns) laterCustomReal.Add(name, suffix: true, glob: false);
                }
                if (names.Count == 0) continue;
                node["domain_suffix"] = names;
            }
            else continue;
            node["server"] = needsFake ? "fake" : targetServer;
            if (needsFake) node["query_type"] = new JsonArray { "A", "AAAA" };
            entries.Add((node, needsFake, targetServer, needsRealResolve));
        }
        entries.Reverse();

        // Подавление HTTPS/SVCB вставляем сразу после каждой непрерывной серии fake-правил,
        // строго ДО следующего remote-правила: иначе широкое direct-правило ниже (вроде *.ru
        // при RouterDns или *.example.com в Гибриде) без query_type заберёт HTTPS/SVCB
        // и отдаст настоящие ipv4hint/ipv6hint. Если remote-правил после fake нет, получается
        // ровно одно правило в конце очереди.
        var withHints = new List<JsonObject>(entries.Count + 2);
        var pendingFake = new List<(JsonObject Rule, string RealServer, bool NeedsRealResolve)>();

        static bool IsLargeSuffixRule(JsonObject rule) =>
            rule["domain_suffix"] is JsonArray arr && arr.Count >= LargeRuleSetThreshold;

        void FlushPendingFake()
        {
            if (pendingFake.Count == 0)
                return;

            // Крупные списки (>= LargeRuleSetThreshold) держим отдельно от мелких соседей,
            // чтобы их массивы совпадали 1-в-1 с route.rules и схлопывались в один inline rule_set.
            var small = pendingFake.Where(p => !IsLargeSuffixRule(p.Rule)).ToList();
            var large = pendingFake.Where(p => IsLargeSuffixRule(p.Rule)).ToList();

            if (small.Count > 0 && WithoutAddressHints(small.Select(p => p.Rule)) is { } smallHints)
                withHints.Add(smallHints);

            foreach (var item in large)
            {
                if (WithoutAddressHints([item.Rule]) is { } largeHints)
                    withHints.Add(largeHints);
            }

            // Сохраняем точный порядок: склеиваем только смежные мелкие записи с одинаковым RealServer.
            var run = new List<JsonObject>();
            string? runServer = null;

            void FlushRealRun()
            {
                if (run.Count > 0 && runServer is not null && RealResolveRule(run, runServer) is { } realRule)
                    withHints.Add(realRule);

                run.Clear();
                runServer = null;
            }

            foreach (var item in pendingFake)
            {
                if (!item.NeedsRealResolve)
                    continue;

                if (IsLargeSuffixRule(item.Rule))
                {
                    FlushRealRun();
                    if (RealResolveRule([item.Rule], item.RealServer) is { } largeReal)
                        withHints.Add(largeReal);
                }
                else
                {
                    if (runServer is not null && !string.Equals(runServer, item.RealServer, StringComparison.Ordinal))
                        FlushRealRun();

                    runServer = item.RealServer;
                    run.Add(item.Rule);
                }
            }

            FlushRealRun();

            pendingFake.Clear();
        }

        foreach (var (node, needsFake, realServer, needsRealResolve) in entries)
        {
            if (needsFake)
            {
                pendingFake.Add((node, realServer, needsRealResolve));
                withHints.Add(node);
            }
            else
            {
                FlushPendingFake();
                withHints.Add(node);
            }
        }

        FlushPendingFake();

        return withHints;
    }

    /// <summary>
    /// Пустой ответ на записи HTTPS и SVCB имён, получивших fakeip.
    /// </summary>
    /// <remarks>
    /// <para>
    /// fakeip подменяет только A и AAAA, а запись HTTPS (тип 65) уходила
    /// к настоящему резолверу — с <c>ipv4hint</c> настоящих адресов. Chromium
    /// (Chrome, Discord, всё на Electron) спрашивает её рядом с A и соединяется
    /// и по подсказкам: 08.11 у владельца Discord держал TCP к 162.159.135.232
    /// (discord.com по DoH; в кэше Windows — только 198.18.0.96), а запись
    /// HTTPS от DNS движка несла ровно пять адресов discord.com. Часть «Квесты
    /// и API» стояла «через VPN», служебный адрес Discord отвечал FI, а покупка
    /// за Orbs — «выставление счетов приостановлено в вашей стране»: запрос
    /// шёл мимо туннеля с домашнего адреса. Так же — любое имя «через VPN»
    /// на Cloudflare и других, кто публикует HTTPS.
    /// </para>
    /// <para>
    /// Ответ fakeip на HTTPS не годится: опыт 08.11 отдельным движком —
    /// запрос молчит до таймаута клиента. Пустой ответ (NOERROR без записей)
    /// приходит сразу, и браузер берёт A. ECH у таких имён пропадает —
    /// они и так идут через туннель, где имя провайдер не видит.
    /// </para>
    /// <para>
    /// Одним правилом после всей очереди: правила «напрямую» выше без
    /// <c>query_type</c> и забирают HTTPS своих имён первыми, а правил
    /// с настоящим резолвером ниже последнего VPN очередь не пишет. Поля
    /// имени в одном правиле sing-box складывает через «или».
    /// </para>
    /// </remarks>
    private static JsonObject? WithoutAddressHints(IEnumerable<JsonObject> rules)
    {
        var fields = new[] { "domain", "domain_suffix", "domain_regex" };
        var hints = new JsonObject();

        foreach (var rule in rules.Where(r => (string?)r["server"] == "fake"))
        {
            foreach (var field in fields)
            {
                if (rule[field] is not JsonArray names)
                    continue;

                if (hints[field] is not JsonArray into)
                    hints[field] = into = new JsonArray();

                foreach (var name in names)
                    into.Add(name!.GetValue<string>());
            }
        }

        if (hints.Count == 0)
            return null;

        hints["query_type"] = new JsonArray { "HTTPS", "SVCB" };
        hints["action"] = "predefined";
        hints["rcode"] = "NOERROR";
        return hints;
    }

    /// <summary>
    /// Соседние правила с одним резолвером и одними суффиксами — одним правилом.
    /// </summary>
    /// <remarks>
    /// Очередь от склейки не меняется: склеиваются только стоящие подряд.
    /// Без неё «Гибрид» получал бы правило DNS на каждый список VPN, тогда как
    /// прежде все они шли одним.
    /// </remarks>
    private static IEnumerable<JsonObject> Merged(IEnumerable<JsonObject> rules)
    {
        JsonObject? open = null;

        foreach (var rule in rules)
        {
            if (open is not null && Mergeable(open, rule))
            {
                var into = open["domain_suffix"]!.AsArray();

                foreach (var name in rule["domain_suffix"]!.AsArray())
                    into.Add(name!.GetValue<string>());

                continue;
            }

            if (open is not null)
                yield return open;

            open = rule;
        }

        if (open is not null)
            yield return open;
    }

    private static bool Mergeable(JsonObject a, JsonObject b)
    {
        static bool OnlySuffixes(JsonObject rule) =>
            rule.ContainsKey("domain_suffix")
            && rule["domain_suffix"] is JsonArray arr
            && arr.Count < LargeRuleSetThreshold
            && rule.Select(p => p.Key).All(k => k is "domain_suffix" or "server" or "query_type");

        return OnlySuffixes(a) && OnlySuffixes(b)
            && a.Count == b.Count
            && (string?)a["server"] == (string?)b["server"];
    }

    /// <summary>Индекс суффиксов не перемножает 117 тысяч имён на каждый список VPN.</summary>
    private sealed class DomainOverlapIndex
    {
        private readonly HashSet<string> _exact = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _suffix = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _ancestors = new(StringComparer.OrdinalIgnoreCase);
        private bool _glob, _any;
        public void Add(string name, bool suffix, bool glob)
        {
            _any = true;
            if (glob) { _glob = true; return; }
            name = name.TrimEnd('.');
            (suffix ? _suffix : _exact).Add(name);
            foreach (var part in Parents(name)) _ancestors.Add(part);
        }
        public bool Overlaps(string name, bool suffix, bool glob)
        {
            // Для сложной маски сохраняем исключение: лишняя короткая запись
            // безопаснее, чем неверное направление DNS. Обычные зоны индексируются.
            if (!_any) return false;
            if (_glob || glob) return true;
            name = name.TrimEnd('.');
            return (suffix ? _ancestors.Contains(name) : _exact.Contains(name))
                || Parents(name).Any(_suffix.Contains);
        }
        private static IEnumerable<string> Parents(string name)
        {
            for (int pos = 0; ;)
            {
                yield return name[pos..];
                int dot = name.IndexOf('.', pos);
                if (dot < 0) yield break;
                pos = dot + 1;
            }
        }
    }

    private static JsonArray BuildInbounds(
        SingBoxOptions options,
        IReadOnlyList<string> proxyAddresses,
        List<string> droppedTunRoutes)
    {
        var inbounds = options.UseTun
            ? BuildTunInbound(options, proxyAddresses, droppedTunRoutes)
            : new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "mixed",
                    ["tag"] = "local-in",
                    ["listen"] = "127.0.0.1",
                    ["listen_port"] = options.LocalListenPort,
                },
            };

        // Вход для глубокой проверки добавляется поверх основного, а не вместо:
        // с туннелем локального прокси нет вовсе, и проверять проход трафика
        // было не через что. Порт один и тот же в обоих режимах, поэтому
        // супервизору не нужно знать, с TUN поднят движок или без него.
        if (options.HealthInbound)
        {
            var health = new JsonObject
            {
                ["type"] = "mixed",
                ["tag"] = "health-in",
                ["listen"] = "127.0.0.1",
                ["listen_port"] = options.HealthPort,
            };

            // С паролем: вход ведёт в туннель, и открытым он отдавал адрес VPN
            // любой программе, перебравшей порты петли (см. EngineKeys).
            // local-in выше — прокси для приложений человека, их он прописывает
            // сам, и пароль там сломал бы им подключение: браузеры SOCKS
            // с паролем не умеют.
            if (options.Keys is { User.Length: > 0 } keys)
            {
                health["users"] = new JsonArray
                {
                    new JsonObject { ["username"] = keys.User, ["password"] = keys.Password },
                };
            }

            inbounds.Add(health);
        }

        if (options.LocalProxyPort is { } localPort)
        {
            inbounds.Add(new JsonObject
            {
                ["type"] = "mixed",
                ["tag"] = SingBoxOptions.LocalProxyTag,
                ["listen"] = options.LocalProxyLan ? "0.0.0.0" : "127.0.0.1",
                ["listen_port"] = localPort,
            });
        }

        return inbounds;
    }

    /// <summary>
    /// Адрес DNS адаптера TUN: следующий за адресом самого TUN, как и без ключа.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Задаётся явно и только IPv4 (03.10). sing-tun 0.9.3 без
    /// <c>dns_address</c> ставит адаптеру DNS и по IPv4, и по IPv6
    /// (<c>fdfe:dcba:9876::2</c>); с ним — только перечисленные, по семействам.
    /// IPv6-адрес самого TUN и маршруты остаются как были.
    /// </para>
    /// <para>
    /// Зачем: Java (JNDI) берёт DNS со всех адаптеров, IPv6 вперёд, и наш TUN
    /// в этом списке первый. TLauncher запускает Minecraft с
    /// <c>-Djava.net.preferIPv4Stack=true</c>, и с ним поиск SRV падает на первом
    /// же IPv6-сервере — игра молча идёт на порт 25565 и получает «Connection
    /// refused» (замер jshell'ом из рантайма игры у владельца, 03.10). У кого
    /// дома IPv6 нет, эту поломку вносили мы.
    /// </para>
    /// <para>
    /// Цена: с заданным адресом sing-box не перехватывает DNS к нему по адресу
    /// (dnsHijackAddress пуст), и запрос идёт через маршрут — где правило
    /// hijack-dns и так стоит первым после sniff.
    /// </para>
    /// </remarks>
    internal static string TunDnsAddress(string tunAddress)
    {
        var address = System.Net.IPAddress.Parse(tunAddress.Split('/')[0]).GetAddressBytes();

        for (int i = address.Length - 1; i >= 0 && ++address[i] == 0; i--)
        {
        }

        return new System.Net.IPAddress(address).ToString();
    }

    private static JsonArray BuildTunInbound(
        SingBoxOptions options,
        IReadOnlyList<string> proxyAddresses,
        List<string> droppedTunRoutes)
    {
        var droppedSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordDropped(string raw, string? reason)
        {
            if (reason is null)
                return;

            var entry = $"{raw.Trim()} ({reason})";
            if (droppedSeen.Add(entry))
                droppedTunRoutes.Add(entry);
        }

        var tun = new JsonObject
        {
            ["type"] = "tun",
            ["tag"] = "tun-in",
            ["interface_name"] = options.TunInterfaceName,
            ["address"] = options.Ipv6
                ? new JsonArray { options.TunAddress, options.TunAddressV6 }
                : new JsonArray { options.TunAddress },
            ["mtu"] = options.TunMtu,
            ["auto_route"] = true,
            // strict_route выключен. Прежде здесь стояло, что он закрывает весь
            // трафик мимо туннеля, — неверно (чтение sing-tun tun_windows.go
            // 05.11, обсуждение №55): общий запрет IPv4 там закомментирован.
            // На Windows он ставит фильтры WFP: пропуск sing-box и адаптера TUN,
            // запрет порта 53 по IPv4 и IPv6 всем прочим и, если у TUN нет
            // IPv6-адреса, запрет всего IPv6. Нам это не годится: dnscrypt-proxy
            // при запуске спрашивает 9.9.9.11:53 и 8.8.8.8:53 (DnsCrypt), наши
            // проверки DNS ходят по UDP 53 мимо туннеля (SystemDnsCheck,
            // DnsUpstream, проверка роутера), а без IPv6 в TUN пропал бы весь
            // IPv6. Запрет DNS мимо туннеля, если понадобится, — своим фильтром
            // с исключениями, как KillSwitch.
            ["strict_route"] = false,
            ["stack"] = TunStacks.ForSingBox(options.TunStack),

            // Адаптеру TUN — только DNS по IPv4 (TunDnsAddress). Без ключа
            // sing-tun ставит ему и IPv6-адрес DNS, а Java берёт DNS со всех
            // адаптеров, IPv6 вперёд, и наш TUN в этом списке первый.
            ["dns_address"] = new JsonArray { TunDnsAddress(options.TunAddress) },
        };

        if (options.Scope == TunnelScope.ProxyOnly)
        {
            var captured = new List<string> { options.FakeIpV4Range };

            if (options.Ipv6)
                captured.Add(options.FakeIpV6Range);

            // Адреса резолверов заводим в туннель намеренно: без перехвата
            // запроса fakeip нечего подменять. Правило hijack-dns в маршрутах
            // стоит раньше исключения приватных сетей, поэтому запрос к роутеру
            // тоже будет перехвачен.
            foreach (var address in options.DnsServerAddresses)
                captured.Add(address);

            // Правила mode: proxy по адресу тоже должны попадать в туннель:
            // им fakeip не выдаётся, домена у них нет.
            foreach (var cidr in proxyAddresses)
                captured.Add(cidr);

            // Секция capture из конфига: диапазоны приложений, которые ходят
            // по голым адресам без DNS. Без них правило по процессу для такого
            // приложения не сработает — его трафик просто не дойдёт до туннеля.
            foreach (var cidr in options.CaptureAddresses)
                captured.Add(cidr);

            // Голые адреса из списков программ «Через VPN» в режиме «Гибрид»:
            // попадают в узкий TUN без полного перехвата, а в route.rules направляются
            // в VPN только для процесса из правила (прочим процессам достаётся final: direct).
            foreach (var cidr in options.HybridProcessCaptureAddresses)
                captured.Add(cidr);

            // Прибитые в hosts адреса проксируемых доменов. Правило на прокси
            // для них добавляется в BuildRoute — заводить сюда без правила
            // означает отправить их в direct переоткрытым сокетом.
            foreach (var cidr in options.PinnedProxyAddresses)
                captured.Add(cidr);

            // Одна сеть приходит и правилом, и секцией capture: список
            // Telegram через VPN стоит в обоих. Повтор движку не нужен.
            // Дополнительно канонизируем хостовые биты и отсеиваем немаршрутизируемые
            // в Windows CreateIpForwardEntry2 префиксы (отчёт NZ-3756A5, 26.12).
            var unique = new JsonArray();
            var routeSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in captured)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                if (!TryNormalizeTunRoutePrefix(raw, options, forRouteAddress: true, out var cidr, out var reason))
                {
                    RecordDropped(raw, reason);
                    continue;
                }

                if (routeSeen.Add(cidr))
                    unique.Add(cidr);
            }

            tun["route_address"] = unique;
        }

        var excludedAddresses = new List<string>(options.DesyncAddresses.Count + options.DirectBypassIps.Count);
        foreach (var cidr in options.DesyncAddresses)
            excludedAddresses.Add(cidr);

        foreach (var raw in options.DirectBypassIps)
        {
            if (TryNormalizeBypassIp(raw, out var normalized, out bool isLoopback) && !isLoopback)
                excludedAddresses.Add(normalized);
        }

        if (excludedAddresses.Count > 0)
        {
            // Подсети из ipset-списков пресета и внешние адреса транспортных модов.
            // При выборочном перехвате первые уже и так вне туннеля, но исключение
            // остаётся страховкой: правило mode: proxy или «Всё через VPN» иначе
            // могло бы зациклить внешний трафик транспортного мода в TUN.
            var excluded = new JsonArray();
            var excludeSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in excludedAddresses)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                if (!TryNormalizeTunRoutePrefix(raw, options, forRouteAddress: false, out var cidr, out var reason))
                {
                    RecordDropped(raw, reason);
                    continue;
                }

                if (excludeSeen.Add(cidr))
                    excluded.Add(cidr);
            }

            if (excluded.Count > 0)
                tun["route_exclude_address"] = excluded;
        }

        return new JsonArray { tun };
    }

    /// <summary>
    /// Сеть IPv6. Без IPv6 у адаптера (<see cref="SingBoxOptions.Ipv6"/>)
    /// маршрут к ней Windows поставить не может — не просим.
    /// </summary>
    private static bool IsV6(string cidr) => cidr.Contains(':');

    /// <summary>
    /// Канонизирует адрес или подсеть для <c>route_address</c> / <c>route_exclude_address</c> TUN:
    /// обнуляет хостовые биты (<c>1.2.3.4/24</c> → <c>1.2.3.0/24</c>) и отсеивает немаршрутизируемые
    /// в Windows <c>CreateIpForwardEntry2</c> префиксы (отчёт NZ-3756A5, 26.12).
    /// </summary>
    /// <remarks>
    /// При пустом <c>route_exclude_address</c> модуль <c>sing-tun</c> передаёт префиксы из
    /// <c>route_address</c> в Windows <c>CreateIpForwardEntry2</c> напрямую без <c>netipx.IPSetBuilder</c>:
    /// ненулевые биты хоста или немаршрутизируемые диапазоны (<c>0.0.0.0/8</c>, <c>127.0.0.0/8</c>,
    /// <c>224.0.0.0/4</c>, <c>240.0.0.0/4</c>, <c>::/N</c>, <c>::1/128</c>, <c>ff00::/8</c>,
    /// <c>::ffff:0:0/96</c>, пересечение с собственной подсетью TUN) проходят <c>sing-box check</c>,
    /// но валят запуск с <c>starting TUN interface: The parameter is incorrect.</c>
    /// </remarks>
    internal static bool TryNormalizeTunRoutePrefix(
        string? raw,
        SingBoxOptions options,
        bool forRouteAddress,
        out string normalized,
        out string? rejectReason)
    {
        normalized = string.Empty;
        rejectReason = null;

        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        var clean = AddressInput.Normalize(trimmed);
        if (clean is null)
        {
            rejectReason = "некорректный адрес/маска";
            return false;
        }

        int slash = clean.IndexOf('/');
        var hostPart = slash >= 0 ? clean[..slash] : clean;
        if (!IPAddress.TryParse(hostPart, out var network))
        {
            rejectReason = "некорректный адрес";
            return false;
        }

        bool isV6 = network.AddressFamily == AddressFamily.InterNetworkV6;
        int prefixLength = slash >= 0
            ? int.Parse(clean[(slash + 1)..], System.Globalization.CultureInfo.InvariantCulture)
            : (isV6 ? 128 : 32);

        // В IPv4-only TUN IPv6-префиксы пропускаются штатно — это не ошибка конфига.
        if (isV6 && !options.Ipv6)
            return false;

        Span<byte> bytes = stackalloc byte[16];
        if (!network.TryWriteBytes(bytes, out int len))
        {
            rejectReason = "некорректный адрес";
            return false;
        }

        var netBytes = bytes[..len];

        if (!isV6)
        {
            if (len != 4)
            {
                rejectReason = "некорректный IPv4";
                return false;
            }

            if (OverlapsPrefix(netBytes, prefixLength, [127, 0, 0, 0], 8))
            {
                rejectReason = "loopback 127.0.0.0/8";
                return false;
            }

            if (forRouteAddress)
            {
                if (OverlapsPrefix(netBytes, prefixLength, [0, 0, 0, 0], 8))
                {
                    rejectReason = "сеть 0.0.0.0/8";
                    return false;
                }

                if (OverlapsPrefix(netBytes, prefixLength, [224, 0, 0, 0], 3))
                {
                    rejectReason = "мультикаст/резерв 224.0.0.0/3";
                    return false;
                }

                Span<byte> tunV4 = stackalloc byte[4];
                if (TryParseMaskedPrefix(options.TunAddress, AddressFamily.InterNetwork, tunV4, out int tunV4Bits)
                    && OverlapsPrefix(netBytes, prefixLength, tunV4, tunV4Bits))
                {
                    rejectReason = "пересекается с подсетью TUN";
                    return false;
                }
            }
        }
        else
        {
            if (len != 16)
            {
                rejectReason = "некорректный IPv6";
                return false;
            }

            ReadOnlySpan<byte> v6Loopback = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1];
            if (OverlapsPrefix(netBytes, prefixLength, v6Loopback, 128))
            {
                rejectReason = "loopback ::1";
                return false;
            }

            if (forRouteAddress)
            {
                ReadOnlySpan<byte> v6Any = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
                if (OverlapsPrefix(netBytes, prefixLength, v6Any, 128))
                {
                    rejectReason = "сеть ::/N";
                    return false;
                }

                ReadOnlySpan<byte> v6Multicast = [0xFF, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
                if (OverlapsPrefix(netBytes, prefixLength, v6Multicast, 8))
                {
                    rejectReason = "мультикаст ff00::/8";
                    return false;
                }

                ReadOnlySpan<byte> v6Mapped = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0, 0, 0, 0];
                if (OverlapsPrefix(netBytes, prefixLength, v6Mapped, 96))
                {
                    rejectReason = "IPv4-mapped ::ffff:0:0/96";
                    return false;
                }

                ReadOnlySpan<byte> v6WinSiteLocal = [0xFE, 0xC0, 0, 0, 0, 0, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0];
                if (OverlapsPrefix(netBytes, prefixLength, v6WinSiteLocal, 64))
                {
                    rejectReason = "заглушка Windows fec0:0:0:ffff::/64";
                    return false;
                }

                Span<byte> tunV6 = stackalloc byte[16];
                if (TryParseMaskedPrefix(options.TunAddressV6, AddressFamily.InterNetworkV6, tunV6, out int tunV6Bits)
                    && OverlapsPrefix(netBytes, prefixLength, tunV6, tunV6Bits))
                {
                    rejectReason = "пересекается с подсетью TUN";
                    return false;
                }
            }
        }

        normalized = $"{network}/{prefixLength}";
        return true;
    }

    private static bool TryParseMaskedPrefix(string? cidr, AddressFamily expectedFamily, Span<byte> dest, out int bits)
    {
        bits = 0;
        var clean = AddressInput.Normalize(cidr);
        if (clean is null)
            return false;

        int slash = clean.IndexOf('/');
        var hostPart = slash >= 0 ? clean[..slash] : clean;
        if (!IPAddress.TryParse(hostPart, out var ip) || ip.AddressFamily != expectedFamily)
            return false;

        int maxBits = expectedFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
        bits = slash >= 0
            ? int.Parse(clean[(slash + 1)..], System.Globalization.CultureInfo.InvariantCulture)
            : maxBits;

        return ip.TryWriteBytes(dest, out int written) && written == dest.Length;
    }

    private static bool OverlapsPrefix(ReadOnlySpan<byte> a, int aBits, ReadOnlySpan<byte> b, int bBits)
    {
        int common = Math.Min(aBits, bBits);
        int fullBytes = common / 8;

        for (int i = 0; i < fullBytes; i++)
        {
            if (a[i] != b[i])
                return false;
        }

        int rem = common % 8;
        if (rem == 0)
            return true;

        byte mask = (byte)(0xFF << (8 - rem));
        return (a[fullBytes] & mask) == (b[fullBytes] & mask);
    }

    private static bool TryNormalizeBypassIp(string? raw, out string normalized, out bool isLoopback)
    {
        normalized = string.Empty;
        isLoopback = false;

        var clean = AddressInput.Normalize(raw);
        if (clean is null)
            return false;

        int slash = clean.IndexOf('/');
        var hostPart = slash >= 0 ? clean[..slash] : clean;
        if (!IPAddress.TryParse(hostPart, out var ip))
            return false;

        int maxPrefix = ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
        int prefix = slash >= 0
            ? int.Parse(clean[(slash + 1)..], System.Globalization.CultureInfo.InvariantCulture)
            : maxPrefix;

        isLoopback = SystemResolvers.IsLoopbackAddress(ip);
        normalized = $"{ip}/{prefix}";
        return true;
    }

    private static JsonArray BuildOutbounds(
        IReadOnlyList<ProxyServer> servers,
        IReadOnlyDictionary<ProxyServer, string> tags,
        SingBoxOptions options,
        IReadOnlyList<ServerPool> pools)
    {
        var outbounds = new JsonArray
        {
            new JsonObject { ["type"] = "direct", ["tag"] = "direct" },
        };

        // Endpoint'ы описаны отдельным разделом, но в группы входят наравне
        // с исходящими: для urltest и селектора это такой же тег.
        foreach (var server in servers.Where(s => !s.IsEndpoint))
        {
            var tag = tags[server];
            bool mlkem = server.RealityMlkemHint
                || options.RealityMlkem
                || options.RealityMlkemTags.Contains(tag)
                || options.RealityMlkemTags.Contains(server.Tag);
            outbounds.Add(Fragment(BuildOutbound(server, tag, mlkem), options.TlsFragment));
        }

        if (servers.Count == 0)
            return outbounds;

        // Домашние выходы можно вывести из автоподбора. Иначе он неизбежно
        // на них и оседает: выбор идёт по задержке, а ближайший сервер —
        // свой же. Для обхода блокировки оператора это годится, для сервисов,
        // закрывающихся от страны, — нет: адрес остаётся отечественным,
        // и отказ приходит тот же, что и без туннеля.
        //
        // WARP — тоже домашний, хоть флага в имени у него и нет: Cloudflare
        // выпускает в ближайшем городе, из России — в Москве (замер 01.10:
        // loc=RU, colo=DME, warp=on). До 01.10 «только зарубежные» его
        // пропускали запасным.
        var eligible = options.ForeignExitsOnly
            ? servers.Where(s => !LooksDomestic(tags[s]) && !s.IsSelfRegistering).ToList()
            : servers;

        // Но не до пустоты: подписка может состоять из домашних серверов
        // целиком, и группа без единого участника не даст конфигу
        // запуститься вовсе.
        if (eligible.Count == 0)
            eligible = servers;

        // Заведомо мёртвые — мимо автоподбора.
        //
        // Мёртвый сервер в группе не бесплатен: движок опрашивает его наравне
        // с живыми, а осев на нём, молчит до следующего замера. У владельца
        // 20.09 таких было семеро из девяти, и подписка работала еле-еле.
        //
        // Из селектора они при этом НЕ убираются: закрепить такой сервер
        // руками — законное желание. Сервер мог подняться между нашими
        // замерами, а мы бы лишили человека возможности это проверить.
        //
        // WARP (выход, что регистрируется сам) в этом счёте не участвует.
        // С 01.10 с серверами подписок он в один конфиг не попадает вовсе:
        // включённый WARP — единственный выход (Warp.TunnelExits), и в группу
        // его приводит «не до пустоты» ниже. До 01.10 он входил в группу
        // запасным — когда живых серверов подписки нет. Замер 23.09: наравне
        // с ними он выигрывал всегда. Одиночный запрос через него — 147 мс против
        // 220–265 у серверов SecureWay, выход-то в Москве, а под нагрузкой
        // он держит одно-два соединения: 575 соединений Telegram висели
        // через него с нулём байт. Хуже того, пробником он не замеряется
        // и мёртвым не числится никогда, так что прежняя защита «не до
        // пустоты» видела в нём живого и выводила все девять серверов
        // подписки — отмеченных мёртвыми по замерам, сделанным ещё
        // с неверной набивкой XHTTP.
        var primary = eligible.Where(s => !s.IsSelfRegistering).ToList();
        var reserve = eligible.Where(s => s.IsSelfRegistering).ToList();

        var alive = primary
            .Where(s => !options.DeadServerTags.Contains(tags[s]))
            .ToList();

        // И снова не до пустоты. Подписка бывает мёртвой целиком — или
        // отмеченной мёртвой по устаревшим замерам. Тогда пусть движок
        // сам перебирает всех вместе с запасным: это лучше, чем конфиг,
        // который не читается, и лучше, чем один WARP.
        eligible = alive.Count > 0 ? alive : [.. primary, .. reserve];

        eligible = CapPerEntry(eligible, tags, options);

        var members = new JsonArray();
        foreach (var server in eligible)
            members.Add(tags[server]);

        // urltest сам опрашивает серверы и выбирает быстрейший из живых.
        // Статический список этого не умеет: раньше по умолчанию брался
        // первый сервер подписки, и если он мёртв — а у провайдера
        // это обычное дело, — прокси не работал вовсе.
        outbounds.Add(LatencyGroup(LatencyTag, members, options));

        // Поверх — селектор: только он позволяет закрепить конкретный сервер
        // вручную через Clash API. По умолчанию указывает на автоподбор.
        var selectorMembers = new JsonArray { LatencyTag };
        foreach (var server in servers)
            selectorMembers.Add(tags[server]);

        // Прямой выход — участник группы, и это не украшение.
        //
        // Когда выходы подписки перестают отвечать все разом, трафик,
        // направленный в туннель, уходит в никуда; в режиме «всё через VPN»
        // это вся сеть целиком. Переключить группу сюда — способ увести его
        // мимо туннеля мгновенно, не пересобирая конфиг и не перезапуская
        // движок, то есть не обрывая заодно и то, что ещё работало.
        //
        // Решает <see cref="TunnelBypass"/>; здесь только возможность.
        // Последним в списке — чтобы в чужих панелях управления он стоял
        // после серверов, а не перед ними: умолчание задаётся ниже явно
        // и от порядка не зависит.
        selectorMembers.Add("direct");

        // Закреплённый сервер должен существовать: тег из настроек мог остаться
        // от прежней подписки, а ссылка на отсутствующий outbound не даст
        // конфигу даже запуститься.
        var pinned = options.PreferredServerTag is { } wanted
            ? servers.Select(s => tags[s]).FirstOrDefault(t => t.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            : null;

        outbounds.Add(new JsonObject
        {
            ["type"] = "selector",
            ["tag"] = options.SelectorTag,
            ["outbounds"] = selectorMembers,
            ["default"] = pinned ?? LatencyTag,
        });

        foreach (var pool in pools)
            AddPool(outbounds, pool, servers, tags, options);

        if (options.LocalProxyPort is not null)
            outbounds.Add(ProxyExit(servers, tags, options, pools, pinned));

        // «Авто» для DNS (владелец, 05.10): резолвер ходит через свой
        // переключатель — при запуске напрямую, пока туннель не прогрет,
        // дальше куда поставит надзор. Обрывать идущие соединения при
        // переключении обязательно: DoH держит одно соединение HTTP/2
        // часами, и без обрыва запросы так и шли бы прежним путём.
        if (!options.IsSplitDns(tags.Count > 0) && !options.RouterDns && !options.IsLocalDnsUpstream
            && options.DnsViaAuto && !options.DnsThroughTunnel && options.DnsMode != Core.DnsMode.Tunnel && tags.Count > 0)
        {
            outbounds.Add(new JsonObject
            {
                ["type"] = "selector",
                ["tag"] = SingBoxOptions.DnsPathTag,
                ["outbounds"] = new JsonArray { options.SelectorTag, "direct" },
                ["default"] = "direct",
                ["interrupt_exist_connections"] = true,
            });
        }

        return outbounds;
    }

    /// <summary>
    /// Собирает раздел <c>endpoints</c>: серверы, которые для движка не выход,
    /// а сетевой интерфейс со своим адресом.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Единственный такой протокол у нас — WireGuard, и появился он ради WARP.
    /// До sing-box 1.11 он описывался обычным исходящим; в 1.13 старая форма
    /// убрана, и другого способа, кроме <c>endpoints</c>, нет.
    /// </para>
    /// <para>
    /// Поле <c>reserved</c> у пира не пишется: в 1.14 его нет в структуре
    /// вовсе — движок отвергает конфиг со словами <c>json: unknown field</c>.
    /// Cloudflare кладёт туда идентификатор клиента, но и <c>wg-quick</c>,
    /// которым WARP пользуются повсеместно, о таком поле не знает.
    /// </para>
    /// </remarks>
    private static JsonArray BuildEndpoints(
        IReadOnlyList<ProxyServer> servers,
        IReadOnlyDictionary<ProxyServer, string> tags)
    {
        var endpoints = new JsonArray();

        foreach (var server in servers.Where(s => s.IsEndpoint))
        {
            var addresses = new JsonArray();
            foreach (var address in server.LocalAddresses)
                addresses.Add(address);

            var peer = new JsonObject
            {
                ["address"] = server.Host,
                ["port"] = (int)server.Port,
                ["public_key"] = server.PeerPublicKey ?? string.Empty,
                ["allowed_ips"] = new JsonArray { "0.0.0.0/0", "::/0" },
                ["persistent_keepalive_interval"] = server.KeepaliveSeconds,
            };

            if (!string.IsNullOrEmpty(server.PreSharedKey))
                peer["pre_shared_key"] = server.PreSharedKey;

            var endpoint = new JsonObject
            {
                ["type"] = "wireguard",
                ["tag"] = tags[server],
                ["mtu"] = server.Mtu,
                ["address"] = addresses,
                ["private_key"] = server.Credential,
                ["peers"] = new JsonArray { peer },

                // Без detour движок открывает сокеты IPv4 и IPv6 сразу и привязывает
                // оба к сетевой карте; где на карте выключен IPv6, падает весь сокет:
                // «unable to update bind: An invalid argument was supplied», и ни
                // одного рукопожатия (обсуждение №40, 28.10: после включения IPv6
                // ошибка из журнала ушла). С detour берётся сокет одного семейства —
                // к адресу сервера (замер 28.10, sing-box 2.7.3: «receive incoming
                // receive» вместо пары v4/v6). Цена: сервер, заданный именем, только
                // по IPv4.
                ["detour"] = "direct",
            };

            // AmneziaWG — блок маскировки сборки extended; типы значений
            // приведены при разборе (AmneziaSettings).
            if (server.AmneziaOptions is { } amnezia)
                endpoint["amnezia"] = JsonNode.Parse(amnezia);

            endpoints.Add(endpoint);
        }

        return endpoints;
    }

    /// <summary>
    /// Похож ли сервер на отечественный по его названию.
    /// </summary>
    /// <remarks>
    /// <para>
    /// По названию, потому что другого источника нет: страну выхода знает
    /// только сам сервер, а спрашивать её у каждого — это подключение к каждому
    /// перед сборкой конфига. Названия ставит поставщик подписки, и флаг
    /// с «Россия» в них встречается у всех, кого доводилось видеть.
    /// </para>
    /// <para>
    /// Способ приблизительный, и это признаётся вслух: «США (вход РФ)» назван
    /// американским, а выходит, по замерам, в России. Поэтому исключение —
    /// не гарантия, а отсев очевидного; страну выхода проверка блокировок
    /// всё равно спрашивает отдельно и говорит, если та не та.
    /// </para>
    /// </remarks>
    internal static bool LooksDomestic(string tag) =>
        tag.Contains("🇷🇺", StringComparison.Ordinal)
        || tag.Contains("Россия", StringComparison.OrdinalIgnoreCase)
        || tag.Contains("Russia", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Ставит в исходящий готовый адрес вместо имени сервера.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Разрывает замкнутый круг проверки. Чтобы соединиться с сервером,
    /// sing-box должен разрешить его имя; разрешает он обычным запросом
    /// к 8.8.8.8, а при работающем движке этот запрос перехватывает TUN
    /// и отвечает сам. В логе это выглядело так: <c>lookup failed for
    /// holaris…sslip.io: context deadline exceeded</c> — при том что сервер
    /// был жив и отзывался по TCP за семьдесят миллисекунд.
    /// </para>
    /// <para>
    /// Имя при этом обязано остаться в <c>server_name</c>: по нему сервер
    /// выбирает сертификат, и подстановка адреса без этого ломала бы TLS
    /// вместо того, чтобы чинить разрешение имён.
    /// </para>
    /// </remarks>
    private static JsonObject PinAddress(JsonObject outbound, ProxyServer server, string? resolvedAddress)
    {
        // У MASQUE узла нет: движок выбирает его сам и поле server не примет.
        // Подставлять туда адрес — значит собрать конфиг, который не читается.
        if (server.Protocol == ProxyProtocol.Masque)
            return outbound;

        if (string.IsNullOrEmpty(resolvedAddress)
            || string.Equals(resolvedAddress, server.Host, StringComparison.OrdinalIgnoreCase))
        {
            return outbound;
        }

        outbound["server"] = resolvedAddress;

        if (outbound["tls"] is JsonObject tls && tls["server_name"] is null)
            tls["server_name"] = string.IsNullOrEmpty(server.Sni) ? server.Host : server.Sni;

        return outbound;
    }

    /// <summary>
    /// Сериализует один исходящий <see cref="ProxyServer"/> в санитизированный JSON-объект sing-box
    /// (для узлов из YAML/JSON-источников без исходной URI-ссылки).
    /// </summary>
    public static string? BuildSingleOutboundJson(ProxyServer server, string? tag = null, bool realityMlkem = false)
    {
        if (server.IsEndpoint || !server.IsUsableOutbound)
            return null;

        var outbound = BuildOutbound(server, tag ?? server.Tag, realityMlkem || server.RealityMlkemHint);
        return outbound.ToJsonString();
    }

    /// <summary>
    /// Собирает документ JSON sing-box вида <c>{ "outbounds": [ ... ] }</c> из списка серверов
    /// с заданными тегами (читается <see cref="SubscriptionParser.ParseBody"/> обратно без потерь).
    /// </summary>
    public static string BuildOutboundsDocument(IReadOnlyList<(ProxyServer Server, string Tag)> items)
    {
        var outbounds = new JsonArray();
        foreach (var (server, tag) in items)
        {
            if (server.IsEndpoint || !server.IsUsableOutbound)
                continue;

            outbounds.Add(BuildOutbound(server, tag, server.RealityMlkemHint));
        }

        var doc = new JsonObject { ["outbounds"] = outbounds };
        return doc.ToJsonString(SerializerOptions);
    }

    private static JsonObject BuildOutbound(ProxyServer server, string tag, bool realityMlkem = true)
    {
        // MASQUE поверх HTTP/2, а не QUIC, — так WARP ожил 23.09, на движке
        // 1.14.1-extended-2.7.2. Замер на машине владельца, отдельный
        // sing-box, рабочие движки не тронуты:
        //
        //   QUIC, как было         узел 162.159.198.2 молчит, трафика нет
        //   HTTP/2, пустой кэш     регистрация напрямую прошла, warp=on, 204 мс
        //   HTTP/2, запись в кэше  warp=on, 173 мс, без туннеля
        //
        // HTTP/2 — обычный TLS на TCP 443; QUIC до узла Cloudflare у этого
        // оператора не доходит. Регистрация на 1.14.0 не проходила вовсе
        // (приветствие Go), на 1.14.1 проходит напрямую — движок её переделал.
        //
        // Узел движок по-прежнему выбирает сам. Имя выхода не менять:
        // учётная запись в кэше привязана к нему, и с другим именем движок
        // пошёл бы регистрироваться заново. История — docs/warp.md.
        if (server.Protocol == ProxyProtocol.Masque)
        {
            return new JsonObject
            {
                ["type"] = "masque",
                ["tag"] = tag,
                ["use_http2"] = true,
            };
        }

        if (server.RawSingBoxOutboundJson is { Length: > 0 } rawJson
            && TryBuildRawSingBoxOutbound(rawJson, server, tag, realityMlkem) is { } passThrough)
        {
            return passThrough;
        }

        var outbound = new JsonObject
        {
            ["tag"] = tag,
            ["server"] = server.Host,
            // Приведение к int обязательно: у ushort нет неявного преобразования
            // в JsonNode, и значение ушло бы через резолвер типов, которого нет.
            ["server_port"] = (int)server.Port,
        };

        switch (server.Protocol)
        {
            case ProxyProtocol.Vless:
                outbound["type"] = "vless";
                outbound["uuid"] = server.Credential;
                // Клиентский вариант Vision из Xray — обычным: sing-box его не знает (№38).
                if (VlessFlows.ForSingBox(server.Flow) is { Length: > 0 } flow)
                    outbound["flow"] = flow;
                // VLESS Encryption: без него сервер, который его требует, рвёт рукопожатие.
                if (VlessEncryption.ForSingBox(server.Encryption) is { Length: > 0 } encryption)
                    outbound["encryption"] = encryption;
                // XUDP по умолчанию (issue #102): без него sing-box рвёт игровые UDP-потоки
                // через VLESS с «listen packet connection: context canceled».
                if (VlessPacketEncoding.ForSingBox(server.PacketEncoding) is { Length: > 0 } packetEncoding)
                    outbound["packet_encoding"] = packetEncoding;
                break;

            case ProxyProtocol.Vmess:
                outbound["type"] = "vmess";
                outbound["uuid"] = server.Credential;
                outbound["alter_id"] = server.AlterId;
                outbound["security"] = "auto";
                break;

            case ProxyProtocol.Trojan:
                outbound["type"] = "trojan";
                outbound["password"] = server.Credential;
                break;

            case ProxyProtocol.Shadowsocks:
                outbound["type"] = "shadowsocks";
                // Короткие имена Xray и Clash — полными: sing-box их не знает (№38).
                outbound["method"] = ShadowsocksMethods.ForSingBox(server.Method) ?? ShadowsocksMethods.Default;
                outbound["password"] = server.Credential;
                break;

            case ProxyProtocol.Hysteria2:
                outbound["type"] = "hysteria2";
                outbound["password"] = server.Credential;

                // Без этого блока сервер с обфускацией не отвечает вовсе:
                // он отбрасывает пакеты, не прошедшие её, и делает это молча.
                if (!string.IsNullOrEmpty(server.ObfsType))
                {
                    var obfs = new JsonObject { ["type"] = server.ObfsType };

                    if (!string.IsNullOrEmpty(server.ObfsPassword))
                        obfs["password"] = server.ObfsPassword;

                    outbound["obfs"] = obfs;
                }

                // Смена портов (PortHopping). server_port рядом движок терпит
                // (check и запуск, 24.10) и при смене не берёт; интервал —
                // его же 30 секунд, своего в ссылках не пишут.
                // Нормализуем защитно: ненормализованный диапазон «20000-20050» или
                // мусорная запись иначе валят весь конфиг sing-box («bad port range»).
                if (PortHopping.Normalize(server.HopPorts) is { } hopPorts)
                {
                    var ports = new JsonArray();
                    foreach (var range in PortHopping.Ranges(hopPorts))
                        ports.Add(range);

                    outbound["server_ports"] = ports;
                }

                break;

            // Новые с 01.10: TUIC, Hysteria первой версии, AnyTLS. Собираются
            // здесь, как прочие, а не выходом «parser» движка, который сам
            // разбирает ссылку: проба на 1.14.1-extended-2.7.2 показала, что
            // непонятая им ссылка — у Hysteria он ждёт up_mbps, а люди пишут
            // upmbps — роняет весь конфиг, а с ним и все остальные серверы.
            // И подставить адрес вместо имени (PinAddress) в ссылку нельзя.
            case ProxyProtocol.Tuic:
                outbound["type"] = "tuic";
                outbound["uuid"] = server.Credential;
                outbound["password"] = server.Password ?? string.Empty;

                if (!string.IsNullOrEmpty(server.CongestionControl))
                    outbound["congestion_control"] = server.CongestionControl;

                if (!string.IsNullOrEmpty(server.UdpRelayMode))
                    outbound["udp_relay_mode"] = server.UdpRelayMode;

                break;

            case ProxyProtocol.Hysteria:
                outbound["type"] = "hysteria";
                outbound["up_mbps"] = server.UpMbps;
                outbound["down_mbps"] = server.DownMbps;

                if (!string.IsNullOrEmpty(server.Credential))
                    outbound["auth_str"] = server.Credential;

                // У первой версии обфускация — просто пароль (xplus), без типа.
                if (!string.IsNullOrEmpty(server.ObfsPassword))
                    outbound["obfs"] = server.ObfsPassword;

                break;

            case ProxyProtocol.AnyTls:
                outbound["type"] = "anytls";
                outbound["password"] = server.Credential;
                break;

            // Обсуждение №35 (22.10): обычные прокси. Имя и пароль — только
            // если заданы: пустые sing-box отправил бы прокси как настоящие.
            case ProxyProtocol.Socks:
                outbound["type"] = "socks";
                outbound["version"] = server.SocksVersion ?? "5";
                AddLogin(outbound, server);
                break;

            case ProxyProtocol.Http:
                outbound["type"] = "http";
                AddLogin(outbound, server);
                break;

            case ProxyProtocol.Wireguard:
                throw new InvalidOperationException(
                    "WireGuard собирается в endpoints, а не в исходящие — см. BuildEndpoints.");

            default:
                throw new NotSupportedException($"Протокол {server.Protocol} не поддерживается генератором.");
        }

        var tls = BuildTls(server, realityMlkem);
        if (tls is not null)
            outbound["tls"] = tls;

        var transport = BuildTransport(server);
        if (transport is not null)
            outbound["transport"] = transport;

        return outbound;
    }

    /// <summary>
    /// Собирает исходящий на базе санитизированного JSON из подписки sing-box (pass-through):
    /// сохраняет неизвестные будущие поля (например <c>multiplex</c>, <c>tcp_fast_open</c>,
    /// новые опции протоколов и TLS), одновременно нормализуя тег, числовой порт, шифры,
    /// <c>flow</c>/<c>packet_encoding</c> и блок <c>tls</c>.
    /// </summary>
    private static JsonObject? TryBuildRawSingBoxOutbound(
        string rawJson,
        ProxyServer server,
        string tag,
        bool realityMlkem)
    {
        JsonObject? outbound;
        try
        {
            outbound = JsonNode.Parse(rawJson) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        if (outbound is null)
            return null;

        outbound["tag"] = tag;
        outbound["server"] = server.Host;
        outbound["server_port"] = (int)server.Port;

        switch (server.Protocol)
        {
            case ProxyProtocol.Vless:
                if (VlessFlows.ForSingBox(server.Flow) is { Length: > 0 } flow)
                    outbound["flow"] = flow;
                else
                    outbound.Remove("flow");

                if (VlessEncryption.ForSingBox(server.Encryption) is { Length: > 0 } encryption)
                    outbound["encryption"] = encryption;

                if (VlessPacketEncoding.ForSingBox(server.PacketEncoding) is { Length: > 0 } packetEncoding)
                    outbound["packet_encoding"] = packetEncoding;
                break;

            case ProxyProtocol.Shadowsocks:
                outbound["method"] = ShadowsocksMethods.ForSingBox(server.Method) ?? ShadowsocksMethods.Default;
                break;

            case ProxyProtocol.Hysteria2:
                if (PortHopping.Normalize(server.HopPorts) is { } hopPorts)
                {
                    var ports = new JsonArray();
                    foreach (var range in PortHopping.Ranges(hopPorts))
                        ports.Add(range);
                    outbound["server_ports"] = ports;
                }
                else
                {
                    outbound.Remove("server_ports");
                }
                break;

            case ProxyProtocol.Hysteria:
                outbound["up_mbps"] = server.UpMbps;
                outbound["down_mbps"] = server.DownMbps;
                break;

            case ProxyProtocol.Socks:
                outbound["version"] = server.SocksVersion ?? "5";
                break;
        }

        var builtTls = BuildTls(server, realityMlkem);
        if (builtTls is not null)
        {
            if (outbound["tls"] is JsonObject rawTls)
                MergeTls(rawTls, builtTls, realityMlkem);
            else
                outbound["tls"] = builtTls;
        }

        return outbound;
    }

    private static void MergeTls(JsonObject target, JsonObject built, bool realityMlkem)
    {
        target["enabled"] = true;

        if (built["server_name"] is { } sni)
            target["server_name"] = sni.DeepClone();

        if (built["insecure"] is { } insecure)
            target["insecure"] = insecure.DeepClone();

        if (built["alpn"] is { } alpn && target["alpn"] is null)
            target["alpn"] = alpn.DeepClone();

        if (built["utls"] is JsonObject builtUtls)
        {
            target["utls"] = builtUtls.DeepClone();
        }
        else if (target["utls"] is JsonObject rawUtls)
        {
            var rawFp = rawUtls["fingerprint"]?.GetValueKind() == JsonValueKind.String
                ? rawUtls["fingerprint"]!.GetValue<string>()
                : null;
            if (Fingerprint(rawFp) is null)
                target.Remove("utls");
        }

        if (built["reality"] is JsonObject builtReality)
        {
            if (target["reality"] is JsonObject rawReality)
            {
                rawReality["enabled"] = true;
                if (builtReality["public_key"] is { } pbk)
                    rawReality["public_key"] = pbk.DeepClone();
                if (builtReality["short_id"] is { } sid)
                    rawReality["short_id"] = sid.DeepClone();
                if (realityMlkem)
                    rawReality["support_x25519mlkem768"] = true;
                else
                    rawReality.Remove("support_x25519mlkem768");
            }
            else
            {
                target["reality"] = builtReality.DeepClone();
            }
        }

        if (built["ech"] is JsonObject builtEch && target["ech"] is null)
            target["ech"] = builtEch.DeepClone();

        if (built["certificate_public_key_sha256"] is JsonArray builtPin
            && target["certificate_public_key_sha256"] is null)
        {
            target["certificate_public_key_sha256"] = builtPin.DeepClone();
        }
    }

    /// <summary>Имя и пароль прокси SOCKS или HTTP, если они есть.</summary>
    private static void AddLogin(JsonObject outbound, ProxyServer server)
    {
        if (!string.IsNullOrEmpty(server.Credential))
            outbound["username"] = server.Credential;

        if (!string.IsNullOrEmpty(server.Password))
            outbound["password"] = server.Password;
    }

    /// <summary>
    /// Фрагментация рукопожатия TLS с сервером — если включена в настройках.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Владелец 07.10. Только у протоколов поверх TCP с TLS: VLESS, VMess,
    /// Trojan, AnyTLS. У QUIC (Hysteria, Hysteria2, TUIC) рукопожатие идёт
    /// в пакетах UDP, и резать там нечего; WireGuard и Shadowsocks без TLS.
    /// </para>
    /// <para>
    /// «Записями» — <c>record_fragment</c>: приветствие несколькими записями TLS,
    /// дёшево. «Пакетами» — <c>fragment</c>: несколькими пакетами TCP с паузой
    /// между ними, сильнее и медленнее; на Windows паузу движок подбирает сам
    /// с правами администратора, которые у программы есть. Конфиг с обоими
    /// принимает sing-box check (1.14.1-extended-2.7.2); на живом сервере,
    /// который режут, — не проверено, с REALITY — тоже.
    /// </para>
    /// </remarks>
    internal static JsonObject Fragment(JsonObject outbound, TlsFragment mode)
    {
        if (mode == TlsFragment.Off
            || outbound["type"]?.GetValue<string>() is not ("vless" or "vmess" or "trojan" or "anytls")
            || outbound["tls"] is not JsonObject tls)
        {
            return outbound;
        }

        if (mode == TlsFragment.Records)
            tls["record_fragment"] = true;
        else
            tls["fragment"] = true;

        return outbound;
    }

    private static JsonObject? BuildTls(ProxyServer server, bool realityMlkem)
    {
        bool reality = server.Security.Equals("reality", StringComparison.OrdinalIgnoreCase);
        // TUIC, Hysteria и AnyTLS без TLS не бывают — он у них в протоколе.
        bool tls = reality
            || server.Security.Equals("tls", StringComparison.OrdinalIgnoreCase)
            || server.Protocol is ProxyProtocol.Hysteria2 or ProxyProtocol.Trojan
                or ProxyProtocol.Tuic or ProxyProtocol.Hysteria or ProxyProtocol.AnyTls;

        if (!tls)
            return null;

        var block = new JsonObject { ["enabled"] = true };

        if (!string.IsNullOrEmpty(server.Sni))
            block["server_name"] = server.Sni;

        if (server.AllowInsecure)
            block["insecure"] = true;

        // ALPN по умолчанию у протоколов на QUIC: серверы TUIC ждут h3,
        // Hysteria первой версии — «hysteria», и без него рукопожатие
        // не сходится. В ссылках его часто не пишут.
        IReadOnlyList<string> alpnValues = server.Alpn.Count > 0 ? WebSocketPath.Alpn(server.Transport, server.Alpn)
            : server.Protocol == ProxyProtocol.Tuic ? ["h3"]
            : server.Protocol == ProxyProtocol.Hysteria ? ["hysteria"]
            : [];

        if (alpnValues.Count > 0)
        {
            var alpn = new JsonArray();
            foreach (var value in alpnValues)
                alpn.Add(value);

            block["alpn"] = alpn;
        }

        // uTLS подделывает отпечаток клиента. Для REALITY он обязателен:
        // без него сервер не отвечает.
        //
        // При realityMlkem = true серверу REALITY передаётся support_x25519mlkem768: true.
        // Замер 02.12 (sing-box 1.14.6-extended-2.7.4, снятый ClientHello):
        //   - firefox (1886 Б, JA4 t13d1715h2_5b57614c22b0_a54fffd0eb61),
        //     safari (1534 Б) и шесть профилей chrome* стабильно кладут
        //     X25519MLKEM768 (0x11ec, 1216 Б) перед X25519 (0x1d, 32 Б);
        //   - edge, ios, qq долю не шлют (517 Б);
        //   - chrome даже с ML-KEM сохраняет тот же JA4 t13d1516h2_8daaf6152771_d8a2da3f94cd,
        //     который ТСПУ режет к зарубежным дата-центрам (замер 29.10).
        // Поэтому при включённом ML-KEM сохраняем firefox/safari/chrome* из ссылки,
        // а прочим (пустому, edge, ios, randomized) ставим firefox, а не chrome.
        //
        // При realityMlkem = false — короткое приветствие без support_x25519mlkem768,
        // а ссылке без отпечатка — firefox (работает со старыми серверами REALITY и
        // не попадает под блокировку длинного ClientHello > 1460 Б).
        string? fingerprint = Fingerprint(server.Fingerprint);
        if (fingerprint is not null || reality)
        {
            string chosen = reality
                ? realityMlkem
                    ? (SupportsMlkemFingerprint(fingerprint) ? fingerprint! : "firefox")
                    : (fingerprint ?? "firefox")
                : fingerprint!;

            block["utls"] = new JsonObject
            {
                ["enabled"] = true,
                ["fingerprint"] = chosen,
            };
        }

        if (reality)
        {
            var realityBlock = new JsonObject { ["enabled"] = true };

            if (!string.IsNullOrEmpty(server.RealityPublicKey))
                realityBlock["public_key"] = server.RealityPublicKey;

            if (!string.IsNullOrEmpty(server.RealityShortId))
                realityBlock["short_id"] = server.RealityShortId;

            if (realityMlkem)
                realityBlock["support_x25519mlkem768"] = true;

            block["reality"] = realityBlock;
        }
        else
        {
            if (BuildEchBlock(server.EchConfig) is { } echBlock)
                block["ech"] = echBlock;

            if (NormalizeCertSha256Base64(server.CertPublicKeySha256) is { } certPin)
                block["certificate_public_key_sha256"] = new JsonArray { certPin };
        }

        return block;
    }

    /// <summary>
    /// Строит блок <c>tls.ech</c> для sing-box 1.14 из строки параметра ссылки или конфига.
    /// Принимает <c>true</c>/<c>1</c>, готовый PEM (<c>-----BEGIN ECH CONFIGS-----</c>)
    /// или сырой base64 (оборачивается в PEM); сторонние строки вроде Xray <c>outer+https://…</c>
    /// переводятся в <c>{ "enabled": true }</c> без поля <c>config</c>, чтобы не ломать <c>sing-box check</c>.
    /// </summary>
    internal static JsonObject? BuildEchBlock(string? echConfig)
    {
        if (string.IsNullOrWhiteSpace(echConfig))
            return null;

        var trimmed = echConfig.Trim();
        if (trimmed.Equals("0", StringComparison.Ordinal)
            || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var ech = new JsonObject { ["enabled"] = true };

        if (trimmed.Equals("1", StringComparison.Ordinal)
            || trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return ech;
        }

        if (trimmed.Contains("BEGIN ECH CONFIGS", StringComparison.OrdinalIgnoreCase))
        {
            ech["config"] = new JsonArray { trimmed };
            return ech;
        }

        // Сырой base64 без пробелов и URL-схемы (например из ?ech=AEX+DQB...):
        // sing-box 1.14 ждёт PEM-обёртку в массиве config.
        if (!trimmed.Contains("://", StringComparison.Ordinal)
            && TryDecodeRawBase64(trimmed, out var rawBytes)
            && rawBytes.Length >= 8)
        {
            var pem = $"-----BEGIN ECH CONFIGS-----\n{Convert.ToBase64String(rawBytes)}\n-----END ECH CONFIGS-----";
            ech["config"] = new JsonArray { pem };
        }

        return ech;
    }

    private static bool TryDecodeRawBase64(string value, out byte[] bytes)
    {
        bytes = [];
        if (value.Length < 12 || value.Any(char.IsWhiteSpace))
            return false;

        var normalized = value.Replace('-', '+').Replace('_', '/');
        int mod = normalized.Length % 4;
        if (mod == 1)
            return false;
        if (mod > 0)
            normalized += new string('=', 4 - mod);

        try
        {
            bytes = Convert.FromBase64String(normalized);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Приводит SHA-256 отпечаток сертификата/ключа к 32-байтному base64,
    /// который принимает поле <c>tls.certificate_public_key_sha256</c> в sing-box.
    /// Понимает 64-значный hex (в том числе с двоеточиями) и base64 (обычный и URL-safe).
    /// </summary>
    internal static string? NormalizeCertSha256Base64(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var text = raw.Trim();
        if (text.StartsWith("sha256/", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[7..].Trim();
        }

        // Вариант 1: 64-символьный hex (с возможными двоеточиями или дефисами).
        var hexCandidate = text.Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal);
        if (hexCandidate.Length == 64 && hexCandidate.All(Uri.IsHexDigit))
        {
            var hexBytes = Convert.FromHexString(hexCandidate);
            return Convert.ToBase64String(hexBytes);
        }

        // Вариант 2: base64 от ровно 32 байт.
        if (TryDecodeRawBase64(text, out var b64Bytes) && b64Bytes.Length == 32)
            return Convert.ToBase64String(b64Bytes);

        return null;
    }

    // Имена отпечатков, которые знает sing-box 1.14 (проверено `sing-box check`
    // 11.10), — с учётом регистра. Чужое имя он не пропускает, а валит весь
    // конфиг: «unknown uTLS fingerprint» — и ни одного сервера подписки.
    private static readonly HashSet<string> KnownFingerprints = new(StringComparer.Ordinal)
    {
        "chrome", "chrome_psk", "chrome_psk_shuffle", "chrome_padding_psk_shuffle",
        "chrome_pq", "chrome_pq_psk", "firefox", "edge", "safari", "360", "qq",
        "ios", "android", "random", "randomized",
    };

    /// <summary>
    /// Отпечатки uTLS в sing-box 1.14.6-extended-2.7.4, которые при
    /// <c>support_x25519mlkem768: true</c> стабильно кладут в ClientHello долю
    /// <c>X25519MLKEM768</c> перед <c>X25519</c> (замер 02.12).
    /// </summary>
    private static bool SupportsMlkemFingerprint(string? name) =>
        name is "firefox" or "safari"
            or "chrome" or "chrome_psk" or "chrome_psk_shuffle"
            or "chrome_padding_psk_shuffle" or "chrome_pq" or "chrome_pq_psk";

    /// <summary>
    /// Отпечаток из ссылки в имя sing-box; null — родной отпечаток, без uTLS.
    /// «unsafe» у Xray и значит «подделку выключить»; прочие чужие имена
    /// (опечатки, «randomizednoalpn» Xray) — так же, лучше родной, чем ни одного.
    /// </summary>
    internal static string? Fingerprint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string name = value.Trim().ToLowerInvariant();
        if (name == "randomizednoalpn")
            return "randomized";

        return KnownFingerprints.Contains(name) ? name : null;
    }

    private static JsonObject? BuildTransport(ProxyServer server)
    {
        switch (server.Transport.ToLowerInvariant())
        {
            case "ws":
            {
                var transport = new JsonObject { ["type"] = "ws" };
                var (path, earlyData) = WebSocketPath.Split(server.Path);

                if (!string.IsNullOrEmpty(path))
                    transport["path"] = path;

                if (earlyData > 0)
                {
                    transport["max_early_data"] = earlyData;
                    transport["early_data_header_name"] = WebSocketPath.EarlyDataHeader;
                }

                if (!string.IsNullOrEmpty(server.HostHeader))
                    transport["headers"] = new JsonObject { ["Host"] = server.HostHeader };

                return transport;
            }

            case "grpc":
                return new JsonObject
                {
                    ["type"] = "grpc",
                    ["service_name"] = server.ServiceName ?? string.Empty,
                };

            case "httpupgrade":
            {
                var transport = new JsonObject { ["type"] = "httpupgrade" };

                // Ранних данных у httpupgrade в sing-box нет — хвост «?ed=» только снять.
                if (WebSocketPath.Split(server.Path).Path is { Length: > 0 } path)
                    transport["path"] = path;

                if (!string.IsNullOrEmpty(server.HostHeader))
                    transport["host"] = server.HostHeader;

                return transport;
            }

            case "http":
            {
                var transport = new JsonObject { ["type"] = "http" };

                if (!string.IsNullOrEmpty(server.Path))
                    transport["path"] = server.Path;

                return transport;
            }

            case "xhttp":
            {
                var transport = new JsonObject { ["type"] = "xhttp" };

                if (!string.IsNullOrEmpty(server.Path))
                    transport["path"] = server.Path;

                if (!string.IsNullOrEmpty(server.HostHeader))
                    transport["host"] = server.HostHeader;

                // Настройки поставщика — набивка, мультиплексирование,
                // заголовки. Их сервер сверяет: чужая длина набивки означает
                // отказ на каждый запрос (замер 23.09, XhttpSettings).
                if (server.XhttpOptions is { } options
                    && JsonNode.Parse(options) is JsonObject extra)
                {
                    foreach (var (key, value) in extra)
                        transport[key] = value?.DeepClone();
                }

                // В Xray-core для REALITY без downloadSettings режим «auto» (и пустой)
                // автоматически сводится к «stream-one» (один двунаправленный поток H2).
                // В sing-box-extended 2.7.3/2.7.4 (transport/v2rayxhttp/client.go) этого
                // выбора нет — «auto» проваливается в «packet-up», где GET и POST берутся
                // из разных соединений xmux. На доменах с round-robin DNS (отчёт 27.11)
                // GET и POST уходили на разные IP бэкенда и падали по таймауту под нагрузкой
                // (локальный замер 27.11 против Xray: mode=auto 8/12 за 4043 мс, stream-one
                // 12/12 за 33 мс без ошибок). Явный режим ссылки не трогаем.
                bool realityAuto = server.Security.Equals("reality", StringComparison.OrdinalIgnoreCase)
                    && (server.XhttpMode is null or "auto")
                    && !transport.ContainsKey("download_settings")
                    && !transport.ContainsKey("download");

                if (realityAuto)
                    transport["mode"] = "stream-one";
                else if (server.XhttpMode is { } mode)
                    transport["mode"] = mode;

                // Набивка обязательна: без неё движок отказывается разбирать
                // конфиг со словами «x_padding_bytes cannot be disabled».
                // Когда поставщик своей не назвал — значение по умолчанию
                // из самого XHTTP; с сервером, настроенным иначе, оно
                // не договорится.
                if (!transport.ContainsKey("x_padding_bytes"))
                    transport["x_padding_bytes"] = "100-1000";

                return transport;
            }

            // Настройки уже в именах сборки и в её пределах — см. MkcpSettings.
            case "mkcp":
            {
                var transport = new JsonObject { ["type"] = "mkcp" };

                if (server.KcpOptions is { } options && JsonNode.Parse(options) is JsonObject kcp)
                {
                    foreach (var (key, value) in kcp)
                        transport[key] = value?.DeepClone();
                }

                return transport;
            }

            // tcp и udp транспортной секции не требуют, а незнакомое сюда не
            // доходит — такой сервер отсеян (ProxyServer.TransportProblem).
            default:
                return null;
        }
    }

    /// <summary>
    /// Не больше <see cref="SingBoxOptions.AutoPickPerEntry"/> серверов с одного входа
    /// в автоподборе — быстрейших по последнему замеру.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Общий замер движка бьёт по всем участникам группы разом. У Trust все
    /// 45 стран сидят на одном входе 131.123.25.7:443 с одним ключом, и в
    /// группе их было 16 — 16 соединений в один вход одной пачкой. 28.09 этот
    /// вход не принимал соединения: 763 таймаута в журнале движка за вечер.
    /// </para>
    /// <para>
    /// Happ с той же подпиской исполняет один выбранный конфиг, и его
    /// наблюдатель проверяет 2–4 сервера раз в минуту; остальные страны не
    /// проверяются вовсе, пока не нажать «Тест пинга». Здесь так же: страны
    /// сверх двух остаются выбираемыми руками (селектор их держит), но
    /// автоподбор их не гоняет. Вход — адрес и порт: всё, что на одном,
    /// для продавца одно и то же подключение.
    /// </para>
    /// </remarks>
    private static List<ProxyServer> CapPerEntry(
        IReadOnlyList<ProxyServer> servers,
        IReadOnlyDictionary<ProxyServer, string> tags,
        SingBoxOptions options)
    {
        if (options.AutoPickPerEntry <= 0)
            return [.. servers];

        string TagOf(ProxyServer s) => tags.TryGetValue(s, out var t) ? t : s.Tag;

        double Rank(ProxyServer s)
        {
            var tag = TagOf(s);
            return options.KnownLatency.TryGetValue(tag, out var ms)
                || options.KnownLatency.TryGetValue(s.Tag, out ms)
                ? ms
                : double.MaxValue;
        }

        bool IsFlaky(ProxyServer s) =>
            options.FlakyServerTags.Contains(TagOf(s)) || options.FlakyServerTags.Contains(s.Tag);

        // Мигающий не занимает место стабильного с того же входа (27.10).
        var keep = servers
            .GroupBy(s => $"{s.Host.Trim().ToLowerInvariant()}:{s.Port}")
            .SelectMany(g => g
                .OrderBy(s => IsFlaky(s) ? 1 : 0)
                .ThenBy(Rank)
                .Take(options.AutoPickPerEntry))
            .ToHashSet();

        // Порядок подписки сохраняется: по нему идут и замер, и показ.
        return servers.Where(keep.Contains).ToList();
    }

    /// <summary>Пулы, в которые ведёт хоть одно действующее правило «через VPN».</summary>
    /// <remarks>
    /// Группа пула без маршрутов — лишний автоподбор: движок мерил бы его
    /// серверы, а трафика через него нет. Цена пула — проверки (идеи №6),
    /// и платить её стоит только за пулы с маршрутами.
    /// </remarks>
    private static IReadOnlyList<ServerPool> PoolsInUse(RuleSet ruleSet, SingBoxOptions options)
    {
        if (options.Pools.Count == 0)
            return [];

        // В ProxyStrict маршрутные пулы не действуют, но пул локального прокси
        // по-прежнему работает (прокси — отдельный вход, не маршруты исключений).
        var servers = ruleSet.Operating == OperatingMode.ProxyStrict
            ? new[] { options.LocalProxyPort is not null ? options.LocalProxyServer : null }
            : ruleSet.Rules
                .Where(r => r.Enabled && !r.Off && r.Mode == RoutingMode.Proxy)
                .Select(r => r.Server)
                .Append(ruleSet.DefaultMode == RoutingMode.Proxy ? ruleSet.DefaultServer : null)
                .Append(options.LocalProxyPort is not null ? options.LocalProxyServer : null);

        var used = ServerPools.Referenced(servers, options.Pools);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return [.. options.Pools.Where(p => used.Contains(p.Id) && seenIds.Add(p.Id))];
    }

    /// <summary>Серверы пула, попавшие в конфиг, — в порядке подписки.</summary>
    private static List<ProxyServer> PoolMembers(
        ServerPool pool, IEnumerable<ProxyServer> servers, IReadOnlyDictionary<ProxyServer, string> tags)
    {
        var wanted = pool.Servers.ToHashSet(StringComparer.Ordinal);

        return servers.Where(s => wanted.Contains(s.Tag) || wanted.Contains(tags[s])).ToList();
    }

    /// <summary>
    /// Группы пула: свой автоподбор и своя группа выбора поверх него.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Устроено так же, как пул по умолчанию (<c>auto</c> над <c>auto-latency</c>):
    /// надзор ставит в группу выбора первый ответивший сервер пула, человек —
    /// закреплённый. Мёртвые по замерам — мимо автоподбора, но не до пустоты;
    /// «только зарубежные» пулу не указ: пул «Россия» заводят ради своих.
    /// </para>
    /// <para>
    /// В группе выбора есть и пул по умолчанию — туда надзор уводит маршруты
    /// молчащего пула (<see cref="AppSettings.DeadPoolToDefault"/>), — и прямой
    /// выход, как у <c>auto</c>. Ни одного сервера пула в конфиге нет (все
    /// пропали из подписок) — группы нет, и правила пула ведут в пул по
    /// умолчанию (<see cref="ResolveOutbound"/>).
    /// </para>
    /// </remarks>
    private static void AddPool(
        JsonArray outbounds,
        ServerPool pool,
        IReadOnlyList<ProxyServer> servers,
        IReadOnlyDictionary<ProxyServer, string> tags,
        SingBoxOptions options)
    {
        var members = PoolMembers(pool, servers, tags);

        if (members.Count == 0)
            return;

        var alive = members.Where(s => !options.DeadServerTags.Contains(tags[s])).ToList();
        var picked = CapPerEntry(alive.Count > 0 ? alive : members, tags, options);

        var latency = new JsonArray();
        foreach (var server in picked)
            latency.Add(tags[server]);

        outbounds.Add(LatencyGroup(ServerPools.LatencyTag(pool.Id), latency, options));

        var selector = new JsonArray { ServerPools.LatencyTag(pool.Id) };
        foreach (var server in members)
            selector.Add(tags[server]);

        selector.Add(options.SelectorTag);
        selector.Add("direct");

        var pinned = pool.Preferred is { } wanted
            ? members.Select(s => tags[s]).FirstOrDefault(t => t.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                ?? members.Where(s => s.Tag.Equals(wanted, StringComparison.OrdinalIgnoreCase)).Select(s => tags[s]).FirstOrDefault()
            : null;

        outbounds.Add(new JsonObject
        {
            ["type"] = "selector",
            ["tag"] = ServerPools.SelectorTag(pool.Id),
            ["outbounds"] = selector,
            ["default"] = pinned ?? ServerPools.LatencyTag(pool.Id),
        });
    }

    /// <summary>
    /// Группа выбора локального прокси (<see cref="SingBoxOptions.ProxyExitTag"/>):
    /// те же участники, что у группы-источника — пула прокси или пула по умолчанию, —
    /// без прямого выхода и без пула по умолчанию.
    /// </summary>
    private static JsonObject ProxyExit(
        IReadOnlyList<ProxyServer> servers,
        IReadOnlyDictionary<ProxyServer, string> tags,
        SingBoxOptions options,
        IReadOnlyList<ServerPool> pools,
        string? pinned)
    {
        var members = new JsonArray();
        string first;

        if (ServerPools.Find(pools, ServerPools.IdOf(options.LocalProxyServer)) is { } pool
            && PoolMembers(pool, servers, tags) is { Count: > 0 } inPool)
        {
            first = ServerPools.LatencyTag(pool.Id);
            members.Add(first);

            foreach (var server in inPool)
                members.Add(tags[server]);

            var wanted = pool.Preferred is { } p
                ? inPool.Select(s => tags[s]).FirstOrDefault(t => t.Equals(p, StringComparison.OrdinalIgnoreCase))
                    ?? inPool.Where(s => s.Tag.Equals(p, StringComparison.OrdinalIgnoreCase)).Select(s => tags[s]).FirstOrDefault()
                : null;

            return new JsonObject
            {
                ["type"] = "selector",
                ["tag"] = SingBoxOptions.ProxyExitTag,
                ["outbounds"] = members,
                ["default"] = wanted ?? first,
            };
        }

        first = LatencyTag;
        members.Add(first);

        foreach (var server in servers)
            members.Add(tags[server]);

        return new JsonObject
        {
            ["type"] = "selector",
            ["tag"] = SingBoxOptions.ProxyExitTag,
            ["outbounds"] = members,
            ["default"] = pinned ?? first,
        };
    }

    /// <summary>Группа автоподбора — общая (<see cref="LatencyTag"/>) и у каждого пула.</summary>
    private static JsonObject LatencyGroup(string tag, JsonArray members, SingBoxOptions options)
    {
        var group = new JsonObject
        {
            ["type"] = "urltest",
            ["tag"] = tag,
            ["outbounds"] = members,
            ["url"] = options.LatencyTestUrl,
            ["interval"] = options.LatencyTestInterval,
            ["tolerance"] = options.LatencyTolerance,
        };

        if (IdleTimeoutFor(options.LatencyTestInterval) is { } idle)
            group["idle_timeout"] = idle;

        return group;
    }

    /// <summary>
    /// <c>idle_timeout</c> группы автоподбора, когда интервал замера длиннее
    /// его значения по умолчанию; <c>null</c> — не писать, хватает умолчания.
    /// </summary>
    /// <remarks>
    /// sing-box требует, чтобы интервал не превышал <c>idle_timeout</c>
    /// (по умолчанию 30 минут), и проверяет это только при запуске службы:
    /// <c>sing-box check</c> такой конфиг пропускает. Пункт «раз в час» в
    /// «Проверке серверов» поэтому ронял движок на каждом запуске — «interval
    /// must be less or equal than idle_timeout», код 1 (обсуждение №29, 18.10).
    /// Замер 20.10 на 1.14.3-extended-2.7.3: 30m поднимается, 31m и 60m —
    /// FATAL, 60m с idle_timeout 60m поднимается. Ставится равным интервалу:
    /// группа, простаивающая дольше одного замера, засыпает, как и задумано.
    /// </remarks>
    internal static string? IdleTimeoutFor(string interval)
    {
        // Длительность Go: «5m», «1h30m», «90s». Не разобрали — не пишем.
        var text = interval.Trim();

        if (!System.Text.RegularExpressions.Regex.IsMatch(text, @"^(\d+(h|m|s))+$"))
            return null;

        var span = TimeSpan.Zero;

        foreach (System.Text.RegularExpressions.Match part in System.Text.RegularExpressions.Regex.Matches(text, @"(\d+)(h|m|s)"))
        {
            if (!int.TryParse(part.Groups[1].Value, out var count))
                return null;

            span += part.Groups[2].Value switch
            {
                "h" => TimeSpan.FromHours(count),
                "m" => TimeSpan.FromMinutes(count),
                _ => TimeSpan.FromSeconds(count),
            };
        }

        return span > DefaultIdleTimeout ? text : null;
    }

    /// <summary><c>idle_timeout</c> групп автоподбора у sing-box по умолчанию.</summary>
    private static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(30);

    /// <summary>Группа выбора пула, если она есть в конфиге; <c>null</c> — пула нет или он пуст.</summary>
    private static string? PoolOutbound(
        string? server, IReadOnlyDictionary<ProxyServer, string> tags, IReadOnlyList<ServerPool> activePools)
    {
        if (ServerPools.Find(activePools, ServerPools.IdOf(server)) is not { } pool)
            return null;

        return PoolMembers(pool, tags.Keys, tags).Count > 0 ? ServerPools.SelectorTag(pool.Id) : null;
    }

    private static JsonObject BuildRoute(
        RuleSet ruleSet,
        IReadOnlyDictionary<ProxyServer, string> tags,
        SingBoxOptions options,
        IReadOnlyList<ServerPool> activePools)
    {
        bool haveServers = tags.Count > 0;
        var rules = new JsonArray
        {
            // Определение протокола по содержимому — нужно, чтобы доменные
            // правила срабатывали и на соединениях без обращения к DNS.
            new JsonObject { ["action"] = "sniff" },
        };

        // Свои запросы dnscrypt-proxy — мимо всего, раньше перехвата DNS: при
        // полном перехвате они приходят в TUN, и hijack-dns отдал бы его бутстрап
        // резолверу движка, то есть ему же самому, а VPN-правила увели бы его
        // серверы в туннель.
        if (options.DnsCrypt)
        {
            rules.Add(new JsonObject
            {
                ["process_name"] = new JsonArray { NetZapret.Core.DnsCrypt.ProcessName + ".exe", NetZapret.Core.DnsCrypt.ProcessName },
                ["outbound"] = "direct",
            });
        }

        // Процессы транспортных модов (например, molt.exe) обязаны ходить мимо TUN
        // раньше hijack-dns, иначе их соединения к своему серверу зациклятся в туннеле.
        if (options.DirectProcessNames.Count > 0)
        {
            var procArray = new JsonArray();
            foreach (var proc in options.DirectProcessNames
                         .Where(p => !string.IsNullOrWhiteSpace(p))
                         .Select(p => p.Trim())
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                procArray.Add(proc);
            }

            if (procArray.Count > 0)
            {
                rules.Add(new JsonObject
                {
                    ["process_name"] = procArray,
                    ["outbound"] = "direct",
                });
            }
        }

        // Внешние IP/подсети транспортных модов также идут напрямую на случай,
        // если трафик всё же попал в sing-box (например, в режиме «Всё через VPN»).
        if (options.DirectBypassIps.Count > 0)
        {
            var bypassIps = new JsonArray();
            var seenIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in options.DirectBypassIps)
            {
                if (TryNormalizeBypassIp(raw, out var normalized, out bool isLoopback)
                    && !isLoopback
                    && (options.Ipv6 || !IsV6(normalized))
                    && seenIps.Add(normalized))
                {
                    bypassIps.Add(normalized);
                }
            }

            if (bypassIps.Count > 0)
            {
                rules.Add(new JsonObject
                {
                    ["ip_cidr"] = bypassIps,
                    ["outbound"] = "direct",
                });
            }
        }

        // Инфраструктурные домены транспортных модов (реле, брокеры) всегда идут
        // напрямую до пользовательских правил и ProxyStrict.
        var directBypassDomains = NormalizeDirectBypassDomains(options.DirectBypassDomains);
        if (directBypassDomains.Count > 0)
        {
            var domains = new JsonArray();
            foreach (var host in directBypassDomains)
                domains.Add(host);

            rules.Add(new JsonObject
            {
                ["domain"] = domains,
                ["outbound"] = "direct",
            });
        }

        rules.Add(new JsonObject { ["protocol"] = "dns", ["action"] = "hijack-dns" });

        // UDP к подставным адресам через WireGuard/AmneziaWG — с настоящим адресом
        // заранее. Такой выход гонит UDP пакетами, без соединения, и вход TUN
        // решает путь ещё на первом пакете (pre-match, sing-box route/route.go,
        // preMatchFlow): подставному адресу там нужен настоящий, и без действия
        // resolve раньше в правилах пакет отбрасывается — «a resolve action is
        // required before routing to outbound/wireguard». Обсуждение №55, 08.11:
        // 337 таких строк в журнале AmneziaWG — время (time.cloudflare.com), STUN
        // звонков, всё UDP по имени через VPN. TCP идёт обычным путём, его выход
        // разрешает имя сам, — сайты открывались. Только UDP и только при таком
        // выходе: прочим конфиг не меняется, а прокси уровня VLESS имя передают
        // серверу и в настоящем адресе не нуждаются. Разрешает тем же резолвером,
        // что и TCP у такого выхода (правила DNS, подставные пропускаются, затем
        // remote). Вживую в TUN не проверено — нужны права администратора;
        // через socks тот же UDP по имени проходит и без правила (опыт 08.11).
        if (tags.Keys.Any(s => s.IsEndpoint))
        {
            rules.Add(new JsonObject
            {
                ["network"] = "udp",
                ["action"] = "resolve",
                ["strategy"] = options.Ipv6 ? "prefer_ipv4" : "ipv4_only",
            });
        }

        foreach (var node in BuildDohRejects(options))
            rules.Add(node);

        // Вход проверки — всегда в туннель, мимо правил. Без этого запрос
        // сторожа к api.ipify.org шёл по общим правилам, то есть в выборочном
        // режиме напрямую: замер 28.09 — через health-in пришёл домашний
        // адрес, тот же, что без прокси. «Проверка прохода трафика» проверяла
        // домашнюю сеть, а не туннель.
        if (options.HealthInbound && haveServers)
        {
            rules.Add(new JsonObject
            {
                ["inbound"] = new JsonArray { "health-in" },
                ["outbound"] = options.SelectorTag,
            });
        }

        rules.Add(new JsonObject { ["ip_is_private"] = true, ["outbound"] = "direct" });

        // Прокси Telegram (tg-ws-proxy.exe) ходит к DC Telegram и доменам Cloudflare
        // мимо туннеля (через десинк). Ставим сразу после ip_is_private (до local-proxy),
        // чтобы хуки вроде AdBlock BlockInRoute не перекрывали tg-ws-proxy и при включённом local-proxy.
        if (options.TelegramProxy && ruleSet.Operating != OperatingMode.ProxyStrict)
        {
            rules.Add(new JsonObject
            {
                ["process_name"] = new JsonArray { "tg-ws-proxy.exe", "tg-ws-proxy" },
                ["outbound"] = "direct",
            });
        }

        // Локальный прокси — в туннель мимо правил маршрутов, но после домашней
        // сети строкой выше: роутер и сетевой диск через прокси открываются как
        // есть. Без серверов — отказ, а не правила: прокси прописывают ради VPN,
        // и молча отдать программе домашний адрес хуже, чем не соединить.
        if (options.LocalProxyPort is not null)
        {
            rules.Add(haveServers
                ? new JsonObject
                {
                    ["inbound"] = new JsonArray { SingBoxOptions.LocalProxyTag },
                    ["outbound"] = SingBoxOptions.ProxyExitTag,
                }
                : new JsonObject
                {
                    ["inbound"] = new JsonArray { SingBoxOptions.LocalProxyTag },
                    ["action"] = "reject",
                });
        }

        // В режиме «всё через VPN» правила не отбрасываются целиком, как было
        // раньше: исключения на прямой проход обязаны пережить его. Российские
        // сервисы через зарубежный адрес не работают вовсе — банки и госуслуги
        // потребуют подтверждений, часть откажет наотрез, — и «всё через VPN»
        // без этой оговорки означает «интернет наполовину сломан».
        // Остальные правила при этом действительно лишние: всё, что не выведено
        // явно, и так уходит в туннель по final.
        var final = ResolveFinal(ruleSet, tags, options, haveServers, activePools);

        IReadOnlyList<RoutingRule> applicable = ruleSet.Operating switch
        {
            // Большой перечень (реестр блокировок, ServicePart.Bulk, 15.10),
            // ведущий туда же, куда final, — мимо: в «Гибриде» десинк и
            // «напрямую» для sing-box одно и то же, и 117 тысяч имён в конфиге
            // ничего бы не решили. До маршрута этих правил не было вовсе, так
            // что поведение движка то же. Отправленный через VPN — пишется.
            OperatingMode.Selective => ruleSet.Rules
                .Where(r => r.Enabled && !r.Off
                    && !(Core.Services.ServiceCatalog.IsBulk(r.Value)
                        && ResolveOutbound(r.Mode, r.Server, tags, options, haveServers, activePools) == final))
                .ToList(),

            OperatingMode.ProxyAll => ForProxyAll(
                ruleSet.Rules,
                r => r.Mode == RoutingMode.Proxy
                    && ResolveOutbound(r.Mode, r.Server, tags, options, haveServers, activePools) != final),

            // ProxyStrict — «без исключений» буквально: ни одного правила,
            // включая прямые. Российские сервисы при этом сломаются, и это
            // осознанный выбор режима, а не недосмотр.
            _ => Array.Empty<RoutingRule>(),
        };

        // Программы, выведенные из VPN (единое правило «Напрямую», а в «Гибриде» — и «Десинк»,
        // плюс устаревшее TunnelBypassPrograms): ставятся единым регистронезависимым правилом
        // process_path_regex → direct ДО PinnedProxyAddresses, чтобы и прибитые в hosts домены,
        // и общие VPN-правила не уводили программу в VPN. Побеждает первое правило для процесса:
        // если выше встретилось «Через VPN», ранний bypass на этот процесс не ставится.
        // В ProxyStrict applicable пуст — правило не пишется, как и прочие исключения.
        var earlyBypassRegexes = new JsonArray();
        var earlyBypassRules = new HashSet<RoutingRule>();
        var seenProcessDecision = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blockedBypassFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in applicable)
        {
            if (rule.Match != MatchKind.Process || string.IsNullOrWhiteSpace(rule.Value))
                continue;

            var key = rule.Value.Trim().Trim('"');
            // Приводим '\' к '/', чтобы Windows-пути процессов (C:\Games\game.exe) выделяли имя файла и на Linux.
            var fileName = Path.GetFileName(key.Replace('\\', '/'));
            if (!seenProcessDecision.Add(key))
                continue;

            bool goesDirectInSingBox = rule.Mode == RoutingMode.Direct
                || (ruleSet.Operating == OperatingMode.Selective && rule.Mode == RoutingMode.Desync);

            if (!goesDirectInSingBox)
            {
                if (!string.IsNullOrEmpty(fileName))
                    blockedBypassFileNames.Add(fileName);
                continue;
            }

            // Если выше было правило proxy на тот же исполняемый файл (например, по полному пути),
            // не поднимаем direct-правило в earlyBypassRegexes: оно останется в общей очереди ниже.
            if (!string.IsNullOrEmpty(fileName) && blockedBypassFileNames.Contains(fileName))
                continue;

            var regex = ProcessPathRegex(key);
            if (!string.IsNullOrEmpty(regex))
            {
                earlyBypassRules.Add(rule);
                earlyBypassRegexes.Add(regex);
            }
        }

        if (earlyBypassRegexes.Count > 0)
        {
            rules.Add(new JsonObject
            {
                ["process_path_regex"] = earlyBypassRegexes,
                ["outbound"] = "direct",
            });
        }

        // В режиме полного перехвата («Всё через VPN») панели подписок, не
        // отправленные в VPN явно, должны идти напрямую — раньше applicable,
        // иначе преобразованное ForProxyAll правило десинка (например, .ru из реестра)
        // перехватит TCP-соединение панели обратно в мёртвый VPN, хотя DNS пошёл напрямую.
        if (options.Scope != TunnelScope.ProxyOnly && ruleSet.Operating != OperatingMode.ProxyStrict && haveServers)
        {
            var directPanels = DirectPanelHosts(options.PanelHosts, ruleSet);

            if (directPanels.Count > 0)
            {
                var domains = new JsonArray();
                foreach (var host in directPanels)
                    domains.Add(host);

                rules.Add(new JsonObject
                {
                    ["domain"] = domains,
                    ["outbound"] = "direct",
                });
            }
        }

        // Раньше пользовательских правил: адрес прибит в hosts именно потому,
        // что домен иначе не разрешается, и общее правило по подсети не должно
        // перехватить его первым. При заданных именах группируем их по итоговому
        // выходу (серверу или пулу), чтобы прибитый домен не переезжал на auto.
        if (options.PinnedProxyAddresses.Count > 0 && ruleSet.Operating != OperatingMode.Off)
        {
            var pinned = new JsonArray();
            foreach (var cidr in options.PinnedProxyAddresses
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(Prefix)
                .Where(c => c.Length > 0 && (options.Ipv6 || !IsV6(c)))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                pinned.Add(cidr);
            }

            if (pinned.Count > 0)
            {
                var defaultOutbound = haveServers ? options.SelectorTag : "direct";

                // В ProxyStrict маршрутные правила и пулы маршрутов не действуют:
                // иначе PinnedProxyNames сослался бы на невыпущенный тег пула.
                if (options.PinnedProxyNames.Count == 0 || ruleSet.Operating == OperatingMode.ProxyStrict)
                {
                    rules.Add(new JsonObject { ["ip_cidr"] = pinned, ["outbound"] = defaultOutbound });
                }
                else
                {
                    var activeDomainRules = ruleSet.Rules
                        .Where(r => r.Enabled && !r.Off && r.Match is MatchKind.Domain or MatchKind.HostList)
                        .ToArray();

                    var byOutbound = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                    var outboundOrder = new List<string>();
                    var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var rawName in options.PinnedProxyNames)
                    {
                        var name = rawName.Trim().TrimEnd('.').ToLowerInvariant();
                        if (name.Length == 0 || !seenNames.Add(name))
                            continue;

                        var matched = activeDomainRules.FirstOrDefault(r => PanelRuleMatches(r, name));
                        var outbound = matched is { Mode: RoutingMode.Proxy }
                            ? ResolveOutbound(matched.Mode, matched.Server, tags, options, haveServers, activePools)
                            : defaultOutbound;

                        if (!byOutbound.TryGetValue(outbound, out var list))
                        {
                            list = [];
                            byOutbound[outbound] = list;
                            outboundOrder.Add(outbound);
                        }

                        list.Add(name);
                    }

                    foreach (var outbound in outboundOrder)
                    {
                        // «И адрес, и имя» — логическим правилом. В простом правиле
                        // sing-box складывает ip_cidr и domain через «или», и оно
                        // забрало бы и адрес целиком, и имя на любом адресе.
                        var cidrCopy = new JsonArray();
                        foreach (var item in pinned)
                            cidrCopy.Add(item!.GetValue<string>());

                        var names = new JsonArray();
                        foreach (var name in byOutbound[outbound])
                            names.Add(name);

                        rules.Add(new JsonObject
                        {
                            ["type"] = "logical",
                            ["mode"] = "and",
                            ["rules"] = new JsonArray
                            {
                                new JsonObject { ["ip_cidr"] = cidrCopy },
                                new JsonObject { ["domain"] = names },
                            },
                            ["outbound"] = outbound,
                        });
                    }
                }
            }
        }

        foreach (var rule in applicable)
        {
            if (earlyBypassRules.Contains(rule))
                continue;

            var node = BuildRule(rule, tags, options, haveServers, activePools);
            if (node is not null)
                rules.Add(node);
        }

        var localPrimaryAddress = options.EffectiveDirectDnsAddress;
        if (options.IsLocalDnsUpstream && string.Equals(localPrimaryAddress, "localhost", StringComparison.OrdinalIgnoreCase))
            localPrimaryAddress = "127.0.0.1";
        bool localPrimaryNeedsResolve = options.IsLocalDnsUpstream && !IPAddress.TryParse(localPrimaryAddress, out _);

        var route = new JsonObject
        {
            ["rules"] = rules,
            ["final"] = final,
            ["auto_detect_interface"] = true,

            // Обязателен начиная с sing-box 1.12: без него запуск падает.
            //
            // Когда remote ходит через туннель, разрешать по нему имена самих
            // серверов подписки нельзя — они нужны, чтобы туннель поднялся.
            // Для этого и заведён bootstrap.
            ["default_domain_resolver"] = new JsonObject
            {
                ["server"] = !options.RouterDns
                    && (localPrimaryNeedsResolve
                        || (!options.IsLocalDnsUpstream
                            && (((options.DnsThroughTunnel || options.DnsViaAuto || options.DnsMode is Core.DnsMode.Split or Core.DnsMode.Tunnel) && haveServers)
                                || !IPAddress.TryParse(options.EffectiveDirectDnsAddress, out _)
                                || (options.IsSplitDns(haveServers) && !IPAddress.TryParse(options.EffectiveTunnelDnsAddress, out _)))))
                    ? BootstrapTag
                    : "remote",

                // Сперва IPv4, IPv6 — запасным; при выключенном IPv6 на TUN — строго ipv4_only.
                // Журнал владельца 25.09: сотни «dial tcp [2001:4860:…]:443: unreachable network»
                // за 1 мс на машине без IPv6.
                ["strategy"] = options.Ipv6 ? "prefer_ipv4" : "ipv4_only",
            },
        };

        if (options.DefaultMark != 0)
            route["default_mark"] = options.DefaultMark;

        return route;
    }

    /// <summary>
    /// Закрывает DNS over HTTPS к системным резолверам, чтобы Windows
    /// вернулась на обычный UDP, который мы умеем перехватывать.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Без этого вся схема выборочного перехвата рушится в первом звене.
    /// Windows 11 включает DoH сама: запрос уходит по TCP/443 на dns.google,
    /// правило <c>hijack-dns</c> его не видит (оно ловит DNS на UDP/53),
    /// домен резолвится в настоящий адрес, fakeip не выдаётся, и трафик,
    /// который должен был уйти в туннель, идёт напрямую под блокировку.
    /// </para>
    /// <para>
    /// Отказ безопасен, потому что в системе стоит <c>DohFlags = 6</c> —
    /// DoH с разрешённым откатом на открытый UDP. Получив RST, резолвер
    /// переспрашивает по 53 порту, и запрос попадает к нам. Приватность
    /// при этом не страдает: наружу запрос всё равно уходит по DoH, только
    /// его делает sing-box, а не сама Windows.
    /// </para>
    /// <para>
    /// Правило ограничено входящим <c>tun-in</c> намеренно. Наш собственный
    /// DNS-сервер — тоже DoH и нередко на том же адресе; без этой оговорки отказ
    /// накрыл бы его самого, и резолвить стало бы нечем.
    /// </para>
    /// </remarks>
    private static IEnumerable<JsonObject> BuildDohRejects(SingBoxOptions options)
    {
        // Вне выборочного режима резолверы в туннель не заводятся,
        // и перехватывать нечего.
        if (options.Scope != TunnelScope.ProxyOnly || options.DnsServerAddresses.Count == 0)
            yield break;

        // Домашние и частные адреса (роутер 192.168.1.1, локальный AdGuard Home
        // 192.168.43.42, link-local / site-local IPv6) не отклоняются: Windows
        // сама не поднимает их до DoH, а reject по порту 443 раньше ip_is_private
        // ломал HTTPS-доступ к веб-панели роутера и локального DNS (issue #73).
        // В route_address они остаются, поэтому UDP/53 по-прежнему идёт в hijack-dns.
        var addresses = new JsonArray();
        foreach (var address in options.DnsServerAddresses)
        {
            if (IsLocalResolver(address))
                continue;

            if (!options.Ipv6 && address.Contains(':'))
                continue;

            addresses.Add(Prefix(address));
        }

        if (addresses.Count == 0)
            yield break;

        // Адрес DoH/DoT-эндпоинта совпадает с адресом обычного резолвера:
        // Windows поднимает 8.8.8.8 до https://dns.google/dns-query (443),
        // а DoT/DoQ-клиенты стучатся туда же на 853 (замер 26.11: 853 оставался открыт).
        yield return new JsonObject
        {
            ["inbound"] = new JsonArray { "tun-in" },
            ["ip_cidr"] = addresses,
            ["port"] = new JsonArray { 443, 853 },
            ["action"] = "reject",
        };
    }

    private static bool IsLocalResolver(string cidrOrAddress)
    {
        int slash = cidrOrAddress.IndexOf('/');
        var host = (slash >= 0 ? cidrOrAddress[..slash] : cidrOrAddress).Trim();
        return IPAddress.TryParse(host, out var ip) && LocalNetworks.IsLocal(ip);
    }

    /// <summary>
    /// Строит регистронезависимое регулярное выражение <c>process_path_regex</c> для Windows (синтаксис Go RE2).
    /// </summary>
    /// <remarks>
    /// Замер 17.12 на <c>sing-box 1.14.9-extended-2.7.5</c>: поле <c>process_name</c> на Windows
    /// регистрозависимо (<c>Curl.exe</c> не совпадает с <c>curl.exe</c>), а <c>process_path_regex</c>
    /// с флагом <c>(?i)</c> стабильно совпадает независимо от регистра имени и пути.
    /// Экранируются только 14 метасимволов Go RE2 (без экранирования пробелов, которое делает <c>Regex.Escape</c>).
    /// </remarks>
    internal static string ProcessPathRegex(string value)
    {
        var trimmed = value.Trim().Trim('"');
        if (trimmed.Length == 0)
            return string.Empty;

        bool isPath = trimmed.Contains('\\') || trimmed.Contains('/');
        if (!isPath)
            return "(?i)(^|[/\\\\])" + EscapeGoRegex(trimmed) + "$";

        var parts = trimmed.Split(['\\', '/']);
        return "(?i)^" + string.Join("[/\\\\]", parts.Select(EscapeGoRegex)) + "$";
    }

    private static string EscapeGoRegex(string text)
    {
        var sb = new StringBuilder(text.Length + 8);
        foreach (char c in text)
        {
            if (c is '\\' or '.' or '+' or '*' or '?' or '(' or ')' or '|' or '[' or ']' or '{' or '}' or '^' or '$')
                sb.Append('\\');
            sb.Append(c);
        }

        return sb.ToString();
    }

    private static JsonObject? BuildRule(
        RoutingRule rule,
        IReadOnlyDictionary<ProxyServer, string> tags,
        SingBoxOptions options,
        bool haveServers,
        IReadOnlyList<ServerPool> activePools)
    {
        var outbound = ResolveOutbound(rule.Mode, rule.Server, tags, options, haveServers, activePools);
        var node = new JsonObject();

        switch (rule.Match)
        {
            case MatchKind.Process:
            {
                var regex = ProcessPathRegex(rule.Value);
                if (string.IsNullOrEmpty(regex))
                    return null;

                node["process_path_regex"] = new JsonArray { regex };
                break;
            }

            case MatchKind.Domain:
            {
                if (!TryNormalizeDomainPattern(rule.Value, out var normalizedValue, out var name, out var suffix, out var glob))
                    return null;

                if (glob)
                {
                    node["domain_regex"] = new JsonArray { GlobToRegex(normalizedValue) };
                }
                else if (suffix)
                {
                    // domain_suffix в sing-box покрывает и сам домен, что совпадает
                    // с семантикой маски "*.example.com" в правилах NetZapret.
                    node["domain_suffix"] = new JsonArray { name };
                }
                else
                {
                    node["domain"] = new JsonArray { name };
                }

                break;
            }

            case MatchKind.HostList:
            {
                // Непрогруженный список означает, что файл не нашёлся.
                // Правило без доменов совпало бы со всем подряд, поэтому
                // выбрасываем его целиком — о пропаже уже сказал разворот.
                if (rule.HostListDomains.Count == 0 && rule.HostListCidrs.Count == 0)
                    return null;

                if (rule.HostListDomains.Count > 0)
                {
                    var suffixes = new JsonArray();
                    var regexes = new JsonArray();

                    foreach (var domain in rule.HostListDomains)
                    {
                        // Записи в списках Zapret — это зоны: там пишут
                        // discord.media, подразумевая и russia1234.discord.media.
                        // Подстановки * / ? внутри имени sing-box в domain_suffix не понимает —
                        // переносим их в domain_regex.
                        var trimmed = domain.Trim().TrimEnd('.');
                        var stripped = trimmed.StartsWith("*.", StringComparison.Ordinal) ? trimmed[2..]
                            : trimmed.StartsWith('.') ? trimmed[1..]
                            : trimmed;
                        if (stripped.Length == 0)
                            continue;

                        if (stripped.IndexOfAny(['*', '?']) >= 0)
                            regexes.Add(GlobToRegex(trimmed));
                        else
                            suffixes.Add(stripped);
                    }

                    if (suffixes.Count > 0)
                        node["domain_suffix"] = suffixes;

                    if (regexes.Count > 0)
                        node["domain_regex"] = regexes;
                }

                // Адреса своего списка — в том же правиле: у sing-box имена
                // и ip_cidr одного правила складываются через «или».
                if (rule.HostListCidrs.Count > 0)
                {
                    var cidrs = new JsonArray();

                    foreach (var cidr in rule.HostListCidrs)
                    {
                        var pref = Prefix(cidr);
                        if (pref.Length > 0)
                            cidrs.Add(pref);
                    }

                    if (cidrs.Count > 0)
                        node["ip_cidr"] = cidrs;
                }

                if (node.Count == 0)
                    return null;

                break;
            }

            case MatchKind.Ip:
            {
                var pref = Prefix(rule.Value);
                if (pref.Length == 0)
                    return null;

                node["ip_cidr"] = new JsonArray { pref };
                break;
            }

            case MatchKind.IpSet:
            {
                // Непрогруженный список означает, что файл не нашёлся.
                // Правило без адресов совпало бы с чем попало, поэтому
                // безопаснее его не выпускать вовсе.
                if (rule.IpSetCidrs.Count == 0)
                    return null;

                var cidrs = new JsonArray();
                foreach (var cidr in rule.IpSetCidrs)
                {
                    var pref = Prefix(cidr);
                    if (pref.Length > 0)
                        cidrs.Add(pref);
                }

                if (cidrs.Count == 0)
                    return null;

                node["ip_cidr"] = cidrs;
                break;
            }

            default:
                return null;
        }

        node["outbound"] = outbound;
        return node;
    }

    /// <summary>
    /// Правила «всё через VPN»: «напрямую» — все, правила со своим выходом/пулом — все,
    /// прочие по именам — только те имена, которые ниже перекрыло бы какое-нибудь «напрямую».
    /// </summary>
    /// <remarks>
    /// <para>
    /// Прочие правила здесь прежде отбрасывались целиком как лишние: final
    /// и так туннель. Это верно, пока ниже нет «напрямую» на те же имена.
    /// С российскими зонами (RuZones, нижний слой, 15.10) оно есть всегда:
    /// реестр блокировок «десинк» (в «Туннеле» значит VPN) выброшенным
    /// отдал бы свои 37 тысяч российских имён правилу «.ru — напрямую»,
    /// и заблокированные сайты пошли бы мимо туннеля. То же со своим «через
    /// VPN» над заводским «напрямую» — оно проигрывало и до зон.
    /// </para>
    /// <para>
    /// Оставляется не правило целиком, а имена, которые иначе ушли бы
    /// напрямую: ниже есть «напрямую», покрывающее имя (zone «ru» над
    /// amdm.ru), либо лежащее внутри его зоны (avito.ru под «*.ru»). Так
    /// реестр приходит в конфиг 37 тысячами российских имён, а не 117-ю.
    /// Правила с отдельным сервером или пулом (отличным от final) сохраняются
    /// целиком любого типа (домен, список, IP, подсеть, процесс).
    /// </para>
    /// </remarks>
    private static List<RoutingRule> ForProxyAll(
        IReadOnlyList<RoutingRule> rules,
        Func<RoutingRule, bool>? keepDistinctExit = null)
    {
        // Последнее правило ниже, с которым вышестоящие правила по умолчанию не должны
        // сливаться в final: либо «напрямую», либо правило с отдельным выходом/пулом/DNS.
        var coversLast = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var insideLast = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int lastDirectDomain = -1;
        int lastDirectGlobDomain = -1;
        int lastDirectIp = -1;
        int lastDirectAny = -1;

        for (int i = 0; i < rules.Count; i++)
        {
            if (!rules[i].Enabled || rules[i].Off)
                continue;

            bool lowersDiffer = rules[i].Mode == RoutingMode.Direct
                || (keepDistinctExit is not null && keepDistinctExit(rules[i]));
            if (!lowersDiffer)
                continue;

            lastDirectAny = i;

            if (rules[i].Match is MatchKind.Ip or MatchKind.IpSet
                || (rules[i].Match == MatchKind.HostList && rules[i].HostListCidrs.Count > 0))
            {
                lastDirectIp = i;
            }

            if (rules[i].Match is MatchKind.Domain or MatchKind.HostList)
            {
                lastDirectDomain = i;

                if (HasInteriorGlob(rules[i]))
                    lastDirectGlobDomain = i;
            }

            foreach (var zone in NameZones(rules[i]))
            {
                coversLast[zone] = i;

                for (int dot = zone.IndexOf('.'); dot >= 0; dot = zone.IndexOf('.', dot + 1))
                    insideLast[zone[(dot + 1)..]] = i;
            }
        }

        bool DirectBelow(string zone, int at)
        {
            if (lastDirectGlobDomain > at)
                return true;

            if (coversLast.TryGetValue(zone, out var same) && same > at)
                return true;

            if (insideLast.TryGetValue(zone, out var inner) && inner > at)
                return true;

            for (int dot = zone.IndexOf('.'); dot >= 0; dot = zone.IndexOf('.', dot + 1))
            {
                if (coversLast.TryGetValue(zone[(dot + 1)..], out var outer) && outer > at)
                    return true;
            }

            return false;
        }

        var applicable = new List<RoutingRule>();

        for (int i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];

            if (!rule.Enabled || rule.Off)
                continue;

            if (rule.Mode == RoutingMode.Direct)
            {
                applicable.Add(rule);
                continue;
            }

            if (keepDistinctExit is not null && keepDistinctExit(rule))
            {
                if (rule.Mode == RoutingMode.Desync)
                {
                    var converted = new RoutingRule
                    {
                        Match = rule.Match,
                        Value = rule.Value,
                        Mode = RoutingMode.Proxy,
                        Server = rule.Server,
                        Dns = rule.Dns,
                        Source = rule.Source,
                        Ordinal = rule.Ordinal,
                    };

                    if (rule.Match == MatchKind.HostList)
                    {
                        if (rule.HostListDomains.Count > 0)
                            converted.LoadHostList(rule.HostListDomains);
                        if (rule.HostListCidrs.Count > 0)
                            converted.LoadHostListAddresses(rule.HostListCidrs);
                    }
                    else if (rule.Match == MatchKind.IpSet && rule.IpSetCidrs.Count > 0)
                    {
                        converted.LoadIpSet(rule.IpSetCidrs);
                    }

                    applicable.Add(converted);
                }
                else
                {
                    applicable.Add(rule);
                }

                continue;
            }

            if (rule.Match is MatchKind.Ip or MatchKind.IpSet)
            {
                // Правила по адресам выше «российских сетей → напрямую» (ipset-ru)
                // нельзя отбрасывать, иначе ipset-ru перехватит их в direct.
                if (lastDirectIp <= i)
                    continue;

                if (rule.Mode == RoutingMode.Proxy)
                {
                    applicable.Add(rule);
                }
                else
                {
                    var converted = new RoutingRule
                    {
                        Match = rule.Match,
                        Value = rule.Value,
                        Mode = RoutingMode.Proxy,
                        Server = rule.Server,
                        Dns = rule.Dns,
                        Source = rule.Source,
                        Ordinal = rule.Ordinal,
                    };

                    if (rule.Match == MatchKind.IpSet && rule.IpSetCidrs.Count > 0)
                        converted.LoadIpSet(rule.IpSetCidrs);

                    applicable.Add(converted);
                }

                continue;
            }

            if (rule.Match == MatchKind.Domain)
            {
                var trimmed = rule.Value.Trim().TrimStart('*', '.');
                bool interiorGlob = trimmed.IndexOfAny(['*', '?']) >= 0;

                if (interiorGlob)
                {
                    if (lastDirectDomain <= i)
                        continue;
                }
                else if (!NameZones(rule).Any(zone => DirectBelow(zone, i)))
                {
                    continue;
                }

                // Сохраняем MatchKind.Domain как есть (точное имя не расширяется до domain_suffix).
                applicable.Add(rule.Mode == RoutingMode.Proxy
                    ? rule
                    : new RoutingRule
                    {
                        Match = MatchKind.Domain,
                        Value = rule.Value,
                        Mode = RoutingMode.Proxy,
                        Server = rule.Server,
                        Dns = rule.Dns,
                        Source = rule.Source,
                        Ordinal = rule.Ordinal,
                    });
                continue;
            }

            if (rule.Match == MatchKind.Process)
            {
                // Правило по процессу («через VPN» или «десинк», который в ProxyAll означает VPN)
                // выше прямых исключений или правил с другим выходом должно перебивать их, как в RuleEngine.
                if (lastDirectAny > i && rule.Mode is RoutingMode.Proxy or RoutingMode.Desync)
                {
                    applicable.Add(rule.Mode == RoutingMode.Proxy
                        ? rule
                        : new RoutingRule
                        {
                            Match = MatchKind.Process,
                            Value = rule.Value,
                            Mode = RoutingMode.Proxy,
                            Server = rule.Server,
                            Dns = rule.Dns,
                            Source = rule.Source,
                            Ordinal = rule.Ordinal,
                        });
                }

                continue;
            }

            if (rule.Match != MatchKind.HostList)
                continue;

            var kept = NameZones(rule).Where(zone => DirectBelow(zone, i)).ToList();

            if (lastDirectDomain > i)
            {
                foreach (var entry in rule.HostListDomains)
                {
                    var trimmed = entry.Trim().TrimStart('*', '.');
                    if (trimmed.Length > 0 && trimmed.IndexOfAny(['*', '?']) >= 0)
                        kept.Add(entry.Trim());
                }
            }

            bool keepCidrs = rule.HostListCidrs.Count > 0 && lastDirectIp > i;

            if (kept.Count == 0 && !keepCidrs)
                continue;

            // Десинка в этом режиме нет — «десинк» здесь значит туннель
            // (EngineChoice.Effective), как и всё невыведенное.
            var narrowed = new RoutingRule
            {
                Match = MatchKind.HostList,
                Value = rule.Value,
                Mode = RoutingMode.Proxy,
                Server = rule.Server,
                Dns = rule.Dns,
                Source = rule.Source,
                Ordinal = rule.Ordinal,
            };

            if (kept.Count > 0)
                narrowed.LoadHostList(kept);

            if (keepCidrs)
                narrowed.LoadHostListAddresses(rule.HostListCidrs);

            applicable.Add(narrowed);
        }

        return applicable;
    }

    private static bool HasInteriorGlob(RoutingRule rule)
    {
        IEnumerable<string> raw = rule.Match switch
        {
            MatchKind.Domain => [rule.Value],
            MatchKind.HostList => rule.HostListDomains,
            _ => [],
        };

        foreach (var value in raw)
        {
            var trimmed = value.Trim().TrimEnd('.').TrimStart('*', '.');
            if (trimmed.Length > 0 && trimmed.IndexOfAny(['*', '?']) >= 0)
                return true;
        }

        return false;
    }

    /// <summary>Зоны правила по имени, без «*.»; с подстановкой внутри — мимо.</summary>
    private static IEnumerable<string> NameZones(RoutingRule rule)
    {
        IEnumerable<string> raw = rule.Match switch
        {
            MatchKind.Domain => [rule.Value],
            MatchKind.HostList => rule.HostListDomains,
            _ => [],
        };

        foreach (var value in raw)
        {
            var zone = value.Trim().TrimEnd('.').TrimStart('*', '.');

            if (zone.Length > 0 && zone.IndexOfAny(['*', '?']) < 0)
                yield return zone;
        }
    }

    private static string ResolveFinal(
        RuleSet ruleSet,
        IReadOnlyDictionary<ProxyServer, string> tags,
        SingBoxOptions options,
        bool haveServers,
        IReadOnlyList<ServerPool> activePools) =>
        ruleSet.Operating switch
        {
            // Десинк туннеля не касается вовсе, так что для sing-box этот
            // режим неотличим от выключенного.
            OperatingMode.Off or OperatingMode.DesyncOnly => "direct",
            OperatingMode.ProxyAll or OperatingMode.ProxyStrict =>
                haveServers ? options.SelectorTag : "direct",
            // Сервер умолчания тегом движку не передавался и прежде (null вместо
            // тегов) — так и осталось; пул умолчания — передаётся.
            _ => ruleSet.DefaultMode == RoutingMode.Proxy && haveServers
                && PoolOutbound(ruleSet.DefaultServer, tags, activePools) is { } pool
                    ? pool
                    : ResolveOutbound(ruleSet.DefaultMode, ruleSet.DefaultServer, null, options, haveServers, activePools),
        };

    private static string ResolveOutbound(
        RoutingMode mode,
        string? server,
        IReadOnlyDictionary<ProxyServer, string>? tags,
        SingBoxOptions options,
        bool haveServers,
        IReadOnlyList<ServerPool> activePools)
    {
        if (mode != RoutingMode.Proxy)
            return "direct";

        // Если серверов нет вовсе, прокси-правило превращается в direct:
        // ссылка на несуществующий outbound не даст конфигу даже запуститься.
        if (!haveServers)
            return "direct";

        if (string.IsNullOrWhiteSpace(server) || server.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return options.SelectorTag;

        // Пул: его группа, если она в конфиге; пропавший или опустевший —
        // пул по умолчанию, как и неизвестный сервер ниже.
        if (ServerPools.IdOf(server) is not null)
            return tags is not null && PoolOutbound(server, tags, activePools) is { } pool ? pool : options.SelectorTag;

        if (tags is not null)
        {
            foreach (var (candidate, tag) in tags)
            {
                if (tag.Equals(server, StringComparison.OrdinalIgnoreCase)
                    || candidate.Tag.Equals(server, StringComparison.OrdinalIgnoreCase))
                {
                    return tag;
                }
            }
        }

        // Имя сервера из конфига не нашлось среди подписки — безопаснее отдать
        // селектор, чем сослаться на отсутствующий тег.
        return options.SelectorTag;
    }

    private static string GlobToRegex(string glob)
    {
        // Доменные имена регистронезависимы (RFC 1035), а RE2 в sing-box по умолчанию чувствителен к регистру.
        // Экранируем только метасимволы Go RE2 (как EscapeGoRegex): .NET Regex.Escape экранирует '#' и пробел
        // в \# и "\ ", которые RE2 отвергает как неверную escape-последовательность.
        var builder = new StringBuilder(glob.Length + 8);
        builder.Append("(?i)^");

        foreach (char c in glob)
        {
            if (c == '*')
                builder.Append(".*");
            else if (c == '?')
                builder.Append('.');
            else
            {
                if (c is '\\' or '.' or '+' or '(' or ')' or '|' or '[' or ']' or '{' or '}' or '^' or '$')
                    builder.Append('\\');
                builder.Append(c);
            }
        }

        return builder.Append('$').ToString();
    }
}

public sealed record MissingPoolPreferred(string PoolId, string PoolName, string PreferredTag);

public sealed record CompilationResult
{
    public required string Json { get; init; }

    public required IReadOnlyList<ProxyServer> UsedServers { get; init; }

    /// <summary>Серверы, пропущенные из-за неподдерживаемого транспорта.</summary>
    public required IReadOnlyList<ProxyServer> SkippedServers { get; init; }

    public required IReadOnlyDictionary<ProxyServer, string> ServerTags { get; init; }

    /// <summary>Закреплённый сервер из настроек не найден среди собранных серверов — селектор переведён на автоподбор.</summary>
    public bool PreferredServerMissing { get; init; }

    /// <summary>Активные пулы, чей закреплённый сервер пропал из подписки.</summary>
    public IReadOnlyList<MissingPoolPreferred> MissingPoolPreferred { get; init; } = [];

    /// <summary>Непригодные для маршрутов TUN адреса и подсети, отброшенные при сборке конфига.</summary>
    public IReadOnlyList<string> DroppedTunRoutes { get; init; } = [];
}

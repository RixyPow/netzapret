using NetZapret.Core;
using NetZapret.Core.Rules;

namespace NetZapret.Proxy;

/// <summary>
/// Движок туннеля без выхода — только чтобы отвечать на DNS Windows при одном десинке.
/// </summary>
/// <remarks>
/// <para>
/// Когда и зачем — <see cref="AppSettings.NeedsDnsEngine"/>: открытый DNS
/// у части операторов подменяется (замер 03.10), а без туннеля имена разрешает
/// сама Windows.
/// </para>
/// <para>
/// Устроен как выборочный туннель без единого сервера. В TUN заводятся только
/// адреса резолверов Windows, их запросы забирает <c>hijack-dns</c>, и движок
/// спрашивает выбранный резолвер по DoH напрямую. DoH самой Windows к тем же
/// адресам отклоняется — она откатывается на UDP, который мы видим. Подменных
/// адресов никто не получает: правил «через VPN» здесь нет, весь прочий трафик
/// туннеля не касается и идёт к десинку, как без движка.
/// </para>
/// <para>
/// Правила человека сюда не берутся вовсе. Маршрутов у такого движка нет —
/// ему некуда вести, — и чем меньше он знает, тем меньше в нём может разойтись
/// с тем, что делает десинк.
/// </para>
/// </remarks>
public static class DnsEngine
{
    /// <summary>
    /// Имя службы у надзора.
    /// </summary>
    /// <remarks>
    /// Не «sing-box»: окно, вкладка VPN, замер скорости и трей узнают туннель
    /// по этому имени, и движок ради DNS показался бы им работающим туннелем.
    /// </remarks>
    public const string ServiceName = "DNS";

    private static readonly RuleSet NoRoutes = new()
    {
        Rules = [],
        DefaultMode = RoutingMode.Desync,
        Operating = OperatingMode.DesyncOnly,
    };

    /// <summary>Конфиг движка, который только отвечает на DNS.</summary>
    /// <param name="systemResolvers">Резолверы Windows префиксами (<see cref="SystemResolvers.Discover"/>).</param>
    /// <param name="addressOverrides">Подставленные адреса — как у туннеля, нашим резолвером.</param>
    public static CompilationResult Compile(
        AppSettings settings,
        IReadOnlyList<string> systemResolvers,
        IReadOnlyDictionary<string, string> addressOverrides,
        EngineKeys keys,
        string? routerInterface = null,
        string? clashApiListen = null,
        IReadOnlyList<string>? directProcessNames = null,
        IReadOnlyList<string>? directBypassIps = null,
        IReadOnlyList<string>? directBypassDomains = null,
        RuleSet? ruleSet = null)
    {
        var directTarget = settings.EffectiveDirectDnsServer;
        var provider = DnsSurvey.ByAddress(directTarget);
        var dnsServer = provider?.TlsAddress ?? directTarget;
        var modDns = settings.ModDnsActive;

        IReadOnlyList<string> bypassProcesses = directProcessNames ?? [];
        IReadOnlyList<string> bypassIps = directBypassIps ?? [];
        IReadOnlyList<string> bypassDomains = directBypassDomains ?? [];

        if (modDns is not null)
        {
            var (modIps, modDomains) = CustomDnsResolvers.SplitBypassHosts(modDns.BypassHosts);
            bypassProcesses = bypassProcesses.Concat(modDns.BypassProcessNames)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            bypassIps = bypassIps.Concat(modIps)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            bypassDomains = bypassDomains.Concat(modDomains)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        // В режиме «Десинк» + DNS-движок маршрутизации VPN нет, но правила доменов с dns: передаём
        // в компилятор DNS, чтобы точечный DNS маршрутов работал и без туннеля.
        var compiledRules = ruleSet is { Rules.Count: > 0 }
            ? new RuleSet
            {
                Rules = ruleSet.Rules,
                DefaultMode = RoutingMode.Desync,
                Operating = OperatingMode.DesyncOnly,
            }
            : NoRoutes;

        bool anyRuleNeedsRouter = !settings.IgnoreRouteDns && compiledRules.Rules.Any(r =>
            r.Enabled && !r.Off && r.Match is MatchKind.Domain or MatchKind.HostList
            && string.Equals(DnsProfiles.NormalizeId(r.Dns), DnsProfiles.Router, StringComparison.OrdinalIgnoreCase));

        var localRouter = !settings.UseRouterDns && settings.DnsCryptActive is null && modDns is not { IsLoopback: true }
            ? RouterDnsConnection.TryFindLocalZonesRouter(settings, systemResolvers, force: anyRuleNeedsRouter)
            : null;

        bool spareDisabled = string.Equals(settings.SpareDnsServer?.Trim(), "none", StringComparison.OrdinalIgnoreCase);

        return new SingBoxConfigCompiler().Compile(compiledRules, [], new SingBoxOptions
        {
            ClashApiListen = clashApiListen ?? $"127.0.0.1:{TunnelStatus.DefaultClashPort}",
            Scope = TunnelScope.ProxyOnly,
            TunStack = settings.TunStack,
            Ipv6 = NetZapret.Core.Diagnostics.WindowsIpv6.Effective(settings.TunnelIpv6),
            DnsServerAddresses = systemResolvers,
            DnsMode = DnsMode.Direct,
            DnsServer = settings.UseRouterDns ? settings.RouterDnsAddress
                : settings.DnsCryptActive is not null ? DnsCrypt.Address
                : modDns is not null ? modDns.Host
                : dnsServer,
            DnsServerType = settings.UseRouterDns || settings.DnsCryptActive is not null ? "udp"
                : modDns is not null ? modDns.Type
                : "https",
            DnsServerPort = settings.DnsCryptActive is not null ? DnsCrypt.Port
                : modDns is not null ? modDns.Port
                : null,
            DnsCrypt = settings.DnsCryptActive is not null,
            LocalDnsProxy = modDns is { IsLoopback: true },
            DirectProcessNames = bypassProcesses,
            DirectBypassIps = bypassIps,
            DirectBypassDomains = bypassDomains,
            RouterDns = settings.UseRouterDns,
            RouterDnsInterface = settings.UseRouterDns
                ? routerInterface ?? RouterDnsConnection.Find(settings.RouterDnsAddress).Name : null,
            HandleLocalZones = !settings.UseRouterDns && settings.DnsCryptActive is null && modDns is not { IsLoopback: true },
            RouteLocalZonesToRouter = settings.UseRouterForLocalZones,
            LocalZonesRouterAddress = localRouter?.Address,
            LocalZonesRouterInterface = localRouter?.InterfaceName,
            DnsServerName = modDns is not null ? modDns.ServerName : provider?.TlsName,
            DnsServerPath = modDns is not null ? modDns.Path : provider?.DohPath,

            // Без туннеля резолвер и есть вся работа движка: молчит — молчит всё (25.10).
            // Локальный DNS-прокси мода сам отвечает за свои апстримы, поэтому запасной DoH ему не нужен.
            DnsSpare = modDns is { IsLoopback: true } || spareDisabled
                ? null
                : DnsSpare.For(modDns?.Host ?? dnsServer, settings.SpareDnsServer),

            // Туннеля нет: запросы идут напрямую по DoH (защита от блокировки SNI — авто-десинк winws2).
            // Нешифрованный откат на TCP:53 выключен по умолчанию (аудит 17.12.2026) и включается
            // только явной настройкой AllowPlaintextTcpFallback.
            DnsThroughTunnel = false,
            DnsTcpFallback = settings.AllowPlaintextTcpFallback,
            AllowPlaintextTcpFallback = settings.AllowPlaintextTcpFallback,
            IgnoreRouteDns = settings.IgnoreRouteDns,
            DnsProfiles = settings.DnsProfiles,

            // Вход проверки вёл бы в никуда: выхода нет, final — direct,
            // и замер «через туннель» мерил бы домашнюю сеть.
            HealthInbound = false,
            Keys = keys,
            AddressOverrides = addressOverrides,
        });
    }
}

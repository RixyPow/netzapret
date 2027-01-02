using System.IO;
using System.Net;
using System.Net.Sockets;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>Чем закончилась сборка конфига.</summary>
public sealed record BuildOutcome(bool Ok, string Message, string? Warning = null);

/// <summary>
/// Собирает конфиг туннеля из настроек, правил и подписки.
/// </summary>
/// <remarks>
/// <para>
/// Без этого окно было несамостоятельным не в смысле удобства, а буквально:
/// оно запускало движки с тем <c>runtime\singbox.json</c>, который лежал на
/// диске, и смена сервера, правки маршрутов и переключение режима доходили
/// до туннеля только после того, как конфиг соберёт консоль. Настройка при
/// этом показывалась новая — расходилось только поведение.
/// </para>
/// <para>
/// Прежде повторяло то, что консольное меню делало перед запуском;
/// консоль удалена 23.09, и эта сборка — единственная.
/// </para>
/// </remarks>
public static class TunnelConfig
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<EngineModActiveKey>> EmptyActiveProtocolKeys =
        new Dictionary<string, IReadOnlyList<EngineModActiveKey>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Текст отказа, когда режим требует туннеля, а ни подписки, ни ключей, ни WARP,
    /// ни активных транспортных модов не задано.
    /// </summary>
    public const string NoTunnelExitMessage =
        ProblemDetector.NoTunnelExitErrorPrefix + " — заворачивать трафик некуда. "
        + "Добавьте ссылку в разделе «VPN» либо включите там же бесплатный WARP.";

    /// <summary>
    /// Возвращает текст отказа, если выбранный режим требует туннеля, но выхода VPN нет вовсе;
    /// иначе <c>null</c>. Используется до остановки работающих движков при перезапуске (NZ-DA0A32).
    /// </summary>
    public static string? MissingTunnelExit(AppSettings settings) =>
        settings.NeedsProxy
        && !settings.HasTunnelExit
        && EngineModBridge.Current.GetTunnelExits().Count == 0
            ? NoTunnelExitMessage
            : null;

    public static async Task<BuildOutcome> BuildAsync(
        AppSettings settings,
        CancellationToken cancellationToken,
        (RuleSet RuleSet, string? ZapretRoot)? preloaded = null,
        string? userRulesPath = null)
    {
        var modExits = EngineModBridge.Current.GetTunnelExits();

        // Выхода нет вовсе — ни подписки, ни WARP, ни активных транспортных модов.
        // Дальше идти незачем: конфиг вышел бы с пустой группой выходов, и движок
        // держал бы TUN, не умея никуда доставить.
        if (!settings.HasTunnelExit && modExits.Count == 0)
        {
            EngineModBridge.Current.PrepareActiveProtocolKeys(EmptyActiveProtocolKeys);
            EngineModBridge.Current.PrepareActiveDnsResolver(null);
            return new BuildOutcome(false, NoTunnelExitMessage);
        }

        try
        {
            var requestedDns = settings;
            var routerDns = RouterDnsConnection.Resolve(settings);
            settings = routerDns.Settings;
            if (routerDns.Warning is not null) SupervisorJournal.Write("DNS", routerDns.Warning);
            var (ruleSet, zapretRoot) = preloaded ?? LoadRules(settings, userRulesPath);

            // «VPN только через прокси» (06.11): маршруты «через VPN» в конфиг
            // не идут — им ни подставных адресов, ни места в TUN, — и движок
            // заводит только резолверы Windows, как движок ради DNS. Через VPN
            // идёт один локальный прокси. Прочие правила в «Гибриде» и так
            // мимо туннеля, они остаются ради DNS.
            if (settings.HybridProxyOnlyActive)
                ruleSet = ruleSet with { Rules = [.. ruleSet.Rules.Where(r => r.Mode != RoutingMode.Proxy)] };

            // WARP и подписки — одно из двух (владелец, 01.10; Warp.TunnelExits).
            // При включённом WARP подписки на паузе, и ходить за ними незачем:
            // запуск не ждёт панелей, которые всё равно не понадобятся.
            IReadOnlyList<ProxyServer> fromSubscription = [];
            int sourceCount = 0, keyCount = 0, reserved = 0;
            IReadOnlyList<PoolPart> deferred = [];

            if (!settings.WarpEnabled)
            {
                // Пул (0.9.0): серверы всех подписок в работе, а не одной
                // действующей. Указатель из настроек — на случай, когда список
                // подписок пуст, а ссылку поставила консоль.
                var book = SubscriptionBook.Load();

                var sources = book.Pool
                    .Select(e => new PoolSource(e.Name, e.Url, e.FetchProfile))
                    .ToList();

                if (sources.Count == 0 && !string.IsNullOrWhiteSpace(settings.SubscriptionUrl))
                    sources.Add(new PoolSource("Основная", settings.SubscriptionUrl));

                // Отдельные ключи — последним источником пула (0.9.0). Панели
                // с запасом моложе суток запуск не ждёт — их спросят после
                // (SubscriptionPool.StartFromReserveFor, SubscriptionRecheck).
                var pool = await SubscriptionPool.BuildAsync(sources, cancellationToken, keys: book.PoolKeys, deferPanels: true);
                deferred = pool.Parts.Where(p => p.Deferred).ToList();
                fromSubscription = pool.Servers;
                sourceCount = sources.Count;
                keyCount = book.PoolKeys.Count;
                reserved = pool.Parts.Count(p => p.FromReserve);

                // Подписки были, а серверов нет ни от одной, и запаса тоже:
                // собирать не из чего (если нет активных выходов от модов), и сказать надо, почему.
                // Имена подписок, не ссылки: ссылка — пароль.
                if ((sources.Count > 0 || book.PoolKeys.Count > 0) && fromSubscription.Count == 0)
                {
                    var subProblem = string.Join("; ", pool.Parts.Select(p => $"«{p.Source.Name}» — {p.Error ?? "пусто"}"));

                    if (modExits.Count == 0)
                    {
                        EngineModBridge.Current.PrepareActiveProtocolKeys(EmptyActiveProtocolKeys);
                        EngineModBridge.Current.PrepareActiveDnsResolver(null);
                        return new BuildOutcome(false, "Конфиг не собрался: ни подписки, ни ключи не дали серверов: " + subProblem + ".");
                    }

                    SupervisorJournal.Write("подписка", $"подписки не дали серверов ({subProblem}), собираю конфиг с выходами модов");
                }

                // Что поставщик сказал заголовками (15.10): перенёс подписку —
                // ссылка в книге новая; срок кончается — напомнить, раз в сутки.
                foreach (var part in pool.Parts.Where(p => p.Info is not null))
                {
                    SubscriptionBook.Follow(book, part.Source.Url, part.Info!.NewUrl);
                    EngineHostHooks.RemindSubscriptionExpiry?.Invoke(part.Source.Name, part.Source.Url, part.Info);
                }

                // Кто пришёл из запаса — в журнал: без этого «сервер из вчерашнего
                // списка» было бы нечем объяснить.
                foreach (var part in pool.Parts.Where(p => p.FromReserve || p.Error is not null))
                {
                    SupervisorJournal.Write("подписка", part.FromReserve
                        ? $"«{part.Source.Name}» не ответила{(PhysicalNetwork.Up() ? "" : $" ({PhysicalNetwork.Offline})")} — "
                            + $"серверы из запаса от {part.ReserveAt:dd.MM HH:mm}"
                        : $"«{part.Source.Name}» не прочиталась и запаса нет: {part.Error}");
                }

                foreach (var part in deferred)
                {
                    SupervisorJournal.Write("подписка",
                        $"«{part.Source.Name}»: запуск из запаса от {part.ReserveAt:dd.MM HH:mm}, панель спрошу после запуска");
                }
            }

            var baseServers = Warp.TunnelExits(settings, fromSubscription);
            var modMapped = MapModExits(modExits, baseServers.Select(s => s.Tag));

            var preferredServerTag = Warp.PreferredExit(settings);
            if (string.IsNullOrWhiteSpace(preferredServerTag) && modMapped.PreferredTag is not null)
                preferredServerTag = modMapped.PreferredTag;

            var modDns = ResolveActiveModDns(settings);
            EngineModBridge.Current.PrepareActiveDnsResolver(modDns.Active?.Id);

            int[] baseBusyPorts =
            [
                settings.LocalProxyPort,
                settings.TelegramProxyPort,
                TgWsProxy.SocksPort(settings.TelegramProxySocksPort, settings.TelegramProxyPort),
                .. modExits.Select(e => e.Port),
                .. (modDns.ReservedPort is { } modDnsPort ? new[] { modDnsPort } : []),
            ];

            // Ключи пользовательских протоколов модов (RegisterProtocol) включаются в конфиг
            // и поднимают свой клиентский процесс ТОЛЬКО когда реально выбраны/задействованы —
            // иначе при другом VPN, WARP или десинке параллельный второй VPN не запускается.
            var resolvedProtocols = ResolveActiveModProtocolServers(
                baseServers,
                preferredServerTag,
                ruleSet,
                settings.EnginePools,
                settings.LocalProxyActive ? settings.LocalProxyServer : null,
                settings.AutoPickExcluded,
                modMapped.Servers.Count,
                EngineModBridge.Current.IsProtocolIncludedInAutoPick,
                baseBusyPorts);

            EngineModBridge.Current.PrepareActiveProtocolKeys(resolvedProtocols.ActiveByScheme);

            var servers = (IReadOnlyList<ProxyServer>)[.. resolvedProtocols.Servers, .. modMapped.Servers];
            var modServerTags = modMapped.Servers.Select(s => s.Tag)
                .Concat(resolvedProtocols.ActiveTags)
                .ToHashSet(StringComparer.Ordinal);

            var bypassProcessNames = modMapped.BypassProcessNames
                .Concat(resolvedProtocols.BypassProcessNames)
                .Concat(modDns.BypassProcessNames)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var bypassIps = modMapped.BypassIps
                .Concat(resolvedProtocols.BypassIps)
                .Concat(modDns.BypassIps)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var bypassDomains = modMapped.BypassDomains
                .Concat(resolvedProtocols.BypassDomains)
                .Concat(modDns.BypassDomains)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (modDns.Active is { } activeModDns)
            {
                SupervisorJournal.Write("моды",
                    $"DNS-резолвер мода «{activeModDns.ModId}»: {activeModDns.Name} "
                    + $"({activeModDns.ProtocolLabel} {activeModDns.EndpointDisplay}); "
                    + $"обход процессов: {(modDns.BypassProcessNames.Count > 0 ? string.Join(", ", modDns.BypassProcessNames) : "нет")}; "
                    + $"обход IP: {modDns.BypassIps.Count}, доменов: {modDns.BypassDomains.Count}");
            }

            if (modMapped.Servers.Count > 0 || resolvedProtocols.ActiveTags.Count > 0 || resolvedProtocols.InactiveCount > 0)
            {
                var activeParts = modMapped.Servers
                    .Select(s => $"{s.Tag} ({s.Host}:{s.Port}{(s.Tag == modMapped.PreferredTag ? ", по умолчанию" : string.Empty)})")
                    .Concat(resolvedProtocols.ActiveByScheme.SelectMany(kv =>
                        kv.Value.Select(k => $"{k.Tag} [{kv.Key}, порт {k.LocalPort}]")))
                    .ToList();

                var exitDesc = activeParts.Count > 0 ? string.Join(", ", activeParts) : "не задействованы";
                var procDesc = bypassProcessNames.Count > 0 ? string.Join(", ", bypassProcessNames) : "нет";
                var idleNote = resolvedProtocols.InactiveCount > 0
                    ? $"; в ожидании (не выбраны): {resolvedProtocols.InactiveCount}"
                    : string.Empty;
                SupervisorJournal.Write("моды",
                    $"выходы модов в sing-box: {exitDesc}{idleNote}; обход процессов: {procDesc}; обход IP: {bypassIps.Count}, доменов: {bypassDomains.Count}");
            }

            var capture = AddressListReader.Expand(ruleSet.CaptureEntries, zapretRoot, out _);

            // hosts бьёт любой резолв, включая наш: прибитый там домен
            // не получит fakeip и уйдёт мимо туннеля, сколько бы правил
            // на него ни стояло.
            var pinned = HostsFile.CollectPinnedProxy(ruleSet, out _);

            var addresses = AddressOverrides.Merge(new Dictionary<string, string>(), AddressOverrides.Load());

            // Кто из серверов заведомо мёртв — по нашим же замерам. Сборка
            // в сеть не ходит и судить о живости не может, поэтому список
            // приносим ей мы.
            var options = new SingBoxOptions();
            var health = ServerHealthCache.Load();
            var dead = health.Dead(options.DeadAfterFailures);

            // «В пуле только рабочие» (владелец, 28.09) — буквально: мёртвый
            // по замерам сервер в конфиг не идёт вовсе, а не только выводится
            // из автоподбора. С пулом из трёх подписок в конфиге стало 118
            // выходов, и sing-box поднимался 7 секунд против прежних двух;
            // каждый мёртвый выход — лишняя работа движку ни за что.
            // Закреплённый человеком остаётся — его выбрали руками. И не до
            // пустоты: мёртвыми бывают все сразу — по устаревшим замерам, —
            // и тогда пусть движок перебирает всех. В списке вкладки мёртвые
            // видны по-прежнему; удачный замер вернёт сервер со следующим
            // запуском.
            //
            // Так же закреплённые в пулах и пул, мёртвый целиком (идеи №6, 19.10):
            // выброшенный пул без серверов исчез бы из конфига, и его маршруты
            // молча ушли бы в пул по умолчанию — даже когда человек велел ждать.
            var keep = ServerPools.KeptDespiteDeath(settings.EnginePools, servers.Select(s => s.Tag), dead);

            var alive = servers
                .Where(s => !dead.Contains(s.Tag) || s.Tag == preferredServerTag || s.IsSelfRegistering
                    || modServerTags.Contains(s.Tag) || keep.Contains(s.Tag))
                .ToList();

            int dropped = servers.Count - alive.Count;

            // Отбрасываем мёртвые серверы, только если среди оставшихся есть хотя бы
            // один действительно не-мёртвый сервер: иначе при закреплённом мёртвом
            // сервере или пуле из конфига вылетели бы все запасные для автоподбора.
            if (servers.Any(s => !dead.Contains(s.Tag) && !s.IsSelfRegistering))
                servers = alive;
            else
                dropped = 0;

            // Охват TUN следует за десинком, а не за настройкой, и это
            // исправление 21.09.
            //
            // «Только прокси» заведено ради сосуществования с winws2: TUN
            // забирает один диапазон fakeip, и WinDivert видит исходные
            // потоки приложений, а не переоткрытые сокетом sing-box. Пока
            // десинк работает, это необходимо.
            //
            // Без десинка защищать нечего, а режим «всё через туннель» такая
            // настройка ломает начисто: route_address у TUN остаётся списком
            // из fakeip и десятка адресов, ютуб со своим настоящим адресом
            // Google в туннель не попадает вовсе и уходит напрямую. Владелец
            // это и увидел: «на режиме только туннель не работает ютуб» —
            // и был прав, назвав следствие: выключение winws2 оказалось
            // единственным, что режим делал.
            //
            // С 23.09 — по TunnelTakesAll: при игнорируемых исключениях
            // туннель забирает всё и при включённом выключателе десинка.
            //
            // С 29.09 — и не при программе, которую правила ведут в туннель
            // (RuleSet.RoutesProgramIntoTunnel, обсуждение №10): её трафик
            // идёт на адреса, которых в выборочном перехвате нет.
            //
            // С 01.10 — только без десинка (ProgramCapture.ForcesFullCapture,
            // владелец): при десинке весь трафик через движок ломал голос Discord.
            bool byProgram = ProgramCapture.ForcesFullCapture(ruleSet, settings.NeedsDesync);
            bool narrow = !settings.Engines.TunnelTakesAll && (settings.ProxyOnly || settings.HybridProxyOnlyActive) && !byProgram;

            // Полный перехват только ради программы — игры с маршрутом мимо VPN
            // выводятся из туннеля и идут так же, как без этого правила
            // (ProgramCapture, 30.09). Выбранный человеком режим «всё через
            // туннель» не трогаем: там туннель забирает всё по его решению.
            bool forcedByProgram = !settings.Engines.TunnelTakesAll && settings.ProxyOnly && byProgram;

            var keptOut = forcedByProgram
                ? AddressListReader.Expand(ProgramCapture.KeepOut(ruleSet), zapretRoot, out _)
                : [];

            // Программы «Через VPN» в «Гибриде»: подтягиваем их набранные ETW/пользователем
            // списки доменов и адресов для выборочного захвата в узкий TUN (без полного перехвата).
            var hybridProcessDomains = new List<string>();
            var hybridProcessAddresses = new List<string>();

            if (narrow && ruleSet.Operating == OperatingMode.Selective && !settings.HybridProxyOnlyActive)
            {
                foreach (var program in ProgramRoutes.HybridProxyPrograms(ruleSet))
                {
                    foreach (var domain in ProgramRoutes.Entries(ProgramRoutes.DomainsPath(program)))
                        hybridProcessDomains.Add(domain);

                    foreach (var address in ProgramRoutes.Entries(ProgramRoutes.AddressesPath(program)))
                    {
                        // Канонизируем хостовые биты и отбрасываем некорректные строки до сборки route_address (NZ-3756A5).
                        if (AddressInput.Normalize(address) is not { } clean)
                            continue;

                        hybridProcessAddresses.Add(SingBoxConfigCompiler.Prefix(clean));
                    }
                }
            }

            var dnsProvider = DnsSurvey.ByAddress(settings.DnsServer);
            var dnsServer = dnsProvider?.TlsAddress ?? settings.DnsServer;
            var directTarget = settings.EffectiveDirectDnsServer;
            var directProvider = DnsSurvey.ByAddress(directTarget);
            var directServer = directProvider?.TlsAddress ?? directTarget;
            var tunnelTarget = settings.EffectiveTunnelDnsServer;
            var tunnelProvider = DnsSurvey.ByAddress(tunnelTarget);
            var tunnelServer = tunnelProvider?.TlsAddress ?? tunnelTarget;
            var discoveredResolvers = narrow ? SystemResolvers.Discover() : Array.Empty<string>();
            bool anyRuleNeedsRouter = !settings.IgnoreRouteDns
                && ruleSet.Operating != OperatingMode.ProxyStrict
                && ruleSet.Rules.Any(r =>
                    r.Enabled && !r.Off && r.Match is MatchKind.Domain or MatchKind.HostList
                    && string.Equals(DnsProfiles.NormalizeId(r.Dns), DnsProfiles.Router, StringComparison.OrdinalIgnoreCase));
            var localRouter = !settings.UseRouterDns && settings.DnsCryptActive is null && modDns.Active is not { IsLoopback: true }
                ? RouterDnsConnection.TryFindLocalZonesRouter(
                    settings,
                    discoveredResolvers.Count > 0 ? discoveredResolvers : SystemResolvers.Discover(),
                    force: anyRuleNeedsRouter)
                : null;
            var effectiveDnsMode = settings.EffectiveDnsMode;
            var compiledDnsMode = ruleSet.Operating == OperatingMode.ProxyStrict && effectiveDnsMode == DnsMode.Split
                ? DnsMode.Tunnel
                : effectiveDnsMode;
            bool customUpstream = settings.UseRouterDns || settings.DnsCryptActive is not null || modDns.Active is { IsLoopback: true };
            bool spareDisabled = string.Equals(settings.SpareDnsServer?.Trim(), "none", StringComparison.OrdinalIgnoreCase);

            // При Hyper-V / WSL2 / Docker служба winnat резервирует случайные диапазоны
            // портов: если 9090 или 21090 попал туда, sing-box падает с WSAEACCES (#85).
            int[] busyPorts =
            [
                .. baseBusyPorts,
                .. resolvedProtocols.AllocatedPorts,
            ];
            bool singBoxRunning = SingBoxRunning();
            int clashPort = EnginePorts.Pick(TunnelStatus.DefaultClashPort, settings.ProxyConfigPath, busyPorts,
                engineRunning: singBoxRunning);
            int healthPort = EnginePorts.Pick(SingBoxOptions.DefaultHealthPort, settings.ProxyConfigPath,
                [.. busyPorts, clashPort], engineRunning: singBoxRunning);

            if (clashPort != TunnelStatus.DefaultClashPort || healthPort != SingBoxOptions.DefaultHealthPort)
            {
                SupervisorJournal.Write("Туннель",
                    $"служебные порты сдвинуты (резерв Windows/Hyper-V или заняты): Clash API {clashPort}, health-in {healthPort}");
            }

            var compileSw = System.Diagnostics.Stopwatch.StartNew();
            var singBoxOptions = new SingBoxOptions
            {
                ClashApiListen = $"127.0.0.1:{clashPort}",
                Scope = narrow ? TunnelScope.ProxyOnly : TunnelScope.Everything,
                TunStack = settings.TunStack,
                Ipv6 = NetZapret.Core.Diagnostics.WindowsIpv6.Effective(settings.TunnelIpv6),
                DnsServerAddresses = discoveredResolvers,
                DnsMode = customUpstream ? null : compiledDnsMode,
                DnsServer = settings.UseRouterDns ? settings.RouterDnsAddress
                    : settings.DnsCryptActive is not null ? DnsCrypt.Address
                    : modDns.Active is not null ? modDns.Active.Host
                    : dnsServer,
                DnsServerType = settings.UseRouterDns || settings.DnsCryptActive is not null ? "udp"
                    : modDns.Active is not null ? modDns.Active.Type
                    : "https",
                DnsServerPort = settings.DnsCryptActive is not null ? DnsCrypt.Port
                    : modDns.Active is not null ? modDns.Active.Port
                    : null,
                DnsCrypt = settings.DnsCryptActive is not null,
                LocalDnsProxy = modDns.Active is { IsLoopback: true },
                TelegramProxy = settings.TelegramProxy,
                DirectProcessNames = bypassProcessNames,
                DirectBypassIps = bypassIps,
                DirectBypassDomains = bypassDomains,
                RouterDns = settings.UseRouterDns,
                RouterDnsInterface = routerDns.Interface?.Name,

                // Раздельные апстримы для Split-DNS (если пользователь не задал отдельно — оба используют DnsServer).
                DirectDnsServer = modDns.Active is not null ? modDns.Active.Host : directServer,
                DirectDnsServerType = modDns.Active is not null ? modDns.Active.Type : "https",
                DirectDnsServerPort = modDns.Active?.Port,
                DirectDnsServerName = modDns.Active is not null ? modDns.Active.ServerName : directProvider?.TlsName,
                DirectDnsServerPath = modDns.Active is not null ? modDns.Active.Path : directProvider?.DohPath,
                TunnelDnsServer = modDns.Active is not null ? modDns.Active.Host : tunnelServer,
                TunnelDnsServerType = modDns.Active is not null ? modDns.Active.Type : "https",
                TunnelDnsServerPort = modDns.Active?.Port,
                TunnelDnsServerName = modDns.Active is not null ? modDns.Active.ServerName : tunnelProvider?.TlsName,
                TunnelDnsServerPath = modDns.Active is not null ? modDns.Active.Path : tunnelProvider?.DohPath,
                DesyncDnsViaTunnel = settings.DesyncDnsVia == DesyncDnsRoute.Tunnel,
                AllowPlaintextTcpFallback = settings.AllowPlaintextTcpFallback,
                IgnoreRouteDns = settings.IgnoreRouteDns,
                HandleLocalZones = !customUpstream,
                RouteLocalZonesToRouter = settings.UseRouterForLocalZones,
                LocalZonesRouterAddress = localRouter?.Address,
                LocalZonesRouterInterface = localRouter?.InterfaceName,
                DnsProfiles = settings.DnsProfiles,

                // Имя сертификата и путь — у провайдера из списка выбора либо у DNS-резолвера мода.
                // Адрес, вписанный руками, идёт как прежде: без имени.
                DnsServerName = modDns.Active is not null ? modDns.Active.ServerName : dnsProvider?.TlsName,
                DnsServerPath = modDns.Active is not null ? modDns.Active.Path : dnsProvider?.DohPath,
                DnsThroughTunnel = !customUpstream && compiledDnsMode == DnsMode.Tunnel,
                DnsViaAuto = !customUpstream && compiledDnsMode == DnsMode.Split,
                DnsTcpFallback = !customUpstream && settings.AllowPlaintextTcpFallback && compiledDnsMode != DnsMode.Tunnel,

                // Выбранный резолвер замолчит — надзор переведёт имена на запасной
                // (25.10: умер Comss DNS, и при «напрямую» висело всё).
                // Локальный DNS-прокси мода сам отвечает за свои апстримы.
                DnsSpare = modDns.Active is { IsLoopback: true } || spareDisabled || compiledDnsMode == DnsMode.Tunnel
                    ? null
                    : DnsSpare.For(modDns.Active?.Host ?? directServer, settings.SpareDnsServer),

                // Все подписки из книги, а не одна действующая: переключаются
                // на другую как раз тогда, когда выход текущей лёг.
                PanelHosts = SubscriptionHosts.From(
                    [settings.SubscriptionUrl, .. SubscriptionBook.Load().Entries.Select(e => e.Url)]),
                PreferredServerTag = preferredServerTag,

                // Без «Selective Routing» и при WARP пулов нет — их маршруты
                // идут в пул по умолчанию.
                Pools = settings.EnginePools,

                // «Игнорировать исключения» сюда больше не передаётся:
                // с 23.09 она отменяет все прямые правила, а не одно
                // российское, и делает это режимом — ProxyStrict, где
                // правил нет вовсе. См. EngineChoice.Mode.
                ForeignExitsOnly = settings.ForeignExitsOnly,

                // Вход проверки — всегда, а не только под «Проверку прохода
                // трафика». Через него же идут замер скорости через туннель
                // и проверка блокировок через туннель, а проверка прохода
                // по умолчанию выключена. До 0.10.3 у большинства замер
                // «через туннель» падал с «конечный компьютер отверг запрос»
                // (жалоба 01.10): стучаться было не во что. Стучится ли
                // в него сам супервизор, решает по-прежнему VerifyTraffic
                // (SupervisorHost), — лишний вход ему не мешает.
                HealthInbound = true,
                HealthPort = healthPort,

                // Локальный прокси для программ человека (обсуждение №42; доступ из сети — №70).
                LocalProxyPort = settings.LocalProxyActive ? settings.LocalProxyPort : null,
                LocalProxyLan = settings.LocalProxyLan,
                LocalProxyServer = settings.LocalProxyServer,

                // Новые пароли служебных входов на каждую сборку: окно, nz
                // и сторож читают их из этого же конфига (EngineKeys.Current).
                Keys = EngineKeys.Generate(),

                CaptureAddresses = capture,
                HybridProcessCaptureDomains = hybridProcessDomains.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                HybridProcessCaptureAddresses = hybridProcessAddresses.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                DesyncAddresses = keptOut,
                PinnedProxyAddresses = pinned.Addresses,
                PinnedProxyNames = pinned.Names,
                AddressOverrides = addresses,

                // Мёртвые — мимо автоподбора, но в селекторе остаются:
                // закрепить такой сервер руками законное желание, он мог
                // подняться между нашими замерами. Убранные человеком — так же.
                DeadServerTags = dead
                    .Concat(settings.AutoPickExcluded)
                    .ToHashSet(StringComparer.Ordinal),

                // Отвечающие через раз (ServerHealth.Flaky) — в автоподборе,
                // но после стабильных, по выключателю «Сначала стабильные».
                // С 29.09 по 27.10 они выводились из автоподбора вовсе
                // (владелец: «они просто должны идти после зеленых»).
                FlakyServerTags = settings.StableFirst
                    ? health.Flaky().ToHashSet(StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal),

                // Проверка серверов — как настроил человек (AppSettings).
                LatencyTestInterval = $"{Math.Max(1, settings.FullCheckMinutes)}m",

                // Адрес проверки — один на всех (Ping, 07.10): прежде автоподбор
                // движка ходил на https://www.gstatic.com, а сторож и замер вкладки —
                // на http://cp.cloudflare.com.
                LatencyTestUrl = Ping.UrlOf(settings),
                TlsFragment = settings.TlsFragment,
                RealityMlkem = settings.RealityMlkem,
                RealityMlkemTags = settings.RealityMlkemAuto && !settings.RealityMlkem
                    ? health.RealityMlkemTags()
                    : new HashSet<string>(StringComparer.Ordinal),
                StoreFakeIp = settings.FakeIpMemory,
                FakeIpInFullTunnel = settings.FakeIpInFullTunnel,
                AutoPickPerEntry = Math.Max(0, settings.AutoPickPerEntry),
                KnownLatency = health.Latencies(),
            };

            var validated = await SingBoxOutboundValidator.CompileAndValidateAsync(
                new SingBoxConfigCompiler(),
                ruleSet,
                servers,
                singBoxOptions,
                SingBoxExecutable.Find(),
                cancellationToken);
            var result = validated.Compilation;

            if (validated.Rejected.Count > 0)
            {
                var summary = string.Join("; ", validated.Rejected.Take(5).Select(r =>
                    $"«{LogSecrets.Scrub(r.Server.Tag)}» ({LogSecrets.Scrub(r.Reason)})"));
                var more = validated.Rejected.Count > 5 ? $" и ещё {validated.Rejected.Count - 5}" : string.Empty;
                SupervisorJournal.Write("Туннель",
                    $"sing-box check отсеял {validated.Rejected.Count} неисправн. выходов за {validated.CheckCalls} пров.: {summary}{more}");
            }

            // Если все пришедшие записи оказались заглушками (например «Limit of devices reached» на 0.0.0.0:1)
            // или неподдерживаемыми — не перезаписываем прежний рабочий singbox.json пустым конфигом с одним direct
            // (отчёт NZ-7C5F6D, 14.12).
            if (result.UsedServers.Count == 0)
            {
                EngineModBridge.Current.PrepareActiveProtocolKeys(EmptyActiveProtocolKeys);
                EngineModBridge.Current.PrepareActiveDnsResolver(null);
                return new BuildOutcome(false, SingBoxConfigCompiler.DescribeNoUsableServers(result.SkippedServers));
            }

            var json = EngineModBridge.Current.ApplySingBoxHooks(result.Json, settings.Engines.Mode, dnsOnly: false);
            SingBoxConfigCompiler.WriteToFile(settings.ProxyConfigPath, json);
            compileSw.Stop();
            RouterDnsBuildState.Save(settings.ProxyConfigPath, requestedDns, routerDns.Warning);

            if (result.PreferredServerMissing && !settings.WarpEnabled && !string.IsNullOrWhiteSpace(preferredServerTag))
            {
                SupervisorJournal.Write("Туннель",
                    $"закреплённый сервер «{preferredServerTag}» пропал из подписки — туннель переключился на автоподбор");
                EngineHostHooks.WarnMissingPinnedServer?.Invoke(preferredServerTag);
            }
            else
            {
                EngineHostHooks.ClearMissingPinnedServer?.Invoke();
            }

            foreach (var missing in result.MissingPoolPreferred)
            {
                SupervisorJournal.Write("Туннель",
                    $"пул «{missing.PoolName}»: закреплённый сервер «{missing.PreferredTag}» пропал из подписки — запущен автоподбор пула");
            }

            LogDnsCompileSummary(settings, ruleSet, json, compileSw.ElapsedMilliseconds, localRouter?.Address, dnsOnly: false);
            LogDroppedTunRoutes(result.DroppedTunRoutes);
            if (hybridProcessDomains.Count > 0 || hybridProcessAddresses.Count > 0)
            {
                SupervisorJournal.Write("маршруты",
                    $"программы через VPN в «Гибриде»: доменов {hybridProcessDomains.Distinct(StringComparer.OrdinalIgnoreCase).Count()}, "
                    + $"адресов {hybridProcessAddresses.Distinct(StringComparer.OrdinalIgnoreCase).Count()}");
            }

            var note = settings.WarpEnabled
                ? "Конфиг собран: туннель через WARP, подписки на паузе"
                    + (modMapped.Servers.Count > 0 ? $" + выходов модов: {modMapped.Servers.Count}" : string.Empty)
                : baseServers.Count == 0 && modMapped.Servers.Count > 0
                    ? $"Конфиг собран: {modMapped.Servers.Count} выход(ов) от модов ({string.Join(", ", modExits.Select(e => string.IsNullOrWhiteSpace(e.Name) ? e.Tag : e.Name))})"
                    : $"Конфиг собран: {result.UsedServers.Count} серверов"
                        + (sourceCount > 1 ? $" из {sourceCount} подписок" : string.Empty)
                        + (keyCount > 0 ? $" и {keyCount} ключей" : string.Empty)
                        + (modMapped.Servers.Count > 0 ? $" (включая {modMapped.Servers.Count} от модов)" : string.Empty);

            if (reserved > 0)
                note += $", {reserved} из запаса — " + (PhysicalNetwork.Up() ? "панель не ответила" : "нет сети");

            // Про мёртвых говорим вслух. Молча выведенный из автоподбора
            // сервер — это сервер, который человек считает рабочим, а он
            // не участвует в выборе, и почему — не видно нигде.
            if (dead.Count > 0)
                note += dropped > 0
                    ? $", {dropped} не отвечали и в конфиг не взяты"
                    : $", {dead.Count} не отвечали и выведены из автоподбора";

            if (result.SkippedServers.Count > 0)
                note += $", {result.SkippedServers.Count} пропущено";

            if (validated.Rejected.Count > 0)
                note += $", {validated.Rejected.Count} отклонено проверкой sing-box";

            // Не ждём: запуск идёт следом и не должен стоять за панелью.
            if (deferred.Count > 0)
                EngineHostHooks.ScheduleDeferredSubscriptionRecheck?.Invoke(deferred);

            return new BuildOutcome(true, note + ".", routerDns.Warning);
        }
        catch (Exception ex)
        {
            if (ex.GetBaseException() is FileNotFoundException or DirectoryNotFoundException)
            {
                var installDir = Path.GetFullPath(".");
                if (InstallRoot.IsIncomplete(installDir))
                    return new BuildOutcome(false, InstallRoot.DescribeIncomplete(installDir));
            }

            return new BuildOutcome(false, "Конфиг не собрался: " + LogSecrets.Scrub(ex.GetBaseException().Message));
        }
    }

    /// <summary>
    /// Собирает конфиг движка, который при одном десинке только отвечает на DNS.
    /// </summary>
    /// <remarks>
    /// Когда — <see cref="AppSettings.NeedsDnsEngine"/>, как — <see cref="DnsEngine"/>.
    /// Пишется в тот же файл, что конфиг туннеля: при одном десинке тот
    /// не нужен, а следующий запуск с туннелем соберёт его заново.
    /// </remarks>
    public static BuildOutcome BuildDnsOnly(AppSettings settings, string? userRulesPath = null)
    {
        // При работе «только DNS» клиентские процессы модов-протоколов не нужны.
        EngineModBridge.Current.PrepareActiveProtocolKeys(EmptyActiveProtocolKeys);

        try
        {
            var requestedDns = settings;
            var routerDns = RouterDnsConnection.Resolve(settings);
            settings = routerDns.Settings;
            if (routerDns.Warning is not null) SupervisorJournal.Write("DNS", routerDns.Warning);
            var resolvers = SystemResolvers.Discover();

            // Без адресов резолверов движку нечего ловить: TUN поднялся бы
            // впустую, а Windows спрашивала бы мимо него.
            if (resolvers.Count == 0)
            {
                EngineModBridge.Current.PrepareActiveDnsResolver(null);
                return new BuildOutcome(false, "DNS через движок не поднят: резолверы Windows не нашлись.");
            }

            var modDns = ResolveActiveModDns(settings);
            EngineModBridge.Current.PrepareActiveDnsResolver(modDns.Active?.Id);

            if (modDns.Active is { } activeModDns)
            {
                SupervisorJournal.Write("моды",
                    $"DNS-резолвер мода «{activeModDns.ModId}» (режим без туннеля): {activeModDns.Name} "
                    + $"({activeModDns.ProtocolLabel} {activeModDns.EndpointDisplay})");
            }

            var addresses = AddressOverrides.Merge(new Dictionary<string, string>(), AddressOverrides.Load());
            int[] dnsBusyPorts =
            [
                settings.LocalProxyPort,
                settings.TelegramProxyPort,
                TgWsProxy.SocksPort(settings.TelegramProxySocksPort, settings.TelegramProxyPort),
                .. EngineModBridge.Current.GetTunnelExits().Select(e => e.Port),
                .. (modDns.ReservedPort is { } modDnsPort ? new[] { modDnsPort } : []),
            ];
            int clashPort = EnginePorts.Pick(TunnelStatus.DefaultClashPort, settings.ProxyConfigPath,
                dnsBusyPorts, engineRunning: SingBoxRunning());
            RuleSet? dnsRules = null;
            if (!settings.IgnoreRouteDns)
            {
                try
                {
                    var (loadedEngine, _) = RuleSetExpander.LoadFor(settings, userRulesPath);
                    dnsRules = loadedEngine.RuleSet;
                }
                catch (Exception)
                {
                    // Ошибку разбора правил не даём уронить DNS-движок: работаем без per-rule dns:.
                }
            }

            var compileSw = System.Diagnostics.Stopwatch.StartNew();
            var result = DnsEngine.Compile(settings, resolvers, addresses, EngineKeys.Generate(),
                routerDns.Interface?.Name, $"127.0.0.1:{clashPort}",
                modDns.BypassProcessNames, modDns.BypassIps, modDns.BypassDomains,
                ruleSet: dnsRules);

            var json = EngineModBridge.Current.ApplySingBoxHooks(result.Json, settings.Engines.Mode, dnsOnly: true);
            SingBoxConfigCompiler.WriteToFile(settings.ProxyConfigPath, json);
            compileSw.Stop();
            RouterDnsBuildState.Save(settings.ProxyConfigPath, requestedDns, routerDns.Warning);

            LogDnsCompileSummary(settings, ruleSet: null, json, compileSw.ElapsedMilliseconds, localRouterAddress: null, dnsOnly: true, resolversCount: resolvers.Count);
            LogDroppedTunRoutes(result.DroppedTunRoutes);

            return new BuildOutcome(true, settings.UseRouterDns
                ? $"DNS через движок: UDP/53 к роутеру {settings.RouterDnsAddress} через LAN."
                : settings.DnsCryptActive is { } crypt
                    ? $"DNS через движок: {DnsCrypt.Describe(crypt).Title} через dnscrypt-proxy ({DnsCrypt.Address}:{DnsCrypt.Port})."
                : modDns.Active is { } chosenModDns
                    ? $"DNS через движок: запросы Windows уходят на {chosenModDns.Name} (мод, {chosenModDns.ProtocolLabel} {chosenModDns.EndpointDisplay})."
                    : $"DNS через движок: запросы Windows к {string.Join(", ", resolvers)} уходят на {settings.DnsServer} по DoH.", routerDns.Warning);
        }
        catch (Exception ex)
        {
            return new BuildOutcome(false, "DNS через движок не поднят: " + LogSecrets.Scrub(ex.GetBaseException().Message));
        }
    }

    private static void LogDroppedTunRoutes(IReadOnlyList<string> dropped)
    {
        if (dropped.Count == 0)
            return;

        var sample = string.Join(", ", dropped.Take(6));
        var more = dropped.Count > 6 ? $" и ещё {dropped.Count - 6}" : string.Empty;
        SupervisorJournal.Write("Туннель",
            $"пропущены непригодные для маршрутов TUN адреса ({dropped.Count}): {sample}{more}");
    }

    /// <summary>Жив ли сейчас наш процесс sing-box (туннель или движок только ради DNS).</summary>
    private static bool SingBoxRunning()
    {
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        if (state is null || !state.IsSupervisorAlive())
            return false;

        foreach (var service in state.Services)
        {
            if (service.Name is not ("sing-box" or "DNS") || service.ProcessId is not { } pid)
                continue;

            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (!process.HasExited)
                    return true;
            }
            catch (Exception)
            {
                // Процесс уже ушёл.
            }
        }

        return false;
    }

    /// <summary>Правила так, как их увидят движки, — общим кодом с nz.</summary>
    internal static (RuleSet RuleSet, string? ZapretRoot) LoadRules(AppSettings settings, string? userRulesPath = null)
    {
        var (engine, zapretRoot) = RuleSetExpander.LoadFor(settings, userRulesPath);

        return (engine.RuleSet, zapretRoot);
    }

    /// <summary>
    /// Пишет winws2 его списки: исключения и свои рецепты.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отдельно от сборки конфига туннеля, и это исправление 23.09 (issue #1).
    /// Прежде списки писались внутри <see cref="BuildAsync"/>, а её зовут
    /// только при поднимаемом туннеле. С одним десинком winws2 получал
    /// вчерашний список исключений или никакого: «напрямую» у Twitch
    /// до него не доходило, и перезапуск ничего не менял.
    /// </para>
    /// <para>
    /// Имена, которые десинку трогать нельзя: прибитые в hosts и поставленные
    /// на «напрямую», а без туннеля — ещё и «через VPN» (таблица владельца
    /// 23.09: при одном десинке VPN идёт напрямую). Пин — выбранный руками
    /// адрес, а десинк судит по имени и про подмену не знает: он применяет
    /// к постороннему узлу рецепт, выверенный на настоящей сети доставки,
    /// и рвёт рукопожатие. Кроме пинов на адрес самого сервиса — у них
    /// пометка HostsEditor.DesyncMark, и десинк им нужен (замер 06.10).
    /// </para>
    /// <para>
    /// Домен регистрации WARP сюда НЕ добавляется, и это решение по замеру,
    /// а не недосмотр: без десинка его рукопожатие не проходит вовсе.
    /// См. Warp.RegistrationHost.
    /// </para>
    /// </remarks>
    public static BuildOutcome WriteDesyncLists(
        AppSettings settings,
        (RuleSet RuleSet, string? ZapretRoot)? preloaded = null,
        string? userRulesPath = null)
    {
        try
        {
            var (ruleSet, zapretRoot) = preloaded ?? LoadRules(settings, userRulesPath);
            var userRulesFile = userRulesPath is not null ? UserRulesFile.Load(userRulesPath) : UserRulesFile.Load();

            // Туннель считается поднятым, только если он вправду поднимется:
            // выключатель без выхода TUN не даёт, и «через VPN» тогда тоже
            // идёт напрямую.
            //
            // При «VPN только через прокси» маршруты «через VPN» в туннель не идут
            // и для десинка — как при выключенном туннеле: напрямую, мимо него.
            var described = HostsFile.DescribeDesyncExclusions(ruleSet,
                tunnelUp: settings.TunnelCarriesRoutes);
            var excluded = described.Select(each => each.Name).ToList();

            WinwsCommandLine.WriteExcludeList(excluded);

            // Дыры в щите: имена внутри его зон, которым человек выбрал десинк
            // (HostsFile.CollectShieldHoles). Пишется всегда — снятый выбор
            // иначе остался бы дырой из вчерашнего файла.
            WinwsCommandLine.WriteKeepList(HostsFile.CollectShieldHoles(ruleSet, described));

            // Имена, которым рецепт выбран руками, уходят в свои профили
            // winws2. Без этого «десинк» в маршрутах означал только «мимо
            // туннеля»: что сделать с именем, решал пресет, а не попавшему
            // ни в один его список не делалось ничего.
            WriteOwnDesync(settings, ruleSet, zapretRoot, userRulesFile.Entries);

            // Правила по процессам (--applist): программы «напрямую» (щит) и
            // программы с выбранным руками рецептом десинка.
            WriteProcessDesync(settings, ruleSet, zapretRoot);

            // Правила по спискам адресов (--ipset): выбранные руками TCP- и UDP-/игровые рецепты.
            WriteIpSetDesync(settings, ruleSet, zapretRoot);

            // Игровой UDP Riot — из перехвата winws2, если его часть не на «десинке».
            UdpOffDesync.Write(UdpOffDesync.Choose(new RuleEngine(ruleSet), zapretRoot));

            // Секции пресета по адресам, чья часть в «Маршрутах» выключена (№52, 03.11).
            AddressSectionsOff.Write(AddressSectionsOff.Choose(userRulesFile));

            return new BuildOutcome(true, $"Десинк не тронет имён: {excluded.Count}.");
        }
        catch (Exception ex)
        {
            return new BuildOutcome(false, "Списки десинка не собрались: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// Раскладывает имена с выбранным рецептом по профилям winws2.
    /// </summary>
    /// <remarks>
    /// Пишется всегда, в том числе пустым: снятый рецепт иначе продолжал бы
    /// применяться из вчерашнего файла, и снять его было бы нечем.
    /// </remarks>
    private static void WriteOwnDesync(AppSettings settings, RuleSet ruleSet, string? zapretRoot, IReadOnlyList<UserRuleEntry> userRules)
    {
        try
        {
            // И одиночные имена, и списки: у сервиса рецепт нужен чаще, чем
            // у своего домена, — там десятки имён, и когда пресет их не
            // открывает, разбираться руками не в чем. Каждое имя — только
            // у правила, которое выигрывает его первым (OwnRecipeNames, 27.10).
            var chosen = OwnRecipeNames.Winning(ruleSet);
            var dohTargets = DohDesyncTargets.FromSettings(settings, userRules);

            // Приёмы, которые умеет движок, — чтобы отличить рецепт,
            // требующий неподключённого модуля, от исправного (включая рецепты в аддонах).
            IReadOnlyDictionary<string, string>? providers = null;
            ZapretPaths? discoveredPaths = null;

            try
            {
                discoveredPaths = ZapretPaths.Discover();
                if (discoveredPaths is not null)
                    providers = LuaModules.Providers(LuaModules.Scan(discoveredPaths.LuaDirectory));
            }
            catch (Exception)
            {
                // Не прочиталось — проверять нечем, и объявлять нехватку,
                // которую не проверяли, нельзя. Останется прежнее поведение.
            }

            ZapretPreset preset;
            PresetZones presetZones;
            HashSet<string> autoTuneCovered;

            if (settings.OrchestraActive)
            {
                // В режиме оркестратора ручные рецепты и авто-десинк DoH проверяются
                // против Lua-модулей и образцов самого оркестратора — даже если пресет не выбран.
                var orchRoot = zapretRoot ?? discoveredPaths?.Root ?? AppPaths.ProgramDirectory;
                preset = NetZapret.Zapret.Orchestra.OrchestraCommandLine.CreateSyntheticPreset(orchRoot);
                presetZones = PresetZones.Build(preset, orchRoot);
                autoTuneCovered = [];
            }
            else
            {
                // Пресет может быть не выбран вовсе — тогда десинк не запускается
                // и чинить имя нечем; правило при этом остаётся, просто без рецепта.
                var presetPath = settings.PresetName is { } name
                    ? ZapretPaths.FindPreset(name)
                    : null;

                if (presetPath is null)
                {
                    OwnDesyncLists.Write([]);
                    return;
                }

                // С надстройками YouTube и Discord: свой рецепт и карта секций видят актуальный пресет.
                preset = YoutubeAddon.Apply(new PresetReader().Load(presetPath), settings.Youtube, zapretRoot, providers);
                preset = DiscordAddon.Apply(preset, settings.Discord, zapretRoot, providers);
                presetZones = PresetZones.Build(preset, zapretRoot);
                autoTuneCovered = AutoTuneOverrides.CoveredDomains(settings.Youtube, settings.Discord, zapretRoot);
            }

            // Авто-десинк SNI для прямого зарубежного DoH/DoT (runtime/desync-doh.txt).
            var dohProfile = DohDesync.WriteProfile(preset, dohTargets, settings.AutoDesyncDirectDoh, providers);
            LogDohDesyncSummary(settings.AutoDesyncDirectDoh, preset.Name, dohTargets, dohProfile);

            if (chosen.Count == 0)
            {
                OwnDesyncLists.Write(dohProfile is null ? [] : [dohProfile]);
                return;
            }

            var groups = chosen
                .GroupBy(c => c.Rule.Recipe!, c => c.Names, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    // По обоим источникам: рецепт мог быть выбран из каталога,
                    // и в пресете его нет по построению. Пока искали только
                    // там, выбранный из каталога молча не применялся вовсе —
                    // профиль не создавался, а в маршрутах стояло
                    // «десинк: tls-multisplit-sni — нет в пресете».
                    var recipe = RecipeResolver.Find(preset, group.Key, providers);

                    var domains = (IReadOnlyList<string>)group
                        .SelectMany(names => names)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    // Ненайденный рецепт — это молча неприменённая настройка:
                    // пустой набор шагов, профиль без шагов не выпускается,
                    // а в меню по-прежнему написано «десинк: hostfakesplit_multi».
                    // Так пропал голос Discord, и заметить это было нечем.
                    if (!recipe.Found)
                    {
                        Note($"рецепт «{group.Key}» не найден ни в пресете «{preset.Name}», "
                            + $"ни в каталоге — профиль не создан, имён затронуто {domains.Count}");
                    }

                    // Беда особого рода, и дороже предыдущей. Шаги известны,
                    // но приём объявлен в модуле, которого пресет не подключает:
                    // winws2 на такое отвечает «desync function does not exist»
                    // и не поднимается вовсе — то есть один рецепт оставляет
                    // без десинка все имена разом.
                    //
                    // Поэтому профиль не выпускается, а не выпускается сломанным.
                    else if (recipe.MissingModules.Count > 0)
                    {
                        Note($"рецепт «{group.Key}» требует модулей, которых пресет "
                            + $"«{preset.Name}» не подключает: {string.Join(", ", recipe.MissingModules)}. "
                            + "Профиль не создан — иначе winws2 не запустился бы вовсе. "
                            + "Подключить их можно на вкладке «Десинк».");
                    }
                    else if (!recipe.Runnable)
                    {
                        var missing = new List<string>();
                        if (recipe.MissingBlobs.Count > 0)
                            missing.Add("образцов: " + string.Join(", ", recipe.MissingBlobs));
                        if (recipe.MissingFunctions.Count > 0)
                            missing.Add("функций Lua: " + string.Join(", ", recipe.MissingFunctions));

                        Note($"рецепт «{group.Key}» ссылается на отсутствующие в пресете «{preset.Name}» "
                            + $"{string.Join("; ", missing)}. "
                            + "Профиль не создан — иначе winws2 не запустился бы вовсе.");
                    }

                    IReadOnlyList<string> steps = !recipe.Runnable
                        ? []
                        : PresetCompanions.With(PresetCompanions.ForDomains(presetZones, domains), recipe.Steps);

                    // Домены с подобранным рецептом автонастройки YouTube/Discord уступают ей
                    // (отчёт NZ-511935, 14.12): иначе свой профиль стоял бы выше и глушил автонастройку.
                    int stripped = 0;
                    var effectiveDomains = steps.Count == 0
                        ? domains
                        : AutoTuneOverrides.FilterOwnDomains(domains, steps, autoTuneCovered, out stripped);

                    if (stripped > 0)
                    {
                        Note($"свой рецепт «{group.Key}» уступил автонастройке YouTube/Discord "
                            + $"для {stripped} имён (правило в «Маршрутах» сохранено)");
                    }

                    return (
                        Name: group.Key,
                        // Шаг YT FIX секции, которую профиль подменяет, — перед рецептом:
                        // без него свой рецепт для YouTube молча выключал YT FIX (11.11).
                        Steps: steps,
                        Domains: effectiveDomains,

                        // Порты берутся у секции, которую профиль подменяет.
                        // Свой профиль стоит первым и забирает имя себе,
                        // а значит обязан покрывать то же, что покрыла бы она.
                        Ports: (string?)PresetPorts.ForDomains(presetZones, effectiveDomains));
                })
                .ToList();

            var profiles = WinwsCommandLine.WriteOwnLists(groups).ToList();
            if (dohProfile is not null)
                profiles.Add(dohProfile);

            OwnDesyncLists.Write(profiles);
        }
        catch (Exception ex)
        {
            // Своя настройка не должна мешать сборке конфига: без неё
            // всё работает ровно так, как работало до неё, но сбой фиксируем в журнале.
            Note("свои профили десинка не собрались: " + ex.GetBaseException().Message);
            OwnDesyncLists.Write([]);
        }
    }

    /// <summary>
    /// Раскладывает правила по программам (<see cref="MatchKind.Process"/>) в списки <c>--applist</c>
    /// для <c>winws2</c>: прямой щит (весь TCP/UDP/ICMP), профили TCP-рецептов и UDP-/игровые профили.
    /// </summary>
    private static void WriteProcessDesync(AppSettings settings, RuleSet ruleSet, string? zapretRoot)
    {
        try
        {
            var directPrograms = new List<string>();
            var byRecipe = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var byUdpRecipe = new Dictionary<(string UdpId, bool IncludeGameFilterTcp), List<string>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool tunnelUp = settings.TunnelCarriesRoutes;

            foreach (var rule in ruleSet.Rules)
            {
                if (!rule.Enabled || rule.Off || rule.Match != MatchKind.Process)
                    continue;

                var entry = WinwsCommandLine.NormalizeAppListEntry(rule.Value);
                if (entry is null || !seen.Add(entry))
                    continue;

                if (rule.Mode == RoutingMode.Direct || (rule.Mode == RoutingMode.Proxy && !tunnelUp))
                {
                    directPrograms.Add(entry);
                }
                else if (rule.Mode == RoutingMode.Desync)
                {
                    if (!string.IsNullOrWhiteSpace(rule.Recipe))
                    {
                        var key = rule.Recipe.Trim();
                        if (!byRecipe.TryGetValue(key, out var list))
                        {
                            list = [];
                            byRecipe[key] = list;
                        }

                        list.Add(entry);
                    }

                    if (!string.IsNullOrWhiteSpace(rule.UdpRecipe))
                    {
                        var udpId = rule.UdpRecipe.Trim();
                        bool includeGfTcp = string.Equals(udpId, UdpRecipeCatalog.GameFilterId, StringComparison.OrdinalIgnoreCase)
                            && string.IsNullOrWhiteSpace(rule.Recipe);
                        var udpKey = (udpId.ToLowerInvariant(), includeGfTcp);

                        if (!byUdpRecipe.TryGetValue(udpKey, out var udpList))
                        {
                            udpList = [];
                            byUdpRecipe[udpKey] = udpList;
                        }

                        udpList.Add(entry);
                    }
                }
            }

            if (directPrograms.Count == 0 && byRecipe.Count == 0 && byUdpRecipe.Count == 0)
            {
                ProcessDesyncLists.Write(WinwsCommandLine.WriteProcessLists([], []));
                return;
            }

            var resolvedGroups = new List<(string Name, IReadOnlyList<string> Steps, IReadOnlyList<string> Programs)>();
            var resolvedUdpGroups = new List<(UdpRecipe Recipe, bool IncludeGameFilterTcp, IReadOnlyList<string> Programs, bool WithQuicUpgrade)>();

            ZapretPreset? loadedPreset = null;
            IReadOnlyDictionary<string, string>? providers = null;
            bool needPreset = byRecipe.Count > 0
                || byUdpRecipe.Keys.Any(k => UdpRecipeCatalog.Find(k.UdpId)?.OptionalQuicUpgrade == true);

            if (needPreset)
            {
                ZapretPaths? paths = null;
                try
                {
                    paths = ZapretPaths.Discover();
                    if (paths is not null)
                        providers = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory));
                }
                catch (Exception)
                {
                }

                if (settings.OrchestraActive)
                {
                    loadedPreset = NetZapret.Zapret.Orchestra.OrchestraCommandLine.CreateSyntheticPreset(
                        zapretRoot ?? paths?.Root ?? AppPaths.ProgramDirectory);
                }
                else if (settings.PresetName is { } name && ZapretPaths.FindPreset(name) is { } presetPath)
                {
                    loadedPreset = YoutubeAddon.Apply(new PresetReader().Load(presetPath), settings.Youtube, zapretRoot, providers);
                    loadedPreset = DiscordAddon.Apply(loadedPreset, settings.Discord, zapretRoot, providers);
                }
            }

            if (byRecipe.Count > 0 && loadedPreset is not null)
            {
                foreach (var (recipeName, programs) in byRecipe)
                {
                    var recipe = RecipeResolver.Find(loadedPreset, recipeName, providers);

                    if (!recipe.Found)
                    {
                        Note($"рецепт программы «{recipeName}» не найден ни в пресете «{loadedPreset.Name}», "
                            + $"ни в каталоге — профиль не создан ({string.Join(", ", programs)})");
                        continue;
                    }

                    if (recipe.MissingModules.Count > 0)
                    {
                        Note($"рецепт программы «{recipeName}» требует модулей, которых пресет «{loadedPreset.Name}» "
                            + $"не подключает: {string.Join(", ", recipe.MissingModules)} — профиль не создан");
                        continue;
                    }

                    if (!recipe.Runnable)
                    {
                        Note($"рецепт программы «{recipeName}» несовместим с пресетом «{loadedPreset.Name}» — профиль не создан");
                        continue;
                    }

                    resolvedGroups.Add((recipeName, recipe.Steps, programs));
                }
            }

            bool hasQuicUpgrade = UdpRecipeCatalog.HasQuicUpgrade(loadedPreset);

            foreach (var ((udpId, includeGfTcp), programs) in byUdpRecipe)
            {
                var udpRecipe = UdpRecipeCatalog.Find(udpId);
                if (udpRecipe is null)
                {
                    Note($"UDP-рецепт программы «{udpId}» не найден в каталоге — профиль не создан ({string.Join(", ", programs)})");
                    continue;
                }

                resolvedUdpGroups.Add((udpRecipe, includeGfTcp, programs, hasQuicUpgrade));
            }

            ProcessDesyncLists.Write(WinwsCommandLine.WriteProcessLists(
                directPrograms,
                resolvedGroups,
                byUdpRecipe: resolvedUdpGroups));
        }
        catch (Exception ex)
        {
            Note("программные списки десинка (--applist) не собрались: " + ex.GetBaseException().Message);
            ProcessDesyncLists.Write(new ProcessDesyncConfig());
        }
    }

    /// <summary>
    /// Раскладывает адресные правила (<see cref="MatchKind.IpSet"/>) в режиме десинка с выбранными
    /// TCP- и/или UDP-/игровыми рецептами в файлы <c>runtime/desync-ipsets/</c> для <c>winws2 --ipset</c>.
    /// </summary>
    private static void WriteIpSetDesync(AppSettings settings, RuleSet ruleSet, string? zapretRoot)
    {
        try
        {
            var byRecipe = new Dictionary<string, (List<string> Cidrs, List<string> Sources)>(StringComparer.OrdinalIgnoreCase);
            var byUdpRecipe = new Dictionary<(string UdpId, bool IncludeGameFilterTcp), (List<string> Cidrs, List<string> Sources)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rule in ruleSet.Rules)
            {
                if (!rule.Enabled || rule.Off || rule.Match != MatchKind.IpSet)
                    continue;

                var listKey = rule.Value.Replace('\\', '/').Trim();
                if (listKey.Length == 0 || !seen.Add(listKey))
                    continue;

                if (rule.Mode != RoutingMode.Desync)
                    continue;

                bool hasTcp = !string.IsNullOrWhiteSpace(rule.Recipe);
                bool hasUdp = !string.IsNullOrWhiteSpace(rule.UdpRecipe);
                if (!hasTcp && !hasUdp)
                    continue;

                var cidrs = AddressListReader.Expand([rule.Value], zapretRoot, out _);
                if (cidrs.Count == 0)
                    continue;

                var sourceName = Path.GetFileName(rule.Value.Replace('\\', '/'));

                if (hasTcp)
                {
                    var key = rule.Recipe!.Trim();
                    if (!byRecipe.TryGetValue(key, out var bucket))
                    {
                        bucket = ([], []);
                        byRecipe[key] = bucket;
                    }

                    bucket.Cidrs.AddRange(cidrs);
                    if (!string.IsNullOrWhiteSpace(sourceName))
                        bucket.Sources.Add(sourceName);
                }

                if (hasUdp)
                {
                    var udpId = rule.UdpRecipe!.Trim();
                    bool includeGfTcp = string.Equals(udpId, UdpRecipeCatalog.GameFilterId, StringComparison.OrdinalIgnoreCase)
                        && !hasTcp;
                    var udpKey = (udpId.ToLowerInvariant(), includeGfTcp);

                    if (!byUdpRecipe.TryGetValue(udpKey, out var udpBucket))
                    {
                        udpBucket = ([], []);
                        byUdpRecipe[udpKey] = udpBucket;
                    }

                    udpBucket.Cidrs.AddRange(cidrs);
                    if (!string.IsNullOrWhiteSpace(sourceName))
                        udpBucket.Sources.Add(sourceName);
                }
            }

            if (byRecipe.Count == 0 && byUdpRecipe.Count == 0)
            {
                IpSetDesyncLists.Write(WinwsCommandLine.WriteIpSetLists([]));
                return;
            }

            var resolvedGroups = new List<(string Name, IReadOnlyList<string> Steps, IReadOnlyList<string> Cidrs, IReadOnlyList<string> SourceLists)>();
            var resolvedUdpGroups = new List<(UdpRecipe Recipe, bool IncludeGameFilterTcp, IReadOnlyList<string> Cidrs, IReadOnlyList<string> SourceLists, bool WithQuicUpgrade)>();

            ZapretPreset? loadedPreset = null;
            IReadOnlyDictionary<string, string>? providers = null;
            bool needPreset = byRecipe.Count > 0
                || byUdpRecipe.Keys.Any(k => UdpRecipeCatalog.Find(k.UdpId)?.OptionalQuicUpgrade == true);

            if (needPreset)
            {
                ZapretPaths? paths = null;
                try
                {
                    paths = ZapretPaths.Discover();
                    if (paths is not null)
                        providers = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory));
                }
                catch (Exception)
                {
                }

                if (settings.OrchestraActive)
                {
                    loadedPreset = NetZapret.Zapret.Orchestra.OrchestraCommandLine.CreateSyntheticPreset(
                        zapretRoot ?? paths?.Root ?? AppPaths.ProgramDirectory);
                }
                else if (settings.PresetName is { } name && ZapretPaths.FindPreset(name) is { } presetPath)
                {
                    loadedPreset = YoutubeAddon.Apply(new PresetReader().Load(presetPath), settings.Youtube, zapretRoot, providers);
                    loadedPreset = DiscordAddon.Apply(loadedPreset, settings.Discord, zapretRoot, providers);
                }
            }

            if (byRecipe.Count > 0 && loadedPreset is not null)
            {
                foreach (var (recipeName, (cidrs, sources)) in byRecipe)
                {
                    var recipe = RecipeResolver.Find(loadedPreset, recipeName, providers);

                    if (!recipe.Found)
                    {
                        Note($"TCP-рецепт списка адресов «{recipeName}» не найден ни в пресете «{loadedPreset.Name}», "
                            + $"ни в каталоге — профиль не создан ({string.Join(", ", sources.Distinct(StringComparer.OrdinalIgnoreCase))})");
                        continue;
                    }

                    if (recipe.MissingModules.Count > 0)
                    {
                        Note($"TCP-рецепт списка адресов «{recipeName}» требует модулей, которых пресет «{loadedPreset.Name}» "
                            + $"не подключает: {string.Join(", ", recipe.MissingModules)} — профиль не создан");
                        continue;
                    }

                    if (!recipe.Runnable)
                    {
                        Note($"TCP-рецепт списка адресов «{recipeName}» несовместим с пресетом «{loadedPreset.Name}» — профиль не создан");
                        continue;
                    }

                    resolvedGroups.Add((recipeName, recipe.Steps, cidrs, sources));
                }
            }

            bool hasQuicUpgrade = UdpRecipeCatalog.HasQuicUpgrade(loadedPreset);

            foreach (var ((udpId, includeGfTcp), (cidrs, sources)) in byUdpRecipe)
            {
                var udpRecipe = UdpRecipeCatalog.Find(udpId);
                if (udpRecipe is null)
                {
                    Note($"UDP-рецепт списка адресов «{udpId}» не найден в каталоге — профиль не создан "
                        + $"({string.Join(", ", sources.Distinct(StringComparer.OrdinalIgnoreCase))})");
                    continue;
                }

                resolvedUdpGroups.Add((udpRecipe, includeGfTcp, cidrs, sources, hasQuicUpgrade));
            }

            IpSetDesyncLists.Write(WinwsCommandLine.WriteIpSetLists(
                resolvedGroups,
                byUdpRecipe: resolvedUdpGroups));
        }
        catch (Exception ex)
        {
            Note("адресные списки десинка (--ipset) не собрались: " + ex.GetBaseException().Message);
            IpSetDesyncLists.Write(new IpSetDesyncConfig());
        }
    }

    /// <summary>Пишет в журнал одну компактную строку с итогом компиляции DNS и размером <c>singbox.json</c>.</summary>
    private static void LogDnsCompileSummary(
        AppSettings settings,
        RuleSet? ruleSet,
        string compiledJson,
        long elapsedMs,
        string? localRouterAddress,
        bool dnsOnly,
        int? resolversCount = null)
    {
        try
        {
            var sizeKb = System.Text.Encoding.UTF8.GetByteCount(compiledJson) / 1024.0;
            string modeDesc;
            if (settings.UseRouterDns)
                modeDesc = $"роутер {settings.RouterDnsAddress}:53";
            else if (settings.DnsCryptActive is { } crypt)
                modeDesc = $"dnscrypt ({DnsCrypt.Describe(crypt).Title})";
            else if (settings.ModDnsActive is { } mod)
                modeDesc = $"мод «{mod.Name}» ({mod.ProtocolLabel})";
            else if (dnsOnly)
                modeDesc = $"только DNS · {settings.EffectiveDirectDnsServer}";
            else if (settings.Mode == OperatingMode.ProxyStrict && settings.EffectiveDnsMode == DnsMode.Split)
                modeDesc = $"ProxyStrict → туннельный ({settings.EffectiveTunnelDnsServer})";
            else if (settings.EffectiveDnsMode == DnsMode.Split)
                modeDesc = $"Split-DNS (прямой={settings.EffectiveDirectDnsServer}, туннель={settings.EffectiveTunnelDnsServer}, десинк={DnsModes.DesyncWord(settings.DesyncDnsVia)})";
            else if (settings.EffectiveDnsMode == DnsMode.Tunnel)
                modeDesc = $"через туннель ({settings.EffectiveTunnelDnsServer})";
            else
                modeDesc = $"напрямую ({settings.EffectiveDirectDnsServer})";

            var extras = new List<string>();
            if (resolversCount is { } rc)
                extras.Add($"перехват резолверов Windows={rc}");
            if (!dnsOnly)
            {
                extras.Add(localRouterAddress is not null
                    ? $"лок. зоны→роутер {localRouterAddress}"
                    : "лок. зоны→NXDOMAIN");
            }

            if (ruleSet is not null)
            {
                int ruleDnsCount = ruleSet.Rules.Count(r => r.Enabled && !r.Off && !string.IsNullOrWhiteSpace(r.Dns)
                    && r.Match is MatchKind.Domain or MatchKind.HostList);
                if (ruleDnsCount > 0)
                    extras.Add(settings.IgnoreRouteDns ? $"точечных dns: {ruleDnsCount} (игнорируются)" : $"точечных dns: {ruleDnsCount}");
            }

            if (settings.AllowPlaintextTcpFallback)
                extras.Add("TCP:53=да");
            extras.Add($"singbox.json {sizeKb:0.0} КБ за {elapsedMs} мс");

            SupervisorJournal.Write("DNS", $"{modeDesc}; {string.Join(", ", extras)}");
        }
        catch (Exception)
        {
        }
    }

    private static void LogDohDesyncSummary(
        bool enabled,
        string presetName,
        IReadOnlyList<DohEndpoint> targets,
        OwnDesyncProfile? profile)
    {
        try
        {
            if (!enabled)
            {
                SupervisorJournal.Write("DNS", "авто-десинк прямого DoH: выключен в настройках");
                return;
            }

            var (domains, ports) = DohDesync.CollectTargets(targets);
            if (profile is not null)
            {
                var sample = string.Join(", ", domains.Take(6)) + (domains.Count > 6 ? "…" : string.Empty);
                SupervisorJournal.Write("DNS", $"авто-десинк прямого DoH: {domains.Count} SNI ({sample}), порты {ports}");
            }
            else if (domains.Count == 0)
            {
                SupervisorJournal.Write("DNS", "авто-десинк прямого DoH: зарубежных DoH-целей нет (российский, локальный или туннельный резолвер)");
            }
            else
            {
                SupervisorJournal.Write("DNS", $"авто-десинк прямого DoH: не удалось подобрать рабочий рецепт в пресете «{presetName}» — профиль не создан");
            }
        }
        catch (Exception)
        {
        }
    }

    public sealed record MappedModExits(
        IReadOnlyList<ProxyServer> Servers,
        string? PreferredTag,
        IReadOnlyList<string> BypassProcessNames,
        IReadOnlyList<string> BypassIps,
        IReadOnlyList<string> BypassDomains);

    /// <summary>
    /// Переводит выходы транспортных модов в <see cref="ProxyServer"/> (SOCKS5)
    /// и разделяет их списки обхода на имена процессов, IP/подсети и домены.
    /// </summary>
    public static MappedModExits MapModExits(
        IReadOnlyList<EngineModTunnelExit> exits,
        IEnumerable<string>? takenTags = null)
    {
        if (exits.Count == 0)
            return new MappedModExits([], null, [], [], []);

        var servers = new List<ProxyServer>(exits.Count);
        var processes = new List<string>();
        var ips = new List<string>();
        var domains = new List<string>();
        var usedTags = new HashSet<string>(takenTags ?? [], StringComparer.OrdinalIgnoreCase);
        string? preferred = null;

        foreach (var exit in exits)
        {
            // При совпадении тега с сервером подписки заранее разводим имя выхода мода,
            // чтобы PreferredTag и защита от отсева указывали именно на выход мода.
            var tag = exit.Tag;
            for (int suffix = 2; !usedTags.Add(tag); suffix++)
                tag = $"{exit.Tag} #{suffix}";

            servers.Add(new ProxyServer
            {
                Protocol = ProxyProtocol.Socks,
                SocksVersion = "5",
                Tag = tag,
                Description = string.IsNullOrWhiteSpace(exit.Name) ? null : exit.Name.Trim(),
                Host = exit.Host,
                Port = (ushort)exit.Port,
                Credential = exit.Username ?? string.Empty,
                Password = exit.Password,
            });

            if (preferred is null && exit.PreferByDefault)
                preferred = tag;

            if (exit.BypassProcessNames is not null)
            {
                foreach (var proc in exit.BypassProcessNames)
                {
                    if (!string.IsNullOrWhiteSpace(proc))
                        processes.Add(proc.Trim());
                }
            }

            if (exit.BypassHosts is not null)
            {
                var (splitIps, splitDomains) = CustomDnsResolvers.SplitBypassHosts(exit.BypassHosts);
                ips.AddRange(splitIps);
                domains.AddRange(splitDomains);
            }
        }

        return new MappedModExits(
            servers,
            preferred,
            processes.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            ips.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            domains.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    internal sealed record ResolvedModProtocols(
        IReadOnlyList<ProxyServer> Servers,
        IReadOnlySet<string> ActiveTags,
        IReadOnlyDictionary<string, IReadOnlyList<EngineModActiveKey>> ActiveByScheme,
        IReadOnlyList<string> BypassProcessNames,
        IReadOnlyList<string> BypassIps,
        IReadOnlyList<string> BypassDomains,
        IReadOnlyList<int> AllocatedPorts,
        int InactiveCount);

    /// <summary>
    /// Отбирает только реально задействованные ключи пользовательских протоколов модов
    /// (<see cref="ProxyServer.CustomProtocolScheme"/>) и распределяет для них локальные порты SOCKS5.
    /// Невыбранные ключи исключаются из конфига и не поднимают фоновые процессы.
    /// </summary>
    internal static ResolvedModProtocols ResolveActiveModProtocolServers(
        IReadOnlyList<ProxyServer> baseServers,
        string? preferredServerTag,
        RuleSet ruleSet,
        IReadOnlyList<ServerPool> pools,
        string? localProxyServer,
        IReadOnlyList<string> autoPickExcluded,
        int standaloneModExitCount,
        Func<string, bool> isProtocolIncludedInAutoPick,
        IEnumerable<int>? reservedPorts = null)
    {
        if (!baseServers.Any(s => s.CustomProtocolScheme is not null))
        {
            return new ResolvedModProtocols(
                baseServers,
                new HashSet<string>(StringComparer.Ordinal),
                EmptyActiveProtocolKeys,
                [],
                [],
                [],
                [],
                0);
        }

        var explicitTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedPoolIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectServerRef(string? serverRef)
        {
            if (string.IsNullOrWhiteSpace(serverRef))
                return;

            var trimmed = serverRef.Trim();
            if (ServerPools.IdOf(trimmed) is { } poolId)
                referencedPoolIds.Add(poolId);
            else if (!string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
                explicitTags.Add(trimmed);
        }

        CollectServerRef(preferredServerTag);
        CollectServerRef(ruleSet.DefaultServer);
        CollectServerRef(localProxyServer);

        foreach (var rule in ruleSet.Rules)
        {
            if (rule.Enabled && !rule.Off && rule.Mode == RoutingMode.Proxy)
                CollectServerRef(rule.Server);
        }

        foreach (var pool in pools)
        {
            if (!referencedPoolIds.Contains(pool.Id))
                continue;

            if (!string.IsNullOrWhiteSpace(pool.Preferred))
            {
                explicitTags.Add(pool.Preferred.Trim());
            }
            else
            {
                foreach (var tag in pool.Servers)
                {
                    if (!string.IsNullOrWhiteSpace(tag))
                        explicitTags.Add(tag.Trim());
                }
            }
        }

        int regularCount = baseServers.Count(s => s.CustomProtocolScheme is null);
        bool noOtherExits = regularCount == 0 && standaloneModExitCount == 0;
        var excluded = autoPickExcluded.ToHashSet(StringComparer.Ordinal);
        bool anyCustomNotExcluded = baseServers.Any(s =>
            s.CustomProtocolScheme is not null && !excluded.Contains(s.Tag));

        var usedPorts = new HashSet<int>(reservedPorts ?? []);
        var keptServers = new List<ProxyServer>(baseServers.Count);
        var activeTags = new HashSet<string>(StringComparer.Ordinal);
        var activeByScheme = new Dictionary<string, List<EngineModActiveKey>>(StringComparer.OrdinalIgnoreCase);
        var processes = new List<string>();
        var ips = new List<string>();
        var domains = new List<string>();
        var allocatedPorts = new List<int>();
        int inactiveCount = 0;

        foreach (var server in baseServers)
        {
            var scheme = server.CustomProtocolScheme;
            if (scheme is null)
            {
                keptServers.Add(server);
                continue;
            }

            bool isExplicit = explicitTags.Contains(server.Tag);
            bool inAutoPick = string.IsNullOrWhiteSpace(preferredServerTag)
                && !excluded.Contains(server.Tag)
                && isProtocolIncludedInAutoPick(scheme);
            bool fallbackSole = noOtherExits
                && (!excluded.Contains(server.Tag) || !anyCustomNotExcluded);

            if (!isExplicit && !inAutoPick && !fallbackSole)
            {
                inactiveCount++;
                continue;
            }

            int assignedPort = AllocateModLocalPort(server.Port, usedPorts);
            usedPorts.Add(assignedPort);
            allocatedPorts.Add(assignedPort);

            var effective = assignedPort == server.Port
                ? server
                : server with { Port = (ushort)assignedPort };

            keptServers.Add(effective);
            activeTags.Add(effective.Tag);

            foreach (var proc in effective.CustomBypassProcessNames)
            {
                if (!string.IsNullOrWhiteSpace(proc))
                    processes.Add(proc.Trim());
            }

            var (protoIps, protoDomains) = CustomDnsResolvers.SplitBypassHosts(effective.CustomBypassHosts);
            ips.AddRange(protoIps);
            domains.AddRange(protoDomains);

            if (!string.IsNullOrWhiteSpace(effective.CustomRawKey))
            {
                if (!activeByScheme.TryGetValue(scheme, out var list))
                {
                    list = [];
                    activeByScheme[scheme] = list;
                }

                list.Add(new EngineModActiveKey(
                    effective.Tag,
                    effective.CustomRawKey,
                    assignedPort,
                    string.IsNullOrEmpty(effective.Credential) ? null : effective.Credential,
                    effective.Password));
            }
        }

        var readonlyByScheme = activeByScheme.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<EngineModActiveKey>)kv.Value,
            StringComparer.OrdinalIgnoreCase);

        return new ResolvedModProtocols(
            keptServers,
            activeTags,
            readonlyByScheme,
            processes.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            ips.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            domains.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            allocatedPorts,
            inactiveCount);
    }

    private static int AllocateModLocalPort(int preferredPort, HashSet<int> usedPorts)
    {
        int start = preferredPort is >= 1024 and <= 65535 ? preferredPort : 10818;

        for (int offset = 0; offset < 50000; offset++)
        {
            int candidate = start + offset;
            if (candidate > 65535)
                candidate = 1024 + (candidate - 65536);

            if (!usedPorts.Contains(candidate))
                return candidate;
        }

        return start;
    }

    internal sealed record ResolvedModDns(
        CustomDnsResolver? Active,
        IReadOnlyList<string> BypassProcessNames,
        IReadOnlyList<string> BypassIps,
        IReadOnlyList<string> BypassDomains,
        int? ReservedPort);

    /// <summary>
    /// Разбирает выбранный пользователем DNS-резолвер от мода (если он активен)
    /// и подготавливает его списки обхода TUN и зарезервированный локальный порт.
    /// </summary>
    internal static ResolvedModDns ResolveActiveModDns(AppSettings settings)
    {
        if (settings.ModDnsActive is not { } active)
            return new ResolvedModDns(null, [], [], [], null);

        var (ips, domains) = CustomDnsResolvers.SplitBypassHosts(active.BypassHosts);
        int? reservedPort = active.IsLoopback && active.Port is >= 1 and <= 65535 ? active.Port : null;

        return new ResolvedModDns(
            active,
            active.BypassProcessNames,
            ips,
            domains,
            reservedPort);
    }

    private static void Note(string message) => SupervisorJournal.Write("конфиг", message);
}

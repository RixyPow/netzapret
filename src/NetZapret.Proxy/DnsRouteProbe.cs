using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using NetZapret.Core;
using NetZapret.Core.Rules;

namespace NetZapret.Proxy;

/// <summary>Кандидат DNS для пробы автоподбора маршрута.</summary>
/// <param name="RuleDns">Значение поля <c>dns:</c> в правиле (<c>direct</c>, <c>tunnel</c>, <c>router</c>, <c>direct:&lt;ip&gt;</c>).</param>
/// <param name="Label">Понятное имя для хода подбора и итога.</param>
/// <param name="DohAddress">IP-адрес DoH-сервера; <c>null</c> — для <c>router</c>.</param>
/// <param name="DohName">Имя в сертификате DoH (SNI / Host).</param>
/// <param name="DohPath">Путь DoH (<c>/dns-query</c>).</param>
/// <param name="ViaTunnel">Спрашивать DoH через туннель (<c>health-in</c>), а не напрямую.</param>
/// <param name="IsRouter">Локальный DNS роутера по UDP:53 (допускает частные LAN-адреса).</param>
/// <param name="RouterAddress">IPv4 роутера в LAN для <see cref="IsRouter"/>.</param>
public sealed record DnsProbeCandidate(
    string RuleDns,
    string Label,
    string? DohAddress,
    string? DohName,
    string? DohPath,
    bool ViaTunnel,
    bool IsRouter = false,
    string? RouterAddress = null);

/// <summary>Сработавший кандидат DNS: какой резолвер отдал рабочий IP и чем ответила полная проверка.</summary>
public sealed record DnsProbeMatch(
    string RuleDns,
    string Label,
    string Address,
    TargetReport Report);

/// <summary>Итог пробы разных DNS для одного домена.</summary>
/// <param name="Match">Первый резолвер, чей новый адрес прошёл полную проверку; <c>null</c> — ни один не открыл.</param>
/// <param name="CandidatesQueried">Сколько резолверов опросили.</param>
/// <param name="NewAddressesTried">Сколько новых уникальных IP проверили полным соединением.</param>
/// <param name="Details">Диагностические строки по каждому кандидату и проверенному IP (для <c>site-fix.log</c>).</param>
/// <param name="DesyncCandidates">
/// Новые TCP-живые адреса, на которых рукопожатие сорвалось или поток замёрз — кандидаты
/// для комбинированной пробы «другой DNS + десинк / рецепт» (<see cref="DnsRouteProbe.CanTryDesyncOn"/>).
/// </param>
public sealed record DnsProbeOutcome(
    DnsProbeMatch? Match,
    int CandidatesQueried,
    int NewAddressesTried,
    IReadOnlyList<string>? Details = null,
    IReadOnlyList<DnsProbeMatch>? DesyncCandidates = null);

/// <summary>
/// Подбор рабочего DNS-резолвера для конкретного домена (для автоподбора <c>SiteFixer</c>).
/// </summary>
/// <remarks>
/// <para>
/// Зачем это нужно при разных симптомах:
/// </para>
/// <list type="bullet">
///   <item>
///     <see cref="BlockKind.Dns"/> / <see cref="BlockKind.Sinkhole"/> — текущий резолвер не находит
///     имя, отдаёт заглушку <c>127.0.0.1</c>/<c>0.0.0.0</c> (гео-отказ CDN по ECS, например
///     <c>image.tmdb.org</c> у Google против рабочего IP у Cloudflare — замер 30.08, либо
///     фильтрующий DNS вроде AdGuard/Quad9-filter) или мёртвый узел.
///   </item>
///   <item>
///     <see cref="BlockKind.Full"/> / <see cref="BlockKind.HttpsPort"/> / <see cref="BlockKind.TlsByAddress"/> /
///     <see cref="BlockKind.GeoBlock"/> / <see cref="BlockKind.Forbidden"/> /
///     <see cref="BlockKind.Stall"/> / <see cref="BlockKind.TlsWhiteOnly"/> / <see cref="BlockKind.LongHello"/> —
///     разные резолверы (без ECS, с ECS, российский, через туннель) могут вернуть другой узел CDN
///     в незаблокированной подсети без заморозки и без гео-отказа.
///   </item>
/// </list>
/// <para>
/// Посредники (<see cref="DnsGroup.Intermediary"/>) сюда намеренно не входят: их прокси-адреса
/// ломаются под десинком и требуют пина в hosts со щитом и 6-часовой автозаменой (<c>RouteTry.RelayPin</c>).
/// Каждый найденный новый IP проверяется полной пробой <see cref="BlockCheck.CheckAtAsync"/>
/// (TCP + TLS + HTTP + данные + проверка на гео-отказ и 403), а не только открытым портом 443.
/// </para>
/// </remarks>
public static class DnsRouteProbe
{
    /// <summary>
    /// Короткий разнородный набор быстрых чистых DoH-резолверов для первой волны:
    /// без ECS (Cloudflare, Quad9 без фильтра), с ECS (Google), российский (Yandex) и независимый (ControlD без фильтра).
    /// </summary>
    public static IReadOnlyList<string> CuratedCleanAddresses { get; } =
    [
        "1.1.1.1",
        "9.9.9.10",
        "8.8.4.4",
        "77.88.8.8",
        "76.76.2.0",
    ];

    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan TunnelQueryTimeout = TimeSpan.FromSeconds(4);

    /// <summary>Базовый максимум уникальных новых IP на одну волну, чтобы не затягивать подбор.</summary>
    private const int MaxIpChecksPerWave = 6;

    /// <summary>Лимит параллельных DoH-запросов в волне (без залпа по всему расширенному каталогу).</summary>
    private const int MaxParallelQueries = 6;

    /// <summary>
    /// Годится ли новый адрес от другого DNS для пробы «другой DNS + десинк (пресет или рецепт)»:
    /// TCP встал, но рукопожатие сорвалось или поток замёрз (не отказ сайта, не стена робота и не закрытый порт).
    /// </summary>
    public static bool CanTryDesyncOn(TargetReport report) =>
        report.Tcp.Ok
        && !report.BehindBotWall
        && report.Kind is BlockKind.TlsDpi or BlockKind.Stall or BlockKind.TlsWhiteOnly;

    /// <summary>
    /// Собирает списки кандидатов DNS (быстрая первая волна и расширенный запас для <c>Dns</c>/<c>Sinkhole</c>).
    /// </summary>
    public static (IReadOnlyList<DnsProbeCandidate> Primary, IReadOnlyList<DnsProbeCandidate> Extended) BuildCandidates(
        AppSettings settings,
        RoutingMode route,
        BlockKind kind,
        string? routerAddress = null,
        string? currentRuleDns = null)
    {
        var (activeAddress, activeViaTunnel, activeRuleDns) = ActiveDnsFor(settings, route, currentRuleDns);
        var primary = new List<DnsProbeCandidate>();
        var seenRuleDns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDirectAddr = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(activeRuleDns))
            seenRuleDns.Add(activeRuleDns);

        if (!activeViaTunnel
            && !string.Equals(activeRuleDns, DnsProfiles.Router, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(activeAddress))
        {
            seenDirectAddr.Add(activeAddress);
        }

        void AddCandidate(DnsProbeCandidate candidate)
        {
            if (!seenRuleDns.Add(candidate.RuleDns))
                return;

            if (!candidate.ViaTunnel && !candidate.IsRouter && !string.IsNullOrWhiteSpace(candidate.DohAddress))
                seenDirectAddr.Add(candidate.DohAddress);

            primary.Add(candidate);
        }

        // 1. Встроенные роли (не добавляют лишних серверов в singbox.json):
        // если сейчас имя идёт не через настроенный прямой DNS — пробуем прямой;
        // если сейчас не через настроенный туннельный и туннель живой — пробуем туннельный через health-in.
        // Для ролей пользователя разрешаем и фильтрующие / собственные DoH (Quad9, AdGuard, 1.1.1.2).
        var directSrv = DoHProviderForRole(settings.EffectiveDirectDnsServer);
        var tunnelSrv = DoHProviderForRole(settings.EffectiveTunnelDnsServer);

        if (directSrv is not null
            && !seenRuleDns.Contains(DnsProfiles.Direct)
            && !seenDirectAddr.Contains(directSrv.TlsAddress!))
        {
            AddCandidate(new DnsProbeCandidate(
                DnsProfiles.Direct,
                $"прямой DNS ({directSrv.Name} · {directSrv.TlsAddress})",
                directSrv.TlsAddress,
                directSrv.TlsName,
                directSrv.DohPath,
                ViaTunnel: false));
        }

        if (settings.NeedsProxy
            && settings.TunnelCarriesRoutes
            && tunnelSrv is not null
            && !seenRuleDns.Contains(DnsProfiles.Tunnel)
            && (!activeViaTunnel || !string.Equals(activeAddress, tunnelSrv.TlsAddress, StringComparison.OrdinalIgnoreCase)))
        {
            AddCandidate(new DnsProbeCandidate(
                DnsProfiles.Tunnel,
                $"туннельный DNS ({tunnelSrv.Name} · {tunnelSrv.TlsAddress})",
                tunnelSrv.TlsAddress,
                tunnelSrv.TlsName,
                tunnelSrv.DohPath,
                ViaTunnel: true));
        }

        // 2. Локальный DNS роутера — только при BlockKind.Dns (внутренние/провайдерские домены,
        // которых нет в публичном DNS) и если роутер ещё не стоит активным DNS.
        if (kind == BlockKind.Dns
            && !settings.UseRouterDns
            && !seenRuleDns.Contains(DnsProfiles.Router)
            && RouterDnsSettings.TryNormalize(routerAddress ?? settings.RouterDnsAddress, out var cleanRouter))
        {
            AddCandidate(new DnsProbeCandidate(
                DnsProfiles.Router,
                $"DNS роутера ({cleanRouter})",
                DohAddress: null,
                DohName: null,
                DohPath: null,
                ViaTunnel: false,
                IsRouter: true,
                RouterAddress: cleanRouter));
        }

        // 3. Разнородная пятёрка чистых DoH-резолверов (напрямую).
        foreach (var addr in CuratedCleanAddresses)
        {
            if (seenDirectAddr.Contains(addr))
                continue;

            var provider = CanonicalDoHProvider(addr);
            if (provider is null)
                continue;

            var ruleDns = DnsProfiles.MakeCustom(provider.TlsAddress!, viaTunnel: false);
            if (ruleDns is null)
                continue;

            AddCandidate(new DnsProbeCandidate(
                ruleDns,
                $"{provider.Name} ({provider.TlsAddress})",
                provider.TlsAddress,
                provider.TlsName,
                provider.DohPath,
                ViaTunnel: false));
        }

        // 4. Расширенный запас из всего каталога (без посредников/фильтров-прокси) —
        // только когда проблема явно в DNS (BlockKind.Dns или BlockKind.Sinkhole).
        var extended = new List<DnsProbeCandidate>();
        if (kind is BlockKind.Dns or BlockKind.Sinkhole)
        {
            foreach (var provider in DnsSurvey.All)
            {
                if (!IsCleanDirectDoH(provider) || seenDirectAddr.Contains(provider.TlsAddress!))
                    continue;

                if (DnsProfiles.MakeCustom(provider.TlsAddress!, viaTunnel: false) is not { } ruleDns
                    || !seenRuleDns.Add(ruleDns))
                {
                    continue;
                }

                seenDirectAddr.Add(provider.TlsAddress!);
                extended.Add(new DnsProbeCandidate(
                    ruleDns,
                    $"{provider.Name} ({provider.TlsAddress})",
                    provider.TlsAddress,
                    provider.TlsName,
                    provider.DohPath,
                    ViaTunnel: false));
            }
        }

        return (primary, extended);
    }

    /// <summary>
    /// Определяет, какой DNS-адрес, путь и ключ правила сейчас обслуживают этот маршрут
    /// (с учётом точечного <c>dns:</c> в действующем правиле, если он активен).
    /// </summary>
    internal static (string? Address, bool ViaTunnel, string? RuleDns) ActiveDnsFor(
        AppSettings settings,
        RoutingMode route,
        string? currentRuleDns = null)
    {
        if (settings.UseRouterDns)
            return (settings.RouterDnsAddress, false, DnsProfiles.Router);

        // В «Десинке» без DNS-движка (и под локальным DNSCrypt / loopback-модом)
        // sing-box не перехватывает DNS, поэтому прямой DoH из настроек не является активным.
        if ((!settings.NeedsProxy && !settings.NeedsDnsEngine)
            || settings.DnsCryptActive is not null
            || settings.ModDnsActive is { IsLoopback: true })
        {
            return (null, false, null);
        }

        bool routeDnsActive = (settings.NeedsProxy || settings.NeedsDnsEngine)
            && !settings.IgnoreRouteDns
            && settings.DnsCryptActive is null
            && settings.ModDnsActive is not { IsLoopback: true };

        if (routeDnsActive && DnsProfiles.NormalizeId(currentRuleDns) is { } ruleDns)
        {
            if (ruleDns == DnsProfiles.Direct)
                return (CanonicalAddress(settings.EffectiveDirectDnsServer), false, DnsProfiles.Direct);

            if (ruleDns == DnsProfiles.Tunnel && settings.NeedsProxy && settings.TunnelCarriesRoutes)
                return (CanonicalAddress(settings.EffectiveTunnelDnsServer), true, DnsProfiles.Tunnel);

            if (ruleDns == DnsProfiles.Router)
                return (settings.RouterDnsAddress, false, DnsProfiles.Router);

            if (DnsProfiles.TryParseCustom(ruleDns, out var customServer, out var customViaTunnel))
            {
                bool viaTunnel = customViaTunnel && settings.NeedsProxy && settings.TunnelCarriesRoutes;
                return (CanonicalAddress(customServer), viaTunnel, ruleDns);
            }

            if (DnsProfiles.Find(settings.DnsProfiles, ruleDns) is { } profile)
            {
                bool viaTunnel = profile.ViaTunnel && settings.NeedsProxy && settings.TunnelCarriesRoutes;
                return (CanonicalAddress(profile.Server), viaTunnel, ruleDns);
            }
        }

        bool isDesyncOnly = !settings.NeedsProxy && settings.NeedsDesync;
        if (isDesyncOnly || settings.EffectiveDnsMode == DnsMode.Direct)
            return (CanonicalAddress(settings.EffectiveDirectDnsServer), false, DnsProfiles.Direct);

        if (settings.EffectiveDnsMode == DnsMode.Tunnel)
            return (CanonicalAddress(settings.EffectiveTunnelDnsServer), true, DnsProfiles.Tunnel);

        bool desyncTunnel = route == RoutingMode.Desync && settings.DesyncDnsVia == DesyncDnsRoute.Tunnel;
        if (route == RoutingMode.Proxy || desyncTunnel)
            return (CanonicalAddress(settings.EffectiveTunnelDnsServer), true, DnsProfiles.Tunnel);

        return (CanonicalAddress(settings.EffectiveDirectDnsServer), false, DnsProfiles.Direct);
    }

    /// <summary>
    /// Опрашивает кандидатов DNS и проверяет уникальные новые адреса полной пробой <see cref="BlockCheck.CheckAtAsync"/>.
    /// </summary>
    public static async Task<DnsProbeOutcome> ProbeAsync(
        string host,
        BlockKind kind,
        IEnumerable<string> deadAddresses,
        AppSettings settings,
        RoutingMode route,
        string? routerAddress,
        CancellationToken cancellationToken,
        string? currentRuleDns = null)
    {
        var (primary, extended) = BuildCandidates(settings, route, kind, routerAddress, currentRuleDns);
        if (primary.Count == 0 && extended.Count == 0)
            return new(null, 0, 0, ["dns-проба: нет кандидатов (текущий резолвер уже покрывает список)"]);

        var dead = new HashSet<string>(deadAddresses.Where(a => !string.IsNullOrWhiteSpace(a)), StringComparer.OrdinalIgnoreCase);
        var checkedIps = new Dictionary<string, TargetReport>(StringComparer.OrdinalIgnoreCase);
        var details = new List<string>();
        var desyncCandidates = new List<DnsProbeMatch>();
        var desyncIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? nic = DnsSurvey.PhysicalInterface();

        var first = await ProbeWaveAsync(host, primary, dead, checkedIps, desyncCandidates, desyncIps, nic, details, wave: 1, cancellationToken)
            .ConfigureAwait(false);
        if (first is not null)
            return new(first, primary.Count, checkedIps.Count, details);

        if (extended.Count == 0)
            return new(null, primary.Count, checkedIps.Count, details, OrderDesyncCandidates(desyncCandidates));

        var second = await ProbeWaveAsync(host, extended, dead, checkedIps, desyncCandidates, desyncIps, nic, details, wave: 2, cancellationToken)
            .ConfigureAwait(false);
        return new(second, primary.Count + extended.Count, checkedIps.Count, details,
            second is null ? OrderDesyncCandidates(desyncCandidates) : null);
    }

    private static IReadOnlyList<DnsProbeMatch>? OrderDesyncCandidates(List<DnsProbeMatch> candidates) =>
        candidates.Count == 0
            ? null
            : candidates.OrderBy(c => c.Report.Kind == BlockKind.Stall ? 0 : 1).ToList();

    private static async Task<DnsProbeMatch?> ProbeWaveAsync(
        string host,
        IReadOnlyList<DnsProbeCandidate> candidates,
        HashSet<string> dead,
        Dictionary<string, TargetReport> checkedIps,
        List<DnsProbeMatch> desyncCandidates,
        HashSet<string> desyncIps,
        int? nic,
        List<string> details,
        int wave,
        CancellationToken cancellationToken)
    {
        if (candidates.Count == 0)
            return null;

        // Ограничиваем параллельность DoH-запросов, чтобы расширенная волна (15+ серверов)
        // не устраивала сетевой залп и не ловила таймауты на слабом канале.
        using var queryGate = new SemaphoreSlim(MaxParallelQueries, MaxParallelQueries);
        var answers = await Task.WhenAll(candidates.Select(async c =>
        {
            await queryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await QueryCandidateAsync(c, host, nic, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                queryGate.Release();
            }
        })).ConfigureAwait(false);

        int checksThisWave = 0;
        const int MaxChecksPerCandidate = 2;
        // В первой волне каждый резолвер (встроенные роли + 5 курируемых) должен получить
        // минимум одну пробу, чтобы последние (Yandex, ControlD) не оставались за лимитом.
        int maxWaveChecks = wave == 1 ? Math.Max(MaxIpChecksPerWave, candidates.Count) : MaxIpChecksPerWave;

        // Готовим отфильтрованный список новых IPv4 по каждому кандидату и опрашиваем их по кругу
        // (сначала 1-й новый IP каждого резолвера, затем 2-й), чтобы один резолвер с 4 мёртвыми
        // адресами не съел весь лимит волны и не оставил остальные резолверы без единой пробы.
        var notesByCandidate = new List<string>[candidates.Count];
        var pendingIps = new List<(string Addr, IPAddress Ip)>[candidates.Count];
        var checksPerCandidate = new int[candidates.Count];
        int maxDepth = 0;

        for (int i = 0; i < candidates.Count; i++)
        {
            notesByCandidate[i] = [];
            pendingIps[i] = [];
            var candidate = candidates[i];
            var ips = answers[i];

            if (ips.Count == 0)
            {
                details.Add($"dns-проба (волна {wave}) {candidate.Label} [{candidate.RuleDns}]: нет ответа / пусто");
                continue;
            }

            foreach (var addr in ips)
            {
                if (dead.Contains(addr))
                {
                    notesByCandidate[i].Add($"{addr} (как прежде)");
                    continue;
                }

                if (!IPAddress.TryParse(addr, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                    continue;

                if (TunnelHealth.IsFakeIp(ip))
                {
                    notesByCandidate[i].Add($"{addr} (fakeip)");
                    continue;
                }

                if (DnsSpoof.IsSinkhole(ip))
                {
                    notesByCandidate[i].Add($"{addr} (заглушка)");
                    continue;
                }

                // Частные адреса (192.168.x.x / 10.x.x.x) имеют смысл только от локального роутера.
                if (!candidate.IsRouter && DnsSpoof.IsPrivate(ip))
                {
                    notesByCandidate[i].Add($"{addr} (частный IP)");
                    continue;
                }

                pendingIps[i].Add((addr, ip));
            }

            if (pendingIps[i].Count > maxDepth)
                maxDepth = pendingIps[i].Count;
        }

        DnsProbeMatch? matched = null;

        // Привязываем сокеты к физическому интерфейсу (без портов пробы, чтобы winws2 продолжал
        // работать, а TUN sing-box не перехватил пробу IP от другого DNS в туннель).
        using (ProbePorts.Through(nic))
        for (int depth = 0; depth < maxDepth && matched is null; depth++)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (depth >= pendingIps[i].Count)
                    continue;

                cancellationToken.ThrowIfCancellationRequested();

                var candidate = candidates[i];
                var (addr, ip) = pendingIps[i][depth];

                if (!checkedIps.TryGetValue(addr, out var report))
                {
                    if (checksPerCandidate[i] >= MaxChecksPerCandidate)
                    {
                        notesByCandidate[i].Add($"{addr} (лимит резолвера)");
                        continue;
                    }

                    if (checksThisWave >= maxWaveChecks)
                    {
                        notesByCandidate[i].Add($"{addr} (лимит волны)");
                        continue;
                    }

                    checksThisWave++;
                    checksPerCandidate[i]++;
                    report = await BlockCheck.CheckAtAsync(host, ip, cancellationToken).ConfigureAwait(false);
                    checkedIps[addr] = report;
                }

                bool ok = report.Kind == BlockKind.None && !report.BehindBotWall && !report.Spoof.Spoofed;
                notesByCandidate[i].Add(ok
                    ? $"{addr} (ОТКРЫЛ: {report.Describe()})"
                    : $"{addr} ({report.Kind}: {report.Describe()})");

                // Засчитываем только чистое открытие: без 403/гео-отказа, подмены сертификата, заморозки и стены робота.
                if (ok)
                {
                    matched = new DnsProbeMatch(candidate.RuleDns, candidate.Label, addr, report);
                    break;
                }

                if (CanTryDesyncOn(report) && desyncIps.Add(addr))
                    desyncCandidates.Add(new DnsProbeMatch(candidate.RuleDns, candidate.Label, addr, report));
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            if (answers[i].Count == 0)
                continue;

            var candidate = candidates[i];
            details.Add($"dns-проба (волна {wave}) {candidate.Label} [{candidate.RuleDns}] → {string.Join(", ", notesByCandidate[i].Take(4))}");
        }

        return matched;
    }

    private static async Task<IReadOnlyList<string>> QueryCandidateAsync(
        DnsProbeCandidate candidate,
        string host,
        int? nic,
        CancellationToken cancellationToken)
    {
        try
        {
            DnsWire.Answer? answer;

            if (candidate.IsRouter && !string.IsNullOrWhiteSpace(candidate.RouterAddress))
            {
                var (udpAnswer, _, _) = await DnsSurvey.UdpAsync(
                    candidate.RouterAddress, host, DnsWire.TypeA, nic, cancellationToken).ConfigureAwait(false);
                answer = udpAnswer;
            }
            else if (candidate.ViaTunnel && !string.IsNullOrWhiteSpace(candidate.DohName) && !string.IsNullOrWhiteSpace(candidate.DohPath))
            {
                answer = await QueryDohViaTunnelAsync(candidate.DohName, candidate.DohPath, host, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(candidate.DohAddress)
                && !string.IsNullOrWhiteSpace(candidate.DohName)
                && !string.IsNullOrWhiteSpace(candidate.DohPath))
            {
                answer = await DnsSurvey.DohQueryAsync(
                    candidate.DohAddress, candidate.DohName, candidate.DohPath,
                    host, DnsWire.TypeA, nic, QueryTimeout, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                return [];
            }

            if (answer is not { Code: 0 })
                return [];

            return answer.Addresses
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    private static async Task<DnsWire.Answer?> QueryDohViaTunnelAsync(
        string tlsName,
        string dohPath,
        string host,
        CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TunnelQueryTimeout);

        using var handler = new HttpClientHandler
        {
            Proxy = EngineKeys.Loopback(EnginePorts.CurrentHealthPort(), EngineKeys.Current()),
            UseProxy = true,
            AllowAutoRedirect = false,
        };
        using var http = new HttpClient(handler) { Timeout = TunnelQueryTimeout };

        return await DnsSurvey.DohQueryAsync(http, tlsName, dohPath, host, DnsWire.TypeA, limit.Token)
            .ConfigureAwait(false);
    }

    private static bool IsCleanDirectDoH(DnsProvider p) =>
        p.Choosable
        && !p.Intermediary
        && p.Group is not (DnsGroup.Intermediary or DnsGroup.Encrypted or DnsGroup.Mod or DnsGroup.Filtering)
        && !string.IsNullOrWhiteSpace(p.TlsAddress)
        && !string.IsNullOrWhiteSpace(p.TlsName)
        && !string.IsNullOrWhiteSpace(p.DohPath);

    /// <summary>
    /// Годится ли провайдер для встроенных ролей пользователя (<c>direct</c>/<c>tunnel</c>):
    /// допускаем фильтрующие и собственные DoH (Quad9 9.9.9.9, AdGuard, 1.1.1.2), отсекая лишь посредников и моды.
    /// </summary>
    private static bool IsUsableRoleDoH(DnsProvider p) =>
        !p.Intermediary
        && p.Group is not (DnsGroup.Intermediary or DnsGroup.Encrypted or DnsGroup.Mod)
        && !string.IsNullOrWhiteSpace(p.TlsAddress)
        && !string.IsNullOrWhiteSpace(p.TlsName)
        && !string.IsNullOrWhiteSpace(p.DohPath);

    private static DnsProvider? CanonicalDoHProvider(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return null;

        var clean = address.Trim();
        var provider = DnsSurvey.All.FirstOrDefault(p =>
            IsCleanDirectDoH(p)
            && (string.Equals(p.TlsAddress, clean, StringComparison.OrdinalIgnoreCase)
                || p.Udp.Any(u => string.Equals(u, clean, StringComparison.OrdinalIgnoreCase))));
        return provider;
    }

    private static DnsProvider? DoHProviderForRole(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return null;

        var clean = address.Trim();
        return DnsSurvey.All.FirstOrDefault(p =>
            IsUsableRoleDoH(p)
            && (string.Equals(p.TlsAddress, clean, StringComparison.OrdinalIgnoreCase)
                || p.Udp.Any(u => string.Equals(u, clean, StringComparison.OrdinalIgnoreCase))));
    }

    private static string? CanonicalAddress(string? address) =>
        DoHProviderForRole(address)?.TlsAddress ?? (string.IsNullOrWhiteSpace(address) ? null : address.Trim());
}

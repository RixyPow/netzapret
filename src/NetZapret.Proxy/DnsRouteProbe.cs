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
public sealed record DnsProbeOutcome(
    DnsProbeMatch? Match,
    int CandidatesQueried,
    int NewAddressesTried,
    IReadOnlyList<string>? Details = null);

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
    /// без ECS (Cloudflare, Quad9 без фильтра), с ECS (Google), российский (Yandex) и независимый (AdGuard без фильтра).
    /// </summary>
    public static IReadOnlyList<string> CuratedCleanAddresses { get; } =
    [
        "1.1.1.1",
        "9.9.9.10",
        "8.8.4.4",
        "77.88.8.8",
        "94.140.14.140",
    ];

    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan TunnelQueryTimeout = TimeSpan.FromSeconds(4);

    /// <summary>Максимум уникальных новых IP на одну волну, чтобы не затягивать подбор.</summary>
    private const int MaxIpChecksPerWave = 4;

    /// <summary>
    /// Собирает списки кандидатов DNS (быстрая первая волна и расширенный запас для <c>Dns</c>/<c>Sinkhole</c>).
    /// </summary>
    public static (IReadOnlyList<DnsProbeCandidate> Primary, IReadOnlyList<DnsProbeCandidate> Extended) BuildCandidates(
        AppSettings settings,
        RoutingMode route,
        BlockKind kind,
        string? routerAddress = null)
    {
        var (activeAddress, activeViaTunnel) = ActiveDnsFor(settings, route);
        var primary = new List<DnsProbeCandidate>();
        var seenRuleDns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDirectAddr = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!activeViaTunnel && !string.IsNullOrWhiteSpace(activeAddress))
            seenDirectAddr.Add(activeAddress);

        void AddCandidate(DnsProbeCandidate candidate)
        {
            if (!seenRuleDns.Add(candidate.RuleDns))
                return;

            if (!candidate.ViaTunnel && !candidate.IsRouter && !string.IsNullOrWhiteSpace(candidate.DohAddress))
                seenDirectAddr.Add(candidate.DohAddress);

            primary.Add(candidate);
        }

        // 1. Встроенные роли (не добавляют лишних серверов в singbox.json):
        // если сейчас имя идёт через туннельный DNS — пробуем настроенный прямой;
        // если напрямую и туннель живой — пробуем настроенный туннельный через health-in.
        var directSrv = CanonicalDoHProvider(settings.EffectiveDirectDnsServer);
        var tunnelSrv = CanonicalDoHProvider(settings.EffectiveTunnelDnsServer);

        if (activeViaTunnel && directSrv is not null)
        {
            AddCandidate(new DnsProbeCandidate(
                DnsProfiles.Direct,
                $"прямой DNS ({directSrv.Name} · {directSrv.TlsAddress})",
                directSrv.TlsAddress,
                directSrv.TlsName,
                directSrv.DohPath,
                ViaTunnel: false));
        }

        if (!activeViaTunnel && settings.NeedsProxy && settings.TunnelCarriesRoutes && tunnelSrv is not null)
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
        // которых нет в публичном DNS) и если роутер ещё не стоит общим DNS.
        if (kind == BlockKind.Dns
            && !settings.UseRouterDns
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

            // Если адрес совпадает с настроенным прямым DNS, используем короткий ключ "direct"
            // (удобнее в конфиге и не заводит отдельный dns-profile-*).
            bool matchesDirect = !activeViaTunnel
                ? false
                : string.Equals(provider.TlsAddress, settings.EffectiveDirectDnsServer, StringComparison.OrdinalIgnoreCase);

            var ruleDns = matchesDirect
                ? DnsProfiles.Direct
                : DnsProfiles.MakeCustom(provider.TlsAddress!, viaTunnel: false);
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

    /// <summary>Определяет, какой DNS-адрес и путь сейчас обслуживают этот маршрут по настройкам.</summary>
    internal static (string? Address, bool ViaTunnel) ActiveDnsFor(AppSettings settings, RoutingMode route)
    {
        if (settings.UseRouterDns)
            return (settings.RouterDnsAddress, false);

        bool isDesyncOnly = !settings.NeedsProxy && settings.NeedsDesync;
        if (isDesyncOnly || settings.EffectiveDnsMode == DnsMode.Direct)
            return (CanonicalAddress(settings.EffectiveDirectDnsServer), false);

        if (settings.EffectiveDnsMode == DnsMode.Tunnel)
            return (CanonicalAddress(settings.EffectiveTunnelDnsServer), true);

        bool desyncTunnel = route == RoutingMode.Desync && settings.DesyncDnsVia == DesyncDnsRoute.Tunnel;
        if (route == RoutingMode.Proxy || desyncTunnel)
            return (CanonicalAddress(settings.EffectiveTunnelDnsServer), true);

        return (CanonicalAddress(settings.EffectiveDirectDnsServer), false);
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
        CancellationToken cancellationToken)
    {
        var (primary, extended) = BuildCandidates(settings, route, kind, routerAddress);
        if (primary.Count == 0 && extended.Count == 0)
            return new(null, 0, 0, ["dns-проба: нет кандидатов (текущий резолвер уже покрывает список)"]);

        var dead = new HashSet<string>(deadAddresses.Where(a => !string.IsNullOrWhiteSpace(a)), StringComparer.OrdinalIgnoreCase);
        var checkedIps = new Dictionary<string, TargetReport>(StringComparer.OrdinalIgnoreCase);
        var details = new List<string>();
        int? nic = DnsSurvey.PhysicalInterface();

        var first = await ProbeWaveAsync(host, primary, dead, checkedIps, nic, details, wave: 1, cancellationToken).ConfigureAwait(false);
        if (first is not null)
            return new(first, primary.Count, checkedIps.Count, details);

        if (extended.Count == 0)
            return new(null, primary.Count, checkedIps.Count, details);

        var second = await ProbeWaveAsync(host, extended, dead, checkedIps, nic, details, wave: 2, cancellationToken).ConfigureAwait(false);
        return new(second, primary.Count + extended.Count, checkedIps.Count, details);
    }

    private static async Task<DnsProbeMatch?> ProbeWaveAsync(
        string host,
        IReadOnlyList<DnsProbeCandidate> candidates,
        HashSet<string> dead,
        Dictionary<string, TargetReport> checkedIps,
        int? nic,
        List<string> details,
        int wave,
        CancellationToken cancellationToken)
    {
        if (candidates.Count == 0)
            return null;

        var answers = await Task.WhenAll(candidates.Select(c => QueryCandidateAsync(c, host, nic, cancellationToken)))
            .ConfigureAwait(false);

        int checksThisWave = 0;

        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var ips = answers[i];
            if (ips.Count == 0)
            {
                details.Add($"dns-проба (волна {wave}) {candidate.Label} [{candidate.RuleDns}]: нет ответа / пусто");
                continue;
            }

            var notes = new List<string>();
            DnsProbeMatch? matched = null;

            foreach (var addr in ips)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (dead.Contains(addr))
                {
                    notes.Add($"{addr} (как прежде)");
                    continue;
                }

                if (!IPAddress.TryParse(addr, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                    continue;

                if (TunnelHealth.IsFakeIp(ip))
                {
                    notes.Add($"{addr} (fakeip)");
                    continue;
                }

                if (DnsSpoof.IsSinkhole(ip))
                {
                    notes.Add($"{addr} (заглушка)");
                    continue;
                }

                // Частные адреса (192.168.x.x / 10.x.x.x) имеют смысл только от локального роутера.
                if (!candidate.IsRouter && DnsSpoof.IsPrivate(ip))
                {
                    notes.Add($"{addr} (частный IP)");
                    continue;
                }

                if (!checkedIps.TryGetValue(addr, out var report))
                {
                    if (checksThisWave >= MaxIpChecksPerWave)
                    {
                        notes.Add($"{addr} (лимит волны)");
                        continue;
                    }

                    checksThisWave++;
                    report = await BlockCheck.CheckAtAsync(host, ip, cancellationToken).ConfigureAwait(false);
                    checkedIps[addr] = report;
                }

                bool ok = report.Kind == BlockKind.None && !report.BehindBotWall;
                notes.Add(ok
                    ? $"{addr} (ОТКРЫЛ: {report.Describe()})"
                    : $"{addr} ({report.Kind}: {report.Describe()})");

                // Засчитываем только чистое открытие: без 403/гео-отказа, без заморозки и без стены робота.
                if (ok)
                {
                    matched = new DnsProbeMatch(candidate.RuleDns, candidate.Label, addr, report);
                    break;
                }
            }

            details.Add($"dns-проба (волна {wave}) {candidate.Label} [{candidate.RuleDns}] → {string.Join(", ", notes.Take(4))}");
            if (matched is not null)
                return matched;
        }

        return null;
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

    private static string? CanonicalAddress(string? address) =>
        CanonicalDoHProvider(address)?.TlsAddress ?? (string.IsNullOrWhiteSpace(address) ? null : address.Trim());
}

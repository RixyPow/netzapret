using System.Net;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>
/// Кэш активных DNS-апстримов и правил с точечным <c>dns:</c> на время сеанса наблюдения.
/// </summary>
/// <remarks>
/// Вынесено в <c>NetZapret.Supervisor</c>, чтобы «Наблюдение» не держало сетевую и
/// маршрутную логику в коде окна, учитывало inline-апстримы <c>direct:&lt;ip&gt;</c> /
/// <c>tunnel:&lt;ip&gt;</c> и опиралось на реальный порядок правил <see cref="RuleEngine"/>.
/// </remarks>
public sealed class WatchDnsContext
{
    public static WatchDnsContext Empty { get; } = new(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        [],
        [],
        engine: null);

    private readonly IReadOnlyDictionary<string, string> _upstreamByIp;
    private readonly IReadOnlyList<(string DnsKey, IReadOnlyList<string> Zones)> _ruleDns;
    private readonly IReadOnlyList<DnsProfile> _profiles;
    private readonly RuleEngine? _engine;

    private WatchDnsContext(
        IReadOnlyDictionary<string, string> upstreamByIp,
        IReadOnlyList<(string DnsKey, IReadOnlyList<string> Zones)> ruleDns,
        IReadOnlyList<DnsProfile> profiles,
        RuleEngine? engine)
    {
        _upstreamByIp = upstreamByIp;
        _ruleDns = ruleDns;
        _profiles = profiles;
        _engine = engine;
    }

    public static WatchDnsContext Build(
        AppSettings settings,
        UserRulesFile? userRules = null,
        string? zapretRoot = null,
        RuleEngine? engine = null)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static string ProviderLabel(string ip)
        {
            var name = DnsPath.ProviderName(ip);
            return string.IsNullOrWhiteSpace(name) ? ip : $"{name} ({ip})";
        }

        if (settings.UseRouterDns && !string.IsNullOrWhiteSpace(settings.RouterDnsAddress))
            map.TryAdd(settings.RouterDnsAddress.Trim(), "DNS роутера");

        var direct = settings.EffectiveDirectDnsServer.Trim();
        var tunnel = settings.EffectiveTunnelDnsServer.Trim();

        if (settings.EffectiveDnsMode == DnsMode.Split)
        {
            if (string.Equals(direct, tunnel, StringComparison.OrdinalIgnoreCase))
            {
                if (direct.Length > 0)
                    map.TryAdd(direct, $"DoH · {ProviderLabel(direct)}");
            }
            else
            {
                if (direct.Length > 0)
                    map.TryAdd(direct, $"прямой DoH · {ProviderLabel(direct)}");
                if (tunnel.Length > 0)
                    map.TryAdd(tunnel, $"туннельный DoH · {ProviderLabel(tunnel)}");
            }
        }
        else if (settings.EffectiveDnsMode == DnsMode.Tunnel)
        {
            if (tunnel.Length > 0)
                map.TryAdd(tunnel, $"туннельный DoH · {ProviderLabel(tunnel)}");
        }
        else
        {
            if (direct.Length > 0)
                map.TryAdd(direct, $"прямой DoH · {ProviderLabel(direct)}");
        }

        if (!string.Equals(settings.SpareDnsServer, "none", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var spareIp = DnsSpare.For(direct, settings.SpareDnsServer).TlsAddress;
                if (!string.IsNullOrWhiteSpace(spareIp))
                    map.TryAdd(spareIp.Trim(), $"запасной DoH · {ProviderLabel(spareIp.Trim())}");
            }
            catch (Exception)
            {
            }
        }

        foreach (var profile in settings.DnsProfiles)
        {
            var server = profile.Server.Trim();
            if (server.Length > 0 && IPAddress.TryParse(server, out _))
                map.TryAdd(server, $"DNS-профиль «{profile.Name}» ({server})");
        }

        if (settings.UseRouterForLocalZones && !string.IsNullOrWhiteSpace(settings.RouterDnsAddress))
            map.TryAdd(settings.RouterDnsAddress.Trim(), "DNS роутера");

        var ruleDns = new List<(string DnsKey, IReadOnlyList<string> Zones)>();
        RuleEngine? resolvedEngine = engine;

        if (!settings.IgnoreRouteDns)
        {
            try
            {
                var rules = userRules ?? UserRulesFile.Load();
                var root = zapretRoot ?? ZapretPaths.Discover()?.Root;

                if (resolvedEngine is null && userRules is null)
                {
                    try
                    {
                        resolvedEngine = RuleSetLoader.LoadFor(settings);
                    }
                    catch (Exception)
                    {
                    }
                }

                foreach (var entry in rules.Entries)
                {
                    if (!entry.Enabled || entry.Off || string.IsNullOrWhiteSpace(entry.Dns))
                        continue;

                    // Регистрируем inline-резолверы (direct:<ip> / tunnel:<ip>), чтобы Наблюдение
                    // узнавало собственные DoH-подключения движка и к точечным серверам из PathWindow.
                    if (DnsProfiles.TryParseCustom(entry.Dns, out var customServer, out var viaTunnel))
                    {
                        var known = DnsSurvey.ByAddress(customServer);
                        var ip = (known?.TlsAddress ?? customServer).Trim();
                        if (ip.Length > 0 && IPAddress.TryParse(ip, out _))
                        {
                            var prefix = viaTunnel ? "туннельный DoH (правило)" : "прямой DoH (правило)";
                            map.TryAdd(ip, $"{prefix} · {ProviderLabel(ip)}");
                        }
                    }

                    IReadOnlyList<string> zones = entry.Match switch
                    {
                        MatchKind.Domain => [entry.Value.TrimStart('*', '.').ToLowerInvariant()],
                        MatchKind.HostList => HostListReader.Read(entry.Value, root, out _),
                        _ => [],
                    };

                    if (zones.Count > 0)
                        ruleDns.Add((entry.Dns, zones));
                }
            }
            catch (Exception)
            {
            }
        }

        return new WatchDnsContext(map, ruleDns, settings.DnsProfiles, resolvedEngine);
    }

    public bool TryDescribeEngineDns(string process, string ip, int port, out string description)
    {
        description = string.Empty;
        if (port is not (443 or 853 or 53))
            return false;

        if (!IsDnsEngineProcess(process))
            return false;

        if (!_upstreamByIp.TryGetValue(ip, out var found))
            return false;

        description = found;
        return true;
    }

    public bool TryDescribeRuleDns(string? host, out string compact, out string full)
    {
        compact = string.Empty;
        full = string.Empty;

        if (string.IsNullOrWhiteSpace(host))
            return false;

        var clean = host.Trim().TrimEnd('.');

        // Когда доступен реальный RuleEngine, учитываем его приоритеты: если домен
        // перехвачен более ранним правилом БЕЗ dns:, нижележащее правило с dns: не действует.
        if (_engine is not null)
        {
            var decision = _engine.Evaluate(ConnectionEvent.Describe(clean));
            var winnerDns = decision.Rule?.Match is MatchKind.Domain or MatchKind.HostList
                ? DnsProfiles.NormalizeId(decision.Rule.Dns)
                : null;
            if (winnerDns is null)
                return false;

            compact = DnsProfiles.DescribeRuleDns(winnerDns, _profiles, DnsPath.ProviderName, compact: true);
            full = DnsProfiles.DescribeRuleDns(winnerDns, _profiles, DnsPath.ProviderName, compact: false);
            return true;
        }

        if (_ruleDns.Count == 0)
            return false;

        foreach (var (dnsKey, zones) in _ruleDns)
        {
            if (!MatchesAnyZone(clean, zones))
                continue;

            compact = DnsProfiles.DescribeRuleDns(dnsKey, _profiles, DnsPath.ProviderName, compact: true);
            full = DnsProfiles.DescribeRuleDns(dnsKey, _profiles, DnsPath.ProviderName, compact: false);
            return true;
        }

        return false;
    }

    private static bool IsDnsEngineProcess(string process) =>
        string.Equals(process, "netzapret.exe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(process, "sing-box.exe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(process, "dnscrypt-proxy.exe", StringComparison.OrdinalIgnoreCase);

    private static bool MatchesAnyZone(string host, IReadOnlyList<string> zones)
    {
        foreach (var raw in zones)
        {
            var zone = raw.TrimStart('*', '.');
            if (zone.Length == 0)
                continue;

            if (string.Equals(host, zone, StringComparison.OrdinalIgnoreCase))
                return true;

            int dot = host.Length - zone.Length - 1;
            if (dot > 0 && host[dot] == '.'
                && host.AsSpan(dot + 1).Equals(zone.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

using System.Net;
using System.Text.Json.Nodes;
using NetZapret.Core;
using NetZapret.Core.Rules;

namespace NetZapret.Proxy;

/// <summary>Категория разрешения DNS для конкретного имени.</summary>
public enum DnsResolutionKind
{
    Hosts,
    FakeIp,
    Direct,
    Tunnel,
    Router,
    CustomDirect,
    CustomTunnel,
    System,
    Predefined,
}

/// <summary>
/// Структурированный разбор DNS для одного имени — единый для GUI, MCP и <c>nz</c>.
/// </summary>
public sealed record DnsResolutionInfo(
    DnsResolutionKind Kind,
    string ShortLabel,
    string ResolverLabel,
    string Detail,
    string? ServerTag = null,
    bool UsesFakeIp = false,
    string? RealUpstreamLabel = null,
    string? RuleDns = null,
    bool FromLiveConfig = false);

/// <summary>
/// Через что разрешается имя на этой машине — по шагам, как идёт сам запрос.
/// </summary>
/// <remarks>
/// <para>
/// Владелец 30.09: «добавь себе возможность видеть, через что резолвится DNS».
/// В тот день Claude при поднятых движках висел на «Waiting for Claude»,
/// а Aternos и GitHub отваливались — и прошло полночи, прежде чем выяснилось,
/// что все имена мимо VPN разрешались через туннель: когда сервер замирал,
/// у машины пропадал DNS. «Спрашивать напрямую» на вкладке DNS это сняло.
/// </para>
/// <para>
/// Решения здесь своего нет. Запись в hosts, перехват адресов резолверов
/// туннелем, правила DNS движка — всё читается из того, что есть сейчас:
/// из hosts и из конфига работающего sing-box. Правила DNS проходятся по порядку,
/// первое совпавшее решает, — как это делает сам движок; угадывать по
/// настройкам значило бы завести вторую копию сборки конфига, и она
/// разошлась бы с первой.
/// </para>
/// </remarks>
public static class DnsPath
{
    /// <summary>
    /// Шаги разрешения имени словами — по строке на шаг.
    /// </summary>
    /// <param name="hosts">Все записи hosts: имя → адреса (<see cref="HostsFile.Read"/>).</param>
    /// <param name="engineConfig">Конфиг работающего sing-box; <c>null</c> — не прочитался.</param>
    /// <param name="tunnelRunning">Поднят ли туннель прямо сейчас.</param>
    /// <param name="systemResolvers">Резолверы Windows префиксами (<see cref="SystemResolvers.Discover"/>).</param>
    public static IReadOnlyList<string> Explain(
        string name,
        IReadOnlyDictionary<string, List<IPAddress>> hosts,
        JsonNode? engineConfig,
        bool tunnelRunning,
        IReadOnlyList<string> systemResolvers)
    {
        var lines = new List<string>();
        name = name.Trim().TrimEnd('.').ToLowerInvariant();

        // Hosts Windows читает раньше любой сети: ни резолвер, ни движок
        // такого имени не увидят вовсе.
        if (hosts.TryGetValue(name, out var pinned) && pinned.Count > 0)
        {
            lines.Add($"hosts: {string.Join(", ", pinned)} — Windows отвечает сама, запрос в сеть не уходит");
            return lines;
        }

        var resolvers = systemResolvers.Count == 0
            ? "резолверы не найдены"
            : string.Join(", ", systemResolvers.Select(Plain));

        if (!tunnelRunning || engineConfig is null)
        {
            lines.Add($"резолвер Windows ({resolvers}) — туннель не поднят, программа в разрешение имён не вмешивается");
            return lines;
        }

        var tun = (engineConfig["inbounds"] as JsonArray)?
            .FirstOrDefault(i => (string?)i?["type"] == "tun");

        if (tun is null)
        {
            lines.Add($"резолвер Windows ({resolvers}) — в конфиге движка нет туннеля, запрос идёт мимо него");
            return lines;
        }

        // Выборочный перехват заводит в туннель только перечисленные адреса,
        // и среди них — адреса резолверов Windows: так движок видит запросы.
        // Без списка перехват полный, и туда попадает всё.
        var capture = (tun["route_address"] as JsonArray)?
            .Select(n => (string?)n)
            .OfType<string>()
            .ToList() ?? [];

        var captured = capture.Count == 0
            ? systemResolvers.ToList()
            : systemResolvers.Where(r => capture.Any(c => Covers(c, r))).ToList();

        if (captured.Count == 0)
        {
            lines.Add($"резолвер Windows ({resolvers}) — его адреса не в перехвате туннеля, движок запрос не видит");
            return lines;
        }

        lines.Add($"Windows спрашивает {string.Join(", ", captured.Select(Plain))} — запрос уходит в туннель, отвечает движок");

        var dns = engineConfig["dns"];
        var (tag, why) = Match(dns, name);

        lines.Add($"движок: {Describe(dns, tag, name)}" + (why is null ? string.Empty : $" ({why})"));

        // Если в конфиге есть активные правила по rule_set (например, AdBlock (DNS)),
        // предупреждаем, что итоговый ответ для доменов из набора может быть перекрыт модом.
        if (HasRuleSetRules(dns))
            lines.Add("примечание: в DNS подключены наборы правил модов (rule_set, например AdBlock) — совпавшие в них домены получают ответ набора раньше обычных правил");

        return lines;
    }

    private static bool HasRuleSetRules(JsonNode? dns)
    {
        var inlineRuleSets = LoadInlineRuleSets(dns);
        return (dns?["rules"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Any(r => ContainsExternalRuleSet(r, inlineRuleSets));
    }

    private static bool ContainsExternalRuleSet(
        JsonObject rule,
        Dictionary<string, IReadOnlyList<string>>? inlineRuleSets)
    {
        if (rule.ContainsKey("rule_set"))
        {
            foreach (var tag in RawStrings(rule, "rule_set"))
            {
                if (inlineRuleSets is null || !inlineRuleSets.ContainsKey(tag))
                    return true;
            }
        }

        if (rule["rules"] is JsonArray nested)
        {
            foreach (var child in nested.OfType<JsonObject>())
            {
                if (ContainsExternalRuleSet(child, inlineRuleSets))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Первое совпавшее правило DNS движка; не совпало ни одно — final.</summary>
    internal static (string Tag, string? Why) Match(JsonNode? dns, string name)
    {
        var inlineRuleSets = LoadInlineRuleSets(dns);

        foreach (var rule in (dns?["rules"] as JsonArray ?? []).OfType<JsonObject>())
        {
            // Правило с условием, которого здесь не проверить (внешний набор правил,
            // логическая композиция type=logical/rules, процесс, переключённый режим clash_mode),
            // честнее пропустить, чем выдать за совпавшее: иначе правило запасного режима
            // dns-spare или логическое правило AdBlock (type=logical, rules=[rule_set]) без
            // top-level domain перехватывало разбор всех имён (живой замер 09.12).
            if (rule.ContainsKey("process_name")
                || rule.ContainsKey("process_path")
                || rule.ContainsKey("process_path_regex")
                || rule.ContainsKey("clash_mode")
                || rule.ContainsKey("rules")
                || string.Equals((string?)rule["type"], "logical", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool hasRuleSet = rule.ContainsKey("rule_set");
            bool ruleSetMatched = false;
            if (hasRuleSet)
            {
                if (!TryMatchInlineRuleSets(rule, inlineRuleSets, name, out ruleSetMatched))
                    continue;
            }

            bool hasName = rule.ContainsKey("domain") || rule.ContainsKey("domain_suffix") || rule.ContainsKey("domain_regex");
            bool exact = Names(rule, "domain").Any(d => d == name);
            bool suffix = !exact && Names(rule, "domain_suffix").Any(s => name == s || name.EndsWith("." + s, StringComparison.Ordinal));
            bool regex = !exact && !suffix && MatchesRegex(rule, name);
            bool matched = exact || suffix || regex || ruleSetMatched;

            if ((hasName || hasRuleSet) && !matched)
                continue;

            // Правило без server с action: predefined (например, use-application-dns.net → NXDOMAIN)
            // — настоящий ответ движка, его нельзя пропускать. Правила только на HTTPS/SVCB
            // к обычному разрешению A/AAAA не относятся.
            if (rule["query_type"] is JsonArray qtypes
                && qtypes.All(q => (string?)q is "HTTPS" or "SVCB"))
            {
                continue;
            }

            if (string.Equals((string?)rule["action"], "predefined", StringComparison.OrdinalIgnoreCase))
            {
                var rcode = (string?)rule["rcode"] ?? "NOERROR";
                var whyPredefined = !(hasName || hasRuleSet)
                    ? "правило для всех имён"
                    : exact ? "имя в правиле DNS" : (suffix || ruleSetMatched) ? "домен в правиле DNS" : "маска в правиле DNS";

                return ($"predefined:{rcode}", whyPredefined);
            }

            if ((string?)rule["server"] is not { } server)
                continue;

            var why = !(hasName || hasRuleSet)
                ? "правило для всех имён"
                : exact ? "имя в правиле DNS" : (suffix || ruleSetMatched) ? "домен в правиле DNS" : "маска в правиле DNS";

            return (server, why);
        }

        return ((string?)dns?["final"] ?? "?", "ни одно правило не подошло — резолвер по умолчанию");
    }

    private static Dictionary<string, IReadOnlyList<string>>? LoadInlineRuleSets(JsonNode? dns)
    {
        if (dns?.Parent?["route"]?["rule_set"] is not JsonArray ruleSets || ruleSets.Count == 0)
            return null;

        Dictionary<string, IReadOnlyList<string>>? map = null;
        foreach (var rs in ruleSets.OfType<JsonObject>())
        {
            if (!string.Equals((string?)rs["type"], "inline", StringComparison.OrdinalIgnoreCase))
                continue;

            if ((string?)rs["tag"] is not { Length: > 0 } tag || rs["rules"] is not JsonArray rsRules)
                continue;

            var suffixes = new List<string>();
            foreach (var sub in rsRules.OfType<JsonObject>())
                suffixes.AddRange(Names(sub, "domain_suffix"));

            if (suffixes.Count == 0)
                continue;

            map ??= new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            map[tag] = suffixes;
        }

        return map;
    }

    private static bool TryMatchInlineRuleSets(
        JsonObject rule,
        Dictionary<string, IReadOnlyList<string>>? inlineRuleSets,
        string name,
        out bool matched)
    {
        matched = false;
        if (inlineRuleSets is null)
            return false;

        bool anyTag = false;
        foreach (var tag in RawStrings(rule, "rule_set"))
        {
            anyTag = true;
            if (!inlineRuleSets.TryGetValue(tag, out var suffixes))
                return false;

            if (!matched && suffixes.Any(s => name == s || name.EndsWith("." + s, StringComparison.Ordinal)))
                matched = true;
        }

        return anyTag;
    }

    private static bool MatchesRegex(JsonObject rule, string name)
    {
        foreach (var pattern in RawStrings(rule, "domain_regex"))
        {
            try
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(
                    name, pattern,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100)))
                {
                    return true;
                }
            }
            catch (Exception)
            {
            }
        }

        return false;
    }

    private static IEnumerable<string> RawStrings(JsonObject rule, string key)
    {
        if (rule[key] is JsonArray array)
        {
            foreach (var node in array)
            {
                if ((string?)node is { Length: > 0 } item)
                    yield return item;
            }
        }
        else if ((string?)rule[key] is { Length: > 0 } single)
        {
            yield return single;
        }
    }

    private static IEnumerable<string> Names(JsonObject rule, string key) =>
        RawStrings(rule, key)
            .Select(n => n.Trim().TrimEnd('.').ToLowerInvariant())
            .Where(n => n.Length > 0);

    /// <summary>Имя провайдера из каталога <see cref="DnsSurvey.All"/> по IP-адресу; <c>null</c>, если адрес незнакомый.</summary>
    public static string? ProviderName(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return null;

        var clean = address.Trim().Trim('[', ']');
        foreach (var p in DnsSurvey.All)
        {
            if (string.Equals(p.TlsAddress, clean, StringComparison.OrdinalIgnoreCase)
                || p.Udp.Any(u => string.Equals(u, clean, StringComparison.OrdinalIgnoreCase))
                || (p.FormerAddresses?.Any(f => string.Equals(f, clean, StringComparison.OrdinalIgnoreCase)) ?? false))
            {
                return p.Name;
            }
        }

        return null;
    }

    /// <summary>Форматирует адрес резолвера с именем провайдера: <c>Cloudflare · 1.1.1.1</c> или просто IP.</summary>
    public static string FormatServerLabel(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return "?";

        var clean = address.Trim().Trim('[', ']');
        var name = ProviderName(clean);
        return string.IsNullOrWhiteSpace(name) ? clean : $"{name} · {clean}";
    }

    /// <summary>
    /// Структурированный разбор DNS для домена: по живому конфигу <c>singbox.json</c>,
    /// а при остановленных движках — по <see cref="AppSettings"/> и решению правил.
    /// </summary>
    public static DnsResolutionInfo Analyze(
        string name,
        AppSettings settings,
        RuleDecision? decision,
        IReadOnlyDictionary<string, List<IPAddress>>? hosts = null,
        JsonNode? engineConfig = null,
        bool tunnelRunning = false,
        IReadOnlyList<string>? systemResolvers = null)
    {
        name = name.Trim().TrimEnd('.').ToLowerInvariant();
        bool proxyStrict = settings.Mode == OperatingMode.ProxyStrict;
        var ruleDns = settings.IgnoreRouteDns || proxyStrict ? null : DnsProfiles.NormalizeId(decision?.Rule?.Dns);

        if (hosts is not null && hosts.TryGetValue(name, out var pinned) && pinned.Count > 0)
        {
            var ips = string.Join(", ", pinned);
            return new DnsResolutionInfo(
                DnsResolutionKind.Hosts,
                "hosts",
                $"hosts · {ips}",
                $"прибито в hosts ({ips}) — запрос DNS в сеть не уходит",
                RuleDns: ruleDns);
        }

        if (tunnelRunning && engineConfig is not null)
        {
            var tun = (engineConfig["inbounds"] as JsonArray)?
                .FirstOrDefault(i => (string?)i?["type"] == "tun");

            if (tun is not null)
            {
                var resolvers = systemResolvers ?? [];
                var capture = (tun["route_address"] as JsonArray)?
                    .Select(n => (string?)n)
                    .OfType<string>()
                    .ToList() ?? [];

                bool captured = resolvers.Count == 0
                    || capture.Count == 0
                    || resolvers.Any(r => capture.Any(c => Covers(c, r)));

                if (captured)
                {
                    var dns = engineConfig["dns"];
                    var (tag, why) = Match(dns, name);
                    return FromLiveMatch(dns, tag, name, why, ruleDns);
                }
            }
        }

        return FromSettings(name, settings, decision, systemResolvers ?? [], ruleDns);
    }

    private static DnsResolutionInfo FromLiveMatch(JsonNode? dns, string tag, string name, string? why, string? ruleDns)
    {
        var detail = Describe(dns, tag, name) + (why is null ? string.Empty : $" ({why})");

        if (tag.StartsWith("predefined:", StringComparison.Ordinal))
        {
            var rcode = tag["predefined:".Length..];
            return new DnsResolutionInfo(
                DnsResolutionKind.Predefined,
                rcode,
                $"ответ {rcode}",
                detail,
                ServerTag: tag,
                RuleDns: ruleDns,
                FromLiveConfig: true);
        }

        var server = FindServer(dns, tag);
        var type = (string?)server?["type"];
        var target = (string?)server?["server"];
        var detour = (string?)server?["detour"];

        if (type == "fakeip")
        {
            var realTag = MatchRealUpstreamTag(dns, name);
            var realLabel = realTag is not null ? ShortServerLabel(dns, realTag) : null;
            return new DnsResolutionInfo(
                DnsResolutionKind.FakeIp,
                "fakeip",
                realLabel is not null ? $"fakeip · {realLabel}" : "fakeip (туннель)",
                detail,
                ServerTag: tag,
                UsesFakeIp: true,
                RealUpstreamLabel: realLabel,
                RuleDns: ruleDns,
                FromLiveConfig: true);
        }

        if (type == "hosts")
        {
            var addr = (server?["predefined"]?[name] as JsonArray)?.Select(n => (string?)n).FirstOrDefault() ?? "?";
            return new DnsResolutionInfo(
                DnsResolutionKind.Hosts,
                "hosts",
                $"addresses.yaml · {addr}",
                detail,
                ServerTag: tag,
                RuleDns: ruleDns,
                FromLiveConfig: true);
        }

        if (type == "local")
        {
            return new DnsResolutionInfo(
                DnsResolutionKind.System,
                "системный",
                "резолвер Windows",
                detail,
                ServerTag: tag,
                RuleDns: ruleDns,
                FromLiveConfig: true);
        }

        if (tag == SingBoxOptions.DnsRouterTag
            || (type == "udp" && detour is null
                && (tag.Contains("router", StringComparison.OrdinalIgnoreCase)
                    || !string.IsNullOrWhiteSpace((string?)server?["bind_interface"]))))
        {
            return new DnsResolutionInfo(
                DnsResolutionKind.Router,
                "роутер",
                $"Роутер · {target ?? "?"}:53",
                detail,
                ServerTag: tag,
                RuleDns: ruleDns,
                FromLiveConfig: true);
        }

        bool viaTunnel = !string.IsNullOrWhiteSpace(detour) && detour != SingBoxOptions.DnsPathTag;
        var formatted = FormatServerLabel(target);

        if (tag.StartsWith(SingBoxOptions.DnsProfilePrefix, StringComparison.Ordinal))
        {
            return new DnsResolutionInfo(
                viaTunnel ? DnsResolutionKind.CustomTunnel : DnsResolutionKind.CustomDirect,
                "свой",
                $"{formatted} ({(viaTunnel ? "VPN" : "прям.")})",
                detail,
                ServerTag: tag,
                RuleDns: ruleDns,
                FromLiveConfig: true);
        }

        if (tag == SingBoxOptions.DnsTunnelTag || viaTunnel)
        {
            return new DnsResolutionInfo(
                DnsResolutionKind.Tunnel,
                "туннель",
                $"{formatted} (VPN)",
                detail,
                ServerTag: tag,
                RuleDns: ruleDns,
                FromLiveConfig: true);
        }

        return new DnsResolutionInfo(
            DnsResolutionKind.Direct,
            "прямой",
            $"{formatted} (прям.)",
            detail,
            ServerTag: tag,
            RuleDns: ruleDns,
            FromLiveConfig: true);
    }

    private static DnsResolutionInfo FromSettings(
        string name,
        AppSettings settings,
        RuleDecision? decision,
        IReadOnlyList<string> systemResolvers,
        string? ruleDns)
    {
        if ((!settings.NeedsProxy && !settings.NeedsDnsEngine) || settings.HybridProxyOnlyActive)
        {
            var sys = systemResolvers.Count == 0 ? "резолвер Windows" : string.Join(", ", systemResolvers.Select(Plain));
            var why = settings.HybridProxyOnlyActive
                ? $"режим «только локальный прокси» (без TUN) — системные запросы разрешает Windows ({sys})"
                : $"движок DNS выключен — имя разрешает Windows ({sys})";
            return new DnsResolutionInfo(
                DnsResolutionKind.System,
                "системный",
                sys,
                why,
                RuleDns: ruleDns);
        }

        if (ruleDns is not null)
        {
            if (ruleDns == DnsProfiles.Router)
            {
                return new DnsResolutionInfo(
                    DnsResolutionKind.Router,
                    "роутер",
                    $"Роутер · {settings.RouterDnsAddress}:53",
                    $"правило задаёт DNS роутера ({settings.RouterDnsAddress}:53 по UDP в LAN)",
                    ServerTag: SingBoxOptions.DnsRouterTag,
                    RuleDns: ruleDns);
            }

            if (ruleDns == DnsProfiles.Direct)
            {
                var srv = FormatServerLabel(settings.EffectiveDirectDnsServer);
                return new DnsResolutionInfo(
                    DnsResolutionKind.Direct,
                    "прямой",
                    $"{srv} (прям.)",
                    $"правило задаёт прямой DNS: {srv} напрямую",
                    ServerTag: SingBoxOptions.DnsDirectTag,
                    RuleDns: ruleDns);
            }

            if (ruleDns == DnsProfiles.Tunnel && settings.NeedsProxy)
            {
                var srv = FormatServerLabel(settings.EffectiveTunnelDnsServer);
                return new DnsResolutionInfo(
                    DnsResolutionKind.Tunnel,
                    "туннель",
                    $"{srv} (VPN)",
                    $"правило задаёт туннельный DNS: {srv} через VPN",
                    ServerTag: SingBoxOptions.DnsTunnelTag,
                    RuleDns: ruleDns);
            }

            if (DnsProfiles.TryParseCustom(ruleDns, out var customServer, out var viaTunnel))
            {
                bool effectiveViaTunnel = viaTunnel && settings.NeedsProxy;
                var srv = FormatServerLabel(customServer);
                return new DnsResolutionInfo(
                    effectiveViaTunnel ? DnsResolutionKind.CustomTunnel : DnsResolutionKind.CustomDirect,
                    "свой",
                    $"{srv} ({(effectiveViaTunnel ? "VPN" : "прям.")})",
                    $"свой DNS правила: {srv} {(effectiveViaTunnel ? "через VPN" : "напрямую")}",
                    RuleDns: ruleDns);
            }

            if (DnsProfiles.Find(settings.DnsProfiles, ruleDns) is { } profile)
            {
                bool effectiveViaTunnel = profile.ViaTunnel && settings.NeedsProxy;
                var srv = FormatServerLabel(profile.Server);
                return new DnsResolutionInfo(
                    effectiveViaTunnel ? DnsResolutionKind.CustomTunnel : DnsResolutionKind.CustomDirect,
                    "свой",
                    $"{profile.Name} ({(effectiveViaTunnel ? "VPN" : "прям.")})",
                    $"профиль DNS «{profile.Name}»: {srv} {(effectiveViaTunnel ? "через VPN" : "напрямую")}",
                    ServerTag: SingBoxOptions.DnsProfilePrefix + profile.Id,
                    RuleDns: ruleDns);
            }
        }

        if (IsLocalZone(name))
        {
            return settings.UseRouterForLocalZones
                ? new DnsResolutionInfo(
                    DnsResolutionKind.Router,
                    "роутер",
                    $"Роутер · {settings.RouterDnsAddress}:53",
                    $"локальная зона (.lan/.local) → DNS роутера ({settings.RouterDnsAddress}:53)",
                    ServerTag: SingBoxOptions.DnsRouterTag)
                : new DnsResolutionInfo(
                    DnsResolutionKind.Predefined,
                    "NXDOMAIN",
                    "NXDOMAIN (локальная зона)",
                    "локальная зона (.lan/.local) блокируется ответом NXDOMAIN");
        }

        bool proxyStrict = settings.Mode == OperatingMode.ProxyStrict && settings.NeedsProxy;
        bool fullTunnel = settings.Mode is OperatingMode.ProxyAll or OperatingMode.ProxyStrict;
        bool routedViaTunnel = (decision?.Mode == RoutingMode.Proxy || proxyStrict) && settings.NeedsProxy;

        if (settings.UseRouterDns)
        {
            if (routedViaTunnel && (!fullTunnel || settings.FakeIpInFullTunnel))
            {
                return new DnsResolutionInfo(
                    DnsResolutionKind.FakeIp,
                    "fakeip",
                    $"fakeip · Роутер ({settings.RouterDnsAddress})",
                    $"подставной адрес (fakeip) для VPN; резервный резолвер — роутер {settings.RouterDnsAddress}:53",
                    ServerTag: "fake",
                    UsesFakeIp: true,
                    RealUpstreamLabel: $"Роутер · {settings.RouterDnsAddress}:53");
            }

            return new DnsResolutionInfo(
                DnsResolutionKind.Router,
                "роутер",
                $"Роутер · {settings.RouterDnsAddress}:53",
                $"DNS роутера ({settings.RouterDnsAddress}:53 по UDP в LAN)",
                ServerTag: SingBoxOptions.DnsRouterTag);
        }

        var directSrv = FormatServerLabel(settings.EffectiveDirectDnsServer);
        var tunnelSrv = FormatServerLabel(settings.EffectiveTunnelDnsServer);

        if (routedViaTunnel)
        {
            if (fullTunnel && !settings.FakeIpInFullTunnel)
            {
                var scopeWord = proxyStrict
                    ? "полный туннель без исключений (FakeIP выкл.)"
                    : "полный туннель (FakeIP выкл.)";

                return settings.EffectiveDnsMode == DnsMode.Direct
                    ? new DnsResolutionInfo(
                        DnsResolutionKind.Direct,
                        "прямой",
                        $"{directSrv} (прям.)",
                        $"{scopeWord}: {directSrv} напрямую",
                        ServerTag: "remote")
                    : new DnsResolutionInfo(
                        DnsResolutionKind.Tunnel,
                        "туннель",
                        $"{tunnelSrv} (VPN)",
                        $"{scopeWord}: {tunnelSrv} через VPN",
                        ServerTag: settings.EffectiveDnsMode == DnsMode.Split && !proxyStrict
                            ? SingBoxOptions.DnsTunnelTag
                            : "remote");
            }

            var realUpstream = settings.EffectiveDnsMode == DnsMode.Direct
                ? $"{directSrv} (прям.)"
                : $"{tunnelSrv} (VPN)";
            return new DnsResolutionInfo(
                DnsResolutionKind.FakeIp,
                "fakeip",
                $"fakeip · {realUpstream}",
                $"подставной адрес (fakeip) для VPN; реальный резолв (WireGuard / HTTPS): {realUpstream}",
                ServerTag: "fake",
                UsesFakeIp: true,
                RealUpstreamLabel: realUpstream);
        }

        if (!settings.NeedsProxy && settings.NeedsDnsEngine)
        {
            return new DnsResolutionInfo(
                DnsResolutionKind.Direct,
                "прямой",
                $"{directSrv} (прям.)",
                $"DNS-движок (TUN + DoH): {directSrv} напрямую",
                ServerTag: SingBoxOptions.DnsDirectTag);
        }

        if (settings.EffectiveDnsMode == DnsMode.Tunnel)
        {
            return new DnsResolutionInfo(
                DnsResolutionKind.Tunnel,
                "туннель",
                $"{tunnelSrv} (VPN)",
                $"режим «через туннель»: {tunnelSrv} через VPN",
                ServerTag: SingBoxOptions.DnsTunnelTag);
        }

        if (settings.EffectiveDnsMode == DnsMode.Split
            && decision?.Mode == RoutingMode.Desync
            && settings.DesyncDnsVia == DesyncDnsRoute.Tunnel)
        {
            return new DnsResolutionInfo(
                DnsResolutionKind.Tunnel,
                "туннель",
                $"{tunnelSrv} (VPN)",
                $"Split-DNS (десинк через туннель): {tunnelSrv} через VPN",
                ServerTag: SingBoxOptions.DnsTunnelTag);
        }

        return new DnsResolutionInfo(
            DnsResolutionKind.Direct,
            "прямой",
            $"{directSrv} (прям.)",
            $"прямой DNS ({DnsModes.ShortWord(settings.EffectiveDnsMode)}): {directSrv} напрямую",
            ServerTag: SingBoxOptions.DnsDirectTag);
    }

    private static bool IsLocalZone(string name) =>
        DnsProfiles.LocalZoneSuffixes.Any(s =>
            string.Equals(name, s, StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("." + s, StringComparison.OrdinalIgnoreCase));

    private static JsonObject? FindServer(JsonNode? dns, string tag) =>
        (dns?["servers"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .FirstOrDefault(s => (string?)s["tag"] == tag);

    /// <summary>
    /// Для имени, попавшего в <c>fakeip</c>, находит реальный DNS-сервер в конфиге
    /// (правило после fakeip для WireGuard / HTTPS, либо <c>dns-tunnel</c>, либо <c>final</c>).
    /// </summary>
    internal static string? MatchRealUpstreamTag(JsonNode? dns, string name)
    {
        var inlineRuleSets = LoadInlineRuleSets(dns);

        foreach (var rule in (dns?["rules"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (rule.ContainsKey("process_name")
                || rule.ContainsKey("process_path")
                || rule.ContainsKey("process_path_regex")
                || rule.ContainsKey("clash_mode")
                || rule.ContainsKey("rules")
                || string.Equals((string?)rule["type"], "logical", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if ((string?)rule["server"] is not { } srvTag)
                continue;

            var srv = FindServer(dns, srvTag);
            if (string.Equals((string?)srv?["type"], "fakeip", StringComparison.OrdinalIgnoreCase))
                continue;

            bool hasRuleSet = rule.ContainsKey("rule_set");
            bool ruleSetMatched = false;
            if (hasRuleSet && !TryMatchInlineRuleSets(rule, inlineRuleSets, name, out ruleSetMatched))
                continue;

            bool hasName = rule.ContainsKey("domain") || rule.ContainsKey("domain_suffix") || rule.ContainsKey("domain_regex");
            if (hasName || hasRuleSet)
            {
                bool exact = Names(rule, "domain").Any(d => d == name);
                bool suffix = !exact && Names(rule, "domain_suffix").Any(s => name == s || name.EndsWith("." + s, StringComparison.Ordinal));
                bool regex = !exact && !suffix && MatchesRegex(rule, name);
                if (!exact && !suffix && !regex && !ruleSetMatched)
                    continue;
            }

            return srvTag;
        }

        var finalTag = (string?)dns?["final"];
        if (!string.Equals(finalTag, "remote", StringComparison.Ordinal)
            && FindServer(dns, SingBoxOptions.DnsTunnelTag) is not null)
        {
            return SingBoxOptions.DnsTunnelTag;
        }

        return finalTag;
    }

    private static string? ShortServerLabel(JsonNode? dns, string tag)
    {
        var server = FindServer(dns, tag);
        if (server is null)
            return null;

        var target = (string?)server["server"];
        if (string.IsNullOrWhiteSpace(target))
            return tag;

        var detour = (string?)server["detour"];
        bool viaTunnel = !string.IsNullOrWhiteSpace(detour) && detour != SingBoxOptions.DnsPathTag;
        var label = FormatServerLabel(target);
        return $"{label} ({(viaTunnel ? "VPN" : "прям.")})";
    }

    /// <summary>Резолвер движка словами.</summary>
    public static string Describe(JsonNode? dns, string tag, string name)
    {
        if (tag.StartsWith("predefined:", StringComparison.Ordinal))
        {
            var rcode = tag["predefined:".Length..];
            return $"фиксированный ответ {rcode} (action: predefined)";
        }

        var server = FindServer(dns, tag);

        if (server is null)
            return $"резолвер «{tag}» — в конфиге его нет";

        var type = (string?)server["type"] ?? "?";

        switch (type)
        {
            case "fakeip":
            {
                var baseText = $"подставной адрес из {(string?)server["inet4_range"] ?? "диапазона fakeip"} — имя уходит в туннель, "
                    + "настоящий адрес узнаёт сервер VPN, когда пойдёт соединение";
                var realTag = MatchRealUpstreamTag(dns, name);
                var realLabel = realTag is not null ? ShortServerLabel(dns, realTag) : null;
                return realLabel is null
                    ? baseText
                    : $"{baseText}; для реального резолва (WireGuard / HTTPS): {realLabel}";
            }

            case "local":
                return "резолвер Windows, мимо туннеля";

            case "hosts":
                var address = (server["predefined"]?[name] as JsonArray)?.Select(n => (string?)n).FirstOrDefault();
                return $"подставленный адрес {address ?? "?"} (config/addresses.yaml)";
        }

        var kind = type switch
        {
            "https" => "DoH",
            "tls" => "DoT",
            "quic" => "DoQ",
            "h3" => "DoH3",
            "udp" => "обычный DNS по UDP",
            "tcp" => "обычный DNS по TCP",
            _ => type,
        };

        var target = FormatServerLabel((string?)server["server"]);
        var profileSuffix = tag.StartsWith(SingBoxOptions.DnsProfilePrefix, StringComparison.Ordinal)
            ? tag[SingBoxOptions.DnsProfilePrefix.Length..]
            : null;
        var role = tag switch
        {
            SingBoxOptions.DnsDirectTag => "прямой DNS (Split-DNS): ",
            SingBoxOptions.DnsTunnelTag => "туннельный DNS (Split-DNS): ",
            SingBoxOptions.DnsRouterTag => "DNS роутера (локальные зоны): ",
            _ when profileSuffix is not null && profileSuffix.StartsWith("custom-direct-", StringComparison.Ordinal) =>
                "свой DNS правила (напрямую): ",
            _ when profileSuffix is not null && profileSuffix.StartsWith("custom-tunnel-", StringComparison.Ordinal) =>
                "свой DNS правила (через VPN): ",
            _ when profileSuffix is not null =>
                $"профиль «{profileSuffix}»: ",
            _ => string.Empty,
        };

        return server["detour"] is { } detour
            ? (string?)detour == SingBoxOptions.DnsPathTag
                ? $"{role}{kind} к {target}, авто — напрямую, а если резолвер напрямую не отвечает — через туннель"
                : $"{role}{kind} к {target} через туннель (выход «{(string?)detour}») — зависит от здоровья VPN-сервера"
            : $"{role}{kind} к {target} напрямую, мимо туннеля";
    }

    /// <summary>Покрывает ли префикс перехвата адрес резолвера.</summary>
    private static bool Covers(string capture, string resolver)
    {
        try
        {
            var address = IPAddress.Parse(Plain(resolver));
            return IpCidrRange.Parse(capture).Contains(address);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Адрес без хвоста /32 и /128 — для людей.</summary>
    private static string Plain(string prefix)
    {
        int slash = prefix.IndexOf('/');
        return slash < 0 ? prefix : prefix[..slash];
    }
}

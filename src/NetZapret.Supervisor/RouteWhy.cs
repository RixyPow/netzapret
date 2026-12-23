using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Proxy;

namespace NetZapret.Supervisor;

/// <summary>
/// Куда пойдёт имя, программа или адрес и почему — строками: правило,
/// выключатели, десинк, DNS.
/// </summary>
/// <remarks>
/// Было в <c>nz where</c> и только там. 10.10 понадобилось и окну — пункт
/// «Почему так» в меню строки «Наблюдения» (макет владельца), — и решение
/// переехало сюда, чтобы окно и nz отвечали одними словами (CLAUDE.md:
/// логика — в библиотеках).
/// </remarks>
/// <summary>Структурированный результат разбора маршрута и DNS — общий для GUI, MCP и <c>nz where</c>.</summary>
public sealed record RouteAnalysis(
    string Target,
    RuleDecision Decision,
    RoutingMode EffectiveMode,
    string EnginesDescription,
    string? DesyncNote,
    DnsResolutionInfo? Dns,
    IReadOnlyList<string> Lines);

public static class RouteWhy
{
    /// <summary>Строки объяснения; первая — сама цель.</summary>
    public static IReadOnlyList<string> Explain(string target, AppSettings? settings = null) =>
        Analyze(target, settings).Lines;

    /// <summary>Полный структурированный разбор маршрута и DNS для цели (домен, IP или программа).</summary>
    public static RouteAnalysis Analyze(string target, AppSettings? settings = null, ConnectionEvent? connectionOverride = null)
    {
        target = target.Trim();
        settings ??= AppSettings.Load(AppSettings.DefaultPath);

        var (engine, _) = NetZapret.Zapret.RuleSetExpander.LoadFor(settings);
        var connection = connectionOverride ?? ConnectionEvent.Describe(target);
        var decision = engine.Evaluate(connection);
        var engines = settings.Engines;
        bool tunnelUp = settings.TunnelCarriesRoutes;
        var effectiveMode = engines.Effective(decision.Mode, tunnelUp);

        var rawRuleDns = DnsProfiles.NormalizeId(decision.Rule?.Dns);
        var ruleDnsNote = rawRuleDns is { Length: > 0 } rDns
            ? $" · DNS: {DnsProfiles.DescribeRuleDns(rDns, settings.DnsProfiles, DnsPath.ProviderName)}"
              + (settings.IgnoreRouteDns ? " (отключён флагом ignoreRouteDns = true)" : string.Empty)
            : string.Empty;

        var lines = new List<string>
        {
            $"в правилах:       {Word(decision.Mode)}"
                + (decision.Rule is null ? "  (по умолчанию)" : $"  ({decision.Rule}{ruleDnsNote})"),
            $"при выключателях: {Word(effectiveMode)}  ({engines.Describe()})",
        };

        if (rawRuleDns is not null && settings.IgnoreRouteDns)
        {
            lines.Add("примечание DNS:   точечный DNS правила отключён глобальным флагом «Игнорировать DNS в маршрутах» (ignoreRouteDns = true)");
        }

        string? desyncNote = null;

        if (decision.Rule is { Match: MatchKind.Process } processRule)
        {
            var effective = engines.Effective(decision.Mode, tunnelUp);

            if (settings.NeedsDesync)
            {
                if (effective == RoutingMode.Direct)
                {
                    lines.Add("десинк:           не трогает эту программу (--applist, весь TCP и UDP)");
                }
                else if (effective == RoutingMode.Desync)
                {
                    var udpRecipe = NetZapret.Zapret.UdpRecipeCatalog.Find(processRule.UdpRecipe);
                    bool hasUdp = !string.IsNullOrWhiteSpace(processRule.UdpRecipe);

                    if (string.IsNullOrWhiteSpace(processRule.Recipe))
                    {
                        lines.Add(udpRecipe is { IsGameFilter: true }
                            ? "десинк (TCP):     точечный Game Filter (порты 1024–65535, --applist) + секции пресета"
                            : "десинк:           по секциям пресета (выведена из VPN)");
                    }
                    else if (string.Equals(processRule.Recipe.Trim(), "pass", StringComparison.OrdinalIgnoreCase))
                    {
                        lines.Add(hasUdp && udpRecipe is not { IsPass: true }
                            ? "десинк (TCP):     не трогает TCP этой программы (--applist, рецепт «Не трогать»)"
                            : "десинк:           не трогает эту программу (--applist, рецепт «Не трогать»)");
                    }
                    else
                    {
                        lines.Add($"десинк:           свой рецепт «{processRule.Recipe}» по процессу (--applist, кроме российских сетей)");
                    }

                    if (hasUdp)
                    {
                        lines.Add(udpRecipe switch
                        {
                            { IsPass: true } => "десинк (UDP):     не трогает UDP этой программы (--applist, мимо пресета и Game Filter)",
                            not null => $"десинк (UDP):     {udpRecipe.Title} (--applist, порты {udpRecipe.Ports})",
                            null => $"десинк (UDP):     неизвестный рецепт «{processRule.UdpRecipe}» (профиль не создастся)",
                        });
                    }
                }
            }

            if (effective == RoutingMode.Proxy && tunnelUp)
            {
                lines.Add(settings.Mode == OperatingMode.Selective
                    ? "туннель:          выборочный захват в Гибриде (списки программы + правило процесса в sing-box)"
                    : "туннель:          нативно по процессу (весь трафик программы)");
            }
        }
        else if (decision.Rule is { Match: MatchKind.IpSet } ipSetRule
            && settings.NeedsDesync
            && engines.Effective(decision.Mode, tunnelUp) == RoutingMode.Desync
            && (!string.IsNullOrWhiteSpace(ipSetRule.Recipe) || !string.IsNullOrWhiteSpace(ipSetRule.UdpRecipe)))
        {
            var udpRecipe = NetZapret.Zapret.UdpRecipeCatalog.Find(ipSetRule.UdpRecipe);
            bool hasUdp = !string.IsNullOrWhiteSpace(ipSetRule.UdpRecipe);

            if (string.IsNullOrWhiteSpace(ipSetRule.Recipe))
            {
                lines.Add(udpRecipe is { IsGameFilter: true }
                    ? "десинк (TCP):     точечный Game Filter по списку адресов (порты 1024–65535, --ipset, ниже доменных секций)"
                    : "десинк:           по секциям пресета");
            }
            else if (string.Equals(ipSetRule.Recipe.Trim(), "pass", StringComparison.OrdinalIgnoreCase))
            {
                lines.Add("десинк (TCP):     не трогает TCP этого списка адресов (--ipset, ниже доменных секций и до Game Filter)");
            }
            else
            {
                lines.Add($"десинк:           свой TCP-рецепт «{ipSetRule.Recipe}» по списку адресов (--ipset, ниже доменных секций)");
            }

            if (hasUdp)
            {
                lines.Add(udpRecipe switch
                {
                    { IsPass: true } => "десинк (UDP):     не трогает UDP этого списка адресов (--ipset, мимо пресета и Game Filter)",
                    not null => $"десинк (UDP):     {udpRecipe.Title} (--ipset, порты {udpRecipe.Ports})",
                    null => $"десинк (UDP):     неизвестный рецепт «{ipSetRule.UdpRecipe}» (профиль не создастся)",
                });
            }
        }

        if (connection.Hostname is { } host && settings.NeedsDesync)
        {
            var exclusions = HostsFile.DescribeDesyncExclusions(engine.RuleSet, tunnelUp: tunnelUp);
            var bypass = HostsFile.BypassFor(exclusions, host, HostsFile.CollectShieldHoles(engine.RuleSet, exclusions));

            if (bypass != DesyncBypass.None)
            {
                desyncNote = HostsFile.DescribeBypass(bypass);
                lines.Add($"десинк:           {desyncNote}");
            }
        }

        // Через что разрешается имя — сейчас, по hosts и конфигу работающего
        // движка (DnsPath). 30.09 имена мимо VPN разрешались через туннель,
        // и при заминке сервера пропадали у всей машины.
        DnsResolutionInfo? dnsInfo = null;
        if (connection.Hostname is { } name)
        {
            var hosts = HostsFile.Read();
            var engineConfig = EngineConfig();
            bool engineAnswersDns = SupervisorState.Load(SupervisorState.DefaultPath)?.EngineAnswersDns() == true;
            var sysResolvers = SystemResolvers.Discover();

            dnsInfo = DnsPath.Analyze(name, settings, decision, hosts, engineConfig, engineAnswersDns, sysResolvers);
            var steps = DnsPath.Explain(name, hosts, engineConfig, engineAnswersDns, sysResolvers);

            for (int i = 0; i < steps.Count; i++)
                lines.Add((i == 0 ? "DNS:              " : "                  ") + steps[i]);
        }

        return new RouteAnalysis(
            target,
            decision,
            effectiveMode,
            engines.Describe(),
            desyncNote,
            dnsInfo,
            lines);
    }

    /// <summary>Конфиг работающего движка; не прочитался — <c>null</c>.</summary>
    public static System.Text.Json.Nodes.JsonNode? EngineConfig()
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(EngineKeys.DefaultConfigPath));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Word(RoutingMode mode) => mode switch
    {
        RoutingMode.Proxy => "VPN",
        RoutingMode.Desync => "десинк",
        _ => "напрямую",
    };
}

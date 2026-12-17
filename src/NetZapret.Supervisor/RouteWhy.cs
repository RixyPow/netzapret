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
public static class RouteWhy
{
    /// <summary>Строки объяснения; первая — сама цель.</summary>
    public static IReadOnlyList<string> Explain(string target, AppSettings? settings = null)
    {
        target = target.Trim();
        settings ??= AppSettings.Load(AppSettings.DefaultPath);

        var (engine, _) = NetZapret.Zapret.RuleSetExpander.LoadFor(settings);
        var connection = ConnectionEvent.Describe(target);
        var decision = engine.Evaluate(connection);
        var engines = settings.Engines;
        bool tunnelUp = settings.TunnelCarriesRoutes;

        var lines = new List<string>
        {
            $"в правилах:       {Word(decision.Mode)}"
                + (decision.Rule is null ? "  (по умолчанию)" : $"  ({decision.Rule})"),
            $"при выключателях: {Word(engines.Effective(decision.Mode, tunnelUp))}  ({engines.Describe()})",
        };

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

        if (connection.Hostname is { } host && settings.NeedsDesync)
        {
            var exclusions = HostsFile.DescribeDesyncExclusions(engine.RuleSet, tunnelUp: tunnelUp);
            var bypass = HostsFile.BypassFor(exclusions, host, HostsFile.CollectShieldHoles(engine.RuleSet, exclusions));

            if (bypass != DesyncBypass.None)
                lines.Add($"десинк:           {HostsFile.DescribeBypass(bypass)}");
        }

        // Через что разрешается имя — сейчас, по hosts и конфигу работающего
        // движка (DnsPath). 30.09 имена мимо VPN разрешались через туннель,
        // и при заминке сервера пропадали у всей машины.
        if (connection.Hostname is { } name)
        {
            var steps = DnsPath.Explain(
                name,
                HostsFile.Read(),
                EngineConfig(),
                SupervisorState.Load(SupervisorState.DefaultPath)?.EngineAnswersDns() == true,
                SystemResolvers.Discover());

            for (int i = 0; i < steps.Count; i++)
                lines.Add((i == 0 ? "DNS:              " : "                  ") + steps[i]);
        }

        return lines;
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

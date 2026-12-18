using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Автоподбор маршрута (27.10): по симптому проверки блокировок — что пробовать
/// и в каком порядке; рецепты — пробным winws2 на своих портах.
/// </summary>
public sealed class RoutePlanTests
{
    private static TargetReport Report(BlockKind kind, ProbeOutcome? quic = null) => new()
    {
        Host = "example.org",
        Tcp = new ProbeOutcome { Ok = true },
        Tls = new ProbeOutcome { Ok = kind == BlockKind.None },
        Http = new ProbeOutcome { Ok = true },
        Data = new ProbeOutcome { Ok = kind == BlockKind.None },
        Kind = kind,
        Quic = quic,
    };

    private static RouteTry[] Kinds(RoutePlan plan) => plan.Steps.Select(s => s.Kind).ToArray();

    [Fact]
    public void A_cut_handshake_tries_direct_then_recipes_then_vpn()
    {
        var plan = RoutePlan.For(Report(BlockKind.TlsDpi), RoutingMode.Desync, desync: true, tunnel: true);

        Assert.Equal([RouteTry.Direct, RouteTry.Recipes, RouteTry.Vpn], Kinds(plan));
        Assert.Same(RoutePlan.ClientHelloOrder, plan.Steps[1].Recipes);
    }

    /// <summary>Белому списку щит не поможет — сразу подделка разрешённого имени.</summary>
    [Fact]
    public void A_white_list_skips_direct_and_starts_with_an_allowed_name()
    {
        var plan = RoutePlan.For(Report(BlockKind.TlsWhiteOnly), RoutingMode.Desync, desync: true, tunnel: true);

        Assert.Equal([RouteTry.Recipes, RouteTry.Vpn], Kinds(plan));
        Assert.Equal("seqovl-4pda", plan.Steps[0].Recipes[0]);
    }

    /// <summary>Имя «напрямую» сперва пробует десинк пресета, потом рецепты.</summary>
    [Fact]
    public void A_direct_name_that_freezes_tries_the_preset_first()
    {
        var plan = RoutePlan.For(Report(BlockKind.Stall), RoutingMode.Direct, desync: true, tunnel: true);

        Assert.Equal([RouteTry.Preset, RouteTry.Recipes, RouteTry.Vpn], Kinds(plan));
        Assert.Same(RoutePlan.WhiteNameOrder, plan.Steps[1].Recipes);
    }

    [Theory]
    [InlineData(BlockKind.TlsByAddress)]
    [InlineData(BlockKind.Full)]
    [InlineData(BlockKind.HttpsPort)]
    public void A_cut_address_goes_straight_to_vpn(BlockKind kind)
    {
        var plan = RoutePlan.For(Report(kind), RoutingMode.Desync, desync: true, tunnel: true);

        Assert.Equal([RouteTry.Vpn], Kinds(plan));
        Assert.Contains("другой адрес", plan.Advice);
    }

    [Fact]
    public void A_country_refusal_offers_vpn_and_names_the_relay()
    {
        var plan = RoutePlan.For(Report(BlockKind.GeoBlock), RoutingMode.Desync, desync: true, tunnel: true);

        Assert.Equal([RouteTry.Vpn], Kinds(plan));
        Assert.Contains("Zapret DNS", plan.Advice);
    }

    [Fact]
    public void A_bare_refusal_tries_vpn_and_says_the_browser_decides()
    {
        var plan = RoutePlan.For(Report(BlockKind.Forbidden), RoutingMode.Desync, desync: true, tunnel: true);

        Assert.Equal([RouteTry.Vpn], Kinds(plan));
        Assert.Contains("браузере", plan.Advice);
    }

    [Fact]
    public void A_wrong_address_from_the_resolver_tries_vpn_and_keeps_the_resolver_advice()
    {
        // 08.11: Google отдавал картинкам Steam мёртвый узел Akamai. Через VPN
        // имя разрешает выход, и мёртвый узел ему не достаётся.
        var plan = RoutePlan.For(Report(BlockKind.Dns), RoutingMode.Direct, desync: true, tunnel: true);

        Assert.Equal([RouteTry.Vpn], Kinds(plan));
        Assert.Contains(Report(BlockKind.Dns).Remedy(), plan.Advice);

        Assert.Empty(RoutePlan.For(Report(BlockKind.Dns), RoutingMode.Direct, desync: true, tunnel: false).Steps);
        Assert.Empty(RoutePlan.For(Report(BlockKind.Dns), RoutingMode.Proxy, desync: true, tunnel: true).Steps);
    }

    [Theory]
    [InlineData(BlockKind.Sinkhole)]
    [InlineData(BlockKind.BrokenCname)]
    [InlineData(BlockKind.ForeignFakeIp)]
    [InlineData(BlockKind.Handshake)]
    public void Where_a_route_cannot_help_there_are_no_steps(BlockKind kind)
    {
        var plan = RoutePlan.For(Report(kind), RoutingMode.Desync, desync: true, tunnel: true);

        Assert.Empty(plan.Steps);
        Assert.Contains(Report(kind).Remedy(), plan.Advice);
    }

    [Fact]
    public void An_open_name_changes_nothing_but_a_silent_quic_is_named()
    {
        Assert.Null(RoutePlan.For(Report(BlockKind.None), RoutingMode.Desync, true, true).Advice);

        var silent = RoutePlan.For(Report(BlockKind.None, new ProbeOutcome { Ok = false }), RoutingMode.Desync, true, true);

        Assert.Empty(silent.Steps);
        Assert.Contains("QUIC", silent.Advice);
    }

    [Fact]
    public void Without_desync_or_tunnel_their_steps_are_left_out()
    {
        Assert.Equal([RouteTry.Vpn], Kinds(RoutePlan.For(Report(BlockKind.TlsDpi), RoutingMode.Desync, desync: false, tunnel: true)));
        Assert.Equal([RouteTry.Direct, RouteTry.Recipes], Kinds(RoutePlan.For(Report(BlockKind.TlsDpi), RoutingMode.Desync, desync: true, tunnel: false)));

        // Уже через VPN — пробовать его ещё раз незачем.
        Assert.Empty(RoutePlan.For(Report(BlockKind.TunnelFailed), RoutingMode.Proxy, true, true).Steps);
    }

    /// <summary>Порядки рецептов — все рецепты каталога, кроме «не трогать», без повторов.</summary>
    [Fact]
    public void Both_recipe_orders_cover_the_catalog()
    {
        var catalog = RecipeCatalog.All.Where(r => r.Id != RecipeCatalog.Pass).Select(r => r.Id).Order().ToList();

        foreach (var order in new[] { RoutePlan.ClientHelloOrder, RoutePlan.WhiteNameOrder })
        {
            Assert.Equal(order.Count, order.Distinct().Count());
            Assert.Equal(catalog, order.Order().ToList());
        }
    }

    private static SupervisorState State(bool winws, bool probesOut) => new()
    {
        SupervisorProcessId = Environment.ProcessId,
        StartedAt = DateTimeOffset.Now,
        Services = winws
            ? [new ServiceState { Name = "winws2", Health = ServiceHealth.Healthy, KeepsProbesOut = probesOut }]
            : [],
    };

    /// <summary>Особые пути (12.11): пины встают после десинка и раньше VPN — они дешевле туннеля.</summary>
    [Fact]
    public void Pins_come_after_desync_and_before_vpn()
    {
        var plan = RoutePlan.For(Report(BlockKind.TlsDpi), RoutingMode.Desync, desync: true, tunnel: true,
            servicePin: true, relay: true);

        Assert.Equal([RouteTry.Direct, RouteTry.Recipes, RouteTry.ServicePin, RouteTry.RelayPin, RouteTry.Vpn], Kinds(plan));
    }

    [Fact]
    public void A_cut_address_tries_spare_service_pin_relay_then_vpn()
    {
        var plan = RoutePlan.For(Report(BlockKind.TlsByAddress), RoutingMode.Desync, desync: true, tunnel: true,
            cloudflare: true, servicePin: true, relay: true);

        Assert.Equal([RouteTry.CloudflareSpare, RouteTry.ServicePin, RouteTry.RelayPin, RouteTry.Vpn], Kinds(plan));
    }

    /// <summary>Отказ по стране — сперва посредник: он отвечает из-за границы без VPN (решение 05.11).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_country_refusal_tries_a_relay_before_vpn(bool pinFirst)
    {
        var report = Report(BlockKind.GeoBlock) with { PinFirst = pinFirst };
        var plan = RoutePlan.For(report, RoutingMode.Desync, desync: true, tunnel: true, servicePin: true, relay: true);

        Assert.Equal([RouteTry.RelayPin, RouteTry.Vpn], Kinds(plan));
    }

    /// <summary>Пин сервиса без десинка не пробуется: его имена чинит рецепт секции.</summary>
    [Fact]
    public void A_service_pin_needs_desync()
    {
        var plan = RoutePlan.For(Report(BlockKind.TlsDpi), RoutingMode.Direct, desync: false, tunnel: false,
            servicePin: true, relay: true);

        Assert.Equal([RouteTry.RelayPin], Kinds(plan));
    }

    [Fact]
    public void Recipes_are_tried_only_beside_a_desync_that_keeps_the_probe_ports_out()
    {
        Assert.Null(SiteFixer.WhyNoTrial(State(true, true), elevated: true));
        Assert.Contains("администратора", SiteFixer.WhyNoTrial(State(true, true), elevated: false));
        Assert.Contains("не запущен", SiteFixer.WhyNoTrial(State(false, false), elevated: true));
        Assert.Contains("новой сборкой", SiteFixer.WhyNoTrial(State(true, false), elevated: true));
    }

    [Fact]
    public void The_vpn_summary_counts_the_recipes_it_tried()
    {
        var text = SiteFixer.ViaVpnSummary("example.org",
        [
            new SiteFixStep("как есть (десинк)", false, "DPI по TLS"),
            new SiteFixStep("рецепт «Разрез по имени»", false, "DPI по TLS"),
            new SiteFixStep("рецепт «Наложение приветствием 4pda»", false, "DPI по TLS"),
            new SiteFixStep("через VPN", true, "ответ 200"),
        ]);

        Assert.Contains("Рецептов десинка перепробовано 2", text);
        Assert.DoesNotContain("не пробовал", text);
    }

    [Fact]
    public void Dns_probing_is_placed_where_resolver_change_can_help()
    {
        // Ошибки DNS и заглушки (127.0.0.1 / 0.0.0.0): смена DNS первой, до VPN.
        Assert.Equal([RouteTry.Dns, RouteTry.Vpn],
            Kinds(RoutePlan.For(Report(BlockKind.Dns), RoutingMode.Direct, desync: true, tunnel: true, dns: true)));
        Assert.Equal([RouteTry.Dns, RouteTry.Vpn],
            Kinds(RoutePlan.For(Report(BlockKind.Sinkhole), RoutingMode.Direct, desync: true, tunnel: true, dns: true)));

        // Блок адреса / порта: другой DNS (другой узел CDN) раньше пина и VPN.
        Assert.Equal([RouteTry.Dns, RouteTry.CloudflareSpare, RouteTry.ServicePin, RouteTry.RelayPin, RouteTry.Vpn],
            Kinds(RoutePlan.For(Report(BlockKind.TlsByAddress), RoutingMode.Desync, desync: true, tunnel: true,
                cloudflare: true, servicePin: true, relay: true, dns: true)));

        // Геоблок / 403: быстрая проверка другого DNS до посредника и VPN.
        Assert.Equal([RouteTry.Dns, RouteTry.RelayPin, RouteTry.Vpn],
            Kinds(RoutePlan.For(Report(BlockKind.GeoBlock), RoutingMode.Desync, desync: true, tunnel: true, relay: true, dns: true)));
        Assert.Equal([RouteTry.Dns, RouteTry.RelayPin, RouteTry.Vpn],
            Kinds(RoutePlan.For(Report(BlockKind.Forbidden), RoutingMode.Desync, desync: true, tunnel: true, relay: true, dns: true)));

        // DPI по TLS / заморозка: сначала прямой/десинк/рецепты, затем другой DNS перед пином и VPN.
        Assert.Equal([RouteTry.Direct, RouteTry.Recipes, RouteTry.Dns, RouteTry.ServicePin, RouteTry.RelayPin, RouteTry.Vpn],
            Kinds(RoutePlan.For(Report(BlockKind.TlsDpi), RoutingMode.Desync, desync: true, tunnel: true,
                servicePin: true, relay: true, dns: true)));
        Assert.Equal([RouteTry.Preset, RouteTry.Recipes, RouteTry.Dns, RouteTry.Vpn],
            Kinds(RoutePlan.For(Report(BlockKind.Stall), RoutingMode.Direct, desync: true, tunnel: true, dns: true)));

        // На маршруте, который уже идёт через VPN, локальный подбор DNS не ставится.
        Assert.DoesNotContain(RouteTry.Dns,
            Kinds(RoutePlan.For(Report(BlockKind.Dns), RoutingMode.Proxy, desync: true, tunnel: true, dns: true)));

        // Где DNS заведомо ни при чём — шага Dns нет.
        foreach (var kind in new[] { BlockKind.BrokenCname, BlockKind.NoAddress, BlockKind.Handshake, BlockKind.ForeignFakeIp, BlockKind.RouterFakeIp, BlockKind.TunnelFailed })
        {
            Assert.DoesNotContain(RouteTry.Dns,
                Kinds(RoutePlan.For(Report(kind), RoutingMode.Desync, desync: true, tunnel: true, dns: true)));
        }
    }

    [Fact]
    public void DnsRouteProbe_builds_diverse_clean_candidates_and_excludes_active_and_intermediaries()
    {
        var split = new NetZapret.Core.AppSettings
        {
            PresetName = "Universal V14 Lite",
            SubscriptionUrl = "https://panel.example/sub",
            DirectDnsServer = "77.88.8.8",
            TunnelDnsServer = "1.1.1.1",
        }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(NetZapret.Core.DnsMode.Split);

        // При BlockKind.Full на прямом маршруте: пробуем туннельный DNS + чистые DoH без активного 77.88.8.8, без роутера и без расширенного списка.
        var (fullPrimary, fullExtended) = DnsRouteProbe.BuildCandidates(split, RoutingMode.Direct, BlockKind.Full, "192.168.1.1");
        Assert.Contains(fullPrimary, c => c.RuleDns == NetZapret.Core.DnsProfiles.Tunnel && c.ViaTunnel);
        Assert.DoesNotContain(fullPrimary, c => !c.ViaTunnel && c.DohAddress == "77.88.8.8");
        Assert.Contains(fullPrimary, c => c.RuleDns == "direct:1.1.1.1");
        Assert.Contains(fullPrimary, c => c.RuleDns == "direct:9.9.9.10");
        Assert.DoesNotContain(fullPrimary, c => c.IsRouter);
        Assert.Empty(fullExtended);

        // При BlockKind.Dns: добавляется роутер и расширенный запас чистых DoH (без посредников!).
        var (dnsPrimary, dnsExtended) = DnsRouteProbe.BuildCandidates(split, RoutingMode.Direct, BlockKind.Dns, "192.168.1.1");
        Assert.Contains(dnsPrimary, c => c.IsRouter && c.RuleDns == NetZapret.Core.DnsProfiles.Router && c.RouterAddress == "192.168.1.1");
        Assert.NotEmpty(dnsExtended);

        var intermediaryAddresses = DnsSurvey.All
            .Where(p => p.Group == DnsGroup.Intermediary && !string.IsNullOrWhiteSpace(p.TlsAddress))
            .Select(p => p.TlsAddress!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.All(dnsPrimary.Concat(dnsExtended).Where(c => c.DohAddress is not null),
            c => Assert.DoesNotContain(c.DohAddress!, intermediaryAddresses));

        // В режиме Tunnel DNS (активен туннельный): первым кандидатом идёт настроенный прямой DNS.
        var tunnelOnly = split.WithDnsMode(NetZapret.Core.DnsMode.Tunnel);
        var (tunPrimary, _) = DnsRouteProbe.BuildCandidates(tunnelOnly, RoutingMode.Direct, BlockKind.Forbidden);
        Assert.Equal(NetZapret.Core.DnsProfiles.Direct, tunPrimary[0].RuleDns);
        Assert.False(tunPrimary[0].ViaTunnel);
        Assert.DoesNotContain(tunPrimary, c => c.RuleDns == NetZapret.Core.DnsProfiles.Tunnel);
    }

    [Fact]
    public void CanApplyRouteDns_respects_engine_mode_and_ignore_flags()
    {
        var hybrid = new NetZapret.Core.AppSettings
        {
            PresetName = "Universal V14 Lite",
            WarpEnabled = true,
        }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(NetZapret.Core.DnsMode.Split);

        Assert.True(SiteFixer.CanApplyRouteDns(hybrid));
        Assert.False(SiteFixer.CanApplyRouteDns(hybrid with { IgnoreRouteDns = true }));
        Assert.False(SiteFixer.CanApplyRouteDns(hybrid with { UseRouterDns = true }));
        Assert.False(SiteFixer.CanApplyRouteDns(hybrid.With(new EngineChoice { Desync = false, Tunnel = true, IgnoreExclusions = true })));
        Assert.False(SiteFixer.CanApplyRouteDns(hybrid.With(new EngineChoice { Desync = true, Tunnel = false }) with { DnsEngineInDesync = false }));
        Assert.True(SiteFixer.CanApplyRouteDns(hybrid.With(new EngineChoice { Desync = true, Tunnel = false }) with { DnsEngineInDesync = true }));
    }

    [Fact]
    public void DnsRouteProbe_honors_current_rule_dns_and_resolves_every_curated_address()
    {
        // Каждый адрес в CuratedCleanAddresses должен соответствовать реальному чистому DoH-провайдеру в каталоге.
        foreach (var addr in DnsRouteProbe.CuratedCleanAddresses)
        {
            Assert.Contains(DnsSurvey.All, p =>
                p.Choosable
                && p.Group is not (DnsGroup.Intermediary or DnsGroup.Encrypted or DnsGroup.Mod)
                && string.Equals(p.TlsAddress, addr, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(p.TlsName)
                && !string.IsNullOrWhiteSpace(p.DohPath));
        }

        var hybrid = new NetZapret.Core.AppSettings
        {
            PresetName = "Universal V14 Lite",
            SubscriptionUrl = "https://panel.example/sub",
            DirectDnsServer = "8.8.4.4",
            TunnelDnsServer = "8.8.4.4",
        }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(NetZapret.Core.DnsMode.Split);

        // Правило с dns: tunnel — не повторяем tunnel, а ставим настроенный direct первым (плюс чистые DoH вроде ControlD).
        var (fromTunnel, _) = DnsRouteProbe.BuildCandidates(
            hybrid, RoutingMode.Desync, BlockKind.TlsByAddress, currentRuleDns: NetZapret.Core.DnsProfiles.Tunnel);
        Assert.DoesNotContain(fromTunnel, c => c.RuleDns == NetZapret.Core.DnsProfiles.Tunnel);
        Assert.Equal(NetZapret.Core.DnsProfiles.Direct, fromTunnel[0].RuleDns);
        Assert.False(fromTunnel[0].ViaTunnel);
        Assert.Equal("8.8.4.4", fromTunnel[0].DohAddress);
        Assert.Contains(fromTunnel, c => c.RuleDns == "direct:76.76.2.0");

        // Правило с dns: direct:1.1.1.1 — пропускаем 1.1.1.1, но включаем встроенные direct (8.8.4.4) и tunnel.
        var (fromCustom, _) = DnsRouteProbe.BuildCandidates(
            hybrid, RoutingMode.Desync, BlockKind.TlsByAddress, currentRuleDns: "direct:1.1.1.1");
        Assert.DoesNotContain(fromCustom, c => c.RuleDns == "direct:1.1.1.1");
        Assert.Contains(fromCustom, c => c.RuleDns == NetZapret.Core.DnsProfiles.Direct && c.DohAddress == "8.8.4.4");
        Assert.Contains(fromCustom, c => c.RuleDns == NetZapret.Core.DnsProfiles.Tunnel && c.ViaTunnel);

        // При IgnoreRouteDns == true точечный dns: tunnel не действует, поэтому активным считается direct и в кандидатах есть tunnel.
        var (ignored, _) = DnsRouteProbe.BuildCandidates(
            hybrid with { IgnoreRouteDns = true }, RoutingMode.Desync, BlockKind.TlsByAddress,
            currentRuleDns: NetZapret.Core.DnsProfiles.Tunnel);
        Assert.Contains(ignored, c => c.RuleDns == NetZapret.Core.DnsProfiles.Tunnel);
        Assert.DoesNotContain(ignored, c => c.RuleDns == NetZapret.Core.DnsProfiles.Direct);
    }

    [Theory]
    [InlineData(BlockKind.TlsDpi, true, false, true)]
    [InlineData(BlockKind.Stall, true, false, true)]
    [InlineData(BlockKind.TlsWhiteOnly, true, false, true)]
    [InlineData(BlockKind.TlsDpi, false, false, false)]
    [InlineData(BlockKind.TlsByAddress, true, false, false)]
    [InlineData(BlockKind.Full, false, false, false)]
    [InlineData(BlockKind.HttpsPort, false, false, false)]
    [InlineData(BlockKind.GeoBlock, true, false, false)]
    [InlineData(BlockKind.Forbidden, true, false, false)]
    [InlineData(BlockKind.LongHello, true, false, false)]
    [InlineData(BlockKind.None, true, true, false)]
    [InlineData(BlockKind.None, true, false, false)]
    public void DnsRouteProbe_CanTryDesyncOn_selects_only_tcp_alive_tls_or_stall_blocks(
        BlockKind kind,
        bool tcpOk,
        bool botWall,
        bool expected)
    {
        var report = new TargetReport
        {
            Host = "instagram.com",
            Tcp = new() { Ok = tcpOk },
            Tls = new() { Ok = kind is BlockKind.Stall or BlockKind.None or BlockKind.GeoBlock or BlockKind.Forbidden },
            Http = new() { Ok = false },
            Data = new() { Ok = kind is BlockKind.None, BotWall = botWall },
            Kind = kind,
        };

        Assert.Equal(expected, DnsRouteProbe.CanTryDesyncOn(report));
    }
}

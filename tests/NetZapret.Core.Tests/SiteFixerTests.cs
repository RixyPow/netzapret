using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>«Сайт не открывается»: разбор того, что вставил человек.</summary>
public sealed class SiteFixerTests
{
    [Theory]
    [InlineData("https://aternos.org/go/", "aternos.org")]
    [InlineData("pikuco.ru/tests/", "pikuco.ru")]
    [InlineData("  randstuff.ru  ", "randstuff.ru")]
    [InlineData("HTTPS://Translate.Google.com", "translate.google.com")]
    [InlineData("http://пример.рф/путь", "xn--e1afmkfd.xn--p1ai")]
    [InlineData("*.tribute.tg", "tribute.tg")]
    [InlineData("`*.tribute.tg`", "tribute.tg")]
    [InlineData("https://*.tribute.tg/app", "tribute.tg")]
    [InlineData("*.пример.рф/путь", "xn--e1afmkfd.xn--p1ai")]
    [InlineData(".tribute.tg", "tribute.tg")]
    public void Takes_the_host_from_what_people_paste(string input, string host) =>
        Assert.Equal(host, SiteFixer.HostOf(input));

    [Theory]
    [InlineData("")]
    [InlineData("localhost")]
    [InlineData("не адрес")]
    [InlineData("*.")]
    [InlineData("*.com")]
    [InlineData("a.*.tribute.tg")]
    [InlineData("https://*/path")]
    public void Rejects_what_is_not_a_site(string input) =>
        Assert.Null(SiteFixer.HostOf(input));

    [Fact]
    public void Rule_covers_the_whole_site_without_www()
    {
        Assert.Equal("*.aternos.org", SiteFixer.RuleValue("www.aternos.org"));
        Assert.Equal("*.translate.google.com", SiteFixer.RuleValue("translate.google.com"));
    }

    /// <summary>
    /// Открыл только VPN — итог называет опробованное и не обещает «только»:
    /// рецепты десинка не перебирались (14.10 — modrinth.com открылся рецептом medium).
    /// </summary>
    /// <summary>
    /// Тот же 403 через VPN, что и мимо него, — не открытие (ns.photonengine.io, 27.10).
    /// </summary>
    [Theory]
    [InlineData(200, NetZapret.Proxy.BlockKind.Forbidden, true)]
    [InlineData(403, NetZapret.Proxy.BlockKind.Forbidden, false)]
    [InlineData(403, NetZapret.Proxy.BlockKind.GeoBlock, true)]
    [InlineData(403, NetZapret.Proxy.BlockKind.TlsDpi, true)]
    [InlineData(451, NetZapret.Proxy.BlockKind.GeoBlock, false)]
    [InlineData(502, NetZapret.Proxy.BlockKind.Full, false)]
    public void The_same_refusal_through_vpn_is_not_an_opening(int code, NetZapret.Proxy.BlockKind here, bool opens)
    {
        Assert.Equal(opens, SiteFixer.TunnelOpens(code, here));
    }

    [Fact]
    public void Vpn_summary_does_not_claim_vpn_is_the_only_way()
    {
        var text = SiteFixer.ViaVpnSummary("modrinth.com",
        [
            new("как есть (напрямую)", false, "DPI по TLS"),
            new("через VPN", true, "ответ 200"),
        ]);

        Assert.StartsWith("modrinth.com не открылся (как есть (напрямую)), а через VPN открывается.", text);
        Assert.Contains("«через VPN» для *.modrinth.com", text);
        Assert.Contains("рецепты десинка я не пробовал", text);
        Assert.DoesNotContain("только через VPN", text);
    }

    [Fact]
    public void DetectGeoRefusal_catches_451_region_redirect_and_403_geo_body_but_allows_cloudflare_challenge()
    {
        Assert.NotNull(BlockCheck.DetectGeoRefusal(451, null, null));

        var regionRedirect = new Uri("https://example.com/app-unavailable-in-region");
        Assert.NotNull(BlockCheck.DetectGeoRefusal(302, regionRedirect, null));

        var normalRedirect = new Uri("https://www.example.com/login");
        Assert.Null(BlockCheck.DetectGeoRefusal(302, normalRedirect, null));

        var geoBody = "<html><body><h1>Access denied</h1><p>This service is not available in your country.</p></body></html>";
        Assert.NotNull(BlockCheck.DetectGeoRefusal(403, null, geoBody));

        // Проверка Cloudflare на робота — не отказ по стране, браузер её пройдёт.
        var cfChallenge = "<html><head><title>Just a moment...</title></head><body>Enable JavaScript and cookies to continue</body></html>";
        Assert.Null(BlockCheck.DetectGeoRefusal(403, null, cfChallenge));
        Assert.Null(BlockCheck.DetectGeoRefusal(200, null, geoBody));
    }

    [Fact]
    public void SelectRecipesToTry_skips_current_failed_recipe_before_budget()
    {
        var order = RoutePlan.ClientHelloOrder;
        var current = order[0];

        var selected = SiteFixer.SelectRecipesToTry(order, skipRecipe: current, budget: SiteFixer.RecipeBudget);

        Assert.Equal(SiteFixer.RecipeBudget, selected.Count);
        Assert.DoesNotContain(selected, r => r.Id.Equals(current, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(order[1], selected[0].Id);
        Assert.Equal(order[SiteFixer.RecipeBudget], selected[^1].Id);
    }

    [Theory]
    [InlineData(BlockKind.Dns, true, false)]
    [InlineData(BlockKind.Sinkhole, true, false)]
    [InlineData(BlockKind.TlsByAddress, true, true)]
    [InlineData(BlockKind.Full, true, true)]
    [InlineData(BlockKind.GeoBlock, true, true)]
    [InlineData(BlockKind.TlsByAddress, false, false)]
    public void ShouldDeferUnappliedDns_defers_for_blocks_but_stops_for_pure_dns_and_sinkhole(
        BlockKind kind,
        bool hasMoreSteps,
        bool expected)
    {
        Assert.Equal(expected, SiteFixer.ShouldDeferUnappliedDns(kind, hasMoreSteps));
    }

    [Fact]
    public void ApplySave_clears_stale_dns_when_switching_to_proxy_and_preserves_for_desync_and_direct()
    {
        var file = UserRulesFile.Load(Path.Combine(Path.GetTempPath(), $"nz-sitefixer-test-{Guid.NewGuid():N}.yaml"));
        file.Set(MatchKind.Domain, "*.example.com", RoutingMode.Desync, recipe: "multidisorder", dns: "direct:1.1.1.1");

        // Смена рецепта десинка и перевод на «напрямую» сохраняют рабочий точечный DNS.
        SiteFixer.ApplySave(file, "example.com", RoutingMode.Desync, recipe: "seqovl-4pda");
        Assert.Equal("direct:1.1.1.1", Assert.Single(file.Entries).Dns);

        SiteFixer.ApplySave(file, "example.com", RoutingMode.Direct);
        Assert.Equal("direct:1.1.1.1", Assert.Single(file.Entries).Dns);

        // Перевод на VPN без явного DNS снимает старый прямой dns:, чтобы имя разрешалось через туннель.
        SiteFixer.ApplySave(file, "example.com", RoutingMode.Proxy);
        Assert.Null(Assert.Single(file.Entries).Dns);
    }

    [Fact]
    public void SolutionForHost_matches_desync_ipv4_service_pins_and_skips_unrelated_or_ipv6_only()
    {
        DirectoryInfo? root = null;
        string? solutionsPath = null;

        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "config", "pin-solutions.yaml");
            if (File.Exists(candidate))
            {
                root = d;
                solutionsPath = candidate;
                break;
            }
        }

        Assert.NotNull(root);
        Assert.NotNull(solutionsPath);

        var ig = RouteSpecialPaths.SolutionForHost("instagram.com", root!.FullName, solutionsPath);
        Assert.NotNull(ig);
        Assert.Equal("config/lists/instagram.txt", ig!.Value.List);
        Assert.Equal("instagram", ig.Value.Solution.Id);

        var igWww = RouteSpecialPaths.SolutionForHost("www.instagram.com", root.FullName, solutionsPath);
        Assert.NotNull(igWww);
        Assert.Equal("instagram", igWww!.Value.Solution.Id);

        // Вариант без www находит решение с www.youtube.com.
        var yt = RouteSpecialPaths.SolutionForHost("youtube.com", root.FullName, solutionsPath);
        Assert.NotNull(yt);
        Assert.Equal("config/lists/youtube.txt", yt!.Value.List);
        Assert.Equal("youtube", yt.Value.Solution.Id);

        // Имя, которого нет в pin-solutions (или только IPv6 / desync: false), не подставляется ложно.
        Assert.Null(RouteSpecialPaths.SolutionForHost("facebook.com", root.FullName, solutionsPath));
        Assert.Null(RouteSpecialPaths.SolutionForHost("whatsapp.com", root.FullName, solutionsPath));
        Assert.Null(RouteSpecialPaths.SolutionForHost("tr.rbxcdn.com", root.FullName, solutionsPath));
        Assert.Null(RouteSpecialPaths.SolutionForHost("example.com", root.FullName, solutionsPath));
    }

    [Fact]
    public void ApplySaveServicePin_writes_hostlist_special_and_removes_shadowing_domain_rules()
    {
        var file = UserRulesFile.Load(Path.Combine(Path.GetTempPath(), $"nz-servicepin-test-{Guid.NewGuid():N}.yaml"));
        file.Set(MatchKind.Domain, "*.instagram.com", RoutingMode.Desync, recipe: "multidisorder", dns: "tunnel");
        file.Set(MatchKind.Domain, "*.unrelated.com", RoutingMode.Direct);

        bool removedShadow = SiteFixer.ApplySaveServicePin(
            file, "config/lists/instagram.txt", "instagram.com", "instagram", recipe: "seqovl-4pda");

        Assert.True(removedShadow);
        Assert.DoesNotContain(file.Entries, e => e.Match == MatchKind.Domain && e.Value == "*.instagram.com");
        Assert.Contains(file.Entries, e => e.Match == MatchKind.Domain && e.Value == "*.unrelated.com");

        var pinRule = Assert.Single(file.Entries, e => e.Match == MatchKind.HostList);
        Assert.Equal("config/lists/instagram.txt", pinRule.Value);
        Assert.Equal(RoutingMode.Desync, pinRule.Mode);
        Assert.Equal(RouteSpecial.ServicePin, pinRule.Special);
        Assert.Equal("instagram", pinRule.Pin);
        Assert.Equal("seqovl-4pda", pinRule.Recipe);
    }

    private static TargetReport FakeReport(string host, BlockKind kind, bool opens = false, bool tcpOk = false) =>
        new()
        {
            Host = host,
            Kind = kind,
            Addresses = ["198.51.100.10"],
            Answered = "198.51.100.10",
            Tcp = new() { Ok = tcpOk || opens, Detail = tcpOk || opens ? "ok" : "timeout" },
            Tls = new() { Ok = opens, Detail = opens ? "ok" : "fail" },
            Http = new() { Ok = opens, Detail = opens ? "200" : "fail" },
            Data = new() { Ok = opens, Detail = opens ? "ok" : "fail" },
        };

    [Fact]
    public async Task ConfirmIpBlockAsync_rechecks_ip_block_and_skips_recheck_for_non_ip_blocks()
    {
        var steps = new List<SiteFixStep>();
        int calls = 0;

        // Не IP-бан (TlsDpi) — перепроверка не запускается.
        var dpi = FakeReport("example.com", BlockKind.TlsDpi, tcpOk: true);
        var unchanged = await SiteFixer.ConfirmIpBlockAsync(
            dpi,
            _ => { calls++; return Task.FromResult(dpi); },
            steps.Add,
            progress: null,
            "example.com",
            "десинк",
            CancellationToken.None,
            delay: TimeSpan.Zero);

        Assert.Equal(0, calls);
        Assert.Empty(steps);
        Assert.Equal(BlockKind.TlsDpi, unchanged.Kind);

        // Первичный IP-бан (Full), но перепроверка показала TlsDpi — подменяет вердикт и даёт пойти в рецепты.
        var full = FakeReport("example.com", BlockKind.Full);
        var recovered = await SiteFixer.ConfirmIpBlockAsync(
            full,
            _ => { calls++; return Task.FromResult(dpi); },
            steps.Add,
            progress: null,
            "example.com",
            "десинк",
            CancellationToken.None,
            delay: TimeSpan.Zero);

        Assert.Equal(1, calls);
        Assert.Single(steps);
        Assert.Equal(BlockKind.TlsDpi, recovered.Kind);
        Assert.DoesNotContain("подтверждено", steps[0].Detail);

        // Первичный IP-бан подтвердился повторно.
        steps.Clear();
        var confirmed = await SiteFixer.ConfirmIpBlockAsync(
            full,
            _ => { calls++; return Task.FromResult(FakeReport("example.com", BlockKind.TlsByAddress, tcpOk: true)); },
            steps.Add,
            progress: null,
            "example.com",
            "десинк",
            CancellationToken.None,
            delay: TimeSpan.Zero);

        Assert.Equal(2, calls);
        Assert.Single(steps);
        Assert.Equal(BlockKind.TlsByAddress, confirmed.Kind);
        Assert.Contains("подтверждено", steps[0].Detail);
    }

    [Fact]
    public void BuildIpBlockRecipePickResult_prefers_working_or_desync_dns_before_vpn()
    {
        var settings = new AppSettings
        {
            Mode = OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            SubscriptionUrl = "https://example.invalid/sub",
        };
        var banned = FakeReport("blocked.example", BlockKind.Full);

        // 1) Другой DNS дал рабочий IP -> рекомендует DNS / Автоподбор, а не VPN.
        var workingMatch = new DnsProbeMatch("direct:1.1.1.1", "Cloudflare", "203.0.113.5", FakeReport("blocked.example", BlockKind.None, opens: true));
        var workingOutcome = new DnsProbeOutcome(workingMatch, CandidatesQueried: 3, NewAddressesTried: 1);
        var workingSteps = new List<SiteFixStep>();
        SiteFixer.RecordIpBlockDnsStep(workingOutcome, workingSteps.Add);
        var workingResult = SiteFixer.BuildIpBlockRecipePickResult("blocked.example", banned, settings, workingOutcome, workingSteps);

        Assert.Equal("direct:1.1.1.1", workingResult.Dns);
        Assert.Equal("Cloudflare", workingResult.DnsLabel);
        Assert.Contains("203.0.113.5", workingResult.Summary);
        Assert.Contains("VPN не нужен", workingResult.Advice);
        Assert.True(Assert.Single(workingSteps).Works);

        // 2) Другой DNS дал TCP-живой IP (блокируется только TLS/SNI) -> рекомендует связку DNS + десинк.
        var desyncCandidate = new DnsProbeMatch("direct:8.8.4.4", "Google", "203.0.113.6", FakeReport("blocked.example", BlockKind.TlsDpi, tcpOk: true));
        var desyncOutcome = new DnsProbeOutcome(null, CandidatesQueried: 3, NewAddressesTried: 1, DesyncCandidates: [desyncCandidate]);
        var desyncSteps = new List<SiteFixStep>();
        SiteFixer.RecordIpBlockDnsStep(desyncOutcome, desyncSteps.Add);
        var desyncResult = SiteFixer.BuildIpBlockRecipePickResult("blocked.example", banned, settings, desyncOutcome, desyncSteps);

        Assert.Equal("direct:8.8.4.4", desyncResult.Dns);
        Assert.Contains("связкой", desyncResult.Summary);
        Assert.Contains("Автоподбор", desyncResult.Advice);

        // 3) Другие DNS не дали рабочего адреса -> советует VPN без рецептов.
        var noneOutcome = new DnsProbeOutcome(null, CandidatesQueried: 4, NewAddressesTried: 0);
        var noneSteps = new List<SiteFixStep>();
        SiteFixer.RecordIpBlockDnsStep(noneOutcome, noneSteps.Add);
        var noneResult = SiteFixer.BuildIpBlockRecipePickResult("blocked.example", banned, settings, noneOutcome, noneSteps);

        Assert.Null(noneResult.Dns);
        Assert.Contains("другие DNS-резолверы не дали рабочего адреса", noneResult.Summary);
        Assert.Contains("Через VPN", noneResult.Advice);
        Assert.False(Assert.Single(noneSteps).Works);
    }

    [Fact]
    public async Task ResolveSyntheticProbeIpAsync_resolves_parent_zone_and_skips_fakeip_only_for_catalog_probes()
    {
        Assert.True(NetZapret.Core.Services.ServiceCatalog.IsSyntheticProbe("probe.discord.media"));
        Assert.False(NetZapret.Core.Services.ServiceCatalog.IsSyntheticProbe("typo.github.com"));
        Assert.False(NetZapret.Core.Services.ServiceCatalog.IsSyntheticProbe("redirector.googlevideo.com"));

        // 1) Для синтетической пробы берёт IP ближайшей родительской зоны (discord.media).
        var queried = new List<string>();
        var ip = await SiteFixer.ResolveSyntheticProbeIpAsync(
            "probe.discord.media",
            CancellationToken.None,
            dnsResolve: (zone, _) =>
            {
                queried.Add(zone);
                return Task.FromResult(new[] { System.Net.IPAddress.Parse("162.159.137.234") });
            },
            dohResolve: (_, _) => Task.FromResult<string?>(null));

        Assert.Equal("162.159.137.234", ip?.ToString());
        Assert.Equal(["discord.media"], queried);

        // 2) Если системный DNS вернул FakeIP (198.18.x.x), добирает настоящий IP через DoH.
        var dohQueried = new List<string>();
        var realIp = await SiteFixer.ResolveSyntheticProbeIpAsync(
            "probe.discord.media",
            CancellationToken.None,
            dnsResolve: (_, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse("198.18.0.42") }),
            dohResolve: (zone, _) =>
            {
                dohQueried.Add(zone);
                return Task.FromResult<string?>("162.159.129.235");
            });

        Assert.Equal("162.159.129.235", realIp?.ToString());
        Assert.Equal(["discord.media"], dohQueried);

        // 3) Обычное несуществующее имя НЕ подменяется родительской зоной.
        bool called = false;
        var regular = await SiteFixer.ResolveSyntheticProbeIpAsync(
            "typo.github.com",
            CancellationToken.None,
            dnsResolve: (_, _) => { called = true; return Task.FromResult(Array.Empty<System.Net.IPAddress>()); },
            dohResolve: (_, _) => { called = true; return Task.FromResult<string?>(null); });

        Assert.Null(regular);
        Assert.False(called);
    }

    [Fact]
    public void NormalizeSyntheticProbeReport_treats_cloudflare_403_and_botwall_as_open_but_keeps_blocks()
    {
        var cf403 = new TargetReport
        {
            Host = "probe.discord.media",
            Tcp = new ProbeOutcome { Ok = true },
            Tls = new ProbeOutcome { Ok = true },
            Http = new ProbeOutcome { Ok = false },
            Data = new ProbeOutcome { Ok = true, Forbidden = true, StatusCode = 403, Received = 4546 },
            Kind = BlockKind.Forbidden,
            Answered = "162.159.137.234",
        };
        var normalized403 = SiteFixer.NormalizeSyntheticProbeReport(cf403);
        Assert.Equal(BlockKind.None, normalized403.Kind);
        Assert.True(normalized403.Opens);
        Assert.False(normalized403.Data.Forbidden);

        var botWall = new TargetReport
        {
            Host = "probe.discord.media",
            Tcp = new ProbeOutcome { Ok = true },
            Tls = new ProbeOutcome { Ok = true },
            Http = new ProbeOutcome { Ok = false },
            Data = new ProbeOutcome { Ok = true, BotWall = true, StatusCode = 200, Received = 5000 },
            Kind = BlockKind.None,
            Answered = "162.159.137.234",
        };
        var normalizedWall = SiteFixer.NormalizeSyntheticProbeReport(botWall);
        Assert.True(normalizedWall.Opens);
        Assert.False(normalizedWall.BehindBotWall);

        // Настоящие блокировки (TLS DPI, Stall, GeoBlock) не считаются открытием.
        var tlsDpi = FakeReport("probe.discord.media", BlockKind.TlsDpi, tcpOk: true);
        Assert.False(SiteFixer.NormalizeSyntheticProbeReport(tlsDpi).Opens);

        var geo = new TargetReport
        {
            Host = "probe.discord.media",
            Tcp = new ProbeOutcome { Ok = true },
            Tls = new ProbeOutcome { Ok = true },
            Http = new ProbeOutcome { Ok = false },
            Data = new ProbeOutcome { Ok = true, Refused = true, StatusCode = 451, Received = 500 },
            Kind = BlockKind.GeoBlock,
        };
        Assert.False(SiteFixer.NormalizeSyntheticProbeReport(geo).Opens);
    }
}

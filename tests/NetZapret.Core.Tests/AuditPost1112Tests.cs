using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetZapret.Core;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Core.Updates;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Регрессионные тесты по итогам аудита коммитов после v1.11.2 (блоки A–D):
/// Split-DNS/ProxyStrict/FakeIP/коллизии тегов/приоритеты правил, SiteFixer/RoutePlan/Signatures,
/// отчёты/секреты, защита пресетов модов, бинарная совместимость ModApi и проверка путей ZIP.
/// </summary>
public sealed class AuditPost1112Tests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "nz-audit1112-" + Guid.NewGuid().ToString("N"));

    public AuditPost1112Tests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); }
        catch (IOException) { }
    }

    private static ProxyServer SampleServer() => new()
    {
        Protocol = ProxyProtocol.Hysteria2,
        Tag = "de-node",
        Host = "example.com",
        Port = 4443,
        Credential = "PLACEHOLDER",
        Security = "tls",
    };

    [Fact]
    public void C1_ProxyStrict_with_SplitDns_routes_all_dns_through_tunnel_without_direct_failover()
    {
        var rules = RuleSetLoader.Load("""
            mode: proxy_strict
            rules:
              - match: domain
                value: "*.ru"
                mode: direct
            """).RuleSet;

        var compiled = new SingBoxConfigCompiler().Compile(rules, [SampleServer()], new SingBoxOptions
        {
            DnsMode = DnsMode.Split,
            Scope = TunnelScope.Everything,
            DnsServer = "8.8.4.4",
            DirectDnsServer = "77.88.8.8",
            TunnelDnsServer = "1.1.1.1",
            DnsSpare = DnsSurvey.All.First(p => p.TlsAddress == "9.9.9.9"),
            DnsTcpFallback = true,
        });

        var (ok, said) = SingBoxCheck.Run(compiled.Json);
        Assert.True(ok, said);

        var root = JsonNode.Parse(compiled.Json)!.AsObject();
        var dnsServers = root["dns"]!["servers"]!.AsArray().Select(n => n!.AsObject()).ToList();

        var remote = Assert.Single(dnsServers, s => (string?)s["tag"] == "remote");
        Assert.Equal("auto", (string?)remote["detour"]);
        Assert.DoesNotContain(dnsServers, s => (string?)s["tag"] == SingBoxOptions.DnsSpareTag);
        Assert.DoesNotContain(dnsServers, s => (string?)s["tag"] == SingBoxOptions.DnsTcpTag);
        Assert.DoesNotContain(dnsServers, s => (string?)s["tag"] == SingBoxOptions.DnsDirectTag);

        // Сторож прямого DNS не должен принимать туннельный remote за прямой апстрим.
        Assert.Null(DnsUpstream.FromJson(compiled.Json));

        var settings = new AppSettings
        {
            SubscriptionUrl = "https://panel.example/sub",
            DnsMode = DnsMode.Split,
            DirectDnsServer = "8.8.4.4",
            SpareDnsServer = "9.9.9.9",
        }.With(new EngineChoice { Desync = false, Tunnel = true, IgnoreExclusions = true });

        Assert.Empty(DohDesyncTargets.FromSettings(settings));
    }

    [Fact]
    public void C4_ProxyAll_without_FakeIp_and_with_per_rule_dns_compiles_valid_singbox_config()
    {
        var rules = RuleSetLoader.Load("""
            mode: proxy_all
            rules:
              - match: domain
                value: "*.example.org"
                mode: proxy
                dns: direct:8.8.4.4
              - match: domain
                value: "*.ru"
                mode: direct
            """).RuleSet;

        var compiled = new SingBoxConfigCompiler().Compile(rules, [SampleServer()], new SingBoxOptions
        {
            DnsMode = DnsMode.Tunnel,
            Scope = TunnelScope.Everything,
            FakeIpInFullTunnel = false,
            DnsServer = "1.1.1.1",
        });

        var (ok, said) = SingBoxCheck.Run(compiled.Json);
        Assert.True(ok, said);

        var root = JsonNode.Parse(compiled.Json)!.AsObject();
        var dnsRules = root["dns"]!["rules"]!.AsArray().Select(n => n!.AsObject()).ToList();
        Assert.DoesNotContain(dnsRules, r => (string?)r["server"] == "fake");
    }

    [Fact]
    public void C5_colliding_inline_dns_hosts_get_distinct_server_tags_and_custom_prefix_is_reserved()
    {
        Assert.False(DnsProfiles.TryNormalize(new DnsProfile
        {
            Id = "custom",
            Name = "Reserved",
            Server = "8.8.4.4",
        }, out _, out _));

        Assert.False(DnsProfiles.TryNormalize(new DnsProfile
        {
            Id = "custom-direct-1-1-1-1",
            Name = "Reserved Prefix",
            Server = "1.1.1.1",
        }, out _, out _));

        var rules = RuleSetLoader.Load("""
            mode: selective
            rules:
              - match: domain
                value: "one.example"
                mode: direct
                dns: "direct:a.b-c.example"
              - match: domain
                value: "two.example"
                mode: direct
                dns: "direct:a-b.c.example"
            """).RuleSet;

        var compiled = new SingBoxConfigCompiler().Compile(rules, [SampleServer()], new SingBoxOptions
        {
            DnsMode = DnsMode.Split,
            Scope = TunnelScope.ProxyOnly,
        });

        var (ok, said) = SingBoxCheck.Run(compiled.Json);
        Assert.True(ok, said);

        var tags = JsonNode.Parse(compiled.Json)!["dns"]!["servers"]!.AsArray()
            .Select(s => (string?)s!["tag"])
            .Where(t => t is not null)
            .ToList();
        Assert.Equal(tags.Count, tags.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void H1_Selective_with_Everything_scope_and_SplitDns_keeps_direct_and_custom_dns_above_fakeip()
    {
        var rules = RuleSetLoader.Load("""
            mode: selective
            rules:
              - match: domain
                value: "*.ru"
                mode: direct
              - match: domain
                value: "special.example"
                mode: direct
                dns: "direct:77.88.8.8"
              - match: domain
                value: "*.rutracker.org"
                mode: proxy
              - match: process
                value: "browser.exe"
                mode: proxy
            """).RuleSet;

        var compiled = new SingBoxConfigCompiler().Compile(rules, [SampleServer()], new SingBoxOptions
        {
            DnsMode = DnsMode.Split,
            Scope = TunnelScope.Everything,
            DirectDnsServer = "8.8.4.4",
            TunnelDnsServer = "1.1.1.1",
        });

        var (ok, said) = SingBoxCheck.Run(compiled.Json);
        Assert.True(ok, said);

        var dnsRules = JsonNode.Parse(compiled.Json)!["dns"]!["rules"]!.AsArray()
            .Select(n => n!.AsObject())
            .ToList();

        int ruIdx = dnsRules.FindIndex(r =>
            (string?)r["server"] == SingBoxOptions.DnsDirectTag
            && r["domain_suffix"] is JsonArray arr && arr.Any(x => (string?)x == "ru"));
        int specialIdx = dnsRules.FindIndex(r =>
            r["domain"] is JsonArray arr && arr.Any(x => (string?)x == "special.example"));
        int blanketFakeIdx = dnsRules.FindIndex(r =>
            (string?)r["server"] == "fake"
            && !r.ContainsKey("domain") && !r.ContainsKey("domain_suffix") && !r.ContainsKey("domain_regex"));

        Assert.True(ruIdx >= 0, "*.ru должен резолвиться через dns-direct");
        Assert.True(specialIdx >= 0, "special.example должен сохранить точечный dns:");
        Assert.True(blanketFakeIdx > ruIdx && blanketFakeIdx > specialIdx, "общий FakeIP должен стоять ниже явных прямых правил");
    }

    [Fact]
    public void H2_DesyncOnly_DnsEngine_emits_per_rule_dns_overrides_and_passes_singbox_check()
    {
        var rules = RuleSetLoader.Load("""
            mode: desync_only
            rules:
              - match: domain
                value: "*.tmdb.org"
                mode: desync
                dns: "direct:77.88.8.8"
            """).RuleSet;

        var settings = new AppSettings
        {
            PresetName = "Universal V13",
            DnsEngineInDesync = true,
            DirectDnsServer = "8.8.4.4",
        }.With(new EngineChoice { Desync = true, Tunnel = false });

        var compiled = DnsEngine.Compile(
            settings,
            ["8.8.8.8/32"],
            new Dictionary<string, string>(),
            EngineKeys.Generate(),
            ruleSet: rules);

        var (ok, said) = SingBoxCheck.Run(compiled.Json);
        Assert.True(ok, said);

        var dnsRules = JsonNode.Parse(compiled.Json)!["dns"]!["rules"]!.AsArray()
            .Select(n => n!.AsObject())
            .ToList();
        Assert.Contains(dnsRules, r =>
            r["domain_suffix"] is JsonArray arr && arr.Any(x => (string?)x == "tmdb.org")
            && ((string?)r["server"])?.StartsWith("dns-profile-custom-", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void H3_and_H4_ProxyAll_keeps_per_rule_dns_on_desync_and_proxy_rules()
    {
        var rules = RuleSetLoader.Load("""
            mode: proxy_all
            rules:
              - match: domain
                value: "media.example"
                mode: desync
                dns: "direct:77.88.8.8"
              - match: domain
                value: "api.example"
                mode: proxy
                dns: "tunnel:9.9.9.9"
            """).RuleSet;

        var split = new SingBoxConfigCompiler().Compile(rules, [SampleServer()], new SingBoxOptions
        {
            DnsMode = DnsMode.Split,
            Scope = TunnelScope.Everything,
        });
        var (okSplit, saidSplit) = SingBoxCheck.Run(split.Json);
        Assert.True(okSplit, saidSplit);

        var splitRules = JsonNode.Parse(split.Json)!["dns"]!["rules"]!.AsArray().Select(n => n!.AsObject()).ToList();
        // В ProxyAll правило desync с dns: конвертируется в Proxy и получает FakeIP на A/AAAA.
        Assert.Contains(splitRules, r =>
            (string?)r["server"] == "fake"
            && r["domain"] is JsonArray arr && arr.Any(x => (string?)x == "media.example"));

        var tunnel = new SingBoxConfigCompiler().Compile(rules, [SampleServer()], new SingBoxOptions
        {
            DnsMode = DnsMode.Tunnel,
            Scope = TunnelScope.Everything,
        });
        var (okTun, saidTun) = SingBoxCheck.Run(tunnel.Json);
        Assert.True(okTun, saidTun);

        var tunRules = JsonNode.Parse(tunnel.Json)!["dns"]!["rules"]!.AsArray().Select(n => n!.AsObject()).ToList();
        Assert.Contains(tunRules, r =>
            r["domain"] is JsonArray arr && arr.Any(x => (string?)x == "api.example")
            && ((string?)r["server"])?.StartsWith("dns-profile-custom-", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void H6_earlyBypassRegexes_does_not_hoist_filename_direct_above_full_path_proxy()
    {
        var rules = RuleSetLoader.Load("""
            mode: selective
            rules:
              - match: process
                value: 'C:\Games\game.exe'
                mode: proxy
              - match: process
                value: 'game.exe'
                mode: direct
            """).RuleSet;

        var compiled = new SingBoxConfigCompiler().Compile(rules, [SampleServer()], new SingBoxOptions
        {
            Scope = TunnelScope.Everything,
        });

        var routeRules = JsonNode.Parse(compiled.Json)!["route"]!["rules"]!.AsArray()
            .Select(n => n!.AsObject())
            .ToList();

        int proxyPathIdx = routeRules.FindIndex(r =>
            (string?)r["outbound"] == "auto"
            && r["process_path_regex"] is JsonArray arr && arr.Any(x => ((string?)x)?.Contains("Games", StringComparison.OrdinalIgnoreCase) == true));
        int directNameIdx = routeRules.FindIndex(r =>
            (string?)r["outbound"] == "direct"
            && r["process_name"] is JsonArray arr && arr.Any(x => string.Equals((string?)x, "game.exe", StringComparison.OrdinalIgnoreCase)));

        Assert.True(proxyPathIdx >= 0);
        Assert.True(directNameIdx < 0 || directNameIdx > proxyPathIdx,
            "game.exe -> direct не должен обгонять верхнее правило C:\\Games\\game.exe -> proxy");
    }

    [Fact]
    public void H7_RoutePlan_omits_Dns_for_PinFirst_GeoBlock()
    {
        var report = new TargetReport
        {
            Host = "gemini.google.com",
            Kind = BlockKind.GeoBlock,
            PinFirst = true,
            Tcp = new() { Ok = true },
            Tls = new() { Ok = true },
            Http = new() { Ok = true },
            Data = new() { Ok = false, StatusCode = 200 },
        };

        var plan = RoutePlan.For(report, RoutingMode.Direct, desync: true, tunnel: true, relay: true, dns: true);

        Assert.DoesNotContain(plan.Steps, s => s.Kind == RouteTry.Dns);
        Assert.Contains(plan.Steps, s => s.Kind == RouteTry.RelayPin);
    }

    [Fact]
    public void H14_Signatures_ShieldExcluded_ignores_geo_forbidden_dns_and_tunnel_bypass()
    {
        var reports = new List<TargetReport>
        {
            new() { Host = "geo.example", Kind = BlockKind.GeoBlock, Tcp = new() { Ok = true }, Tls = new() { Ok = true }, Http = new() { Ok = true }, Data = new() { Ok = false } },
            new() { Host = "forbid.example", Kind = BlockKind.Forbidden, Tcp = new() { Ok = true }, Tls = new() { Ok = true }, Http = new() { Ok = true }, Data = new() { Ok = false, StatusCode = 403 } },
            new() { Host = "dns.example", Kind = BlockKind.Dns, Tcp = new() { Ok = false }, Tls = new() { Ok = false }, Http = new() { Ok = false }, Data = new() { Ok = false } },
            new() { Host = "tun.example", Kind = BlockKind.TlsDpi, Tcp = new() { Ok = true }, Tls = new() { Ok = false, Reset = true }, Http = new() { Ok = false }, Data = new() { Ok = false } },
        };
        var bypasses = new Dictionary<string, DesyncBypass>(StringComparer.OrdinalIgnoreCase)
        {
            ["geo.example"] = DesyncBypass.Direct,
            ["forbid.example"] = DesyncBypass.Direct,
            ["dns.example"] = DesyncBypass.Direct,
            ["tun.example"] = DesyncBypass.Tunnel,
        };

        var findings = Signatures.Find(reports, bypasses: bypasses);

        Assert.DoesNotContain(findings, f => f.Signature == Signatures.ShieldExcluded);
    }

    [Fact]
    public void C3_and_M17_DnsRouteProbe_ActiveDnsFor_returns_null_when_dns_engine_inactive_or_dnscrypt()
    {
        var desyncNoEngine = new AppSettings
        {
            PresetName = "Universal V13",
            DnsEngineInDesync = false,
            DirectDnsServer = "8.8.4.4",
        }.With(new EngineChoice { Desync = true, Tunnel = false });

        var inactive = DnsRouteProbe.ActiveDnsFor(desyncNoEngine, RoutingMode.Desync, currentRuleDns: null);
        Assert.Null(inactive.Address);
        Assert.Null(inactive.RuleDns);

        Assert.True(CustomDnsResolvers.TryRegister(
            modId: "testaudit",
            localId: "loopback",
            name: "Test Local",
            note: null,
            type: "udp",
            host: "127.0.0.1",
            port: 5355,
            serverName: null,
            path: null,
            bypassProcessNames: null,
            bypassHosts: null,
            out var registered,
            out var err), err);
        try
        {
            var withLoopbackMod = new AppSettings
            {
                SubscriptionUrl = "https://panel.example/sub",
                ModDns = registered!.Id,
            }.With(new EngineChoice { Desync = true, Tunnel = true });

            var modResult = DnsRouteProbe.ActiveDnsFor(withLoopbackMod, RoutingMode.Direct, currentRuleDns: null);
            Assert.Null(modResult.Address);
            Assert.Null(modResult.RuleDns);
        }
        finally
        {
            CustomDnsResolvers.Unregister(registered!.Id);
            CustomDnsResolvers.SetDnsEngineRequired("testaudit", false);
        }
    }

    [Fact]
    public void H16_and_M1_SupportReport_masks_custom_doh_path_and_redacts_json_escaped_userprofile()
    {
        var root = Path.Combine(_temp, "report-root");
        Directory.CreateDirectory(Path.Combine(root, "config"));
        Directory.CreateDirectory(Path.Combine(root, "reports"));

        var settings = new AppSettings
        {
            SubscriptionUrl = "https://secret.panel/token123",
            DnsProfiles =
            [
                new DnsProfile
                {
                    Id = "nextdns",
                    Name = "NextDNS",
                    Server = "45.90.28.0",
                    Type = "https",
                    Path = "/a1b2c3d4-secret",
                },
                new DnsProfile
                {
                    Id = "std",
                    Name = "Standard",
                    Server = "8.8.4.4",
                    Type = "https",
                    Path = "/dns-query",
                },
            ],
        };
        settings.Save(Path.Combine(root, "config", "netzapret.json"));

        var res = SupportReport.Create("1.12.0", root: root, machine: false);
        using var zip = ZipFile.OpenRead(res.Path);
        var entry = zip.GetEntry("settings.json");
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
        var json = reader.ReadToEnd();

        Assert.DoesNotContain("a1b2c3d4-secret", json, StringComparison.Ordinal);
        Assert.Contains("/<скрыт>", json, StringComparison.Ordinal);
        Assert.Contains("/dns-query", json, StringComparison.Ordinal);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
        {
            var encoded = JsonEncodedText.Encode(profile).ToString();
            var redacted = SupportReport.Redact($"{{\"path\":\"{encoded}\\\\file.txt\"}}", []);
            Assert.DoesNotContain(encoded, redacted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("%USERPROFILE%", redacted, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("--filter-tcp=443\u000B--interpreter")]
    [InlineData("--filter-tcp=443\u00A0--wf-save=out.txt")]
    [InlineData("--interp")]
    [InlineData("--wf-s=out.txt")]
    [InlineData("--writ=/tmp")]
    [InlineData("--lua-d=orchestra:db=a.db")]
    [InlineData("--hostlist-a=auto.txt")]
    [InlineData("--lua-desync")]
    [InlineData("--lua-init=@../evil.lua")]
    [InlineData("--lua-init=@\\\\server\\share\\evil.lua")]
    [InlineData("--lua-init=@C:/Windows/evil.lua")]
    [InlineData("-d")]
    public void H17_FindDangerousWinwsFlag_blocks_whitespace_abbreviations_and_unsafe_lua_init(string content)
    {
        var file = Path.Combine(_temp, $"preset-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, content, Encoding.UTF8);
        Assert.NotNull(ModDiscovery.FindDangerousWinwsFlag(file));
    }

    [Fact]
    public void H17_FindDangerousWinwsFlag_allows_safe_mod_preset_with_spaces_in_name()
    {
        var file = Path.Combine(_temp, "safe-mod-preset.txt");
        File.WriteAllText(file, """
            # Description: Безопасный пресет
            --lua-init=@lua/zapret-lib.lua
            --wf-tcp-out=80,443
            --new
            --name=Discord звонки/чаты (UDP)
            --filter-udp=50000-50099
            --lua-desync=fake:blob=fake_default_quic:repeats=6
            """, Encoding.UTF8);

        Assert.Null(ModDiscovery.FindDangerousWinwsFlag(file));
    }

    [Fact]
    public void M3_and_M6_explicit_router_dns_works_even_when_local_zones_disabled_and_spare_none_disables_spare()
    {
        var rules = RuleSetLoader.Load("""
            mode: selective
            rules:
              - match: domain
                value: "corp.local.example"
                mode: direct
                dns: router
            """).RuleSet;

        var compiled = new SingBoxConfigCompiler().Compile(rules, [SampleServer()], new SingBoxOptions
        {
            DnsMode = DnsMode.Split,
            Scope = TunnelScope.ProxyOnly,
            LocalZonesRouterAddress = "192.168.1.1",
            LocalZonesRouterInterface = "Ethernet",
            RouteLocalZonesToRouter = false,
            DnsSpare = null,
        });

        var (ok, said) = SingBoxCheck.Run(compiled.Json);
        Assert.True(ok, said);

        var servers = JsonNode.Parse(compiled.Json)!["dns"]!["servers"]!.AsArray().Select(s => s!.AsObject()).ToList();
        Assert.Contains(servers, s => (string?)s["tag"] == SingBoxOptions.DnsRouterTag);
        Assert.DoesNotContain(servers, s => (string?)s["tag"] == SingBoxOptions.DnsSpareTag);

        var settingsNoSpare = new AppSettings
        {
            SubscriptionUrl = "https://panel.example/sub",
            DnsMode = DnsMode.Split,
            DirectDnsServer = "8.8.4.4",
            SpareDnsServer = "none",
        }.With(new EngineChoice { Desync = true, Tunnel = true });

        var targets = DohDesyncTargets.FromSettings(settingsNoSpare);
        Assert.DoesNotContain(targets, t => string.Equals(t.ServerName, "dns.quad9.net", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void M11_UserRulesFile_normalizes_default_dns_and_ProgramRoutesMigration_preserves_dns_and_recipe()
    {
        var path = Path.Combine(_temp, "rules.user.yaml");
        var file = UserRulesFile.Load(path);
        file.Set(MatchKind.Domain, "example.com", RoutingMode.Direct, dns: "default");
        Assert.Null(Assert.Single(file.Entries).Dns);

        file.SetSpecial(MatchKind.HostList, "config/lists/youtube.txt", RouteSpecial.ServicePin, pin: "youtube", dns: "direct:77.88.8.8");
        var yt = file.Entries.Single(e => e.Value == "config/lists/youtube.txt");
        Assert.Equal("direct:77.88.8.8", yt.Dns);

        var migDir = Path.Combine(_temp, "mig");
        Directory.CreateDirectory(migDir);
        var settingsPath = Path.Combine(migDir, "netzapret.json");
        var rulesPath = Path.Combine(migDir, "rules.user.yaml");

        new AppSettings
        {
            ProgramRoutes =
            [
                new ProgramRoute("dnsapp.exe", AutoFill: true),
                new ProgramRoute("poolapp.exe", AutoFill: true),
            ],
        }.Save(settingsPath);

        var migRules = UserRulesFile.Load(rulesPath);
        migRules.Set(MatchKind.HostList, ProgramRoutes.DomainsPath("dnsapp.exe"), RoutingMode.Direct, dns: "direct:77.88.8.8");
        migRules.Set(MatchKind.HostList, ProgramRoutes.AddressesPath("dnsapp.exe"), RoutingMode.Direct);
        migRules.Set(MatchKind.HostList, ProgramRoutes.DomainsPath("poolapp.exe"), RoutingMode.Proxy, server: "pool:de");
        migRules.Set(MatchKind.HostList, ProgramRoutes.AddressesPath("poolapp.exe"), RoutingMode.Proxy);
        migRules.Save();

        var migrated = ProgramRoutesMigration.MigrateOnce(settingsPath, rulesPath);
        Assert.Empty(migrated.MigratedFolders);
        Assert.Contains("dnsapp.exe", migrated.KeptMixed, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("poolapp.exe", migrated.KeptMixed, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void M23_UpdateInstaller_rejects_ads_trailing_space_dot_and_reserved_names()
    {
        Assert.False(UpdateInstaller.IsSafeArchiveEntryPath("config/netzapret.json:ads"));
        Assert.False(UpdateInstaller.IsSafeArchiveEntryPath("config /netzapret.json"));
        Assert.False(UpdateInstaller.IsSafeArchiveEntryPath("config/netzapret.json "));
        Assert.False(UpdateInstaller.IsSafeArchiveEntryPath("config/netzapret.json."));
        Assert.False(UpdateInstaller.IsSafeArchiveEntryPath("config/CON.txt"));
        Assert.False(UpdateInstaller.IsSafeArchiveEntryPath("../escape.txt"));
        Assert.True(UpdateInstaller.IsSafeArchiveEntryPath("config/lists/youtube.txt"));
    }
}

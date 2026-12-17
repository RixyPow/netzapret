using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Генерация singbox.json для Split-DNS: разделение direct / proxy / desync,
/// реальный резолв WireGuard поверх FakeIP, локальные зоны, отсутствие петель bootstrap
/// и запрет тихого отката на открытый TCP:53.
/// </summary>
public sealed class SplitDnsCompilerTests
{
    private static readonly ProxyServer WireGuardExit = new()
    {
        Protocol = ProxyProtocol.Wireguard,
        Tag = "WG-DE",
        Host = "vpn.example.net",
        Port = 51820,
        Credential = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
        PeerPublicKey = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=",
        LocalAddresses = ["10.0.0.2/32"],
    };

    private const string HybridYaml = """
        mode: selective
        rules:
          - match: domain
            value: "api.blocked.example"
            mode: direct
          - match: domain
            value: "*.blocked.example"
            mode: proxy
          - match: domain
            value: "*.desynced.example"
            mode: desync
          - match: domain
            value: "*.ru"
            mode: direct
        default:
          mode: direct
        """;

    private static (JsonElement Root, string Json) Compile(string yaml, SingBoxOptions options, params ProxyServer[] servers)
    {
        var loaded = RuleSetLoader.Load(yaml);
        var json = new SingBoxConfigCompiler().Compile(
            loaded.RuleSet,
            servers.Length == 0 ? [WireGuardExit] : servers,
            options).Json;
        var root = JsonDocument.Parse(json).RootElement;
        return (root, json);
    }

    private static JsonElement DnsServer(JsonElement root, string tag) =>
        root.GetProperty("dns").GetProperty("servers").EnumerateArray()
            .Single(s => s.GetProperty("tag").GetString() == tag);

    [Fact]
    public void SplitDns_builds_separate_direct_and_tunnel_upstreams_without_plaintext_tcp_fallback()
    {
        var (root, json) = Compile(HybridYaml, new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Split,
            DnsServerAddresses = ["192.168.31.1/32"],
            DirectDnsServer = "77.88.8.8",
            DirectDnsServerName = "common.dot.dns.yandex.net",
            TunnelDnsServer = "1.1.1.1",
            TunnelDnsServerName = "cloudflare-dns.com",
            DnsSpare = DnsSpare.For("77.88.8.8"),
            HandleLocalZones = true,
            LocalZonesRouterAddress = "192.168.31.1",
            LocalZonesRouterInterface = "Ethernet 4",
            PanelHosts = ["panel.example.net"],
        });

        var dns = root.GetProperty("dns");
        var servers = dns.GetProperty("servers").EnumerateArray().ToList();

        var dnsTunnel = DnsServer(root, SingBoxOptions.DnsTunnelTag);
        Assert.Equal("https", dnsTunnel.GetProperty("type").GetString());
        Assert.Equal("1.1.1.1", dnsTunnel.GetProperty("server").GetString());
        Assert.Equal("cloudflare-dns.com", dnsTunnel.GetProperty("tls").GetProperty("server_name").GetString());
        Assert.Equal("auto", dnsTunnel.GetProperty("detour").GetString());

        var dnsDirect = DnsServer(root, SingBoxOptions.DnsDirectTag);
        Assert.Equal("https", dnsDirect.GetProperty("type").GetString());
        Assert.Equal("77.88.8.8", dnsDirect.GetProperty("server").GetString());
        Assert.Equal("common.dot.dns.yandex.net", dnsDirect.GetProperty("tls").GetProperty("server_name").GetString());
        Assert.False(dnsDirect.TryGetProperty("detour", out _));

        var dnsRouter = DnsServer(root, SingBoxOptions.DnsRouterTag);
        Assert.Equal("udp", dnsRouter.GetProperty("type").GetString());
        Assert.Equal("192.168.31.1", dnsRouter.GetProperty("server").GetString());
        Assert.Equal("Ethernet 4", dnsRouter.GetProperty("bind_interface").GetString());

        // Запрет тихого отката на открытый TCP:53 по умолчанию.
        Assert.DoesNotContain(servers, s => s.GetProperty("tag").GetString() == SingBoxOptions.DnsTcpTag);

        // Запасной шифрованный DoH и аварийный туннельный фолбэк присутствуют.
        Assert.Contains(servers, s => s.GetProperty("tag").GetString() == SingBoxOptions.DnsSpareTag);
        Assert.Contains(servers, s => s.GetProperty("tag").GetString() == "bootstrap");

        // Нет петли резолва для доменного имени VPN-сервера (vpn.example.net).
        Assert.Equal("bootstrap", root.GetProperty("route").GetProperty("default_domain_resolver").GetProperty("server").GetString());
        Assert.Equal(SingBoxOptions.DnsDirectTag, dns.GetProperty("final").GetString());

        var check = SingBoxCheck.Run(json);
        Assert.True(check.Ok, check.Said);
    }

    [Fact]
    public void SplitDns_routes_proxy_real_lookup_for_WireGuard_to_dns_tunnel_while_keeping_direct_override_above()
    {
        var (root, _) = Compile(HybridYaml, new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Split,
            DnsServerAddresses = ["192.168.31.1/32"],
            DirectDnsServer = "77.88.8.8",
            DirectDnsServerName = "common.dot.dns.yandex.net",
            TunnelDnsServer = "1.1.1.1",
            TunnelDnsServerName = "cloudflare-dns.com",
            DesyncDnsViaTunnel = true,
            HandleLocalZones = true,
        });

        var rules = root.GetProperty("dns").GetProperty("rules").EnumerateArray().ToList();

        // 1. Локальные зоны без роутера получают NXDOMAIN.
        Assert.Contains(rules, r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "lan")
            && r.TryGetProperty("rcode", out var rc) && rc.GetString() == "NXDOMAIN");

        // 2. api.blocked.example (direct выше proxy) идёт в dns-direct раньше fake.
        int directAboveIdx = rules.FindIndex(r =>
            r.TryGetProperty("domain", out var d)
            && d.EnumerateArray().Any(x => x.GetString() == "api.blocked.example")
            && r.GetProperty("server").GetString() == SingBoxOptions.DnsDirectTag);

        // 3. *.blocked.example (proxy): сначала fake (A/AAAA), затем HTTPS/SVCB NOERROR, затем dns-tunnel (для WireGuard real lookup!).
        int fakeIdx = rules.FindIndex(r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "blocked.example")
            && r.TryGetProperty("server", out var s) && s.GetString() == "fake");

        int hintsIdx = rules.FindIndex(r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "blocked.example")
            && r.TryGetProperty("action", out var a) && a.GetString() == "predefined"
            && r.GetProperty("rcode").GetString() == "NOERROR");

        int realTunnelIdx = rules.FindIndex(r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "blocked.example")
            && !r.TryGetProperty("query_type", out _)
            && r.TryGetProperty("server", out var s) && s.GetString() == SingBoxOptions.DnsTunnelTag);

        // 4. *.desynced.example при DesyncDnsViaTunnel = true идёт в dns-tunnel.
        int desyncTunnelIdx = rules.FindIndex(r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "desynced.example")
            && r.TryGetProperty("server", out var s) && s.GetString() == SingBoxOptions.DnsTunnelTag);

        Assert.True(directAboveIdx >= 0);
        Assert.True(fakeIdx > directAboveIdx);
        Assert.True(hintsIdx > fakeIdx);
        Assert.True(realTunnelIdx > hintsIdx);
        Assert.True(desyncTunnelIdx >= realTunnelIdx);

        // 5. Аварийный шифрованный фолбэк в туннель через clash_mode.
        Assert.Contains(rules, r =>
            r.TryGetProperty("clash_mode", out var cm)
            && cm.GetString() == SingBoxOptions.DnsTunnelFallbackMode
            && r.GetProperty("server").GetString() == SingBoxOptions.DnsTunnelTag);
    }

    [Fact]
    public void SplitDns_with_DesyncDnsVia_direct_leaves_desync_domains_on_dns_direct()
    {
        var (root, _) = Compile(HybridYaml, new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Split,
            DnsServerAddresses = ["192.168.31.1/32"],
            DesyncDnsViaTunnel = false,
        });

        var rules = root.GetProperty("dns").GetProperty("rules").EnumerateArray().ToList();
        Assert.DoesNotContain(rules, r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "desynced.example")
            && r.TryGetProperty("server", out var s) && s.GetString() == SingBoxOptions.DnsTunnelTag);
        Assert.Equal(SingBoxOptions.DnsDirectTag, root.GetProperty("dns").GetProperty("final").GetString());
    }

    [Fact]
    public void SplitDns_in_ProxyAll_routes_direct_exclusions_to_dns_direct_before_global_fake()
    {
        const string proxyAllYaml = """
            mode: proxy_all
            rules:
              - match: domain
                value: "*.ru"
                mode: direct
            default:
              mode: proxy
            """;

        var (root, json) = Compile(proxyAllYaml, new SingBoxOptions
        {
            Scope = TunnelScope.Everything,
            DnsMode = DnsMode.Split,
            DirectDnsServer = "77.88.8.8",
            DirectDnsServerName = "common.dot.dns.yandex.net",
            TunnelDnsServer = "1.1.1.1",
            TunnelDnsServerName = "cloudflare-dns.com",
            FakeIpInFullTunnel = true,
            HandleLocalZones = true,
        });

        var rules = root.GetProperty("dns").GetProperty("rules").EnumerateArray().ToList();
        int ruDirectIdx = rules.FindIndex(r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "ru")
            && r.GetProperty("server").GetString() == SingBoxOptions.DnsDirectTag);
        int globalFakeIdx = rules.FindIndex(r =>
            !r.TryGetProperty("domain_suffix", out _)
            && !r.TryGetProperty("domain", out _)
            && r.TryGetProperty("server", out var s) && s.GetString() == "fake");

        Assert.True(ruDirectIdx >= 0);
        Assert.True(globalFakeIdx > ruDirectIdx);
        Assert.Equal(SingBoxOptions.DnsTunnelTag, root.GetProperty("dns").GetProperty("final").GetString());

        var check = SingBoxCheck.Run(json);
        Assert.True(check.Ok, check.Said);
    }

    [Fact]
    public void Explicit_AllowPlaintextTcpFallback_adds_remote_tcp_in_Split_and_Direct_but_never_in_Tunnel()
    {
        var (splitOptIn, _) = Compile(HybridYaml, new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Split,
            DirectDnsServer = "8.8.4.4",
            DirectDnsServerName = "dns.google",
            AllowPlaintextTcpFallback = true,
        });
        Assert.Contains(splitOptIn.GetProperty("dns").GetProperty("servers").EnumerateArray(),
            s => s.GetProperty("tag").GetString() == SingBoxOptions.DnsTcpTag);

        var (tunnelOptIn, _) = Compile(HybridYaml, new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Tunnel,
            TunnelDnsServer = "1.1.1.1",
            TunnelDnsServerName = "cloudflare-dns.com",
            AllowPlaintextTcpFallback = true,
        });
        Assert.DoesNotContain(tunnelOptIn.GetProperty("dns").GetProperty("servers").EnumerateArray(),
            s => s.GetProperty("tag").GetString() == SingBoxOptions.DnsTcpTag);
        Assert.Equal("auto", DnsServer(tunnelOptIn, "remote").GetProperty("detour").GetString());
    }

    [Fact]
    public void DnsUpstream_reads_dns_direct_and_tunnel_fallback_from_SplitDns_config()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nz-split-upstream-{Guid.NewGuid():N}.json");
        try
        {
            var (_, json) = Compile(HybridYaml, new SingBoxOptions
            {
                Scope = TunnelScope.ProxyOnly,
                DnsMode = DnsMode.Split,
                DirectDnsServer = "77.88.8.8",
                DirectDnsServerName = "common.dot.dns.yandex.net",
                TunnelDnsServer = "1.1.1.1",
                TunnelDnsServerName = "cloudflare-dns.com",
                DnsSpare = DnsSpare.For("77.88.8.8"),
            });
            SingBoxConfigCompiler.WriteToFile(path, json);

            var upstream = DnsUpstream.FromConfig(path);
            Assert.NotNull(upstream);
            Assert.Equal("77.88.8.8", upstream!.Server);
            Assert.Equal("common.dot.dns.yandex.net", upstream.Name);
            Assert.False(upstream.TcpFallback);
            Assert.True(upstream.TunnelFallback);
            Assert.NotNull(upstream.Spare);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void DnsPath_describes_SplitDns_servers_clearly()
    {
        var (_, json) = Compile(HybridYaml, new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Split,
            DnsServerAddresses = ["192.168.31.1/32"],
            DirectDnsServer = "77.88.8.8",
            DirectDnsServerName = "common.dot.dns.yandex.net",
            TunnelDnsServer = "1.1.1.1",
            TunnelDnsServerName = "cloudflare-dns.com",
            HandleLocalZones = true,
            LocalZonesRouterAddress = "192.168.31.1",
            LocalZonesRouterInterface = "Ethernet 4",
        });

        var node = JsonNode.Parse(json);
        var hosts = new Dictionary<string, List<IPAddress>>();
        var resolvers = new[] { "192.168.31.1/32" };

        var directLines = DnsPath.Explain("sberbank.ru", hosts, node, tunnelRunning: true, resolvers);
        Assert.Contains(directLines, l => l.Contains("прямой DNS (Split-DNS)") && l.Contains("77.88.8.8"));

        var localLines = DnsPath.Explain("printer.lan", hosts, node, tunnelRunning: true, resolvers);
        Assert.Contains(localLines, l => l.Contains("DNS роутера") && l.Contains("192.168.31.1"));
    }

    [Fact]
    public void Cold_start_AppSettings_Fresh_preserves_upstream_defaults_and_safe_SplitDns()
    {
        var fresh = AppSettings.Fresh;

        Assert.Equal(AppSettings.GoogleDns, fresh.DnsServer);
        Assert.Equal("8.8.4.4", fresh.EffectiveDirectDnsServer);
        Assert.Equal("8.8.4.4", fresh.EffectiveTunnelDnsServer);
        Assert.Equal(DnsMode.Split, fresh.EffectiveDnsMode);
        Assert.Equal(DesyncDnsRoute.Direct, fresh.DesyncDnsVia);
        Assert.False(fresh.AllowPlaintextTcpFallback);
        Assert.True(fresh.AutoDesyncDirectDoh);
        Assert.True(fresh.UseRouterForLocalZones);
        Assert.False(fresh.IgnoreRouteDns);
    }

    [Fact]
    public void Narrow_domain_rule_with_custom_dns_wins_over_wide_ru_rule_in_singbox()
    {
        const string yaml = """
            mode: selective
            rules:
              - match: domain
                value: "*.special.ru"
                mode: direct
                dns: "tunnel:1.1.1.1"
              - match: domain
                value: "*.ru"
                mode: direct
            default:
              mode: direct
            """;

        var (_, json) = Compile(yaml, new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Split,
            DirectDnsServer = "77.88.8.8",
            DirectDnsServerName = "common.dot.dns.yandex.net",
            TunnelDnsServer = "8.8.4.4",
            TunnelDnsServerName = "dns.google",
            DnsServerAddresses = ["192.168.1.1/32"],
        });

        var node = JsonNode.Parse(json);
        var dns = node?["dns"];

        var (specialTag, _) = DnsPath.Match(dns, "api.special.ru");
        var (wideRuTag, _) = DnsPath.Match(dns, "sberbank.ru");

        Assert.Equal(SingBoxOptions.DnsProfilePrefix + "custom-tunnel-1-1-1-1", specialTag);
        Assert.Equal(SingBoxOptions.DnsDirectTag, wideRuTag);

        var check = SingBoxCheck.Run(json);
        Assert.True(check.Ok, check.Said);
    }

    [Fact]
    public void SplitDns_failover_with_desync_via_tunnel_and_proxy_all_covers_direct_rules_without_hijacking_tunnel()
    {
        const string desyncDefaultYaml = """
            mode: selective
            rules:
              - match: domain
                value: "*.ru"
                mode: direct
              - match: domain
                value: "*.discord.com"
                mode: proxy
            default:
              mode: desync
            """;

        var spare = DnsSurvey.All.First(p => p.TlsAddress == "9.9.9.10");

        // 1. Hybrid + Split + DesyncDnsViaTunnel (final = dns-tunnel):
        // *.ru получает точечные clash_mode-правила dns-spare и dns-tunnel-fallback,
        // а внизу НЕТ общего правила clash_mode: dns-spare (иначе оно угнало бы desync-домены из туннеля).
        var (_, hybridTunnelJson) = Compile(desyncDefaultYaml, new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Split,
            DesyncDnsViaTunnel = true,
            DirectDnsServer = "77.88.8.8",
            DirectDnsServerName = "common.dot.dns.yandex.net",
            TunnelDnsServer = "1.1.1.1",
            TunnelDnsServerName = "cloudflare-dns.com",
            DnsSpare = spare,
            DnsServerAddresses = ["192.168.1.1/32"],
        });

        var hybridDoc = JsonNode.Parse(hybridTunnelJson)!;
        var hybridRules = hybridDoc["dns"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(SingBoxOptions.DnsTunnelTag, (string?)hybridDoc["dns"]!["final"]);

        // Общих правил clash_mode без домена внизу быть не должно.
        Assert.DoesNotContain(hybridRules, r =>
            (string?)r["clash_mode"] == SingBoxOptions.DnsSpareMode
            && !r.ContainsKey("domain_suffix") && !r.ContainsKey("domain") && !r.ContainsKey("rule_set"));

        // Для *.ru перед dns-direct стоят dns-spare и dns-tunnel-fallback.
        int ruDirectIdx = hybridRules.FindIndex(r =>
            (string?)r["server"] == SingBoxOptions.DnsDirectTag
            && r["domain_suffix"] is JsonArray a && a.Any(x => (string?)x == "ru"));
        int ruSpareIdx = hybridRules.FindIndex(r =>
            (string?)r["clash_mode"] == SingBoxOptions.DnsSpareMode
            && (string?)r["server"] == SingBoxOptions.DnsSpareTag
            && r["domain_suffix"] is JsonArray a && a.Any(x => (string?)x == "ru"));
        int ruTunnelFbIdx = hybridRules.FindIndex(r =>
            (string?)r["clash_mode"] == SingBoxOptions.DnsTunnelFallbackMode
            && (string?)r["server"] == SingBoxOptions.DnsTunnelTag
            && r["domain_suffix"] is JsonArray a && a.Any(x => (string?)x == "ru"));
        Assert.True(ruSpareIdx >= 0 && ruTunnelFbIdx > ruSpareIdx && ruDirectIdx > ruTunnelFbIdx);

        // DnsUpstream.FromConfig видит TunnelFallback = true и HasDnsPath = false.
        var tmpFile = Path.Combine(Path.GetTempPath(), $"nz-split-fb-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tmpFile, hybridTunnelJson);
            var upstream = DnsUpstream.FromConfig(tmpFile);
            Assert.NotNull(upstream);
            Assert.True(upstream.TunnelFallback);
            Assert.False(upstream.HasDnsPath);
        }
        finally
        {
            if (File.Exists(tmpFile))
                File.Delete(tmpFile);
        }

        Assert.True(SingBoxCheck.Run(hybridTunnelJson).Ok);

        // 2. Tunnel (ProxyAll) + Split: то же самое для *.ru и без угона остальных доменов в spare.
        const string proxyAllYaml = """
            mode: proxy_all
            rules:
              - match: domain
                value: "*.ru"
                mode: direct
            default:
              mode: proxy
            """;

        var (_, proxyAllJson) = Compile(proxyAllYaml, new SingBoxOptions
        {
            Scope = TunnelScope.Everything,
            DnsMode = DnsMode.Split,
            DirectDnsServer = "77.88.8.8",
            DirectDnsServerName = "common.dot.dns.yandex.net",
            TunnelDnsServer = "1.1.1.1",
            TunnelDnsServerName = "cloudflare-dns.com",
            DnsSpare = spare,
            DnsServerAddresses = ["192.168.1.1/32"],
        });

        var proxyAllDoc = JsonNode.Parse(proxyAllJson)!;
        var proxyAllRules = proxyAllDoc["dns"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(SingBoxOptions.DnsTunnelTag, (string?)proxyAllDoc["dns"]!["final"]);
        Assert.DoesNotContain(proxyAllRules, r =>
            (string?)r["clash_mode"] == SingBoxOptions.DnsSpareMode
            && !r.ContainsKey("domain_suffix") && !r.ContainsKey("domain") && !r.ContainsKey("rule_set"));
        Assert.Contains(proxyAllRules, r =>
            (string?)r["clash_mode"] == SingBoxOptions.DnsTunnelFallbackMode
            && (string?)r["server"] == SingBoxOptions.DnsTunnelTag);
        Assert.True(SingBoxCheck.Run(proxyAllJson).Ok);
    }

    [Fact]
    public void Large_hostlist_is_deduplicated_into_inline_rule_set_between_route_and_dns()
    {
        var largeDomains = Enumerable.Range(1, 300).Select(i => $"blocked-{i}.ru").ToArray();
        var bigRule = new RoutingRule
        {
            Match = MatchKind.HostList,
            Value = "config/lists/test-large.txt",
            Mode = RoutingMode.Proxy,
        };
        bigRule.LoadHostList(largeDomains);

        var ruRule = new RoutingRule
        {
            Match = MatchKind.Domain,
            Value = "*.ru",
            Mode = RoutingMode.Direct,
        };

        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.ProxyAll,
            DefaultMode = RoutingMode.Proxy,
            Rules = [bigRule, ruRule],
        };

        var compiler = new SingBoxConfigCompiler();
        var result = compiler.Compile(ruleSet, [WireGuardExit], new SingBoxOptions
        {
            Scope = TunnelScope.Everything,
            DnsMode = DnsMode.Split,
            DirectDnsServer = "77.88.8.8",
            DirectDnsServerName = "common.dot.dns.yandex.net",
            TunnelDnsServer = "1.1.1.1",
            TunnelDnsServerName = "cloudflare-dns.com",
            DnsServerAddresses = ["192.168.1.1/32"],
        });

        var doc = JsonNode.Parse(result.Json)!;
        var ruleSets = doc["route"]!["rule_set"] as JsonArray;
        Assert.NotNull(ruleSets);
        Assert.Single(ruleSets!);
        Assert.Equal("inline", (string?)ruleSets![0]!["type"]);

        // Массив из 300 доменов не повторяется 4 раза — на него ссылаются через rule_set.
        int occurrences = result.Json.Split("blocked-150.ru").Length - 1;
        Assert.Equal(1, occurrences);

        // DnsPath.Match и MatchRealUpstreamTag корректно понимают встроенный rule_set.
        var (tag, _) = DnsPath.Match(doc["dns"], "blocked-150.ru");
        Assert.Equal("fake", tag);
        Assert.Equal(SingBoxOptions.DnsTunnelTag, DnsPath.MatchRealUpstreamTag(doc["dns"], "blocked-150.ru"));

        var check = SingBoxCheck.Run(result.Json);
        Assert.True(check.Ok, check.Said);
    }

    [Fact]
    public void ProxyStrict_with_SplitDns_compiles_pure_tunnel_dns_without_unused_dns_direct()
    {
        const string yaml = """
            mode: proxy_strict
            rules: []
            default:
              mode: proxy
            """;

        var (_, json) = Compile(yaml, new SingBoxOptions
        {
            Scope = TunnelScope.Everything,
            DnsMode = DnsMode.Split,
            DirectDnsServer = "77.88.8.8",
            DirectDnsServerName = "common.dot.dns.yandex.net",
            TunnelDnsServer = "1.1.1.1",
            TunnelDnsServerName = "cloudflare-dns.com",
            DnsServerAddresses = ["192.168.1.1/32"],
        });

        var doc = JsonNode.Parse(json)!;
        var serverTags = doc["dns"]!["servers"]!.AsArray().Select(s => (string?)s!["tag"]).ToList();
        Assert.DoesNotContain(SingBoxOptions.DnsDirectTag, serverTags);
        Assert.Contains("remote", serverTags);
        Assert.Equal("remote", (string?)doc["dns"]!["final"]);
        Assert.True(SingBoxCheck.Run(json).Ok);
    }
}

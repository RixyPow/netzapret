using System.Net;
using System.Text.Json.Nodes;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>Регрессионные тесты логических правок Этапа 1 (DNS, маршруты, пулы, отчёты, DiscordRestart).</summary>
public sealed class LogicAuditStage1Tests
{
    private static ProxyServer Server(string tag = "NL", string host = "nl.example.com") => new()
    {
        Protocol = ProxyProtocol.Hysteria2,
        Tag = tag,
        Host = host,
        Port = 4443,
        Credential = "PLACEHOLDER",
        Transport = "udp",
        Security = "tls",
        Sni = host,
    };

    [Fact]
    public void SingBox_WithoutAddressHints_StaysBeforeSubsequentDirectRuleInSelective()
    {
        const string yaml = """
            mode: selective
            rules:
              - match: domain
                value: "narrow.example.com"
                mode: proxy
              - match: domain
                value: "*.example.com"
                mode: direct
              - match: domain
                value: "*.com"
                mode: proxy
            """;

        var json = new SingBoxConfigCompiler().Compile(
            RuleSetLoader.Load(yaml).RuleSet,
            [Server()],
            new SingBoxOptions { Scope = TunnelScope.ProxyOnly }).Json;

        var rules = JsonNode.Parse(json)!["dns"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();
        int narrowHintsAt = rules.FindIndex(r =>
            (string?)r["rcode"] == "NOERROR"
            && r["domain"] is JsonArray d && d.Any(x => (string?)x == "narrow.example.com"));
        int directParentAt = rules.FindIndex(r =>
            (string?)r["server"] == "remote"
            && r["domain_suffix"] is JsonArray d && d.Any(x => (string?)x == "example.com"));

        Assert.True(narrowHintsAt >= 0, "Отсутствует подавление HTTPS/SVCB для narrow.example.com.");
        Assert.True(directParentAt >= 0, "Отсутствует прямое правило DNS для *.example.com.");
        Assert.True(narrowHintsAt < directParentAt, "Подавление HTTPS/SVCB должно стоять ДО прямого правила *.example.com.");

        var (ok, said) = SingBoxCheck.Run(json);
        Assert.True(ok, said);
    }

    [Fact]
    public void SingBox_ProxyAll_EmitsCatchAllHttpsSvcbNoErrorAndPassesCheck()
    {
        const string yaml = """
            mode: proxy_all
            rules:
              - match: domain
                value: "*.ru"
                mode: direct
            """;

        var json = new SingBoxConfigCompiler().Compile(
            RuleSetLoader.Load(yaml).RuleSet,
            [Server()],
            new SingBoxOptions { Scope = TunnelScope.Everything }).Json;

        var rules = JsonNode.Parse(json)!["dns"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Contains(rules, r =>
            (string?)r["action"] == "predefined"
            && (string?)r["rcode"] == "NOERROR"
            && r["query_type"] is JsonArray qt && qt.Select(x => (string?)x).SequenceEqual(["HTTPS", "SVCB"])
            && !r.ContainsKey("domain") && !r.ContainsKey("domain_suffix"));

        var (ok, said) = SingBoxCheck.Run(json);
        Assert.True(ok, said);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SingBox_DnsSpare_DisabledForRouterDnsAndDnsCrypt(bool routerDns, bool dnsCrypt)
    {
        var json = new SingBoxConfigCompiler().Compile(
            RuleSetLoader.Load("mode: selective\nrules: []").RuleSet,
            [Server()],
            new SingBoxOptions
            {
                Scope = TunnelScope.ProxyOnly,
                RouterDns = routerDns,
                RouterDnsInterface = routerDns ? "Ethernet" : null,
                DnsCrypt = dnsCrypt,
                DnsServerType = "udp",
                DnsServer = dnsCrypt ? DnsCrypt.Address : "192.168.1.1",
                DnsServerPort = dnsCrypt ? DnsCrypt.Port : 53,
                DnsSpare = DnsSpare.For("8.8.4.4"),
            }).Json;

        var dns = JsonNode.Parse(json)!["dns"]!;
        Assert.DoesNotContain(dns["servers"]!.AsArray(), s => (string?)s?["tag"] == SingBoxOptions.DnsSpareTag);
        Assert.DoesNotContain(dns["rules"]!.AsArray(), r => (string?)r?["clash_mode"] == SingBoxOptions.DnsSpareMode);
    }

    [Fact]
    public void SingBox_DirectPanelHosts_PrecedesForProxyAllConvertedDesyncRule()
    {
        var registry = new RoutingRule { Match = MatchKind.HostList, Value = "config/lists/custom.txt", Mode = RoutingMode.Desync };
        registry.LoadHostList(["panel.example.ru"]);
        var ruDirect = new RoutingRule { Match = MatchKind.Domain, Value = "*.ru", Mode = RoutingMode.Direct };

        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.ProxyAll,
            DefaultMode = RoutingMode.Direct,
            Rules = [registry, ruDirect],
        };

        var json = new SingBoxConfigCompiler().Compile(
            ruleSet,
            [Server()],
            new SingBoxOptions
            {
                Scope = TunnelScope.Everything,
                PanelHosts = ["panel.example.ru"],
            }).Json;

        var routeRules = JsonNode.Parse(json)!["route"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();
        int panelDirectAt = routeRules.FindIndex(r =>
            (string?)r["outbound"] == "direct"
            && r["domain"] is JsonArray d && d.Any(x => (string?)x == "panel.example.ru"));
        int convertedProxyAt = routeRules.FindIndex(r =>
            (string?)r["outbound"] == "auto"
            && r["domain_suffix"] is JsonArray d && d.Any(x => (string?)x == "panel.example.ru"));

        Assert.True(panelDirectAt >= 0, "Отсутствует прямое правило маршрута для панели подписки.");
        Assert.True(convertedProxyAt < 0 || panelDirectAt < convertedProxyAt,
            "Прямое правило для панели подписки должно стоять раньше переделанного ForProxyAll правила.");
    }

    [Fact]
    public void SingBox_PinnedProxyNames_RespectPerRoutePoolSelection()
    {
        var pool = new ServerPool("eu", "Европа", ["DE"]);
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Direct,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Domain, Value = "*.poolsite.example", Mode = RoutingMode.Proxy, Server = ServerPools.RuleServer(pool.Id) },
                new RoutingRule { Match = MatchKind.Domain, Value = "*.autosite.example", Mode = RoutingMode.Proxy },
            ],
        };

        var json = new SingBoxConfigCompiler().Compile(
            ruleSet,
            [Server("NL", "nl.example.com"), Server("DE", "de.example.com")],
            new SingBoxOptions
            {
                Scope = TunnelScope.ProxyOnly,
                Pools = [pool],
                PinnedProxyAddresses = ["203.0.113.10/32"],
                PinnedProxyNames = ["app.poolsite.example", "app.autosite.example"],
            }).Json;

        var logicalRules = JsonNode.Parse(json)!["route"]!["rules"]!.AsArray()
            .OfType<JsonObject>()
            .Where(r => (string?)r["type"] == "logical")
            .ToList();

        Assert.Equal(2, logicalRules.Count);
        Assert.Contains(logicalRules, r =>
            (string?)r["outbound"] == ServerPools.SelectorTag(pool.Id)
            && r["rules"]!.AsArray().Any(p => p?["domain"] is JsonArray d && d.Any(x => (string?)x == "app.poolsite.example")));
        Assert.Contains(logicalRules, r =>
            (string?)r["outbound"] == "auto"
            && r["rules"]!.AsArray().Any(p => p?["domain"] is JsonArray d && d.Any(x => (string?)x == "app.autosite.example")));
    }

    [Fact]
    public void SingBox_ForProxyAll_PreservesProcessProxyAboveDirectAndHostListInteriorGlob()
    {
        var procProxy = new RoutingRule { Match = MatchKind.Process, Value = "game.exe", Mode = RoutingMode.Proxy };
        var list = new RoutingRule { Match = MatchKind.HostList, Value = "custom.txt", Mode = RoutingMode.Desync };
        list.LoadHostList(["cdn-*.example.ru"]);
        var ruDirect = new RoutingRule { Match = MatchKind.Domain, Value = "*.ru", Mode = RoutingMode.Direct };

        var json = new SingBoxConfigCompiler().Compile(
            new RuleSet { Operating = OperatingMode.ProxyAll, DefaultMode = RoutingMode.Direct, Rules = [procProxy, list, ruDirect] },
            [Server()],
            new SingBoxOptions { Scope = TunnelScope.Everything }).Json;

        var routeRules = JsonNode.Parse(json)!["route"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();
        int procAt = routeRules.FindIndex(r =>
            (string?)r["outbound"] == "auto"
            && r["process_path_regex"] is JsonArray p
            && p.Any(x => ((string?)x)?.Contains(@"game\.exe$", StringComparison.Ordinal) == true));
        int globAt = routeRules.FindIndex(r =>
            (string?)r["outbound"] == "auto"
            && r["domain_regex"] is JsonArray rx && rx.Any(x => ((string?)x)?.Contains("cdn-", StringComparison.Ordinal) == true));
        int ruAt = routeRules.FindIndex(r =>
            (string?)r["outbound"] == "direct"
            && r["domain_suffix"] is JsonArray d && d.Any(x => (string?)x == "ru"));

        Assert.True(procAt >= 0 && procAt < ruAt);
        Assert.True(globAt >= 0 && globAt < ruAt);
    }

    [Fact]
    public void SingBox_ProxyStrict_StillHonorsLocalProxyPool()
    {
        var pool = new ServerPool("lp", "Прокси", ["DE"]);
        var json = new SingBoxConfigCompiler().Compile(
            new RuleSet { Operating = OperatingMode.ProxyStrict, DefaultMode = RoutingMode.Proxy, Rules = [] },
            [Server("NL", "nl.example.com"), Server("DE", "de.example.com")],
            new SingBoxOptions
            {
                Scope = TunnelScope.Everything,
                Pools = [pool],
                LocalProxyPort = 10808,
                LocalProxyServer = ServerPools.RuleServer(pool.Id),
            }).Json;

        var root = JsonNode.Parse(json)!;
        var outbounds = root["outbounds"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Contains(outbounds, o => (string?)o["tag"] == ServerPools.SelectorTag(pool.Id));

        var proxyExit = Assert.Single(outbounds, o => (string?)o["tag"] == SingBoxOptions.ProxyExitTag);
        Assert.Equal(ServerPools.LatencyTag(pool.Id), (string?)proxyExit["default"]);
        var exitMembers = proxyExit["outbounds"]!.AsArray().Select(x => (string?)x).ToList();
        Assert.Contains(ServerPools.LatencyTag(pool.Id), exitMembers);
        Assert.Contains("DE", exitMembers);
        Assert.DoesNotContain("NL", exitMembers);

        var routeRules = root["route"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Contains(routeRules, r =>
            (r["inbound"] is JsonArray arr && arr.Any(x => (string?)x == SingBoxOptions.LocalProxyTag)
                || (r["inbound"] is JsonValue val && val.GetValue<string>() == SingBoxOptions.LocalProxyTag))
            && (string?)r["outbound"] == SingBoxOptions.ProxyExitTag);

        SingBoxCheck.Run(json);
    }

    [Theory]
    [InlineData("http://cp.cloudflare.com/generate_204", HttpStatusCode.NoContent, true)]
    [InlineData("http://cp.cloudflare.com/generate_204", HttpStatusCode.OK, false)]
    [InlineData("http://www.gstatic.com/generate_204", HttpStatusCode.OK, false)]
    [InlineData("http://www.msftconnecttest.com/connecttest.txt", HttpStatusCode.OK, true)]
    [InlineData("http://www.msftconnecttest.com/connecttest.txt", HttpStatusCode.Forbidden, false)]
    public void ProxyProbe_ConnectivitySuccess_Requires204ForGenerate204(string url, HttpStatusCode status, bool expected) =>
        Assert.Equal(expected, ProxyProbe.IsConnectivitySuccess(url, status));

    [Fact]
    public void UserRulesFile_Repin_UpdatesEntryPinWhenIntermediaryChanges()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nz-repin-{Guid.NewGuid():N}.yaml");
        try
        {
            var file = UserRulesFile.Load(path);
            file.SetSpecial(
                MatchKind.Domain,
                "*.claude.ai",
                RouteSpecial.RelayPin,
                pin: "old-relay",
                hosts: new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["claude.ai"] = ["1.1.1.1"],
                    ["www.claude.ai"] = ["1.1.1.1"],
                });

            int changed = file.Repin(
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["claude.ai"] = ["2.2.2.2"],
                    ["www.claude.ai"] = ["2.2.2.2"],
                },
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["claude.ai"] = "new-relay",
                    ["www.claude.ai"] = "new-relay",
                });

            Assert.Equal(1, changed);
            Assert.Equal("new-relay", file.Entries[0].Pin);
            Assert.Equal(["2.2.2.2"], file.Entries[0].PinHosts["claude.ai"]);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void DnsNow_DetectsPendingSwitchToRouterDnsAndDnsCrypt()
    {
        var liveState = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = DateTimeOffset.UtcNow,
            Services = [new ServiceState { Name = "sing-box", Health = ServiceHealth.Healthy }],
        };

        var toRouter = new AppSettings { UseRouterDns = true, RouterDnsAddress = "192.168.1.1", DnsServer = "8.8.4.4" };
        var routerText = DnsNow.Describe(toRouter, liveState, engineResolver: "8.8.4.4");
        Assert.Contains("после перезапуска движков", routerText);

        var toCrypt = new AppSettings { DnsCrypt = "dnscrypt", DnsServer = "8.8.4.4" };
        var cryptText = DnsNow.Describe(toCrypt, liveState, engineResolver: "8.8.4.4");
        Assert.Contains("после перезапуска движков", cryptText);
    }

    [Fact]
    public void DnsPath_Match_RecognizesPredefinedActionAndNotesRuleSet()
    {
        var config = JsonNode.Parse("""
            {
              "inbounds": [{ "type": "tun", "route_address": ["8.8.8.8/32"] }],
              "dns": {
                "servers": [{ "tag": "remote", "type": "https", "server": "8.8.4.4" }],
                "rules": [
                  { "domain": ["use-application-dns.net"], "action": "predefined", "rcode": "NXDOMAIN" },
                  { "rule_set": ["mod-adblock"], "action": "predefined", "rcode": "NXDOMAIN" }
                ],
                "final": "remote"
              }
            }
            """)!;

        var (tag, _) = DnsPath.Match(config["dns"], "use-application-dns.net");
        Assert.Equal("predefined:NXDOMAIN", tag);

        var lines = DnsPath.Explain("example.com", new Dictionary<string, List<IPAddress>>(), config, true, ["8.8.8.8/32"]);
        Assert.Contains(lines, l => l.Contains("rule_set", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Doctor_TunnelNames_SkipsCheckUnderHybridProxyOnly()
    {
        var settings = new AppSettings
        {
            LocalProxyOn = true,
            LocalProxyCard = true,
            HybridProxyOnly = true,
        };

        Assert.True(settings.HybridProxyOnlyActive);
        Assert.Empty(Doctor.TunnelNames(settings));
    }

    [Theory]
    [InlineData("config/lists/discord.txt", true)]
    [InlineData("config/lists/discord-voice-net.txt", true)]
    [InlineData("*.discord.gg", true)]
    [InlineData("Discord.exe", true)]
    [InlineData("config/lists/youtube.txt", false)]
    [InlineData(null, false)]
    public void DiscordRestart_IsDiscordRoute_MatchesOnlyDiscordTargets(string? value, bool expected) =>
        Assert.Equal(expected, DiscordRestart.IsDiscordRoute(value));
}

using System.Text.Json;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Этап 2: поле <c>dns:</c> в <c>rules.user.yaml</c> и компиляция именованных профилей DNS
/// (<c>dns-profile-*</c>) в <c>singbox.json</c>.
/// </summary>
public sealed class UserRulesDnsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("nz-user-rules-dns-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void UserRulesFile_round_trips_per_rule_dns_field()
    {
        var path = Path.Combine(_dir, "rules.user.yaml");
        var file = UserRulesFile.Load(path);

        file.Set(MatchKind.Domain, "*.sberbank.ru", RoutingMode.Direct, dns: "direct");
        file.Set(MatchKind.Domain, "*.proton.me", RoutingMode.Proxy, dns: "Quad9-Tunnel");
        file.Save();

        var reloaded = UserRulesFile.Load(path);
        Assert.Equal(2, reloaded.Entries.Count);
        Assert.Equal("direct", reloaded.Entries[0].Dns);
        Assert.Equal("quad9-tunnel", reloaded.Entries[1].Dns);

        var loaded = RuleSetLoader.Load(File.ReadAllText(path));
        Assert.Equal("direct", loaded.RuleSet.Rules[0].Dns);
        Assert.Equal("quad9-tunnel", loaded.RuleSet.Rules[1].Dns);
    }

    [Fact]
    public void SingBoxCompiler_compiles_named_dns_profiles_and_honors_per_rule_dns_overrides()
    {
        const string yaml = """
            mode: selective
            rules:
              - match: domain
                value: "*.sberbank.ru"
                mode: direct
                dns: yandex-doh
              - match: domain
                value: "*.proton.me"
                mode: proxy
                dns: quad9-tunnel
              - match: domain
                value: "router.home"
                mode: direct
                dns: router
            default:
              mode: direct
            """;

        var loaded = RuleSetLoader.Load(yaml);
        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Wireguard,
            Tag = "WG-DE",
            Host = "vpn.example.net",
            Port = 51820,
            Credential = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
            PeerPublicKey = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=",
            LocalAddresses = ["10.0.0.2/32"],
        };

        var json = new SingBoxConfigCompiler().Compile(loaded.RuleSet, [server], new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Split,
            DnsServerAddresses = ["192.168.31.1/32"],
            DirectDnsServer = "8.8.4.4",
            DirectDnsServerName = "dns.google",
            TunnelDnsServer = "1.1.1.1",
            TunnelDnsServerName = "cloudflare-dns.com",
            HandleLocalZones = true,
            LocalZonesRouterAddress = "192.168.31.1",
            LocalZonesRouterInterface = "Ethernet 4",
            DnsProfiles =
            [
                new DnsProfile
                {
                    Id = "yandex-doh",
                    Name = "Яндекс DoH",
                    Server = "77.88.8.8",
                    Type = "https",
                    ViaTunnel = false,
                },
                new DnsProfile
                {
                    Id = "quad9-tunnel",
                    Name = "Quad9 через VPN",
                    Server = "9.9.9.9",
                    Type = "https",
                    ViaTunnel = true,
                },
                new DnsProfile
                {
                    Id = "unused-profile",
                    Name = "Неиспользуемый",
                    Server = "94.140.14.14",
                    Type = "https",
                },
            ],
        }).Json;

        var root = JsonDocument.Parse(json).RootElement;
        var dns = root.GetProperty("dns");
        var servers = dns.GetProperty("servers").EnumerateArray().ToList();
        var rules = dns.GetProperty("rules").EnumerateArray().ToList();

        // Неиспользуемый профиль не раздувает конфиг.
        Assert.DoesNotContain(servers, s => s.GetProperty("tag").GetString() == "dns-profile-unused-profile");

        var yandex = servers.Single(s => s.GetProperty("tag").GetString() == "dns-profile-yandex-doh");
        Assert.Equal("77.88.8.8", yandex.GetProperty("server").GetString());
        Assert.Equal("common.dot.dns.yandex.net", yandex.GetProperty("tls").GetProperty("server_name").GetString());
        Assert.False(yandex.TryGetProperty("detour", out _));

        var quad9 = servers.Single(s => s.GetProperty("tag").GetString() == "dns-profile-quad9-tunnel");
        Assert.Equal("9.9.9.9", quad9.GetProperty("server").GetString());
        Assert.Equal("dns.quad9.net", quad9.GetProperty("tls").GetProperty("server_name").GetString());
        Assert.Equal("auto", quad9.GetProperty("detour").GetString());

        // *.sberbank.ru -> dns-profile-yandex-doh.
        Assert.Contains(rules, r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "sberbank.ru")
            && r.GetProperty("server").GetString() == "dns-profile-yandex-doh");

        // *.proton.me (proxy): fake для A/AAAA + реальный резолв через dns-profile-quad9-tunnel!
        Assert.Contains(rules, r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "proton.me")
            && r.TryGetProperty("server", out var s) && s.GetString() == "fake");
        Assert.Contains(rules, r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "proton.me")
            && !r.TryGetProperty("query_type", out _)
            && r.TryGetProperty("server", out var s) && s.GetString() == "dns-profile-quad9-tunnel");

        // router.home -> dns-router.
        Assert.Contains(rules, r =>
            r.TryGetProperty("domain", out var d)
            && d.EnumerateArray().Any(x => x.GetString() == "router.home")
            && r.GetProperty("server").GetString() == SingBoxOptions.DnsRouterTag);

        var check = SingBoxCheck.Run(json);
        Assert.True(check.Ok, check.Said);
    }

    [Fact]
    public void SingBoxCompiler_compiles_inline_custom_per_rule_dns_without_named_profiles()
    {
        var path = Path.Combine(_dir, "rules.user.inline.yaml");
        var file = UserRulesFile.Load(path);
        file.Set(MatchKind.Domain, "*.yandex.ru", RoutingMode.Direct, dns: DnsProfiles.MakeCustom("77.88.8.8", viaTunnel: false));
        file.Set(MatchKind.Domain, "*.proton.me", RoutingMode.Proxy, dns: DnsProfiles.MakeCustom("9.9.9.9", viaTunnel: true));
        file.Save();

        var reloaded = UserRulesFile.Load(path);
        Assert.Equal("direct:77.88.8.8", reloaded.Entries[0].Dns);
        Assert.Equal("tunnel:9.9.9.9", reloaded.Entries[1].Dns);
        Assert.True(DnsProfiles.TryParseCustom(reloaded.Entries[0].Dns, out var directSrv, out var directVia));
        Assert.Equal("77.88.8.8", directSrv);
        Assert.False(directVia);
        Assert.True(DnsProfiles.TryParseCustom(reloaded.Entries[1].Dns, out var tunnelSrv, out var tunnelVia));
        Assert.Equal("9.9.9.9", tunnelSrv);
        Assert.True(tunnelVia);

        var loaded = RuleSetLoader.Load(File.ReadAllText(path));
        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Wireguard,
            Tag = "WG-DE",
            Host = "vpn.example.net",
            Port = 51820,
            Credential = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
            PeerPublicKey = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=",
            LocalAddresses = ["10.0.0.2/32"],
        };

        var json = new SingBoxConfigCompiler().Compile(loaded.RuleSet, [server], new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Split,
            DnsServerAddresses = ["192.168.31.1/32"],
            DirectDnsServer = "8.8.4.4",
            DirectDnsServerName = "dns.google",
            TunnelDnsServer = "1.1.1.1",
            TunnelDnsServerName = "cloudflare-dns.com",
        }).Json;

        var root = JsonDocument.Parse(json).RootElement;
        var dns = root.GetProperty("dns");
        var servers = dns.GetProperty("servers").EnumerateArray().ToList();
        var rules = dns.GetProperty("rules").EnumerateArray().ToList();

        var directCustom = servers.Single(s => s.GetProperty("tag").GetString() == "dns-profile-custom-direct-77-88-8-8");
        Assert.Equal("77.88.8.8", directCustom.GetProperty("server").GetString());
        Assert.False(directCustom.TryGetProperty("detour", out _));

        var tunnelCustom = servers.Single(s => s.GetProperty("tag").GetString() == "dns-profile-custom-tunnel-9-9-9-9");
        Assert.Equal("9.9.9.9", tunnelCustom.GetProperty("server").GetString());
        Assert.Equal("auto", tunnelCustom.GetProperty("detour").GetString());

        Assert.Contains(rules, r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "yandex.ru")
            && r.GetProperty("server").GetString() == "dns-profile-custom-direct-77-88-8-8");

        Assert.Contains(rules, r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "proton.me")
            && !r.TryGetProperty("query_type", out _)
            && r.TryGetProperty("server", out var s) && s.GetString() == "dns-profile-custom-tunnel-9-9-9-9");

        var check = SingBoxCheck.Run(json);
        Assert.True(check.Ok, check.Said);
    }

    [Fact]
    public void SingBoxCompiler_honors_IgnoreRouteDns_in_split_and_simple_modes()
    {
        const string yaml = """
            mode: selective
            rules:
              - match: domain
                value: "*.yandex.ru"
                mode: direct
                dns: direct:77.88.8.8
              - match: domain
                value: "*.proton.me"
                mode: proxy
                dns: tunnel:9.9.9.9
              - match: domain
                value: "nas.home"
                mode: direct
                dns: router
            default:
              mode: direct
            """;

        var loaded = RuleSetLoader.Load(yaml);
        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Wireguard,
            Tag = "WG-DE",
            Host = "vpn.example.net",
            Port = 51820,
            Credential = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
            PeerPublicKey = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=",
            LocalAddresses = ["10.0.0.2/32"],
        };

        var json = new SingBoxConfigCompiler().Compile(loaded.RuleSet, [server], new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Split,
            DnsServerAddresses = ["192.168.31.1/32"],
            DnsServer = "1.1.1.1",
            DirectDnsServer = "1.1.1.1",
            DirectDnsServerName = "cloudflare-dns.com",
            TunnelDnsServer = "9.9.9.10",
            TunnelDnsServerName = "dns10.quad9.net",
            IgnoreRouteDns = true,
            HandleLocalZones = false,
            LocalZonesRouterAddress = "192.168.31.1",
            LocalZonesRouterInterface = "Ethernet",
        }).Json;

        var root = JsonDocument.Parse(json).RootElement;
        var dns = root.GetProperty("dns");
        var servers = dns.GetProperty("servers").EnumerateArray().ToList();

        Assert.DoesNotContain(servers, s => s.GetProperty("tag").GetString()!.StartsWith(SingBoxOptions.DnsProfilePrefix, StringComparison.Ordinal));
        Assert.DoesNotContain(servers, s => s.GetProperty("tag").GetString() == SingBoxOptions.DnsRouterTag);

        var check = SingBoxCheck.Run(json);
        Assert.True(check.Ok, check.Said);

        var settings = new AppSettings
        {
            PresetName = "Universal V14 Lite",
            WarpEnabled = true,
            DnsServer = "1.1.1.1",
            DirectDnsServer = "1.1.1.1",
            TunnelDnsServer = "9.9.9.10",
            IgnoreRouteDns = true,
        }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

        var decision = new RuleDecision { Mode = RoutingMode.Direct, Rule = loaded.RuleSet.Rules[0] };
        var info = DnsPath.Analyze("yandex.ru", settings, decision);
        Assert.Null(info.RuleDns);
        Assert.Equal(DnsResolutionKind.Direct, info.Kind);
        Assert.Contains("1.1.1.1", info.ResolverLabel);
    }

    [Fact]
    public void SingBoxCompiler_compiles_direct_and_tunnel_role_route_dns_on_demand_in_simple_modes()
    {
        const string yaml = """
            mode: selective
            rules:
              - match: domain
                value: "*.sberbank.ru"
                mode: direct
                dns: direct
              - match: domain
                value: "*.proton.me"
                mode: desync
                dns: tunnel
            default:
              mode: direct
            """;

        var loaded = RuleSetLoader.Load(yaml);
        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Wireguard,
            Tag = "WG-DE",
            Host = "vpn.example.net",
            Port = 51820,
            Credential = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
            PeerPublicKey = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=",
            LocalAddresses = ["10.0.0.2/32"],
        };

        // Глобальный режим «Через туннель», но маршрут *.sberbank.ru явно просит dns: direct.
        var tunnelJson = new SingBoxConfigCompiler().Compile(loaded.RuleSet, [server], new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Tunnel,
            DnsThroughTunnel = true,
            DnsServerAddresses = ["192.168.31.1/32"],
            DnsServer = "1.1.1.1",
            DirectDnsServer = "77.88.8.8",
            DirectDnsServerName = "common.dot.dns.yandex.net",
            TunnelDnsServer = "9.9.9.10",
            TunnelDnsServerName = "dns10.quad9.net",
        }).Json;

        var tunnelDns = JsonDocument.Parse(tunnelJson).RootElement.GetProperty("dns");
        var tunnelServers = tunnelDns.GetProperty("servers").EnumerateArray().ToList();
        var tunnelRules = tunnelDns.GetProperty("rules").EnumerateArray().ToList();

        var onDemandDirect = tunnelServers.Single(s => s.GetProperty("tag").GetString() == SingBoxOptions.DnsDirectTag);
        Assert.Equal("77.88.8.8", onDemandDirect.GetProperty("server").GetString());
        Assert.False(onDemandDirect.TryGetProperty("detour", out _));
        Assert.Contains(tunnelRules, r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "sberbank.ru")
            && r.GetProperty("server").GetString() == SingBoxOptions.DnsDirectTag);

        var checkTunnel = SingBoxCheck.Run(tunnelJson);
        Assert.True(checkTunnel.Ok, checkTunnel.Said);

        // Глобальный режим «Напрямую», но маршрут *.proton.me явно просит dns: tunnel.
        var directJson = new SingBoxConfigCompiler().Compile(loaded.RuleSet, [server], new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsMode = DnsMode.Direct,
            DnsThroughTunnel = false,
            DnsServerAddresses = ["192.168.31.1/32"],
            DnsServer = "1.1.1.1",
            DirectDnsServer = "1.1.1.1",
            DirectDnsServerName = "cloudflare-dns.com",
            TunnelDnsServer = "9.9.9.10",
            TunnelDnsServerName = "dns10.quad9.net",
        }).Json;

        var directDns = JsonDocument.Parse(directJson).RootElement.GetProperty("dns");
        var directServers = directDns.GetProperty("servers").EnumerateArray().ToList();
        var directRules = directDns.GetProperty("rules").EnumerateArray().ToList();

        var onDemandTunnel = directServers.Single(s => s.GetProperty("tag").GetString() == SingBoxOptions.DnsTunnelTag);
        Assert.Equal("9.9.9.10", onDemandTunnel.GetProperty("server").GetString());
        Assert.Equal("auto", onDemandTunnel.GetProperty("detour").GetString());
        Assert.Contains(directRules, r =>
            r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "proton.me")
            && r.GetProperty("server").GetString() == SingBoxOptions.DnsTunnelTag);

        var checkDirect = SingBoxCheck.Run(directJson);
        Assert.True(checkDirect.Ok, checkDirect.Said);
    }

    [Fact]
    public void UserRulesFile_Set_preserves_existing_dns_unless_explicitly_cleared_or_replaced()
    {
        var path = Path.Combine(_dir, "rules.user.preserve.yaml");
        var file = UserRulesFile.Load(path);

        file.Set(MatchKind.Domain, "*.sberbank.ru", RoutingMode.Direct, dns: "direct:77.88.8.8");
        // Вызов без dns (как из SiteFixer или перекладки маршрута) не должен стирать выбор DNS.
        file.Set(MatchKind.Domain, "*.sberbank.ru", RoutingMode.Desync, recipe: "fake-tls");
        Assert.Equal("direct:77.88.8.8", file.Entries[0].Dns);

        // Явная замена на другой DNS.
        file.Set(MatchKind.Domain, "*.sberbank.ru", RoutingMode.Proxy, dns: "tunnel:1.1.1.1");
        Assert.Equal("tunnel:1.1.1.1", file.Entries[0].Dns);

        // Явный сброс через clearDns: true.
        file.Set(MatchKind.Domain, "*.sberbank.ru", RoutingMode.Direct, clearDns: true);
        Assert.Null(file.Entries[0].Dns);

        // Явный сброс через пустую строку и защита: у MatchKind.Process dns не хранится.
        file.Set(MatchKind.Domain, "*.sberbank.ru", RoutingMode.Direct, dns: "router");
        file.Set(MatchKind.Domain, "*.sberbank.ru", RoutingMode.Direct, dns: "");
        Assert.Null(file.Entries[0].Dns);

        file.Set(MatchKind.Process, "chrome.exe", RoutingMode.Proxy, dns: "tunnel:1.1.1.1");
        Assert.Null(file.Entries.Single(e => e.Match == MatchKind.Process).Dns);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("default")]
    [InlineData(" Default ")]
    [InlineData("none")]
    [InlineData("NONE")]
    [InlineData("auto")]
    [InlineData("reset")]
    [InlineData("по умолчанию")]
    [InlineData("по режиму")]
    [InlineData("сброс")]
    public void Dns_reset_tokens_including_none_clear_dns_consistently(string token)
    {
        Assert.True(DnsProfiles.IsResetToken(token));
        Assert.True(DnsProfiles.TryValidateRuleDns(token, null, out var normalized, out var err), err);
        Assert.Null(normalized);

        var path = Path.Combine(_dir, $"rules.reset.{Math.Abs(token.GetHashCode())}.yaml");
        var file = UserRulesFile.Load(path);

        file.Set(MatchKind.Domain, "*.example.com", RoutingMode.Direct, dns: "direct:77.88.8.8");
        file.Set(MatchKind.Domain, "*.example.com", RoutingMode.Direct, dns: token);
        Assert.Null(file.Entries[0].Dns);

        file.SetSpecial(MatchKind.Domain, "*.special.example", RouteSpecial.ServicePin, dns: "tunnel:1.1.1.1");
        file.SetSpecial(MatchKind.Domain, "*.special.example", RouteSpecial.ServicePin, dns: token);
        Assert.Null(file.Entries.Single(e => e.Value == "*.special.example").Dns);
    }

    [Fact]
    public void Reserved_reset_ids_cannot_be_registered_as_custom_dns_profiles_and_unknown_does_not_reset()
    {
        Assert.False(DnsProfiles.IsResetToken("unknown"));
        Assert.False(DnsProfiles.TryValidateRuleDns("unknown", null, out _, out _));

        foreach (var reserved in new[] { "none", "default", "reset", "auto" })
        {
            var profile = new DnsProfile { Id = reserved, Name = "Test", Server = "1.1.1.1" };
            Assert.False(DnsProfiles.TryNormalize(profile, out _, out var error));
            Assert.NotNull(error);
        }

        // Ручное dns: none в YAML должно загружаться как сброс (null), а не как имя несуществующего профиля.
        var loaded = RuleSetLoader.Load("""
            mode: selective
            rules:
              - match: domain
                value: "*.example.com"
                mode: direct
                dns: none
            """);
        Assert.Null(loaded.RuleSet.Rules[0].Dns);
    }
}

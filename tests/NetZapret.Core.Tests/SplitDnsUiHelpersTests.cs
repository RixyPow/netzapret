using System.Net;
using System.Text.Json.Nodes;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class SplitDnsUiHelpersTests
{
    [Fact]
    public void FormatCompact_reflects_split_tunnel_direct_and_desync_engine_modes()
    {
        var split = new AppSettings
        {
            Mode = OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            WarpEnabled = true,
            DnsMode = DnsMode.Split,
            DirectDnsServer = "1.1.1.1",
            TunnelDnsServer = "9.9.9.10",
        };
        Assert.Equal("Split · 1.1.1.1 / 9.9.9.10", DnsModes.FormatCompact(split));

        var splitSame = split with { TunnelDnsServer = "1.1.1.1" };
        Assert.Equal("Split · 1.1.1.1", DnsModes.FormatCompact(splitSame));

        var tunnel = split with { DnsMode = DnsMode.Tunnel };
        Assert.Equal("Через VPN · 9.9.9.10", DnsModes.FormatCompact(tunnel));

        var desyncOff = new AppSettings
        {
            Mode = OperatingMode.DesyncOnly,
            DesyncEnabled = true,
            TunnelEnabled = false,
            DnsEngineInDesync = false,
        };
        Assert.Equal("Системный (движок выкл.)", DnsModes.FormatCompact(desyncOff));

        var desyncOn = desyncOff with { DnsEngineInDesync = true, DirectDnsServer = "1.1.1.1" };
        Assert.Equal("Движок DoH · 1.1.1.1", DnsModes.FormatCompact(desyncOn));
    }

    [Fact]
    public void DescribeRuleDns_and_TryValidateRuleDns_handle_builtin_inline_and_reset()
    {
        Assert.True(DnsProfiles.TryValidateRuleDns("", null, out var resetNorm, out var resetErr));
        Assert.Null(resetNorm);
        Assert.Null(resetErr);

        Assert.True(DnsProfiles.TryValidateRuleDns("default", null, out var defNorm, out _));
        Assert.Null(defNorm);

        Assert.True(DnsProfiles.TryValidateRuleDns("direct:77.88.8.8", null, out var customDirect, out _));
        Assert.Equal("direct:77.88.8.8", customDirect);
        Assert.Equal("Yandex (прям.)", DnsProfiles.DescribeRuleDns(customDirect, null, DnsPath.ProviderName, compact: true));
        Assert.Equal("Yandex · 77.88.8.8 (напрямую)", DnsProfiles.DescribeRuleDns(customDirect, null, DnsPath.ProviderName, compact: false));

        Assert.True(DnsProfiles.TryValidateRuleDns("tunnel:9.9.9.10", null, out var customTunnel, out _));
        Assert.Equal("tunnel:9.9.9.10", customTunnel);
        Assert.Contains("VPN", DnsProfiles.DescribeRuleDns(customTunnel, null, DnsPath.ProviderName, compact: true));

        Assert.False(DnsProfiles.TryValidateRuleDns("nonexistent-profile", null, out _, out var badErr));
        Assert.NotNull(badErr);
    }

    [Fact]
    public void DnsPath_Analyze_and_Describe_expose_real_upstream_for_fakeip_and_custom_rule_dns()
    {
        var settings = new AppSettings
        {
            Mode = OperatingMode.Selective,
            DnsMode = DnsMode.Split,
            DirectDnsServer = "1.1.1.1",
            TunnelDnsServer = "9.9.9.10",
            DesyncDnsVia = DesyncDnsRoute.Direct,
        };

        var config = JsonNode.Parse("""
        {
          "inbounds": [
            { "type": "tun", "route_address": ["192.168.31.1/32", "198.18.0.0/15"] }
          ],
          "dns": {
            "servers": [
              { "tag": "fake", "type": "fakeip", "inet4_range": "198.18.0.0/15" },
              { "tag": "dns-direct", "type": "https", "server": "1.1.1.1" },
              { "tag": "dns-tunnel", "type": "https", "server": "9.9.9.10", "detour": "auto" },
              { "tag": "dns-profile-custom-direct-77-88-8-8", "type": "https", "server": "77.88.8.8" }
            ],
            "rules": [
              { "domain_suffix": ["custom.example"], "server": "dns-profile-custom-direct-77-88-8-8" },
              { "domain_suffix": ["osu.ppy.sh"], "query_type": ["A", "AAAA"], "server": "fake" },
              { "domain_suffix": ["osu.ppy.sh"], "server": "dns-tunnel" }
            ],
            "final": "dns-direct"
          }
        }
        """);

        var fakeInfo = DnsPath.Analyze(
            "osu.ppy.sh",
            settings,
            decision: null,
            hosts: new Dictionary<string, List<IPAddress>>(),
            engineConfig: config,
            tunnelRunning: true,
            systemResolvers: ["192.168.31.1/32"]);

        Assert.Equal(DnsResolutionKind.FakeIp, fakeInfo.Kind);
        Assert.True(fakeInfo.UsesFakeIp);
        Assert.Contains("9.9.9.10", fakeInfo.RealUpstreamLabel);
        Assert.Contains("9.9.9.10", fakeInfo.Detail);

        var customInfo = DnsPath.Analyze(
            "custom.example",
            settings,
            decision: null,
            hosts: new Dictionary<string, List<IPAddress>>(),
            engineConfig: config,
            tunnelRunning: true,
            systemResolvers: ["192.168.31.1/32"]);

        Assert.Equal(DnsResolutionKind.CustomDirect, customInfo.Kind);
        Assert.Equal("свой", customInfo.ShortLabel);
        Assert.Contains("Yandex", customInfo.ResolverLabel);
        Assert.Contains("свой DNS правила (напрямую)", customInfo.Detail);

        var directInfo = DnsPath.Analyze(
            "yandex.ru",
            settings,
            decision: null,
            hosts: new Dictionary<string, List<IPAddress>>(),
            engineConfig: config,
            tunnelRunning: true,
            systemResolvers: ["192.168.31.1/32"]);

        Assert.Equal(DnsResolutionKind.Direct, directInfo.Kind);
        Assert.Equal("прямой", directInfo.ShortLabel);
        Assert.Contains("Cloudflare", directInfo.ResolverLabel);
    }

    [Fact]
    public void ProbeChain_enriches_dns_stage_with_DnsResolutionInfo()
    {
        var report = new TargetReport
        {
            Host = "osu.ppy.sh",
            Addresses = ["198.18.0.33"],
            Answered = "198.18.0.33",
            Tunnelled = true,
            Tcp = new ProbeOutcome { Ok = true, Elapsed = TimeSpan.FromMilliseconds(2) },
            Tls = new ProbeOutcome { Ok = true, Elapsed = TimeSpan.FromMilliseconds(20) },
            Version = "TLS 1.2",
            Http = new ProbeOutcome { Ok = false },
            Data = new ProbeOutcome { Ok = true, Received = 4096, StatusCode = 200 },
            Kind = BlockKind.None,
            Spoof = DnsSpoofResult.Unknown,
        };

        var dnsInfo = new DnsResolutionInfo(
            DnsResolutionKind.FakeIp,
            "fakeip",
            "fakeip · Quad9 без фильтра · 9.9.9.10 (VPN)",
            "подставной адрес",
            UsesFakeIp: true,
            RealUpstreamLabel: "Quad9 без фильтра · 9.9.9.10 (VPN)");

        var stages = ProbeChain.Of(report, dnsInfo);
        Assert.Equal("DNS", stages[0].Name);
        Assert.Equal("fakeip", stages[0].Short);
        Assert.Contains("9.9.9.10", stages[0].Detail);
    }

    [Fact]
    public void Doctor_CheckSplitDnsConfiguration_flags_inactive_leak_guard_plaintext_and_bad_rule_dns()
    {
        var desyncNoEngine = new AppSettings
        {
            Mode = OperatingMode.DesyncOnly,
            DnsEngineInDesync = false,
            DnsLeakGuard = true,
            AllowPlaintextTcpFallback = true,
        };

        var checks = Doctor.CheckSplitDnsConfiguration(
            desyncNoEngine,
            zapretAvailable: false,
            userRules:
            [
                new UserRuleEntry { Match = MatchKind.Domain, Value = "*.example.com", Mode = RoutingMode.Proxy, Dns = "broken-profile" },
            ]);

        Assert.Contains(checks, c => c.Level == DoctorLevel.Warn && c.Text.Contains("неактивна"));
        Assert.Contains(checks, c => c.Level == DoctorLevel.Warn && c.Text.Contains("TCP:53"));
        Assert.Contains(checks, c => c.Level == DoctorLevel.Warn && c.Text.Contains("broken-profile"));

        var healthySplit = new AppSettings
        {
            Mode = OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            WarpEnabled = true,
            DnsMode = DnsMode.Split,
            DirectDnsServer = "1.1.1.1",
            TunnelDnsServer = "9.9.9.10",
            AutoDesyncDirectDoh = true,
            DnsLeakGuard = true,
        };

        var splitChecks = Doctor.CheckSplitDnsConfiguration(
            healthySplit,
            zapretAvailable: true,
            userRules:
            [
                new UserRuleEntry { Match = MatchKind.Domain, Value = "*.yandex.ru", Mode = RoutingMode.Direct, Dns = "direct:77.88.8.8" },
            ]);

        Assert.Contains(splitChecks, c => c.Level == DoctorLevel.Ok && c.Text.Contains("Авто-десинк прямого DoH"));
        Assert.Contains(splitChecks, c => c.Level == DoctorLevel.Ok && c.Text.Contains("Правил с собственным DNS: 1"));
    }
}

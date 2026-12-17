using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Авто-десинк SNI для прямого зарубежного DoH/DoT в winws2 (runtime/desync-doh.txt).
/// </summary>
public sealed class DohDesyncTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("nz-doh-desync-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static ZapretPreset MinimalPreset() => new()
    {
        Name = "TestPreset",
        FilePath = "presets/test.txt",
        GlobalArguments = ["--wf-tcp-out=80,443", "--lua-init=@lua/zapret-antidpi.lua"],
        Sections =
        [
            new ZapretSection
            {
                Name = "TLS",
                HostListPaths = [],
                InlineDomains = [],
                IpSetPaths = [],
                DesyncRecipes = ["multidisorder:pos=1,host+2"],
                RawArguments = ["--filter-tcp=443", "--lua-desync=multidisorder:pos=1,host+2"],
            },
        ],
    };

    [Fact]
    public void Foreign_direct_DoH_is_collected_while_Russian_resolvers_are_excluded()
    {
        var endpoints = new[]
        {
            new DohEndpoint("cloudflare-dns.com", "https", IsRussian: false),
            new DohEndpoint("family.adguard-dns.com", "https", IsRussian: false),
            new DohEndpoint("common.dot.dns.yandex.net", "https", IsRussian: true),
            new DohEndpoint("public.sdns.bi.zone", "https", IsRussian: true),
            new DohEndpoint("xbox-dns.ru", "https", IsRussian: false), // .ru зона тоже исключается
            new DohEndpoint("dns.quad9.net", "tls", IsRussian: false),
            new DohEndpoint("8.8.4.4", "https", IsRussian: false), // голый IP не SNI
            new DohEndpoint("192.168.1.1", "udp", IsRussian: false), // не TLS
        };

        var (domains, ports) = DohDesync.CollectTargets(endpoints);

        Assert.Equal(["cloudflare-dns.com", "family.adguard-dns.com", "dns.quad9.net"], domains);
        Assert.Equal("443,853", ports);
    }

    [Fact]
    public void WriteProfile_writes_desync_doh_list_and_builds_winws2_profile()
    {
        var listPath = Path.Combine(_dir, "desync-doh.txt");
        var settings = AppSettings.Fresh.WithDnsMode(DnsMode.Split) with
        {
            PresetName = "Universal V14 Lite",
            SubscriptionUrl = "https://panel.example/sub",
            DirectDnsServer = "94.140.15.16", // AdGuard Семейный (зарубежный, часто режется по SNI)
            TunnelDnsServer = "1.1.1.1",
            AutoDesyncDirectDoh = true,
        };

        var targets = DohDesyncTargets.FromSettings(settings);
        var profile = DohDesync.WriteProfile(MinimalPreset(), targets, enabled: true, listPath: listPath);

        Assert.NotNull(profile);
        Assert.Equal(DohDesync.ProfileName, profile!.Name);
        Assert.Equal("443", profile.Ports);
        Assert.True(File.Exists(listPath));

        var lines = File.ReadAllLines(listPath).Where(l => !l.StartsWith('#') && !string.IsNullOrWhiteSpace(l)).ToList();
        Assert.Contains("family.adguard-dns.com", lines);

        var cmd = WinwsCommandLine.Build(MinimalPreset(), own: [profile]);
        Assert.Contains($"--name=NetZapret: {DohDesync.ProfileName}", cmd);
        Assert.Contains("--filter-tcp=443", cmd);
        Assert.Contains(cmd, a => a.StartsWith("--hostlist=", StringComparison.Ordinal) && a.EndsWith("desync-doh.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void Tunnel_only_mode_or_Russian_only_direct_DNS_emits_no_profile_and_clears_list()
    {
        var listPath = Path.Combine(_dir, "desync-doh.txt");
        File.WriteAllText(listPath, "stale.example.com\n");

        var tunnelSettings = AppSettings.Fresh.WithDnsMode(DnsMode.Tunnel) with
        {
            PresetName = "Universal V14 Lite",
            SubscriptionUrl = "https://panel.example/sub",
            TunnelDnsServer = "1.1.1.1",
            AutoDesyncDirectDoh = true,
        };

        var targets = DohDesyncTargets.FromSettings(tunnelSettings);
        Assert.Empty(targets);

        var profile = DohDesync.WriteProfile(MinimalPreset(), targets, enabled: true, listPath: listPath);
        Assert.Null(profile);

        var remaining = File.ReadAllLines(listPath).Where(l => !l.StartsWith('#') && !string.IsNullOrWhiteSpace(l)).ToList();
        Assert.Empty(remaining);
    }

    [Fact]
    public void Russian_direct_DNS_is_excluded_even_when_enabled()
    {
        var settings = AppSettings.Fresh.WithDnsMode(DnsMode.Split) with
        {
            PresetName = "Universal V14 Lite",
            SubscriptionUrl = "https://panel.example/sub",
            DirectDnsServer = "77.88.8.8", // Яндекс — российский
            SpareDnsServer = "77.88.8.88", // Яндекс Безопасный — российский
            AutoDesyncDirectDoh = true,
        };

        var (domains, _) = DohDesync.CollectTargets(DohDesyncTargets.FromSettings(settings));
        Assert.DoesNotContain("common.dot.dns.yandex.net", domains);
        Assert.DoesNotContain("safe.dot.dns.yandex.net", domains);
    }

    [Fact]
    public void Inline_direct_rule_and_tunnel_mode_direct_rule_are_collected_unless_IgnoreRouteDns()
    {
        var tunnelSettings = AppSettings.Fresh.WithDnsMode(DnsMode.Tunnel) with
        {
            PresetName = "Universal V14 Lite",
            WarpEnabled = true,
            DnsServer = "8.8.4.4",
            DirectDnsServer = "9.9.9.9", // Quad9 (зарубежный)
            TunnelDnsServer = "1.1.1.1",
            AutoDesyncDirectDoh = true,
            IgnoreRouteDns = false,
        };

        var rules = new[]
        {
            new UserRuleEntry { Match = MatchKind.Domain, Value = "*.adguard-test.org", Mode = RoutingMode.Direct, Dns = "direct:94.140.15.16" },
            new UserRuleEntry { Match = MatchKind.Domain, Value = "*.via-vpn.org", Mode = RoutingMode.Proxy, Dns = "tunnel:1.1.1.1" },
            new UserRuleEntry { Match = MatchKind.Domain, Value = "*.ru-direct.org", Mode = RoutingMode.Direct, Dns = "direct:77.88.8.8" },
            new UserRuleEntry { Match = MatchKind.Domain, Value = "*.force-direct.org", Mode = RoutingMode.Direct, Dns = "direct" },
            new UserRuleEntry { Match = MatchKind.Domain, Value = "*.disabled.org", Mode = RoutingMode.Direct, Dns = "direct:208.67.222.222", Enabled = false },
        };

        var (domains, _) = DohDesync.CollectTargets(DohDesyncTargets.FromSettings(tunnelSettings, rules));

        Assert.Contains("family.adguard-dns.com", domains);
        Assert.Contains("dns.quad9.net", domains);
        Assert.DoesNotContain("cloudflare-dns.com", domains);
        Assert.DoesNotContain("common.dot.dns.yandex.net", domains);
        Assert.DoesNotContain("doh.opendns.com", domains);

        // При IgnoreRouteDns=true правила маршрутов не подхватываются в авто-десинк.
        var ignored = tunnelSettings with { IgnoreRouteDns = true };
        var (ignoredDomains, _) = DohDesync.CollectTargets(DohDesyncTargets.FromSettings(ignored, rules));
        Assert.Empty(ignoredDomains);
    }
}

using System.Text.Json;
using NetZapret.Core.Tests;
using NetZapret.Desktop;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class ManagedProfileCompilerTests
{
    private const string Key = "socks5://user:synthetic-password@vpn.example.test:1080#test";

    [Fact]
    public async Task FullStrictProfileRequestsSystemTrafficGuard()
    {
        var profile = await ProfileCompiler.CompileManagedLinuxAsync("mode: vpn_only",
            "socks5://user:synthetic@vpn.example.test:1080", new LinuxProfileOptions(),
            TestContext.Current.CancellationToken);

        Assert.True(profile.StrictTunnel);
    }

    [Fact]
    public async Task DesyncAloneDoesNotRequireVpnCredentials()
    {
        var profile = await ProfileCompiler.CompileManagedLinuxAsync("", "",
            new LinuxProfileOptions(Mode: "Десинк", OutputInterface: "eth0", DesyncDomains: "Video.Example\n*.video.example"),
            TestContext.Current.CancellationToken);

        Assert.Null(profile.SingBox);
        Assert.Equal("eth0", profile.OutputInterface);
        Assert.Equal(["video.example"], profile.DesyncDomains);
    }

    [Fact]
    public async Task HybridCapturesOnlyVpnIpPrefixesAndSeparatelyRoutesDesyncDomains()
    {
        var profile = await ProfileCompiler.CompileManagedLinuxAsync("""
            mode: selective
            rules:
              - {match: ip, value: 198.51.100.10/32, mode: proxy}
              - {match: domain, value: '*.video.example', mode: desync}
            """, Key, new LinuxProfileOptions(Mode: "Гибрид", OutputInterface: "enp1s0", Dns: "Quad9"),
            TestContext.Current.CancellationToken);

        Assert.Equal(["video.example"], profile.DesyncDomains);
        Assert.False(profile.ManageSystemDns);
        using var document = JsonDocument.Parse(Assert.IsType<string>(profile.SingBox));
        var root = document.RootElement;
        var captured = Assert.Single(root.GetProperty("inbounds").EnumerateArray()).GetProperty("route_address");
        Assert.Contains(captured.EnumerateArray(), item => item.GetString() == "198.51.100.10/32");
        Assert.DoesNotContain(captured.EnumerateArray(), item => item.GetString() == "0.0.0.0/0");
        Assert.Equal("direct", root.GetProperty("route").GetProperty("final").GetString());
        Assert.Contains(root.GetProperty("dns").GetProperty("servers").EnumerateArray(),
            item => item.GetProperty("tag").GetString() == "remote" && item.GetProperty("server").GetString() == "9.9.9.9");
        if (SingBoxCheck.Available)
            Assert.True(SingBoxCheck.Run(profile.SingBox).Ok);
    }

    [Fact]
    public async Task HybridRejectsDomainVpnWithoutSystemDns()
    {
        var error = await Assert.ThrowsAsync<NetZapret.Core.Rules.RuleConfigurationException>(() =>
            ProfileCompiler.CompileManagedLinuxAsync("""
                mode: selective
                rules:
                  - {match: domain, value: example.test, mode: proxy}
                """, Key, new LinuxProfileOptions(Mode: "Гибрид", OutputInterface: "eth0", DesyncDomains: "video.example"),
                TestContext.Current.CancellationToken));

        Assert.Contains("системного DNS", error.Message);
    }

    [Fact]
    public async Task ManagedSystemDnsEnablesHybridDomainRoutingAndAvoidsBootstrapLoop()
    {
        var profile = await ProfileCompiler.CompileManagedLinuxAsync("""
            mode: selective
            rules:
              - {match: domain, value: '*.private.example', mode: proxy}
              - {match: domain, value: video.example, mode: desync}
            """, Key, new LinuxProfileOptions(Mode: "Гибрид", OutputInterface: "eth0",
            ManageSystemDns: true, DnsThroughTunnel: true), TestContext.Current.CancellationToken);

        Assert.True(profile.ManageSystemDns);
        Assert.Equal(["^video.example"], profile.DesyncDomains);
        using var document = JsonDocument.Parse(Assert.IsType<string>(profile.SingBox));
        var root = document.RootElement;
        var tun = Assert.Single(root.GetProperty("inbounds").EnumerateArray());
        Assert.Contains(tun.GetProperty("route_address").EnumerateArray(), item => item.GetString() == "172.19.0.2/32");
        Assert.Contains(root.GetProperty("dns").GetProperty("rules").EnumerateArray(),
            rule => rule.TryGetProperty("server", out var server) && server.GetString() == "fake"
                && rule.GetRawText().Contains("private.example", StringComparison.Ordinal));
        var bootstrap = root.GetProperty("dns").GetProperty("servers").EnumerateArray().Single(server =>
            server.GetProperty("tag").GetString() == "bootstrap");
        Assert.Equal("https", bootstrap.GetProperty("type").GetString());
        Assert.Equal("direct", bootstrap.GetProperty("detour").GetString());
        if (SingBoxCheck.Available)
            Assert.True(SingBoxCheck.Run(profile.SingBox).Ok);
    }

    [Fact]
    public async Task ManagedSystemDnsRequiresATunnel()
    {
        await Assert.ThrowsAsync<NetZapret.Core.Rules.RuleConfigurationException>(() =>
            ProfileCompiler.CompileManagedLinuxAsync("", "",
                new LinuxProfileOptions(Mode: "Десинк", OutputInterface: "eth0", DesyncDomains: "video.example",
                    ManageSystemDns: true), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WarpBuildsMasqueWithoutLoadingTheSubscriptionAndUsesServiceStorage()
    {
        var profile = await ProfileCompiler.CompileManagedLinuxAsync("mode: vpn", "",
            new LinuxProfileOptions(UseWarp: true, Dns: "Cloudflare", DnsThroughTunnel: true),
            TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(Assert.IsType<string>(profile.SingBox));
        var root = document.RootElement;
        Assert.Contains(root.GetProperty("outbounds").EnumerateArray(),
            item => item.GetProperty("type").GetString() == "masque");
        var cache = root.GetProperty("experimental").GetProperty("cache_file");
        Assert.True(cache.GetProperty("store_masque_config").GetBoolean());
        Assert.Equal("/var/lib/netzapret/engine-cache.db", cache.GetProperty("path").GetString());
        var resolver = root.GetProperty("dns").GetProperty("servers").EnumerateArray().First();
        Assert.Equal("1.1.1.1", resolver.GetProperty("server").GetString());
        Assert.Equal("auto", resolver.GetProperty("detour").GetString());
        if (SingBoxCheck.Available)
            Assert.True(SingBoxCheck.Run(profile.SingBox).Ok);
    }
}

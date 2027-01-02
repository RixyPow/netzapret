using System.Net.NetworkInformation;
using NetZapret.Core.Diagnostics;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class TunInterfaceFallbackTests
{
    private const string SampleConfig =
        """{"inbounds":[{"type":"tun","tag":"tun-in","interface_name":"netzapret0","mtu":1400}],"outbounds":[{"type":"direct","tag":"direct"}]}""";

    [Theory]
    [InlineData("FATAL[0015] start service: start inbound: start inbound/tun[tun-in]: configure tun interface: The system cannot find the file specified.", true)]
    [InlineData("FATAL[0015] start service: start inbound: start inbound/tun[tun-in]: configure tun interface: (create adapter: Cannot create a file when that file already exists. | open existing adapter: Element not found.)", true)]
    [InlineData("FATAL[0001] initialize outbound[0]: invalid uuid", false)]
    [InlineData(null, false)]
    public void Detects_tun_configure_errors(string? fatal, bool expected) =>
        Assert.Equal(expected, TunInterfaceFallback.IsTunConfigureError(fatal));

    [Fact]
    public void Switches_through_bounded_netzapret_fallback_chain_and_stops_at_netzapret3()
    {
        const string fatal = "FATAL[0015] start service: start inbound/tun[tun-in]: configure tun interface: The system cannot find the file specified.";

        var first = TunInterfaceFallback.SwitchToFallback(SampleConfig, fatal);
        Assert.NotNull(first);
        Assert.Equal("netzapret0", first.Value.Previous);
        Assert.Equal("netzapret1", first.Value.Current);
        Assert.Equal("netzapret1", TunInterfaceFallback.CurrentInterfaceName(first.Value.Config));

        // Отчёт NZ-7685D9 (02.01.2027): после падения уже на netzapret1 пробует netzapret2, затем netzapret3.
        var second = TunInterfaceFallback.SwitchToFallback(first.Value.Config, fatal);
        Assert.NotNull(second);
        Assert.Equal("netzapret1", second.Value.Previous);
        Assert.Equal("netzapret2", second.Value.Current);
        Assert.Equal("netzapret2", TunInterfaceFallback.CurrentInterfaceName(second.Value.Config));

        var third = TunInterfaceFallback.SwitchToFallback(second.Value.Config, fatal);
        Assert.NotNull(third);
        Assert.Equal("netzapret2", third.Value.Previous);
        Assert.Equal("netzapret3", third.Value.Current);
        Assert.Equal("netzapret3", TunInterfaceFallback.CurrentInterfaceName(third.Value.Config));

        // На последнем имени цепочка останавливается, чтобы не зацикливать старт при сломанном драйвере.
        var fourth = TunInterfaceFallback.SwitchToFallback(third.Value.Config, fatal);
        Assert.Null(fourth);
    }

    [Fact]
    public void Own_name_and_other_vpn_scan_accept_all_fallback_netzapret_names()
    {
        foreach (var own in new[] { "netzapret0", "netzapret1", "netzapret2", "netzapret3" })
        {
            Assert.True(TunInterfaceFallback.IsOwnName(own));
            Assert.True(TunInterfaceFallback.IsOwnName(own, "netzapret2"));
        }

        Assert.False(TunInterfaceFallback.IsOwnName("netzapret4"));
        Assert.False(TunInterfaceFallback.IsOwnName("wintun0"));

        var adapters = new[]
        {
            new AdapterInfo("netzapret0", "sing-tun Tunnel", NetworkInterfaceType.Tunnel, Up: true),
            new AdapterInfo("netzapret1", "sing-tun Tunnel", NetworkInterfaceType.Tunnel, Up: true),
            new AdapterInfo("netzapret2", "sing-tun Tunnel", NetworkInterfaceType.Tunnel, Up: true),
            new AdapterInfo("netzapret3", "sing-tun Tunnel", NetworkInterfaceType.Tunnel, Up: true),
            new AdapterInfo("AmneziaWG", "Wintun Userspace Tunnel", NetworkInterfaceType.Tunnel, Up: true),
        };

        var foreignFrom0 = OtherVpnScan.Foreign(adapters, "netzapret0");
        Assert.Equal("AmneziaWG", Assert.Single(foreignFrom0).Name);

        var foreignFrom2 = OtherVpnScan.Foreign(adapters, "netzapret2");
        Assert.Equal("AmneziaWG", Assert.Single(foreignFrom2).Name);
    }

    [Fact]
    public async Task SingBoxService_switches_tun_name_at_most_once_per_start_attempt()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"netzapret-tun-repair-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var cfg = Path.Combine(dir, "singbox.json");
            File.WriteAllText(cfg, SampleConfig);

            using var svc = new SingBoxService("sing-box.exe", cfg, healthPort: 0, dnsOnly: true);
            const string fatal = "FATAL[0015] start service: start inbound: start inbound/tun[tun-in]: configure tun interface: (create adapter: Cannot create a file when that file already exists. | open existing adapter: Element not found.)";

            // В рамках одного StartAsync: repairs=0 переключает netzapret0 -> netzapret1,
            // а повторный отказ TUN в том же StartAsync (repairs=1) уже не тратит время на netzapret2.
            Assert.True(await svc.TryRepairForTestAsync(fatal, repairs: 0));
            Assert.Equal("netzapret1", TunInterfaceFallback.CurrentInterfaceName(File.ReadAllText(cfg)));
            Assert.False(await svc.TryRepairForTestAsync(fatal, repairs: 1));
            Assert.Equal("netzapret1", TunInterfaceFallback.CurrentInterfaceName(File.ReadAllText(cfg)));

            // В следующем StartAsync (после работы и неожиданного падения — снова repairs=0)
            // переключение netzapret1 -> netzapret2 снова разрешено.
            Assert.True(await svc.TryRepairForTestAsync(fatal, repairs: 0));
            Assert.Equal("netzapret2", TunInterfaceFallback.CurrentInterfaceName(File.ReadAllText(cfg)));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("app.deprecated", false)]
    [InlineData("sub.expired", false)]
    [InlineData("banner.placeholder", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("0.1.2.3", false)]
    [InlineData("::", false)]
    [InlineData("[::]", false)]
    [InlineData("::ffff:0.0.0.0", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.1.2.3", false)]
    [InlineData("::1", false)]
    [InlineData("[::1]", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("localhost", false)]
    [InlineData("LOCALHOST.", false)]
    [InlineData("nl.example.com", true)]
    [InlineData("194.87.242.187", true)]
    public void HasDialableAddress_rejects_placeholder_subscription_hosts(string host, bool expected)
    {
        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Host = host,
            Port = 443,
            Credential = "11111111-2222-3333-4444-555555555555",
            Tag = "test",
        };

        Assert.Equal(expected, server.HasDialableAddress);
        Assert.Equal(expected, server.IsUsableOutbound);
    }

    [Fact]
    public void Subscription_app_deprecated_banners_marked_unusable_and_skipped_in_digest()
    {
        var body = string.Join('\n',
            "vless://11111111-2222-3333-4444-555555555555@app.deprecated:443?type=tcp#⚠️%20Приложение%20устарело",
            "vless://11111111-2222-3333-4444-555555555555@194.87.242.187:443?security=tls&type=tcp&sni=example.com#Франция");

        var (servers, errors) = SubscriptionParser.ParseBody(body);

        Assert.Empty(errors);
        Assert.Equal(2, servers.Count);
        Assert.False(servers[0].IsUsableOutbound);
        Assert.Contains("отброшен: адреса нет", SubscriptionDigest.Line(servers[0]));
        Assert.True(servers[1].IsUsableOutbound);
        Assert.DoesNotContain("отброшен", SubscriptionDigest.Line(servers[1]));
    }

    [Fact]
    public void SuppressCrashDialogs_does_not_throw()
    {
        ProcessSupervisor.SuppressCrashDialogs();
    }
}

using System.Net.NetworkInformation;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Diagnostics;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Issue #102 (09.12): XUDP для VLESS, выбор стека TUN, определение IPv6 по активным
/// адаптерам Windows и каталог Albion Online.
/// </summary>
public sealed class TunnelUdpAndIpv6Tests
{
    private static readonly RuleSet MinimalSelective = RuleSetLoader.Load("""
        mode: selective
        rules:
          - match: domain
            value: example.org
            mode: proxy
        """).RuleSet;

    [Fact]
    public void VlessGetsXudpByDefaultAcrossTransportsAndPassesSingBoxCheck()
    {
        ProxyServer[] servers =
        [
            new ProxyServer
            {
                Protocol = ProxyProtocol.Vless,
                Tag = "vless-reality-vision",
                Host = "198.51.100.1",
                Port = 443,
                Credential = "11111111-1111-1111-1111-111111111111",
                Transport = "tcp",
                Security = "reality",
                Sni = "www.google.com",
                Fingerprint = "firefox",
                Flow = "xtls-rprx-vision",
                RealityPublicKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                RealityShortId = "abcd",
            },
            new ProxyServer
            {
                Protocol = ProxyProtocol.Vless,
                Tag = "vless-ws",
                Host = "198.51.100.2",
                Port = 443,
                Credential = "22222222-2222-2222-2222-222222222222",
                Transport = "ws",
                Security = "tls",
                Sni = "ws.example.org",
                Path = "/vless",
            },
            new ProxyServer
            {
                Protocol = ProxyProtocol.Vless,
                Tag = "vless-grpc",
                Host = "198.51.100.3",
                Port = 443,
                Credential = "33333333-3333-3333-3333-333333333333",
                Transport = "grpc",
                Security = "tls",
                Sni = "grpc.example.org",
                ServiceName = "svc",
            },
            new ProxyServer
            {
                Protocol = ProxyProtocol.Vless,
                Tag = "vless-httpupgrade",
                Host = "198.51.100.4",
                Port = 443,
                Credential = "44444444-4444-4444-4444-444444444444",
                Transport = "httpupgrade",
                Security = "tls",
                Sni = "hu.example.org",
                Path = "/hu",
            },
            new ProxyServer
            {
                Protocol = ProxyProtocol.Vless,
                Tag = "vless-xhttp",
                Host = "198.51.100.5",
                Port = 443,
                Credential = "55555555-5555-5555-5555-555555555555",
                Transport = "xhttp",
                Security = "reality",
                Sni = "www.google.com",
                Fingerprint = "firefox",
                Path = "/xhttp",
                XhttpMode = "auto",
                RealityPublicKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                RealityShortId = "1234",
            },
        ];

        var result = new SingBoxConfigCompiler().Compile(MinimalSelective, servers, new SingBoxOptions());
        using var doc = JsonDocument.Parse(result.Json);

        foreach (var expected in servers)
        {
            var outbound = doc.RootElement.GetProperty("outbounds").EnumerateArray()
                .Single(o => o.GetProperty("tag").GetString() == expected.Tag);
            Assert.Equal("xudp", outbound.GetProperty("packet_encoding").GetString());
        }

        var (ok, said) = SingBoxCheck.Run(result.Json);
        Assert.True(ok, $"sing-box check не пройден: {said}");
    }

    [Fact]
    public void VlessRespectsExplicitPacketEncodingFromUriMihomoSingBoxAndXray()
    {
        Assert.True(ProxyUriParser.TryParse(
            "vless://11111111-1111-1111-1111-111111111111@198.51.100.1:443?type=tcp&security=tls&sni=a.example&packetEncoding=packetaddr#uri-pa",
            out var uriPacketAddr, out _));
        Assert.Equal("packetaddr", uriPacketAddr!.PacketEncoding);

        Assert.True(ProxyUriParser.TryParse(
            "vless://11111111-1111-1111-1111-111111111111@198.51.100.2:443?type=tcp&security=tls&sni=b.example&packet_encoding=none#uri-none",
            out var uriNone, out _));
        Assert.Equal("none", uriNone!.PacketEncoding);

        Assert.True(ProxyUriParser.TryParse(
            "vless://11111111-1111-1111-1111-111111111111@198.51.100.3:443?type=tcp&security=tls&sni=c.example&packetEncoding=unknown_mode#uri-unknown",
            out var uriUnknown, out _));
        Assert.Null(uriUnknown!.PacketEncoding);

        var (mihomoServers, mihomoErrors) = MihomoConfigParser.Parse("""
            proxies:
              - name: mihomo-pa
                type: vless
                server: 198.51.100.4
                port: 443
                uuid: 11111111-1111-1111-1111-111111111111
                tls: true
                servername: d.example
                packet-encoding: packetaddr
              - name: mihomo-none
                type: vless
                server: 198.51.100.5
                port: 443
                uuid: 11111111-1111-1111-1111-111111111111
                tls: true
                servername: e.example
                packet-encoding: none
            """);
        Assert.Empty(mihomoErrors);
        Assert.Equal("packetaddr", mihomoServers[0].PacketEncoding);
        Assert.Equal("none", mihomoServers[1].PacketEncoding);

        var (singBoxServers, singBoxErrors) = XrayConfigParser.Parse("""
            {
              "outbounds": [
                {
                  "type": "vless",
                  "tag": "sb-pa",
                  "server": "198.51.100.6",
                  "server_port": 443,
                  "uuid": "11111111-1111-1111-1111-111111111111",
                  "packet_encoding": "packetaddr",
                  "tls": { "enabled": true, "server_name": "f.example" }
                }
              ]
            }
            """);
        Assert.Empty(singBoxErrors);
        Assert.Equal("packetaddr", Assert.Single(singBoxServers).PacketEncoding);

        var (xrayServers, xrayErrors) = XrayConfigParser.Parse("""
            {
              "outbounds": [
                {
                  "tag": "xray-none",
                  "protocol": "vless",
                  "packetEncoding": "off",
                  "settings": {
                    "vnext": [
                      {
                        "address": "198.51.100.7",
                        "port": 443,
                        "users": [ { "id": "11111111-1111-1111-1111-111111111111", "encryption": "none" } ]
                      }
                    ]
                  },
                  "streamSettings": { "network": "tcp", "security": "tls", "tlsSettings": { "serverName": "g.example" } }
                }
              ]
            }
            """);
        Assert.Empty(xrayErrors);
        Assert.Equal("none", Assert.Single(xrayServers).PacketEncoding);

        ProxyServer[] all = [uriPacketAddr, uriNone, uriUnknown, mihomoServers[0], mihomoServers[1], singBoxServers[0], xrayServers[0]];
        var result = new SingBoxConfigCompiler().Compile(MinimalSelective, all, new SingBoxOptions());
        using var doc = JsonDocument.Parse(result.Json);
        var outbounds = doc.RootElement.GetProperty("outbounds").EnumerateArray().ToDictionary(o => o.GetProperty("tag").GetString()!);

        Assert.Equal("packetaddr", outbounds["uri-pa"].GetProperty("packet_encoding").GetString());
        Assert.False(outbounds["uri-none"].TryGetProperty("packet_encoding", out _));
        Assert.Equal("xudp", outbounds["uri-unknown"].GetProperty("packet_encoding").GetString());
        Assert.Equal("packetaddr", outbounds["mihomo-pa"].GetProperty("packet_encoding").GetString());
        Assert.False(outbounds["mihomo-none"].TryGetProperty("packet_encoding", out _));
        Assert.Equal("packetaddr", outbounds["sb-pa"].GetProperty("packet_encoding").GetString());
        Assert.False(outbounds["xray-none"].TryGetProperty("packet_encoding", out _));

        var (ok, said) = SingBoxCheck.Run(result.Json);
        Assert.True(ok, $"sing-box check не пройден: {said}");
    }

    [Theory]
    [InlineData(TunStack.Gvisor, "gvisor")]
    [InlineData(TunStack.Mixed, "mixed")]
    [InlineData(TunStack.System, "system")]
    public void TunStackChoicesCompileAndPassSingBoxCheck(TunStack stack, string expected)
    {
        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = "vless-test",
            Host = "198.51.100.10",
            Port = 443,
            Credential = "11111111-1111-1111-1111-111111111111",
            Security = "tls",
            Sni = "test.example",
        };

        var result = new SingBoxConfigCompiler().Compile(MinimalSelective, [server], new SingBoxOptions
        {
            TunStack = stack,
        });

        using var doc = JsonDocument.Parse(result.Json);
        var tun = doc.RootElement.GetProperty("inbounds").EnumerateArray()
            .Single(i => i.GetProperty("tag").GetString() == "tun-in");
        Assert.Equal(expected, tun.GetProperty("stack").GetString());

        var (ok, said) = SingBoxCheck.Run(result.Json);
        Assert.True(ok, $"sing-box check не пройден для стека {expected}: {said}");

        var dnsResult = DnsEngine.Compile(
            new AppSettings { TunStack = stack, TunnelIpv6 = TunnelIpv6Mode.Off },
            ["192.168.1.1/32"],
            new Dictionary<string, string>(),
            EngineKeys.Generate());
        using var dnsDoc = JsonDocument.Parse(dnsResult.Json);
        var dnsTun = dnsDoc.RootElement.GetProperty("inbounds").EnumerateArray()
            .Single(i => i.GetProperty("tag").GetString() == "tun-in");
        Assert.Equal(expected, dnsTun.GetProperty("stack").GetString());

        var (dnsOk, dnsSaid) = SingBoxCheck.Run(dnsResult.Json);
        Assert.True(dnsOk, $"sing-box check (DnsEngine) не пройден для стека {expected}: {dnsSaid}");
    }

    [Fact]
    public void WindowsIpv6AdapterDetectionRespectsGatewayAndIgnoresTunnels()
    {
        // На основном адаптере галочка IPv6 снята, а WSL / netzapret0 / Loopback имеют IPv6 —
        // авторежим должен вернуть false (иначе игры получают fc00:: FakeIPv6).
        WindowsIpv6.AdapterInfo[] disabledOnLanWithWsl =
        [
            new("Ethernet", "Intel Ethernet", NetworkInterfaceType.Ethernet, IsUp: true, SupportsIpv6: false, HasGateway: true),
            new("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet, IsUp: true, SupportsIpv6: true, HasGateway: false),
            new("netzapret0", "sing-tun Tunnel", (NetworkInterfaceType)53, IsUp: true, SupportsIpv6: true, HasGateway: true),
            new("Loopback Pseudo-Interface 1", "Software Loopback", NetworkInterfaceType.Loopback, IsUp: true, SupportsIpv6: true, HasGateway: false),
        ];
        Assert.False(WindowsIpv6.HasActiveIpv6Adapter(disabledOnLanWithWsl));

        // На активном Wi-Fi со шлюзом IPv6 включён — авторежим оставляет IPv6.
        WindowsIpv6.AdapterInfo[] enabledOnWifi =
        [
            new("Ethernet", "Realtek PCIe", NetworkInterfaceType.Ethernet, IsUp: false, SupportsIpv6: false, HasGateway: false),
            new("Wi-Fi", "Intel Wi-Fi 6", NetworkInterfaceType.Wireless80211, IsUp: true, SupportsIpv6: true, HasGateway: true),
        ];
        Assert.True(WindowsIpv6.HasActiveIpv6Adapter(enabledOnWifi));

        // Выключенный адаптер с IPv6 не перевешивает активный Wi-Fi без IPv6.
        WindowsIpv6.AdapterInfo[] downWithV6UpWithout =
        [
            new("Ethernet", "Realtek PCIe", NetworkInterfaceType.Ethernet, IsUp: false, SupportsIpv6: true, HasGateway: false),
            new("Wi-Fi", "Intel Wi-Fi 6", NetworkInterfaceType.Wireless80211, IsUp: true, SupportsIpv6: false, HasGateway: true),
        ];
        Assert.False(WindowsIpv6.HasActiveIpv6Adapter(downWithV6UpWithout));

        // Нет ни одного поднятого нетуннельного адаптера (старт до сети) — безопасный запас true.
        WindowsIpv6.AdapterInfo[] offline =
        [
            new("Loopback Pseudo-Interface 1", "Software Loopback", NetworkInterfaceType.Loopback, IsUp: true, SupportsIpv6: false, HasGateway: false),
            new("netzapret0", "sing-tun Tunnel", (NetworkInterfaceType)53, IsUp: true, SupportsIpv6: false, HasGateway: false),
        ];
        Assert.True(WindowsIpv6.HasActiveIpv6Adapter(offline));
    }

    [Theory]
    [InlineData(TunnelIpv6Mode.Auto, true, true, false)]
    [InlineData(TunnelIpv6Mode.On, true, true, false)]
    [InlineData(TunnelIpv6Mode.Off, true, true, false)]
    [InlineData(TunnelIpv6Mode.Auto, false, true, true)]
    [InlineData(TunnelIpv6Mode.Auto, false, false, false)]
    [InlineData(TunnelIpv6Mode.On, false, false, true)]
    [InlineData(TunnelIpv6Mode.Off, false, true, false)]
    public void WindowsIpv6ResolveRespectsRegistryAndUserChoice(
        TunnelIpv6Mode mode, bool registryDisabled, bool activeAdapterSupportsIpv6, bool expected)
    {
        Assert.Equal(expected, WindowsIpv6.Resolve(mode, registryDisabled, activeAdapterSupportsIpv6));
    }

    [Fact]
    public void AlbionOnlineIsInCatalogWithDomainAndNetworkLists()
    {
        var albion = ServiceCatalog.Find("Albion Online");
        Assert.NotNull(albion);
        Assert.Equal(2, albion!.Parts.Count);
        Assert.All(albion.Parts, p => Assert.True(p.DefaultOff));

        var domains = albion.Parts[0];
        var network = albion.Parts[1];
        Assert.Equal("config/lists/albion.txt", domains.List);
        Assert.False(domains.ByAddress);
        Assert.Equal("config/lists/albion-network.txt", network.List);
        Assert.True(network.ByAddress);
    }

    [Fact]
    public void FakeIpInFullTunnelCanBeDisabledAndPassesSingBoxCheck()
    {
        Assert.True(new AppSettings().FakeIpInFullTunnel);

        var proxyAll = RuleSetLoader.Load("""
            mode: proxy
            rules:
              - match: domain
                value: "*.ru"
                mode: direct
            """).RuleSet;

        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = "vless-test",
            Host = "198.51.100.10",
            Port = 443,
            Credential = "11111111-1111-1111-1111-111111111111",
            Security = "tls",
            Sni = "test.example",
        };

        // По умолчанию FakeIP в полном туннеле включён.
        var defaultResult = new SingBoxConfigCompiler().Compile(proxyAll, [server], new SingBoxOptions
        {
            Scope = TunnelScope.Everything,
            StoreFakeIp = true,
        });
        using (var doc = JsonDocument.Parse(defaultResult.Json))
        {
            var dns = doc.RootElement.GetProperty("dns");
            Assert.Contains(dns.GetProperty("servers").EnumerateArray(), s => s.GetProperty("tag").GetString() == "fake");
            Assert.Contains(dns.GetProperty("rules").EnumerateArray(), r => r.TryGetProperty("server", out var srv) && srv.GetString() == "fake");
            Assert.True(doc.RootElement.GetProperty("experimental").GetProperty("cache_file").GetProperty("store_fakeip").GetBoolean());
        }
        var (okDefault, saidDefault) = SingBoxCheck.Run(defaultResult.Json);
        Assert.True(okDefault, $"sing-box check (FakeIP on) не пройден: {saidDefault}");

        // При FakeIpInFullTunnel = false и Ipv6 = false: нет fake-сервера, нет fake-правил,
        // нет store_fakeip, и стоит strategy = ipv4_only.
        var realIpResult = new SingBoxConfigCompiler().Compile(proxyAll, [server], new SingBoxOptions
        {
            Scope = TunnelScope.Everything,
            FakeIpInFullTunnel = false,
            Ipv6 = false,
            StoreFakeIp = true,
            PanelHosts = ["panel.example.org"],
            DnsViaAuto = true,
        });
        using (var doc = JsonDocument.Parse(realIpResult.Json))
        {
            var dns = doc.RootElement.GetProperty("dns");
            Assert.DoesNotContain(dns.GetProperty("servers").EnumerateArray(), s => s.GetProperty("tag").GetString() == "fake");
            Assert.DoesNotContain(dns.GetProperty("rules").EnumerateArray(), r => r.TryGetProperty("server", out var srv) && srv.GetString() == "fake");
            Assert.Equal("ipv4_only", dns.GetProperty("strategy").GetString());
            Assert.False(doc.RootElement.GetProperty("experimental").TryGetProperty("cache_file", out _));
        }
        var (okReal, saidReal) = SingBoxCheck.Run(realIpResult.Json);
        Assert.True(okReal, $"sing-box check (FakeIP off, IPv4) не пройден: {saidReal}");

        // В «Гибриде» (ProxyOnly) FakeIpInFullTunnel = false не отключает выборочный FakeIP.
        var hybridResult = new SingBoxConfigCompiler().Compile(MinimalSelective, [server], new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            FakeIpInFullTunnel = false,
        });
        using (var doc = JsonDocument.Parse(hybridResult.Json))
        {
            var dns = doc.RootElement.GetProperty("dns");
            Assert.Contains(dns.GetProperty("servers").EnumerateArray(), s => s.GetProperty("tag").GetString() == "fake");
            Assert.Contains(dns.GetProperty("rules").EnumerateArray(), r => r.TryGetProperty("server", out var srv) && srv.GetString() == "fake");
        }
        var (okHybrid, saidHybrid) = SingBoxCheck.Run(hybridResult.Json);
        Assert.True(okHybrid, $"sing-box check (Hybrid + FakeIpInFullTunnel=false) не пройден: {saidHybrid}");
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>Автонастройка прокси Telegram (03.11): замер решает прямой путь и порядок доменов.</summary>
public sealed class TgProxyTuneTests
{
    [Fact]
    public void Flowseal_list_decodes_the_way_the_proxy_shows_it()
    {
        // Первые строки списка 03.11 и то, что прокси 2.6.0 напечатал в шапке.
        Assert.Equal("pclead.co.uk", TgProxyTune.Decode("virkgj.com"));
        Assert.Equal(["pclead.co.uk", "offshor.co.uk"], TgProxyTune.Parse("# заметка\nvirkgj.com\r\nvmmzovy.com\n\nvirkgj.com\n"));
    }

    [Fact]
    public void Tuning_decides_direct_path_and_puts_live_domains_first()
    {
        var manual = new TgWsProxyRoutes(DirectMain: false, DirectOther: true, WorkerDomains: "w.workers.dev");
        var tuning = new TgProxyTuning(DateTimeOffset.Now, true, 410,
            [.. Enumerable.Range(1, 7).Select(i => new TgBridge($"d{i}.co.uk", 100 + i))], 20);

        var routes = TgProxyTune.Apply(manual, tuning);

        Assert.True(routes.DirectMain);
        Assert.True(routes.DirectOther);
        Assert.Equal(["d1.co.uk", "d2.co.uk", "d3.co.uk", "d4.co.uk", "d5.co.uk"], routes.CfDomains);

        var arguments = TgWsProxy.Arguments(1443, routes);
        int at = arguments.ToList().IndexOf("--cf-domain");

        Assert.True(at > 0);
        Assert.Equal("d1.co.uk,d2.co.uk,d3.co.uk,d4.co.uk,d5.co.uk", arguments[at + 1]);
        Assert.Contains("--default-domains", arguments);
        Assert.Contains("2:149.154.167.220", arguments);
    }

    [Fact]
    public void Tuning_passes_verified_ipv4_edge_ips_and_drops_fakeip_and_private()
    {
        var manual = new TgWsProxyRoutes();
        var tuning = new TgProxyTuning(DateTimeOffset.Now, false, null,
        [
            new TgBridge("d1.co.uk", 110, "104.21.10.1"),
            new TgBridge("d2.co.uk", 120, "198.18.0.5"),     // sing-box fakeip — нельзя
            new TgBridge("d3.co.uk", 130, "104.21.10.1"),    // дубликат
            new TgBridge("d4.co.uk", 140, "172.67.20.2"),
            new TgBridge("d5.co.uk", 150, "188.114.96.3"),
            new TgBridge("d6.co.uk", 160, "104.21.99.9"),    // сверх Keep
        ], 20);

        var routes = TgProxyTune.Apply(manual, tuning);

        Assert.Equal(["104.21.10.1", "172.67.20.2", "188.114.96.3"], routes.CfIps);

        var arguments = TgWsProxy.Arguments(1443, routes).ToList();
        int at = arguments.IndexOf("--cf-ip");
        Assert.True(at > 0);
        Assert.Equal("104.21.10.1,172.67.20.2,188.114.96.3", arguments[at + 1]);

        Assert.False(TgProxyTune.IsUsableCfIp("198.18.0.1"));
        Assert.False(TgProxyTune.IsUsableCfIp("198.19.255.254"));
        Assert.False(TgProxyTune.IsUsableCfIp("127.0.0.1"));
        Assert.False(TgProxyTune.IsUsableCfIp("192.168.1.1"));
        Assert.False(TgProxyTune.IsUsableCfIp("2606:4700::1"));
        Assert.True(TgProxyTune.IsUsableCfIp("104.21.10.1"));
    }

    [Fact]
    public void Dead_direct_path_is_switched_off_even_if_set_by_hand()
    {
        var routes = TgProxyTune.Apply(new TgWsProxyRoutes(DirectMain: true),
            new TgProxyTuning(DateTimeOffset.Now, false, null, [], 20));

        Assert.False(routes.DirectMain);
        Assert.DoesNotContain("--cf-domain", TgWsProxy.Arguments(1443, routes));
    }

    [Fact]
    public void Result_survives_a_round_trip()
    {
        var now = DateTimeOffset.Now;
        var path = Path.Combine(Path.GetTempPath(), $"nz-tg-tune-{Guid.NewGuid():N}.json");
        var tuning = new TgProxyTuning(now, true, 410, [new("onedaychamp.co.uk", 130)], 20);

        try
        {
            TgProxyTune.Save(tuning, path);
            var back = TgProxyTune.Load(path);

            Assert.NotNull(back);
            Assert.Equal("onedaychamp.co.uk", back!.Bridges[0].Domain);
            Assert.Contains("1 из 20", TgProxyTune.Describe(back));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Issue #88: tg-ws-proxy.exe идёт мимо туннеля раньше правила *.telegram.org → VPN,
    /// но после hijack-dns (чтобы получать честный DoH), и не отменяет «Игнорировать исключения».
    /// </summary>
    [Fact]
    public void Sing_box_routes_tg_ws_proxy_direct_before_telegram_vpn_rule_except_strict()
    {
        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = "DE",
            Host = "de.example.com",
            Port = 443,
            Credential = "11111111-1111-1111-1111-111111111111",
            Transport = "tcp",
            Security = "tls",
            Sni = "de.example.com",
        };

        var hybrid = RuleSetLoader.Load("""
            mode: selective
            rules:
              - match: domain
                value: "*.telegram.org"
                mode: proxy
            """);

        var json = new SingBoxConfigCompiler().Compile(hybrid.RuleSet, [server], new SingBoxOptions
        {
            HealthInbound = true,
            TelegramProxy = true,
            Keys = EngineKeys.Generate(),
        }).Json;

        var rules = JsonDocument.Parse(json).RootElement
            .GetProperty("route").GetProperty("rules").EnumerateArray().ToList();

        int dnsIdx = rules.FindIndex(r => r.TryGetProperty("action", out var a) && a.GetString() == "hijack-dns");
        int tgProcIdx = rules.FindIndex(r => r.TryGetProperty("process_name", out var p)
            && p.EnumerateArray().Any(x => x.GetString() == "tg-ws-proxy.exe"));
        int tgDomIdx = rules.FindIndex(r => r.TryGetProperty("domain_suffix", out var d)
            && d.EnumerateArray().Any(x => x.GetString() == "telegram.org"));

        Assert.True(dnsIdx >= 0 && tgProcIdx > dnsIdx, "tg-ws-proxy.exe должен идти после hijack-dns");
        Assert.True(tgDomIdx > tgProcIdx, "tg-ws-proxy.exe должен идти раньше правила *.telegram.org → VPN");
        Assert.Equal("direct", rules[tgProcIdx].GetProperty("outbound").GetString());

        var (ok, said) = SingBoxCheck.Run(json);
        Assert.True(ok, $"sing-box check не пройден: {said}");

        // Без включённого TG Proxy правило process_name не пишется.
        var withoutTgJson = new SingBoxConfigCompiler().Compile(hybrid.RuleSet, [server], new SingBoxOptions
        {
            HealthInbound = true,
            Keys = EngineKeys.Generate(),
        }).Json;
        Assert.DoesNotContain("tg-ws-proxy.exe", withoutTgJson);

        // В режиме «Игнорировать исключения» исключений нет.
        var strict = hybrid.RuleSet with { Operating = OperatingMode.ProxyStrict };
        var strictJson = new SingBoxConfigCompiler().Compile(strict, [server], new SingBoxOptions
        {
            HealthInbound = true,
            TelegramProxy = true,
            Keys = EngineKeys.Generate(),
        }).Json;
        Assert.DoesNotContain("tg-ws-proxy.exe", strictJson);
    }

    [Fact]
    public async Task Plain_http_upgrade_succeeds_without_tls_on_loopback_server()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        string? received = null;
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            var buf = new byte[1024];
            int n = await stream.ReadAsync(buf);
            received = Encoding.ASCII.GetString(buf, 0, n);
            var reply = Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n");
            await stream.WriteAsync(reply);
        });

        var ms = await TgProxyTune.UpgradeAtPortAsync("127.0.0.1", "kws2.example.co.uk", port, plainHttp: true, CancellationToken.None);
        await serverTask;

        Assert.NotNull(ms);
        Assert.NotNull(received);
        Assert.Contains("GET /apiws HTTP/1.1", received);
        Assert.Contains("Host: kws2.example.co.uk", received);
        Assert.Contains("Upgrade: websocket", received);
    }

    [Fact]
    public void Tuning_round_trips_cf_tls_mode_and_plain_http_bridge_description()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nz-tg-tune-notls-{Guid.NewGuid():N}.json");
        var tuning = new TgProxyTuning(
            DateTimeOffset.Now,
            Direct: false,
            DirectMs: null,
            Bridges: [new TgBridge("fastbridge.co.uk", 95, "104.21.10.2", PlainHttp: true)],
            Tried: 20,
            CfTls: TgCfTlsMode.NoTls);

        try
        {
            TgProxyTune.Save(tuning, path);
            var back = TgProxyTune.Load(path);

            Assert.NotNull(back);
            Assert.Equal(TgCfTlsMode.NoTls, back!.CfTls);
            Assert.True(back.Bridges[0].PlainHttp);
            Assert.Contains("HTTP:80", TgProxyTune.Describe(back));
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}

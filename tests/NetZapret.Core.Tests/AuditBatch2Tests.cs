using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Core.Themes;
using NetZapret.Core.Updates;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class AuditBatch2Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nz-audit2-" + Guid.NewGuid().ToString("N"));

    public AuditBatch2Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (Exception) { }
    }

    [Fact]
    public void SystemResolvers_filters_windows_site_local_dns_and_ignores_v6_when_tun_is_v4_only()
    {
        Assert.True(SystemResolvers.IsWindowsSiteLocalDns(IPAddress.Parse("fec0:0:0:ffff::1")));
        Assert.True(SystemResolvers.IsWindowsSiteLocalDns(IPAddress.Parse("fec0:0:0:ffff::2")));
        Assert.False(SystemResolvers.IsWindowsSiteLocalDns(IPAddress.Parse("2001:4860:4860::8888")));
        Assert.False(SystemResolvers.IsWindowsSiteLocalDns(IPAddress.Parse("8.8.4.4")));

        var cfgPath = Path.Combine(_dir, "singbox.json");
        File.WriteAllText(cfgPath, """
            {
              "inbounds": [
                {
                  "type": "tun",
                  "address": ["172.19.0.1/30"],
                  "route_address": ["198.18.0.0/15", "192.168.1.1/32"]
                }
              ]
            }
            """);

        var missed = SystemResolvers.MissedByConfig(cfgPath, () => ["192.168.1.1/32", "fd7d:1234::1/128"]);
        Assert.Empty(missed);

        var missedV4 = SystemResolvers.MissedByConfig(cfgPath, () => ["192.168.1.1/32", "1.1.1.1/32", "fd7d:1234::1/128"]);
        Assert.Equal(["1.1.1.1/32"], missedV4);

        // Нулевые и широковещательные DNS-адреса адаптера (отчёт NZ-1671B9, 16.12)
        // не должны попадать в route_address TUN и диагностику.
        Assert.True(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Any));
        Assert.True(SystemResolvers.IsIgnoredResolverAddress(IPAddress.IPv6Any));
        Assert.True(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Broadcast));
        Assert.True(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Parse("::ffff:0.0.0.0")));
        Assert.True(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Loopback));
        Assert.True(SystemResolvers.IsIgnoredResolverAddress(IPAddress.IPv6Loopback));
        // IPv4-mapped loopback от Cloudflare WARP (::ffff:127.0.2.2 / ::ffff:127.0.2.3 — отчёт NZ-75EDC3, 25.12):
        // IPAddress.IsLoopback в .NET для них возвращает false, но в route_address TUN они попадать не должны.
        Assert.True(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Parse("::ffff:127.0.0.1")));
        Assert.True(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Parse("::ffff:127.0.2.2")));
        Assert.True(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Parse("::ffff:127.0.2.3")));
        Assert.True(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Parse("127.0.2.2")));
        Assert.True(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Parse("fec0:0:0:ffff::1")));
        Assert.False(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Parse("192.168.0.1")));
        Assert.False(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Parse("8.8.4.4")));
        Assert.False(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Parse("2001:4860:4860::8888")));
        Assert.False(SystemResolvers.IsIgnoredResolverAddress(IPAddress.Parse("fe80::8eae:dbff:feb1:6985")));

        Assert.True(SystemResolvers.IsWarpLoopbackDns(IPAddress.Parse("127.0.2.2")));
        Assert.True(SystemResolvers.IsWarpLoopbackDns(IPAddress.Parse("127.0.2.3")));
        Assert.True(SystemResolvers.IsWarpLoopbackDns(IPAddress.Parse("::ffff:127.0.2.2")));
        Assert.True(SystemResolvers.IsWarpLoopbackDns(IPAddress.Parse("::ffff:127.0.2.3")));
        Assert.False(SystemResolvers.IsWarpLoopbackDns(IPAddress.Parse("127.0.0.1")));
        Assert.False(SystemResolvers.IsWarpLoopbackDns(IPAddress.IPv6Loopback));
        Assert.False(SystemResolvers.IsWarpLoopbackDns(IPAddress.Parse("1.1.1.1")));

        var extracted = SystemResolvers.ExtractLoopbackResolvers([
            IPAddress.Parse("::ffff:127.0.2.2"),
            IPAddress.Parse("::ffff:127.0.2.3"),
            IPAddress.Parse("127.0.2.2"),
            IPAddress.Parse("127.0.2.3"),
            IPAddress.Parse("8.8.8.8"),
            IPAddress.Parse("fec0:0:0:ffff::1"),
            IPAddress.IPv6Loopback,
        ]);
        Assert.Equal(["127.0.2.2", "127.0.2.3", "::1"], extracted);
        Assert.Equal(["8.8.4.4"], IspLookup.ParseSystemDnsServers(["::ffff:127.0.2.2/128", "8.8.4.4/32"]));
        Assert.Null(SystemDnsCheck.FindLeadingIpV6Resolver(["::ffff:127.0.2.2/128", "8.8.4.4/32"]));
    }

    [Fact]
    public void UpdateCheck_normalizes_two_and_three_part_versions_and_handles_null_size()
    {
        Assert.False(UpdateCheck.IsNewer("1.8.0", "1.8"));
        Assert.False(UpdateCheck.IsOlder("1.8.0", "1.8"));
        Assert.True(UpdateCheck.IsNewer("1.8.1", "1.8"));

        var releases = UpdateCheck.FromReleases("""
            [
              {
                "tag_name": "v1.9.2",
                "draft": false,
                "prerelease": false,
                "assets": [
                  {
                    "name": "NetZapret-1.9.2.zip",
                    "browser_download_url": "https://example.invalid/r.zip",
                    "size": null
                  }
                ]
              }
            ]
            """);

        var release = Assert.Single(releases);
        Assert.Equal("1.9.2", release.Version);
        Assert.Equal(0, release.ArchiveSize);
    }

    [Fact]
    public void AppSettings_TryLoad_preserves_settings_when_collections_are_explicit_null()
    {
        var path = Path.Combine(_dir, "netzapret.json");
        File.WriteAllText(path, """
            {
              "RouterDnsAddress": "10.0.0.1",
              "AutoPickExcluded": null,
              "Pools": null,
              "FakeSwaps": null,
              "TunnelBypassPrograms": null,
              "DnsServer": null
            }
            """);

        var loaded = AppSettings.TryLoad(path, out var result);
        Assert.Equal(AppSettings.ReadResult.Read, result);
        Assert.Equal("10.0.0.1", loaded.RouterDnsAddress);
        Assert.NotNull(loaded.AutoPickExcluded);
        Assert.NotNull(loaded.Pools);
        Assert.NotNull(loaded.FakeSwaps);
        Assert.NotNull(loaded.TunnelBypassPrograms);
        Assert.Equal(AppSettings.GoogleDns, loaded.DnsServer);
    }

    [Fact]
    public void RuleEngine_recognizes_hostlist_as_domain_rule_for_unevaluable_flag()
    {
        var rule = new RoutingRule { Match = MatchKind.HostList, Value = "lists/test.txt", Mode = RoutingMode.Proxy };
        rule.LoadHostList(["example.com"]);
        var engine = RuleEngine.Build([rule], RoutingMode.Direct);

        var decision = engine.Evaluate(new ConnectionEvent
        {
            Timestamp = DateTimeOffset.UnixEpoch,
            Protocol = ProtocolKind.Tcp,
            RemoteAddress = IPAddress.Parse("93.184.216.34"),
            RemotePort = 443,
            Hostname = null,
        });

        Assert.True(decision.HadUnevaluableDomainRules);
    }

    [Fact]
    public void LogSecrets_and_EngineErrors_scrub_vpn_links_and_ignore_error_500_as_access_denied()
    {
        var scrubbed = LogSecrets.Scrub("failed to import vpn://AAAA1111BBBB2222CCCC from clipboard");
        Assert.DoesNotContain("AAAA1111BBBB2222CCCC", scrubbed);
        Assert.Contains("<ссылка прокси скрыта>", scrubbed);

        Assert.Empty(EngineErrors.ScanReport(null, null, [("update.log", "2026/12/09 12:00:00 ERROR 500 Internal Server Error")]));

        var findings = EngineErrors.ScanReport(
            state: null,
            tgState: null,
            logs: [("update.log", "ERROR 5 Copying File first-secret vless://11111111-1111-1111-1111-111111111111@host:443\nERROR 5 Copying File second-line")]);
        var finding = Assert.Single(findings);
        Assert.Equal("NZ-UPD-ACCESS", finding.Code);
        Assert.Contains("first-secret", finding.Sample);
        Assert.DoesNotContain("11111111-1111-1111-1111-111111111111", finding.Sample);
    }

    [Fact]
    public void FakeChoice_handles_collisions_and_skips_missing_blob_when_root_given()
    {
        var binDir = Path.Combine(_dir, "bin");
        Directory.CreateDirectory(binDir);
        File.WriteAllBytes(Path.Combine(binDir, "fake-1.bin"), [0x16, 0x03, 0x01, 0x00, 0x10]);
        File.WriteAllBytes(Path.Combine(binDir, "fake_1.bin"), [0x16, 0x03, 0x01, 0x00, 0x20]);

        var args = new List<string>
        {
            "--new",
            "--name=TestSec",
            "--lua-desync=fake:blob=tls_google",
            "--lua-desync=fake:blob=tls_google",
            "--lua-desync=fake:blob=tls_google",
        };

        int replaced = FakeChoice.Apply(
            args,
            "MyPreset",
            [
                new FakeSwap("MyPreset", "TestSec", 0, "fake-1.bin"),
                new FakeSwap("MyPreset", "TestSec", 1, "fake_1.bin"),
                new FakeSwap("MyPreset", "TestSec", 2, "missing.bin"),
            ],
            zapretRoot: _dir);

        Assert.Equal(2, replaced);
        Assert.Contains("--blob=nz_fake_fake_1:@bin/fake-1.bin", args);
        Assert.Contains("--blob=nz_fake_fake_1_2:@bin/fake_1.bin", args);
        Assert.DoesNotContain(args, a => a.Contains("missing.bin", StringComparison.Ordinal));
    }

    [Fact]
    public void SingBoxConfigCompiler_ForProxyAll_preserves_ip_rules_above_direct_ipset_and_case_insensitive_glob()
    {
        var directIps = new RoutingRule { Match = MatchKind.IpSet, Value = "lists/ru.txt", Mode = RoutingMode.Direct };
        directIps.LoadIpSet(["5.255.255.0/24"]);

        var proxyIp = new RoutingRule { Match = MatchKind.Ip, Value = "5.255.255.77/32", Mode = RoutingMode.Proxy };
        var globRule = new RoutingRule { Match = MatchKind.Domain, Value = "foo*bar.ru", Mode = RoutingMode.Proxy };
        var directRu = new RoutingRule { Match = MatchKind.Domain, Value = "*.ru", Mode = RoutingMode.Direct };

        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.ProxyAll,
            DefaultMode = RoutingMode.Proxy,
            Rules = [proxyIp, globRule, directRu, directIps],
        };

        var server = new ProxyServer
        {
            Tag = "srv",
            Protocol = ProxyProtocol.Vless,
            Host = "1.1.1.1",
            Port = 443,
            Credential = "11111111-1111-1111-1111-111111111111",
        };

        var compiled = new SingBoxConfigCompiler().Compile(ruleSet, [server], new SingBoxOptions
        {
            Scope = TunnelScope.Everything,
        });

        var root = JsonNode.Parse(compiled.Json)!.AsObject();
        var routeRules = root["route"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();

        Assert.Contains(routeRules, r => r["ip_cidr"] is JsonArray a && a.Any(x => (string?)x == "5.255.255.77/32") && (string?)r["outbound"] == "auto");
        Assert.Contains(routeRules, r => r["domain_regex"] is JsonArray a && a.Any(x => (string?)x == "(?i)^foo.*bar\\.ru$"));
    }

    [Fact]
    public void DomainInput_ThemeLoader_YoutubeAddon_TunnelHealth_and_parsers_validate_edge_cases()
    {
        Assert.Null(DomainInput.Normalize("http://1.2.3.4:8080/#frag"));
        Assert.Equal("example.com", DomainInput.Normalize("https://example.com/path#section"));

        var themeLoad = ThemeLoader.Load("../escape", _dir);
        Assert.Null(themeLoad.Theme);
        Assert.NotEmpty(themeLoad.Problems);

        var udp4430 = new ZapretSection
        {
            Name = "Other",
            RawArguments = ["--filter-udp=4430", "--hostlist=lists/youtube.txt", "--lua-desync=fake:blob=q"],
            HostListPaths = ["lists/youtube.txt"],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = ["fake:blob=q"],
        };
        var udp443 = udp4430 with { RawArguments = ["--filter-udp=443", "--hostlist=lists/youtube.txt", "--lua-desync=fake:blob=q"] };
        Assert.False(YoutubeAddon.IsVideoQuicSection(udp4430));
        Assert.True(YoutubeAddon.IsVideoQuicSection(udp443));

        Assert.True(TunnelHealth.IsFakeIp(IPAddress.Parse("::ffff:198.18.0.5")));

        Assert.False(ProxyUriParser.TryParse("vless://11111111-1111-1111-1111-111111111111@1.1.1.1:0#bad", out _, out _));
        var wgAddrs = WireGuardConf.Addresses("10.0.0.2, not-an-ip, 10.0.0.3/99, fd00::2/64");
        Assert.Equal(["10.0.0.2/32", "fd00::2/64"], wgAddrs);
    }

    [Fact]
    public async Task ReportSender_rejects_html_200_captive_portal_response()
    {
        var zipPath = Path.Combine(_dir, "report.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("summary.txt");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write("NetZapret 1.9.1");
        }

        using var listener = new HttpListener();
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }

        var prefix = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(prefix);
        listener.Start();

        var serve = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var html = Encoding.UTF8.GetBytes("<html><body>Captive Portal Login</body></html>");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/html";
            await ctx.Response.OutputStream.WriteAsync(html);
            ctx.Response.Close();
        });

        var result = await ReportSender.SendAsync(
            new ReportSubmission(zipPath, "Тест с ключом vless://11111111-1111-1111-1111-111111111111@1.2.3.4:443"),
            tunnelProxy: null,
            endpoint: prefix + "report",
            directTimeout: TimeSpan.FromSeconds(5));

        await serve;
        listener.Stop();

        Assert.False(result.Sent);
    }
}

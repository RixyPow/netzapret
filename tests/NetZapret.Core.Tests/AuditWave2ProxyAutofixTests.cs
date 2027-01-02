using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Регрессионные тесты Волны 2 аудита: компилятор sing-box, DNS, автоподбор/блокчек,
/// вычистка секретов, отчёты, гонки надзора/прокси и Win32-ресурсы.
/// </summary>
public sealed class AuditWave2ProxyAutofixTests : IDisposable
{
    private readonly string _tempDir;

    public AuditWave2ProxyAutofixTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nz-audit-w2-proxy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static void AssertValidSingBoxConfig(string json)
    {
        var (ok, said) = SingBoxCheck.Run(json);
        Assert.True(ok, "sing-box check (SingBoxCheck): " + said);

        // В изолированном git worktree tools/sing-box-* может отсутствовать, тогда
        // внешний прогон может передать путь через NETZAPRET_TEST_SINGBOX.
        if (!SingBoxCheck.Available)
        {
            var envExe = Environment.GetEnvironmentVariable("NETZAPRET_TEST_SINGBOX");
            if (!string.IsNullOrWhiteSpace(envExe) && File.Exists(envExe))
            {
                var path = Path.Combine(Path.GetTempPath(), $"nz-w2-check-{Guid.NewGuid():N}.json");
                try
                {
                    SingBoxConfigCompiler.WriteToFile(path, json);
                    using var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = envExe,
                        ArgumentList = { "check", "-c", path },
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    })!;
                    var output = proc.StandardError.ReadToEnd() + proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit();
                    Assert.True(proc.ExitCode == 0, $"sing-box check ({envExe}) failed:\n{output}\nJSON:\n{json}");
                }
                finally
                {
                    if (File.Exists(path))
                        File.Delete(path);
                }
            }
        }
    }

    private static ProxyServer SampleVless(string tag = "DE-1", string host = "198.51.100.10") => new()
    {
        Tag = tag,
        Protocol = ProxyProtocol.Vless,
        Host = host,
        Port = 443,
        Credential = "11111111-2222-3333-4444-555555555555",
        Security = "tls",
        Sni = "example.com",
    };

    private static ProxyServer SampleWireGuardDomain(string tag = "WG-1", string host = "wg.example.net") => new()
    {
        Tag = tag,
        Protocol = ProxyProtocol.Wireguard,
        Host = host,
        Port = 51820,
        Credential = "cGVyc29uYWwtcHJpdmF0ZS1rZXktMzItYnl0ZXM9PT0=",
        PeerPublicKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtMDAwMDA=",
        LocalAddresses = ["172.16.0.2/32"],
    };

    // =========================================================================
    // 1. SingBoxConfigCompiler + DnsEngine + DnsPath + реальный sing-box check
    // =========================================================================

    [Fact]
    public void Compiler_LocalDnsProxy_localhost_normalizes_to_127_0_0_1_and_passes_singbox_check()
    {
        var compiler = new SingBoxConfigCompiler();
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Direct,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Domain, Value = "blocked.example", Mode = RoutingMode.Proxy },
            ],
        };

        var options = new SingBoxOptions
        {
            DnsServer = "localhost",
            DnsServerPort = 5353,
            LocalDnsProxy = true,
            Keys = EngineKeys.Generate(),
        };

        var json = compiler.Compile(ruleSet, [SampleVless()], options).Json;
        var root = JsonNode.Parse(json)!;
        var dnsServers = root["dns"]!["servers"]!.AsArray().OfType<JsonObject>().ToList();
        var primary = dnsServers.Single(s => (string?)s["tag"] == "remote");

        Assert.Equal("127.0.0.1", (string?)primary["server"]);
        Assert.Equal(5353, (int?)primary["server_port"]);
        AssertValidSingBoxConfig(json);
    }

    [Fact]
    public void Compiler_ProxyStrict_with_ServerPool_and_PinnedProxyAddresses_has_no_dangling_pool_outbounds()
    {
        var compiler = new SingBoxConfigCompiler();
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.ProxyStrict,
            DefaultMode = RoutingMode.Proxy,
            Rules =
            [
                new RoutingRule
                {
                    Match = MatchKind.Domain,
                    Value = "special.example",
                    Mode = RoutingMode.Proxy,
                    Server = "pool:eu",
                },
            ],
        };

        var options = new SingBoxOptions
        {
            Pools =
            [
                new ServerPool("EU", "EU", ["DE-1"], Preferred: "de-1"),
            ],
            PinnedProxyAddresses = ["203.0.113.10", "203.0.113.10", "  ", "203.0.113.0/24"],
            PinnedProxyNames = ["pin.example.", ".pin.example", "*.sub.example."],
            Keys = EngineKeys.Generate(),
        };

        var json = compiler.Compile(ruleSet, [SampleVless("DE-1")], options).Json;
        var root = JsonNode.Parse(json)!;

        var outboundTags = root["outbounds"]!.AsArray()
            .Select(o => (string?)o!["tag"])
            .Where(t => !string.IsNullOrEmpty(t))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var rule in root["route"]!["rules"]!.AsArray().OfType<JsonObject>())
        {
            if ((string?)rule["outbound"] is { Length: > 0 } target)
                Assert.Contains(target, outboundTags);
        }

        AssertValidSingBoxConfig(json);
    }

    [Fact]
    public void Compiler_ForProxyAll_preserves_higher_default_exit_and_dns_above_lower_pool_and_converts_process_desync()
    {
        var compiler = new SingBoxConfigCompiler();
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.ProxyAll,
            DefaultMode = RoutingMode.Proxy,
            Rules =
            [
                // Верхнее правило со стандартным выходом и стандартным DNS над нижним pool/dns правилом.
                new RoutingRule { Match = MatchKind.Domain, Value = "sub.example.com", Mode = RoutingMode.Desync },
                new RoutingRule
                {
                    Match = MatchKind.Domain,
                    Value = "*.example.com",
                    Mode = RoutingMode.Proxy,
                    Server = "pool:nl",
                    Dns = DnsProfiles.Direct,
                },
                // Процесс в Desync выше Direct в ProxyAll должен стать Proxy, не удалиться.
                new RoutingRule { Match = MatchKind.Process, Value = "app.exe", Mode = RoutingMode.Desync },
                new RoutingRule { Match = MatchKind.Process, Value = "app.exe", Mode = RoutingMode.Direct },
            ],
        };

        var options = new SingBoxOptions
        {
            DnsMode = DnsMode.Split,
            Pools = [new ServerPool("nl", "NL", ["NL-1"], Preferred: "NL-1")],
            Keys = EngineKeys.Generate(),
        };

        var json = compiler.Compile(ruleSet, [SampleVless("DE-1"), SampleVless("NL-1", "198.51.100.20")], options).Json;
        var root = JsonNode.Parse(json)!;

        var routeRules = root["route"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();
        int idxSub = routeRules.FindIndex(r => r["domain"]?.AsArray().Any(d => (string?)d == "sub.example.com") == true);
        int idxWild = routeRules.FindIndex(r => r["domain_suffix"]?.AsArray().Any(d => (string?)d == "example.com") == true);
        Assert.True(idxSub >= 0 && idxWild > idxSub, "Верхнее правило sub.example.com должно сохраниться ВЫШЕ *.example.com (pool:nl)");
        Assert.Equal("auto", (string?)routeRules[idxSub]["outbound"]);
        Assert.Equal("pool-nl", (string?)routeRules[idxWild]["outbound"]);

        int idxProcProxy = routeRules.FindIndex(r =>
            r["process_path_regex"]?.AsArray().Any(p => ((string?)p)?.Contains("app\\.exe", StringComparison.OrdinalIgnoreCase) == true) == true
            && (string?)r["outbound"] == "auto");
        int idxProcDirect = routeRules.FindIndex(r =>
            r["process_path_regex"]?.AsArray().Any(p => ((string?)p)?.Contains("app\\.exe", StringComparison.OrdinalIgnoreCase) == true) == true
            && (string?)r["outbound"] == "direct");
        Assert.True(idxProcProxy >= 0 && idxProcDirect > idxProcProxy,
            "MatchKind.Process → Desync выше Direct в ProxyAll обязан стать Proxy");

        AssertValidSingBoxConfig(json);
    }

    [Fact]
    public void Compiler_sanitizes_empty_and_dot_domain_patterns_and_passes_singbox_check()
    {
        var compiler = new SingBoxConfigCompiler();
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Direct,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Domain, Value = "*.", Mode = RoutingMode.Proxy },
                new RoutingRule { Match = MatchKind.Domain, Value = ".", Mode = RoutingMode.Proxy },
                new RoutingRule { Match = MatchKind.Domain, Value = ".leading.example.", Mode = RoutingMode.Proxy },
                new RoutingRule { Match = MatchKind.Domain, Value = "*.trailing.example.", Mode = RoutingMode.Proxy },
            ],
        };

        var json = compiler.Compile(ruleSet, [SampleVless()], new SingBoxOptions { Keys = EngineKeys.Generate() }).Json;
        var root = JsonNode.Parse(json)!;

        // Ни в route, ни в dns не должно появиться пустых строк в domain / domain_suffix.
        foreach (var section in new[] { root["route"]!["rules"]!.AsArray(), root["dns"]!["rules"]!.AsArray() })
        {
            foreach (var rule in section.OfType<JsonObject>())
            {
                foreach (var field in new[] { "domain", "domain_suffix" })
                {
                    if (rule[field] is JsonArray arr)
                    {
                        foreach (var item in arr)
                            Assert.False(string.IsNullOrWhiteSpace((string?)item), $"Пустой элемент в {field}");
                    }
                }
            }
        }

        AssertValidSingBoxConfig(json);
    }

    [Fact]
    public void Compiler_per_rule_tunnel_dns_in_Direct_mode_does_not_leak_direct_bypass_domains_to_bootstrap()
    {
        var compiler = new SingBoxConfigCompiler();
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Direct,
            Rules =
            [
                new RoutingRule
                {
                    Match = MatchKind.Domain,
                    Value = "custom.example",
                    Mode = RoutingMode.Desync,
                    Dns = DnsProfiles.Tunnel,
                },
            ],
        };

        var options = new SingBoxOptions
        {
            DnsMode = DnsMode.Direct,
            DnsServer = "1.1.1.1",
            TunnelDnsServer = "8.8.8.8",
            DirectBypassDomains = ["panel.example.org"],
            Keys = EngineKeys.Generate(),
        };

        var json = compiler.Compile(ruleSet, [SampleVless()], options).Json;
        var root = JsonNode.Parse(json)!;
        var dnsRules = root["dns"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();

        var panelRule = dnsRules.FirstOrDefault(r =>
            (r["domain"]?.AsArray().Any(d => (string?)d == "panel.example.org") == true)
            || (r["domain_suffix"]?.AsArray().Any(d => (string?)d == "panel.example.org") == true));

        // В режиме Direct основной DNS зашифрован (dns-direct), поэтому panel.example.org не должна
        // сваливаться в незашифрованный bootstrap только из-за точечного правила dns: tunnel.
        if (panelRule is not null)
            Assert.NotEqual("bootstrap", (string?)panelRule["server"]);

        AssertValidSingBoxConfig(json);
    }

    [Fact]
    public void Compiler_ProxyAll_SplitDns_keeps_direct_panel_direct_in_both_dns_and_route()
    {
        var compiler = new SingBoxConfigCompiler();
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.ProxyAll,
            DefaultMode = RoutingMode.Proxy,
            Rules =
            [
                // Desync-правило, которое ForProxyAll конвертирует в Proxy, совпадает с доменом панели.
                new RoutingRule { Match = MatchKind.Domain, Value = "*.panel.example", Mode = RoutingMode.Desync },
            ],
        };

        var options = new SingBoxOptions
        {
            DnsMode = DnsMode.Split,
            PanelHosts = ["sub.panel.example"],
            Keys = EngineKeys.Generate(),
        };

        var json = compiler.Compile(ruleSet, [SampleVless()], options).Json;
        var root = JsonNode.Parse(json)!;

        var dnsRules = root["dns"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();
        int idxPanelDns = dnsRules.FindIndex(r =>
            r["domain"]?.AsArray().Any(d => (string?)d == "sub.panel.example") == true
            && (string?)r["server"] == "bootstrap");
        int idxFakeDns = dnsRules.FindIndex(r =>
            r["domain_suffix"]?.AsArray().Any(d => (string?)d == "panel.example") == true
            && (string?)r["server"] == "fake");

        Assert.True(idxPanelDns >= 0, "Для прямой панели sub.panel.example должно быть DNS-правило bootstrap");
        Assert.True(idxFakeDns < 0 || idxPanelDns < idxFakeDns,
            "Прямая панель sub.panel.example в DNS должна идти ДО fake-правила *.panel.example");

        var routeRules = root["route"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();
        int idxPanelRoute = routeRules.FindIndex(r =>
            r["domain"]?.AsArray().Any(d => (string?)d == "sub.panel.example") == true
            && (string?)r["outbound"] == "direct");
        Assert.True(idxPanelRoute >= 0, "Для прямой панели sub.panel.example должно быть прямое правило в route");

        AssertValidSingBoxConfig(json);
    }

    [Fact]
    public void Compiler_WireGuard_domain_endpoint_with_Ipv6_off_FakeIp_off_and_SplitDns_passes_singbox_check()
    {
        var compiler = new SingBoxConfigCompiler();
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.ProxyAll,
            DefaultMode = RoutingMode.Proxy,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Domain, Value = "*.ru", Mode = RoutingMode.Direct },
            ],
        };

        var options = new SingBoxOptions
        {
            DnsMode = DnsMode.Split,
            FakeIpInFullTunnel = false,
            Ipv6 = false,
            Keys = EngineKeys.Generate(),
        };

        var json = compiler.Compile(ruleSet, [SampleWireGuardDomain()], options).Json;
        var root = JsonNode.Parse(json)!;

        var route = root["route"]!.AsObject();
        var defaultResolver = route["default_domain_resolver"]!.AsObject();
        Assert.Equal("ipv4_only", (string?)defaultResolver["strategy"]);

        var resolveRule = route["rules"]!.AsArray().OfType<JsonObject>()
            .FirstOrDefault(r => (string?)r["action"] == "resolve");
        Assert.NotNull(resolveRule);
        Assert.Equal("ipv4_only", (string?)resolveRule!["strategy"]);

        AssertValidSingBoxConfig(json);
    }

    [Fact]
    public void DnsPath_ignores_inline_compiler_rule_set_and_handles_ProxyAll_without_FakeIp()
    {
        var compiler = new SingBoxConfigCompiler();
        var bigHosts = Enumerable.Range(0, 270).Select(i => $"site-{i}.example.org").ToList();
        var listRule = new RoutingRule
        {
            Match = MatchKind.HostList,
            Value = "big.txt",
            Mode = RoutingMode.Proxy,
        };
        listRule.LoadHostList(bigHosts);

        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Direct,
            Rules = [listRule],
        };

        var json = compiler.Compile(ruleSet, [SampleVless()], new SingBoxOptions
        {
            DnsMode = DnsMode.Split,
            Keys = EngineKeys.Generate(),
        }).Json;
        AssertValidSingBoxConfig(json);

        var config = JsonNode.Parse(json)!;
        var explainLines = DnsPath.Explain(
            "other.example.net",
            new Dictionary<string, List<IPAddress>>(),
            config,
            tunnelRunning: true,
            systemResolvers: []);

        // Inline rule_set компилятора (nz-list-*) не является модом AdBlock.
        Assert.DoesNotContain(explainLines, line => line.Contains("rule_set", StringComparison.OrdinalIgnoreCase));

        // В ProxyAll с FakeIpInFullTunnel = false движок должен резолвить проксируемое имя
        // напрямую через туннельный DNS (без FakeIP).
        var proxyAllNoFake = new AppSettings
        {
            DnsMode = DnsMode.Split,
            FakeIpInFullTunnel = false,
            SubscriptionUrl = "https://example.invalid/sub",
        }.With(new EngineChoice { Desync = false, Tunnel = true });
        var proxyDecision = new RuleDecision { Mode = RoutingMode.Proxy };
        var infoNoFake = DnsPath.Analyze("blocked.example", proxyAllNoFake, proxyDecision);
        Assert.NotEqual(DnsResolutionKind.FakeIp, infoNoFake.Kind);

        // В HybridProxyOnly (только локальный прокси без TUN) системные запросы DNS идут через Windows.
        var hybridProxyOnly = new AppSettings
        {
            DnsMode = DnsMode.Split,
            LocalProxyOn = true,
            LocalProxyCard = true,
            HybridProxyOnly = true,
            SubscriptionUrl = "https://example.invalid/sub",
            PresetName = "Universal V14",
        }.With(new EngineChoice { Desync = true, Tunnel = true });
        Assert.True(hybridProxyOnly.HybridProxyOnlyActive);
        var directDecision = new RuleDecision { Mode = RoutingMode.Direct };
        var infoProxyOnly = DnsPath.Analyze("direct.example", hybridProxyOnly, directDecision);
        Assert.Equal(DnsResolutionKind.System, infoProxyOnly.Kind);
    }

    // =========================================================================
    // 2. Автоподбор, BlockCheck, PageAssets, DnsRouteProbe, Discord/YouTube, Pins
    // =========================================================================

    private sealed class CannedHttpStream : Stream
    {
        private readonly Queue<byte[]> _chunks;
        private readonly bool _hangAtEnd;
        private byte[]? _current;
        private int _offset;
        public List<string> WrittenRequests { get; } = [];

        public CannedHttpStream(IEnumerable<byte[]> chunks, bool hangAtEnd = false)
        {
            _chunks = new Queue<byte[]>(chunks);
            _hangAtEnd = hangAtEnd;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_current is null || _offset >= _current.Length)
            {
                if (_chunks.Count == 0)
                {
                    if (_hangAtEnd)
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                    return 0;
                }

                _current = _chunks.Dequeue();
                _offset = 0;
            }

            int take = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsSpan(_offset, take).CopyTo(buffer.Span);
            _offset += take;
            return take;
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WrittenRequests.Add(Encoding.ASCII.GetString(buffer, offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WrittenRequests.Add(Encoding.ASCII.GetString(buffer.Span));
            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static byte[] GzipBytes(string text)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(Encoding.UTF8.GetBytes(text));
        return ms.ToArray();
    }

    private static byte[] ChunkEncode(byte[] payload, string extension = "", string trailer = "")
    {
        using var ms = new MemoryStream();
        if (payload.Length > 0)
        {
            ms.Write(Encoding.ASCII.GetBytes($"{payload.Length:x}{extension}\r\n"));
            ms.Write(payload);
            ms.Write("\r\n"u8);
        }

        ms.Write(Encoding.ASCII.GetBytes($"0{extension}\r\n{trailer}\r\n"));
        return ms.ToArray();
    }

    [Fact]
    public async Task BlockCheck_ProbeStream_skips_103_Early_Hints_and_reads_200_keep_alive()
    {
        var body = new string('A', 40 * 1024);
        var raw =
            "HTTP/1.1 103 Early Hints\r\nLink: </style.css>; rel=preload; as=style\r\n\r\n"
            + $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n"
            + body;

        using var stream = new CannedHttpStream([Encoding.ASCII.GetBytes(raw)], hangAtEnd: true);
        var result = await BlockCheck.ProbeStreamAsync(
            stream, "example.com", [IPAddress.Parse("93.184.216.34")],
            "/", allowSameHostRedirect: true, allowRepeatOnKeepAlive: false,
            CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(400));

        Assert.True(result.Data.Ok, result.Data.Detail);
        Assert.Equal(200, result.Data.StatusCode);
    }

    [Fact]
    public async Task BlockCheck_ProbeStream_handles_TransferEncoding_gzip_chunked_overrides_ContentLength_and_chunk_trailers()
    {
        var html = "<html><head><script src=\"/assets/app.js\"></script></head><body>" + new string('x', 2000) + "</body></html>";
        var gz = GzipBytes(html);
        var chunked = ChunkEncode(gz, extension: ";ext=1", trailer: "X-Checksum: abc\r\n");

        // Multi-header Transfer-Encoding + конфликтующий огромный Content-Length (RFC 9112 §6.3 — игнорируется).
        var headers = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n"
            + "Transfer-Encoding: gzip\r\n"
            + "Transfer-Encoding: chunked\r\n"
            + "Content-Length: 9999999\r\n"
            + "Connection: close\r\n\r\n");

        using var stream = new CannedHttpStream([headers, chunked], hangAtEnd: true);
        var result = await BlockCheck.ProbeStreamAsync(
            stream, "example.com", [IPAddress.Parse("93.184.216.34")],
            "/", allowSameHostRedirect: false, allowRepeatOnKeepAlive: false,
            CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(400));

        Assert.True(result.Data.Ok, result.Data.Detail);
        Assert.Contains("/assets/app.js", result.Data.Assets);
    }

    [Fact]
    public async Task BlockCheck_ProbeStream_marks_429_as_BotWall_and_handles_protocol_relative_and_dual_Location()
    {
        // 1. 429 Too Many Requests → BotWall = true.
        var raw429 = Encoding.ASCII.GetBytes("HTTP/1.1 429 Too Many Requests\r\nContent-Length: 9\r\nConnection: close\r\n\r\nRateLimit");
        using (var s429 = new CannedHttpStream([raw429]))
        {
            var r429 = await BlockCheck.ProbeStreamAsync(
                s429, "example.com", null, "/", false, false, CancellationToken.None, TimeSpan.FromMilliseconds(400));
            Assert.True(r429.Data.BotWall);
            Assert.Equal(429, r429.Data.StatusCode);
        }

        // 2. Protocol-relative Location //www.example.com/en/ → Moved = www.example.com.
        var rawProtoRel = Encoding.ASCII.GetBytes(
            "HTTP/1.1 302 Found\r\nLocation: //www.example.com/en/\r\nContent-Length: 0\r\n\r\n");
        using (var sRel = new CannedHttpStream([rawProtoRel]))
        {
            var rRel = await BlockCheck.ProbeStreamAsync(
                sRel, "example.com", null, "/", true, false, CancellationToken.None, TimeSpan.FromMilliseconds(400));
            Assert.Equal("www.example.com", rRel.Data.Moved);
        }

        // 3. Конфликтующие два заголовка Location игнорируются (не приводят к произвольному переходу).
        var rawDualLoc = Encoding.ASCII.GetBytes(
            "HTTP/1.1 302 Found\r\nLocation: https://www.example.com/a\r\nLocation: https://app.example.com/b\r\nContent-Length: 0\r\n\r\n");
        using (var sDual = new CannedHttpStream([rawDualLoc]))
        {
            var rDual = await BlockCheck.ProbeStreamAsync(
                sDual, "example.com", null, "/", true, false, CancellationToken.None, TimeSpan.FromMilliseconds(400));
            Assert.Null(rDual.Data.Moved);
        }

        // 4. Отрицательный Content-Length отвергается.
        var negCl = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: -50\r\n\r\n");
        Assert.Null(BlockCheck.ParseContentLength(negCl, negCl.Length));
    }

    [Fact]
    public void PageAssets_Unchunk_and_Decode_preserve_partial_content_on_truncated_streams()
    {
        // Усечённый chunked после первого валидного чанка.
        var partialChunked = Encoding.ASCII.GetBytes("13\r\n<script src='/a.js'\r\n20\r\ntruncated");
        var unchunked = PageAssets.Unchunk(partialChunked);
        Assert.NotNull(unchunked);
        Assert.Contains("<script src='/a.js'", Encoding.ASCII.GetString(unchunked!));

        // Переполнение размера чанка не бросает исключение и не падает.
        var hugeChunk = Encoding.ASCII.GetBytes("7fffffff\r\nabc");
        Assert.Null(PageAssets.Unchunk(hugeChunk));

        // Усечённый gzip возвращает уже распакованный префикс вместо null.
        var bigHtml = "<html><head><link href=\"/app.css\" rel=\"stylesheet\"></head><body>"
            + string.Concat(Enumerable.Range(0, 400).Select(i => $"<p>paragraph-{i}-lorem-ipsum</p>"))
            + "</body></html>";
        var gzFull = GzipBytes(bigHtml);
        var gzTruncated = gzFull[..^20];
        var decodedGz = PageAssets.Decode(gzTruncated, chunked: false, contentEncoding: "gzip");
        Assert.NotNull(decodedGz);
        Assert.Contains("/app.css", decodedGz!);

        // Усечённый raw deflate также сохраняет уже распакованные байты.
        byte[] rawDeflate;
        using (var ms = new MemoryStream())
        {
            using (var df = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                df.Write(Encoding.UTF8.GetBytes(bigHtml));
            rawDeflate = ms.ToArray();
        }
        var decodedDeflate = PageAssets.Decode(rawDeflate[..^15], chunked: false, contentEncoding: "deflate");
        Assert.NotNull(decodedDeflate);
        Assert.Contains("/app.css", decodedDeflate!);
    }

    [Fact]
    public void Signatures_DeadPin_matches_BlockKind_Dns_via_ProbedAddresses()
    {
        var report = new TargetReport
        {
            Host = "claude.ai",
            Tcp = new ProbeOutcome { Ok = false },
            Tls = new ProbeOutcome { Ok = false },
            Http = new ProbeOutcome { Ok = false },
            Data = new ProbeOutcome { Ok = false },
            Kind = BlockKind.Dns,
            Addresses = ["104.18.38.10"],
            ProbedAddresses = ["198.51.100.77"],
        };

        var hosts = new Dictionary<string, List<IPAddress>>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude.ai"] = [IPAddress.Parse("198.51.100.77")],
        };

        var findings = Signatures.Find([report], hosts: hosts);
        Assert.Contains(findings, f => f.Signature == Signatures.DeadPin);
    }

    [Fact]
    public void DnsRouteProbe_includes_filtering_role_DoH_and_all_curated_resolvers()
    {
        var settings = new AppSettings
        {
            DnsMode = DnsMode.Split,
            DirectDnsServer = "9.9.9.9", // Quad9 — DnsGroup.Filtering
            TunnelDnsServer = "94.140.14.14", // AdGuard — DnsGroup.Filtering
            SubscriptionUrl = "https://example.invalid/sub",
        }.With(new EngineChoice { Desync = true, Tunnel = true });

        var (primary, _) = DnsRouteProbe.BuildCandidates(
            settings,
            RoutingMode.Proxy,
            BlockKind.TlsByAddress,
            currentRuleDns: null);

        Assert.Contains(primary, c => c.RuleDns == DnsProfiles.Direct && c.DohAddress == "9.9.9.9");
        Assert.Equal(5, DnsRouteProbe.CuratedCleanAddresses.Count);
        Assert.Contains("77.88.8.8", DnsRouteProbe.CuratedCleanAddresses);
        Assert.Contains("76.76.2.0", DnsRouteProbe.CuratedCleanAddresses);
    }

    [Fact]
    public async Task SiteFixer_TunnelOpens_rejects_429_403_dc_ban_and_PickDesyncRecipe_rejects_ip_literals()
    {
        Assert.False(SiteFixer.TunnelOpens(429, BlockKind.TlsDpi));
        Assert.False(SiteFixer.TunnelOpens(429, BlockKind.GeoBlock));

        using var cfChallenge = new HttpResponseMessage(HttpStatusCode.Forbidden);
        cfChallenge.Headers.TryAddWithoutValidation("cf-mitigated", "challenge");
        Assert.True(SiteFixer.Tunnel403IsChallenge(cfChallenge, "<html>403</html>"));

        using var bare403 = new HttpResponseMessage(HttpStatusCode.Forbidden);
        Assert.False(SiteFixer.Tunnel403IsChallenge(bare403, "<html><body>403 Forbidden: datacenter IP blocked</body></html>"));
        Assert.True(SiteFixer.Tunnel403IsChallenge(bare403, "<html><title>Just a moment...</title></html>"));

        var ipRes = await SiteFixer.PickDesyncRecipeAsync("1.1.1.1", null, CancellationToken.None);
        Assert.Null(ipRes.Found);
        Assert.Contains("IP-адреса", ipRes.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DiscordVoiceProbe_budget_expiry_returns_timeout_instead_of_throwing()
    {
        using var budget = new CancellationTokenSource();
        budget.Cancel();

        // outer = CancellationToken.None (пользователь не отменял), отменён только внутренний budget.
        var udp = await DiscordVoiceProbe.ProbeUdpAsync(IPAddress.Loopback, 50000, budget.Token, CancellationToken.None);
        Assert.False(udp.Responded);
        Assert.Contains("таймаут", udp.Detail, StringComparison.OrdinalIgnoreCase);

        var tls = await DiscordVoiceProbe.ProbeTlsPortAsync(IPAddress.Loopback, 443, "discord.media", "*.discord.media", budget.Token, CancellationToken.None);
        Assert.False(tls.TlsOk);
        Assert.Contains("таймаут", tls.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DiscordTuner_and_SaveWithRemovedSwaps_preserve_and_merge_AppliedServicePins()
    {
        var report = new DiscordProbeReport
        {
            Targets =
            [
                new DiscordTargetResult
                {
                    Kind = DiscordPartKind.Main,
                    Label = "Сайт и API",
                    DnsHost = "discord.com",
                    Sni = "discord.com",
                    Port = 443,
                    Address = "162.159.135.232",
                    Tries = 2,
                    TcpOk = 2,
                    TlsOk = 2,
                    BestTcpMs = 20,
                    BestTlsMs = 40,
                    Detail = "ок",
                },
            ],
            Udp = null,
            Log = new DiscordLogInsights(),
            ForeignHosts = [],
            ForeignHostsFromFlowseal = false,
            Desync = true,
            Aside = true,
        };

        var ctx = new DiscordTunerContext
        {
            PresetHasQuic = true,
            PresetHasVoiceIpFallback = true,
            CurrentTune = new DiscordTune { AppliedServicePins = ["discord-main"] },
        };

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.None, context: ctx);
        Assert.NotNull(decision.Tune);
        Assert.Contains("discord-main", decision.Tune!.AppliedServicePins ?? []);

        var settingsPath = Path.Combine(_tempDir, "netzapret.json");
        new AppSettings { Discord = new DiscordTune { AppliedServicePins = ["discord-main"] } }.Save(settingsPath);

        var (saved, _) = DiscordTuneRun.SaveWithRemovedSwaps(
            new DiscordTune { MainRecipeId = "fake-split" },
            path: settingsPath,
            appliedServicePins: ["discord-cdn"]);

        Assert.Contains("discord-main", saved.Discord!.AppliedServicePins!);
        Assert.Contains("discord-cdn", saved.Discord!.AppliedServicePins!);
    }

    [Fact]
    public async Task PinRefresh_probes_apex_before_api_subdomain_and_clears_replaced_suspects()
    {
        var hostsPath = Path.Combine(_tempDir, "hosts");
        var suspectsPath = Path.Combine(_tempDir, "pin-suspects.json");

        File.WriteAllLines(hostsPath,
        [
            HostsEditor.BlockBegin,
            "198.51.100.50 api.claude.ai # nz:via=comss",
            "198.51.100.50 claude.ai # nz:via=comss",
            HostsEditor.BlockEnd,
        ]);

        var probedNames = new List<string>();
        var net = new PinNet
        {
            Probe = (addr, name, _) =>
            {
                probedNames.Add($"{addr} {name}");
                // api.claude.ai мёртв на старом IP, но сам claude.ai на этом IP жив!
                return Task.FromResult(name.Equals("claude.ai", StringComparison.OrdinalIgnoreCase)
                    ? PinVerdict.Works
                    : PinVerdict.Dead);
            },
            Ask = (_, _, _) => Task.FromResult<ServerAnswers?>(null),
            Online = _ => Task.FromResult(true),
        };

        var res = await PinRefresh.CheckAsync(net, hostsPath, suspectsPath, byHand: false, CancellationToken.None);
        Assert.Equal("198.51.100.50 claude.ai", probedNames[0]);
        Assert.Empty(res.Dead);
        Assert.Equal(0, res.Suspects);

        // Теперь имитируем полную замену мёртвого IP — suspect должен исчезнуть из pin-suspects.json.
        File.WriteAllText(suspectsPath, JsonSerializer.Serialize(new[] { "198.51.100.50" }));
        var replaceNet = new PinNet
        {
            Probe = (addr, _, _) => Task.FromResult(addr == "198.51.100.50" ? PinVerdict.Dead : PinVerdict.Works),
            Ask = (_, _, _) => Task.FromResult<ServerAnswers?>(new ServerAnswers(
                new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["claude.ai"] = [IPAddress.Parse("198.51.100.99")],
                    ["chatgpt.com"] = [IPAddress.Parse("198.51.100.99")],
                    ["api.claude.ai"] = [IPAddress.Parse("198.51.100.99")],
                }, [])),
            Online = _ => Task.FromResult(true),
        };

        var replaced = await PinRefresh.CheckAsync(replaceNet, hostsPath, suspectsPath, byHand: false, CancellationToken.None);
        Assert.True(replaced.Changes.Count > 0 || replaced.Moved.Count > 0);
        Assert.Contains("198.51.100.99", File.ReadAllText(hostsPath));
        Assert.Equal(0, replaced.Suspects);
        Assert.DoesNotContain("198.51.100.50", File.ReadAllText(suspectsPath));
    }

    [Fact]
    public void PageResources_Extract_upgrades_SampleUrl_after_preconnect_and_HostsFile_skips_blocking_entries()
    {
        var html = """
            <html><head>
              <link rel="preconnect" href="https://cdn.static.example">
              <script src="https://cdn.static.example/assets/bundle.js"></script>
            </head><body></body></html>
            """;

        var extracted = PageResources.Extract("site.example", html);
        var cdn = Assert.Single(extracted.Resources);
        Assert.Equal("cdn.static.example", cdn.Host);
        Assert.Equal("https://cdn.static.example/assets/bundle.js", cdn.SampleUrl);

        // HostsFile.DescribeDesyncExclusions не включает 0.0.0.0 / 127.0.0.1 / ::1.
        var hostsPath = Path.Combine(_tempDir, "hosts-excl");
        File.WriteAllLines(hostsPath,
        [
            "0.0.0.0 ads.example",
            "127.0.0.1 tracker.example",
            "::1 local6.example",
            "198.51.100.12 real-pin.example",
        ]);
        var emptyRules = new RuleSet { DefaultMode = RoutingMode.Direct, Rules = [] };
        var excludedNames = HostsFile.DescribeDesyncExclusions(emptyRules, hostsPath)
            .Select(x => x.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.DoesNotContain("ads.example", excludedNames);
        Assert.DoesNotContain("tracker.example", excludedNames);
        Assert.DoesNotContain("local6.example", excludedNames);
        Assert.Contains("real-pin.example", excludedNames);

        // HostsEditor.RemoveForeignNames возвращает RevertedBy == null при успешном снятии.
        var rm = HostsEditor.RemoveForeignNames(["real-pin.example"], hostsPath);
        Assert.Single(rm.Removed);
        Assert.Null(rm.RevertedBy);
        Assert.Null(rm.Reverted);

        Assert.True(RecipeTrial.IsFilterBusyFailure("winws2 завершился с кодом 1: another instance already running with the same filter"));
        Assert.False(RecipeTrial.IsFilterBusyFailure("winws2 завершился с кодом 1: invalid option"));
    }

    // =========================================================================
    // 3. Секреты, отчёты, гонки надзора/прокси и Win32
    // =========================================================================

    [Fact]
    public void LogSecrets_closes_wave2_bypasses_and_preserves_tg_proxy_structure()
    {
        var cases = new (string Input, string Secret)[]
        {
            ("Authorization: Basic YTpi", "YTpi"),
            ("Authorization: Basic dXNlcjpwYXNz==", "dXNlcjpwYXNz=="),
            ("Authorization: Bearer super-jwt-token-12345", "super-jwt-token-12345"),
            ("Proxy-Authorization: raw-proxy-secret-999", "raw-proxy-secret-999"),
            ("x-api-key: my-api-secret-value", "my-api-secret-value"),
            ("private-key='super-private-key-val'", "super-private-key-val"),
            ("""{"inner":"{\"password\":\"escaped-pass-777\"}"}""", "escaped-pass-777"),
            ("cli --token=inline-cli-secret --secret 'quoted-cli-secret'", "inline-cli-secret"),
            ("cli --token=inline-cli-secret --secret 'quoted-cli-secret'", "quoted-cli-secret"),
            ("import happ://add/https://panel.secret/sub/abc123", "panel.secret"),
            ("import mihomo://install-config?url=https://panel.secret/x", "panel.secret"),
            ("import clash://install-config?url=https://panel.secret/y", "panel.secret"),
            ("import naive+quic://u:p@host.secret:443", "host.secret"),
            ("import snell://psk123@host.secret:443", "psk123"),
            ("import shadowtls://pass123@host.secret:443", "pass123"),
            ("GET https://alice:p@ssw0rd@proxy.example/sub", "p@ssw0rd"),
            ("link tg://proxy?server=127.0.0.1&port=1443&secret=ee0123456789abcdef0123456789abcdef676f6f676c652e636f6d", "0123456789abcdef0123456789abcdef676f6f676c652e636f6d"),
        };

        foreach (var (input, secret) in cases)
        {
            var scrubbed = LogSecrets.Scrub(input);
            Assert.DoesNotContain(secret, scrubbed, StringComparison.OrdinalIgnoreCase);
        }

        // tg://proxy структура сохраняется, скрывается именно hex-секрет.
        var tgScrubbed = LogSecrets.Scrub("tg://proxy?server=127.0.0.1&port=1443&secret=ee0123456789abcdef0123456789abcdef676f6f676c652e636f6d");
        Assert.Contains("tg://proxy?server=127.0.0.1&port=1443&secret=", tgScrubbed);
    }

    [Fact]
    public void Truncate_after_redact_prevents_secret_leak_across_reports_and_detectors()
    {
        var pad = new string('x', 220);
        const string secretUrl = "https://sub.secret-provider.example/token/ABCDEF1234567890";
        const string tgSecret = "0123456789abcdef0123456789abcdef";

        // 1. EngineErrors.ScanReport с secrets чистит URL подписки ДО обрезки на 219 символов.
        var stateWithUrl = new SupervisorState
        {
            SupervisorProcessId = 1,
            StartedAt = DateTimeOffset.Now,
            Services =
            [
                new ServiceState
                {
                    Name = "sing-box",
                    Health = ServiceHealth.Faulted,
                    LastErrorCode = "NZ-SB-CFG",
                    LastError = $"{pad} {secretUrl}",
                },
            ],
        };
        var findings = EngineErrors.ScanReport(stateWithUrl, null, [], DateTimeOffset.Now, secrets: [secretUrl]);
        Assert.NotEmpty(findings);
        Assert.DoesNotContain("ABCDEF1234567890", findings[0].Sample ?? string.Empty);

        // 2. TgProxyReport чистит secret ДО обрезки на 180 символов.
        var tgLog = $"2026-12-23 ERROR {new string('y', 140)} tg://proxy?server=127.0.0.1&port=1443&secret=dd{tgSecret}";
        var tgReport = TgProxyReport.Build(new AppSettings(), null, null, tgLog, Path.Combine(_tempDir, "none.json"), machine: false);
        Assert.DoesNotContain(tgSecret, tgReport);

        // 3. WindowsCrashLog (EventID 1026) чистит секрет ДО обрезки на 260 символов.
        var xml = $"""
            <Event>
              <System>
                <EventID>1026</EventID>
                <TimeCreated SystemTime="2026-12-23T12:00:00Z" />
              </System>
              <EventData>
                <Data>Application: NetZapret.exe
            Exception: {pad} vless://11111111-2222-3333-4444-555555555555@node.secret:443#DE</Data>
              </EventData>
            </Event>
            """;
        var crashes = WindowsCrashLog.ParseXml(xml);
        var crash = Assert.Single(crashes);
        Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", crash.Detail ?? string.Empty);
        Assert.DoesNotContain("node.secret", crash.Detail ?? string.Empty);

        // 4. ProblemDetector чистит секрет ДО обрезки на 140/150 символов.
        var ex = new InvalidOperationException($"{new string('z', 110)} https://bob:supersecret99@panel.example/sub");
        var guiNotice = ProblemDetector.FromUnhandledException(ex);
        Assert.DoesNotContain("supersecret99", guiNotice.Body);
        Assert.DoesNotContain("supersecret99", guiNotice.SuggestedDescription);

        var startNotice = ProblemDetector.FromEngineStartFailure("Сбой", $"{new string('z', 120)} password=verysecretpass123");
        Assert.NotNull(startNotice);
        Assert.DoesNotContain("verysecretpass123", startNotice!.Body);
        Assert.DoesNotContain("verysecretpass123", startNotice.SuggestedDescription);

        // 5. ExtractWintunSetupApiSections режет по границе строки, не разрезая путь профиля пополам.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var setupLog = new StringBuilder();
        setupLog.AppendLine(">>>  [Device Install - wintun]");
        for (int i = 0; i < 60; i++)
            setupLog.AppendLine($"     inf: {profile}\\NetZapret\\wintun-{i:D3}.inf");
        setupLog.AppendLine("<<<  [Exit status: SUCCESS]");
        var extracted = SupportReport.ExtractWintunSetupApiSections(setupLog.ToString(), maxSections: 3, maxChars: 600);
        Assert.NotNull(extracted);
        var redactedSetup = SupportReport.Redact(extracted!, []);
        if (!string.IsNullOrEmpty(profile))
            Assert.DoesNotContain(Path.GetFileName(profile), redactedSetup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SupportReport_CollectKnownSecrets_and_Redact_hide_EngineKeys_unwrapped_URL_json_escaped_DoH_path_and_percent_profile()
    {
        var root = Path.Combine(_tempDir, "install");
        Directory.CreateDirectory(Path.Combine(root, "config"));
        Directory.CreateDirectory(Path.Combine(root, "runtime"));

        const string innerUrl = "https://panel.secret.example/sub?id=1&token=XYZ+999";
        const string wrappedUrl = "happ://add/" + innerUrl;
        const string customDohPath = "/my-nextdns-secret-id-42";

        new AppSettings
        {
            SubscriptionUrl = wrappedUrl,
            DnsProfiles = [new DnsProfile { Id = "next", Name = "Next", Server = "dns.nextdns.io", Path = customDohPath }],
        }.Save(Path.Combine(root, "config", "netzapret.json"));

        var keys = EngineKeys.Generate();
        var singBoxJson = $$"""
            {
              "experimental": { "clash_api": { "external_controller": "127.0.0.1:9090", "secret": "{{keys.ClashSecret}}" } },
              "inbounds": [ { "type": "mixed", "tag": "health-in", "listen_port": 21090, "users": [ { "username": "{{keys.User}}", "password": "{{keys.Password}}" } ] } ]
            }
            """;
        File.WriteAllText(Path.Combine(root, "runtime", "singbox.json"), singBoxJson);

        var known = SupportReport.CollectKnownSecrets(root);
        var jsonEscapedInner = JsonEncodedText.Encode(innerUrl).ToString();

        var sample = $"wrapped={wrappedUrl}\ninner={innerUrl}\nescaped={jsonEscapedInner}\nclash={keys.ClashSecret}\nhealth={keys.Password}\ndoh={customDohPath}";
        var redacted = SupportReport.Redact(sample, known);

        Assert.DoesNotContain("panel.secret.example", redacted);
        Assert.DoesNotContain("XYZ+999", redacted);
        Assert.DoesNotContain(jsonEscapedInner, redacted);
        Assert.DoesNotContain(keys.ClashSecret, redacted);
        Assert.DoesNotContain(keys.Password, redacted);
        Assert.DoesNotContain(customDohPath, redacted);

        // Проверяем ProxyLogScrubber на диске (debug-лог WireGuard).
        var probeLog = Path.Combine(_tempDir, "probe-wg.log");
        File.WriteAllText(probeLog, "DEBUG wg: private_key=aabbccddeeff00112233445566778899\npeer vless://11111111-2222-3333-4444-555555555555@1.2.3.4:443\n");
        ProxyLogScrubber.ScrubFileQuietly(probeLog);
        var scrubbedDisk = File.ReadAllText(probeLog);
        Assert.DoesNotContain("aabbccddeeff00112233445566778899", scrubbedDisk);
        Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", scrubbedDisk);
    }

    [Fact]
    public async Task SweepCoordinator_disposed_token_does_not_leak_semaphore()
    {
        var coord = new SweepCoordinator();
        var disposedCts = new CancellationTokenSource();
        var deadToken = disposedCts.Token;
        disposedCts.Dispose();

        // CreateLinkedTokenSource(deadToken) может бросить ObjectDisposedException или вернуть токен —
        // в любом случае семафор _gate не должен оставаться захваченным.
        try
        {
            using var maybeLease = coord.TryBeginBackground(deadToken);
        }
        catch (ObjectDisposedException)
        {
        }

        using var bg = coord.TryBeginBackground(CancellationToken.None);
        Assert.NotNull(bg);
        bg!.Dispose();

        using var manual = await coord.BeginManualAsync(CancellationToken.None);
        Assert.NotNull(manual);
    }

    [Fact]
    public async Task ServerHealthCache_concurrent_Save_and_Reload_does_not_lose_fresh_entries()
    {
        var path = Path.Combine(_tempDir, "server-health.json");
        var cache = ServerHealthCache.Load(path);

        var t1 = Task.Run(() =>
        {
            for (int i = 0; i < 40; i++)
            {
                cache.Set(new ServerHealth
                {
                    Tag = $"srv-{i}",
                    Success = true,
                    LatencyMs = 50 + i,
                    CheckedAt = DateTimeOffset.UtcNow,
                });
                cache.Save(path);
            }
        });
        var t2 = Task.Run(() =>
        {
            for (int i = 0; i < 40; i++)
                cache.Reload(path);
        });

        await Task.WhenAll(t1, t2);
        cache.Save(path);

        var reloaded = ServerHealthCache.Load(path);
        for (int i = 0; i < 40; i++)
            Assert.NotNull(reloaded.Find($"srv-{i}"));
    }

    [Fact]
    public void EngineKeys_and_EnginePorts_do_not_return_stale_cache_on_fast_same_length_rewrite()
    {
        var cfgPath = Path.Combine(_tempDir, "singbox.json");
        var k1 = EngineKeys.Generate();
        var k2 = EngineKeys.Generate();

        static string MakeConfig(EngineKeys k, int clashPort) => $$"""
            {
              "experimental": { "clash_api": { "external_controller": "127.0.0.1:{{clashPort}}", "secret": "{{k.ClashSecret}}" } },
              "inbounds": [ { "type": "mixed", "tag": "health-in", "listen_port": 21090, "users": [ { "username": "{{k.User}}", "password": "{{k.Password}}" } ] } ]
            }
            """;

        SingBoxConfigCompiler.WriteToFile(cfgPath, MakeConfig(k1, 19090));
        Assert.Equal(k1.ClashSecret, EngineKeys.Current(cfgPath)?.ClashSecret);
        Assert.Equal(19090, EnginePorts.Current(cfgPath).ClashPort);

        // Быстрая перезапись той же длины (и даже с подстановкой того же LastWriteTimeUtc).
        var oldTime = File.GetLastWriteTimeUtc(cfgPath);
        SingBoxConfigCompiler.WriteToFile(cfgPath, MakeConfig(k2, 19091));
        File.SetLastWriteTimeUtc(cfgPath, oldTime);

        Assert.Equal(k2.ClashSecret, EngineKeys.Current(cfgPath)?.ClashSecret);
        Assert.Equal(19091, EnginePorts.Current(cfgPath).ClashPort);
    }

    [Fact]
    public void AdapterDns_uses_EffectiveDirectDnsServer_in_Split_mode()
    {
        var settings = new AppSettings
        {
            DnsMode = DnsMode.Split,
            DnsServer = "1.1.1.1",
            DirectDnsServer = "8.8.8.8",
            TunnelDnsServer = "9.9.9.10",
            SubscriptionUrl = "https://example.invalid/sub",
        }.With(new EngineChoice { Desync = true, Tunnel = true });

        var v4 = AdapterDns.ResolverAddresses(settings, out var refusal);
        Assert.Null(refusal);
        Assert.Contains("8.8.8.8", v4);
        Assert.DoesNotContain("1.1.1.1", v4);

        var v6 = AdapterDns.ResolverAddressesV6(settings);
        Assert.Contains(v6, a => a.StartsWith("2001:4860:4860::", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EngineRequests_SendAsync_returns_immediately_when_superseded_by_another_Ask()
    {
        var reqPath = Path.Combine(_tempDir, "engine-request.json");
        var repPath = Path.Combine(_tempDir, "engine-reply.json");

        var sw = Stopwatch.StartNew();
        var sendTask = EngineRequests.SendAsync(
            EngineVerb.Restart,
            "caller-1",
            take: TimeSpan.FromSeconds(10),
            answer: TimeSpan.FromMinutes(3),
            taken: null,
            CancellationToken.None,
            reqPath,
            repPath);

        // Ждём, пока caller-1 запишет файл, затем другой процесс перезаписывает просьбу.
        await Task.Delay(120);
        var other = EngineRequests.Ask(EngineVerb.Stop, "caller-2", DateTimeOffset.Now, reqPath);

        var result = await sendTask;
        sw.Stop();

        Assert.False(result.Taken);
        Assert.Null(result.Reply);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"SendAsync не должен ждать 3 минуты, занял {sw.Elapsed}");
        Assert.True(EngineRequests.Pending(other.Id, reqPath));
    }

    [Fact]
    public void ConfigSnapshotStore_validates_disposed_and_unknown_snapshot_in_ArmAutoRollback()
    {
        var settingsPath = Path.Combine(_tempDir, "s.json");
        var rulesPath = Path.Combine(_tempDir, "r.yaml");
        var ownRoot = Path.Combine(_tempDir, "own");
        File.WriteAllText(settingsPath, "{}");

        var store = new ConfigSnapshotStore(settingsPath, rulesPath, ownRoot);
        Assert.Throws<ArgumentException>(() => store.ArmAutoRollback("missing-id", "test", TimeSpan.FromSeconds(10)));

        var snap = store.Create("snap-1");
        store.Dispose();
        Assert.Throws<ObjectDisposedException>(() => store.ArmAutoRollback(snap.Id, "test", TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Supervisor_UpstreamDown_preserves_RestartResetWindow_and_ScheduleRestart_uses_unbreakable_stop()
    {
        var fakeNow = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var statePath = Path.Combine(_tempDir, "sup-state.json");

        using var service = new MockCheckService();
        using var supervisor = new ProcessSupervisor([service], new SupervisorOptions
        {
            CheckInterval = TimeSpan.FromMilliseconds(20),
            ReadinessTimeout = TimeSpan.FromSeconds(5),
            RestartBackoff = TimeSpan.FromMilliseconds(10),
            RestartResetWindow = TimeSpan.FromMinutes(15),
            StatePath = statePath,
            LogPath = null,
            RegisterPowerNotifications = false,
            LogNetworkChanges = false,
            UtcNow = () => fakeNow,
        });

        // 1. Старт → 1 сбой → возврат Healthy → кратковременный UpstreamDown → возврат Healthy + 16 мин → RestartCount сброшен!
        service.NoteRestart();
        Assert.Equal(1, service.RestartCount);

        using var runCts = new CancellationTokenSource();
        int step = 0;
        service.NextCheck = () =>
        {
            int s = Interlocked.Increment(ref step);
            return s switch
            {
                1 => ServiceCheck.Healthy, // старт Healthy
                2 => ServiceCheck.Healthy, // первый тик Healthy
                3 => ServiceCheck.UpstreamDown, // внешний сбой выходов — НЕ должен сбрасывать окно!
                4 => AdvanceAndHealthy(ref fakeNow, TimeSpan.FromMinutes(16)),
                _ => CancelAndHealthy(runCts),
            };
        };

        await supervisor.RunAsync(runCts.Token);
        Assert.Equal(0, service.RestartCount);

        static ServiceCheck AdvanceAndHealthy(ref DateTimeOffset clock, TimeSpan delta)
        {
            clock += delta;
            return ServiceCheck.Healthy;
        }

        static ServiceCheck CancelAndHealthy(CancellationTokenSource cts)
        {
            cts.Cancel();
            return ServiceCheck.Healthy;
        }
    }

    [Fact]
    public void SupervisedService_helpers_RecordableExit_Ready_monotonic_and_Win32_disposals_are_safe()
    {
        // WatchExitAsync не должен писать direct и служебные группы в server-health.json.
        Assert.False(SingBoxService.IsRecordableExit(null));
        Assert.False(SingBoxService.IsRecordableExit("direct"));
        Assert.False(SingBoxService.IsRecordableExit("DIRECT"));
        Assert.False(SingBoxService.IsRecordableExit("auto"));
        Assert.False(SingBoxService.IsRecordableExit("auto-latency"));
        Assert.True(SingBoxService.IsRecordableExit("DE-Frankfurt"));

        // Монотонная проверка WinwsService.Ready не зависит от скачков системных часов.
        Assert.False(WinwsService.Ready(alive: true, capturing: false, elapsed: TimeSpan.FromSeconds(2)));
        Assert.True(WinwsService.Ready(alive: true, capturing: false, elapsed: WinwsService.CaptureGrace));
        Assert.True(WinwsService.Ready(alive: true, capturing: true, elapsed: TimeSpan.FromMilliseconds(10)));
        Assert.False(WinwsService.Ready(alive: false, capturing: true, elapsed: TimeSpan.FromMinutes(1)));

        // Повторный SupervisorStop.Listen и двойной Dispose ProcessJob / PowerResumeWatcher не бросают.
        var t1 = SupervisorStop.Listen();
        var t2 = SupervisorStop.Listen();
        Assert.False(t1.IsCancellationRequested);
        Assert.False(t2.IsCancellationRequested);

        using var job = new ProcessJob();
        job.Dispose();
        job.Dispose();
        Assert.False(job.IsAvailable);

        using var watcher = new PowerResumeWatcher(registerNative: false);
        watcher.Dispose();
        watcher.Dispose();
    }

    [Fact]
    public async Task DiscordNodes_ReadHttpResponse_skips_1xx_across_16KB_boundary_without_losing_tail_and_rejects_101()
    {
        // 1. 103 Early Hints (16 000 Б с паразитными Transfer-Encoding/Content-Length) +
        //    финальные заголовки 200 OK (~900 Б) + тело:
        //    Read #1 = 7000 Б, Read #2 = 7000 Б (headerAcc = 14000 Б),
        //    Read #3 = 4000 Б (toHeader = 2384 < 4000; 103 заканчивается на 16000,
        //    в headerAcc попадают лишь первые 384 Б заголовков 200 OK, а остаток заголовков и начало тела
        //    лежат в buffer[2384..4000] и НЕ должны потеряться!).
        var pad103Prefix = "HTTP/1.1 103 Early Hints\r\nTransfer-Encoding: chunked\r\nContent-Length: 999999\r\nX-Pad: ";
        var pad103Len = 16000 - pad103Prefix.Length - 4;
        var interim103 = pad103Prefix + new string('a', pad103Len) + "\r\n\r\n";
        Assert.Equal(16000, interim103.Length);

        var expectedBody = "{\"manifest\":\"ok-after-16kb-103\",\"assets\":[\"/app.12345.js\"]}";
        var final200Headers = "HTTP/1.1 200 OK\r\n"
            + "X-Header-1: " + new string('b', 420) + "\r\n"
            + "X-Header-2: " + new string('c', 420) + "\r\n"
            + $"Content-Length: {Encoding.UTF8.GetByteCount(expectedBody)}\r\n"
            + "Content-Type: application/json\r\n\r\n";
        var fullPayload = Encoding.ASCII.GetBytes(interim103 + final200Headers + expectedBody);

        // Делим ровно так, чтобы Read #3 переполнил 16 КБ буфер заголовков: 7000 + 7000 + 4000 + остаток.
        using var stream = new ScriptedChunkStream(fullPayload, [7000, 7000, 4000]);
        var res = await DiscordNodes.ReadHttpResponseAsync(
            stream,
            rangeHeader: null,
            maxBytes: 48 * 1024,
            captureBody: true,
            CancellationToken.None);

        Assert.True(res.Ok, res.Detail);
        Assert.StartsWith("HTTP 200,", res.Detail);
        Assert.Equal(expectedBody, res.Body);

        // 2. 101 Switching Protocols не должен пропускаться как промежуточный 1xx.
        var raw101 = Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n"
            + "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK");
        using var stream101 = new ScriptedChunkStream(raw101, [raw101.Length]);
        var res101 = await DiscordNodes.ReadHttpResponseAsync(
            stream101,
            rangeHeader: null,
            maxBytes: 48 * 1024,
            captureBody: true,
            CancellationToken.None);

        Assert.False(res101.Ok);
    }

    private sealed class ScriptedChunkStream(byte[] payload, int[] chunkSizes) : Stream
    {
        private int _offset;
        private int _chunkIndex;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => payload.Length;
        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= payload.Length)
                return 0;

            int desired = _chunkIndex < chunkSizes.Length ? chunkSizes[_chunkIndex++] : payload.Length - _offset;
            int take = Math.Min(Math.Min(count, desired), payload.Length - _offset);
            Buffer.BlockCopy(payload, _offset, buffer, offset, take);
            _offset += take;
            return take;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_offset >= payload.Length)
                return ValueTask.FromResult(0);

            int desired = _chunkIndex < chunkSizes.Length ? chunkSizes[_chunkIndex++] : payload.Length - _offset;
            int take = Math.Min(Math.Min(buffer.Length, desired), payload.Length - _offset);
            payload.AsSpan(_offset, take).CopyTo(buffer.Span);
            _offset += take;
            return ValueTask.FromResult(take);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class MockCheckService : SupervisedService
    {
        public Func<ServiceCheck>? NextCheck { get; set; }
        public override string Name => "mock-svc";
        public override IReadOnlyList<string> EngineProcessNames => [];
        public override string? ValidatePrerequisites() => null;

        protected override ProcessStartInfo BuildStartInfo()
        {
            // На Windows ждём через ping.exe, на Unix — через нативный /bin/sleep.
            if (!OperatingSystem.IsWindows())
            {
                var unix = new ProcessStartInfo("/bin/sleep")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                unix.ArgumentList.Add("60");
                return unix;
            }

            var psi = new ProcessStartInfo("ping.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("60");
            psi.ArgumentList.Add("127.0.0.1");
            return psi;
        }

        public override Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken) =>
            Task.FromResult(NextCheck?.Invoke() ?? ServiceCheck.Healthy);
    }
}

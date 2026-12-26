using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using NetZapret.Core.Connections;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Core.Themes;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Регрессионные проверки на ошибки, найденные при аудите и оптимизации 02.12.
/// </summary>
public sealed class OptimizationFixesTests
{
    [Fact]
    public void RollingLog_counts_utf8_bytes_for_cyrillic_and_rotates()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-test-rolling-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var path = Path.Combine(dir, "app.log");
            // Одна строка из 30 кириллических букв — 60 байт UTF-8 (+ CRLF = 62 Б),
            // но всего 30 знаков UTF-16. При пределе 80 байт ротация обязана сработать на 3-й строке.
            using (var log = new RollingLog(path, maxBytes: 80, generations: 1))
            {
                var cyrillic = new string('а', 30);
                log.AppendLine(cyrillic);
                log.AppendLine(cyrillic);
                log.AppendLine(cyrillic);
            }

            Assert.True(File.Exists(path + ".1"), "Лог обязан сменить поколение по байтам UTF-8, а не по числу знаков.");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LogSecrets_masks_uuid_and_leaves_plain_dashed_text_intact()
    {
        var plain = "sing-box: win-x64 route-check ok — no secrets";
        Assert.Equal(plain, LogSecrets.Scrub(plain));

        var withUuid = "outbound id=12345678-9abc-def0-1234-56789abcdef0 ready";
        var scrubbed = LogSecrets.Scrub(withUuid);
        Assert.DoesNotContain("12345678-9abc-def0-1234-56789abcdef0", scrubbed, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("outbound id=", scrubbed);
        Assert.Contains("ready", scrubbed);
    }

    [Fact]
    public void UserRulesFile_escapes_newlines_on_roundtrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-test-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var path = Path.Combine(dir, "rules.user.yaml");
            var file = UserRulesFile.Load(path);
            file.Set(MatchKind.Domain, "*.example.com", RoutingMode.Desync, recipe: "line1\nline2\r\nline3");
            file.Save();

            var reloaded = UserRulesFile.Load(path);
            Assert.Single(reloaded.Entries);
            Assert.Equal("line1\nline2\r\nline3", reloaded.Entries[0].Recipe);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UserRulesFile_does_not_set_aside_locked_file_on_io_error()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-test-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var path = Path.Combine(dir, "rules.user.yaml");
            File.WriteAllText(path, "rules:\n  - match: domain\n    value: \"*.example.com\"\n    mode: direct\n", Encoding.UTF8);

            // Эксклюзивная блокировка имитирует гонку записи другим процессом:
            // Load обязан пробросить исключение, а не переименовать живой файл в .broken.
            using (var locker = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<RuleConfigurationException>(() => UserRulesFile.Load(path));
            }

            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + UserRulesFile.BrokenSuffix));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:192.168.1.1", true)]
    [InlineData("::ffff:10.0.0.5", true)]
    [InlineData("::ffff:26.10.20.30", true)]
    [InlineData("::ffff:1.1.1.1", false)]
    [InlineData("0.0.0.0", true)]
    [InlineData("0.1.2.3", true)]
    [InlineData("240.0.0.1", true)]
    [InlineData("255.255.255.254", true)]
    [InlineData("::", true)]
    [InlineData("::ffff:0.0.0.0", true)]
    [InlineData("::ffff:240.0.0.1", true)]
    public void LocalNetworks_unwraps_ipv4_mapped_ipv6(string address, bool expectedLocal)
    {
        Assert.Equal(expectedLocal, LocalNetworks.IsLocal(IPAddress.Parse(address)));
    }

    [Fact]
    public void GlobMatcher_collapses_repeated_stars_without_catastrophic_backtracking()
    {
        var matcher = GlobMatcher.Compile(new string('*', 40) + "a" + new string('*', 40) + "b");
        var sw = Stopwatch.StartNew();

        Assert.False(matcher.IsMatch(new string('a', 60) + "c"));
        Assert.True(matcher.IsMatch("xxxxaxxxxb"));

        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 500, $"Сопоставление заняло слишком много времени: {sw.ElapsedMilliseconds} мс");
    }

    [Fact]
    public void RouteEntry_honors_explicit_IsGroup_for_dotted_list_name()
    {
        var group = new RouteEntry { Name = "chrome.exe.domains", Choice = RouteChoice.Vpn, IsGroup = true };
        var domain = new RouteEntry { Name = "example.com", Choice = RouteChoice.Vpn };

        Assert.True(group.IsGroup);
        Assert.False(domain.IsGroup);
    }

    [Fact]
    public void ThemeLoader_rejects_missing_required_slot_even_with_logo_slots_present()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-test-theme-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(dir, "broken");
        Directory.CreateDirectory(folder);

        try
        {
            // Заданы 13 обязательных слотов (нет "warn") + 3 необязательных слота logo-* = 16 >= 14.
            var colors = new JsonObject();
            foreach (var slot in ThemeSlots.All)
            {
                if (slot != ThemeSlots.Warn)
                    colors[slot] = "#112233";
            }

            foreach (var logo in ThemeSlots.Logo)
                colors[logo] = "#445566";

            var json = new JsonObject
            {
                ["name"] = "Broken",
                ["colors"] = colors,
            };

            File.WriteAllText(Path.Combine(folder, ThemeLoader.FileName), json.ToJsonString(), Encoding.UTF8);

            var load = ThemeLoader.Load("broken", dir);
            Assert.False(load.Ok);
            Assert.Contains(load.Problems, p => p.Contains(ThemeSlots.Warn, StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void VideoFile_handles_huge_64bit_box_size_without_hanging_or_crashing()
    {
        // Заголовок бокса с size = 1 (64-битный размер) и огромным unsigned значением > long.MaxValue.
        var bytes = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), 1);
        Encoding.ASCII.GetBytes("moov", bytes.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(8, 8), ulong.MaxValue - 5);

        using var ms = new MemoryStream(bytes);
        Assert.Null(VideoFile.FrameSize(ms));
    }

    [Fact]
    public void DnsWire_handles_truncated_name_without_throwing()
    {
        // Заголовок ответа (QR=1, 1 вопрос, 0 ответов), но длина первой метки 50 байт при пакете в 14 байт.
        byte[] packet = [0x12, 0x34, 0x81, 0x80, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 50, (byte)'a'];
        var parsed = DnsWire.Parse(packet);

        Assert.NotNull(parsed);
        Assert.Empty(parsed!.Addresses);
    }

    [Fact]
    public void DnsPath_skips_clash_mode_rules_and_matches_domain_regex()
    {
        var dns = JsonNode.Parse("""
            {
              "rules": [
                { "clash_mode": "dns-spare", "server": "spare" },
                { "domain_regex": "^cdn-[0-9]+\\.example\\.org$", "server": "matched" }
              ],
              "final": "default"
            }
            """);

        var (tag1, _) = DnsPath.Match(dns, "cdn-42.example.org");
        var (tag2, _) = DnsPath.Match(dns, "other.example.org");

        Assert.Equal("matched", tag1);
        Assert.Equal("default", tag2);
    }

    [Fact]
    public void ProxyUriParser_handles_slash_in_trojan_userinfo()
    {
        // Пароль содержит '/', но без '?' и '#' — старый код с IndexOf('/') резал его раньше '@'.
        var ok = ProxyUriParser.TryParse("trojan://pass/with/slash@example.com:443?sni=example.com#Node", out var server, out var error);

        Assert.True(ok, error);
        Assert.NotNull(server);
        Assert.Equal("pass/with/slash", server!.Credential);
        Assert.Equal("example.com", server.Host);
        Assert.Equal((ushort)443, server.Port);
    }

    [Fact]
    public void SubscriptionParser_ignores_out_of_range_expire_timestamp_and_short_bad_lines()
    {
        var info = SubscriptionParser.BuildInfo(
            servers: [],
            errors: [],
            userInfo: "upload=0; download=0; total=100; expire=9999999999999999",
            title: null,
            updateInterval: null);

        Assert.Null(info.ExpiresAt);

        var (servers, errors) = SubscriptionParser.ParseBody("vless://\nbad://x");
        Assert.Empty(servers);
        Assert.Equal(2, errors.Count);
    }

    [Fact]
    public void AmneziaKey_rejects_empty_payload_cleanly()
    {
        Assert.False(AmneziaKey.TryParse("vpn://", null, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void MihomoConfigParser_does_not_stack_overflow_on_cyclic_anchor()
    {
        const string yaml = """
            proxies:
              - &self
                <<: *self
                name: Loop
                type: vless
                server: example.com
                port: 443
                uuid: 12345678-1234-1234-1234-1234567890ab
            """;

        var (servers, errors) = MihomoConfigParser.Parse(yaml);
        Assert.True(servers.Count + errors.Count >= 1);
    }

    [Fact]
    public void SubscriptionClient_Unwrap_preserves_ampersand_query_parameters()
    {
        var wrapped = new Uri("happ://add/https://panel.example.com/sub?token=abc&format=singbox");
        var unwrapped = SubscriptionClient.Unwrap(wrapped);

        Assert.Equal("https://panel.example.com/sub?token=abc&format=singbox", unwrapped.AbsoluteUri);
    }

    [Fact]
    public void IpCidrRange_matches_ipv4_mapped_ipv6_addresses()
    {
        var range = IpCidrRange.Parse("10.20.0.0/16");
        var mapped = IPAddress.Parse("10.20.30.40").MapToIPv6();

        Assert.True(range.Contains(mapped));
        Assert.False(range.Contains(IPAddress.Parse("10.21.30.40").MapToIPv6()));
    }

    [Fact]
    public void ThemeWriter_blocks_case_insensitive_shipped_delete_and_reserved_slugs()
    {
        Assert.Throws<InvalidOperationException>(() => ThemeWriter.Delete("Dark", Path.GetTempPath(), recycle: false));
        Assert.Equal("theme", ThemeWriter.Slug("CON"));
        Assert.Equal("theme", ThemeWriter.Slug("nul"));
        Assert.Equal("theme", ThemeWriter.Slug("COM1"));
    }

    [Fact]
    public void ModsState_Load_survives_null_collections_and_case_duplicate_keys()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"nz-mods-state-{Guid.NewGuid():N}.json");

        try
        {
            File.WriteAllText(temp, """
                {
                  "enabled": null,
                  "trustedHashes": { "Demo": "aaa", "demo": "bbb" },
                  "catalogOrigin": null,
                  "pendingDeletes": null,
                  "pendingInstalls": null
                }
                """);

            var state = ModsState.Load(temp);
            Assert.Empty(state.Enabled);
            Assert.Equal("bbb", state.TrustedHashes["demo"]);
            Assert.Empty(state.PendingDeletes);
            Assert.Empty(state.PendingInstalls);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    [Fact]
    public void PortHopping_and_ProxyUriParser_handle_slash_in_password_and_do_not_leak_secrets()
    {
        var (link, ports) = PortHopping.FromAddress("user:sec/ret@example.com:443,20000-20010/?sni=example.com#Hy");
        Assert.Equal("user:sec/ret@example.com:443/?sni=example.com#Hy", link);
        Assert.Equal("443:443,20000:20010", ports);

        // Ошибка в адресе не должна включать в текст исключения пароль/учётку.
        var ok = ProxyUriParser.TryParse("socks5://user:TopSecretPass", out _, out var err);
        Assert.False(ok);
        Assert.DoesNotContain("TopSecretPass", err ?? string.Empty);

        // SIP002 с %-кодированием base64 (%3D) обязан разбираться.
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:MyPass"))
            .Replace("=", "%3D", StringComparison.Ordinal);
        var ssOk = ProxyUriParser.TryParse($"ss://{b64}@example.com:8388#SS", out var ss, out var ssErr);
        Assert.True(ssOk, ssErr);
        Assert.Equal("aes-256-gcm", ss!.Method);
        Assert.Equal("MyPass", ss.Credential);
    }

    [Fact]
    public void HostsEditor_PruneBackups_preserves_original_when_same_second_suffix_exists()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nz-hosts-prune-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        try
        {
            var hosts = Path.Combine(dir, "hosts");
            File.WriteAllText(hosts, "127.0.0.1 localhost\n");

            var original = hosts + ".netzapret-20261203-010000.bak";
            var second = hosts + ".netzapret-20261203-010000-2.bak";
            var third = hosts + ".netzapret-20261203-010001.bak";
            var fourth = hosts + ".netzapret-20261203-010002.bak";
            var fifth = hosts + ".netzapret-20261203-010003.bak";

            File.WriteAllText(original, "orig");
            File.WriteAllText(second, "2nd");
            File.WriteAllText(third, "3rd");
            File.WriteAllText(fourth, "4th");
            File.WriteAllText(fifth, "5th");

            HostsEditor.PruneBackups(hosts);

            Assert.True(File.Exists(original), "Исходная копия .bak должна сохраняться, а не удаляться в пользу -2.bak.");
            Assert.False(File.Exists(second));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SynSections_PortsInclude_handles_wildcard_and_SubscriptionHosts_unwraps_happ()
    {
        Assert.True(NetZapret.Zapret.SynSections.PortsInclude("*", 443));
        Assert.True(NetZapret.Zapret.SynSections.PortsInclude("80,*", 8443));

        var hosts = SubscriptionHosts.From(["happ://add/https://panel.example.org/sub/token123"]);
        Assert.Contains("panel.example.org", hosts);
    }

    [Fact]
    public void XhttpSettings_and_Mihomo_handle_edge_values_safely()
    {
        var node = XhttpSettings.FromXrayText("""{"scMaxEachPostBytes": 1.5, "xPaddingBytes": {"from": 10, "to": 20}}""");
        Assert.NotNull(node);

        const string wgNoIp = """
            proxies:
              - name: wg-broken
                type: wireguard
                server: 1.2.3.4
                port: 51820
                private-key: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
                public-key: BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
            """;

        var (servers, errors) = MihomoConfigParser.Parse(wgNoIp);
        Assert.Empty(servers);
        Assert.NotEmpty(errors);
    }

    [Fact]
    public async Task ServerHealthCache_supports_concurrent_set_and_find()
    {
        var cache = ServerHealthCache.Load(Path.Combine(Path.GetTempPath(), $"nz-shc-{Guid.NewGuid():N}.json"));

        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 300; i++)
            {
                cache.Set(new ServerHealth
                {
                    Tag = $"srv-{i % 20}",
                    Success = i % 2 == 0,
                    LatencyMs = 42,
                    CheckedAt = DateTimeOffset.UtcNow,
                }, () => true);
            }
        });

        var reader = Task.Run(() =>
        {
            for (int i = 0; i < 300; i++)
            {
                _ = cache.Find($"srv-{i % 20}");
                _ = cache.Dead(2);
                _ = cache.Count;
            }
        });

        await Task.WhenAll(writer, reader);
        Assert.True(cache.Count > 0);
    }

    [Fact]
    public async Task RollingLog_and_SharedLogWriter_tolerate_concurrent_writes_and_dispose()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nz-log-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var rollingPath = Path.Combine(dir, "rolling.log");
            var rolling = new RollingLog(rollingPath, maxBytes: 128, generations: 1);

            var writers = Enumerable.Range(0, 4).Select(id => Task.Run(() =>
            {
                for (int i = 0; i < 40; i++)
                    rolling.AppendLine($"writer-{id}-line-{i}");
            })).ToArray();

            await Task.Delay(5);
            rolling.Dispose();
            await Task.WhenAll(writers);

            var sharedPath = Path.Combine(dir, "shared.log");
            var shared = SharedLogWriter.TryOpen(sharedPath);
            Assert.NotNull(shared);

            var sharedWriters = Enumerable.Range(0, 4).Select(id => Task.Run(() =>
            {
                for (int i = 0; i < 15; i++)
                    shared!.WriteLine($"shared-{id}-{i}");
            })).ToArray();

            await Task.Delay(5);
            shared!.Dispose();
            await Task.WhenAll(sharedWriters);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task EngineGate_cancels_waiting_starts_outside_lock_without_deadlock()
    {
        var gate = new EngineGate();
        using var first = await gate.StartAsync(CancellationToken.None);

        var callbackHit = false;
        using var reg = first.Token.Register(() =>
        {
            // Обратный вызов отмены переходит обратно к StopToken через StartAsync,
            // что при вызове Cancel() под замком _sync давало бы взаимную блокировку.
            callbackHit = true;
        });

        var stopTask = gate.StopAsync(CancellationToken.None);
        Assert.True(callbackHit);
        Assert.True(first.Token.IsCancellationRequested);

        first.Dispose();
        using var stopTurn = await stopTask;
    }

    [Fact]
    public async Task EngineLoad_handles_concurrent_sampling()
    {
        var load = new EngineLoad();
        var state = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = DateTimeOffset.Now,
            Services = [new ServiceState { Name = "self", Health = ServiceHealth.Healthy, ProcessId = Environment.ProcessId }],
        };

        var tasks = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 30; i++)
                _ = load.Sample(state);
        })).ToArray();

        await Task.WhenAll(tasks);
    }

    [Fact]
    public void SingBoxConfigCompiler_CompileProbeConfig_pins_resolved_address_for_Wireguard()
    {
        var wg = new ProxyServer
        {
            Protocol = ProxyProtocol.Wireguard,
            Tag = "WG-Test",
            Host = "wg.example.com",
            Port = 51820,
            Credential = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
            PeerPublicKey = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=",
            LocalAddresses = ["10.0.0.2/32"],
        };

        var json = new SingBoxConfigCompiler().CompileProbeConfig(
            wg,
            listenPort: 18080,
            logPath: null,
            resolvedAddress: "203.0.113.42");

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var endpoint = doc.RootElement.GetProperty("endpoints").EnumerateArray().Single();
        var peer = endpoint.GetProperty("peers").EnumerateArray().Single();
        Assert.Equal("203.0.113.42", peer.GetProperty("address").GetString());
    }

    [Fact]
    public void SingBoxConfigCompiler_AssignUniqueTags_reserves_internal_tags_and_handles_identical_records()
    {
        ProxyServer Make(string tag) => new()
        {
            Protocol = ProxyProtocol.Hysteria2,
            Tag = tag,
            Host = "same.example.com",
            Port = 443,
            Credential = "PLACEHOLDER",
            Security = "tls",
            Sni = "same.example.com",
        };

        // Два побайтово одинаковых ProxyServer + серверы с именами внутренних тегов.
        var dup1 = Make("Duplicate");
        var dup2 = Make("Duplicate");
        var reserved1 = Make("auto-latency");
        var reserved2 = Make(SingBoxOptions.DnsPathTag);
        var reserved3 = Make(SingBoxOptions.ProxyExitTag);
        var reservedPool = Make(NetZapret.Core.ServerPools.SelectorTag("p1"));

        var engine = RuleSetLoader.Load("""
            mode: selective
            rules:
              - match: domain
                value: "example.com"
                mode: proxy
            """);
        var result = new SingBoxConfigCompiler().Compile(
            engine.RuleSet,
            [dup1, dup2, reserved1, reserved2, reserved3, reservedPool],
            new SingBoxOptions
            {
                Pools = [new NetZapret.Core.ServerPool("p1", "Pool 1", ["Duplicate"])],
            });

        using var doc = System.Text.Json.JsonDocument.Parse(result.Json);
        var tags = doc.RootElement.GetProperty("outbounds").EnumerateArray()
            .Select(o => o.GetProperty("tag").GetString()!)
            .ToList();

        // Ни одного дубля среди всех тегов outbound'ов.
        Assert.Equal(tags.Count, tags.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains("Duplicate", tags);
        Assert.Contains("Duplicate #2", tags);
        Assert.Contains("auto-latency #2", tags);
        Assert.Contains(SingBoxOptions.DnsPathTag + " #2", tags);
        Assert.Contains(SingBoxOptions.ProxyExitTag + " #2", tags);
        Assert.Contains(NetZapret.Core.ServerPools.SelectorTag("p1") + " #2", tags);
    }

    [Fact]
    public void SingBoxConfigCompiler_BuildRule_routes_complex_wildcard_globs_to_domain_regex()
    {
        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Hysteria2,
            Tag = "NL",
            Host = "nl.example.com",
            Port = 443,
            Credential = "PLACEHOLDER",
            Security = "tls",
            Sni = "nl.example.com",
        };

        var yaml = """
            mode: selective
            rules:
              - match: domain
                value: "*.plain.example.com"
                mode: proxy
              - match: domain
                value: "*.mixed*.example.com"
                mode: proxy
              - match: domain
                value: "cdn-?.example.com"
                mode: proxy
            """;

        var engine = RuleSetLoader.Load(yaml);
        var result = new SingBoxConfigCompiler().Compile(engine.RuleSet, [server], new SingBoxOptions());

        using var doc = System.Text.Json.JsonDocument.Parse(result.Json);
        var rules = doc.RootElement.GetProperty("route").GetProperty("rules").EnumerateArray().ToList();

        Assert.Contains(rules, r =>
            r.TryGetProperty("domain_suffix", out var suffixes)
            && suffixes.EnumerateArray().Any(s => s.GetString() == "plain.example.com"));

        Assert.DoesNotContain(rules, r =>
            r.TryGetProperty("domain_suffix", out var suffixes)
            && suffixes.EnumerateArray().Any(s => s.GetString()!.Contains('*')));

        Assert.Contains(rules, r =>
            r.TryGetProperty("domain_regex", out var regexes)
            && regexes.EnumerateArray().Any(s => s.GetString()!.Contains(@"mixed.*\.example\.com", StringComparison.Ordinal)));

        Assert.Contains(rules, r =>
            r.TryGetProperty("domain_regex", out var regexes)
            && regexes.EnumerateArray().Any(s => s.GetString() == @"(?i)^cdn-.\.example\.com$"));
    }

    [Fact]
    public void RuleEngine_CompiledCidrSet_and_HostList_suffix_lookup_match_edge_cases()
    {
        var ipRule = new RoutingRule
        {
            Match = MatchKind.IpSet,
            Value = "custom-ips.txt",
            Mode = RoutingMode.Proxy,
        };
        ipRule.LoadIpSet(["198.51.100.0/24", "198.51.101.0/24", "203.0.113.42/32", "255.255.255.255/32", "2001:db8::/48"]);

        var hostRule = new RoutingRule
        {
            Match = MatchKind.HostList,
            Value = "custom-hosts.txt",
            Mode = RoutingMode.Desync,
        };
        hostRule.LoadHostList(["example.com", "sub.domain.org"]);

        var engine = RuleEngine.Build([hostRule, ipRule], RoutingMode.Direct);

        static NetZapret.Core.Connections.ConnectionEvent Make(string? host = null, string? ip = null) => new()
        {
            Timestamp = DateTimeOffset.UtcNow,
            Protocol = NetZapret.Core.Connections.ProtocolKind.Tcp,
            Hostname = host,
            RemoteAddress = ip is null ? null : IPAddress.Parse(ip),
            RemotePort = 443,
        };

        // Смежные IPv4-диапазоны слиты и находятся двоичным поиском, включая ::ffff: и граничный /32.
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Make(ip: "198.51.100.1")).Mode);
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Make(ip: "198.51.101.254")).Mode);
        Assert.Equal(RoutingMode.Direct, engine.Evaluate(Make(ip: "198.51.102.1")).Mode);
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Make(ip: "::ffff:198.51.101.5")).Mode);
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Make(ip: "203.0.113.42")).Mode);
        Assert.True(ipRule.Matches(Make(ip: "255.255.255.255"), out _));
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Make(ip: "2001:db8::1")).Mode);
        Assert.Equal(RoutingMode.Direct, engine.Evaluate(Make(ip: "2001:db9::1")).Mode);

        // Предвычисленные суффиксы домена находят точные и вложенные поддомены, не цепляя чужие.
        Assert.Equal(RoutingMode.Desync, engine.Evaluate(Make(host: "a.b.example.com")).Mode);
        Assert.Equal(RoutingMode.Desync, engine.Evaluate(Make(host: "example.com")).Mode);
        Assert.Equal(RoutingMode.Direct, engine.Evaluate(Make(host: "notexample.com")).Mode);
        Assert.Equal(RoutingMode.Desync, engine.Evaluate(Make(host: "edge.sub.domain.org")).Mode);
    }

    [Theory]
    [InlineData(OperatingMode.ProxyStrict, TunnelScope.Everything)]
    [InlineData(OperatingMode.ProxyAll, TunnelScope.Everything)]
    [InlineData(OperatingMode.Selective, TunnelScope.ProxyOnly)]
    public void SingBoxConfigCompiler_DirectBypassDomains_bypasses_fakeip_and_routes_direct_in_all_modes(
        OperatingMode mode, TunnelScope scope)
    {
        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Hysteria2,
            Tag = "NL",
            Host = "nl.example.com",
            Port = 443,
            Credential = "PLACEHOLDER",
            Security = "tls",
            Sni = "nl.example.com",
        };

        var yaml = $"""
            mode: {(mode == OperatingMode.ProxyStrict ? "proxy_strict" : mode == OperatingMode.ProxyAll ? "proxy_all" : "selective")}
            rules:
              - match: domain
                value: "*.relay.example.com"
                mode: proxy
              - match: domain
                value: "relay.example.com"
                mode: proxy
            """;

        var engine = RuleSetLoader.Load(yaml);
        var result = new SingBoxConfigCompiler().Compile(
            engine.RuleSet,
            [server],
            new SingBoxOptions
            {
                Scope = scope,
                DirectBypassDomains = ["Relay.Example.Com."],
            });

        using var doc = System.Text.Json.JsonDocument.Parse(result.Json);
        var dnsRules = doc.RootElement.GetProperty("dns").GetProperty("rules").EnumerateArray().ToList();
        int bypassDnsIdx = dnsRules.FindIndex(r =>
            r.TryGetProperty("domain", out var d)
            && d.EnumerateArray().Any(x => x.GetString() == "relay.example.com")
            && r.TryGetProperty("server", out var s)
            && s.GetString() != "fake");
        int firstFakeIdx = dnsRules.FindIndex(r =>
            r.TryGetProperty("server", out var s) && s.GetString() == "fake");

        Assert.True(bypassDnsIdx >= 0, "DNS-правило для DirectBypassDomains обязано присутствовать.");
        if (firstFakeIdx >= 0)
            Assert.True(bypassDnsIdx < firstFakeIdx, "DirectBypassDomains обязаны разрешаться ДО любого fakeip-правила.");

        var routeRules = doc.RootElement.GetProperty("route").GetProperty("rules").EnumerateArray().ToList();
        int bypassRouteIdx = routeRules.FindIndex(r =>
            r.TryGetProperty("domain", out var d)
            && d.EnumerateArray().Any(x => x.GetString() == "relay.example.com")
            && r.TryGetProperty("outbound", out var o)
            && o.GetString() == "direct");
        int hijackDnsIdx = routeRules.FindIndex(r =>
            r.TryGetProperty("action", out var a) && a.GetString() == "hijack-dns");

        Assert.True(bypassRouteIdx >= 0, "Маршрутное правило direct для DirectBypassDomains обязано присутствовать.");
        Assert.True(bypassRouteIdx < hijackDnsIdx, "DirectBypassDomains обязаны стоять до пользовательских правил и ProxyStrict.");
    }

    [Fact]
    public void LogSecrets_Scrub_masks_socks_http_creds_private_keys_bearer_and_cli_flags()
    {
        var samples = new[]
        {
            ("dial socks5h://alice:s3cr3tpass@proxy.example.com:1080", "s3cr3tpass"),
            ("dial socks4a://bobpass@proxy.example.com:1080", "bobpass"),
            ("GET https://user1:topsecret@panel.example.com/sub", "topsecret"),
            ("config server_priv_key=SUPER_PRIV_KEY_VALUE ok", "SUPER_PRIV_KEY_VALUE"),
            ("header api_key: MY_API_SECRET_999", "MY_API_SECRET_999"),
            ("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig", "eyJhbGciOiJIUzI1NiJ9"),
            ("run client.exe --password PASS_VALUE_42 --token TOK_VALUE_77", "PASS_VALUE_42"),
            ("run client.exe --password PASS_VALUE_42 --token TOK_VALUE_77", "TOK_VALUE_77"),
        };

        foreach (var (line, secret) in samples)
        {
            var scrubbed = LogSecrets.Scrub(line);
            Assert.DoesNotContain(secret, scrubbed, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SupportReport_deduplicates_colliding_mod_log_entry_names()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-test-report-dup-" + Guid.NewGuid().ToString("N"));
        var runtime = Path.Combine(dir, "runtime");
        var reports = Path.Combine(dir, "reports");
        Directory.CreateDirectory(runtime);

        try
        {
            // Два файла дают одинаковое имя в архиве: mods/mod-foo.1.log.
            File.WriteAllText(Path.Combine(runtime, "mod-foo.log"), "current\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(runtime, "mod-foo.log.1"), "rotated\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(runtime, "mod-foo.1.log"), "second\n", Encoding.UTF8);

            var result = SupportReport.Create("1.6.2-test", directory: reports, root: dir, machine: false);

            Assert.True(File.Exists(result.Path));
            Assert.Equal(result.Files.Count, result.Files.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Contains("mods/mod-foo.log", result.Files);
            Assert.Contains("mods/mod-foo.1.log", result.Files);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OwnCatalog_Load_exposes_SnapshotStart_and_SnapshotDate_in_single_pass()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-test-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var mainPath = Path.Combine(dir, "catalog.yaml");
            var snapPath = Path.Combine(dir, OwnCatalog.SnapshotFile);

            File.WriteAllText(mainPath, """
                services:
                  - name: Handcrafted
                    names: [example.com]
                    resolve: honest
                """, Encoding.UTF8);

            File.WriteAllText(snapPath, """
                # Снят 02.12.2026
                services:
                  - name: FromSnapshot
                    names: [snap.example.org]
                    addresses: [203.0.113.5]
                """, Encoding.UTF8);

            var loaded = OwnCatalog.Load(mainPath);
            Assert.Equal(2, loaded.Services.Count);
            Assert.Equal(1, loaded.SnapshotStart);
            Assert.Equal("02.12.2026", loaded.SnapshotDate);
            Assert.Equal("Handcrafted", loaded.Services[0].Name);
            Assert.Equal("FromSnapshot", loaded.Services[1].Name);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OwnLists_rejects_traversal_and_escape_paths()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-test-own-escape-" + Guid.NewGuid().ToString("N"));
        var lists = Path.Combine(dir, "config", "lists");
        var own = Path.Combine(lists, "own");
        Directory.CreateDirectory(own);

        try
        {
            var victim = Path.Combine(lists, "victim.txt");
            File.WriteAllText(victim, "secret.example\n", Encoding.UTF8);

            Assert.False(OwnLists.IsOwn("config/lists/own/../victim.txt"));
            Assert.False(OwnLists.IsOwn("config/lists/own/./ok.txt"));
            Assert.False(OwnLists.IsOwn("config/lists/own//ok.txt"));
            Assert.False(OwnLists.IsOwn("config/lists/own/C:evil.txt"));
            Assert.True(OwnLists.IsOwn("config/lists/own/good.txt"));

            Assert.Empty(OwnLists.Names("config/lists/own/../victim.txt", dir));
            OwnLists.Delete("config/lists/own/../victim.txt", dir);
            Assert.True(File.Exists(victim), "Delete не должен выходить за пределы config/lists/own/.");

            Assert.Throws<ArgumentException>(() => OwnLists.Create("../victim", ["a.example"], dir));
            Assert.False(OwnLists.Exists("../victim", dir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SupervisorState_rejects_recycled_pid_older_than_current_process()
    {
        var stale = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2020, 1, 1, 0, 5, 0, TimeSpan.Zero),
            Services = [],
        };

        Assert.False(stale.IsSupervisorAlive());
    }

    [Fact]
    public void WatchEntry_handles_missing_colon_and_ConnectionEvent_caches_executable_name()
    {
        var entry = new WatchEntry(
            DateTimeOffset.UtcNow, WatchRoute.Direct, "TCP", "app.exe", "example.com", "1.2.3.4", "напрямую", false);
        Assert.Equal("example.com", entry.Host);
        Assert.Equal("1.2.3.4", entry.Ip);

        var ev = new ConnectionEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            Protocol = ProtocolKind.Tcp,
            RemoteAddress = IPAddress.Parse("1.2.3.4"),
            RemotePort = 443,
            ExecutablePath = @"C:\Program Files\Demo\demo.exe",
        };
        Assert.Equal("demo.exe", ev.ExecutableName);
        Assert.Same(ev.ExecutableName, ev.ExecutableName);
    }

    [Fact]
    public void SharedLogWriter_bulk_writes_and_SupportReport_disambiguates_same_second_zip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-test-f1-" + Guid.NewGuid().ToString("N"));
        var reports = Path.Combine(dir, "reports");
        Directory.CreateDirectory(dir);

        try
        {
            var logPath = Path.Combine(dir, "shared.log");
            using (var writer = SharedLogWriter.TryOpen(logPath))
            {
                Assert.NotNull(writer);
                writer!.Write("abcDEFghi".ToCharArray(), 3, 3);
                writer.Write("123".AsSpan());
                writer.WriteLine();
            }

            var content = File.ReadAllText(logPath, Encoding.UTF8);
            Assert.Contains("DEF123", content, StringComparison.Ordinal);

            var stamp = new DateTime(2026, 12, 3, 11, 30, 0);
            var first = SupportReport.Create("1.7.0-test", directory: reports, root: dir, now: stamp, machine: false);
            var second = SupportReport.Create("1.7.0-test", directory: reports, root: dir, now: stamp, machine: false);

            Assert.NotEqual(first.Path, second.Path);
            Assert.True(File.Exists(first.Path));
            Assert.True(File.Exists(second.Path));
            Assert.EndsWith("-2.zip", second.Path, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SingBoxConfigCompiler_ProxyAll_keeps_distinct_exit_rules_and_exact_domain()
    {
        var serverA = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = "DE",
            Host = "198.51.100.1",
            Port = 443,
            Credential = "11111111-1111-1111-1111-111111111111",
            Security = "tls",
        };
        var serverB = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = "US",
            Host = "198.51.100.2",
            Port = 443,
            Credential = "22222222-2222-2222-2222-222222222222",
            Security = "tls",
        };

        var exact = new RoutingRule { Match = MatchKind.Domain, Value = "exact.ru", Mode = RoutingMode.Proxy, Source = RuleSource.User, Ordinal = 1 };
        var customExitIp = new RoutingRule { Match = MatchKind.Ip, Value = "203.0.113.10/32", Mode = RoutingMode.Proxy, Server = "US", Source = RuleSource.User, Ordinal = 2 };
        var directRu = new RoutingRule { Match = MatchKind.Domain, Value = "*.ru", Mode = RoutingMode.Direct, Source = RuleSource.Fallback, Ordinal = 3 };
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.ProxyAll,
            DefaultMode = RoutingMode.Proxy,
            Rules = [exact, customExitIp, directRu],
        };

        var compiled = new SingBoxConfigCompiler().Compile(ruleSet, [serverA, serverB], new SingBoxOptions());
        var root = JsonNode.Parse(compiled.Json)!;
        var routeRules = root["route"]!["rules"]!.AsArray().OfType<JsonObject>().ToList();

        // Точное имя над «*.ru → direct» остаётся domain, не расширяясь до domain_suffix.
        Assert.Contains(routeRules, r => r["domain"] is JsonArray a && a.Any(x => (string?)x == "exact.ru"));
        Assert.DoesNotContain(routeRules, r => r["domain_suffix"] is JsonArray a && a.Any(x => (string?)x == "exact.ru"));

        // Правило с отдельным сервером «US» сохраняется даже по IP.
        Assert.Contains(routeRules, r =>
            (string?)r["outbound"] == "US"
            && r["ip_cidr"] is JsonArray a && a.Any(x => (string?)x == "203.0.113.10/32"));
    }

    [Fact]
    public void Zapret_SynSections_GameFilter_TunnelCapture_and_WinwsCommandLine_edge_cases()
    {
        Assert.True(NetZapret.Zapret.SynSections.PortsInclude("*,~443", 80));
        Assert.False(NetZapret.Zapret.SynSections.PortsInclude("*,~443", 443));
        Assert.True(NetZapret.Zapret.SynSections.PortsInclude("~80", 443));
        Assert.False(NetZapret.Zapret.SynSections.PortsInclude("~80", 80));

        Assert.True(NetZapret.Zapret.GameFilter.Covers("*"));

        // TunnelCapture дедуплицирует и разворачивает IPv4-mapped IPv6 до лимита.
        var dup = new[]
        {
            IPAddress.Parse("198.51.100.5"),
            IPAddress.Parse("198.51.100.5").MapToIPv6(),
            IPAddress.Parse("198.51.100.6"),
        };
        var args = new List<string> { "--wf-tcp-out=443" };
        NetZapret.Zapret.TunnelCapture.Apply(args, dup);
        Assert.Equal(2, NetZapret.Zapret.TunnelCapture.Applied(args, dup));

        // Маскировка адреса сервера не портит похожие адреса (1.2.3.4 vs 1.2.3.40 и 21.2.3.4).
        var snap = NetZapret.Zapret.WinwsCommandLine.FormatArgsSnapshot(
            "Test",
            ["--wf-raw-filter=(ip.DstAddr=1.2.3.4 or ip.DstAddr=1.2.3.40 or ip.DstAddr=21.2.3.4 ? false : true)"],
            [IPAddress.Parse("1.2.3.4")]);
        Assert.Contains("ip.DstAddr=<server-ip>", snap);
        Assert.Contains("ip.DstAddr=1.2.3.40", snap);
        Assert.Contains("ip.DstAddr=21.2.3.4", snap);
    }

    [Fact]
    public void Subscriptions_Mihomo_Xray_Xhttp_PanelError_and_TunnelStatus_edge_cases()
    {
        const string mihomoBad = """
            proxies:
              - name: NoPort
                type: vless
                server: example.com
                uuid: 12345678-1234-1234-1234-1234567890ab
              - name: HyHop
                type: hysteria2
                server: hy.example.com
                ports: 20000-20010
                password: secret
            """;
        var (mServers, mErrors) = MihomoConfigParser.Parse(mihomoBad);
        Assert.Single(mServers);
        Assert.Equal((ushort)20000, mServers[0].Port);
        Assert.NotEmpty(mErrors);

        const string xrayJson = """
            {
              "outbounds": [
                {
                  "tag": "vm",
                  "protocol": "vmess",
                  "settings": {
                    "vnext": [{
                      "address": "v.example.com",
                      "port": 443,
                      "users": [{ "id": "11111111-1111-1111-1111-111111111111", "alterId": 0, "security": "aes-128-gcm" }]
                    }]
                  },
                  "streamSettings": {
                    "network": "ws",
                    "wsSettings": { "path": "/ws", "headers": { "host": "cdn.example.com" } }
                  }
                }
              ]
            }
            """;
        var (xServers, _) = XrayConfigParser.Parse(xrayJson);
        var vm = Assert.Single(xServers);
        Assert.Equal("aes-128-gcm", vm.Method);
        Assert.Equal("cdn.example.com", vm.HostHeader);

        Assert.Equal("stream-up", XhttpSettings.Mode("  Stream-Up "));
        Assert.Null(XhttpSettings.FromXrayText("""{"xPaddingBytes":"not-a-range"}"""));
        Assert.NotNull(XhttpSettings.FromXrayText("""{"xPaddingBytes":"10-20"}"""));

        Assert.Equal("панель не ответила вовремя", PanelError.Describe(new TaskCanceledException("timeout"), () => true));
        Assert.False(TunnelStatus.IsServiceGroupTag("Auto - Germany"));
        Assert.True(TunnelStatus.IsServiceGroupTag("auto-latency"));
        Assert.True(TunnelStatus.IsServiceGroupTag("pool-ru"));
    }

    [Fact]
    public void EngineRequests_Take_fastpath_skips_missing_file_and_consumes_request_once()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-test-engreq-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "engines.request.json");

        try
        {
            var now = DateTimeOffset.UtcNow;
            Assert.Null(EngineRequests.Take(now, path));

            var asked = EngineRequests.Ask(EngineVerb.Restart, "test-cli", now, path);
            var results = new EngineRequest?[4];
            Parallel.For(0, results.Length, i => results[i] = EngineRequests.Take(now, path));

            var taken = Assert.Single(results, r => r is not null);
            Assert.Equal(asked.Id, taken!.Id);
            Assert.Equal(EngineVerb.Restart, taken.Verb);
            Assert.False(File.Exists(path));
            Assert.Null(EngineRequests.Take(now, path));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class ChunkedReadStream(byte[] data, int maxChunkSize) : Stream
    {
        private int _pos;

        public bool FullyDrained => _pos == data.Length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int take = Math.Min(Math.Min(count, maxChunkSize), data.Length - _pos);
            if (take <= 0)
                return 0;

            Buffer.BlockCopy(data, _pos, buffer, offset, take);
            _pos += take;
            return take;
        }
    }

    [Fact]
    public async Task ClashApi_ReadTotalsStreamAsync_streams_nested_chunked_reversed_long_and_invalid_payloads()
    {
        // 1. Стандартный порядок + UTF-8 BOM + побайтовое чтение + вложенные одноимённые поля + дочитывание хвоста (keep-alive).
        var payload1 = "\uFEFF" + """
            {
              "downloadTotal": 9876543210,
              "uploadTotal": 1234567890,
              "connections": [
                { "id": "1", "uploadTotal": 111, "downloadTotal": 222 },
                { "id": "2", "uploadTotal": 333, "downloadTotal": 444 }
              ]
            }
            """;
        using (var s1 = new ChunkedReadStream(Encoding.UTF8.GetBytes(payload1), maxChunkSize: 1))
        {
            var res1 = await ClashApi.ReadTotalsStreamAsync(s1, CancellationToken.None);
            Assert.Equal((1234567890L, 9876543210L), res1);
            Assert.True(s1.FullyDrained, "Поток обязан дочитываться до конца ради keep-alive соединения.");
        }

        // 2. Обратный порядок: большой массив connections (в т.ч. строка > 16 КБ, шире стартового буфера 8 КБ) ДО корневых итогов.
        var longString = new string('x', 20_000);
        var payload2 = "{\"connections\":[{\"id\":\"" + longString + "\",\"uploadTotal\":999,\"downloadTotal\":888}],\"uploadTotal\":42,\"downloadTotal\":84}";
        using (var s2 = new ChunkedReadStream(Encoding.UTF8.GetBytes(payload2), maxChunkSize: 137))
        {
            var res2 = await ClashApi.ReadTotalsStreamAsync(s2, CancellationToken.None);
            Assert.Equal((42L, 84L), res2);
        }

        // 3. Некорректные и неполные ответы возвращают null без исключений.
        foreach (var bad in new[]
        {
            "",
            "[]",
            "{\"uploadTotal\": 10}",
            "{\"uploadTotal\": \"str\", \"downloadTotal\": 20}",
            "{\"uploadTotal\": 10, \"downloadTotal\":",
            "{invalid json",
        })
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(bad));
            Assert.Null(await ClashApi.ReadTotalsStreamAsync(ms, CancellationToken.None));
        }
    }
}

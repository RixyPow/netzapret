using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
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
            && regexes.EnumerateArray().Any(s => s.GetString() == @"^cdn-.\.example\.com$"));
    }
}

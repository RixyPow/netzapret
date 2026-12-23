using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Core.Themes;
using NetZapret.Core.Updates;
using NetZapret.Etw;
using NetZapret.Subscriptions;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Регрессионные тесты аудита ядра (Core, Zapret, Subscriptions, Etw).
/// </summary>
public sealed class AuditSwarmCoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nz-audit-core-{Guid.NewGuid():N}");

    public AuditSwarmCoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private string PathIn(params string[] parts) => Path.Combine([_root, .. parts]);

    [Fact]
    public void PartOrder_Inherit_propagates_parent_dns_override()
    {
        // Вложенная часть (discord-updates.txt внутри discord-api.txt, обе в discord.txt)
        // при наследовании от широкого правила обязана сохранять и его персональный dns:.
        var rules = new List<RoutingRule>
        {
            new()
            {
                Match = MatchKind.HostList,
                Value = "config/lists/discord-api.txt",
                Mode = RoutingMode.Proxy,
                Dns = "tunnel",
                Source = RuleSource.User,
                Ordinal = 0,
            },
            new()
            {
                Match = MatchKind.HostList,
                Value = "config/lists/discord.txt",
                Mode = RoutingMode.Desync,
                Recipe = "multisplit",
                Dns = "direct:9.9.9.10",
                Source = RuleSource.User,
                Ordinal = 1,
            },
        };

        var ordered = PartOrder.Apply(rules, RoutingMode.Desync);
        var inherited = Assert.Single(ordered, r =>
            r.Inherited && r.Value.Equals("config/lists/discord-updates.txt", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(RoutingMode.Desync, inherited.Mode);
        Assert.Equal("multisplit", inherited.Recipe);
        Assert.Equal("direct:9.9.9.10", inherited.Dns);
    }

    [Fact]
    public void RulesShare_Compare_and_Describe_detect_server_pool_changes()
    {
        var before = new UserRuleEntry
        {
            Match = MatchKind.Domain,
            Value = "*.example.invalid",
            Mode = RoutingMode.Proxy,
            Server = "pool:eu",
        };
        var after = before with { Server = "pool:us" };

        var diff = RulesShare.Compare([before], [after]);

        Assert.False(diff.Same);
        var change = Assert.Single(diff.Changed);
        var text = RulesShare.Describe(change.Before, change.After);
        Assert.Contains("pool:eu", text);
        Assert.Contains("pool:us", text);
        Assert.DoesNotContain("рецепт пресета", text);

        // Тот же пул в другом регистре изменением не считается.
        Assert.True(RulesShare.Compare([before], [before with { Server = "POOL:EU" }]).Same);
    }

    [Fact]
    public void RouteBundles_Plan_describes_previous_udp_recipe_on_ipset_rules()
    {
        var rulesPath = PathIn("config", "rules.user.yaml");
        var settingsPath = PathIn("config", "netzapret.json");
        Directory.CreateDirectory(PathIn("config"));

        var rules = UserRulesFile.Load(rulesPath);
        rules.Set(MatchKind.IpSet, "config/lists/ipset-discord.txt", RoutingMode.Desync, udpRecipe: "udp-quic");
        rules.Save();

        var settings = AppSettings.Fresh;
        settings.Save(settingsPath);

        var bundle = new RouteBundle
        {
            Routes =
            [
                new SharedRoute
                {
                    Match = MatchKind.IpSet,
                    Value = "config/lists/ipset-discord.txt",
                    Mode = RoutingMode.Desync,
                    UdpRecipe = "game-filter",
                },
            ],
        };

        var plan = RouteBundles.Plan(bundle, UserRulesFile.Load(rulesPath), settings, _root);
        var step = Assert.Single(plan.Steps);

        Assert.Equal(RouteImportAction.Replace, step.Action);
        var summary = step.Describe();
        Assert.Contains("udp-quic", summary);
        Assert.Contains("game-filter", summary);
    }

    [Fact]
    public void UserRulesFile_and_RouteBundles_escape_C0_control_characters_in_YAML()
    {
        var rulesPath = PathIn("rules.user.yaml");
        var file = UserRulesFile.Load(rulesPath);
        file.SetSpecial(
            MatchKind.Domain,
            "*.example.invalid",
            RouteSpecial.RelayPin,
            pin: "source\0with\u0001ctrl\u001b");
        file.Save();

        var reloaded = UserRulesFile.Load(rulesPath);
        Assert.False(File.Exists(rulesPath + UserRulesFile.BrokenSuffix));
        var entry = Assert.Single(reloaded.Entries);
        Assert.Equal("source\0with\u0001ctrl\u001b", entry.Pin);

        // Тот же контроль для экспорта/импорта пакетов маршрутов.
        var bundlePath = PathIn("bundle.yaml");
        var bundle = new RouteBundle
        {
            Folder = "Папка\u0007Тест",
            Routes =
            [
                new SharedRoute
                {
                    Match = MatchKind.Domain,
                    Value = "*.example.invalid",
                    Mode = RoutingMode.Proxy,
                },
            ],
        };
        RouteBundles.Write(bundle, bundlePath);
        var readBack = RouteBundles.Read(bundlePath);
        Assert.Equal("Папка\u0007Тест", readBack.Folder);
    }

    [Theory]
    [InlineData("example.invalid", "example.invalid", true)]
    [InlineData("example.invalid", "EXAMPLE.INVALID", true)]
    [InlineData("example.invalid", "sub.example.invalid", false)]
    [InlineData("*.example.invalid", "example.invalid", true)]
    [InlineData("*.example.invalid", "sub.example.invalid", true)]
    [InlineData("*.example.invalid", "a.b.example.invalid", true)]
    [InlineData("*.example.invalid", ".example.invalid", true)]
    [InlineData("*.example.invalid", "notexample.invalid", false)]
    [InlineData("*.*.example.invalid", "a.b.example.invalid", true)]
    [InlineData("*.*.example.invalid", "example.invalid", false)]
    [InlineData("game?.exe", "game1.exe", true)]
    [InlineData("game?.exe", "game12.exe", false)]
    [InlineData("foo*bar.invalid", "foo123bar.invalid", true)]
    [InlineData("*.", "", true)]
    [InlineData("*.", "abc.", true)]
    public void GlobMatcher_fast_paths_preserve_exact_semantics(string pattern, string input, bool expected)
    {
        var matcher = GlobMatcher.Compile(pattern);
        Assert.Equal(expected, matcher.IsMatch(input));
        Assert.Equal(pattern.Trim(), matcher.ToString());
    }

    [Fact]
    public void ProgramRoutes_Prune_removes_wildcard_and_commented_lines()
    {
        var settingsPath = PathIn("config", "netzapret.json");
        var userRulesPath = PathIn("config", "rules.user.yaml");
        Directory.CreateDirectory(PathIn("config"));

        Assert.True(ProgramRoutes.Add("browser.exe", settingsPath, userRulesPath, _root));
        var domainsFile = PathIn(ProgramRoutes.DomainsPath("browser.exe").Replace('/', Path.DirectorySeparatorChar));
        File.AppendAllText(domainsFile, "*.decided.invalid\r\ncommented.invalid # заметка\r\nkeep.invalid\r\n");

        var userRules = UserRulesFile.Load(userRulesPath);
        userRules.Set(MatchKind.Domain, "*.decided.invalid", RoutingMode.Direct);
        userRules.Set(MatchKind.Domain, "*.commented.invalid", RoutingMode.Direct);
        userRules.Save();

        var basePath = PathIn("config", "rules.yaml");
        File.WriteAllText(basePath, "mode: selective\ndefault:\n  mode: desync\nrules: []\n");

        var engine = RuleSetLoader.LoadLayered(basePath, userRulesPath, OperatingMode.Selective);
        var removed = ProgramRoutes.Prune(engine, settingsPath, _root);

        Assert.Equal(2, removed.Count);
        var remaining = ProgramRoutes.Entries(ProgramRoutes.DomainsPath("browser.exe"), _root);
        Assert.Equal(["keep.invalid"], remaining);
    }

    [Fact]
    public void RouteShadowing_FixOrder_matches_user_rules_with_backslashes()
    {
        var rulesPath = PathIn("rules.user.yaml");
        var widePath = OwnLists.PathFor("wide").Replace('/', '\\');
        var narrowPath = OwnLists.PathFor("narrow").Replace('/', '\\');

        File.WriteAllText(rulesPath, $"""
            rules:
              - match: hostlist
                value: "{widePath.Replace("\\", "\\\\")}"
                mode: proxy
              - match: hostlist
                value: "{narrowPath.Replace("\\", "\\\\")}"
                mode: direct
            """);

        var file = UserRulesFile.Load(rulesPath);
        var wideRule = new RoutingRule
        {
            Match = MatchKind.HostList,
            Value = OwnLists.PathFor("wide"),
            Mode = RoutingMode.Proxy,
            Ordinal = 0,
            Source = RuleSource.User,
        };
        wideRule.LoadHostList(["example.invalid"]);

        var narrowRule = new RoutingRule
        {
            Match = MatchKind.HostList,
            Value = OwnLists.PathFor("narrow"),
            Mode = RoutingMode.Direct,
            Ordinal = 1,
            Source = RuleSource.User,
        };
        narrowRule.LoadHostList(["sub.example.invalid"]);

        var ruleSet = new RuleSet
        {
            DefaultMode = RoutingMode.Direct,
            Rules = [wideRule, narrowRule],
        };

        var fix = RouteShadowing.FixOrder(file, ruleSet);

        Assert.True(fix.MovedCount > 0);
        Assert.Empty(fix.RemainingConflicts);
        Assert.Equal(narrowPath, file.Entries[0].Value);
        Assert.Equal(widePath, file.Entries[1].Value);
    }

    [Fact]
    public void WatchContext_compiled_cidr_lookup_and_multicast_handle_mapped_and_large_sets()
    {
        var routes = Enumerable.Range(0, 200).Select(i => $"198.51.{i}.0/24").Append("2001:db8::/32").ToList();
        var excluded = new[] { "198.51.10.0/24", "2001:db8:dead::/48" };
        var ctx = new WatchContext(
            fakeRanges: ["198.18.0.0/15", "fc00::/18"],
            servers: [IPAddress.Parse("203.0.113.5")],
            tunRoutes: routes,
            tunExcluded: excluded);

        Assert.True(ctx.IsFake(IPAddress.Parse("198.18.0.12")));
        Assert.True(ctx.IsFake(IPAddress.Parse("::ffff:198.19.1.5")));
        Assert.True(ctx.IsFake(IPAddress.Parse("fc00::1")));
        Assert.False(ctx.IsFake(IPAddress.Parse("203.0.113.5")));

        Assert.False(ctx.BypassesTun(IPAddress.Parse("198.51.5.42")));
        Assert.False(ctx.BypassesTun(IPAddress.Parse("::ffff:198.51.5.42")));
        Assert.True(ctx.BypassesTun(IPAddress.Parse("198.51.10.42")));
        Assert.True(ctx.BypassesTun(IPAddress.Parse("198.51.250.1")));
        Assert.False(ctx.BypassesTun(IPAddress.Parse("2001:db8::1")));
        Assert.True(ctx.BypassesTun(IPAddress.Parse("2001:db8:dead::1")));

        Assert.True(WatchContext.IsMulticast(IPAddress.Parse("224.0.0.251")));
        Assert.True(WatchContext.IsMulticast(IPAddress.Parse("::ffff:239.255.255.250")));
        Assert.True(WatchContext.IsMulticast(IPAddress.Broadcast));
        Assert.True(WatchContext.IsMulticast(IPAddress.Parse("ff02::1")));
        Assert.False(WatchContext.IsMulticast(IPAddress.Parse("1.1.1.1")));
    }

    [Fact]
    public void DiscordVoiceLearn_and_GameServerLearn_ignore_off_proxy_rules()
    {
        UserRuleEntry[] rules =
        [
            new()
            {
                Match = MatchKind.IpSet,
                Value = DiscordVoiceLearn.ListPath,
                Mode = RoutingMode.Proxy,
                Off = true,
                Enabled = true,
            },
            new()
            {
                Match = MatchKind.IpSet,
                Value = GameServerLearn.ArcRaidersList,
                Mode = RoutingMode.Proxy,
                Off = true,
                Enabled = true,
            },
        ];

        Assert.False(DiscordVoiceLearn.RoutedToVpn(rules));
        Assert.False(GameServerLearn.RoutedToVpn(rules, GameServerLearn.ArcRaidersList));
    }

    [Theory]
    [InlineData("198.18.0.1", false)]
    [InlineData("198.19.255.254", false)]
    [InlineData("198.20.0.1", true)]
    [InlineData("198.17.255.254", true)]
    public void RobloxServerLearn_IsPublic_rejects_FakeIp_range(string ip, bool expected) =>
        Assert.Equal(expected, RobloxServerLearn.IsPublic(IPAddress.Parse(ip)));

    [Fact]
    public void AppSettings_TryLoad_survives_explicit_null_collections_and_pool_servers()
    {
        var path = PathIn("netzapret.json");
        File.WriteAllText(path, """
            {
              "OnboardingDone": true,
              "PresetName": "Universal V14 Lite",
              "ProgramRoutes": null,
              "RouteFolders": null,
              "RouteOrder": null,
              "MadeFolders": null,
              "FolderLabels": null,
              "Pools": [
                { "Id": "abcd1234", "Name": "Test", "Servers": null }
              ]
            }
            """);

        var loaded = AppSettings.TryLoad(path, out var result);

        Assert.Equal(AppSettings.ReadResult.Read, result);
        Assert.True(loaded.OnboardingDone);
        Assert.NotNull(loaded.ProgramRoutes);
        Assert.NotNull(loaded.RouteFolders);
        Assert.NotNull(loaded.RouteOrder);
        Assert.NotNull(loaded.MadeFolders);
        Assert.NotNull(loaded.FolderLabels);
        var pool = Assert.Single(loaded.Pools);
        Assert.Empty(pool.Servers);
    }

    [Fact]
    public void DnsCrypt_Config_quotes_paths_with_apostrophe_as_valid_toml()
    {
        var dirWithQuote = PathIn("O'Connor", "dnscrypt");
        var config = DnsCrypt.Config(DnsCryptMode.DnsCrypt, dirWithQuote);

        var expected = Path.GetFullPath(Path.Combine(dirWithQuote, "public-resolvers.md")).Replace('\\', '/');
        Assert.Contains($"cache_file = \"{expected}\"", config);
        Assert.DoesNotContain($"cache_file = '{expected}'", config);
    }

    [Fact]
    public async Task AtomicFile_ReadAllTextWithRetry_and_WriteAllText_survive_concurrent_access()
    {
        var path = PathIn("shared.txt");
        AtomicFile.WriteAllText(path, "v0");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var writer = Task.Run(() =>
        {
            for (int i = 1; i <= 40; i++)
                AtomicFile.WriteAllText(path, $"v{i}");
        }, cts.Token);

        var reader = Task.Run(() =>
        {
            for (int i = 0; i < 80; i++)
            {
                var text = AtomicFile.ReadAllTextWithRetry(path, attempts: 10, delayMs: 25);
                Assert.StartsWith("v", text, StringComparison.Ordinal);
            }
        }, cts.Token);

        await Task.WhenAll(writer, reader);

        Assert.Equal("v40", AtomicFile.ReadAllTextWithRetry(path));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Theory]
    [InlineData("theme.json:ads")]
    [InlineData("CON.txt")]
    [InlineData("sub/NUL")]
    [InlineData("theme.json.")]
    [InlineData("bad /file.txt")]
    public void ThemeWriter_Import_rejects_unsafe_win32_archive_paths(string entryName)
    {
        var zipPath = PathIn($"bad-{Guid.NewGuid():N}.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var manifest = zip.CreateEntry("theme.json");
            using (var w = new StreamWriter(manifest.Open()))
                w.Write("""{"name":"Test"}""");

            var bad = zip.CreateEntry(entryName);
            using (var w = new StreamWriter(bad.Open()))
                w.Write("x");
        }

        Assert.Throws<InvalidDataException>(() => ThemeWriter.Import(zipPath, PathIn("themes")));
    }

    [Fact]
    public async Task DnsNameCache_Prune_is_thread_safe_under_concurrent_bursts()
    {
        var cache = new DnsNameCache(TimeSpan.FromMinutes(10), capacity: 128);
        var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 400; i++)
            {
                var ip = new IPAddress([10, (byte)worker, (byte)(i >> 8), (byte)(i & 0xFF)]);
                cache.Record(ip, $"host-{worker}-{i}.example.invalid");
            }
        }));

        await Task.WhenAll(tasks);

        // Завершающий цикл записей в одном потоке гарантирует срабатывание порога (count & 63) == 0.
        for (int i = 0; i < 64; i++)
            cache.Record(new IPAddress([10, 250, 0, (byte)i]), $"tail-{i}.example.invalid");

        Assert.True(cache.Count <= 256, $"кэш должен был подрезаться, осталось {cache.Count}");
    }

    [Fact]
    public void PresetCapture_and_GameFilter_target_the_last_duplicate_wf_port_key()
    {
        var captureArgs = new List<string>
        {
            "--wf-tcp-out=80,443",
            "--wf-tcp-out=80,443-65535",
            "--wf-udp-out=443",
            "--wf-udp-out=443-65535",
        };

        PresetCapture.Apply(captureArgs, CaptureWidth.Sites);
        Assert.Equal(["--wf-tcp-out=80,443", "--wf-udp-out=443"], captureArgs);

        var widenArgs = new List<string>
        {
            "--wf-tcp-out=80",
            "--wf-tcp-out=80,443",
            "--wf-udp-out=53",
            "--wf-udp-out=443",
        };

        GameFilter.Apply(widenArgs);
        Assert.Equal("--wf-tcp-out=80,443," + GameFilter.Ports, widenArgs.Last(a => a.StartsWith("--wf-tcp-out=", StringComparison.Ordinal)));
        Assert.Equal("--wf-udp-out=443," + GameFilter.Ports, widenArgs.Last(a => a.StartsWith("--wf-udp-out=", StringComparison.Ordinal)));

        var dohList = PathIn("doh.txt");
        File.WriteAllText(dohList, "dns.google\n");
        var presetPath = PathIn("dup-wf.txt");
        File.WriteAllLines(presetPath,
        [
            "--wf-tcp-out=80",
            "--wf-tcp-out=80,443",
            "--new",
            "--name=sec",
            "--filter-tcp=443",
            "--lua-desync=pass",
        ]);
        var dupPreset = new PresetReader().Load(presetPath);
        var built = WinwsCommandLine.Build(
            dupPreset,
            own: [new OwnDesyncProfile { Name = DohDesync.ProfileName, Steps = ["multisplit:pos=1"], HostListPath = dohList, Ports = "443,853" }]);

        Assert.Equal("--wf-tcp-out=80,443,853", built.Last(a => a.StartsWith("--wf-tcp-out=", StringComparison.Ordinal)));
    }

    [Fact]
    public void AddressOwners_Of_handles_ipv4_mapped_ipv6_and_adjacent_merged_ranges()
    {
        var owners = AddressOwners.From(("Cloudflare", ["1.1.1.0/24", "1.1.2.0/24"]));

        Assert.Equal("Cloudflare", owners.Of("1.1.1.1"));
        Assert.Equal("Cloudflare", owners.Of("::ffff:1.1.1.1"));
        Assert.Equal("Cloudflare", owners.Of("1.1.2.255"));
        Assert.Null(owners.Of("1.1.3.1"));
    }

    [Fact]
    public void ScaleRamp_StripRedundant_handles_merged_ipv4_and_ipv6_spans()
    {
        var args = new List<string>
        {
            "--wf-tcp-out=80,443",
            "--name=DisjointV4",
            "--filter-tcp=443",
            "--ipset-ip=198.51.100.0/24",
            "--lua-desync=pass",
            "--new",
            "--name=OverlapV4",
            "--filter-tcp=443",
            "--ipset-ip=74.125.10.0/24",
            "--lua-desync=pass",
            "--new",
            "--name=DisjointV6",
            "--filter-tcp=443",
            "--ipset-ip=2001:db8:2::/48",
            "--lua-desync=pass",
            "--new",
            "--name=OverlapV6",
            "--filter-tcp=443",
            "--ipset-ip=2001:db8:1::/64",
            "--lua-desync=pass",
            "--new",
            "--name=SynScale",
            "--filter-tcp=443",
            "--ipset-ip=74.125.0.0/16,74.126.0.0/16,2001:db8:1::/48",
            "--out-range=a",
            "--payload=all",
            "--lua-desync=nz_first2:syn:far=35:scale=1",
        };

        ScaleRamp.Apply(args);
        var sections = string.Join(" ", args).Split(" --new ");

        Assert.DoesNotContain(ScaleRamp.Step, sections[0]);
        Assert.Contains(ScaleRamp.Step, sections[1]);
        Assert.DoesNotContain(ScaleRamp.Step, sections[2]);
        Assert.Contains(ScaleRamp.Step, sections[3]);
        Assert.DoesNotContain(ScaleRamp.Step, sections[4]);
    }

    [Fact]
    public void WinwsCommandLine_WriteLists_writes_new_files_even_if_stale_file_is_locked()
    {
        var ownDir = PathIn("own");
        Directory.CreateDirectory(ownDir);
        var lockedStale = Path.Combine(ownDir, "old-locked.txt");
        var unlockedStale = Path.Combine(ownDir, "old-free.txt");
        File.WriteAllText(lockedStale, "stale.invalid\n");
        File.WriteAllText(unlockedStale, "stale2.invalid\n");

        using (new FileStream(lockedStale, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var profiles = WinwsCommandLine.WriteOwnLists(
                [("multisplit", ["multisplit:pos=1"], ["fresh.invalid"], null)],
                ownDir);

            var profile = Assert.Single(profiles);
            Assert.True(File.Exists(profile.HostListPath));
            Assert.False(File.Exists(unlockedStale));
        }

        var procDir = PathIn("proc");
        Directory.CreateDirectory(procDir);
        var procLocked = Path.Combine(procDir, "old-proc.txt");
        File.WriteAllText(procLocked, "old.exe\n");

        using (new FileStream(procLocked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var cfg = WinwsCommandLine.WriteProcessLists(["game.exe"], [], procDir);
            Assert.True(cfg.HasDirect);
            Assert.True(File.Exists(cfg.DirectAppListPath!));
        }
    }

    [Fact]
    public void ProxyUriParser_validates_empty_host_allow_insecure_and_wg_mtu_bounds()
    {
        Assert.False(ProxyUriParser.TryParse("vless://test-user@:443?type=tcp#bad", out _, out var err1));
        Assert.Contains("пустой адрес", err1!, StringComparison.OrdinalIgnoreCase);

        Assert.False(ProxyUriParser.TryParse("vless://test-user@[]:443?type=tcp#bad6", out _, out var err2));
        Assert.Contains("пустой адрес", err2!, StringComparison.OrdinalIgnoreCase);

        Assert.True(ProxyUriParser.TryParse("hysteria2://pass@node.example.invalid:443/?allow_insecure=1#hy2", out var hy2, out _));
        Assert.True(hy2!.AllowInsecure);

        Assert.True(ProxyUriParser.TryParse("hysteria://node.example.invalid:443?auth=pass&allow_insecure=true#hy1", out var hy1, out _));
        Assert.True(hy1!.AllowInsecure);

        Assert.True(ProxyUriParser.TryParse("anytls://pass@node.example.invalid:443?allow_insecure=1#any", out var any, out _));
        Assert.True(any!.AllowInsecure);

        var vmessJson = """{"v":"2","ps":"V","add":"node.example.invalid","port":"443","id":"test-id","aid":"0","net":"ws","tls":"tls","allowInsecure":true}""";
        var vmessUri = "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(vmessJson));
        Assert.True(ProxyUriParser.TryParse(vmessUri, out var vmess, out _));
        Assert.True(vmess!.AllowInsecure);

        Assert.True(ProxyUriParser.TryParse("wireguard://privkey@node.example.invalid:51820?publickey=pubkey&address=10.0.0.2/32&mtu=99999#wg", out var wg, out _));
        Assert.Equal(1280, wg!.Mtu);

        var conf = """
            [Interface]
            PrivateKey = privkey
            Address = 10.0.0.2/32
            MTU = 99999
            [Peer]
            PublicKey = pubkey
            Endpoint = node.example.invalid:51820
            """;
        Assert.True(WireGuardConf.TryParse(conf, "wg", out var parsedConf, out _));
        Assert.Equal(1280, parsedConf!.Mtu);
    }

    [Fact]
    public void SingBoxOutboundReader_reads_lowercase_host_header_and_validates_tuic_modes()
    {
        const string json = """
            {
              "outbounds": [
                {
                  "type": "vless",
                  "tag": "ws-lower",
                  "server": "node.example.invalid",
                  "server_port": 443,
                  "uuid": "test-id",
                  "transport": {
                    "type": "ws",
                    "path": "/ws",
                    "headers": { "host": "cdn.example.invalid" }
                  }
                },
                {
                  "type": "tuic",
                  "tag": "tuic-node",
                  "server": "node.example.invalid",
                  "server_port": 443,
                  "uuid": "test-id",
                  "password": "pass",
                  "congestion_control": "invalid_algo",
                  "udp_relay_mode": "bogus"
                }
              ]
            }
            """;

        var (servers, errors) = SubscriptionParser.ParseBody(json);

        Assert.Empty(errors);
        Assert.Equal(2, servers.Count);
        Assert.Equal("cdn.example.invalid", servers[0].HostHeader);
        Assert.Null(servers[1].CongestionControl);
        Assert.Null(servers[1].UdpRelayMode);
    }

    [Fact]
    public void SubscriptionUsage_and_AgentMemory_preserve_data_when_file_is_temporarily_locked()
    {
        var usagePath = PathIn("subscription-usage.json");
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var info = new SubscriptionInfo { Servers = [], DownloadBytes = 1024, TotalBytes = 1024 * 1024 };

        SubscriptionUsage.Record("https://one.example.invalid/feed", info, now, usagePath);

        using (new FileStream(usagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            SubscriptionUsage.Record("https://two.example.invalid/feed", info, now, usagePath);
        }

        // Прежняя запись первой подписки не должна быть затёрта пустым словарём.
        Assert.Single(SubscriptionUsage.Samples("https://one.example.invalid/feed", usagePath));

        var agentPath = PathIn("subscription-agents.json");
        var u1 = new Uri("https://one.example.invalid/feed");
        var u2 = new Uri("https://two.example.invalid/feed");
        AgentMemory.Set(u1, "Happ/2.0", agentPath);

        using (new FileStream(agentPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            AgentMemory.Set(u2, "sing-box", agentPath);
        }

        Assert.Equal("Happ/2.0", AgentMemory.Get(u1, agentPath));
    }

    [Fact]
    public void PanelBypass_IsFake_recognizes_ipv4_mapped_ipv6_fake_ip()
    {
        Assert.True(PanelBypass.IsFake(IPAddress.Parse("198.18.0.5")));
        Assert.True(PanelBypass.IsFake(IPAddress.Parse("::ffff:198.18.0.5")));
        Assert.True(PanelBypass.IsFake(IPAddress.Parse("::ffff:198.19.255.1")));
        Assert.False(PanelBypass.IsFake(IPAddress.Parse("::ffff:198.20.0.1")));
    }
}

/// <summary>
/// Вынесен в коллекцию <c>UpdateDownloader</c>, чтобы не гоняться по статическим
/// настройкам <see cref="UpdateDownloader"/> с <see cref="UpdateDownloaderTests"/>.
/// </summary>
[Collection("UpdateDownloader")]
public sealed class AuditSwarmUpdateDownloaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nz-audit-dl-{Guid.NewGuid():N}");

    public AuditSwarmUpdateDownloaderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private string PathIn(string name) => Path.Combine(_root, name);

    [Fact]
    public async Task UpdateDownloader_chunked_propagates_network_error_instead_of_sibling_cancellation()
    {
        var origMin = UpdateDownloader.ParallelMinSize;
        var origChunk = UpdateDownloader.ChunkSize;
        var origConn = UpdateDownloader.ParallelConnections;
        var origRetries = UpdateDownloader.MaxRetries;

        try
        {
            UpdateDownloader.ParallelMinSize = 64 * 1024;
            UpdateDownloader.ChunkSize = 64 * 1024;
            UpdateDownloader.ParallelConnections = 4;
            UpdateDownloader.MaxRetries = 0;

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var acceptLoop = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await listener.AcceptTcpClientAsync(serverCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    _ = Task.Run(async () =>
                    {
                        using (client)
                        using (var stream = client.GetStream())
                        {
                            var buf = new byte[4096];
                            int n = await stream.ReadAsync(buf, serverCts.Token);
                            var req = Encoding.ASCII.GetString(buf, 0, n);

                            if (req.Contains("bytes=0-0", StringComparison.OrdinalIgnoreCase))
                            {
                                var resp = "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes 0-0/262144\r\nContent-Length: 1\r\nConnection: close\r\n\r\nx";
                                await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), serverCts.Token);
                            }
                            else if (req.Contains("bytes=196608-", StringComparison.OrdinalIgnoreCase))
                            {
                                // Последний воркер немедленно отвечает 500, пока ранние воркеры ждут.
                                var resp = "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), serverCts.Token);
                            }
                            else
                            {
                                // Ранние воркеры медлят — при workersCts.Cancel() они получат TaskCanceledException.
                                await Task.Delay(TimeSpan.FromSeconds(5), serverCts.Token);
                            }
                        }
                    }, serverCts.Token);
                }
            }, serverCts.Token);

            var release = new ReleaseInfo
            {
                Version = "9.9.9",
                Tag = "v9.9.9",
                ArchiveUrl = $"http://127.0.0.1:{port}/release.zip",
                ArchiveSize = 262144,
            };

            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => UpdateDownloader.DownloadReleaseAsync(
                release,
                PathIn("fail.zip"),
                progress: null,
                detailedProgress: null,
                note: null,
                tunnelProvider: null,
                CancellationToken.None));

            Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);

            serverCts.Cancel();
            listener.Stop();
            try { await acceptLoop; } catch { }
        }
        finally
        {
            UpdateDownloader.ParallelMinSize = origMin;
            UpdateDownloader.ChunkSize = origChunk;
            UpdateDownloader.ParallelConnections = origConn;
            UpdateDownloader.MaxRetries = origRetries;
        }
    }
}

using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NetZapret.AdBlockMod;
using NetZapret.Core;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Gui.Mods;
using NetZapret.ModApi;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Gui.Tests;

public sealed class AdBlockModTests
{
    [Fact]
    public void Parser_HandlesAdGuardHostsWildcardAndSkipsUnsafeRules()
    {
        const string filter = """
            ! Заголовок AdGuard DNS
            # Комментарий hosts
            [Adblock Plus 2.0]
            ||doubleclick.net^
            ||ads.example.com^$important
            @@||pubads.g.doubleclick.net^
            ||site.com/ads/banner.js^
            ||tracker.net^$third-party
            example.org##.ad-banner
            0.0.0.0 metrics.test.org # inline comment
            127.0.0.1 localhost
            :: telemetry.sample.io
            *.pixel.cdn.net
            plain-ad.example.net
            1.2.3.4
            """;

        var parsed = AdBlockListParser.ParseFilterText(filter);

        Assert.Contains("doubleclick.net", parsed.Blocked);
        Assert.Contains("ads.example.com", parsed.Blocked);
        Assert.Contains("metrics.test.org", parsed.Blocked);
        Assert.Contains("telemetry.sample.io", parsed.Blocked);
        Assert.Contains("pixel.cdn.net", parsed.Blocked);
        Assert.Contains("plain-ad.example.net", parsed.Blocked);

        // Исключения из списка.
        Assert.Contains("pubads.g.doubleclick.net", parsed.Allowed);

        // Правила с путями, HTTP-модификаторами, косметикой, localhost и IP не попадают в DNS-бан.
        Assert.DoesNotContain("site.com", parsed.Blocked);
        Assert.DoesNotContain("tracker.net", parsed.Blocked);
        Assert.DoesNotContain("example.org", parsed.Blocked);
        Assert.DoesNotContain("localhost", parsed.Blocked);
        Assert.DoesNotContain("1.2.3.4", parsed.Blocked);
    }

    [Fact]
    public void Parser_NormalizesUserUrlsAndCollapsesSubdomains()
    {
        var parsed = AdBlockListParser.ParseUserInput(
            "https://Sub.Example.COM:443/path?x=1, *.yandex.ru;  ||ads.test.org^  invalid  192.168.1.1");

        Assert.Equal(["sub.example.com", "yandex.ru", "ads.test.org"], parsed);

        var collapsed = AdBlockListParser.CollapseSubdomains(new HashSet<string>(StringComparer.Ordinal)
        {
            "doubleclick.net",
            "a.doubleclick.net",
            "b.c.doubleclick.net",
            "other.net",
        });

        Assert.Equal(["doubleclick.net", "other.net"], collapsed);
    }

    [Fact]
    public void Parser_PreservesCyrillicDomainsForDisplayAndPunycodeForDns()
    {
        Assert.True(AdBlockListParser.TryNormalizeDomain("гос.рф", out var ascii));
        Assert.Equal("xn--c1awj.xn--p1ai", ascii);
        Assert.Equal("гос.рф", AdBlockListParser.FormatForDisplay(ascii));

        Assert.True(AdBlockListParser.TryNormalizeDomain("https://ГОС.РФ/test?a=1", out var fromUrl));
        Assert.Equal("xn--c1awj.xn--p1ai", fromUrl);
        Assert.Equal("гос.рф", AdBlockListParser.FormatForDisplay(fromUrl));

        // Обычные ASCII-домены не изменяются.
        Assert.Equal("yandex.ru", AdBlockListParser.FormatForDisplay("yandex.ru"));
    }

    [Fact]
    public void Compiler_SiteExceptionsOverrideBlockedParentAndSubdomains()
    {
        var temp = CreateTempDir();
        try
        {
            var singBox = TryFindSingBoxExe();
            var compiler = new AdBlockCompiler();

            Directory.CreateDirectory(AdBlockCompiler.ListsDirectory(temp));
            File.WriteAllText(
                AdBlockCompiler.SourceCachePath(temp, "adguard-dns"),
                "||doubleclick.net^\n||mc.yandex.ru^\n@@||ok.doubleclick.net^\n",
                new UTF8Encoding(false));

            var settings = new AdBlockSettings
            {
                Enabled = true,
                Exceptions = ["yandex.ru", "pubads.g.doubleclick.net"],
                CustomBlocked = ["manual-ad.test"],
            }.Normalize();

            var built = compiler.RebuildAll(temp, settings, singBox);
            Assert.True(built.Ok, built.Error);

            if (singBox is not null)
            {
                Assert.Equal("binary", built.Format);
                Assert.True(File.Exists(AdBlockCompiler.BlockSrsPath(temp)));
                Assert.True(File.Exists(AdBlockCompiler.AllowSrsPath(temp)));
            }
            else
            {
                Assert.Equal("source", built.Format);
                Assert.True(File.Exists(AdBlockCompiler.BlockJsonPath(temp)));
                Assert.True(File.Exists(AdBlockCompiler.AllowJsonPath(temp)));
            }

            // 1. Заблокированный домен и его прочие поддомены — блокируются.
            Assert.Equal(AdBlockVerdict.BlockedByFilterList, compiler.CheckDomain("other.doubleclick.net").Verdict);
            Assert.Equal(AdBlockVerdict.BlockedByCustomRule, compiler.CheckDomain("sub.manual-ad.test").Verdict);

            // 2. Пользовательское исключение на поддомен пробивает бан родительского домена.
            var subEx = compiler.CheckDomain("https://pubads.g.doubleclick.net/gampad/ads");
            Assert.Equal(AdBlockVerdict.AllowedByUserException, subEx.Verdict);
            Assert.Equal("pubads.g.doubleclick.net", subEx.MatchedRule);

            // 3. Пользовательское исключение на родительский сайт открывает его поддомены.
            var parentEx = compiler.CheckDomain("mc.yandex.ru");
            Assert.Equal(AdBlockVerdict.AllowedByUserException, parentEx.Verdict);
            Assert.Equal("yandex.ru", parentEx.MatchedRule);

            // 4. Встроенное исключение из фильтра работает тоже.
            Assert.Equal(AdBlockVerdict.AllowedByListException, compiler.CheckDomain("ok.doubleclick.net").Verdict);

            // 5. Быстрая пересборка только исключений не переписывает основной файл блокировки.
            var blockFile = singBox is not null ? AdBlockCompiler.BlockSrsPath(temp) : AdBlockCompiler.BlockJsonPath(temp);
            var blockMtimeBefore = File.GetLastWriteTimeUtc(blockFile);
            var nextSettings = (settings with { Exceptions = ["yandex.ru"] }).Normalize();
            var allowOnly = compiler.RebuildAllowlistOnly(temp, nextSettings, singBox);
            Assert.True(allowOnly.Ok, allowOnly.Error);
            Assert.Equal(blockMtimeBefore, File.GetLastWriteTimeUtc(blockFile));
            Assert.Equal(AdBlockVerdict.BlockedByFilterList, compiler.CheckDomain("pubads.g.doubleclick.net").Verdict);

            // 6. Выключение AdBlock записывает пустой список для горячего снятия без рестарта.
            var disabled = compiler.RebuildAll(temp, nextSettings with { Enabled = false }, singBox);
            Assert.True(disabled.Ok, disabled.Error);
            if (singBox is not null)
            {
                Assert.Equal(AdBlockCompiler.EmptySrsBytes, File.ReadAllBytes(AdBlockCompiler.BlockSrsPath(temp)));
            }
            else
            {
                var emptyJson = JsonNode.Parse(File.ReadAllText(AdBlockCompiler.BlockJsonPath(temp), Encoding.UTF8))!;
                Assert.Empty(emptyJson["rules"]!.AsArray());
            }
            Assert.Equal(AdBlockVerdict.Disabled, compiler.CheckDomain("other.doubleclick.net").Verdict);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    [Fact]
    public void SingBoxHook_ProducesValidConfigPassingSingBoxCheck_InHybridAndDnsOnly()
    {
        var temp = CreateTempDir();
        try
        {
            var singBox = TryFindSingBoxExe();
            var compiler = new AdBlockCompiler();

            Directory.CreateDirectory(AdBlockCompiler.ListsDirectory(temp));
            File.WriteAllText(
                AdBlockCompiler.SourceCachePath(temp, "adguard-dns"),
                "||doubleclick.net^\n||ads.example.test^\n",
                new UTF8Encoding(false));

            var settings = new AdBlockSettings
            {
                Enabled = true,
                BlockInRoute = true,
                Exceptions = ["allowed.ads.example.test"],
            }.Normalize();

            var built = compiler.RebuildAll(temp, settings, singBox);
            Assert.True(built.Ok, built.Error);

            var files = compiler.EnsureHookFiles(temp, blockInRoute: true, singBox);

            // 1. Режим «Гибрид» (DnsOnly = false): проверяем порядок правил до fakeip и sing-box check.
            var rules = new RuleSet
            {
                Operating = OperatingMode.Selective,
                DefaultMode = RoutingMode.Desync,
                Rules = [new RoutingRule { Match = MatchKind.Domain, Value = "discord.com", Mode = RoutingMode.Proxy }],
            };
            var server = new ProxyServer
            {
                Tag = "test-vless",
                Protocol = ProxyProtocol.Vless,
                Host = "1.1.1.1",
                Port = 443,
                Credential = "11111111-1111-1111-1111-111111111111",
            };
            var hybrid = new SingBoxConfigCompiler().Compile(rules, [server], new SingBoxOptions
            {
                Scope = TunnelScope.ProxyOnly,
                DnsServerAddresses = ["8.8.8.8/32"],
                AddressOverrides = new Dictionary<string, string> { ["pinned.example"] = "1.2.3.4" },
                DirectBypassDomains = ["relay.mod.example"],
                Keys = EngineKeys.Generate(),
            });

            var hybridRoot = (JsonObject)JsonNode.Parse(hybrid.Json)!;
            var logs = new List<string>();
            Assert.True(AdBlockSingBoxHook.Apply(new SingBoxHookContext(hybridRoot, "Selective", false, logs.Add), files));

            var dnsRules = hybridRoot["dns"]!["rules"]!.AsArray();
            int canaryIdx = FindRuleIndex(dnsRules, r => r["domain"] is JsonArray a && a.Any(x => (string?)x == "use-application-dns.net"));
            int overrideIdx = FindRuleIndex(dnsRules, r => (string?)r["server"] == "pinned");
            int bypassIdx = FindRuleIndex(dnsRules, r => r["domain"] is JsonArray a && a.Any(x => (string?)x == "relay.mod.example"));
            int adblockIdx = FindRuleIndex(dnsRules, r => (string?)r["type"] == "logical" && (string?)r["action"] == "predefined");
            int fakeIdx = FindRuleIndex(dnsRules, r => (string?)r["server"] == "fake");

            Assert.True(canaryIdx >= 0);
            Assert.True(overrideIdx > canaryIdx);
            Assert.True(bypassIdx > overrideIdx);
            Assert.True(adblockIdx > bypassIdx, "Правило AdBlock должно стоять после use-application-dns.net, pinned и DirectBypassDomains.");
            Assert.True(adblockIdx < fakeIdx, "Правило AdBlock должно стоять строго до fakeip.");

            // У правила AdBlock не должно быть query_type — чтобы NXDOMAIN покрывал A, AAAA, HTTPS и SVCB.
            Assert.Null(((JsonObject)dnsRules[adblockIdx]!)["query_type"]);

            // Проверяем route.rules (reject для хвостов FakeIP стоит после hijack-dns).
            var routeRules = hybridRoot["route"]!["rules"]!.AsArray();
            int hijackIdx = FindRuleIndex(routeRules, r => (string?)r["action"] == "hijack-dns");
            int routeRejectIdx = FindRuleIndex(routeRules, r => (string?)r["type"] == "logical" && (string?)r["action"] == "reject");
            Assert.True(routeRejectIdx > hijackIdx);

            // Гоняем реальный sing-box check на собранном конфиге (если sing-box.exe есть рядом с репо).
            if (singBox is not null)
            {
                var hybridPath = Path.Combine(temp, "hybrid.json");
                File.WriteAllText(hybridPath, hybridRoot.ToJsonString(), new UTF8Encoding(false));
                AssertSingBoxCheckPasses(singBox, hybridPath);
            }

            // 2. Режим DnsOnly («Десинк» с DNS-движком): правило DNS тоже подключается и проходит sing-box check.
            var dnsOnlyCompiled = DnsEngine.Compile(
                new AppSettings(),
                ["8.8.8.8/32"],
                new Dictionary<string, string>(),
                EngineKeys.Generate());

            var dnsOnlyRoot = (JsonObject)JsonNode.Parse(dnsOnlyCompiled.Json)!;
            Assert.True(AdBlockSingBoxHook.Apply(new SingBoxHookContext(dnsOnlyRoot, "DesyncOnly", true, logs.Add), files));

            var dnsOnlyRules = dnsOnlyRoot["dns"]!["rules"]!.AsArray();
            Assert.Contains(dnsOnlyRules, r => r is JsonObject o && (string?)o["type"] == "logical" && (string?)o["action"] == "predefined");

            if (singBox is not null)
            {
                var dnsOnlyPath = Path.Combine(temp, "dnsonly.json");
                File.WriteAllText(dnsOnlyPath, dnsOnlyRoot.ToJsonString(), new UTF8Encoding(false));
                AssertSingBoxCheckPasses(singBox, dnsOnlyPath);
            }
        }
        finally
        {
            TryDelete(temp);
        }
    }

    [Fact]
    public void AdBlockMod_LoadsInModRuntimeAndBuildsUiWithoutErrors()
    {
        var temp = CreateTempDir();
        try
        {
            var root = FindRepoRoot();
            var archivePath = Path.Combine(root, "docs", "mods", "adblock-1.1.3.nzmod");
            Assert.True(File.Exists(archivePath), $"Не найден архив мода: {archivePath}");

            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");
            var logs = new List<string>();

            Sta.Run(() =>
            {
                var runtime = new ModRuntime(
                    modsDirectory: modsDir,
                    statePath: statePath,
                    crashLockPath: lockPath,
                    stagingRoot: staging,
                    log: logs.Add,
                    openSection: _ => { },
                    isDarkTheme: () => true,
                    stagedServicesPath: stagedServices);

                runtime.Prepare(noMods: false);
                runtime.LoadEnabledMods();

                var installed = AwaitOnSta(runtime.InstallFromFileAsync(archivePath));
                Assert.True(installed.Ok, installed.Message);

                var enabled = runtime.Enable("adblock", confirmedByUser: true);
                Assert.True(enabled.Ok, enabled.Message);
                Assert.True(CustomDnsResolvers.AnyModRequiresDnsEngine);

                var tab = Assert.Single(runtime.ActiveTabs);
                Assert.Equal("mod:adblock:adblock", tab.SectionKey);
                Assert.Equal("dns", tab.Placement?.AnchorSection);
                Assert.Equal(ModTabPosition.After, tab.Placement?.Position);

                var homeChip = Assert.Single(runtime.ActiveHomeActions, a => a.ModId == "adblock");
                Assert.Equal("toggle-adblock", homeChip.Action.Id);
                Assert.NotNull(homeChip.Action.IsActive);
                Assert.True(homeChip.Action.IsActive());

                var view = runtime.CreateTabView(tab);
                Assert.NotNull(view);

                var doctor = runtime.RunDoctorChecks();
                Assert.Contains(doctor, s => s.Title == "AdBlock (DNS)");

                // Проверяем мост автоматизации модов (для MCP): 5 зарегистрированных действий.
                var actions = runtime.ActiveAutomationActions.Where(a => a.ModId == "adblock").Select(a => a.Action.Id).ToHashSet();
                Assert.Contains("status", actions);
                Assert.Contains("check_domain", actions);
                Assert.Contains("allow_domain", actions);
                Assert.Contains("remove_allowed", actions);
                Assert.Contains("set_enabled", actions);

                var statusRes = runtime.InvokeAutomationActionAsync("adblock", "status", new Dictionary<string, string?>(), CancellationToken.None).GetAwaiter().GetResult();
                Assert.True(statusRes.Ok, statusRes.Message);
                Assert.NotNull(statusRes.DataJson);

                var allowRes = runtime.InvokeAutomationActionAsync("adblock", "allow_domain", new Dictionary<string, string?> { ["domain"] = "example.test" }, CancellationToken.None).GetAwaiter().GetResult();
                Assert.True(allowRes.Ok, allowRes.Message);

                var checkRes = runtime.InvokeAutomationActionAsync("adblock", "check_domain", new Dictionary<string, string?> { ["domain"] = "sub.example.test" }, CancellationToken.None).GetAwaiter().GetResult();
                Assert.True(checkRes.Ok, checkRes.Message);
                Assert.Contains("AllowedByUserException", checkRes.DataJson);

                var removeRes = runtime.InvokeAutomationActionAsync("adblock", "remove_allowed", new Dictionary<string, string?> { ["domain"] = "example.test" }, CancellationToken.None).GetAwaiter().GetResult();
                Assert.True(removeRes.Ok, removeRes.Message);

                runtime.ShutdownAll();
                Assert.False(CustomDnsResolvers.AnyModRequiresDnsEngine);
            });
        }
        finally
        {
            CustomDnsResolvers.SetDnsEngineRequired("adblock", false);
            TryDelete(temp);
        }
    }

    [Fact]
    public void Settings_NormalizeMigratesBrokenOisdAndHageziUrls()
    {
        var legacy = new AdBlockSettings
        {
            Sources =
            [
                new AdBlockSource
                {
                    Id = "oisd-small",
                    Name = "OISD Small",
                    Url = "https://small.oisd.nl/domainswild2",
                    Enabled = true,
                    BuiltIn = true,
                    LastError = "Удаленный хост принудительно разорвал существующее подключение",
                },
                new AdBlockSource
                {
                    Id = "hagezi-light",
                    Name = "HaGeZi Multi Light",
                    Url = "https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/domains/light.txt",
                    Enabled = true,
                    BuiltIn = true,
                    LastError = "HTTP 403 Forbidden",
                },
            ],
        };

        var migrated = legacy.Normalize();
        var oisd = Assert.Single(migrated.Sources, s => s.Id == "oisd-small");
        var hagezi = Assert.Single(migrated.Sources, s => s.Id == "hagezi-light");

        Assert.Equal("https://raw.githubusercontent.com/sjhgvr/oisd/main/domainswild2_small.txt", oisd.Url);
        Assert.Null(oisd.LastError);
        Assert.Equal("https://raw.githubusercontent.com/hagezi/dns-blocklists/main/wildcard/light-onlydomains.txt", hagezi.Url);
        Assert.Null(hagezi.LastError);
    }

    [Fact]
    public void Catalog_ContainsValidAdBlockEntryMatchingArchiveOnDisk()
    {
        var root = FindRepoRoot();
        var catalogPath = Path.Combine(root, "mods", "catalog.json");
        var archivePath = Path.Combine(root, "docs", "mods", "adblock-1.1.3.nzmod");

        Assert.True(File.Exists(catalogPath));
        Assert.True(File.Exists(archivePath));

        var mods = ModsCatalog.Parse(File.ReadAllText(catalogPath, Encoding.UTF8));
        var adblock = Assert.Single(mods, m => m.Id == "adblock");

        Assert.Equal("1.1.3", adblock.Version);
        Assert.Equal(ModTrust.Official, adblock.Trust);
        Assert.Equal(1, adblock.ApiVersion);
        Assert.True(adblock.IsCompatible);
        Assert.Equal("\uEA18", adblock.Icon);
        Assert.Equal(new FileInfo(archivePath).Length, adblock.Size);

        var actualSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))).ToLowerInvariant();
        Assert.Equal(actualSha, adblock.Sha256);
        Assert.Equal(new Version(1, 0, 0, 0), typeof(IMod).Assembly.GetName().Version);

        // В архиве не должно быть NetZapret.ModApi.dll, отладочных .pdb и папки data\.
        using var zip = ZipFile.OpenRead(archivePath);
        Assert.Contains(zip.Entries, e => e.FullName == "mod.json");
        Assert.Contains(zip.Entries, e => e.FullName == "NetZapret.AdBlockMod.dll");
        Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("NetZapret.ModApi.dll", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));

        // Сборка мода должна ссылаться на закреплённую AssemblyVersion контракта 1.0.0.0,
        // чтобы загружаться на любой выпущенной версии NetZapret (1.7.0–1.7.3+).
        var tempExtract = CreateTempDir();
        try
        {
            zip.ExtractToDirectory(tempExtract);
            var entryPath = Path.Combine(tempExtract, "NetZapret.AdBlockMod.dll");
            var alc = new ModLoadContext("adblock-verify-" + Guid.NewGuid().ToString("N"), entryPath);
            var asm = alc.LoadModAssembly(entryPath);
            var modApiRef = Assert.Single(asm.GetReferencedAssemblies(), a => string.Equals(a.Name, "NetZapret.ModApi", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(new Version(1, 0, 0, 0), modApiRef.Version);
        }
        finally
        {
            TryDelete(tempExtract);
        }
    }

    private static int FindRuleIndex(JsonArray rules, Func<JsonObject, bool> predicate)
    {
        for (int i = 0; i < rules.Count; i++)
        {
            if (rules[i] is JsonObject obj && predicate(obj))
                return i;
        }

        return -1;
    }

    [Fact]
    public void Parser_SkipsScriptletAndCosmeticRulesWithoutBlockingSiteDomain()
    {
        const string filter = """
            youtube.com#%#//scriptlet('set-constant', 'ytInitialPlayerResponse.adPlacements', 'undefined')
            vk.com#div.ad_block
            yandex.ru##.direct-ad
            0.0.0.0 ad.tracker.test # hosts comment
            """;

        var parsed = AdBlockListParser.ParseFilterText(filter);

        Assert.Contains("ad.tracker.test", parsed.Blocked);
        Assert.DoesNotContain("youtube.com", parsed.Blocked);
        Assert.DoesNotContain("vk.com", parsed.Blocked);
        Assert.DoesNotContain("yandex.ru", parsed.Blocked);
    }

    [Fact]
    public void Compiler_EnsureUpToDate_SkipsRecompilationWhenStampMatches()
    {
        var temp = CreateTempDir();
        try
        {
            var singBox = TryFindSingBoxExe();
            var compiler = new AdBlockCompiler();

            Directory.CreateDirectory(AdBlockCompiler.ListsDirectory(temp));
            File.WriteAllText(
                AdBlockCompiler.SourceCachePath(temp, "adguard-dns"),
                "||ads.example.test^\n",
                new UTF8Encoding(false));

            var settings = new AdBlockSettings { Enabled = true }.Normalize();
            var first = compiler.EnsureUpToDate(temp, settings, singBox);
            Assert.True(first.Ok, first.Error);

            var blockFile = singBox is not null ? AdBlockCompiler.BlockSrsPath(temp) : AdBlockCompiler.BlockJsonPath(temp);
            var mtimeBefore = File.GetLastWriteTimeUtc(blockFile);

            // Повторный вызов на свежем экземпляре компилятора (имитация нового запуска окна)
            // должен поднять индекс в памяти, не переписывая .srs/.json и не вызывая sing-box compile.
            var freshCompiler = new AdBlockCompiler();
            var second = freshCompiler.EnsureUpToDate(temp, settings, singBox);
            Assert.True(second.Ok, second.Error);
            Assert.Equal(mtimeBefore, File.GetLastWriteTimeUtc(blockFile));
            Assert.Equal(AdBlockVerdict.BlockedByFilterList, freshCompiler.CheckDomain("sub.ads.example.test").Verdict);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    [Fact]
    public void SingBoxHook_BlockInRoute_InsertsAfterHealthInAndPrivateIp()
    {
        var temp = CreateTempDir();
        try
        {
            var singBox = TryFindSingBoxExe();
            var compiler = new AdBlockCompiler();
            var settings = new AdBlockSettings { Enabled = true, BlockInRoute = true }.Normalize();
            Assert.True(compiler.RebuildAll(temp, settings, singBox).Ok);
            var files = compiler.EnsureHookFiles(temp, blockInRoute: true, singBox);

            var rules = new RuleSet
            {
                Operating = OperatingMode.Selective,
                DefaultMode = RoutingMode.Desync,
                Rules = [new RoutingRule { Match = MatchKind.Domain, Value = "discord.com", Mode = RoutingMode.Proxy }],
            };
            var server = new ProxyServer
            {
                Tag = "test-vless",
                Protocol = ProxyProtocol.Vless,
                Host = "1.1.1.1",
                Port = 443,
                Credential = "11111111-1111-1111-1111-111111111111",
            };
            var compiled = new SingBoxConfigCompiler().Compile(rules, [server], new SingBoxOptions
            {
                Scope = TunnelScope.Everything,
                HealthInbound = true,
                TelegramProxy = true,
                DnsServerAddresses = ["8.8.8.8/32"],
                Keys = EngineKeys.Generate(),
            });

            var root = (JsonObject)JsonNode.Parse(compiled.Json)!;
            Assert.True(AdBlockSingBoxHook.Apply(new SingBoxHookContext(root, "Selective", false, _ => { }), files));

            var routeRules = root["route"]!["rules"]!.AsArray();
            int healthIdx = FindRuleIndex(routeRules, r => r["inbound"] is JsonArray a && a.Any(x => (string?)x == "health-in"));
            int privIdx = FindRuleIndex(routeRules, r => r["ip_is_private"] is JsonValue v && v.TryGetValue<bool>(out var b) && b);
            int tgIdx = FindRuleIndex(routeRules, r => r["process_name"] is JsonArray a && a.Any(x => (string?)x == "tg-ws-proxy.exe"));
            int rejectIdx = FindRuleIndex(routeRules, r => (string?)r["type"] == "logical" && (string?)r["action"] == "reject");

            Assert.True(healthIdx >= 0);
            Assert.True(privIdx >= 0);
            Assert.True(tgIdx >= 0);
            Assert.True(rejectIdx > healthIdx, "AdBlock reject в route.rules не должен перекрывать health-in.");
            Assert.True(rejectIdx > privIdx, "AdBlock reject в route.rules не должен перекрывать ip_is_private.");
            Assert.True(rejectIdx > tgIdx, "AdBlock reject в route.rules не должен перекрывать tg-ws-proxy.exe.");
        }
        finally
        {
            TryDelete(temp);
        }
    }

    [Fact]
    public void AdBlockMod_InitializeDoesNotRunEnsureUpToDateSynchronouslyOnUiThread()
    {
        var temp = CreateTempDir();
        try
        {
            var root = FindRepoRoot();
            var archivePath = Path.Combine(root, "docs", "mods", "adblock-1.1.3.nzmod");
            Assert.True(File.Exists(archivePath), $"Не найден архив мода: {archivePath}");

            var modsDir = Path.Combine(temp, "mods");
            var statePath = Path.Combine(temp, "config", "mods.json");
            var lockPath = Path.Combine(temp, "runtime", "mods-loading.lock");
            var staging = Path.Combine(temp, "runtime", "staging");
            var stagedServices = Path.Combine(temp, "runtime", "mods-services.json");
            var logs = new System.Collections.Concurrent.ConcurrentQueue<(int ThreadId, string Message)>();

            Sta.Run(() =>
            {
                int uiThreadId = Environment.CurrentManagedThreadId;
                var runtime = new ModRuntime(
                    modsDirectory: modsDir,
                    statePath: statePath,
                    crashLockPath: lockPath,
                    stagingRoot: staging,
                    log: msg => logs.Enqueue((Environment.CurrentManagedThreadId, msg)),
                    openSection: _ => { },
                    isDarkTheme: () => true,
                    stagedServicesPath: stagedServices);

                runtime.Prepare(noMods: false);
                runtime.LoadEnabledMods();
                Assert.True(AwaitOnSta(runtime.InstallFromFileAsync(archivePath)).Ok);

                // Подкладываем большой список кэша, чтобы RebuildAll занял заметное время,
                // и убеждаемся, что компиляция идёт на фоновом потоке, а не на UI-потоке.
                var listsDir = Path.Combine(modsDir, "adblock", "data", "lists");
                Directory.CreateDirectory(listsDir);
                var sb = new StringBuilder(512 * 1024);
                for (int i = 0; i < 15_000; i++)
                    sb.Append("||ad").Append(i).Append(".bench.test^\n");
                File.WriteAllText(Path.Combine(listsDir, "adguard-dns.txt"), sb.ToString(), new UTF8Encoding(false));

                var enabled = runtime.Enable("adblock", confirmedByUser: true);
                Assert.True(enabled.Ok, enabled.Message);

                // Ждём завершения фонового EnsureUpToDate до 10 с и проверяем поток его лога.
                var deadline = DateTime.UtcNow.AddSeconds(10);
                (int ThreadId, string Message) buildLog = default;
                while (DateTime.UtcNow < deadline)
                {
                    buildLog = logs.FirstOrDefault(x =>
                        x.Message.Contains("собран rule_set", StringComparison.Ordinal) ||
                        x.Message.Contains("rule_set актуален", StringComparison.Ordinal));
                    if (buildLog.Message is not null)
                        break;
                    Thread.Sleep(25);
                }

                Assert.NotNull(buildLog.Message);
                Assert.NotEqual(uiThreadId, buildLog.ThreadId);

                runtime.ShutdownAll();
            });
        }
        finally
        {
            CustomDnsResolvers.SetDnsEngineRequired("adblock", false);
            TryDelete(temp);
        }
    }

    private static void AssertSingBoxCheckPasses(string singBoxExe, string configPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = singBoxExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("check");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(configPath);

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        Assert.True(proc.WaitForExit(15_000), "sing-box check не завершился за 15 с.");
        Assert.True(proc.ExitCode == 0, $"sing-box check вернул {proc.ExitCode}: {stdout} {stderr}");
    }

    [Fact]
    public async Task Compiler_FetchSourcesFallsBackToJsDelivrMirror()
    {
        var temp = CreateTempDir();
        try
        {
            var settings = new AdBlockSettings
            {
                Enabled = true,
                Sources =
                [
                    new AdBlockSource
                    {
                        Id = "oisd-small",
                        Name = "OISD Small",
                        Url = "https://raw.githubusercontent.com/sjhgvr/oisd/main/domainswild2_small.txt",
                        Enabled = true,
                        BuiltIn = true,
                    },
                ],
            }.Normalize();

            // Normalize обязан подставить встроенные резервные URL для старых settings.json без FallbackUrls.
            Assert.NotNull(settings.Sources[0].FallbackUrls);
            Assert.Contains(settings.Sources[0].FallbackUrls!, u => u.Contains("cdn.jsdelivr.net", StringComparison.OrdinalIgnoreCase));

            var requested = new List<string>();
            using var http = new HttpClient(new StubHttpHandler(req =>
            {
                requested.Add(req.RequestUri!.AbsoluteUri);
                if (req.RequestUri!.Host == "cdn.jsdelivr.net")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("||ads.example.net^\n", Encoding.UTF8),
                    };
                }

                throw new HttpRequestException("raw.githubusercontent.com blocked");
            }));

            var compiler = new AdBlockCompiler();
            var (updated, succeeded, failed, _, preParsed) = await compiler.FetchSourcesAsync(temp, settings, http);

            Assert.Equal(1, succeeded);
            Assert.Equal(0, failed);
            Assert.Null(updated.Sources[0].LastError);
            Assert.Contains("ads.example.net", preParsed["oisd-small"].Blocked);
            Assert.True(requested.Count >= 2);
            Assert.Contains(requested, u => u.StartsWith("https://raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(requested, u => u.StartsWith("https://cdn.jsdelivr.net/", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDelete(temp);
        }
    }

    [Fact]
    public void RebuildAllowlistOnly_LoadsDiskIndexFirst_PreservingListExceptions()
    {
        var temp = CreateTempDir();
        try
        {
            var settings = new AdBlockSettings
            {
                Enabled = true,
                Sources =
                [
                    new AdBlockSource { Id = "custom", Name = "Custom", Url = "https://example.test/list.txt", Enabled = true },
                ],
                Exceptions = ["manual.example"],
                CustomBlocked = [],
            };

            var listsDir = Path.Combine(temp, "lists");
            Directory.CreateDirectory(listsDir);
            File.WriteAllText(
                Path.Combine(listsDir, "custom.txt"),
                "||ads.example^\n@@||safe.ads.example^\n",
                new UTF8Encoding(false));

            var first = new AdBlockCompiler();
            first.RebuildAll(temp, settings);

            // Новый экземпляр компилятора (как после перезапуска окна без предварительного RebuildAll):
            // RebuildAllowlistOnly должен сперва подгрузить индекс с диска и сохранить @@||safe.ads.example^.
            var fresh = new AdBlockCompiler();
            fresh.RebuildAllowlistOnly(temp, settings with { Exceptions = ["manual.example", "other.example"] });

            var allowJson = File.ReadAllText(Path.Combine(temp, "adblock-allow.json"), Encoding.UTF8);
            Assert.Contains("safe.ads.example", allowJson);
            Assert.Contains("other.example", allowJson);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    [Fact]
    public async Task FetchSourcesAsync_RejectsRedirectToPrivateLoopbackHost()
    {
        var temp = CreateTempDir();
        try
        {
            var settings = new AdBlockSettings
            {
                Enabled = true,
                Sources =
                [
                    new AdBlockSource { Id = "custom", Name = "Custom", Url = "https://lists.example.test/list.txt", Enabled = true },
                ],
            };

            var requested = new List<string>();
            using var http = new HttpClient(new StubHttpHandler(req =>
            {
                requested.Add(req.RequestUri!.ToString());
                var resp = new HttpResponseMessage(System.Net.HttpStatusCode.Found);
                resp.Headers.Location = new Uri("https://127.0.0.1:8443/internal");
                return resp;
            }));

            var compiler = new AdBlockCompiler();
            var (updated, succeeded, failed, _, _) = await compiler.FetchSourcesAsync(temp, settings, http);

            Assert.Equal(0, succeeded);
            Assert.Equal(1, failed);
            Assert.Single(requested);
            Assert.NotNull(updated.Sources[0].LastError);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    [Fact]
    public async Task Parser_SkipsPortSpecificAdGuardRule_And_FetchSourcesTimesOutStalledStream()
    {
        // Портовые правила ||site.example:8080^ не должны превращаться в полный DNS-бан домена.
        var parsed = AdBlockListParser.ParseFilterText("||site.example:8080^\n||ads.example^\n");
        Assert.DoesNotContain("site.example", parsed.Blocked);
        Assert.Contains("ads.example", parsed.Blocked);

        var temp = CreateTempDir();
        var prevStall = AdBlockCompiler.ReadStallTimeout;
        try
        {
            AdBlockCompiler.ReadStallTimeout = TimeSpan.FromMilliseconds(200);
            var settings = new AdBlockSettings
            {
                Enabled = true,
                Sources =
                [
                    new AdBlockSource { Id = "stall", Name = "Stall", Url = "https://lists.example.test/stall.txt", Enabled = true },
                ],
            };

            using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new HangingBodyStream()),
            }));

            var compiler = new AdBlockCompiler();
            var sw = Stopwatch.StartNew();
            var (updated, succeeded, failed, _, _) = await compiler.FetchSourcesAsync(temp, settings, http);
            sw.Stop();

            Assert.Equal(0, succeeded);
            Assert.Equal(1, failed);
            Assert.NotNull(updated.Sources[0].LastError);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Зависший поток ждал слишком долго: {sw.Elapsed}");
        }
        finally
        {
            AdBlockCompiler.ReadStallTimeout = prevStall;
            TryDelete(temp);
        }
    }

    private sealed class HangingBodyStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NetZapret.sln")))
            dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException("Не найден корень репозитория NetZapret.sln.");
    }

    private static string? TryFindSingBoxExe()
    {
        var root = FindRepoRoot();
        var inBuild = Path.Combine(root, "build", "engines", "sing-box", "sing-box.exe");
        if (File.Exists(inBuild))
            return inBuild;

        var toolsDir = Path.Combine(root, "tools");
        if (Directory.Exists(toolsDir))
        {
            var found = Directory.EnumerateFiles(toolsDir, "sing-box.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (found is not null)
                return found;
        }

        return null;
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "nz-adblock-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static T AwaitOnSta<T>(Task<T> task)
    {
        if (SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }

        return task.GetAwaiter().GetResult();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
        }
    }
}

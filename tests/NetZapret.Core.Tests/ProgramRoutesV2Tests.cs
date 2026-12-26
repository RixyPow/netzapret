using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Покрытие реворка маршрутов по программам (17.12): единое правило <see cref="MatchKind.Process"/>,
/// одноразовая миграция, <c>winws2 --applist</c>, регистронезависимый <c>process_path_regex</c>
/// и гибридный выборочный захват без полного перехвата TUN.
/// </summary>
public sealed class ProgramRoutesV2Tests : IDisposable
{
    private readonly string _dir;

    public ProgramRoutesV2Tests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nz-progr-v2-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch { }
    }

    private string FileIn(string name) => Path.Combine(_dir, name);

    private static ProxyServer SampleServer()
    {
        Assert.True(ProxyUriParser.TryParse("trojan://secret@node.example.com:443?sni=node.example.com#EU", out var server, out _));
        return server!;
    }

    [Fact]
    public void Migration_unifies_bypass_and_unambiguous_folders_and_preserves_mixed_and_proxy_lists()
    {
        var settingsPath = FileIn("netzapret.json");
        var rulesPath = FileIn("rules.user.yaml");

        new AppSettings
        {
            TunnelBypassPrograms = ["uTorrent.exe"],
            ProgramRoutes =
            [
                new ProgramRoute("GameDirect.exe", AutoFill: true),
                new ProgramRoute("GameDesync.exe", AutoFill: false),
                new ProgramRoute("GameVpn.exe", AutoFill: true),
                new ProgramRoute("GameOff.exe", AutoFill: true),
                new ProgramRoute("GameMixed.exe", AutoFill: true),
            ],
            ProgramRoutesV2Migrated = null,
            RemovedProgramRules = ["OldGame.exe"],
        }.Save(settingsPath);

        // Создаём файлы списков для GameVpn.exe и GameMixed.exe.
        ProgramRoutes.EnsureLists("GameVpn.exe", _dir);
        File.AppendAllText(Path.Combine(_dir, ProgramRoutes.DomainsPath("GameVpn.exe").Replace('/', Path.DirectorySeparatorChar)), "api.gamevpn.example\n");
        File.AppendAllText(Path.Combine(_dir, ProgramRoutes.AddressesPath("GameVpn.exe").Replace('/', Path.DirectorySeparatorChar)), "198.51.100.0/24\n");

        var rules = UserRulesFile.Load(rulesPath);
        // GameDirect: домены direct, адреса off → direct
        rules.Set(MatchKind.HostList, ProgramRoutes.DomainsPath("GameDirect.exe"), RoutingMode.Direct);
        rules.SetOff(MatchKind.HostList, ProgramRoutes.AddressesPath("GameDirect.exe"));
        // GameDesync: оба desync, рецепт на доменах → desync + рецепт
        rules.Set(MatchKind.HostList, ProgramRoutes.DomainsPath("GameDesync.exe"), RoutingMode.Desync, recipe: "tls-multisplit-sni");
        rules.Set(MatchKind.HostList, ProgramRoutes.AddressesPath("GameDesync.exe"), RoutingMode.Desync);
        // GameVpn: оба proxy в пул → proxy + сервер + сохранение списков на диске
        rules.Set(MatchKind.HostList, ProgramRoutes.DomainsPath("GameVpn.exe"), RoutingMode.Proxy, server: "pool:games");
        rules.Set(MatchKind.HostList, ProgramRoutes.AddressesPath("GameVpn.exe"), RoutingMode.Proxy, server: "pool:games");
        // GameOff: оба off → process off
        rules.SetOff(MatchKind.HostList, ProgramRoutes.DomainsPath("GameOff.exe"));
        rules.SetOff(MatchKind.HostList, ProgramRoutes.AddressesPath("GameOff.exe"));
        // GameMixed: домены proxy, адреса direct → остаётся папкой
        rules.Set(MatchKind.HostList, ProgramRoutes.DomainsPath("GameMixed.exe"), RoutingMode.Proxy);
        rules.Set(MatchKind.HostList, ProgramRoutes.AddressesPath("GameMixed.exe"), RoutingMode.Direct);
        rules.Save();

        var result = ProgramRoutesMigration.MigrateOnce(settingsPath, rulesPath);

        Assert.True(result.AnyChanged);
        Assert.Equal(["uTorrent.exe"], result.MigratedBypass);
        Assert.Contains("GameDirect.exe", result.MigratedFolders);
        Assert.Contains("GameDesync.exe", result.MigratedFolders);
        Assert.Contains("GameVpn.exe", result.MigratedFolders);
        Assert.Contains("GameOff.exe", result.MigratedFolders);
        Assert.Equal(["GameMixed.exe"], result.KeptMixed);

        var updatedSettings = AppSettings.Load(settingsPath);
        Assert.True(updatedSettings.ProgramRoutesV2Migrated);
        Assert.True(updatedSettings.ProgramRulesRemoved);
        Assert.Null(updatedSettings.RemovedProgramRules);
        Assert.Empty(updatedSettings.TunnelBypassPrograms);

        var updatedRules = UserRulesFile.Load(rulesPath);
        UserRuleEntry FindProc(string name) =>
            Assert.Single(updatedRules.Entries, e => e.Match == MatchKind.Process && string.Equals(e.Value, name, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(RoutingMode.Direct, FindProc("uTorrent.exe").Mode);
        Assert.Equal(RoutingMode.Direct, FindProc("GameDirect.exe").Mode);

        var desyncProc = FindProc("GameDesync.exe");
        Assert.Equal(RoutingMode.Desync, desyncProc.Mode);
        Assert.Equal("tls-multisplit-sni", desyncProc.Recipe);

        var vpnProc = FindProc("GameVpn.exe");
        Assert.Equal(RoutingMode.Proxy, vpnProc.Mode);
        Assert.Equal("pool:games", vpnProc.Server);
        // Выученные списки GameVpn.exe сохранились на диске.
        Assert.Equal(["api.gamevpn.example"], ProgramRoutes.Entries(ProgramRoutes.DomainsPath("GameVpn.exe"), _dir));
        Assert.Equal(["198.51.100.0/24"], ProgramRoutes.Entries(ProgramRoutes.AddressesPath("GameVpn.exe"), _dir));

        var offProc = FindProc("GameOff.exe");
        Assert.True(offProc.Off);

        // Смешанная папка осталась нетронутой.
        Assert.DoesNotContain(updatedRules.Entries, e => e.Match == MatchKind.Process && e.Value == "GameMixed.exe");
        Assert.True(ProgramRoutes.HasLegacyLists(updatedRules.Entries, "GameMixed.exe"));

        // Повторный запуск ничего не делает.
        var second = ProgramRoutesMigration.MigrateOnce(settingsPath, rulesPath);
        Assert.False(second.AnyChanged);
        Assert.Empty(second.KeptMixed);
    }

    [Fact]
    public void WinwsCommandLine_builds_applist_direct_shield_and_recipe_profile_without_ramp()
    {
        var preset = new ZapretPreset
        {
            Name = "TestPreset",
            FilePath = FileIn("preset.txt"),
            GlobalArguments =
            [
                "--ctrack-disable=0",
                "--wf-tcp-out=80,443-65535",
                "--wf-udp-out=443-65535",
            ],
            Sections =
            [
                new ZapretSection
                {
                    Name = "YouTube",
                    HostListPaths = ["lists/youtube.txt"],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["multisplit:pos=1"],
                    RawArguments =
                    [
                        "--name=YouTube",
                        "--filter-tcp=443",
                        "--hostlist=lists/youtube.txt",
                        "--lua-desync=multisplit:pos=1",
                    ],
                },
                new ZapretSection
                {
                    Name = "Узлы видео Google",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["nz_first2:syn:scale=1"],
                    RawArguments =
                    [
                        "--name=Узлы видео Google",
                        "--filter-tcp=443",
                        "--ipset-ip=74.125.0.0/16",
                        "--lua-desync=nz_first2:syn:scale=1",
                    ],
                },
            ],
        };

        var appDir = Path.Combine(_dir, "desync-apps");
        var processConfig = WinwsCommandLine.WriteProcessLists(
            directPrograms: ["uTorrent.exe", @"C:\Apps\Diablo IV.exe"],
            byRecipe:
            [
                ("pass-recipe", ["pass"], ["PassApp.exe"]),
                ("split-sni", ["multisplit:pos=1,midsld"], ["MyGame.exe"]),
            ],
            directory: appDir);

        Assert.True(processConfig.HasDirect);
        var directLines = File.ReadAllLines(processConfig.DirectAppListPath!);
        Assert.Contains("uTorrent.exe", directLines);
        Assert.Contains("Diablo IV.exe", directLines);
        Assert.Contains("PassApp.exe", directLines);
        var recipeProfile = Assert.Single(processConfig.Profiles);
        Assert.Equal("split-sni", recipeProfile.Name);

        var excludePath = FileIn("exclude.txt");
        File.WriteAllText(excludePath, "bank.ru\n");

        var args = WinwsCommandLine.Build(
            preset,
            excludeList: excludePath,
            processDesync: processConfig);

        // Глобальные --applist с @file и прямыми слэшами.
        Assert.Contains(args, a => a.StartsWith("--applist=nz_app_direct:@", StringComparison.Ordinal) && !a.Contains('\\'));
        Assert.Contains(args, a => a.StartsWith("--applist=nz_app_r0:@", StringComparison.Ordinal) && !a.Contains('\\'));

        // Программный щит — самый первый профиль, раньше доменного щита и без --filter-tcp / --lua-desync.
        int appDirectAt = args.ToList().IndexOf("--filter-applist=nz_app_direct");
        int domainShieldAt = args.ToList().IndexOf("--name=NetZapret: не трогать");
        int appRecipeAt = args.ToList().IndexOf("--filter-applist=nz_app_r0");
        int youtubeAt = args.ToList().IndexOf("--name=YouTube");

        Assert.True(appDirectAt > 0 && appDirectAt < domainShieldAt, "Программный щит должен стоять раньше доменного щита.");
        Assert.True(appRecipeAt > domainShieldAt && appRecipeAt < youtubeAt, "Профиль рецепта программы должен стоять после щита и выше секций пресета.");

        // Проверяем границы профиля программного щита: в нём нет --filter-tcp, --filter-udp, --lua-desync и ramp.
        var firstNew = args.ToList().IndexOf("--new");
        var directProfileSlice = args.Take(firstNew).ToList();
        Assert.DoesNotContain(directProfileSlice, a => a.StartsWith("--filter-tcp", StringComparison.Ordinal));
        Assert.DoesNotContain(directProfileSlice, a => a.StartsWith("--filter-udp", StringComparison.Ordinal));
        Assert.DoesNotContain(directProfileSlice, a => a.StartsWith("--lua-desync=", StringComparison.Ordinal));

        // Проверяем профиль рецепта программы: есть --filter-tcp=*, --ipset-exclude=lists/ipset-ru.txt, нет --hostlist-exclude и нет ramp.
        int recipeNewStart = args.ToList().LastIndexOf("--new", appRecipeAt);
        int recipeNewEnd = args.ToList().IndexOf("--new", appRecipeAt);
        var recipeSlice = args.Skip(recipeNewStart + 1).Take(recipeNewEnd - recipeNewStart - 1).ToList();
        Assert.Contains("--filter-tcp=*", recipeSlice);
        Assert.Contains("--ipset-exclude=lists/ipset-ru.txt", recipeSlice);
        Assert.Contains("--out-range=-d8", recipeSlice);
        Assert.Contains("--lua-desync=multisplit:pos=1,midsld", recipeSlice);
        Assert.DoesNotContain(recipeSlice, a => a.StartsWith("--hostlist-exclude", StringComparison.Ordinal));
        Assert.DoesNotContain(ScaleRamp.Step, recipeSlice);

        // При этом обычная TCP-секция YouTube по-прежнему получает ScaleRamp!
        Assert.Contains(ScaleRamp.Step, args);

        // WinwsOptimizer сохраняет --applist= в глобалах, пустой щит и профиль рецепта.
        var optArgs = args.ToList();
        var summary = WinwsOptimizer.Apply(optArgs, zapretRoot: null);
        Assert.Contains(optArgs, a => a.StartsWith("--applist=nz_app_direct:@", StringComparison.Ordinal));
        Assert.Contains("--filter-applist=nz_app_direct", optArgs);
        Assert.Contains("--filter-applist=nz_app_r0", optArgs);
    }

    [Fact]
    public void WinwsCommandLine_skips_applist_when_preset_disables_conntrack()
    {
        var preset = new ZapretPreset
        {
            Name = "NoCtrack",
            FilePath = FileIn("noctrack.txt"),
            GlobalArguments = ["--ctrack-disable=1", "--wf-tcp-out=443"],
            Sections = [],
        };

        var directFile = FileIn("apps-direct.txt");
        File.WriteAllText(directFile, "uTorrent.exe\n");

        var args = WinwsCommandLine.Build(preset, processDesync: new ProcessDesyncConfig { DirectAppListPath = directFile });

        Assert.True(WinwsCommandLine.HasConntrackDisabled(preset));
        Assert.DoesNotContain(args, a => a.StartsWith("--applist=", StringComparison.Ordinal));
        Assert.DoesNotContain(args, a => a.StartsWith("--filter-applist=", StringComparison.Ordinal));
    }

    [Fact]
    public void SingBox_hybrid_process_proxy_captures_lists_in_narrow_tun_and_routes_only_that_process()
    {
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Desync,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Process, Value = "Diablo IV.exe", Mode = RoutingMode.Proxy, Source = RuleSource.User },
                new RoutingRule { Match = MatchKind.Process, Value = "Browser.exe", Mode = RoutingMode.Desync, Source = RuleSource.User },
                new RoutingRule { Match = MatchKind.Domain, Value = "*.ru", Mode = RoutingMode.Direct, Source = RuleSource.Base },
            ],
        };

        var compiled = new SingBoxConfigCompiler().Compile(ruleSet, [SampleServer()], new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            DnsServerAddresses = ["8.8.8.8/32"],
            HybridProcessCaptureDomains = ["game-api.example.com", "bank.ru"],
            HybridProcessCaptureAddresses = ["198.51.100.0/24"],
        });

        using var doc = JsonDocument.Parse(compiled.Json);
        var root = doc.RootElement;

        // 1. TUN остаётся узким (route_address присутствует) и включает адреса гибридной программы.
        var tun = root.GetProperty("inbounds")[0];
        var routeAddresses = tun.GetProperty("route_address").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("198.51.100.0/24", routeAddresses);
        Assert.DoesNotContain("0.0.0.0/0", routeAddresses);

        // 2. DNS: *.ru получает remote ДО fake для game-api.example.com, и HTTPS/SVCB подавлены.
        var dnsRules = root.GetProperty("dns").GetProperty("rules").EnumerateArray().ToList();
        int ruDnsAt = dnsRules.FindIndex(r =>
            r.TryGetProperty("server", out var srv) && srv.GetString() == "remote"
            && r.TryGetProperty("domain_suffix", out var ds) && ds.EnumerateArray().Any(x => x.GetString() == "ru"));
        int gameFakeAt = dnsRules.FindIndex(r =>
            r.TryGetProperty("server", out var srv) && srv.GetString() == "fake"
            && r.TryGetProperty("domain_suffix", out var ds) && ds.EnumerateArray().Any(x => x.GetString() == "game-api.example.com"));

        Assert.True(ruDnsAt >= 0 && gameFakeAt >= 0 && ruDnsAt < gameFakeAt);

        // 3. route.rules: Browser.exe → direct раньше всего; Diablo IV.exe → auto по process_path_regex
        // (с неэкранированным пробелом для Go RE2); game-api.example.com НЕ забирает другие процессы в VPN!
        var routeRules = root.GetProperty("route").GetProperty("rules").EnumerateArray().ToList();
        Assert.Contains(routeRules, r =>
            r.TryGetProperty("outbound", out var ob) && ob.GetString() == "direct"
            && r.TryGetProperty("process_path_regex", out var rx)
            && rx.EnumerateArray().Any(x => x.GetString() == @"(?i)(^|[/\\])Browser\.exe$"));
        Assert.Contains(routeRules, r =>
            r.TryGetProperty("outbound", out var ob) && ob.GetString() == "auto"
            && r.TryGetProperty("process_path_regex", out var rx)
            && rx.EnumerateArray().Any(x => x.GetString() == @"(?i)(^|[/\\])Diablo IV\.exe$"));
        Assert.DoesNotContain(routeRules, r =>
            r.TryGetProperty("outbound", out var ob) && ob.GetString() == "auto"
            && r.TryGetProperty("domain_suffix", out var ds)
            && ds.EnumerateArray().Any(x => x.GetString() == "game-api.example.com"));

        // 4. Реальная проверка конфига движком sing-box.
        var check = SingBoxCheck.Run(compiled.Json);
        Assert.True(check.Ok, check.Said);
    }

    [Fact]
    public void ProgramRouteLearner_learns_only_for_hybrid_proxy_process_and_not_direct_or_desync()
    {
        var basePath = FileIn("rules.yaml");
        var userPath = FileIn("rules.user.yaml");
        var settingsPath = FileIn("netzapret.json");

        File.WriteAllText(basePath, "mode: selective\ndefault:\n  mode: desync\nrules: []\n");

        new AppSettings
        {
            RulesPath = basePath,
            Mode = OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            SubscriptionUrl = "https://sub.example.invalid/feed",
        }.Save(settingsPath);

        ProgramRoutes.AddProcess("ProxyGame.exe", settingsPath, userPath, off: false, mode: RoutingMode.Proxy, root: _dir);
        ProgramRoutes.AddProcess("DirectApp.exe", settingsPath, userPath, off: false, mode: RoutingMode.Direct, root: _dir);
        ProgramRoutes.AddProcess("DesyncApp.exe", settingsPath, userPath, off: false, mode: RoutingMode.Desync, recipe: "multisplit", root: _dir);

        var settings = AppSettings.Load(settingsPath);
        var engine = RuleSetLoader.LoadFor(settings, userPath: userPath);
        var learner = new ProgramRouteLearner(settingsPath, _dir, rulesPath: userPath);

        var proxyConn = new ConnectionEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            Protocol = ProtocolKind.Tcp,
            ExecutablePath = @"C:\Games\ProxyGame.exe",
            RemoteAddress = System.Net.IPAddress.Parse("203.0.113.10"),
            Hostname = "matchmaking.proxygame.example",
            RemotePort = 443,
        };
        var directConn = proxyConn with { ExecutablePath = @"C:\Apps\DirectApp.exe", Hostname = "direct.example" };
        var desyncConn = proxyConn with { ExecutablePath = @"C:\Apps\DesyncApp.exe", Hostname = "desync.example" };

        Assert.NotNull(learner.Observe(proxyConn, engine.Evaluate(proxyConn)));
        Assert.Null(learner.Observe(directConn, engine.Evaluate(directConn)));
        Assert.Null(learner.Observe(desyncConn, engine.Evaluate(desyncConn)));

        Assert.Equal(["matchmaking.proxygame.example"], ProgramRoutes.Entries(ProgramRoutes.DomainsPath("ProxyGame.exe"), _dir));
    }

    [Fact]
    public void Doctor_warns_on_ctrack_disable_and_sites_capture_for_process_rules()
    {
        var settings = new AppSettings
        {
            Mode = OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            Capture = CaptureWidth.Sites,
        };

        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Desync,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Process, Value = "Game.exe", Mode = RoutingMode.Desync, Recipe = "tls-multisplit-sni", Source = RuleSource.User },
            ],
        };

        var badPreset = new ZapretPreset
        {
            Name = "NoCtrack",
            FilePath = FileIn("p.txt"),
            GlobalArguments = ["--ctrack-disable=1"],
            Sections = [],
        };

        var checks = Doctor.CheckProcessRules(settings, ruleSet, badPreset);

        Assert.Contains(checks, c => c.Level == DoctorLevel.Warn && c.Text.Contains("--ctrack-disable", StringComparison.Ordinal));
        Assert.Contains(checks, c => c.Level == DoctorLevel.Warn && c.Text.Contains("Только сайты", StringComparison.Ordinal));
    }

    [Fact]
    public void UdpRecipe_roundtrips_in_user_rules_share_and_route_bundles()
    {
        var rulesPath = FileIn("rules.user.yaml");
        var settingsPath = FileIn("netzapret.json");
        var bundlePath = FileIn("game-bundle.yaml");

        var rules = UserRulesFile.Load(rulesPath);
        rules.Set(MatchKind.Process, "Helldivers2.exe", RoutingMode.Desync, recipe: "tls-multisplit-sni", udpRecipe: "game-filter");
        rules.Set(MatchKind.Domain, "*.example.org", RoutingMode.Desync, recipe: "tls-multisplit-sni", udpRecipe: "game-filter");
        rules.Save();

        var reloaded = UserRulesFile.Load(rulesPath);
        var proc = Assert.Single(reloaded.Entries, e => e.Match == MatchKind.Process);
        Assert.Equal("game-filter", proc.UdpRecipe);
        Assert.Equal("tls-multisplit-sni", proc.Recipe);

        // На доменных правилах udp_recipe не хранится.
        var dom = Assert.Single(reloaded.Entries, e => e.Match == MatchKind.Domain);
        Assert.Null(dom.UdpRecipe);

        // RulesShare видит смену только UdpRecipe.
        var modified = reloaded.Entries.Select(e =>
            e.Match == MatchKind.Process ? e with { UdpRecipe = "game-udp-stun" } : e).ToList();
        var diff = RulesShare.Compare(reloaded.Entries, modified);
        var change = Assert.Single(diff.Changed);
        Assert.Contains("game-filter", RulesShare.Describe(change.Before, change.After), StringComparison.Ordinal);
        Assert.Contains("game-udp-stun", RulesShare.Describe(change.Before, change.After), StringComparison.Ordinal);

        // RouteBundles экспортирует, читает и применяет udp_recipe.
        var settings = AppSettings.Fresh;
        settings.Save(settingsPath);
        var bundle = RouteBundles.Export([(MatchKind.Process, "Helldivers2.exe")], folder: null, reloaded, settings, _dir);
        Assert.Equal("game-filter", Assert.Single(bundle.Routes).UdpRecipe);

        RouteBundles.Write(bundle, bundlePath);
        var readBack = RouteBundles.Read(bundlePath);
        Assert.Equal("game-filter", Assert.Single(readBack.Routes).UdpRecipe);

        var targetRulesPath = FileIn("rules.target.yaml");
        var targetSettingsPath = FileIn("settings.target.json");
        AppSettings.Fresh.Save(targetSettingsPath);
        var plan = RouteBundles.Plan(readBack, UserRulesFile.Load(targetRulesPath), AppSettings.Fresh, _dir);
        Assert.Equal(RouteImportAction.Add, Assert.Single(plan.Steps).Action);

        RouteBundles.Apply(plan, targetRulesPath, targetSettingsPath, _dir, backupFolder: FileIn("backup"));
        var imported = Assert.Single(UserRulesFile.Load(targetRulesPath).Entries, e => e.Match == MatchKind.Process);
        Assert.Equal("game-filter", imported.UdpRecipe);
        Assert.Equal("tls-multisplit-sni", imported.Recipe);

        // Смена режима на Direct очищает udp_recipe.
        reloaded.Set(MatchKind.Process, "Helldivers2.exe", RoutingMode.Direct);
        reloaded.Save();
        var afterDirect = Assert.Single(UserRulesFile.Load(rulesPath).Entries, e => e.Match == MatchKind.Process);
        Assert.Null(afterDirect.UdpRecipe);
        Assert.Null(afterDirect.Recipe);
    }

    [Fact]
    public void WinwsCommandLine_builds_targeted_game_filter_widens_ports_and_deduplicates_blobs()
    {
        var preset = new ZapretPreset
        {
            Name = "NarrowPreset",
            FilePath = FileIn("narrow.txt"),
            GlobalArguments =
            [
                "--lua-init=@lua/zapret-lib.lua",
                "--wf-tcp-out=80,443",
                "--wf-udp-out=443",
                "--name=FirstSection",
                "--filter-tcp=443",
                "--hostlist=lists/zapret-moe.txt",
                "--lua-desync=multisplit:pos=1",
            ],
            Sections =
            [
                new ZapretSection
                {
                    Name = "YouTube",
                    HostListPaths = ["lists/youtube.txt"],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["multisplit:pos=1"],
                    RawArguments =
                    [
                        "--name=YouTube",
                        "--filter-tcp=443",
                        "--hostlist=lists/youtube.txt",
                        "--lua-desync=multisplit:pos=1",
                    ],
                },
            ],
        };

        var gfRecipe = UdpRecipeCatalog.Find(UdpRecipeCatalog.GameFilterId)!;
        var appDir = Path.Combine(_dir, "apps-gf");
        var processConfig = WinwsCommandLine.WriteProcessLists(
            directPrograms: [],
            byRecipe: [("split-sni", ["multisplit:pos=1,midsld"], ["GameB.exe"])],
            directory: appDir,
            byUdpRecipe:
            [
                (gfRecipe, IncludeGameFilterTcp: true, ["GameA.exe"], WithQuicUpgrade: false),
                (gfRecipe, IncludeGameFilterTcp: false, ["GameB.exe"], WithQuicUpgrade: false),
            ]);

        // gf-tcp.txt — только GameA.exe (у GameB свой TCP-рецепт), udp-game-filter.txt — обе игры.
        var gfTcpProfile = Assert.Single(processConfig.UdpProfiles, p => p.IsGameFilterTcp);
        var gfUdpProfile = Assert.Single(processConfig.UdpProfiles, p => !p.IsGameFilterTcp && p.RecipeId == UdpRecipeCatalog.GameFilterId);
        Assert.Equal(["GameA.exe"], File.ReadAllLines(gfTcpProfile.AppListPath));
        Assert.Equal(["GameA.exe", "GameB.exe"], File.ReadAllLines(gfUdpProfile.AppListPath));

        // Даже при узком перехвате CaptureWidth.Sites порты 1024-65535 расширяются автоматически.
        var args = WinwsCommandLine.Build(
            preset,
            gameFilter: false,
            capture: CaptureWidth.Sites,
            processDesync: processConfig);

        Assert.Contains(args, a => a.StartsWith("--wf-tcp-out=", StringComparison.Ordinal) && GameFilter.Covers(a["--wf-tcp-out=".Length..]));
        Assert.Contains(args, a => a.StartsWith("--wf-udp-out=", StringComparison.Ordinal) && GameFilter.Covers(a["--wf-udp-out=".Length..]));
        Assert.Contains("--name=NetZapret: программа (Game Filter TCP)", args);
        Assert.Contains("--name=NetZapret: программа (Game Filter)", args);
        Assert.Contains("--filter-tcp=1024-65535", args);
        Assert.Contains("--filter-udp=1024-65535", args);
        Assert.Contains("--ipset-exclude=lists/ipset-exclude.txt", args);
        Assert.Contains("--ipset-exclude=lists/ipset-ru.txt", args);

        // zapret-antidpi.lua добавляется строго ПОСЛЕ уже имеющегося zapret-lib.lua.
        int libIdx = args.ToList().FindIndex(a => a.EndsWith("zapret-lib.lua", StringComparison.OrdinalIgnoreCase));
        int antidpiIdx = args.ToList().FindIndex(a => a.EndsWith("zapret-antidpi.lua", StringComparison.OrdinalIgnoreCase));
        Assert.True(libIdx >= 0 && antidpiIdx > libIdx);

        // При совмещении с глобальным GameFilter ни один --blob= не дублируется.
        var combined = WinwsCommandLine.Build(
            preset,
            gameFilter: true,
            capture: CaptureWidth.Sites,
            processDesync: processConfig);

        Assert.Single(combined, a => a.StartsWith("--blob=nz_game_stun:", StringComparison.OrdinalIgnoreCase));
        Assert.Single(combined, a => a.StartsWith("--blob=nz_game_tls:", StringComparison.OrdinalIgnoreCase));
        Assert.Single(combined, a => a.StartsWith("--blob=nz_game_udp:", StringComparison.OrdinalIgnoreCase));
        Assert.Single(combined, a => a.EndsWith("zapret-antidpi.lua", StringComparison.OrdinalIgnoreCase));

        // WinwsOptimizer сохраняет все нужные блобы и программные профили.
        var optArgs = combined.ToList();
        WinwsOptimizer.Apply(optArgs, zapretRoot: null);
        Assert.Contains(optArgs, a => a.StartsWith("--blob=nz_game_udp:", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("--name=NetZapret: программа (Game Filter TCP)", optArgs);
        Assert.Contains("--name=NetZapret: программа (Game Filter)", optArgs);
    }

    [Fact]
    public void WinwsCommandLine_builds_udp_pass_shield_all_recipes_and_tcp_pass_with_active_udp()
    {
        var preset = new ZapretPreset
        {
            Name = "FullPreset",
            FilePath = FileIn("full.txt"),
            GlobalArguments =
            [
                "--lua-init=@lua/zapret-lib.lua",
                "--lua-init=@lua/zapret-antidpi.lua",
                "--lua-init=@lua/nz-quic-upgrade.lua",
                "--wf-tcp-out=80,443",
                "--wf-udp-out=443",
                "--name=First",
                "--filter-tcp=443",
                "--hostlist=lists/zapret-moe.txt",
                "--lua-desync=multisplit:pos=1",
            ],
            Sections =
            [
                new ZapretSection
                {
                    Name = "Discord",
                    HostListPaths = ["lists/discord.txt"],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["multisplit:pos=1"],
                    RawArguments =
                    [
                        "--name=Discord",
                        "--filter-tcp=443",
                        "--hostlist=lists/discord.txt",
                        "--lua-desync=multisplit:pos=1",
                    ],
                },
            ],
        };

        var appDir = Path.Combine(_dir, "apps-all-udp");
        var processConfig = WinwsCommandLine.WriteProcessLists(
            directPrograms: ["DirectApp.exe"],
            byRecipe:
            [
                // TcpPassGame имеет активный UDP-рецепт — нельзя склеивать в direct.txt!
                // PlainPassApp не имеет UDP-рецепта — склеивается в direct.txt.
                ("pass", ["pass"], ["TcpPassGame.exe", "PlainPassApp.exe"]),
            ],
            directory: appDir,
            byUdpRecipe:
            [
                (UdpRecipeCatalog.Find("game-udp-fake")!, false, ["TcpPassGame.exe"], false),
                (UdpRecipeCatalog.Find("game-udp-ru-quic-ttl")!, false, ["FortniteClient-Win64-Shipping.exe"], false),
                (UdpRecipeCatalog.Find("game-udp-stun")!, false, ["VoiceApp.exe"], false),
                (UdpRecipeCatalog.Find("udp-udplen")!, false, ["LenGame.exe"], false),
                (UdpRecipeCatalog.Find("udp-quic")!, false, ["BrowserApp.exe"], UdpRecipeCatalog.HasQuicUpgrade(preset)),
                (UdpRecipeCatalog.Find(UdpRecipeCatalog.PassId)!, false, ["NoUdpApp.exe"], false),
            ]);

        var directLines = File.ReadAllLines(processConfig.DirectAppListPath!);
        Assert.Contains("DirectApp.exe", directLines);
        Assert.Contains("PlainPassApp.exe", directLines);
        Assert.DoesNotContain("TcpPassGame.exe", directLines);

        // TcpPassGame остался отдельным TCP-щитом.
        var tcpPassProfile = Assert.Single(processConfig.Profiles);
        Assert.Equal(["TcpPassGame.exe"], File.ReadAllLines(tcpPassProfile.AppListPath));

        var excludePath = FileIn("exclude.txt");
        File.WriteAllText(excludePath, "bank.ru\n");

        var args = WinwsCommandLine.Build(preset, excludeList: excludePath, processDesync: processConfig).ToList();

        // Порядок щитов: прямой → TCP pass → UDP pass → доменный щит.
        int directAt = args.IndexOf("--filter-applist=nz_app_direct");
        int tcpPassAt = args.IndexOf("--filter-applist=nz_app_p0");
        int udpPassAt = args.IndexOf("--filter-applist=nz_app_up0");
        int domainShieldAt = args.IndexOf("--name=NetZapret: не трогать");

        Assert.True(directAt > 0 && directAt < tcpPassAt && tcpPassAt < udpPassAt && udpPassAt < domainShieldAt);

        // TCP pass имеет --filter-tcp=*, UDP pass имеет --filter-udp=* (без --lua-desync).
        Assert.Equal("--filter-tcp=*", args[tcpPassAt - 1]);
        Assert.Equal("--filter-udp=*", args[udpPassAt - 1]);

        // QUIC получил quic_upgrade (модуль есть в пресете) и нужный blob.
        Assert.Contains("--blob=nz_prog_quic:@bin/quic_initial_www_google_com.bin", args);
        Assert.Contains("--payload=quic_initial", args);
        Assert.Contains("--lua-desync=quic_upgrade", args);
        Assert.Contains("--lua-desync=udplen:increment=2:min=64", args);
        Assert.Contains("--lua-desync=fake:blob=nz_game_stun:repeats=6:payload=all", args);
        Assert.Contains("--lua-desync=fake:blob=nz_game_udp:repeats=10:payload=all", args);
        Assert.Contains("--blob=nz_prog_ru_quic:@bin/nz-quic_initial_lemana_pro.bin", args);
        Assert.Contains("--out-range=-n2", args);
        Assert.Contains("--lua-desync=fake:blob=nz_prog_ru_quic:ip_ttl=5:ip6_ttl=5:repeats=1:payload=all", args);

        // --wf-udp-out расширен до 1024-65535, а --wf-tcp-out остался 80,443 (game-filter TCP не включался).
        Assert.Contains(args, a => a.StartsWith("--wf-udp-out=", StringComparison.Ordinal) && GameFilter.Covers(a["--wf-udp-out=".Length..]));
        Assert.Contains("--wf-tcp-out=80,443", args);

        // Сериализация/чтение ProcessDesyncLists сохраняет все UdpProfiles.
        var jsonPath = FileIn("desync-apps.json");
        ProcessDesyncLists.Write(processConfig, jsonPath);
        var loaded = ProcessDesyncLists.Read(jsonPath);
        Assert.Equal(processConfig.UdpProfiles.Count, loaded.UdpProfiles.Count);
    }

    [Fact]
    public void Doctor_checks_udp_recipes_wf_raw_unknown_id_and_sites_capture_exemption()
    {
        var settings = new AppSettings
        {
            Mode = OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            Capture = CaptureWidth.Sites,
        };

        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Desync,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Process, Value = "GameGF.exe", Mode = RoutingMode.Desync, Recipe = "tls-multisplit-sni", UdpRecipe = "game-filter", Source = RuleSource.User },
                new RoutingRule { Match = MatchKind.Process, Value = "BrokenGame.exe", Mode = RoutingMode.Desync, UdpRecipe = "no-such-udp", Source = RuleSource.User },
            ],
        };

        var rawPreset = new ZapretPreset
        {
            Name = "RawFilterPreset",
            FilePath = FileIn("raw.txt"),
            GlobalArguments = ["--wf-raw=outbound and tcp", "--ctrack-disable=1"],
            Sections = [],
        };

        var checks = Doctor.CheckProcessRules(settings, ruleSet, rawPreset);

        Assert.Contains(checks, c => c.Level == DoctorLevel.Warn && c.Text.Contains("--ctrack-disable", StringComparison.Ordinal));
        Assert.Contains(checks, c => c.Level == DoctorLevel.Warn && c.Text.Contains("--wf-raw=", StringComparison.Ordinal));
        Assert.Contains(checks, c => c.Level == DoctorLevel.Warn && c.Text.Contains("no-such-udp", StringComparison.Ordinal));
        // GameGF.exe с game-filter сам расширяет порты — ложной жалобы про «Только сайты» быть не должно.
        Assert.DoesNotContain(checks, c => c.Text.Contains("Только сайты", StringComparison.Ordinal));
    }

    [Fact]
    public void ProgramRouteLearner_ignores_unspecified_reserved_and_zero_v6_prefix()
    {
        var settingsPath = FileIn("netzapret.json");
        var rulesPath = FileIn("rules.user.yaml");
        new AppSettings
        {
            Mode = OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            WarpEnabled = true,
            ProgramRoutes = [new ProgramRoute("Game.exe", AutoFill: true)],
        }.Save(settingsPath);

        var rules = UserRulesFile.Load(rulesPath);
        rules.Set(MatchKind.Process, "Game.exe", RoutingMode.Proxy);
        rules.Save();

        var learner = new ProgramRouteLearner(settingsPath, root: _dir, rulesPath: rulesPath);

        foreach (var badIp in new[] { "0.0.0.0", "0.10.20.30", "240.0.0.5", "255.255.255.254", "::", "::2" })
        {
            var learned = learner.Observe(new ConnectionEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                Protocol = ProtocolKind.Udp,
                ExecutablePath = @"C:\Games\Game.exe",
                RemoteAddress = System.Net.IPAddress.Parse(badIp),
                RemotePort = 40000,
            });
            Assert.Null(learned);
        }

        var good = learner.Observe(new ConnectionEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            Protocol = ProtocolKind.Udp,
            ExecutablePath = @"C:\Games\Game.exe",
            RemoteAddress = System.Net.IPAddress.Parse("203.0.113.42"),
            RemotePort = 40000,
        });
        Assert.NotNull(good);
        Assert.Equal("203.0.113.0/24", good.Value);
    }
}

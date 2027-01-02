using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using NetZapret.Core;
using NetZapret.Core.PendingChanges;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;
using NetZapret.Supervisor.Orchestra;
using NetZapret.Zapret;
using NetZapret.Zapret.Orchestra;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Проверка интеграции нативного C-оркестратора <c>winws2</c>: настройки ядра,
/// каталог стратегий, сборка многослойной командной строки, SQLite-хранилище и
/// валидация реальным <c>winws2.exe --dry-run --debug=1</c> + <c>WinDivertHelperCompileFilter</c>.
/// </summary>
public sealed class OrchestraTests : IDisposable
{
    private readonly string _tempRoot;

    public OrchestraTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "nz-orch-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempRoot))
            return;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 4)
                    Thread.Sleep(150);
            }
        }
    }

    [Fact]
    public void Settings_OrchestraActive_FollowsDesyncModeAndPlatform()
    {
        var hybridPreset = new AppSettings { Mode = OperatingMode.Selective, DesyncEngine = DesyncEngineMode.Preset };
        Assert.False(hybridPreset.OrchestraActive);
        Assert.True(hybridPreset.NeedsDesync);
        Assert.Equal(hybridPreset.PresetName, hybridPreset.DescribeDesync());

        var hybridOrch = new AppSettings { Mode = OperatingMode.Selective, DesyncEngine = DesyncEngineMode.Orchestra, PresetName = null };
        Assert.Equal(OperatingSystem.IsWindows(), hybridOrch.OrchestraActive);
        Assert.Equal(OperatingSystem.IsWindows(), hybridOrch.NeedsDesync);
        if (OperatingSystem.IsWindows())
            Assert.Contains("Оркестратор", hybridOrch.DescribeDesync(), StringComparison.Ordinal);

        // В режиме «Туннель» десинк не запускается даже при выбранном оркестраторе.
        var tunnelOrch = new AppSettings
        {
            Mode = OperatingMode.ProxyStrict,
            DesyncEnabled = false,
            TunnelEnabled = true,
            DesyncEngine = DesyncEngineMode.Orchestra,
        };
        Assert.False(tunnelOrch.OrchestraActive);
        Assert.False(tunnelOrch.NeedsDesync);
    }

    [Fact]
    public void NetworkProfile_RoundTrip_PreservesOrchestraFields()
    {
        var src = new AppSettings
        {
            DesyncEngine = DesyncEngineMode.Orchestra,
            OrchestraGameUdp = true,
            OrchestraPinMediaUdp = false,
            OrchestraDirectBypass = false,
            OrchestraWindowRestore = false,
            OrchestraTorrentApps = ["qbittorrent.exe", "transmission.exe"],
        };

        var profile = NetworkProfileSettings.FromSettings(src);
        Assert.Equal(DesyncEngineMode.Orchestra, profile.DesyncEngine);
        Assert.True(profile.OrchestraGameUdp);
        Assert.False(profile.OrchestraPinMediaUdp);
        Assert.False(profile.OrchestraDirectBypass);
        Assert.False(profile.OrchestraWindowRestore);
        Assert.Equal(["qbittorrent.exe", "transmission.exe"], profile.OrchestraTorrentApps);
        if (OperatingSystem.IsWindows())
            Assert.Contains("Оркестратор", profile.Describe(rulesCount: 0), StringComparison.Ordinal);
        else
            Assert.DoesNotContain("Оркестратор", profile.Describe(rulesCount: 0), StringComparison.Ordinal);

        var applied = profile.ApplyTo(new AppSettings());
        Assert.Equal(DesyncEngineMode.Orchestra, applied.DesyncEngine);
        Assert.True(applied.OrchestraGameUdp);
        Assert.False(applied.OrchestraPinMediaUdp);
        Assert.False(applied.OrchestraDirectBypass);
        Assert.False(applied.OrchestraWindowRestore);
        Assert.Equal(["qbittorrent.exe", "transmission.exe"], applied.OrchestraTorrentApps);
    }

    [Fact]
    public void PendingChanges_TracksAndRevertsOrchestraSettings()
    {
        var running = new AppSettings
        {
            DesyncEngine = DesyncEngineMode.Preset,
            OrchestraGameUdp = false,
            OrchestraPinMediaUdp = true,
            OrchestraDirectBypass = true,
            OrchestraWindowRestore = true,
        };

        var current = running with
        {
            DesyncEngine = DesyncEngineMode.Orchestra,
            OrchestraGameUdp = true,
            OrchestraPinMediaUdp = false,
            OrchestraDirectBypass = false,
            OrchestraWindowRestore = false,
        };

        var runningSnap = new ConfigSnapshot { Settings = running };
        var currentSnap = new ConfigSnapshot { Settings = current };

        var diff = PendingChangesDiff.Compute(runningSnap, currentSnap);
        Assert.Contains(diff, i => i.Key == "desync.engine_mode");
        Assert.Contains(diff, i => i.Key == "desync.orchestra_game_udp");
        Assert.Contains(diff, i => i.Key == "desync.orchestra_pin_media_udp");
        Assert.Contains(diff, i => i.Key == "desync.orchestra_direct");
        Assert.Contains(diff, i => i.Key == "desync.orchestra_window");

        var revertedMode = PendingChangesDiff.RevertOne(runningSnap, currentSnap, "desync.engine_mode").Settings;
        Assert.Equal(DesyncEngineMode.Preset, revertedMode.DesyncEngine);
        Assert.True(revertedMode.OrchestraGameUdp);
        Assert.False(revertedMode.OrchestraPinMediaUdp);

        var revertedAll = PendingChangesDiff.RevertAll(runningSnap, currentSnap).Settings;
        Assert.Equal(DesyncEngineMode.Preset, revertedAll.DesyncEngine);
        Assert.False(revertedAll.OrchestraGameUdp);
        Assert.True(revertedAll.OrchestraPinMediaUdp);
        Assert.True(revertedAll.OrchestraDirectBypass);
        Assert.True(revertedAll.OrchestraWindowRestore);
    }

    [Fact]
    public void HomeQuickSwitches_OrchestraSwitch_TogglesCleanly()
    {
        var settings = new AppSettings { Mode = OperatingMode.Selective, DesyncEngine = DesyncEngineMode.Preset };
        var runtime = new QuickSwitchRuntime();
        var stateBefore = HomeQuickSwitches.Evaluate("desync.orchestra", settings, runtime);
        Assert.False(stateBefore.IsOn);

        bool ok1 = HomeQuickSwitches.TryToggle("desync.orchestra", settings, runtime, out var toggled, out var outcome1);
        Assert.Equal(OperatingSystem.IsWindows(), ok1 && outcome1.Applied);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(DesyncEngineMode.Orchestra, toggled.DesyncEngine);
            Assert.True(HomeQuickSwitches.Evaluate("desync.orchestra", toggled, runtime).IsOn);

            bool ok2 = HomeQuickSwitches.TryToggle("desync.orchestra", toggled, runtime, out var toggledBack, out var outcome2);
            Assert.True(ok2 && outcome2.Applied);
            Assert.Equal(DesyncEngineMode.Preset, toggledBack.DesyncEngine);
        }
    }

    [Fact]
    public void Catalog_HasUniqueIdsValidTiersAndSpecialStrategies()
    {
        var seen = new HashSet<(string, string)>();
        var validTiers = new HashSet<string> { "r", "s", "k", "e" };

        foreach (var s in OrchestraCatalog.All)
        {
            Assert.True(seen.Add((s.Pool.ToLowerInvariant(), s.Id.ToLowerInvariant())),
                $"Дубликат стратегии ({s.Pool}, {s.Id})");
            Assert.Contains(s.Tier, validTiers);
            Assert.NotEmpty(s.Steps);
            Assert.False(string.IsNullOrWhiteSpace(s.Title));
            Assert.DoesNotContain(":strategy=", string.Join(' ', s.Steps), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":stier=", string.Join(' ', s.Steps), StringComparison.OrdinalIgnoreCase);
        }

        Assert.NotNull(OrchestraCatalog.Find(OrchestraCatalog.PoolTls, "pass"));
        Assert.NotNull(OrchestraCatalog.Find(OrchestraCatalog.PoolTls, "seqovl_4pda"));
        Assert.NotNull(OrchestraCatalog.Find(OrchestraCatalog.PoolTls, "wssize_1_1_multidisorder_complex"));
        Assert.NotNull(OrchestraCatalog.Find(OrchestraCatalog.PoolTls, "wssize_1_1_multisplit_complex"));
        Assert.NotNull(OrchestraCatalog.Find(OrchestraCatalog.PoolTls, "fake_multisplit_google"));
        Assert.NotNull(OrchestraCatalog.Find(OrchestraCatalog.PoolQuic, "quic_google2_upgrade"));
        Assert.NotNull(OrchestraCatalog.Find(OrchestraCatalog.PoolQuic, "drop"));
        Assert.NotNull(OrchestraCatalog.Find(OrchestraCatalog.PoolDns, "drop"));
    }

    [Fact]
    public void Catalog_DeclaresEveryBlobUsedByRecipeCatalog()
    {
        // Защита от регрессии (замер 02.01.2027): в режиме оркестратора ручные рецепты
        // из «Маршрутов» проверяют наличие своих образцов через CreateSyntheticPreset.
        // Если образец RecipeCatalog (например tls_steam_chat) не объявлен в OrchestraCatalog.Blobs,
        // пользовательский рецепт молча отбрасывается.
        var declared = OrchestraCatalog.Blobs.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        var blobPattern = new Regex(@"(?:blob|seqovl_pattern)=([A-Za-z0-9_]+)");
        var dynamicBlobs = new HashSet<string>(StringComparer.Ordinal) { "cloned_hello" };

        var missing = new List<string>();
        foreach (var recipe in RecipeCatalog.All)
        {
            foreach (var step in recipe.Steps)
            {
                foreach (Match m in blobPattern.Matches(step))
                {
                    var name = m.Groups[1].Value;
                    if (!dynamicBlobs.Contains(name) && !declared.Contains(name))
                        missing.Add($"{recipe.Id}: {name}");
                }
            }
        }

        Assert.True(missing.Count == 0,
            "В OrchestraCatalog.Blobs отсутствуют образцы из RecipeCatalog:\n  " + string.Join("\n  ", missing));
    }

    [Fact]
    public void EscapeLuaArgPath_EscapesDriveColonAndNormalizesSlashes()
    {
        Assert.Equal(@"C\:/NetZapret/config/orchestra/orchestra.db",
            OrchestraCommandLine.EscapeLuaArgPath(@"C:\NetZapret\config\orchestra\orchestra.db"));
    }

    [Fact]
    public void Build_LayeringAndDnsPoolGating_MatchesArchitecture()
    {
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);
        var zapretRoot = StageZapretRoot(repoRoot!);

        var rtDir = Path.Combine(_tempRoot, "rt-layer");
        var dbPath = Path.Combine(_tempRoot, "db-layer", "orchestra.db");
        var (_, singBoxShield, skipPass, closedIps) = OrchestraCommandLine.PrepareFiles(
            dbPath, rtDir, Path.Combine(repoRoot!, "config", "lists"));

        var excludePath = Path.Combine(rtDir, "exclude.txt");
        File.WriteAllText(excludePath, "gosuslugi.ru\n");
        var keepPath = Path.Combine(rtDir, "keep.txt");
        File.WriteAllText(keepPath, "sub.gosuslugi.ru\n");
        var dohPath = Path.Combine(rtDir, "doh.txt");
        File.WriteAllText(dohPath, "dns.google\n");
        var ownPath = Path.Combine(rtDir, "own.txt");
        File.WriteAllText(ownPath, "example.com\n");

        var args = OrchestraCommandLine.Build(new OrchestraBuildOptions
        {
            ZapretRoot = zapretRoot,
            DatabasePath = dbPath,
            EventsPipePath = @"\\.\pipe\nz-orchestra-test",
            SkipPassPath = skipPass,
            ClosedIpsPath = closedIps,
            HasSingBox = true,
            SingBoxShieldAppListPath = singBoxShield,
            WarpEnabled = true,
            IncludeGameUdp = false,
            IncludeDnsPool = true, // должен выключиться при HasSingBox = true!
            ExcludeList = excludePath,
            KeepList = keepPath,
            OwnProfiles =
            [
                new OwnDesyncProfile { Name = DohDesync.ProfileName, HostListPath = dohPath, Steps = ["multidisorder:pos=1,midsld"], Ports = "443" },
                new OwnDesyncProfile { Name = "multidisorder", HostListPath = ownPath, Steps = ["multidisorder:pos=1,midsld"], Ports = "443" },
            ],
            TunnelServers = [IPAddress.Parse("203.0.113.10")],
            TunnelFakeRange = "198.18.0.0/15",
            TunAddresses = [IPAddress.Parse("172.19.0.1")],
            VirtualLans = LocalNetworks.VirtualLans,
        });

        int idxWarp = args.FindIndex(a => a == "--name=NetZapret: Cloudflare WARP");
        int idxDoh = args.FindIndex(a => a == $"--name=NetZapret: {DohDesync.ProfileName}");
        int idxSingBox = args.FindIndex(a => a == "--name=NetZapret: sing-box мимо оркестратора");
        int idxShield = args.FindIndex(a => a == "--name=NetZapret: не трогать");
        int idxOwn = args.FindIndex(a => a == "--name=NetZapret: multidisorder");
        int idxPinYtQuic = args.FindIndex(a => a == "--name=NetZapret: оркестратор — быстрый YouTube QUIC");
        int idxPinVoice = args.FindIndex(a => a == "--name=NetZapret: оркестратор — быстрый голос Discord и STUN");
        int idxOrchTls = args.FindIndex(a => a == "--name=NetZapret: оркестратор (TLS)");

        Assert.True(idxWarp >= 0 && idxDoh > idxWarp && idxSingBox > idxDoh && idxShield > idxSingBox
            && idxOwn > idxShield && idxPinYtQuic > idxOwn && idxPinVoice > idxPinYtQuic && idxOrchTls > idxPinVoice,
            $"Нарушен порядок слоёв: WARP={idxWarp}, DoH={idxDoh}, sing-box={idxSingBox}, shield={idxShield}, own={idxOwn}, pinYT={idxPinYtQuic}, pinVoice={idxPinVoice}, orchTLS={idxOrchTls}");

        // Закреплённый голос Discord и STUN использует ACTIVE_DISCORD_UDP (не stun2, ломающий браузерный STUN, 02.01.2027)
        // и ограничивает payload только на IP Discovery и STUN.
        var voiceSlice = args.GetRange(idxPinVoice, idxOrchTls - idxPinVoice);
        Assert.Contains("--payload=discord_ip_discovery,stun", voiceSlice);
        Assert.Contains(voiceSlice, a => a.StartsWith("--lua-desync=fake:blob=active_discord:", StringComparison.Ordinal));
        Assert.DoesNotContain(voiceSlice, a => a.Contains("blob=stun2", StringComparison.Ordinal));

        // В пулах STUN и Discord не-STUN подделки идут в эшелоне r выше stun2/stun_pat.
        var stunPool = OrchestraCatalog.ForPool(OrchestraCatalog.PoolStun);
        Assert.Equal("r", stunPool.Single(s => s.Id == "stun_active_discord").Tier);
        Assert.Equal("r", stunPool.Single(s => s.Id == "stun_quic_google").Tier);
        Assert.Equal("k", stunPool.Single(s => s.Id == "stun_stun2_autottl").Tier);
        Assert.Equal("k", stunPool.Single(s => s.Id == "stun_pat_autottl").Tier);

        var discordPool = OrchestraCatalog.ForPool(OrchestraCatalog.PoolDiscord);
        Assert.Equal("r", discordPool.Single(s => s.Id == "discord_active_autottl").Tier);
        Assert.Equal("r", discordPool.Single(s => s.Id == "discord_quic_google").Tier);
        Assert.NotEqual("r", discordPool.Single(s => s.Id == "discord_stun2_autottl").Tier);
        Assert.Equal("k", discordPool.Single(s => s.Id == "discord_stun_pat_autottl").Tier);

        // При PinMediaUdp=true отдельные пулы discord/stun не дублируются (их уже перехватил Слой 4.5).
        Assert.DoesNotContain(args, a => a.Contains("orchestra:key=discord", StringComparison.Ordinal));
        Assert.DoesNotContain(args, a => a.Contains("orchestra:key=stun", StringComparison.Ordinal));
        // DNS-пул не должен появляться при HasSingBox = true.
        Assert.DoesNotContain(args, a => a.Contains("orchestra:key=dns", StringComparison.Ordinal));
        // Порты пробы выведены из перехвата.
        Assert.True(TunnelCapture.KeepsProbesOut(args));
        // Оптимизатор распознаёт строку оркестратора и не сливает/не переписывает его профили.
        var opt = WinwsOptimizer.Apply(args, zapretRoot);
        Assert.True(opt.SkippedOrchestrator);
        Assert.Equal(opt.ProfilesBefore, opt.ProfilesAfter);

        // При PinMediaUdp=false быстрые секции исчезают, а пулы discord/stun возвращаются в оркестратор.
        var pureArgs = OrchestraCommandLine.Build(new OrchestraBuildOptions
        {
            ZapretRoot = zapretRoot,
            DatabasePath = dbPath,
            SkipPassPath = skipPass,
            ClosedIpsPath = closedIps,
            PinMediaUdp = false,
        });
        Assert.DoesNotContain(pureArgs, a => a.Contains("быстрый YouTube QUIC", StringComparison.Ordinal));
        Assert.Contains(pureArgs, a => a.Contains("orchestra:key=discord", StringComparison.Ordinal));
        Assert.Contains(pureArgs, a => a.Contains("orchestra:key=stun", StringComparison.Ordinal));
    }

    [Fact]
    public void Store_CrudExportImportAndAnonymousReport_NeverLeaksHostnames()
    {
        var dbPath = Path.Combine(_tempRoot, "store", "orchestra.db");
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

        // Имитируем заполненную winws2 базу SQLite WAL.
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                CREATE TABLE strategy (pool TEXT NOT NULL, id TEXT NOT NULL, tier TEXT NOT NULL DEFAULT 's', PRIMARY KEY (pool, id));
                CREATE TABLE strategy_stat (pool TEXT NOT NULL, id TEXT NOT NULL, ok INTEGER NOT NULL DEFAULT 0, fail INTEGER NOT NULL DEFAULT 0, t INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (pool, id));
                CREATE TABLE host_stat (pool TEXT NOT NULL, host TEXT NOT NULL, id TEXT NOT NULL, ok INTEGER NOT NULL DEFAULT 0, fail INTEGER NOT NULL DEFAULT 0, t INTEGER NOT NULL DEFAULT 0, ms INTEGER NOT NULL DEFAULT 0, nms INTEGER NOT NULL DEFAULT 0, kbs INTEGER NOT NULL DEFAULT 0, nkbs INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (pool, host, id));
                CREATE TABLE host_lock (pool TEXT NOT NULL, host TEXT NOT NULL, id TEXT NOT NULL, t INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (pool, host));
                CREATE TABLE user_block (pool TEXT NOT NULL, host TEXT NOT NULL, id TEXT NOT NULL, PRIMARY KEY (pool, host, id));
                CREATE TABLE user_lock (pool TEXT NOT NULL, host TEXT NOT NULL, id TEXT NOT NULL, PRIMARY KEY (pool, host));
                CREATE TABLE run (id INTEGER PRIMARY KEY AUTOINCREMENT, started INTEGER NOT NULL, ended INTEGER, chooses INTEGER NOT NULL DEFAULT 0, successes INTEGER NOT NULL DEFAULT 0, fails INTEGER NOT NULL DEFAULT 0, locks INTEGER NOT NULL DEFAULT 0, unlocks INTEGER NOT NULL DEFAULT 0, dpi_changes INTEGER NOT NULL DEFAULT 0);

                INSERT INTO host_stat(pool, host, id, ok, fail, t, ms, nms, kbs, nkbs) VALUES
                    ('tls', 'secret-private-site.example', 'multidisorder_complex', 12, 1, 1735700000, 1200, 10, 4500, 5),
                    ('tls', 'secret-private-site.example', 'seqovl_4pda', 0, 3, 1735699000, 0, 0, 0, 0),
                    ('quic', 'video-host.example', 'quic_google_autottl', 5, 0, 1735700100, 400, 4, 8000, 2);
                INSERT INTO host_lock(pool, host, id, t) VALUES
                    ('tls', 'secret-private-site.example', 'multidisorder_complex', 1735700000),
                    ('quic', 'video-host.example', 'quic_google_autottl', 1735700100);
                INSERT INTO run(started, ended, chooses, successes, fails, locks, unlocks, dpi_changes) VALUES
                    (1735690000, 1735700200, 42, 35, 7, 2, 0, 1);
                """;
            cmd.ExecuteNonQuery();
        }

        var summary = OrchestraStore.ReadSummary(dbPath);
        Assert.True(summary.DatabaseExists);
        Assert.Equal(2, summary.TotalHosts);
        Assert.Equal(2, summary.LockedHosts);
        Assert.Equal(0, summary.UserLockedHosts);
        Assert.NotNull(summary.LastRun);
        Assert.Equal(42, summary.LastRun!.Chooses);

        // Ручное закрепление, запрет, экспорт и импорт.
        OrchestraStore.SetUserLock("tls", "secret-private-site.example", "seqovl_4pda", dbPath);
        OrchestraStore.AddUserBlock("tls", "secret-private-site.example", "pass", dbPath);

        var hosts = OrchestraStore.ReadHosts(dbPath: dbPath);
        var secret = Assert.Single(hosts, h => h.Host == "secret-private-site.example");
        Assert.True(secret.IsUserLocked);
        Assert.Equal("seqovl_4pda", secret.LockedStrategy);
        Assert.Single(secret.BlockedStrategies);

        var stats = OrchestraStore.ReadHostStrategies("tls", "secret-private-site.example", dbPath);
        Assert.Contains(stats, s => s.StrategyId == "multidisorder_complex" && s.Ok == 12 && s.LatencyMs == 1200);
        Assert.Contains(stats, s => s.StrategyId == "pass" && s.IsUserBlocked);

        // Анонимный отчёт для SupportReport НИКОГДА не содержит доменов!
        var report = OrchestraStore.FormatAnonymousReport(
            new AppSettings { DesyncEngine = DesyncEngineMode.Orchestra },
            dbPath);
        Assert.DoesNotContain("secret-private-site.example", report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("video-host.example", report, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Режим десинка: Оркестратор", report, StringComparison.Ordinal);

        // Экспорт → сброс (с .bak) → импорт.
        var exportFile = Path.Combine(_tempRoot, "store", "export.json");
        var exported = OrchestraStore.ExportJson(exportFile, dbPath);
        Assert.Contains(exported.UserLocks, l => l.StrategyId == "seqovl_4pda");
        Assert.True(File.Exists(exportFile));

        var backup = OrchestraStore.ResetAll(dbPath);
        Assert.NotNull(backup);
        Assert.True(File.Exists(backup));
        Assert.Equal(0, OrchestraStore.ReadSummary(dbPath).TotalHosts);

        var (importedLocks, importedBlocks) = OrchestraStore.ImportJson(exportFile, dbPath);
        Assert.True(importedLocks >= 2);
        Assert.True(importedBlocks >= 1);

        var afterImport = OrchestraStore.ReadHosts(dbPath: dbPath);
        Assert.Contains(afterImport, h => h.Host == "secret-private-site.example" && h.IsUserLocked && h.LockedStrategy == "seqovl_4pda");

        OrchestraStore.ForgetHost("tls", "secret-private-site.example", dbPath);
        Assert.DoesNotContain(OrchestraStore.ReadHosts(dbPath: dbPath), h => h.Host == "secret-private-site.example");
    }

    [Fact]
    public void SupervisorHost_BuildArgumentsAndParse_RoundTripsOrchestraSwitch()
    {
        var settings = new AppSettings
        {
            Mode = OperatingMode.Selective,
            DesyncEngine = DesyncEngineMode.Orchestra,
            PresetName = "NetZapret-V14",
        };

        var argsLine = SupervisorHost.BuildArguments(settings);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains(SupervisorHost.OrchestraSwitch, argsLine, StringComparison.Ordinal);
            Assert.DoesNotContain("--preset", argsLine, StringComparison.Ordinal);

            var parsed = SupervisorHost.Parse(["--supervisor", "--orchestra", "--no-proxy"]);
            Assert.True(parsed.Orchestra);
            Assert.True(parsed.NoProxy);
            Assert.Null(parsed.Preset);
        }
        else
        {
            Assert.DoesNotContain(SupervisorHost.OrchestraSwitch, argsLine, StringComparison.Ordinal);
            Assert.Contains("--preset", argsLine, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WinwsService_AppliesEnvironmentVariablesToStartInfo()
    {
        var svc = new WinwsService("winws2.exe", ["--filter-tcp=443"], _tempRoot)
        {
            EnvironmentVariables = new Dictionary<string, string>
            {
                ["WN_WINDOW"] = "1",
                ["WN_DIRECT"] = "0",
            },
            UseNativeTermSignal = true,
        };

        var psi = svc.BuildStartInfoForTest();
        Assert.Equal("1", psi.Environment["WN_WINDOW"]);
        Assert.Equal("0", psi.Environment["WN_DIRECT"]);
    }

    [Fact]
    public async Task PipeListener_IngestsJsonlAndExtractsBlockedHosts()
    {
        var eventsPath = Path.Combine(_tempRoot, "live-events.jsonl");
        await using (var listener = new OrchestraPipeListener("nz-test-unit-" + Guid.NewGuid().ToString("N")[..8], eventsPath))
        {
            listener.IngestLine("""{"t":1735700001,"ev":"lock","pool":"tls","host":"youtube.com","strategy":"multidisorder_complex","ok":3.00,"fail":0.00,"n":3}""");
            listener.IngestLine("""{"t":1735700005,"ev":"addr_blocked","pool":"tls","host":"blocked-ip.example","strategy":"","ok":0,"fail":0,"n":3,"ip":"198.51.100.9","port":443,"app":"chrome.exe"}""");
            listener.IngestLine("""{"t":1735700010,"ev":"addr_blocked","pool":"tls","host":"blocked-ip.example","strategy":"","ok":0,"fail":0,"n":4,"ip":"198.51.100.9","port":443,"app":"chrome.exe"}""");
            listener.IngestLine("not json at all");
            listener.FlushIfDirty();
        }

        var recent = OrchestraPipeListener.ReadRecentEvents(50, eventsPath);
        Assert.Equal(3, recent.Count);
        Assert.Equal("addr_blocked", recent[0].Event);
        Assert.Contains("blocked-ip.example", recent[0].Describe(), StringComparison.Ordinal);

        var blocked = OrchestraPipeListener.ReadBlockedHosts(eventsPath);
        var host = Assert.Single(blocked);
        Assert.Equal("blocked-ip.example", host.Host);
        Assert.Equal(2, host.Count);
        Assert.Equal("198.51.100.9", host.Ip);
    }

    [Theory]
    [InlineData("DesyncOnly", false, false, false, false, true)]
    [InlineData("DesyncPureOrchNoPin", false, false, false, false, false)]
    [InlineData("DesyncWithDnsPool", false, false, false, true, true)]
    [InlineData("Hybrid", true, false, false, false, true)]
    [InlineData("HybridWarpGameUdpStress", true, true, true, false, true)]
    public void Winws2DryRun_AcceptsAllOrchestraMatricesWithZeroWarningsAndValidWinDivertFilter(
        string scenario,
        bool hasSingBox,
        bool warpEnabled,
        bool includeGameUdp,
        bool includeDnsPool,
        bool pinMediaUdp)
    {
        var winws2Exe = FindWinws2Exe();
        var repoRoot = FindRepoRoot();
        if (winws2Exe is null || repoRoot is null)
            return;

        var zapretRoot = StageZapretRoot(repoRoot);
        var rtDir = Path.Combine(_tempRoot, "dry-" + scenario);
        var dbPath = Path.Combine(rtDir, "orchestra.db");
        var (_, singBoxShield, skipPass, closedIps) = OrchestraCommandLine.PrepareFiles(
            dbPath, rtDir, Path.Combine(repoRoot, "config", "lists"));

        var excludePath = Path.Combine(rtDir, "exclude.txt");
        File.WriteAllText(excludePath, "gosuslugi.ru\nsberbank.ru\n");
        var keepPath = Path.Combine(rtDir, "keep.txt");
        File.WriteAllText(keepPath, "auth.sberbank.ru\n");
        var dohPath = Path.Combine(rtDir, "doh.txt");
        File.WriteAllText(dohPath, "dns.google\ncloudflare-dns.com\n");
        var ownPath = Path.Combine(rtDir, "own.txt");
        File.WriteAllText(ownPath, "rutracker.org\n");
        var directAppPath = Path.Combine(rtDir, "direct-apps.txt");
        File.WriteAllText(directAppPath, "steam.exe\n");
        var tunnelServerIpPath = Path.Combine(rtDir, "vpn-ips.txt");
        File.WriteAllText(tunnelServerIpPath, "198.51.100.7\n");

        // В стресс-сценарии проверяем максимальное заполнение фильтра WinDivert (38 серверов VPN + 22 подсети Riot +
        // 3 виртуальные локалки + широкий игровой UDP), чтобы не ловить переполнение лимита BPF (error 87 в B5).
        IReadOnlyList<IPAddress> tunnelServers = hasSingBox
            ? (includeGameUdp
                ? Enumerable.Range(1, 38).Select(i => IPAddress.Parse($"203.0.113.{i}")).ToList()
                : [IPAddress.Parse("203.0.113.10"), IPAddress.Parse("203.0.113.11")])
            : [];
        IReadOnlyList<string> udpOff = includeGameUdp
            ? Enumerable.Range(0, 22).Select(i => $"162.249.{i}.0/24").ToList()
            : [];

        var args = OrchestraCommandLine.Build(new OrchestraBuildOptions
        {
            ZapretRoot = zapretRoot,
            DatabasePath = dbPath,
            EventsPipePath = @"\\.\pipe\nz-orchestra-dry-" + scenario,
            SkipPassPath = skipPass,
            ClosedIpsPath = closedIps,
            HasSingBox = hasSingBox,
            SingBoxShieldAppListPath = singBoxShield,
            WarpEnabled = warpEnabled,
            IncludeGameUdp = includeGameUdp,
            PinMediaUdp = pinMediaUdp,
            IncludeDnsPool = includeDnsPool,
            ExcludeList = excludePath,
            KeepList = keepPath,
            OwnProfiles =
            [
                new OwnDesyncProfile
                {
                    Name = DohDesync.ProfileName,
                    HostListPath = dohPath,
                    Steps = ["multidisorder:pos=1,host+2,sld+2,sld+5,sniext+1,sniext+2,endhost-2:seqovl=1"],
                    Ports = "443",
                },
                new OwnDesyncProfile
                {
                    Name = "multidisorder",
                    HostListPath = ownPath,
                    Steps = ["multidisorder:pos=1,midsld"],
                    Ports = "443",
                },
            ],
            ProcessDesync = new ProcessDesyncConfig { DirectAppListPath = directAppPath },
            TunnelServerDesync = hasSingBox && !warpEnabled
                ? new TunnelServerDesyncProfile
                {
                    RecipeId = "multidisorder",
                    RecipeTitle = "Разрез по имени",
                    Steps = ["multidisorder:pos=1,midsld"],
                    Addresses = [IPAddress.Parse("198.51.100.7")],
                    Ports = [443, 8443],
                    IpSetPath = tunnelServerIpPath,
                    SingBoxAppListPath = singBoxShield,
                }
                : null,
            TunnelServers = tunnelServers,
            TunnelFakeRange = hasSingBox ? "198.18.0.0/15" : null,
            UdpOff = udpOff,
            TunAddresses = hasSingBox ? [IPAddress.Parse("172.19.0.1")] : [],
            VirtualLans = LocalNetworks.VirtualLans,
        });

        var winDivertDir = Path.Combine(repoRoot, "vendor", "zapret-gui", "exe");
        var (exitCode, output) = RunWinws2DryRun(winws2Exe, winDivertDir, zapretRoot, args);

        Assert.True(exitCode == 0, $"{scenario}: winws2 --dry-run вернул код {exitCode}\n{output}");
        Assert.Contains("command line parameters verified", output, StringComparison.OrdinalIgnoreCase);

        // Проверяем, что парсер не выдал ни одного предупреждения или ошибки вне дампа профилей.
        var warningPattern = new Regex(
            @"(?i)\b(error|failed|cannot access|not accessible|not found|duplicate|invalid|unrecognized|unknown option|warning|bad ip|bad file|bad port|bad range|does not exist)\b");
        var suspicious = new List<string>();
        bool inFilter = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) { inFilter = false; continue; }
            if (line.StartsWith("windivert filter:", StringComparison.OrdinalIgnoreCase)) { inFilter = true; continue; }
            if (inFilter || line.StartsWith("profile ", StringComparison.OrdinalIgnoreCase)) continue;
            if (warningPattern.IsMatch(line))
                suspicious.Add(line);
        }

        Assert.True(suspicious.Count == 0, $"{scenario}: предупреждения winws2:\n  {string.Join("\n  ", suspicious)}\n\n{output}");

        // Компилируем результирующий WinDivert-фильтр через настоящую WinDivert.dll.
        var filter = ExtractWinDivertFilter(output);
        Assert.False(string.IsNullOrWhiteSpace(filter), $"{scenario}: не найден windivert filter в выводе");
        var dll = Path.Combine(winDivertDir, "WinDivert.dll");
        if (File.Exists(dll))
            AssertWinDivertFilterCompiles(dll, scenario, filter!);
    }

    private static string? FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "presets"))
                && Directory.Exists(Path.Combine(dir.FullName, "config", "lists"))
                && Directory.Exists(Path.Combine(dir.FullName, "vendor", "zapret-gui")))
            {
                return dir.FullName;
            }
        }

        return null;
    }

    private static string? FindWinws2Exe()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var toolsDir = Path.Combine(dir.FullName, "tools");
            if (Directory.Exists(toolsDir))
            {
                var found = Directory.EnumerateFiles(toolsDir, "winws2.exe", SearchOption.AllDirectories)
                    .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (found is not null)
                    return found;
            }
        }

        return null;
    }

    private string StageZapretRoot(string repoRoot)
    {
        var staged = Path.Combine(_tempRoot, "zapret-" + Guid.NewGuid().ToString("N")[..8]);
        var vendor = Path.Combine(repoRoot, "vendor", "zapret-gui");

        foreach (var sub in new[] { "bin", "lists", "lua", "windivert.filter" })
            CopyDirectory(Path.Combine(vendor, sub), Path.Combine(staged, sub));

        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "config", "lists"), "*.txt"))
            File.Copy(file, Path.Combine(staged, "lists", "nz-" + Path.GetFileName(file)), overwrite: true);

        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "config", "blobs"), "*.bin"))
            File.Copy(file, Path.Combine(staged, "bin", "nz-" + Path.GetFileName(file)), overwrite: true);

        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "config", "lua"), "*.lua"))
            File.Copy(file, Path.Combine(staged, "lua", "nz-" + Path.GetFileName(file)), overwrite: true);

        return staged;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.EnumerateDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }

    private static (int ExitCode, string Output) RunWinws2DryRun(
        string winws2Exe, string winDivertDir, string zapretRoot, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(winws2Exe)
        {
            WorkingDirectory = zapretRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        psi.Environment["__COMPAT_LAYER"] = "RunAsInvoker";
        psi.Environment["PATH"] = winDivertDir + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? string.Empty);

        psi.ArgumentList.Add("--dry-run");
        psi.ArgumentList.Add("--debug=1");
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить winws2.exe");
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        Assert.True(proc.WaitForExit(20_000), "winws2.exe --dry-run не завершился за 20 с");
        return (proc.ExitCode, outTask.GetAwaiter().GetResult() + "\n" + errTask.GetAwaiter().GetResult());
    }

    private static string? ExtractWinDivertFilter(string output)
    {
        const string marker = "windivert filter:";
        int idx = output.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return null;
        int start = idx + marker.Length;
        int end = output.IndexOf("command line parameters verified", start, StringComparison.OrdinalIgnoreCase);
        var text = (end >= 0 ? output[start..end] : output[start..]).Trim();
        return text.Length > 0 ? text : null;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate bool WinDivertCompileFilterDelegate(
        [MarshalAs(UnmanagedType.LPStr)] string filter,
        int layer,
        IntPtr obj,
        uint objLen,
        out IntPtr errorStr,
        out uint errorPos);

    private static void AssertWinDivertFilterCompiles(string winDivertDllPath, string context, string filter)
    {
        IntPtr lib = NativeLibrary.Load(winDivertDllPath);
        try
        {
            var proc = NativeLibrary.GetExport(lib, "WinDivertHelperCompileFilter");
            var compile = Marshal.GetDelegateForFunctionPointer<WinDivertCompileFilterDelegate>(proc);
            bool ok = compile(filter, 0, IntPtr.Zero, 0, out IntPtr errPtr, out uint errPos);
            string err = errPtr != IntPtr.Zero ? Marshal.PtrToStringAnsi(errPtr) ?? string.Empty : string.Empty;
            Assert.True(ok, $"{context}: WinDivertHelperCompileFilter отказал на позиции {errPos}: {err}\nФильтр:\n{filter}");
        }
        finally
        {
            NativeLibrary.Free(lib);
        }
    }
}

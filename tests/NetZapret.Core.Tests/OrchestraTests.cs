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
            OrchestraLockSuccesses = 4,
            OrchestraUnlockFails = 5,
            OrchestraProgramsMode = OrchestraProgramsMode.Skip,
            OrchestraPrograms = ["steam.exe", "tankix.exe"],
            OrchestraRedirectClosedIps = false,
        };

        var profile = NetworkProfileSettings.FromSettings(src);
        Assert.Equal(DesyncEngineMode.Orchestra, profile.DesyncEngine);
        Assert.True(profile.OrchestraGameUdp);
        Assert.False(profile.OrchestraPinMediaUdp);
        Assert.False(profile.OrchestraDirectBypass);
        Assert.False(profile.OrchestraWindowRestore);
        Assert.Equal(["qbittorrent.exe", "transmission.exe"], profile.OrchestraTorrentApps);
        Assert.Equal(4, profile.OrchestraLockSuccesses);
        Assert.Equal(5, profile.OrchestraUnlockFails);
        Assert.Equal(OrchestraProgramsMode.Skip, profile.OrchestraProgramsMode);
        Assert.Equal(["steam.exe", "tankix.exe"], profile.OrchestraPrograms);
        Assert.False(profile.OrchestraRedirectClosedIps);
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
        Assert.Equal(4, applied.OrchestraLockSuccesses);
        Assert.Equal(5, applied.OrchestraUnlockFails);
        Assert.Equal(OrchestraProgramsMode.Skip, applied.OrchestraProgramsMode);
        Assert.Equal(["steam.exe", "tankix.exe"], applied.OrchestraPrograms);
        Assert.False(applied.OrchestraRedirectClosedIps);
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
            OrchestraRedirectClosedIps = false,
            OrchestraLockSuccesses = 5,
            OrchestraUnlockFails = 4,
            OrchestraProgramsMode = OrchestraProgramsMode.Only,
            OrchestraPrograms = ["chrome.exe"],
        };

        var runningSnap = new ConfigSnapshot { Settings = running };
        var currentSnap = new ConfigSnapshot { Settings = current };

        var diff = PendingChangesDiff.Compute(runningSnap, currentSnap);
        Assert.Contains(diff, i => i.Key == "desync.engine_mode");
        Assert.Contains(diff, i => i.Key == "desync.orchestra_game_udp");
        Assert.Contains(diff, i => i.Key == "desync.orchestra_pin_media_udp");
        Assert.Contains(diff, i => i.Key == "desync.orchestra_direct");
        Assert.Contains(diff, i => i.Key == "desync.orchestra_window");
        Assert.Contains(diff, i => i.Key == "desync.orchestra_redirect");
        Assert.Contains(diff, i => i.Key == "desync.orchestra_rules");
        Assert.Contains(diff, i => i.Key == "desync.orchestra_programs");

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
        Assert.True(revertedAll.OrchestraRedirectClosedIps);
        Assert.Equal(OrchestraDefaults.DefaultLockSuccesses, revertedAll.OrchestraLockSuccesses);
        Assert.Equal(OrchestraDefaults.DefaultUnlockFails, revertedAll.OrchestraUnlockFails);
        Assert.Equal(OrchestraProgramsMode.All, revertedAll.OrchestraProgramsMode);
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
        Assert.NotNull(OrchestraCatalog.Find(OrchestraCatalog.PoolDns, "dns_forged_drop"));
        Assert.NotNull(OrchestraCatalog.Find(OrchestraCatalog.PoolWireguard, "wg_quic_google_autottl"));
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

    [Fact]
    public void Build_UsesPlusDelimiter_Nld2_DnsForgedDrop_ProgramsRule_Hints_AndRedirectFilter()
    {
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);
        var zapretRoot = StageZapretRoot(repoRoot!);

        var rtDir = Path.Combine(_tempRoot, "rt-parity");
        var dbPath = Path.Combine(_tempRoot, "db-parity", "orchestra.db");
        var (_, singBoxShield, skipPass, closedIps) = OrchestraCommandLine.PrepareFiles(
            dbPath, rtDir, Path.Combine(repoRoot!, "config", "lists"));

        var hintsPath = Path.Combine(rtDir, "hints.tsv");
        File.WriteAllText(hintsPath, "T\ttls\tyoutube.com\tseqovl_4pda\n");

        var redirFilter = OrchestraRedirects.WriteFilterFile(
            [new OrchestraRedirectPair("198.51.100.41", "198.51.100.40", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), "example.com")],
            Path.Combine(rtDir, "redirect.filter.txt"));

        var args = OrchestraCommandLine.Build(new OrchestraBuildOptions
        {
            ZapretRoot = zapretRoot,
            DatabasePath = dbPath,
            SkipPassPath = skipPass,
            ClosedIpsPath = closedIps,
            HintsPath = hintsPath,
            RedirectFilterPath = redirFilter,
            LockSuccesses = 4,
            UnlockFails = 5,
            ProgramsMode = OrchestraProgramsMode.Only,
            Programs = ["chrome.exe", "discord.exe"],
            ProgramsAppListPath = Path.Combine(rtDir, "programs.txt"),
            HasSingBox = false,
            SingBoxShieldAppListPath = singBoxShield,
            IncludeDnsPool = true,
            IncludeGameUdp = true,
        });

        var tlsCall = Assert.Single(args, a => a.StartsWith("--lua-desync=orchestra:key=tls:", StringComparison.Ordinal));
        Assert.Contains(":quiet_apps=NetZapret.exe+nz.exe+sing-box.exe", tlsCall, StringComparison.Ordinal);
        Assert.DoesNotContain(":quiet_apps=NetZapret.exe,", tlsCall, StringComparison.Ordinal);
        Assert.Contains(":torrent_apps=qbittorrent.exe+", tlsCall, StringComparison.Ordinal);
        Assert.Contains("torrserver.exe", tlsCall, StringComparison.Ordinal);
        Assert.Contains("stremio-runtime.exe", tlsCall, StringComparison.Ordinal);
        Assert.Contains(":nld=2:", tlsCall, StringComparison.Ordinal);
        Assert.Contains(":lock_successes=4:unlock_fails=5:", tlsCall, StringComparison.Ordinal);
        Assert.Contains(":hints=", tlsCall, StringComparison.Ordinal);

        // Пул DNS 53: drop привязан строго к --payload=dns_response как dns_forged_drop (не трогает dns_query!).
        int idxDns = args.FindIndex(a => a == "--name=NetZapret: оркестратор (DNS 53)");
        Assert.True(idxDns >= 0);
        int idxDnsQuery = args.IndexOf("--payload=dns_query", idxDns);
        int idxDnsResp = args.IndexOf("--payload=dns_response", idxDns);
        int idxDnsDrop = args.FindIndex(idxDns, a => a == "--lua-desync=drop:payload=all:strategy=dns_forged_drop:stier=k");
        Assert.True(idxDnsQuery > idxDns && idxDnsResp > idxDnsQuery && idxDnsDrop == idxDnsResp + 1);

        // Правило программ Only: neg + unknown перед пулами.
        Assert.Contains(args, a => a.StartsWith("--applist=nz_orch_only:@", StringComparison.Ordinal));
        Assert.Contains("--filter-applist=nz_orch_only", args);
        Assert.Contains("--filter-applist-neg", args);
        Assert.Contains("--filter-app-status=unknown", args);

        // Пул WireGuard при IncludeGameUdp=true.
        Assert.Contains(args, a => a.StartsWith("--lua-desync=orchestra:key=wireguard:", StringComparison.Ordinal));

        // Фильтр WN_REDIRECT подключён как --wf-raw-part=@...
        Assert.Contains(args, a => a.StartsWith("--wf-raw-part=@", StringComparison.Ordinal) && a.EndsWith("redirect.filter.txt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Status_StateMachine_CoversAllStatesAndPriorityOrder()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_750_000_000);

        Assert.Equal(OrchestraStatusKind.Stopped,
            OrchestraStatus.Evaluate(new OrchestraStatusFacts { Running = false, Now = now }).Kind);
        Assert.Equal(OrchestraStatusKind.Failed,
            OrchestraStatus.Evaluate(new OrchestraStatusFacts { Running = false, StartError = "WinDivert error", Now = now }).Kind);
        Assert.Equal(OrchestraStatusKind.Waiting,
            OrchestraStatus.Evaluate(new OrchestraStatusFacts { Running = true, ProviderPage = "pay.isp.ru", Now = now }).Kind);
        Assert.Equal(OrchestraStatusKind.ProviderDown,
            OrchestraStatus.Evaluate(new OrchestraStatusFacts { Running = true, ProviderDownSince = now.AddMinutes(-3), Now = now }).Kind);
        Assert.Equal(OrchestraStatusKind.Relearning,
            OrchestraStatus.Evaluate(new OrchestraStatusFacts { Running = true, LastDpiChangeAt = now.AddSeconds(-30), LockedSites = 10, Now = now }).Kind);
        Assert.Equal(OrchestraStatusKind.Waiting,
            OrchestraStatus.Evaluate(new OrchestraStatusFacts { Running = true, EventsTotal = 0, LockedSites = 0, Now = now }).Kind);
        Assert.Equal(OrchestraStatusKind.Working,
            OrchestraStatus.Evaluate(new OrchestraStatusFacts { Running = true, EventsTotal = 0, LockedSites = 5, Now = now }).Kind);
        Assert.Equal(OrchestraStatusKind.Relearning,
            OrchestraStatus.Evaluate(new OrchestraStatusFacts { Running = true, EventsTotal = 10, LastUnlockAt = now.AddSeconds(-40), LockedSites = 5, Now = now }).Kind);
        Assert.Equal(OrchestraStatusKind.Learning,
            OrchestraStatus.Evaluate(new OrchestraStatusFacts { Running = true, EventsTotal = 10, LockedSites = 0, LocksSession = 0, Now = now }).Kind);
        Assert.Equal(OrchestraStatusKind.Working,
            OrchestraStatus.Evaluate(new OrchestraStatusFacts { Running = true, EventsTotal = 10, LocksSession = 1, Now = now }).Kind);
    }

    [Fact]
    public async Task HomeNetworks_ParsesMergesAndChecksShippedRuWhiteList()
    {
        var set = OrchestraHomeNetworks.ParseLines([
            "# updated: 2026-12-20",
            "# source: yandex: 2",
            "77.88.55.0/24",
            "77.88.56.0/24",
            "2a02:6b8::/32",
        ]);

        Assert.Equal(1, set.IPv4RangeCount); // два смежных /24 схлопнуты в один интервал
        Assert.Equal(1, set.IPv6RangeCount);
        Assert.True(set.Contains("77.88.55.242"));
        Assert.True(set.Contains("77.88.56.1"));
        Assert.True(set.Contains("2a02:6b8::1"));
        Assert.False(set.Contains("1.1.1.1"));

        var checkedRes = await set.CheckAsync("https://77.88.55.242/test");
        var item = Assert.Single(checkedRes);
        Assert.True(item.IsHome);

        // Проверяем реальный поставляемый файл vendor/zapret-gui/lists/ipset-ru-white.txt.
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);
        var shipped = Path.Combine(repoRoot!, "vendor", "zapret-gui", "lists", "ipset-ru-white.txt");
        if (File.Exists(shipped))
        {
            var summary = OrchestraHomeNetworks.ReadSummary(shipped);
            Assert.True(summary.Found);
            Assert.True(summary.IPv4Count > 100);
            var ru = OrchestraHomeNetworks.Load(shipped);
            Assert.True(ru.Contains("77.88.55.242")); // Яндекс
            Assert.False(ru.Contains("1.1.1.1"));     // Cloudflare
        }
    }

    [Fact]
    public async Task ClosedAddresses_WritesEngineFormatAndReopensAliveIps()
    {
        var path = Path.Combine(_tempRoot, "closed-ips.txt");
        var now = DateTimeOffset.FromUnixTimeSeconds(1_750_000_000);

        Assert.True(OrchestraClosedAddresses.Add("198.51.100.10", tlsOnly: false, path, now));
        Assert.True(OrchestraClosedAddresses.Add("198.51.100.20", tlsOnly: true, path, now));

        var raw = File.ReadAllText(path);
        Assert.Contains("198.51.100.10 1750003600\n", raw, StringComparison.Ordinal);
        Assert.Contains("198.51.100.20 1750003600 tls\n", raw, StringComparison.Ordinal);

        var active = OrchestraClosedAddresses.ReadActive(path, now.AddMinutes(30));
        Assert.Equal(2, active.Count);
        Assert.Empty(OrchestraClosedAddresses.ReadActive(path, now.AddHours(2)));

        var reopened = await OrchestraClosedAddresses.FindReopenedAsync(
            path,
            tcpProbe: (ip, _, _) => Task.FromResult(ip == "198.51.100.10"),
            tlsProbe: (ip, _, _) => Task.FromResult(false),
            now: now.AddMinutes(10));
        Assert.Equal(["198.51.100.10"], reopened);

        Assert.True(OrchestraClosedAddresses.Remove(reopened, path, now.AddMinutes(10)));
        var remaining = OrchestraClosedAddresses.ReadActive(path, now.AddMinutes(10));
        Assert.Single(remaining, r => r.Ip == "198.51.100.20" && r.IsTlsOnly);
    }

    [Fact]
    public void Redirects_RespectsCapAndBuildsEnvAndWinDivertFilter()
    {
        var jsonPath = Path.Combine(_tempRoot, "redirects.json");
        var now = DateTimeOffset.FromUnixTimeSeconds(1_750_000_000);

        // IPv6 и одинаковые пары отклоняются.
        Assert.False(OrchestraRedirects.AddVerified("2001:db8::1", "2001:db8::2", "v6.example", jsonPath, now));
        Assert.False(OrchestraRedirects.AddVerified("198.51.100.1", "198.51.100.1", "same.example", jsonPath, now));

        for (int i = 1; i <= 15; i++)
            Assert.True(OrchestraRedirects.AddVerified($"198.51.100.{i}", $"198.51.100.{100 + i}", $"site{i}.example", jsonPath, now.AddSeconds(i)));

        var active = OrchestraRedirects.ReadActive(jsonPath, now.AddMinutes(5));
        Assert.Equal(OrchestraRedirects.MaxPairs, active.Count);

        var env = OrchestraRedirects.BuildEnvValue(active.Take(2).ToList());
        Assert.Contains(">", env, StringComparison.Ordinal);
        Assert.Contains(";", env, StringComparison.Ordinal);

        var filter = OrchestraRedirects.BuildFilterText(active.Take(2).ToList());
        Assert.Contains("ip.DstAddr==", filter, StringComparison.Ordinal);
        Assert.Contains("ip.SrcAddr==", filter, StringComparison.Ordinal);
    }

    [Fact]
    public void ProviderWatch_DetectsIspOutageWithHomeWitnessAndRecoversCalmly()
    {
        double clock = 1_750_000_000;
        var witnesses = new[]
        {
            new OrchestraPassWitness("vk.com", 10, 0),
            new OrchestraPassWitness("ya.ru", 8, 0),
            new OrchestraPassWitness("ozon.ru", 6, 0),
        };
        var watch = new OrchestraProviderWatch(
            witnesses,
            isHome: ip => ip.StartsWith("77.88.55.", StringComparison.Ordinal),
            clock: () => clock);

        OrchestraEvent MakeEv(string ev, string host, string ip, string? why = null) => new(
            DateTimeOffset.FromUnixTimeSeconds((long)clock), ev, "tls", host, "pass",
            ev == "success" ? 5 : 0, ev == "fail" ? 1 : 0, 1, ip, 443, null, why, null, null, string.Empty);

        // 3 разные сети замолкают, включая домашнюю (77.88.55.x) — сначала держится 120 с.
        Assert.Null(watch.Note(MakeEv("fail", "vk.com", "87.240.132.78", "silent")));
        Assert.Null(watch.Note(MakeEv("fail", "ya.ru", "77.88.55.242", "silent")));
        Assert.Null(watch.Note(MakeEv("fail", "ozon.ru", "185.71.76.1", "retrans")));
        Assert.Null(watch.DownSince);

        clock += 125;
        var down = watch.Note(MakeEv("fail", "vk.com", "87.240.132.78", "silent"));
        Assert.NotNull(down);
        Assert.Equal("provider_down", down!.Event);
        Assert.Equal("bad", watch.GetState());

        // Восстановление: 2+ сети отвечают спокойно в течение 120 с.
        clock += 190; // окно тишины истекло
        Assert.Null(watch.Note(MakeEv("success", "vk.com", "87.240.132.78")));
        Assert.Null(watch.Note(MakeEv("success", "ya.ru", "77.88.55.242")));
        clock += 125;
        var up = watch.Note(MakeEv("success", "ya.ru", "77.88.55.242"));
        Assert.NotNull(up);
        Assert.Equal("provider_up", up!.Event);
        Assert.Equal("good", watch.GetState());
    }

    [Fact]
    public async Task AddressProbe_VerdictsAndSpareServersAndNeighbours_MatchZapretGui()
    {
        Assert.True(OrchestraAddressProbe.HasSpareServers("rr1---sn-test.googlevideo.com"));
        Assert.True(OrchestraAddressProbe.HasSpareServers("rr5---sn-abc.c.youtube.com"));
        Assert.False(OrchestraAddressProbe.HasSpareServers("youtube.com"));

        Assert.False(OrchestraAddressProbe.IsProbeableGlobalIp("100.64.0.1"));  // Tailscale
        Assert.False(OrchestraAddressProbe.IsProbeableGlobalIp("198.18.0.10")); // FakeIP
        Assert.False(OrchestraAddressProbe.IsProbeableGlobalIp("172.19.0.1"));  // sing-box TUN
        Assert.True(OrchestraAddressProbe.IsProbeableGlobalIp("66.254.114.41"));

        var neighbours = OrchestraAddressProbe.SameSubnetNeighbours("66.254.114.41", span: 2);
        Assert.Equal(["66.254.114.40", "66.254.114.42", "66.254.114.39", "66.254.114.43"], neighbours);

        var ipBanned = await OrchestraAddressProbe.ProbeAddressAsync(
            "66.254.114.41",
            recheckDelay: TimeSpan.Zero,
            tcpConnectMs: (ip, _, _, _) => Task.FromResult(ip == "66.254.114.41" ? -1 : 15),
            neutralTls: (_, _, _, _) => Task.FromResult(false));
        Assert.Equal(AddressProbeVerdict.IpBanned, ipBanned.Verdict);

        var netDown = await OrchestraAddressProbe.ProbeAddressAsync(
            "66.254.114.41",
            recheckDelay: TimeSpan.Zero,
            tcpConnectMs: (_, _, _, _) => Task.FromResult(-1),
            neutralTls: (_, _, _, _) => Task.FromResult(false));
        Assert.Equal(AddressProbeVerdict.NetDown, netDown.Verdict);

        var tlsSilent = await OrchestraAddressProbe.ProbeAddressAsync(
            "65.109.41.220",
            recheckDelay: TimeSpan.Zero,
            tcpConnectMs: (_, _, _, _) => Task.FromResult(20),
            neutralTls: (_, _, _, _) => Task.FromResult(false));
        Assert.Equal(AddressProbeVerdict.TlsSilent, tlsSilent.Verdict);

        var sniBlock = await OrchestraAddressProbe.ProbeAddressAsync(
            "65.109.41.220",
            recheckDelay: TimeSpan.Zero,
            tcpConnectMs: (_, _, _, _) => Task.FromResult(20),
            neutralTls: (_, _, _, _) => Task.FromResult(true));
        Assert.Equal(AddressProbeVerdict.SniBlock, sniBlock.Verdict);

        var alt = await OrchestraAddressProbe.FindAlternativeIpv4Async(
            "example.com",
            "66.254.114.41",
            resolver: (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("66.254.114.41")]),
            tcpConnectMs: (ip, _, _, _) => Task.FromResult(ip == "66.254.114.40" ? 25 : -1),
            tlsHostVerify: (ip, _, _, _) => Task.FromResult(ip == "66.254.114.40"));
        Assert.Equal("66.254.114.40", alt);
    }

    [Fact]
    public void UnansweredWatch_DetectsStuckSynSentAndRespectsNetworkDown()
    {
        double mono = 100.0;
        var emitted = new List<OrchestraEvent>();
        IReadOnlyList<TcpSynRow> rows =
        [
            new(OrchestraUnansweredWatch.SynSentState, "66.254.114.41", 443, 50001, 4242),
            new(OrchestraUnansweredWatch.SynSentState, "127.0.0.1", 443, 50002, 4242), // loopback — игнор
            new(OrchestraUnansweredWatch.SynSentState, "66.254.114.42", 443, 50003, 9999), // свой PID — игнор
        ];

        var watch = new OrchestraUnansweredWatch(
            tableReader: () => rows,
            namesFor: ip => ip == "66.254.114.41" ? ["blocked.example"] : [],
            emit: emitted.Add,
            ownPid: 9999,
            processNameFor: _ => "chrome.exe",
            monotonicClock: () => mono,
            wallClock: () => DateTimeOffset.FromUnixTimeSeconds(1_750_000_000));

        Assert.Empty(watch.Scan()); // t=100: первое наблюдение
        mono = 106.5;
        Assert.Empty(watch.Scan()); // < 7 с
        mono = 107.5;
        var found = watch.Scan();
        var ev = Assert.Single(found);
        Assert.Equal("unreach", ev.Event);
        Assert.Equal("blocked.example", ev.Host);
        Assert.Equal("66.254.114.41", ev.Ip);
        Assert.Equal("chrome.exe", ev.App);

        // Повтор в течение 10 минут подавляется.
        mono = 120.0;
        Assert.Empty(watch.Scan());

        // Если одновременно висят >= 8 разных IP — пропала сеть, событий нет.
        rows = Enumerable.Range(1, 9)
            .Select(i => new TcpSynRow(OrchestraUnansweredWatch.SynSentState, $"203.0.113.{i}", 443, 51000 + i, 4242))
            .ToList();
        mono = 900.0;
        Assert.Empty(watch.Scan());
        mono = 910.0;
        Assert.Empty(watch.Scan());
    }

    [Fact]
    public void SessionStats_TracksBarsLateUndoAndTroubledSites()
    {
        double now = 1_750_000_000;
        var stats = new OrchestraSessionStats(() => now);

        stats.Record("success", "tls", "youtube.com", "seqovl_4pda", 120, null, "chrome.exe");
        stats.Record("success", "tls", "youtube.com", "seqovl_4pda", 180, null, "chrome.exe");
        stats.Record("fail", "tls", "troubled.example", "pass", null, "cut", "chrome.exe");
        stats.Record("fail", "tls", "troubled.example", "seqovl_4pda", null, "cut", "chrome.exe");
        stats.Record("fail", "tls", "slow.example", "pass", null, "no_answer", "chrome.exe");
        stats.Record("late", "tls", "slow.example", "pass", 6500, null, "chrome.exe");
        // Безымянная подсеть торрента не портит статистику сайтов.
        stats.Record("fail", "unknown", "198.51.100.0/24", "pass", null, "udp_no_answer", "qbittorrent.exe");

        var snap = stats.Snapshot();
        Assert.Equal(2, snap.Opened);
        Assert.Equal(2, snap.Failed); // 3 fail - 1 late = 2
        Assert.Equal(50, snap.SuccessPercent);
        Assert.Equal(OrchestraSessionStats.HourBars, snap.Bars.Count);
        Assert.Single(snap.Favourites, f => f.Host == "youtube.com" && f.Count == 2 && f.UsesBypass);
        Assert.Single(snap.Troubled, t => t.Host == "troubled.example" && t.ShortReason == "обрывают ответ");
    }

    [Fact]
    public void Store_BansSubdomainForgetClearLearnedAndBackupRestore_WorkEndToEnd()
    {
        var dbPath = Path.Combine(_tempRoot, "copies-test", "orchestra", "orchestra.db");
        var backupsDir = Path.Combine(_tempRoot, "copies-test", "orchestra-copies");

        OrchestraStore.SetUserLock("tls", "youtube.com", "seqovl_4pda", dbPath);
        OrchestraStore.SetUserLock("tls", "cdn.youtube.com", "hostfakesplit_ozon", dbPath);
        OrchestraStore.AddUserBlock("tls", "youtube.com", "pass", dbPath);

        // Запреты читаются и снимаются поштучно / целиком.
        var bans = OrchestraStore.ReadUserBlocks(dbPath);
        Assert.Single(bans, b => b.Host == "youtube.com" && b.StrategyId == "pass");

        // ClearLearned очищает обучение/закрепления, НО сохраняет user_block и делает копию для отката.
        var copyPath = OrchestraStore.ClearLearned(dbPath, backupsDir);
        Assert.NotNull(copyPath);
        Assert.True(File.Exists(copyPath));
        Assert.Empty(OrchestraStore.ReadHosts(dbPath: dbPath));
        Assert.Single(OrchestraStore.ReadUserBlocks(dbPath)); // запрет остался!

        var lastCopy = OrchestraStore.GetLastBackup(dbPath, backupsDir);
        Assert.NotNull(lastCopy);
        Assert.Equal(2, lastCopy!.Sites);

        // «Вернуть прежние знания» восстанавливает закрепления и удаляет использованную копию.
        var restored = OrchestraStore.RestoreLastBackup(dbPath, backupsDir);
        Assert.Equal(2, restored.Sites);
        Assert.Null(OrchestraStore.GetLastBackup(dbPath, backupsDir));
        Assert.Contains(OrchestraStore.ReadHosts(dbPath: dbPath), h => h.Host == "youtube.com" && h.LockedStrategy == "seqovl_4pda");

        // RemoveUserBlock & ClearAllUserBlocks.
        Assert.True(OrchestraStore.RemoveUserBlock("tls", "youtube.com", "pass", dbPath));
        Assert.Empty(OrchestraStore.ReadUserBlocks(dbPath));
        OrchestraStore.AddUserBlock("tls", "a.example", "pass", dbPath);
        OrchestraStore.AddUserBlock("tls", "b.example", "pass", dbPath);
        Assert.Equal(2, OrchestraStore.ClearAllUserBlocks(dbPath));
        Assert.Empty(OrchestraStore.ReadUserBlocks(dbPath));
    }

    [Theory]
    [InlineData("DesyncOnly", false, false, false, false, true)]
    [InlineData("DesyncPureOrchNoPin", false, false, false, false, false)]
    [InlineData("DesyncWithDnsPool", false, false, false, true, true)]
    [InlineData("Hybrid", true, false, false, false, true)]
    [InlineData("HybridWarpGameUdpStress", true, true, true, false, true)]
    [InlineData("HybridRedirectProgramsHints", true, false, false, false, true)]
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

        bool withExtraFeatures = scenario == "HybridRedirectProgramsHints";
        string? hintsPath = null;
        string? redirectFilterPath = null;
        string? programsAppListPath = null;
        if (withExtraFeatures)
        {
            hintsPath = Path.Combine(rtDir, "hints.tsv");
            File.WriteAllText(hintsPath, "T\ttls\tyoutube.com\tseqovl_4pda,hostfakesplit_ozon\n");

            var redirJson = Path.Combine(rtDir, "redirects.json");
            OrchestraRedirects.AddVerified("198.51.100.41", "198.51.100.40", "example.com", redirJson);
            OrchestraRedirects.AddVerified("198.51.100.51", "198.51.100.50", "example.org", redirJson);
            redirectFilterPath = OrchestraRedirects.WriteFilterFile(
                OrchestraRedirects.ReadActive(redirJson),
                Path.Combine(rtDir, "redirect.filter.txt"));

            programsAppListPath = Path.Combine(rtDir, "programs-rule.txt");
        }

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
            HintsPath = hintsPath,
            RedirectFilterPath = redirectFilterPath,
            LockSuccesses = withExtraFeatures ? 3 : OrchestraDefaults.DefaultLockSuccesses,
            UnlockFails = withExtraFeatures ? 4 : OrchestraDefaults.DefaultUnlockFails,
            ProgramsMode = withExtraFeatures ? OrchestraProgramsMode.Only : OrchestraProgramsMode.All,
            Programs = withExtraFeatures ? ["chrome.exe", "discord.exe"] : null,
            ProgramsAppListPath = programsAppListPath,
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

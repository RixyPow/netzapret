using System.IO;
using NetZapret.Core.PendingChanges;
using NetZapret.Core.Rules;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class PendingChangesTests
{
    private static ConfigSnapshot Snapshot(AppSettings? settings = null, params UserRuleEntry[] rules) =>
        new()
        {
            Settings = settings ?? AppSettings.Fresh,
            UserRules = rules,
        };

    [Fact]
    public void HotAppliedUiSettingsProduceEmptyDiffAndSurviveRevertAll()
    {
        var baseSnap = Snapshot(AppSettings.Fresh with { DnsServer = "1.1.1.1", Theme = "dark", UiScale = 1.0, Animations = true, RailCompact = false });
        var pendingSnap = Snapshot(baseSnap.Settings with
        {
            Theme = "light",
            ThemeBackgroundShown = false,
            ThemeBlur = false,
            ThemeDimSteps = 2,
            TrayBlur = false,
            TrayDensity = 90,
            UiFont = "Segoe UI",
            UiScale = 1.25,
            Animations = false,
            UiAutomation = true,
            RailCompact = true,
            HomeAdvanced = true,
            CheckForUpdates = false,
            AutoInstallUpdates = true,
            DismissedUpdate = "9.9.9",
            OfferReportSend = false,
            CheckNotices = false,
            Window = new WindowPlace { Left = 10, Top = 20, Right = 900, Bottom = 700 },
            RouteFolders = new Dictionary<string, string> { ["k"] = "folder" },
            RouteOrder = ["a", "b"],
            MadeFolders = ["custom"],
            FolderLabels = new Dictionary<string, string> { ["custom"] = "Custom" },
            LocalProxyCard = true,
            WarpCard = false,
            OfferDiscordRestart = true,
            LearnDiscordVoice = false,
            LearnRobloxServers = false,
            LearnArcRaidersServers = false,
            AutoRepin = false,
            MeasureOnStart = true,
            ServerMemoryDays = 14,
        });

        Assert.Empty(PendingChangesDiff.Compute(baseSnap, pendingSnap));

        // Меняем реальную настройку DNS поверх UI-правок и откатываем всё — UI-правки обязаны сохраниться.
        var mixed = pendingSnap with { Settings = pendingSnap.Settings with { DnsServer = "9.9.9.9" } };
        var diff = PendingChangesDiff.Compute(baseSnap, mixed);
        Assert.Single(diff);
        Assert.Equal("dns.server", diff[0].Key);

        var reverted = PendingChangesDiff.RevertAll(baseSnap, mixed);
        Assert.Empty(PendingChangesDiff.Compute(baseSnap, reverted));
        Assert.Equal("light", reverted.Settings.Theme);
        Assert.Equal(1.25, reverted.Settings.UiScale);
        Assert.True(reverted.Settings.RailCompact);
        Assert.True(reverted.Settings.HomeAdvanced);
    }

    [Fact]
    public void TracksDnsSplitDnsDesyncVpnTgProxyModeAndLogsWithAutoClear()
    {
        var baseSettings = AppSettings.Fresh with
        {
            DnsServer = "1.1.1.1",
            DirectDnsServer = "1.1.1.1",
            DnsMode = DnsMode.Split,
            PresetName = "Universal V14 Lite",
            TelegramProxy = false,
            WarpEnabled = false,
            LogsEnabled = true,
        };
        var baseline = Snapshot(baseSettings);

        var changedSettings = baseSettings.With(WorkModes.Apply(baseSettings.Engines, WorkMode.Tunnel)) with
        {
            DirectDnsServer = "9.9.9.9",
            DesyncDnsVia = DesyncDnsRoute.Tunnel,
            PresetName = "Universal V14",
            GameFilter = true,
            WarpEnabled = true,
            KillSwitch = true,
            TelegramProxy = true,
            LogsEnabled = false,
        };
        var pending = Snapshot(changedSettings);

        string FormatDns(string ip) => ip switch
        {
            "1.1.1.1" => "Cloudflare",
            "9.9.9.9" => "Quad9",
            _ => ip,
        };

        var diff = PendingChangesDiff.Compute(baseline, pending, FormatDns);
        Assert.Contains(diff, d => d.Key == "mode.engines" && d.Category == PendingChangesDiff.CategoryMode);
        Assert.Contains(diff, d => d.Key == "splitdns.direct" && d.OldValue == "Cloudflare" && d.NewValue == "Quad9");
        Assert.Contains(diff, d => d.Key == "splitdns.desync_via" && d.Category == PendingChangesDiff.CategorySplitDns);
        Assert.Contains(diff, d => d.Key == "desync.preset" && d.Category == PendingChangesDiff.CategoryDesync);
        Assert.Contains(diff, d => d.Key == "desync.game_filter" && d.OldValue == "Выкл" && d.NewValue == "Вкл");
        Assert.Contains(diff, d => d.Key == "vpn.warp" && d.Category == PendingChangesDiff.CategoryVpn);
        Assert.Contains(diff, d => d.Key == "vpn.kill_switch" && d.Category == PendingChangesDiff.CategoryVpn);
        Assert.Contains(diff, d => d.Key == "tgproxy.enabled" && d.Category == PendingChangesDiff.CategoryTgProxy);
        Assert.Contains(diff, d => d.Key == "logs.enabled" && d.Category == PendingChangesDiff.CategoryLogs);

        // Откат одного ключа очищает ровно его и не трогает остальные.
        var afterOne = PendingChangesDiff.RevertOne(baseline, pending, "splitdns.direct");
        var diffAfterOne = PendingChangesDiff.Compute(baseline, afterOne, FormatDns);
        Assert.DoesNotContain(diffAfterOne, d => d.Key == "splitdns.direct");
        Assert.Equal(diff.Count - 1, diffAfterOne.Count);

        // Ручной возврат ещё одного ключа к baseline (auto-clear).
        var manualBack = afterOne with { Settings = afterOne.Settings with { GameFilter = false } };
        var diffManual = PendingChangesDiff.Compute(baseline, manualBack, FormatDns);
        Assert.DoesNotContain(diffManual, d => d.Key == "desync.game_filter");
    }

    [Fact]
    public void TracksPerRuleAddsRemovalsEditsAndOrderWithIndividualRevert()
    {
        var r1 = new UserRuleEntry { Match = MatchKind.Domain, Value = "*.youtube.com", Mode = RoutingMode.Desync };
        var r2 = new UserRuleEntry { Match = MatchKind.Domain, Value = "*.discord.com", Mode = RoutingMode.Proxy, Dns = "tunnel" };
        var r3 = new UserRuleEntry { Match = MatchKind.HostList, Value = "config/lists/own/work.txt", Mode = RoutingMode.Direct };

        var baseline = Snapshot(AppSettings.Fresh, r1, r2, r3);

        var r1Edited = r1 with { Mode = RoutingMode.Proxy, Dns = "direct" };
        var r4Added = new UserRuleEntry { Match = MatchKind.Domain, Value = "*.openai.com", Mode = RoutingMode.Proxy };
        // r2 удалён, r1 изменён, r4 добавлен, порядок r3 и r1 поменялся.
        var pending = Snapshot(AppSettings.Fresh, r3, r1Edited, r4Added);

        var diff = PendingChangesDiff.Compute(baseline, pending);
        Assert.Contains(diff, d => d.Category == PendingChangesDiff.CategoryRoutes && d.Key == "route:domain:*.youtube.com");
        Assert.Contains(diff, d => d.Category == PendingChangesDiff.CategoryRoutes && d.Key == "route:domain:*.discord.com");
        Assert.Contains(diff, d => d.Category == PendingChangesDiff.CategoryRoutes && d.Key == "route:domain:*.openai.com");
        Assert.Contains(diff, d => d.Category == PendingChangesDiff.CategoryRoutes && d.Key == PendingChangesDiff.RouteOrderKey);

        // Откат добавленного правила удаляет его.
        var s1 = PendingChangesDiff.RevertOne(baseline, pending, "route:domain:*.openai.com");
        Assert.DoesNotContain(s1.UserRules, r => r.Value == "*.openai.com");

        // Откат удалённого правила возвращает его обратно.
        var s2 = PendingChangesDiff.RevertOne(baseline, s1, "route:domain:*.discord.com");
        Assert.Contains(s2.UserRules, r => r.Value == "*.discord.com" && r.Dns == "tunnel");

        // Откат изменённого правила возвращает прежний режим и DNS.
        var s3 = PendingChangesDiff.RevertOne(baseline, s2, "route:domain:*.youtube.com");
        var restoredR1 = Assert.Single(s3.UserRules, r => r.Value == "*.youtube.com");
        Assert.Equal(RoutingMode.Desync, restoredR1.Mode);
        Assert.Null(restoredR1.Dns);

        // Откат порядка восстанавливает исходный порядок, после чего diff пуст.
        var s4 = PendingChangesDiff.RevertOne(baseline, s3, PendingChangesDiff.RouteOrderKey);
        Assert.Empty(PendingChangesDiff.Compute(baseline, s4));
    }

    [Fact]
    public void SupportsManyRuleLevelEntriesInRoutesCategory()
    {
        var baseRules = Enumerable.Range(1, 50)
            .Select(i => new UserRuleEntry { Match = MatchKind.Domain, Value = $"*.site{i}.example", Mode = RoutingMode.Direct })
            .ToArray();
        var pendingRules = baseRules.Select((r, i) => i < 25 ? r with { Mode = RoutingMode.Proxy } : r).ToArray();

        var diff = PendingChangesDiff.Compute(Snapshot(AppSettings.Fresh, baseRules), Snapshot(AppSettings.Fresh, pendingRules));
        Assert.Equal(25, diff.Count);
        Assert.All(diff, d => Assert.Equal(PendingChangesDiff.CategoryRoutes, d.Category));

        var groups = PendingChangesDiff.Group(diff);
        Assert.Single(groups);
        Assert.Equal(PendingChangesDiff.CategoryRoutes, groups[0].Category);
        Assert.Equal(25, groups[0].Items.Count);
    }

    [Fact]
    public void TracksProgramRoutesAndBypassProgramsPerItem()
    {
        var baseSnap = Snapshot(AppSettings.Fresh with
        {
            ProgramRoutes = [new ProgramRoute("game.exe", AutoFill: true)],
            TunnelBypassPrograms = ["qbittorrent.exe"],
        });
        var pendingSnap = Snapshot(AppSettings.Fresh with
        {
            ProgramRoutes = [new ProgramRoute("game.exe", AutoFill: false), new ProgramRoute("discord.exe", AutoFill: true)],
            TunnelBypassPrograms = ["qbittorrent.exe", "steam.exe"],
        });

        var diff = PendingChangesDiff.Compute(baseSnap, pendingSnap);
        Assert.Contains(diff, d => d.Key == "route:program:game.exe" && d.Category == PendingChangesDiff.CategoryRoutes);
        Assert.Contains(diff, d => d.Key == "route:program:discord.exe" && d.Category == PendingChangesDiff.CategoryRoutes);
        Assert.Contains(diff, d => d.Key == PendingChangesDiff.RouteBypassProgramsKey && d.Category == PendingChangesDiff.CategoryRoutes);

        var r1 = PendingChangesDiff.RevertOne(baseSnap, pendingSnap, "route:program:discord.exe");
        Assert.DoesNotContain(r1.Settings.ProgramRoutes, p => p.Program == "discord.exe");
        var r2 = PendingChangesDiff.RevertOne(baseSnap, r1, "route:program:game.exe");
        Assert.True(Assert.Single(r2.Settings.ProgramRoutes).AutoFill);
        var r3 = PendingChangesDiff.RevertOne(baseSnap, r2, PendingChangesDiff.RouteBypassProgramsKey);
        Assert.Empty(PendingChangesDiff.Compute(baseSnap, r3));
    }

    [Fact]
    public void ConfigSnapshotRoundTripsOnDiskWithSupervisorPid()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-pending-snap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "running-snapshot.json");
            var snap = new ConfigSnapshot
            {
                Settings = AppSettings.Fresh with { DnsServer = "9.9.9.9", TelegramProxy = true },
                UserRules = [new UserRuleEntry { Match = MatchKind.Domain, Value = "*.example.com", Mode = RoutingMode.Proxy, Dns = "tunnel" }],
                SupervisorProcessId = 4242,
            };

            snap.Save(path);
            var loaded = ConfigSnapshot.TryLoad(path);

            Assert.NotNull(loaded);
            Assert.Equal(4242, loaded!.SupervisorProcessId);
            Assert.Equal("9.9.9.9", loaded.Settings.DnsServer);
            Assert.True(loaded.Settings.TelegramProxy);
            Assert.Single(loaded.UserRules);
            Assert.Empty(PendingChangesDiff.Compute(snap, loaded));

            ConfigSnapshot.Clear(path);
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TracksAndRevertsAdapterDnsMode()
    {
        var baseSnap = Snapshot(AppSettings.Fresh with { AdapterDns = AdapterDnsMode.Keep });
        var pendingSnap = Snapshot(AppSettings.Fresh with { AdapterDns = AdapterDnsMode.Automatic });

        var diff = PendingChangesDiff.Compute(baseSnap, pendingSnap);
        var item = Assert.Single(diff);
        Assert.Equal("dns.adapter", item.Key);
        Assert.Equal(PendingChangesDiff.CategoryDns, item.Category);
        Assert.Equal("Не трогать → Автоматически", item.Transition);

        var revertedOne = PendingChangesDiff.RevertOne(baseSnap, pendingSnap, "dns.adapter");
        Assert.Equal(AdapterDnsMode.Keep, revertedOne.Settings.AdapterDns);
        Assert.Empty(PendingChangesDiff.Compute(baseSnap, revertedOne));

        var pendingResolver = Snapshot(AppSettings.Fresh with { AdapterDns = AdapterDnsMode.Resolver, Theme = "light" });
        var revertedAll = PendingChangesDiff.RevertAll(baseSnap, pendingResolver);
        Assert.Equal(AdapterDnsMode.Keep, revertedAll.Settings.AdapterDns);
        Assert.Equal("light", revertedAll.Settings.Theme);
    }

    [Fact]
    public void ExcludesYoutubeAndDiscordAutoTuneFromDiffAndRevertAll()
    {
        var baseSnap = Snapshot(AppSettings.Fresh);
        var pendingSnap = Snapshot(AppSettings.Fresh with
        {
            Youtube = new YoutubeTune { DropQuic = true, Summary = "test yt" },
            Discord = new DiscordTune { MainRecipeId = "test-dc", Summary = "test dc" },
        });

        Assert.Empty(PendingChangesDiff.Compute(baseSnap, pendingSnap));

        var withGameFilter = pendingSnap with { Settings = pendingSnap.Settings with { GameFilter = true } };
        var revertedAll = PendingChangesDiff.RevertAll(baseSnap, withGameFilter);
        Assert.False(revertedAll.Settings.GameFilter);
        Assert.Equal("test yt", revertedAll.Settings.Youtube?.Summary);
        Assert.Equal("test dc", revertedAll.Settings.Discord?.Summary);
    }

    [Fact]
    public void ExcludesDnsAutoFlagWhileTrackingResultingDnsServer()
    {
        var baseSnap = Snapshot(AppSettings.Fresh with { DnsAuto = false, DnsServer = "1.1.1.1" });
        var autoOnly = Snapshot(AppSettings.Fresh with { DnsAuto = true, DnsServer = "1.1.1.1" });

        Assert.Empty(PendingChangesDiff.Compute(baseSnap, autoOnly));

        var autoWithNewServer = Snapshot(AppSettings.Fresh with { DnsAuto = true, DnsServer = "9.9.9.9" });
        var diff = PendingChangesDiff.Compute(baseSnap, autoWithNewServer);
        var item = Assert.Single(diff);
        Assert.Equal("dns.server", item.Key);

        var revertedAll = PendingChangesDiff.RevertAll(baseSnap, autoWithNewServer);
        Assert.Equal("1.1.1.1", revertedAll.Settings.DnsServer);
        Assert.True(revertedAll.Settings.DnsAuto);
    }

    [Fact]
    public void LocalProxyCardHideIsTrackedAsLocalProxyActiveAndRestoresCardOnRevert()
    {
        var baseSnap = Snapshot(AppSettings.Fresh with { LocalProxyOn = true, LocalProxyCard = true });
        var hiddenCard = Snapshot(baseSnap.Settings with { LocalProxyCard = false, LocalProxyOn = false });

        var diff = PendingChangesDiff.Compute(baseSnap, hiddenCard);
        var item = Assert.Single(diff);
        Assert.Equal("vpn.local_proxy", item.Key);
        Assert.Equal("Вкл → Выкл", item.Transition);

        var revertedOne = PendingChangesDiff.RevertOne(baseSnap, hiddenCard, "vpn.local_proxy");
        Assert.True(revertedOne.Settings.LocalProxyOn);
        Assert.True(revertedOne.Settings.LocalProxyCardShown);
        Assert.True(revertedOne.Settings.LocalProxyActive);
        Assert.Empty(PendingChangesDiff.Compute(baseSnap, revertedOne));

        var revertedAll = PendingChangesDiff.RevertAll(baseSnap, hiddenCard);
        Assert.True(revertedAll.Settings.LocalProxyActive);
        Assert.Empty(PendingChangesDiff.Compute(baseSnap, revertedAll));
    }

    [Fact]
    public void TelegramProxyWithAlwaysModeHotAppliesWithoutPendingChanges()
    {
        var baseSnap = Snapshot(AppSettings.Fresh with
        {
            TelegramProxy = true,
            TelegramProxyAlways = true,
            TelegramProxyDirect = false,
            TelegramProxyCfTimeout = 10,
        });
        var hotEdited = Snapshot(baseSnap.Settings with
        {
            TelegramProxyDirect = true,
            TelegramProxyDirectOther = true,
            TelegramProxyLan = true,
            TelegramProxySocks = true,
            TelegramProxyCfTimeout = 5,
            TelegramProxyWorkerDomains = "my.workers.dev",
        });

        Assert.Empty(PendingChangesDiff.Compute(baseSnap, hotEdited));

        // При RevertAll чужих правок горячие настройки TG Proxy в режиме Always не затираются.
        var mixed = hotEdited with { Settings = hotEdited.Settings with { GameFilter = true } };
        var reverted = PendingChangesDiff.RevertAll(baseSnap, mixed);
        Assert.False(reverted.Settings.GameFilter);
        Assert.True(reverted.Settings.TelegramProxyDirect);
        Assert.True(reverted.Settings.TelegramProxyLan);
        Assert.Equal("my.workers.dev", reverted.Settings.TelegramProxyWorkerDomains);

        // Но переход с TelegramProxyWithEngines=true на Always=true обязан попасть в diff (супервизор держит порт).
        var byEngines = Snapshot(AppSettings.Fresh with { TelegramProxy = true, TelegramProxyAlways = false });
        var switchedToAlways = Snapshot(byEngines.Settings with { TelegramProxyAlways = true });
        var switchDiff = PendingChangesDiff.Compute(byEngines, switchedToAlways);
        Assert.Contains(switchDiff, d => d.Key == "tgproxy.always");
    }

    [Fact]
    public void LegacyDnsEngineInDesyncRevertRestoresEffectiveFlag()
    {
        var legacyBase = Snapshot(AppSettings.Fresh with
        {
            DnsMode = null,
            DnsVia = DnsRoute.Tunnel,
            DnsEngineInDesync = null,
        });
        Assert.True(legacyBase.Settings.EffectiveDnsEngineInDesync);

        var edited = Snapshot(legacyBase.Settings with
        {
            DnsMode = DnsMode.Direct,
            DnsVia = DnsRoute.Direct,
            DnsEngineInDesync = false,
        });

        var diff = PendingChangesDiff.Compute(legacyBase, edited);
        Assert.Contains(diff, d => d.Key == "dns.engine_in_desync" && d.Transition == "Вкл → Выкл");

        var reverted = PendingChangesDiff.RevertOne(legacyBase, edited, "dns.engine_in_desync");
        Assert.True(reverted.Settings.EffectiveDnsEngineInDesync);
        Assert.DoesNotContain(PendingChangesDiff.Compute(legacyBase, reverted), d => d.Key == "dns.engine_in_desync");
    }

    [Fact]
    public void DescribeRuleCoversUdpRecipeAndPinHostsAndNeverEmitsIdenticalLabels()
    {
        var procBase = new UserRuleEntry
        {
            Match = MatchKind.Process,
            Value = "game.exe",
            Mode = RoutingMode.Desync,
            UdpRecipe = "game-filter",
        };
        var procChanged = procBase with { UdpRecipe = "game-udp-fake" };

        var procDiff = PendingChangesDiff.Compute(Snapshot(AppSettings.Fresh, procBase), Snapshot(AppSettings.Fresh, procChanged));
        var procItem = Assert.Single(procDiff);
        Assert.NotEqual(procItem.OldValue, procItem.NewValue);
        Assert.Contains("game-filter", procItem.OldValue);
        Assert.Contains("game-udp-fake", procItem.NewValue);

        var pinBase = new UserRuleEntry
        {
            Match = MatchKind.HostList,
            Value = "config/lists/discord.txt",
            Mode = RoutingMode.Direct,
            Special = RouteSpecial.RelayPin,
            Pin = "zapret",
            PinHosts = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["discord.com"] = ["1.2.3.4"],
            },
        };
        var pinChanged = pinBase with
        {
            PinHosts = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["discord.com"] = ["5.6.7.8"],
            },
        };

        var pinDiff = PendingChangesDiff.Compute(Snapshot(AppSettings.Fresh, pinBase), Snapshot(AppSettings.Fresh, pinChanged));
        var pinItem = Assert.Single(pinDiff);
        Assert.NotEqual(pinItem.OldValue, pinItem.NewValue);
    }

    [Fact]
    public void DistinctLabelsForSubscriptionSwapSameCountCollectionsAndPools()
    {
        var p1 = new ServerPool("p1", "Стримы", ["DE-1", "NL-1"]);
        var p1Renamed = p1 with { Name = "Игры" };
        var p1Swapped = p1 with { Servers = ["DE-1", "FI-1"] };
        var pNew = new ServerPool("p2", "Работа", ["US-1"]);

        var baseSnap = Snapshot(AppSettings.Fresh with
        {
            SubscriptionUrl = "https://panel.example/sub/old-secret-token",
            DnsProfiles = [new DnsProfile { Id = "work", Name = "Work", Server = "https://dns.example/a" }],
            AutoPickExcluded = ["DE-1"],
            TunnelBypassPrograms = ["a.exe"],
            Pools = [p1],
        });

        var pendingSnap = Snapshot(baseSnap.Settings with
        {
            SubscriptionUrl = "https://panel.example/sub/new-secret-token",
            DnsProfiles = [new DnsProfile { Id = "work", Name = "Work", Server = "https://dns.example/b" }],
            AutoPickExcluded = ["NL-1"],
            TunnelBypassPrograms = ["b.exe"],
            Pools = [p1Renamed, pNew],
        });

        var diff = PendingChangesDiff.Compute(baseSnap, pendingSnap);
        Assert.All(diff, d => Assert.NotEqual(d.OldValue, d.NewValue));

        var sub = Assert.Single(diff, d => d.Key == "vpn.subscription");
        Assert.Equal("прежняя ссылка → новая ссылка", sub.Transition);
        Assert.DoesNotContain("secret-token", sub.Transition);

        var addedPool = Assert.Single(diff, d => d.Key == "vpn.pool:p2");
        Assert.Equal("не было", addedPool.OldValue);

        var swappedPoolDiff = PendingChangesDiff.Compute(
            Snapshot(AppSettings.Fresh with { Pools = [p1] }),
            Snapshot(AppSettings.Fresh with { Pools = [p1Swapped] }));
        var swappedPool = Assert.Single(swappedPoolDiff);
        Assert.NotEqual(swappedPool.OldValue, swappedPool.NewValue);
    }

    [Fact]
    public void ConfigSnapshotSaveRedactsSecretsAndKeepsDiffWorkingAfterReload()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-pending-secret-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "running-snapshot.json");
            const string rawSub = "https://secret.example/sub/super-secret-url-123";
            const string rawTgSecret = "0123456789abcdef0123456789abcdef";

            var live = new ConfigSnapshot
            {
                Settings = AppSettings.Fresh with
                {
                    SubscriptionUrl = rawSub,
                    TelegramProxySecret = rawTgSecret,
                },
                SupervisorProcessId = 4242,
            };

            live.Save(path);
            var diskJson = File.ReadAllText(path);
            Assert.DoesNotContain(rawSub, diskJson);
            Assert.DoesNotContain(rawTgSecret, diskJson);

            var loaded = ConfigSnapshot.TryLoad(path);
            Assert.NotNull(loaded);
            Assert.Null(loaded!.Settings.TelegramProxySecret);
            Assert.True(ConfigSnapshot.IsRedactedSecret(loaded.Settings.SubscriptionUrl));

            // С тем же URL на диске diff пуст.
            Assert.Empty(PendingChangesDiff.Compute(loaded, live));

            // При смене URL diff виден, но CanRevert=false и откат не записывает хэш в настройки.
            var changed = live with { Settings = live.Settings with { SubscriptionUrl = "https://other.example/sub/new", GameFilter = true } };
            var diff = PendingChangesDiff.Compute(loaded, changed);
            var subChange = Assert.Single(diff, d => d.Key == "vpn.subscription");
            Assert.False(subChange.CanRevert);

            var revertedAll = PendingChangesDiff.RevertAll(loaded, changed);
            Assert.False(revertedAll.Settings.GameFilter);
            Assert.Equal("https://other.example/sub/new", revertedAll.Settings.SubscriptionUrl);
            Assert.False(ConfigSnapshot.IsRedactedSecret(revertedAll.Settings.SubscriptionUrl));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PendingChangeTransitionOmitsArrowWhenOldValueIsEmptyAndOrdersExternalCategories()
    {
        var single = new PendingChange("ext:hosts:pins", PendingChangesDiff.CategoryHosts, "Пины в hosts", "", "изменены", CanRevert: false);
        var pair = new PendingChange("ext:mod:nz-bench", PendingChangesDiff.CategoryMods, "Мод «NZ Bench»", "Выкл", "Вкл", CanRevert: false);
        var other = new PendingChange("ext:notice:x", PendingChangesDiff.CategoryOther, "Прочее событие", "", "применится после перезапуска", CanRevert: false);

        Assert.Equal("изменены", single.Transition);
        Assert.Equal("Выкл → Вкл", pair.Transition);

        var groups = PendingChangesDiff.Group([other, single, pair]);
        Assert.Equal(
            [PendingChangesDiff.CategoryMods, PendingChangesDiff.CategoryHosts, PendingChangesDiff.CategoryOther],
            groups.Select(g => g.Category).ToArray());
    }
}

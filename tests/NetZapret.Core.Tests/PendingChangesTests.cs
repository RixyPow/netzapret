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
}

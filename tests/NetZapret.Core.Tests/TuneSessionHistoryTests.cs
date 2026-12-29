using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class TuneSessionHistoryTests
{
    private static UserRuleEntry Rule(MatchKind match, string value, RoutingMode mode, string? recipe = null) => new()
    {
        Match = match,
        Value = value,
        Mode = mode,
        Recipe = recipe,
        Enabled = true,
    };

    [Fact]
    public void MergeCleanup_preserves_earliest_previous_rule_backup_and_deduplicates_hosts_and_swaps()
    {
        var origRule1 = Rule(MatchKind.Domain, "discord.com", RoutingMode.Direct);
        var intermediateRule1 = Rule(MatchKind.Domain, "discord.com", RoutingMode.Desync, recipe: "multidisorder");
        var origRule2 = Rule(MatchKind.HostList, "config/lists/discord-media.txt", RoutingMode.Desync, recipe: "syndata");

        var swap1 = new FakeSwap("Universal V14", "discord.media (voice RTC)", 0, "fake_default_tls");
        var swap2 = new FakeSwap("Universal V14", "youtube.com (QUIC по имени)", 0, "fake_default_quic");

        var step1 = new TuneCleanupApplied(
            RemovedForeignHosts: [new RemovedForeignHost("162.159.135.232", "discord.com", "flowseal")],
            HostsBackup: "hosts.bak.1",
            AppliedRuleFixes:
            [
                new AppliedRuleFix(
                    new TuneRuleFix(TuneRuleFixKind.RemoveShieldRule, MatchKind.Domain, "discord.com", "discord.com", "напрямую"),
                    origRule1,
                    Removed: true),
            ],
            RemovedFakeSwaps: [swap1]);

        var step2 = new TuneCleanupApplied(
            RemovedForeignHosts:
            [
                new RemovedForeignHost("162.159.135.232", "discord.com.", "dup"),
                new RemovedForeignHost("162.159.136.232", "updates.discord.com", null),
            ],
            HostsBackup: "hosts.bak.2",
            AppliedRuleFixes:
            [
                new AppliedRuleFix(
                    new TuneRuleFix(TuneRuleFixKind.ClearManualRecipe, MatchKind.Domain, "discord.com", "discord.com", "рецепт"),
                    intermediateRule1,
                    Removed: false),
                new AppliedRuleFix(
                    new TuneRuleFix(TuneRuleFixKind.ClearManualRecipe, MatchKind.HostList, "config/lists/discord-media.txt", "Discord — Голос", "рецепт"),
                    origRule2,
                    Removed: true),
            ],
            RemovedFakeSwaps: [swap1 with { Blob = "other_blob" }, swap2]);

        var merged = TuneSessionMerge.MergeCleanup(step1, step2);

        Assert.Equal("hosts.bak.1", merged.HostsBackup);
        Assert.Equal(2, merged.RemovedForeignHosts.Count);
        Assert.Equal("flowseal", merged.RemovedForeignHosts[0].Note);
        Assert.Equal("updates.discord.com", merged.RemovedForeignHosts[1].Name);

        Assert.Equal(2, merged.AppliedRuleFixes.Count);
        Assert.Equal(origRule1, merged.AppliedRuleFixes[0].Previous);
        Assert.Equal(origRule2, merged.AppliedRuleFixes[1].Previous);

        Assert.Equal(2, merged.RemovedFakeSwaps.Count);
        Assert.Equal("fake_default_tls", merged.RemovedFakeSwaps[0].Blob);
        Assert.Equal(swap2, merged.RemovedFakeSwaps[1]);
    }

    [Fact]
    public void MergePins_keeps_latest_applied_and_earliest_previous_while_preserving_other_lists()
    {
        var originalDiscordRule = Rule(MatchKind.HostList, "config/lists/discord.txt", RoutingMode.Desync, recipe: "multidisorder");
        var pin1Applied = new UserRuleEntry
        {
            Match = MatchKind.HostList,
            Value = "config/lists/discord.txt",
            Mode = RoutingMode.Desync,
            Special = RouteSpecial.ServicePin,
            Pin = "discord",
            Enabled = true,
        };
        var pin2Applied = pin1Applied with { Pin = "discord-alt" };
        var pinImagesApplied = new UserRuleEntry
        {
            Match = MatchKind.HostList,
            Value = "config/lists/discord-images.txt",
            Mode = RoutingMode.Desync,
            Special = RouteSpecial.ServicePin,
            Pin = "discord-images",
            Enabled = true,
        };

        var step1Pins = new[]
        {
            new AppliedServicePin("discord", "Discord", pin1Applied, originalDiscordRule),
        };
        var step2Pins = new[]
        {
            new AppliedServicePin("discord-alt", "Discord Alt", pin2Applied, pin1Applied),
            new AppliedServicePin("discord-images", "Discord Images", pinImagesApplied, Previous: null),
        };

        var merged = TuneSessionMerge.MergePins(step1Pins, step2Pins);

        Assert.Equal(2, merged.Count);
        Assert.Equal("discord-alt", merged[0].SolutionId);
        Assert.Equal(pin2Applied, merged[0].Applied);
        Assert.Equal(originalDiscordRule, merged[0].Previous);
        Assert.Equal("discord-images", merged[1].SolutionId);
        Assert.Null(merged[1].Previous);
    }

    [Fact]
    public void MergePinIds_combines_existing_and_added_without_duplicates()
    {
        var applied = new UserRuleEntry
        {
            Match = MatchKind.HostList,
            Value = "config/lists/discord-images.txt",
            Mode = RoutingMode.Desync,
            Special = RouteSpecial.ServicePin,
            Pin = "discord-images",
            Enabled = true,
        };

        var ids = TuneSessionMerge.MergePinIds(
            ["discord"],
            [
                new AppliedServicePin("DISCORD", "Discord", applied, null),
                new AppliedServicePin("discord-images", "Discord Images", applied, null),
            ]);

        Assert.Equal(["discord", "discord-images"], ids);
    }

    [Fact]
    public void TuneRollbackSession_preserves_step1_after_step2_auto_rollback_and_resets_all_on_manual_rollback()
    {
        var session = new TuneRollbackSession<DiscordTune>();
        var initialTune = new DiscordTune { VoiceFakeBlob = "stun.bin" };
        var tuneAfterStep1 = new DiscordTune { VoiceFakeBlob = "stun2.bin" };

        var step1Cleanup = new TuneCleanupApplied(
            RemovedForeignHosts: [new RemovedForeignHost("162.159.135.232", "discord.com", null)],
            HostsBackup: "hosts.bak.1",
            AppliedRuleFixes: [],
            RemovedFakeSwaps: [new FakeSwap("Universal V14", "updates.discord.com", 0, "fake_default_tls")]);

        var step2PinRule = new UserRuleEntry
        {
            Match = MatchKind.HostList,
            Value = "config/lists/discord-images.txt",
            Mode = RoutingMode.Desync,
            Special = RouteSpecial.ServicePin,
            Pin = "discord-images",
            Enabled = true,
        };
        var step2Pins = new[] { new AppliedServicePin("discord-images", "Discord Images", step2PinRule, null) };
        var step2Cleanup = new TuneCleanupApplied(
            RemovedForeignHosts: [],
            HostsBackup: null,
            AppliedRuleFixes:
            [
                new AppliedRuleFix(
                    new TuneRuleFix(TuneRuleFixKind.ClearManualRecipe, MatchKind.HostList, "config/lists/discord-media.txt", "Голос", "рецепт"),
                    Rule(MatchKind.HostList, "config/lists/discord-media.txt", RoutingMode.Desync, recipe: "syndata"),
                    Removed: true),
            ],
            RemovedFakeSwaps: []);

        // Шаг 1: чистим битые hosts и переключаем перехват Sites -> Preset.
        session.RecordStep(
            stepPreviousTune: initialTune,
            stepPreviousCapture: CaptureWidth.Sites,
            stepChangedCapture: true,
            stepPins: [],
            stepHaveIpV6: false,
            stepCleanup: step1Cleanup);

        // Шаг 2 («Перемерить → Применить»): запоминаем снимок до 2-го шага и записываем 2-й шаг.
        var snapshotBeforeStep2 = session.CaptureSnapshot();
        session.RecordStep(
            stepPreviousTune: tuneAfterStep1,
            stepPreviousCapture: CaptureWidth.Preset,
            stepChangedCapture: false,
            stepPins: step2Pins,
            stepHaveIpV6: true,
            stepCleanup: step2Cleanup);

        // В накопленной сессии сохранены исходные значения до 1-го шага и объединены оба шага.
        Assert.True(session.HasApplied);
        Assert.Equal(initialTune, session.InitialTune);
        Assert.Equal(CaptureWidth.Sites, session.InitialCapture);
        Assert.True(session.CaptureChanged);
        Assert.Single(session.Pins);
        Assert.True(session.HaveIpV6);
        Assert.Single(session.Cleanup.RemovedForeignHosts);
        Assert.Single(session.Cleanup.AppliedRuleFixes);
        Assert.Single(session.Cleanup.RemovedFakeSwaps);

        // Сценарий A: перезамер на 2-м шаге стал хуже — автооткат снимает только шаг 2,
        // а сессия возвращается к снимку после 1-го шага (битые hosts с 1-го шага не возвращаются).
        session.Restore(snapshotBeforeStep2);
        Assert.True(session.HasApplied);
        Assert.Equal(initialTune, session.InitialTune);
        Assert.Equal(CaptureWidth.Sites, session.InitialCapture);
        Assert.True(session.CaptureChanged);
        Assert.Empty(session.Pins);
        Assert.False(session.HaveIpV6);
        Assert.Single(session.Cleanup.RemovedForeignHosts);
        Assert.Empty(session.Cleanup.AppliedRuleFixes);
        Assert.Single(session.Cleanup.RemovedFakeSwaps);

        // Сценарий B: ручная кнопка «Откатить» откатывает всю сессию целиком и сбрасывает историю.
        session.Reset();
        Assert.False(session.HasApplied);
        Assert.Null(session.InitialTune);
        Assert.Null(session.InitialCapture);
        Assert.False(session.CaptureChanged);
        Assert.Empty(session.Pins);
        Assert.False(session.Cleanup.Any);
    }

    /// <summary>
    /// Отчёт NZ-26E47D (29.12): при запуске автонастройки в режиме «Туннель» пользователь
    /// получал «десинк не работает — настраивать нечего; запустите движки» и решал, что сломан десинк.
    /// <see cref="TuneCleanup.ExplainNoDesync"/> обязан чётко отличать режим «Туннель» / «Без исключений»,
    /// выключенный десинк, отсутствие пресета, неперезапущенный winws2 и остановленные движки.
    /// </summary>
    [Fact]
    public void ExplainNoDesync_distinguishes_tunnel_mode_from_stopped_engines()
    {
        var tunnel = new AppSettings().With(EngineChoice.FromMode(OperatingMode.ProxyAll));
        var tunnelRunning = TuneCleanup.ExplainNoDesync(tunnel, supervisorAlive: true, "Discord");
        Assert.Contains("Туннель", tunnelRunning);
        Assert.Contains("Discord идёт через VPN", tunnelRunning);
        Assert.Contains(WorkModes.RouteName, tunnelRunning);
        Assert.DoesNotContain("запустите движки", tunnelRunning);

        var tunnelStopped = TuneCleanup.ExplainNoDesync(tunnel, supervisorAlive: false, "YouTube");
        Assert.Contains("Туннель", tunnelStopped);
        Assert.Contains("движки остановлены", tunnelStopped);
        Assert.Contains("YouTube", tunnelStopped);

        var strict = new AppSettings().With(EngineChoice.FromMode(OperatingMode.ProxyStrict));
        var strictRunning = TuneCleanup.ExplainNoDesync(strict, supervisorAlive: true, "Discord");
        Assert.Contains("Туннель (без исключений)", strictRunning);
        Assert.DoesNotContain("запустите движки", strictRunning);

        var off = new AppSettings().With(EngineChoice.FromMode(OperatingMode.Off));
        Assert.Contains("Десинк выключен", TuneCleanup.ExplainNoDesync(off, supervisorAlive: false, "Discord"));

        var noPreset = new AppSettings { PresetName = null }.With(EngineChoice.FromMode(OperatingMode.Selective));
        Assert.Contains("Пресет десинка не выбран", TuneCleanup.ExplainNoDesync(noPreset, supervisorAlive: true, "Discord"));

        var hybrid = new AppSettings { PresetName = "Universal V15 Lite" }.With(EngineChoice.FromMode(OperatingMode.Selective));
        Assert.Contains("перезапустите движки", TuneCleanup.ExplainNoDesync(hybrid, supervisorAlive: true, "Discord"));
        Assert.Contains("запустите движки", TuneCleanup.ExplainNoDesync(hybrid, supervisorAlive: false, "Discord"));
    }

    [Fact]
    public void VideoNodesRun_Recipe_explains_tunnel_mode_when_desync_is_off()
    {
        var tunnel = new AppSettings().With(EngineChoice.FromMode(OperatingMode.ProxyAll));
        var strict = new AppSettings().With(EngineChoice.FromMode(OperatingMode.ProxyStrict));
        var hybrid = new AppSettings().With(EngineChoice.FromMode(OperatingMode.Selective));

        Assert.Equal("Режим «Туннель»: десинк выключен, трафик идёт через VPN.", VideoNodesRun.Recipe(tunnel, desync: false));
        Assert.Equal("Режим «Туннель (без исключений)»: десинк выключен, трафик идёт через VPN.", VideoNodesRun.Recipe(strict, desync: false));
        Assert.Equal("Десинк не работает: числа ниже — о сети без обхода.", VideoNodesRun.Recipe(hybrid, desync: false));
    }
}

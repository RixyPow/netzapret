using System.Net;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Автонастройка Discord (12.12): решения по симптомам и замеру (<see cref="DiscordTuner"/>),
/// надстройка поверх пресета (<see cref="DiscordAddon"/>), разбор логов и сравнение «было → стало».
/// </summary>
public sealed class DiscordTuneTests
{
    private static DiscordTargetResult Target(
        DiscordPartKind kind,
        bool healthy = true,
        bool tcpOk = true,
        bool? asideTcpOk = null,
        bool tunnelled = false,
        int quicOk = 3,
        int quicTries = 0,
        string? address = "162.159.135.232",
        bool fromLog = false)
    {
        var spec = DiscordNodes.Specs.First(s => s.Kind == kind);
        return new DiscordTargetResult
        {
            Kind = kind,
            Label = spec.Label,
            DnsHost = spec.DnsHost,
            Sni = spec.Sni,
            Port = spec.Port,
            Address = address,
            Tunnelled = tunnelled,
            Tries = address is null || tunnelled ? 0 : 2,
            TcpOk = address is null || tunnelled ? 0 : (tcpOk ? 2 : 0),
            TlsOk = address is null || tunnelled ? 0 : (healthy ? 2 : 0),
            BestTcpMs = tcpOk ? 25 : null,
            BestTlsMs = healthy ? 65 : null,
            AsideTcpOk = asideTcpOk,
            QuicTries = quicTries,
            QuicOk = quicOk,
            FromLog = fromLog,
        };
    }

    private static DiscordProbeReport HealthyReport(
        VoiceUdpResult? udp = null,
        DiscordLogInsights? log = null,
        IReadOnlyList<string>? foreignHosts = null,
        params DiscordTargetResult[] overrides)
    {
        var map = DiscordNodes.Specs.ToDictionary(
            s => s.Kind,
            s => Target(s.Kind, quicTries: s.MeasureQuic ? 3 : 0, quicOk: s.MeasureQuic ? 3 : 0));

        foreach (var ov in overrides)
            map[ov.Kind] = ov;

        return new DiscordProbeReport
        {
            Targets = DiscordNodes.Specs.Select(s => map[s.Kind]).ToList(),
            Udp = udp,
            Log = log ?? new DiscordLogInsights(),
            ForeignHosts = foreignHosts ?? [],
            Desync = true,
            Aside = true,
            PresetName = "Universal V14 Lite",
        };
    }

    private static DiscordTunerContext V14Context(
        DiscordTune? current = null,
        CaptureWidth capture = CaptureWidth.Preset,
        bool voiceVpn = false,
        bool ipFallbackOff = false,
        string? currentVoiceBlob = "quic_initial_www_google_com.bin") => new()
    {
        CurrentTune = current,
        PresetHasQuic = true,
        PresetHasVoiceIpFallback = false,
        CurrentVoiceBlob = currentVoiceBlob,
        AvailableVoiceBlobs = DiscordTuner.VoiceBlobLadder,
        CaptureWidth = capture,
        VoiceRoutedToVpn = voiceVpn,
        IpFallbackUserOff = ipFallbackOff,
    };

    [Fact]
    public void HealthyDiscordNeedsNothing()
    {
        var report = HealthyReport(udp: new VoiceUdpResult("35.214.231.37:50000", true, true, 42, "ответ IP Discovery за 42 мс"));
        var decision = DiscordTuner.Decide(report, DiscordSymptoms.None, context: V14Context());

        var tune = Assert.IsType<DiscordTune>(decision.Tune);
        Assert.False(tune.Active);
        Assert.False(decision.NothingLeft);
        Assert.False(decision.VoiceNeedsVpn);
        Assert.False(decision.SuggestCapturePreset);
    }

    [Fact]
    public void SynBlockedUnderDesyncExcludesDiscordCloudflareFromIpFallback()
    {
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Main, healthy: false, tcpOk: false, asideTcpOk: true),
            Target(DiscordPartKind.VoiceControl443, healthy: false, tcpOk: false, asideTcpOk: true),
        ]);

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.ChatOrGateway, context: V14Context());
        var tune = Assert.IsType<DiscordTune>(decision.Tune);

        Assert.Equal(DiscordIpFallbackMode.ExcludeDiscordCloudflare, tune.IpFallback);
        Assert.False(decision.NothingLeft);
        Assert.Contains(decision.Choices, c => c.What.Contains("IP fallback", StringComparison.Ordinal) && c.On);
    }

    [Fact]
    public void BlockedByIpEvenAsideSetsNothingLeft()
    {
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.VoiceControl443, healthy: false, tcpOk: false, asideTcpOk: false),
            Target(DiscordPartKind.VoiceControl2083, healthy: false, tcpOk: false, asideTcpOk: false),
        ]);

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.VoiceConnect, context: V14Context());
        Assert.True(decision.NothingLeft);
        Assert.Contains(decision.Choices, c => c.Verdict.Contains("VPN", StringComparison.Ordinal));
    }

    [Fact]
    public void FailedTcpPartsApplyPickedRecipesFromTrial()
    {
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Updates, healthy: false, tcpOk: true),
            Target(DiscordPartKind.Main, healthy: false, tcpOk: true),
            Target(DiscordPartKind.Cdn, healthy: false, tcpOk: true, quicTries: 3, quicOk: 3),
            Target(DiscordPartKind.VoiceControl2083, healthy: false, tcpOk: true),
        ]);

        var trials = new DiscordTrialResults
        {
            Updates = new DiscordRecipePick("fake-multidisorder", "Подделка и разрез по имени", "открыл updates.discord.com:443", 1),
            Main = new DiscordRecipePick("hostfakesplit", "Разрез с одним белым именем", "открыл discord.com:443", 3),
            Images = new DiscordRecipePick("seqovl-4pda", "Наложение приветствием 4pda", "открыл cdn.discordapp.com:443", 4),
            ImagesIncludeCdn = true,
            VoiceControl = new DiscordRecipePick("multidisorder", "Разрез по имени", "открыл finland1234.discord.media:2083", 2),
        };

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.None, trials, V14Context());
        var tune = Assert.IsType<DiscordTune>(decision.Tune);

        Assert.Equal("fake-multidisorder", tune.UpdatesRecipeId);
        Assert.Equal("hostfakesplit", tune.MainRecipeId);
        Assert.Equal("seqovl-4pda", tune.ImagesRecipeId);
        Assert.True(tune.ImagesIncludeCdn);
        Assert.Equal("multidisorder", tune.VoiceControlRecipeId);
        Assert.False(decision.NothingLeft);
    }

    [Fact]
    public void OldPresetWithoutQuicSectionGetsEnsureFake()
    {
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Cdn, quicTries: 3, quicOk: 0),
            Target(DiscordPartKind.Media, quicTries: 3, quicOk: 0),
            Target(DiscordPartKind.Images, quicTries: 3, quicOk: 0),
        ]);

        var ctx = V14Context() with { PresetHasQuic = false };
        var decision = DiscordTuner.Decide(report, DiscordSymptoms.MediaOrImages, context: ctx);

        Assert.Equal(DiscordQuicMode.EnsureFake, decision.Tune!.QuicMode);
    }

    [Fact]
    public void V14WithDeadQuicDropsQuic()
    {
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Cdn, quicTries: 3, quicOk: 0),
            Target(DiscordPartKind.Media, quicTries: 3, quicOk: 0),
            Target(DiscordPartKind.Images, quicTries: 3, quicOk: 0),
        ]);

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.MediaOrImages, context: V14Context());
        Assert.Equal(DiscordQuicMode.Drop, decision.Tune!.QuicMode);
    }

    [Fact]
    public void VoiceLadderStepsThroughBlobsAndEndsWithVpnAdvice()
    {
        var logWithNoRoute = new DiscordLogInsights
        {
            LogFound = true,
            RecentAttempts =
            [
                new DiscordVoiceLearn.VoiceAttempt("2026-12-12 20:00:00", IPAddress.Parse("104.29.146.10"), 19298, "104.29.128.0/19", "NO_ROUTE"),
            ],
        };
        var report = HealthyReport(log: logWithNoRoute);

        // Шаг 1: стандартный quic_google → ACTIVE_DISCORD_UDP.bin
        var d1 = DiscordTuner.Decide(report, DiscordSymptoms.VoiceConnect, context: V14Context());
        Assert.True(d1.Tune!.VoiceIpFallback);
        Assert.Equal("ACTIVE_DISCORD_UDP.bin", d1.Tune.VoiceFakeBlob);
        Assert.False(d1.VoiceNeedsVpn);

        // Шаг 2: ACTIVE_DISCORD_UDP.bin уже стоял → quic_initial_vk_com.bin
        var d2 = DiscordTuner.Decide(report, DiscordSymptoms.VoiceConnect, context: V14Context(current: d1.Tune));
        Assert.Equal("quic_initial_vk_com.bin", d2.Tune!.VoiceFakeBlob);
        Assert.False(d2.VoiceNeedsVpn);

        // Шаг 3: quic_initial_vk_com.bin → stun2.bin
        var d3 = DiscordTuner.Decide(report, DiscordSymptoms.VoiceConnect, context: V14Context(current: d2.Tune));
        Assert.Equal("stun2.bin", d3.Tune!.VoiceFakeBlob);

        // Шаг 4: stun2.bin → stun.bin
        var d4 = DiscordTuner.Decide(report, DiscordSymptoms.VoiceConnect, context: V14Context(current: d3.Tune));
        Assert.Equal("stun.bin", d4.Tune!.VoiceFakeBlob);

        // Шаг 5: всё перебрали → честный совет про VPN
        var d5 = DiscordTuner.Decide(report, DiscordSymptoms.VoiceConnect, context: V14Context(current: d4.Tune));
        Assert.True(d5.VoiceNeedsVpn);
    }

    [Fact]
    public void CaptureSitesOnlySuggestsSwitchingToPresetForVoice()
    {
        var report = HealthyReport();
        var decision = DiscordTuner.Decide(
            report,
            DiscordSymptoms.VoiceConnect,
            context: V14Context(capture: CaptureWidth.Sites));

        Assert.True(decision.SuggestCapturePreset);
        Assert.Contains(decision.Choices, c => c.What == "Перехват десинка" && c.On);
    }

    [Fact]
    public void ForeignHostsAreAutoRemovedWhenPrivilegedAndWarnWithoutAdmin()
    {
        var report = HealthyReport(foreignHosts: ["discord.com", "cdn.discordapp.com"]);

        var autoFix = DiscordTuner.Decide(report, DiscordSymptoms.None, context: V14Context());
        Assert.Equal(["discord.com", "cdn.discordapp.com"], autoFix.RemoveForeignHosts);
        Assert.Contains(autoFix.Choices, c => c.What == "Файл hosts" && c.On && c.Tone == DiscordChoiceTone.Accent);

        var noAdmin = DiscordTuner.Decide(report, DiscordSymptoms.None, context: V14Context() with { CanWriteHosts = false });
        Assert.Empty(noAdmin.RemoveForeignHosts);
        Assert.Contains(noAdmin.Choices, c => c.What == "Файл hosts" && !c.On && c.Tone == DiscordChoiceTone.Warn);
    }

    [Fact]
    public void VoiceRoutedToVpnIsUntouchedButNewSubnetsStillSuggested()
    {
        var log = new DiscordLogInsights { LogFound = true, MissingSubnets = ["35.214.224.0/20"] };
        var report = HealthyReport(log: log);
        var decision = DiscordTuner.Decide(report, DiscordSymptoms.VoiceConnect, context: V14Context(voiceVpn: true));

        Assert.False(decision.Tune!.VoiceIpFallback);
        Assert.Null(decision.Tune.VoiceFakeBlob);
        Assert.Equal(["35.214.224.0/20"], decision.NewVoiceSubnets);
    }

    [Fact]
    public void NoDnsResolutionReturnsNullTune()
    {
        var report = new DiscordProbeReport
        {
            Targets = DiscordNodes.Specs.Select(s => Target(s.Kind, address: null)).ToList(),
            Log = new DiscordLogInsights(),
            Desync = true,
            Aside = true,
        };

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.None, context: V14Context());
        Assert.Null(decision.Tune);
    }

    [Fact]
    public void PartialVoiceControlFailureWithoutVoiceSymptomDoesNotForceRecipe()
    {
        // Один порт отвечает (например, 2083), синтетический 443 молчит, жалоб на голос и сбоев в журнале нет:
        // автонастройка не навязывает лишний TCP-рецепт и не пугает «нужен VPN» (поймано 12.12).
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.VoiceControl443, healthy: false, tcpOk: true),
            Target(DiscordPartKind.VoiceControl2083, healthy: true, tcpOk: true),
        ]);

        Assert.False(DiscordTuner.NeedsVoiceControlFix(report, DiscordSymptoms.None));
        Assert.True(DiscordTuner.NeedsVoiceControlFix(report, DiscordSymptoms.VoiceConnect));

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.None, context: V14Context());
        Assert.False(decision.Tune!.Active);
        Assert.False(decision.NothingLeft);
        Assert.Contains(decision.Choices, c => c.What.Contains("Управление голосом", StringComparison.Ordinal) && c.Verdict.Contains("работает", StringComparison.Ordinal));
    }

    [Fact]
    public void FailedRealRtcServerFromLogTriggersVoiceControlFix()
    {
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.VoiceControl443, healthy: false, tcpOk: true, fromLog: true),
            Target(DiscordPartKind.VoiceControl2083, healthy: true, tcpOk: true),
        ]);

        Assert.True(DiscordTuner.NeedsVoiceControlFix(report, DiscordSymptoms.None));
    }

    [Fact]
    public void BuildSpecsUsesLatestRtcServerFromLog()
    {
        var specs443 = DiscordNodes.BuildSpecs(new DiscordVoiceLearn.RtcEndpoint("weu.discord.media", 443, "2026-12-12 23:24:19"));
        var vc443 = specs443.Single(s => s.Kind == DiscordPartKind.VoiceControl443);
        var vc2083 = specs443.Single(s => s.Kind == DiscordPartKind.VoiceControl2083);

        Assert.Equal("weu.discord.media", vc443.DnsHost);
        Assert.Equal("weu.discord.media", vc443.Sni);
        Assert.Equal(443, vc443.Port);
        Assert.True(vc443.FromLog);
        Assert.Equal(DiscordVoiceProbe.ControlHost, vc443.FallbackDnsHost);
        Assert.False(vc2083.FromLog);

        var specs2083 = DiscordNodes.BuildSpecs(new DiscordVoiceLearn.RtcEndpoint("rotterdam1.discord.media", 2083, "2026-12-12 23:24:19"));
        var vc2083Real = specs2083.Single(s => s.Kind == DiscordPartKind.VoiceControl2083);
        Assert.Equal("rotterdam1.discord.media", vc2083Real.DnsHost);
        Assert.Equal(2083, vc2083Real.Port);
        Assert.True(vc2083Real.FromLog);
        Assert.False(specs2083.Single(s => s.Kind == DiscordPartKind.VoiceControl443).FromLog);
    }

    [Theory]
    [InlineData(2053)]
    [InlineData(2087)]
    [InlineData(2096)]
    [InlineData(8443)]
    public void BuildSpecsKeepsPort443WhenLogHasNonStandardRtcPort(int nonStandardPort)
    {
        // Обсуждение #119 (27.12): нестандартный порт RTC из журнала (2053, 2087 и т. д.)
        // должен вставать в слот нестандартного порта (VoiceControl2083), не вытесняя проверку порта 443.
        var specs = DiscordNodes.BuildSpecs(
            new DiscordVoiceLearn.RtcEndpoint("c-ams13-1570b4da.discord.media", nonStandardPort, "2026-12-26 03:25:51"));
        var vc443 = specs.Single(s => s.Kind == DiscordPartKind.VoiceControl443);
        var vcAlt = specs.Single(s => s.Kind == DiscordPartKind.VoiceControl2083);

        Assert.Equal(443, vc443.Port);
        Assert.Equal(DiscordVoiceProbe.ControlHost, vc443.DnsHost);
        Assert.Equal(DiscordVoiceProbe.ControlSni, vc443.Sni);
        Assert.False(vc443.FromLog);

        Assert.Equal(nonStandardPort, vcAlt.Port);
        Assert.Equal($"Управление голосом ({nonStandardPort})", vcAlt.Label);
        Assert.Equal("c-ams13-1570b4da.discord.media", vcAlt.DnsHost);
        Assert.Equal("c-ams13-1570b4da.discord.media", vcAlt.Sni);
        Assert.Equal(DiscordVoiceProbe.ControlHost, vcAlt.FallbackDnsHost);
        Assert.True(vcAlt.FromLog);
    }

    [Fact]
    public void PartialVoiceControlPort443FailureWithPort2087ShowsActualPortAndStreamHint()
    {
        var vc2087 = Target(DiscordPartKind.VoiceControl2083, healthy: true, tcpOk: true, fromLog: true) with
        {
            Port = 2087,
            DnsHost = "c-ams13-1570b4da.discord.media",
            Sni = "c-ams13-1570b4da.discord.media",
            Label = "Управление голосом (2087)",
        };
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.VoiceControl443, healthy: false, tcpOk: true),
            vc2087,
        ]);

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.None, context: V14Context());
        Assert.Contains(decision.Choices, c =>
            c.What == "Управление голосом (443, 2087)"
            && c.Verdict == "работает (порт 2087)"
            && c.Why.Contains("порт 443 не отвечает", StringComparison.Ordinal)
            && c.Why.Contains("трансляции", StringComparison.Ordinal));
    }

    [Fact]
    public void AddonAppliesAllPartsInCorrectOrderOnV14Lite()
    {
        if (Repository() is null)
            return;

        var raw = Shipped("Universal V14 Lite");
        // Имитируем реальный запуск: «Звук голоса (адреса)» на «напрямую» вырезает пресетовскую секцию.
        var stripped = AddressSectionsOff.Strip(raw, ["discord-voice-net.txt"], out _);
        Assert.False(DiscordAddon.PresetHasVoiceIpFallback(stripped));

        var tune = new DiscordTune
        {
            UpdatesRecipeId = "fake-multidisorder",
            MainRecipeId = "hostfakesplit",
            ImagesRecipeId = "seqovl-4pda",
            ImagesIncludeCdn = true,
            VoiceControlRecipeId = "multidisorder",
            QuicMode = DiscordQuicMode.Drop,
            IpFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare,
            VoiceIpFallback = true,
            VoiceFakeBlob = "stun2.bin",
        };

        var patched = DiscordAddon.Apply(stripped, tune);

        int idxUpdates = IndexOf(patched, "Discord: автонастройка (обновления)");
        int idxPresetUpdates = IndexOf(patched, "updates.discord.com");
        int idxVoiceCtrl = IndexOf(patched, "Discord: автонастройка (управление голосом)");
        int idxPresetVoiceCtrl = IndexOf(patched, "discord.media (voice RTC)");
        int idxImages = IndexOf(patched, "Discord: автонастройка (картинки)");
        int idxCdn = IndexOf(patched, "Discord: автонастройка (CDN)");
        int idxMain = IndexOf(patched, "Discord: автонастройка (сайт и чат)");
        int idxPresetMain = IndexOf(patched, "discord.com");
        int idxVoiceIp = IndexOf(patched, "Discord voice (IP fallback)");
        int idxVoiceL7 = IndexOf(patched, "Голосовые звонки/чаты");
        int idxDropQuic = IndexOf(patched, "Discord: QUIC — выброшен (автонастройка)");
        int idxPresetQuic = IndexOf(patched, "discord.com (QUIC по имени)");

        // Строгий порядок: узкие перед широкими, автонастройка перед штатными секциями пресета.
        Assert.True(idxUpdates >= 0 && idxUpdates < idxPresetUpdates);
        Assert.True(idxVoiceCtrl >= 0 && idxVoiceCtrl < idxPresetVoiceCtrl);
        Assert.True(idxPresetUpdates < idxImages);
        Assert.True(idxImages < idxCdn && idxCdn < idxMain && idxMain < idxPresetMain);
        Assert.True(idxVoiceIp >= 0 && idxVoiceIp < idxVoiceL7);
        Assert.True(idxDropQuic >= 0 && idxDropQuic < idxPresetQuic);

        // В IP fallback сохранены прежние исключения YouTube и добавлен 162.159.128.0/17.
        var ipFallback = patched.Sections.Single(s => s.Name == "discord.com (IP fallback)");
        Assert.Contains(ipFallback.RawArguments, a =>
            a.StartsWith("--ipset-exclude-ip=", StringComparison.Ordinal)
            && a.Contains("74.125.0.0/16", StringComparison.Ordinal)
            && a.Contains("162.159.128.0/17", StringComparison.Ordinal));

        // Подделка stun2.bin объявлена и подставлена в обе голосовые секции.
        Assert.Contains($"--blob={DiscordAddon.VoiceBlobAlias}:@bin/stun2.bin", patched.GlobalArguments);
        Assert.Contains(patched.Sections[idxVoiceIp].DesyncRecipes, r => r.Contains($"blob={DiscordAddon.VoiceBlobAlias}", StringComparison.Ordinal));
        Assert.Contains(patched.Sections[idxVoiceL7].DesyncRecipes, r => r.Contains($"blob={DiscordAddon.VoiceBlobAlias}", StringComparison.Ordinal));
    }

    [Fact]
    public void AddonEnsureFakeAddsQuicOnV13AndSkipsOnV14()
    {
        if (Repository() is null)
            return;

        var tune = new DiscordTune { QuicMode = DiscordQuicMode.EnsureFake };

        var v13 = Shipped("Universal V13 Lite");
        Assert.False(DiscordAddon.PresetHasQuicSection(v13));
        var v13Patched = DiscordAddon.Apply(v13, tune);
        int qIdx = IndexOf(v13Patched, "Discord: QUIC по имени (автонастройка)");
        int udpIdx = IndexOf(v13Patched, "Discord UDP (обычно не нужно)");
        Assert.True(qIdx >= 0 && qIdx < udpIdx);

        var v14 = Shipped("Universal V14 Lite");
        Assert.True(DiscordAddon.PresetHasQuicSection(v14));
        var v14Patched = DiscordAddon.Apply(v14, tune);
        Assert.Same(v14, v14Patched);
    }

    [Fact]
    public void AddonSkipsMissingVoiceBlobFileSafely()
    {
        if (Repository() is null)
            return;

        var tempDir = Path.Combine(Path.GetTempPath(), "nz-dt-blob-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempDir, "bin"));
        try
        {
            var v14 = Shipped("Universal V14 Lite");
            var tune = new DiscordTune { VoiceFakeBlob = "nonexistent_blob.bin" };
            var patched = DiscordAddon.Apply(v14, tune, zapretRoot: tempDir);

            Assert.DoesNotContain(patched.GlobalArguments, a => a.Contains("nonexistent_blob.bin", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SameLineIgnoresEnsureFakeWhenPresetAlreadyHasQuic()
    {
        var ensure = new DiscordTune { QuicMode = DiscordQuicMode.EnsureFake };
        Assert.True(DiscordAddon.SameLine(null, ensure, presetHasQuic: true));
        Assert.False(DiscordAddon.SameLine(null, ensure, presetHasQuic: false));
    }

    [Fact]
    public void FilterForeignDiscordHostsPicksOnlyDiscordZones()
    {
        var filtered = DiscordNodes.FilterForeignDiscordHosts(
        [
            "discord.com",
            "cdn.discordapp.com",
            "media.discordapp.net",
            "finland123.discord.media",
            "youtube.com",
            "notdiscord.com",
        ]);

        Assert.Equal(["discord.com", "cdn.discordapp.com", "media.discordapp.net", "finland123.discord.media"], filtered);
    }

    [Fact]
    public void CompareFlagsRegressionWhenPreviouslyWorkingTargetBreaks()
    {
        var before = HealthyReport();
        var after = HealthyReport(overrides: [Target(DiscordPartKind.VoiceControl2083, healthy: false, tcpOk: true)]);

        var (worse, said) = DiscordTuneRun.Compare(before, after);
        Assert.True(worse);
        Assert.Contains("сломалось", said, StringComparison.OrdinalIgnoreCase);

        var fixedBefore = HealthyReport(overrides: [Target(DiscordPartKind.Updates, healthy: false, tcpOk: true)]);
        var fixedAfter = HealthyReport();
        var (worseAfterFix, _) = DiscordTuneRun.Compare(fixedBefore, fixedAfter);
        Assert.False(worseAfterFix);
    }

    [Fact]
    public void AppSettingsRoundTripsDiscordTune()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-dt-settings-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var settings = new AppSettings
            {
                Discord = new DiscordTune
                {
                    MainRecipeId = "hostfakesplit",
                    VoiceControlRecipeId = "multidisorder",
                    QuicMode = DiscordQuicMode.Drop,
                    IpFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare,
                    VoiceIpFallback = true,
                    VoiceFakeBlob = "stun2.bin",
                    Symptoms = DiscordSymptoms.VoiceConnect | DiscordSymptoms.MediaOrImages,
                    Summary = "TCP/TLS 8 из 8",
                },
            };

            settings.Save(temp);
            var loaded = AppSettings.Load(temp);

            Assert.NotNull(loaded.Discord);
            Assert.Equal("hostfakesplit", loaded.Discord!.MainRecipeId);
            Assert.Equal("multidisorder", loaded.Discord.VoiceControlRecipeId);
            Assert.Equal(DiscordQuicMode.Drop, loaded.Discord.QuicMode);
            Assert.Equal(DiscordIpFallbackMode.ExcludeDiscordCloudflare, loaded.Discord.IpFallback);
            Assert.True(loaded.Discord.VoiceIpFallback);
            Assert.Equal("stun2.bin", loaded.Discord.VoiceFakeBlob);
            Assert.Equal(DiscordSymptoms.VoiceConnect | DiscordSymptoms.MediaOrImages, loaded.Discord.Symptoms);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    [Fact]
    public void BlockedByIpImagesSolvedByServicePinClearsNothingLeft()
    {
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Media, healthy: false, tcpOk: false, asideTcpOk: false),
            Target(DiscordPartKind.Images, healthy: false, tcpOk: false, asideTcpOk: false),
        ]);

        var pin = new DiscordServicePinPick(
            "discord-images",
            "Discord — картинки и вложения",
            "config/lists/discord-images.txt",
            "media.discordapp.net, images-ext-1.discordapp.net",
            "162.159.137.232");

        var decision = DiscordTuner.Decide(
            report,
            DiscordSymptoms.MediaOrImages,
            new DiscordTrialResults { ServicePins = [pin] });

        Assert.False(decision.NothingLeft);
        Assert.Single(decision.ServicePins);
        Assert.Equal("discord-images", decision.ServicePins[0].SolutionId);
        Assert.Null(decision.Tune!.ImagesRecipeId);

        var imgChoice = Assert.Single(decision.Choices, c => c.What == "Картинки и медиа (TCP)");
        Assert.Equal(DiscordChoiceTone.Accent, imgChoice.Tone);
        Assert.Contains("пин сервиса (162.159.137.232)", imgChoice.Verdict);
    }

    [Fact]
    public void ServicePinSkippedWithoutAdminWarnsInsteadOfSuggestingVpn()
    {
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Media, healthy: false, tcpOk: false, asideTcpOk: false),
        ]);

        var pin = new DiscordServicePinPick(
            "discord-images",
            "Discord — картинки и вложения",
            "config/lists/discord-images.txt",
            "media.discordapp.net",
            "162.159.137.232",
            SkippedReason: "нужны права администратора для записи hosts");

        var decision = DiscordTuner.Decide(
            report,
            DiscordSymptoms.MediaOrImages,
            new DiscordTrialResults { ServicePins = [pin] });

        Assert.False(decision.NothingLeft);
        Assert.Empty(decision.ServicePins);

        var imgChoice = Assert.Single(decision.Choices, c => c.What == "Картинки и медиа (TCP)");
        Assert.Equal(DiscordChoiceTone.Warn, imgChoice.Tone);
        Assert.Contains("права администратора", imgChoice.Why);
    }

    [Fact]
    public void SelectServicePinCandidatesSkipsDiscordPinWhenMainIsTunnelledOrProxied()
    {
        var tunnelledReport = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Updates, healthy: false, tcpOk: false, asideTcpOk: false),
            Target(DiscordPartKind.Main, healthy: true, tunnelled: true),
            Target(DiscordPartKind.Media, healthy: false, tcpOk: false, asideTcpOk: false),
        ]);

        var candidates = DiscordTuneRun.SelectServicePinCandidates(
            tunnelledReport,
            DiscordSymptoms.StartupOrUpdates | DiscordSymptoms.MediaOrImages,
            new DiscordTrialResults(),
            []);

        Assert.Single(candidates);
        Assert.Equal("discord-images", candidates[0].SolutionId);

        // Когда discord.com не в VPN — пин «discord» предлагается, но прокси-правило на discord-api.txt его блокирует.
        var directReport = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Updates, healthy: false, tcpOk: false, asideTcpOk: false),
        ]);

        var withoutProxyRule = DiscordTuneRun.SelectServicePinCandidates(
            directReport, DiscordSymptoms.StartupOrUpdates, new DiscordTrialResults(), []);
        Assert.Single(withoutProxyRule, c => c.SolutionId == "discord");

        var withApiProxyRule = DiscordTuneRun.SelectServicePinCandidates(
            directReport,
            DiscordSymptoms.StartupOrUpdates,
            new DiscordTrialResults(),
            [
                new UserRuleEntry
                {
                    Match = MatchKind.HostList,
                    Value = "config/lists/discord-api.txt",
                    Mode = RoutingMode.Proxy,
                    Enabled = true,
                },
            ]);
        Assert.Empty(withApiProxyRule);
    }

    [Fact]
    public void SelectServicePinCandidatesSkipsSolvedGroupsAndOptionalVoice()
    {
        // Если рецепт для картинок уже нашёлся — пин сервиса не нужен.
        var imgReport = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Media, healthy: false, tcpOk: true),
        ]);

        var withRecipe = DiscordTuneRun.SelectServicePinCandidates(
            imgReport,
            DiscordSymptoms.MediaOrImages,
            new DiscordTrialResults { Images = new DiscordRecipePick("multidisorder", "Разрез по имени", "ок", 1) },
            []);
        Assert.Empty(withRecipe);

        // Если упал один порт голоса без жалоб и без сбоев в логе — discord-voice не отбирается.
        var partialVoiceReport = HealthyReport(overrides:
        [
            Target(DiscordPartKind.VoiceControl2083, healthy: false, tcpOk: false, asideTcpOk: false),
        ]);

        Assert.Empty(DiscordTuneRun.SelectServicePinCandidates(
            partialVoiceReport, DiscordSymptoms.None, new DiscordTrialResults(), []));

        // С жалобой на голос — discord-voice отбирается.
        var withVoiceSymptom = DiscordTuneRun.SelectServicePinCandidates(
            partialVoiceReport, DiscordSymptoms.VoiceConnect, new DiscordTrialResults(), []);
        Assert.Single(withVoiceSymptom, c => c.SolutionId == "discord-voice");
    }

    [Fact]
    public void ApplyAndRollbackServicePinsWritesAndRestoresHostsAndRules()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-dt-pins-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var hostsPath = Path.Combine(dir, "hosts");
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var solutionsPath = Path.Combine(Repository()!, "config", "pin-solutions.yaml");

            File.WriteAllText(hostsPath, "127.0.0.1 localhost\r\n");

            // Кладём более широкое правило discord.txt, чтобы проверить вставку discord-images.txt РАНЬШЕ него (Within).
            var initialRules = UserRulesFile.Load(rulesPath);
            initialRules.Set(MatchKind.HostList, "config/lists/discord.txt", RoutingMode.Desync);
            initialRules.Save();

            var pin = new DiscordServicePinPick(
                "discord-images",
                "Discord — картинки и вложения",
                "config/lists/discord-images.txt",
                "media.discordapp.net",
                "162.159.137.232");

            var applied = DiscordTuneRun.ApplyServicePins([pin], haveIpV6: false, rulesPath, hostsPath, solutionsPath);
            Assert.True(applied.Ok, applied.Error);
            Assert.Single(applied.Applied);

            var hostsText = File.ReadAllText(hostsPath);
            Assert.Contains("162.159.137.232", hostsText);
            Assert.Contains("media.discordapp.net", hostsText);
            Assert.Contains(HostsEditor.DesyncMark, hostsText);

            var afterApplyRules = UserRulesFile.Load(rulesPath).Entries;
            Assert.Equal(2, afterApplyRules.Count);
            Assert.Equal("config/lists/discord-images.txt", afterApplyRules[0].Value);
            Assert.Equal(RouteSpecial.ServicePin, afterApplyRules[0].Special);
            Assert.Equal("discord-images", afterApplyRules[0].Pin);
            Assert.Equal(RoutingMode.Desync, afterApplyRules[0].Mode);
            Assert.Equal("config/lists/discord.txt", afterApplyRules[1].Value);

            var rollbackErr = DiscordTuneRun.RollbackServicePins(applied.Applied, haveIpV6: false, rulesPath, hostsPath, solutionsPath);
            Assert.Null(rollbackErr);

            Assert.False(HostsEditor.PinsAll(hostsPath).ContainsKey("media.discordapp.net"));

            var afterRollbackRules = UserRulesFile.Load(rulesPath).Entries;
            Assert.Single(afterRollbackRules);
            Assert.Equal("config/lists/discord.txt", afterRollbackRules[0].Value);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void VoiceLearnDetectsRtcWsClosed1006BeforeReconnect4801()
    {
        var rawLines = new[]
        {
            "[2026-12-13 00:57:36.418] [info]  [RTCControlSocket(default)] [CONNECT] wss://c-fra19-628e0830.discord.media:2083/",
            "[2026-12-13 00:57:37.381] [info]  [Connection(default)] Creating connection to 104.29.146.91:19305 with audio ssrc: 3874",
            "[2026-12-13 00:57:38.752] [info]  [RTCConnection(1512, default)] RTC connection state: RTC_CONNECTING => RTC_CONNECTED",
            "[2026-12-13 00:57:56.516] [warn]  [RTCControlSocket(default)] [WS CLOSED] (clean: false, code: 1006, reason: ) retrying in 1.00 seconds.",
            "[2026-12-13 00:57:57.524] [info]  [RTCControlSocket(default)] [CONNECT] wss://c-fra19-628e0830.discord.media:2083/",
            "[2026-12-13 00:57:57.700] [warn]  [RTCControlSocket(default)] [DISCONNECT] (false, 4801, Cannot resume connection.)",
            "[2026-12-13 00:57:57.701] [info]  [RTCConnection(1512, default)] Disconnected from RTC server, clean: false, code: 4801, reason: Cannot resume connection., state: RTC_CONNECTED",
            "[2026-12-13 01:02:00.000] [info]  [GatewaySocket] [WS CLOSED] (false, 1006, ) retrying in 1.20 seconds.",
            "[2026-12-13 01:07:33.591] [info]  [Connection(default)] Creating connection to 104.29.146.91:19305 with audio ssrc: 3925",
            "[2026-12-13 01:07:33.832] [info]  [RTCConnection(1512, default)] RTC connection state: RTC_CONNECTING => RTC_CONNECTED",
        };

        Assert.True(DiscordVoiceLearn.IsRelevantVoiceLine(rawLines[3]));
        Assert.False(DiscordVoiceLearn.IsRelevantVoiceLine(rawLines[7]));

        var relevant = rawLines.Where(DiscordVoiceLearn.IsRelevantVoiceLine).ToList();
        var attempts = DiscordVoiceLearn.RecentAttempts(relevant, ["104.29.128.0/19"]);

        Assert.Equal(2, attempts.Count);
        Assert.Equal("закрыто (1006)", attempts[0].Outcome);
        Assert.Equal("RTC_CONNECTED", attempts[1].Outcome);
    }

    [Fact]
    public void InternetOfflineStopsAutoTuneWithoutSuggestingQuicDropOrVoiceChange()
    {
        // 1. Контрольные серверы не ответили (InternetReachable == false) — сразу стоп, без QUIC drop и смены подделки.
        var offlineReport = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Updates, healthy: false, tcpOk: false, address: null),
            Target(DiscordPartKind.UpdateDownload, healthy: false, tcpOk: false, address: null),
            Target(DiscordPartKind.Main, healthy: true, tunnelled: true),
            Target(DiscordPartKind.Gateway, healthy: false, tcpOk: false, asideTcpOk: false),
            Target(DiscordPartKind.Cdn, healthy: false, tcpOk: false, asideTcpOk: false, quicOk: 0, quicTries: 3),
            Target(DiscordPartKind.Media, healthy: false, tcpOk: false, address: null),
            Target(DiscordPartKind.Images, healthy: false, tcpOk: false, address: null),
            Target(DiscordPartKind.VoiceControl443, healthy: false, tcpOk: false, asideTcpOk: false),
            Target(DiscordPartKind.VoiceControl2083, healthy: false, tcpOk: false, asideTcpOk: false),
        ]) with
        {
            Udp = new VoiceUdpResult("104.29.146.91:19305", false, false, 2500, "тишина"),
            InternetReachable = false,
        };

        var offlineDecision = DiscordTuner.Decide(
            offlineReport,
            DiscordSymptoms.VoiceUnstable,
            context: new DiscordTunerContext { PresetHasQuic = true, AvailableVoiceBlobs = DiscordTuner.VoiceBlobLadder });

        Assert.Null(offlineDecision.Tune);
        Assert.Single(offlineDecision.Choices, c => c.Tone == DiscordChoiceTone.Danger && c.What == "Интернет и сеть");

        // 2. Все имена мимо VPN не разрешились, даже если discord.com идёт через VPN (случай 13.12 01:05).
        var dnsDeadWithVpn = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Updates, healthy: false, tcpOk: false, address: null),
            Target(DiscordPartKind.UpdateDownload, healthy: false, tcpOk: false, address: null),
            Target(DiscordPartKind.Main, healthy: true, tunnelled: true),
            Target(DiscordPartKind.Gateway, healthy: false, tcpOk: false, address: null),
            Target(DiscordPartKind.Cdn, healthy: false, tcpOk: false, address: null),
            Target(DiscordPartKind.Media, healthy: false, tcpOk: false, address: null),
            Target(DiscordPartKind.Images, healthy: false, tcpOk: false, address: null),
            Target(DiscordPartKind.VoiceControl443, healthy: false, tcpOk: false, address: null),
            Target(DiscordPartKind.VoiceControl2083, healthy: false, tcpOk: false, address: null),
        ]);

        var dnsDeadDecision = DiscordTuner.Decide(dnsDeadWithVpn, DiscordSymptoms.VoiceUnstable);
        Assert.Null(dnsDeadDecision.Tune);
        Assert.Single(dnsDeadDecision.Choices, c => c.Tone == DiscordChoiceTone.Danger && c.What == "DNS и сеть");

        // 3. Кэш DNS при обрыве сети даже без InternetReachable == false (случай скриншота 13.12 01:03).
        var cachedOfflineDecision = DiscordTuner.Decide(
            offlineReport with { InternetReachable = null },
            DiscordSymptoms.VoiceUnstable,
            context: new DiscordTunerContext { PresetHasQuic = true, AvailableVoiceBlobs = DiscordTuner.VoiceBlobLadder });
        Assert.Null(cachedOfflineDecision.Tune);
        Assert.Single(cachedOfflineDecision.Choices, c => c.Tone == DiscordChoiceTone.Danger && c.What == "Интернет и сеть");

        // 4. Когда все 8 частей действительно в VPN — честное «через VPN», без Danger.
        var allVpn = HealthyReport(overrides: DiscordNodes.Specs.Select(s => Target(s.Kind, healthy: true, tunnelled: true)).ToArray());
        var allVpnDecision = DiscordTuner.Decide(allVpn, DiscordSymptoms.None);
        Assert.Null(allVpnDecision.Tune);
        Assert.Single(allVpnDecision.Choices, c => c.Tone == DiscordChoiceTone.Muted && c.Verdict == "через VPN");
    }

    [Fact]
    public void IpFallbackUserOffAutoEnablesOnCloseErrorsEvenWhenTlsPasses()
    {
        var report = HealthyReport() with
        {
            Log = new DiscordLogInsights
            {
                LogFound = true,
                RecentAttempts =
                [
                    new DiscordVoiceLearn.VoiceAttempt("2026-12-13 00:57:37", IPAddress.Parse("104.29.146.91"), 19305, "104.29.128.0/19", "закрыто (1006)"),
                ],
            },
        };

        var decision = DiscordTuner.Decide(
            report,
            DiscordSymptoms.None,
            context: new DiscordTunerContext { IpFallbackUserOff = true });

        var choice = Assert.Single(decision.Choices, c => c.What == "Запасной путь по адресам");
        Assert.True(choice.On);
        Assert.Equal(DiscordChoiceTone.Accent, choice.Tone);
        Assert.Contains("1006/4801", choice.Why);
        var fix = Assert.Single(decision.RuleFixes, f => f.Kind == TuneRuleFixKind.EnableIpFallback);
        Assert.Equal("config/lists/ipset-discord.txt", fix.Value);
    }

    [Fact]
    public void ShieldBypassedDomainsDetectsForgottenDirectDiscordRule()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-dt-shield-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var hostsPath = Path.Combine(dir, "hosts");
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var baseRulesPath = Path.Combine(Repository()!, "config", "rules.yaml");
            File.WriteAllText(hostsPath, "127.0.0.1 localhost\r\n");

            // Сценарий отчёта NZ-3929CF (13.12): списки Discord стоят на десинке,
            // но ниже лежит забытое своё правило «*.discord.com» (старый relay-pin без строк в hosts).
            var rules = UserRulesFile.Load(rulesPath);
            rules.Set(MatchKind.HostList, "config/lists/discord-updates.txt", RoutingMode.Desync);
            rules.Set(MatchKind.HostList, "config/lists/discord.txt", RoutingMode.Desync);
            rules.SetSpecial(
                MatchKind.Domain,
                "*.discord.com",
                RouteSpecial.RelayPin,
                pin: "автоподбор",
                hosts: new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["discord.com"] = ["162.159.136.232"],
                    ["updates.discord.com"] = ["162.159.128.233"],
                });
            rules.Save();

            var bypassed = DiscordTuneRun.FindShieldBypassedDiscordDomains(
                new AppSettings { Mode = OperatingMode.Selective, RulesPath = baseRulesPath },
                rulesPath,
                hostsPath,
                baseRulesPath);

            var entry = Assert.Single(bypassed);
            Assert.Contains("updates.discord.com", entry);
            Assert.Contains("discord.com", entry);
            Assert.Contains("*.discord.com", entry);
            Assert.Contains("старый пин посредника", entry);

            var decision = DiscordTuner.Decide(
                HealthyReport(),
                DiscordSymptoms.StartupOrUpdates,
                context: new DiscordTunerContext { ShieldBypassedDomains = bypassed });

            var warn = Assert.Single(decision.Choices, c => c.What == "Щит (маршруты)");
            Assert.Equal(DiscordChoiceTone.Warn, warn.Tone);
            Assert.Contains("*.discord.com", warn.Why);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void VoiceConnectSymptomStillSuggestsVoiceBlobEvenWhenIpDiscoveryResponds()
    {
        var report = HealthyReport() with
        {
            Udp = new VoiceUdpResult("104.29.140.7:19319", true, true, 49, "ответ IP Discovery за 49 мс"),
        };

        var decision = DiscordTuner.Decide(
            report,
            DiscordSymptoms.VoiceConnect,
            context: new DiscordTunerContext
            {
                AvailableVoiceBlobs = DiscordTuner.VoiceBlobLadder,
                GameFilterEnabled = true,
            });

        Assert.True(decision.Tune!.VoiceIpFallback);
        Assert.Equal("ACTIVE_DISCORD_UDP.bin", decision.Tune.VoiceFakeBlob);

        var voiceChoice = Assert.Single(decision.Choices, c => c.What == "Звук голоса (UDP)");
        Assert.Equal(DiscordChoiceTone.Accent, voiceChoice.Tone);
        Assert.Contains("IP Discovery ответил за 49 мс", voiceChoice.Why);
        Assert.Contains("Game filter", voiceChoice.Why);
    }

    [Fact]
    public void PresetDefaultStunBlobStartsLadderFromActiveDiscordInsteadOfExhausting()
    {
        // Сценарий NZ-2DCFFF (22:14–22:20): при включённой в пресете секции Discord voice (IP fallback)
        // её штатный stun.bin (теперь последний в лестнице) при первом запуске не должен сразу
        // считаться исчерпавшим лестницу — перебор начинается с ACTIVE_DISCORD_UDP.bin.
        var decision = DiscordTuner.Decide(
            HealthyReport(),
            DiscordSymptoms.VoiceUnstable,
            context: V14Context(current: null, currentVoiceBlob: "stun.bin"));

        Assert.Equal("ACTIVE_DISCORD_UDP.bin", decision.Tune!.VoiceFakeBlob);
        Assert.False(decision.VoiceNeedsVpn);
    }

    [Fact]
    public void LargeDiscordLogOver512KbStillFindsOlderVoiceAttemptsAndEndpoint()
    {
        // Сценарий NZ-2DCFFF (13.12): renderer_js.log весил 6,9 МБ, звонок 6 часов назад
        // ушёл глубже последних 512 КБ — LatestEndpoint и ReadLogInsights его не видели.
        var root = Path.Combine(Path.GetTempPath(), $"netzapret-biglog-{Guid.NewGuid():N}");
        var logsDir = Path.Combine(root, "discord", "logs");
        Directory.CreateDirectory(logsDir);
        try
        {
            var logPath = Path.Combine(logsDir, "renderer_js.log");
            using (var writer = new StreamWriter(logPath, append: false, System.Text.Encoding.UTF8))
            {
                writer.WriteLine("[2026-12-13 10:00:00.000] [info] old update-failure should not count");
                writer.WriteLine("[2026-12-13 15:39:31.100] [info] [RTCControlSocket] [CONNECT] wss://c-hel01-2aeac0c1.discord.media:443/");
                writer.WriteLine("[2026-12-13 15:39:31.200] [info] [Connection(default)] Creating connection to 104.29.148.93:19337 with audio ssrc: 1234");
                writer.WriteLine("[2026-12-13 15:39:50.300] [info] [RTCControlSocket] [WS CLOSED] (clean: false, code: 1006, reason: )");

                var filler = new string('x', 200);
                for (int i = 0; i < 3200; i++)
                    writer.WriteLine($"[2026-12-13 21:00:00.000] [info] chatter {i} {filler}");

                writer.WriteLine("[2026-12-13 22:20:00.000] [info] recent update-failure #1");
                writer.WriteLine("[2026-12-13 22:21:00.000] [info] recent update-failure #2");
            }

            Assert.True(new FileInfo(logPath).Length > 600 * 1024);

            var endpoint = DiscordVoiceLearn.LatestEndpoint(root);
            Assert.NotNull(endpoint);
            Assert.Equal("104.29.148.93", endpoint.Address.ToString());
            Assert.Equal(19337, endpoint.Port);

            var insights = DiscordNodes.ReadLogInsights(appData: root, root: Repository());
            Assert.True(insights.LogFound);
            Assert.NotNull(insights.LatestEndpoint);
            Assert.Equal("104.29.148.93", insights.LatestEndpoint.Address.ToString());
            Assert.Equal("c-hel01-2aeac0c1.discord.media", insights.LatestRtc?.Host);
            Assert.Equal(1, insights.CloseErrorCount);
            Assert.Equal(2, insights.UpdateFailures);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PartialIpBlockOnCdnTriggersDiscordServicePin()
    {
        // Сценарий NZ-2DCFFF (22:20–22:22): первый IP cdn.discordapp.com (162.159.133.233) ответил,
        // но 162.159.130.233 в том же пуле DNS закрыт по IP.
        var cdnPartial = Target(DiscordPartKind.Cdn, address: "162.159.133.233", quicTries: 3, quicOk: 3) with
        {
            PoolTotal = 5,
            PoolHealthy = 4,
            PoolBlockedByIp = ["162.159.130.233"],
        };
        var report = HealthyReport(overrides: [cdnPartial]);

        Assert.True(cdnPartial.PartialIpBlock);
        Assert.False(cdnPartial.Healthy);
        Assert.True(cdnPartial.BlockedByIp);

        var candidates = DiscordTuneRun.SelectServicePinCandidates(
            report,
            DiscordSymptoms.MediaOrImages,
            new DiscordTrialResults(),
            []);

        var pinCand = Assert.Single(candidates);
        Assert.Equal("discord-images", pinCand.SolutionId);

        // Если пин не применился — показываем понятное предупреждение про часть закрытых IP.
        var noPinDecision = DiscordTuner.Decide(report, DiscordSymptoms.MediaOrImages, context: V14Context());
        var warn = Assert.Single(noPinDecision.Choices, c => c.What == "Картинки и медиа (TCP)");
        Assert.Equal(DiscordChoiceTone.Warn, warn.Tone);
        Assert.Contains("162.159.130.233", warn.Why);
    }

    [Fact]
    public void HttpStallAfterTlsMarksUpdatesUnhealthyAndAppliesDownloadSection()
    {
        var updStalled = Target(DiscordPartKind.Updates) with { HttpStalled = true };
        var dlStalled = Target(DiscordPartKind.UpdateDownload, address: "34.126.226.51") with { HttpStalled = true };
        var report = HealthyReport(overrides: [updStalled, dlStalled]);

        Assert.False(updStalled.Healthy);
        Assert.True(updStalled.TlsBlocked);
        Assert.False(dlStalled.Healthy);

        var trials = new DiscordTrialResults
        {
            Updates = new DiscordRecipePick("seqovl-4pda", "Наложение 4pda", "открыл updates и раздачу", 1),
            UpdatesIncludeDownload = true,
        };

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.StartupOrUpdates, trials, V14Context());
        var tune = Assert.IsType<DiscordTune>(decision.Tune);
        Assert.Equal("seqovl-4pda", tune.UpdatesRecipeId);
        Assert.True(tune.UpdatesIncludeDownload);

        var preset = DiscordAddon.Apply(Shipped("Universal V14 Lite"), tune);
        Assert.Contains(preset.Sections, s => s.Name == "Discord: автонастройка (обновления)");
        var dlSection = Assert.Single(preset.Sections, s => s.Name == "Discord: автонастройка (файлы обновлений)");
        Assert.Contains("stable.dl2.discordapp.net", dlSection.InlineDomains);
    }

    [Fact]
    public void TryExtractManifestDownloadPathParsesLiveDistroUrl()
    {
        const string json = """{"full":{"host_version":[1,0,9273],"url":"https://stable.dl2.discordapp.net/distro/app/stable/win/x64/1.0.9273/full.distro"}}""";
        Assert.Equal("/distro/app/stable/win/x64/1.0.9273/full.distro", DiscordNodes.TryExtractManifestDownloadPath(json));
        Assert.Null(DiscordNodes.TryExtractManifestDownloadPath("""{"full":{}}"""));
    }

    [Fact]
    public void LooksLikeFlowsealDiscordHostsDetectsNativeCloudflareEntries()
    {
        var flowsealLines = new[]
        {
            "127.0.0.1 localhost",
            "162.159.138.232 discord.com",
            "162.159.137.232 updates.discord.com",
            "162.159.128.232 cdn.discordapp.com",
            "162.159.135.232 media.discordapp.net",
        };
        var entries = HostsEditor.ForeignHostEntriesFromLines(flowsealLines);
        Assert.True(HostsEditor.LooksLikeFlowsealDiscordHosts(entries));

        var proxyLines = new[]
        {
            "23.227.38.74 discord.com",
            "23.227.38.74 updates.discord.com",
        };
        Assert.False(HostsEditor.LooksLikeFlowsealDiscordHosts(HostsEditor.ForeignHostEntriesFromLines(proxyLines)));

        var report = HealthyReport() with
        {
            ForeignHosts = ["discord.com", "cdn.discordapp.com"],
            ForeignHostsFromFlowseal = true,
        };
        var decision = DiscordTuner.Decide(report, DiscordSymptoms.MediaOrImages);
        var hostsChoice = Assert.Single(decision.Choices, c => c.What == "Файл hosts");
        Assert.Contains("Flowseal", hostsChoice.Why);
    }

    [Fact]
    public void DescribeDesyncExclusions_keeps_desync_for_flowseal_native_discord_but_shields_relays_and_vpn()
    {
        var hostsPath = Path.Combine(Path.GetTempPath(), $"nz-flowseal-hosts-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(hostsPath, """
                162.159.138.232 discord.com
                162.159.137.232 discord.com
                162.159.138.232 updates.discord.com
                23.227.38.74 cdn.discordapp.com
                5.175.161.3 spotify.com
                162.159.138.232 mixed.discord.com
                87.228.47.204 mixed.discord.com
                """);

            // 1. В «Десинке» родные адреса Discord 162.159.128–138.x из Flowseal не попадают в щит,
            //    а сторонние релеи (23.227.38.74, 5.175.161.3 и смешанная запись) остаются в щите.
            var desyncRules = new NetZapret.Core.Rules.RuleSet
            {
                Operating = NetZapret.Core.Rules.OperatingMode.DesyncOnly,
                DefaultMode = NetZapret.Core.Rules.RoutingMode.Desync,
                Rules = [],
            };
            var desyncExcl = HostsFile.DescribeDesyncExclusions(desyncRules, hostsPath, tunnelUp: false);
            Assert.Equal(DesyncBypass.None, HostsFile.BypassFor(desyncExcl, "discord.com"));
            Assert.Equal(DesyncBypass.None, HostsFile.BypassFor(desyncExcl, "updates.discord.com"));
            Assert.Equal(DesyncBypass.Pin, HostsFile.BypassFor(desyncExcl, "cdn.discordapp.com"));
            Assert.Equal(DesyncBypass.Pin, HostsFile.BypassFor(desyncExcl, "spotify.com"));
            Assert.Equal(DesyncBypass.Pin, HostsFile.BypassFor(desyncExcl, "mixed.discord.com"));

            // 2. В «Гибриде» при правиле «через VPN» на discord.com и «десинк» выше на updates.discord.com:
            //    discord.com уходит в щит как Tunnel, а updates.discord.com пробивает дыру в щите.
            var hybridRules = new NetZapret.Core.Rules.RuleSet
            {
                Operating = NetZapret.Core.Rules.OperatingMode.Selective,
                DefaultMode = NetZapret.Core.Rules.RoutingMode.Desync,
                Rules =
                [
                    new NetZapret.Core.Rules.RoutingRule
                    {
                        Match = NetZapret.Core.Rules.MatchKind.Domain,
                        Value = "updates.discord.com",
                        Mode = NetZapret.Core.Rules.RoutingMode.Desync,
                        Source = NetZapret.Core.Rules.RuleSource.User,
                    },
                    new NetZapret.Core.Rules.RoutingRule
                    {
                        Match = NetZapret.Core.Rules.MatchKind.Domain,
                        Value = "discord.com",
                        Mode = NetZapret.Core.Rules.RoutingMode.Proxy,
                        Source = NetZapret.Core.Rules.RuleSource.User,
                    },
                ],
            };
            foreach (var r in hybridRules.Rules)
                r.Compile();

            var hybridExcl = HostsFile.DescribeDesyncExclusions(hybridRules, hostsPath, tunnelUp: true);
            var holes = HostsFile.CollectShieldHoles(hybridRules, hybridExcl);
            Assert.Equal(DesyncBypass.Tunnel, HostsFile.BypassFor(hybridExcl, "discord.com", holes));
            Assert.Contains("updates.discord.com", holes, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(DesyncBypass.None, HostsFile.BypassFor(hybridExcl, "updates.discord.com", holes));
        }
        finally
        {
            if (File.Exists(hostsPath))
                File.Delete(hostsPath);
        }
    }

    [Fact]
    public void QuicDropIsSkippedWhenForeignHostsOrShieldBypassCdn()
    {
        var cdnQuicDead = Target(DiscordPartKind.Cdn, quicTries: 3, quicOk: 0);
        var mediaQuicDead = Target(DiscordPartKind.Media, quicTries: 3, quicOk: 0);
        var imagesQuicDead = Target(DiscordPartKind.Images, quicTries: 3, quicOk: 0);

        var reportWithForeign = HealthyReport(overrides: [cdnQuicDead, mediaQuicDead, imagesQuicDead]) with
        {
            ForeignHosts = ["cdn.discordapp.com", "media.discordapp.net"],
        };
        var decisionForeign = DiscordTuner.Decide(reportWithForeign, DiscordSymptoms.MediaOrImages, context: V14Context());
        Assert.Equal(DiscordQuicMode.Keep, decisionForeign.Tune!.QuicMode);
        Assert.Single(decisionForeign.Choices, c => c.What == "QUIC к Discord" && c.Tone == DiscordChoiceTone.Warn);

        var reportWithShield = HealthyReport(overrides: [cdnQuicDead, mediaQuicDead, imagesQuicDead]);
        var decisionShield = DiscordTuner.Decide(
            reportWithShield,
            DiscordSymptoms.MediaOrImages,
            context: V14Context() with { ShieldBypassedDomains = ["cdn.discordapp.com, media.discordapp.net — остались в живом desync-exclude.txt"] });
        Assert.Equal(DiscordQuicMode.Keep, decisionShield.Tune!.QuicMode);
        Assert.Single(decisionShield.Choices, c => c.What == "QUIC к Discord" && c.Tone == DiscordChoiceTone.Warn);
    }

    [Fact]
    public void IpFallbackBreakingTlsExcludesDiscordCloudflareWithoutExtraRecipes()
    {
        // Сценарий Mathias Duke (МТС AS8359, 13.12): TCP 2/2, TLS 0/2 при включённом
        // discord.com (IP fallback); отключение IP fallback на 162.159.128.0/17 само открывает TLS.
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.Updates, healthy: false, tcpOk: true),
            Target(DiscordPartKind.Main, healthy: false, tcpOk: true),
            Target(DiscordPartKind.Gateway, healthy: false, tcpOk: true),
            Target(DiscordPartKind.Cdn, healthy: false, tcpOk: true),
            Target(DiscordPartKind.Media, healthy: false, tcpOk: true),
            Target(DiscordPartKind.Images, healthy: false, tcpOk: true),
        ]);

        var trials = new DiscordTrialResults
        {
            IpFallbackBrokeTls = true,
            IpFallbackOpenedGroups = ["updates", "main", "images"],
            IpFallbackOpenedLabels = ["updates.discord.com", "discord.com", "cdn.discordapp.com"],
        };

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.StartupOrUpdates, trials, V14Context());
        var tune = Assert.IsType<DiscordTune>(decision.Tune);

        Assert.Equal(DiscordIpFallbackMode.ExcludeDiscordCloudflare, tune.IpFallback);
        Assert.Null(tune.UpdatesRecipeId);
        Assert.Null(tune.MainRecipeId);
        Assert.Null(tune.ImagesRecipeId);
        Assert.False(decision.NothingLeft);
        Assert.Single(decision.Choices, c => c.What.Contains("IP fallback") && c.Verdict.Contains("снять с Discord"));
    }

    [Fact]
    public void ShieldSyncRemovesStaleHostsEntriesAndRespectsNewerUserRules()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-dt-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var hostsPath = Path.Combine(dir, "hosts");
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var excludePath = Path.Combine(dir, "desync-exclude.txt");
            var keepPath = Path.Combine(dir, "desync-keep.txt");
            var baseRulesPath = Path.Combine(Repository()!, "config", "rules.yaml");

            File.WriteAllText(hostsPath, "127.0.0.1 localhost\r\n");
            File.WriteAllText(rulesPath, "rules: []\r\n");
            File.SetLastWriteTimeUtc(rulesPath, DateTime.UtcNow.AddMinutes(-10));
            File.WriteAllText(excludePath, "cdn.discordapp.com\nmedia.discordapp.net\n");
            File.SetLastWriteTimeUtc(excludePath, DateTime.UtcNow.AddMinutes(-5));

            var settings = new AppSettings { Mode = OperatingMode.DesyncOnly, RulesPath = baseRulesPath };

            var staleBefore = ShieldSync.FindStaleExcludedNames(settings, rulesPath: rulesPath, hostsPath: hostsPath, excludePath: excludePath);
            Assert.Contains("cdn.discordapp.com", staleBefore);
            Assert.Contains("media.discordapp.net", staleBefore);

            var synced = ShieldSync.SyncIfStale(settings, rulesPath: rulesPath, hostsPath: hostsPath, excludePath: excludePath, keepPath: keepPath);
            Assert.True(synced.Updated);
            Assert.Contains("cdn.discordapp.com", synced.RemovedNames);

            var staleAfter = ShieldSync.FindStaleExcludedNames(settings, rulesPath: rulesPath, hostsPath: hostsPath, excludePath: excludePath);
            Assert.Empty(staleAfter);

            // Если rules.user.yaml новее desync-exclude.txt — щит не трогаем, чтобы не сломать неприменённые маршруты.
            File.WriteAllText(excludePath, "cdn.discordapp.com\n");
            File.SetLastWriteTimeUtc(excludePath, DateTime.UtcNow.AddMinutes(-5));
            File.SetLastWriteTimeUtc(rulesPath, DateTime.UtcNow);

            Assert.Empty(ShieldSync.FindStaleExcludedNames(settings, rulesPath: rulesPath, hostsPath: hostsPath, excludePath: excludePath));
            var skipped = ShieldSync.SyncIfStale(settings, rulesPath: rulesPath, hostsPath: hostsPath, excludePath: excludePath, keepPath: keepPath);
            Assert.False(skipped.Updated);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void HealthyDiscordWithStartupSymptomShowsCacheClearHint()
    {
        var decision = DiscordTuner.Decide(HealthyReport(), DiscordSymptoms.StartupOrUpdates, context: V14Context());
        var cacheChoice = Assert.Single(decision.Choices, c => c.What == "Кэш клиента Discord");
        Assert.Contains("Очистить кэш", cacheChoice.Why);
    }

    [Fact]
    public void DiscordCacheClearRefusesWhenRunningAndDeletesOnlyCacheFolders()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-dt-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var discordDir = Path.Combine(dir, "discord");
            var cacheFile = Path.Combine(discordDir, "Cache", "Cache_Data", "f_000001");
            var codeFile = Path.Combine(discordDir, "Code Cache", "js", "index");
            var gpuFile = Path.Combine(discordDir, "GPUCache", "data_0");
            var authFile = Path.Combine(discordDir, "Local Storage", "leveldb", "000005.ldb");
            var settingsFile = Path.Combine(discordDir, "settings.json");

            foreach (var f in new[] { cacheFile, codeFile, gpuFile, authFile, settingsFile })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(f)!);
                File.WriteAllText(f, "payload-12345");
            }

            Assert.True(DiscordCache.HasCache(dir));

            // Пока Discord запущен — ничего не удаляем.
            var running = DiscordCache.Clear(dir, isRunning: () => true, flushDns: false);
            Assert.False(running.Ok);
            Assert.True(running.Running);
            Assert.True(File.Exists(cacheFile));

            // При закрытом Discord удаляются только 3 папки кэша, авторизация и settings.json остаются.
            var cleared = DiscordCache.Clear(dir, isRunning: () => false, flushDns: false);
            Assert.True(cleared.Ok);
            Assert.Equal(3, cleared.DeletedFiles);
            Assert.True(cleared.FreedBytes > 0);
            Assert.False(File.Exists(cacheFile));
            Assert.False(File.Exists(codeFile));
            Assert.False(File.Exists(gpuFile));
            Assert.True(File.Exists(authFile));
            Assert.True(File.Exists(settingsFile));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AutoClearsManualVoiceRecipeWhenVoiceHasCloseErrors()
    {
        // Отчёт NZ-7CC682 (20.12.2026): ручной рецепт «medium» на discord-media.txt встаёт выше
        // голосовой секции пресета и может рвать звонки/демки с кодом 1006.
        var report = HealthyReport(
            log: new DiscordLogInsights
            {
                LogFound = true,
                RecentAttempts =
                [
                    new DiscordVoiceLearn.VoiceAttempt("2026-12-20 21:10:00", IPAddress.Parse("104.29.146.91"), 19305, "104.29.128.0/19", "закрыто (1006)"),
                ],
            });
        var ctx = V14Context() with { VoiceControlManualRecipe = "medium" };

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.None, context: ctx);

        var choice = Assert.Single(decision.Choices, c => c.What.Contains("Рецепт «Голоса»", StringComparison.Ordinal));
        Assert.True(choice.On);
        Assert.Equal(DiscordChoiceTone.Accent, choice.Tone);
        Assert.Contains("medium", choice.Verdict);
        Assert.Contains("Как в пресете", choice.Why);
        var fix = Assert.Single(decision.RuleFixes, f => f.Kind == TuneRuleFixKind.ClearManualRecipe);
        Assert.Equal("config/lists/discord-media.txt", fix.Value);
    }

    [Fact]
    public void DoesNotWarnAboutManualVoiceRecipeWhenVoiceIsHealthyAndNoComplaints()
    {
        var report = HealthyReport(udp: new VoiceUdpResult("35.214.231.37:50000", true, true, 40, "ok"));
        var ctx = V14Context() with { VoiceControlManualRecipe = "medium" };

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.None, context: ctx);

        Assert.DoesNotContain(decision.Choices, c => c.What.Contains("Рецепт «Голоса»", StringComparison.Ordinal));
        Assert.Empty(decision.RuleFixes);
    }

    [Fact]
    public void ForeignHostsBreakingVpnRoutedDiscordDomainAutoCleansWhenAdminAndWarnsWithoutAdmin()
    {
        // Отчёт NZ-7CC682 (20.12.2026): discord.com стоит «через VPN», но чужая строка в hosts
        // отдаёт прямой IP вместо FakeIP, а щит NetZapret одновременно выключает для него десинк.
        var report = HealthyReport(foreignHosts: ["discord.com", "gateway.discord.gg"]);
        var ctx = V14Context() with { VpnRoutedDomains = ["discord.com"] };

        var autoClean = DiscordTuner.Decide(report, DiscordSymptoms.None, context: ctx);
        var fixChoice = Assert.Single(autoClean.Choices, c => c.What.Contains("VPN для Discord и hosts", StringComparison.Ordinal));
        Assert.True(fixChoice.On);
        Assert.Equal(DiscordChoiceTone.Accent, fixChoice.Tone);
        Assert.Contains("discord.com", fixChoice.Why);
        Assert.Contains("discord.com", autoClean.RemoveForeignHosts);

        var noAdmin = DiscordTuner.Decide(report, DiscordSymptoms.None, context: ctx with { CanWriteHosts = false });
        var warn = Assert.Single(noAdmin.Choices, c => c.What.Contains("VPN для Discord и hosts", StringComparison.Ordinal));
        Assert.Equal(DiscordChoiceTone.Warn, warn.Tone);
        Assert.Equal("hosts ломает VPN", warn.Verdict);
        Assert.Contains("discord.com", warn.Why);
        Assert.Contains("десинк", warn.Why);
    }

    [Fact]
    public void BuildContextDetectsManualVoiceRecipeAndVpnRoutedDiscordDomains()
    {
        var repo = Repository()!;
        var dir = Path.Combine(Path.GetTempPath(), "nz-dt-ctx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "config"));
        try
        {
            var userRules = Path.Combine(dir, "config", "rules.user.yaml");
            var rules = UserRulesFile.Load(userRules);
            rules.Set(MatchKind.HostList, "config/lists/discord-media.txt", RoutingMode.Desync, recipe: "medium");
            rules.Set(MatchKind.HostList, "config/lists/discord-api.txt", RoutingMode.Proxy);
            rules.Save();

            var settings = new AppSettings
            {
                Mode = OperatingMode.Selective,
                DesyncEnabled = true,
                TunnelEnabled = true,
                WarpEnabled = true,
                RulesPath = Path.Combine(repo, "config", "rules.yaml"),
                PresetName = null,
            };

            var ctx = DiscordTuneRun.BuildContext(settings, root: dir);

            Assert.Equal("medium", ctx.VoiceControlManualRecipe);
            Assert.Contains("discord.com", ctx.VpnRoutedDomains, StringComparer.OrdinalIgnoreCase);

            // Без выхода туннеля VpnRoutedDomains пуст (случай закрывает ShieldBypassedDomains).
            var noTunnelCtx = DiscordTuneRun.BuildContext(settings with { WarpEnabled = false }, root: dir);
            Assert.Empty(noTunnelCtx.VpnRoutedDomains);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CdnAndMediaSpecsProbeOver32KbAndRequireFullRangeToComplete()
    {
        var cdn = Assert.Single(DiscordNodes.Specs, s => s.Kind == DiscordPartKind.Cdn);
        var media = Assert.Single(DiscordNodes.Specs, s => s.Kind == DiscordPartKind.Media);

        Assert.Equal(DiscordNodes.CdnProbePath, cdn.HttpPath);
        Assert.Equal(DiscordNodes.CdnProbeRange, cdn.HttpRange);
        Assert.Equal(DiscordNodes.CdnProbePath, media.HttpPath);
        Assert.Equal(DiscordNodes.CdnProbeRange, media.HttpRange);

        int? cdnRangeBytes = DiscordNodes.TryParseRangeLength(DiscordNodes.CdnProbeRange);
        Assert.NotNull(cdnRangeBytes);
        Assert.True(cdnRangeBytes > 32 * 1024);
        Assert.True(DiscordNodes.TryParseRangeLength(DiscordNodes.UpdateDownloadRange) > 32 * 1024);

        var emptyTail = new byte[5];
        int enough = cdnRangeBytes!.Value;

        // Заморозка на 16 КБ или 27 380 Б при запросе Range 36 КБ НЕ считается завершением ответа.
        Assert.False(DiscordNodes.IsHttpResponseComplete(206, enough, chunked: false, bodyBytes: 16 * 1024, emptyTail, 0, enough));
        Assert.False(DiscordNodes.IsHttpResponseComplete(206, enough, chunked: false, bodyBytes: 27_380, emptyTail, 0, enough));
        Assert.True(DiscordNodes.IsHttpResponseComplete(206, enough, chunked: false, bodyBytes: enough, emptyTail, 0, enough));

        // Если файл когда-нибудь удалят и CDN ответит коротким 404 — проба не даёт ложную заморозку.
        Assert.True(DiscordNodes.IsHttpResponseComplete(404, 120, chunked: false, bodyBytes: 120, emptyTail, 0, enough));

        // Если сервер проигнорировал Range и шлёт весь 890 КБ файл — достаточно прочитать 36 КБ.
        Assert.True(DiscordNodes.IsHttpResponseComplete(200, 889_983, chunked: false, bodyBytes: enough, emptyTail, 0, enough));
    }

    [Fact]
    public void TuneCleanup_applies_and_rolls_back_hosts_rules_and_swaps_while_keeping_vpn_and_other_services()
    {
        var repo = Repository();
        if (repo is null)
            return;

        var dir = Path.Combine(Path.GetTempPath(), "nz-dt-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "config"));
        try
        {
            var hostsPath = Path.Combine(dir, "hosts");
            var rulesPath = Path.Combine(dir, "config", "rules.user.yaml");
            var settingsPath = Path.Combine(dir, "config", "netzapret.json");
            var baseRulesPath = Path.Combine(repo, "config", "rules.yaml");

            File.WriteAllText(hostsPath, """
                # >>> netzapret begin >>>
                # Записи ведёт NetZapret
                104.18.40.165 chatgpt.com
                # <<< netzapret end <<<
                127.0.0.1 localhost
                162.159.138.232 discord.com # flowseal
                162.159.137.232 updates.discord.com
                5.6.7.8 keep.example
                """);

            // Комбинация реальных поломок (NZ-3929CF + NZ-7CC682 + NZ-C10CEF) + рабочий VPN-маршрут.
            var userRules = UserRulesFile.Load(rulesPath);
            userRules.SetOff(MatchKind.IpSet, "config/lists/ipset-discord.txt");
            userRules.Set(MatchKind.HostList, "config/lists/discord-media.txt", RoutingMode.Desync, recipe: "medium");
            userRules.Set(MatchKind.HostList, "config/lists/discord-api.txt", RoutingMode.Proxy);
            userRules.SetSpecial(
                MatchKind.Domain,
                "*.discord.com",
                RouteSpecial.RelayPin,
                pin: "автоподбор",
                hosts: new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["updates.discord.com"] = ["162.159.128.233"],
                });
            userRules.Save();

            var initialSettings = AppSettings.Fresh with
            {
                Mode = OperatingMode.Selective,
                DesyncEnabled = true,
                TunnelEnabled = true,
                WarpEnabled = true,
                RulesPath = baseRulesPath,
                PresetName = "Universal V14 Lite",
                FakeSwaps =
                [
                    new FakeSwap("Universal V14 Lite", "discord.media (voice RTC)", 0, "fake_default_tls"),
                    new FakeSwap("Universal V14 Lite", "Steam", 0, "fake_default_tls"),
                ],
            };
            initialSettings.Save(settingsPath);

            var (_, unfixable, shieldFixes) = ShieldSync.AnalyzeBypassedDomains(
                initialSettings,
                [("updates.discord.com", "updates.discord.com"), ("discord.com", "discord.com")],
                TuneCleanup.IsOwnedDiscordRule,
                rulesPath: rulesPath,
                hostsPath: hostsPath,
                baseRulesPath: baseRulesPath);

            Assert.Empty(unfixable);
            var shieldFix = Assert.Single(shieldFixes);
            Assert.Equal("*.discord.com", shieldFix.Value);

            var report = HealthyReport(
                foreignHosts: ["discord.com", "updates.discord.com"],
                overrides: [Target(DiscordPartKind.VoiceControl2083, healthy: false, tcpOk: true)]) with
            {
                ForeignHostsFromFlowseal = true,
            };

            var ctx = V14Context(ipFallbackOff: true) with
            {
                CanWriteHosts = true,
                ShieldRuleFixes = shieldFixes,
                VoiceControlManualRecipe = "medium",
                PresetFakeSwaps = initialSettings.FakeSwaps,
            };

            var decision = DiscordTuner.Decide(report, DiscordSymptoms.VoiceConnect, context: ctx);
            Assert.True(decision.HasCleanupFixes);
            Assert.Equal(["discord.com", "updates.discord.com"], decision.RemoveForeignHosts);
            Assert.Contains(decision.RuleFixes, f => f.Kind == TuneRuleFixKind.RemoveShieldRule && f.Value == "*.discord.com");
            Assert.Contains(decision.RuleFixes, f => f.Kind == TuneRuleFixKind.EnableIpFallback && f.Value == "config/lists/ipset-discord.txt");
            Assert.Contains(decision.RuleFixes, f => f.Kind == TuneRuleFixKind.ClearManualRecipe && f.Value == "config/lists/discord-media.txt");
            // Снимается только подмена Discord, подмена Steam не трогается.
            var swapFix = Assert.Single(decision.ClearFakeSwaps);
            Assert.Equal("discord.media (voice RTC)", swapFix.Section);

            // Применяем.
            var applyRes = TuneCleanup.ApplyForeignHostsAndRules(decision.RemoveForeignHosts, decision.RuleFixes, rulesPath, hostsPath);
            Assert.True(applyRes.Ok, applyRes.Error);
            Assert.Equal(2, applyRes.Applied.RemovedForeignHosts.Count);
            Assert.Equal(3, applyRes.Applied.AppliedRuleFixes.Count);

            var (savedSettings, removedSwaps) = DiscordTuneRun.SaveWithRemovedSwaps(
                decision.Tune,
                path: settingsPath,
                clearFakeSwaps: decision.ClearFakeSwaps);
            Assert.Single(removedSwaps);
            Assert.Single(savedSettings.FakeSwaps, s => s.Section == "Steam");
            Assert.DoesNotContain(savedSettings.FakeSwaps, s => s.Section == "discord.media (voice RTC)");

            var hostsAfterApply = File.ReadAllText(hostsPath);
            Assert.DoesNotContain("162.159.138.232 discord.com", hostsAfterApply);
            Assert.DoesNotContain("162.159.137.232 updates.discord.com", hostsAfterApply);
            Assert.Contains("104.18.40.165 chatgpt.com", hostsAfterApply);
            Assert.Contains("5.6.7.8 keep.example", hostsAfterApply);

            var rulesAfterApply = RulesShare.Read(rulesPath);
            Assert.DoesNotContain(rulesAfterApply, r => r.Matches("config/lists/ipset-discord.txt"));
            Assert.DoesNotContain(rulesAfterApply, r => r.Matches("*.discord.com"));
            Assert.DoesNotContain(rulesAfterApply, r => r.Matches("config/lists/discord-media.txt") && !string.IsNullOrWhiteSpace(r.Recipe));
            // Маршрут VPN пользователя остался нетронутым!
            Assert.Contains(rulesAfterApply, r => r.Matches("config/lists/discord-api.txt") && r.Mode == RoutingMode.Proxy);

            // Откатываем всё.
            var fullApplied = applyRes.Applied with { RemovedFakeSwaps = removedSwaps };
            var rollbackErr = TuneCleanup.RollbackForeignHostsAndRules(fullApplied, rulesPath, hostsPath);
            Assert.Null(rollbackErr);
            var restoredSettings = DiscordTuneRun.Save(null, path: settingsPath, restoreFakeSwaps: fullApplied.RemovedFakeSwaps);

            Assert.Equal(2, restoredSettings.FakeSwaps.Count);
            Assert.Contains(restoredSettings.FakeSwaps, s => s.Section == "discord.media (voice RTC)" && s.Blob == "fake_default_tls");

            var hostsAfterRollback = File.ReadAllText(hostsPath);
            Assert.Contains("162.159.138.232 discord.com # flowseal", hostsAfterRollback);
            Assert.Contains("162.159.137.232 updates.discord.com", hostsAfterRollback);

            var rulesAfterRollback = RulesShare.Read(rulesPath);
            Assert.Contains(rulesAfterRollback, r => r.Matches("config/lists/ipset-discord.txt") && r.Off);
            Assert.Contains(rulesAfterRollback, r => r.Matches("*.discord.com") && r.Special == RouteSpecial.RelayPin);
            Assert.Contains(rulesAfterRollback, r => r.Matches("config/lists/discord-media.txt") && r.Recipe == "medium");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SlowOrFlakyCloudflareIpFallbackEvaluatesAndExcludesCleanly()
    {
        // Сценарий NZ-B6C02A (600+ мс с IP fallback) и частичных обрывов 1/2.
        var slowUpdates = Target(DiscordPartKind.Updates) with { BestTlsMs = 620 };
        var slowMain = Target(DiscordPartKind.Main) with { BestTlsMs = 580 };
        var fastGateway = Target(DiscordPartKind.Gateway) with { BestTlsMs = 90 };
        var report = HealthyReport(overrides: [slowUpdates, slowMain, fastGateway]);

        var selected = DiscordTuneRun.SelectSlowOrFlakyCloudflareTargets(report, DiscordSymptoms.None);
        Assert.Equal(2, selected.Count);
        Assert.Contains(selected, t => t.Kind == DiscordPartKind.Updates);
        Assert.Contains(selected, t => t.Kind == DiscordPartKind.Main);

        // Ускорение 600 → 95 мс без сбоев: снимаем IP fallback с 162.159.128.0/17.
        var fastEval = DiscordTuneRun.EvaluateIpFallbackSlowdown(
        [
            new("Обновления", 2, 2, 620, 2, 2, 95, true),
            new("Сайт и API", 2, 2, 580, 2, 2, 95, true),
        ]);
        Assert.True(fastEval.Slowed);
        Assert.False(fastEval.HadFlaky);
        Assert.Equal(600, fastEval.BeforeAvgMs);
        Assert.Equal(95, fastEval.AfterAvgMs);

        // Незначительная разница 500 → 440 мс: НЕ снимаем.
        var minorEval = DiscordTuneRun.EvaluateIpFallbackSlowdown(
        [
            new("Обновления", 2, 2, 500, 2, 2, 440, true),
        ]);
        Assert.False(minorEval.Slowed);

        // Частичный обрыв 1/2 → 2/2: снимаем.
        var flakyEval = DiscordTuneRun.EvaluateIpFallbackSlowdown(
        [
            new("Обновления", 2, 1, 200, 2, 2, 180, true),
        ]);
        Assert.True(flakyEval.Slowed);
        Assert.True(flakyEval.HadFlaky);

        // Любой сбой без IP fallback отменяет снятие.
        var brokenEval = DiscordTuneRun.EvaluateIpFallbackSlowdown(
        [
            new("Обновления", 2, 2, 620, 2, 1, 95, true),
        ]);
        Assert.False(brokenEval.Slowed);

        // Решение DiscordTuner включает ExcludeDiscordCloudflare с числами замера.
        var decision = DiscordTuner.Decide(
            report,
            DiscordSymptoms.StartupOrUpdates,
            new DiscordTrialResults
            {
                IpFallbackSlowedTls = true,
                IpFallbackBeforeMs = 600,
                IpFallbackAfterMs = 95,
                IpFallbackOpenedLabels = ["Обновления", "Сайт и API"],
            },
            V14Context());
        Assert.Equal(DiscordIpFallbackMode.ExcludeDiscordCloudflare, decision.Tune!.IpFallback);
        Assert.Contains(decision.Choices, c => c.What.Contains("IP fallback") && c.Why.Contains("600") && c.Why.Contains("95"));

        // Если ранее снятый IP fallback снова нужен голосу — возвращаем Keep.
        var restored = DiscordTuner.Decide(
            HealthyReport(overrides: [Target(DiscordPartKind.VoiceControl2083, healthy: false, tcpOk: true)]),
            DiscordSymptoms.VoiceConnect,
            new DiscordTrialResults { IpFallbackRestoredVoice = true },
            V14Context(current: new DiscordTune { IpFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare }));
        Assert.Equal(DiscordIpFallbackMode.Keep, restored.Tune!.IpFallback);
        Assert.False(restored.NothingLeft);
        Assert.Contains(restored.Choices, c => c.What.Contains("IP fallback") && c.Verdict.Contains("вернуть"));
    }

    [Fact]
    public void BrokenTargetsCoveredByRemovableForeignHostsDeferVpnAndServicePin()
    {
        var blockedUpdates = Target(DiscordPartKind.Updates, healthy: false, tcpOk: false, asideTcpOk: false);
        var report = HealthyReport(foreignHosts: ["updates.discord.com"], overrides: [blockedUpdates]);

        var pinCandidates = DiscordTuneRun.SelectServicePinCandidates(
            report,
            DiscordSymptoms.StartupOrUpdates,
            new DiscordTrialResults(),
            [],
            removingForeignHosts: ["updates.discord.com"]);
        Assert.Empty(pinCandidates);

        var decision = DiscordTuner.Decide(report, DiscordSymptoms.StartupOrUpdates, context: V14Context());
        Assert.False(decision.NothingLeft);
        Assert.Contains("updates.discord.com", decision.RemoveForeignHosts);
        Assert.Contains(decision.Choices, c => c.What == "Обновления" && c.Verdict.Contains("очистки hosts"));
    }

    [Fact]
    public void SelectFailedGroupsForRecipeTrial_skips_targets_covered_by_removable_foreign_hosts()
    {
        var failedUpdates = Target(DiscordPartKind.Updates, healthy: false, tcpOk: true, asideTcpOk: true);
        var failedMain = Target(DiscordPartKind.Main, healthy: false, tcpOk: true, asideTcpOk: true);
        var failedGateway = Target(DiscordPartKind.Gateway, healthy: false, tcpOk: true, asideTcpOk: true);

        var report = HealthyReport(
            foreignHosts: ["updates.discord.com", "discord.com"],
            overrides: [failedUpdates, failedMain, failedGateway]);

        var withAdmin = DiscordTuneRun.SelectFailedGroupsForRecipeTrial(
            report,
            DiscordSymptoms.StartupOrUpdates | DiscordSymptoms.ChatOrGateway,
            canWriteHosts: true);

        // updates.discord.com полностью покрыт съёмным hosts — группа не идёт в RecipeTrial.
        Assert.False(withAdmin.ContainsKey("updates"));
        // В группе main покрыт только discord.com — gateway.discord.gg остаётся для подбора.
        Assert.True(withAdmin.TryGetValue("main", out var mainTargets));
        Assert.Single(mainTargets!);
        Assert.Equal(DiscordPartKind.Gateway, mainTargets![0].Kind);

        // Без прав администратора hosts снять нельзя — обе группы идут в подбор.
        var withoutAdmin = DiscordTuneRun.SelectFailedGroupsForRecipeTrial(
            report,
            DiscordSymptoms.StartupOrUpdates | DiscordSymptoms.ChatOrGateway,
            canWriteHosts: false);

        Assert.True(withoutAdmin.ContainsKey("updates"));
        Assert.Equal(2, withoutAdmin["main"].Count);
    }

    [Fact]
    public void SaveWithRemovedSwaps_preserves_existing_applied_service_pins_when_merging_step_pins()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-dc-pins-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settingsPath = Path.Combine(dir, "netzapret.json");
            AppSettings.Fresh.Save(settingsPath);

            var step1 = DiscordTuneRun.SaveWithRemovedSwaps(
                new DiscordTune { VoiceFakeBlob = "stun.bin" },
                path: settingsPath,
                appliedServicePins: ["discord"]).Settings;
            Assert.Equal(["discord"], step1.Discord?.AppliedServicePins);

            // На 2-м шаге пины не ставились (appliedServicePins пуст), но ID с 1-го шага передан в tune.
            var step2NoNewPin = DiscordTuneRun.SaveWithRemovedSwaps(
                new DiscordTune { VoiceFakeBlob = "stun2.bin", AppliedServicePins = ["discord"] },
                path: settingsPath,
                appliedServicePins: []).Settings;
            Assert.Equal(["discord"], step2NoNewPin.Discord?.AppliedServicePins);

            // На 3-м шаге добавился второй пин — прежний ID сохраняется рядом без дублей.
            var step3SecondPin = DiscordTuneRun.SaveWithRemovedSwaps(
                new DiscordTune { VoiceFakeBlob = "stun2.bin", AppliedServicePins = ["discord"] },
                path: settingsPath,
                appliedServicePins: ["DISCORD", "discord-images"]).Settings;
            Assert.Equal(["discord", "discord-images"], step3SecondPin.Discord?.AppliedServicePins);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BuildSpecsSkipsOwnPinnedRtcHostToProbeOtherRegions()
    {
        var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "finland14079.discord.media",
        };

        // Прибитый нашим пином discord-voice финский сервер не должен заслонять проверку неприбитых регионов.
        var specsPinned = DiscordNodes.BuildSpecs(
            new DiscordVoiceLearn.RtcEndpoint("finland14079.discord.media", 443, "2026-12-24 14:04:00"),
            pinned);
        var vc443Pinned = specsPinned.Single(s => s.Kind == DiscordPartKind.VoiceControl443);
        Assert.Equal(DiscordVoiceProbe.ControlHost, vc443Pinned.DnsHost);
        Assert.Equal(DiscordVoiceProbe.ControlSni, vc443Pinned.Sni);
        Assert.False(vc443Pinned.FromLog);

        // Неприбитый региональный RTC-сервер из журнала по-прежнему используется.
        var specsFree = DiscordNodes.BuildSpecs(
            new DiscordVoiceLearn.RtcEndpoint("rotterdam123.discord.media", 443, "2026-12-24 14:04:00"),
            pinned);
        var vc443Free = specsFree.Single(s => s.Kind == DiscordPartKind.VoiceControl443);
        Assert.Equal("rotterdam123.discord.media", vc443Free.DnsHost);
        Assert.True(vc443Free.FromLog);
    }

    [Fact]
    public void VoiceServicePinWarnsAboutFinlandOnlyScopeWhenVoiceProblemReported()
    {
        var report = HealthyReport(overrides:
        [
            Target(DiscordPartKind.VoiceControl443, healthy: false, tcpOk: true),
            Target(DiscordPartKind.VoiceControl2083, healthy: true, tcpOk: true),
        ]);

        var ctxWithPin = V14Context() with { VoiceServicePinActive = true };
        var decision = DiscordTuner.Decide(report, DiscordSymptoms.VoiceConnect, context: ctxWithPin);

        Assert.Contains(decision.Choices, c =>
            c.What == "Пин «Голос Discord»"
            && c.Verdict == "только Финляндия"
            && c.Tone == DiscordChoiceTone.Warn
            && c.Why.Contains("finland10000", StringComparison.OrdinalIgnoreCase));

        // Когда голос уже идёт через VPN — предупреждение о пине десинка не шумит.
        var vpnDecision = DiscordTuner.Decide(
            report,
            DiscordSymptoms.VoiceConnect,
            context: ctxWithPin with { VoiceRoutedToVpn = true });
        Assert.DoesNotContain(vpnDecision.Choices, c => c.What == "Пин «Голос Discord»");
    }

    [Fact]
    public void CompareRollsBackWhenUdpRegressesWithoutTcpGain()
    {
        var udpOk = new VoiceUdpResult("34.0.245.15:50007", Responded: true, RouteReachable: true, ElapsedMs: 70, "ответ IP Discovery за 70 мс");
        var udpSilent = new VoiceUdpResult("34.0.245.15:50007", Responded: false, RouteReachable: false, ElapsedMs: 3000, "тишина");
        var udpPortClosed = new VoiceUdpResult("34.0.245.15:50007", Responded: false, RouteReachable: true, ElapsedMs: 45, "порт закрыт сервером");

        // TCP не стал лучше (9/9 → 9/9), а рабочий UDP замолчал — откат.
        var beforeAllOk = HealthyReport(udp: udpOk);
        var afterUdpDead = HealthyReport(udp: udpSilent);
        var (worseDead, saidDead) = DiscordTuneRun.Compare(beforeAllOk, afterUdpDead);
        Assert.True(worseDead);
        Assert.Contains("UDP: было ок (70 мс), стало молчит", saidDead);

        // ICMP Port Unreachable (маршрут UDP жив, старый порт звонка просто закрылся) — не откат.
        var (worseClosed, _) = DiscordTuneRun.Compare(beforeAllOk, HealthyReport(udp: udpPortClosed));
        Assert.False(worseClosed);

        // Если TCP вырос (например, 8/9 → 9/9), откат не сбрасывает починку TCP, но просадка UDP видна в сводке.
        var beforeOneBad = HealthyReport(udp: udpOk, overrides: [Target(DiscordPartKind.Updates, healthy: false, tcpOk: true)]);
        var (worseTcpImproved, saidImproved) = DiscordTuneRun.Compare(beforeOneBad, afterUdpDead);
        Assert.False(worseTcpImproved);
        Assert.Contains("UDP: было ок (70 мс), стало молчит", saidImproved);
    }

    [Fact]
    public void DescribeVoiceLadderAndDecisionShowStepAndNextHintWithoutRemove()
    {
        var p1 = DiscordTuner.DescribeVoiceLadder("ACTIVE_DISCORD_UDP.bin");
        Assert.NotNull(p1);
        Assert.Equal(1, p1!.Step);
        Assert.Equal(4, p1.Total);
        Assert.Equal("ACTIVE_DISCORD_UDP", p1.CurrentName);
        Assert.Equal("quic_initial_vk_com", p1.NextName);

        var p4 = DiscordTuner.DescribeVoiceLadder("stun.bin");
        Assert.NotNull(p4);
        Assert.Equal(4, p4!.Step);
        Assert.Equal(4, p4.Total);
        Assert.Null(p4.NextBlob);
        Assert.Null(p4.NextName);

        Assert.Null(DiscordTuner.DescribeVoiceLadder(null));
        Assert.Null(DiscordTuner.DescribeVoiceLadder("unknown.bin"));

        var decision = DiscordTuner.Decide(
            HealthyReport(),
            DiscordSymptoms.VoiceConnect,
            context: V14Context());

        var voiceChoice = Assert.Single(decision.Choices, c => c.What == "Звук голоса (UDP)");
        Assert.Contains("1 из 4", voiceChoice.Verdict);
        Assert.Contains("без «Снять»", voiceChoice.Why);
        Assert.Contains("quic_initial_vk_com", voiceChoice.Why);
    }

    private static int IndexOf(ZapretPreset preset, string name) =>
        preset.Sections.ToList().FindIndex(s => string.Equals(s.Name, name, StringComparison.Ordinal));

    private static ZapretPreset Shipped(string name) =>
        new PresetReader().Load(Path.Combine(Repository()!, "presets", name + ".txt"));

    private static string? Repository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NetZapret.sln")))
                return dir.FullName;
        }

        return null;
    }
}

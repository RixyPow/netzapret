using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Выбор подделки у секции пресета (обсуждение №51): подставляется в строку
/// запуска, файл пресета не трогается.
/// </summary>
public sealed class FakeChoiceTests
{
    private const string Voice = "Голосовые звонки/чаты";

    [Fact]
    public void Voice_section_of_v12_lite_has_a_udp_fake_slot()
    {
        var slots = FakeChoice.Slots(V12Lite());
        var voice = Assert.Single(slots, s => s.Section == Voice);

        Assert.Equal("quic_google", voice.Blob);
        Assert.True(voice.Udp);
        Assert.Equal(0, voice.Slot);
        Assert.Contains("discord", voice.Hints, StringComparison.Ordinal);

        // discord.com — hostfakesplit без образца, места подделки там нет.
        Assert.DoesNotContain(slots, s => s.Section == "discord.com");
        Assert.Contains(slots, s => s.Section == "discord.media (voice RTC)" && s.Blob == "tls_google" && !s.Udp);
    }

    [Fact]
    public void Chosen_fake_replaces_only_its_slot_and_is_declared()
    {
        var preset = V12Lite();
        var before = WinwsCommandLine.Build(preset).ToList();
        var after = before.ToList();

        // Так у SuzuyaJ74 в №30: stun2 вместо quic_google у голоса.
        int replaced = FakeChoice.Apply(after, "Universal V12 Lite", [new("Universal V12 Lite", Voice, 0, "stun2.bin")]);

        Assert.Equal(1, replaced);
        Assert.Equal("--blob=nz_fake_stun2:@bin/stun2.bin", after[0]);
        Assert.Contains("--lua-desync=fake:blob=nz_fake_stun2:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:payload=all:repeats=10", after);

        // Всё прочее — побайтно как было.
        var changed = after.Skip(1).Zip(before).Count(p => p.First != p.Second);
        Assert.Equal(1, changed);
        Assert.Equal(before.Count + 1, after.Count);
    }

    [Fact]
    public void Choice_of_another_preset_or_a_vanished_section_changes_nothing()
    {
        var before = WinwsCommandLine.Build(V12Lite()).ToList();
        var after = before.ToList();

        int replaced = FakeChoice.Apply(after, "Universal V12 Lite",
        [
            new("Universal V11 Lite", Voice, 0, "stun2.bin"),
            new("Universal V12 Lite", "Секции такой нет", 0, "stun2.bin"),
            new("Universal V12 Lite", Voice, 5, "stun2.bin"),
        ]);

        Assert.Equal(0, replaced);
        Assert.Equal(before, after);
    }

    [Fact]
    public void Built_in_fake_is_used_by_name_without_declaration()
    {
        var after = WinwsCommandLine.Build(V12Lite()).ToList();
        int count = after.Count;

        FakeChoice.Apply(after, "Universal V12 Lite", [new("Universal V12 Lite", Voice, 0, "fake_default_quic")]);

        Assert.Equal(count, after.Count);
        Assert.Contains(after, a => a.StartsWith("--lua-desync=fake:blob=fake_default_quic:", StringComparison.Ordinal));
    }

    [Fact]
    public void Udp_slot_is_offered_quic_and_udp_samples_only()
    {
        var available = FakeChoice.Available(Path.Combine(RepoRoot(), "vendor", "zapret-gui"));
        var voice = FakeChoice.Slots(V12Lite()).Single(s => s.Section == Voice);
        var fitting = FakeChoice.Fitting(voice, available).Select(b => b.Id).ToList();

        Assert.Contains("stun2.bin", fitting);
        Assert.Contains("ACTIVE_DISCORD_UDP.bin", fitting);
        Assert.Contains("quic_initial_www_google_com.bin", fitting);
        Assert.DoesNotContain("tls_clienthello_sochi_park.bin", fitting);
        Assert.Equal(FakeKind.Tls, FakeChoice.KindOf("nz-tls_clienthello_awswaf_com.bin"));
    }

    /// <summary>
    /// ACTIVE_DISCORD_UDP.bin копии Zapret GUI — пакет QUIC Steam, а не Discord (PR Flowseal №18613,
    /// сверено хэшем 08.11): вид по содержимому, в пометке — чья копия.
    /// </summary>
    [Fact]
    public void A_misnamed_sample_is_marked_by_what_is_inside()
    {
        var available = FakeChoice.Available(Path.Combine(RepoRoot(), "vendor", "zapret-gui"));
        var discord = available.Single(b => b.Id == "ACTIVE_DISCORD_UDP.bin");

        Assert.Equal(FakeKind.Quic, discord.Kind);
        Assert.Contains("копия quic_initial_steamcommunity_com.bin", discord.Note, StringComparison.Ordinal);

        // Честные имена не помечаются, даже если у них есть двойник.
        Assert.Null(available.Single(b => b.Id == "quic_initial_steamcommunity_com.bin").Note);
        Assert.Null(available.Single(b => b.Id == "stun2.bin").Note);
    }

    [Fact]
    public void Kind_is_read_from_the_first_bytes()
    {
        Assert.Equal(FakeKind.Tls, FakeChoice.ContentKind([0x16, 0x03, 0x01, 0x02, 0x00]));
        Assert.Equal(FakeKind.Quic, FakeChoice.ContentKind([0xC5, 0x00, 0x00, 0x00, 0x01, 0x14]));
        Assert.Equal(FakeKind.Quic, FakeChoice.ContentKind([0xD3, 0x6B, 0x33, 0x43, 0xCF]));

        var stun = new byte[20];
        stun[1] = 0x01;
        stun[4] = 0x21; stun[5] = 0x12; stun[6] = 0xA4; stun[7] = 0x42;
        Assert.Equal(FakeKind.Udp, FakeChoice.ContentKind(stun));

        Assert.Null(FakeChoice.ContentKind([0x00, 0x01, 0x02]));
        Assert.Null(FakeChoice.ContentKind([0xC0, 0x12, 0x34, 0x56, 0x78]));
    }

    /// <summary>
    /// Game filter (№64; с 08.12 — Flowseal 2.0.0): пять мест в TCP
    /// (tls_client_hello ×2, http_req ×1, unknown ×2) и одно в UDP; выбор у них
    /// один на любой пресет и подставляется в его секции.
    /// </summary>
    [Fact]
    public void Game_filter_slots_take_a_choice_under_any_preset()
    {
        var slots = FakeChoice.GameFilterSlots();
        var tcp = slots.Where(s => s.Section == GameFilter.TcpName && !s.Udp).ToList();

        Assert.Equal(5, tcp.Count);
        Assert.Equal(
            ["tls_client_hello", "tls_client_hello", "http_req", "unknown", "unknown"],
            tcp.Select(s => s.Payload));
        Assert.StartsWith("TCP (http_req) · ", tcp[2].StepLabel);

        var udp = Assert.Single(slots, s => s.Section == GameFilter.UdpName);
        Assert.True(udp.Udp);
        Assert.Null(udp.Payload);
        Assert.Equal("ACTIVE_GAME_UDP.bin", udp.BlobFile);

        var before = WinwsCommandLine.Build(V12Lite(), gameFilter: true).ToList();
        var after = before.ToList();

        int replaced = FakeChoice.Apply(after, "Universal V12 Lite",
        [
            new(FakeChoice.GameFilterKey, GameFilter.TcpName, 2, "tls_clienthello_4pda_to.bin"),
            new(FakeChoice.GameFilterKey, GameFilter.UdpName, 0, "stun2.bin"),
        ]);

        Assert.Equal(2, replaced);
        Assert.Contains("--lua-desync=fake:blob=nz_fake_tls_clienthello_4pda_to:tcp_ts=-600000:repeats=8", after);
        Assert.Contains("--lua-desync=fake:blob=nz_fake_stun2:repeats=10:payload=all", after);
        Assert.DoesNotContain("--lua-desync=fake:blob=nz_game_udp:repeats=10:payload=all", after);

        // Без game filter его секций в строке нет — выбор ничего не трогает.
        var plain = WinwsCommandLine.Build(V12Lite()).ToList();
        var same = plain.ToList();
        Assert.Equal(0, FakeChoice.Apply(same, "Universal V12 Lite", [new(FakeChoice.GameFilterKey, GameFilter.UdpName, 0, "stun2.bin")]));
        Assert.Equal(plain, same);
    }

    /// <summary>
    /// Четыре образца пакетов Google из Flowseal 2.0.0 лежат в config/blobs/
    /// и распознаются по виду без ложных предупреждений.
    /// </summary>
    [Fact]
    public void Flowseal_200_google_blobs_are_shipped_and_classified()
    {
        var blobsDir = Path.Combine(RepoRoot(), "config", "blobs");
        var expected = new (string File, FakeKind Kind)[]
        {
            ("quic_initial_www_google_com_2.bin", FakeKind.Quic),
            ("quic_initial_www_google_com_3.bin", FakeKind.Quic),
            ("tls_clienthello_www_google_com_2.bin", FakeKind.Tls),
            ("tls_clienthello_www_google_com_3.bin", FakeKind.Tls),
        };

        var tempRoot = Path.Combine(Path.GetTempPath(), $"nz-blobs-{Guid.NewGuid():N}");
        var binDir = Path.Combine(tempRoot, "bin");
        Directory.CreateDirectory(binDir);

        try
        {
            foreach (var (file, _) in expected)
            {
                var source = Path.Combine(blobsDir, file);
                Assert.True(File.Exists(source), $"нет {source}");
                File.Copy(source, Path.Combine(binDir, "nz-" + file));
            }

            var available = FakeChoice.Available(tempRoot);

            foreach (var (file, kind) in expected)
            {
                var item = Assert.Single(available, b => b.Id == "nz-" + file);
                Assert.Equal(kind, item.Kind);
                Assert.Null(item.Note);
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    /// <summary>
    /// Отчёт NZ-0B2CBA (29.12): секция «Discord voice (IP fallback)» по умолчанию вырезается
    /// <see cref="AddressSectionsOff"/>, пока «Звук голоса (адреса)» не стоит на «Десинке»
    /// и не включена автонастройка Discord; секции Game Filter не запущены при выключенном Game Filter.
    /// </summary>
    [Fact]
    public void Inactive_sections_marks_disabled_address_and_game_filter_sections()
    {
        var v15 = new PresetReader().Load(Path.Combine(RepoRoot(), "presets", "Universal V15 Lite.txt"));
        var defaultOff = AddressSectionsOff.Choose(NetZapret.Core.Rules.UserRulesFile.Empty());

        var inactive = FakeChoice.InactiveSections(v15, defaultOff, discordVoiceIpFallbackActive: false, gameFilterEnabled: false);

        Assert.True(inactive.TryGetValue("Discord voice (IP fallback)", out var voiceReason));
        Assert.Contains("Звук голоса (адреса)", voiceReason, StringComparison.Ordinal);
        Assert.Contains("не «Десинк»", voiceReason, StringComparison.Ordinal);
        Assert.Contains(GameFilter.TcpName, inactive.Keys);
        Assert.Contains(GameFilter.UdpName, inactive.Keys);
        Assert.DoesNotContain("Голосовые звонки/чаты", inactive.Keys);

        // Когда автонастройка Discord возвращает UDP-секцию голоса, а Game filter включён — предупреждений нет.
        var activeByTune = FakeChoice.InactiveSections(v15, defaultOff, discordVoiceIpFallbackActive: true, gameFilterEnabled: true);
        Assert.DoesNotContain("Discord voice (IP fallback)", activeByTune.Keys);
        Assert.DoesNotContain(GameFilter.TcpName, activeByTune.Keys);
        Assert.DoesNotContain(GameFilter.UdpName, activeByTune.Keys);

        // При выключении «Запасного пути по адресам» помечается discord.com (IP fallback).
        var withIpFallbackOff = FakeChoice.InactiveSections(v15, ["ipset-discord.txt"], discordVoiceIpFallbackActive: false, gameFilterEnabled: true);
        Assert.True(withIpFallbackOff.TryGetValue("discord.com (IP fallback)", out var ipFallbackReason));
        Assert.Contains("Запасной путь по адресам", ipFallbackReason, StringComparison.Ordinal);
    }

    /// <summary>
    /// Порт Flowseal general (ALT11) 2.0.0: все 7 рабочих секций видны в <see cref="FakeChoice.Slots"/>,
    /// многополезные TCP-секции (<c>Domain TLS</c>, <c>IP TLS</c>) помечают <see cref="FakeSlot.Payload"/>,
    /// а <see cref="DiscordAddon.PresetVoiceBlob"/> узнаёт <c>ACTIVE_DISCORD_UDP.bin</c>.
    /// </summary>
    [Fact]
    public void Flowseal_alt11_exposes_voice_and_multipayload_slots_cleanly()
    {
        var preset = new PresetReader().Load(Path.Combine(RepoRoot(), "presets", "Flowseal ALT11.txt"));
        var slots = FakeChoice.Slots(preset);

        Assert.Equal("Flowseal ALT11", preset.Name);
        Assert.Equal("2.0.0", preset.BuiltinVersion);
        Assert.Equal(7, preset.Sections.Count);

        var voice = Assert.Single(slots, s => s.Section == "Discord Voice");
        Assert.True(voice.Udp);
        Assert.Equal("ACTIVE_DISCORD_UDP.bin", voice.BlobFile);
        Assert.Equal("ACTIVE_DISCORD_UDP.bin", DiscordAddon.PresetVoiceBlob(preset));

        var domainQuic = slots.Where(s => s.Section == "Domain Quic").ToList();
        Assert.Equal(2, domainQuic.Count);
        Assert.All(domainQuic, s => Assert.True(s.Udp));

        var domainTls = slots.Where(s => s.Section == "Domain TLS").ToList();
        Assert.Equal(3, domainTls.Count);
        Assert.Equal(["tls_client_hello", "tls_client_hello", "http_req"], domainTls.Select(s => s.Payload));
        Assert.StartsWith("TCP (http_req) · ", domainTls[2].StepLabel);

        var ipTls = slots.Where(s => s.Section == "IP TLS").ToList();
        Assert.Equal(3, ipTls.Count);
        Assert.Equal(["tls_client_hello", "tls_client_hello", "http_req"], ipTls.Select(s => s.Payload));
    }

    private static ZapretPreset V12Lite() =>
        new PresetReader().Load(Path.Combine(RepoRoot(), "presets", "Universal V12 Lite.txt"));

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "NetZapret.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("нет корня репозитория");
    }
}

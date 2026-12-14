using NetZapret.Core;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Согласование автонастройки YouTube и Discord с пользовательскими рецептами из rules.user.yaml
/// (отчёт NZ-511935, 14.12): свой рецепт на googlevideo.com не должен затенять подобранный автонастройкой.
/// </summary>
public sealed class AutoTuneOverridesTests
{
    private static ZapretPreset SamplePreset()
    {
        var raw = """
            --wf-tcp-out=80,443
            --blob=tls_google:@bin/tls_clienthello_www_google_com.bin
            --blob=tls_4pda:@bin/tls_clienthello_4pda_to.bin
            --new
            --name=googlevideo.com (CDN сервера)
            --filter-tcp=80,443
            --hostlist=lists/nz-googlevideo.txt
            --out-range=-d8
            --lua-desync=multidisorder:pos=1,midsld
            --new
            --name=youtube.com
            --filter-tcp=80,443
            --hostlist=lists/nz-youtube.txt
            --out-range=-d8
            --lua-desync=multidisorder:pos=1,midsld
            --new
            --name=updates.discord.com
            --filter-tcp=443
            --hostlist=lists/nz-discord-updates.txt
            --out-range=-d10
            --lua-desync=multidisorder:pos=1,midsld
            --new
            --name=discord.media (voice RTC)
            --filter-tcp=80,443,2083
            --hostlist=lists/nz-discord-media.txt
            --out-range=-d10
            --lua-desync=syndata:blob=tls_google
            --new
            --name=discord.com
            --filter-tcp=80,443,2083
            --hostlist=lists/nz-discord.txt
            --out-range=-d10
            --lua-desync=multidisorder:pos=1,midsld
            """;

        var path = Path.Combine(Path.GetTempPath(), $"nz-autotune-test-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(path, raw);
            return new PresetReader().Load(path);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private static int IndexOfProfile(IReadOnlyList<string> args, string name)
    {
        var token = "--name=" + name;
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == token)
                return i;
        }

        return -1;
    }

    [Fact]
    public void WinwsCommandLine_places_youtube_autotune_above_own_recipe_but_below_own_pass()
    {
        var preset = YoutubeAddon.Apply(SamplePreset(), new YoutubeTune
        {
            VideoRecipeId = "fake-fakedsplit",
            ThumbnailsRecipeId = "fake-fakedsplit",
        });

        var own = new List<OwnDesyncProfile>
        {
            new()
            {
                Name = "Google (сервисы)",
                Steps = ["multidisorder:pos=1,midsld"],
                HostListPath = "C:/NetZapret/runtime/desync/google.txt",
            },
            new()
            {
                Name = "pass",
                Steps = ["pass"],
                HostListPath = "C:/NetZapret/runtime/desync/pass.txt",
            },
        };

        var built = WinwsCommandLine.Build(preset, own: own);

        int passIdx = IndexOfProfile(built, "NetZapret: pass");
        int videoIdx = IndexOfProfile(built, "YouTube: автонастройка (узлы видео)");
        int thumbIdx = IndexOfProfile(built, "YouTube: автонастройка (превью)");
        int ownIdx = IndexOfProfile(built, "NetZapret: Google (сервисы)");
        int presetVideoIdx = IndexOfProfile(built, "googlevideo.com (CDN сервера)");

        Assert.True(passIdx >= 0);
        Assert.True(videoIdx > passIdx);
        Assert.True(thumbIdx > passIdx);
        Assert.True(ownIdx > videoIdx);
        Assert.True(ownIdx > thumbIdx);
        Assert.True(presetVideoIdx > ownIdx);
    }

    [Fact]
    public void WinwsCommandLine_places_discord_narrow_autotune_above_own_and_keeps_main_below_updates()
    {
        var preset = DiscordAddon.Apply(SamplePreset(), new DiscordTune
        {
            VoiceControlRecipeId = "fake-fakedsplit",
            ImagesRecipeId = "fake-fakedsplit",
            MainRecipeId = "fake-fakedsplit",
        });

        var own = new List<OwnDesyncProfile>
        {
            new()
            {
                Name = "Twitter/X",
                Steps = ["multisplit:pos=1:seqovl=568:seqovl_pattern=tls_4pda"],
                HostListPath = "C:/NetZapret/runtime/desync/twitter.txt",
            },
        };

        var built = WinwsCommandLine.Build(preset, own: own);

        int voiceIdx = IndexOfProfile(built, "Discord: автонастройка (управление голосом)");
        int imagesIdx = IndexOfProfile(built, "Discord: автонастройка (картинки)");
        int ownIdx = IndexOfProfile(built, "NetZapret: Twitter/X");
        int presetUpdatesIdx = IndexOfProfile(built, "updates.discord.com");
        int mainTuneIdx = IndexOfProfile(built, "Discord: автонастройка (сайт и чат)");
        int presetMainIdx = IndexOfProfile(built, "discord.com");

        Assert.True(voiceIdx >= 0 && imagesIdx >= 0);
        Assert.True(ownIdx > voiceIdx);
        Assert.True(ownIdx > imagesIdx);
        // Широкая секция «сайт и чат» (discord.com) не поднимается выше пресетовской updates.discord.com.
        Assert.True(presetUpdatesIdx > ownIdx);
        Assert.True(mainTuneIdx > presetUpdatesIdx);
        Assert.True(presetMainIdx > mainTuneIdx);
    }

    [Fact]
    public void FilterOwnDomains_strips_autotuned_domains_preserves_pass_and_narrow_subdomains()
    {
        var youtube = new YoutubeTune
        {
            VideoRecipeId = "fake-fakedsplit",
            SiteRecipeId = "fake-fakedsplit",
        };
        var discord = new DiscordTune
        {
            MainRecipeId = "fake-fakedsplit",
        };

        var covered = AutoTuneOverrides.CoveredDomains(youtube, discord, zapretRoot: null);

        var domains = new[]
        {
            "googlevideo.com",
            "youtube.com",
            "www.youtube.com",
            "discord.com",
            "updates.discord.com",
            "example.org",
        };

        var activeSteps = new[] { "multidisorder:pos=1,midsld" };
        var filtered = AutoTuneOverrides.FilterOwnDomains(domains, activeSteps, covered, out int stripped);

        Assert.Equal(4, stripped);
        Assert.Equal(["updates.discord.com", "example.org"], filtered);

        // Явный pass («не трогать») не снимается даже при активной автонастройке.
        var keptPass = AutoTuneOverrides.FilterOwnDomains(domains, ["pass"], covered, out int passStripped);
        Assert.Equal(0, passStripped);
        Assert.Equal(domains, keptPass);

        // При пустой (неактивной) автонастройке домены не трогаются.
        var inactiveCovered = AutoTuneOverrides.CoveredDomains(
            new YoutubeTune(),
            discord: null,
            zapretRoot: null);
        Assert.Empty(inactiveCovered);
    }
}

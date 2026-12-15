using System.Text;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class AuditWave2Tests
{
    private static ZapretPreset MinimalPreset() => new()
    {
        Name = "Minimal",
        FilePath = "minimal.txt",
        GlobalArguments = ["--wf-tcp-out=443"],
        Sections =
        [
            new ZapretSection
            {
                Name = "Web",
                HostListPaths = ["lists/nz-youtube.txt"],
                InlineDomains = [],
                IpSetPaths = [],
                DesyncRecipes = ["multidisorder:pos=1"],
                RawArguments = ["--name=Web", "--filter-tcp=443", "--hostlist=lists/nz-youtube.txt", "--lua-desync=multidisorder:pos=1"],
            },
        ],
    };

    [Fact]
    public void DiscordAddon_rejects_traversal_and_omits_unused_voice_blob()
    {
        var preset = MinimalPreset();

        var traversal = DiscordAddon.Apply(preset, new DiscordTune { VoiceFakeBlob = "../secret.bin", VoiceIpFallback = true });
        Assert.DoesNotContain(traversal.GlobalArguments, a => a.Contains("secret.bin", StringComparison.OrdinalIgnoreCase));

        var unused = DiscordAddon.Apply(preset, new DiscordTune { VoiceFakeBlob = "custom_stun.bin", VoiceIpFallback = false });
        Assert.DoesNotContain(unused.GlobalArguments, a => a.StartsWith("--blob=nz_dt_voice:", StringComparison.Ordinal));
    }

    [Fact]
    public void YoutubeAddon_SameLine_tracks_extra_cidrs_options_and_uses_nz_googlevideo()
    {
        var a = new YoutubeTune { ExtraWindowCidrs = ["192.178.0.0/16"], AlwaysSmallWindow = false };
        var b = new YoutubeTune { ExtraWindowCidrs = ["192.178.0.0/16"], AlwaysSmallWindow = true };
        var c = new YoutubeTune { ExtraWindowCidrs = ["192.178.0.0/16"], ResetAfterSeconds = 5 };

        Assert.False(YoutubeAddon.SameLine(a, b, presetHasRecipe: false));
        Assert.False(YoutubeAddon.SameLine(a, c, presetHasRecipe: false));

        var dropped = YoutubeAddon.Apply(MinimalPreset(), new YoutubeTune { DropQuic = true });
        Assert.Contains(dropped.Sections[0].RawArguments, arg => arg == "--hostlist=lists/nz-googlevideo.txt");
    }

    [Fact]
    public void WinwsOptimizer_does_not_compact_hostlist_domains_with_exemptions()
    {
        var args = new List<string>
        {
            "--wf-tcp-out=443",
            "--name=P1",
            "--filter-tcp=443",
            "--hostlist-domains=example.com,!skip.example.com",
            "--hostlist-domains=other.org",
            "--lua-desync=pass",
        };

        WinwsOptimizer.Apply(args, zapretRoot: null);

        Assert.Equal(2, args.Count(a => a.StartsWith("--hostlist-domains=", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void WinwsOptimizer_EstimateCommandLineLength_counts_backslashes_before_quote()
    {
        // В CommandLineToArgvW «a\\\"b» (2 слэша перед кавычкой) кодируется как "a\\\\\"b" (+2 за кавычки, +2 за удвоение '\', +1 за '\"').
        var plain = WinwsOptimizer.EstimateCommandLineLength(["ab"]);
        var withEscapes = WinwsOptimizer.EstimateCommandLineLength(["a\\\\\"b"]);

        Assert.Equal(plain + 8, withEscapes);
    }

    [Fact]
    public void SiteFixer_StripWww_preserves_two_label_www_domain()
    {
        Assert.Equal("*.www.ru", SiteFixer.RuleValue("www.ru"));
        Assert.Equal("*.example.com", SiteFixer.RuleValue("www.example.com"));
        Assert.Equal("*.example.com", SiteFixer.RuleValue("WWW.example.com"));
    }

    [Fact]
    public void ShieldSync_SyncIfStale_keeps_file_with_empty_marker_when_all_exclusions_removed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-shield-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var hostsPath = Path.Combine(dir, "hosts");
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var baseRulesPath = Path.Combine(dir, "rules.yaml");
            var excludePath = Path.Combine(dir, "desync-exclude.txt");
            var keepPath = Path.Combine(dir, "desync-keep.txt");

            File.WriteAllText(hostsPath, "# empty\r\n");
            File.WriteAllText(baseRulesPath, "rules: []\r\ndefault:\r\n  mode: desync\r\n");
            // Перекрываем базовый нижний слой RuZones на desync, чтобы freshList стал строго пустым.
            File.WriteAllText(rulesPath,
                "rules:\r\n" +
                "  - match: domain\r\n    value: \"*.ru\"\r\n    mode: desync\r\n" +
                "  - match: domain\r\n    value: \"*.su\"\r\n    mode: desync\r\n" +
                "  - match: domain\r\n    value: \"*.xn--p1ai\"\r\n    mode: desync\r\n");
            File.SetLastWriteTimeUtc(rulesPath, DateTime.UtcNow.AddMinutes(-10));
            File.WriteAllText(excludePath, "stale.example.com\n");
            File.SetLastWriteTimeUtc(excludePath, DateTime.UtcNow.AddMinutes(-5));

            var settings = new AppSettings { Mode = OperatingMode.DesyncOnly, RulesPath = baseRulesPath };
            var res = ShieldSync.SyncIfStale(settings, rulesPath: rulesPath, hostsPath: hostsPath, excludePath: excludePath, keepPath: keepPath);

            Assert.True(res.Updated);
            Assert.Contains("stale.example.com", res.RemovedNames);
            Assert.True(File.Exists(excludePath));
            Assert.Empty(ShieldSync.ReadListFile(excludePath));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EngineErrors_does_not_attribute_tg_proxy_dns_line_to_singbox()
    {
        var generic = EngineErrors.MatchLogLine("supervisor.log", "2026-12-16 01:00:00 tg-ws-proxy: DNS error, процесс завершился с кодом 1");
        Assert.Null(generic);

        var portInUse = EngineErrors.MatchLogLine("supervisor.log", "2026-12-16 01:00:00 tg-ws-proxy: DNS bind address already in use, процесс завершился с кодом 1");
        Assert.NotNull(portInUse);
        Assert.Equal("NZ-PORT-INUSE", portInUse!.Code);
        Assert.Contains("tg-ws-proxy", portInUse.Advice, StringComparison.OrdinalIgnoreCase);

        var dnsEngine = EngineErrors.MatchLogLine("supervisor.log", "2026-12-16 01:00:00 DNS: bind: address already in use, процесс завершился с кодом 1");
        Assert.NotNull(dnsEngine);
        Assert.Equal("NZ-SB-PORT-INUSE", dnsEngine!.Code);
    }

    [Fact]
    public void ProxyUriParser_vmess_rejects_port_zero_and_empty_required_fields()
    {
        static string Vmess(string json) => "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

        Assert.False(ProxyUriParser.TryParse(Vmess("""{"add":"1.2.3.4","port":"0","id":"11111111-1111-1111-1111-111111111111"}"""), out _, out _));
        Assert.False(ProxyUriParser.TryParse(Vmess("""{"add":"   ","port":"443","id":"11111111-1111-1111-1111-111111111111"}"""), out _, out _));
        Assert.False(ProxyUriParser.TryParse(Vmess("""{"add":"1.2.3.4","port":"443","id":"   "}"""), out _, out _));
    }

    [Fact]
    public void SubscriptionParser_LooksLikeHtml_catches_xml_and_error_fragments()
    {
        Assert.True(SubscriptionParser.LooksLikeHtml("<?xml version=\"1.0\"?><error/>"));
        Assert.True(SubscriptionParser.LooksLikeHtml("<center><h1>502 Bad Gateway</h1></center>"));
        Assert.True(SubscriptionParser.LooksLikeHtml("<h1>403 Forbidden</h1>"));
        Assert.False(SubscriptionParser.LooksLikeHtml("vless://1111@example.com:443#DE"));
    }

    [Fact]
    public void DiscordTuner_QuicBlockedByForeignOrShield_matches_formatted_shield_entry()
    {
        var report = new DiscordProbeReport
        {
            Targets = [],
            Log = new DiscordLogInsights(),
        };
        var ctx = new DiscordTunerContext
        {
            ShieldBypassedDomains = ["discordapp.net ← правило «*.discordapp.net» (напрямую)"],
        };

        Assert.True(DiscordTuner.QuicBlockedByForeignOrShield(report, ctx));
    }

    [Fact]
    public void DiscordTuneRun_SelectServicePinCandidates_skips_ip_fallback_solved_group()
    {
        var report = new DiscordProbeReport
        {
            Targets =
            [
                new DiscordTargetResult
                {
                    Kind = DiscordPartKind.Main,
                    Label = "discord.com",
                    DnsHost = "discord.com",
                    Sni = "discord.com",
                    Port = 443,
                    Address = "162.159.135.232",
                    Tries = 1,
                    TcpOk = 1,
                    TlsOk = 0,
                },
            ],
            Log = new DiscordLogInsights(),
        };

        var trials = new DiscordTrialResults
        {
            IpFallbackBrokeTls = true,
            IpFallbackOpenedGroups = ["main"],
        };

        var candidates = DiscordTuneRun.SelectServicePinCandidates(report, DiscordSymptoms.None, trials, []);
        Assert.Empty(candidates);
    }
}

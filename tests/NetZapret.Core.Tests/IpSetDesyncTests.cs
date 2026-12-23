using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Рецепты десинка (TCP + UDP/игровые) для списков адресов (<see cref="MatchKind.IpSet"/>):
/// хранение, сборка профилей <c>winws2 --ipset=</c>, порядок ниже доменных секций пресета,
/// расширение игровых портов, диагностика и оптимизация.
/// </summary>
public sealed class IpSetDesyncTests : IDisposable
{
    private readonly string _temp = Path.Combine(
        Path.GetTempPath(),
        "netzapret-ipset-desync-" + Guid.NewGuid().ToString("N")[..8]);

    public IpSetDesyncTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_temp))
                Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void UserRules_share_and_bundles_roundtrip_tcp_and_udp_recipes_on_ipset()
    {
        var yamlPath = Path.Combine(_temp, "rules.user.yaml");
        var rules = UserRulesFile.Load(yamlPath);

        rules.Set(MatchKind.IpSet, "config/lists/albion-network.txt", RoutingMode.Desync,
            recipe: "tls-multisplit-sni", udpRecipe: UdpRecipeCatalog.GameFilterId);
        rules.Set(MatchKind.Domain, "*.example.org", RoutingMode.Desync,
            recipe: "tls-multisplit-sni", udpRecipe: UdpRecipeCatalog.GameFilterId);
        rules.Save();

        var reloaded = UserRulesFile.Load(yamlPath);
        var ipSet = Assert.Single(reloaded.Entries, e => e.Match == MatchKind.IpSet);
        var dom = Assert.Single(reloaded.Entries, e => e.Match == MatchKind.Domain);

        Assert.Equal("tls-multisplit-sni", ipSet.Recipe);
        Assert.Equal(UdpRecipeCatalog.GameFilterId, ipSet.UdpRecipe);
        Assert.Null(dom.UdpRecipe);

        // RulesShare читает и видит смену UdpRecipe у ipset.
        var shared = RulesShare.Read(yamlPath);
        Assert.Equal(UdpRecipeCatalog.GameFilterId, Assert.Single(shared, e => e.Match == MatchKind.IpSet).UdpRecipe);

        var updated = shared.Select(e =>
            e.Match == MatchKind.IpSet ? e with { UdpRecipe = "game-udp-fake" } : e).ToList();
        var diff = RulesShare.Compare(shared, updated);
        Assert.Single(diff.Changed);

        // RouteBundles переносит оба рецепта на ipset.
        var bundlePath = Path.Combine(_temp, "albion.bundle.yaml");
        var bundle = RouteBundles.Export(
            [(MatchKind.IpSet, "config/lists/albion-network.txt")], folder: null, reloaded, new AppSettings(), _temp);
        Assert.Equal("tls-multisplit-sni", Assert.Single(bundle.Routes).Recipe);
        Assert.Equal(UdpRecipeCatalog.GameFilterId, Assert.Single(bundle.Routes).UdpRecipe);

        RouteBundles.Write(bundle, bundlePath);
        var parsed = RouteBundles.Read(bundlePath);
        Assert.Equal(UdpRecipeCatalog.GameFilterId, Assert.Single(parsed.Routes).UdpRecipe);

        // Переключение на Direct очищает оба рецепта.
        reloaded.Set(MatchKind.IpSet, "config/lists/albion-network.txt", RoutingMode.Direct);
        reloaded.Save();
        var afterDirect = Assert.Single(UserRulesFile.Load(yamlPath).Entries, e => e.Match == MatchKind.IpSet);
        Assert.Null(afterDirect.Recipe);
        Assert.Null(afterDirect.UdpRecipe);
    }

    [Fact]
    public void WriteIpSetLists_and_IpSetDesyncLists_roundtrip_and_split_game_filter_tcp_and_udp()
    {
        var dir = Path.Combine(_temp, "desync-ipsets");
        var jsonPath = Path.Combine(_temp, "desync-ipsets.json");
        var gf = UdpRecipeCatalog.Find(UdpRecipeCatalog.GameFilterId)!;
        var udpPass = UdpRecipeCatalog.Find(UdpRecipeCatalog.PassId)!;

        var cfg = WinwsCommandLine.WriteIpSetLists(
            byRecipe:
            [
                ("tls-multisplit-sni", ["multisplit:pos=1,midsld"], ["5.188.125.0/24"], ["photon-network.txt"]),
            ],
            directory: dir,
            byUdpRecipe:
            [
                (gf, true, ["193.169.238.0/24", "5.45.187.0/24"], ["albion-network.txt"], false),
                (udpPass, false, ["43.229.64.0/22"], ["riot-network.txt"], false),
            ]);

        Assert.True(cfg.HasAny);
        Assert.Single(cfg.Profiles);
        Assert.Equal(3, cfg.UdpProfiles.Count); // gf-tcp + gf-udp + udp-pass
        Assert.Contains(cfg.UdpProfiles, p => p.IsGameFilterTcp && p.NeedsWideTcp);
        Assert.Contains(cfg.UdpProfiles, p => !p.IsGameFilterTcp && p.RecipeId == UdpRecipeCatalog.GameFilterId && p.NeedsWideUdp);
        Assert.Contains(cfg.UdpProfiles, p => p.IsPass && p.RecipeId == UdpRecipeCatalog.PassId);

        IpSetDesyncLists.Write(cfg, jsonPath);
        var loaded = IpSetDesyncLists.Read(jsonPath);

        Assert.Single(loaded.Profiles);
        Assert.Equal(3, loaded.UdpProfiles.Count);
        Assert.Contains("albion-network.txt", loaded.UdpProfiles.First(p => p.IsGameFilterTcp).SourceLists);
    }

    [Fact]
    public void Build_places_ipset_profiles_after_domain_sections_before_game_filter_and_overrides_matching_ipset_section()
    {
        var preset = new ZapretPreset
        {
            Name = "TestPreset",
            FilePath = "TestPreset.txt",
            GlobalArguments =
            [
                "--wf-tcp-out=80,443",
                "--wf-udp-out=443",
                "--lua-init=@lua/zapret-lib.lua",
                "--lua-init=@lua/zapret-antidpi.lua",
            ],
            Sections =
            [
                new ZapretSection
                {
                    Name = "YouTube TCP",
                    HostListPaths = ["lists/youtube.txt"],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["multidisorder:pos=1"],
                    RawArguments =
                    [
                        "--name=YouTube TCP",
                        "--filter-tcp=443",
                        "--hostlist=lists/youtube.txt",
                        "--lua-desync=multidisorder:pos=1",
                    ],
                },
                new ZapretSection
                {
                    Name = "discord.com (IP fallback)",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = ["lists/ipset-discord.txt"],
                    DesyncRecipes = ["syndata"],
                    RawArguments =
                    [
                        "--name=discord.com (IP fallback)",
                        "--filter-tcp=443",
                        "--ipset=lists/ipset-discord.txt",
                        "--lua-desync=syndata",
                    ],
                },
                new ZapretSection
                {
                    Name = "Discord voice (IP fallback)",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = ["lists/nz-discord-voice-net.txt"],
                    DesyncRecipes = ["fake:blob=stun_pat"],
                    RawArguments =
                    [
                        "--name=Discord voice (IP fallback)",
                        "--filter-udp=50000-51000",
                        "--ipset=lists/nz-discord-voice-net.txt",
                        "--lua-desync=fake:blob=stun_pat",
                    ],
                },
            ],
        };

        var dir = Path.Combine(_temp, "desync-ipsets");
        var gf = UdpRecipeCatalog.Find(UdpRecipeCatalog.GameFilterId)!;
        var udpPass = UdpRecipeCatalog.Find(UdpRecipeCatalog.PassId)!;

        var ipSetConfig = WinwsCommandLine.WriteIpSetLists(
            byRecipe:
            [
                ("tls-multisplit-sni", ["multisplit:pos=1,midsld"], ["162.159.128.0/24"], ["ipset-discord.txt"]),
            ],
            directory: dir,
            byUdpRecipe:
            [
                (gf, true, ["193.169.238.0/24"], ["albion-network.txt"], false),
                (udpPass, false, ["104.29.128.0/19"], ["discord-voice-net.txt"], false),
            ]);

        var built = WinwsCommandLine.Build(
            preset,
            gameFilter: true,
            capture: CaptureWidth.Sites,
            ipSetDesync: ipSetConfig).ToList();

        int idxUdpPass = built.FindIndex(a => a == "--name=NetZapret: адреса UDP не трогать");
        int idxIpSetGfUdp = built.FindIndex(a => a == "--name=NetZapret: адреса (Game Filter)");
        int idxYoutube = built.FindIndex(a => a == "--name=YouTube TCP");
        int idxIpSetTcp = built.FindIndex(a => a == "--name=NetZapret: адреса (tls-multisplit-sni)");
        int idxIpSetGfTcp = built.FindIndex(a => a == "--name=NetZapret: адреса (Game Filter TCP)");
        int idxGlobalGf = built.FindIndex(a => a == $"--name={GameFilter.TcpName}");

        Assert.True(idxUdpPass >= 0, "UDP pass shield should be emitted");
        Assert.True(idxIpSetGfUdp > idxUdpPass, "Gaming UDP (1024-65535) stands after UDP pass shield");
        Assert.True(idxYoutube > idxIpSetGfUdp, "Gaming UDP (1024-65535, no 443/TCP) stands before preset UDP sections (Discord UDP / Amazon UDP)");
        Assert.True(idxIpSetTcp > idxYoutube, "IpSet TCP profile must stand AFTER domain preset sections");
        Assert.True(idxIpSetGfTcp > idxYoutube, "IpSet Game Filter TCP must stand AFTER domain preset sections");
        Assert.True(idxGlobalGf > idxIpSetTcp && idxGlobalGf > idxIpSetGfTcp, "IpSet TCP profiles must stand BEFORE global GameFilter");

        // Одноимённые чисто-адресные секции пресета (ipset-discord.txt TCP и discord-voice-net.txt UDP) замещены.
        Assert.DoesNotContain("--name=discord.com (IP fallback)", built);
        Assert.DoesNotContain("--name=Discord voice (IP fallback)", built);

        // Порты перехвата расширены на 1024-65535 даже под CaptureWidth.Sites.
        Assert.Contains(built, a => a.StartsWith("--wf-udp-out=", StringComparison.Ordinal) && a.Contains("1024-65535", StringComparison.Ordinal));
        Assert.Contains(built, a => a.StartsWith("--wf-tcp-out=", StringComparison.Ordinal) && a.Contains("1024-65535", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_beats_broad_udp_and_tail_tcp_fallbacks_without_stealing_domain_or_ytfix_sections()
    {
        var preset = new ZapretPreset
        {
            Name = "V14Shape",
            FilePath = "V14Shape.txt",
            GlobalArguments =
            [
                "--wf-tcp-out=80,443",
                "--wf-udp-out=443",
                "--lua-init=@lua/zapret-lib.lua",
                "--lua-init=@lua/zapret-antidpi.lua",
            ],
            Sections =
            [
                new ZapretSection
                {
                    Name = "discord.com (QUIC по имени)",
                    HostListPaths = ["lists/discord.txt"],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["fake:blob=quic_google"],
                    RawArguments =
                    [
                        "--name=discord.com (QUIC по имени)",
                        "--filter-udp=443",
                        "--filter-l7=quic",
                        "--hostlist=lists/discord.txt",
                        "--lua-desync=fake:blob=quic_google",
                    ],
                },
                new ZapretSection
                {
                    Name = "Discord UDP (обычно не нужно)",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = ["lists/ipset-discord.txt"],
                    DesyncRecipes = ["udplen:increment=2:min=64"],
                    RawArguments =
                    [
                        "--name=Discord UDP (обычно не нужно)",
                        "--filter-udp=443-65535",
                        "--ipset=lists/ipset-discord.txt",
                        "--lua-desync=udplen:increment=2:min=64",
                    ],
                },
                new ZapretSection
                {
                    Name = "Amazon UDP",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = ["lists/ipset-amazon.txt"],
                    DesyncRecipes = ["fake:blob=quic_google"],
                    RawArguments =
                    [
                        "--name=Amazon UDP",
                        "--filter-udp=443-65535",
                        "--ipset=lists/ipset-amazon.txt",
                        "--lua-desync=fake:blob=quic_google",
                    ],
                },
                new ZapretSection
                {
                    Name = "Russia blacklist TCP 443",
                    HostListPaths = ["lists/russia-blacklist.txt"],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["multidisorder:pos=1"],
                    RawArguments =
                    [
                        "--name=Russia blacklist TCP 443",
                        "--filter-tcp=443",
                        "--hostlist=lists/russia-blacklist.txt",
                        "--lua-desync=multidisorder:pos=1",
                    ],
                },
                new ZapretSection
                {
                    Name = "Узлы видео Google: малое окно по надобности",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["nz_first2:syn:far=35:scale=1"],
                    RawArguments =
                    [
                        "--name=Узлы видео Google: малое окно по надобности",
                        "--filter-tcp=443",
                        "--ipset-ip=74.125.0.0/16,173.194.0.0/16",
                        "--lua-desync=nz_first2:syn:far=35:scale=1",
                    ],
                },
                new ZapretSection
                {
                    Name = "discord.com (IP fallback)",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = ["lists/ipset-discord.txt"],
                    DesyncRecipes = ["syndata:blob=tls_google"],
                    RawArguments =
                    [
                        "--name=discord.com (IP fallback)",
                        "--filter-tcp=80,443-65535",
                        "--ipset=lists/ipset-discord.txt",
                        "--lua-desync=syndata:blob=tls_google",
                    ],
                },
            ],
        };

        var dir = Path.Combine(_temp, "desync-ipsets-order");
        var udpFake = UdpRecipeCatalog.Find("game-udp-fake")!;
        var udpQuic = UdpRecipeCatalog.Find("udp-quic")!;

        var ipSetConfig = WinwsCommandLine.WriteIpSetLists(
            byRecipe: [("tls-multisplit-sni", ["multisplit:pos=1,midsld"], ["104.18.37.0/24"], ["ipset-twitter.txt"])],
            directory: dir,
            byUdpRecipe:
            [
                (udpFake, false, ["52.59.48.0/20", "35.217.16.0/20"], ["roblox-network.txt", "discord-voice-net.txt"], false),
                (udpQuic, false, ["64.233.161.0/24"], ["ipset-youtube.txt"], false),
            ]);

        var built = WinwsCommandLine.Build(preset, gameFilter: true, ipSetDesync: ipSetConfig).ToList();

        int idxGameUdp = built.FindIndex(a => a == "--name=NetZapret: адреса (Игровой UDP)");
        int idxDiscordQuicDom = built.FindIndex(a => a == "--name=discord.com (QUIC по имени)");
        int idxIpSetQuic = built.FindIndex(a => a == "--name=NetZapret: адреса (QUIC / HTTP3)");
        int idxDiscordUdp = built.FindIndex(a => a == "--name=Discord UDP (обычно не нужно)");
        int idxAmazonUdp = built.FindIndex(a => a == "--name=Amazon UDP");
        int idxBlacklist = built.FindIndex(a => a == "--name=Russia blacklist TCP 443");
        int idxYtFix = built.FindIndex(a => a == "--name=Узлы видео Google: малое окно по надобности");
        int idxIpSetTcp = built.FindIndex(a => a == "--name=NetZapret: адреса (tls-multisplit-sni)");
        int idxIpFallback = built.FindIndex(a => a == "--name=discord.com (IP fallback)");
        int idxGlobalGf = built.FindIndex(a => a == $"--name={GameFilter.TcpName}");

        // 1) Игровой UDP (1024-65535) — выше Discord UDP и Amazon UDP (решает Roblox 11/17 и Discord Voice 14/15).
        Assert.True(idxGameUdp >= 0 && idxGameUdp < idxDiscordUdp && idxGameUdp < idxAmazonUdp);
        // 2) QUIC по адресам (443) — после доменного QUIC, но выше Discord UDP / Amazon UDP.
        Assert.True(idxDiscordQuicDom < idxIpSetQuic && idxIpSetQuic < idxDiscordUdp);
        // 3) TCP по адресам — после всех доменных секций и YT FIX, но выше discord.com (IP fallback) и GameFilter.
        Assert.True(idxBlacklist < idxYtFix && idxYtFix < idxIpSetTcp && idxIpSetTcp < idxIpFallback && idxIpFallback < idxGlobalGf);
    }

    [Fact]
    public void Build_applies_ipset_profiles_even_when_preset_disables_conntrack()
    {
        var preset = new ZapretPreset
        {
            Name = "NoCtrack",
            FilePath = "NoCtrack.txt",
            GlobalArguments =
            [
                "--wf-tcp-out=80,443",
                "--wf-udp-out=443",
                "--ctrack-disable=1",
                "--lua-init=@lua/zapret-lib.lua",
                "--lua-init=@lua/zapret-antidpi.lua",
            ],
            Sections = [],
        };

        var dir = Path.Combine(_temp, "desync-ipsets-noct");
        var udpFake = UdpRecipeCatalog.Find("game-udp-fake")!;

        var ipSetConfig = WinwsCommandLine.WriteIpSetLists(
            byRecipe: [],
            directory: dir,
            byUdpRecipe: [(udpFake, false, ["193.169.238.0/24"], ["albion-network.txt"], false)]);

        var built = WinwsCommandLine.Build(preset, capture: CaptureWidth.Sites, ipSetDesync: ipSetConfig).ToList();

        Assert.Contains("--name=NetZapret: адреса (Игровой UDP)", built);
        Assert.Contains(built, a => a.StartsWith("--wf-udp-out=", StringComparison.Ordinal) && a.Contains("1024-65535", StringComparison.Ordinal));
    }

    [Fact]
    public void Doctor_and_RouteWhy_handle_ipset_desync_recipes()
    {
        var settings = new AppSettings
        {
            Mode = OperatingMode.DesyncOnly,
            Capture = CaptureWidth.Sites,
        };

        var presetWithRaw = new ZapretPreset
        {
            Name = "RawPreset",
            FilePath = "RawPreset.txt",
            GlobalArguments = ["--wf-raw=@filter.txt"],
            Sections = [],
        };

        var ruleSet = new RuleSet
        {
            DefaultMode = RoutingMode.Desync,
            Operating = OperatingMode.DesyncOnly,
            Rules =
            [
                new RoutingRule
                {
                    Match = MatchKind.IpSet,
                    Value = "config/lists/albion-network.txt",
                    Mode = RoutingMode.Desync,
                    Recipe = "tls-multisplit-sni",
                    UdpRecipe = "game-udp-fake",
                    Source = RuleSource.User,
                },
                new RoutingRule
                {
                    Match = MatchKind.IpSet,
                    Value = "config/lists/photon-network.txt",
                    Mode = RoutingMode.Desync,
                    UdpRecipe = "nonexistent-udp-id",
                    Source = RuleSource.User,
                },
            ],
        };

        var checks = Doctor.CheckProcessRules(settings, ruleSet, presetWithRaw);
        Assert.Contains(checks, c => c.Text.Contains("albion-network.txt", StringComparison.Ordinal) && c.Text.Contains("--wf-raw=", StringComparison.Ordinal));
        Assert.Contains(checks, c => c.Text.Contains("photon-network.txt", StringComparison.Ordinal) && c.Text.Contains("nonexistent-udp-id", StringComparison.Ordinal));
        Assert.Contains(checks, c => c.Text.Contains("albion-network.txt", StringComparison.Ordinal) && c.Text.Contains("Только сайты", StringComparison.Ordinal));

        // Предупреждения Doctor для ipset-discord.txt (TCP) и discord-voice-net.txt (UDP поверх автонастройки Discord).
        var discordRuleSet = new RuleSet
        {
            DefaultMode = RoutingMode.Desync,
            Rules =
            [
                new RoutingRule
                {
                    Match = MatchKind.IpSet,
                    Value = "config/lists/ipset-discord.txt",
                    Mode = RoutingMode.Desync,
                    Recipe = "tls-multisplit-sni",
                    Enabled = true,
                },
                new RoutingRule
                {
                    Match = MatchKind.IpSet,
                    Value = "config/lists/discord-voice-net.txt",
                    Mode = RoutingMode.Desync,
                    UdpRecipe = "game-udp-fake",
                    Enabled = true,
                },
            ],
        };
        var discordSettings = settings with
        {
            Capture = CaptureWidth.Preset,
            Discord = new DiscordTune
            {
                IpFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare,
                VoiceIpFallback = true,
            },
        };

        var discordChecks = Doctor.CheckProcessRules(discordSettings, discordRuleSet, activePreset: null);
        Assert.Contains(discordChecks, c => c.Text.Contains("ipset-discord.txt", StringComparison.Ordinal) && c.Text.Contains("162.159.128.0/17", StringComparison.Ordinal));
        Assert.Contains(discordChecks, c => c.Text.Contains("discord-voice-net.txt", StringComparison.Ordinal) && c.Text.Contains("автонастройки Discord", StringComparison.Ordinal));
    }

    [Fact]
    public void WinwsOptimizer_inlines_small_ipset_recipe_files_cleanly()
    {
        var preset = new ZapretPreset
        {
            Name = "OptPreset",
            FilePath = "OptPreset.txt",
            GlobalArguments =
            [
                "--wf-tcp-out=80,443",
                "--wf-udp-out=443",
                "--lua-init=@lua/zapret-lib.lua",
                "--lua-init=@lua/zapret-antidpi.lua",
            ],
            Sections = [],
        };

        var dir = Path.Combine(_temp, "desync-ipsets-opt");
        var udpFake = UdpRecipeCatalog.Find("game-udp-fake")!;

        var ipSetConfig = WinwsCommandLine.WriteIpSetLists(
            byRecipe: [("tls-multisplit-sni", ["multisplit:pos=1,midsld"], ["193.169.238.0/24"], ["albion-network.txt"])],
            directory: dir,
            byUdpRecipe: [(udpFake, false, ["193.169.238.0/24", "5.188.125.0/24"], ["albion-network.txt"], false)]);

        var built = WinwsCommandLine.Build(preset, capture: CaptureWidth.Sites, ipSetDesync: ipSetConfig).ToList();
        var summary = WinwsOptimizer.Apply(built, zapretRoot: _temp);

        Assert.True(summary.InlinedLists >= 2);
        Assert.Contains(built, a => a.StartsWith("--ipset-ip=", StringComparison.Ordinal) && a.Contains("193.169.238.0/24", StringComparison.Ordinal));
    }
}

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
        int idxYoutube = built.FindIndex(a => a == "--name=YouTube TCP");
        int idxIpSetTcp = built.FindIndex(a => a == "--name=NetZapret: адреса (tls-multisplit-sni)");
        int idxIpSetGfTcp = built.FindIndex(a => a == "--name=NetZapret: адреса (Game Filter TCP)");
        int idxIpSetGfUdp = built.FindIndex(a => a == "--name=NetZapret: адреса (Game Filter)");
        int idxGlobalGf = built.FindIndex(a => a == $"--name={GameFilter.TcpName}");

        Assert.True(idxUdpPass >= 0, "UDP pass shield should be emitted");
        Assert.True(idxYoutube > idxUdpPass, "UDP pass shield must stand before preset sections");
        Assert.True(idxIpSetTcp > idxYoutube, "IpSet TCP profile must stand AFTER domain preset sections");
        Assert.True(idxIpSetGfTcp > idxYoutube, "IpSet Game Filter TCP must stand AFTER domain preset sections");
        Assert.True(idxIpSetGfUdp > idxYoutube, "IpSet Game Filter UDP must stand AFTER domain preset sections");
        Assert.True(idxGlobalGf > idxIpSetGfUdp, "IpSet profiles must stand BEFORE global GameFilter");

        // Одноимённые чисто-адресные секции пресета (ipset-discord.txt TCP и discord-voice-net.txt UDP) замещены.
        Assert.DoesNotContain("--name=discord.com (IP fallback)", built);
        Assert.DoesNotContain("--name=Discord voice (IP fallback)", built);

        // Порты перехвата расширены на 1024-65535 даже под CaptureWidth.Sites.
        Assert.Contains(built, a => a.StartsWith("--wf-udp-out=", StringComparison.Ordinal) && a.Contains("1024-65535", StringComparison.Ordinal));
        Assert.Contains(built, a => a.StartsWith("--wf-tcp-out=", StringComparison.Ordinal) && a.Contains("1024-65535", StringComparison.Ordinal));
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

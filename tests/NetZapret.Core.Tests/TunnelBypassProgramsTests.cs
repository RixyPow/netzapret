using System.Net;
using System.Text.Json;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// «Программы мимо VPN»: исключение процесса целиком на уровне sing-box
/// (<c>process_name → direct</c>) поверх папок программ «Маршрутов».
/// </summary>
public sealed class TunnelBypassProgramsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"netzapret-progbypass-{Guid.NewGuid():N}");
    private readonly string _basePath;
    private readonly string _userPath;

    public TunnelBypassProgramsTests()
    {
        Directory.CreateDirectory(_directory);
        _basePath = Path.Combine(_directory, "rules.yaml");
        _userPath = Path.Combine(_directory, "rules.user.yaml");

        File.WriteAllText(_basePath, """
            mode: selective
            rules:
              - match: domain
                value: "*.rutracker.org"
                mode: proxy
            default:
              mode: desync
            """);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private static ConnectionEvent Connection(string program, string? hostname = null, string ip = "203.0.113.7") => new()
    {
        Timestamp = DateTimeOffset.UnixEpoch,
        Protocol = ProtocolKind.Tcp,
        ExecutablePath = $@"C:\Apps\{program}",
        RemoteAddress = IPAddress.Parse(ip),
        RemotePort = 443,
        Hostname = hostname,
    };

    private AppSettings Settings(OperatingMode mode, params string[] programs) => new()
    {
        RulesPath = _basePath,
        Mode = mode,
        TunnelBypassPrograms = [.. programs],
    };

    [Fact]
    public void TryAdd_normalizes_path_deduplicates_and_rejects_non_exe()
    {
        var settings = new AppSettings();

        var added = TunnelBypassPrograms.TryAdd(settings, @"  ""C:\Program Files\uTorrent\uTorrent.exe""  ", out var name, out bool dup);
        Assert.NotNull(added);
        Assert.Equal("uTorrent.exe", name);
        Assert.False(dup);
        Assert.Equal(["uTorrent.exe"], added!.TunnelBypassPrograms);

        var duplicate = TunnelBypassPrograms.TryAdd(added, "UTORRENT.EXE", out var dupName, out bool isDup);
        Assert.Null(duplicate);
        Assert.Equal("UTORRENT.EXE", dupName);
        Assert.True(isDup);

        if (OperatingSystem.IsWindows())
        {
            var invalid = TunnelBypassPrograms.TryAdd(added, "utorrent", out var badName, out bool badDup);
            Assert.Null(invalid);
            Assert.Null(badName);
            Assert.False(badDup);
        }
        else
        {
            // На Linux имена программ без .exe допустимы (например, qbittorrent),
            // но явные Windows-пути без .exe и пустые/служебные имена отклоняются.
            var linuxAdded = TunnelBypassPrograms.TryAdd(added, "/usr/bin/qbittorrent", out var linuxName, out bool linuxDup);
            Assert.NotNull(linuxAdded);
            Assert.Equal("qbittorrent", linuxName);
            Assert.False(linuxDup);

            var invalidWinPath = TunnelBypassPrograms.TryAdd(added, @"C:\Apps\utorrent", out var badName, out bool badDup);
            Assert.Null(invalidWinPath);
            Assert.Null(badName);
            Assert.False(badDup);
        }

        var removed = TunnelBypassPrograms.Remove(added, "utorrent.exe");
        Assert.Empty(removed.TunnelBypassPrograms);
    }

    [Fact]
    public void ProxyAll_routes_bypassed_program_direct_for_domains_and_raw_ips()
    {
        var engine = RuleSetLoader.LoadFor(Settings(OperatingMode.ProxyAll, "uTorrent.exe"), userPath: _userPath);

        var byIp = engine.Evaluate(Connection("uTorrent.exe", hostname: null, ip: "198.51.100.42"));
        var byHost = engine.Evaluate(Connection("uTorrent.exe", hostname: "rutracker.org"));
        var other = engine.Evaluate(Connection("chrome.exe", hostname: "rutracker.org"));

        Assert.Equal(RoutingMode.Direct, byIp.Mode);
        Assert.Equal(RuleSource.Setting, byIp.Rule?.Source);
        Assert.Equal(RoutingMode.Direct, byHost.Mode);
        Assert.Equal(RoutingMode.Proxy, other.Mode);
    }

    [Fact]
    public void Hybrid_routes_bypassed_program_direct_without_forcing_full_capture()
    {
        var engine = RuleSetLoader.LoadFor(Settings(OperatingMode.Selective, "uTorrent.exe"), userPath: _userPath);

        Assert.Equal(RoutingMode.Direct, engine.Evaluate(Connection("uTorrent.exe", hostname: "rutracker.org")).Mode);
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Connection("chrome.exe", hostname: "rutracker.org")).Mode);

        // Полный перехват в «Гибриде» запрещён: исключение процесса мимо VPN не должно его включать.
        Assert.False(engine.RuleSet.RoutesProgramIntoTunnel);
        Assert.False(ProgramCapture.ForcesFullCapture(engine.RuleSet, desyncRuns: true));
        Assert.False(ProgramCapture.ForcesFullCapture(engine.RuleSet, desyncRuns: false));
    }

    [Fact]
    public void ProxyStrict_ignores_bypassed_programs()
    {
        var engine = RuleSetLoader.LoadFor(Settings(OperatingMode.ProxyStrict, "uTorrent.exe"), userPath: _userPath);

        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Connection("uTorrent.exe", hostname: "example.com")).Mode);
    }

    [Fact]
    public void DesyncOnly_loads_process_bypass_rules_for_winws_applist()
    {
        var engine = RuleSetLoader.LoadFor(Settings(OperatingMode.DesyncOnly, "uTorrent.exe"), userPath: _userPath);

        Assert.Contains(engine.RuleSet.Rules, r =>
            r.Match == MatchKind.Process
            && r.Mode == RoutingMode.Direct
            && string.Equals(r.Value, "uTorrent.exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ProgramRouteLearner_does_not_learn_ips_for_program_in_tunnel_bypass()
    {
        var settingsPath = Path.Combine(_directory, "netzapret.json");
        var rulesPath = Path.Combine(_directory, "rules.user.yaml");

        new AppSettings
        {
            RulesPath = _basePath,
            Mode = OperatingMode.ProxyAll,
            TunnelBypassPrograms = ["uTorrent.exe"],
        }.Save(settingsPath);

        Assert.True(ProgramRoutes.Add("uTorrent.exe", settingsPath, rulesPath, _directory));

        var settings = AppSettings.Load(settingsPath);
        var engine = RuleSetLoader.LoadFor(settings, userPath: rulesPath);
        var learner = new ProgramRouteLearner(settingsPath, _directory);

        var conn = Connection("uTorrent.exe", hostname: null, ip: "198.51.100.77");
        var decision = engine.Evaluate(conn);

        Assert.Null(learner.Observe(conn, decision));
        Assert.Empty(ProgramRoutes.Entries(ProgramRoutes.AddressesPath("uTorrent.exe"), _directory));
    }

    [Theory]
    [InlineData(OperatingMode.ProxyAll, TunnelScope.Everything)]
    [InlineData(OperatingMode.Selective, TunnelScope.ProxyOnly)]
    public void Compiled_config_places_process_bypass_before_pinned_and_passes_sing_box_check(
        OperatingMode mode, TunnelScope scope)
    {
        var settings = Settings(mode, "uTorrent.exe", "qbittorrent.exe");
        var engine = RuleSetLoader.LoadFor(settings, userPath: _userPath);

        Assert.True(ProxyUriParser.TryParse("trojan://secret@t.example.com:443?sni=t.example.com#T", out var server, out _));

        var result = new SingBoxConfigCompiler().Compile(engine.RuleSet, [server!], new SingBoxOptions
        {
            Scope = scope,
            DnsServerAddresses = scope == TunnelScope.ProxyOnly ? ["8.8.8.8/32"] : [],
            PinnedProxyAddresses = ["203.0.114.7/32"],
            PinnedProxyNames = ["files.rutracker.org"],
        });

        using var doc = JsonDocument.Parse(result.Json);
        var rules = doc.RootElement.GetProperty("route").GetProperty("rules").EnumerateArray().ToArray();

        int bypassAt = Array.FindIndex(rules, r =>
            r.TryGetProperty("outbound", out var ob) && ob.GetString() == "direct"
            && r.TryGetProperty("process_path_regex", out var pn)
            && pn.EnumerateArray().Select(e => e.GetString()).SequenceEqual(
                [@"(?i)(^|[/\\])uTorrent\.exe$", @"(?i)(^|[/\\])qbittorrent\.exe$"]));

        int pinnedAt = Array.FindIndex(rules, r =>
            r.TryGetProperty("type", out var t) && t.GetString() == "logical");

        Assert.True(bypassAt >= 0, "Правило process_path_regex → direct не попало в sing-box конфиг.");
        Assert.True(pinnedAt >= 0, "Правило прибитого адреса не попало в конфиг.");
        Assert.True(bypassAt < pinnedAt, "Исключение программы должно стоять раньше PinnedProxyAddresses.");

        if (scope == TunnelScope.ProxyOnly)
            Assert.True(doc.RootElement.GetProperty("inbounds")[0].TryGetProperty("route_address", out _));

        var check = SingBoxCheck.Run(result.Json);
        Assert.True(check.Ok, check.Said);
    }

    [Fact]
    public void ProxyStrict_config_omits_process_bypass_rules()
    {
        var settings = Settings(OperatingMode.ProxyStrict, "uTorrent.exe");
        var engine = RuleSetLoader.LoadFor(settings, userPath: _userPath);

        Assert.True(ProxyUriParser.TryParse("trojan://secret@t.example.com:443?sni=t.example.com#T", out var server, out _));

        var result = new SingBoxConfigCompiler().Compile(engine.RuleSet, [server!], new SingBoxOptions());

        Assert.DoesNotContain("uTorrent.exe", result.Json);
    }

    [Fact]
    public void RouteWhy_explains_native_applist_desync_shield_in_hybrid_mode()
    {
        var settings = new AppSettings
        {
            RulesPath = _basePath,
            Mode = OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            TunnelBypassPrograms = ["uTorrent.exe"],
        };

        var lines = RouteWhy.Explain("uTorrent.exe", settings);

        Assert.Contains(lines, l => l.Contains("напрямую", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("--applist", StringComparison.Ordinal));
    }
}

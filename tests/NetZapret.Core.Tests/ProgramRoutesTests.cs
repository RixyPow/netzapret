using System.Net;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Маршрут программы — папка из двух своих списков, пополняемых наблюдением (13.10).
/// </summary>
public sealed class ProgramRoutesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"netzapret-programs-{Guid.NewGuid():N}");

    public ProgramRoutesTests() => Directory.CreateDirectory(Path.Combine(_root, "config"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string Settings => Path.Combine(_root, "config", "netzapret.json");

    private string Rules => Path.Combine(_root, "config", "rules.user.yaml");

    private string Full(string value) => Path.Combine(_root, value);

    private void Add(string program)
    {
        Assert.True(ProgramRoutes.Add(program, Settings, Rules, _root));
    }

    [Theory]
    [InlineData("Diablo IV.exe", "Diablo IV.exe")]
    [InlineData(@"C:\Games\R.E.P.O\REPO.exe", "REPO.exe")]
    [InlineData("\"game.EXE\"", "game.EXE")]
    [InlineData("notepad", null)]
    [InlineData(".exe", null)]
    [InlineData("", null)]
    public void ProgramIsItsFileName(string input, string? expected) =>
        Assert.Equal(expected, ProgramRoutes.Normalize(input, requireExeExtension: true));

    [Theory]
    [InlineData("/usr/bin/firefox", "firefox")]
    [InlineData("curl", "curl")]
    [InlineData("telegram-desktop", "telegram-desktop")]
    [InlineData("Discord.exe", "Discord.exe")]
    [InlineData(@"C:\Games\REPO.exe", "REPO.exe")]
    [InlineData(@"C:\ProgramData\GitHub\hosted-compute-agent", null)]
    [InlineData(".exe", null)]
    [InlineData("..", null)]
    [InlineData("#comment", null)]
    [InlineData("", null)]
    public void LinuxProcessNamesAreNormalizedWithoutExe(string input, string? expected) =>
        Assert.Equal(expected, ProgramRoutes.Normalize(input, requireExeExtension: false));

    [Fact]
    public void ANewProgramIsTwoEmptyListsSwitchedOffAtTheTop()
    {
        var rules = UserRulesFile.Load(Rules);
        rules.Set(MatchKind.Domain, "*.example.com", RoutingMode.Proxy);
        rules.Save();

        Add("Diablo IV.exe");

        Assert.Equal("config/lists/own/programs/diablo-iv.exe.domains.txt", ProgramRoutes.DomainsPath("Diablo IV.exe"));
        Assert.True(File.Exists(Full(ProgramRoutes.DomainsPath("Diablo IV.exe"))));
        Assert.True(File.Exists(Full(ProgramRoutes.AddressesPath("Diablo IV.exe"))));
        Assert.Empty(ProgramRoutes.Entries(ProgramRoutes.DomainsPath("Diablo IV.exe"), _root));

        var entries = UserRulesFile.Load(Rules).Entries;
        Assert.Equal(3, entries.Count);
        Assert.True(entries[0].Matches(ProgramRoutes.DomainsPath("Diablo IV.exe")));
        Assert.True(entries[1].Matches(ProgramRoutes.AddressesPath("Diablo IV.exe")));
        Assert.All(entries.Take(2), e => Assert.True(e.Off));
        Assert.All(entries.Take(2), e => Assert.Equal(MatchKind.HostList, e.Match));

        var route = Assert.Single(AppSettings.Load(Settings).ProgramRoutes);
        Assert.Equal("Diablo IV.exe", route.Program);
        Assert.True(route.AutoFill);
    }

    [Fact]
    public void TheSameProgramIsNotAddedTwice()
    {
        Add("game.exe");

        Assert.False(ProgramRoutes.Add("GAME.exe", Settings, Rules, _root));
        Assert.Single(AppSettings.Load(Settings).ProgramRoutes);
        Assert.Equal(2, UserRulesFile.Load(Rules).Entries.Count);
    }

    [Fact]
    public void RemovingTakesRulesListsAndTheEntry()
    {
        Add("game.exe");
        ProgramRoutes.Remove("game.exe", Settings, Rules, _root);

        Assert.Empty(UserRulesFile.Load(Rules).Entries);
        Assert.False(File.Exists(Full(ProgramRoutes.DomainsPath("game.exe"))));
        Assert.False(File.Exists(Full(ProgramRoutes.AddressesPath("game.exe"))));
        Assert.Empty(AppSettings.Load(Settings).ProgramRoutes);
    }

    [Fact]
    public void ProgramListsAreOwnButKnownApart()
    {
        Assert.True(OwnLists.IsOwn(ProgramRoutes.DomainsPath("game.exe")));
        Assert.True(ProgramRoutes.IsProgramList(ProgramRoutes.AddressesPath("game.exe")));
        Assert.False(ProgramRoutes.IsProgramList(OwnLists.PathFor("мои-сайты")));
    }

    private static ConnectionEvent Connection(string program, string address, string? host = null) => new()
    {
        Timestamp = DateTimeOffset.Now,
        Protocol = ProtocolKind.Udp,
        RemoteAddress = IPAddress.Parse(address),
        RemotePort = 5055,
        ExecutablePath = @"C:\Games\" + program,
        Hostname = host,
    };

    private ProgramRouteLearner Learner() => new(Settings, _root);

    [Fact]
    public void ANamedConnectionGoesToDomainsOnce()
    {
        Add("game.exe");
        var learner = Learner();

        var learned = learner.Observe(Connection("game.exe", "5.188.1.10", "EU.Game.Example."));

        Assert.NotNull(learned);
        Assert.True(learned.IsDomain);
        Assert.Equal("eu.game.example", learned.Value);
        Assert.Null(learner.Observe(Connection("game.exe", "5.188.1.11", "eu.game.example")));
        Assert.Null(learner.Observe(Connection("game.exe", "5.188.1.11", "cdn.eu.game.example")));

        Assert.Equal(["eu.game.example"], ProgramRoutes.Entries(ProgramRoutes.DomainsPath("game.exe"), _root));
        Assert.Empty(ProgramRoutes.Entries(ProgramRoutes.AddressesPath("game.exe"), _root));
    }

    [Fact]
    public void ABareAddressGoesToAddressesAsItsNetwork()
    {
        Add("game.exe");
        var learner = Learner();

        Assert.Equal("45.82.160.0/24", learner.Observe(Connection("game.exe", "45.82.160.17"))?.Value);
        Assert.Null(learner.Observe(Connection("game.exe", "45.82.160.200")));
        Assert.Equal("45.82.161.0/24", learner.Observe(Connection("game.exe", "45.82.161.5"))?.Value);

        Assert.Equal(["45.82.160.0/24", "45.82.161.0/24"], ProgramRoutes.Entries(ProgramRoutes.AddressesPath("game.exe"), _root));
    }

    [Theory]
    [InlineData("192.168.1.1")]
    [InlineData("239.255.255.250")]
    [InlineData("198.18.0.42")]
    [InlineData("127.0.0.1")]
    public void HomeMulticastAndFakeAddressesAreNotLearned(string address)
    {
        Add("game.exe");

        Assert.Null(Learner().Observe(Connection("game.exe", address)));
    }

    [Fact]
    public void AFakeAddressWithANameTeachesTheName()
    {
        Add("game.exe");

        Assert.Equal("api.game.example", Learner().Observe(Connection("game.exe", "198.18.0.42", "api.game.example"))?.Value);
    }

    [Fact]
    public void OtherProgramsAndSwitchedOffOnesAreLeftAlone()
    {
        Add("game.exe");
        Add("other.exe");
        ProgramRoutes.SetAutoFill("other.exe", false, Settings);
        var learner = Learner();

        Assert.Null(learner.Observe(Connection("chrome.exe", "8.8.8.8")));
        Assert.Null(learner.Observe(Connection("other.exe", "8.8.8.8")));
        Assert.Empty(ProgramRoutes.Entries(ProgramRoutes.AddressesPath("other.exe"), _root));
    }

    [Fact]
    public void HandWrittenLinesAreRespected()
    {
        Add("game.exe");
        File.AppendAllText(Full(ProgramRoutes.DomainsPath("game.exe")), "game.example\r\n");
        File.AppendAllText(Full(ProgramRoutes.AddressesPath("game.exe")), "45.82.0.0/16\r\n");
        var learner = Learner();

        Assert.Null(learner.Observe(Connection("game.exe", "1.1.1.1", "login.game.example")));
        Assert.Null(learner.Observe(Connection("game.exe", "45.82.160.17")));
    }

    [Theory]
    [InlineData("9.9.9.10", null)]
    [InlineData("149.112.112.10", null)]
    [InlineData("8.8.8.8", null)]
    [InlineData("1.1.1.1", null)]
    [InlineData("9.9.9.10", "dns10.quad9.net")]
    [InlineData("8.8.4.4", "dns.google")]
    [InlineData("1.1.1.1", "cloudflare-dns.com")]
    [InlineData("45.90.28.0", "profile123.dns.nextdns.io")]
    public void PublicDnsAndDohResolversAreNeverLearned(string address, string? host)
    {
        // Отчёт 20.12.2026: ChatGPT.exe выучил Quad9 (9.9.9.0/24, 149.112.112.0/24, dns10.quad9.net)
        // и завёл прямой DoH-апстрим движка в TUN/FakeIP.
        Add("chatgpt.exe");
        var learner = Learner();

        Assert.Null(learner.Observe(Connection("chatgpt.exe", address, host) with { Protocol = ProtocolKind.Tcp, RemotePort = 443 }));
        Assert.Empty(ProgramRoutes.Entries(ProgramRoutes.AddressesPath("chatgpt.exe"), _root));
        Assert.Empty(ProgramRoutes.Entries(ProgramRoutes.DomainsPath("chatgpt.exe"), _root));
    }

    [Theory]
    [InlineData(53)]
    [InlineData(853)]
    public void StandardDnsAndDotPortsAreNeverLearned(ushort port)
    {
        Add("chatgpt.exe");
        var learner = Learner();

        Assert.Null(learner.Observe(Connection("chatgpt.exe", "45.82.160.17") with { RemotePort = port }));
        Assert.Null(learner.Observe(Connection("chatgpt.exe", "45.82.160.17", "resolver.corp.example") with { RemotePort = port }));
        Assert.Empty(ProgramRoutes.Entries(ProgramRoutes.AddressesPath("chatgpt.exe"), _root));
        Assert.Empty(ProgramRoutes.Entries(ProgramRoutes.DomainsPath("chatgpt.exe"), _root));
    }

    [Fact]
    public void ConfiguredAndCustomDnsResolversAndTheirSubnetsAreNeverLearned()
    {
        Add("chatgpt.exe");
        var settings = AppSettings.Load(Settings) with
        {
            DnsServer = "198.51.100.53",
            DnsProfiles =
            [
                new DnsProfile
                {
                    Id = "corp",
                    Name = "Corp",
                    Server = "203.0.113.53",
                    ServerName = "doh.corp.example",
                },
            ],
        };
        settings.Save(Settings);

        File.WriteAllText(
            Path.Combine(_root, "config", "dns.user.json"),
            """[{"Name":"MyDns","Address":"192.0.2.53","DohName":"https://custom-dns.example/dns-query"}]""");

        var learner = Learner();

        // /24-сеть каждого настроенного DNS-резолвера защищена, даже если обращение к соседнему IP в той же /24.
        Assert.Null(learner.Observe(Connection("chatgpt.exe", "198.51.100.99") with { RemotePort = 443 }));
        Assert.Null(learner.Observe(Connection("chatgpt.exe", "203.0.113.10") with { RemotePort = 443 }));
        Assert.Null(learner.Observe(Connection("chatgpt.exe", "192.0.2.10") with { RemotePort = 443 }));
        Assert.Null(learner.Observe(Connection("chatgpt.exe", "45.82.160.17", "doh.corp.example") with { RemotePort = 443 }));
        Assert.Null(learner.Observe(Connection("chatgpt.exe", "45.82.160.17", "custom-dns.example") with { RemotePort = 443 }));

        // Обычный внешний сервер самой программы при этом учится нормально.
        Assert.Equal("45.82.160.0/24", learner.Observe(Connection("chatgpt.exe", "45.82.160.17") with { RemotePort = 443 })?.Value);
    }

    [Fact]
    public void ProcessDesyncWithExtraDirectMergesTransportModAppsWithoutClobberingUserList()
    {
        var userDirect = Path.Combine(_root, "direct-user.txt");
        var effectiveDirect = Path.Combine(_root, "direct-effective.txt");
        File.WriteAllLines(userDirect, ["game.exe"]);

        // 1. При пустом пользовательском списке создаётся direct-effective.txt с molt.exe.
        var fromEmpty = NetZapret.Zapret.ProcessDesyncLists.WithExtraDirect(
            new NetZapret.Zapret.ProcessDesyncConfig(),
            ["molt.exe", "MOLT.EXE"],
            effectiveDirect);

        Assert.True(fromEmpty.HasDirect);
        Assert.Equal(Path.GetFullPath(effectiveDirect), fromEmpty.DirectAppListPath);
        Assert.Equal(["molt.exe"], File.ReadAllLines(effectiveDirect));

        // 2. При существующем пользовательском списке объединяет оба, не меняя исходный файл.
        var fromExisting = NetZapret.Zapret.ProcessDesyncLists.WithExtraDirect(
            new NetZapret.Zapret.ProcessDesyncConfig { DirectAppListPath = userDirect },
            ["molt.exe"],
            effectiveDirect);

        Assert.Equal(["game.exe", "molt.exe"], File.ReadAllLines(fromExisting.DirectAppListPath!));
        Assert.Equal(["game.exe"], File.ReadAllLines(userDirect));

        // 3. WinwsCommandLine.Build ставит --applist=nz_app_direct и профиль щита «программы напрямую».
        var presetPath = Path.Combine(_root, "test-preset.txt");
        File.WriteAllLines(presetPath, ["--wf-tcp-out=80,443", "--new", "--name=sec", "--filter-tcp=443", "--lua-desync=multisplit"]);
        var preset = new NetZapret.Zapret.PresetReader().Load(presetPath);
        var args = NetZapret.Zapret.WinwsCommandLine.Build(preset, processDesync: fromEmpty);
        Assert.Contains(args, a => a.StartsWith("--applist=nz_app_direct:@", StringComparison.Ordinal));
        Assert.Contains("--filter-applist=nz_app_direct", args);
    }
}

using System.Runtime.Versioning;
using NetZapret.Linux;
using Xunit;

namespace NetZapret.Portable.Tests;

public sealed class ManagedProfileTests
{
    [Fact]
    public async Task DesyncProfileUsesInstalledEngineAndOnlyItsManagedHostList()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new Fixture();
        await fixture.PrepareAsync("""
            {"linuxProfileVersion":1,"outputInterface":"eth0","desyncDomains":["Example.test","example.test.","^www.example.test"]}
            """);

        var plan = ServicePlan.Read(Path.Combine(fixture.Output, "service.json"));
        Assert.Null(plan.Tunnel);
        var capture = Assert.IsType<CapturePlan>(plan.Capture);
        Assert.Equal("/usr/libexec/netzapret/nfqws2", capture.Executable);
        Assert.Equal("eth0", capture.OutputInterface);
        Assert.Equal([443], capture.TcpPorts.Select(port => (int)port));
        Assert.Contains("--hostlist=/etc/netzapret/desync.hosts", capture.Arguments);
        Assert.Equal(["example.test", "^www.example.test"], File.ReadAllLines(Path.Combine(fixture.Output, "desync.hosts")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(fixture.Output, "service.json")));
    }

    [Fact]
    public async Task RawTunnelConfigStillUsesTheTrustedSingBoxPath()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new Fixture();
        fixture.UseStubSingBox();
        await fixture.PrepareAsync("""
            {"inbounds":[{"type":"tun","interface_name":"netzapret0","auto_route":true,
            "iproute2_table_index":4122,"iproute2_rule_index":14122,"address":["172.19.0.1/30"]}]}
            """);

        var plan = ServicePlan.Read(Path.Combine(fixture.Output, "service.json"));
        Assert.Null(plan.Capture);
        var tunnel = Assert.IsType<TunnelPlan>(plan.Tunnel);
        Assert.Equal("/usr/libexec/netzapret/sing-box", tunnel.Executable);
        Assert.Equal("/etc/netzapret/sing-box.json", tunnel.ConfigFile);
    }

    [Fact]
    public async Task ManagedTunnelKeepsAnExplicitSystemDnsChoice()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new Fixture();
        fixture.UseStubSingBox();
        var config = """
            {"inbounds":[{"type":"tun","interface_name":"netzapret0","auto_route":true,
            "iproute2_table_index":4122,"iproute2_rule_index":14122,"address":["172.19.0.1/30"],"dns_address":["172.19.0.2"]}]}
            """;
        var settings = System.Text.Json.JsonSerializer.Serialize(new
        {
            linuxProfileVersion = 1,
            singBox = config,
            manageSystemDns = true,
        });
        await fixture.PrepareAsync(settings);

        Assert.True(ServicePlan.Read(Path.Combine(fixture.Output, "service.json")).ManageSystemDns);
    }

    [Theory]
    [InlineData("""{"linuxProfileVersion":2,"outputInterface":"eth0","desyncDomains":["example.test"]}""")]
    [InlineData("""{"linuxProfileVersion":1}""")]
    [InlineData("""{"linuxProfileVersion":1,"outputInterface":"eth0","desyncDomains":["example.test\n*"]}""")]
    [InlineData("""{"linuxProfileVersion":1,"outputInterface":"eth0","desyncDomains":["localhost"],"executable":"/tmp/not-allowed"}""")]
    [InlineData("""{"linuxProfileVersion":1,"outputInterface":"lo","desyncDomains":["example.test"]}""")]
    [InlineData("""{"linuxProfileVersion":1,"outputInterface":"eth0","desyncDomains":["example.test"],"manageSystemDns":true}""")]
    public async Task InvalidProfileLeavesOutputDirectoryEmpty(string profile)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new Fixture();
        var preparation = fixture.PrepareAsync(profile);
        await Assert.ThrowsAnyAsync<Exception>(() => preparation);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Output));
    }

    [Theory]
    [InlineData("""{"log":{"output":"/tmp/example.log"}}""")]
    [InlineData("""{"experimental":{"clash_api":{"external_controller":"127.0.0.1:9090"}}}""")]
    [InlineData("""{"route":{"rule_set":[{"type":"local","tag":"test","path":"example.json"}]}}""")]
    [InlineData("""{"outbounds":[{"type":"vless","tls":{"enabled":true,"insecure":true}}]}""")]
    public async Task UnmanagedFeaturesAreRejectedBeforeEngineValidation(string additions)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new Fixture();
        var config = System.Text.Json.Nodes.JsonNode.Parse(additions)!.AsObject();
        config["inbounds"] = System.Text.Json.Nodes.JsonNode.Parse("""
            [{"type":"tun","interface_name":"netzapret0","auto_route":true,"iproute2_table_index":4122,
              "iproute2_rule_index":14122,"address":["172.19.0.1/30"]}]
            """);
        var preparation = fixture.PrepareAsync(config.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => preparation);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Output));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("nz-managed-profile-");

        public string Output => Path.Combine(_directory.FullName, "output");

        [SupportedOSPlatform("linux")]
        public Task PrepareAsync(string contents)
        {
            var file = Path.Combine(_directory.FullName, "profile.json");
            File.WriteAllText(file, contents);
            Directory.CreateDirectory(Output, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return ManagedProfilePreparation.PrepareAsync(file, "/usr/libexec/netzapret", "/etc/netzapret",
                Output, _directory.FullName, CancellationToken.None);
        }

        [SupportedOSPlatform("linux")]
        internal void UseStubSingBox()
        {
            var executable = Path.Combine(_directory.FullName, "sing-box");
            File.WriteAllText(executable, "#!/bin/sh\n[ \"$1\" = check ] && [ \"$2\" = -c ] && [ -f \"$3\" ]\n");
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}

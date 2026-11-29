using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NetZapret.Core.Rules;
using NetZapret.Core.Tests;
using NetZapret.Desktop;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class ProfileCompilerTests
{
    private const string VpnMode = "mode: vpn\nrules: []\n";
    private const string Key = "socks5://user:synthetic-password@vpn.example.test:1080#test";

    [Fact]
    public async Task SingleKeyProducesAuthenticatedLinuxTunWithDirectException()
    {
        var profile = await ProfileCompiler.CompileLinuxAsync("""
            mode: vpn
            rules:
              - match: domain
                value: direct.example.test
                mode: direct
            """, Key, TestContext.Current.CancellationToken);

        Assert.Equal(1, profile.ServerCount);
        Assert.Equal(0, profile.SkippedCount);

        using var json = JsonDocument.Parse(profile.Json);
        var tun = Assert.Single(json.RootElement.GetProperty("inbounds").EnumerateArray());
        Assert.Equal("system", tun.GetProperty("stack").GetString());
        Assert.Equal("netzapret0", tun.GetProperty("interface_name").GetString());
        Assert.True(tun.GetProperty("auto_route").GetBoolean());
        Assert.Equal(4122, tun.GetProperty("iproute2_table_index").GetInt32());
        Assert.Equal(14122, tun.GetProperty("iproute2_rule_index").GetInt32());

        var route = json.RootElement.GetProperty("route");
        Assert.NotEqual("direct", route.GetProperty("final").GetString());
        Assert.Contains(route.GetProperty("rules").EnumerateArray(),
            rule => rule.TryGetProperty("outbound", out var outbound) && outbound.GetString() == "direct"
                && rule.GetRawText().Contains("direct.example.test", StringComparison.Ordinal));
        var api = json.RootElement.GetProperty("experimental").GetProperty("clash_api");
        Assert.StartsWith("127.0.0.1:", api.GetProperty("external_controller").GetString());
        Assert.False(string.IsNullOrWhiteSpace(api.GetProperty("secret").GetString()));
    }

    [Fact]
    public async Task MoreSpecificProxyRuleCanPrecedeABroaderDirectRule()
    {
        var compiled = await ProfileCompiler.CompileLinuxAsync("""
            mode: vpn
            rules:
              - {match: ip, value: 198.51.100.5/32, mode: proxy}
              - {match: ip, value: 198.51.100.0/24, mode: direct}
            """, Key, TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(compiled.Json);
        var selected = document.RootElement.GetProperty("route").GetProperty("rules").EnumerateArray()
            .Where(rule => rule.TryGetProperty("ip_cidr", out var cidr)
                && cidr.EnumerateArray().Any(item => item.GetString() is "198.51.100.5/32" or "198.51.100.0/24"))
            .Select(rule => rule.GetProperty("outbound").GetString());

        Assert.Equal(["auto", "direct"], selected);
    }

    [Fact]
    public async Task ExportedLinuxConfigurationIsAcceptedBySingBox()
    {
        if (!SingBoxCheck.Available)
            return;

        var compiled = await ProfileCompiler.CompileLinuxAsync(VpnMode, Key, TestContext.Current.CancellationToken);
        var (accepted, diagnostic) = SingBoxCheck.Run(compiled.Json);
        Assert.True(accepted, diagnostic);
    }

    [Fact]
    public async Task Base64SubscriptionAndStrictModeProduceAnEndpoint()
    {
        var subscription = Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + "\n"));

        var profile = await ProfileCompiler.CompileLinuxAsync("mode: vpn_only", subscription, TestContext.Current.CancellationToken);

        Assert.Equal(1, profile.ServerCount);
        Assert.Contains("vpn.example.test", profile.Json);
    }

    [Fact]
    public async Task HttpSubscriptionIsDownloadedAndCompiled()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serve = RespondAsync();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var profile = await ProfileCompiler.CompileLinuxAsync(VpnMode,
                $"http://127.0.0.1:{port}/subscription", deadline.Token);

            Assert.Equal(1, profile.ServerCount);
            Assert.Contains("vpn.example.test", profile.Json);
        }
        finally
        {
            deadline.Cancel();
            await serve;
        }

        async Task RespondAsync()
        {
            using var connection = await listener.AcceptTcpClientAsync(deadline.Token);
            await using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }

            var response = $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {Key.Length}\r\nConnection: close\r\n\r\n{Key}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), deadline.Token);
        }
    }

    [Theory]
    [InlineData("mode: selective")]
    [InlineData("mode: vpn\nrules: [{match: process, value: demo.exe, mode: direct}]")]
    [InlineData("mode: vpn\nrules: [{match: hostlist, value: lists/local.txt, mode: direct}]")]
    [InlineData("mode: vpn\nrules: [{match: domain, value: local.example, mode: desync}]")]
    [InlineData("mode: vpn\nrules: [{match: domain, value: local.example, mode: direct, pin: old}]")]
    [InlineData("mode: vpn\ncapture: [192.0.2.0/24]")]
    [InlineData("mode: vpn_only\nrules: [{match: domain, value: local.example, mode: direct}]")]
    [InlineData("mode: vpn\ndefault: {mode: direct}")]
    public async Task ExportRejectsUnsupportedRoutingInsteadOfDroppingIt(string rules)
    {
        await Assert.ThrowsAsync<RuleConfigurationException>(() =>
            ProfileCompiler.CompileLinuxAsync(rules, Key, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("mode: vpn\nrulse: []")]
    [InlineData("mode: vpn\nmode: selective")]
    [InlineData("mode: vpn\nrules: [null]")]
    [InlineData("mode: vpn\ncapture: [null]")]
    [InlineData("mode: vpn\ncapture: [\"\"]")]
    public void ProfileValidationRejectsAmbiguousYamlButKeepsLegacyUnknownFieldBehavior(string rules)
    {
        Assert.Throws<RuleConfigurationException>(() => ProfileCompiler.ValidateRules(rules));
        Assert.Empty(RuleSetLoader.Load("mode: vpn\nrulse: []").RuleSet.Rules);
    }

    [Fact]
    public void ValidationCountsOnlyEnabledRules()
    {
        var count = ProfileCompiler.ValidateRules("""
            mode: vpn
            rules:
              - {match: domain, value: enabled.example, mode: direct}
              - {match: domain, value: disabled.example, mode: direct, enabled: false}
              - {match: domain, value: muted.example, mode: off}
            """);

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task InvalidSecretsAreNotEchoed()
    {
        const string secret = "fake-credential-not-for-the-ui";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProfileCompiler.CompileLinuxAsync(VpnMode, $"vless://{secret}@127.0.0.1:not-a-port", TestContext.Current.CancellationToken));

        Assert.DoesNotContain(secret, error.ToString());
    }
}

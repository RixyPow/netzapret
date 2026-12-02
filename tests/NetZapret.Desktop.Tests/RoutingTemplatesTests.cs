using System.Text.Json;
using NetZapret.Core.Rules;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class RoutingTemplatesTests
{
    [Fact]
    public void SuggestedTemplatePreservesManualRulesAndRouteUpdatesAreUnique()
    {
        var model = new ProfileEditorViewModel();
        model.AddRoute(MatchKind.Domain, "example.test", RoutingMode.Proxy);
        model.AddRoute(MatchKind.Domain, "example.test", RoutingMode.Direct);
        model.UseRoutingTemplate(RoutingTemplates.Selections.Single(item => item.Id == "hybrid"));

        var rules = RuleSetLoader.Load(model.RulesYaml, strict: true).RuleSet;
        Assert.Equal(RoutingMode.Direct, Assert.Single(rules.Rules, rule => rule.Value == "example.test").Mode);
        Assert.Contains(rules.Rules, rule => rule.Mode == RoutingMode.Desync);
        Assert.Contains(rules.Rules, rule => rule.Mode == RoutingMode.Proxy);
    }

    [Theory]
    [InlineData("vpn", true, false)]
    [InlineData("selected", true, false)]
    [InlineData("zapret", false, true)]
    [InlineData("hybrid", true, true)]
    public async Task EachTemplateProducesTheExpectedLinuxEngines(string id, bool vpn, bool zapret)
    {
        var template = RoutingTemplates.Selections.Single(item => item.Id == id);
        var profile = await ProfileCompiler.CompileManagedLinuxAsync(RoutingTemplates.Apply("", template),
            "socks5://127.0.0.1:1080", new LinuxProfileOptions(template.Mode, OutputInterface: "eth0",
                ManageSystemDns: id == "hybrid"), TestContext.Current.CancellationToken);

        Assert.Equal(vpn, profile.SingBox is not null);
        Assert.Equal(zapret, profile.DesyncDomains.Length > 0);
    }

    [Fact]
    public async Task LinuxProgramCanSelectVpnWithDirectFallback()
    {
        var profile = await ProfileCompiler.CompileManagedLinuxAsync("""
            mode: selective
            default: { mode: direct }
            rules: [{ match: process, value: curl, mode: proxy }]
            """, "socks5://127.0.0.1:1080", new LinuxProfileOptions(), TestContext.Current.CancellationToken);
        using var config = JsonDocument.Parse(profile.SingBox!);
        Assert.Equal("direct", config.RootElement.GetProperty("route").GetProperty("final").GetString());
        Assert.False(config.RootElement.GetProperty("inbounds")[0].TryGetProperty("route_address", out _));
        Assert.Contains("\"process_name\"", profile.SingBox);
    }

    [Fact]
    public async Task LinuxProgramCanSelectZapretWithoutAVpnKey()
    {
        var profile = await ProfileCompiler.CompileManagedLinuxAsync("""
            mode: desync
            default: { mode: direct }
            rules: [{ match: process, value: curl, mode: desync }]
            """, "", new LinuxProfileOptions(ProfileCompiler.DesyncMode, OutputInterface: "eth0"),
            TestContext.Current.CancellationToken);
        Assert.Empty(profile.DesyncDomains);
        Assert.True(profile.DesyncByProcess);
        Assert.Contains("\"netzapret-desync-app\"", profile.SingBox);
    }
}

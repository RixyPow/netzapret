using System.Text;
using NetZapret.Core.Rules;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class DesktopWindowsRoutesTests
{
    [Fact]
    public void Request_MergesOnlyNamedDomainsAndPreservesLegacySettings()
    {
        var request = DesktopWindowsRoutes.Encode("""
            mode: proxy
            rules:
              - match: domain
                value: "*.EXAMPLE.com"
                mode: desync
              - match: domain
                value: direct.example
                mode: direct
            """);

        var merged = DesktopWindowsRoutes.Merge("""
            capture: ["192.0.2.0/24"]
            rules:
              - match: domain
                value: "*.example.com"
                mode: proxy
                server: work
              - match: ip
                value: "203.0.113.1"
                mode: off
            """, DesktopWindowsRoutes.Decode(request), "multidisorder");
        var engine = RuleSetLoader.Load(merged, strict: true);

        var desync = Assert.Single(engine.RuleSet.Rules, rule => rule.Mode == RoutingMode.Desync);
        Assert.Equal("*.example.com", desync.Value);
        Assert.Equal("multidisorder", desync.Recipe);
        Assert.Null(desync.Server);
        Assert.Contains("192.0.2.0/24", engine.RuleSet.CaptureEntries);
        Assert.Contains("203.0.113.1", merged);
        Assert.Contains("mode: off", merged);
        Assert.Contains(engine.RuleSet.Rules, rule => rule.Value == "direct.example" && rule.Mode == RoutingMode.Direct);
    }

    [Fact]
    public void Request_RejectsProcessDestinations()
    {
        Assert.Throws<RuleConfigurationException>(() => DesktopWindowsRoutes.Encode("""
            rules:
              - match: process
                value: example.exe
                mode: proxy
            """));
    }

    [Fact]
    public void Request_RejectsMissingMode()
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("""[{"Value":"example.com"}]"""));

        Assert.Throws<RuleConfigurationException>(() => DesktopWindowsRoutes.Decode(payload));
    }

    [Fact]
    public void Merge_PreservesAnExistingZapretRecipeWhenReapplyingTheSameMode()
    {
        var merged = DesktopWindowsRoutes.Merge("""
            rules:
              - match: domain
                value: "*.example.com"
                mode: zapret
                recipe: custom-preset
                enabled: false
            """, [new("*.example.com", RoutingMode.Desync)], "multidisorder");

        var rule = Assert.Single(RuleSetLoader.Load(merged, strict: true).RuleSet.Rules);
        Assert.Equal("custom-preset", rule.Recipe);
        Assert.True(rule.Enabled);
    }
}

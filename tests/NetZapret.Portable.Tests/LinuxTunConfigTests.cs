using System.Text.Json;
using NetZapret.Core.Rules;
using NetZapret.Core.Tests;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Portable.Tests;

public sealed class LinuxTunConfigTests
{
    [Fact]
    public void LinuxTunUsesSelectedPolicyRoutingAndLeavesDesyncNetworksOutside()
    {
        using var json = Compile(new SingBoxOptions
        {
            LinuxTun = new LinuxTunRouting(TableIndex: 4122, RuleIndex: 14122),
            DesyncAddresses = ["192.0.2.0/24", "2001:db8:1::/64"],
        });

        var tun = Inbound(json);

        Assert.Equal("system", tun.GetProperty("stack").GetString());
        Assert.Equal(4122, tun.GetProperty("iproute2_table_index").GetInt32());
        Assert.Equal(14122, tun.GetProperty("iproute2_rule_index").GetInt32());
        Assert.False(tun.TryGetProperty("auto_redirect", out _));
        Assert.Equal(["192.0.2.0/24", "2001:db8:1::/64"],
            tun.GetProperty("route_exclude_address").EnumerateArray().Select(address => address.GetString()));
    }

    [Fact]
    public void DefaultTunKeepsTheWindowsConfiguration()
    {
        using var json = Compile(new SingBoxOptions());

        var tun = Inbound(json);

        Assert.Equal("gvisor", tun.GetProperty("stack").GetString());
        Assert.False(tun.TryGetProperty("iproute2_table_index", out _));
        Assert.False(tun.TryGetProperty("iproute2_rule_index", out _));
    }

    [Fact]
    public void LinuxConfigurationPassesEngineCheckWhenInstalled()
    {
        if (!SingBoxCheck.Available)
            return;

        using var json = Compile(new SingBoxOptions { LinuxTun = new LinuxTunRouting(4122, 14122) });
        var (accepted, output) = SingBoxCheck.Run(json.RootElement.GetRawText());

        Assert.True(accepted, output);
    }

    private static JsonDocument Compile(SingBoxOptions options)
    {
        var rules = RuleSetLoader.Load("default: { mode: direct }").RuleSet;
        return JsonDocument.Parse(new SingBoxConfigCompiler().Compile(rules, [], options).Json);
    }

    private static JsonElement Inbound(JsonDocument json) => json.RootElement.GetProperty("inbounds")
        .EnumerateArray().Single(inbound => inbound.GetProperty("type").GetString() == "tun");
}

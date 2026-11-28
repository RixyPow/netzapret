using NetZapret.Linux;
using Xunit;

namespace NetZapret.Portable.Tests;

public sealed class LinuxServicePlanTests
{
    [Fact]
    public void CaptureBatchesBothIpFamiliesButOnlyConfiguredPortsAndInterface()
    {
        var plan = new CapturePlan
        {
            Executable = "/usr/bin/nfqws2",
            OutputInterface = "enp0s3",
            Queue = 220,
            Destinations = ["192.0.2.1", "2001:db8:2::/64"],
            TcpPorts = [443],
            UdpPorts = [443, 8443],
        };

        var batch = plan.BuildBatch(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));

        Assert.Contains("create table inet netzapret_capture", batch);
        Assert.Contains("netzapret-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", batch);
        Assert.Contains("oifname \"enp0s3\" meta iif 0 meta mark & 0x40000000 == 0 ip daddr { 192.0.2.1 } tcp dport { 443 }", batch);
        Assert.Contains("ip6 daddr { 2001:db8:2::/64 } udp dport { 443, 8443 }", batch);
        Assert.Contains("queue num 220 bypass", batch);
    }

    [Theory]
    [InlineData("--daemon")]
    [InlineData("--qnum=999")]
    [InlineData("--fwmark=0x1000")]
    [InlineData("--pidfile=/tmp/nfq")]
    [InlineData("--intercept=0")]
    [InlineData("--qnu=999")]
    [InlineData("--daem")]
    [InlineData("--fuzz=1")]
    [InlineData("@extra.args")]
    public void CaptureArgumentsCannotChangeServiceOwnership(string argument)
    {
        var plan = new CapturePlan
        {
            Executable = "/usr/bin/nfqws2",
            OutputInterface = "enp0s3",
            Queue = 220,
            Destinations = ["192.0.2.1"],
            TcpPorts = [443],
            Arguments = [argument],
        };

        Assert.Throws<ArgumentException>(() => plan.BuildBatch(Guid.NewGuid()));
    }

    [Fact]
    public void TunnelReadsReservedRoutingFromEngineConfig()
    {
        var location = Path.GetTempFileName();
        try
        {
            File.WriteAllText(location, """
                {"inbounds":[{"type":"tun","interface_name":"netzapret0",
                "auto_route":true,"iproute2_table_index":4122,"iproute2_rule_index":14122,
                "address":["172.19.0.1/30","fdfe:dcba:9876::1/126"]}]}
                """);

            var owned = new TunnelPlan { Executable = "/usr/bin/sing-box", ConfigFile = location }.ReadRouting();

            Assert.Equal("netzapret0", owned.Interface);
            Assert.Equal(4122, owned.TableIndex);
            Assert.Equal(14122, owned.RuleIndex);
            Assert.True(owned.Ipv6);
        }
        finally
        {
            File.Delete(location);
        }
    }
}

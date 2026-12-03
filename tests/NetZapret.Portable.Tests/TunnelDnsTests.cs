using NetZapret.Linux;
using Xunit;

namespace NetZapret.Portable.Tests;

public sealed class TunnelDnsTests
{
    [Fact]
    public async Task ConfiguresOnlyTheInterfaceIndexOfTheOwnedTun()
    {
        var commands = new List<string>();
        await TunnelDns.ConfigureAsync(23, (arguments, _) =>
        {
            commands.Add(string.Join(' ', arguments));
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(["dns 23 172.19.0.2", "domain 23 ~.", "default-route 23 yes"], commands);
    }

    [Theory]
    [InlineData("Global:\nLink 13 (other-vpn): ~.", true)]
    [InlineData("Global:\nLink 3 (eth0): ~example.test", true)]
    [InlineData("Global:\nLink 3 (eth0):", false)]
    public void RefusesToCompeteForDnsRouting(string domains, bool conflicts)
    {
        if (conflicts)
            Assert.Throws<NetZapret.Core.LinuxDnsConflictException>(() => TunnelDns.EnsureExclusiveRouting(domains));
        else
            TunnelDns.EnsureExclusiveRouting(domains);
    }

    [Theory]
    [InlineData("172.19.0.2", true)]
    [InlineData("8.8.8.8", false)]
    public void RejectsAResolverOutsideTheManagedTun(string resolver, bool expected)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, $$"""
                {"inbounds":[{"type":"tun","address":["172.19.0.1/30"],"dns_address":["{{resolver}}"]}]}
                """);

            if (expected)
                TunnelDns.CheckProfile(file);
            else
                Assert.Throws<InvalidDataException>(() => TunnelDns.CheckProfile(file));
        }
        finally
        {
            File.Delete(file);
        }
    }
}

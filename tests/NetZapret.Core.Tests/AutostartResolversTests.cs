using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Ожидание системных резолверов при автозапуске и выявление DNS, оставшихся мимо TUN.
/// </summary>
public sealed class AutostartResolversTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"netzapret-resolvers-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task WaitForAnyReturnsImmediatelyWhenResolversAlreadyExist()
    {
        int calls = 0;

        var found = await SystemResolvers.WaitForAnyAsync(
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(50),
            CancellationToken.None,
            discover: () =>
            {
                calls++;
                return ["8.8.8.8/32"];
            });

        Assert.Equal(1, calls);
        Assert.Equal(["8.8.8.8/32"], found);
    }

    [Fact]
    public async Task WaitForAnyPollsUntilAdapterResolversAppear()
    {
        int calls = 0;

        var found = await SystemResolvers.WaitForAnyAsync(
            TimeSpan.FromSeconds(2),
            TimeSpan.FromMilliseconds(20),
            CancellationToken.None,
            discover: () =>
            {
                calls++;
                return calls >= 3 ? ["8.8.8.8/32", "8.8.4.4/32"] : [];
            });

        Assert.Equal(3, calls);
        Assert.Equal(["8.8.8.8/32", "8.8.4.4/32"], found);
    }

    [Fact]
    public async Task WaitForAnyReturnsEmptyAfterTimeout()
    {
        var found = await SystemResolvers.WaitForAnyAsync(
            TimeSpan.FromMilliseconds(60),
            TimeSpan.FromMilliseconds(20),
            CancellationToken.None,
            discover: () => []);

        Assert.Empty(found);
    }

    [Fact]
    public void MissedByConfigDetectsResolversOutsideSelectiveTunRoutes()
    {
        Directory.CreateDirectory(_root);
        var config = Path.Combine(_root, "singbox.json");
        File.WriteAllText(config, """
            {
              "inbounds": [
                {
                  "type": "tun",
                  "route_address": ["198.18.0.0/15", "192.168.1.1/32"]
                }
              ]
            }
            """);

        var missed = SystemResolvers.MissedByConfig(config, () => ["192.168.1.1/32", "8.8.8.8/32", "8.8.4.4/32"]);

        Assert.Equal(["8.8.8.8/32", "8.8.4.4/32"], missed);
    }

    [Fact]
    public void MissedByConfigReturnsEmptyWhenFullTunHasNoRouteAddress()
    {
        Directory.CreateDirectory(_root);
        var config = Path.Combine(_root, "singbox-full.json");
        File.WriteAllText(config, """
            {
              "inbounds": [
                {
                  "type": "tun"
                }
              ]
            }
            """);

        var missed = SystemResolvers.MissedByConfig(config, () => ["8.8.8.8/32"]);

        Assert.Empty(missed);
    }
}

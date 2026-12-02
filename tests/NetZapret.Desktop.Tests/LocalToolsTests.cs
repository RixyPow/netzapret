using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetZapret.Core;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class LocalToolsTests
{
    [Fact]
    public async Task SnapshotContainsAnEstablishedLoopbackConnection()
    {
        var token = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = (IPEndPoint)listener.LocalEndpoint;
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(address, token);
        using var server = await listener.AcceptTcpClientAsync(token);

        Assert.Contains(TcpObservation.Read(), row => row.State == TcpState.Established
            && row.Local.Equals(client.Client.LocalEndPoint) && row.Remote.Equals(address));
    }

    [Fact]
    public void ProxyLaunchUsesLoopbackAndDoesNotPutTheSecretInArguments()
    {
        var secret = TgWsProxy.NewSecret();
        var info = LocalTelegramProxy.LaunchInfo("example", 1443, secret);

        Assert.Equal(secret, info.Environment[TgWsProxy.SecretVariable]);
        Assert.Equal("127.0.0.1", info.ArgumentList[info.ArgumentList.IndexOf("--host") + 1]);
        Assert.DoesNotContain(info.ArgumentList, argument => argument.Contains(secret));
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalTelegramProxy.LaunchInfo("example", 1000, secret));
    }

    public static bool HasProxyEngine => File.Exists(Environment.GetEnvironmentVariable("NETZAPRET_TEST_TG_PROXY"));

    [Fact(Skip = "Requires a bundled tg-ws-proxy executable.", SkipUnless = nameof(HasProxyEngine))]
    public async Task BundledProxyAcceptsTcpAndReleasesItsPortOnStop()
    {
        var token = TestContext.Current.CancellationToken;
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var address = (IPEndPoint)reservation.LocalEndpoint;
        reservation.Stop();

        using var proxy = new LocalTelegramProxy(Environment.GetEnvironmentVariable("NETZAPRET_TEST_TG_PROXY")!);
        await proxy.StartAsync(address.Port, TgWsProxy.NewSecret(), token);

        Assert.True(proxy.IsRunning);
        using (var client = new TcpClient())
            await client.ConnectAsync(address, token);

        proxy.Stop();
        Assert.False(proxy.IsRunning);
        using var afterStop = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(async () => await afterStop.ConnectAsync(address, token));
    }
}

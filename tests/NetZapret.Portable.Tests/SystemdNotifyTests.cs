using System.Net.Sockets;
using System.Text;
using NetZapret.Linux;
using Xunit;

namespace NetZapret.Portable.Tests;

public sealed class SystemdNotifyTests
{
    [Theory]
    [InlineData(false, true, false, "READY=1\nSTATUS=netzapret: tunnel=1 desync=0")]
    [InlineData(true, false, true, "READY=1\nSTATUS=netzapret: tunnel=0 desync=1")]
    [InlineData(true, true, true, "READY=1\nSTATUS=netzapret: tunnel=1 desync=1")]
    public async Task SendsStatusAndReadinessInOneUnixDatagram(bool abstractSocket, bool tunnel, bool desync, string expected)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var path = $"netzapret-notify-{Guid.NewGuid():N}";
        DirectoryInfo? directory = abstractSocket ? null : Directory.CreateTempSubdirectory("nz-notify-");
        try
        {
            var notifySocket = abstractSocket ? "@" + path : Path.Combine(directory!.FullName, "notify");
            var address = abstractSocket ? "\0" + path : notifySocket;
            using var listener = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(address));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            await SystemdNotify.ReadyAsync(notifySocket, tunnel, desync, timeout.Token);
            var buffer = new byte[128];
            var count = await listener.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, timeout.Token);

            Assert.Equal(Encoding.ASCII.GetBytes(expected), buffer[..count]);
            Assert.False(listener.Poll(0, SelectMode.SelectRead));
        }
        finally
        {
            directory?.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task MissingNotifySocketAllowsManualStart(string? notifySocket) =>
        await SystemdNotify.ReadyAsync(notifySocket, tunnel: true, desync: true, CancellationToken.None);

    [Fact]
    public async Task MissingListenerFailsAConfiguredNotification()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var notifySocket = $"@netzapret-missing-{Guid.NewGuid():N}";

        await Assert.ThrowsAsync<SocketException>(() =>
            SystemdNotify.ReadyAsync(notifySocket, tunnel: true, desync: false, timeout.Token));
    }
}

using System.Net.Sockets;
using System.Text;

namespace NetZapret.Linux;

internal static class SystemdNotify
{
    public static async Task ReadyAsync(string? notifySocket, bool tunnel, bool desync, CancellationToken token)
    {
        if (string.IsNullOrEmpty(notifySocket))
            return;

        if (notifySocket.Length < 2 || notifySocket[0] is not ('/' or '@'))
            throw new IOException("NOTIFY_SOCKET должен содержать адрес сокета systemd.");

        // systemd represents Linux abstract Unix addresses with an @ prefix.
        var path = notifySocket[0] == '@' ? "\0" + notifySocket[1..] : notifySocket;
        var address = new UnixDomainSocketEndPoint(path);
        var payload = Encoding.ASCII.GetBytes($"READY=1\nSTATUS=netzapret: tunnel={(tunnel ? '1' : '0')} desync={(desync ? '1' : '0')}");

        using var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));

        try
        {
            await socket.SendToAsync(payload.AsMemory(), SocketFlags.None, address, deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Не удалось уведомить systemd о готовности NetZapret за 3 секунды.");
        }
    }
}

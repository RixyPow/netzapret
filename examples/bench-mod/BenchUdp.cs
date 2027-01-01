using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using NetZapret.Proxy;

namespace NetZapret.BenchMod;

internal sealed record UdpSample(int Sent, int Replies, double? MedianMs, double? JitterMs, double? P95 = null);

internal static class BenchUdp
{
    // Напрямую STUN покажет другой маршрут и раскроет домашний IP.
    // Единственный адрес для сокетов мода — служебный SOCKS5 на петле.
    internal static async Task<UdpSample> MeasureAsync(int port, EngineKeys keys, bool full, CancellationToken ct)
    {
        using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
        using var stream = tcp.GetStream();
        var reply = new byte[10];
        await stream.WriteAsync(new byte[] { 5, 1, 2 }, ct);
        await stream.ReadExactlyAsync(reply.AsMemory(0, 2), ct);
        if (reply[0] != 5 || reply[1] != 2) throw new InvalidDataException();

        var user = Encoding.UTF8.GetBytes(keys.User);
        var password = Encoding.UTF8.GetBytes(keys.Password);
        byte[] auth = [1, checked((byte)user.Length), .. user, checked((byte)password.Length), .. password];
        try { await stream.WriteAsync(auth, ct); }
        finally
        {
            CryptographicOperations.ZeroMemory(auth);
            CryptographicOperations.ZeroMemory(password);
        }
        await stream.ReadExactlyAsync(reply.AsMemory(0, 2), ct);
        if (reply[0] != 1 || reply[1] != 0) throw new InvalidDataException();
        await stream.WriteAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
        await stream.ReadExactlyAsync(reply, ct);
        int relay = RelayPort(reply);

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        udp.Connect(IPAddress.Loopback, relay);
        byte[] host = "stun.cloudflare.com"u8.ToArray();
        byte[] packet = [0, 0, 0, 3, (byte)host.Length, .. host, 0x0d, 0x96,
            0, 1, 0, 0, 0x21, 0x12, 0xa4, 0x42, .. new byte[12]];
        var times = new List<double>();
        int count = full ? 30 : 6;
        for (int i = 0; i < count; i++)
        {
            RandomNumberGenerator.Fill(packet.AsSpan(packet.Length - 12));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(1200);
            var timer = Stopwatch.StartNew();
            await udp.SendAsync(packet, ct);
            try
            {
                while (true)
                {
                    var r = await udp.ReceiveAsync(timeout.Token);
                    if (!Matches(r.Buffer, packet.AsSpan(packet.Length - 12))) continue;
                    times.Add(timer.Elapsed.TotalMilliseconds);
                    break;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            if (i + 1 < count) await Task.Delay(250, ct);
        }
        return new(count, times.Count, SpeedTest.Median(times), SpeedTest.Jitter(times), BenchSeries.Tail(times));
    }

    internal static int RelayPort(ReadOnlySpan<byte> reply)
    {
        if (reply.Length != 10 || !reply[..4].SequenceEqual(new byte[] { 5, 0, 0, 1 })
            || !(reply[4..8].SequenceEqual(IPAddress.Loopback.GetAddressBytes())
              || reply[4..8].SequenceEqual(IPAddress.Any.GetAddressBytes())))
            throw new InvalidDataException();
        int port = BinaryPrimitives.ReadUInt16BigEndian(reply[8..]);
        return port > 0 ? port : throw new InvalidDataException();
    }

    internal static bool Matches(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> id)
    {
        if (packet.Length < 5 || packet[0] != 0 || packet[1] != 0 || packet[2] != 0) return false;
        int offset = packet[3] switch { 1 => 10, 4 => 22, 3 => 7 + packet[4], _ => -1 };
        if (offset < 0 || packet.Length < offset + 20
            || BinaryPrimitives.ReadUInt16BigEndian(packet[(offset - 2)..]) != 3478) return false;
        var stun = packet[offset..];
        return stun[0] == 1 && stun[1] == 1
            && BinaryPrimitives.ReadUInt16BigEndian(stun[2..]) == stun.Length - 20
            && BinaryPrimitives.ReadUInt32BigEndian(stun[4..]) == 0x2112a442
            && stun[8..20].SequenceEqual(id);
    }
}

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using NetZapret.Proxy;

namespace NetZapret.BenchMod;

internal sealed record UdpSample(int Sent, int Replies, double? MedianMs, double? JitterMs,
    double? P95 = null, double? P99 = null, int LongestGap = 0);

internal static class BenchUdp
{
    internal static int Count(bool full) => full ? 100 : 20;

    internal static UdpSample Summarize(double?[] replies)
    {
        var times = replies.OfType<double>().ToArray();
        return new(replies.Length, times.Length, SpeedTest.Median(times), SpeedTest.Jitter(times),
            BenchSeries.Tail(times), BenchSeries.Tail(times, 99),
            BenchHistory.LongestGap(replies.Select(t => t.HasValue)));
    }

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
        // Потеря не должна останавливать отправку на 1,2 с и скрывать серию
        // пропусков. Отправляем по одному пакету раз в 200 мс, ответы сопоставляем
        // по случайным идентификаторам, в том числе при изменении порядка.
        int count = Count(full);
        var times = new double?[count];
        var ids = Enumerable.Range(0, count).Select(_ => RandomNumberGenerator.GetBytes(12)).ToArray();
        var sent = new long[count];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task Receive()
        {
            try
            {
                int received = 0;
                while (received < count)
                {
                    var r = await udp.ReceiveAsync(stop.Token);
                    long now = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; i++)
                    {
                        long start = Volatile.Read(ref sent[i]);
                        if (start == 0) break;
                        if (times[i] != null || !Matches(r.Buffer, ids[i])) continue;
                        double ms = Stopwatch.GetElapsedTime(start, now).TotalMilliseconds;
                        if (ms is >= 0 and <= 1200) { times[i] = ms; received++; }
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        var receive = Receive();
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (i > 0) await Task.Delay(200, ct);
                if (receive.IsFaulted) await receive;
                ids[i].CopyTo(packet, packet.Length - 12);
                Volatile.Write(ref sent[i], Stopwatch.GetTimestamp());
                await udp.SendAsync(packet, ct);
            }
            await Task.WhenAny(receive, Task.Delay(1200, ct));
        }
        finally
        {
            await stop.CancelAsync();
            await receive;
        }
        ct.ThrowIfCancellationRequested();
        return Summarize(times);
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

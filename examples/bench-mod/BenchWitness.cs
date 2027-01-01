using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NetZapret.BenchMod;

internal sealed record Receipt(Uri Link, string Country, int Ping, double Down, double Up);

internal static class BenchWitness
{
    internal static readonly Uri Origin = new("https://nz-bench.abaztu9.workers.dev/bench/v1/");
    private const int MiB = 1024 * 1024;

    // Мод проверяет форму и адрес. Подлинность всегда проверяет сервер при открытии ссылки.
    internal static Receipt Parse(string token, bool full, Uri origin)
    {
        if (!Regex.IsMatch(token, @"\Av1\.[0-9]{10}\.[A-Za-z0-9_-]{16}\.[fq]\.[A-Z]{2}(\.[1-9][0-9]{0,4}){3}\.[A-Za-z0-9_-]{43}\z"))
            throw new InvalidDataException();
        var parts = token.Split('.');
        if (parts[3] != (full ? "f" : "q")) throw new InvalidDataException();
        double Rate(int index) => MiB * 8d / int.Parse(parts[index]) / 1000;
        return new Receipt(new Uri(origin, "r/" + token), parts[4], int.Parse(parts[5]), Rate(6), Rate(7));
    }

    internal static async Task<Receipt> MeasureAsync(Uri origin, IWebProxy? proxy, bool full, CancellationToken ct)
    {
        if (origin == Origin ? proxy == null : !origin.IsLoopback || proxy != null) throw new InvalidDataException();
        var endpoint = new UriBuilder(new Uri(origin, full ? "full" : "quick"))
        {
            Scheme = origin.Scheme == "https" ? "wss" : "ws"
        };
        using var handler = new SocketsHttpHandler
        {
            Proxy = proxy, UseProxy = proxy != null, AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(7)
        };
        using var invoker = new HttpMessageInvoker(handler);
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(endpoint.Uri, invoker, ct);
        var buffer = new byte[MiB];

        async Task<int> Receive(WebSocketMessageType type, int max)
        {
            int length = 0;
            while (length < max)
            {
                var chunk = await ws.ReceiveAsync(buffer.AsMemory(length, max - length), ct);
                if (chunk.MessageType != type || chunk.Count == 0) throw new InvalidDataException();
                length += chunk.Count;
                if (chunk.EndOfMessage) return length;
            }
            throw new InvalidDataException();
        }

        async Task Reply(int size, bool upload = false)
        {
            if (await Receive(WebSocketMessageType.Binary, size) != size) throw new InvalidDataException();
            if (upload)
                RandomNumberGenerator.Fill(buffer.AsSpan(size));
            ReadOnlyMemory<byte> response = size > 32 ? SHA256.HashData(buffer.AsSpan(0, size))
                : buffer.AsMemory(0, upload ? MiB : size);
            await ws.SendAsync(response, WebSocketMessageType.Binary, true, ct);
        }

        for (int i = 0; i < (full ? 11 : 5); i++) await Reply(32);
        await Reply(65536);
        for (int i = 0; i < (full ? 3 : 1); i++)
        {
            await Reply(MiB);
            await Reply(32, upload: true);
        }
        int count = await Receive(WebSocketMessageType.Text, 256);
        var result = Parse(Encoding.ASCII.GetString(buffer, 0, count), full, origin);
        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        return result;
    }
}

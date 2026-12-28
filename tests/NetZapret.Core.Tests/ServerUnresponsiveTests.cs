using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Молчание сервера после прошедшего TLS и явные ошибки сервера <c>5xx</c>
/// (случай <c>git.zapret.moe</c> 28.12 с Cloudflare 522): сайт не объявляется
/// «доступным / открывается как есть», но и не классифицируется как блокировка сети.
/// </summary>
public sealed class ServerUnresponsiveTests
{
    [Fact]
    public async Task Silence_before_first_http_byte_marks_server_unresponsive_not_open()
    {
        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                _ = await ReadRequestLineAsync(serverStream);
                // Имитируем Cloudflare 522: TCP и TLS прошли, но сервер молчит дольше StallWindow.
                await Task.Delay(500);
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "git.zapret.moe", [IPAddress.Loopback], "/",
                allowSameHostRedirect: true, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(120)));

        Assert.False(result.Data.Ok);
        Assert.False(result.Data.Started);
        Assert.True(result.Data.ServerError);
        Assert.Contains("TLS прошёл", result.Data.Detail);

        var ok = new ProbeOutcome { Ok = true };
        Assert.Equal(BlockKind.None, BlockCheck.Classify(ok, ok, new ProbeOutcome { Ok = false }, result.Data));
        Assert.Equal(BlockKind.None, BlockCheck.Classify(ok, ok, new ProbeOutcome { Ok = false }, result.Data, throughTunnel: true));

        var report = MakeReport("git.zapret.moe", result.Data);
        Assert.True(report.ServerUnresponsive);
        Assert.False(report.Opens);
        Assert.False(report.Actionable);
        Assert.Equal(Reach.Unknown, report.Reach);
        Assert.Equal("н/с", report.DescribeData());
        Assert.Equal("сервер не отвечает", report.Describe());
        Assert.Equal("сервер молчит", report.Brief());
        Assert.Contains("TLS прошёл", report.Why);
        Assert.Contains("смена маршрута не поможет", report.Remedy());
        Assert.Equal("похоже, лежит сам сайт", report.RemedyBrief());
    }

    [Theory]
    [InlineData(500, "Internal Server Error")]
    [InlineData(502, "Bad Gateway")]
    [InlineData(503, "Service Unavailable")]
    [InlineData(504, "Gateway Timeout")]
    [InlineData(521, "Web Server Is Down")]
    [InlineData(522, "Connection Timed Out")]
    public async Task Http_5xx_responses_mark_server_unresponsive_not_open(int statusCode, string reason)
    {
        var body = Encoding.UTF8.GetBytes($"error code: {statusCode}");

        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                _ = await ReadRequestLineAsync(serverStream);
                var header = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {statusCode} {reason}\r\n" +
                    $"Content-Type: text/plain\r\n" +
                    $"Content-Length: {body.Length}\r\n" +
                    "Connection: close\r\n\r\n");
                await serverStream.WriteAsync(header);
                await serverStream.WriteAsync(body);
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "git.zapret.moe", [IPAddress.Loopback], "/",
                allowSameHostRedirect: true, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(300)));

        Assert.True(result.Data.Ok);
        Assert.Equal(statusCode, result.Data.StatusCode);
        Assert.True(result.Data.ServerError);

        var ok = new ProbeOutcome { Ok = true };
        Assert.Equal(BlockKind.None, BlockCheck.Classify(ok, ok, new ProbeOutcome { Ok = false }, result.Data));

        var report = MakeReport("git.zapret.moe", result.Data);
        Assert.True(report.ServerUnresponsive);
        Assert.False(report.Opens);
        Assert.False(report.Actionable);
        Assert.Equal(Reach.Unknown, report.Reach);
        Assert.Equal($"ошибка сервера ({statusCode})", report.Describe());
        Assert.Equal($"ошибка {statusCode}", report.Brief());
        Assert.Contains(statusCode.ToString(), report.Why);
    }

    [Fact]
    public async Task Http_503_with_bot_check_is_not_marked_as_server_error()
    {
        var html = Encoding.UTF8.GetBytes(
            "<html><head><title>Just a moment...</title></head><body>Checking your browser...</body></html>");

        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                _ = await ReadRequestLineAsync(serverStream);
                var header = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 503 Service Unavailable\r\n" +
                    "Content-Type: text/html; charset=UTF-8\r\n" +
                    $"Content-Length: {html.Length}\r\n" +
                    "Connection: close\r\n\r\n");
                await serverStream.WriteAsync(header);
                await serverStream.WriteAsync(html);
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "protected.example", [IPAddress.Loopback], "/",
                allowSameHostRedirect: true, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(300)));

        Assert.True(result.Data.Ok);
        Assert.Equal(503, result.Data.StatusCode);
        Assert.False(result.Data.ServerError);

        var report = MakeReport("protected.example", result.Data);
        Assert.False(report.ServerUnresponsive);
        Assert.True(report.Opens);
    }

    [Fact]
    public async Task Keep_alive_asset_silence_still_counts_as_stall_not_server_error()
    {
        var html = "<link rel=\"stylesheet\" href=\"/assets/app.css\">" + new string('a', 23_000);
        var htmlBytes = Encoding.UTF8.GetBytes(html);

        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                _ = await ReadRequestLineAsync(serverStream);
                await serverStream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {htmlBytes.Length}\r\nConnection: keep-alive\r\n\r\n"));
                await serverStream.WriteAsync(htmlBytes);

                _ = await ReadRequestLineAsync(serverStream);
                await Task.Delay(500);
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "reporank.net", [IPAddress.Loopback], "/",
                allowSameHostRedirect: false, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(120)));

        Assert.False(result.Data.Ok);
        Assert.True(result.Data.Started);
        Assert.False(result.Data.ServerError);

        var ok = new ProbeOutcome { Ok = true };
        Assert.Equal(BlockKind.Stall, BlockCheck.Classify(ok, ok, new ProbeOutcome { Ok = false }, result.Data));
    }

    [Fact]
    public void ClosedByCountry_does_not_overwrite_server_error_with_geoblock()
    {
        var silent = new ProbeOutcome { Ok = false, ServerError = true, Detail = "TLS прошёл, но сервер не ответил" };
        var (kind, data) = BlockCheck.ClosedByCountry(BlockKind.None, silent, pinFirst: true);

        Assert.Equal(BlockKind.None, kind);
        Assert.True(data.ServerError);
    }

    private static TargetReport MakeReport(string host, ProbeOutcome data) => new()
    {
        Host = host,
        Addresses = ["188.114.96.3"],
        Answered = "188.114.96.3",
        Tcp = new ProbeOutcome { Ok = true, Elapsed = TimeSpan.FromMilliseconds(18) },
        Tls = new ProbeOutcome { Ok = true, Elapsed = TimeSpan.FromMilliseconds(40) },
        Version = "1.3",
        Http = new ProbeOutcome { Ok = false },
        Data = data,
        Kind = BlockKind.None,
    };

    private static async Task<BlockCheck.StreamProbeResult> RunOnLoopbackAsync(
        Func<NetworkStream, Task> serverHandler,
        Func<NetworkStream, Task<BlockCheck.StreamProbeResult>> clientAction)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync();
            using var stream = accepted.GetStream();
            try
            {
                await serverHandler(stream);
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        });

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var clientStream = client.GetStream();

        var result = await clientAction(clientStream);
        client.Close();
        await serverTask;
        return result;
    }

    private static async Task<string> ReadRequestLineAsync(NetworkStream stream)
    {
        var acc = new MemoryStream();
        var buf = new byte[1024];
        while (true)
        {
            int n = await stream.ReadAsync(buf);
            if (n == 0)
                break;
            acc.Write(buf, 0, n);
            var text = Encoding.ASCII.GetString(acc.GetBuffer(), 0, (int)acc.Length);
            int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0)
            {
                int firstCr = text.IndexOf("\r\n", StringComparison.Ordinal);
                return firstCr >= 0 ? text[..firstCr] : text;
            }
        }

        return string.Empty;
    }
}

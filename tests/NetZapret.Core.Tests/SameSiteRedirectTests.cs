using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Переадресация на другое имя той же зоны и переходы по пути на том же хосте,
/// а также сквозная проверка заморозки ТСПУ в одном keep-alive соединении.
/// </summary>
/// <remarks>
/// 19.10 star-history.com отвечал 301 на www.star-history.com за 167 Б,
/// и проверка блокировок звала его доступным. Сам www замерзал на 3 261 Б.
/// 23.12 reporank.net (Cloudflare 104.21.16.1) отвечал 301 в 1,5 КБ на
/// https://reporank.net/en/, а /en/ и его CSS/JS замирали на ~24 КБ в одном соединении.
/// </remarks>
public sealed class SameSiteRedirectTests
{
    [Theory]
    [InlineData("star-history.com", "https://www.star-history.com/", "www.star-history.com")]
    [InlineData("www.example.com", "https://example.com/", "example.com")]
    [InlineData("youtube.com", "https://WWW.YouTube.com/feed", "www.youtube.com")]
    public void Apex_and_www_lead_to_the_other_name(string host, string location, string expected) =>
        Assert.Equal(expected, BlockCheck.SameSiteRedirect(host, location));

    [Theory]
    [InlineData("example.com", "https://example.com/start")] // тот же хост, другой путь
    [InlineData("example.com", "/start")] // относительный — тот же хост
    [InlineData("example.com", "http://www.example.com/")] // не https
    [InlineData("example.com", "https://www.example.com:8443/")] // чужой порт
    [InlineData("x.com", "https://twitter.com/")] // чужая зона — другой сайт
    [InlineData("notexample.com", "https://example.com/")] // совпадение хвостом — не зона
    [InlineData("example.com", null)]
    public void Everything_else_is_not_followed(string host, string? location) =>
        Assert.Null(BlockCheck.SameSiteRedirect(host, location));

    [Theory]
    [InlineData("reporank.net", "/", "https://reporank.net/en/", "/en/")]
    [InlineData("reporank.net", "/", "https://REPORANK.NET/en/?tab=hot", "/en/?tab=hot")]
    [InlineData("reporank.net", "/", "/en/", "/en/")]
    [InlineData("reporank.net", "/", "en/", "/en/")]
    public void Same_host_redirect_resolves_target_path(string host, string current, string location, string expected) =>
        Assert.Equal(expected, BlockCheck.SameHostRedirectPath(host, current, location));

    [Theory]
    [InlineData("reporank.net", "/", "https://reporank.net/")] // тот же путь — без петли
    [InlineData("reporank.net", "/", "/")] // тот же путь
    [InlineData("reporank.net", "/en/", "/en/")] // тот же путь
    [InlineData("reporank.net", "/", "https://www.reporank.net/en/")] // другой хост — дело SameSiteRedirect
    [InlineData("reporank.net", "/", "http://reporank.net/en/")] // понижение до http
    [InlineData("reporank.net", "/", "https://reporank.net:8443/en/")] // чужой порт
    [InlineData("reporank.net", "/", "//other.example/en/")] // чужой хост
    [InlineData("reporank.net", "/", "#top")] // якорь
    [InlineData("reporank.net", "/", "/en/\r\nX-Inject: 1")] // инъекция заголовка
    [InlineData("reporank.net", "/", null)]
    public void Invalid_or_foreign_same_host_redirect_is_ignored(string host, string current, string? location) =>
        Assert.Null(BlockCheck.SameHostRedirectPath(host, current, location));

    [Fact]
    public async Task Same_host_301_follows_target_on_same_keep_alive_socket_and_catches_freeze()
    {
        var requests = new List<string>();

        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                requests.Add(await ReadRequestLineAsync(serverStream));

                // 1. Короткий 301 → /en/ (chunked, keep-alive), как у reporank.net.
                var r301 = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 301 Moved Permanently\r\n" +
                    "Location: https://reporank.net/en/\r\n" +
                    "Transfer-Encoding: chunked\r\n" +
                    "Connection: keep-alive\r\n\r\n" +
                    "0\r\n\r\n");
                await serverStream.WriteAsync(r301);

                // 2. Второй запрос в том же соединении: отдали 20 КБ и замолчали (заморозка ТСПУ).
                requests.Add(await ReadRequestLineAsync(serverStream));
                var headers = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Length: 50000\r\nConnection: keep-alive\r\n\r\n");
                await serverStream.WriteAsync(headers);
                await serverStream.WriteAsync(new byte[20_000]);
                await Task.Delay(500);
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "reporank.net", [IPAddress.Loopback], "/",
                allowSameHostRedirect: true, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(120)));

        Assert.Equal(["GET / HTTP/1.1", "GET /en/ HTTP/1.1"], requests);
        Assert.Null(result.FallbackRedirectPath);
        Assert.False(result.Data.Ok);
        Assert.True(result.Data.Started);
        Assert.True(result.Data.Received >= 20_000);
        Assert.Contains("/en/", result.Data.Detail);
    }

    [Fact]
    public async Task Keep_alive_asset_freeze_at_zero_bytes_after_23kb_page_is_detected_as_stall()
    {
        var requests = new List<string>();
        var html = "<link rel=\"stylesheet\" href=\"/assets/app.css\">" + new string('a', 23_000);
        var htmlBytes = Encoding.UTF8.GetBytes(html);

        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                requests.Add(await ReadRequestLineAsync(serverStream));
                var resp = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {htmlBytes.Length}\r\nConnection: keep-alive\r\n\r\n");
                await serverStream.WriteAsync(resp);
                await serverStream.WriteAsync(htmlBytes);

                // На втором запросе (CSS) в том же сокете ТСПУ молчит с 0-го байта.
                requests.Add(await ReadRequestLineAsync(serverStream));
                await Task.Delay(500);
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "reporank.net", [IPAddress.Loopback], "/en/",
                allowSameHostRedirect: false, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(120)));

        Assert.Equal(["GET /en/ HTTP/1.1", "GET /assets/app.css HTTP/1.1"], requests);
        Assert.False(result.Data.Ok);
        Assert.True(result.Data.Started);
        Assert.True(result.Data.Received >= 23_000);
        Assert.Contains("/assets/app.css", result.Data.Detail);
    }

    [Fact]
    public async Task Keep_alive_repeat_get_catches_freeze_on_22kb_page_without_assets()
    {
        var requests = new List<string>();
        var body = new byte[22_000];
        Array.Fill(body, (byte)'x');

        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                requests.Add(await ReadRequestLineAsync(serverStream));
                var resp = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n");
                await serverStream.WriteAsync(resp);
                await serverStream.WriteAsync(body);

                // Повторный GET на том же соединении замолкает.
                requests.Add(await ReadRequestLineAsync(serverStream));
                await Task.Delay(500);
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "inline.example", [IPAddress.Loopback], "/",
                allowSameHostRedirect: true, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(120)));

        Assert.Equal(["GET / HTTP/1.1", "GET / HTTP/1.1"], requests);
        Assert.False(result.Data.Ok);
        Assert.True(result.Data.Started);
        Assert.True(result.Data.Received >= 22_000);
    }

    [Fact]
    public async Task Clean_server_eof_on_keep_alive_repeat_is_not_a_false_stall()
    {
        var body = new byte[22_000];
        Array.Fill(body, (byte)'x');

        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                _ = await ReadRequestLineAsync(serverStream);
                var resp = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n");
                await serverStream.WriteAsync(resp);
                await serverStream.WriteAsync(body);

                // Сервер штатно закрывает соединение перед вторым запросом (чистый EOF).
                _ = await ReadRequestLineAsync(serverStream);
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "clean-eof.example", [IPAddress.Loopback], "/",
                allowSameHostRedirect: true, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(120)));

        Assert.True(result.Data.Ok);
        Assert.Equal(200, result.Data.StatusCode);
    }

    [Fact]
    public async Task Healthy_301_plus_page_plus_css_passes_on_single_keep_alive_socket()
    {
        var requests = new List<string>();
        var htmlBytes = Encoding.UTF8.GetBytes("<link rel=\"stylesheet\" href=\"/assets/app.css\">" + new string('a', 23_000));
        var cssBytes = new byte[19_000];
        Array.Fill(cssBytes, (byte)'c');

        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                requests.Add(await ReadRequestLineAsync(serverStream));
                await serverStream.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 301 Moved Permanently\r\nLocation: /en/\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n"));

                requests.Add(await ReadRequestLineAsync(serverStream));
                await serverStream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {htmlBytes.Length}\r\nConnection: keep-alive\r\n\r\n"));
                await serverStream.WriteAsync(htmlBytes);

                requests.Add(await ReadRequestLineAsync(serverStream));
                await serverStream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {cssBytes.Length}\r\nConnection: keep-alive\r\n\r\n"));
                await serverStream.WriteAsync(cssBytes);
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "reporank.net", [IPAddress.Loopback], "/",
                allowSameHostRedirect: true, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(300)));

        Assert.Equal(["GET / HTTP/1.1", "GET /en/ HTTP/1.1", "GET /assets/app.css HTTP/1.1"], requests);
        Assert.Null(result.FallbackRedirectPath);
        Assert.True(result.Data.Ok);
        Assert.Equal(200, result.Data.StatusCode);
        Assert.True(result.Data.Received >= BlockCheck.FreezeProbeFloor);
        Assert.Empty(result.Data.Assets);
    }

    [Fact]
    public async Task Same_host_301_with_connection_close_returns_fallback_redirect_path()
    {
        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                _ = await ReadRequestLineAsync(serverStream);
                await serverStream.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 301 Moved Permanently\r\nLocation: /en/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "reporank.net", [IPAddress.Loopback], "/",
                allowSameHostRedirect: true, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(300)));

        Assert.True(result.Data.Ok);
        Assert.Equal("/en/", result.FallbackRedirectPath);
    }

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
        var sb = new StringBuilder();
        var buf = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(buf);
            if (n <= 0)
                break;

            sb.Append((char)buf[0]);
            if (sb.Length >= 4 && sb[^4] == '\r' && sb[^3] == '\n' && sb[^2] == '\r' && sb[^1] == '\n')
                break;
        }

        var raw = sb.ToString();
        int cr = raw.IndexOf('\r');
        return cr >= 0 ? raw[..cr] : raw;
    }
}

using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class ReportSenderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nz-report-sender-" + Guid.NewGuid().ToString("N"));

    public ReportSenderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void ExtractMeta_reads_version_mode_isp_and_error_codes_from_archive()
    {
        var zip = CreateReportZip(
            summary: """
                NetZapret 1.8.0
                Снят: 08.12.2026 21:00:00
                Режим: «Гибрид» — десинк и VPN по маршрутам
                Оператор: AS12389 · ROSTELECOM-AS (RU)
                """,
            errors: "Найдены коды: NZ-WD-433 и NZ-SB-WINTUN-38");

        var meta = ReportSender.ExtractMeta(zip);

        Assert.Equal("NetZapret 1.8.0", meta.Version);
        Assert.Equal("«Гибрид» — десинк и VPN по маршрутам", meta.Mode);
        Assert.Equal("AS12389 · ROSTELECOM-AS (RU)", meta.Isp);
        Assert.Equal("NZ-SB-WINTUN-38, NZ-WD-433", meta.ErrorCodes);
    }

    [Fact]
    public async Task SendAsync_rejects_unconfigured_empty_description_and_non_zip()
    {
        var zip = CreateReportZip("NetZapret 1.8.0");

        var noEndpoint = await ReportSender.SendAsync(
            new ReportSubmission(zip, "Не работает Discord"),
            tunnelProxy: null,
            endpoint: "");
        Assert.False(noEndpoint.Sent);
        Assert.Contains("не настроен", noEndpoint.Message, StringComparison.OrdinalIgnoreCase);

        var noDesc = await ReportSender.SendAsync(
            new ReportSubmission(zip, "   "),
            tunnelProxy: null,
            endpoint: "http://127.0.0.1:9/report");
        Assert.False(noDesc.Sent);
        Assert.Contains("Опишите проблему", noDesc.Message, StringComparison.OrdinalIgnoreCase);

        var badFile = Path.Combine(_dir, "bad.zip");
        File.WriteAllText(badFile, "not a zip archive");
        var badZip = await ReportSender.SendAsync(
            new ReportSubmission(badFile, "Сломалось"),
            tunnelProxy: null,
            endpoint: "http://127.0.0.1:9/report");
        Assert.False(badZip.Sent);
        Assert.Contains("ZIP", badZip.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ReportSender.DefaultEndpoint, ReportSender.ResolveEndpoint());
    }

    [Fact]
    public async Task SendAsync_uploads_directly_with_metadata_and_parses_ticket_id()
    {
        var zip = CreateReportZip(
            summary: "NetZapret 1.8.0\nРежим: «Гибрид»\nОператор: AS8359 · MTS (RU)\n",
            errors: "NZ-WD-433");

        string? capturedBody = null;
        string? capturedContentType = null;
        string? clientHeader = null;

        await using var server = StartStubServer(async (ctx) =>
        {
            clientHeader = ctx.Request.Headers["X-NetZapret-Client"];
            capturedContentType = ctx.Request.ContentType;
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            capturedBody = await reader.ReadToEndAsync();

            var reply = Encoding.UTF8.GetBytes("""{"ok":true,"id":"NZ-A1B2C3"}""");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(reply);
            ctx.Response.Close();
        });

        var result = await ReportSender.SendAsync(
            new ReportSubmission(zip, "Не грузит голос Discord", Contact: "@user123"),
            tunnelProxy: null,
            endpoint: server.Url);

        Assert.True(result.Sent);
        Assert.False(result.ViaTunnel);
        Assert.Equal("NZ-A1B2C3", result.TicketId);
        Assert.Contains("NZ-A1B2C3", result.Message);
        Assert.Equal("1", clientHeader);
        Assert.NotNull(capturedContentType);
        Assert.StartsWith("multipart/form-data; boundary=nz-", capturedContentType, StringComparison.Ordinal);
        Assert.DoesNotContain("\"", capturedContentType, StringComparison.Ordinal);
        Assert.NotNull(capturedBody);
        Assert.Contains("name=\"description\"", capturedBody);
        Assert.Contains("name=\"report\"; filename=\"netzapret-report-test.zip\"", capturedBody);
        Assert.Contains("Не грузит голос Discord", capturedBody);
        Assert.Contains("@user123", capturedBody);
        Assert.Contains("AS8359 · MTS (RU)", capturedBody);
        Assert.Contains("NZ-WD-433", capturedBody);
        Assert.Contains("netzapret-report-test.zip", capturedBody);
    }

    [Fact]
    public async Task SendAsync_parses_replyToken_and_mentions_notification_bell()
    {
        var zip = CreateReportZip(summary: "NetZapret 1.15.0\nРежим: «Гибрид»\n");

        await using var server = StartStubServer(async ctx =>
        {
            var reply = Encoding.UTF8.GetBytes("""{"ok":true,"id":"NZ-99CC11","replyToken":"0123456789abcdef0123456789abcdef"}""");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(reply);
            ctx.Response.Close();
        });

        var result = await ReportSender.SendAsync(
            new ReportSubmission(zip, "Проверка replyToken"),
            tunnelProxy: null,
            endpoint: server.Url);

        Assert.True(result.Sent);
        Assert.Equal("NZ-99CC11", result.TicketId);
        Assert.Equal("0123456789abcdef0123456789abcdef", result.ReplyToken);
        Assert.Contains("колокольчик", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendAsync_forwards_ticketId_and_token_when_continuing_open_ticket()
    {
        var zip = CreateReportZip(summary: "NetZapret 1.15.0\nРежим: «Гибрид»\n");
        string? seenTokenHeader = null;
        string? seenBody = null;

        await using var server = StartStubServer(async ctx =>
        {
            seenTokenHeader = ctx.Request.Headers["X-Ticket-Token"];
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            seenBody = await reader.ReadToEndAsync();

            var reply = Encoding.UTF8.GetBytes("""{"ok":true,"id":"NZ-99CC11","replyToken":"0123456789abcdef0123456789abcdef","continued":true,"followUpId":"u-802"}""");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(reply);
            ctx.Response.Close();
        });

        var result = await ReportSender.SendAsync(
            new ReportSubmission(
                zip,
                "Попробовал Split-DNS, прикладываю свежие логи",
                TicketId: "NZ-99CC11",
                ReplyToken: "0123456789abcdef0123456789abcdef"),
            tunnelProxy: null,
            endpoint: server.Url);

        Assert.True(result.Sent);
        Assert.True(result.Continued);
        Assert.Equal("NZ-99CC11", result.TicketId);
        Assert.Equal("u-802", result.FollowUpId);
        Assert.Equal("0123456789abcdef0123456789abcdef", seenTokenHeader);
        Assert.Contains("name=\"ticketId\"", seenBody);
        Assert.Contains("NZ-99CC11", seenBody);
        Assert.Contains("добавлен к обращению NZ-99CC11", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendAsync_reuses_same_report_id_header_across_direct_and_tunnel_retry()
    {
        var zip = CreateReportZip(summary: "NetZapret 1.15.0\n");
        var seenReportIds = new List<string?>();

        await using var server = StartStubServer(async ctx =>
        {
            seenReportIds.Add(ctx.Request.Headers["X-Report-Id"]);
            if (seenReportIds.Count == 1)
            {
                ctx.Response.StatusCode = 502;
                ctx.Response.Close();
                return;
            }

            var reply = Encoding.UTF8.GetBytes("""{"ok":true,"id":"NZ-DEDUP1","replyToken":"0123456789abcdef0123456789abcdef"}""");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(reply);
            ctx.Response.Close();
        });

        var result = await ReportSender.SendAsync(
            new ReportSubmission(zip, "Проверка X-Report-Id"),
            tunnelProxy: new WebProxy(server.BaseUri),
            endpoint: server.Url,
            directTimeout: TimeSpan.FromSeconds(3),
            tunnelTimeout: TimeSpan.FromSeconds(5));

        Assert.True(result.Sent);
        Assert.True(result.ViaTunnel);
        Assert.Equal(2, seenReportIds.Count);
        Assert.False(string.IsNullOrWhiteSpace(seenReportIds[0]));
        Assert.Equal(seenReportIds[0], seenReportIds[1]);
    }

    [Fact]
    public async Task SendAsync_reports_error_when_direct_fails_and_no_tunnel_is_running()
    {
        var zip = CreateReportZip("NetZapret 1.8.0");
        int closedPort = ReserveClosedPort();

        var result = await ReportSender.SendAsync(
            new ReportSubmission(zip, "Проверка без туннеля"),
            tunnelProxy: null,
            endpoint: $"http://127.0.0.1:{closedPort}/report",
            directTimeout: TimeSpan.FromSeconds(2));

        Assert.False(result.Sent);
        Assert.False(result.ViaTunnel);
        Assert.Contains("туннель VPN сейчас не запущен", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendAsync_falls_back_through_tunnel_proxy_when_direct_endpoint_is_unreachable()
    {
        var zip = CreateReportZip("NetZapret 1.8.0\nОператор: AS12389 · ROSTELECOM-AS (RU)");
        int closedPort = ReserveClosedPort();
        int proxyHits = 0;

        // Имитируем HTTP-прокси health-in на петле: принимает полный URL в POST и отвечает 200 OK.
        await using var proxyServer = StartStubServer(async (ctx) =>
        {
            Interlocked.Increment(ref proxyHits);
            using var drain = new MemoryStream();
            await ctx.Request.InputStream.CopyToAsync(drain);

            var reply = Encoding.UTF8.GetBytes("""{"ok":true,"id":"NZ-TUN01"}""");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(reply);
            ctx.Response.Close();
        });

        var statuses = new List<string>();
        var progress = new ImmediateProgress(statuses.Add);

        var result = await ReportSender.SendAsync(
            new ReportSubmission(zip, "Воркер заблокирован провайдером"),
            tunnelProxy: new WebProxy(proxyServer.BaseUri),
            progress: progress,
            endpoint: $"http://127.0.0.1:{closedPort}/report",
            directTimeout: TimeSpan.FromSeconds(2),
            tunnelTimeout: TimeSpan.FromSeconds(5));

        Assert.True(result.Sent);
        Assert.True(result.ViaTunnel);
        Assert.Equal("NZ-TUN01", result.TicketId);
        Assert.Equal(1, proxyHits);
        Assert.Contains("через туннель", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(statuses, s => s.Contains("туннель", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SendAsync_does_not_retry_via_tunnel_on_rate_limit_429()
    {
        var zip = CreateReportZip("NetZapret 1.8.0");
        int hits = 0;

        await using var server = StartStubServer(async (ctx) =>
        {
            Interlocked.Increment(ref hits);
            var reply = Encoding.UTF8.GetBytes("""{"ok":false,"error":"Лимит 3 отчёта в 10 минут."}""");
            ctx.Response.StatusCode = 429;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(reply);
            ctx.Response.Close();
        });

        var result = await ReportSender.SendAsync(
            new ReportSubmission(zip, "Тест лимита"),
            tunnelProxy: new WebProxy(server.BaseUri),
            endpoint: server.Url);

        Assert.False(result.Sent);
        Assert.False(result.ViaTunnel);
        Assert.Equal(1, hits);
        Assert.Contains("Лимит 3 отчёта", result.Message);
    }

    private string CreateReportZip(string summary, string? errors = null)
    {
        var path = Path.Combine(_dir, "netzapret-report-test.zip");
        if (File.Exists(path))
            File.Delete(path);

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(zip, "summary.txt", summary);
        if (errors is not null)
            WriteEntry(zip, "errors.txt", errors);

        return path;
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static int ReserveClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static StubHttpServer StartStubServer(Func<HttpListenerContext, Task> handler) => new(handler);

    private sealed class ImmediateProgress(Action<string> onReport) : IProgress<string>
    {
        public void Report(string value) => onReport(value);
    }

    private sealed class StubHttpServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public Uri BaseUri { get; }
        public string Url => new Uri(BaseUri, "report").ToString();

        public StubHttpServer(Func<HttpListenerContext, Task> handler)
        {
            int port = ReserveClosedPort();
            BaseUri = new Uri($"http://127.0.0.1:{port}/");
            _listener.Prefixes.Add(BaseUri.ToString());
            _listener.Start();

            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        break;
                    }

                    try
                    {
                        await handler(ctx).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        try { ctx.Response.Abort(); } catch { }
                    }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { await _loop.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }
}

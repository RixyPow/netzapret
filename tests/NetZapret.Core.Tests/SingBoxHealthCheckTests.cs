using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Core;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Проверка прохода трафика и готовности <see cref="SingBoxService"/> (02.12).
/// </summary>
public sealed class SingBoxHealthCheckTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var path in _tempFiles)
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void TrafficProbeUrlsPutWatchUrlFirstWithoutIpify()
    {
        var defaults = SingBoxService.TrafficProbeUrls(Ping.Cloudflare);

        Assert.Equal(Ping.Cloudflare, defaults[0]);
        Assert.Contains(Ping.Google, defaults);
        Assert.DoesNotContain(defaults, u => u.Contains("ipify", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(defaults.Count, defaults.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var custom = SingBoxService.TrafficProbeUrls("https://example.com/ok");

        Assert.Equal("https://example.com/ok", custom[0]);
        Assert.Contains(Ping.Cloudflare, custom);
        Assert.Contains(Ping.Google, custom);
    }

    [Fact]
    public void Generate204AcceptsOnlyNoContentWhileCustomAccepts2xx()
    {
        Assert.True(SingBoxService.TrafficProbeAccepted(Ping.Cloudflare, HttpStatusCode.NoContent));
        Assert.False(SingBoxService.TrafficProbeAccepted(Ping.Cloudflare, HttpStatusCode.OK));
        Assert.False(SingBoxService.TrafficProbeAccepted(Ping.Cloudflare, HttpStatusCode.ServiceUnavailable));

        Assert.True(SingBoxService.TrafficProbeAccepted("http://www.msftconnecttest.com/connecttest.txt", HttpStatusCode.OK));
        Assert.False(SingBoxService.TrafficProbeAccepted("http://www.msftconnecttest.com/connecttest.txt", HttpStatusCode.Redirect));
        Assert.False(SingBoxService.TrafficProbeAccepted("https://example.com/ok", HttpStatusCode.Forbidden));
    }

    [Fact]
    public async Task ForeignListenerOnClashPortIsRejectedAsBroken()
    {
        // Слушатель на порту Clash API без нашего секрета (чужой процесс на 9090):
        // голый TCP-порт отвечает, но /version возвращает 401 — движок не готов.
        await using var server = StartMockHttp((requestLine, headers) =>
            "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        var config = WriteConfig(server.Port, secret: "expected-secret-123");
        var service = new SingBoxService("sing-box.exe", config, healthPort: server.Port, dnsOnly: true);

        var check = await service.CheckFunctionalAsync(CancellationToken.None);

        Assert.Equal(ServiceCheck.Broken, check);
    }

    [Fact]
    public async Task OwnClashApiWithMatchingSecretIsAcceptedAsHealthy()
    {
        const string secret = "expected-secret-456";
        await using var server = StartMockHttp((requestLine, headers) =>
        {
            if (!headers.Contains($"Authorization: Bearer {secret}", StringComparison.Ordinal))
                return "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

            if (requestLine.StartsWith("GET /version ", StringComparison.Ordinal))
                return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 18\r\nConnection: close\r\n\r\n{\"version\":\"1.14\"}";

            if (requestLine.StartsWith("GET /configs ", StringComparison.Ordinal))
                return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 15\r\nConnection: close\r\n\r\n{\"mode\":\"Rule\"}";

            return "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";
        });

        var config = WriteConfig(server.Port, secret);
        var service = new SingBoxService("sing-box.exe", config, healthPort: server.Port, dnsOnly: true);

        var check = await service.CheckFunctionalAsync(CancellationToken.None);

        Assert.Equal(ServiceCheck.Healthy, check);
    }

    [Fact]
    public void SingBoxServiceUsesExtendedReadinessAndClashTimeouts()
    {
        using var tunnel = new SingBoxService("sing-box.exe", "singbox.json", healthPort: 9090);
        using var dns = new SingBoxService("sing-box.exe", "dns.json", healthPort: 9091, dnsOnly: true);

        Assert.Equal(TimeSpan.FromSeconds(40), tunnel.ReadinessTimeout);
        Assert.Equal(TimeSpan.FromSeconds(40), dns.ReadinessTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), tunnel.ClashAliveTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), dns.ClashAliveTimeout);
    }

    [Fact]
    public async Task SlowClashApiWithinFiveSecondsIsAcceptedAsHealthy()
    {
        const string secret = "slow-secret-789";
        await using var server = StartMockHttp((requestLine, headers) =>
        {
            if (!headers.Contains($"Authorization: Bearer {secret}", StringComparison.Ordinal))
                return "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

            if (requestLine.StartsWith("GET /version ", StringComparison.Ordinal))
            {
                // Прежний 2-секундный таймаут обрывал такой ответ на перегруженной машине (NZ-CEAFDE).
                Thread.Sleep(2300);
                return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 18\r\nConnection: close\r\n\r\n{\"version\":\"1.14\"}";
            }

            if (requestLine.StartsWith("GET /configs ", StringComparison.Ordinal))
                return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 15\r\nConnection: close\r\n\r\n{\"mode\":\"Rule\"}";

            return "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";
        });

        var config = WriteConfig(server.Port, secret);
        using var service = new SingBoxService("sing-box.exe", config, healthPort: server.Port, dnsOnly: true);

        var check = await service.CheckFunctionalAsync(CancellationToken.None);

        Assert.Equal(ServiceCheck.Healthy, check);
    }

    [Fact]
    public void ReadinessTimeoutWritesDiagnosticNoteToSingBoxLog()
    {
        var logPath = Path.Combine(Path.GetTempPath(), $"nz-sb-timeout-{Guid.NewGuid():N}.log");
        _tempFiles.Add(logPath);

        using (var service = new SingBoxService("sing-box.exe", "singbox.json", healthPort: 9090))
        {
            service.OutputLogPath = logPath;
            service.NoteReadinessTimeout(TimeSpan.FromSeconds(40));
        }

        var log = File.ReadAllText(logPath);
        Assert.Contains("Clash API (127.0.0.1:9090) не ответил за 40 с", log);
    }

    private string WriteConfig(int clashPort, string secret)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nz-sb-check-{Guid.NewGuid():N}.json");
        _tempFiles.Add(path);

        File.WriteAllText(path, $$"""
            {
              "experimental": {
                "clash_api": {
                  "external_controller": "127.0.0.1:{{clashPort}}",
                  "secret": "{{secret}}"
                }
              }
            }
            """);

        return path;
    }

    private static MockHttpServer StartMockHttp(Func<string, string, string> respond) => new(respond);

    private sealed class MockHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public int Port { get; }

        public MockHttpServer(Func<string, string, string> respond)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            _loop = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    try
                    {
                        using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                        using var stream = client.GetStream();
                        var buffer = new byte[4096];
                        int read = await stream.ReadAsync(buffer, _stop.Token);
                        if (read <= 0)
                            continue;

                        var text = Encoding.ASCII.GetString(buffer, 0, read);
                        var firstEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
                        var firstLine = firstEnd >= 0 ? text[..firstEnd] : text;
                        var reply = Encoding.ASCII.GetBytes(respond(firstLine, text));
                        await stream.WriteAsync(reply, _stop.Token);
                    }
                    catch (Exception)
                    {
                        break;
                    }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(1)); }
            catch (Exception) { }
            _stop.Dispose();
        }
    }
}

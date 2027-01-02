using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Core;
using NetZapret.Proxy;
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

    /// <summary>
    /// Отчёт NZ-6AB1F0 (20.12): при <c>NZ-START-TIMEOUT</c> диагностика уточняет зависание
    /// <c>initialize interface monitor</c> и поднятый чужой VPN-туннель, а без них оставляет базовый текст.
    /// </summary>
    [Fact]
    public void ReadinessTimeoutDiagnosesSlowNetworkInitAndForeignTunnel()
    {
        var logPath = Path.Combine(Path.GetTempPath(), $"nz-sb-timeout-diag-{Guid.NewGuid():N}.log");
        _tempFiles.Add(logPath);

        using (var service = new SingBoxService("sing-box.exe", "singbox.json", healthPort: 9090))
        {
            service.OutputLogPath = logPath;
            service.ProbeForeignTunnels = _ => [new NetZapret.Core.Diagnostics.OtherTunnel("Tailscale", "Tailscale Tunnel")];
            service.ObserveOutput("WARN[0010] network: initialize interface monitor take too much time to finish!");
            service.NoteReadinessTimeout(TimeSpan.FromSeconds(40));

            Assert.NotNull(service.LastError);
            Assert.StartsWith("функциональная проверка не прошла за отведённое время", service.LastError);
            Assert.Contains(SingBoxService.ForeignTunnelConflictMarker, service.LastError);
            Assert.Contains("Tailscale (Tailscale Tunnel)", service.LastError);
            Assert.Contains("Перезагрузка", service.LastError);
        }

        var log = File.ReadAllText(logPath);
        Assert.Contains("initialize interface monitor", log);
        Assert.Contains("Tailscale (Tailscale Tunnel)", log);

        // Зависание сети без чужого туннеля: совет про адаптеры/перезагрузку есть, маркера чужого туннеля нет.
        var (slowOnlyError, slowOnlyLog) = SingBoxService.DescribeReadinessTimeout(
            9090, TimeSpan.FromSeconds(40), slowNetworkInit: true, foreignTunnels: []);
        Assert.Contains("initialize interface monitor", slowOnlyError);
        Assert.DoesNotContain(SingBoxService.ForeignTunnelConflictMarker, slowOnlyError);
        Assert.Contains("initialize interface monitor", slowOnlyLog);

        // Обычный таймаут без признаков зависания сети и чужих туннелей.
        var (plainError, _) = SingBoxService.DescribeReadinessTimeout(
            9090, TimeSpan.FromSeconds(40), slowNetworkInit: false, foreignTunnels: []);
        Assert.Equal("функциональная проверка не прошла за отведённое время", plainError);
    }

    [Fact]
    public async Task ClashApiMeasureDetailedDistinguishesServerFailureFromApiUnavailable()
    {
        const string secret = "measure-secret-1";
        await using var server = StartMockHttp((requestLine, headers) =>
        {
            if (!headers.Contains($"Authorization: Bearer {secret}", StringComparison.Ordinal))
                return "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

            if (requestLine.Contains("/proxies/ok/delay", StringComparison.Ordinal))
                return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 13\r\nConnection: close\r\n\r\n{\"delay\":145}";

            if (requestLine.Contains("/proxies/timeout/delay", StringComparison.Ordinal))
                return "HTTP/1.1 504 Gateway Timeout\r\nContent-Type: application/json\r\nContent-Length: 21\r\nConnection: close\r\n\r\n{\"message\":\"Timeout\"}";

            return "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        });

        using var api = new ClashApi($"127.0.0.1:{server.Port}", keys: new EngineKeys(secret, "u", "p"));
        using var wrongSecretApi = new ClashApi($"127.0.0.1:{server.Port}", keys: new EngineKeys("other", "u", "p"));

        var ok = await api.MeasureDetailedAsync("ok", Ping.Cloudflare, TimeSpan.FromSeconds(3), CancellationToken.None);
        var failed = await api.MeasureDetailedAsync("timeout", Ping.Cloudflare, TimeSpan.FromSeconds(3), CancellationToken.None);
        var missing = await api.MeasureDetailedAsync("missing", Ping.Cloudflare, TimeSpan.FromSeconds(3), CancellationToken.None);
        var unauthorized = await wrongSecretApi.MeasureDetailedAsync("ok", Ping.Cloudflare, TimeSpan.FromSeconds(3), CancellationToken.None);

        Assert.Equal(ClashMeasureStatus.Ok, ok.Status);
        Assert.Equal(TimeSpan.FromMilliseconds(145), ok.Delay);
        Assert.Equal(ClashMeasureStatus.ServerFailed, failed.Status);
        Assert.Null(failed.Delay);
        Assert.Equal(ClashMeasureStatus.ApiUnavailable, missing.Status);
        Assert.Equal(ClashMeasureStatus.ApiUnavailable, unauthorized.Status);

        // Останавливаем локальный Clash API — отказ сокета должен считаться ApiUnavailable, а не ServerFailed.
        await server.DisposeAsync();
        var afterStop = await api.MeasureDetailedAsync("ok", Ping.Cloudflare, TimeSpan.FromSeconds(3), CancellationToken.None);
        Assert.Equal(ClashMeasureStatus.ApiUnavailable, afterStop.Status);
        Assert.Null(afterStop.Delay);
    }

    [Fact]
    public async Task MeasureGentlyDetailedStopsQueryingAfterClashApiDrops()
    {
        const string secret = "gently-secret";
        int delayRequests = 0;
        MockHttpServer? server = null;
        server = StartMockHttp((requestLine, _) =>
        {
            if (requestLine.Contains("/delay", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref delayRequests);
                // Имитируем остановку sing-box: синхронно закрываем слушатель и рвём ответ на первом запросе.
                server!.StopListeningNow();
                return string.Empty;
            }

            return "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        });

        await using (server)
        {
            using var api = new ClashApi($"127.0.0.1:{server.Port}", keys: new EngineKeys(secret, "u", "p"));
            var servers = Enumerable.Range(1, 8).Select(i => ($"srv-{i}", "same-entry:443")).ToList();
            var results = new List<(string Tag, ClashMeasureResult Result)>();

            await api.MeasureGentlyDetailedAsync(
                servers,
                Ping.Cloudflare,
                TimeSpan.FromSeconds(2),
                (tag, result) =>
                {
                    lock (results)
                        results.Add((tag, result));
                },
                CancellationToken.None,
                perEntry: 1,
                total: 1);

            Assert.Equal(8, results.Count);
            Assert.Contains(results, r => r.Result.Status == ClashMeasureStatus.ApiUnavailable);
            // После первого ApiUnavailable цикл не должен продолжать долбить оставшиеся серверы.
            Assert.True(delayRequests <= 2, $"Ожидалось не более 2 HTTP-запросов до остановки, было {delayRequests}");
        }
    }

    [Fact]
    public async Task PickOneByOneAbortsWithoutPoisoningHealthCacheWhenClashApiStops()
    {
        // Сценарий отчёта NZ-4B40E9 (17.12): первый сервер реально не ответил (504),
        // затем sing-box остановился и Clash API перестал слушать. Оставшиеся 10 серверов
        // не должны получить ложные промахи в server-health.json.
        const string secret = "pick-secret";
        var healthPath = Path.Combine(Path.GetTempPath(), $"nz-health-pick-{Guid.NewGuid():N}.json");
        _tempFiles.Add(healthPath);

        MockHttpServer? server = null;
        server = StartMockHttp((requestLine, headers) =>
        {
            if (!headers.Contains($"Authorization: Bearer {secret}", StringComparison.Ordinal))
                return "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

            if (requestLine.StartsWith("GET /proxies/auto-latency ", StringComparison.Ordinal))
            {
                const string body = "{\"all\":[\"srv-1\",\"srv-2\",\"srv-3\",\"srv-4\",\"srv-5\",\"srv-6\",\"srv-7\",\"srv-8\",\"srv-9\",\"srv-10\",\"srv-11\"]}";
                return $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
            }

            if (requestLine.Contains("/proxies/srv-1/delay", StringComparison.Ordinal))
                return "HTTP/1.1 504 Gateway Timeout\r\nContent-Type: application/json\r\nContent-Length: 21\r\nConnection: close\r\n\r\n{\"message\":\"Timeout\"}";

            // На втором сервере имитируем остановку sing-box — рвём сокет и гасим слушатель.
            server!.StopListeningNow();
            return string.Empty;
        });

        await using (server)
        {
            var config = WriteConfig(server.Port, secret);
            bool refreshCalled = false;
            using var service = new SingBoxService("sing-box.exe", config, healthPort: server.Port)
            {
                HealthCachePath = healthPath,
                NetworkUp = () => true,
                NoLiveExitsAsync = _ =>
                {
                    refreshCalled = true;
                    return Task.CompletedTask;
                },
            };

            using var api = new ClashApi($"127.0.0.1:{server.Port}", keys: new EngineKeys(secret, "u", "p"));
            var outcome = await service.PickOneByOneAsync(api, CancellationToken.None, notifyNoLive: true);

            Assert.True(outcome.Aborted);
            Assert.Null(outcome.Tag);
            Assert.False(refreshCalled);

            var cache = ServerHealthCache.Load(healthPath);
            // Реальный промах до остановки (srv-1) учтён, а srv-2..srv-11 не отравлены.
            Assert.NotNull(cache.Find("srv-1"));
            Assert.Equal(1, cache.Find("srv-1")!.Failures);
            for (int i = 2; i <= 11; i++)
                Assert.Null(cache.Find($"srv-{i}"));
        }
    }

    [Fact]
    public async Task SupervisedServiceInvokesOnStoppingBeforeGentleStop()
    {
        var events = new List<string>();
        using var service = new OrderProbeService(events);

        await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(["OnStopping", "StopGently", "OnStopped"], events);
    }

    private sealed class OrderProbeService(List<string> events) : SupervisedService
    {
        public override string Name => "order-probe";
        public override IReadOnlyList<string> EngineProcessNames => [];
        public override string? ValidatePrerequisites() => null;
        public override Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken) =>
            Task.FromResult(ServiceCheck.Healthy);

        protected override ProcessStartInfo BuildStartInfo()
        {
            // На Windows держим процесс через ping.exe, на Unix — через нативный /bin/sleep.
            if (!OperatingSystem.IsWindows())
            {
                var unix = new ProcessStartInfo("/bin/sleep")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                unix.ArgumentList.Add("600");
                return unix;
            }

            var info = new ProcessStartInfo("ping.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("-n");
            info.ArgumentList.Add("600");
            info.ArgumentList.Add("127.0.0.1");
            return info;
        }

        protected override void OnStopping() => events.Add("OnStopping");

        protected override Task<ConsoleInterrupt.StopResult> StopGentlyDetailedAsync(
            Process process, CancellationToken cancellationToken)
        {
            events.Add("StopGently");
            return Task.FromResult(new ConsoleInterrupt.StopResult(false, "probe", 0));
        }

        protected override void OnStopped() => events.Add("OnStopped");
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
        private int _disposed;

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
                        var replyText = respond(firstLine, text);
                        if (replyText.Length == 0)
                            continue;

                        var reply = Encoding.ASCII.GetBytes(replyText);
                        await stream.WriteAsync(reply, _stop.Token);
                    }
                    catch (Exception)
                    {
                        break;
                    }
                }
            });
        }

        public void StopListeningNow()
        {
            try { _stop.Cancel(); }
            catch (ObjectDisposedException) { }
            try { _listener.Stop(); }
            catch (Exception) { }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            StopListeningNow();
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(1)); }
            catch (Exception) { }
            _stop.Dispose();
        }
    }
}

using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Проверка сервера и определение внешнего адреса — разные вопросы.
/// </summary>
/// <remarks>
/// Смешение стоило дорого: провайдер перекрыл службы определения адреса,
/// и проверка стала показывать ноль рабочих серверов из четырнадцати
/// при полностью живом VPN. Замер через Clash API работающего движка
/// это подтвердил — generate_204 отвечал через каждый сервер.
/// </remarks>
public sealed class ProbeResultTests
{
    [Fact]
    public async Task OneBrokenServerDoesNotLoseTheOthers()
    {
        // Регрессия: отмена по бюджету времени уходила наружу и роняла
        // Task.WhenAll, так что из четырнадцати серверов до отчёта доходило
        // восемь — молча, с кодом возврата 0. Здесь то же самое достигается
        // заведомо нерабочим движком: важно, что результат приходит на каждый
        // сервер, а не что именно в нём написано.
        var servers = Enumerable.Range(1, 6)
            .Select(i => new NetZapret.Subscriptions.ProxyServer
            {
                Protocol = NetZapret.Subscriptions.ProxyProtocol.Trojan,
                Tag = $"сервер-{i}",
                Host = "example.invalid",
                Port = 443,
                Credential = "PLACEHOLDER",
            })
            .ToList();

        var probe = new ProxyProbe(Path.Combine(Path.GetTempPath(), "нет-такого-sing-box.exe"));

        var results = await probe.RunManyAsync(
            servers,
            new ProbeOptions
            {
                WorkDirectory = Path.Combine(Path.GetTempPath(), $"netzapret-probe-{Guid.NewGuid():N}"),
                StartupTimeout = TimeSpan.FromMilliseconds(200),
                TotalTimeout = TimeSpan.FromSeconds(2),
            },
            onResult: null,
            CancellationToken.None);

        Assert.Equal(servers.Count, results.Count);
        Assert.All(results, r => Assert.False(r.Success));
        Assert.Equal(
            servers.Select(s => s.Tag).OrderBy(t => t),
            results.Select(r => r.ServerTag).OrderBy(t => t));
    }

    [Fact]
    public void ConnectivityAddressesAreLightweight()
    {
        // Вопрос «доходит ли трафик» не должен зависеть от живости
        // стороннего сервиса, поэтому адреса отдают пустой ответ.
        var options = new ProbeOptions();

        Assert.NotEmpty(options.ConnectivityUrls);
        Assert.All(options.ConnectivityUrls, url =>
            Assert.True(
                url.Contains("generate_204", StringComparison.OrdinalIgnoreCase)
                || url.Contains("connecttest", StringComparison.OrdinalIgnoreCase),
                $"{url} не выглядит лёгкой проверкой связности"));
    }

    [Fact]
    public void SortingPutsWorkingServersFirstThenByLatency()
    {
        var results = new[]
        {
            new ProbeResult { ServerTag = "мёртвый", Success = false },
            new ProbeResult { ServerTag = "медленный", Success = true, Latency = TimeSpan.FromMilliseconds(1296) },
            new ProbeResult { ServerTag = "быстрый", Success = true, Latency = TimeSpan.FromMilliseconds(97) },
        };

        var sorted = results
            .OrderBy(r => r.Success ? 0 : 1)
            .ThenBy(r => r.Latency ?? TimeSpan.MaxValue)
            .Select(r => r.ServerTag)
            .ToArray();

        Assert.Equal(["быстрый", "медленный", "мёртвый"], sorted);
    }

    [Fact]
    public void UnprobedServersSortAfterWorkingOnes()
    {
        // Непроверенный сервер не мёртв, но и не подтверждён — вперёд
        // подтверждённых его пускать нельзя.
        var results = new[]
        {
            new ProbeResult { ServerTag = "непроверенный", Success = false, Latency = null },
            new ProbeResult { ServerTag = "живой", Success = true, Latency = TimeSpan.FromMilliseconds(500) },
        };

        var first = results
            .OrderBy(r => r.Success ? 0 : 1)
            .ThenBy(r => r.Latency ?? TimeSpan.MaxValue)
            .First();

        Assert.Equal("живой", first.ServerTag);
    }

    [Fact]
    public void ProbeOptions_UsesEphemeralOsPortByDefault()
    {
        Assert.Equal(0, new ProbeOptions().ListenPort);
    }

    [Fact]
    public void ProbePortPool_ConcurrentAcquiresReturnDistinctPortsAndReleaseOnDispose()
    {
        var pool = new ProbePortPool();
        var leases = new List<ProbePortPool.Lease>();

        try
        {
            for (int i = 0; i < 16; i++)
                leases.Add(pool.Acquire(preferredPort: 0));

            var ports = leases.Select(l => l.Port).ToList();
            Assert.Equal(16, ports.Distinct().Count());
            Assert.All(ports, p =>
            {
                Assert.InRange(p, 1, 65535);
                Assert.NotEqual(SingBoxOptions.DefaultHealthPort, p);
                Assert.NotEqual(TunnelStatus.DefaultClashPort, p);
            });
        }
        finally
        {
            foreach (var lease in leases)
                lease.Dispose();
        }
    }

    [Fact]
    public void ProbePortPool_SamePreferredPortForConcurrentProbesSeparatesThem()
    {
        var pool = new ProbePortPool();
        int nextCandidate = 41000;

        using var first = pool.Acquire(preferredPort: 21080, isFree: _ => true, allocate: () => nextCandidate++);
        using var second = pool.Acquire(preferredPort: 21080, isFree: _ => true, allocate: () => nextCandidate++);

        Assert.Equal(21080, first.Port);
        Assert.Equal(41000, second.Port);

        first.Dispose();
        first.Dispose();

        using var reused = pool.Acquire(preferredPort: 21080, isFree: _ => true, allocate: () => nextCandidate++);
        Assert.Equal(21080, reused.Port);
    }

    [Fact]
    public void ProbePortPool_BusyPreferredPortFallsBackToFreePort()
    {
        var pool = new ProbePortPool();

        using var lease = pool.Acquire(
            preferredPort: 21080,
            isFree: p => p != 21080,
            allocate: () => 42001);

        Assert.Equal(42001, lease.Port);
    }

    [Fact]
    public async Task SingBoxRunner_WaitForReady_ReturnsFalseWhenProcessExitsDuringPortCheck()
    {
        // Регрессия NZ-F03E89: если порт уже занят чужим процессом, TCP-подключение к нему
        // проходит, но наш процесс к этому моменту уже завершился — готовность обязана быть false.
        int aliveCalls = 0;
        bool ready = await SingBoxRunner.WaitForReadyAsync(
            isAlive: () => ++aliveCalls == 1,
            isPortAccepting: _ => Task.FromResult(true),
            timeout: TimeSpan.FromSeconds(2),
            pollInterval: TimeSpan.FromMilliseconds(10),
            CancellationToken.None);

        Assert.False(ready);
        Assert.Equal(2, aliveCalls);
    }

    [Fact]
    public async Task SingBoxRunner_WaitForReady_ReturnsTrueWhenProcessStaysAlive()
    {
        int probes = 0;
        bool ready = await SingBoxRunner.WaitForReadyAsync(
            isAlive: () => true,
            isPortAccepting: _ => Task.FromResult(++probes >= 2),
            timeout: TimeSpan.FromSeconds(2),
            pollInterval: TimeSpan.FromMilliseconds(5),
            CancellationToken.None);

        Assert.True(ready);
        Assert.Equal(2, probes);
    }

    [Fact]
    public void AppendFailureSummary_WritesDiagnosticLineToEmptyLogWithoutTriggeringRealityRefusal()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"netzapret-probe-summary-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var logPath = Path.Combine(dir, "probe-test-45123.log");

        try
        {
            ProxyProbe.AppendFailureSummary(
                logPath,
                TimeSpan.FromMilliseconds(9012),
                port: 45123,
                NetZapret.Core.TlsFragment.Packets,
                isReality: true,
                realityMlkem: false,
                error: "превышен бюджет времени");

            var text = File.ReadAllText(logPath);
            Assert.Contains("[пробник ", text);
            Assert.Contains("отказ за 9012 мс", text);
            Assert.Contains("порт 45123", text);
            Assert.Contains("fragment=Packets", text);
            Assert.Contains("mlkem=нет", text);
            Assert.Contains("превышен бюджет времени", text);

            // Диагностическая строка пробника не должна ложно срабатывать как отказ REALITY.
            Assert.False(RealityRefusal.LooksLikeMlkemRefusal(text));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ExitingProbeBinaryWritesFailureSummaryAndUniquePortLogs()
    {
        var exe = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "where.exe")
            : "/bin/false";

        if (!File.Exists(exe))
            return;

        var workDir = Path.Combine(Path.GetTempPath(), $"netzapret-probe-exit-{Guid.NewGuid():N}");
        var servers = new[]
        {
            new NetZapret.Subscriptions.ProxyServer
            {
                Protocol = NetZapret.Subscriptions.ProxyProtocol.Vless,
                Tag = "Тест-1",
                Host = "203.0.113.10",
                Port = 443,
                Credential = "11111111-2222-3333-4444-555555555555",
                Security = "reality",
                RealityPublicKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            },
            new NetZapret.Subscriptions.ProxyServer
            {
                Protocol = NetZapret.Subscriptions.ProxyProtocol.Vless,
                Tag = "Тест-2",
                Host = "203.0.113.11",
                Port = 443,
                Credential = "11111111-2222-3333-4444-555555555555",
                Security = "reality",
                RealityPublicKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            },
        };

        try
        {
            var probe = new ProxyProbe(exe);
            var results = await probe.RunManyAsync(
                servers,
                new ProbeOptions
                {
                    WorkDirectory = workDir,
                    StartupTimeout = TimeSpan.FromSeconds(2),
                    TotalTimeout = TimeSpan.FromSeconds(4),
                    Fragment = NetZapret.Core.TlsFragment.Packets,
                },
                onResult: null,
                CancellationToken.None);

            Assert.Equal(2, results.Count);
            Assert.All(results, r =>
            {
                Assert.False(r.Success);
                Assert.False(string.IsNullOrEmpty(r.LogPath));
                Assert.True(File.Exists(r.LogPath));
                var content = File.ReadAllText(r.LogPath!);
                Assert.Contains("[пробник ", content);
                Assert.Contains("fragment=Packets", content);
                Assert.Contains("mlkem=нет", content);
                Assert.Contains("sing-box завершился с кодом", content);
            });

            // Конфиги с ключами должны быть удалены, а имена журналов — с разными портами.
            Assert.Empty(Directory.GetFiles(workDir, "*.json"));
            Assert.Equal(2, results.Select(r => Path.GetFileName(r.LogPath!)).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
        finally
        {
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
        }
    }
}

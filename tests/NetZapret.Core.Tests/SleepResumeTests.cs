using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Поведение супервизора и <see cref="SingBoxService"/> при уходе Windows в сон / Modern Standby,
/// пробуждении и кратковременных провалах DNS (инцидент 10.12).
/// </summary>
public sealed class SleepResumeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"netzapret-sleep-{Guid.NewGuid():N}");

    public SleepResumeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void PowerResumeWatcher_RegistersAndDisposesCleanlyOnWindows()
    {
        using var watcher = new PowerResumeWatcher(registerNative: true);

        if (OperatingSystem.IsWindows())
            Assert.True(watcher.IsRegistered);

        Assert.False(watcher.IsSuspended);

        // Повторный Dispose безопасен.
        watcher.Dispose();
        Assert.False(watcher.IsRegistered);
    }

    [Fact]
    public void PowerResumeWatcher_TracksSuspendAndResumeEvents()
    {
        int resumed = 0;
        using var watcher = new PowerResumeWatcher(() => Interlocked.Increment(ref resumed), registerNative: false);

        watcher.NotifyPowerEvent(PowerResumeWatcher.PbtApmSuspend);
        Assert.True(watcher.IsSuspended);
        Assert.Equal(1, watcher.SuspendGeneration);
        Assert.Equal(0, resumed);

        watcher.NotifyPowerEvent(PowerResumeWatcher.PbtApmResumeAutomatic);
        Assert.False(watcher.IsSuspended);
        Assert.Equal(1, watcher.ResumeGeneration);
        Assert.Equal(1, resumed);

        watcher.NotifyPowerEvent(PowerResumeWatcher.PbtApmResumeSuspend);
        Assert.False(watcher.IsSuspended);
        Assert.Equal(2, watcher.ResumeGeneration);
        Assert.Equal(2, resumed);
    }

    [Fact]
    public async Task ClashApi_CloseAllConnections_SendsDeleteWithBearerSecret()
    {
        const string secret = "clash-secret-sleep";
        string? seenRequestLine = null;
        string? seenHeaders = null;

        await using var server = new MockHttpServer((line, headers) =>
        {
            seenRequestLine = line;
            seenHeaders = headers;

            return headers.Contains($"Authorization: Bearer {secret}", StringComparison.Ordinal)
                ? "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"
                : "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        });

        using var okApi = new ClashApi($"127.0.0.1:{server.Port}", keys: new EngineKeys(secret, "", ""));
        Assert.True(await okApi.CloseAllConnectionsAsync(CancellationToken.None));
        Assert.StartsWith("DELETE /connections ", seenRequestLine, StringComparison.Ordinal);
        Assert.Contains($"Authorization: Bearer {secret}", seenHeaders, StringComparison.Ordinal);

        using var badApi = new ClashApi($"127.0.0.1:{server.Port}", keys: new EngineKeys("wrong", "", ""));
        Assert.False(await badApi.CloseAllConnectionsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ProcessSupervisor_PausesChecksDuringSuspendAndCoalescesResumeEvents()
    {
        var service = new ResumeFakeService();
        var options = new SupervisorOptions
        {
            CheckInterval = TimeSpan.FromMilliseconds(50),
            ReadinessTimeout = TimeSpan.FromSeconds(10),
            ResumeSettleDelay = TimeSpan.Zero,
            ResumeCoalesceWindow = TimeSpan.FromSeconds(10),
            RegisterPowerNotifications = false,
            LogNetworkChanges = false,
            StatePath = Path.Combine(_dir, "state-suspend.json"),
            LogPath = Path.Combine(_dir, "sup-suspend.log"),
        };

        var supervisor = new ProcessSupervisor([service], options);
        using var cts = new CancellationTokenSource();
        var run = supervisor.RunAsync(cts.Token);

        await WaitForStateAsync(options.StatePath, s => s.Health == ServiceHealth.Healthy, "служба поднялась");

        // Переводим систему в сон и сразу имитируем «мёртвый выход» (как в Modern Standby).
        supervisor.SimulatePowerEvent(PowerResumeWatcher.PbtApmSuspend);
        service.Answer = ServiceCheck.UpstreamDown;
        await Task.Delay(120);
        int checksAfterSuspend = Volatile.Read(ref service.Checks);
        await Task.Delay(220);

        // Во сне проверки не идут, и служба не переходит в Degraded.
        Assert.Equal(checksAfterSuspend, Volatile.Read(ref service.Checks));
        var duringSleep = SupervisorState.Load(options.StatePath)?.Services.FirstOrDefault();
        Assert.NotNull(duringSleep);
        Assert.Equal(ServiceHealth.Healthy, duringSleep!.Health);

        // Пробуждение двумя подряд событиями Windows (AUTOMATIC + SUSPEND) склеивается в один сброс.
        service.Answer = ServiceCheck.Healthy;
        supervisor.SimulatePowerEvent(PowerResumeWatcher.PbtApmResumeAutomatic);
        await Task.Delay(20);
        supervisor.SimulatePowerEvent(PowerResumeWatcher.PbtApmResumeSuspend);

        await WaitUntilAsync(() => Volatile.Read(ref service.ResumeCalls) >= 1 && Volatile.Read(ref service.Checks) > checksAfterSuspend,
            "обработка пробуждения");

        await Task.Delay(150);
        Assert.Equal(1, Volatile.Read(ref service.ResumeCalls));

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ProcessSupervisor_DetectsWallClockSleepJumpAndCallsResume()
    {
        var service = new ResumeFakeService();
        var now = new DateTimeOffset(2026, 12, 10, 13, 0, 0, TimeSpan.Zero);
        int ticks = 0;

        var options = new SupervisorOptions
        {
            CheckInterval = TimeSpan.FromMilliseconds(40),
            ReadinessTimeout = TimeSpan.FromSeconds(10),
            ResumeSettleDelay = TimeSpan.Zero,
            SleepJumpThreshold = TimeSpan.FromSeconds(30),
            RegisterPowerNotifications = false,
            LogNetworkChanges = false,
            UtcNow = () => now,
            DelayAsync = async (d, ct) =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
                // На втором тике имитируем 2-минутный скачок системных часов (сон без события ОС).
                now = Interlocked.Increment(ref ticks) == 2 ? now.AddMinutes(2) : now.AddMilliseconds(40);
            },
            StatePath = Path.Combine(_dir, "state-jump.json"),
            LogPath = Path.Combine(_dir, "sup-jump.log"),
        };

        var supervisor = new ProcessSupervisor([service], options);
        using var cts = new CancellationTokenSource();
        var run = supervisor.RunAsync(cts.Token);

        await WaitUntilAsync(() => Volatile.Read(ref service.ResumeCalls) >= 1, "вызов OnSystemResumeAsync по скачку часов");

        Assert.Equal(1, Volatile.Read(ref service.ResumeCalls));

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task SingBoxService_SingleTotalDnsFailureDoesNotTriggerDnsDownUntilSecondCheck()
    {
        const string secret = "dns-debounce-secret";
        await using var clash = StartClashMock(secret);
        var config = WriteDnsConfig(clash.Port, secret);

        bool primaryOk = false;
        bool tcpOk = false;
        bool spareOk = false;
        int primaryProbes = 0;

        using var service = new SingBoxService("sing-box.exe", config, healthPort: clash.Port, dnsOnly: true, trafficCheckEvery: 6)
        {
            NetworkUp = () => true,
            ProbePrimaryDnsAsync = _ => { primaryProbes++; return Task.FromResult(primaryOk); },
            ProbeTcpDnsAsync = _ => Task.FromResult(tcpOk),
            ProbeSpareDnsAsync = _ => Task.FromResult(spareOk),
        };

        // 1-й провал всех прямых ступеней — разовый сбой Wi-Fi/Modern Standby: DnsDown ещё false.
        Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));
        Assert.Equal(1, primaryProbes);
        Assert.False(service.DnsDown);
        Assert.Null(service.DnsNotice);

        // Следующий тик перепроверяет сразу (не ждёт 6 тиков = 30 с), и при ответе сбой прощён.
        primaryOk = true;
        Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));
        Assert.Equal(2, primaryProbes);
        Assert.False(service.DnsDown);

        // Теперь настоящий отказ: 3 подряд провала всех ступеней переводят в DnsDown
        // (1-й и 2-й промахи перепроверяются ускоренно, но короткую просадку ~15–20 с не превращают в DnsDown).
        primaryOk = false;
        // Добираем до очередного планового тика (счётчик дойдёт до 6).
        for (int i = 0; i < 5 && primaryProbes < 3; i++)
            await service.CheckFunctionalAsync(CancellationToken.None);

        Assert.Equal(3, primaryProbes);
        Assert.False(service.DnsDown); // 1-й провал

        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.Equal(4, primaryProbes); // 2-й провал сразу на следующем тике
        Assert.False(service.DnsDown);

        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.Equal(5, primaryProbes); // 3-й провал подтверждает DnsDown
        Assert.True(service.DnsDown);
        Assert.NotNull(service.DnsNotice);
        Assert.Contains("1.1.1.2", service.DnsNotice, StringComparison.Ordinal);
        Assert.Contains("8.8.4.4", service.DnsNotice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SingBoxService_DnsDownRecoversOnFirstAnswerWhileSpareRequiresTwo()
    {
        const string secret = "dns-recover-secret";
        await using var clash = StartClashMock(secret);
        var config = WriteDnsConfig(clash.Port, secret);

        bool primaryOk = false;
        bool spareOk = false;

        using var service = new SingBoxService("sing-box.exe", config, healthPort: clash.Port, dnsOnly: true, trafficCheckEvery: 6)
        {
            NetworkUp = () => true,
            ProbePrimaryDnsAsync = _ => Task.FromResult(primaryOk),
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(spareOk),
        };

        // Три подряд полных провала → DnsDown = true.
        await service.CheckFunctionalAsync(CancellationToken.None);
        await service.CheckFunctionalAsync(CancellationToken.None);
        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.True(service.DnsDown);

        // Из DnsDown — мгновенный выход с ПЕРВОГО ответа (а не через 2×30 с = 60 с).
        // При DnsDown ускоренный опрос идёт каждые 2 тика.
        primaryOk = true;
        await service.CheckFunctionalAsync(CancellationToken.None);
        if (service.DnsDown)
            await service.CheckFunctionalAsync(CancellationToken.None);

        Assert.False(service.DnsDown);
        Assert.Null(service.DnsNotice);

        // А вот при переходе на РАБОЧИЙ запасной — возврат на основной по-прежнему требует 2 ответа подряд.
        primaryOk = false;
        spareOk = true;
        for (int i = 0; i < 6 && service.DnsNotice is null; i++)
            await service.CheckFunctionalAsync(CancellationToken.None);

        Assert.False(service.DnsDown);
        Assert.Contains("запасного", service.DnsNotice!, StringComparison.Ordinal);

        // 1-й ответ основного при живом запасном — ещё остаёмся на запасном.
        primaryOk = true;
        for (int i = 0; i < 6; i++)
            await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.Contains("запасного", service.DnsNotice!, StringComparison.Ordinal);

        // 2-й ответ основного — возвращаемся на прямой DoH.
        for (int i = 0; i < 6 && service.DnsNotice is not null; i++)
            await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.Null(service.DnsNotice);
    }

    [Fact]
    public async Task SingBoxService_OnSystemResume_ClosesConnectionsClearsDnsDownAndProtectsWakeWindow()
    {
        const string secret = "resume-secret";
        int deleteConnectionsCalls = 0;
        await using var clash = StartClashMock(secret, onDeleteConnections: () => Interlocked.Increment(ref deleteConnectionsCalls));

        using var trafficDummy = new TcpListener(IPAddress.Loopback, 0);
        trafficDummy.Start();
        int trafficPort = ((IPEndPoint)trafficDummy.LocalEndpoint).Port;

        var config = WriteDnsConfig(clash.Port, secret);

        long fakeTicks = 100_000;
        bool primaryDnsOk = false;
        bool trafficOk = false;
        int trafficProbes = 0;

        using var service = new SingBoxService(
            "sing-box.exe",
            config,
            healthPort: clash.Port,
            trafficPort: trafficPort,
            trafficCheckEvery: 6,
            bypassWhenDead: false,
            exitCheckSeconds: 0)
        {
            NetworkUp = () => true,
            TickCount64 = () => fakeTicks,
            ResumeGrace = TimeSpan.FromSeconds(30),
            ProbePrimaryDnsAsync = _ => Task.FromResult(primaryDnsOk),
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(false),
            ProbeTrafficAsync = (_, _) => { trafficProbes++; return Task.FromResult(trafficOk); },
        };
        service.MarkWarmForTest();

        // Доводим до «до-сонного» состояния: DnsDown = true и UpstreamDown.
        for (int i = 0; i < 6; i++)
            await service.CheckFunctionalAsync(CancellationToken.None);

        Assert.True(service.DnsDown);
        Assert.NotNull(service.LastError);

        // Выход из сна: DELETE /connections, сброс залипшего DnsDown и окно восстановления.
        await service.OnSystemResumeAsync(CancellationToken.None);

        Assert.Equal(1, deleteConnectionsCalls);
        Assert.False(service.DnsDown);
        Assert.Null(service.DnsNotice);
        Assert.Null(service.LastError);

        // В первые секунды после пробуждения транспорт ещё переподключается (trafficOk = false):
        // трафик проверяется на каждом тике, но ложного UpstreamDown и DnsDown нет.
        int probesBefore = trafficProbes;
        Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));
        Assert.Equal(probesBefore + 1, trafficProbes);
        Assert.False(service.DnsDown);

        fakeTicks += 5_000;
        Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));
        Assert.Equal(probesBefore + 2, trafficProbes);
        Assert.False(service.DnsDown);

        // Как только трафик и DNS ответили — окно восстановления закрывается досрочно,
        // и возвращается обычный редкий шаг (раз в 6 тиков).
        trafficOk = true;
        primaryDnsOk = true;
        fakeTicks += 5_000;
        Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));
        int probesAfterRecovery = trafficProbes;
        Assert.Equal(probesBefore + 3, probesAfterRecovery);

        // Следующий тик не бьёт health-in повторно — вернулся штатный интервал.
        fakeTicks += 5_000;
        Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));
        Assert.Equal(probesAfterRecovery, trafficProbes);

        // Если после нового пробуждения окно истекло, а трафик так и не ожил — честно уходим в UpstreamDown.
        trafficOk = false;
        await service.OnSystemResumeAsync(CancellationToken.None);
        Assert.Equal(2, deleteConnectionsCalls);

        fakeTicks += 35_000;
        Assert.Equal(ServiceCheck.UpstreamDown, await service.CheckFunctionalAsync(CancellationToken.None));
        Assert.NotNull(service.LastError);
    }

    /// <summary>
    /// Отчёт NZ-CB0469 (12.12): при двух подряд отказах DNS из-за WSAEACCES / 10013
    /// (Cloudflare WARP / брандмауэр / WFP) DnsNotice сразу содержит [NZ-FW-BLOCKED],
    /// а при восстановлении сбрасывается.
    /// </summary>
    [Fact]
    public async Task FirewallBlockedDnsProbeSetsNzFwBlockedNoticeAndClearsOnRecovery()
    {
        const string secret = "fw-secret";
        await using var clash = StartClashMock(secret);
        var config = WriteDnsConfig(clash.Port, secret);

        bool blocked = true;
        bool ok = false;

        using var service = new SingBoxService(
            "sing-box.exe",
            config,
            healthPort: clash.Port,
            trafficCheckEvery: 6,
            dnsOnly: true,
            exitCheckSeconds: 0)
        {
            NetworkUp = () => true,
            ProbePrimaryDnsDetailedAsync = _ => Task.FromResult((ok, blocked)),
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(false),
        };
        service.MarkWarmForTest();

        // Первые два провала — выжидаем подтверждение; третий — фиксируем DnsDown с [NZ-FW-BLOCKED].
        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.False(service.DnsDown);

        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.False(service.DnsDown);

        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.True(service.DnsDown);
        Assert.NotNull(service.DnsNotice);
        Assert.Contains(DnsLadder.FirewallBlockedCode, service.DnsNotice);
        Assert.Contains("Cloudflare WARP", service.DnsNotice);

        // Сторонний VPN выключили — DNS снова отвечает, флаг и текст очищаются.
        blocked = false;
        ok = true;
        await service.CheckFunctionalAsync(CancellationToken.None);
        await service.CheckFunctionalAsync(CancellationToken.None);

        Assert.False(service.DnsDown);
        Assert.Null(service.DnsNotice);
    }

    /// <summary>
    /// Заметки надзора в журнале движка пишутся с датой и временем (<c>[супервизор ГГГГ-ММ-ДД ЧЧ:ММ:СС]</c>),
    /// а переключения DNS и DnsDown дописывают короткую причину пробы (CERT / TIMEOUT) в журнал,
    /// не засоряя текст карточки <c>DnsNotice</c> (отчёт NZ-2C3C98, 14.12).
    /// </summary>
    [Fact]
    public async Task DnsProbeFailureReasonAndTimestampWrittenToServiceLog()
    {
        const string secret = "dns-log-secret";
        await using var clash = StartClashMock(secret);
        var config = WriteDnsConfig(clash.Port, secret);

        bool tcpOk = true;
        var primary = new DnsUpstream.DirectProbeResult(false, false, DnsSurvey.CertError);
        var spare = new DnsUpstream.DirectProbeResult(false, false, "TIMEOUT");

        var logPath = Path.Combine(_dir, $"singbox-dns-{Guid.NewGuid():N}.log");
        using (var service = new SingBoxService(
            "sing-box.exe",
            config,
            healthPort: clash.Port,
            trafficCheckEvery: 1,
            dnsOnly: true,
            exitCheckSeconds: 0)
        {
            OutputLogPath = logPath,
            NetworkUp = () => true,
            ProbePrimaryDnsReasonAsync = _ => Task.FromResult(primary),
            ProbeTcpDnsAsync = _ => Task.FromResult(tcpOk),
            ProbeSpareDnsReasonAsync = _ => Task.FromResult(spare),
        })
        {
            service.MarkWarmForTest();

            // Шаг 1: DoH упал с CERT, TCP отвечает -> в журнале метка времени и "(проба: CERT)".
            await service.CheckFunctionalAsync(CancellationToken.None);
            Assert.DoesNotContain("(проба: CERT)", service.DnsNotice ?? string.Empty);

            // Шаг 2: отваливаются и TCP, и запасной (TIMEOUT) — три проверки подряд -> DnsDown с обеими причинами.
            tcpOk = false;
            await service.CheckFunctionalAsync(CancellationToken.None);
            await service.CheckFunctionalAsync(CancellationToken.None);
            await service.CheckFunctionalAsync(CancellationToken.None);
            Assert.True(service.DnsDown);
        }

        var logged = File.ReadAllLines(logPath);
        var tcpLine = Assert.Single(logged, l => l.Contains("не отвечает по DoH", StringComparison.Ordinal));
        Assert.Matches(@"^\[супервизор \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\] DNS: ", tcpLine);
        Assert.Contains("(проба: CERT)", tcpLine);

        var downLine = Assert.Single(logged, l => l.Contains("запасной", StringComparison.Ordinal));
        Assert.Matches(@"^\[супервизор \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\] DNS: ", downLine);
        Assert.Contains("(основной: CERT, запасной: TIMEOUT)", downLine);
    }

    /// <summary>
    /// В <c>supervisor.log</c> фиксируются время начала/длительность сна при пробуждении и
    /// переходы состояния физического сетевого адаптера без утечки IP-адресов и с защитой от спама.
    /// </summary>
    [Fact]
    public async Task ProcessSupervisor_LogsSleepDurationAndDebouncedNetworkChanges()
    {
        using var watcher = new PowerResumeWatcher(registerNative: false);
        Assert.Null(watcher.LastSuspendAtUtc);
        watcher.NotifyPowerEvent(PowerResumeWatcher.PbtApmSuspend);
        Assert.NotNull(watcher.LastSuspendAtUtc);
        var taken = watcher.TakeLastSuspendAtUtc();
        Assert.NotNull(taken);
        Assert.Null(watcher.TakeLastSuspendAtUtc());

        var now = new DateTimeOffset(2026, 12, 14, 10, 30, 0, TimeSpan.Zero);
        var withSuspend = ProcessSupervisor.FormatResumeMessage(now - TimeSpan.FromMinutes(12), null, now);
        Assert.Contains("выход из спящего режима", withSuspend);
        Assert.Contains("сон с ", withSuspend);
        Assert.Contains("~12 мин", withSuspend);

        var withGap = ProcessSupervisor.FormatResumeMessage(null, TimeSpan.FromMinutes(75), now);
        Assert.Contains("пауза ~1 ч 15 мин", withGap);

        var eth = new NetZapret.Core.PhysicalNetwork.PrimaryNetworkState(14, "Ethernet", 111);
        var ethNewDhcp = new NetZapret.Core.PhysicalNetwork.PrimaryNetworkState(14, "Ethernet", 222);
        var wifi = new NetZapret.Core.PhysicalNetwork.PrimaryNetworkState(7, "Wi-Fi", 333);

        Assert.Null(ProcessSupervisor.FormatNetworkTransition(eth, eth));
        Assert.Contains("пропал выход в сеть (был адаптер Ethernet)", ProcessSupervisor.FormatNetworkTransition(eth, null));
        Assert.Contains("выход в сеть появился (адаптер Wi-Fi)", ProcessSupervisor.FormatNetworkTransition(null, wifi));
        Assert.Contains("Ethernet → Wi-Fi", ProcessSupervisor.FormatNetworkTransition(eth, wifi));
        Assert.Contains("сетевые параметры на адаптере Ethernet", ProcessSupervisor.FormatNetworkTransition(eth, ethNewDhcp));

        // Живой цикл супервизора: смена сети offline -> Wi-Fi попадает в supervisor.log.
        var service = new ResumeFakeService();
        NetZapret.Core.PhysicalNetwork.PrimaryNetworkState? currentNet = eth;
        int baselineReads = 0;
        var events = new List<string>();
        var options = new SupervisorOptions
        {
            CheckInterval = TimeSpan.FromMilliseconds(30),
            ReadinessTimeout = TimeSpan.FromSeconds(10),
            ResumeSettleDelay = TimeSpan.Zero,
            RegisterPowerNotifications = false,
            LogNetworkChanges = true,
            NetworkChangeDebounce = TimeSpan.Zero,
            ReadPrimaryNetwork = () =>
            {
                var value = Volatile.Read(ref currentNet);
                Interlocked.Increment(ref baselineReads);
                return value;
            },
            StatePath = Path.Combine(_dir, "state-net.json"),
            LogPath = Path.Combine(_dir, "sup-net.log"),
        };

        var supervisor = new ProcessSupervisor([service], options);
        supervisor.OnEvent += line => { lock (events) events.Add(line); };
        using var cts = new CancellationTokenSource();
        var run = supervisor.RunAsync(cts.Token);

        await WaitForStateAsync(options.StatePath, s => s.Health == ServiceHealth.Healthy, "служба поднялась");
        // Ждём опорного снимка сети после SaveState(), иначе на медленном раннере смена currentNet
        // может обогнать чтение базового состояния и переход eth -> null не сработает.
        await WaitUntilAsync(() => Volatile.Read(ref baselineReads) >= 1, "опорный снимок сети");

        Volatile.Write(ref currentNet, null);
        await WaitUntilAsync(() => { lock (events) return events.Any(e => e.Contains("пропал выход в сеть")); }, "ожидали лог потери сети");

        Volatile.Write(ref currentNet, wifi);
        await WaitUntilAsync(() => { lock (events) return events.Any(e => e.Contains("выход в сеть появился (адаптер Wi-Fi)")); }, "ожидали лог возврата сети");
        Assert.True(Volatile.Read(ref service.NetworkReturnedCalls) >= 1);

        cts.Cancel();
        await run;
    }

    private string WriteDnsConfig(int clashPort, string secret)
    {
        var path = Path.Combine(_dir, $"singbox-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, $$"""
            {
              "dns": {
                "servers": [
                  { "tag": "remote", "type": "https", "server": "1.1.1.2", "path": "/dns-query" },
                  { "tag": "remote-spare", "type": "https", "server": "8.8.4.4", "path": "/dns-query" }
                ]
              },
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

    private static MockHttpServer StartClashMock(string secret, Action? onDeleteConnections = null) =>
        new((requestLine, headers) =>
        {
            if (!headers.Contains($"Authorization: Bearer {secret}", StringComparison.Ordinal))
                return "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

            if (requestLine.StartsWith("GET /version ", StringComparison.Ordinal))
                return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 18\r\nConnection: close\r\n\r\n{\"version\":\"1.14\"}";

            if (requestLine.StartsWith("GET /configs ", StringComparison.Ordinal))
                return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 15\r\nConnection: close\r\n\r\n{\"mode\":\"Rule\"}";

            if (requestLine.StartsWith("DELETE /connections ", StringComparison.Ordinal))
            {
                onDeleteConnections?.Invoke();
                return "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";
            }

            return "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";
        });

    private static async Task<ServiceState> WaitForStateAsync(string statePath, Func<ServiceState, bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);

        while (DateTime.UtcNow < deadline)
        {
            if (SupervisorState.Load(statePath)?.Services.FirstOrDefault() is { } state && condition(state))
                return state;

            await Task.Delay(30);
        }

        throw new TimeoutException($"не дождались: {what}");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;

            await Task.Delay(25);
        }

        throw new TimeoutException($"не дождались: {what}");
    }

    /// <summary>
    /// Отчёт NZ-7C5F6D (14.12): при конфиге с одним <c>direct</c> (0 VPN-выходов)
    /// <see cref="SingBoxService"/> отключает сторож серверов и не спамит журнал
    /// строками «выход «» не ответил дважды подряд».
    /// </summary>
    [Fact]
    public async Task SingBoxService_EmptyConfigWithoutProxyExits_DisablesExitWatcherAndAvoidsLogSpam()
    {
        const string secret = "empty-cfg-secret";
        int proxyApiCalls = 0;
        await using var clash = new MockHttpServer((firstLine, _) =>
        {
            if (firstLine.Contains("/proxies", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref proxyApiCalls);
                return "HTTP/1.1 404 Not Found\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}";
            }

            if (firstLine.StartsWith("GET /configs ", StringComparison.Ordinal))
                return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 15\r\nConnection: close\r\n\r\n{\"mode\":\"Rule\"}";

            return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 18\r\nConnection: close\r\n\r\n{\"version\":\"1.14\"}";
        });

        var config = Path.Combine(Path.GetTempPath(), $"singbox-direct-only-{Guid.NewGuid():N}.json");
        var logPath = Path.Combine(Path.GetTempPath(), $"singbox-no-exits-{Guid.NewGuid():N}.log");
        try
        {
            File.WriteAllText(config, $$"""
                {
                  "dns": {
                    "servers": [
                      { "tag": "remote", "type": "https", "server": "1.1.1.1", "tls": { "server_name": "cloudflare-dns.com" } }
                    ]
                  },
                  "outbounds": [
                    { "type": "direct", "tag": "direct" }
                  ],
                  "experimental": {
                    "clash_api": { "external_controller": "127.0.0.1:{{clash.Port}}", "secret": "{{secret}}" }
                  }
                }
                """);

            using (var service = new SingBoxService(
                "sing-box.exe",
                config,
                healthPort: clash.Port,
                trafficPort: null,
                trafficCheckEvery: 1,
                bypassWhenDead: false,
                exitCheckSeconds: 5)
            {
                OutputLogPath = logPath,
                NetworkUp = () => true,
                ProbePrimaryDnsAsync = _ => Task.FromResult(true),
                ProbeTcpDnsAsync = _ => Task.FromResult(false),
                ProbeSpareDnsAsync = _ => Task.FromResult(true),
            })
            {
                await service.RunOnReadyForTestAsync(CancellationToken.None);

                for (int i = 0; i < 6; i++)
                    Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));
            }

            Assert.Equal(0, proxyApiCalls);

            var log = File.ReadAllText(logPath);
            Assert.Contains("в конфиге нет ни одного VPN-выхода", log);
            Assert.DoesNotContain("выход «»", log);
            Assert.DoesNotContain("не удалось поставить группу выбора", log);
        }
        finally
        {
            if (File.Exists(config)) File.Delete(config);
            if (File.Exists(logPath)) File.Delete(logPath);
        }
    }

    /// <summary>
    /// Отчёт NZ-DA0B43 (24.12): когда на 2-м подряд провале всех прямых DNS-ступеней
    /// контрольная проба прямого интернета тоже молчит, <see cref="SingBoxService"/>
    /// выставляет <c>[NZ-NO-INTERNET]</c>; если позже интернет вернулся, а оба DNS-резолвера
    /// по-прежнему недоступны, уведомление обновляется на обычный отказ резолверов, а при
    /// первом ответе DNS <c>DnsDown</c> снимается сразу.
    /// </summary>
    [Fact]
    public async Task SingBoxService_NoDirectInternetSetsNoInternetNoticeAndTransitionsCleanly()
    {
        const string secret = "dns-no-net-secret";
        await using var clash = StartClashMock(secret);
        var config = WriteDnsConfig(clash.Port, secret);
        var logPath = Path.Combine(_dir, "singbox-no-net.log");

        bool primaryOk = false;
        bool internetOk = false;

        using (var service = new SingBoxService("sing-box.exe", config, healthPort: clash.Port, dnsOnly: true, trafficCheckEvery: 6)
        {
            OutputLogPath = logPath,
            NetworkUp = () => true,
            ProbePrimaryDnsAsync = _ => Task.FromResult(primaryOk),
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(false),
            ProbeInternetAsync = _ => Task.FromResult(internetOk),
        })
        {
            // 1-й и 2-й промахи — ждём перепроверку.
            await service.CheckFunctionalAsync(CancellationToken.None);
            Assert.False(service.DnsDown);
            await service.CheckFunctionalAsync(CancellationToken.None);
            Assert.False(service.DnsDown);

            // 3-й промах при пропавшем прямом интернете → DnsDown + [NZ-NO-INTERNET].
            await service.CheckFunctionalAsync(CancellationToken.None);
            Assert.True(service.DnsDown);
            Assert.NotNull(service.DnsNotice);
            Assert.Contains(DnsLadder.NoInternetCode, service.DnsNotice, StringComparison.Ordinal);

            // Прямой интернет вернулся, но оба DNS-резолвера по-прежнему молчат →
            // текст обновляется на обычный отказ резолверов (без NZ-NO-INTERNET).
            internetOk = true;
            for (int i = 0; i < 4 && service.DnsNotice!.Contains(DnsLadder.NoInternetCode, StringComparison.Ordinal); i++)
                await service.CheckFunctionalAsync(CancellationToken.None);

            Assert.True(service.DnsDown);
            Assert.DoesNotContain(DnsLadder.NoInternetCode, service.DnsNotice!, StringComparison.Ordinal);
            Assert.Contains("1.1.1.2", service.DnsNotice!, StringComparison.Ordinal);

            // Первый ответ DNS снимает DnsDown.
            primaryOk = true;
            for (int i = 0; i < 4 && service.DnsDown; i++)
                await service.CheckFunctionalAsync(CancellationToken.None);

            Assert.False(service.DnsDown);
            Assert.Null(service.DnsNotice);
        }

        var log = File.ReadAllText(logPath);
        Assert.Contains(DnsLadder.NoInternetCode, log);
        Assert.Contains("запасной Google (8.8.4.4) тоже", log);
    }

    /// <summary>
    /// Отчёт NZ-BBFAEF (24.12): при пропадании физического адаптера Ethernet накопленные
    /// промахи DNS сбрасываются, а после возврата адаптера короткое окно стабилизации
    /// откладывает <c>DnsDown</c> до подъёма маршрута/DHCP и закрывается первым живым ответом.
    /// </summary>
    [Fact]
    public async Task SingBoxService_NetworkDropResetsDnsStreakAndReturnGraceDelaysDnsDown()
    {
        const string secret = "net-return-grace-secret";
        await using var clash = StartClashMock(secret);
        var config = WriteDnsConfig(clash.Port, secret);

        long fakeTicks = 50_000;
        bool netUp = true;
        bool primaryOk = false;

        using var service = new SingBoxService("sing-box.exe", config, healthPort: clash.Port, dnsOnly: true, trafficCheckEvery: 6)
        {
            NetworkUp = () => netUp,
            TickCount64 = () => fakeTicks,
            NetworkReturnGrace = TimeSpan.FromSeconds(20),
            ProbePrimaryDnsAsync = _ => Task.FromResult(primaryOk),
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(false),
        };

        // Два промаха подряд — ещё не DnsDown (порог 3).
        await service.CheckFunctionalAsync(CancellationToken.None);
        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.False(service.DnsDown);

        // Физический адаптер пропадает → счётчик промахов сбрасывается.
        netUp = false;
        fakeTicks += 5_000;
        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.False(service.DnsDown);

        // Адаптер вернулся → открывается 20-секундное окно стабилизации: даже при тишине DnsDown отложен.
        netUp = true;
        fakeTicks += 5_000;
        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.False(service.DnsDown);

        fakeTicks += 10_000;
        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.False(service.DnsDown);

        // После истечения окна стабилизации промахи считаются заново с нуля (нужны 3 подряд).
        fakeTicks += 15_000;
        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.False(service.DnsDown);
        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.False(service.DnsDown);
        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.True(service.DnsDown);

        // Повторный возврат адаптера (вызов OnNetworkReturned от супервизора) и первый ответ DNS снимают DnsDown сразу.
        service.OnNetworkReturned();
        primaryOk = true;
        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.False(service.DnsDown);
        Assert.Null(service.DnsNotice);
    }

    /// <summary>
    /// Отчёт NZ-0B7883 (25.12): при устойчивом отказе всех прямых DNS-ступеней рядом с поднятым
    /// чужим VPN-туннелем (<c>Tailscale Tunnel</c>) <see cref="SingBoxService"/> называет его в
    /// <c>DnsNotice</c>, <see cref="Doctor.EngineDns"/> не даёт ложный совет сменить резолвер, а
    /// <see cref="ProblemDetector.DetectFromState"/> не поднимает всплывающий тост отчёта.
    /// </summary>
    [Fact]
    public async Task SingBoxService_ForeignTunnelExplainsDnsDownAndSkipsReportToast()
    {
        const string secret = "foreign-tun-dns-secret";
        await using var clash = StartClashMock(secret);
        var config = WriteDnsConfig(clash.Port, secret);

        using var service = new SingBoxService("sing-box.exe", config, healthPort: clash.Port, dnsOnly: true, trafficCheckEvery: 6)
        {
            NetworkUp = () => true,
            ProbePrimaryDnsAsync = _ => Task.FromResult(false),
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(false),
            ProbeInternetAsync = _ => Task.FromResult(true),
            ProbeForeignTunnels = _ => [new NetZapret.Core.Diagnostics.OtherTunnel("Tailscale", "Tailscale Tunnel")],
        };

        await service.CheckFunctionalAsync(CancellationToken.None);
        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.False(service.DnsDown);

        await service.CheckFunctionalAsync(CancellationToken.None);
        Assert.True(service.DnsDown);
        Assert.NotNull(service.DnsNotice);
        Assert.Contains(DnsLadder.ForeignTunnelMarker, service.DnsNotice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Tailscale", service.DnsNotice, StringComparison.OrdinalIgnoreCase);

        var state = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = DateTimeOffset.Now,
            Services =
            [
                new ServiceState { Name = DnsEngine.ServiceName, Health = ServiceHealth.Healthy, DnsNotice = service.DnsNotice, DnsDown = true },
            ],
        };

        var check = Doctor.EngineDns(state);
        Assert.NotNull(check);
        Assert.Equal(DoctorLevel.Bad, check!.Level);
        Assert.False(check.OfferReport);
        Assert.DoesNotContain("Выберите другой резолвер", check.Text);
        Assert.Null(ProblemDetector.DetectFromState(state, supervisorAlive: true));
    }

    /// <summary>
    /// Отчёт NZ-99916F (29.12): при перезапуске с мёртвым основным DoH (8.8.4.4) и живым
    /// запасным (1.1.1.1) кэшированный <c>dns-spare</c> не сбрасывается вслепую в <c>Rule</c>,
    /// а стартовая проверка в <c>OnReadyAsync</c> подтверждает резерв без разрыва DNS и сразу
    /// выставляет уведомление; при последующем оживлении основного — штатный возврат после 2 ответов.
    /// </summary>
    [Fact]
    public async Task SingBoxService_CachedDnsSpareKeptWithoutBlackoutWhenPrimaryStillDead()
    {
        const string secret = "cached-spare-dead-primary";
        var patchedModes = new List<string>();
        await using var clash = StartStatefulClashMock(secret, SingBoxOptions.DnsSpareMode, patchedModes);
        var config = WriteSplitDnsHybridConfig(clash.Port, secret);
        var logPath = Path.Combine(_dir, "singbox-cached-spare-kept.log");

        bool primaryOk = false;
        bool spareOk = true;
        int primaryProbes = 0;

        using (var service = new SingBoxService(
            "sing-box.exe",
            config,
            healthPort: clash.Port,
            trafficPort: null,
            trafficCheckEvery: 6,
            bypassWhenDead: false,
            exitCheckSeconds: 0)
        {
            OutputLogPath = logPath,
            HealthCachePath = Path.Combine(_dir, "health-cached-spare-kept.json"),
            NetworkUp = () => true,
            ProbePrimaryDnsAsync = _ => { Interlocked.Increment(ref primaryProbes); return Task.FromResult(primaryOk); },
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(spareOk),
        })
        {
            // Шаг 1 (готовность, !_warm): ResetDnsLeversAsync НЕ сбрасывает dns-spare → Rule вслепую.
            Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));
            lock (patchedModes)
                Assert.Empty(patchedModes);

            // Шаг 2 (OnReadyAsync): стартовая фоновая проверка сразу подтверждает dns-spare без ожидания _warm.
            await service.RunOnReadyForTestAsync(CancellationToken.None);
            Assert.NotNull(service.StartupDnsProbeTaskForTest);
            await service.StartupDnsProbeTaskForTest!.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, Volatile.Read(ref primaryProbes));
            lock (patchedModes)
                Assert.Empty(patchedModes);
            Assert.False(service.DnsDown);
            Assert.NotNull(service.DnsNotice);
            Assert.Contains("запасного", service.DnsNotice, StringComparison.Ordinal);
            Assert.Contains("1.1.1.1", service.DnsNotice, StringComparison.Ordinal);

            // Шаг 3: позже основной резолвер ожил — возврат с живого запасного требует 2 ответа подряд.
            service.MarkWarmForTest();
            primaryOk = true;
            for (int i = 0; i < 6; i++)
                await service.CheckFunctionalAsync(CancellationToken.None);
            lock (patchedModes)
                Assert.Empty(patchedModes);

            for (int i = 0; i < 6 && service.DnsNotice is not null; i++)
                await service.CheckFunctionalAsync(CancellationToken.None);

            lock (patchedModes)
                Assert.Equal([SingBoxOptions.DnsRuleMode], patchedModes);
            Assert.Null(service.DnsNotice);
        }

        var log = File.ReadAllText(logPath);
        Assert.Contains("проверю выбранный резолвер перед сбросом", log);
        Assert.Contains("из кэша сохранён", log);
        Assert.Contains("[clash_mode=dns-spare]", log);
    }

    /// <summary>
    /// Защита инварианта обсуждения №55: если движок поднялся с кэшированным <c>dns-spare</c>,
    /// но выбранный (или новый) основной резолвер отвечает, стартовая проверка сразу возвращает
    /// <c>Rule</c> с первого же ответа и снимает кэш-режим.
    /// </summary>
    [Fact]
    public async Task SingBoxService_CachedDnsSpareResetsToRuleImmediatelyWhenPrimaryAlive()
    {
        const string secret = "cached-spare-live-primary";
        var patchedModes = new List<string>();
        await using var clash = StartStatefulClashMock(secret, SingBoxOptions.DnsSpareMode, patchedModes);
        var config = WriteSplitDnsHybridConfig(clash.Port, secret);
        var logPath = Path.Combine(_dir, "singbox-cached-spare-reset.log");

        using (var service = new SingBoxService(
            "sing-box.exe",
            config,
            healthPort: clash.Port,
            trafficPort: null,
            trafficCheckEvery: 6,
            bypassWhenDead: false,
            exitCheckSeconds: 0)
        {
            OutputLogPath = logPath,
            HealthCachePath = Path.Combine(_dir, "health-cached-spare-reset.json"),
            NetworkUp = () => true,
            ProbePrimaryDnsAsync = _ => Task.FromResult(true),
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(true),
        })
        {
            Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));
            await service.RunOnReadyForTestAsync(CancellationToken.None);
            Assert.NotNull(service.StartupDnsProbeTaskForTest);
            await service.StartupDnsProbeTaskForTest!.WaitAsync(TimeSpan.FromSeconds(5));

            lock (patchedModes)
                Assert.Equal([SingBoxOptions.DnsRuleMode], patchedModes);
            Assert.Null(service.DnsNotice);
            Assert.False(service.DnsDown);
        }

        var log = File.ReadAllText(logPath);
        Assert.Contains("кэш-режим «dns-spare» снят", log);
        Assert.Contains("[clash_mode=Rule]", log);
    }

    /// <summary>
    /// Холодный старт в «Гибриде» (NZ-99916F): если основной DoH мёртв уже при первом запуске,
    /// <c>OnReadyAsync</c> сразу запускает прямую проверку DNS в фоне и переключает на
    /// <c>dns-spare</c>, не дожидаясь окончания прогрева выходов (<c>_warm</c>) и 5-секундного тика.
    /// </summary>
    [Fact]
    public async Task SingBoxService_ColdStartHybridSwitchesToSpareInOnReadyBeforeWarm()
    {
        const string secret = "cold-start-spare";
        var patchedModes = new List<string>();
        await using var clash = StartStatefulClashMock(secret, SingBoxOptions.DnsRuleMode, patchedModes);
        var config = WriteSplitDnsHybridConfig(clash.Port, secret);

        using var service = new SingBoxService(
            "sing-box.exe",
            config,
            healthPort: clash.Port,
            trafficPort: null,
            trafficCheckEvery: 6,
            bypassWhenDead: false,
            exitCheckSeconds: 0)
        {
            HealthCachePath = Path.Combine(_dir, "health-cold-start-spare.json"),
            NetworkUp = () => true,
            ProbePrimaryDnsAsync = _ => Task.FromResult(false),
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(true),
        };

        // Готовность (!_warm) не блокирует старт пробой DNS.
        Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));
        lock (patchedModes)
            Assert.Empty(patchedModes);

        // OnReadyAsync сразу запускает стартовую проверку прямого DNS и переводит движок на dns-spare.
        await service.RunOnReadyForTestAsync(CancellationToken.None);
        Assert.NotNull(service.StartupDnsProbeTaskForTest);
        await service.StartupDnsProbeTaskForTest!.WaitAsync(TimeSpan.FromSeconds(5));

        lock (patchedModes)
            Assert.Equal([SingBoxOptions.DnsSpareMode], patchedModes);
        Assert.False(service.DnsDown);
        Assert.NotNull(service.DnsNotice);
        Assert.Contains("запасного", service.DnsNotice, StringComparison.Ordinal);
    }

    /// <summary>
    /// Кэшированный режим, которого нет в новом конфиге (или <c>dns-tunnel-fallback</c>,
    /// или режим без сторожа DNS), сбрасывается в <c>Rule</c> сразу в <c>ResetDnsLeversAsync</c>.
    /// </summary>
    [Fact]
    public async Task SingBoxService_UnsupportedCachedModeOrTunnelFallbackResetsImmediately()
    {
        var spareOnly = new DnsUpstream("https", "8.8.4.4", "dns.google", "/dns-query")
        {
            Spare = new DnsUpstream("https", "1.1.1.1", "cloudflare-dns.com", "/dns-query"),
            TcpFallback = false,
            TunnelFallback = true,
        };
        var tcpOnly = new DnsUpstream("https", "8.8.4.4", "dns.google", "/dns-query")
        {
            Spare = null,
            TcpFallback = true,
        };

        Assert.Equal(SingBoxOptions.DnsSpareMode, SingBoxService.TryCanonicalDeferredCachedMode("dns-spare", dnsWatched: true, spareOnly));
        Assert.Null(SingBoxService.TryCanonicalDeferredCachedMode("dns-spare", dnsWatched: false, spareOnly));
        Assert.Null(SingBoxService.TryCanonicalDeferredCachedMode("dns-tcp", dnsWatched: true, spareOnly));
        Assert.Null(SingBoxService.TryCanonicalDeferredCachedMode("dns-tunnel-fallback", dnsWatched: true, spareOnly));
        Assert.Equal(SingBoxOptions.DnsTcpMode, SingBoxService.TryCanonicalDeferredCachedMode("DNS-TCP", dnsWatched: true, tcpOnly));
        Assert.Null(SingBoxService.TryCanonicalDeferredCachedMode("dns-spare", dnsWatched: true, tcpOnly));

        // Живой прогон: dns-tunnel-fallback из кэша сбрасывается в Rule сразу при готовности.
        const string secret = "cached-tunnel-fallback-reset";
        var patchedModes = new List<string>();
        await using var clash = StartStatefulClashMock(secret, SingBoxOptions.DnsTunnelFallbackMode, patchedModes);
        var config = WriteSplitDnsHybridConfig(clash.Port, secret);

        using var service = new SingBoxService("sing-box.exe", config, healthPort: clash.Port, trafficPort: null)
        {
            NetworkUp = () => true,
            ProbePrimaryDnsAsync = _ => Task.FromResult(true),
        };

        Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));
        lock (patchedModes)
            Assert.Equal([SingBoxOptions.DnsRuleMode], patchedModes);
    }

    /// <summary>
    /// Если при старте с кэшированным <c>dns-spare</c> молчат все прямые ступени, на промахах
    /// 1/3 и 2/3 надзор не сбрасывает режим ложно в <c>Rule</c> с записью «отвечает»; сброс
    /// в <c>Rule</c> и объявление <c>DnsDown</c> происходят только после подтверждённого 3/3.
    /// </summary>
    [Fact]
    public async Task SingBoxService_CachedDnsSpareNotFlippedToRuleDuringAllFailStreak()
    {
        const string secret = "cached-spare-all-fail";
        var patchedModes = new List<string>();
        await using var clash = StartStatefulClashMock(secret, SingBoxOptions.DnsSpareMode, patchedModes);
        var config = WriteDnsConfig(clash.Port, secret);
        var logPath = Path.Combine(_dir, "singbox-cached-spare-all-fail.log");

        using (var service = new SingBoxService("sing-box.exe", config, healthPort: clash.Port, dnsOnly: true, trafficCheckEvery: 6)
        {
            OutputLogPath = logPath,
            NetworkUp = () => true,
            ProbePrimaryDnsAsync = _ => Task.FromResult(false),
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(false),
            ProbeInternetAsync = _ => Task.FromResult(true),
        })
        {
            // Промахи 1/3 и 2/3: ещё не DnsDown и нет ложного сброса кэш-режима в Rule.
            await service.CheckFunctionalAsync(CancellationToken.None);
            Assert.False(service.DnsDown);
            lock (patchedModes)
                Assert.Empty(patchedModes);

            await service.CheckFunctionalAsync(CancellationToken.None);
            Assert.False(service.DnsDown);
            lock (patchedModes)
                Assert.Empty(patchedModes);

            // Промах 3/3: подтверждён полный отказ — чистим мёртвый кэш-режим в Rule и объявляем DnsDown.
            await service.CheckFunctionalAsync(CancellationToken.None);
            Assert.True(service.DnsDown);
            lock (patchedModes)
                Assert.Equal([SingBoxOptions.DnsRuleMode], patchedModes);
        }

        var log = File.ReadAllText(logPath);
        Assert.DoesNotContain("кэш-режим «dns-spare» снят", log);
        Assert.DoesNotContain("снова отвечает", log);
    }

    /// <summary>
    /// Отчёт NZ-F20869 (31.12): когда зарубежные контрольные IP молчат, а российские отвечают
    /// (<see cref="DnsUpstream.DirectInternetState.DomesticOnly"/>) при зарубежных основном и запасном
    /// резолверах, <see cref="SingBoxService"/> выставляет <c>[NZ-FOREIGN-BLOCKED]</c>, пишет итог
    /// контрольной пробы в журнал и не дёргает всплывающий тост отчёта.
    /// </summary>
    [Fact]
    public async Task SingBoxService_DomesticOnlyInternetWithForeignResolversSetsForeignBlockedNotice()
    {
        const string secret = "foreign-blocked-secret";
        await using var clash = StartClashMock(secret);
        var config = WriteSplitDnsHybridConfig(clash.Port, secret);
        var logPath = Path.Combine(_dir, "singbox-foreign-blocked.log");

        using (var service = new SingBoxService("sing-box.exe", config, healthPort: clash.Port, dnsOnly: true, trafficCheckEvery: 6)
        {
            OutputLogPath = logPath,
            NetworkUp = () => true,
            ProbePrimaryDnsAsync = _ => Task.FromResult(false),
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(false),
            ProbeInternetStateAsync = _ => Task.FromResult(DnsUpstream.DirectInternetState.DomesticOnly),
        })
        {
            await service.CheckFunctionalAsync(CancellationToken.None);
            await service.CheckFunctionalAsync(CancellationToken.None);
            Assert.False(service.DnsDown);

            await service.CheckFunctionalAsync(CancellationToken.None);
            Assert.True(service.DnsDown);
            Assert.NotNull(service.DnsNotice);
            Assert.Contains(DnsLadder.ForeignBlockedCode, service.DnsNotice, StringComparison.Ordinal);

            var state = new SupervisorState
            {
                SupervisorProcessId = Environment.ProcessId,
                StartedAt = DateTimeOffset.Now,
                Services =
                [
                    new ServiceState { Name = DnsEngine.ServiceName, Health = ServiceHealth.Healthy, DnsNotice = service.DnsNotice, DnsDown = true },
                ],
            };
            Assert.Null(ProblemDetector.DetectFromState(state, supervisorAlive: true));
        }

        var log = File.ReadAllText(logPath);
        Assert.Contains(DnsLadder.ForeignBlockedCode, log);
        Assert.Contains("контроль сети: РФ=да, зарубеж=нет", log);
    }

    /// <summary>
    /// Если у пользователя уже выбран российский резолвер (Яндекс 77.88.8.8), ответ
    /// <see cref="DnsUpstream.DirectInternetState.DomesticOnly"/> не должен выставлять
    /// <c>[NZ-FOREIGN-BLOCKED]</c> с советом «выберите российский резолвер», но факт пробы всё равно пишется в журнал.
    /// </summary>
    [Fact]
    public async Task SingBoxService_DomesticOnlyInternetWithRussianResolverDoesNotSetForeignBlockedNotice()
    {
        const string secret = "domestic-primary-secret";
        await using var clash = StartClashMock(secret);
        var config = Path.Combine(_dir, $"singbox-ru-dns-{Guid.NewGuid():N}.json");
        File.WriteAllText(config, $$"""
            {
              "dns": {
                "servers": [
                  { "tag": "dns-direct", "type": "https", "server": "77.88.8.8", "tls": { "server_name": "common.dot.dns.yandex.net" } },
                  { "tag": "remote-spare", "type": "https", "server": "8.8.4.4", "tls": { "server_name": "dns.google" } },
                  { "tag": "bootstrap", "type": "local" }
                ],
                "rules": [
                  { "clash_mode": "dns-spare", "server": "remote-spare" }
                ],
                "final": "dns-direct"
              },
              "outbounds": [
                { "type": "direct", "tag": "direct" }
              ],
              "experimental": {
                "clash_api": {
                  "external_controller": "127.0.0.1:{{clash.Port}}",
                  "secret": "{{secret}}"
                }
              }
            }
            """);
        var logPath = Path.Combine(_dir, "singbox-ru-dns.log");

        using (var service = new SingBoxService("sing-box.exe", config, healthPort: clash.Port, dnsOnly: true, trafficCheckEvery: 6)
        {
            OutputLogPath = logPath,
            NetworkUp = () => true,
            ProbePrimaryDnsAsync = _ => Task.FromResult(false),
            ProbeTcpDnsAsync = _ => Task.FromResult(false),
            ProbeSpareDnsAsync = _ => Task.FromResult(false),
            ProbeInternetStateAsync = _ => Task.FromResult(DnsUpstream.DirectInternetState.DomesticOnly),
        })
        {
            await service.CheckFunctionalAsync(CancellationToken.None);
            await service.CheckFunctionalAsync(CancellationToken.None);
            await service.CheckFunctionalAsync(CancellationToken.None);

            Assert.True(service.DnsDown);
            Assert.NotNull(service.DnsNotice);
            Assert.DoesNotContain(DnsLadder.ForeignBlockedCode, service.DnsNotice, StringComparison.Ordinal);
            Assert.Contains("77.88.8.8", service.DnsNotice, StringComparison.Ordinal);
        }

        var log = File.ReadAllText(logPath);
        Assert.Contains("контроль сети: РФ=да, зарубеж=нет", log);
    }

    private string WriteSplitDnsHybridConfig(int clashPort, string secret)
    {
        var path = Path.Combine(_dir, $"singbox-split-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, $$"""
            {
              "dns": {
                "servers": [
                  { "tag": "dns-tunnel", "type": "https", "server": "8.8.4.4", "detour": "auto", "tls": { "server_name": "dns.google" } },
                  { "tag": "dns-direct", "type": "https", "server": "8.8.4.4", "tls": { "server_name": "dns.google" } },
                  { "tag": "remote-spare", "type": "https", "server": "1.1.1.1", "tls": { "server_name": "cloudflare-dns.com" } },
                  { "tag": "bootstrap", "type": "local" }
                ],
                "rules": [
                  { "clash_mode": "dns-spare", "server": "remote-spare" },
                  { "clash_mode": "dns-tunnel-fallback", "server": "dns-tunnel" }
                ],
                "final": "dns-direct"
              },
              "outbounds": [
                { "type": "selector", "tag": "auto", "outbounds": ["auto-latency", "srv-1"] },
                { "type": "urltest", "tag": "auto-latency", "outbounds": ["srv-1"] },
                { "type": "vless", "tag": "srv-1", "server": "198.51.100.1", "server_port": 443 },
                { "type": "direct", "tag": "direct" }
              ],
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

    private static MockHttpServer StartStatefulClashMock(string secret, string initialMode, List<string> patchedModes)
    {
        string currentMode = initialMode;
        return new((requestLine, requestText) =>
        {
            if (!requestText.Contains($"Authorization: Bearer {secret}", StringComparison.Ordinal))
                return "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

            if (requestLine.StartsWith("GET /version ", StringComparison.Ordinal))
                return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 18\r\nConnection: close\r\n\r\n{\"version\":\"1.14\"}";

            if (requestLine.StartsWith("GET /configs ", StringComparison.Ordinal))
            {
                string body;
                lock (patchedModes)
                    body = $"{{\"mode\":\"{currentMode}\"}}";
                return $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
            }

            if (requestLine.StartsWith("PATCH /configs ", StringComparison.Ordinal))
            {
                var bodyIdx = requestText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                var body = bodyIdx >= 0 ? requestText[(bodyIdx + 4)..] : string.Empty;
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("mode", out var modeEl) && modeEl.GetString() is { Length: > 0 } newMode)
                {
                    lock (patchedModes)
                    {
                        currentMode = newMode;
                        patchedModes.Add(newMode);
                    }
                }

                return "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";
            }

            if (requestLine.StartsWith("PUT /proxies/", StringComparison.Ordinal))
                return "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";

            if (requestLine.StartsWith("GET /proxies/auto-latency ", StringComparison.Ordinal))
            {
                const string body = "{\"all\":[\"srv-1\"]}";
                return $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
            }

            if (requestLine.Contains("/delay", StringComparison.Ordinal))
            {
                const string body = "{\"delay\":50}";
                return $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
            }

            return "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";
        });
    }

    private sealed class ResumeFakeService : SupervisedService
    {
        private volatile int _answer = (int)ServiceCheck.Healthy;

        public ServiceCheck Answer
        {
            get => (ServiceCheck)_answer;
            set => _answer = (int)value;
        }

        public int Checks;
        public int ResumeCalls;
        public int NetworkReturnedCalls;

        public override string Name => "проба-сна";

        public override IReadOnlyList<string> EngineProcessNames => [];

        public override string? ValidatePrerequisites() => null;

        public override Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Checks);
            return Task.FromResult(Answer);
        }

        public override Task OnSystemResumeAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref ResumeCalls);
            return Task.CompletedTask;
        }

        public override void OnNetworkReturned() => Interlocked.Increment(ref NetworkReturnedCalls);

        protected override ProcessStartInfo BuildStartInfo() => OperatingSystem.IsWindows()
            ? new("ping.exe")
            {
                ArgumentList = { "-n", "600", "127.0.0.1" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
            : new("/bin/sleep")
            {
                ArgumentList = { "600" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
    }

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
                        var text = await ReadFullHttpRequestAsync(stream, _stop.Token);
                        if (text.Length == 0)
                            continue;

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

        private static async Task<string> ReadFullHttpRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            var buffer = new byte[4096];
            int headerEnd = -1;
            int contentLength = 0;

            while (true)
            {
                int read = await stream.ReadAsync(buffer, ct);
                if (read <= 0)
                    break;

                ms.Write(buffer, 0, read);
                var current = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                if (headerEnd < 0)
                {
                    var idx = current.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        headerEnd = idx + 4;
                        foreach (var line in current[..idx].Split("\r\n"))
                        {
                            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                                && int.TryParse(line["Content-Length:".Length..].Trim(), out var len))
                            {
                                contentLength = len;
                                break;
                            }
                        }
                    }
                }

                if (headerEnd >= 0 && ms.Length >= headerEnd + contentLength)
                    return current;
            }

            return ms.Length == 0 ? string.Empty : Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }
}

using System.Diagnostics;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Цикл надзора: запуск, проверка, перезапуск, отказ — на подставной службе.
/// </summary>
/// <remarks>
/// <para>
/// До 24.09 надзор не проверялся ничем, кроме файла состояния, — README так
/// и признавал: «нет супервизора и запуска движков». А решения в нём дорогие:
/// перезапуск исправного движка при мёртвом выходе стоил туннелю восемнадцати
/// секунд тишины по кругу (20.09), несостоявшийся запуск без уборки плодил
/// по несколько sing-box, и один из них держал адаптер без присмотра (09.09).
/// </para>
/// <para>
/// Служба — настоящий процесс (ping на себя), а не заглушка: надзор меряет
/// живость по процессу, и без процесса проверялась бы не она.
/// </para>
/// </remarks>
public sealed class ProcessSupervisorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"netzapret-supervisor-{Guid.NewGuid():N}");

    public ProcessSupervisorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Служба с настоящим процессом и проверкой, которой управляет тест.</summary>
    private sealed class FakeService(string name = "проба") : SupervisedService
    {
        private volatile int _answer = (int)ServiceCheck.Healthy;

        public ServiceCheck Answer
        {
            get => (ServiceCheck)_answer;
            set => _answer = (int)value;
        }

        public string? Problem { get; set; }

        public Task? ReadyGate { get; set; }

        public Func<ServiceCheck>? NextAnswer { get; set; }

        public int Checks;

        public Process? Current => Process;

        public override string Name => name;

        public override IReadOnlyList<string> EngineProcessNames => [];

        public override string? ValidatePrerequisites() => Problem;

        public override async Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Checks);

            if (ReadyGate is { } gate)
                await gate.WaitAsync(cancellationToken);

            var reply = NextAnswer is { } next ? next() : Answer;

            // Как sing-box: при мёртвом выходе называет причину.
            if (reply == ServiceCheck.UpstreamDown)
                LastError = "выходы подписки не отвечают";

            return reply;
        }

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
    }

    private SupervisorOptions Options(int maxRestarts = 5, int degraded = 3) => new()
    {
        CheckInterval = TimeSpan.FromMilliseconds(80),
        ReadinessTimeout = TimeSpan.FromSeconds(2),
        RestartBackoff = TimeSpan.FromMilliseconds(10),
        MaxRestartBackoff = TimeSpan.FromMilliseconds(40),
        MaxRestarts = maxRestarts,
        DegradedChecksBeforeRestart = degraded,
        StatePath = Path.Combine(_dir, "supervisor.state.json"),
        LogPath = Path.Combine(_dir, "supervisor.log"),
    };

    private static async Task<ServiceState> WaitFor(SupervisorOptions options, Func<ServiceState, bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);

        while (DateTime.UtcNow < deadline)
        {
            if (SupervisorState.Load(options.StatePath)?.Services.FirstOrDefault() is { } state && condition(state))
                return state;

            await Task.Delay(40);
        }

        throw new TimeoutException($"не дождались: {what}");
    }

    /// <summary>Жив ли ещё наш процесс-заглушка — по номеру, объект процесса надзор уже освободил.</summary>
    private static bool IsPingAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var expectedName = OperatingSystem.IsWindows() ? "PING" : "sleep";
            return !process.HasExited && process.ProcessName.Equals(expectedName, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task Stop(CancellationTokenSource cts, Task run)
    {
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(15));
    }

    /// <summary>
    /// Время начала не сдвигается от записи к записи.
    /// </summary>
    /// <remarks>
    /// До 30.09 каждая запись ставила «сейчас»: «Работает · 0 мин» висело
    /// вечно, а замена пинов после запуска движков не случалась ни разу.
    /// </remarks>
    [Fact]
    public async Task TheStartTimeStaysPutBetweenStateWrites()
    {
        var supervisor = new ProcessSupervisor([new FakeService()], Options());

        var first = supervisor.BuildState().StartedAt;
        await Task.Delay(50);

        Assert.Equal(first, supervisor.BuildState().StartedAt);
    }

    [Fact]
    public async Task StartsWritesStateAndCleansUpOnStop()
    {
        var service = new FakeService();
        var options = Options();
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        var state = await WaitFor(options, s => s.Health == ServiceHealth.Healthy, "служба поднялась");

        Assert.NotNull(state.ProcessId);
        int pid = state.ProcessId!.Value;

        await Stop(cts, run);

        // Остановка обязана погасить процесс и стереть файл состояния:
        // оставшийся файл следующий запуск принял бы за живой экземпляр.
        Assert.False(IsPingAlive(pid));
        Assert.False(File.Exists(options.StatePath));
    }

    [Fact]
    public async Task AVanishedProcessIsRestarted()
    {
        var service = new FakeService();
        var options = Options();
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        var first = await WaitFor(options, s => s.Health == ServiceHealth.Healthy, "служба поднялась");

        service.Current!.Kill();

        var second = await WaitFor(options,
            s => s.RestartCount == 1 && s.Health == ServiceHealth.Healthy && s.ProcessId is not null && s.ProcessId != first.ProcessId,
            "перезапуск после исчезновения процесса");

        Assert.Equal(1, second.RestartCount);

        await Stop(cts, run);
    }

    [Fact]
    public async Task ABrokenEngineIsRestartedOnlyAfterSeveralChecksInARow()
    {
        var service = new FakeService();
        var options = Options(degraded: 3);
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        await WaitFor(options, s => s.Health == ServiceHealth.Healthy, "служба поднялась");

        // Разовый промах перезапуском не лечится: сетевая икота бывает.
        int before = service.Checks;
        service.Answer = ServiceCheck.Broken;
        // Первая неудача — только пометка, не перезапуск. Состояние — из
        // ожидания, а не перечитанное: чтение на занятом файле даёт null.
        var early = await WaitFor(options, s => s.Health == ServiceHealth.Degraded, "служба помечена нездоровой");
        Assert.Equal(0, early.RestartCount);

        var restarted = await WaitFor(options, s => s.RestartCount >= 1, "перезапуск после трёх неудач");

        // Сразу «здоров»: новому процессу надо пройти готовность, иначе
        // надзор пошёл бы на следующий круг.
        service.Answer = ServiceCheck.Healthy;

        Assert.True(service.Checks - before >= options.DegradedChecksBeforeRestart);
        Assert.Equal(1, restarted.RestartCount);

        await Stop(cts, run);
    }

    [Fact]
    public async Task ADeadExitIsNotTreatedByRestarting()
    {
        // Замер 20.09: семь из девяти серверов подписки молчали, движок
        // исправно отвечал, а надзор гасил его по кругу — туннель пропадал
        // на восемнадцать секунд раз за разом и поднимался в ту же беду.
        var service = new FakeService();
        var options = Options(degraded: 2);
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        var first = await WaitFor(options, s => s.Health == ServiceHealth.Healthy, "служба поднялась");

        service.Answer = ServiceCheck.UpstreamDown;
        int before = service.Checks;

        // Состояние — то, что вернуло ожидание, а не перечитанное следом:
        // супервизор пишет файл в своём цикле, и чтение на занятом файле
        // отвечает «состояния нет». В CI 26.09 тест дважды упал на этом
        // NullReferenceException при исправном супервизоре.
        var state = await WaitFor(options, s => s.Health == ServiceHealth.Degraded && service.Checks - before >= 8,
            "восемь проверок при мёртвом выходе");

        Assert.Equal(0, state.RestartCount);
        Assert.Equal(first.ProcessId, state.ProcessId);

        await Stop(cts, run);
    }

    /// <summary>
    /// Причина уходит вместе с бедой, а время начала меняется вместе с состоянием.
    /// </summary>
    /// <remarks>
    /// 25.09 состояние «работает» шло вместе с «выходы подписки не отвечают»:
    /// причина оставалась от прошлой беды, и на ней я объявил живой VPN мёртвым.
    /// </remarks>
    [Fact]
    public async Task RecoveryClearsTheReasonAndStampsTheTime()
    {
        var service = new FakeService();
        var options = Options(degraded: 2);
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        var healthy = await WaitFor(options, s => s.Health == ServiceHealth.Healthy, "служба поднялась");

        service.Answer = ServiceCheck.UpstreamDown;
        var down = await WaitFor(options, s => s.Health == ServiceHealth.Degraded, "мёртвый выход");

        Assert.Equal("выходы подписки не отвечают", down.LastError);
        Assert.NotNull(down.HealthSince);
        Assert.True(down.HealthSince >= healthy.HealthSince);

        service.Answer = ServiceCheck.Healthy;
        var back = await WaitFor(options, s => s.Health == ServiceHealth.Healthy, "выход ожил");

        Assert.Null(back.LastError);
        Assert.True(back.HealthSince >= down.HealthSince);

        await Stop(cts, run);
    }

    [Fact]
    public async Task AfterTheRestartLimitTheServiceGivesUp()
    {
        var service = new FakeService();
        var options = Options(maxRestarts: 2);
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        await WaitFor(options, s => s.Health == ServiceHealth.Healthy, "служба поднялась");

        // Убиваем каждый новый процесс, пока надзор не сдастся.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        ServiceState? state = null;

        while (DateTime.UtcNow < deadline)
        {
            state = SupervisorState.Load(options.StatePath)?.Services.FirstOrDefault();

            if (state?.Health == ServiceHealth.Faulted)
                break;

            try
            {
                if (service.Current is { HasExited: false } process)
                    process.Kill();
            }
            catch (InvalidOperationException)
            {
                // Процесс уже ушёл между проверкой и выстрелом.
            }

            await Task.Delay(40);
        }

        Assert.NotNull(state);
        Assert.Equal(ServiceHealth.Faulted, state!.Health);
        Assert.Equal(2, state.RestartCount);

        await Stop(cts, run);
    }

    [Fact]
    public async Task AStartThatCannotHappenIsReportedDead()
    {
        var service = new FakeService { Problem = "нет исполняемого файла" };
        var options = Options();
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        var state = await WaitFor(options, s => s.Health is ServiceHealth.Dead or ServiceHealth.Faulted, "отказ запуска");

        Assert.Equal("нет исполняемого файла", state.LastError);
        Assert.Null(state.ProcessId);

        await Stop(cts, run);
    }

    [Fact]
    public async Task AStartThatNeverGetsReadyLeavesNoProcessBehind()
    {
        // 09.09: несостоявшийся запуск не убирал за собой, за несколько попыток
        // набиралось несколько sing-box, и один держал адаптер без присмотра.
        var service = new FakeService { Answer = ServiceCheck.Broken };
        var options = Options();
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        var state = await WaitFor(options, s => s.Health == ServiceHealth.Dead, "отказ готовности");

        Assert.Null(state.ProcessId);
        Assert.Null(service.Current);

        await Stop(cts, run);
    }

    /// <summary>
    /// Живой ответ движка при мёртвом выходе (UpstreamDown) сбрасывает счётчик промахов:
    /// одиночные сбои Clash API на перегруженной машине, перемежаемые живыми ответами,
    /// не должны копиться до перезапуска исправного движка (отчёт NZ-CEAFDE, 16.12).
    /// </summary>
    [Fact]
    public async Task UpstreamDownResetsDegradedStreakAndDoesNotRestart()
    {
        int step = 0;
        var started = false;
        var phaseBroken = false;
        var service = new FakeService();
        service.NextAnswer = () =>
        {
            if (!started)
                return ServiceCheck.Healthy;

            if (phaseBroken)
                return ServiceCheck.Broken;

            // Чередуем 2×Broken и 1×UpstreamDown — без сброса на UpstreamDown
            // на третьем Broken служба ушла бы в перезапуск.
            int n = Interlocked.Increment(ref step);
            return (n % 3 == 0) ? ServiceCheck.UpstreamDown : ServiceCheck.Broken;
        };

        var options = Options(degraded: 3);
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        var first = await WaitFor(options, s => s.Health == ServiceHealth.Healthy && s.ProcessId is not null, "первый старт");

        started = true;
        var duringFlaky = await WaitFor(options,
            s => s.Health == ServiceHealth.Degraded && Volatile.Read(ref step) >= 12,
            "двенадцать проверок с чередованием Broken/UpstreamDown");

        Assert.Equal(0, duringFlaky.RestartCount);
        Assert.Equal(first.ProcessId, duringFlaky.ProcessId);

        // Настоящие 3 провала подряд по-прежнему приводят к перезапуску.
        phaseBroken = true;
        var restarted = await WaitFor(options, s => s.RestartCount >= 1, "перезапуск после трёх Broken подряд");
        started = false;
        Assert.Equal(1, restarted.RestartCount);

        await Stop(cts, run);
    }

    /// <summary>
    /// После срыва старта (NZ-START-TIMEOUT) супервизор сам гасит процесс и не должен
    /// на следующем тике писать в журнал ложное «процесс исчез» (отчёт NZ-CEAFDE, 16.12).
    /// </summary>
    [Fact]
    public async Task FailedStartDoesNotLogMisleadingProcessVanished()
    {
        var service = new FakeService { Answer = ServiceCheck.Broken };
        var options = Options(maxRestarts: 1);
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        await WaitFor(options, s => s.Health == ServiceHealth.Faulted, "исчерпание попыток при срыве старта");

        await Stop(cts, run);

        var log = File.ReadAllText(options.LogPath!);
        Assert.Contains("проба: не запустился — [NZ-START-TIMEOUT]", log);
        Assert.Contains("проба: перезапуск #1", log);
        Assert.DoesNotContain("проба: процесс исчез", log);
    }

    /// <summary>Служба, всегда падающая с постоянным отказом драйвера.</summary>
    private sealed class StuckDriverService : SupervisedService
    {
        public override string Name => "драйвер";

        public override IReadOnlyList<string> EngineProcessNames => [];

        public override string? ValidatePrerequisites() => null;

        public override Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken) =>
            Task.FromResult(ServiceCheck.Broken);

        protected override bool IsPermanentStartFailure(int exitCode, string? fatal) => true;

        protected override string? Advice(int exitCode, string? fatal) => "нужна полная перезагрузка компьютера";

        protected override ProcessStartInfo BuildStartInfo() => OperatingSystem.IsWindows()
            ? new("cmd.exe", "/c exit 2")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
            : new("/bin/sh")
            {
                ArgumentList = { "-c", "exit 2" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
    }

    /// <summary>
    /// При заблокированном драйвере супервизор сдаётся после одного повтора,
    /// а не тратит пять попыток по 15–32 секунды впустую (отчёт 04.12).
    /// </summary>
    [Fact]
    public async Task PermanentDriverFailureStopsAfterOneRetry()
    {
        var service = new StuckDriverService();
        var options = Options(maxRestarts: 5);
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        var state = await WaitFor(options, s => s.Health == ServiceHealth.Faulted, "ранний отказ при застрявшем драйвере");

        Assert.Equal(ProcessSupervisor.PermanentFailureRetries, state.RestartCount);
        Assert.Contains("нужна полная перезагрузка компьютера", state.LastError);

        await Stop(cts, run);
    }

    [Fact]
    public async Task UnexpectedProcessExitLogsExitCodeAndEngineErrorsParsesCrash()
    {
        var service = new FakeService();
        var options = Options(maxRestarts: 2);
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        await WaitFor(options, s => s.Health == ServiceHealth.Healthy && s.ProcessId is not null, "первый старт");

        service.Current!.Kill();
        await WaitFor(options, s => s.RestartCount >= 1 && s.Health == ServiceHealth.Healthy, "перезапуск после исчезновения");
        await Stop(cts, run);

        var log = File.ReadAllText(options.LogPath!);
        Assert.Contains("проба: процесс исчез — процесс завершился с кодом", log);

        // Проверяем разбор такой строки из supervisor.log в EngineErrors.ScanReport.
        var crashLog = "2026-12-09 19:47:31 winws2: процесс исчез — процесс завершился с кодом -1073741819 (0xC0000005) [NZ-SYS-CRASH]\n";
        var now = new DateTimeOffset(2026, 12, 9, 20, 0, 0, TimeSpan.FromHours(3));
        var findings = EngineErrors.ScanReport(null, null, [("supervisor.log", crashLog)], now);
        Assert.Contains(findings, f => f.Code == "NZ-SYS-CRASH");
    }

    [Fact]
    public void EngineErrors_ScanReport_skips_stale_gui_log_entries_but_keeps_fresh_and_dateless()
    {
        var now = new DateTimeOffset(2026, 12, 9, 19, 47, 0, TimeSpan.FromHours(3));
        var staleOnly = """
            2026-11-06 18:18:28  System.DllNotFoundException: Dll was not found.
               at _app_exit_callback()
            """;

        Assert.Empty(EngineErrors.ScanReport(null, null, [("gui.log", staleOnly)], now));

        var mixed = """
            2026-11-06 18:18:28  System.DllNotFoundException: Old crash
               at OldFrame()

            2026-12-08 12:00:00  System.InvalidOperationException: Fresh crash
               at FreshFrame()
            """;

        var mixedFindings = EngineErrors.ScanReport(null, null, [("gui.log", mixed)], now);
        var finding = Assert.Single(mixedFindings);
        Assert.Equal("NZ-GUI-CRASH", finding.Code);
        Assert.Equal(1, finding.Count);
        Assert.Contains("Fresh crash", finding.Sample);

        var dateless = "System.InvalidOperationException: No timestamp";
        var datelessFindings = EngineErrors.ScanReport(null, null, [("gui.log", dateless)], now);
        Assert.Single(datelessFindings, f => f.Code == "NZ-GUI-CRASH");
    }

    [Fact]
    public void EngineErrors_ScanReport_skips_stale_supervisor_log_entries_but_keeps_fresh_and_dateless()
    {
        var now = new DateTimeOffset(2026, 12, 10, 11, 25, 0, TimeSpan.FromHours(3));
        var staleSupervisor = """
            2026-11-26 12:43:48 sing-box: функциональная проверка не прошла за отведённое время
            sing-box: Cannot create a file when that file already exists.
            2026-11-27 10:00:00 sing-box: процесс завершился с кодом 1: Cannot create a file when that file already exists.
            """;

        Assert.Empty(EngineErrors.ScanReport(null, null, [
            ("supervisor.log", staleSupervisor),
            ("supervisor.1.log", staleSupervisor),
        ], now));

        var mixed = staleSupervisor + "\n2026-12-09 19:47:31 winws2: процесс исчез — процесс завершился с кодом -1073741819 (0xC0000005) [NZ-SYS-CRASH]\n";
        var mixedFindings = EngineErrors.ScanReport(null, null, [("supervisor.log", mixed)], now);
        var finding = Assert.Single(mixedFindings);
        Assert.Equal("NZ-SYS-CRASH", finding.Code);

        var dateless = "sing-box: функциональная проверка не прошла за отведённое время";
        var datelessFindings = EngineErrors.ScanReport(null, null, [("supervisor.log", dateless)], now);
        Assert.Single(datelessFindings, f => f.Code == EngineErrors.StartTimeout);
    }

    [Fact]
    public void EngineErrors_ScanReport_skips_stale_update_and_tg_ws_proxy_logs_by_timestamp_and_banner()
    {
        var now = new DateTimeOffset(2026, 12, 10, 16, 50, 0, TimeSpan.FromHours(3));

        var staleUpdate = "2026.11.27 00:09:08 ERROR 32 Copying File C:\\NetZapret\\engines\\zapret\\exe\\Monkey64.sys\n";
        Assert.Empty(EngineErrors.ScanReport(null, null, [("update.log", staleUpdate)], now));

        var freshUpdate = staleUpdate + "2026.12.09 10:00:00 ERROR 32 Copying File Monkey64.sys\n";
        var updFindings = EngineErrors.ScanReport(null, null, [("update.log", freshUpdate)], now);
        var upd = Assert.Single(updFindings);
        Assert.Equal("NZ-UPD-LOCKED", upd.Code);
        Assert.Equal(1, upd.Count);

        var tgLog = """
            2026-11-20T13:00:00.000000Z  WARN tg_ws_proxy_rs::ws_client: TCP connect: (os error 10013)
            [супервизор] === запуск tg-ws-proxy (PID 100, 2026-11-25 10:00:00) ===
            cannot bind 127.0.0.1:1443: (os error 10048)
            [супервизор] === запуск tg-ws-proxy (PID 200, 2026-12-10 16:49:15) ===
            2026-12-10T13:49:15.096238Z  WARN tg_ws_proxy_rs::ws_client: TCP connect: (os error 10013)
            """;
        var tgFindings = EngineErrors.ScanReport(null, null, [("tg-ws-proxy.log", tgLog)], now);
        var tg = Assert.Single(tgFindings);
        Assert.Equal("NZ-FW-BLOCKED", tg.Code);
        Assert.Equal(1, tg.Count);
    }

    /// <summary>
    /// После длительной стабильной работы счётчик RestartCount сбрасывается (отчёт NZ-DD8569, 12.12):
    /// одиночные сбои раз в сутки не должны накапливаться до «постоянно падает» и Faulted.
    /// </summary>
    [Fact]
    public async Task RestartCountResetsAfterSustainedHealthyUptime()
    {
        var clock = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        var service = new FakeService();
        var options = new SupervisorOptions
        {
            CheckInterval = TimeSpan.FromMilliseconds(60),
            ReadinessTimeout = TimeSpan.FromSeconds(2),
            RestartBackoff = TimeSpan.FromMilliseconds(10),
            MaxRestartBackoff = TimeSpan.FromMilliseconds(40),
            MaxRestarts = 2,
            DegradedChecksBeforeRestart = 3,
            RestartResetWindow = TimeSpan.FromSeconds(10),
            SleepJumpThreshold = TimeSpan.FromHours(1),
            RegisterPowerNotifications = false,
            UtcNow = () => clock,
            StatePath = Path.Combine(_dir, "supervisor.state.json"),
            LogPath = Path.Combine(_dir, "supervisor.log"),
        };
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);
        await WaitFor(options, s => s.Health == ServiceHealth.Healthy && s.ProcessId is not null, "первый старт");

        // Первый сбой → RestartCount = 1.
        service.Current!.Kill();
        var afterFirst = await WaitFor(options, s => s.RestartCount == 1 && s.Health == ServiceHealth.Healthy, "первый перезапуск");
        Assert.Equal(1, afterFirst.RestartCount);

        // Половина окна стабильной работы — счётчик ещё держится.
        clock = clock.AddSeconds(5);
        await Task.Delay(180);
        Assert.Equal(1, service.RestartCount);

        // Полное окно стабильной работы — счётчик сбрасывается в 0.
        clock = clock.AddSeconds(6);
        var reset = await WaitFor(options, s => s.RestartCount == 0 && s.Health == ServiceHealth.Healthy, "сброс RestartCount");
        Assert.Equal(0, reset.RestartCount);

        // Повторный редкий сбой начинает отсчёт заново (1, не 2).
        service.Current!.Kill();
        var afterSecond = await WaitFor(options, s => s.RestartCount == 1 && s.Health == ServiceHealth.Healthy, "второй редкий перезапуск");
        Assert.Equal(1, afterSecond.RestartCount);

        await Stop(cts, run);
        Assert.Contains("счётчик перезапусков (1) сброшен", File.ReadAllText(options.LogPath!));
    }

    /// <summary>Время во сне не засчитывается как стабильная работа для сброса RestartCount.</summary>
    [Fact]
    public async Task SleepDurationDoesNotResetRestartCount()
    {
        var clock = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        var service = new FakeService();
        var options = new SupervisorOptions
        {
            CheckInterval = TimeSpan.FromMilliseconds(60),
            ReadinessTimeout = TimeSpan.FromSeconds(2),
            RestartBackoff = TimeSpan.FromMilliseconds(10),
            MaxRestartBackoff = TimeSpan.FromMilliseconds(40),
            MaxRestarts = 5,
            DegradedChecksBeforeRestart = 3,
            RestartResetWindow = TimeSpan.FromMinutes(15),
            SleepJumpThreshold = TimeSpan.FromSeconds(30),
            ResumeSettleDelay = TimeSpan.Zero,
            RegisterPowerNotifications = false,
            UtcNow = () => clock,
            StatePath = Path.Combine(_dir, "supervisor.state.json"),
            LogPath = Path.Combine(_dir, "supervisor.log"),
        };
        using var cts = new CancellationTokenSource();

        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = new ProcessSupervisor([service], options);
        supervisor.OnEvent = line =>
        {
            if (line.Contains("выход из спящего режима", StringComparison.Ordinal))
                resumed.TrySetResult();
        };

        var run = supervisor.RunAsync(cts.Token);
        await WaitFor(options, s => s.Health == ServiceHealth.Healthy && s.ProcessId is not null, "первый старт");

        service.Current!.Kill();
        await WaitFor(options, s => s.RestartCount == 1 && s.Health == ServiceHealth.Healthy, "первый перезапуск");

        // Резкий скачок часов на 3 часа — выход из сна; RestartCount не должен сброситься.
        clock = clock.AddHours(3);
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(180);
        Assert.Equal(1, service.RestartCount);

        await Stop(cts, run);
    }

    /// <summary>
    /// Пока медленная вторая служба ещё ждёт готовности (dnscrypt/sing-box 10–30 с),
    /// PID уже поднятой первой и стартующей второй обязаны лежать в supervisor.state.json —
    /// иначе Doctor.Orphans ругается «Движки без присмотра» (отчёт NZ-288988, 13.12).
    /// </summary>
    [Fact]
    public async Task StateFileReceivesPidOfFirstServiceWhileSecondIsStillStarting()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new FakeService("winws2");
        var second = new FakeService("dnscrypt") { ReadyGate = gate.Task };
        var options = new SupervisorOptions
        {
            CheckInterval = TimeSpan.FromMilliseconds(60),
            ReadinessTimeout = TimeSpan.FromSeconds(10),
            RegisterPowerNotifications = false,
            StatePath = Path.Combine(_dir, "supervisor.state.json"),
            LogPath = Path.Combine(_dir, "supervisor.log"),
        };
        using var cts = new CancellationTokenSource();

        var run = new ProcessSupervisor([first, second], options).RunAsync(cts.Token);

        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            SupervisorState? snapshot = null;
            while (DateTime.UtcNow < deadline)
            {
                if (second.ProcessId is not null)
                {
                    var s = SupervisorState.Load(options.StatePath);
                    if (s is not null
                        && s.Services.Any(x => x.Name == "winws2" && x.ProcessId == first.ProcessId && x.Health == ServiceHealth.Healthy)
                        && s.Services.Any(x => x.Name == "dnscrypt" && x.ProcessId == second.ProcessId))
                    {
                        snapshot = s;
                        break;
                    }
                }

                await Task.Delay(25);
            }

            Assert.NotNull(snapshot);
            Assert.False(gate.Task.IsCompleted);
        }
        finally
        {
            gate.TrySetResult();
            await Stop(cts, run);
        }
    }

    /// <summary>
    /// Отчёт NZ-C4E025 (23.12): при кратковременном отказе <c>Process.Start</c> с
    /// <c>ERROR_ACCESS_DENIED (5)</c> или <c>ERROR_SHARING_VIOLATION (32)</c> (антивирус держит файл)
    /// служба мягко повторяет запуск без траты перезапуска супервизора; при постоянной ошибке
    /// вроде <c>ERROR_FILE_NOT_FOUND (2)</c> повтора нет.
    /// </summary>
    [Fact]
    public async Task SupervisedService_retries_transient_win32_start_errors_and_fails_immediately_on_non_transient()
    {
        int transientAttempts = 0;
        var recovering = new FakeService("transient-ok")
        {
            StartRetryDelays = [TimeSpan.Zero, TimeSpan.Zero],
            StartProcessFunc = info =>
            {
                transientAttempts++;
                if (transientAttempts == 1)
                    throw new System.ComponentModel.Win32Exception(5, "Access is denied");
                if (transientAttempts == 2)
                    throw new System.ComponentModel.Win32Exception(32, "Sharing violation");
                return Process.Start(info);
            },
        };

        try
        {
            bool started = await recovering.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.True(started, $"Ожидали успешный запуск после повтора, ошибка: {recovering.LastError}");
            Assert.Equal(3, transientAttempts);
            Assert.Null(recovering.LastErrorCode);
        }
        finally
        {
            await recovering.StopAsync(CancellationToken.None);
            recovering.Dispose();
        }

        int exhaustedAttempts = 0;
        using var exhausted = new FakeService("transient-fail")
        {
            StartRetryDelays = [TimeSpan.Zero, TimeSpan.Zero],
            StartProcessFunc = _ =>
            {
                exhaustedAttempts++;
                throw new System.ComponentModel.Win32Exception(5, "Access is denied");
            },
        };
        Assert.False(await exhausted.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal(3, exhaustedAttempts);
        Assert.Equal(EngineErrors.StartFailed, exhausted.LastErrorCode);

        int nonTransientAttempts = 0;
        using var nonTransient = new FakeService("non-transient")
        {
            StartRetryDelays = [TimeSpan.Zero, TimeSpan.Zero],
            StartProcessFunc = _ =>
            {
                nonTransientAttempts++;
                throw new System.ComponentModel.Win32Exception(2, "File not found");
            },
        };
        Assert.False(await nonTransient.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal(1, nonTransientAttempts);
        Assert.Equal(EngineErrors.StartFailed, nonTransient.LastErrorCode);
    }

    /// <summary>
    /// Отчёт NZ-9B362D (27.12): если процесс пережил <c>Process.Kill</c> (завис в ядре Wintun/PnP),
    /// <see cref="SupervisedService.StopAsync"/> не глотает <c>TimeoutException</c>, а фиксирует
    /// <c>NZ-PROC-STUCK</c> с его PID; супервизор не плодит новые процессы поверх заблокированного кэша
    /// и сдаётся после одной проверки, не расходуя все 5 перезапусков.
    /// </summary>
    [Fact]
    public async Task ProcessSurvivingKillRecordsStuckPidAndFaultsWithoutSpinningNewProcesses()
    {
        int startCount = 0;
        int? leakedPid = null;
        var serviceLogPath = Path.Combine(_dir, "stuck-service.log");
        var service = new FakeService("sing-box")
        {
            Answer = ServiceCheck.Broken,
            ReadinessPollInterval = TimeSpan.FromMilliseconds(30),
            OutputLogPath = serviceLogPath,
            KillWaitTimeout = TimeSpan.FromMilliseconds(150),
            StartProcessFunc = info =>
            {
                Interlocked.Increment(ref startCount);
                var p = Process.Start(info)!;
                leakedPid = p.Id;
                return p;
            },
            // Имитируем процесс, зависший в ядерном вызове драйвера и не реагирующий на Kill.
            KillProcessAction = _ => { },
        };

        var options = new SupervisorOptions
        {
            CheckInterval = TimeSpan.FromMilliseconds(60),
            ReadinessTimeout = TimeSpan.FromMilliseconds(250),
            RestartBackoff = TimeSpan.FromMilliseconds(40),
            MaxRestartBackoff = TimeSpan.FromMilliseconds(80),
            MaxRestarts = 5,
            RegisterPowerNotifications = false,
            LogNetworkChanges = false,
            StatePath = Path.Combine(_dir, "supervisor.state.json"),
            LogPath = Path.Combine(_dir, "supervisor.log"),
        };
        using var cts = new CancellationTokenSource();
        var run = new ProcessSupervisor([service], options).RunAsync(cts.Token);

        try
        {
            var faulted = await WaitFor(options, s => s.Health == ServiceHealth.Faulted, "служба сдалась из-за зависшего в ядре PID");

            Assert.NotNull(leakedPid);
            Assert.Equal(leakedPid, service.StuckProcessId);
            Assert.Equal(EngineErrors.ProcessStuckInKernel, faulted.LastErrorCode);
            Assert.Contains(leakedPid!.Value.ToString(), faulted.LastError);
            if (OperatingSystem.IsWindows())
                Assert.Contains("Перезагрузка", faulted.LastError);
            else
                Assert.Contains("Kill", faulted.LastError);
            Assert.Equal(ProcessSupervisor.PermanentFailureRetries, faulted.RestartCount);
            Assert.Equal(1, Volatile.Read(ref startCount));

            await Stop(cts, run);

            var supervisorLog = File.ReadAllText(options.LogPath!);
            Assert.Contains(EngineErrors.ProcessStuckInKernel, supervisorLog);

            var serviceLog = File.ReadAllText(serviceLogPath);
            Assert.Contains("пережил принудительное завершение (Kill)", serviceLog);
        }
        finally
        {
            if (!run.IsCompleted)
                await Stop(cts, run);

            if (leakedPid is { } pid)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (!p.HasExited)
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(3000);
                    }
                }
                catch (Exception)
                {
                }
            }

            if (leakedPid is { } finalPid)
                Assert.False(IsPingAlive(finalPid));
        }
    }

    /// <summary>
    /// Если помеченный неубиваемый PID успел освободиться к следующему перезапуску,
    /// служба снимает блокировку и поднимается штатно без перезагрузки.
    /// </summary>
    [Fact]
    public async Task StuckProcessThatFinallyExitsAllowsNextStartToRecover()
    {
        bool stillAlive = true;
        var service = new FakeService("sing-box")
        {
            IsProcessAliveByIdFunc = (_, _) => stillAlive,
        };
        service.MarkStuckProcess(42424, "sing-box");

        try
        {
            bool first = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(first);
            Assert.Equal(EngineErrors.ProcessStuckInKernel, service.LastErrorCode);
            Assert.True(service.PermanentStartFailure);
            Assert.Equal(42424, service.StuckProcessId);

            stillAlive = false;
            bool second = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.True(second, $"Ожидали успешный старт после ухода старого PID, ошибка: {service.LastError}");
            Assert.Null(service.StuckProcessId);
            Assert.Null(service.LastErrorCode);
            Assert.False(service.PermanentStartFailure);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }

    /// <summary>
    /// Отчёт NZ-C0CECD (02.01): при неожиданном падении уже работавшего процесса супервизор
    /// дочитывает последние строки stdout/stderr (<c>DrainOutputAsync</c>) до снятия диагноза,
    /// чтобы строка FATAL/паники попала и в журнал службы, и в <see cref="SupervisedService.LastError"/>.
    /// </summary>
    [Fact]
    public async Task UnexpectedExitDrainsFinalStderrBeforeDiagnosis()
    {
        var outputLog = Path.Combine(_dir, "crash-service.log");
        var service = new CrashAfterReadyService("sing-box") { OutputLogPath = outputLog };
        var options = Options(maxRestarts: 0);
        var supervisor = new ProcessSupervisor([service], options);

        using var cts = new CancellationTokenSource();
        var run = supervisor.RunAsync(cts.Token);

        try
        {
            var snap = await WaitFor(options, s => s.Health == ServiceHealth.Faulted, "служба упала после готовности");

            Assert.NotNull(snap.LastError);
            Assert.Contains("boom-after-ready", snap.LastError, StringComparison.Ordinal);

            await Stop(cts, run);

            var logText = File.ReadAllText(outputLog);
            Assert.Contains("FATAL[0001] boom-after-ready", logText, StringComparison.Ordinal);
        }
        finally
        {
            if (!run.IsCompleted)
            {
                cts.Cancel();
                try { await run.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            }
            service.Dispose();
        }
    }

    private sealed class CrashAfterReadyService(string name) : SupervisedService
    {
        public override string Name => name;

        public override IReadOnlyList<string> EngineProcessNames => [];

        public override string? ValidatePrerequisites() => null;

        public override Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken) =>
            Task.FromResult(ServiceCheck.Healthy);

        protected override ProcessStartInfo BuildStartInfo()
        {
            if (OperatingSystem.IsWindows())
            {
                var info = new ProcessStartInfo("cmd.exe")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                info.ArgumentList.Add("/c");
                info.ArgumentList.Add("ping -n 2 127.0.0.1 >nul & echo FATAL[0001] boom-after-ready 1>&2 & exit /b 2");
                return info;
            }

            var unix = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            unix.ArgumentList.Add("-c");
            unix.ArgumentList.Add("sleep 0.3; echo 'FATAL[0001] boom-after-ready' >&2; exit 2");
            return unix;
        }
    }
}

/// <summary>Состояние службы словами — одно для окна, трея и nz status.</summary>
public sealed class EngineStatusTests
{
    private static ServiceState State(ServiceHealth health, string? error = null, int? pid = null) => new()
    {
        Name = "sing-box",
        Health = health,
        ProcessId = pid,
        LastError = error,
        HealthSince = new DateTimeOffset(2026, 9, 26, 23, 30, 0, DateTimeOffset.Now.Offset),
    };

    [Fact]
    public void AHealthyEngineShowsItsProcess() =>
        Assert.Equal("работает, процесс 6784", EngineHealth.Status(State(ServiceHealth.Healthy, pid: 6784)));

    /// <summary>Замена выбранному серверу (30.09): туннель здоров, но сказать о ней надо.</summary>
    [Fact]
    public void AHealthyEngineShowsItsRemark() =>
        Assert.Equal(
            "работает, процесс 6784 · временная замена — выбранный «Эстония» не отвечал",
            EngineHealth.Status(State(ServiceHealth.Healthy, pid: 6784) with
            {
                Remark = "временная замена — выбранный «Эстония» не отвечал",
            }));

    /// <summary>У больной службы говорит причина, а не примечание.</summary>
    [Fact]
    public void ASickEngineDoesNotShowTheRemark() =>
        Assert.DoesNotContain(
            "замена",
            EngineHealth.Status(State(ServiceHealth.Degraded, "трафик не проходит") with { Remark = "временная замена" }));

    [Fact]
    public void ADegradedEngineSaysWhyAndSince() =>
        Assert.Equal(
            "выходы подписки не отвечают — трафик идёт мимо туннеля · с 23:30",
            EngineHealth.Status(State(ServiceHealth.Degraded, "выходы подписки не отвечают — трафик идёт мимо туннеля")));

    [Fact]
    public void WithoutAReasonDegradedStillSaysSomething() =>
        Assert.Equal("запущен, но не отвечает · с 23:30", EngineHealth.Status(State(ServiceHealth.Degraded)));

    [Fact]
    public void AStoppedEngineHasNoTime() =>
        Assert.Equal("остановлен", EngineHealth.Status(State(ServiceHealth.Stopped)));
}

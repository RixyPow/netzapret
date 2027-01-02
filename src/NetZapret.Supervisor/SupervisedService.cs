using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using NetZapret.Core;
using NetZapret.Proxy;

namespace NetZapret.Supervisor;

/// <summary>
/// Чем кончилась функциональная проверка службы.
/// </summary>
/// <remarks>
/// Главное здесь — что <see cref="UpstreamDown"/> отделён от
/// <see cref="Broken"/>. Снаружи оба выглядят одинаково: трафик не идёт.
/// Но лечатся они противоположным, и перезапуск во втором случае — чистый
/// вред: движок гаснет на восемнадцать секунд и поднимается в ту же
/// мёртвую подписку.
/// </remarks>
public enum ServiceCheck
{
    /// <summary>Работает.</summary>
    Healthy,

    /// <summary>Сломан сам движок — перезапуск уместен.</summary>
    Broken,

    /// <summary>
    /// Движок исправен, но наружу не доходит: выход мёртв.
    /// </summary>
    /// <remarks>
    /// Распознаётся по тому, что Clash API движка отвечает. Отвечает —
    /// значит процесс жив, слушает и обрабатывает запросы; всё, что
    /// не доходит дальше, лежит за пределами нашей власти.
    /// </remarks>
    UpstreamDown,
}

public enum ServiceHealth
{
    /// <summary>Не запускался или остановлен намеренно.</summary>
    Stopped,

    /// <summary>Процесс жив и функциональная проверка пройдена.</summary>
    Healthy,

    /// <summary>Процесс жив, но функциональная проверка не проходит.</summary>
    Degraded,

    /// <summary>Процесс умер.</summary>
    Dead,

    /// <summary>Перезапуски исчерпаны, служба сдалась.</summary>
    Faulted,
}

/// <summary>
/// Служба под присмотром супервизора.
/// </summary>
/// <remarks>
/// Проверка живости двухуровневая намеренно. «Процесс существует» — слабая
/// гарантия: sing-box успевает подняться и умереть по существу, оставаясь
/// живым процессом. Поэтому у каждой службы есть ещё и функциональная
/// проверка, своя для каждой.
/// </remarks>
public abstract class SupervisedService : IDisposable
{
    public abstract string Name { get; }

    /// <summary>Собственный лимит ожидания готовности службы; <c>null</c> — общий лимит супервизора.</summary>
    public virtual TimeSpan? ReadinessTimeout => null;

    /// <summary>Запущенный экземпляр движка (процесс ОС или хост-заглушка через <see cref="EngineLauncher"/>).</summary>
    protected IEngineProcess? EngineProcess { get; set; }

    /// <summary>Нативный процесс ОС, если движок запущен через <see cref="OsEngineProcess"/>.</summary>
    protected Process? Process
    {
        get => (EngineProcess as OsEngineProcess)?.Process;
        set => EngineProcess = value is null ? null : new OsEngineProcess(value);
    }

    /// <summary>
    /// Куда складывать вывод службы. Если не задан, вывод отбрасывается,
    /// но всё равно вычитывается.
    /// </summary>
    public string? OutputLogPath
    {
        get => _outputLogPath;
        set
        {
            _outputLogPath = value;
            _log?.Dispose();
            _log = value is null ? null : new RollingLog(value);
        }
    }

    private string? _outputLogPath;
    private RollingLog? _log;

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
            return;

        _log?.Dispose();
        _log = null;
    }

    /// <summary>Паузы перед повторным <see cref="Process.Start"/> при кратковременной блокировке файла (ERROR 5/32/33).</summary>
    internal IReadOnlyList<TimeSpan> StartRetryDelays { get; init; } = DefaultStartRetryDelays;

    /// <summary>Пауза между проверками готовности в <see cref="StartOnceAsync"/>, пока не пришёл <see cref="SignalReady"/>.</summary>
    internal TimeSpan ReadinessPollInterval { get; init; } = TimeSpan.FromMilliseconds(300);

    private static readonly TimeSpan[] DefaultStartRetryDelays =
    [
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromMilliseconds(1500),
    ];

    /// <summary>Точка подмены запуска дочернего процесса ОС для модульных тестов.</summary>
    internal Func<ProcessStartInfo, Process?>? StartProcessFunc { get; init; }

    /// <summary>Точка подмены запуска движка через <see cref="IEngineProcess"/> для модульных тестов.</summary>
    internal Func<ProcessStartInfo, IEngineProcess?>? StartEngineProcessFunc { get; init; }

    /// <summary>Сколько ждать выхода процесса после принудительного <see cref="Process.Kill(bool)"/>.</summary>
    internal TimeSpan KillWaitTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Точка подмены принудительного завершения процесса в модульных тестах.</summary>
    internal Action<Process>? KillProcessAction { get; init; }

    /// <summary>Точка подмены проверки живости зависшего процесса по PID в модульных тестах.</summary>
    internal Func<int, string, bool>? IsProcessAliveByIdFunc { get; init; }

    private sealed record StuckProcessInfo(int Pid, string ProcessName);

    private StuckProcessInfo? _stuckProcess;

    /// <summary>
    /// PID прежнего процесса этой службы, который пережил <see cref="Process.Kill(bool)"/>
    /// (завис в ядерном вызове драйвера Wintun/WinDivert — отчёт NZ-9B362D, 27.12).
    /// </summary>
    public int? StuckProcessId => _stuckProcess?.Pid;

    /// <summary>
    /// Помечает неубиваемый процесс этой службы от прошлого запуска (например, сироту,
    /// пережившего <c>Kill()</c> перед стартом надзора — отчёт NZ-9B362D, 27.12).
    /// </summary>
    public void MarkStuckProcess(int pid, string? processName = null)
    {
        if (pid <= 0)
            return;

        RecordStuckProcess(pid, processName ?? string.Empty);
    }

    /// <summary>
    /// Временные Win32-коды отказа при старте процесса, когда антивирус/Defender на мгновение
    /// удерживает исполняемый файл: <c>ERROR_ACCESS_DENIED (5)</c>, <c>ERROR_SHARING_VIOLATION (32)</c>,
    /// <c>ERROR_LOCK_VIOLATION (33)</c> (отчёт NZ-C4E025, 23.12).
    /// </summary>
    internal static bool IsTransientStartError(Win32Exception ex) =>
        ex.NativeErrorCode is 5 or 32 or 33;

    /// <summary>
    /// Уведомляет супервизор сразу после запуска дочернего процесса (до ожидания готовности),
    /// чтобы <c>supervisor.state.json</c> получил его PID и «Диагностика» не приняла
    /// стартующую или уже поднятую службу за «движок без присмотра» (отчёт NZ-288988, 13.12).
    /// </summary>
    internal Action? OnProcessStarted { get; set; }

    public int? ProcessId => EngineProcess is { HasExited: false } ? EngineProcess.Id : null;

    public DateTimeOffset? StartedAt { get; private set; }

    /// <summary>Монотонная отметка запуска (<see cref="Stopwatch.GetTimestamp"/>), не зависящая от скачков системных часов.</summary>
    protected long? StartedAtTicks { get; private set; }

    /// <summary>Сколько времени прошло с запуска процесса по монотонным часам.</summary>
    protected TimeSpan? ElapsedSinceStart =>
        StartedAtTicks is { } ticks ? Stopwatch.GetElapsedTime(ticks) : null;

    public int RestartCount { get; private set; }

    public string? LastError { get; protected set; }

    /// <summary>Короткий стабильный код последней ошибки (<see cref="EngineErrors"/>).</summary>
    public string? LastErrorCode { get; protected set; }

    /// <summary>Код выхода процесса при последнем падении на старте.</summary>
    public int? LastExitCode { get; protected set; }

    /// <summary>
    /// Что стоит знать о службе, которая работает; <c>null</c> — нечего.
    /// </summary>
    /// <remarks>
    /// Не ошибка: у sing-box это «временная замена выбранному серверу» —
    /// туннель здоров, но идёт не через то, что выбрал человек, и узнать
    /// об этом только из журнала было бы поздно.
    /// </remarks>
    public string? Remark { get; protected set; }

    /// <summary>
    /// Что с резолвером движка (<see cref="DnsLadder.Notice"/>); <c>null</c> — отвечает.
    /// </summary>
    /// <remarks>
    /// Отдельно от <see cref="Remark"/>: тот вкладка VPN читает как «временную
    /// замену» сервера.
    /// </remarks>
    public string? DnsNotice { get; protected set; }

    /// <summary>Не отвечает ни выбранный резолвер, ни запасной: имена не разрешаются.</summary>
    public bool DnsDown { get; protected set; }

    /// <summary>
    /// Десинк не перехватывает порты пробы рецептов (<see cref="Core.ProbePorts"/>):
    /// рядом можно поднять пробный winws2. У прочих служб — ложно.
    /// </summary>
    public virtual bool KeepsProbesOut => false;

    /// <summary>Процесс существует и не завершился.</summary>
    public bool IsProcessAlive => EngineProcess is { HasExited: false };

    /// <summary>
    /// Функциональная проверка: слушается ли порт, отвечает ли API.
    /// Для служб без наблюдаемого признака возвращает <see cref="ServiceCheck.Healthy"/>.
    /// </summary>
    /// <remarks>
    /// Исходов три, а не два, и третий добавлен по замеру 20.09: у владельца
    /// семь из девяти серверов подписки перестали отвечать, проверка трафика
    /// честно проваливалась, и супервизор перезапускал исправный движок.
    /// Восемнадцать секунд тишины, потом снова — это и есть жалоба «туннель
    /// отваливается на пару секунд». Перезапуск не чинил ничего: мёртвые
    /// серверы подписки от него не оживают.
    /// </remarks>
    public abstract Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken);

    protected abstract ProcessStartInfo BuildStartInfo();

    /// <summary>Проверяет, что всё нужное для запуска на месте.</summary>
    public abstract string? ValidatePrerequisites();

    /// <summary>
    /// Задание, в которое включаются запущенные процессы, чтобы они
    /// не пережили супервизор.
    /// </summary>
    public ProcessJob? Job { get; set; }

    /// <summary>
    /// Возвращает <c>true</c>, пока Windows находится в спящем режиме / Modern Standby.
    /// Выставляется супервизором; службы пропускают сетевые проверки во сне.
    /// </summary>
    internal Func<bool>? IsSystemSuspended { get; set; }

    /// <summary>
    /// Система вышла из спящего режима / Modern Standby: сбросить зависшие до сна
    /// соединения и ускорить перепроверку состояния.
    /// </summary>
    public virtual Task OnSystemResumeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Физический сетевой адаптер вернулся после обрыва или сменился:
    /// сбросить накопленные промахи и дать короткое окно стабилизации сети.
    /// </summary>
    public virtual void OnNetworkReturned()
    {
    }

    /// <summary>Имена процессов движка — для поиска осиротевших экземпляров.</summary>
    public abstract IReadOnlyList<string> EngineProcessNames { get; }

    /// <summary>
    /// Забыть всё, что относилось к прежнему запуску.
    /// </summary>
    /// <remarks>
    /// Базовая служба не помнит ничего; переопределяют те, кто помнит.
    /// Вызывается перед каждым стартом — в том числе перед перезапуском,
    /// который и есть тот случай, когда старая память вреднее всего.
    /// </remarks>
    protected virtual void ForgetRunState()
    {
    }

    /// <summary>
    /// Движок поднялся и отвечает — можно сказать ему то, чего он не помнит
    /// или помнит неверно.
    /// </summary>
    /// <remarks>
    /// Зовётся при каждом удачном старте, и перезапуск после сбоя — тоже
    /// старт. Неудача здесь старта не отменяет: движок уже работает.
    /// </remarks>
    protected virtual Task OnReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Перед каждым запуском процесса — то, что нужно узнать заранее (замеры для ключей).</summary>
    protected virtual Task PrepareAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Движок сейчас будет остановлен — прервать фоновые задачи до выхода процесса.</summary>
    protected virtual void OnStopping()
    {
    }

    /// <summary>Движок остановлен — прибрать то, что после него осталось снаружи.</summary>
    protected virtual void OnStopped()
    {
    }

    /// <summary>
    /// Движок вышел на старте — можно ли поправить так, чтобы сразу поднять снова.
    /// </summary>
    /// <param name="fatal">Строка отказа движка; <c>null</c> — он ничего не сказал.</param>
    /// <returns><c>true</c> — поправлено, пробовать снова.</returns>
    protected virtual bool RepairAfterFailedStart(string? fatal) => false;

    /// <summary>
    /// Асинхронный вариант <see cref="RepairAfterFailedStart"/> (например, выгрузка
    /// застрявшего драйвера WinDivert при <c>0x8032000A</c> перед повтором запуска).
    /// </summary>
    protected virtual Task<bool> RepairAfterFailedStartAsync(
        string? fatal, int repairs, CancellationToken cancellationToken) =>
        Task.FromResult(RepairAfterFailedStart(fatal));

    /// <summary>Сколько раз за один старт чинить и пробовать снова.</summary>
    /// <remarks>
    /// В публичной подписке кривых ключей бывает несколько, и каждый — свой
    /// запуск движка; бесконечная починка спрятала бы поломку самого конфига.
    /// </remarks>
    private const int MaxStartRepairs = 20;

    public async Task<bool> StartAsync(TimeSpan readinessTimeout, CancellationToken cancellationToken)
    {
        for (int repairs = 0; ; repairs++)
        {
            var (started, died) = await StartOnceAsync(readinessTimeout, cancellationToken);

            if (started || !died || repairs >= MaxStartRepairs
                || !await RepairAfterFailedStartAsync(_fatal, repairs, cancellationToken).ConfigureAwait(false))
            {
                return started;
            }

            EngineProcess?.Dispose();
            EngineProcess = null;
            StartedAt = null;
            StartedAtTicks = null;
        }
    }

    /// <summary>Мгновенный сигнал циклу ожидания готовности из насоса вывода (без паузы 300 мс).</summary>
    private TaskCompletionSource<bool>? _readyHint;

    /// <summary>Будит цикл ожидания готовности в <see cref="StartOnceAsync"/>, когда в выводе замечен маркер старта.</summary>
    protected void SignalReady() => Volatile.Read(ref _readyHint)?.TrySetResult(true);

    /// <returns>Поднялся ли; <c>died</c> — процесс вышел сам, а не не успел.</returns>
    private async Task<(bool Started, bool Died)> StartOnceAsync(TimeSpan readinessTimeout, CancellationToken cancellationToken)
    {
        var problem = ValidatePrerequisites();

        if (problem is not null)
        {
            LastError = problem;
            LastErrorCode = EngineErrors.EngineMissing;
            LastExitCode = null;
            return (false, false);
        }

        // Если прежний экземпляр пережил Kill() (завис в ядре Wintun/WinDivert — отчёт NZ-9B362D, 27.12),
        // сначала проверяем, отпустила ли его ОС за время backoff; пока он жив, новый процесс запускать
        // бесполезно — он упрётся в блокировку engine-cache.db или адаптера TUN.
        if (_stuckProcess is { } stuck)
        {
            if (IsStuckProcessAlive(stuck.Pid, stuck.ProcessName))
            {
                LastErrorCode = EngineErrors.ProcessStuckInKernel;
                LastExitCode = null;
                PermanentStartFailure = true;
                LastError = FormatStuckProcessError(Name, stuck.Pid);
                Note($"запуск пропущен: прежний процесс (PID {stuck.Pid}) всё ещё жив после принудительного завершения (Kill)");
                return (false, false);
            }

            Note($"прежний зависший процесс (PID {stuck.Pid}) завершился — продолжаю запуск");
            _stuckProcess = null;
        }

        // Новый процесс — новое положение. Всё, что служба помнит о прежнем
        // запуске, к нему не относится: память о прежнем обходе заставила бы
        // нас считать трафик уведённым, когда он идёт в туннель. Группу
        // выбора свежий движок берёт из своего кэша, а не из конфига, —
        // её на место ставит OnReadyAsync.
        ForgetRunState();
        _fatal = null;
        LastErrorCode = null;
        LastExitCode = null;
        PermanentStartFailure = false;

        try
        {
            await PrepareAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Подготовка — не запуск: не вышла, и служба поднимется с прежними ключами.
            Note("подготовка к запуску не удалась: " + ex.GetBaseException().Message);
        }

        var startInfo = BuildStartInfo();
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                EngineProcess = StartEngineProcessFunc is { } customEngine
                    ? customEngine(startInfo)
                    : StartProcessFunc is { } customOs
                        ? (customOs(startInfo) is { } osProc ? new OsEngineProcess(osProc) : null)
                        : EngineLauncher.Start(this, startInfo);
                break;
            }
            catch (Win32Exception ex) when (IsTransientStartError(ex)
                && attempt < StartRetryDelays.Count
                && !cancellationToken.IsCancellationRequested)
            {
                var delay = StartRetryDelays[attempt];
                Note($"запуск отклонён Windows (Win32 {ex.NativeErrorCode}: {ex.Message}), повтор через {(int)delay.TotalMilliseconds} мс");
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LastError = ex.GetBaseException().Message;
                LastErrorCode = EngineErrors.StartFailed;
                return (false, false);
            }
        }

        if (EngineProcess is null)
        {
            LastError = "процесс не запустился";
            LastErrorCode = EngineErrors.StartFailed;
            return (false, false);
        }

        // Включаем в задание сразу после запуска: если супервизор умрёт
        // аварийно, система погасит движок вместе с ним.
        if (Process is { } nativeProcess)
            Job?.Assign(nativeProcess);

        // Отметка начала запуска в журнале службы: RollingLog сменяет файл по размеру,
        // а не по запуску, и без отметки в длинном журнале старт текущей сессии
        // пропадает в вырезанной середине отчёта (SupportReport.ExcerptForLog).
        // Формат LaunchMarker держится без префиксного времени, так как дата уже внутри баннера
        // и на этот префикс опираются ExcerptForLog, TgProxyReport и EngineErrors.
        RecordOutput($"{LaunchMarker}{Name} (PID {EngineProcess.Id}, {DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");

        // Создаём сигнал готовности до запуска насосов вывода, чтобы не пропустить
        // маркер готовности, пришедший с первой же строкой процесса.
        var readyHint = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _readyHint, readyHint);

        // Вывод обязан вычитываться. Перенаправленный и никем не читаемый
        // конвейер заполняется и намертво блокирует дочерний процесс на записи
        // в stdout — служба при этом выглядит живой и проходит проверку порта.
        var pumps = new[]
        {
            StartOutputPump(EngineProcess.StandardOutput),
            StartOutputPump(EngineProcess.StandardError),
        };
        _outputPumps = pumps;

        StartedAt = DateTimeOffset.Now;
        StartedAtTicks = Stopwatch.GetTimestamp();
        OnProcessStarted?.Invoke();

        // Монотонные часы вместо DateTime.UtcNow защищают таймаут готовности от скачков NTP,
        // а отмена attemptCts по выходу процесса сразу прерывает проверку порта/API (ускоряя
        // ремонт битых outbounds в SingBoxService с ~2 с до десятков миллисекунд на попытку).
        var elapsed = Stopwatch.StartNew();
        using var waitExitCts = new CancellationTokenSource();
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        _ = EngineProcess.WaitForExitAsync(waitExitCts.Token).ContinueWith(
            static (t, state) =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    try { ((CancellationTokenSource)state!).Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            },
            attemptCts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            while (elapsed.Elapsed < readinessTimeout)
            {
                if (!IsProcessAlive)
                {
                    // Последнюю строку процесс пишет перед самым выходом, а насос
                    // читает её своим чередом — без ожидания причина терялась бы
                    // ровно тогда, когда она есть.
                    try
                    {
                        await Task.WhenAll(pumps).WaitAsync(TimeSpan.FromSeconds(1), cancellationToken);
                    }
                    catch (TimeoutException)
                    {
                    }

                    int exitCode = EngineProcess.ExitCode;
                    LastExitCode = exitCode;
                    RefreshExitDiagnosis(exitCode, _fatal);
                    return (false, true);
                }

                // На старте годится и мёртвый выход: движок поднялся, а чинить
                // чужие серверы не его забота. Отказать здесь значило бы вовсе
                // не дать туннелю встать, пока подписка не оживёт.
                ServiceCheck check;
                try
                {
                    check = await CheckFunctionalAsync(attemptCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Процесс успел завершиться во время проверки — сразу идём читать его код выхода.
                    continue;
                }

                if (check is not ServiceCheck.Broken)
                {
                    // Движок мог завершиться прямо во время проверки — тогда забираем
                    // его строку FATAL на следующем шаге цикла, а не считаем поднятым.
                    if (!IsProcessAlive)
                        continue;

                    LastError = null;
                    LastErrorCode = null;
                    LastExitCode = null;
                    await OnReadyAsync(cancellationToken);
                    return (true, false);
                }

                if (!IsProcessAlive)
                    continue;

                if (elapsed.Elapsed >= readinessTimeout)
                    break;

                if (readyHint is not null)
                {
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(attemptCts.Token);
                    var delayTask = Task.Delay(ReadinessPollInterval, delayCts.Token);
                    var completed = await Task.WhenAny(delayTask, readyHint.Task).ConfigureAwait(false);
                    if (ReferenceEquals(completed, readyHint.Task))
                    {
                        delayCts.Cancel();
                        Volatile.Write(ref _readyHint, null);
                        readyHint = null;
                    }
                    else
                    {
                        try { await delayTask.ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                    }
                }
                else
                {
                    try { await Task.Delay(ReadinessPollInterval, attemptCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            Volatile.Write(ref _readyHint, null);
            waitExitCts.Cancel();
        }

        LastError = "функциональная проверка не прошла за отведённое время";
        LastErrorCode = EngineErrors.StartTimeout;
        NoteReadinessTimeout(readinessTimeout);
        return (false, false);
    }

    /// <summary>Пересчитывает код, совет и признак неустранимости отказа старта.</summary>
    protected void RefreshExitDiagnosis(int exitCode, string? fatal)
    {
        var diagnosis = DiagnoseExit(exitCode, fatal);
        LastErrorCode = diagnosis?.Code;
        PermanentStartFailure = diagnosis?.Permanent == true || IsPermanentStartFailure(exitCode, fatal);
        var advice = diagnosis?.Advice ?? Advice(exitCode, fatal);
        LastError = ExitReason(exitCode, fatal)
            + (advice is not null ? " — " + advice : string.Empty);
    }

    /// <summary>Вызывается, когда процесс остался жив, но не прошёл проверку готовности за отведённое время.</summary>
    protected internal virtual void NoteReadinessTimeout(TimeSpan timeout)
    {
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (EngineProcess is null)
        {
            StartedAt = null;
            StartedAtTicks = null;
            return;
        }

        try
        {
            // Отменяем фоновые задачи (перебор серверов, прогрев) ДО остановки процесса:
            // иначе во время штатного выхода sing-box закрывает Clash API раньше OnStopped(),
            // и фоновый перебор успевает списать Connection refused в промахи всей подписке (NZ-4B40E9, 17.12).
            OnStopping();

            bool wasAlive = !EngineProcess.HasExited;
            ConsoleInterrupt.StopResult? gentle = null;
            try
            {
                if (wasAlive && Process is { } nativeToStop)
                    gentle = await StopGentlyDetailedAsync(nativeToStop, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Отмена или сбой мягкой остановки не должны оставлять живой движок (TUN/порты):
                // переходим к принудительному Kill ниже.
                gentle = new ConsoleInterrupt.StopResult(false, ex.GetBaseException().Message, 0);
            }

            bool stoppedGently = gentle?.Stopped == true;

            if (wasAlive && UsesGentleStop && stoppedGently && LogGentleStopSuccess)
                Note($"остановлен штатно (Ctrl+C) за {gentle!.ElapsedMs} мс");

            if (!stoppedGently && !EngineProcess.HasExited)
            {
                int pid = EngineProcess.Id;
                string procName = Process is { } nativeProc ? TryGetProcessName(nativeProc) : string.Empty;

                if (wasAlive && UsesGentleStop)
                {
                    var why = string.IsNullOrWhiteSpace(gentle?.Reason) ? string.Empty : $" ({gentle.Reason})";
                    Note($"мягкая остановка (Ctrl+C) не сработала{why} — завершаю процесс принудительно (Kill)");
                }

                try
                {
                    if (KillProcessAction is { } killAction && Process is { } nativeToKill)
                        killAction(nativeToKill);
                    else
                        EngineProcess.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Процесс успел завершиться сам между проверкой и Kill.
                }
                catch (Win32Exception ex)
                {
                    // На Windows TerminateProcess по процессу, уже застрявшему в ядре при завершении,
                    // может вернуть ERROR_ACCESS_DENIED (5) — не глотаем: проверяем выход ниже.
                    Note($"принудительное завершение (Kill) для PID {pid} вернуло Win32 {ex.NativeErrorCode}: {ex.Message}");
                }

                if (!SafeHasExited(EngineProcess))
                {
                    try
                    {
                        await EngineProcess.WaitForExitAsync(CancellationToken.None)
                            .WaitAsync(KillWaitTimeout)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // Не глотаем таймаут после Kill: если процесс пережил Kill()
                        // (завис в драйвере ядра Windows, например Wintun/PnP — отчёт NZ-9B362D, 27.12),
                        // запоминаем его PID, чтобы супервизор не крутил холостые перезапуски
                        // поверх заблокированного файла кэша и адаптера TUN.
                        if (!SafeHasExited(EngineProcess))
                            RecordStuckProcess(pid, procName);
                    }
                    catch (Win32Exception)
                    {
                        if (IsStuckProcessAlive(pid, procName))
                            RecordStuckProcess(pid, procName);
                    }
                }
            }
        }
        catch (Exception)
        {
            // Мог завершиться сам между проверкой и вызовом.
        }
        finally
        {
            _outputPumps = null;
            EngineProcess?.Dispose();
            EngineProcess = null;
            StartedAt = null;
            StartedAtTicks = null;
            OnStopped();
        }
    }

    /// <summary>Использует ли служба мягкую остановку до принудительного <c>Kill</c>.</summary>
    protected virtual bool UsesGentleStop => false;

    /// <summary>Писать ли в журнал службы и успешную штатную остановку по Ctrl+C (для отладки гонок Wintun).</summary>
    protected virtual bool LogGentleStopSuccess => false;

    /// <summary>
    /// Штатная остановка до <c>Kill</c>; <c>true</c> — процесс вышел сам.
    /// </summary>
    /// <remarks>
    /// По умолчанию её нет: прокси Telegram на диск при выходе ничего
    /// не дописывает, и ждать его незачем.
    /// </remarks>
    protected virtual Task<bool> StopGentlyAsync(Process process, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    /// <summary>Расширенная мягкая остановка с причиной отказа для журнала.</summary>
    protected virtual async Task<ConsoleInterrupt.StopResult> StopGentlyDetailedAsync(
        Process process,
        CancellationToken cancellationToken)
    {
        bool ok = await StopGentlyAsync(process, cancellationToken).ConfigureAwait(false);
        return new ConsoleInterrupt.StopResult(ok, ok ? null : "отказ мягкой остановки", 0);
    }

    internal void NoteRestart() => RestartCount++;

    /// <summary>Обнуляет счётчик перезапусков после длительной стабильной работы службы.</summary>
    internal void ResetRestarts() => RestartCount = 0;

    /// <summary>
    /// Фиксирует код выхода и диагноз, когда уже работавший процесс завершился сам.
    /// Вызывается до <see cref="StopAsync"/>, пока объект <see cref="Process"/> не освобождён.
    /// </summary>
    /// <remarks>
    /// В отчёте NZ-A4423C (09.12) winws2 молча исчезал сериями без строк в stderr, а
    /// супервизор писал только «процесс исчез» без кода выхода — нельзя было отличить
    /// падение памяти (0xC0000005) от снятия процесса снаружи.
    /// </remarks>
    internal int? RecordUnexpectedExit()
    {
        var process = EngineProcess;
        if (process is null)
            return null;

        int exitCode;
        try
        {
            if (!process.HasExited)
                return null;

            exitCode = process.ExitCode;
        }
        catch (Exception)
        {
            return null;
        }

        LastExitCode = exitCode;
        RefreshExitDiagnosis(exitCode, _fatal);
        return exitCode;
    }

    /// <summary>Служба снова здорова: прежняя причина больше не действует.</summary>
    internal void Recovered()
    {
        LastError = null;
        LastErrorCode = null;
        LastExitCode = null;
        PermanentStartFailure = false;
        _stuckProcess = null;
    }

    private void RecordStuckProcess(int pid, string processName)
    {
        _stuckProcess = new StuckProcessInfo(pid, processName);
        PermanentStartFailure = true;
        LastErrorCode = EngineErrors.ProcessStuckInKernel;
        LastExitCode = null;
        LastError = FormatStuckProcessError(Name, pid);
        Note($"[{EngineErrors.ProcessStuckInKernel}] процесс (PID {pid}) пережил принудительное завершение (Kill) "
            + $"за {KillWaitTimeout.TotalSeconds:0.#} с — вероятно, застрял в драйвере ядра Windows; "
            + "поможет полная перезагрузка компьютера");
    }

    internal static string FormatStuckProcessError(string serviceName, int pid) =>
        OperatingSystem.IsWindows()
            ? $"процесс {serviceName} (PID {pid}) завис в ядре Windows и не завершился после Kill — "
                + "пока он висит, адаптер TUN и файл кэша заблокированы. "
                + "Поможет только полная перезагрузка компьютера (именно «Перезагрузка», не «Завершение работы»)"
            : $"процесс {serviceName} (PID {pid}) не завершился после Kill — "
                + "пока он удерживает адаптер TUN или файл кэша, повторный запуск невозможен.";

    /// <summary>
    /// Проверяет по <c>/proc/&lt;pid&gt;/stat</c>, находится ли процесс на Linux в состоянии зомби (<c>Z</c>/<c>X</c>).
    /// </summary>
    /// <remarks>
    /// Проверено вживую на Ubuntu 24.04 (02.01.2027): .NET <c>Process.GetProcessesByName</c> включает
    /// уже мёртвые зомби-процессы (<c>[sing-box] &lt;defunct&gt;</c>), у которых <c>HasExited == false</c>,
    /// и один зомби от чужого родителя блокировал старт движков ложным <c>NZ-PROC-STUCK</c>.
    /// Зомби не держит ни TUN, ни сокетов, ни файловых замков.
    /// </remarks>
    internal static bool IsLinuxZombie(int pid)
    {
        if (!OperatingSystem.IsLinux() || pid <= 0)
            return false;

        try
        {
            var statPath = $"/proc/{pid}/stat";
            if (!File.Exists(statPath))
                return false;

            return IsZombieStatLine(File.ReadAllText(statPath));
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool IsZombieStatLine(string? statLine)
    {
        if (string.IsNullOrWhiteSpace(statLine))
            return false;

        // Имя процесса в скобках (comm) может содержать пробелы и скобки — ищем последнюю ')'.
        int close = statLine.LastIndexOf(')');
        if (close < 0)
            return false;

        for (int i = close + 1; i < statLine.Length; i++)
        {
            if (char.IsWhiteSpace(statLine[i]))
                continue;

            return statLine[i] is 'Z' or 'X';
        }

        return false;
    }

    private bool IsStuckProcessAlive(int pid, string expectedName)
    {
        if (IsProcessAliveByIdFunc is { } check)
            return check(pid, expectedName);

        if (IsLinuxZombie(pid))
            return false;

        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited
                && (string.IsNullOrEmpty(expectedName)
                    || string.Equals(proc.ProcessName, expectedName, StringComparison.OrdinalIgnoreCase));
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            // Процесс в состоянии зависания/завершения в ядре может отдавать AccessDenied:
            // считаем его ещё не освобождённым системой.
            return true;
        }
    }

    private static string TryGetProcessName(Process process)
    {
        try { return process.ProcessName; }
        catch (Exception) { return string.Empty; }
    }

    private static bool SafeHasExited(IEngineProcess process)
    {
        try { return process.HasExited; }
        catch (Win32Exception) { return false; }
        catch (Exception) { return true; }
    }

    /// <summary>
    /// Последний старт сорвался по причине, которую повторными перезапусками процесса
    /// не вылечить (например, застрявший в памяти ядра драйвер Wintun или WinDivert).
    /// </summary>
    public bool PermanentStartFailure { get; private set; }

    /// <summary>Насосы чтения stdout/stderr текущего процесса — дожидаемся их при неожиданном падении.</summary>
    private Task[]? _outputPumps;

    /// <summary>
    /// Дожидается дочитки stdout/stderr уже завершившегося процесса (до 500 мс), чтобы последние
    /// строки (<c>FATAL</c>, стек Go-паники) успели попасть в журнал и в <see cref="_fatal"/>
    /// до диагностики и перезапуска (отчёт NZ-C0CECD, 02.01).
    /// </summary>
    internal async Task DrainOutputAsync(CancellationToken cancellationToken)
    {
        var pumps = Interlocked.Exchange(ref _outputPumps, null);
        if (pumps is null)
            return;

        try
        {
            await Task.WhenAll(pumps).WaitAsync(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    private Task StartOutputPump(StreamReader reader) =>
        Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    if (IsFailureLine(line))
                        _fatal = line;

                    Observe(line);
                    RecordOutput(line);
                }
            }
            catch (Exception)
            {
                // Поток закрывается вместе с процессом — это штатное завершение насоса.
            }
        });

    /// <summary>Последняя строка FATAL от движка в этом запуске; пишет насос, читает старт.</summary>
    private volatile string? _fatal;

    /// <summary>Строка вывода, называющая причину отказа: у sing-box — FATAL.</summary>
    protected virtual bool IsFailureLine(string line) => line.Contains("FATAL", StringComparison.Ordinal);

    /// <summary>Что значит код выхода или строка отказа движка и что делать; <c>null</c> — сказать нечего.</summary>
    protected virtual string? Advice(int exitCode, string? fatal) => null;

    /// <summary>Повторять ли старт до <see cref="SupervisorOptions.MaxRestarts"/> или остановиться раньше.</summary>
    protected virtual bool IsPermanentStartFailure(int exitCode, string? fatal) =>
        DiagnoseExit(exitCode, fatal)?.Permanent == true;

    /// <summary>Полный разбор кода выхода и строки отказа в едином справочнике <see cref="EngineErrors"/>.</summary>
    protected virtual EngineErrorMatch? DiagnoseExit(int exitCode, string? fatal) =>
        EngineErrors.DiagnoseAuxService(Name, exitCode, fatal);

    /// <summary>
    /// Почему процесс вышел на старте — словами движка, а не одним кодом.
    /// </summary>
    /// <remarks>
    /// Код 1 у sing-box значит лишь «не поднялся»: конфиг, занятый порт,
    /// оставшийся адаптер TUN — всё выходит одним кодом, а причина — строкой
    /// FATAL в его выводе. До 19.10 окно показывало только код, и человек
    /// из обсуждения №29 спрашивал, «чем может быть вызвана данная проблема»,
    /// со снимком, на котором причины не было. У владельца так же 13–17.10:
    /// пятнадцать раз «код 1», и журнал, где строку уже вытеснили.
    /// Строка проходит ту же чистку, что отчёт: снимок окна выкладывают
    /// в обсуждения, а движок называет в ошибках поля конфига.
    /// </remarks>
    public static string ExitReason(int code, string? fatal)
    {
        var reason = $"процесс завершился с кодом {code}";

        return Said(fatal) is { } said ? $"{reason}: {said}" : reason;
    }

    private static readonly System.Text.RegularExpressions.Regex FatalPrefixPattern = new(
        @"^.*?FATAL\s*(\[\d+\])?\s*",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    /// <summary>Строка отказа движка без уровня и времени, вычищенная; <c>null</c> — пусто.</summary>
    protected static string? Said(string? fatal)
    {
        if (fatal is null)
            return null;

        var said = SupportReport.Redact(fatal, []).Trim();

        // «FATAL[0000] » — уровень и секунды от запуска; смысла в них нет.
        if (said.Contains("FATAL", StringComparison.Ordinal))
        {
            try
            {
                said = FatalPrefixPattern.Replace(said, string.Empty);
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
            }
        }

        if (said.Length == 0)
            return null;

        return said.Length > 300 ? said[..300] + "…" : said;
    }

    /// <summary>Начало строки-отметки запуска службы в её журнале.</summary>
    public const string LaunchMarker = "[супервизор] " + LaunchMarkerBody;

    private const string LaunchMarkerBody = "=== запуск ";

    /// <summary>
    /// Пишет в журнал движка строку от самого супервизора.
    /// </summary>
    /// <remarks>
    /// Нужна, когда супервизор принимает решение молча: без отметки в журнале
    /// отличить «проверка пройдена» от «проверка пропущена» можно только по
    /// исходникам, а ищут причину обычно как раз по журналу.
    /// </remarks>
    protected void Note(string line) => RecordOutput($"[супервизор {DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}");

    /// <summary>Строка вывода движка — для тех, кто по ней судит о готовности.</summary>
    protected virtual void Observe(string line)
    {
    }

    /// <remarks>
    /// Зовётся на каждую строку вывода движка, а winws2 пишет строку
    /// на соединение — то есть это горячий путь, и лишней работы здесь
    /// быть не должно.
    ///
    /// Её тут и было: строки складывались в очередь на сотню, под замком,
    /// с подрезкой на каждой записи. Читать эту очередь было некому —
    /// свойство, ради которого она велась, не вызывалось ни разу
    /// ни в консоли, ни в окне, ни в проверках.
    /// </remarks>
    private void RecordOutput(string line) => _log?.AppendLine(line);
}

/// <summary>
/// Прокси-движок sing-box.
/// </summary>
/// <remarks>
/// Функциональная проверка — доступность Clash API. Порт указан в самом
/// конфиге, так что проверка работает одинаково и для TUN-конфига,
/// и для проверочного с локальным инбаундом.
/// </remarks>
public sealed class SingBoxService : SupervisedService
{
    private readonly string _executablePath;
    private readonly string _configPath;
    private readonly int _healthPort;
    private readonly int? _trafficPort;
    private readonly int _trafficCheckEvery;

    private int _checkCounter;
    private bool _lastTrafficOk = true;
    private long _trafficPortMissingSinceTicks;
    private bool _trafficPortMissingNoted;
    private bool _upstreamNoted;
    private bool _offlineNoted;

    /// <summary>
    /// Сколько ждать порт проверки, прежде чем счесть, что его нет в конфиге.
    /// </summary>
    /// <remarks>
    /// Clash API и вход проверки открываются независимо, и на старте один
    /// успевает раньше другого. Без выдержки первый же опрос принял бы
    /// неподнявшийся порт за отсутствующий. Держится заметно короче таймаута
    /// готовности, иначе выдержка не успела бы истечь и отказ выглядел бы
    /// по-старому — молчаливым.
    /// </remarks>
    private static readonly TimeSpan TrafficPortGrace = TimeSpan.FromSeconds(5);

    /// <param name="healthPort">Порт Clash API — быстрая проверка живости.</param>
    /// <param name="trafficPort">
    /// Порт локального прокси для глубокой проверки. Если задан, раз в
    /// <paramref name="trafficCheckEvery"/> опросов делается настоящий запрос
    /// через прокси. Слушающий порт означает лишь, что движок поднялся;
    /// он ничего не говорит о том, доходит ли трафик до сервера.
    /// </param>
    /// <param name="bypassWhenDead">
    /// Уводить ли трафик мимо туннеля, когда его выходы перестали отвечать.
    /// </param>
    /// <param name="preferredExit">
    /// Закреплённый в настройках выход; <c>null</c> — автоподбор.
    /// </param>
    /// <param name="replacePinned">
    /// Подменять ли закреплённый выход, пока он молчит (AppSettings.ReplaceSilentServer).
    /// </param>
    /// <param name="dnsOnly">
    /// Движок без выхода, только ради DNS (<see cref="DnsEngine"/>): группы выбора
    /// нет, прогревать и сторожить нечего, живость — по Clash API.
    /// </param>
    /// <param name="dnsViaAuto">
    /// DNS «авто» (AppSettings.DnsVia): переключатель пути DNS в конфиге ставится
    /// по прямому пути к резолверу и проходу трафика — см. <see cref="ApplyDnsPathAsync"/>.
    /// </param>
    /// <param name="stableFirst">
    /// «Сначала стабильные» (AppSettings.StableFirst): мигающие серверы надзор
    /// пробует после стабильных (<see cref="ServerHealthCache.PickOrder"/>).
    /// </param>
    public SingBoxService(
        string executablePath,
        string configPath,
        int healthPort = 9090,
        int? trafficPort = null,
        int trafficCheckEvery = 6,
        bool bypassWhenDead = true,
        string? preferredExit = null,
        int exitCheckSeconds = 30,
        bool replacePinned = false,
        bool dnsOnly = false,
        bool dnsViaAuto = false,
        string? watchUrl = null,
        IReadOnlyList<ServerPool>? pools = null,
        bool deadPoolToDefault = true,
        bool stableFirst = true)
    {
        _stableFirst = stableFirst;
        _pools = [.. (pools ?? []).Select(p => new PoolState(p, replacePinned))];
        _deadPoolToDefault = deadPoolToDefault;
        _watchUrl = string.IsNullOrWhiteSpace(watchUrl) ? Ping.Cloudflare : watchUrl;
        _dnsOnly = dnsOnly;
        _dnsViaAuto = dnsViaAuto;
        _exitCheckSeconds = exitCheckSeconds;
        _executablePath = executablePath;
        _configPath = configPath;
        _healthPort = healthPort;
        _trafficPort = trafficPort;
        _trafficCheckEvery = Math.Max(1, trafficCheckEvery);
        _bypassWhenDead = bypassWhenDead;
        _preferredExit = string.IsNullOrWhiteSpace(preferredExit) || preferredExit == LatencyGroup
            ? null
            : preferredExit;
        _watch = new ExitWatch(_preferredExit, replacePinned);
    }

    private readonly string? _preferredExit;

    /// <summary>Мигающие — после стабильных; см. параметр конструктора.</summary>
    private readonly bool _stableFirst;

    /// <summary>Движок только ради DNS — см. параметр конструктора.</summary>
    private readonly bool _dnsOnly;

    /// <summary>Есть ли в конфиге sing-box хотя бы один VPN-выход (обновляется на каждом запуске в <see cref="OnReadyAsync"/>).</summary>
    private bool _hasProxyExits = true;

    /// <summary>DNS «авто»: путь резолвера ставит надзор (<see cref="ApplyDnsPathAsync"/>).</summary>
    private readonly bool _dnsViaAuto;

    /// <summary>Куда сейчас смотрит переключатель пути DNS; <c>null</c> — не ставили, в конфиге «напрямую».</summary>
    private bool? _dnsViaTunnel;

    /// <summary>Счёт опросов для своей проверки «авто», когда «Проверка прохода» выключена.</summary>
    private int _dnsCheckCounter;

    /// <summary>Итог своей проверки «авто».</summary>
    private bool _dnsLastOk;

    /// <summary>Резолвер движка из конфига — для проверки прямого пути; читается раз на запуск.</summary>
    private DnsUpstream? _directDns;

    /// <summary>Годится ли прямой путь к резолверу — по последним проверкам (<see cref="MeasureDirectDnsAsync"/>).</summary>
    private bool _directDnsOk = true;

    /// <summary>Проверяли ли уже прямой путь к резолверу в этом запуске.</summary>
    private bool _directDnsMeasured;

    /// <summary>Ответил ли основной прямой резолвер хотя бы раз в последней пробе (для снятия кэш-режима).</summary>
    private bool _directPrimaryConfirmed;

    /// <summary>Удачных проверок прямого пути подряд — для возврата из туннеля.</summary>
    private int _directDnsAnswers;

    /// <summary>Отвечает ли тот же резолвер по TCP, пока DoH напрямую лежит (<see cref="MeasureDirectDnsAsync"/>).</summary>
    private bool _directTcpOk;

    /// <summary>Отвечает ли запасной резолвер, пока выбранный лежит (<see cref="MeasureDirectDnsAsync"/>).</summary>
    private bool _spareOk;

    /// <summary>Последний полный отказ прямых DNS-проб вызван WSAEACCES / 10013 (брандмауэр / WFP / Cloudflare WARP).</summary>
    private bool _dnsBlockedByFirewall;

    /// <summary>При полном отказе прямых DNS-проб контрольные узлы интернета тоже не ответили по TCP (отчёт NZ-DA0B43, 24.12).</summary>
    private bool _dnsNoInternet;

    /// <summary>Российские контрольные узлы отвечают, а зарубежные молчат при зарубежных резолверах (отчёт NZ-F20869, 31.12).</summary>
    private bool _dnsForeignBlocked;

    /// <summary>Итог последней контрольной пробы прямого интернета для записи в журнал sing-box.</summary>
    private DnsUpstream.DirectInternetState? _lastInternetProbe;

    /// <summary>Имя поднятого рядом чужого VPN-туннеля при полном отказе прямых DNS-проб (отчёт NZ-0B7883, 25.12).</summary>
    private string? _dnsForeignTunnel;

    /// <summary>Короткая причина последнего провала прямой пробы основного и запасного DNS (для журнала sing-box).</summary>
    private string? _lastPrimaryDnsFailure;
    private string? _lastSpareDnsFailure;

    /// <summary>Какой режим Clash API стоит в движке; <c>null</c> — не ставили, в конфиге режим по умолчанию.</summary>
    private string? _dnsMode;

    /// <summary>
    /// Прямой резервный режим (<c>dns-spare</c> или <c>dns-tcp</c>), поднятый из кэша
    /// <c>sing-box</c> и временно оставленный до первой проверки основного резолвера
    /// (отчёт NZ-99916F, 29.12): не рвём живой резерв на 9–15 с при каждом перезапуске,
    /// но сразу сверяем выбранный резолвер и не прячем резерв молча (обсуждение №55).
    /// </summary>
    private string? _deferredCachedDnsMode;

    /// <summary>Сериализует стартовую фоновую и периодические проверки DNS-сторожа.</summary>
    private readonly SemaphoreSlim _dnsLock = new(1, 1);

    /// <summary>Задача стартовой прямой проверки DNS, запущенной из <see cref="OnReadyAsync"/> (для тестов).</summary>
    private volatile Task? _startupDnsProbeTask;

    /// <summary>Какой текст DnsDown уже записан в журнал: пишется раз на причину, а не каждые 30 с.</summary>
    private string? _lastDnsDownNotice;

    /// <summary>Проверены ли в этом запуске режим Clash и переключатель пути DNS (<see cref="ResetDnsLeversAsync"/>).</summary>
    private bool _dnsLeversChecked;

    /// <summary>Сколько после пробуждения не объявлять туннель и DNS сломанными, пока переподключаются сеть и моды.</summary>
    internal TimeSpan ResumeGrace { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Короткое окно стабилизации после возврата физического сетевого адаптера
    /// (отчёт NZ-BBFAEF, 24.12: пока поднимаются DHCP/роутер, не выставляем ложный DnsDown).
    /// </summary>
    internal TimeSpan NetworkReturnGrace { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Число полных промахов всех прямых DNS-ступеней подряд для объявления <see cref="SupervisedService.DnsDown"/>.
    /// 3 промаха (~20–25 с с шагом перепроверки 5 с) вместо 2 (~11 с) отсеивают 15–20-секундные просадки
    /// маршрута у провайдера без ложного тоста отчёта (отчёт NZ-0B7883, 25.12).
    /// </summary>
    internal const int DefaultDnsAllFailThreshold = 3;

    internal int DnsAllFailThreshold { get; init; } = DefaultDnsAllFailThreshold;

    /// <summary>Проверка наличия физической сети (переопределяется в тестах).</summary>
    internal Func<bool> NetworkUp { get; init; } = PhysicalNetwork.Up;

    /// <summary>Монотонные миллисекунды (переопределяется в тестах).</summary>
    internal Func<long> TickCount64 { get; init; } = static () => Environment.TickCount64;

    /// <summary>Переопределения проб DNS и трафика для детерминированных тестов.</summary>
    internal Func<CancellationToken, Task<bool>>? ProbePrimaryDnsAsync { get; init; }
    internal Func<CancellationToken, Task<(bool Ok, bool BlockedByFirewall)>>? ProbePrimaryDnsDetailedAsync { get; init; }
    internal Func<CancellationToken, Task<DnsUpstream.DirectProbeResult>>? ProbePrimaryDnsReasonAsync { get; init; }
    internal Func<CancellationToken, Task<bool>>? ProbeTcpDnsAsync { get; init; }
    internal Func<CancellationToken, Task<bool>>? ProbeSpareDnsAsync { get; init; }
    internal Func<CancellationToken, Task<DnsUpstream.DirectProbeResult>>? ProbeSpareDnsReasonAsync { get; init; }
    internal Func<CancellationToken, Task<bool>>? ProbeInternetAsync { get; init; }
    internal Func<CancellationToken, Task<DnsUpstream.DirectInternetState>>? ProbeInternetStateAsync { get; init; }
    internal Func<int, CancellationToken, Task<bool>>? ProbeTrafficAsync { get; init; }

    internal void MarkWarmForTest() => _warm = true;

    internal Task RunOnReadyForTestAsync(CancellationToken cancellationToken) => OnReadyAsync(cancellationToken);

    internal Task? StartupDnsProbeTaskForTest => _startupDnsProbeTask;

    private long _resumeGraceUntilTicks;
    private bool _resumeNeedsVerify;
    private bool _resumeDnsSuppressNoted;
    private bool _networkWasDown;
    private long _networkReturnGraceUntilTicks;
    private bool _networkReturnDnsSuppressNoted;
    private int _dnsAllFailStreak;
    private int _dnsDownRecheckTicks;

    private bool IsSuspended => IsSystemSuspended?.Invoke() == true;

    private bool InResumeGrace => _resumeGraceUntilTicks != 0 && TickCount64() < _resumeGraceUntilTicks;

    private bool InNetworkReturnGrace => _networkReturnGraceUntilTicks != 0 && TickCount64() < _networkReturnGraceUntilTicks;

    private bool HasPendingNetworkReturnGrace => _networkReturnGraceUntilTicks != 0;

    private int EffectiveDnsAllFailThreshold => Math.Max(1, DnsAllFailThreshold);

    private bool ShouldRunFastDnsCheck(bool inResumeGrace) =>
        !_directDnsMeasured
        || _deferredCachedDnsMode is not null
        || (_dnsAllFailStreak > 0 && _dnsAllFailStreak < EffectiveDnsAllFailThreshold)
        || (_resumeNeedsVerify && inResumeGrace)
        || HasPendingNetworkReturnGrace
        || (_networkWasDown && NetworkUp())
        || (DnsDown && (++_dnsDownRecheckTicks % 2 == 0));

    public override void OnNetworkReturned()
    {
        _networkWasDown = false;
        _directPrimaryConfirmed = true;
        _dnsAllFailStreak = 0;
        _networkReturnDnsSuppressNoted = false;
        _networkReturnGraceUntilTicks = NetworkReturnGrace > TimeSpan.Zero
            ? TickCount64() + (long)NetworkReturnGrace.TotalMilliseconds
            : 0;
    }

    public override async Task OnSystemResumeAsync(CancellationToken cancellationToken)
    {
        ResetTrafficHttp();

        _resumeGraceUntilTicks = ResumeGrace > TimeSpan.Zero
            ? TickCount64() + (long)ResumeGrace.TotalMilliseconds
            : 0;
        _resumeNeedsVerify = true;
        _resumeDnsSuppressNoted = false;
        _networkWasDown = false;
        _networkReturnGraceUntilTicks = 0;
        _networkReturnDnsSuppressNoted = false;
        _directPrimaryConfirmed = true;
        _dnsAllFailStreak = 0;
        _dnsDownRecheckTicks = 0;
        _directDnsAnswers = 0;
        _upstreamNoted = false;
        _offlineNoted = false;
        _lastDnsDownNotice = null;
        _watch.Forget();

        foreach (var pool in _pools)
            pool.Watch.Forget();

        // Чтобы ближайшая проверка трафика и DNS прошла сразу после пробуждения,
        // а не ждала очередного 30-секундного окна.
        _checkCounter = _trafficCheckEvery - 1;
        _dnsCheckCounter = 0;

        // Если до сна залипло «резолвер не отвечает» (DnsDown), снимаем устаревший флаг
        // и даём свежей проверке после пробуждения решить заново. Рабочую запасную ступень
        // (TCP / запасной / туннель) не трогаем, чтобы не рвать DNS при реальной блокировке DoH.
        if (DnsDown)
        {
            _directDnsOk = true;
            _directTcpOk = false;
            _spareOk = false;
            _dnsBlockedByFirewall = false;
            _dnsNoInternet = false;
            _dnsForeignBlocked = false;
            _lastInternetProbe = null;
            _dnsForeignTunnel = null;
            _lastPrimaryDnsFailure = null;
            _lastSpareDnsFailure = null;
            _directDnsMeasured = false;
            DnsDown = false;
            DnsNotice = null;
        }

        if (!_bypass.Engaged)
        {
            _lastTrafficOk = true;
            LastError = null;
        }

        if (_healthPort > 0)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));

            if (await api.CloseAllConnectionsAsync(limit.Token).ConfigureAwait(false))
                Note("выход из спящего режима: старые соединения движка сброшены.");
        }
    }

    /// <summary>
    /// Ставит рычаги DNS обычными — режим <see cref="SingBoxOptions.DnsRuleMode"/>
    /// и переключатель пути «напрямую», — если движок поднялся с другими.
    /// </summary>
    /// <returns><c>true</c> — проверено; <c>false</c> — Clash API не ответил, спросить на следующей проверке.</returns>
    /// <remarks>
    /// <para>
    /// С памятью подставных адресов (по умолчанию включена) или MASQUE у движка
    /// есть файл кэша, и sing-box хранит в нём режим Clash и выбор селекторов —
    /// при запуске ставит их обратно (опыт 08.11: <c>dns-spare</c> пережил
    /// <c>Kill</c> и новый запуск). Надзор же считал движок поднятым с режимом
    /// по умолчанию и путём «напрямую» и сам их не ставил. Ушёл движок на запасной
    /// резолвер, остановлен до возврата — дальше запасной навсегда, без строки
    /// в журнале и карточки на «Главной». Обсуждение №55: выбран Quad9 или
    /// Cloudflare — отвечал Google, выбран Google — Cloudflare, а «через туннель»
    /// (там правила запасного нет) — верно.
    /// </para>
    /// <para>
    /// Ступени выбираются заново проверками: обычные рычаги здесь — исходная
    /// точка, как у движка без кэша, а не решение о резолвере.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Возвращает каноническое имя прямого резервного режима (<c>dns-spare</c> или <c>dns-tcp</c>),
    /// если его безопасно временно оставить до первой проверки основного резолвера: в текущем
    /// конфиге эта ступень есть и сторож DNS активен. Иначе <c>null</c> — режим сбрасывается
    /// в <see cref="SingBoxOptions.DnsRuleMode"/> сразу (обсуждение №55).
    /// </summary>
    internal static string? TryCanonicalDeferredCachedMode(string mode, bool dnsWatched, DnsUpstream? upstream)
    {
        if (!dnsWatched || upstream is null)
            return null;

        if (string.Equals(mode, SingBoxOptions.DnsSpareMode, StringComparison.OrdinalIgnoreCase))
            return upstream.Spare is not null ? SingBoxOptions.DnsSpareMode : null;

        if (string.Equals(mode, SingBoxOptions.DnsTcpMode, StringComparison.OrdinalIgnoreCase))
            return upstream.TcpFallback ? SingBoxOptions.DnsTcpMode : null;

        return null;
    }

    private async Task<bool> ResetDnsLeversAsync(CancellationToken cancellationToken)
    {
        await _dnsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));

            if (await api.ModeAsync(cancellationToken) is not { } mode)
                return false;

            // Переключатель пути есть только у «авто» с выходом и селектором dns-path; в Split-DNS его нет.
            var upstream = _directDns ??= DnsUpstream.FromConfig(_configPath);

            if (!string.Equals(mode, SingBoxOptions.DnsRuleMode, StringComparison.OrdinalIgnoreCase))
            {
                // Отчёт NZ-99916F (29.12): при мёртвом основном DoH (8.8.4.4) слепой сброс
                // кэшированного dns-spare → Rule на каждом перезапуске выбивал DNS на 9–15 с.
                // Прямой резерв (dns-spare / dns-tcp), присутствующий в новом конфиге, оставляем
                // до первой немедленной пробы основного резолвера: если выбранный резолвер жив
                // (обсуждение №55), проба сразу вернёт Rule; если мёртв — dns-spare работает
                // без разрыва, а журнал и карточка показывают резерв.
                if (TryCanonicalDeferredCachedMode(mode, DnsWatched, upstream) is { } deferred)
                {
                    _dnsMode = deferred;
                    _deferredCachedDnsMode = deferred;
                    Note($"DNS: движок поднялся в режиме «{deferred}» из своего кэша — проверю выбранный резолвер перед сбросом.");
                }
                else
                {
                    if (!await api.SetModeAsync(SingBoxOptions.DnsRuleMode, cancellationToken))
                        return false;

                    _dnsMode = SingBoxOptions.DnsRuleMode;
                    _deferredCachedDnsMode = null;
                    Note($"DNS: движок поднялся в режиме «{mode}» из своего кэша — возвращён обычный, имена у выбранного резолвера.");
                }
            }
            else
            {
                _dnsMode = SingBoxOptions.DnsRuleMode;
                _deferredCachedDnsMode = null;
            }

            if (upstream is not null)
            {
                var kind = upstream.TunnelFallback ? "Split-DNS" : (_dnsViaAuto ? "авто" : "прямой");
                Note($"DNS-сторож ({kind}): основной {DnsSpare.Describe(upstream.Server)}, "
                    + $"резерв {(upstream.Spare is { } sp ? DnsSpare.Describe(sp.Server) : "нет")}, "
                    + $"TCP/53={(upstream.TcpFallback ? "да" : "нет")}, "
                    + $"откат в туннель={(CanFallbackDnsToTunnel ? "да" : "нет")}.");
            }

            bool hasDnsPath = _dnsViaAuto && (upstream is null || upstream.HasDnsPath);

            if (hasDnsPath && await api.SelectedAsync(SingBoxOptions.DnsPathTag, cancellationToken) is { } path
                && !string.Equals(path, "direct", StringComparison.Ordinal))
            {
                if (!await api.SelectAsync(SingBoxOptions.DnsPathTag, "direct", cancellationToken))
                    return false;

                Note("DNS (авто): переключатель пути поднялся «через туннель» из кэша движка — возвращён «напрямую».");
            }

            _dnsViaTunnel = false;

            return true;
        }
        finally
        {
            _dnsLock.Release();
        }
    }

    /// <summary>Выбранный резолвер не отвечает ни по DoH, ни по TCP, запасной тоже — остаётся туннель.</summary>
    private bool DnsNeedsTunnel => !_directDnsOk && !_directTcpOk && !_spareOk;

    /// <summary>Есть ли у конфига возможность шифрованного аварийного отката прямого DNS в туннель.</summary>
    private bool CanFallbackDnsToTunnel
    {
        get
        {
            var upstream = _directDns ??= DnsUpstream.FromConfig(_configPath);
            if (upstream is null)
                return _dnsViaAuto;

            return upstream.TunnelFallback || (_dnsViaAuto && upstream.HasDnsPath);
        }
    }

    /// <summary>
    /// Следит ли надзор за резолвером: при «авто»/Split-DNS — всегда, при «напрямую» и в DNS-движке —
    /// когда в конфиге есть запасной резолвер, ступень TCP/53 или туннельный фолбэк.
    /// </summary>
    private bool DnsWatched => _dnsViaAuto
        || (_directDns ??= DnsUpstream.FromConfig(_configPath)) is { } upstream
            && (upstream.Spare is not null || upstream.TcpFallback || upstream.TunnelFallback);

    /// <summary>
    /// Проверяет, отвечает ли резолвер движка напрямую, мимо туннеля, и, если
    /// нет, отвечает ли он по TCP.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Уход с прямого DoH — с первого отказа: пока прямой путь лежит, у всей
    /// машины нет имён мимо VPN. Возврат — после двух ответов подряд: один
    /// ответ посреди мигающей блокировки увёл бы DNS обратно под неё. Пока
    /// возврат не подтверждён, ступень остаётся прежней: TCP или туннель.
    /// </para>
    /// <para>
    /// TCP меряется на каждой проверке, пока DoH лежит: умрёт и он — следующая
    /// ступень запасной резолвер, за ним туннель (20.10, см. SingBoxOptions.DnsViaAuto).
    /// Запасной — только когда и TCP не выручил: ступень TCP держит тот резолвер,
    /// который человек выбрал.
    /// </para>
    /// <para>
    /// Без сети не меряется вовсе: молчат все резолверы, и выбранный был бы
    /// объявлен мёртвым ни за что (23–24.10, Wi-Fi после пробуждения).
    /// </para>
    /// </remarks>
    /// <returns><c>true</c>, если хотя бы одна прямая ступень DNS (основной DoH, TCP или запасной) ответила в этом замере.</returns>
    private async Task<bool> MeasureDirectDnsAsync(CancellationToken cancellationToken)
    {
        int run = _run;
        if (IsSuspended)
            return false;

        if (!NetworkUp())
        {
            // Физический адаптер пропал: не переносим прежний промах через обрыв кабеля/Wi-Fi
            // и открываем короткое окно стабилизации после возврата сети (отчёт NZ-BBFAEF, 24.12).
            _directPrimaryConfirmed = true;
        _dnsAllFailStreak = 0;
            _networkWasDown = true;
            _networkReturnGraceUntilTicks = 0;
            _networkReturnDnsSuppressNoted = false;
            return false;
        }

        if (_networkWasDown)
            OnNetworkReturned();

        _directDns ??= DnsUpstream.FromConfig(_configPath);

        bool answers;
        bool primaryBlocked = false;
        string? primaryFailure = null;

        if (ProbePrimaryDnsReasonAsync is not null)
        {
            var probe = await ProbePrimaryDnsReasonAsync(cancellationToken);
            (answers, primaryBlocked, primaryFailure) = (probe.Ok, probe.BlockedByFirewall, probe.Failure);
        }
        else if (ProbePrimaryDnsDetailedAsync is not null)
        {
            (answers, primaryBlocked) = await ProbePrimaryDnsDetailedAsync(cancellationToken);
            primaryFailure = answers ? null : (primaryBlocked ? DnsSurvey.FirewallBlocked : null);
        }
        else if (ProbePrimaryDnsAsync is not null)
        {
            answers = await ProbePrimaryDnsAsync(cancellationToken);
        }
        else if (_directDns is null)
        {
            answers = true;
        }
        else
        {
            var probe = await _directDns.ProbeDetailedAsync(cancellationToken);
            (answers, primaryBlocked, primaryFailure) = (probe.Ok, probe.BlockedByFirewall, probe.Failure);
        }

        if (IsSuspended || run != _run)
            return false;

        if (!answers)
        {
            _directPrimaryConfirmed = false;
            _directDnsAnswers = 0;

            bool tcpOk = ProbeTcpDnsAsync is not null
                ? await ProbeTcpDnsAsync(cancellationToken)
                : _directDns is not null && await _directDns.AnswersByTcpAsync(cancellationToken);

            if (IsSuspended || run != _run)
                return false;

            bool spareOk = false;
            bool spareBlocked = false;
            string? spareFailure = null;
            if (!tcpOk)
            {
                if (ProbeSpareDnsReasonAsync is not null)
                {
                    var probe = await ProbeSpareDnsReasonAsync(cancellationToken);
                    (spareOk, spareBlocked, spareFailure) = (probe.Ok, probe.BlockedByFirewall, probe.Failure);
                }
                else if (ProbeSpareDnsAsync is not null)
                {
                    spareOk = await ProbeSpareDnsAsync(cancellationToken);
                }
                else if (_directDns?.Spare is { } spare)
                {
                    var probe = await spare.ProbeDetailedAsync(cancellationToken);
                    (spareOk, spareBlocked, spareFailure) = (probe.Ok, probe.BlockedByFirewall, probe.Failure);
                }
            }

            if (IsSuspended || run != _run)
                return false;

            // Если ответил TCP или запасной — сеть жива, а молчит именно основной DoH:
            // переключаемся сразу, как и прежде.
            if (tcpOk || spareOk)
            {
                _directPrimaryConfirmed = true;
        _dnsAllFailStreak = 0;
                _networkReturnGraceUntilTicks = 0;
                _networkReturnDnsSuppressNoted = false;
                _dnsBlockedByFirewall = false;
                _dnsNoInternet = false;
                _dnsForeignBlocked = false;
                _lastInternetProbe = null;
                _dnsForeignTunnel = null;
                _lastPrimaryDnsFailure = primaryFailure;
                _lastSpareDnsFailure = spareFailure;
                _directDnsOk = false;
                _directTcpOk = tcpOk;
                _spareOk = spareOk;
                return true;
            }

            // Молчат ВСЕ прямые ступени (основной DoH, TCP и запасной) — частый признак
            // засыпания Wi-Fi в Modern Standby, обрыва адаптера или короткой просадки сети
            // (инцидент 10.12, отчёты NZ-BBFAEF и NZ-0B7883).
            if (!NetworkUp())
            {
                _directPrimaryConfirmed = true;
        _dnsAllFailStreak = 0;
                _networkWasDown = true;
                _networkReturnGraceUntilTicks = 0;
                _networkReturnDnsSuppressNoted = false;
                return false;
            }

            if (InResumeGrace || InNetworkReturnGrace)
            {
                if (InResumeGrace && !_resumeDnsSuppressNoted)
                {
                    _resumeDnsSuppressNoted = true;
                    Note("DNS: все прямые ступени молчат в окне пробуждения после сна — DnsDown пока отложен.");
                }
                else if (InNetworkReturnGrace && !_networkReturnDnsSuppressNoted)
                {
                    _networkReturnDnsSuppressNoted = true;
                    Note("DNS: все прямые ступени молчат сразу после возврата сети — DnsDown пока отложен.");
                }

                return false;
            }

            // Окно возврата сети истекло — сбрасываем его, чтобы не держать ускоренный опрос вечно.
            if (_networkReturnGraceUntilTicks != 0)
            {
                _networkReturnGraceUntilTicks = 0;
                _networkReturnDnsSuppressNoted = false;
            }

            int threshold = EffectiveDnsAllFailThreshold;
            if (_dnsAllFailStreak < threshold)
                _dnsAllFailStreak++;

            if (_dnsAllFailStreak < threshold)
            {
                Note($"DNS: промах всех прямых ступеней ({_dnsAllFailStreak}/{threshold}) — перепроверю через 5 с перед переключением.");
                return false;
            }

            bool hasMockedDnsProbes = ProbePrimaryDnsAsync is not null
                || ProbePrimaryDnsDetailedAsync is not null
                || ProbePrimaryDnsReasonAsync is not null
                || ProbeTcpDnsAsync is not null
                || ProbeSpareDnsAsync is not null
                || ProbeSpareDnsReasonAsync is not null;

            _dnsBlockedByFirewall = primaryBlocked || spareBlocked;
            if (_dnsBlockedByFirewall)
            {
                _dnsNoInternet = false;
                _dnsForeignBlocked = false;
                _lastInternetProbe = null;
                _dnsForeignTunnel = null;
            }
            else
            {
                DnsUpstream.DirectInternetState? internetState = null;

                if (ProbeInternetStateAsync is not null)
                    internetState = await ProbeInternetStateAsync(cancellationToken).ConfigureAwait(false);
                else if (ProbeInternetAsync is not null)
                    internetState = await ProbeInternetAsync(cancellationToken).ConfigureAwait(false)
                        ? DnsUpstream.DirectInternetState.Full
                        : DnsUpstream.DirectInternetState.Offline;
                else if (!hasMockedDnsProbes)
                    // Перед объявлением DnsDown проверяем российские и зарубежные контрольные узлы по TCP:
                    // отличаем полный обрыв сети (NZ-DA0B43) и «белые списки» (NZ-F20869) от поломки резолвера.
                    internetState = await DnsUpstream.ProbeDirectInternetAsync(cancellationToken).ConfigureAwait(false);

                if (IsSuspended || run != _run)
                    return false;

                _lastInternetProbe = internetState;
                _dnsNoInternet = internetState == DnsUpstream.DirectInternetState.Offline;
                _dnsForeignBlocked = internetState == DnsUpstream.DirectInternetState.DomesticOnly
                    && AreConfiguredDirectResolversForeign();

                _dnsForeignTunnel = (_dnsNoInternet || _dnsForeignBlocked)
                    ? null
                    : DetectForeignTunnelForDns(hasMockedDnsProbes);
            }

            if (IsSuspended || run != _run)
                return false;

            _lastPrimaryDnsFailure = primaryFailure;
            _lastSpareDnsFailure = spareFailure;
            _directDnsOk = false;
            _directTcpOk = false;
            _spareOk = false;
            return false;
        }

        _directPrimaryConfirmed = true;
        _dnsAllFailStreak = 0;
        _resumeDnsSuppressNoted = false;
        _networkReturnGraceUntilTicks = 0;
        _networkReturnDnsSuppressNoted = false;
        _dnsBlockedByFirewall = false;
        _dnsNoInternet = false;
        _dnsForeignBlocked = false;
        _lastInternetProbe = null;
        _dnsForeignTunnel = null;
        _lastPrimaryDnsFailure = null;
        _lastSpareDnsFailure = null;

        // Выход из полного отказа DNS (DnsDown) или в окне восстановления после сна —
        // с первого же ответа: защищать от мигания тут нечего, рабочей запасной ступени нет
        // (до 10.12 выход из DnsDown требовал двух 30-секундных проверок подряд = 60 с).
        // Возврат с рабочей запасной ступени (TCP / запасной / туннель) по-прежнему
        // требует двух ответов подряд.
        bool immediateRecovery = DnsDown || InResumeGrace;

        if (!_directDnsOk && (immediateRecovery || ++_directDnsAnswers >= 2))
        {
            _directDnsOk = true;
            _directTcpOk = false;
            _spareOk = false;
            _directDnsAnswers = 0;
        }

        return true;
    }

    /// <summary>
    /// Своя проверка резолвера раз в <see cref="_trafficCheckEvery"/> опросов — когда
    /// «Проверки прохода» нет, и у движка только ради DNS.
    /// </summary>
    /// <param name="tunnel">Можно ли уходить в туннель: «авто» и есть выход.</param>
    private async Task WatchDnsAsync(bool tunnel, CancellationToken cancellationToken)
    {
        if (IsSuspended)
            return;

        await _dnsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsSuspended)
                return;

            bool inResumeGrace = InResumeGrace;
            bool fastDns = ShouldRunFastDnsCheck(inResumeGrace);

            if (_dnsCheckCounter++ % _trafficCheckEvery == 0 || fastDns)
            {
                _directDnsMeasured = true;
                bool dnsAnswered = await MeasureDirectDnsAsync(cancellationToken);

                if (IsSuspended)
                    return;

                // В режиме без проверки трафика снимаем ускоренный опрос DNS сразу после живого ответа.
                // В dnsOnly можно досрочно закрыть и окно пробуждения; с туннелем окно остаётся
                // ради WatchExitAsync, пока переподключаются моды/выходы.
                if (inResumeGrace && dnsAnswered)
                {
                    _resumeNeedsVerify = false;
                    if (_dnsOnly || !_hasProxyExits)
                        _resumeGraceUntilTicks = 0;
                }

                // Туннель спрашиваем, только когда не выручили ни TCP, ни запасной:
                // его проверка — запрос через сервер подписки.
                if (tunnel && DnsNeedsTunnel)
                {
                    var port = EnginePorts.CurrentHealthPort(_configPath);
                    _dnsLastOk = ProbeTrafficAsync is not null
                        ? await ProbeTrafficAsync(port, cancellationToken)
                        : await CheckTrafficAsync(port, cancellationToken);
                }
            }

            if (IsSuspended)
                return;

            await ApplyDnsPathAsync(tunnel && _dnsLastOk, cancellationToken);
        }
        finally
        {
            _dnsLock.Release();
        }
    }

    private async Task<bool> RunDnsCheckLockedAsync(Func<bool> shouldMeasure, bool tunnelOk, CancellationToken cancellationToken)
    {
        if (IsSuspended)
            return false;

        await _dnsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsSuspended)
                return false;

            bool answered = true;
            if (shouldMeasure())
            {
                _directDnsMeasured = true;
                answered = await MeasureDirectDnsAsync(cancellationToken).ConfigureAwait(false);
            }

            if (IsSuspended)
                return false;

            await ApplyDnsPathAsync(tunnelOk, cancellationToken).ConfigureAwait(false);
            return answered;
        }
        finally
        {
            _dnsLock.Release();
        }
    }

    /// <summary>
    /// Запускает первую прямую проверку DNS в фоне сразу после готовности движка
    /// (<see cref="OnReadyAsync"/>), не дожидаясь окончания прогрева выходов (<c>_warm</c>)
    /// и первого 5-секундного тика надзора (отчёт NZ-99916F, 29.12).
    /// </summary>
    private void StartStartupDnsProbe(CancellationToken cancellationToken)
    {
        int run = _run;
        var runToken = CurrentRunToken();
        _startupDnsProbeTask = Task.Run(async () =>
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, runToken);
                var token = linked.Token;

                await _dnsLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (run != _run || token.IsCancellationRequested || IsSuspended || _directDnsMeasured)
                        return;

                    _directDnsMeasured = true;
                    if (_dnsCheckCounter == 0)
                        _dnsCheckCounter = 1;

                    await MeasureDirectDnsAsync(token).ConfigureAwait(false);

                    if (run != _run || token.IsCancellationRequested || IsSuspended)
                        return;

                    // Пока туннель прогревается, проверяем и применяем только прямые ступени
                    // (основной / TCP / запасной); откат в туннель отработает штатно после _warm.
                    await ApplyDnsPathAsync(tunnelOk: false, token).ConfigureAwait(false);
                }
                finally
                {
                    _dnsLock.Release();
                }
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Note("стартовая проверка DNS не удалась: " + ex.GetType().Name);
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Ставит путь DNS: по TCP — когда DoH напрямую не отвечает, а TCP к тому же
    /// резолверу отвечает; через туннель — когда не отвечает ни то, ни другое,
    /// а туннель пропускает трафик; иначе напрямую.
    /// </summary>
    /// <remarks>
    /// <para>
    /// С 19.10 (владелец: «„авто“ напрямую с уходом в туннель только при отказе
    /// прямого DoH»). До того «авто» уводило DNS в туннель, как только тот
    /// пропускал трафик (владелец 05.10), и сайты мимо VPN получали адреса рядом
    /// с выходом: замер 06.10 — TLS 141–151 мс против 65–73 от прямого DoH.
    /// Туннель здесь — запасной путь на случай, когда оператор перекрыл DoH.
    /// 30.09 при «через туннель» заминка выхода клала DNS всей машины.
    /// </para>
    /// <para>
    /// Ступень TCP с 20.10: путь остаётся прямым, адреса — настоящие, а не
    /// у выхода туннеля. Ставится режимом Clash API
    /// (<see cref="ClashApi.SetModeAsync"/>), путь — переключателем; оба
    /// независимы, и в туннель DoH уходит в режиме по умолчанию.
    /// </para>
    /// <para>
    /// При запуске переключатель стоит «напрямую», режим — по умолчанию
    /// (так собран конфиг). Неудача переключения не беда: попробуем
    /// на следующем опросе, состояние не запоминается.
    /// </para>
    /// <para>
    /// С 25.10 — и запасной резолвер (<see cref="DnsLadder"/>), тоже режимом,
    /// и при пути «напрямую»: там ступеней TCP и туннеля нет, есть только он.
    /// </para>
    /// </remarks>
    /// <param name="tunnelOk">Туннель пропускает трафик: в него можно увести DNS при «авто».</param>
    private async Task ApplyDnsPathAsync(bool tunnelOk, CancellationToken cancellationToken)
    {
        var upstream = _directDns ??= DnsUpstream.FromConfig(_configPath);
        bool splitFallback = upstream?.TunnelFallback == true;
        var step = DnsLadder.Choose(_directDnsOk, _directTcpOk, _spareOk, CanFallbackDnsToTunnel && tunnelOk);

        // Пока движок держит прямой резерв из кэша (dns-spare / dns-tcp), а основной
        // резолвер ещё ни разу не ответил вживую (проба не прошла, промах 1/3..2/3,
        // оффлайн или окно сна/сети), не сбрасываем кэш-режим в Rule.
        if (_deferredCachedDnsMode is not null
            && step == DnsLadder.Step.Direct
            && !_directPrimaryConfirmed)
        {
            return;
        }

        bool canUseDnsPath = upstream is null || upstream.HasDnsPath;
        bool viaTunnel = !splitFallback && canUseDnsPath && step == DnsLadder.Step.Tunnel;

        var mode = step switch
        {
            DnsLadder.Step.Tcp => SingBoxOptions.DnsTcpMode,
            DnsLadder.Step.Spare => SingBoxOptions.DnsSpareMode,
            DnsLadder.Step.Tunnel when splitFallback => SingBoxOptions.DnsTunnelFallbackMode,
            _ => SingBoxOptions.DnsRuleMode,
        };

        // Переключателя пути может не быть вовсе (не «авто», DNS роутера,
        // dnscrypt): не спрашивая, ставить его незачем. Что он не застрял
        // «через туннель» из кэша движка, проверяет ResetDnsLeversAsync.
        // Режим так не угадывается (обсуждение №55): не проверен — ставится явно.
        if (_dnsViaTunnel is null && !viaTunnel)
            _dnsViaTunnel = false;

        // Первая установка «обычного» — исходная точка, а не возврат резолвера:
        // без этого журнал говорил бы «снова отвечает» о том, кто и не молчал.
        bool modeKnown = _dnsMode is not null;

        bool pathChanges = _dnsViaTunnel != viaTunnel;
        bool modeChanges = _dnsMode != mode;
        string? deferredMode = _deferredCachedDnsMode;

        if (pathChanges || modeChanges)
        {
            using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));

            // Переключателя пути нет без «авто» — но тогда и в туннель не уходим.
            if (pathChanges)
            {
                var targetPath = viaTunnel ? SelectorGroup : "direct";
                if (!await api.SelectAsync(SingBoxOptions.DnsPathTag, targetPath, cancellationToken))
                {
                    Note($"DNS: не удалось переключить селектор dns-path → {targetPath} через Clash API — повторю на следующем опросе.");
                    return;
                }

                _dnsViaTunnel = viaTunnel;
            }

            if (modeChanges)
            {
                if (!await api.SetModeAsync(mode, cancellationToken))
                {
                    Note($"DNS: не удалось переключить clash_mode → {mode} через Clash API — повторю на следующем опросе.");
                    return;
                }

                _dnsMode = mode;
            }

            _deferredCachedDnsMode = null;

            if (step != DnsLadder.Step.None && (modeKnown || step != DnsLadder.Step.Direct))
                Note(DnsNote(step, mode, deferredMode));
        }
        else if (deferredMode is not null)
        {
            // Режим из кэша совпал с выбранной ступенью (например, dns-spare остаётся на запасном):
            // переключение в Clash API не требуется, но строка в журнале и карточка обязательны (обсуждение №55).
            _deferredCachedDnsMode = null;
            if (step != DnsLadder.Step.None)
                Note(DnsNote(step, mode, deferredMode));
        }

        ShowDns(step);
    }

    /// <summary>Резолвер из конфига словами: «Comss.one (83.220.169.155)».</summary>
    private string Primary => _directDns is { } upstream ? DnsSpare.Describe(upstream.Server) : "движка";

    private string? SpareWords => _directDns?.Spare is { } spare ? DnsSpare.Describe(spare.Server) : null;

    private string DnsNote(DnsLadder.Step step, string? clashMode = null, string? deferredCachedMode = null)
    {
        var prefix = _directDns?.TunnelFallback == true
            ? "DNS (Split-DNS): "
            : _dnsViaAuto ? "DNS (авто): " : "DNS: ";
        var modeTag = !string.IsNullOrWhiteSpace(clashMode) ? $" [clash_mode={clashMode}]" : string.Empty;

        if (step == DnsLadder.Step.Direct)
        {
            if (!string.IsNullOrWhiteSpace(deferredCachedMode))
                return prefix + $"резолвер {Primary} отвечает — кэш-режим «{deferredCachedMode}» снят, имена у выбранного резолвера{modeTag}.";

            return prefix + $"резолвер {Primary} снова отвечает — имена спрашиваются у него{modeTag}.";
        }

        var detail = FormatDnsFailureSuffix(step);
        var kept = !string.IsNullOrWhiteSpace(deferredCachedMode)
            && string.Equals(deferredCachedMode, clashMode, StringComparison.OrdinalIgnoreCase)
            ? $" (режим «{deferredCachedMode}» из кэша сохранён)"
            : string.Empty;
        return prefix + DnsLadder.Notice(step, Primary, SpareWords, _dnsBlockedByFirewall, _dnsNoInternet, _dnsForeignTunnel, _dnsForeignBlocked) + kept + detail + modeTag + ".";
    }

    private bool AreConfiguredDirectResolversForeign()
    {
        if (_directDns is not { } upstream)
            return false;

        if (DnsSurvey.ByAddress(upstream.Server)?.IsRussian == true)
            return false;

        if (upstream.Spare is { } spare && DnsSurvey.ByAddress(spare.Server)?.IsRussian == true)
            return false;

        return true;
    }

    private string? DetectForeignTunnelForDns(bool hasMockedDnsProbes)
    {
        if (ProbeForeignTunnels is null && hasMockedDnsProbes)
            return null;

        try
        {
            var probe = ProbeForeignTunnels ?? Core.Diagnostics.OtherVpnScan.Tunnels;
            var tunnels = probe(CurrentOurTunnelName()) ?? [];
            return tunnels.Count > 0 ? FormatForeignTunnels(tunnels) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string FormatDnsFailureSuffix(DnsLadder.Step step)
    {
        if (step == DnsLadder.Step.None)
        {
            var parts = new List<string>(3);
            if (_lastPrimaryDnsFailure is { Length: > 0 } p)
                parts.Add($"основной: {p}");
            if (_lastSpareDnsFailure is { Length: > 0 } s)
                parts.Add($"запасной: {s}");
            if (_lastInternetProbe is { } net)
            {
                var probeText = net switch
                {
                    DnsUpstream.DirectInternetState.Offline => "РФ=нет, зарубеж=нет",
                    DnsUpstream.DirectInternetState.DomesticOnly => "РФ=да, зарубеж=нет",
                    _ => "зарубеж=да",
                };
                parts.Add($"контроль сети: {probeText}");
            }

            return parts.Count > 0 ? $" ({string.Join(", ", parts)})" : string.Empty;
        }

        return _lastPrimaryDnsFailure is { Length: > 0 } reason ? $" (проба: {reason})" : string.Empty;
    }

    /// <summary>
    /// Пометка для «Главной» и «Диагностики» (<see cref="SupervisedService.DnsNotice"/>);
    /// что имена не разрешаются вовсе — в журнал один раз.
    /// </summary>
    private void ShowDns(DnsLadder.Step step)
    {
        DnsNotice = DnsLadder.Notice(step, Primary, SpareWords, _dnsBlockedByFirewall, _dnsNoInternet, _dnsForeignTunnel, _dnsForeignBlocked);
        DnsDown = step == DnsLadder.Step.None;

        if (!DnsDown)
            _dnsDownRecheckTicks = 0;

        if (DnsDown && !string.Equals(_lastDnsDownNotice, DnsNotice, StringComparison.Ordinal))
            Note(DnsNote(step));

        _lastDnsDownNotice = DnsDown ? DnsNotice : null;
    }

    /// <summary>Решения сторожа: когда искать замену и когда возвращать закреплённый выход.</summary>
    private readonly ExitWatch _watch;

    /// <summary>Сигнал после неудачного штатного поиска, не замена проверок и обхода.</summary>
    public Func<CancellationToken, Task>? NoLiveExitsAsync { get; set; }
    private readonly object _runStopLock = new();
    private CancellationTokenSource _runStop = new();
    private bool _serviceDisposed;
    private int _refreshing;

    private CancellationToken CurrentRunToken()
    {
        lock (_runStopLock)
            return _serviceDisposed ? new CancellationToken(canceled: true) : _runStop.Token;
    }

    private void CancelRunTasks()
    {
        CancellationTokenSource? old;
        lock (_runStopLock)
        {
            if (_serviceDisposed)
                return;

            old = _runStop;
            _runStop = new CancellationTokenSource();
        }

        // Не освобождаем CTS без таймера (Dispose): фоновые Task.Run (прогрев, подбор,
        // перечитка подписки) могли захватить old.Token до отмены и позже передать его
        // в CreateLinkedTokenSource, что на освобождённом CTS бросает ObjectDisposedException.
        try { old.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancellationTokenSource? runStopToCancel = null;
            lock (_runStopLock)
            {
                if (!_serviceDisposed)
                {
                    _serviceDisposed = true;
                    runStopToCancel = _runStop;
                }
            }

            if (runStopToCancel is not null)
            {
                try { runStopToCancel.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            HttpClient? httpToDispose;
            lock (_trafficHttpLock)
            {
                httpToDispose = _trafficHttp;
                _trafficHttp = null;
            }
            httpToDispose?.Dispose();
        }

        base.Dispose(disposing);
    }

    private void RequestSubscriptionRefresh()
    {
        var callback = NoLiveExitsAsync;
        if (callback is null || Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;
        int run = _run;
        var stop = CurrentRunToken();
        _ = Task.Run(async () =>
        {
            try
            {
                if (run != _run || stop.IsCancellationRequested) return;
                using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));
                // Неисправный API лечит обычный надзор, а не чтение панели.
                if (await api.AliveAsync(stop).ConfigureAwait(false) && run == _run) await callback(stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { Note("перечитать подписку не удалось: " + ex.GetType().Name); }
            finally { Interlocked.Exchange(ref _refreshing, 0); }
        }, CancellationToken.None);
    }


    /// <summary>
    /// Закреплённый выход есть в конфиге и встал на старте.
    /// </summary>
    /// <remarks>
    /// Пропавший из подписки сервер возвращать некуда, и мерить его незачем:
    /// каждый замер лёг бы в файл замеров промахом сервера, которого нет.
    /// </remarks>
    private bool _pinnedPlaced;

    /// <summary>Как часто проверять подключённый выход, с; 0 — не проверять (AppSettings.ExitCheckSeconds).</summary>
    private readonly int _exitCheckSeconds;

    /// <summary>
    /// Куда ставить группу выбора на старте, по порядку попыток.
    /// </summary>
    /// <remarks>
    /// Закреплённый выход мог пропасть из подписки — тогда автоподбор,
    /// а не то, что движок помнил.
    /// </remarks>
    public static IReadOnlyList<string> StartExits(string? preferredExit) =>
        string.IsNullOrWhiteSpace(preferredExit) || preferredExit == LatencyGroup
            ? [LatencyGroup]
            : [preferredExit, LatencyGroup];

    /// <summary>
    /// Ставит группу выбора туда, куда велят настройки.
    /// </summary>
    /// <remarks>
    /// <para>
    /// У селектора в конфиге есть <c>default</c>, но движок его перебивает:
    /// кэш, заведённый ради учётной записи MASQUE, хранит заодно и выбор
    /// в группах и переживает и перезапуск, и пересборку конфига. Отключить
    /// это нечем — поля <c>store_selected</c> сборка 1.14 не знает
    /// и отвергает конфиг целиком.
    /// </para>
    /// <para>
    /// Прежде выбор подтверждало окно, и только закреплённый: при «авто»
    /// оно молчало. Замер 23.09: в настройках «авто», в кэше движка —
    /// Cloudflare WARP, и Instagram, WhatsApp и Telegram шли через WARP,
    /// который под нагрузкой держит одно-два соединения; в журнале движка
    /// 3762 обрыва за запуск. Раньше так же залипал и прямой выход — в нём
    /// Instagram уходил на заглушку провайдера. Окно к тому же не видело
    /// ни автозапуска, ни перезапуска после сбоя, а супервизор видит всё.
    /// </para>
    /// </remarks>
    protected override async Task OnReadyAsync(CancellationToken cancellationToken)
    {
        ForgetFakeAddresses();

        // Без выхода ставить и прогревать нечего: группы выбора в конфиге нет,
        // и попытка лишь записала бы в журнал отказ, которого не было.
        // То же — если на диске оказался пустой конфиг с одним direct (отчёт NZ-7C5F6D, 14.12).
        _hasProxyExits = !_dnsOnly && TunnelEndpoints.TryHasProxyExits(_configPath) != false;
        if (!_hasProxyExits)
        {
            if (!_dnsOnly)
                Note("в конфиге нет ни одного VPN-выхода — сторож серверов отключён.");

            _warm = true;
            return;
        }

        using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));

        bool placed = false;

        foreach (var exit in StartExits(_preferredExit))
        {
            if (await SelectMirroredAsync(api, SelectorGroup, exit, cancellationToken))
            {
                placed = true;
                _pinnedPlaced = _preferredExit is not null && exit == _preferredExit;
                break;
            }
        }

        _watch.SetPinnedPresent(_pinnedPlaced);

        if (!placed)
        {
            Note("не удалось поставить группу выбора на место — движок остался на том, "
                + "что помнит в своём кэше.");
        }
        else if (!string.IsNullOrWhiteSpace(_preferredExit) && !_pinnedPlaced)
        {
            Remark = MissingPinnedRemark;
            Note($"закреплённый сервер «{_preferredExit}» пропал из подписки (отсутствует в конфиге) — запущен автоподбор.");
        }

        // Прогрев: серверы автоподбора проверяются по одному, первый ответивший ставится,
        // и только потом сторож и проверка трафика начинают судить. 28.09
        // первая проверка шла через 5 с после старта, когда автоподбор никого
        // ещё не мерил и стоял на первом в списке («🛡 ByPass»), — туннель был
        // объявлен мёртвым и полторы минуты шёл в обход.
        //
        // В фоне: надзор поднимает десинк только после этого метода, и ждать
        // пять секунд замера значило бы на столько же задержать десинк.
        // Запускается и когда закреплённый сервер пропал из подписки (!_pinnedPlaced).
        if (!_pinnedPlaced)
        {
            // Номер запуска и токен текущего запуска: при падении и перезапуске
            // sing-box прежний прогрев немедленно отменяется, чтобы не бить серверы
            // параллельно с новым запуском и не объявить прогретым новый движок.
            int run = _run;
            var runToken = CurrentRunToken();

            _ = Task.Run(async () =>
            {
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, runToken);
                    var token = linked.Token;

                    // По одному, не залпом, — и сразу ставим лучшего: первая
                    // проверка трафика пойдёт через заведомо ответивший сервер.
                    using var warm = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));

                    if (await PickOneByOneAsync(warm, token) is { Tag: { } best } && run == _run)
                        await SelectMirroredAsync(warm, SelectorGroup, best, token);
                }
                catch (Exception)
                {
                    // Не вышло — останется автоподбор, как было до прогрева.
                }
                finally
                {
                    if (run == _run)
                        _warm = true;
                }
            }, CancellationToken.None);
        }
        else
        {
            _warm = true;
        }

        if (_pools.Count > 0)
        {
            int run = _run;
            var runToken = CurrentRunToken();
            _ = Task.Run(async () =>
            {
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, runToken);
                    await WarmPoolsAsync(run, linked.Token);
                }
                catch (Exception)
                {
                    // Не даём исключению отмены/остановки утечь из фонового прогрева пулов.
                }
            }, CancellationToken.None);
        }

        if (_dnsLeversChecked && DnsWatched && !_directDnsMeasured)
            StartStartupDnsProbe(cancellationToken);
    }

    /// <summary>
    /// Прогрев после старта закончен: можно проверять трафик и следить за выходом.
    /// </summary>
    /// <remarks>
    /// Готовность надзор проверяет той же <see cref="CheckFunctionalAsync"/>,
    /// что и здоровье, и зовёт её раньше <see cref="OnReadyAsync"/>. До прогрева
    /// она отвечает только по Clash API — иначе судила бы о выходе, которого
    /// автоподбор ещё не выбрал.
    /// </remarks>
    private volatile bool _warm;

    /// <summary>Номер запуска движка — растёт с каждым стартом.</summary>
    private volatile int _run;

    /// <summary>
    /// Обход туннеля, пока его выходы мертвы.
    /// </summary>
    /// <remarks>
    /// Живёт у службы, а не у супервизора: только она делает проверку
    /// прохода трафика и только она знает, чем та кончилась. Супервизору
    /// достаётся итог — <see cref="ServiceCheck"/>, — и по нему решение
    /// об обходе принять уже нельзя: <c>Healthy</c> при включённом обходе
    /// означает «сеть работает мимо туннеля», а не «туннель в порядке».
    /// </remarks>
    private readonly TunnelBypass _bypass = new();

    private readonly bool _bypassWhenDead;

    /// <summary>
    /// Один клиент на все разговоры с движком.
    /// </summary>
    /// <remarks>
    /// Свой <see cref="HttpClient"/> на каждый вызов — известная ловушка:
    /// закрытое соединение остаётся в TIME_WAIT на две минуты, и порты
    /// кончаются. Обращений тут немного, зато цикл присмотра работает
    /// сутками, а это как раз та разница, на которой ловушка и срабатывает.
    ///
    /// Срок ответа короткий намеренно: движок отвечает по петле, и ждать
    /// его сорок секунд — значит задержать весь цикл присмотра на столько же.
    /// </remarks>
    private static readonly HttpClient Talk = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>
    /// Упал ли sing-box из-за застрявшего в памяти ядра драйвера Wintun (Code 38):
    /// «The driver could not be loaded because a previous version of the driver is still in memory».
    /// </summary>
    public static bool IsDriverStuckInMemory(string? fatal) =>
        fatal is not null
        && fatal.Contains("previous version of the driver is still in memory", StringComparison.OrdinalIgnoreCase);

    /// <summary>Пояснение к фатальному отказу sing-box; <c>null</c> — сказать сверх строки движка нечего.</summary>
    public static string? ExplainFatal(string? fatal, Core.Diagnostics.VanguardState? vanguard = null)
    {
        if (!IsDriverStuckInMemory(fatal))
            return null;

        if (vanguard?.Present == true)
        {
            return "драйвер туннеля Wintun застрял в памяти ядра — рядом обнаружен Riot Vanguard. "
                + "После запуска Valorant античит может мешать выгрузке драйвера при перезапуске движков: "
                + "нужна полная перезагрузка компьютера (именно «Перезагрузка», не «Завершение работы»)";
        }

        return "драйвер туннеля Wintun застрял в памяти ядра — прежняя версия не выгрузилась. "
            + "Поможет полная перезагрузка компьютера (именно «Перезагрузка», не «Завершение работы»)";
    }

    protected override EngineErrorMatch? DiagnoseExit(int exitCode, string? fatal)
    {
        var vanguard = IsDriverStuckInMemory(fatal) ? Core.Diagnostics.VanguardScan.Detect() : null;
        return EngineErrors.DiagnoseSingBox(exitCode, fatal, vanguard);
    }

    protected override string? Advice(int exitCode, string? fatal) =>
        DiagnoseExit(exitCode, fatal)?.Advice;

    protected override bool IsPermanentStartFailure(int exitCode, string? fatal) =>
        DiagnoseExit(exitCode, fatal)?.Permanent == true;

    protected override void OnStopping()
    {
        CancelRunTasks();
    }

    protected override void OnStopped()
    {
        CancelRunTasks();
        ForgetFakeAddresses();
    }

    protected override bool UsesGentleStop => true;

    protected override bool LogGentleStopSuccess => true;

    /// <summary>Сколько ждать исчезновения прежнего адаптера TUN перед запуском sing-box.</summary>
    internal TimeSpan TunReleaseWaitTimeout { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>Интервал опроса списка адаптеров Windows при ожидании освобождения TUN.</summary>
    internal TimeSpan TunReleasePollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Проверка наличия адаптера с заданным именем (переопределяется в тестах).</summary>
    internal Func<string, bool>? TunAdapterExists { get; set; }

    /// <summary>
    /// Перед запуском sing-box дожидается, пока Windows PnP освободит прежний адаптер TUN
    /// (<c>netzapret0</c>), чтобы не упереться в 15-секундный таймаут Wintun при быстром перезапуске.
    /// </summary>
    protected override async Task PrepareAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_configPath))
            return;

        string? interfaceName;
        try
        {
            interfaceName = TunInterfaceFallback.CurrentInterfaceName(File.ReadAllText(_configPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(interfaceName))
            return;

        var exists = TunAdapterExists ?? DefaultTunAdapterExists;
        if (!exists(interfaceName))
            return;

        var sw = Stopwatch.StartNew();
        var deadline = TunReleaseWaitTimeout;
        var poll = TunReleasePollInterval > TimeSpan.Zero ? TunReleasePollInterval : TimeSpan.FromMilliseconds(50);

        while (sw.Elapsed < deadline && exists(interfaceName))
        {
            await Task.Delay(poll, cancellationToken).ConfigureAwait(false);
        }

        if (!exists(interfaceName))
            Note($"адаптер TUN «{interfaceName}» освободился за {sw.Elapsed.TotalSeconds:0.0} с");
        else
            Note($"адаптер TUN «{interfaceName}» всё ещё числится в системе спустя {sw.Elapsed.TotalSeconds:0.0} с — продолжаю запуск");
    }

    private static bool DefaultTunAdapterExists(string interfaceName)
    {
        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Any(n => string.Equals(n.Name, interfaceName, StringComparison.OrdinalIgnoreCase));
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Сколько ждать штатного выхода sing-box по Ctrl+C до принудительного <c>Kill</c>.
    /// 8 с вместо 3 с (отчёт NZ-9B362D, 27.12): на медленных дисках и ПК сброс
    /// <c>engine-cache.db</c> и удаление устройства Wintun (<c>Delete Device - SWD\WINTUN</c>)
    /// занимают больше 3 с; принудительный <c>Kill</c> посреди PnP-удаления подвешивает
    /// Wintun в ядре Windows. На быстрых ПК процесс по-прежнему выходит за доли секунды.
    /// </summary>
    internal static readonly TimeSpan DefaultGentleStopTimeout = TimeSpan.FromSeconds(8);

    internal TimeSpan GentleStopTimeout { get; set; } = DefaultGentleStopTimeout;

    /// <summary>
    /// Ctrl+C и ожидание штатного выхода (<see cref="GentleStopTimeout"/>): при штатном
    /// выходе движок дописывает файл кэша и корректно удаляет устройство Wintun
    /// (<see cref="ConsoleInterrupt"/>). Не вышел — <c>Kill</c>.
    /// </summary>
    protected override Task<bool> StopGentlyAsync(Process process, CancellationToken cancellationToken) =>
        ConsoleInterrupt.StopAsync(process, GentleStopTimeout, cancellationToken);

    protected override Task<ConsoleInterrupt.StopResult> StopGentlyDetailedAsync(Process process, CancellationToken cancellationToken) =>
        ConsoleInterrupt.StopDetailedAsync(process, GentleStopTimeout, cancellationToken);

    /// <summary>
    /// Сбрасывает кэш DNS Windows — после подъёма движка и после остановки.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Именам, уведённым в VPN, движок раздаёт подменные адреса по порядку —
    /// 198.18.0.2, .3 и дальше, fc00::2 и дальше, — и после перезапуска
    /// раздаёт заново: своего кэша у него нет (его файл хранит и выбор
    /// в селекторе, из-за чего 23.09 залипал WARP, и заводился только
    /// ради MASQUE; с 20.10 таблицу fakeip в нём хранит настройка
    /// <c>AppSettings.FakeIpMemory</c>, по умолчанию включённая, — тогда
    /// адреса после перезапуска те же, а селектор на место ставит
    /// <see cref="OnReadyAsync"/>). А Windows держит ответ десять минут:
    /// замер 26.09 — www.cometapi.com → 198.18.0.3, TTL 600.
    /// </para>
    /// <para>
    /// Вот и выходило: после перезапуска браузер ещё до десяти минут ходил
    /// по старому адресу, который движок уже отдал другому имени. Только
    /// за 26.09 fc00::2 побывал virustotalcloud.firebaseapp.com,
    /// claudeusercontent.com и www.cometapi.com. Соединение уходило не туда —
    /// сброс, чужой сертификат, пустая страница: cometapi дал
    /// ERR_CONNECTION_RESET через минуту после перезапуска, у Claude «иногда
    /// не работает при поднятых движках». После остановки то же: подменный
    /// адрес ведёт в туннель, которого уже нет.
    /// </para>
    /// <para>
    /// Сброс кэша — не правка настроек DNS: его делает и ipconfig /flushdns,
    /// и программа после каждой правки hosts. У Chrome кэш имён свой, короткий;
    /// что он сбрасывает его сам при смене адаптеров — по его устройству
    /// ожидаемо, но не проверено.
    /// </para>
    /// </remarks>
    private void ForgetFakeAddresses()
    {
        if (!NetZapret.Proxy.HostsEditor.FlushDns())
            Note("кэш DNS Windows не сброшен — до десяти минут после перезапуска "
                + "имена в VPN могут вести по старым подменным адресам.");
    }

    protected override void ForgetRunState()
    {
        CancelRunTasks();
        _bypass.Forget();

        // Заодно и остальная память о прежнем запуске. Держать её врозь
        // незачем: вся она об одном — о процессе, которого больше нет.
        _lastTrafficOk = true;
        _checkCounter = 0;
        _warm = false;
        _run++;
        Interlocked.Exchange(ref _picking, 0);
        Interlocked.Exchange(ref _returnPicking, 0);
        _returnTo = null;
        _watchCounter = 0;
        _watch.Forget();
        _pinnedPlaced = false;
        Remark = null;
        _upstreamNoted = false;
        _offlineNoted = false;
        _trafficPortMissingSinceTicks = 0;
        _trafficPortMissingNoted = false;
        _dnsViaTunnel = null;
        _dnsLeversChecked = false;
        _dnsCheckCounter = 0;
        _directDns = null;
        _directDnsOk = true;
        _directDnsMeasured = false;
        _directPrimaryConfirmed = false;
        _directDnsAnswers = 0;

        // Режим DNS нового движка надзор не знает, пока не спросит
        // (ResetDnsLeversAsync): без файла кэша он из конфига, по умолчанию,
        // с файлом — прежний. До 25.10 прежний помнился здесь: после перезапуска
        // надзор считал «по TCP» поставленным и не ставил его в движок, который
        // снова спрашивал молчащий DoH.
        _directTcpOk = false;
        _spareOk = false;
        _dnsMode = null;
        _deferredCachedDnsMode = null;
        _startupDnsProbeTask = null;
        _dnsLastOk = false;
        _lastDnsDownNotice = null;
        _resumeGraceUntilTicks = 0;
        _resumeNeedsVerify = false;
        _networkWasDown = false;
        _networkReturnGraceUntilTicks = 0;
        _networkReturnDnsSuppressNoted = false;
        _directPrimaryConfirmed = true;
        _dnsAllFailStreak = 0;
        _dnsDownRecheckTicks = 0;
        _dnsBlockedByFirewall = false;
        _dnsNoInternet = false;
        _dnsForeignBlocked = false;
        _lastInternetProbe = null;
        _dnsForeignTunnel = null;
        _lastPrimaryDnsFailure = null;
        _lastSpareDnsFailure = null;
        DnsNotice = null;
        DnsDown = false;
        _slowNetworkInit = false;
        _slowTunOpen = false;
        Volatile.Write(ref _realityRefusedTicks, 0);

        foreach (var pool in _pools)
            pool.Forget();
    }

    /// <summary>
    /// Когда движок последний раз написал об отказе REALITY (<see cref="RealityRefusal"/>);
    /// тики UTC, 0 — не писал.
    /// </summary>
    /// <remarks>
    /// Числом, а не датой: пишет насос вывода, читает проверка — из разных потоков.
    /// </remarks>
    private long _realityRefusedTicks;

    /// <summary>
    /// Движок пожаловался на зависание инициализации сетевой подсистемы Windows
    /// (<c>initialize interface monitor take too much time</c> /
    /// <c>initialize network take too much time</c> — отчёт NZ-6AB1F0, 20.12).
    /// </summary>
    private volatile bool _slowNetworkInit;

    /// <summary>
    /// Движок пожаловался на зависание открытия адаптера Wintun
    /// (<c>inbound/tun[tun-in]: open interface take too much time to finish!</c> — отчёт NZ-9B362D, 27.12).
    /// </summary>
    private volatile bool _slowTunOpen;

    /// <summary>
    /// Маркер в <see cref="SupervisedService.LastError"/> при <c>NZ-START-TIMEOUT</c>,
    /// когда рядом поднят чужой VPN-туннель (отчёт NZ-6AB1F0, 20.12).
    /// </summary>
    internal const string ForeignTunnelConflictMarker = DnsLadder.ForeignTunnelMarker;

    /// <summary>Проверка поднятых чужих VPN-туннелей при таймауте старта (переопределяется в тестах).</summary>
    internal Func<string, IReadOnlyList<Core.Diagnostics.OtherTunnel>>? ProbeForeignTunnels { get; set; }

    /// <remarks>
    /// Строка на соединение — горячий путь: одно сравнение подстроки, без разбора.
    /// </remarks>
    protected override void Observe(string line)
    {
        if (RealityRefusal.In(line))
            Volatile.Write(ref _realityRefusedTicks, DateTimeOffset.UtcNow.UtcTicks);

        if (!_slowNetworkInit && IsSlowNetworkInitLine(line))
            _slowNetworkInit = true;

        if (!_slowTunOpen && IsSlowTunOpenLine(line))
            _slowTunOpen = true;
    }

    internal void ObserveOutput(string line) => Observe(line);

    internal static bool IsSlowNetworkInitLine(string? line) =>
        line is not null
        && line.Contains("take too much time", StringComparison.OrdinalIgnoreCase)
        && (line.Contains("initialize interface monitor", StringComparison.OrdinalIgnoreCase)
            || line.Contains("initialize network", StringComparison.OrdinalIgnoreCase));

    internal static bool IsSlowTunOpenLine(string? line) =>
        line is not null
        && line.Contains("take too much time", StringComparison.OrdinalIgnoreCase)
        && line.Contains("open interface", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Сервер, на котором движок отказался подняться, убирается из конфига, и старт
    /// повторяется (обсуждение №38, 28.10 — см. <see cref="BrokenOutbound"/>).
    /// </summary>
    /// <remarks>
    /// Правится файл этого запуска: окно пересобирает его при каждом старте,
    /// так что сервер не пропадает навсегда — следующий старт уберёт его снова,
    /// если ключ так и не починили. В журнал — какой сервер и почему.
    /// </remarks>
    /// <summary>Выполнено ли уже переключение имени TUN в текущей попытке <see cref="StartAsync"/>.</summary>
    private bool _tunSwitchedInStart;

    internal Task<bool> TryRepairForTestAsync(string? fatal, int repairs) =>
        RepairAfterFailedStartAsync(fatal, repairs, CancellationToken.None);

    protected override Task<bool> RepairAfterFailedStartAsync(
        string? fatal, int repairs, CancellationToken cancellationToken)
    {
        if (repairs == 0)
            _tunSwitchedInStart = false;

        return Task.FromResult(RepairAfterFailedStart(fatal));
    }

    protected override bool RepairAfterFailedStart(string? fatal)
    {
        try
        {
            var raw = File.ReadAllText(_configPath);

            if (BrokenOutbound.Remove(raw, fatal) is var (config, tag))
            {
                SingBoxConfigCompiler.WriteToFile(_configPath, config);
                Note($"сервер «{tag}» убран из конфига: движок отказался его поднять — {Said(fatal)}");
                return true;
            }

            // По отчётам 10.12 и NZ-7685D9 (02.01.2027) после быстрого перезапуска или внезапного
            // завершения процесса Windows PnP не отдаёт прежнее имя адаптера TUN (configure tun interface:
            // file not found / already exists). Пробуем следующее запасное имя (netzapret0 → … → netzapret3),
            // но не больше одного переключения за одну попытку StartAsync, чтобы при сломанном драйвере
            // не тратить 60 секунд подряд на все имена сразу.
            if (!_tunSwitchedInStart
                && TunInterfaceFallback.SwitchToFallback(raw, fatal) is var (switched, prev, next))
            {
                _tunSwitchedInStart = true;
                SingBoxConfigCompiler.WriteToFile(_configPath, switched);
                Note($"адаптер TUN «{prev}» не освободился — пробую запасное имя «{next}»");
                return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Отказ REALITY объясняет нынешнюю неудачу туннеля.</summary>
    private bool RealityRefused =>
        Volatile.Read(ref _realityRefusedTicks) is var ticks and not 0
        && RealityRefusal.Recent(new DateTimeOffset(ticks, TimeSpan.Zero), DateTimeOffset.UtcNow);

    // Ради DNS — своё имя: по «sing-box» окно узнаёт туннель (DnsEngine.ServiceName).
    public override string Name => _dnsOnly ? DnsEngine.ServiceName : "sing-box";

    /// <summary>
    /// Увеличенный лимит готовности для sing-box: на медленных машинах (HDD, проверка 109 МБ
    /// антивирусом, старая Windows 10 PnP Wintun) открытие адаптера TUN и Clash API занимает
    /// 14–25+ с (отчёт NZ-CEAFDE, 16.12). На быстрых ПК цикл выходит сразу по первому ответу
    /// Clash API (1–3 с) или при немедленном выходе процесса, так что задержка не добавляется.
    /// </summary>
    public override TimeSpan? ReadinessTimeout => TimeSpan.FromSeconds(40);

    public override IReadOnlyList<string> EngineProcessNames => ["sing-box"];

    protected override bool IsFailureLine(string line) =>
        base.IsFailureLine(line)
        || line.StartsWith("panic:", StringComparison.Ordinal)
        || line.StartsWith("fatal error:", StringComparison.Ordinal)
        || line.StartsWith("Exception 0x", StringComparison.OrdinalIgnoreCase);

    public override string? ValidatePrerequisites()
    {
        if (!File.Exists(_executablePath))
            return $"движок не найден: {_executablePath}";

        if (!File.Exists(_configPath))
            return $"конфиг не найден: {_configPath}";

        return null;
    }

    protected override ProcessStartInfo BuildStartInfo() => new()
    {
        FileName = _executablePath,
        ArgumentList = { "run", "-c", Path.GetFullPath(_configPath) },
        WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(_executablePath)) ?? ".",
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,

        // Кодировка задаётся явно, иначе .NET разбирает вывод движка в кодовой
        // странице консоли — на русской Windows это не UTF-8, и байты имени
        // сервера превращаются в кашу, которую журнал честно записывает
        // обратно. Получалось двойное перекодирование: в файле лежало
        // «рџ‡єрџ‡ё Hysteria2 | РЎРЁРђ» вместо флага и слова «США».
        //
        // Стало заметно, когда журнал перестал быть свалкой и начал читаться:
        // проверка достаёт оттуда, через какой выход шло имя и что ответила
        // труба, — и имя выхода в отчёте было нечитаемым.
        StandardOutputEncoding = new UTF8Encoding(false),
        StandardErrorEncoding = new UTF8Encoding(false),
    };

    /// <summary>
    /// Отвечает ли на порту именно наш Clash API (с нашим секретом из конфига),
    /// а не чужой процесс, случайно занявший тот же порт.
    /// </summary>
    /// <remarks>
    /// До 02.12 здесь стояла голая TCP-проверка порта (<c>IsPortAcceptingAsync</c>):
    /// при чужом слушателе на 9090 надзор принимал его за наш движок, звал
    /// <see cref="OnReadyAsync"/> (получая отказ на выборе группы), а наш
    /// <c>sing-box</c> в ту же секунду падал с <c>WSAEADDRINUSE</c> (11 раз
    /// подряд в <c>sing-box.log.1</c>).
    /// </remarks>
    /// <summary>
    /// Таймаут одной проверки живости Clash API на loopback.
    /// 5 с вместо 2 с (отчёт NZ-CEAFDE, 16.12): при закрытом порте Windows возвращает отказ
    /// сразу, живой движок отвечает за миллисекунды, а короткий фриз перегруженной ОС
    /// на 2–3 с перестаёт вызывать ложные промахи и перезапуски.
    /// </summary>
    internal TimeSpan ClashAliveTimeout { get; init; } = TimeSpan.FromSeconds(5);

    protected internal override void NoteReadinessTimeout(TimeSpan timeout)
    {
        IReadOnlyList<Core.Diagnostics.OtherTunnel> foreignTunnels = [];
        if (!_dnsOnly || _slowNetworkInit)
        {
            try
            {
                var probe = ProbeForeignTunnels ?? Core.Diagnostics.OtherVpnScan.Tunnels;
                foreignTunnels = probe(CurrentOurTunnelName()) ?? [];
            }
            catch (Exception)
            {
                foreignTunnels = [];
            }
        }

        var (lastError, logNote) = DescribeReadinessTimeout(_healthPort, timeout, _slowNetworkInit, foreignTunnels, _slowTunOpen);
        LastError = lastError;
        Note(logNote);
    }

    private string CurrentOurTunnelName()
    {
        if (File.Exists(_configPath))
        {
            try
            {
                if (TunInterfaceFallback.CurrentInterfaceName(File.ReadAllText(_configPath)) is { Length: > 0 } name)
                    return name;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return new SingBoxOptions().TunInterfaceName;
    }

    internal static (string LastError, string LogNote) DescribeReadinessTimeout(
        int healthPort,
        TimeSpan timeout,
        bool slowNetworkInit,
        IReadOnlyList<Core.Diagnostics.OtherTunnel> foreignTunnels,
        bool slowTunOpen = false)
    {
        const string baseError = "функциональная проверка не прошла за отведённое время";
        var prefix = $"Clash API (127.0.0.1:{healthPort}) не ответил за {timeout.TotalSeconds:0} с";

        if (foreignTunnels.Count > 0)
        {
            var tunnels = FormatForeignTunnels(foreignTunnels);
            if (slowNetworkInit)
            {
                return (
                    $"{baseError} — sing-box завис на инициализации сетевых интерфейсов Windows, рядом {ForeignTunnelConflictMarker}: {tunnels}. "
                        + "Отключите сторонний VPN-туннель и перезапустите движки; если не поможет, сделайте полную перезагрузку компьютера (именно «Перезагрузка», не «Завершение работы»)",
                    $"{prefix} — движок завис на инициализации сети/интерфейсов (initialize interface monitor), рядом {ForeignTunnelConflictMarker}: {tunnels}.");
            }

            if (slowTunOpen)
            {
                return (
                    $"{baseError} — sing-box завис при открытии адаптера TUN (Wintun: open interface), рядом {ForeignTunnelConflictMarker}: {tunnels}. "
                        + "Отключите сторонний VPN-туннель и перезапустите движки; если не поможет, сделайте полную перезагрузку компьютера (именно «Перезагрузка», не «Завершение работы»)",
                    $"{prefix} — движок завис при открытии адаптера TUN (Wintun: open interface), рядом {ForeignTunnelConflictMarker}: {tunnels}.");
            }

            return (
                $"{baseError} — рядом {ForeignTunnelConflictMarker}: {tunnels}. "
                    + "Отключите сторонний VPN-туннель и перезапустите движки",
                $"{prefix} — процесс жив, но движок не успел поднять TUN или открыть порт управления; рядом {ForeignTunnelConflictMarker}: {tunnels}.");
        }

        if (slowNetworkInit)
        {
            return (
                $"{baseError} — sing-box завис на инициализации сетевых интерфейсов Windows или драйвера Wintun (initialize interface monitor). "
                    + "Закройте другие VPN и неиспользуемые виртуальные адаптеры или сделайте полную перезагрузку компьютера (именно «Перезагрузка», не «Завершение работы»)",
                $"{prefix} — движок завис на инициализации сети/интерфейсов (initialize interface monitor) и не успел поднять TUN или открыть порт управления.");
        }

        if (slowTunOpen)
        {
            return (
                $"{baseError} — sing-box завис при открытии адаптера TUN (Wintun: open interface). "
                    + "Попробуйте перезапустить движки; если повторится — сделайте полную перезагрузку компьютера (именно «Перезагрузка», не «Завершение работы»)",
                $"{prefix} — движок завис при открытии адаптера TUN (Wintun: open interface) и не успел поднять порт управления.");
        }

        return (
            baseError,
            $"{prefix} — процесс жив, но движок не успел поднять TUN или открыть порт управления.");
    }

    private static string FormatForeignTunnels(IReadOnlyList<Core.Diagnostics.OtherTunnel> foreignTunnels)
    {
        const int maxShown = 3;
        var shown = foreignTunnels.Take(maxShown).Select(t =>
            string.IsNullOrWhiteSpace(t.Description) ? t.Name : $"{t.Name} ({t.Description})");
        var text = string.Join(", ", shown);
        if (foreignTunnels.Count > maxShown)
            text += $" и ещё {foreignTunnels.Count - maxShown}";
        return text;
    }

    private async Task<bool> IsClashAliveAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ClashAliveTimeout);

        using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));
        return await api.AliveAsync(limit.Token).ConfigureAwait(false);
    }

    public override async Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken)
    {
        if (IsSuspended)
            return ServiceCheck.Healthy;

        // Clash API — единственный признак, отделяющий сломанный движок
        // от мёртвой подписки. Не отвечает — процесс жив, но не работает:
        // такое перезапуском и лечится.
        if (!await IsClashAliveAsync(cancellationToken).ConfigureAwait(false))
            return IsSuspended ? ServiceCheck.Healthy : ServiceCheck.Broken;

        // Рычаги DNS — раз на запуск и раньше всего прочего: с файлом кэша
        // движок поднимается с режимом и путём прошлого запуска (ResetDnsLeversAsync).
        if (!_dnsLeversChecked)
            _dnsLeversChecked = await ResetDnsLeversAsync(cancellationToken);

        // Ради DNS (или при конфиге без VPN-выходов) сторожить выход и проверять проход трафика нечем.
        // А резолвер есть — он и есть вся работа такого движка.
        if (_dnsOnly || !_hasProxyExits)
        {
            if (DnsWatched)
                await WatchDnsAsync(tunnel: false, cancellationToken);

            return ServiceCheck.Healthy;
        }

        if (!_warm)
            return ServiceCheck.Healthy;

        bool inResumeGrace = InResumeGrace;

        if (!inResumeGrace)
        {
            await WatchExitAsync(cancellationToken);
            await WatchPoolsAsync(cancellationToken);
        }

        if (_trafficPort is null)
        {
            // Резолвер — и без «Проверки прохода» в настройках: своей проверкой,
            // так же редко; туннель для «авто» — через вход health-in. Здоровья
            // службы она не меняет.
            if (DnsWatched)
                await WatchDnsAsync(tunnel: CanFallbackDnsToTunnel, cancellationToken);

            return ServiceCheck.Healthy;
        }

        // Порт проверки есть не во всяком конфиге: собранный прежней версией
        // или руками, он может не содержать входа вовсе. Настаивать в таком
        // случае нельзя — проверка не пройдёт никогда, и супервизор будет
        // убивать исправный движок, пока не исчерпает попытки перезапуска.
        // Именно так и было: с TUN локального входа не существовало,
        // и рабочий туннель гасился по кругу.
        if (!await SingBoxRunner.IsPortAcceptingAsync(_trafficPort.Value, TimeSpan.FromSeconds(1), cancellationToken))
        {
            long nowTicks = TickCount64();
            if (_trafficPortMissingSinceTicks == 0)
                _trafficPortMissingSinceTicks = nowTicks;

            if (nowTicks - _trafficPortMissingSinceTicks < (long)TrafficPortGrace.TotalMilliseconds)
                return ServiceCheck.Broken;

            if (!_trafficPortMissingNoted)
            {
                _trafficPortMissingNoted = true;
                Note(
                    $"на порту {_trafficPort} никто не слушает — в конфиге нет входа проверки. " +
                    "Проход трафика не проверяется, движок считается живым по Clash API. " +
                    "Перезапустите движки, чтобы пересобрать конфиг.");
            }

            if (DnsWatched)
            {
                await RunDnsCheckLockedAsync(
                    () => ShouldRunFastDnsCheck(inResumeGrace) || ++_checkCounter % _trafficCheckEvery == 0,
                    tunnelOk: true,
                    cancellationToken);
            }

            return ServiceCheck.Healthy;
        }

        _trafficPortMissingSinceTicks = 0;

        // Глубокая проверка делается редко: она уходит в сеть и стоит секунды.
        // Между проверками используется её последний результат. Префиксный
        // инкремент (02.12) даёт свежему туннелю один интервал (30 с) на прогрев,
        // вместо того чтобы объявлять его сломанным на пятой секунде после старта;
        // прямой DNS при этом проверяется сразу, чтобы мёртвый резолвер не ждал.
        // После пробуждения или возвращения сети перепроверяем ускоренно, не дожидаясь 30 с.
        bool networkReturned = _offlineNoted && NetworkUp();
        bool fastTraffic = _resumeNeedsVerify || networkReturned;
        bool runTraffic = (++_checkCounter % _trafficCheckEvery == 0) || fastTraffic;

        if (!runTraffic)
        {
            if (DnsWatched)
            {
                await RunDnsCheckLockedAsync(
                    () => ShouldRunFastDnsCheck(inResumeGrace),
                    tunnelOk: _lastTrafficOk && !_bypass.Engaged,
                    cancellationToken);
            }

            if (inResumeGrace && !_bypass.Engaged)
                return ServiceCheck.Healthy;

            return _lastTrafficOk ? ServiceCheck.Healthy : ServiceCheck.UpstreamDown;
        }

        // Пока обход включён, общая проверка отвечать на наш вопрос перестаёт:
        // она идёт через прямой выход и удаётся всегда. Мерить надо сами
        // выходы — иначе нас вернуло бы в мёртвый туннель на следующем же
        // шаге, и так по кругу.
        string? returnTarget = null;
        bool trafficOk;
        if (_bypass.Engaged)
        {
            (trafficOk, returnTarget) = await ExitsAliveAsync(cancellationToken);
        }
        else
        {
            trafficOk = ProbeTrafficAsync is not null
                ? await ProbeTrafficAsync(_trafficPort.Value, cancellationToken)
                : await CheckTrafficAsync(_trafficPort.Value, cancellationToken);
        }

        if (IsSuspended)
            return ServiceCheck.Healthy;

        _lastTrafficOk = trafficOk;

        // Первое окно после пробуждения: если сеть или транспортный мод ещё поднимаются,
        // не включаем обход и не рисуем «туннель проверку не проходит», но DNS уже меряем.
        inResumeGrace = InResumeGrace;
        if (!_lastTrafficOk && inResumeGrace && !_bypass.Engaged)
        {
            if (DnsWatched)
                await RunDnsCheckLockedAsync(static () => true, tunnelOk: false, cancellationToken);

            return ServiceCheck.Healthy;
        }

        if (!inResumeGrace)
            _resumeNeedsVerify = false;

        // Без сети молчит всё, и выходы тут ни при чём (23–24.10: Wi-Fi после сна и
        // включения подключался минуты, а «Главная» писала «мёртв выход подписки»).
        // Обход тоже не включается: увести трафик мимо туннеля некуда, а включённый
        // держался бы и после того, как сеть появится, до живого замера выхода.
        if (!_lastTrafficOk && !NetworkUp())
        {
            LastError = PhysicalNetwork.Offline;

            if (!_offlineNoted)
            {
                _offlineNoted = true;
                Note($"трафик не проходит: {PhysicalNetwork.Offline}. Серверы подписки и движок тут ни при чём — "
                    + "проверка продолжится, когда сеть появится.");
            }

            return ServiceCheck.UpstreamDown;
        }

        _offlineNoted = false;

        await ApplyBypassAsync(_lastTrafficOk, returnTarget, cancellationToken);

        bool dnsAnswered = true;
        if (DnsWatched)
            dnsAnswered = await RunDnsCheckLockedAsync(static () => true, tunnelOk: _lastTrafficOk && !_bypass.Engaged, cancellationToken);

        if (_lastTrafficOk)
        {
            if (inResumeGrace && dnsAnswered)
            {
                _resumeNeedsVerify = false;
                _resumeGraceUntilTicks = 0;
                _checkCounter = 0;
            }

            return ServiceCheck.Healthy;
        }

        // При включённом обходе сеть работает — мимо туннеля, но работает.
        // Называть это здоровьем нельзя: трафик идёт не туда, куда просили,
        // и сказать об этом должно состояние, а не только журнал.
        if (_bypass.Engaged)
        {
            LastError = RealityRefused
                ? $"трафик идёт мимо туннеля: {RealityRefusal.Explanation}"
                : "выходы подписки не отвечают — трафик идёт мимо туннеля";
            return ServiceCheck.UpstreamDown;
        }

        // Движок отвечает по своему API, а наружу не доходит. Перезапуск
        // тут бесполезен и вреден: восемнадцать секунд тишины, и подъём
        // в ту же мёртвую подписку.
        //
        // Замер 20.09 у владельца: семь из девяти серверов не отвечали,
        // в журнале движка подряд «stream error: INTERNAL_ERROR; received
        // from peer» и «report handshake success: connection timed out».
        // Супервизор при этом исправно гасил здоровый движок.
        LastError = RealityRefused
            ? $"трафик через прокси не проходит: {RealityRefusal.Explanation}"
            : "трафик через прокси не проходит — похоже, мёртв выход подписки, а не движок";

        if (!_upstreamNoted)
        {
            _upstreamNoted = true;
            Note(RealityRefused
                ? $"трафик не проходит, но движок отвечает по Clash API: {RealityRefusal.Explanation}."
                : "трафик не проходит, но движок отвечает по Clash API. "
                    + "Перезапускать его незачем: скорее всего не отвечают серверы подписки. "
                    + "Проверьте их в разделе «VPN».");
        }

        return ServiceCheck.UpstreamDown;
    }

    /// <summary>
    /// Переключает группу выбора, если положение изменилось.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Через Clash API, а не пересборкой конфига: переключение мгновенно
    /// и не рвёт того, что ещё работало. Пересборка означала бы перезапуск
    /// движка — полминуты тишины ради того, чтобы починить тишину.
    /// </para>
    /// <para>
    /// Неудача переключения не считается бедой службы. Движок мог как раз
    /// перезапускаться; на следующей проверке попробуем снова, а состояние
    /// <see cref="TunnelBypass"/> при неудаче откатывается — иначе мы бы
    /// считали трафик уведённым, когда он по-прежнему идёт в мёртвый туннель.
    /// </para>
    /// </remarks>
    private async Task ApplyBypassAsync(bool tunnelWorks, string? returnTarget, CancellationToken cancellationToken)
    {
        if (!_bypassWhenDead)
            return;

        bool wasUnconfirmed = _bypass.Unconfirmed;
        var action = _bypass.Observe(tunnelWorks);

        if (action == BypassAction.Keep)
            return;

        using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));

        // Возврат из обхода — прямо на выход, выбранный ExitsAliveAsync, а не через
        // разделяемое поле _returnTo, которое фоновый StartReturnPick мог успеть переписать.
        var target = _bypass.TargetFor(action, returnTarget ?? _returnTo ?? LatencyGroup);

        if (!await SelectMirroredAsync(api, SelectorGroup, target, cancellationToken).ConfigureAwait(false))
        {
            // Откат: положение осталось прежним. При отказе Release движок остался
            // на direct, поэтому сбрасывать в Engaged=false через Forget() нельзя.
            _bypass.Revert(action);
            return;
        }

        if (action == BypassAction.Release)
            _returnTo = null;

        Note(action == BypassAction.Engage
            ? (wasUnconfirmed
                ? "выход ответил на замер, но трафик через него не прошёл — трафик снова уведён мимо туннеля, "
                    + "чтобы не легла вся сеть. Он идёт открыто и с домашнего адреса. "
                    + "Вернём в туннель, как только выход оживёт; отключается настройкой."
                : "выходы подписки не отвечают три проверки подряд — трафик уведён мимо туннеля, "
                    + "чтобы не легла вся сеть. Он идёт открыто и с домашнего адреса. "
                    + "Вернём в туннель, как только выход оживёт; отключается настройкой.")
            : "выход подписки ожил — трафик возвращён в туннель.");
    }

    /// <summary>
    /// Ожил ли хоть один выход.
    /// </summary>
    /// <remarks>
    /// Спрашивается у самого движка: он замеряет группу автоподбора тем же
    /// способом, каким выбирает быстрейший, и меряет то, через что пойдёт
    /// трафик, а не его копию. Свой пробник здесь не годится — он поднял бы
    /// второй sing-box, а учётная запись MASQUE лежит в кэше работающего,
    /// и файл занят им же.
    /// </remarks>
    private int _returnPicking;

    private async Task<(bool Alive, string? Target)> ExitsAliveAsync(CancellationToken cancellationToken)
    {
        using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));

        // Выбранный руками — первым: снять обход на него, а не в автоподбор
        // (до 01.10 выбор человека так терялся до перезапуска).
        if (_pinnedPlaced)
        {
            var pinned = await api.MeasureDetailedAsync(_preferredExit!, _watchUrl, CheckTimeout, cancellationToken);
            if (pinned.IsApiUnavailable)
                return (false, null);

            Record(_preferredExit!, pinned.Delay);

            if (pinned.IsOk)
            {
                _returnTo = _preferredExit;
                return (true, _preferredExit);
            }

            if (!_watch.MayLeaveBypassElsewhere)
            {
                _returnTo = null;
                return (false, null);
            }
        }

        // Если фоновый подбор уже нашёл живой выход — перепроверяем его и снимаем обход.
        if (_returnTo is { } found && found != _preferredExit)
        {
            var recheck = await api.MeasureDetailedAsync(found, _watchUrl, CheckTimeout, cancellationToken);
            if (recheck.IsApiUnavailable)
                return (false, null);

            Record(found, recheck.Delay);
            if (recheck.IsOk)
                return (true, found);

            _returnTo = null;
        }

        // В обходе селектор стоит на direct — меряем автоподбор, а не его.
        var latency = await api.MeasureDetailedAsync(LatencyGroup, _watchUrl, CheckTimeout, cancellationToken);
        if (latency.IsApiUnavailable)
            return (false, null);

        if (latency.IsOk)
        {
            _returnTo = null;
            return (true, LatencyGroup);
        }

        // Выбранный автоподбором молчит — ищем живого по одному в фоне, чтобы не
        // замораживать весь цикл ProcessSupervisor на 2–3 минуты на мёртвой подписке.
        StartReturnPick();
        return (false, null);
    }

    private void StartReturnPick()
    {
        if (Interlocked.Exchange(ref _returnPicking, 1) != 0)
            return;

        int run = _run;
        var stop = CurrentRunToken();

        _ = Task.Run(async () =>
        {
            try
            {
                using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));
                var found = await PickOneByOneAsync(api, stop, notifyNoLive: true);

                if (run == _run && !stop.IsCancellationRequested && _bypass.Engaged && found.Tag is { } tag)
                    _returnTo = tag;
            }
            catch (Exception)
            {
            }
            finally
            {
                if (run == _run)
                    Interlocked.Exchange(ref _returnPicking, 0);
            }
        }, CancellationToken.None);
    }

    /// <summary>Куда вернуть трафик при выходе из обхода; <c>null</c> — в автоподбор.</summary>
    private volatile string? _returnTo;

    /// <summary>Сериализует поочерёдный перебор серверов, чтобы пулы и фон не били продавцов залпом.</summary>
    private readonly SemaphoreSlim _pickGate = new(1, 1);

    /// <summary>Сколько ждать ответа одной проверки — как наблюдатель Xray у Trust в Happ.</summary>
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Раз во сколько опросов (по 5 с) проверять текущий выход.</summary>
    private int ExitWatchEvery => Math.Max(1, _exitCheckSeconds / 5);

    private int _watchCounter;

    /// <summary>Идёт подбор замены — второй не начинаем.</summary>
    private int _picking;

    /// <summary>Адрес проверки выхода — тот, что выбран в «Настройках туннеля» (<see cref="Ping"/>).</summary>
    private readonly string _watchUrl;

    /// <summary>
    /// Проверяет серверы автоподбора строго по одному и ставит первый ответивший.
    /// </summary>
    /// <remarks>
    /// <para>
    /// По очереди, а не залпом (владелец 28.09: «поочерёдная проверка была бы
    /// логичнее»). Групповой перезамер (/group/…/delay) бил по всем разом:
    /// 16 соединений в один вход Trust, и в тот вечер вход не принимал
    /// соединения — 763 таймаута в журнале движка. Happ с той же подпиской
    /// проверяет 2–4 сервера раз в минуту.
    /// </para>
    /// <para>
    /// Найденный ставится в селектор прямо, мимо автоподбора: тот выбирает
    /// быстрейший и после перезамера снова хватал «мигающий» сервер — быстрый,
    /// пока жив, — и 28.09 туннель качало: 22:49 мёртв, 22:51 жив, 22:51:54 мёртв.
    /// </para>
    /// </remarks>
    /// <summary>Итог поочерёдного перебора серверов: <c>Aborted = true</c>, если перебор прерван остановкой движка, потерей Clash API или сети.</summary>
    internal readonly record struct PickOutcome(string? Tag, bool Aborted);

    /// <summary>Путь к файлу памяти замеров; <c>null</c> — штатный <see cref="ServerHealthCache.DefaultPath"/> (для изоляции тестов).</summary>
    internal string? HealthCachePath { get; init; }

    /// <param name="except">Кого не проверять: закреплённый сервер, которому ищем замену.</param>
    /// <param name="group">Чей автоподбор перебирать: пула по умолчанию или пула серверов.</param>
    /// <returns>Поставленный сервер; <c>Tag == null</c> — живых нет или перебор прерван.</returns>
    internal async Task<PickOutcome> PickOneByOneAsync(
        ClashApi api, CancellationToken cancellationToken, string? except = null, bool notifyNoLive = false,
        string group = LatencyGroup)
    {
        // Без сети не ответит никто: перебор отнял бы по 3 с на сервер, а «живых
        // нет» попросило бы перечитать подписку, которую тоже не прочесть.
        // 23.10 прогрев так перебрал все 58 серверов за минуту до того, как
        // подключился Wi-Fi, и каждому записался промах.
        if (IsSuspended || !NetworkUp())
            return new PickOutcome(null, Aborted: true);

        await _pickGate.WaitAsync(cancellationToken);

        var batch = new List<(string Tag, TimeSpan? Delay, DateTimeOffset At)>();

        try
        {
            if (IsSuspended || !NetworkUp())
                return new PickOutcome(null, Aborted: true);

            int run = _run;
            var members = await api.MembersAsync(group, cancellationToken);

            if (members is null) return new PickOutcome(null, Aborted: true);
            if (members.Count == 0)
            {
                if (notifyNoLive && run == _run) RequestSubscriptionRefresh();
                return new PickOutcome(null, Aborted: false);
            }

            // Первый ответивший, в порядке последних замеров, — а не лучший из
            // всех. Владелец 29.09: «туннель очень долго переключается при смерти
            // сервера». Перебор всех по 3 с — до полуминуты без сети сверх
            // полуминуты ожидания проверки; в порядке замеров первый живой
            // обычно и есть быстрейший, и находится за секунды.
            //
            // Мигающие — после стабильных (27.10): до того их не было в группе вовсе.
            var ordered = ServerHealthCache.Load(HealthCachePath)
                .PickOrder(members.Where(tag => tag != except), _stableFirst);

            foreach (var tag in ordered)
            {
                if (run != _run || cancellationToken.IsCancellationRequested || IsSuspended || !NetworkUp())
                    return new PickOutcome(null, Aborted: true);

                var result = await api.MeasureDetailedAsync(tag, _watchUrl, CheckTimeout, cancellationToken);

                // Если сам Clash API не ответил (движок остановлен, упал или перезапустился),
                // это не промах прокси-сервера — прерываем перебор, чтобы не отравить server-health.json
                // серией мгновенных промахов по всей подписке (отчёт NZ-4B40E9, 17.12).
                if (result.IsApiUnavailable || run != _run || cancellationToken.IsCancellationRequested)
                    return new PickOutcome(null, Aborted: true);

                batch.Add((tag, result.Delay, DateTimeOffset.Now));

                if (result.IsOk)
                    return new PickOutcome(tag, Aborted: false);

                // Сеть пропала посреди перебора — остальных проверять незачем.
                if (IsSuspended || !NetworkUp())
                    return new PickOutcome(null, Aborted: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (notifyNoLive && run == _run) RequestSubscriptionRefresh();
            return new PickOutcome(null, Aborted: false);
        }
        finally
        {
            if (batch.Count > 0)
                RecordBatch(batch);

            _pickGate.Release();
        }
    }

    private void RecordBatch(IReadOnlyList<(string Tag, TimeSpan? Delay, DateTimeOffset At)> items)
    {
        try
        {
            var cache = ServerHealthCache.Load(HealthCachePath);

            foreach (var (tag, delay, at) in items)
            {
                cache.Set(new ServerHealth
                {
                    Tag = tag,
                    Success = delay is not null,
                    LatencyMs = delay?.TotalMilliseconds,
                    CheckedAt = at,
                });
            }

            cache.Save(HealthCachePath);
        }
        catch (Exception)
        {
            // Замер не записался — надзору до этого дела нет.
        }
    }

    /// <summary>
    /// Кладёт проверку в общий файл замеров — тот, что показывает вкладка VPN.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Владелец 30.09: «почему если настройка раз в минуту, последний замер
    /// 32 минуты назад». Проверки сторожа шли, но оставались в нём: вкладка
    /// показывала только свои замеры, а «мигающие» считались по ним одним
    /// (пункт «Открытого» с 29.09).
    /// </para>
    /// <para>
    /// Новых соединений это не добавляет — пишется то, что сторож и так
    /// проверил. Файл общий с окном; перезаписать чужое не даёт сам кэш
    /// (<see cref="ServerHealthCache.Save"/>).
    /// </para>
    /// </remarks>
    private void Record(string tag, TimeSpan? delay)
    {
        try
        {
            var cache = ServerHealthCache.Load(HealthCachePath);

            cache.Set(new ServerHealth
            {
                Tag = tag,
                Success = delay is not null,
                LatencyMs = delay?.TotalMilliseconds,
                CheckedAt = DateTimeOffset.Now,
            });

            cache.Save(HealthCachePath);
        }
        catch (Exception)
        {
            // Замер не записался — надзору до этого дела нет.
        }
    }

    /// <summary>
    /// Выход, через который идёт трафик: выбранный в селекторе, а если там
    /// автоподбор — выбранный им. <c>null</c> — движок не ответил.
    /// </summary>
    private static async Task<string?> CurrentExitAsync(ClashApi api, CancellationToken cancellationToken)
    {
        var selected = await api.SelectedAsync(SelectorGroup, cancellationToken);

        return selected == LatencyGroup
            ? await api.SelectedAsync(LatencyGroup, cancellationToken)
            : selected;
    }

    /// <summary>
    /// Следит за подключённым выходом; умер — по одному ищет живой и ставит его.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Решение владельца 28.09: проверять только подключённый сервер. Одно
    /// соединение через селектор — то есть ровно тем путём, каким идёт трафик,
    /// — раз в <see cref="AppSettings.ExitCheckSeconds"/> секунд.
    /// </para>
    /// <para>
    /// Промах — перепроверка на следующем опросе, через 5 с: разовый отказ
    /// бывает и у живого сервера. Два подряд — подбор замены по одному
    /// (<see cref="PickOneByOneAsync"/>), в фоне, чтобы надзор не ждал.
    /// </para>
    /// <para>
    /// Закреплённый выход меряем, но не меняем — он выбран человеком. До 30.09
    /// его не мерили вовсе, и при выбранном руками сервере настройка «проверять
    /// каждую минуту» не действовала ни на что: вкладка VPN показывала замер
    /// получасовой давности. Обход не трогаем: его ведёт своя проверка
    /// (<see cref="ExitsAliveAsync"/>).
    /// </para>
    /// <para>
    /// С настройкой «подменять выбранный сервер» (<see cref="ExitWatch"/>)
    /// молчащему закреплённому ищется замена тем же порядком, а сам он
    /// проверяется дальше — одним соединением за плановую проверку — и
    /// возвращается, ответив дважды подряд.
    /// </para>
    /// <para>
    /// Меряется сам выход, а не селектор: путь тот же, а результат ложится
    /// под тег сервера (<see cref="Record"/>). Не ответил движок на вопрос,
    /// какой выход выбран, — меряем селектор, как прежде, без записи.
    /// </para>
    /// </remarks>
    private async Task WatchExitAsync(CancellationToken cancellationToken)
    {
        // В обходе трафик идёт мимо туннеля — о замене говорить нечего.
        if (_bypass.Engaged)
            Remark = null;

        if (!_hasProxyExits || _bypass.Engaged || _exitCheckSeconds <= 0 || Volatile.Read(ref _picking) != 0 || IsSuspended || InResumeGrace)
            return;

        // После промаха — на каждом опросе, иначе по настройке.
        bool planned = !_watch.Rechecking;

        if (planned && _watchCounter++ % ExitWatchEvery != 0)
            return;

        // Без сети не отвечает никто, и искать замену — перебрать все серверы
        // впустую (так перебрал их прогрев 23.10, см. PickOneByOneAsync).
        if (!NetworkUp())
            return;

        using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));

        var exit = await CurrentExitAsync(api, cancellationToken);
        var measured = await api.MeasureDetailedAsync(exit ?? SelectorGroup, _watchUrl, CheckTimeout, cancellationToken);
        if (measured.IsApiUnavailable)
            return;

        var delay = measured.Delay;
        if (IsRecordableExit(exit))
            Record(exit!, delay);

        bool replaced = _pinnedPlaced && _watch.Replaced(exit);

        // Окну и nz: туннель здоров, но идёт не через то, что выбрано.
        Remark = replaced
            ? StandInRemark
            : (!string.IsNullOrWhiteSpace(_preferredExit) && !_pinnedPlaced ? MissingPinnedRemark : null);

        // Стоит замена — заодно спрашиваем закреплённый сервер. Только
        // на плановой проверке: перепроверка через 5 с — про замену, а два
        // ответа закреплённого с разницей в 5 с — это один ответ.
        if (planned && replaced)
        {
            var pinnedResult = await api.MeasureDetailedAsync(_preferredExit!, _watchUrl, CheckTimeout, cancellationToken);
            if (pinnedResult.IsApiUnavailable)
                return;

            var pinned = pinnedResult.Delay;
            Record(_preferredExit!, pinned);

            if (_watch.OnPinned(pinned is not null) == ExitAction.Restore
                && await SelectMirroredAsync(api, SelectorGroup, _preferredExit!, cancellationToken))
            {
                Remark = null;
                Note($"выбранный сервер «{_preferredExit}» снова отвечает — трафик возвращён на него.");
                return;
            }
        }

        if (_watch.OnCurrent(delay is not null) != ExitAction.Replace)
            return;

        // Молчит сам закреплённый — замена временная, и сказать об этом надо
        // сразу: иначе в журнале это выглядит как самовольная смена сервера.
        bool standIn = _pinnedPlaced && exit == _preferredExit;
        var exitLabel = string.IsNullOrWhiteSpace(exit) ? SelectorGroup : exit;

        StartPick(
            standIn
                ? $"выбранный сервер «{exitLabel}» не ответил дважды подряд"
                : $"выход «{exitLabel}» не ответил дважды подряд",
            except: standIn ? exit : null,
            promise: standIn ? $" Вернём «{exitLabel}», как только ответит дважды подряд." : string.Empty);
    }

    /// <summary>Можно ли записывать тег в <c>server-health.json</c> (отсекаем <c>direct</c> и служебные группы).</summary>
    internal static bool IsRecordableExit(string? tag) =>
        !string.IsNullOrWhiteSpace(tag)
        && !string.Equals(tag, "direct", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(tag, SelectorGroup, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(tag, LatencyGroup, StringComparison.OrdinalIgnoreCase);

    /// <summary>Примечание, пока вместо закреплённого сервера стоит замена.</summary>
    private string StandInRemark => $"временная замена — выбранный «{_preferredExit}» не отвечал";

    /// <summary>Примечание, когда закреплённый в настройках сервер пропал из подписки.</summary>
    private string MissingPinnedRemark => $"выбранный «{_preferredExit}» пропал из подписки — работает автоподбор";

    /// <summary>Подбор замены в фоне; итог — в журнал.</summary>
    /// <param name="except">
    /// Закреплённый сервер, которому ищем замену, — его среди кандидатов нет:
    /// ответь он при подборе, «заменой» стал бы он сам.
    /// </param>
    /// <param name="promise">Что добавить к записи о замене.</param>
    private void StartPick(string why, string? except = null, string promise = "")
    {
        if (_bypass.Engaged || Interlocked.Exchange(ref _picking, 1) != 0)
            return;

        int run = _run;
        var stop = CurrentRunToken();

        _ = Task.Run(async () =>
        {
            try
            {
                using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));
                var pick = await PickOneByOneAsync(api, stop, except, notifyNoLive: true);

                // Пока искали, движок могли перезапустить либо включить обход на direct —
                // тогда перебивать селектор нельзя (обход сам вернёт выход через _returnTo).
                if (pick.Aborted || run != _run || stop.IsCancellationRequested || _bypass.Engaged)
                {
                    if (run == _run && !stop.IsCancellationRequested && _bypass.Engaged && pick.Tag is { } found)
                        _returnTo = found;
                    return;
                }

                if (pick.Tag is { } best && await SelectMirroredAsync(api, SelectorGroup, best, stop))
                    Note($"{why} — поставлен «{best}», первый ответивший при проверке по одному.{promise}");
                else if (pick.Tag is null)
                    Note($"{why}, и ни один сервер автоподбора не ответил.");
            }
            catch (Exception)
            {
                // Не вышло сейчас — выйдет на следующем промахе.
            }
            finally
            {
                if (run == _run)
                    Interlocked.Exchange(ref _picking, 0);
            }
        }, CancellationToken.None);
    }

    /// <summary>Группа выбора в конфиге — та, что переключается.</summary>
    /// <remarks>
    /// Совпадает с <c>SingBoxOptions.SelectorTag</c>. Держать её здесь
    /// строкой неприятно, но тянуть сюда весь компилятор конфига ради
    /// двух имён — хуже: супервизор о сборке конфига ничего не знает
    /// и знать не должен.
    /// </remarks>
    private const string SelectorGroup = "auto";

    private sealed record ProxyMirrorCache(DateTime Stamp, string? Source, HashSet<string> Members);

    /// <summary>Группа, за которой следует выбор локального прокси; читается из конфига.</summary>
    private ProxyMirrorCache? _proxyMirror;

    /// <summary>
    /// Переключает группу и следом — группу локального прокси, если она идёт за этой.
    /// </summary>
    /// <remarks>
    /// У прокси своя группа без прямого выхода (<see cref="SingBoxOptions.ProxyExitTag"/>):
    /// обход туннеля ставит основную на «direct», и прокси иначе отдал бы программе
    /// домашний адрес. Всё прочее — прогрев, замена молчащего, возврат выбранного,
    /// выход из обхода — прокси повторяет. Прямой выход и пул по умолчанию в его
    /// группе не значатся и не повторяются: прокси остаётся на прежнем сервере.
    /// </remarks>
    private async Task<bool> SelectMirroredAsync(ClashApi api, string group, string target, CancellationToken cancellationToken)
    {
        if (!await api.SelectAsync(group, target, cancellationToken))
            return false;

        if (ProxyMirror() is { } mirror && mirror.Source == group && mirror.Members.Contains(target))
        {
            // Неудача — не беда основной группы: прокси останется где был.
            await api.SelectAsync(SingBoxOptions.ProxyExitTag, target, cancellationToken);
        }

        return true;
    }

    /// <summary>
    /// За какой группой следует прокси и кто в его группе — по конфигу движка.
    /// </summary>
    /// <remarks>
    /// Источник узнаётся по участникам: автоподбор пула в группе — значит, пул
    /// (<c>pool-ключ-latency</c> → <c>pool-ключ</c>), иначе пул по умолчанию.
    /// </remarks>
    private ProxyMirrorCache? ProxyMirror()
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(_configPath);

            if (Volatile.Read(ref _proxyMirror) is { } known && known.Stamp == stamp)
                return known;

            string? source = null;
            var members = new HashSet<string>(StringComparer.Ordinal);

            using (var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(_configPath)))
            {
                if (document.RootElement.TryGetProperty("outbounds", out var outbounds))
                {
                    foreach (var outbound in outbounds.EnumerateArray())
                    {
                        if (!outbound.TryGetProperty("tag", out var tag) || tag.GetString() != SingBoxOptions.ProxyExitTag)
                            continue;

                        foreach (var member in outbound.GetProperty("outbounds").EnumerateArray())
                        {
                            var name = member.GetString()!;
                            members.Add(name);

                            if (name.StartsWith(ServerPools.SelectorPrefix, StringComparison.Ordinal)
                                && name.EndsWith("-latency", StringComparison.Ordinal))
                            {
                                source = name[..^"-latency".Length];
                            }
                        }

                        source ??= SelectorGroup;
                    }
                }
            }

            var updated = new ProxyMirrorCache(stamp, source, members);
            Volatile.Write(ref _proxyMirror, updated);
            return updated;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Группа автоподбора — куда возвращаемся.</summary>
    private const string LatencyGroup = "auto-latency";

    /// <summary>Пулы серверов с маршрутами — у каждого своя группа выбора и свой сторож.</summary>
    private readonly IReadOnlyList<PoolState> _pools;

    /// <summary>Молчащий пул уводит маршруты в пул по умолчанию (AppSettings.DeadPoolToDefault).</summary>
    private readonly bool _deadPoolToDefault;

    /// <summary>
    /// Сторож пула: то же, что у пула по умолчанию, только над группой пула.
    /// </summary>
    /// <remarks>
    /// Владелец 19.10 (идеи №6): «внутри пула — как сейчас: автоподбор с заменой
    /// мёртвого или закреплённый сервер; у каждого пула свой сторож и своё
    /// закрепление». Решения о замене и возврате закреплённого — та же
    /// <see cref="ExitWatch"/>, что у <c>auto</c>.
    /// </remarks>
    private sealed class PoolState(ServerPool pool, bool replacePinned)
    {
        public ServerPool Pool { get; } = pool;

        public string Selector { get; } = ServerPools.SelectorTag(pool.Id);

        public string Latency { get; } = ServerPools.LatencyTag(pool.Id);

        public string? Pinned { get; } =
            string.IsNullOrWhiteSpace(pool.Preferred)
            || pool.Preferred == LatencyGroup
            || pool.Preferred == ServerPools.LatencyTag(pool.Id)
                ? null
                : pool.Preferred;

        public ExitWatch Watch { get; } = new(
            string.IsNullOrWhiteSpace(pool.Preferred)
            || pool.Preferred == LatencyGroup
            || pool.Preferred == ServerPools.LatencyTag(pool.Id)
                ? null
                : pool.Preferred,
            replacePinned);

        /// <summary>Группа пула есть в конфиге и поставлена на место.</summary>
        public volatile bool Present;

        /// <summary>Прогрев пула закончен — можно сторожить.</summary>
        public volatile bool Warm;

        /// <summary>Закреплённый в пуле сервер встал на старте.</summary>
        public volatile bool PinnedPlaced;

        /// <summary>Маршруты пула уведены в пул по умолчанию — живых в пуле не было.</summary>
        public volatile bool Fallen;

        /// <summary>О молчании пула уже сказано в журнале — до первого ответа не повторять.</summary>
        public volatile bool SilenceNoted;

        public int Counter;

        /// <summary>Идёт подбор в пуле — второй не начинаем.</summary>
        public int Picking;

        public void Forget()
        {
            Present = false;
            Warm = false;
            PinnedPlaced = false;
            Fallen = false;
            SilenceNoted = false;
            Counter = 0;
            Interlocked.Exchange(ref Picking, 0);
            Watch.Forget();
        }
    }

    /// <summary>
    /// Ставит группы пулов на место и прогревает их — после пула по умолчанию,
    /// по одному пулу и по одному серверу.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Тот же довод, что у прогрева <c>auto</c>: автоподбор пула при запуске
    /// ещё никого не мерил, и судить о нём рано. Пулы прогреваются по очереди,
    /// а не разом, — серверы одного продавца в разных пулах сидят на одном
    /// входе, и залп по нему закрывал вход Trust (28.09).
    /// </para>
    /// <para>
    /// Заодно это и опознание: группа пула есть в конфиге, только если в пул
    /// ведёт маршрут (<c>SingBoxConfigCompiler.PoolsInUse</c>). Не встала —
    /// пула в конфиге нет, и сторожить нечего.
    /// </para>
    /// </remarks>
    private async Task WarmPoolsAsync(int run, CancellationToken cancellationToken)
    {
        try
        {
            // Сперва пусть прогреется пул по умолчанию: через него идёт всё прочее.
            for (int i = 0; i < 60 && !_warm && run == _run; i++)
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));

        foreach (var pool in _pools)
        {
            if (run != _run)
                return;

            try
            {
                foreach (var exit in StartExits(pool.Pinned).Select(e => e == LatencyGroup ? pool.Latency : e))
                {
                    if (await SelectMirroredAsync(api, pool.Selector, exit, cancellationToken))
                    {
                        if (run != _run)
                            return;

                        pool.Present = true;
                        pool.PinnedPlaced = pool.Pinned is not null && exit == pool.Pinned;
                        pool.Watch.SetPinnedPresent(pool.PinnedPlaced);
                        break;
                    }
                }

                if (!pool.Present || pool.PinnedPlaced)
                    continue;

                if (!string.IsNullOrWhiteSpace(pool.Pinned))
                    Note($"пул «{pool.Pool.Name}»: закреплённый сервер «{pool.Pinned}» пропал из подписки — запущен автоподбор пула.");

                if (await PickOneByOneAsync(api, cancellationToken, group: pool.Latency) is { Tag: { } best } && run == _run)
                    await SelectMirroredAsync(api, pool.Selector, best, cancellationToken);
            }
            catch (Exception)
            {
                // Не вышло — пул останется на своём автоподборе.
            }
            finally
            {
                if (run == _run)
                    pool.Warm = pool.Present;
            }
        }
    }

    /// <summary>
    /// Следит за выходом каждого пула — как <see cref="WatchExitAsync"/> за пулом по умолчанию.
    /// </summary>
    /// <remarks>
    /// Обход туннеля пулы не останавливает: он про пул по умолчанию, а у пула
    /// свои серверы. Сервер, стоящий сразу в нескольких пулах, мерится за опрос
    /// один раз (идеи №6) — общий замер у сервера и так один.
    /// </remarks>
    private async Task WatchPoolsAsync(CancellationToken cancellationToken)
    {
        if (_exitCheckSeconds <= 0 || _pools.Count == 0 || IsSuspended || InResumeGrace)
            return;

        var measured = new Dictionary<string, ClashMeasureResult>(StringComparer.Ordinal);
        ClashApi? api = null;
        bool? networkUp = null;

        try
        {
            foreach (var pool in _pools)
            {
                if (!pool.Present || !pool.Warm || Volatile.Read(ref pool.Picking) != 0)
                    continue;

                bool planned = !pool.Watch.Rechecking;

                if (planned && pool.Counter++ % ExitWatchEvery != 0)
                    continue;

                networkUp ??= NetworkUp();
                if (!networkUp.Value || IsSuspended)
                    return;

                api ??= new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));

                await WatchPoolAsync(api, pool, planned, measured, cancellationToken);
            }
        }
        finally
        {
            api?.Dispose();
        }
    }

    /// <summary>Замер сервера, не больше одного за опрос; итог — в общий файл замеров.</summary>
    private async Task<ClashMeasureResult> MeasureOnceAsync(
        ClashApi api, string tag, Dictionary<string, ClashMeasureResult> measured, CancellationToken cancellationToken)
    {
        if (measured.TryGetValue(tag, out var known))
            return known;

        var result = await api.MeasureDetailedAsync(tag, _watchUrl, CheckTimeout, cancellationToken);
        if (result.IsApiUnavailable)
            return result;

        measured[tag] = result;
        Record(tag, result.Delay);

        return result;
    }

    private async Task WatchPoolAsync(
        ClashApi api, PoolState pool, bool planned, Dictionary<string, ClashMeasureResult> measured,
        CancellationToken cancellationToken)
    {
        var selected = await api.SelectedAsync(pool.Selector, cancellationToken);

        if (selected is null)
            return;

        // Пул уведён в пул по умолчанию — на плановой проверке смотрим, не ожил ли он.
        if (pool.Fallen || selected == SelectorGroup)
        {
            pool.Fallen = true;

            if (planned)
                StartPoolPick(pool, except: null, returning: true);

            return;
        }

        var exit = selected == pool.Latency
            ? await api.SelectedAsync(pool.Latency, cancellationToken)
            : selected;

        var result = exit is null
            ? await api.MeasureDetailedAsync(pool.Selector, _watchUrl, CheckTimeout, cancellationToken)
            : await MeasureOnceAsync(api, exit, measured, cancellationToken);

        if (result.IsApiUnavailable)
            return;

        bool replaced = pool.PinnedPlaced && pool.Watch.Replaced(exit);

        if (planned && replaced)
        {
            var pinned = await MeasureOnceAsync(api, pool.Pinned!, measured, cancellationToken);
            if (pinned.IsApiUnavailable)
                return;

            if (pool.Watch.OnPinned(pinned.IsOk) == ExitAction.Restore
                && await SelectMirroredAsync(api, pool.Selector, pool.Pinned!, cancellationToken))
            {
                Note($"пул «{pool.Pool.Name}»: выбранный сервер «{pool.Pinned}» снова отвечает — пул возвращён на него.");
                return;
            }
        }

        if (pool.Watch.OnCurrent(result.IsOk) != ExitAction.Replace)
            return;

        bool standIn = pool.PinnedPlaced && exit == pool.Pinned;

        StartPoolPick(pool, except: standIn ? exit : null, returning: false, silent: exit);
    }

    /// <summary>
    /// Подбор в пуле в фоне: первый ответивший ставится; никто не ответил —
    /// пул уводится в пул по умолчанию или ждёт, как велит настройка.
    /// </summary>
    /// <param name="except">Закреплённый сервер, которому ищем замену.</param>
    /// <param name="returning">Пул уведён и ищет, куда вернуться.</param>
    /// <param name="silent">Выход, который не ответил, — для журнала.</param>
    private void StartPoolPick(PoolState pool, string? except, bool returning, string? silent = null)
    {
        if (Interlocked.Exchange(ref pool.Picking, 1) != 0)
            return;

        int run = _run;
        var stop = CurrentRunToken();

        _ = Task.Run(async () =>
        {
            try
            {
                using var api = new ClashApi($"127.0.0.1:{_healthPort}", Talk, EngineKeys.Current(_configPath));

                // Закреплённый — первым: вернуть пул на выбор человека, а не на замену.
                string? best = null;
                if (returning && pool.PinnedPlaced && pool.Pinned is { } pinned)
                {
                    var pinnedResult = await api.MeasureDetailedAsync(pinned, _watchUrl, CheckTimeout, stop);
                    if (pinnedResult.IsApiUnavailable || run != _run || stop.IsCancellationRequested)
                        return;

                    Record(pinned, pinnedResult.Delay);
                    if (pinnedResult.IsOk)
                        best = pinned;
                }

                if (best is null)
                {
                    var pick = await PickOneByOneAsync(api, stop, except, group: pool.Latency);
                    if (pick.Aborted || run != _run || stop.IsCancellationRequested)
                        return;

                    best = pick.Tag;
                }

                if (run != _run || stop.IsCancellationRequested)
                    return;

                if (best is not null)
                {
                    if (!await SelectMirroredAsync(api, pool.Selector, best, stop))
                        return;

                    bool wasSilent = pool.Fallen || pool.SilenceNoted;
                    pool.Fallen = false;
                    pool.SilenceNoted = false;
                    pool.Watch.Forget();

                    Note(wasSilent
                        ? $"пул «{pool.Pool.Name}» ожил — его маршруты снова идут через «{best}»."
                        : $"пул «{pool.Pool.Name}»: выход «{silent}» не ответил дважды подряд — поставлен «{best}», первый ответивший.");
                    return;
                }

                if (returning || pool.SilenceNoted)
                    return;

                if (_deadPoolToDefault)
                {
                    if (!await SelectMirroredAsync(api, pool.Selector, SelectorGroup, stop))
                        return;

                    pool.SilenceNoted = true;
                    pool.Fallen = true;
                    Note($"пул «{pool.Pool.Name}»: ни один сервер не ответил — его маршруты уведены в пул "
                        + "по умолчанию. Вернём, как только пул ответит.");
                }
                else
                {
                    pool.SilenceNoted = true;
                    Note($"пул «{pool.Pool.Name}»: ни один сервер не ответил — ждём, как велит настройка; "
                        + "его маршруты пока не открываются.");
                }
            }
            catch (Exception)
            {
                // Не вышло сейчас — выйдет на следующей проверке.
            }
            finally
            {
                if (run == _run)
                    Interlocked.Exchange(ref pool.Picking, 0);
            }
        }, CancellationToken.None);
    }

    private readonly object _trafficHttpLock = new();
    private HttpClient? _trafficHttp;
    private (int Port, string? User, string? Password) _trafficHttpKey;

    private void ResetTrafficHttp()
    {
        // Не вызываем Dispose() у старого клиента прямо при ротации: параллельный запрос
        // CheckTrafficAsync может ещё держать его в работе и упасть с ObjectDisposedException.
        // Простаивающие сокеты старого handler закроются по PooledConnectionLifetime/GC;
        // текущий клиент гарантированно освобождается в SingBoxService.Dispose().
        lock (_trafficHttpLock)
            _trafficHttp = null;
    }

    private HttpClient TrafficHttp(int proxyPort, EngineKeys? keys)
    {
        var key = (proxyPort, keys?.User, keys?.Password);

        lock (_trafficHttpLock)
        {
            if (_trafficHttp is not null && _trafficHttpKey == key)
                return _trafficHttp;

            // Пересоздаём клиент только при смене порта/учётки (перезапуск sing-box):
            // прежний клиент на каждой 5-секундной проверке плодил тысячи сокетов в сутки.
            var handler = new SocketsHttpHandler
            {
                // SOCKS5: учётку по HTTP .NET 8 шлёт повтором после 407,
                // и sing-box это соединение рвёт (см. EngineKeys.Proxy).
                Proxy = EngineKeys.Loopback(proxyPort, keys),
                UseProxy = true,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };

            _trafficHttp = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _trafficHttpKey = key;

            return _trafficHttp;
        }
    }

    /// <summary>Общий бюджет одной проверки прохода трафика через <c>health-in</c>.</summary>
    private static readonly TimeSpan TrafficCheckBudget = TimeSpan.FromSeconds(10);

    /// <summary>Потолок ожидания одного адреса проверки прохода трафика.</summary>
    private static readonly TimeSpan TrafficProbeTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Адреса для проверки прохода трафика через <c>health-in</c>, по порядку.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Первым идёт тот же <paramref name="watchUrl"/>, которым <see cref="ExitsAliveAsync"/>
    /// проверяет возврат из обхода (по умолчанию <see cref="Ping.Cloudflare"/>), за ним —
    /// запасные лёгкие адреса (<see cref="Ping.Google"/>, <c>msftconnecttest.com</c>).
    /// </para>
    /// <para>
    /// До 02.12 здесь был зашит один <c>https://api.ipify.org</c>, тогда как возврат из
    /// обхода мерил <c>cp.cloudflare.com/generate_204</c>. На серверах, где службы
    /// определения IP не отвечают при живом VPN (замер 02.12: <c>generate_204</c> 492–707 мс,
    /// <c>example.com</c> и <c>discord.com</c> — 200, а <c>api.ipify.org</c> — обрыв TLS / 503),
    /// надзор каждые 30 с переводил <c>auto</c> в <c>direct</c> и возвращал обратно (651 увод
    /// за сутки).
    /// </para>
    /// </remarks>
    public static IReadOnlyList<string> TrafficProbeUrls(string? watchUrl)
    {
        var urls = new List<string>(4);

        static void AddUnique(List<string> list, string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;

            var trimmed = candidate.Trim();
            if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                list.Add(trimmed);
        }

        AddUnique(urls, watchUrl);
        AddUnique(urls, Ping.Cloudflare);
        AddUnique(urls, Ping.Google);
        AddUnique(urls, Ping.Microsoft);

        return urls;
    }

    /// <summary>Годится ли HTTP-ответ адреса проверки прохода трафика.</summary>
    /// <remarks>
    /// Для адресов <c>/generate_204</c> ждём ровно <c>204 No Content</c>: заглушка провайдера
    /// или страница ошибки с кодом <c>200</c> не должна сходить за живой туннель.
    /// </remarks>
    public static bool TrafficProbeAccepted(string url, System.Net.HttpStatusCode status) =>
        url.EndsWith("/generate_204", StringComparison.OrdinalIgnoreCase)
            ? status == System.Net.HttpStatusCode.NoContent
            : (int)status is >= 200 and <= 299;

    private async Task<bool> CheckTrafficAsync(int proxyPort, CancellationToken cancellationToken)
    {
        try
        {
            // С 27.09 вход проверки под паролем (EngineKeys) — без учётки
            // он отвечает 407, и сторож объявил бы туннель мёртвым.
            var keys = EngineKeys.Current(_configPath);
            var http = TrafficHttp(proxyPort, keys);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TrafficCheckBudget);

            foreach (var url in TrafficProbeUrls(_watchUrl))
            {
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                    attempt.CancelAfter(TrafficProbeTimeout);

                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    // Запрещаем переиспользование keep-alive сокета: после смены выхода
                    // или выхода из обхода (direct → VPN) старый сокет продолжал бы идти
                    // старым маршрутом и выдавать ложный «живой» ответ.
                    request.Headers.ConnectionClose = true;

                    using var response = await http.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        attempt.Token).ConfigureAwait(false);

                    if (TrafficProbeAccepted(url, response.StatusCode))
                        return true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || budget.IsCancellationRequested)
                {
                    return false;
                }
                catch (Exception)
                {
                    // Один адрес не ответил — пробуем запасной; отказ одного сайта не равен мёртвому VPN.
                }
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>
/// Десинк winws2.
/// </summary>
/// <remarks>
/// <para>
/// Функциональной проверки нет: winws2 не слушает портов и не имеет API —
/// он висит на фильтре WinDivert. Единственный доступный признак — живость
/// процесса, что и отражено возвратом <c>true</c>.
/// </para>
/// </remarks>
public sealed class WinwsService : SupervisedService
{
    private readonly string _executablePath;
    private readonly IReadOnlyList<string> _arguments;
    private readonly string _workingDirectory;

    /// <summary>
    /// Порог длины командной строки <c>winws2.exe</c>, выше которого аргументы передаются
    /// через файл ответов <c>@file</c>, чтобы не упереться в предел <c>CreateProcessW</c>
    /// (32 767 символов — например, при выключенной оптимизации на пресетах V13/V14).
    /// </summary>
    public const int ResponseFileThreshold = 31_000;

    /// <summary>Явный путь файла ответов <c>@file</c> (для тестов); по умолчанию — рядом с логом в <c>runtime\</c>.</summary>
    internal string? ResponseFilePath { get; init; }

    /// <summary>Дополнительные переменные окружения процесса (<c>WN_WINDOW</c>, <c>WN_DIRECT</c> для оркестратора).</summary>
    public IReadOnlyDictionary<string, string>? EnvironmentVariables { get; init; }

    /// <summary>
    /// Сначала посылать нативное Windows-событие <c>Global\winws2_sig_&lt;pid&gt;_term</c>
    /// (для штатного сброса SQLite WAL оркестратора перед выходом), затем откатываться на Ctrl+C.
    /// </summary>
    public bool UseNativeTermSignal { get; init; }

    /// <summary>Переопределение выгрузки драйвера WinDivert для тестов.</summary>
    internal Func<CancellationToken, Task<Zapret.WinDivertDriver.UnloadResult>> UnloadDriverAsync { get; init; } =
        Zapret.WinDivertDriver.TryUnloadDetailedAsync;

    /// <summary>Переопределение проверки Riot Vanguard для тестов.</summary>
    internal Func<Core.Diagnostics.VanguardState> DetectVanguard { get; init; } =
        Core.Diagnostics.VanguardScan.Detect;

    /// <summary>Переопределение поиска чужих обходов на WinDivert для тестов.</summary>
    internal Func<IReadOnlyList<Core.Diagnostics.OtherBypass>> DetectNearby { get; init; } =
        Nearby;

    /// <summary>Переопределение проверки драйверов WinDivert в состоянии STOP_PENDING для тестов.</summary>
    internal Func<IReadOnlyList<string>> DetectStoppingDrivers { get; init; } =
        Zapret.WinDivertDriver.FindStoppingDrivers;

    /// <summary>Пауза после выгрузки драйвера, чтобы BFE/WFP освободил callout.</summary>
    internal TimeSpan UnloadSettleDelay { get; init; } = TimeSpan.FromMilliseconds(800);

    /// <summary>
    /// В этом сеансе надзора драйвер Monkey уже выгружался из-за <c>0x8032000A/09</c>:
    /// если повторный запуск winws2 всё равно вернул <c>0x8032000A</c>, залипла сама
    /// подсистема WFP/BFE в Windows (отчёты NZ-828EA1, NZ-928E9F 12.12) — дальнейшие
    /// выгрузки и рестарты бесполезны.
    /// </summary>
    private bool _afterDriverReset;

    /// <summary>
    /// Чужие драйверы перехвата WinDivert, обнаруженные загруженными в ядре при отказе
    /// <c>0x8032000A/09</c> (отчёт NZ-41D7F9, 18.12): повторные запуски бессмысленны, пока
    /// чужой драйвер держит те же объекты WFP.
    /// </summary>
    private IReadOnlyList<string>? _runningForeignDrivers;

    public WinwsService(string executablePath, IReadOnlyList<string> arguments, string workingDirectory)
    {
        _executablePath = executablePath;
        _arguments = arguments;
        _workingDirectory = workingDirectory;
    }

    public override string Name => "winws2";

    /// <summary>
    /// Строка запуска выводит порты пробы из перехвата — у сборки до 27.10
    /// и у пресета со своим <c>--wf-raw-filter</c> файлом не выводит.
    /// </summary>
    public override bool KeepsProbesOut => Zapret.TunnelCapture.KeepsProbesOut(_arguments);

    public override IReadOnlyList<string> EngineProcessNames => ["winws2", "winws"];

    public override string? ValidatePrerequisites() =>
        File.Exists(_executablePath) ? null : $"движок не найден: {_executablePath}";

    internal ProcessStartInfo BuildStartInfoForTest() => BuildStartInfo();

    /// <summary>
    /// Сериализует аргументы в формат файла ответов <c>@file</c> для <c>winws2.exe</c>:
    /// парсер <c>winws2</c> делит токены по пробелам и поддерживает двойные кавычки
    /// с экранированием <c>\\</c> и <c>\"</c>.
    /// </summary>
    internal static string FormatResponseFile(IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder(arguments.Count * 32);

        for (int i = 0; i < arguments.Count; i++)
        {
            var arg = arguments[i];
            if (NeedsResponseQuoting(arg))
            {
                sb.Append('"');
                for (int j = 0; j < arg.Length; j++)
                {
                    char c = arg[j];
                    if (c is '\\' or '"')
                        sb.Append('\\');
                    sb.Append(c);
                }

                sb.Append('"');
            }
            else
            {
                sb.Append(arg);
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static bool NeedsResponseQuoting(string arg)
    {
        if (arg.Length == 0)
            return true;

        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (char.IsWhiteSpace(c) || c is '"' or '\'' or '\\' or '#')
                return true;
        }

        return false;
    }

    private string ResolveResponseFilePath()
    {
        if (!string.IsNullOrWhiteSpace(ResponseFilePath))
            return Path.GetFullPath(ResponseFilePath);

        if (!string.IsNullOrWhiteSpace(OutputLogPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(OutputLogPath));
            if (!string.IsNullOrEmpty(dir))
                return Path.Combine(dir, "winws2-launch.args");
        }

        return Path.GetFullPath(AppPaths.RuntimePath("winws2-launch.args"));
    }

    protected override ProcessStartInfo BuildStartInfo()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _executablePath,
            WorkingDirectory = _workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,

            // См. выше: без явной кодировки вывод разбирается кодовой страницей
            // консоли, и журнал получает перекодированную дважды кашу вместо
            // текста. Здесь это winws2, и его сообщения тоже читаются.
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        if (EnvironmentVariables is { Count: > 0 })
        {
            foreach (var (key, value) in EnvironmentVariables)
                startInfo.Environment[key] = value;
        }

        bool alreadyResponseFile = _arguments.Count == 1
            && (_arguments[0].StartsWith('@') || _arguments[0].StartsWith('$'));

        if (!alreadyResponseFile && Zapret.WinwsOptimizer.EstimateCommandLineLength(_arguments) > ResponseFileThreshold)
        {
            // Превышен безопасный порог CreateProcessW (32 767 символов): передаём аргументы
            // через @<файл> — winws2 требует, чтобы @file был единственным аргументом.
            var responsePath = ResolveResponseFilePath();
            Core.AtomicFile.WriteAllText(responsePath, FormatResponseFile(_arguments));
            startInfo.ArgumentList.Add("@" + responsePath);
            return startInfo;
        }

        foreach (var argument in _arguments)
            startInfo.ArgumentList.Add(argument);

        return startInfo;
    }

    /// <summary>
    /// Перехват уже идёт: winws2 сказал «capture is started».
    /// </summary>
    /// <remarks>
    /// <para>
    /// Готовность winws2 — не живой процесс, а начатый перехват: прежде чем
    /// снимать пакеты, он читает списки (в V10 — 117 тысяч имён), и это
    /// секунды. Надзор поднимал sing-box первым, и всё, что туннель открывал
    /// в эти секунды, шло мимо десинка. У WARP это первое соединение с узлом:
    /// без десинка оно замерзает (замер 01.10), и на каждом запуске WARP
    /// около полуминуты молчал — до обрыва на 19-й секунде и нового
    /// соединения, уже под десинком. Отдельный WARP, поднятый при работающем
    /// десинке, ответил с первых пяти секунд.
    /// </para>
    /// <para>
    /// Строки может не оказаться в другой сборке winws2 — тогда готовым
    /// считается живой процесс через <see cref="CaptureGrace"/>: лучше поздно,
    /// чем никогда.
    /// </para>
    /// </remarks>
    private volatile bool _capturing;

    /// <summary>Сколько ждать строки о перехвате, прежде чем поверить живому процессу.</summary>
    public static readonly TimeSpan CaptureGrace = TimeSpan.FromSeconds(10);

    /// <summary>Строка winws2 о начатом перехвате.</summary>
    public const string CaptureStarted = "capture is started";

    protected override void Observe(string line)
    {
        if (line.Contains(CaptureStarted, StringComparison.OrdinalIgnoreCase))
        {
            _capturing = true;
            SignalReady();
        }
    }

    protected override void ForgetRunState() => _capturing = false;

    protected override bool UsesGentleStop => true;

    protected override bool LogGentleStopSuccess => true;

    /// <summary>
    /// Мягкая остановка до жёсткого Kill (issue #105, 09.12):
    /// в режиме оркестратора сначала сигнализируем нативное событие <c>Global\winws2_sig_&lt;pid&gt;_term</c>,
    /// чтобы <c>winws2</c> успел сбросить SQLite WAL и записать итог в таблицу <c>run</c>,
    /// затем при необходимости откатываемся на Ctrl+C и Kill.
    /// </summary>
    protected override async Task<bool> StopGentlyAsync(Process process, CancellationToken cancellationToken) =>
        (await StopGentlyDetailedAsync(process, cancellationToken).ConfigureAwait(false)).Stopped;

    protected override async Task<ConsoleInterrupt.StopResult> StopGentlyDetailedAsync(Process process, CancellationToken cancellationToken)
    {
        if (UseNativeTermSignal && OperatingSystem.IsWindows())
        {
            var native = await TryStopViaNativeEventAsync(process, TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false);
            if (native is { Stopped: true })
                return native;
        }

        return await ConsoleInterrupt.StopDetailedAsync(process, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ConsoleInterrupt.StopResult?> TryStopViaNativeEventAsync(
        Process process,
        TimeSpan wait,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            var eventName = $@"Global\winws2_sig_{process.Id}_term";
            if (!EventWaitHandle.TryOpenExisting(eventName, out var termEvent))
                return null;

            var sw = Stopwatch.StartNew();
            using (termEvent)
                termEvent.Set();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(wait);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                return new ConsoleInterrupt.StopResult(true, null, (int)sw.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new ConsoleInterrupt.StopResult(false, $"событие {eventName} не завершило процесс за {(int)wait.TotalMilliseconds} мс", (int)sw.ElapsedMilliseconds);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Стоит ли пробовать сброс драйвера WinDivert после отказа старта.</summary>
    public static bool ShouldAttemptDriverReset(int? exitCode, int repairs) =>
        repairs == 0
        && exitCode is Zapret.WinDivertDriver.FilterInUse or Zapret.WinDivertDriver.FilterAlreadyExists;

    protected override Task OnReadyAsync(CancellationToken cancellationToken)
    {
        _afterDriverReset = false;
        _runningForeignDrivers = null;
        return base.OnReadyAsync(cancellationToken);
    }

    /// <summary>
    /// При отказе с FWP_E_IN_USE / FWP_E_ALREADY_EXISTS (issue #105, 09.12)
    /// один раз пробует выгрузить наш зависший драйвер Monkey (не трогая чужие)
    /// и повторить запуск winws2 с чистой сессией WFP.
    /// </summary>
    protected override async Task<bool> RepairAfterFailedStartAsync(
        string? fatal, int repairs, CancellationToken cancellationToken)
    {
        if (_afterDriverReset || _runningForeignDrivers is { Count: > 0 } || !ShouldAttemptDriverReset(LastExitCode, repairs))
            return false;

        Note("фильтр WFP занят (0x8032000A/09) — пробую выгрузить драйвер WinDivert и повторить запуск");

        Zapret.WinDivertDriver.UnloadResult result;
        try
        {
            result = await UnloadDriverAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Note($"выгрузка драйвера не удалась: {ex.GetBaseException().Message}");
            return false;
        }

        Note(result.Message);

        if (result.RunningForeignDrivers is { Count: > 0 })
        {
            _runningForeignDrivers = result.RunningForeignDrivers;
            if (LastExitCode is { } code)
                RefreshExitDiagnosis(code, fatal);
            return false;
        }

        if (!result.Unloaded && !result.AlreadyStopped)
            return false;

        // Пометку «драйвер выгружали» ставим только после реальной остановки Monkey:
        // если служба уже успела выгрузиться сама (1060/1062, отчёт NZ-5CC0D7 14.12),
        // даём подсистеме WFP чуть больше времени освободить прежний объект и один раз
        // повторяем старт, не объявляя WFP залипшим навсегда на случай более долгой очистки.
        if (result.Unloaded)
            _afterDriverReset = true;
        else
            Note("драйвер уже выгружен — жду освобождения WFP и повторяю запуск");

        var settle = result.Unloaded ? UnloadSettleDelay : UnloadSettleDelay * 2;
        if (settle > TimeSpan.Zero)
            await Task.Delay(settle, cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// Строка winws2 о том, почему перехват не начался: «windivert: error opening filter: …».
    /// </summary>
    /// <remarks>
    /// FATAL winws2 не пишет, и до 22.10 причина его отказа в состояние
    /// не попадала: окно, журнал и отчёт говорили «процесс завершился
    /// с кодом 433», а строка о WinDivert оставалась в одном winws2.log
    /// (обсуждение №33).
    /// </remarks>
    public static bool IsFailure(string line) =>
        line.StartsWith("windivert:", StringComparison.OrdinalIgnoreCase)
        && line.Contains("error", StringComparison.OrdinalIgnoreCase);

    protected override bool IsFailureLine(string line) =>
        base.IsFailureLine(line) || IsFailure(line) || EngineErrors.IsWinwsConfigFailure(line);

    protected override EngineErrorMatch? DiagnoseExit(int exitCode, string? fatal)
    {
        bool fromDriver = NetZapret.Zapret.WinDivertDriver.IsDriverFailureLine(fatal);
        // При FWP_E_IN_USE / FWP_E_ALREADY_EXISTS чужой обход (например, служба «zapret» с winws.exe —
        // отчёт NZ-74D054, 17.12) может удерживать объекты WFP; передаём его в диагноз так же, как при коде 433.
        var nearby = exitCode is NetZapret.Zapret.WinDivertDriver.NoSuchDevice
            or NetZapret.Zapret.WinDivertDriver.FilterInUse
            or NetZapret.Zapret.WinDivertDriver.FilterAlreadyExists
            ? DetectNearby()
            : null;
        bool driverPresent = exitCode == NetZapret.Zapret.WinDivertDriver.FileNotFound && fromDriver && DriverFilePresent();
        var vanguard = (driverPresent
            || exitCode is NetZapret.Zapret.WinDivertDriver.PriorUnloadFailed
                or NetZapret.Zapret.WinDivertDriver.ServiceMarkedForDelete
                or NetZapret.Zapret.WinDivertDriver.FilterInUse
                or NetZapret.Zapret.WinDivertDriver.FilterAlreadyExists)
            ? DetectVanguard()
            : null;

        var stoppingDrivers = exitCode == NetZapret.Zapret.WinDivertDriver.NoSuchDevice
            ? SafeDetectStoppingDrivers()
            : null;

        return EngineErrors.DiagnoseWinws(exitCode, fatal, nearby, driverPresent, vanguard, fromDriver, _afterDriverReset, _runningForeignDrivers, stoppingDrivers);
    }

    private IReadOnlyList<string> SafeDetectStoppingDrivers()
    {
        try
        {
            return DetectStoppingDrivers() ?? [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    protected override string? Advice(int exitCode, string? fatal) =>
        DiagnoseExit(exitCode, fatal)?.Advice;

    protected override bool IsPermanentStartFailure(int exitCode, string? fatal) =>
        DiagnoseExit(exitCode, fatal)?.Permanent == true;

    private bool DriverFilePresent()
    {
        try
        {
            var dir = Path.GetDirectoryName(_executablePath) ?? _workingDirectory;
            return File.Exists(Path.Combine(dir, "Monkey64.sys"));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Чужие обходы рядом — только при отказе WinDivert: перебор процессов
    /// и служб стоит миллисекунды, а нужен лишь здесь.
    /// </summary>
    /// <remarks>
    /// Свой winws2 к этому мгновению уже вышел, так что номера своих процессов
    /// не нужны: живой winws2 рядом — чужой или брошенный прежним запуском,
    /// и драйвер держит он.
    /// </remarks>
    private static IReadOnlyList<Core.Diagnostics.OtherBypass> Nearby()
    {
        try
        {
            return Core.Diagnostics.OtherBypassScan.Find(new HashSet<int>());
        }
        catch (Exception)
        {
            return [];
        }
    }

    public override Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Ready(IsProcessAlive, _capturing, ElapsedSinceStart)
            ? ServiceCheck.Healthy
            : ServiceCheck.Broken);

    /// <summary>Готов ли winws2: жив и перехват начат — либо жив дольше срока (по монотонным часам).</summary>
    public static bool Ready(bool alive, bool capturing, TimeSpan? elapsed) =>
        alive && (capturing || elapsed is null || elapsed >= CaptureGrace);

    /// <summary>Готов ли winws2: жив и перехват начат — либо жив дольше срока.</summary>
    public static bool Ready(bool alive, bool capturing, DateTimeOffset? started, DateTimeOffset now) =>
        alive && (capturing || started is null || now - started >= CaptureGrace);
}

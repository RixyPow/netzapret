using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using NetZapret.Core;

namespace NetZapret.Supervisor;

public sealed class SupervisorOptions
{
    /// <summary>Как часто опрашивать службы.</summary>
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Сколько ждать готовности при запуске и перезапуске.</summary>
    public TimeSpan ReadinessTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Сколько раз подряд перезапускать упавшую службу, прежде чем сдаться.
    /// </summary>
    /// <remarks>
    /// Ограничение обязательно: без него неверный конфиг превращается
    /// в бесконечный цикл запусков, который выглядит как работающая система.
    /// </remarks>
    public int MaxRestarts { get; init; } = 5;

    /// <summary>Задержка перед первым перезапуском; дальше удваивается.</summary>
    public TimeSpan RestartBackoff { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan MaxRestartBackoff { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Сколько служба должна проработать в состоянии <see cref="ServiceHealth.Healthy"/> без перебоев,
    /// чтобы обнулить счётчик перезапусков (<see cref="SupervisedService.RestartCount"/>).
    /// </summary>
    /// <remarks>
    /// Без сброса редкие одиночные падения раз в сутки (отчёт NZ-DD8569, 12.12: два сбоя winws2
    /// с интервалом 26 часов) накапливали RestartCount до ложного «постоянно падает» и в итоге
    /// доводили исправную службу до <see cref="ServiceHealth.Faulted"/>. <see cref="TimeSpan.Zero"/> — не сбрасывать.
    /// </remarks>
    public TimeSpan RestartResetWindow { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Сколько подряд неудачных функциональных проверок терпеть, прежде чем
    /// считать службу мёртвой и перезапускать.
    /// </summary>
    /// <remarks>
    /// Не единица: разовый промах бывает от сетевой икоты, и перезапуск
    /// прокси из-за неё сделает хуже, чем просто подождать.
    /// </remarks>
    public int DegradedChecksBeforeRestart { get; init; } = 3;

    public string StatePath { get; init; } = SupervisorState.DefaultPath;

    /// <summary>Путь к файлу журнала событий; <c>null</c> — запись в файл отключена (пишет внешний писатель, напр. <see cref="SharedLogWriter"/>).</summary>
    public string? LogPath { get; init; } = AppPaths.RuntimePath("supervisor.log");

    /// <summary>Пауза после пробуждения системы, чтобы Wi-Fi и сетевые интерфейсы успели подняться.</summary>
    public TimeSpan ResumeSettleDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Запасной порог скачка системных часов за один тик для распознавания выхода из сна,
    /// если ОС не доставила событие питания.
    /// </summary>
    public TimeSpan SleepJumpThreshold { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Окно склейки подряд идущих событий пробуждения (<c>PBT_APMRESUMEAUTOMATIC</c> + <c>PBT_APMRESUMESUSPEND</c>).</summary>
    public TimeSpan ResumeCoalesceWindow { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Регистрировать ли нативный колбэк питания Windows (<c>false</c> в изолированных тестах).</summary>
    internal bool RegisterPowerNotifications { get; init; } = true;

    /// <summary>Фиксировать ли в <c>supervisor.log</c> обрывы/смены физического сетевого адаптера.</summary>
    internal bool LogNetworkChanges { get; init; } = true;

    /// <summary>Минимальная пауза между записями смены сети в <c>supervisor.log</c>.</summary>
    internal TimeSpan NetworkChangeDebounce { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Источник состояния основного физического адаптера (переопределяется в тестах).</summary>
    internal Func<PhysicalNetwork.PrimaryNetworkState?> ReadPrimaryNetwork { get; init; } = PhysicalNetwork.PrimaryState;

    /// <summary>Источник времени UTC (переопределяется в тестах скачка часов).</summary>
    internal Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;

    /// <summary>Источник ожидания (переопределяется в тестах).</summary>
    internal Func<TimeSpan, CancellationToken, Task>? DelayAsync { get; init; }
}

/// <summary>
/// Следит за службами: запускает, проверяет живость, перезапускает упавшие.
/// </summary>
/// <remarks>
/// Работает в переднем плане — <see cref="RunAsync"/> блокируется до отмены.
/// Отдельного демона нет намеренно: служба Windows потребовала бы прав
/// администратора, а фоновый процесс без консоли невозможно остановить
/// по Ctrl+C. Взаимодействие между запусками программы идёт через файл
/// состояния.
/// </remarks>
public sealed class ProcessSupervisor : IDisposable
{
    private readonly IReadOnlyList<SupervisedService> _services;
    private readonly SupervisorOptions _options;
    private readonly Dictionary<string, int> _degradedStreak = new();
    private readonly Dictionary<string, ServiceHealth> _health = new();

    /// <summary>С какого момента держится нынешнее состояние службы.</summary>
    private readonly Dictionary<string, DateTimeOffset> _since = new();

    /// <summary>С какого момента UTC служба непрерывно здорова (для сброса счётчика перезапусков).</summary>
    private readonly Dictionary<string, DateTimeOffset> _healthySinceUtc = new();

    /// <summary>Когда можно запускать службу после паузы перезапуска (не блокирует проверку остальных служб).</summary>
    private readonly Dictionary<string, long> _nextRestartAt = new();

    private SupervisorState? _lastSavedState;
    private readonly RollingLog? _log;
    private int _logDisposed;
    private PowerResumeWatcher? _activePower;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _logDisposed, 1) == 0)
            _log?.Dispose();
    }

    /// <summary>Подаёт событие питания Windows в работающий цикл надзора (для тестов).</summary>
    internal void SimulatePowerEvent(uint eventType) =>
        Volatile.Read(ref _activePower)?.NotifyPowerEvent(eventType);

    /// <summary>
    /// Когда поднят надзор — один раз, при создании.
    /// </summary>
    /// <remarks>
    /// Прежде <see cref="BuildState"/> ставил в StartedAt «сейчас» при каждой
    /// записи состояния, и время начала было временем последней записи.
    /// Окно показывало «Запущено только что» и «Работает · 0 мин» при движках,
    /// поднятых часами раньше (владелец, 30.09). Хуже того, замена умерших
    /// пинов (MainWindow.RefreshPinsLoopAsync) ждёт минуту после начала
    /// запуска, а состояние пишется каждые пять секунд — минута не проходила
    /// никогда, и «раз после запуска движков» не случалось ни разу: пины
    /// менялись только при открытии окна и раз в сутки. Журнал 29.09 с этим
    /// сходится — записи замены стоят в моменты перезапуска окна.
    /// </remarks>
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;

    public ProcessSupervisor(IReadOnlyList<SupervisedService> services, SupervisorOptions? options = null)
    {
        _services = services;
        _options = options ?? new SupervisorOptions();
        _log = string.IsNullOrWhiteSpace(_options.LogPath) ? null : new RollingLog(_options.LogPath);

        foreach (var service in services)
        {
            _degradedStreak[service.Name] = 0;
            SetHealth(service, ServiceHealth.Stopped);
        }
    }

    /// <summary>Вызывается при изменении состояния — для вывода в консоль.</summary>
    public Action<string>? OnEvent { get; set; }

    /// <summary>Вызывается при смене здоровья службы.</summary>
    public Action<SupervisedService, ServiceHealth>? OnHealthChanged { get; set; }

    /// <summary>
    /// Находит движки, оставшиеся от прошлых запусков.
    /// </summary>
    /// <remarks>
    /// Осиротевший движок ломает запуск молча и неочевидно: старый sing-box
    /// держит TUN-адаптер, и новый падает с «Cannot create a file when that
    /// file already exists», а старый winws2 удерживает WinDivert. Наблюдалось
    /// вживую после закрытия окна супервизора крестиком.
    /// </remarks>
    public static IReadOnlyList<Process> FindOrphans(IReadOnlyList<SupervisedService> services)
    {
        var names = services.SelectMany(s => s.EngineProcessNames).Distinct(StringComparer.OrdinalIgnoreCase);
        var found = new List<Process>();

        var installRoot = Directory.GetCurrentDirectory();

        foreach (var name in names)
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(name))
                {
                    if (SupervisedService.IsLinuxZombie(proc.Id))
                    {
                        proc.Dispose();
                        continue;
                    }

                    if (!ShouldTreatAsOrphan(
                            name,
                            proc.Id,
                            ProcessSnapshot.TryGetExecutablePath(proc.Id),
                            ProcessSnapshot.TryGetCommandLine(proc.Id),
                            installRoot,
                            NetZapret.Core.Diagnostics.EphemeralProcesses.IsRegistered))
                    {
                        proc.Dispose();
                        continue;
                    }

                    found.Add(proc);
                }
            }
            catch (Exception)
            {
                // Перечисление процессов может отказать; это не повод падать.
            }
        }

        return found;
    }

    /// <summary>
    /// Решает, нужно ли считать найденный процесс осиротевшим движком NetZapret и снять его
    /// перед стартом надзора: чужие установки вне папки программы и живые временные пробные
    /// <c>sing-box</c> (<see cref="NetZapret.Core.Diagnostics.EphemeralProcesses"/> или конфиг
    /// в <c>runtime/probe/</c> / <c>runtime/reach/</c>) не трогаем (отчёт NZ-341F9D).
    /// </summary>
    internal static bool ShouldTreatAsOrphan(
        string processName,
        int processId,
        string? executablePath,
        string? commandLine,
        string installRoot,
        Func<int, bool> isEphemeral)
    {
        if (isEphemeral(processId))
            return false;

        if (Doctor.IsForeignEngineProcess(processName, executablePath, installRoot))
            return false;

        if (Doctor.IsEphemeralProbeProcess(processName, commandLine, installRoot))
            return false;

        return true;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // Подавляем модальные окна Windows («Unknown Hard Error» / WER) для себя и дочерних
        // движков (маска SetErrorMode наследуется): при нативном сбое winws2.exe сразу отдаст
        // NTSTATUS-код надзору и поднимется обратно, вместо того чтобы висеть за окном с кнопкой «ОК».
        SuppressCrashDialogs();

        Log($"супервизор запущен, PID {Environment.ProcessId}");

        using var job = new ProcessJob();

        if (!job.IsAvailable)
            Log("объект задания недоступен: движки могут пережить супервизор при аварийном завершении");

        using var wakeSignal = new ResumeSignal();
        using var power = new PowerResumeWatcher(wakeSignal.Signal, _options.RegisterPowerNotifications);
        Volatile.Write(ref _activePower, power);

        long networkEventGen = 0;
        NetworkAddressChangedEventHandler? onAddrChanged = null;
        NetworkAvailabilityChangedEventHandler? onAvailChanged = null;
        if (_options.LogNetworkChanges)
        {
            onAddrChanged = (_, _) => Interlocked.Increment(ref networkEventGen);
            onAvailChanged = (_, _) => Interlocked.Increment(ref networkEventGen);
            try
            {
                NetworkChange.NetworkAddressChanged += onAddrChanged;
                NetworkChange.NetworkAvailabilityChanged += onAvailChanged;
            }
            catch (Exception)
            {
                onAddrChanged = null;
                onAvailChanged = null;
            }
        }

        foreach (var service in _services)
        {
            service.Job = job;
            service.IsSystemSuspended = () => power.IsSuspended;
            service.OnProcessStarted = SaveState;
        }

        try
        {
            // Подъём — внутри try: остановку могут попросить и посреди него
            // (SupervisorStop), и поднятое к тому мигу гасится тем же порядком.
            // Сохраняем состояние после каждой службы: пока dnscrypt/sing-box поднимаются
            // 10–30 секунд, уже поднятый winws2 обязан быть в supervisor.state.json (NZ-288988, 13.12).
            foreach (var service in _services)
            {
                await StartServiceAsync(service, cancellationToken);
                SaveState();
            }

            long handledResumeGen = power.ResumeGeneration;
            long handledSuspendGen = power.SuspendGeneration;
            bool suspendLogged = false;
            DateTimeOffset? lastResumeHandledUtc = null;

            // Опорное состояние физического адаптера снимаем ПОСЛЕ старта служб,
            // чтобы подъём нашего TUN (netzapret0) не создавал ложной записи о смене сети.
            long handledNetGen = Volatile.Read(ref networkEventGen);
            PhysicalNetwork.PrimaryNetworkState? lastNetwork = _options.LogNetworkChanges
                ? SafeReadPrimaryNetwork()
                : null;
            PhysicalNetwork.PrimaryNetworkState? lastObservedNetwork = lastNetwork;
            DateTimeOffset lastNetworkLogUtc = DateTimeOffset.MinValue;

            while (!cancellationToken.IsCancellationRequested)
            {
                var delay = NextTickDelay();
                var beforeUtc = _options.UtcNow();
                await wakeSignal.DelayAsync(delay, _options.DelayAsync, cancellationToken);

                long currentSuspendGen = power.SuspendGeneration;
                if (currentSuspendGen != handledSuspendGen)
                {
                    handledSuspendGen = currentSuspendGen;
                    lastResumeHandledUtc = null;
                }

                long currentResumeGen = power.ResumeGeneration;
                bool powerResumed = currentResumeGen != handledResumeGen;
                var nowUtc = _options.UtcNow();
                var elapsed = nowUtc - beforeUtc;
                bool wallJump = delay > TimeSpan.Zero
                    && elapsed >= delay + _options.SleepJumpThreshold;

                if (powerResumed || wallJump)
                {
                    handledResumeGen = currentResumeGen;
                    if (wallJump)
                        power.ClearSuspended();

                    suspendLogged = false;

                    // Windows часто шлёт PBT_APMRESUMEAUTOMATIC и PBT_APMRESUMESUSPEND подряд
                    // с разницей в миллисекунды — не сбрасываем соединения дважды за одно пробуждение.
                    bool duplicate = lastResumeHandledUtc is { } last
                        && nowUtc - last < _options.ResumeCoalesceWindow;

                    if (!duplicate)
                    {
                        lastResumeHandledUtc = nowUtc;
                        var wallGap = wallJump ? elapsed - delay : (TimeSpan?)null;
                        bool completed = await HandleSystemResumeAsync(power, wallGap, cancellationToken);
                        if (completed)
                        {
                            handledResumeGen = power.ResumeGeneration;
                            handledSuspendGen = power.SuspendGeneration;
                            lastResumeHandledUtc = _options.UtcNow();
                            handledNetGen = Volatile.Read(ref networkEventGen);
                            if (_options.LogNetworkChanges && !cancellationToken.IsCancellationRequested)
                            {
                                lastNetwork = SafeReadPrimaryNetwork();
                                lastObservedNetwork = lastNetwork;
                            }
                        }
                        else
                        {
                            lastResumeHandledUtc = null;
                        }
                    }

                    continue;
                }

                if (power.IsSuspended)
                {
                    if (!suspendLogged)
                    {
                        suspendLogged = true;
                        Log("система перешла в спящий режим — проверки служб на паузе до пробуждения");
                    }

                    continue;
                }

                suspendLogged = false;

                if (_options.LogNetworkChanges)
                {
                    long currentNetGen = Volatile.Read(ref networkEventGen);
                    if (currentNetGen != handledNetGen)
                    {
                        handledNetGen = currentNetGen;
                        PhysicalNetwork.Invalidate();
                    }

                    var currentNetwork = SafeReadPrimaryNetwork();
                    bool returnedOrSwitched = currentNetwork is not null
                        && (lastObservedNetwork is null
                            || lastObservedNetwork.Index != currentNetwork.Index
                            || !string.Equals(lastObservedNetwork.Name, currentNetwork.Name, StringComparison.OrdinalIgnoreCase));
                    lastObservedNetwork = currentNetwork;

                    if (returnedOrSwitched)
                    {
                        foreach (var service in _services)
                        {
                            if (_health[service.Name] != ServiceHealth.Faulted && service.IsProcessAlive)
                                service.OnNetworkReturned();
                        }
                    }

                    if (FormatNetworkTransition(lastNetwork, currentNetwork) is { } netMsg)
                    {
                        if (lastNetworkLogUtc == DateTimeOffset.MinValue
                            || nowUtc - lastNetworkLogUtc >= _options.NetworkChangeDebounce)
                        {
                            Log(netMsg);
                            lastNetworkLogUtc = nowUtc;
                            lastNetwork = currentNetwork;
                        }
                    }
                }

                await CheckAllAsync(power, cancellationToken);
                SaveState();
            }
        }
        catch (OperationCanceledException)
        {
            // Штатная остановка.
        }
        finally
        {
            if (onAddrChanged is not null)
            {
                try { NetworkChange.NetworkAddressChanged -= onAddrChanged; } catch (Exception) { }
            }

            if (onAvailChanged is not null)
            {
                try { NetworkChange.NetworkAvailabilityChanged -= onAvailChanged; } catch (Exception) { }
            }

            Volatile.Write(ref _activePower, null);

            foreach (var service in _services)
            {
                service.IsSystemSuspended = null;
                service.OnProcessStarted = null;
            }

            try
            {
                Log("останавливаю службы");

                // Гасим в обратном порядке запуска: sing-box (поднятый после winws2 и dnscrypt)
                // получает штатную остановку первым и успевает сохранить FakeIP-кэш.
                for (int i = _services.Count - 1; i >= 0; i--)
                {
                    var service = _services[i];
                    try
                    {
                        await service.StopAsync(CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        Log($"{service.Name}: ошибка при остановке — {ex.GetBaseException().Message}");
                    }

                    try
                    {
                        service.Dispose();
                    }
                    catch (Exception)
                    {
                    }

                    SetHealth(service, ServiceHealth.Stopped);
                }

                SupervisorState.Clear(_options.StatePath);
                Log("супервизор остановлен");
            }
            finally
            {
                Dispose();
            }
        }
    }

    private TimeSpan NextTickDelay()
    {
        var delay = _options.CheckInterval;

        if (_nextRestartAt.Count == 0)
            return delay;

        long now = Stopwatch.GetTimestamp();

        foreach (var due in _nextRestartAt.Values)
        {
            var left = Stopwatch.GetElapsedTime(now, due);

            if (left <= TimeSpan.Zero)
                return TimeSpan.FromMilliseconds(20);

            if (left < delay)
                delay = left;
        }

        return delay;
    }

    /// <summary>
    /// Сколько повторов делать при постоянном отказе драйвера (например, Wintun Code 38
    /// или код 2 у winws2 при наличии <c>Monkey64.sys</c>): один повтор на случай гонки
    /// освобождения, дальше сдаваться сразу, а не крутить 5 попыток по 15–32 секунды (04.12).
    /// </summary>
    public const int PermanentFailureRetries = 1;

    private async Task StartServiceAsync(SupervisedService service, CancellationToken cancellationToken)
    {
        Log($"{service.Name}: запуск");

        bool ok = await service.StartAsync(service.ReadinessTimeout ?? _options.ReadinessTimeout, cancellationToken);

        if (ok)
        {
            _nextRestartAt.Remove(service.Name);
            SetHealth(service, ServiceHealth.Healthy);
            _degradedStreak[service.Name] = 0;
            Log($"{service.Name}: работает, PID {service.ProcessId}");
            return;
        }

        // Неудачный запуск обязан убрать за собой. Прежде не убирал: процесс
        // оставался жить, а супервизор считал его несостоявшимся и заводил
        // следующий. За несколько попыток набиралось несколько sing-box, и
        // однажды один из них успевал занять netzapret0 — дальше он работал
        // без присмотра, держа адаптер и порт API, а каждый новый падал
        // с «Cannot create a file when that file already exists».
        //
        // Со стороны это выглядело так: движок то поднимается на пару секунд,
        // то отваливается, и в окне «запущен, но не отвечает». Замер
        // 2026-09-09: супервизор считал своим PID 33384, а адаптер и порт
        // 9090 держал PID 35440, о котором он не знал.
        await service.StopAsync(CancellationToken.None);

        var codeTag = !string.IsNullOrWhiteSpace(service.LastErrorCode) ? $"[{service.LastErrorCode}] " : string.Empty;
        Log($"{service.Name}: не запустился — {codeTag}{service.LastError}");

        if (service.PermanentStartFailure && service.RestartCount >= PermanentFailureRetries)
        {
            _nextRestartAt.Remove(service.Name);
            SetHealth(service, ServiceHealth.Faulted);
            Log(PermanentFailureLogMessage(service));
            return;
        }

        SetHealth(service, ServiceHealth.Dead);
    }

    private PhysicalNetwork.PrimaryNetworkState? SafeReadPrimaryNetwork()
    {
        try
        {
            return _options.ReadPrimaryNetwork();
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static string? FormatNetworkTransition(
        PhysicalNetwork.PrimaryNetworkState? before,
        PhysicalNetwork.PrimaryNetworkState? after)
    {
        if (before == after)
            return null;

        if (before is not null && after is null)
            return $"сеть: пропал выход в сеть (был адаптер {before.Name})";

        if (before is null && after is not null)
            return $"сеть: выход в сеть появился (адаптер {after.Name})";

        if (before!.Index != after!.Index
            || !string.Equals(before.Name, after.Name, StringComparison.OrdinalIgnoreCase))
        {
            return $"сеть: сменился основной адаптер ({before.Name} → {after.Name})";
        }

        return $"сеть: сменились сетевые параметры на адаптере {after.Name}";
    }

    internal static string FormatResumeMessage(
        DateTimeOffset? suspendAtUtc,
        TimeSpan? wallGap,
        DateTimeOffset nowUtc)
    {
        if (suspendAtUtc is { } suspended)
        {
            var dur = nowUtc - suspended;
            if (dur < TimeSpan.Zero)
                dur = TimeSpan.Zero;

            return $"выход из спящего режима (сон с {suspended.ToLocalTime():HH:mm:ss}, {FormatSleepDuration(dur)}) — сбрасываю зависшие соединения и перепроверяю службы";
        }

        if (wallGap is { } gap && gap >= TimeSpan.FromSeconds(30))
        {
            return $"выход из спящего режима (пауза {FormatSleepDuration(gap)}) — сбрасываю зависшие соединения и перепроверяю службы";
        }

        return "выход из спящего режима — сбрасываю зависшие соединения и перепроверяю службы";
    }

    private static string FormatSleepDuration(TimeSpan duration)
    {
        if (duration.TotalSeconds < 60)
            return $"~{Math.Max(1, (int)Math.Round(duration.TotalSeconds))} с";

        int totalMinutes = (int)Math.Round(duration.TotalMinutes);
        if (totalMinutes < 60)
            return $"~{totalMinutes} мин";

        int hours = totalMinutes / 60;
        int minutes = totalMinutes % 60;
        return minutes > 0 ? $"~{hours} ч {minutes} мин" : $"~{hours} ч";
    }

    private async Task<bool> HandleSystemResumeAsync(
        PowerResumeWatcher power,
        TimeSpan? wallGap,
        CancellationToken cancellationToken)
    {
        Log(FormatResumeMessage(power.TakeLastSuspendAtUtc(), wallGap, _options.UtcNow()));
        PhysicalNetwork.Invalidate();

        if (_options.ResumeSettleDelay > TimeSpan.Zero)
        {
            if (_options.DelayAsync is not null)
                await _options.DelayAsync(_options.ResumeSettleDelay, cancellationToken);
            else
                await Task.Delay(_options.ResumeSettleDelay, cancellationToken);
        }

        if (power.IsSuspended)
            return false;

        PhysicalNetwork.Invalidate();

        foreach (var service in _services)
        {
            if (_health[service.Name] == ServiceHealth.Faulted || !service.IsProcessAlive)
                continue;

            _degradedStreak[service.Name] = 0;

            // Время, проведённое компьютером во сне, не засчитывается как стабильная работа
            // для сброса счётчика перезапусков — отсчитываем окно заново после пробуждения.
            if (_health[service.Name] == ServiceHealth.Healthy)
                _healthySinceUtc[service.Name] = _options.UtcNow();

            try
            {
                await service.OnSystemResumeAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log($"{service.Name}: сбой обновления после сна — {ex.GetBaseException().Message}");
            }
        }

        if (power.IsSuspended || cancellationToken.IsCancellationRequested)
            return false;

        await CheckAllAsync(power, cancellationToken);
        SaveState();
        return true;
    }

    private async Task CheckAllAsync(PowerResumeWatcher power, CancellationToken cancellationToken)
    {
        foreach (var service in _services)
        {
            if (power.IsSuspended)
                return;

            if (_health[service.Name] == ServiceHealth.Faulted)
                continue;

            // Служба ждёт паузу перед перезапуском — не блокируем проверку
            // остальных служб, а запускаем её, когда срок вышел.
            if (_nextRestartAt.TryGetValue(service.Name, out long due))
            {
                if (Stopwatch.GetTimestamp() < due)
                    continue;

                _nextRestartAt.Remove(service.Name);
                await StartServiceAsync(service, cancellationToken);
                SaveState();

                // Если отложенный старт сорвался и служба ещё не Faulted, сразу ставим следующий backoff,
                // а не ждём лишний CheckInterval до следующего тика.
                if (_health[service.Name] == ServiceHealth.Dead)
                {
                    await ScheduleRestartAsync(service, cancellationToken);
                    SaveState();
                }

                continue;
            }

            if (!service.IsProcessAlive)
            {
                // Если старт только что сорвался и супервизор сам погасил службу (Dead),
                // причина уже записана строкой «не запустился» — не путаем журнал ложным «процесс исчез».
                if (_health[service.Name] != ServiceHealth.Dead)
                {
                    // Даём насосам stdout/stderr дочитать последние строки (FATAL / Go panic),
                    // прежде чем снимать диагноз и перезапускать процесс (отчёт NZ-C0CECD, 02.01).
                    await service.DrainOutputAsync(cancellationToken);

                    if (service.RecordUnexpectedExit() is { } exitCode)
                    {
                        var codeTag = !string.IsNullOrWhiteSpace(service.LastErrorCode)
                            ? $" [{service.LastErrorCode}]"
                            : string.Empty;
                        Log($"{service.Name}: процесс исчез — процесс завершился с кодом {EngineErrors.FormatExitCode(exitCode)}{codeTag}");
                    }
                    else
                    {
                        Log($"{service.Name}: процесс исчез");
                    }
                }

                await ScheduleRestartAsync(service, cancellationToken);
                SaveState();
                continue;
            }

            long resumeBefore = power.ResumeGeneration;
            var check = await service.CheckFunctionalAsync(cancellationToken);

            // Если система уснула или проснулась посреди сетевой проверки —
            // отказ вызван сном, а не поломкой движка или подписки.
            if (power.IsSuspended || power.ResumeGeneration != resumeBefore)
                return;

            if (check == ServiceCheck.Healthy)
            {
                if (_health[service.Name] != ServiceHealth.Healthy)
                    Log($"{service.Name}: снова здоров");

                SetHealth(service, ServiceHealth.Healthy);
                _degradedStreak[service.Name] = 0;

                if (service.RestartCount > 0
                    && _options.RestartResetWindow > TimeSpan.Zero
                    && _healthySinceUtc.TryGetValue(service.Name, out var healthySinceUtc)
                    && _options.UtcNow() - healthySinceUtc >= _options.RestartResetWindow)
                {
                    Log($"{service.Name}: стабильная работа без сбоев — счётчик перезапусков ({service.RestartCount}) сброшен");
                    service.ResetRestarts();
                }

                continue;
            }

            // Мёртвый выход — не повод убивать движок. Состояние показываем
            // честно: трафик не идёт, и человеку это видно. А перезапуск
            // не чинил бы ничего — он гасит туннель на восемнадцать секунд
            // и поднимает его в ту же мёртвую подписку. Счётчик при этом
            // не растёт, иначе первая же затяжная беда у провайдера
            // исчерпала бы попытки и служба сдалась бы навсегда.
            //
            // Замер 20.09: семь из девяти серверов подписки не отвечали,
            // движок исправно держал Clash API, а супервизор гасил его
            // по кругу. Это и была жалоба «отваливается на пару секунд».
            if (!SupervisorRules.CountsTowardRestart(check))
            {
                if (_health[service.Name] != ServiceHealth.Degraded)
                    Log($"{service.Name}: трафик не идёт, но движок отвечает — перезапуск не поможет");

                // Движок ответил по Clash API, значит он жив: одиночные прошлые промахи
                // (например, короткий фриз ОС) не должны копиться между живыми ответами
                // и приводить к перезапуску исправного движка (отчёт NZ-CEAFDE, 16.12).
                // Внешний сбой выходов подписки (UpstreamDown) не сбрасывает окно стабильности самого процесса.
                _degradedStreak[service.Name] = 0;
                SetHealth(service, SupervisorRules.HealthFor(check), preserveHealthyWindow: true);
                continue;
            }

            _degradedStreak[service.Name]++;
            SetHealth(service, SupervisorRules.HealthFor(check));

            Log($"{service.Name}: проверка не прошла " +
                $"({_degradedStreak[service.Name]} из {_options.DegradedChecksBeforeRestart})");

            if (_degradedStreak[service.Name] >= _options.DegradedChecksBeforeRestart)
            {
                await ScheduleRestartAsync(service, cancellationToken);
                SaveState();
            }
        }
    }

    private async Task ScheduleRestartAsync(SupervisedService service, CancellationToken cancellationToken)
    {
        if (service.PermanentStartFailure && service.RestartCount >= PermanentFailureRetries)
        {
            _nextRestartAt.Remove(service.Name);
            SetHealth(service, ServiceHealth.Faulted);
            Log(PermanentFailureLogMessage(service));
            return;
        }

        if (service.RestartCount >= _options.MaxRestarts)
        {
            _nextRestartAt.Remove(service.Name);
            SetHealth(service, ServiceHealth.Faulted);
            Log($"{service.Name}: исчерпаны попытки перезапуска ({_options.MaxRestarts}), сдаюсь");
            return;
        }

        service.NoteRestart();
        _degradedStreak[service.Name] = 0;

        var delay = ComputeBackoff(service.RestartCount);
        Log($"{service.Name}: перезапуск #{service.RestartCount} через {delay.TotalSeconds:0} с");

        // Останавливаем процесс с CancellationToken.None, чтобы отмена самого супервизора
        // посреди перезапуска не оборвала StopAsync и не оставила осиротевший процесс.
        await service.StopAsync(CancellationToken.None);
        SetHealth(service, ServiceHealth.Dead);
        cancellationToken.ThrowIfCancellationRequested();

        if (delay <= TimeSpan.Zero)
        {
            await StartServiceAsync(service, cancellationToken);
            return;
        }

        long delta = (long)(delay.TotalSeconds * Stopwatch.Frequency);
        _nextRestartAt[service.Name] = Stopwatch.GetTimestamp() + delta;
    }

    /// <summary>
    /// Меняет состояние службы и помнит, с какого момента оно держится.
    /// </summary>
    /// <remarks>
    /// Время — только при смене: «выходы не отвечают с 23:30» говорит больше,
    /// чем «не отвечают», и отличает затяжную беду от минутной (26.09).
    /// </remarks>
    private void SetHealth(SupervisedService service, ServiceHealth health, bool preserveHealthyWindow = false)
    {
        bool changed = !_health.TryGetValue(service.Name, out var was) || was != health;
        if (changed)
            _since[service.Name] = DateTimeOffset.Now;

        _health[service.Name] = health;

        // Здорова — значит прежней причины больше нет. Прежде она оставалась,
        // и состояние «работает» шло вместе с «выходы подписки не отвечают»:
        // 25.09 я на этой устаревшей строке объявил мёртвым живой VPN.
        if (health == ServiceHealth.Healthy)
        {
            service.Recovered();

            if (!_healthySinceUtc.ContainsKey(service.Name))
                _healthySinceUtc[service.Name] = _options.UtcNow();
        }
        else if (!preserveHealthyWindow)
        {
            _healthySinceUtc.Remove(service.Name);
        }

        if (changed)
            OnHealthChanged?.Invoke(service, health);
    }

    private TimeSpan ComputeBackoff(int restartCount)
    {
        // Удвоение при каждой попытке: если служба падает из-за постоянной
        // причины, частые перезапуски только жгут ресурсы.
        var delay = _options.RestartBackoff * Math.Pow(2, Math.Max(0, restartCount - 1));

        return delay > _options.MaxRestartBackoff ? _options.MaxRestartBackoff : delay;
    }

    public SupervisorState BuildState() => new()
    {
        SupervisorProcessId = Environment.ProcessId,
        StartedAt = _startedAt,
        Services = _services.Select(s => new ServiceState
        {
            Name = s.Name,
            Health = _health[s.Name],
            HealthSince = _since.TryGetValue(s.Name, out var since) ? since : null,
            ProcessId = s.ProcessId,
            StartedAt = s.StartedAt,
            RestartCount = s.RestartCount,
            LastError = s.LastError,
            LastErrorCode = s.LastErrorCode,
            LastExitCode = s.LastExitCode,
            Remark = s.Remark,
            DnsNotice = s.DnsNotice,
            DnsDown = s.DnsDown,
            KeepsProbesOut = s.KeepsProbesOut,
        }).ToList(),
    };

    private void SaveState()
    {
        var current = BuildState();

        // Без изменений файл не переписываем: раньше каждые 5 секунд рождались
        // временный файл и File.Move по 17 тысяч раз в сутки на ровном месте.
        if (SameState(_lastSavedState, current) && File.Exists(_options.StatePath))
            return;

        try
        {
            current.Save(_options.StatePath);
            _lastSavedState = current;
        }
        catch (Exception ex) when (SupervisorState.IsBusy(ex))
        {
            // Файл состояния вспомогательный: не смогли записать — не повод падать.
            // И UnauthorizedAccessException тоже: прежде ловилось одно IOException,
            // и занятый окном файл ронял супервизор вместе с движками (19.09).
        }
    }

    private static bool SameState(SupervisorState? previous, SupervisorState current)
    {
        if (previous is null
            || previous.SupervisorProcessId != current.SupervisorProcessId
            || previous.StartedAt != current.StartedAt
            || previous.Services.Count != current.Services.Count)
        {
            return false;
        }

        for (int i = 0; i < current.Services.Count; i++)
        {
            if (previous.Services[i] != current.Services[i])
                return false;
        }

        return true;
    }

    private void Log(string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message}";

        OnEvent?.Invoke(line);
        _log?.AppendLine(line);
    }

    /// <summary>
    /// Неблокирующий сигнал пробуждения для цикла надзора: позволяет немедленно прервать
    /// 5-секундное ожидание тика при получении события питания Windows.
    /// </summary>
    private sealed class ResumeSignal : IDisposable
    {
        private readonly object _gate = new();
        private TaskCompletionSource _waiter = CreateWaiter();
        private long _signalGen;
        private long _seenGen;
        private bool _disposed;

        private static TaskCompletionSource CreateWaiter() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Signal()
        {
            TaskCompletionSource? toComplete;
            lock (_gate)
            {
                if (_disposed)
                    return;

                _signalGen++;
                toComplete = _waiter;
                _waiter = CreateWaiter();
            }

            toComplete.TrySetResult();
        }

        public async Task DelayAsync(
            TimeSpan delay,
            Func<TimeSpan, CancellationToken, Task>? customDelay,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Task waitTask;
            long observedGen;
            lock (_gate)
            {
                if (_disposed)
                    return;

                if (_seenGen != _signalGen)
                {
                    _seenGen = _signalGen;
                    return;
                }

                observedGen = _seenGen;
                waitTask = _waiter.Task;
            }

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delayTask = customDelay is not null
                ? customDelay(delay, delayCts.Token)
                : Task.Delay(delay, delayCts.Token);

            var finished = await Task.WhenAny(delayTask, waitTask).ConfigureAwait(false);

            if (finished == waitTask)
            {
                delayCts.Cancel();
                try
                {
                    await delayTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                }

                lock (_gate)
                {
                    // Помечаем обработанным только то поколение, которое разбудило это ожидание:
                    // повторный Signal(), пришедший до захвата _gate, не потеряется.
                    if (_seenGen < observedGen + 1)
                        _seenGen = observedGen + 1;
                }

                cancellationToken.ThrowIfCancellationRequested();
                return;
            }

            await delayTask.ConfigureAwait(false);
        }

        public void Dispose()
        {
            TaskCompletionSource toCancel;
            lock (_gate)
            {
                if (_disposed)
                    return;

                _disposed = true;
                toCancel = _waiter;
            }

            toCancel.TrySetCanceled();
        }
    }

    private static string PermanentFailureLogMessage(SupervisedService service) => service.LastErrorCode switch
    {
        { } code when code.StartsWith("NZ-PORT-", StringComparison.OrdinalIgnoreCase) =>
            $"{service.Name}: порт занят или недоступен ({code}) — повторные перезапуски не помогут, сдаюсь",
        EngineErrors.ProcessStuckInKernel =>
            $"{service.Name}: прежний процесс застрял в ядре Windows ({EngineErrors.ProcessStuckInKernel}) — повторные перезапуски не помогут, сдаюсь",
        _ =>
            $"{service.Name}: драйвер заблокирован системой — повторные перезапуски не помогут, сдаюсь",
    };

    private const uint SemFailCriticalErrors = 0x0001;
    private const uint SemNoGpFaultErrorBox = 0x0002;

    internal static void SuppressCrashDialogs()
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            uint current = SetErrorMode(SemFailCriticalErrors | SemNoGpFaultErrorBox);
            SetErrorMode(current | SemFailCriticalErrors | SemNoGpFaultErrorBox);
        }
        catch (Exception)
        {
            // Не вышло — не повод останавливать надзор.
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint uMode);
}

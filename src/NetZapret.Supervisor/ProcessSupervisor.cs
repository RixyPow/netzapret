using System.Diagnostics;
using System.Text;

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
    public string? LogPath { get; init; } = Path.Combine("runtime", "supervisor.log");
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
public sealed class ProcessSupervisor
{
    private readonly IReadOnlyList<SupervisedService> _services;
    private readonly SupervisorOptions _options;
    private readonly Dictionary<string, int> _degradedStreak = new();
    private readonly Dictionary<string, ServiceHealth> _health = new();

    /// <summary>С какого момента держится нынешнее состояние службы.</summary>
    private readonly Dictionary<string, DateTimeOffset> _since = new();

    /// <summary>Когда можно запускать службу после паузы перезапуска (не блокирует проверку остальных служб).</summary>
    private readonly Dictionary<string, long> _nextRestartAt = new();

    private SupervisorState? _lastSavedState;
    private readonly RollingLog? _log;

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

        foreach (var name in names)
        {
            try
            {
                found.AddRange(Process.GetProcessesByName(name));
            }
            catch (Exception)
            {
                // Перечисление процессов может отказать; это не повод падать.
            }
        }

        return found;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Log($"супервизор запущен, PID {Environment.ProcessId}");

        using var job = new ProcessJob();

        if (!job.IsAvailable)
            Log("объект задания недоступен: движки могут пережить супервизор при аварийном завершении");

        foreach (var service in _services)
            service.Job = job;

        try
        {
            // Подъём — внутри try: остановку могут попросить и посреди него
            // (SupervisorStop), и поднятое к тому мигу гасится тем же порядком.
            foreach (var service in _services)
                await StartServiceAsync(service, cancellationToken);

            SaveState();

            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(NextTickDelay(), cancellationToken);
                await CheckAllAsync(cancellationToken);
                SaveState();
            }
        }
        catch (OperationCanceledException)
        {
            // Штатная остановка.
        }
        finally
        {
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
                _log?.Dispose();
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
            Log($"{service.Name}: драйвер заблокирован системой — повторные перезапуски не помогут, сдаюсь");
            return;
        }

        SetHealth(service, ServiceHealth.Dead);
    }

    private async Task CheckAllAsync(CancellationToken cancellationToken)
    {
        foreach (var service in _services)
        {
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
                continue;
            }

            if (!service.IsProcessAlive)
            {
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

                await ScheduleRestartAsync(service, cancellationToken);
                continue;
            }

            var check = await service.CheckFunctionalAsync(cancellationToken);

            if (check == ServiceCheck.Healthy)
            {
                if (_health[service.Name] != ServiceHealth.Healthy)
                    Log($"{service.Name}: снова здоров");

                SetHealth(service, ServiceHealth.Healthy);
                _degradedStreak[service.Name] = 0;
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

                SetHealth(service, SupervisorRules.HealthFor(check));
                continue;
            }

            _degradedStreak[service.Name]++;
            SetHealth(service, SupervisorRules.HealthFor(check));

            Log($"{service.Name}: проверка не прошла " +
                $"({_degradedStreak[service.Name]} из {_options.DegradedChecksBeforeRestart})");

            if (_degradedStreak[service.Name] >= _options.DegradedChecksBeforeRestart)
                await ScheduleRestartAsync(service, cancellationToken);
        }
    }

    private async Task ScheduleRestartAsync(SupervisedService service, CancellationToken cancellationToken)
    {
        if (service.PermanentStartFailure && service.RestartCount >= PermanentFailureRetries)
        {
            _nextRestartAt.Remove(service.Name);
            SetHealth(service, ServiceHealth.Faulted);
            Log($"{service.Name}: драйвер заблокирован системой — повторные перезапуски не помогут, сдаюсь");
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

        await service.StopAsync(cancellationToken);
        SetHealth(service, ServiceHealth.Dead);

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
    private void SetHealth(SupervisedService service, ServiceHealth health)
    {
        bool changed = !_health.TryGetValue(service.Name, out var was) || was != health;
        if (changed)
            _since[service.Name] = DateTimeOffset.Now;

        _health[service.Name] = health;

        // Здорова — значит прежней причины больше нет. Прежде она оставалась,
        // и состояние «работает» шло вместе с «выходы подписки не отвечают»:
        // 25.09 я на этой устаревшей строке объявил мёртвым живой VPN.
        if (health == ServiceHealth.Healthy)
            service.Recovered();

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
}

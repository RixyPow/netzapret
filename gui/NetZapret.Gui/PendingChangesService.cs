using System.IO;
using NetZapret.Core;
using NetZapret.Core.PendingChanges;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>
/// Состояние виджета неприменённых изменений на уровне всего приложения.
/// </summary>
/// <remarks>
/// Живёт вне <see cref="MainWindow"/>: окно закрывается и выгружается через минуту в трее
/// (<see cref="MainWindow"/> / Release), а снимок <c>runningConfig</c> и текущий diff обязаны
/// переживать пересоздание окна и перезапуск GUI без остановки движков.
/// </remarks>
internal sealed class PendingChangesService
{
    public static PendingChangesService Current { get; } = new();

    private readonly string _settingsPath;
    private readonly string _userRulesPath;
    private readonly string _snapshotPath;
    private readonly Func<int?> _liveSupervisorPid;
    private readonly Func<ConfigSnapshot?, CancellationToken, Task<EngineOutcome>> _restartAsync;
    private readonly Func<bool> _confirmRestart;
    private readonly Action _syncTgProxy;
    private readonly TimeSpan _successHold;

    private readonly object _gate = new();
    private readonly object _ioLock = new();

    private ConfigSnapshot? _baseline;
    private PendingWidgetPhase _phase = PendingWidgetPhase.Hidden;
    private IReadOnlyList<PendingChange> _changes = [];
    private IReadOnlyList<PendingChangeGroup> _groups = [];
    private string _restartStageText = "Перезапуск…";
    private (DateTime WriteUtc, long Length) _lastSettingsStamp;
    private (DateTime WriteUtc, long Length) _lastRulesStamp;
    private int _successHoldGen;
    private bool _baselineUpdatedDuringRestart;
    private int _refreshScheduled;
    private int _refreshForce;
    private int _restartClaimed;

    internal readonly record struct ViewSnapshot(
        PendingWidgetPhase Phase,
        IReadOnlyList<PendingChangeGroup> Groups,
        int Count,
        string RestartStageText);

    public PendingChangesService()
        : this(
            AppSettings.DefaultPath,
            UserRulesFile.DefaultPath,
            ConfigSnapshot.DefaultPath,
            DefaultLiveSupervisorPid,
            (snapshot, ct) => EngineControl.RestartAsync("виджет «Неприменённые изменения»", ct, snapshot),
            VanguardGuard.ConfirmRestart,
            EngineControl.SyncTelegramProxy,
            TimeSpan.FromMilliseconds(1500),
            subscribeEnginePhases: true)
    {
    }

    /// <summary>Конструктор для изолированных модульных и GUI-тестов без живых движков.</summary>
    internal PendingChangesService(
        string settingsPath,
        string userRulesPath,
        string snapshotPath,
        Func<int?> liveSupervisorPid,
        Func<CancellationToken, Task<EngineOutcome>> restartAsync,
        Func<bool>? confirmRestart = null,
        Action? syncTgProxy = null,
        TimeSpan? successHold = null,
        bool subscribeEnginePhases = false)
    {
        _settingsPath = settingsPath;
        _userRulesPath = userRulesPath;
        _snapshotPath = snapshotPath;
        _liveSupervisorPid = liveSupervisorPid;
        _restartAsync = (_, ct) => restartAsync(ct);
        _confirmRestart = confirmRestart ?? (() => true);
        _syncTgProxy = syncTgProxy ?? (() => { });
        _successHold = successHold ?? TimeSpan.FromMilliseconds(1500);

        if (subscribeEnginePhases)
            EngineControl.PhaseChanged += OnEnginePhaseChanged;
    }

    /// <summary>Конструктор для тестов, явно получающих замороженный снимок запуска.</summary>
    internal PendingChangesService(
        string settingsPath,
        string userRulesPath,
        string snapshotPath,
        Func<int?> liveSupervisorPid,
        Func<ConfigSnapshot?, CancellationToken, Task<EngineOutcome>> restartWithSnapshotAsync,
        Func<bool>? confirmRestart = null,
        Action? syncTgProxy = null,
        TimeSpan? successHold = null,
        bool subscribeEnginePhases = false)
    {
        _settingsPath = settingsPath;
        _userRulesPath = userRulesPath;
        _snapshotPath = snapshotPath;
        _liveSupervisorPid = liveSupervisorPid;
        _restartAsync = restartWithSnapshotAsync;
        _confirmRestart = confirmRestart ?? (() => true);
        _syncTgProxy = syncTgProxy ?? (() => { });
        _successHold = successHold ?? TimeSpan.FromMilliseconds(1500);

        if (subscribeEnginePhases)
            EngineControl.PhaseChanged += OnEnginePhaseChanged;
    }

    public PendingWidgetPhase Phase
    {
        get { lock (_gate) return _phase; }
    }

    public IReadOnlyList<PendingChange> Changes
    {
        get { lock (_gate) return _changes; }
    }

    public IReadOnlyList<PendingChangeGroup> Groups
    {
        get { lock (_gate) return _groups; }
    }

    public string RestartStageText
    {
        get { lock (_gate) return _restartStageText; }
    }

    public int Count
    {
        get { lock (_gate) return _changes.Count; }
    }

    /// <summary>Атомарно возвращает согласованный снимок состояния для UI под одним замком.</summary>
    internal ViewSnapshot GetViewSnapshot()
    {
        lock (_gate)
            return new ViewSnapshot(_phase, _groups, _changes.Count, _restartStageText);
    }

    /// <summary>Событие изменения состояния, списка изменений или стадии перезапуска.</summary>
    public event Action? StateChanged;

    /// <summary>Событие после успешного отката файла настроек/правил — активная вкладка должна перечитать UI.</summary>
    public event Action? ConfigReverted;

    /// <summary>
    /// Событие, когда одно или несколько изменений вернулись к базе (ручным возвратом
    /// переключателя или после перезапуска движков) — устаревшая подсказка Status на вкладке должна очиститься.
    /// </summary>
    public event Action? SettingHintsStale;

    /// <summary>
    /// Восстанавливает или захватывает базовый снимок <c>runningConfig</c>, если при запуске GUI движки уже работают.
    /// </summary>
    public void InitializeOnStartup()
    {
        var pid = _liveSupervisorPid();
        if (pid is null)
        {
            ConfigSnapshot.Clear(_snapshotPath);
            return;
        }

        ConfigSnapshot? initialBaseline = null;
        lock (_ioLock)
        {
            var saved = ConfigSnapshot.TryLoad(_snapshotPath);
            if (saved is not null && saved.SupervisorProcessId == pid)
            {
                initialBaseline = saved;
            }
            else if (ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, pid) is { } current)
            {
                initialBaseline = current;
                SaveSnapshotBestEffort(current);
            }
        }

        if (initialBaseline is not null)
        {
            lock (_gate)
                _baseline ??= initialBaseline;
        }

        Refresh(force: true);
    }

    /// <summary>Фиксирует точный снимок конфига, с которым только что стартовали движки.</summary>
    public void OnEnginesStarted(ConfigSnapshot snapshot)
    {
        SaveSnapshotBestEffort(snapshot);

        bool hadPending;
        bool notify;
        lock (_gate)
        {
            hadPending = _changes.Count > 0;
            _baseline = snapshot;
            if (_phase == PendingWidgetPhase.Restarting)
                _baselineUpdatedDuringRestart = true;
            // Во время перезапуска из виджета переход в Success/Exiting ведёт сам RestartAsync;
            // если же движки запустили или перезапустили из «Главной»/трея/MCP — сразу пересчитываем diff.
            notify = _phase != PendingWidgetPhase.Restarting;
        }

        if (notify)
        {
            if (hadPending)
                SettingHintsStale?.Invoke();
            Refresh(force: true);
        }
    }

    /// <summary>Сбрасывает базу при остановке движков: перезапускать больше нечего.</summary>
    public void OnEnginesStopped()
    {
        lock (_gate)
        {
            // Во время перезапуска из виджета состояние чистит RestartAsync: иначе полл не найдёт
            // PID в паузе между остановкой и стартом и ложно сбросит diff и счётчик удержания.
            if (_phase == PendingWidgetPhase.Restarting)
                return;
        }

        ConfigSnapshot.Clear(_snapshotPath);

        bool changed = false;
        lock (_gate)
        {
            bool hadState = _baseline is not null || _changes.Count > 0;
            _baseline = null;
            _changes = [];
            _groups = [];
            _successHoldGen++;

            if (_phase is PendingWidgetPhase.Dirty or PendingWidgetPhase.Success)
            {
                _phase = PendingWidgetPhase.Exiting;
                changed = true;
            }
            else if (_phase == PendingWidgetPhase.Exiting && hadState)
            {
                changed = true;
            }
        }

        if (changed)
            RaiseStateChanged();
    }

    /// <summary>Немедленно пересчитывает diff после правки настроек или маршрутов (в пуле, без блокировки UI-потока).</summary>
    public void NotifyChanged() => ScheduleRefresh(force: true);

    /// <summary>Ставит фоновый пересчёт diff в пул потоков с коалесценцией повторных запросов.</summary>
    public void ScheduleRefresh(bool force = false)
    {
        if (force)
            Volatile.Write(ref _refreshForce, 1);

        if (Interlocked.Exchange(ref _refreshScheduled, 1) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                while (true)
                {
                    bool runForced = Interlocked.Exchange(ref _refreshForce, 0) != 0;
                    Refresh(force: runForced);

                    Volatile.Write(ref _refreshScheduled, 0);
                    if (Volatile.Read(ref _refreshForce) == 0 || Interlocked.Exchange(ref _refreshScheduled, 1) != 0)
                        break;
                }
            }
            catch (Exception)
            {
                Volatile.Write(ref _refreshScheduled, 0);
            }
        });
    }

    /// <summary>Асинхронно откатывает одно изменение в пуле потоков без блокировки UI.</summary>
    public Task<bool> RevertChangeAsync(string key) => Task.Run(() => RevertChange(key));

    /// <summary>Асинхронно откатывает все отслеживаемые изменения в пуле потоков без блокировки UI.</summary>
    public Task<bool> RevertAllAsync() => Task.Run(RevertAll);

    /// <summary>
    /// Проверяет, не изменились ли файлы конфигурации на диске (или состояние супервизора),
    /// и обновляет список неприменённых изменений.
    /// </summary>
    public void Refresh(bool force = false)
    {
        lock (_gate)
        {
            if (_phase is PendingWidgetPhase.Restarting or PendingWidgetPhase.Success)
                return;
        }

        var pid = _liveSupervisorPid();
        if (pid is null)
        {
            bool hadState;
            lock (_gate)
                hadState = _baseline is not null || _changes.Count > 0 || _phase == PendingWidgetPhase.Dirty;

            if (hadState)
                OnEnginesStopped();
            return;
        }

        ConfigSnapshot? baseline;
        lock (_gate)
        {
            if (_phase is PendingWidgetPhase.Restarting or PendingWidgetPhase.Success)
                return;

            baseline = _baseline;
        }

        // Если движки подняли или перезапустили снаружи (например, nz start / смена PID супервизора),
        // захватываем актуальную базу под замком I/O, чтобы не сравнивать диск с мёртвым процессом.
        bool pidChanged = baseline is not null && baseline.SupervisorProcessId is int prevPid && prevPid != pid;
        if (baseline is null || pidChanged)
        {
            ConfigSnapshot? fresh;
            lock (_ioLock)
            {
                var saved = ConfigSnapshot.TryLoad(_snapshotPath);
                fresh = saved is not null && saved.SupervisorProcessId == pid
                    ? saved
                    : ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, pid);
            }

            if (fresh is null)
                return;

            lock (_gate)
            {
                if (_phase is PendingWidgetPhase.Restarting or PendingWidgetPhase.Success)
                    return;

                if (pidChanged || _baseline is null)
                    _baseline = fresh;
                baseline = _baseline;
            }
        }

        var settingsStamp = FileStamp(_settingsPath);
        var rulesStamp = FileStamp(_userRulesPath);

        if (!force)
        {
            lock (_gate)
            {
                if (settingsStamp == _lastSettingsStamp && rulesStamp == _lastRulesStamp)
                    return;
            }
        }

        // При временной блокировке файла на диске TryCaptureFromDisk возвращает null:
        // оставляем предыдущий diff без ложного сброса к AppSettings.Fresh (аудит 18.12 п. 3.4).
        ConfigSnapshot? pending;
        lock (_ioLock)
            pending = ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, pid);

        if (pending is null)
            return;

        var diff = PendingChangesDiff.Compute(baseline, pending, FormatDnsName);
        var groups = PendingChangesDiff.Group(diff);

        bool changed = false;
        bool hintsStale = false;
        lock (_gate)
        {
            if (_phase is PendingWidgetPhase.Restarting or PendingWidgetPhase.Success)
                return;

            _lastSettingsStamp = settingsStamp;
            _lastRulesStamp = rulesStamp;

            bool keyRemoved = false;
            if (_changes.Count > 0)
            {
                foreach (var prev in _changes)
                {
                    if (!diff.Any(n => string.Equals(n.Key, prev.Key, StringComparison.Ordinal)))
                    {
                        keyRemoved = true;
                        break;
                    }
                }
            }

            hintsStale = keyRemoved || (force && diff.Count == 0);

            bool listChanged = !DiffEquals(_changes, diff);
            _changes = diff;
            _groups = groups;

            var prevPhase = _phase;
            if (diff.Count > 0)
            {
                _phase = PendingWidgetPhase.Dirty;
            }
            else if (_phase == PendingWidgetPhase.Dirty)
            {
                // Авто-очистка (включая ручной возврат настройки или откат последнего пункта):
                // полоса в сайдбаре сразу уходит в плавное схлопывание.
                _phase = PendingWidgetPhase.Exiting;
            }

            changed = listChanged || _phase != prevPhase;
        }

        if (hintsStale)
            SettingHintsStale?.Invoke();

        if (changed)
            RaiseStateChanged();
    }

    /// <summary>Откатывает одно конкретное изменение по ключу <paramref name="key"/>.</summary>
    public bool RevertChange(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;

        ConfigSnapshot? baseline;
        lock (_gate)
        {
            if (_phase == PendingWidgetPhase.Restarting || _baseline is null)
                return false;

            baseline = _baseline;
        }

        bool touchTgProxy = key.StartsWith("tgproxy.", StringComparison.Ordinal);

        lock (_ioLock)
        {
            var current = ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, baseline.SupervisorProcessId);
            if (current is null)
                return false;

            var reverted = PendingChangesDiff.RevertOne(baseline, current, key);
            PersistChangedFiles(current, reverted);
        }

        if (touchTgProxy)
            _syncTgProxy();

        Refresh(force: true);
        ConfigReverted?.Invoke();
        return true;
    }

    /// <summary>Откатывает все отслеживаемые изменения, сохраняя hot-applied настройки UI/темы.</summary>
    public bool RevertAll()
    {
        ConfigSnapshot? baseline;
        bool touchTgProxy;
        lock (_gate)
        {
            if (_phase == PendingWidgetPhase.Restarting || _baseline is null)
                return false;

            baseline = _baseline;
            touchTgProxy = _changes.Any(c => c.Key.StartsWith("tgproxy.", StringComparison.Ordinal));
        }

        lock (_ioLock)
        {
            var current = ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, baseline.SupervisorProcessId);
            if (current is null)
                return false;

            var reverted = PendingChangesDiff.RevertAll(baseline, current);
            PersistChangedFiles(current, reverted);
        }

        if (touchTgProxy)
            _syncTgProxy();

        Refresh(force: true);
        ConfigReverted?.Invoke();
        return true;
    }

    /// <summary>Запускает единый пайплайн перезапуска движков из виджета с ведением автомата состояний.</summary>
    public async Task<EngineOutcome> RestartAsync(CancellationToken cancellationToken = default)
    {
        // Атомарно захватываем право на перезапуск ДО модального подтверждения (_confirmRestart),
        // чтобы повторный клик во время открытого диалога не запустил второй пайплайн.
        if (Interlocked.CompareExchange(ref _restartClaimed, 1, 0) != 0)
            return new EngineOutcome(false, "Перезапуск уже выполняется.");

        try
        {
            lock (_gate)
            {
                if (_phase == PendingWidgetPhase.Restarting)
                    return new EngineOutcome(false, "Перезапуск уже выполняется.");
            }

            bool confirmed;
            try
            {
                confirmed = _confirmRestart();
            }
            catch (Exception ex)
            {
                return new EngineOutcome(false, ex.GetBaseException().Message);
            }

            if (!confirmed)
                return new EngineOutcome(false, "Отменено пользователем.");

            int holdGen;
            lock (_gate)
            {
                _phase = PendingWidgetPhase.Restarting;
                _restartStageText = "Останавливаю…";
                _baselineUpdatedDuringRestart = false;
            }
            RaiseStateChanged();

            // Снимок «до перезапуска» снимаем в пуле, а не в потоке окна: он
            // фиксируется до остановки движков, и правки, внесённые во время
            // охлаждения или сборки, не подмешиваются в запуск и не теряются.
            ConfigSnapshot? launchSnapshot = null;
            EngineOutcome outcome;
            try
            {
                launchSnapshot = await Task.Run(CaptureSnapshotLocked, cancellationToken).ConfigureAwait(false);
                outcome = await _restartAsync(launchSnapshot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                outcome = new EngineOutcome(false, ex.GetBaseException().Message);
            }

            if (!outcome.Ok)
            {
                lock (_gate)
                {
                    _phase = _changes.Count > 0 ? PendingWidgetPhase.Dirty : PendingWidgetPhase.Hidden;
                    _restartStageText = string.Empty;
                }
                RaiseStateChanged();
                Refresh(force: true);
                return outcome;
            }

            // Если OnEnginesStarted не вызывался (например, в изолированном тесте),
            // фиксируем текущий снимок с диска; в штатном перезапуске база уже снята в StartCoreAsync.
            bool needsFallbackBaseline;
            lock (_gate)
                needsFallbackBaseline = !_baselineUpdatedDuringRestart;

            // База берётся из замороженного снимка запуска: правки, сделанные во
            // время перезапуска, не всасываются в _baseline (они останутся в diff
            // и в списке отката). Перечитываем диск лишь если снимок не снялся.
            ConfigSnapshot? applied = null;
            if (needsFallbackBaseline)
            {
                var livePid = _liveSupervisorPid();
                if (launchSnapshot is not null)
                    applied = launchSnapshot with { SupervisorProcessId = livePid };
                else
                    lock (_ioLock)
                        applied = ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, livePid);
            }

            lock (_gate)
            {
                // Повторно проверяем флаг под замком: если OnEnginesStarted успел прийти
                // в окно между первой проверкой и этим блоком, не перезаписываем его базу.
                if (!_baselineUpdatedDuringRestart && applied is not null)
                    _baseline = applied;

                _phase = PendingWidgetPhase.Success;
                holdGen = ++_successHoldGen;
                _restartStageText = "Применено";
                _changes = [];
                _groups = [];
            }
            SettingHintsStale?.Invoke();
            RaiseStateChanged();

            // Удерживаем галочку 1,5 с перед плавным уходом виджета.
            // При отмене токена всё равно переводим автомат из Success в Exiting/Hidden,
            // чтобы виджет не застрял в Success навсегда.
            try
            {
                await Task.Delay(_successHold, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Завершаем фазу Success ниже без задержки.
            }

            bool enterExit = false;
            bool hiddenNoUi = false;
            lock (_gate)
            {
                if (_phase == PendingWidgetPhase.Success && _successHoldGen == holdGen)
                {
                    hiddenNoUi = StateChanged is null;
                    _phase = hiddenNoUi ? PendingWidgetPhase.Hidden : PendingWidgetPhase.Exiting;
                    enterExit = !hiddenNoUi;
                }
            }

            if (enterExit)
                RaiseStateChanged();

            // Без UI (StateChanged == null) анимацию ухода запускать некому — пересчитываем diff,
            // вдруг за время удержания пользователь успел внести новые правки.
            if (hiddenNoUi)
                Refresh(force: true);

            return outcome;
        }
        finally
        {
            Volatile.Write(ref _restartClaimed, 0);
        }
    }

    /// <summary>Вызывается UI по окончании анимации схлопывания (<see cref="PendingWidgetPhase.Exiting"/>).</summary>
    public void CompleteExit()
    {
        bool changed = false;
        lock (_gate)
        {
            if (_phase == PendingWidgetPhase.Exiting)
            {
                _phase = _changes.Count > 0 ? PendingWidgetPhase.Dirty : PendingWidgetPhase.Hidden;
                changed = true;
            }
        }

        if (changed)
            RaiseStateChanged();

        // На случай, если во время анимации ухода пользователь успел сделать новую правку.
        // Пересчёт — в пул, а не в потоке окна: завершение анимации не делает
        // синхронного дискового I/O.
        ScheduleRefresh(force: true);
    }

    private void OnEnginePhaseChanged(EnginePhase phase, string label)
    {
        bool changed = false;
        lock (_gate)
        {
            if (_phase == PendingWidgetPhase.Restarting && !string.IsNullOrEmpty(label) && _restartStageText != label)
            {
                _restartStageText = label;
                changed = true;
            }
        }

        if (changed)
            RaiseStateChanged();
    }

    private void PersistChangedFiles(ConfigSnapshot before, ConfigSnapshot after)
    {
        if (before.Settings != after.Settings)
            after.Settings.Save(_settingsPath);

        if (!RulesSequenceEqual(before.UserRules, after.UserRules))
        {
            var file = UserRulesFile.Empty(_userRulesPath);
            file.ReplaceAll(after.UserRules);
            file.Save();
        }
    }

    private static bool RulesSequenceEqual(IReadOnlyList<UserRuleEntry> a, IReadOnlyList<UserRuleEntry> b)
    {
        if (a.Count != b.Count)
            return false;

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }

    private void SaveSnapshotBestEffort(ConfigSnapshot snapshot)
    {
        try
        {
            snapshot.Save(_snapshotPath);
        }
        catch (Exception)
        {
            // Файл снимка вспомогательный — в памяти база уже зафиксирована.
        }
    }

    /// <summary>Снимает снимок конфига с диска под замком I/O (вызывается из пула).</summary>
    private ConfigSnapshot? CaptureSnapshotLocked()
    {
        lock (_ioLock)
            return ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, supervisorProcessId: null);
    }

    private static int? DefaultLiveSupervisorPid()
    {
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        return state is not null && state.IsSupervisorAlive() ? state.SupervisorProcessId : null;
    }

    private static (DateTime WriteUtc, long Length) FileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.LastWriteTimeUtc, info.Length) : default;
        }
        catch (Exception)
        {
            return default;
        }
    }

    private static bool DiffEquals(IReadOnlyList<PendingChange> a, IReadOnlyList<PendingChange> b)
    {
        if (a.Count != b.Count)
            return false;

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }

    private static string FormatDnsName(string address)
    {
        var trimmed = address.Trim();
        foreach (var provider in DnsSurvey.All)
        {
            if (string.Equals(provider.TlsAddress, trimmed, StringComparison.OrdinalIgnoreCase)
                || provider.Udp.Any(ip => string.Equals(ip, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                return provider.Name;
            }
        }

        return trimmed;
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();
}

using System.IO;
using NetZapret.Core;
using NetZapret.Core.PendingChanges;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;
using NetZapret.Proxy;

namespace NetZapret.Supervisor;

/// <summary>
/// Состояние виджета неприменённых изменений на уровне всего приложения.
/// </summary>
/// <remarks>
/// Живёт вне главного окна: окно закрывается и выгружается через минуту в трее,
/// а снимок <c>runningConfig</c> и текущий diff обязаны
/// переживать пересоздание окна и перезапуск GUI без остановки движков.
/// </remarks>
public sealed class PendingChangesService
{
    public static PendingChangesService Current { get; } = new();

    private readonly string _settingsPath;
    private readonly string _userRulesPath;
    private readonly string _snapshotPath;
    private readonly string? _profilesDir;
    private readonly Func<int?> _liveSupervisorPid;
    private readonly Func<ConfigSnapshot?, CancellationToken, Task<EngineOutcome>> _restartAsync;
    private readonly Func<bool> _confirmRestart;
    private readonly Action _syncTgProxy;
    private readonly Func<IReadOnlyList<UserRuleEntry>, IReadOnlyList<UserRuleEntry>, bool> _syncRoutePins;
    private readonly Action<ConfigSnapshot> _syncLiveShield;
    private readonly TimeSpan _successHold;

    private readonly object _gate = new();
    private readonly object _ioLock = new();

    private sealed record ExternalChangeRecord(PendingChange Change, long Epoch);

    private ConfigSnapshot? _baseline;
    private PendingWidgetPhase _phase = PendingWidgetPhase.Hidden;
    private IReadOnlyList<PendingChange> _fileChanges = [];
    private readonly List<ExternalChangeRecord> _externalChanges = [];
    private IReadOnlyList<PendingChange> _changes = [];
    private IReadOnlyList<PendingChangeGroup> _groups = [];
    private string _restartStageText = "Перезапуск…";
    private (DateTime WriteUtc, long Length) _lastSettingsStamp;
    private (DateTime WriteUtc, long Length) _lastRulesStamp;
    private (DateTime WriteUtc, long Length) _lastProfilesStamp;
    private int _successHoldGen;
    private long _restartEpoch;
    private bool _baselineUpdatedDuringRestart;
    private bool _engineRestartInFlight;
    private int _refreshScheduled;
    private int _refreshForce;
    private int _restartClaimed;

    public readonly record struct ViewSnapshot(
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
            static () => EngineHostHooks.ConfirmRestart(),
            EngineControl.SyncTelegramProxy,
            TimeSpan.FromMilliseconds(1500),
            subscribeEnginePhases: true,
            syncRoutePins: DefaultSyncRoutePins,
            syncLiveShield: DefaultSyncLiveShield,
            profilesDir: NetworkProfileStore.DefaultDirectory)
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
        bool subscribeEnginePhases = false,
        Func<IReadOnlyList<UserRuleEntry>, IReadOnlyList<UserRuleEntry>, bool>? syncRoutePins = null,
        Action<ConfigSnapshot>? syncLiveShield = null,
        string? profilesDir = null)
        : this(
            settingsPath,
            userRulesPath,
            snapshotPath,
            liveSupervisorPid,
            (_, ct) => restartAsync(ct),
            confirmRestart,
            syncTgProxy,
            successHold,
            subscribeEnginePhases,
            syncRoutePins,
            syncLiveShield,
            profilesDir)
    {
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
        bool subscribeEnginePhases = false,
        Func<IReadOnlyList<UserRuleEntry>, IReadOnlyList<UserRuleEntry>, bool>? syncRoutePins = null,
        Action<ConfigSnapshot>? syncLiveShield = null,
        string? profilesDir = null)
    {
        _settingsPath = settingsPath;
        _userRulesPath = userRulesPath;
        _snapshotPath = snapshotPath;
        _profilesDir = profilesDir;
        _liveSupervisorPid = liveSupervisorPid;
        _restartAsync = restartWithSnapshotAsync;
        _confirmRestart = confirmRestart ?? (() => true);
        _syncTgProxy = syncTgProxy ?? (() => { });
        _syncRoutePins = syncRoutePins ?? ((_, _) => true);
        _syncLiveShield = syncLiveShield ?? (_ => { });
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
    public ViewSnapshot GetViewSnapshot()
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
            else if (ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, pid, _profilesDir) is { } current)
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

            // Внешние уведомления (моды, подписки, пины hosts и т. д.), пришедшие ДО старта
            // перезапуска, уже применены новым супервизором; пришедшие ВО ВРЕМЯ перезапуска
            // имеют Epoch == _restartEpoch и сохраняются, чтобы снова появиться после выхода.
            if (_phase == PendingWidgetPhase.Restarting || _engineRestartInFlight)
                _externalChanges.RemoveAll(e => e.Epoch < _restartEpoch);
            else
                _externalChanges.Clear();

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

    /// <summary>
    /// Возвращает настройки, из которых можно безопасно применять <see cref="AppSettings.AdapterDns"/>
    /// при запуске окна: если движки уже работают и смена DNS адаптеров (или основного резолвера при
    /// режиме <see cref="AdapterDnsMode.Resolver"/>) ещё ждёт перезапуска в виджете, берётся база
    /// запущенных движков, а не черновик с диска.
    /// </summary>
    public AppSettings? EffectiveAdapterDnsSettings(AppSettings? startupSettings)
    {
        if (startupSettings is null)
            return null;

        lock (_gate)
        {
            if (_baseline is null)
                return startupSettings;

            bool adapterPending = _changes.Any(c =>
                string.Equals(c.Key, "dns.adapter", StringComparison.Ordinal)
                || (startupSettings.AdapterDns == AdapterDnsMode.Resolver
                    && string.Equals(c.Key, "dns.server", StringComparison.Ordinal)));

            return adapterPending ? _baseline.Settings : startupSettings;
        }
    }

    /// <summary>
    /// Уведомление от <see cref="EngineControl.RestartAsync"/> о начале перезапуска из любого места
    /// («Главная», трей, тост, MCP, автонастройка): переводит видимый виджет в <c>Restarting</c>
    /// и защищает от ложного сброса по 2-секундному опросу в паузе стоп → старт.
    /// </summary>
    public void OnExternalRestartStarted()
    {
        bool changed = false;
        lock (_gate)
        {
            if (!_engineRestartInFlight && Volatile.Read(ref _restartClaimed) == 0)
                _restartEpoch++;

            _engineRestartInFlight = true;

            if (Volatile.Read(ref _restartClaimed) == 0
                && (_phase == PendingWidgetPhase.Dirty || _changes.Count > 0))
            {
                _phase = PendingWidgetPhase.Restarting;
                _restartStageText = "Останавливаю…";
                _baselineUpdatedDuringRestart = false;
                changed = true;
            }
        }

        if (changed)
            RaiseStateChanged();
    }

    /// <summary>Уведомление о завершении перезапуска движков в <see cref="EngineControl.RestartAsync"/>.</summary>
    public void OnExternalRestartFinished(bool ok)
    {
        bool ownedByWidget = Volatile.Read(ref _restartClaimed) != 0;
        bool wasRestarting = false;
        int holdGen = 0;

        lock (_gate)
        {
            _engineRestartInFlight = false;

            if (ownedByWidget)
                return;

            wasRestarting = _phase == PendingWidgetPhase.Restarting;
            if (wasRestarting)
            {
                if (ok)
                {
                    _externalChanges.RemoveAll(e => e.Epoch < _restartEpoch);
                    _fileChanges = [];
                    _phase = PendingWidgetPhase.Success;
                    holdGen = ++_successHoldGen;
                    _restartStageText = "Применено";
                    _changes = [];
                    _groups = [];
                }
                else
                {
                    _changes = MergeChanges(_fileChanges, _externalChanges);
                    _groups = PendingChangesDiff.Group(_changes);
                    _phase = _changes.Count > 0 ? PendingWidgetPhase.Dirty : PendingWidgetPhase.Hidden;
                    _restartStageText = string.Empty;
                }
            }
        }

        if (!wasRestarting)
        {
            ScheduleRefresh(force: true);
            return;
        }

        if (!ok)
        {
            RaiseStateChanged();
            ScheduleRefresh(force: true);
            return;
        }

        SettingHintsStale?.Invoke();
        RaiseStateChanged();
        _ = CompleteExternalSuccessHoldAsync(holdGen);
    }

    private async Task CompleteExternalSuccessHoldAsync(int holdGen)
    {
        try
        {
            await Task.Delay(_successHold).ConfigureAwait(false);
        }
        catch (Exception)
        {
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

        if (hiddenNoUi)
            Refresh(force: true);
    }

    /// <summary>Сбрасывает базу при остановке движков: перезапускать больше нечего.</summary>
    public void OnEnginesStopped(bool explicitStop = false)
    {
        lock (_gate)
        {
            // Во время перезапуска (из виджета или снаружи) опрос не должен сбрасывать базу
            // в трёхсекундной паузе между остановкой и стартом; явный StopAsync сбрасывает всегда.
            if (!explicitStop && (_phase == PendingWidgetPhase.Restarting || _engineRestartInFlight))
                return;

            if (explicitStop)
                _engineRestartInFlight = false;
        }

        ConfigSnapshot.Clear(_snapshotPath);

        bool changed = false;
        lock (_gate)
        {
            bool hadState = _baseline is not null || _changes.Count > 0 || _externalChanges.Count > 0;
            _baseline = null;
            _fileChanges = [];
            _externalChanges.Clear();
            _changes = [];
            _groups = [];
            _successHoldGen++;

            if (_phase is PendingWidgetPhase.Dirty or PendingWidgetPhase.Success or PendingWidgetPhase.Restarting)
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

    /// <summary>
    /// Регистрирует внешнее изменение (мод, подписки, пины hosts, модуль пресета,
    /// фоновое автообучение), которое не попадает в diff <c>netzapret.json</c>/<c>rules.user.yaml</c>,
    /// чтобы показать его в виджете «Неприменённые изменения» слева.
    /// </summary>
    /// <remarks>
    /// При остановленных движках ничего не записывает (перезапускать нечего).
    /// При повторном переключении по тому же <paramref name="key"/> обратно к исходному
    /// <paramref name="oldValue"/> запись автоматически снимается, как у обычных настроек.
    /// </remarks>
    public void RecordExternalChange(
        string key,
        string category,
        string label,
        string oldValue,
        string newValue)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(label))
            return;

        var normKey = key.Trim();
        var normCategory = string.IsNullOrWhiteSpace(category) ? PendingChangesDiff.CategoryOther : category.Trim();
        var normLabel = label.Trim();
        var normOld = oldValue?.Trim() ?? string.Empty;
        var normNew = newValue?.Trim() ?? string.Empty;

        bool restartActive;
        lock (_gate)
            restartActive = _phase == PendingWidgetPhase.Restarting || _engineRestartInFlight;

        if (!restartActive && _liveSupervisorPid() is null)
            return;

        bool changed = false;
        bool hintsStale = false;
        bool needsBaseline = false;

        lock (_gate)
        {
            bool inRestartOrSuccess = _phase is PendingWidgetPhase.Restarting or PendingWidgetPhase.Success || _engineRestartInFlight;
            long epoch = _restartEpoch;

            int existingIdx = _externalChanges.FindIndex(e =>
                e.Epoch == epoch && string.Equals(e.Change.Key, normKey, StringComparison.OrdinalIgnoreCase));

            if (existingIdx >= 0)
            {
                var prev = _externalChanges[existingIdx].Change;
                if (!string.IsNullOrEmpty(prev.OldValue)
                    && string.Equals(prev.OldValue, normNew, StringComparison.Ordinal))
                {
                    // Переключили обратно к состоянию до правок — снимаем пункт автоматически.
                    _externalChanges.RemoveAt(existingIdx);
                    hintsStale = true;
                }
                else
                {
                    var effectiveOld = !string.IsNullOrEmpty(prev.OldValue) ? prev.OldValue : normOld;
                    _externalChanges[existingIdx] = new ExternalChangeRecord(
                        new PendingChange(normKey, normCategory, normLabel, effectiveOld, normNew, CanRevert: false),
                        epoch);
                }
            }
            else
            {
                _externalChanges.Add(new ExternalChangeRecord(
                    new PendingChange(normKey, normCategory, normLabel, normOld, normNew, CanRevert: false),
                    epoch));
            }

            if (inRestartOrSuccess)
                return;

            var merged = MergeChanges(_fileChanges, _externalChanges);
            bool listChanged = !DiffEquals(_changes, merged);
            _changes = merged;
            _groups = PendingChangesDiff.Group(merged);

            var prevPhase = _phase;
            if (merged.Count > 0)
                _phase = PendingWidgetPhase.Dirty;
            else if (_phase == PendingWidgetPhase.Dirty)
                _phase = PendingWidgetPhase.Exiting;

            changed = listChanged || _phase != prevPhase;
            needsBaseline = _baseline is null;
        }

        if (hintsStale)
            SettingHintsStale?.Invoke();

        if (changed)
            RaiseStateChanged();

        if (needsBaseline)
            ScheduleRefresh(force: true);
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
            if (_phase is PendingWidgetPhase.Restarting or PendingWidgetPhase.Success || _engineRestartInFlight)
                return;
        }

        var pid = _liveSupervisorPid();
        if (pid is null)
        {
            bool hadState;
            lock (_gate)
            {
                if (_phase is PendingWidgetPhase.Restarting or PendingWidgetPhase.Success || _engineRestartInFlight)
                    return;
                hadState = _baseline is not null || _changes.Count > 0 || _externalChanges.Count > 0 || _phase == PendingWidgetPhase.Dirty;
            }

            if (hadState)
                OnEnginesStopped();
            return;
        }

        ConfigSnapshot? baseline;
        lock (_gate)
        {
            if (_phase is PendingWidgetPhase.Restarting or PendingWidgetPhase.Success || _engineRestartInFlight)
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
                    : ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, pid, _profilesDir);
            }

            if (fresh is null)
                return;

            lock (_gate)
            {
                if (_phase is PendingWidgetPhase.Restarting or PendingWidgetPhase.Success)
                    return;

                if (pidChanged)
                    _externalChanges.Clear();

                if (pidChanged || _baseline is null)
                    _baseline = fresh;
                baseline = _baseline;
            }
        }

        var settingsStamp = FileStamp(_settingsPath);
        var rulesStamp = FileStamp(_userRulesPath);
        var profilesStamp = _profilesDir is null ? default : FileStamp(NetworkProfileStore.IndexPath(_profilesDir));

        if (!force)
        {
            lock (_gate)
            {
                if (settingsStamp == _lastSettingsStamp
                    && rulesStamp == _lastRulesStamp
                    && profilesStamp == _lastProfilesStamp)
                {
                    return;
                }
            }
        }

        // При временной блокировке файла на диске TryCaptureFromDisk возвращает null:
        // оставляем предыдущий diff без ложного сброса к AppSettings.Fresh (аудит 18.12 п. 3.4).
        ConfigSnapshot? pending;
        lock (_ioLock)
            pending = ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, pid, _profilesDir);

        if (pending is null)
            return;

        var fileDiff = PendingChangesDiff.Compute(baseline, pending, FormatDnsName);

        bool changed = false;
        bool hintsStale = false;
        lock (_gate)
        {
            if (_phase is PendingWidgetPhase.Restarting or PendingWidgetPhase.Success)
                return;

            _lastSettingsStamp = settingsStamp;
            _lastRulesStamp = rulesStamp;
            _lastProfilesStamp = profilesStamp;

            _fileChanges = fileDiff;
            var merged = MergeChanges(_fileChanges, _externalChanges);
            var groups = PendingChangesDiff.Group(merged);

            bool keyRemoved = false;
            if (_changes.Count > 0)
            {
                foreach (var prev in _changes)
                {
                    if (!merged.Any(n => string.Equals(n.Key, prev.Key, StringComparison.Ordinal)))
                    {
                        keyRemoved = true;
                        break;
                    }
                }
            }

            hintsStale = keyRemoved || (force && merged.Count == 0);

            bool listChanged = !DiffEquals(_changes, merged);
            _changes = merged;
            _groups = groups;

            var prevPhase = _phase;
            if (merged.Count > 0)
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
        bool touchTgProxy;
        lock (_gate)
        {
            if (_phase == PendingWidgetPhase.Restarting || _baseline is null)
                return false;

            // Внешние и неоткатываемые пункты (CanRevert = false) не откатываем и диск не трогаем.
            var target = _changes.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.Ordinal));
            if (target is { CanRevert: false })
                return false;

            baseline = _baseline;
            touchTgProxy = key.StartsWith("tgproxy.", StringComparison.Ordinal)
                || (string.Equals(key, PendingChangesDiff.ActiveProfileKey, StringComparison.Ordinal)
                    && _fileChanges.Any(c => c.Key.StartsWith("tgproxy.", StringComparison.Ordinal)));
        }

        bool syncShield = false;
        bool profileReverted = false;

        lock (_ioLock)
        {
            var current = ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, baseline.SupervisorProcessId, _profilesDir);
            if (current is null)
                return false;

            var reverted = PendingChangesDiff.RevertOne(baseline, current, key);
            if (!RulesSequenceEqual(current.UserRules, reverted.UserRules))
            {
                if (!_syncRoutePins(current.UserRules, reverted.UserRules))
                    return false;

                syncShield = TouchesShieldOrPins(current.UserRules, reverted.UserRules);
            }

            profileReverted = PersistChangedFiles(current, reverted);
        }

        if (syncShield)
            _syncLiveShield(baseline);

        if (touchTgProxy)
            _syncTgProxy();

        if (profileReverted)
        {
            EngineHostHooks.NotifyProfileReverted();
        }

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

            if (!_fileChanges.Any(c => c.CanRevert))
                return false;

            baseline = _baseline;
            touchTgProxy = _fileChanges.Any(c => c.Key.StartsWith("tgproxy.", StringComparison.Ordinal));
        }

        bool syncShield = false;
        bool profileReverted = false;
        lock (_ioLock)
        {
            var current = ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, baseline.SupervisorProcessId, _profilesDir);
            if (current is null)
                return false;

            var reverted = PendingChangesDiff.RevertAll(baseline, current);
            if (!RulesSequenceEqual(current.UserRules, reverted.UserRules))
            {
                if (!_syncRoutePins(current.UserRules, reverted.UserRules))
                    return false;

                syncShield = TouchesShieldOrPins(current.UserRules, reverted.UserRules);
            }

            profileReverted = PersistChangedFiles(current, reverted);
        }

        if (syncShield)
            _syncLiveShield(baseline);

        if (touchTgProxy)
            _syncTgProxy();

        if (profileReverted)
        {
            EngineHostHooks.NotifyProfileReverted();
        }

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
                if (_phase == PendingWidgetPhase.Restarting || _engineRestartInFlight)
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
                _restartEpoch++;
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
                    _changes = MergeChanges(_fileChanges, _externalChanges);
                    _groups = PendingChangesDiff.Group(_changes);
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
                        applied = ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, livePid, _profilesDir);
            }

            lock (_gate)
            {
                // Повторно проверяем флаг под замком: если OnEnginesStarted успел прийти
                // в окно между первой проверкой и этим блоком, не перезаписываем его базу.
                if (!_baselineUpdatedDuringRestart && applied is not null)
                    _baseline = applied;

                _externalChanges.RemoveAll(e => e.Epoch < _restartEpoch);
                _fileChanges = [];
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

    private bool PersistChangedFiles(ConfigSnapshot before, ConfigSnapshot after)
    {
        if (before.Settings != after.Settings)
            after.Settings.Save(_settingsPath);

        if (!RulesSequenceEqual(before.UserRules, after.UserRules))
        {
            var file = UserRulesFile.Empty(_userRulesPath);
            file.ReplaceAll(after.UserRules);
            file.Save();
        }

        if (_profilesDir is not null
            && !string.Equals(before.ActiveProfileId, after.ActiveProfileId, StringComparison.OrdinalIgnoreCase))
        {
            return NetworkProfileStore.RestoreActiveIdWithoutSavingCurrent(
                after.ActiveProfileId ?? NetworkProfileStore.DefaultId,
                _profilesDir);
        }

        return false;
    }

    private static bool RulesSequenceEqual(IReadOnlyList<UserRuleEntry> a, IReadOnlyList<UserRuleEntry> b)
    {
        if (a.Count != b.Count)
            return false;

        for (int i = 0; i < a.Count; i++)
        {
            if (!RuleEntryEqual(a[i], b[i]))
                return false;
        }
        return true;
    }

    private static bool RuleEntryEqual(UserRuleEntry a, UserRuleEntry b) =>
        a.Match == b.Match
        && string.Equals(a.Value, b.Value, StringComparison.Ordinal)
        && a.Mode == b.Mode
        && a.Off == b.Off
        && a.Enabled == b.Enabled
        && string.Equals(a.Recipe, b.Recipe, StringComparison.Ordinal)
        && string.Equals(a.UdpRecipe, b.UdpRecipe, StringComparison.Ordinal)
        && string.Equals(a.Server, b.Server, StringComparison.Ordinal)
        && string.Equals(a.Dns, b.Dns, StringComparison.Ordinal)
        && a.Special == b.Special
        && string.Equals(a.Pin, b.Pin, StringComparison.Ordinal)
        && PendingChangesDiff.PinHostsEqual(a.PinHosts, b.PinHosts);

    private static string RuleLookupKey(UserRuleEntry entry) =>
        $"{entry.Match}|{entry.Value.Trim().Replace('\\', '/').ToLowerInvariant()}";

    private static bool HasHostsPin(UserRuleEntry? entry) =>
        entry is { Enabled: true, Off: false, Special: RouteSpecial.ServicePin or RouteSpecial.RelayPin };

    private static bool PinSpecEqual(UserRuleEntry? a, UserRuleEntry? b)
    {
        bool pinA = HasHostsPin(a);
        bool pinB = HasHostsPin(b);
        if (!pinA && !pinB)
            return true;
        if (pinA != pinB || a is null || b is null)
            return false;

        return a.Special == b.Special
            && string.Equals(a.Pin?.Trim() ?? string.Empty, b.Pin?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            && PendingChangesDiff.PinHostsEqual(a.PinHosts, b.PinHosts);
    }

    private static bool TouchesShieldOrPins(IReadOnlyList<UserRuleEntry> before, IReadOnlyList<UserRuleEntry> after)
    {
        var mapA = new Dictionary<string, UserRuleEntry>(StringComparer.Ordinal);
        foreach (var e in before)
            mapA[RuleLookupKey(e)] = e;

        var mapB = new Dictionary<string, UserRuleEntry>(StringComparer.Ordinal);
        foreach (var e in after)
            mapB[RuleLookupKey(e)] = e;

        foreach (var key in mapA.Keys.Union(mapB.Keys, StringComparer.Ordinal))
        {
            mapA.TryGetValue(key, out var a);
            mapB.TryGetValue(key, out var b);

            if (a is not null && b is not null && RuleEntryEqual(a, b))
                continue;

            if (HasHostsPin(a) || HasHostsPin(b)
                || a is { Enabled: true, Off: false, Mode: RoutingMode.Direct }
                || b is { Enabled: true, Off: false, Mode: RoutingMode.Direct })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Синхронизирует пины особых маршрутов в <c>hosts</c> при откате правила из виджета:
    /// снимает пины откатываемых правил и возвращает прежние пины базы. При ошибке прав
    /// или откате <c>hosts</c> защитником возвращает <c>false</c>, чтобы не рассогласовать
    /// <c>rules.user.yaml</c> с системным <c>hosts</c>.
    /// </summary>
    private static bool DefaultSyncRoutePins(IReadOnlyList<UserRuleEntry> before, IReadOnlyList<UserRuleEntry> after)
    {
        var mapA = new Dictionary<string, UserRuleEntry>(StringComparer.Ordinal);
        foreach (var e in before)
            mapA[RuleLookupKey(e)] = e;

        var mapB = new Dictionary<string, UserRuleEntry>(StringComparer.Ordinal);
        foreach (var e in after)
            mapB[RuleLookupKey(e)] = e;

        var changed = new List<(UserRuleEntry? Old, UserRuleEntry? Next)>();
        foreach (var key in mapA.Keys.Union(mapB.Keys, StringComparer.Ordinal))
        {
            mapA.TryGetValue(key, out var oldEntry);
            mapB.TryGetValue(key, out var nextEntry);

            if (!PinSpecEqual(oldEntry, nextEntry))
                changed.Add((oldEntry, nextEntry));
        }

        if (changed.Count == 0)
            return true;

        try
        {
            bool needsApply = changed.Any(p => HasHostsPin(p.Next));
            bool hasIpV6 = needsApply && HostsEditor.HasIpV6Async(CancellationToken.None).GetAwaiter().GetResult();
            bool flushed = false;

            foreach (var (oldEntry, nextEntry) in changed)
            {
                if (HasHostsPin(oldEntry))
                {
                    if (RoutePins.Remove(oldEntry!).Count > 0)
                        flushed = true;
                }

                if (HasHostsPin(nextEntry))
                {
                    var applied = RoutePins.Apply(nextEntry!, hasIpV6);
                    if (applied?.Reverted is { } reverted)
                    {
                        SupervisorJournal.Write("маршруты", $"откат пина в hosts сорвался — {reverted}");
                        if (HasHostsPin(oldEntry))
                        {
                            try { RoutePins.Apply(oldEntry!, hasIpV6); }
                            catch (Exception) { }
                        }
                        return false;
                    }

                    if (applied is not null)
                        flushed = true;
                }
            }

            if (flushed)
                _ = HostsEditor.FlushDnsAsync();

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            SupervisorJournal.Write("маршруты", "откат пина в hosts не удался: " + ex.GetBaseException().Message);
            return false;
        }
    }

    private static void DefaultSyncLiveShield(ConfigSnapshot baseline)
    {
        try
        {
            var result = ShieldSync.RebuildForSnapshot(baseline.Settings, baseline.UserRules);
            if (result.Updated)
            {
                SupervisorJournal.Write("маршруты",
                    $"живой щит синхронизирован после отката (убрано {result.RemovedNames.Count}, добавлено {result.AddedNames.Count})");
            }
        }
        catch (Exception ex)
        {
            SupervisorJournal.Write("маршруты", "живой щит после отката не обновился: " + ex.GetBaseException().Message);
        }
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
            return ConfigSnapshot.TryCaptureFromDisk(_settingsPath, _userRulesPath, supervisorProcessId: null, _profilesDir);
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

    private static IReadOnlyList<PendingChange> MergeChanges(
        IReadOnlyList<PendingChange> fileChanges,
        List<ExternalChangeRecord> externalChanges)
    {
        if (externalChanges.Count == 0)
            return fileChanges;

        var merged = new List<PendingChange>(fileChanges.Count + externalChanges.Count);
        merged.AddRange(fileChanges);
        foreach (var ext in externalChanges)
            merged.Add(ext.Change);
        return merged;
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

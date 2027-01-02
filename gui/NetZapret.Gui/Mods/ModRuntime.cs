using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Windows;
using System.Windows.Controls;
using NetZapret.Core;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Core.Updates;
using NetZapret.ModApi;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Mods;

/// <summary>Вкладка в боковом меню, зарегистрированная работающим модом.</summary>
internal sealed record RegisteredModTab(
    string ModId,
    string ModName,
    string TabId,
    string SectionKey,
    string Title,
    ModIcon Icon,
    ModTabPlacement? Placement,
    string? Tooltip,
    Func<FrameworkElement> CreateView)
{
    public bool BadgeShown { get; set; }
}

/// <summary>Кнопка мода в боковом меню.</summary>
internal sealed record RegisteredRailButton(string ModId, string ModName, ModRailButton Button);

/// <summary>Плитка быстрого действия мода на «Главной».</summary>
internal sealed record RegisteredHomeAction(string ModId, string ModName, ModHomeAction Action);

/// <summary>Пункт меню мода в трее.</summary>
internal sealed record RegisteredTrayItem(string ModId, string ModName, ModTrayItem Item, ModIcon? FallbackIcon = null);

/// <summary>Задача мода в поиске Ctrl+K.</summary>
internal sealed record RegisteredSearchTask(string ModId, string ModName, ModSearchTask Task, ModIcon? FallbackIcon = null);

/// <summary>Регистрация проверки мода в «Диагностике».</summary>
internal sealed record RegisteredDoctorCheck(string ModId, string ModName, string SectionTitle, Func<IReadOnlyList<ModDoctorItem>> Run);

/// <summary>Регистрация действия автоматизации мода (доступно из MCP-мода).</summary>
internal sealed record RegisteredAutomationAction(string ModId, string ModName, ModAutomationAction Action);

/// <summary>Состояние одного установленного мода в текущем запуске программы.</summary>
internal sealed record ModEntryState
{
    public required InstalledMod Installed { get; init; }

    public required ModTrust Trust { get; init; }

    public required bool Enabled { get; init; }

    public required bool HashTrusted { get; init; }

    /// <summary>Сборка этого мода была загружена в память текущего процесса.</summary>
    public required bool LoadedInMemory { get; init; }

    /// <summary>Мод сейчас активен (прошёл Initialize или включён как контентный).</summary>
    public required bool Active { get; init; }

    public required bool HasSettingsView { get; init; }

    public required bool PendingDelete { get; init; }

    public required bool PendingInstall { get; init; }

    /// <summary>Причина, по которой отложенное обновление/удаление не удалось применить при старте.</summary>
    public string? PendingError { get; init; }

    public string? RuntimeError { get; init; }

    public IReadOnlyList<RegisteredModTab> Tabs { get; init; } = [];

    /// <summary>Основная иконка, зарегистрированная работающим модом (вкладка, кнопка меню или плитка).</summary>
    public ModIcon? PrimaryIcon { get; init; }
}

/// <summary>Итог попытки включить мод.</summary>
internal sealed record ModToggleResult(bool Ok, bool NeedsConfirmation, string Message);

/// <summary>Структурированное уведомление мода о необходимости перезапустить движки.</summary>
internal readonly record struct ModRestartNotice(
    string Key,
    string Label,
    string OldValue,
    string NewValue,
    string BalloonTitle);

/// <summary>
/// Загрузчик и менеджер жизненного цикла модов NetZapret.
/// </summary>
/// <remarks>
/// <para>
/// Живёт на уровне приложения (<see cref="Current"/>), а не окна: главное окно
/// через минуту в трее закрывается и пересоздаётся заново, а загруженные моды
/// остаются в работе и их вкладки, кнопки, пункты трея, задачи поиска и хуки
/// движков подставляются автоматически.
/// </para>
/// <para>
/// Каждый вызов стороннего кода обёрнут в <c>try/catch</c>: сбой одного мода
/// помечает его ошибкой и не роняет окно или сборку конфигов.
/// </para>
/// </remarks>
internal sealed class ModRuntime
{
    /// <summary>Ключ запуска без загрузки модов (безопасный режим).</summary>
    public const string NoModsSwitch = EngineModBridge.NoModsSwitch;

    /// <summary>Значок вкладки мода по умолчанию (знак пазла из Segoe Fluent/MDL2).</summary>
    public const string DefaultModGlyph = "\uEA86";

    private readonly string _modsDirectory;
    private readonly string _statePath;
    private readonly string _crashLockPath;
    private readonly string _stagingRoot;
    private readonly string _stagedServicesPath;
    private readonly Action<string> _log;
    private readonly Action<string>? _openSection;
    private readonly Action<string>? _offerRestart;
    private readonly Action<ModRestartNotice>? _offerRestartNotice;
    private readonly Func<bool> _isDarkTheme;

    private readonly object _loadedSync = new();
    private readonly object _lifecycleSync = new();
    private readonly Dictionary<string, LoadedMod> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _pendingFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<ModAutomationHost> _automation;
    private IReadOnlyList<ModEntryState> _entries = [];
    private bool _prepared;

    public ModRuntime(
        string? modsDirectory = null,
        string? statePath = null,
        string? crashLockPath = null,
        string? stagingRoot = null,
        Action<string>? log = null,
        Action<string>? openSection = null,
        Func<bool>? isDarkTheme = null,
        Action<string>? offerRestart = null,
        string? stagedServicesPath = null,
        Action<ModRestartNotice>? offerRestartNotice = null)
    {
        _modsDirectory = Path.GetFullPath(modsDirectory ?? ModDiscovery.DefaultDirectory);
        _statePath = Path.GetFullPath(statePath ?? ModsState.DefaultPath);
        _crashLockPath = Path.GetFullPath(crashLockPath ?? ModCrashGuard.DefaultLockPath);
        _stagingRoot = Path.GetFullPath(stagingRoot ?? ModInstaller.StagingRoot);
        _stagedServicesPath = Path.GetFullPath(stagedServicesPath ?? SupervisorModHost.StagedServicesPath);
        _log = log ?? (msg => Journal.Write("моды", msg));
        _openSection = openSection;
        _offerRestart = offerRestart;
        _offerRestartNotice = offerRestartNotice;
        _isDarkTheme = isDarkTheme ?? (() => Themes.IsDark);
        _automation = new Lazy<ModAutomationHost>(() => new ModAutomationHost(_log));
    }

    static ModRuntime()
    {
        ModUiBridge.Install();
        ModContent.HasTunnelExitCallback = () => Current.HasActiveTunnelExits();
    }

    /// <summary>Общий экземпляр для приложения NetZapret.</summary>
    public static ModRuntime Current { get; private set; } = new();

    /// <summary>Заменяет общий экземпляр при запуске приложения (с привязкой к окну).</summary>
    internal static void AttachApplicationHost(
        Action<string> openSection,
        Action<ModRestartNotice> offerRestartNotice)
    {
        GuiEngineModBridge.Install();
        Current = new ModRuntime(openSection: openSection, offerRestartNotice: offerRestartNotice);
    }

    /// <summary>Временно подменяет <see cref="Current"/> в тестах и возвращает прежний экземпляр.</summary>
    internal static ModRuntime ReplaceCurrent(ModRuntime next)
    {
        GuiEngineModBridge.Install();
        var previous = Current;
        Current = next;
        return previous;
    }

    /// <summary>Подключает экземпляр <see cref="IMod"/> напрямую в памяти для модульных тестов.</summary>
    internal void LoadInProcessForTest(string modId, string modDir, IMod instance)
    {
        var dataDir = Path.Combine(modDir, "data");
        Directory.CreateDirectory(dataDir);

        var manifest = new ModManifest
        {
            Id = modId,
            Name = modId,
            Version = "1.0.0",
            Author = "Test",
            ApiVersion = ModApiVersion.Current,
        };
        var installed = new InstalledMod
        {
            FolderName = modId,
            Directory = modDir,
            Manifest = manifest,
        };

        var loaded = new LoadedMod(null, instance.GetType()) { ModId = modId };
        var context = new ModHostContext(this, installed, loaded);
        loaded.Context = context;
        loaded.Instance = instance;

        lock (_loadedSync)
            _loaded[modId] = loaded;

        instance.Initialize(context);

        lock (_loadedSync)
            loaded.Active = true;

        SyncStagedSupervisorServices();
    }

    /// <summary>Работаем в безопасном режиме — моды не загружались.</summary>
    public bool SafeMode { get; private set; }

    /// <summary>Идентификатор мода, на загрузке которого аварийно прервался прошлый запуск.</summary>
    public string? CrashCulprit { get; private set; }

    /// <summary>Есть выгруженные/удалённые/обновлённые моды, требующие перезапуска окна.</summary>
    public bool RestartRecommended { get; private set; }

    private string? _lastStagedServicesSha256;

    /// <summary>SHA-256 последнего записанного <c>mods-services.json</c> для передачи супервизору.</summary>
    public string? LastStagedServicesSha256
    {
        get
        {
            lock (_stagedSync)
                return _lastStagedServicesSha256;
        }
        private set
        {
            lock (_stagedSync)
                _lastStagedServicesSha256 = value;
        }
    }

    public string ModsDirectory => _modsDirectory;

    public string StatePath => _statePath;

    public string StagingRoot => _stagingRoot;

    /// <summary>Все установленные моды и их текущее состояние.</summary>
    public IReadOnlyList<ModEntryState> Entries => _entries;

    /// <summary>Все вкладки, зарегистрированные активными модами.</summary>
    public IReadOnlyList<RegisteredModTab> ActiveTabs
    {
        get
        {
            lock (_loadedSync)
                return _loaded.Values.Where(l => l.Active).SelectMany(l => l.Tabs).ToList();
        }
    }

    /// <summary>Все кнопки бокового меню, зарегистрированные активными модами.</summary>
    public IReadOnlyList<RegisteredRailButton> ActiveRailButtons
    {
        get
        {
            lock (_loadedSync)
                return _loaded.Values.Where(l => l.Active).SelectMany(l => l.RailButtons).ToList();
        }
    }

    /// <summary>Все действия автоматизации, зарегистрированные активными модами (для MCP и др.).</summary>
    public IReadOnlyList<RegisteredAutomationAction> ActiveAutomationActions
    {
        get
        {
            lock (_loadedSync)
                return _loaded.Values.Where(l => l.Active).SelectMany(l => l.AutomationActions).ToList();
        }
    }

    /// <summary>Вызывает зарегистрированное действие автоматизации активного мода с изоляцией исключений.</summary>
    public async Task<ModAutomationActionResult> InvokeAutomationActionAsync(
        string modId,
        string actionId,
        IReadOnlyDictionary<string, string?> arguments,
        CancellationToken cancellationToken)
    {
        RegisteredAutomationAction? found;
        lock (_loadedSync)
        {
            found = _loaded.Values
                .Where(l => l.Active)
                .SelectMany(l => l.AutomationActions)
                .FirstOrDefault(a =>
                    string.Equals(a.ModId, modId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(a.Action.Id, actionId, StringComparison.OrdinalIgnoreCase));
        }

        if (found is null)
            return new ModAutomationActionResult(false, $"Действие «{modId}:{actionId}» не найдено среди активных модов.");

        try
        {
            var safeArgs = arguments ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var res = await found.Action.Execute(safeArgs, cancellationToken).ConfigureAwait(false);
            return res with
            {
                Message = LogSecrets.Scrub(res.Message ?? string.Empty),
                DataJson = res.DataJson is null ? null : LogSecrets.Scrub(res.DataJson),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var msg = LogSecrets.Scrub(ex.GetBaseException().Message);
            _log($"ошибка действия автоматизации «{modId}:{actionId}»: {msg}");
            return new ModAutomationActionResult(false, "Ошибка действия мода: " + msg);
        }
    }

    /// <summary>Все плитки быстрых действий на «Главной» от активных модов.</summary>
    public IReadOnlyList<RegisteredHomeAction> ActiveHomeActions
    {
        get
        {
            lock (_loadedSync)
                return _loaded.Values.Where(l => l.Active).SelectMany(l => l.HomeActions).ToList();
        }
    }

    /// <summary>Все пункты меню трея от активных модов.</summary>
    public IReadOnlyList<RegisteredTrayItem> ActiveTrayItems
    {
        get
        {
            lock (_loadedSync)
            {
                var result = new List<RegisteredTrayItem>();
                foreach (var loaded in _loaded.Values)
                {
                    if (!loaded.Active || loaded.TrayItems.Count == 0)
                        continue;

                    var fallback = loaded.Tabs.FirstOrDefault()?.Icon
                        ?? loaded.RailButtons.FirstOrDefault()?.Button.Icon
                        ?? loaded.HomeActions.FirstOrDefault()?.Action.Icon
                        ?? loaded.Context?.ManifestIcon;

                    foreach (var reg in loaded.TrayItems)
                    {
                        result.Add(reg.Item.Icon is null && fallback is not null
                            ? reg with { FallbackIcon = fallback }
                            : reg);
                    }
                }

                return result;
            }
        }
    }

    /// <summary>Все задачи поиска Ctrl+K от активных модов.</summary>
    public IReadOnlyList<RegisteredSearchTask> ActiveSearchTasks
    {
        get
        {
            lock (_loadedSync)
            {
                var result = new List<RegisteredSearchTask>();
                foreach (var loaded in _loaded.Values)
                {
                    if (!loaded.Active || loaded.SearchTasks.Count == 0)
                        continue;

                    var fallback = loaded.Tabs.FirstOrDefault()?.Icon
                        ?? loaded.RailButtons.FirstOrDefault()?.Button.Icon
                        ?? loaded.HomeActions.FirstOrDefault()?.Action.Icon
                        ?? loaded.Context?.ManifestIcon;

                    foreach (var reg in loaded.SearchTasks)
                    {
                        result.Add(reg.Task.Icon is null && fallback is not null
                            ? reg with { FallbackIcon = fallback }
                            : reg);
                    }
                }

                return result;
            }
        }
    }

    /// <summary>Срабатывает при изменении списка модов, их состояния, быстрых действий или вкладок.</summary>
    public event Action? Changed;

    /// <summary>Срабатывает, когда нужно перестроить вкладки и кнопки модов в меню окна.</summary>
    public event Action? TabsChanged;

    /// <summary>
    /// Фаза 1 старта (до <c>Themes.Apply</c>): применяет отложенные удаления и обновления
    /// на диске, проверяет предохранитель прошлого сбоя и выставляет <see cref="SafeMode"/>
    /// и <see cref="ModContent.Disabled"/>.
    /// </summary>
    public void Prepare(bool noMods)
    {
        if (_prepared)
            return;

        _prepared = true;

        var pendingFailed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pendingLog = ModInstaller.ApplyPending(_modsDirectory, _statePath, _stagingRoot, failedById: pendingFailed);

        lock (_loadedSync)
        {
            _pendingFailures.Clear();
            foreach (var (id, err) in pendingFailed)
                _pendingFailures[id] = err;
        }

        foreach (var line in pendingLog)
            _log(line);

        var previousCrash = ModCrashGuard.ConsumePreviousCrash(_crashLockPath);

        if (previousCrash is not null)
        {
            SafeMode = true;
            ModContent.Disabled = true;
            CrashCulprit = previousCrash;
            _log(string.IsNullOrEmpty(previousCrash)
                ? "прошлый запуск прервался при загрузке модов — включён безопасный режим без модов"
                : $"прошлый запуск прервался на моде «{previousCrash}» — включён безопасный режим без модов");
            RefreshSnapshots();
            return;
        }

        if (noMods)
        {
            SafeMode = true;
            ModContent.Disabled = true;
            _log("запуск с ключом --no-mods: моды отключены");
            RefreshSnapshots();
            return;
        }

        ModContent.Disabled = false;
    }

    /// <summary>
    /// Фаза 2 старта (после <c>Themes.Apply</c>): загружает включённые проверенные <c>.dll</c>-моды,
    /// синхронизирует файлы десинка и декларативные службы супервизора.
    /// </summary>
    public void LoadEnabledMods()
    {
        if (SafeMode)
            return;

        var installed = ModDiscovery.Scan(_modsDirectory);
        var state = ModsState.Load(_statePath);

        foreach (var mod in installed)
        {
            if (mod.Problem is not null || mod.Manifest is null)
                continue;

            if (!state.IsEnabled(mod.Id))
                continue;

            // Чисто контентному моду загрузка .dll не нужна.
            if (!mod.HasCode)
                continue;

            if (!state.IsHashTrusted(mod.Id, mod.IntegritySha256))
            {
                _log($"мод «{mod.Id}» пропущен: файлы мода изменились на диске, требуется повторное подтверждение");
                continue;
            }

            ModCrashGuard.BeginMod(mod.Id, _crashLockPath);
            TryLoadAndStart(mod);
        }

        ModCrashGuard.FinishAll(_crashLockPath);
        SyncZapretAssetsQuiet();
        SyncStagedSupervisorServices();
        RefreshSnapshots();
        RaiseTabsChanged();
    }

    /// <summary>
    /// Перечитывает папку модов на диске в фоне (чтение манифестов и SHA-256 сборок),
    /// а снимок состояния и событие применяет после возврата на вызывающий поток.
    /// </summary>
    public async Task RescanAsync(CancellationToken cancellationToken = default)
    {
        var (installed, state) = await Task.Run(
            () =>
            {
                RetryUnloadedPending();
                return (ModDiscovery.Scan(_modsDirectory), ModsState.Load(_statePath));
            },
            cancellationToken);

        if (cancellationToken.IsCancellationRequested)
            return;

        ApplySnapshot(installed, state);
        RaiseChanged();
    }

    /// <summary>
    /// Повторяет отложенные удаления/обновления для модов, не загруженных в память окна
    /// (например, если файлы раньше держал супервизор, а затем движки остановили).
    /// </summary>
    private void RetryUnloadedPending()
    {
        var current = ModsState.Load(_statePath);
        bool hasUnloadedPending =
            current.PendingDeletes.Any(id => !IsLoadedInMemory(id))
            || current.PendingInstalls.Keys.Any(id => !IsLoadedInMemory(id));

        if (!hasUnloadedPending)
            return;

        var pendingFailed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        lock (_loadedSync)
        {
            foreach (var (id, err) in _pendingFailures)
                pendingFailed[id] = err;
        }

        var pendingLogs = ModInstaller.ApplyPending(
            _modsDirectory,
            _statePath,
            _stagingRoot,
            skipId: IsLoadedInMemory,
            failedById: pendingFailed);

        lock (_loadedSync)
        {
            _pendingFailures.Clear();
            foreach (var (id, err) in pendingFailed)
                _pendingFailures[id] = err;
        }

        foreach (var line in pendingLogs)
            _log(line);

        if (pendingLogs.Count > 0)
            SyncZapretAssetsQuiet();
    }

    /// <summary>Проверяет, загружалась ли сборка мода в текущий процесс.</summary>
    public bool IsLoadedInMemory(string modId)
    {
        lock (_loadedSync)
            return _loaded.TryGetValue(modId, out var loaded) && loaded.LoadContext is not null;
    }

    /// <summary>
    /// Включает мод. Для неподтверждённой сборки <c>.dll</c> или контентного мода с Lua,
    /// пресетами или маршрутами требует явного <paramref name="confirmedByUser"/> и совпадения
    /// <paramref name="expectedIntegritySha256"/> (защита от подмены во время подтверждения).
    /// </summary>
    public ModToggleResult Enable(string modId, bool confirmedByUser, string? expectedIntegritySha256 = null)
    {
        ModToggleResult result;
        bool notifyChanged = false;
        bool notifyTabs = false;
        string? restartReason = null;
        ModRestartNotice? pendingRestartNotice = null;

        lock (_lifecycleSync)
        {
            var folder = Path.Combine(_modsDirectory, modId);

            if (!Directory.Exists(folder))
                return new ModToggleResult(false, false, "Папка мода не найдена.");

            var mod = ModDiscovery.InspectFolder(folder, modId);

            if (mod.Problem is not null || mod.Manifest is null)
                return new ModToggleResult(false, false, mod.Problem ?? "Мод повреждён и не может быть загружен.");

            var state = ModsState.Load(_statePath);

            if (state.PendingDeletes.Contains(modId, StringComparer.OrdinalIgnoreCase))
                return new ModToggleResult(false, false, "Мод ожидает удаления — перезапустите окно.");

            bool needsConfirmation = mod.RequiresTrustConfirmation || state.IsTamperedCatalogMod(modId, mod.IntegritySha256);

            if (needsConfirmation)
            {
                if (string.IsNullOrEmpty(mod.IntegritySha256))
                    return new ModToggleResult(false, false, "Не удалось вычислить контрольную сумму файлов мода.");

                bool alreadyTrusted = state.IsHashTrusted(modId, mod.IntegritySha256);

                if (!alreadyTrusted)
                {
                    if (!confirmedByUser)
                        return new ModToggleResult(false, NeedsConfirmation: true, "Требуется подтверждение включения стороннего мода.");

                    // Защита от TOCTOU: между показом окна подтверждения и нажатием «Подтвердить»
                    // файлы мода на диске не должны были измениться.
                    if (!string.IsNullOrWhiteSpace(expectedIntegritySha256)
                        && !string.Equals(mod.IntegritySha256, expectedIntegritySha256, StringComparison.OrdinalIgnoreCase))
                    {
                        RefreshSnapshots();
                        notifyChanged = true;
                        result = new ModToggleResult(false, false, "Файлы мода изменились во время подтверждения — откройте подтверждение ещё раз.");
                        goto Done;
                    }
                }
            }

            // Контентный мод без .dll (темы, списки, подделки, либо подтверждённые Lua/пресеты/маршруты).
            if (!mod.HasCode)
            {
                state.WithEnabled(modId, enabled: true, trustedEntrySha256: needsConfirmation ? mod.IntegritySha256 : null).Save(_statePath);
                SyncZapretAssetsQuiet();
                RefreshSnapshots();
                notifyChanged = true;

                _log($"включён контентный мод «{modId}» ({mod.Content.Describe()})");

                if (mod.Content.HasRules || mod.Content.PresetsCount > 0 || mod.Content.ListsCount > 0 || mod.Content.BlobsCount > 0 || mod.Content.LuaCount > 0)
                    restartReason = $"Контент мода «{mod.DisplayName}» включён";

                result = new ModToggleResult(true, false, $"Контентный мод «{mod.DisplayName}» включён.");
                goto Done;
            }

            if (mod.EntryPath is null || mod.EntrySha256 is null)
                return new ModToggleResult(false, false, "Файл сборки мода не найден.");

            state.WithEnabled(modId, enabled: true, trustedEntrySha256: mod.IntegritySha256).Save(_statePath);

            if (SafeMode)
            {
                RestartRecommended = true;
                RefreshSnapshots();
                notifyChanged = true;
                result = new ModToggleResult(true, false, "Мод включён в настройках и запустится после обычного перезапуска окна.");
                goto Done;
            }

            var error = TryLoadAndStart(mod);
            SyncZapretAssetsQuiet();
            SyncStagedSupervisorServices();
            RefreshSnapshots();
            notifyChanged = true;
            notifyTabs = true;

            ModRestartNotice? restartNotice = null;
            if (error is null && NeedsEngineRestart(mod))
            {
                restartReason = $"Мод «{mod.DisplayName}» включён";
                restartNotice = new ModRestartNotice(
                    Key: $"ext:mod:{RestartOffer.NormalizeKeyPart(mod.Id)}",
                    Label: $"Мод «{mod.DisplayName}»",
                    OldValue: "Выкл",
                    NewValue: "Вкл",
                    BalloonTitle: restartReason);
            }

            result = error is null
                ? new ModToggleResult(true, false, $"Мод «{mod.DisplayName}» включён.")
                : new ModToggleResult(false, false, $"Ошибка запуска мода: {error}");

            if (restartNotice is not null)
                pendingRestartNotice = restartNotice;
        }

    Done:
        if (notifyChanged)
            RaiseChanged();
        if (notifyTabs)
            RaiseTabsChanged();
        if (pendingRestartNotice is { } notice)
            _offerRestartNotice?.Invoke(notice);
        if (restartReason is not null)
            _offerRestart?.Invoke(restartReason);

        return result;
    }

    /// <summary>Выключает мод, останавливает его и убирает его вкладки и кнопки.</summary>
    public string Disable(string modId)
    {
        bool hadEngineHooks = false;
        string displayName = modId;
        string resultMessage;
        IMod? instanceToStop = null;

        lock (_lifecycleSync)
        {
            var prevEntry = _entries.FirstOrDefault(e => string.Equals(e.Installed.Id, modId, StringComparison.OrdinalIgnoreCase))?.Installed;
            if (prevEntry is not null && !string.IsNullOrWhiteSpace(prevEntry.DisplayName))
                displayName = prevEntry.DisplayName;

            var state = ModsState.Load(_statePath).WithEnabled(modId, enabled: false);

            // Если для мода висит отложенное обновление, снимаем его автовключение,
            // иначе после перезапуска окна мод включился бы обратно вопреки выбору.
            if (state.PendingInstalls.TryGetValue(modId, out var pending) && pending.EnableAfterInstall)
            {
                var nextPending = new Dictionary<string, PendingModInstall>(state.PendingInstalls, StringComparer.OrdinalIgnoreCase)
                {
                    [modId] = pending with { EnableAfterInstall = false },
                };
                state = state with { PendingInstalls = nextPending };
            }

            state.Save(_statePath);

            LoadedMod? toStop = null;
            List<ModProtocolHandler> protocolsToStop = [];
            List<(string FullId, ModDnsResolver Resolver)> dnsToStop = [];

            lock (_loadedSync)
            {
                if (_loaded.TryGetValue(modId, out var loaded) && loaded.Active)
                {
                    toStop = loaded;
                    instanceToStop = loaded.Instance;
                    protocolsToStop = [.. loaded.ProtocolHandlers];
                    dnsToStop = loaded.DnsResolvers.Select(d => (d.FullId, d.Resolver)).ToList();
                    hadEngineHooks = loaded.SingBoxHooks.Count > 0
                        || loaded.SupervisorServices.Count > 0
                        || loaded.TunnelExitProviders.Count > 0
                        || loaded.ProtocolHandlers.Count > 0
                        || loaded.DnsResolvers.Count > 0
                        || loaded.NeedsDnsEngine
                        || loaded.IsSupervisorOnly;
                    loaded.Active = false;
                    loaded.Instance = null;
                    loaded.ClearRegistrations();
                    loaded.Context?.ClearThemeHandlers();
                    loaded.Context = null;
                }
            }

            CustomDnsResolvers.SetDnsEngineRequired(modId, false);

            foreach (var proto in protocolsToStop)
            {
                CustomKeyProtocols.Unregister(proto.Scheme);
                try { proto.OnPrepareActiveKeys?.Invoke([]); } catch (Exception) { }
            }

            foreach (var (fullId, dnsResolver) in dnsToStop)
            {
                CustomDnsResolvers.Unregister(fullId);
                try { dnsResolver.OnPrepareActive?.Invoke(null); } catch (Exception) { }
            }

            if (!hadEngineHooks && prevEntry is not null)
                hadEngineHooks = NeedsEngineRestart(prevEntry);

            if (toStop is not null)
            {
                RestartRecommended = true;
                _log($"мод «{modId}» отключён (сборка освободится после перезапуска окна)");
            }

            SyncZapretAssetsQuiet();
            SyncStagedSupervisorServices();
            RefreshSnapshots();

            resultMessage = IsLoadedInMemory(modId)
                ? "Мод выключен. Файл сборки полностью освободится после перезапуска окна."
                : "Мод выключен.";
        }

        // Вызываем Shutdown вне _lifecycleSync, чтобы мод, синхронно обращающийся к UI Dispatcher
        // или к API хоста при остановке, не создавал взаимную блокировку (AB-BA deadlock).
        if (instanceToStop is not null)
        {
            try
            {
                instanceToStop.Shutdown();
            }
            catch (Exception ex)
            {
                _log($"ошибка остановки мода «{modId}»: {LogSecrets.Scrub(ex.GetBaseException().Message)}");
            }
        }

        RaiseChanged();
        RaiseTabsChanged();

        if (hadEngineHooks)
        {
            var reason = $"Мод «{displayName}» выключен";
            _offerRestartNotice?.Invoke(new ModRestartNotice(
                Key: $"ext:mod:{RestartOffer.NormalizeKeyPart(modId)}",
                Label: $"Мод «{displayName}»",
                OldValue: "Вкл",
                NewValue: "Выкл",
                BalloonTitle: reason));
            _offerRestart?.Invoke(reason);
        }

        return resultMessage;
    }

    /// <summary>Удаляет мод или ставит в очередь удаления при перезапуске окна.</summary>
    public ModInstallResult Uninstall(string modId)
    {
        bool isActive;
        lock (_loadedSync)
            isActive = _loaded.TryGetValue(modId, out var loaded) && loaded.Active;

        if (isActive)
            Disable(modId);

        bool loadedInMemory = IsLoadedInMemory(modId);
        var result = ModInstaller.Uninstall(modId, loadedInMemory, _modsDirectory, _statePath, _stagingRoot);

        // Если сборка не загружалась в память (например, прошлый старт упал до LoadFromAssemblyPath),
        // очищаем запись об ошибке, чтобы повторная установка исправленного архива прошла чисто.
        if (!loadedInMemory)
        {
            lock (_loadedSync)
            {
                if (_loaded.TryGetValue(modId, out var failed) && failed.LoadContext is null)
                    _loaded.Remove(modId);
            }
        }

        if (result.RestartRequired)
            RestartRecommended = true;

        SyncZapretAssetsQuiet();
        SyncStagedSupervisorServices();
        RefreshSnapshots();
        RaiseChanged();
        RaiseTabsChanged();

        _log(result.Ok
            ? $"удаление мода «{modId}»: {result.Message}"
            : $"ошибка удаления мода «{modId}»: {result.Message}");

        return result;
    }

    /// <summary>Устанавливает мод из официального каталога и при возможности сразу запускает.</summary>
    public async Task<ModInstallResult> InstallFromCatalogAsync(
        CatalogMod mod,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        bool wasLoaded = IsLoadedInMemory(mod.Id);

        var result = await ModInstaller.InstallFromCatalogAsync(
            mod,
            isCurrentlyLoaded: wasLoaded,
            progress: progress,
            cancellationToken: cancellationToken,
            modsDirectory: _modsDirectory,
            statePath: _statePath,
            stagingRoot: _stagingRoot,
            tunnelProvider: UpdateRun.TunnelForDownload);

        if (result.Ok)
        {
            if (result.RestartRequired)
            {
                RestartRecommended = true;
            }
            else if (!SafeMode && result.Manifest is { } manifest)
            {
                var inspected = ModDiscovery.InspectFolder(Path.Combine(_modsDirectory, manifest.Id), manifest.Id);

                if (inspected.Problem is null && inspected.HasCode)
                {
                    var loadError = TryLoadAndStart(inspected);

                    if (loadError is not null)
                    {
                        result = result with
                        {
                            Message = $"Мод «{manifest.Name}» установлен, но не запустился: {loadError}",
                        };
                    }
                }
            }
        }

        SyncZapretAssetsQuiet();
        SyncStagedSupervisorServices();
        RefreshSnapshots();
        RaiseChanged();
        RaiseTabsChanged();

        _log(result.Ok
            ? $"установка мода «{mod.Id}» v{mod.Version} из каталога: {result.Message}"
            : $"ошибка установки мода «{mod.Id}» из каталога: {result.Message}");

        return result;
    }

    /// <summary>
    /// Устанавливает локальный архив мода (<c>.nzmod</c> / <c>.zip</c>),
    /// вынося чтение ZIP, SHA-256 и копирование файлов на пул потоков.
    /// </summary>
    public async Task<ModInstallResult> InstallFromFileAsync(string archivePath, CancellationToken cancellationToken = default)
    {
        var preview = await Task.Run(() => PeekArchiveId(archivePath), cancellationToken);
        bool loaded = preview is not null && IsLoadedInMemory(preview);

        var (result, installed, state) = await Task.Run(() =>
        {
            var r = ModInstaller.InstallFromArchive(
                archivePath,
                trust: ModTrust.Unverified,
                isCurrentlyLoaded: loaded,
                enableAfterInstall: false,
                modsDirectory: _modsDirectory,
                statePath: _statePath,
                stagingRoot: _stagingRoot);

            return (r, ModDiscovery.Scan(_modsDirectory), ModsState.Load(_statePath));
        }, cancellationToken);

        if (result.RestartRequired)
            RestartRecommended = true;

        SyncZapretAssetsQuiet();
        SyncStagedSupervisorServices();
        ApplySnapshot(installed, state);
        RaiseChanged();

        _log($"установка из архива {Path.GetFileName(archivePath)}: {(result.Ok ? "ок" : "отказ")} — {result.Message}");

        return result;
    }

    private static readonly JsonSerializerOptions SingBoxJsonOptions = new()
    {
        WriteIndented = true,
        // Как в SingBoxConfigCompiler: сохраняем читаемость кириллицы/флагов в тегах
        // и не падаем на JsonValueCustomized<T>, если хук мода использовал new JsonArray { "..." }.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    /// <summary>Ищет зарегистрированную вкладку мода по полному ключу раздела.</summary>
    public RegisteredModTab? FindTab(string sectionKey)
    {
        lock (_loadedSync)
        {
            foreach (var loaded in _loaded.Values)
            {
                if (!loaded.Active)
                    continue;

                foreach (var tab in loaded.Tabs)
                {
                    if (string.Equals(tab.SectionKey, sectionKey, StringComparison.OrdinalIgnoreCase))
                        return tab;
                }
            }
        }

        return null;
    }

    /// <summary>Создаёт содержимое вкладки мода с защитой от исключений.</summary>
    public FrameworkElement CreateTabView(RegisteredModTab tab)
    {
        try
        {
            var view = tab.CreateView();

            if (view is not null)
                return view;

            return ErrorFallback(tab.ModName, "Мод вернул пустую страницу для этой вкладки.");
        }
        catch (Exception ex)
        {
            var text = LogSecrets.Scrub(ex.GetBaseException().Message);
            _log($"ошибка отображения вкладки мода «{tab.ModId}»: {text}");
            RecordRuntimeError(tab.ModId, text);
            return ErrorFallback(tab.ModName, $"Сбой при открытии вкладки мода:\n{text}");
        }
    }

    /// <summary>Создаёт содержимое окна настроек мода с защитой от исключений.</summary>
    public FrameworkElement? CreateSettingsView(string modId, out string? error)
    {
        error = null;
        IMod? instance;

        lock (_loadedSync)
        {
            if (!_loaded.TryGetValue(modId, out var loaded) || !loaded.Active || loaded.Instance is null)
            {
                error = "Мод не запущен.";
                return null;
            }

            instance = loaded.Instance;
        }

        try
        {
            return instance.CreateSettingsView();
        }
        catch (Exception ex)
        {
            error = LogSecrets.Scrub(ex.GetBaseException().Message);
            _log($"ошибка настроек мода «{modId}»: {error}");
            RecordRuntimeError(modId, error);
            return null;
        }
    }

    /// <summary>Безопасно вызывает пользовательское действие мода (кнопка, трей, поиск, «Главная»).</summary>
    public void InvokeSafe(string modId, string actionName, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            var text = LogSecrets.Scrub(ex.GetBaseException().Message);
            _log($"сбой действия «{actionName}» мода «{modId}»: {text}");
            RecordRuntimeError(modId, $"{actionName}: {text}");
        }
    }

    /// <summary>
    /// Прогоняет собранный JSON-конфиг <c>sing-box</c> через хуки всех активных модов.
    /// При ошибке в хуке изменения этого мода откатываются, а сборка продолжается.
    /// </summary>
    public string ApplySingBoxHooks(string json, OperatingMode mode, bool dnsOnly)
    {
        List<(string ModId, ModHostContext? Context, List<Action<SingBoxHookContext>> Hooks)> hooks;

        lock (_loadedSync)
        {
            hooks = _loaded
                .Where(kv => kv.Value.Active && kv.Value.SingBoxHooks.Count > 0)
                .Select(kv => (kv.Key, kv.Value.Context, kv.Value.SingBoxHooks.ToList()))
                .ToList();
        }

        if (hooks.Count == 0)
            return json;

        string current = json;

        foreach (var (modId, modCtx, modHooks) in hooks)
        {
            foreach (var hook in modHooks)
            {
                try
                {
                    if (JsonNode.Parse(current) is not JsonObject root)
                        continue;

                    var ctx = new SingBoxHookContext(root, mode.ToString(), dnsOnly, msg => modCtx?.Log(msg));
                    hook(ctx);
                    var updated = root.ToJsonString(SingBoxJsonOptions);
                    if (!string.Equals(updated, current, StringComparison.Ordinal))
                    {
                        current = updated;
                        _log($"хук sing-box мода «{modId}» изменил конфиг (режим={mode}, dnsOnly={dnsOnly})");
                    }
                }
                catch (Exception ex)
                {
                    var text = LogSecrets.Scrub(ex.GetBaseException().Message);
                    _log($"ошибка хука sing-box мода «{modId}» (откачено): {text}");
                    RecordRuntimeError(modId, "sing-box: " + text);
                }
            }
        }

        return current;
    }

    private static readonly HashSet<string> ReservedTunnelTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "direct",
        "block",
        "dns-out",
        "auto",
        "auto-latency",
        "proxy-exit",
        "dns-path",
        "warp",
        NetZapret.Subscriptions.Warp.MasqueTag,
    };

    /// <summary>
    /// Возвращает актуальные выходы туннеля, предоставленные активными транспортными модами.
    /// </summary>
    public IReadOnlyList<ModTunnelExit> GetTunnelExits()
    {
        List<(string ModId, Func<ModTunnelExit?> Provider)> snapshot;

        lock (_loadedSync)
        {
            snapshot = _loaded
                .Where(kv => kv.Value.Active && kv.Value.TunnelExitProviders.Count > 0)
                .SelectMany(kv => kv.Value.TunnelExitProviders.Select(p => (kv.Key, p)))
                .ToList();
        }

        if (snapshot.Count == 0)
            return [];

        var result = new List<ModTunnelExit>(snapshot.Count);
        var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (modId, provider) in snapshot)
        {
            try
            {
                var exit = provider();
                if (exit is null)
                    continue;

                var tag = exit.Tag?.Trim() ?? string.Empty;
                var host = exit.Host?.Trim() ?? string.Empty;

                if (tag.Length == 0 || host.Length == 0 || exit.Port is < 1 or > 65535)
                {
                    _log($"выход туннеля мода «{modId}» пропущен: неверный тег, адрес или порт");
                    continue;
                }

                if (ReservedTunnelTags.Contains(tag))
                {
                    _log($"выход туннеля мода «{modId}» с зарезервированным тегом «{tag}» отклонён");
                    continue;
                }

                if (!seenTags.Add(tag))
                {
                    _log($"выход туннеля мода «{modId}» с повторяющимся тегом «{tag}» пропущен");
                    continue;
                }

                result.Add(exit with { Tag = tag, Host = host });
            }
            catch (Exception ex)
            {
                var text = LogSecrets.Scrub(ex.GetBaseException().Message);
                _log($"ошибка получения выхода туннеля от мода «{modId}»: {text}");
                RecordRuntimeError(modId, "туннель: " + text);
            }
        }

        return result;
    }

    /// <summary>Есть ли сейчас хотя бы один активный выход туннеля от модов.</summary>
    public bool HasActiveTunnelExits() => GetTunnelExits().Count > 0;

    /// <summary>Проверяет, включено ли участие ключей протокола мода в общем автоподборе.</summary>
    public bool IsProtocolIncludedInAutoPick(string scheme)
    {
        if (string.IsNullOrWhiteSpace(scheme))
            return false;

        List<ModProtocolHandler> matching;
        lock (_loadedSync)
        {
            matching = _loaded.Values
                .Where(l => l.Active && l.ProtocolHandlers.Count > 0)
                .SelectMany(l => l.ProtocolHandlers)
                .Where(h => string.Equals(h.Scheme, scheme, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        foreach (var h in matching)
        {
            try
            {
                if (h.IncludeInAutoPick?.Invoke() == true)
                    return true;
            }
            catch (Exception)
            {
            }
        }

        return false;
    }

    /// <summary>
    /// Сообщает всем активным модам-протоколам, какие их ключи реально используются в этом запуске
    /// (или пустой список, если выбран другой VPN, WARP или режим «Десинк»).
    /// </summary>
    public void PrepareActiveProtocolKeys(IReadOnlyDictionary<string, IReadOnlyList<ModActiveKey>> activeByScheme)
    {
        List<(string ModId, ModProtocolHandler Handler)> handlers;

        lock (_loadedSync)
        {
            handlers = _loaded
                .Where(kv => kv.Value.Active && kv.Value.ProtocolHandlers.Count > 0)
                .SelectMany(kv => kv.Value.ProtocolHandlers.Select(h => (kv.Key, h)))
                .ToList();
        }

        foreach (var (modId, handler) in handlers)
        {
            if (handler.OnPrepareActiveKeys is null)
                continue;

            var keys = activeByScheme.TryGetValue(handler.Scheme, out var found) ? found : [];

            try
            {
                handler.OnPrepareActiveKeys(keys);
            }
            catch (Exception ex)
            {
                var text = LogSecrets.Scrub(ex.GetBaseException().Message);
                _log($"ошибка подготовки активных ключей протокола «{handler.Scheme}» мода «{modId}»: {text}");
                RecordRuntimeError(modId, $"протокол {handler.Scheme}: {text}");
            }
        }

        // Если какой-либо мод-протокол обновил декларативные службы (RegisterProcessService)
        // в OnPrepareActiveKeys, обновляем mods-services.json и его SHA-256 до старта супервизора.
        if (handlers.Count > 0)
            SyncStagedSupervisorServices();
    }

    /// <summary>
    /// Сообщает всем активным DNS-модам, какой их резолвер реально выбран в этом запуске движков
    /// (или <c>null</c>, если выбран обычный DoH / <c>dnscrypt-proxy</c> / DNS роутера / режим без DNS-движка).
    /// </summary>
    public void PrepareActiveDnsResolver(string? activeFullId)
    {
        List<(string ModId, string FullId, string LocalId, string NormalizedHost, ModDnsResolver Resolver)> resolvers;

        lock (_loadedSync)
        {
            resolvers = _loaded
                .Where(kv => kv.Value.Active && kv.Value.DnsResolvers.Count > 0)
                .SelectMany(kv => kv.Value.DnsResolvers.Select(d => (kv.Key, d.FullId, d.LocalId, d.NormalizedHost, d.Resolver)))
                .ToList();
        }

        if (resolvers.Count == 0)
            return;

        foreach (var (modId, fullId, localId, host, resolver) in resolvers)
        {
            if (resolver.OnPrepareActive is null)
                continue;

            var active = !string.IsNullOrWhiteSpace(activeFullId)
                && string.Equals(fullId, activeFullId.Trim(), StringComparison.OrdinalIgnoreCase)
                ? new ModActiveDns(localId, host, resolver.Port)
                : null;

            try
            {
                resolver.OnPrepareActive(active);
            }
            catch (Exception ex)
            {
                var text = LogSecrets.Scrub(ex.GetBaseException().Message);
                _log($"ошибка подготовки DNS-резолвера «{localId}» мода «{modId}»: {text}");
                RecordRuntimeError(modId, $"DNS {localId}: {text}");
            }
        }

        // Если DNS-мод зарегистрировал или снял фоновую службу в OnPrepareActive,
        // синхронизируем mods-services.json и его SHA-256 до старта супервизора.
        SyncStagedSupervisorServices();
    }

    /// <summary>Выполняет все проверки «Диагностики», зарегистрированные активными модами.</summary>
    public IReadOnlyList<DoctorSection> RunDoctorChecks()
    {
        List<(string ModId, RegisteredDoctorCheck Check)> snapshot;

        lock (_loadedSync)
        {
            snapshot = _loaded
                .Where(kv => kv.Value.Active && kv.Value.DoctorChecks.Count > 0)
                .SelectMany(kv => kv.Value.DoctorChecks.Select(c => (kv.Key, c)))
                .ToList();
        }

        var sections = new List<DoctorSection>();

        foreach (var (modId, check) in snapshot)
        {
            try
            {
                var items = check.Run();

                if (items is null || items.Count == 0)
                    continue;

                var lines = items.Select(i => new DoctorCheck(
                    i.Text,
                    i.Level switch
                    {
                        ModDoctorLevel.Bad => DoctorLevel.Bad,
                        ModDoctorLevel.Warn => DoctorLevel.Warn,
                        _ => DoctorLevel.Ok,
                    })).ToList();

                sections.Add(new DoctorSection(check.SectionTitle, lines));
            }
            catch (Exception ex)
            {
                var text = LogSecrets.Scrub(ex.GetBaseException().Message);
                _log($"ошибка проверки «Диагностики» в моде «{modId}»: {text}");
                sections.Add(new DoctorSection(
                    check.SectionTitle,
                    [new DoctorCheck($"Проверка мода «{check.ModName}» завершилась с ошибкой: {text}", DoctorLevel.Warn)]));
            }
        }

        return sections;
    }

    /// <summary>Извещает все активные моды о смене темы оформления.</summary>
    public void NotifyThemeChanged()
    {
        List<(string Id, ModHostContext Context)> targets;

        lock (_loadedSync)
        {
            targets = _loaded
                .Where(kv => kv.Value.Active && kv.Value.Context is not null)
                .Select(kv => (kv.Key, kv.Value.Context!))
                .ToList();
        }

        foreach (var (id, ctx) in targets)
        {
            try
            {
                ctx.RaiseThemeChanged();
            }
            catch (Exception ex)
            {
                _log($"ошибка обработки смены темы в моде «{id}»: {LogSecrets.Scrub(ex.GetBaseException().Message)}");
            }
        }
    }

    /// <summary>Корректно останавливает все активные моды при закрытии приложения.</summary>
    public void ShutdownAll()
    {
        List<(string Id, IMod? Instance)> toStop;
        List<(string ModId, string FullId, ModDnsResolver Resolver)> dnsToStop = [];
        List<ModProtocolHandler> protocolsToStop = [];
        ModAutomationHost? automationToDispose = null;

        lock (_lifecycleSync)
        {
            lock (_loadedSync)
            {
                toStop = [];

                foreach (var (id, loaded) in _loaded)
                {
                    if (!loaded.Active)
                        continue;

                    toStop.Add((id, loaded.Instance));
                    dnsToStop.AddRange(loaded.DnsResolvers.Select(d => (id, d.FullId, d.Resolver)));
                    protocolsToStop.AddRange(loaded.ProtocolHandlers);
                    loaded.Active = false;
                    loaded.Instance = null;
                    loaded.ClearRegistrations();
                    loaded.Context?.ClearThemeHandlers();
                    loaded.Context = null;
                }
            }

            foreach (var (id, _) in toStop)
                CustomDnsResolvers.SetDnsEngineRequired(id, false);

            foreach (var proto in protocolsToStop)
            {
                CustomKeyProtocols.Unregister(proto.Scheme);
                try { proto.OnPrepareActiveKeys?.Invoke([]); } catch (Exception) { }
            }

            foreach (var (_, fullId, dns) in dnsToStop)
            {
                CustomDnsResolvers.Unregister(fullId);
                try { dns.OnPrepareActive?.Invoke(null); } catch (Exception) { }
            }

            if (_automation.IsValueCreated)
                automationToDispose = _automation.Value;
        }

        // Shutdown модов и очистка автоматизации выполняются вне _lifecycleSync,
        // чтобы исключить взаимную блокировку с фоновыми потоками и UI Dispatcher.
        foreach (var (id, instance) in toStop)
        {
            try
            {
                instance?.Shutdown();
            }
            catch (Exception ex)
            {
                _log($"ошибка остановки мода «{id}»: {LogSecrets.Scrub(ex.GetBaseException().Message)}");
            }
        }

        try
        {
            automationToDispose?.Dispose();
        }
        catch (Exception)
        {
        }
    }

    private void RaiseChanged() => InvokeSafely(Changed, "Changed");

    private void RaiseTabsChanged() => InvokeSafely(TabsChanged, "TabsChanged");

    private void InvokeSafely(Action? handlers, string eventName)
    {
        if (handlers is null)
            return;

        foreach (var del in handlers.GetInvocationList())
        {
            try
            {
                ((Action)del).Invoke();
            }
            catch (Exception ex)
            {
                _log($"ошибка подписчика {eventName}: {LogSecrets.Scrub(ex.GetBaseException().Message)}");
            }
        }
    }

    private string? TryLoadAndStart(InstalledMod mod)
    {
        if (mod.Manifest is null || mod.EntryPath is null)
            return mod.Problem ?? "Манифест мода не прочитан.";

        ModLoadContext? createdContext = null;
        try
        {
            Directory.CreateDirectory(mod.DataDirectory);

            LoadedMod? loaded;
            lock (_loadedSync)
                _loaded.TryGetValue(mod.Id, out loaded);

            // Если прежняя попытка упала до загрузки сборки (LoadContext is null),
            // пробуем загрузить заново, а не держим старую ошибку навсегда.
            if (loaded is null || loaded.LoadContext is null)
            {
                var context = new ModLoadContext(mod.Id, mod.EntryPath);
                var assembly = context.LoadModAssembly(mod.EntryPath);
                createdContext = context;
                var modType = FindModType(assembly);

                if (modType is null)
                {
                    // Мод может быть чисто супервизорным (только ISupervisorMod, без IMod).
                    if (mod.Manifest.RunInSupervisor && HasSupervisorModType(assembly))
                    {
                        lock (_loadedSync)
                            _loaded[mod.Id] = new LoadedMod(context, null) { ModId = mod.Id, Active = true, IsSupervisorOnly = true };
                        _log($"мод «{mod.Id}» v{mod.Manifest.Version} работает только в супервизоре");
                        return null;
                    }

                    var missing = "В сборке не найден публичный класс, реализующий IMod с конструктором без параметров.";
                    lock (_loadedSync)
                        _loaded[mod.Id] = new LoadedMod(context, null) { ModId = mod.Id, RuntimeError = missing };
                    _log($"мод «{mod.Id}»: {missing}");
                    return missing;
                }

                loaded = new LoadedMod(context, modType) { ModId = mod.Id };
                lock (_loadedSync)
                    _loaded[mod.Id] = loaded;
            }
            else if (loaded.Active)
            {
                return null;
            }
            else if (loaded.IsSupervisorOnly)
            {
                lock (_loadedSync)
                {
                    loaded.RuntimeError = null;
                    loaded.Active = true;
                }

                return null;
            }

            if (loaded.ModType is null)
                return loaded.RuntimeError ?? "Не удалось найти класс IMod.";

            var instance = (IMod)Activator.CreateInstance(loaded.ModType)!;
            var hostContext = new ModHostContext(this, mod, loaded);

            lock (_loadedSync)
            {
                loaded.ClearRegistrations();
                loaded.RuntimeError = null;
                loaded.Instance = instance;
                loaded.Context = hostContext;
                loaded.HasSettingsView = HasOwnSettingsView(loaded.ModType);
            }

            instance.Initialize(hostContext);

            int tabsCount;
            lock (_loadedSync)
            {
                loaded.Active = true;
                tabsCount = loaded.Tabs.Count;
            }

            _log($"загружен мод «{mod.Id}» {mod.Manifest.Version} (вкладок: {tabsCount})");
            return null;
        }
        catch (Exception ex)
        {
            var message = LogSecrets.Scrub(ex.GetBaseException().Message);

            lock (_loadedSync)
            {
                if (_loaded.TryGetValue(mod.Id, out var existing))
                {
                    existing.Active = false;
                    existing.Instance = null;
                    existing.ClearRegistrations();
                    existing.Context?.ClearThemeHandlers();
                    existing.Context = null;
                    existing.RuntimeError = message;
                }
                else
                {
                    // Сохраняем созданный невыгружаемый ModLoadContext, чтобы при повторном
                    // включении не плодить копии загруженной сборки в памяти.
                    _loaded[mod.Id] = new LoadedMod(createdContext, null) { ModId = mod.Id, RuntimeError = message };
                }
            }

            _log($"сбой загрузки мода «{mod.Id}»: {message}");
            return message;
        }
    }

    private bool NeedsEngineRestart(InstalledMod mod)
    {
        if (mod.Manifest?.RunInSupervisor == true)
            return true;

        if (mod.Content.HasRules || mod.Content.PresetsCount > 0 || mod.Content.ListsCount > 0 || mod.Content.BlobsCount > 0 || mod.Content.LuaCount > 0)
            return true;

        lock (_loadedSync)
        {
            return _loaded.TryGetValue(mod.Id, out var loaded)
                && (loaded.SingBoxHooks.Count > 0
                    || loaded.SupervisorServices.Count > 0
                    || loaded.TunnelExitProviders.Count > 0
                    || loaded.ProtocolHandlers.Count > 0
                    || loaded.DnsResolvers.Count > 0
                    || loaded.NeedsDnsEngine);
        }
    }

    private void SyncZapretAssetsQuiet()
    {
        try
        {
            if (ZapretPaths.Discover()?.Root is { } root)
                ModContent.SyncZapretAssets(root, _modsDirectory, _statePath);
        }
        catch (Exception)
        {
            // Синхронизация повторится при запуске супервизора.
        }
    }

    private readonly object _stagedSync = new();

    private void SyncStagedSupervisorServices()
    {
        lock (_stagedSync)
        {
            List<StagedModService> all;
            lock (_loadedSync)
            {
                all = _loaded.Values
                    .Where(l => l.Active)
                    .SelectMany(l => l.SupervisorServices)
                    .ToList();
            }

            LastStagedServicesSha256 = SupervisorModHost.SaveStagedServices(all, _stagedServicesPath);
        }
    }

    private void RecordRuntimeError(string modId, string message)
    {
        lock (_loadedSync)
        {
            if (_loaded.TryGetValue(modId, out var loaded))
                loaded.RuntimeError = message;
        }

        // Обновляем ошибку только в снимке в памяти — без повторного сканирования и SHA-256 всех модов с диска.
        var current = _entries;
        var updated = new List<ModEntryState>(current.Count);
        bool changed = false;

        foreach (var entry in current)
        {
            if (string.Equals(entry.Installed.Id, modId, StringComparison.OrdinalIgnoreCase))
            {
                updated.Add(entry with { RuntimeError = message });
                changed = true;
            }
            else
            {
                updated.Add(entry);
            }
        }

        if (changed)
            _entries = updated;

        RaiseChanged();
    }

    private void RefreshSnapshots()
    {
        ApplySnapshot(ModDiscovery.Scan(_modsDirectory), ModsState.Load(_statePath));
    }

    private void ApplySnapshot(IReadOnlyList<InstalledMod> installed, ModsState state)
    {
        bool hasLoadedDisabled;
        lock (_loadedSync)
            hasLoadedDisabled = _loaded.Values.Any(l => !l.Active && l.LoadContext is not null);

        RestartRecommended = state.PendingDeletes.Count > 0
            || state.PendingInstalls.Count > 0
            || hasLoadedDisabled;

        var next = new List<ModEntryState>(installed.Count);

        lock (_loadedSync)
        {
            foreach (var mod in installed)
            {
                _loaded.TryGetValue(mod.Id, out var loaded);
                bool enabled = state.IsEnabled(mod.Id);
                bool needsHash = mod.RequiresTrustConfirmation || state.IsTamperedCatalogMod(mod.Id, mod.IntegritySha256);
                bool hashTrusted = !needsHash || state.IsHashTrusted(mod.Id, mod.IntegritySha256);
                bool active = mod.HasCode
                    ? loaded?.Active == true
                    : enabled && hashTrusted && !SafeMode && mod.Problem is null && !state.PendingDeletes.Contains(mod.Id, StringComparer.OrdinalIgnoreCase);

                next.Add(new ModEntryState
                {
                    Installed = mod,
                    Trust = state.TrustOf(mod.Id, mod.IntegritySha256),
                    Enabled = enabled,
                    HashTrusted = hashTrusted,
                    LoadedInMemory = loaded?.LoadContext is not null,
                    Active = active,
                    HasSettingsView = loaded is { Active: true, HasSettingsView: true },
                    PendingDelete = state.PendingDeletes.Contains(mod.Id, StringComparer.OrdinalIgnoreCase),
                    PendingInstall = state.PendingInstalls.ContainsKey(mod.Id),
                    PendingError = (state.PendingDeletes.Contains(mod.Id, StringComparer.OrdinalIgnoreCase)
                        || state.PendingInstalls.ContainsKey(mod.Id))
                        && _pendingFailures.TryGetValue(mod.Id, out var pendingErr)
                            ? pendingErr
                            : null,
                    RuntimeError = loaded?.RuntimeError,
                    Tabs = loaded is { Active: true } ? loaded.Tabs.ToList() : [],
                    PrimaryIcon = loaded is { Active: true }
                        ? loaded.Tabs.FirstOrDefault()?.Icon
                          ?? loaded.RailButtons.FirstOrDefault()?.Button.Icon
                          ?? loaded.HomeActions.FirstOrDefault()?.Action.Icon
                        : null,
                });
            }
        }

        _entries = next;
    }

    private static Type? FindModType(Assembly assembly) =>
        SafeExportedTypes(assembly).FirstOrDefault(t =>
            t.IsClass
            && !t.IsAbstract
            && typeof(IMod).IsAssignableFrom(t)
            && t.GetConstructor(Type.EmptyTypes) is not null);

    private static bool HasSupervisorModType(Assembly assembly) =>
        SafeExportedTypes(assembly).Any(t =>
            t.IsClass
            && !t.IsAbstract
            && typeof(ISupervisorMod).IsAssignableFrom(t)
            && t.GetConstructor(Type.EmptyTypes) is not null);

    private static Type[] SafeExportedTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
        }
    }

    private static bool HasOwnSettingsView(Type modType)
    {
        var map = modType.GetInterfaceMap(typeof(IMod));

        for (int i = 0; i < map.InterfaceMethods.Length; i++)
        {
            if (map.InterfaceMethods[i].Name == nameof(IMod.CreateSettingsView))
                return map.TargetMethods[i].DeclaringType != typeof(IMod);
        }

        return false;
    }

    private static string? PeekArchiveId(string archivePath)
    {
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(archivePath);

            if (zip.Entries.Count > ModInstaller.MaxArchiveEntries)
                return null;

            foreach (var entry in zip.Entries)
            {
                var path = entry.FullName.Replace('\\', '/').TrimStart('/');

                if (string.Equals(path, ModManifest.FileName, StringComparison.OrdinalIgnoreCase)
                    || (path.Count(c => c == '/') == 1 && path.EndsWith("/" + ModManifest.FileName, StringComparison.OrdinalIgnoreCase)))
                {
                    var text = ModInstaller.ReadEntryTextBounded(entry, ModInstaller.MaxManifestBytes, out bool tooLarge);
                    if (tooLarge || text is null)
                        return null;

                    var manifest = ModManifest.Parse(text, out var error);
                    return error is null ? manifest.Id : null;
                }
            }
        }
        catch (Exception)
        {
            // Ошибку архива вернёт сам InstallFromArchive.
        }

        return null;
    }

    private FrameworkElement ErrorFallback(string modName, string message)
    {
        var panel = new StackPanel();

        var title = new TextBlock { Text = modName };
        title.SetResourceReference(FrameworkElement.StyleProperty, "Title");
        panel.Children.Add(title);

        var card = new Card { Margin = new Thickness(0, 16, 0, 0) };
        card.SetResourceReference(FrameworkElement.StyleProperty, "Card");

        var body = new StackPanel();
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        body.Children.Add(text);

        if (_openSection is not null)
        {
            var button = new Button
            {
                Content = "Открыть «Моды»",
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 14, 0, 0),
                Padding = new Thickness(16, 8, 16, 8),
            };
            button.SetResourceReference(FrameworkElement.StyleProperty, "Ghost");
            button.Click += (_, _) => _openSection("mods");
            body.Children.Add(button);
        }

        card.Child = body;
        panel.Children.Add(card);

        var scroll = new ScrollViewer
        {
            Padding = new Thickness(32, 28, 32, 28),
            Content = panel,
        };
        scroll.SetResourceReference(FrameworkElement.StyleProperty, "PageScroll");
        scroll.SetResourceReference(Control.BackgroundProperty, "Chrome");
        return scroll;
    }

    private sealed class LoadedMod(ModLoadContext? loadContext, Type? modType)
    {
        public ModLoadContext? LoadContext { get; } = loadContext;

        public Type? ModType { get; } = modType;

        public IMod? Instance { get; set; }

        public ModHostContext? Context { get; set; }

        public bool Active { get; set; }

        public string? ModId { get; init; }

        public bool IsSupervisorOnly { get; init; }

        public bool NeedsDnsEngine { get; set; }

        public bool HasSettingsView { get; set; }

        public string? RuntimeError { get; set; }

        public List<RegisteredModTab> Tabs { get; } = [];

        public List<RegisteredRailButton> RailButtons { get; } = [];

        public List<RegisteredHomeAction> HomeActions { get; } = [];

        public List<RegisteredTrayItem> TrayItems { get; } = [];

        public List<RegisteredSearchTask> SearchTasks { get; } = [];

        public List<RegisteredDoctorCheck> DoctorChecks { get; } = [];

        public List<Action<SingBoxHookContext>> SingBoxHooks { get; } = [];

        public List<StagedModService> SupervisorServices { get; } = [];

        public List<Func<ModTunnelExit?>> TunnelExitProviders { get; } = [];

        public List<ModProtocolHandler> ProtocolHandlers { get; } = [];

        public List<(string FullId, string LocalId, string NormalizedHost, ModDnsResolver Resolver)> DnsResolvers { get; } = [];

        public List<RegisteredAutomationAction> AutomationActions { get; } = [];

        public void ClearRegistrations()
        {
            foreach (var proto in ProtocolHandlers)
                CustomKeyProtocols.Unregister(proto.Scheme);

            foreach (var dns in DnsResolvers)
                CustomDnsResolvers.Unregister(dns.FullId);

            if (!string.IsNullOrWhiteSpace(ModId))
                CustomDnsResolvers.SetDnsEngineRequired(ModId, false);
            NeedsDnsEngine = false;

            Tabs.Clear();
            RailButtons.Clear();
            HomeActions.Clear();
            TrayItems.Clear();
            SearchTasks.Clear();
            DoctorChecks.Clear();
            SingBoxHooks.Clear();
            SupervisorServices.Clear();
            TunnelExitProviders.Clear();
            ProtocolHandlers.Clear();
            DnsResolvers.Clear();
            AutomationActions.Clear();
        }
    }

    private sealed class ModHostContext : IModContext
    {
        private readonly ModRuntime _runtime;
        private readonly InstalledMod _installed;
        private readonly LoadedMod _loaded;
        private readonly Lazy<ModProxyToolsHost> _proxyTools;
        private readonly object _themeSync = new();
        private Action? _themeChanged;

        internal ModIcon? ManifestIcon { get; }

        public ModHostContext(ModRuntime runtime, InstalledMod installed, LoadedMod loaded)
        {
            _runtime = runtime;
            _installed = installed;
            _loaded = loaded;

            var m = installed.Manifest!;
            ManifestIcon = ResolveManifestIcon(m.Icon, installed.Directory);
            Mod = new ModMetadata(
                m.Id,
                m.Name,
                m.Version,
                m.Author,
                m.Description,
                installed.Directory,
                installed.DataDirectory);
            _proxyTools = new Lazy<ModProxyToolsHost>(() => new ModProxyToolsHost(
                m.Id,
                installed.DataDirectory,
                runtime._log,
                runtime.RaiseChanged));
        }

        private static ModIcon? ResolveManifestIcon(string? rawIcon, string modDir)
        {
            if (string.IsNullOrWhiteSpace(rawIcon))
                return null;

            var trimmed = rawIcon.Trim();
            if (trimmed.Length <= 2 && !trimmed.Contains('.') && !trimmed.Contains('\\') && !trimmed.Contains('/'))
                return ModIcon.FromGlyph(trimmed);

            try
            {
                var full = Path.GetFullPath(Path.Combine(modDir, trimmed));
                var root = Path.GetFullPath(modDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                    return ModIcon.FromImageFile(full);
            }
            catch (Exception)
            {
                // Негодный путь к иконке в манифесте — откатываемся к запасному значку.
            }

            return null;
        }

        public int ApiVersion => ModApiVersion.Current;

        public string HostVersion => UpdateCheck.Current;

        public ModMetadata Mod { get; }

        public bool IsDarkTheme => _runtime._isDarkTheme();

        public event Action? ThemeChanged
        {
            add { lock (_themeSync) _themeChanged += value; }
            remove { lock (_themeSync) _themeChanged -= value; }
        }

        public void RegisterTab(ModTab tab)
        {
            if (tab is null || string.IsNullOrWhiteSpace(tab.Id) || string.IsNullOrWhiteSpace(tab.Title) || tab.CreateView is null)
                return;

            var cleanId = tab.Id.Trim();
            var sectionKey = $"mod:{_installed.Id}:{cleanId}";
            bool notify;

            lock (_runtime._loadedSync)
            {
                if (_loaded.Tabs.Any(t => string.Equals(t.SectionKey, sectionKey, StringComparison.OrdinalIgnoreCase)))
                    return;

                var icon = tab.Icon ?? ModIcon.FromGlyph(string.IsNullOrWhiteSpace(tab.Glyph) ? DefaultModGlyph : tab.Glyph.Trim());

                _loaded.Tabs.Add(new RegisteredModTab(
                    _installed.Id,
                    Mod.Name,
                    cleanId,
                    sectionKey,
                    tab.Title.Trim(),
                    icon,
                    tab.Placement,
                    tab.Tooltip,
                    tab.CreateView));

                notify = _loaded.Active;
            }

            if (notify)
                _runtime.RaiseTabsChanged();
        }

        public void SetTabBadge(string tabId, bool shown)
        {
            if (string.IsNullOrWhiteSpace(tabId))
                return;

            bool changed;

            lock (_runtime._loadedSync)
            {
                var tab = _loaded.Tabs.FirstOrDefault(t => string.Equals(t.TabId, tabId.Trim(), StringComparison.OrdinalIgnoreCase));
                changed = tab is not null && tab.BadgeShown != shown;
                if (changed)
                    tab!.BadgeShown = shown;
            }

            if (changed)
                _runtime.RaiseTabsChanged();
        }

        public void RegisterRailButton(ModRailButton button)
        {
            if (button is null || string.IsNullOrWhiteSpace(button.Id) || string.IsNullOrWhiteSpace(button.Title) || button.OnClick is null)
                return;

            bool notify;

            lock (_runtime._loadedSync)
            {
                if (_loaded.RailButtons.Any(b => string.Equals(b.Button.Id, button.Id, StringComparison.OrdinalIgnoreCase)))
                    return;

                _loaded.RailButtons.Add(new RegisteredRailButton(_installed.Id, Mod.Name, button));
                notify = _loaded.Active;
            }

            if (notify)
                _runtime.RaiseTabsChanged();
        }

        public void RegisterHomeAction(ModHomeAction action)
        {
            if (action is null || string.IsNullOrWhiteSpace(action.Id) || string.IsNullOrWhiteSpace(action.Title) || action.OnClick is null)
                return;

            bool notify;

            lock (_runtime._loadedSync)
            {
                if (_loaded.HomeActions.Any(a => string.Equals(a.Action.Id, action.Id, StringComparison.OrdinalIgnoreCase)))
                    return;

                _loaded.HomeActions.Add(new RegisteredHomeAction(_installed.Id, Mod.Name, action));
                notify = _loaded.Active;
            }

            if (notify)
                _runtime.RaiseChanged();
        }

        public void RegisterTrayItem(ModTrayItem item)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Title) || item.OnClick is null)
                return;

            lock (_runtime._loadedSync)
            {
                if (_loaded.TrayItems.Any(t => string.Equals(t.Item.Id, item.Id, StringComparison.OrdinalIgnoreCase)))
                    return;

                _loaded.TrayItems.Add(new RegisteredTrayItem(_installed.Id, Mod.Name, item));
            }
        }

        public void RegisterSearchTask(ModSearchTask task)
        {
            if (task is null || string.IsNullOrWhiteSpace(task.Id) || string.IsNullOrWhiteSpace(task.Title) || task.OnSelect is null)
                return;

            lock (_runtime._loadedSync)
            {
                if (_loaded.SearchTasks.Any(t => string.Equals(t.Task.Id, task.Id, StringComparison.OrdinalIgnoreCase)))
                    return;

                _loaded.SearchTasks.Add(new RegisteredSearchTask(_installed.Id, Mod.Name, task));
            }
        }

        public void RegisterDoctorCheck(string sectionTitle, Func<IReadOnlyList<ModDoctorItem>> check)
        {
            if (string.IsNullOrWhiteSpace(sectionTitle) || check is null)
                return;

            lock (_runtime._loadedSync)
                _loaded.DoctorChecks.Add(new RegisteredDoctorCheck(_installed.Id, Mod.Name, sectionTitle.Trim(), check));
        }

        public void RegisterSingBoxHook(Action<SingBoxHookContext> hook)
        {
            if (hook is null)
                return;

            lock (_runtime._loadedSync)
                _loaded.SingBoxHooks.Add(hook);
        }

        public void RegisterSupervisorService(ModProcessServiceSpec service)
        {
            if (service is null || string.IsNullOrWhiteSpace(service.Name) || string.IsNullOrWhiteSpace(service.ExecutablePath))
                return;

            bool sync;

            lock (_runtime._loadedSync)
            {
                var trimmedName = service.Name.Trim();
                int existing = _loaded.SupervisorServices.FindIndex(s =>
                    string.Equals(s.Spec.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase));
                var staged = new StagedModService(_installed.Id, _installed.Directory, service);

                if (existing >= 0)
                    _loaded.SupervisorServices[existing] = staged;
                else
                    _loaded.SupervisorServices.Add(staged);

                sync = _loaded.Active;
            }

            if (sync)
                _runtime.SyncStagedSupervisorServices();
        }

        public void UnregisterSupervisorService(string serviceName)
        {
            if (string.IsNullOrWhiteSpace(serviceName))
                return;

            var trimmedName = serviceName.Trim();
            bool sync;

            lock (_runtime._loadedSync)
            {
                int removed = _loaded.SupervisorServices.RemoveAll(s =>
                    string.Equals(s.Spec.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase));
                sync = removed > 0 && _loaded.Active;
            }

            if (sync)
                _runtime.SyncStagedSupervisorServices();
        }

        public void RegisterDnsResolver(ModDnsResolver resolver)
        {
            if (resolver is null)
                return;

            lock (_runtime._loadedSync)
            {
                if (!ReferenceEquals(_loaded.Context, this))
                    return;
            }

            if (!CustomDnsResolvers.TryRegister(
                    _installed.Id,
                    resolver.Id,
                    resolver.Name,
                    resolver.Note,
                    resolver.Type,
                    resolver.Host,
                    resolver.Port,
                    resolver.ServerName,
                    resolver.Path,
                    resolver.BypassProcessNames,
                    resolver.BypassHosts,
                    out var registered,
                    out var error)
                || registered is null)
            {
                _runtime._log($"мод «{_installed.Id}»: DNS-резолвер отклонён — {error ?? "некорректные параметры"}");
                return;
            }

            bool notify;
            lock (_runtime._loadedSync)
            {
                _loaded.DnsResolvers.RemoveAll(d => string.Equals(d.FullId, registered.Id, StringComparison.OrdinalIgnoreCase));
                _loaded.DnsResolvers.Add((registered.Id, registered.LocalId, registered.Host, resolver));
                notify = _loaded.Active;
            }

            _runtime._log($"мод «{_installed.Id}» зарегистрировал DNS-резолвер «{registered.Name}» ({registered.ProtocolLabel} {registered.EndpointDisplay})");

            if (notify)
                _runtime.RaiseChanged();
        }

        public void RegisterTunnelExit(Func<ModTunnelExit?> provider)
        {
            if (provider is null)
                return;

            lock (_runtime._loadedSync)
                _loaded.TunnelExitProviders.Add(provider);
        }

        public void RegisterProtocol(ModProtocolHandler handler)
        {
            if (handler is null
                || string.IsNullOrWhiteSpace(handler.Scheme)
                || string.IsNullOrWhiteSpace(handler.DisplayName)
                || handler.ParseKey is null)
                return;

            var cleanScheme = handler.Scheme.Trim().ToLowerInvariant();
            var normalized = handler with { Scheme = cleanScheme, DisplayName = handler.DisplayName.Trim() };

            // Не даём одному моду перехватить схему, уже зарегистрированную другим активным модом.
            lock (_runtime._loadedSync)
            {
                bool takenByOther = _runtime._loaded.Any(kv =>
                    !string.Equals(kv.Key, _installed.Id, StringComparison.OrdinalIgnoreCase)
                    && kv.Value.Active
                    && kv.Value.ProtocolHandlers.Any(h => string.Equals(h.Scheme, cleanScheme, StringComparison.OrdinalIgnoreCase)));

                if (takenByOther)
                {
                    _runtime._log($"мод «{_installed.Id}»: схема протокола «{cleanScheme}» уже занята другим активным модом");
                    return;
                }
            }

            bool ok = CustomKeyProtocols.Register(cleanScheme, rawUri =>
            {
                var (parsed, err) = normalized.ParseKey(rawUri);
                if (parsed is null)
                    return (null, err ?? $"ключ '{cleanScheme}://' не разобрался");

                if (string.IsNullOrWhiteSpace(parsed.Name)
                    || string.IsNullOrWhiteSpace(parsed.LocalHost)
                    || parsed.LocalPort is < 1 or > 65535)
                {
                    return (null, "некорректные параметры локального выхода протокола");
                }

                var trimmedRaw = rawUri.Trim();
                var keyIdentity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trimmedRaw))).ToLowerInvariant();

                var server = new ProxyServer
                {
                    Protocol = ProxyProtocol.Socks,
                    SocksVersion = "5",
                    Tag = parsed.Name.Trim(),
                    Host = parsed.LocalHost.Trim(),
                    Port = (ushort)parsed.LocalPort,
                    Credential = parsed.LocalUsername ?? string.Empty,
                    Password = parsed.LocalPassword,
                    Security = "none",
                    Transport = "tcp",
                    CustomProtocolScheme = cleanScheme,
                    CustomProtocolName = string.IsNullOrWhiteSpace(parsed.ProtocolName) ? normalized.DisplayName : parsed.ProtocolName.Trim(),
                    CustomTransportLabel = string.IsNullOrWhiteSpace(parsed.TransportLabel) ? null : parsed.TransportLabel.Trim(),
                    CustomDisplayAddress = string.IsNullOrWhiteSpace(parsed.DisplayAddress) ? null : parsed.DisplayAddress.Trim(),
                    CustomRawKey = trimmedRaw,
                    CustomKeyIdentity = keyIdentity,
                    CustomBypassProcessNames = parsed.BypassProcessNames ?? [],
                    CustomBypassHosts = parsed.BypassHosts ?? [],
                };

                return (server, null);
            });

            if (!ok)
            {
                _runtime._log($"мод «{_installed.Id}»: не удалось зарегистрировать схему протокола «{cleanScheme}» (зарезервирована или некорректна)");
                return;
            }

            lock (_runtime._loadedSync)
            {
                _loaded.ProtocolHandlers.RemoveAll(h => string.Equals(h.Scheme, cleanScheme, StringComparison.OrdinalIgnoreCase));
                _loaded.ProtocolHandlers.Add(normalized);
            }

            _runtime._log($"мод «{_installed.Id}» зарегистрировал протокол «{normalized.DisplayName}» ({cleanScheme}://) для «Отдельных ключей»");
        }

        public bool AddVpnKey(string rawKey, out string message)
        {
            message = string.Empty;
            var trimmed = rawKey?.Trim() ?? string.Empty;
            if (trimmed.Length == 0)
            {
                message = "Пустая строка ключа.";
                return false;
            }

            int schemeEnd = trimmed.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd <= 0)
            {
                message = "Ключ должен начинаться со схемы протокола (например, scheme://…).";
                return false;
            }

            var scheme = trimmed[..schemeEnd].Trim().ToLowerInvariant();
            bool ownsScheme;
            lock (_runtime._loadedSync)
            {
                ownsScheme = _loaded.ProtocolHandlers.Any(h => string.Equals(h.Scheme, scheme, StringComparison.OrdinalIgnoreCase));
            }

            if (!ownsScheme)
            {
                message = $"Мод может добавлять в «Отдельные ключи» только ключи своей зарегистрированной схемы.";
                return false;
            }

            if (!ProxyUriParser.TryParse(trimmed, out var server, out var error) || server is null)
            {
                message = error ?? "Ключ не прошёл проверку.";
                return false;
            }

            try
            {
                var book = SubscriptionBook.Load();
                if (book.Keys.Contains(trimmed, StringComparer.Ordinal))
                {
                    message = $"Ключ «{server.Tag}» уже есть в «Отдельных ключах» на вкладке «VPN».";
                    return true;
                }

                SubscriptionBook.SaveKeys([.. book.Keys, trimmed], inPool: true);
                _runtime._log($"мод «{_installed.Id}» добавил ключ «{server.Tag}» ({scheme}://) в «Отдельные ключи»");
                _runtime.RaiseChanged();
                message = $"Ключ «{server.Tag}» добавлен в «Отдельные ключи» на вкладке «VPN».";
                return true;
            }
            catch (Exception ex)
            {
                message = "Не удалось сохранить ключ: " + LogSecrets.Scrub(ex.GetBaseException().Message);
                return false;
            }
        }

        public IReadOnlyList<string> GetVpnKeys(string scheme)
        {
            if (string.IsNullOrWhiteSpace(scheme))
                return [];

            var cleanScheme = scheme.Trim().ToLowerInvariant();

            // Мод имеет право читать только ключи своей зарегистрированной схемы,
            // чтобы не получать доступа к VLESS/Trojan-ключам пользователя.
            bool ownsScheme;
            lock (_runtime._loadedSync)
            {
                ownsScheme = _loaded.ProtocolHandlers.Any(h => string.Equals(h.Scheme, cleanScheme, StringComparison.OrdinalIgnoreCase));
            }

            if (!ownsScheme)
                return [];

            try
            {
                var prefix = cleanScheme + "://";
                return SubscriptionBook.Load().Keys
                    .Where(k => k.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            catch (Exception)
            {
                return [];
            }
        }

        public void Log(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            _runtime._log($"[{_installed.Id}] {LogSecrets.Scrub(message)}");
        }

        public void OpenSection(string sectionKey)
        {
            if (string.IsNullOrWhiteSpace(sectionKey))
                return;

            _runtime._openSection?.Invoke(sectionKey);
        }

        public void OfferEnginesRestart(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                return;

            var trimmed = reason.Trim();
            _runtime._offerRestartNotice?.Invoke(new ModRestartNotice(
                Key: $"ext:mod-msg:{RestartOffer.NormalizeKeyPart(_installed.Id)}:{RestartOffer.NormalizeKeyPart(trimmed)}",
                Label: trimmed,
                OldValue: string.Empty,
                NewValue: "применится после перезапуска",
                BalloonTitle: trimmed));
            _runtime._offerRestart?.Invoke(trimmed);
        }

        public IModAutomation Automation => _runtime._automation.Value;

        public void RegisterAutomationAction(ModAutomationAction action)
        {
            if (action is null
                || string.IsNullOrWhiteSpace(action.Id)
                || string.IsNullOrWhiteSpace(action.Title)
                || action.Execute is null)
            {
                return;
            }

            var normalized = action with { Id = action.Id.Trim(), Title = action.Title.Trim() };
            lock (_runtime._loadedSync)
            {
                _loaded.AutomationActions.RemoveAll(a =>
                    string.Equals(a.Action.Id, normalized.Id, StringComparison.OrdinalIgnoreCase));
                _loaded.AutomationActions.Add(new RegisteredAutomationAction(_installed.Id, Mod.Name, normalized));
            }
        }

        public void SetNeedsDnsEngine(bool required)
        {
            lock (_runtime._loadedSync)
            {
                // Не позволяем фоновому потоку уже выключенного экземпляра мода
                // заново поднять требование DNS-движка после Disable / ShutdownAll.
                if (!ReferenceEquals(_loaded.Context, this))
                    return;

                _loaded.NeedsDnsEngine = required;
                CustomDnsResolvers.SetDnsEngineRequired(_installed.Id, required);
            }
        }

        public System.Net.IWebProxy? GetTunnelProxy() => UpdateRun.TunnelForDownload();

        public IModProxyTools ProxyTools => _proxyTools.Value;

        public void RaiseThemeChanged()
        {
            Action? snapshot;
            lock (_themeSync)
                snapshot = _themeChanged;

            if (snapshot is null)
                return;

            foreach (var handler in snapshot.GetInvocationList())
            {
                try
                {
                    ((Action)handler)();
                }
                catch (Exception ex)
                {
                    _runtime._log($"ошибка обработчика смены темы в моде «{_installed.Id}»: {LogSecrets.Scrub(ex.GetBaseException().Message)}");
                }
            }
        }

        public void ClearThemeHandlers()
        {
            lock (_themeSync)
                _themeChanged = null;
        }
    }
}

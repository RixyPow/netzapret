using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using NetZapret.Core.Mods;
using NetZapret.Core.Updates;
using NetZapret.ModApi;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Mods;

/// <summary>Вкладка в боковом меню, зарегистрированная работающим модом.</summary>
internal sealed record RegisteredModTab(
    string ModId,
    string ModName,
    string TabId,
    string SectionKey,
    string Title,
    string Glyph,
    Func<FrameworkElement> CreateView);

/// <summary>Состояние одного установленного мода в текущем запуске программы.</summary>
internal sealed record ModEntryState
{
    public required InstalledMod Installed { get; init; }

    public required ModTrust Trust { get; init; }

    public required bool Enabled { get; init; }

    public required bool HashTrusted { get; init; }

    /// <summary>Сборка этого мода была загружена в память текущего процесса.</summary>
    public required bool LoadedInMemory { get; init; }

    /// <summary>Мод сейчас активен (прошёл Initialize и не остановлен).</summary>
    public required bool Active { get; init; }

    public required bool HasSettingsView { get; init; }

    public required bool PendingDelete { get; init; }

    public required bool PendingInstall { get; init; }

    public string? RuntimeError { get; init; }

    public IReadOnlyList<RegisteredModTab> Tabs { get; init; } = [];
}

/// <summary>Итог попытки включить мод.</summary>
internal sealed record ModToggleResult(bool Ok, bool NeedsConfirmation, string Message);

/// <summary>
/// Загрузчик и менеджер жизненного цикла модов NetZapret.
/// </summary>
/// <remarks>
/// <para>
/// Живёт на уровне приложения (<see cref="Current"/>), а не окна: главное окно
/// через минуту в трее закрывается и пересоздаётся заново, а загруженные моды
/// остаются в работе и их вкладки автоматически появляются в новом окне.
/// </para>
/// <para>
/// Каждый вызов стороннего кода (<c>Initialize</c>, <c>Shutdown</c>,
/// <c>CreateView</c>, <c>CreateSettingsView</c>, обработчики смены темы) обёрнут
/// в <c>try/catch</c>: сбой одного мода помечает его ошибкой и не роняет окно.
/// </para>
/// </remarks>
internal sealed class ModRuntime
{
    /// <summary>Ключ запуска без загрузки модов (безопасный режим).</summary>
    public const string NoModsSwitch = "--no-mods";

    /// <summary>Значок вкладки мода по умолчанию (знак пазла из Segoe Fluent/MDL2).</summary>
    public const string DefaultModGlyph = "\uEA86";

    private readonly string _modsDirectory;
    private readonly string _statePath;
    private readonly string _crashLockPath;
    private readonly string _stagingRoot;
    private readonly Action<string> _log;
    private readonly Action<string>? _openSection;
    private readonly Func<bool> _isDarkTheme;

    private readonly Dictionary<string, LoadedMod> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ModEntryState> _entries = [];

    public ModRuntime(
        string? modsDirectory = null,
        string? statePath = null,
        string? crashLockPath = null,
        string? stagingRoot = null,
        Action<string>? log = null,
        Action<string>? openSection = null,
        Func<bool>? isDarkTheme = null)
    {
        _modsDirectory = Path.GetFullPath(modsDirectory ?? ModDiscovery.DefaultDirectory);
        _statePath = Path.GetFullPath(statePath ?? ModsState.DefaultPath);
        _crashLockPath = Path.GetFullPath(crashLockPath ?? ModCrashGuard.DefaultLockPath);
        _stagingRoot = Path.GetFullPath(stagingRoot ?? ModInstaller.StagingRoot);
        _log = log ?? (msg => Journal.Write("моды", msg));
        _openSection = openSection;
        _isDarkTheme = isDarkTheme ?? (() => Themes.IsDark);
    }

    /// <summary>Общий экземпляр для приложения NetZapret.</summary>
    public static ModRuntime Current { get; private set; } = new();

    /// <summary>Заменяет общий экземпляр при запуске приложения (с привязкой к окну).</summary>
    internal static void AttachApplicationHost(Action<string> openSection)
    {
        Current = new ModRuntime(openSection: openSection);
    }

    /// <summary>Работаем в безопасном режиме — моды не загружались.</summary>
    public bool SafeMode { get; private set; }

    /// <summary>Идентификатор мода, на загрузке которого аварийно прервался прошлый запуск.</summary>
    public string? CrashCulprit { get; private set; }

    /// <summary>Есть выгруженные/удалённые/обновлённые моды, требующие перезапуска окна.</summary>
    public bool RestartRecommended { get; private set; }

    public string ModsDirectory => _modsDirectory;

    public string StatePath => _statePath;

    public string StagingRoot => _stagingRoot;

    /// <summary>Все установленные моды и их текущее состояние.</summary>
    public IReadOnlyList<ModEntryState> Entries => _entries;

    /// <summary>Все вкладки, зарегистрированные активными модами.</summary>
    public IReadOnlyList<RegisteredModTab> ActiveTabs =>
        _entries.Where(e => e.Active).SelectMany(e => e.Tabs).ToList();

    /// <summary>Срабатывает при изменении списка модов, их состояния или вкладок.</summary>
    public event Action? Changed;

    /// <summary>Срабатывает, когда нужно перестроить список вкладок модов в меню окна.</summary>
    public event Action? TabsChanged;

    /// <summary>
    /// Запускается на старте приложения: применяет отложенные операции,
    /// проверяет предохранитель и загружает включённые проверенные моды.
    /// </summary>
    public void Startup(bool noMods)
    {
        var pendingLog = ModInstaller.ApplyPending(_modsDirectory, _statePath);

        foreach (var line in pendingLog)
            _log(line);

        var previousCrash = ModCrashGuard.ConsumePreviousCrash(_crashLockPath);

        if (previousCrash is not null)
        {
            SafeMode = true;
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
            _log("запуск с ключом --no-mods: моды отключены");
            RefreshSnapshots();
            return;
        }

        var installed = ModDiscovery.Scan(_modsDirectory);
        var state = ModsState.Load(_statePath);

        foreach (var mod in installed)
        {
            if (mod.Problem is not null || mod.Manifest is null || mod.EntryPath is null)
                continue;

            if (!state.IsEnabled(mod.Id))
                continue;

            if (!state.IsHashTrusted(mod.Id, mod.EntrySha256))
            {
                _log($"мод «{mod.Id}» пропущен: изменился файл сборки, требуется повторное подтверждение");
                continue;
            }

            ModCrashGuard.BeginMod(mod.Id, _crashLockPath);
            TryLoadAndStart(mod);
        }

        ModCrashGuard.FinishAll(_crashLockPath);
        RefreshSnapshots();
        TabsChanged?.Invoke();
    }

    /// <summary>Перечитывает папку модов на диске без перезагрузки уже работающих сборок.</summary>
    public void Rescan()
    {
        RefreshSnapshots();
        Changed?.Invoke();
    }

    /// <summary>Проверяет, загружалась ли сборка мода в текущий процесс.</summary>
    public bool IsLoadedInMemory(string modId) => _loaded.ContainsKey(modId);

    /// <summary>
    /// Включает мод. Для неподтверждённой сборки (сторонний мод или изменённый файл)
    /// требует явного <paramref name="confirmedByUser"/>.
    /// </summary>
    public ModToggleResult Enable(string modId, bool confirmedByUser)
    {
        var folder = Path.Combine(_modsDirectory, modId);

        if (!Directory.Exists(folder))
            return new ModToggleResult(false, false, "Папка мода не найдена.");

        var mod = ModDiscovery.InspectFolder(folder, modId);

        if (mod.Problem is not null || mod.Manifest is null || mod.EntryPath is null || mod.EntrySha256 is null)
            return new ModToggleResult(false, false, mod.Problem ?? "Мод повреждён и не может быть загружен.");

        var state = ModsState.Load(_statePath);

        if (state.PendingDeletes.Contains(modId, StringComparer.OrdinalIgnoreCase))
            return new ModToggleResult(false, false, "Мод ожидает удаления — перезапустите окно.");

        bool alreadyTrusted = state.IsHashTrusted(modId, mod.EntrySha256);

        if (!alreadyTrusted && !confirmedByUser)
            return new ModToggleResult(false, NeedsConfirmation: true, "Требуется подтверждение запуска стороннего мода.");

        state.WithEnabled(modId, enabled: true, trustedEntrySha256: mod.EntrySha256).Save(_statePath);

        if (SafeMode)
        {
            RestartRecommended = true;
            RefreshSnapshots();
            Changed?.Invoke();
            return new ModToggleResult(true, false, "Мод включён в настройках и запустится после обычного перезапуска окна.");
        }

        var error = TryLoadAndStart(mod);
        RefreshSnapshots();
        Changed?.Invoke();
        TabsChanged?.Invoke();

        return error is null
            ? new ModToggleResult(true, false, $"Мод «{mod.DisplayName}» включён.")
            : new ModToggleResult(false, false, $"Ошибка запуска мода: {error}");
    }

    /// <summary>Выключает мод, останавливает его и убирает его вкладки из меню.</summary>
    public string Disable(string modId)
    {
        var state = ModsState.Load(_statePath);
        state.WithEnabled(modId, enabled: false).Save(_statePath);

        if (_loaded.TryGetValue(modId, out var loaded) && loaded.Active)
        {
            try
            {
                loaded.Instance?.Shutdown();
            }
            catch (Exception ex)
            {
                _log($"ошибка остановки мода «{modId}»: {LogSecrets.Scrub(ex.GetBaseException().Message)}");
            }

            loaded.Active = false;
            loaded.Tabs.Clear();
            loaded.Context?.ClearThemeHandlers();
            RestartRecommended = true;
            _log($"мод «{modId}» отключён (сборка освободится после перезапуска окна)");
        }

        RefreshSnapshots();
        Changed?.Invoke();
        TabsChanged?.Invoke();

        return _loaded.ContainsKey(modId)
            ? "Мод выключен. Файл сборки полностью освободится после перезапуска окна."
            : "Мод выключен.";
    }

    /// <summary>Удаляет мод или ставит в очередь удаления при перезапуске окна.</summary>
    public ModInstallResult Uninstall(string modId)
    {
        if (_loaded.TryGetValue(modId, out var loaded) && loaded.Active)
            Disable(modId);

        var result = ModInstaller.Uninstall(modId, IsLoadedInMemory(modId), _modsDirectory, _statePath);

        if (result.RestartRequired)
            RestartRecommended = true;

        RefreshSnapshots();
        Changed?.Invoke();
        TabsChanged?.Invoke();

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
            stagingRoot: _stagingRoot);

        if (result.Ok)
        {
            if (result.RestartRequired)
            {
                RestartRecommended = true;
            }
            else if (!SafeMode && result.Manifest is { } manifest)
            {
                var inspected = ModDiscovery.InspectFolder(Path.Combine(_modsDirectory, manifest.Id), manifest.Id);

                if (inspected.Problem is null)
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

        RefreshSnapshots();
        Changed?.Invoke();
        TabsChanged?.Invoke();

        return result;
    }

    /// <summary>Устанавливает локальный архив мода (<c>.nzmod</c> / <c>.zip</c>).</summary>
    public ModInstallResult InstallFromFile(string archivePath)
    {
        // Сначала пробуем поставить, не зная id заранее — если мод уже загружен, узнаем после чтения.
        var preview = PeekArchiveId(archivePath);
        bool loaded = preview is not null && IsLoadedInMemory(preview);

        var result = ModInstaller.InstallFromArchive(
            archivePath,
            trust: ModTrust.Unverified,
            isCurrentlyLoaded: loaded,
            enableAfterInstall: false,
            modsDirectory: _modsDirectory,
            statePath: _statePath,
            stagingRoot: _stagingRoot);

        if (result.RestartRequired)
            RestartRecommended = true;

        RefreshSnapshots();
        Changed?.Invoke();

        return result;
    }

    /// <summary>Ищет зарегистрированную вкладку мода по полному ключу раздела.</summary>
    public RegisteredModTab? FindTab(string sectionKey) =>
        ActiveTabs.FirstOrDefault(t => string.Equals(t.SectionKey, sectionKey, StringComparison.Ordinal));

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

        if (!_loaded.TryGetValue(modId, out var loaded) || !loaded.Active || loaded.Instance is null)
        {
            error = "Мод не запущен.";
            return null;
        }

        try
        {
            return loaded.Instance.CreateSettingsView();
        }
        catch (Exception ex)
        {
            error = LogSecrets.Scrub(ex.GetBaseException().Message);
            _log($"ошибка настроек мода «{modId}»: {error}");
            RecordRuntimeError(modId, error);
            return null;
        }
    }

    /// <summary>Извещает все активные моды о смене темы оформления.</summary>
    public void NotifyThemeChanged()
    {
        foreach (var (id, loaded) in _loaded)
        {
            if (!loaded.Active || loaded.Context is null)
                continue;

            try
            {
                loaded.Context.RaiseThemeChanged();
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
        foreach (var (id, loaded) in _loaded)
        {
            if (!loaded.Active)
                continue;

            try
            {
                loaded.Instance?.Shutdown();
            }
            catch (Exception ex)
            {
                _log($"ошибка остановки мода «{id}»: {LogSecrets.Scrub(ex.GetBaseException().Message)}");
            }

            loaded.Active = false;
            loaded.Tabs.Clear();
            loaded.Context?.ClearThemeHandlers();
        }
    }

    private string? TryLoadAndStart(InstalledMod mod)
    {
        if (mod.Manifest is null || mod.EntryPath is null)
            return mod.Problem ?? "Манифест мода не прочитан.";

        try
        {
            Directory.CreateDirectory(mod.DataDirectory);

            if (!_loaded.TryGetValue(mod.Id, out var loaded))
            {
                var context = new ModLoadContext(mod.Id, mod.EntryPath);
                var assembly = context.LoadFromAssemblyPath(mod.EntryPath);
                var modType = FindModType(assembly);

                if (modType is null)
                {
                    var missing = "В сборке не найден публичный класс, реализующий IMod с конструктором без параметров.";
                    _loaded[mod.Id] = new LoadedMod(context, null) { RuntimeError = missing };
                    _log($"мод «{mod.Id}»: {missing}");
                    return missing;
                }

                loaded = new LoadedMod(context, modType);
                _loaded[mod.Id] = loaded;
            }
            else if (loaded.Active)
            {
                return null;
            }

            if (loaded.ModType is null)
                return loaded.RuntimeError ?? "Не удалось найти класс IMod.";

            var instance = (IMod)Activator.CreateInstance(loaded.ModType)!;
            var hostContext = new ModHostContext(this, mod, loaded);

            loaded.Tabs.Clear();
            loaded.RuntimeError = null;
            loaded.Instance = instance;
            loaded.Context = hostContext;
            loaded.HasSettingsView = HasOwnSettingsView(loaded.ModType);

            instance.Initialize(hostContext);
            loaded.Active = true;

            _log($"загружен мод «{mod.Id}» {mod.Manifest.Version} (вкладок: {loaded.Tabs.Count})");
            return null;
        }
        catch (Exception ex)
        {
            var message = LogSecrets.Scrub(ex.GetBaseException().Message);

            if (_loaded.TryGetValue(mod.Id, out var existing))
            {
                existing.Active = false;
                existing.Tabs.Clear();
                existing.RuntimeError = message;
            }
            else
            {
                _loaded[mod.Id] = new LoadedMod(null, null) { RuntimeError = message };
            }

            _log($"сбой загрузки мода «{mod.Id}»: {message}");
            return message;
        }
    }

    private void RecordRuntimeError(string modId, string message)
    {
        if (_loaded.TryGetValue(modId, out var loaded))
            loaded.RuntimeError = message;

        RefreshSnapshots();
        Changed?.Invoke();
    }

    private void RefreshSnapshots()
    {
        var installed = ModDiscovery.Scan(_modsDirectory);
        var state = ModsState.Load(_statePath);

        if (state.PendingDeletes.Count > 0 || state.PendingInstalls.Count > 0)
            RestartRecommended = true;

        _entries.Clear();

        foreach (var mod in installed)
        {
            _loaded.TryGetValue(mod.Id, out var loaded);

            _entries.Add(new ModEntryState
            {
                Installed = mod,
                Trust = state.TrustOf(mod.Id, mod.EntrySha256),
                Enabled = state.IsEnabled(mod.Id),
                HashTrusted = state.IsHashTrusted(mod.Id, mod.EntrySha256),
                LoadedInMemory = loaded?.LoadContext is not null,
                Active = loaded?.Active == true,
                HasSettingsView = loaded is { Active: true, HasSettingsView: true },
                PendingDelete = state.PendingDeletes.Contains(mod.Id, StringComparer.OrdinalIgnoreCase),
                PendingInstall = state.PendingInstalls.ContainsKey(mod.Id),
                RuntimeError = loaded?.RuntimeError,
                Tabs = loaded is { Active: true } ? loaded.Tabs.ToList() : [],
            });
        }
    }

    private static Type? FindModType(Assembly assembly)
    {
        Type[] types;
        try
        {
            types = assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
        }

        return types.FirstOrDefault(t =>
            t.IsClass
            && !t.IsAbstract
            && typeof(IMod).IsAssignableFrom(t)
            && t.GetConstructor(Type.EmptyTypes) is not null);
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

            foreach (var entry in zip.Entries)
            {
                var path = entry.FullName.Replace('\\', '/').TrimStart('/');

                if (string.Equals(path, ModManifest.FileName, StringComparison.OrdinalIgnoreCase)
                    || (path.Count(c => c == '/') == 1 && path.EndsWith("/" + ModManifest.FileName, StringComparison.OrdinalIgnoreCase)))
                {
                    using var reader = new StreamReader(entry.Open());
                    var manifest = ModManifest.Parse(reader.ReadToEnd(), out var error);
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
        var panel = new StackPanel { Margin = new Thickness(32, 28, 32, 28) };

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
        return panel;
    }

    private sealed class LoadedMod(ModLoadContext? loadContext, Type? modType)
    {
        public ModLoadContext? LoadContext { get; } = loadContext;

        public Type? ModType { get; } = modType;

        public IMod? Instance { get; set; }

        public ModHostContext? Context { get; set; }

        public bool Active { get; set; }

        public bool HasSettingsView { get; set; }

        public string? RuntimeError { get; set; }

        public List<RegisteredModTab> Tabs { get; } = [];
    }

    private sealed class ModHostContext : IModContext
    {
        private readonly ModRuntime _runtime;
        private readonly InstalledMod _installed;
        private readonly LoadedMod _loaded;
        private Action? _themeChanged;

        public ModHostContext(ModRuntime runtime, InstalledMod installed, LoadedMod loaded)
        {
            _runtime = runtime;
            _installed = installed;
            _loaded = loaded;

            var m = installed.Manifest!;
            Mod = new ModMetadata(
                m.Id,
                m.Name,
                m.Version,
                m.Author,
                m.Description,
                installed.Directory,
                installed.DataDirectory);
        }

        public int ApiVersion => ModApiVersion.Current;

        public string HostVersion => UpdateCheck.Current;

        public ModMetadata Mod { get; }

        public bool IsDarkTheme => _runtime._isDarkTheme();

        public event Action? ThemeChanged
        {
            add => _themeChanged += value;
            remove => _themeChanged -= value;
        }

        public void RegisterTab(ModTab tab)
        {
            if (tab is null || string.IsNullOrWhiteSpace(tab.Id) || string.IsNullOrWhiteSpace(tab.Title) || tab.CreateView is null)
                return;

            var cleanId = tab.Id.Trim();
            var sectionKey = $"mod:{_installed.Id}:{cleanId}";

            if (_loaded.Tabs.Any(t => string.Equals(t.SectionKey, sectionKey, StringComparison.OrdinalIgnoreCase)))
                return;

            var glyph = string.IsNullOrWhiteSpace(tab.Glyph) ? DefaultModGlyph : tab.Glyph.Trim();

            _loaded.Tabs.Add(new RegisteredModTab(
                _installed.Id,
                Mod.Name,
                cleanId,
                sectionKey,
                tab.Title.Trim(),
                glyph,
                tab.CreateView));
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

        public void RaiseThemeChanged() => _themeChanged?.Invoke();

        public void ClearThemeHandlers() => _themeChanged = null;
    }
}

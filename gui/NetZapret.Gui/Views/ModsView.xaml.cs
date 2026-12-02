using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;
using NetZapret.Core.Mods;
using NetZapret.Core.Updates;
using NetZapret.Gui.Mods;

namespace NetZapret.Gui.Views;

/// <summary>Строка одобренного или авторского мода в списке «Каталог».</summary>
public sealed record CatalogModRow
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string VersionText { get; init; }

    public required string MetaLine { get; init; }

    public required string Description { get; init; }

    public Visibility DescriptionShown => string.IsNullOrWhiteSpace(Description) ? Visibility.Collapsed : Visibility.Visible;

    public required string TrustLabel { get; init; }

    public required Brush TrustBrush { get; init; }

    public string? SourceUrl { get; init; }

    public Visibility SourceShown => string.IsNullOrWhiteSpace(SourceUrl) ? Visibility.Collapsed : Visibility.Visible;

    public string ApiWarning { get; init; } = string.Empty;

    public Visibility ApiWarningShown => string.IsNullOrWhiteSpace(ApiWarning) ? Visibility.Collapsed : Visibility.Visible;

    public required string ActionLabel { get; init; }

    public required bool ActionEnabled { get; init; }

    public required bool IsAlreadyCurrent { get; init; }

    public Visibility PrimaryActionShown => IsAlreadyCurrent ? Visibility.Collapsed : Visibility.Visible;

    public Visibility InstalledActionShown => IsAlreadyCurrent ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Строка установленного мода в списке «Установленные».</summary>
public sealed record InstalledModRow
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string VersionText { get; init; }

    public required string AuthorLine { get; init; }

    public required string Description { get; init; }

    public Visibility DescriptionShown => string.IsNullOrWhiteSpace(Description) ? Visibility.Collapsed : Visibility.Visible;

    public required string TrustLabel { get; init; }

    public required Brush TrustBrush { get; init; }

    public required string StateLabel { get; init; }

    public required Brush StateBrush { get; init; }

    public string NoteText { get; init; } = string.Empty;

    public required Brush NoteBrush { get; init; }

    public Visibility NoteShown => string.IsNullOrWhiteSpace(NoteText) ? Visibility.Collapsed : Visibility.Visible;

    public string ContentLine { get; init; } = string.Empty;

    public Visibility ContentShown => string.IsNullOrWhiteSpace(ContentLine) ? Visibility.Collapsed : Visibility.Visible;

    public required bool Enabled { get; init; }

    public required bool CanToggle { get; init; }

    public required bool CanDelete { get; init; }

    public string? FirstTabKey { get; init; }

    public Visibility OpenTabShown => string.IsNullOrWhiteSpace(FirstTabKey) ? Visibility.Collapsed : Visibility.Visible;

    public required bool HasSettings { get; init; }

    public Visibility SettingsShown => HasSettings ? Visibility.Visible : Visibility.Collapsed;

    public string UpdateLabel { get; init; } = string.Empty;

    public Visibility UpdateShown => string.IsNullOrWhiteSpace(UpdateLabel) ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>
/// Раздел «Моды»: каталог авторских и одобренных модов, установка сторонних
/// архивов на свой риск и управление установленными модами.
/// </summary>
public partial class ModsView : UserControl
{
    private readonly ModRuntime _runtime;
    private readonly CancellationTokenSource _life = new();
    private readonly Dictionary<string, string> _busyDownloads = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<CatalogMod> _catalog = [];
    private string? _catalogNote;
    private bool _catalogLoaded;
    private bool _showInstalled;

    public ModsView()
        : this(ModRuntime.Current)
    {
    }

    internal ModsView(ModRuntime runtime)
    {
        _runtime = runtime;
        InitializeComponent();

        // Вкладка «Установленные» всегда открывается первой (даже если пока пустая).
        _showInstalled = true;
        InstalledTab.IsChecked = true;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        // Первая отрисовка без ожидания сети: установленные моды и локальный/кэшированный каталог.
        var offline = ModsCatalog.LoadOffline();
        _catalog = offline.Mods;
        RenderAll();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _runtime.Changed += OnRuntimeChanged;
        _runtime.Rescan();

        if (!_catalogLoaded)
        {
            _catalogLoaded = true;
            _ = FetchCatalogAsync();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _runtime.Changed -= OnRuntimeChanged;
        _life.Cancel();
    }

    private void OnRuntimeChanged() => Dispatcher.BeginInvoke(RenderAll);

    private async Task FetchCatalogAsync()
    {
        RefreshButton.IsEnabled = false;

        try
        {
            var result = await ModsCatalog.FetchAsync(_life.Token);

            if (_life.IsCancellationRequested)
                return;

            _catalog = result.Mods;
            _catalogNote = result.Warning;
            RenderAll();
        }
        catch (OperationCanceledException)
        {
            // Ушли со вкладки.
        }
        finally
        {
            if (!_life.IsCancellationRequested)
                RefreshButton.IsEnabled = true;
        }
    }

    private void RenderAll()
    {
        var entries = _runtime.Entries;

        // Баннеры состояния.
        if (_runtime.SafeMode)
        {
            SafeModeBanner.Visibility = Visibility.Visible;
            SafeModeText.Text = string.IsNullOrEmpty(_runtime.CrashCulprit)
                ? "Моды не загружались в этом запуске. Вы можете отключить проблемный мод и перезапустить окно."
                : $"Прошлый запуск прервался при загрузке мода «{_runtime.CrashCulprit}». Отключите или удалите его и перезапустите окно.";
        }
        else
        {
            SafeModeBanner.Visibility = Visibility.Collapsed;
        }

        RestartBanner.Visibility = _runtime.RestartRecommended && !_runtime.SafeMode
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Подписи подвкладок со счётчиками.
        CatalogTab.Content = _catalog.Count > 0 ? $"Каталог ({_catalog.Count})" : "Каталог";
        InstalledTab.Content = entries.Count > 0 ? $"Установленные ({entries.Count})" : "Установленные";

        CatalogPanel.Visibility = _showInstalled ? Visibility.Collapsed : Visibility.Visible;
        InstalledPanel.Visibility = _showInstalled ? Visibility.Visible : Visibility.Collapsed;

        var query = SearchBox.Text.Trim();
        RenderCatalog(entries, query);
        RenderInstalled(entries, query);
    }

    private void RenderCatalog(IReadOnlyList<ModEntryState> installed, string query)
    {
        var byId = installed.ToDictionary(e => e.Installed.Id, StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(_catalogNote))
        {
            CatalogNote.Text = _catalogNote;
            CatalogNote.Visibility = Visibility.Visible;
        }
        else
        {
            CatalogNote.Visibility = Visibility.Collapsed;
        }

        var filtered = _catalog
            .Where(m => Matches(query, m.Name, m.Author, m.Description, m.Id))
            .Select(m => BuildCatalogRow(m, byId.GetValueOrDefault(m.Id)))
            .ToList();

        CatalogList.ItemsSource = filtered;

        if (filtered.Count == 0)
        {
            CatalogEmpty.Visibility = Visibility.Visible;

            if (_catalog.Count > 0 && !string.IsNullOrEmpty(query))
            {
                CatalogEmptyTitle.Text = "По запросу ничего не нашлось";
                CatalogEmptyHint.Text = "Попробуйте другое название или очистите поле поиска.";
            }
            else
            {
                CatalogEmptyTitle.Text = "В официальном каталоге пока нет модов";
                CatalogEmptyHint.Text = "Авторские и одобренные моды появятся здесь по мере добавления в каталог. "
                    + "Сторонний архив (.nzmod или .zip) можно поставить кнопкой «Установить из файла…» или перетащить в это окно.";
            }
        }
        else
        {
            CatalogEmpty.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderInstalled(IReadOnlyList<ModEntryState> installed, string query)
    {
        var catalogById = _catalog.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);

        var filtered = installed
            .Where(e => Matches(query, e.Installed.DisplayName, e.Installed.Manifest?.Author, e.Installed.Manifest?.Description, e.Installed.Id))
            .OrderByDescending(e => e.Active)
            .ThenByDescending(e => e.Trust)
            .ThenBy(e => e.Installed.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(e => BuildInstalledRow(e, catalogById.GetValueOrDefault(e.Installed.Id)))
            .ToList();

        InstalledList.ItemsSource = filtered;

        if (filtered.Count == 0)
        {
            InstalledEmpty.Visibility = Visibility.Visible;

            if (installed.Count > 0 && !string.IsNullOrEmpty(query))
            {
                InstalledEmptyTitle.Text = "По запросу ничего не нашлось";
                InstalledEmptyHint.Text = "Очистите поле поиска, чтобы увидеть все установленные моды.";
            }
            else
            {
                InstalledEmptyTitle.Text = "Установленных модов нет";
                InstalledEmptyHint.Text = "Скачайте одобренный мод на вкладке «Каталог» или установите архив (.nzmod / .zip) кнопкой «Установить из файла…».";
            }
        }
        else
        {
            InstalledEmpty.Visibility = Visibility.Collapsed;
        }
    }

    private CatalogModRow BuildCatalogRow(CatalogMod mod, ModEntryState? installed)
    {
        var busy = _busyDownloads.TryGetValue(mod.Id, out var progressText);
        bool hasNewer = installed?.Installed.Manifest is { } local
            && UpdateCheck.IsNewer(mod.Version, local.Version);
        bool isCurrent = installed is not null && !hasNewer && !installed.PendingDelete;

        string actionLabel;
        bool actionEnabled;

        if (busy)
        {
            actionLabel = progressText!;
            actionEnabled = false;
        }
        else if (!mod.IsCompatibleApi)
        {
            actionLabel = "Несовместим";
            actionEnabled = false;
        }
        else if (hasNewer)
        {
            actionLabel = $"Обновить до {mod.Version}";
            actionEnabled = true;
        }
        else if (isCurrent)
        {
            actionLabel = "Установлен";
            actionEnabled = false;
        }
        else
        {
            actionLabel = "Установить";
            actionEnabled = true;
        }

        var meta = $"Автор: {mod.Author}";

        if (mod.Size > 0)
            meta += $" · {FormatSize(mod.Size)}";

        return new CatalogModRow
        {
            Id = mod.Id,
            Name = mod.Name,
            VersionText = "v" + mod.Version,
            MetaLine = meta,
            Description = mod.Description,
            TrustLabel = TrustLabelOf(mod.Trust),
            TrustBrush = BrushOf(mod.Trust == ModTrust.Unverified ? "Warn" : "Accent"),
            SourceUrl = mod.SourceUrl,
            ApiWarning = mod.IsCompatibleApi
                ? string.Empty
                : $"Требуется API версии {mod.ApiVersion}, а эта сборка NetZapret поддерживает {ModManifest.CurrentApiVersion}.",
            ActionLabel = actionLabel,
            ActionEnabled = actionEnabled,
            IsAlreadyCurrent = isCurrent && !busy,
        };
    }

    private InstalledModRow BuildInstalledRow(ModEntryState entry, CatalogMod? catalog)
    {
        var m = entry.Installed.Manifest;
        string stateLabel;
        string stateColor;
        string note = string.Empty;
        string noteColor = "Muted";

        if (entry.PendingDelete)
        {
            stateLabel = "Удалится при перезапуске";
            stateColor = "Warn";
        }
        else if (entry.PendingInstall)
        {
            stateLabel = "Обновится при перезапуске";
            stateColor = "Accent";
        }
        else if (entry.Installed.Problem is not null)
        {
            stateLabel = "Ошибка";
            stateColor = "Danger";
            note = entry.Installed.Problem;
            noteColor = "Danger";
        }
        else if (entry.RuntimeError is not null)
        {
            stateLabel = "Сбой";
            stateColor = "Danger";
            note = entry.RuntimeError;
            noteColor = "Danger";
        }
        else if (entry.Active)
        {
            stateLabel = "Работает";
            stateColor = "Accent";
        }
        else if (entry.Enabled && !entry.HashTrusted)
        {
            stateLabel = "Нужно подтверждение";
            stateColor = "Warn";
            note = "Файл сборки изменился на диске. Включите мод снова, если доверяете новому файлу.";
            noteColor = "Warn";
        }
        else if (entry.Enabled && _runtime.SafeMode)
        {
            stateLabel = "Пауза (безопасный режим)";
            stateColor = "Warn";
        }
        else
        {
            stateLabel = "Выключен";
            stateColor = "Muted";
        }

        string updateLabel = string.Empty;

        if (catalog is { IsCompatibleApi: true }
            && m is not null
            && !entry.PendingDelete
            && !entry.PendingInstall
            && UpdateCheck.IsNewer(catalog.Version, m.Version))
        {
            updateLabel = _busyDownloads.TryGetValue(entry.Installed.Id, out var progress)
                ? progress
                : $"Обновить ({catalog.Version})";
        }

        var contentParts = new List<string>();
        var contentDesc = entry.Installed.Content.Describe();

        if (!string.IsNullOrEmpty(contentDesc))
            contentParts.Add("Содержит: " + contentDesc);

        if (m?.RunInSupervisor == true)
            contentParts.Add(contentParts.Count == 0 ? "Фоновая работа в супервизоре" : "фоновая работа в супервизоре");

        string trustLabel = entry.Installed.HasCode
            ? TrustLabelOf(entry.Trust)
            : entry.Trust == ModTrust.Unverified ? "Контент" : TrustLabelOf(entry.Trust);
        string trustBrushKey = entry.Trust != ModTrust.Unverified
            ? "Accent"
            : entry.Installed.HasCode ? "Warn" : "Muted";

        return new InstalledModRow
        {
            Id = entry.Installed.Id,
            Name = entry.Installed.DisplayName,
            VersionText = m is not null ? "v" + m.Version : string.Empty,
            AuthorLine = m is not null ? $"Автор: {m.Author} · папка mods\\{entry.Installed.FolderName}" : $"Папка: mods\\{entry.Installed.FolderName}",
            Description = m?.Description ?? string.Empty,
            TrustLabel = trustLabel,
            TrustBrush = BrushOf(trustBrushKey),
            StateLabel = stateLabel,
            StateBrush = BrushOf(stateColor),
            ContentLine = string.Join(" · ", contentParts),
            NoteText = note,
            NoteBrush = BrushOf(noteColor),
            Enabled = entry.Enabled && !entry.PendingDelete && entry.HashTrusted,
            CanToggle = entry.Installed.Problem is null && !entry.PendingDelete,
            CanDelete = !entry.PendingDelete,
            FirstTabKey = entry.Tabs.FirstOrDefault()?.SectionKey,
            HasSettings = entry.HasSettingsView,
            UpdateLabel = updateLabel,
        };
    }

    private void OnTabSwitch(object sender, RoutedEventArgs e)
    {
        if (CatalogPanel is null || InstalledPanel is null)
            return;

        _showInstalled = InstalledTab.IsChecked == true;
        CatalogPanel.Visibility = _showInstalled ? Visibility.Collapsed : Visibility.Visible;
        InstalledPanel.Visibility = _showInstalled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => RenderAll();

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        _runtime.Rescan();
        _ = FetchCatalogAsync();
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_runtime.ModsDirectory);
            Process.Start(new ProcessStartInfo { FileName = _runtime.ModsDirectory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowStatus("Не удалось открыть папку модов: " + ex.GetBaseException().Message);
        }
    }

    private void OnInstallFromFile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите архив мода",
            Filter = "Моды NetZapret (*.nzmod;*.zip)|*.nzmod;*.zip|Все файлы|*.*",
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        InstallLocalArchive(dialog.FileName);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] files
            && files.Any(IsArchiveFile))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void OnDropFile(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] files
            && files.FirstOrDefault(IsArchiveFile) is { } archive)
        {
            InstallLocalArchive(archive);
        }
    }

    private void InstallLocalArchive(string path)
    {
        var result = _runtime.InstallFromFile(path);
        ShowStatus(result.Message);

        if (result.Ok)
        {
            _showInstalled = true;
            InstalledTab.IsChecked = true;
            RenderAll();
        }
    }

    private async void OnInstallCatalogMod(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        var mod = _catalog.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        if (mod is null)
            return;

        await DownloadCatalogModAsync(mod);
    }

    private async void OnUpdateInstalledMod(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        var mod = _catalog.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        if (mod is null)
            return;

        await DownloadCatalogModAsync(mod);
    }

    private async Task DownloadCatalogModAsync(CatalogMod mod)
    {
        if (_busyDownloads.ContainsKey(mod.Id))
            return;

        _busyDownloads[mod.Id] = "Скачиваю…";
        RenderAll();

        try
        {
            var progress = new Progress<double>(p =>
            {
                _busyDownloads[mod.Id] = $"{Math.Round(p * 100):0} %";
                RenderAll();
            });

            var result = await _runtime.InstallFromCatalogAsync(mod, progress, _life.Token);

            if (!_life.IsCancellationRequested)
                ShowStatus(result.Message);
        }
        catch (OperationCanceledException)
        {
            // Ушли со вкладки.
        }
        finally
        {
            _busyDownloads.Remove(mod.Id);

            if (!_life.IsCancellationRequested)
                RenderAll();
        }
    }

    private void OnToggleMod(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string id })
            return;

        var entry = _runtime.Entries.FirstOrDefault(x => string.Equals(x.Installed.Id, id, StringComparison.OrdinalIgnoreCase));

        if (entry is null)
            return;

        bool currentlyEffectiveEnabled = entry.Enabled && entry.HashTrusted;

        if (currentlyEffectiveEnabled)
        {
            ShowStatus(_runtime.Disable(id));
            return;
        }

        var attempt = _runtime.Enable(id, confirmedByUser: false);

        if (attempt.NeedsConfirmation)
        {
            var state = ModsState.Load(_runtime.StatePath);
            bool hashChanged = state.TrustedHashes.ContainsKey(id) || state.CatalogOrigin.ContainsKey(id);
            var dialog = new ModTrustWindow(entry.Installed, hashChanged) { Owner = Window.GetWindow(this) };
            dialog.ShowDialog();

            if (!dialog.Confirmed)
            {
                RenderAll();
                return;
            }

            attempt = _runtime.Enable(id, confirmedByUser: true);
        }

        ShowStatus(attempt.Message);
    }

    private void OnDeleteMod(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        var result = _runtime.Uninstall(id);
        ShowStatus(result.Message);
    }

    private void OnOpenModTab(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string sectionKey } && Window.GetWindow(this) is MainWindow main)
            main.Open(sectionKey);
    }

    private void OnModSettings(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        var entry = _runtime.Entries.FirstOrDefault(x => string.Equals(x.Installed.Id, id, StringComparison.OrdinalIgnoreCase));

        if (entry is null)
            return;

        var content = _runtime.CreateSettingsView(id, out var error);

        if (content is null)
        {
            ShowStatus(error is null ? "У этого мода нет окна настроек." : $"Настройки мода не открылись: {error}");
            return;
        }

        var window = new ModSettingsWindow(entry.Installed.DisplayName, entry.Installed.Manifest?.Version ?? "—", content)
        {
            Owner = Window.GetWindow(this),
        };
        window.ShowDialog();
    }

    private void OnOpenSource(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url } || ModManifest.SafeHttpsUrl(url) is null)
            return;

        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception)
        {
            // Браузер не настроен.
        }
    }

    private void OnRestartWindow(object sender, RoutedEventArgs e)
    {
        if (!App.RestartWindow("mods"))
            ShowStatus("Не удалось перезапустить окно автоматически — закройте NetZapret из трея и откройте снова.");
    }

    private void ShowStatus(string text)
    {
        Status.Text = text;
        Status.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool Matches(string query, params string?[] fields)
    {
        if (string.IsNullOrEmpty(query))
            return true;

        return fields.Any(f => !string.IsNullOrEmpty(f) && f.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsArchiveFile(string path) =>
        path.EndsWith(".nzmod", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    private static string TrustLabelOf(ModTrust trust) => trust switch
    {
        ModTrust.Official => "От автора",
        ModTrust.Approved => "Одобрен",
        _ => "Сторонний",
    };

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.0} МБ",
        >= 1024 => $"{bytes / 1024.0:0} КБ",
        _ => $"{bytes} Б",
    };

    private static Brush BrushOf(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
}

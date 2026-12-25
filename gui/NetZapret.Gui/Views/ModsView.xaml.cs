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
using NetZapret.ModApi;

namespace NetZapret.Gui.Views;

/// <summary>Строка одобренного или авторского мода в списке «Каталог».</summary>
public sealed record CatalogModRow : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string VersionText { get; init; }

    public required string MetaLine { get; init; }

    public required string Description { get; init; }

    public Visibility DescriptionShown => string.IsNullOrWhiteSpace(Description) ? Visibility.Collapsed : Visibility.Visible;

    public required string TrustLabel { get; init; }

    public required Brush TrustBrush { get; init; }

    public Brush TrustBorderBrush { get; init; } = Brushes.Gray;

    public string MinVersionLabel { get; init; } = string.Empty;

    public string MinVersionToolTip { get; init; } = string.Empty;

    public Brush MinVersionBrush { get; init; } = Brushes.Gray;

    public Brush MinVersionBorderBrush { get; init; } = Brushes.Gray;

    public Visibility MinVersionShown => string.IsNullOrWhiteSpace(MinVersionLabel) ? Visibility.Collapsed : Visibility.Visible;

    public string? SourceUrl { get; init; }

    public Visibility SourceShown => string.IsNullOrWhiteSpace(SourceUrl) ? Visibility.Collapsed : Visibility.Visible;

    public Visibility ActionsRowShown => PrimaryActionShown == Visibility.Visible || SourceShown == Visibility.Visible
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string ApiWarning { get; init; } = string.Empty;

    public Visibility ApiWarningShown => string.IsNullOrWhiteSpace(ApiWarning) ? Visibility.Collapsed : Visibility.Visible;

    private string _actionLabel = string.Empty;

    public required string ActionLabel
    {
        get => _actionLabel;
        set
        {
            if (_actionLabel == value)
                return;

            _actionLabel = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ActionLabel)));
        }
    }

    public required bool ActionEnabled { get; init; }

    public required bool IsAlreadyCurrent { get; init; }

    public Visibility PrimaryActionShown => IsAlreadyCurrent ? Visibility.Collapsed : Visibility.Visible;

    public Visibility InstalledActionShown => IsAlreadyCurrent ? Visibility.Visible : Visibility.Collapsed;

    public string? IconGlyph { get; init; }

    public Geometry? IconGeometry { get; init; }

    public ImageSource? IconImage { get; init; }

    public Brush IconBrush { get; init; } = Brushes.Gray;

    public Brush IconBorderBrush { get; init; } = Brushes.Gray;

    public Visibility IconImageShown => IconImage is not null ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IconGeometryShown => IconImage is null && IconGeometry is not null ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IconGlyphShown => IconImage is null && IconGeometry is null ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Строка установленного мода в списке «Установленные».</summary>
public sealed record InstalledModRow : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string VersionText { get; init; }

    public required string AuthorLine { get; init; }

    public string AuthorToolTip { get; init; } = string.Empty;

    public required string Description { get; init; }

    public Visibility DescriptionShown => string.IsNullOrWhiteSpace(Description) ? Visibility.Collapsed : Visibility.Visible;

    public required string TrustLabel { get; init; }

    public required Brush TrustBrush { get; init; }

    public Brush TrustBorderBrush { get; init; } = Brushes.Gray;

    public string CapabilityLabel { get; init; } = string.Empty;

    public Visibility CapabilityShown => string.IsNullOrWhiteSpace(CapabilityLabel) ? Visibility.Collapsed : Visibility.Visible;

    public string MinVersionLabel { get; init; } = string.Empty;

    public string MinVersionToolTip { get; init; } = string.Empty;

    public Brush MinVersionBrush { get; init; } = Brushes.Gray;

    public Brush MinVersionBorderBrush { get; init; } = Brushes.Gray;

    public Visibility MinVersionShown => string.IsNullOrWhiteSpace(MinVersionLabel) ? Visibility.Collapsed : Visibility.Visible;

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

    private string _updateLabel = string.Empty;

    public string UpdateLabel
    {
        get => _updateLabel;
        set
        {
            if (_updateLabel == value)
                return;

            _updateLabel = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(UpdateLabel)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(UpdateShown)));
        }
    }

    public Visibility UpdateShown => string.IsNullOrWhiteSpace(UpdateLabel) ? Visibility.Collapsed : Visibility.Visible;

    public bool UpdateEnabled { get; init; } = true;

    public string? IconGlyph { get; init; }

    public Geometry? IconGeometry { get; init; }

    public ImageSource? IconImage { get; init; }

    public Brush IconBrush { get; init; } = Brushes.Gray;

    public Brush IconBorderBrush { get; init; } = Brushes.Gray;

    public Visibility IconImageShown => IconImage is not null ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IconGeometryShown => IconImage is null && IconGeometry is not null ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IconGlyphShown => IconImage is null && IconGeometry is null ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
/// Раздел «Моды»: каталог авторских и одобренных модов, установка сторонних
/// архивов на свой риск и управление установленными модами.
/// </summary>
public partial class ModsView : UserControl
{
    private readonly ModRuntime _runtime;
    private readonly Dictionary<string, string> _busyDownloads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime WriteUtc, ImageSource? Image)> _fileIconCache = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _life;
    private IReadOnlyList<CatalogMod> _catalog = [];
    private string? _catalogNote;
    private bool _catalogLoaded;
    private bool _showInstalled;
    private bool _catalogDirty = true;
    private bool _installedDirty = true;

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

        // Первая отрисовка берёт уже готовый снимок из памяти без чтения диска;
        // локальный каталог и пересканирование папки модов идут в фоне при Loaded.
        RenderAll();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var life = new CancellationTokenSource();
        Interlocked.Exchange(ref _life, life)?.Cancel();
        var token = life.Token;

        _runtime.Changed -= OnRuntimeChanged;
        _runtime.Changed += OnRuntimeChanged;
        Themes.Changed -= OnThemeChanged;
        Themes.Changed += OnThemeChanged;

        _ = LoadInitialAsync(token);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _runtime.Changed -= OnRuntimeChanged;
        Themes.Changed -= OnThemeChanged;
        Interlocked.Exchange(ref _life, null)?.Cancel();
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        RenderAll();
    }

    private bool? _lastNarrowHeader;
    private bool? _lastStackSearch;

    private void OnPageSize(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0)
            return;

        bool narrow = e.NewSize.Width < 700;
        if (_lastNarrowHeader != narrow)
        {
            _lastNarrowHeader = narrow;
            HeaderActionsCol.Width = narrow ? new GridLength(0) : GridLength.Auto;
            Grid.SetRow(HeaderActions, narrow ? 1 : 0);
            Grid.SetColumn(HeaderActions, narrow ? 0 : 1);
            Grid.SetColumnSpan(HeaderActions, narrow ? 2 : 1);
            HeaderActions.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(16, 0, 0, 0);
        }

        bool stackSearch = e.NewSize.Width < 580;
        if (_lastStackSearch != stackSearch)
        {
            _lastStackSearch = stackSearch;
            Grid.SetRow(SearchBox, stackSearch ? 1 : 0);
            Grid.SetColumn(SearchBox, stackSearch ? 0 : 1);
            Grid.SetColumnSpan(SearchBox, stackSearch ? 2 : 1);
            SearchBox.Margin = stackSearch ? new Thickness(0, 10, 0, 0) : new Thickness(16, 0, 0, 0);
        }
    }

    private void OnRuntimeChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (IsLoaded)
            RenderAll();
    });

    private async Task LoadInitialAsync(CancellationToken token)
    {
        // Локальный кэш каталога и пересканирование папки модов (манифесты, SHA-256)
        // выполняются на пуле потоков, чтобы переход на вкладку не задерживал окно.
        try
        {
            if (_catalog.Count == 0)
            {
                var offline = await Task.Run(() => ModsCatalog.LoadOffline(), token);

                if (!token.IsCancellationRequested && _catalog.Count == 0 && offline.Mods.Count > 0)
                {
                    _catalog = offline.Mods;
                    RenderAll();
                }
            }

            await _runtime.RescanAsync(token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            // Ошибка фоновой подгрузки не ломает вкладку.
        }

        if (token.IsCancellationRequested)
            return;

        if (!_catalogLoaded)
        {
            _catalogLoaded = true;
            await FetchCatalogAsync(token);
        }
    }

    private async Task FetchCatalogAsync(CancellationToken token)
    {
        RefreshButton.IsEnabled = false;

        try
        {
            var result = await ModsCatalog.FetchAsync(token, tunnelProvider: UpdateRun.TunnelForDownload);

            if (token.IsCancellationRequested || !IsLoaded)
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
            if (!token.IsCancellationRequested && IsLoaded)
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

        if (RestartBanner.Visibility == Visibility.Visible)
        {
            bool lockedByBackground = entries.Any(e =>
                (e.PendingDelete || e.PendingInstall) && (!e.LoadedInMemory || e.PendingError is not null));
            RestartBannerText.Text = lockedByBackground
                ? "Файлы отложенного мода сейчас заняты работающим обходом. Остановите движки на «Главной» и нажмите «Обновить» (или перезапустите окно после остановки)."
                : "Часть изменений загруженных модов применится после перезапуска окна. Работающий обход и соединения при этом не прервутся.";
        }

        // Подписи подвкладок со счётчиками.
        CatalogTab.Content = _catalog.Count > 0 ? $"Каталог ({_catalog.Count})" : "Каталог";
        InstalledTab.Content = entries.Count > 0 ? $"Установленные ({entries.Count})" : "Установленные";

        CatalogPanel.Visibility = _showInstalled ? Visibility.Collapsed : Visibility.Visible;
        InstalledPanel.Visibility = _showInstalled ? Visibility.Visible : Visibility.Collapsed;

        // Перестраиваем только видимую подвкладку; скрытая достроится при переключении.
        _catalogDirty = true;
        _installedDirty = true;
        RenderActiveTab(entries);
    }

    private void RenderActiveTab(IReadOnlyList<ModEntryState> entries)
    {
        var query = SearchBox.Text.Trim();

        if (_showInstalled)
        {
            if (_installedDirty)
            {
                RenderInstalled(entries, query);
                _installedDirty = false;
            }
        }
        else if (_catalogDirty)
        {
            RenderCatalog(entries, query);
            _catalogDirty = false;
        }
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
                CatalogResetSearchBtn.Visibility = Visibility.Visible;
            }
            else
            {
                CatalogEmptyTitle.Text = "В официальном каталоге пока нет модов";
                CatalogEmptyHint.Text = "Авторские и одобренные моды появятся здесь по мере добавления в каталог. "
                    + "Сторонний архив (.nzmod или .zip) можно поставить кнопкой «Установить из файла…» или перетащить в это окно.";
                CatalogResetSearchBtn.Visibility = Visibility.Collapsed;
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
                OpenCatalogCta.Visibility = Visibility.Collapsed;
                InstalledResetSearchBtn.Visibility = Visibility.Visible;
            }
            else
            {
                InstalledEmptyTitle.Text = "Установленных модов нет";
                InstalledEmptyHint.Text = "Скачайте одобренный мод на вкладке «Каталог» или установите архив (.nzmod / .zip) кнопкой «Установить из файла…».";
                OpenCatalogCta.Visibility = Visibility.Visible;
                InstalledResetSearchBtn.Visibility = Visibility.Collapsed;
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
        var compatProblem = mod.CompatibilityProblem();
        bool compatible = compatProblem is null;

        string actionLabel;
        bool actionEnabled;

        if (busy)
        {
            actionLabel = progressText!;
            actionEnabled = false;
        }
        else if (!compatible)
        {
            actionLabel = !mod.IsCompatibleAppVersion && !string.IsNullOrWhiteSpace(mod.MinAppVersion)
                ? $"Нужен {mod.MinAppVersion}"
                : "Несовместим";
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

        var (minVerLabel, minVerTip, minVerBrushKey, minVerBorderKey) = FormatMinVersionBadge(mod.MinAppVersion);

        var meta = $"Автор: {mod.Author}";

        if (mod.Size > 0)
            meta += $" · {FormatSize(mod.Size)}";

        var icon = installed is not null
            ? ResolveModIcon(installed)
            : !string.IsNullOrWhiteSpace(mod.Icon) && mod.Icon.Length <= 2
                ? ModIcon.FromGlyph(mod.Icon)
                : ModIcon.FromGlyph(ModRuntime.DefaultModGlyph);

        return new CatalogModRow
        {
            Id = mod.Id,
            Name = mod.Name,
            VersionText = "v" + mod.Version,
            MetaLine = meta,
            Description = mod.Description,
            TrustLabel = TrustLabelOf(mod.Trust),
            TrustBrush = BrushOf(mod.Trust == ModTrust.Unverified ? "Warn" : "Muted"),
            TrustBorderBrush = BrushOf(mod.Trust == ModTrust.Unverified ? "Warn" : "Border"),
            MinVersionLabel = minVerLabel,
            MinVersionToolTip = minVerTip,
            MinVersionBrush = BrushOf(minVerBrushKey),
            MinVersionBorderBrush = BrushOf(minVerBorderKey),
            SourceUrl = mod.SourceUrl,
            ApiWarning = compatProblem ?? string.Empty,
            ActionLabel = actionLabel,
            ActionEnabled = actionEnabled,
            IsAlreadyCurrent = isCurrent && !busy,
            IconGlyph = icon.Kind == ModIconKind.Glyph ? icon.Glyph : null,
            IconGeometry = icon.Kind == ModIconKind.Geometry ? icon.Geometry : null,
            IconImage = icon.Kind == ModIconKind.Image ? icon.Image : null,
            IconBrush = BrushOf("Text"),
            IconBorderBrush = BrushOf("Border"),
        };
    }

    internal static (string Label, string ToolTip, string BrushKey, string BorderKey) FormatMinVersionBadge(
        string? minAppVersion,
        string? currentAppVersion = null)
    {
        var formatted = ModManifest.FormatMinAppVersion(minAppVersion);
        if (string.IsNullOrWhiteSpace(formatted))
            return (string.Empty, string.Empty, "Muted", "Border");

        var running = string.IsNullOrWhiteSpace(currentAppVersion) ? UpdateCheck.Current : currentAppVersion.Trim();
        bool ok = ModManifest.IsAppVersionCompatible(formatted, running);
        return ok
            ? ($"От {formatted}", $"Требуемая версия NetZapret: {formatted} или новее", "Muted", "Border")
            : ($"Нужен {formatted}+", $"Требуется NetZapret {formatted} или новее (сейчас {running})", "Warn", "Warn");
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
            bool blocked = !entry.LoadedInMemory || entry.PendingError is not null;
            stateLabel = blocked ? "Ожидает остановки движков" : "Удалится при перезапуске";
            stateColor = "Warn";
            if (blocked)
            {
                note = "Файлы мода заняты работающим обходом. Остановите движки на «Главной» и нажмите «Обновить» или «Удалить» ещё раз.";
                noteColor = "Warn";
            }
        }
        else if (entry.PendingInstall)
        {
            bool blocked = !entry.LoadedInMemory || entry.PendingError is not null;
            stateLabel = blocked ? "Обновление ждёт остановки движков" : "Обновится при перезапуске";
            stateColor = blocked ? "Warn" : "Accent";
            if (blocked)
            {
                note = "Файлы мода заняты работающим обходом. Остановите движки на «Главной» и нажмите «Обновить» (или перезапустите окно после остановки).";
                noteColor = "Warn";
            }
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

        if (catalog is { IsCompatible: true }
            && m is not null
            && !entry.PendingDelete
            && !entry.PendingInstall
            && UpdateCheck.IsNewer(catalog.Version, m.Version))
        {
            updateLabel = _busyDownloads.TryGetValue(entry.Installed.Id, out var progress)
                ? progress
                : $"Обновить до {catalog.Version}";
        }

        var (minVerLabel, minVerTip, minVerBrushKey, minVerBorderKey) =
            FormatMinVersionBadge(m?.MinAppVersion ?? catalog?.MinAppVersion);

        var contentParts = new List<string>();
        var contentDesc = entry.Installed.Content.Describe();

        if (!string.IsNullOrEmpty(contentDesc))
            contentParts.Add("Содержит: " + contentDesc);

        if (m?.RunInSupervisor == true)
            contentParts.Add(contentParts.Count == 0 ? "Фоновая работа в супервизоре" : "фоновая работа в супервизоре");

        string trustLabel = entry.Installed.RequiresTrustConfirmation
            ? TrustLabelOf(entry.Trust)
            : entry.Trust == ModTrust.Unverified ? "Контент" : TrustLabelOf(entry.Trust);
        string trustBrushKey = entry.Trust != ModTrust.Unverified
            ? "Muted"
            : entry.Installed.RequiresTrustConfirmation ? "Warn" : "Muted";
        string trustBorderKey = entry.Trust == ModTrust.Unverified && entry.Installed.RequiresTrustConfirmation
            ? "Warn"
            : "Border";
        string capability = m?.RunInSupervisor == true
            ? "Код (.dll) · супервизор"
            : entry.Installed.RequiresTrustConfirmation
                ? "Код (.dll)"
                : "Контент";

        var icon = ResolveModIcon(entry);
        bool hasError = entry.Installed.Problem is not null || entry.RuntimeError is not null;
        string iconBrushKey = hasError ? "Danger" : entry.Active ? "Text" : "Muted";
        string iconBorderKey = hasError ? "Danger" : "Border";

        return new InstalledModRow
        {
            Id = entry.Installed.Id,
            Name = entry.Installed.DisplayName,
            VersionText = m is not null ? "v" + m.Version : string.Empty,
            AuthorLine = m is not null ? $"Автор: {m.Author}" : $"Папка: mods\\{entry.Installed.FolderName}",
            AuthorToolTip = $"Папка мода: mods\\{entry.Installed.FolderName}",
            Description = m?.Description ?? string.Empty,
            TrustLabel = trustLabel,
            TrustBrush = BrushOf(trustBrushKey),
            TrustBorderBrush = BrushOf(trustBorderKey),
            CapabilityLabel = capability,
            MinVersionLabel = minVerLabel,
            MinVersionToolTip = minVerTip,
            MinVersionBrush = BrushOf(minVerBrushKey),
            MinVersionBorderBrush = BrushOf(minVerBorderKey),
            StateLabel = stateLabel,
            StateBrush = BrushOf(stateColor),
            ContentLine = string.Join(" · ", contentParts),
            NoteText = note,
            NoteBrush = BrushOf(noteColor),
            Enabled = entry.Enabled && !entry.PendingDelete && entry.HashTrusted,
            CanToggle = entry.Installed.Problem is null && !entry.PendingDelete,
            CanDelete = !entry.PendingDelete || !entry.LoadedInMemory,
            FirstTabKey = entry.Tabs.FirstOrDefault()?.SectionKey,
            HasSettings = entry.HasSettingsView,
            UpdateLabel = updateLabel,
            UpdateEnabled = !_busyDownloads.ContainsKey(entry.Installed.Id),
            IconGlyph = icon.Kind == ModIconKind.Glyph ? icon.Glyph : null,
            IconGeometry = icon.Kind == ModIconKind.Geometry ? icon.Geometry : null,
            IconImage = icon.Kind == ModIconKind.Image ? icon.Image : null,
            IconBrush = BrushOf(iconBrushKey),
            IconBorderBrush = BrushOf(iconBorderKey),
        };
    }

    private void OnTabSwitch(object sender, RoutedEventArgs e)
    {
        if (CatalogPanel is null || InstalledPanel is null)
            return;

        _showInstalled = InstalledTab.IsChecked == true;
        CatalogPanel.Visibility = _showInstalled ? Visibility.Collapsed : Visibility.Visible;
        InstalledPanel.Visibility = _showInstalled ? Visibility.Visible : Visibility.Collapsed;
        RenderActiveTab(_runtime.Entries);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => RenderAll();

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (!RefreshButton.IsEnabled)
            return;

        var token = _life?.Token ?? CancellationToken.None;
        _ = RefreshAsync(token);
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        RefreshButton.IsEnabled = false;
        _fileIconCache.Clear();

        try
        {
            await _runtime.RescanAsync(token);

            if (!token.IsCancellationRequested && IsLoaded)
                await FetchCatalogAsync(token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Ошибка сканирования не мешает обновить каталог.
        }
        finally
        {
            if (!token.IsCancellationRequested && IsLoaded)
                RefreshButton.IsEnabled = true;
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) =>
        ShellOpen.OpenFolder(_runtime.ModsDirectory, this,
            ex => ShowStatus("Не удалось открыть папку модов: " + ex.GetBaseException().Message));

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
            DropOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            DropOverlay.Visibility = Visibility.Collapsed;
        }

        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    private void OnDropFile(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] files
            && files.FirstOrDefault(IsArchiveFile) is { } archive)
        {
            InstallLocalArchive(archive);
        }
    }

    private void OnOpenCatalogCta(object sender, RoutedEventArgs e) => CatalogTab.IsChecked = true;

    private void OnResetSearch(object sender, RoutedEventArgs e) => SearchBox.Text = string.Empty;

    private async void InstallLocalArchive(string path)
    {
        var token = _life?.Token ?? CancellationToken.None;
        ShowStatus("Устанавливаю архив мода…");

        try
        {
            var result = await _runtime.InstallFromFileAsync(path, token);

            if (token.IsCancellationRequested || !IsLoaded)
                return;

            ShowStatus(result.Message);

            if (result.Ok)
            {
                _showInstalled = true;
                InstalledTab.IsChecked = true;
                RenderAll();
            }
        }
        catch (OperationCanceledException)
        {
            // Ушли со вкладки.
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowStatus("Не удалось установить архив мода: " + ex.GetBaseException().Message);
        }
    }

    private async void OnInstallCatalogMod(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        var mod = _catalog.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        if (mod is null)
            return;

        try
        {
            await DownloadCatalogModAsync(mod);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowStatus("Не удалось установить мод: " + ex.GetBaseException().Message);
        }
    }

    private async void OnUpdateInstalledMod(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        var mod = _catalog.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        if (mod is null)
            return;

        try
        {
            await DownloadCatalogModAsync(mod);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowStatus("Не удалось обновить мод: " + ex.GetBaseException().Message);
        }
    }

    private void UpdateDownloadLabel(string modId, string label)
    {
        bool updated = false;

        if (CatalogList.ItemsSource is IEnumerable<CatalogModRow> catalogRows)
        {
            foreach (var row in catalogRows)
            {
                if (string.Equals(row.Id, modId, StringComparison.OrdinalIgnoreCase))
                {
                    row.ActionLabel = label;
                    updated = true;
                }
            }
        }

        if (InstalledList.ItemsSource is IEnumerable<InstalledModRow> installedRows)
        {
            foreach (var row in installedRows)
            {
                if (string.Equals(row.Id, modId, StringComparison.OrdinalIgnoreCase))
                {
                    row.UpdateLabel = label;
                    updated = true;
                }
            }
        }

        if (!updated)
            RenderAll();
    }

    private async Task DownloadCatalogModAsync(CatalogMod mod)
    {
        if (_busyDownloads.ContainsKey(mod.Id))
            return;

        var token = _life?.Token ?? CancellationToken.None;
        _busyDownloads[mod.Id] = "Скачиваю…";
        RenderAll();

        try
        {
            var progress = new Progress<double>(p =>
            {
                var label = $"{Math.Round(p * 100):0} %";

                if (_busyDownloads.TryGetValue(mod.Id, out var prev) && prev == label)
                    return;

                _busyDownloads[mod.Id] = label;

                if (IsLoaded)
                    UpdateDownloadLabel(mod.Id, label);
            });

            var result = await _runtime.InstallFromCatalogAsync(mod, progress, token);

            if (!token.IsCancellationRequested && IsLoaded)
                ShowStatus(result.Message);
        }
        catch (OperationCanceledException)
        {
            // Ушли со вкладки.
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowStatus("Не удалось скачать мод: " + ex.GetBaseException().Message);
        }
        finally
        {
            _busyDownloads.Remove(mod.Id);
            _fileIconCache.Clear();

            if (!token.IsCancellationRequested && IsLoaded)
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
            // Перечитываем файлы с диска прямо перед окном подтверждения и передаём
            // показанный хэш обратно в Enable (защита от подмены файлов во время диалога).
            var fresh = ModDiscovery.InspectFolder(entry.Installed.Directory, entry.Installed.FolderName);

            if (fresh.Problem is not null || string.IsNullOrEmpty(fresh.IntegritySha256))
            {
                ShowStatus(fresh.Problem ?? "Файлы мода повреждены.");
                RenderAll();
                return;
            }

            var state = ModsState.Load(_runtime.StatePath);
            bool hashChanged = state.TrustedHashes.ContainsKey(id) || state.CatalogOrigin.ContainsKey(id);
            var dialog = new ModTrustWindow(fresh, hashChanged) { Owner = Window.GetWindow(this) };
            dialog.ShowDialog();

            if (!dialog.Confirmed)
            {
                RenderAll();
                return;
            }

            attempt = _runtime.Enable(id, confirmedByUser: true, expectedIntegritySha256: fresh.IntegritySha256);
        }

        ShowStatus(attempt.Message);
        if (!attempt.Ok)
            RenderAll();
    }

    private void OnDeleteMod(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        var entry = _runtime.Entries.FirstOrDefault(x => string.Equals(x.Installed.Id, id, StringComparison.OrdinalIgnoreCase));
        var displayName = entry?.Installed.DisplayName ?? id;

        if (!ConfirmDialog.Ask(
                this,
                "Удалить мод?",
                $"Удалить мод «{displayName}»?\nФайлы мода в папке mods\\ будут удалены.",
                "Удалить",
                "Отмена",
                ConfirmTone.Danger,
                destructive: true))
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

        ShellOpen.Open(url);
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

    /// <summary>
    /// Подбирает иконку для тайла карточки мода: явное поле <c>icon</c> в <c>mod.json</c>
    /// (файл картинки или символ шрифта), затем файл <c>icon.png/.jpg/.ico</c> в папке мода,
    /// затем зарегистрированная иконка вкладки/кнопки мода и запасной знак пазла.
    /// </summary>
    private ModIcon ResolveModIcon(ModEntryState entry)
    {
        var dir = entry.Installed.Directory;
        var spec = entry.Installed.Manifest?.Icon?.Trim();

        if (!string.IsNullOrEmpty(spec))
        {
            if (IsImageSpec(spec))
            {
                if (TryLoadModImage(dir, spec) is { } img)
                    return ModIcon.FromImageSource(img);
            }
            else if (spec.Length <= 2)
            {
                return ModIcon.FromGlyph(spec);
            }
        }

        foreach (var candidate in DefaultIconFiles)
        {
            if (TryLoadModImage(dir, candidate) is { } img)
                return ModIcon.FromImageSource(img);
        }

        return entry.PrimaryIcon ?? ModIcon.FromGlyph(ModRuntime.DefaultModGlyph);
    }

    private static readonly string[] DefaultIconFiles = ["icon.png", "icon.jpg", "icon.jpeg", "icon.ico"];

    private static bool IsImageSpec(string spec) =>
        spec.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
        || spec.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
        || spec.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
        || spec.EndsWith(".ico", StringComparison.OrdinalIgnoreCase);

    private ImageSource? TryLoadModImage(string modDir, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(modDir) || Path.IsPathRooted(relativePath))
            return null;

        try
        {
            var root = Path.GetFullPath(modDir);
            var full = Path.GetFullPath(Path.Combine(root, relativePath));

            // Защита от выхода за пределы папки мода через «..».
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return null;

            if (_fileIconCache.TryGetValue(full, out var existing) && existing.WriteUtc == DateTime.MinValue)
                return null;

            if (!File.Exists(full))
            {
                // Кэшируем отсутствие файла, чтобы не дёргать File.Exists при каждом обновлении списка.
                _fileIconCache[full] = (DateTime.MinValue, null);
                return null;
            }

            var writeUtc = File.GetLastWriteTimeUtc(full);
            if (_fileIconCache.TryGetValue(full, out var cached) && cached.WriteUtc == writeUtc)
                return cached.Image;

            var loaded = ModIcon.FromImageFile(full).Image;
            _fileIconCache[full] = (writeUtc, loaded);
            return loaded;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

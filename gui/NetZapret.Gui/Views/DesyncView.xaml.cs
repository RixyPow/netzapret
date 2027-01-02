using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>
/// Рецепт в каталоге.
/// </summary>
/// <remarks>
/// Запись, а не класс с уведомлениями: каталог перестраивается целиком —
/// его содержимое меняется только вместе с выбранным пресетом, а это
/// и так перезагрузка вкладки.
/// </remarks>
public sealed record CatalogRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public required string Id { get; init; }

    public required string Title { get; init; }

    public required string What { get; init; }

    public required string Note { get; init; }

    public required string Detail { get; init; }

    /// <summary>Чего не хватает; пусто — рецепт годен.</summary>
    public required string Complaint { get; init; }

    /// <summary>Модуль, который предлагается подключить; <c>null</c> — нечего.</summary>
    public required string? Missing { get; init; }

    public Visibility NoteShown =>
        Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ComplaintShown =>
        Complaint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Кнопка «Подключить модуль».
    /// </summary>
    /// <remarks>
    /// Только когда модуль есть на диске. Если его нет и там, подключать
    /// нечего, и кнопка обещала бы починку, которой не будет: пресету
    /// дописали бы строку, а winws2 всё равно не поднялся бы.
    /// </remarks>
    public Visibility FixShown =>
        Missing is not null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Рамка: недоступный рецепт отмечен и ею, не только словами.</summary>
    public Brush Edge => (Brush)Application.Current.FindResource(
        Complaint.Length > 0 ? "Warn" : "CardEdge");

    internal void RefreshTheme() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Edge)));
}

/// <summary>Пресет в списке выбора.</summary>
public sealed record PresetRow(string Name, string Version, string Fake) : INotifyPropertyChanged
{
    private string _detail = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Имя файла — то, чем строка отличается от соседней.
    /// </summary>
    /// <remarks>
    /// Порядок раскладывается по нему, а не по названию пресета: три пресета
    /// Zapret объявляют себя «Universal V5», и раскладка по названию роняла
    /// весь список жалобой на повторный ключ.
    /// </remarks>
    public required string File { get; init; }

    /// <summary>Полный путь к файлу пресета (из <c>presets\</c> или папки активного мода).</summary>
    public string FilePath { get; init; } = string.Empty;

    /// <summary>
    /// Подпись строки; меняется на месте, когда досчитано покрытие.
    /// </summary>
    /// <remarks>
    /// С уведомлением, а не пересборкой списка (01.10): прежде на каждый
    /// досчитанный пресет оба списка пересоздавались целиком, шестнадцать раз
    /// подряд, — поток окна стоял по 330–730 мс (журнал сторожа), и проявление
    /// раздела шло рывками.
    /// </remarks>
    public required string Detail
    {
        get => _detail;
        set
        {
            _detail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Detail)));
        }
    }

    private bool _chosen;

    public bool Chosen
    {
        get => _chosen;
        set
        {
            if (_chosen == value)
                return;

            _chosen = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    /// <summary>
    /// Наш пресет, а не доставшийся от Zapret.
    /// </summary>
    /// <remarks>
    /// По имени, а не по списку внутри программы: список пришлось бы править
    /// при каждом новом пресете, и забытая строка молча переселила бы наш
    /// пресет к чужим. Universal ведём мы — это и есть признак. И только из
    /// поставки, с BuiltinVersion (03.11): копия «Universal …» — уже своя.
    /// </remarks>
    public bool Official =>
        Name.StartsWith("Universal", StringComparison.OrdinalIgnoreCase) && Version.Length > 0;

    public Brush Edge =>
        (Brush)Application.Current.FindResource(Chosen ? "Accent" : "CardEdge");

    internal void RefreshTheme() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Edge)));

    public Visibility MarkShown => Chosen ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ApplyShown => Chosen ? Visibility.Collapsed : Visibility.Visible;

    public Visibility VersionShown => Version.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    public Visibility FakeShown => Fake.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>
/// Выбор пресета десинка.
/// </summary>
/// <remarks>
/// <para>
/// Пресеты — наши, из папки <c>presets</c> рядом с программой. Читаются тем же
/// <see cref="PresetReader"/>, что и в консоли, поэтому список здесь и в меню
/// один и тот же.
/// </para>
/// <para>
/// Выбор пишется в настройки и применяется перезапуском движков. Сами
/// не перезапускаем: winws2 несёт весь трафик машины, и ронять его в ответ
/// на нажатие в списке — не та цена, на которую человек соглашался, выбирая
/// пресет.
/// </para>
/// </remarks>
public partial class DesyncView : UserControl, IConfigRefreshable
{
    void IConfigRefreshable.RefreshFromConfig() => Reload();
    private CancellationTokenSource? _counting;
    private int _reloadGen;

    /// <summary>Показанные строки в нынешнем порядке.</summary>
    private IReadOnlyList<PresetRow> _rows = [];

    /// <summary>Уже разобранные пресеты последнего чтения (ключ — имя файла без расширения).</summary>
    private Dictionary<string, ZapretPreset> _loadedPresets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Прочитанные провайдеры Lua-модулей последнего чтения.</summary>
    private IReadOnlyDictionary<string, string> _providers = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Доступные подделки из последнего чтения.</summary>
    private IReadOnlyList<FakeBlob> _availableFakes = [];

    public DesyncView()
    {
        InitializeComponent();
        InitializeOrchestra();

        Loaded += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            Themes.Changed += OnThemeChanged;
            _ = ReloadAsync();
        };
        Unloaded += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            _reloadGen++;
            CancelSafely(Interlocked.Exchange(ref _counting, null));
            DetachOrchestra();
            DetachYoutubeWindows();
            DetachDiscordWindows();
        };
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        foreach (var row in _rows)
            row.RefreshTheme();

        if (Catalog.ItemsSource is IEnumerable<CatalogRow> catalogRows)
        {
            foreach (var row in catalogRows)
                row.RefreshTheme();
        }

        RefreshOrchestraTheme();
    }

    private void OnGameFilter(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings with { GameFilter = !settings.GameFilter };

            next.Save(AppSettings.DefaultPath);
            GameFilterSwitch.IsChecked = next.GameFilter;

            // Game filter расширяет перехват и включает свои секции в «Подделках секций».
            var activePreset = ActivePreset(next);
            ShowCapture(next, activePreset);
            ShowFakes(next, activePreset);

            Status.Text = next.GameFilter
                ? "Game filter включён. Проверьте игру на клиенте, открытом после перезапуска движков."
                : "Game filter выключен.";

            this.Offer(next.GameFilter ? "Game filter включён" : "Game filter выключен");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    private void OnOptimizeWinws(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings with { OptimizeWinws = !settings.OptimizeWinws };

            next.Save(AppSettings.DefaultPath);
            OptimizeWinwsSwitch.IsChecked = next.OptimizeWinws;

            Status.Text = next.OptimizeWinws
                ? "Оптимизация winws2 включена. Действует со следующего запуска движков."
                : "Оптимизация winws2 выключена. Действует со следующего запуска движков.";

            this.Offer(next.OptimizeWinws ? "Оптимизация winws2 включена" : "Оптимизация winws2 выключена");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    private void Reload() => _ = ReloadAsync();

    private async Task ReloadAsync()
    {
        int gen = ++_reloadGen;

        try
        {
            // Все дисковые чтения — в фоне и за один раз: раньше активный пресет
            // разбирался четырежды подряд, а FakeChoice.Available хэшировал все .bin
            // на потоке окна (до 1,6 с задержки по логу сторожа).
            var snap = await Task.Run(() =>
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                var paths = ZapretPaths.Discover();
                bool engineExists = paths is not null && File.Exists(paths.ExecutablePath);

                IReadOnlyDictionary<string, string> providers = new Dictionary<string, string>(StringComparer.Ordinal);
                try
                {
                    if (paths is not null)
                        providers = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                IReadOnlyList<FakeBlob> fakesAvailable = [];
                try
                {
                    fakesAvailable = FakeChoice.Available(paths?.Root);
                }
                catch (Exception)
                {
                }

                string? presetReadError = null;
                IReadOnlyList<string> files = [];
                IReadOnlyList<ZapretPreset> presets = [];
                try
                {
                    files = ZapretPaths.PresetFiles;
                    if (files.Count > 0)
                        presets = new PresetReader().Read(files);
                }
                catch (Exception ex)
                {
                    presetReadError = ex.GetBaseException().Message;
                }

                var byName = new Dictionary<string, ZapretPreset>(StringComparer.OrdinalIgnoreCase);
                var byPath = new Dictionary<string, ZapretPreset>(StringComparer.OrdinalIgnoreCase);
                var writtenTimes = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in presets)
                {
                    byName[Path.GetFileNameWithoutExtension(p.FilePath)] = p;
                    byPath[p.FilePath] = p;
                    try { writtenTimes[p.FilePath] = System.IO.File.GetLastWriteTimeUtc(p.FilePath); }
                    catch (Exception) { }
                }

                ZapretPreset? activePreset = null;
                string? activePresetPath = null;
                if (settings.PresetName is { Length: > 0 } chosenName)
                {
                    if (byName.TryGetValue(chosenName, out activePreset))
                    {
                        activePresetPath = activePreset.FilePath;
                    }
                    else if (ZapretPaths.FindPreset(chosenName) is { } chosenFile)
                    {
                        activePresetPath = chosenFile;
                        try { activePreset = new PresetReader().Load(chosenFile); }
                        catch (Exception) { }
                    }
                }

                // Списки рецептов и слотов подделок считаем в фоне — на потоке окна
                // ставим только подписи счётчиков, а само визуальное дерево скрытых
                // секций достраиваем лениво при раскрытии.
                var catalogRows = CatalogRows.Build(activePreset, providers);
                var fakeSlots = activePreset is null ? [] : FakeChoice.Slots(activePreset);
                var gameFakeSlots = FakeChoice.GameFilterSlots();
                var inactiveFakes = FakeChoice.InactiveSections(
                    activePreset,
                    LoadOffAddressLists(),
                    discordVoiceIpFallbackActive: settings.Discord is { Active: true, VoiceIpFallback: true },
                    gameFilterEnabled: settings.GameFilter);

                return (settings, paths, engineExists, providers, fakesAvailable, files, presets, byName, byPath, writtenTimes, activePreset, activePresetPath, catalogRows, fakeSlots, gameFakeSlots, inactiveFakes, presetReadError);
            });

            if (gen != _reloadGen || !IsLoaded)
                return;

            _loadedPresets = snap.byName;
            _providers = snap.providers;
            _availableFakes = snap.fakesAvailable;

            var settings = snap.settings;
            SyncOrchestraView(settings);
            GameFilterSwitch.IsChecked = settings.GameFilter;
            OptimizeWinwsSwitch.IsChecked = settings.OptimizeWinws;
            ShowChosen(settings, snap.activePreset);
            ShowYoutube(settings);
            ShowDiscord(settings);
            ShowEngine(snap.paths, snap.engineExists);

            // До списка пресетов, а не после: список умеет уйти по короткому
            // пути — пустая папка, нечитаемый файл, — и каталог, собираемый
            // следом, в этих случаях не собирался бы вовсе. А он осмыслен
            // и без пресетов: это перечень того, что бывает.
            ShowCatalog(settings, snap.activePreset, snap.providers, snap.catalogRows);
            ShowFakes(settings, snap.activePreset, snap.fakesAvailable, snap.activePresetPath, snap.fakeSlots, snap.gameFakeSlots, snap.inactiveFakes);

            if (snap.presetReadError is not null)
            {
                Status.Text = "Пресеты не читаются: " + snap.presetReadError;
                return;
            }

            if (snap.files.Count == 0)
            {
                Status.Text = $"В папке {ZapretPaths.PresetDirectory} нет ни одного пресета.";
                _rows = [];
                Redraw();
                return;
            }

            var rows = PresetNewness.Order(
                snap.presets.Select(preset => Row(preset, settings.PresetName)),
                row => row.Name,
                row => row.Version);

            _rows = rows;
            Redraw();

            PresetsCountText.Text = $"{rows.Count} · наших {rows.Count(r => r.Official)}";
            PresetsCountBadge.Visibility = Visibility.Visible;
            Status.Text = string.Empty;

            StartCounting(rows, snap.paths?.Root, snap.writtenTimes, snap.byPath);
        }
        catch (Exception ex)
        {
            if (gen == _reloadGen && IsLoaded)
                Status.Text = "Пресеты не читаются: " + ex.GetBaseException().Message;
        }
    }

    private ZapretPreset? ActivePreset(AppSettings settings)
    {
        if (settings.PresetName is not { Length: > 0 } name)
            return null;

        if (_loadedPresets.TryGetValue(name, out var cached))
            return cached;

        if (ZapretPaths.FindPreset(name) is not { } path)
            return null;

        try
        {
            var loaded = new PresetReader().Load(path);
            _loadedPresets[name] = loaded;
            return loaded;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static PresetRow Row(ZapretPreset preset, string? chosen)
    {
        int active = preset.ActiveSections.Count();
        int pass = preset.Sections.Count(s => s.IsPassThrough);
        int fake = preset.ActiveSections.Count(s => s.UsesFakePackets);

        var file = Path.GetFileName(preset.FilePath);

        // Пресет зовётся по своему файлу, а не по названию внутри него.
        // Так его и находит запуск: ZapretPaths.FindPreset ищет по имени
        // файла. Пока показывалось внутреннее название, два разных файла
        // с одинаковым названием выглядели как одна строка, повторённая
        // дважды, переименование файла ничего не меняло, а сохранённый выбор
        // и поиск при запуске расходились на ровном месте.
        var name = Path.GetFileNameWithoutExtension(file);

        var detail = $"{preset.Sections.Count} {Ending(preset.Sections.Count, "секция", "секции", "секций")}: "
            + $"{active} с десинком, {pass} нетронутыми";

        // Название изнутри показывается, когда расходится с именем файла:
        // его писал автор пресета, и по нему пресет узнают в чужих советах.
        if (!string.IsNullOrWhiteSpace(preset.Name)
            && !string.Equals(preset.Name, name, StringComparison.OrdinalIgnoreCase))
        {
            detail = $"внутри «{preset.Name}» · {detail}";
        }

        return new PresetRow(
            name,
            preset.BuiltinVersion ?? string.Empty,

            // Про поддельные пакеты сказано отдельно, потому что именно они
            // ломаются под поднятым TUN, если трафик из туннеля не выведен.
            // Замер 2026-08-23; чистые split и disorder его переживают.
            // Чем грозят — в подсказке строки: одна и та же фраза под каждым
            // пресетом читалась шумом.
            fake == 0
                ? string.Empty
                : $"{fake} с поддельным пакетом")
        {
            File = file,
            FilePath = preset.FilePath,
            Detail = detail,
            Chosen = string.Equals(name, chosen, StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// Досчитывает, сколько каждый пресет покрывает.
    /// </summary>
    /// <remarks>
    /// В стороне от показа: счёт открывает каждый список, на который ссылается
    /// пресет, а их дюжина на дюжину файлов. Ждать этого, чтобы показать
    /// названия, которые уже разобраны, значит держать раздел пустым секунду
    /// на ровном месте.
    /// </remarks>
    /// <summary>
    /// Покрытие пресетов, уже посчитанное, — до изменения файла.
    /// </summary>
    /// <remarks>
    /// Раздел пересоздаётся при каждом заходе, а счёт стоит дорого: замер 01.10 —
    /// около 50 мс и сотни тысяч строк из списков на пресет, шестнадцать пресетов.
    /// Пересчитывать то, что не менялось, незачем.
    /// </remarks>
    private static readonly ConcurrentDictionary<string, (DateTime Written, int Domains, int Addresses)> Coverage =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Пауза перед счётом — чтобы раздел успел проявиться ровно.</summary>
    private static readonly TimeSpan CountingDelay = TimeSpan.FromMilliseconds(400);

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void StartCounting(
        IReadOnlyList<PresetRow> rows,
        string? knownRoot = null,
        IReadOnlyDictionary<string, DateTime>? writtenTimes = null,
        IReadOnlyDictionary<string, ZapretPreset>? loadedByPath = null)
    {
        var root = knownRoot ?? ZapretPaths.Discover()?.Root;

        if (root is null)
            return;

        var counting = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _counting, counting));

        var token = counting.Token;
        var pending = new List<(PresetRow Row, string Path, DateTime? Written, ZapretPreset? Preset)>();

        foreach (var row in rows)
        {
            // Полный путь (у пресетов из модов файл лежит в mods\<id>\presets\, а не в presets\).
            var path = string.IsNullOrEmpty(row.FilePath)
                ? Path.Combine(ZapretPaths.PresetDirectory, row.File)
                : row.FilePath;

            ZapretPreset? preset = null;
            loadedByPath?.TryGetValue(path, out preset);

            if (writtenTimes is not null && writtenTimes.TryGetValue(path, out var written))
            {
                if (Coverage.TryGetValue(path, out var known) && known.Written == written)
                    row.Detail += Covered(known.Domains, known.Addresses);
                else
                    pending.Add((row, path, written, preset));
            }
            else
            {
                // Не делаем File.GetLastWriteTimeUtc на UI-потоке — проверим в фоне.
                pending.Add((row, path, null, preset));
            }
        }

        if (pending.Count == 0)
        {
            Interlocked.CompareExchange(ref _counting, null, counting);
            counting.Dispose();
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(CountingDelay, token);

                var reader = new PresetReader();

                foreach (var (row, path, knownWritten, loadedPreset) in pending)
                {
                    if (token.IsCancellationRequested)
                        return;

                    DateTime written;
                    if (knownWritten is { } w)
                    {
                        written = w;
                    }
                    else
                    {
                        try
                        {
                            if (!System.IO.File.Exists(path))
                                continue;
                            written = System.IO.File.GetLastWriteTimeUtc(path);
                        }
                        catch (Exception)
                        {
                            continue;
                        }

                        if (Coverage.TryGetValue(path, out var cached) && cached.Written == written)
                        {
                            if (!token.IsCancellationRequested)
                                _ = Dispatcher.BeginInvoke(() => row.Detail += Covered(cached.Domains, cached.Addresses));
                            continue;
                        }
                    }

                    int domains;
                    int addresses;

                    try
                    {
                        var preset = loadedPreset ?? reader.Load(path);

                        domains = reader.CollectCoveredDomains(preset, root).Count;
                        addresses = reader.CollectCoveredAddresses(preset, root).Count;
                    }
                    catch (Exception)
                    {
                        // Список, на который ссылается пресет, мог не приехать
                        // с установкой Zapret. Пресет от этого не перестаёт быть
                        // выбираемым — просто покрытие неизвестно.
                        continue;
                    }

                    Coverage[path] = (written, domains, addresses);

                    if (token.IsCancellationRequested)
                        return;

                    // Без ожидания и без пересборки: строка обновит себя сама.
                    _ = Dispatcher.BeginInvoke(() => row.Detail += Covered(domains, addresses));
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.CompareExchange(ref _counting, null, counting);
                counting.Dispose();
            }
        });
    }

    private static string Covered(int domains, int addresses) => $" · {domains} доменов, {addresses} подсетей";

    /// <summary>
    /// Раскладывает строки по двум спискам — с поиском, если он задан.
    /// </summary>
    /// <remarks>
    /// Пустая половина скрывается вместе с заголовком: подпись «Пресеты
    /// сообщества» над пустотой обещает то, чего нет. Заголовок наших при
    /// поиске остаётся: поле поиска стоит рядом с ним.
    /// </remarks>
    private void Redraw()
    {
        var needle = Search.Text.Trim();
        bool searching = needle.Length > 0;

        bool Fits(PresetRow row) =>
            !searching || row.Name.Contains(needle, StringComparison.OrdinalIgnoreCase);

        var ours = _rows.Where(row => row.Official && Fits(row)).ToList();
        var theirs = _rows.Where(row => !row.Official && Fits(row)).ToList();

        // Не обнуляем ItemsSource перед присваиванием и не меняем его, если состав
        // тот же: PresetRow теперь извещает об изменении Chosen сам, без перестройки дерева.
        if (Own.ItemsSource is not List<PresetRow> shownOurs || !shownOurs.SequenceEqual(ours, ReferenceEqualityComparer.Instance))
            Own.ItemsSource = ours;

        if (Others.ItemsSource is not List<PresetRow> shownTheirs || !shownTheirs.SequenceEqual(theirs, ReferenceEqualityComparer.Instance))
            Others.ItemsSource = theirs;

        Show(OwnHeader, searching || ours.Count > 0);
        Show(OthersHeader, theirs.Count > 0);

        NothingFound.Text = $"Пресетов с «{needle}» в имени нет.";
        NothingFound.Visibility = searching && ours.Count == 0 && theirs.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnSearch(object sender, TextChangedEventArgs e) => Redraw();

    /// <summary>Ширина, ниже которой плитки параметров встают друг под друга.</summary>
    private const double ParamsSideBySide = 760;

    private bool? _lastParamsSide;

    /// <summary>
    /// Плитки «Параметров работы» рядом или друг под другом.
    /// </summary>
    /// <remarks>
    /// По ширине самой сетки, а не окна: окно масштабируется («Шрифт и размер»),
    /// и считать надо в тех точках, в которых плитки и раскладываются.
    /// </remarks>
    private void OnParamsSize(object sender, SizeChangedEventArgs e)
    {
        bool side = ParamsGrid.ActualWidth >= ParamsSideBySide;
        if (_lastParamsSide == side)
            return;

        _lastParamsSide = side;

        Grid.SetRow(CaptureTile, side ? 0 : 1);
        Grid.SetColumn(CaptureTile, side ? 2 : 0);
        Grid.SetColumnSpan(CaptureTile, side ? 1 : 3);
        Grid.SetColumnSpan(GameFilterTile, side ? 1 : 3);
        CaptureTile.Margin = new Thickness(0, side ? 0 : 12, 0, 0);

        Grid.SetRow(OptimizeWinwsTile, side ? 1 : 2);
        Grid.SetColumn(OptimizeWinwsTile, 0);
        Grid.SetColumnSpan(OptimizeWinwsTile, 3);
    }

    /// <summary>Ширина, ниже которой карточки автонастройки YouTube и Discord встают друг под друга.</summary>
    private const double TuneSideBySide = 860;

    private bool? _lastTuneSide;

    /// <summary>Карточки автонастройки YouTube и Discord рядом на широком окне или друг под друга на узком.</summary>
    private void OnTuneSize(object sender, SizeChangedEventArgs e)
    {
        bool side = TuneGrid.ActualWidth >= TuneSideBySide;
        if (_lastTuneSide == side)
            return;

        _lastTuneSide = side;

        Grid.SetRow(DiscordCard, side ? 0 : 1);
        Grid.SetColumn(DiscordCard, side ? 2 : 0);
        Grid.SetColumnSpan(DiscordCard, side ? 1 : 3);
        Grid.SetColumnSpan(YoutubeCard, side ? 1 : 3);
        DiscordCard.Margin = new Thickness(0, side ? 0 : 12, 0, 0);
    }

    private static void Show(UIElement header, bool visible) =>
        header.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private IReadOnlyList<CatalogRow>? _pendingCatalogRows;
    private bool _catalogDirty;

    private (string Key, IReadOnlyList<FakeSlot> Slots, IReadOnlyList<FakeBlob> Available, IReadOnlyList<FakeSwap> Mine, IReadOnlyList<FakeSlot> GameSlots, IReadOnlyList<FakeSwap> GameSwaps, IReadOnlyDictionary<string, string> Inactive)? _pendingFakes;
    private bool _fakesDirty;

    /// <summary>
    /// Каталог рецептов и вердикт по каждому.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Приёмы читаются с диска при каждом показе. Модули приходят вместе
    /// с движком, обновляются с ним, а подключить их можно и прямо отсюда —
    /// список, сложенный однажды, показывал бы вчерашнюю правду.
    /// </para>
    /// <para>
    /// Ошибки чтения не срывают вкладку: без приёмов каталог остаётся
    /// перечнем без вердиктов, и это честнее пустого места. Пока каталог
    /// свёрнут, <see cref="Catalog"/> не заполняется до раскрытия.
    /// </para>
    /// </remarks>
    private void ShowCatalog(
        AppSettings settings,
        ZapretPreset? loadedPreset = null,
        IReadOnlyDictionary<string, string>? loadedProviders = null,
        IReadOnlyList<CatalogRow>? prebuiltRows = null)
    {
        ZapretPreset? preset = loadedPreset;
        IReadOnlyDictionary<string, string> providers = loadedProviders
            ?? (_providers.Count > 0 ? _providers : new Dictionary<string, string>(StringComparer.Ordinal));

        IReadOnlyList<CatalogRow> rows;

        if (prebuiltRows is not null)
        {
            rows = prebuiltRows;
        }
        else
        {
            try
            {
                if (loadedProviders is null && providers.Count == 0 && ZapretPaths.Discover() is { } paths)
                    providers = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory));

                if (preset is null && settings.PresetName is { Length: > 0 } name)
                    preset = ActivePreset(settings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Пусть каталог будет без вердиктов.
            }

            rows = CatalogRows.Build(preset, providers);
        }

        int ready = rows.Count(r => r.Complaint.Length == 0);

        _pendingCatalogRows = rows;
        _catalogDirty = true;

        if (Catalog.Visibility == Visibility.Visible)
        {
            Catalog.ItemsSource = rows;
            _catalogDirty = false;
        }

        // Где выбирается рецепт — в подсказке «i» у заголовка; здесь только счёт.
        CatalogNote.Text = preset is null
            ? $"Рецептов в каталоге: {rows.Count}; пресет не выбран."
            : providers.Count == 0
                ? $"Рецептов в каталоге: {rows.Count}. Модули движка не читаются — доступность не проверена."
                : $"Рецептов в каталоге: {rows.Count}, из них «{settings.DescribePreset()}» потянет {ready}.";
    }

    /// <summary>
    /// Подделки секций выбранного пресета: где стоят и что выбрано вместо них.
    /// </summary>
    /// <remarks>
    /// Строки — кодом, а не шаблоном: у каждой свой список образцов, по протоколу
    /// секции (FakeChoice.Fitting), и свой выбор из настроек. Пока карточка свёрнута,
    /// строки контролов не строятся до раскрытия (<see cref="OnFakesToggle"/>).
    /// </remarks>
    private static IReadOnlyList<string> LoadOffAddressLists()
    {
        try
        {
            return AddressSectionsOff.Choose(UserRulesFile.Load(UserRulesFile.DefaultPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
        {
            return AddressSectionsOff.Read();
        }
    }

    private void ShowFakes(
        AppSettings settings,
        ZapretPreset? loadedPreset = null,
        IReadOnlyList<FakeBlob>? loadedAvailable = null,
        string? knownPresetPath = null,
        IReadOnlyList<FakeSlot>? loadedSlots = null,
        IReadOnlyList<FakeSlot>? loadedGameSlots = null,
        IReadOnlyDictionary<string, string>? loadedInactive = null)
    {
        var path = knownPresetPath ?? (settings.PresetName is { } name ? ZapretPaths.FindPreset(name) : null);

        if (path is null)
        {
            _pendingFakes = null;
            _fakesDirty = false;
            FakesList.Children.Clear();
            FakesNote.Text = "Пресет не выбран или не найден.";
            return;
        }

        ZapretPreset? preset = loadedPreset;
        IReadOnlyList<FakeSlot> slots;

        if (loadedSlots is not null && preset is not null)
        {
            slots = loadedSlots;
        }
        else
        {
            try
            {
                preset ??= ActivePreset(settings) ?? new PresetReader().Load(path);
                slots = FakeChoice.Slots(preset);
            }
            catch (Exception ex)
            {
                _pendingFakes = null;
                _fakesDirty = false;
                FakesList.Children.Clear();
                FakesNote.Text = "Пресет не читается: " + ex.GetBaseException().Message;
                return;
            }
        }

        var key = Path.GetFileNameWithoutExtension(path);
        var available = loadedAvailable ?? (_availableFakes.Count > 0 ? _availableFakes : FakeChoice.Available(ZapretPaths.Discover()?.Root));
        var mine = settings.FakeSwaps.Where(s => string.Equals(s.Preset, key, StringComparison.OrdinalIgnoreCase)).ToList();
        var gameSlots = loadedGameSlots ?? FakeChoice.GameFilterSlots();
        var games = settings.FakeSwaps.Where(s => s.Preset == FakeChoice.GameFilterKey).ToList();
        var inactive = loadedInactive ?? FakeChoice.InactiveSections(
            preset,
            LoadOffAddressLists(),
            discordVoiceIpFallbackActive: settings.Discord is { Active: true, VoiceIpFallback: true },
            gameFilterEnabled: settings.GameFilter);

        int totalSlots = slots.Count + gameSlots.Count;
        int changed = slots.Count(slot => mine.Any(s => s.Section == slot.Section && s.Slot == slot.Slot))
            + gameSlots.Count(slot => games.Any(s => s.Section == slot.Section && s.Slot == slot.Slot));
        int changedInactive = slots.Count(slot => inactive.ContainsKey(slot.Section) && mine.Any(s => s.Section == slot.Section && s.Slot == slot.Slot))
            + gameSlots.Count(slot => inactive.ContainsKey(slot.Section) && games.Any(s => s.Section == slot.Section && s.Slot == slot.Slot));

        FakesNote.Text = totalSlots == 0
            ? $"В пресете «{key}» подделок нет."
            : changed == 0
                ? $"Мест с подделкой: {totalSlots}. Все — как в пресете."
                : changedInactive > 0
                    ? $"Мест с подделкой: {totalSlots}, изменено: {changed} (из них не запущено: {changedInactive})."
                    : $"Мест с подделкой: {totalSlots}, изменено: {changed}.";

        _pendingFakes = (key, slots, available, mine, gameSlots, games, inactive);
        _fakesDirty = true;

        if (FakesCard.Visibility == Visibility.Visible)
            PopulateFakes();
    }

    private void PopulateFakes()
    {
        FakesList.Children.Clear();
        _fakesDirty = false;

        if (_pendingFakes is not { } data)
            return;

        foreach (var slot in data.Slots)
        {
            data.Inactive.TryGetValue(slot.Section, out var reason);
            FakesList.Children.Add(FakeRow(data.Key, slot, data.Available, data.Mine, reason));
        }

        // Секции game filter — одни на любой пресет, и выбор у них общий (№64).
        foreach (var slot in data.GameSlots)
        {
            data.Inactive.TryGetValue(slot.Section, out var reason);
            FakesList.Children.Add(FakeRow(FakeChoice.GameFilterKey, slot, data.Available, data.GameSwaps, reason));
        }

        NarrowFakes();
    }

    private Grid FakeRow(string preset, FakeSlot slot, IReadOnlyList<FakeBlob> available, IReadOnlyList<FakeSwap> mine, string? inactiveReason)
    {
        // По чему ищет поле над списком: имя секции, шаг, её списки и фильтры, выбранная подделка.
        var chosen = mine.FirstOrDefault(s => s.Section == slot.Section && s.Slot == slot.Slot)?.Blob;
        var row = new Grid { Margin = new Thickness(0, 10, 0, 0), Tag = $"{slot.Section} {slot.Step} {slot.Hints} {chosen}" };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        words.Children.Add(new TextBlock { Text = slot.Section, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        words.Children.Add(new TextBlock
        {
            Text = slot.StepLabel,
            Style = (Style)FindResource("Caption"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = slot.Step,
            Margin = new Thickness(0, 2, 0, 0),
        });

        if (!string.IsNullOrWhiteSpace(inactiveReason))
        {
            var warn = new TextBlock
            {
                Text = char.ToUpperInvariant(inactiveReason[0]) + inactiveReason[1..],
                Style = (Style)FindResource("Caption"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0),
            };
            warn.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            words.Children.Add(warn);
        }

        row.Children.Add(words);

        var offer = FakeChoice.Fitting(slot, available).ToList();

        // Выбранное раньше показывается, даже если файла больше нет или он другого рода.
        if (chosen is not null && offer.All(b => b.Id != chosen))
            offer.Insert(0, new FakeBlob(chosen, FakeChoice.KindOf(chosen), false));

        // Выбор — окном (FakePickerWindow), а не выпадающим списком: на прозрачном
        // фоне темы список сливался со строками под ним (владелец 03.11).
        var side = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var fakeLabel = new TextBlock
        {
            Text = chosen is null
                ? (preset == FakeChoice.GameFilterKey ? $"как есть — {Path.GetFileNameWithoutExtension(slot.BlobFile ?? slot.Blob)}" : $"как в пресете — {slot.Blob}")
                : $"{Path.GetFileNameWithoutExtension(chosen)} вместо {Path.GetFileNameWithoutExtension(slot.BlobFile ?? slot.Blob)}",
            Style = (Style)FindResource("Caption"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        fakeLabel.SetResourceReference(TextBlock.ForegroundProperty, chosen is null ? "Muted" : "Accent");
        side.Children.Add(fakeLabel);

        var change = new Button { Content = "Сменить…", Style = (Style)FindResource("Ghost"), Padding = new Thickness(14, 8, 14, 8) };
        change.Click += (_, _) =>
        {
            var picker = new FakePickerWindow(slot, offer, chosen, ZapretPaths.Discover()?.Root, inactiveReason) { Owner = Window.GetWindow(this) };

            if (picker.ShowDialog() == true && picker.Picked != chosen)
                SaveFake(preset, slot, picker.Picked, inactiveReason);
        };
        side.Children.Add(change);

        Grid.SetColumn(side, 1);
        row.Children.Add(side);

        return row;
    }

    private void SaveFake(string preset, FakeSlot slot, string? blob, string? inactiveReason)
    {

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var swaps = settings.FakeSwaps
                .Where(s => !(string.Equals(s.Preset, preset, StringComparison.OrdinalIgnoreCase)
                              && s.Section == slot.Section && s.Slot == slot.Slot))
                .ToList();

            if (blob is not null)
                swaps.Add(new FakeSwap(preset, slot.Section, slot.Slot, blob));

            settings = settings with { FakeSwaps = swaps };
            settings.Save(AppSettings.DefaultPath);

            FakesStatus.Text = blob is null
                ? $"«{slot.Section}»: снова как было ({slot.Blob}). Действует со следующего запуска движков."
                : !string.IsNullOrWhiteSpace(inactiveReason)
                    ? $"«{slot.Section}»: {Path.GetFileNameWithoutExtension(blob)} вместо {slot.Blob}. Внимание: {inactiveReason} — подделка начнёт действовать только после включения этой секции."
                    : $"«{slot.Section}»: {Path.GetFileNameWithoutExtension(blob)} вместо {slot.Blob}. Действует со следующего запуска движков.";
            FakesStatus.Visibility = Visibility.Visible;

            Journal.Write("десинк", $"подделка секции «{slot.Section}» ({preset}): {(blob ?? "как в пресете")}");

            ShowFakes(settings);
            this.Offer($"Подделка для «{slot.Section}» изменена");
        }
        catch (Exception ex)
        {
            FakesStatus.Text = "Выбор не сохранился: " + ex.GetBaseException().Message;
            FakesStatus.Visibility = Visibility.Visible;
        }
    }

    private void OnFakesSearch(object sender, TextChangedEventArgs e) => NarrowFakes();

    /// <summary>Прячет строки, где нет искомого: мест в V12 Lite — 25, листать их долго.</summary>
    private void NarrowFakes()
    {
        var text = FakesSearch.Text.Trim();
        int shown = 0;

        foreach (var row in FakesList.Children.OfType<FrameworkElement>())
        {
            bool fits = text.Length == 0 || (row.Tag as string ?? string.Empty).Contains(text, StringComparison.OrdinalIgnoreCase);
            row.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
            shown += fits ? 1 : 0;
        }

        FakesNothing.Visibility = shown == 0 && FakesList.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnFakesToggle(object sender, RoutedEventArgs e)
    {
        var open = FakesCard.Visibility != Visibility.Visible;

        if (open && _fakesDirty)
            PopulateFakes();

        FakesCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        Chevrons.Turn(FakesChevron, open);
        if (open && IsLoaded)
            Motion.Reveal(FakesCard, dy: -6, ms: 170);
    }

    /// <summary>
    /// Разворачивает каталог рецептов.
    /// </summary>
    /// <remarks>
    /// Тем же приёмом, что «Свой домен» и «Порядок вычисления» в маршрутах:
    /// два разных способа свернуть на одном экране читались бы как два
    /// разных вида карточек.
    /// </remarks>
    private void OnCatalogToggle(object sender, RoutedEventArgs e)
    {
        var open = Catalog.Visibility != Visibility.Visible;

        if (open && _catalogDirty)
        {
            Catalog.ItemsSource = _pendingCatalogRows;
            _catalogDirty = false;
        }

        Catalog.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        Chevrons.Turn(CatalogChevron, open);
        if (open && IsLoaded)
            Motion.Reveal(Catalog, dy: -6, ms: 170);
    }

    /// <summary>
    /// Дописать пресету недостающий модуль.
    /// </summary>
    /// <remarks>
    /// Со спросом. Правка чужого файла — не то, что делают в ответ
    /// на нажатие, а среди пресетов есть доставшиеся от Zapret, за состав
    /// которых мы не отвечаем.
    /// </remarks>
    private void OnConnectModule(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }
            || Catalog.ItemsSource is not IEnumerable<CatalogRow> rows)
        {
            return;
        }

        if (rows.FirstOrDefault(r => r.Id == id) is not { Missing: { } module })
            return;

        var settings = AppSettings.Load(AppSettings.DefaultPath);

        if (settings.PresetName is not { Length: > 0 } name
            || ZapretPaths.FindPreset(name) is not { } file)
        {
            return;
        }

        if (!ConfirmDialog.Ask(
                this,
                "Подключить модуль",
                $"Дописать в пресет «{settings.DescribePreset()}» строку подключения модуля {module}?\n\n"
                    + "Меняется одна строка в шапке файла, остальное остаётся как есть. "
                    + "Новые рецепты станут доступны при следующем запуске движков.",
                "Подключить",
                "Отмена",
                ConfirmTone.Neutral))
            return;

        try
        {
            var result = PresetModules.Connect(file, module);
            if (result == PresetModules.Result.Connected)
            {
                // Сбрасываем кэш пресета: файл на диске уже изменился, и каталог
                // ниже должен перечитать новые --lua-init.
                _loadedPresets.Remove(name);
                this.OfferExternal(
                    key: $"ext:desync:module:{RestartOffer.NormalizeKeyPart(module)}",
                    category: NetZapret.Core.PendingChanges.PendingChangesDiff.CategoryDesync,
                    label: $"Модуль {module}",
                    oldValue: string.Empty,
                    newValue: "подключён к пресету");
            }

            Status.Text = result switch
            {
                PresetModules.Result.Connected =>
                    $"Модуль {module} подключён. Рецепты из него заработают после перезапуска движков.",
                PresetModules.Result.Already =>
                    $"Модуль {module} и так подключён — файл не тронут.",
                _ =>
                    $"В пресете нет ни одной строки --lua-init, дописывать не к чему. "
                        + "Откройте его в редакторе.",
            };
        }
        catch (Exception ex)
        {
            Status.Text = $"Модуль {module} подключить не вышло: {ex.GetBaseException().Message}";
        }

        ShowCatalog(settings);
    }

    private void ShowChosen(AppSettings settings, ZapretPreset? loadedPreset = null)
    {
        ChosenName.Text = settings.DescribePreset();

        // Строкой — только когда пресет не действует; что выбранный применяется
        // при запуске движков, понятно и так.
        ChosenDetail.Text = settings.Mode == OperatingMode.Off
            ? "Режим «выключено»: десинк не запустится, какой бы пресет ни стоял."
            : settings.PresetName is null
                ? "Пакеты не правятся. Всё, что закрыто по имени, останется закрытым — кроме того, что уведено через VPN."
                : string.Empty;
        ChosenDetail.Visibility = ChosenDetail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        Recommended.Visibility = string.Equals(settings.PresetName, AppSettings.DefaultPresetName,
            StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Открывать нечего, пока пресет не выбран: карточка в этом состоянии
        // описывает отсутствие выбора, а не файл.
        EditButton.IsEnabled = settings.PresetName is not null;

        // Подсказка перехвата говорит о выбранном пресете — сменился он,
        // сменилось и то, какие его секции останутся без трафика.
        ShowCapture(settings, loadedPreset);
    }

    /// <summary>Уровни перехвата в порядке списка: от узкого к широкому.</summary>
    private static readonly CaptureWidth[] CaptureOrder = [CaptureWidth.Sites, CaptureWidth.Preset, CaptureWidth.All];

    /// <summary>Идёт заполнение списка — выбор не записывать.</summary>
    private bool _fillingCapture;

    private void OnCapture(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingCapture || CaptureBox.SelectedIndex < 0)
            return;

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var width = CaptureOrder[CaptureBox.SelectedIndex];

            // Выбор того же самого — не выбор.
            if (settings.Capture == width)
                return;

            var next = settings with { Capture = width };

            next.Save(AppSettings.DefaultPath);
            ShowCapture(next, ActivePreset(next));

            Status.Text = $"Перехват: {PresetCapture.Word(width)}. Действует со следующего запуска движков.";
            this.Offer($"Перехват: {PresetCapture.Word(width)}");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>Ставит выбор в списке и пишет, что выйдет на деле с выбранным пресетом.</summary>
    private void ShowCapture(AppSettings settings, ZapretPreset? loadedPreset = null)
    {
        // Заполняем, не поднимая события выбора: иначе показ тут же
        // записал бы состояние обратно и предложил перезапуск.
        _fillingCapture = true;
        CaptureBox.SelectedIndex = Array.IndexOf(CaptureOrder, settings.Capture);
        _fillingCapture = false;

        CaptureHint.Text = DescribeCapture(settings, loadedPreset ?? ActivePreset(settings));
    }

    /// <summary>
    /// Порты перехвата и секции, которые при этом уровне потеряют трафик.
    /// </summary>
    /// <remarks>
    /// Секция, чьи порты вне перехвата, не получает трафика на них вовсе,
    /// а снаружи это неотличимо от неработающего рецепта. Сказать об этом
    /// должно окно, до запуска, а не человек через вечер разбора.
    /// </remarks>
    private static string DescribeCapture(AppSettings settings, ZapretPreset? preset = null)
    {
        if (settings.PresetName is not { } name)
            return "Пресет не выбран — десинк не запускается.";

        if (preset is null)
        {
            if (ZapretPaths.FindPreset(name) is not { } path)
                return $"Пресет «{name}» не найден в папке пресетов — что выйдет с перехватом, сказать нечем.";

            try
            {
                preset = new PresetReader().Load(path);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        if (PresetCapture.Effective(preset, settings.Capture) is not { } ports)
            return $"У пресета «{preset.Name}» полный фильтр перехвата (--wf-raw) — уровень к нему не применяется.";

        var text = $"Сейчас: TCP {ports.Tcp}, UDP {ports.Udp}"
            + (settings.GameFilter ? $"; game filter добавит {GameFilter.Ports}." : ".");

        var lost = PresetCapture.Unreached(preset, settings.Capture);

        if (lost.Count > 0)
            text += $"\nСекции «{preset.Name}», которые не получат трафик на этих портах: {string.Join("; ", lost)}.";

        return text;
    }

    /// <summary>
    /// Проверяет, есть ли чем применять пресет.
    /// </summary>
    /// <remarks>
    /// Пресеты наши, а движок — из установки Zapret. Без неё выбор
    /// сохраняется и не делает ничего, и молчать об этом нельзя: человек
    /// выберет пресет, увидит его в «Состоянии» и решит, что десинк работает.
    /// </remarks>
    private void ShowEngine(ZapretPaths? knownPaths = null, bool? knownExists = null)
    {
        var paths = knownPaths ?? ZapretPaths.Discover();
        bool exists = knownExists ?? (paths is not null && File.Exists(paths.ExecutablePath));

        if (exists)
        {
            MissingCard.Visibility = Visibility.Collapsed;
            return;
        }

        MissingCard.Visibility = Visibility.Visible;
        MissingTitle.Text = "Движок десинка не найден";

        MissingBody.Text = paths is null
            ? "Установка Zapret не обнаружена. Пресет выберется и сохранится, но применять его нечем: "
              + "winws2.exe и списки доменов лежат в ней."
            : $"Каталог найден ({paths.Root}), а winws2.exe в нём нет — ожидался в подпапке exe. "
              + "Возможно, антивирус увёз его в карантин: WinDivert рядом с ним помечается как RiskTool.";
    }

    /// <summary>Меню «…» у строки пресета.</summary>
    private void OnRowMore(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (sender is not FrameworkElement { Tag: string file } anchor)
            return;

        var path = _rows.FirstOrDefault(r => string.Equals(r.File, file, StringComparison.OrdinalIgnoreCase))?.FilePath;

        if (string.IsNullOrEmpty(path))
            path = ZapretPaths.FindPreset(Path.GetFileNameWithoutExtension(file)) ?? Path.Combine(ZapretPaths.PresetDirectory, file);

        bool fromMod = ZapretPaths.IsFromMod(path);
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

        menu.Items.Add(MenuEntry("", "Открыть в редакторе", () =>
        {
            Open(path);
            Status.Text = $"Открыт {file}. Правка подействует после перезапуска движков.";
        }));

        menu.Items.Add(MenuEntry("", "Показать файл в папке", () => _ = Task.Run(() =>
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"" })?.Dispose();
            }
            catch (Exception)
            {
            }
        })));


        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("", "Дублировать…", () => DuplicatePreset(path)));

        // Пресет поставки обновление вернёт под прежним именем, а пресет мода
        // принадлежит папке мода — переименовывается их копия в presets\.
        var rename = MenuEntry("", "Переименовать…", () => RenamePreset(file));

        if (fromMod)
        {
            rename.IsEnabled = false;
            rename.ToolTip = "Пресет из мода — переименуйте его копию.";
            ToolTipService.SetShowOnDisabled(rename, true);
        }
        else if (PresetFiles.Shipped(path))
        {
            rename.IsEnabled = false;
            rename.ToolTip = "Пресет программы возвращается с каждым обновлением — переименуйте его копию.";
            ToolTipService.SetShowOnDisabled(rename, true);
        }

        menu.Items.Add(rename);

        menu.IsOpen = true;
    }

    /// <summary>Копия пресета под новым именем — своя, правь сколько угодно.</summary>
    private void DuplicatePreset(string sourcePath)
    {
        var directory = ZapretPaths.PresetDirectory;
        var name = Path.GetFileNameWithoutExtension(sourcePath);

        var window = new PresetNameWindow(
            $"Копия «{name}»",
            "Копию можно править и переименовывать, обновление программы её не тронет. Подделки секций оригинала к ней не переходят.",
            "Создать",
            PresetFiles.CopyName(directory, name),
            directory)
        { Owner = Window.GetWindow(this) };

        if (window.ShowDialog() != true || window.Chosen is not { } chosen)
            return;

        var copy = PresetFiles.DuplicateFromPath(sourcePath, directory, chosen);
        Journal.Write("десинк", $"пресет «{name}» скопирован как «{chosen}»");

        Reload();
        Status.Text = $"Создан пресет «{Path.GetFileNameWithoutExtension(copy)}» — он в «Пресетах сообщества». Чтобы он заработал, нажмите «Применить».";
    }

    /// <summary>Новое имя своему пресету; выбор и подделки секций идут за ним.</summary>
    private void RenamePreset(string file)
    {
        var directory = ZapretPaths.PresetDirectory;
        var name = Path.GetFileNameWithoutExtension(file);

        var window = new PresetNameWindow(
            $"Переименовать «{name}»",
            "Если пресет выбран, выбор перейдёт на новое имя — со следующего запуска движков.",
            "Переименовать",
            name,
            directory,
            except: file)
        { Owner = Window.GetWindow(this) };

        if (window.ShowDialog() != true || window.Chosen is not { } chosen || chosen == name)
            return;

        PresetFiles.Rename(directory, file, chosen);

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        PresetFiles.Renamed(settings, name, chosen).Save(AppSettings.DefaultPath);
        Journal.Write("десинк", $"пресет «{name}» переименован в «{chosen}»");

        Reload();
        Status.Text = $"Пресет «{name}» теперь называется «{chosen}».";
    }

    private MenuItem MenuEntry(string glyph, string text, Action act) =>
        ContextMenuItems.Entry(glyph, text, () =>
        {
            try
            {
                act();
            }
            catch (Exception ex)
            {
                Status.Text = "Не вышло: " + ex.GetBaseException().Message;
            }
        });

    private void OnOpenFolder(object sender, RoutedEventArgs e) =>
        ShellOpen.OpenFolder(ZapretPaths.PresetDirectory, this,
            ex => Status.Text = "Не удалось открыть папку: " + ex.GetBaseException().Message);

    /// <summary>
    /// Открывает выбранный пресет в редакторе по умолчанию.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Пресет правится руками: в нём порядок секций, от которого зависит,
    /// до какой дойдёт очередь, и рецепты, подобранные замерами. Путь
    /// «открыть папку → найти нужный файл среди дюжины» проходился каждый раз
    /// заново, причём имя файла и название пресета внутри него совпадают
    /// не всегда — промахнуться было легко.
    /// </para>
    /// <para>
    /// Файл ищется тем же <see cref="ZapretPaths.FindPreset"/>, которым его
    /// находит запуск движков. Иначе открылся бы один файл, а применялся
    /// другой — и правка «не действовала» бы без всякого объяснения.
    /// </para>
    /// </remarks>
    private void OnOpenPreset(object sender, RoutedEventArgs e)
    {
        try
        {
            var name = AppSettings.Load(AppSettings.DefaultPath).PresetName;

            if (name is null)
            {
                Status.Text = "Пресет не выбран — открывать нечего.";
                return;
            }

            var path = ZapretPaths.FindPreset(name);

            if (path is null || !File.Exists(path))
            {
                Status.Text = $"Файл пресета «{name}» не найден (возможно, он удалён или его мод выключен).";
                return;
            }

            Open(path);

            // Про перезапуск сказано прямо: winws2 читает пресет один раз
            // при старте, и правка в открытом файле сама по себе не меняет
            // ничего. Без этой строки исправленная секция выглядит нерабочей.
            Status.Text = $"Открыт {Path.GetFileName(path)}. "
                + "Правка подействует после перезапуска движков на «Главной».";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось открыть пресет: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Открывает ipset-all — список адресов, по которому отбирает game filter.
    /// </summary>
    /// <remarks>
    /// Путь — тот, что у запуска: <see cref="GameFilter"/> ссылается на
    /// <c>lists/ipset-all.txt</c> от корня Zapret, а корень ищет
    /// <see cref="ZapretPaths.Discover"/>. Файл — из копии Zapret GUI и при
    /// обновлении программы приходит заново; свои сети, которые переживают
    /// обновление, — в <see cref="GameFilter.OwnList"/>.
    /// </remarks>
    private void OnOpenGameList(object sender, RoutedEventArgs e)
    {
        try
        {
            var root = ZapretPaths.Discover()?.Root;
            var path = root is null ? null : Path.Combine(root, "lists", "ipset-all.txt");

            if (path is null || !File.Exists(path))
            {
                Status.Text = "Файл ipset-all.txt не найден — движок десинка не установлен.";
                return;
            }

            Open(path);

            Status.Text = "Открыт ipset-all.txt. Правка подействует после перезапуска движков.";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось открыть ipset-all.txt: " + ex.GetBaseException().Message;
        }

        e.Handled = true;
    }

    /// <summary>
    /// Отдаёт файл системе, а при отказе — «Блокноту».
    /// </summary>
    /// <remarks>
    /// Через оболочку, чтобы открылся редактор, которым человек правит текст,
    /// а не навязанный нами. Но у .txt может не быть сопоставленной программы
    /// вовсе — тогда оболочка отвечает отказом, и «Блокнот» здесь лучше
    /// сообщения об ошибке: он есть в любой Windows.
    /// </remarks>
    private static void Open(string path) => _ = Task.Run(() =>
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = "notepad.exe", Arguments = $"\"{path}\"" })?.Dispose();
            }
            catch (Exception)
            {
            }
        }
        catch (Exception)
        {
        }
    });

    private void OnDragOver(object sender, DragEventArgs e)
    {
        bool ours = Dropped(e).Count > 0;

        e.Effects = ours ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        DropHint.Visibility = ours ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnDragLeave(object sender, DragEventArgs e) =>
        DropHint.Visibility = Visibility.Collapsed;

    /// <summary>
    /// Кладёт принесённые файлы в папку пресетов.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Копируем, а не переносим и не ссылаемся: человек тащит файл из папки
    /// загрузок, которую однажды почистит, — а пресет к тому времени станет
    /// тем, чем держится весь обход.
    /// </para>
    /// <para>
    /// Разбор до копирования, а не после. Файл, который не читается нашим
    /// разбором, лёг бы в папку и молча не появился в списке — и человек
    /// решил бы, что перетаскивание не работает вовсе.
    /// </para>
    /// </remarks>
    private void OnDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;

        var files = Dropped(e);

        if (files.Count == 0)
            return;

        // Выносим импорт и возможное модальное окно MessageBox из обработчика OLE Drop,
        // чтобы не блокировать проводник Windows на время ответа пользователя.
        _ = Dispatcher.BeginInvoke(() => ImportDroppedFiles(files));
    }

    private void ImportDroppedFiles(IReadOnlyList<string> files)
    {
        if (!IsLoaded)
            return;

        var taken = new List<string>();
        var refused = new List<string>();

        foreach (var file in files)
        {
            try
            {
                var preset = new PresetReader().Load(file);

                if (preset.Sections.Count == 0)
                {
                    refused.Add($"{Path.GetFileName(file)} — ни одной секции");
                    continue;
                }

                Directory.CreateDirectory(ZapretPaths.PresetDirectory);

                var target = Path.Combine(ZapretPaths.PresetDirectory, Path.GetFileName(file));

                // Чужой файл не затираем молча: одноимённый пресет мог быть
                // тем, на котором сейчас держится обход.
                if (File.Exists(target)
                    && !string.Equals(Path.GetFullPath(target), Path.GetFullPath(file),
                        StringComparison.OrdinalIgnoreCase))
                {
                    if (!ConfirmDialog.Ask(
                            this,
                            "Заменить пресет?",
                            $"Пресет «{Path.GetFileNameWithoutExtension(file)}» уже есть. Заменить?",
                            "Заменить",
                            "Оставить прежний",
                            ConfirmTone.Warn))
                    {
                        refused.Add($"{Path.GetFileName(file)} — оставлен прежний");
                        continue;
                    }
                }

                File.Copy(file, target, overwrite: true);
                taken.Add(preset.Name);
            }
            catch (Exception ex)
            {
                refused.Add($"{Path.GetFileName(file)} — {ex.GetBaseException().Message}");
            }
        }

        Reload();

        Status.Text = (taken.Count, refused.Count) switch
        {
            (0, 0) => Status.Text,
            (_, 0) => $"Добавлено: {string.Join(", ", taken)}.",
            (0, _) => "Не взято: " + string.Join("; ", refused),
            _ => $"Добавлено: {string.Join(", ", taken)}. Не взято: {string.Join("; ", refused)}",
        };
    }

    /// <summary>Файлы .txt из того, что принесли; всё прочее пресетом быть не может.</summary>
    private static IReadOnlyList<string> Dropped(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return [];

        return e.Data.GetData(DataFormats.FileDrop) is not string[] files
            ? []
            : files
                .Where(f => File.Exists(f)
                    && Path.GetExtension(f).Equals(".txt", StringComparison.OrdinalIgnoreCase))
                .ToList();
    }

    private void OnChoose(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name })
            Save(name);
    }

    private void Save(string name)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath) with { PresetName = name };
            settings.Save(AppSettings.DefaultPath);

            var preset = ActivePreset(settings);
            ShowChosen(settings, preset);

            // Каталог говорит о выбранном пресете — сменился он, сменился и счёт.
            ShowCatalog(settings, preset, _providers.Count > 0 ? _providers : null);
            ShowFakes(settings, preset, _availableFakes.Count > 0 ? _availableFakes : null);

            // PresetRow.Chosen сам шлёт PropertyChanged — полная перестройка списков не нужна.
            foreach (var row in _rows)
                row.Chosen = string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase);

            Status.Text = $"Выбран «{name}». Применится при следующем запуске движков.";

            this.Offer($"Выбран пресет «{name}»");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    private static string Ending(int count, string one, string few, string many) =>
        Ru.Plural(count, one, few, many);
}

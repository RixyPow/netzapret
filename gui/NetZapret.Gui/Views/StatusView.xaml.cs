using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;
using NetZapret.Core.Themes;
using NetZapret.Core.Updates;
using NetZapret.Gui.Mods;
using NetZapret.ModApi;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Views;

/// <summary>Строка про один движок.</summary>
/// <param name="Word">Отметка в карточке одним-двумя словами (EngineHealth.Word).</param>
/// <param name="Detail">Строка под ней: причина надзора, когда движок не в порядке.</param>
public sealed record EngineRow(string Name, string Word, string Detail, Brush Color, int? ProcessId = null, string ColorKey = "Faint", int RestartCount = 0);

/// <summary>Предупреждение, которое стоит прочитать до запуска.</summary>
public sealed record WarningRow(string Title, string Body);

/// <summary>
/// Состояние настройки и движков, плюс запуск и остановка.
/// </summary>
/// <remarks>
/// <para>
/// Читает то же, что читает консоль, и теми же библиотеками:
/// <see cref="AppSettings"/>, <see cref="SupervisorState"/>,
/// <see cref="HostsEditor"/>, <see cref="SecuritySoftware"/>. Ни одна строка
/// в <c>src\</c> ради этого не тронута.
/// </para>
/// <para>
/// Запуск и остановка идут отдельным процессом — этой же программой
/// с ключом супервизора. Это не лень:
/// супервизор должен пережить закрытие окна, а значит быть отдельным
/// процессом. Консоль поступает ровно так же, запуская саму себя с ключом
/// <c>start</c>, — и раз путь один, у окна и меню не разойдётся поведение.
/// </para>
/// </remarks>
public partial class StatusView : UserControl, IConfigRefreshable
{
    void IConfigRefreshable.RefreshFromConfig()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!IsLoaded)
                        return;

                    ShowModes(settings);
                    Update();
                });
            }
            catch (Exception)
            {
            }
        });
    }
    /// <summary>Обычный период опроса.</summary>
    private static readonly TimeSpan CalmInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Период опроса во время запуска: подпись фазы и счётчик секунд должны
    /// успевать за движками, иначе окно выглядит замершим ровно тогда, когда
    /// на него и смотрят.
    /// </summary>
    private static readonly TimeSpan StartingInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Сколько показывать запуск, прежде чем показать состояние как есть.
    /// </summary>
    /// <remarks>
    /// С запасом больше суммы таймаутов готовности обоих движков и первых
    /// перезапусков: объявить «не поднялось» раньше этого срока значило бы
    /// соврать про ещё идущую работу.
    /// </remarks>
    private static readonly TimeSpan StartupPatience = TimeSpan.FromSeconds(90);

    private readonly DispatcherTimer _refresh = new() { Interval = CalmInterval };

    private DateTimeOffset? _startingSince;

    private void OnTelegram(object sender, RoutedEventArgs e) => OpenLink(About.Telegram);

    private void OnGitHub(object sender, RoutedEventArgs e) => OpenLink(About.Repository);

    /// <summary>Открытая вики NetZapret на GitHub (с 04.12 вместо README).</summary>
    private void OnWiki(object sender, RoutedEventArgs e) => OpenLink(About.Wiki);

    private Core.Notifications.NotificationHub _notifications = Core.Notifications.NotificationHub.Default;

    private void OnNoticesClick(object sender, RoutedEventArgs e) =>
        (Window.GetWindow(this) as MainWindow)?.OpenInbox();

    internal void BindNotificationsForTest(Core.Notifications.NotificationHub hub)
    {
        _notifications.Changed -= OnNotificationsChanged;
        _notifications = hub;
        if (IsLoaded)
            _notifications.Changed += OnNotificationsChanged;
        ShowNoticesBadge();
    }

    private void OnNotificationsChanged()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            if (IsLoaded)
                ShowNoticesBadge();
        });
    }

    private void ShowNoticesBadge()
    {
        int unread = _notifications.UnreadCount();
        if (unread <= 0)
        {
            NoticesBadge.Visibility = Visibility.Collapsed;
            NoticesButton.ToolTip = "Уведомления разработчика и ответы по отчётам";
            return;
        }

        bool urgent = _notifications.HasUrgentUnread();
        NoticesCount.Text = unread > 9 ? "9+" : unread.ToString(System.Globalization.CultureInfo.InvariantCulture);
        NoticesBadge.SetResourceReference(Border.BackgroundProperty, urgent ? "Danger" : "AccentFill");
        if (urgent)
            NoticesCount.Foreground = Brushes.White;
        else
            NoticesCount.SetResourceReference(TextBlock.ForegroundProperty, "OnAccent");

        NoticesBadge.Visibility = Visibility.Visible;
        NoticesButton.ToolTip = $"Уведомления: непрочитанных {unread}";
    }

    private static void OpenLink(string url) => ShellOpen.Open(url);

    private void OnArtSize(object sender, SizeChangedEventArgs e) => PlaceArt();

    /// <summary>Уже этой карточку с картинкой не показываем: в ней была бы полоска, а не персонаж.</summary>
    private const double ArtTileMin = SideArtLayout.TileMin;

    /// <summary>Затемнение над персонажем: текста на нём нет, читаемость беречь незачем.</summary>
    private const double ArtDim = 0.12;

    /// <summary>
    /// Кладёт картинку темы по странице и показывает её сквозь карточку справа.
    /// </summary>
    /// <remarks>
    /// <para>
    /// С 20.10 картинка — в карточке (владелец: «может для главной всё-таки
    /// место под картинку сделать тайлом?» — «делай»). Уложена она по-прежнему
    /// по всей странице: руками из редактора тем — долями страницы
    /// (<see cref="SideArtLayout.Place"/>), иначе — по высоте страницы
    /// серединой посередине карточки (<see cref="SideArtLayout.Fit"/>). Видна
    /// только в рамке: слой обрезан по ней. Так уложенное в темах до карточки
    /// не съезжает — персонаж стоит там же, где стоял в колонке справа.
    /// </para>
    /// <para>
    /// Под карточками картинки больше нет. До 20.10 там лежал её край под
    /// затемнением темы, сходившим к колонке почти на нет, а края картинки
    /// растворялись в подложку: у «Trident» светлая картина обрывалась
    /// вертикальной чертой посреди карточек (владелец, 30.09). У рамки края
    /// свои, скруглённые, — растворять нечего.
    /// </para>
    /// <para>
    /// Узкое окно (рамка уже 200) — карточки нет вовсе, как прежде не было
    /// колонки: полоска арта в несколько точек читалась ошибкой отрисовки
    /// (снимок 30.09). Нет картинки у темы — нет и пустой рамки.
    /// </para>
    /// </remarks>
    private (double Width, double Height, Rect Tile, object? Source, HomePlacement? Placement, Color Backdrop)? _artApplied;
    private (Color Backdrop, SolidColorBrush Brush)? _artShadeCache;

    private void PlaceArt()
    {
        double width = ArtLayer.ActualWidth, height = ArtLayer.ActualHeight;

        // Места под карточку с картинкой нет — колонка содержимого во всю ширину
        // (12.11, снимок владельца: неразвёрнутое окно, карточки нет, а колонка
        // держит свои 940 — справа пустая полоса в сотню точек). Решает ширина
        // страницы (слой арта — на обе колонки), а не колонок — иначе правка
        // колонок меняла бы и само решение. Та же раскладка, что у миниатюры
        // в редакторе тем (SideArtLayout.Tile).
        if (ArtLayer.Visibility == Visibility.Visible && width > 0)
        {
            bool room = SideArtLayout.Tile(width, height) is not null;
            double max = room ? SideArtLayout.ContentMax : double.PositiveInfinity;

            if (ContentColumn.MaxWidth != max)
            {
                ContentColumn.MaxWidth = max;
                ArtColumn.Width = room ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            }
        }

        // Арт — картинка темы или её живой фон: видео в словаре ресурсов
        // не лежит (BackdropVideo), его рисунок берётся оттуда, а пропорции —
        // у кадра.
        var sideImage = TryFindResource("SideArt") is ImageBrush { ImageSource: { } img } ? img : null;
        var video = sideImage is null ? BackdropVideo.Current : null;

        (Size Size, Func<TileBrush> Make, object Source)? art = sideImage is not null
            ? (new Size(sideImage.Width, sideImage.Height), () => new ImageBrush(sideImage), sideImage)
            : video is not null
                ? (video.Size, () => video.Brush(), video)
                : null;

        var tile = ArtTile.ActualWidth >= ArtTileMin && ArtTile.ActualHeight > 0
            ? new Rect(ArtTile.TranslatePoint(new Point(0, 0), ArtLayer), ArtTile.RenderSize)
            : Rect.Empty;

        if (art is not { } content || width <= 0 || height <= 0 || tile.IsEmpty
            || content.Size.Height <= 0 || content.Size.Width <= 0)
        {
            _artApplied = null;
            Art.Fill = null;
            ArtGround.Fill = null;
            ArtShade.Fill = null;
            ArtTile.Visibility = Visibility.Hidden;
            return;
        }

        var placement = TryFindResource(HomePlacement.Key) as HomePlacement;
        var backdrop = TryFindResource("BackdropColor") is Color c ? c : Colors.Black;
        var stateKey = (width, height, tile, (object?)content.Source, placement, backdrop);

        if (_artApplied is { } prev && prev == stateKey)
            return;

        _artApplied = stateKey;
        ArtTile.Visibility = Visibility.Visible;

        // Обрезка — по внутреннему краю рамки (2 точки): картинка уходит
        // под рамку на точку, и между ними не просвечивает фон.
        var inner = tile;
        inner.Inflate(-1, -1);
        var clip = new RectangleGeometry(inner, 13, 13);
        clip.Freeze();
        ArtLayer.Clip = clip;

        double aspect = content.Size.Width / content.Size.Height;

        // Уложенная руками на миниатюре в редакторе тем (владелец 15.10) —
        // где положили, а под ней градиент; иначе по высоте страницы,
        // серединой посередине карточки.
        var (left, top, w, h) = placement is { } placed
            ? SideArtLayout.Place(width, height, aspect, placed.X, placed.Y, placed.Size)
            : SideArtLayout.Fit(width, height, tile.Left + tile.Width / 2, aspect);

        var fill = content.Make();
        fill.Stretch = Stretch.Fill;
        fill.TileMode = TileMode.None;
        fill.ViewportUnits = BrushMappingMode.Absolute;
        fill.Viewport = new Rect(left, top, w, h);
        // Замораживать можно только статическую ImageBrush: DrawingBrush с VideoDrawing
        // рекурсивно замораживает общий MediaPlayer (CanFreeze == true!), после чего
        // MediaEnded (player.Position = 0) падает с InvalidOperationException (отчёт NZ-976EA2, 09.12).
        if (fill is ImageBrush && fill.CanFreeze)
            fill.Freeze();
        Art.Fill = fill;

        ArtGround.Fill = placement is null ? null : TryFindResource(HomePlacement.GroundKey) as Brush;
        Art.OpacityMask = placement is null ? null : HomePlacement.Feather(new Rect(left, top, w, h));

        if (_artShadeCache is not { } cachedShade || cachedShade.Backdrop != backdrop)
        {
            var shade = new SolidColorBrush(Color.FromArgb((byte)Math.Round(ArtDim * 255), backdrop.R, backdrop.G, backdrop.B));
            shade.Freeze();
            cachedShade = (backdrop, shade);
            _artShadeCache = cachedShade;
        }
        ArtShade.Fill = cachedShade.Brush;
    }

    /// <summary>
    /// Плитки быстрых действий — всегда в ряд; на узком окне без подписи,
    /// с заголовком в две строки. Там же прячется полная строка внизу.
    /// </summary>
    /// <remarks>
    /// С подписью и значком (макет 19.10) плитке нужно около 205 точек: на окне
    /// в 1000 точек в ряд выходило «Проверить бл…» и «Открыть журн…» (снимок
    /// из теста). До 19.10 плитки на узком окне вставали по две, и «Главная»
    /// в не развёрнутом окне владельца (около 1067×712) уходила под прокрутку:
    /// снимок из теста — страница 755 точек при видимых 649. Строка внизу
    /// повторяет состояние, режим и пресет, видные выше, — на узком окне
    /// она не нужнее, чем место под ней. Решается по ширине самой сетки,
    /// а не окна: её сужает и масштаб. Только в подробном виде — в простом
    /// плиток нет, а строка внизу — одна нагрузка.
    /// </remarks>
    private bool _actionsSized;

    private void OnActionsSize(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < NarrowActions;
        if (_actionsSized && narrow == _narrow)
            return;

        _actionsSized = true;
        _narrow = narrow;

        if (ActionCheck.Content is HomeAction check) check.Compact = _narrow;
        if (ActionLog.Content is HomeAction log) log.Compact = _narrow;
        if (ActionDoctor.Content is HomeAction doctor) doctor.Compact = _narrow;
        if (ActionConfig.Content is HomeAction config) config.Compact = _narrow;

        ShowFooterRow();
    }

    /// <summary>Уже этой ширины сетки плитки теряют подпись.</summary>
    private const double NarrowActions = 850;

    /// <summary>Сетка быстрых действий уже <see cref="NarrowActions"/>.</summary>
    private bool _narrow;

    /// <summary>На совсем узкой «Главной» (&lt; 700 пкс) ряд настроек складывается вертикально, а быстрые действия — 2×2.</summary>
    private bool _narrowHomeRows;

    private void ApplyNarrowHomeRows()
    {
        UpdateButtonsCol.Width = _narrowHomeRows ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(UpdateButtons, _narrowHomeRows ? 1 : 0);
        Grid.SetColumn(UpdateButtons, _narrowHomeRows ? 0 : 1);
        Grid.SetColumnSpan(UpdateButtons, _narrowHomeRows ? 2 : 1);
        UpdateButtons.Margin = _narrowHomeRows ? new Thickness(0, 10, 0, -4) : new Thickness(0, 0, 0, -4);

        ApplyCardsLayout();

        ActionsMidGap.Width = new GridLength(_narrowHomeRows ? 0 : 14);
        ActionsCol3.Width = _narrowHomeRows ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ActionsGap3.Width = new GridLength(_narrowHomeRows ? 0 : 8);
        ActionsCol4.Width = _narrowHomeRows ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ActionsGapRow.Height = new GridLength(_narrowHomeRows ? 8 : 0);

        Grid.SetRow(ActionDoctor, _narrowHomeRows ? 2 : 0);
        Grid.SetColumn(ActionDoctor, _narrowHomeRows ? 0 : 4);
        Grid.SetRow(ActionConfig, _narrowHomeRows ? 2 : 0);
        Grid.SetColumn(ActionConfig, _narrowHomeRows ? 2 : 6);

        ShowModeLine();
    }

    private void OnQuickCheck(object sender, RoutedEventArgs e) => Open("check");

    private void OnQuickLog(object sender, RoutedEventArgs e) => LogWindow.Open();

    private void OnQuickDoctor(object sender, RoutedEventArgs e) => Open("doctor");

    private void OnQuickConfig(object sender, RoutedEventArgs e) => OpenConfigFolder();

    private void OnDesyncSettings(object sender, RoutedEventArgs e) => Open("desync");

    /// <summary>Серверы и подписки — вкладка VPN.</summary>
    private void OnServerChange(object sender, RoutedEventArgs e) => Open("vpn");

    private void Open(string section) => (Window.GetWindow(this) as MainWindow)?.Open(section);

    /// <summary>
    /// Папка настроек в проводнике, с выделенным файлом.
    /// </summary>
    /// <remarks>
    /// Папку, а не файл в блокноте: окно работает от администратора, и блокнот,
    /// открытый им, тоже был бы администраторским — правка настроек мимо окна
    /// с полными правами без нужды. Проводник открывается от человека.
    /// </remarks>
    private void OpenConfigFolder() => _ = Task.Run(() =>
    {
        try
        {
            var file = Path.GetFullPath(AppSettings.DefaultPath);

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                ArgumentList = { File.Exists(file) ? "/select," + file : Path.GetDirectoryName(file)! },
                UseShellExecute = false,
            })?.Dispose();
        }
        catch (Exception ex)
        {
            var message = "Проводник не открылся: " + ex.GetBaseException().Message;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (IsLoaded)
                    ShowProblem(message);
            });
        }
    });

    /// <summary>То же окно, что у шестерёнки на вкладке VPN.</summary>
    private void OnTunnelSettings(object sender, RoutedEventArgs e)
    {
        var window = new TunnelSettingsWindow { Owner = Window.GetWindow(this) };

        window.ShowDialog();

        if (window.Changed)
        {
            // И режим: «Игнорировать исключения» живёт в этом окне и меняет
            // пояснение «Гибрида» и «Туннеля», а ShowModes зовётся не по времени.
            ShowModes(AppSettings.Load(AppSettings.DefaultPath));
            Update();
            this.Offer("Настройки туннеля изменены");
        }
    }

    /// <summary>Вид, заданный снаружи (тесты), — мимо настроек.</summary>
    private readonly bool? _forcedView;

    /// <summary>Подробный вид «Главной» (AppSettings.HomeAdvanced).</summary>
    private bool _advanced;

    /// <summary>Раздел в заданном виде, а не в том, что в настройках, — для тестов раскладки.</summary>
    internal StatusView(bool advanced)
        : this()
    {
        _forcedView = advanced;
        _advanced = advanced;
    }

    public StatusView()
    {
        InitializeComponent();

        // Высота карточки состояния простого вида — по высоте окна (StateHeight);
        // на узком окне (< 760) ссылки шапки переносятся на вторую строку, чтобы не сминать «Главная».
        bool? narrowHeader = null;
        SizeChanged += (_, e) =>
        {
            if (e.HeightChanged && !_advanced)
                StateGrid.Height = StateHeight(e.NewSize.Height);

            if (e.WidthChanged || narrowHeader is null)
            {
                bool narrow = e.NewSize.Width > 0 && e.NewSize.Width < 760;
                if (narrowHeader != narrow)
                {
                    narrowHeader = narrow;
                    HeaderLinksCol.Width = narrow ? new GridLength(0) : GridLength.Auto;
                    Grid.SetRow(HeaderLinks, narrow ? 1 : 0);
                    Grid.SetColumn(HeaderLinks, narrow ? 0 : 1);
                    Grid.SetColumnSpan(HeaderLinks, narrow ? 4 : 1);
                    HeaderLinks.Margin = narrow ? new Thickness(0, 10, 0, 0) : new Thickness(0);
                }

                bool stackCards = e.NewSize.Width > 0 && e.NewSize.Width < 700;
                if (_narrowHomeRows != stackCards)
                {
                    _narrowHomeRows = stackCards;
                    ApplyNarrowHomeRows();
                }
            }
        };

        // Опрос по времени, а не подписка на события: супервизор — отдельный
        // процесс и пишет своё состояние в файл. Две секунды достаточно,
        // чтобы нажатие «Запустить» отозвалось раньше, чем человек усомнится.
        _refresh.Tick += (_, _) => Update();

        // Опрос — только пока раздел на экране. В свёрнутом окне он шёл как
        // в открытом: каждые две секунды чтение настроек и состояния, замер
        // процессов движков и два запроса к Clash API — ради строк, которых
        // никто не видит (09.11). Вернулись — читаем сразу, не дожидаясь тика.
        OnScreen.Watch(this, seen =>
        {
            if (!seen)
            {
                _refresh.Stop();
                return;
            }

            // Через очередь окна, а не прямо отсюда: Update ждёт чтение в пуле
            // и возвращается в поток окна по его контексту, а смена видимости
            // приходит и вне операции очереди (Show из кода) — тогда контекста
            // нет, и продолжение ушло бы в пул, к элементам окна из чужого потока.
            Dispatcher.BeginInvoke(new Action(Update));
            _refresh.Start();
        });

        Loaded += (_, _) =>
        {
            // Не по времени, в отличие от прочего: режим и вид меняются только
            // отсюда, а автозапуск спрашивается у планировщика запуском schtasks —
            // раз в две секунды это был бы процесс на ровном месте.
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            ApplyView(_forcedView ?? settings.HomeAdvanced, settings);
            ShowWidth(settings);
            ShowSupport(settings);

            // Проверка обновлений идёт при запуске окна и может закончиться
            // уже после того, как «Главная» показана, — поэтому и подписка.
            // Сначала отписываемся: Loaded приходит повторно при смене темы
            // без Unloaded, и без этого обработчики копились на статических событиях.
            UpdateNotice.Changed -= OnUpdateChanged;
            UpdateRun.StateChanged -= OnUpdateChanged;
            ModRuntime.Current.Changed -= OnModsChanged;
            Themes.Changed -= OnThemeChanged;
            EngineControl.PhaseChanged -= OnEnginePhaseChanged;
            _notifications.Changed -= OnNotificationsChanged;
            NetworkProfilesRuntime.Changed -= OnProfilesChanged;
            UpdateNotice.Changed += OnUpdateChanged;
            UpdateRun.StateChanged += OnUpdateChanged;
            ModRuntime.Current.Changed += OnModsChanged;
            Themes.Changed += OnThemeChanged;
            EngineControl.PhaseChanged += OnEnginePhaseChanged;
            _notifications.Changed += OnNotificationsChanged;
            NetworkProfilesRuntime.Changed += OnProfilesChanged;
            UpdateRestartButton();
            ShowUpdate(settings);
            ShowNoticesBadge();
            ShowModHomeActions();
            PlaceArt();
        };

        Unloaded += (_, _) =>
        {
            UpdateNotice.Changed -= OnUpdateChanged;
            UpdateRun.StateChanged -= OnUpdateChanged;
            ModRuntime.Current.Changed -= OnModsChanged;
            Themes.Changed -= OnThemeChanged;
            EngineControl.PhaseChanged -= OnEnginePhaseChanged;
            _notifications.Changed -= OnNotificationsChanged;
            NetworkProfilesRuntime.Changed -= OnProfilesChanged;

            // Живой видеофон держит Visual/DrawingBrush через общее событие
            // MediaPlayer: отцепляем кисть при уходе со вкладки, чтобы скрытая
            // страница не утекала и не перерисовывалась в фоне.
            _artApplied = null;
            Art.Fill = null;
            Art.OpacityMask = null;
            ArtGround.Fill = null;
            ArtShade.Fill = null;

            CancelNotice(ref _paramsNoticeCts);
            CancelNotice(ref _quickNoticeCts);
            CancelNotice(ref _proxyCopyCts);
        };
    }

    private static void CancelNotice(ref CancellationTokenSource? slot)
    {
        var cts = Interlocked.Exchange(ref slot, null);
        if (cts is null)
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        _artApplied = null;
        ShowWidth(AppSettings.Load(AppSettings.DefaultPath));
        PlaceArt();

        if (_waveState is { } w)
            ShowWave(w.Key, w.Idle, w.Starting);
    }

    private void OnModsChanged() => Dispatcher.InvokeAsync(() =>
    {
        if (IsLoaded)
            ShowModHomeActions();
    });

    private readonly List<(Button Chip, Border IconHost, TextBlock Title, ModIcon Icon, Func<bool> IsActive, string ModId, string Name)> _modToggleChips = [];

    /// <summary>
    /// Отрисовывает компактные чипы быстрых действий активных модов внутри
    /// карточки «Быстрые переключатели» (если у действия задан <see cref="ModHomeAction.IsActive"/>,
    /// чип показывает живой акцентный статус вкл/выкл; значок берётся у действия либо у вкладки мода).
    /// </summary>
    internal void ShowModHomeActions(AppSettings? settings = null)
    {
        var actions = ModRuntime.Current.ActiveHomeActions;
        ModHomeActions.Children.Clear();
        _modToggleChips.Clear();

        if (!_advanced || actions.Count == 0)
        {
            ModHomeActions.Visibility = Visibility.Collapsed;
            UpdateQuickControlsEmptyState();
            return;
        }

        AppSettings? current = settings ?? _lastSettings;
        if (current is null)
        {
            try { current = LoadSettingsCached(AppSettings.DefaultPath); }
            catch (Exception) { }
        }

        var visibleActions = current is null
            ? actions
            : actions.Where(a => !HomeQuickSwitches.IsModActionHidden(current, a.ModId, a.Action.Id)).ToList();

        if (visibleActions.Count == 0)
        {
            ModHomeActions.Visibility = Visibility.Collapsed;
            UpdateQuickControlsEmptyState();
            return;
        }

        ModHomeActions.Visibility = Visibility.Visible;

        foreach (var reg in visibleActions)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var resolvedIcon = QuickSwitchesWindow.ResolveModIcon(reg);
            var iconHost = new Border
            {
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = ModUi.Icon(resolvedIcon, 13.5, reg.Action.IsActive is null ? "Accent" : "Muted"),
            };
            row.Children.Add(iconHost);

            var title = new TextBlock
            {
                Text = reg.Action.Title,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 180,
            };
            row.Children.Add(title);

            string tip = !string.IsNullOrWhiteSpace(reg.Action.Tooltip)
                ? reg.Action.Tooltip
                : !string.IsNullOrWhiteSpace(reg.Action.Note)
                    ? $"{reg.ModName}: {reg.Action.Note}"
                    : reg.ModName;

            var button = new Button
            {
                Content = row,
                Margin = new Thickness(0, 0, 6, 6),
                ToolTip = tip,
            };
            button.SetResourceReference(StyleProperty, "ModChipButton");

            var captured = reg;
            if (captured.Action.IsActive is { } probe)
                _modToggleChips.Add((button, iconHost, title, resolvedIcon, probe, captured.ModId, captured.Action.Title));

            button.Click += (_, _) =>
            {
                ModRuntime.Current.InvokeSafe(captured.ModId, captured.Action.Title, captured.Action.OnClick);
                RefreshModToggleChips();

                // Часть модов (например, AdBlock) переключается асинхронно — обновим чип после завершения.
                if (captured.Action.IsActive is not null)
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(450).ConfigureAwait(false);
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (IsLoaded)
                                RefreshModToggleChips();
                        });
                    });
                }
            };

            ModHomeActions.Children.Add(button);
        }

        RefreshModToggleChips();
        UpdateQuickControlsEmptyState();
    }

    private void RefreshModToggleChips()
    {
        foreach (var (chip, iconHost, title, icon, probe, modId, name) in _modToggleChips)
        {
            bool active = false;
            try
            {
                active = probe();
            }
            catch (Exception ex)
            {
                Journal.Write("моды", $"{modId} ({name}): сбой проверки статуса чипа — {ex.GetBaseException().Message}");
            }

            string targetTag = active ? "Active" : string.Empty;
            if (!string.Equals(chip.Tag as string ?? string.Empty, targetTag, StringComparison.Ordinal))
            {
                chip.Tag = active ? "Active" : null;
                iconHost.Child = ModUi.Icon(icon, 13.5, active ? "Accent" : "Muted");
                title.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
    }

    private void OnUpdateChanged() => Dispatcher.InvokeAsync(() =>
    {
        if (IsLoaded)
            ShowUpdate();
    });

    private void ShowSupport(AppSettings settings) =>
        SupportCard.Visibility = NetZapret.Core.Updates.SupportAsk.Shown(settings)
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>Звезда ставится на странице репозитория — на неё и ведём.</summary>
    private void OnStar(object sender, RoutedEventArgs e) => OpenLink(About.Repository);

    private void OnSupportHide(object sender, RoutedEventArgs e)
    {
        SupportCard.Visibility = Visibility.Collapsed;

        try
        {
            NetZapret.Core.Updates.SupportAsk.Hide(AppSettings.Load(AppSettings.DefaultPath))
                .Save(AppSettings.DefaultPath);
        }
        catch (Exception)
        {
            // Не сохранилось — карточка вернётся при следующем запуске, беды в том нет.
        }
    }

    /// <summary>Карточка «вышла новая версия» — если есть что и о нём не сказали «не сейчас».</summary>
    private void ShowUpdate(AppSettings? settings = null)
    {
        var release = UpdateNotice.Available;

        if (release is null || !UpdateNotice.ShouldOffer(release, settings ?? AppSettings.Load(AppSettings.DefaultPath)))
        {
            UpdateCard.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateTitle.Text = $"Вышла {release.Version}";

        var highlights = UpdateNotice.Highlights(release.Notes);

        UpdateWhat.Text = highlights.Count > 0
            ? string.Join(" · ", highlights) + "."
            : "Установлена " + UpdateCheck.Current + ".";

        UpdateNowButton.IsEnabled = !UpdateRun.Busy;
        UpdateNowButton.Content = UpdateRun.Busy ? "Обновляется…" : "Обновить";
        UpdateCard.Visibility = Visibility.Visible;
    }

    // Установка та же, что в блоке «Обновление» ниже, и на той же странице:
    // прежде кнопка уводила в «Ещё» ради одного вопроса «обновить?».
    private void OnUpdateNow(object sender, RoutedEventArgs e) => Updates.Install();

    // «Что нового» — окно обновления (владелец, 06.10), а не страница выпуска:
    // там примечания всех пропущенных версий, а браузер — одной кнопкой в нём.
    private void OnUpdateNotes(object sender, RoutedEventArgs e)
    {
        if (UpdateNotice.Available is not { } release)
            return;

        (Window.GetWindow(this) as MainWindow)?.ShowUpdateWindow(release);
    }

    /// <summary>Перечитать карточку обновления — после «Пропустить версию» в окне.</summary>
    internal void RefreshUpdate() => ShowUpdate();

    /// <summary>
    /// «Не сейчас»: об этой версии больше не напоминать. Точка у «Ещё»
    /// остаётся — она тихая и уходит, только когда версия поставлена.
    /// </summary>
    private void OnUpdateLater(object sender, RoutedEventArgs e)
    {
        if (UpdateNotice.Available is not { } release)
            return;

        try
        {
            (AppSettings.Load(AppSettings.DefaultPath) with { DismissedUpdate = release.Version })
                .Save(AppSettings.DefaultPath);
        }
        catch (Exception)
        {
            // Не сохранилось — напомним при следующем запуске, беды в том нет.
        }

        UpdateCard.Visibility = Visibility.Collapsed;
    }

    /// <summary>То, что «Главная» читает с диска и у системы на каждом тике.</summary>
    /// <param name="Problem">Настройки не прочитались — почему; тогда прочее пусто.</param>
    /// <param name="SingBoxUp">Есть ли процесс sing-box — для фазы запуска, только пока он идёт.</param>
    /// <param name="Subscriptions">Счёт подписок — для подробного вида; в простом пусто.</param>
    /// <param name="ConfigBuilt">Когда собран конфиг туннеля — для подробного вида.</param>
    private sealed record Seen(
        AppSettings? Settings,
        string? Problem,
        SupervisorState? State,
        bool Running,
        bool SingBoxUp,
        bool Coming = false,
        string PresetNote = "",
        string PresetProblem = "",
        string Subscriptions = "",
        DateTime? ConfigBuilt = null,
        SubscriptionAlert? SubscriptionAlert = null,
        bool TgProxyKeeperRunning = false,
        IReadOnlyList<NetworkProfileSummary>? Profiles = null);

    private static readonly TimeSpan ReadCacheFreshnessGuard = TimeSpan.FromSeconds(2);

    private sealed class FileStampCache<T> where T : class
    {
        private readonly object _sync = new();
        private string? _path;
        private DateTime _writeUtc;
        private long _length;
        private T? _value;

        public T? GetOrLoad(string path, Func<T?> load)
        {
            var full = Path.GetFullPath(path);
            DateTime writeUtc;
            long length;
            bool exists;

            try
            {
                var info = new FileInfo(full);
                exists = info.Exists;
                writeUtc = exists ? info.LastWriteTimeUtc : DateTime.MinValue;
                length = exists ? info.Length : -1;
            }
            catch (Exception)
            {
                return load();
            }

            if (!exists)
            {
                Clear();
                return load();
            }

            // Кэшируем и доверяем кэшу только если файл не менялся дольше 2 с:
            // это исключает чтение устаревшего кэша при повторной записи в ту же секунду той же длины.
            bool stable = DateTime.UtcNow - writeUtc > ReadCacheFreshnessGuard;
            if (stable)
            {
                lock (_sync)
                {
                    if (_value is not null
                        && string.Equals(_path, full, StringComparison.OrdinalIgnoreCase)
                        && _writeUtc == writeUtc
                        && _length == length)
                    {
                        return _value;
                    }
                }
            }

            var loaded = load();

            if (stable && loaded is not null)
            {
                lock (_sync)
                {
                    _path = full;
                    _writeUtc = writeUtc;
                    _length = length;
                    _value = loaded;
                }
            }
            else
            {
                Clear();
            }

            return loaded;
        }

        public void Clear()
        {
            lock (_sync)
            {
                _path = null;
                _value = null;
            }
        }
    }

    private static readonly FileStampCache<AppSettings> SettingsCache = new();
    private static readonly FileStampCache<SupervisorState> StateCache = new();
    private static readonly object SubscriptionsCacheSync = new();
    private static (string SubPath, DateTime SubUtc, long SubLen, string SetPath, DateTime SetUtc, long SetLen, SubscriptionBook Book)? _subscriptionsCache;

    internal static void ClearReadCaches()
    {
        SettingsCache.Clear();
        StateCache.Clear();
        lock (SubscriptionsCacheSync)
            _subscriptionsCache = null;
        lock (SubscriptionAlertSync)
            _subscriptionAlertCache = null;
    }

    internal static AppSettings LoadSettingsCached(string path) =>
        SettingsCache.GetOrLoad(path, () => AppSettings.Load(path))!;

    internal static SupervisorState? LoadStateCached(string path) =>
        StateCache.GetOrLoad(path, () => SupervisorState.Load(path));

    private static SubscriptionBook LoadSubscriptionsCached(string subscriptionsPath, string settingsPath)
    {
        var fullSub = Path.GetFullPath(subscriptionsPath);
        var fullSet = Path.GetFullPath(settingsPath);
        FileInfo subInfo, setInfo;

        try
        {
            subInfo = new FileInfo(fullSub);
            setInfo = new FileInfo(fullSet);
        }
        catch (Exception)
        {
            return SubscriptionBook.Load(subscriptionsPath);
        }

        bool subExists = subInfo.Exists;
        bool setExists = setInfo.Exists;
        var now = DateTime.UtcNow;
        bool stable = (!subExists || now - subInfo.LastWriteTimeUtc > ReadCacheFreshnessGuard)
            && (!setExists || now - setInfo.LastWriteTimeUtc > ReadCacheFreshnessGuard);
        var subUtc = subExists ? subInfo.LastWriteTimeUtc : DateTime.MinValue;
        long subLen = subExists ? subInfo.Length : -1;
        var setUtc = setExists ? setInfo.LastWriteTimeUtc : DateTime.MinValue;
        long setLen = setExists ? setInfo.Length : -1;

        if (stable)
        {
            lock (SubscriptionsCacheSync)
            {
                if (_subscriptionsCache is { } c
                    && string.Equals(c.SubPath, fullSub, StringComparison.OrdinalIgnoreCase)
                    && c.SubUtc == subUtc && c.SubLen == subLen
                    && string.Equals(c.SetPath, fullSet, StringComparison.OrdinalIgnoreCase)
                    && c.SetUtc == setUtc && c.SetLen == setLen)
                {
                    return c.Book;
                }
            }
        }

        var loaded = SubscriptionBook.Load(subscriptionsPath);

        if (stable)
        {
            lock (SubscriptionsCacheSync)
                _subscriptionsCache = (fullSub, subUtc, subLen, fullSet, setUtc, setLen, loaded);
        }
        else
        {
            lock (SubscriptionsCacheSync)
                _subscriptionsCache = null;
        }

        return loaded;
    }

    private static readonly object SubscriptionAlertSync = new();
    private static (string Key, DateTimeOffset AtUtc, SubscriptionAlert? Alert)? _subscriptionAlertCache;

    private static SubscriptionAlert? LoadSubscriptionAlertCached(SubscriptionBook book)
    {
        var working = book.Pool.Select(e => (e.Name, e.Url)).ToList();
        if (working.Count == 0)
            return null;

        var key = string.Join("|", working.Select(w => w.Name + ":" + w.Url.Length));
        var now = DateTimeOffset.UtcNow;

        lock (SubscriptionAlertSync)
        {
            if (_subscriptionAlertCache is { } cached
                && cached.Key == key
                && now - cached.AtUtc < TimeSpan.FromSeconds(30))
            {
                return cached.Alert;
            }
        }

        var alert = SubscriptionAlerts.Evaluate(
            working,
            url => SubscriptionPool.Kept(url)?.Info,
            url => SubscriptionUsage.Samples(url),
            DateTimeOffset.Now);

        lock (SubscriptionAlertSync)
            _subscriptionAlertCache = (key, now, alert);

        return alert;
    }

    private static Seen Read(bool starting, bool advanced)
    {
        AppSettings settings;

        try
        {
            settings = LoadSettingsCached(AppSettings.DefaultPath);
        }
        catch (Exception ex)
        {
            return new Seen(null, $"Настройки не читаются: {ex.Message}", null, false, false);
        }

        var state = LoadStateCached(SupervisorState.DefaultPath);
        bool running = state is not null && state.IsSupervisorAlive();

        var (presetNote, presetProblem) = settings.UseOrchestra
            ? OrchestraNoteOf()
            : PresetNoteOf(settings.PresetName);

        // Ссылки на подписки — пароли, и в окне им не место: показываем лишь
        // счёт и сводное предупреждение из локального запаса. Время файла конфига —
        // когда взяты серверы подписок: конфиг собирается при каждом запуске.
        string subscriptions = string.Empty;
        DateTime? built = null;
        SubscriptionAlert? subAlert = null;
        bool tgKeeper = false;
        IReadOnlyList<NetworkProfileSummary>? profiles = null;

        if (advanced)
        {
            try
            {
                var book = LoadSubscriptionsCached(SubscriptionBook.DefaultPath, AppSettings.DefaultPath);
                subscriptions = book.Describe(settings);
                subAlert = LoadSubscriptionAlertCached(book);
            }
            catch (Exception)
            {
            }

            try
            {
                var config = new FileInfo(Path.Combine("runtime", "singbox.json"));

                if (config.Exists)
                    built = config.LastWriteTime;
            }
            catch (Exception)
            {
            }

            tgKeeper = TgWsProxyKeeper.Running;

            try
            {
                profiles = NetworkProfileStore.ListSummaries(settings);
            }
            catch (Exception)
            {
            }
        }

        return new Seen(settings, null, state, running, starting && !running && IsRunning("sing-box"),
            !running && EngineControl.Coming, presetNote, presetProblem, subscriptions, built, subAlert, tgKeeper, profiles);
    }

    private bool _updating;
    private bool _updateAgain;

    /// <summary>
    /// Перечитывает состояние в пуле и показывает его.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Чтение — не в потоке окна. Сторож подвисаний 01.10 писал на «Главной»
    /// при запуске движков 300–860 мс «занят» при 0–80 мс процессора: поток
    /// окна ждал. В покое замер того же чтения — единицы миллисекунд, но
    /// в нём есть ожидания: занятый файл настроек читается повтором через
    /// 60 мс до пяти раз, процессы перебираются системой, а при запуске
    /// файлы пишут сразу надзор и движки. Какое из ожиданий подвешивало
    /// окно, не выяснено — уведены все.
    /// </para>
    /// <para>
    /// Вызов посреди идущего чтения не теряется и не множит чтения:
    /// отмечается, и чтение повторяется по окончании.
    /// </para>
    /// </remarks>
    private async void Update()
    {
        if (_updating)
        {
            _updateAgain = true;
            return;
        }

        _updating = true;

        try
        {
            do
            {
                _updateAgain = false;

                bool starting = _startingSince is not null;
                bool advanced = _advanced;
                var seen = await Task.Run(() => Read(starting, advanced));

                if (!IsLoaded)
                    return;

                Show(seen);
            }
            while (_updateAgain && IsLoaded);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowProblem("Не удалось обновить состояние: " + ex.GetBaseException().Message);
        }
        finally
        {
            _updating = false;
        }
    }

    private void Show(Seen seen)
    {
        if (seen.Settings is not { } settings)
        {
            ShowProblem(seen.Problem!);
            return;
        }

        Problem.Visibility = Visibility.Collapsed;

        PresetCaption.Text = settings.UseOrchestra ? "Десинк" : "Текущий пресет";
        PresetValue.Text = settings.UseOrchestra ? "Оркестратор" : settings.DescribePreset();
        // Описание пресета — строкой под именем, как до 08.11: в подсказке «i» его
        // не видно, а им пресеты и различают (владелец вернул в тот же день).
        // Беда с пресетом — на том же месте вместо описания.
        // В простом виде описания нет (владелец 11.11), беда — есть.
        string presetLine = seen.PresetProblem.Length > 0 ? seen.PresetProblem : _advanced ? seen.PresetNote : string.Empty;
        PresetNote.Text = presetLine;
        PresetNote.Visibility = presetLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowServer(settings, _exit);
        ShowCards(settings);
        SetRouterDnsWarning(settings);

        var state = seen.State;
        bool running = seen.Running;
        bool tunnel = running && state!.Services.Any(s => s.Name == "sing-box");
        bool tgProxyRunning = seen.TgProxyKeeperRunning
            || (running && state!.Services.Any(s => s.Name == TgWsProxyService.ServiceName && s.Health == ServiceHealth.Healthy));

        _lastSettings = settings;
        _lastTunnelRunning = tunnel;
        _lastTgProxyRunning = tgProxyRunning;
        _lastConfigBuilt = seen.ConfigBuilt;

        if (_advanced)
        {
            ShowDnsValue(settings);
            SubscriptionValue.Text = seen.Subscriptions;
            ShowSubscriptionAlert(seen.SubscriptionAlert);
            ShowQuickControls(settings, state, running, seen.TgProxyKeeperRunning);
            RefreshModToggleChips();
            if (seen.Profiles is { } profiles)
                ShowHomeProfile(profiles);
        }

        // Движки поднимает не эта кнопка — перезапуск из всплывающего
        // сообщения, трей, автозапуск: запуск показывается и тогда.
        if (_startingSince is null && seen.Coming)
        {
            _startingSince = DateTimeOffset.Now;
            _refresh.Interval = StartingInterval;
        }

        ShowState(settings, state, running, seen.SingBoxUp, seen.Coming);

        if (_advanced)
            ShowExtraServices(state, running, seen.TgProxyKeeperRunning);

        ShowModeLine();

        if (_advanced)
            ShowFooter(settings, running, tunnel, seen.ConfigBuilt);

        ShowWarnings(settings);

        _ = ReadExitAsync(settings, tunnel);

        if (running)
        {
            _ = ReadMetersAsync(state, tunnel);
        }
        else
        {
            // Счётчики видны всегда (владелец 19.10) — у остановленных движков прочерками.
            _prevTrafficSample = null;
            _lastTotals = null;
            _lastRates = null;
            _activeConnections = null;
            _liveLatencyMs = null;
            _liveHistoryAt = DateTimeOffset.MinValue;
            ShowServerLatency(null);
            RenderMeters();
            CpuValue.Text = RamValue.Text = "—";
            CpuMeter.ToolTip = RamMeter.ToolTip = "Движки не запущены.";
        }
    }

    private AppSettings? _lastSettings;
    private bool _lastTunnelRunning;
    private bool _lastTgProxyRunning;
    private DateTime? _lastConfigBuilt;

    /// <summary>Выход, который держит движок; <c>null</c> — не знаем или туннеля нет.</summary>
    private string? _exit;

    /// <summary>Последняя известная задержка текущего выхода (мс) без сетевых проб.</summary>
    private int? _liveLatencyMs;
    private DateTimeOffset _liveHistoryAt = DateTimeOffset.MinValue;

    private bool _readingExit;

    /// <summary>
    /// Спрашивает у движка, через какой сервер идёт трафик, — для строки «Сервер»,
    /// а в подробном виде раз в 15 с (или при смене выхода) подтягивает известную задержку
    /// из локального кэша самого <c>sing-box</c> без сетевых замеров.
    /// </summary>
    private async Task ReadExitAsync(AppSettings settings, bool tunnel)
    {
        if (!tunnel)
        {
            _exit = null;
            _liveLatencyMs = null;
            ShowServerLatency(null);
            return;
        }

        if (_readingExit)
            return;

        _readingExit = true;

        try
        {
            bool needLatency = _advanced && (DateTimeOffset.UtcNow - _liveHistoryAt > TimeSpan.FromSeconds(15) || _liveLatencyMs is null);

            var (server, latencyMs, latencyRead) = await Task.Run(async () =>
            {
                var (s, _) = await TunnelStatus.CurrentExitAsync(CancellationToken.None).ConfigureAwait(false);
                int? ms = null;
                bool readLatency = false;

                if (s is not null && (needLatency || s != _exit))
                {
                    readLatency = true;
                    IReadOnlyDictionary<string, (double Ms, DateTimeOffset At)>? history = null;
                    try
                    {
                        using var api = new ClashApi();
                        history = await api.HistoryAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }

                    IReadOnlyDictionary<string, ServerHealth>? cached = null;
                    if (history is null || !history.ContainsKey(s))
                    {
                        try { cached = ServerHealthCache.Load().Entries; }
                        catch (Exception) { }
                    }

                    ms = ServerQuickPick.LatencyOf(s, history, cached);
                }

                return (s, ms, readLatency);
            });

            if (!IsLoaded)
                return;

            if (server is not null && server != _exit)
            {
                _exit = server;
                ShowServer(settings, server);
            }

            if (latencyRead)
            {
                _liveHistoryAt = DateTimeOffset.UtcNow;
                _liveLatencyMs = latencyMs;
                ShowServerLatency(latencyMs);
            }
        }
        finally
        {
            _readingExit = false;
        }
    }

    private void ShowServerLatency(int? latencyMs)
    {
        if (!_advanced || latencyMs is not { } ms)
        {
            ParamsLatency.Visibility = Visibility.Collapsed;
            ParamsLatency.Text = string.Empty;
            return;
        }

        ParamsLatency.Text = $"{ms}\u00A0мс";
        ParamsLatency.SetResourceReference(TextBlock.ForegroundProperty, ServerQuickPick.LatencyColorKey(ms));
        ParamsLatency.Visibility = Visibility.Visible;
    }

    private void ShowSubscriptionAlert(SubscriptionAlert? alert)
    {
        if (!_advanced || alert is null)
        {
            SubscriptionAlertBadge.Visibility = Visibility.Collapsed;
            SubscriptionParamButton.ToolTip = "Открыть раздел «VPN»";
            return;
        }

        var tone = alert.IsDanger ? "Danger" : "Warn";
        SubscriptionAlertText.Text = alert.ShortBadge;
        SubscriptionAlertText.SetResourceReference(TextBlock.ForegroundProperty, tone);
        SubscriptionAlertBadge.SetResourceReference(Border.BorderBrushProperty, tone);
        SubscriptionAlertBadge.ToolTip = alert.Detail;
        SubscriptionAlertBadge.Visibility = Visibility.Visible;
        SubscriptionParamButton.ToolTip = alert.Detail + "\n\nНажмите, чтобы открыть раздел «VPN».";
    }

    private void ShowState(AppSettings settings, SupervisorState? state, bool running, bool singBoxUp, bool coming)
    {
        // Запуск показывается своим чередом: пока он идёт, «остановлено»
        // означает не отказ, а то, что супервизор ещё не дописал состояние.
        if (_startingSince is not null && ShowStarting(settings, state, running, singBoxUp, coming))
            return;

        StartButton.Visibility = running ? Visibility.Hidden : Visibility.Visible;
        StopButton.Visibility = running ? Visibility.Visible : Visibility.Hidden;
        UpdateRestartButton(running);

        if (!running)
        {
            ShowDot("Faint");
            ShowWave("Faint", idle: true);

            StateLine.Text = "Остановлено";

            StateHint.Text = settings.NeedsProxy || settings.NeedsDesync
                ? string.Empty
                : "В этом режиме запускать нечего: VPN выключен, пресет не выбран.";

            StartButton.IsEnabled = settings.NeedsProxy || settings.NeedsDesync;

            // Всё остановлено — так и сказано карточкой состояния; строки
            // движков под режимами нет (с 11.11).
            SetEngines(Planned(settings, "остановлен", "Faint"));
            SetDnsWarning(null);

            return;
        }

        var services = state!.Services;

        // Резолвер, который не отвечает, — не «Работает»: 25.10 у владельца умер
        // Comss DNS, каждое имя ждало 11–12 с, «всё виснет», а «Главная» была зелёной.
        bool dnsDown = services.Any(s => s.DnsDown);
        bool healthy = services.All(s => s.Health == ServiceHealth.Healthy) && !dnsDown;

        SetDnsWarning(services.FirstOrDefault(s => s.DnsNotice is { Length: > 0 }) is { } dns
            ? DnsWarning(dns)
            : SystemDnsWarning(settings, state!));

        // Три состояния, а не два. «Оговорки» бывают разной тяжести: движок,
        // которому не удалась глубокая проверка, ещё несёт трафик, а умерший
        // не несёт ничего. Одним жёлтым это выглядело одинаково, и разницу
        // приходилось искать в списке ниже.
        bool broken = services.Any(s =>
            s.Health is ServiceHealth.Dead or ServiceHealth.Faulted);

        var colour = healthy ? "Accent" : broken ? "Danger" : "Warn";

        ShowDot(colour);
        ShowWave(colour);

        StateLine.Text = healthy
            ? "Работает"
            : broken ? "Движок не работает" : "Работает с оговорками";

        StateHint.Text = healthy
            ? $"Запущено {Ago(state.StartedAt)}."
            : broken
                ? "Один из движков не запущен — обход работает не полностью. Подробности ниже."
                : dnsDown
                    ? "Резолвер движка не отвечает — сайты открываются с задержкой или не открываются. Подробности ниже."
                    : "Часть движков не в порядке — подробности ниже.";

        // Причина упавшего движка — целиком строкой ниже, а не только подсказкой
        // его строки: та в одну строку и обрезается. 22.10 у знакомого владельца
        // «кодом 433» с объяснением, что делать, было видно лишь при наведении.
        if (broken && Failures(services) is { Length: > 0 } failures)
            ShowProblem(failures);

        SetEngines(services.Select(Row).ToList());
    }

    /// <summary>
    /// Показывает ход запуска. Возвращает <c>false</c>, когда показывать
    /// больше нечего и состояние пора рисовать обычным путём.
    /// </summary>
    /// <remarks>
    /// Умерший движок здесь не считается концом: супервизор его перезапустит,
    /// и до тех пор запуск продолжается. Концом считается только «сдался»
    /// либо исчерпанное терпение — иначе окно объявляло бы отказ, пока
    /// внизу ещё идут попытки.
    /// </remarks>
    private bool ShowStarting(AppSettings settings, SupervisorState? state, bool running, bool singBoxUp, bool coming)
    {
        var since = _startingSince!.Value;
        var services = running ? state!.Services : [];

        bool ready = services.Count > 0 && services.All(s => s.Health == ServiceHealth.Healthy);
        bool gaveUp = services.Any(s => s.Health == ServiceHealth.Faulted);

        // Ни состояния, ни живого супервизора, ни запуска в очереди — значит,
        // он ушёл, не подняв движков. Ждать тут все 90 с незачем.
        bool gone = !running && !coming && DateTimeOffset.Now - since > TimeSpan.FromSeconds(3);

        if (ready || gaveUp || gone || DateTimeOffset.Now - since > StartupPatience)
        {
            EndStarting();
            return false;
        }

        StartButton.Visibility = Visibility.Hidden;
        StopButton.Visibility = Visibility.Visible;
        StopButton.IsEnabled = true;
        UpdateRestartButton(running: true);

        ShowDot("Warn");
        ShowWave("Warn", starting: true);

        StateLine.Text = "Запускается…";

        var seconds = (int)(DateTimeOffset.Now - since).TotalSeconds;
        // Неразрывный пробел: в узкой колонке над волной «с» уезжала на свою строку.
        StateHint.Text = $"{DescribePhase(settings, running, singBoxUp, services)} — {seconds}\u00A0с";

        // Пока супервизор не дописал состояние, движки показываются жёлтыми
        // и «запускается». Прежде список опустошался, и они пропадали ровно
        // на те десятки секунд, когда на них и смотрят: раздел отвечал «их
        // нет» на вопрос «поднимаются ли они».
        SetEngines(services.Count > 0
            ? services.Select(Row).ToList()
            : Planned(settings, "запускается", "Warn"));

        return true;
    }

    /// <summary>
    /// Чем занят запуск прямо сейчас.
    /// </summary>
    /// <remarks>
    /// До появления состояния фаза определяется по живым процессам, а не по
    /// файлу: супервизор пишет состояние впервые лишь после того, как поднял
    /// все службы, — то есть ровно после окончания промежутка, который здесь
    /// и показывается. Файл в это время либо отсутствует, либо остался от
    /// прошлого запуска.
    /// </remarks>
    private static string DescribePhase(
        AppSettings settings,
        bool running,
        bool singBoxUp,
        IReadOnlyList<ServiceState> services)
    {
        if (!running)
        {
            if (!singBoxUp)
                return "Собираем конфиг и поднимаем супервизор";

            // Проверка прохода трафика уходит в сеть и занимает основную часть
            // ожидания, поэтому названа отдельно: иначе эти секунды выглядят
            // как необъяснённая пауза.
            return settings.VerifyTraffic
                ? "Туннель поднимается, проверяем проход трафика"
                : "Туннель поднимается";
        }

        var singBox = services.FirstOrDefault(s => s.Name == "sing-box");

        return singBox?.Health switch
        {
            ServiceHealth.Degraded => "Туннель поднят, проверка ещё не прошла",
            ServiceHealth.Dead => "Туннель не поднялся, идёт перезапуск",
            _ => "Движки поднимаются",
        };
    }

    private static bool IsRunning(string processName) => ProcessSnapshot.IsRunning(processName);

    private void BeginStarting()
    {
        _startingSince = DateTimeOffset.Now;
        _refresh.Interval = StartingInterval;

        Update();
    }

    private void EndStarting()
    {
        _startingSince = null;
        _refresh.Interval = CalmInterval;
    }

    // --- Волна туннельного эффекта (владелец 05.11) --------------------------------

    /// <summary>
    /// Состояние волны на карточке: цвет, доля прохода сквозь барьер, мерцание.
    /// </summary>
    /// <remarks>
    /// Цвет — ключ состояния: тот же, что у слова «Работает» и у движков
    /// в строке под режимами. Проход — смысл картинки: работает —
    /// заметная часть волны проходит, с оговорками — меньше, упал — ничего;
    /// стоит — волн нет вовсе, ровная линия у барьера.
    /// </remarks>
    private (string Key, bool Idle, bool Starting)? _waveState;

    private void ShowWave(string colourKey, bool idle = false, bool starting = false)
    {
        _waveState = (colourKey, idle, starting);

        double pass = colourKey switch
        {
            "Accent" => 0.42,
            "Warn" => starting ? 0.3 : 0.22,
            _ => 0,
        };

        Wave.Show(
            StateColour(colourKey),
            StateColour("Muted"),
            pass,
            idle,
            flicker: starting,
            broken: colourKey == "Danger");
    }

    private bool _lastRunning;
    private string? _shownFlagCountry;
    private string? _dotKey;

    private void OnEnginePhaseChanged(EnginePhase phase, string label) => Dispatcher.InvokeAsync(() =>
    {
        if (IsLoaded)
            UpdateRestartButton();
    });

    /// <summary>
    /// Кнопка перезапуска доступна только когда движки работают и никакой
    /// перезапуск (в том числе из виджета неприменённых изменений) не идёт.
    /// </summary>
    internal void UpdateRestartButton(bool? running = null, bool? busy = null)
    {
        if (running is { } r)
            _lastRunning = r;

        bool isRunning = running ?? _lastRunning;
        bool isBusy = busy ?? (EngineControl.IsBusy || _startingSince is not null);
        RestartButton.IsEnabled = isRunning && !isBusy;
    }

    /// <summary>
    /// Цвет состояния по ключу. Жёлтый — насыщенный (WarnFill): текстовый на
    /// светлой теме у тонкой линии выглядит выцветшей серостью, а не предупреждением.
    /// </summary>
    private Color StateColour(string colourKey) =>
        (FindResource(colourKey == "Warn" ? "WarnFill" : colourKey) as SolidColorBrush)?.Color ?? Colors.Gray;

    /// <summary>Прошлый замер трафика: из разницы — скорость в карточке и сила волны.</summary>
    private (long Up, long Down, DateTime AtUtc)? _prevTrafficSample;
    private (long Up, long Down)? _lastTotals;
    private TrafficRate.Reading? _lastRates;
    private int? _activeConnections;
    private bool _metersShowTotalsFirst;

    /// <summary>
    /// Считает живую скорость трафика и силу волны туннеля: 1 КБ/с — тихо, 10 МБ/с — во всю.
    /// </summary>
    private void ShowTraffic((long Up, long Down)? totals)
    {
        _lastTotals = totals;

        if (totals is not { } moved)
        {
            _prevTrafficSample = null;
            _lastRates = null;
            Wave.Traffic = 0.4;
            return;
        }

        var now = DateTime.UtcNow;

        if (_prevTrafficSample is { } before
            && TrafficRate.Compute(before.Up, before.Down, before.AtUtc, moved.Up, moved.Down, now) is { } rates)
        {
            _lastRates = rates;
            double combined = rates.DownBytesPerSec + rates.UpBytesPerSec;
            Wave.Traffic = Math.Clamp((Math.Log10(Math.Max(combined, 1)) - 3) / 4, 0.1, 1);
        }
        else if (_prevTrafficSample is { } reset && (moved.Up < reset.Up || moved.Down < reset.Down))
        {
            _lastRates = null;
        }

        _prevTrafficSample = (moved.Up, moved.Down, now);
    }

    private void OnMetersClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_advanced)
            return;

        _metersShowTotalsFirst = !_metersShowTotalsFirst;
        RenderMeters();
    }

    internal void RenderMeters()
    {
        if (!_advanced)
        {
            Meters.Cursor = null;
            DownMeter.FontWeight = UpMeter.FontWeight = FontWeights.Normal;
            DownMeter.FontSize = UpMeter.FontSize = 14;
            DownSubMeter.Visibility = UpSubMeter.Visibility = Visibility.Collapsed;
            DownValue.Text = _lastTotals is { } d ? SubscriptionUsage.Size(d.Down) : "—";
            UpValue.Text = _lastTotals is { } u ? SubscriptionUsage.Size(u.Up) : "—";
            DownMeter.ToolTip = "Получено через движок туннеля с его запуска. В «Гибриде» — то, что пришло из туннеля; в «Туннеле» — всё, включая «напрямую».";
            UpMeter.ToolTip = "Отдано через движок туннеля с его запуска. В «Гибриде» — то, что ушло в туннель; в «Туннеле» — всё, включая «напрямую».";
            return;
        }

        Meters.Cursor = System.Windows.Input.Cursors.Hand;
        DownMeter.FontWeight = UpMeter.FontWeight = FontWeights.SemiBold;
        DownMeter.FontSize = UpMeter.FontSize = 13.5;
        DownSubMeter.Visibility = UpSubMeter.Visibility = Visibility.Visible;

        string downSpeed = _lastRates is { } r1 ? TrafficRate.Format(r1.DownBytesPerSec) : (_lastTotals is not null ? "0 Б/с" : "—");
        string upSpeed = _lastRates is { } r2 ? TrafficRate.Format(r2.UpBytesPerSec) : (_lastTotals is not null ? "0 Б/с" : "—");
        string downTot = _lastTotals is { } t1 ? SubscriptionUsage.Size(t1.Down) : "—";
        string upTot = _lastTotals is { } t2 ? SubscriptionUsage.Size(t2.Up) : "—";

        if (!_metersShowTotalsFirst)
        {
            DownValue.Text = downSpeed;
            UpValue.Text = upSpeed;
            DownSubValue.Text = downTot;
            UpSubValue.Text = upTot;
        }
        else
        {
            DownValue.Text = downTot;
            UpValue.Text = upTot;
            DownSubValue.Text = downSpeed;
            UpSubValue.Text = upSpeed;
        }

        string tip = $"Текущая скорость: ↓ {downSpeed}  ↑ {upSpeed}\nВсего за сеанс: ↓ {downTot}  ↑ {upTot}\n\nНажмите, чтобы поменять местами скорость и объём.";
        DownMeter.ToolTip = UpMeter.ToolTip = DownSubMeter.ToolTip = UpSubMeter.ToolTip = tip;
    }

    /// <summary>
    /// Карточка «Сервер»: имя выхода крупно, под ним — кто его выбрал, в плитке — флаг.
    /// </summary>
    /// <remarks>
    /// Выход спрашивается у движка (<see cref="ReadExitAsync"/>), а не берётся
    /// из настроек: там «авто», а трафик идёт через один определённый.
    /// Флаг — фоном плитки (FlagImages): Windows флагов не рисует, а картинка
    /// в рамке срезалась (флаги VPN, 08.11).
    /// </remarks>
    private void ShowServer(AppSettings settings, string? live)
    {
        var preferred = NetZapret.Subscriptions.Warp.PreferredExit(settings);
        var shown = live ?? preferred;

        ServerValue.Text = shown is null ? "Автоподбор" : TunnelStatus.NameOf(shown);

        // Кто выбрал — только про работающий выход: до запуска слово
        // говорило бы о том, чего ещё нет.
        var who = live is null
            ? string.Empty
            : TunnelStatus.Standing(live, preferred) switch
            {
                ExitStanding.Auto => "автоподбор",
                ExitStanding.Pinned => "выбран вручную",
                _ => "временная замена выбранному",
            };

        ServerNote.Text = who;
        ServerNote.Visibility = who.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var country = shown is null ? string.Empty : NetZapret.Subscriptions.CountryTag.Split(shown).Country;
        if (country != _shownFlagCountry)
        {
            _shownFlagCountry = country;
            var brush = country.Length == 2 ? FlagImages.BrushFor(country) : null;

            ServerFlag.Background = brush;
            ServerFlag.Visibility = brush is null ? Visibility.Collapsed : Visibility.Visible;
            ServerGlyph.Visibility = brush is null ? Visibility.Visible : Visibility.Collapsed;
            ParamsFlag.Background = brush;
            ParamsFlag.Visibility = ServerFlag.Visibility;
        }

        // Подробный вид — строкой «Сервер» в параметрах подключения, как до 11.11:
        // «Финляндия (авто)» — то, чем идёт трафик, и кто его выбрал.
        ParamsServer.Text = TunnelStatus.ServerLine(settings, live);
    }

    /// <summary>
    /// Пресет — когда режиму нужен десинк, сервер — когда нужен туннель; одна —
    /// во всю ширину.
    /// </summary>
    /// <remarks>
    /// До 11.11 обе стояли всегда: в «Туннеле» пресет ни на что не влияет,
    /// в «Десинке» сервера нет — карточка говорила о том, чего не будет.
    /// Режим не выбран — обе, как прежде: выбирать есть из чего.
    /// </remarks>
    private (bool Advanced, bool NeedsDesync, bool NeedsProxy)? _cardsLayout;

    private void ShowCards(AppSettings settings)
    {
        var key = (_advanced, settings.NeedsDesync, settings.NeedsProxy);
        if (_cardsLayout == key)
            return;
        _cardsLayout = key;

        // Подробный вид — как до 11.11: пресет и параметры подключения при любом режиме.
        if (_advanced)
        {
            PresetCard.Visibility = Visibility.Visible;
            ServerCard.Visibility = Visibility.Collapsed;
            ParamsCard.Visibility = Visibility.Visible;
            ApplyCardsLayout();
            return;
        }

        ParamsCard.Visibility = Visibility.Collapsed;

        bool none = !settings.NeedsDesync && !settings.NeedsProxy;
        bool preset = settings.NeedsDesync || none;
        bool server = settings.NeedsProxy || none;

        PresetCard.Visibility = preset ? Visibility.Visible : Visibility.Collapsed;
        ServerCard.Visibility = server ? Visibility.Visible : Visibility.Collapsed;
        ApplyCardsLayout();
    }

    private void ApplyCardsLayout()
    {
        bool preset = PresetCard.Visibility == Visibility.Visible;
        FrameworkElement rightCard = _advanced ? ParamsCard : ServerCard;
        bool right = rightCard.Visibility == Visibility.Visible;
        bool both = preset && right;
        bool stack = both && _narrowHomeRows;

        CardsGap.Width = new GridLength(both && !stack ? 14 : 0);
        CardsRightCol.Width = both && !stack ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        CardsGapRow.Height = new GridLength(stack ? 8 : 0);

        Grid.SetRow(PresetCard, 0);
        Grid.SetColumn(PresetCard, 0);
        Grid.SetColumnSpan(PresetCard, both && !stack ? 1 : 3);

        Grid.SetRow(rightCard, stack ? 2 : 0);
        Grid.SetColumn(rightCard, both && !stack ? 2 : 0);
        Grid.SetColumnSpan(rightCard, both && !stack ? 1 : 3);
    }

    /// <summary>Нагрузка движков между замерами: доля ядра считается по разнице, поэтому замер один на окно.</summary>
    private static readonly EngineLoad Load = new();

    private bool _readingMeters;

    /// <summary>
    /// Счётчики под кнопкой: трафик движка туннеля с запуска, процессор и память движков.
    /// </summary>
    /// <remarks>
    /// В пуле: замер процессов и запрос к Clash API — ожидания, а поток окна
    /// на «Главной» уже ловили на ожиданиях (сторож подвисаний, 01.10).
    /// </remarks>
    private async Task ReadMetersAsync(SupervisorState? state, bool tunnel)
    {
        if (_readingMeters)
            return;

        _readingMeters = true;

        try
        {
            var (engines, snap) = await Task.Run(async () =>
            {
                var used = Load.Sample(state);
                ClashTrafficSnapshot? moved = null;

                if (tunnel)
                {
                    using var api = new ClashApi();
                    moved = await api.TrafficSnapshotAsync(CancellationToken.None);
                }

                return (used, moved);
            });

            if (!IsLoaded)
                return;

            (long Up, long Down)? totals = snap is { } s ? (s.Up, s.Down) : null;
            _activeConnections = snap?.ActiveConnections;

            ShowTraffic(totals);
            RenderMeters();

            CpuValue.Text = EngineLoad.Cores(engines);
            RamValue.Text = engines.Count > 0 ? SubscriptionUsage.Size(engines.Sum(e => e.Memory)) : "—";

            var explained = EngineLoad.Explain(engines, SubscriptionUsage.Size);
            CpuMeter.ToolTip = explained;
            RamMeter.ToolTip = explained;

            if (_advanced && _lastSettings is { } lastSettings)
                ShowFooter(lastSettings, _lastRunning, tunnel, _lastConfigBuilt);
        }
        catch (Exception)
        {
            // Счётчики — показ, а не работа: не прочиталось — покажем в следующий раз.
        }
        finally
        {
            _readingMeters = false;
        }
    }

    /// <summary>
    /// Перезапуск движков с «Главной»: идёт через общий конвейер
    /// <see cref="EngineControl.RestartAsync"/>, чтобы блокироваться взаимно с
    /// виджетом неприменённых изменений.
    /// </summary>
    private async void OnRestart(object sender, RoutedEventArgs e)
    {
        if (!EngineControl.IsRunning || EngineControl.IsBusy)
            return;

        if (!VanguardGuard.ConfirmRestart())
            return;

        UpdateRestartButton(running: true, busy: true);
        BeginStarting();

        try
        {
            var outcome = await EngineControl.RestartAsync("кнопка «Перезапустить» на «Главной»", CancellationToken.None);

            if (!IsLoaded)
                return;

            if (!outcome.Ok)
            {
                EndStarting();
                ShowProblem(outcome.Message);
                Update();
            }
        }
        catch (Exception ex)
        {
            if (!IsLoaded)
                return;

            EndStarting();
            ShowProblem("Перезапустить не вышло: " + ex.GetBaseException().Message);
            Update();
        }
        finally
        {
            if (IsLoaded)
                UpdateRestartButton();
        }
    }

    /// <summary>
    /// Сервисное меню у кнопки «…»: в простом виде — журнал, папка настроек и оба
    /// выхода; в подробном — инженерные действия (сброс зависших соединений туннеля,
    /// сброс кэша DNS, отчёт, проверка обновлений) и пункты выхода.
    /// </summary>
    internal ContextMenu BuildEngineMenu()
    {
        var menu = new ContextMenu
        {
            PlacementTarget = EngineMenuButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            VerticalOffset = 4,
        };

        if (!_advanced)
        {
            var log = new MenuItem { Header = "Открыть журнал" };
            log.Click += (_, _) => LogWindow.Open();
            menu.Items.Add(log);

            var config = new MenuItem { Header = "Открыть папку настроек", ToolTip = "Папка config в проводнике, файл настроек выделен" };
            config.Click += (_, _) => OpenConfigFolder();
            menu.Items.Add(config);

            menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });
        }
        else
        {
            var resetConns = new MenuItem
            {
                Header = "Сбросить соединения туннеля",
                IsEnabled = _lastTunnelRunning,
                ToolTip = "Закрывает текущие соединения sing-box без перезапуска движков (помогает после сна или смены сети)",
            };
            resetConns.Click += (_, _) => OnResetTunnelConnections();
            menu.Items.Add(resetConns);

            var flushDns = new MenuItem
            {
                Header = "Сбросить кэш DNS Windows",
                ToolTip = "Выполняет ipconfig /flushdns в фоне, не прерывая работу движков",
            };
            flushDns.Click += (_, _) => OnFlushDnsCache();
            menu.Items.Add(flushDns);

            var report = new MenuItem
            {
                Header = "Собрать отчёт для разбора",
                ToolTip = "Архив журналов и настроек без ссылок подписок и ключей",
            };
            report.Click += OnReport;
            menu.Items.Add(report);

            var update = new MenuItem
            {
                Header = "Проверить обновления",
                ToolTip = "Спросить GitHub о новой версии и открыть окно обновления",
            };
            update.Click += OnHomeUpdate;
            menu.Items.Add(update);

            menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });
        }

        // Те же два выхода, что в трее (TrayMenu): «убрать окно» и «выключить
        // обход» — разные желания, и ошибка в любую сторону дорогая.
        var keep = new MenuItem { Header = "Выйти, движки остаются работать" };
        keep.Click += (_, _) => TrayIcon.Exit(stopEngines: false);
        menu.Items.Add(keep);

        var stop = new MenuItem { Header = "Выйти и остановить движки" };
        stop.SetResourceReference(ForegroundProperty, "Danger");
        stop.Click += (_, _) => TrayIcon.Exit(stopEngines: true);
        menu.Items.Add(stop);

        return menu;
    }

    private async void OnResetTunnelConnections()
    {
        try
        {
            bool ok = await Task.Run(async () =>
            {
                using var api = new ClashApi();
                return await api.CloseAllConnectionsAsync(CancellationToken.None).ConfigureAwait(false);
            });

            if (!IsLoaded)
                return;

            if (ok)
                ShowQuickNotice("Соединения туннеля сброшены.");
            else
                ShowProblem("Не удалось сбросить соединения — Clash API туннеля не ответил.");
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowProblem("Не удалось сбросить соединения: " + ex.GetBaseException().Message);
        }
    }

    private async void OnFlushDnsCache()
    {
        try
        {
            bool ok = await HostsEditor.FlushDnsAsync();
            if (!IsLoaded)
                return;

            if (ok)
                ShowQuickNotice("Кэш DNS Windows сброшен.");
            else
                ShowProblem("Не удалось сбросить кэш DNS Windows.");
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowProblem("Ошибка сброса кэша DNS: " + ex.GetBaseException().Message);
        }
    }

    private void OnEngineMenu(object sender, RoutedEventArgs e)
    {
        BuildEngineMenu().IsOpen = true;
    }

    /// <summary>
    /// Нижняя строка в подробном виде: недублирующая телеметрия (живые соединения
    /// туннеля и активные защиты) и компактное время сборки конфига.
    /// </summary>
    private void ShowFooter(AppSettings settings, bool running, bool tunnel, DateTime? configBuilt)
    {
        FooterState.Text = HomeFooterSummary.Build(running, tunnel, _activeConnections, settings, _lastTgProxyRunning);
        FooterState.ToolTip = FooterState.Text;

        FooterConfig.Text = configBuilt is { } at
            ? $"Конфиг {at:HH:mm}"
            : string.Empty;
        FooterConfig.ToolTip = configBuilt is { } full
            ? $"Конфиг туннеля собран {full:dd.MM.yyyy} в {full:HH:mm}"
            : null;
    }

    /// <summary>Красит точку в полной строке внизу — тем же ключом, что волну (ShowWave).</summary>
    private void ShowDot(string colourKey)
    {
        if (_dotKey == colourKey)
            return;

        _dotKey = colourKey;
        FooterDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, colourKey);
    }

    /// <summary>
    /// Строка внизу: в простом виде — нагрузка, обновление и отчёт; в подробном —
    /// живая телеметрия, нагрузка, конфиг и компактные кнопки (на узком окне &lt; 850 скрыта).
    /// </summary>
    private void ShowFooterRow()
    {
        FooterStatePanel.Visibility = _advanced ? Visibility.Visible : Visibility.Collapsed;
        FooterConfig.Visibility = _advanced ? Visibility.Visible : Visibility.Collapsed;
        Footer.Visibility = _advanced && _narrow ? Visibility.Collapsed : Visibility.Visible;

        // Простой вид (макет, 11.11): нагрузка слева, отчёт и обновление справа.
        Grid.SetColumn(FooterMeters, _advanced ? 1 : 0);
        ReportButton.Visibility = _advanced ? Visibility.Collapsed : Visibility.Visible;
        HomeUpdateButton.Visibility = ReportButton.Visibility;

        AdvUpdateButton.Visibility = _advanced ? Visibility.Visible : Visibility.Collapsed;
        AdvReportButton.Visibility = AdvUpdateButton.Visibility;

        if (string.IsNullOrWhiteSpace(ReportNote.Text))
            ReportNote.Visibility = Visibility.Collapsed;
    }

    /// <summary>«23 дня, 4 часа», «4 ч 12 мин», «7 мин».</summary>
    internal static string Span(TimeSpan span)
    {
        if (span.TotalDays >= 1)
        {
            int days = (int)span.TotalDays;
            return $"{days} {Plural(days, "день", "дня", "дней")}, {span.Hours} {Plural(span.Hours, "час", "часа", "часов")}";
        }

        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours} ч {span.Minutes} мин"
            : $"{Math.Max(0, span.Minutes)} мин";
    }

    private static string Plural(int count, string one, string few, string many) =>
        Ru.Plural(count, one, few, many);

    /// <summary>Описание пресета, уже прочитанное: файл со временем записи и первая фраза.</summary>
    private sealed record PresetNoteRead(string Key, string Note);

    private static PresetNoteRead? _presetNote;

    /// <summary>
    /// Первая фраза описания пресета — из его же файла, и беда с ним, если есть;
    /// зовётся в пуле (<see cref="Read"/>).
    /// </summary>
    /// <remarks>
    /// Разбор файла — сотни строк, а меняется выбор раз в неделю: файл читается
    /// один раз, пока не изменится. До 05.11 он читался в потоке окна при каждом
    /// заходе на «Главную»: память о показанном жила в разделе, а раздел
    /// создаётся заново на каждый заход. Симуляция 05.11 застала поток окна
    /// в <c>PresetReader.Read</c> посреди подвисания.
    /// </remarks>
    private static (string Note, string Problem) PresetNoteOf(string? preset)
    {
        if (preset is null)
            return (string.Empty, "Десинк без пресета не поднимается.");

        try
        {
            if (NetZapret.Zapret.ZapretPaths.FindPreset(preset) is not { } file)
                return (string.Empty, "Файла пресета нет в папке presets.");

            var key = $"{file}|{File.GetLastWriteTimeUtc(file).Ticks}";

            if (_presetNote is { } known && known.Key == key)
                return (known.Note, string.Empty);

            // Нет описания — нет и подсказки: «описания нет» человеку ничего не даёт.
            var description = new NetZapret.Zapret.PresetReader().Read([file]).FirstOrDefault()?.Description;
            var note = FirstSentence(description) ?? string.Empty;

            _presetNote = new PresetNoteRead(key, note);
            return (note, string.Empty);
        }
        catch (Exception)
        {
            return (string.Empty, string.Empty);
        }
    }

    /// <summary>
    /// До первой точки, двоеточия или тире с пробелом после — дальше в описаниях
    /// пресетов начинаются подробности.
    /// </summary>
    /// <remarks>
    /// С пробелом, а не любая точка: в описаниях стоят версии и имена
    /// («v1.0.3», «www.facebook.com»), и по голой точке фраза рвалась бы на них.
    /// </remarks>
    internal static string? FirstSentence(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        text = text.Trim();

        var end = System.Text.RegularExpressions.Regex.Match(text, @"[.:](\s|$)|\s—\s");

        return end.Success && end.Index > 0 ? text[..end.Index].TrimEnd() + "." : text;
    }

    private static (long Ticks, string Note) _orchestraNoteCache;

    private static (string Note, string Problem) OrchestraNoteOf()
    {
        long now = Environment.TickCount64;
        var cached = _orchestraNoteCache;
        if (cached.Ticks != 0 && now - cached.Ticks < 4000)
            return (cached.Note, string.Empty);

        try
        {
            var summary = NetZapret.Zapret.Orchestra.OrchestraStore.ReadSummary();
            var note = summary.TotalHosts > 0
                ? $"Автоподбор · закреплено {summary.LockedHosts} из {summary.TotalHosts}"
                : "Автоподбор стратегий по сайтам";
            _orchestraNoteCache = (now, note);
            return (note, string.Empty);
        }
        catch (Exception)
        {
            return ("Автоподбор стратегий по сайтам", string.Empty);
        }
    }

    /// <summary>
    /// Выпадающий список пресетов у «Изменить».
    /// </summary>
    /// <remarks>
    /// Список тот же и в том же порядке, что в «Десинке» (PresetNewness), и запись
    /// та же — PresetName. Последним пунктом — сам раздел: там видно, чем
    /// пресеты отличаются, а здесь только имена.
    /// </remarks>
    private async void OnPresetMenu(object sender, RoutedEventArgs e)
    {
        PresetMenu.IsEnabled = false;
        string? chosen;
        bool useOrchestra;
        bool orchestraSupported;
        IReadOnlyList<string> names;

        try
        {
            (chosen, useOrchestra, orchestraSupported, names) = await Task.Run(() =>
            {
                var currentSettings = AppSettings.Load(AppSettings.DefaultPath);
                var presets = NetZapret.Zapret.PresetNewness.Order(
                    new NetZapret.Zapret.PresetReader().Read(NetZapret.Zapret.ZapretPaths.PresetFiles),
                    preset => Path.GetFileNameWithoutExtension(preset.FilePath),
                    preset => preset.BuiltinVersion);
                IReadOnlyList<string> ordered = presets
                    .Select(preset => Path.GetFileNameWithoutExtension(preset.FilePath))
                    .ToList();
                return (currentSettings.PresetName, currentSettings.UseOrchestra, currentSettings.OrchestraSupported, ordered);
            });
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowProblem("Пресеты не читаются: " + ex.GetBaseException().Message);
            return;
        }
        finally
        {
            PresetMenu.IsEnabled = true;
        }

        if (!IsLoaded)
            return;

        var menu = new ContextMenu { PlacementTarget = PresetMenu, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var iconFont = (FontFamily)FindResource("IconFont");
        var accent = (Brush)FindResource("Accent");

        if (orchestraSupported)
        {
            var orchItem = new MenuItem { Header = "Оркестратор (автоподбор)" };
            if (useOrchestra)
                orchItem.Icon = new TextBlock { Text = "\uE73E", FontFamily = iconFont, Foreground = accent };
            orchItem.Click += (_, _) => ChooseOrchestra();
            menu.Items.Add(orchItem);
            menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });
        }

        foreach (var name in names)
        {
            var item = new MenuItem { Header = name, Tag = name };

            if (!useOrchestra && string.Equals(name, chosen, StringComparison.OrdinalIgnoreCase))
                item.Icon = new TextBlock { Text = "\uE73E", FontFamily = iconFont, Foreground = accent };

            item.Click += (_, _) => ChoosePreset(name);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });

        var all = new MenuItem { Header = "Настроить — раздел «Десинк»" };
        all.Click += (_, _) => Open("desync");
        menu.Items.Add(all);

        menu.IsOpen = true;
    }

    private bool _serverMenuBusy;
    private CancellationTokenSource? _paramsNoticeCts;
    private CancellationTokenSource? _quickNoticeCts;
    private CancellationTokenSource? _proxyCopyCts;

    private void OnDnsParamClick(object sender, RoutedEventArgs e) => Open("dns");

    private void OnSubscriptionParamClick(object sender, RoutedEventArgs e) => Open("vpn");

    /// <summary>
    /// Выпадающее меню мгновенной смены выхода на строке «Сервер» в подробном виде:
    /// при работающем туннеле переключает селектор <c>auto</c> через Clash API без перезапуска,
    /// при остановленных движках — сохраняет выбор в <see cref="AppSettings.PreferredServer"/>.
    /// </summary>
    private async void OnServerMenu(object sender, RoutedEventArgs e)
    {
        if (_serverMenuBusy)
            return;

        _serverMenuBusy = true;
        ServerParamButton.IsEnabled = false;

        bool liveTunnel = _lastTunnelRunning;
        string? currentExit = _exit;
        AppSettings settings;
        bool supportsAuto = false;
        IReadOnlyList<QuickServerOption> options;

        try
        {
            (settings, supportsAuto, options) = await Task.Run(async () =>
            {
                var loaded = AppSettings.Load(AppSettings.DefaultPath);
                var recent = ExitHistory.Recent(10);
                IReadOnlyDictionary<string, ServerHealth>? cached = null;
                try { cached = ServerHealthCache.Load().Entries; }
                catch (Exception) { }

                if (liveTunnel)
                {
                    IReadOnlyList<string>? members = null;
                    IReadOnlyDictionary<string, (double Ms, DateTimeOffset At)>? history = null;
                    try
                    {
                        using var api = new ClashApi();
                        members = await api.MembersAsync("auto", CancellationToken.None).ConfigureAwait(false);
                        history = await api.HistoryAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }

                    if (members is { Count: > 0 })
                    {
                        var built = ServerQuickPick.Build(members, history, recent, cached, currentExit, maxItems: 14);
                        return (loaded, ServerQuickPick.SupportsAutoLatency(members), built);
                    }
                }

                // Движки остановлены или селектор не ответил: показываем недавние и живые из кэша.
                var fallbackTags = recent.Select(r => r.Tag)
                    .Concat(cached?.Values.Where(h => h.Success).OrderBy(h => h.LatencyMs ?? double.MaxValue).Select(h => h.Tag) ?? [])
                    .ToList();
                var offlineBuilt = ServerQuickPick.Build(fallbackTags, null, recent, cached, Warp.PreferredExit(loaded), maxItems: 12);
                return (loaded, true, offlineBuilt);
            });
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowProblem("Серверы не читаются: " + ex.GetBaseException().Message);
            return;
        }
        finally
        {
            _serverMenuBusy = false;
            if (IsLoaded)
                ServerParamButton.IsEnabled = true;
        }

        if (!IsLoaded)
            return;

        var menu = new ContextMenu
        {
            PlacementTarget = ServerParamButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            VerticalOffset = 4,
        };
        var iconFont = (FontFamily)FindResource("IconFont");
        var accent = (Brush)FindResource("Accent");

        var caption = new MenuItem
        {
            Header = liveTunnel
                ? "Мгновенная смена выхода (без перезапуска)"
                : "Движки остановлены — выбор сохранится в настройки",
            IsEnabled = false,
            FontSize = 11.5,
        };
        menu.Items.Add(caption);

        if (supportsAuto)
        {
            bool isAuto = string.IsNullOrWhiteSpace(Warp.PreferredExit(settings));
            var autoItem = new MenuItem
            {
                Header = "Автоподбор (быстрейший)",
                ToolTip = liveTunnel
                    ? "Вернуть селектор на автоподбор по задержке без перезапуска движков"
                    : "Снять закрепление сервера и использовать автоподбор",
            };
            if (!liveTunnel && isAuto)
                autoItem.Icon = new TextBlock { Text = "\uE73E", FontFamily = iconFont, Foreground = accent };

            autoItem.Click += (_, _) =>
            {
                if (liveTunnel)
                    _ = SwitchExitLiveAsync(ServerQuickPick.AutoLatencyTag, "Автоподбор");
                else
                    SavePreferredServer(null, "Автоподбор");
            };
            menu.Items.Add(autoItem);
        }

        if (options.Count > 0)
        {
            menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });

            foreach (var opt in options)
            {
                var headerGrid = new Grid { MinWidth = 220 };
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var flagBrush = opt.CountryCode.Length == 2 ? FlagImages.BrushFor(opt.CountryCode) : null;
                if (flagBrush is not null)
                {
                    var flag = new Border
                    {
                        Width = 18,
                        Height = 12,
                        CornerRadius = new CornerRadius(2),
                        Margin = new Thickness(0, 0, 8, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Background = flagBrush,
                    };
                    Grid.SetColumn(flag, 0);
                    headerGrid.Children.Add(flag);
                }

                var nameText = new TextBlock
                {
                    Text = opt.DisplayName,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 220,
                };
                Grid.SetColumn(nameText, 1);
                headerGrid.Children.Add(nameText);

                if (opt.LatencyMs is { } ms)
                {
                    var msText = new TextBlock
                    {
                        Text = $"{ms}\u00A0мс",
                        FontSize = 11.5,
                        Margin = new Thickness(12, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    msText.SetResourceReference(TextBlock.ForegroundProperty, ServerQuickPick.LatencyColorKey(ms));
                    Grid.SetColumn(msText, 2);
                    headerGrid.Children.Add(msText);
                }

                var item = new MenuItem { Header = headerGrid, Tag = opt.Tag };
                if (opt.IsCurrent)
                    item.Icon = new TextBlock { Text = "\uE73E", FontFamily = iconFont, Foreground = accent };

                var captured = opt;
                item.Click += (_, _) =>
                {
                    if (liveTunnel)
                        _ = SwitchExitLiveAsync(captured.Tag, captured.DisplayName);
                    else
                        SavePreferredServer(captured.Tag, captured.DisplayName);
                };
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });

        var openVpn = new MenuItem { Header = "Все серверы и подписки — вкладка «VPN»" };
        openVpn.Click += (_, _) => Open("vpn");
        menu.Items.Add(openVpn);

        menu.IsOpen = true;
    }

    private async Task SwitchExitLiveAsync(string targetTag, string displayName)
    {
        try
        {
            var (ok, resolvedExit) = await Task.Run(async () =>
            {
                using var api = new ClashApi();
                bool switched = await api.SelectWithProxyMirrorAsync(targetTag, CancellationToken.None).ConfigureAwait(false);
                if (!switched)
                    return (false, (string?)null);

                var (current, _) = await TunnelStatus.CurrentExitAsync(CancellationToken.None).ConfigureAwait(false);
                return (true, current ?? (targetTag == ServerQuickPick.AutoLatencyTag ? null : targetTag));
            });

            if (!IsLoaded)
                return;

            if (!ok)
            {
                ShowProblem($"Не удалось переключить выход на «{displayName}» — движок не принял команду.");
                return;
            }

            if (resolvedExit is not null)
            {
                _exit = resolvedExit;
                if (_lastSettings is { } s)
                    ShowServer(s, resolvedExit);
            }

            _liveHistoryAt = DateTimeOffset.MinValue;
            ShowParamsNotice(targetTag == ServerQuickPick.AutoLatencyTag
                ? "Автоподбор включён"
                : $"Выход: {displayName}");
            Update();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowProblem("Ошибка переключения сервера: " + ex.GetBaseException().Message);
        }
    }

    private void SavePreferredServer(string? tag, string displayName)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            if (string.Equals(settings.PreferredServer, tag, StringComparison.Ordinal))
                return;

            var next = settings with { PreferredServer = tag };
            next.Save(AppSettings.DefaultPath);
            ShowServer(next, _exit);
            ShowParamsNotice(tag is null ? "Автоподбор сохранён" : $"Выбран: {displayName}");
            Update();
        }
        catch (Exception ex)
        {
            ShowProblem("Не удалось сохранить выбор сервера: " + ex.GetBaseException().Message);
        }
    }

    private void ShowParamsNotice(string text) => ShowTransientNotice(ParamsNotice, ref _paramsNoticeCts, () => _paramsNoticeCts, text);

    private void ShowQuickNotice(string text) => ShowTransientNotice(QuickControlsNotice, ref _quickNoticeCts, () => _quickNoticeCts, text);

    private void ShowTransientNotice(TextBlock target, ref CancellationTokenSource? slot, Func<CancellationTokenSource?> readSlot, string text)
    {
        var cts = new CancellationTokenSource();
        CancelNotice(ref slot);
        slot = cts;

        target.Text = text;
        target.Visibility = Visibility.Visible;
        _ = HideNoticeLaterAsync(target, cts, readSlot);
    }

    private async Task HideNoticeLaterAsync(TextBlock target, CancellationTokenSource cts, Func<CancellationTokenSource?> readSlot)
    {
        try
        {
            await Task.Delay(3000, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (IsLoaded && ReferenceEquals(readSlot(), cts))
        {
            target.Text = string.Empty;
            target.Visibility = Visibility.Collapsed;
        }
    }

    private void ChooseOrchestra()
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            if (settings.DesyncEngine == DesyncEngineMode.Orchestra)
                return;

            (settings with { DesyncEngine = DesyncEngineMode.Orchestra }).Save(AppSettings.DefaultPath);
            _orchestraNoteCache = default;
            Update();
            this.Offer("Включён оркестратор десинка");
        }
        catch (Exception ex)
        {
            ShowProblem("Не удалось записать выбор: " + ex.GetBaseException().Message);
        }
    }

    private void ChoosePreset(string name)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);

            if (settings.DesyncEngine == DesyncEngineMode.Preset
                && string.Equals(settings.PresetName, name, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            (settings with { DesyncEngine = DesyncEngineMode.Preset, PresetName = name }).Save(AppSettings.DefaultPath);

            Update();
            this.Offer($"Выбран пресет «{name}»");
        }
        catch (Exception ex)
        {
            ShowProblem("Не удалось записать выбор: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// Движки, которые поднимутся при нынешней настройке.
    /// </summary>
    /// <remarks>
    /// Список тот же, что собирает супервизор: туннель — когда режим ведёт
    /// хоть что-то через VPN, десинк — когда выбран пресет. В режиме, где
    /// не запускается ничего, список пуст, и это верно: запускать нечего.
    /// </remarks>
    private IReadOnlyList<EngineRow> Planned(AppSettings settings, string detail, string colourKey)
    {
        var rows = new List<EngineRow>();
        var colour = (Brush)FindResource(colourKey);

        if (settings.NeedsProxy)
            rows.Add(new EngineRow("sing-box", detail, string.Empty, colour, ColorKey: colourKey));

        if (settings.NeedsDesync)
            rows.Add(new EngineRow("winws2", detail, string.Empty, colour, ColorKey: colourKey));

        return rows;
    }

    private EngineRow Row(ServiceState service)
    {
        // Слова те же, что в консоли. Degraded — это «процесс жив, а проверка
        // не проходит»: самый коварный случай, и называть его «работает»
        // нельзя, иначе окно будет уверять в исправности молчащей трубы.
        // Слова — общие с треем и nz status (EngineHealth.Status): причина
        // надзора и время начала, а не «запущен, но не отвечает» (26.09).
        var key = service.Health switch
        {
            ServiceHealth.Healthy => "Accent",
            ServiceHealth.Degraded => "Warn",
            ServiceHealth.Dead or ServiceHealth.Faulted => "Danger",
            _ => "Faint",
        };

        // Причина — только у того, что не работает: у работающего Status
        // говорит «работает, процесс N», а номер и так стоит строкой ниже.
        // У работающего — только примечание надзора («временная замена…»).
        var detail = service.Health == ServiceHealth.Healthy
            ? service.Remark ?? string.Empty
            : EngineHealth.Status(service);

        return new EngineRow(service.Name, EngineHealth.Word(service.Health), detail, (Brush)FindResource(key), service.ProcessId, key, service.RestartCount);
    }

    /// <summary>
    /// То, что стоит знать до запуска.
    /// </summary>
    /// <remarks>
    /// Измерено на живых машинах и приходит молча: защитник со своим сетевым
    /// фильтром обесценивает десинк, ничего об этом не сообщая. Что Kaspersky
    /// вернул hosts к своему умолчанию, с 24.10 говорит только «Диагностика»
    /// (а ещё «Файл hosts» и проверка блокировок), не «Главная» — владелец:
    /// «предупреждение … прям на главной, а должно быть в диагностике».
    /// </remarks>
    private IReadOnlyList<EngineRow>? _engines;
    private IReadOnlyList<WarningRow>? _warnings;
    private DateTimeOffset _warningsAt = DateTimeOffset.MinValue;
    private bool _warningsBusy;

    /// <summary>Сколько держать проверку антивирусов, прежде чем повторить.</summary>
    private static readonly TimeSpan WarningsInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Карточки движков — только если что-то в них изменилось.
    /// </summary>
    /// <remarks>
    /// Прежде список собирался заново каждые две секунды: новый ItemsSource —
    /// это новые элементы со всеми шаблонами, и окно дёргалось раз в два
    /// тика даже на RTX 4060 (владелец, 24.09: «интерфейс подвисать может»).
    /// Строки — записи, и сравниваются по значению: одинаковые не трогаем.
    /// </remarks>
    private void SetEngines(IReadOnlyList<EngineRow> rows)
    {
        if (_engines is not null && _engines.SequenceEqual(rows))
            return;

        _engines = rows;
        ShowEngines(rows);
    }

    private void ShowEngines(IReadOnlyList<EngineRow> rows)
    {
        // Движки — в карточке «Режим» (04.10), оба при любом режиме (владелец:
        // «пусть эти движки будут и в десинке, и в туннеле»): не нужный режиму
        // скажет «выключен», как в трее, а высота карточки от режима не зависит.
        ShowEngine(rows.FirstOrDefault(r => r.Name == "winws2"), DesyncDot, DesyncState, DesyncPid, _desyncIdle);
        ShowEngine(rows.FirstOrDefault(r => r.Name == "sing-box"), TunnelDot, TunnelState, TunnelPid);
        ShowModeLine();
    }

    /// <summary>
    /// Строка под режимами: оба движка всегда, оговорка о режиме — когда есть.
    /// </summary>
    /// <remarks>
    /// 11.11 в простом виде движки показывались, только когда один не в порядке;
    /// 12.11 владелец попросил их постоянными — двумя плашками во всю строку.
    /// Оговорка — режим не выбран или «без исключений».
    /// </remarks>
    private (bool Advanced, bool Said, bool HasExtra, bool Narrow)? _modeLineState;
    private IReadOnlyList<ExtraServiceChip> _extraServices = [];

    private void ShowModeLine()
    {
        bool said = ModeText.Text.Length > 0;
        bool hasExtra = _advanced && !said && _extraServices.Count > 0;
        var key = (_advanced, said, hasExtra, _narrowHomeRows);
        if (_modeLineState == key)
            return;
        _modeLineState = key;

        ModeText.Visibility = said ? Visibility.Visible : Visibility.Collapsed;
        ExtraServicesPanel.Visibility = hasExtra ? Visibility.Visible : Visibility.Collapsed;
        DesyncChip.Visibility = TunnelChip.Visibility = Visibility.Visible;
        ModeLine.Visibility = Visibility.Visible;

        // В подробном виде на узком окне (< 700) доп. службы переносятся строкой ниже,
        // чтобы не наползать на чип Десинка.
        bool stackExtra = hasExtra && _narrowHomeRows;
        ModeLine.Height = _advanced ? (stackExtra ? double.NaN : 34) : double.NaN;
        Grid.SetRow(ExtraServicesPanel, stackExtra ? 1 : 0);
        Grid.SetColumn(ExtraServicesPanel, 0);
        Grid.SetColumnSpan(ExtraServicesPanel, stackExtra ? 2 : 1);
        ExtraServicesPanel.Margin = stackExtra ? new Thickness(-4, 6, 0, 0) : new Thickness(-4, 0, 14, 0);

        // В простом виде оговорка — строкой над плашками, с отступом до них.
        ModeText.Margin = _advanced ? new Thickness(0, 0, 14, 0) : new Thickness(0, 0, 0, said ? 8 : 0);
    }

    private void ShowExtraServices(SupervisorState? state, bool running, bool tgProxyKeeperRunning)
    {
        var chips = EngineHealth.ExtraHomeServices(state, running, tgProxyKeeperRunning, ResolveModDisplayName);
        if (_extraServices.SequenceEqual(chips))
            return;

        _extraServices = chips;
        ExtraServicesPanel.Children.Clear();

        foreach (var chip in chips)
        {
            var dotKey = chip.Health switch
            {
                ServiceHealth.Healthy => "Accent",
                ServiceHealth.Degraded => "Warn",
                ServiceHealth.Dead or ServiceHealth.Faulted => "Danger",
                _ => "Faint",
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 7,
                Height = 7,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };
            dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotKey);
            row.Children.Add(dot);

            var label = new TextBlock
            {
                Text = chip.RestartCount > 0 ? $"{chip.Label} (перез. {chip.RestartCount})" : chip.Label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            row.Children.Add(label);

            var pill = new Button
            {
                Content = row,
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = chip.Detail,
            };
            pill.SetResourceReference(StyleProperty, "ExtraServicePill");

            var target = chip.TargetSection;
            if (!string.IsNullOrWhiteSpace(target))
            {
                pill.Click += (_, _) => OpenExtraServiceSection(target);
            }
            else
            {
                pill.IsHitTestVisible = false;
            }

            ExtraServicesPanel.Children.Add(pill);
        }
    }

    private static string? ResolveModDisplayName(string modId)
    {
        var tab = ModRuntime.Current.ActiveTabs.FirstOrDefault(t => string.Equals(t.ModId, modId, StringComparison.OrdinalIgnoreCase));
        if (tab is not null)
            return !string.IsNullOrWhiteSpace(tab.Title) ? tab.Title : tab.ModName;

        return null;
    }

    private void OpenExtraServiceSection(string targetSection)
    {
        if (targetSection.StartsWith("mod:", StringComparison.Ordinal))
        {
            var modId = targetSection["mod:".Length..];
            var tab = ModRuntime.Current.ActiveTabs.FirstOrDefault(t => string.Equals(t.ModId, modId, StringComparison.OrdinalIgnoreCase));
            Open(tab is not null ? tab.SectionKey : "mods");
            return;
        }

        Open(targetSection);
    }

    /// <summary>
    /// Десинк включён, а не поднимается: всё забрал туннель.
    /// </summary>
    /// <remarks>
    /// Так при «Игнорировать исключения» (<see cref="EngineChoice.DesyncRuns"/>).
    /// 19.10 в чате у XesSarix «Гибрид» был выбран, а десинк стоял «выключен»,
    /// и он спросил почему: причина была только красной строкой под карточкой.
    /// </remarks>
    private string? _desyncIdle;

    /// <summary>Строка состояния движка в его карточке.</summary>
    /// <remarks>
    /// Нет строки — движок в этот запуск не поднимали: выключен или нет
    /// подписки. «Остановлен» здесь соврало бы, что он был.
    /// </remarks>
    /// <param name="idle">Почему не поднимали включённый; <c>null</c> — выключен.</param>
    private void ShowEngine(EngineRow? row, System.Windows.Shapes.Ellipse dot, TextBlock state, TextBlock pid, string? idle = null)
    {
        if (row is null)
        {
            dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Faint");
            state.Text = idle is null ? "выключен" : "не нужен";
            pid.Text = idle is null ? string.Empty : "всё через VPN";
            pid.ToolTip = idle;
            return;
        }

        dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, row.ColorKey);
        state.Text = row.Word;

        // Причина надзора у движка не в порядке; в строке места мало — целиком
        // в подсказке. Номер процесса и счёт перезапусков — только в подробном виде.
        pid.Text = row.Detail.Length > 0
            ? row.Detail
            : EngineHealth.EnginePidSummary(row.ProcessId, row.RestartCount, _advanced);
        pid.ToolTip = row.Detail.Length > 0
            ? row.Detail
            : EngineHealth.EnginePidTooltip(row.ProcessId, row.RestartCount, _advanced);
    }

    /// <summary>
    /// Предупреждения — в фоне и раз в полминуты, а не в потоке окна каждые две секунды.
    /// </summary>
    /// <remarks>
    /// Проверка антивирусов перебирает все процессы системы. За две секунды
    /// это не меняется, а делалось в потоке окна на каждом тике.
    /// </remarks>
    private void ShowWarnings(AppSettings settings)
    {
        if (_warningsBusy || DateTimeOffset.Now - _warningsAt < WarningsInterval)
            return;

        _warningsBusy = true;
        bool needsDesync = settings.NeedsDesync;

        // Через Dispatcher.BeginInvoke вместо TaskScheduler.FromCurrentSynchronizationContext:
        // безопасно и вне контекста синхронизации (например, в тестах или при закрытии окна).
        _ = Task.Run(() => CollectWarnings(needsDesync)).ContinueWith(task =>
        {
            // Наблюдаем исключение фоновой задачи, чтобы оно не стало UnobservedTaskException.
            _ = task.Exception;

            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                _warningsBusy = false;
                _warningsAt = DateTimeOffset.Now;

                if (IsLoaded && task.IsCompletedSuccessfully)
                    SetWarnings(task.Result);
            });
        }, TaskScheduler.Default);
    }

    /// <summary>Предупреждения о защитниках — из фоновой проверки раз в полминуты.</summary>
    private IReadOnlyList<WarningRow> _guardWarnings = [];

    /// <summary>Карточка о резолвере движка — из состояния надзора, каждые две секунды.</summary>
    private WarningRow? _dnsWarning;

    private void SetWarnings(IReadOnlyList<WarningRow> rows)
    {
        _guardWarnings = rows;
        ShowAllWarnings();
    }

    /// <summary>DNS роутера недоступен — работает запасной DoH.</summary>
    private WarningRow? _routerDnsWarning;

    /// <summary>Краткая сводка активного DNS и подробная подсказка для блока «Параметры подключения».</summary>
    internal void ShowDnsValue(AppSettings settings)
    {
        DnsValue.Text = settings.UseRouterDns && RouterDnsConnection.ConfigWarning(settings) is not null
            ? $"Запасной DoH · {settings.EffectiveDirectDnsServer} (DNS роутера недоступен)"
            : DnsModes.FormatCompact(settings);
        DnsValue.ToolTip = DnsModes.FormatDetails(settings, DnsPath.ProviderName);
    }

    /// <summary>
    /// DNS роутера выбран, а не годится — карточкой предупреждений.
    /// </summary>
    /// <remarks>
    /// До 11.11 это было словами в строке «DNS» карточки параметров; строка
    /// DNS ушла с «Главной» (что выбрано — вкладка DNS), а беда осталась на виду.
    /// </remarks>
    private void SetRouterDnsWarning(AppSettings settings)
    {
        WarningRow? row = !_advanced && settings.UseRouterDns && RouterDnsConnection.ConfigWarning(settings) is not null
            ? new WarningRow("DNS роутера недоступен",
                $"Имена спрашиваются у запасного DoH — {settings.EffectiveDirectDnsServer}. Проверить роутер — вкладка DNS.")
            : null;

        if (row == _routerDnsWarning)
            return;

        _routerDnsWarning = row;
        ShowAllWarnings();
    }

    private void SetDnsWarning(WarningRow? row)
    {
        if (row == _dnsWarning)
            return;

        _dnsWarning = row;
        ShowAllWarnings();
    }

    /// <summary>Резолвер — первым: без имён не работает ничего, и это важнее защитника.</summary>
    private void ShowAllWarnings()
    {
        var rows = new List<WarningRow>();

        if (_dnsWarning is { } dns)
            rows.Add(dns);

        if (_routerDnsWarning is { } router)
            rows.Add(router);

        rows.AddRange(_guardWarnings);

        if (_warnings is not null && _warnings.SequenceEqual(rows))
            return;

        _warnings = rows;
        Warnings.ItemsSource = rows;
    }

    /// <summary>Карточка о резолвере (SingBoxService, DnsLadder): что с ним и что делать.</summary>
    private static WarningRow DnsWarning(ServiceState service)
    {
        var notice = service.DnsNotice!;

        return service.DnsDown
            ? new WarningRow("Резолвер движка не отвечает",
                char.ToUpper(notice[0]) + notice[1..] + ". Выберите другой резолвер на вкладке DNS и перезапустите движки.")
            : new WarningRow("Резолвер движка не отвечает — работает запасной путь",
                char.ToUpper(notice[0]) + notice[1..] + ". Сайты открываются; вернётся сам, как только резолвер ответит. "
                + "Чтобы не зависеть от него, выберите другой на вкладке DNS.");
    }

    private SystemDnsVerdict? _systemDns;
    private DateTimeOffset _systemDnsAt;
    private DateTimeOffset? _systemDnsRun;
    private bool _systemDnsBusy;

    /// <summary>
    /// Карточка о подмене DNS провайдера — в «Десинке», где имена спрашивает
    /// Windows (<see cref="SystemDnsCheck"/>); проверка в фоне при каждом запуске
    /// движков и раз в 10 минут, три пакета UDP.
    /// </summary>
    private WarningRow? SystemDnsWarning(AppSettings settings, SupervisorState state)
    {
        if (!SystemDnsCheck.Applies(settings))
            return null;

        bool stale = _systemDnsRun != state.StartedAt || DateTimeOffset.Now - _systemDnsAt > TimeSpan.FromMinutes(10);

        if (stale && !_systemDnsBusy)
            _ = CheckSystemDnsAsync(state.StartedAt);

        return _systemDns is { Kind: SystemDnsKind.Forged } forged && _systemDnsRun == state.StartedAt
            ? new WarningRow("DNS провайдера подменяет ответы", SystemDnsCheck.Advice(forged))
            : null;
    }

    private async Task CheckSystemDnsAsync(DateTimeOffset? run)
    {
        _systemDnsBusy = true;

        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            _systemDns = await Task.Run(() => SystemDnsCheck.CheckAsync(limit.Token));
        }
        catch (Exception)
        {
            _systemDns = null;
        }
        finally
        {
            _systemDnsAt = DateTimeOffset.Now;
            _systemDnsRun = run;
            _systemDnsBusy = false;
        }
    }

    private static IReadOnlyList<WarningRow> CollectWarnings(bool needsDesync)
    {
        var rows = new List<WarningRow>();

        var guards = SecuritySoftware.Running();

        if (guards.Count > 0 && needsDesync)
        {
            rows.Add(new WarningRow(
                $"Работает {string.Join(", ", guards.Select(g => g.Name))}",
                "Его сетевой фильтр встаёт на тот же слой, что и наш, проверка защищённых "
                + "соединений переустанавливает TLS своим клиентом, а WinDivert он помечает "
                + "как RiskTool и может увезти в карантин. Мы этого отсюда не видим; если "
                + "обход не помогает без внятной причины — отключите защиту на десять минут "
                + "и повторите."));
        }

        return rows;
    }

    /// <summary>Причины упавших движков, по строке на движок: «Десинк: …».</summary>
    private static string Failures(IEnumerable<ServiceState> services) => string.Join("\n", services
        .Where(s => s.Health is ServiceHealth.Dead or ServiceHealth.Faulted && s.LastError is { Length: > 0 })
        .Select(s => $"{EngineTitle(s.Name)}: {s.LastError}"));

    private static string EngineTitle(string name) => name switch
    {
        "winws2" => "Десинк",
        "sing-box" => "Туннель",
        _ => name,
    };

    private void ShowProblem(string text)
    {
        Problem.Text = text;
        Problem.Visibility = Visibility.Visible;
    }

    private static string Ago(DateTimeOffset since)
    {
        var passed = DateTimeOffset.Now - since;

        return passed switch
        {
            { TotalMinutes: < 1 } => "только что",
            { TotalHours: < 1 } => $"{(int)passed.TotalMinutes} мин назад",
            { TotalDays: < 1 } => $"{(int)passed.TotalHours} ч назад",
            _ => $"{(int)passed.TotalDays} дн назад",
        };
    }

    /// <summary>
    /// Пять режимов с ценой каждого.
    /// </summary>
    /// <remarks>
    /// Цена названа в самом описании, а не выясняется опытом: «всё через VPN
    /// без исключений» ломает отечественные сервисы, и узнавать об этом
    /// по неработающим госуслугам человек не должен.
    /// </remarks>
    private void ShowModes(AppSettings settings)
    {
        var engines = settings.Engines;
        var mode = WorkModes.Of(engines);

        ModeDesyncName.Text = TileDesyncName.Text = WorkModes.Name(WorkMode.Desync);
        ModeTunnelName.Text = TileTunnelName.Text = WorkModes.Name(WorkMode.Tunnel);
        ModeRouteName.Text = TileRouteName.Text = WorkModes.Name(WorkMode.Route);

        // Обычное пояснение режима — в «i» у каждой кнопки режима; здесь только
        // оговорки, меняющие его смысл прямо сейчас (нет режима или «без исключений»).
        ModeText.Text = mode is not { } chosen
            ? "Режим не выбран — движки не поднимутся."
            : engines.IgnoreExclusions && chosen == WorkMode.Route
                ? "Сейчас без исключений: всё идёт через VPN, маршруты и десинк не действуют."
                : engines.IgnoreExclusions && chosen == WorkMode.Tunnel
                    ? "Сейчас без исключений: в VPN идёт всё, и «напрямую» тоже."
                    : string.Empty;
        ModeText.ToolTip = ModeText.Text.Length > 0 ? ModeText.Text : null;

        _desyncIdle = engines.Desync && !engines.DesyncRuns
            ? "Включено «Игнорировать исключения» в настройках туннеля: всё идёт через VPN, "
                + "и десинку чинить нечего. Выключите его — заработают маршруты и десинк."
            : null;

        if (_engines is { } shown)
            ShowEngines(shown);
        else
            ShowModeLine();

        // «Ничего не поднято» режимом не считается — ни один сегмент не выбран.
        ModeDesync.IsChecked = TileDesync.IsChecked = mode == WorkMode.Desync;
        ModeTunnel.IsChecked = TileTunnel.IsChecked = mode == WorkMode.Tunnel;
        ModeRoute.IsChecked = TileRoute.IsChecked = mode == WorkMode.Route;

        // Режиму с туннелем без выхода везти некуда: «Туннель» не поднимет
        // ничего, «Гибрид» сработает как «Десинк». Сказать об этом здесь,
        // у выбора, а не узнавать по неработающему VPN.
        var complaint = engines.Complaint
            ?? (engines.Tunnel && !settings.HasTunnelExit
                ? (engines.Desync
                    ? $"VPN не задан — «{WorkModes.RouteName}» работает как «{WorkModes.Name(WorkMode.Desync)}». Подписка или WARP — на вкладке VPN."
                    : $"Для «{WorkModes.Name(WorkMode.Tunnel)}» нужна подписка или WARP — вкладка VPN.")
                : null);

        EnginesLine.Text = complaint ?? string.Empty;
        EnginesLine.Visibility = complaint is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // --- Вид «Главной»: простой или подробный (11.11) ---------------------------

    /// <summary>
    /// Показывает «Главную» в выбранном виде.
    /// </summary>
    internal void ApplyView(bool advanced, AppSettings settings)
    {
        _advanced = advanced;

        ViewSimple.IsChecked = !advanced;
        ViewAdvanced.IsChecked = advanced;

        var shown = advanced ? Visibility.Visible : Visibility.Collapsed;

        Actions.Visibility = shown;
        QuickControlsCard.Visibility = shown;
        HomeProfileButton.Visibility = shown;
        ShowModHomeActions(settings);

        // UpdatePanel в обоих видах занимает 0 пкс в покое и появляется
        // на всю ширину только во время скачивания обновления или при ошибке.
        ApplyNarrowHomeRows();
        Updates.Margin = advanced ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        Updates.ShowView(false, settings);

        if (advanced)
        {
            ShowDnsValue(settings);
            ShowQuickControls(settings, null, _lastRunning, TgWsProxyKeeper.Running);
        }
        else
        {
            ParamsLatency.Visibility = Visibility.Collapsed;
            SubscriptionAlertBadge.Visibility = Visibility.Collapsed;
        }

        ShowLayout(advanced);
        ShowFooterRow();
        ShowCards(settings);
        ShowModes(settings);
        RenderMeters();

        if (_engines is { } rows)
            ShowEngines(rows);

        // Карточка «DNS роутера недоступен» — только простому виду: в подробном
        // это сказано строкой DNS в параметрах подключения.
        SetRouterDnsWarning(settings);
    }

    /// <summary>
    /// Порядок и размеры частей по виду.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Простой вид — по макету владельца (11.11): состояние, «Сайт не
    /// открывается?», режим плитками, пресет и сервер, внизу нагрузка и отчёт.
    /// Подробный — как до 11.11: пресет и параметры сразу под состоянием,
    /// режим сегментами, автозапуск с обновлением и быстрые действия.
    /// </para>
    /// <para>
    /// Карточка состояния в простом виде — главная, но постоянной высоты
    /// (<see cref="StateTall"/>, 12.11). Первый вид 11.11 растягивал её по
    /// остатку страницы (168–284 точки), и владелец увидел, что она скачет:
    /// любая строка ниже — ошибка под полем сайта, итог отчёта, предупреждение —
    /// меняла её высоту, а на развёрнутом окне под волной пустовала треть.
    /// Нижняя строка (нагрузка и «Собрать отчёт») стоит сразу под карточками,
    /// а не прижата к низу страницы: оторванная, она висела отдельно.
    /// </para>
    /// </remarks>
    private void ShowLayout(bool advanced)
    {
        var simple = advanced ? Visibility.Collapsed : Visibility.Visible;

        SiteCard.Visibility = simple;
        Grid.SetRow(CardsRow, advanced ? 6 : 13);
        Grid.SetRow(SettingsRow, advanced ? 13 : 15);

        // Состояние — постоянной высоты в обоих видах (см. выше).
        StateGrid.Height = advanced ? 128 : StateHeight(ActualHeight);

        // Над нижней строкой: в подробном она прижата к низу, как была; в простом —
        // сразу под карточками тем же шагом, что между ними (зазор перед строкой
        // обновления уже его даёт), а остаток высоты уходит под неё.
        var gap = FooterGap;
        gap.Height = new GridLength(1, GridUnitType.Star);
        gap.MaxHeight = advanced ? double.PositiveInfinity : 0;
        StateText.Margin = advanced ? new Thickness(24, 16, 0, 0) : new Thickness(28, 24, 0, 0);
        StateText.MaxWidth = advanced ? 340 : 420;
        StateLine.FontSize = advanced ? 21 : 36;
        StateLine.MaxHeight = advanced ? 58 : 98;
        StateHint.FontSize = advanced ? 13.5 : 15;
        StateHint.Margin = new Thickness(0, advanced ? 4 : 6, 0, 0);

        // Движки: подробному — справа от пояснения одной строкой 34 (или в 2 на узком окне с доп. службами); простому —
        // двумя плашками пополам во всю ширину, пояснение (оговорка) — над ними.
        _modeLineState = null;
        ModeLine.Height = advanced ? 34 : double.NaN;
        Grid.SetRow(EngineChips, advanced ? 0 : 1);
        Grid.SetColumn(EngineChips, advanced ? 1 : 0);
        Grid.SetColumnSpan(EngineChips, advanced ? 1 : 2);
        Grid.SetColumnSpan(ModeText, advanced ? 1 : 2);
        EngineChips.HorizontalAlignment = advanced ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        ModeLine.Margin = advanced ? new Thickness(4, 10, 0, 0) : new Thickness(0, 12, 0, 0);
        DesyncChipColumn.Width = TunnelChipColumn.Width = advanced ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        EngineChipsGap.Width = new GridLength(advanced ? 16 : 12);

        foreach (var chip in new[] { DesyncChip, TunnelChip })
        {
            if (advanced)
                chip.ClearValue(Border.BackgroundProperty);
            else
                chip.SetResourceReference(Border.BackgroundProperty, "Raised");

            chip.Padding = advanced ? new Thickness(0) : new Thickness(14, 6, 6, 6);
        }

        // Режим: сегменты — подробному, плитки — простому.
        ModeCaption.Text = "Режим работы";
        ModeSegments.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        ModeTiles.Visibility = simple;

        // Пресет: подпись и описание — только подробному (решение владельца 11.11).
        PresetCaption.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        PresetRow.Margin = new Thickness(0, advanced ? 12 : 0, 0, 0);
        PresetBody.VerticalAlignment = advanced ? VerticalAlignment.Stretch : VerticalAlignment.Center;
        PresetMenu.VerticalAlignment = advanced ? VerticalAlignment.Top : VerticalAlignment.Center;
    }

    /// <summary>
    /// Высота карточки состояния простого вида: надпись, волна под ней и кнопка
    /// со счётчиками, без пустой полосы под волной (12.11, снимок владельца —
    /// карточка должна кончаться сразу под пунктиром).
    /// </summary>
    internal const double StateTall = 200;

    /// <summary>Она же в невысоком окне — как было до 12.11 на его минимуме.</summary>
    internal const double StateShort = 168;

    /// <summary>
    /// Высота карточки состояния по высоте раздела, а не по содержимому.
    /// </summary>
    /// <remarks>
    /// С постоянными движками (12.11) простая «Главная» в неразвёрнутом окне
    /// владельца не влезала: страница 677 при видимых 651 (HomeFitTests, Manrope).
    /// Высота зависит только от окна: от строк ниже — ошибки под полем, итога
    /// отчёта, предупреждения — она не меняется, и карточка не скачет; лишнее
    /// уходит в прокрутку. Развёрнутое окно владельца — раздел 794, неразвёрнутое — 674.
    /// </remarks>
    internal static double StateHeight(double sectionHeight) => sectionHeight >= 740 ? StateTall : StateShort;

    // --- «Сайт не открывается?» — простой вид ---------------------------------------

    /// <summary>«Починить» залита, только когда в поле что-то есть: заливка на странице одна.</summary>
    private void OnSiteText(object sender, TextChangedEventArgs e)
    {
        SiteFixButton.SetResourceReference(StyleProperty, SiteBox.Text.Trim().Length > 0 ? "Primary" : "Ghost");
        SiteError.Visibility = Visibility.Collapsed;
    }

    private void OnSiteKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter && SiteFixButton.IsEnabled)
        {
            e.Handled = true;
            FixSite();
        }
    }

    private void OnSiteFix(object sender, RoutedEventArgs e) => FixSite();

    /// <summary>
    /// «Починить» — автоподбор маршрута, тот же, что «Сайт не открывается?» в «Ещё».
    /// </summary>
    /// <remarks>
    /// 11.11 кнопка только открывала «Маршруты» на части сайта (нет части —
    /// заводила его своим доменом «напрямую»); 12.11 владелец попросил, чтобы
    /// она запускала автоподбор (<see cref="SiteFix"/>): путь пробуется замером,
    /// первый открывший записывается правилом сайта, а «Показать в «Маршрутах»»
    /// в итоге ведёт на его часть. Имя — тем же разбором (<see cref="SiteFixer.HostOf"/>):
    /// не сайт — строка под полем, а не подбор вслепую.
    /// </remarks>
    private async void FixSite()
    {
        if (SiteFixer.HostOf(SiteBox.Text) is null)
        {
            SiteError.Text = SiteBox.Text.Trim().Length == 0
                ? "Впишите сайт, например aternos.org."
                : "Это не похоже на адрес сайта. Нужно что-то вроде aternos.org.";
            SiteError.Visibility = Visibility.Visible;
            return;
        }

        SiteError.Visibility = Visibility.Collapsed;
        try
        {
            _siteHost = await SiteFix.RunAsync(SiteBox.Text, SiteProgress, SiteFixButton, this);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                SiteProgress.Outcome(FixProgress.Glyphs.No, "Warn", "Подбор маршрута не удался", ex.GetBaseException().Message);
        }
    }

    /// <summary>Имя последнего подбора на «Главной» — для «Показать в «Маршрутах»».</summary>
    private string? _siteHost;

    private void OnSiteReveal(object sender, RoutedEventArgs e) => SiteFix.ShowRoute(_siteHost, this);

    // --- Отчёт для разбора — простой вид, тот же, что в «Диагностике» -----------------

    /// <summary>
    /// «Обновление» простого вида: спросить GitHub и открыть окно обновления.
    /// </summary>
    /// <remarks>
    /// То же, что «Проверить» в карточке подробного вида (<see cref="UpdatePanel.AskAsync"/>):
    /// окно открывается и при последней версии — с её чейнджлогом и погашенной
    /// «Обновить». GitHub не ответил — окна нет, итог строкой рядом.
    /// </remarks>
    private async void OnHomeUpdate(object sender, RoutedEventArgs e)
    {
        HomeUpdateButton.IsEnabled = false;
        AdvUpdateButton.IsEnabled = false;
        ReportNote.Text = "Спрашиваю GitHub…";
        ReportNote.ToolTip = null;
        ReportNote.Visibility = Visibility.Visible;

        try
        {
            var (found, text, _) = await UpdatePanel.AskAsync(CancellationToken.None);

            if (!IsLoaded)
                return;

            ReportNote.Text = text;
            ReportNote.ToolTip = text;

            if (found is not null)
            {
                ReportNote.Visibility = Visibility.Collapsed;
                (Window.GetWindow(this) as MainWindow)?.ShowUpdateWindow(found);
            }
            else if (_advanced && _narrow)
            {
                ShowQuickNotice(text);
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                var msg = "Не удалось проверить обновления: " + ex.GetBaseException().Message;
                ReportNote.Text = msg;
                ReportNote.ToolTip = msg;
                if (_advanced && _narrow)
                    ShowQuickNotice(msg);
            }
        }
        finally
        {
            HomeUpdateButton.IsEnabled = true;
            AdvUpdateButton.IsEnabled = true;
        }
    }

    private async void OnReport(object sender, RoutedEventArgs e)
    {
        ReportButton.IsEnabled = false;
        AdvReportButton.IsEnabled = false;
        ReportNote.Text = "Собираю отчёт…";
        ReportNote.ToolTip = null;
        ReportNote.Visibility = Visibility.Visible;

        try
        {
            var said = await ReportMaker.MakeAsync(Window.GetWindow(this));

            if (!IsLoaded)
                return;

            ReportNote.Text = said;
            ReportNote.ToolTip = said;
            if (_advanced && _narrow)
                ShowQuickNotice(said);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                var said = "Не удалось собрать отчёт: " + ex.GetBaseException().Message;
                ReportNote.Text = said;
                ReportNote.ToolTip = said;
                if (_advanced && _narrow)
                    ShowQuickNotice(said);
            }
        }
        finally
        {
            ReportButton.IsEnabled = true;
            AdvReportButton.IsEnabled = true;
        }
    }

    /// <summary>Выбран вид «Главной» — в настройки и сразу на экран.</summary>
    private void OnHomeView(object sender, RoutedEventArgs e)
    {
        bool advanced = ViewAdvanced.IsChecked == true;

        if (advanced == _advanced)
            return;

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath) with { HomeAdvanced = advanced };
            settings.Save(AppSettings.DefaultPath);

            ApplyView(advanced, settings);
            if (IsLoaded)
                Motion.Reveal(Page, dy: 0, ms: 160);
            Update();
        }
        catch (Exception ex)
        {
            ShowProblem("Не удалось записать выбор: " + ex.GetBaseException().Message);
            ViewSimple.IsChecked = !_advanced;
            ViewAdvanced.IsChecked = _advanced;
        }
    }

    // --- Быстрые переключатели подробного вида (настраиваемые со всей программы) ---

    private sealed record QuickSwitchChipEntry(
        string Id,
        FrameworkElement Container,
        System.Windows.Controls.Primitives.ToggleButton Toggle,
        FrameworkElement Icon,
        TextBlock Label,
        Button? CopyButton);

    private readonly List<QuickSwitchChipEntry> _quickSwitchEntries = [];
    private IReadOnlyList<string> _renderedSwitchIds = [];
    private bool? _autostartInstalled;
    private bool _autostartQuerying;

    internal IReadOnlyList<string> RenderedQuickSwitchIds => _renderedSwitchIds;

    private QuickSwitchRuntime CurrentSwitchRuntime(SupervisorState? state, bool running, bool tgProxyKeeperRunning)
    {
        bool tgAlive = tgProxyKeeperRunning
            || (running && state is not null && state.Services.Any(s => s.Name == TgWsProxyService.ServiceName && s.Health == ServiceHealth.Healthy));

        return new QuickSwitchRuntime(
            Running: running,
            TgProxyRunning: tgAlive,
            AutostartInstalled: _autostartInstalled ?? Autostart.Known?.Installed,
            ThemeId: Themes.Current,
            ThemeWideDefault: Themes.WideHome);
    }

    internal void ShowQuickControls(AppSettings settings, SupervisorState? state, bool running, bool tgProxyKeeperRunning)
    {
        var desired = HomeQuickSwitches.ResolveSelected(settings.HomeQuickSwitches);

        if (!_renderedSwitchIds.SequenceEqual(desired, StringComparer.OrdinalIgnoreCase))
            RebuildQuickSwitchChips(desired);

        if (desired.Any(id => string.Equals(id, "more.autostart", StringComparison.OrdinalIgnoreCase))
            && _autostartInstalled is null && !_autostartQuerying)
        {
            QueryAutostartForQuickChip();
        }

        var runtime = CurrentSwitchRuntime(state, running, tgProxyKeeperRunning);

        foreach (var entry in _quickSwitchEntries)
        {
            var eval = HomeQuickSwitches.Evaluate(entry.Id, settings, runtime);
            entry.Toggle.IsChecked = eval.IsOn;
            entry.Toggle.Tag = eval.ToneKey == "Warn" ? "Warn" : null;
            entry.Toggle.ToolTip = eval.Tooltip;
            entry.Label.Text = eval.Label;
            entry.Label.FontWeight = eval.IsOn ? FontWeights.SemiBold : FontWeights.Normal;
            ApplyQuickIconColor(entry.Icon, eval.ToneKey);

            if (entry.CopyButton is { } copyBtn && string.Equals(entry.Id, "vpn.local_proxy", StringComparison.OrdinalIgnoreCase))
            {
                copyBtn.Visibility = settings.LocalProxyOn ? Visibility.Visible : Visibility.Collapsed;
                copyBtn.ToolTip = $"Скопировать адрес socks5://{LocalProxy.Address(settings.LocalProxyPort)}";
            }
        }

        UpdateQuickControlsEmptyState();
    }

    private void RebuildQuickSwitchChips(IReadOnlyList<string> ids)
    {
        foreach (var old in _quickSwitchEntries)
            QuickControlsWrap.Children.Remove(old.Container);

        _quickSwitchEntries.Clear();
        _renderedSwitchIds = [.. ids];

        int insertIndex = QuickControlsWrap.Children.IndexOf(ModHomeActions);
        if (insertIndex < 0)
            insertIndex = QuickControlsWrap.Children.Count;

        foreach (var id in ids)
        {
            if (HomeQuickSwitches.Find(id) is not { } spec)
                continue;

            var (glyph, shape) = HomeQuickSwitches.EffectiveIcon(spec);
            var icon = QuickSwitchesWindow.CreateIconElement(this, glyph, shape, 13.5, "Muted");
            icon.Margin = new Thickness(0, 0, 6, 0);

            var label = new TextBlock
            {
                Text = spec.ChipLabel,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(icon);
            content.Children.Add(label);

            var toggle = new System.Windows.Controls.Primitives.ToggleButton
            {
                Content = content,
                ToolTip = spec.Description,
            };
            toggle.SetResourceReference(StyleProperty, "QuickToggleChip");

            var capturedId = spec.Id;
            toggle.Click += (_, _) => OnQuickSwitchToggle(capturedId);

            FrameworkElement container;
            Button? copyBtn = null;

            if (string.Equals(spec.Id, "vpn.local_proxy", StringComparison.OrdinalIgnoreCase))
            {
                copyBtn = new Button
                {
                    Content = "\uE8C8",
                    Margin = new Thickness(4, 0, 0, 0),
                    Visibility = Visibility.Collapsed,
                    ToolTip = "Скопировать адрес локального прокси",
                };
                copyBtn.SetResourceReference(StyleProperty, "ChipIconButton");
                var capturedCopy = copyBtn;
                copyBtn.Click += (_, _) => OnQuickLocalProxyCopy(capturedCopy);

                var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 6, 6) };
                group.Children.Add(toggle);
                group.Children.Add(copyBtn);
                container = group;
            }
            else
            {
                toggle.Margin = new Thickness(0, 0, 6, 6);
                container = toggle;
            }

            QuickControlsWrap.Children.Insert(insertIndex++, container);
            _quickSwitchEntries.Add(new QuickSwitchChipEntry(spec.Id, container, toggle, icon, label, copyBtn));
        }
    }

    private static void ApplyQuickIconColor(FrameworkElement icon, string colorKey)
    {
        if (icon is TextBlock tb)
            tb.SetResourceReference(TextBlock.ForegroundProperty, colorKey);
        else if (icon is System.Windows.Shapes.Path path)
            path.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, colorKey);
    }

    private void UpdateQuickControlsEmptyState()
    {
        bool empty = _quickSwitchEntries.Count == 0 && ModHomeActions.Visibility != Visibility.Visible;
        QuickControlsEmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void QueryAutostartForQuickChip()
    {
        _autostartQuerying = true;
        try
        {
            var state = await Autostart.QueryAsync();
            _autostartInstalled = state.Installed;
            if (IsLoaded && _advanced && _lastSettings is { } s)
                ShowQuickControls(s, null, _lastRunning, TgWsProxyKeeper.Running);
        }
        catch (Exception)
        {
        }
        finally
        {
            _autostartQuerying = false;
        }
    }

    private void OnConfigureQuickSwitches(object sender, RoutedEventArgs e)
    {
        try
        {
            var current = AppSettings.Load(AppSettings.DefaultPath);
            var window = new QuickSwitchesWindow(current) { Owner = Window.GetWindow(this) };
            window.ShowDialog();

            if (!window.Saved)
                return;

            var next = AppSettings.Load(AppSettings.DefaultPath) with
            {
                HomeQuickSwitches = window.ResultQuickSwitches,
                HomeHiddenModActions = window.ResultHiddenModActions,
            };
            next.Save(AppSettings.DefaultPath);
            _lastSettings = next;

            ShowQuickControls(next, null, _lastRunning, TgWsProxyKeeper.Running);
            ShowModHomeActions(next);
            ShowQuickNotice("Набор переключателей обновлён.");
        }
        catch (Exception ex)
        {
            ShowProblem("Не удалось сохранить набор переключателей: " + ex.GetBaseException().Message);
        }
    }

    private async void OnQuickSwitchToggle(string id)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var runtime = CurrentSwitchRuntime(null, _lastRunning, TgWsProxyKeeper.Running);

            if (!HomeQuickSwitches.TryToggle(id, settings, runtime, out var next, out var outcome))
            {
                ShowQuickControls(settings, null, _lastRunning, TgWsProxyKeeper.Running);
                ShowQuickNotice(outcome.Message);
                if (outcome.Effects.HasFlag(QuickSwitchEffect.OpenSection) && outcome.OpenSection is { } target)
                    Open(target);
                return;
            }

            if (outcome.Effects.HasFlag(QuickSwitchEffect.ToggleAutostart))
            {
                ShowQuickNotice(outcome.Message);
                var failure = await Task.Run(Autostart.Toggle);
                if (!IsLoaded)
                    return;

                if (failure is not null)
                    ShowProblem(failure);

                var queried = await Autostart.QueryAsync();
                _autostartInstalled = queried.Installed;
                if (!IsLoaded)
                    return;

                ShowQuickControls(AppSettings.Load(AppSettings.DefaultPath), null, _lastRunning, TgWsProxyKeeper.Running);
                ShowQuickNotice(queried.Installed ? "Автозапуск включён." : "Автозапуск выключен.");
                return;
            }

            next.Save(AppSettings.DefaultPath);
            _lastSettings = next;

            if (outcome.Effects.HasFlag(QuickSwitchEffect.SyncTelegramProxy))
            {
                EngineControl.SyncTelegramProxy();
                if (next.TelegramProxyAlways)
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(1200).ConfigureAwait(false);
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (IsLoaded)
                                Update();
                        });
                    });
                }
            }

            if (outcome.Effects.HasFlag(QuickSwitchEffect.RefreshModes))
                ShowModes(next);

            if (outcome.Effects.HasFlag(QuickSwitchEffect.RefreshMotion))
            {
                Motion.Refresh();
                BackdropVideo.Update();
            }

            if (outcome.Effects.HasFlag(QuickSwitchEffect.ReapplyTheme))
                Themes.Apply(Themes.Current, next);

            if (outcome.Effects.HasFlag(QuickSwitchEffect.RefreshHomeWidth))
                ShowWidth(next);

            if (outcome.Effects.HasFlag(QuickSwitchEffect.ToggleRailCompact))
                (Window.GetWindow(this) as MainWindow)?.ApplyRail(next.RailCompact, animate: true);

            if (outcome.Effects.HasFlag(QuickSwitchEffect.ApplyUiAutomation))
                WindowAutomation.Apply(next.UiAutomation);

            ShowQuickControls(next, null, _lastRunning, TgWsProxyKeeper.Running);
            ShowQuickNotice(outcome.Message);

            if (outcome.Effects.HasFlag(QuickSwitchEffect.OfferRestart) && outcome.OfferReason is { } reason)
                this.Offer(reason);

            Update();
        }
        catch (Exception ex)
        {
            ShowProblem("Не удалось переключить настройку: " + ex.GetBaseException().Message);
        }
    }

    private async void OnQuickLocalProxyCopy(Button copyButton)
    {
        var address = "socks5://" + LocalProxy.Address(AppSettings.Load(AppSettings.DefaultPath).LocalProxyPort);

        try
        {
            Clipboard.SetText(address);
            ShowQuickNotice($"Скопировано: {address}");

            var cts = new CancellationTokenSource();
            CancelNotice(ref _proxyCopyCts);
            _proxyCopyCts = cts;

            copyButton.Content = "\uE73E";
            try
            {
                await Task.Delay(1800, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (IsLoaded && ReferenceEquals(_proxyCopyCts, cts))
                copyButton.Content = "\uE8C8";
        }
        catch (Exception ex)
        {
            ShowProblem("Буфер обмена занят: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// Переключает движок.
    /// </summary>
    /// <remarks>
    /// Через <see cref="AppSettings.With(EngineChoice)"/>: тот пишет заодно
    /// и выведенный режим, на языке которого говорят конфиг движка, отчёты
    /// и консоль. Оставленный отставшим, режим развёл бы показания.
    /// </remarks>
    private void Choose(Func<EngineChoice, EngineChoice> change)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings.With(change(settings.Engines));

            next.Save(AppSettings.DefaultPath);

            ShowModes(next);
            Update();

            this.Offer("Режим: " + next.Engines.Describe());
        }
        catch (Exception ex)
        {
            ShowProblem("Не удалось записать: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>Выбран режим — выключатели под него (Rules.WorkModes) и предложение перезапустить.</summary>
    private void OnMode(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse<WorkMode>(tag, out var mode))
            Choose(c => WorkModes.Apply(c, mode));
    }

    /// <summary>
    /// Собирает конфиг и поднимает движки.
    /// </summary>
    /// <remarks>
    /// Сборка идёт при каждом запуске, как в меню консоли. Без неё окно
    /// поднимало движки с тем конфигом, что лежал на диске: смена сервера,
    /// правки маршрутов и переключение режима показывались новыми, а до
    /// туннеля не доходили, пока конфиг не соберут отдельно.
    /// </remarks>
    private async void OnStart(object sender, RoutedEventArgs e)
    {
        StartButton.IsEnabled = false;
        StateLine.Text = "Собираю конфиг…";
        StateHint.Text = "Читаю подписку и правила.";

        try
        {
            var outcome = await EngineControl.StartAsync("кнопка «Запустить» на «Главной»", CancellationToken.None);

            if (!IsLoaded)
                return;

            if (!outcome.Ok)
            {
                ShowProblem(outcome.Message);
                Update();
                return;
            }

            // Прежде кнопки просто гасли на три секунды. Этого хватало, пока
            // запуск был мгновенным; с проверкой прохода трафика он занимает
            // десятки секунд, и кнопки оживали посреди подъёма, показывая
            // «остановлено» у ещё запускающегося движка.
            BeginStarting();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                ShowProblem("Не удалось запустить движки: " + ex.GetBaseException().Message);
                Update();
            }
        }
        finally
        {
            StartButton.IsEnabled = true;
        }
    }

    private async void OnStop(object sender, RoutedEventArgs e)
    {
        EndStarting();

        StopButton.IsEnabled = false;
        StateLine.Text = "Останавливаю…";

        try
        {
            // Драйвер Monkey не выгружаем на обычной остановке, пока окно открыто:
            // на Windows 11 26300 и под Riot Vanguard sc stop Monkey может застрять в STOP_PENDING
            // и сломать следующий запуск winws2 с кодом 433 до перезагрузки ПК (отчёт NZ-221A3F, 20.12).
            // Выгрузка остаётся на выходе из программы, --stop/--quit и обновлении Monkey64.sys.
            await EngineControl.StopAsync("кнопка «Остановить» на «Главной»", CancellationToken.None, unloadDriver: false);

            if (IsLoaded)
                Update();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                ShowProblem("Не удалось остановить движки: " + ex.GetBaseException().Message);
                Update();
            }
        }
        finally
        {
            StopButton.IsEnabled = true;
        }
    }


    /// <summary>
    /// «На всю ширину» (Оформление, 01.10; с 20.10 — у каждой темы своё): без предела у содержимого и без карточки с картинкой.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Фон тогда — как у прочих вкладок: своя картинка «Главной» прячется,
    /// подложка становится прозрачной (Chrome), и видна картинка окна под
    /// затемнением темы. Владелец 01.10: растянули — «обои темы не должны
    /// сдвигаться вправо».
    /// </para>
    /// <para>
    /// Своя картинка пересчитывается только по размеру своего слоя, а он
    /// при смене колонок не меняется: стоило лишь обнулить колонку, и арт
    /// оставался на месте, рассчитанном под неё, — сдвинутым вправо.
    /// </para>
    /// </remarks>
    private void ShowWidth(AppSettings settings)
    {
        // У каждой темы своё (владелец 20.10): выбор человека в «Оформлении»,
        // иначе выбор самой темы — темы без картинки и «Рыбка» (ролик 132×74
        // в карточке — размытое пятно) на всю ширину, прочие с карточкой.
        if (settings.HomeWide(Themes.Current, Themes.WideHome))
        {
            ContentColumn.MaxWidth = double.PositiveInfinity;
            ArtColumn.Width = new GridLength(0);
            ArtLayer.Visibility = Visibility.Collapsed;
            ArtTile.Visibility = Visibility.Collapsed;
            SetResourceReference(BackgroundProperty, "Chrome");
        }
        else
        {
            ContentColumn.MaxWidth = 940;
            ArtColumn.Width = new GridLength(1, GridUnitType.Star);
            ArtLayer.Visibility = Visibility.Visible;

            // Спрятанная во всю ширину рамка снова раскладывается, но не видна,
            // пока PlaceArt не решит, есть ли ей место и картинка.
            if (ArtTile.Visibility == Visibility.Collapsed)
                ArtTile.Visibility = Visibility.Hidden;
            SetResourceReference(BackgroundProperty, "Backdrop");

            // Слой мог прятаться — разложить заново, когда станет известен размер.
            Dispatcher.BeginInvoke(PlaceArt, System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }
}

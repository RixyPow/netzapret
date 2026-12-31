using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Updates;
using NetZapret.Gui.Mods;
using NetZapret.Gui.Views;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

public partial class MainWindow : Window
{
    /// <summary>
    /// Узел UI Automation с учётом настройки <see cref="AppSettings.UiAutomation"/>
    /// и активного экранного диктора Windows (<see cref="WindowAutomation"/>).
    /// </summary>
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        WindowAutomation.PeerFor(this);

    /// <summary>
    /// Значок окна — заголовок и кнопка на панели задач — в цветах эмблемы темы.
    /// </summary>
    /// <remarks>
    /// Владелец 21.10: «пусть в каждой теме можно будет настроить 3 цвета для
    /// иконки». Значок самого exe вшит при сборке и от темы не зависит; окну
    /// же значок можно сменить на ходу, и панель задач берёт его, пока окно
    /// открыто. Ставится .ico со всеми размерами (Emblem.Ico): из одной картинки
    /// WPF уменьшал бы сам, и на 16–20 точках кривая расплывалась.
    /// </remarks>
    private (System.Windows.Media.Color Top, System.Windows.Media.Color Band, System.Windows.Media.Color Bottom)? _lastIconColors;

    private void ShowIcon()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            Themes.Changed -= ShowIcon;
            return;
        }

        if (!CheckAccess())
            return;

        try
        {
            var colors = Emblem.Current();
            if (_lastIconColors == colors && Icon is not null)
                return;

            using var ico = new MemoryStream(Emblem.TrayIco(colors.Top, colors.Band, colors.Bottom));
            var decoder = new System.Windows.Media.Imaging.IconBitmapDecoder(
                ico, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);

            var frame = decoder.Frames[0];
            if (frame.CanFreeze)
                frame.Freeze();

            Icon = frame;
            _lastIconColors = colors;
        }
        catch (Exception)
        {
            // Значок — удобство: остаётся вшитый в exe.
        }
    }

    public MainWindow() : this(null, null) { }

    internal MainWindow(AppSettings? preloaded, AppSettings.ReadResult? preloadedRead)
    {
        InitializeComponent();

        // Стекло карточек берёт кусок размытого фона по месту в этой сетке:
        // на ней лежит сам фон, и координаты у них общие.
        Glass.Root = Root;

        // Живой фон темы ставится слою кистью напрямую, мимо словаря ресурсов
        // (BackdropVideo): кисть с проигрывателем словарь заморозил бы.
        BackdropVideo.Attach(BackdropLayer);
        Closed += (_, _) => BackdropVideo.Detach(BackdropLayer);

        SyncBackdrop();
        Themes.Changed += SyncBackdrop;
        Closed += (_, _) => Themes.Changed -= SyncBackdrop;

        VersionLabel.Text = "версия " + Version();

        // Настройки при создании окна переиспользуются из App.OnStartup или читаются один раз.
        AppSettings.ReadResult settingsRead;
        AppSettings settings;
        if (preloaded is not null && preloadedRead is { } knownRead)
        {
            settings = preloaded;
            settingsRead = knownRead;
        }
        else
        {
            settings = AppSettings.TryLoad(AppSettings.DefaultPath, out settingsRead);
        }

        // Меню — как оставили в прошлый раз; Ctrl+K — поиск «Что нужно сделать?» (11.11).
        ApplyRail(settings.RailCompact);
        SyncModTabs();
        _onModTabs = () => Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded)
                return;

            SyncModTabs();
        });
        ModRuntime.Current.TabsChanged += _onModTabs;
        PreviewKeyDown += OnWindowKey;
        ShowIcon();
        Themes.Changed += ShowIcon;
        Closed += (_, _) => Themes.Changed -= ShowIcon;
        ShowOnboardingIfNeeded(settings, settingsRead);
        Loaded += (_, _) =>
        {
            ShowGreetingIfDue();
            ShowUpdateBadge();
            OfferNoticeToastOnce();
        };

        // Там же и того же размера, где окно было в прошлый раз (10.11).
        WindowPlacement.Prepare(this, settings.Window);

        // Тёмный/светлый заголовок DWM — сразу в SourceInitialized и при смене темы.
        TitleBarTheme.Follow(this);

        SourceInitialized += (_, _) =>
        {
            AllowDropFromExplorer();
            WindowAutomation.WatchSettingChange(this);
        };

        _toastTimer.Tick += (_, _) => HideToast();

        // Подписка на статическое событие держала бы закрытое окно живым:
        // с 15.10 окно в трее закрывается по-настоящему (Release).
        _onUpdate = () => Dispatcher.InvokeAsync(() =>
        {
            ShowUpdateBadge();
            OfferUpdateOnce();
        });
        UpdateNotice.Changed += _onUpdate;

        _onNotifications = () => Dispatcher.InvokeAsync(() =>
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;

            ShowUpdateBadge();
            if (InboxLayer.Visibility == Visibility.Visible)
                RefreshInboxView();
            OfferNoticeToastOnce();
        });
        _notifications.Changed += _onNotifications;

        PendingBar.BarVisibilityChanged += _ => UpdateRailBottomFade();
        RailScroll.ScrollChanged += (_, _) => UpdateRailBottomFade();
        RailScroll.SizeChanged += (_, _) => UpdateRailBottomFade();

        _onConfigReverted = () => Dispatcher.BeginInvoke(RefreshActiveViewFromConfig);
        PendingChangesService.Current.ConfigReverted += _onConfigReverted;
        NetworkProfilesRuntime.Changed += _onConfigReverted;

        // Лёгкий опрос штампов файлов раз в 2 с, только пока окно видно и не свёрнуто,
        // чтобы подхватывать правки из MCP / nz CLI / внешних окон без холостых тиков в трее.
        _pendingPoll.Tick += (_, _) =>
        {
            if (IsVisible && WindowState != WindowState.Minimized)
                PendingChangesService.Current.ScheduleRefresh();
            else
                _pendingPoll.Stop();
        };
        SyncPendingPoll();

        Closed += (_, _) =>
        {
            _toastTimer.Stop();
            _pendingPoll.Stop();
            _release.Stop();
            UpdateNotice.Changed -= _onUpdate;
            _notifications.Changed -= _onNotifications;
            PendingChangesService.Current.ConfigReverted -= _onConfigReverted;
            NetworkProfilesRuntime.Changed -= _onConfigReverted;
            ModRuntime.Current.TabsChanged -= _onModTabs;

            if (ReferenceEquals(Glass.Root, Root))
                Glass.Root = null;
        };

        // Запуск в трей: окно появится позже — тогда и предложим.
        IsVisibleChanged += (_, _) =>
        {
            OfferUpdateOnce();
            OfferNoticeToastOnce();
        };

        // Живой фон темы играет и опрос штампов тикает, только пока окно видно:
        // в трее и свёрнутым они будили бы поток окна впустую.
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
                UiStallWatch.NotifyWindowVisible();

            BackdropVideo.Update();
            SyncPendingPoll(refreshIfActive: true);
        };
        StateChanged += (_, _) =>
        {
            BackdropVideo.Update();
            SyncPendingPoll(refreshIfActive: true);
        };

        _release.Tick += (_, _) => Release();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
                _release.Stop();
        };
    }

    private readonly Action _onUpdate;
    private readonly Action _onNotifications;
    private readonly Action _onConfigReverted;
    private readonly DispatcherTimer _pendingPoll = new() { Interval = TimeSpan.FromSeconds(2) };
    private System.Windows.Media.Color? _railFadeColor;
    private System.Windows.Media.LinearGradientBrush? _railFadeBrush;

    private void SyncPendingPoll(bool refreshIfActive = false)
    {
        bool active = IsVisible && WindowState != WindowState.Minimized;
        if (active)
        {
            if (!_pendingPoll.IsEnabled)
            {
                _pendingPoll.Start();
                if (refreshIfActive)
                    PendingChangesService.Current.ScheduleRefresh();
            }
        }
        else if (_pendingPoll.IsEnabled)
        {
            _pendingPoll.Stop();
        }
    }

    /// <summary>
    /// Плавно отделяет нижний край прокручиваемого списка разделов от виджета, когда ниже есть скрытые пункты.
    /// Не использует <see cref="UIElement.OpacityMask"/> на <c>RailScroll</c>, чтобы не отключать ClearType у пунктов меню.
    /// </summary>
    private void UpdateRailBottomFade()
    {
        bool hasMoreBelow = RailScroll.ScrollableHeight > 1
            && RailScroll.VerticalOffset < RailScroll.ScrollableHeight - 1;

        // Показываем нижний индикатор прокрутки всегда, когда ниже есть скрытые пункты
        // (например, при невысоком окне или нескольких установленных модах), а не только
        // когда виден PendingBar.
        if (!hasMoreBelow)
        {
            RailBottomFade.Visibility = Visibility.Collapsed;
            RailBottomLine.Visibility = Visibility.Collapsed;
            return;
        }

        // На сплошном фоне боковой панели рисуем мягкий градиент в цвет RailFill;
        // на полупрозрачном стекле/картинке темы — тонкий разделитель, чтобы не затемнять фон.
        if (BackdropLayer.Visibility != Visibility.Visible
            && TryFindResource("RailFill") is System.Windows.Media.SolidColorBrush { Color.A: 255 } railBrush)
        {
            var c = railBrush.Color;
            // Кэшируем замороженную кисть по цвету: ScrollChanged приходит на каждый шаг колеса.
            if (_railFadeColor != c || _railFadeBrush is null)
            {
                var fade = new System.Windows.Media.LinearGradientBrush
                {
                    StartPoint = new Point(0, 0),
                    EndPoint = new Point(0, 1),
                };
                fade.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb(0, c.R, c.G, c.B), 0.0));
                fade.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromArgb(145, c.R, c.G, c.B), 0.55));
                fade.GradientStops.Add(new System.Windows.Media.GradientStop(c, 1.0));
                fade.Freeze();
                _railFadeColor = c;
                _railFadeBrush = fade;
            }

            if (!ReferenceEquals(RailBottomFade.Fill, _railFadeBrush))
                RailBottomFade.Fill = _railFadeBrush;
            RailBottomFade.Visibility = Visibility.Visible;
            RailBottomLine.Visibility = Visibility.Collapsed;
        }
        else
        {
            RailBottomFade.Visibility = Visibility.Collapsed;
            RailBottomLine.Visibility = Visibility.Visible;
        }
    }

    private void RefreshActiveViewFromConfig()
    {
        if (!IsLoaded)
            return;

        if (Section.Visibility == Visibility.Visible && Section.Content is IConfigRefreshable active)
            active.RefreshFromConfig();

        if (RoutesHost.Content is IConfigRefreshable routes)
            routes.RefreshFromConfig();
    }

    /// <summary>Скрывает фоновые слои, когда у темы нет полноэкранной картинки или видео (убирает двойную перерисовку окна).</summary>
    private void SyncBackdrop()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            Themes.Changed -= SyncBackdrop;
            return;
        }

        if (!CheckAccess())
            return;

        bool hasBackdrop = BackdropVideo.Current is not null
            || Application.Current?.TryFindResource("BackdropImage") is System.Windows.Media.ImageBrush;
        var vis = hasBackdrop ? Visibility.Visible : Visibility.Collapsed;
        BackdropLayer.Visibility = vis;
        BackdropDimLayer.Visibility = vis;
        UpdateRailBottomFade();
    }
    private readonly Action _onModTabs;
    private readonly List<UIElement> _modRailItems = [];
    private string? _activeModSection;

    /// <summary>
    /// Сколько окно, спрятанное в трей, ждёт, прежде чем закрыться по-настоящему.
    /// </summary>
    /// <remarks>
    /// Владелец 15.10 («1 2 делай»): окно в трее держало ~300 МБ своей памяти
    /// (замер того же дня: 315 МБ частной памяти при 399 МБ рабочего набора),
    /// а в трее программа проводит почти всё время. Закрытое окно создаётся
    /// заново из значка (TrayIcon.Show) — так уже работал автозапуск в трей.
    /// Минута — чтобы «спрятать и сразу открыть» не платило пересозданием.
    /// </remarks>
    private static readonly TimeSpan ReleaseAfter = TimeSpan.FromMinutes(1);

    private readonly DispatcherTimer _release = new() { Interval = ReleaseAfter };

    /// <summary>Окно закрывается по-настоящему — крестик это не отменяет.</summary>
    private bool _releasing;

    /// <summary>Закрыть спрятанное окно и отдать его память.</summary>
    private void Release()
    {
        _release.Stop();

        // Вернулось на экран или держит открытое дочернее окно — не трогаем.
        if (IsVisible || OwnedWindows.Cast<Window>().Any(w => w.IsVisible))
            return;

        _releasing = true;
        Close();

        // «Маршруты» живут в статическом поле, чтобы заходы не строили их
        // заново, — и держали бы закрытое окно и свои данные.
        RoutesView.Release();

        // Пока ни одного видимого окна (кроме скрытого меню трея) нет, отдаём
        // полноразмерные обои, размытое стекло и видеопроигрыватель темы.
        bool otherVisible = Application.Current?.Windows
            .OfType<Window>()
            .Any(w => w != this && w is not TrayMenu && w.IsVisible) == true;
        if (!otherVisible)
            Themes.SuspendBackdropForTray();

        // Отдать системе, а не только освободить: без сборки с уплотнением
        // занятое так и висело бы за процессом до следующей сборки мусора.
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }));
    }

    /// <summary>Точка у «Главной», пока есть непрочитанные уведомления или не поставлена новая версия.</summary>
    private void ShowUpdateBadge() =>
        RailBadge.SetShown(RailStatus, UpdateNotice.Available is not null || _notifications.UnreadCount() > 0);

    /// <summary>Окно обновления уже предлагалось в этом запуске программы — не окна (окно пересоздаётся, Release).</summary>
    private static bool _updateOffered;

    /// <summary>
    /// Показывает «Доступно обновление» один раз за запуск — когда окно на виду.
    /// </summary>
    /// <remarks>
    /// Владелец 06.10: «сделаем такое окно если найдены обновления» — по образцу
    /// Zapret GUI. Не поверх мастера первого запуска и не о версии, которую
    /// пропустили («Пропустить версию» и «не сейчас» карточки пишут одно поле,
    /// DismissedUpdate). Окно, начавшее работу в трее, спросит при первом показе.
    /// </remarks>
    private void OfferUpdateOnce()
    {
        // Пока при запуске решается, ставить ли самой, и пока ставится, —
        // не спрашивать: не поставится — StartupUpdate объявит находку заново.
        if (_updateOffered || !IsVisible || WindowState == WindowState.Minimized
            || StartupUpdate.Holding || UpdateRun.Busy)
            return;

        var release = UpdateNotice.Available;

        // Пока обновления нет, незачем перечитывать настройки при каждом показе окна.
        if (release is null)
            return;

        AppSettings settings;
        try
        {
            settings = AppSettings.Load(AppSettings.DefaultPath);
        }
        catch (Exception)
        {
            return;
        }

        if (!settings.OnboardingDone || !UpdateNotice.ShouldOffer(release, settings))
            return;

        _updateOffered = true;

        // Следующим ходом очереди: из IsVisibleChanged модальное окно
        // поднимать рано — главное ещё не дорисовано.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsLoaded || !IsVisible)
                return;

            ShowUpdateWindow(release);
        }), DispatcherPriority.ApplicationIdle);
    }

    /// <summary>Окно «Доступно обновление» и то, что человек в нём выбрал.</summary>
    public void ShowUpdateWindow(ReleaseInfo release)
    {
        var window = new UpdateWindow(release) { Owner = this };
        window.ShowDialog();

        switch (window.Choice)
        {
            case UpdateChoice.Skip:
                try
                {
                    (AppSettings.Load(AppSettings.DefaultPath) with { DismissedUpdate = release.Version })
                        .Save(AppSettings.DefaultPath);
                }
                catch (Exception)
                {
                    // Не сохранилось — окно предложит снова при следующем запуске.
                }

                (Section.Content as StatusView)?.RefreshUpdate();
                break;

            case UpdateChoice.Install:
                // Ставит карточка «Обновление» на «Главной»: там прогресс
                // закачки и ошибки, и путь установки один.
                Open("status");
                Dispatcher.BeginInvoke(new Action(() =>
                    (Section.Content as StatusView)?.Updates.Install(askFirst: false)),
                    DispatcherPriority.Loaded);
                break;
        }
    }

    /// <summary>Окно выбора прошлой версии для отката (из «Ещё → Обслуживание»).</summary>
    public void ShowRollbackWindow(IReadOnlyList<ReleaseInfo> candidates)
    {
        if (candidates.Count == 0)
            return;

        var window = UpdateWindow.ForRollback(candidates);
        window.Owner = this;
        window.ShowDialog();

        if (window.Choice != UpdateChoice.Install)
            return;

        var chosen = window.ChosenRelease;
        Open("status");
        Dispatcher.BeginInvoke(new Action(() =>
            (Section.Content as StatusView)?.Updates.Install(chosen, askFirst: true)),
            DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Подменяет «Главную» мастером первого запуска, пока он не пройден.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Разметка ставит в <c>Section</c> <see cref="StatusView"/> статически —
    /// это верно для всех, кто уже настроился. Здесь она перекрывается ровно
    /// для тех, у кого <see cref="AppSettings.OnboardingDone"/> ещё не стоит:
    /// свежая установка либо файл настроек, который ещё не читали.
    /// </para>
    /// <para>
    /// Заменяется в конструкторе, а не в обработчике «Главной»: пункт «Главная»
    /// уже отмечен выбранным в разметке, и его переключатель за время
    /// разбора XAML событий не поднимает — <c>OnSection</c> в этот момент
    /// видит <c>Section</c> ещё не созданным и ничего не делает.
    /// </para>
    /// <para>
    /// Мастер — это то, что видно один раз при входе, а не отдельный
    /// постоянный режим «Главной». С 08.11 он на всё окно, без меню
    /// (<see cref="WholeWindow"/>): уходят из него «Пропустить» на первом
    /// шаге или «Готово» на последнем. Открыть его заново можно из «Ещё».
    /// </para>
    /// </remarks>
    private void ShowOnboardingIfNeeded(AppSettings settings, AppSettings.ReadResult read)
    {
        // Файл есть, но не прочитался — это не свежая установка. До 30.09
        // такой случай показывал мастер: владелец видел его дважды при
        // настройках, где он давно пройден. Мастер — для тех, у кого файла
        // нет или флаг не стоит; причина — в журнал, чтобы в следующий раз
        // было видно, откуда он взялся.
        if (read == AppSettings.ReadResult.Unreadable)
        {
            Journal.Write("окно", $"настройки не прочитались ({Path.GetFullPath(AppSettings.DefaultPath)}) — мастер первого запуска не показан");
            return;
        }

        if (settings.OnboardingDone)
            return;

        Journal.Write("окно", read == AppSettings.ReadResult.Missing
            ? "мастер первого запуска: файла настроек нет"
            : "мастер первого запуска: в настройках он не пройден");

        ShowOnboarding();
    }

    private void ShowOnboarding()
    {
        var onboarding = new OnboardingView();
        onboarding.Completed += (_, _) =>
        {
            WholeWindow(false);
            var status = new StatusView();
            ShowPage(status);
            Motion.Page(status);
        };

        WholeWindow(true);
        ShowPage(onboarding);
    }

    /// <summary>
    /// Мастер — на всё окно: меню на это время спрятано (макеты владельца 08.11).
    /// </summary>
    /// <remarks>
    /// Новичку меню из пятнадцати пунктов рядом с «Добро пожаловать» — лишнее:
    /// мастер ведёт сам, а выйти из него можно «Пропустить» на первом шаге
    /// или «Готово» на последнем. До 08.11 мастер был обычным разделом,
    /// и из него уходили в любой другой.
    /// </remarks>
    private void WholeWindow(bool on)
    {
        RailBorder.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(SectionArea, on ? 0 : 1);
        Grid.SetColumnSpan(SectionArea, on ? 2 : 1);
    }

    /// <summary>
    /// Открывает мастер первого запуска заново — по кнопке из «Ещё».
    /// </summary>
    /// <remarks>
    /// Отмечает «Главную» выбранной в меню прежде, чем подменить содержимое
    /// мастером: без этого пункт меню продолжал бы показывать «Ещё»
    /// выбранным, хотя видно уже другое, — тот же разнобой, что был бы
    /// у любого раздела, подменённого в обход <c>OnSection</c>.
    /// </remarks>
    public void RestartOnboarding()
    {
        RailStatus.IsChecked = true;
        ShowOnboarding();
    }

    /// <summary>
    /// Крестик прячет окно в трей, а не закрывает программу.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Движки живут отдельным процессом и переживают закрытие окна: закрыв
    /// его по-настоящему, человек остался бы с работающим обходом и без
    /// единого признака этого на экране. Значок в трее и есть такой признак.
    /// </para>
    /// <para>
    /// Сворачивание при этом остаётся обычным — окно уходит на панель задач,
    /// а не в трей. Прятать его и туда, и туда значит отобрать привычное
    /// поведение ради второго способа сделать то же самое.
    /// </para>
    /// </remarks>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // И при уходе в трей, и при выходе: окно из трея потом создаётся
        // заново и берёт место отсюда. Закрытие спрятанного окна через
        // минуту (Release) застаёт то же место — запись не повторится.
        WindowPlacement.Remember(this);

        if (!App.Exiting && !_releasing)
        {
            e.Cancel = true;
            Hide();

            // Через минуту в трее — закрыть по-настоящему (Release, 15.10).
            _release.Start();

            return;
        }

        base.OnClosing(e);
    }

    private const int WmCopyGlobalData = 0x0049;
    private const int WmCopyData = 0x004A;
    private const int WmDropFiles = 0x0233;

    /// <summary>Пропустить сообщение сквозь защиту уровней.</summary>
    private const int MessageAllow = 1;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(
        nint window, int message, int action, nint info);

    /// <summary>
    /// Разрешает ронять файлы из проводника в это окно.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Без этого перетаскивание не работает вовсе, и не по нашей вине: окно
    /// поднято администратором, проводник — нет, а Windows не пропускает
    /// сообщения снизу вверх между уровнями. Со стороны это выглядит так,
    /// будто файл просто не берётся: ни отказа, ни объяснения.
    /// </para>
    /// <para>
    /// Снимается фильтр ровно на три сообщения переноса, а не на все:
    /// открывать окно с полными правами всему подряд ради удобства
    /// не стоит. Отказ не проверяется — перетаскивание удобство, а не
    /// единственный путь: рядом есть кнопка «Открыть папку».
    /// </para>
    /// </remarks>
    private void AllowDropFromExplorer()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;

            foreach (int message in new[] { WmDropFiles, WmCopyData, WmCopyGlobalData })
                ChangeWindowMessageFilterEx(handle, message, MessageAllow, nint.Zero);
        }
        catch (Exception)
        {
            // На системах, где вызова нет, останется кнопка «Открыть папку».
        }
    }

    /// <summary>
    /// Показывает выбранный раздел.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Каждый раз новый объект, а не сохранённый. Разделы читают состояние
    /// системы — движки, подписку, hosts, — и оно меняется, пока окно открыто.
    /// Возвращать сохранённый вид значило бы показывать снимок прошлого
    /// захода, не сказав об этом.
    /// </para>
    /// <para>
    /// Цена известна: замер серверов, начатый в одном разделе, прервётся при
    /// уходе в другой. Это честнее, чем оставлять его гоняться в невидимом
    /// разделе, тратя трафик подписки.
    /// </para>
    /// <para>
    /// Исключение — «Маршруты» (13.10, <see cref="RoutesView.Shared"/>): они
    /// перечитывают всё при каждом показе и обновляют только изменившиеся
    /// карточки, так что снимка прошлого захода не показывают, а сотню карточек
    /// заново на каждый заход строить незачем.
    /// </para>
    /// </remarks>
    private void OnSection(object sender, RoutedEventArgs e)
    {
        // Отрабатывает и при разборе разметки, когда Section ещё не создан:
        // IsChecked="True" у первого пункта поднимает событие раньше времени.
        if (Section is null || sender is not RadioButton { Tag: string name })
            return;

        // Для сторожа подвисаний: к разделу, который открывают, и привязывается
        // задержка — создание раздела и есть частая её причина.
        UiStallWatch.Section = (sender as RadioButton)?.Content as string ?? name;

        // Ушли из мастера в другой раздел — он закрыт, как «Пропустить».
        (Section.Content as OnboardingView)?.Leave();

        _activeModSection = name.StartsWith("mod:", StringComparison.Ordinal) ? name : null;

        // «Маршруты» — своим местом: уход их прячет, а не отцепляет (21.10,
        // RoutesView.Shared). Без анимации (владелец, 28.09): список из сотни
        // строк, и его появление по частям только мешает искать.
        if (name == "routes")
        {
            RoutesView.Shared(RoutesHost);
            Section.Content = null;
            Section.Visibility = Visibility.Collapsed;
            RoutesHost.Visibility = Visibility.Visible;
            return;
        }

        FrameworkElement page;

        if (_activeModSection is not null)
        {
            var modTab = ModRuntime.Current.FindTab(_activeModSection);
            page = modTab is not null
                ? ModRuntime.Current.CreateTabView(modTab)
                : new ModsView();
        }
        else
        {
            page = name switch
            {
                "vpn" => new VpnView(),
                "desync" => new DesyncView(),
                "tgproxy" => new TgProxyView(),
                "check" => new CheckView(),
                "speed" => new SpeedView(),
                "dns" => new DnsView(),
                "hosts" => new HostsView(),
                "watch" => new WatchView(),
                "doctor" => new DoctorView(),
                "look" => new AppearanceView(),
                "mods" => new ModsView(),
                "more" => new MoreView(),
                _ => new StatusView(),
            };
        }

        ShowPage(page);
        Motion.Page(page);
    }

    /// <summary>
    /// Перестраивает вкладки и кнопки активных модов в боковом меню.
    /// Поддерживает вставку в любое место (до или после существующих разделов) и группы внизу.
    /// </summary>
    internal void SyncModTabs(
        IReadOnlyList<RegisteredModTab>? tabsOverride = null,
        IReadOnlyList<RegisteredRailButton>? buttonsOverride = null)
    {
        foreach (var element in _modRailItems)
            Rail.Children.Remove(element);

        _modRailItems.Clear();

        bool compact = RailCompact.GetIsOn(RailBorder);
        var entries = new List<(ModApi.ModTabPlacement? Placement, UIElement Element)>();

        foreach (var tab in tabsOverride ?? ModRuntime.Current.ActiveTabs)
        {
            var item = new RadioButton
            {
                Content = tab.Title,
                Tag = tab.SectionKey,
                ToolTip = compact ? tab.Title : tab.Tooltip,
            };
            item.SetResourceReference(StyleProperty, "RailItem");
            ApplyModIcon(item, tab.Icon);
            RailBadge.SetShown(item, tab.BadgeShown);
            // Ставим IsChecked ДО подписки на Checked, иначе SyncModTabs (например, при SetTabBadge
            // или включении другого мода) заново выстреливал бы OnSection и пересоздавал текущую вкладку.
            if (string.Equals(_activeModSection, tab.SectionKey, StringComparison.Ordinal))
                item.IsChecked = true;

            item.Checked += OnSection;

            entries.Add((tab.Placement, item));
        }

        foreach (var reg in buttonsOverride ?? ModRuntime.Current.ActiveRailButtons)
        {
            var btn = new Button
            {
                Content = reg.Button.Title,
                Tag = $"modbtn:{reg.ModId}:{reg.Button.Id}",
                ToolTip = compact ? reg.Button.Title : reg.Button.Tooltip,
            };
            btn.SetResourceReference(StyleProperty, "RailActionButton");
            ApplyModIcon(btn, reg.Button.Icon);
            var captured = reg;
            btn.Click += (_, _) => ModRuntime.Current.InvokeSafe(captured.ModId, captured.Button.Title, captured.Button.OnClick);

            entries.Add((reg.Button.Placement, btn));
        }

        // 1. Вкладки и кнопки с якорной привязкой к существующему разделу (в т.ч. между встроенными).
        //    Делаем два прохода, чтобы вкладка могла привязываться и к вкладке другого мода.
        var unplaced = new List<(ModApi.ModTabPlacement? Placement, UIElement Element)>();
        var anchored = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.Placement?.AnchorSection))
            .OrderBy(e => e.Placement!.Order)
            .ToList();

        var remaining = anchored;

        for (int pass = 0; pass < 3 && remaining.Count > 0; pass++)
        {
            var nextRemaining = new List<(ModApi.ModTabPlacement? Placement, UIElement Element)>();
            var placedByAnchor = new Dictionary<(string Anchor, ModApi.ModTabPosition Pos), int>();

            foreach (var entry in remaining)
            {
                var p = entry.Placement!;
                var anchor = p.AnchorSection!.Trim();
                int idx = FindRailIndex(anchor);

                if (idx < 0)
                {
                    nextRemaining.Add(entry);
                    continue;
                }

                var key = (anchor.ToLowerInvariant(), p.Position);
                int offset = placedByAnchor.GetValueOrDefault(key, 0);

                // При Before якорь сам сдвигается вправо после каждой вставки перед ним,
                // поэтому следующий элемент перед тем же якорем вставляется ровно в idx,
                // сохраняя порядок Order (1, 2, 3 перед якорем). При After сдвигаем на offset.
                int insertAt = p.Position == ModApi.ModTabPosition.Before
                    ? idx
                    : idx + 1 + offset;

                Rail.Children.Insert(Math.Clamp(insertAt, 0, Rail.Children.Count), entry.Element);
                _modRailItems.Add(entry.Element);
                placedByAnchor[key] = offset + 1;
            }

            if (nextRemaining.Count == remaining.Count)
                break;

            remaining = nextRemaining;
        }

        unplaced.AddRange(remaining);
        unplaced.AddRange(entries.Where(e => string.IsNullOrWhiteSpace(e.Placement?.AnchorSection)));

        // 2. Вкладки и кнопки без якоря — группируются внизу меню (своя группа или «Вкладки модов»).
        foreach (var group in unplaced.GroupBy(
                     e => string.IsNullOrWhiteSpace(e.Placement?.GroupTitle) ? "Вкладки модов" : e.Placement!.GroupTitle!.Trim(),
                     StringComparer.OrdinalIgnoreCase))
        {
            var line = new Border();
            line.SetResourceReference(StyleProperty, "RailGroupLine");
            Rail.Children.Add(line);
            _modRailItems.Add(line);

            var head = new TextBlock { Text = group.Key };
            head.SetResourceReference(StyleProperty, "RailGroup");
            Rail.Children.Add(head);
            _modRailItems.Add(head);

            foreach (var entry in group.OrderBy(e => e.Placement?.Order ?? 0))
            {
                Rail.Children.Add(entry.Element);
                _modRailItems.Add(entry.Element);
            }
        }

        // Если открытая вкладка мода исчезла (мод выключили) — уводим на раздел «Моды».
        if (_activeModSection is not null && ModRuntime.Current.FindTab(_activeModSection) is null)
        {
            _activeModSection = null;
            Open("mods");
        }
    }

    private int FindRailIndex(string tag)
    {
        for (int i = 0; i < Rail.Children.Count; i++)
        {
            if (Rail.Children[i] is FrameworkElement { Tag: string t }
                && string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static void ApplyModIcon(DependencyObject target, ModApi.ModIcon icon)
    {
        switch (icon.Kind)
        {
            case ModApi.ModIconKind.Image when icon.Image is not null:
                MenuIcon.SetImage(target, icon.Image);
                break;
            case ModApi.ModIconKind.Geometry when icon.Geometry is not null:
                MenuIcon.SetShape(target, icon.Geometry);
                break;
            default:
                MenuIcon.SetGlyph(target, icon.Glyph ?? ModRuntime.DefaultModGlyph);
                break;
        }
    }

    /// <summary>Раздел — на место разделов; спрятанные «Маршруты» остаются в окне.</summary>
    private void ShowPage(FrameworkElement page)
    {
        RoutesHost.Visibility = Visibility.Collapsed;
        Section.Visibility = Visibility.Visible;
        Section.Content = page;
    }

    /// <summary>
    /// Место раздела — им же будет страница «Главной»: для миниатюры в редакторе
    /// тем, чтобы она клала картинку на страницу тех же размеров (21.10, «миниатюра врёт»).
    /// </summary>
    /// <remarks>
    /// Размер всей области, а не <c>Section</c>: при открытых «Маршрутах»
    /// <c>Section</c> спрятан (21.10).
    /// </remarks>
    internal Size PageSize => SectionArea.RenderSize;

    /// <summary>
    /// Открывает раздел по имени из <c>Tag</c> пункта меню — для быстрых
    /// действий «Главной».
    /// </summary>
    /// <remarks>
    /// Отмечает пункт меню, а не подменяет содержимое напрямую: переход
    /// идёт тем же <see cref="OnSection"/>, и меню не показывает одно,
    /// когда видно другое.
    /// </remarks>
    public void Open(string section)
    {
        foreach (var item in Rail.Children.OfType<RadioButton>())
        {
            if (item.Tag as string == section)
            {
                item.IsChecked = true;
                return;
            }
        }
    }

    /// <summary>Сколько уведомление висит, прежде чем уйти само.</summary>
    private static readonly TimeSpan ToastLife = TimeSpan.FromSeconds(14);

    private readonly DispatcherTimer _toastTimer = new();

    /// <summary>
    /// Предлагает перезапустить движки — если им есть что перезапускать.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Почти всё, что меняется в окне, вступает в силу перезапуском: маршрут,
    /// пресет, резолвер, сервер. Сказать об этом строкой в глубине раздела
    /// значит не сказать вовсе — её прочитают после того, как решат, что
    /// программа не работает.
    /// </para>
    /// <para>
    /// При остановленных движках уведомление не показывается: перезапускать
    /// нечего, и предложение сделать это было бы предложением без смысла.
    /// </para>
    /// <para>
    /// Само не перезапускает никогда. Движки несут весь трафик машины, и решать
    /// за человека, когда его оборвать, программа не вправе.
    /// </para>
    /// </remarks>
    public void OfferRestart(string what)
    {
        var state = SupervisorState.Load(SupervisorState.DefaultPath);

        if (state is null || !state.IsSupervisorAlive())
            return;

        ToastTitle.Text = what;
        ToastBody.Text = "Движки работают со старой настройкой. Перезапуск оборвёт соединения "
            + "на пару секунд — всё, что качается, придётся начать заново.";

        ToastAct.IsEnabled = true;
        ToastAct.Visibility = Visibility.Visible;
        ToastLater.Content = "Позже";

        // Угасание от прошлого «Позже» снимает сам Motion.Arrive через поколение.
        Toast.Visibility = Visibility.Visible;
        Motion.Arrive(Toast, dy: 16);

        _toastTimer.Stop();
        _toastTimer.Interval = ToastLife;
        _toastTimer.Start();
    }

    private void OnToastLater(object sender, RoutedEventArgs e) => HideToast();

    /// <summary>
    /// Уведомление после обновления — звезда и канал, один раз на версию
    /// и всем (UpdateGreeting, с 08.11).
    /// </summary>
    /// <remarks>
    /// Версия запоминается при каждом запуске, где она сменилась, — и когда
    /// уведомление показано, и когда нет (после мастера первого запуска):
    /// иначе следующий запуск той же версии принял бы её за новую.
    /// </remarks>
    private async void ShowGreetingIfDue()
    {
        try
        {
            // Чтение настроек при старте — в фоне, чтобы Loaded не блокировал UI-поток диском.
            var (due, needsSave, current) = await Task.Run(() =>
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                var ver = UpdateCheck.Current;
                return (UpdateGreeting.Due(settings, ver), settings.LastRunVersion != ver, ver);
            });

            if (!IsLoaded)
                return;

            // Редкую запись LastRunVersion (раз на обновление) делаем на UI-потоке
            // поверх актуального файла, чтобы не затереть настройку, сохранённую окном за время Load.
            if (needsSave)
            {
                var fresh = AppSettings.Load(AppSettings.DefaultPath);
                if (fresh.LastRunVersion != current)
                    UpdateGreeting.Seen(fresh, current).Save(AppSettings.DefaultPath);
            }

            if (!due)
                return;

            // Чуть погодя: при запуске окно и так двигается, и карточка,
            // выехавшая вместе с ним, потерялась бы среди прочего.
            await Task.Delay(TimeSpan.FromSeconds(1.5));

            if (!IsLoaded)
                return;

            GreetingTitle.Text = $"NetZapret обновлён до {current}";
            GreetingToast.Visibility = Visibility.Visible;
            Motion.Arrive(GreetingToast, dy: 16);

            Journal.Write("окно", $"уведомление после обновления до {current}");
        }
        catch (Exception)
        {
            // Не прочиталось или не записалось — без уведомления: программе оно не нужно.
        }
    }

    private void OnGreetingClose(object sender, RoutedEventArgs e) => Motion.Leave(GreetingToast, dy: 10);

    private void OnGreetingStar(object sender, RoutedEventArgs e) => OpenLink(About.Repository);

    private void OnGreetingTelegram(object sender, RoutedEventArgs e) => OpenLink(About.Telegram);

    private void OnGreetingDonate(object sender, RoutedEventArgs e) => OpenLink(About.Support);

    private static void OpenLink(string url) => ShellOpen.Open(url);

    private ProblemNotice? _problemNotice;
    private bool _problemCollecting;

    internal bool IsCollectingProblemReport => _problemCollecting;

    /// <summary>
    /// Показывает внизу справа карточку с описанием возникшей проблемы и кнопкой
    /// «Отправить отчёт» (сразу собирает отчёт и открывает <see cref="ReportSendWindow"/>).
    /// </summary>
    public void OfferProblemReport(ProblemNotice notice)
    {
        if (_problemCollecting)
            return;

        _problemNotice = notice;
        ProblemToastTitle.Text = notice.Title;
        ProblemToastBody.Text = notice.Body;
        ProblemToastSend.Content = "Отправить отчёт";
        ProblemToastSend.IsEnabled = true;
        ProblemToastLater.IsEnabled = true;
        ProblemToastClose.IsEnabled = true;

        ProblemToast.Visibility = Visibility.Visible;
        Motion.Arrive(ProblemToast, dy: 16);
    }

    /// <summary>Прячет карточку о проблеме движков, когда службы восстановились.</summary>
    public void ClearEngineProblemToast()
    {
        if (_problemCollecting || _problemNotice is not { FromEngineState: true }
            || ProblemToast.Visibility != Visibility.Visible)
            return;

        _problemNotice = null;
        Motion.Leave(ProblemToast, dy: 10);
    }

    private void OnProblemToastClose(object sender, RoutedEventArgs e)
    {
        if (_problemCollecting)
            return;

        _problemNotice = null;
        Motion.Leave(ProblemToast, dy: 10);
    }

    private async void OnProblemToastSend(object sender, RoutedEventArgs e)
    {
        try
        {
            await CollectAndSendReportAsync(_problemNotice?.SuggestedDescription);
        }
        catch (Exception ex)
        {
            Journal.Write("отчёт", "ошибка сбора отчёта из уведомления: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// Собирает отчёт и открывает форму отправки разработчику (из карточки
    /// уведомления в окне или по нажатию на уведомление трея).
    /// </summary>
    public async Task CollectAndSendReportAsync(string? suggestedDescription = null)
    {
        if (_problemCollecting)
            return;

        _problemCollecting = true;

        if (ProblemToast.Visibility != Visibility.Visible)
        {
            ProblemToastTitle.Text = "Отчёт для разработчика";
            ProblemToastBody.Text = "Собираю журналы, диагностику и настройки (без ключей и IP)…";
            ProblemToast.Visibility = Visibility.Visible;
            Motion.Arrive(ProblemToast, dy: 16);
        }

        ProblemToastSend.Content = "Собираю отчёт…";
        ProblemToastSend.IsEnabled = false;
        ProblemToastLater.IsEnabled = false;
        ProblemToastClose.IsEnabled = false;

        string outcome;
        try
        {
            outcome = await ReportMaker.MakeAndSendAsync(this, suggestedDescription);
        }
        catch (Exception ex)
        {
            outcome = "Отчёт не собрался: " + ex.GetBaseException().Message;
        }
        finally
        {
            _problemCollecting = false;
        }

        if (!IsLoaded)
            return;

        if (outcome.StartsWith("Отчёт не собрался:", StringComparison.Ordinal))
        {
            ProblemToastBody.Text = outcome;
            ProblemToastSend.Content = "Повторить";
            ProblemToastSend.IsEnabled = true;
            ProblemToastLater.IsEnabled = true;
            ProblemToastClose.IsEnabled = true;
            return;
        }

        _problemNotice = null;
        Motion.Leave(ProblemToast, dy: 10);
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        Motion.Leave(Toast, dy: 10);
    }

    /// <summary>
    /// Останавливает движки и поднимает их заново.
    /// </summary>
    /// <remarks>
    /// Пауза между остановкой и запуском не для красоты: супервизор
    /// освобождает TUN и снимает фильтр не мгновенно, и запуск, начатый
    /// сразу, наткнулся бы на ещё живой адаптер.
    /// </remarks>
    private async void OnToastRestart(object sender, RoutedEventArgs e)
    {
        if (!VanguardGuard.ConfirmRestart())
            return;

        ToastAct.IsEnabled = false;
        ToastTitle.Text = "Перезапускаю движки…";
        _toastTimer.Stop();

        EngineOutcome outcome;
        try
        {
            outcome = await EngineControl.RestartAsync("«Перезапустить» во всплывающем сообщении", CancellationToken.None);
        }
        catch (Exception ex)
        {
            outcome = new EngineOutcome(false, ex.GetBaseException().Message);
        }

        if (!IsLoaded)
            return;

        if (!outcome.Ok)
        {
            ToastTitle.Text = "Перезапустить не вышло";
            ToastBody.Text = outcome.Message;
            ToastAct.IsEnabled = true;

            return;
        }

        // Перезапуск применил настройку, но не к уже открытой вкладке:
        // браузер держит прежние соединения (HTTP/2, QUIC) и прежние ответы
        // DNS, и страница, открытая до перезапуска, ходит старой дорогой.
        // Человек смотрит на неё и решает, что смена маршрута не сработала.
        // Совет из вики Zapret GUI, 27.09.
        ToastTitle.Text = "Движки перезапущены";
        ToastBody.Text = "Уже открытые вкладки ходят по старым соединениям. Чтобы увидеть "
            + "изменение, обновите страницу через Ctrl+F5 или откройте её в окне инкогнито.";
        ToastAct.Visibility = Visibility.Collapsed;
        ToastLater.Content = "Понятно";

        _toastTimer.Interval = ToastLife;
        _toastTimer.Start();
    }

    internal static string Version()
    {
        var version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0]
            ?? "—";

        return Build() is { } build ? $"{version} ({build})" : version;
    }

    /// <summary>
    /// Номер сборки — только у собранного своими руками.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Нужен затем, что версия при разработке не меняется днями, а собирают
    /// по десять раз за вечер: глядя на «0.5.8», не отличить свежую сборку
    /// от той, что осталась с прошлого захода. Отсюда и вопросы вроде
    /// «я пересобрал, а изменилось ли что-нибудь».
    /// </para>
    /// <para>
    /// Файл пишет <c>build.cmd</c> и только он. В поставку номер попасть
    /// не может по построению: <c>pack.cmd</c> собирает архив из свежей
    /// публикации, где этого файла нет, — то есть скрывать его отдельно
    /// не требуется, достаточно не создавать.
    /// </para>
    /// </remarks>
    private static string? Build()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "build-number.txt");

            if (!File.Exists(path))
                return null;

            var number = File.ReadAllText(path).Trim();

            return number.Length is > 0 and < 12 ? number : null;
        }
        catch (Exception)
        {
            // Номер сборки — удобство разработчика. Его отсутствие
            // не повод не показать окно.
            return null;
        }
    }
}

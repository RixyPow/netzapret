using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Profiles;
using NetZapret.Supervisor;
using Application = System.Windows.Application;

namespace NetZapret.Gui;

/// <summary>
/// Значок в трее: состояние обхода и две кнопки к нему.
/// </summary>
/// <remarks>
/// <para>
/// Отвечает на вопрос, ради которого окно чаще всего и открывали, — идёт ли
/// обход, — не открывая окна вовсе. Состояние читается из того же файла,
/// что показывает «Главная», поэтому разойтись им негде.
/// </para>
/// <para>
/// «Выйти» закрывает только интерфейс: движки живут отдельным процессом
/// и переживают закрытие окна. Это сказано прямо в самом пункте — иначе
/// человек уверен, что выключил обход, а тот работает.
/// </para>
/// </remarks>
internal sealed class TrayIcon : IDisposable
{
    /// <summary>Ключ, по которому программа запускается сразу в трей.</summary>
    public const string Switch = "--tray";

    /// <summary>
    /// Сообщение, которым оболочка объявляет, что область уведомлений создана.
    /// </summary>
    /// <remarks>
    /// Рассылается всем окнам верхнего уровня — и при первом создании панели
    /// задач, и после перезапуска проводника.
    /// </remarks>
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string message);

    /// <summary>Пропустить сообщение сквозь защиту уровней (UIPI).</summary>
    private const int MessageAllow = 1;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(
        nint window, int message, int action, nint info);

    private static readonly int TaskbarCreated = RegisterWindowMessage("TaskbarCreated");

    /// <summary>
    /// Окно, слушающее рассылку о создании панели задач.
    /// </summary>
    /// <remarks>
    /// Своё, потому что в режиме <c>--tray</c> никакого другого окна у нас нет
    /// вовсе: программа поднимается значком и живёт без него.
    /// </remarks>
    internal sealed class ShellWatcher : NativeWindow
    {
        private readonly Action _restored;

        public ShellWatcher(Action restored)
        {
            _restored = restored;
            CreateHandle(new CreateParams());

            // Программа работает от администратора, а проводник — нет: без
            // разрешения сквозь UIPI Windows молча отбрасывает TaskbarCreated,
            // и значок не возвращается после перезапуска explorer.exe или
            // позднего старта панели задач (в т. ч. после обновления Windows, 10.12).
            if (TaskbarCreated != 0 && Handle != nint.Zero)
            {
                try
                {
                    ChangeWindowMessageFilterEx(Handle, TaskbarCreated, MessageAllow, nint.Zero);
                }
                catch (Exception)
                {
                    // На системах без этого вызова остаётся прежнее поведение.
                }
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (TaskbarCreated != 0 && m.Msg == TaskbarCreated)
                _restored();

            base.WndProc(ref m);
        }
    }

    private readonly NotifyIcon _icon;
    private TrayMenu? _menu;

    /// <summary>Меню по левой кнопке ждёт, не будет ли это двойным щелчком.</summary>
    private readonly System.Windows.Threading.DispatcherTimer _menuDelay = new();

    /// <summary>Только что был двойной щелчок: следующее отпускание левой — его.</summary>
    private bool _doubled;
    private static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(10);

    private readonly DispatcherTimer _refresh = new() { Interval = IdleInterval };
    private ShellWatcher? _shell;
    private bool _ownsIcon;
    private (System.Windows.Media.Color Top, System.Windows.Media.Color Band, System.Windows.Media.Color Bottom)? _lastIconColors;

    /// <summary>Сколько раз ещё перевыставить значок после запуска.</summary>
    /// <remarks>
    /// Считается вниз по тикам опроса; ноль означает, что попытки исчерпаны
    /// и значок больше не трогаем.
    /// </remarks>
    private int _readds = 2;

    private bool _busy;

    /// <summary>Трей сам гасит движки — «Останавливается…», а не «Работает» до последней секунды.</summary>
    private bool _stopping;

    /// <summary>Значок, пока он жив: через него предлагают перезапуск, когда окна не видно.</summary>
    public static TrayIcon? Current { get; private set; }

    /// <summary>Что предложено уведомлением; <c>null</c> — уведомление не про перезапуск.</summary>
    private string? _offered;

    /// <summary>Страница, которую открывает нажатие на уведомление (<see cref="Notify"/>); <c>null</c> — никакая.</summary>
    private string? _link;

    /// <summary>Проблема, по которой показано уведомление с предложением отправить отчёт.</summary>
    private ProblemNotice? _problemReport;

    public TrayIcon()
    {
        Current = this;

        // Ставим встроенный значок сразу, а перекраску в цвета темы переносим на
        // DispatcherPriority.Loaded: синхронный RenderTargetBitmap до показа MainWindow
        // запускал холодную инициализацию WPF/Direct3D на потоке окна и тормозил старт
        // до 4,2 с (живой supervisor.log, 25.12).
        var (initialIcon, ownsIcon) = OwnIcon();
        _ownsIcon = ownsIcon;
        _lastIconColors = null;

        _icon = new NotifyIcon
        {
            Icon = initialIcon,
            Text = "NetZapret",
            Visible = true,
        };

        // Значок — в цветах эмблемы темы (21.10), и сменилась тема — сменился он.
        Themes.Changed += OnThemeChanged;
        Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, OnThemeChanged);

        // Правой кнопкой — меню сразу. Левой — меню, только если второго
        // щелчка не было за время двойного щелчка системы: прежде меню
        // открывалось на первый щелчок двойного, мигало и пряталось, когда
        // поверх вставало окно (жалоба 10.11 — «моргает меню от дабл клика»).
        // Цена — меню по левой кнопке появляется на полсекунды позже.
        _menuDelay.Interval = TimeSpan.FromMilliseconds(SystemInformation.DoubleClickTime);
        _menuDelay.Tick += (_, _) =>
        {
            _menuDelay.Stop();
            OpenMenu();
        };

        _icon.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
            {
                _menuDelay.Stop();
                OpenMenu();
                return;
            }

            if (e.Button != MouseButtons.Left)
                return;

            // Отпускание после двойного щелчка — его хвост, не новый щелчок.
            if (_doubled)
            {
                _doubled = false;
                return;
            }

            _menuDelay.Stop();
            _menuDelay.Start();
        };

        _icon.DoubleClick += (_, _) =>
        {
            _menuDelay.Stop();
            _doubled = true;
            Show();
        };

        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_problemReport is { } problem)
            {
                _problemReport = null;
                OpenWindowAndReport(problem);
                return;
            }

            if (_link is { } link)
            {
                _link = null;
                OpenLink(link);
                return;
            }

            RestartFromNotice();
        };

        _icon.BalloonTipClosed += (_, _) =>
        {
            _offered = null;
            _link = null;
            _problemReport = null;
        };

        // Оболочка объявляет о создании области уведомлений один раз. Мы
        // запускаемся автозапуском в ту же секунду, что и проводник, и если
        // наше окно появилось позже рассылки, сообщения мы не получим никогда —
        // а повторять добавление значка нечему. Так он и пропадал: при запуске
        // руками виден, при входе в систему нет.
        try
        {
            _shell = new ShellWatcher(Readd);
        }
        catch (Exception)
        {
            // Без наблюдателя значок переживёт всё, кроме перезапуска
            // проводника. Это хуже, чем с ним, но лучше, чем не открыться.
        }

        _refresh.Tick += (_, _) => Update();
        _refresh.Start();

        // При первом запуске значок только что выставлен: не дёргаем синхронно
        // Visible=false/true в конструкторе, повторные выставления пойдут по тикам таймера.
        Update(initial: true);
    }

    /// <summary>
    /// Добавляет значок заново.
    /// </summary>
    /// <remarks>
    /// Через снятие и возврат видимости: это заставляет систему удалить
    /// запись и создать её снова. Просто выставить <c>Visible = true</c>
    /// у уже видимого значка не делает ничего, а нам нужно именно повторное
    /// добавление — первое могло не дойти.
    /// </remarks>
    private void Readd()
    {
        try
        {
            _icon.Visible = false;
            _icon.Visible = true;
        }
        catch (Exception)
        {
            // Значок — удобство. Из-за него не падаем.
        }
    }

    /// <summary>
    /// Значок программы.
    /// </summary>
    /// <remarks>
    /// Берётся из самой программы, а не из файла рядом: поставка — один
    /// исполняемый файл, и класть возле него отдельный .ico значит вернуть
    /// в папку лишнее. Значок вшивается при сборке (Assets\app.ico), так что
    /// новый виден только после build.cmd. Не нашёлся — стандартный значок
    /// приложений Windows: некрасиво, но работает.
    /// </remarks>
    /// <summary>
    /// Эмблема в цветах темы (владелец 21.10: «3 цвета для иконки» у каждой темы);
    /// <c>null</c> — не собралась, тогда вшитый в exe значок.
    /// </summary>
    /// <remarks>
    /// Из .ico со всеми размерами (<see cref="Emblem.Ico"/>) берётся размер
    /// трея этой системы — 20 при масштабе 125 %, — а не уменьшенный большой.
    /// </remarks>
    private static Icon? ThemedIcon(
        (System.Windows.Media.Color Top, System.Windows.Media.Color Band, System.Windows.Media.Color Bottom) colors)
    {
        try
        {
            var size = SystemInformation.SmallIconSize;
            using var ico = new MemoryStream(Emblem.SingleTrayIco(Math.Max(size.Width, size.Height), colors.Top, colors.Band, colors.Bottom));
            return new Icon(ico, size);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void OnThemeChanged()
    {
        if (_disposed)
            return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null)
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;

            if (!dispatcher.CheckAccess())
            {
                try { dispatcher.BeginInvoke(OnThemeChanged); } catch (Exception) { }
                return;
            }
        }

        var colors = Emblem.Current();
        if (_lastIconColors == colors)
            return;

        if (ThemedIcon(colors) is not { } next)
            return;

        var was = _icon.Icon;
        bool owned = _ownsIcon;
        _icon.Icon = next;
        _ownsIcon = true;
        _lastIconColors = colors;

        if (owned)
            was?.Dispose();
    }

    private static (Icon Icon, bool Owned) OwnIcon()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && Icon.ExtractAssociatedIcon(exe) is { } own)
                return (own, true);
        }
        catch (Exception)
        {
            // Значок обязателен: без него в трее остаётся пустое место,
            // и это выглядит как поломка, а не как отсутствие картинки.
        }

        return (SystemIcons.Application, false);
    }

    private string? _subscriptionNotice;
    private string? _lastTip;
    private TrayStatus? _lastStatus;
    private int _updating;
    private int _updateGen;
    private int _quitting;
    private bool _disposed;

    // Кэш файлов состояния и уведомлений по (mtime, size): после того как супервизор
    // перестал переписывать неизменный supervisor.state.json каждые 5 с, трей в простое
    // не перечитывает JSON с диска на каждом тике.
    private readonly object _fileCacheSync = new();
    private DateTime _stateStamp;
    private long _stateLength = -1;
    private SupervisorState? _cachedState;
    private DateTime _noticeStamp;
    private long _noticeLength = -1;
    private SubscriptionRefreshNotice? _cachedNotice;

    private (SupervisorState? State, SubscriptionRefreshNotice? Notice) ReadCachedFiles()
    {
        lock (_fileCacheSync)
        {
            var stateInfo = new FileInfo(SupervisorState.DefaultPath);
            if (!stateInfo.Exists)
            {
                _stateStamp = default;
                _stateLength = -1;
                _cachedState = null;
            }
            else if (stateInfo.LastWriteTimeUtc != _stateStamp || stateInfo.Length != _stateLength)
            {
                _cachedState = SupervisorState.Load(SupervisorState.DefaultPath);
                _stateStamp = stateInfo.LastWriteTimeUtc;
                _stateLength = stateInfo.Length;
            }

            var noticeInfo = new FileInfo(SubscriptionRefreshNotice.DefaultPath);
            if (!noticeInfo.Exists)
            {
                _noticeStamp = default;
                _noticeLength = -1;
                _cachedNotice = null;
            }
            else if (noticeInfo.LastWriteTimeUtc != _noticeStamp || noticeInfo.Length != _noticeLength)
            {
                _cachedNotice = SubscriptionRefreshNotice.Load();
                _noticeStamp = noticeInfo.LastWriteTimeUtc;
                _noticeLength = noticeInfo.Length;
            }

            return (_cachedState, _cachedNotice);
        }
    }

    private async void Update(bool immediate = false, bool initial = false)
    {
        if (_disposed)
            return;

        // Две попытки по первым тикам таймера, и только они.
        //
        // Рассылки от оболочки может не быть вовсе: при входе в систему она
        // уходит раньше, чем мы успеваем завести окно. Узнать, дошёл ли значок,
        // система не даёт — NotifyIcon не отдаёт наружу ответ Shell_NotifyIcon,
        // — поэтому добавляем вслепую и ровно дважды. Больше нельзя: каждое
        // добавление гасит и зажигает значок, и десяток таких подряд человек
        // увидит миганием. В конструкторе (initial) пропускаем: значок только что выставлен.
        if (!initial && _readds > 0)
        {
            _readds--;
            Readd();
        }

        if (!immediate && Interlocked.CompareExchange(ref _updating, 1, 0) != 0)
            return;

        int gen = Interlocked.Increment(ref _updateGen);
        bool busy = _busy;
        bool stopping = _stopping;
        bool menuVisible = _menu is { IsVisible: true };

        var desiredInterval = (menuVisible || busy) ? ActiveInterval : IdleInterval;
        if (_refresh.Interval != desiredInterval)
            _refresh.Interval = desiredInterval;

        try
        {
            var snapshot = await Task.Run(() =>
            {
                var (state, notice) = ReadCachedFiles();
                bool alive = state is not null && state.IsSupervisorAlive();
                var status = TrayStatus.FromState(state, alive, busy, stopping);

                AppSettings? settings = null;
                IReadOnlyList<NetworkProfileSummary>? profiles = null;
                if (menuVisible)
                {
                    try { settings = AppSettings.Load(AppSettings.DefaultPath); }
                    catch (Exception) { }

                    if (NetworkProfileStore.HasStoredProfiles())
                    {
                        try { profiles = NetworkProfileStore.ListSummaries(settings); }
                        catch (Exception) { }
                    }
                }

                return (notice, state, alive, status, settings, profiles);
            });

            // Если пока шёл опрос, уже пришёл более свежий Update (например immediate),
            // старый снимок не должен затирать новое состояние.
            if (_disposed || gen != Volatile.Read(ref _updateGen))
                return;

            if (snapshot.notice is { } notice && notice.Id != _subscriptionNotice
                && snapshot.alive && snapshot.state!.SupervisorProcessId == notice.SupervisorProcessId)
            {
                _subscriptionNotice = notice.Id;
                // Заголовок уведомления Windows режет на 63 знаках — прежний текст
                // в 85 знаков обрывался на полуслове.
                RestartOffer.ShowExternal(
                    key: "ext:vpn:sub-recheck",
                    category: Core.PendingChanges.PendingChangesDiff.CategoryVpn,
                    label: "Подписка перечитана",
                    oldValue: string.Empty,
                    newValue: "серверы в ней сменились",
                    balloonTitle: "Подписка перечитана: серверы в ней сменились");
            }

            if (snapshot.alive && snapshot.state is not null)
            {
                if (ProblemDetector.DetectFromState(snapshot.state, snapshot.alive) is { } problem)
                    ProblemOffer.Notify(problem);
                else if (EngineHealth.AllHealthy(snapshot.state) && !snapshot.state.Services.Any(s => s.DnsDown))
                    ProblemOffer.ClearEngineProblem();
            }

            // Если за время чтения в фоне _busy/_stopping изменились, подмешиваем
            // текущие флаги, чтобы «Останавливается…» не откатывалось назад.
            var status = (_busy == busy && _stopping == stopping)
                ? snapshot.status
                : TrayStatus.FromState(snapshot.state, snapshot.alive, _busy, _stopping);

            _lastStatus = status;

            // Меню перерисовывается, только пока его видно: спрятанному
            // незачем, а открытое обязано показывать живое состояние.
            if (_menu is { IsVisible: true })
                _menu.Render(status, snapshot.settings, snapshot.profiles);

            // Подсказка ограничена шестьюдесятью тремя знаками: Windows режет
            // длиннее молча, поэтому здесь коротко и по делу. Пишем только при
            // смене текста — каждое присваивание шлёт Shell_NotifyIconW в проводник.
            var tip = "NetZapret — " + status.Headline;
            if (tip != _lastTip)
            {
                _lastTip = tip;
                _icon.Text = tip;
            }
        }
        catch (Exception)
        {
            // Фоновый опрос трея не должен ронять окно.
        }
        finally
        {
            if (!immediate)
                Volatile.Write(ref _updating, 0);
        }
    }

    /// <summary>Меню сейчас открывается — второй щелчок ждёт, а не открывает его ещё раз.</summary>
    private bool _opening;

    private void OpenMenu()
    {
        // Show() у окна прокачивает сообщения, пока создаёт его, и щелчок
        // по значку посреди этого входил сюда второй раз — повторный Show()
        // того же окна. Так ли упало у пользователя 02.10, не проверено.
        if (_opening)
            return;

        _opening = true;

        try
        {
            var status = _lastStatus ?? TrayStatus.Read(_busy, _stopping);
            AppSettings? settings = null;
            IReadOnlyList<NetworkProfileSummary>? profiles = null;
            try { settings = NetZapret.Core.AppSettings.Load(NetZapret.Core.AppSettings.DefaultPath); }
            catch (Exception) { }

            if (NetworkProfileStore.HasStoredProfiles())
            {
                try { profiles = NetworkProfileStore.ListSummaries(settings); }
                catch (Exception) { }
            }

            _menu ??= new TrayMenu(Toggle, ChooseMode, Show, Quit, ChooseProfile);
            _menu.Render(status, settings, profiles);

            try
            {
                _menu.PopUp(settings);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                // 02.10, у пользователя 0.11.1: «Корневой элемент Visual для
                // VisualTarget не может иметь родительский элемент» из
                // Window.Show() — окно меню, живущее всё время работы, WPF
                // заново показать отказался, и программа падала целиком.
                // Почему окно так испортилось, не выяснено; меню без
                // состояния, так что его не жалко собрать заново.
                Discard(_menu);

                _menu = new TrayMenu(Toggle, ChooseMode, Show, Quit, ChooseProfile);
                _menu.Render(status, settings, profiles);
                _menu.PopUp(settings);
            }

            // Уточнить состояние в фоне сразу после открытия меню.
            Update(immediate: true);
        }
        finally
        {
            _opening = false;
        }
    }

    private static void Discard(TrayMenu menu)
    {
        try
        {
            menu.Close();
        }
        catch (Exception)
        {
            // Окно и так сломано — закрыть его не обязательно.
        }
    }

    private async void Toggle()
    {
        if (_busy)
            return;

        // Не по одному файлу состояния: он появляется, лишь когда движки
        // подняты, и посреди подъёма трей предлагал запустить второй раз.
        _busy = true;
        _stopping = EngineControl.IsRunning;
        Update(immediate: true);

        try
        {
            if (_stopping)
                await EngineControl.StopAsync("меню трея", CancellationToken.None, unloadDriver: false);
            else
                await EngineControl.StartAsync("меню трея", CancellationToken.None);
        }
        catch (Exception)
        {
            // Разбор — в окне: там есть куда написать причину.
        }
        finally
        {
            _busy = false;
            _stopping = false;
            Update(immediate: true);
        }
    }

    /// <summary>
    /// Режим из меню: записать его и сразу перезапустить движки.
    /// </summary>
    /// <remarks>
    /// Перезапуском, а не просьбой перезапустить: переключатель в трее
    /// и просили (обсуждение №17), чтобы семь шагов через окно свести к одному.
    /// Остановленные движки поднимаются: человек выбрал, как работать сейчас,
    /// а не «запомни на потом». Тот же режим ещё раз — ничего не трогает.
    /// </remarks>
    private async void ChooseMode(NetZapret.Core.Rules.WorkMode mode)
    {
        if (_busy)
            return;

        _busy = true;
        Update(immediate: true);

        try
        {
            var settings = NetZapret.Core.AppSettings.Load(NetZapret.Core.AppSettings.DefaultPath);

            if (NetZapret.Core.Rules.WorkModes.Of(settings.Engines) == mode
                || !NetZapret.Core.Rules.WorkModes.CanChoose(settings, mode))
                return;

            NetZapret.Core.Rules.WorkModes.Choose(settings, mode).Save(NetZapret.Core.AppSettings.DefaultPath);

            var who = $"меню трея: режим «{NetZapret.Core.Rules.WorkModes.Name(mode)}»";

            if (EngineControl.IsRunning)
                await EngineControl.RestartAsync(who, CancellationToken.None);
            else
                await EngineControl.StartAsync(who, CancellationToken.None);
        }
        catch (Exception)
        {
            // Разбор — в окне: там есть куда написать причину.
        }
        finally
        {
            _busy = false;
            Update(immediate: true);
        }
    }

    /// <summary>Переключение профиля сети из меню трея: сохраняет текущий, применяет выбранный и перезапускает работающие движки.</summary>
    private async void ChooseProfile(string profileId)
    {
        if (_busy)
            return;

        _busy = true;
        Update(immediate: true);

        try
        {
            await NetworkProfilesRuntime.SwitchAsync(
                profileId,
                restartEnginesIfRunning: true,
                sourceLabel: "меню трея");
        }
        catch (Exception)
        {
            // Подробности пишутся в журнал; окно покажет причину при открытии.
        }
        finally
        {
            _busy = false;
            Update(immediate: true);
        }
    }

    /// <summary>
    /// Предлагает перезапуск уведомлением Windows: нажатие перезапускает движки.
    /// </summary>
    /// <remarks>
    /// Для того, что выучено в фоне (<see cref="RestartOffer"/>): адреса игры
    /// из «Наблюдения», адреса голоса Discord. Плашка в окне такого не доносила:
    /// окно в трее, человек в игре — плашку не видит никто, а в режиме
    /// <c>--tray</c> окна нет вовсе. Игрок в Rainbow Six (чат 14.10) перезапускал
    /// руками, не зная, что предложение было.
    /// </remarks>
    public void OfferRestart(string what)
    {
        if (_disposed || !EngineControl.IsRunning)
            return;

        _offered = what;
        _link = null;
        _problemReport = null;

        // Заголовок уведомления Windows режет на 63 знаках.
        _icon.ShowBalloonTip(
            15_000,
            what.Length > 63 ? what[..62] + "…" : what,
            "Движки работают со старой настройкой. Нажмите, чтобы перезапустить: "
                + "соединения оборвутся на пару секунд.",
            ToolTipIcon.Info);
    }

    /// <summary>
    /// Уведомление Windows о проблеме, когда окно спрятано или не активно:
    /// нажатие открывает окно, собирает отчёт и открывает форму отправки разработчику.
    /// </summary>
    public void OfferProblemReport(ProblemNotice notice)
    {
        if (_disposed)
            return;

        _offered = null;
        _link = null;
        _problemReport = notice;

        var body = notice.Body.Contains("Нажмите", StringComparison.OrdinalIgnoreCase)
            ? notice.Body
            : $"{notice.Body} Нажмите, чтобы собрать и отправить отчёт.";

        _icon.ShowBalloonTip(
            15_000,
            notice.Title.Length > 63 ? notice.Title[..62] + "…" : notice.Title,
            body.Length > 250 ? body[..249] + "…" : body,
            ToolTipIcon.Warning);
    }

    private static void OpenWindowAndReport(ProblemNotice problem)
    {
        Show();
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var window = Application.Current.Windows.OfType<MainWindow>().FirstOrDefault();
            if (window is not null)
                _ = window.CollectAndSendReportAsync(problem.SuggestedDescription);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Уведомление Windows с делом, а не с перезапуском: нажатие открывает <paramref name="link"/>.
    /// </summary>
    /// <remarks>
    /// Для конца срока подписки (15.10): напоминание должно дойти и тогда, когда
    /// окно в трее, — как предложение перезапуска. Нажатие ведёт на страницу
    /// подписки, если поставщик её назвал: там и продлевают.
    /// </remarks>
    public void Notify(string title, string text, string? link) =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
                return;

            _offered = null;
            _link = link;
            _problemReport = null;

            _icon.ShowBalloonTip(
                15_000,
                title.Length > 63 ? title[..62] + "…" : title,
                text,
                ToolTipIcon.Info);
        });

    private static void OpenLink(string url) => ShellOpen.Open(url);

    private async void RestartFromNotice()
    {
        if (_offered is not { } what || _busy)
            return;

        // До ответа — снять: уведомление об итоге тоже нажимается, и второе
        // нажатие перезапустило бы ещё раз.
        _offered = null;
        _busy = true;
        Update(immediate: true);

        try
        {
            var outcome = await EngineControl.RestartAsync($"уведомление в трее: {what}", CancellationToken.None);

            if (_disposed)
                return;

            _icon.ShowBalloonTip(
                8_000,
                outcome.Ok ? "Движки перезапущены" : "Перезапустить не вышло",
                outcome.Ok
                    ? "Уже открытые соединения ходят по-старому: игру или вкладку перезайдите."
                    : outcome.Message,
                outcome.Ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }
        catch (Exception)
        {
            // Разбор — в окне: там есть куда написать причину.
        }
        finally
        {
            _busy = false;
            Update(immediate: true);
        }
    }

    /// <summary>Показывает окно, создавая его, если программа поднялась в трей.</summary>
    public static void Show()
    {
        var app = Application.Current;
        if (app is null || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
            return;

        app.Dispatcher.Invoke(() =>
        {
            if (App.Exiting)
                return;

            // По типу, а не по MainWindow: в режиме --tray первым окном создаётся
            // меню трея, и WPF сам назначает главным его. Тогда «Открыть окно»
            // показывало бы то же меню.
            var existing = app.Windows.OfType<MainWindow>().FirstOrDefault();
            var window = existing ?? new MainWindow();
            app.MainWindow = window;

            if (existing is null)
            {
                EventHandler? onRendered = null;
                onRendered = (_, _) =>
                {
                    window.ContentRendered -= onRendered;
                    Views.RoutesView.PrepareIfNeeded();
                };
                window.ContentRendered += onRendered;
            }

            // В режиме --tray и после выгрузки окна в трей обои темы не декодировались;
            // догружаем их в фоне при открытии окна.
            _ = Themes.EnsurePendingBackdropLoadedAsync(app.Dispatcher);

            UiStallWatch.NotifyWindowVisible();
            window.Show();

            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;

            window.Activate();
        });
    }

    /// <summary>
    /// Закрывает интерфейс, по просьбе — вместе с движками.
    /// </summary>
    /// <remarks>
    /// Остановка ждётся до конца, а не пускается вдогонку: программа,
    /// закрывшаяся раньше, чем погасли движки, оставила бы супервизор
    /// без присмотра, и следующий запуск упёрся бы в занятый TUN.
    /// </remarks>
    /// <summary>
    /// Выход тем же путём, что в меню трея, — для меню у «Остановить» на «Главной».
    /// </summary>
    /// <remarks>
    /// Значка может не быть (окно запущено без трея) — тогда выход тот же,
    /// только без строки «Останавливаю…» в меню трея.
    /// </remarks>
    private static int _exitingNoTray;

    public static async void Exit(bool stopEngines)
    {
        if (Current is { } tray)
        {
            tray.Quit(stopEngines);
            return;
        }

        if (Interlocked.Exchange(ref _exitingNoTray, 1) != 0)
            return;

        // Ставим Exiting до StopAsync, иначе SyncTelegramProxy после остановки
        // надзора успевает поднять tg-ws-proxy прямо посреди выхода.
        App.Exiting = true;

        if (stopEngines)
        {
            try
            {
                await EngineControl.StopAsync("меню у «Остановить»: выход с остановкой", CancellationToken.None, unloadDriver: true);
            }
            catch (Exception)
            {
                // Как и в трее: выходим всё равно.
            }
        }
        else
        {
            // Если движки уже остановлены ранее кнопкой «Остановить» (без выгрузки Monkey),
            // выгружаем драйвер сейчас на выходе, чтобы папку программы можно было удалить.
            try
            {
                await UnloadDriverIfEnginesStoppedAsync();
            }
            catch (Exception)
            {
                // Как и при остановке движков: выходим в любом случае.
            }
        }

        Application.Current?.Shutdown();
    }

    private async void Quit(bool stopEngines)
    {
        if (Interlocked.Exchange(ref _quitting, 1) != 0)
            return;

        // Выставляем до StopAsync — SyncTelegramProxy проверит флаг и не станет
        // запускать прокси во время выхода.
        App.Exiting = true;

        if (stopEngines)
        {
            _busy = true;
            _stopping = true;
            Update(immediate: true);

            try
            {
                await EngineControl.StopAsync("меню трея: выход с остановкой", CancellationToken.None, unloadDriver: true);
            }
            catch (Exception)
            {
                // Не погасли — выходим всё равно: держать интерфейс открытым
                // ради несостоявшейся остановки незачем, а движки видны
                // в диспетчере задач.
            }
        }
        else
        {
            try
            {
                await UnloadDriverIfEnginesStoppedAsync();
            }
            catch (Exception)
            {
                // Выходим всё равно.
            }
        }

        Application.Current?.Shutdown();
    }

    private static async Task UnloadDriverIfEnginesStoppedAsync()
    {
        if (EngineControl.IsRunning)
            return;

        try
        {
            var result = await Task.Run(() => NetZapret.Zapret.WinDivertDriver.TryUnloadAsync(CancellationToken.None));
            Journal.Write("драйвер", result);
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        _disposed = true;

        if (Current == this)
            Current = null;

        Themes.Changed -= OnThemeChanged;
        _menuDelay.Stop();
        _refresh.Stop();
        _menu?.Close();

        var icon = _icon.Icon;
        bool owned = _ownsIcon;
        _ownsIcon = false;

        // Скрыть до удаления обязательно: иначе значок остаётся висеть
        // в панели до наведения мышью, и программа выглядит незакрытой.
        _icon.Visible = false;
        _icon.Icon = null;
        _icon.Dispose();

        if (owned)
            icon?.Dispose();

        // Окно наблюдателя — тоже окно, и оставленное висеть оно держит
        // процесс живым после того, как всё остальное закрыто.
        _shell?.DestroyHandle();
        _shell = null;
    }
}

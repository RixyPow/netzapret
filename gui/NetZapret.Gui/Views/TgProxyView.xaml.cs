using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetZapret.Core;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Views;

/// <summary>
/// Вкладка «TG Proxy»: прокси для Telegram Desktop (<see cref="TgWsProxy"/>).
/// </summary>
/// <remarks>
/// Выключатель пишет настройку и предлагает перезапуск движков: прокси — служба
/// надзора, и поднимается вместе с ними. Секрет заводится при первом включении
/// и дальше не меняется — иначе Telegram пришлось бы подключать заново.
/// </remarks>
public partial class TgProxyView : UserControl, IConfigRefreshable
{
    void IConfigRefreshable.RefreshFromConfig() => ShowState();
    private bool _seen;
    private bool _wantPulse;
    private string? _lastToneBrush;
    private int _stateGen;
    private CancellationTokenSource? _tuneWork;
    private CancellationTokenSource? _copyFeedbackCts;

    public TgProxyView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Motion.Changed -= OnMotionChanged;
            Motion.Changed += OnMotionChanged;
            _ = ShowStateAsync();
        };
        Unloaded += (_, _) =>
        {
            Motion.Changed -= OnMotionChanged;
            _stateGen++;
            Interlocked.Exchange(ref _tuneWork, null)?.Cancel();
            Interlocked.Exchange(ref _copyFeedbackCts, null)?.Cancel();
        };

        // Мерцание только пока вкладка на экране (и не в свёрнутом/скрытом окне).
        OnScreen.Watch(this, seen =>
        {
            _seen = seen;
            Pulse(_wantPulse && seen);
        });
    }

    private void ShowState() => _ = ShowStateAsync();

    private async Task ShowStateAsync()
    {
        int gen = ++_stateGen;

        try
        {
            // Настройки, адрес в локальной сети, состояние надзора и итог автонастройки
            // читаются одним заходом в фоне: раньше ShowState трижды читал AppSettings,
            // трижды звал LocalAddress() и дёргал IsSupervisorAlive() на потоке окна.
            var snap = await Task.Run(() =>
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                var lan = settings.TelegramProxyLan ? NetZapret.Core.PhysicalNetwork.LocalAddress() : null;
                var look = Describe(settings);
                var tuning = NetZapret.Proxy.TgProxyTune.Load();
                return (settings, lan, look, tuning);
            });

            if (gen != _stateGen || !IsLoaded)
                return;

            ApplyState(snap.settings, snap.lan, snap.look, snap.tuning);
        }
        catch (Exception)
        {
            // Фоновое обновление статуса не должно ронять вкладку.
        }
    }

    private void ApplyState(
        AppSettings settings,
        System.Net.IPAddress? lanAddress,
        Look look,
        NetZapret.Proxy.TgProxyTuning? tuning)
    {
        var port = settings.TelegramProxyPort.ToString(System.Globalization.CultureInfo.InvariantCulture);

        Enabled.IsChecked = settings.TelegramProxy;

        PortText.Text = port;
        AddressText.Text = "127.0.0.1:" + port;
        var link = LinkOf(settings);
        LinkText.Text = link ?? "появится при первом включении";
        LinkText.ToolTip = link;

        bool ready = settings.TelegramProxy && TgWsProxy.IsSecret(settings.TelegramProxySecret);
        ConnectButton.IsEnabled = ready;
        CopyButton.IsEnabled = ready;
        LinkCopy.IsEnabled = ready;

        ShowLook(look);

        Always.IsChecked = settings.TelegramProxyAlways;
        Always.IsEnabled = settings.TelegramProxy;
        AlwaysWord.Text = settings.TelegramProxyAlways ? "вкл." : "выкл.";

        Lan.IsChecked = settings.TelegramProxyLan;
        LanWord.Text = settings.TelegramProxyLan ? "вкл." : "выкл.";
        var lanLink = LanLinkOf(settings, lanAddress);
        LanLinkBox.Visibility = settings.TelegramProxyLan && ready ? Visibility.Visible : Visibility.Collapsed;
        LanLinkText.Text = lanLink ?? "нет сети — не нашёл адрес компьютера в Wi-Fi или по кабелю";
        LanLinkText.ToolTip = lanLink;
        LanLinkCopy.IsEnabled = lanLink is not null;

        if (settings.TelegramProxyLan && lanAddress is not null)
            AddressText.Text += "\nв сети: " + lanAddress + ":" + port;

        int socksPort = TgWsProxy.SocksPort(settings.TelegramProxySocksPort, settings.TelegramProxyPort);
        Socks.IsChecked = settings.TelegramProxySocks;
        SocksWord.Text = settings.TelegramProxySocks ? "вкл." : "выкл.";
        SocksBox.Visibility = settings.TelegramProxySocks ? Visibility.Visible : Visibility.Collapsed;

        var socksLocal = TgWsProxy.SocksAddress(socksPort);
        var socksLan = settings.TelegramProxyLan && lanAddress is not null
            ? TgWsProxy.SocksAddress(socksPort, lanAddress.ToString())
            : null;
        SocksText.Text = socksLan is not null
            ? $"{socksLocal}  ·  в сети: {socksLan}"
            : settings.TelegramProxyLan
                ? $"{socksLocal}  ·  в сети: 0.0.0.0:{socksPort}"
                : socksLocal;
        SocksText.ToolTip = socksLan ?? socksLocal;

        if (settings.TelegramProxySocks)
            AddressText.Text += "\nSOCKS5: " + (socksLan ?? socksLocal);

        TypeText.Text = settings.TelegramProxySocks
            ? "MTProto и SOCKS5 через WebSocket"
            : "MTProto через WebSocket";
        ManualTypeText.Text = settings.TelegramProxySocks
            ? "MTProto + SOCKS5 (WS)"
            : "MTProto (WebSocket)";

        DirectMain.IsChecked = settings.TelegramProxyDirect;
        DirectMainWord.Text = settings.TelegramProxyDirect ? "вкл." : "выкл.";
        DirectOther.IsChecked = settings.TelegramProxyDirectOther;
        DirectOtherWord.Text = settings.TelegramProxyDirectOther ? "вкл." : "выкл.";

        // Автонастройка решает за выключатель DC2 и DC4 — он только показывает её итог.
        AutoTune.IsChecked = settings.TelegramProxyAuto;
        AutoWord.Text = settings.TelegramProxyAuto ? "вкл." : "выкл.";
        DirectMain.IsEnabled = !settings.TelegramProxyAuto;

        if (!_tuning)
        {
            TuneState.Text = tuning is not null && tuning.CfTls != settings.TelegramProxyCfTls
                ? "Режим TLS для Cloudflare изменён — нажмите «Проверить сейчас» или перезапустите прокси."
                : NetZapret.Proxy.TgProxyTune.Describe(tuning);
        }

        if (settings.TelegramProxyAuto && tuning is not null)
        {
            DirectMain.IsChecked = tuning.Direct;
            DirectMainWord.Text = tuning.Direct ? "вкл. по замеру" : "выкл. по замеру";
        }

        _showingRoutes = true;
        var timeout = TgWsProxy.CfTimeout(settings.TelegramProxyCfTimeout).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var items = CfTimeoutChoice.Items.OfType<ComboBoxItem>().ToList();
        CfTimeoutChoice.SelectedItem = items.FirstOrDefault(i => i.Tag as string == timeout) ?? items[^1];

        var cfTlsTag = settings.TelegramProxyCfTls.ToString();
        var cfTlsItems = CfTlsChoice.Items.OfType<ComboBoxItem>().ToList();
        CfTlsChoice.SelectedItem = cfTlsItems.FirstOrDefault(i => i.Tag as string == cfTlsTag) ?? cfTlsItems[0];

        // Поле не трогается, пока человек в нём печатает: показ приходит
        // и по таймеру состояния, и затёр бы недописанный домен.
        if (!WorkerDomains.IsKeyboardFocusWithin)
            WorkerDomains.Text = settings.TelegramProxyWorkerDomains ?? string.Empty;

        _showingRoutes = false;

        // Без десинка прокси молча не работает: его соединения к Telegram
        // и доменам за Cloudflare режет DPI (жалоба пользователя 11.10 —
        // «включаю только его, Telegram не работает, нужен ещё десинк»).
        // Поднимать десинк ради него самим владелец не стал — говорим прямо.
        DesyncWarning.Visibility = settings.TelegramProxy && !settings.NeedsDesync
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private enum Tone { Good, Wait, Bad, Off }

    /// <summary>
    /// Что с прокси: плашка (<paramref name="Word"/>), строка под заголовком
    /// (<paramref name="Line"/>) и плитка «Статус подключения» (<paramref name="Health"/>,
    /// <paramref name="Note"/>).
    /// </summary>
    private sealed record Look(Tone Tone, string Word, string Line, string Health, string Note);

    /// <summary>Что с прокси сейчас — по настройке, наличию файла и состоянию надзора.</summary>
    /// <remarks>
    /// «Работает» — когда прокси слушает порт (так его проверяет и надзор,
    /// <see cref="TgWsProxyService"/>), а не «трафик проходит», как в макете:
    /// доходит ли Telegram, отсюда не видно.
    /// </remarks>
    private static Look Describe(AppSettings settings)
    {
        string address = $"127.0.0.1:{settings.TelegramProxyPort}";

        if (!File.Exists(TgWsProxy.Executable()))
        {
            return new Look(Tone.Bad, "Нет файла", string.Empty,
                "Нет файла прокси", "Его нет в папке программы — переустановите её.");
        }

        if (!settings.TelegramProxy)
        {
            return new Look(Tone.Off, "Выключен", string.Empty,
                "Выключен", string.Empty);
        }

        // Держит окно само (TgWsProxyKeeper) — движки тут ни при чём.
        if (settings.TelegramProxyAlways)
        {
            return TgWsProxyKeeper.Running
                ? new Look(Tone.Good, "Работает", $"{address} · без движков",
                    "Принимает соединения", string.Empty)
                : new Look(Tone.Wait, "Не запущен",
                    "Включён без движков, но порт занят старыми движками — перезапустите их.",
                    "Ждёт порт", string.Empty);
        }

        var state = SupervisorState.Load(SupervisorState.DefaultPath);

        if (state is null || !state.IsSupervisorAlive())
        {
            return new Look(Tone.Off, "Ждёт движков", string.Empty,
                "Ждёт движков", string.Empty);
        }

        var service = state.Services.FirstOrDefault(s => s.Name == TgWsProxyService.ServiceName);

        if (service is null)
        {
            return new Look(Tone.Wait, "Нужен перезапуск", "Движки запущены ещё без прокси — перезапустите их.",
                "Ждёт перезапуска движков", string.Empty);
        }

        string status = EngineHealth.Status(service);
        string line = $"{address} — {status}.";

        return service.Health switch
        {
            ServiceHealth.Healthy => new Look(Tone.Good, "Работает", line, "Принимает соединения", string.Empty),
            ServiceHealth.Degraded => new Look(Tone.Wait, "Не отвечает", line, "Не отвечает", "Процесс жив, порт не слушает."),
            ServiceHealth.Stopped => new Look(Tone.Off, "Остановлен", line, "Остановлен", "Надзор его не держит."),
            _ => new Look(Tone.Bad, "Не работает", line, "Не работает", string.Empty),
        };
    }

    /// <summary>Плашка, строка состояния и плитка — цветами темы, чтобы смена темы их перекрашивала.</summary>
    private void ShowLook(Look look)
    {
        string brush = look.Tone switch
        {
            Tone.Good => "Accent",
            Tone.Wait => "Warn",
            Tone.Bad => "Danger",
            _ => "Muted",
        };

        if (brush != _lastToneBrush)
        {
            _lastToneBrush = brush;
            PillBack.SetResourceReference(Border.BackgroundProperty, brush);
            PillFrame.SetResourceReference(Border.BorderBrushProperty, brush == "Muted" ? "Border" : brush);
            PillGlyph.SetResourceReference(TextBlock.ForegroundProperty, brush);
            PillWord.SetResourceReference(TextBlock.ForegroundProperty, brush == "Muted" ? "Text" : brush);
            HealthDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brush);
            HealthText.SetResourceReference(TextBlock.ForegroundProperty, brush == "Muted" ? "Text" : brush);
        }

        PillGlyph.Text = look.Tone switch
        {
            Tone.Good => "",
            Tone.Wait => "",
            Tone.Bad => "",
            _ => string.Empty,
        };
        PillGlyph.Visibility = PillGlyph.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PillWord.Text = look.Word;

        StateText.Text = look.Line;
        StateText.Visibility = look.Line.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        HealthText.Text = look.Health;
        HealthNote.Text = look.Note;
        HealthNote.Visibility = look.Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Мерцает живое — работает или ждёт; выключенный и сломанный стоят.
        _wantPulse = look.Tone is Tone.Good or Tone.Wait;
        Pulse(_wantPulse && _seen);
    }

    private static (double Speed, System.Windows.Media.Animation.DoubleAnimation Anim)? _pulseCache;

    private static System.Windows.Media.Animation.DoubleAnimation CurrentPulseAnim()
    {
        double speed = Motion.Speed;
        if (_pulseCache is { } cached && cached.Speed == speed)
            return cached.Anim;

        var blink = new System.Windows.Media.Animation.DoubleAnimation(1, 0.25, Motion.ScaleTime(900))
        {
            AutoReverse = true,
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            EasingFunction = Motion.SineInOut,
        };
        System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(blink, 30);
        blink.Freeze();
        _pulseCache = (speed, blink);
        return blink;
    }

    private void OnMotionChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        Pulse(_wantPulse && _seen);
    }

    private bool _pulsing;
    private double _pulseSpeed = -1;

    /// <summary>
    /// Точка статуса мерцает, как точка хода запуска на «Главной» (09.09):
    /// прозрачность от 1 до 0,2 и обратно за 0,8 с.
    /// </summary>
    /// <remarks>
    /// Уже мерцающую не перезапускаем: состояние перечитывается после каждого
    /// щелчка, и мерцание дёргалось бы. 30 кадров — как у движения на «Главной».
    /// </remarks>
    private void Pulse(bool on)
    {
        on &= Motion.Enabled;
        double speed = Motion.Speed;

        if (on == _pulsing && (!on || _pulseSpeed == speed))
            return;

        _pulsing = on;

        if (!on)
        {
            _pulseSpeed = -1;
            HealthDot.BeginAnimation(OpacityProperty, null);
            HealthDot.Opacity = 1;
            return;
        }

        _pulseSpeed = speed;
        HealthDot.BeginAnimation(OpacityProperty, CurrentPulseAnim());
    }

    /// <summary>Пояснение «Когда он нужен» — по кнопке шапки.</summary>
    private void OnHow(object sender, RoutedEventArgs e)
    {
        bool open = HowCard.Visibility != Visibility.Visible;

        HowCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        HowButton.Content = open ? "Скрыть пояснение" : "Как это работает?";
        if (open && IsLoaded)
            Motion.Reveal(HowCard, dy: -6, ms: Motion.RevealMs);
        else
            Motion.Cancel(HowCard);
    }

    /// <summary>Раскрывает или сворачивает блок ручной настройки и текущих параметров прокси.</summary>
    private void OnManualToggle(object sender, RoutedEventArgs e)
    {
        bool open = ManualBody.Visibility != Visibility.Visible;

        ManualBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ManualToggleWord.Text = open ? "Скрыть" : "Показать";
        Chevrons.Turn(ManualChevron, open);
        if (open && IsLoaded)
            Motion.Reveal(ManualBody, dy: -6, ms: Motion.RevealMs);
        else
            Motion.Cancel(ManualBody);
    }

    private bool? _narrow;

    /// <summary>
    /// Узкое окно (~1000 точек вместе с меню, страница ~680): плитки в одну
    /// колонку, подключение и ручная настройка — одна под другой. Втроём
    /// в ряд подписи плиток ломались бы на каждом слове.
    /// </summary>
    private void OnPageSize(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 820;

        if (narrow == _narrow)
            return;

        _narrow = narrow;

        TileGapCol1.Width = narrow ? new GridLength(0) : new GridLength(14);
        TileCol2.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        TileGapCol2.Width = narrow ? new GridLength(0) : new GridLength(14);
        TileCol3.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        TileGapRow1.Height = narrow ? new GridLength(12) : new GridLength(0);
        TileGapRow2.Height = narrow ? new GridLength(12) : new GridLength(0);
        Grid.SetRow(AddressTile, narrow ? 2 : 0);
        Grid.SetColumn(AddressTile, narrow ? 0 : 2);
        Grid.SetColumnSpan(AddressTile, narrow ? 5 : 1);
        Grid.SetRow(TypeTile, narrow ? 4 : 0);
        Grid.SetColumn(TypeTile, narrow ? 0 : 4);
        Grid.SetColumnSpan(TypeTile, narrow ? 5 : 1);
        Grid.SetColumnSpan(HealthTile, narrow ? 5 : 1);

        // Ссылка с секретом — около 80 знаков: в колонке узкого окна от неё
        // оставалось «tg:/…» (снимок 21.10).
        LinkColumn.Width = narrow ? new GridLength(0) : new GridLength(2.8, GridUnitType.Star);
        LinkLine.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetRow(LinkField, narrow ? 1 : 0);
        Grid.SetColumn(LinkField, narrow ? 0 : 4);
        Grid.SetColumnSpan(LinkField, narrow ? 7 : 1);
        LinkField.Margin = narrow ? new Thickness(0, 16, 0, 0) : new Thickness(0);
    }

    /// <summary>
    /// «Держать включённым без движков»: прокси переезжает из надзора движков
    /// в само окно (<see cref="TgWsProxyKeeper"/>) или обратно.
    /// </summary>
    private void OnAlways(object sender, RoutedEventArgs e)
    {
        bool on = Always.IsChecked == true;

        try
        {
            (AppSettings.Load(AppSettings.DefaultPath) with { TelegramProxyAlways = on }).Save(AppSettings.DefaultPath);

            // Окно поднимает свой прокси сразу, если порт свободен; а надзор
            // движков держит или отпускает свой только с перезапуском.
            EngineControl.SyncTelegramProxy();

            bool appliedLive = on && TgWsProxyKeeper.Running;
            Status.Text = appliedLive
                ? "Прокси уже работает без движков."
                : on
                    ? "Прокси будет работать и без движков. Если движки запущены, перезапустите их — тогда прокси перейдёт к программе."
                    : "Прокси снова поднимается вместе с движками — перезапустите их.";

            if (EngineControl.IsRunning && !appliedLive)
                this.Offer(on ? "Прокси Telegram — без движков" : "Прокси Telegram — с движками");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }

        ShowState();

        // Прокси окна поднимается в пуле — строка состояния догонит его через секунду.
        int gen = _stateGen;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500).ConfigureAwait(false);
                var look = Describe(AppSettings.Load(AppSettings.DefaultPath));

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (gen == _stateGen && IsLoaded)
                        ShowLook(look);
                });
            }
            catch (Exception)
            {
                // Отложенное обновление не должно ронять вкладку.
            }
        });
    }

    /// <summary>Выбор показывается, а не делается — события выбора тогда не в счёт.</summary>
    private bool _showingRoutes;

    private void OnDirectMain(object sender, RoutedEventArgs e)
    {
        bool on = DirectMain.IsChecked == true;
        SaveRoutes(s => s with { TelegramProxyDirect = on },
            on ? "DC2 и DC4 — напрямую." : "DC2 и DC4 — только через Cloudflare.");
    }

    private bool _tuning;

    private void OnAutoTune(object sender, RoutedEventArgs e)
    {
        bool on = AutoTune.IsChecked == true;
        SaveRoutes(s => s with { TelegramProxyAuto = on },
            on ? "Автонастройка включена: пути решает замер." : "Автонастройка выключена: пути — по выключателям ниже.");
    }

    /// <summary>Проверка путей сейчас, не дожидаясь запуска прокси; при автонастройке прокси перезапускается.</summary>
    private async void OnTuneNow(object sender, RoutedEventArgs e)
    {
        if (_tuning)
            return;

        using var work = new CancellationTokenSource();
        Interlocked.Exchange(ref _tuneWork, work)?.Cancel();
        var token = work.Token;

        _tuning = true;
        TuneButton.IsEnabled = false;
        TuneState.Text = "Проверяю прямой путь и домены Cloudflare…";

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            await Task.Run(() => NetZapret.Proxy.TgProxyTune.RoutesAsync(settings with { TelegramProxyAuto = true }, token), token);

            if (token.IsCancellationRequested || !IsLoaded)
                return;

            var tuning = NetZapret.Proxy.TgProxyTune.Load();
            var described = NetZapret.Proxy.TgProxyTune.Describe(tuning);
            Journal.Write("TG Proxy", "автонастройка (кнопкой): " + described);

            TuneState.Text = described;

            // Ключи прокси читает при запуске — тем же путём, что смена выключателя.
            if (settings.TelegramProxyAuto)
                SaveRoutes(s => s, "Пути обновлены по замеру.");
        }
        catch (OperationCanceledException)
        {
            // Ушли со вкладки — тихо прекращаем проверку.
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                TuneState.Text = "Проверка не удалась: " + ex.GetBaseException().Message;
        }
        finally
        {
            _tuning = false;

            Interlocked.CompareExchange(ref _tuneWork, null, work);

            if (IsLoaded)
                TuneButton.IsEnabled = true;
        }
    }

    private void OnLan(object sender, RoutedEventArgs e)
    {
        bool on = Lan.IsChecked == true;
        SaveRoutes(s => s with { TelegramProxyLan = on },
            on ? "Прокси доступен из локальной сети." : "Прокси — только для этого компьютера.");
    }

    /// <summary>Ссылка для телефона: тот же секрет, адрес компьютера в домашней сети.</summary>
    private static string? LanLink()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        return LanLinkOf(settings, NetZapret.Core.PhysicalNetwork.LocalAddress());
    }

    private static string? LanLinkOf(AppSettings settings, System.Net.IPAddress? address) =>
        TgWsProxy.IsSecret(settings.TelegramProxySecret) && address is not null
            ? TgWsProxy.Link(settings.TelegramProxyPort, settings.TelegramProxySecret!, address.ToString())
            : null;

    private void OnCopyLan(object sender, RoutedEventArgs e)
    {
        if (LanLink() is { } link)
            Copy(link, "Ссылка для телефона скопирована — отправьте её себе и откройте на телефоне.", sender as Button);
    }

    private void OnSocks(object sender, RoutedEventArgs e)
    {
        bool on = Socks.IsChecked == true;
        var current = AppSettings.Load(AppSettings.DefaultPath);

        if (on && TgWsProxy.SocksProblem(current) is { } problem)
        {
            Socks.IsChecked = false;
            Status.Text = problem;
            ShowState();
            return;
        }

        int port = TgWsProxy.SocksPort(current.TelegramProxySocksPort, current.TelegramProxyPort);
        SaveRoutes(s => s with { TelegramProxySocks = on },
            on
                ? $"Вход SOCKS5 (только Telegram) включён на порту {port}."
                : "Вход SOCKS5 выключен.");
    }

    private void OnCopySocks(object sender, RoutedEventArgs e)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        int port = TgWsProxy.SocksPort(settings.TelegramProxySocksPort, settings.TelegramProxyPort);
        var host = settings.TelegramProxyLan && NetZapret.Core.PhysicalNetwork.LocalAddress() is { } ip
            ? ip.ToString()
            : "127.0.0.1";
        var address = TgWsProxy.SocksAddress(port, host);
        Copy(address, $"Скопировано: {address}.", sender as Button);
    }

    private void OnDirectOther(object sender, RoutedEventArgs e)
    {
        bool on = DirectOther.IsChecked == true;
        SaveRoutes(s => s with { TelegramProxyDirectOther = on },
            on ? "DC1, DC3 и DC5 — напрямую, на пробу." : "DC1, DC3 и DC5 — через Cloudflare.");
    }

    private void OnCfTimeout(object sender, SelectionChangedEventArgs e)
    {
        if (_showingRoutes || CfTimeoutChoice.SelectedItem is not ComboBoxItem { Tag: string tag }
            || !int.TryParse(tag, out var seconds))
        {
            return;
        }

        if (TgWsProxy.CfTimeout(AppSettings.Load(AppSettings.DefaultPath).TelegramProxyCfTimeout) == seconds)
            return;

        SaveRoutes(s => s with { TelegramProxyCfTimeout = seconds }, $"Домен Cloudflare прокси ждёт {seconds} с.");
    }

    private void OnCfTls(object sender, SelectionChangedEventArgs e)
    {
        if (_showingRoutes || CfTlsChoice.SelectedItem is not ComboBoxItem { Tag: string tag }
            || !Enum.TryParse<TgCfTlsMode>(tag, ignoreCase: true, out var mode))
        {
            return;
        }

        if (AppSettings.Load(AppSettings.DefaultPath).TelegramProxyCfTls == mode)
            return;

        SaveRoutes(s => s with { TelegramProxyCfTls = mode }, $"Cloudflare для прокси Telegram: {TgWsProxy.DescribeCfTls(mode)}.");
    }

    private void OnWorkerDomains(object sender, RoutedEventArgs e) => SaveWorkerDomains();

    private void OnWorkerDomainsKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter)
            return;

        e.Handled = true;
        SaveWorkerDomains();
    }

    /// <summary>
    /// Пишет домены воркеров, как их вычистил <see cref="TgWsProxy.WorkerDomains"/>:
    /// в поле остаётся то, что уйдёт прокси, а не то, что вставили.
    /// </summary>
    private void SaveWorkerDomains()
    {
        if (_showingRoutes)
            return;

        var domains = TgWsProxy.WorkerDomains(WorkerDomains.Text);
        var text = string.Join(", ", domains);
        var saved = AppSettings.Load(AppSettings.DefaultPath).TelegramProxyWorkerDomains ?? string.Empty;

        if (text != WorkerDomains.Text.Trim())
            WorkerDomains.Text = text;

        if (text == saved.Trim())
            return;

        SaveRoutes(s => s with { TelegramProxyWorkerDomains = text.Length == 0 ? null : text },
            domains.Count == 0
                ? "Свой воркер убран — только общий список Cloudflare."
                : domains.Count == 1 ? $"Свой воркер: {domains[0]}." : $"Своих воркеров: {domains.Count}.");
    }

    private void OnWorkerGuide(object sender, RoutedEventArgs e) =>
        ShellOpen.Open(TgWsProxy.WorkerGuideUrl, this,
            ex => Status.Text = "Не удалось открыть инструкцию: " + ex.GetBaseException().Message);

    /// <summary>
    /// Пишет пути и применяет их: прокси окна перезапускается сразу, прокси
    /// движков — с их перезапуском.
    /// </summary>
    /// <remarks>
    /// Ключи прокси читает только при запуске: без перезапуска сменённый путь
    /// не действует, а вкладка говорила бы о том, чего нет.
    /// </remarks>
    private void SaveRoutes(Func<AppSettings, AppSettings> change, string done)
    {
        try
        {
            var settings = change(AppSettings.Load(AppSettings.DefaultPath));
            settings.Save(AppSettings.DefaultPath);

            bool byWindow = TgWsProxyKeeper.Running;
            bool byEngines = !byWindow && settings.TelegramProxyWithEngines && EngineControl.IsRunning;

            // Остановка ждёт ухода процесса до 10 с — не на потоке окна.
            if (byWindow)
                _ = Task.Run(() => TgWsProxyKeeper.Restart(settings, enginesHoldIt: false));

            Status.Text = done + (byWindow
                ? " Прокси перезапущен."
                : byEngines ? " Применится после перезапуска движков." : string.Empty);

            if (byEngines)
                this.Offer("Прокси Telegram — пути");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }

        ShowState();
    }

    private void OnEnabled(object sender, RoutedEventArgs e)
    {
        bool on = Enabled.IsChecked == true;

        try
        {
            TgWsProxy.Switch(AppSettings.Load(AppSettings.DefaultPath), on).Save(AppSettings.DefaultPath);

            // Прокси без движков держит окно — включается и гасится сразу.
            EngineControl.SyncTelegramProxy();

            Status.Text = on
                ? "Прокси включён: поднимется после перезапуска движков. Потом — «Подключить Telegram»."
                : "Прокси выключен. Выключите его и в Telegram («Тип подключения» → «Без прокси»), иначе он не подключится.";

            this.Offer(on ? "Прокси Telegram включён" : "Прокси Telegram выключен");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }

        ShowState();
    }

    private static string? LinkOf(AppSettings settings) =>
        TgWsProxy.IsSecret(settings.TelegramProxySecret)
            ? TgWsProxy.Link(settings.TelegramProxyPort, settings.TelegramProxySecret!)
            : null;

    private string? Link() => LinkOf(AppSettings.Load(AppSettings.DefaultPath));

    private void OnConnect(object sender, RoutedEventArgs e)
    {
        if (Link() is not { } link)
            return;

        Status.Text = "Ссылка отправлена Telegram — подтвердите подключение в нём.";

        // Запуск tg:// через ShellExecuteExW — в фоне: по логу сторожа он держал поток окна до 1,8 с.
        ShellOpen.Open(link, this,
            _ => Status.Text = "Telegram не открыл ссылку — скопируйте её и нажмите в «Избранном».");
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (Link() is { } link)
            Copy(link, "Ссылка скопирована.", sender as Button);
    }

    private void OnCopyServer(object sender, RoutedEventArgs e) => Copy("127.0.0.1", "Сервер скопирован.", sender as Button);

    private void OnCopyPort(object sender, RoutedEventArgs e) => Copy(PortText.Text, "Порт скопирован.", sender as Button);

    private async void Copy(string text, string done, Button? source = null)
    {
        try
        {
            Clipboard.SetText(text);
            Status.Text = done;

            if (source is not null)
            {
                var cts = new CancellationTokenSource();
                Interlocked.Exchange(ref _copyFeedbackCts, cts)?.Cancel();

                var original = source.Content;
                bool isGlyph = original is string s && s == "\uE8C8";
                source.Content = isGlyph ? "\uE73E" : "Скопировано";
                try
                {
                    await Task.Delay(2000, cts.Token);
                }
                catch (OperationCanceledException)
                {
                }

                if (IsLoaded)
                    source.Content = original;
            }
        }
        catch (Exception ex)
        {
            Status.Text = "Не скопировалось: " + ex.GetBaseException().Message;
        }
    }
}

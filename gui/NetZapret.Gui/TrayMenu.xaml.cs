using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using NetZapret.Core;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;
using NetZapret.Gui.Mods;
using NetZapret.ModApi;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>Что показать в меню трея — снимок состояния движков.</summary>
/// <param name="Starting">
/// Надзор поднят, а движки ещё не готовы. До 04.10 трей этого не знал:
/// файл состояния появляется, лишь когда движки подняты (до 20 с), и всё
/// это время меню писало «Остановлено» и снова предлагало «Запустить» —
/// владелец нажимал по нескольку раз.
/// </param>
/// <param name="Stopping">Трей сам сейчас гасит движки.</param>
internal sealed record TrayStatus(
    bool Running,
    bool AllHealthy,
    ServiceHealth? Tunnel,
    ServiceHealth? Desync,
    bool Busy,
    bool Starting = false,
    bool Stopping = false)
{
    /// <summary>Сколько после подъёма ждать здоровья движков — как «Главная» (StatusView.StartupPatience).</summary>
    private static readonly TimeSpan StartupPatience = TimeSpan.FromSeconds(90);

    public string Headline =>
        Stopping ? "Останавливается…"
        : Busy && Running ? "Перезапускается…"
        : Starting ? "Запускается…"
        : !Running ? "Остановлено"
        : AllHealthy ? "Работает"
        : Tunnel == ServiceHealth.Degraded ? "Выходы VPN не отвечают" : "Работает с оговорками";

    /// <summary>Из файла состояния надзора — того же, что читает «Главная», — и из живого надзора.</summary>
    public static TrayStatus Read(bool busy, bool stopping = false)
    {
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        bool running = state is not null && state.IsSupervisorAlive();
        return FromState(state, running, busy, stopping);
    }

    /// <summary>Из уже прочитанного состояния надзора — чтобы не дёргать диск и процессы дважды.</summary>
    internal static TrayStatus FromState(SupervisorState? state, bool running, bool busy, bool stopping = false)
    {
        ServiceHealth? Of(string name) => running
            ? state!.Services.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Health
            : null;

        bool healthy = running && EngineHealth.Bypass(state!).All(s => s.Health == ServiceHealth.Healthy);

        // Запуск идёт, пока надзор жив, а состояния нет, — и после, пока
        // движки не прошли проверку, но не дольше, чем ждёт «Главная»:
        // сдавшийся движок — уже не запуск.
        bool starting = !stopping && (running
            ? !healthy
              && EngineHealth.Bypass(state!).All(s => s.Health != ServiceHealth.Faulted)
              && DateTimeOffset.Now - state!.StartedAt < StartupPatience
            : busy || EngineControl.IsRunning);

        return new TrayStatus(running, healthy, Of("sing-box"), Of("winws2"), busy, starting, stopping);
    }

    /// <param name="tunnel">
    /// Это sing-box: у него «не отвечает» почти всегда значит мёртвые выходы
    /// подписки, и так и говорится (26.09), — «с оговорками» не говорило ничего.
    /// </param>
    public static string Describe(ServiceHealth? health, bool tunnel = false) => health switch
    {
        ServiceHealth.Healthy => "работает",
        ServiceHealth.Degraded => tunnel ? "выходы VPN не отвечают" : "не отвечает",
        ServiceHealth.Dead => "упал",
        ServiceHealth.Faulted => "не поднимается",
        ServiceHealth.Stopped => "остановлен",

        // Службы нет в состоянии — её и не поднимали: выключена выключателем
        // на «Главной». «Остановлен» здесь соврал бы, что она была.
        _ => "выключен",
    };
}

/// <summary>
/// Меню значка в трее — карточка в стиле окна.
/// </summary>
/// <remarks>
/// <para>
/// Окно создаётся один раз и прячется, а не закрывается: открывают его часто,
/// а тема, шрифт и масштаб у него и так живые — всё на DynamicResource.
/// </para>
/// <para>
/// Прячется, когда теряет фокус, — как любое меню: щелчок мимо закрывает его.
/// </para>
/// </remarks>
public partial class TrayMenu : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    private readonly Action _toggle;
    private readonly Action<WorkMode> _chooseMode;
    private readonly Action<string>? _chooseProfile;
    private readonly Action _showWindow;
    private readonly Action<bool> _quit;
    private string? _dotKey;
    private string? _tunnelKey;
    private string? _desyncKey;
    private bool? _toggleStopMode;
    private string _renderedProfilesSig = string.Empty;
    private (string ModId, string ModName, string Title, bool IsDanger, ModIcon? Icon, Action OnClick)[] _renderedModItems = [];

    internal TrayMenu(
        Action toggle,
        Action<WorkMode> chooseMode,
        Action showWindow,
        Action<bool> quit,
        Action<string>? chooseProfile = null)
    {
        _toggle = toggle;
        _chooseMode = chooseMode;
        _chooseProfile = chooseProfile;
        _showWindow = showWindow;
        _quit = quit;

        InitializeComponent();

        Version.Text = MainWindow.Version();

        ModeDesyncName.Text = WorkModes.Name(WorkMode.Desync);
        ModeTunnelName.Text = WorkModes.Name(WorkMode.Tunnel);
        ModeRouteName.Text = WorkModes.Name(WorkMode.Route);
    }

    internal void Render(TrayStatus status, AppSettings? settings = null, IReadOnlyList<NetworkProfileSummary>? profiles = null)
    {
        State.Text = status.Headline;

        var dotKey = status.Starting || status.Stopping || status.Busy ? "Warn"
            : !status.Running ? "Faint"
            : status.AllHealthy ? "Accent" : "Warn";

        if (dotKey != _dotKey)
        {
            _dotKey = dotKey;
            Dot.SetResourceReference(Shape.FillProperty, dotKey);
        }

        // До файла состояния движков в нём нет — пока надзор их поднимает,
        // так и говорится, а не «—», как у остановленных.
        Tunnel.Text = status.Running ? TrayStatus.Describe(status.Tunnel, tunnel: true) : status.Starting ? "запускается" : "—";
        Desync.Text = status.Running ? TrayStatus.Describe(status.Desync) : status.Starting ? "запускается" : "—";

        static string HealthKey(bool running, ServiceHealth? health) => !running || health is null ? "Muted"
            : health == ServiceHealth.Degraded ? "Warn"
            : health is ServiceHealth.Dead or ServiceHealth.Faulted ? "Danger"
            : "Muted";

        var tunnelKey = HealthKey(status.Running, status.Tunnel);
        if (tunnelKey != _tunnelKey)
        {
            _tunnelKey = tunnelKey;
            Tunnel.SetResourceReference(TextBlock.ForegroundProperty, tunnelKey);
        }

        var desyncKey = HealthKey(status.Running, status.Desync);
        if (desyncKey != _desyncKey)
        {
            _desyncKey = desyncKey;
            Desync.SetResourceReference(TextBlock.ForegroundProperty, desyncKey);
        }

        // Пока идёт запуск, кнопка — «Остановить», как на «Главной»: второй
        // «Запустить» тут не нужен, а остановить запуск можно.
        bool stopMode = status.Running || status.Starting;
        Toggle.Content = status.Busy
            ? (status.Stopping ? "Останавливаю…" : status.Running ? "Перезапускаю…" : "Запускаю…")
            : stopMode ? "Остановить" : "Запустить";

        // Перевыставляем Style только при смене режима, иначе опрос раз в 2 с
        // пересобирает ControlTemplate кнопки и сбивает hover/press-состояние.
        if (_toggleStopMode != stopMode)
        {
            _toggleStopMode = stopMode;
            Toggle.SetResourceReference(FrameworkElement.StyleProperty, stopMode ? "Ghost" : "Primary");
        }

        Toggle.IsEnabled = !status.Busy;

        ShowModes(status, settings);
        RenderProfiles(status, profiles);
        RenderModItems();
    }

    internal void RenderProfiles(TrayStatus status, IReadOnlyList<NetworkProfileSummary>? profiles)
    {
        if (profiles is null || profiles.Count <= 1)
        {
            if (ProfileSection.Visibility != Visibility.Collapsed)
            {
                ProfileSection.Visibility = Visibility.Collapsed;
                TrayProfiles.Children.Clear();
                _renderedProfilesSig = string.Empty;
            }
            return;
        }

        ProfileSection.Visibility = Visibility.Visible;
        TrayProfiles.IsEnabled = !status.Busy;
        TrayProfiles.ToolTip = status.Running
            ? "Выбор профиля сразу перезапускает движки"
            : "Переключить профиль сети";

        var sig = string.Join("|", profiles.Select(p => $"{p.Id}\u001f{p.Name}\u001f{(p.IsActive ? 1 : 0)}\u001f{p.SummaryText}"));
        if (sig == _renderedProfilesSig && TrayProfiles.Children.Count == profiles.Count)
            return;

        _renderedProfilesSig = sig;
        TrayProfiles.Columns = profiles.Count == 3 ? 3 : 2;
        TrayProfiles.Children.Clear();

        foreach (var profile in profiles)
        {
            var captured = profile;
            var label = new TextBlock
            {
                Text = captured.Name,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var button = new RadioButton
            {
                GroupName = "TrayProfile",
                IsChecked = captured.IsActive,
                Content = label,
                Margin = new Thickness(0, 0, 5, 5),
                ToolTip = string.IsNullOrEmpty(captured.SummaryText)
                    ? captured.Name
                    : $"{captured.Name}\n{captured.SummaryText}",
            };
            button.SetResourceReference(StyleProperty, "ModeSegment");
            button.Click += (_, _) =>
            {
                if (!captured.IsActive)
                    _chooseProfile?.Invoke(captured.Id);
            };

            TrayProfiles.Children.Add(button);
        }
    }

    /// <summary>Добавляет пункты контекстного меню трея, зарегистрированные активными модами.</summary>
    internal void RenderModItems()
    {
        RenderModItems(ModRuntime.Current.ActiveTrayItems);
    }

    internal void RenderModItems(IReadOnlyList<RegisteredTrayItem> items)
    {
        // Render вызывается раз в две секунды по таймеру: не пересобираем дерево
        // кнопок, если список пунктов модов не изменился.
        if (items.Count == _renderedModItems.Length)
        {
            bool same = true;
            for (int i = 0; i < items.Count; i++)
            {
                var reg = items[i];
                var prev = _renderedModItems[i];
                var effectiveIcon = reg.Item.Icon ?? reg.FallbackIcon;
                if (prev.ModId != reg.ModId
                    || prev.ModName != reg.ModName
                    || prev.Title != reg.Item.Title
                    || prev.IsDanger != reg.Item.IsDanger
                    || prev.Icon != effectiveIcon
                    || !ReferenceEquals(prev.OnClick, reg.Item.OnClick))
                {
                    same = false;
                    break;
                }
            }

            if (same)
                return;
        }

        _renderedModItems = items
            .Select(reg => (reg.ModId, reg.ModName, reg.Item.Title, reg.Item.IsDanger, reg.Item.Icon ?? reg.FallbackIcon, reg.Item.OnClick))
            .ToArray();

        ModItems.Children.Clear();

        if (items.Count == 0)
        {
            ModSection.Visibility = Visibility.Collapsed;
            return;
        }

        ModSection.Visibility = Visibility.Visible;

        bool hasAnyIcon = items.Any(reg => (reg.Item.Icon ?? reg.FallbackIcon) is not null);

        foreach (var reg in items)
        {
            var button = new Button
            {
                Margin = new Thickness(-6, 0, -6, 0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                ToolTip = reg.ModName,
            };
            button.SetResourceReference(StyleProperty, "MenuRow");

            if (reg.Item.IsDanger)
                button.SetResourceReference(ForegroundProperty, "Danger");

            var icon = reg.Item.Icon ?? reg.FallbackIcon;
            if (hasAnyIcon)
            {
                // Фиксированная колонка под значок (16×16): векторные щиты, глифы шрифта
                // и пункты без значка стоят ровно по одной вертикальной линии.
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                if (icon is not null)
                {
                    var visual = ModUi.Icon(icon, 13, reg.Item.IsDanger ? "Danger" : "Accent");
                    visual.HorizontalAlignment = HorizontalAlignment.Center;
                    visual.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(visual, 0);
                    row.Children.Add(visual);
                }

                var label = new TextBlock
                {
                    Text = reg.Item.Title,
                    FontSize = 12.5,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                if (reg.Item.IsDanger)
                    label.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
                Grid.SetColumn(label, 1);
                row.Children.Add(label);

                button.Content = row;
            }
            else
            {
                button.Content = reg.Item.Title;
            }

            var captured = reg;
            button.Click += (_, _) =>
            {
                Dismiss();
                ModRuntime.Current.InvokeSafe(captured.ModId, captured.Item.Title, captured.Item.OnClick);
            };

            ModItems.Children.Add(button);
        }
    }

    /// <summary>Выбранный режим — по настройкам, как бы он ни был выбран: здесь, на «Главной» или руками в файле.</summary>
    private void ShowModes(TrayStatus status, AppSettings? loaded)
    {
        AppSettings settings;

        if (loaded is not null)
        {
            settings = loaded;
        }
        else
        {
            try
            {
                settings = AppSettings.Load(AppSettings.DefaultPath);
            }
            catch (Exception)
            {
                Modes.IsEnabled = false;
                ModeNote.Text = "Настройки не прочитались — режим выбирается в окне";
                ModeNote.Visibility = Visibility.Visible;
                return;
            }
        }

        var current = WorkModes.Of(settings.Engines);

        void ApplyMode(System.Windows.Controls.Primitives.ToggleButton button, WorkMode mode)
        {
            button.IsChecked = current == mode;
            button.IsEnabled = current == mode || WorkModes.CanChoose(settings, mode);
        }

        ApplyMode(ModeDesync, WorkMode.Desync);
        ApplyMode(ModeTunnel, WorkMode.Tunnel);
        ApplyMode(ModeRoute, WorkMode.Route);

        Modes.IsEnabled = !status.Busy;
        Modes.ToolTip = status.Running
            ? "Выбор сразу перезапускает движки"
            : "Выбор сразу запускает движки";

        ModeNote.Text = !settings.HasTunnelExit
            ? "«Туннелю» нужна подписка или WARP на вкладке VPN"
            : string.Empty;
        ModeNote.Visibility = ModeNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnMode(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse<WorkMode>(tag, out var mode))
            _chooseMode(mode);
    }

    /// <summary>Показывает меню у указателя, в пределах рабочей области его экрана.</summary>
    internal void PopUp(AppSettings? loaded = null)
    {
        // Размер — до показа: снимок под меню снимается раньше, чем меню
        // его закроет, а для снимка надо знать, где оно встанет.
        var content = (FrameworkElement)Content;
        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = content.DesiredSize;

        var cursor = System.Windows.Forms.Cursor.Position;
        var area = System.Windows.Forms.Screen.FromPoint(cursor).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);

        // Точки экрана — в единицы WPF: на 150 % масштаба Windows это разное.
        double x = cursor.X / dpi.DpiScaleX;
        double y = cursor.Y / dpi.DpiScaleY;
        double left = area.Left / dpi.DpiScaleX;
        double top = area.Top / dpi.DpiScaleY;
        double right = area.Right / dpi.DpiScaleX;
        double bottom = area.Bottom / dpi.DpiScaleY;

        // Правым нижним углом к указателю — трей обычно внизу справа, — но
        // не за пределы рабочей области: панель задач бывает и слева, и сверху.
        Left = Math.Clamp(x - size.Width, left, Math.Max(left, right - size.Width));
        Top = Math.Clamp(y - size.Height, top, Math.Max(top, bottom - size.Height));

        // Вид — по настройкам «Меню в трее» в оформлении, читаются при каждом
        // открытии: сохранить там и есть применить здесь. Если файл настроек
        // временно занят или повреждён — открываем меню с видом по умолчанию.
        AppSettings settings;
        if (loaded is not null)
        {
            settings = loaded;
        }
        else
        {
            try
            {
                settings = AppSettings.Load(AppSettings.DefaultPath);
            }
            catch (Exception)
            {
                settings = new AppSettings();
            }
        }
        var margin = Card.Margin;

        var backdrop = settings.TrayBlur
            ? Blurred(
                (int)Math.Round((Left + margin.Left) * dpi.DpiScaleX),
                (int)Math.Round((Top + margin.Top) * dpi.DpiScaleY),
                (int)Math.Round((size.Width - margin.Left - margin.Right) * dpi.DpiScaleX),
                (int)Math.Round((size.Height - margin.Top - margin.Bottom) * dpi.DpiScaleY))
            : null;

        // Размытие просили, а снимок не вышел — сплошная карточка, а не
        // прозрачная: прозрачности человек не выбирал.
        double density = settings.TrayBlur && backdrop is null
            ? 1
            : Math.Clamp(settings.TrayDensity, 0, 100) / 100.0;

        Card.Background = backdrop ?? (Brush)Brushes.Transparent;
        Plate.Background = Tint(density);

        UiStallWatch.NotifyWindowVisible();
        Show();
        Activate();
        Motion.PopupOpen(Card, CardSlide, fromY: 8, ms: 150);
    }

    /// <summary>
    /// Оттенок темы под текстом меню заданной плотности.
    /// </summary>
    /// <remarks>
    /// Цвет карточки берётся без его собственной прозрачности: у тем со стеклом
    /// она своя, и плотность тогда значила бы разное в разных темах.
    /// </remarks>
    private Brush Tint(double density)
    {
        var surface = TryFindResource("SurfaceColor") is Color c ? c : Colors.Black;
        var brush = new SolidColorBrush(Color.FromRgb(surface.R, surface.G, surface.B)) { Opacity = density };
        brush.Freeze();
        return brush;
    }

    /// <summary>Радиус размытия в точках экрана — как у стекла под карточками окна.</summary>
    private const double BlurRadius = 28;

    /// <summary>
    /// Размытый снимок участка экрана — подложка карточки.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Снимок, а не живое размытие. Системное размытие Windows — подложка DWM
    /// и политика акцента — под этим окном рисовало сплошной тёмный слой:
    /// снято 24.09 поверх ярких полос, в трёх вариантах окна. Меню живёт
    /// секунды и прячется при щелчке мимо, так что снимка на это время
    /// хватает, и на Windows 10 он работает так же.
    /// </para>
    /// <para>
    /// Снимается шире карточки на радиус и обрезается после размытия: края
    /// размытия иначе тянут к прозрачному и дают тёмную рамку — ровно так
    /// сделано и у стекла в окне (Themes.RenderLayer). У края экрана запас
    /// берётся, сколько есть: за краем снимать нечего.
    /// </para>
    /// </remarks>
    private static ImageBrush? Blurred(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
            return null;

        try
        {
            var screen = System.Windows.Forms.SystemInformation.VirtualScreen;
            int pad = (int)Math.Ceiling(BlurRadius * 1.5);

            int left = Math.Max(screen.Left, x - pad);
            int top = Math.Max(screen.Top, y - pad);
            int right = Math.Min(screen.Right, x + width + pad);
            int bottom = Math.Min(screen.Bottom, y + height + pad);

            if (right - left < width || bottom - top < height)
                return null;

            using var shot = new System.Drawing.Bitmap(right - left, bottom - top);

            using (var graphics = System.Drawing.Graphics.FromImage(shot))
                graphics.CopyFromScreen(left, top, 0, 0, shot.Size);

            var handle = shot.GetHbitmap();
            BitmapSource source;

            try
            {
                source = Imaging.CreateBitmapSourceFromHBitmap(
                    handle, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            }
            finally
            {
                DeleteObject(handle);
            }

            // Размытие в RenderTargetBitmap идёт программно на CPU: уменьшение вдвое
            // (с пропорциональным радиусом, как в Themes.RenderLayer) ускоряет открытие
            // меню трея в несколько раз при неотличимом матовом стекле.
            const double blurScale = 0.5;
            int scaledW = Math.Max(1, (int)Math.Round(shot.Width * blurScale));
            int scaledH = Math.Max(1, (int)Math.Round(shot.Height * blurScale));

            var image = new Image
            {
                Source = source,
                Width = scaledW,
                Height = scaledH,
                Stretch = Stretch.Fill,
                Effect = new BlurEffect
                {
                    Radius = BlurRadius * blurScale,
                    KernelType = KernelType.Gaussian,
                    RenderingBias = RenderingBias.Performance,
                },
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.LowQuality);

            var whole = new Size(scaledW, scaledH);
            image.Measure(whole);
            image.Arrange(new Rect(whole));

            var rendered = new RenderTargetBitmap(scaledW, scaledH, 96, 96, PixelFormats.Pbgra32);
            rendered.Render(image);

            int cropX = Math.Clamp((int)Math.Round((x - left) * blurScale), 0, Math.Max(0, scaledW - 1));
            int cropY = Math.Clamp((int)Math.Round((y - top) * blurScale), 0, Math.Max(0, scaledH - 1));
            int cropW = Math.Clamp((int)Math.Round(width * blurScale), 1, scaledW - cropX);
            int cropH = Math.Clamp((int)Math.Round(height * blurScale), 1, scaledH - cropY);

            var cropped = new CroppedBitmap(rendered, new Int32Rect(cropX, cropY, cropW, cropH));
            cropped.Freeze();

            var brush = new ImageBrush(cropped) { Stretch = Stretch.Fill };
            brush.Freeze();
            return brush;
        }
        catch (Exception)
        {
            // Снимок — украшение. Не вышел — карточка будет сплошной.
            return null;
        }
    }

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    private void Dismiss()
    {
        // Освобождаем размытый снимок экрана и снимаем незавершённую анимацию появления.
        Motion.Cancel(Card);
        CardSlide.Y = 0;
        Card.Background = null;
        Hide();
    }

    private void OnDeactivated(object? sender, EventArgs e) => Dismiss();

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            Dismiss();
    }

    private void OnToggle(object sender, RoutedEventArgs e) => _toggle();

    private void OnShowWindow(object sender, RoutedEventArgs e)
    {
        Dismiss();
        _showWindow();
    }

    private void OnQuitKeep(object sender, RoutedEventArgs e)
    {
        Dismiss();
        _quit(false);
    }

    private void OnQuitStop(object sender, RoutedEventArgs e)
    {
        // Не прячется: пока гаснут движки, человек видит «Останавливаю…».
        _quit(true);
    }
}

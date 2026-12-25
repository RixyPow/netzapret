using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NetZapret.Gui;

/// <summary>
/// Матовое стекло: карточка показывает под собой размытый фон темы.
/// </summary>
/// <remarks>
/// <para>
/// Решение владельца 23.09: фон чёткий, размыт он только под карточками
/// и меню. Размывать на лету при каждой перерисовке WPF не тянет, поэтому
/// размытая копия фона считается один раз при применении темы
/// (<see cref="Themes"/>), а каждая карточка берёт из неё кусок ровно под
/// собой: кисть с той же укладкой, что у фона, сдвинутая на место карточки
/// в окне. Двигается карточка — при прокрутке, смене размера окна —
/// сдвигается и кисть.
/// </para>
/// <para>
/// Все активные стеклянные карточки главного окна обслуживаются одной общей
/// подпиской на <c>Root.LayoutUpdated</c> (вместо сотни отдельных обработчиков)
/// и полностью пропускают обход, когда окно скрыто или свёрнуто.
/// </para>
/// </remarks>
public static class Glass
{
    public static readonly DependencyProperty IsOnProperty = DependencyProperty.RegisterAttached(
        "IsOn", typeof(bool), typeof(Glass), new PropertyMetadata(false, OnIsOnChanged));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(GlassState), typeof(Glass));

    public static bool GetIsOn(DependencyObject element) => (bool)element.GetValue(IsOnProperty);

    public static void SetIsOn(DependencyObject element, bool value) => element.SetValue(IsOnProperty, value);

    /// <summary>Размытая копия фона; <c>null</c> — стекла нет, карточки обычные.</summary>
    public static ImageSource? Image { get; private set; }

    /// <summary>Укладка той копии — та же, что у фона.</summary>
    public static Stretch Stretch { get; private set; } = Stretch.UniformToFill;

    /// <summary>Режим замощения для тем с укладкой «плиткой».</summary>
    public static TileMode TileMode { get; private set; } = TileMode.None;

    private static FrameworkElement? _root;
    private static Window? _rootWindow;
    private static bool _rootSubscribed;
    private static readonly List<GlassState> ActiveStates = [];

    /// <summary>Слой, на котором лежит фон: от него считается место карточки.</summary>
    public static FrameworkElement? Root
    {
        get => _root;
        set
        {
            if (ReferenceEquals(_root, value))
                return;

            SetRootTracking(false);
            _root = value;
            _rootWindow = value is not null && value.CheckAccess() ? Window.GetWindow(value) : null;
            SyncRootTracking();
        }
    }

    private static event Action? Changed;

    /// <summary>Новая тема — новое стекло или его отсутствие.</summary>
    public static void Set(ImageSource? image, Stretch stretch, TileMode tileMode = TileMode.None)
    {
        Image = image;
        Stretch = stretch;
        TileMode = tileMode;
        Changed?.Invoke();
        SyncRootTracking();
    }

    private static void RegisterActive(GlassState state)
    {
        if (!ActiveStates.Contains(state))
            ActiveStates.Add(state);

        SyncRootTracking();
    }

    private static void UnregisterActive(GlassState state)
    {
        ActiveStates.Remove(state);
        SyncRootTracking();
    }

    private static void SyncRootTracking()
    {
        bool need = _root is not null && Image is not null && ActiveStates.Count > 0;
        SetRootTracking(need);
    }

    private static void SetRootTracking(bool on)
    {
        if (on == _rootSubscribed)
            return;

        if (_root is null)
        {
            _rootSubscribed = false;
            return;
        }

        if (!_root.CheckAccess())
        {
            if (!on)
                _rootSubscribed = false;
            return;
        }

        if (on)
        {
            _root.LayoutUpdated += OnRootLayout;
            _rootSubscribed = true;
        }
        else
        {
            _root.LayoutUpdated -= OnRootLayout;
            _rootSubscribed = false;
        }
    }

    private static void OnRootLayout(object? sender, EventArgs e)
    {
        var root = _root;
        if (root is null || Image is null || ActiveStates.Count == 0 || !root.IsVisible)
            return;

        _rootWindow ??= Window.GetWindow(root);
        if (_rootWindow is { WindowState: WindowState.Minimized })
            return;

        double rootW = root.ActualWidth;
        double rootH = root.ActualHeight;
        if (rootW <= 0 || rootH <= 0)
            return;

        for (int i = ActiveStates.Count - 1; i >= 0; i--)
            ActiveStates[i].UpdateViewport(root, rootW, rootH);
    }

    private static void OnIsOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border border)
            return;

        if ((bool)e.NewValue)
        {
            var state = new GlassState(border);
            border.SetValue(StateProperty, state);
            border.Loaded += state.Attach;
            border.Unloaded += state.Detach;

            if (border.IsLoaded)
                state.Attach(border, new RoutedEventArgs());
        }
        else if (border.GetValue(StateProperty) is GlassState state)
        {
            state.Detach(border, new RoutedEventArgs());
            border.Loaded -= state.Attach;
            border.Unloaded -= state.Detach;
            border.ClearValue(StateProperty);
        }
    }

    private sealed class GlassState(Border border)
    {
        private ImageBrush? _brush;
        private object? _own = DependencyProperty.UnsetValue;
        private bool _attached;
        private Rect _last = Rect.Empty;
        private bool _tracking;

        public void Attach(object sender, RoutedEventArgs e)
        {
            if (_attached)
                return;

            _attached = true;
            Changed += Refresh;
            border.IsVisibleChanged += OnVisibleChanged;
            Refresh();
        }

        public void Detach(object sender, RoutedEventArgs e)
        {
            if (!_attached)
                return;

            _attached = false;
            Changed -= Refresh;
            border.IsVisibleChanged -= OnVisibleChanged;
            Track(false);
            Restore();
        }

        private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!_attached)
                return;

            var root = _root;
            bool active = border.IsVisible && Image is not null && root is not null
                && root.Dispatcher == border.Dispatcher && root.IsAncestorOf(border);
            Track(active);

            if (active && _brush is not null && root is not null && root.ActualWidth > 0 && root.ActualHeight > 0)
                UpdateViewport(root, root.ActualWidth, root.ActualHeight);
        }

        private void Track(bool on)
        {
            if (on == _tracking)
                return;

            _tracking = on;

            if (on)
                RegisterActive(this);
            else
                UnregisterActive(this);
        }

        private void Refresh()
        {
            if (border.Dispatcher.HasShutdownStarted || border.Dispatcher.HasShutdownFinished)
            {
                _attached = false;
                Changed -= Refresh;
                border.IsVisibleChanged -= OnVisibleChanged;
                Track(false);
                return;
            }

            if (!border.CheckAccess())
                return;

            var root = _root;
            // Вторичные окна (редактор тем, настройки, подбор пинов и т. п.) не лежат
            // внутри Root главного окна: без проверки IsAncestorOf кисть стекла
            // оставалась с дефолтным 1×1 Viewport и портила фон их карточек.
            if (Image is null || root is null || root.Dispatcher != border.Dispatcher || !root.IsAncestorOf(border))
            {
                Track(false);
                Restore();
                return;
            }

            if (_brush is null)
                _own = border.ReadLocalValue(Border.BackgroundProperty);

            _brush = new ImageBrush(Image)
            {
                Stretch = Stretch,
                TileMode = TileMode,
                ViewportUnits = BrushMappingMode.Absolute,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center,
            };

            _last = Rect.Empty;
            border.Background = _brush;
            Track(border.IsVisible);

            if (border.IsVisible && root.ActualWidth > 0 && root.ActualHeight > 0)
                UpdateViewport(root, root.ActualWidth, root.ActualHeight);
        }

        /// <summary>Сдвигает кисть так, чтобы кусок стекла совпал с фоном под карточкой.</summary>
        public void UpdateViewport(FrameworkElement root, double rootW, double rootH)
        {
            if (_brush is null || !border.IsVisible || root.Dispatcher != border.Dispatcher)
                return;

            Point at;

            try
            {
                // TransformToAncestor сам проверяет предка за один проход по дереву
                // (отдельный Root.IsAncestorOf вдвое увеличивал обход на каждом LayoutUpdated).
                at = border.TransformToAncestor(root).Transform(new Point(0, 0));
            }
            catch (InvalidOperationException)
            {
                return;
            }

            // Карточка далеко за пределами видимой области окна — не дёргаем
            // ImageBrush.Viewport (и MIL-перерисовку) на каждом кадре прокрутки.
            // Запас в 48 точек гарантирует, что карточка обновит кисть ещё до входа в кадр.
            const double margin = 48;
            if (at.Y + border.ActualHeight < -margin || at.Y > rootH + margin
                || at.X + border.ActualWidth < -margin || at.X > rootW + margin)
                return;

            var rect = TileMode == TileMode.Tile && Image is not null && Image.Width > 0 && Image.Height > 0
                ? new Rect(-at.X, -at.Y, Image.Width, Image.Height)
                : new Rect(-at.X, -at.Y, rootW, rootH);

            // LayoutUpdated зовётся на любую перекладку окна; кисть
            // трогаем, только когда карточка и правда сдвинулась.
            if (rect == _last)
                return;

            _last = rect;
            _brush.Viewport = rect;
        }

        private void Restore()
        {
            if (_brush is null)
                return;

            _brush = null;
            var own = _own;
            _own = DependencyProperty.UnsetValue;

            // Фон карточек и меню задан стилем, и сброс возвращает к нему;
            // собственную кисть или локальную ссылку DynamicResource элемента возвращаем на место.
            if (own == DependencyProperty.UnsetValue)
                border.ClearValue(Border.BackgroundProperty);
            else if (own is Brush brush)
                border.Background = brush;
            else
                border.SetValue(Border.BackgroundProperty, own);
        }
    }
}

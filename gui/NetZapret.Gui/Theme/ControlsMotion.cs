using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace NetZapret.Gui;

/// <summary>
/// Лёгкие GPU-анимации для общих стилей <c>Theme/Controls.xaml</c>:
/// плавный ползунок тумблера (<c>Switch</c>), поворот стрелки и проявление
/// <c>GroupExpander</c>, появление активной полосы пункта меню (<c>RailItem</c>).
/// </summary>
/// <remarks>
/// Анимации включаются только при <see cref="Motion.Enabled"/> и на уже загруженном
/// элементе, используют <see cref="FillBehavior.Stop"/> (не оставляя часов WPF в памяти)
/// и подавляются при смене <c>DataContext</c> в виртуализированных списках.
/// Базовые конечные значения задаются привязкой к <c>IsChecked</c> через
/// <see cref="SwitchKnobX"/> и <see cref="ChevronAngle"/>, поэтому офлайн-рендер
/// и выключенные анимации всегда рисуют точное состояние без кода.
/// </remarks>
public static class ControlsMotion
{
    /// <summary>Ход кружка внутри <c>Switch</c>: дорожка 42 − 2×1.5 рамки − 18 кружок − 2×2 поля = 17.</summary>
    internal const double SwitchKnobTravel = 17.0;

    /// <summary>Конвертер <c>IsChecked</c> -> координата X ползунка <c>Switch</c> (0 или 17).</summary>
    public static IValueConverter SwitchKnobX { get; } = new BoolToDoubleConverter(SwitchKnobTravel);

    /// <summary>Конвертер <c>IsChecked</c> -> угол стрелки <c>GroupExpander</c> (0° или 90°).</summary>
    public static IValueConverter ChevronAngle { get; } = new BoolToDoubleConverter(Chevrons.Open);

    /// <summary>Конвертер <c>IsDropDownOpen</c> -> угол стрелки <c>ComboBox</c> (0° или 180°).</summary>
    public static IValueConverter DropDownAngle { get; } = new BoolToDoubleConverter(180.0);

    private sealed class BoolToDoubleConverter(double whenTrue) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is true ? whenTrue : 0.0;

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            Binding.DoNothing;
    }

    private const int SwitchDurationMs = 160;
    private const int ExpanderDurationMs = 170;
    private const int ComboArrowDurationMs = 160;

    private sealed record AnimSet(
        double Speed,
        int SwitchMs,
        Duration SwitchDuration,
        int ExpanderMs,
        Duration ExpanderDuration,
        int ComboMs,
        Duration ComboArrowDuration,
        DoubleAnimation SwitchToOn,
        DoubleAnimation SwitchToOff,
        DoubleAnimation ExpanderOpen,
        DoubleAnimation ExpanderClose,
        DoubleAnimation ComboOpen,
        DoubleAnimation ComboClose,
        DoubleAnimation RailMark,
        DoubleAnimation CheckPop,
        DoubleAnimation SegmentFade,
        DoubleAnimation HoverIn,
        DoubleAnimation HoverOut);

    private static AnimSet? _anims;

    private static AnimSet CurrentAnims()
    {
        double speed = Motion.Speed;
        var cached = _anims;
        if (cached is not null && cached.Speed == speed)
            return cached;

        int switchMs = Motion.ScaleMs(SwitchDurationMs);
        var switchDur = new Duration(TimeSpan.FromMilliseconds(switchMs));
        int expanderMs = Motion.ScaleMs(ExpanderDurationMs);
        var expanderDur = new Duration(TimeSpan.FromMilliseconds(expanderMs));
        int comboMs = Motion.ScaleMs(ComboArrowDurationMs);
        var comboDur = new Duration(TimeSpan.FromMilliseconds(comboMs));

        var built = new AnimSet(
            speed,
            switchMs,
            switchDur,
            expanderMs,
            expanderDur,
            comboMs,
            comboDur,
            Freeze(new DoubleAnimation(0.0, SwitchKnobTravel, switchDur) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }),
            Freeze(new DoubleAnimation(SwitchKnobTravel, 0.0, switchDur) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }),
            Freeze(new DoubleAnimation(Chevrons.Shut, Chevrons.Open, expanderDur) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }),
            Freeze(new DoubleAnimation(Chevrons.Open, Chevrons.Shut, expanderDur) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }),
            Freeze(new DoubleAnimation(0.0, 180.0, comboDur) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }),
            Freeze(new DoubleAnimation(180.0, 0.0, comboDur) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }),
            Freeze(new DoubleAnimation(0.3, 1.0, Motion.ScaleDuration(175)) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }),
            Freeze(new DoubleAnimation(0.55, 1.0, Motion.ScaleDuration(140)) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }),
            Freeze(new DoubleAnimation(0.25, 1.0, Motion.ScaleDuration(150)) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }),
            Freeze(new DoubleAnimation(0.0, 1.0, Motion.ScaleDuration(95)) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }),
            Freeze(new DoubleAnimation(1.0, 0.0, Motion.ScaleDuration(110)) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }));

        _anims = built;
        return built;
    }

    // --- SmoothHover (GPU Opacity на подложке HoverBg без потери ClearType) --

    public static readonly DependencyProperty SmoothHoverProperty = DependencyProperty.RegisterAttached(
        "SmoothHover", typeof(bool), typeof(ControlsMotion), new PropertyMetadata(false, OnSmoothHoverChanged));

    public static bool GetSmoothHover(DependencyObject element) => (bool)element.GetValue(SmoothHoverProperty);

    public static void SetSmoothHover(DependencyObject element, bool value) => element.SetValue(SmoothHoverProperty, value);

    private static void OnSmoothHoverChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Control control)
            return;

        control.MouseEnter -= OnHoverEnter;
        control.MouseLeave -= OnHoverLeave;
        control.Unloaded -= OnHoverUnloaded;

        if (e.NewValue is true)
        {
            control.MouseEnter += OnHoverEnter;
            control.MouseLeave += OnHoverLeave;
            control.Unloaded += OnHoverUnloaded;
        }
    }

    private static void OnHoverEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not Control { IsLoaded: true, IsEnabled: true } control || !Motion.Enabled)
            return;

        if (control.Template?.FindName("HoverBg", control) is Border bg)
            bg.BeginAnimation(UIElement.OpacityProperty, CurrentAnims().HoverIn);
    }

    private static void OnHoverLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not Control { IsLoaded: true } control || !Motion.Enabled)
            return;

        if (control.Template?.FindName("HoverBg", control) is Border bg)
            bg.BeginAnimation(UIElement.OpacityProperty, CurrentAnims().HoverOut);
    }

    private static void OnHoverUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Control control && control.Template?.FindName("HoverBg", control) is Border bg)
            bg.BeginAnimation(UIElement.OpacityProperty, null);
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private static bool IsDisconnected(object? value) =>
        ReferenceEquals(value, BindingOperations.DisconnectedSource);

    // --- Switch --------------------------------------------------------------

    public static readonly DependencyProperty SmoothSwitchProperty = DependencyProperty.RegisterAttached(
        "SmoothSwitch", typeof(bool), typeof(ControlsMotion), new PropertyMetadata(false, OnSmoothSwitchChanged));

    private static readonly DependencyProperty SwitchStateProperty = DependencyProperty.RegisterAttached(
        "SwitchState", typeof(SwitchAnimState), typeof(ControlsMotion));

    public static bool GetSmoothSwitch(DependencyObject element) => (bool)element.GetValue(SmoothSwitchProperty);

    public static void SetSmoothSwitch(DependencyObject element, bool value) => element.SetValue(SmoothSwitchProperty, value);

    private static void OnSmoothSwitchChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ToggleButton toggle)
            return;

        if (toggle.GetValue(SwitchStateProperty) is SwitchAnimState oldState)
        {
            oldState.Detach();
            toggle.ClearValue(SwitchStateProperty);
        }

        if (e.NewValue is true)
        {
            var state = new SwitchAnimState(toggle);
            toggle.SetValue(SwitchStateProperty, state);
            state.Attach();
        }
    }

    private sealed class SwitchAnimState(ToggleButton toggle)
    {
        private bool _ready;
        private bool _lastChecked;
        private long _animEndTick;
        private object? _lastDataContext;
        private bool _contextSettling;
        private int _contextGen;
        private TranslateTransform? _slide;

        public void Attach()
        {
            toggle.Loaded += OnLoaded;
            toggle.Unloaded += OnUnloaded;
            toggle.DataContextChanged += OnDataContextChanged;
            toggle.Checked += OnToggled;
            toggle.Unchecked += OnToggled;

            if (toggle.IsLoaded)
                SyncImmediate();
        }

        public void Detach()
        {
            toggle.Loaded -= OnLoaded;
            toggle.Unloaded -= OnUnloaded;
            toggle.DataContextChanged -= OnDataContextChanged;
            toggle.Checked -= OnToggled;
            toggle.Unchecked -= OnToggled;
            _lastDataContext = null;
            _contextSettling = false;
            _contextGen++;
            StopAnimation();
            _slide = null;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _slide = null;
            SyncImmediate();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _ready = false;
            _lastDataContext = null;
            _contextSettling = false;
            _contextGen++;
            StopAnimation();
            _slide = null;
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            // При переиспользовании контейнера VirtualizingStackPanel смена DataContext
            // может обновить привязку IsChecked как до, так и сразу после этого события:
            // подавляем анимацию до окончания текущего прохода привязок (DataBind).
            _lastDataContext = e.NewValue;
            _lastChecked = toggle.IsChecked == true;
            _ready = toggle.IsLoaded && !IsDisconnected(e.NewValue);
            StopAnimation();

            int gen = ++_contextGen;
            if (_ready)
            {
                _contextSettling = true;
                toggle.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, () =>
                {
                    if (_contextGen == gen && toggle.IsLoaded && ReferenceEquals(toggle.DataContext, _lastDataContext))
                    {
                        _contextSettling = false;
                        _lastChecked = toggle.IsChecked == true;
                    }
                });
            }
            else
            {
                _contextSettling = false;
            }
        }

        private void SyncImmediate()
        {
            _lastDataContext = toggle.DataContext;
            _contextSettling = false;
            _contextGen++;
            _lastChecked = toggle.IsChecked == true;
            _ready = toggle.IsLoaded && !IsDisconnected(_lastDataContext);
            StopAnimation();
        }

        private TranslateTransform? FindSlide() =>
            _slide ??= toggle.Template?.FindName("KnobSlide", toggle) as TranslateTransform;

        private void OnToggled(object sender, RoutedEventArgs e)
        {
            bool now = toggle.IsChecked == true;
            var dc = toggle.DataContext;

            // В WPF при ресайклинге контейнера привязка IsChecked часто обновляется раньше
            // события DataContextChanged — сверяем ссылку DataContext прямо здесь.
            if (IsDisconnected(dc) || _contextSettling || !ReferenceEquals(dc, _lastDataContext))
            {
                _lastDataContext = dc;
                _lastChecked = now;
                StopAnimation();
                return;
            }

            bool was = _lastChecked;
            _lastChecked = now;

            if (!_ready || !toggle.IsLoaded || !Motion.Enabled || now == was)
            {
                StopAnimation();
                return;
            }

            if (FindSlide() is not { } slide)
                return;

            double target = now ? SwitchKnobTravel : 0.0;
            bool inFlight = Environment.TickCount64 < _animEndTick && slide.HasAnimatedProperties;
            double from = inFlight ? slide.X : (was ? SwitchKnobTravel : 0.0);

            if (Math.Abs(from - target) < 0.1)
            {
                StopAnimation();
                return;
            }

            var anims = CurrentAnims();
            _animEndTick = Environment.TickCount64 + anims.SwitchMs;

            DoubleAnimation anim;
            if (!inFlight)
            {
                anim = now ? anims.SwitchToOn : anims.SwitchToOff;
            }
            else
            {
                anim = Freeze(new DoubleAnimation(from, target, anims.SwitchDuration)
                {
                    EasingFunction = Motion.EaseOut,
                    FillBehavior = FillBehavior.Stop,
                });
            }

            slide.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        private void StopAnimation()
        {
            _animEndTick = 0;

            if (FindSlide() is { } slide)
                slide.BeginAnimation(TranslateTransform.XProperty, null);
        }
    }

    // --- GroupExpander -------------------------------------------------------

    public static readonly DependencyProperty SmoothExpanderProperty = DependencyProperty.RegisterAttached(
        "SmoothExpander", typeof(bool), typeof(ControlsMotion), new PropertyMetadata(false, OnSmoothExpanderChanged));

    private static readonly DependencyProperty ExpanderStateProperty = DependencyProperty.RegisterAttached(
        "ExpanderState", typeof(ExpanderAnimState), typeof(ControlsMotion));

    public static bool GetSmoothExpander(DependencyObject element) => (bool)element.GetValue(SmoothExpanderProperty);

    public static void SetSmoothExpander(DependencyObject element, bool value) => element.SetValue(SmoothExpanderProperty, value);

    private static void OnSmoothExpanderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Expander expander)
            return;

        if (expander.GetValue(ExpanderStateProperty) is ExpanderAnimState oldState)
        {
            oldState.Detach();
            expander.ClearValue(ExpanderStateProperty);
        }

        if (e.NewValue is true)
        {
            var state = new ExpanderAnimState(expander);
            expander.SetValue(ExpanderStateProperty, state);
            state.Attach();
        }
    }

    private sealed class ExpanderAnimState(Expander expander)
    {
        private bool _ready;
        private bool _lastExpanded;
        private long _animEndTick;
        private object? _lastDataContext;
        private bool _contextSettling;
        private int _contextGen;
        private RotateTransform? _chevronRotate;
        private FrameworkElement? _expandSite;

        public void Attach()
        {
            expander.Loaded += OnLoaded;
            expander.Unloaded += OnUnloaded;
            expander.DataContextChanged += OnDataContextChanged;
            expander.Expanded += OnToggled;
            expander.Collapsed += OnToggled;

            if (expander.IsLoaded)
                SyncImmediate();
        }

        public void Detach()
        {
            expander.Loaded -= OnLoaded;
            expander.Unloaded -= OnUnloaded;
            expander.DataContextChanged -= OnDataContextChanged;
            expander.Expanded -= OnToggled;
            expander.Collapsed -= OnToggled;
            _lastDataContext = null;
            _contextSettling = false;
            _contextGen++;
            StopAnimation();
            _chevronRotate = null;
            _expandSite = null;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _chevronRotate = null;
            _expandSite = null;
            SyncImmediate();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _ready = false;
            _lastDataContext = null;
            _contextSettling = false;
            _contextGen++;
            StopAnimation();
            _chevronRotate = null;
            _expandSite = null;
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            _lastDataContext = e.NewValue;
            _lastExpanded = expander.IsExpanded;
            _ready = expander.IsLoaded && !IsDisconnected(e.NewValue);
            StopAnimation();

            int gen = ++_contextGen;
            if (_ready)
            {
                _contextSettling = true;
                expander.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, () =>
                {
                    if (_contextGen == gen && expander.IsLoaded && ReferenceEquals(expander.DataContext, _lastDataContext))
                    {
                        _contextSettling = false;
                        _lastExpanded = expander.IsExpanded;
                    }
                });
            }
            else
            {
                _contextSettling = false;
            }
        }

        private void SyncImmediate()
        {
            _lastDataContext = expander.DataContext;
            _contextSettling = false;
            _contextGen++;
            _lastExpanded = expander.IsExpanded;
            _ready = expander.IsLoaded && !IsDisconnected(_lastDataContext);
            StopAnimation();
        }

        private void OnToggled(object sender, RoutedEventArgs e)
        {
            // Вложенный Expander поднимает всплывающие события — реагируем только на свой.
            if (!ReferenceEquals(e.OriginalSource, expander))
                return;

            bool now = expander.IsExpanded;
            var dc = expander.DataContext;

            if (IsDisconnected(dc) || _contextSettling || !ReferenceEquals(dc, _lastDataContext))
            {
                _lastDataContext = dc;
                _lastExpanded = now;
                StopAnimation();
                return;
            }

            bool was = _lastExpanded;
            _lastExpanded = now;

            if (!_ready || !expander.IsLoaded || !Motion.Enabled || now == was)
            {
                StopAnimation();
                return;
            }

            if (FindChevronRotate() is { } rotate)
            {
                double target = now ? Chevrons.Open : Chevrons.Shut;
                bool inFlight = Environment.TickCount64 < _animEndTick && rotate.HasAnimatedProperties;
                double from = inFlight ? rotate.Angle : (was ? Chevrons.Open : Chevrons.Shut);

                if (Math.Abs(from - target) >= 0.1)
                {
                    var anims = CurrentAnims();
                    _animEndTick = Environment.TickCount64 + anims.ExpanderMs;
                    DoubleAnimation anim = !inFlight
                        ? (now ? anims.ExpanderOpen : anims.ExpanderClose)
                        : Freeze(new DoubleAnimation(from, target, anims.ExpanderDuration)
                        {
                            EasingFunction = Motion.EaseOut,
                            FillBehavior = FillBehavior.Stop,
                        });
                    rotate.BeginAnimation(RotateTransform.AngleProperty, anim);
                }
            }

            if (FindExpandSite() is { } site)
            {
                if (now)
                    Motion.Reveal(site, dy: -6, ms: 170);
                else
                    Motion.Cancel(site);
            }
        }

        private RotateTransform? FindChevronRotate()
        {
            if (_chevronRotate is not null)
                return _chevronRotate;

            if (expander.Template?.FindName("HeaderToggle", expander) is ToggleButton header)
                _chevronRotate = header.Template?.FindName("ChevronRotate", header) as RotateTransform;

            return _chevronRotate;
        }

        private FrameworkElement? FindExpandSite() =>
            _expandSite ??= expander.Template?.FindName("ExpandSite", expander) as FrameworkElement;

        private void StopAnimation()
        {
            _animEndTick = 0;

            if (FindChevronRotate() is { } rotate)
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);

            if (FindExpandSite() is { } site)
                Motion.Cancel(site);
        }
    }

    // --- RailItem active mark ------------------------------------------------

    public static readonly DependencyProperty SmoothRailMarkProperty = DependencyProperty.RegisterAttached(
        "SmoothRailMark", typeof(bool), typeof(ControlsMotion), new PropertyMetadata(false, OnSmoothRailMarkChanged));

    public static bool GetSmoothRailMark(DependencyObject element) => (bool)element.GetValue(SmoothRailMarkProperty);

    public static void SetSmoothRailMark(DependencyObject element, bool value) => element.SetValue(SmoothRailMarkProperty, value);

    private static void OnSmoothRailMarkChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not RadioButton radio)
            return;

        radio.Checked -= OnRailChecked;
        radio.Unchecked -= OnRailUnloaded;
        radio.Unloaded -= OnRailUnloaded;

        if (e.NewValue is true)
        {
            radio.Checked += OnRailChecked;
            radio.Unchecked += OnRailUnloaded;
            radio.Unloaded += OnRailUnloaded;
        }
    }

    private static void OnRailChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsLoaded: true } radio || !Motion.Enabled)
            return;

        if (radio.Template?.FindName("MarkScale", radio) is not ScaleTransform scale)
            return;

        scale.BeginAnimation(ScaleTransform.ScaleYProperty, CurrentAnims().RailMark);
    }

    private static void OnRailUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton radio
            && radio.Template?.FindName("MarkScale", radio) is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }
    }

    // --- CheckBox check mark pop ---------------------------------------------

    public static readonly DependencyProperty SmoothCheckBoxProperty = DependencyProperty.RegisterAttached(
        "SmoothCheckBox", typeof(bool), typeof(ControlsMotion), new PropertyMetadata(false, OnSmoothCheckBoxChanged));

    private static readonly DependencyProperty CheckBoxStateProperty = DependencyProperty.RegisterAttached(
        "CheckBoxState", typeof(CheckBoxAnimState), typeof(ControlsMotion));

    public static bool GetSmoothCheckBox(DependencyObject element) => (bool)element.GetValue(SmoothCheckBoxProperty);

    public static void SetSmoothCheckBox(DependencyObject element, bool value) => element.SetValue(SmoothCheckBoxProperty, value);

    private static void OnSmoothCheckBoxChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not CheckBox box)
            return;

        if (box.GetValue(CheckBoxStateProperty) is CheckBoxAnimState oldState)
        {
            oldState.Detach();
            box.ClearValue(CheckBoxStateProperty);
        }

        if (e.NewValue is true)
        {
            var state = new CheckBoxAnimState(box);
            box.SetValue(CheckBoxStateProperty, state);
            state.Attach();
        }
    }

    private sealed class CheckBoxAnimState(CheckBox box)
    {
        private bool _ready;
        private object? _lastDataContext;
        private bool _contextSettling;
        private int _contextGen;

        public void Attach()
        {
            box.Loaded += OnLoaded;
            box.Unloaded += OnUnloaded;
            box.DataContextChanged += OnDataContextChanged;
            box.Checked += OnChecked;
            box.Unchecked += OnUnchecked;

            if (box.IsLoaded)
                SyncImmediate();
        }

        public void Detach()
        {
            box.Loaded -= OnLoaded;
            box.Unloaded -= OnUnloaded;
            box.DataContextChanged -= OnDataContextChanged;
            box.Checked -= OnChecked;
            box.Unchecked -= OnUnchecked;
            _lastDataContext = null;
            _contextSettling = false;
            _contextGen++;
            StopAnimation();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => SyncImmediate();

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _ready = false;
            _lastDataContext = null;
            _contextSettling = false;
            _contextGen++;
            StopAnimation();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            _lastDataContext = e.NewValue;
            _ready = box.IsLoaded && !IsDisconnected(e.NewValue);
            StopAnimation();

            int gen = ++_contextGen;
            if (_ready)
            {
                _contextSettling = true;
                box.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, () =>
                {
                    if (_contextGen == gen && box.IsLoaded && ReferenceEquals(box.DataContext, _lastDataContext))
                        _contextSettling = false;
                });
            }
            else
            {
                _contextSettling = false;
            }
        }

        private void SyncImmediate()
        {
            _lastDataContext = box.DataContext;
            _contextSettling = false;
            _contextGen++;
            _ready = box.IsLoaded && !IsDisconnected(_lastDataContext);
            StopAnimation();
        }

        private void OnChecked(object sender, RoutedEventArgs e)
        {
            var dc = box.DataContext;
            if (IsDisconnected(dc) || _contextSettling || !ReferenceEquals(dc, _lastDataContext))
            {
                _lastDataContext = dc;
                StopAnimation();
                return;
            }

            if (!_ready || !box.IsLoaded || !Motion.Enabled)
            {
                StopAnimation();
                return;
            }

            if (box.Template?.FindName("CheckScale", box) is not ScaleTransform scale)
                return;

            var pop = CurrentAnims().CheckPop;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }

        private void OnUnchecked(object sender, RoutedEventArgs e) => StopAnimation();

        private void StopAnimation()
        {
            if (box.Template?.FindName("CheckScale", box) is ScaleTransform scale)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            }
        }
    }

    // --- ComboBox dropdown chevron rotation ----------------------------------

    public static readonly DependencyProperty SmoothComboBoxProperty = DependencyProperty.RegisterAttached(
        "SmoothComboBox", typeof(bool), typeof(ControlsMotion), new PropertyMetadata(false, OnSmoothComboBoxChanged));

    private static readonly DependencyProperty ComboStateProperty = DependencyProperty.RegisterAttached(
        "ComboState", typeof(ComboAnimState), typeof(ControlsMotion));

    public static bool GetSmoothComboBox(DependencyObject element) => (bool)element.GetValue(SmoothComboBoxProperty);

    public static void SetSmoothComboBox(DependencyObject element, bool value) => element.SetValue(SmoothComboBoxProperty, value);

    private static void OnSmoothComboBoxChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ComboBox combo)
            return;

        if (combo.GetValue(ComboStateProperty) is ComboAnimState oldState)
        {
            oldState.Detach();
            combo.ClearValue(ComboStateProperty);
        }

        if (e.NewValue is true)
        {
            var state = new ComboAnimState(combo);
            combo.SetValue(ComboStateProperty, state);
            state.Attach();
        }
    }

    private sealed class ComboAnimState(ComboBox combo)
    {
        private long _animEndTick;
        private RotateTransform? _arrowRotate;

        public void Attach()
        {
            combo.Loaded += OnLoaded;
            combo.DropDownOpened += OnOpenChanged;
            combo.DropDownClosed += OnOpenChanged;
            combo.Unloaded += OnUnloaded;
        }

        public void Detach()
        {
            combo.Loaded -= OnLoaded;
            combo.DropDownOpened -= OnOpenChanged;
            combo.DropDownClosed -= OnOpenChanged;
            combo.Unloaded -= OnUnloaded;
            StopAnimation();
            _arrowRotate = null;
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => _arrowRotate = null;

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            StopAnimation();
            _arrowRotate = null;
        }

        private void OnOpenChanged(object? sender, EventArgs e)
        {
            if (!combo.IsLoaded || !Motion.Enabled)
            {
                StopAnimation();
                return;
            }

            if (FindArrowRotate() is not { } rotate)
                return;

            bool open = combo.IsDropDownOpen;
            double target = open ? 180.0 : 0.0;
            bool inFlight = Environment.TickCount64 < _animEndTick && rotate.HasAnimatedProperties;
            double from = inFlight ? rotate.Angle : (open ? 0.0 : 180.0);

            if (Math.Abs(from - target) < 0.1)
            {
                StopAnimation();
                return;
            }

            var anims = CurrentAnims();
            _animEndTick = Environment.TickCount64 + anims.ComboMs;
            DoubleAnimation anim = !inFlight
                ? (open ? anims.ComboOpen : anims.ComboClose)
                : Freeze(new DoubleAnimation(from, target, anims.ComboArrowDuration)
                {
                    EasingFunction = Motion.EaseOut,
                    FillBehavior = FillBehavior.Stop,
                });

            rotate.BeginAnimation(RotateTransform.AngleProperty, anim);
        }

        private RotateTransform? FindArrowRotate()
        {
            if (_arrowRotate is not null)
                return _arrowRotate;

            if (combo.Template?.FindName("Toggle", combo) is ToggleButton toggle)
                _arrowRotate = toggle.Template?.FindName("ArrowRotate", toggle) as RotateTransform;

            return _arrowRotate;
        }

        private void StopAnimation()
        {
            _animEndTick = 0;

            if (FindArrowRotate() is { } rotate)
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        }
    }

    // --- GPU indeterminate ProgressBar (без перекладок Margin) ----------------

    public static readonly DependencyProperty SmoothProgressBarProperty = DependencyProperty.RegisterAttached(
        "SmoothProgressBar", typeof(bool), typeof(ControlsMotion), new PropertyMetadata(false, OnSmoothProgressBarChanged));

    private static readonly DependencyProperty ProgressBarStateProperty = DependencyProperty.RegisterAttached(
        "ProgressBarState", typeof(ProgressBarAnimState), typeof(ControlsMotion));

    private static readonly DependencyPropertyDescriptor? IsIndeterminateDescriptor =
        DependencyPropertyDescriptor.FromProperty(ProgressBar.IsIndeterminateProperty, typeof(ProgressBar));

    public static bool GetSmoothProgressBar(DependencyObject element) => (bool)element.GetValue(SmoothProgressBarProperty);

    public static void SetSmoothProgressBar(DependencyObject element, bool value) => element.SetValue(SmoothProgressBarProperty, value);

    private static void OnSmoothProgressBarChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ProgressBar bar)
            return;

        if (bar.GetValue(ProgressBarStateProperty) is ProgressBarAnimState oldState)
        {
            oldState.Detach();
            bar.ClearValue(ProgressBarStateProperty);
        }

        if (e.NewValue is true)
        {
            var state = new ProgressBarAnimState(bar);
            bar.SetValue(ProgressBarStateProperty, state);
            state.Attach();
        }
    }

    /// <summary>
    /// Бегущая полоса <see cref="ProgressBar"/> на <see cref="TranslateTransform.XProperty"/>:
    /// в отличие от встроенного <c>PART_GlowRect</c> WPF (который анимирует <c>Margin</c>
    /// и гонит <c>LayoutUpdated</c> по всему окну 100+ раз/с даже в свёрнутом состоянии),
    /// работает целиком на GPU, замирает при скрытии/сворачивании и слушает <see cref="Motion.Enabled"/>.
    /// </summary>
    private sealed class ProgressBarAnimState(ProgressBar bar)
    {
        private bool _attached;
        private bool _seen;
        private bool _motionSubscribed;
        private bool _propSubscribed;
        private double _runningTrackWidth = -1;
        private double _runningBarWidth = -1;
        private double _runningSpeed = -1;
        private TranslateTransform? _slide;
        private FrameworkElement? _capsule;

        public void Attach()
        {
            if (_attached)
                return;

            _attached = true;
            bar.Loaded += OnLoaded;
            bar.Unloaded += OnUnloaded;
            bar.SizeChanged += OnSizeChanged;

            OnScreen.Watch(bar, seen =>
            {
                _seen = seen;
                Sync();
            });

            if (bar.IsLoaded)
                OnLoaded(bar, new RoutedEventArgs());
        }

        public void Detach()
        {
            if (!_attached)
                return;

            _attached = false;
            bar.Loaded -= OnLoaded;
            bar.Unloaded -= OnUnloaded;
            bar.SizeChanged -= OnSizeChanged;
            UnsubscribeLive();
            Stop();
            _slide = null;
            _capsule = null;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _slide = null;
            _capsule = null;

            if (!_propSubscribed && IsIndeterminateDescriptor is not null)
            {
                IsIndeterminateDescriptor.AddValueChanged(bar, OnIndeterminateChanged);
                _propSubscribed = true;
            }

            if (!_motionSubscribed)
            {
                Motion.Changed += OnMotionChanged;
                _motionSubscribed = true;
            }

            Sync();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            UnsubscribeLive();
            Stop();
            _slide = null;
            _capsule = null;
        }

        private void UnsubscribeLive()
        {
            if (_propSubscribed && IsIndeterminateDescriptor is not null)
            {
                IsIndeterminateDescriptor.RemoveValueChanged(bar, OnIndeterminateChanged);
                _propSubscribed = false;
            }

            if (_motionSubscribed)
            {
                Motion.Changed -= OnMotionChanged;
                _motionSubscribed = false;
            }
        }

        private void OnIndeterminateChanged(object? sender, EventArgs e) => Sync();

        private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Sync();

        private void OnMotionChanged()
        {
            if (!bar.Dispatcher.CheckAccess() || !bar.IsLoaded)
                return;

            Sync();
        }

        private bool ResolveParts()
        {
            _slide ??= bar.Template?.FindName("IndeterminateSlide", bar) as TranslateTransform;
            _capsule ??= bar.Template?.FindName("IndeterminateBar", bar) as FrameworkElement;
            return _slide is not null && _capsule is not null;
        }

        private void Sync()
        {
            if (!_attached || !bar.IsLoaded || !ResolveParts())
                return;

            double trackWidth = bar.ActualWidth;
            double barWidth = _capsule!.ActualWidth > 0 ? _capsule.ActualWidth : _capsule.Width;
            if (double.IsNaN(barWidth) || barWidth <= 0)
                barWidth = 110;

            if (!bar.IsIndeterminate || !_seen || trackWidth <= 0)
            {
                Stop();
                return;
            }

            if (!Motion.Enabled)
            {
                Stop();
                _slide!.X = Math.Max(0, (trackWidth - barWidth) * 0.5);
                return;
            }

            double speed = Motion.Speed;
            if (_runningTrackWidth == trackWidth
                && _runningBarWidth == barWidth
                && _runningSpeed == speed
                && _slide!.HasAnimatedProperties)
            {
                return;
            }

            _runningTrackWidth = trackWidth;
            _runningBarWidth = barWidth;
            _runningSpeed = speed;

            var anim = Freeze(new DoubleAnimation(-barWidth, trackWidth, Motion.ScaleTime(1350))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = Motion.EaseInOut,
            });
            _slide!.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        private void Stop()
        {
            _runningTrackWidth = -1;
            _runningBarWidth = -1;
            _runningSpeed = -1;
            if (_slide is not null)
            {
                _slide.BeginAnimation(TranslateTransform.XProperty, null);
                _slide.X = -110;
            }
        }
    }

    // --- Segment active fill cross-fade --------------------------------------

    public static readonly DependencyProperty SmoothSegmentProperty = DependencyProperty.RegisterAttached(
        "SmoothSegment", typeof(bool), typeof(ControlsMotion), new PropertyMetadata(false, OnSmoothSegmentChanged));

    public static bool GetSmoothSegment(DependencyObject element) => (bool)element.GetValue(SmoothSegmentProperty);

    public static void SetSmoothSegment(DependencyObject element, bool value) => element.SetValue(SmoothSegmentProperty, value);

    private static void OnSmoothSegmentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not RadioButton radio)
            return;

        radio.Checked -= OnSegmentChecked;
        radio.Unchecked -= OnSegmentUnloaded;
        radio.Unloaded -= OnSegmentUnloaded;

        if (e.NewValue is true)
        {
            radio.Checked += OnSegmentChecked;
            radio.Unchecked += OnSegmentUnloaded;
            radio.Unloaded += OnSegmentUnloaded;
        }
    }

    private static void OnSegmentChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsLoaded: true } radio || !Motion.Enabled)
            return;

        if (radio.Template?.FindName("ActiveBg", radio) is not Border activeBg)
            return;

        activeBg.BeginAnimation(UIElement.OpacityProperty, CurrentAnims().SegmentFade);
    }

    private static void OnSegmentUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton radio
            && radio.Template?.FindName("ActiveBg", radio) is Border activeBg)
        {
            activeBg.BeginAnimation(UIElement.OpacityProperty, null);
        }
    }
}

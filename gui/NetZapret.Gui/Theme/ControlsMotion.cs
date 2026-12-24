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

    private static readonly Duration SwitchDuration = new(TimeSpan.FromMilliseconds(160));
    private static readonly Duration ExpanderDuration = new(TimeSpan.FromMilliseconds(170));
    private static readonly Duration RailMarkDuration = new(TimeSpan.FromMilliseconds(175));
    private static readonly Duration CheckPopDuration = new(TimeSpan.FromMilliseconds(140));
    private static readonly Duration ComboArrowDuration = new(TimeSpan.FromMilliseconds(160));
    private static readonly Duration SegmentFadeDuration = new(TimeSpan.FromMilliseconds(150));

    private static readonly DoubleAnimation RailMarkAnim = Freeze(new DoubleAnimation(0.3, 1.0, RailMarkDuration)
    {
        EasingFunction = Motion.EaseOut,
        FillBehavior = FillBehavior.Stop,
    });

    private static readonly DoubleAnimation CheckPopAnim = Freeze(new DoubleAnimation(0.55, 1.0, CheckPopDuration)
    {
        EasingFunction = Motion.EaseOut,
        FillBehavior = FillBehavior.Stop,
    });

    private static readonly DoubleAnimation SegmentFadeAnim = Freeze(new DoubleAnimation(0.25, 1.0, SegmentFadeDuration)
    {
        EasingFunction = Motion.EaseOut,
        FillBehavior = FillBehavior.Stop,
    });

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
        private bool _animating;
        private int _animGen;
        private object? _lastDataContext;
        private bool _contextSettling;
        private int _contextGen;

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

            if (toggle.Template?.FindName("KnobSlide", toggle) is not TranslateTransform slide)
                return;

            double target = now ? SwitchKnobTravel : 0.0;
            // Триггер шаблона уже переставил базовое значение на target, поэтому при
            // первом запуске стартуем от прежней стороны, а при перебивании на лету —
            // от текущей анимированной координаты.
            double from = _animating ? slide.X : (was ? SwitchKnobTravel : 0.0);

            if (Math.Abs(from - target) < 0.1)
            {
                StopAnimation();
                return;
            }

            int gen = ++_animGen;
            _animating = true;

            var anim = new DoubleAnimation(from, target, SwitchDuration)
            {
                EasingFunction = Motion.EaseOut,
                FillBehavior = FillBehavior.Stop,
            };
            anim.Completed += (_, _) =>
            {
                if (_animGen == gen)
                    _animating = false;
            };

            slide.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        private void StopAnimation()
        {
            _animGen++;
            _animating = false;

            if (toggle.Template?.FindName("KnobSlide", toggle) is TranslateTransform slide)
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
        private bool _animating;
        private int _animGen;
        private object? _lastDataContext;
        private bool _contextSettling;
        private int _contextGen;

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
                double from = _animating ? rotate.Angle : (was ? Chevrons.Open : Chevrons.Shut);

                if (Math.Abs(from - target) >= 0.1)
                {
                    int gen = ++_animGen;
                    _animating = true;

                    var anim = new DoubleAnimation(from, target, ExpanderDuration)
                    {
                        EasingFunction = Motion.EaseOut,
                        FillBehavior = FillBehavior.Stop,
                    };
                    anim.Completed += (_, _) =>
                    {
                        if (_animGen == gen)
                            _animating = false;
                    };
                    rotate.BeginAnimation(RotateTransform.AngleProperty, anim);
                }
            }

            if (expander.Template?.FindName("ExpandSite", expander) is FrameworkElement site)
            {
                if (now)
                    Motion.Reveal(site, dy: -6, ms: 170);
                else
                    Motion.Cancel(site);
            }
        }

        private RotateTransform? FindChevronRotate()
        {
            if (expander.Template?.FindName("HeaderToggle", expander) is ToggleButton header)
                return header.Template?.FindName("ChevronRotate", header) as RotateTransform;

            return null;
        }

        private void StopAnimation()
        {
            _animGen++;
            _animating = false;

            if (FindChevronRotate() is { } rotate)
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);

            if (expander.Template?.FindName("ExpandSite", expander) is FrameworkElement site)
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

        scale.BeginAnimation(ScaleTransform.ScaleYProperty, RailMarkAnim);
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

            scale.BeginAnimation(ScaleTransform.ScaleXProperty, CheckPopAnim);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, CheckPopAnim);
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
        private bool _animating;
        private int _animGen;

        public void Attach()
        {
            combo.DropDownOpened += OnOpenChanged;
            combo.DropDownClosed += OnOpenChanged;
            combo.Unloaded += OnUnloaded;
        }

        public void Detach()
        {
            combo.DropDownOpened -= OnOpenChanged;
            combo.DropDownClosed -= OnOpenChanged;
            combo.Unloaded -= OnUnloaded;
            StopAnimation();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => StopAnimation();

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
            double from = _animating ? rotate.Angle : (open ? 0.0 : 180.0);

            if (Math.Abs(from - target) < 0.1)
            {
                StopAnimation();
                return;
            }

            int gen = ++_animGen;
            _animating = true;

            var anim = new DoubleAnimation(from, target, ComboArrowDuration)
            {
                EasingFunction = Motion.EaseOut,
                FillBehavior = FillBehavior.Stop,
            };
            anim.Completed += (_, _) =>
            {
                if (_animGen == gen)
                    _animating = false;
            };
            rotate.BeginAnimation(RotateTransform.AngleProperty, anim);
        }

        private RotateTransform? FindArrowRotate()
        {
            if (combo.Template?.FindName("Toggle", combo) is ToggleButton toggle)
                return toggle.Template?.FindName("ArrowRotate", toggle) as RotateTransform;

            return null;
        }

        private void StopAnimation()
        {
            _animGen++;
            _animating = false;

            if (FindArrowRotate() is { } rotate)
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);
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

        activeBg.BeginAnimation(UIElement.OpacityProperty, SegmentFadeAnim);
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

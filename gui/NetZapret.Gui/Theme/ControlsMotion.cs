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
            StopAnimation();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => SyncImmediate();

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _ready = false;
            StopAnimation();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            // При переиспользовании контейнера VirtualizingStackPanel смена DataContext
            // не должна анимировать тумблер чужой строки.
            SyncImmediate();
        }

        private void SyncImmediate()
        {
            _lastChecked = toggle.IsChecked == true;
            _ready = toggle.IsLoaded;
            StopAnimation();
        }

        private void OnToggled(object sender, RoutedEventArgs e)
        {
            bool now = toggle.IsChecked == true;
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
            StopAnimation();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => SyncImmediate();

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _ready = false;
            StopAnimation();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => SyncImmediate();

        private void SyncImmediate()
        {
            _lastExpanded = expander.IsExpanded;
            _ready = expander.IsLoaded;
            StopAnimation();
        }

        private void OnToggled(object sender, RoutedEventArgs e)
        {
            // Вложенный Expander поднимает всплывающие события — реагируем только на свой.
            if (!ReferenceEquals(e.OriginalSource, expander))
                return;

            bool now = expander.IsExpanded;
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

            if (now && expander.Template?.FindName("ExpandSite", expander) is FrameworkElement site)
                Motion.Reveal(site, dy: -6, ms: 170);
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
        radio.Unloaded -= OnRailUnloaded;

        if (e.NewValue is true)
        {
            radio.Checked += OnRailChecked;
            radio.Unloaded += OnRailUnloaded;
        }
    }

    private static void OnRailChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsLoaded: true } radio || !Motion.Enabled)
            return;

        if (radio.Template?.FindName("MarkScale", radio) is not ScaleTransform scale)
            return;

        var anim = new DoubleAnimation(0.3, 1.0, RailMarkDuration)
        {
            EasingFunction = Motion.EaseOut,
            FillBehavior = FillBehavior.Stop,
        };
        anim.Freeze();
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private static void OnRailUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton radio
            && radio.Template?.FindName("MarkScale", radio) is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }
    }
}

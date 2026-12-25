using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using NetZapret.Core;

namespace NetZapret.Gui;

/// <summary>
/// Анимации окна — в одном месте и с одним выключателем.
/// </summary>
/// <remarks>
/// <para>
/// Владелец 28.09: анимации мастера понравились, «давай добавим по всей
/// программе, с возможностью их выключить». Выключатель — в «Оформлении»
/// (<see cref="AppSettings.Animations"/>); выключенная анимация в самой
/// Windows тоже их гасит: тот, кто её выключил, сделал это не просто так.
/// </para>
/// <para>
/// Всё короткое, до трети секунды, и на GPU-свойствах (<c>Opacity</c>,
/// <c>RenderTransform</c>) без лишних перекладок и с <c>FillBehavior.Stop</c>,
/// чтобы завершившаяся анимация не держала часы WPF. Поколение на элементе
/// защищает от гонки повторного клика: отменённое угасание не спрячет
/// только что заново показанную карточку.
/// </para>
/// </remarks>
public static class Motion
{
    private static bool? _setting;
    private static double? _speed;

    private static readonly AsyncLocal<bool?> _overrideForTests = new();
    private static readonly AsyncLocal<double?> _overrideSpeedForTests = new();

    /// <summary>Потокобезопасное переопределение для параллельных тестов (изолировано в AsyncLocal).</summary>
    internal static bool? OverrideForTests
    {
        get => _overrideForTests.Value;
        set => _overrideForTests.Value = value;
    }

    /// <summary>Потокобезопасное переопределение скорости анимаций для параллельных тестов.</summary>
    internal static double? OverrideSpeedForTests
    {
        get => _overrideSpeedForTests.Value;
        set => _overrideSpeedForTests.Value = value is { } v ? AppSettings.ClampAnimationSpeed(v) : null;
    }

    /// <summary>Вызывается, когда включение или скорость анимаций изменились в живом окне.</summary>
    public static event Action? Changed;

    /// <summary>Стандартные длительности общих переходов (мс) при скорости 1,0×.</summary>
    public const int PopupOpenMs = 150;
    public const int PopupCloseMs = 110;
    public const int RevealMs = 170;
    public const int WindowOpenMs = 190;

    /// <summary>Анимировать ли сейчас.</summary>
    public static bool Enabled =>
        OverrideForTests ?? (EnsureLoaded().Enabled && SystemParameters.ClientAreaAnimation);

    /// <summary>Множитель скорости анимаций (0,25…3,0; больше — быстрее).</summary>
    public static double Speed =>
        OverrideSpeedForTests ?? EnsureLoaded().Speed;

    /// <summary>Масштабирует базовую длительность в миллисекундах под текущую <see cref="Speed"/>.</summary>
    public static int ScaleMs(int ms) =>
        ms <= 0 ? 0 : Math.Max(16, (int)Math.Round(ms / Speed));

    /// <summary>Масштабирует длительность <see cref="TimeSpan"/> под текущую <see cref="Speed"/>.</summary>
    public static TimeSpan ScaleTime(int ms) => TimeSpan.FromMilliseconds(ScaleMs(ms));

    /// <summary>Масштабирует длительность <see cref="TimeSpan"/> под текущую <see cref="Speed"/>.</summary>
    public static TimeSpan ScaleTime(TimeSpan span) =>
        span <= TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(Math.Max(16, Math.Round(span.TotalMilliseconds / Speed)));

    /// <summary>Масштабирует длительность <see cref="Duration"/> под текущую <see cref="Speed"/>.</summary>
    public static Duration ScaleDuration(int ms) => new(ScaleTime(ms));

    /// <summary>Применяет новую скорость на лету (при движении ползунка в «Оформлении» без записи на диск на каждом шаге).</summary>
    public static void SetLiveSpeed(double speed)
    {
        double clamped = AppSettings.ClampAnimationSpeed(speed);
        double was = Speed;
        _speed = clamped;
        if (Math.Abs(Speed - was) > 0.001)
            Changed?.Invoke();
    }

    /// <summary>Перечитать выключатель и скорость — после их смены в «Оформлении».</summary>
    public static void Refresh()
    {
        bool wasEnabled = Enabled;
        double wasSpeed = Speed;
        var (enabled, speed) = Read();
        _setting = enabled;
        _speed = speed;
        if (Enabled != wasEnabled || Math.Abs(Speed - wasSpeed) > 0.001)
            Changed?.Invoke();
    }

    private static (bool Enabled, double Speed) EnsureLoaded()
    {
        if (_setting is { } enabled && _speed is { } speed)
            return (enabled, speed);

        var loaded = Read();
        _setting ??= loaded.Enabled;
        _speed ??= loaded.Speed;
        return (_setting.Value, _speed.Value);
    }

    private static (bool Enabled, double Speed) Read()
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            return (settings.Animations, AppSettings.ClampAnimationSpeed(settings.AnimationSpeed));
        }
        catch (Exception)
        {
            return (true, AppSettings.DefaultAnimationSpeed);
        }
    }

    private static readonly DoubleAnimation HoldZero = FreezeAnimation(
        new DoubleAnimation(0, 0, TimeSpan.FromSeconds(5)) { FillBehavior = FillBehavior.Stop });

    private static DoubleAnimation FreezeAnimation(DoubleAnimation animation)
    {
        animation.Freeze();
        return animation;
    }

    /// <summary>Общая замороженная кривая быстрого старта и мягкого торможения.</summary>
    public static IEasingFunction EaseOut { get; } = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseOut });

    /// <summary>Общая замороженная кривая мягкого ухода.</summary>
    public static IEasingFunction EaseIn { get; } = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseIn });

    /// <summary>Общая замороженная S-кривая для симметричных переходов.</summary>
    public static IEasingFunction EaseInOut { get; } = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseInOut });

    /// <summary>Мягкая синусоида для дыхания индикаторов статуса.</summary>
    public static IEasingFunction SineInOut { get; } = FreezeEase(new SineEase { EasingMode = EasingMode.EaseInOut });

    private static readonly DependencyProperty GenerationProperty = DependencyProperty.RegisterAttached(
        "Generation", typeof(int), typeof(Motion), new PropertyMetadata(0));

    private static readonly DependencyProperty PageDetachProperty = DependencyProperty.RegisterAttached(
        "PageDetach", typeof(Action), typeof(Motion), new PropertyMetadata(null));

    private static T FreezeEase<T>(T ease) where T : Freezable
    {
        ease.Freeze();
        return ease;
    }

    internal static int GetGeneration(UIElement element) => (int)element.GetValue(GenerationProperty);

    internal static int NextGeneration(UIElement element)
    {
        int next = GetGeneration(element) + 1;
        element.SetValue(GenerationProperty, next);
        return next;
    }

    /// <summary>
    /// Снимает активные анимации <see cref="Motion"/> с элемента и отменяет
    /// устаревшие коллбэки завершения (например, прерванного <see cref="Leave"/>).
    /// </summary>
    public static void Cancel(UIElement element)
    {
        NextGeneration(element);
        if (element.GetValue(PageDetachProperty) is Action detach)
        {
            element.ClearValue(PageDetachProperty);
            detach();
        }
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.ClearValue(UIElement.OpacityProperty);

        if (element.RenderTransform is TranslateTransform { IsFrozen: false } shift)
        {
            shift.BeginAnimation(TranslateTransform.XProperty, null);
            shift.BeginAnimation(TranslateTransform.YProperty, null);
            shift.X = 0;
            shift.Y = 0;
        }
    }

    /// <summary>Элемент проявляется и доезжает на место.</summary>
    public static void Arrive(FrameworkElement element, double dx = 0, double dy = 10, int ms = 240, int delay = 0)
    {
        // Сначала сбрасываем поколение и прошлые часы (например, идущее угасание Leave),
        // чтобы устаревший Completed не спрятал заново показанную карточку.
        Cancel(element);

        if (!Enabled)
            return;

        int scaledMs = ScaleMs(ms);
        int scaledDelay = delay > 0 ? Math.Max(1, (int)Math.Round(delay / Speed)) : 0;

        if (scaledDelay <= 0)
        {
            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(scaledMs))
            {
                EasingFunction = EaseOut,
                FillBehavior = FillBehavior.Stop,
            };
            fade.Freeze();
            element.BeginAnimation(UIElement.OpacityProperty, fade);
        }
        else
        {
            var time = TimeSpan.FromMilliseconds(scaledMs + scaledDelay);
            element.BeginAnimation(UIElement.OpacityProperty, Held(0, 1, scaledDelay, scaledMs, time));
        }

        // Свой сдвиг — только если элементу не назначен чужой: у полосы
        // запуска на «Главной» трансформ живёт своей анимацией, и затереть
        // его значило бы сломать её.
        if (element.RenderTransform is not (null or MatrixTransform { Matrix.IsIdentity: true } or TranslateTransform))
            return;

        // В теме со стеклом — без сдвига. Кусок размытого фона под карточкой
        // пересчитывается при перекладке окна (Glass), а сдвиг анимацией
        // её не вызывает: карточка ехала, стекло стояло, и после анимации
        // оставалось сдвинутым на десять точек. Владелец 28.09: «дёргано,
        // в VPN и десинке особенно» — тема с фоном, карточек много.
        if (Glass.Image is not null)
            return;

        if (dx == 0 && dy == 0)
            return;

        var shift = element.RenderTransform as TranslateTransform;
        if (shift is null || shift.IsFrozen)
        {
            shift = new TranslateTransform();
            element.RenderTransform = shift;
        }

        if (dx != 0)
            shift.BeginAnimation(TranslateTransform.XProperty, Slide(dx, scaledDelay, scaledMs));

        if (dy != 0)
            shift.BeginAnimation(TranslateTransform.YProperty, Slide(dy, scaledDelay, scaledMs));
    }

    /// <summary>Лёгкое раскрытие вложенного блока или карточки без рывка.</summary>
    public static void Reveal(FrameworkElement element, double dy = -6, int ms = 170) =>
        Arrive(element, dx: 0, dy: dy, ms: ms, delay: 0);

    /// <summary>
    /// Мягкое проявление содержимого окна при его открытии (и возврате главного окна из трея).
    /// </summary>
    /// <remarks>
    /// Анимирует корневой <see cref="FrameworkElement"/> внутри окна (<c>Opacity</c>, без
    /// <c>AllowsTransparency</c> и без сдвига у главного окна, чтобы не ломать <see cref="Glass"/>).
    /// У вторичных диалогов дополнительно добавляется лёгкий подъём <c>dy = 8</c>, если
    /// корневой <c>RenderTransform</c> свободен и тема без стекла.
    /// </remarks>
    public static void WindowOpen(Window window)
    {
        if (window is null || window.WindowStyle == WindowStyle.None || window.Content is not FrameworkElement content)
            return;

        if (!Enabled || !window.IsVisible || window.WindowState == WindowState.Minimized)
        {
            Cancel(content);
            return;
        }

        bool isMain = window is MainWindow;
        Arrive(content, dx: 0, dy: isMain ? 0 : 8, ms: WindowOpenMs, delay: 0);
    }

    /// <summary>Плавное открытие всплывающего слоя/палитры с освобождением часов по завершении.</summary>
    public static void PopupOpen(
        FrameworkElement surface,
        TranslateTransform slide,
        double fromX = 0,
        double fromY = -8,
        int ms = 170,
        bool scaleBySpeed = true)
    {
        NextGeneration(surface);
        surface.BeginAnimation(UIElement.OpacityProperty, null);
        surface.Opacity = 1;
        slide.BeginAnimation(TranslateTransform.XProperty, null);
        slide.BeginAnimation(TranslateTransform.YProperty, null);
        slide.X = 0;
        slide.Y = 0;

        if (!Enabled)
            return;

        int scaledMs = scaleBySpeed ? ScaleMs(ms) : ms;
        int fadeBase = Math.Max(80, ms - 20);
        int fadeMs = scaleBySpeed ? ScaleMs(fadeBase) : fadeBase;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(fadeMs))
        {
            EasingFunction = EaseOut,
            FillBehavior = FillBehavior.Stop,
        };
        fade.Freeze();
        surface.BeginAnimation(UIElement.OpacityProperty, fade);

        if (fromX != 0)
            slide.BeginAnimation(TranslateTransform.XProperty, Slide(fromX, delay: 0, scaledMs));

        if (fromY != 0)
            slide.BeginAnimation(TranslateTransform.YProperty, Slide(fromY, delay: 0, scaledMs));
    }

    private static AnimationTimeline Slide(double from, int delay, int ms)
    {
        if (delay <= 0)
        {
            var anim = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(ms))
            {
                EasingFunction = EaseOut,
                FillBehavior = FillBehavior.Stop,
            };
            anim.Freeze();
            return anim;
        }

        return Held(from, 0, delay, ms, TimeSpan.FromMilliseconds(ms + delay));
    }

    /// <summary>
    /// Анимация со стартовым значением на всё время задержки.
    /// </summary>
    /// <remarks>
    /// Не <c>BeginTime</c>: до начала анимация не действует, и элемент стоял бы
    /// видимым, а потом мигнул бы в ноль. Здесь стартовое значение держится
    /// с первого кадра, а по окончании анимация снимается — дальше элемент
    /// живёт своим обычным значением, и ничто его не держит.
    /// </remarks>
    private static AnimationTimeline Held(double from, double to, int delay, int ms, TimeSpan total)
    {
        var frames = new DoubleAnimationUsingKeyFrames { Duration = total };
        frames.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));

        if (delay > 0)
            frames.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay))));

        frames.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(total), EaseOut));
        frames.FillBehavior = FillBehavior.Stop;
        frames.Freeze();

        return frames;
    }

    /// <summary>
    /// Раздел проявляется целиком — одним коротким движением.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Прежде карточки проявлялись по очереди и со сдвигом, а начало ждало,
    /// пока раздел достроится. Владелец 28.09 дважды: «дёргано», и
    /// «диагностика долго является пустой». Замер: кадры при этом шли ровно
    /// (7 мс), так что дело не в частоте — а в том, что сдвиг вёл текст
    /// ступеньками, очередь из восьми карточек растягивала появление, а
    /// ожидание простоя держало раздел пустым, пока он считал (у «Диагностики»
    /// 0,4 с). Теперь — одно проявление всей страницы по кубической кривой.
    /// </para>
    /// <para>
    /// Начинается на Loaded раздела (или сразу, если раздел уже загружен):
    /// подписка встаёт после его собственной, и синхронная работа раздела
    /// к этому моменту уже сделана — анимация не тратит миллисекунды на паузу.
    /// </para>
    /// </remarks>
    public static void Page(FrameworkElement page)
    {
        // Снимаем прежние подписки Loaded/Unloaded/Rendering до новой генерации,
        // чтобы повторный вызов до Loaded не оставлял осиротевший обработчик Cleanup.
        if (page.GetValue(PageDetachProperty) is Action prevDetach)
        {
            page.ClearValue(PageDetachProperty);
            prevDetach();
        }

        int gen = NextGeneration(page);

        if (!Enabled)
        {
            // Снимаем возможную 5-секундную страхующую заглушку от прежнего вызова,
            // чтобы при выключенных анимациях страница не оставалась скрытой.
            page.BeginAnimation(UIElement.OpacityProperty, null);
            page.ClearValue(UIElement.OpacityProperty);
            return;
        }

        // Скрыт с создания: первый кадр рисуется раньше Loaded (приоритет
        // отрисовки выше), и без этого раздел успевал показаться целиком,
        // а проявление шло уже по видимому — от 0,92 к 1 (замер 28.09,
        // владелец: «анимации пропали»). Через пять секунд, если так и не
        // дождались, проявится сам.
        page.BeginAnimation(UIElement.OpacityProperty, HoldZero);

        // Время проявления — сумма шагов кадров, и шаг не больше MaxStep: кадр,
        // на котором раздел был занят, проявление не перепрыгивает, а пережидает.
        // По часам «VPN» проявлялся рывком (замер 09.11, настройки владельца):
        // подписки ложатся в окно уже после Loaded, кадр посреди проявления шёл
        // 40–46 мс, и прозрачность прыгала на 0,26–0,34 за кадр; первый заход
        // (раздел строится ~0,3 с) проявления не видел вовсе — второй кадр
        // приходил, когда 240 мс уже вышли.
        double length = Math.Max(16.0, 200.0 / Speed);
        const double MaxStep = 17;

        var clock = new Stopwatch();
        TimeSpan last = default;
        double run = 0;

        Action? detachAction = null;
        void Detach()
        {
            page.Loaded -= Start;
            page.Unloaded -= Cleanup;
            CompositionTarget.Rendering -= Frame;
            if (detachAction is not null && ReferenceEquals(page.GetValue(PageDetachProperty), detachAction))
                page.ClearValue(PageDetachProperty);
        }

        detachAction = Detach;
        page.SetValue(PageDetachProperty, detachAction);

        void Frame(object? sender, EventArgs e)
        {
            if (GetGeneration(page) != gen)
            {
                Detach();
                return;
            }

            // Время кадра, а не часы: кадры отрисовки приходят и по два на одно
            // время (после перекладки) — такой шага не даёт.
            var at = (e as RenderingEventArgs)?.RenderingTime ?? clock.Elapsed;

            if (!clock.IsRunning)
            {
                page.BeginAnimation(UIElement.OpacityProperty, null);
                page.Opacity = 0;
                clock.Start();
                last = at;
                return;
            }

            run += Math.Clamp((at - last).TotalMilliseconds, 0, MaxStep);
            last = at;

            double x = Math.Min(1, run / length);

            if (x >= 1)
            {
                Detach();
                page.ClearValue(UIElement.OpacityProperty);
                return;
            }

            double inv = 1 - x;
            page.Opacity = 1 - inv * inv * inv;
        }

        void Cleanup(object sender, RoutedEventArgs e)
        {
            Detach();
            // Снимаем 5-секундную страхующую анимацию и локальную непрозрачность,
            // чтобы выгруженный на полпути раздел не держал часы WPF и не залипал
            // в полупрозрачном состоянии при повторном показе.
            if (GetGeneration(page) == gen)
            {
                page.BeginAnimation(UIElement.OpacityProperty, null);
                page.ClearValue(UIElement.OpacityProperty);
            }
        }

        void Start(object sender, RoutedEventArgs e)
        {
            page.Loaded -= Start;
            if (GetGeneration(page) == gen)
                CompositionTarget.Rendering += Frame;
        }

        page.Unloaded += Cleanup;

        // Если раздел уже загружен (повторный вызов на живом элементе),
        // Loaded больше не придёт — запускаем проявление сразу со следующего кадра.
        if (page.IsLoaded)
            CompositionTarget.Rendering += Frame;
        else
            page.Loaded += Start;
    }

    /// <summary>Угасает (и при необходимости слегка уезжает) и прячется; без анимации — сразу.</summary>
    public static void Leave(FrameworkElement element, Action? after = null, double dy = 0, int ms = 150)
    {
        if (element.Visibility != Visibility.Visible)
        {
            Cancel(element);
            after?.Invoke();
            return;
        }

        if (element.GetValue(PageDetachProperty) is Action pageDetach)
        {
            element.ClearValue(PageDetachProperty);
            pageDetach();
        }

        int gen = NextGeneration(element);

        if (!Enabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.ClearValue(UIElement.OpacityProperty);
            if (element.RenderTransform is TranslateTransform { IsFrozen: false } reset)
            {
                reset.BeginAnimation(TranslateTransform.XProperty, null);
                reset.BeginAnimation(TranslateTransform.YProperty, null);
                reset.X = 0;
                reset.Y = 0;
            }
            element.Visibility = Visibility.Collapsed;
            after?.Invoke();
            return;
        }

        double fromOpacity = element.Opacity;
        var duration = ScaleDuration(ms);
        // Удерживаем конечные 0 и dy до срабатывания Completed (без FillBehavior.Stop):
        // Completed сразу снимает часы и прячет элемент, а без Stop исключается
        // однокадровая вспышка возврата в Opacity=1 между завершением анимации и Collapsed.
        var fade = new DoubleAnimation(fromOpacity, 0, duration)
        {
            EasingFunction = EaseIn,
        };

        TranslateTransform? shift = null;
        if (dy != 0 && Glass.Image is null
            && element.RenderTransform is null or MatrixTransform { Matrix.IsIdentity: true } or TranslateTransform)
        {
            shift = element.RenderTransform as TranslateTransform;
            if (shift is null || shift.IsFrozen)
            {
                shift = new TranslateTransform();
                element.RenderTransform = shift;
            }

            var slideOut = new DoubleAnimation(shift.Y, dy, duration)
            {
                EasingFunction = EaseIn,
            };
            slideOut.Freeze();
            shift.BeginAnimation(TranslateTransform.YProperty, slideOut);
        }

        fade.Completed += (_, _) =>
        {
            // За время угасания элемент могли показать заново (Arrive/Cancel) —
            // устаревший Completed не имеет права его прятать.
            if (GetGeneration(element) != gen)
                return;

            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.ClearValue(UIElement.OpacityProperty);

            if (shift is not null)
            {
                shift.BeginAnimation(TranslateTransform.YProperty, null);
                shift.Y = 0;
            }

            element.Visibility = Visibility.Collapsed;
            after?.Invoke();
        };

        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }
}

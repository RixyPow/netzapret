using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace NetZapret.Gui;

/// <summary>
/// Синхронизирует цвет системного заголовка окна (DWM dark/light mode) с активной темой
/// для главного и всех вторичных окон, включая переключение светлой и тёмной тем на лету.
/// </summary>
internal static class TitleBarTheme
{
    private const int UseImmersiveDarkMode = 20;

    private static readonly DependencyProperty AttachedProperty = DependencyProperty.RegisterAttached(
        "Attached",
        typeof(bool),
        typeof(TitleBarTheme),
        new PropertyMetadata(false));

    private static int _registered;

    [DllImport("dwmapi.dll", SetLastError = true)]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    /// <summary>
    /// Регистрирует глобальный обработчик для всех окон приложения: включает
    /// <see cref="UIElement.UseLayoutRoundingProperty"/>, ClearType и синхронизацию заголовка DWM.
    /// </summary>
    public static void RegisterGlobal()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0)
            return;

        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnAnyWindowLoaded));

        // До Loaded: при создании окна стараемся поймать раннюю активацию, чтобы
        // диалоги в тёмной теме не вспыхивали белой рамкой DWM.
        EventManager.RegisterClassHandler(
            typeof(Window),
            UIElement.GotFocusEvent,
            new RoutedEventHandler(OnAnyWindowLoaded));
    }

    /// <summary>
    /// Подписывает окно на синхронизацию заголовка DWM (вызывается из конструктора
    /// окна, чтобы окрасить рамку ещё в <c>SourceInitialized</c> без белой вспышки).
    /// </summary>
    public static void Follow(Window window)
    {
        if (window is null || (bool)window.GetValue(AttachedProperty))
            return;

        if (window.WindowStyle == WindowStyle.None)
            return;

        window.SetValue(AttachedProperty, true);
        if (!window.UseLayoutRounding)
            window.UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(window, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(window, TextRenderingMode.ClearType);

        void OnThemeChanged()
        {
            if (window.Dispatcher.HasShutdownStarted || window.Dispatcher.HasShutdownFinished)
            {
                Themes.Changed -= OnThemeChanged;
                return;
            }

            if (!window.CheckAccess())
            {
                try { window.Dispatcher.BeginInvoke(OnThemeChanged); } catch (Exception) { }
                return;
            }

            Apply(window);
        }

        window.SourceInitialized += (_, _) => Apply(window);
        window.Loaded += (_, _) => Motion.WindowOpen(window);
        window.IsVisibleChanged += (_, _) =>
        {
            if (window.IsVisible && window.IsLoaded)
                Motion.WindowOpen(window);
        };
        Themes.Changed += OnThemeChanged;
        window.Closed += (_, _) => Themes.Changed -= OnThemeChanged;

        if (new WindowInteropHelper(window).Handle != nint.Zero)
            Apply(window);
    }

    private static void OnAnyWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window || window.WindowStyle == WindowStyle.None)
            return;

        Follow(window);
    }

    internal static void Apply(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == nint.Zero)
                return;

            int enabled = Themes.IsDark ? 1 : 0;
            DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref enabled, sizeof(int));
        }
        catch (Exception)
        {
            // Оформление заголовка не стоит того, чтобы из-за него не открылось окно.
        }
    }
}

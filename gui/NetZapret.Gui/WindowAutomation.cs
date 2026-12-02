using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Interop;
using NetZapret.Core;

namespace NetZapret.Gui;

/// <summary>
/// Управляет отдачей дерева элементов окна клиентам UI Automation.
/// </summary>
/// <remarks>
/// <para>
/// Замер 09.11: сторонний клиент UI Automation обходит ~2300 узлов дерева окна
/// и держит поток окна 1,1–2,8 с на переходах между вкладками. Узел окна без
/// дочерних элементов сводит обход к 7 узлам и 7 мс.
/// </para>
/// <para>
/// По умолчанию обход дерева отключён (<see cref="AppSettings.UiAutomation"/> = <c>false</c>),
/// но автоматически включается при активном экранном дикторе Windows (<c>SPI_GETSCREENREADER</c>),
/// чтобы окно оставалось доступным без ручной настройки. Переключение опции в «Ещё»
/// сбрасывает кэш дочерних узлов у открытых окон сразу.
/// </para>
/// </remarks>
internal static class WindowAutomation
{
    private const uint SpiGetScreenReader = 0x0046;
    private const uint SpiSetScreenReader = 0x0047;
    private const int WmSettingChange = 0x001A;
    private const long ScreenReaderCacheMs = 2000;

    private static readonly object Gate = new();
    private static readonly List<WeakReference<Window>> Tracked = [];

    private static bool? _enabled;
    private static bool _screenReader;
    private static long _screenReaderAt = -ScreenReaderCacheMs;

    /// <summary>Проверка системного флага экранного диктора; подменяется тестами.</summary>
    internal static Func<bool> ScreenReaderProbe { get; set; } = QueryScreenReader;

    /// <summary>Выбор пользователя из настроек; читается лениво и обновляется сразу при переключении.</summary>
    public static bool Enabled => _enabled ??= ReadSetting();

    /// <summary>Нужно ли сейчас отдавать дерево элементов окна клиентам UI Automation.</summary>
    public static bool Exposed => ShouldExpose(Enabled, ScreenReaderActive());

    /// <summary>Чистое правило решения: ручной тумблер либо активный экранный диктор Windows.</summary>
    internal static bool ShouldExpose(bool setting, bool screenReaderActive) => setting || screenReaderActive;

    /// <summary>Активен ли экранный диктор Windows (<c>SPI_GETSCREENREADER</c>).</summary>
    public static bool ScreenReaderActive()
    {
        long now = Environment.TickCount64;

        if (now - _screenReaderAt < ScreenReaderCacheMs)
            return _screenReader;

        bool active = ScreenReaderProbe();
        _screenReader = active;
        _screenReaderAt = now;
        return active;
    }

    /// <summary>Создаёт узел UI Automation для окна с учётом политики отдачи дерева.</summary>
    public static AutomationPeer PeerFor(Window window)
    {
        Track(window);
        return new QuietWindowAutomationPeer(window);
    }

    /// <summary>Применяет новое значение настройки и сразу сбрасывает кэш узлов у открытых окон.</summary>
    public static void Apply(bool enabled)
    {
        _enabled = enabled;
        InvalidateScreenReaderCache();
        ResetOpenWindows();
    }

    /// <summary>Сбрасывает кэш экранного диктора (для тестов и смены системных настроек).</summary>
    internal static void InvalidateScreenReaderCache() => _screenReaderAt = Environment.TickCount64 - ScreenReaderCacheMs;

    /// <summary>
    /// Слушает <c>WM_SETTINGCHANGE</c> (<c>SPI_SETSCREENREADER</c>) у окна, чтобы
    /// включение или выключение экранного диктора Windows срабатывало сразу,
    /// без переоткрытия окна.
    /// </summary>
    public static void WatchSettingChange(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;

        if (handle == nint.Zero || HwndSource.FromHwnd(handle) is not { } source)
            return;

        source.AddHook((nint _, int msg, nint wParam, nint _, ref bool _) =>
        {
            if (msg == WmSettingChange && (uint)wParam == SpiSetScreenReader)
            {
                InvalidateScreenReaderCache();

                if (UIElementAutomationPeer.FromElement(window) is { } peer)
                    peer.ResetChildrenCache();
            }

            return nint.Zero;
        });
    }

    private static void Track(Window window)
    {
        lock (Gate)
        {
            for (int i = Tracked.Count - 1; i >= 0; i--)
            {
                if (!Tracked[i].TryGetTarget(out var existing))
                    Tracked.RemoveAt(i);
                else if (ReferenceEquals(existing, window))
                    return;
            }

            Tracked.Add(new WeakReference<Window>(window));
        }
    }

    private static void ResetOpenWindows()
    {
        List<Window> live = [];

        lock (Gate)
        {
            for (int i = Tracked.Count - 1; i >= 0; i--)
            {
                if (Tracked[i].TryGetTarget(out var window))
                    live.Add(window);
                else
                    Tracked.RemoveAt(i);
            }
        }

        foreach (var window in live)
        {
            var dispatcher = window.Dispatcher;

            if (dispatcher.HasShutdownStarted)
                continue;

            if (dispatcher.CheckAccess())
            {
                if (UIElementAutomationPeer.FromElement(window) is { } peer)
                    peer.ResetChildrenCache();
            }
            else
            {
                _ = dispatcher.BeginInvoke(() =>
                {
                    if (UIElementAutomationPeer.FromElement(window) is { } peer)
                        peer.ResetChildrenCache();
                });
            }
        }
    }

    private static bool ReadSetting()
    {
        try
        {
            return AppSettings.Load(AppSettings.DefaultPath).UiAutomation;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool QueryScreenReader()
    {
        try
        {
            return SystemParametersInfo(SpiGetScreenReader, 0, out bool active, 0) && active;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, out bool result, uint winIni);

    private sealed class QuietWindowAutomationPeer(Window owner) : WindowAutomationPeer(owner)
    {
        protected override List<AutomationPeer> GetChildrenCore() =>
            Exposed ? base.GetChildrenCore() : [];
    }
}

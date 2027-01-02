using System.Runtime.Versioning;
using System.Threading;

namespace NetZapret.App;

/// <summary>
/// Держит окно Avalonia в одном экземпляре на Windows и принимает сигналы
/// показа окна (повторный запуск) и штатного выхода (<c>--quit</c>).
/// </summary>
/// <remarks>
/// На Linux именованные события <see cref="EventWaitHandle"/> в .NET не поддерживаются,
/// поэтому на не-Windows методы работают как безопасная заглушка до появления IPC-перехвата.
/// </remarks>
internal static class SingleInstance
{
    private const string Held = @"Local\NetZapret.App.interface";
    private const string Wake = @"Local\NetZapret.App.interface.show";
    private const string Leave = @"Local\NetZapret.App.interface.quit";

    private static Mutex? _mutex;
    private static EventWaitHandle? _wake;
    private static EventWaitHandle? _leave;
    private static RegisteredWaitHandle? _watch;
    private static RegisteredWaitHandle? _leaveWatch;

    /// <summary>Занимает место единственного интерфейса; возвращает <c>false</c>, если окно уже запущено.</summary>
    public static bool Claim()
    {
        if (!OperatingSystem.IsWindows())
            return true;

        return ClaimWindows();
    }

    /// <summary>Просит уже запущенный экземпляр показать и активировать окно.</summary>
    public static void RequestShow()
    {
        if (!OperatingSystem.IsWindows())
            return;

        RequestShowWindows();
    }

    /// <summary>Регистрирует обработчик сигнала показа окна.</summary>
    public static void OnShowRequested(Action show)
    {
        if (_wake is null)
            return;

        _watch = ThreadPool.RegisterWaitForSingleObject(
            _wake,
            (_, _) => show(),
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    /// <summary>Просит запущенный экземпляр закрыться и ждёт освобождения мьютекса.</summary>
    public static bool RequestQuit(TimeSpan wait)
    {
        if (!OperatingSystem.IsWindows())
            return true;

        return RequestQuitWindows(wait);
    }

    /// <summary>Регистрирует обработчик сигнала штатного выхода.</summary>
    public static void OnQuitRequested(Action quit)
    {
        if (_leave is null)
            return;

        _leaveWatch = ThreadPool.RegisterWaitForSingleObject(
            _leave,
            (_, _) => quit(),
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    /// <summary>Освобождает дескрипторы при завершении приложения.</summary>
    public static void Release()
    {
        try
        {
            _watch?.Unregister(null);
            _leaveWatch?.Unregister(null);
        }
        catch (Exception)
        {
        }

        _watch = null;
        _leaveWatch = null;

        _wake?.Dispose();
        _wake = null;

        _leave?.Dispose();
        _leave = null;

        if (_mutex is not null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (Exception)
            {
            }

            _mutex.Dispose();
            _mutex = null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool ClaimWindows()
    {
        try
        {
            _mutex = new Mutex(initiallyOwned: true, Held, out var first);

            if (!first)
            {
                _mutex.Dispose();
                _mutex = null;
                return false;
            }

            _wake = new EventWaitHandle(false, EventResetMode.AutoReset, Wake);
            _leave = new EventWaitHandle(false, EventResetMode.AutoReset, Leave);
            return true;
        }
        catch (Exception)
        {
            // Ошибка создания именованного объекта не должна мешать запуску окна.
            return true;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RequestShowWindows()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(Wake, out var wake))
                return;

            using (wake)
                wake.Set();
        }
        catch (Exception)
        {
            // Первый экземпляр мог завершиться между проверкой и сигналом.
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool RequestQuitWindows(TimeSpan wait)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(Leave, out var leave))
                return true;

            using (leave)
                leave.Set();

            if (!Mutex.TryOpenExisting(Held, out var held))
                return true;

            using (held)
            {
                bool owned;

                try
                {
                    owned = held.WaitOne(wait);
                }
                catch (AbandonedMutexException)
                {
                    owned = true;
                }

                if (owned)
                    held.ReleaseMutex();

                return owned;
            }
        }
        catch (Exception)
        {
            return false;
        }
    }
}

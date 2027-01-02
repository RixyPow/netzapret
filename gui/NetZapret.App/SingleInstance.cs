using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;

namespace NetZapret.App;

/// <summary>
/// Держит окно Avalonia в одном экземпляре на Windows и Linux и принимает сигналы
/// показа окна (повторный запуск) и штатного выхода (<c>--quit</c>).
/// </summary>
/// <remarks>
/// На Windows используются именованный <see cref="Mutex"/> и <see cref="EventWaitHandle"/>.
/// На Linux — эксклюзивный замок файла (<c>flock</c> через <see cref="FileShare.None"/>,
/// автоматически снимаемый ядром при падении) и локальный Unix Domain Socket (<c>0600</c>)
/// в <c>$XDG_RUNTIME_DIR</c> для мгновенных команд <c>show</c> и <c>quit</c>.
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

    private static UnixSingleInstanceHost? _unixHost;

    /// <summary>Занимает место единственного интерфейса; возвращает <c>false</c>, если окно уже запущено.</summary>
    public static bool Claim()
    {
        if (OperatingSystem.IsWindows())
            return ClaimWindows();

        var (lockPath, socketPath) = DefaultUnixPaths();
        var host = new UnixSingleInstanceHost(lockPath, socketPath);
        if (!host.TryClaim())
        {
            host.Dispose();
            return false;
        }

        _unixHost = host;
        return true;
    }

    /// <summary>Просит уже запущенный экземпляр показать и активировать окно.</summary>
    public static void RequestShow()
    {
        if (OperatingSystem.IsWindows())
        {
            RequestShowWindows();
            return;
        }

        var (_, socketPath) = DefaultUnixPaths();
        UnixSingleInstanceHost.SendCommand(socketPath, "show", TimeSpan.FromSeconds(2));
    }

    /// <summary>Регистрирует обработчик сигнала показа окна.</summary>
    public static void OnShowRequested(Action show)
    {
        if (OperatingSystem.IsWindows())
        {
            if (_wake is null)
                return;

            _watch = ThreadPool.RegisterWaitForSingleObject(
                _wake,
                (_, _) => show(),
                state: null,
                Timeout.Infinite,
                executeOnlyOnce: false);
            return;
        }

        _unixHost?.OnShowRequested(show);
    }

    /// <summary>Просит запущенный экземпляр закрыться и ждёт освобождения замка.</summary>
    public static bool RequestQuit(TimeSpan wait)
    {
        if (OperatingSystem.IsWindows())
            return RequestQuitWindows(wait);

        var (lockPath, socketPath) = DefaultUnixPaths();
        return UnixSingleInstanceHost.RequestQuit(lockPath, socketPath, wait);
    }

    /// <summary>Регистрирует обработчик сигнала штатного выхода.</summary>
    public static void OnQuitRequested(Action quit)
    {
        if (OperatingSystem.IsWindows())
        {
            if (_leave is null)
                return;

            _leaveWatch = ThreadPool.RegisterWaitForSingleObject(
                _leave,
                (_, _) => quit(),
                state: null,
                Timeout.Infinite,
                executeOnlyOnce: false);
            return;
        }

        _unixHost?.OnQuitRequested(quit);
    }

    /// <summary>Освобождает дескрипторы при завершении приложения.</summary>
    public static void Release()
    {
        if (!OperatingSystem.IsWindows())
        {
            var host = Interlocked.Exchange(ref _unixHost, null);
            host?.Dispose();
            return;
        }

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

    private static (string LockPath, string SocketPath) DefaultUnixPaths()
    {
        var dir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            dir = Path.GetTempPath();

        var userSuffix = Environment.UserName;
        if (string.IsNullOrWhiteSpace(userSuffix))
            userSuffix = "user";

        var safeUser = new string(userSuffix.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (safeUser.Length == 0)
            safeUser = "user";

        var baseName = $"netzapret-app-{safeUser}";
        return (Path.Combine(dir, baseName + ".lock"), Path.Combine(dir, baseName + ".sock"));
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

/// <summary>
/// Переиспользуемый механизм единственного экземпляра на Unix Domain Socket + <c>FileShare.None</c>
/// (выделен отдельно, чтобы проверяться юнит-тестами с временными путями).
/// </summary>
internal sealed class UnixSingleInstanceHost : IDisposable
{
    private readonly string _lockPath;
    private readonly string _socketPath;
    private FileStream? _lockStream;
    private Socket? _listener;
    private CancellationTokenSource? _cts;
    private Action? _onShow;
    private Action? _onQuit;
    private int _disposed;

    public UnixSingleInstanceHost(string lockPath, string socketPath)
    {
        _lockPath = lockPath;
        _socketPath = socketPath;
    }

    public bool TryClaim()
    {
        try
        {
            var dir = Path.GetDirectoryName(_lockPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            _lockStream = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var pidBytes = Encoding.ASCII.GetBytes(Environment.ProcessId.ToString());
            _lockStream.SetLength(0);
            _lockStream.Write(pidBytes);
            _lockStream.Flush(flushToDisk: true);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        StartListener();
        return true;
    }

    public void OnShowRequested(Action show) => Volatile.Write(ref _onShow, show);

    public void OnQuitRequested(Action quit) => Volatile.Write(ref _onQuit, quit);

    public static bool SendCommand(string socketPath, string command, TimeSpan timeout)
    {
        // На Linux File.Exists возвращает false для Unix Domain Socket (S_IFSOCK),
        // поэтому проверяем существование через Path.Exists (поймано вживую на Ubuntu 24.04 02.01.2027).
        if (!Path.Exists(socketPath))
            return false;

        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var cts = new CancellationTokenSource(timeout);
            socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token).AsTask().GetAwaiter().GetResult();

            var bytes = Encoding.UTF8.GetBytes(command + "\n");
            socket.Send(bytes);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool RequestQuit(string lockPath, string socketPath, TimeSpan wait)
    {
        if (!Path.Exists(lockPath) && !Path.Exists(socketPath))
            return true;

        SendCommand(socketPath, "quit", TimeSpan.FromSeconds(2));

        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < wait)
        {
            try
            {
                using var probe = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                Thread.Sleep(40);
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        return false;
    }

    private void StartListener()
    {
        try
        {
            if (Path.Exists(_socketPath))
                File.Delete(_socketPath);

            var sockDir = Path.GetDirectoryName(_socketPath);
            if (!string.IsNullOrEmpty(sockDir))
                Directory.CreateDirectory(sockDir);

            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(_socketPath));

            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception)
                {
                }
            }

            listener.Listen(8);
            _listener = listener;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            _ = Task.Run(() => AcceptLoopAsync(listener, token));
        }
        catch (Exception)
        {
            // Ошибка создания управляющего сокета не мешает работе замка единственного экземпляра.
        }
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Socket? client = null;
            try
            {
                client = await listener.AcceptAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (token.IsCancellationRequested)
                    break;
                continue;
            }

            using (client)
            {
                try
                {
                    using var stream = new NetworkStream(client, ownsSocket: false);
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                    var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    var command = line?.Trim().ToLowerInvariant();

                    if (command == "show")
                        Volatile.Read(ref _onShow)?.Invoke();
                    else if (command == "quit")
                        Volatile.Read(ref _onQuit)?.Invoke();
                }
                catch (Exception)
                {
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _cts?.Cancel(); } catch (Exception) { }
        try { _listener?.Dispose(); } catch (Exception) { }
        try { _cts?.Dispose(); } catch (Exception) { }

        _listener = null;
        _cts = null;

        try
        {
            if (Path.Exists(_socketPath))
                File.Delete(_socketPath);
        }
        catch (Exception)
        {
        }

        try { _lockStream?.Dispose(); } catch (Exception) { }
        _lockStream = null;
    }
}

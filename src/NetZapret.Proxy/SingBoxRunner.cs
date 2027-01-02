using System.Diagnostics;
using System.Net.Sockets;
using NetZapret.Core;
using NetZapret.Core.Diagnostics;

namespace NetZapret.Proxy;

/// <summary>
/// Запускает и останавливает процесс sing-box.
/// </summary>
/// <remarks>
/// <para>
/// Используется и пробником, и супервизором. Готовность определяется не фактом
/// «процесс жив», а тем, что инбаунд принимает соединения: sing-box стартует
/// асинхронно и может упасть уже после запуска — например, не найдя сервер.
/// </para>
/// <para>
/// Лог пишется самим sing-box в файл через <c>log.output</c>, а не читается
/// из stdout: при заданном output в stdout не попадает ничего, а разбирать
/// два источника незачем.
/// </para>
/// </remarks>
public sealed class SingBoxRunner : IAsyncDisposable
{
    private readonly string _executablePath;
    private readonly string _configPath;
    private readonly object _sync = new();
    private IEngineProcess? _process;
    private int? _registeredPid;
    private bool _disposed;

    public SingBoxRunner(string executablePath, string configPath)
    {
        _executablePath = executablePath;
        _configPath = configPath;
    }

    public int? ProcessId
    {
        get
        {
            lock (_sync)
                return _process is { HasExited: false } ? _process.Id : null;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
                return _process is { HasExited: false };
        }
    }

    /// <summary>Код возврата, если процесс уже завершился.</summary>
    public int? ExitCode
    {
        get
        {
            lock (_sync)
                return _process is { HasExited: true } ? _process.ExitCode : null;
        }
    }

    /// <summary>
    /// Запускает процесс и ждёт, пока указанный порт не начнёт принимать соединения.
    /// </summary>
    /// <returns><c>true</c>, если инбаунд ответил до истечения таймаута.</returns>
    public async Task<bool> StartAsync(int readinessPort, TimeSpan timeout, CancellationToken cancellationToken)
    {
        IEngineProcess? previous = null;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_process is { HasExited: false })
                throw new InvalidOperationException("Процесс уже запущен.");

            previous = _process;
            _process = null;
            UnregisterProcessLocked();
        }

        previous?.Dispose();

        var startInfo = new ProcessStartInfo
        {
            FileName = _executablePath,
            ArgumentList = { "run", "-c", Path.GetFullPath(_configPath) },
            // Рабочий каталог — рядом с движком, чтобы относительные пути sing-box
            // разрешались от его папки (сам драйвер Wintun встроен в sing-box.exe).
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(_executablePath)) ?? ".",
            UseShellExecute = false,
            CreateNoWindow = true,
            // stdout/stderr не перенаправляем: sing-box пишет в log.output, а
            // нечитаемый канал Windows (4 КБ) способен подвесить дочерний процесс.
        };

        var started = EngineLauncher.Start(this, startInfo)
            ?? throw new InvalidOperationException($"Не удалось запустить {_executablePath}.");

        lock (_sync)
        {
            if (_disposed)
            {
                try { started.Kill(entireProcessTree: true); } catch (Exception) { }
                started.Dispose();
                throw new ObjectDisposedException(nameof(SingBoxRunner));
            }

            _process = started;
            _registeredPid = started.Id;
            EphemeralProcesses.Register(_registeredPid.Value);
        }

        return await WaitForPortAsync(started, readinessPort, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Проверяет, что порт принимает соединения. Это и есть функциональная
    /// проверка живости для супервизора.
    /// </summary>
    public static async Task<bool> IsPortAcceptingAsync(int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<bool> WaitForPortAsync(IEngineProcess process, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // Если пробный sing-box упал сразу после запуска (невалидный ключ/порт занят),
        // отменяем текущий TCP-connect и задержку опроса немедленно, не выжидая 500+200 мс.
        using var waitExitCts = new CancellationTokenSource();
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        _ = process.WaitForExitAsync(waitExitCts.Token).ContinueWith(
            static (t, state) =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    try { ((CancellationTokenSource)state!).Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            },
            attemptCts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            return await WaitForReadyAsync(
                isAlive: () =>
                {
                    lock (_sync)
                        return !_disposed && ReferenceEquals(_process, process) && !process.HasExited;
                },
                isPortAccepting: ct => IsPortAcceptingAsync(port, TimeSpan.FromMilliseconds(500), ct),
                timeout,
                pollInterval: TimeSpan.FromMilliseconds(200),
                attemptCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            waitExitCts.Cancel();
        }
    }

    /// <summary>
    /// Ждёт, пока порт начнёт принимать соединения, перепроверяя живость процесса
    /// и до, и после успешного TCP-подключения: если порт держал чужой процесс,
    /// наш <c>sing-box</c> мог упасть с <c>address already in use</c> прямо во время опроса
    /// (отчёт NZ-F03E89, 22.12.2026).
    /// </summary>
    internal static async Task<bool> WaitForReadyAsync(
        Func<bool> isAlive,
        Func<CancellationToken, Task<bool>> isPortAccepting,
        TimeSpan timeout,
        TimeSpan pollInterval,
        CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();

        while (elapsed.Elapsed < timeout)
        {
            if (!isAlive())
                return false;

            if (await isPortAccepting(cancellationToken).ConfigureAwait(false))
                return isAlive();

            if (!isAlive())
                return false;

            if (elapsed.Elapsed >= timeout)
                break;

            await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    public async Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        IEngineProcess? proc;
        lock (_sync)
        {
            proc = _process;
            if (proc is null || proc.HasExited)
            {
                UnregisterProcessLocked();
                return;
            }
        }

        // sing-box не обрабатывает сигналы в Windows-консоли без своего окна,
        // поэтому завершаем принудительно. Состояние он на диске не держит,
        // а TUN-адаптер удаляется вместе с процессом.
        try
        {
            proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync(cancellationToken).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Процесс мог завершиться сам между проверкой и вызовом.
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_process, proc))
                    UnregisterProcessLocked();
            }
        }
    }

    private void UnregisterProcessLocked()
    {
        if (_registeredPid is { } pid)
        {
            _registeredPid = null;
            EphemeralProcesses.Unregister(pid);
        }
    }

    public async ValueTask DisposeAsync()
    {
        IEngineProcess? proc;
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            proc = _process;
        }

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
            }
        }

        lock (_sync)
        {
            UnregisterProcessLocked();
            _process = null;
        }

        proc?.Dispose();
    }
}

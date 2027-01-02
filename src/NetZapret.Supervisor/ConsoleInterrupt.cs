using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NetZapret.Supervisor;

/// <summary>
/// Ctrl+C в консоль дочернего процесса — штатная остановка вместо <c>Kill</c>.
/// </summary>
/// <remarks>
/// <para>
/// Ради sing-box: файл кэша он дописывает до конца только при штатном выходе.
/// Пары «подставной адрес — имя» уходят в файл сразу, а указатель следующего
/// адреса — таймером, который каждый новый адрес откладывает заново, или
/// при закрытии. Нет указателя при запуске — таблица стирается
/// (<c>dns/transport/fakeip/store.go</c>), и после перезапуска имена «через VPN»
/// получают другие адреса, а браузер со старыми в кэше упирается в отказ.
/// Замер 20.10 на 2.7.3: <c>Kill</c> через 2 с после трёх имён — раздача
/// с начала, github получил адрес rutracker.
/// </para>
/// <para>
/// Окно без своей консоли послать Ctrl+C чужому процессу может только из его
/// консоли: подсоединиться к ней, послать, отсоединиться. Сигнал получают все
/// процессы консоли, и мы тоже, — на это время стоит свой обработчик, который
/// его глотает. Глушить Ctrl+C пустым обработчиком (<c>null</c>) нельзя: этот
/// признак наследуют дочерние процессы, и следующий sing-box сигнал бы уже
/// не услышал. Процесс со своей консолью (<c>nz</c>, тесты) к чужой не
/// подсоединится — тогда ответ «не вышло», и остановка идёт прежним путём.
/// </para>
/// </remarks>
public static class ConsoleInterrupt
{
    private const uint CtrlCEvent = 0;
    private const int SigInt = 2;

    /// <summary>Одна консоль на процесс: два подсоединения разом невозможны.</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Держится полем: иначе сборщик мусора уберёт делегат, пока Windows его зовёт.</summary>
    private static readonly HandlerRoutine Swallow = _ => true;

    /// <summary>Итог попытки мягкой остановки по Ctrl+C.</summary>
    public sealed record StopResult(bool Stopped, string? Reason, int ElapsedMs);

    /// <summary>
    /// Шлёт Ctrl+C и ждёт выхода; <c>true</c> — процесс вышел сам.
    /// </summary>
    public static async Task<bool> StopAsync(Process process, TimeSpan wait, CancellationToken cancellationToken) =>
        (await StopDetailedAsync(process, wait, cancellationToken).ConfigureAwait(false)).Stopped;

    /// <summary>
    /// Шлёт Ctrl+C, ждёт выхода и возвращает причину отказа для журнала.
    /// </summary>
    public static async Task<StopResult> StopDetailedAsync(Process process, TimeSpan wait, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return await StopUnixAsync(process, wait, cancellationToken).ConfigureAwait(false);

        await Gate.WaitAsync(cancellationToken);
        var sw = Stopwatch.StartNew();

        try
        {
            if (!AttachConsole((uint)process.Id))
            {
                int err = Marshal.GetLastWin32Error();
                return new StopResult(false, $"AttachConsole отказал (Win32 {err})", (int)sw.ElapsedMilliseconds);
            }

            bool sent = false;
            var sinceSend = new Stopwatch();

            try
            {
                SetConsoleCtrlHandler(Swallow, true);

                if (!GenerateConsoleCtrlEvent(CtrlCEvent, 0))
                {
                    int err = Marshal.GetLastWin32Error();
                    return new StopResult(false, $"GenerateConsoleCtrlEvent отказал (Win32 {err})", (int)sw.ElapsedMilliseconds);
                }

                sent = true;
                sinceSend.Start();

                try
                {
                    await process.WaitForExitAsync(cancellationToken).WaitAsync(wait, cancellationToken);
                }
                catch (TimeoutException)
                {
                }

                sw.Stop();
                if (process.HasExited)
                    return new StopResult(true, null, (int)sw.ElapsedMilliseconds);

                return new StopResult(false, $"не вышел за {wait.TotalSeconds:0.#} с", (int)sw.ElapsedMilliseconds);
            }
            finally
            {
                FreeConsole();

                // Сигнал доставляется своим потоком и может прийти к нам чуть
                // позже — снять обработчик раньше значило бы погасить сигналом себя.
                // Но если сигнал не посылался или после него уже прошло >= 200 мс,
                // лишняя пауза на каждом перезапуске не нужна.
                if (sent)
                {
                    int remainMs = 200 - (int)sinceSend.ElapsedMilliseconds;
                    if (remainMs > 0)
                        await Task.Delay(remainMs, CancellationToken.None);
                }

                SetConsoleCtrlHandler(Swallow, false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new StopResult(false, ex.GetBaseException().Message, (int)sw.ElapsedMilliseconds);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Мягкая остановка дочернего процесса на не-Windows через POSIX <c>SIGINT</c>:
    /// позволяет sing-box штатно закрыть кэш FakeIP без Win32-консоли.
    /// </summary>
    private static async Task<StopResult> StopUnixAsync(Process process, TimeSpan wait, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();

        try
        {
            if (process.HasExited)
                return new StopResult(true, null, 0);

            int pid = process.Id;

            // В POSIX kill(0, sig) бьёт всю группу процессов, а kill(-1, sig) —
            // все доступные процессы пользователя, поэтому допускаем только положительный PID.
            if (pid <= 0)
                return new StopResult(false, "некорректный PID процесса", (int)sw.ElapsedMilliseconds);

            if (PosixKill(pid, SigInt) != 0)
            {
                int err = Marshal.GetLastPInvokeError();

                if (process.HasExited)
                    return new StopResult(true, null, (int)sw.ElapsedMilliseconds);

                return new StopResult(false, $"kill(SIGINT) отказал (errno {err})", (int)sw.ElapsedMilliseconds);
            }

            try
            {
                await process.WaitForExitAsync(cancellationToken).WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            sw.Stop();
            if (process.HasExited)
                return new StopResult(true, null, (int)sw.ElapsedMilliseconds);

            return new StopResult(false, $"не вышел за {wait.TotalSeconds:0.#} с", (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return new StopResult(false, $"SIGINT недоступен: {ex.GetBaseException().Message}", (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new StopResult(false, ex.GetBaseException().Message, (int)sw.ElapsedMilliseconds);
        }
    }

    private delegate bool HandlerRoutine(uint controlType);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int PosixKill(int pid, int sig);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(HandlerRoutine handler, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroupId);
}

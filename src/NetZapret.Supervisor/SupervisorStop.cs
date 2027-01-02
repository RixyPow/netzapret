using System.Runtime.InteropServices;

namespace NetZapret.Supervisor;

/// <summary>
/// Просьба к супервизору остановиться самому — именованным событием Windows
/// (а на не-Windows — через POSIX-сигналы <c>SIGTERM</c> и <c>SIGINT</c>).
/// </summary>
/// <remarks>
/// <para>
/// Окно гасило супервизор <c>Kill</c> всем деревом, а сам он работал
/// с <c>CancellationToken.None</c>: штатно остановиться ему было нечем.
/// Так мимо проходила и штатная остановка sing-box (<see cref="ConsoleInterrupt"/>,
/// <c>dc3d17e</c>), ради которой та и делалась: движок умирал вместе
/// с супервизором, не дописав файл кэша, — проверка 03.11 по журналу
/// владельца, перезапуск из окна в 15:47 после сборки с этой правкой.
/// </para>
/// <para>
/// Теперь окно сперва поднимает событие; супервизор отменяет свою работу,
/// и <see cref="ProcessSupervisor.RunAsync"/> гасит службы своим порядком.
/// Нет события (супервизор прежней сборки) или он не вышел в срок — окно
/// убивает его, как раньше.
/// </para>
/// </remarks>
public static class SupervisorStop
{
    private static readonly object Gate = new();

    /// <summary>Держится полем: событие живёт, пока жив процесс, иначе его некому поднять.</summary>
    private static EventWaitHandle? _listening;
    private static RegisteredWaitHandle? _registration;
    private static PosixSignalRegistration? _sigTerm;
    private static PosixSignalRegistration? _sigInt;
    private static CancellationTokenSource? _source;

    private static string Name(int processId) => $@"Local\NetZapret.Supervisor.Stop.{processId}";

    /// <summary>Токен, который отменится, когда этот процесс попросят остановиться.</summary>
    public static CancellationToken Listen()
    {
        lock (Gate)
        {
            // При повторном вызове Listen() освобождаем прежнюю регистрацию и хэндлы,
            // чтобы не копить утечки Win32 EventWaitHandle / RegisteredWaitHandle
            // и подписок PosixSignalRegistration.
            try { _registration?.Unregister(null); } catch (ObjectDisposedException) { }
            _registration = null;
            try { _listening?.Dispose(); } catch (ObjectDisposedException) { }
            _listening = null;
            try { _sigTerm?.Dispose(); } catch (ObjectDisposedException) { }
            _sigTerm = null;
            try { _sigInt?.Dispose(); } catch (ObjectDisposedException) { }
            _sigInt = null;
            try { _source?.Dispose(); } catch (ObjectDisposedException) { }
            _source = null;

            var source = new CancellationTokenSource();

            if (OperatingSystem.IsWindows())
            {
                var stop = new EventWaitHandle(false, EventResetMode.ManualReset, Name(Environment.ProcessId));

                _registration = ThreadPool.RegisterWaitForSingleObject(
                    stop,
                    static (state, _) =>
                    {
                        try { ((CancellationTokenSource)state!).Cancel(); }
                        catch (ObjectDisposedException) { }
                    },
                    source,
                    Timeout.Infinite,
                    executeOnlyOnce: true);
                _listening = stop;
            }
            else
            {
                // Именованные EventWaitHandle поддерживаются только на Windows; на Unix-системах
                // штатную остановку супервизора принимаем через SIGTERM и SIGINT.
                void OnSignal(PosixSignalContext context)
                {
                    // Перехватываем сигнал, чтобы супервизор успел штатно погасить службы
                    // и сохранить кэш движков до завершения процесса.
                    context.Cancel = true;
                    try { source.Cancel(); }
                    catch (ObjectDisposedException) { }
                }

                try { _sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal); }
                catch (PlatformNotSupportedException) { }

                try { _sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal); }
                catch (PlatformNotSupportedException) { }
            }

            _source = source;
            return source.Token;
        }
    }

    /// <summary>Просит процесс остановиться; <c>false</c> — он не слушает (или спросить не вышло).</summary>
    public static bool Ask(int processId)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            if (!EventWaitHandle.TryOpenExisting(Name(processId), out var stop))
                return false;

            using (stop)
                return stop.Set();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }
}

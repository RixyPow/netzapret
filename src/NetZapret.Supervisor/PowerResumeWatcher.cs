using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NetZapret.Supervisor;

/// <summary>
/// Отслеживает уход системы в спящий режим и пробуждение без оконного цикла сообщений:
/// на Windows через <c>PowerRegisterSuspendResumeNotification</c>, на Linux через системную
/// шину D-Bus (<c>org.freedesktop.login1.Manager.PrepareForSleep</c>).
/// </summary>
/// <remarks>
/// <para>
/// В Modern Standby Wi-Fi часто остаётся логически поднятым (<c>OperationalStatus.Up</c>),
/// поэтому <c>PhysicalNetwork.Up()</c> возвращает <c>true</c> даже при выключенном радиомодуле
/// (инцидент 10.12: в 13:28:17 система ушла в Modern Standby, а в 13:28:55 супервизор
/// запустил плановые проверки в спящую сеть и выставил ложные <c>Degraded</c> и <c>DnsDown</c>).
/// </para>
/// <para>
/// Колбэк Windows имеет жёсткий лимит времени (~2 с при <c>PBT_APMSUSPEND</c>), поэтому
/// внутри него выполняются только неблокирующие атомарные операции — без ввода-вывода,
/// журналов и сетевых вызовов.
/// </para>
/// </remarks>
internal sealed class PowerResumeWatcher : IDisposable
{
    internal const uint PbtApmSuspend = 0x0004;
    internal const uint PbtApmResumeSuspend = 0x0007;
    internal const uint PbtApmResumeAutomatic = 0x0012;

    private const uint DeviceNotifyCallback = 2;

    private readonly Action? _onResume;
    private readonly DeviceNotifyCallbackRoutine? _callback;
    private GCHandle _callbackHandle;
    private IntPtr _registrationHandle;
    private CancellationTokenSource? _linuxCts;
    private Process? _linuxMonitorProcess;
    private int _linuxRegistered;
    private int _suspended;
    private long _suspendGeneration;
    private long _resumeGeneration;
    private long _lastSuspendAtUtcTicks;

    public PowerResumeWatcher(Action? onResume = null, bool registerNative = true)
    {
        _onResume = onResume;

        if (!registerNative)
            return;

        if (OperatingSystem.IsLinux())
        {
            StartLinuxDbusMonitor();
            return;
        }

        if (!OperatingSystem.IsWindows())
            return;

        _callback = OnPowerNotification;
        _callbackHandle = GCHandle.Alloc(_callback);

        try
        {
            var parameters = new DeviceNotifySubscribeParameters
            {
                Callback = Marshal.GetFunctionPointerForDelegate(_callback),
                Context = IntPtr.Zero,
            };

            uint result = PowerRegisterSuspendResumeNotification(
                DeviceNotifyCallback,
                ref parameters,
                out var handle);

            if (result == 0 && handle != IntPtr.Zero)
            {
                _registrationHandle = handle;
            }
            else
            {
                FreeCallbackHandle();
            }
        }
        catch (Exception)
        {
            // На системе без powrprof.dll остаётся запасной детектор скачка часов в ProcessSupervisor.
            _registrationHandle = IntPtr.Zero;
            FreeCallbackHandle();
        }
    }

    /// <summary>Зарегистрирован ли системный монитор питания (Windows или Linux D-Bus).</summary>
    public bool IsRegistered =>
        Volatile.Read(ref _registrationHandle) != IntPtr.Zero
        || Volatile.Read(ref _linuxRegistered) != 0;

    /// <summary>Система сейчас в спящем режиме (получен <c>PBT_APMSUSPEND</c> без пробуждения).</summary>
    public bool IsSuspended => Volatile.Read(ref _suspended) != 0;

    /// <summary>Счётчик полученных событий ухода в сон.</summary>
    public long SuspendGeneration => Volatile.Read(ref _suspendGeneration);

    /// <summary>Счётчик полученных событий пробуждения.</summary>
    public long ResumeGeneration => Volatile.Read(ref _resumeGeneration);

    /// <summary>Когда система последний раз уходила в спящий режим (UTC); <c>null</c>, если события не было.</summary>
    public DateTimeOffset? LastSuspendAtUtc
    {
        get
        {
            long ticks = Volatile.Read(ref _lastSuspendAtUtcTicks);
            return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        }
    }

    /// <summary>Забирает и сбрасывает время последнего ухода в сон (UTC) для записи в журнал при пробуждении.</summary>
    public DateTimeOffset? TakeLastSuspendAtUtc()
    {
        long ticks = Interlocked.Exchange(ref _lastSuspendAtUtcTicks, 0);
        return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    }

    /// <summary>Снимает флаг сна, если пробуждение поймано запасным детектором скачка часов.</summary>
    public void ClearSuspended() => Volatile.Write(ref _suspended, 0);

    /// <summary>Обрабатывает код события питания Windows (используется и в тестах).</summary>
    internal void NotifyPowerEvent(uint eventType)
    {
        switch (eventType)
        {
            case PbtApmSuspend:
                Volatile.Write(ref _suspended, 1);
                Interlocked.Exchange(ref _lastSuspendAtUtcTicks, DateTime.UtcNow.Ticks);
                Interlocked.Increment(ref _suspendGeneration);
                break;

            case PbtApmResumeSuspend:
            case PbtApmResumeAutomatic:
                Volatile.Write(ref _suspended, 0);
                Interlocked.Increment(ref _resumeGeneration);
                _onResume?.Invoke();
                break;
        }
    }

    private uint OnPowerNotification(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            NotifyPowerEvent(type);
        }
        catch (Exception)
        {
            // Исключение не должно уходить в нативный поток уведомлений Windows.
        }

        return 0;
    }

    ~PowerResumeWatcher() => Unregister();

    public void Dispose()
    {
        Unregister();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Разбирает строку вывода <c>gdbus monitor</c> или <c>dbus-monitor</c> для сигнала
    /// <c>org.freedesktop.login1.Manager.PrepareForSleep</c>.
    /// </summary>
    /// <returns>
    /// <see cref="PbtApmSuspend"/> при уходе в сон (<c>true</c>),
    /// <see cref="PbtApmResumeAutomatic"/> при пробуждении (<c>false</c>), либо <c>null</c>.
    /// </returns>
    internal static uint? ParseLinuxDbusLine(string? line, ref bool awaitingDbusMonitorBoolean)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        var trimmed = line.Trim();

        // Формат gdbus monitor:
        //   /org/freedesktop/login1: org.freedesktop.login1.Manager.PrepareForSleep (true,)
        //   /org/freedesktop/login1: org.freedesktop.login1.Manager.PrepareForSleep (false,)
        if (trimmed.Contains("PrepareForSleep", StringComparison.Ordinal))
        {
            if (trimmed.Contains("(true", StringComparison.OrdinalIgnoreCase))
            {
                awaitingDbusMonitorBoolean = false;
                return PbtApmSuspend;
            }

            if (trimmed.Contains("(false", StringComparison.OrdinalIgnoreCase))
            {
                awaitingDbusMonitorBoolean = false;
                return PbtApmResumeAutomatic;
            }

            // Формат dbus-monitor: сигнал идёт отдельной строкой, а boolean — следующей.
            awaitingDbusMonitorBoolean = true;
            return null;
        }

        if (awaitingDbusMonitorBoolean)
        {
            if (trimmed.StartsWith("boolean true", StringComparison.OrdinalIgnoreCase))
            {
                awaitingDbusMonitorBoolean = false;
                return PbtApmSuspend;
            }

            if (trimmed.StartsWith("boolean false", StringComparison.OrdinalIgnoreCase))
            {
                awaitingDbusMonitorBoolean = false;
                return PbtApmResumeAutomatic;
            }

            if (trimmed.StartsWith("signal ", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("method ", StringComparison.OrdinalIgnoreCase))
            {
                awaitingDbusMonitorBoolean = false;
            }
        }

        return null;
    }

    private void StartLinuxDbusMonitor()
    {
        var command = ResolveLinuxDbusMonitorCommand();
        if (command is null)
            return;

        var (fileName, args) = command.Value;
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        try
        {
            var proc = Process.Start(psi);
            if (proc is null)
                return;

            _linuxMonitorProcess = proc;
            _linuxCts = new CancellationTokenSource();
            Volatile.Write(ref _linuxRegistered, 1);

            var token = _linuxCts.Token;
            _ = Task.Run(async () =>
            {
                bool awaitingBool = false;
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        var line = await proc.StandardOutput.ReadLineAsync(token).ConfigureAwait(false);
                        if (line is null)
                            break;

                        if (ParseLinuxDbusLine(line, ref awaitingBool) is { } evt)
                            NotifyPowerEvent(evt);
                    }
                }
                catch (Exception)
                {
                    // Завершение монитора при Dispose или недоступности системной шины D-Bus.
                }
                finally
                {
                    Volatile.Write(ref _linuxRegistered, 0);
                }
            });
        }
        catch (Exception)
        {
            // Без gdbus/dbus-monitor остаётся запасной детектор скачка часов в ProcessSupervisor.
            Volatile.Write(ref _linuxRegistered, 0);
        }
    }

    private static (string FileName, string[] Args)? ResolveLinuxDbusMonitorCommand()
    {
        foreach (var gdbus in new[] { "/usr/bin/gdbus", "/bin/gdbus" })
        {
            if (File.Exists(gdbus))
            {
                return (gdbus, [
                    "monitor", "--system",
                    "--dest", "org.freedesktop.login1",
                    "--object-path", "/org/freedesktop/login1",
                ]);
            }
        }

        foreach (var dbus in new[] { "/usr/bin/dbus-monitor", "/bin/dbus-monitor" })
        {
            if (File.Exists(dbus))
            {
                return (dbus, [
                    "--system",
                    "type='signal',interface='org.freedesktop.login1.Manager',member='PrepareForSleep'",
                ]);
            }
        }

        return null;
    }

    private void Unregister()
    {
        Volatile.Write(ref _linuxRegistered, 0);

        var cts = Interlocked.Exchange(ref _linuxCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (Exception) { }
            cts.Dispose();
        }

        var proc = Interlocked.Exchange(ref _linuxMonitorProcess, null);
        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
            }

            try { proc.Dispose(); } catch (Exception) { }
        }

        var handle = Interlocked.Exchange(ref _registrationHandle, IntPtr.Zero);

        if (handle != IntPtr.Zero)
        {
            try
            {
                PowerUnregisterSuspendResumeNotification(handle);
            }
            catch (Exception)
            {
            }
        }

        // Удерживаем делегат живым через GCHandle до завершения отписки в нативном коде.
        GC.KeepAlive(_callback);
        FreeCallbackHandle();
    }

    private int _callbackHandleFreed;

    private void FreeCallbackHandle()
    {
        if (Interlocked.Exchange(ref _callbackHandleFreed, 1) == 0 && _callbackHandle.IsAllocated)
            _callbackHandle.Free();
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint PowerRegisterSuspendResumeNotification(
        uint flags,
        ref DeviceNotifySubscribeParameters recipient,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);
}

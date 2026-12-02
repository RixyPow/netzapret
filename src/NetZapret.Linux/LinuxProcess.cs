using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NetZapret.Linux;

/// <summary>One engine process with inherited standard streams and bounded graceful shutdown.</summary>
public sealed class LinuxProcess : IAsyncDisposable
{
    private const int SigTerm = 15;
    private const int NoSuchProcess = 3;
    private static readonly TimeSpan ShutdownGracePeriod = TimeSpan.FromSeconds(2);

    private readonly Process _process;
    private readonly SafeFileHandle? _pidDescriptor;
    private readonly Task<int> _exit;
    private readonly object _stopLock = new();
    private Task? _stop;

    private LinuxProcess(Process process)
    {
        _process = process;
        Id = process.Id;
        _pidDescriptor = OpenPidDescriptor(process);
        _exit = ObserveExitAsync(process);
    }

    public int Id { get; }

    public bool HasExited => _exit.IsCompletedSuccessfully || _process.HasExited;

    public static LinuxProcess Start(string executable, IReadOnlyList<string> arguments, string? workingDirectory = null)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Engine supervision requires Linux.");

        var startInfo = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (workingDirectory is not null)
            startInfo.WorkingDirectory = workingDirectory;

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {executable}.");
        return new LinuxProcess(process);
    }

    public Task<int> WaitAsync(CancellationToken token) => _exit.WaitAsync(token);

    public Task StopAsync() => StopAsync(graceful: true);

    internal Task StopImmediatelyAsync() => StopAsync(graceful: false);

    private Task StopAsync(bool graceful)
    {
        lock (_stopLock)
            return _stop ??= StopCoreAsync(graceful);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _pidDescriptor?.Dispose();
            _process.Dispose();
        }
    }

    private async Task StopCoreAsync(bool graceful)
    {
        if (graceful && !HasExited)
        {
            SendTerminationSignal();
            try { await _exit.WaitAsync(ShutdownGracePeriod).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }

        if (!HasExited)
        {
            try { _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (HasExited) { }
        }

        await _exit.ConfigureAwait(false);
    }

    private void SendTerminationSignal()
    {
        // A pidfd continues to identify the same process even after the numeric PID is recycled.
        var result = _pidDescriptor is { } descriptor
            ? PidfdSendSignal(descriptor, SigTerm, IntPtr.Zero, 0)
            : HasExited ? 0 : Kill(Id, SigTerm);

        if (result != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != NoSuchProcess)
                throw new Win32Exception(error, $"Could not terminate engine PID {Id}.");
        }
    }

    private static SafeFileHandle? OpenPidDescriptor(Process process)
    {
        if (process.HasExited)
            return null;

        int descriptor;
        try
        {
            descriptor = PidfdOpen(process.Id, 0);
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }

        if (descriptor < 0)
            return null;

        var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        if (!process.HasExited)
            return handle;

        handle.Dispose();
        return null;
    }

    private static async Task<int> ObserveExitAsync(Process process)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        return process.ExitCode;
    }

    [DllImport("libc", EntryPoint = "pidfd_open", SetLastError = true)]
    private static extern int PidfdOpen(int pid, uint flags);

    [DllImport("libc", EntryPoint = "pidfd_send_signal", SetLastError = true)]
    private static extern int PidfdSendSignal(SafeFileHandle pidfd, int signal, IntPtr info, uint flags);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);
}

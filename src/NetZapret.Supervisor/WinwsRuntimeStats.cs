using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NetZapret.Supervisor;

/// <summary>
/// Снимок нагрузки живого процесса <c>winws2.exe</c> (CPU ядра/пользователя и I/O-счётчики,
/// включая <c>OtherOps</c>) для сводки отчёта пользователя (<see cref="SupportReport"/>).
/// </summary>
/// <remarks>
/// Замер 12.12.2026: при шторме <c>stat()</c> на <c>dp_find()</c> у <c>winws2</c> 90 %
/// процессорного времени уходило в ядро, а <c>OtherOperationCount</c> подскакивал до
/// 28–57 тыс. оп/с (~184 на пакет). Эти же счётчики через <c>GetProcessTimes</c> +
/// <c>GetProcessIoCounters</c> (<c>PROCESS_QUERY_LIMITED_INFORMATION</c>) позволяют сразу
/// увидеть по <c>summary.txt</c>, работает ли оптимизация на машине пользователя без фризов.
/// </remarks>
public sealed record WinwsRuntimeStats
{
    /// <summary>Порог среднего CPU (% одного ядра), выше которого в отчёт ставится предупреждение.</summary>
    public const double HighCorePercentThreshold = 25.0;

    /// <summary>Порог средней частоты OtherOps/с, выше которого в отчёт ставится предупреждение.</summary>
    public const double HighOtherOpsPerSecThreshold = 2000.0;

    /// <summary>Минимальный аптайм процесса, с которого предупреждения имеют смысл (после чтения списков).</summary>
    public const double MinUptimeForWarningSeconds = 30.0;

    public int ProcessId { get; init; }
    public TimeSpan Uptime { get; init; }
    public double KernelSeconds { get; init; }
    public double UserSeconds { get; init; }
    public ulong ReadOps { get; init; }
    public ulong WriteOps { get; init; }
    public ulong OtherOps { get; init; }
    public ulong OtherTransferBytes { get; init; }
    public long WorkingSetMb { get; init; }

    public double TotalCpuSeconds => KernelSeconds + UserSeconds;

    public double AverageCorePercent =>
        Uptime.TotalSeconds >= 1.0 ? TotalCpuSeconds / Uptime.TotalSeconds * 100.0 : 0.0;

    public double KernelSharePercent =>
        TotalCpuSeconds > 0.001 ? KernelSeconds / TotalCpuSeconds * 100.0 : 0.0;

    public double OtherOpsPerSecond =>
        Uptime.TotalSeconds >= 1.0 ? OtherOps / Uptime.TotalSeconds : 0.0;

    public double BytesPerOtherOp =>
        OtherOps > 0 ? (double)OtherTransferBytes / OtherOps : 0.0;

    /// <summary>Повышенная нагрузка или шторм <c>OtherOps</c> после стартового чтения списков.</summary>
    public bool LooksElevated =>
        Uptime.TotalSeconds >= MinUptimeForWarningSeconds
        && (AverageCorePercent >= HighCorePercentThreshold || OtherOpsPerSecond >= HighOtherOpsPerSecThreshold);

    /// <summary>Читаемая строка для <c>summary.txt</c> отчёта.</summary>
    public string FormatSummaryLine()
    {
        var inv = CultureInfo.InvariantCulture;
        var uptimeText = FormatDuration(Uptime);
        var cpuTotal = TotalCpuSeconds.ToString("0.0", inv);
        var corePct = AverageCorePercent.ToString("0.0", inv);
        var kernel = KernelSeconds.ToString("0.0", inv);
        var user = UserSeconds.ToString("0.0", inv);
        var kernelPct = Math.Round(KernelSharePercent).ToString("0", inv);
        var opsPerSec = Math.Round(OtherOpsPerSecond).ToString("0", inv);
        var bytesPerOp = Math.Round(BytesPerOtherOp).ToString("0", inv);

        var line =
            $"PID {ProcessId}, аптайм {uptimeText}, " +
            $"CPU {cpuTotal} с ({corePct} % ядра; ядро {kernel} с / {kernelPct} %, юзер {user} с), " +
            $"OtherOps {OtherOps} ({opsPerSec}/с, {bytesPerOp} Б/оп), " +
            $"Read {ReadOps}, Write {WriteOps}, память {WorkingSetMb} МБ";

        if (LooksElevated)
            line += " [!] повышенная нагрузка или частые OtherOps — проверить winws2-optimizer.txt и winws2-args.txt";

        return line;
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalDays >= 1)
            return $"{(int)duration.TotalDays} д {duration.Hours} ч {duration.Minutes} мин";
        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours} ч {duration.Minutes} мин";
        if (duration.TotalMinutes >= 1)
            return $"{(int)duration.TotalMinutes} мин {duration.Seconds} с";
        return $"{Math.Max(0, (int)duration.TotalSeconds)} с";
    }

    /// <summary>
    /// Снимает счётчики живого процесса по PID (на Windows через
    /// <c>PROCESS_QUERY_LIMITED_INFORMATION</c>, на Linux через <see cref="Process"/> и <c>/proc</c>).
    /// Возвращает <c>null</c>, если процесс уже завершился или недоступен.
    /// </summary>
    public static WinwsRuntimeStats? TryCapture(int processId)
    {
        if (processId <= 0)
            return null;

        if (OperatingSystem.IsWindows())
            return CaptureWindows(processId);

        if (OperatingSystem.IsLinux())
            return CaptureLinux(processId);

        return null;
    }

    private static WinwsRuntimeStats? CaptureLinux(int processId)
    {
        try
        {
            using var proc = Process.GetProcessById(processId);
            if (proc.HasExited)
                return null;

            var uptime = DateTime.UtcNow - proc.StartTime.ToUniversalTime();
            if (uptime < TimeSpan.Zero)
                uptime = TimeSpan.Zero;

            ulong readOps = 0;
            ulong writeOps = 0;
            try
            {
                var ioPath = $"/proc/{processId}/io";
                if (File.Exists(ioPath))
                {
                    foreach (var line in File.ReadLines(ioPath))
                    {
                        if (line.StartsWith("syscr:", StringComparison.Ordinal))
                            ulong.TryParse(line.AsSpan(6).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out readOps);
                        else if (line.StartsWith("syscw:", StringComparison.Ordinal))
                            ulong.TryParse(line.AsSpan(6).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out writeOps);
                    }
                }
            }
            catch (Exception)
            {
                // /proc/<pid>/io может быть недоступен без прав владельца процесса.
            }

            return new WinwsRuntimeStats
            {
                ProcessId = processId,
                Uptime = uptime,
                KernelSeconds = Math.Max(0, proc.PrivilegedProcessorTime.TotalSeconds),
                UserSeconds = Math.Max(0, proc.UserProcessorTime.TotalSeconds),
                ReadOps = readOps,
                WriteOps = writeOps,
                OtherOps = 0,
                OtherTransferBytes = 0,
                WorkingSetMb = Math.Max(0, proc.WorkingSet64 / (1024 * 1024)),
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static WinwsRuntimeStats? CaptureWindows(int processId)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);

        if (handle == IntPtr.Zero)
            return null;

        try
        {
            if (!GetProcessTimes(handle, out long creationFt, out _, out long kernelFt, out long userFt))
                return null;

            bool hasIo = GetProcessIoCounters(handle, out var io);
            long wsMb = 0;

            try
            {
                using var proc = Process.GetProcessById(processId);
                wsMb = proc.WorkingSet64 / (1024 * 1024);
            }
            catch (Exception)
            {
            }

            var createdUtc = DateTime.FromFileTimeUtc(creationFt);
            var uptime = DateTime.UtcNow - createdUtc;
            if (uptime < TimeSpan.Zero)
                uptime = TimeSpan.Zero;

            return new WinwsRuntimeStats
            {
                ProcessId = processId,
                Uptime = uptime,
                KernelSeconds = kernelFt / 10_000_000.0,
                UserSeconds = userFt / 10_000_000.0,
                ReadOps = hasIo ? io.ReadOperationCount : 0,
                WriteOps = hasIo ? io.WriteOperationCount : 0,
                OtherOps = hasIo ? io.OtherOperationCount : 0,
                OtherTransferBytes = hasIo ? io.OtherTransferCount : 0,
                WorkingSetMb = wsMb,
            };
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(
        IntPtr processHandle,
        out long creationTime,
        out long exitTime,
        out long kernelTime,
        out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr processHandle, out IoCounters ioCounters);
}

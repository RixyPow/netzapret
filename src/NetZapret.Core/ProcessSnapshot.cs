using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using NetZapret.Core.Platform;

namespace NetZapret.Core;

/// <summary>
/// Лёгкий снимок запущенных процессов (PID и имя без расширения) — на Windows через
/// <c>CreateToolhelp32Snapshot</c>, на Linux через <c>/proc</c> (без создания сотен обёрток
/// <see cref="Process"/> и их системных дескрипторов при каждом опросе), с возможностью
/// переопределения через <see cref="PlatformServices.Process"/>.
/// </summary>
public static class ProcessSnapshot
{
    public readonly record struct ProcessEntry(int Id, string Name);

    private const uint Th32csSnapProcess = 0x00000002;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;
    private const int ErrorInsufficientBuffer = 122;
    private const int MaxExecutablePathChars = 32_768;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferTooSmall = unchecked((int)0xC0000023);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, char[] lpExeName, ref uint lpdwSize);

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        IntPtr processInformation,
        uint processInformationLength,
        out uint returnLength);

    /// <summary>
    /// Возвращает полный путь к исполняемому файлу процесса по PID (Windows Win32,
    /// Linux <c>/proc/&lt;pid&gt;/exe</c> или <see cref="PlatformServices.Process"/>),
    /// либо <c>null</c>, если процесс недоступен или уже завершился.
    /// </summary>
    public static string? TryGetExecutablePath(int pid)
    {
        if (pid <= 0)
            return null;

        if (PlatformServices.Process is { } platform)
            return platform.TryGetExecutablePath(pid);

        if (OperatingSystem.IsWindows())
            return TryGetExecutablePathWindows(pid);

        if (OperatingSystem.IsLinux())
            return TryGetExecutablePathLinux(pid);

        return null;
    }

    private static string? TryGetExecutablePathWindows(int pid)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var handle = OpenProcess(ProcessQueryLimitedInformation, bInheritHandle: false, unchecked((uint)pid));
        if (handle == IntPtr.Zero || handle == InvalidHandleValue)
            return null;

        try
        {
            int capacity = 1024;
            while (capacity <= MaxExecutablePathChars)
            {
                var buffer = ArrayPool<char>.Shared.Rent(capacity);
                try
                {
                    uint size = (uint)buffer.Length;
                    if (QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                        return size > 0 ? new string(buffer, 0, (int)size) : null;

                    if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
                        return null;
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(buffer);
                }

                capacity *= 2;
            }

            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string? TryGetExecutablePathLinux(int pid)
    {
        try
        {
            var target = File.ResolveLinkTarget($"/proc/{pid}/exe", returnFinalTarget: true);
            return string.IsNullOrWhiteSpace(target?.FullName) ? null : target.FullName;
        }
        catch (Exception)
        {
            // Процесс завершился, это поток ядра либо не хватает прав на чтение /proc/<pid>/exe.
            return null;
        }
    }

    /// <summary>
    /// Возвращает командную строку процесса по PID: на Windows через <c>NtQueryInformationProcess</c>
    /// (<c>ProcessCommandLineInformation</c>, без <c>PROCESS_VM_READ</c>), на Linux через
    /// <c>/proc/&lt;pid&gt;/cmdline</c>, либо через <see cref="PlatformServices.Process"/>;
    /// возвращает <c>null</c>, если процесс недоступен или уже завершился.
    /// </summary>
    public static string? TryGetCommandLine(int pid)
    {
        if (pid <= 0)
            return null;

        if (PlatformServices.Process is { } platform)
            return platform.TryGetCommandLine(pid);

        if (OperatingSystem.IsWindows())
            return TryGetCommandLineWindows(pid);

        if (OperatingSystem.IsLinux())
            return TryGetCommandLineLinux(pid);

        return null;
    }

    private static string? TryGetCommandLineWindows(int pid)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var handle = OpenProcess(ProcessQueryLimitedInformation, bInheritHandle: false, unchecked((uint)pid));
        if (handle == IntPtr.Zero || handle == InvalidHandleValue)
            return null;

        IntPtr buffer = IntPtr.Zero;
        try
        {
            uint size = 1024;
            buffer = Marshal.AllocHGlobal((int)size);
            int status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, size, out uint needed);

            if ((status == StatusInfoLengthMismatch || status == StatusBufferTooSmall || status == StatusBufferOverflow)
                && needed >= (uint)Marshal.SizeOf<UnicodeString>()
                && needed <= 1024 * 1024)
            {
                // Обнуляем указатель до повторного выделения: при отказе AllocHGlobal
                // блок finally иначе повторно освободил бы старый буфер (double-free).
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
                buffer = Marshal.AllocHGlobal((int)needed);
                size = needed;
                status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, size, out _);
            }

            if (status != 0 || size < (uint)Marshal.SizeOf<UnicodeString>())
                return null;

            var str = Marshal.PtrToStructure<UnicodeString>(buffer);
            if (str.Length == 0 || (str.Length & 1) != 0 || str.Buffer == IntPtr.Zero)
                return null;

            // Проверяем, что буфер UNICODE_STRING целиком лежит внутри выделенного блока:
            // защищает от чтения за пределами кучи при повреждённом ответе ядра.
            nuint start = unchecked((nuint)buffer.ToInt64());
            nuint end = start + size;
            nuint strPtr = unchecked((nuint)str.Buffer.ToInt64());
            if (strPtr < start || strPtr > end || end - strPtr < str.Length)
                return null;

            return Marshal.PtrToStringUni(str.Buffer, str.Length / 2);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                Marshal.FreeHGlobal(buffer);
            CloseHandle(handle);
        }
    }

    private static string? TryGetCommandLineLinux(int pid)
    {
        try
        {
            // Файлы procfs отдают st_size == 0, поэтому читаем потоком до EOF с верхним
            // порогом 1 МБ (как в Windows-ветке), чтобы аномальный argv не раздул память.
            const int maxBytes = 1024 * 1024;
            using var stream = new FileStream(
                $"/proc/{pid}/cmdline",
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var buffer = new MemoryStream(256);

            var chunk = ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                int total = 0;
                int read;
                while (total < maxBytes
                    && (read = stream.Read(chunk, 0, Math.Min(chunk.Length, maxBytes - total))) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    total += read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }

            return ParseProcCmdline(buffer.ToArray());
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Разбирает сырое содержимое <c>/proc/&lt;pid&gt;/cmdline</c> Linux (аргументы через NUL-байт)
    /// в одну командную строку; аргументы с пробелами берутся в кавычки, чтобы разборщики
    /// аргументов не разрывали пути с пробелами.
    /// </summary>
    internal static string? ParseProcCmdline(byte[] raw)
    {
        if (raw is null || raw.Length == 0)
            return null;

        var parts = new List<string>();
        int start = 0;

        for (int i = 0; i <= raw.Length; i++)
        {
            if (i < raw.Length && raw[i] != 0)
                continue;

            int length = i - start;
            if (length > 0)
            {
                var arg = Encoding.UTF8.GetString(raw, start, length);
                parts.Add(arg.Any(char.IsWhiteSpace) ? $"\"{arg.Replace("\"", "\\\"")}\"" : arg);
            }

            start = i + 1;
        }

        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    /// <summary>
    /// Снимает список процессов: через <see cref="PlatformServices.Process"/>,
    /// <c>CreateToolhelp32Snapshot</c> (Windows), <c>/proc</c> (Linux) или запасной
    /// <see cref="Process.GetProcesses()"/>.
    /// </summary>
    public static IReadOnlyList<ProcessEntry> List()
    {
        if (PlatformServices.Process is { } platform)
            return platform.ListProcesses();

        if (TryToolhelp(out var entries))
            return entries;

        if (TryProcFs(out entries))
            return entries;

        return FromManagedProcesses();
    }

    /// <summary>
    /// Пробует снять список процессов, различая «список пуст» и сбой опроса.
    /// </summary>
    public static bool TryList(out IReadOnlyList<ProcessEntry> entries)
    {
        if (PlatformServices.Process is { } platform)
        {
            try
            {
                entries = platform.ListProcesses();
                return true;
            }
            catch (Exception)
            {
                entries = [];
                return false;
            }
        }

        if (TryToolhelp(out entries))
            return true;

        if (TryProcFs(out entries))
            return true;

        try
        {
            entries = FromManagedProcesses();
            return true;
        }
        catch (Exception)
        {
            entries = [];
            return false;
        }
    }

    /// <summary>Запущен ли хотя бы один процесс с указанным именем (без <c>.exe</c>).</summary>
    public static bool IsRunning(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        foreach (var entry in List())
        {
            if (entry.Name.Equals(processName, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>Запущен ли хотя бы один процесс из переданного набора имён (без <c>.exe</c>).</summary>
    public static bool IsAnyRunning(IEnumerable<string> processNames)
    {
        var targets = new HashSet<string>(processNames, StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0)
            return false;

        foreach (var entry in List())
        {
            if (targets.Contains(entry.Name))
                return true;
        }

        return false;
    }

    private static bool TryToolhelp(out IReadOnlyList<ProcessEntry> entries)
    {
        if (!OperatingSystem.IsWindows())
        {
            entries = [];
            return false;
        }

        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == InvalidHandleValue)
        {
            entries = [];
            return false;
        }

        try
        {
            var result = new List<ProcessEntry>(128);
            var entry = new ProcessEntry32W { dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>() };

            if (Process32FirstW(snapshot, ref entry))
            {
                do
                {
                    if (!string.IsNullOrEmpty(entry.szExeFile))
                    {
                        result.Add(new ProcessEntry(
                            unchecked((int)entry.th32ProcessID),
                            Path.GetFileNameWithoutExtension(entry.szExeFile)));
                    }
                }
                while (Process32NextW(snapshot, ref entry));
            }

            entries = result;
            return true;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    private static bool TryProcFs(out IReadOnlyList<ProcessEntry> entries)
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/proc"))
        {
            entries = [];
            return false;
        }

        try
        {
            var result = new List<ProcessEntry>(128);

            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                var segment = Path.GetFileName(dir);
                if (!int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
                    continue;

                try
                {
                    // Читаем /proc/<pid>/stat одним вызовом: сразу получаем имя процесса (в скобках)
                    // и состояние, чтобы не возвращать мёртвых зомби (<defunct>, Z/X) в списки
                    // живых процессов (поймано вживую на Ubuntu 24.04 02.01.2027).
                    var stat = File.ReadAllText(Path.Combine(dir, "stat"), Encoding.UTF8);
                    if (TryParseProcStatEntry(stat, out var comm, out bool isZombie))
                    {
                        if (!isZombie && comm.Length > 0)
                            result.Add(new ProcessEntry(pid, comm));
                        continue;
                    }

                    // Запасной путь — /proc/<pid>/comm, если формат stat нестандартный.
                    var commFallback = File.ReadAllText(Path.Combine(dir, "comm"), Encoding.UTF8).TrimEnd('\r', '\n');
                    if (commFallback.Length > 0)
                        result.Add(new ProcessEntry(pid, commFallback));
                }
                catch (Exception)
                {
                    // Процесс успел завершиться или скрыт настройкой hidepid.
                }
            }

            entries = result;
            return true;
        }
        catch (Exception)
        {
            entries = [];
            return false;
        }
    }

    /// <summary>
    /// Извлекает имя процесса (<c>comm</c>) и признак зомби (<c>Z</c>/<c>X</c>) из строки <c>/proc/&lt;pid&gt;/stat</c>.
    /// </summary>
    internal static bool TryParseProcStatEntry(string? statLine, out string comm, out bool isZombie)
    {
        comm = string.Empty;
        isZombie = false;

        if (string.IsNullOrEmpty(statLine))
            return false;

        int open = statLine.IndexOf('(');
        int close = statLine.LastIndexOf(')');
        if (open < 0 || close <= open + 1)
            return false;

        comm = statLine[(open + 1)..close];

        for (int i = close + 1; i < statLine.Length; i++)
        {
            char c = statLine[i];
            if (char.IsWhiteSpace(c))
                continue;

            isZombie = c is 'Z' or 'X';
            return true;
        }

        return false;
    }

    private static List<ProcessEntry> FromManagedProcesses()
    {
        var result = new List<ProcessEntry>(128);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    result.Add(new ProcessEntry(process.Id, process.ProcessName));
                }
                catch (Exception)
                {
                }
            }
        }

        return result;
    }
}

using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NetZapret.Core;

/// <summary>
/// Лёгкий снимок запущенных процессов (PID и имя без <c>.exe</c>) через
/// <c>CreateToolhelp32Snapshot</c> — без создания сотен обёрток <see cref="Process"/>
/// и их системных дескрипторов при каждом опросе.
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
    /// Возвращает полный путь к исполняемому файлу процесса по PID (Windows),
    /// либо <c>null</c>, если процесс недоступен или уже завершился.
    /// </summary>
    public static string? TryGetExecutablePath(int pid)
    {
        if (!OperatingSystem.IsWindows() || pid <= 0)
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

    /// <summary>
    /// Возвращает командную строку процесса по PID через <c>NtQueryInformationProcess</c>
    /// (<c>ProcessCommandLineInformation</c>, Windows 8.1+ — не требует <c>PROCESS_VM_READ</c>),
    /// либо <c>null</c>, если процесс недоступен или уже завершился.
    /// </summary>
    public static string? TryGetCommandLine(int pid)
    {
        if (!OperatingSystem.IsWindows() || pid <= 0)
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

    /// <summary>
    /// Снимает список процессов; при недоступности <c>CreateToolhelp32Snapshot</c>
    /// падает на <see cref="Process.GetProcesses()"/>.
    /// </summary>
    public static IReadOnlyList<ProcessEntry> List()
    {
        if (TryToolhelp(out var entries))
            return entries;

        return FromManagedProcesses();
    }

    /// <summary>
    /// Пробует снять список процессов, различая «список пуст» и сбой опроса.
    /// </summary>
    public static bool TryList(out IReadOnlyList<ProcessEntry> entries)
    {
        if (TryToolhelp(out entries))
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

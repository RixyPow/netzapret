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
    private static readonly IntPtr InvalidHandleValue = new(-1);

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
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, char[] lpExeName, ref uint lpdwSize);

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
            var buffer = new char[1024];
            uint size = (uint)buffer.Length;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0
                ? new string(buffer, 0, (int)size)
                : null;
        }
        finally
        {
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

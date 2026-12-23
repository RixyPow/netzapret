using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace NetZapret.Etw;

/// <summary>
/// Определяет путь к исполняемому файлу по PID.
/// </summary>
/// <remarks>
/// ETW отдаёт PID, а правила сопоставляются по имени exe. <c>Process.MainModule</c>
/// для этого не годится: он открывает процесс с лишними правами и падает на
/// защищённых. <c>QueryFullProcessImageNameW</c> обходится
/// PROCESS_QUERY_LIMITED_INFORMATION и работает почти всегда.
/// <para>
/// Результат кэшируется: PID переиспользуются, но в пределах сессии наблюдения
/// вероятность коллизии пренебрежимо мала по сравнению с ценой открытия процесса
/// на каждое соединение.
/// </para>
/// </remarks>
public sealed class ProcessImageResolver
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ErrorInsufficientBuffer = 122;
    private const int MaxPathChars = 32_768;
    private static readonly IntPtr InvalidHandleValue = new(-1);
    private const int Capacity = 4096;
    private static readonly TimeSpan HitLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MissLifetime = TimeSpan.FromSeconds(15);

    private readonly record struct Entry(string? Path, DateTime CachedAtUtc);

    private readonly ConcurrentDictionary<int, Entry> _cache = new();

    public string? Resolve(int processId)
    {
        if (processId <= 0)
            return null;

        var now = DateTime.UtcNow;

        if (_cache.TryGetValue(processId, out var cached))
        {
            var ttl = cached.Path is null ? MissLifetime : HitLifetime;

            if (now - cached.CachedAtUtc < ttl)
                return cached.Path;
        }

        var path = QueryImagePath(processId);
        _cache[processId] = new Entry(path, now);

        if (_cache.Count > Capacity)
            Prune(now);

        return path;
    }

    private void Prune(DateTime now)
    {
        foreach (var (pid, entry) in _cache)
        {
            var ttl = entry.Path is null ? MissLifetime : HitLifetime;

            if (now - entry.CachedAtUtc >= ttl)
                _cache.TryRemove(new KeyValuePair<int, Entry>(pid, entry));
        }

        if (_cache.Count > Capacity)
            _cache.Clear();
    }

    private static string? QueryImagePath(int pid)
    {
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero || handle == InvalidHandleValue)
            return null;

        try
        {
            int capacity = 1024;
            while (capacity <= MaxPathChars)
            {
                var buffer = ArrayPool<char>.Shared.Rent(capacity);
                try
                {
                    int size = buffer.Length;

                    if (QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                        return size > 0 ? new string(buffer, 0, size) : null;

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

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

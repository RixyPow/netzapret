using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>Итог очистки кэша клиента Discord.</summary>
public sealed record DiscordCacheClearResult(
    bool Ok,
    bool Running,
    int DeletedFiles,
    long FreedBytes,
    int LockedFiles,
    bool DnsFlushed,
    string Message);

/// <summary>
/// Безопасная очистка временного кэша клиента Discord (<c>Cache</c>, <c>Code Cache</c>, <c>GPUCache</c>)
/// без сброса авторизации и настроек, со сбросом кэша DNS Windows.
/// </summary>
/// <remarks>
/// При битом кэше Electron/Chromium или смене IP/DNS клиент Discord способен бесконечно
/// крутить «Starting» / «Checking for updates» и не грузить аватарки даже при полностью
/// рабочих TCP/TLS соединениях (разбор Flowseal #252, 13.12). Папки <c>Local Storage</c>,
/// <c>Session Storage</c> и <c>settings.json</c> намеренно не трогаются.
/// </remarks>
public static class DiscordCache
{
    private static readonly string[] ChannelFolders = ["discord", "discordptb", "discordcanary"];
    private static readonly string[] CacheSubdirs = ["Cache", "Code Cache", "GPUCache"];
    private static readonly string[] ProcessNames = ["Discord", "DiscordPTB", "DiscordCanary"];

    /// <summary>Существующие папки кэша Discord у текущего пользователя.</summary>
    public static IReadOnlyList<string> CacheDirs(string? appData = null)
    {
        var root = appData ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root) || IsReparsePoint(root))
            return [];

        var dirs = new List<string>();
        foreach (var channel in ChannelFolders)
        {
            var baseDir = Path.Combine(root, channel);
            if (!Directory.Exists(baseDir) || IsReparsePoint(baseDir))
                continue;

            foreach (var sub in CacheSubdirs)
            {
                var path = Path.Combine(baseDir, sub);
                if (Directory.Exists(path) && !IsReparsePoint(path))
                    dirs.Add(path);
            }
        }

        return dirs;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Есть ли на диске хотя бы одна папка кэша клиента Discord.</summary>
    public static bool HasCache(string? appData = null) => CacheDirs(appData).Count > 0;

    /// <summary>Запущен ли сейчас настольный клиент Discord (обычный, PTB или Canary).</summary>
    public static bool IsDiscordRunning() => ProcessSnapshot.IsAnyRunning(ProcessNames);

    /// <summary>
    /// Очищает содержимое папок <c>Cache</c>, <c>Code Cache</c> и <c>GPUCache</c> клиента Discord.
    /// Если клиент запущен — ничего не удаляет и просит сначала закрыть его.
    /// </summary>
    public static DiscordCacheClearResult Clear(
        string? appData = null,
        Func<bool>? isRunning = null,
        bool flushDns = true)
    {
        if ((isRunning ?? IsDiscordRunning)())
        {
            return new(
                Ok: false,
                Running: true,
                DeletedFiles: 0,
                FreedBytes: 0,
                LockedFiles: 0,
                DnsFlushed: false,
                Message: "Закройте Discord полностью (включая значок в трее) и нажмите «Очистить кэш» ещё раз.");
        }

        var dirs = CacheDirs(appData);
        int deleted = 0;
        long freed = 0;
        int locked = 0;

        foreach (var dir in dirs)
            CleanDirectory(dir, removeSelf: false, ref deleted, ref freed, ref locked);

        bool dnsFlushed = flushDns && HostsEditor.FlushDns();

        if (deleted == 0 && locked > 0)
        {
            return new(
                Ok: false,
                Running: false,
                DeletedFiles: 0,
                FreedBytes: 0,
                LockedFiles: locked,
                DnsFlushed: dnsFlushed,
                Message: $"Файлы кэша заняты ({locked}) — закройте Discord полностью (включая значок в трее) и попробуйте снова.");
        }

        string msg;
        if (deleted == 0)
        {
            msg = dnsFlushed
                ? "Кэш Discord уже пуст; кэш DNS Windows сброшен."
                : "Кэш Discord уже пуст.";
        }
        else
        {
            var size = FormatBytes(freed);
            var lockedPart = locked > 0 ? $", пропущено занятых: {locked}" : string.Empty;
            var dnsPart = dnsFlushed ? "; кэш DNS сброшен" : string.Empty;
            msg = $"Кэш Discord очищен: {deleted} файл., {size}{lockedPart}{dnsPart}. Запустите Discord заново.";
        }

        return new(
            Ok: true,
            Running: false,
            DeletedFiles: deleted,
            FreedBytes: freed,
            LockedFiles: locked,
            DnsFlushed: dnsFlushed,
            Message: msg);
    }

    private static void CleanDirectory(string dir, bool removeSelf, ref int deleted, ref long freed, ref int locked)
    {
        try
        {
            var attr = File.GetAttributes(dir);
            if ((attr & FileAttributes.ReparsePoint) != 0)
                return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                try
                {
                    var info = new FileInfo(file);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    long len = info.Length;
                    if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                        info.Attributes &= ~FileAttributes.ReadOnly;

                    info.Delete();
                    deleted++;
                    freed += len;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    locked++;
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
                CleanDirectory(sub, removeSelf: true, ref deleted, ref freed, ref locked);

            if (removeSelf)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            locked++;
        }
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} Б";
        if (bytes < 1024 * 1024)
            return $"{bytes / 1024.0:0.#} КБ";
        return $"{bytes / (1024.0 * 1024.0):0.#} МБ";
    }
}

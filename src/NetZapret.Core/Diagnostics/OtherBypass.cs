using System.Diagnostics;
using Microsoft.Win32;

namespace NetZapret.Core.Diagnostics;

/// <summary>Чужой обход, найденный рядом с нашим.</summary>
/// <param name="Name">Как его называют люди.</param>
/// <param name="Where">Чем опознан: процесс с номером или служба — чтобы можно было проверить.</param>
/// <param name="Running">Работает сейчас; <c>false</c> — служба, которая поднимет его при старте Windows.</param>
public sealed record OtherBypass(string Name, string Where, bool Running);

/// <summary>
/// Ищет другой обход DPI, запущенный рядом с нашим.
/// </summary>
/// <remarks>
/// <para>
/// Заведено по обсуждению #8 (28.09): у человека десинк не помогал ни в одной
/// сборке, и первым вопросом к нему было «не запущены ли GoodbyeDPI или
/// служба Zapret от Flowseal». Все они сидят на WinDivert, и два перехватчика
/// на одном трафике мешают друг другу: пакет, уже переделанный одним, второй
/// переделывает поверх, а драйверы разных версий не уживаются вовсе.
/// Программа может ответить на этот вопрос сама, не спрашивая человека.
/// </para>
/// <para>
/// Свой winws2 отличается по номеру процесса из состояния надзора, а не
/// по пути: движок бывает взят из чужой установки Zapret (у владельца —
/// C:\Zapret\Dev), и по пути он выглядел бы чужим.
/// </para>
/// <para>
/// Только чтение: процессы и ветка служб в реестре. Останавливать чужое
/// программа не берётся — это решение человека.
/// </para>
/// </remarks>
public static class OtherBypassScan
{
    /// <summary>Имя исполняемого файла без расширения → как его назвать.</summary>
    private static readonly (string Process, string Name)[] Known =
    [
        ("winws", "Zapret (winws)"),
        ("winws2", "Zapret 2 (winws2)"),
        ("goodbyedpi", "GoodbyeDPI"),
        ("nfqws", "Zapret (nfqws)"),
        ("nfqws2", "Zapret 2 (nfqws2)"),
        ("tpws", "Zapret (tpws)"),
        ("ciadpi", "ByeDPI (ciadpi)"),
        ("byedpi", "ByeDPI"),
    ];

    private static readonly Dictionary<string, (string Process, string Name)> KnownByProcess =
        Known.ToDictionary(k => k.Process, k => k, StringComparer.OrdinalIgnoreCase);

    /// <param name="ours">Номера процессов нашего надзора — их не считаем.</param>
    /// <param name="installRoot">
    /// Папка установки NetZapret; если задана, свой <c>winws2</c> / <c>winws</c> внутри неё
    /// не считается чужим обходом даже во время перезапуска с новым PID (отчёт NZ-1A360B, 20.12).
    /// </param>
    public static IReadOnlyList<OtherBypass> Find(IReadOnlySet<int> ours, string? installRoot = null)
    {
        var found = new List<OtherBypass>();

        try
        {
            foreach (var p in ProcessSnapshot.List())
            {
                if (ours.Contains(p.Id)
                    || EphemeralProcesses.IsRegistered(p.Id)
                    || !KnownByProcess.TryGetValue(p.Name, out var info))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(installRoot)
                    && IsOwnWinws(p.Name, ProcessSnapshot.TryGetExecutablePath(p.Id), installRoot))
                {
                    continue;
                }

                var procLabel = OperatingSystem.IsWindows() ? $"{info.Process}.exe" : info.Process;
                found.Add(new(info.Name, $"процесс {procLabel}, №{p.Id}", Running: true));
            }
        }
        catch (Exception)
        {
        }

        foreach (var (service, image) in AutoServices())
        {
            if (Classify(image) is { } name)
                found.Add(new(name, $"служба «{service}»", Running: false));
        }

        return found;
    }

    /// <summary>
    /// Является ли процесс <c>winws2</c> / <c>winws</c> / <c>nfqws2</c> собственным экземпляром внутри папки установки
    /// <paramref name="installRoot"/> (а не чужим обходом вроде Zapret от Flowseal / Zapret GUI).
    /// </summary>
    internal static bool IsOwnWinws(string processName, string? executablePath, string? installRoot)
    {
        if ((!processName.Equals("winws2", StringComparison.OrdinalIgnoreCase)
                && !processName.Equals("winws", StringComparison.OrdinalIgnoreCase)
                && !processName.Equals("nfqws2", StringComparison.OrdinalIgnoreCase))
            || string.IsNullOrWhiteSpace(executablePath)
            || string.IsNullOrWhiteSpace(installRoot))
        {
            return false;
        }

        return IsPathInsideDirectory(executablePath, installRoot);
    }

    /// <summary>
    /// Проверяет, лежит ли <paramref name="path"/> строго внутри каталога <paramref name="directory"/>.
    /// На Linux корректно сравнивает Windows-пути (с буквой диска или «\»), не приклеивая к ним рабочий каталог.
    /// </summary>
    internal static bool IsPathInsideDirectory(string path, string directory)
    {
        try
        {
            if (!OperatingSystem.IsWindows() && (LooksLikeWindowsPath(path) || LooksLikeWindowsPath(directory)))
            {
                var normPath = NormalizeWindowsPath(path);
                var normDir = NormalizeWindowsPath(directory);
                if (normDir.Length == 0)
                    return false;

                var prefix = normDir.EndsWith('/') ? normDir : normDir + "/";
                return normPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }

            var fullExe = Path.GetFullPath(path);
            var fullRoot = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullExe.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool LooksLikeWindowsPath(string path)
    {
        var trimmed = path.Trim();
        return (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            || trimmed.Contains('\\');
    }

    private static string NormalizeWindowsPath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        string prefix;
        string rest;
        bool rooted;

        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            if (normalized.Length >= 3 && normalized[2] == '/')
            {
                prefix = normalized[..3];
                rest = normalized[3..];
                rooted = true;
            }
            else
            {
                prefix = normalized[..2];
                rest = normalized[2..];
                rooted = false;
            }
        }
        else if (normalized.StartsWith("//", StringComparison.Ordinal))
        {
            prefix = "//";
            rest = normalized[2..];
            rooted = true;
        }
        else if (normalized.StartsWith('/'))
        {
            prefix = "/";
            rest = normalized[1..];
            rooted = true;
        }
        else
        {
            prefix = string.Empty;
            rest = normalized;
            rooted = false;
        }

        var parts = new List<string>();
        foreach (var part in rest.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
                continue;

            if (part == "..")
            {
                if (parts.Count > 0 && parts[^1] != "..")
                    parts.RemoveAt(parts.Count - 1);
                else if (!rooted)
                    parts.Add("..");
                continue;
            }

            parts.Add(part);
        }

        return prefix + string.Join('/', parts);
    }

    /// <summary>Чей обход запускает служба — по её исполняемому файлу.</summary>
    internal static string? Classify(string imagePath)
    {
        // Путь в кавычках — до закрывающей (в нём бывают пробелы: Program Files);
        // без кавычек — до «.exe», а не до первого пробела, по той же причине.
        var text = imagePath.Trim();
        string exe;

        if (text.StartsWith('"'))
        {
            int close = text.IndexOf('"', 1);
            exe = close > 0 ? text[1..close] : text.Trim('"');
        }
        else
        {
            int end = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            exe = end > 0 ? text[..(end + 4)] : text.Split(' ')[0];
        }

        // Приводим '\' к '/', чтобы Windows-пути служб разбирались и на Linux.
        var file = Path.GetFileNameWithoutExtension(exe.Replace('\\', '/'));

        foreach (var (process, name) in Known)
        {
            if (string.Equals(file, process, StringComparison.OrdinalIgnoreCase))
                return name;
        }

        return null;
    }

    /// <summary>Службы с автозапуском: имя и командная строка.</summary>
    /// <remarks>
    /// Наш автозапуск — задача планировщика, а не служба, так что всё найденное
    /// здесь чужое. Остановленная сейчас служба всё равно в счёт: при следующем
    /// старте Windows она поднимется раньше нас.
    /// </remarks>
    private static IReadOnlyList<(string Service, string Image)> AutoServices()
    {
        // Ветка служб HKLM\SYSTEM\CurrentControlSet\Services существует только на Windows.
        if (!OperatingSystem.IsWindows())
            return [];

        var result = new List<(string Service, string Image)>();
        RegistryKey? services = null;

        try
        {
            services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        }
        catch (Exception)
        {
        }

        if (services is null)
            return result;

        using (services)
        {
            foreach (var name in services.GetSubKeyNames())
            {
                string? image = null;
                bool auto = false;

                try
                {
                    using var key = services.OpenSubKey(name);
                    image = key?.GetValue("ImagePath") as string;
                    auto = key?.GetValue("Start") is int start && start == 2;
                }
                catch (Exception)
                {
                    // Ветка закрыта правами — пропускаем, судим по остальным.
                }

                if (auto && !string.IsNullOrWhiteSpace(image))
                    result.Add((name, image));
            }
        }

        return result;
    }
}

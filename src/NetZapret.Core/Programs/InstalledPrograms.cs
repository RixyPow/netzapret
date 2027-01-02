using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace NetZapret.Core.Programs;

/// <summary>Раздел каталога программ в окне добавления маршрута.</summary>
public enum ProgramCategory
{
    /// <summary>Запущенные прямо сейчас процессы.</summary>
    Running,

    /// <summary>Игры из библиотек Steam и Epic Games.</summary>
    Games,

    /// <summary>Установленные программы из меню «Пуск» и списка установки Windows.</summary>
    Installed,
}

/// <summary>Найденная программа для добавления маршрута.</summary>
/// <param name="DisplayName">Понятное название (имя игры, описание или имя файла).</param>
/// <param name="ExeName">Имя исполняемого файла — именно оно записывается в правило (<c>MatchKind.Process</c>).</param>
/// <param name="Path">Полный путь к <c>.exe</c> — для значка и подсказки.</param>
/// <param name="Category">Раздел каталога.</param>
/// <param name="Source">Откуда найдена: «Steam», «Epic», «Пуск» и т. п.</param>
public sealed record DiscoveredProgram(
    string DisplayName,
    string ExeName,
    string Path,
    ProgramCategory Category,
    string? Source = null);

/// <summary>
/// Поиск программ и игр на машине для выбора в «Маршрутах» (только чтение).
/// </summary>
/// <remarks>
/// <para>
/// Прежде выбор программ видел только запущенные процессы (<see cref="RunningPrograms"/>),
/// и закрытую игру из Steam приходилось искать вручную по папкам. Здесь собраны три источника:
/// запущенные процессы, библиотеки игр (Steam, Epic Games) и установленные приложения
/// (ярлыки меню «Пуск» и ветки Uninstall реестра).
/// </para>
/// <para>
/// Все обращения к диску и реестру только на чтение и обёрнуты по источникам,
/// чтобы недоступная папка или битый манифест не ломали весь список.
/// </para>
/// </remarks>
public static class InstalledPrograms
{
    private const int MaxGameScanDepth = 4;

    private static readonly Regex VdfPair = new(
        "\"((?:[^\"\\\\]|\\\\.)+)\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    private static readonly HashSet<string> JunkDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "_CommonRedist",
        "CommonRedist",
        "Redist",
        "Redistributables",
        "DirectX",
        "vcredist",
        "EasyAntiCheat",
        "BattlEye",
        "CrashReport",
        "CrashReporter",
        "Crashpad",
        "Engine",
        "ThirdParty",
        "dotnet",
        "Mono",
        "Prerequisites",
        "Support",
        "Installer",
        "__Installer",
        "SDK",
        "ModTools",
        "Bonus",
        "Soundtrack",
        "Artbook",
        "Extras",
    };

    private static readonly string[] JunkExePrefixes =
    [
        "unins",
        "uninstall",
        "setup",
        "install",
        "vc_redist",
        "vcredist",
        "dxsetup",
        "dotnet",
        "ndp4",
        "ueprereq",
        "ue4prereq",
        "crash",
        "unitycrash",
        "bssndrpt",
        "bugreport",
        "errorreport",
        "reportbug",
        "updater",
        "cefprocess",
        "subprocess",
        "qtwebengine",
        "easyanticheat_setup",
        "easyanticheat_eos_setup",
        "install_battleye",
        "uninstall_battleye",
        "beservice",
        "touchup",
        "cleanup",
        "activationui",
        "7z",
        "msiexec",
        "squirrel",
        "elevate",
    ];

    private static readonly HashSet<string> JunkExeExact = new(StringComparer.OrdinalIgnoreCase)
    {
        "update.exe",
        "updater.exe",
        "setup.exe",
        "install.exe",
        "uninstall.exe",
        "msiexec.exe",
        "cmd.exe",
        "powershell.exe",
        "pwsh.exe",
        "conhost.exe",
        "rundll32.exe",
        "regsvr32.exe",
        "explorer.exe",
        "svchost.exe",
        "werfault.exe",
        "wermgr.exe",
        "createdump.exe",
        "steamwebhelper.exe",
        "epicwebhelper.exe",
        "socialclubhelper.exe",
        "eadesktop.exe",
    };

    private static readonly string[] SecondaryKeywords =
    [
        "launcher",
        "dowser",
        "config",
        "settings",
        "tool",
        "editor",
        "dedicated",
        "server",
        "benchmark",
        "helper",
        "daemon",
        "console",
        "cli",
        "modmanager",
        "crash",
        "report",
    ];

    /// <summary>Запущенные сейчас процессы, по алфавиту.</summary>
    public static IReadOnlyList<DiscoveredProgram> ListRunning()
    {
        var result = new List<DiscoveredProgram>();

        foreach (var proc in RunningPrograms.List())
        {
            var title = FriendlyTitle(proc.Path, proc.Name);
            result.Add(new DiscoveredProgram(title, proc.Name, proc.Path, ProgramCategory.Running));
        }

        return result
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ExeName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Игры из библиотек Steam и Epic Games на текущей машине.</summary>
    public static IReadOnlyList<DiscoveredProgram> ListGames()
    {
        var list = new List<DiscoveredProgram>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (FindSteamRoot() is { } steamRoot)
        {
            foreach (var game in ScanSteam(steamRoot))
            {
                if (seenPaths.Add(game.Path))
                    list.Add(game);
            }
        }

        var epicDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");

        foreach (var game in ScanEpic(epicDir))
        {
            if (seenPaths.Add(game.Path))
                list.Add(game);
        }

        return list
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ExeName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Установленные программы: на Windows из меню «Пуск» и реестра Uninstall, на Linux из <c>.desktop</c>-файлов (система, пользователь, Flatpak, Snap).</summary>
    public static IReadOnlyList<DiscoveredProgram> ListInstalled()
    {
        var byExe = new Dictionary<string, DiscoveredProgram>(StringComparer.OrdinalIgnoreCase);

        if (OperatingSystem.IsLinux())
        {
            foreach (var (dir, source) in LinuxDesktopApplicationDirectories())
            {
                foreach (var app in ScanLinuxDesktopFiles(dir, source))
                    byExe.TryAdd(app.ExeName, app);
            }

            return byExe.Values
                .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.ExeName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Сначала ярлыки «Пуска»: у них обычно самые аккуратные названия и главные .exe.
        var startMenuDirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
        };

        foreach (var dir in startMenuDirs)
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;

            foreach (var app in ScanStartMenu(dir))
            {
                byExe.TryAdd(app.ExeName, app);
            }
        }

        // Затем записи Uninstall реестра (программы без ярлыка в «Пуске»).
        foreach (var app in ScanUninstallRegistry())
        {
            byExe.TryAdd(app.ExeName, app);
        }

        return byExe.Values
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ExeName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IReadOnlyList<(string Directory, string Source)> LinuxDesktopApplicationDirectories()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<(string, string)>();

        if (!string.IsNullOrWhiteSpace(home))
        {
            list.Add((Path.Combine(home, ".local", "share", "applications"), "Пользователь"));
            list.Add((Path.Combine(home, ".local", "share", "flatpak", "exports", "share", "applications"), "Flatpak"));
        }

        list.Add(("/usr/local/share/applications", "Система"));
        list.Add(("/usr/share/applications", "Система"));
        list.Add(("/var/lib/flatpak/exports/share/applications", "Flatpak"));
        list.Add(("/var/lib/snapd/desktop/applications", "Snap"));
        return list;
    }

    /// <summary>Читает ярлыки приложений Linux (<c>*.desktop</c>) из указанного каталога.</summary>
    internal static IReadOnlyList<DiscoveredProgram> ScanLinuxDesktopFiles(string directory, string source)
    {
        var results = new List<DiscoveredProgram>();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return results;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, "*.desktop", SearchOption.TopDirectoryOnly);
        }
        catch (Exception)
        {
            return results;
        }

        foreach (var file in files)
        {
            try
            {
                var content = File.ReadAllText(file, Encoding.UTF8);
                if (ParseLinuxDesktopEntry(content, source) is { } app)
                    results.Add(app);
            }
            catch (Exception)
            {
            }
        }

        return results;
    }

    /// <summary>Разбирает содержимое одного <c>.desktop</c>-файла FreeDesktop (секция <c>[Desktop Entry]</c>).</summary>
    internal static DiscoveredProgram? ParseLinuxDesktopEntry(string content, string source = "Система")
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        bool inDesktopEntry = false;
        string? type = null;
        string? name = null;
        string? nameRu = null;
        string? exec = null;
        string? tryExec = null;
        bool hidden = false;
        bool noDisplay = false;

        foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (inDesktopEntry)
                    break;

                inDesktopEntry = line.Equals("[Desktop Entry]", StringComparison.Ordinal);
                continue;
            }

            if (!inDesktopEntry)
                continue;

            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();

            switch (key)
            {
                case "Type":
                    type = value;
                    break;
                case "Name":
                    name = value;
                    break;
                case "Name[ru]":
                    nameRu = value;
                    break;
                case "Exec":
                    exec = value;
                    break;
                case "TryExec":
                    tryExec = value;
                    break;
                case "Hidden":
                    hidden = value.Equals("true", StringComparison.OrdinalIgnoreCase);
                    break;
                case "NoDisplay":
                    noDisplay = value.Equals("true", StringComparison.OrdinalIgnoreCase);
                    break;
            }
        }

        if (hidden || noDisplay || !string.Equals(type, "Application", StringComparison.Ordinal))
            return null;

        var displayName = !string.IsNullOrWhiteSpace(nameRu) ? nameRu : name;
        if (string.IsNullOrWhiteSpace(displayName) || IsJunkLinkName(displayName))
            return null;

        var execPath = ExtractDesktopExecTarget(exec) ?? ExtractDesktopExecTarget(tryExec);
        if (string.IsNullOrWhiteSpace(execPath))
            return null;

        var exeName = Path.GetFileName(execPath.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(exeName) || IsLinuxSystemWrapper(exeName) || IsJunkExecutable(exeName))
            return null;

        return new DiscoveredProgram(
            DisplayName: displayName,
            ExeName: exeName,
            Path: execPath,
            Category: ProgramCategory.Installed,
            Source: source);
    }

    /// <summary>Извлекает исполняемый файл из строки <c>Exec=</c> файла <c>.desktop</c> (пропуская <c>env VAR=val</c>).</summary>
    internal static string? ExtractDesktopExecTarget(string? execLine)
    {
        if (string.IsNullOrWhiteSpace(execLine))
            return null;

        var tokens = SplitDesktopCommand(execLine);
        int i = 0;

        while (i < tokens.Count)
        {
            var token = tokens[i];
            if (token.Length == 0 || token.StartsWith('%'))
            {
                i++;
                continue;
            }

            var baseName = Path.GetFileName(token.Replace('\\', '/'));
            if (baseName.Equals("env", StringComparison.Ordinal))
            {
                i++;
                while (i < tokens.Count && (tokens[i].StartsWith('-') || tokens[i].Contains('=')))
                    i++;
                continue;
            }

            if (token.Contains('=') && !token.StartsWith('/'))
            {
                i++;
                continue;
            }

            if (baseName.Equals("flatpak", StringComparison.Ordinal))
            {
                // flatpak run [--flag ...] org.telegram.desktop -> берём последний не-флаговый токен AppID.
                for (int j = i + 1; j < tokens.Count; j++)
                {
                    if (tokens[j] is "run" or "--" || tokens[j].StartsWith('-') || tokens[j].StartsWith('%'))
                        continue;

                    if (tokens[j].Contains('.'))
                        return tokens[j].Split('.').Last();
                }

                return null;
            }

            return token;
        }

        return null;
    }

    private static List<string> SplitDesktopCommand(string command)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];

            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < command.Length)
                {
                    current.Append(command[++i]);
                }
                else if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else if (c == '\\' && i + 1 < command.Length)
            {
                current.Append(command[++i]);
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
            tokens.Add(current.ToString());

        return tokens;
    }

    private static bool IsLinuxSystemWrapper(string name) =>
        name is "sh" or "bash" or "dash" or "zsh" or "xdg-open" or "gio" or "pkexec" or "sudo" or "su";

    /// <summary>Подходит ли программа под строку поиска (по названию, имени файла, пути или источнику).</summary>
    public static bool Matches(DiscoveredProgram program, string? query)
    {
        var text = query?.Trim();
        if (string.IsNullOrEmpty(text))
            return true;

        return program.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase)
            || program.ExeName.Contains(text, StringComparison.OrdinalIgnoreCase)
            || program.Path.Contains(text, StringComparison.OrdinalIgnoreCase)
            || (program.Source?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    /// <summary>
    /// Сканирует библиотеку Steam начиная с её корневой папки.
    /// </summary>
    internal static IReadOnlyList<DiscoveredProgram> ScanSteam(string steamRoot)
    {
        var results = new List<DiscoveredProgram>();
        if (string.IsNullOrWhiteSpace(steamRoot) || !Directory.Exists(steamRoot))
            return results;

        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            steamRoot,
        };

        var vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdfPath))
        {
            try
            {
                var content = File.ReadAllText(vdfPath);
                foreach (Match m in VdfPair.Matches(content))
                {
                    if (!string.Equals(m.Groups[1].Value, "path", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var libPath = UnescapeVdf(m.Groups[2].Value);
                    if (!string.IsNullOrWhiteSpace(libPath) && Directory.Exists(libPath))
                        libraries.Add(libPath);
                }
            }
            catch (Exception)
            {
                // Непрочитанный libraryfolders.vdf не мешает проверить корневой steamapps.
            }
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var lib in libraries)
        {
            var steamApps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(steamApps))
                continue;

            IEnumerable<string> manifests;
            try
            {
                manifests = Directory.EnumerateFiles(steamApps, "appmanifest_*.acf");
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var manifest in manifests)
            {
                try
                {
                    var text = File.ReadAllText(manifest);
                    string? name = null;
                    string? installDir = null;

                    foreach (Match m in VdfPair.Matches(text))
                    {
                        var key = m.Groups[1].Value;
                        if (name is null && string.Equals(key, "name", StringComparison.OrdinalIgnoreCase))
                            name = UnescapeVdf(m.Groups[2].Value);
                        else if (installDir is null && string.Equals(key, "installdir", StringComparison.OrdinalIgnoreCase))
                            installDir = UnescapeVdf(m.Groups[2].Value);

                        if (name is not null && installDir is not null)
                            break;
                    }

                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(installDir))
                        continue;

                    if (IsSteamRuntimeOrTool(name))
                        continue;

                    var commonRoot = Path.GetFullPath(Path.Combine(steamApps, "common"));
                    var commonPrefix = commonRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    var gameDir = Path.GetFullPath(Path.Combine(commonRoot, installDir));
                    if (!gameDir.StartsWith(commonPrefix, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(gameDir))
                        continue;

                    foreach (var exePath in FindGameExecutables(gameDir, name, installDir))
                    {
                        if (!seenPaths.Add(exePath))
                            continue;

                        results.Add(new DiscoveredProgram(
                            DisplayName: name,
                            ExeName: Path.GetFileName(exePath),
                            Path: exePath,
                            Category: ProgramCategory.Games,
                            Source: "Steam"));
                    }
                }
                catch (Exception)
                {
                    // Пропускаем отдельный битый манифест.
                }
            }
        }

        return results;
    }

    /// <summary>Сканирует манифесты Epic Games Launcher (<c>*.item</c>).</summary>
    internal static IReadOnlyList<DiscoveredProgram> ScanEpic(string manifestsDir)
    {
        var results = new List<DiscoveredProgram>();
        if (string.IsNullOrWhiteSpace(manifestsDir) || !Directory.Exists(manifestsDir))
            return results;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(manifestsDir, "*.item");
        }
        catch (Exception)
        {
            return results;
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;

                if (root.TryGetProperty("bIsIncompleteInstall", out var incomplete)
                    && incomplete.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                var name = root.TryGetProperty("DisplayName", out var n) ? n.GetString() : null;
                var location = root.TryGetProperty("InstallLocation", out var loc) ? loc.GetString() : null;
                var launch = root.TryGetProperty("LaunchExecutable", out var exe) ? exe.GetString() : null;

                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(location) || !Directory.Exists(location))
                    continue;

                if (name.StartsWith("Unreal Engine", StringComparison.OrdinalIgnoreCase))
                    continue;

                var candidates = new List<string>();
                if (!string.IsNullOrWhiteSpace(launch))
                {
                    var locationRoot = Path.GetFullPath(location).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar;
                    var direct = Path.GetFullPath(Path.Combine(location, launch.Replace('/', '\\')));
                    if (direct.StartsWith(locationRoot, StringComparison.OrdinalIgnoreCase)
                        && File.Exists(direct)
                        && direct.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        candidates.Add(direct);
                    }
                }

                // Для Unreal-игр LaunchExecutable часто ведёт на лаунчер-заглушку, а реальный трафик
                // идёт из *-Win64-Shipping.exe — подхватываем и его.
                foreach (var shipping in FindGameExecutables(location, name, Path.GetFileName(location)))
                {
                    if (IsShippingExe(Path.GetFileName(shipping)) && !candidates.Contains(shipping, StringComparer.OrdinalIgnoreCase))
                        candidates.Insert(0, shipping);
                }

                if (candidates.Count == 0)
                    candidates.AddRange(FindGameExecutables(location, name, Path.GetFileName(location)));

                foreach (var exePath in candidates.Take(2))
                {
                    if (!seenPaths.Add(exePath))
                        continue;

                    results.Add(new DiscoveredProgram(
                        DisplayName: name,
                        ExeName: Path.GetFileName(exePath),
                        Path: exePath,
                        Category: ProgramCategory.Games,
                        Source: "Epic"));
                }
            }
            catch (Exception)
            {
                // Пропускаем отдельный битый .item.
            }
        }

        return results;
    }

    /// <summary>
    /// Находит 1–2 главных исполняемых файла в папке игры: приоритет у Unreal Shipping,
    /// совпадений с именем игры и крупных бинарников, с отсеиванием установщиков и краш-репортеров.
    /// </summary>
    internal static IReadOnlyList<string> FindGameExecutables(string gameDir, string gameName, string installDir)
    {
        var found = new List<(string Path, int Score, long Size, bool Shipping)>();
        var normName = NormalizeToken(gameName);
        var normDir = NormalizeToken(installDir);

        ScanExeTree(gameDir, gameDir, 0, found, normName, normDir);

        if (found.Count == 0)
            return [];

        var ranked = found
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Size)
            .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var chosen = new List<string> { ranked[0].Path };

        // Если главный бинарник — Unreal *-Shipping.exe, оставляем вторым корневой .exe-лаунчер
        // (как KLETKA-Win64-Shipping.exe + KLETKA.exe), если у него другое имя и приличный балл.
        if (ranked[0].Shipping)
        {
            var topExe = Path.GetFileName(ranked[0].Path);
            var secondary = ranked.Skip(1).FirstOrDefault(x =>
                !string.Equals(Path.GetFileName(x.Path), topExe, StringComparison.OrdinalIgnoreCase)
                && !x.Shipping
                && x.Score >= 30);

            if (secondary.Path is not null)
                chosen.Add(secondary.Path);
        }

        return chosen;
    }

    private static void ScanExeTree(
        string rootDir,
        string currentDir,
        int depth,
        List<(string Path, int Score, long Size, bool Shipping)> found,
        string normName,
        string normDir)
    {
        if (depth > MaxGameScanDepth)
            return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(currentDir, "*.exe"))
            {
                var exeName = Path.GetFileName(file);
                if (IsJunkExecutable(exeName))
                    continue;

                long size = 0;
                try
                {
                    size = new FileInfo(file).Length;
                }
                catch (Exception)
                {
                }

                var rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
                bool shipping = IsShippingExe(exeName);
                int score = ScoreGameExe(rel, exeName, size, shipping, normName, normDir);

                found.Add((file, score, size, shipping));
            }
        }
        catch (Exception)
        {
            return;
        }

        if (depth == MaxGameScanDepth)
            return;

        try
        {
            foreach (var sub in Directory.EnumerateDirectories(currentDir))
            {
                var dirName = Path.GetFileName(sub);
                if (JunkDirs.Contains(dirName) || dirName.StartsWith('.'))
                    continue;

                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                catch (Exception)
                {
                    continue;
                }

                ScanExeTree(rootDir, sub, depth + 1, found, normName, normDir);
            }
        }
        catch (Exception)
        {
        }
    }

    private static int ScoreGameExe(
        string relativePath,
        string exeName,
        long size,
        bool shipping,
        string normName,
        string normDir)
    {
        int score = 0;
        var stem = Path.GetFileNameWithoutExtension(exeName);
        var normStem = NormalizeToken(stem);
        var lowerRel = relativePath.ToLowerInvariant();
        var lowerStem = stem.ToLowerInvariant();

        if (shipping)
            score += 120;

        int slashCount = relativePath.Count(c => c == '/');
        if (slashCount == 0)
            score += 55;
        else if (lowerRel.Contains("/binaries/win64/") || lowerRel.Contains("/bin/win64/"))
            score += 65;
        else if (lowerRel.StartsWith("binaries/", StringComparison.Ordinal)
            || lowerRel.StartsWith("bin/", StringComparison.Ordinal)
            || lowerRel.StartsWith("x64/", StringComparison.Ordinal))
            score += 45;
        else
            score += Math.Max(0, 25 - slashCount * 8);

        if (normStem.Length >= 2)
        {
            if (normStem == normName || normStem == normDir)
                score += 60;
            else if ((normName.Length >= 3 && (normStem.Contains(normName, StringComparison.Ordinal) || normName.Contains(normStem, StringComparison.Ordinal)))
                || (normDir.Length >= 3 && (normStem.Contains(normDir, StringComparison.Ordinal) || normDir.Contains(normStem, StringComparison.Ordinal))))
                score += 35;
        }

        if (size >= 5 * 1024 * 1024)
            score += 25;
        else if (size >= 1 * 1024 * 1024)
            score += 10;

        foreach (var word in SecondaryKeywords)
        {
            if (lowerStem.Contains(word, StringComparison.Ordinal))
            {
                score -= 55;
                break;
            }
        }

        return score;
    }

    private static bool IsShippingExe(string exeName) =>
        exeName.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase)
        || exeName.EndsWith("-WinGDK-Shipping.exe", StringComparison.OrdinalIgnoreCase)
        || exeName.EndsWith("-Shipping.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsSteamRuntimeOrTool(string name) =>
        name.StartsWith("Steamworks Common Redistributables", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Proton ", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Proton", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase);

    private static bool IsJunkExecutable(string exeName)
    {
        if (JunkExeExact.Contains(exeName))
            return true;

        foreach (var prefix in JunkExePrefixes)
        {
            if (exeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string NormalizeToken(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }

        return sb.ToString();
    }

    internal static string UnescapeVdf(string value)
    {
        if (!value.Contains('\\'))
            return value;

        var sb = new StringBuilder(value.Length);

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\\' && i + 1 < value.Length)
            {
                char next = value[i + 1];
                if (next is '\\' or '"')
                {
                    sb.Append(next);
                    i++;
                    continue;
                }

                if (next == 't')
                {
                    sb.Append('\t');
                    i++;
                    continue;
                }

                if (next == 'n')
                {
                    sb.Append('\n');
                    i++;
                    continue;
                }
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static string? FindSteamRoot()
    {
        if (OperatingSystem.IsLinux())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
                return null;

            foreach (var candidate in new[]
            {
                Path.Combine(home, ".local", "share", "Steam"),
                Path.Combine(home, ".steam", "steam"),
                Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"),
            })
            {
                if (Directory.Exists(Path.Combine(candidate, "steamapps")))
                    return candidate;
            }

            return null;
        }

        // Поиск корневой папки Steam через реестр и ProgramFilesX86 специфичен для Windows.
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (hkcu?.GetValue("SteamPath") is string path && !string.IsNullOrWhiteSpace(path))
            {
                var normalized = path.Replace('/', '\\');
                if (Directory.Exists(normalized))
                    return normalized;
            }
        }
        catch (Exception)
        {
        }

        try
        {
            using var hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam")
                ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam");
            if (hklm?.GetValue("InstallPath") is string path && !string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                return path;
        }
        catch (Exception)
        {
        }

        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        return Directory.Exists(fallback) ? fallback : null;
    }

    /// <summary>Читает ярлыки <c>.lnk</c> из папки меню «Пуск».</summary>
    internal static IReadOnlyList<DiscoveredProgram> ScanStartMenu(string rootDir)
    {
        var results = new List<DiscoveredProgram>();
        if (!Directory.Exists(rootDir))
            return results;

        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        IEnumerable<string> links;
        try
        {
            links = Directory.EnumerateFiles(
                rootDir,
                "*.lnk",
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                });
        }
        catch (Exception)
        {
            return results;
        }

        foreach (var lnk in links)
        {
            try
            {
                var linkName = Path.GetFileNameWithoutExtension(lnk);
                if (string.IsNullOrWhiteSpace(linkName) || IsJunkLinkName(linkName))
                    continue;

                var target = ResolveShortcutTarget(lnk);
                if (string.IsNullOrWhiteSpace(target)
                    || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || !File.Exists(target))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(windowsDir)
                    && target.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var exeName = Path.GetFileName(target);
                if (IsJunkExecutable(exeName))
                    continue;

                results.Add(new DiscoveredProgram(
                    DisplayName: linkName,
                    ExeName: exeName,
                    Path: target,
                    Category: ProgramCategory.Installed,
                    Source: "Пуск"));
            }
            catch (Exception)
            {
            }
        }

        return results;
    }

    private static IReadOnlyList<DiscoveredProgram> ScanUninstallRegistry()
    {
        // Ветки Uninstall в реестре существуют только на Windows.
        if (!OperatingSystem.IsWindows())
            return [];

        var results = new List<DiscoveredProgram>();
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        var roots = new (RegistryKey Hive, string SubKey)[]
        {
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        };

        foreach (var (hive, subKey) in roots)
        {
            try
            {
                using var key = hive.OpenSubKey(subKey);
                if (key is null)
                    continue;

                foreach (var name in key.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = key.OpenSubKey(name);
                        if (appKey is null)
                            continue;

                        if (appKey.GetValue("SystemComponent") is int sc && sc == 1)
                            continue;

                        var displayName = appKey.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName) || IsJunkLinkName(displayName))
                            continue;

                        var exePath = ExtractExePath(appKey.GetValue("DisplayIcon") as string);
                        if (exePath is null || !File.Exists(exePath))
                            continue;

                        if (!string.IsNullOrEmpty(windowsDir)
                            && exePath.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var exeName = Path.GetFileName(exePath);
                        if (IsJunkExecutable(exeName))
                            continue;

                        results.Add(new DiscoveredProgram(
                            DisplayName: displayName.Trim(),
                            ExeName: exeName,
                            Path: exePath,
                            Category: ProgramCategory.Installed,
                            Source: "Установлено"));
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        return results;
    }

    /// <summary>Извлекает путь к <c>.exe</c> из значения <c>DisplayIcon</c> вроде <c>"C:\App\app.exe",0</c>.</summary>
    internal static string? ExtractExePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var text = raw.Trim();

        // Отбрасываем индекс значка после запятой (",0", ",-101").
        int comma = text.LastIndexOf(',');
        if (comma > 0 && int.TryParse(text[(comma + 1)..].Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            text = text[..comma].Trim();

        text = text.Trim('"');
        text = Environment.ExpandEnvironmentVariables(text);

        return text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && text.IndexOfAny(Path.GetInvalidPathChars()) < 0
            ? text
            : null;
    }

    private static bool IsJunkLinkName(string name) =>
        name.Contains("uninstall", StringComparison.OrdinalIgnoreCase)
        || name.Contains("удалить", StringComparison.OrdinalIgnoreCase)
        || name.Contains("удаление", StringComparison.OrdinalIgnoreCase)
        || name.Contains("readme", StringComparison.OrdinalIgnoreCase)
        || name.Contains("справка", StringComparison.OrdinalIgnoreCase)
        || name.Contains("website", StringComparison.OrdinalIgnoreCase)
        || name.Contains("documentation", StringComparison.OrdinalIgnoreCase);

    private static string FriendlyTitle(string path, string exeName)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var candidate = !string.IsNullOrWhiteSpace(info.FileDescription)
                ? info.FileDescription.Trim()
                : info.ProductName?.Trim();

            if (!string.IsNullOrWhiteSpace(candidate)
                && candidate.Length <= 60
                && !string.Equals(candidate, exeName, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }
        catch (Exception)
        {
        }

        return exeName;
    }

    /// <summary>Разрешает целевой путь ярлыка Windows (<c>.lnk</c>) через COM <c>IShellLinkW</c>.</summary>
    internal static string? ResolveShortcutTarget(string lnkPath)
    {
        // Ярлыки .lnk и COM IShellLinkW доступны только на Windows.
        if (!OperatingSystem.IsWindows())
            return null;

        object? com = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));
            if (type is null)
                return null;

            com = Activator.CreateInstance(type);
            if (com is not IShellLinkW link || com is not IPersistFile persist)
                return null;

            persist.Load(lnkPath, 0);

            var buffer = new StringBuilder(1024);
            int hr = link.GetPath(buffer, buffer.Capacity, IntPtr.Zero, 0);
            if (hr != 0 || buffer.Length == 0)
                return null;

            return Environment.ExpandEnvironmentVariables(buffer.ToString());
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (com is not null && Marshal.IsComObject(com))
                Marshal.FinalReleaseComObject(com);
        }
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        [PreserveSig] int GetIDList(out IntPtr ppidl);
        [PreserveSig] int SetIDList(IntPtr pidl);
        [PreserveSig] int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        [PreserveSig] int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        [PreserveSig] int GetHotkey(out ushort pwHotkey);
        [PreserveSig] int SetHotkey(ushort wHotkey);
        [PreserveSig] int GetShowCmd(out int piShowCmd);
        [PreserveSig] int SetShowCmd(int iShowCmd);
        [PreserveSig] int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        [PreserveSig] int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        [PreserveSig] int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        [PreserveSig] int Resolve(IntPtr hwnd, uint fFlags);
        [PreserveSig] int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        [PreserveSig] int GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}

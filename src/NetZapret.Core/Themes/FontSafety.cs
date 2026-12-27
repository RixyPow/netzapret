namespace NetZapret.Core.Themes;

/// <summary>
/// Защита выбора системных шрифтов от пакетов <c>WindowsApps</c> (MSIX / Microsoft Store).
/// </summary>
/// <remarks>
/// По серии из 6 отчётов (включая NZ-9CEBEA, NZ-8DDC8B, NZ-F923C5, NZ-A6478C, ноябрь–декабрь 2026)
/// и живому замеру 27.12 на Windows 11: <c>Cascadia Mono</c> и <c>Cascadia Code</c> загружаются
/// не из <c>C:\Windows\Fonts</c>, а из версионной папки
/// <c>C:\Program Files\WindowsApps\Microsoft.WindowsTerminal_&lt;версия&gt;\</c>.
/// При фоновом обновлении Windows Terminal старая папка удаляется, пока кэш DirectWrite
/// работающего процесса всё ещё ссылается на прежний путь, и первое обращение к <c>MonoFont</c>
/// (чаще всего всплывающее окно обновления) роняет WPF с <c>FileNotFoundException</c> или
/// <c>UnauthorizedAccessException</c>.
/// </remarks>
public static class FontSafety
{
    public const string DefaultUiFont = "Bahnschrift, Segoe UI";
    public const string DefaultMonoFont = "Consolas";

    /// <summary>
    /// Путь или URI ведёт в версионную папку Store-пакетов (<c>\WindowsApps\</c>).
    /// </summary>
    public static bool IsWindowsAppsPath(string? pathOrUri)
    {
        if (string.IsNullOrWhiteSpace(pathOrUri))
            return false;

        return pathOrUri.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
            || pathOrUri.Contains("/WindowsApps/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Удаляет из списка семейств через запятую небезопасные шрифты;
    /// если ничего не осталось — возвращает <paramref name="fallback"/>.
    /// </summary>
    public static string SanitizeFamilyNames(string? names, string fallback, Func<string, bool> isUnsafe)
    {
        if (string.IsNullOrWhiteSpace(names))
            return fallback;

        var kept = new List<string>();

        foreach (var raw in names.Split(','))
        {
            var part = raw.Trim();
            if (part.Length == 0)
                continue;

            if (!isUnsafe(part))
                kept.Add(part);
        }

        return kept.Count > 0 ? string.Join(", ", kept) : fallback;
    }
}

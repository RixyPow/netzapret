namespace NetZapret.Core;

/// <summary>
/// Где лежит установка: каталог, от которого считаются все пути.
/// </summary>
/// <remarks>
/// <para>
/// Пути к правилам, настройкам и <c>runtime\</c> заданы относительно
/// рабочего каталога, а тот зависит от способа запуска. В дистрибутиве
/// <c>config\</c> лежит рядом с программой, в рабочей копии — уровнем выше
/// <c>build\</c>.
/// </para>
/// <para>
/// Признак — файл <c>config\rules.yaml</c>, а не папка <c>config</c>,
/// и это исправление 23.09 (issue #3). Программа требует прав
/// администратора, а запущенная с повышением получает рабочим каталогом
/// <c>C:\Windows\System32</c> — где папка <c>config</c> есть всегда:
/// там лежат кусты реестра. Прежняя проверка принимала System32 за свою
/// установку, дальше не искала, и окно просило <c>rules.yaml</c>,
/// а подписка собиралась в ноль серверов. Так было и в 0.6.4.
/// </para>
/// </remarks>
public static class InstallRoot
{
    /// <summary>Файл, по которому установка узнаёт себя.</summary>
    public static readonly string Marker = Path.Combine("config", "rules.yaml");

    /// <summary>Общий префикс сообщений о неполной распаковке архива (отчёт NZ-749961, 27.12).</summary>
    public const string IncompleteInstallMarker = "Папка установки неполная";

    /// <summary>Установка ли это.</summary>
    public static bool Is(string directory) =>
        File.Exists(Path.Combine(directory, Marker));

    /// <summary>
    /// Неполная ли это папка установки: нет базового <c>config\rules.yaml</c>
    /// (например, один <c>NetZapret.exe</c> вынесли на Рабочий стол или открыли прямо из архива).
    /// </summary>
    public static bool IsIncomplete(string directory) =>
        string.IsNullOrWhiteSpace(directory) || !Is(directory);

    /// <summary>
    /// Похож ли путь на временную папку просмотра архива проводником Windows, WinRAR или 7-Zip.
    /// </summary>
    public static bool IsInsideArchiveTemp(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return false;

        var normalized = directory.Replace('/', '\\');
        return normalized.Contains(@"\Temp\Temp", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(@".zip\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(@"\Rar$EX", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(@"\7zO", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Понятное объяснение, почему NetZapret не может работать из неполной папки,
    /// и как правильно распаковать архив.
    /// </summary>
    public static string DescribeIncomplete(string directory)
    {
        var shown = string.IsNullOrWhiteSpace(directory) ? "." : directory;

        if (IsInsideArchiveTemp(shown))
        {
            return $"{IncompleteInstallMarker}: похоже, NetZapret.exe запущен прямо из открытого архива без распаковки ({shown}). "
                + @"Распакуйте весь архив целиком в отдельную папку (например, C:\NetZapret) и запускайте NetZapret.exe оттуда.";
        }

        bool hasEngines = !string.IsNullOrWhiteSpace(directory)
            && Directory.Exists(Path.Combine(directory, "engines"));

        if (!hasEngines)
        {
            return $"{IncompleteInstallMarker}: рядом с NetZapret.exe нет папок config и engines ({shown}). "
                + "Похоже, вы перенесли один файл NetZapret.exe без остальных файлов архива. "
                + @"Распакуйте весь архив целиком в отдельную папку (например, C:\NetZapret), "
                + "а на Рабочий стол при желании вынесите ярлык.";
        }

        return $"{IncompleteInstallMarker}: не найден базовый файл config\\rules.yaml ({shown}). "
            + "Перераспакуйте архив NetZapret целиком в ту же папку — личные настройки и подписки не затрутся.";
    }

    /// <summary>
    /// Каталог установки: текущий, если он свой, иначе ближайший вверх
    /// от программы; <c>null</c> — не найден.
    /// </summary>
    /// <remarks>
    /// Текущий спрашивается первым: запуск из своего каталога со своим
    /// набором правил — законный случай, и уводить из него нельзя.
    /// </remarks>
    public static string? Find(string current, string programDirectory)
    {
        if (Is(current))
            return Path.GetFullPath(current);

        for (var directory = new DirectoryInfo(programDirectory); directory is not null; directory = directory.Parent)
        {
            if (Is(directory.FullName))
                return directory.FullName;
        }

        return null;
    }

    /// <summary>
    /// Делает каталог установки рабочим; не найден — оставляет как есть.
    /// </summary>
    public static void MoveTo()
    {
        try
        {
            if (Find(Directory.GetCurrentDirectory(), AppPaths.ProgramDirectory) is { } root)
                Directory.SetCurrentDirectory(root);
        }
        catch (Exception)
        {
            // Не вышло — остаёмся где были: разделы и команды сами скажут,
            // чего им не хватает.
        }
    }
}

using System.Diagnostics;

namespace NetZapret.Core.Programs;

/// <summary>Запущенная программа: имя файла и полный путь.</summary>
public sealed record RunningProgram(string Name, string Path);

/// <summary>
/// Запущенные программы — для выбора программы в «Маршрутах», как в Happ.
/// </summary>
/// <remarks>
/// <para>
/// Владелец 01.10, снимки Happ: программы там выбираются «из списка
/// процессов» или файлом, со значками и путями. У нас программу надо было
/// угадать и вписать в поле поиска, и человек с Diablo 4 так её и не нашёл.
/// </para>
/// <para>
/// Путь — через <c>QueryFullProcessImageName</c>, а не
/// <see cref="Process.MainModule"/>: тот бросает на части процессов (чужая
/// разрядность, защищённые), и список выходил бы с дырами. Процессы,
/// путь которых не отдают и так, пропускаются — выбрать их всё равно нечем.
/// </para>
/// </remarks>
public static class RunningPrograms
{
    /// <summary>По одной записи на путь, по алфавиту имён.</summary>
    public static IReadOnlyList<RunningProgram> List()
    {
        var found = new Dictionary<string, RunningProgram>(StringComparer.OrdinalIgnoreCase);

        foreach (var process in ProcessSnapshot.List())
        {
            if (process.Id is 0 or 4)
                continue;

            if (TryCreate(PathOf(process.Id)) is { } program && !found.ContainsKey(program.Path))
                found[program.Path] = program;
        }

        return found.Values
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Преобразует путь запущенного процесса в запись для выбора в «Маршрутах».
    /// </summary>
    /// <remarks>
    /// В Windows процесс может быть запущен из файла без расширения <c>.exe</c>
    /// (например, служебный агент <c>hosted-compute-agent</c> или временная копия
    /// <c>provjobd.exe2232627891</c>, пойманные на раннере GitHub Actions 17.12).
    /// Правила программ (<see cref="Rules.ProgramRoutes.Normalize"/>) принимают
    /// только имена <c>*.exe</c>, поэтому такие процессы сразу отсеиваются —
    /// выбрать их в маршрут всё равно нельзя.
    /// </remarks>
    internal static RunningProgram? TryCreate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var name = Rules.ProgramRoutes.Normalize(path);
        return name is null ? null : new RunningProgram(name, path);
    }

    /// <summary>
    /// Подходит ли программа под строку поиска — по имени или по пути, как в Happ.
    /// </summary>
    public static bool Matches(RunningProgram program, string? query)
    {
        var text = query?.Trim();

        return string.IsNullOrEmpty(text)
            || program.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
            || program.Path.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Полный путь исполняемого файла процесса; <c>null</c> — не отдают.</summary>
    public static string? PathOf(int processId) =>
        ProcessSnapshot.TryGetExecutablePath(processId);
}

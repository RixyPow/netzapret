namespace NetZapret.Core;

/// <summary>
/// Поиск исполняемого файла <c>sing-box.exe</c> рядом с программой и в каталоге разработки.
/// </summary>
/// <remarks>
/// <para>
/// Каталог <c>engines/</c> ищется строго рядом с программой, без подъёма вверх по дереву:
/// сборка кладёт движок именно туда, а подъём вверх по <c>engines/</c> однажды подхватил
/// посторонний <c>sing-box.exe</c> тремя каталогами выше.
/// </para>
/// <para>
/// Каталог <c>tools/</c>, наоборот, ищется с подъёмом вверх — в сборках разработки программа
/// и тесты запускаются из <c>bin\Debug\net10.0</c>, а движки лежат в корне репозитория.
/// </para>
/// </remarks>
public static class SingBoxExecutable
{
    private static string FileName => OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box";

    /// <summary>Штатный путь поставки <c>engines\sing-box\sing-box.exe</c> рядом с программой.</summary>
    public static string Shipped(string? baseDirectory = null) =>
        Path.Combine(baseDirectory ?? AppPaths.ProgramDirectory, "engines", "sing-box", FileName);

    /// <summary>
    /// Находит <c>sing-box.exe</c>: сначала штатный <c>engines\sing-box\</c>, затем любой
    /// подкаталог <c>engines\</c> рядом с программой, затем <c>tools\</c> с подъёмом вверх.
    /// </summary>
    public static string? Find(string? baseDirectory = null)
    {
        var root = baseDirectory ?? AppPaths.ProgramDirectory;
        var shipped = Shipped(root);

        if (File.Exists(shipped))
            return shipped;

        if (FindIn(Path.Combine(root, "engines")) is { } bundled)
            return bundled;

        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
        {
            if (FindIn(Path.Combine(directory.FullName, "tools")) is { } inTools)
                return inTools;
        }

        return null;
    }

    private static string? FindIn(string root)
    {
        try
        {
            if (!Directory.Exists(root))
                return null;

            return Directory
                .EnumerateFiles(root, FileName, SearchOption.AllDirectories)
                .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Каталог по пути наверх может оказаться чужим и закрытым — идём дальше.
            return null;
        }
    }
}

using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetZapret.Core.Mods;

namespace NetZapret.Core.Themes;

/// <summary>Тема, собранная в редакторе окна, — до записи в папку.</summary>
public sealed record ThemeDraft
{
    public required string Name { get; init; }

    public string? Author { get; init; }

    /// <summary>Все цвета явно: тема из редактора не зависит от основы.</summary>
    public required IReadOnlyDictionary<string, ThemeColor> Colors { get; init; }

    /// <summary>
    /// Шрифт темы — один на интерфейс и заголовки (владелец, 24.09: «лучше
    /// был бы на всю программу один шрифт»); <c>null</c> — системный.
    /// </summary>
    public string? Font { get; init; }

    /// <summary>Картинка фона — любой путь на диске; в тему кладётся копия.</summary>
    public string? BackgroundSource { get; init; }

    public BackgroundFit Fit { get; init; } = BackgroundFit.Cover;

    public double Dim { get; init; } = 0.5;

    public double Blur { get; init; } = 24;

    /// <summary>Картинка на «Главной», уложенная руками (<see cref="ThemeBackground.HomeX"/>); <c>null</c> — как прежде.</summary>
    public double? HomeX { get; init; }

    public double? HomeY { get; init; }

    public double? HomeSize { get; init; }

    /// <summary>
    /// «Главная» с этой темой на всю ширину или с картинкой в карточке
    /// (<see cref="Theme.HomeFullWidth"/>); <c>null</c> — как решит картинка
    /// (<see cref="Theme.HomeWide"/>).
    /// </summary>
    /// <remarks>
    /// С 20.10 выбирается в редакторе. Копия темы его сохраняет: правка
    /// «Рыбки» (выпускаемой с 08.10) иначе поставила бы её ролик в карточку.
    /// </remarks>
    public bool? HomeFullWidth { get; init; }
}

/// <summary>
/// Записывает тему из редактора в <c>themes\</c> и возит темы файлом.
/// </summary>
/// <remarks>
/// <para>
/// Владелец, 24.09: «добавь возможность прям в программе создавать свои
/// темы и сохранять в файл». Тема из редактора — такая же папка
/// с theme.json, как тема художника, и читается тем же ThemeLoader с той же
/// проверкой: второго пути для «своих» тем быть не должно.
/// </para>
/// <para>
/// Встроенные темы не перезаписываются: их пришлось бы чинить после
/// каждого обновления, а поставленные с программой файлы обновление
/// вернуло бы молча. Правка встроенной сохраняется новой темой.
/// </para>
/// </remarks>
public static class ThemeWriter
{
    private const long MaxThemeArchiveBytes = 100L * 1024 * 1024;
    private const long MaxThemeExtractedBytes = 128L * 1024 * 1024;
    private const int MaxThemeEntries = 256;

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
    };

    private static bool IsShipped(string id) =>
        ThemeLoader.Shipped.Contains(id, StringComparer.OrdinalIgnoreCase);

    private static bool IsSafeFolderId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)
            || id.IndexOfAny(['\\', '/', ':']) >= 0
            || id.Trim('.').Length == 0
            || id[^1] is ' ' or '.')
        {
            return false;
        }

        var dot = id.IndexOf('.');
        var stem = (dot >= 0 ? id[..dot] : id).TrimEnd(' ');
        return !ReservedNames.Contains(stem);
    }

    /// <summary>
    /// Записывает тему; <paramref name="id"/> — папка правимой темы, <c>null</c> — новая.
    /// </summary>
    /// <returns>Имя папки, в которую записано.</returns>
    public static string Save(ThemeDraft draft, string? id = null, string? root = null)
    {
        var themes = root ?? ThemeLoader.DefaultRoot;
        Directory.CreateDirectory(themes);

        var target = id is not null && IsSafeFolderId(id) && !IsShipped(id)
            ? id
            : Unique(Slug(draft.Name), themes);

        var folder = Path.Combine(themes, target);
        Directory.CreateDirectory(folder);

        var json = new JsonObject
        {
            ["name"] = draft.Name.Trim(),
        };

        if (!string.IsNullOrWhiteSpace(draft.Author))
            json["author"] = draft.Author.Trim();

        if (draft.HomeFullWidth is { } wide)
            json["homeFullWidth"] = wide;

        var colors = new JsonObject();

        // Цвета значка — только заданные: незаданный берёт цвета самой темы
        // (Theme.Logo) и сменится вместе с ними.
        foreach (var slot in ThemeSlots.All.Concat(ThemeSlots.Logo))
        {
            if (draft.Colors.TryGetValue(slot, out var color))
                colors[slot] = color.ToString();
        }

        json["colors"] = colors;

        if (!string.IsNullOrWhiteSpace(draft.Font))
            json["fonts"] = new JsonObject { ["ui"] = draft.Font.Trim(), ["display"] = draft.Font.Trim() };

        if (draft.BackgroundSource is { } source)
        {
            var name = "background" + Path.GetExtension(source).ToLowerInvariant();
            var copy = Path.Combine(folder, name);

            // Картинка могла уже лежать в этой папке — тогда копировать
            // её саму в себя незачем, а File.Copy на тот же путь упал бы.
            if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(copy), StringComparison.OrdinalIgnoreCase))
            {
                // Сначала копируем новый файл, и только после успеха убираем старые background.*:
                // при сбое копирования прежний фон не пропадёт.
                File.Copy(source, copy, overwrite: true);

                var copyFull = Path.GetFullPath(copy);
                foreach (var old in Directory.GetFiles(folder, "background.*"))
                {
                    if (!string.Equals(Path.GetFullPath(old), copyFull, StringComparison.OrdinalIgnoreCase))
                        File.Delete(old);
                }
            }

            var background = new JsonObject
            {
                ["image"] = name,
                ["fit"] = draft.Fit.ToString().ToLowerInvariant(),
                ["dim"] = Math.Round(draft.Dim, 2),
                ["blur"] = Math.Round(draft.Blur),
            };

            // Только если уложена руками: без этого «Главная» раскладывает как прежде.
            if (draft.HomeX is { } x && draft.HomeY is { } y && draft.HomeSize is { } size)
                background["home"] = new JsonObject { ["x"] = Math.Round(x, 3), ["y"] = Math.Round(y, 3), ["size"] = Math.Round(size, 3) };

            json["background"] = background;
        }
        else
        {
            foreach (var old in Directory.GetFiles(folder, "background.*"))
                File.Delete(old);
        }

        var text = json.ToJsonString(WriteJsonOptions);

        AtomicFile.WriteAllText(Path.Combine(folder, ThemeLoader.FileName), text);

        return target;
    }

    /// <summary>Тема одним файлом — чтобы ею поделиться.</summary>
    public static void Export(string id, string zipPath, string? root = null) =>
        Export(id, zipPath, root, includeMods: root is null, modsDirectory: null, modsStatePath: null);

    internal static void Export(string id, string zipPath, string? root, bool includeMods, string? modsDirectory, string? modsStatePath)
    {
        if (!IsSafeFolderId(id))
            throw new ArgumentException($"«{id}» — не имя папки темы", nameof(id));

        var folder = ThemeLoader.FindFolder(id, root, includeMods, modsDirectory, modsStatePath)
            ?? Path.Combine(root ?? ThemeLoader.DefaultRoot, id);

        if (ModDiscovery.IsReparsePoint(folder))
            throw new InvalidOperationException("Папка темы является символической ссылкой — экспорт запрещён.");

        if (File.Exists(zipPath))
            File.Delete(zipPath);

        ZipFile.CreateFromDirectory(folder, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
    }

    /// <summary>
    /// Кладёт тему из файла в <c>themes\</c>; возвращает имя папки.
    /// </summary>
    /// <remarks>
    /// Файл чужой. Распаковывается во временную папку с ограничениями размера
    /// и числа файлов и берётся только то, что похоже на тему: theme.json в корне.
    /// </remarks>
    public static string Import(string zipPath, string? root = null)
    {
        var archiveInfo = new FileInfo(zipPath);

        if (archiveInfo.Exists && archiveInfo.Length > MaxThemeArchiveBytes)
            throw new InvalidDataException($"Архив темы превышает допустимый размер ({MaxThemeArchiveBytes / 1024 / 1024} МБ).");

        var themes = root ?? ThemeLoader.DefaultRoot;
        var temp = Path.Combine(Path.GetTempPath(), $"netzapret-theme-{Guid.NewGuid():N}");

        try
        {
            ExtractThemeSafely(zipPath, temp);

            var themeJsonPath = Path.Combine(temp, ThemeLoader.FileName);

            if (!File.Exists(themeJsonPath))
                throw new InvalidDataException($"В файле нет {ThemeLoader.FileName} — это не тема NetZapret.");

            if (new FileInfo(themeJsonPath).Length > ThemeLoader.MaxThemeJsonBytes)
                throw new InvalidDataException($"{ThemeLoader.FileName} превышает допустимый размер (512 КБ).");

            string name = Path.GetFileNameWithoutExtension(zipPath);

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(themeJsonPath),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("name", out var n)
                    && n.ValueKind == JsonValueKind.String
                    && n.GetString() is { Length: > 0 } title)
                {
                    name = title;
                }
            }
            catch (JsonException)
            {
                // Имя возьмём из файла; саму тему проверит загрузчик.
            }

            Directory.CreateDirectory(themes);
            var id = Unique(Slug(name), themes);

            MoveDirectory(temp, Path.Combine(themes, id));
            return id;
        }
        finally
        {
            try
            {
                if (Directory.Exists(temp))
                    Directory.Delete(temp, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Временная папка может быть кратко занята антивирусом — не перекрываем итог импорта.
            }
        }
    }

    private static void ExtractThemeSafely(string zipPath, string destination)
    {
        Directory.CreateDirectory(destination);
        var root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        using var zip = ZipFile.OpenRead(zipPath);

        if (zip.Entries.Count > MaxThemeEntries)
            throw new InvalidDataException($"В архиве темы слишком много файлов ({zip.Entries.Count}, предел {MaxThemeEntries}).");

        long totalBytes = 0;
        var buffer = new byte[65536];

        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.StartsWith('/') || entry.FullName.StartsWith('\\'))
                throw new InvalidDataException("Архив темы содержит недопустимый путь.");

            var rel = entry.FullName.Replace('\\', '/');

            if (rel.Length == 0)
                continue;

            // Запрещаем NTFS ADS («:»), зарезервированные имена устройств Windows (CON, NUL, COM1…),
            // хвостовые точки/пробелы и управляющие знаки наряду с Zip Slip.
            var trimmedRel = rel.TrimEnd('/');
            if (trimmedRel.Length > 0 && !IsSafeThemeArchivePath(trimmedRel))
                throw new InvalidDataException("Архив темы содержит недопустимый путь.");

            if (rel.EndsWith('/'))
            {
                var dirPath = Path.GetFullPath(Path.Combine(destination, rel));
                if (!dirPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Архив темы содержит недопустимый путь.");

                Directory.CreateDirectory(dirPath);
                continue;
            }

            var target = Path.GetFullPath(Path.Combine(destination, rel));

            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Архив темы содержит недопустимый путь.");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);

            int read;

            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalBytes += read;

                if (totalBytes > MaxThemeExtractedBytes)
                    throw new InvalidDataException($"Распакованная тема превышает предел ({MaxThemeExtractedBytes / 1024 / 1024} МБ).");

                output.Write(buffer, 0, read);
            }
        }
    }

    private static bool IsSafeThemeArchivePath(string normalizedPath)
    {
        foreach (var segment in normalizedPath.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
                return false;

            if (segment[^1] is ' ' or '.')
                return false;

            if (segment.Contains(':') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;

            foreach (var ch in segment)
            {
                if (ch < 0x20)
                    return false;
            }

            int dot = segment.IndexOf('.');
            var stem = (dot >= 0 ? segment[..dot] : segment).TrimEnd(' ');
            if (ReservedNames.Contains(stem))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Переносит распакованную папку в <c>themes\</c>: <see cref="Directory.Move"/>
    /// не работает между разными дисками (например, <c>C:\Temp</c> → <c>D:\NetZapret</c>),
    /// поэтому при межтомной ошибке копирует дерево целиком.
    /// </summary>
    private static void MoveDirectory(string source, string destination)
    {
        var sourceRoot = Path.GetPathRoot(Path.GetFullPath(source));
        var destRoot = Path.GetPathRoot(Path.GetFullPath(destination));

        if (string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (IOException) when (!Directory.Exists(destination))
            {
                // Межтомная ссылка / точка монтирования — скопируем ниже.
            }
        }

        CopyDirectory(source, destination);
        Directory.Delete(source, recursive: true);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);

        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }

    /// <summary>Имя папки из названия: допустимые в Windows знаки, без пробелов по краям.</summary>
    internal static string Slug(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Select(c => bad.Contains(c) || char.IsWhiteSpace(c) ? '-' : char.ToLowerInvariant(c)).ToArray());

        cleaned = cleaned.Trim('-', '.');
        if (cleaned.Length > 40)
            cleaned = cleaned[..40].TrimEnd('-', '.');

        int dot = cleaned.IndexOf('.');
        var stem = (dot >= 0 ? cleaned[..dot] : cleaned).TrimEnd(' ');

        if (cleaned.Length == 0 || ReservedNames.Contains(stem))
            return "theme";

        return cleaned;
    }

    /// <summary>
    /// Удаляет свою тему — её папку в <c>themes\</c>. Встроенную — нет.
    /// </summary>
    /// <remarks>
    /// Владелец 21.10: «добавь кнопку удалить тему». Папка уходит в корзину
    /// Windows, а не стирается: тему собирают вечерами, с картинкой и
    /// укладкой, и случайное нажатие стоило бы её целиком. Встроенные не
    /// удаляются: обновление всё равно вернуло бы их файлы.
    /// </remarks>
    /// <param name="recycle">В корзину; тесты стирают свою временную папку сами.</param>
    public static void Delete(string id, string? root = null, bool recycle = true)
    {
        if (IsShipped(id))
            throw new InvalidOperationException("встроенные темы едут с программой и не удаляются");

        // Имя папки, а не путь: «..\config» из чужой строки не должно ничего удалить.
        if (!IsSafeFolderId(id))
            throw new ArgumentException($"«{id}» — не имя папки темы", nameof(id));

        var folder = Path.Combine(root ?? ThemeLoader.DefaultRoot, id);

        if (!Directory.Exists(folder))
            return;

        // Если папка темы оказалась символической ссылкой / NTFS junction, снимаем только саму ссылку.
        if (ModDiscovery.IsReparsePoint(folder))
        {
            Directory.Delete(folder, recursive: false);
            return;
        }

        if (recycle)
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                folder,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        else
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string Unique(string slug, string root)
    {
        var id = slug;

        for (int i = 2; Directory.Exists(Path.Combine(root, id)) || IsShipped(id); i++)
            id = $"{slug}-{i}";

        return id;
    }
}

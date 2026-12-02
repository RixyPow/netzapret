using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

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
    /// <summary>
    /// Записывает тему; <paramref name="id"/> — папка правимой темы, <c>null</c> — новая.
    /// </summary>
    /// <returns>Имя папки, в которую записано.</returns>
    public static string Save(ThemeDraft draft, string? id = null, string? root = null)
    {
        var themes = root ?? ThemeLoader.DefaultRoot;
        Directory.CreateDirectory(themes);

        var target = id is not null && !ThemeLoader.Shipped.Contains(id)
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
                // Прежняя картинка другого формата осталась бы лежать мёртвым грузом.
                foreach (var old in Directory.GetFiles(folder, "background.*"))
                    File.Delete(old);

                File.Copy(source, copy, overwrite: true);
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

        var text = json.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        File.WriteAllText(Path.Combine(folder, ThemeLoader.FileName), text, new UTF8Encoding(false));

        return target;
    }

    /// <summary>Тема одним файлом — чтобы ею поделиться.</summary>
    public static void Export(string id, string zipPath, string? root = null) =>
        Export(id, zipPath, root, includeMods: root is null, modsDirectory: null, modsStatePath: null);

    internal static void Export(string id, string zipPath, string? root, bool includeMods, string? modsDirectory, string? modsStatePath)
    {
        var folder = ThemeLoader.FindFolder(id, root, includeMods, modsDirectory, modsStatePath)
            ?? Path.Combine(root ?? ThemeLoader.DefaultRoot, id);

        if (File.Exists(zipPath))
            File.Delete(zipPath);

        ZipFile.CreateFromDirectory(folder, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
    }

    /// <summary>
    /// Кладёт тему из файла в <c>themes\</c>; возвращает имя папки.
    /// </summary>
    /// <remarks>
    /// Файл чужой. Распаковывается во временную папку и берётся только
    /// то, что там похоже на тему: theme.json в корне. Путь за пределы
    /// папки .NET при распаковке не пустит, а дальше тему проверит
    /// ThemeLoader — как любую другую.
    /// </remarks>
    public static string Import(string zipPath, string? root = null)
    {
        var themes = root ?? ThemeLoader.DefaultRoot;
        var temp = Path.Combine(Path.GetTempPath(), $"netzapret-theme-{Guid.NewGuid():N}");

        try
        {
            ZipFile.ExtractToDirectory(zipPath, temp);

            if (!File.Exists(Path.Combine(temp, ThemeLoader.FileName)))
                throw new InvalidDataException($"В файле нет {ThemeLoader.FileName} — это не тема NetZapret.");

            string name = Path.GetFileNameWithoutExtension(zipPath);

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(temp, ThemeLoader.FileName)),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

                if (document.RootElement.TryGetProperty("name", out var n)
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
            if (Directory.Exists(temp))
                Directory.Delete(temp, recursive: true);
        }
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

        return cleaned.Length == 0 ? "theme" : cleaned.Length > 40 ? cleaned[..40] : cleaned;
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
        if (ThemeLoader.Shipped.Contains(id))
            throw new InvalidOperationException("встроенные темы едут с программой и не удаляются");

        // Имя папки, а не путь: «..\config» из чужой строки не должно ничего удалить.
        if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(['\\', '/', ':']) >= 0 || id.Trim('.').Length == 0)
            throw new ArgumentException($"«{id}» — не имя папки темы", nameof(id));

        var folder = Path.Combine(root ?? ThemeLoader.DefaultRoot, id);

        if (!Directory.Exists(folder))
            return;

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

        for (int i = 2; Directory.Exists(Path.Combine(root, id)) || ThemeLoader.Shipped.Contains(id); i++)
            id = $"{slug}-{i}";

        return id;
    }
}

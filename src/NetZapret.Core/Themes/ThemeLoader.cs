using System.Text.Json;
using NetZapret.Core.Mods;

namespace NetZapret.Core.Themes;

/// <summary>Тема, прочитанная из папки, или то, почему её нельзя применить.</summary>
public sealed record ThemeLoad(string Id, string Folder, Theme? Theme, IReadOnlyList<string> Problems)
{
    public bool Ok => Theme is not null && Problems.Count == 0;
}

/// <summary>
/// Читает темы из папки <c>themes\</c>: по теме на папку, в каждой <c>theme.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// Файл — чужой: его пишет художник, а не мы. Отсюда строгость. Путь
/// к картинке и шрифтам — только имя внутри папки темы: ни ссылок в сеть,
/// ни абсолютных путей, ни <c>..</c>. Незнакомый слот цвета — ошибка,
/// а не молча пропущенная строка: опечатка в имени слота иначе выглядела бы
/// как «художник не задал цвет», и тема вышла бы не той, что нарисована.
/// </para>
/// <para>
/// <c>"base": "dark"</c> берёт недостающие цвета и шрифты у встроенной темы,
/// чтобы не заполнять все четырнадцать слотов ради трёх своих. Один уровень:
/// основа сама на другую основу не ссылается.
/// </para>
/// </remarks>
public static class ThemeLoader
{
    public const string FileName = "theme.json";

    /// <summary>Встроенные темы — они же основы для чужих.</summary>
    public static IReadOnlyList<string> BuiltIn { get; } = ["dark", "light"];

    /// <summary>
    /// Темы, которые едут с программой, — в этом порядке в списке выбора.
    /// </summary>
    /// <remarks>
    /// Серая и тёмно-синяя добавлены 24.09 по просьбе владельца, пять цветных —
    /// 30.09 («пару расцветок на любой вкус»). Основами
    /// они не служат: основа — только тёмная и светлая, чтобы чужая тема
    /// не зависела от темы, которую мы однажды поправим. С картинкой едут
    /// только те, что по слову владельца: «Слойка 1» (30.09), Blissfield (01.10),
    /// «Рыбка» с живым фоном (08.10), «Слойка 2» (20.10) и «Слойка 3» — светлая,
    /// арт Слойки (27.10: «да, добавить»).
    /// </remarks>
    public static IReadOnlyList<string> Shipped { get; } = ["dark", "light", "grey", "tinted", "violet", "ocean", "coffee", "rose", "cream", "sloyka1", "sloyka2", "sloyka3", "blissfield", "fish"];

    private static readonly Dictionary<string, int> ShippedOrder = Shipped
        .Select((id, index) => (id, index))
        .ToDictionary(x => x.id, x => x.index, StringComparer.OrdinalIgnoreCase);

    public const long MaxImageBytes = 20 * 1024 * 1024;
    public const long MaxFontBytes = 8 * 1024 * 1024;
    public const long MaxThemeJsonBytes = 512 * 1024;

    /// <summary>
    /// Видео фона больше картинки: двенадцать секунд по кругу в приличном
    /// качестве весят десятки мегабайт, а картинке и двадцати много.
    /// </summary>
    public const long MaxVideoBytes = 64 * 1024 * 1024;

    private static readonly string[] ImageTypes = [".png", ".jpg", ".jpeg"];

    /// <summary>
    /// Живой фон — только mp4 (07.10, владелец: «именно как фон эта гифка
    /// должна быть»). Его WPF играет сам, через Windows Media Foundation.
    /// GIF фоном не годится: кадр 1920×1080 — 8 МБ памяти, сотня кадров —
    /// почти гигабайт, а сжимать на лету WPF его не умеет.
    /// </summary>
    private static readonly string[] VideoTypes = [".mp4"];
    private static readonly string[] FontTypes = [".ttf", ".otf"];

    /// <summary>Папка тем у установки.</summary>
    public static string DefaultRoot => Path.GetFullPath("themes");

    /// <summary>Все темы из папки: встроенные первыми, затем по имени (плюс темы включённых модов).</summary>
    public static IReadOnlyList<ThemeLoad> LoadAll(string? root = null) =>
        LoadAll(root, includeMods: root is null, modsDirectory: null, modsStatePath: null);

    internal static IReadOnlyList<ThemeLoad> LoadAll(string? root, bool includeMods, string? modsDirectory, string? modsStatePath)
    {
        var folder = root ?? DefaultRoot;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loaded = new List<ThemeLoad>();
        // Кэш встроенных основ (dark/light) на один обход, чтобы не перечитывать их 15 раз.
        var bases = new Dictionary<string, ThemeLoad>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(folder))
        {
            foreach (var dir in Directory.GetDirectories(folder))
            {
                if (!File.Exists(Path.Combine(dir, FileName)))
                    continue;

                var item = LoadFolder(dir, folder, bases);
                if (seen.Add(item.Id))
                    loaded.Add(item);
            }
        }

        // Темы из включённых модов подхватываются только для рабочей установки (не при явном root в тестах).
        // Вторым аргументом передаём именно folder (корень тем программы), чтобы темы модов
        // с "base": "dark" / "light" находили встроенные основы в themes\.
        if (includeMods)
        {
            foreach (var modTheme in ModContent.ThemeFolders(modsDirectory, modsStatePath))
            {
                var item = LoadFolder(modTheme, folder, bases);
                if (seen.Add(item.Id))
                    loaded.Add(item);
            }
        }

        return loaded
            .OrderBy(t => ShippedOrder.TryGetValue(t.Id, out int rank) ? rank : int.MaxValue)
            .ThenBy(t => t.Theme?.Name ?? t.Id, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Одна тема по имени папки (ищет в <c>themes\</c>, а затем в темах включённых модов).</summary>
    public static ThemeLoad Load(string id, string? root = null) =>
        Load(id, root, includeMods: root is null, modsDirectory: null, modsStatePath: null);

    /// <summary>Возвращает папку темы (<c>themes\&lt;id&gt;</c> или папку темы внутри включённого мода).</summary>
    public static string? FindFolder(string id, string? root = null) =>
        FindFolder(id, root, includeMods: root is null, modsDirectory: null, modsStatePath: null);

    internal static bool IsSafeThemeId(string? id) =>
        !string.IsNullOrWhiteSpace(id)
        && id.IndexOfAny(['\\', '/', ':']) < 0
        && id.Trim('.').Length > 0
        && id[^1] is not (' ' or '.');

    internal static string? FindFolder(string id, string? root, bool includeMods, string? modsDirectory, string? modsStatePath)
    {
        if (!IsSafeThemeId(id))
            return null;

        var baseDir = root ?? DefaultRoot;
        var primary = Path.Combine(baseDir, id);

        if (File.Exists(Path.Combine(primary, FileName)))
            return primary;

        if (!includeMods)
            return null;

        foreach (var modTheme in ModContent.ThemeFolders(modsDirectory, modsStatePath))
        {
            var folderId = Path.GetFileName(modTheme.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            if (string.Equals(folderId, id, StringComparison.OrdinalIgnoreCase))
                return modTheme;
        }

        return null;
    }

    /// <summary><c>true</c>, если тема с этим id идёт из папки включённого мода, а не из <c>themes\</c>.</summary>
    public static bool IsFromMod(string id, string? root = null) =>
        IsFromMod(id, root, modsDirectory: null, modsStatePath: null);

    internal static bool IsFromMod(string id, string? root, string? modsDirectory, string? modsStatePath)
    {
        if (!IsSafeThemeId(id))
            return false;

        var baseDir = root ?? DefaultRoot;
        if (File.Exists(Path.Combine(baseDir, id, FileName)))
            return false;

        foreach (var modTheme in ModContent.ThemeFolders(modsDirectory, modsStatePath))
        {
            var folderId = Path.GetFileName(modTheme.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            if (string.Equals(folderId, id, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    internal static ThemeLoad Load(string id, string? root, bool includeMods, string? modsDirectory, string? modsStatePath)
    {
        var baseDir = root ?? DefaultRoot;

        if (!IsSafeThemeId(id))
        {
            return new ThemeLoad(id ?? string.Empty, baseDir, null, ["недопустимое имя папки темы"]);
        }

        var primary = Path.Combine(baseDir, id);

        if (File.Exists(Path.Combine(primary, FileName)) || !includeMods)
            return LoadFolder(primary, baseDir);

        if (FindFolder(id, baseDir, includeMods: true, modsDirectory, modsStatePath) is { } modTheme)
            return LoadFolder(modTheme, baseDir);

        return LoadFolder(primary, baseDir);
    }

    private static ThemeLoad LoadFolder(string folder, string root, Dictionary<string, ThemeLoad>? bases = null)
    {
        var id = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var problems = new List<string>();

        JsonElement json;

        try
        {
            var themeFile = Path.Combine(folder, FileName);

            if (ModDiscovery.IsReparsePoint(folder) || ModDiscovery.IsReparsePoint(themeFile))
                return new ThemeLoad(id, folder, null, [$"{FileName}: символические ссылки запрещены"]);

            if (new FileInfo(themeFile).Length > MaxThemeJsonBytes)
                return new ThemeLoad(id, folder, null, [$"{FileName} превышает допустимый размер (512 КБ)"]);

            using var document = JsonDocument.Parse(File.ReadAllText(themeFile),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            json = document.RootElement.Clone();

            if (json.ValueKind != JsonValueKind.Object)
                return new ThemeLoad(id, folder, null, [$"{FileName}: корень файла должен быть JSON-объектом"]);
        }
        catch (Exception ex)
        {
            return new ThemeLoad(id, folder, null, [$"{FileName} не читается: {ex.GetBaseException().Message}"]);
        }

        // Основа: только встроенная и только одним уровнем.
        Theme? basis = null;

        if (Text(json, "base") is { } baseId)
        {
            if (!BuiltIn.Contains(baseId, StringComparer.OrdinalIgnoreCase)
                || string.Equals(baseId, id, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"основа «{baseId}» — такой встроенной темы нет; бывают {string.Join(", ", BuiltIn)}");
            }
            else
            {
                ThemeLoad loaded;

                if (bases is not null && bases.TryGetValue(baseId, out var cachedBase))
                {
                    loaded = cachedBase;
                }
                else
                {
                    loaded = LoadFolder(Path.Combine(root, baseId), root, bases);

                    if (bases is not null)
                        bases[baseId] = loaded;
                }

                if (loaded.Theme is null)
                    problems.Add($"основа «{baseId}» не прочиталась: {string.Join("; ", loaded.Problems)}");
                else
                    basis = loaded.Theme;
            }
        }

        var colors = new Dictionary<string, ThemeColor>(StringComparer.Ordinal);

        if (json.TryGetProperty("colors", out var colorsJson) && colorsJson.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in colorsJson.EnumerateObject())
            {
                if (!ThemeSlots.All.Contains(property.Name) && !ThemeSlots.Logo.Contains(property.Name))
                    problems.Add($"незнакомый цвет «{property.Name}»; слоты: {string.Join(", ", ThemeSlots.All.Concat(ThemeSlots.Logo))}");
                else if (property.Value.ValueKind != JsonValueKind.String
                    || !ThemeColor.TryParse(property.Value.GetString(), out var color))
                    problems.Add($"цвет «{property.Name}» = «{property.Value}» — нужно #RRGGBB или #AARRGGBB");
                else
                    colors[property.Name] = color;
            }
        }

        foreach (var slot in ThemeSlots.All)
        {
            if (colors.ContainsKey(slot))
                continue;

            if (basis is not null)
                colors[slot] = basis[slot];
            else
                problems.Add($"нет цвета «{slot}» — задайте его или укажите \"base\": \"dark\"");
        }

        // Текст полупрозрачным быть не может: сквозь него видно то, на чём
        // он стоит, и проверить контраст заранее нельзя.
        foreach (var slot in new[] { ThemeSlots.Text, ThemeSlots.Muted, ThemeSlots.Faint, ThemeSlots.Accent,
                     ThemeSlots.Danger, ThemeSlots.Warn, ThemeSlots.OnAccent, ThemeSlots.Backdrop })
        {
            if (colors.TryGetValue(slot, out var color) && !color.Opaque)
                problems.Add($"цвет «{slot}» должен быть непрозрачным");
        }

        var fontsJson = json.TryGetProperty("fonts", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;

        string Font(string key, string fallback) =>
            (fontsJson.ValueKind == JsonValueKind.Object ? Text(fontsJson, key) : null) ?? fallback;

        var ui = Font("ui", basis?.Fonts.Ui ?? FontSafety.DefaultUiFont);

        var files = new List<string>();

        if (fontsJson.ValueKind == JsonValueKind.Object
            && fontsJson.TryGetProperty("files", out var filesJson) && filesJson.ValueKind == JsonValueKind.Array)
        {
            foreach (var file in filesJson.EnumerateArray())
            {
                var fileName = file.ValueKind == JsonValueKind.String ? file.GetString() : null;
                if (Inside(folder, fileName, FontTypes, MaxFontBytes, "шрифт", problems) is { } path)
                    files.Add(path);
            }
        }

        var fonts = new ThemeFonts
        {
            Ui = ui,
            Mono = Font("mono", basis?.Fonts.Mono ?? FontSafety.DefaultMonoFont),
            Display = Font("display", basis?.Fonts.Display ?? ui),
            Files = files,
        };

        ThemeBackground? background = null;

        if (json.TryGetProperty("background", out var bg) && bg.ValueKind == JsonValueKind.Object)
        {
            var name = Text(bg, "image");
            var image = name is not null && VideoTypes.Contains(Path.GetExtension(name).ToLowerInvariant())
                ? Inside(folder, name, VideoTypes, MaxVideoBytes, "видео фона", problems)
                : Inside(folder, name, ImageTypes, MaxImageBytes, "картинка фона", problems);

            var fit = BackgroundFit.Cover;

            if (Text(bg, "fit") is { } fitText && !Enum.TryParse(fitText, ignoreCase: true, out fit))
                problems.Add($"укладка фона «{fitText}» — бывает cover, contain или tile");

            double dim = 0.5;
            if (bg.TryGetProperty("dim", out _))
            {
                if (Number(bg, "dim") is { } parsedDim)
                    dim = parsedDim;
                else
                    problems.Add("затемнение фона — нужно конечное число от 0 до 1");
            }

            double blur = 24;
            if (bg.TryGetProperty("blur", out _))
            {
                if (Number(bg, "blur") is { } parsedBlur)
                    blur = parsedBlur;
                else
                    problems.Add("размытие фона — нужно конечное число от 0 до 80");
            }

            if (dim is < 0 or > 1)
                problems.Add($"затемнение фона {dim} — нужно число от 0 до 1");

            if (blur is < 0 or > 80)
                problems.Add($"размытие фона {blur} — нужно число от 0 до 80");

            // Картинка на «Главной», уложенная руками (15.10).
            double? homeX = null, homeY = null, homeSize = null;

            if (bg.TryGetProperty("home", out var home) && home.ValueKind == JsonValueKind.Object)
            {
                homeX = Number(home, "x");
                homeY = Number(home, "y");
                homeSize = Number(home, "size");

                if (homeX is null || homeY is null || homeSize is null)
                    problems.Add("картинка на «Главной» — нужны x, y и size");
                else if (homeX is < 0 or > 1 || homeY is < 0 or > 1)
                    problems.Add($"середина картинки на «Главной» {homeX}, {homeY} — нужны числа от 0 до 1");
                else if (homeSize is < SideArtLayout.MinSize or > SideArtLayout.MaxSize)
                    problems.Add($"размер картинки на «Главной» {homeSize} — нужно от {SideArtLayout.MinSize} до {SideArtLayout.MaxSize}");
            }

            if (image is not null)
            {
                background = new ThemeBackground
                {
                    Image = image,
                    Fit = fit,
                    Dim = Math.Clamp(dim, 0, 1),
                    Blur = Math.Clamp(blur, 0, 80),
                    HomeX = homeX is { } x ? Math.Clamp(x, 0, 1) : null,
                    HomeY = homeY is { } y ? Math.Clamp(y, 0, 1) : null,
                    HomeSize = homeSize is { } size ? Math.Clamp(size, SideArtLayout.MinSize, SideArtLayout.MaxSize) : null,
                };
            }
        }

        // В colors могут лежать необязательные слоты значка (ThemeSlots.Logo),
        // поэтому сверять нужно наличие каждого обязательного слота, а не просто Count:
        // иначе при нехватке обязательного цвета и наличии слотов значка проверка
        // контраста ниже упадёт с KeyNotFoundException.
        if (problems.Count > 0 && !ThemeSlots.All.All(colors.ContainsKey))
            return new ThemeLoad(id, folder, null, problems);

        var theme = new Theme
        {
            Id = id,
            Name = Text(json, "name") ?? id,
            Author = Text(json, "author"),
            Folder = Path.GetFullPath(folder),
            Colors = colors,
            Fonts = fonts,
            Background = background,
            HomeFullWidth = json.TryGetProperty("homeFullWidth", out var wide) && wide.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? wide.GetBoolean()
                : null,
        };

        // Контраст без картинки сверяется здесь; с картинкой — ещё раз в окне,
        // когда яркость картинки измерена.
        foreach (var failure in ThemeContrast.Check(theme))
            problems.Add("не читается: " + failure);

        return new ThemeLoad(id, folder, theme, problems);
    }

    /// <summary>
    /// Полный путь к файлу внутри папки темы; <c>null</c> и запись в проблемы — если нельзя.
    /// </summary>
    private static string? Inside(string folder, string? name, string[] types, long maxBytes, string what, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            problems.Add($"{what}: имя файла не указано");
            return null;
        }

        if (name.Contains("://", StringComparison.Ordinal) || name.Contains(':') || Path.IsPathRooted(name))
        {
            problems.Add($"{what} «{name}»: только файл в папке темы, не ссылка и не путь");
            return null;
        }

        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(folder, name));

        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"{what} «{name}»: выходит за папку темы");
            return null;
        }

        if (!types.Contains(Path.GetExtension(full).ToLowerInvariant()))
        {
            problems.Add($"{what} «{name}»: годится {string.Join(", ", types)}");
            return null;
        }

        var info = new FileInfo(full);

        if (!info.Exists)
        {
            problems.Add($"{what} «{name}»: файла нет в папке темы");
            return null;
        }

        if (HasReparsePointBetween(folder, full))
        {
            problems.Add($"{what} «{name}»: символические ссылки в теме запрещены");
            return null;
        }

        if (info.Length > maxBytes)
        {
            problems.Add($"{what} «{name}»: {info.Length / 1024 / 1024} МБ, предел {maxBytes / 1024 / 1024} МБ");
            return null;
        }

        return full;
    }

    private static bool HasReparsePointBetween(string rootFolder, string targetFile)
    {
        var rootFull = Path.GetFullPath(rootFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var current = Path.GetFullPath(targetFile);

        while (!string.IsNullOrEmpty(current))
        {
            if (ModDiscovery.IsReparsePoint(current))
                return true;

            if (string.Equals(current, rootFull, StringComparison.OrdinalIgnoreCase))
                break;

            var parent = Path.GetDirectoryName(current);
            if (parent is null || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;

            current = parent;
        }

        return false;
    }

    private static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 } text
            ? text.Trim()
            : null;

    private static double? Number(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var number)
        && double.IsFinite(number)
            ? number
            : null;
}

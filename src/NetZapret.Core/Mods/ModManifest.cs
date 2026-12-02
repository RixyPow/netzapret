using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NetZapret.Core.Mods;

/// <summary>Уровень доверия к моду.</summary>
public enum ModTrust
{
    /// <summary>Сторонний мод, установленный пользователем вручную — не проверялся автором NetZapret.</summary>
    Unverified = 0,

    /// <summary>Одобрен автором NetZapret в официальном каталоге.</summary>
    Approved = 1,

    /// <summary>Собственный мод автора NetZapret.</summary>
    Official = 2,
}

/// <summary>Описание мода из файла <c>mod.json</c>.</summary>
public sealed record ModManifest
{
    /// <summary>Имя файла описания в корне папки мода.</summary>
    public const string FileName = "mod.json";

    /// <summary>Версия контракта API, которую поддерживает эта сборка NetZapret.</summary>
    public const int CurrentApiVersion = 1;

    private static readonly Regex ValidId = new(@"^[a-z0-9][a-z0-9-]{1,47}$", RegexOptions.Compiled);

    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; init; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; init; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("apiVersion")]
    public int ApiVersion { get; init; } = CurrentApiVersion;

    /// <summary>
    /// Относительный путь к входной сборке мода (<c>.dll</c>) внутри его папки.
    /// Может быть пустым для чисто контентных модов (темы, пресеты, маршруты, списки, подделки, Lua).
    /// </summary>
    [JsonPropertyName("entry")]
    public string Entry { get; init; } = string.Empty;

    /// <summary>
    /// Нужно ли загружать сборку мода также внутри фонового супервизора (<c>--supervisor</c>)
    /// для реализации <c>ISupervisorMod</c> (хуки <c>winws2</c> и фоновые службы при закрытом окне).
    /// </summary>
    [JsonPropertyName("runInSupervisor")]
    public bool RunInSupervisor { get; init; }

    /// <summary>Необязательная ссылка на страницу или исходный код мода (только HTTPS).</summary>
    [JsonPropertyName("homepage")]
    public string? Homepage { get; init; }

    /// <summary>Проверяет идентификатор мода: только строчная латиница, цифры и дефис.</summary>
    public static bool IsValidId([NotNullWhen(true)] string? id) =>
        !string.IsNullOrWhiteSpace(id) && ValidId.IsMatch(id);

    /// <summary>
    /// Проверяет относительный путь к входной сборке: без выхода из папки мода
    /// и только файл <c>.dll</c>.
    /// </summary>
    public static bool IsSafeEntry([NotNullWhen(true)] string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
            return false;

        var trimmed = entry.Trim();

        if (Path.IsPathRooted(trimmed)
            || trimmed.StartsWith('\\')
            || trimmed.StartsWith('/')
            || !trimmed.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts.All(p => p != "." && p != ".." && p.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
    }

    /// <summary>Проверяет ссылку домашней страницы: допускается только HTTPS.</summary>
    public static string? SafeHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri
            : null;
    }

    /// <summary>Проверяет поля манифеста и возвращает описание первой ошибки либо <c>null</c>.</summary>
    public string? Validate()
    {
        if (!IsValidId(Id))
            return "Некорректный id: нужны строчные латинские буквы, цифры и дефис (2–48 знаков).";

        if (string.IsNullOrWhiteSpace(Name) || Name.Trim().Length > 80)
            return "Отсутствует или слишком длинное название мода.";

        if (string.IsNullOrWhiteSpace(Version) || Version.Trim().Length > 32)
            return "Не указана версия мода.";

        if (string.IsNullOrWhiteSpace(Author) || Author.Trim().Length > 80)
            return "Не указан автор мода.";

        if (ApiVersion <= 0)
            return "Некорректная версия API (apiVersion).";

        if (!string.IsNullOrWhiteSpace(Entry) && !IsSafeEntry(Entry))
            return "Некорректный путь к входной сборке (entry): нужен относительный путь к .dll внутри папки мода.";

        return null;
    }

    /// <summary>Читает и проверяет <c>mod.json</c> из текста.</summary>
    public static ModManifest Parse(string json, out string? error)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<ModManifest>(json, JsonOptions);

            if (manifest is null)
            {
                error = "Пустой файл mod.json.";
                return new ModManifest();
            }

            error = manifest.Validate();
            return manifest with
            {
                Id = manifest.Id.Trim(),
                Name = manifest.Name.Trim(),
                Version = manifest.Version.Trim(),
                Author = manifest.Author.Trim(),
                Description = manifest.Description?.Trim(),
                Entry = manifest.Entry.Trim(),
                Homepage = SafeHttpsUrl(manifest.Homepage),
            };
        }
        catch (Exception ex)
        {
            error = "Ошибка разбора mod.json: " + ex.Message;
            return new ModManifest();
        }
    }

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}

/// <summary>Найденная в папке <c>mods\</c> установка мода (рабочая или с ошибкой).</summary>
public sealed record InstalledMod
{
    public required string FolderName { get; init; }

    public required string Directory { get; init; }

    public ModManifest? Manifest { get; init; }

    /// <summary>Полный путь к входной сборке <c>.dll</c>, если манифест разобрался и файл найден.</summary>
    public string? EntryPath { get; init; }

    /// <summary>SHA-256 входной сборки <c>.dll</c> в нижнем регистре, если файл существует.</summary>
    public string? EntrySha256 { get; init; }

    /// <summary>Причина, почему мод нельзя загрузить (битый mod.json, нет dll, несовместимый API).</summary>
    public string? Problem { get; init; }

    /// <summary>Состав контента в папке мода (темы, пресеты, маршруты, списки, подделки, Lua).</summary>
    public ModContentSummary Content { get; init; } = ModContentSummary.Empty;

    public string Id => Manifest?.Id ?? FolderName;

    public string DisplayName => Manifest?.Name ?? FolderName;

    /// <summary><c>true</c>, если мод содержит исполняемую сборку <c>.dll</c>.</summary>
    public bool HasCode => !string.IsNullOrWhiteSpace(Manifest?.Entry);

    /// <summary><c>true</c>, если мод чисто контентный (без <c>.dll</c>).</summary>
    public bool IsContentOnly => Manifest is not null && !HasCode && Content.HasAny;

    public bool IsCompatibleApi => Manifest is not null && Manifest.ApiVersion == ModManifest.CurrentApiVersion;

    public string DataDirectory => Path.Combine(Directory, "data");
}

/// <summary>Поиск установленных модов в папке <c>mods\</c>.</summary>
public static class ModDiscovery
{
    /// <summary>Папка модов по умолчанию относительно корня установки.</summary>
    public static string DefaultDirectory => "mods";

    /// <summary>Сканирует подпапки <c>mods\</c> и возвращает найденные моды (включая повреждённые).</summary>
    public static IReadOnlyList<InstalledMod> Scan(string? directory = null)
    {
        var root = Path.GetFullPath(directory ?? DefaultDirectory);

        if (!Directory.Exists(root))
            return [];

        var result = new List<InstalledMod>();

        foreach (var sub in Directory.EnumerateDirectories(root).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            var folder = Path.GetFileName(sub);

            // Служебные и скрытые папки пропускаем.
            if (string.IsNullOrEmpty(folder) || folder.StartsWith('.'))
                continue;

            result.Add(InspectFolder(sub, folder));
        }

        return result;
    }

    /// <summary>Читает описание и проверяет целостность одного каталога мода.</summary>
    public static InstalledMod InspectFolder(string folderPath, string? folderName = null)
    {
        var full = Path.GetFullPath(folderPath);
        var name = folderName ?? Path.GetFileName(full);
        var manifestPath = Path.Combine(full, ModManifest.FileName);

        if (!File.Exists(manifestPath))
        {
            return new InstalledMod
            {
                FolderName = name,
                Directory = full,
                Problem = "В папке мода нет файла mod.json.",
            };
        }

        string text;
        try
        {
            text = File.ReadAllText(manifestPath);
        }
        catch (Exception ex)
        {
            return new InstalledMod
            {
                FolderName = name,
                Directory = full,
                Problem = "Не удалось прочитать mod.json: " + ex.Message,
            };
        }

        var manifest = ModManifest.Parse(text, out var parseError);

        if (parseError is not null)
        {
            return new InstalledMod
            {
                FolderName = name,
                Directory = full,
                Problem = parseError,
            };
        }

        if (!string.Equals(manifest.Id, name, StringComparison.OrdinalIgnoreCase))
        {
            return new InstalledMod
            {
                FolderName = name,
                Directory = full,
                Manifest = manifest,
                Problem = $"Имя папки «{name}» не совпадает с id «{manifest.Id}» в mod.json.",
            };
        }

        var content = ModContent.Inspect(full);

        // Чисто контентный мод без .dll допустим, если в нём есть хотя бы один файл контента.
        if (string.IsNullOrWhiteSpace(manifest.Entry))
        {
            string? contentProblem = !content.HasAny
                ? "В моде не указана сборка entry и нет контента (themes, presets, lists, blobs, lua или rules.yaml)."
                : manifest.ApiVersion != ModManifest.CurrentApiVersion
                    ? $"Мод собран под API версии {manifest.ApiVersion}, а NetZapret поддерживает версию {ModManifest.CurrentApiVersion}."
                    : null;

            return new InstalledMod
            {
                FolderName = name,
                Directory = full,
                Manifest = manifest,
                Content = content,
                Problem = contentProblem,
            };
        }

        var entryPath = Path.GetFullPath(Path.Combine(full, manifest.Entry));
        var rootWithSep = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        if (!entryPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            return new InstalledMod
            {
                FolderName = name,
                Directory = full,
                Manifest = manifest,
                Content = content,
                Problem = "Путь к сборке entry выходит за пределы папки мода.",
            };
        }

        if (!File.Exists(entryPath))
        {
            return new InstalledMod
            {
                FolderName = name,
                Directory = full,
                Manifest = manifest,
                Content = content,
                EntryPath = entryPath,
                Problem = $"Не найден файл сборки: {manifest.Entry}.",
            };
        }

        string? hash;
        try
        {
            hash = ModInstaller.Sha256File(entryPath);
        }
        catch (Exception ex)
        {
            return new InstalledMod
            {
                FolderName = name,
                Directory = full,
                Manifest = manifest,
                Content = content,
                EntryPath = entryPath,
                Problem = "Не удалось прочитать сборку мода: " + ex.Message,
            };
        }

        string? problem = manifest.ApiVersion != ModManifest.CurrentApiVersion
            ? $"Мод собран под API версии {manifest.ApiVersion}, а NetZapret поддерживает версию {ModManifest.CurrentApiVersion}."
            : null;

        return new InstalledMod
        {
            FolderName = name,
            Directory = full,
            Manifest = manifest,
            Content = content,
            EntryPath = entryPath,
            EntrySha256 = hash,
            Problem = problem,
        };
    }
}

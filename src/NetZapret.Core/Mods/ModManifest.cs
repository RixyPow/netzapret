using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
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

        if (Description is not null && Description.Trim().Length > 2000)
            return "Слишком длинное описание мода (до 2000 знаков).";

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

    /// <summary>
    /// Единый SHA-256 всех файлов мода кроме пользовательской папки <c>data\</c>
    /// (включая <c>mod.json</c>, все <c>.dll</c>, <c>lua\</c>, <c>presets\</c>, <c>rules.yaml</c> и темы).
    /// Защищает от подмены зависимостей, метаданных и контента после подтверждения.
    /// </summary>
    public string? IntegritySha256 { get; init; }

    /// <summary>Причина, почему мод нельзя загрузить (битый mod.json, нет dll, несовместимый API).</summary>
    public string? Problem { get; init; }

    /// <summary>Состав контента в папке мода (темы, пресеты, маршруты, списки, подделки, Lua).</summary>
    public ModContentSummary Content { get; init; } = ModContentSummary.Empty;

    public string Id => Manifest?.Id ?? FolderName;

    public string DisplayName => Manifest?.Name ?? FolderName;

    /// <summary><c>true</c>, если мод содержит исполняемую сборку <c>.dll</c>.</summary>
    public bool HasCode => !string.IsNullOrWhiteSpace(Manifest?.Entry);

    /// <summary>
    /// <c>true</c>, если мод содержит исполняемый код или меняет работу сети
    /// (<c>.dll</c>, скрипты <c>lua\</c>, пресеты <c>winws2</c> или маршруты <c>rules.yaml</c>)
    /// и потому требует явного подтверждения пользователя и контроля целостности.
    /// </summary>
    public bool RequiresTrustConfirmation =>
        HasCode || Content.LuaCount > 0 || Content.PresetsCount > 0 || Content.HasRules;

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

    /// <summary>Предел числа файлов в папке одного мода при проверке целостности.</summary>
    public const int MaxModFiles = 4096;

    private static readonly string[] DangerousWinwsFlags =
    [
        "--debug",
        "--pidfile",
        "--daemon",
        "--uid",
        "--gid",
        "--user",
        "--writeable",
        "--chroot",
    ];

    /// <summary>Проверяет, является ли файл или папка символической ссылкой / NTFS junction.</summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                return false;

            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// Проверяет файл пресета на ключи <c>winws2</c>, позволяющие писать произвольные файлы
    /// или менять учётную запись/демонизацию от имени администратора.
    /// </summary>
    public static string? FindDangerousWinwsFlag(string presetPath)
    {
        if (!File.Exists(presetPath) || IsReparsePoint(presetPath))
            return null;

        try
        {
            foreach (var rawLine in File.ReadLines(presetPath))
            {
                var line = rawLine.Trim();

                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                foreach (var token in line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var key = token.Split('=', 2)[0];

                    foreach (var forbidden in DangerousWinwsFlags)
                    {
                        if (string.Equals(key, forbidden, StringComparison.OrdinalIgnoreCase))
                            return forbidden;
                    }
                }
            }
        }
        catch (Exception)
        {
            // Ошибку чтения обработает разбор пресета.
        }

        return null;
    }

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

        if (IsReparsePoint(full))
        {
            return new InstalledMod
            {
                FolderName = name,
                Directory = full,
                Problem = "Папка мода является символической ссылкой — загрузка запрещена.",
            };
        }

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

        if (IsReparsePoint(manifestPath))
        {
            return new InstalledMod
            {
                FolderName = name,
                Directory = full,
                Problem = "Файл mod.json является символической ссылкой — загрузка запрещена.",
            };
        }

        string text;
        try
        {
            var manifestInfo = new FileInfo(manifestPath);

            if (manifestInfo.Length > ModInstaller.MaxManifestBytes)
            {
                return new InstalledMod
                {
                    FolderName = name,
                    Directory = full,
                    Problem = "Файл mod.json превышает допустимый размер (64 КБ).",
                };
            }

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

        // Проверяем дерево файлов на символические ссылки и считаем единый хэш целостности
        // всех файлов мода (кроме пользовательской папки data\).
        string? integritySha;
        try
        {
            integritySha = ComputePackageIntegritySha256(full, out bool hasReparsePoint, out bool tooManyFiles);

            if (hasReparsePoint)
            {
                return new InstalledMod
                {
                    FolderName = name,
                    Directory = full,
                    Manifest = manifest,
                    Problem = "В папке мода обнаружена символическая ссылка — загрузка запрещена.",
                };
            }

            if (tooManyFiles)
            {
                return new InstalledMod
                {
                    FolderName = name,
                    Directory = full,
                    Manifest = manifest,
                    Problem = $"В папке мода слишком много файлов (больше {MaxModFiles}).",
                };
            }
        }
        catch (Exception ex)
        {
            return new InstalledMod
            {
                FolderName = name,
                Directory = full,
                Manifest = manifest,
                Problem = "Не удалось проверить целостность файлов мода: " + ex.Message,
            };
        }

        var content = ModContent.Inspect(full);

        // Проверяем пресеты мода на опасные ключи winws2 (--debug, --pidfile и т. п.).
        var presetsDir = Path.Combine(full, "presets");
        if (Directory.Exists(presetsDir))
        {
            foreach (var presetFile in Directory.EnumerateFiles(presetsDir, "*.txt").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (FindDangerousWinwsFlag(presetFile) is { } forbidden)
                {
                    return new InstalledMod
                    {
                        FolderName = name,
                        Directory = full,
                        Manifest = manifest,
                        Content = content,
                        IntegritySha256 = integritySha,
                        Problem = $"Пресет мода «{Path.GetFileName(presetFile)}» содержит запрещённый ключ {forbidden}.",
                    };
                }
            }
        }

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
                IntegritySha256 = integritySha,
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
                IntegritySha256 = integritySha,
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
                IntegritySha256 = integritySha,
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
                IntegritySha256 = integritySha,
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
            IntegritySha256 = integritySha,
            Problem = problem,
        };
    }

    /// <summary>
    /// Считает детерминированный SHA-256 всех файлов в папке мода, кроме личной папки <c>data\</c>,
    /// одновременно отлавливая любые символические ссылки / NTFS junction.
    /// </summary>
    private static string? ComputePackageIntegritySha256(
        string modDirectory,
        out bool hasReparsePoint,
        out bool tooManyFiles)
    {
        hasReparsePoint = false;
        tooManyFiles = false;

        var dataDir = Path.Combine(modDirectory, "data");
        if (Directory.Exists(dataDir) && IsReparsePoint(dataDir))
        {
            hasReparsePoint = true;
            return null;
        }

        var files = new List<(string RelPath, string FullPath)>();
        var stack = new Stack<string>();
        stack.Push(modDirectory);

        while (stack.Count > 0)
        {
            var current = stack.Pop();

            foreach (var dir in Directory.EnumerateDirectories(current))
            {
                if (IsReparsePoint(dir))
                {
                    hasReparsePoint = true;
                    return null;
                }

                // Пользовательские настройки мода в корневой data\ не входят в хэш целостности.
                if (string.Equals(current, modDirectory, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Path.GetFileName(dir), "data", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                stack.Push(dir);
            }

            foreach (var file in Directory.EnumerateFiles(current))
            {
                if (IsReparsePoint(file))
                {
                    hasReparsePoint = true;
                    return null;
                }

                if (files.Count >= MaxModFiles)
                {
                    tooManyFiles = true;
                    return null;
                }

                var rel = Path.GetRelativePath(modDirectory, file).Replace('\\', '/').ToLowerInvariant();
                files.Add((rel, file));
            }
        }

        files.Sort((a, b) => StringComparer.Ordinal.Compare(a.RelPath, b.RelPath));

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        var lenBytes = new byte[8];
        byte[] zero = [0];
        byte[] newline = [(byte)'\n'];

        foreach (var (rel, fullPath) in files)
        {
            var pathBytes = Encoding.UTF8.GetBytes(rel);
            hasher.AppendData(pathBytes);
            hasher.AppendData(zero);

            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            BitConverter.TryWriteBytes(lenBytes, stream.Length);
            hasher.AppendData(lenBytes);
            hasher.AppendData(zero);

            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                hasher.AppendData(buffer, 0, read);

            hasher.AppendData(newline);
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }
}

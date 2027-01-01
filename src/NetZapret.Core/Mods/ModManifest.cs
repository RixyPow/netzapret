using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using NetZapret.Core.Updates;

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

    /// <summary>Минимальная поддерживаемая версия контракта API (обратная совместимость).</summary>
    public const int MinSupportedApiVersion = 1;

    /// <summary>Максимальная версия контракта API, которую поддерживает эта сборка NetZapret.</summary>
    public const int CurrentApiVersion = 2;

    /// <summary>Проверяет, поддерживается ли указанная версия контракта API этой сборкой NetZapret.</summary>
    public static bool IsApiSupported(int apiVersion) =>
        apiVersion is >= MinSupportedApiVersion and <= CurrentApiVersion;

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
    public int ApiVersion { get; init; } = MinSupportedApiVersion;

    /// <summary>
    /// Необязательная минимальная требуемая версия NetZapret (например, <c>"1.14.0"</c>).
    /// Если текущая сборка NetZapret старше, мод помечается несовместимым и не устанавливается/не загружается.
    /// </summary>
    [JsonPropertyName("minAppVersion")]
    public string? MinAppVersion { get; init; }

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

    /// <summary>
    /// Необязательная иконка мода: относительный путь к картинке (<c>.png</c>/<c>.jpg</c>/<c>.ico</c>)
    /// внутри папки мода либо одиночный символ системного шрифта значков Windows.
    /// </summary>
    [JsonPropertyName("icon")]
    public string? Icon { get; init; }

    /// <summary>Проверяет идентификатор мода: только строчная латиница, цифры и дефис.</summary>
    public static bool IsValidId([NotNullWhen(true)] string? id) =>
        !string.IsNullOrWhiteSpace(id) && ValidId.IsMatch(id);

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Проверяет относительный путь к входной сборке: без выхода из папки мода,
    /// без Win32-устройств/хвостовых точек и только файл <c>.dll</c>.
    /// </summary>
    public static bool IsSafeEntry([NotNullWhen(true)] string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
            return false;

        var trimmed = entry.Trim();

        if (Path.IsPathRooted(trimmed)
            || trimmed.StartsWith('\\')
            || trimmed.StartsWith('/')
            || trimmed.Contains(':')
            || !trimmed.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = trimmed.Split(['\\', '/']);
        if (parts.Length == 0)
            return false;

        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or "..")
                return false;

            if (part[^1] is ' ' or '.' || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;

            foreach (var ch in part)
            {
                if (ch < 0x20)
                    return false;
            }

            var stem = part.Split('.')[0].TrimEnd(' ');
            if (ReservedDeviceNames.Contains(stem))
                return false;
        }

        return true;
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

    /// <summary>Проверяет поле <c>minAppVersion</c>: пустое значение допустимо, иначе нужна корректная версия.</summary>
    public static bool IsValidMinAppVersion(string? minAppVersion)
    {
        if (string.IsNullOrWhiteSpace(minAppVersion))
            return true;

        var trimmed = minAppVersion.Trim();
        return trimmed.Length <= 32 && UpdateCheck.IsValidVersion(trimmed);
    }

    /// <summary>Приводит <c>minAppVersion</c> к аккуратному виду без ведущей буквы <c>v</c> (например, <c>"1.14.0"</c>).</summary>
    public static string? FormatMinAppVersion(string? minAppVersion)
    {
        if (string.IsNullOrWhiteSpace(minAppVersion))
            return null;

        var cleaned = minAppVersion.Trim().TrimStart('v', 'V').Trim();
        return cleaned.Length > 0 ? cleaned : null;
    }

    /// <summary>
    /// Проверяет, удовлетворяет ли текущая версия NetZapret требованию <paramref name="minAppVersion"/>.
    /// </summary>
    public static bool IsAppVersionCompatible(string? minAppVersion, string? currentAppVersion = null)
    {
        if (string.IsNullOrWhiteSpace(minAppVersion))
            return true;

        var required = minAppVersion.Trim();
        if (!UpdateCheck.IsValidVersion(required))
            return false;

        var running = string.IsNullOrWhiteSpace(currentAppVersion) ? UpdateCheck.Current : currentAppVersion.Trim();
        return !UpdateCheck.IsNewer(required, running);
    }

    /// <summary>
    /// Возвращает текст проблемы совместимости по <paramref name="apiVersion"/> и
    /// <paramref name="minAppVersion"/> либо <c>null</c>, если мод совместим с текущей версией NetZapret.
    /// </summary>
    public static string? CompatibilityProblem(
        int apiVersion,
        string? minAppVersion,
        string? currentAppVersion = null)
    {
        if (!IsAppVersionCompatible(minAppVersion, currentAppVersion))
        {
            var required = FormatMinAppVersion(minAppVersion) ?? minAppVersion!.Trim();
            var running = string.IsNullOrWhiteSpace(currentAppVersion) ? UpdateCheck.Current : currentAppVersion.Trim();
            return $"Требуется NetZapret {required} или новее (сейчас {running}).";
        }

        if (!IsApiSupported(apiVersion))
        {
            return MinSupportedApiVersion == CurrentApiVersion
                ? $"Мод собран под API версии {apiVersion}, а NetZapret поддерживает версию {CurrentApiVersion}."
                : $"Мод собран под API версии {apiVersion}, а NetZapret поддерживает версии {MinSupportedApiVersion}–{CurrentApiVersion}.";
        }

        return null;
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

        if (!IsValidMinAppVersion(MinAppVersion))
            return "Некорректная требуемая версия NetZapret (minAppVersion).";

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
                Id = (manifest.Id ?? string.Empty).Trim(),
                Name = (manifest.Name ?? string.Empty).Trim(),
                Version = (manifest.Version ?? string.Empty).Trim(),
                Author = (manifest.Author ?? string.Empty).Trim(),
                Description = manifest.Description?.Trim(),
                MinAppVersion = FormatMinAppVersion(manifest.MinAppVersion),
                Entry = (manifest.Entry ?? string.Empty).Trim(),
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

    public bool IsCompatibleApi => Manifest is not null && ModManifest.IsApiSupported(Manifest.ApiVersion);

    public bool IsCompatibleAppVersion => Manifest is not null && ModManifest.IsAppVersionCompatible(Manifest.MinAppVersion);

    public bool IsCompatible => IsCompatibleApi && IsCompatibleAppVersion;

    public string DataDirectory => Path.Combine(Directory, "data");
}

/// <summary>Поиск установленных модов в папке <c>mods\</c>.</summary>
public static partial class ModDiscovery
{
    /// <summary>Папка модов по умолчанию относительно корня установки.</summary>
    public static string DefaultDirectory => AppPaths.ModsPath();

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
        "--writable",
        "--writeable",
        "--chroot",
        "--chdir",
        "--wf-save",
        "--hostlist-auto",
        "--hostlist-auto-debug",
        "--interpreter",
        "--lua-mods",
    ];

    /// <summary>Проверяет, является ли файл или папка символической ссылкой / NTFS junction.</summary>
    public static bool IsReparsePoint(string path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    [GeneratedRegex(@"\s+(?=--[A-Za-z])")]
    private static partial Regex PresetArgSplitter();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceSplitter();

    private static readonly HashSet<string> AllowedModWinwsFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--blob",
        "--ctrack-disable",
        "--ctrack-timeouts",
        "--filter-icmp",
        "--filter-l3",
        "--filter-l7",
        "--filter-proto",
        "--filter-ssid",
        "--filter-tcp",
        "--filter-udp",
        "--hostlist",
        "--hostlist-domains",
        "--hostlist-exclude",
        "--hostlist-exclude-domains",
        "--in-range",
        "--ip-id",
        "--ipcache-hostname",
        "--ipcache-lifetime",
        "--ipset",
        "--ipset-exclude",
        "--ipset-exclude-ip",
        "--ipset-ip",
        "--lua-desync",
        "--lua-init",
        "--name",
        "--new",
        "--orig-mod-cutoff",
        "--orig-mod-start",
        "--orig-ttl",
        "--out-range",
        "--payload",
        "--skip",
        "--wf-l3",
        "--wf-raw-filter",
        "--wf-raw-part",
        "--wf-tcp-empty",
        "--wf-tcp-in",
        "--wf-tcp-out",
        "--wf-udp-in",
        "--wf-udp-out",
        "--windivert-filter-l3",
    };

    /// <summary>
    /// Проверяет файл пресета на ключи <c>winws2</c>, позволяющие писать произвольные файлы,
    /// выполнять встроенный Lua-код, подключать внешние файлы аргументов или менять учётную запись.
    /// </summary>
    public static string? FindDangerousWinwsFlag(string presetPath)
    {
        if (!File.Exists(presetPath))
            return null;

        // Символическая ссылка на файл пресета — отказ по умолчанию (fail-closed).
        if (IsReparsePoint(presetPath))
            return "<reparse-point>";

        try
        {
            foreach (var rawLine in File.ReadLines(presetPath))
            {
                var line = rawLine.Trim();

                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                foreach (var rawArg in PresetArgSplitter().Split(line))
                {
                    var arg = rawArg.Trim();
                    if (arg.Length == 0)
                        continue;

                    // Названия секций (--name=...) и встроенный фильтр WinDivert (--wf-raw-filter=...)
                    // могут содержать пробелы; все остальные аргументы дополнительно режем по \s+ (включая \u000B/\u00A0).
                    bool allowSpaces = arg.StartsWith("--name=", StringComparison.OrdinalIgnoreCase)
                        || (arg.StartsWith("--wf-raw-filter=", StringComparison.OrdinalIgnoreCase)
                            && !arg["--wf-raw-filter=".Length..].TrimStart().StartsWith('@'));
                    var tokens = allowSpaces
                        ? [arg]
                        : WhitespaceSplitter().Split(arg);

                    foreach (var token in tokens)
                    {
                        if (token.Length == 0)
                            continue;

                        if (token.Any(char.IsControl))
                            return "<control-char>";

                        if (token.StartsWith('@') || token.StartsWith('$'))
                            return token[..1] + "<file>";

                        var parts = token.Split('=', 2);
                        var key = parts[0];

                        foreach (var forbidden in DangerousWinwsFlags)
                        {
                            if (string.Equals(key, forbidden, StringComparison.OrdinalIgnoreCase))
                                return forbidden;
                        }

                        // Строгий белый список полных имён ключей перекрывает сокращения getopt_long
                        // (--interp, --wf-s, --writ, --lua-d), короткие ключи (-d) и голые аргументы без --.
                        if (!AllowedModWinwsFlags.Contains(key))
                            return key;

                        // Встроенный Lua-код (--lua-init=<code> без @файла) и пути вне lua/ запрещены.
                        if (string.Equals(key, "--lua-init", StringComparison.OrdinalIgnoreCase))
                        {
                            if (parts.Length < 2 || !IsSafeModFileRef(parts[1], requireAt: true, allowedPrefix: "lua/"))
                                return "--lua-init";
                        }

                        // --blob=имя:@файл читает произвольный файл с диска и может отправить его в сеть
                        // в виде фейкового пакета — допускаем только hex/значение или @bin/<относительный путь>.
                        if (string.Equals(key, "--blob", StringComparison.OrdinalIgnoreCase))
                        {
                            if (parts.Length < 2 || !IsSafeModBlobSpec(parts[1]))
                                return "--blob";
                        }

                        // Списки хостов/адресов — только относительные пути внутри lists/ без обхода.
                        if (string.Equals(key, "--hostlist", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(key, "--hostlist-exclude", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(key, "--ipset", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(key, "--ipset-exclude", StringComparison.OrdinalIgnoreCase))
                        {
                            if (parts.Length < 2 || !IsSafeModFileRef(parts[1], requireAt: false, allowedPrefix: "lists/"))
                                return key;
                        }

                        // Файлы частей фильтра WinDivert — только внутри windivert.filter/.
                        if (string.Equals(key, "--wf-raw-part", StringComparison.OrdinalIgnoreCase))
                        {
                            if (parts.Length < 2 || !IsSafeModFileRef(parts[1], requireAt: true, allowedPrefix: "windivert.filter/"))
                                return "--wf-raw-part";
                        }

                        if (string.Equals(key, "--wf-raw-filter", StringComparison.OrdinalIgnoreCase))
                        {
                            if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[1]))
                                return "--wf-raw-filter";

                            var val = parts[1].Trim();
                            if (val.Contains('@') && !IsSafeModFileRef(val, requireAt: true, allowedPrefix: "windivert.filter/"))
                                return "--wf-raw-filter";
                        }

                        // Встроенный оркестратор winws2 (с v1.0.9-native-1+) открывает произвольные
                        // файлы db=/events= и выставляет low integrity label на их папку до win_sandbox().
                        // Голый --lua-desync без «=» тоже запрещён (иначе аргумент уедет следующим токеном).
                        if (string.Equals(key, "--lua-desync", StringComparison.OrdinalIgnoreCase))
                        {
                            if (parts.Length < 2)
                                return "--lua-desync";

                            var fn = parts[1].Trim().Trim('"');
                            if (fn.Length == 0
                                || string.Equals(fn, "orchestra", StringComparison.OrdinalIgnoreCase)
                                || fn.StartsWith("orchestra:", StringComparison.OrdinalIgnoreCase))
                            {
                                return "--lua-desync=orchestra";
                            }
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // Ошибка чтения пресета — отказ по умолчанию (fail-closed).
            return "<read-error>";
        }

        return null;
    }

    private static bool IsSafeModBlobSpec(string rawValue)
    {
        int colon = rawValue.IndexOf(':');
        if (colon <= 0 || colon == rawValue.Length - 1)
            return false;

        var blobName = rawValue[..colon];
        if (!blobName.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
            return false;

        var spec = rawValue[(colon + 1)..];
        int at = spec.IndexOf('@');
        if (at < 0)
        {
            // Встроенное шестнадцатеричное значение (0x...) без чтения файла с диска.
            return !spec.Contains("..", StringComparison.Ordinal) && spec.IndexOfAny(['\\', '/', '"', '\'']) < 0;
        }

        // До «@» может стоять только опциональное смещение +offset (например, +4@bin/file.bin).
        var prefix = spec[..at];
        if (prefix.Length > 0)
        {
            if (prefix[0] != '+' || prefix.Length < 2 || !prefix[1..].All(char.IsAsciiHexDigit))
                return false;
        }

        return IsSafeModFileRef(spec[at..], requireAt: true, allowedPrefix: "bin/");
    }

    private static bool IsSafeModFileRef(string rawValue, bool requireAt, string allowedPrefix)
    {
        if (string.IsNullOrEmpty(rawValue))
            return false;

        string path;
        if (requireAt)
        {
            if (rawValue[0] != '@')
                return false;
            path = rawValue[1..];
        }
        else
        {
            if (rawValue[0] == '@')
                return false;
            path = rawValue;
        }

        if (path.Length == 0 || path.IndexOfAny(['\\', ':', '"', '\'']) >= 0)
            return false;

        if (!path.StartsWith(allowedPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        foreach (var seg in path.Split('/'))
        {
            if (seg.Length == 0 || seg is "." or ".." || seg[^1] is ' ' or '.' || seg.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
                return false;
        }

        return true;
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

        var content = ModContent.Inspect(full);

        // Проверяем путь к входной сборке заранее, чтобы посчитать и хэш пакета,
        // и SHA-256 входной сборки за один проход без двойного чтения DLL.
        string? entryPath = null;
        string? entryRel = null;

        if (!string.IsNullOrWhiteSpace(manifest.Entry))
        {
            entryPath = Path.GetFullPath(Path.Combine(full, manifest.Entry));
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

            entryRel = Path.GetRelativePath(full, entryPath).Replace('\\', '/').ToLowerInvariant();
        }

        // Проверяем дерево файлов на символические ссылки и считаем единый хэш целостности
        // всех файлов мода (кроме пользовательской папки data\).
        string? integritySha;
        string? entrySha;
        try
        {
            integritySha = ComputePackageIntegritySha256(
                full,
                entryRel,
                out entrySha,
                out bool hasReparsePoint,
                out bool tooManyFiles);

            if (hasReparsePoint)
            {
                return new InstalledMod
                {
                    FolderName = name,
                    Directory = full,
                    Manifest = manifest,
                    Content = content,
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
                    Content = content,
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
                Content = content,
                Problem = "Не удалось проверить целостность файлов мода: " + ex.Message,
            };
        }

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
        if (entryPath is null)
        {
            string? contentProblem = !content.HasAny
                ? "В моде не указана сборка entry и нет контента (themes, presets, lists, blobs, lua или rules.yaml)."
                : ModManifest.CompatibilityProblem(manifest.ApiVersion, manifest.MinAppVersion);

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

        if (!File.Exists(entryPath) || entrySha is null)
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

        string? problem = ModManifest.CompatibilityProblem(manifest.ApiVersion, manifest.MinAppVersion);

        return new InstalledMod
        {
            FolderName = name,
            Directory = full,
            Manifest = manifest,
            Content = content,
            EntryPath = entryPath,
            EntrySha256 = entrySha,
            IntegritySha256 = integritySha,
            Problem = problem,
        };
    }

    private sealed record FileStamp(string RelPath, long Length, long LastWriteTicksUtc);

    private sealed record CachedIntegrity(
        FileStamp[] Stamps,
        string? EntryRel,
        string IntegritySha,
        string? EntrySha);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedIntegrity> IntegrityCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Считает детерминированный SHA-256 всех файлов в папке мода, кроме личной папки <c>data\</c>,
    /// одновременно отлавливая любые символические ссылки / NTFS junction и вычисляя SHA-256 входной сборки.
    /// </summary>
    private static string? ComputePackageIntegritySha256(
        string modDirectory,
        string? entryRel,
        out string? entrySha,
        out bool hasReparsePoint,
        out bool tooManyFiles)
    {
        entrySha = null;
        hasReparsePoint = false;
        tooManyFiles = false;

        var dataDir = Path.Combine(modDirectory, "data");
        if (Directory.Exists(dataDir) && IsReparsePoint(dataDir))
        {
            hasReparsePoint = true;
            return null;
        }

        var files = new List<(string RelPath, string FullPath, long Length, long LastWriteTicksUtc)>();
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(modDirectory));
        bool allSettled = true;
        long settleThresholdTicks = DateTime.UtcNow.AddSeconds(-2).Ticks;

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            bool isRoot = string.Equals(current.FullName, modDirectory, StringComparison.OrdinalIgnoreCase);

            // Читаем FileSystemInfo за один проход FindNextFile: атрибуты (ReparsePoint),
            // длина и LastWriteTimeUtc уже приходят из WIN32_FIND_DATA без повторных stat-вызовов.
            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    hasReparsePoint = true;
                    return null;
                }

                if (entry is DirectoryInfo subDir)
                {
                    // Пользовательские настройки мода в корневой data\ не входят в хэш целостности.
                    if (isRoot && string.Equals(subDir.Name, "data", StringComparison.OrdinalIgnoreCase))
                        continue;

                    stack.Push(subDir);
                }
                else if (entry is FileInfo fileInfo)
                {
                    if (files.Count >= MaxModFiles)
                    {
                        tooManyFiles = true;
                        return null;
                    }

                    long ticks = fileInfo.LastWriteTimeUtc.Ticks;

                    // Файлы, изменённые менее 2 с назад, всегда пересчитываем с диска
                    // (защита от перезаписи файла той же длины в пределах кванта NTFS).
                    if (ticks > settleThresholdTicks)
                        allSettled = false;

                    var rel = Path.GetRelativePath(modDirectory, fileInfo.FullName).Replace('\\', '/').ToLowerInvariant();
                    files.Add((rel, fileInfo.FullName, fileInfo.Length, ticks));
                }
            }
        }

        files.Sort((a, b) => StringComparer.Ordinal.Compare(a.RelPath, b.RelPath));

        if (allSettled
            && IntegrityCache.TryGetValue(modDirectory, out var cached)
            && string.Equals(cached.EntryRel, entryRel, StringComparison.Ordinal)
            && cached.Stamps.Length == files.Count)
        {
            bool same = true;

            for (int i = 0; i < files.Count; i++)
            {
                var c = cached.Stamps[i];
                var f = files[i];

                if (c.Length != f.Length || c.LastWriteTicksUtc != f.LastWriteTicksUtc || c.RelPath != f.RelPath)
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                entrySha = cached.EntrySha;
                return cached.IntegritySha;
            }
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        var lenBytes = new byte[8];
        byte[] zero = [0];
        byte[] newline = [(byte)'\n'];

        foreach (var (rel, fullPath, _, _) in files)
        {
            var pathBytes = Encoding.UTF8.GetBytes(rel);
            hasher.AppendData(pathBytes);
            hasher.AppendData(zero);

            bool isEntry = entryRel is not null && string.Equals(rel, entryRel, StringComparison.Ordinal);
            using var entryHasher = isEntry ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;

            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            BitConverter.TryWriteBytes(lenBytes, stream.Length);
            hasher.AppendData(lenBytes);
            hasher.AppendData(zero);

            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                entryHasher?.AppendData(buffer, 0, read);
            }

            if (entryHasher is not null)
                entrySha = Convert.ToHexString(entryHasher.GetHashAndReset()).ToLowerInvariant();

            hasher.AppendData(newline);
        }

        var resultSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();

        if (allSettled)
        {
            if (IntegrityCache.Count > 128)
                IntegrityCache.Clear();

            var stamps = new FileStamp[files.Count];
            for (int i = 0; i < files.Count; i++)
                stamps[i] = new FileStamp(files[i].RelPath, files[i].Length, files[i].LastWriteTicksUtc);

            IntegrityCache[modDirectory] = new CachedIntegrity(stamps, entryRel, resultSha, entrySha);
        }

        return resultSha;
    }
}

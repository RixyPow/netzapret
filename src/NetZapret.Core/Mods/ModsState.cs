using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetZapret.Core.Mods;

/// <summary>Запись о происхождении мода, поставленного из официального каталога.</summary>
public sealed record ModOriginRecord
{
    [JsonPropertyName("trust")]
    public ModTrust Trust { get; init; } = ModTrust.Unverified;

    /// <summary>SHA-256 входной сборки <c>.dll</c> в момент установки из каталога.</summary>
    [JsonPropertyName("entrySha256")]
    public string EntrySha256 { get; init; } = string.Empty;
}

/// <summary>Отложенная установка или обновление мода, применяемая до загрузки сборок.</summary>
public sealed record PendingModInstall
{
    [JsonPropertyName("stagedDirectory")]
    public string StagedDirectory { get; init; } = string.Empty;

    [JsonPropertyName("trust")]
    public ModTrust Trust { get; init; } = ModTrust.Unverified;

    [JsonPropertyName("enableAfterInstall")]
    public bool EnableAfterInstall { get; init; }
}

/// <summary>
/// Состояние модов пользователя: какие включены, какие подтверждены по хэшу
/// и какие ждут перезапуска окна для удаления или обновления.
/// </summary>
/// <remarks>
/// Хранится в <c>config\mods.json</c>, в открытый репозиторий и архивы выпуска
/// не попадает, обновлением NetZapret не затирается.
/// </remarks>
public sealed record ModsState
{
    public static string DefaultPath => Path.Combine("config", "mods.json");

    /// <summary>Идентификаторы включённых модов.</summary>
    [JsonPropertyName("enabled")]
    public List<string> Enabled { get; init; } = [];

    /// <summary>
    /// Согласие пользователя на запуск сборки по её SHA-256 (<c>id → sha256 .dll</c>).
    /// При изменении файла на диске хэш перестаёт совпадать и мод не запустится
    /// без повторного подтверждения.
    /// </summary>
    [JsonPropertyName("trustedHashes")]
    public Dictionary<string, string> TrustedHashes { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Метки доверия модов, скачанных из официального каталога (<c>id → происхождение</c>).
    /// Действуют, только пока SHA-256 сборки на диске совпадает с записанным при установке.
    /// </summary>
    [JsonPropertyName("catalogOrigin")]
    public Dictionary<string, ModOriginRecord> CatalogOrigin { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Моды, помеченные к удалению при следующем старте (были загружены в память).</summary>
    [JsonPropertyName("pendingDeletes")]
    public List<string> PendingDeletes { get; init; } = [];

    /// <summary>Обновления загруженных модов, ожидающие перезапуска окна.</summary>
    [JsonPropertyName("pendingInstalls")]
    public Dictionary<string, PendingModInstall> PendingInstalls { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly object IoGate = new();

    /// <summary>Читает состояние с диска; при отсутствии или повреждении возвращает пустое.</summary>
    public static ModsState Load(string? path = null)
    {
        var file = path ?? DefaultPath;

        if (!File.Exists(file))
            return new ModsState();

        lock (IoGate)
        {
            try
            {
                string? text = null;

                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        text = File.ReadAllText(file, Encoding.UTF8);
                        break;
                    }
                    catch (IOException) when (attempt < 4)
                    {
                        Thread.Sleep(30);
                    }
                }

                if (text is null)
                    return new ModsState();

                var raw = JsonSerializer.Deserialize<ModsState>(text, ReadOptions);

                if (raw is null)
                    return new ModsState();

                // Пересоздаём словари с регистронезависимым сравнением id,
                // безопасно обрабатывая null-коллекции и дубликаты ключей по регистру.
                return new ModsState
                {
                    Enabled = (raw.Enabled ?? []).Where(ModManifest.IsValidId).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    TrustedHashes = ToCaseInsensitive(raw.TrustedHashes),
                    CatalogOrigin = ToCaseInsensitive(raw.CatalogOrigin),
                    PendingDeletes = (raw.PendingDeletes ?? []).Where(ModManifest.IsValidId).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    PendingInstalls = ToCaseInsensitive(raw.PendingInstalls),
                };
            }
            catch (Exception)
            {
                return new ModsState();
            }
        }
    }

    private static Dictionary<string, T> ToCaseInsensitive<T>(Dictionary<string, T>? source)
    {
        var map = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);

        if (source is null)
            return map;

        foreach (var (key, value) in source)
        {
            if (!string.IsNullOrEmpty(key) && value is not null)
                map[key] = value;
        }

        return map;
    }

    /// <summary>Сохраняет состояние на диск атомарно через уникальный временный файл.</summary>
    public void Save(string? path = null)
    {
        var file = Path.GetFullPath(path ?? DefaultPath);
        var dir = Path.GetDirectoryName(file);

        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(this, WriteOptions);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        lock (IoGate)
        {
            var temp = $"{file}.{Guid.NewGuid():N}.tmp";

            try
            {
                File.WriteAllText(temp, json, utf8);

                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        File.Move(temp, file, overwrite: true);
                        return;
                    }
                    catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 4)
                    {
                        Thread.Sleep(30);
                    }
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch (Exception)
                {
                }
            }
        }
    }

    public bool IsEnabled(string id) =>
        Enabled.Contains(id, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Проверяет, подтверждена ли именно эта сборка мода по её SHA-256.
    /// </summary>
    public bool IsHashTrusted(string id, string? entrySha256) =>
        !string.IsNullOrEmpty(entrySha256)
        && TrustedHashes.TryGetValue(id, out var expected)
        && string.Equals(expected, entrySha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Уровень доверия к установленному моду. Если файлы мода изменились после
    /// установки из каталога, метка «От автора» / «Одобрен» автоматически снимается.
    /// </summary>
    public ModTrust TrustOf(string id, string? integritySha256)
    {
        if (CatalogOrigin.TryGetValue(id, out var origin)
            && !string.IsNullOrEmpty(integritySha256)
            && !string.IsNullOrEmpty(origin.EntrySha256)
            && string.Equals(origin.EntrySha256, integritySha256, StringComparison.OrdinalIgnoreCase))
        {
            return origin.Trust;
        }

        return ModTrust.Unverified;
    }

    /// <summary>
    /// <c>true</c>, если мод был установлен из каталога, но его файлы на диске
    /// больше не совпадают с контрольной суммой на момент установки.
    /// </summary>
    public bool IsTamperedCatalogMod(string id, string? integritySha256) =>
        CatalogOrigin.ContainsKey(id) && TrustOf(id, integritySha256) == ModTrust.Unverified;

    /// <summary>Возвращает копию состояния с включённым или выключенным модом.</summary>
    public ModsState WithEnabled(string id, bool enabled, string? trustedEntrySha256 = null)
    {
        var nextEnabled = Enabled.Where(x => !string.Equals(x, id, StringComparison.OrdinalIgnoreCase)).ToList();

        if (enabled)
            nextEnabled.Add(id);

        var nextHashes = new Dictionary<string, string>(TrustedHashes, StringComparer.OrdinalIgnoreCase);

        if (enabled && !string.IsNullOrEmpty(trustedEntrySha256))
            nextHashes[id] = trustedEntrySha256.ToLowerInvariant();

        return this with
        {
            Enabled = nextEnabled,
            TrustedHashes = nextHashes,
        };
    }

    /// <summary>Записывает происхождение установленного мода и при необходимости включает его.</summary>
    public ModsState WithInstalled(string id, string? entrySha256, ModTrust trust, bool enable)
    {
        var lower = entrySha256?.ToLowerInvariant() ?? string.Empty;
        var nextOrigin = new Dictionary<string, ModOriginRecord>(CatalogOrigin, StringComparer.OrdinalIgnoreCase);

        if (trust != ModTrust.Unverified)
            nextOrigin[id] = new ModOriginRecord { Trust = trust, EntrySha256 = lower };
        else
            nextOrigin.Remove(id);

        var nextHashes = new Dictionary<string, string>(TrustedHashes, StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(lower) && (trust != ModTrust.Unverified || enable))
            nextHashes[id] = lower;
        else if (trust == ModTrust.Unverified)
            nextHashes.Remove(id);

        var nextEnabled = Enabled.Where(x => !string.Equals(x, id, StringComparison.OrdinalIgnoreCase)).ToList();

        if (enable)
            nextEnabled.Add(id);

        var nextDeletes = PendingDeletes.Where(x => !string.Equals(x, id, StringComparison.OrdinalIgnoreCase)).ToList();

        return this with
        {
            Enabled = nextEnabled,
            TrustedHashes = nextHashes,
            CatalogOrigin = nextOrigin,
            PendingDeletes = nextDeletes,
        };
    }

    /// <summary>Удаляет все записи о моде после его удаления с диска.</summary>
    public ModsState WithoutMod(string id)
    {
        var nextHashes = new Dictionary<string, string>(TrustedHashes, StringComparer.OrdinalIgnoreCase);
        nextHashes.Remove(id);

        var nextOrigin = new Dictionary<string, ModOriginRecord>(CatalogOrigin, StringComparer.OrdinalIgnoreCase);
        nextOrigin.Remove(id);

        var nextPendingInstalls = new Dictionary<string, PendingModInstall>(PendingInstalls, StringComparer.OrdinalIgnoreCase);
        nextPendingInstalls.Remove(id);

        return this with
        {
            Enabled = Enabled.Where(x => !string.Equals(x, id, StringComparison.OrdinalIgnoreCase)).ToList(),
            TrustedHashes = nextHashes,
            CatalogOrigin = nextOrigin,
            PendingDeletes = PendingDeletes.Where(x => !string.Equals(x, id, StringComparison.OrdinalIgnoreCase)).ToList(),
            PendingInstalls = nextPendingInstalls,
        };
    }
}

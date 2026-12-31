using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;

namespace NetZapret.Core.PendingChanges;

/// <summary>
/// Снимок конфигурации, влияющей на работу движков (настройки и пользовательские правила).
/// </summary>
/// <remarks>
/// Используется как база (<c>runningConfig</c>), снятая при старте или перезапуске движков,
/// и как текущий черновик (<c>pendingConfig</c>) для расчёта неприменённых изменений.
/// </remarks>
public sealed record ConfigSnapshot
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Префикс отпечатка секрета, сохранённого в <c>running-snapshot.json</c> вместо сырого значения.</summary>
    internal const string RedactedSecretPrefix = "__sha256__:";

    /// <summary>Где хранится снимок последнего запущенного конфига, чтобы пережить пересоздание или перезапуск окна.</summary>
    public static string DefaultPath => Path.Combine("runtime", "running-snapshot.json");

    /// <summary>Проверяет, заменено ли значение секрета его отпечатком при сохранении снимка на диск.</summary>
    public static bool IsRedactedSecret(string? value) =>
        value is not null && value.StartsWith(RedactedSecretPrefix, StringComparison.Ordinal);

    /// <summary>Возвращает стабильный отпечаток секрета (для сравнения без хранения сырого ключа на диске).</summary>
    public static string? FingerprintSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (IsRedactedSecret(trimmed))
            return trimmed;

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        return RedactedSecretPrefix + Convert.ToHexString(hash).ToLowerInvariant();
    }

    public required AppSettings Settings { get; init; }

    public IReadOnlyList<UserRuleEntry> UserRules { get; init; } = [];

    /// <summary>Идентификатор активного сетевого профиля (<see cref="NetworkProfileStore"/>); <c>null</c> — профили не заводились.</summary>
    public string? ActiveProfileId { get; init; }

    /// <summary>Название активного сетевого профиля для отображения в виджете неприменённых изменений.</summary>
    public string? ActiveProfileName { get; init; }

    /// <summary>PID супервизора, с которым запущен этот снимок; используется при перезапуске GUI без остановки движков.</summary>
    public int? SupervisorProcessId { get; init; }

    /// <summary>
    /// Читает актуальный черновик с диска без падения на временной блокировке файла.
    /// Возвращает <c>null</c>, если <c>netzapret.json</c> или <c>rules.user.yaml</c> временно не читаются.
    /// </summary>
    public static ConfigSnapshot? TryCaptureFromDisk(
        string? settingsPath = null,
        string? userRulesPath = null,
        int? supervisorProcessId = null,
        string? profilesDir = null)
    {
        // При временной блокировке JSON TryLoad вернул бы Fresh — пропускаем чтение,
        // иначе виджет показал бы ложный сброс всех настроек к значениям по умолчанию.
        var settings = AppSettings.TryLoad(settingsPath ?? AppSettings.DefaultPath, out var read);
        if (read == AppSettings.ReadResult.Unreadable)
            return null;

        IReadOnlyList<UserRuleEntry> rules;
        try
        {
            rules = UserRulesFile.Load(userRulesPath ?? UserRulesFile.DefaultPath).Entries.ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
        {
            return null;
        }

        // Читаем активный профиль только для штатных путей приложения либо при явно переданном profilesDir,
        // чтобы изолированные тесты со своими временными путями не подхватывали реальные профили машины.
        NetworkProfileMeta? activeProfile = null;
        if (profilesDir is not null || (settingsPath is null && userRulesPath is null))
            activeProfile = NetworkProfileStore.ReadActiveMeta(profilesDir);

        return new ConfigSnapshot
        {
            Settings = settings,
            UserRules = rules,
            ActiveProfileId = activeProfile?.Id,
            ActiveProfileName = activeProfile?.Name,
            SupervisorProcessId = supervisorProcessId,
        };
    }

    /// <summary>
    /// Атомарно сохраняет снимок на диск без дублирования чувствительных секретов
    /// (<see cref="AppSettings.SubscriptionUrl"/> заменяется отпечатком SHA-256,
    /// <see cref="AppSettings.TelegramProxySecret"/> очищается).
    /// </summary>
    public void Save(string? path = null)
    {
        var target = path ?? DefaultPath;
        var directory = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var sanitized = this with
        {
            Settings = Settings with
            {
                SubscriptionUrl = FingerprintSecret(Settings.SubscriptionUrl),
                TelegramProxySecret = null,
            },
        };

        AtomicFile.WriteAllText(target, JsonSerializer.Serialize(sanitized, JsonOptions));
    }

    /// <summary>Читает сохранённый снимок запущенного конфига; при отсутствии или ошибке возвращает <c>null</c>.</summary>
    public static ConfigSnapshot? TryLoad(string? path = null)
    {
        var target = path ?? DefaultPath;
        if (!File.Exists(target))
            return null;

        try
        {
            var text = AtomicFile.ReadAllTextWithRetry(target, attempts: 3, delayMs: 40);
            if (text is null)
                return null;

            var loaded = JsonSerializer.Deserialize<ConfigSnapshot>(text, JsonOptions);
            if (loaded?.Settings is null)
                return null;

            return loaded with { UserRules = loaded.UserRules ?? [] };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Удаляет сохранённый снимок (при остановке движков).</summary>
    public static void Clear(string? path = null)
    {
        var target = path ?? DefaultPath;
        try
        {
            if (File.Exists(target))
                File.Delete(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Файл снимка вспомогательный: временная блокировка не мешает остановке.
        }
    }
}

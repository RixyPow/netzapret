using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using NetZapret.Core.Rules;

namespace NetZapret.Core.Profiles;

/// <summary>
/// Хранилище сетевых профилей NetZapret (живая модель с автосохранением активного профиля).
/// </summary>
/// <remarks>
/// <para>
/// Рабочими файлами программы всегда остаются <c>config/netzapret.json</c> и
/// <c>config/rules.user.yaml</c> — поэтому движки, надзор, <c>nz</c>, моды и виджет
/// неприменённых изменений работают без изменений.
/// </para>
/// <para>
/// Пока пользователь не создал второй профиль и не переименовал базовый,
/// папка <c>config/profiles/</c> на диске не создаётся — чтение возвращает
/// виртуальный профиль «Основной». При первом создании, переименовании или импорте
/// текущий рабочий конфиг фиксируется в профиле <c>default</c>, чтобы ничего не потерялось.
/// </para>
/// </remarks>
public static class NetworkProfileStore
{
    public const string DefaultId = "default";
    public const string DefaultName = "Основной";
    public const int MaxNameLength = 48;
    public const int MaxProfiles = 30;
    private const long MaxImportBytes = 10 * 1024 * 1024;

    public static string DefaultDirectory => Path.Combine("config", "profiles");

    public static string IndexPath(string? profilesDir = null) =>
        Path.Combine(profilesDir ?? DefaultDirectory, "index.json");

    private static readonly object ProcessGate = new();

    private static readonly Regex SafeIdRegex = new(
        @"^[a-z0-9][a-z0-9\-_]{0,47}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Существует ли на диске индекс профилей (пользователь уже заводил или переименовывал профили).</summary>
    public static bool HasStoredProfiles(string? profilesDir = null) =>
        File.Exists(IndexPath(profilesDir));

    /// <summary>
    /// Возвращает метаданные активного профиля с диска или <c>null</c>, если папка профилей ещё не создавалась.
    /// </summary>
    public static NetworkProfileMeta? ReadActiveMeta(string? profilesDir = null)
    {
        var idxPath = IndexPath(profilesDir);
        if (!File.Exists(idxPath))
            return null;

        try
        {
            var index = TryReadIndex(idxPath);
            return index?.Active;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Возвращает индекс профилей. Если на диске ещё ничего нет — виртуальный профиль «Основной» без записи файлов.
    /// </summary>
    public static NetworkProfileIndex LoadIndex(string? profilesDir = null)
    {
        var idxPath = IndexPath(profilesDir);
        if (File.Exists(idxPath) && TryReadIndex(idxPath) is { Profiles.Count: > 0 } stored)
            return stored;

        var now = DateTime.UtcNow;
        return new NetworkProfileIndex(DefaultId, [new NetworkProfileMeta(DefaultId, DefaultName, now, now)]);
    }

    /// <summary>
    /// Возвращает список профилей с краткими сводками для отображения в окне и трее.
    /// Для активного профиля сводка всегда берётся из живых файлов (<paramref name="liveSettings"/> / <paramref name="liveRules"/>).
    /// </summary>
    public static IReadOnlyList<NetworkProfileSummary> ListSummaries(
        AppSettings? liveSettings = null,
        IReadOnlyList<UserRuleEntry>? liveRules = null,
        string? profilesDir = null,
        string? settingsPath = null,
        string? userRulesPath = null)
    {
        var dir = profilesDir ?? DefaultDirectory;
        var index = LoadIndex(dir);

        var currentSettings = liveSettings ?? AppSettings.Load(settingsPath ?? AppSettings.DefaultPath);
        var currentRules = liveRules ?? LoadRulesSafe(userRulesPath ?? UserRulesFile.DefaultPath);

        var result = new List<NetworkProfileSummary>(index.Profiles.Count);

        foreach (var meta in index.Profiles)
        {
            bool isActive = string.Equals(meta.Id, index.ActiveId, StringComparison.OrdinalIgnoreCase);

            if (isActive)
            {
                var slice = NetworkProfileSettings.FromSettings(currentSettings);
                result.Add(new NetworkProfileSummary(
                    meta.Id,
                    meta.Name,
                    IsActive: true,
                    SummaryText: slice.Describe(currentRules.Count),
                    RulesCount: currentRules.Count,
                    UpdatedAtUtc: meta.UpdatedAtUtc));
                continue;
            }

            var doc = TryLoadDocument(dir, meta.Id);
            if (doc is not null)
            {
                result.Add(new NetworkProfileSummary(
                    meta.Id,
                    meta.Name,
                    IsActive: false,
                    SummaryText: doc.Settings.Describe(doc.Rules.Count),
                    RulesCount: doc.Rules.Count,
                    UpdatedAtUtc: doc.UpdatedAtUtc == default ? meta.UpdatedAtUtc : doc.UpdatedAtUtc));
            }
            else
            {
                result.Add(new NetworkProfileSummary(
                    meta.Id,
                    meta.Name,
                    IsActive: false,
                    SummaryText: "файл профиля не найден",
                    RulesCount: 0,
                    UpdatedAtUtc: meta.UpdatedAtUtc));
            }
        }

        return result;
    }

    /// <summary>Проверяет корректность и уникальность названия профиля.</summary>
    public static bool TryValidateName(
        string? rawName,
        IReadOnlyList<NetworkProfileMeta> existing,
        out string normalized,
        out string? error,
        string? exceptId = null)
    {
        var candidate = (rawName ?? string.Empty).Trim();
        normalized = candidate;
        error = null;

        if (candidate.Length == 0)
        {
            error = "Укажите название профиля.";
            return false;
        }

        if (candidate.Length > MaxNameLength)
        {
            error = $"Название слишком длинное (до {MaxNameLength} символов).";
            return false;
        }

        if (candidate.Any(c => char.IsControl(c)))
        {
            error = "Название не должно содержать служебные символы или переносы строк.";
            return false;
        }

        bool duplicate = existing.Any(p =>
            !string.Equals(p.Id, exceptId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.Name.Trim(), candidate, StringComparison.OrdinalIgnoreCase));

        if (duplicate)
        {
            error = $"Профиль с названием «{candidate}» уже существует.";
            return false;
        }

        return true;
    }

    /// <summary>Подбирает уникальное название на основе <paramref name="baseName"/>.</summary>
    public static string SuggestUniqueName(string baseName, IReadOnlyList<NetworkProfileMeta> existing)
    {
        var clean = CleanCandidateName(baseName);
        if (!existing.Any(p => string.Equals(p.Name.Trim(), clean, StringComparison.OrdinalIgnoreCase)))
            return clean;

        for (int n = 2; n < 1000; n++)
        {
            var suffix = $" ({n})";
            var stem = clean.Length + suffix.Length > MaxNameLength
                ? clean[..(MaxNameLength - suffix.Length)].TrimEnd()
                : clean;
            var candidate = stem + suffix;
            if (!existing.Any(p => string.Equals(p.Name.Trim(), candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }

        return clean[..Math.Min(clean.Length, MaxNameLength - 7)] + "-" + Guid.NewGuid().ToString("N")[..6];
    }

    /// <summary>
    /// Создаёт новый профиль (копию текущего или чистый с заводскими настройками) и при
    /// <paramref name="switchToNew"/> сразу переключает программу на него.
    /// </summary>
    public static (NetworkProfileMeta Created, ProfileSwitchResult? Switched) Create(
        string name,
        bool copyCurrent,
        bool switchToNew = true,
        string? profilesDir = null,
        string? settingsPath = null,
        string? userRulesPath = null)
    {
        lock (ProcessGate)
        {
            var dir = profilesDir ?? DefaultDirectory;
            var sPath = settingsPath ?? AppSettings.DefaultPath;
            var rPath = userRulesPath ?? UserRulesFile.DefaultPath;

            var currentSettings = ReadLiveSettingsStrict(sPath);
            var currentRules = ReadLiveRulesStrict(rPath);

            var index = EnsureInitializedLocked(dir, currentSettings, currentRules);
            if (index.Profiles.Count >= MaxProfiles)
                throw new InvalidOperationException($"Достигнут лимит профилей ({MaxProfiles}). Удалите ненужные профили.");

            if (!TryValidateName(name, index.Profiles, out var cleanName, out var error))
                throw new ArgumentException(error, nameof(name));

            // Всегда актуализируем активный профиль перед созданием нового.
            index = SaveActiveFromLiveLocked(dir, index, currentSettings, currentRules);

            var now = DateTime.UtcNow;
            var id = GenerateUniqueId(cleanName, index.Profiles);
            var meta = new NetworkProfileMeta(id, cleanName, now, now);

            var doc = new NetworkProfileDocument
            {
                Id = id,
                Name = cleanName,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                Settings = copyCurrent
                    ? NetworkProfileSettings.FromSettings(currentSettings)
                    : NetworkProfileSettings.Default,
                Rules = copyCurrent
                    ? currentRules.ToList()
                    : [],
            };

            SaveDocumentLocked(dir, doc);

            var updatedProfiles = index.Profiles.Append(meta).ToList();
            var nextIndex = index with { Profiles = updatedProfiles };
            SaveIndexLocked(dir, nextIndex);

            if (!switchToNew)
                return (meta, null);

            var switched = SwitchLocked(dir, sPath, rPath, id, currentSettings, currentRules, nextIndex);
            return (meta, switched);
        }
    }

    /// <summary>Создаёт копию указанного профиля и при <paramref name="switchToNew"/> сразу переключает на неё.</summary>
    public static (NetworkProfileMeta Created, ProfileSwitchResult? Switched) Duplicate(
        string sourceId,
        string newName,
        bool switchToNew = true,
        string? profilesDir = null,
        string? settingsPath = null,
        string? userRulesPath = null)
    {
        lock (ProcessGate)
        {
            var dir = profilesDir ?? DefaultDirectory;
            var sPath = settingsPath ?? AppSettings.DefaultPath;
            var rPath = userRulesPath ?? UserRulesFile.DefaultPath;

            var currentSettings = ReadLiveSettingsStrict(sPath);
            var currentRules = ReadLiveRulesStrict(rPath);

            var index = EnsureInitializedLocked(dir, currentSettings, currentRules);
            if (index.Profiles.Count >= MaxProfiles)
                throw new InvalidOperationException($"Достигнут лимит профилей ({MaxProfiles}). Удалите ненужные профили.");

            var sourceMeta = FindMeta(index, sourceId)
                ?? throw new InvalidOperationException($"Профиль «{sourceId}» не найден.");

            if (!TryValidateName(newName, index.Profiles, out var cleanName, out var error))
                throw new ArgumentException(error, nameof(newName));

            index = SaveActiveFromLiveLocked(dir, index, currentSettings, currentRules);

            bool sourceIsActive = string.Equals(sourceMeta.Id, index.ActiveId, StringComparison.OrdinalIgnoreCase);
            NetworkProfileDocument sourceDoc = sourceIsActive
                ? BuildLiveDocument(sourceMeta, currentSettings, currentRules)
                : LoadDocumentStrict(dir, sourceMeta.Id);

            var now = DateTime.UtcNow;
            var id = GenerateUniqueId(cleanName, index.Profiles);
            var meta = new NetworkProfileMeta(id, cleanName, now, now);

            var copy = sourceDoc with
            {
                Id = id,
                Name = cleanName,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                Settings = sourceDoc.Settings.Normalize(),
                Rules = sourceDoc.Rules.ToList(),
            };

            SaveDocumentLocked(dir, copy);

            var nextIndex = index with { Profiles = index.Profiles.Append(meta).ToList() };
            SaveIndexLocked(dir, nextIndex);

            if (!switchToNew)
                return (meta, null);

            var switched = SwitchLocked(dir, sPath, rPath, id, currentSettings, currentRules, nextIndex);
            return (meta, switched);
        }
    }

    /// <summary>Переименовывает профиль без изменения его настроек и маршрутов.</summary>
    public static NetworkProfileMeta Rename(
        string id,
        string newName,
        string? profilesDir = null,
        string? settingsPath = null,
        string? userRulesPath = null)
    {
        lock (ProcessGate)
        {
            var dir = profilesDir ?? DefaultDirectory;
            var sPath = settingsPath ?? AppSettings.DefaultPath;
            var rPath = userRulesPath ?? UserRulesFile.DefaultPath;

            var currentSettings = ReadLiveSettingsStrict(sPath);
            var currentRules = ReadLiveRulesStrict(rPath);

            var index = EnsureInitializedLocked(dir, currentSettings, currentRules);
            var existing = FindMeta(index, id)
                ?? throw new InvalidOperationException($"Профиль «{id}» не найден.");

            if (!TryValidateName(newName, index.Profiles, out var cleanName, out var error, exceptId: existing.Id))
                throw new ArgumentException(error, nameof(newName));

            var now = DateTime.UtcNow;
            var updatedMeta = existing with { Name = cleanName, UpdatedAtUtc = now };

            bool isActive = string.Equals(existing.Id, index.ActiveId, StringComparison.OrdinalIgnoreCase);
            var doc = isActive
                ? BuildLiveDocument(updatedMeta, currentSettings, currentRules)
                : (TryLoadDocument(dir, existing.Id) ?? BuildLiveDocument(updatedMeta, AppSettings.Fresh, [])) with
                {
                    Name = cleanName,
                    UpdatedAtUtc = now,
                };

            SaveDocumentLocked(dir, doc);

            var updatedList = index.Profiles
                .Select(p => string.Equals(p.Id, existing.Id, StringComparison.OrdinalIgnoreCase) ? updatedMeta : p)
                .ToList();
            SaveIndexLocked(dir, index with { Profiles = updatedList });

            return updatedMeta;
        }
    }

    /// <summary>
    /// Переключает активный профиль: сохраняет текущее состояние в прежний профиль,
    /// загружает выбранный и применяет его к <c>netzapret.json</c> и <c>rules.user.yaml</c>.
    /// </summary>
    public static ProfileSwitchResult Switch(
        string targetId,
        string? profilesDir = null,
        string? settingsPath = null,
        string? userRulesPath = null)
    {
        lock (ProcessGate)
        {
            var dir = profilesDir ?? DefaultDirectory;
            var sPath = settingsPath ?? AppSettings.DefaultPath;
            var rPath = userRulesPath ?? UserRulesFile.DefaultPath;

            var currentSettings = ReadLiveSettingsStrict(sPath);
            var currentRules = ReadLiveRulesStrict(rPath);

            var index = EnsureInitializedLocked(dir, currentSettings, currentRules);
            return SwitchLocked(dir, sPath, rPath, targetId, currentSettings, currentRules, index);
        }
    }

    /// <summary>
    /// Удаляет профиль. Последний оставшийся профиль удалить нельзя.
    /// Если удаляется активный профиль — сначала переключает программу на первый оставшийся.
    /// </summary>
    public static ProfileSwitchResult? Delete(
        string id,
        string? profilesDir = null,
        string? settingsPath = null,
        string? userRulesPath = null)
    {
        lock (ProcessGate)
        {
            var dir = profilesDir ?? DefaultDirectory;
            var sPath = settingsPath ?? AppSettings.DefaultPath;
            var rPath = userRulesPath ?? UserRulesFile.DefaultPath;

            var currentSettings = ReadLiveSettingsStrict(sPath);
            var currentRules = ReadLiveRulesStrict(rPath);

            var index = EnsureInitializedLocked(dir, currentSettings, currentRules);
            if (index.Profiles.Count <= 1)
                throw new InvalidOperationException("Нельзя удалить единственный профиль.");

            var victim = FindMeta(index, id)
                ?? throw new InvalidOperationException($"Профиль «{id}» не найден.");

            ProfileSwitchResult? switched = null;
            bool deletingActive = string.Equals(victim.Id, index.ActiveId, StringComparison.OrdinalIgnoreCase);

            if (deletingActive)
            {
                var fallback = index.Profiles.First(p => !string.Equals(p.Id, victim.Id, StringComparison.OrdinalIgnoreCase));
                switched = SwitchLocked(dir, sPath, rPath, fallback.Id, currentSettings, currentRules, index);
                index = LoadIndex(dir);
            }

            var remaining = index.Profiles
                .Where(p => !string.Equals(p.Id, victim.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var nextActiveId = remaining.Any(p => string.Equals(p.Id, index.ActiveId, StringComparison.OrdinalIgnoreCase))
                ? index.ActiveId
                : remaining[0].Id;

            SaveIndexLocked(dir, new NetworkProfileIndex(nextActiveId, remaining));
            DeleteDocumentBestEffort(dir, victim.Id);

            return switched;
        }
    }

    /// <summary>
    /// Возвращает указатель <see cref="NetworkProfileIndex.ActiveId"/> на <paramref name="profileId"/>
    /// без перезаписи файла профиля, с которого уходим (используется при откате в виджете неприменённых изменений).
    /// </summary>
    public static bool RestoreActiveIdWithoutSavingCurrent(string? profileId, string? profilesDir = null)
    {
        if (string.IsNullOrWhiteSpace(profileId))
            return false;

        lock (ProcessGate)
        {
            var dir = profilesDir ?? DefaultDirectory;
            var idxPath = IndexPath(dir);
            if (!File.Exists(idxPath))
                return false;

            var index = TryReadIndex(idxPath);
            if (index is null)
                return false;

            var target = FindMeta(index, profileId);
            if (target is null)
                return false;

            if (string.Equals(index.ActiveId, target.Id, StringComparison.OrdinalIgnoreCase))
                return true;

            SaveIndexLocked(dir, index with { ActiveId = target.Id });
            return true;
        }
    }

    /// <summary>Экспортирует профиль в отдельный файл <c>.nzprofile.json</c> без секретов.</summary>
    public static NetworkProfileDocument Export(
        string id,
        string destinationPath,
        string? profilesDir = null,
        string? settingsPath = null,
        string? userRulesPath = null)
    {
        lock (ProcessGate)
        {
            var dir = profilesDir ?? DefaultDirectory;
            var sPath = settingsPath ?? AppSettings.DefaultPath;
            var rPath = userRulesPath ?? UserRulesFile.DefaultPath;

            var index = LoadIndex(dir);
            var meta = FindMeta(index, id)
                ?? throw new InvalidOperationException($"Профиль «{id}» не найден.");

            bool isActive = string.Equals(meta.Id, index.ActiveId, StringComparison.OrdinalIgnoreCase);
            NetworkProfileDocument doc;

            if (isActive)
            {
                var currentSettings = ReadLiveSettingsStrict(sPath);
                var currentRules = ReadLiveRulesStrict(rPath);
                doc = BuildLiveDocument(meta, currentSettings, currentRules);
            }
            else
            {
                doc = LoadDocumentStrict(dir, meta.Id);
            }

            var exported = doc with
            {
                Format = NetworkProfileDocument.FormatMarker,
                Version = NetworkProfileDocument.CurrentVersion,
                Settings = doc.Settings.Normalize(),
                Rules = SanitizeRules(doc.Rules),
            };

            AtomicFile.WriteAllText(destinationPath, JsonSerializer.Serialize(exported, JsonOptions));
            return exported;
        }
    }

    /// <summary>Читает и проверяет файл профиля для показа предпросмотра перед импортом.</summary>
    public static ProfileImportPreview PreviewImport(
        string sourcePath,
        string? profilesDir = null,
        string? root = null)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Файл профиля не найден.", sourcePath);

        var info = new FileInfo(sourcePath);
        if (info.Length > MaxImportBytes)
            throw new InvalidDataException("Файл профиля слишком большой (более 10 МБ).");

        var text = AtomicFile.ReadAllTextWithRetry(sourcePath, attempts: 3, delayMs: 40)
            ?? throw new IOException("Не удалось прочитать файл профиля.");

        NetworkProfileDocument? raw;
        try
        {
            raw = JsonSerializer.Deserialize<NetworkProfileDocument>(text, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new InvalidDataException("Файл не разбирается — это не профиль NetZapret.", ex);
        }

        if (raw is null || !string.Equals(raw.Format?.Trim(), NetworkProfileDocument.FormatMarker, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Это не файл профиля NetZapret.");

        if (raw.Version < 1 || raw.Version > NetworkProfileDocument.CurrentVersion)
            throw new InvalidDataException($"Версия файла профиля ({raw.Version}) новее этой версии NetZapret — обновите программу.");

        if (raw.Settings is null)
            throw new InvalidDataException("В файле профиля отсутствует блок настроек.");

        var settings = raw.Settings.Normalize();
        var rules = SanitizeRules(raw.Rules ?? []);
        var nameCandidate = string.IsNullOrWhiteSpace(raw.Name)
            ? Path.GetFileNameWithoutExtension(sourcePath).Replace(".nzprofile", string.Empty, StringComparison.OrdinalIgnoreCase)
            : raw.Name;

        var index = LoadIndex(profilesDir);
        var suggested = SuggestUniqueName(nameCandidate, index.Profiles);

        var cleanDoc = raw with
        {
            Format = NetworkProfileDocument.FormatMarker,
            Version = NetworkProfileDocument.CurrentVersion,
            Name = CleanCandidateName(nameCandidate),
            Settings = settings,
            Rules = rules,
        };

        int pinCount = rules.Count(e => e.Enabled && !e.Off && e.Special is RouteSpecial.ServicePin or RouteSpecial.RelayPin);
        var missingLists = RulesShare.MissingLists(rules, root);
        int ownLists = RulesShare.OnOwnLists(rules);

        return new ProfileImportPreview(
            cleanDoc,
            suggested,
            rules.Count,
            pinCount,
            missingLists,
            ownLists,
            settings.Describe(rules.Count));
    }

    /// <summary>Сохраняет предварительно проверенный профиль в хранилище и при <paramref name="switchToNew"/> активирует его.</summary>
    public static (NetworkProfileMeta Imported, ProfileSwitchResult? Switched) Import(
        ProfileImportPreview preview,
        string name,
        bool switchToNew = true,
        string? profilesDir = null,
        string? settingsPath = null,
        string? userRulesPath = null)
    {
        ArgumentNullException.ThrowIfNull(preview);

        lock (ProcessGate)
        {
            var dir = profilesDir ?? DefaultDirectory;
            var sPath = settingsPath ?? AppSettings.DefaultPath;
            var rPath = userRulesPath ?? UserRulesFile.DefaultPath;

            var currentSettings = ReadLiveSettingsStrict(sPath);
            var currentRules = ReadLiveRulesStrict(rPath);

            var index = EnsureInitializedLocked(dir, currentSettings, currentRules);
            if (index.Profiles.Count >= MaxProfiles)
                throw new InvalidOperationException($"Достигнут лимит профилей ({MaxProfiles}). Удалите ненужные профили.");

            if (!TryValidateName(name, index.Profiles, out var cleanName, out var error))
                throw new ArgumentException(error, nameof(name));

            index = SaveActiveFromLiveLocked(dir, index, currentSettings, currentRules);

            var now = DateTime.UtcNow;
            var id = GenerateUniqueId(cleanName, index.Profiles);
            var meta = new NetworkProfileMeta(id, cleanName, now, now);

            var doc = new NetworkProfileDocument
            {
                Id = id,
                Name = cleanName,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                Settings = preview.Document.Settings.Normalize(),
                Rules = SanitizeRules(preview.Document.Rules),
            };

            SaveDocumentLocked(dir, doc);

            var nextIndex = index with { Profiles = index.Profiles.Append(meta).ToList() };
            SaveIndexLocked(dir, nextIndex);

            if (!switchToNew)
                return (meta, null);

            var switched = SwitchLocked(dir, sPath, rPath, id, currentSettings, currentRules, nextIndex);
            return (meta, switched);
        }
    }

    // --- Внутренние операции под ProcessGate ---

    private static ProfileSwitchResult SwitchLocked(
        string dir,
        string settingsPath,
        string userRulesPath,
        string targetId,
        AppSettings currentSettings,
        IReadOnlyList<UserRuleEntry> currentRules,
        NetworkProfileIndex index)
    {
        var previousMeta = index.Active;
        var targetMeta = FindMeta(index, targetId)
            ?? throw new InvalidOperationException($"Профиль «{targetId}» не найден.");

        if (string.Equals(previousMeta.Id, targetMeta.Id, StringComparison.OrdinalIgnoreCase))
        {
            return new ProfileSwitchResult(
                Changed: false,
                Previous: previousMeta,
                Active: targetMeta,
                PreviousSettings: currentSettings,
                ActiveSettings: currentSettings,
                PreviousRules: currentRules,
                ActiveRules: currentRules);
        }

        // Сначала убеждаемся, что целевой профиль читается, и только потом трогаем живые файлы.
        var targetDoc = LoadDocumentStrict(dir, targetMeta.Id);

        // 1. Автосохраняем текущее живое состояние в уходящий активный профиль.
        index = SaveActiveFromLiveLocked(dir, index, currentSettings, currentRules);
        previousMeta = index.Active;

        // 2. Накладываем настройки целевого профиля поверх живых глобальных настроек.
        var nextSettings = targetDoc.Settings.ApplyTo(currentSettings);
        var nextRules = SanitizeRules(targetDoc.Rules);

        nextSettings.Save(settingsPath);

        var rulesFile = UserRulesFile.Empty(userRulesPath);
        rulesFile.ReplaceAll(nextRules);
        rulesFile.Save();

        // 3. Фиксируем новый активный профиль в индексе.
        SaveIndexLocked(dir, index with { ActiveId = targetMeta.Id });

        return new ProfileSwitchResult(
            Changed: true,
            Previous: previousMeta,
            Active: targetMeta,
            PreviousSettings: currentSettings,
            ActiveSettings: nextSettings,
            PreviousRules: currentRules,
            ActiveRules: nextRules);
    }

    private static NetworkProfileIndex EnsureInitializedLocked(
        string dir,
        AppSettings currentSettings,
        IReadOnlyList<UserRuleEntry> currentRules)
    {
        var idxPath = IndexPath(dir);
        if (File.Exists(idxPath) && TryReadIndex(idxPath) is { Profiles.Count: > 0 } existing)
            return existing;

        Directory.CreateDirectory(dir);
        var now = DateTime.UtcNow;
        var defaultMeta = new NetworkProfileMeta(DefaultId, DefaultName, now, now);
        var defaultDoc = BuildLiveDocument(defaultMeta, currentSettings, currentRules);

        SaveDocumentLocked(dir, defaultDoc);
        var index = new NetworkProfileIndex(DefaultId, [defaultMeta]);
        SaveIndexLocked(dir, index);
        return index;
    }

    private static NetworkProfileIndex SaveActiveFromLiveLocked(
        string dir,
        NetworkProfileIndex index,
        AppSettings currentSettings,
        IReadOnlyList<UserRuleEntry> currentRules)
    {
        var now = DateTime.UtcNow;
        var active = index.Active with { UpdatedAtUtc = now };
        var doc = BuildLiveDocument(active, currentSettings, currentRules);
        SaveDocumentLocked(dir, doc);

        var updatedProfiles = index.Profiles
            .Select(p => string.Equals(p.Id, active.Id, StringComparison.OrdinalIgnoreCase) ? active : p)
            .ToList();
        var next = index with { Profiles = updatedProfiles };
        SaveIndexLocked(dir, next);
        return next;
    }

    private static NetworkProfileDocument BuildLiveDocument(
        NetworkProfileMeta meta,
        AppSettings settings,
        IReadOnlyList<UserRuleEntry> rules) =>
        new()
        {
            Id = meta.Id,
            Name = meta.Name,
            CreatedAtUtc = meta.CreatedAtUtc == default ? DateTime.UtcNow : meta.CreatedAtUtc,
            UpdatedAtUtc = meta.UpdatedAtUtc == default ? DateTime.UtcNow : meta.UpdatedAtUtc,
            Settings = NetworkProfileSettings.FromSettings(settings),
            Rules = SanitizeRules(rules),
        };

    private static AppSettings ReadLiveSettingsStrict(string settingsPath)
    {
        var loaded = AppSettings.TryLoad(settingsPath, out var result);
        if (result == AppSettings.ReadResult.Unreadable)
            throw new IOException("Файл настроек config\\netzapret.json временно занят или повреждён.");
        return loaded;
    }

    private static IReadOnlyList<UserRuleEntry> ReadLiveRulesStrict(string userRulesPath)
    {
        if (!File.Exists(userRulesPath))
            return [];

        return UserRulesFile.Load(userRulesPath).Entries.ToList();
    }

    private static IReadOnlyList<UserRuleEntry> LoadRulesSafe(string userRulesPath)
    {
        try
        {
            return File.Exists(userRulesPath) ? UserRulesFile.Load(userRulesPath).Entries.ToList() : [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static IReadOnlyList<UserRuleEntry> SanitizeRules(IEnumerable<UserRuleEntry> entries)
    {
        var clean = new List<UserRuleEntry>();

        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Value))
                continue;

            var value = entry.Value.Trim();
            var mode = entry.Off ? RoutingMode.Direct : entry.Mode;
            var special = entry.Off ? RouteSpecial.None : entry.Special;

            var pinHosts = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            if (!entry.Off && special == RouteSpecial.RelayPin && entry.PinHosts is not null)
            {
                foreach (var (host, addrs) in entry.PinHosts)
                {
                    var h = host?.Trim().TrimEnd('.').ToLowerInvariant();
                    var list = (addrs ?? [])
                        .Select(a => a?.Trim() ?? string.Empty)
                        .Where(a => a.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (!string.IsNullOrEmpty(h) && list.Count > 0)
                        pinHosts[h] = list;
                }
            }

            clean.Add(new UserRuleEntry
            {
                Match = entry.Match,
                Value = value,
                Mode = mode,
                Recipe = !entry.Off && mode == RoutingMode.Desync && !string.IsNullOrWhiteSpace(entry.Recipe)
                    ? entry.Recipe.Trim()
                    : null,
                UdpRecipe = !entry.Off && mode == RoutingMode.Desync && entry.Match is MatchKind.Process or MatchKind.IpSet
                    && !string.IsNullOrWhiteSpace(entry.UdpRecipe)
                        ? entry.UdpRecipe.Trim()
                        : null,
                Server = !entry.Off && mode == RoutingMode.Proxy && !string.IsNullOrWhiteSpace(entry.Server)
                    ? entry.Server.Trim()
                    : null,
                Dns = !entry.Off && entry.Match is MatchKind.Domain or MatchKind.HostList
                    && !DnsProfiles.IsResetToken(entry.Dns)
                        ? DnsProfiles.NormalizeId(entry.Dns)
                        : null,
                Enabled = entry.Enabled,
                Off = entry.Off,
                Special = special,
                Pin = !entry.Off && special != RouteSpecial.None && !string.IsNullOrWhiteSpace(entry.Pin)
                    ? entry.Pin.Trim()
                    : null,
                PinHosts = pinHosts.Count == 0 ? UserRuleEntry.NoHosts : pinHosts,
            });
        }

        return clean;
    }

    private static NetworkProfileMeta? FindMeta(NetworkProfileIndex index, string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : index.Profiles.FirstOrDefault(p => string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    private static NetworkProfileIndex? TryReadIndex(string indexPath)
    {
        try
        {
            var text = AtomicFile.ReadAllTextWithRetry(indexPath, attempts: 4, delayMs: 40);
            if (text is null)
                return null;

            var parsed = JsonSerializer.Deserialize<NetworkProfileIndex>(text, JsonOptions);
            if (parsed?.Profiles is null || parsed.Profiles.Count == 0)
                return null;

            var valid = parsed.Profiles
                .Where(p => p is not null && IsSafeId(p.Id) && !string.IsNullOrWhiteSpace(p.Name))
                .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            if (valid.Count == 0)
                return null;

            var activeId = valid.Any(p => string.Equals(p.Id, parsed.ActiveId, StringComparison.OrdinalIgnoreCase))
                ? parsed.ActiveId
                : valid[0].Id;

            return new NetworkProfileIndex(activeId, valid);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static NetworkProfileDocument? TryLoadDocument(string dir, string id)
    {
        try
        {
            return LoadDocumentStrict(dir, id);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static NetworkProfileDocument LoadDocumentStrict(string dir, string id)
    {
        var path = ProfilePath(dir, id);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Файл профиля «{id}» не найден.", path);

        var text = AtomicFile.ReadAllTextWithRetry(path, attempts: 4, delayMs: 40)
            ?? throw new IOException($"Не удалось прочитать файл профиля «{id}».");

        var doc = JsonSerializer.Deserialize<NetworkProfileDocument>(text, JsonOptions)
            ?? throw new InvalidDataException($"Файл профиля «{id}» пуст или повреждён.");

        if (doc.Settings is null)
            throw new InvalidDataException($"В файле профиля «{id}» отсутствуют настройки.");

        return doc with
        {
            Settings = doc.Settings.Normalize(),
            Rules = SanitizeRules(doc.Rules ?? []),
        };
    }

    private static void SaveIndexLocked(string dir, NetworkProfileIndex index)
    {
        Directory.CreateDirectory(dir);
        AtomicFile.WriteAllText(IndexPath(dir), JsonSerializer.Serialize(index, JsonOptions));
    }

    private static void SaveDocumentLocked(string dir, NetworkProfileDocument doc)
    {
        Directory.CreateDirectory(dir);
        AtomicFile.WriteAllText(ProfilePath(dir, doc.Id), JsonSerializer.Serialize(doc, JsonOptions));
    }

    private static void DeleteDocumentBestEffort(string dir, string id)
    {
        try
        {
            var path = ProfilePath(dir, id);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static string ProfilePath(string dir, string id)
    {
        if (!IsSafeId(id))
            throw new ArgumentException($"Некорректный идентификатор профиля: «{id}».", nameof(id));

        var root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(dir, id + ".json"));

        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Путь профиля выходит за пределы каталога: «{id}».", nameof(id));

        return full;
    }

    internal static bool IsSafeId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && SafeIdRegex.IsMatch(id.Trim());

    private static string CleanCandidateName(string? raw)
    {
        var sb = new StringBuilder();
        foreach (var ch in (raw ?? string.Empty).Trim())
        {
            if (!char.IsControl(ch))
                sb.Append(ch);
        }

        var clean = sb.ToString().Trim();
        if (clean.Length == 0)
            return "Профиль";

        return clean.Length > MaxNameLength ? clean[..MaxNameLength].TrimEnd() : clean;
    }

    private static string GenerateUniqueId(string name, IReadOnlyList<NetworkProfileMeta> existing)
    {
        var slug = Slugify(name);
        if (string.IsNullOrEmpty(slug) || string.Equals(slug, "index", StringComparison.OrdinalIgnoreCase))
            slug = "profile";

        if (!existing.Any(p => string.Equals(p.Id, slug, StringComparison.OrdinalIgnoreCase)))
            return slug;

        for (int n = 2; n < 1000; n++)
        {
            var suffix = "-" + n;
            var stem = slug.Length + suffix.Length > 40 ? slug[..(40 - suffix.Length)] : slug;
            var candidate = stem + suffix;
            if (!existing.Any(p => string.Equals(p.Id, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }

        return "profile-" + Guid.NewGuid().ToString("N")[..8];
    }

    private static string Slugify(string name)
    {
        var sb = new StringBuilder(name.Length);
        bool prevDash = false;

        foreach (var raw in name.Trim().ToLowerInvariant())
        {
            var chunk = raw switch
            {
                'а' => "a", 'б' => "b", 'в' => "v", 'г' => "g", 'д' => "d",
                'е' or 'ё' => "e", 'ж' => "zh", 'з' => "z", 'и' or 'й' => "i",
                'к' => "k", 'л' => "l", 'м' => "m", 'н' => "n", 'о' => "o",
                'п' => "p", 'р' => "r", 'с' => "s", 'т' => "t", 'у' => "u",
                'ф' => "f", 'х' => "h", 'ц' => "ts", 'ч' => "ch", 'ш' => "sh",
                'щ' => "sch", 'ы' => "y", 'э' => "e", 'ю' => "yu", 'я' => "ya",
                'ъ' or 'ь' => string.Empty,
                >= 'a' and <= 'z' => raw.ToString(),
                >= '0' and <= '9' => raw.ToString(),
                _ => "-",
            };

            if (chunk == "-")
            {
                if (sb.Length > 0 && !prevDash)
                {
                    sb.Append('-');
                    prevDash = true;
                }
            }
            else if (chunk.Length > 0)
            {
                sb.Append(chunk);
                prevDash = false;
            }

            if (sb.Length >= 32)
                break;
        }

        return sb.ToString().Trim('-');
    }
}

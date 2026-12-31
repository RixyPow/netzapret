using NetZapret.Core.Rules;

namespace NetZapret.Core.Profiles;

/// <summary>Краткие метаданные профиля сети из <c>config/profiles/index.json</c>.</summary>
public sealed record NetworkProfileMeta(
    string Id,
    string Name,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

/// <summary>Индекс всех сохранённых профилей сети и идентификатор активного профиля.</summary>
public sealed record NetworkProfileIndex(
    string ActiveId,
    IReadOnlyList<NetworkProfileMeta> Profiles)
{
    public NetworkProfileMeta Active =>
        Profiles.FirstOrDefault(p => string.Equals(p.Id, ActiveId, StringComparison.OrdinalIgnoreCase))
        ?? Profiles[0];
}

/// <summary>Полный документ профиля сети (для хранения в <c>config/profiles/&lt;id&gt;.json</c> и экспорта/импорта).</summary>
public sealed record NetworkProfileDocument
{
    public const string FormatMarker = "netzapret-profile";
    public const int CurrentVersion = 1;

    public string Format { get; init; } = FormatMarker;
    public int Version { get; init; } = CurrentVersion;
    public required string Id { get; init; }
    public required string Name { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime UpdatedAtUtc { get; init; }
    public required NetworkProfileSettings Settings { get; init; }
    public IReadOnlyList<UserRuleEntry> Rules { get; init; } = [];
}

/// <summary>Сводка по одному профилю для отображения в интерфейсе («Маршруты», «Главная», трей).</summary>
public sealed record NetworkProfileSummary(
    string Id,
    string Name,
    bool IsActive,
    string SummaryText,
    int RulesCount,
    DateTime UpdatedAtUtc);

/// <summary>Итог переключения профиля на диске.</summary>
public sealed record ProfileSwitchResult(
    bool Changed,
    NetworkProfileMeta Previous,
    NetworkProfileMeta Active,
    AppSettings PreviousSettings,
    AppSettings ActiveSettings,
    IReadOnlyList<UserRuleEntry> PreviousRules,
    IReadOnlyList<UserRuleEntry> ActiveRules);

/// <summary>Предпросмотр импортируемого файла профиля до его записи.</summary>
public sealed record ProfileImportPreview(
    NetworkProfileDocument Document,
    string SuggestedName,
    int RulesCount,
    int PinCount,
    IReadOnlyList<UserRuleEntry> MissingLists,
    int OwnListsCount,
    string SummaryText);

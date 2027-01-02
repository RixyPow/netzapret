using NetZapret.App.Theme;
using NetZapret.Core;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;

namespace NetZapret.App.Services;

/// <summary>
/// Безопасное описание подписки для интерфейса: намеренно не содержит ссылку (<c>Url</c>)
/// и секреты, чтобы исключить случайный вывод паролей на экран или в журналы.
/// </summary>
public sealed record SubscriptionInfo(
    int Index,
    string Name,
    bool InPool,
    string? UserAgentPreset = null,
    string? CustomUserAgent = null,
    bool IsLocal = false);

/// <summary>Сводка по подпискам и отдельным ключам без раскрытия секретов.</summary>
public sealed record SubscriptionOverview(
    IReadOnlyList<SubscriptionInfo> Items,
    int KeysCount,
    bool KeysInPool,
    string Summary);

/// <summary>Карточка пресета десинка из папки <c>presets/</c> или активного мода.</summary>
public sealed record PresetInfo(
    string Name,
    string? Description,
    string FileName,
    int SectionCount,
    bool IsFromMod);

/// <summary>Элемент таблицы маршрутов (пользовательский или базовый слой).</summary>
public sealed record RouteItem(
    MatchKind Match,
    string Value,
    RoutingMode Mode,
    RuleSource Source,
    bool Enabled,
    bool Off,
    string? Recipe,
    string? Dns);

/// <summary>Снимок состояния движков и неприменённых изменений для интерфейса.</summary>
public sealed record EngineStatusSnapshot(
    bool IsRunning,
    bool IsBusy,
    string PhaseText,
    DateTimeOffset? StartedAt,
    IReadOnlyList<ServiceState> Services,
    int PendingChangesCount);

/// <summary>
/// Абстрактный сервис взаимодействия нового окна с библиотеками NetZapret.
/// Позволяет подменять живые движки и файловые операции в модульных и headless-тестах.
/// </summary>
public interface IEngineAppService
{
    AppSettings LoadSettings();

    void SaveSettings(AppSettings settings);

    EngineStatusSnapshot GetStatus();

    Task<EngineOutcome> StartAsync(CancellationToken cancellationToken = default);

    Task<string> StopAsync(CancellationToken cancellationToken = default);

    Task<EngineOutcome> RestartAsync(CancellationToken cancellationToken = default);

    SubscriptionOverview LoadSubscriptions(AppSettings settings);

    void SetSubscriptionInPool(int index, bool inPool);

    void SetSubscriptionUserAgent(int index, string? presetId, string? customUserAgent);

    IReadOnlyList<PresetInfo> LoadPresets();

    IReadOnlyList<RouteItem> LoadRoutes(AppSettings settings);

    IReadOnlyList<NetworkProfileSummary> LoadProfiles(AppSettings settings);

    ProfileSwitchResult SwitchProfile(string profileId);

    IReadOnlyList<ThemeChoice> DiscoverThemes();

    ThemeChoice ApplyTheme(string? themeId);
}

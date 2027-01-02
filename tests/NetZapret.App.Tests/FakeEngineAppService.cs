using NetZapret.App.Services;
using NetZapret.App.Theme;
using NetZapret.Core;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;

namespace NetZapret.App.Tests;

/// <summary>
/// Изолированная подмена <see cref="IEngineAppService"/> для модульных и headless-тестов:
/// не запускает живые движки и хранит всё состояние в памяти.
/// </summary>
internal sealed class FakeEngineAppService : IEngineAppService
{
    private readonly List<SubscriptionInfo> _subscriptions;
    private readonly List<PresetInfo> _presets;
    private readonly Dictionary<string, List<RouteItem>> _profileRoutes;
    private readonly string? _themesRoot;

    private string _activeProfileId = "default";

    public FakeEngineAppService(string? themesRoot = null)
    {
        _themesRoot = themesRoot;
        Settings = AppSettings.Fresh with
        {
            PresetName = "Universal V15 Lite",
            Theme = AppTheme.DarkId,
            KeysEnabled = true,
        };

        _subscriptions =
        [
            new SubscriptionInfo(0, "Домашняя подписка", true),
            new SubscriptionInfo(1, "Запасная подписка", false),
        ];

        _presets =
        [
            new PresetInfo("Universal V15 Lite", "Основной лёгкий пресет с узким UDP.", "Universal V15 Lite.txt", 14, false),
            new PresetInfo("Universal V15", "Полный универсальный пресет.", "Universal V15.txt", 18, false),
        ];

        _profileRoutes = new Dictionary<string, List<RouteItem>>(StringComparer.OrdinalIgnoreCase)
        {
            ["default"] =
            [
                new RouteItem(MatchKind.Domain, "*.youtube.com", RoutingMode.Desync, RuleSource.User, true, false, "yt-fix", null),
                new RouteItem(MatchKind.HostList, "config/lists/discord.txt", RoutingMode.Proxy, RuleSource.Base, true, false, null, "tunnel"),
                new RouteItem(MatchKind.Process, "game.exe", RoutingMode.Direct, RuleSource.User, true, false, null, null),
            ],
            ["work"] =
            [
                new RouteItem(MatchKind.Domain, "*.github.com", RoutingMode.Proxy, RuleSource.User, true, false, null, "tunnel"),
                new RouteItem(MatchKind.Ip, "10.0.0.0/8", RoutingMode.Direct, RuleSource.Base, true, false, null, null),
            ],
        };
    }

    public AppSettings Settings { get; set; }

    public bool IsRunning { get; set; }

    public int PendingChangesCount { get; set; }

    public int StartCalls { get; private set; }

    public int StopCalls { get; private set; }

    public int RestartCalls { get; private set; }

    public int SaveSettingsCalls { get; private set; }

    public IReadOnlyList<ServiceState> Services { get; set; } =
    [
        new ServiceState
        {
            Name = "winws2",
            Health = ServiceHealth.Healthy,
            ProcessId = 4100,
            RestartCount = 0,
        },
        new ServiceState
        {
            Name = "sing-box",
            Health = ServiceHealth.Healthy,
            ProcessId = 4200,
            RestartCount = 1,
        },
    ];

    public AppSettings LoadSettings() => Settings;

    public void SaveSettings(AppSettings settings)
    {
        Settings = settings;
        SaveSettingsCalls++;
        if (IsRunning)
            PendingChangesCount++;
    }

    public EngineStatusSnapshot GetStatus() => new(
        IsRunning: IsRunning,
        IsBusy: false,
        PhaseText: IsRunning ? "Работает" : "Остановлено",
        StartedAt: IsRunning ? DateTimeOffset.Now.AddMinutes(-5) : null,
        Services: IsRunning ? Services : Array.Empty<ServiceState>(),
        PendingChangesCount: PendingChangesCount);

    public Task<EngineOutcome> StartAsync(CancellationToken cancellationToken = default)
    {
        StartCalls++;
        IsRunning = true;
        PendingChangesCount = 0;
        return Task.FromResult(new EngineOutcome(true, "Движки подняты (тест)."));
    }

    public Task<string> StopAsync(CancellationToken cancellationToken = default)
    {
        StopCalls++;
        IsRunning = false;
        PendingChangesCount = 0;
        return Task.FromResult("Остановлено (тест).");
    }

    public Task<EngineOutcome> RestartAsync(CancellationToken cancellationToken = default)
    {
        RestartCalls++;
        IsRunning = true;
        PendingChangesCount = 0;
        return Task.FromResult(new EngineOutcome(true, "Движки перезапущены (тест)."));
    }

    public SubscriptionOverview LoadSubscriptions(AppSettings settings)
    {
        int activeCount = _subscriptions.Count(s => s.InPool);
        var summary = activeCount == 0
            ? $"{_subscriptions.Count}, в работе ни одной · ключей: 2"
            : $"{_subscriptions.Count}, в работе: {activeCount} · ключей: 2";

        return new SubscriptionOverview(
            Items: _subscriptions.ToList(),
            KeysCount: 2,
            KeysInPool: true,
            Summary: summary);
    }

    public void SetSubscriptionInPool(int index, bool inPool)
    {
        if (index < 0 || index >= _subscriptions.Count)
            return;

        _subscriptions[index] = _subscriptions[index] with { InPool = inPool };
    }

    public void SetSubscriptionUserAgent(int index, string? presetId, string? customUserAgent)
    {
        if (index < 0 || index >= _subscriptions.Count)
            return;

        _subscriptions[index] = _subscriptions[index] with
        {
            UserAgentPreset = presetId,
            CustomUserAgent = customUserAgent,
        };
    }

    public IReadOnlyList<PresetInfo> LoadPresets() => _presets;

    public IReadOnlyList<RouteItem> LoadRoutes(AppSettings settings) =>
        _profileRoutes.TryGetValue(_activeProfileId, out var routes)
            ? routes
            : Array.Empty<RouteItem>();

    public IReadOnlyList<NetworkProfileSummary> LoadProfiles(AppSettings settings)
    {
        var now = DateTime.UtcNow;
        return
        [
            new NetworkProfileSummary(
                "default",
                "Основной",
                string.Equals(_activeProfileId, "default", StringComparison.OrdinalIgnoreCase),
                "Гибрид · Universal V15 Lite",
                _profileRoutes["default"].Count,
                now),
            new NetworkProfileSummary(
                "work",
                "Рабочий",
                string.Equals(_activeProfileId, "work", StringComparison.OrdinalIgnoreCase),
                "Туннель · рабочий профиль",
                _profileRoutes["work"].Count,
                now),
        ];
    }

    public ProfileSwitchResult SwitchProfile(string profileId)
    {
        var previous = new NetworkProfileMeta(_activeProfileId, _activeProfileId == "work" ? "Рабочий" : "Основной", DateTime.UtcNow, DateTime.UtcNow);
        _activeProfileId = profileId;
        var active = new NetworkProfileMeta(_activeProfileId, _activeProfileId == "work" ? "Рабочий" : "Основной", DateTime.UtcNow, DateTime.UtcNow);

        return new ProfileSwitchResult(
            Changed: !string.Equals(previous.Id, active.Id, StringComparison.OrdinalIgnoreCase),
            Previous: previous,
            Active: active,
            PreviousSettings: Settings,
            ActiveSettings: Settings,
            PreviousRules: [],
            ActiveRules: []);
    }

    public IReadOnlyList<ThemeChoice> DiscoverThemes() => AppTheme.Discover(_themesRoot);

    public ThemeChoice ApplyTheme(string? themeId) => AppTheme.Apply(themeId, themesRoot: _themesRoot);
}

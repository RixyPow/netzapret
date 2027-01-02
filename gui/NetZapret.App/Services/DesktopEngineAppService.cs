using NetZapret.App.Theme;
using NetZapret.Core;
using NetZapret.Core.Ipc;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.App.Services;

/// <summary>
/// Штатная реализация <see cref="IEngineAppService"/> поверх библиотек ядра, подписок,
/// пресетов Zapret и супервизора NetZapret.
/// </summary>
public sealed class DesktopEngineAppService : IEngineAppService
{
    private const string CallerName = "окно Avalonia";

    public AppSettings LoadSettings() => AppSettings.Load(AppSettings.DefaultPath);

    public void SaveSettings(AppSettings settings)
    {
        settings.Save(AppSettings.DefaultPath);
        PendingChangesService.Current.NotifyChanged();
    }

    public EngineStatusSnapshot GetStatus()
    {
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        bool alive = state is not null && state.IsSupervisorAlive();
        bool running = EngineHealth.Running(state);
        bool busy = EngineControl.IsBusy;

        var phaseText = busy
            ? "Выполняется операция с движками…"
            : running
                ? "Работает"
                : alive
                    ? "Поднимается…"
                    : "Остановлено";

        var services = alive && state is not null
            ? state.Services
            : Array.Empty<ServiceState>();

        return new EngineStatusSnapshot(
            IsRunning: running,
            IsBusy: busy,
            PhaseText: phaseText,
            StartedAt: alive ? state?.StartedAt : null,
            Services: services,
            PendingChangesCount: PendingChangesService.Current.Count);
    }

    public async Task<EngineOutcome> StartAsync(CancellationToken cancellationToken = default)
    {
        var socketPath = DaemonProtocol.DefaultSocketPath;
        if (await DaemonIpcClient.IsListeningAsync(socketPath, cancellationToken).ConfigureAwait(false))
        {
            var result = await new DaemonIpcClient(socketPath)
                .StartAsync(CallerName, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return new EngineOutcome(result.Ok, result.Message);
        }

        if (OperatingSystem.IsLinux())
            return new EngineOutcome(false, $"Демон netzapretd не запущен (сокет {socketPath}). Запустите службу или tools/linux/dev-run.sh.");

        return await EngineControl.StartAsync(CallerName, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> StopAsync(CancellationToken cancellationToken = default)
    {
        var socketPath = DaemonProtocol.DefaultSocketPath;
        if (await DaemonIpcClient.IsListeningAsync(socketPath, cancellationToken).ConfigureAwait(false))
        {
            var result = await new DaemonIpcClient(socketPath)
                .StopAsync(CallerName, unloadDriver: OperatingSystem.IsLinux(), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return result.Message;
        }

        if (OperatingSystem.IsLinux())
            return $"Демон netzapretd не запущен (сокет {socketPath}).";

        return await EngineControl.StopAsync(CallerName, cancellationToken, unloadDriver: false).ConfigureAwait(false);
    }

    public async Task<EngineOutcome> RestartAsync(CancellationToken cancellationToken = default)
    {
        var socketPath = DaemonProtocol.DefaultSocketPath;
        if (await DaemonIpcClient.IsListeningAsync(socketPath, cancellationToken).ConfigureAwait(false))
        {
            var result = await new DaemonIpcClient(socketPath)
                .RestartAsync(CallerName, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return new EngineOutcome(result.Ok, result.Message);
        }

        if (OperatingSystem.IsLinux())
            return new EngineOutcome(false, $"Демон netzapretd не запущен (сокет {socketPath}). Запустите службу или tools/linux/dev-run.sh.");

        return await EngineControl.RestartAsync(CallerName, cancellationToken).ConfigureAwait(false);
    }

    public SubscriptionOverview LoadSubscriptions(AppSettings settings)
    {
        var book = SubscriptionBook.Load();
        var items = new List<SubscriptionInfo>(book.Entries.Count);

        for (int i = 0; i < book.Entries.Count; i++)
        {
            var entry = book.Entries[i];
            var displayName = string.IsNullOrWhiteSpace(entry.Name)
                ? $"Подписка {i + 1}"
                : entry.Name.Trim();

            items.Add(new SubscriptionInfo(
                i,
                displayName,
                entry.Working,
                entry.UserAgentPreset,
                entry.CustomUserAgent,
                LocalSubscriptions.IsLocal(entry.Url)));
        }

        return new SubscriptionOverview(
            Items: items,
            KeysCount: book.Keys.Count,
            KeysInPool: book.KeysInPool,
            Summary: book.Describe(settings));
    }

    public void SetSubscriptionInPool(int index, bool inPool)
    {
        var book = SubscriptionBook.Load();
        if (index < 0 || index >= book.Entries.Count)
            return;

        SubscriptionBook.SetWorking(book.Entries[index].Url, inPool);
        PendingChangesService.Current.NotifyChanged();
    }

    public void SetSubscriptionUserAgent(int index, string? presetId, string? customUserAgent)
    {
        var book = SubscriptionBook.Load();
        if (index < 0 || index >= book.Entries.Count)
            return;

        if (SubscriptionBook.SetUserAgent(book.Entries[index].Url, presetId, customUserAgent))
            PendingChangesService.Current.NotifyChanged();
    }

    public IReadOnlyList<PresetInfo> LoadPresets()
    {
        var files = ZapretPaths.PresetFiles;
        if (files.Count == 0)
            return Array.Empty<PresetInfo>();

        var reader = new PresetReader();
        var presets = reader.Read(files);

        return presets
            .Select(p => new PresetInfo(
                Name: p.Name,
                Description: p.Description,
                FileName: Path.GetFileName(p.FilePath),
                SectionCount: p.Sections.Count,
                IsFromMod: ZapretPaths.IsFromMod(p.FilePath)))
            .ToList();
    }

    public IReadOnlyList<RouteItem> LoadRoutes(AppSettings settings)
    {
        var items = new List<RouteItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static string MakeKey(MatchKind match, string value) =>
            match + "|" + value.Trim().Replace('\\', '/');

        try
        {
            var userFile = UserRulesFile.Load(UserRulesFile.DefaultPath);
            foreach (var entry in userFile.Entries)
            {
                if (seen.Add(MakeKey(entry.Match, entry.Value)))
                {
                    items.Add(new RouteItem(
                        Match: entry.Match,
                        Value: entry.Value,
                        Mode: entry.Mode,
                        Source: RuleSource.User,
                        Enabled: entry.Enabled,
                        Off: entry.Off,
                        Recipe: entry.Recipe,
                        Dns: entry.Dns));
                }
            }
        }
        catch (Exception)
        {
            // Ошибка чтения пользовательского файла не должна ломать просмотр базовых правил.
        }

        try
        {
            if (File.Exists(settings.RulesPath))
            {
                foreach (var rule in RuleSetLoader.LoadRawRules(settings.RulesPath))
                {
                    if (seen.Add(MakeKey(rule.Match, rule.Value)))
                    {
                        items.Add(new RouteItem(
                            Match: rule.Match,
                            Value: rule.Value,
                            Mode: rule.Mode,
                            Source: RuleSource.Base,
                            Enabled: rule.Enabled,
                            Off: rule.Off,
                            Recipe: rule.Recipe,
                            Dns: rule.Dns));
                    }
                }
            }
        }
        catch (Exception)
        {
            // Базовый rules.yaml может отсутствовать в минимальной среде разработки.
        }

        return items;
    }

    public IReadOnlyList<NetworkProfileSummary> LoadProfiles(AppSettings settings) =>
        NetworkProfileStore.ListSummaries(liveSettings: settings);

    public ProfileSwitchResult SwitchProfile(string profileId)
    {
        var result = NetworkProfileStore.Switch(profileId);
        PendingChangesService.Current.NotifyChanged();
        return result;
    }

    public IReadOnlyList<ThemeChoice> DiscoverThemes() => AppTheme.Discover();

    public ThemeChoice ApplyTheme(string? themeId) => AppTheme.Apply(themeId);
}

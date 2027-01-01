using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.ModApi;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Mods;

/// <summary>
/// Подключает подсистему модов (<see cref="ModRuntime"/> / <see cref="SupervisorModHost"/>)
/// и обработчики окна (Vanguard, уведомления, перечитывание подписок, профили)
/// к ядру <c>NetZapret.Supervisor</c>.
/// </summary>
internal sealed class GuiEngineModBridge : IEngineModBridge
{
    public static GuiEngineModBridge Instance { get; } = new();

    private static int _installed;

    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) != 0)
            return;

        SupervisorJournal.Attach();
        EngineModBridge.Current = Instance;
        EngineHostHooks.IsHostExiting = static () => App.Exiting;
        EngineHostHooks.ConfirmRestart = VanguardGuard.ConfirmRestart;
        EngineHostHooks.NotifyProblem = static (problem, immediate) =>
            ProblemOffer.Notify(problem, immediateUserAction: immediate);
        EngineHostHooks.RemindSubscriptionExpiry = SubscriptionNotices.RemindExpiry;
        EngineHostHooks.WarnMissingPinnedServer = SubscriptionNotices.WarnMissingPinnedServer;
        EngineHostHooks.ClearMissingPinnedServer = SubscriptionNotices.ClearMissingPinnedServer;
        EngineHostHooks.ScheduleDeferredSubscriptionRecheck = static deferred =>
            _ = SubscriptionRecheck.RunAsync(deferred);
        EngineHostHooks.ProfileReverted += static () =>
        {
            Views.StatusView.ClearReadCaches();
            NetworkProfilesRuntime.NotifyChanged();
        };
    }

    public bool SafeMode => ModRuntime.Current.SafeMode;

    public string? LastStagedServicesSha256 => ModRuntime.Current.LastStagedServicesSha256;

    public IReadOnlyList<EngineModTunnelExit> GetTunnelExits() =>
        ToEngineExits(ModRuntime.Current.GetTunnelExits());

    public bool IsProtocolIncludedInAutoPick(string scheme) =>
        ModRuntime.Current.IsProtocolIncludedInAutoPick(scheme);

    public void PrepareActiveProtocolKeys(IReadOnlyDictionary<string, IReadOnlyList<EngineModActiveKey>> activeByScheme)
    {
        var mapped = new Dictionary<string, IReadOnlyList<ModActiveKey>>(activeByScheme.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (scheme, keys) in activeByScheme)
        {
            mapped[scheme] = keys
                .Select(k => new ModActiveKey(k.Tag, k.RawKey, k.LocalPort, k.LocalUsername, k.LocalPassword))
                .ToList();
        }

        ModRuntime.Current.PrepareActiveProtocolKeys(mapped);
    }

    public void PrepareActiveDnsResolver(string? activeFullId) =>
        ModRuntime.Current.PrepareActiveDnsResolver(activeFullId);

    public string ApplySingBoxHooks(string json, OperatingMode mode, bool dnsOnly) =>
        ModRuntime.Current.ApplySingBoxHooks(json, mode, dnsOnly);

    public ISupervisorModSession CreateSupervisorSession() =>
        new SupervisorModSessionAdapter(new SupervisorModHost());

    internal static IReadOnlyList<EngineModTunnelExit> ToEngineExits(IReadOnlyList<ModTunnelExit> exits)
    {
        if (exits.Count == 0)
            return [];

        var list = new List<EngineModTunnelExit>(exits.Count);
        foreach (var e in exits)
            list.Add(ToEngineExit(e));
        return list;
    }

    internal static EngineModTunnelExit ToEngineExit(ModTunnelExit exit) => new()
    {
        Tag = exit.Tag,
        Name = exit.Name,
        Host = exit.Host,
        Port = exit.Port,
        Username = exit.Username,
        Password = exit.Password,
        PreferByDefault = exit.PreferByDefault,
        BypassProcessNames = exit.BypassProcessNames,
        BypassHosts = exit.BypassHosts,
    };

    private sealed class SupervisorModSessionAdapter(SupervisorModHost inner) : ISupervisorModSession
    {
        public void Load(bool noMods) => inner.Load(noMods);
        public IReadOnlyList<SupervisedService> CreateServices(bool noMods) => inner.CreateServices(noMods);
        public void ConfigureWinws(IList<string> arguments, string presetName, string zapretRoot) =>
            inner.ConfigureWinws(arguments, presetName, zapretRoot);
        public void StartBackground(CancellationToken cancellationToken) => inner.StartBackground(cancellationToken);
        public Task StopBackgroundAsync(TimeSpan timeout) => inner.StopBackgroundAsync(timeout);
    }
}

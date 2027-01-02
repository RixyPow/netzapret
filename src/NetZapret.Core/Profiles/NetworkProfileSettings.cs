using NetZapret.Core.Rules;

namespace NetZapret.Core.Profiles;

/// <summary>
/// Срез сетевых настроек <see cref="AppSettings"/>, сохраняемый внутри профиля сети
/// (полный сетевой профиль: режим, десинк, DNS, маршруты/папки, параметры VPN и TG Proxy).
/// </summary>
/// <remarks>
/// <para>
/// Сознательно <b>не содержит</b> секретов и общих настроек программы:
/// ссылок подписок (<see cref="AppSettings.SubscriptionUrl"/>), отдельных ключей
/// (<see cref="AppSettings.KeysEnabled"/>), секрета TG Proxy (<see cref="AppSettings.TelegramProxySecret"/>),
/// пулов подписок (<see cref="AppSettings.Pools"/>), системного DNS адаптеров Windows
/// (<see cref="AppSettings.AdapterDns"/>), темы, шрифта, масштаба, окна, уведомлений,
/// обновлений и флагов разовых миграций.
/// </para>
/// <para>
/// При переключении профиля эти общие поля всегда сохраняются из текущего
/// <c>config/netzapret.json</c>.
/// </para>
/// </remarks>
public sealed record NetworkProfileSettings
{
    // --- Режим работы ---
    public OperatingMode Mode { get; init; } = OperatingMode.Selective;
    public bool? DesyncEnabled { get; init; }
    public bool? TunnelEnabled { get; init; }
    public bool? IgnoreExclusions { get; init; }

    // --- Десинк ---
    public string? PresetName { get; init; } = AppSettings.DefaultPresetName;
    public DesyncEngineMode DesyncEngine { get; init; } = DesyncEngineMode.Preset;
    public bool OrchestraGameUdp { get; init; }
    public bool OrchestraDirectBypass { get; init; } = true;
    public bool OrchestraWindowRestore { get; init; } = true;
    public bool OrchestraPinMediaUdp { get; init; } = true;
    public IReadOnlyList<string>? OrchestraTorrentApps { get; init; }
    public int OrchestraLockSuccesses { get; init; } = OrchestraDefaults.DefaultLockSuccesses;
    public int OrchestraUnlockFails { get; init; } = OrchestraDefaults.DefaultUnlockFails;
    public OrchestraProgramsMode OrchestraProgramsMode { get; init; } = OrchestraProgramsMode.All;
    public IReadOnlyList<string>? OrchestraPrograms { get; init; }
    public bool OrchestraRedirectClosedIps { get; init; } = true;
    public bool GameFilter { get; init; }
    public CaptureWidth Capture { get; init; }
    public bool OptimizeWinws { get; init; } = true;
    public IReadOnlyList<FakeSwap> FakeSwaps { get; init; } = [];
    public YoutubeTune? Youtube { get; init; }
    public DiscordTune? Discord { get; init; }

    // --- DNS ---
    public DnsRoute DnsVia { get; init; } = DnsRoute.Auto;
    public DnsMode? DnsMode { get; init; }
    public bool? DnsEngineInDesync { get; init; }
    public string DnsServer { get; init; } = AppSettings.GoogleDns;
    public string? DirectDnsServer { get; init; }
    public string? TunnelDnsServer { get; init; }
    public string? SpareDnsServer { get; init; }
    public DesyncDnsRoute DesyncDnsVia { get; init; } = DesyncDnsRoute.Direct;
    public bool AllowPlaintextTcpFallback { get; init; }
    public bool AutoDesyncDirectDoh { get; init; } = true;
    public bool UseRouterForLocalZones { get; init; } = true;
    public bool IgnoreRouteDns { get; init; }
    public IReadOnlyList<DnsProfile> DnsProfiles { get; init; } = [];
    public bool UseRouterDns { get; init; }
    public string RouterDnsAddress { get; init; } = "192.168.1.1";
    public string? DnsCrypt { get; init; }
    public string? ModDns { get; init; }
    public bool DnsLeakGuard { get; init; } = true;
    public bool DnsAuto { get; init; }

    // --- Маршруты, папки и обучение адресов ---
    public bool OfferDiscordRestart { get; init; }
    public bool LearnDiscordVoice { get; init; } = true;
    public bool LearnRobloxServers { get; init; } = true;
    public bool LearnArcRaidersServers { get; init; } = true;
    public IReadOnlyList<ProgramRoute> ProgramRoutes { get; init; } = [];
    public IReadOnlyDictionary<string, string> RouteFolders { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> RouteOrder { get; init; } = [];
    public IReadOnlyList<string> MadeFolders { get; init; } = [];
    public IReadOnlyDictionary<string, string> FolderLabels { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> TunnelBypassPrograms { get; init; } = [];

    // --- VPN и туннель (без секретов подписок и ключей) ---
    public string? PreferredServer { get; init; }
    public bool WarpEnabled { get; init; }
    public bool LocalProxyOn { get; init; }
    public int LocalProxyPort { get; init; } = LocalProxy.DefaultPort;
    public bool LocalProxyLan { get; init; }
    public string? LocalProxyPool { get; init; }
    public bool HybridProxyOnly { get; init; }
    public bool KillSwitch { get; init; }
    public bool HideVpnFromRussianApps { get; init; }
    public bool ForeignExitsOnly { get; init; } = true;
    public bool StableFirst { get; init; } = true;
    public bool BypassWhenTunnelDead { get; init; } = true;
    public bool ReplaceSilentServer { get; init; }
    public bool VerifyTraffic { get; init; }
    public bool RefreshSubscriptionWhenNoLiveExits { get; init; }
    public int ExitCheckSeconds { get; init; } = 30;
    public int FullCheckMinutes { get; init; } = 5;
    public int AutoPickPerEntry { get; init; } = 2;
    public IReadOnlyList<string> AutoPickExcluded { get; init; } = [];
    public string? PingUrl { get; init; }
    public int PingTimeoutSeconds { get; init; } = 5;
    public TlsFragment TlsFragment { get; init; }
    public bool TunnelServerDesync { get; init; }
    public string? TunnelServerDesyncRecipe { get; init; }
    public TunStack TunStack { get; init; } = TunStack.Gvisor;
    public TunnelIpv6Mode TunnelIpv6 { get; init; } = TunnelIpv6Mode.Auto;
    public bool FakeIpInFullTunnel { get; init; } = true;
    public bool FakeIpMemory { get; init; } = true;
    public bool RealityMlkem { get; init; }
    public bool RealityMlkemAuto { get; init; } = true;
    public bool? SelectiveRouting { get; init; }
    public bool DeadPoolToDefault { get; init; } = true;

    // --- TG Proxy (без TelegramProxySecret) ---
    public bool TelegramProxy { get; init; }
    public int TelegramProxyPort { get; init; } = TgWsProxy.DefaultPort;
    public bool TelegramProxyAlways { get; init; }
    public bool TelegramProxyLan { get; init; }
    public bool TelegramProxySocks { get; init; }
    public int TelegramProxySocksPort { get; init; } = TgWsProxy.DefaultSocksPort;
    public bool TelegramProxyAuto { get; init; } = true;
    public bool TelegramProxyDirect { get; init; }
    public bool TelegramProxyDirectOther { get; init; }
    public int TelegramProxyCfTimeout { get; init; } = TgWsProxy.DefaultCfConnectTimeout;
    public TgCfTlsMode TelegramProxyCfTls { get; init; } = TgCfTlsMode.Tls;
    public string? TelegramProxyWorkerDomains { get; init; }

    /// <summary>Чистые заводские сетевые настройки для нового пустого профиля.</summary>
    public static NetworkProfileSettings Default => FromSettings(AppSettings.Fresh);

    /// <summary>Снимает сетевой срез из текущих настроек <see cref="AppSettings"/>.</summary>
    public static NetworkProfileSettings FromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return new NetworkProfileSettings
        {
            Mode = settings.Engines.Mode,
            DesyncEnabled = settings.DesyncEnabled,
            TunnelEnabled = settings.TunnelEnabled,
            IgnoreExclusions = settings.IgnoreExclusions,

            PresetName = settings.PresetName,
            DesyncEngine = settings.DesyncEngine,
            OrchestraGameUdp = settings.OrchestraGameUdp,
            OrchestraDirectBypass = settings.OrchestraDirectBypass,
            OrchestraWindowRestore = settings.OrchestraWindowRestore,
            OrchestraPinMediaUdp = settings.OrchestraPinMediaUdp,
            OrchestraTorrentApps = settings.OrchestraTorrentApps?.ToList(),
            OrchestraLockSuccesses = OrchestraDefaults.ClampLockSuccesses(settings.OrchestraLockSuccesses),
            OrchestraUnlockFails = OrchestraDefaults.ClampUnlockFails(settings.OrchestraUnlockFails),
            OrchestraProgramsMode = settings.OrchestraProgramsMode,
            OrchestraPrograms = settings.OrchestraPrograms?.ToList(),
            OrchestraRedirectClosedIps = settings.OrchestraRedirectClosedIps,
            GameFilter = settings.GameFilter,
            Capture = settings.Capture,
            OptimizeWinws = settings.OptimizeWinws,
            FakeSwaps = (settings.FakeSwaps ?? []).ToList(),
            Youtube = settings.Youtube,
            Discord = settings.Discord,

            DnsVia = settings.DnsVia,
            DnsMode = settings.DnsMode,
            DnsEngineInDesync = settings.DnsEngineInDesync,
            DnsServer = settings.DnsServer,
            DirectDnsServer = settings.DirectDnsServer,
            TunnelDnsServer = settings.TunnelDnsServer,
            SpareDnsServer = settings.SpareDnsServer,
            DesyncDnsVia = settings.DesyncDnsVia,
            AllowPlaintextTcpFallback = settings.AllowPlaintextTcpFallback,
            AutoDesyncDirectDoh = settings.AutoDesyncDirectDoh,
            UseRouterForLocalZones = settings.UseRouterForLocalZones,
            IgnoreRouteDns = settings.IgnoreRouteDns,
            DnsProfiles = (settings.DnsProfiles ?? []).ToList(),
            UseRouterDns = settings.UseRouterDns,
            RouterDnsAddress = settings.RouterDnsAddress,
            DnsCrypt = settings.DnsCrypt,
            ModDns = settings.ModDns,
            DnsLeakGuard = settings.DnsLeakGuard,
            DnsAuto = settings.DnsAuto,

            OfferDiscordRestart = settings.OfferDiscordRestart,
            LearnDiscordVoice = settings.LearnDiscordVoice,
            LearnRobloxServers = settings.LearnRobloxServers,
            LearnArcRaidersServers = settings.LearnArcRaidersServers,
            ProgramRoutes = (settings.ProgramRoutes ?? []).ToList(),
            RouteFolders = new Dictionary<string, string>(settings.RouteFolders ?? new Dictionary<string, string>()),
            RouteOrder = (settings.RouteOrder ?? []).ToList(),
            MadeFolders = (settings.MadeFolders ?? []).ToList(),
            FolderLabels = new Dictionary<string, string>(settings.FolderLabels ?? new Dictionary<string, string>()),
            TunnelBypassPrograms = (settings.TunnelBypassPrograms ?? []).ToList(),

            PreferredServer = settings.PreferredServer,
            WarpEnabled = settings.WarpEnabled,
            LocalProxyOn = settings.LocalProxyOn,
            LocalProxyPort = settings.LocalProxyPort,
            LocalProxyLan = settings.LocalProxyLan,
            LocalProxyPool = settings.LocalProxyPool,
            HybridProxyOnly = settings.HybridProxyOnly,
            KillSwitch = settings.KillSwitch,
            HideVpnFromRussianApps = settings.HideVpnFromRussianApps,
            ForeignExitsOnly = settings.ForeignExitsOnly,
            StableFirst = settings.StableFirst,
            BypassWhenTunnelDead = settings.BypassWhenTunnelDead,
            ReplaceSilentServer = settings.ReplaceSilentServer,
            VerifyTraffic = settings.VerifyTraffic,
            RefreshSubscriptionWhenNoLiveExits = settings.RefreshSubscriptionWhenNoLiveExits,
            ExitCheckSeconds = settings.ExitCheckSeconds,
            FullCheckMinutes = settings.FullCheckMinutes,
            AutoPickPerEntry = settings.AutoPickPerEntry,
            AutoPickExcluded = (settings.AutoPickExcluded ?? []).ToList(),
            PingUrl = settings.PingUrl,
            PingTimeoutSeconds = settings.PingTimeoutSeconds,
            TlsFragment = settings.TlsFragment,
            TunnelServerDesync = settings.TunnelServerDesync,
            TunnelServerDesyncRecipe = settings.TunnelServerDesyncRecipe,
            TunStack = settings.TunStack,
            TunnelIpv6 = settings.TunnelIpv6,
            FakeIpInFullTunnel = settings.FakeIpInFullTunnel,
            FakeIpMemory = settings.FakeIpMemory,
            RealityMlkem = settings.RealityMlkem,
            RealityMlkemAuto = settings.RealityMlkemAuto,
            SelectiveRouting = settings.SelectiveRouting,
            DeadPoolToDefault = settings.DeadPoolToDefault,

            TelegramProxy = settings.TelegramProxy,
            TelegramProxyPort = settings.TelegramProxyPort,
            TelegramProxyAlways = settings.TelegramProxyAlways,
            TelegramProxyLan = settings.TelegramProxyLan,
            TelegramProxySocks = settings.TelegramProxySocks,
            TelegramProxySocksPort = settings.TelegramProxySocksPort,
            TelegramProxyAuto = settings.TelegramProxyAuto,
            TelegramProxyDirect = settings.TelegramProxyDirect,
            TelegramProxyDirectOther = settings.TelegramProxyDirectOther,
            TelegramProxyCfTimeout = settings.TelegramProxyCfTimeout,
            TelegramProxyCfTls = settings.TelegramProxyCfTls,
            TelegramProxyWorkerDomains = settings.TelegramProxyWorkerDomains,
        };
    }

    /// <summary>Приводит прочитанные из файла поля к безопасному виду (без null-коллекций и битых портов).</summary>
    public NetworkProfileSettings Normalize()
    {
        var validProfiles = new List<DnsProfile>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var profile in DnsProfiles ?? [])
        {
            if (profile is not null && Core.DnsProfiles.TryNormalize(profile, out var clean, out _)
                && clean is not null && seenIds.Add(clean.Id))
            {
                validProfiles.Add(clean);
            }
        }

        var dns = string.IsNullOrWhiteSpace(DnsServer) || DnsServer.Trim() is "8.8.8.8" or AppSettings.MullvadDns
            ? AppSettings.GoogleDns
            : DnsServer.Trim();

        static string? CleanOptDns(string? value) =>
            string.IsNullOrWhiteSpace(value) || value.Trim() == AppSettings.MullvadDns
                ? null
                : value.Trim() is "8.8.8.8" ? AppSettings.GoogleDns : value.Trim();

        static int ClampPort(int port, int fallback) => port is >= 1 and <= 65535 ? port : fallback;

        bool mlkem = RealityMlkem;
        bool mlkemAuto = mlkem ? false : RealityMlkemAuto;

        return this with
        {
            PresetName = string.IsNullOrWhiteSpace(PresetName) ? null : PresetName.Trim(),
            OrchestraTorrentApps = OrchestraTorrentApps is null
                ? null
                : OrchestraDefaults.EffectiveTorrentApps(OrchestraTorrentApps).ToList(),
            OrchestraLockSuccesses = OrchestraDefaults.ClampLockSuccesses(OrchestraLockSuccesses),
            OrchestraUnlockFails = OrchestraDefaults.ClampUnlockFails(OrchestraUnlockFails),
            OrchestraPrograms = OrchestraPrograms is null
                ? null
                : OrchestraDefaults.NormalizeProgramNames(OrchestraPrograms).ToList(),
            FakeSwaps = (FakeSwaps ?? []).Where(s => s is not null).ToList(),
            DnsServer = dns,
            DirectDnsServer = CleanOptDns(DirectDnsServer),
            TunnelDnsServer = CleanOptDns(TunnelDnsServer),
            SpareDnsServer = CleanOptDns(SpareDnsServer),
            RouterDnsAddress = string.IsNullOrWhiteSpace(RouterDnsAddress) ? "192.168.1.1" : RouterDnsAddress.Trim(),
            DnsCrypt = string.IsNullOrWhiteSpace(DnsCrypt) ? null : DnsCrypt.Trim(),
            ModDns = string.IsNullOrWhiteSpace(ModDns) ? null : ModDns.Trim(),
            DnsProfiles = validProfiles,

            ProgramRoutes = (ProgramRoutes ?? []).Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Program)).ToList(),
            RouteFolders = new Dictionary<string, string>(RouteFolders ?? new Dictionary<string, string>()),
            RouteOrder = (RouteOrder ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).ToList(),
            MadeFolders = (MadeFolders ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            FolderLabels = new Dictionary<string, string>(FolderLabels ?? new Dictionary<string, string>()),
            TunnelBypassPrograms = (TunnelBypassPrograms ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),

            PreferredServer = PreferredServer is null ? null : ServerDescription.Strip(PreferredServer),
            LocalProxyPort = ClampPort(LocalProxyPort, LocalProxy.DefaultPort),
            LocalProxyPool = string.IsNullOrWhiteSpace(LocalProxyPool) ? null : LocalProxyPool.Trim(),
            ExitCheckSeconds = Math.Clamp(ExitCheckSeconds, 0, 3600),
            FullCheckMinutes = Math.Clamp(FullCheckMinutes, 1, 1440),
            AutoPickPerEntry = Math.Clamp(AutoPickPerEntry, 0, 100),
            AutoPickExcluded = (AutoPickExcluded ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(ServerDescription.Strip)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            PingUrl = string.IsNullOrWhiteSpace(PingUrl) ? null : PingUrl.Trim(),
            PingTimeoutSeconds = Math.Clamp(PingTimeoutSeconds, 1, 60),
            TunnelServerDesyncRecipe = string.IsNullOrWhiteSpace(TunnelServerDesyncRecipe) ? null : TunnelServerDesyncRecipe.Trim(),
            RealityMlkem = mlkem,
            RealityMlkemAuto = mlkemAuto,

            TelegramProxyPort = ClampPort(TelegramProxyPort, TgWsProxy.DefaultPort),
            TelegramProxySocksPort = ClampPort(TelegramProxySocksPort, TgWsProxy.DefaultSocksPort),
            TelegramProxyCfTimeout = Math.Clamp(TelegramProxyCfTimeout, 1, 120),
            TelegramProxyWorkerDomains = string.IsNullOrWhiteSpace(TelegramProxyWorkerDomains) ? null : TelegramProxyWorkerDomains.Trim(),
        };
    }

    /// <summary>
    /// Накладывает сетевой срез профиля на текущие <paramref name="target"/>,
    /// не трогая секреты подписок, ключи, пулы, системный DNS адаптеров, оформление и окно.
    /// </summary>
    public AppSettings ApplyTo(AppSettings target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var norm = Normalize();
        var merged = target with
        {
            Mode = norm.Mode,
            DesyncEnabled = norm.DesyncEnabled,
            TunnelEnabled = norm.TunnelEnabled,
            IgnoreExclusions = norm.IgnoreExclusions,

            PresetName = norm.PresetName,
            DesyncEngine = norm.DesyncEngine,
            OrchestraGameUdp = norm.OrchestraGameUdp,
            OrchestraDirectBypass = norm.OrchestraDirectBypass,
            OrchestraWindowRestore = norm.OrchestraWindowRestore,
            OrchestraPinMediaUdp = norm.OrchestraPinMediaUdp,
            OrchestraTorrentApps = norm.OrchestraTorrentApps?.ToList(),
            OrchestraLockSuccesses = norm.OrchestraLockSuccesses,
            OrchestraUnlockFails = norm.OrchestraUnlockFails,
            OrchestraProgramsMode = norm.OrchestraProgramsMode,
            OrchestraPrograms = norm.OrchestraPrograms?.ToList(),
            OrchestraRedirectClosedIps = norm.OrchestraRedirectClosedIps,
            GameFilter = norm.GameFilter,
            Capture = norm.Capture,
            OptimizeWinws = norm.OptimizeWinws,
            FakeSwaps = norm.FakeSwaps.ToList(),
            Youtube = norm.Youtube,
            Discord = norm.Discord,

            DnsVia = norm.DnsVia,
            DnsMode = norm.DnsMode,
            DnsEngineInDesync = norm.DnsEngineInDesync,
            DnsServer = norm.DnsServer,
            DirectDnsServer = norm.DirectDnsServer,
            TunnelDnsServer = norm.TunnelDnsServer,
            SpareDnsServer = norm.SpareDnsServer,
            DesyncDnsVia = norm.DesyncDnsVia,
            AllowPlaintextTcpFallback = norm.AllowPlaintextTcpFallback,
            AutoDesyncDirectDoh = norm.AutoDesyncDirectDoh,
            UseRouterForLocalZones = norm.UseRouterForLocalZones,
            IgnoreRouteDns = norm.IgnoreRouteDns,
            DnsProfiles = norm.DnsProfiles.ToList(),
            UseRouterDns = norm.UseRouterDns,
            RouterDnsAddress = norm.RouterDnsAddress,
            DnsCrypt = norm.DnsCrypt,
            ModDns = norm.ModDns,
            DnsLeakGuard = norm.DnsLeakGuard,
            DnsAuto = norm.DnsAuto,

            OfferDiscordRestart = norm.OfferDiscordRestart,
            LearnDiscordVoice = norm.LearnDiscordVoice,
            LearnRobloxServers = norm.LearnRobloxServers,
            LearnArcRaidersServers = norm.LearnArcRaidersServers,
            ProgramRoutes = norm.ProgramRoutes.ToList(),
            RouteFolders = new Dictionary<string, string>(norm.RouteFolders),
            RouteOrder = norm.RouteOrder.ToList(),
            MadeFolders = norm.MadeFolders.ToList(),
            FolderLabels = new Dictionary<string, string>(norm.FolderLabels),
            TunnelBypassPrograms = norm.TunnelBypassPrograms.ToList(),

            PreferredServer = norm.PreferredServer,
            WarpEnabled = norm.WarpEnabled,
            LocalProxyOn = norm.LocalProxyOn,
            LocalProxyPort = norm.LocalProxyPort,
            LocalProxyLan = norm.LocalProxyLan,
            LocalProxyPool = norm.LocalProxyPool,
            // Если профиль включает локальный прокси или Kill switch, а карточка была скрыта — показываем её,
            // иначе LocalProxyActive останется false и включённая в профиле опция тихо не заработает.
            LocalProxyCard = norm.LocalProxyOn && target.LocalProxyCard == false ? true : target.LocalProxyCard,
            KillSwitchCard = norm.KillSwitch && target.KillSwitchCard == false ? true : target.KillSwitchCard,
            HybridProxyOnly = norm.HybridProxyOnly,
            KillSwitch = norm.KillSwitch,
            HideVpnFromRussianApps = norm.HideVpnFromRussianApps,
            ForeignExitsOnly = norm.ForeignExitsOnly,
            StableFirst = norm.StableFirst,
            BypassWhenTunnelDead = norm.BypassWhenTunnelDead,
            ReplaceSilentServer = norm.ReplaceSilentServer,
            VerifyTraffic = norm.VerifyTraffic,
            RefreshSubscriptionWhenNoLiveExits = norm.RefreshSubscriptionWhenNoLiveExits,
            ExitCheckSeconds = norm.ExitCheckSeconds,
            FullCheckMinutes = norm.FullCheckMinutes,
            AutoPickPerEntry = norm.AutoPickPerEntry,
            AutoPickExcluded = norm.AutoPickExcluded.ToList(),
            PingUrl = norm.PingUrl,
            PingTimeoutSeconds = norm.PingTimeoutSeconds,
            TlsFragment = norm.TlsFragment,
            TunnelServerDesync = norm.TunnelServerDesync,
            TunnelServerDesyncRecipe = norm.TunnelServerDesyncRecipe,
            TunStack = norm.TunStack,
            TunnelIpv6 = norm.TunnelIpv6,
            FakeIpInFullTunnel = norm.FakeIpInFullTunnel,
            FakeIpMemory = norm.FakeIpMemory,
            RealityMlkem = norm.RealityMlkem,
            RealityMlkemAuto = norm.RealityMlkemAuto,
            SelectiveRouting = norm.SelectiveRouting,
            DeadPoolToDefault = norm.DeadPoolToDefault,

            TelegramProxy = norm.TelegramProxy,
            TelegramProxyPort = norm.TelegramProxyPort,
            TelegramProxyAlways = norm.TelegramProxyAlways,
            TelegramProxyLan = norm.TelegramProxyLan,
            TelegramProxySocks = norm.TelegramProxySocks,
            TelegramProxySocksPort = norm.TelegramProxySocksPort,
            TelegramProxyAuto = norm.TelegramProxyAuto,
            TelegramProxyDirect = norm.TelegramProxyDirect,
            TelegramProxyDirectOther = norm.TelegramProxyDirectOther,
            TelegramProxyCfTimeout = norm.TelegramProxyCfTimeout,
            TelegramProxyCfTls = norm.TelegramProxyCfTls,
            TelegramProxyWorkerDomains = norm.TelegramProxyWorkerDomains,
        };

        // Синхронизируем Mode с выключателями, как при штатном AppSettings.Load.
        return merged with { Mode = merged.Engines.Mode };
    }

    /// <summary>Краткая однострочная сводка содержимого профиля для подсказок и диалогов.</summary>
    public string Describe(int rulesCount)
    {
        var probe = ApplyTo(AppSettings.Fresh);
        var parts = new List<string>(5);

        var mode = WorkModes.Of(probe.Engines) is { } wm
            ? WorkModes.Name(wm) + (probe.Engines.Tunnel && probe.Engines.IgnoreExclusions ? " (без искл.)" : string.Empty)
            : "выкл.";
        parts.Add(mode);

        if (probe.Engines.DesyncRuns)
        {
            if (probe.OrchestraActive)
                parts.Add("Оркестратор");
            else if (!string.IsNullOrWhiteSpace(probe.PresetName))
                parts.Add(probe.PresetName);
        }

        if (probe.WarpEnabled)
            parts.Add("WARP");
        else if (!string.IsNullOrWhiteSpace(probe.PreferredServer))
            parts.Add(probe.PreferredServer);

        if (probe.UseRouterDns)
            parts.Add("DNS роутера");
        else if (probe.DnsCryptActive is { } crypt)
            parts.Add(Core.DnsCrypt.Describe(crypt).Title);
        else
            parts.Add("DNS: " + DnsModes.ShortWord(probe.EffectiveDnsMode));

        parts.Add(Ru.Count(rulesCount, "маршрут", "маршрута", "маршрутов"));
        return string.Join(" · ", parts);
    }
}

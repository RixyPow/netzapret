using System.Globalization;
using NetZapret.Core.Profiles;
using NetZapret.Core.Rules;

namespace NetZapret.Core.PendingChanges;

/// <summary>
/// Поштучное сравнение и откат неприменённых изменений между <c>runningConfig</c> и <c>pendingConfig</c>.
/// </summary>
/// <remarks>
/// Отслеживает только поля <see cref="AppSettings"/> и правила <see cref="UserRuleEntry"/>,
/// влияющие на работу движков. Настройки оформления, масштаба, поведения окна и UI-раскладки
/// намеренно исключены из diff и не затрагиваются при <see cref="RevertAll"/>.
/// </remarks>
public static partial class PendingChangesDiff
{
    public const string CategoryProfile = "Профиль";
    public const string CategoryMode = "Режим";
    public const string CategoryDns = "DNS";
    public const string CategorySplitDns = "Split-DNS";
    public const string CategoryDesync = "Десинк";
    public const string CategoryRoutes = "Маршруты";
    public const string CategoryVpn = "VPN и туннель";
    public const string CategoryTgProxy = "TG Proxy";
    public const string CategoryMods = "Моды";
    public const string CategoryHosts = "Файл hosts";
    public const string CategoryLogs = "Журнал";
    public const string CategoryOther = "Прочее";

    public const string ActiveProfileKey = "profile.active";

    private static readonly string[] CategoryOrder =
    [
        CategoryProfile,
        CategoryMode,
        CategoryDns,
        CategorySplitDns,
        CategoryDesync,
        CategoryRoutes,
        CategoryVpn,
        CategoryTgProxy,
        CategoryMods,
        CategoryHosts,
        CategoryLogs,
        CategoryOther,
    ];

    /// <summary>Вычисляет список всех неприменённых изменений между базовым и текущим снимком.</summary>
    /// <param name="formatDns">Опциональное преобразование адреса DNS (например <c>1.1.1.1 → Cloudflare</c>).</param>
    public static IReadOnlyList<PendingChange> Compute(
        ConfigSnapshot baseline,
        ConfigSnapshot pending,
        Func<string, string>? formatDns = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(pending);

        var items = new List<PendingChange>();
        var a = baseline.Settings;
        var b = pending.Settings;

        string DnsLabel(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "авто";

            var trimmed = value.Trim();
            if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
                return "отключён";

            return formatDns?.Invoke(trimmed) ?? trimmed;
        }

        // --- Профиль сети ---
        // null и "default" означают один и тот же базовый профиль до/после создания папки профилей.
        if (baseline.ActiveProfileId is not null || pending.ActiveProfileId is not null)
        {
            var baseProfileId = baseline.ActiveProfileId ?? NetworkProfileStore.DefaultId;
            var pendProfileId = pending.ActiveProfileId ?? NetworkProfileStore.DefaultId;

            if (!Eq(baseProfileId, pendProfileId))
            {
                items.Add(new PendingChange(
                    ActiveProfileKey,
                    CategoryProfile,
                    "Профиль сети",
                    baseline.ActiveProfileName ?? NetworkProfileStore.DefaultName,
                    pending.ActiveProfileName ?? NetworkProfileStore.DefaultName));
            }
        }

        // --- Режим ---
        if (a.Engines != b.Engines)
        {
            items.Add(new PendingChange(
                "mode.engines",
                CategoryMode,
                "Режим работы",
                FormatMode(a),
                FormatMode(b)));
        }

        // --- DNS ---
        if (a.EffectiveDnsMode != b.EffectiveDnsMode)
        {
            items.Add(new PendingChange(
                "dns.mode",
                CategoryDns,
                "Режим DNS",
                DnsModes.ShortWord(a.EffectiveDnsMode),
                DnsModes.ShortWord(b.EffectiveDnsMode)));
        }

        if (!Eq(a.DnsServer, b.DnsServer))
        {
            items.Add(new PendingChange(
                "dns.server",
                CategoryDns,
                "Основной DNS",
                DnsLabel(a.DnsServer),
                DnsLabel(b.DnsServer)));
        }

        if (!Eq(a.SpareDnsServer, b.SpareDnsServer))
        {
            items.Add(new PendingChange(
                "dns.spare",
                CategoryDns,
                "Запасной DNS",
                DnsLabel(a.SpareDnsServer),
                DnsLabel(b.SpareDnsServer)));
        }

        if (a.UseRouterDns != b.UseRouterDns || (b.UseRouterDns && !Eq(a.RouterDnsAddress, b.RouterDnsAddress)))
        {
            items.Add(new PendingChange(
                "dns.router",
                CategoryDns,
                "DNS роутера",
                a.UseRouterDns ? (string.IsNullOrWhiteSpace(a.RouterDnsAddress) ? "авто" : a.RouterDnsAddress.Trim()) : "Выкл",
                b.UseRouterDns ? (string.IsNullOrWhiteSpace(b.RouterDnsAddress) ? "авто" : b.RouterDnsAddress.Trim()) : "Выкл"));
        }

        if (!Eq(a.DnsCrypt, b.DnsCrypt))
        {
            items.Add(new PendingChange(
                "dns.dnscrypt",
                CategoryDns,
                "DNSCrypt",
                FormatDnsCrypt(a.DnsCrypt),
                FormatDnsCrypt(b.DnsCrypt)));
        }

        if (!Eq(a.ModDns, b.ModDns))
        {
            items.Add(new PendingChange(
                "dns.mod",
                CategoryDns,
                "DNS-резолвер мода",
                a.ModDns ?? "Выкл",
                b.ModDns ?? "Выкл"));
        }

        AddBool(items, "dns.leak_guard", CategoryDns, "Защита от утечки DNS", a.DnsLeakGuard, b.DnsLeakGuard);
        AddBool(items, "dns.engine_in_desync", CategoryDns, "DNS-движок в «Десинке»", a.EffectiveDnsEngineInDesync, b.EffectiveDnsEngineInDesync);
        AddBool(items, "dns.tcp_fallback", CategoryDns, "Откат на TCP:53", a.AllowPlaintextTcpFallback, b.AllowPlaintextTcpFallback);
        // DnsAuto — флаг автоподбора в UI; движки используют итоговый DnsServer, поэтому сам флаг не отслеживается.
        AddBool(items, "dns.local_zones", CategoryDns, "Локальные зоны через роутер", a.UseRouterForLocalZones, b.UseRouterForLocalZones);

        if (a.AdapterDns != b.AdapterDns)
        {
            items.Add(new PendingChange(
                "dns.adapter",
                CategoryDns,
                "DNS адаптеров Windows",
                FormatAdapterDns(a.AdapterDns),
                FormatAdapterDns(b.AdapterDns)));
        }

        if (!DnsProfilesEqual(a.DnsProfiles, b.DnsProfiles))
        {
            var (oldCount, newCount) = FormatCollectionCount(a.DnsProfiles.Count, b.DnsProfiles.Count);
            items.Add(new PendingChange(
                "dns.profiles",
                CategoryDns,
                "Профили DNS",
                oldCount,
                newCount));
        }

        // --- Split-DNS ---
        if (!Eq(a.DirectDnsServer, b.DirectDnsServer))
        {
            items.Add(new PendingChange(
                "splitdns.direct",
                CategorySplitDns,
                "Прямой DNS",
                string.IsNullOrWhiteSpace(a.DirectDnsServer) ? $"общий ({DnsLabel(a.DnsServer)})" : DnsLabel(a.DirectDnsServer),
                string.IsNullOrWhiteSpace(b.DirectDnsServer) ? $"общий ({DnsLabel(b.DnsServer)})" : DnsLabel(b.DirectDnsServer)));
        }

        if (!Eq(a.TunnelDnsServer, b.TunnelDnsServer))
        {
            items.Add(new PendingChange(
                "splitdns.tunnel",
                CategorySplitDns,
                "Туннельный DNS",
                string.IsNullOrWhiteSpace(a.TunnelDnsServer) ? $"общий ({DnsLabel(a.DnsServer)})" : DnsLabel(a.TunnelDnsServer),
                string.IsNullOrWhiteSpace(b.TunnelDnsServer) ? $"общий ({DnsLabel(b.DnsServer)})" : DnsLabel(b.TunnelDnsServer)));
        }

        if (a.DesyncDnsVia != b.DesyncDnsVia)
        {
            items.Add(new PendingChange(
                "splitdns.desync_via",
                CategorySplitDns,
                "DNS для десинка",
                DnsModes.DesyncWord(a.DesyncDnsVia),
                DnsModes.DesyncWord(b.DesyncDnsVia)));
        }

        AddBool(items, "splitdns.auto_desync_doh", CategorySplitDns, "Авто-десинк DoH", a.AutoDesyncDirectDoh, b.AutoDesyncDirectDoh);
        AddBool(items, "splitdns.ignore_route_dns", CategorySplitDns, "Игнорировать DNS в маршрутах", a.IgnoreRouteDns, b.IgnoreRouteDns);

        // --- Десинк ---
        if (a.DesyncEngine != b.DesyncEngine)
        {
            items.Add(new PendingChange(
                "desync.engine_mode",
                CategoryDesync,
                "Режим десинка",
                OrchestraDefaults.Word(a.DesyncEngine),
                OrchestraDefaults.Word(b.DesyncEngine)));
        }

        AddBool(items, "desync.orchestra_game_udp", CategoryDesync, "Оркестратор: игровой UDP/TCP", a.OrchestraGameUdp, b.OrchestraGameUdp);
        AddBool(items, "desync.orchestra_direct", CategoryDesync, "Оркестратор: прямой обход загрузок", a.OrchestraDirectBypass, b.OrchestraDirectBypass);
        AddBool(items, "desync.orchestra_window", CategoryDesync, "Оркестратор: возврат окна (wssize)", a.OrchestraWindowRestore, b.OrchestraWindowRestore);
        AddBool(items, "desync.orchestra_pin_media_udp", CategoryDesync, "Оркестратор: быстрый YouTube QUIC и Discord UDP", a.OrchestraPinMediaUdp, b.OrchestraPinMediaUdp);
        AddBool(items, "desync.orchestra_redirect", CategoryDesync, "Оркестратор: подмена закрытых IP (WN_REDIRECT)", a.OrchestraRedirectClosedIps, b.OrchestraRedirectClosedIps);

        int aLock = OrchestraDefaults.ClampLockSuccesses(a.OrchestraLockSuccesses);
        int bLock = OrchestraDefaults.ClampLockSuccesses(b.OrchestraLockSuccesses);
        int aUnlock = OrchestraDefaults.ClampUnlockFails(a.OrchestraUnlockFails);
        int bUnlock = OrchestraDefaults.ClampUnlockFails(b.OrchestraUnlockFails);
        if (aLock != bLock || aUnlock != bUnlock)
        {
            items.Add(new PendingChange(
                "desync.orchestra_rules",
                CategoryDesync,
                "Оркестратор: правила закрепления",
                $"{aLock} усп. / {aUnlock} неуд.",
                $"{bLock} усп. / {bUnlock} неуд."));
        }

        var aProgs = OrchestraDefaults.NormalizeProgramNames(a.OrchestraPrograms);
        var bProgs = OrchestraDefaults.NormalizeProgramNames(b.OrchestraPrograms);
        if (a.OrchestraProgramsMode != b.OrchestraProgramsMode || !StringSetEqual(aProgs, bProgs))
        {
            static string DescribeProgs(OrchestraProgramsMode mode, IReadOnlyList<string> list) =>
                mode == OrchestraProgramsMode.All ? "Все программы" : $"{OrchestraDefaults.ProgramsModeWord(mode)} ({list.Count})";

            items.Add(new PendingChange(
                "desync.orchestra_programs",
                CategoryDesync,
                "Оркестратор: программы",
                DescribeProgs(a.OrchestraProgramsMode, aProgs),
                DescribeProgs(b.OrchestraProgramsMode, bProgs)));
        }

        if (!Eq(a.PresetName, b.PresetName))
        {
            items.Add(new PendingChange(
                "desync.preset",
                CategoryDesync,
                "Пресет десинка",
                a.DescribePreset(),
                b.DescribePreset()));
        }

        AddBool(items, "desync.game_filter", CategoryDesync, "Game filter", a.GameFilter, b.GameFilter);
        AddBool(items, "desync.optimize", CategoryDesync, "Оптимизация winws2", a.OptimizeWinws, b.OptimizeWinws);

        if (a.Capture != b.Capture)
        {
            items.Add(new PendingChange(
                "desync.capture",
                CategoryDesync,
                "Ширина перехвата",
                FormatCapture(a.Capture),
                FormatCapture(b.Capture)));
        }

        ComputeFakeSwaps(items, a.FakeSwaps, b.FakeSwaps);

        // Автонастройки YouTube и Discord намеренно не отслеживаются в виджете:
        // их мастера и кнопки «Снять» управляют hosts-пинами и сами перезапускают движки,
        // поэтому частичный откат одного JSON-поля без пинов был бы некорректен.

        // --- Маршруты (реализация в PendingChangesDiff.Routes.cs) ---
        ComputeRouteDiffs(items, baseline, pending, formatDns);

        // --- VPN и туннель ---
        if (!Eq(a.PreferredServer, b.PreferredServer))
        {
            items.Add(new PendingChange(
                "vpn.server",
                CategoryVpn,
                "Сервер VPN",
                a.DescribeServer(),
                b.DescribeServer()));
        }

        AddBool(items, "vpn.warp", CategoryVpn, "Cloudflare WARP", a.WarpEnabled, b.WarpEnabled);
        AddBool(items, "vpn.kill_switch", CategoryVpn, "Kill switch", a.KillSwitch, b.KillSwitch);
        AddBool(items, "vpn.local_proxy", CategoryVpn, "Локальный прокси", a.LocalProxyActive, b.LocalProxyActive);

        if (a.LocalProxyPort != b.LocalProxyPort)
        {
            items.Add(new PendingChange(
                "vpn.local_proxy_port",
                CategoryVpn,
                "Порт локального прокси",
                Num(a.LocalProxyPort),
                Num(b.LocalProxyPort)));
        }

        AddBool(items, "vpn.local_proxy_lan", CategoryVpn, "Локальный прокси в LAN", a.LocalProxyLan, b.LocalProxyLan);

        if (!Eq(a.LocalProxyPool, b.LocalProxyPool))
        {
            items.Add(new PendingChange(
                "vpn.local_proxy_pool",
                CategoryVpn,
                "Пул локального прокси",
                PoolName(a.Pools, a.LocalProxyPool),
                PoolName(b.Pools, b.LocalProxyPool)));
        }

        AddBool(items, "vpn.hybrid_proxy_only", CategoryVpn, "VPN только через прокси", a.HybridProxyOnly, b.HybridProxyOnly);
        AddBool(items, "vpn.foreign_only", CategoryVpn, "Только зарубежные выходы", a.ForeignExitsOnly, b.ForeignExitsOnly);
        AddBool(items, "vpn.stable_first", CategoryVpn, "Сначала стабильные серверы", a.StableFirst, b.StableFirst);
        AddBool(items, "vpn.hide_ru", CategoryVpn, "Прятать VPN от РФ-приложений", a.HideVpnFromRussianApps, b.HideVpnFromRussianApps);
        AddBool(items, "vpn.bypass_dead", CategoryVpn, "Обход при мёртвом туннеле", a.BypassWhenTunnelDead, b.BypassWhenTunnelDead);
        AddBool(items, "vpn.replace_silent", CategoryVpn, "Подмена молчащего сервера", a.ReplaceSilentServer, b.ReplaceSilentServer);
        AddBool(items, "vpn.verify_traffic", CategoryVpn, "Проверка прохода трафика", a.VerifyTraffic, b.VerifyTraffic);
        AddBool(items, "vpn.refresh_no_live", CategoryVpn, "Обновлять подписку без выходов", a.RefreshSubscriptionWhenNoLiveExits, b.RefreshSubscriptionWhenNoLiveExits);

        if (a.ExitCheckSeconds != b.ExitCheckSeconds)
        {
            items.Add(new PendingChange(
                "vpn.exit_check",
                CategoryVpn,
                "Интервал проверки выхода",
                a.ExitCheckSeconds <= 0 ? "выкл." : $"{a.ExitCheckSeconds} с",
                b.ExitCheckSeconds <= 0 ? "выкл." : $"{b.ExitCheckSeconds} с"));
        }

        if (a.FullCheckMinutes != b.FullCheckMinutes)
        {
            items.Add(new PendingChange(
                "vpn.full_check",
                CategoryVpn,
                "Перезамер автоподбора",
                $"{a.FullCheckMinutes} мин",
                $"{b.FullCheckMinutes} мин"));
        }

        if (a.AutoPickPerEntry != b.AutoPickPerEntry)
        {
            items.Add(new PendingChange(
                "vpn.per_entry",
                CategoryVpn,
                "Серверов с одного входа",
                a.AutoPickPerEntry <= 0 ? "все" : Num(a.AutoPickPerEntry),
                b.AutoPickPerEntry <= 0 ? "все" : Num(b.AutoPickPerEntry)));
        }

        if (!Eq(a.PingUrl, b.PingUrl))
        {
            items.Add(new PendingChange(
                "vpn.ping_url",
                CategoryVpn,
                "Адрес проверки серверов",
                FormatPingUrl(a.PingUrl),
                FormatPingUrl(b.PingUrl)));
        }

        if (a.PingTimeoutSeconds != b.PingTimeoutSeconds)
        {
            items.Add(new PendingChange(
                "vpn.ping_timeout",
                CategoryVpn,
                "Таймаут замера сервера",
                $"{a.PingTimeoutSeconds} с",
                $"{b.PingTimeoutSeconds} с"));
        }

        if (a.TlsFragment != b.TlsFragment)
        {
            items.Add(new PendingChange(
                "vpn.tls_fragment",
                CategoryVpn,
                "Фрагментация TLS",
                FormatTlsFragment(a.TlsFragment),
                FormatTlsFragment(b.TlsFragment)));
        }

        if (a.TunnelServerDesync != b.TunnelServerDesync
            || (b.TunnelServerDesync && !string.Equals(a.TunnelServerDesyncRecipe ?? string.Empty, b.TunnelServerDesyncRecipe ?? string.Empty, StringComparison.OrdinalIgnoreCase)))
        {
            items.Add(new PendingChange(
                "vpn.server_desync",
                CategoryVpn,
                "Десинк для серверов VPN",
                FormatTunnelServerDesync(a.TunnelServerDesync, a.TunnelServerDesyncRecipe),
                FormatTunnelServerDesync(b.TunnelServerDesync, b.TunnelServerDesyncRecipe)));
        }

        if (a.TunStack != b.TunStack)
        {
            items.Add(new PendingChange(
                "vpn.tun_stack",
                CategoryVpn,
                "Стек TUN",
                TunStacks.ForSingBox(a.TunStack),
                TunStacks.ForSingBox(b.TunStack)));
        }

        if (a.TunnelIpv6 != b.TunnelIpv6)
        {
            items.Add(new PendingChange(
                "vpn.ipv6",
                CategoryVpn,
                "IPv6 в туннеле",
                FormatIpv6(a.TunnelIpv6),
                FormatIpv6(b.TunnelIpv6)));
        }

        AddBool(items, "vpn.fakeip_full", CategoryVpn, "FakeIP в полном туннеле", a.FakeIpInFullTunnel, b.FakeIpInFullTunnel);
        AddBool(items, "vpn.fakeip_memory", CategoryVpn, "Память FakeIP", a.FakeIpMemory, b.FakeIpMemory);

        if (a.RealityMlkem != b.RealityMlkem || a.RealityMlkemAuto != b.RealityMlkemAuto)
        {
            items.Add(new PendingChange(
                "vpn.reality_mlkem",
                CategoryVpn,
                "Постквантовый REALITY",
                FormatReality(a.RealityMlkem, a.RealityMlkemAuto),
                FormatReality(b.RealityMlkem, b.RealityMlkemAuto)));
        }

        if (!StringSetEqual(a.AutoPickExcluded, b.AutoPickExcluded))
        {
            var (oldCount, newCount) = FormatCollectionCount(a.AutoPickExcluded.Count, b.AutoPickExcluded.Count);
            items.Add(new PendingChange(
                "vpn.autopick_excluded",
                CategoryVpn,
                "Исключения автоподбора",
                oldCount,
                newCount));
        }

        AddBool(items, "vpn.selective_routing", CategoryVpn, "Selective Routing (пулы)", a.SelectiveRouting == true, b.SelectiveRouting == true);
        AddBool(items, "vpn.dead_pool_default", CategoryVpn, "Резерв пустого пула", a.DeadPoolToDefault, b.DeadPoolToDefault);
        ComputePoolDiffs(items, a.Pools, b.Pools);

        if (!string.Equals(
                ConfigSnapshot.FingerprintSecret(a.SubscriptionUrl),
                ConfigSnapshot.FingerprintSecret(b.SubscriptionUrl),
                StringComparison.Ordinal))
        {
            bool hasA = !string.IsNullOrWhiteSpace(a.SubscriptionUrl);
            bool hasB = !string.IsNullOrWhiteSpace(b.SubscriptionUrl);
            items.Add(new PendingChange(
                "vpn.subscription",
                CategoryVpn,
                "Подписка VPN",
                !hasA ? "не задана" : hasB ? "прежняя ссылка" : "задана",
                !hasB ? "убрана" : hasA ? "новая ссылка" : "задана",
                CanRevert: !ConfigSnapshot.IsRedactedSecret(a.SubscriptionUrl)));
        }

        AddBool(items, "vpn.keys_enabled", CategoryVpn, "Отдельные ключи VPN", a.KeysEnabled, b.KeysEnabled);

        // --- TG Proxy ---
        // Когда прокси выключен в обоих снимках либо в обоих работает через окно (TelegramProxyAlways),
        // его правки применяются горячо через TgWsProxyKeeper без перезапуска движков.
        if (a.TelegramProxyWithEngines || b.TelegramProxyWithEngines)
        {
            AddBool(items, "tgproxy.enabled", CategoryTgProxy, "Прокси Telegram", a.TelegramProxy, b.TelegramProxy);

            if (a.TelegramProxyPort != b.TelegramProxyPort)
            {
                items.Add(new PendingChange(
                    "tgproxy.port",
                    CategoryTgProxy,
                    "Порт TG Proxy",
                    Num(a.TelegramProxyPort),
                    Num(b.TelegramProxyPort)));
            }

            AddBool(items, "tgproxy.always", CategoryTgProxy, "TG Proxy без движков", a.TelegramProxyAlways, b.TelegramProxyAlways);
            AddBool(items, "tgproxy.lan", CategoryTgProxy, "TG Proxy в локальной сети", a.TelegramProxyLan, b.TelegramProxyLan);
            AddBool(items, "tgproxy.socks", CategoryTgProxy, "SOCKS5 в TG Proxy", a.TelegramProxySocks, b.TelegramProxySocks);

            if (a.TelegramProxySocksPort != b.TelegramProxySocksPort)
            {
                items.Add(new PendingChange(
                    "tgproxy.socks_port",
                    CategoryTgProxy,
                    "Порт SOCKS5 TG Proxy",
                    Num(a.TelegramProxySocksPort),
                    Num(b.TelegramProxySocksPort)));
            }

            AddBool(items, "tgproxy.auto", CategoryTgProxy, "Автонастройка TG Proxy", a.TelegramProxyAuto, b.TelegramProxyAuto);
            AddBool(items, "tgproxy.direct", CategoryTgProxy, "Прямой путь DC2/DC4", a.TelegramProxyDirect, b.TelegramProxyDirect);
            AddBool(items, "tgproxy.direct_other", CategoryTgProxy, "Прямой путь DC1/DC3/DC5", a.TelegramProxyDirectOther, b.TelegramProxyDirectOther);

            if (a.TelegramProxyCfTimeout != b.TelegramProxyCfTimeout)
            {
                items.Add(new PendingChange(
                    "tgproxy.cf_timeout",
                    CategoryTgProxy,
                    "Таймаут Cloudflare",
                    $"{a.TelegramProxyCfTimeout} с",
                    $"{b.TelegramProxyCfTimeout} с"));
            }

            if (a.TelegramProxyCfTls != b.TelegramProxyCfTls)
            {
                items.Add(new PendingChange(
                    "tgproxy.cf_tls",
                    CategoryTgProxy,
                    "TLS для Cloudflare",
                    TgWsProxy.DescribeCfTls(a.TelegramProxyCfTls),
                    TgWsProxy.DescribeCfTls(b.TelegramProxyCfTls)));
            }

            if (!Eq(a.TelegramProxyWorkerDomains, b.TelegramProxyWorkerDomains))
            {
                items.Add(new PendingChange(
                    "tgproxy.workers",
                    CategoryTgProxy,
                    "Свои воркеры Cloudflare",
                    string.IsNullOrWhiteSpace(a.TelegramProxyWorkerDomains) ? "общие" : a.TelegramProxyWorkerDomains.Trim(),
                    string.IsNullOrWhiteSpace(b.TelegramProxyWorkerDomains) ? "общие" : b.TelegramProxyWorkerDomains.Trim()));
            }
        }

        // --- Журнал ---
        AddBool(items, "logs.enabled", CategoryLogs, "Журнал супервизора", a.LogsEnabled, b.LogsEnabled);

        return items;
    }

    /// <summary>Группирует плоский список изменений по категориям в стабильном порядке.</summary>
    public static IReadOnlyList<PendingChangeGroup> Group(IReadOnlyList<PendingChange> changes)
    {
        if (changes.Count == 0)
            return [];

        var byCategory = new Dictionary<string, List<PendingChange>>(StringComparer.Ordinal);
        foreach (var item in changes)
        {
            if (!byCategory.TryGetValue(item.Category, out var list))
            {
                list = [];
                byCategory[item.Category] = list;
            }
            list.Add(item);
        }

        var groups = new List<PendingChangeGroup>(byCategory.Count);
        foreach (var category in CategoryOrder)
        {
            if (byCategory.Remove(category, out var list))
                groups.Add(new PendingChangeGroup(category, list));
        }

        foreach (var (category, list) in byCategory)
            groups.Add(new PendingChangeGroup(category, list));

        return groups;
    }

    /// <summary>
    /// Возвращает снимок, в котором ровно один ключ <paramref name="key"/> откатан к значению из <paramref name="baseline"/>.
    /// </summary>
    public static ConfigSnapshot RevertOne(ConfigSnapshot baseline, ConfigSnapshot current, string key)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);

        if (string.IsNullOrWhiteSpace(key))
            return current;

        if (string.Equals(key, ActiveProfileKey, StringComparison.Ordinal))
            return RevertAll(baseline, current);

        if (key.StartsWith("route:", StringComparison.Ordinal))
            return RevertRouteChange(baseline, current, key);

        if (key.StartsWith("desync.fake:", StringComparison.Ordinal))
            return current with { Settings = RevertFakeSwap(baseline.Settings, current.Settings, key) };

        if (key.StartsWith("vpn.pool:", StringComparison.Ordinal))
            return current with { Settings = RevertPool(baseline.Settings, current.Settings, key) };

        var a = baseline.Settings;
        var b = current.Settings;

        var next = key switch
        {
            "mode.engines" => b.With(a.Engines),
            "dns.mode" => b with { DnsMode = a.DnsMode, DnsVia = a.DnsVia },
            "dns.server" => b with { DnsServer = a.DnsServer },
            "dns.spare" => b with { SpareDnsServer = a.SpareDnsServer },
            "dns.router" => b with { UseRouterDns = a.UseRouterDns, RouterDnsAddress = a.RouterDnsAddress },
            "dns.dnscrypt" => b with { DnsCrypt = a.DnsCrypt },
            "dns.mod" => b with { ModDns = a.ModDns },
            "dns.leak_guard" => b with { DnsLeakGuard = a.DnsLeakGuard },
            "dns.engine_in_desync" => b with { DnsEngineInDesync = a.EffectiveDnsEngineInDesync },
            "dns.tcp_fallback" => b with { AllowPlaintextTcpFallback = a.AllowPlaintextTcpFallback },
            "dns.local_zones" => b with { UseRouterForLocalZones = a.UseRouterForLocalZones },
            "dns.adapter" => b with { AdapterDns = a.AdapterDns },
            "dns.profiles" => b with { DnsProfiles = a.DnsProfiles.ToList() },
            "splitdns.direct" => b with { DirectDnsServer = a.DirectDnsServer },
            "splitdns.tunnel" => b with { TunnelDnsServer = a.TunnelDnsServer },
            "splitdns.desync_via" => b with { DesyncDnsVia = a.DesyncDnsVia },
            "splitdns.auto_desync_doh" => b with { AutoDesyncDirectDoh = a.AutoDesyncDirectDoh },
            "splitdns.ignore_route_dns" => b with { IgnoreRouteDns = a.IgnoreRouteDns },
            "desync.engine_mode" => b with { DesyncEngine = a.DesyncEngine },
            "desync.orchestra_game_udp" => b with { OrchestraGameUdp = a.OrchestraGameUdp },
            "desync.orchestra_direct" => b with { OrchestraDirectBypass = a.OrchestraDirectBypass },
            "desync.orchestra_window" => b with { OrchestraWindowRestore = a.OrchestraWindowRestore },
            "desync.orchestra_pin_media_udp" => b with { OrchestraPinMediaUdp = a.OrchestraPinMediaUdp },
            "desync.orchestra_redirect" => b with { OrchestraRedirectClosedIps = a.OrchestraRedirectClosedIps },
            "desync.orchestra_rules" => b with { OrchestraLockSuccesses = a.OrchestraLockSuccesses, OrchestraUnlockFails = a.OrchestraUnlockFails },
            "desync.orchestra_programs" => b with { OrchestraProgramsMode = a.OrchestraProgramsMode, OrchestraPrograms = a.OrchestraPrograms?.ToList() },
            "desync.preset" => b with { PresetName = a.PresetName },
            "desync.game_filter" => b with { GameFilter = a.GameFilter },
            "desync.optimize" => b with { OptimizeWinws = a.OptimizeWinws },
            "desync.capture" => b with { Capture = a.Capture },
            "vpn.server" => b with { PreferredServer = a.PreferredServer },
            "vpn.warp" => b with { WarpEnabled = a.WarpEnabled },
            "vpn.kill_switch" => b with { KillSwitch = a.KillSwitch },
            "vpn.local_proxy" => b with
            {
                LocalProxyOn = a.LocalProxyActive,
                LocalProxyCard = a.LocalProxyActive && b.LocalProxyCard == false ? true : b.LocalProxyCard,
            },
            "vpn.local_proxy_port" => b with { LocalProxyPort = a.LocalProxyPort },
            "vpn.local_proxy_lan" => b with { LocalProxyLan = a.LocalProxyLan },
            "vpn.local_proxy_pool" => b with { LocalProxyPool = a.LocalProxyPool },
            "vpn.hybrid_proxy_only" => b with { HybridProxyOnly = a.HybridProxyOnly },
            "vpn.foreign_only" => b with { ForeignExitsOnly = a.ForeignExitsOnly },
            "vpn.stable_first" => b with { StableFirst = a.StableFirst },
            "vpn.hide_ru" => b with { HideVpnFromRussianApps = a.HideVpnFromRussianApps },
            "vpn.bypass_dead" => b with { BypassWhenTunnelDead = a.BypassWhenTunnelDead },
            "vpn.replace_silent" => b with { ReplaceSilentServer = a.ReplaceSilentServer },
            "vpn.verify_traffic" => b with { VerifyTraffic = a.VerifyTraffic },
            "vpn.refresh_no_live" => b with { RefreshSubscriptionWhenNoLiveExits = a.RefreshSubscriptionWhenNoLiveExits },
            "vpn.exit_check" => b with { ExitCheckSeconds = a.ExitCheckSeconds },
            "vpn.full_check" => b with { FullCheckMinutes = a.FullCheckMinutes },
            "vpn.per_entry" => b with { AutoPickPerEntry = a.AutoPickPerEntry },
            "vpn.ping_url" => b with { PingUrl = a.PingUrl },
            "vpn.ping_timeout" => b with { PingTimeoutSeconds = a.PingTimeoutSeconds },
            "vpn.tls_fragment" => b with { TlsFragment = a.TlsFragment },
            "vpn.server_desync" => b with { TunnelServerDesync = a.TunnelServerDesync, TunnelServerDesyncRecipe = a.TunnelServerDesyncRecipe },
            "vpn.tun_stack" => b with { TunStack = a.TunStack },
            "vpn.ipv6" => b with { TunnelIpv6 = a.TunnelIpv6 },
            "vpn.fakeip_full" => b with { FakeIpInFullTunnel = a.FakeIpInFullTunnel },
            "vpn.fakeip_memory" => b with { FakeIpMemory = a.FakeIpMemory },
            "vpn.reality_mlkem" => b with { RealityMlkem = a.RealityMlkem, RealityMlkemAuto = a.RealityMlkemAuto },
            "vpn.autopick_excluded" => b with { AutoPickExcluded = a.AutoPickExcluded.ToList() },
            "vpn.selective_routing" => b with { SelectiveRouting = a.SelectiveRouting },
            "vpn.dead_pool_default" => b with { DeadPoolToDefault = a.DeadPoolToDefault },
            "vpn.subscription" => ConfigSnapshot.IsRedactedSecret(a.SubscriptionUrl)
                ? b
                : b with { SubscriptionUrl = a.SubscriptionUrl },
            "vpn.keys_enabled" => b with { KeysEnabled = a.KeysEnabled },
            "tgproxy.enabled" => b with { TelegramProxy = a.TelegramProxy },
            "tgproxy.port" => b with { TelegramProxyPort = a.TelegramProxyPort },
            "tgproxy.always" => b with { TelegramProxyAlways = a.TelegramProxyAlways },
            "tgproxy.lan" => b with { TelegramProxyLan = a.TelegramProxyLan },
            "tgproxy.socks" => b with { TelegramProxySocks = a.TelegramProxySocks },
            "tgproxy.socks_port" => b with { TelegramProxySocksPort = a.TelegramProxySocksPort },
            "tgproxy.auto" => b with { TelegramProxyAuto = a.TelegramProxyAuto },
            "tgproxy.direct" => b with { TelegramProxyDirect = a.TelegramProxyDirect },
            "tgproxy.direct_other" => b with { TelegramProxyDirectOther = a.TelegramProxyDirectOther },
            "tgproxy.cf_timeout" => b with { TelegramProxyCfTimeout = a.TelegramProxyCfTimeout },
            "tgproxy.cf_tls" => b with { TelegramProxyCfTls = a.TelegramProxyCfTls },
            "tgproxy.workers" => b with { TelegramProxyWorkerDomains = a.TelegramProxyWorkerDomains },
            "logs.enabled" => b with { LogsEnabled = a.LogsEnabled },
            _ => b,
        };

        return current with { Settings = next };
    }

    /// <summary>
    /// Откатывает все отслеживаемые настройки и маршруты к <paramref name="baseline"/>,
    /// не трогая hot-applied настройки UI/темы/окна из <paramref name="current"/>.
    /// </summary>
    public static ConfigSnapshot RevertAll(ConfigSnapshot baseline, ConfigSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);

        var a = baseline.Settings;
        var b = current.Settings;

        bool tgAffectsEngines = a.TelegramProxyWithEngines || b.TelegramProxyWithEngines;

        var revertedSettings = b.With(a.Engines) with
        {
            DnsMode = a.DnsMode,
            DnsVia = a.DnsVia,
            DnsServer = a.DnsServer,
            SpareDnsServer = a.SpareDnsServer,
            UseRouterDns = a.UseRouterDns,
            RouterDnsAddress = a.RouterDnsAddress,
            DnsCrypt = a.DnsCrypt,
            ModDns = a.ModDns,
            DnsLeakGuard = a.DnsLeakGuard,
            DnsEngineInDesync = a.DnsEngineInDesync,
            AllowPlaintextTcpFallback = a.AllowPlaintextTcpFallback,
            UseRouterForLocalZones = a.UseRouterForLocalZones,
            AdapterDns = a.AdapterDns,
            DnsProfiles = a.DnsProfiles.ToList(),
            DirectDnsServer = a.DirectDnsServer,
            TunnelDnsServer = a.TunnelDnsServer,
            DesyncDnsVia = a.DesyncDnsVia,
            AutoDesyncDirectDoh = a.AutoDesyncDirectDoh,
            IgnoreRouteDns = a.IgnoreRouteDns,
            DesyncEngine = a.DesyncEngine,
            OrchestraGameUdp = a.OrchestraGameUdp,
            OrchestraDirectBypass = a.OrchestraDirectBypass,
            OrchestraWindowRestore = a.OrchestraWindowRestore,
            OrchestraPinMediaUdp = a.OrchestraPinMediaUdp,
            OrchestraTorrentApps = a.OrchestraTorrentApps?.ToList(),
            OrchestraLockSuccesses = a.OrchestraLockSuccesses,
            OrchestraUnlockFails = a.OrchestraUnlockFails,
            OrchestraProgramsMode = a.OrchestraProgramsMode,
            OrchestraPrograms = a.OrchestraPrograms?.ToList(),
            OrchestraRedirectClosedIps = a.OrchestraRedirectClosedIps,
            PresetName = a.PresetName,
            GameFilter = a.GameFilter,
            OptimizeWinws = a.OptimizeWinws,
            Capture = a.Capture,
            FakeSwaps = a.FakeSwaps.ToList(),
            ProgramRoutes = a.ProgramRoutes.ToList(),
            TunnelBypassPrograms = a.TunnelBypassPrograms.ToList(),
            PreferredServer = a.PreferredServer,
            WarpEnabled = a.WarpEnabled,
            KillSwitch = a.KillSwitch,
            LocalProxyOn = a.LocalProxyActive,
            LocalProxyCard = a.LocalProxyActive && b.LocalProxyCard == false ? true : b.LocalProxyCard,
            LocalProxyPort = a.LocalProxyPort,
            LocalProxyLan = a.LocalProxyLan,
            LocalProxyPool = a.LocalProxyPool,
            HybridProxyOnly = a.HybridProxyOnly,
            ForeignExitsOnly = a.ForeignExitsOnly,
            StableFirst = a.StableFirst,
            HideVpnFromRussianApps = a.HideVpnFromRussianApps,
            BypassWhenTunnelDead = a.BypassWhenTunnelDead,
            ReplaceSilentServer = a.ReplaceSilentServer,
            VerifyTraffic = a.VerifyTraffic,
            RefreshSubscriptionWhenNoLiveExits = a.RefreshSubscriptionWhenNoLiveExits,
            ExitCheckSeconds = a.ExitCheckSeconds,
            FullCheckMinutes = a.FullCheckMinutes,
            AutoPickPerEntry = a.AutoPickPerEntry,
            PingUrl = a.PingUrl,
            PingTimeoutSeconds = a.PingTimeoutSeconds,
            TlsFragment = a.TlsFragment,
            TunnelServerDesync = a.TunnelServerDesync,
            TunnelServerDesyncRecipe = a.TunnelServerDesyncRecipe,
            TunStack = a.TunStack,
            TunnelIpv6 = a.TunnelIpv6,
            FakeIpInFullTunnel = a.FakeIpInFullTunnel,
            FakeIpMemory = a.FakeIpMemory,
            RealityMlkem = a.RealityMlkem,
            RealityMlkemAuto = a.RealityMlkemAuto,
            AutoPickExcluded = a.AutoPickExcluded.ToList(),
            SelectiveRouting = a.SelectiveRouting,
            DeadPoolToDefault = a.DeadPoolToDefault,
            Pools = a.Pools.ToList(),
            SubscriptionUrl = ConfigSnapshot.IsRedactedSecret(a.SubscriptionUrl) ? b.SubscriptionUrl : a.SubscriptionUrl,
            KeysEnabled = a.KeysEnabled,
            TelegramProxy = tgAffectsEngines ? a.TelegramProxy : b.TelegramProxy,
            TelegramProxyPort = tgAffectsEngines ? a.TelegramProxyPort : b.TelegramProxyPort,
            TelegramProxyAlways = tgAffectsEngines ? a.TelegramProxyAlways : b.TelegramProxyAlways,
            TelegramProxyLan = tgAffectsEngines ? a.TelegramProxyLan : b.TelegramProxyLan,
            TelegramProxySocks = tgAffectsEngines ? a.TelegramProxySocks : b.TelegramProxySocks,
            TelegramProxySocksPort = tgAffectsEngines ? a.TelegramProxySocksPort : b.TelegramProxySocksPort,
            TelegramProxyAuto = tgAffectsEngines ? a.TelegramProxyAuto : b.TelegramProxyAuto,
            TelegramProxyDirect = tgAffectsEngines ? a.TelegramProxyDirect : b.TelegramProxyDirect,
            TelegramProxyDirectOther = tgAffectsEngines ? a.TelegramProxyDirectOther : b.TelegramProxyDirectOther,
            TelegramProxyCfTimeout = tgAffectsEngines ? a.TelegramProxyCfTimeout : b.TelegramProxyCfTimeout,
            TelegramProxyCfTls = tgAffectsEngines ? a.TelegramProxyCfTls : b.TelegramProxyCfTls,
            TelegramProxyWorkerDomains = tgAffectsEngines ? a.TelegramProxyWorkerDomains : b.TelegramProxyWorkerDomains,
            LogsEnabled = a.LogsEnabled,
        };

        return current with
        {
            Settings = revertedSettings,
            UserRules = baseline.UserRules.ToList(),
            ActiveProfileId = baseline.ActiveProfileId,
            ActiveProfileName = baseline.ActiveProfileName,
        };
    }

    private static void AddBool(List<PendingChange> items, string key, string category, string label, bool oldVal, bool newVal)
    {
        if (oldVal != newVal)
            items.Add(new PendingChange(key, category, label, oldVal ? "Вкл" : "Выкл", newVal ? "Вкл" : "Выкл"));
    }

    private static bool Eq(string? a, string? b) =>
        string.Equals(a?.Trim() ?? string.Empty, b?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private static string FormatAdapterDns(AdapterDnsMode mode) => mode switch
    {
        AdapterDnsMode.Automatic => "Автоматически",
        AdapterDnsMode.Resolver => "Выбранный резолвер",
        _ => "Не трогать",
    };

    private static (string OldText, string NewText) FormatCollectionCount(int oldCount, int newCount) =>
        oldCount == newCount
            ? ($"{oldCount} шт. (прежние)", $"{newCount} шт. (изменены)")
            : ($"{oldCount} шт.", $"{newCount} шт.");

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string FormatMode(AppSettings settings)
    {
        var e = settings.Engines;
        if (WorkModes.Of(e) is not { } mode)
            return "выключено";

        var name = WorkModes.Name(mode);
        return e.Tunnel && e.IgnoreExclusions ? $"{name} (без исключений)" : name;
    }

    private static string FormatDnsCrypt(string? key) =>
        DnsCrypt.Parse(key) is { } mode ? DnsCrypt.Describe(mode).Title : "Выкл";

    private static string FormatCapture(CaptureWidth width) => width switch
    {
        CaptureWidth.Sites => "только сайты",
        CaptureWidth.All => "весь трафик",
        _ => "как в пресете",
    };

    private static string FormatTlsFragment(TlsFragment value) => value switch
    {
        TlsFragment.Records => "записи TLS",
        TlsFragment.Packets => "пакеты TCP",
        _ => "Выкл",
    };

    private static string FormatTunnelServerDesync(bool enabled, string? recipe)
    {
        if (!enabled)
            return "Выкл";

        var id = string.IsNullOrWhiteSpace(recipe) ? "multidisorder" : recipe.Trim();
        return $"Вкл ({id})";
    }

    private static string FormatIpv6(TunnelIpv6Mode mode) => mode switch
    {
        TunnelIpv6Mode.On => "Вкл",
        TunnelIpv6Mode.Off => "только IPv4",
        _ => "авто",
    };

    private static string FormatReality(bool force, bool auto) =>
        force ? "всегда" : auto ? "авто" : "Выкл";

    private static string FormatPingUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "Cloudflare";

        var trimmed = url.Trim();
        if (string.Equals(trimmed, Ping.Cloudflare, StringComparison.OrdinalIgnoreCase))
            return "Cloudflare";
        if (string.Equals(trimmed, Ping.Google, StringComparison.OrdinalIgnoreCase))
            return "Google";
        return trimmed;
    }

    private static bool DnsProfilesEqual(IReadOnlyList<DnsProfile> a, IReadOnlyList<DnsProfile> b)
    {
        if (a.Count != b.Count)
            return false;

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
                return false;
        }

        return true;
    }

    private static bool StringSetEqual(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count == 0 && b.Count == 0)
            return true;

        var setA = new HashSet<string>(a.Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase);
        var setB = new HashSet<string>(b.Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase);
        return setA.SetEquals(setB);
    }

    private static string FakeSwapKey(FakeSwap swap) =>
        $"desync.fake:{swap.Preset.Trim().ToLowerInvariant()}:{swap.Section.Trim().ToLowerInvariant()}:{swap.Slot}";

    private static void ComputeFakeSwaps(List<PendingChange> items, IReadOnlyList<FakeSwap> a, IReadOnlyList<FakeSwap> b)
    {
        var mapA = a.GroupBy(FakeSwapKey, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var mapB = b.GroupBy(FakeSwapKey, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

        foreach (var key in mapA.Keys.Union(mapB.Keys, StringComparer.Ordinal))
        {
            mapA.TryGetValue(key, out var oldSwap);
            mapB.TryGetValue(key, out var newSwap);

            if (oldSwap is not null && newSwap is not null && Eq(oldSwap.Blob, newSwap.Blob))
                continue;

            var section = (newSwap ?? oldSwap)!.Section;
            items.Add(new PendingChange(
                key,
                CategoryDesync,
                $"Подделка «{section}»",
                oldSwap?.Blob ?? "по пресету",
                newSwap?.Blob ?? "по пресету"));
        }
    }

    private static AppSettings RevertFakeSwap(AppSettings baseline, AppSettings current, string key)
    {
        var oldSwap = baseline.FakeSwaps.LastOrDefault(s => string.Equals(FakeSwapKey(s), key, StringComparison.Ordinal));
        var list = current.FakeSwaps.Where(s => !string.Equals(FakeSwapKey(s), key, StringComparison.Ordinal)).ToList();
        if (oldSwap is not null)
            list.Add(oldSwap);

        return current with { FakeSwaps = list };
    }

    private static string PoolName(IReadOnlyList<ServerPool> pools, string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? "по умолчанию"
            : ServerPools.Find(pools, id)?.Name ?? id;

    private static void ComputePoolDiffs(List<PendingChange> items, IReadOnlyList<ServerPool> a, IReadOnlyList<ServerPool> b)
    {
        var mapA = a.GroupBy(p => p.Id.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        var mapB = b.GroupBy(p => p.Id.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

        foreach (var id in mapA.Keys.Union(mapB.Keys, StringComparer.OrdinalIgnoreCase))
        {
            mapA.TryGetValue(id, out var oldPool);
            mapB.TryGetValue(id, out var newPool);

            if (oldPool is not null && newPool is not null && PoolEqual(oldPool, newPool))
                continue;

            var name = (newPool ?? oldPool)!.Name;
            string oldText;
            string newText;

            if (oldPool is null)
            {
                oldText = "не было";
                newText = FormatPool(newPool);
            }
            else if (newPool is null)
            {
                oldText = FormatPool(oldPool);
                newText = "удалён";
            }
            else if (!Eq(oldPool.Name, newPool.Name))
            {
                oldText = $"«{oldPool.Name}», {FormatPool(oldPool)}";
                newText = $"«{newPool.Name}», {FormatPool(newPool)}";
            }
            else
            {
                oldText = FormatPool(oldPool);
                newText = FormatPool(newPool);
                if (string.Equals(oldText, newText, StringComparison.Ordinal))
                {
                    oldText += " (прежний состав)";
                    newText += " (состав изменён)";
                }
            }

            items.Add(new PendingChange(
                $"vpn.pool:{id.ToLowerInvariant()}",
                CategoryVpn,
                $"Пул «{name}»",
                oldText,
                newText));
        }
    }

    private static bool PoolEqual(ServerPool a, ServerPool b) =>
        Eq(a.Name, b.Name)
        && Eq(a.Preferred, b.Preferred)
        && StringSetEqual(a.Servers, b.Servers);

    private static string FormatPool(ServerPool? pool)
    {
        if (pool is null)
            return "удалён";

        var pref = string.IsNullOrWhiteSpace(pool.Preferred) ? "авто" : pool.Preferred;
        return $"{pool.Servers.Count} серв., {pref}";
    }

    private static AppSettings RevertPool(AppSettings baseline, AppSettings current, string key)
    {
        var id = key["vpn.pool:".Length..];
        var oldPool = baseline.Pools.LastOrDefault(p => string.Equals(p.Id.Trim(), id, StringComparison.OrdinalIgnoreCase));
        var list = current.Pools.ToList();
        int idx = list.FindIndex(p => string.Equals(p.Id.Trim(), id, StringComparison.OrdinalIgnoreCase));

        if (oldPool is null)
        {
            if (idx >= 0)
                list.RemoveAt(idx);
        }
        else if (idx >= 0)
        {
            list[idx] = oldPool;
        }
        else
        {
            list.Add(oldPool);
        }

        return current with { Pools = list };
    }
}

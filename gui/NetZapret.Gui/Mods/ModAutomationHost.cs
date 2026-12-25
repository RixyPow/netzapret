using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using NetZapret.Core;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Core.Updates;
using NetZapret.ModApi;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Mods;

/// <summary>
/// Реализация <see cref="IModAutomation"/> на стороне хоста NetZapret.
/// </summary>
/// <remarks>
/// Объединяет чтение состояния, диагностику, сетевые тесты, атомарные A/B/A-тесты,
/// снимки отката и полное управление настройками и правилами (включая программы,
/// свои списки, Game Filter, фейки, пулы Selective Routing, DNS и движки) —
/// строго без раскрытия ссылок подписок, ключей VPN и учётных данных.
/// </remarks>
internal sealed partial class ModAutomationHost : IModAutomation, IDisposable
{
    private readonly Action<string> _log;
    private readonly ConfigSnapshotStore _snapshots;
    private readonly AbaTestRunner _abaRunner = new();
    private readonly EngineLoad _engineLoad = new();
    private readonly SemaphoreSlim _serverProbeGate = new(1, 1);
    private readonly object _configEditSync = new();
    private DateTime _lastServerProbeUtc = DateTime.MinValue;

    public ModAutomationHost(Action<string>? log = null, ConfigSnapshotStore? snapshots = null)
    {
        _log = log ?? (msg => Journal.Write("mod-api", msg));
        _snapshots = snapshots ?? new ConfigSnapshotStore(log: _log);
    }

    // -------------------------------------------------------------------------
    // Чтение состояния и каталогов
    // -------------------------------------------------------------------------

    public ModStatusSnapshot GetStatus()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        bool alive = state is not null && state.IsSupervisorAlive();

        var loads = alive
            ? _engineLoad.Sample(state).ToDictionary(u => u.Name, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, EngineUse>(StringComparer.OrdinalIgnoreCase);

        var services = (state?.Services ?? [])
            .Select(s =>
            {
                loads.TryGetValue(s.Name, out var use);
                return new ModServiceStateInfo(
                    s.Name,
                    EngineHealth.Status(s),
                    s.ProcessId,
                    s.RestartCount,
                    use?.Cores,
                    use?.Memory,
                    string.IsNullOrWhiteSpace(s.LastError) ? null : LogSecrets.Scrub(s.LastError));
            })
            .ToList();

        string? activeExit = null;
        if (alive && settings.NeedsProxy)
        {
            try
            {
                using var clash = new ClashApi();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                activeExit = clash.SelectedAsync("auto", cts.Token).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }
        }

        return new ModStatusSnapshot
        {
            Version = UpdateCheck.Current,
            Mode = settings.Mode.ToString(),
            EnginesDescription = settings.Engines.Describe(),
            DesyncEnabled = settings.Engines.Desync,
            TunnelEnabled = settings.Engines.Tunnel,
            IgnoreExclusions = settings.Engines.IgnoreExclusions,
            PresetName = settings.PresetName,
            GameFilter = settings.GameFilter,
            CaptureWidth = settings.Capture.ToString(),
            SupervisorAlive = alive,
            EnginesStarting = EngineControl.Coming && !alive,
            DnsVia = settings.DnsVia.ToString(),
            DnsMode = settings.EffectiveDnsMode.ToString(),
            DnsServer = settings.DnsServer,
            DirectDnsServer = settings.EffectiveDirectDnsServer,
            TunnelDnsServer = settings.EffectiveTunnelDnsServer,
            DesyncDnsVia = settings.DesyncDnsVia.ToString(),
            DnsEngineInDesync = settings.EffectiveDnsEngineInDesync,
            DnsCrypt = settings.DnsCryptActive is { } dc ? NetZapret.Core.DnsCrypt.Key(dc) : null,
            UseRouterDns = settings.UseRouterDns,
            DnsLeakGuard = settings.DnsLeakGuard,
            DnsLeakGuardActive = settings.DnsLeakGuardActive,
            AutoDesyncDirectDoh = settings.AutoDesyncDirectDoh,
            AllowPlaintextTcpFallback = settings.AllowPlaintextTcpFallback,
            UseRouterForLocalZones = settings.UseRouterForLocalZones,
            IgnoreRouteDns = settings.IgnoreRouteDns,
            DnsSummary = DnsModes.FormatCompact(settings),
            AdapterDns = settings.AdapterDns.ToString(),
            PreferredServer = settings.PreferredServer,
            ActiveExit = activeExit,
            WarpEnabled = settings.WarpEnabled,
            KillSwitch = settings.KillSwitch,
            SelectiveRouting = settings.SelectiveRouting == true,
            LocalProxyOn = settings.LocalProxyActive,
            TelegramProxy = settings.TelegramProxy,
            OptimizeWinws = settings.OptimizeWinws,
            DiscordTuneActive = settings.Discord?.Active == true,
            TunnelServerDesync = settings.TunnelServerDesync,
            TunnelServerDesyncRecipe = settings.TunnelServerDesyncRecipe,
            TunStack = settings.TunStack.ToString(),
            TunnelIpv6 = settings.TunnelIpv6.ToString(),
            FakeIpInFullTunnel = settings.FakeIpInFullTunnel,
            ModDns = settings.ModDnsActive?.Id ?? settings.ModDns,
            Services = services,
        };
    }

    private static ModDiscordTuneInfo? MapDiscordTune(DiscordTune? d) =>
        d is null
            ? null
            : new ModDiscordTuneInfo
            {
                Active = d.Active,
                MainRecipeId = d.MainRecipeId,
                UpdatesRecipeId = d.UpdatesRecipeId,
                UpdatesIncludeDownload = d.UpdatesIncludeDownload,
                ImagesRecipeId = d.ImagesRecipeId,
                ImagesIncludeCdn = d.ImagesIncludeCdn,
                VoiceControlRecipeId = d.VoiceControlRecipeId,
                QuicMode = d.QuicMode.ToString(),
                IpFallback = d.IpFallback.ToString(),
                VoiceIpFallback = d.VoiceIpFallback,
                VoiceFakeBlob = d.VoiceFakeBlob,
                Summary = d.Summary,
                AppliedServicePins = d.AppliedServicePins ?? [],
            };

    public ModSettingsSnapshot GetSettings()
    {
        var s = AppSettings.Load(AppSettings.DefaultPath);

        return new ModSettingsSnapshot
        {
            Mode = s.Mode.ToString(),
            DesyncEnabled = s.Engines.Desync,
            TunnelEnabled = s.Engines.Tunnel,
            IgnoreExclusions = s.Engines.IgnoreExclusions,
            PresetName = s.PresetName,
            GameFilter = s.GameFilter,
            CaptureWidth = s.Capture.ToString(),
            FakeSwaps = s.FakeSwaps.Select(f => new ModFakeSwapInfo(f.Preset, f.Section, f.Slot, f.Blob)).ToList(),
            YoutubeTune = s.Youtube is { } yt
                ? new ModYoutubeTuneInfo(yt.Nodes, yt.Doubled, yt.FarMs, yt.DropQuic, yt.Summary) { QuicUpgrade = yt.QuicUpgrade }
                : null,
            DnsVia = s.DnsVia.ToString(),
            DnsMode = s.EffectiveDnsMode.ToString(),
            DnsEngineInDesync = s.EffectiveDnsEngineInDesync,
            DnsLeakGuardActive = s.DnsLeakGuardActive,
            DnsServer = s.DnsServer,
            DirectDnsServer = s.DirectDnsServer,
            TunnelDnsServer = s.TunnelDnsServer,
            DesyncDnsVia = s.DesyncDnsVia.ToString(),
            AllowPlaintextTcpFallback = s.AllowPlaintextTcpFallback,
            AutoDesyncDirectDoh = s.AutoDesyncDirectDoh,
            UseRouterForLocalZones = s.UseRouterForLocalZones,
            IgnoreRouteDns = s.IgnoreRouteDns,
            SpareDnsServer = s.SpareDnsServer,
            DnsAuto = s.DnsAuto,
            DnsCrypt = s.DnsCrypt,
            UseRouterDns = s.UseRouterDns,
            RouterDnsAddress = s.RouterDnsAddress,
            DnsLeakGuard = s.DnsLeakGuard,
            AdapterDns = s.AdapterDns.ToString(),
            AutoRepin = s.AutoRepin,
            PreferredServer = s.PreferredServer,
            WarpEnabled = s.WarpEnabled,
            BypassWhenTunnelDead = s.BypassWhenTunnelDead,
            KillSwitch = s.KillSwitch,
            ForeignExitsOnly = s.ForeignExitsOnly,
            StableFirst = s.StableFirst,
            HideVpnFromRussianApps = s.HideVpnFromRussianApps,
            ReplaceSilentServer = s.ReplaceSilentServer,
            TlsFragment = s.TlsFragment.ToString(),
            RealityMlkem = s.RealityMlkem,
            RealityMlkemAuto = s.RealityMlkemAuto,
            FakeIpMemory = s.FakeIpMemory,
            SelectiveRouting = s.SelectiveRouting == true,
            DeadPoolToDefault = s.DeadPoolToDefault,
            Pools = s.Pools.Select(p => new ModServerPoolInfo(p.Id, p.Name, p.Servers, p.Preferred)).ToList(),
            AutoPickExcluded = s.AutoPickExcluded,
            LocalProxyOn = s.LocalProxyOn,
            LocalProxyPort = s.LocalProxyPort,
            LocalProxyLan = s.LocalProxyLan,
            LocalProxyPool = s.LocalProxyPool,
            HybridProxyOnly = s.HybridProxyOnly,
            TelegramProxy = s.TelegramProxy,
            TelegramProxyPort = s.TelegramProxyPort,
            TelegramProxyAlways = s.TelegramProxyAlways,
            TelegramProxyAuto = s.TelegramProxyAuto,
            TelegramProxyDirect = s.TelegramProxyDirect,
            TelegramProxyDirectOther = s.TelegramProxyDirectOther,
            TelegramProxySocks = s.TelegramProxySocks,
            TelegramProxySocksPort = s.TelegramProxySocksPort,
            TelegramProxyWorkerDomains = s.TelegramProxyWorkerDomains,
            LearnDiscordVoice = s.LearnDiscordVoice,
            LearnRobloxServers = s.LearnRobloxServers,
            LearnArcRaidersServers = s.LearnArcRaidersServers,
            LogsEnabled = s.LogsEnabled,
            TunnelBypassPrograms = TunnelBypassPrograms.Clean(s.TunnelBypassPrograms),
            WarpCard = s.WarpCardShown,
            LocalProxyCard = s.LocalProxyCardShown,
            VerifyTraffic = s.VerifyTraffic,
            ExitCheckSeconds = s.ExitCheckSeconds,
            FullCheckMinutes = s.FullCheckMinutes,
            AutoPickPerEntry = s.AutoPickPerEntry,
            PingUrl = Ping.UrlOf(s),
            PingTimeoutSeconds = s.PingTimeoutSeconds,
            MeasureOnStart = s.MeasureOnStart,
            RefreshSubscriptionWhenNoLiveExits = s.RefreshSubscriptionWhenNoLiveExits,
            ServerMemoryDays = s.ServerMemoryDays,
            OfferReportSend = s.OfferReportSend,
            OptimizeWinws = s.OptimizeWinws,
            DiscordTune = MapDiscordTune(s.Discord),
            TunnelServerDesync = s.TunnelServerDesync,
            TunnelServerDesyncRecipe = s.TunnelServerDesyncRecipe,
            TunStack = s.TunStack.ToString(),
            TunnelIpv6 = s.TunnelIpv6.ToString(),
            FakeIpInFullTunnel = s.FakeIpInFullTunnel,
            KillSwitchCard = s.KillSwitchCardShown,
            TelegramProxyLan = s.TelegramProxyLan,
            TelegramProxyCfTimeout = s.TelegramProxyCfTimeout,
            TelegramProxyCfTls = s.TelegramProxyCfTls.ToString(),
            ModDns = s.ModDns,
            DnsProfiles = s.DnsProfiles
                .Select(p => new ModDnsProfileInfo(p.Id, p.Name, p.Server, p.Type, p.ServerName, p.Path, p.Port, p.ViaTunnel))
                .ToList(),
        };
    }

    public IReadOnlyList<ModPresetInfo> ListPresets()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var active = settings.PresetName;
        var list = new List<ModPresetInfo>();

        foreach (var path in ZapretPaths.PresetFiles)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            bool hasYt = false;

            try
            {
                hasYt = File.ReadLines(path)
                    .Any(l => l.TrimStart().StartsWith("--lua-desync=nz_first2", StringComparison.Ordinal));
            }
            catch (IOException)
            {
            }

            list.Add(new ModPresetInfo(
                name,
                string.Equals(name, active, StringComparison.OrdinalIgnoreCase),
                hasYt,
                ZapretPaths.IsFromMod(path)));
        }

        return list;
    }

    public IReadOnlyList<ModRecipeInfo> ListRecipes() =>
        RecipeCatalog.All
            .Select(r => new ModRecipeInfo(r.Id, r.Title, r.What, r.Note, r.Fakes, r.Steps))
            .ToList();

    public ModFakesCatalogInfo ListFakes(string? presetName = null)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var targetName = string.IsNullOrWhiteSpace(presetName)
            ? (settings.PresetName ?? AppSettings.DefaultPresetName)
            : presetName.Trim();

        var zapret = ZapretPaths.Discover();
        var blobs = FakeChoice.Available(zapret?.Root)
            .Select(b => new ModFakeBlobInfo(b.Id, b.Title, FakeChoice.KindWord(b.Kind), b.BuiltIn, b.Note))
            .ToList();

        var swapsForPreset = settings.FakeSwaps
            .Where(s => string.Equals(s.Preset, targetName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var slotList = new List<ModFakeSlotInfo>();
        var presetPath = ZapretPaths.FindPreset(targetName);

        if (presetPath is not null)
        {
            try
            {
                var preset = new PresetReader().Load(presetPath);
                foreach (var slot in FakeChoice.Slots(preset))
                {
                    var current = swapsForPreset.FirstOrDefault(s =>
                        string.Equals(s.Section, slot.Section, StringComparison.OrdinalIgnoreCase) && s.Slot == slot.Slot);

                    slotList.Add(new ModFakeSlotInfo(
                        slot.Section,
                        slot.Slot,
                        slot.Step,
                        slot.Blob,
                        slot.BlobFile,
                        current?.Blob,
                        slot.Udp,
                        slot.Hints));
                }
            }
            catch (Exception)
            {
            }
        }

        // Добавляем слоты Game Filter, чтобы их подделки тоже были видны.
        foreach (var gfSlot in FakeChoice.GameFilterSlots())
        {
            var current = swapsForPreset.FirstOrDefault(s =>
                string.Equals(s.Section, gfSlot.Section, StringComparison.OrdinalIgnoreCase) && s.Slot == gfSlot.Slot);

            slotList.Add(new ModFakeSlotInfo(
                gfSlot.Section,
                gfSlot.Slot,
                gfSlot.Step,
                gfSlot.Blob,
                gfSlot.BlobFile,
                current?.Blob,
                gfSlot.Udp,
                gfSlot.Hints));
        }

        return new ModFakesCatalogInfo(
            targetName,
            slotList,
            blobs,
            swapsForPreset.Select(f => new ModFakeSwapInfo(f.Preset, f.Section, f.Slot, f.Blob)).ToList());
    }

    public IReadOnlyList<ModServerInfo> ListServers()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var health = ServerHealthCache.Load();
        var excluded = settings.AutoPickExcluded.ToHashSet(StringComparer.OrdinalIgnoreCase);

        string? activeExit = null;
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        if (state is not null && state.IsSupervisorAlive() && settings.NeedsProxy)
        {
            try
            {
                using var clash = new ClashApi();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
                activeExit = clash.SelectedAsync("auto", cts.Token).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }
        }

        // Читаем серверы строго из локального запаса и отдельных ключей — без сетевых
        // запросов к панелям и никогда не возвращая адреса/ключи/ссылки.
        var collected = new List<(string Tag, string Protocol, string? Country, string Source)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var book = SubscriptionBook.Load();
            var rawSources = new List<(string Name, IReadOnlyList<ProxyServer> Servers)>();

            foreach (var entry in book.Entries)
            {
                if (!entry.Working || string.IsNullOrWhiteSpace(entry.Url))
                    continue;

                var kept = SubscriptionPool.Kept(entry.Url);
                if (kept is not null)
                    rawSources.Add((entry.Name, kept.Value.Info.Servers));
            }

            if (book.PoolKeys.Count > 0)
            {
                var (parsed, _) = KeyRing.Parse(book.PoolKeys);
                if (parsed.Count > 0)
                    rawSources.Add((KeyRing.Name, parsed.Select(k => k.Server).ToList()));
            }

            var tags = SubscriptionPool.Tag(rawSources);
            for (int i = 0; i < rawSources.Count; i++)
            {
                var (sourceName, servers) = rawSources[i];
                for (int j = 0; j < servers.Count; j++)
                {
                    var srv = servers[j];
                    var tag = tags[i][j];
                    if (!seen.Add(tag))
                        continue;

                    var country = CountryTag.Split(tag).Country;
                    collected.Add((tag, srv.CustomProtocolName ?? srv.Protocol.ToString(), country.Length > 0 ? country : null, sourceName));
                }
            }
        }
        catch (Exception)
        {
        }

        // Если в работающем singbox.json есть теги (например, WARP или моды-выходы), добавим их тоже.
        try
        {
            if (File.Exists(settings.ProxyConfigPath))
            {
                var root = JsonNode.Parse(File.ReadAllText(settings.ProxyConfigPath));
                if (root?["outbounds"] is JsonArray outbounds)
                {
                    foreach (var node in outbounds)
                    {
                        var type = node?["type"]?.GetValue<string>();
                        var tag = node?["tag"]?.GetValue<string>();
                        if (string.IsNullOrWhiteSpace(tag) || string.IsNullOrWhiteSpace(type))
                            continue;

                        if (type is "direct" or "block" or "dns" or "selector" or "urltest")
                            continue;

                        if (seen.Add(tag))
                        {
                            var country = CountryTag.Split(tag).Country;
                            collected.Add((tag, type, country.Length > 0 ? country : null, "sing-box"));
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
        }

        return collected.Select(item =>
        {
            var h = health.Find(item.Tag);
            var pools = settings.Pools
                .Where(p => p.Servers.Contains(item.Tag, StringComparer.OrdinalIgnoreCase))
                .Select(p => p.Id)
                .ToList();

            string status = h is null
                ? "не проверялся"
                : h.Failures >= 3 ? "не отвечает"
                : h.Flaky ? "нестабильный"
                : h.Success ? "работает"
                : "не отвечает";

            int? latency = h is { LatencyMs: { } ms } ? (int)Math.Round(ms) : null;

            return new ModServerInfo(
                item.Tag,
                item.Protocol,
                item.Country,
                item.Source,
                latency,
                status,
                string.Equals(settings.PreferredServer, item.Tag, StringComparison.OrdinalIgnoreCase),
                string.Equals(activeExit, item.Tag, StringComparison.OrdinalIgnoreCase),
                excluded.Contains(item.Tag),
                pools);
        }).ToList();
    }

    public IReadOnlyList<ModDnsProviderInfo> ListDnsProviders() =>
        DnsSurvey.All
            .Select(p => new ModDnsProviderInfo(
                p.Name,
                p.Group.ToString(),
                p.TlsAddress,
                p.TlsName,
                p.Choosable,
                p.Note)
            {
                IsRussian = p.IsRussian,
                DohPath = p.DohPath,
            })
            .ToList();

    public IReadOnlyList<string> ListDnsCryptModes() =>
        NetZapret.Core.DnsCrypt.Modes.Select(NetZapret.Core.DnsCrypt.Key).ToList();

    public ModLogsResult ReadLogs(string source, int maxLines = 120, string? filter = null)
    {
        maxLines = Math.Clamp(maxLines, 1, 500);
        var key = (source ?? "supervisor").Trim().ToLowerInvariant();
        var file = key switch
        {
            "supervisor" or "window" or "main" => Path.Combine("runtime", "supervisor.log"),
            "sing-box" or "singbox" or "tunnel" or "vpn" => Path.Combine("runtime", "sing-box.log"),
            "winws2" or "desync" or "zapret" => Path.Combine("runtime", "winws2.log"),
            "tg-proxy" or "tgproxy" or "telegram" => Path.Combine("runtime", "tg-ws-proxy.log"),
            "watch" => ConnectionWatch.DefaultJournal,
            _ => null,
        };

        if (file is null)
            return new ModLogsResult(key, null, 0, [$"Неизвестный журнал «{source}». Доступно: supervisor, sing-box, winws2, tg-proxy, watch."]);

        var full = Path.GetFullPath(file);
        if (!File.Exists(full))
            return new ModLogsResult(key, file, 0, []);

        bool dropTelegramSecrets = key is "tg-proxy" or "tgproxy" or "telegram";
        var lines = ReadTailLines(full, maxLines * 4, dropTelegramSecrets);

        if (!string.IsNullOrWhiteSpace(filter))
        {
            var needle = filter.Trim();
            lines = lines.Where(l => l.Contains(needle, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (lines.Count > maxLines)
            lines = lines.Skip(lines.Count - maxLines).ToList();

        return new ModLogsResult(key, file, lines.Count, lines);
    }

    public ModWatchResult ReadWatch(int maxEntries = 100, string? processFilter = null, string? hostFilter = null, string? modeFilter = null)
    {
        maxEntries = Math.Clamp(maxEntries, 1, 500);
        var full = Path.GetFullPath(ConnectionWatch.DefaultJournal);
        if (!File.Exists(full))
            return new ModWatchResult(false, 0, [], []);

        var raw = ReadTailLines(full, Math.Max(maxEntries * 6, 1500), dropTelegramSecrets: false);
        var filtered = new List<string>();

        var perProgram = new Dictionary<string, (int Count, HashSet<string> Domains, HashSet<string> Ips, Dictionary<string, int> Modes)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var line in raw)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;

            if (!string.IsNullOrWhiteSpace(processFilter) && !line.Contains(processFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrWhiteSpace(hostFilter) && !line.Contains(hostFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrWhiteSpace(modeFilter) && !line.Contains(modeFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            filtered.Add(line);

            // Формат строки watch.log: "<время>\t<программа>\t<цель>\t<режим>\t..." или пробельные столбцы.
            var parts = line.Split('\t');
            if (parts.Length >= 4)
            {
                var prog = parts[1].Trim();
                var target = parts[2].Trim();
                var mode = parts[3].Trim();

                if (prog.Length > 0)
                {
                    if (!perProgram.TryGetValue(prog, out var bucket))
                    {
                        bucket = (0, new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase), new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
                    }

                    bucket.Count++;
                    var hostPart = StripPort(target);
                    if (IPAddress.TryParse(hostPart, out _))
                        bucket.Ips.Add(hostPart);
                    else if (hostPart.Contains('.'))
                        bucket.Domains.Add(hostPart);

                    bucket.Modes[mode] = bucket.Modes.GetValueOrDefault(mode) + 1;
                    perProgram[prog] = bucket;
                }
            }
        }

        var tail = filtered.Count > maxEntries ? filtered.Skip(filtered.Count - maxEntries).ToList() : filtered;

        var summaries = perProgram
            .OrderByDescending(kv => kv.Value.Count)
            .Take(25)
            .Select(kv => new ModWatchProgramSummary(
                kv.Key,
                kv.Value.Count,
                kv.Value.Domains.Take(25).ToList(),
                kv.Value.Ips.Take(25).ToList(),
                kv.Value.Modes))
            .ToList();

        return new ModWatchResult(true, tail.Count, tail, summaries);
    }

    public string GetNetworkSnapshot()
    {
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        var ours = state is not null && state.IsSupervisorAlive()
            ? state.Services.Where(s => s.ProcessId.HasValue).Select(s => s.ProcessId!.Value).ToHashSet()
            : new HashSet<int>();

        return SupportReport.Redact(NetworkSnapshot.Describe(ours), SupportReport.CollectKnownSecrets());
    }

    // -------------------------------------------------------------------------
    // Маршруты, правила, программы и свои списки
    // -------------------------------------------------------------------------

    public IReadOnlyList<ModServicePartInfo> ListServices(string? filter = null)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var (engine, zapretRoot) = RuleSetExpander.LoadFor(settings);
        var userRules = UserRulesFile.Load(UserRulesFile.DefaultPath);
        var needle = filter?.Trim();

        var result = new List<ModServicePartInfo>();

        foreach (var service in ServiceCatalog.All)
        {
            bool serviceMatches = string.IsNullOrEmpty(needle)
                || service.Name.Contains(needle, StringComparison.OrdinalIgnoreCase);

            var statuses = ServiceRouting.Describe(service, engine, zapretRoot, userRules);

            foreach (var st in statuses)
            {
                if (!serviceMatches
                    && !st.Part.Name.Contains(needle!, StringComparison.OrdinalIgnoreCase)
                    && !st.Part.List.Contains(needle!, StringComparison.OrdinalIgnoreCase)
                    && !(st.Example?.Contains(needle!, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    continue;
                }

                var kind = st.Part.ByAddress ? MatchKind.IpSet : MatchKind.HostList;
                var userEntry = userRules.Entries.FirstOrDefault(e => e.Match == kind && e.Matches(st.Part.List));

                result.Add(new ModServicePartInfo(
                    service.Name,
                    st.Part.Name,
                    st.Part.List,
                    st.Part.ByAddress,
                    FormatRoutingMode(st.Mode),
                    st.Off,
                    st.Explicit,
                    FormatRoutingMode(st.DefaultMode),
                    st.DefaultOff,
                    userEntry?.Recipe,
                    userEntry?.Server,
                    userEntry is { Special: not RouteSpecial.None } ? RouteSpecials.Word(userEntry.Special) : null,
                    userEntry?.Pin,
                    st.DomainCount,
                    st.Example,
                    st.Part.Note)
                {
                    Dns = userEntry?.Dns,
                    UdpRecipe = userEntry?.UdpRecipe,
                });
            }
        }

        return result;
    }

    public IReadOnlyList<ModUserRuleInfo> ListUserRules()
    {
        var file = UserRulesFile.Load(UserRulesFile.DefaultPath);
        return file.Entries
            .Select((e, i) => new ModUserRuleInfo(
                i,
                FormatMatchKind(e.Match),
                e.Value,
                e.Off ? "off" : FormatRoutingMode(e.Mode),
                e.Off,
                e.Enabled,
                e.Recipe,
                e.Server,
                e.Special != RouteSpecial.None ? RouteSpecials.Word(e.Special) : null,
                e.Pin,
                e.UdpRecipe,
                e.Dns))
            .ToList();
    }

    public ModActionResult SetUserRule(ModSetRuleRequest request)
    {
        if (!TryParseMatchKind(request.Match, out var match))
            return new ModActionResult(false, $"Неизвестный тип правила «{request.Match}». Доступно: domain, process, ip, hostlist, ipset.");

        var rawValue = request.Value?.Trim() ?? string.Empty;
        if (rawValue.Length == 0)
            return new ModActionResult(false, "Значение правила не может быть пустым.");

        string value = rawValue;

        switch (match)
        {
            case MatchKind.Domain:
            {
                if (!rawValue.Contains('*') && !rawValue.Contains('?'))
                {
                    if (DomainInput.Normalize(rawValue) is not { } normalized)
                        return new ModActionResult(false, $"«{rawValue}» не похоже на домен.");
                    if (normalized.StartsWith("www.", StringComparison.Ordinal) && normalized.IndexOf('.', 4) > 0)
                        normalized = normalized[4..];
                    value = "*." + normalized;
                }
                break;
            }
            case MatchKind.Ip:
            {
                try
                {
                    _ = IpCidrRange.Parse(rawValue);
                }
                catch (RuleConfigurationException ex)
                {
                    return new ModActionResult(false, ex.Message);
                }
                break;
            }
            case MatchKind.Process:
            {
                if (rawValue.IndexOfAny(['\r', '\n']) >= 0)
                    return new ModActionResult(false, "Некорректное имя процесса.");
                if (ProgramRoutes.Normalize(rawValue) is { } normalizedExe)
                    value = normalizedExe;
                break;
            }
        }

        if (!TryParsePosition(request.Position, defaultPrepend: true, out var prepend, out var positionError))
            return new ModActionResult(false, positionError!);

        var modeKey = (request.Mode ?? string.Empty).Trim().ToLowerInvariant();
        var file = UserRulesFile.Load(UserRulesFile.DefaultPath);

        if (modeKey is "off" or "выкл" or "выключено")
        {
            file.SetOff(match, value, request.Before, prepend: prepend);
            file.Save();
            _log($"правило {FormatMatchKind(match)}:{value} → off");
            return new ModActionResult(true, $"Правило {FormatMatchKind(match)}:{value} выключено (mode: off).", NeedsRestart: true);
        }

        if (!string.IsNullOrWhiteSpace(request.Special))
        {
            var special = RouteSpecials.Parse(request.Special);
            if (special == RouteSpecial.None)
                return new ModActionResult(false, $"Неизвестный особый маршрут «{request.Special}». Доступно: service-pin, relay-pin, tg-proxy.");

            string? specialRecipe = null;
            if (RouteSpecials.ModeOf(special) == RoutingMode.Desync && !string.IsNullOrWhiteSpace(request.Recipe))
            {
                var found = RecipeCatalog.Find(request.Recipe.Trim());
                if (found is null)
                    return new ModActionResult(false, $"Рецепт «{request.Recipe}» не найден в каталоге рецептов.");
                specialRecipe = found.Id;
            }

            file.SetSpecial(match, value, special, recipe: specialRecipe, pin: request.Pin, hosts: null, before: request.Before, prepend: prepend);
            file.Save();
            _log($"особое правило {FormatMatchKind(match)}:{value} → {RouteSpecials.Describe(special, request.Pin)}");
            var specialMsg = AppendShadowingWarning(
                $"Записано особое правило {FormatMatchKind(match)}:{value} → {RouteSpecials.Describe(special, request.Pin)}.",
                match,
                value,
                AppSettings.Load(AppSettings.DefaultPath));
            return new ModActionResult(true, specialMsg, NeedsRestart: true);
        }

        if (!TryParseRoutingMode(modeKey, out var mode))
            return new ModActionResult(false, $"Неизвестный режим «{request.Mode}». Доступно: proxy (vpn), desync, direct, off.");

        string? recipe = null;
        if (mode == RoutingMode.Desync && !string.IsNullOrWhiteSpace(request.Recipe))
        {
            if (match == MatchKind.Ip)
                return new ModActionResult(false, "Рецепты десинка не применяются к одиночным IP/подсетям (match=ip).");

            var found = RecipeCatalog.Find(request.Recipe.Trim());
            if (found is null)
                return new ModActionResult(false, $"Рецепт «{request.Recipe}» не найден в каталоге рецептов.");
            recipe = found.Id;
        }

        string? udpRecipe = null;
        if (mode == RoutingMode.Desync && !string.IsNullOrWhiteSpace(request.UdpRecipe))
        {
            if (match is not (MatchKind.Process or MatchKind.IpSet))
                return new ModActionResult(false, "UDP- и игровые рецепты применяются только к правилам программ (match=process) и списков адресов (match=ipset).");

            var foundUdp = UdpRecipeCatalog.Find(request.UdpRecipe.Trim());
            if (foundUdp is null)
            {
                var known = string.Join(", ", UdpRecipeCatalog.All.Select(r => r.Id));
                return new ModActionResult(false, $"UDP-рецепт «{request.UdpRecipe}» не найден. Доступно: {known}.");
            }

            udpRecipe = foundUdp.Id;
        }

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        string? effectiveDns;
        if (request.Dns is not null)
        {
            if (!DnsProfiles.TryValidateRuleDns(request.Dns, settings.DnsProfiles, out var normalizedDns, out var dnsError))
                return new ModActionResult(false, dnsError ?? $"Некорректное значение dns «{request.Dns}».");

            if (normalizedDns is not null && match is not (MatchKind.Domain or MatchKind.HostList))
                return new ModActionResult(false, "Переопределение DNS применяется только к доменным правилам и спискам доменов (domain/hostlist).");

            effectiveDns = normalizedDns;
        }
        else
        {
            var existingEntry = file.Entries.FirstOrDefault(e => e.Match == match && e.Matches(value));
            effectiveDns = existingEntry?.Dns;
        }

        file.Set(match, value, mode, recipe: recipe, before: request.Before, server: request.Server, udpRecipe: udpRecipe, dns: effectiveDns,
            clearDns: request.Dns is not null && effectiveDns is null, prepend: prepend);
        file.Save();

        if (match == MatchKind.Process && mode == RoutingMode.Proxy)
            ProgramRoutes.EnsureLists(value);

        var details = new List<string>();
        if (recipe is not null)
            details.Add($"рецепт {recipe}");
        if (udpRecipe is not null)
            details.Add($"UDP {udpRecipe}");
        if (effectiveDns is not null)
            details.Add($"DNS: {DnsProfiles.DescribeRuleDns(effectiveDns, settings.DnsProfiles, DnsPath.ProviderName)}");
        else if (request.Dns is not null)
            details.Add("DNS: по режиму");

        var suffix = details.Count == 0 ? string.Empty : $" ({string.Join(", ", details)})";
        _log($"правило {FormatMatchKind(match)}:{value} → {FormatRoutingMode(mode)}{suffix}");

        var message = AppendIgnoreRouteDnsWarning(
            $"Записано правило {FormatMatchKind(match)}:{value} → {FormatRoutingMode(mode)}{suffix}.",
            request.Dns,
            settings);
        message = AppendShadowingWarning(message, match, value, settings);

        return new ModActionResult(true, message, NeedsRestart: true);
    }

    internal static string AppendIgnoreRouteDnsWarning(string message, string? dns, AppSettings? settings = null)
    {
        var current = settings ?? AppSettings.Load(AppSettings.DefaultPath);
        if (!current.IgnoreRouteDns)
            return message;

        if (!DnsProfiles.TryValidateRuleDns(dns, current.DnsProfiles, out var normalizedDns, out _) || normalizedDns is null)
            return message;

        const string warning =
            "Точечный DNS сохранён в правиле, но сейчас отключён глобальным флагом ignoreRouteDns = true "
            + "(«DNS» → «Дополнительно» → «Игнорировать DNS в маршрутах»). "
            + "Не выключай этот флаг без согласия пользователя.";

        if (message.Contains("ignoreRouteDns = true", StringComparison.Ordinal))
            return message;

        return string.IsNullOrEmpty(message) ? warning : $"{message} {warning}";
    }

    public ModActionResult RemoveUserRule(string? match = null, string? value = null, int? index = null)
    {
        var file = UserRulesFile.Load(UserRulesFile.DefaultPath);

        if (index.HasValue)
        {
            var removed = file.RemoveAt(index.Value);
            if (removed is null)
                return new ModActionResult(false, $"Запись с индексом {index.Value} не найдена.");

            file.Save();
            _log($"удалено правило #{index.Value} ({FormatMatchKind(removed.Match)}:{removed.Value})");
            return new ModActionResult(true, $"Удалено правило {FormatMatchKind(removed.Match)}:{removed.Value}.", NeedsRestart: true);
        }

        if (string.IsNullOrWhiteSpace(match) || string.IsNullOrWhiteSpace(value))
            return new ModActionResult(false, "Укажите либо index, либо пару match + value.");

        if (!TryParseMatchKind(match, out var kind))
            return new ModActionResult(false, $"Неизвестный тип правила «{match}».");

        if (!file.Remove(kind, value))
            return new ModActionResult(false, $"Правило {FormatMatchKind(kind)}:{value} не найдено в rules.user.yaml.");

        file.Save();
        _log($"удалено правило {FormatMatchKind(kind)}:{value}");
        return new ModActionResult(true, $"Удалено правило {FormatMatchKind(kind)}:{value}.", NeedsRestart: true);
    }

    public ModActionResult MoveUserRule(int fromIndex, int toIndex)
    {
        var file = UserRulesFile.Load(UserRulesFile.DefaultPath);
        if (!file.Move(fromIndex, toIndex))
            return new ModActionResult(false, $"Некорректные индексы перемещения: {fromIndex} → {toIndex} (всего записей {file.Entries.Count}).");

        file.Save();
        _log($"перемещено правило {fromIndex} → {toIndex}");
        return new ModActionResult(true, $"Правило перемещено с позиции {fromIndex} на {toIndex}.", NeedsRestart: true);
    }

    public ModActionResult ToggleUserRule(int index, bool? enabled = null)
    {
        var file = UserRulesFile.Load(UserRulesFile.DefaultPath);
        if (index < 0 || index >= file.Entries.Count)
            return new ModActionResult(false, $"Запись с индексом {index} не найдена.");

        var current = file.Entries[index];
        bool target = enabled ?? !current.Enabled;
        if (current.Enabled != target)
        {
            file.ReplaceAt(index, current with { Enabled = target });
            file.Save();
        }

        _log($"правило #{index} ({current.Value}): enabled={target}");
        return new ModActionResult(true, $"Правило «{current.Value}» {(target ? "включено" : "отключено")}.", NeedsRestart: true);
    }

    public ModActionResult SetServicePartRoute(string serviceOrList, string? partName, string mode, string? recipe = null, string? server = null) =>
        SetServicePartRouteExtended(serviceOrList, partName, mode, recipe, udpRecipe: null, server, dns: null);

    public ModActionResult SetServicePartRouteWithDns(
        string serviceOrList,
        string? partName,
        string mode,
        string? recipe = null,
        string? server = null,
        string? dns = null) =>
        SetServicePartRouteExtended(serviceOrList, partName, mode, recipe, udpRecipe: null, server, dns);

    public ModActionResult SetServicePartRouteExtended(
        string serviceOrList,
        string? partName,
        string mode,
        string? recipe = null,
        string? udpRecipe = null,
        string? server = null,
        string? dns = null)
    {
        if (string.IsNullOrWhiteSpace(serviceOrList))
            return new ModActionResult(false, "Не указан сервис или список.");

        var query = serviceOrList.Trim();
        ServicePart? foundPart = null;
        string? foundService = null;

        foreach (var srv in ServiceCatalog.All)
        {
            foreach (var part in srv.Parts)
            {
                if (string.Equals(part.List, query, StringComparison.OrdinalIgnoreCase))
                {
                    foundPart = part;
                    foundService = srv.Name;
                    break;
                }

                if (string.Equals(srv.Name, query, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(partName)
                        || string.Equals(part.Name, partName.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    foundPart = part;
                    foundService = srv.Name;
                    break;
                }
            }

            if (foundPart is not null)
                break;
        }

        if (foundPart is null)
            return new ModActionResult(false, $"Сервис/часть «{serviceOrList}» {(partName is null ? "" : $"/ «{partName}» ")}не найдена в каталоге.");

        var match = foundPart.ByAddress ? MatchKind.IpSet : MatchKind.HostList;
        var modeKey = (mode ?? string.Empty).Trim().ToLowerInvariant();

        if (modeKey is "default" or "reset" or "по умолчанию" or "сброс")
        {
            var file = UserRulesFile.Load(UserRulesFile.DefaultPath);
            file.Remove(match, foundPart.List);
            file.Save();
            _log($"маршрут «{foundService} / {foundPart.Name}» сброшен к заводскому");
            return new ModActionResult(true, $"Маршрут «{foundService} / {foundPart.Name}» сброшен к значению по умолчанию.", NeedsRestart: true);
        }

        var res = SetUserRule(new ModSetRuleRequest
        {
            Match = FormatMatchKind(match),
            Value = foundPart.List,
            Mode = mode ?? string.Empty,
            Recipe = recipe,
            UdpRecipe = udpRecipe,
            Server = server,
            Dns = dns,
            Before = foundPart.Within,
        });
        return res.Ok ? res with { Message = AppendIgnoreRouteDnsWarning(res.Message, dns) } : res;
    }

    public IReadOnlyList<ModProgramRouteInfo> ListProgramRoutes()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var rules = UserRulesFile.Load(UserRulesFile.DefaultPath);
        var result = new List<ModProgramRouteInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Единые правила по программам (MatchKind.Process, 17.12).
        foreach (var entry in rules.Entries.Where(e => e.Match == MatchKind.Process))
        {
            var program = ProgramRoutes.Normalize(entry.Value) ?? entry.Value.Trim();
            if (!seen.Add(program))
                continue;

            var dPath = ProgramRoutes.DomainsPath(program);
            var aPath = ProgramRoutes.AddressesPath(program);
            var modeWord = entry.Off ? "off" : FormatRoutingMode(entry.Mode);
            var autoFill = ProgramRoutes.IsAutoFillEnabled(settings, program);

            result.Add(new ModProgramRouteInfo(
                program,
                autoFill,
                dPath,
                modeWord,
                entry.Off,
                entry.Off ? null : entry.Recipe,
                entry.Off ? null : entry.Server,
                ProgramRoutes.Entries(dPath),
                aPath,
                modeWord,
                entry.Off,
                entry.Off ? null : entry.Server,
                ProgramRoutes.Entries(aPath),
                IsUnified: true,
                Mode: modeWord,
                Recipe: entry.Off ? null : entry.Recipe,
                UdpRecipe: entry.Off ? null : entry.UdpRecipe,
                Server: entry.Off ? null : entry.Server));
        }

        // 2. Оставшиеся смешанные старые папки из settings.ProgramRoutes.
        foreach (var pr in settings.ProgramRoutes)
        {
            if (!seen.Add(pr.Program) || !ProgramRoutes.HasLegacyLists(rules.Entries, pr.Program))
                continue;

            var dPath = ProgramRoutes.DomainsPath(pr.Program);
            var aPath = ProgramRoutes.AddressesPath(pr.Program);

            var dRule = rules.Entries.FirstOrDefault(e => e.Match == MatchKind.HostList && e.Matches(dPath));
            var aRule = rules.Entries.FirstOrDefault(e => e.Match == MatchKind.HostList && e.Matches(aPath));

            result.Add(new ModProgramRouteInfo(
                pr.Program,
                pr.AutoFill,
                dPath,
                dRule is null || dRule.Off ? "off" : FormatRoutingMode(dRule.Mode),
                dRule is null || dRule.Off,
                dRule?.Recipe,
                dRule?.Server,
                ProgramRoutes.Entries(dPath),
                aPath,
                aRule is null || aRule.Off ? "off" : FormatRoutingMode(aRule.Mode),
                aRule is null || aRule.Off,
                aRule?.Server,
                ProgramRoutes.Entries(aPath),
                IsUnified: false)
            {
                DomainsDns = dRule?.Dns,
            });
        }

        return result;
    }

    public ModActionResult AddProgramRoute(
        string programExe,
        bool autoFill = true,
        string? domainsMode = null,
        string? addressesMode = null,
        string? domainsRecipe = null,
        string? server = null,
        IReadOnlyList<string>? initialDomains = null,
        IReadOnlyList<string>? initialAddresses = null) =>
        AddProgramRouteWithDns(
            programExe,
            autoFill,
            domainsMode,
            addressesMode,
            domainsRecipe,
            server,
            initialDomains,
            initialAddresses,
            domainsDns: null);

    public ModActionResult AddProgramRouteWithDns(
        string programExe,
        bool autoFill = true,
        string? domainsMode = null,
        string? addressesMode = null,
        string? domainsRecipe = null,
        string? server = null,
        IReadOnlyList<string>? initialDomains = null,
        IReadOnlyList<string>? initialAddresses = null,
        string? domainsDns = null) =>
        AddProgramRouteWithPosition(
            programExe,
            autoFill,
            domainsMode,
            addressesMode,
            domainsRecipe,
            server,
            initialDomains,
            initialAddresses,
            domainsDns,
            position: null);

    public ModActionResult AddProgramRouteWithPosition(
        string programExe,
        bool autoFill = true,
        string? domainsMode = null,
        string? addressesMode = null,
        string? domainsRecipe = null,
        string? server = null,
        IReadOnlyList<string>? initialDomains = null,
        IReadOnlyList<string>? initialAddresses = null,
        string? domainsDns = null,
        string? position = null)
    {
        if (!TryParsePosition(position, defaultPrepend: true, out var prepend, out var posErr))
            return new ModActionResult(false, posErr!);

        var normalized = ProgramRoutes.Normalize(programExe);
        if (normalized is null)
            return new ModActionResult(false, $"«{programExe}» не похоже на имя программы (*.exe).");

        // Если явно запрошены два разных режима для доменов и адресов — сохраняем прежнюю смешанную папку.
        bool mixedRequest = !string.IsNullOrWhiteSpace(domainsMode)
            && !string.IsNullOrWhiteSpace(addressesMode)
            && !string.Equals(domainsMode.Trim(), addressesMode.Trim(), StringComparison.OrdinalIgnoreCase);

        if (mixedRequest)
        {
            bool createdLegacy = ProgramRoutes.Add(normalized, AppSettings.DefaultPath, UserRulesFile.DefaultPath);
            if (!createdLegacy)
            {
                return UpdateProgramRouteWithDns(
                    normalized,
                    autoFill: autoFill,
                    domainsMode: domainsMode,
                    addressesMode: addressesMode,
                    domainsRecipe: domainsRecipe,
                    server: server,
                    addDomains: initialDomains,
                    addAddresses: initialAddresses,
                    domainsDns: domainsDns);
            }

            if (!prepend)
            {
                var rulesFile = UserRulesFile.Load(UserRulesFile.DefaultPath);
                var domIdx = rulesFile.Entries.ToList().FindIndex(e => e.Match == MatchKind.HostList && e.Matches(ProgramRoutes.DomainsPath(normalized)));
                if (domIdx >= 0)
                    rulesFile.Move(domIdx, rulesFile.Entries.Count - 1);
                var addrIdx = rulesFile.Entries.ToList().FindIndex(e => e.Match == MatchKind.HostList && e.Matches(ProgramRoutes.AddressesPath(normalized)));
                if (addrIdx >= 0)
                    rulesFile.Move(addrIdx, rulesFile.Entries.Count - 1);
                rulesFile.Save();
            }

            if (!autoFill)
                ProgramRoutes.SetAutoFill(normalized, false, AppSettings.DefaultPath);

            var legacyUpdate = UpdateProgramRouteWithDns(
                normalized,
                autoFill: autoFill,
                domainsMode: domainsMode,
                addressesMode: addressesMode,
                domainsRecipe: domainsRecipe,
                server: server,
                addDomains: initialDomains,
                addAddresses: initialAddresses,
                domainsDns: domainsDns);

            if (!legacyUpdate.Ok)
                return legacyUpdate;

            _log($"добавлена смешанная папка программы «{normalized}» (autoFill={autoFill})");
            return new ModActionResult(
                true,
                AppendIgnoreRouteDnsWarning($"Добавлена папка программы «{normalized}». {legacyUpdate.Message}", domainsDns),
                NeedsRestart: true);
        }

        bool created = ProgramRoutes.AddProcess(normalized, AppSettings.DefaultPath, UserRulesFile.DefaultPath, prepend: prepend);
        if (!autoFill)
            ProgramRoutes.SetAutoFill(normalized, false, AppSettings.DefaultPath);

        var update = UpdateProgramRouteWithDns(
            normalized,
            autoFill: autoFill,
            domainsMode: domainsMode ?? addressesMode,
            addressesMode: null,
            domainsRecipe: domainsRecipe,
            server: server,
            addDomains: initialDomains,
            addAddresses: initialAddresses,
            domainsDns: domainsDns);

        if (!update.Ok)
            return update;

        _log($"{(created ? "добавлено" : "обновлено")} единое правило программы «{normalized}» (autoFill={autoFill})");
        return new ModActionResult(
            true,
            $"{(created ? "Добавлена" : "Обновлена")} программа «{normalized}» (единое правило). {update.Message}",
            NeedsRestart: true);
    }

    public ModActionResult UpdateProgramRoute(
        string programExe,
        bool? autoFill = null,
        string? domainsMode = null,
        string? addressesMode = null,
        string? domainsRecipe = null,
        string? server = null,
        IReadOnlyList<string>? addDomains = null,
        IReadOnlyList<string>? removeDomains = null,
        IReadOnlyList<string>? addAddresses = null,
        IReadOnlyList<string>? removeAddresses = null) =>
        UpdateProgramRouteWithDns(
            programExe,
            autoFill,
            domainsMode,
            addressesMode,
            domainsRecipe,
            server,
            addDomains,
            removeDomains,
            addAddresses,
            removeAddresses,
            domainsDns: null);

    public ModActionResult UpdateProgramRouteWithDns(
        string programExe,
        bool? autoFill = null,
        string? domainsMode = null,
        string? addressesMode = null,
        string? domainsRecipe = null,
        string? server = null,
        IReadOnlyList<string>? addDomains = null,
        IReadOnlyList<string>? removeDomains = null,
        IReadOnlyList<string>? addAddresses = null,
        IReadOnlyList<string>? removeAddresses = null,
        string? domainsDns = null)
    {
        var normalized = ProgramRoutes.Normalize(programExe);
        if (normalized is null)
            return new ModActionResult(false, $"«{programExe}» не похоже на имя программы (*.exe).");

        var rules = UserRulesFile.Load(UserRulesFile.DefaultPath);
        var processRule = rules.Entries.FirstOrDefault(e =>
            e.Match == MatchKind.Process && string.Equals(e.Value, normalized, StringComparison.OrdinalIgnoreCase));

        var dPath = ProgramRoutes.DomainsPath(normalized);
        var aPath = ProgramRoutes.AddressesPath(normalized);

        if (processRule is not null)
        {
            if (autoFill.HasValue)
                ProgramRoutes.SetAutoFill(normalized, autoFill.Value, AppSettings.DefaultPath);

            if (addDomains is { Count: > 0 } || removeDomains is { Count: > 0 }
                || addAddresses is { Count: > 0 } || removeAddresses is { Count: > 0 })
            {
                ProgramRoutes.EnsureLists(normalized);

                if (addDomains is { Count: > 0 } || removeDomains is { Count: > 0 })
                    EditOwnListFile(dPath, addDomains, removeDomains, isAddressList: false);

                if (addAddresses is { Count: > 0 } || removeAddresses is { Count: > 0 })
                    EditOwnListFile(aPath, addAddresses, removeAddresses, isAddressList: true);
            }

            var unifiedMode = !string.IsNullOrWhiteSpace(domainsMode) ? domainsMode : addressesMode;
            if (!string.IsNullOrWhiteSpace(unifiedMode) || domainsRecipe is not null || server is not null)
            {
                var effectiveMode = !string.IsNullOrWhiteSpace(unifiedMode)
                    ? unifiedMode
                    : (processRule.Off ? "off" : processRule.Mode.ToString().ToLowerInvariant());
                var res = SetUserRule(new ModSetRuleRequest
                {
                    Match = "process",
                    Value = normalized,
                    Mode = effectiveMode,
                    Recipe = domainsRecipe is not null
                        ? (string.IsNullOrWhiteSpace(domainsRecipe) ? null : domainsRecipe)
                        : (processRule.Off ? null : processRule.Recipe),
                    UdpRecipe = processRule.Off ? null : processRule.UdpRecipe,
                    Server = server is not null
                        ? (string.IsNullOrWhiteSpace(server) ? null : server)
                        : (processRule.Off ? null : processRule.Server),
                });
                if (!res.Ok)
                    return res;
            }

            _log($"обновлён маршрут программы «{normalized}»");
            var msg = $"Маршрут программы «{normalized}» обновлён.";
            if (!string.IsNullOrWhiteSpace(domainsDns))
            {
                msg += " Примечание: аргумент domainsDns не применяется к единому правилу процесса (MatchKind.Process) — "
                    + "в sing-box DNS маршрутизируется по доменам. Назначьте dns: точечно домену или списку через set_user_rule / save_own_list.";
            }

            return new ModActionResult(true, msg, NeedsRestart: true);
        }

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        if (!settings.ProgramRoutes.Any(p => string.Equals(p.Program, normalized, StringComparison.OrdinalIgnoreCase)))
            return new ModActionResult(false, $"Программа «{normalized}» не добавлена в «Маршруты». Сначала вызовите добавление программы.");

        if (autoFill.HasValue)
            ProgramRoutes.SetAutoFill(normalized, autoFill.Value, AppSettings.DefaultPath);

        if (addDomains is { Count: > 0 } || removeDomains is { Count: > 0 })
            EditOwnListFile(dPath, addDomains, removeDomains, isAddressList: false);

        if (addAddresses is { Count: > 0 } || removeAddresses is { Count: > 0 })
            EditOwnListFile(aPath, addAddresses, removeAddresses, isAddressList: true);

        if (!string.IsNullOrWhiteSpace(domainsMode))
        {
            var res = SetUserRule(new ModSetRuleRequest
            {
                Match = "hostlist",
                Value = dPath,
                Mode = domainsMode,
                Recipe = domainsRecipe,
                Server = server,
                Dns = domainsDns,
            });
            if (!res.Ok)
                return res;
        }
        else if (domainsDns is not null)
        {
            var currentRules = UserRulesFile.Load(UserRulesFile.DefaultPath);
            var existing = currentRules.Entries.FirstOrDefault(e => e.Match == MatchKind.HostList && e.Matches(dPath));
            if (existing is null || existing.Off)
                return new ModActionResult(false, $"Для доменов программы «{normalized}» сначала включите режим (domainsMode), прежде чем задавать domainsDns.");

            var res = SetUserRule(new ModSetRuleRequest
            {
                Match = "hostlist",
                Value = dPath,
                Mode = FormatRoutingMode(existing.Mode),
                Recipe = domainsRecipe ?? existing.Recipe,
                Server = server ?? existing.Server,
                Dns = domainsDns,
            });
            if (!res.Ok)
                return res;
        }

        if (!string.IsNullOrWhiteSpace(addressesMode))
        {
            var res = SetUserRule(new ModSetRuleRequest
            {
                Match = "hostlist",
                Value = aPath,
                Mode = addressesMode,
                Server = server,
            });
            if (!res.Ok)
                return res;
        }

        _log($"обновлён маршрут программы «{normalized}»");
        return new ModActionResult(
            true,
            AppendIgnoreRouteDnsWarning($"Маршрут программы «{normalized}» обновлён.", domainsDns, settings),
            NeedsRestart: true);
    }

    public ModActionResult RemoveProgramRoute(string programExe)
    {
        var normalized = ProgramRoutes.Normalize(programExe);
        if (normalized is null)
            return new ModActionResult(false, $"«{programExe}» не похоже на имя программы (*.exe).");

        ProgramRoutes.RemoveProcess(normalized, AppSettings.DefaultPath, UserRulesFile.DefaultPath);
        _log($"удалён маршрут программы «{normalized}»");
        return new ModActionResult(true, $"Программа «{normalized}» и её списки удалены.", NeedsRestart: true);
    }

    public IReadOnlyList<ModOwnListInfo> ListOwnLists()
    {
        var rules = UserRulesFile.Load(UserRulesFile.DefaultPath);
        var rootDir = Path.GetFullPath(Path.Combine("config", "lists", "own"));
        var result = new List<ModOwnListInfo>();

        if (!Directory.Exists(rootDir))
            return result;

        foreach (var file in Directory.EnumerateFiles(rootDir, "*.txt", SearchOption.TopDirectoryOnly).OrderBy(p => p))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var listPath = OwnLists.PathFor(name);
            var rule = rules.Entries.FirstOrDefault(e => e.Match == MatchKind.HostList && e.Matches(listPath));

            result.Add(new ModOwnListInfo(
                name,
                listPath,
                rule is null ? null : (rule.Off ? "off" : FormatRoutingMode(rule.Mode)),
                rule?.Off ?? false,
                rule?.Recipe,
                rule?.Server,
                OwnLists.Names(listPath))
            {
                Dns = rule?.Dns,
            });
        }

        return result;
    }

    public ModActionResult SaveOwnList(
        string name,
        IReadOnlyList<string> entries,
        bool replace = false,
        string? mode = null,
        string? recipe = null,
        string? server = null) =>
        SaveOwnListWithDns(name, entries, replace, mode, recipe, server, dns: null);

    public ModActionResult SaveOwnListWithDns(
        string name,
        IReadOnlyList<string> entries,
        bool replace = false,
        string? mode = null,
        string? recipe = null,
        string? server = null,
        string? dns = null) =>
        SaveOwnListWithPosition(name, entries, replace, mode, recipe, server, dns, position: null);

    public ModActionResult SaveOwnListWithPosition(
        string name,
        IReadOnlyList<string> entries,
        bool replace = false,
        string? mode = null,
        string? recipe = null,
        string? server = null,
        string? dns = null,
        string? position = null)
    {
        if (!TryParsePosition(position, defaultPrepend: true, out _, out var posErr))
            return new ModActionResult(false, posErr!);

        var cleanName = OwnLists.Normalize(name);
        if (cleanName is null)
            return new ModActionResult(false, $"Недопустимое название списка «{name}».");

        var listPath = OwnLists.PathFor(cleanName);
        var cleaned = entries
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim().TrimStart('*', '.'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!OwnLists.Exists(cleanName))
        {
            OwnLists.Create(cleanName, cleaned);
        }
        else if (replace)
        {
            var existing = OwnLists.Names(listPath);
            EditOwnListFile(listPath, cleaned, existing.Except(cleaned, StringComparer.OrdinalIgnoreCase).ToList(), isAddressList: false);
        }
        else
        {
            EditOwnListFile(listPath, cleaned, null, isAddressList: false);
        }

        string? ruleNote = null;
        if (!string.IsNullOrWhiteSpace(mode))
        {
            var r = SetUserRule(new ModSetRuleRequest
            {
                Match = "hostlist",
                Value = listPath,
                Mode = mode,
                Recipe = recipe,
                Server = server,
                Dns = dns,
                Position = position,
            });
            if (!r.Ok)
                return r;
            ruleNote = ExtractShadowWarning(r.Message);
        }
        else if (dns is not null)
        {
            var rules = UserRulesFile.Load(UserRulesFile.DefaultPath);
            var existing = rules.Entries.FirstOrDefault(e => e.Match == MatchKind.HostList && e.Matches(listPath));
            if (existing is null || existing.Off)
                return new ModActionResult(false, $"Чтобы задать dns для своего списка «{cleanName}», укажите также mode (proxy, desync или direct).");

            var r = SetUserRule(new ModSetRuleRequest
            {
                Match = "hostlist",
                Value = listPath,
                Mode = FormatRoutingMode(existing.Mode),
                Recipe = recipe ?? existing.Recipe,
                Server = server ?? existing.Server,
                Dns = dns,
                Position = position,
            });
            if (!r.Ok)
                return r;
            ruleNote = ExtractShadowWarning(r.Message);
        }

        _log($"сохранён свой список «{cleanName}» ({cleaned.Count} записей)");
        var msg = AppendIgnoreRouteDnsWarning($"Список «{cleanName}» ({listPath}) сохранён.", dns);
        if (ruleNote is not null)
            msg = $"{msg} {ruleNote}";

        return new ModActionResult(true, msg, NeedsRestart: true);
    }

    public ModRouteConflictsResult CheckRouteConflicts()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var userRules = UserRulesFile.Load(UserRulesFile.DefaultPath);
        var pins = HostsEditor.Pins().Keys.ToList();
        var clashes = RouteClashes.FromRules(userRules.Entries, pins, openToDesync: HostsEditor.DesyncPins());
        var (engine, _) = RuleSetExpander.LoadFor(settings);
        var shadow = RouteShadowing.Analyze(engine.RuleSet, userRules.Entries);

        return new ModRouteConflictsResult(
            UserRuleCount: userRules.Entries.Count(e => e.Enabled),
            PinCount: pins.Count,
            PinClashes: clashes.Select(c => new ModRoutePinClashInfo(c.Name, c.Outcome)).ToList(),
            ShadowConflicts: shadow.Conflicts.Select(MapShadowConflict).ToList(),
            MutualCycles: shadow.Cycles.Select(MapShadowConflict).ToList(),
            HasAutoFixable: shadow.CanAutoFix);
    }

    public ModFixRouteOrderResult FixRouteOrder()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var file = UserRulesFile.Load(UserRulesFile.DefaultPath);
        var (engine, _) = RuleSetExpander.LoadFor(settings);
        var result = RouteShadowing.FixOrder(file, engine.RuleSet);

        if (result.MovedCount > 0)
        {
            file.Save();
            _log($"автопочинка порядка правил: переставлено {result.MovedCount}");
        }

        var parts = new List<string>();
        if (result.MovedCount > 0)
            parts.Add($"Переставлено правил: {result.MovedCount}. Применится после перезапуска движков.");
        else
            parts.Add("Автоматически переставлять нечего.");

        if (result.Cycles.Count > 0)
            parts.Add($"Взаимных циклов между списками: {result.Cycles.Count} (разделите пересекающиеся домены).");

        if (result.RemainingConflicts.Count > 0)
            parts.Add($"Осталось неразрешимых перекрытий (разные слои или точные дубли): {result.RemainingConflicts.Count}.");

        return new ModFixRouteOrderResult(
            Ok: true,
            MovedCount: result.MovedCount,
            RemainingConflicts: result.RemainingConflicts.Select(MapShadowConflict).ToList(),
            MutualCycles: result.Cycles.Select(MapShadowConflict).ToList(),
            Message: string.Join(" ", parts),
            NeedsRestart: result.MovedCount > 0);
    }

    private static ModRouteShadowConflictInfo MapShadowConflict(RouteShadowConflict c) => new(
        Kind: c.Kind.ToString(),
        BlockedOrdinal: c.ShadowedPosition,
        BlockedMatch: FormatMatchKind(c.ShadowedMatch),
        BlockedValue: c.ShadowedValue,
        BlockedPattern: c.SampleDomain,
        ShadowingOrdinal: c.BlockerPosition,
        ShadowingMatch: FormatMatchKind(c.BlockerMatch),
        ShadowingValue: c.BlockerValue,
        ShadowingPattern: c.BlockerDomain,
        SameTier: c.SameTier,
        CanAutoFix: c.CanAutoFix,
        Reason: c.Reason);

    private static bool TryParsePosition(string? position, bool defaultPrepend, out bool prepend, out string? error)
    {
        if (string.IsNullOrWhiteSpace(position))
        {
            prepend = defaultPrepend;
            error = null;
            return true;
        }

        switch (position.Trim().ToLowerInvariant())
        {
            case "top" or "start" or "first" or "в начало" or "начало":
                prepend = true;
                error = null;
                return true;
            case "bottom" or "end" or "last" or "в конец" or "конец":
                prepend = false;
                error = null;
                return true;
            default:
                prepend = defaultPrepend;
                error = $"Неизвестная позиция «{position}». Доступно: top, bottom.";
                return false;
        }
    }

    private static string AppendShadowingWarning(string message, MatchKind match, string value, AppSettings settings)
    {
        if (match is not (MatchKind.Domain or MatchKind.HostList))
            return message;

        try
        {
            var userRules = UserRulesFile.Load(UserRulesFile.DefaultPath);
            var (engine, _) = RuleSetExpander.LoadFor(settings);
            var report = RouteShadowing.Analyze(engine.RuleSet, userRules.Entries);

            if (!report.HasConflicts && report.Cycles.Count == 0)
                return message;

            var hit = report.Conflicts.Concat(report.Cycles)
                .FirstOrDefault(c =>
                    (c.ShadowedMatch == match && string.Equals(c.ShadowedValue, value, StringComparison.OrdinalIgnoreCase))
                    || (c.BlockerMatch == match && string.Equals(c.BlockerValue, value, StringComparison.OrdinalIgnoreCase)));

            if (hit is null)
                return message;

            return $"{message} Внимание: обнаружено перекрытие приоритета — {hit.Reason} (проверь check_route_conflicts или исправь через fix_route_order).";
        }
        catch
        {
            return message;
        }
    }

    private static string? ExtractShadowWarning(string message)
    {
        const string marker = "Внимание: обнаружено перекрытие приоритета";
        int idx = message.IndexOf(marker, StringComparison.Ordinal);
        return idx >= 0 ? message[idx..] : null;
    }

    public ModActionResult RemoveOwnList(string name)
    {
        var cleanName = OwnLists.Normalize(name);
        if (cleanName is null)
            return new ModActionResult(false, $"Недопустимое название списка «{name}».");

        var listPath = OwnLists.PathFor(cleanName);
        var rules = UserRulesFile.Load(UserRulesFile.DefaultPath);
        rules.Remove(MatchKind.HostList, listPath);
        rules.Save();

        OwnLists.Delete(listPath);
        _log($"удалён свой список «{cleanName}»");
        return new ModActionResult(true, $"Список «{cleanName}» и его правило удалены.", NeedsRestart: true);
    }

    // -------------------------------------------------------------------------
    // Изменение настроек и пулов
    // -------------------------------------------------------------------------

    public ModActionResult UpdateSettings(ModSettingsPatch patch)
    {
        AppSettings? updated;
        List<string> changed;
        bool applyAdapterDns;
        bool clearServerMemory;
        string? error;

        lock (_configEditSync)
        {
            var current = AppSettings.Load(AppSettings.DefaultPath);
            (updated, changed, applyAdapterDns, clearServerMemory, error) = ApplySettingsPatch(current, patch);
            if (error is not null || updated is null)
                return new ModActionResult(false, error ?? "Некорректные параметры настроек.");

            if (changed.Count == 0 && !clearServerMemory)
                return new ModActionResult(true, "Изменений в настройках не передано.", NeedsRestart: false);

            if (changed.Count > 0)
            {
                updated.Save(AppSettings.DefaultPath);
                _log("обновлены настройки: " + string.Join(", ", changed));
            }
        }

        string extraNote = string.Empty;
        if (clearServerMemory)
        {
            try
            {
                ServerMemory.ClearAll();
                _log("очищена память замеров серверов");
                extraNote += " Память замеров серверов очищена.";
            }
            catch (Exception ex)
            {
                extraNote += " Ошибка очистки памяти замеров: " + ex.GetBaseException().Message;
            }
        }

        if (applyAdapterDns)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var dnsRes = AdapterDns.ApplyAsync(updated, cts.Token).GetAwaiter().GetResult();
                var desc = dnsRes.Describe(updated.AdapterDns);
                _log("AdapterDns: " + desc);
                extraNote += " DNS адаптеров: " + desc;
            }
            catch (Exception ex)
            {
                extraNote += " Ошибка применения AdapterDns: " + ex.GetBaseException().Message;
            }
        }

        var summary = changed.Count > 0
            ? "Настройки сохранены: " + string.Join(", ", changed) + "." + extraNote
            : extraNote.Trim();

        return new ModActionResult(true, summary, NeedsRestart: true);
    }

    internal static (AppSettings? Updated, List<string> Changed, bool ApplyAdapterDns, bool ClearServerMemory, string? Error) ApplySettingsPatch(
        AppSettings current,
        ModSettingsPatch patch)
    {
        var updated = current;
        var changed = new List<string>();
        bool applyAdapterDns = false;
        bool clearServerMemory = patch.ClearServerMemory == true;

        static (AppSettings?, List<string>, bool, bool, string?) Fail(string message) =>
            (null, [], false, false, message);

        if (!string.IsNullOrWhiteSpace(patch.Mode))
        {
            if (!Enum.TryParse<OperatingMode>(patch.Mode.Trim(), ignoreCase: true, out var parsedMode) || !Enum.IsDefined(parsedMode))
                return Fail($"Неизвестный режим «{patch.Mode}». Доступно: Selective, ProxyAll, ProxyStrict, DesyncOnly, Bypass.");

            updated = updated.With(EngineChoice.FromMode(parsedMode));
            changed.Add($"Mode={parsedMode}");
        }

        if (patch.DesyncEnabled.HasValue || patch.TunnelEnabled.HasValue || patch.IgnoreExclusions.HasValue)
        {
            var e = updated.Engines;
            updated = updated.With(new EngineChoice
            {
                Desync = patch.DesyncEnabled ?? e.Desync,
                Tunnel = patch.TunnelEnabled ?? e.Tunnel,
                IgnoreExclusions = patch.IgnoreExclusions ?? e.IgnoreExclusions,
            });
            changed.Add($"Engines={updated.Engines.Describe()}");
        }

        if (patch.PresetName is not null)
        {
            var name = patch.PresetName.Trim();
            if (name.Length > 0 && ZapretPaths.FindPreset(name) is null)
                return Fail($"Пресет «{name}» не найден.");

            updated = updated with { PresetName = name.Length == 0 ? null : name };
            changed.Add($"Preset={name}");
        }

        if (patch.GameFilter.HasValue)
        {
            updated = updated with { GameFilter = patch.GameFilter.Value, GameFilterReset = true };
            changed.Add($"GameFilter={patch.GameFilter.Value}");
        }

        if (!string.IsNullOrWhiteSpace(patch.CaptureWidth))
        {
            if (!Enum.TryParse<CaptureWidth>(patch.CaptureWidth.Trim(), ignoreCase: true, out var cw) || !Enum.IsDefined(cw))
                return Fail($"Неизвестная ширина перехвата «{patch.CaptureWidth}». Доступно: Preset, Sites, All.");

            updated = updated with { Capture = cw };
            changed.Add($"Capture={cw}");
        }

        if (patch.ClearAllFakeSwaps == true)
        {
            updated = updated with { FakeSwaps = [] };
            changed.Add("FakeSwaps=clear");
        }

        if (patch.ClearFakeSwap is { } clearSwap)
        {
            var preset = string.IsNullOrWhiteSpace(clearSwap.Preset) ? (updated.PresetName ?? AppSettings.DefaultPresetName) : clearSwap.Preset.Trim();
            var filtered = updated.FakeSwaps.Where(f =>
                !(string.Equals(f.Preset, preset, StringComparison.OrdinalIgnoreCase)
                  && string.Equals(f.Section, clearSwap.Section, StringComparison.OrdinalIgnoreCase)
                  && (clearSwap.Slot < 0 || f.Slot == clearSwap.Slot))).ToList();
            updated = updated with { FakeSwaps = filtered };
            changed.Add($"FakeSwap-=({clearSwap.Section})");
        }

        if (patch.SetFakeSwap is { } setSwap)
        {
            if (string.IsNullOrWhiteSpace(setSwap.Section) || string.IsNullOrWhiteSpace(setSwap.Blob) || setSwap.Slot < 0)
                return (null, [], false, false, "Для SetFakeSwap требуются непустые Section, Blob и Slot >= 0.");

            var preset = string.IsNullOrWhiteSpace(setSwap.Preset) ? (updated.PresetName ?? AppSettings.DefaultPresetName) : setSwap.Preset.Trim();
            var list = updated.FakeSwaps.Where(f =>
                !(string.Equals(f.Preset, preset, StringComparison.OrdinalIgnoreCase)
                  && string.Equals(f.Section, setSwap.Section, StringComparison.OrdinalIgnoreCase)
                  && f.Slot == setSwap.Slot)).ToList();
            list.Add(new FakeSwap(preset, setSwap.Section.Trim(), setSwap.Slot, setSwap.Blob.Trim()));
            updated = updated with { FakeSwaps = list };
            changed.Add($"FakeSwap+=({setSwap.Section}[{setSwap.Slot}]={setSwap.Blob})");
        }

        if (patch.ClearYoutubeTune == true)
        {
            updated = updated with { Youtube = null };
            changed.Add("Youtube=null");
        }
        else if (patch.YoutubeNodes.HasValue || patch.YoutubeDoubled.HasValue || patch.YoutubeFarMs.HasValue
            || patch.YoutubeDropQuic.HasValue || patch.YoutubeQuicUpgrade.HasValue)
        {
            var baseYt = updated.Youtube ?? new YoutubeTune();
            updated = updated with
            {
                Youtube = baseYt with
                {
                    Nodes = patch.YoutubeNodes ?? baseYt.Nodes,
                    Doubled = patch.YoutubeDoubled ?? baseYt.Doubled,
                    FarMs = patch.YoutubeFarMs.HasValue ? Math.Clamp(patch.YoutubeFarMs.Value, 5, 500) : baseYt.FarMs,
                    DropQuic = patch.YoutubeDropQuic ?? baseYt.DropQuic,
                    QuicUpgrade = patch.YoutubeQuicUpgrade ?? baseYt.QuicUpgrade,
                    Measured = DateTime.Now,
                },
            };
            changed.Add("Youtube=updated");
        }

        if (!string.IsNullOrWhiteSpace(patch.DnsVia))
        {
            if (!Enum.TryParse<DnsRoute>(patch.DnsVia.Trim(), ignoreCase: true, out var route) || !Enum.IsDefined(route))
                return Fail($"Неизвестный путь DNS «{patch.DnsVia}». Доступно: Auto, Direct, Tunnel.");

            updated = updated with { DnsVia = route, DnsMode = DnsModes.FromLegacyRoute(route) };
            changed.Add($"DnsVia={route}");
        }

        if (!string.IsNullOrWhiteSpace(patch.DnsMode))
        {
            if (!Enum.TryParse<DnsMode>(patch.DnsMode.Trim(), ignoreCase: true, out var dnsMode) || !Enum.IsDefined(dnsMode))
                return Fail($"Неизвестный режим DNS «{patch.DnsMode}». Доступно: Split, Tunnel, Direct.");

            updated = updated.WithDnsMode(dnsMode);
            changed.Add($"DnsMode={dnsMode}");
        }

        if (patch.DnsEngineInDesync.HasValue)
        {
            updated = updated with { DnsEngineInDesync = patch.DnsEngineInDesync.Value };
            changed.Add($"DnsEngineInDesync={patch.DnsEngineInDesync.Value}");
        }

        if (patch.DirectDnsServer is not null)
        {
            var direct = patch.DirectDnsServer.Trim();
            if (direct.Length > 0 && !IPAddress.TryParse(direct, out _))
                return Fail("DirectDnsServer должен быть IP-адресом или пустой строкой.");

            updated = updated with { DirectDnsServer = direct.Length == 0 ? null : direct };
            changed.Add($"DirectDns={direct}");
        }

        if (patch.TunnelDnsServer is not null)
        {
            var tunnel = patch.TunnelDnsServer.Trim();
            if (tunnel.Length > 0 && !IPAddress.TryParse(tunnel, out _))
                return Fail("TunnelDnsServer должен быть IP-адресом или пустой строкой.");

            updated = updated with { TunnelDnsServer = tunnel.Length == 0 ? null : tunnel };
            changed.Add($"TunnelDns={tunnel}");
        }

        if (!string.IsNullOrWhiteSpace(patch.DesyncDnsVia))
        {
            if (!Enum.TryParse<DesyncDnsRoute>(patch.DesyncDnsVia.Trim(), ignoreCase: true, out var desyncRoute) || !Enum.IsDefined(desyncRoute))
                return Fail($"Неизвестный путь DNS для десинка «{patch.DesyncDnsVia}». Доступно: Direct, Tunnel.");

            updated = updated with { DesyncDnsVia = desyncRoute };
            changed.Add($"DesyncDnsVia={desyncRoute}");
        }

        if (patch.AllowPlaintextTcpFallback.HasValue)
        {
            updated = updated with { AllowPlaintextTcpFallback = patch.AllowPlaintextTcpFallback.Value };
            changed.Add($"AllowPlaintextTcpFallback={patch.AllowPlaintextTcpFallback.Value}");
        }

        if (patch.AutoDesyncDirectDoh.HasValue)
        {
            updated = updated with { AutoDesyncDirectDoh = patch.AutoDesyncDirectDoh.Value };
            changed.Add($"AutoDesyncDirectDoh={patch.AutoDesyncDirectDoh.Value}");
        }

        if (patch.UseRouterForLocalZones.HasValue)
        {
            updated = updated with { UseRouterForLocalZones = patch.UseRouterForLocalZones.Value };
            changed.Add($"UseRouterForLocalZones={patch.UseRouterForLocalZones.Value}");
        }

        if (patch.IgnoreRouteDns.HasValue)
        {
            updated = updated with { IgnoreRouteDns = patch.IgnoreRouteDns.Value };
            changed.Add($"IgnoreRouteDns={patch.IgnoreRouteDns.Value}");
        }

        if (!string.IsNullOrWhiteSpace(patch.DnsServer))
        {
            var addr = patch.DnsServer.Trim();
            if (!IPAddress.TryParse(addr, out _))
                return Fail($"DnsServer должен быть IP-адресом, а не «{addr}».");

            updated = updated with { DnsServer = addr, DnsAuto = false };
            changed.Add($"DnsServer={addr}");
        }

        if (patch.SpareDnsServer is not null)
        {
            var spare = patch.SpareDnsServer.Trim();
            if (spare.Length > 0 && !IPAddress.TryParse(spare, out _))
                return Fail("SpareDnsServer должен быть IP-адресом или пустой строкой.");

            updated = updated with { SpareDnsServer = spare.Length == 0 ? null : spare };
            changed.Add($"SpareDns={spare}");
        }

        if (patch.DnsAuto.HasValue)
        {
            updated = updated with { DnsAuto = patch.DnsAuto.Value };
            changed.Add($"DnsAuto={patch.DnsAuto.Value}");
        }

        if (patch.DnsCrypt is not null)
        {
            var key = patch.DnsCrypt.Trim();
            if (key.Length == 0)
            {
                updated = updated with { DnsCrypt = null };
                changed.Add("DnsCrypt=off");
            }
            else if (NetZapret.Core.DnsCrypt.Parse(key) is { } mode)
            {
                updated = updated with { DnsCrypt = NetZapret.Core.DnsCrypt.Key(mode) };
                changed.Add($"DnsCrypt={mode}");
            }
            else
            {
                return Fail($"Неизвестный режим DnsCrypt «{key}». Доступно: dnscrypt, anonymized, odoh или пустая строка.");
            }
        }

        if (patch.UseRouterDns.HasValue)
        {
            updated = updated with { UseRouterDns = patch.UseRouterDns.Value };
            changed.Add($"UseRouterDns={patch.UseRouterDns.Value}");
        }

        if (!string.IsNullOrWhiteSpace(patch.RouterDnsAddress))
        {
            var routerIp = patch.RouterDnsAddress.Trim();
            if (!IPAddress.TryParse(routerIp, out _))
                return Fail($"Некорректный IP роутера «{routerIp}».");

            updated = updated with { RouterDnsAddress = routerIp };
            changed.Add($"RouterDns={routerIp}");
        }

        if (patch.DnsLeakGuard.HasValue)
        {
            updated = updated with { DnsLeakGuard = patch.DnsLeakGuard.Value };
            changed.Add($"DnsLeakGuard={patch.DnsLeakGuard.Value}");
        }

        if (!string.IsNullOrWhiteSpace(patch.AdapterDns))
        {
            if (!TryParseAdapterDnsMode(patch.AdapterDns, out var adapterMode))
                return Fail($"Неизвестный режим AdapterDns «{patch.AdapterDns}». Доступно: Keep, Automatic, Resolver.");

            updated = updated with { AdapterDns = adapterMode };
            changed.Add($"AdapterDns={adapterMode}");
            applyAdapterDns = adapterMode != AdapterDnsMode.Keep;
        }
        else if (!string.IsNullOrWhiteSpace(patch.DnsServer) && updated.AdapterDns == AdapterDnsMode.Resolver)
        {
            // Как на вкладке DNS: если в адаптерах вписан выбранный резолвер,
            // смена DnsServer обновляет адреса и на адаптерах.
            applyAdapterDns = true;
        }

        if (patch.AutoRepin.HasValue)
        {
            updated = updated with { AutoRepin = patch.AutoRepin.Value };
            changed.Add($"AutoRepin={patch.AutoRepin.Value}");
        }

        if (patch.ClearPreferredServer == true)
        {
            updated = updated with { PreferredServer = null };
            changed.Add("PreferredServer=auto");
        }
        else if (!string.IsNullOrWhiteSpace(patch.PreferredServer))
        {
            updated = updated with { PreferredServer = patch.PreferredServer.Trim() };
            changed.Add($"PreferredServer={updated.PreferredServer}");
        }

        if (patch.WarpCard.HasValue)
        {
            updated = patch.WarpCard.Value
                ? updated with { WarpCard = true }
                : updated with { WarpCard = false, WarpEnabled = false };
            changed.Add($"WarpCard={patch.WarpCard.Value}");
        }

        if (patch.WarpEnabled.HasValue)
        {
            updated = updated with
            {
                WarpEnabled = patch.WarpEnabled.Value,
                WarpCard = patch.WarpEnabled.Value ? true : updated.WarpCard,
            };
            changed.Add($"Warp={patch.WarpEnabled.Value}");
        }

        if (patch.BypassWhenTunnelDead.HasValue)
        {
            updated = updated with { BypassWhenTunnelDead = patch.BypassWhenTunnelDead.Value };
            changed.Add($"BypassWhenTunnelDead={patch.BypassWhenTunnelDead.Value}");
        }

        if (patch.KillSwitchCard.HasValue)
        {
            updated = patch.KillSwitchCard.Value
                ? updated with { KillSwitchCard = true }
                : updated with { KillSwitchCard = false, KillSwitch = false };
            changed.Add($"KillSwitchCard={patch.KillSwitchCard.Value}");
        }

        if (patch.KillSwitch.HasValue)
        {
            updated = updated with
            {
                KillSwitch = patch.KillSwitch.Value,
                KillSwitchCard = patch.KillSwitch.Value ? true : updated.KillSwitchCard,
            };
            changed.Add($"KillSwitch={patch.KillSwitch.Value}");
        }

        if (patch.ForeignExitsOnly.HasValue)
        {
            updated = updated with { ForeignExitsOnly = patch.ForeignExitsOnly.Value };
            changed.Add($"ForeignExitsOnly={patch.ForeignExitsOnly.Value}");
        }

        if (patch.StableFirst.HasValue)
        {
            updated = updated with { StableFirst = patch.StableFirst.Value };
            changed.Add($"StableFirst={patch.StableFirst.Value}");
        }

        if (patch.HideVpnFromRussianApps.HasValue)
        {
            updated = updated with { HideVpnFromRussianApps = patch.HideVpnFromRussianApps.Value };
            changed.Add($"HideVpnFromRussianApps={patch.HideVpnFromRussianApps.Value}");
        }

        if (patch.TunnelBypassPrograms is not null)
        {
            var cleaned = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in patch.TunnelBypassPrograms)
            {
                if (TunnelBypassPrograms.Normalize(raw) is not { } normalized)
                    return Fail($"«{raw}» не похоже на имя программы (*.exe) для списка «Программы мимо VPN».");

                if (seen.Add(normalized))
                    cleaned.Add(normalized);
            }

            updated = updated with { TunnelBypassPrograms = cleaned };
            changed.Add($"TunnelBypassPrograms=[{cleaned.Count}]");
        }

        if (patch.AddTunnelBypassPrograms is { Count: > 0 })
        {
            var added = new List<string>();
            foreach (var raw in patch.AddTunnelBypassPrograms)
            {
                var next = TunnelBypassPrograms.TryAdd(updated, raw, out var normalized, out bool alreadyExists);
                if (normalized is null)
                    return Fail($"«{raw}» не похоже на имя программы (*.exe) для списка «Программы мимо VPN».");

                if (!alreadyExists && next is not null)
                {
                    updated = next;
                    added.Add(normalized);
                }
            }

            if (added.Count > 0)
                changed.Add("TunnelBypassPrograms+=(" + string.Join(", ", added) + ")");
        }

        if (patch.RemoveTunnelBypassPrograms is { Count: > 0 })
        {
            var removed = new List<string>();
            foreach (var raw in patch.RemoveTunnelBypassPrograms)
            {
                var beforeCount = TunnelBypassPrograms.Clean(updated.TunnelBypassPrograms).Count;
                updated = TunnelBypassPrograms.Remove(updated, raw);
                if (TunnelBypassPrograms.Clean(updated.TunnelBypassPrograms).Count < beforeCount)
                    removed.Add(TunnelBypassPrograms.Normalize(raw) ?? raw.Trim());
            }

            if (removed.Count > 0)
                changed.Add("TunnelBypassPrograms-=(" + string.Join(", ", removed) + ")");
        }

        if (patch.ReplaceSilentServer.HasValue)
        {
            updated = updated with { ReplaceSilentServer = patch.ReplaceSilentServer.Value };
            changed.Add($"ReplaceSilentServer={patch.ReplaceSilentServer.Value}");
        }

        if (!string.IsNullOrWhiteSpace(patch.TlsFragment))
        {
            if (!Enum.TryParse<TlsFragment>(patch.TlsFragment.Trim(), ignoreCase: true, out var frag) || !Enum.IsDefined(frag))
                return Fail($"Неизвестный режим TlsFragment «{patch.TlsFragment}». Доступно: Off, Records, Packets.");

            updated = updated with { TlsFragment = frag };
            changed.Add($"TlsFragment={frag}");
        }

        if (patch.RealityMlkem.HasValue)
        {
            updated = updated with
            {
                RealityMlkem = patch.RealityMlkem.Value,
                RealityMlkemAuto = patch.RealityMlkem.Value ? false : updated.RealityMlkemAuto,
                RealityMlkemReset = true,
            };
            changed.Add($"RealityMlkem={patch.RealityMlkem.Value}");
        }

        if (patch.RealityMlkemAuto.HasValue)
        {
            updated = updated with
            {
                RealityMlkemAuto = patch.RealityMlkemAuto.Value,
                RealityMlkem = patch.RealityMlkemAuto.Value ? false : updated.RealityMlkem,
                RealityMlkemReset = true,
            };
            changed.Add($"RealityMlkemAuto={patch.RealityMlkemAuto.Value}");
        }

        if (patch.FakeIpMemory.HasValue)
        {
            updated = updated with { FakeIpMemory = patch.FakeIpMemory.Value };
            changed.Add($"FakeIpMemory={patch.FakeIpMemory.Value}");
        }

        if (patch.VerifyTraffic.HasValue)
        {
            updated = updated with { VerifyTraffic = patch.VerifyTraffic.Value };
            changed.Add($"VerifyTraffic={patch.VerifyTraffic.Value}");
        }

        if (patch.ExitCheckSeconds.HasValue)
        {
            int sec = patch.ExitCheckSeconds.Value;
            if (sec < 0 || sec > 600 || (sec > 0 && sec < 5))
                return Fail("ExitCheckSeconds должен быть 0 (выкл.) или в диапазоне 5..600 секунд (типовые: 0, 15, 30, 60, 120).");

            updated = updated with { ExitCheckSeconds = sec };
            changed.Add($"ExitCheckSeconds={sec}");
        }

        if (patch.FullCheckMinutes.HasValue)
        {
            int min = patch.FullCheckMinutes.Value;
            if (min < 1 || min > 1440)
                return Fail("FullCheckMinutes должен быть в диапазоне 1..1440 минут (типовые: 1, 5, 15, 30, 60).");

            updated = updated with { FullCheckMinutes = min };
            changed.Add($"FullCheckMinutes={min}");
        }

        if (patch.AutoPickPerEntry.HasValue)
        {
            int perEntry = patch.AutoPickPerEntry.Value;
            if (perEntry < 0 || perEntry > 20)
                return Fail("AutoPickPerEntry должен быть 0 (все) или в диапазоне 1..20 (типовые: 1, 2, 3, 0).");

            updated = updated with { AutoPickPerEntry = perEntry };
            changed.Add($"AutoPickPerEntry={perEntry}");
        }

        if (patch.PingUrl is not null)
        {
            var rawUrl = patch.PingUrl.Trim();
            if (rawUrl.Length == 0 || string.Equals(rawUrl, "cloudflare", StringComparison.OrdinalIgnoreCase))
            {
                updated = updated with { PingUrl = null };
                changed.Add("PingUrl=Cloudflare");
            }
            else if (string.Equals(rawUrl, "google", StringComparison.OrdinalIgnoreCase))
            {
                updated = updated with { PingUrl = Ping.Google };
                changed.Add("PingUrl=Google");
            }
            else if (string.Equals(rawUrl, "microsoft", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawUrl, "msft", StringComparison.OrdinalIgnoreCase))
            {
                updated = updated with { PingUrl = Ping.Microsoft };
                changed.Add("PingUrl=Microsoft");
            }
            else if (Ping.IsUrl(rawUrl))
            {
                updated = updated with { PingUrl = string.Equals(rawUrl, Ping.Cloudflare, StringComparison.OrdinalIgnoreCase) ? null : rawUrl };
                changed.Add($"PingUrl={rawUrl}");
            }
            else
            {
                return Fail("PingUrl должен быть cloudflare, google, microsoft, пустой строкой или полным адресом http(s)://… (например http://cp.cloudflare.com/generate_204).");
            }
        }

        if (patch.PingTimeoutSeconds.HasValue)
        {
            int wait = patch.PingTimeoutSeconds.Value;
            if (wait < 1 || wait > 30)
                return Fail("PingTimeoutSeconds должен быть в диапазоне 1..30 секунд (типовые: 2, 3, 5, 10).");

            updated = updated with { PingTimeoutSeconds = wait };
            changed.Add($"PingTimeoutSeconds={wait}");
        }

        if (patch.MeasureOnStart.HasValue)
        {
            updated = updated with { MeasureOnStart = patch.MeasureOnStart.Value };
            changed.Add($"MeasureOnStart={patch.MeasureOnStart.Value}");
        }

        if (patch.RefreshSubscriptionWhenNoLiveExits.HasValue)
        {
            updated = updated with { RefreshSubscriptionWhenNoLiveExits = patch.RefreshSubscriptionWhenNoLiveExits.Value };
            changed.Add($"RefreshSubscriptionWhenNoLiveExits={patch.RefreshSubscriptionWhenNoLiveExits.Value}");
        }

        if (patch.ServerMemoryDays.HasValue)
        {
            int days = patch.ServerMemoryDays.Value;
            if (days < 0 || days > 365)
                return Fail("ServerMemoryDays должен быть 0 (не забывать) или в диапазоне 1..365 дней (типовые: 1, 7, 30, 0).");

            updated = updated with { ServerMemoryDays = days };
            changed.Add($"ServerMemoryDays={days}");
        }

        if (patch.SelectiveRouting.HasValue)
        {
            updated = updated with { SelectiveRouting = patch.SelectiveRouting.Value };
            changed.Add($"SelectiveRouting={patch.SelectiveRouting.Value}");
        }

        if (patch.DeadPoolToDefault.HasValue)
        {
            updated = updated with { DeadPoolToDefault = patch.DeadPoolToDefault.Value };
            changed.Add($"DeadPoolToDefault={patch.DeadPoolToDefault.Value}");
        }

        if (patch.LocalProxyCard.HasValue)
        {
            updated = patch.LocalProxyCard.Value
                ? updated with { LocalProxyCard = true }
                : updated with { LocalProxyCard = false, LocalProxyOn = false };
            changed.Add($"LocalProxyCard={patch.LocalProxyCard.Value}");
        }

        if (patch.LocalProxyOn.HasValue)
        {
            updated = updated with
            {
                LocalProxyOn = patch.LocalProxyOn.Value,
                LocalProxyCard = patch.LocalProxyOn.Value ? true : updated.LocalProxyCard,
            };
            changed.Add($"LocalProxyOn={patch.LocalProxyOn.Value}");
        }

        if (patch.LocalProxyPort.HasValue)
        {
            int port = patch.LocalProxyPort.Value;
            if (LocalProxy.Problem(port, updated) is { } problem)
                return Fail(problem);

            updated = updated with { LocalProxyPort = port };
            changed.Add($"LocalProxyPort={port}");
        }

        if (patch.LocalProxyLan.HasValue)
        {
            updated = updated with { LocalProxyLan = patch.LocalProxyLan.Value };
            changed.Add($"LocalProxyLan={patch.LocalProxyLan.Value}");
        }

        if (patch.LocalProxyPool is not null)
        {
            var pool = patch.LocalProxyPool.Trim();
            updated = updated with { LocalProxyPool = pool.Length == 0 ? null : pool };
            changed.Add($"LocalProxyPool={pool}");
        }

        if (patch.HybridProxyOnly.HasValue)
        {
            updated = updated with { HybridProxyOnly = patch.HybridProxyOnly.Value };
            changed.Add($"HybridProxyOnly={patch.HybridProxyOnly.Value}");
        }

        if (patch.TelegramProxy.HasValue)
        {
            updated = updated with { TelegramProxy = patch.TelegramProxy.Value };
            changed.Add($"TelegramProxy={patch.TelegramProxy.Value}");
        }

        if (patch.TelegramProxyPort.HasValue)
        {
            if (patch.TelegramProxyPort.Value is < 1024 or > 65535)
                return (null, [], false, false, $"Порт TG Proxy ({patch.TelegramProxyPort.Value}) должен быть в диапазоне 1024..65535.");

            updated = updated with { TelegramProxyPort = patch.TelegramProxyPort.Value };
            changed.Add($"TelegramProxyPort={patch.TelegramProxyPort.Value}");
        }

        if (patch.TelegramProxyAlways.HasValue)
        {
            updated = updated with { TelegramProxyAlways = patch.TelegramProxyAlways.Value };
            changed.Add($"TelegramProxyAlways={patch.TelegramProxyAlways.Value}");
        }

        if (patch.TelegramProxyAuto.HasValue)
        {
            updated = updated with { TelegramProxyAuto = patch.TelegramProxyAuto.Value };
            changed.Add($"TelegramProxyAuto={patch.TelegramProxyAuto.Value}");
        }

        if (patch.TelegramProxyDirect.HasValue)
        {
            updated = updated with { TelegramProxyDirect = patch.TelegramProxyDirect.Value };
            changed.Add($"TelegramProxyDirect={patch.TelegramProxyDirect.Value}");
        }

        if (patch.TelegramProxyDirectOther.HasValue)
        {
            updated = updated with { TelegramProxyDirectOther = patch.TelegramProxyDirectOther.Value };
            changed.Add($"TelegramProxyDirectOther={patch.TelegramProxyDirectOther.Value}");
        }

        if (patch.TelegramProxySocks.HasValue)
        {
            updated = updated with { TelegramProxySocks = patch.TelegramProxySocks.Value };
            changed.Add($"TelegramProxySocks={patch.TelegramProxySocks.Value}");
        }

        if (patch.TelegramProxySocksPort.HasValue)
        {
            if (patch.TelegramProxySocksPort.Value is < 1024 or > 65535)
                return (null, [], false, false, $"SOCKS-порт TG Proxy ({patch.TelegramProxySocksPort.Value}) должен быть в диапазоне 1024..65535.");

            updated = updated with { TelegramProxySocksPort = patch.TelegramProxySocksPort.Value };
            changed.Add($"TelegramProxySocksPort={patch.TelegramProxySocksPort.Value}");
        }

        if (patch.TelegramProxyWorkerDomains is not null)
        {
            var domains = patch.TelegramProxyWorkerDomains.Trim();
            updated = updated with { TelegramProxyWorkerDomains = domains.Length == 0 ? null : domains };
            changed.Add("TelegramProxyWorkerDomains=updated");
        }

        if (patch.LearnDiscordVoice.HasValue)
        {
            updated = updated with { LearnDiscordVoice = patch.LearnDiscordVoice.Value };
            changed.Add($"LearnDiscordVoice={patch.LearnDiscordVoice.Value}");
        }

        if (patch.LearnRobloxServers.HasValue)
        {
            updated = updated with { LearnRobloxServers = patch.LearnRobloxServers.Value };
            changed.Add($"LearnRobloxServers={patch.LearnRobloxServers.Value}");
        }

        if (patch.LearnArcRaidersServers.HasValue)
        {
            updated = updated with { LearnArcRaidersServers = patch.LearnArcRaidersServers.Value };
            changed.Add($"LearnArcRaidersServers={patch.LearnArcRaidersServers.Value}");
        }

        if (patch.LogsEnabled.HasValue)
        {
            updated = updated with { LogsEnabled = patch.LogsEnabled.Value };
            changed.Add($"LogsEnabled={patch.LogsEnabled.Value}");
        }

        if (patch.OfferReportSend.HasValue)
        {
            updated = updated with { OfferReportSend = patch.OfferReportSend.Value };
            changed.Add($"OfferReportSend={patch.OfferReportSend.Value}");
        }

        if (patch.OptimizeWinws.HasValue)
        {
            updated = updated with { OptimizeWinws = patch.OptimizeWinws.Value };
            changed.Add($"OptimizeWinws={patch.OptimizeWinws.Value}");
        }

        if (patch.ClearDiscordTune == true)
        {
            updated = updated with { Discord = null };
            changed.Add("Discord=null");
        }

        if (patch.TunnelServerDesync.HasValue)
        {
            updated = updated with { TunnelServerDesync = patch.TunnelServerDesync.Value };
            changed.Add($"TunnelServerDesync={patch.TunnelServerDesync.Value}");
        }

        if (patch.TunnelServerDesyncRecipe is not null)
        {
            var rec = patch.TunnelServerDesyncRecipe.Trim();
            if (rec.Length == 0)
            {
                updated = updated with { TunnelServerDesyncRecipe = null };
                changed.Add("TunnelServerDesyncRecipe=default");
            }
            else
            {
                var found = RecipeCatalog.Find(rec);
                if (found is null || found.Id.Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase))
                    return Fail($"Рецепт «{rec}» не подходит для TunnelServerDesync. Доступны TCP-рецепты каталога, кроме pass.");

                updated = updated with { TunnelServerDesyncRecipe = found.Id };
                changed.Add($"TunnelServerDesyncRecipe={found.Id}");
            }
        }

        if (!string.IsNullOrWhiteSpace(patch.TunStack))
        {
            if (!Enum.TryParse<TunStack>(patch.TunStack.Trim(), ignoreCase: true, out var stack) || !Enum.IsDefined(stack))
                return Fail($"Неизвестный стек TUN «{patch.TunStack}». Доступно: Gvisor, Mixed, System.");

            updated = updated with { TunStack = stack };
            changed.Add($"TunStack={stack}");
        }

        if (!string.IsNullOrWhiteSpace(patch.TunnelIpv6))
        {
            if (!Enum.TryParse<TunnelIpv6Mode>(patch.TunnelIpv6.Trim(), ignoreCase: true, out var v6) || !Enum.IsDefined(v6))
                return Fail($"Неизвестный режим TunnelIpv6 «{patch.TunnelIpv6}». Доступно: Auto, On, Off.");

            updated = updated with { TunnelIpv6 = v6 };
            changed.Add($"TunnelIpv6={v6}");
        }

        if (patch.FakeIpInFullTunnel.HasValue)
        {
            updated = updated with { FakeIpInFullTunnel = patch.FakeIpInFullTunnel.Value };
            changed.Add($"FakeIpInFullTunnel={patch.FakeIpInFullTunnel.Value}");
        }

        if (patch.TelegramProxyLan.HasValue)
        {
            updated = updated with { TelegramProxyLan = patch.TelegramProxyLan.Value };
            changed.Add($"TelegramProxyLan={patch.TelegramProxyLan.Value}");
        }

        if (patch.TelegramProxyCfTimeout.HasValue)
        {
            int t = patch.TelegramProxyCfTimeout.Value;
            if (t < 2 || t > 30)
                return Fail("TelegramProxyCfTimeout должен быть в диапазоне 2..30 секунд.");

            updated = updated with { TelegramProxyCfTimeout = t };
            changed.Add($"TelegramProxyCfTimeout={t}");
        }

        if (!string.IsNullOrWhiteSpace(patch.TelegramProxyCfTls))
        {
            if (!Enum.TryParse<TgCfTlsMode>(patch.TelegramProxyCfTls.Trim(), ignoreCase: true, out var cfTls) || !Enum.IsDefined(cfTls))
                return Fail($"Неизвестный режим TelegramProxyCfTls «{patch.TelegramProxyCfTls}». Доступно: Tls, HttpFallback, NoTls.");

            updated = updated with { TelegramProxyCfTls = cfTls };
            changed.Add($"TelegramProxyCfTls={cfTls}");
        }

        if (patch.ModDns is not null)
        {
            var modDnsKey = patch.ModDns.Trim();
            if (modDnsKey.Length == 0)
            {
                updated = updated with { ModDns = null };
                changed.Add("ModDns=off");
            }
            else
            {
                var resolver = CustomDnsResolvers.Find(modDnsKey);
                if (resolver is null)
                    return Fail($"DNS-резолвер от мода «{modDnsKey}» не найден среди активных модов (проверьте list_servers_and_dns).");

                updated = updated with { ModDns = resolver.Id };
                changed.Add($"ModDns={resolver.Id}");
            }
        }

        return (updated, changed, applyAdapterDns, clearServerMemory, null);
    }

    public ModActionResult SaveServerPool(
        string? poolId,
        string name,
        IReadOnlyList<string>? servers = null,
        string? preferredServer = null,
        bool clearPreferred = false)
    {
        if (string.IsNullOrWhiteSpace(name))
            return new ModActionResult(false, "Название пула не может быть пустым.");

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var pools = settings.Pools.ToList();

        ServerPool? existing = string.IsNullOrWhiteSpace(poolId)
            ? null
            : ServerPools.Find(pools, poolId.Trim());

        if (existing is null)
        {
            var created = ServerPools.Create(pools, name.Trim()) with
            {
                Servers = servers?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.Ordinal).ToList() ?? [],
                Preferred = clearPreferred || string.IsNullOrWhiteSpace(preferredServer) ? null : preferredServer.Trim(),
            };
            pools.Add(created);
            (settings with { Pools = pools, SelectiveRouting = true }).Save(AppSettings.DefaultPath);
            _log($"создан пул серверов «{created.Name}» ({created.Id})");
            return new ModActionResult(true, $"Создан пул «{created.Name}» (id={created.Id}, правило: {ServerPools.RuleServer(created.Id)}).", NeedsRestart: true);
        }

        var nextServers = servers is not null
            ? servers.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.Ordinal).ToList()
            : existing.Servers;

        var nextPref = clearPreferred
            ? null
            : (!string.IsNullOrWhiteSpace(preferredServer) ? preferredServer.Trim() : existing.Preferred);

        var updated = existing with
        {
            Name = name.Trim(),
            Servers = nextServers,
            Preferred = nextPref,
        };

        pools = pools.Select(p => p.Id == existing.Id ? updated : p).ToList();
        (settings with { Pools = pools }).Save(AppSettings.DefaultPath);
        _log($"обновлён пул серверов «{updated.Name}» ({updated.Id})");
        return new ModActionResult(true, $"Пул «{updated.Name}» ({updated.Id}) обновлён.", NeedsRestart: true);
    }

    public ModActionResult RemoveServerPool(string poolId)
    {
        lock (_configEditSync)
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings.Pools.Where(p => !string.Equals(p.Id, poolId?.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (next.Count == settings.Pools.Count)
                return new ModActionResult(false, $"Пул «{poolId}» не найден.");

            (settings with { Pools = next }).Save(AppSettings.DefaultPath);
            _log($"удалён пул серверов {poolId}");
            return new ModActionResult(true, $"Пул «{poolId}» удалён.", NeedsRestart: true);
        }
    }

    public ModActionResult SetServerAutoPickExcluded(string serverTag, bool excluded)
    {
        if (string.IsNullOrWhiteSpace(serverTag))
            return new ModActionResult(false, "Не указан тег сервера.");

        var tag = serverTag.Trim();
        lock (_configEditSync)
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var list = settings.AutoPickExcluded.Where(t => !string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)).ToList();
            if (excluded)
                list.Add(tag);

            (settings with { AutoPickExcluded = list }).Save(AppSettings.DefaultPath);
            _log($"сервер «{tag}» {(excluded ? "исключён из автоподбора" : "возвращён в автоподбор")}");
            return new ModActionResult(true, $"Сервер «{tag}» {(excluded ? "исключён из автоподбора" : "возвращён в автоподбор")}.", NeedsRestart: true);
        }
    }

    // -------------------------------------------------------------------------
    // Диагностика и тестирование сети
    // -------------------------------------------------------------------------

    public ModDoctorReport RunDoctor()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var sections = Doctor.Run(settings, elevation: true);
        var verdict = Doctor.Verdict(sections);

        int bad = 0, warn = 0, ok = 0;
        var mapped = sections.Select(sec => new ModDoctorSectionInfo(
            sec.Title,
            sec.Lines.Select(l =>
            {
                switch (l.Level)
                {
                    case DoctorLevel.Bad: bad++; break;
                    case DoctorLevel.Warn: warn++; break;
                    default: ok++; break;
                }
                return new ModDoctorLineInfo(LogSecrets.Scrub(l.Text), l.Level.ToString());
            }).ToList())).ToList();

        return new ModDoctorReport(verdict, bad, warn, ok, mapped);
    }

    public ModWhereResult ExplainRoute(string target)
    {
        var clean = target?.Trim() ?? string.Empty;
        if (clean.Length == 0)
            return new ModWhereResult(string.Empty, ["Не указан домен, IP или программа."]);

        var analysis = RouteWhy.Analyze(clean);
        return new ModWhereResult(clean, analysis.Lines)
        {
            RouteMode = FormatRoutingMode(analysis.Decision.Mode),
            EffectiveMode = FormatRoutingMode(analysis.EffectiveMode),
            Rule = analysis.Decision.Rule?.ToString(),
            RuleDns = analysis.Dns?.RuleDns ?? DnsProfiles.NormalizeId(analysis.Decision.Rule?.Dns),
            DnsKind = analysis.Dns?.Kind.ToString(),
            DnsResolver = analysis.Dns?.ResolverLabel,
            DnsServerTag = analysis.Dns?.ServerTag,
            UsesFakeIp = analysis.Dns?.UsesFakeIp ?? false,
            RealUpstreamForFakeIp = analysis.Dns?.RealUpstreamLabel,
        };
    }

    public async Task<ModProbeResult> ProbeSiteAsync(
        string host,
        string mode = "auto",
        string? pinnedIp = null,
        CancellationToken cancellationToken = default)
    {
        var cleanHost = SiteFixer.HostOf(host ?? string.Empty) ?? host?.Trim().ToLowerInvariant() ?? string.Empty;
        if (cleanHost.Length == 0)
        {
            return new ModProbeResult
            {
                Host = string.Empty,
                ProbeMode = mode,
                Opens = false,
                Kind = "Invalid",
                Verdict = "Некорректный хост.",
                Tcp = "нет",
                Tls = "нет",
                Data = "нет",
                DnsSpoof = "Unknown",
            };
        }

        var modeKey = (mode ?? "auto").Trim().ToLowerInvariant();
        TargetReport report;

        if (!string.IsNullOrWhiteSpace(pinnedIp) && IPAddress.TryParse(pinnedIp.Trim(), out var ip))
        {
            modeKey = "pinned";
            report = await BlockCheck.CheckAtAsync(cleanHost, ip, cancellationToken).ConfigureAwait(false);
        }
        else if (modeKey is "direct" or "bypass")
        {
            report = await BlockCheck.ProbeAroundTunnelAsync(cleanHost, null, desync: false, cancellationToken).ConfigureAwait(false);
        }
        else if (modeKey is "desync")
        {
            report = await BlockCheck.ProbeAroundTunnelAsync(cleanHost, null, desync: true, cancellationToken).ConfigureAwait(false);
        }
        else if (modeKey is "tunnel" or "vpn" or "proxy")
        {
            int port = EnginePorts.CurrentHealthPort();
            report = await BlockCheck.ProbeThroughTunnelAsync(cleanHost, null, port, cancellationToken).ConfigureAwait(false);
        }
        else if (modeKey is "flaky")
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var (engine, _) = RuleSetExpander.LoadFor(settings);
            var decision = engine.Evaluate(Core.Connections.ConnectionEvent.Describe(cleanHost));
            bool expectsTunnel = settings.Engines.Effective(decision.Mode, settings.TunnelCarriesRoutes) == RoutingMode.Proxy;
            report = await BlockCheck.CheckFlakyAsync(
                cleanHost,
                null,
                cancellationToken,
                throughTunnel: expectsTunnel,
                tries: 3,
                checkWithoutDesync: true).ConfigureAwait(false);
        }
        else if (modeKey is "check_without_desync" or "direct_check" or "no_desync_check")
        {
            modeKey = "check_without_desync";
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var (engine, _) = RuleSetExpander.LoadFor(settings);
            var decision = engine.Evaluate(Core.Connections.ConnectionEvent.Describe(cleanHost));
            bool expectsTunnel = settings.Engines.Effective(decision.Mode, settings.TunnelCarriesRoutes) == RoutingMode.Proxy;
            report = await BlockCheck.CheckAsync(
                cleanHost,
                null,
                cancellationToken,
                throughTunnel: expectsTunnel,
                checkWithoutDesync: true).ConfigureAwait(false);
        }
        else
        {
            modeKey = "auto";
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var (engine, _) = RuleSetExpander.LoadFor(settings);
            var decision = engine.Evaluate(Core.Connections.ConnectionEvent.Describe(cleanHost));
            bool expectsTunnel = settings.Engines.Effective(decision.Mode, settings.TunnelCarriesRoutes) == RoutingMode.Proxy;
            report = await BlockCheck.CheckAsync(cleanHost, null, cancellationToken, throughTunnel: expectsTunnel).ConfigureAwait(false);
        }

        var hostsTable = HostsFile.Read();
        var findings = Signatures.Find([report], hostsTable);
        var dnsContext = DnsAnalyzeContext.Capture(hosts: hostsTable);
        return MapProbeResult(report, modeKey, findings, dnsContext);
    }

    public async Task<ModBatchProbeResult> ProbeBatchAsync(
        IReadOnlyList<string> hosts,
        string mode = "auto",
        CancellationToken cancellationToken = default)
    {
        var clean = hosts
            .Select(h => SiteFixer.HostOf(h) ?? h.Trim().ToLowerInvariant())
            .Where(h => h.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var (engine, _) = RuleSetExpander.LoadFor(settings);
        var modeKey = (mode ?? "auto").Trim().ToLowerInvariant();
        int healthPort = EnginePorts.CurrentHealthPort();

        var reports = new TargetReport[clean.Count];
        using var sem = new SemaphoreSlim(4, 4);

        var tasks = clean.Select(async (host, idx) =>
        {
            await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (modeKey is "direct" or "bypass")
                    reports[idx] = await BlockCheck.ProbeAroundTunnelAsync(host, null, desync: false, cancellationToken).ConfigureAwait(false);
                else if (modeKey is "desync")
                    reports[idx] = await BlockCheck.ProbeAroundTunnelAsync(host, null, desync: true, cancellationToken).ConfigureAwait(false);
                else if (modeKey is "tunnel" or "vpn" or "proxy")
                    reports[idx] = await BlockCheck.ProbeThroughTunnelAsync(host, null, healthPort, cancellationToken).ConfigureAwait(false);
                else
                {
                    var decision = engine.Evaluate(Core.Connections.ConnectionEvent.Describe(host));
                    bool expectsTunnel = settings.Engines.Effective(decision.Mode, settings.TunnelCarriesRoutes) == RoutingMode.Proxy;
                    reports[idx] = await BlockCheck.CheckAsync(host, null, cancellationToken, throughTunnel: expectsTunnel).ConfigureAwait(false);
                }
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var hostsTable = HostsFile.Read();
        var batchFindings = Signatures.Find(reports, hostsTable);
        var dnsContext = DnsAnalyzeContext.Capture(settings, engine, hostsTable);
        var mappedItems = reports.Select(r => MapProbeResult(r, modeKey, Signatures.Find([r], hostsTable), dnsContext)).ToList();
        var mappedBatch = batchFindings.Select(MapSignature).ToList();

        return new ModBatchProbeResult(mappedItems, mappedBatch);
    }

    public async Task<ModDnsCheckResult> CheckDnsAsync(
        bool surveyProviders = false,
        bool checkRouter = false,
        CancellationToken cancellationToken = default)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var resolvers = SystemResolvers.Discover();
        var notes = new List<string>();
        bool? spoofed = null;
        string? routerVerdict = null;
        var surveyRows = new List<ModDnsSurveyRowInfo>();

        try
        {
            var bad = await BlockCheck.FindBadSystemAddressesAsync(
                ["youtube.com", "discord.com", "instagram.com", "rutracker.org"],
                cancellationToken).ConfigureAwait(false);
            spoofed = bad.Count > 0;
            if (bad.Count > 0)
                notes.Add("Системный DNS отдаёт проблемные/подменённые адреса: " + string.Join(", ", bad));
            else
                notes.Add("Системный DNS не показал явной подмены на контрольных доменах.");
        }
        catch (Exception ex)
        {
            notes.Add("Не удалось проверить системный DNS: " + ex.GetBaseException().Message);
        }

        if (checkRouter)
        {
            try
            {
                var rCheck = await RouterDnsConnection.CheckAsync(settings.RouterDnsAddress, cancellationToken).ConfigureAwait(false);
                routerVerdict = $"{rCheck.Fit}: {rCheck.Text}";
            }
            catch (Exception ex)
            {
                routerVerdict = "Ошибка проверки роутера: " + ex.GetBaseException().Message;
            }
        }

        if (surveyProviders)
        {
            try
            {
                var rows = await DnsSurvey.SurveyAllAsync(DnsSurvey.All, null, cancellationToken).ConfigureAwait(false);
                surveyRows = rows.Select(r =>
                {
                    var probs = new[] { r.DohFailure, r.DotFailure, r.UdpFailure }
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .ToList();
                    return new ModDnsSurveyRowInfo(
                        r.Provider.Name,
                        r.Provider.Group.ToString(),
                        r.DohMs,
                        r.DotMs,
                        r.UdpMs,
                        probs.Count == 0 ? null : string.Join("; ", probs));
                }).ToList();
            }
            catch (Exception ex)
            {
                notes.Add("Не удалось просканировать DNS-провайдеров: " + ex.GetBaseException().Message);
            }
        }

        return new ModDnsCheckResult(resolvers, spoofed, routerVerdict, notes, surveyRows);
    }

    public ModAdapterDnsStatus GetAdapterDns()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var resolverAddresses = AdapterDns.ResolverAddresses(settings, out var refusal);
        var warning = AdapterDns.RouterIpv6Warning(settings, SystemResolvers.Discover());
        var adapters = AdapterDns.Targets()
            .Select(a => new ModDnsAdapterInfo(a.Index, a.Name, a.StaticV4, a.StaticV6, a.GlobalIpv6))
            .ToList();

        return new ModAdapterDnsStatus(
            settings.AdapterDns.ToString(),
            resolverAddresses,
            refusal,
            warning,
            adapters);
    }

    public async Task<ModAdapterDnsApplyResult> SetAdapterDnsAsync(
        string mode,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseAdapterDnsMode(mode, out var parsed))
        {
            var err = $"Неизвестный режим AdapterDns «{mode}». Доступно: Keep, Automatic, Resolver.";
            return new ModAdapterDnsApplyResult(false, mode ?? string.Empty, [], [], err, err);
        }

        AppSettings updated;
        lock (_configEditSync)
        {
            var current = AppSettings.Load(AppSettings.DefaultPath);
            updated = current with { AdapterDns = parsed };
            if (parsed == AdapterDnsMode.Keep)
                updated.Save(AppSettings.DefaultPath);
        }

        if (parsed == AdapterDnsMode.Keep)
        {
            _log("AdapterDns переведён в «не трогать» (Keep)");
            return new ModAdapterDnsApplyResult(true, parsed.ToString(), [], [], null, "Режим DNS адаптеров: «не трогать» (текущие адреса на адаптерах не изменялись).");
        }

        var result = await AdapterDns.ApplyAsync(updated, cancellationToken).ConfigureAwait(false);
        var desc = result.Describe(parsed);
        _log("AdapterDns: " + desc);

        // Сохраняем новый режим только если он не был отклонён, иначе в настройках
        // останется режим, который так и не был применён на адаптерах.
        if (result.Refused is null)
        {
            lock (_configEditSync)
            {
                var latest = AppSettings.Load(AppSettings.DefaultPath);
                (latest with { AdapterDns = parsed }).Save(AppSettings.DefaultPath);
            }
        }

        bool ok = result.Refused is null && result.Failed.Count == 0;
        return new ModAdapterDnsApplyResult(ok, parsed.ToString(), result.Changed, result.Failed, result.Refused, desc);
    }

    public async Task<ModYoutubeCheckResult> CheckYoutubeAsync(
        bool computeAutoTune = true,
        bool applyAutoTune = false,
        CancellationToken cancellationToken = default)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var (report, why) = await VideoNodesRun.MeasureAsync(settings, cancellationToken).ConfigureAwait(false);

        if (report is null)
        {
            return new ModYoutubeCheckResult(
                false,
                why ?? "Не удалось замерить узлы видео YouTube.",
                null,
                0,
                0,
                0,
                [],
                false,
                null,
                false);
        }

        var measured = report.Measured;
        int tcpOk = measured.Count(n => n.Tcp > 0);
        int quicOk = measured.Count(n => n.Quic > 0);

        YoutubeDecision? decision = null;
        if (computeAutoTune || applyAutoTune)
        {
            decision = YoutubeTuner.Decide(
                report,
                recipeOn: VideoNodesRun.RecipeOn(settings),
                presetHasRecipe: VideoNodesRun.PresetHasRecipe(settings));
        }

        bool applied = false;
        if (applyAutoTune && decision?.Tune is { } tune)
        {
            var next = settings with
            {
                Youtube = tune with
                {
                    Measured = DateTime.Now,
                    Summary = report.Summary,
                },
            };
            next.Save(AppSettings.DefaultPath);
            applied = true;
            _log("применена автонастройка YouTube");
        }

        return new ModYoutubeCheckResult(
            true,
            report.Summary ?? $"Узлов: {measured.Count}, TCP: {tcpOk}, QUIC: {quicOk}",
            report.Recipe,
            measured.Count,
            tcpOk,
            quicOk,
            decision?.Reasons ?? [],
            decision?.NothingLeft ?? false,
            decision?.Tune is { } t ? new ModYoutubeTuneInfo(t.Nodes, t.Doubled, t.FarMs, t.DropQuic, report.Summary) : null,
            applied);
    }

    public async Task<ModServerProbeResult> CheckServerAsync(string serverTag, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverTag))
            return new ModServerProbeResult(string.Empty, false, null, null, null, "Не указан тег сервера.");

        var tag = serverTag.Trim();
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        if (state is null || !state.IsSupervisorAlive())
            return new ModServerProbeResult(tag, false, null, null, null, "Движки не запущены — проверка через health-in невозможна.");

        // Строго по одному и с паузой, чтобы никогда не бить продавца залпом.
        await _serverProbeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var elapsed = DateTime.UtcNow - _lastServerProbeUtc;
            if (elapsed < TimeSpan.FromSeconds(3))
                await Task.Delay(TimeSpan.FromSeconds(3) - elapsed, cancellationToken).ConfigureAwait(false);

            using var clash = new ClashApi();
            var previous = await clash.SelectedAsync("auto", cancellationToken).ConfigureAwait(false);
            var members = await clash.MembersAsync("auto", cancellationToken).ConfigureAwait(false);

            if (members is null || !members.Contains(tag, StringComparer.Ordinal))
                return new ModServerProbeResult(tag, false, null, null, null, $"Сервер «{tag}» не найден среди активных выходов sing-box.");

            bool switched = false;
            try
            {
                if (!string.Equals(previous, tag, StringComparison.Ordinal))
                    switched = await clash.SelectAsync("auto", tag, cancellationToken).ConfigureAwait(false);

                var keys = EngineKeys.Current();
                int port = EnginePorts.CurrentHealthPort();
                using var handler = new SocketsHttpHandler
                {
                    Proxy = EngineKeys.Loopback(port, keys),
                    UseProxy = true,
                    ConnectTimeout = TimeSpan.FromSeconds(6),
                };
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };

                var sw = Stopwatch.StartNew();
                using var resp = await http.GetAsync("https://rutracker.org/cdn-cgi/trace", cancellationToken).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                sw.Stop();

                string? loc = null, ip = null;
                foreach (var line in body.Split('\n'))
                {
                    if (line.StartsWith("loc=", StringComparison.Ordinal))
                        loc = line[4..].Trim();
                    else if (line.StartsWith("ip=", StringComparison.Ordinal))
                        ip = line[3..].Trim();
                }

                bool ok = resp.IsSuccessStatusCode && !string.IsNullOrEmpty(loc);
                return new ModServerProbeResult(
                    tag,
                    ok,
                    Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                    loc,
                    ip,
                    ok ? $"Ответ {(int)resp.StatusCode} за {sw.Elapsed.TotalMilliseconds:0} мс, страна {loc}" : $"HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex)
            {
                return new ModServerProbeResult(tag, false, null, null, null, LogSecrets.Scrub(ex.GetBaseException().Message));
            }
            finally
            {
                _lastServerProbeUtc = DateTime.UtcNow;

                if (switched && !string.IsNullOrEmpty(previous))
                {
                    try
                    {
                        using var restoreCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await clash.SelectAsync("auto", previous, restoreCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }
        finally
        {
            _serverProbeGate.Release();
        }
    }

    public async Task<ModSpeedTestResult> RunSpeedTestAsync(
        bool throughTunnel = false,
        int seconds = 5,
        CancellationToken cancellationToken = default)
    {
        seconds = Math.Clamp(seconds, 3, 10);
        IWebProxy? proxy = null;

        if (throughTunnel)
        {
            var state = SupervisorState.Load(SupervisorState.DefaultPath);
            if (state is null || !state.IsSupervisorAlive())
            {
                return new ModSpeedTestResult(true, null, null, null, null, 0, 0, null, null, "Движки не запущены — замер через туннель невозможен.");
            }

            proxy = EngineKeys.Loopback(EnginePorts.CurrentHealthPort(), EngineKeys.Current());
        }

        var options = new SpeedTestOptions
        {
            Proxy = proxy,
            DownloadFor = TimeSpan.FromSeconds(seconds),
            UploadFor = TimeSpan.FromSeconds(seconds),
            Pings = 6,
            Streams = 4,
        };

        var test = new SpeedTest(options);
        var result = await test.RunAsync(null, cancellationToken).ConfigureAwait(false);

        return new ModSpeedTestResult(
            throughTunnel,
            result.PingMs,
            result.JitterMs,
            result.DownMbps,
            result.UpMbps,
            result.DownBytes,
            result.UpBytes,
            result.Country,
            result.Node,
            result.Problem);
    }

    public async Task<ModSiteFixResult> FixSiteAsync(
        string hostOrUrl,
        bool apply = false,
        CancellationToken cancellationToken = default)
    {
        var result = apply
            ? await SiteFixer.FixAsync(hostOrUrl, null, cancellationToken).ConfigureAwait(false)
            : await SiteFixer.PickAsync(hostOrUrl, recipes: true, null, cancellationToken).ConfigureAwait(false);

        return new ModSiteFixResult(
            result.Host,
            apply && (result.Applied.HasValue || result.Pinned is not null),
            result.Applied is { } am ? FormatRoutingMode(am) : null,
            result.Found is { } fm ? FormatRoutingMode(fm) : null,
            result.Recipe,
            result.RecipeId,
            result.Pinned,
            result.Ours,
            result.NeedsRestart,
            result.Summary,
            result.Advice,
            result.Steps.Select(s => new ModSiteFixStepInfo(s.Path, s.Works, s.Detail, s.Recipe)).ToList());
    }

    // -------------------------------------------------------------------------
    // Движки, снимки, автооткат и A/B/A-тесты
    // -------------------------------------------------------------------------

    public async Task<ModActionResult> StartEnginesAsync(string reason, CancellationToken cancellationToken = default)
    {
        var outcome = await EngineControl.StartAsync("мод: " + reason, cancellationToken).ConfigureAwait(false);
        return new ModActionResult(outcome.Ok, outcome.Message);
    }

    public async Task<ModActionResult> StopEnginesAsync(string reason, CancellationToken cancellationToken = default)
    {
        var msg = await EngineControl.StopAsync("мод: " + reason, cancellationToken, unloadDriver: false).ConfigureAwait(false);
        return new ModActionResult(true, msg);
    }

    public async Task<ModActionResult> RestartEnginesAsync(string reason, CancellationToken cancellationToken = default)
    {
        var outcome = await EngineControl.RestartAsync("мод: " + reason, cancellationToken).ConfigureAwait(false);
        return new ModActionResult(outcome.Ok, outcome.Message);
    }

    public ModSnapshotInfo CreateSnapshot(string label)
    {
        var meta = _snapshots.Create(label);
        return new ModSnapshotInfo(meta.Id, meta.Label, meta.CreatedAtUtc);
    }

    public IReadOnlyList<ModSnapshotInfo> ListSnapshots() =>
        _snapshots.List().Select(m => new ModSnapshotInfo(m.Id, m.Label, m.CreatedAtUtc)).ToList();

    public async Task<ModActionResult> RollbackSnapshotAsync(
        string? snapshotId = null,
        bool restartEngines = true,
        CancellationToken cancellationToken = default)
    {
        _snapshots.CancelPending();

        if (!_snapshots.TryRestore(snapshotId, out var meta, out var err) || meta is null)
            return new ModActionResult(false, err ?? "Не удалось восстановить снимок.");

        _log($"откат к снимку «{meta.Label}» ({meta.Id})");

        await ReapplyAdapterDnsAfterRollbackAsync(cancellationToken).ConfigureAwait(false);

        if (restartEngines && EngineControl.IsRunning)
        {
            var outcome = await EngineControl.RestartAsync($"откат к «{meta.Label}»", cancellationToken).ConfigureAwait(false);
            return new ModActionResult(outcome.Ok, $"Восстановлен снимок «{meta.Label}». {outcome.Message}", NeedsRestart: false, SnapshotId: meta.Id);
        }

        return new ModActionResult(true, $"Восстановлен снимок «{meta.Label}».", NeedsRestart: true, SnapshotId: meta.Id);
    }

    public ModPendingConfirmInfo ArmAutoRollback(string snapshotId, string reason, int timeoutSeconds = 90)
    {
        var pending = _snapshots.ArmAutoRollback(
            snapshotId,
            reason,
            TimeSpan.FromSeconds(timeoutSeconds),
            async meta =>
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                await ReapplyAdapterDnsAfterRollbackAsync(cts.Token).ConfigureAwait(false);

                if (EngineControl.IsRunning)
                    await EngineControl.RestartAsync($"автооткат к «{meta.Label}»", cts.Token).ConfigureAwait(false);
            });

        return new ModPendingConfirmInfo(pending.SnapshotId, pending.Reason, pending.ExpiresAtUtc, pending.SecondsRemaining);
    }

    public ModPendingConfirmInfo? GetPendingConfirmation() =>
        _snapshots.GetPending() is { } p
            ? new ModPendingConfirmInfo(p.SnapshotId, p.Reason, p.ExpiresAtUtc, p.SecondsRemaining)
            : null;

    public ModActionResult ConfirmPendingChange()
    {
        if (!_snapshots.Confirm(out var confirmed) || confirmed is null)
            return new ModActionResult(false, "Нет активного ожидания подтверждения.");

        _log($"изменения подтверждены (снимок {confirmed.SnapshotId})");
        return new ModActionResult(true, $"Изменения подтверждены; автооткат к снимку {confirmed.SnapshotId} отменён.");
    }

    public async Task<ModAbaTestResult> RunAbaTestAsync(
        ModAbaTestRequest request,
        CancellationToken cancellationToken = default)
    {
        var wait = TimeSpan.FromSeconds(Math.Clamp(request.WaitAfterRestartSeconds, 1, 15));
        var probeMode = (request.ProbeMode ?? "auto").Trim().ToLowerInvariant();
        bool enginesWereRunning = EngineControl.IsRunning;

        var run = await _abaRunner.RunAsync(
            request.Hypothesis,
            request.Targets,
            request.Repeats,
            request.PinResolvedIps,
            wait,
            _snapshots,
            applyVariantBAsync: _ =>
            {
                if (request.SettingsPatchB is not null)
                {
                    // AdapterDns и ClearServerMemory изменяют внешнее состояние (адаптеры Windows
                    // и server-health.json), не входящее в ConfigSnapshotStore — в A/B/A-тесте запрещены.
                    if (!string.IsNullOrWhiteSpace(request.SettingsPatchB.AdapterDns))
                        return Task.FromResult((false, (string?)"Изменение AdapterDns запрещено внутри A/B/A-теста: системные DNS адаптеров не откатываются снимком."));

                    if (request.SettingsPatchB.ClearServerMemory == true)
                        return Task.FromResult((false, (string?)"Очистка server-health.json (ClearServerMemory) запрещена внутри A/B/A-теста: она необратима."));

                    var sr = UpdateSettings(request.SettingsPatchB);
                    if (!sr.Ok)
                        return Task.FromResult((false, (string?)sr.Message));
                }

                foreach (var rule in request.RuleChangesB)
                {
                    var rr = SetUserRule(rule);
                    if (!rr.Ok)
                        return Task.FromResult((false, (string?)rr.Message));
                }

                foreach (var sc in request.ServiceChangesB)
                {
                    var srv = SetServicePartRouteWithDns(sc.ServiceOrList, sc.PartName, sc.Mode, sc.Recipe, sc.Server, sc.Dns);
                    if (!srv.Ok)
                        return Task.FromResult((false, (string?)srv.Message));
                }

                return Task.FromResult((true, (string?)null));
            },
            restartEnginesAsync: async (who, ct) =>
            {
                if (!enginesWereRunning && !EngineControl.IsRunning)
                    return (true, "Движки были остановлены — перезапуск пропущен.");

                var outcome = await EngineControl.RestartAsync(who, ct).ConfigureAwait(false);
                if (!outcome.Ok)
                    return (false, outcome.Message);

                // EngineControl.RestartAsync возвращается сразу после регистрации процесса
                // супервизора, до запуска всех служб (sing-box + winws2 + службы модов занимают 4–8 с).
                // Ждём живого файла состояния, чтобы фазы B и A2 мерили уже поднятый обход.
                await WaitSupervisorReadyAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                return (true, outcome.Message);
            },
            probeHostAsync: async (host, pinnedIp, ct) =>
            {
                // Для туннеля IP не фиксируем (там fakeip), для остальных — используем pinnedIp.
                var effectivePin = probeMode is "tunnel" or "vpn" or "proxy" ? null : pinnedIp;
                var probe = await ProbeSiteAsync(host, probeMode, effectivePin, ct).ConfigureAwait(false);
                return new AbaProbeSample(
                    probe.Host,
                    probe.Opens,
                    probe.Kind,
                    probe.Verdict,
                    probe.Tunnelled ? null : probe.AnsweredIp,
                    probe.ElapsedMs);
            },
            measureYoutubeAsync: request.MeasureYoutube
                ? async ct =>
                {
                    var yt = await CheckYoutubeAsync(computeAutoTune: false, applyAutoTune: false, ct).ConfigureAwait(false);
                    return new AbaYoutubeSample(yt.Measured, yt.Summary, yt.TotalNodes, yt.TcpOkCount, yt.QuicOkCount);
                }
                : null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return new ModAbaTestResult
        {
            Ok = run.Ok,
            Hypothesis = run.Hypothesis,
            RolledBackToA = run.RolledBackToA,
            Verdict = run.Verdict,
            Summary = run.Summary,
            PinnedIps = run.PinnedIps,
            PhaseA1 = MapPhase(run.PhaseA1),
            PhaseB = MapPhase(run.PhaseB),
            PhaseA2 = MapPhase(run.PhaseA2),
            Warnings = run.Warnings,
        };
    }

    public void Dispose()
    {
        DisposeWatch();
        _snapshots.Dispose();
    }

    private static async Task WaitSupervisorReadyAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            var state = SupervisorState.Load(SupervisorState.DefaultPath);
            if (state is not null && state.IsSupervisorAlive() && EngineHealth.Running(state))
                return;

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }
    }

    // -------------------------------------------------------------------------
    // Вспомогательные методы
    // -------------------------------------------------------------------------

    private static ModAbaPhaseResult? MapPhase(AbaPhaseSummary? phase) =>
        phase is null
            ? null
            : new ModAbaPhaseResult(
                phase.Phase,
                phase.StartedAtUtc,
                phase.Targets.Select(t => new ModAbaTargetPhaseResult(
                    t.Host, t.PinnedIp, t.Attempts, t.OpensCount, t.MedianMs, t.Verdicts, t.Kinds)).ToList(),
                phase.Youtube is { } y
                    ? new ModYoutubeCheckResult(y.Measured, y.Summary, null, y.TotalNodes, y.TcpOkCount, y.QuicOkCount, [], false, null, false)
                    : null);

    private sealed record DnsAnalyzeContext(
        AppSettings Settings,
        RuleEngine? Engine,
        IReadOnlyDictionary<string, List<IPAddress>> Hosts,
        JsonNode? EngineConfig,
        bool EngineAnswersDns,
        IReadOnlyList<string> SystemResolvers)
    {
        public static DnsAnalyzeContext? Capture(
            AppSettings? settings = null,
            RuleEngine? engine = null,
            IReadOnlyDictionary<string, List<IPAddress>>? hosts = null)
        {
            try
            {
                var s = settings ?? AppSettings.Load(AppSettings.DefaultPath);
                var e = engine;
                if (e is null)
                {
                    try
                    {
                        (e, _) = RuleSetExpander.LoadFor(s);
                    }
                    catch (Exception)
                    {
                    }
                }

                var h = hosts ?? HostsFile.Read();
                var cfg = RouteWhy.EngineConfig();
                bool answersDns = SupervisorState.Load(SupervisorState.DefaultPath)?.EngineAnswersDns() == true;
                var sys = NetZapret.Proxy.SystemResolvers.Discover();
                return new DnsAnalyzeContext(s, e, h, cfg, answersDns, sys);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public DnsResolutionInfo? Analyze(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
                return null;

            try
            {
                var decision = Engine?.Evaluate(Core.Connections.ConnectionEvent.Describe(host));
                return DnsPath.Analyze(host, Settings, decision, Hosts, EngineConfig, EngineAnswersDns, SystemResolvers);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private static ModProbeResult MapProbeResult(
        TargetReport r,
        string mode,
        IReadOnlyList<SignatureFinding> findings,
        DnsAnalyzeContext? dnsContext = null)
    {
        double? ms = r.Tls.Elapsed > TimeSpan.Zero
            ? r.Tls.Elapsed.TotalMilliseconds
            : (r.Tcp.Elapsed > TimeSpan.Zero ? r.Tcp.Elapsed.TotalMilliseconds : null);

        DnsResolutionInfo? dnsInfo = null;
        try
        {
            dnsInfo = (dnsContext ?? DnsAnalyzeContext.Capture())?.Analyze(r.Host);
        }
        catch (Exception)
        {
        }

        return new ModProbeResult
        {
            Host = r.Host,
            ProbeMode = mode,
            Opens = r.Opens,
            BehindBotWall = r.BehindBotWall,
            Kind = r.Kind.ToString(),
            Verdict = r.Describe(),
            Tcp = r.Tcp.Describe(),
            Tls = r.DescribeTls(),
            Data = r.DescribeData(),
            Quic = r.Quic?.Describe(),
            DnsSpoof = r.Spoof.ToString(),
            Addresses = r.Addresses,
            AnsweredIp = r.Answered,
            ElapsedMs = ms.HasValue ? Math.Round(ms.Value, 1) : null,
            Tunnelled = r.Tunnelled,
            TunnelMissed = r.TunnelMissed,
            EchName = r.EchName,
            EchHelloAccepted = r.EchHelloAccepted,
            Signatures = findings.Select(MapSignature).ToList(),
            DnsKind = dnsInfo?.Kind.ToString(),
            DnsResolver = dnsInfo?.ResolverLabel,
            WorksWithoutDesync = r.WorksWithoutDesync ? true : null,
            WithoutDesyncDetail = r.WithoutDesyncDetail,
            FlakyPassed = r.FlakyTries > 0 ? r.FlakyPassed : null,
            FlakyTries = r.FlakyTries > 0 ? r.FlakyTries : null,
        };
    }

    private static ModSignatureInfo MapSignature(SignatureFinding f) =>
        new(f.Headline, f.Signature.Meaning, f.Signature.Remedy, f.Calm ? "Info" : "Warn");

    private static List<string> ReadTailLines(string fullPath, int limit, bool dropTelegramSecrets)
    {
        var result = new List<string>();
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);

            var secrets = SupportReport.CollectKnownSecrets();
            var queue = new Queue<string>(Math.Min(limit + 1, 2048));
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (dropTelegramSecrets
                    && (line.Contains("secret", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("tg://", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                queue.Enqueue(SupportReport.Redact(line, secrets));
                if (queue.Count > limit)
                    queue.Dequeue();
            }

            result.AddRange(queue);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return result;
    }

    private static string StripPort(string target)
    {
        if (target.StartsWith('['))
        {
            int end = target.IndexOf(']');
            return end > 1 ? target[1..end] : target;
        }

        int colon = target.LastIndexOf(':');
        return colon > 0 && target.IndexOf(':') == colon ? target[..colon] : target;
    }

    private static void EditOwnListFile(
        string listPath,
        IReadOnlyList<string>? toAdd,
        IReadOnlyList<string>? toRemove,
        bool isAddressList)
    {
        var full = Path.GetFullPath(listPath.Replace('/', Path.DirectorySeparatorChar));
        var ownRoot = Path.GetFullPath(Path.Combine("config", "lists", "own"))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        if (!full.StartsWith(ownRoot, StringComparison.OrdinalIgnoreCase))
            return;

        var lines = File.Exists(full) ? File.ReadAllLines(full).ToList() : [];
        var removeSet = (toRemove ?? [])
            .Select(x => x.Trim().TrimStart('*', '.'))
            .Where(x => x.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (removeSet.Count > 0)
        {
            lines = lines.Where(l =>
            {
                var trimmed = l.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                    return true;
                return !removeSet.Contains(trimmed.TrimStart('*', '.'));
            }).ToList();
        }

        var existing = lines
            .Select(l => l.Split('#')[0].Trim().TrimStart('*', '.'))
            .Where(l => l.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in toAdd ?? [])
        {
            var item = raw?.Trim().TrimStart('*', '.') ?? string.Empty;
            if (item.Length == 0)
                continue;

            if (isAddressList)
            {
                if (AddressInput.Normalize(item) is { } addr)
                    item = addr;
                else
                    continue;
            }
            else if (DomainInput.Normalize(item) is { } dom)
            {
                item = dom;
            }
            else if (AddressInput.Normalize(item) is { } addr)
            {
                item = addr;
            }
            else
            {
                continue;
            }

            if (existing.Add(item))
                lines.Add(item);
        }

        AtomicFile.WriteAllText(full, string.Join("\r\n", lines) + "\r\n");
    }

    private static string FormatMatchKind(MatchKind kind) => kind switch
    {
        MatchKind.Domain => "domain",
        MatchKind.Process => "process",
        MatchKind.Ip => "ip",
        MatchKind.HostList => "hostlist",
        MatchKind.IpSet => "ipset",
        _ => kind.ToString().ToLowerInvariant(),
    };

    private static bool TryParseMatchKind(string? text, out MatchKind kind)
    {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "domain" or "домен":
                kind = MatchKind.Domain;
                return true;
            case "process" or "program" or "exe" or "программа":
                kind = MatchKind.Process;
                return true;
            case "ip" or "cidr" or "адрес":
                kind = MatchKind.Ip;
                return true;
            case "hostlist" or "list" or "список":
                kind = MatchKind.HostList;
                return true;
            case "ipset":
                kind = MatchKind.IpSet;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    private static string FormatRoutingMode(RoutingMode mode) => mode switch
    {
        RoutingMode.Proxy => "proxy",
        RoutingMode.Desync => "desync",
        _ => "direct",
    };

    private static bool TryParseRoutingMode(string? text, out RoutingMode mode)
    {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "proxy" or "vpn" or "tunnel" or "туннель" or "впн":
                mode = RoutingMode.Proxy;
                return true;
            case "desync" or "десинк":
                mode = RoutingMode.Desync;
                return true;
            case "direct" or "напрямую":
                mode = RoutingMode.Direct;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    private static bool TryParseAdapterDnsMode(string? text, out AdapterDnsMode mode)
    {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "keep" or "не трогать" or "off":
                mode = AdapterDnsMode.Keep;
                return true;
            case "automatic" or "auto" or "автоматически" or "dhcp":
                mode = AdapterDnsMode.Automatic;
                return true;
            case "resolver" or "selected" or "выбранный" or "выбранный резолвер":
                mode = AdapterDnsMode.Resolver;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    private async Task ReapplyAdapterDnsAfterRollbackAsync(CancellationToken cancellationToken)
    {
        try
        {
            var restored = AppSettings.Load(AppSettings.DefaultPath);
            if (restored.AdapterDns != AdapterDnsMode.Keep)
            {
                var res = await AdapterDns.ApplyAsync(restored, cancellationToken).ConfigureAwait(false);
                _log("AdapterDns после отката: " + res.Describe(restored.AdapterDns));
            }
        }
        catch (Exception ex)
        {
            _log("AdapterDns после отката: " + ex.GetBaseException().Message);
        }
    }
}

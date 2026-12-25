using System.Net;
using System.Security.Cryptography;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.ModApi;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Mods;

internal sealed partial class ModAutomationHost
{
    private readonly object _watchSync = new();
    private readonly SemaphoreSlim _captureWatchGate = new(1, 1);
    private ConnectionWatch? _bgWatch;
    private CancellationTokenSource? _bgWatchCts;
    private Task? _bgWatchLoop;
    private bool _bgWatchLearning;
    private readonly List<string> _bgWatchLearned = [];

    // -------------------------------------------------------------------------
    // Пины и файл hosts
    // -------------------------------------------------------------------------

    public ModHostsAndPinsSnapshot GetHostsAndPins()
    {
        var entries = HostsEditor.Parse();
        var pinsAll = HostsEditor.PinsAll();
        var pinsVia = HostsEditor.PinsVia();
        var desyncPins = HostsEditor.DesyncPins();

        var mappedEntries = entries.Select(e =>
        {
            bool inBlock = e.Names.Any(n => pinsAll.ContainsKey(n));
            string? via = e.Names.Select(n => pinsVia.TryGetValue(n, out var v) ? v : null).FirstOrDefault(v => v is not null)
                ?? HostsEditor.Via(e.Note ?? string.Empty);
            bool withDesync = e.Names.Any(n => desyncPins.Contains(n));

            return new ModHostsEntryInfo(
                e.Line,
                e.Address,
                e.Names,
                e.Enabled,
                inBlock,
                via,
                withDesync,
                e.Note);
        }).ToList();

        var solutions = PinSolutions.Load()
            .Select(sol =>
            {
                var st = PinSolutions.StateOf(sol);
                return new ModPinSolutionInfo(sol.Id, sol.Name, st.Pinned, st.Total, st.Elsewhere, sol.Note);
            })
            .ToList();

        var intermediaries = IntermediaryDns.All()
            .Select(i => new ModIntermediaryInfo(i.Key, i.Name, i.Own, i.DohName))
            .ToList();

        return new ModHostsAndPinsSnapshot(
            mappedEntries.Count,
            pinsAll.Count,
            mappedEntries,
            solutions,
            intermediaries);
    }

    public async Task<ModActionResult> PinHostsAsync(
        IReadOnlyDictionary<string, IReadOnlyList<string>> entries,
        bool withDesync = false,
        string? viaIntermediaryKey = null,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        if (entries is null || entries.Count == 0)
            return new ModActionResult(false, "Не переданы пары «домен → IP» для записи в hosts.");

        var normalized = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawHost, rawAddrs) in entries)
        {
            var host = SiteFixer.HostOf(rawHost) ?? rawHost.Trim().ToLowerInvariant();
            if (host.Length == 0 || !host.Contains('.'))
                return new ModActionResult(false, $"Некорректное имя домена «{rawHost}».");

            var validAddrs = (rawAddrs ?? [])
                .Select(a => a.Trim())
                .Where(a => IPAddress.TryParse(a, out _))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (validAddrs.Count == 0)
                return new ModActionResult(false, $"Для «{host}» не указано ни одного корректного IP-адреса.");

            normalized[host] = validAddrs;
        }

        try
        {
            PinResult res;
            if (withDesync)
            {
                res = HostsEditor.PinWithDesync(normalized, note: note);
            }
            else
            {
                IReadOnlyDictionary<string, string>? via = null;
                if (!string.IsNullOrWhiteSpace(viaIntermediaryKey))
                {
                    var key = viaIntermediaryKey.Trim();
                    via = normalized.Keys.ToDictionary(k => k, _ => key, StringComparer.OrdinalIgnoreCase);
                }

                res = HostsEditor.Repin(normalized, note: note, via: via);
            }

            await HostsEditor.FlushDnsAsync().ConfigureAwait(false);
            _log($"hosts: прибито {normalized.Count} имён (всего в блоке {res.Pinned}, backup={res.Backup ?? "нет"})");
            return new ModActionResult(
                true,
                $"Записано в блок NetZapret файла hosts ({normalized.Count} имён, всего пинов в блоке: {res.Pinned}). Кэш DNS сброшен.",
                NeedsRestart: true);
        }
        catch (Exception ex)
        {
            return new ModActionResult(false, "Не удалось записать hosts: " + ex.GetBaseException().Message);
        }
    }

    public async Task<ModActionResult> UnpinHostsAsync(
        IReadOnlyList<string> names,
        CancellationToken cancellationToken = default)
    {
        var clean = (names ?? [])
            .Select(n => SiteFixer.HostOf(n) ?? n.Trim().ToLowerInvariant())
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (clean.Count == 0)
            return new ModActionResult(false, "Не указаны имена для снятия пина.");

        try
        {
            var res = HostsEditor.Unpin(clean);
            await HostsEditor.FlushDnsAsync().ConfigureAwait(false);
            _log($"hosts: сняты пины ({clean.Count} имён, осталось {res.Pinned})");
            return new ModActionResult(
                true,
                $"Сняты пины для {clean.Count} имён (в блоке осталось: {res.Pinned}). Кэш DNS сброшен.",
                NeedsRestart: true);
        }
        catch (Exception ex)
        {
            return new ModActionResult(false, "Не удалось снять пины: " + ex.GetBaseException().Message);
        }
    }

    public async Task<ModActionResult> SetPinSolutionAsync(
        string solutionId,
        bool enable,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(solutionId))
            return new ModActionResult(false, "Не указан id готового решения пина.");

        var solutions = PinSolutions.Load();
        var sol = solutions.FirstOrDefault(s =>
            string.Equals(s.Id, solutionId.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.Name, solutionId.Trim(), StringComparison.OrdinalIgnoreCase));

        if (sol is null)
            return new ModActionResult(false, $"Решение пинов «{solutionId}» не найдено.");

        try
        {
            PinResult res;
            if (enable)
            {
                bool haveV6 = await HostsEditor.HasIpV6Async(cancellationToken).ConfigureAwait(false);
                if (PinSolutions.Unavailable(sol, haveV6) is { } reason)
                    return new ModActionResult(false, reason);

                res = PinSolutions.Enable(sol, haveV6);
            }
            else
            {
                res = PinSolutions.Disable(sol);
            }

            await HostsEditor.FlushDnsAsync().ConfigureAwait(false);
            _log($"hosts: решение «{sol.Name}» {(enable ? "включено" : "выключено")} (пинов в блоке {res.Pinned})");
            return new ModActionResult(
                true,
                $"Решение «{sol.Name}» {(enable ? "включено" : "выключено")} (пинов в блоке: {res.Pinned}). Кэш DNS сброшен.",
                NeedsRestart: true);
        }
        catch (Exception ex)
        {
            return new ModActionResult(false, "Не удалось изменить решение пина: " + ex.GetBaseException().Message);
        }
    }

    public async Task<ModActionResult> EditHostsLinesAsync(
        string action,
        IReadOnlyList<int> lineNumbers,
        CancellationToken cancellationToken = default)
    {
        var lines = (lineNumbers ?? []).Where(l => l >= 0).Distinct().ToList();
        if (lines.Count == 0)
            return new ModActionResult(false, "Не указаны номера строк hosts.");

        var key = (action ?? string.Empty).Trim().ToLowerInvariant();
        try
        {
            string msg;
            switch (key)
            {
                case "enable":
                {
                    var lineSet = lines.ToHashSet();
                    var targets = HostsEditor.Parse()
                        .Where(e => lineSet.Contains(e.Line))
                        .SelectMany(e => e.Names.Select(n => (e.Line, n)))
                        .ToList();
                    var (backup, changed) = HostsEditor.SetEnabled(targets, enabled: true);
                    msg = $"Включено записей в hosts: {changed} (бекап: {backup}).";
                    break;
                }
                case "disable" or "comment":
                {
                    var lineSet = lines.ToHashSet();
                    var targets = HostsEditor.Parse()
                        .Where(e => lineSet.Contains(e.Line))
                        .SelectMany(e => e.Names.Select(n => (e.Line, n)))
                        .ToList();
                    var (backup, changed) = HostsEditor.SetEnabled(targets, enabled: false);
                    msg = $"Закомментировано записей в hosts: {changed} (бекап: {backup}).";
                    break;
                }
                case "remove" or "delete":
                {
                    var backup = HostsEditor.Remove(lines);
                    msg = $"Удалено строк из hosts: {lines.Count} (бекап: {backup}).";
                    break;
                }
                default:
                    return new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: enable, disable, remove.");
            }

            await HostsEditor.FlushDnsAsync().ConfigureAwait(false);
            _log("hosts: " + msg);
            return new ModActionResult(true, msg + " Кэш DNS сброшен.", NeedsRestart: true);
        }
        catch (Exception ex)
        {
            return new ModActionResult(false, "Не удалось отредактировать hosts: " + ex.GetBaseException().Message);
        }
    }

    public async Task<IReadOnlyList<ModPinHealthInfo>> CheckPinsAsync(CancellationToken cancellationToken = default)
    {
        var entries = HostsEditor.Parse();
        var checkedList = await HostsEditor.CheckAsync(entries, cancellationToken).ConfigureAwait(false);

        return checkedList
            .Select(p => new ModPinHealthInfo(p.Address, p.Names, p.Alive, p.Tested, p.Skipped, Math.Round(p.Elapsed.TotalMilliseconds, 1)))
            .ToList();
    }

    public async Task<ModPinRefreshResultInfo> RefreshPinsAsync(CancellationToken cancellationToken = default)
    {
        var r = await PinRefresh.RunAsync(cancellationToken).ConfigureAwait(false);
        if (r.Changes.Count > 0 || r.Moved.Count > 0 || r.Reordered.Count > 0)
            await HostsEditor.FlushDnsAsync().ConfigureAwait(false);

        return new ModPinRefreshResultInfo(
            r.Checked,
            r.Changes,
            r.Moved,
            r.Reordered,
            r.Dead,
            r.Silent,
            r.Suspects,
            r.Backup,
            r.Error);
    }

    public async Task<ModPinPickResultInfo> PickPinsAsync(
        IReadOnlyList<string> hosts,
        bool apply = false,
        CancellationToken cancellationToken = default)
    {
        var clean = (hosts ?? [])
            .Select(h => SiteFixer.HostOf(h) ?? h.Trim().ToLowerInvariant())
            .Where(h => h.Length > 0 && h.Contains('.'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        if (clean.Count == 0)
            return new ModPinPickResultInfo(false, "Не указаны корректные домены для подбора пинов.", null, []);

        var reach = await IntermediaryDns.ReachAsync(clean, cancellationToken).ConfigureAwait(false);
        var picks = await PinPicker.PickAsync(
            clean,
            host => reach.Answers.TryGetValue(host, out var list) ? list : [],
            pool: [],
            progress: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var mapped = picks.Select(p =>
        {
            return new ModPinPickItemInfo(
                p.Host,
                p.Chosen?.Candidate.Address,
                p.Chosen?.Candidate.Label ?? p.Chosen?.Candidate.Source.ToString(),
                p.Chosen?.Candidate.Via,
                p.Chosen is { } c ? Math.Round(c.Elapsed.TotalMilliseconds, 1) : null,
                PinPicker.Rejections(p));
        }).ToList();

        string? backup = null;
        bool applied = false;

        if (apply)
        {
            var toPin = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var viaMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in mapped)
            {
                if (!string.IsNullOrWhiteSpace(item.ChosenAddress))
                {
                    toPin[item.Host] = item.ChosenAddress;
                    if (!string.IsNullOrWhiteSpace(item.ChosenViaKey))
                        viaMap[item.Host] = item.ChosenViaKey;
                }
            }

            if (toPin.Count > 0)
            {
                var pinRes = HostsEditor.Pin(toPin, note: "MCP PinPicker", via: viaMap.Count > 0 ? viaMap : null);
                await HostsEditor.FlushDnsAsync().ConfigureAwait(false);
                backup = pinRes.Backup;
                applied = true;
                _log($"PinPicker: прибито {toPin.Count} имён");
            }
        }

        return new ModPinPickResultInfo(
            applied,
            PinPicker.Summarize(picks, clean[0]),
            backup,
            mapped);
    }

    // -------------------------------------------------------------------------
    // TG Proxy
    // -------------------------------------------------------------------------

    public ModTgProxyStatus GetTgProxyStatus()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        bool inSupervisor = state is not null
            && state.IsSupervisorAlive()
            && state.Services.Any(s => s.Name == TgWsProxyService.ServiceName);

        var tuning = TgProxyTune.Load();
        var bridges = tuning?.Bridges
            .Select(b => new ModTgBridgeInfo(b.Domain, b.Ms, b.Address))
            .ToList() ?? [];

        return new ModTgProxyStatus(
            settings.TelegramProxy,
            settings.TelegramProxyAlways,
            inSupervisor,
            TgWsProxyKeeper.Running,
            settings.TelegramProxyPort,
            settings.TelegramProxyLan,
            settings.TelegramProxySocks,
            settings.TelegramProxySocksPort,
            settings.TelegramProxyAuto,
            settings.TelegramProxyDirect,
            settings.TelegramProxyDirectOther,
            settings.TelegramProxyWorkerDomains,
            TgProxyTune.Describe(tuning),
            tuning?.At,
            tuning?.Direct,
            tuning?.DirectMs,
            bridges)
        {
            CfTimeoutSeconds = settings.TelegramProxyCfTimeout,
            CfTlsMode = settings.TelegramProxyCfTls.ToString(),
        };
    }

    public async Task<ModTgProxyTuneResult> TuneTgProxyAsync(bool save = true, CancellationToken cancellationToken = default)
    {
        var tuning = await TgProxyTune.RunAsync(cancellationToken).ConfigureAwait(false);
        if (save)
            TgProxyTune.Save(tuning);

        _log("TG Proxy автонастройка: " + TgProxyTune.Describe(tuning));
        return new ModTgProxyTuneResult(
            save,
            TgProxyTune.Describe(tuning),
            tuning.Direct,
            tuning.DirectMs,
            tuning.Bridges.Select(b => new ModTgBridgeInfo(b.Domain, b.Ms, b.Address)).ToList());
    }

    public ModActionResult ControlTgProxy(string action)
    {
        var key = (action ?? string.Empty).Trim().ToLowerInvariant();
        var settings = AppSettings.Load(AppSettings.DefaultPath);

        // Если прокси включается впервые и секрета ещё нет — генерируем локальный секрет
        // (наружу он никогда не отдаётся).
        if (settings.TelegramProxy && !TgWsProxy.IsSecret(settings.TelegramProxySecret))
        {
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            settings = settings with { TelegramProxySecret = secret };
            settings.Save(AppSettings.DefaultPath);
        }

        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        bool enginesHoldIt = state is not null
            && state.IsSupervisorAlive()
            && state.Services.Any(s => s.Name == TgWsProxyService.ServiceName);

        switch (key)
        {
            case "sync" or "start":
                TgWsProxyKeeper.Sync(settings, enginesHoldIt);
                _log("TG Proxy: sync выполнен");
                return new ModActionResult(true, enginesHoldIt
                    ? "TG Proxy работает внутри супервизора движков."
                    : (TgWsProxyKeeper.Running ? "TG Proxy запущен окном (без движков)." : "TG Proxy синхронизирован (проверьте TelegramProxy и TelegramProxyAlways)."));

            case "restart":
                TgWsProxyKeeper.Restart(settings, enginesHoldIt);
                _log("TG Proxy: перезапуск выполнен");
                return new ModActionResult(true, enginesHoldIt
                    ? "TG Proxy держит супервизор — для его перезапуска перезапустите движки."
                    : "TG Proxy перезапущен.");

            case "stop":
                TgWsProxyKeeper.Stop();
                _log("TG Proxy: остановлен");
                return new ModActionResult(true, enginesHoldIt
                    ? "Keeper остановлен, но TG Proxy всё ещё держит супервизор движков (отключите TelegramProxy и перезапустите движки)."
                    : "TG Proxy остановлен.");

            default:
                return new ModActionResult(false, $"Неизвестное действие «{action}». Доступно: sync, start, restart, stop.");
        }
    }

    // -------------------------------------------------------------------------
    // Моды (вкл/выкл)
    // -------------------------------------------------------------------------

    public IReadOnlyList<ModInstalledInfo> ListMods() =>
        ModRuntime.Current.Entries
            .Select(e => new ModInstalledInfo(
                e.Installed.Id,
                e.Installed.DisplayName,
                e.Installed.Manifest?.Version ?? string.Empty,
                e.Installed.Manifest?.Author ?? string.Empty,
                e.Installed.Manifest?.Description,
                e.Enabled,
                e.Active,
                e.Installed.HasCode,
                e.HashTrusted,
                e.Trust.ToString(),
                e.PendingDelete,
                e.PendingInstall,
                e.RuntimeError)
            {
                MinAppVersion = e.Installed.Manifest?.MinAppVersion,
                CompatibilityProblem = e.Installed.Manifest is { } mf
                    ? ModManifest.CompatibilityProblem(mf.ApiVersion, mf.MinAppVersion)
                    : null,
            })
            .ToList();

    public ModActionResult SetModEnabled(string modId, bool enabled, bool allowSelfDisable = false)
    {
        if (string.IsNullOrWhiteSpace(modId))
            return new ModActionResult(false, "Не указан id мода.");

        var id = modId.Trim();

        if (!enabled && string.Equals(id, "mcp", StringComparison.OrdinalIgnoreCase) && !allowSelfDisable)
            return new ModActionResult(false, "Самоотключение мода «mcp» заблокировано по умолчанию (передайте allowSelfDisable=true, если это действительно нужно).");

        bool exists = ModRuntime.Current.Entries.Any(e => string.Equals(e.Installed.Id, id, StringComparison.OrdinalIgnoreCase));
        if (!exists)
            return new ModActionResult(false, $"Мод «{id}» не найден среди установленных.");

        if (enabled)
        {
            // Не обходим ModTrustWindow для неподтверждённых сторонних сборок (.dll):
            // confirmedByUser=false позволяет включать контентные и уже доверенные пользователем моды.
            var res = ModRuntime.Current.Enable(id, confirmedByUser: false);
            if (res.NeedsConfirmation)
                return new ModActionResult(false, $"Мод «{id}» содержит код или правила без доверенной подписи — пользователь должен один раз подтвердить его включение на вкладке «Моды».");

            _log($"мод «{id}»: включение → {res.Message}");
            return new ModActionResult(res.Ok, res.Message, NeedsRestart: res.Ok);
        }

        // При самоотключении MCP выключаем его асинхронно чуть позже, чтобы успел
        // уйти HTTP-ответ клиенту до закрытия HttpListener.
        if (string.Equals(id, "mcp", StringComparison.OrdinalIgnoreCase))
        {
            _log($"мод «{id}»: запланировано самоотключение");
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(150).ConfigureAwait(false);
                    var msg = ModRuntime.Current.Disable(id);
                    _log($"мод «{id}»: самоотключение выполнено → {msg}");
                }
                catch (Exception ex)
                {
                    _log($"мод «{id}»: ошибка самоотключения → {ex.GetBaseException().Message}");
                }
            });
            return new ModActionResult(true, "Мод «mcp» будет выключен после отправки этого ответа.", NeedsRestart: true);
        }

        var msg = ModRuntime.Current.Disable(id);
        _log($"мод «{id}»: выключение → {msg}");
        return new ModActionResult(true, msg, NeedsRestart: true);
    }

    // -------------------------------------------------------------------------
    // Полный блокчек по каталогу сервисов
    // -------------------------------------------------------------------------

    public async Task<ModBlockCheckReport> RunBlockCheckAsync(
        IReadOnlyList<string>? services = null,
        string mode = "auto",
        int maxHosts = 60,
        bool includeAllResults = false,
        CancellationToken cancellationToken = default)
    {
        maxHosts = Math.Clamp(maxHosts, 1, 150);
        var modeKey = (mode ?? "auto").Trim().ToLowerInvariant();
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var (engine, zapretRoot) = RuleSetExpander.LoadFor(settings);
        int healthPort = EnginePorts.CurrentHealthPort();

        var serviceFilter = services is { Count: > 0 }
            ? services.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList()
            : null;

        UserRulesFile? userRules = null;
        if (serviceFilter is null)
        {
            try
            {
                userRules = UserRulesFile.Load();
            }
            catch (Exception)
            {
                // Свои правила не прочитались — прогон каталога продолжается.
            }
        }

        var targets = new List<(string Service, string Host)>();
        var seenHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var service in ServiceCatalog.All)
        {
            bool serviceMatches = serviceFilter is null
                || serviceFilter.Any(f => service.Name.Contains(f, StringComparison.OrdinalIgnoreCase));

            foreach (var part in service.Parts)
            {
                if (part.ByAddress || part.Bulk)
                    continue;

                if (!serviceMatches
                    && !serviceFilter!.Any(f => part.Name.Contains(f, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (serviceFilter is null && !ServiceRouting.IsActiveForGlobalCheck(part, userRules))
                    continue;

                var host = part.Probe;
                if (string.IsNullOrWhiteSpace(host))
                {
                    var list = HostListReader.Read(part.List, zapretRoot, out _);
                    host = list.FirstOrDefault(h =>
                        !string.IsNullOrWhiteSpace(h)
                        && !h.Contains('*')
                        && h.Contains('.')
                        && !NotWorthChecking.Contains(h));
                }

                if (string.IsNullOrWhiteSpace(host))
                    continue;

                host = host.Trim().TrimStart('*', '.').ToLowerInvariant();
                if (seenHosts.Add(host))
                {
                    targets.Add((service.Name, host));
                    if (targets.Count >= maxHosts)
                        break;
                }

                if (part.ExtraCheckHosts is { Count: > 0 })
                {
                    foreach (var extra in part.ExtraCheckHosts)
                    {
                        if (targets.Count >= maxHosts)
                            break;

                        var cleanExtra = extra.Trim().TrimStart('*', '.').ToLowerInvariant();
                        if (cleanExtra.Length > 0 && seenHosts.Add(cleanExtra))
                            targets.Add((service.Name, cleanExtra));
                    }

                    if (targets.Count >= maxHosts)
                        break;
                }
            }

            if (targets.Count >= maxHosts)
                break;
        }

        var reports = new TargetReport[targets.Count];
        using var sem = new SemaphoreSlim(6, 6);

        var tasks = targets.Select(async (item, idx) =>
        {
            await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (modeKey is "direct" or "bypass")
                    reports[idx] = await BlockCheck.ProbeAroundTunnelAsync(item.Host, item.Service, desync: false, cancellationToken).ConfigureAwait(false);
                else if (modeKey is "desync")
                    reports[idx] = await BlockCheck.ProbeAroundTunnelAsync(item.Host, item.Service, desync: true, cancellationToken).ConfigureAwait(false);
                else if (modeKey is "tunnel" or "vpn" or "proxy")
                    reports[idx] = await BlockCheck.ProbeThroughTunnelAsync(item.Host, item.Service, healthPort, cancellationToken).ConfigureAwait(false);
                else
                {
                    var decision = engine.Evaluate(ConnectionEvent.Describe(item.Host));
                    bool expectsTunnel = settings.Engines.Effective(decision.Mode, settings.TunnelCarriesRoutes) == RoutingMode.Proxy;
                    reports[idx] = await BlockCheck.CheckAsync(item.Host, item.Service, cancellationToken, throughTunnel: expectsTunnel).ConfigureAwait(false);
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

        int open = 0, limited = 0, closed = 0, unknown = 0;
        var byService = new Dictionary<string, (int Total, int Open, int Limited, int Closed, int Unknown)>(StringComparer.OrdinalIgnoreCase);
        var mappedAll = new List<ModProbeResult>(reports.Length);
        var problems = new List<ModProbeResult>();

        for (int i = 0; i < reports.Length; i++)
        {
            var r = reports[i];
            var svc = targets[i].Service;
            var reach = r.Reach;

            byService.TryGetValue(svc, out var agg);
            agg.Total++;

            switch (reach)
            {
                case Reach.Open: open++; agg.Open++; break;
                case Reach.Limited: limited++; agg.Limited++; break;
                case Reach.Closed: closed++; agg.Closed++; break;
                default: unknown++; agg.Unknown++; break;
            }

            byService[svc] = agg;
            var mapped = MapProbeResult(r, modeKey, Signatures.Find([r], hostsTable), dnsContext);
            mappedAll.Add(mapped);

            if (reach is Reach.Closed or Reach.Limited || !r.Opens)
                problems.Add(mapped);
        }

        string? comparisonSummary = null;
        IReadOnlyList<string>? comparisonOpened = null;
        IReadOnlyList<string>? comparisonBroken = null;
        try
        {
            if (BlockCheckDiff.LoadLatest() is { } prevReport)
            {
                var cmp = BlockCheckDiff.Compare(prevReport, reports, currentVideo: null);
                if (cmp.CommonHosts > 0)
                {
                    comparisonSummary = cmp.SummaryLine;
                    comparisonOpened = cmp.Opened;
                    comparisonBroken = cmp.Broken;
                }
            }
        }
        catch (Exception)
        {
        }

        return new ModBlockCheckReport(
            modeKey,
            reports.Length,
            open,
            limited,
            closed,
            unknown,
            batchFindings.Select(MapSignature).ToList(),
            byService.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new ModBlockCheckServiceSummary(kv.Key, kv.Value.Total, kv.Value.Open, kv.Value.Limited, kv.Value.Closed, kv.Value.Unknown))
                .ToList(),
            problems,
            includeAllResults ? mappedAll : null)
        {
            ComparisonSummary = comparisonSummary,
            ComparisonOpened = comparisonOpened,
            ComparisonBroken = comparisonBroken,
        };
    }

    // -------------------------------------------------------------------------
    // Живое ETW «Наблюдение» (Start / Stop / Capture)
    // -------------------------------------------------------------------------

    public ModWatchControlStatus GetWatchStatus()
    {
        lock (_watchSync)
        {
            if (_bgWatch is null)
                return new ModWatchControlStatus(false, null, 0, 0, 0, 0, false, []);

            return new ModWatchControlStatus(
                true,
                _bgWatch.Mode,
                _bgWatch.Total,
                _bgWatch.Matched,
                _bgWatch.NamesKnown,
                _bgWatch.Dropped,
                _bgWatchLearning,
                [.. _bgWatchLearned.TakeLast(30)]);
        }
    }

    public ModActionResult StartWatch(bool enableProgramLearning = true)
    {
        lock (_watchSync)
        {
            if (_bgWatch is not null)
                return new ModActionResult(true, "Фоновое «Наблюдение» уже запущено.");

            try
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                var learner = enableProgramLearning ? new ProgramRouteLearner() : null;
                var watch = ConnectionWatch.Start(settings, ConnectionWatch.DefaultJournal, learner);
                var cts = new CancellationTokenSource();

                _bgWatchLearned.Clear();
                watch.Learned += item =>
                {
                    lock (_watchSync)
                    {
                        _bgWatchLearned.Add($"{item.Program}: {item.Value}");
                        if (_bgWatchLearned.Count > 100)
                            _bgWatchLearned.RemoveAt(0);
                    }
                };

                _bgWatch = watch;
                _bgWatchCts = cts;
                _bgWatchLearning = enableProgramLearning;
                _bgWatchLoop = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var _ in watch.ReadAsync(cts.Token).ConfigureAwait(false))
                        {
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        _log("фоновое Наблюдение остановлено с ошибкой: " + ex.GetBaseException().Message);
                    }
                    finally
                    {
                        // Если сессию забрал внешний потребитель (окно/nz) или она сама завершилась
                        // без вызова StopWatchAsync, освобождаем ETW-ресурсы и CTS здесь, чтобы не текла сессия.
                        bool tookOwnership = false;
                        lock (_watchSync)
                        {
                            if (ReferenceEquals(_bgWatch, watch))
                            {
                                _bgWatch = null;
                                _bgWatchCts = null;
                                _bgWatchLoop = null;
                                _bgWatchLearning = false;
                                tookOwnership = true;
                            }
                        }

                        if (tookOwnership)
                        {
                            try { await watch.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
                            cts.Dispose();
                        }
                    }
                });

                _log($"фоновое Наблюдение запущено (autoLearn={enableProgramLearning})");
                return new ModActionResult(true, "Фоновое ETW «Наблюдение» запущено и пишет в runtime\\watch.log.");
            }
            catch (Exception ex)
            {
                return new ModActionResult(false, "Не удалось запустить ETW «Наблюдение»: " + ex.GetBaseException().Message);
            }
        }
    }

    public async Task<ModActionResult> StopWatchAsync(CancellationToken cancellationToken = default)
    {
        ConnectionWatch? watch;
        CancellationTokenSource? cts;
        Task? loop;

        lock (_watchSync)
        {
            watch = _bgWatch;
            cts = _bgWatchCts;
            loop = _bgWatchLoop;
            _bgWatch = null;
            _bgWatchCts = null;
            _bgWatchLoop = null;
            _bgWatchLearning = false;
        }

        if (watch is null)
            return new ModActionResult(true, "Фоновое «Наблюдение» не было запущено.");

        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        try { await watch.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        if (loop is not null)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false); }
            catch (Exception) { }
        }
        cts?.Dispose();

        _log("фоновое Наблюдение остановлено");
        return new ModActionResult(true, "Фоновое ETW «Наблюдение» остановлено.");
    }

    public async Task<ModWatchCaptureResult> CaptureWatchAsync(
        int durationSeconds = 10,
        string? processFilter = null,
        string? hostFilter = null,
        bool enableProgramLearning = true,
        CancellationToken cancellationToken = default)
    {
        durationSeconds = Math.Clamp(durationSeconds, 3, 60);

        // Если уже идёт фоновая сессия — просто подождём и прочитаем хвост watch.log,
        // чтобы не создавать вторую ETW-сессию ядра.
        await _captureWatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
        bool bgRunning;
        lock (_watchSync)
            bgRunning = _bgWatch is not null;

        if (bgRunning)
        {
            await Task.Delay(TimeSpan.FromSeconds(durationSeconds), cancellationToken).ConfigureAwait(false);
            var tail = ReadWatch(200, processFilter, hostFilter);
            return new ModWatchCaptureResult(
                true,
                $"Собрано из активного фонового «Наблюдения» за {durationSeconds} с.",
                durationSeconds,
                tail.ReturnedEntries,
                GetWatchStatus().RecentlyLearned,
                tail.Entries,
                tail.ProgramSummaries);
        }

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var learner = enableProgramLearning ? new ProgramRouteLearner() : null;
        var learned = new List<string>();
        var entries = new List<string>();
        var perProgram = new Dictionary<string, (int Count, HashSet<string> Domains, HashSet<string> Ips, Dictionary<string, int> Modes)>(
            StringComparer.OrdinalIgnoreCase);

        ConnectionWatch watch;
        try
        {
            // Включаем снимок уже открытых TCP-соединений, чтобы capture_watch видел
            // долгоживущие сокеты (например, YouTube SABR), открытые до старта окна захвата.
            watch = ConnectionWatch.Start(settings, ConnectionWatch.DefaultJournal, learner, includeActiveConnections: true);
        }
        catch (Exception ex)
        {
            return new ModWatchCaptureResult(false, "Не удалось запустить ETW «Наблюдение»: " + ex.GetBaseException().Message, durationSeconds, 0, [], [], []);
        }

        watch.Learned += item =>
        {
            lock (learned)
                learned.Add($"{item.Program}: {item.Value}");
        };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(TimeSpan.FromSeconds(durationSeconds));

        try
        {
            await foreach (var entry in watch.ReadAsync(linked.Token).ConfigureAwait(false))
            {
                var line = $"{entry.Time:HH:mm:ss}\t{entry.Process}\t{entry.Endpoint}\t{entry.Mode}\t{entry.Rule}";

                if (!string.IsNullOrWhiteSpace(processFilter)
                    && !entry.Process.Contains(processFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(hostFilter)
                    && !entry.Endpoint.Contains(hostFilter.Trim(), StringComparison.OrdinalIgnoreCase)
                    && !entry.Address.Contains(hostFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entries.Count < 250)
                    entries.Add(line);

                var prog = entry.Process;
                if (!perProgram.TryGetValue(prog, out var bucket))
                {
                    bucket = (0, new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase), new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
                }

                bucket.Count++;
                var hostPart = StripPort(entry.Endpoint);
                if (IPAddress.TryParse(hostPart, out _))
                    bucket.Ips.Add(hostPart);
                else if (hostPart.Contains('.'))
                    bucket.Domains.Add(hostPart);

                var modeWord = entry.Mode.ToString();
                bucket.Modes[modeWord] = bucket.Modes.GetValueOrDefault(modeWord) + 1;
                perProgram[prog] = bucket;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Штатное окончание интервала захвата.
        }
        finally
        {
            try { await watch.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { }
        }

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

        return new ModWatchCaptureResult(
            true,
            $"Захвачено соединений: {perProgram.Values.Sum(v => v.Count)} за {durationSeconds} с.",
            durationSeconds,
            perProgram.Values.Sum(v => v.Count),
            learned,
            entries,
            summaries);
        }
        finally
        {
            _captureWatchGate.Release();
        }
    }

    private void DisposeWatch()
    {
        try
        {
            StopWatchAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
        }
    }
}

using System.Net;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>Запись о применённом автонастройкой Discord «пине сервиса» — для чистого отката.</summary>
public sealed record AppliedServicePin(
    string SolutionId,
    string SolutionName,
    UserRuleEntry Applied,
    UserRuleEntry? Previous);

/// <summary>Итог записи «пинов сервиса» в hosts и rules.user.yaml.</summary>
public sealed record ServicePinsApplyResult(
    IReadOnlyList<AppliedServicePin> Applied,
    string? Error)
{
    public bool Ok => string.IsNullOrWhiteSpace(Error);
}

/// <summary>
/// Оркестратор автонастройки Discord: замер всех частей, живой подбор TCP-рецептов
/// через пробный <see cref="RecipeTrial"/> без остановки движков, проверка «пинов сервиса»
/// из <c>pin-solutions.yaml</c>, запись настроек и откат.
/// </summary>
public static class DiscordTuneRun
{
    private static readonly TimeSpan TrialTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Порядок перебора рецептов каталога при подборе TCP-рецепта для Discord.</summary>
    public static IReadOnlyList<string> CandidateRecipes { get; } =
    [
        "fake-multidisorder",
        "multidisorder",
        "hostfakesplit",
        "seqovl-4pda",
        "hostfakesplit-multi",
        "clone-fake-multidisorder",
        "tls-multisplit-sni",
        "syndata",
        "fake-seqovl-steam-chat",
        "hostfakesplit-stealth",
    ];

    /// <summary>Мерит все части Discord; <c>null</c> — мерить бессмысленно (аварийный выключатель).</summary>
    public static async Task<(DiscordProbeReport? Report, string? Why)> MeasureAsync(
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        bool engines = state is not null && state.IsSupervisorAlive();
        var winws = engines
            ? state!.Services.FirstOrDefault(s => s.Name == "winws2" && s.Health is ServiceHealth.Healthy or ServiceHealth.Degraded)
            : null;

        if (engines && settings.KillSwitchActive)
            return (null, "аварийный выключатель закрывает всё мимо туннеля — Discord мимо VPN не мерился");

        var report = await DiscordNodes.MeasureAsync(
            desync: winws is not null,
            aside: winws is { KeepsProbesOut: true },
            presetName: settings.PresetName,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return (report, null);
    }

    /// <summary>
    /// Полный цикл автонастройки: замер, при сломанных TCP-частях — живой подбор рецептов
    /// в пробном <see cref="RecipeTrial"/>, затем решение <see cref="DiscordTuner.Decide"/>.
    /// </summary>
    public static async Task<(DiscordProbeReport? Report, DiscordDecision? Decision, string? Why)> TuneAsync(
        AppSettings settings,
        DiscordSymptoms symptoms,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        string who = "окно")
    {
        // Если пользователь вычистил чужие строки hosts вручную без перезапуска движков (NZ-D886CB, 13.12),
        // на лету синхронизируем desync-exclude.txt, чтобы winws2 перечитал щит до замера.
        var sync = ShieldSync.SyncIfStale(settings);
        if (sync.Updated)
        {
            DiscordTuneLog.Note(
                $"обновлён живой щит desync-exclude.txt (убрано устаревших: {sync.RemovedNames.Count}, добавлено: {sync.AddedNames.Count})",
                who);
            progress?.Report("Обновляю живой щит winws2 после изменений в hosts…");
            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }

        progress?.Report("Проверяю части Discord: обновления, сайт, шлюз, картинки (TCP и QUIC), голос (443, 2083, UDP)…");

        var (report, why) = await MeasureAsync(settings, cancellationToken).ConfigureAwait(false);
        if (report is null)
        {
            DiscordTuneLog.Failed("замер не вышел: " + why, who);
            return (null, null, why);
        }

        if (!report.Desync)
        {
            DiscordTuneLog.Measured(settings, symptoms, report, null, who);
            return (report, null, "десинк не работает — настраивать нечего; запустите движки");
        }

        var context = BuildContext(settings);
        DiscordTrialResults trials;
        if (report.InternetReachable == false || report.MeasuredCount == 0)
        {
            trials = new DiscordTrialResults();
        }
        else
        {
            trials = await TryRecipesForFailedGroupsAsync(settings, report, symptoms, progress, who, cancellationToken).ConfigureAwait(false);
            trials = await TryServicePinsForUnsolvedGroupsAsync(report, symptoms, trials, progress, cancellationToken).ConfigureAwait(false);
        }

        var decision = DiscordTuner.Decide(report, symptoms, trials, context);
        DiscordTuneLog.Measured(settings, symptoms, report, decision, who);
        return (report, decision, null);
    }

    /// <summary>
    /// Собирает контекст текущего пресета, правил и доступных голосовых подделок.
    /// </summary>
    public static DiscordTunerContext BuildContext(AppSettings settings, string? root = null)
    {
        var (presetHasQuic, presetHasVoiceIp, presetVoiceBlob, availableVoiceBlobs) = InspectPreset(settings, root);

        var rulesPath = string.IsNullOrEmpty(root)
            ? UserRulesFile.DefaultPath
            : Path.Combine(root, UserRulesFile.DefaultPath);

        IReadOnlyList<UserRuleEntry> rules = [];
        try
        {
            if (File.Exists(rulesPath))
                rules = RulesShare.Read(rulesPath);
        }
        catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException)
        {
        }

        bool voiceViaVpn = DiscordVoiceLearn.RoutedToVpn(rules)
            || (settings.Engines.TunnelTakesAll && !settings.HybridProxyOnlyActive);

        var ipFallbackEntry = rules.FirstOrDefault(e =>
            e.Enabled && e.Match == MatchKind.IpSet && e.Matches("config/lists/ipset-discord.txt"));
        bool ipFallbackUserOff = ipFallbackEntry is { Off: true } or { Mode: RoutingMode.Direct };

        // Учитываем ручную подмену в «Подделках секций» (FakeSwaps) для голосовой секции.
        string? swappedVoiceBlob = null;
        if (!string.IsNullOrWhiteSpace(settings.PresetName))
        {
            swappedVoiceBlob = settings.FakeSwaps
                .FirstOrDefault(s =>
                    string.Equals(s.Preset, settings.PresetName, StringComparison.OrdinalIgnoreCase)
                    && (s.Section.Contains("Голосовые звонки", StringComparison.OrdinalIgnoreCase)
                        || s.Section.Contains("Discord voice", StringComparison.OrdinalIgnoreCase)))
                ?.Blob;
        }

        var baseRulesPath = string.IsNullOrEmpty(root)
            ? settings.RulesPath
            : Path.IsPathRooted(settings.RulesPath) ? settings.RulesPath : Path.Combine(root, settings.RulesPath);

        var shieldBypassed = FindShieldBypassedDiscordDomains(
            settings,
            rulesPath,
            hostsPath: null,
            baseRulesPath: baseRulesPath,
            excludePath: string.IsNullOrEmpty(root) ? null : Path.Combine(root, WinwsCommandLine.DefaultExcludeListPath),
            keepPath: string.IsNullOrEmpty(root) ? null : Path.Combine(root, WinwsCommandLine.DefaultKeepListPath));

        return new DiscordTunerContext
        {
            CurrentTune = settings.Discord,
            PresetHasQuic = presetHasQuic,
            PresetHasVoiceIpFallback = presetHasVoiceIp,
            CurrentVoiceBlob = settings.Discord?.VoiceFakeBlob ?? swappedVoiceBlob ?? presetVoiceBlob,
            AvailableVoiceBlobs = availableVoiceBlobs,
            CaptureWidth = settings.Capture,
            VoiceRoutedToVpn = voiceViaVpn,
            IpFallbackUserOff = ipFallbackUserOff,
            ShieldBypassedDomains = shieldBypassed,
            GameFilterEnabled = settings.GameFilter,
        };
    }

    private static readonly (string Host, string Label)[] ShieldCheckHosts =
    [
        ("updates.discord.com", "updates.discord.com"),
        ("stable.dl2.discordapp.net", "stable.dl2.discordapp.net"),
        ("discord.com", "discord.com"),
        ("gateway.discord.gg", "gateway.discord.gg"),
        ("cdn.discordapp.com", "cdn.discordapp.com"),
        ("media.discordapp.net", "media.discordapp.net"),
        ("images-ext-1.discordapp.net", "images-ext-1.discordapp.net"),
        ("probe.discord.media", "*.discord.media"),
    ];

    /// <summary>
    /// Находит домены Discord, выведенные из-под десинка щитом («напрямую» или «через VPN» при выключенном туннеле),
    /// с указанием конкретного правила-виновника (например, забытого «*.discord.com → напрямую», отчёт NZ-3929CF, 13.12).
    /// </summary>
    internal static IReadOnlyList<string> FindShieldBypassedDiscordDomains(
        AppSettings settings,
        string? rulesPath = null,
        string? hostsPath = null,
        string? baseRulesPath = null,
        string? excludePath = null,
        string? keepPath = null)
    {
        try
        {
            var effectiveBase = baseRulesPath ?? settings.RulesPath;
            if (string.IsNullOrWhiteSpace(effectiveBase) || !File.Exists(effectiveBase))
                return [];

            var effectiveSettings = string.Equals(effectiveBase, settings.RulesPath, StringComparison.OrdinalIgnoreCase)
                ? settings
                : settings with { RulesPath = effectiveBase };

            var mode = effectiveSettings.Engines.Mode;
            var loaded = RuleSetLoader.LoadFor(effectiveSettings, mode, userPath: rulesPath ?? UserRulesFile.DefaultPath);
            var ruleSet = loaded.RuleSet with { Operating = mode };
            RuleSetExpander.Expand(ruleSet, ZapretPaths.Discover()?.Root);
            var engine = new RuleEngine(ruleSet);
            var exclusions = HostsFile.DescribeDesyncExclusions(ruleSet, hostsPath, tunnelUp: effectiveSettings.TunnelCarriesRoutes);
            var holes = HostsFile.ShieldHoleSet(HostsFile.CollectShieldHoles(ruleSet, exclusions));

            IReadOnlyList<UserRuleEntry> userRules = [];
            var uPath = rulesPath ?? UserRulesFile.DefaultPath;
            if (File.Exists(uPath))
            {
                try { userRules = RulesShare.Read(uPath); }
                catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException) { }
            }

            var liveExPath = excludePath ?? WinwsCommandLine.DefaultExcludeListPath;
            var liveKpPath = keepPath ?? WinwsCommandLine.DefaultKeepListPath;
            var liveExcluded = ShieldSync.ReadListFile(liveExPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var liveKeep = ShieldSync.ReadListFile(liveKpPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var grouped = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var now = DateTimeOffset.Now;

            void AddNote(string ruleNote, string label)
            {
                if (!grouped.TryGetValue(ruleNote, out var list))
                    grouped[ruleNote] = list = [];

                if (!list.Contains(label, StringComparer.OrdinalIgnoreCase))
                    list.Add(label);
            }

            foreach (var (host, label) in ShieldCheckHosts)
            {
                var why = HostsFile.BypassFor(exclusions, host, holes);
                if (why is DesyncBypass.Direct or DesyncBypass.VpnWithoutTunnel)
                {
                    var decision = engine.Evaluate(new ConnectionEvent
                    {
                        Timestamp = now,
                        Protocol = ProtocolKind.Tcp,
                        Hostname = host,
                        RemotePort = 443,
                    });

                    string ruleNote;
                    if (decision.Rule is { } rule)
                    {
                        var name = RulesShare.NameOf(new UserRuleEntry
                        {
                            Match = rule.Match,
                            Value = rule.Value,
                            Mode = rule.Mode,
                        });

                        var userEntry = userRules.FirstOrDefault(e => e.Enabled && !e.Off && e.Match == rule.Match && e.Matches(rule.Value));
                        if (userEntry is { Special: RouteSpecial.RelayPin } && RoutePins.StateOf(userEntry, hostsPath).Pinned == 0)
                            ruleNote = $"правило «{name}» (старый пин посредника без строк в hosts → напрямую)";
                        else if (why == DesyncBypass.VpnWithoutTunnel)
                            ruleNote = $"правило «{name}» (через VPN, но туннель не поднят)";
                        else
                            ruleNote = $"правило «{name}» (напрямую)";
                    }
                    else
                    {
                        ruleNote = why == DesyncBypass.VpnWithoutTunnel ? "через VPN без туннеля" : "напрямую";
                    }

                    AddNote(ruleNote, label);
                }
                else if (why == DesyncBypass.None && liveExcluded.Count > 0 && ShieldSync.IsLiveShielded(host, liveExcluded, liveKeep))
                {
                    // Домена уже нет ни в правилах, ни в hosts, но он остался в живом desync-exclude.txt
                    // от прошлого запуска движков (NZ-D886CB, 13.12).
                    AddNote("устаревший файл щита desync-exclude.txt (перезапустите движки)", label);
                }
            }

            return grouped
                .Select(p => $"{string.Join(", ", p.Value)} ← {p.Key}")
                .ToList();
        }
        catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Проверяет, есть ли у текущего пресета QUIC по имени и UDP-секция голоса (после AddressSectionsOff).</summary>
    public static (bool PresetHasQuic, bool PresetHasVoiceIpFallback, string? PresetVoiceBlob, IReadOnlyList<string> AvailableVoiceBlobs) InspectPreset(
        AppSettings settings,
        string? root = null)
    {
        bool hasQuic = false;
        bool hasVoiceIp = false;
        string? voiceBlob = null;
        var availableBlobs = new List<string>();

        try
        {
            var paths = ZapretPaths.Discover();
            var zapretRoot = paths?.Root;

            if (zapretRoot is not null)
            {
                var binDir = Path.Combine(zapretRoot, "bin");
                if (Directory.Exists(binDir))
                {
                    foreach (var name in DiscordTuner.VoiceBlobLadder)
                    {
                        if (File.Exists(Path.Combine(binDir, name)))
                            availableBlobs.Add(name);
                    }
                }
            }

            if (settings.PresetName is { Length: > 0 } presetName && ZapretPaths.FindPreset(presetName) is { } presetPath)
            {
                var offPath = string.IsNullOrEmpty(root)
                    ? AddressSectionsOff.DefaultPath
                    : Path.Combine(root, AddressSectionsOff.DefaultPath);

                var loaded = AddressSectionsOff.Strip(new PresetReader().Load(presetPath), AddressSectionsOff.Read(offPath), out _);
                hasQuic = DiscordAddon.PresetHasQuicSection(loaded);
                hasVoiceIp = DiscordAddon.PresetHasVoiceIpFallback(loaded);
                voiceBlob = DiscordAddon.PresetVoiceBlob(loaded);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return (hasQuic, hasVoiceIp, voiceBlob, availableBlobs);
    }

    /// <summary>
    /// Записывает настройку Discord (и при необходимости переключает <c>CaptureWidth</c> с «Только сайты»
    /// на «Как в пресете» и дописывает новые подсети голоса).
    /// </summary>
    public static AppSettings Save(
        DiscordTune? tune,
        CaptureWidth? newCapture = null,
        IReadOnlyList<string>? appendVoiceSubnets = null,
        string? path = null,
        string who = "окно",
        IReadOnlyList<string>? appliedServicePins = null)
    {
        var file = path ?? AppSettings.DefaultPath;
        var before = AppSettings.Load(file);
        var updated = before with
        {
            Discord = tune,
            Capture = newCapture ?? before.Capture,
        };
        updated.Save(file);

        if (appendVoiceSubnets is { Count: > 0 })
            AppendVoiceSubnets(appendVoiceSubnets);

        if (path is null)
        {
            var (hasQuic, hasVoiceIp, _, _) = InspectPreset(updated);
            bool captureChanged = newCapture is not null && newCapture != before.Capture;
            bool restart = captureChanged
                || !DiscordAddon.SameLine(before.Discord, tune, hasQuic, hasVoiceIp)
                || appendVoiceSubnets is { Count: > 0 }
                || appliedServicePins is { Count: > 0 };
            DiscordTuneLog.Saved(before.Discord, tune, restart, who, appliedServicePins);
        }

        return updated;
    }

    /// <summary>
    /// Ставит подобранные автонастройкой «пины сервиса» в наш блок <c>hosts</c> (с пометкой <c># nz:desync</c>)
    /// и записывает особый маршрут <see cref="RouteSpecial.ServicePin"/> в <c>rules.user.yaml</c>.
    /// При отказе или откате защитником возвращает всё уже поставленное в исходное состояние.
    /// </summary>
    public static ServicePinsApplyResult ApplyServicePins(
        IReadOnlyList<DiscordServicePinPick> pins,
        bool haveIpV6,
        string? rulesPath = null,
        string? hostsPath = null,
        string? solutionsPath = null)
    {
        var todo = pins
            .Where(p => p.Found)
            .DistinctBy(p => p.SolutionId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (todo.Count == 0)
            return new([], null);

        var solutions = PinSolutions.Load(solutionsPath);
        UserRulesFile file;
        try
        {
            file = UserRulesFile.Load(rulesPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
        {
            return new([], "не удалось прочитать rules.user.yaml: " + ex.Message);
        }

        var applied = new List<AppliedServicePin>();

        void UndoHostsOnly()
        {
            for (int i = applied.Count - 1; i >= 0; i--)
            {
                var item = applied[i];
                try
                {
                    RoutePins.Remove(item.Applied, hostsPath, solutions);
                    if (item.Previous is { Special: RouteSpecial.ServicePin or RouteSpecial.RelayPin, Off: false, Enabled: true })
                        RoutePins.Apply(item.Previous, haveIpV6, hostsPath, solutions);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        foreach (var pin in todo)
        {
            var solution = RoutePins.Solution(pin.SolutionId, solutions);
            if (solution is null)
            {
                UndoHostsOnly();
                return new([], $"решения «{pin.SolutionId}» нет в pin-solutions.yaml");
            }

            if (PinSolutions.Unavailable(solution, haveIpV6) is { } unavailable)
            {
                UndoHostsOnly();
                return new([], $"пин «{solution.Name}» недоступен: {unavailable}");
            }

            var prev = file.Entries.FirstOrDefault(e => e.Match == MatchKind.HostList && e.Matches(pin.RuleList));
            var recipe = prev is { Off: false, Mode: RoutingMode.Desync } ? prev.Recipe : null;

            var entry = new UserRuleEntry
            {
                Match = MatchKind.HostList,
                Value = pin.RuleList,
                Mode = RouteSpecials.ModeOf(RouteSpecial.ServicePin),
                Recipe = recipe,
                Enabled = true,
                Special = RouteSpecial.ServicePin,
                Pin = solution.Id,
                PinHosts = UserRuleEntry.NoHosts,
            };

            bool removedPrevPin = false;
            try
            {
                if (prev is { Special: RouteSpecial.ServicePin or RouteSpecial.RelayPin }
                    && (prev.Special != RouteSpecial.ServicePin || !string.Equals(prev.Pin, solution.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    RoutePins.Remove(prev, hostsPath, solutions);
                    removedPrevPin = true;
                }

                var result = RoutePins.Apply(entry, haveIpV6, hostsPath, solutions);
                if (result?.Reverted is { } reverted)
                {
                    if (removedPrevPin && prev is { Off: false, Enabled: true })
                        RoutePins.Apply(prev, haveIpV6, hostsPath, solutions);
                    UndoHostsOnly();
                    return new([], "hosts откатили сразу после записи — " + reverted);
                }
            }
            catch (UnauthorizedAccessException)
            {
                UndoHostsOnly();
                return new([], "hosts не записался: нужны права администратора");
            }
            catch (IOException ex)
            {
                UndoHostsOnly();
                return new([], "hosts не записался: " + ex.Message);
            }

            var within = ServiceCatalog.All
                .SelectMany(s => s.Parts)
                .FirstOrDefault(p => string.Equals(p.List, pin.RuleList, StringComparison.OrdinalIgnoreCase))
                ?.Within;

            file.SetSpecial(MatchKind.HostList, pin.RuleList, RouteSpecial.ServicePin, recipe, solution.Id, hosts: null, before: within);
            applied.Add(new AppliedServicePin(solution.Id, solution.Name, entry, prev));
        }

        try
        {
            file.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UndoHostsOnly();
            return new([], "rules.user.yaml не записался: " + ex.Message);
        }

        if (hostsPath is null)
            HostsEditor.FlushDns();

        return new(applied, null);
    }

    /// <summary>
    /// Откатывает поставленные автонастройкой Discord «пины сервиса»: снимает их из <c>hosts</c>
    /// и возвращает прежние записи в <c>rules.user.yaml</c>.
    /// </summary>
    public static string? RollbackServicePins(
        IReadOnlyList<AppliedServicePin> applied,
        bool haveIpV6,
        string? rulesPath = null,
        string? hostsPath = null,
        string? solutionsPath = null)
    {
        if (applied.Count == 0)
            return null;

        var solutions = PinSolutions.Load(solutionsPath);
        var errors = new List<string>();

        UserRulesFile? file = null;
        try
        {
            file = UserRulesFile.Load(rulesPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
        {
            errors.Add("rules.user.yaml не прочитался: " + ex.Message);
        }

        for (int i = applied.Count - 1; i >= 0; i--)
        {
            var item = applied[i];

            try
            {
                RoutePins.Remove(item.Applied, hostsPath, solutions);
                if (item.Previous is { Special: RouteSpecial.ServicePin or RouteSpecial.RelayPin, Off: false, Enabled: true })
                    RoutePins.Apply(item.Previous, haveIpV6, hostsPath, solutions);
            }
            catch (UnauthorizedAccessException)
            {
                errors.Add($"hosts ({item.SolutionId}): нужны права администратора");
            }
            catch (IOException ex)
            {
                errors.Add($"hosts ({item.SolutionId}): {ex.Message}");
            }

            if (file is null)
                continue;

            if (item.Previous is null)
            {
                file.Remove(item.Applied.Match, item.Applied.Value);
            }
            else
            {
                int idx = -1;
                for (int j = 0; j < file.Entries.Count; j++)
                {
                    if (file.Entries[j].Match == item.Applied.Match && file.Entries[j].Matches(item.Applied.Value))
                    {
                        idx = j;
                        break;
                    }
                }

                if (idx >= 0)
                    file.ReplaceAt(idx, item.Previous);
                else if (item.Previous.Off)
                    file.SetOff(item.Previous.Match, item.Previous.Value);
                else if (item.Previous.Special != RouteSpecial.None)
                    file.SetSpecial(item.Previous.Match, item.Previous.Value, item.Previous.Special, item.Previous.Recipe, item.Previous.Pin, item.Previous.PinHosts);
                else
                    file.Set(item.Previous.Match, item.Previous.Value, item.Previous.Mode, item.Previous.Recipe, server: item.Previous.Server);
            }
        }

        if (file is not null)
        {
            try
            {
                file.Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add("rules.user.yaml не записался: " + ex.Message);
            }
        }

        if (hostsPath is null)
            HostsEditor.FlushDns();

        return errors.Count == 0 ? null : string.Join("; ", errors);
    }

    /// <summary>
    /// Дописывает новые подсети голоса в <c>config/lists/discord-voice-net.txt</c>
    /// и сразу синхронизирует копию <c>engines/zapret/lists/nz-discord-voice-net.txt</c>,
    /// чтобы winws2 увидел их уже при ближайшем перезапуске.
    /// </summary>
    public static void AppendVoiceSubnets(IReadOnlyList<string> subnets, string? listPath = null, string? zapretRoot = null)
    {
        if (subnets.Count == 0)
            return;

        var target = listPath ?? DiscordVoiceLearn.ListPath;
        try
        {
            LearnedNetworks.Append(target, subnets, "из журнала Discord (автонастройка)");
            SyncVoiceListToZapret(target, zapretRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Копирует <c>config/lists/discord-voice-net.txt</c> в <c>engines/zapret/lists/nz-discord-voice-net.txt</c>,
    /// если файл в <c>config/lists/</c> существует и отличается (чтобы дописанные подсети сразу доезжали до winws2).
    /// </summary>
    public static void SyncVoiceListToZapret(string? sourcePath = null, string? zapretRoot = null)
    {
        var source = sourcePath ?? DiscordVoiceLearn.ListPath;
        if (!File.Exists(source))
            return;

        var root = zapretRoot ?? ZapretPaths.Discover()?.Root;
        if (string.IsNullOrWhiteSpace(root))
            return;

        var dest = Path.Combine(root, "lists", "nz-discord-voice-net.txt");

        try
        {
            var content = File.ReadAllText(source);
            if (File.Exists(dest) && string.Equals(File.ReadAllText(dest), content, StringComparison.Ordinal))
                return;

            var dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            AtomicFile.WriteAllText(dest, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Было → стало после применения: стало ли хуже по TCP/TLS-целям Discord.
    /// </summary>
    public static (bool Worse, string Said) Compare(DiscordProbeReport before, DiscordProbeReport after)
    {
        int brokenWorking = 0;
        int fixedBroken = 0;

        foreach (var prev in before.Targets.Where(t => t.Measured))
        {
            var next = after.Targets.FirstOrDefault(t => t.Kind == prev.Kind);
            if (next is not { Measured: true })
                continue;

            if (prev.Healthy && !next.Healthy)
                brokenWorking++;
            else if (!prev.Healthy && next.Healthy)
                fixedBroken++;
        }

        // Перезамер без десинка — голая сеть, откатывать по нему нельзя.
        bool worse = before.Desync && after.Desync
            && (brokenWorking > 0 && fixedBroken == 0 || after.HealthyCount < before.HealthyCount);

        var summary = $"TCP/TLS: было {before.HealthyCount} из {before.MeasuredCount}, стало {after.HealthyCount} из {after.MeasuredCount}";
        if (before.QuicTries > 0 || after.QuicTries > 0)
            summary += $"; QUIC: было {before.QuicOk} из {before.QuicTries}, стало {after.QuicOk} из {after.QuicTries}";
        if (after.Udp is not null)
            summary += $"; UDP: {(after.Udp.Responded ? $"ок ({after.Udp.ElapsedMs} мс)" : after.Udp.RouteReachable ? "порт закрыт" : "молчит")}";
        if (brokenWorking > 0)
            summary += $"; сломалось ранее работавших частей: {brokenWorking}";

        return (worse, summary);
    }

    private static async Task<DiscordTrialResults> TryRecipesForFailedGroupsAsync(
        AppSettings settings,
        DiscordProbeReport report,
        DiscordSymptoms symptoms,
        IProgress<string>? progress,
        string who,
        CancellationToken cancellationToken)
    {
        // Собираем только те TCP-группы, в которых есть измеренная упавшая цель и не всё закрыто по IP.
        var groups = new Dictionary<string, List<DiscordTargetResult>>(StringComparer.Ordinal);

        void Consider(string key, params DiscordPartKind[] kinds)
        {
            var failed = kinds
                .Select(k => report.Targets.FirstOrDefault(t => t.Kind == k))
                .OfType<DiscordTargetResult>()
                .Where(t => t.Measured && !t.Healthy && !t.BlockedByIp && IPAddress.TryParse(t.Address, out _))
                .ToList();

            if (failed.Count > 0)
                groups[key] = failed;
        }

        Consider("updates", DiscordPartKind.Updates, DiscordPartKind.UpdateDownload);
        Consider("main", DiscordPartKind.Main, DiscordPartKind.Gateway);
        Consider("images", DiscordPartKind.Cdn, DiscordPartKind.Media, DiscordPartKind.Images);
        if (DiscordTuner.NeedsVoiceControlFix(report, symptoms))
            Consider("voice", DiscordPartKind.VoiceControl443, DiscordPartKind.VoiceControl2083);

        if (groups.Count == 0)
            return new DiscordTrialResults();

        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        if (state is null)
            return SkippedAll(groups, "подбор рецептов не запускался: нет состояния супервизора");

        if (SiteFixer.WhyNoTrial(state, Environment.IsPrivilegedProcess) is { } noTrial)
        {
            if (!Environment.IsPrivilegedProcess && string.Equals(who, "окно", StringComparison.Ordinal))
                noTrial = "не пробовал: пробному winws2 нужны права администратора — перезапустите NetZapret от имени администратора";
            return SkippedAll(groups, noTrial);
        }

        var paths = ZapretPaths.Discover();
        var presetPath = settings.PresetName is { Length: > 0 } presetName ? ZapretPaths.FindPreset(presetName) : null;
        if (paths is null || presetPath is null)
            return SkippedAll(groups, "подбор рецептов не запускался: пресет или движок winws2 не найден");

        ZapretPreset basePreset;
        IReadOnlyDictionary<string, string>? providers = null;
        try
        {
            basePreset = AddressSectionsOff.Strip(new PresetReader().Load(presetPath), AddressSectionsOff.Read(), out _);
            providers = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory));
            basePreset = YoutubeAddon.Apply(basePreset, settings.Youtube, paths.Root, providers);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SkippedAll(groups, "не удалось прочитать пресет для подбора рецептов: " + ex.Message);
        }

        var candidates = CandidateRecipes
            .Select(RecipeCatalog.Find)
            .OfType<CatalogRecipe>()
            .Where(r => providers is null
                ? r.Blobs.All(b => LuaModules.BlobsOf(basePreset).Contains(b))
                : RecipeCatalog.Check(r, basePreset, providers).Runnable)
            .ToList();

        if (candidates.Count == 0)
            return SkippedAll(groups, "в текущем пресете нет совместимых рецептов каталога");

        var solved = new Dictionary<string, DiscordRecipePick>(StringComparer.Ordinal);
        var triedCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var remaining = new HashSet<string>(groups.Keys, StringComparer.Ordinal);
        bool ipFallbackBrokeTls = false;
        var ipFallbackOpenedGroups = new List<string>();
        var ipFallbackOpenedLabels = new List<string>();

        // 1) Если часть упала из-за SYN-подделки IP fallback (№52) ИЛИ на 162.159.128.0/17 не проходит TLS
        // при работающем TCP (отчёт Mathias Duke, MTS, 13.12: syndata в IP fallback портила TLS даже с
        // рабочим ClientHello-рецептом) — сперва проверим пресет (+ текущие рецепты) без IP fallback на Discord.
        bool hasSynBlocked = groups.Values.Any(list => list.Any(t => t.BlockedBySynDesync));
        bool hasCloudflareTlsFail = settings.Discord?.IpFallback != DiscordIpFallbackMode.ExcludeDiscordCloudflare
            && groups.Values.SelectMany(list => list).Any(t => t.TlsBlocked && DiscordNodes.IsDiscordCloudflareIp(t.Address));

        if (hasSynBlocked || hasCloudflareTlsFail)
        {
            progress?.Report("Проверяю пресет без подделки SYN для 162.159.128.0/17…");
            var noSynTune = (settings.Discord ?? new DiscordTune()) with { IpFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare };
            var noSynPreset = DiscordAddon.Apply(basePreset, noSynTune, paths.Root, providers);
            var (presetTrial, _) = await RecipeTrial.StartAsync(paths, noSynPreset, null, cancellationToken).ConfigureAwait(false);
            if (presetTrial is not null)
            {
                await using (presetTrial)
                {
                    var opened = await ProbeRemainingGroupsAsync(groups, remaining, cancellationToken).ConfigureAwait(false);
                    foreach (var key in opened)
                    {
                        remaining.Remove(key);
                        if (!groups[key].All(t => t.BlockedBySynDesync))
                        {
                            ipFallbackBrokeTls = true;
                            ipFallbackOpenedGroups.Add(key);
                            ipFallbackOpenedLabels.AddRange(groups[key].Select(t => t.Label));
                        }
                    }
                }
            }
        }

        string? CurrentRecipeFor(string key) => key switch
        {
            "updates" => settings.Discord?.UpdatesRecipeId,
            "main" => settings.Discord?.MainRecipeId,
            "images" => settings.Discord?.ImagesRecipeId,
            "voice" => settings.Discord?.VoiceControlRecipeId,
            _ => null,
        };

        int step = 0;
        foreach (var recipe in candidates)
        {
            if (remaining.Count == 0)
                break;

            cancellationToken.ThrowIfCancellationRequested();
            step++;

            progress?.Report($"Подбираю TCP-рецепт ({step} из {candidates.Count}): «{recipe.Title}»…");

            var hosts = remaining
                .SelectMany(k => groups[k])
                .SelectMany(t => new[] { t.DnsHost, t.Sni })
                .Append("discord.com")
                .Append("discordapp.com")
                .Append("discordapp.net")
                .Append("discord.gg")
                .Append("discord.media")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RecipeTrial.ListPath)!);
                await File.WriteAllTextAsync(RecipeTrial.ListPath, string.Join(Environment.NewLine, hosts) + Environment.NewLine, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                return SkippedAll(groups, "не удалось записать временный список пробы: " + ex.Message);
            }

            var profile = new OwnDesyncProfile
            {
                Name = "проба Discord: " + recipe.Id,
                Steps = recipe.Steps,
                HostListPath = RecipeTrial.ListPath,
                Ports = DiscordAddon.DiscordTcpPorts,
            };

            var (trial, failure) = await RecipeTrial.StartAsync(paths, basePreset, profile, cancellationToken).ConfigureAwait(false);
            if (trial is null)
            {
                // Пробный winws2 не поднялся — дальше бессмысленно.
                foreach (var key in remaining)
                    solved[key] = new DiscordRecipePick(null, null, failure ?? "пробный winws2 не поднялся", triedCount.GetValueOrDefault(key), failure);
                break;
            }

            await using (trial)
            {
                foreach (var key in remaining)
                    triedCount[key] = triedCount.GetValueOrDefault(key) + 1;

                var opened = await ProbeRemainingGroupsAsync(groups, remaining, cancellationToken).ConfigureAwait(false);
                foreach (var key in opened)
                {
                    var sample = string.Join(", ", groups[key].Select(t => $"{t.Sni}:{t.Port}"));
                    solved[key] = new DiscordRecipePick(recipe.Id, recipe.Title, $"открыл {sample}", triedCount[key]);
                    remaining.Remove(key);

                    // Если пробный winws2 (без IP fallback) открыл цель тем же рецептом, который уже стоял
                    // в основном winws2 и падал на 162.159.128.0/17 — мешает именно syndata в IP fallback.
                    if (settings.Discord?.IpFallback != DiscordIpFallbackMode.ExcludeDiscordCloudflare
                        && string.Equals(CurrentRecipeFor(key), recipe.Id, StringComparison.OrdinalIgnoreCase)
                        && groups[key].Any(t => t.TlsBlocked && DiscordNodes.IsDiscordCloudflareIp(t.Address)))
                    {
                        ipFallbackBrokeTls = true;
                        ipFallbackOpenedLabels.AddRange(groups[key].Select(t => t.Label));
                    }
                }
            }
        }

        foreach (var key in remaining)
        {
            if (!solved.ContainsKey(key))
                solved[key] = new DiscordRecipePick(null, null, "ни один из проверенных рецептов не открыл", triedCount.GetValueOrDefault(key));
        }

        bool updatesIncludeDownload = groups.TryGetValue("updates", out var updFailed)
            && updFailed.Any(t => t.Kind == DiscordPartKind.UpdateDownload);
        bool imagesIncludeCdn = groups.TryGetValue("images", out var imgFailed)
            && imgFailed.Any(t => t.Kind == DiscordPartKind.Cdn);

        return new DiscordTrialResults
        {
            Updates = solved.GetValueOrDefault("updates"),
            UpdatesIncludeDownload = updatesIncludeDownload,
            Main = solved.GetValueOrDefault("main"),
            Images = solved.GetValueOrDefault("images"),
            ImagesIncludeCdn = imagesIncludeCdn,
            VoiceControl = solved.GetValueOrDefault("voice"),
            IpFallbackBrokeTls = ipFallbackBrokeTls,
            IpFallbackOpenedGroups = ipFallbackOpenedGroups,
            IpFallbackOpenedLabels = ipFallbackOpenedLabels.Distinct(StringComparer.Ordinal).ToList(),
        };
    }

    private static async Task<List<string>> ProbeRemainingGroupsAsync(
        Dictionary<string, List<DiscordTargetResult>> groups,
        HashSet<string> remaining,
        CancellationToken cancellationToken)
    {
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());
        using var ports = ProbePorts.Use();

        var targets = remaining
            .SelectMany(k => groups[k].Select(t => (Key: k, Target: t)))
            .ToList();

        var results = await Task.WhenAll(targets.Select(async item =>
        {
            var ip = IPAddress.Parse(item.Target.Address!);
            var res = await DiscordNodes.ProbeTcpTlsAsync(ip, item.Target.Port, item.Target.Sni, TrialTimeout, cancellationToken).ConfigureAwait(false);
            if (!res.TlsOk)
                return (item.Key, item.Target.Kind, Ok: false);

            // Если исходная цель замирала после TLS или имеет проверку HTTPS-потока (манифест/файл обновлений/сайт),
            // принимаем только тот рецепт, с которым реально проходит тело ответа без заморозки (NZ-2DCFFF, 13.12).
            if (item.Target.HttpStalled || !string.IsNullOrEmpty(item.Target.HttpProbePath))
            {
                var path = item.Target.HttpProbePath ?? "/";
                var http = await DiscordNodes.ProbeHttpsAsync(
                    ip,
                    item.Target.Port,
                    item.Target.Sni,
                    path,
                    TrialTimeout,
                    cancellationToken,
                    rangeHeader: item.Target.HttpProbeRange).ConfigureAwait(false);
                return (item.Key, item.Target.Kind, Ok: http.Ok);
            }

            return (item.Key, item.Target.Kind, Ok: true);
        })).ConfigureAwait(false);

        var opened = new List<string>();
        foreach (var key in remaining)
        {
            var groupRes = results.Where(r => r.Key == key).ToList();
            if (groupRes.Count > 0 && groupRes.All(r => r.Ok))
                opened.Add(key);
        }

        return opened;
    }

    internal sealed record ServicePinCandidate(
        string SolutionId,
        string RuleList,
        IReadOnlyList<DiscordTargetResult> FailedTargets,
        int ProbePort);

    /// <summary>
    /// Выбирает готовые «пины сервиса» из <c>pin-solutions.yaml</c>, которые имеет смысл проверить
    /// для упавших и не решённых рецептом частей Discord (с защитой от перехвата VPN-маршрутов).
    /// </summary>
    internal static IReadOnlyList<ServicePinCandidate> SelectServicePinCandidates(
        DiscordProbeReport report,
        DiscordSymptoms symptoms,
        DiscordTrialResults trials,
        IReadOnlyList<UserRuleEntry> userRules)
    {
        DiscordTargetResult? Find(DiscordPartKind kind) => report.Targets.FirstOrDefault(t => t.Kind == kind);

        static bool IsGroupUnsolved(IReadOnlyList<DiscordTargetResult> targets, DiscordRecipePick? pick)
        {
            var failed = targets.Where(t => t.Measured && !t.Healthy).ToList();
            if (failed.Count == 0)
                return false;

            if (!failed.All(t => t.BlockedByIp) && pick is { Found: true })
                return false;

            if (failed.All(t => t.BlockedBySynDesync) && pick is not { TriedCount: > 0 })
                return false;

            return true;
        }

        bool HasProxyRule(params string[] lists) =>
            userRules.Any(r => r.Enabled && !r.Off && r.Mode == RoutingMode.Proxy
                && r.Match == MatchKind.HostList
                && lists.Any(l => r.Matches(l)));

        var updates = Find(DiscordPartKind.Updates);
        var main = Find(DiscordPartKind.Main);
        var gateway = Find(DiscordPartKind.Gateway);
        var cdn = Find(DiscordPartKind.Cdn);
        var media = Find(DiscordPartKind.Media);
        var images = Find(DiscordPartKind.Images);
        var vc443 = Find(DiscordPartKind.VoiceControl443);
        var vc2083 = Find(DiscordPartKind.VoiceControl2083);

        var candidates = new List<ServicePinCandidate>();

        // 1. «Discord — картинки и вложения» (cdn.discordapp.com, media.discordapp.net, images-ext-1/2.discordapp.net).
        // Покрывает и cdn.discordapp.com (13.12, отчёт Mathias Duke), чтобы падение одного CDN не тащило
        // широкий пин «Discord» на discord.com / gateway.discord.gg.
        var imagesGroup = new[] { cdn, media, images }.OfType<DiscordTargetResult>().ToList();
        bool imagesPinAdded = false;
        if (!imagesGroup.Any(t => t.Tunnelled)
            && !HasProxyRule("config/lists/discord-images.txt", "config/lists/discord.txt")
            && IsGroupUnsolved(imagesGroup, trials.Images))
        {
            var failedImg = imagesGroup.Where(t => t.Measured && !t.Healthy).ToList();
            if (failedImg.Count > 0)
            {
                candidates.Add(new ServicePinCandidate("discord-images", "config/lists/discord-images.txt", failedImg, 443));
                imagesPinAdded = true;
            }
        }

        // 2. «Discord» (discord.com, gateway.discord.gg, updates.discord.com, cdn.discordapp.com).
        // Никогда не предлагаем, если хоть одна из этих частей идёт через VPN (иначе hosts перехватит discord.com мимо «Квестов и API»).
        var discordScope = new[] { updates, main, gateway, cdn }.OfType<DiscordTargetResult>().ToList();
        if (!discordScope.Any(t => t.Tunnelled)
            && !HasProxyRule("config/lists/discord.txt", "config/lists/discord-api.txt", "config/lists/discord-updates.txt"))
        {
            var failedDiscord = new List<DiscordTargetResult>();

            var updatesGroup = updates is null ? new List<DiscordTargetResult>() : [updates];
            if (IsGroupUnsolved(updatesGroup, trials.Updates))
                failedDiscord.AddRange(updatesGroup.Where(t => t.Measured && !t.Healthy));

            var mainGroup = new[] { main, gateway }.OfType<DiscordTargetResult>().ToList();
            if (IsGroupUnsolved(mainGroup, trials.Main))
                failedDiscord.AddRange(mainGroup.Where(t => t.Measured && !t.Healthy));

            if (!imagesPinAdded && cdn is { Measured: true, Healthy: false } && IsGroupUnsolved(imagesGroup, trials.Images))
                failedDiscord.Add(cdn);

            if (failedDiscord.Count > 0)
                candidates.Add(new ServicePinCandidate("discord", "config/lists/discord.txt", failedDiscord, 443));
        }

        // 3. «Голос Discord — решение Flowseal» (finland*.discord.media → 104.25.158.178).
        var voiceGroup = new[] { vc443, vc2083 }.OfType<DiscordTargetResult>().ToList();
        if (DiscordTuner.NeedsVoiceControlFix(report, symptoms)
            && !voiceGroup.Any(t => t.Tunnelled)
            && !HasProxyRule("config/lists/discord-media.txt")
            && IsGroupUnsolved(voiceGroup, trials.VoiceControl))
        {
            var failedVoice = voiceGroup.Where(t => t.Measured && !t.Healthy).ToList();
            if (failedVoice.Count > 0)
                candidates.Add(new ServicePinCandidate("discord-voice", "config/lists/discord-media.txt", failedVoice, 443));
        }

        return candidates;
    }

    /// <summary>
    /// Проверяет готовые «пины сервиса» из <c>pin-solutions.yaml</c> через живой основной десинк
    /// (так же, как они пойдут после записи с пометкой <c># nz:desync</c>).
    /// </summary>
    private static async Task<DiscordTrialResults> TryServicePinsForUnsolvedGroupsAsync(
        DiscordProbeReport report,
        DiscordSymptoms symptoms,
        DiscordTrialResults trials,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<UserRuleEntry> userRules = [];
        try
        {
            if (File.Exists(UserRulesFile.DefaultPath))
                userRules = RulesShare.Read(UserRulesFile.DefaultPath);
        }
        catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException)
        {
        }

        var candidates = SelectServicePinCandidates(report, symptoms, trials, userRules);
        if (candidates.Count == 0)
            return trials;

        var solutions = PinSolutions.Load();
        if (solutions.Count == 0)
            return trials;

        var picks = new List<DiscordServicePinPick>();

        // Через физический адаптер (мимо TUN), но БЕЗ ProbePorts.Use(): проба должна идти через
        // основной живой winws2 — ровно так пин сервиса с пометкой # nz:desync пойдёт после записи.
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var solution = RoutePins.Solution(candidate.SolutionId, solutions);
            if (solution is null || !solution.Desync)
                continue;

            if (IsServicePinAlreadyActive(solution, candidate.RuleList, userRules, solutions))
                continue;

            var entries = PinSolutions.Entries(solution, haveIpV6: false);
            if (entries.Count == 0)
                continue;

            var matchedHosts = candidate.FailedTargets
                .Select(t => entries.ContainsKey(t.Sni) ? t.Sni : entries.ContainsKey(t.DnsHost) ? t.DnsHost : null)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            string? note = null;
            IReadOnlyList<string> probeHosts;
            if (matchedHosts.Count > 0)
            {
                probeHosts = matchedHosts;
            }
            else
            {
                probeHosts = [entries.Keys.First()];
                if (string.Equals(solution.Id, "discord-voice", StringComparison.OrdinalIgnoreCase))
                    note = "прибивает финские узлы finland*.discord.media — при необходимости выберите регион голосового канала Finland";
            }

            var failedAddresses = matchedHosts.Count > 0
                ? candidate.FailedTargets
                    .SelectMany(t => t.PartialIpBlock
                        ? t.PoolBlockedByIp
                        : (t.Address is not null ? t.PoolBlockedByIp.Prepend(t.Address) : t.PoolBlockedByIp))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var addresses = entries[probeHosts[0]]
                .Where(a => !failedAddresses.Contains(a))
                .Take(4)
                .ToList();

            foreach (var addrStr in addresses)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IPAddress.TryParse(addrStr, out var ip))
                    continue;

                progress?.Report($"Проверяю пин сервиса «{solution.Name}» ({addrStr})…");

                var probeResults = await Task.WhenAll(probeHosts.Select(async host =>
                {
                    var tls = await DiscordNodes.ProbeTcpTlsAsync(ip, candidate.ProbePort, host, TrialTimeout, cancellationToken).ConfigureAwait(false);
                    if (!tls.TlsOk)
                        return false;

                    var stalledTarget = candidate.FailedTargets.FirstOrDefault(t =>
                        t.HttpStalled && (string.Equals(t.Sni, host, StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(t.DnsHost, host, StringComparison.OrdinalIgnoreCase)));
                    if (stalledTarget is not null)
                    {
                        var http = await DiscordNodes.ProbeHttpsAsync(
                            ip,
                            candidate.ProbePort,
                            host,
                            stalledTarget.HttpProbePath ?? "/",
                            TrialTimeout,
                            cancellationToken,
                            rangeHeader: stalledTarget.HttpProbeRange).ConfigureAwait(false);
                        return http.Ok;
                    }

                    return true;
                })).ConfigureAwait(false);

                if (!probeResults.All(ok => ok))
                    continue;

                var hostLabel = string.Join(", ", probeHosts);
                string? skippedReason = Environment.IsPrivilegedProcess
                    ? null
                    : $"пин «{solution.Name}» ({addrStr}) открыл {hostLabel} под десинком, но для записи hosts нужны права администратора";

                picks.Add(new DiscordServicePinPick(
                    solution.Id,
                    solution.Name,
                    candidate.RuleList,
                    hostLabel,
                    addrStr,
                    skippedReason,
                    note));
                break;
            }
        }

        return picks.Count == 0 ? trials : trials with { ServicePins = picks };
    }

    private static bool IsServicePinAlreadyActive(
        PinSolution solution,
        string ruleList,
        IReadOnlyList<UserRuleEntry> userRules,
        IReadOnlyList<PinSolution> solutions)
    {
        var existingRule = userRules.FirstOrDefault(e =>
            e.Enabled && !e.Off
            && e.Match == MatchKind.HostList
            && e.Matches(ruleList)
            && e.Special == RouteSpecial.ServicePin
            && string.Equals(e.Pin, solution.Id, StringComparison.OrdinalIgnoreCase));

        if (existingRule is not null && RoutePins.StateOf(existingRule, null, solutions).Whole)
            return true;

        var hostsState = PinSolutions.StateOf(solution);
        return hostsState.Total > 0 && hostsState.Pinned == hostsState.Total;
    }

    private static DiscordTrialResults SkippedAll(Dictionary<string, List<DiscordTargetResult>> groups, string reason)
    {
        DiscordRecipePick? Skip(string key) =>
            groups.ContainsKey(key) ? new DiscordRecipePick(null, null, reason, 0, reason) : null;

        return new DiscordTrialResults
        {
            Updates = Skip("updates"),
            Main = Skip("main"),
            Images = Skip("images"),
            VoiceControl = Skip("voice"),
        };
    }
}

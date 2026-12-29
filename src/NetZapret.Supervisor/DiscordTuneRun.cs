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
            bool alive = SupervisorState.Load(SupervisorState.DefaultPath)?.IsSupervisorAlive() == true;
            return (report, null, TuneCleanup.ExplainNoDesync(settings, alive, "Discord"));
        }

        var context = BuildContext(settings);
        DiscordTrialResults trials;
        if (report.InternetReachable == false || report.CaptivePortalTarget is not null || report.MeasuredCount == 0)
        {
            trials = new DiscordTrialResults();
        }
        else
        {
            trials = await TryRecipesForFailedGroupsAsync(settings, report, symptoms, context, progress, who, cancellationToken).ConfigureAwait(false);
            var removingHosts = context.CanWriteHosts && report.ForeignHosts.Count > 0 ? report.ForeignHosts : null;
            trials = await TryServicePinsForUnsolvedGroupsAsync(report, symptoms, trials, removingHosts, progress, cancellationToken).ConfigureAwait(false);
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

        var voiceMediaEntry = rules.FirstOrDefault(e =>
            e.Enabled && !e.Off
            && e.Match == MatchKind.HostList
            && e.Mode == RoutingMode.Desync
            && e.Matches("config/lists/discord-media.txt")
            && !string.IsNullOrWhiteSpace(e.Recipe));
        string? voiceControlManualRecipe = voiceMediaEntry?.Recipe?.Trim();

        bool voiceServicePinActive = rules.Any(e =>
            e.Enabled && !e.Off
            && e.Match == MatchKind.HostList
            && e.Matches("config/lists/discord-media.txt")
            && e.Special == RouteSpecial.ServicePin
            && string.Equals(e.Pin, "discord-voice", StringComparison.OrdinalIgnoreCase));

        var presetFakeSwaps = string.IsNullOrWhiteSpace(settings.PresetName)
            ? []
            : settings.FakeSwaps
                .Where(s => string.Equals(s.Preset, settings.PresetName, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(s.Blob))
                .ToList();

        // Учитываем ручную подмену в «Подделках секций» (FakeSwaps) для голосовой секции.
        string? swappedVoiceBlob = presetFakeSwaps
            .FirstOrDefault(s =>
                s.Section.Contains("Голосовые звонки", StringComparison.OrdinalIgnoreCase)
                || s.Section.Contains("Discord voice", StringComparison.OrdinalIgnoreCase))
            ?.Blob;

        var baseRulesPath = string.IsNullOrEmpty(root)
            ? settings.RulesPath
            : Path.IsPathRooted(settings.RulesPath) ? settings.RulesPath : Path.Combine(root, settings.RulesPath);

        var (shieldBypassed, unfixableShield, shieldRuleFixes) = ShieldSync.AnalyzeBypassedDomains(
            settings,
            ShieldCheckHosts,
            TuneCleanup.IsOwnedDiscordRule,
            rulesPath,
            hostsPath: null,
            baseRulesPath: baseRulesPath,
            excludePath: string.IsNullOrEmpty(root) ? null : Path.Combine(root, WinwsCommandLine.DefaultExcludeListPath),
            keepPath: string.IsNullOrEmpty(root) ? null : Path.Combine(root, WinwsCommandLine.DefaultKeepListPath));

        var vpnRoutedDomains = ShieldSync.FindVpnDomains(
            settings,
            ShieldCheckHosts,
            rulesPath: rulesPath,
            baseRulesPath: baseRulesPath);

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
            ShieldRuleFixes = shieldRuleFixes,
            UnfixableShieldDomains = unfixableShield,
            GameFilterEnabled = settings.GameFilter,
            VoiceControlManualRecipe = voiceControlManualRecipe,
            VoiceServicePinActive = voiceServicePinActive,
            VpnRoutedDomains = vpnRoutedDomains,
            CanWriteHosts = Environment.IsPrivilegedProcess,
            PresetFakeSwaps = presetFakeSwaps,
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
        string? keepPath = null) =>
        ShieldSync.FindBypassedDomains(settings, ShieldCheckHosts, rulesPath, hostsPath, baseRulesPath, excludePath, keepPath);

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
    /// на «Как в пресете», дописывает новые подсети голоса и снимает/восстанавливает конфликтующие <see cref="FakeSwap"/>).
    /// </summary>
    public static AppSettings Save(
        DiscordTune? tune,
        CaptureWidth? newCapture = null,
        IReadOnlyList<string>? appendVoiceSubnets = null,
        string? path = null,
        string who = "окно",
        IReadOnlyList<string>? appliedServicePins = null,
        IReadOnlyList<TuneFakeSwapFix>? clearFakeSwaps = null,
        IReadOnlyList<FakeSwap>? restoreFakeSwaps = null,
        string? cleanupSummary = null) =>
        SaveWithRemovedSwaps(
            tune,
            newCapture,
            appendVoiceSubnets,
            path,
            who,
            appliedServicePins,
            clearFakeSwaps,
            restoreFakeSwaps,
            cleanupSummary).Settings;

    /// <summary>Вариант <see cref="Save"/>, возвращающий точный список снятых <see cref="FakeSwap"/> для отката.</summary>
    public static (AppSettings Settings, IReadOnlyList<FakeSwap> RemovedFakeSwaps) SaveWithRemovedSwaps(
        DiscordTune? tune,
        CaptureWidth? newCapture = null,
        IReadOnlyList<string>? appendVoiceSubnets = null,
        string? path = null,
        string who = "окно",
        IReadOnlyList<string>? appliedServicePins = null,
        IReadOnlyList<TuneFakeSwapFix>? clearFakeSwaps = null,
        IReadOnlyList<FakeSwap>? restoreFakeSwaps = null,
        string? cleanupSummary = null)
    {
        var file = path ?? AppSettings.DefaultPath;
        var before = AppSettings.Load(file);
        // appliedServicePins содержит только пины, реально записанные на этом шаге (для журнала и
        // признака перезапуска); в сохранённой настройке объединяем их с уже стоявшими пинами
        // (из tune и из прошлой настройки, чтобы повторный прогон не забыл старые пины при «выкл»).
        var savedTune = tune;
        if (tune is not null && appliedServicePins is { Count: > 0 })
        {
            var mergedIds = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in new[] { before.Discord?.AppliedServicePins, tune.AppliedServicePins, appliedServicePins })
            {
                if (source is null)
                    continue;
                foreach (var id in source)
                {
                    if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
                        mergedIds.Add(id);
                }
            }

            savedTune = tune with { AppliedServicePins = mergedIds };
        }

        var fakeSwaps = TuneCleanup.RemoveFakeSwaps(before.FakeSwaps, clearFakeSwaps, out var removedSwaps);
        if (restoreFakeSwaps is { Count: > 0 })
            fakeSwaps = TuneCleanup.RestoreFakeSwaps(fakeSwaps, restoreFakeSwaps);

        var updated = before with
        {
            Discord = savedTune,
            Capture = newCapture ?? before.Capture,
            FakeSwaps = fakeSwaps,
        };
        updated.Save(file);

        if (appendVoiceSubnets is { Count: > 0 })
            AppendVoiceSubnets(appendVoiceSubnets);

        if (path is null)
        {
            var (hasQuic, hasVoiceIp, _, _) = InspectPreset(updated);
            bool captureChanged = newCapture is not null && newCapture != before.Capture;
            bool swapsChanged = removedSwaps.Count > 0 || !ReferenceEquals(fakeSwaps, before.FakeSwaps);
            bool restart = captureChanged
                || swapsChanged
                || !string.IsNullOrWhiteSpace(cleanupSummary)
                || !DiscordAddon.SameLine(before.Discord, tune, hasQuic, hasVoiceIp)
                || appendVoiceSubnets is { Count: > 0 }
                || appliedServicePins is { Count: > 0 };
            DiscordTuneLog.Saved(before.Discord, tune, restart, who, appliedServicePins, cleanupSummary);
        }

        return (updated, removedSwaps);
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

            var prev = file.Entries.FirstOrDefault(e => e.Enabled && e.Match == MatchKind.HostList && e.Matches(pin.RuleList));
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
                if (prev is { Enabled: true, Off: false, Special: RouteSpecial.ServicePin or RouteSpecial.RelayPin }
                    && (prev.Special != RouteSpecial.ServicePin || !string.Equals(prev.Pin, solution.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    RoutePins.Remove(prev, hostsPath, solutions);
                    removedPrevPin = true;
                }

                var result = RoutePins.Apply(entry, haveIpV6, hostsPath, solutions);
                if (result?.Reverted is { } reverted)
                {
                    if (removedPrevPin && prev is { Off: false, Enabled: true })
                    {
                        try { RoutePins.Apply(prev, haveIpV6, hostsPath, solutions); }
                        catch (Exception restoreEx) when (restoreEx is IOException or UnauthorizedAccessException) { }
                    }
                    UndoHostsOnly();
                    return new([], "hosts откатили сразу после записи — " + reverted);
                }
            }
            catch (UnauthorizedAccessException)
            {
                if (removedPrevPin && prev is { Off: false, Enabled: true })
                {
                    try { RoutePins.Apply(prev, haveIpV6, hostsPath, solutions); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                UndoHostsOnly();
                return new([], "hosts не записался: нужны права администратора");
            }
            catch (IOException ex)
            {
                if (removedPrevPin && prev is { Off: false, Enabled: true })
                {
                    try { RoutePins.Apply(prev, haveIpV6, hostsPath, solutions); }
                    catch (Exception restoreEx) when (restoreEx is IOException or UnauthorizedAccessException) { }
                }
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
                file.Remove(item.Applied.Match, item.Applied.Value);
            else
                TuneCleanup.RestoreUserRuleEntry(file, item.Previous);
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
    /// Снимает ранее записанные автонастройкой Discord пины сервиса (по списку идентификаторов
    /// <see cref="DiscordTune.AppliedServicePins"/>), если в <c>rules.user.yaml</c> всё ещё стоят эти <c>ServicePin</c>.
    /// </summary>
    public static string? RollbackStoredServicePins(
        IReadOnlyList<string>? solutionIds,
        string? rulesPath = null,
        string? hostsPath = null,
        string? solutionsPath = null)
    {
        if (solutionIds is not { Count: > 0 })
            return null;

        var wanted = new HashSet<string>(
            solutionIds.Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
            return null;

        try
        {
            var solutions = PinSolutions.Load(solutionsPath);
            var file = UserRulesFile.Load(rulesPath);
            var matched = file.Entries
                .Where(e => e.Match == MatchKind.HostList
                    && e.Special == RouteSpecial.ServicePin
                    && !string.IsNullOrWhiteSpace(e.Pin)
                    && wanted.Contains(e.Pin!))
                .ToList();

            if (matched.Count == 0)
                return null;

            foreach (var entry in matched)
            {
                RoutePins.Remove(entry, hostsPath, solutions);
                file.Remove(entry.Match, entry.Value);
            }

            file.Save();

            if (hostsPath is null)
                HostsEditor.FlushDns();

            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "для снятия пинов из hosts нужны права администратора";
        }
        catch (Exception ex) when (ex is IOException or RuleConfigurationException)
        {
            return ex.Message;
        }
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
        int serverErrorsInAfter = 0;

        foreach (var prev in before.Targets.Where(t => t.Measured))
        {
            var next = after.Targets.FirstOrDefault(t => t.Kind == prev.Kind);
            if (next is not { Measured: true })
                continue;

            // Временная ошибка 5xx на стороне самого Discord/Cloudflare — не регрессия настройки.
            if (prev.Healthy && !next.Healthy)
            {
                if (next.ServerError)
                    serverErrorsInAfter++;
                else
                    brokenWorking++;
            }
            else if (!prev.Healthy && !prev.ServerError && next.Healthy)
            {
                fixedBroken++;
            }
        }

        bool udpBroken = before.Udp is { Responded: true }
            && after.Udp is { Responded: false, RouteReachable: false };

        // Перезамер без десинка — голая сеть, откатывать по нему нельзя.
        // Если TCP-части не стали лучше, а работавшая до правки проба UDP перестала отвечать —
        // считаем правку регрессией и откатываем (отчёт NZ-8EA4C6, 24.12).
        int effectiveAfterHealthy = after.HealthyCount + serverErrorsInAfter;
        bool worse = before.Desync && after.Desync
            && (brokenWorking > 0 && fixedBroken == 0
                || effectiveAfterHealthy < before.HealthyCount
                || (udpBroken && effectiveAfterHealthy <= before.HealthyCount));

        var summary = $"TCP/TLS: было {before.HealthyCount} из {before.MeasuredCount}, стало {after.HealthyCount} из {after.MeasuredCount}";
        if (before.QuicTries > 0 || after.QuicTries > 0)
            summary += $"; QUIC: было {before.QuicOk} из {before.QuicTries}, стало {after.QuicOk} из {after.QuicTries}";
        if (udpBroken)
            summary += $"; UDP: было ок ({before.Udp!.ElapsedMs} мс), стало молчит";
        else if (after.Udp is not null)
            summary += $"; UDP: {(after.Udp.Responded ? $"ок ({after.Udp.ElapsedMs} мс)" : after.Udp.RouteReachable ? "порт закрыт" : "молчит")}";
        if (brokenWorking > 0)
            summary += $"; сломалось ранее работавших частей: {brokenWorking}";

        return (worse, summary);
    }

    /// <summary>Порог TLS на 162.159.128.0/17, начиная с которого проверяем ускорение без IP fallback, мс.</summary>
    internal const int SlowCloudflareTlsMs = 450;

    /// <summary>Более мягкий порог TLS на 162.159.128.0/17 при жалобе на долгий запуск/обновления, мс.</summary>
    internal const int StartupSlowCloudflareTlsMs = 300;

    /// <summary>Результат парного A/B-замера одной цели Cloudflare 162.159.x без IP fallback.</summary>
    internal sealed record CloudflareSlowdownSample(
        string Label,
        int BeforeTries,
        int BeforeTlsOk,
        int? BeforeBestTlsMs,
        int AfterTries,
        int AfterTlsOk,
        int? AfterBestTlsMs,
        bool AfterHttpOk);

    /// <summary>
    /// Выбирает рабочие, но медленные или нестабильные (1/2) цели Discord на Cloudflare <c>162.159.128.0/17</c>
    /// для быстрой A/B-проверки без <c>discord.com (IP fallback)</c> (отчёты NZ-B6C02A, NZ-C10CEF).
    /// </summary>
    internal static IReadOnlyList<DiscordTargetResult> SelectSlowOrFlakyCloudflareTargets(
        DiscordProbeReport report,
        DiscordSymptoms symptoms)
    {
        int thresholdMs = symptoms.HasFlag(DiscordSymptoms.StartupOrUpdates) || report.Log.UpdateFailures > 0
            ? StartupSlowCloudflareTlsMs
            : SlowCloudflareTlsMs;

        static int Priority(DiscordPartKind kind) => kind switch
        {
            DiscordPartKind.Updates => 0,
            DiscordPartKind.Main => 1,
            DiscordPartKind.Gateway => 2,
            DiscordPartKind.Cdn => 3,
            DiscordPartKind.Media => 4,
            DiscordPartKind.Images => 5,
            DiscordPartKind.VoiceControl443 => 6,
            DiscordPartKind.VoiceControl2083 => 7,
            _ => 8,
        };

        return report.Targets
            .Where(t => t.Measured
                && t.Healthy
                && DiscordNodes.IsDiscordCloudflareIp(t.Address)
                && IPAddress.TryParse(t.Address, out _)
                && (t.TlsOk < t.Tries || (t.BestTlsMs is { } ms && ms >= thresholdMs)))
            .OrderByDescending(t => t.TlsOk < t.Tries)
            .ThenBy(t => Priority(t.Kind))
            .ThenByDescending(t => t.BestTlsMs ?? 0)
            .Take(3)
            .ToList();
    }

    /// <summary>
    /// Проверяет по A/B-замерам, что снятие <c>discord.com (IP fallback)</c> на <c>162.159.128.0/17</c>
    /// действительно убрало частичные обрывы или заметно ускорило TLS (≥150 мс и ≥35%) без регрессий.
    /// </summary>
    internal static (bool Slowed, bool HadFlaky, int? BeforeAvgMs, int? AfterAvgMs, IReadOnlyList<string> Labels) EvaluateIpFallbackSlowdown(
        IReadOnlyList<CloudflareSlowdownSample> samples)
    {
        if (samples.Count == 0)
            return (false, false, null, null, []);

        // Любой сбой без IP fallback отменяет вывод: значит IP fallback здесь помогает или не мешает.
        if (samples.Any(s => s.AfterTries == 0 || s.AfterTlsOk < s.AfterTries || !s.AfterHttpOk))
            return (false, false, null, null, []);

        bool hadFlaky = samples.Any(s => s.BeforeTlsOk < s.BeforeTries);
        var timed = samples
            .Where(s => s.BeforeBestTlsMs is > 0 && s.AfterBestTlsMs is > 0)
            .ToList();

        int? beforeAvg = timed.Count > 0 ? (int)Math.Round(timed.Average(s => s.BeforeBestTlsMs!.Value)) : null;
        int? afterAvg = timed.Count > 0 ? (int)Math.Round(timed.Average(s => s.AfterBestTlsMs!.Value)) : null;

        bool spedUp = beforeAvg is { } b && afterAvg is { } a
            && (b - a) >= 150
            && a <= b * 0.65;

        if (!hadFlaky && !spedUp)
            return (false, false, beforeAvg, afterAvg, []);

        var labels = samples.Select(s => s.Label).Distinct(StringComparer.Ordinal).ToList();
        return (true, hadFlaky, beforeAvg, afterAvg, labels);
    }

    /// <summary>
    /// Собирает упавшие TCP-группы Discord для подбора рецептов в пробном <see cref="RecipeTrial"/>:
    /// цели, чьи <c>DnsHost</c> или <c>Sni</c> покрыты съёмной чужой строкой <c>hosts</c>,
    /// исключаются, чтобы не гонять холостой перебор рецептов по чужому IP.
    /// </summary>
    internal static Dictionary<string, List<DiscordTargetResult>> SelectFailedGroupsForRecipeTrial(
        DiscordProbeReport report,
        DiscordSymptoms symptoms,
        bool canWriteHosts)
    {
        var foreignSet = canWriteHosts && report.ForeignHosts.Count > 0
            ? report.ForeignHosts.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var groups = new Dictionary<string, List<DiscordTargetResult>>(StringComparer.Ordinal);

        void Consider(string key, params DiscordPartKind[] kinds)
        {
            var failed = kinds
                .Select(k => report.Targets.FirstOrDefault(t => t.Kind == k))
                .OfType<DiscordTargetResult>()
                .Where(t => t.Measured
                    && !t.Healthy
                    && !t.BlockedByIp
                    && !t.ServerError
                    && IPAddress.TryParse(t.Address, out _)
                    && (foreignSet is null
                        || (!foreignSet.Contains(t.DnsHost) && !foreignSet.Contains(t.Sni))))
                .ToList();

            if (failed.Count > 0)
                groups[key] = failed;
        }

        Consider("updates", DiscordPartKind.Updates, DiscordPartKind.UpdateDownload);
        Consider("main", DiscordPartKind.Main, DiscordPartKind.Gateway);
        Consider("images", DiscordPartKind.Cdn, DiscordPartKind.Media, DiscordPartKind.Images);
        if (DiscordTuner.NeedsVoiceControlFix(report, symptoms))
            Consider("voice", DiscordPartKind.VoiceControl443, DiscordPartKind.VoiceControl2083);

        return groups;
    }

    private static async Task<DiscordTrialResults> TryRecipesForFailedGroupsAsync(
        AppSettings settings,
        DiscordProbeReport report,
        DiscordSymptoms symptoms,
        DiscordTunerContext context,
        IProgress<string>? progress,
        string who,
        CancellationToken cancellationToken)
    {
        var groups = SelectFailedGroupsForRecipeTrial(report, symptoms, Environment.IsPrivilegedProcess);

        var removableForeign = Environment.IsPrivilegedProcess && report.ForeignHosts.Count > 0
            ? report.ForeignHosts.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var slowOrFlakyCf = settings.Discord?.IpFallback != DiscordIpFallbackMode.ExcludeDiscordCloudflare
            && !context.IpFallbackUserOff
                ? SelectSlowOrFlakyCloudflareTargets(report, symptoms)
                    .Where(t => removableForeign is null
                        || (!removableForeign.Contains(t.DnsHost) && !removableForeign.Contains(t.Sni)))
                    .ToList()
                : [];

        if (groups.Count == 0 && slowOrFlakyCf.Count == 0)
            return new DiscordTrialResults();

        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        if (state is null)
            return groups.Count == 0 ? new DiscordTrialResults() : SkippedAll(groups, "подбор рецептов не запускался: нет состояния супервизора");

        if (SiteFixer.WhyNoTrial(state, Environment.IsPrivilegedProcess) is { } noTrial)
        {
            if (groups.Count == 0)
                return new DiscordTrialResults();

            if (!Environment.IsPrivilegedProcess && string.Equals(who, "окно", StringComparison.Ordinal))
                noTrial = "не пробовал: пробному winws2 нужны права администратора — перезапустите NetZapret от имени администратора";
            return SkippedAll(groups, noTrial);
        }

        var paths = ZapretPaths.Discover();
        var presetPath = settings.PresetName is { Length: > 0 } presetName ? ZapretPaths.FindPreset(presetName) : null;
        if (paths is null || presetPath is null)
            return groups.Count == 0 ? new DiscordTrialResults() : SkippedAll(groups, "подбор рецептов не запускался: пресет или движок winws2 не найден");

        ZapretPreset rawPreset;
        ZapretPreset basePreset;
        IReadOnlyDictionary<string, string>? providers = null;
        try
        {
            rawPreset = new PresetReader().Load(presetPath);
            basePreset = AddressSectionsOff.Strip(rawPreset, AddressSectionsOff.Read(), out _);
            providers = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory));
            basePreset = YoutubeAddon.Apply(basePreset, settings.Youtube, paths.Root, providers);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return groups.Count == 0 ? new DiscordTrialResults() : SkippedAll(groups, "не удалось прочитать пресет для подбора рецептов: " + ex.Message);
        }

        var candidates = CandidateRecipes
            .Select(RecipeCatalog.Find)
            .OfType<CatalogRecipe>()
            .Where(r => providers is null
                ? r.Blobs.All(b => LuaModules.BlobsOf(basePreset).Contains(b))
                : RecipeCatalog.Check(r, basePreset, providers).Runnable)
            .ToList();

        var solved = new Dictionary<string, DiscordRecipePick>(StringComparer.Ordinal);
        var triedCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var remaining = new HashSet<string>(groups.Keys, StringComparer.Ordinal);
        bool ipFallbackBrokeTls = false;
        bool ipFallbackSlowedTls = false;
        int? ipFallbackBeforeMs = null;
        int? ipFallbackAfterMs = null;
        bool ipFallbackHadFlaky = false;
        bool ipFallbackRestoredVoice = false;
        var ipFallbackOpenedGroups = new List<string>();
        var ipFallbackOpenedLabels = new List<string>();
        string? trialStartFailure = null;

        await RecipeTrial.TrialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
        // 0) Если упал управляющий канал голоса, а «Запасной путь по адресам» (ipset-discord.txt) был выключен
        //    пользователем или снят прошлой автонастройкой — проверим, откроет ли возврат IP fallback голос
        //    без поломки остальных частей Discord. Выполняется даже если candidates.Count == 0:
        //    эта проба проверяет сам пресет, а не рецепты каталога.
        bool hasSynBlocked = groups.Values.Any(list => list.Any(t => t.BlockedBySynDesync));
        if (remaining.Contains("voice")
            && !hasSynBlocked
            && (context.IpFallbackUserOff || settings.Discord?.IpFallback == DiscordIpFallbackMode.ExcludeDiscordCloudflare))
        {
            progress?.Report("Проверяю управляющий канал голоса с включённым IP fallback…");
            var withSynBase = context.IpFallbackUserOff
                ? YoutubeAddon.Apply(
                    AddressSectionsOff.Strip(
                        rawPreset,
                        AddressSectionsOff.Read().Where(l => !l.Equals("ipset-discord.txt", StringComparison.OrdinalIgnoreCase)).ToList(),
                        out _),
                    settings.Youtube,
                    paths.Root,
                    providers)
                : basePreset;
            var withSynTune = (settings.Discord ?? new DiscordTune()) with { IpFallback = DiscordIpFallbackMode.Keep };
            var withSynPreset = DiscordAddon.Apply(withSynBase, withSynTune, paths.Root, providers);

            var (withSynTrial, withSynFail) = await RecipeTrial.StartAsync(paths, withSynPreset, null, cancellationToken).ConfigureAwait(false);
            if (withSynTrial is null)
            {
                trialStartFailure = withSynFail;
            }
            else
            {
                await using (withSynTrial)
                {
                    var probeMap = new Dictionary<string, List<DiscordTargetResult>>(StringComparer.Ordinal)
                    {
                        ["voice"] = groups["voice"],
                    };
                    var probeKeys = new HashSet<string>(StringComparer.Ordinal) { "voice" };

                    var guardTarget = report.Targets.FirstOrDefault(t =>
                        t.Kind is DiscordPartKind.Updates or DiscordPartKind.Main or DiscordPartKind.Gateway
                        && t.Measured && t.Healthy
                        && DiscordNodes.IsDiscordCloudflareIp(t.Address)
                        && IPAddress.TryParse(t.Address, out _));
                    if (guardTarget is not null)
                    {
                        probeMap["guard"] = [guardTarget];
                        probeKeys.Add("guard");
                    }

                    var opened = await ProbeRemainingGroupsAsync(probeMap, probeKeys, cancellationToken).ConfigureAwait(false);
                    bool guardOk = guardTarget is null || opened.Contains("guard");
                    if (opened.Contains("voice") && guardOk)
                    {
                        ipFallbackRestoredVoice = true;
                        remaining.Remove("voice");
                    }
                }
            }
        }

        // 1) Если часть упала из-за SYN-подделки IP fallback (№52), на 162.159.128.0/17 не проходит TLS
        //    (отчёт Mathias Duke, MTS, 13.12), ИЛИ цели 162.159.128.0/17 заметно тормозят / теряют попытки
        //    (отчёты NZ-B6C02A, NZ-C10CEF, 21.12) — проверим пресет без IP fallback на 162.159.128.0/17.
        bool hasCloudflareTlsFail = settings.Discord?.IpFallback != DiscordIpFallbackMode.ExcludeDiscordCloudflare
            && !context.IpFallbackUserOff
            && groups.Values.SelectMany(list => list).Any(t => t.TlsBlocked && DiscordNodes.IsDiscordCloudflareIp(t.Address));

        if (trialStartFailure is null && !ipFallbackRestoredVoice && (hasSynBlocked || hasCloudflareTlsFail || slowOrFlakyCf.Count > 0))
        {
            progress?.Report("Проверяю пресет без подделки SYN для 162.159.128.0/17…");
            var noSynTune = (settings.Discord ?? new DiscordTune()) with { IpFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare };
            var noSynPreset = DiscordAddon.Apply(basePreset, noSynTune, paths.Root, providers);
            var (presetTrial, presetFail) = await RecipeTrial.StartAsync(paths, noSynPreset, null, cancellationToken).ConfigureAwait(false);
            if (presetTrial is null)
            {
                trialStartFailure = presetFail;
            }
            else
            {
                await using (presetTrial)
                {
                    if ((hasSynBlocked || hasCloudflareTlsFail) && remaining.Count > 0)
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

                    if (!ipFallbackBrokeTls && !hasSynBlocked && slowOrFlakyCf.Count > 0)
                    {
                        var samples = await ProbeCloudflareSlowdownAsync(slowOrFlakyCf, cancellationToken).ConfigureAwait(false);
                        var eval = EvaluateIpFallbackSlowdown(samples);
                        if (eval.Slowed)
                        {
                            ipFallbackSlowedTls = true;
                            ipFallbackHadFlaky = eval.HadFlaky;
                            ipFallbackBeforeMs = eval.BeforeAvgMs;
                            ipFallbackAfterMs = eval.AfterAvgMs;
                            ipFallbackOpenedLabels.AddRange(eval.Labels);
                        }
                    }
                }
            }
        }

        if (trialStartFailure is not null)
        {
            foreach (var key in remaining)
                solved[key] = new DiscordRecipePick(null, null, trialStartFailure, 0, trialStartFailure);
            remaining.Clear();
        }
        else if (remaining.Count > 0 && candidates.Count == 0)
        {
            const string noCompat = "в текущем пресете нет совместимых рецептов каталога";
            foreach (var key in remaining)
                solved[key] = new DiscordRecipePick(null, null, noCompat, 0, noCompat);
            remaining.Clear();
        }

        bool hasForeignHosts = report.ForeignHosts.Count > 0;

        // Если все оставшиеся цели упали на заморозке/троттлинге после TLS — поднимаем рецепты для белых списков вперёд.
        var orderedCandidates = remaining.Count > 0 && remaining.All(k => groups[k].All(t => t.HttpStalled))
            ? SiteFixer.PrioritizeForStall(candidates)
            : candidates.ToList();
        bool prioritizedPlain = false;

        int step = 0;
        for (int idx = 0; idx < orderedCandidates.Count; idx++)
        {
            if (remaining.Count == 0)
                break;

            var recipe = orderedCandidates[idx];
            cancellationToken.ThrowIfCancellationRequested();

            // Пропускаем холостой запуск winws2, только если IP fallback уже выключен,
            // шаг 0 не менял состояние, а сторонние помехи (щит, подмены секций, ручной рецепт
            // голоса, чужие hosts) не могли перекрыть работу текущего рецепта в живом замере.
            if (ShouldSkipCurrentRecipe(recipe.Id, remaining, settings.Discord, context, ipFallbackRestoredVoice, hasForeignHosts))
                continue;

            step++;

            progress?.Report($"Подбираю TCP-рецепт ({step} из {orderedCandidates.Count}): «{recipe.Title}»…");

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
                // Сохраняем уже найденные рецепты для других групп, помечая ошибкой только оставшиеся.
                var err = "не удалось записать временный список пробы: " + ex.Message;
                foreach (var key in remaining)
                    solved[key] = new DiscordRecipePick(null, null, err, triedCount.GetValueOrDefault(key), err);
                break;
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

                var (opened, fakeReached, syndataBroke) = await ProbeRemainingGroupsDetailedAsync(
                    groups, remaining, recipe, cancellationToken).ConfigureAwait(false);
                foreach (var key in opened)
                {
                    var sample = string.Join(", ", groups[key].Select(t => $"{t.Sni}:{t.Port}"));
                    solved[key] = new DiscordRecipePick(recipe.Id, recipe.Title, $"открыл {sample}", triedCount[key]);
                    remaining.Remove(key);

                    // Если пробный winws2 (без IP fallback) открыл цель тем же рецептом, который уже стоял
                    // в основном winws2 и падал на 162.159.128.0/17 — мешает именно syndata в IP fallback.
                    if (settings.Discord?.IpFallback != DiscordIpFallbackMode.ExcludeDiscordCloudflare
                        && string.Equals(CurrentRecipeFor(settings.Discord, key), recipe.Id, StringComparison.OrdinalIgnoreCase)
                        && groups[key].Any(t => t.TlsBlocked && DiscordNodes.IsDiscordCloudflareIp(t.Address)))
                    {
                        ipFallbackBrokeTls = true;
                        ipFallbackOpenedLabels.AddRange(groups[key].Select(t => t.Label));
                    }
                }

                if (syndataBroke)
                    DiscordTuneLog.Note($"рецепт «{recipe.Title}» (syndata) сломал SYN на живом адресе Discord", who);

                if (remaining.Count > 0 && fakeReached && !prioritizedPlain
                    && SiteFixer.PrioritizePlainRecipes(orderedCandidates, idx + 1))
                {
                    prioritizedPlain = true;
                    DiscordTuneLog.Note($"подделка «{recipe.Title}» дошла до сервера Discord — поднимаю чистые разрезы без подделок вперёд", who);
                    progress?.Report("Подделка дошла до сервера — пробую чистые разрезы без подделок…");
                }
            }
        }
        }
        finally
        {
            RecipeTrial.TrialGate.Release();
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
            IpFallbackSlowedTls = ipFallbackSlowedTls,
            IpFallbackBeforeMs = ipFallbackBeforeMs,
            IpFallbackAfterMs = ipFallbackAfterMs,
            IpFallbackHadFlaky = ipFallbackHadFlaky,
            IpFallbackRestoredVoice = ipFallbackRestoredVoice,
        };
    }

    private static async Task<IReadOnlyList<CloudflareSlowdownSample>> ProbeCloudflareSlowdownAsync(
        IReadOnlyList<DiscordTargetResult> targets,
        CancellationToken cancellationToken)
    {
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());
        using var ports = ProbePorts.Use();

        return await Task.WhenAll(targets.Select(async target =>
        {
            var ip = IPAddress.Parse(target.Address!);
            int tries = Math.Max(2, target.Tries);
            int tlsOk = 0;
            int? bestTls = null;

            for (int i = 0; i < tries; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var res = await DiscordNodes.ProbeTcpTlsAsync(ip, target.Port, target.Sni, TrialTimeout, cancellationToken).ConfigureAwait(false);
                if (res.TlsOk)
                {
                    tlsOk++;
                    if (bestTls is null || res.TlsMs < bestTls)
                        bestTls = res.TlsMs;
                }
            }

            bool httpOk = true;
            if (tlsOk == tries && !string.IsNullOrEmpty(target.HttpProbePath))
            {
                var http = await DiscordNodes.ProbeHttpsAsync(
                    ip,
                    target.Port,
                    target.Sni,
                    target.HttpProbePath,
                    TrialTimeout,
                    cancellationToken,
                    rangeHeader: target.HttpProbeRange).ConfigureAwait(false);
                httpOk = http.Ok;
            }

            return new CloudflareSlowdownSample(
                target.Label,
                target.Tries,
                target.TlsOk,
                target.BestTlsMs,
                tries,
                tlsOk,
                bestTls,
                httpOk);
        })).ConfigureAwait(false);
    }

    private static async Task<List<string>> ProbeRemainingGroupsAsync(
        Dictionary<string, List<DiscordTargetResult>> groups,
        HashSet<string> remaining,
        CancellationToken cancellationToken)
    {
        var (opened, _, _) = await ProbeRemainingGroupsDetailedAsync(groups, remaining, recipe: null, cancellationToken)
            .ConfigureAwait(false);
        return opened;
    }

    private static async Task<(List<string> Opened, bool FakeReached, bool SyndataBroke)> ProbeRemainingGroupsDetailedAsync(
        Dictionary<string, List<DiscordTargetResult>> groups,
        HashSet<string> remaining,
        CatalogRecipe? recipe,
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
            var res = await DiscordNodes.ProbeTcpTlsDetailedAsync(ip, item.Target.Port, item.Target.Sni, TrialTimeout, cancellationToken).ConfigureAwait(false);
            if (!res.TlsOk)
            {
                bool syndataBroke = recipe is not null && SiteFixer.SyndataBrokeTcp(recipe, res.TcpOk, item.Target.TcpOk > 0);
                bool fakeReached = !syndataBroke && recipe is not null
                    && SiteFixer.FakeLikelyReachedServer(recipe, res.TcpOk, res.TlsOk, res.Answer, res.TlsMs);
                return (item.Key, item.Target.Kind, Ok: false, FakeReached: fakeReached, SyndataBroke: syndataBroke);
            }

            // Если исходная цель замирала/троттлилась после TLS или имеет проверку HTTPS-потока
            // (манифест/файл обновлений/сайт/CDN), принимаем только рецепт с чистым потоком (48 КБ, без троттлинга).
            if (item.Target.HttpStalled || !string.IsNullOrEmpty(item.Target.HttpProbePath))
            {
                var path = item.Target.HttpProbePath ?? "/";
                var http = await DiscordNodes.ProbeHttpsDetailedAsync(
                    ip,
                    item.Target.Port,
                    item.Target.Sni,
                    path,
                    TrialTimeout,
                    cancellationToken,
                    rangeHeader: item.Target.HttpProbeRange).ConfigureAwait(false);
                bool fakeOnHttp = !http.Ok && recipe is not null
                    && SiteFixer.FakeLikelyReachedServer(recipe, res.TcpOk, tlsOk: false, res.Answer, res.TlsMs);
                return (item.Key, item.Target.Kind, Ok: http.Ok, FakeReached: fakeOnHttp, SyndataBroke: false);
            }

            return (item.Key, item.Target.Kind, Ok: true, FakeReached: false, SyndataBroke: false);
        })).ConfigureAwait(false);

        var opened = new List<string>();
        foreach (var key in remaining)
        {
            var groupRes = results.Where(r => r.Key == key).ToList();
            if (groupRes.Count > 0 && groupRes.All(r => r.Ok))
                opened.Add(key);
        }

        var openedSet = opened.ToHashSet(StringComparer.Ordinal);
        bool anyFakeReached = results.Any(r => !openedSet.Contains(r.Key) && !r.Ok && r.FakeReached);
        bool anySyndataBroke = results.Any(r => !openedSet.Contains(r.Key) && !r.Ok && r.SyndataBroke);

        return (opened, anyFakeReached, anySyndataBroke);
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
        IReadOnlyList<UserRuleEntry> userRules,
        IReadOnlyCollection<string>? removingForeignHosts = null)
    {
        DiscordTargetResult? Find(DiscordPartKind kind) => report.Targets.FirstOrDefault(t => t.Kind == kind);
        var foreignSet = removingForeignHosts is { Count: > 0 }
            ? removingForeignHosts.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        bool IsGroupUnsolved(string groupKey, IReadOnlyList<DiscordTargetResult> targets, DiscordRecipePick? pick)
        {
            var failed = targets.Where(t => t.Measured && !t.Healthy && !t.ServerError).ToList();
            if (failed.Count == 0)
                return false;

            // Если группа уже открылась снятием или возвратом IP fallback — пин сервиса не нужен.
            if (trials.IpFallbackOpenedGroups.Contains(groupKey, StringComparer.OrdinalIgnoreCase))
                return false;
            if (string.Equals(groupKey, "voice", StringComparison.OrdinalIgnoreCase) && trials.IpFallbackRestoredVoice)
                return false;

            // Если все упавшие цели сидели на чужой записи hosts, которую мы сейчас снимаем —
            // не пинаем поверх них раньше проверки по настоящему DNS.
            if (foreignSet is not null
                && failed.All(t => foreignSet.Contains(t.DnsHost) || foreignSet.Contains(t.Sni)))
            {
                return false;
            }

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
            && IsGroupUnsolved("images", imagesGroup, trials.Images))
        {
            var failedImg = imagesGroup.Where(t => t.Measured && !t.Healthy && !t.ServerError).ToList();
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
            if (IsGroupUnsolved("updates", updatesGroup, trials.Updates))
                failedDiscord.AddRange(updatesGroup.Where(t => t.Measured && !t.Healthy && !t.ServerError));

            var mainGroup = new[] { main, gateway }.OfType<DiscordTargetResult>().ToList();
            if (IsGroupUnsolved("main", mainGroup, trials.Main))
                failedDiscord.AddRange(mainGroup.Where(t => t.Measured && !t.Healthy && !t.ServerError));

            if (!imagesPinAdded && cdn is { Measured: true, Healthy: false, ServerError: false } && IsGroupUnsolved("images", imagesGroup, trials.Images))
                failedDiscord.Add(cdn);

            if (failedDiscord.Count > 0)
                candidates.Add(new ServicePinCandidate("discord", "config/lists/discord.txt", failedDiscord, 443));
        }

        // 3. «Голос Discord — решение Flowseal» (finland*.discord.media → 104.25.158.178).
        var voiceGroup = new[] { vc443, vc2083 }.OfType<DiscordTargetResult>().ToList();
        if (DiscordTuner.NeedsVoiceControlFix(report, symptoms)
            && !voiceGroup.Any(t => t.Tunnelled)
            && !HasProxyRule("config/lists/discord-media.txt")
            && IsGroupUnsolved("voice", voiceGroup, trials.VoiceControl))
        {
            var failedVoice = voiceGroup.Where(t => t.Measured && !t.Healthy && !t.ServerError).ToList();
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
        IReadOnlyCollection<string>? removingForeignHosts,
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

        var candidates = SelectServicePinCandidates(report, symptoms, trials, userRules, removingForeignHosts);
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

                    // Проверяем реальный HTTPS-поток (36 КБ для CDN/медиа, манифест обновлений, /login),
                    // даже если прежний IP упал на TCP/TLS (а не на HttpStalled): новый адрес пина
                    // может проходить TLS и замерзать на 16–24 КБ (как в NZ-185557).
                    var httpTarget = SelectServicePinHttpTarget(candidate.FailedTargets, host);
                    if (httpTarget is not null)
                    {
                        var http = await DiscordNodes.ProbeHttpsAsync(
                            ip,
                            candidate.ProbePort,
                            host,
                            httpTarget.HttpProbePath ?? "/",
                            TrialTimeout,
                            cancellationToken,
                            rangeHeader: httpTarget.HttpProbeRange).ConfigureAwait(false);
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

    /// <summary>
    /// Можно ли пропустить повторный запуск рецепта, который уже стоит на всех оставшихся группах:
    /// только если IP fallback уже был выключен, шаг 0 не восстанавливал голос и в живом замере
    /// ничто стороннее (щит, ручной рецепт голоса, ручные подмены секций, чужие hosts) не перекрывало рецепт.
    /// </summary>
    internal static bool ShouldSkipCurrentRecipe(
        string recipeId,
        IReadOnlyCollection<string> remaining,
        DiscordTune? currentTune,
        DiscordTunerContext context,
        bool ipFallbackRestoredVoice,
        bool hasForeignHosts = false)
    {
        bool ipFallbackAlreadyExcluded = currentTune?.IpFallback == DiscordIpFallbackMode.ExcludeDiscordCloudflare
            || context.IpFallbackUserOff;

        if (!ipFallbackAlreadyExcluded
            || ipFallbackRestoredVoice
            || hasForeignHosts
            || context.ShieldBypassedDomains.Count > 0
            || context.PresetFakeSwaps.Count > 0
            || (remaining.Contains("voice") && context.VoiceControlManualRecipe is not null)
            || remaining.Count == 0)
        {
            return false;
        }

        return remaining.All(k =>
            string.Equals(CurrentRecipeFor(currentTune, k), recipeId, StringComparison.OrdinalIgnoreCase));
    }

    private static string? CurrentRecipeFor(DiscordTune? tune, string key) => key switch
    {
        "updates" => tune?.UpdatesRecipeId,
        "main" => tune?.MainRecipeId,
        "images" => tune?.ImagesRecipeId,
        "voice" => tune?.VoiceControlRecipeId,
        _ => null,
    };

    /// <summary>
    /// Возвращает цель из <paramref name="failedTargets"/>, для которой при проверке пина сервиса
    /// нужно подтвердить реальный HTTPS-поток (заморозка или заданный <see cref="DiscordTargetResult.HttpProbePath"/>).
    /// </summary>
    internal static DiscordTargetResult? SelectServicePinHttpTarget(
        IReadOnlyList<DiscordTargetResult> failedTargets,
        string host) =>
        failedTargets.FirstOrDefault(t =>
            (t.HttpStalled || !string.IsNullOrEmpty(t.HttpProbePath))
            && (string.Equals(t.Sni, host, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.DnsHost, host, StringComparison.OrdinalIgnoreCase)));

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

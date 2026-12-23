using System.Net;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Diagnostics;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>Сводка возможностей текущего пресета YouTube для автонастройки.</summary>
public sealed record YoutubePresetInfo(
    bool HasRecipe,
    bool HasQuicUpgrade,
    int? FarMs,
    bool HasDoubled,
    string? QuicBlob,
    IReadOnlyList<string> AvailableQuicBlobs);

/// <summary>
/// Замер и автонастройка YouTube с оглядкой на поднятые движки, щит, правила и живые пробы
/// <see cref="RecipeTrial"/> (без остановки движков).
/// </summary>
public static class VideoNodesRun
{
    private static readonly TimeSpan TrialTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Порядок перебора рецептов каталога при подборе TCP-рецепта для YouTube.</summary>
    public static IReadOnlyList<string> CandidateRecipes { get; } =
    [
        "fake-fakedsplit",
        "fake-multidisorder",
        "clone-fake-multidisorder",
        "seqovl-4pda",
        "hostfakesplit-multi",
        "multidisorder",
        "fake-seqovl-steamstatic",
        "tls-multisplit-sni",
        "ttl-ladder",
    ];

    /// <summary>Мерит узлы и части YouTube; <c>null</c> — мерить бессмысленно (аварийный выключатель).</summary>
    public static Task<(VideoNodesReport? Report, string? Why)> MeasureAsync(
        AppSettings settings,
        CancellationToken cancellationToken) =>
        MeasureAsync(settings, progress: null, cancellationToken);

    /// <summary>Мерит узлы и части YouTube с передачей живого прогресса.</summary>
    public static async Task<(VideoNodesReport? Report, string? Why)> MeasureAsync(
        AppSettings settings,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        bool engines = state is not null && state.IsSupervisorAlive();
        var winws = engines
            ? state!.Services.FirstOrDefault(s => s.Name == "winws2" && s.Health is ServiceHealth.Healthy or ServiceHealth.Degraded)
            : null;

        // Пробы идут через физический адаптер, мимо туннеля, а аварийный
        // выключатель туда не пускает ничего: вышло бы «узлы закрыты» про сеть,
        // в которой YouTube идёт туннелем.
        if (engines && settings.KillSwitchActive)
            return (null, "аварийный выключатель закрывает всё мимо туннеля — узлы видео не мерились");

        var report = await VideoNodes.MeasureAsync(
            desync: winws is not null,
            aside: winws is null or { KeepsProbesOut: true },
            progress: progress,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return (report with { Recipe = Recipe(settings, desync: winws is not null) }, null);
    }

    /// <summary>Пресет и стоит ли в нём рецепт узлов видео — строкой для отчёта.</summary>
    public static string Recipe(AppSettings settings, bool desync)
    {
        if (!desync)
            return "Десинк не работает: числа ниже — о сети без обхода.";

        var name = settings.PresetName;

        if (string.IsNullOrEmpty(name))
            return "Пресет: не выбран.";

        string[] steps;

        try
        {
            var presetPath = ZapretPaths.FindPreset(name);
            if (presetPath is null)
                return $"Пресет: {name} (файл не найден).";

            steps = File.ReadLines(presetPath)
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("--lua-desync=nz_first2", StringComparison.Ordinal))
                .Select(line => line["--lua-desync=".Length..])
                .Distinct()
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Пресет: {name} (файл не прочитан).";
        }

        var addon = settings.Youtube is { Active: true } tune ? $" Автонастройка YouTube: {YoutubeAddon.Describe(tune)}." : string.Empty;

        return (steps.Length == 0
            ? $"Пресет: {name}; рецепта узлов видео (малое окно по надобности) в нём нет."
            : $"Пресет: {name}; рецепт узлов видео есть: {string.Join(", ", steps)}.") + addon;
    }

    /// <summary>Работал ли рецепт узлов во время замера: в пресете (YT FIX / V14) или надстройкой.</summary>
    public static bool RecipeOn(AppSettings settings) =>
        settings.Youtube is { Nodes: true }
        || settings.Youtube?.ExtraWindowCidrs?.Count > 0
        || PresetHasRecipe(settings);

    /// <summary>Рецепт узлов — в самом пресете (YT FIX / V14).</summary>
    public static bool PresetHasRecipe(AppSettings settings) =>
        PresetHasStep(settings, "--lua-desync=nz_first2");

    /// <summary>Шаг <c>quic_upgrade</c> — в самом пресете (V14 / V14 Lite).</summary>
    public static bool PresetHasQuicUpgrade(AppSettings settings) =>
        PresetHasStep(settings, "--lua-desync=" + YoutubeAddon.QuicUpgradeStep);

    /// <summary>Читает параметры <c>nz_first2</c>, QUIC и доступные QUIC-подделки текущего пресета.</summary>
    public static YoutubePresetInfo InspectPreset(AppSettings settings, string? root = null)
    {
        bool hasRecipe = false;
        bool hasQuicUpgrade = false;
        int? farMs = null;
        bool hasDoubled = false;
        string? quicBlob = null;
        var availableQuicBlobs = new List<string>();

        try
        {
            var paths = ZapretPaths.Discover();
            var zapretRoot = paths?.Root;

            if (zapretRoot is not null)
            {
                var binDir = Path.Combine(zapretRoot, "bin");
                if (Directory.Exists(binDir))
                {
                    foreach (var name in YoutubeTuner.QuicBlobLadder)
                    {
                        if (File.Exists(Path.Combine(binDir, name)))
                            availableQuicBlobs.Add(name);
                    }
                }
            }

            if (settings.PresetName is { Length: > 0 } presetName && ZapretPaths.FindPreset(presetName) is { } presetPath)
            {
                var offPath = string.IsNullOrEmpty(root)
                    ? AddressSectionsOff.DefaultPath
                    : Path.Combine(root, AddressSectionsOff.DefaultPath);

                var loaded = AddressSectionsOff.Strip(new PresetReader().Load(presetPath), AddressSectionsOff.Read(offPath), out _);
                var allArgs = loaded.GlobalArguments.Concat(loaded.Sections.SelectMany(s => s.RawArguments)).ToList();
                hasRecipe = allArgs.Any(a => a.StartsWith("--lua-desync=nz_first2", StringComparison.Ordinal));
                hasQuicUpgrade = allArgs.Any(a => a.StartsWith("--lua-desync=" + YoutubeAddon.QuicUpgradeStep, StringComparison.Ordinal));
                farMs = YoutubeAddon.PresetFarMs(loaded);
                hasDoubled = YoutubeAddon.PresetHasDoubled(loaded);
                quicBlob = YoutubeAddon.PresetQuicBlob(loaded);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return new YoutubePresetInfo(hasRecipe, hasQuicUpgrade, farMs, hasDoubled, quicBlob, availableQuicBlobs);
    }

    /// <summary>Собирает контекст текущего пресета, щита, пользовательских рецептов и DoH браузеров.</summary>
    public static YoutubeTunerContext BuildContext(AppSettings settings, string? root = null)
    {
        var info = InspectPreset(settings, root);

        var rulesPath = string.IsNullOrEmpty(root)
            ? UserRulesFile.DefaultPath
            : Path.Combine(root, UserRulesFile.DefaultPath);

        var baseRulesPath = string.IsNullOrEmpty(root)
            ? settings.RulesPath
            : Path.IsPathRooted(settings.RulesPath) ? settings.RulesPath : Path.Combine(root, settings.RulesPath);

        var (shieldBypassed, unfixableShield, shieldRuleFixes) = ShieldSync.AnalyzeBypassedDomains(
            settings,
            YoutubeShieldCheckHosts,
            TuneCleanup.IsOwnedYoutubeRule,
            rulesPath,
            hostsPath: null,
            baseRulesPath: baseRulesPath,
            excludePath: string.IsNullOrEmpty(root) ? null : Path.Combine(root, WinwsCommandLine.DefaultExcludeListPath),
            keepPath: string.IsNullOrEmpty(root) ? null : Path.Combine(root, WinwsCommandLine.DefaultKeepListPath));

        var customRecipes = FindCustomYoutubeRecipes(rulesPath);
        var customRecipeFixes = TuneCleanup.FindCustomYoutubeRecipeFixes(rulesPath);

        var presetFakeSwaps = string.IsNullOrWhiteSpace(settings.PresetName)
            ? []
            : settings.FakeSwaps
                .Where(s => string.Equals(s.Preset, settings.PresetName, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(s.Blob))
                .ToList();

        var dohBrowsers = new List<string>();
        try
        {
            foreach (var b in BrowserDns.Scan())
                dohBrowsers.Add(string.IsNullOrWhiteSpace(b.Provider) ? b.Browser : $"{b.Browser} ({b.Provider})");
        }
        catch (Exception)
        {
        }

        return new YoutubeTunerContext
        {
            CurrentTune = settings.Youtube,
            RecipeOn = settings.Youtube is { Nodes: true } || settings.Youtube?.ExtraWindowCidrs?.Count > 0 || info.HasRecipe,
            PresetHasRecipe = info.HasRecipe,
            PresetHasQuicUpgrade = info.HasQuicUpgrade,
            PresetFarMs = info.FarMs,
            PresetHasDoubled = info.HasDoubled,
            PresetQuicBlob = info.QuicBlob,
            AvailableQuicBlobs = info.AvailableQuicBlobs,
            ShieldBypassedDomains = shieldBypassed,
            ShieldRuleFixes = shieldRuleFixes,
            UnfixableShieldDomains = unfixableShield,
            CustomYoutubeRecipes = customRecipes,
            CustomYoutubeRecipeFixes = customRecipeFixes,
            BrowserDohBrowsers = dohBrowsers,
            CanWriteHosts = Environment.IsPrivilegedProcess,
            PresetFakeSwaps = presetFakeSwaps,
        };
    }

    /// <summary>Автонастройка YouTube без симптомов и прогресса (совместимость).</summary>
    public static Task<(VideoNodesReport? Report, YoutubeDecision? Decision, string? Why)> TuneAsync(
        AppSettings settings,
        CancellationToken cancellationToken,
        string who = "окно") =>
        TuneAsync(settings, YoutubeSymptoms.None, progress: null, cancellationToken, who);

    /// <summary>
    /// Полный цикл автонастройки YouTube: обновление живого щита, замер страницы, превью, кэша
    /// и 10 узлов видео, живой подбор TCP-рецептов / доп. сетей / пина сервиса и решение
    /// <see cref="YoutubeTuner.Decide"/>.
    /// </summary>
    public static async Task<(VideoNodesReport? Report, YoutubeDecision? Decision, string? Why)> TuneAsync(
        AppSettings settings,
        YoutubeSymptoms symptoms,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default,
        string who = "окно")
    {
        var sync = ShieldSync.SyncIfStale(settings);
        if (sync.Updated)
        {
            YoutubeTuneLog.Note(
                $"обновлён живой щит desync-exclude.txt (убрано устаревших: {sync.RemovedNames.Count}, добавлено: {sync.AddedNames.Count})",
                who);
            progress?.Report("Обновляю живой щит winws2 после изменений в hosts…");
            await Task.Delay(350, cancellationToken).ConfigureAwait(false);
        }

        var (report, why) = await MeasureAsync(settings, progress, cancellationToken).ConfigureAwait(false);

        if (report is null)
        {
            YoutubeTuneLog.Failed("замер не вышел: " + why, who);
            return (null, null, why);
        }

        if (!report.Desync)
        {
            YoutubeTuneLog.Measured(settings, symptoms, report, null, who);
            return (report, null, "десинк не работает — настраивать нечего; запустите движки");
        }

        var context = BuildContext(settings);
        YoutubeTrialResults trials;
        if (report.InternetReachable == false)
        {
            trials = new YoutubeTrialResults();
        }
        else
        {
            trials = await TryYoutubeTrialsAsync(settings, report, progress, who, cancellationToken).ConfigureAwait(false);
        }

        var decision = YoutubeTuner.Decide(report, symptoms, trials, context);
        YoutubeTuneLog.Measured(settings, symptoms, report, decision, who);
        return (report, decision, null);
    }

    /// <summary>Записывает настройку в файл настроек; <c>null</c> — снять, пресет как есть.</summary>
    public static AppSettings Save(
        YoutubeTune? tune,
        string? path = null,
        string who = "окно",
        string? appliedPin = null,
        IReadOnlyList<TuneFakeSwapFix>? clearFakeSwaps = null,
        IReadOnlyList<FakeSwap>? restoreFakeSwaps = null,
        string? cleanupSummary = null) =>
        SaveWithRemovedSwaps(tune, path, who, appliedPin, clearFakeSwaps, restoreFakeSwaps, cleanupSummary).Settings;

    /// <summary>Вариант <see cref="Save"/>, возвращающий точный список снятых <see cref="FakeSwap"/> для отката.</summary>
    public static (AppSettings Settings, IReadOnlyList<FakeSwap> RemovedFakeSwaps) SaveWithRemovedSwaps(
        YoutubeTune? tune,
        string? path = null,
        string who = "окно",
        string? appliedPin = null,
        IReadOnlyList<TuneFakeSwapFix>? clearFakeSwaps = null,
        IReadOnlyList<FakeSwap>? restoreFakeSwaps = null,
        string? cleanupSummary = null)
    {
        var file = path ?? AppSettings.DefaultPath;
        var before = AppSettings.Load(file);
        var fakeSwaps = TuneCleanup.RemoveFakeSwaps(before.FakeSwaps, clearFakeSwaps, out var removedSwaps);
        if (restoreFakeSwaps is { Count: > 0 })
            fakeSwaps = TuneCleanup.RestoreFakeSwaps(fakeSwaps, restoreFakeSwaps);

        var settings = before with { Youtube = tune, FakeSwaps = fakeSwaps };
        settings.Save(file);

        if (path is null)
        {
            var info = InspectPreset(settings);
            bool swapsChanged = removedSwaps.Count > 0 || !ReferenceEquals(fakeSwaps, before.FakeSwaps);
            bool restart = !string.IsNullOrWhiteSpace(appliedPin)
                || swapsChanged
                || !string.IsNullOrWhiteSpace(cleanupSummary)
                || !YoutubeAddon.SameLine(before.Youtube, tune, info.HasRecipe, info.HasQuicUpgrade);
            YoutubeTuneLog.Saved(before.Youtube, tune, restart, who, appliedPin, cleanupSummary);
        }

        return (settings, removedSwaps);
    }

    /// <summary>Ставит подобранный пин сервиса (<c>youtube</c>) в hosts и <c>rules.user.yaml</c>.</summary>
    public static ServicePinsApplyResult ApplyServicePin(
        YoutubeServicePinPick pin,
        bool haveIpV6,
        string? rulesPath = null,
        string? hostsPath = null,
        string? solutionsPath = null) =>
        DiscordTuneRun.ApplyServicePins(
            [new DiscordServicePinPick(pin.SolutionId, pin.SolutionName, pin.RuleList, pin.ProbedHosts, pin.WorkingAddress, pin.SkippedReason)],
            haveIpV6,
            rulesPath,
            hostsPath,
            solutionsPath);

    /// <summary>Откатывает пин сервиса, поставленный в текущем сеансе.</summary>
    public static string? RollbackServicePin(
        IReadOnlyList<AppliedServicePin> applied,
        bool haveIpV6,
        string? rulesPath = null,
        string? hostsPath = null,
        string? solutionsPath = null) =>
        DiscordTuneRun.RollbackServicePins(applied, haveIpV6, rulesPath, hostsPath, solutionsPath);

    /// <summary>
    /// Снимает ранее записанный автонастройкой YouTube пин сервиса (например при нажатии «Снять» на «Десинке»):
    /// убирает только если в <c>rules.user.yaml</c> действительно стоит этот <c>ServicePin</c>.
    /// </summary>
    public static string? RollbackStoredServicePin(
        string? solutionId,
        string? rulesPath = null,
        string? hostsPath = null,
        string? solutionsPath = null)
    {
        if (string.IsNullOrWhiteSpace(solutionId))
            return null;

        try
        {
            var solutions = PinSolutions.Load(solutionsPath);
            var file = UserRulesFile.Load(rulesPath);
            var entry = file.Entries.FirstOrDefault(e =>
                e.Match == MatchKind.HostList
                && e.Matches("config/lists/youtube.txt")
                && e.Special == RouteSpecial.ServicePin
                && string.Equals(e.Pin, solutionId, StringComparison.OrdinalIgnoreCase));

            if (entry is null)
                return null;

            RoutePins.Remove(entry, hostsPath, solutions);
            file.Remove(entry.Match, entry.Value);
            file.Save();

            if (hostsPath is null)
                HostsEditor.FlushDns();

            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "для снятия пина из hosts нужны права администратора";
        }
        catch (Exception ex) when (ex is IOException or RuleConfigurationException)
        {
            return ex.Message;
        }
    }

    /// <summary>Ждёт, пока после перезапуска десинк поднят и работает (winws2 здоров + 6 с прогрева).</summary>
    public static async Task<bool> WaitDesyncAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        var until = DateTime.UtcNow + limit;

        while (DateTime.UtcNow < until)
        {
            var state = SupervisorState.Load(SupervisorState.DefaultPath);

            if (state is not null && state.IsSupervisorAlive()
                && state.Services.FirstOrDefault(s => s.Name == "winws2") is { Health: ServiceHealth.Healthy })
            {
                await Task.Delay(TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
                return true;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>На сколько соединений из 30 расходятся одинаковые прогоны (14.11 дома: 22–27).</summary>
    public const int Spread = 8;

    /// <summary>Было → стало после применения: стало ли хуже по TCP узлов, кэшу, частям или HTTPS.</summary>
    public static (bool Worse, string Said) Compare(VideoNodesReport before, VideoNodesReport after)
    {
        int lost = before.Tcp - after.Tcp;

        // Если живой кэш провайдера (не площадка Google) после применения перестал
        // отвечать и по TCP, и по QUIC — настройка его сломала (№63, Aclerr, 14.11).
        // Если же ещё до применения HTTPS /generate_204 на нём провалился (отчёт NZ-306BA7,
        // 15.12: зарубежный узел rr1---tzfraa-cd с таймаутом HTTPS), ложный откат не делаем.
        bool cacheBroken = before.CacheNode is { GoogleSite: false, Measured: true } cb
            && (cb.Tcp > 0 || cb.Quic > 0)
            && before.CacheHttpOk != false
            && after.CacheNode is { GoogleSite: false, Measured: true } ca
            && ca.Tcp == 0 && ca.Quic == 0;

        int brokenParts = 0, fixedParts = 0;
        foreach (var prev in before.Parts.Where(p => p.Measured))
        {
            var next = after.Parts.FirstOrDefault(p => p.Kind == prev.Kind);
            if (next is not { Measured: true })
                continue;

            if (prev.Healthy && !next.Healthy)
                brokenParts++;
            else if (!prev.Healthy && next.Healthy)
                fixedParts++;
        }

        bool partsBroken = brokenParts > 0 && fixedParts == 0;
        bool foreignHttpBroken = before.ForeignHttpOk == true && after.ForeignHttpOk == false;

        // Перезамер без десинка — это голая сеть, а не настройка: сравнивать не с чем.
        bool worse = after.Desync && before.Desync
            && ((before.Tries == after.Tries && lost > Spread)
                || cacheBroken
                || partsBroken
                || foreignHttpBroken);

        int lagBefore = before.Measured.Sum(n => n.Lagged), lagAfter = after.Measured.Sum(n => n.Lagged);

        var summary = $"TCP через обход: было {before.Tcp} из {before.Tries}, стало {after.Tcp} из {after.Tries}; "
            + $"QUIC: было {before.Quic} из {before.QuicTries}, стало {after.Quic} из {after.QuicTries}; "
            + $"ответов с малым окном: было {lagBefore}, стало {lagAfter}";

        if (before.Parts.Any(p => p.Measured) && after.Parts.Any(p => p.Measured))
        {
            int pBefore = before.Parts.Count(p => p.Healthy), pTotalBefore = before.Parts.Count(p => p.Measured);
            int pAfter = after.Parts.Count(p => p.Healthy), pTotalAfter = after.Parts.Count(p => p.Measured);
            summary += $"; сайт и превью: было {pBefore} из {pTotalBefore}, стало {pAfter} из {pTotalAfter}";
        }

        if (cacheBroken)
            summary += "; кэш провайдера перестал отвечать";
        if (partsBroken)
            summary += $"; сломалось ранее работавших частей YouTube: {brokenParts}";
        if (foreignHttpBroken)
            summary += "; HTTPS /generate_204 на зарубежном узле перестал проходить";

        return (worse, summary);
    }

    private static readonly (string Host, string Label)[] YoutubeShieldCheckHosts =
    [
        ("www.youtube.com", "www.youtube.com"),
        ("i.ytimg.com", "i.ytimg.com"),
        ("yt3.ggpht.com", "yt3.ggpht.com"),
        ("rr1---sn-4g5ednrz.googlevideo.com", "*.googlevideo.com"),
    ];

    internal static IReadOnlyList<string> FindShieldBypassedYoutubeDomains(
        AppSettings settings,
        string? rulesPath = null,
        string? hostsPath = null,
        string? baseRulesPath = null,
        string? excludePath = null,
        string? keepPath = null) =>
        ShieldSync.FindBypassedDomains(settings, YoutubeShieldCheckHosts, rulesPath, hostsPath, baseRulesPath, excludePath, keepPath);

    /// <summary>Находит пользовательские рецепты YouTube в <c>rules.user.yaml</c>, которые стоят выше секций пресета с <c>nz_first2:reset</c>.</summary>
    internal static IReadOnlyList<string> FindCustomYoutubeRecipes(string? rulesPath = null)
    {
        var path = rulesPath ?? UserRulesFile.DefaultPath;
        if (!File.Exists(path))
            return [];

        try
        {
            var entries = RulesShare.Read(path);
            var found = new List<string>();
            foreach (var e in entries)
            {
                if (!e.Enabled || e.Off || e.Mode != RoutingMode.Desync || string.IsNullOrWhiteSpace(e.Recipe))
                    continue;

                bool isYoutube = e.Match == MatchKind.HostList
                    && (e.Matches("config/lists/googlevideo.txt")
                        || e.Matches("config/lists/youtube.txt")
                        || e.Matches("config/lists/i-ytimg.txt"));

                if (!isYoutube && e.Match == MatchKind.Domain)
                    isYoutube = VideoNodes.IsYoutubeHost(e.Value.TrimStart('*', '.'));

                if (isYoutube)
                    found.Add($"«{RulesShare.NameOf(e)}» (рецепт {RecipeCatalog.Find(e.Recipe)?.Title ?? e.Recipe})");
            }

            return found;
        }
        catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static async Task<YoutubeTrialResults> TryYoutubeTrialsAsync(
        AppSettings settings,
        VideoNodesReport report,
        IProgress<string>? progress,
        string who,
        CancellationToken cancellationToken)
    {
        var site = report.Parts.FirstOrDefault(p => p.Kind == YoutubePartKind.Site);
        var thumbs = report.Parts.FirstOrDefault(p => p.Kind == YoutubePartKind.Thumbnails);

        var (needSite, needThumbs) = SelectPartsForRecipeTrial(report, Environment.IsPrivilegedProcess);

        var videoSamples = SelectBrokenVideoSamples(report);
        bool needVideo = videoSamples.Count > 0;

        YoutubeRecipePick? sitePick = null;
        YoutubeRecipePick? thumbsPick = null;
        YoutubeRecipePick? videoPick = null;
        string? thumbsExtraCidr = null;

        if (needSite || needThumbs || needVideo)
        {
            var state = SupervisorState.Load(SupervisorState.DefaultPath);
            string? skipReason = state is null
                ? "подбор рецептов не запускался: нет состояния супервизора"
                : SiteFixer.WhyNoTrial(state, Environment.IsPrivilegedProcess);

            if (skipReason is not null && !Environment.IsPrivilegedProcess && string.Equals(who, "окно", StringComparison.Ordinal))
                skipReason = "не пробовал: пробному winws2 нужны права администратора — перезапустите NetZapret от имени администратора";

            var paths = skipReason is null ? ZapretPaths.Discover() : null;
            var presetPath = skipReason is null && settings.PresetName is { Length: > 0 } name ? ZapretPaths.FindPreset(name) : null;
            if (skipReason is null && (paths is null || presetPath is null))
                skipReason = "подбор рецептов не запускался: пресет или движок winws2 не найден";

            if (skipReason is not null)
            {
                if (needSite)
                    sitePick = new YoutubeRecipePick(null, null, skipReason, 0, skipReason);
                if (needThumbs)
                    thumbsPick = new YoutubeRecipePick(null, null, skipReason, 0, skipReason);
                if (needVideo)
                    videoPick = new YoutubeRecipePick(null, null, skipReason, 0, skipReason);
            }
            else
            {
                ZapretPreset? basePreset = null;
                IReadOnlyDictionary<string, string>? providers = null;
                try
                {
                    basePreset = AddressSectionsOff.Strip(new PresetReader().Load(presetPath!), AddressSectionsOff.Read(), out _);
                    providers = LuaModules.Providers(LuaModules.Scan(paths!.LuaDirectory));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var err = "не удалось прочитать пресет для подбора рецептов: " + ex.Message;
                    if (needSite)
                        sitePick = new YoutubeRecipePick(null, null, err, 0, err);
                    if (needThumbs)
                        thumbsPick = new YoutubeRecipePick(null, null, err, 0, err);
                    if (needVideo)
                        videoPick = new YoutubeRecipePick(null, null, err, 0, err);
                }

                if (basePreset is not null)
                {
                    await RecipeTrial.TrialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                    var presetBlobs = providers is null ? LuaModules.BlobsOf(basePreset) : null;
                    var candidates = CandidateRecipes
                        .Select(RecipeCatalog.Find)
                        .OfType<CatalogRecipe>()
                        .Where(r => providers is null
                            ? r.Blobs.All(b => presetBlobs!.Contains(b))
                            : RecipeCatalog.Check(r, basePreset, providers).Runnable)
                        .ToList();

                    // Если пробный winws2 не поднялся на раннем шаге, не перезапускаем его
                    // вхолостую на следующих стадиях (ExtraWindowCidrs и подбор для видео).
                    string? trialStartFailure = null;

                    // 1. Подбор TCP-рецептов для сломанной страницы (www.youtube.com) и превью (i.ytimg.com).
                    if ((needSite || needThumbs) && candidates.Count > 0)
                    {
                        var remainingParts = new List<YoutubePartResult>();
                        if (needSite)
                            remainingParts.Add(site!);
                        if (needThumbs)
                            remainingParts.Add(thumbs!);

                        int triedSite = 0, triedThumbs = 0;
                        int step = 0;

                        foreach (var recipe in candidates)
                        {
                            if (remainingParts.Count == 0)
                                break;

                            cancellationToken.ThrowIfCancellationRequested();
                            step++;
                            progress?.Report($"Подбираю TCP-рецепт для страницы и превью ({step} из {candidates.Count}): «{recipe.Title}»…");

                            var hosts = remainingParts
                                .Select(p => p.Host)
                                .Append("youtube.com")
                                .Append("ytimg.com")
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();

                            try
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(RecipeTrial.ListPath)!);
                                await File.WriteAllTextAsync(RecipeTrial.ListPath, string.Join(Environment.NewLine, hosts) + Environment.NewLine, cancellationToken).ConfigureAwait(false);
                            }
                            catch (IOException ex)
                            {
                                var err = "не удалось записать временный список пробы: " + ex.Message;
                                if (needSite && sitePick is null)
                                    sitePick = new YoutubeRecipePick(null, null, err, triedSite, err);
                                if (needThumbs && thumbsPick is null)
                                    thumbsPick = new YoutubeRecipePick(null, null, err, triedThumbs, err);
                                break;
                            }

                            var profile = new OwnDesyncProfile
                            {
                                Name = "проба YouTube: " + recipe.Id,
                                Steps = recipe.Steps,
                                HostListPath = RecipeTrial.ListPath,
                                Ports = "80,443",
                            };

                            var (trial, failure) = await RecipeTrial.StartAsync(paths!, basePreset, profile, cancellationToken).ConfigureAwait(false);
                            if (trial is null)
                            {
                                var msg = failure ?? "пробный winws2 не поднялся";
                                trialStartFailure = msg;
                                if (needSite && sitePick is null)
                                    sitePick = new YoutubeRecipePick(null, null, msg, triedSite, msg);
                                if (needThumbs && thumbsPick is null)
                                    thumbsPick = new YoutubeRecipePick(null, null, msg, triedThumbs, msg);
                                break;
                            }

                            await using (trial)
                            {
                                foreach (var p in remainingParts)
                                {
                                    if (p.Kind == YoutubePartKind.Site)
                                        triedSite++;
                                    else if (p.Kind == YoutubePartKind.Thumbnails)
                                        triedThumbs++;
                                }

                                var opened = await ProbePartsThroughTrialAsync(remainingParts, cancellationToken).ConfigureAwait(false);
                                foreach (var kind in opened)
                                {
                                    var target = remainingParts.First(p => p.Kind == kind);
                                    if (kind == YoutubePartKind.Site)
                                        sitePick = new YoutubeRecipePick(recipe.Id, recipe.Title, $"открыл {target.Host}", triedSite);
                                    else if (kind == YoutubePartKind.Thumbnails)
                                        thumbsPick = new YoutubeRecipePick(recipe.Id, recipe.Title, $"открыл {target.Host}", triedThumbs);
                                    remainingParts.RemoveAll(p => p.Kind == kind);
                                }
                            }
                        }

                        if (needSite && sitePick is null)
                            sitePick = new YoutubeRecipePick(null, null, "ни один из проверенных рецептов не открыл", triedSite);
                        if (needThumbs && thumbsPick is null)
                            thumbsPick = new YoutubeRecipePick(null, null, "ни один из проверенных рецептов не открыл", triedThumbs);
                    }

                    // 2. Если превью i.ytimg.com всё ещё не открылись и их адрес лежит в сети Google вне nz_first2
                    //    (например 192.178.41.6 на тульском Ростелекоме 10.12) — пробуем добавить /16 в малое окно.
                    //    Проверяем с тем же AlwaysSmallWindow, что будет сохранён, и 2 попытками (1-я может
                    //    запустить nz_first2:reset, 2-я сразу пойдёт малым окном — как в живом браузере).
                    bool presetHasRecipe = basePreset.GlobalArguments
                        .Concat(basePreset.Sections.SelectMany(s => s.RawArguments))
                        .Any(a => a.StartsWith("--lua-desync=nz_first2", StringComparison.Ordinal));

                    if (trialStartFailure is null
                        && needThumbs && thumbsPick is not { Found: true }
                        && VideoNodes.ExtraWindowCidrFor(thumbs!.Address) is { } extraCidr)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progress?.Report($"Проверяю малое окно nz_first2 для подсети превью {extraCidr}…");

                        var extraTune = (settings.Youtube ?? new YoutubeTune()) with
                        {
                            ExtraWindowCidrs = [extraCidr],
                            AlwaysSmallWindow = settings.Youtube?.AlwaysSmallWindow ?? false,
                        };
                        var extraPreset = YoutubeAddon.Apply(basePreset, extraTune, paths!.Root, providers);
                        var (extraTrial, extraFailure) = await RecipeTrial.StartAsync(paths, extraPreset, null, cancellationToken).ConfigureAwait(false);
                        if (extraTrial is not null)
                        {
                            await using (extraTrial)
                            {
                                var opened = await ProbePartsThroughTrialAsync([thumbs], cancellationToken, maxAttempts: 2).ConfigureAwait(false);
                                if (opened.Contains(YoutubePartKind.Thumbnails))
                                    thumbsExtraCidr = extraCidr;
                            }
                        }
                        else
                        {
                            trialStartFailure = extraFailure ?? "пробный winws2 не поднялся";
                        }
                    }

                    // 3. Подбор TCP-рецепта для зарубежных узлов видео поверх nz_first2 (если узлы теряются или HTTP замер).
                    if (needVideo && trialStartFailure is not null)
                    {
                        videoPick = new YoutubeRecipePick(null, null, trialStartFailure, 0, trialStartFailure);
                    }
                    else if (needVideo && candidates.Count > 0)
                    {
                        int triedVideo = 0;
                        int step = 0;
                        foreach (var recipe in candidates)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            step++;
                            progress?.Report($"Подбираю TCP-рецепт для узлов видео ({step} из {candidates.Count}): «{recipe.Title}»…");

                            // На пресете без встроенного nz_first2 YoutubeTuner сохранит Nodes = true —
                            // тестируем рецепт ровно в той же сборке (с nz_first2:reset + syn).
                            var candidateTune = (settings.Youtube ?? new YoutubeTune()) with
                            {
                                Nodes = !presetHasRecipe || (settings.Youtube?.Nodes ?? false),
                                VideoRecipeId = recipe.Id,
                            };
                            var videoPreset = YoutubeAddon.Apply(basePreset, candidateTune, paths!.Root, providers);
                            var (trial, failure) = await RecipeTrial.StartAsync(paths, videoPreset, null, cancellationToken).ConfigureAwait(false);
                            if (trial is null)
                            {
                                videoPick = new YoutubeRecipePick(null, null, failure ?? "пробный winws2 не поднялся", triedVideo, failure);
                                break;
                            }

                            await using (trial)
                            {
                                triedVideo++;
                                int okCount = await ProbeVideoSamplesThroughTrialAsync(videoSamples, cancellationToken).ConfigureAwait(false);
                                int needCount = videoSamples.Count >= 3 ? 2 : videoSamples.Count;
                                if (okCount >= needCount)
                                {
                                    videoPick = new YoutubeRecipePick(
                                        recipe.Id,
                                        recipe.Title,
                                        $"открыл {okCount} из {videoSamples.Count} проблемных узлов видео (TLS + HTTPS)",
                                        triedVideo);
                                    break;
                                }
                            }
                        }

                        if (videoPick is null)
                            videoPick = new YoutubeRecipePick(null, null, "ни один из проверенных рецептов не открыл проблемные узлы", triedVideo);
                    }
                    }
                    finally
                    {
                        RecipeTrial.TrialGate.Release();
                    }
                }
            }
        }

        // 4. Если страница www.youtube.com не открылась (закрыта по IP или не пробита рецептами) —
        //    проверяем готовый пин сервиса «YouTube» из pin-solutions.yaml под живым десинком
        //    (но не пинаем поверх чужой строки hosts для www.youtube.com, которую сейчас снимем).
        YoutubeServicePinPick? sitePin = null;
        bool siteCoveredByRemovableForeign = IsPartCoveredByRemovableForeignHost(site, report.ForeignHosts, Environment.IsPrivilegedProcess);
        if (site is { Measured: true, Healthy: false } && sitePick is not { Found: true } && !siteCoveredByRemovableForeign)
        {
            sitePin = await TryYoutubeServicePinAsync(site, progress, cancellationToken).ConfigureAwait(false);
        }

        return new YoutubeTrialResults
        {
            Site = sitePick,
            Thumbnails = thumbsPick,
            Video = videoPick,
            ThumbnailsExtraCidr = thumbsExtraCidr,
            SitePin = sitePin,
        };
    }

    /// <summary>Покрыта ли часть YouTube чужой строкой <c>hosts</c>, которую автонастройка сейчас сама снимет.</summary>
    internal static bool IsPartCoveredByRemovableForeignHost(
        YoutubePartResult? part,
        IReadOnlyList<string> foreignHosts,
        bool canWriteHosts) =>
        canWriteHosts
        && part is not null
        && foreignHosts.Any(f => f.Equals(part.Host, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Выбирает, для каких упавших частей YouTube запускать живой подбор TCP-рецептов (и <c>ExtraWindowCidrs</c>):
    /// части на съёмных чужих записях <c>hosts</c> пропускаются, чтобы не гонять пробы против чужого IP.
    /// </summary>
    internal static (bool NeedSite, bool NeedThumbs) SelectPartsForRecipeTrial(
        VideoNodesReport report,
        bool canWriteHosts)
    {
        var site = report.Parts.FirstOrDefault(p => p.Kind == YoutubePartKind.Site);
        var thumbs = report.Parts.FirstOrDefault(p => p.Kind == YoutubePartKind.Thumbnails);

        bool needSite = !IsPartCoveredByRemovableForeignHost(site, report.ForeignHosts, canWriteHosts)
            && site is { Measured: true, Healthy: false, BlockedByIp: false }
            && IPAddress.TryParse(site.Address, out _);
        bool needThumbs = !IsPartCoveredByRemovableForeignHost(thumbs, report.ForeignHosts, canWriteHosts)
            && thumbs is { Measured: true, Healthy: false, BlockedByIp: false }
            && IPAddress.TryParse(thumbs.Address, out _);

        return (needSite, needThumbs);
    }

    private static List<VideoNode> SelectBrokenVideoSamples(VideoNodesReport report)
    {
        var measured = report.Measured;
        if (measured.Count < VideoNodes.NodeFloor)
            return [];

        bool lossyTcp = report.Tries > 0 && report.Tcp < report.Tries * VideoNodes.PassShare;
        bool stalledHttp = report.ForeignHttpOk == false;
        if (!lossyTcp && !stalledHttp)
            return [];

        var broken = measured
            .Where(n => n.Address is not null && IPAddress.TryParse(n.Address, out _) && (n.Tcp < n.Tries || stalledHttp))
            .OrderBy(n => n.Tcp)
            .ThenBy(n => n.Filter == NodeFilter.Closed ? 1 : 0)
            .Take(3)
            .ToList();

        return broken;
    }

    private static async Task<List<YoutubePartKind>> ProbePartsThroughTrialAsync(
        IReadOnlyList<YoutubePartResult> parts,
        CancellationToken cancellationToken,
        int maxAttempts = 1)
    {
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());
        using var ports = ProbePorts.Use();

        var results = await Task.WhenAll(parts.Select(async part =>
        {
            var ip = IPAddress.Parse(part.Address!);
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tls = await DiscordNodes.ProbeTcpTlsAsync(ip, 443, part.Host, TrialTimeout, cancellationToken).ConfigureAwait(false);
                if (!tls.TlsOk)
                    continue;

                if (part.HttpStalled || !string.IsNullOrEmpty(part.HttpProbePath))
                {
                    var http = await DiscordNodes.ProbeHttpsAsync(ip, 443, part.Host, part.HttpProbePath ?? "/", TrialTimeout, cancellationToken).ConfigureAwait(false);
                    if (http.Ok)
                        return (part.Kind, Ok: true);
                    continue;
                }

                return (part.Kind, Ok: true);
            }

            return (part.Kind, Ok: false);
        })).ConfigureAwait(false);

        return results.Where(r => r.Ok).Select(r => r.Kind).ToList();
    }

    private static async Task<int> ProbeVideoSamplesThroughTrialAsync(
        IReadOnlyList<VideoNode> nodes,
        CancellationToken cancellationToken)
    {
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());
        using var ports = ProbePorts.Use();

        var results = await Task.WhenAll(nodes.Select(async node =>
        {
            var ip = IPAddress.Parse(node.Address!);

            // До двух попыток: первая на помеченной группе сбрасывается nz_first2:reset за ~1 с,
            // вторая идёт уже с малым окном.
            bool tlsOk = false;
            for (int attempt = 0; attempt < 2 && !tlsOk; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hello = await BrowserHello.AskAsync(ip, node.Host, TrialTimeout, cancellationToken).ConfigureAwait(false);
                tlsOk = hello.Answer == HelloAnswer.Accepted;
            }

            if (!tlsOk)
                return false;

            var http = await DiscordNodes.ProbeHttpsAsync(ip, 443, node.Host, VideoNodes.VideoHttpProbePath, TrialTimeout, cancellationToken).ConfigureAwait(false);
            return http.Ok;
        })).ConfigureAwait(false);

        return results.Count(ok => ok);
    }

    private static async Task<YoutubeServicePinPick?> TryYoutubeServicePinAsync(
        YoutubePartResult site,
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

        // Не перехватываем, если страница YouTube уже заведена на VPN.
        bool routedToVpn = userRules.Any(r =>
            r.Enabled && !r.Off && r.Mode == RoutingMode.Proxy
            && r.Match == MatchKind.HostList
            && r.Matches("config/lists/youtube.txt"));
        if (routedToVpn)
            return null;

        var solutions = PinSolutions.Load();
        var solution = RoutePins.Solution("youtube", solutions);
        if (solution is null || !solution.Desync)
            return null;

        // Если пин уже стоит — не предлагаем его повторно.
        var existingRule = userRules.FirstOrDefault(e =>
            e.Enabled && !e.Off
            && e.Match == MatchKind.HostList
            && e.Matches("config/lists/youtube.txt")
            && e.Special == RouteSpecial.ServicePin
            && string.Equals(e.Pin, solution.Id, StringComparison.OrdinalIgnoreCase));
        if (existingRule is not null && RoutePins.StateOf(existingRule, null, solutions).Whole)
            return null;

        var entries = PinSolutions.Entries(solution, haveIpV6: false);
        if (!entries.TryGetValue("www.youtube.com", out var allAddresses) || allAddresses.Count == 0)
            return null;

        var candidates = allAddresses
            .Where(a => !string.Equals(a, site.Address, StringComparison.OrdinalIgnoreCase))
            .Take(4)
            .ToList();

        // Без ProbePorts.Use(): проверяем под живым основным десинком, ровно как пойдёт # nz:desync.
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());

        foreach (var addrStr in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IPAddress.TryParse(addrStr, out var ip))
                continue;

            progress?.Report($"Проверяю пин сервиса «{solution.Name}» ({addrStr})…");

            var tls = await DiscordNodes.ProbeTcpTlsAsync(ip, 443, "www.youtube.com", TrialTimeout, cancellationToken).ConfigureAwait(false);
            if (!tls.TlsOk)
                continue;

            var http = await DiscordNodes.ProbeHttpsAsync(ip, 443, "www.youtube.com", "/", TrialTimeout, cancellationToken).ConfigureAwait(false);
            if (!http.Ok)
                continue;

            string? skippedReason = Environment.IsPrivilegedProcess
                ? null
                : $"пин «{solution.Name}» ({addrStr}) открыл www.youtube.com под десинком, но для записи hosts нужны права администратора";

            return new YoutubeServicePinPick(
                solution.Id,
                solution.Name,
                "config/lists/youtube.txt",
                "www.youtube.com",
                addrStr,
                skippedReason);
        }

        return null;
    }

    private static bool PresetHasStep(AppSettings settings, string prefix)
    {
        try
        {
            return settings.PresetName is { Length: > 0 } name
                && ZapretPaths.FindPreset(name) is { } presetPath
                && File.ReadLines(presetPath)
                    .Any(line => line.TrimStart().StartsWith(prefix, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

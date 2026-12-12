using System.Net;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>
/// Оркестратор автонастройки Discord: замер всех частей, живой подбор TCP-рецептов
/// через пробный <see cref="RecipeTrial"/> без остановки движков, запись настроек и откат.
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
            aside: winws is null or { KeepsProbesOut: true },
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
        var trials = await TryRecipesForFailedGroupsAsync(settings, report, symptoms, progress, who, cancellationToken).ConfigureAwait(false);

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
        bool ipFallbackUserOff = ipFallbackEntry is { Off: true };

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
        };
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
        string who = "окно")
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
                || appendVoiceSubnets is { Count: > 0 };
            DiscordTuneLog.Saved(before.Discord, tune, restart, who);
        }

        return updated;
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

        Consider("updates", DiscordPartKind.Updates);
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
            basePreset = YoutubeAddon.Apply(basePreset, settings.Youtube);
            providers = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory));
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

        // Если часть упала только из-за SYN-подделки IP fallback (№52) — сперва проверим сам пресет
        // с исключённым 162.159.128.0/17: вдруг отдельный рецепт поверх и не нужен.
        if (groups.Values.Any(list => list.Any(t => t.BlockedBySynDesync)))
        {
            progress?.Report("Проверяю пресет без подделки SYN для 162.159.128.0/17…");
            var noSynPreset = DiscordAddon.Apply(basePreset, new DiscordTune { IpFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare }, paths.Root, providers);
            var (presetTrial, _) = await RecipeTrial.StartAsync(paths, noSynPreset, null, cancellationToken).ConfigureAwait(false);
            if (presetTrial is not null)
            {
                await using (presetTrial)
                {
                    var opened = await ProbeRemainingGroupsAsync(groups, remaining, cancellationToken).ConfigureAwait(false);
                    foreach (var key in opened)
                        remaining.Remove(key);
                }
            }
        }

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
                }
            }
        }

        foreach (var key in remaining)
        {
            if (!solved.ContainsKey(key))
                solved[key] = new DiscordRecipePick(null, null, "ни один из проверенных рецептов не открыл", triedCount.GetValueOrDefault(key));
        }

        bool imagesIncludeCdn = groups.TryGetValue("images", out var imgFailed)
            && imgFailed.Any(t => t.Kind == DiscordPartKind.Cdn);

        return new DiscordTrialResults
        {
            Updates = solved.GetValueOrDefault("updates"),
            Main = solved.GetValueOrDefault("main"),
            Images = solved.GetValueOrDefault("images"),
            ImagesIncludeCdn = imagesIncludeCdn,
            VoiceControl = solved.GetValueOrDefault("voice"),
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
            return (item.Key, item.Target.Kind, Ok: res.TlsOk);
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

using System.Diagnostics;
using System.IO.Compression;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetZapret.Core;
using NetZapret.Proxy;

namespace NetZapret.Supervisor;

/// <summary>Что получилось: где лежит архив и что в него вошло.</summary>
public sealed record SupportReportResult(string Path, IReadOnlyList<string> Files);

/// <summary>
/// Отчёт для разбора: журналы и настройки одним архивом, без ссылок и ключей.
/// </summary>
/// <remarks>
/// <para>
/// 24.09 жалоба «подписка не прочиталась: Этот хост неизвестен» упёрлась
/// в то, что разбирать было нечем: пришлось писать человеку, что где
/// посмотреть, и ждать. Одним файлом он отвечает сразу — и тем, что нужно,
/// а не тем, что он догадался скопировать.
/// </para>
/// <para>
/// Ссылка на подписку равносильна паролю, и человек, отправляющий отчёт
/// в общий чат, её не заметит. Поэтому вычистка — не вежливость, а условие:
/// ссылки подписок убираются дословно, прочие ссылки теряют путь, ссылки
/// прокси и ключи — целиком (<see cref="Redact"/>). Файлы с ключами —
/// singbox.json, subscriptions.json, warp.json — не берутся вовсе.
/// </para>
/// <para>
/// Журналы — начало и конец, а не хвост: первая ошибка падает по своей
/// причине, остальные — по её следам (CLAUDE.md), и в хвосте она не видна.
/// </para>
/// </remarks>
public static class SupportReport
{
    /// <summary>Куда кладётся архив: рядом с отчётами проверки блокировок.</summary>
    public static string DefaultDirectory => "reports";

    /// <summary>Сколько строк журнала брать с начала, со старта последнего запуска и с конца.</summary>
    private const int HeadLines = 400;
    private const int LaunchLines = 250;
    private const int TailLines = 600;

    /// <summary>Собирает архив.</summary>
    /// <param name="version">Версия с номером сборки — как в заголовке окна.</param>
    /// <param name="secrets">
    /// Что ещё спрятать дословно. Ссылки подписок из настроек и книги
    /// подписок отчёт находит сам — забыть их передать нельзя.
    /// </param>
    /// <param name="root">Корень установки; <c>null</c> — рабочий каталог (окно уходит в корень при запуске).</param>
    /// <param name="machine">
    /// Читать ли саму машину, а не только корень установки: сеть и чужие
    /// обходы, проверки «Диагностики», журнал Discord, hosts, работающий движок.
    /// Тестам — выключено: они собирают отчёт из выдуманного корня, а это
    /// читалось бы с машины, на которой их гоняют.
    /// </param>
    public static SupportReportResult Create(
        string version,
        IEnumerable<string?>? secrets = null,
        string? directory = null,
        string? root = null,
        DateTime? now = null,
        bool machine = false)
    {
        var when = now ?? DateTime.Now;
        var settingsPath = At(root, AppSettings.DefaultPath);
        var settings = AppSettings.Load(settingsPath);
        var state = SupervisorState.Load(At(root, SupervisorState.DefaultPath));
        var tgState = SupervisorState.Load(At(root, TgWsProxyKeeper.StatePath));
        var singBoxConfigPath = At(root, EngineKeys.DefaultConfigPath);

        var (book, bookKeys) = BookSecrets(At(root, AppPaths.ConfigPath("subscriptions.json")));

        // Последняя проверка блокировок: для разбора «не открывается» — первое,
        // что хочется увидеть (владелец 26.09 спросил, входит ли она). Одна,
        // самая свежая: прошлые описывают сеть, которой уже нет.
        var blockcheck = LatestBlockcheck(At(root, DefaultDirectory));

        // Замеры скорости (владелец 30.09: «есть ли последние результаты проверки
        // в отчёте?»). Адреса в них нет — история его не хранит.
        var speed = SpeedHistory.Load(At(root, SpeedHistory.DefaultPath));

        var singBoxJson = Read(singBoxConfigPath);
        var customDnsProviders = CustomDns.Load(At(root, CustomDns.DefaultPath));
        var ticketTokens = Core.Notifications.NotificationStore.CollectSecretTokens(
            At(root, Core.Notifications.NotificationStore.DefaultTicketsPath));
        var hidden = BuildKnownSecrets(settings, book, bookKeys, singBoxJson, customDnsProviders, ticketTokens, secrets);
        var redactor = PrepareRedactor(hidden);
        var summaryPrefix = Summary(version, settings, state, tgState, book.Count, blockcheck, speed, when, root)
            + SingBoxSummary(singBoxConfigPath, settingsPath, singBoxJson)
            + WinwsOptimizerSummary(At(root, NetZapret.Zapret.WinwsOptimizer.DefaultReportPath));

        var settingsJson = JsonSerializer.Serialize(
            SanitizeSettingsForReport(settings),
            new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });

        var parts = new List<(string Name, string Text)>();

        // Что вокруг: чужие обходы, VPN-клиенты, адаптеры, DNS, маршруты, порты и прокси Windows.
        // Независимые read-only пробы (включая Live с IspLookup) запускаем параллельно:
        // это убирает последовательное ожидание IspLookup (до 12 с) до остальных секций.
        if (machine)
        {
            var ours = (state?.Services ?? [])
                .Concat(tgState?.Services ?? [])
                .Where(s => s.ProcessId is not null)
                .Select(s => s.ProcessId!.Value)
                .ToHashSet();

            var watchPorts = CollectWatchPorts(settings, singBoxConfigPath, singBoxJson);

            var liveTask = Task.Run(() => Live(settings, state, tgState, root, singBoxJson));
            var networkTask = Task.Run(() => NetworkSnapshot.Describe(ours, watchPorts, root ?? Environment.CurrentDirectory));
            var setupApiTask = Task.Run(CollectWintunSetupApiLog);
            var doctorTask = Task.Run(() => Section(() => Doctor.Describe(Doctor.Run(settings, elevation: false))));
            var youtubeTask = Task.Run(() => Section(() => Youtube(settings)));
            var voiceTask = Task.Run(() => Section(() => BuildVoiceReport(root, machine)));
            var githubTask = Task.Run(() => Section(() => BuildGitHubReport(settings, state, root)));
            var crashesTask = Task.Run(() => Section(WindowsCrashLog.Collect));

            Task.WhenAll(new Task[] { liveTask, networkTask, setupApiTask, doctorTask, youtubeTask, voiceTask, githubTask, crashesTask })
                .GetAwaiter().GetResult();

            // Имена файлов — латиницей. Русские в архиве у части распаковщиков
            // выходят кракозябрами — так показал unzip из Git 25.09. Отчёт уходит
            // к чужим людям с чужими распаковщиками.
            parts.Add(("summary.txt", summaryPrefix + liveTask.Result));
            // Ссылку, секрет прокси и личные пути DoH из настроек убираем до сериализации, а не надеемся
            // на вычистку: поля ради того и названы.
            parts.Add(("settings.json", settingsJson));
            parts.Add(("network.txt", networkTask.Result));

            // Хвост setupapi.dev.log по Wintun/netzapret: при отказе создания адаптера
            // sing-box даёт одну строчку, а реальный шаг и код ошибки ядра Windows пишет сюда.
            if (setupApiTask.Result is { Length: > 0 } setupApiWintun)
                parts.Add(("setupapi-wintun.txt", setupApiWintun));

            // Проверки «Диагностики» — те же, что человек видит в окне.
            parts.Add(("doctor.txt", doctorTask.Result));

            // YouTube: зарубежные узлы видео свежим замером — то же, что nz youtube.
            parts.Add(("youtube.txt", youtubeTask.Result));

            // Голос Discord: журнал + живая проба основного шлюза, управляющего TCP/TLS и UDP IP Discovery (09.12).
            parts.Add(("voice.txt", voiceTask.Result));

            // GitHub: маршрут по правилам + живая проба узлов обновлений, модов, вики и резервного jsDelivr
            // по текущему маршруту и контрольно через туннель health-in.
            parts.Add(("github.txt", githubTask.Result));

            // Падения процессов NetZapret из журнала Windows «Приложение» (EventID 1000 / 1026) за 7 дней.
            parts.Add(("crashes.txt", crashesTask.Result));

            // hosts целиком решает, куда уходит имя и трогает ли его десинк.
            if (Read(HostsFile.DefaultPath) is { } hosts)
                parts.Add(("hosts.txt", HostsExcerpt(hosts)));

            // Особые маршруты (пин сервиса, пин посредника, TG Proxy) — запись
            // сверена с hosts: какой пин записан и стоит ли он на самом деле.
            parts.Add(("special-routes.txt", Section(() => RoutePins.Report(
                Core.Rules.UserRulesFile.Load(At(root, AppPaths.ConfigPath("rules.user.yaml"))).Entries))));
        }
        else
        {
            parts.Add(("summary.txt", summaryPrefix));
            parts.Add(("settings.json", settingsJson));
        }

        // Сторож серверов и недавние выходы: что отвечало и когда — для жалоб
        // «туннель отваливается», где журнал движка показывает только ошибки.
        if (Servers(root) is { } servers)
            parts.Add(("servers.txt", servers));

        // Что в подписках вообще есть и что отброшено (DxHell 27.10): сторож
        // знает только проверенные серверы, а вопрос был, нет ли у нас тех,
        // через которые работает Happ. Ключей тут нет (SubscriptionDigest).
        parts.Add(("subscriptions.txt", Section(() => Subscriptions.SubscriptionDigest.Describe(
            book,
            At(root, Subscriptions.SubscriptionPool.DefaultReserveDirectory),
            At(root, Subscriptions.LocalSubscriptions.DefaultDirectory)))));

        // Журналы сменяются по размеру (RollingLog, 4 МБ), а не по запуску:
        // winws2 пишет строку на соединение, и начало запуска с его первой
        // ошибкой к сбору отчёта нередко уже в прошлом поколении.
        foreach (var log in new[] { "supervisor.log", "sing-box.log", "winws2.log", "tg-ws-proxy.log", "dnscrypt-proxy.log" })
        {
            AddLog(parts, log, At(root, AppPaths.RuntimePath(log)));
            AddLog(parts, Path.GetFileNameWithoutExtension(log) + ".1.log", At(root, AppPaths.RuntimePath(log + ".1")));
        }

        // Журналы фоновых служб модов (runtime\mod-*.log и .1, например mod-molt-client.log):
        // без них сбои клиентских процессов транспортных модов в отчёте не видны.
        // Все строки проходят Redact / LogSecrets.Scrub при упаковке.
        foreach (var modLog in PatternLogs(At(root, AppPaths.RuntimePath()), "mod-*.log"))
        {
            AddLog(parts, "mods/" + modLog.Name, modLog.FullName);
            AddLog(parts, "mods/" + Path.GetFileNameWithoutExtension(modLog.Name) + ".1.log", modLog.FullName + ".1");
        }

        // Падения и необработанные исключения окна пишутся в logs/gui.log (App.xaml.cs).
        AddLog(parts, "gui.log", At(root, AppPaths.LogPath("gui.log")));

        // Журналы неудачных проверок серверов: «не отвечает» на вкладке VPN
        // мерит отдельный sing-box, и его журнал в sing-box.log не попадает
        // (№40, 28.10: почему AmneziaWG молчит, по отчёту было не понять).
        // Удачные проверки свои журналы стирают; конфиги проб с ключами
        // (probe-*.json) не берутся.
        foreach (var probe in ProbeLogs(At(root, AppPaths.RuntimePath("probe"))))
            AddLog(parts, "probe/" + probe.Name, probe.FullName);

        // Журналы проверки доступности туннеля (TunnelReach); конфиги reach-*.json с ключами не берутся.
        foreach (var reach in PatternLogs(At(root, AppPaths.RuntimePath("reach")), "reach-*.log"))
            AddLog(parts, "reach/" + reach.Name, reach.FullName);
        // Наблюдение (владелец 10.10: «и отдельно по программам, и отдельно
        // полностью журнал»). Сводка — всегда, и без журнала: «не включали»
        // тоже ответ, а пустое место читалось бы как «не попало в отчёт».
        // Журнал — целиком, не выдержкой: соединение ищут по времени жалобы,
        // и оно может быть в любом месте файла.
        var watch = At(root, ConnectionWatch.DefaultJournal);
        var watch1Text = Read(watch + ".1");
        var watchText = Read(watch);
        parts.Add(("watch-summary.txt", Core.Connections.WatchEntry.Summarize(
            (watch1Text ?? string.Empty).Split('\n').Concat((watchText ?? string.Empty).Split('\n'))
                .Select(l => l.TrimEnd('\r')))));
        if (watch1Text is not null)
            parts.Add(("watch.1.log", watch1Text));
        if (watchText is not null)
            parts.Add(("watch.log", watchText));

        // Автонастройка YouTube: замеры с таблицей узлов, решения, записи, «было → стало»,
        // откаты (YoutubeTuneLog, 14.11) — без него жалобу «после неё стало хуже» не разобрать.
        AddFile(parts, "youtube-tune.1.log", At(root, YoutubeTuneLog.DefaultPath + ".1"));
        AddFile(parts, "youtube-tune.log", At(root, YoutubeTuneLog.DefaultPath));

        // Автонастройка Discord: замеры, симптомы, подбор рецептов, «было → стало» и откаты.
        AddFile(parts, "discord-tune.1.log", At(root, DiscordTuneLog.DefaultPath + ".1"));
        AddFile(parts, "discord-tune.log", At(root, DiscordTuneLog.DefaultPath));

        // Автоподбор маршрутов («Сайт не открывается» / «Автоподбор») и 6-часовая автозамена пинов.
        AddFile(parts, "site-fix.1.log", At(root, SiteFixer.LogPath + ".1"));
        AddFile(parts, "site-fix.log", At(root, SiteFixer.LogPath));
        AddFile(parts, "pin-refresh.1.log", At(root, PinRefresh.LogPath + ".1"));
        AddFile(parts, "pin-refresh.log", At(root, PinRefresh.LogPath));

        AddFile(parts, "rules.user.yaml", At(root, AppPaths.ConfigPath("rules.user.yaml")));
        AddFile(parts, "desync-exclude.txt", At(root, AppPaths.RuntimePath("desync-exclude.txt")));
        AddFile(parts, "desync-keep.txt", At(root, AppPaths.RuntimePath("desync-keep.txt")));
        AddFile(parts, "desync-doh.txt", At(root, AppPaths.RuntimePath("desync-doh.txt")));
        AddFile(parts, "desync-own.json", At(root, AppPaths.RuntimePath("desync-own.json")));
        AddFile(parts, "desync-apps.json", At(root, NetZapret.Zapret.ProcessDesyncLists.DefaultPath));

        var desyncAppsDir = At(root, NetZapret.Zapret.WinwsCommandLine.ProcessListsDirectory);
        if (Directory.Exists(desyncAppsDir))
        {
            try
            {
                foreach (var appList in Directory.EnumerateFiles(desyncAppsDir, "*.txt")
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    AddFile(parts, "desync-apps/" + Path.GetFileName(appList), appList);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        AddFile(parts, "desync-ipsets.json", At(root, NetZapret.Zapret.IpSetDesyncLists.DefaultPath));

        var desyncIpSetsDir = At(root, NetZapret.Zapret.WinwsCommandLine.IpSetListsDirectory);
        if (Directory.Exists(desyncIpSetsDir))
        {
            try
            {
                foreach (var ipList in Directory.EnumerateFiles(desyncIpSetsDir, "*.txt")
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    AddFile(parts, "desync-ipsets/" + Path.GetFileName(ipList), ipList);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        AddFile(parts, "desync-ipset-off.txt", At(root, AppPaths.RuntimePath("desync-ipset-off.txt")));
        AddFile(parts, "desync-udp-off.txt", At(root, AppPaths.RuntimePath("desync-udp-off.txt")));
        AddFile(parts, "winws2-args.txt", At(root, NetZapret.Zapret.WinwsCommandLine.DefaultArgsSnapshotPath));
        AddFile(parts, "winws2-optimizer.txt", At(root, NetZapret.Zapret.WinwsOptimizer.DefaultReportPath));

        // Обезличенная сводка оркестратора (только счётчики по пулам и итог последнего запуска —
        // без единого домена и без сырого orchestra.db / live-events.jsonl).
        var orchDbPath = At(root, OrchestraDefaults.DatabasePath);
        if (settings.DesyncEngine == DesyncEngineMode.Orchestra || File.Exists(orchDbPath))
        {
            parts.Add(("orchestra-summary.txt", Section(() =>
                NetZapret.Zapret.Orchestra.OrchestraStore.FormatAnonymousReport(settings, orchDbPath))));
        }

        // Состояние и итог автоподбора прокси Telegram, вердикты резолверов,
        // живые адреса DoH-провайдеров, подозреваемые пины и состояние DNS роутера.
        AddFile(parts, "tg-ws-proxy-state.json", At(root, TgWsProxyKeeper.StatePath));
        AddFile(parts, "tg-proxy-tune.json", At(root, TgProxyTune.StatePath));
        var tgLogText = parts.FirstOrDefault(p => string.Equals(p.Name, "tg-ws-proxy.log", StringComparison.OrdinalIgnoreCase)).Text;
        parts.Add(("tg-proxy.txt", Section(() => TgProxyReport.Build(
            settings,
            state,
            tgState,
            tgLogText,
            At(root, TgProxyTune.StatePath),
            machine))));
        AddFile(parts, "resolver-verdicts.json", At(root, AppPaths.RuntimePath("resolver-verdicts.json")));
        AddFile(parts, "dns-provider-addresses.json", At(root, AppPaths.RuntimePath("dns-provider-addresses.json")));
        AddFile(parts, "pin-suspects.json", At(root, AppPaths.RuntimePath("pin-suspects.json")));
        AddFile(parts, "router-dns-state.json", At(root, AppPaths.RuntimePath("singbox.json.router-dns-state.json")));

        if (CustomDnsSummary(At(root, CustomDns.DefaultPath)) is { } customDns)
            parts.Add(("dns-user.txt", customDns));

        // Подробная безопасная сводка Split-DNS, точечных правил dns:, авто-десинка DoH,
        // rule_set и состояния сторожа — без секретов, ключей и личных DoH-путей.
        parts.Add(("dns.txt", Section(() => DnsDebugReport.Build(settings, state, root, singBoxJson, machine))));

        // Журналы подмены: что robocopy не смог заменить и почему (жалоба 06.10).
        AddFile(parts, "update.log", At(root, Core.Updates.UpdateInstaller.LogFile));
        AddFile(parts, "update-failed.log", At(root, Core.Updates.UpdateInstaller.FailedLogFile));

        if (blockcheck is not null)
            AddFile(parts, blockcheck.Name, blockcheck.FullName);

        if (speed.Count > 0)
            parts.Add(("speed.txt", SpeedHistory.Describe(speed)));

        if (ModsSummary(root) is { } mods)
            parts.Add(("mods.txt", mods));

        // Сводка кодов ошибок по текущему состоянию и журналам отчёта: даже если
        // пользователь уже перезагрузил ПК и движки сейчас здоровы, сбои из прошлых
        // запусков и обновлений сразу видны в summary.txt и подробно — в errors.txt.
        var errorLogs = parts.Where(p => IsErrorScanLog(p.Name));
        var errorFindings = EngineErrors.ScanReport(state, tgState, errorLogs, when, hidden);
        var errorSummary = EngineErrors.FormatSummaryBlock(errorFindings);

        if (errorSummary.Length > 0)
            parts[0] = (parts[0].Name, parts[0].Text + errorSummary);

        parts.Insert(1, ("errors.txt", EngineErrors.FormatReport(state, tgState, errorFindings)));

        var folder = directory ?? At(root, DefaultDirectory);
        Directory.CreateDirectory(folder);

        var baseName = $"netzapret-report-{when:yyyyMMdd-HHmmss}";
        string path = string.Empty;
        FileStream? archiveStream = null;

        for (int suffix = 1; ; suffix++)
        {
            var candidate = suffix == 1 ? $"{baseName}.zip" : $"{baseName}-{suffix}.zip";
            path = Path.GetFullPath(Path.Combine(folder, candidate));

            try
            {
                archiveStream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                break;
            }
            catch (IOException) when (File.Exists(path) && suffix < 10_000)
            {
            }
        }

        var writtenNames = new List<string>(parts.Count);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using (archiveStream)
        using (var zip = new ZipArchive(archiveStream, ZipArchiveMode.Create))
        {
            foreach (var (name, text) in parts)
            {
                if (!seenNames.Add(name))
                    continue;

                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);

                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(redactor.Apply(text));
                writtenNames.Add(name);
            }
        }

        return new SupportReportResult(path, writtenNames);
    }

    private static string? ModsSummary(string? root)
    {
        var installed = Core.Mods.ModDiscovery.Scan(At(root, Core.Mods.ModDiscovery.DefaultDirectory));

        if (installed.Count == 0)
            return null;

        var state = Core.Mods.ModsState.Load(At(root, Core.Mods.ModsState.DefaultPath));
        var sb = new StringBuilder();
        sb.AppendLine($"Установлено модов: {installed.Count}");
        sb.AppendLine();

        foreach (var mod in installed)
        {
            var m = mod.Manifest;
            var trust = state.TrustOf(mod.Id, mod.IntegritySha256);
            bool enabled = state.IsEnabled(mod.Id);
            bool needsHash = mod.RequiresTrustConfirmation || state.IsTamperedCatalogMod(mod.Id, mod.IntegritySha256);
            bool hashOk = !needsHash || state.IsHashTrusted(mod.Id, mod.IntegritySha256);

            sb.Append($"- {mod.Id}");

            if (m is not null)
                sb.Append($" ({m.Name}, v{m.Version}, автор: {m.Author}, api: {m.ApiVersion})");

            if (mod.HasCode)
            {
                sb.Append($" | доверие: {trust} | включён: {(enabled ? "да" : "нет")} | хэш подтверждён: {(hashOk ? "да" : "нет")}");
            }
            else
            {
                var desc = mod.Content.Describe();
                sb.Append($" | вид: контент{(string.IsNullOrEmpty(desc) ? string.Empty : $" ({desc})")} | доверие: {trust} | включён: {(enabled ? "да" : "нет")}");
                if (needsHash)
                    sb.Append($" | хэш подтверждён: {(hashOk ? "да" : "нет")}");
            }

            if (m?.RunInSupervisor == true)
                sb.Append(" | супервизор: да");

            if (mod.IntegritySha256 is { Length: >= 12 } sha)
                sb.Append($" | sha256: {sha[..12]}…");

            if (mod.Problem is not null)
                sb.Append($" | ошибка: {mod.Problem}");

            sb.AppendLine();
        }

        if (state.PendingDeletes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Ожидают удаления при перезапуске: " + string.Join(", ", state.PendingDeletes));
        }

        if (state.PendingInstalls.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Ожидают установки/обновления при перезапуске:");
            foreach (var (id, pending) in state.PendingInstalls.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine($"  - {id} (доверие: {pending.Trust}, автовключение: {(pending.EnableAfterInstall ? "да" : "нет")})");
            }
        }

        var crashLock = At(root, Core.Mods.ModCrashGuard.DefaultLockPath);
        if (File.Exists(crashLock))
        {
            var culprit = Read(crashLock)?.Trim();
            sb.AppendLine();
            sb.AppendLine(string.IsNullOrEmpty(culprit)
                ? "Предохранитель падений: найден mods-loading.lock (возможен безопасный режим)."
                : $"Предохранитель падений: найден mods-loading.lock на моде «{culprit}».");
        }

        return sb.ToString();
    }

    private static string Summary(
        string version,
        AppSettings settings,
        SupervisorState? state,
        SupervisorState? tgState,
        int subscriptions,
        FileInfo? blockcheck,
        IReadOnlyList<SpeedEntry> speed,
        DateTime when,
        string? root = null)
    {
        var text = new StringBuilder();

        text.AppendLine($"NetZapret {version}");
        text.AppendLine($"Снят: {when:dd.MM.yyyy HH:mm:ss}");
        text.AppendLine($"Windows: {Environment.OSVersion.Version}");
        text.AppendLine();
        var profilesDir = At(root, Core.Profiles.NetworkProfileStore.DefaultDirectory);
        if (Core.Profiles.NetworkProfileStore.HasStoredProfiles(profilesDir))
        {
            var profileIndex = Core.Profiles.NetworkProfileStore.LoadIndex(profilesDir);
            text.AppendLine($"Профиль: {profileIndex.Active.Name} (всего: {profileIndex.Profiles.Count})");
        }
        text.AppendLine($"Режим: {settings.Engines.Describe()}");
        text.AppendLine($"Игнорировать исключения: {YesNo(settings.Engines.IgnoreExclusions)}");
        text.AppendLine($"Десинк: {settings.DescribeDesync()}");
        if (settings.DesyncEngine == DesyncEngineMode.Orchestra)
        {
            text.AppendLine($"Оркестратор: закрепление={OrchestraDefaults.ClampLockSuccesses(settings.OrchestraLockSuccesses)}/{OrchestraDefaults.ClampUnlockFails(settings.OrchestraUnlockFails)}; быстрый QUIC/голос={YesNo(settings.OrchestraPinMediaUdp)}; игровой UDP={YesNo(settings.OrchestraGameUdp)}; WN_DIRECT={YesNo(settings.OrchestraDirectBypass)}; WN_WINDOW={YesNo(settings.OrchestraWindowRestore)}; WN_REDIRECT={YesNo(settings.OrchestraRedirectClosedIps)}");
        }
        else
        {
            text.AppendLine($"Пресет: {settings.PresetName ?? "не выбран"}");
            text.AppendLine($"Перехват: {NetZapret.Zapret.PresetCapture.Word(settings.Capture)}; game filter: {YesNo(settings.GameFilter)}; оптимизация winws2: {YesNo(settings.OptimizeWinws)}");
        }
        text.AppendLine((settings.UseRouterDns ? $"DNS: роутер {settings.RouterDnsAddress}:53, UDP/LAN"
            : settings.DnsCryptActive is { } crypt ? $"DNS: {DnsCrypt.Describe(crypt).Title} (dnscrypt-proxy)"
            : settings.ModDnsActive is { } modDns ? $"DNS: {modDns.Name} (мод, {modDns.ProtocolLabel} {modDns.EndpointDisplay})"
            : settings.EffectiveDnsMode == DnsMode.Split
                ? $"DNS: прямой {settings.EffectiveDirectDnsServer}, туннель {settings.EffectiveTunnelDnsServer}, {DnsModes.Word(DnsMode.Split)}, десинк — {DnsModes.DesyncWord(settings.DesyncDnsVia)}"
                  + (settings.SpareDnsServer is { } splitSpare ? $", запасной {splitSpare}" : string.Empty)
            : $"DNS: {(settings.EffectiveDnsMode == DnsMode.Tunnel ? settings.EffectiveTunnelDnsServer : settings.EffectiveDirectDnsServer)}, {DnsModes.ShortWord(settings.EffectiveDnsMode)}"
              + (settings.SpareDnsServer is { } spare && settings.EffectiveDnsMode != DnsMode.Tunnel ? $", запасной {spare}" : string.Empty))
            + $"; авто-десинк DoH: {YesNo(settings.AutoDesyncDirectDoh)}; откат TCP/53: {YesNo(settings.AllowPlaintextTcpFallback)}; leak guard: {YesNo(settings.DnsLeakGuardActive)}"
            + (settings.IgnoreRouteDns ? "; DNS маршрутов игнорируются" : string.Empty)
            + (settings.NeedsDnsEngine ? " (туннеля нет — отвечает движок без выхода)" : string.Empty));
        text.AppendLine($"WARP: {YesNo(settings.WarpEnabled)}");
        text.AppendLine($"Подписок: {subscriptions} (ссылки в отчёт не входят)");
        text.AppendLine($"Проверка прохода трафика: {YesNo(settings.VerifyTraffic)}");
        text.AppendLine(blockcheck is null
            ? "Проверка блокировок: не проводилась"
            : $"Проверка блокировок: {blockcheck.Name}, снята {blockcheck.LastWriteTime:dd.MM.yyyy HH:mm}");

        // Свежий замер каждого пути — в сводке, остальные — в speed.txt.
        if (speed.Count == 0)
        {
            text.AppendLine("Замер скорости: не проводился");
        }
        else
        {
            foreach (var entry in new[] { speed.FirstOrDefault(e => e.Tunnel), speed.FirstOrDefault(e => !e.Tunnel) }
                .OfType<SpeedEntry>()
                .OrderByDescending(e => e.At))
            {
                text.AppendLine($"Замер скорости {(entry.Tunnel ? "через туннель" : "напрямую")}, "
                    + $"{entry.At.ToLocalTime():dd.MM.yyyy HH:mm}: {SpeedVerdict.Line(entry)}");
            }
        }

        text.AppendLine();

        if (state is null)
        {
            text.AppendLine("Надзор: движки не поднимались");
        }
        else
        {
            text.AppendLine($"Надзор: {(state.IsSupervisorAlive() ? "жив" : "не отвечает")}");

            foreach (var service in state.Services)
            {
                text.Append($"  {service.Name}: {service.Health}");

                if (service.RestartCount > 0)
                    text.Append($", перезапусков {service.RestartCount}");

                if (service.StartedAt is { } started)
                    text.Append($", поднят {started.ToLocalTime():dd.MM HH:mm:ss}");

                text.AppendLine();

                if (!string.IsNullOrWhiteSpace(service.LastErrorCode) || service.LastExitCode is not null)
                {
                    var codeText = !string.IsNullOrWhiteSpace(service.LastErrorCode) ? service.LastErrorCode : "неизвестный";
                    var exitText = service.LastExitCode is { } ec ? $" (выход {EngineErrors.FormatExitCode(ec)})" : string.Empty;
                    text.AppendLine($"    код ошибки: {codeText}{exitText}");
                }

                if (!string.IsNullOrWhiteSpace(service.LastError))
                    text.AppendLine($"    последняя ошибка: {service.LastError}");

                if (!string.IsNullOrWhiteSpace(service.Remark))
                    text.AppendLine($"    примечание: {service.Remark}");
            }
        }

        // Прокси Telegram может работать отдельно от движков (TgWsProxyKeeper) —
        // тогда в supervisor.state.json его нет, а состояние лежит в tg-ws-proxy-state.json.
        bool tgInMain = state?.Services.Any(s => string.Equals(s.Name, "tg-ws-proxy", StringComparison.OrdinalIgnoreCase)) == true;

        if (!tgInMain && tgState is not null)
        {
            text.AppendLine($"Прокси Telegram (отдельно): {(tgState.IsSupervisorAlive() ? "жив" : "не отвечает")}");

            foreach (var service in tgState.Services)
            {
                text.Append($"  {service.Name}: {service.Health}");

                if (service.RestartCount > 0)
                    text.Append($", перезапусков {service.RestartCount}");

                if (service.StartedAt is { } started)
                    text.Append($", поднят {started.ToLocalTime():dd.MM HH:mm:ss}");

                text.AppendLine();

                if (!string.IsNullOrWhiteSpace(service.LastErrorCode) || service.LastExitCode is not null)
                {
                    var codeText = !string.IsNullOrWhiteSpace(service.LastErrorCode) ? service.LastErrorCode : "неизвестный";
                    var exitText = service.LastExitCode is { } ec ? $" (выход {EngineErrors.FormatExitCode(ec)})" : string.Empty;
                    text.AppendLine($"    код ошибки: {codeText}{exitText}");
                }

                if (!string.IsNullOrWhiteSpace(service.LastError))
                    text.AppendLine($"    последняя ошибка: {service.LastError}");
            }
        }

        return text.ToString();
    }

    private static string YesNo(bool value) => value ? "да" : "нет";

    private static bool IsErrorScanLog(string entryName) =>
        entryName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
        && !entryName.StartsWith("watch", StringComparison.OrdinalIgnoreCase)
        && !entryName.StartsWith("youtube-tune", StringComparison.OrdinalIgnoreCase)
        && !entryName.StartsWith("discord-tune", StringComparison.OrdinalIgnoreCase)
        && !entryName.StartsWith("probe/", StringComparison.OrdinalIgnoreCase)
        && !entryName.StartsWith("reach/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Часть отчёта, которая может не собраться: тогда — почему, а не пропуск архива.</summary>
    /// <summary>Замер узлов видео YouTube текстом; срок — минута, чтобы отчёт не повис на сети.</summary>
    private static string Youtube(AppSettings settings)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var (report, why) = Task.Run(() => VideoNodesRun.MeasureAsync(settings, limit.Token)).GetAwaiter().GetResult();

        if (report is null)
            return (why ?? "не мерилось") + Environment.NewLine;

        return string.Join(Environment.NewLine, report.Details)
            + Environment.NewLine + Environment.NewLine
            + "Итог: " + (report.Summary ?? "судить не по чему — узлов с адресом слишком мало")
            + Environment.NewLine;
    }

    private static string Section(Func<string> build)
    {
        try
        {
            return build();
        }
        catch (Exception ex)
        {
            return "не собралось: " + ex.GetBaseException().Message + Environment.NewLine;
        }
    }

    /// <summary>
    /// Что сейчас у работающих движков и чем они запущены — дополнение к сводке.
    /// </summary>
    /// <remarks>
    /// Выход — у самого движка, а не из настроек: там «авто», а движок мог
    /// держаться другого (так же, как nz status). DNS — по конфигу работающего
    /// движка (nz dns-mode): 30.09 имена мимо VPN разрешались через туннель.
    /// Отпечатки движков — потому что их подменяют: в №18 человек положил
    /// рядом winws.exe и WinDivert.dll от Flowseal «на авось».
    /// </remarks>
    private static string Live(
        AppSettings settings,
        SupervisorState? state,
        SupervisorState? tgState,
        string? root,
        string? singBoxJson = null)
    {
        var text = new StringBuilder();

        text.AppendLine();
        text.AppendLine($"Установка: {Path.GetFullPath(At(root, "."))}");
        text.AppendLine($"Система: аптайм {FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64))}, права администратора: {YesNo(IsElevated())}");

        var mem = ProcessMemorySummary(state, tgState);
        if (!string.IsNullOrEmpty(mem))
            text.AppendLine($"Память процессов: {mem}");

        // Живые счётчики winws2 (CPU ядра/пользователя + OtherOps) —
        // чтобы по одному summary.txt сразу видеть, нет ли у пользователя шторма stat().
        var winwsPid = state?.Services
            .FirstOrDefault(s => string.Equals(s.Name, "winws2", StringComparison.OrdinalIgnoreCase))
            ?.ProcessId;
        if (winwsPid is { } pid && WinwsRuntimeStats.TryCapture(pid) is { } winwsStats)
            text.AppendLine($"Нагрузка winws2: {winwsStats.FormatSummaryLine()}");

        // Оператор связи (только ASN и имя сети, без IP-адреса и региона):
        // помогает сразу отличать провайдерские блокировки при разборе отчёта.
        var ispLine = Section(() =>
        {
            bool killSwitchOn = settings.KillSwitchActive && state?.IsSupervisorAlive() == true;
            var (info, reason) = Task.Run(() => IspLookup.DetectAsync(killSwitchOn)).GetAwaiter().GetResult();
            return info is not null ? info.Format() : (reason ?? "не определён");
        });
        text.AppendLine($"Оператор: {ispLine.Trim()}");

        if (state is not null && state.IsSupervisorAlive())
        {
            if (state.Services.FirstOrDefault(s => s.Name == "sing-box") is { } singBoxService)
            {
                var remark = singBoxService.Remark;

                var exit = Section(() =>
                {
                    var (server, automatic) = TunnelStatus.CurrentExitAsync(CancellationToken.None).GetAwaiter().GetResult();

                    return server is null
                        ? "движок не ответил"
                        : $"{server} ({TunnelStatus.StandingWord(server, automatic, TunnelStatus.EffectivePreferredExit(settings), remark)})";
                });

                text.AppendLine($"Выход сейчас: {exit.Trim()}");
            }

            if (state.EngineAnswersDns())
            {
                var dns = Section(() =>
                {
                    var raw = singBoxJson ?? File.ReadAllText(At(root, EngineKeys.DefaultConfigPath));
                    var config = System.Text.Json.Nodes.JsonNode.Parse(raw);

                    var final = (string?)config?["dns"]?["final"] ?? "?";
                    var described = DnsPath.Describe(config?["dns"], final, string.Empty);

                    try
                    {
                        var cfgPath = At(root, EngineKeys.DefaultConfigPath);
                        var clashPort = EnginePorts.CurrentClashPort(cfgPath);
                        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        using var api = new ClashApi($"127.0.0.1:{clashPort}", keys: EngineKeys.Current(cfgPath));
                        var liveMode = Task.Run(() => api.ModeAsync(limit.Token)).GetAwaiter().GetResult();
                        if (!string.IsNullOrWhiteSpace(liveMode))
                            described += $" [clash_mode={liveMode}]";
                    }
                    catch (Exception)
                    {
                    }

                    return described;
                });

                text.AppendLine($"DNS движка: {dns.Trim()}");
            }
        }

        var winws = NetZapret.Zapret.ZapretPaths.Discover()?.ExecutablePath;
        var singBox = SingBoxExecutable.Shipped();
        var tgProxy = TgWsProxy.Executable();
        var dnsCrypt = DnsCrypt.Executable();
        var winwsDir = winws is null ? null : Path.GetDirectoryName(winws);
        var driver = winwsDir is null ? null
            : File.Exists(Path.Combine(winwsDir, "Monkey64.sys")) ? Path.Combine(winwsDir, "Monkey64.sys")
            : File.Exists(Path.Combine(winwsDir, "WinDivert64.sys")) ? Path.Combine(winwsDir, "WinDivert64.sys")
            : null;

        text.AppendLine($"winws2.exe: {Fingerprint(winws)}");
        text.AppendLine($"sing-box.exe: {Fingerprint(singBox)}");
        text.AppendLine($"tg-ws-proxy.exe: {Fingerprint(tgProxy)}");
        text.AppendLine($"dnscrypt-proxy.exe: {Fingerprint(dnsCrypt)}");
        text.AppendLine($"драйвер WinDivert ({(driver is null ? "Monkey64.sys" : Path.GetFileName(driver))}): {Fingerprint(driver)}");

        return text.ToString();
    }

    internal static string FormatUptime(TimeSpan uptime)
    {
        if (uptime.TotalDays >= 1)
            return $"{(int)uptime.TotalDays} д {uptime.Hours} ч {uptime.Minutes} мин";
        if (uptime.TotalHours >= 1)
            return $"{(int)uptime.TotalHours} ч {uptime.Minutes} мин";
        return $"{Math.Max(0, (int)uptime.TotalMinutes)} мин";
    }

    private static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string ProcessMemorySummary(SupervisorState? state, SupervisorState? tgState)
    {
        var items = new List<string>();
        var seenPids = new HashSet<int>();

        void AddProc(string label, int? pid)
        {
            if (pid is null || !seenPids.Add(pid.Value))
                return;

            try
            {
                using var proc = Process.GetProcessById(pid.Value);
                items.Add($"{label} {FormatProcessMemory(proc.WorkingSet64)}");
            }
            catch (Exception)
            {
            }
        }

        foreach (var svc in (state?.Services ?? []).Concat(tgState?.Services ?? []))
            AddProc(svc.Name, svc.ProcessId);

        AddProc("окно/CLI", Environment.ProcessId);

        return string.Join(", ", items);
    }

    /// <summary>Форматирует рабочий набор процесса: для живых процессов меньше 1 МБ пишет «&lt;1 МБ» вместо «0 МБ».</summary>
    internal static string FormatProcessMemory(long workingSetBytes)
    {
        if (workingSetBytes <= 0)
            return "0 МБ";

        const long oneMb = 1024 * 1024;
        if (workingSetBytes < oneMb)
            return "<1 МБ";

        long mb = (workingSetBytes + oneMb / 2) / oneMb;
        return $"{mb} МБ";
    }

    /// <summary>Краткая выжимка из <c>runtime/winws2-optimizer.txt</c> для <c>summary.txt</c>.</summary>
    private static string WinwsOptimizerSummary(string reportPath)
    {
        var summary = NetZapret.Zapret.WinwsOptimizer.SummarizeReportText(Read(reportPath));
        return summary is null
            ? string.Empty
            : Environment.NewLine + $"Оптимизация winws2 (последний запуск): {summary}" + Environment.NewLine;
    }

    /// <summary>
    /// Безопасная выжимка из <c>runtime/singbox.json</c>: возраст относительно настроек,
    /// входы и порты, режим Clash API, число правил и выходов по типам — без ключей,
    /// паролей, учётных записей и адресов серверов.
    /// </summary>
    internal static string SingBoxSummary(string configPath, string settingsPath, string? cachedJson = null)
    {
        if (!File.Exists(configPath))
            return string.Empty;

        var text = new StringBuilder();
        text.AppendLine();

        try
        {
            var configTime = File.GetLastWriteTime(configPath);
            var sizeKb = new FileInfo(configPath).Length / 1024.0;
            text.Append($"Конфиг sing-box: собран {configTime:dd.MM.yyyy HH:mm:ss} ({sizeKb:0.0} КБ)");

            if (File.Exists(settingsPath))
            {
                var settingsTime = File.GetLastWriteTime(settingsPath);

                if (settingsTime > configTime.AddSeconds(2))
                    text.Append($" (настройки менялись позже: {settingsTime:dd.MM.yyyy HH:mm:ss} — нужен перезапуск движков)");
            }

            text.AppendLine();

            using var doc = JsonDocument.Parse(cachedJson ?? Read(configPath) ?? string.Empty);
            var root = doc.RootElement;

            if (root.TryGetProperty("experimental", out var exp)
                && exp.ValueKind == JsonValueKind.Object
                && exp.TryGetProperty("clash_api", out var clash)
                && clash.ValueKind == JsonValueKind.Object)
            {
                var controller = clash.TryGetProperty("external_controller", out var ec) && ec.ValueKind == JsonValueKind.String
                    ? ec.GetString()
                    : null;
                var mode = clash.TryGetProperty("default_mode", out var dm) && dm.ValueKind == JsonValueKind.String
                    ? dm.GetString()
                    : null;

                if (controller is not null || mode is not null)
                    text.AppendLine($"  Clash API: {controller ?? "?"}{(mode is not null ? $", default_mode={mode}" : string.Empty)}");
            }

            if (root.TryGetProperty("inbounds", out var inbounds) && inbounds.ValueKind == JsonValueKind.Array)
            {
                var items = new List<string>();

                foreach (var inbound in inbounds.EnumerateArray())
                {
                    if (inbound.ValueKind != JsonValueKind.Object)
                        continue;

                    var type = inbound.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : "?";
                    var tag = inbound.TryGetProperty("tag", out var tg) && tg.ValueKind == JsonValueKind.String ? tg.GetString() : null;

                    if (string.Equals(type, "tun", StringComparison.OrdinalIgnoreCase))
                    {
                        var iface = inbound.TryGetProperty("interface_name", out var inf) && inf.ValueKind == JsonValueKind.String ? inf.GetString() : null;
                        var mtu = inbound.TryGetProperty("mtu", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt32().ToString() : null;
                        var autoRoute = inbound.TryGetProperty("auto_route", out var ar) && ar.ValueKind is JsonValueKind.True or JsonValueKind.False
                            ? (ar.GetBoolean() ? "auto_route" : "без auto_route")
                            : null;
                        var stack = inbound.TryGetProperty("stack", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
                        string? addr = null;
                        if (inbound.TryGetProperty("address", out var addrEl) && addrEl.ValueKind == JsonValueKind.Array)
                        {
                            var addrs = addrEl.EnumerateArray()
                                .Where(x => x.ValueKind == JsonValueKind.String)
                                .Select(x => x.GetString())
                                .Where(x => !string.IsNullOrEmpty(x))
                                .Take(2)
                                .ToList();
                            if (addrs.Count > 0)
                                addr = "addr=" + string.Join(",", addrs);
                        }

                        string? routeAddrs = null;
                        if (inbound.TryGetProperty("route_address", out var raEl) && raEl.ValueKind == JsonValueKind.Array)
                            routeAddrs = $"route_address={raEl.GetArrayLength()}";

                        var details = new[] { iface, addr, mtu is null ? null : $"mtu={mtu}", autoRoute, stack, routeAddrs }
                            .Where(x => !string.IsNullOrEmpty(x));
                        items.Add($"tun({string.Join(", ", details)})");
                    }
                    else
                    {
                        var listen = inbound.TryGetProperty("listen", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                        var port = inbound.TryGetProperty("listen_port", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32().ToString() : null;
                        var endpoint = listen is not null && port is not null ? $"{listen}:{port}" : port ?? string.Empty;
                        items.Add($"{type}{(tag is not null ? $"[{tag}]" : string.Empty)}{(endpoint.Length > 0 ? $" {endpoint}" : string.Empty)}");
                    }
                }

                if (items.Count > 0)
                    text.AppendLine($"  Входы: {string.Join("; ", items)}");
            }

            var typeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var section in new[] { "outbounds", "endpoints" })
            {
                if (!root.TryGetProperty(section, out var arr) || arr.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var node in arr.EnumerateArray())
                {
                    if (node.ValueKind == JsonValueKind.Object
                        && node.TryGetProperty("type", out var t)
                        && t.ValueKind == JsonValueKind.String
                        && t.GetString() is { Length: > 0 } type)
                    {
                        typeCounts[type] = typeCounts.GetValueOrDefault(type) + 1;
                    }
                }
            }

            if (typeCounts.Count > 0)
            {
                var summary = string.Join(", ", typeCounts.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => $"{p.Key}: {p.Value}"));
                text.AppendLine($"  Выходы по типам: {summary}");
            }

            if (root.TryGetProperty("dns", out var dns) && dns.ValueKind == JsonValueKind.Object)
            {
                var dnsServers = new List<string>();
                var dnsDetails = new List<string>();
                if (dns.TryGetProperty("servers", out var srvs) && srvs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in srvs.EnumerateArray())
                    {
                        if (s.ValueKind != JsonValueKind.Object)
                            continue;
                        var sTag = s.TryGetProperty("tag", out var stg) && stg.ValueKind == JsonValueKind.String ? stg.GetString() : "?";
                        var sType = s.TryGetProperty("type", out var stp) && stp.ValueKind == JsonValueKind.String ? stp.GetString() : "?";
                        dnsServers.Add($"{sTag}:{sType}");

                        var sAddr = s.TryGetProperty("server", out var sa) && sa.ValueKind == JsonValueKind.String ? sa.GetString() : null;
                        var sDetour = s.TryGetProperty("detour", out var sd) && sd.ValueKind == JsonValueKind.String ? sd.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(sAddr))
                        {
                            var safeAddr = sAddr.Contains("://", StringComparison.Ordinal)
                                ? NetworkSnapshot.SanitizeDohTemplate(sAddr)
                                : sAddr;
                            dnsDetails.Add($"{sTag}={safeAddr}{(string.IsNullOrWhiteSpace(sDetour) ? string.Empty : $"({sDetour})")}");
                        }
                    }
                }

                var dnsFinal = dns.TryGetProperty("final", out var df) && df.ValueKind == JsonValueKind.String ? df.GetString() : "?";
                var dnsRules = dns.TryGetProperty("rules", out var dr) && dr.ValueKind == JsonValueKind.Array ? dr.GetArrayLength() : 0;
                text.AppendLine($"  DNS: серверы [{string.Join(", ", dnsServers)}], правил {dnsRules}, final={dnsFinal}");
                if (dnsDetails.Count > 0)
                    text.AppendLine($"  DNS-апстримы: {string.Join(", ", dnsDetails)}");
            }

            if (root.TryGetProperty("route", out var route) && route.ValueKind == JsonValueKind.Object)
            {
                var final = route.TryGetProperty("final", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : "?";
                var rulesCount = route.TryGetProperty("rules", out var r) && r.ValueKind == JsonValueKind.Array ? r.GetArrayLength() : 0;
                var autoDetect = route.TryGetProperty("auto_detect_interface", out var ad) && ad.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? (ad.GetBoolean() ? "да" : "нет")
                    : "?";
                var defResolver = route.TryGetProperty("default_domain_resolver", out var ddr) && ddr.ValueKind == JsonValueKind.String
                    ? ddr.GetString()
                    : null;

                string ruleSetSummary = string.Empty;
                if (route.TryGetProperty("rule_set", out var rsArr) && rsArr.ValueKind == JsonValueKind.Array && rsArr.GetArrayLength() > 0)
                {
                    int inlineCount = 0;
                    int localCount = 0;
                    foreach (var rs in rsArr.EnumerateArray())
                    {
                        if (rs.ValueKind != JsonValueKind.Object)
                            continue;
                        var rsType = rs.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                        if (string.Equals(rsType, "inline", StringComparison.OrdinalIgnoreCase))
                            inlineCount++;
                        else if (string.Equals(rsType, "local", StringComparison.OrdinalIgnoreCase))
                            localCount++;
                    }

                    var rsParts = new List<string>();
                    if (inlineCount > 0) rsParts.Add($"inline {inlineCount}");
                    if (localCount > 0) rsParts.Add($"local {localCount}");
                    ruleSetSummary = $", rule_set {rsArr.GetArrayLength()}"
                        + (rsParts.Count > 0 ? $" ({string.Join(", ", rsParts)})" : string.Empty);
                }

                text.AppendLine($"  Маршруты: правил {rulesCount}{ruleSetSummary}, final={final}, auto_detect_interface={autoDetect}"
                    + (defResolver is not null ? $", default_domain_resolver={defResolver}" : string.Empty));

                if (route.TryGetProperty("rules", out var rulesArr) && rulesArr.ValueKind == JsonValueKind.Array)
                {
                    var directProcs = new List<string>();
                    var proxyProcs = new List<string>();
                    foreach (var rule in rulesArr.EnumerateArray())
                    {
                        if (rule.ValueKind != JsonValueKind.Object)
                            continue;
                        if (!rule.TryGetProperty("outbound", out var ob) || ob.ValueKind != JsonValueKind.String)
                            continue;

                        var outbound = ob.GetString() ?? string.Empty;
                        bool isDirect = string.Equals(outbound, "direct", StringComparison.OrdinalIgnoreCase);
                        var targetList = isDirect ? directProcs : proxyProcs;

                        if (rule.TryGetProperty("process_name", out var pn) && pn.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var p in pn.EnumerateArray())
                            {
                                if (p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } name)
                                    targetList.Add(isDirect ? name : $"{name}→{outbound}");
                            }
                        }

                        if (rule.TryGetProperty("process_path_regex", out var pr) && pr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var p in pr.EnumerateArray())
                            {
                                if (p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } regex)
                                {
                                    var label = DnsDebugReport.ExtractProcessLabel(regex);
                                    if (label.Length > 0)
                                        targetList.Add(isDirect ? label : $"{label}→{outbound}");
                                }
                            }
                        }
                    }

                    if (directProcs.Count > 0)
                        text.AppendLine("  Процессы мимо TUN (direct): " + string.Join(", ", directProcs.Distinct(StringComparer.OrdinalIgnoreCase)));

                    if (proxyProcs.Count > 0)
                        text.AppendLine("  Процессы через VPN: " + string.Join(", ", proxyProcs.Distinct(StringComparer.OrdinalIgnoreCase)));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            text.AppendLine("  не прочитался: " + ex.GetBaseException().Message);
        }

        return text.ToString();
    }

    /// <summary>Порты, которые нужно проверить среди слушающих на машине (свои + типовые конфликтные).</summary>
    private static IReadOnlySet<int> CollectWatchPorts(AppSettings settings, string singBoxConfigPath, string? singBoxJson)
    {
        var ports = new HashSet<int>
        {
            TunnelStatus.DefaultClashPort,
            SingBoxOptions.DefaultHealthPort,
            LocalProxy.DefaultPort,
            TgWsProxy.DefaultPort,
            TgWsProxy.DefaultSocksPort,
            DnsCrypt.Port,
            settings.LocalProxyPort,
            settings.TelegramProxyPort,
            TgWsProxy.SocksPort(settings.TelegramProxySocksPort, settings.TelegramProxyPort),
            EnginePorts.CurrentClashPort(singBoxConfigPath),
            EnginePorts.CurrentHealthPort(singBoxConfigPath),
        };

        // Локальные выходы транспортных модов (например, SOCKS5 на 127.0.0.1:10818):
        // чтобы в network.txt сразу было видно, слушает ли процесс мода свой порт.
        foreach (var port in LocalOutboundPorts(singBoxConfigPath, singBoxJson))
            ports.Add(port);

        ports.RemoveWhere(p => p <= 0 || p > 65535);
        return ports;
    }

    private static IEnumerable<int> LocalOutboundPorts(string configPath, string? cachedJson)
    {
        if ((cachedJson ?? Read(configPath)) is not { Length: > 0 } json)
            yield break;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            yield break;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("outbounds", out var outbounds) || outbounds.ValueKind != JsonValueKind.Array)
                yield break;

            foreach (var node in outbounds.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object)
                    continue;

                if (!node.TryGetProperty("server", out var srv) || srv.ValueKind != JsonValueKind.String)
                    continue;

                var host = srv.GetString()?.Trim();
                if (!string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
                    && !string.Equals(host, "::1", StringComparison.Ordinal)
                    && !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (node.TryGetProperty("server_port", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int port))
                    yield return port;
            }
        }
    }

    /// <summary>Свои DNS-серверы пользователя без частных путей/токенов DoH.</summary>
    private static string? CustomDnsSummary(string path)
    {
        var list = CustomDns.Load(path);

        if (list.Count == 0)
            return null;

        var sb = new StringBuilder();
        sb.AppendLine($"Пользовательских DNS-серверов: {list.Count}");

        foreach (var provider in list)
        {
            sb.Append($"- {provider.Name}: {string.Join(", ", provider.Udp)}");

            if (!string.IsNullOrEmpty(provider.TlsName))
            {
                // Нестандартный путь DoH может содержать личный идентификатор (NextDNS, Control D) — скрываем.
                var dohPath = string.IsNullOrEmpty(provider.DohPath) || provider.DohPath == "/dns-query"
                    ? "/dns-query"
                    : "/<скрыт>";
                sb.Append($" · DoH {provider.TlsName}{dohPath}");
            }

            if (provider.Intermediary)
                sb.Append(" · посредник");

            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>Размер и начало SHA-256 — сверить с архивом выпуска.</summary>
    private static string Fingerprint(string? path)
    {
        try
        {
            if (path is null || !File.Exists(path))
                return "нет";

            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));

            return $"{new FileInfo(path).Length} байт, SHA-256 {hash[..16].ToLowerInvariant()}…";
        }
        catch (Exception ex)
        {
            return "не читается: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Сторож серверов и недавние выходы; <c>null</c> — нет ни того, ни другого.
    /// </summary>
    /// <remarks>
    /// В файлах только имена серверов, задержки и время — ни адресов, ни ключей.
    /// </remarks>
    private static string? Servers(string? root)
    {
        var health = ServerHealthCache.Load(At(root, ServerHealthCache.DefaultPath)).Entries.Values
            .OrderByDescending(h => h.CheckedAt)
            .ToList();

        var exits = ExitHistory.Read(At(root, ExitHistory.DefaultPath))
            .OrderByDescending(e => e.At)
            .ToList();

        if (health.Count == 0 && exits.Count == 0)
            return null;

        var text = new StringBuilder();

        text.AppendLine("Проверки серверов (сторож), свежие первыми; последние исходы — от старого к новому, + ответил, − нет");

        foreach (var h in health)
        {
            text.Append($"  {h.Tag}: {(h.Success ? $"ответил{(h.LatencyMs is { } ms ? $" за {ms:0} мс" : string.Empty)}" : "не ответил")}, "
                + $"{h.CheckedAt.ToLocalTime():dd.MM HH:mm:ss}; {string.Concat(h.Recent.Select(ok => ok ? '+' : '−'))}");

            if (h.Failures > 0)
                text.Append($"; промахов подряд {h.Failures}");

            // Flaky сторожа берёт и молчащие совсем — для отбора это одно,
            // а читающему «мигающий» у сервера без единого ответа соврёт.
            if (h.Flaky && h.Recent.Any(ok => ok))
                text.Append("; мигающий");

            if (h.RealityMlkem == true)
                text.Append("; ML-KEM");

            text.AppendLine();
        }

        if (health.Count == 0)
            text.AppendLine("  не проверялись");

        text.AppendLine();
        text.AppendLine("Недавние выходы туннеля, свежие первыми");

        foreach (var exit in exits)
            text.AppendLine($"  {exit.At.ToLocalTime():dd.MM HH:mm:ss}  {exit.Tag}");

        if (exits.Count == 0)
            text.AppendLine("  не записывались");

        return text.ToString();
    }

    /// <summary>
    /// Строки hosts с адресами и границы нашего блока — без пояснений Microsoft.
    /// </summary>
    public static string HostsExcerpt(string hosts)
    {
        var lines = hosts.Replace("\r", string.Empty).Split('\n');

        var kept = lines
            .Where(line => line.Trim().Length > 0)
            .Where(line => !line.TrimStart().StartsWith('#')
                || line.Contains(HostsEditor.BlockBegin, StringComparison.Ordinal)
                || line.Contains(HostsEditor.BlockEnd, StringComparison.Ordinal))
            .ToList();

        int pins = kept.Count(line => !line.TrimStart().StartsWith('#'));

        return $"Строк с адресами: {pins}. Блок NetZapret — между отметками {HostsEditor.BlockBegin} и {HostsEditor.BlockEnd}; "
            + $"«# {HostsEditor.DesyncMark}» — пин на адрес самого сервиса, десинк к нему применяется; "
            + $"«{HostsEditor.ViaMark}…» — каким посредником отдан адрес, у него автозамена о пине и спрашивает.\n\n"
            + string.Join('\n', kept) + "\n";
    }

    /// <summary>Самый свежий отчёт проверки блокировок; <c>null</c> — проверок не было.</summary>
    private static FileInfo? LatestBlockcheck(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
                return null;

            return new DirectoryInfo(folder)
                .GetFiles("blockcheck-*.txt")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Ссылки подписок (<c>Url</c>) и отдельные ключи (<c>Keys</c>) из книги подписок.
    /// </summary>
    /// <remarks>
    /// Книгу ведёт окно, и её класс живёт там же; nz его не видит. Поэтому
    /// разбирается сам файл, не завися от формата записей: любое поле Url
    /// и строковые записи в Keys — секреты, которые надо спрятать. Разделены,
    /// чтобы ключи не попадали в число подписок и в SubscriptionDigest.
    /// </remarks>
    private static (List<string> Urls, List<string> Keys) BookSecrets(string path)
    {
        var urls = new List<string>();
        var keys = new List<string>();

        if (Read(path) is not { } json)
            return (urls, keys);

        try
        {
            using var document = JsonDocument.Parse(json);
            Collect(document.RootElement);
        }
        catch (JsonException)
        {
            // Битая книга — прятать из неё нечего, но и падать незачем.
        }

        return (urls, keys);

        void Collect(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        if (property.Name.Equals("Url", StringComparison.OrdinalIgnoreCase)
                            && property.Value.ValueKind == JsonValueKind.String
                            && property.Value.GetString() is { Length: > 0 } url)
                        {
                            urls.Add(url);
                        }
                        else if (property.Name.Equals("Keys", StringComparison.OrdinalIgnoreCase)
                            && property.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in property.Value.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } key)
                                    keys.Add(key);
                            }
                        }
                        else
                        {
                            Collect(property.Value);
                        }
                    }

                    break;

                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                        Collect(item);

                    break;
            }
        }
    }

    /// <summary>Путь от корня установки; без корня — от рабочего каталога, как у окна.</summary>
    private static string At(string? root, string relative) =>
        string.IsNullOrEmpty(root) ? relative : Path.Combine(root, relative);

    /// <summary>Сколько журналов проверок серверов брать — свежие первыми.</summary>
    private const int ProbeLogLimit = 10;

    /// <summary>Журналы неудачных проверок серверов, свежие первыми.</summary>
    internal static IReadOnlyList<FileInfo> ProbeLogs(string directory) =>
        PatternLogs(directory, "probe-*.log");

    /// <summary>Файлы журналов по маске, свежие первыми, не больше <see cref="ProbeLogLimit"/>.</summary>
    internal static IReadOnlyList<FileInfo> PatternLogs(string directory, string pattern)
    {
        try
        {
            return Directory.Exists(directory)
                ? new DirectoryInfo(directory).GetFiles(pattern)
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(ProbeLogLimit)
                    .ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static void AddLog(List<(string, string)> parts, string name, string path)
    {
        if (Read(path) is { } text)
            parts.Add((name, ExcerptForLog(text, HeadLines, LaunchLines, TailLines)));
    }

    private static void AddFile(List<(string, string)> parts, string name, string path)
    {
        if (Read(path) is { } text)
            parts.Add((name, text));
    }

    /// <summary>Читает, не мешая писателю: журналы открыты движками на запись.</summary>
    private static string? Read(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            return reader.ReadToEnd();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Выдержка для длинного журнала: начало файла, старт последнего запуска и хвост.
    /// </summary>
    /// <remarks>
    /// <see cref="RollingLog"/> сменяет файл по 4 МБ, а не по запуску: за несколько дней
    /// первые <paramref name="head"/> строк описывают старый запуск, а старт текущей сессии
    /// (с первой ошибкой именно этого запуска) выпадает в середину между началом и хвостом.
    /// </remarks>
    public static string ExcerptForLog(string text, int head, int launch, int tail)
    {
        var lines = text.Split('\n');

        if (lines.Length <= head + tail)
            return text;

        int tailStart = lines.Length - tail;
        int launchStart = FindLastLaunchStart(lines, head, tailStart);

        if (launchStart < 0 || launch <= 0)
        {
            return string.Join('\n', lines.Take(head))
                + $"\n\n… пропущено строк: {lines.Length - head - tail} …\n\n"
                + string.Join('\n', lines.Skip(tailStart));
        }

        int launchEnd = Math.Min(launchStart + launch, tailStart);
        var result = new StringBuilder();

        result.Append(string.Join('\n', lines.Take(head)));

        if (launchStart > head)
            result.Append($"\n\n… пропущено строк: {launchStart - head} …\n\n");
        else
            result.Append('\n');

        result.Append(string.Join('\n', lines.Skip(launchStart).Take(launchEnd - launchStart)));

        if (tailStart > launchEnd)
            result.Append($"\n\n… пропущено строк: {tailStart - launchEnd} …\n\n");
        else
            result.Append('\n');

        result.Append(string.Join('\n', lines.Skip(tailStart)));

        return result.ToString();
    }

    /// <summary>
    /// Ищет начало последнего запуска службы в вырезаемой середине журнала;
    /// <c>-1</c> — отметок в этом промежутке нет.
    /// </summary>
    private static int FindLastLaunchStart(string[] lines, int minIndex, int exclusiveMaxIndex)
    {
        for (int i = exclusiveMaxIndex - 1; i >= minIndex; i--)
        {
            var line = lines[i];

            if (line.Contains(SupervisedService.LaunchMarker, StringComparison.Ordinal)
                || line.Contains("супервизор запущен, PID ", StringComparison.Ordinal)
                || line.Contains("sing-box started", StringComparison.Ordinal))
            {
                return i;
            }
        }

        // Запасной признак для старых журналов winws2 до отметки LaunchMarker:
        // «windivert initialized» стоит в конце загрузки списков, берём немного строк перед ним.
        for (int i = exclusiveMaxIndex - 1; i >= minIndex; i--)
        {
            if (lines[i].Contains("windivert initialized", StringComparison.OrdinalIgnoreCase))
                return Math.Max(minIndex, i - 25);
        }

        return -1;
    }

    private static string BuildVoiceReport(string? root, bool machine)
    {
        var text = new StringBuilder(Core.Services.DiscordVoiceLearn.Report(root: root).Text);

        if (!machine)
            return text.ToString();

        text.AppendLine();

        try
        {
            var latest = Core.Services.DiscordVoiceLearn.LatestEndpoint();
            var probe = Proxy.DiscordVoiceProbe
                .RunAsync(latest?.Address, latest?.Port ?? 0)
                .GetAwaiter()
                .GetResult();
            text.Append(probe.Format());
        }
        catch (Exception ex)
        {
            text.AppendLine("Живая проба голоса Discord: не собралась (" + ex.GetBaseException().Message + ")");
        }

        return text.ToString();
    }

    private static string BuildGitHubReport(AppSettings settings, SupervisorState? state, string? root)
    {
        var routeSummary = DescribeGitHubRoutes(settings, root);

        System.Net.IWebProxy? tunnelProxy = null;
        if (settings.NeedsProxy && settings.HasTunnelExit && state?.IsSupervisorAlive() == true)
        {
            try
            {
                var configPath = At(root, EngineKeys.DefaultConfigPath);
                tunnelProxy = EngineKeys.Current(configPath)
                    ?.Proxy(EnginePorts.CurrentHealthPort(configPath));
            }
            catch (Exception)
            {
                tunnelProxy = null;
            }
        }

        var probe = Task.Run(() => GitHubProbe.RunAsync(tunnelProxy)).GetAwaiter().GetResult();
        return probe.Format(routeSummary);
    }

    internal static string DescribeGitHubRoutes(AppSettings settings, string? root)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Маршрут по правилам NetZapret");

        Core.Rules.RuleEngine? engine = null;
        try
        {
            var baseRules = At(root, settings.RulesPath);
            if (!string.IsNullOrWhiteSpace(baseRules) && File.Exists(baseRules))
            {
                var effectiveSettings = string.Equals(baseRules, settings.RulesPath, StringComparison.OrdinalIgnoreCase)
                    ? settings
                    : settings with { RulesPath = baseRules };
                var mode = settings.Engines.Mode;
                var userPath = At(root, AppPaths.ConfigPath("rules.user.yaml"));
                var loaded = Core.Rules.RuleSetLoader.LoadFor(effectiveSettings, mode, userPath: userPath);
                var ruleSet = loaded.RuleSet with { Operating = mode };
                var zapretRoot = NetZapret.Zapret.ZapretPaths.Discover()?.Root;
                if (!string.IsNullOrEmpty(root))
                    NetZapret.Zapret.RuleSetExpander.Expand(ruleSet, root);
                NetZapret.Zapret.RuleSetExpander.Expand(ruleSet, zapretRoot);
                engine = new Core.Rules.RuleEngine(ruleSet);
            }
        }
        catch (Exception)
        {
            engine = null;
        }

        IReadOnlyDictionary<string, List<System.Net.IPAddress>> hosts = new Dictionary<string, List<System.Net.IPAddress>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            hosts = HostsFile.Read();
        }
        catch (Exception)
        {
        }

        string[] sampleHosts = ["github.com", "api.github.com", "raw.githubusercontent.com", "release-assets.githubusercontent.com"];
        foreach (var host in sampleHosts)
        {
            string routeText;
            if (engine is null)
            {
                routeText = "правила не разобрались";
            }
            else
            {
                var decision = engine.Evaluate(new Core.Connections.ConnectionEvent
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    Protocol = Core.Connections.ProtocolKind.Tcp,
                    Hostname = host,
                    RemotePort = 443,
                });

                var effectiveMode = settings.Engines.Effective(decision.Mode, tunnelUp: settings.TunnelCarriesRoutes);
                var recipe = decision.Rule?.Recipe;
                var modeWord = effectiveMode switch
                {
                    Core.Rules.RoutingMode.Proxy => "через VPN",
                    Core.Rules.RoutingMode.Desync => string.IsNullOrWhiteSpace(recipe)
                        ? "десинк"
                        : $"десинк (рецепт «{recipe}»)",
                    _ => "напрямую",
                };
                routeText = modeWord;
            }

            string pinNote = hosts.TryGetValue(host, out var pinned) && pinned.Count > 0
                ? $"; пин в hosts: {string.Join(", ", pinned)}"
                : string.Empty;

            sb.AppendLine($"  {host} → {routeText}{pinNote}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Читает хвост системного <c>C:\Windows\INF\setupapi.dev.log</c> (последние 2 МБ) и
    /// извлекает до 3 последних секций, относящихся к Wintun / NetZapret.
    /// </summary>
    private static string? CollectWintunSetupApiLog()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrWhiteSpace(winDir))
                return null;

            var logPath = Path.Combine(winDir, "INF", "setupapi.dev.log");
            if (!File.Exists(logPath))
                return null;

            const long maxReadBytes = 2 * 1024 * 1024;
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > maxReadBytes)
                stream.Seek(-maxReadBytes, SeekOrigin.End);

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var tail = reader.ReadToEnd();
            return ExtractWintunSetupApiSections(tail);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Извлекает последние <paramref name="maxSections"/> секций <c>setupapi.dev.log</c>
    /// (формат <c>>>>  […]</c> … <c><<<  [Exit status: …]</c>), упоминающих <c>wintun</c> или <c>netzapret</c>.
    /// </summary>
    public static string? ExtractWintunSetupApiSections(string content, int maxSections = 3, int maxChars = 16_000)
    {
        if (string.IsNullOrWhiteSpace(content) || maxSections <= 0 || maxChars <= 0)
            return null;

        var normalized = SanitizeControlChars(content).Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        var sections = new List<string>();
        StringBuilder? current = null;

        foreach (var line in lines)
        {
            if (line.StartsWith(">>>  [", StringComparison.Ordinal))
            {
                if (current is not null)
                    AddIfWintun(sections, current);

                current = new StringBuilder();
                current.AppendLine(line);
                continue;
            }

            if (current is null)
                continue;

            current.AppendLine(line);

            if (line.StartsWith("<<<  [Exit status:", StringComparison.Ordinal))
            {
                AddIfWintun(sections, current);
                current = null;
            }
        }

        if (current is not null)
            AddIfWintun(sections, current);

        if (sections.Count == 0)
            return null;

        var selected = sections.TakeLast(maxSections).ToList();
        var joined = new StringBuilder();
        joined.AppendLine($"Последние секции Wintun из setupapi.dev.log ({selected.Count} из {sections.Count} найденных в хвосте):");
        joined.AppendLine();

        foreach (var sec in selected)
        {
            joined.AppendLine(sec.TrimEnd());
            joined.AppendLine();
        }

        var result = joined.ToString().TrimEnd() + Environment.NewLine;
        if (result.Length > maxChars)
        {
            // Вычищаем секреты и %USERPROFILE% ДО обрезки, чтобы длинная строка без '\n'
            // не разрезала имя пользователя или ключ пополам.
            result = Redact(result, []);
            if (result.Length > maxChars)
            {
                int cut = result.Length - maxChars;
                int nl = result.IndexOf('\n', cut);
                result = nl >= 0 && nl + 1 < result.Length ? result[(nl + 1)..] : result[cut..];
            }
        }

        return result;

        static void AddIfWintun(List<string> list, StringBuilder sb)
        {
            var text = sb.ToString();
            if (text.Contains("wintun", StringComparison.OrdinalIgnoreCase)
                || text.Contains("netzapret", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(text);
            }
        }
    }

    /// <summary>
    /// Убирает нулевые и непечатаемые управляющие символы, а также битые суррогаты/U+FFFD
    /// из хвоста <c>setupapi.dev.log</c> (например, при чтении незавершённой записи Windows
    /// в конец файла — отчёт NZ-6AB1F0, 20.12), оставляя переводы строк и табуляцию.
    /// </summary>
    private static string SanitizeControlChars(string text)
    {
        bool needsClean = false;
        foreach (var ch in text)
        {
            if (IsJunkLogChar(ch))
            {
                needsClean = true;
                break;
            }
        }

        if (!needsClean)
            return text;

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (!IsJunkLogChar(ch))
                sb.Append(ch);
        }

        return sb.ToString();
    }

    private static bool IsJunkLogChar(char ch) =>
        ch == '\uFFFD'
        || (char.IsControl(ch) && ch is not ('\r' or '\n' or '\t'));

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    private static readonly Regex Ansi = new(
        @"\x1B\[[0-9;]*[A-Za-z]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Прочие ссылки (в том числе с JSON-экранированными слэшами <c>\/</c>): имя узла оставляем, путь и запрос нет (закрывающие скобки вокруг ссылки не съедаются).</summary>
    private static readonly Regex WebLink = new(
        @"\b(https?(?::\/\/|:\\/\\/)[^/\\\s)\]""'<>]+)(?:\\\/|[/?])[^\s)\]""'<>]*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>
    /// Адрес выхода из «Обстановки замера» проверки блокировок: мимо туннеля это
    /// домашний адрес человека. Страна и путь остаются — по ним и разбирают.
    /// </summary>
    private static readonly Regex ExitAddress = new(
        @"(Выход: )(?:\d{1,3}(?:\.\d{1,3}){3}|[0-9a-fA-F]{0,4}(?::[0-9a-fA-F]{0,4}){2,7})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Общие публичные площадки, чьи имена нельзя заменять как приватную панель подписки.</summary>
    private static readonly HashSet<string> PublicSharedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost", "github.com", "raw.githubusercontent.com", "gist.githubusercontent.com",
        "objects.githubusercontent.com", "release-assets.githubusercontent.com", "api.github.com",
        "gitlab.com", "bitbucket.org", "cdn.jsdelivr.net", "fastly.jsdelivr.net", "unpkg.com",
        "pastebin.com", "paste.ee", "rentry.co", "t.me", "telegram.org",
        "dropbox.com", "dl.dropboxusercontent.com", "drive.google.com", "docs.google.com",
        "disk.yandex.ru", "cloud.mail.ru", "cloudflare.com", "google.com", "yandex.ru",
        "discord.com", "discordapp.com", "example.com", "example.org", "example.net",
    };

    /// <summary>
    /// Общие родительские зоны (хостинги, DDNS, RFC 2606): их поддомен (например <c>my-panel.workers.dev</c>
    /// или <c>sub2.example.org</c>) прячется целиком, но сама родительская зона (<c>workers.dev</c>,
    /// <c>example.org</c>) не скрывается, чтобы не ломать чужие домены и правила.
    /// </summary>
    private static readonly HashSet<string> SharedParentDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "example.com", "example.org", "example.net", "example.test",
        "github.com", "github.io", "githubusercontent.com", "gitlab.com", "gitlab.io",
        "jsdelivr.net", "workers.dev", "pages.dev", "r2.dev", "cloudflare.com",
        "vercel.app", "netlify.app", "herokuapp.com", "amazonaws.com", "cloudfront.net",
        "azurewebsites.net", "azureedge.net", "fastly.net", "akamaized.net", "b-cdn.net",
        "duckdns.org", "ddns.net", "no-ip.org", "hopto.org", "zapto.org", "ydns.eu",
        "google.com", "googleapis.com", "yandex.ru", "yandex.net", "mail.ru", "vk.com",
        "telegram.org", "discord.com", "discordapp.com", "dropbox.com",
        "local", "lan", "home.arpa", "localdomain", "internal",
    };

    /// <summary>Собирает известные секреты установки (ссылки подписок, ключи, Clash/health-in пароли, личные пути DoH и секрет прокси Telegram) для вычистки.</summary>
    public static IReadOnlyList<string> CollectKnownSecrets(string? root = null, IEnumerable<string?>? extra = null)
    {
        var settings = AppSettings.Load(At(root, AppSettings.DefaultPath));
        var (book, bookKeys) = BookSecrets(At(root, AppPaths.ConfigPath("subscriptions.json")));
        var singBoxJson = Read(At(root, EngineKeys.DefaultConfigPath));
        var customDns = CustomDns.Load(At(root, CustomDns.DefaultPath));
        var ticketTokens = Core.Notifications.NotificationStore.CollectSecretTokens(
            At(root, Core.Notifications.NotificationStore.DefaultTicketsPath));

        return BuildKnownSecrets(settings, book, bookKeys, singBoxJson, customDns, ticketTokens, extra);
    }

    private static List<string> BuildKnownSecrets(
        AppSettings settings,
        IEnumerable<string> bookUrls,
        IEnumerable<string> bookKeys,
        string? singBoxJson,
        IReadOnlyList<DnsProvider>? customDns,
        IReadOnlyList<string>? ticketTokens,
        IEnumerable<string?>? extra)
    {
        var raw = new List<string>();
        void Add(string? value, bool includeExotic = false)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;
            var trimmed = value.Trim();
            raw.Add(trimmed);

            // В JSON-логах и экранированных полях URL/секреты могут идти через \uXXXX (+, &, =) и \/.
            var jsonEncoded = JsonEncodedText.Encode(trimmed).ToString();
            if (!string.Equals(jsonEncoded, trimmed, StringComparison.Ordinal))
                raw.Add(jsonEncoded);

            if (trimmed.Contains('/'))
            {
                var escapedSlashes = trimmed.Replace("/", "\\/");
                raw.Add(escapedSlashes);
                var jsonEscapedSlashes = jsonEncoded.Replace("/", "\\/");
                if (!string.Equals(jsonEscapedSlashes, escapedSlashes, StringComparison.Ordinal))
                    raw.Add(jsonEscapedSlashes);
            }

            if (includeExotic)
            {
                var pct = Uri.EscapeDataString(trimmed);
                if (!string.Equals(pct, trimmed, StringComparison.OrdinalIgnoreCase))
                    raw.Add(pct);

                if (trimmed.Length >= 12)
                {
                    var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(trimmed));
                    var b64Unpadded = b64.TrimEnd('=');
                    raw.Add(b64Unpadded);
                    var b64Url = b64Unpadded.Replace('+', '-').Replace('/', '_');
                    if (!string.Equals(b64Url, b64Unpadded, StringComparison.Ordinal))
                        raw.Add(b64Url);
                }
            }
        }

        void AddUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return;
            var trimmed = url.Trim();
            Add(trimmed, includeExotic: true);
            // Обёртки вроде happ://add/https://... и kabosu://... — прячем и развёрнутую ссылку подписки.
            if (Subscriptions.SubscriptionClient.TryUnwrap(trimmed, out var parsedUri) && parsedUri is not null)
            {
                var unwrapped = parsedUri.OriginalString;
                if (!string.Equals(unwrapped, trimmed, StringComparison.Ordinal))
                    Add(unwrapped, includeExotic: true);
            }
        }

        if (extra is not null)
        {
            foreach (var item in extra)
                AddUrl(item);
        }

        AddUrl(settings.SubscriptionUrl);
        Add(settings.TelegramProxySecret, includeExotic: true);

        foreach (var url in bookUrls)
            AddUrl(url);
        foreach (var key in bookKeys)
            Add(key, includeExotic: true);

        foreach (var profile in settings.DnsProfiles)
        {
            var path = profile.Path?.Trim();
            if (!string.IsNullOrEmpty(path)
                && path.Length >= 6
                && !string.Equals(path, "/dns-query", StringComparison.OrdinalIgnoreCase))
            {
                Add(path);
            }
        }

        if (customDns is not null)
        {
            foreach (var provider in customDns)
            {
                var path = provider.DohPath?.Trim();
                if (!string.IsNullOrEmpty(path)
                    && path.Length >= 6
                    && !string.Equals(path, "/dns-query", StringComparison.OrdinalIgnoreCase))
                {
                    Add(path);
                }
            }
        }

        if (!string.IsNullOrEmpty(singBoxJson) && EngineKeys.Parse(singBoxJson) is { } engineKeys)
        {
            Add(engineKeys.ClashSecret, includeExotic: true);
            Add(engineKeys.Password, includeExotic: true);
        }

        if (ticketTokens is not null)
        {
            foreach (var token in ticketTokens)
                Add(token, includeExotic: true);
        }

        return raw.Distinct(StringComparer.Ordinal).ToList();
    }

    private sealed class ProfileVariants
    {
        public required string RawProfile { get; init; }
        public required string Forward { get; init; }
        public required string DoubleBack { get; init; }
        public required string QuadBack { get; init; }
        public required string? JsonBack { get; init; }
        public required string? JsonForward { get; init; }
        public required string? PctForward { get; init; }
        public required string? PctForwardEncodedColon { get; init; }
        public required string? PctBack { get; init; }
        public required string? Cygwin { get; init; }

        public static ProfileVariants Build(string profile)
        {
            var forward = profile.Replace('\\', '/');
            var doubleBack = profile.Replace("\\", "\\\\");
            var quadBack = profile.Replace("\\", "\\\\\\\\");
            var jsonBack = JsonEncodedText.Encode(profile).ToString();
            var jsonForward = JsonEncodedText.Encode(forward).ToString();
            var pctForward = PercentEncodeProfile(profile, '/', encodeDriveColon: false);
            var pctForwardColon = PercentEncodeProfile(profile, '/', encodeDriveColon: true);
            var pctBack = PercentEncodeProfile(profile, '\\', encodeDriveColon: false);

            string? cygwin = profile.Length >= 3 && profile[1] == ':'
                ? "/cygdrive/" + char.ToLowerInvariant(profile[0]) + profile[2..].Replace('\\', '/')
                : null;

            return new ProfileVariants
            {
                RawProfile = profile,
                Forward = forward,
                DoubleBack = doubleBack,
                QuadBack = quadBack,
                JsonBack = !string.Equals(jsonBack, doubleBack, StringComparison.OrdinalIgnoreCase) && !string.Equals(jsonBack, profile, StringComparison.OrdinalIgnoreCase) ? jsonBack : null,
                JsonForward = !string.Equals(jsonForward, forward, StringComparison.OrdinalIgnoreCase) ? jsonForward : null,
                PctForward = !string.Equals(pctForward, forward, StringComparison.OrdinalIgnoreCase) ? pctForward : null,
                PctForwardEncodedColon = !string.Equals(pctForwardColon, pctForward, StringComparison.OrdinalIgnoreCase) && !string.Equals(pctForwardColon, forward, StringComparison.OrdinalIgnoreCase) ? pctForwardColon : null,
                PctBack = !string.Equals(pctBack, profile, StringComparison.OrdinalIgnoreCase) ? pctBack : null,
                Cygwin = cygwin,
            };
        }
    }

    private static volatile ProfileVariants? _cachedProfileVariants;

    private static ProfileVariants? GetProfileVariants()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(profile))
            return null;

        var cached = _cachedProfileVariants;
        if (cached is not null && string.Equals(cached.RawProfile, profile, StringComparison.Ordinal))
            return cached;

        var built = ProfileVariants.Build(profile);
        _cachedProfileVariants = built;
        return built;
    }

    private static string PercentEncodeProfile(string profile, char separator, bool encodeDriveColon)
    {
        var parts = profile.Replace('\\', '/').Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            if (!encodeDriveColon && i == 0 && parts[i].Length == 2 && parts[i][1] == ':')
                continue;
            if (parts[i].Length > 0)
                parts[i] = Uri.EscapeDataString(parts[i]);
        }

        return string.Join(separator, parts);
    }

    /// <summary>
    /// Извлекает голые домены панелей подписок из списка секретов (для защиты <c>watch.log</c>
    /// и <c>watch-summary.txt</c>, где домен панели пишется без <c>https://</c> и пути).
    /// </summary>
    private static string[] ExtractPanelHosts(IReadOnlyList<string> secrets)
    {
        if (secrets.Count == 0)
            return [];

        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddHost(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;

            var clean = candidate.Trim().TrimEnd('.').ToLowerInvariant();
            if (clean.Length < 4 || !clean.Contains('.'))
                return;

            if (PublicSharedHosts.Contains(clean))
                return;

            // Не трогаем локальные/частные/публичные DNS-адреса.
            if (System.Net.IPAddress.TryParse(clean, out var ip))
            {
                if (Core.Rules.LocalNetworks.IsLocal(ip) || TunnelHealth.IsFakeIp(ip)
                    || clean is "1.1.1.1" or "1.0.0.1" or "8.8.8.8" or "8.8.4.4" or "9.9.9.9" or "77.88.8.8")
                {
                    return;
                }
            }

            hosts.Add(clean);
        }

        for (int i = 0; i < secrets.Count; i++)
        {
            var s = secrets[i];
            if (string.IsNullOrWhiteSpace(s) || !s.Contains("://", StringComparison.Ordinal))
                continue;

            if (!Subscriptions.SubscriptionClient.TryUnwrap(s.Trim(), out var unwrapped) || unwrapped is null)
                continue;

            var idnHost = unwrapped.IdnHost;
            var rawHost = unwrapped.Host;
            TryAddHost(idnHost);
            if (!string.Equals(rawHost, idnHost, StringComparison.OrdinalIgnoreCase))
                TryAddHost(rawHost);

            // watch-summary.txt сводит поддомены к сайту (WatchEntry.SiteOf): для приватных
            // панелей (не общих площадок вроде workers.dev / example.org) прячем и родительскую зону.
            var site = Core.Connections.WatchEntry.SiteOf(idnHost.Trim().TrimEnd('.').ToLowerInvariant());
            if (!string.IsNullOrEmpty(site)
                && !string.Equals(site, idnHost, StringComparison.OrdinalIgnoreCase)
                && !SharedParentDomains.Contains(site))
            {
                TryAddHost(site);
            }
        }

        if (hosts.Count == 0)
            return [];

        var list = hosts.ToArray();
        Array.Sort(list, static (a, b) => b.Length.CompareTo(a.Length));
        return list;
    }

    private sealed class PreparedRedactor
    {
        private readonly string[] _sortedSecrets;
        private readonly string[] _sortedSecretsUpper;
        private readonly string[] _panelHosts;
        private readonly string[] _panelHostsUpper;

        public PreparedRedactor(IReadOnlyList<string> secrets)
        {
            if (secrets.Count == 0)
            {
                _sortedSecrets = [];
                _sortedSecretsUpper = [];
                _panelHosts = [];
                _panelHostsUpper = [];
                return;
            }

            var list = new List<string>(secrets.Count);
            for (int i = 0; i < secrets.Count; i++)
            {
                if (!string.IsNullOrEmpty(secrets[i]))
                    list.Add(secrets[i]);
            }

            list.Sort(static (a, b) => b.Length.CompareTo(a.Length));
            _sortedSecrets = list.ToArray();
            _sortedSecretsUpper = Array.ConvertAll(_sortedSecrets, static s => s.ToUpperInvariant());
            _panelHosts = ExtractPanelHosts(_sortedSecrets);
            _panelHostsUpper = Array.ConvertAll(_panelHosts, static s => s.ToUpperInvariant());
        }

        public string Apply(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            var result = text.Contains('\x1B')
                ? ReplaceSafe(Ansi, text, string.Empty)
                : text;

            // OrdinalIgnoreCase — это посимвольное сравнение по ToUpperInvariant: одна верхняя копия
            // текста и векторный Ordinal-поиск отсекают отсутствующие секреты без медленного
            // регистронезависимого Replace по всему файлу на каждый секрет.
            string? upper = null;

            for (int i = 0; i < _sortedSecrets.Length; i++)
            {
                upper ??= result.ToUpperInvariant();
                if (!upper.Contains(_sortedSecretsUpper[i], StringComparison.Ordinal))
                    continue;

                result = result.Replace(_sortedSecrets[i], "<ссылка подписки скрыта>", StringComparison.OrdinalIgnoreCase);
                upper = null;
            }

            // Голые домены панелей подписок (например в watch.log / watch-summary.txt):
            // заменяем по границам имени хоста после полной замены URL подписки.
            for (int i = 0; i < _panelHosts.Length; i++)
            {
                upper ??= result.ToUpperInvariant();
                if (!upper.Contains(_panelHostsUpper[i], StringComparison.Ordinal))
                    continue;

                var replaced = ReplaceHostToken(result, _panelHosts[i], "<панель подписки скрыта>");
                if (!ReferenceEquals(replaced, result))
                {
                    result = replaced;
                    upper = null;
                }
            }

            // Ключи, ссылки прокси, секрет TG Proxy, UUID — те же правила, что при записи
            // журнала (LogSecrets): старые журналы и чужие файлы чистятся и здесь.
            result = LogSecrets.Scrub(result);

            if (result.Contains("://", StringComparison.Ordinal) || result.Contains(@":\/", StringComparison.Ordinal))
                result = ReplaceSafe(WebLink, result, "$1/…");

            if (result.Contains("Выход: ", StringComparison.Ordinal))
                result = ReplaceSafe(ExitAddress, result, "$1<адрес скрыт>");

            var pv = GetProfileVariants();
            if (pv is not null)
            {
                if (result.Contains("\\u", StringComparison.OrdinalIgnoreCase))
                {
                    if (pv.JsonBack is not null)
                        result = result.Replace(pv.JsonBack, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
                    if (pv.JsonForward is not null)
                        result = result.Replace(pv.JsonForward, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
                }

                if (result.Contains('%'))
                {
                    if (pv.PctForwardEncodedColon is not null)
                        result = result.Replace(pv.PctForwardEncodedColon, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
                    if (pv.PctForward is not null)
                        result = result.Replace(pv.PctForward, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
                    if (pv.PctBack is not null)
                        result = result.Replace(pv.PctBack, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
                }

                if (result.Contains("\\\\", StringComparison.Ordinal))
                {
                    // Двойное экранирование в JSON (C:\\\\Users\\\\имя) и одинарное JSON (C:\\Users\\имя) до обычных слэшей.
                    result = result.Replace(pv.QuadBack, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
                    result = result.Replace(pv.DoubleBack, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
                }

                if (result.Contains('\\'))
                    result = result.Replace(pv.RawProfile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);

                if (pv.Cygwin is not null && result.Contains("/cygdrive/", StringComparison.OrdinalIgnoreCase))
                    result = result.Replace(pv.Cygwin, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);

                if (result.Contains('/'))
                    result = result.Replace(pv.Forward, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
            }

            return result;
        }
    }

    private static PreparedRedactor PrepareRedactor(IReadOnlyList<string> secrets) => new(secrets);

    private static string ReplaceSafe(Regex regex, string input, string replacement)
    {
        try
        {
            return regex.Replace(input, replacement);
        }
        catch (RegexMatchTimeoutException)
        {
            return input;
        }
    }

    private static string ReplaceHostToken(string text, string host, string replacement)
    {
        int found = text.IndexOf(host, StringComparison.OrdinalIgnoreCase);
        if (found < 0)
            return text;

        StringBuilder? sb = null;
        int copyFrom = 0;
        int searchFrom = found;

        while (searchFrom < text.Length)
        {
            int idx = searchFrom == found ? found : text.IndexOf(host, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                break;

            int end = idx + host.Length;
            bool leftOk = idx == 0 || !IsHostLabelChar(text[idx - 1]);
            bool rightOk = end == text.Length
                || (!IsHostLabelChar(text[end])
                    && !(text[end] == '.' && end + 1 < text.Length && IsHostLabelChar(text[end + 1])));

            if (leftOk && rightOk)
            {
                sb ??= new StringBuilder(text.Length);
                sb.Append(text, copyFrom, idx - copyFrom);
                sb.Append(replacement);
                copyFrom = end;
                searchFrom = end;
            }
            else
            {
                searchFrom = idx + 1;
            }

            found = -1;
        }

        if (sb is null)
            return text;

        sb.Append(text, copyFrom, text.Length - copyFrom);
        return sb.ToString();
    }

    private static bool IsHostLabelChar(char c) =>
        char.IsLetterOrDigit(c) || c is '-' or '_';

    public static string Redact(string text, IReadOnlyList<string> secrets) =>
        PrepareRedactor(secrets).Apply(text);

    private static AppSettings SanitizeSettingsForReport(AppSettings settings)
    {
        var profiles = settings.DnsProfiles.Count == 0
            ? settings.DnsProfiles
            : settings.DnsProfiles.Select(p =>
                string.IsNullOrWhiteSpace(p.Path) || string.Equals(p.Path.Trim(), "/dns-query", StringComparison.OrdinalIgnoreCase)
                    ? p
                    : p with { Path = "/<скрыт>" }).ToList();

        return settings with
        {
            SubscriptionUrl = null,
            TelegramProxySecret = null,
            DnsProfiles = profiles,
        };
    }
}

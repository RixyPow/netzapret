using System.IO.Compression;
using System.Text;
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

    /// <summary>Сколько строк журнала брать с начала и с конца.</summary>
    private const int HeadLines = 400;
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
        var settings = AppSettings.Load(At(root, AppSettings.DefaultPath));
        var state = SupervisorState.Load(At(root, SupervisorState.DefaultPath));

        var book = BookUrls(At(root, Path.Combine("config", "subscriptions.json")));

        // Последняя проверка блокировок: для разбора «не открывается» — первое,
        // что хочется увидеть (владелец 26.09 спросил, входит ли она). Одна,
        // самая свежая: прошлые описывают сеть, которой уже нет.
        var blockcheck = LatestBlockcheck(At(root, DefaultDirectory));

        // Замеры скорости (владелец 30.09: «есть ли последние результаты проверки
        // в отчёте?»). Адреса в них нет — история его не хранит.
        var speed = SpeedHistory.Load(At(root, SpeedHistory.DefaultPath));

        var hidden = (secrets ?? [])
            .Append(settings.SubscriptionUrl)
            .Concat(book)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var parts = new List<(string Name, string Text)>
        {
            // Имена файлов — латиницей. Русские в архиве у части распаковщиков
            // выходят кракозябрами — так показал unzip из Git 25.09. Отчёт уходит
            // к чужим людям с чужими распаковщиками.
            ("summary.txt", Summary(version, settings, state, book.Count, blockcheck, speed, when)
                + (machine ? Live(settings, state, root) : string.Empty)),

            // Ссылку из настроек убираем до сериализации, а не надеемся
            // на вычистку: поле ради того и названо.
            ("settings.json", JsonSerializer.Serialize(
                settings with { SubscriptionUrl = null },
                new JsonSerializerOptions { WriteIndented = true })),
        };

        // Что вокруг: чужие обходы, VPN-клиенты, адаптеры, DNS. Без этого
        // три отчёта подряд 28.09 кончались просьбой прислать вывод команд.
        if (machine)
        {
            var ours = (state?.Services ?? [])
                .Where(s => s.ProcessId is not null)
                .Select(s => s.ProcessId!.Value)
                .ToHashSet();

            parts.Add(("network.txt", NetworkSnapshot.Describe(ours)));

            // Проверки «Диагностики» — те же, что человек видит в окне. №18
            // (05.10): безопасный DNS Chrome и служба Flowseal были жёлтыми
            // у него на экране, а в отчёт не попадали — пересказывал словами.
            // Права не проверяются: отчёт собирает и nz без администратора.
            parts.Add(("doctor.txt", Section(() => Doctor.Describe(Doctor.Run(settings, elevation: false)))));

            // YouTube: зарубежные узлы видео свежим замером — то же, что nz youtube.
            // Жалобу «редкое не идёт, 4K тормозит» без него не разобрать: нужны
            // задержки до узлов, QUIC и кэш провайдера, а проверку блокировок
            // человек мог и не запускать. Около 20 с к сбору отчёта.
            parts.Add(("youtube.txt", Section(() => Youtube(settings))));

            // Голос Discord: что сторож дописал бы — тот же текст, что nz voice.
            parts.Add(("voice.txt", Section(() => Core.Services.DiscordVoiceLearn.Report(root: root).Text)));

            // hosts целиком решает, куда уходит имя и трогает ли его десинк.
            // №18: Instagram был прибит к адресам Meta, а узнали об этом
            // из вложения, которое человек догадался прислать сам.
            if (Read(HostsFile.DefaultPath) is { } hosts)
                parts.Add(("hosts.txt", HostsExcerpt(hosts)));

            // Особые маршруты (пин сервиса, пин посредника, TG Proxy) — запись
            // сверена с hosts: какой пин записан и стоит ли он на самом деле.
            parts.Add(("special-routes.txt", Section(() => RoutePins.Report(
                Core.Rules.UserRulesFile.Load(At(root, Path.Combine("config", "rules.user.yaml"))).Entries))));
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
        foreach (var log in new[] { "supervisor.log", "sing-box.log", "winws2.log", "tg-ws-proxy.log" })
        {
            AddLog(parts, log, At(root, Path.Combine("runtime", log)));
            AddLog(parts, Path.GetFileNameWithoutExtension(log) + ".1.log", At(root, Path.Combine("runtime", log + ".1")));
        }

        // Журналы неудачных проверок серверов: «не отвечает» на вкладке VPN
        // мерит отдельный sing-box, и его журнал в sing-box.log не попадает
        // (№40, 28.10: почему AmneziaWG молчит, по отчёту было не понять).
        // Удачные проверки свои журналы стирают; конфиги проб с ключами
        // (probe-*.json) не берутся.
        foreach (var probe in ProbeLogs(At(root, Path.Combine("runtime", "probe"))))
            AddLog(parts, "probe/" + probe.Name, probe.FullName);
        // Наблюдение (владелец 10.10: «и отдельно по программам, и отдельно
        // полностью журнал»). Сводка — всегда, и без журнала: «не включали»
        // тоже ответ, а пустое место читалось бы как «не попало в отчёт».
        // Журнал — целиком, не выдержкой: соединение ищут по времени жалобы,
        // и оно может быть в любом месте файла.
        var watch = At(root, ConnectionWatch.DefaultJournal);
        parts.Add(("watch-summary.txt", Core.Connections.WatchEntry.Summarize(
            (Read(watch + ".1") ?? string.Empty).Split('\n').Concat((Read(watch) ?? string.Empty).Split('\n'))
                .Select(l => l.TrimEnd('\r')))));
        AddFile(parts, "watch.1.log", watch + ".1");
        AddFile(parts, "watch.log", watch);

        // Автонастройка YouTube: замеры с таблицей узлов, решения, записи, «было → стало»,
        // откаты (YoutubeTuneLog, 14.11) — без него жалобу «после неё стало хуже» не разобрать.
        AddFile(parts, "youtube-tune.1.log", At(root, YoutubeTuneLog.DefaultPath + ".1"));
        AddFile(parts, "youtube-tune.log", At(root, YoutubeTuneLog.DefaultPath));

        AddFile(parts, "rules.user.yaml", At(root, Path.Combine("config", "rules.user.yaml")));
        AddFile(parts, "desync-exclude.txt", At(root, Path.Combine("runtime", "desync-exclude.txt")));
        AddFile(parts, "desync-keep.txt", At(root, Path.Combine("runtime", "desync-keep.txt")));

        // Журналы подмены: что robocopy не смог заменить и почему (жалоба 06.10).
        AddFile(parts, "update.log", At(root, Core.Updates.UpdateInstaller.LogFile));
        AddFile(parts, "update-failed.log", At(root, Core.Updates.UpdateInstaller.FailedLogFile));

        if (blockcheck is not null)
            AddFile(parts, blockcheck.Name, blockcheck.FullName);

        if (speed.Count > 0)
            parts.Add(("speed.txt", SpeedHistory.Describe(speed)));

        if (ModsSummary(root) is { } mods)
            parts.Add(("mods.txt", mods));

        var folder = directory ?? At(root, DefaultDirectory);
        Directory.CreateDirectory(folder);

        var path = Path.GetFullPath(Path.Combine(folder, $"netzapret-report-{when:yyyyMMdd-HHmmss}.zip"));

        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var (name, text) in parts)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);

                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(Redact(text, hidden));
            }
        }

        return new SupportReportResult(path, parts.Select(p => p.Name).ToList());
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
            var trust = state.TrustOf(mod.Id, mod.EntrySha256);
            bool enabled = state.IsEnabled(mod.Id);
            bool hashOk = state.IsHashTrusted(mod.Id, mod.EntrySha256);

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
                sb.Append($" | вид: контент{(string.IsNullOrEmpty(desc) ? string.Empty : $" ({desc})")} | включён: {(enabled ? "да" : "нет")}");
            }

            if (m?.RunInSupervisor == true)
                sb.Append(" | супервизор: да");

            if (mod.EntrySha256 is { Length: >= 12 } sha)
                sb.Append($" | sha256: {sha[..12]}…");

            if (mod.Problem is not null)
                sb.Append($" | ошибка: {mod.Problem}");

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string Summary(
        string version,
        AppSettings settings,
        SupervisorState? state,
        int subscriptions,
        FileInfo? blockcheck,
        IReadOnlyList<SpeedEntry> speed,
        DateTime when)
    {
        var text = new StringBuilder();

        text.AppendLine($"NetZapret {version}");
        text.AppendLine($"Снят: {when:dd.MM.yyyy HH:mm:ss}");
        text.AppendLine($"Windows: {Environment.OSVersion.Version}");
        text.AppendLine();
        text.AppendLine($"Режим: {settings.Engines.Describe()}");
        text.AppendLine($"Игнорировать исключения: {YesNo(settings.Engines.IgnoreExclusions)}");
        text.AppendLine($"Пресет: {settings.PresetName ?? "не выбран"}");
        text.AppendLine($"Перехват: {NetZapret.Zapret.PresetCapture.Word(settings.Capture)}; game filter: {YesNo(settings.GameFilter)}");
        text.AppendLine((settings.UseRouterDns ? $"DNS: роутер {settings.RouterDnsAddress}:53, UDP/LAN"
            : settings.DnsCryptActive is { } crypt ? $"DNS: {DnsCrypt.Describe(crypt).Title} (dnscrypt-proxy)"
            : $"DNS: {settings.DnsServer}, {DnsRoutes.Word(settings.DnsVia)}"
              + (settings.SpareDnsServer is { } spare && settings.DnsVia != DnsRoute.Tunnel ? $", запасной {spare}" : string.Empty))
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

                if (!string.IsNullOrWhiteSpace(service.LastError))
                    text.AppendLine($"    последняя ошибка: {service.LastError}");

                if (!string.IsNullOrWhiteSpace(service.Remark))
                    text.AppendLine($"    примечание: {service.Remark}");
            }
        }

        return text.ToString();
    }

    private static string YesNo(bool value) => value ? "да" : "нет";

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
    private static string Live(AppSettings settings, SupervisorState? state, string? root)
    {
        var text = new StringBuilder();

        text.AppendLine();
        text.AppendLine($"Установка: {Path.GetFullPath(At(root, "."))}");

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
                        : $"{server} ({TunnelStatus.StandingWord(server, automatic, settings.PreferredServer, remark)})";
                });

                text.AppendLine($"Выход сейчас: {exit.Trim()}");
            }

            if (state.EngineAnswersDns())
            {
                var dns = Section(() =>
                {
                    var config = System.Text.Json.Nodes.JsonNode.Parse(
                        File.ReadAllText(At(root, EngineKeys.DefaultConfigPath)));

                    var final = (string?)config?["dns"]?["final"] ?? "?";

                    return DnsPath.Describe(config?["dns"], final, string.Empty);
                });

                text.AppendLine($"DNS движка: {dns.Trim()}");
            }
        }

        var winws = NetZapret.Zapret.ZapretPaths.Discover()?.ExecutablePath;
        var singBox = Path.Combine(AppContext.BaseDirectory, "engines", "sing-box", "sing-box.exe");

        text.AppendLine($"winws2.exe: {Fingerprint(winws)}");
        text.AppendLine($"sing-box.exe: {Fingerprint(singBox)}");

        return text.ToString();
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
    /// Ссылки из книги подписок — все строки полей <c>Url</c>.
    /// </summary>
    /// <remarks>
    /// Книгу ведёт окно, и её класс живёт там же; nz его не видит. Поэтому
    /// разбирается сам файл, не завися от формата записей: любое поле Url
    /// на любой глубине — ссылка, которую надо спрятать.
    /// </remarks>
    private static List<string> BookUrls(string path)
    {
        var urls = new List<string>();

        if (Read(path) is not { } json)
            return urls;

        try
        {
            using var document = JsonDocument.Parse(json);
            Collect(document.RootElement);
        }
        catch (JsonException)
        {
            // Битая книга — прятать из неё нечего, но и падать незачем.
        }

        return urls;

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
    internal static IReadOnlyList<FileInfo> ProbeLogs(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? new DirectoryInfo(directory).GetFiles("probe-*.log")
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
            parts.Add((name, Excerpt(text, HeadLines, TailLines)));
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

    /// <summary>Начало и конец текста, с пометкой, сколько пропущено между.</summary>
    public static string Excerpt(string text, int head, int tail)
    {
        var lines = text.Split('\n');

        if (lines.Length <= head + tail)
            return text;

        return string.Join('\n', lines.Take(head))
            + $"\n\n… пропущено строк: {lines.Length - head - tail} …\n\n"
            + string.Join('\n', lines.Skip(lines.Length - tail));
    }

    private static readonly Regex Ansi = new(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);

    /// <summary>Прочие ссылки: имя узла оставляем — по нему и разбирают, — путь и запрос нет.</summary>
    private static readonly Regex WebLink = new(
        @"\b(https?://[^/\s""'<>]+)[/?][^\s""'<>]*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Адрес выхода из «Обстановки замера» проверки блокировок: мимо туннеля это
    /// домашний адрес человека. Страна и путь остаются — по ним и разбирают.
    /// </summary>
    /// <remarks>
    /// Найдено в отчёте владельца 06.10: проверка блокировок едет в архив
    /// с 26.09, и всё это время с ней ехал адрес, который NetworkSnapshot
    /// нарочно не пишет.
    /// </remarks>
    private static readonly Regex ExitAddress = new(
        @"(Выход: )(?:\d{1,3}(?:\.\d{1,3}){3}|[0-9a-fA-F]{0,4}(?::[0-9a-fA-F]{0,4}){2,7})",
        RegexOptions.Compiled);

    /// <summary>
    /// Вычищает из текста то, чего в отчёте быть не должно.
    /// </summary>
    /// <remarks>
    /// Порядок важен. Ссылки подписок — первыми и дословно: правило для
    /// прочих ссылок оставило бы от них имя панели, а это лишнее. Путь профиля
    /// Windows заменяется, потому что в нём имя учётной записи человека.
    /// </remarks>
    public static string Redact(string text, IReadOnlyList<string> secrets)
    {
        var result = Ansi.Replace(text, string.Empty);

        foreach (var secret in secrets.OrderByDescending(s => s.Length))
            result = result.Replace(secret, "<ссылка подписки скрыта>", StringComparison.OrdinalIgnoreCase);

        // Ключи, ссылки прокси, секрет TG Proxy, UUID — те же правила, что при записи
        // журнала (LogSecrets): старые журналы и чужие файлы чистятся и здесь.
        result = LogSecrets.Scrub(result);
        result = WebLink.Replace(result, "$1/…");
        result = ExitAddress.Replace(result, "$1<адрес скрыт>");

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!string.IsNullOrEmpty(profile))
        {
            result = result.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);

            // Движок под Cygwin пишет тот же путь по-своему:
            // /cygdrive/c/Users/имя — и имя в нём то же.
            var cygwin = "/cygdrive/" + char.ToLowerInvariant(profile[0]) + profile[2..].Replace('\\', '/');
            result = result.Replace(cygwin, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);

            // А родная сборка winws2 (с 07.10) — прямыми слэшами, C:/Users/имя:
            // так пути ей и передаются (WinwsCommandLine.Forward).
            result = result.Replace(profile.Replace('\\', '/'), "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }
}

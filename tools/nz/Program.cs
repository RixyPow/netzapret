using System.Text;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;

// Лёгкий инструмент для разбора неисправностей.
//
// Заведён 21.09 по замечанию владельца: «хочу, чтобы ты оставил себе все
// нужные инструменты, которые работают по тому же принципу, что и окно».
// Замечание точное, и диагноз в нём верный.
//
// Беда прежней консоли была не в том, что она существует, а в том, что
// у неё своя копия логики: BlockCheckCommand держит девятьсот строк
// собственных решений, MenuCommand — свою сборку конфига. Две копии
// одного расходятся, и 16.09 за вечер нашлись четыре расхождения,
// все в пользу консоли.
//
// Здесь своей логики нет ни строки, и это не аккуратность, а устройство:
// каждая команда сводится к вызову в ту же библиотеку, которой пользуется
// окно. Расходятся копии — а копии здесь нет.
//
// Мерка простая: понадобилось решение — решению место в библиотеке,
// где им воспользуется и окно. Появится здесь «if» о том, как чинить
// имя, — значит ошиблись местом.
//
// Прав администратора не просит намеренно. Окно их требует — ему ставить
// драйвер перехвата и поднимать TUN, — и потому «спросить состояние»
// через окно каждый раз дёргает UAC. Чтение файла состояния прав
// не требует вовсе, а диагностика, спрашивающая разрешения, не нужна
// никому.

Console.OutputEncoding = new UTF8Encoding(false);

// Корень установки — тем же поиском, что у окна: пути в настройках
// считаются от него, и nz из build\ иначе читала бы пустые настройки.
InstallRoot.MoveTo();

var command = args.FirstOrDefault()?.ToLowerInvariant();

return command switch
{
    "status" or "состояние" => Status(),
    "start" or "запуск" => await Engines(EngineVerb.Start, args.Skip(1).ToList()),
    "stop" or "остановка" => await Engines(EngineVerb.Stop, args.Skip(1).ToList()),
    "restart" or "перезапуск" => await Engines(EngineVerb.Restart, args.Skip(1).ToList()),
    "where" or "куда" => Where(string.Join(' ', args.Skip(1))),
    "dns" => await Dns(),
    "dns-mode" or "днс" => DnsMode(args.ElementAtOrDefault(1)),
    "routes" or "маршруты" => Routes(args.Skip(1).ToArray()),
    "catalog" or "каталог" => await Catalog(),
    "zapret-gui" => ZapretGui(args.ElementAtOrDefault(1)),
    "report" or "отчёт" => Report(),
    "check" or "проверить" => await CheckSite(args.Skip(1).ToList()),
    "fix" or "починить" => await Fix(string.Join(' ', args.Skip(1))),
    "voice" or "голос" => Voice(),
    "youtube" or "ютуб" => args.ElementAtOrDefault(1) is "tune" or "настроить"
        ? await YoutubeTune(args.Skip(2).ToList())
        : await Youtube(),
    "discord" or "дискорд" => args.ElementAtOrDefault(1) is "tune" or "настроить"
        ? await DiscordTuneCmd(args.Skip(2).ToList())
        : await DiscordCheck(),
    "doctor" or "диагностика" => DoctorCommand(),
    "watch" or "наблюдение" => await Watch(args.Skip(1).ToList()),
    null or "help" or "--help" or "-h" => Help(),
    _ => Unknown(command),
};

// Что сейчас поднято — теми же словами, какими судит окно.
//
// Иначе два ответа на вопрос «работает ли» разошлись бы, а именно
// на него отвечают первым делом, когда что-то сломалось.
int Status()
{
    var state = SupervisorState.Load(SupervisorState.DefaultPath);
    var settings = AppSettings.Load(AppSettings.DefaultPath);

    Console.WriteLine($"режим:   {settings.Engines.Describe()}");
    Console.WriteLine($"пресет:  {settings.PresetName ?? "не выбран"}");
    Console.WriteLine($"DNS:     {DnsModes.FormatCompact(settings)}");

    if (state is null)
    {
        Console.WriteLine("состояния нет — движки не поднимались");
        return 1;
    }

    Console.WriteLine($"надзор:  {(state.IsSupervisorAlive() ? "жив" : "не дожил")}");
    Console.WriteLine();

    foreach (var service in state.Services)
    {
        // Те же слова, что в окне и трее (EngineHealth.Status).
        var line = $"  {service.Name,-10} {EngineHealth.Status(service)}";

        if (service.RestartCount > 0)
            line += $", перезапусков {service.RestartCount}";

        Console.WriteLine(line);
    }

    // Через какой сервер туннель ходит прямо сейчас — у самого движка,
    // а не из настроек: они говорят «авто», а движок мог держаться другого.
    if (state.IsSupervisorAlive()
        && state.Services.Any(s => s.Name == "sing-box" && s.Health is ServiceHealth.Healthy or ServiceHealth.Degraded))
    {
        var (server, automatic) = NetZapret.Proxy.TunnelStatus.CurrentExitAsync(CancellationToken.None)
            .GetAwaiter().GetResult();

        // Закреплён ли сервер, знают только настройки: сторож ставит серверы
        // прямо в селектор и при автоподборе (TunnelStatus.Standing). Замену
        // выбранному серверу называет надзор.
        var remark = state.Services.First(s => s.Name == "sing-box").Remark;

        var word = NetZapret.Proxy.TunnelStatus.StandingWord(
            server, automatic, NetZapret.Proxy.TunnelStatus.EffectivePreferredExit(settings), remark);

        Console.WriteLine();
        Console.WriteLine(server is null
            ? "выход:   движок не ответил"
            : $"выход:   {server} ({word})");
    }

    Console.WriteLine();
    Console.WriteLine(EngineHealth.Running(state)
        ? "итог: движки подняты"
        : "итог: " + EngineHealth.Complaint(state));

    return EngineHealth.Running(state) ? 0 : 1;
}

// Запустить, погасить, перезапустить движки — просьбой к открытому окну.
//
// Прав у nz нет и не будет, а у окна они есть: оно делает то же, что его
// кнопка, и отвечает её же словами (EngineRequests). Здесь — только оставить
// просьбу и дождаться: ни сборки конфига, ни запуска процессов.
async Task<int> Engines(EngineVerb verb, List<string> options)
{
    bool wait = !options.Contains("--no-wait");

    var asked = await EngineRequests.SendAsync(
        verb,
        "nz",
        take: TimeSpan.FromSeconds(6),
        answer: TimeSpan.FromMinutes(3),
        taken: () => Console.WriteLine("окно приняло просьбу"),
        CancellationToken.None);

    if (!asked.Taken)
    {
        Console.Error.WriteLine("окно просьбу не забрало: NetZapret не открыт (и не в трее) либо собран до этой команды");
        return 2;
    }

    if (asked.Reply is null)
    {
        Console.Error.WriteLine("окно не ответило за три минуты — что с движками, скажет nz status");
        return 1;
    }

    Console.WriteLine(asked.Reply.Message.Trim());

    if (!asked.Reply.Ok)
        return 1;

    if (!wait)
        return 0;

    // Окно отвечает, когда надзор поднят; сами движки встают ещё до двадцати секунд.
    bool up = verb != EngineVerb.Stop;

    if (await EngineRequests.WaitAsync(up, TimeSpan.FromSeconds(up ? 90 : 20), CancellationToken.None))
    {
        Console.WriteLine(up ? "итог: движки подняты" : "итог: движки остановлены");
        return 0;
    }

    Console.WriteLine(up
        ? "итог: " + EngineHealth.Complaint(SupervisorState.Load(SupervisorState.DefaultPath))
        : "итог: надзор ещё жив");

    return 1;
}

// Куда пойдёт имя, программа или адрес — сейчас, а не по правилам.
//
// Правило говорит «через VPN», а при выключенном туннеле это напрямую;
// «десинк» при прибитом в hosts имени не трогается вовсе. Поэтому три
// факта врозь: что сказано в правилах, что из этого делают выключатели,
// и выведено ли имя из-под десинка. Сводить их здесь в один ответ
// значило бы завести своё решение — а решения у nz нет.
int Where(string target)
{
    target = target.Trim();

    if (target.Length == 0)
    {
        Console.Error.WriteLine("что проверить? nz where twitch.tv");
        return 2;
    }

    // Объяснение — в библиотеке (RouteWhy): тот же текст даёт «Почему так»
    // в меню строки «Наблюдения».
    Console.WriteLine($"{target}");
    Console.WriteLine();

    foreach (var line in RouteWhy.Explain(target))
        Console.WriteLine("  " + line);

    return 0;
}

// «Сайт не открывается»: пути по очереди, сработавший — в правила.
// Решение целиком в SiteFixer; здесь только вывод.
async Task<int> Fix(string target)
{
    using var stop = new CancellationTokenSource();
    ConsoleCancelEventHandler onCancel = (_, e) =>
    {
        e.Cancel = true;
        try { stop.Cancel(); }
        catch (ObjectDisposedException) { }
    };
    Console.CancelKeyPress += onCancel;

    try
    {
        var result = await NetZapret.Supervisor.SiteFixer.FixAsync(
            target, new SyncProgress(Console.WriteLine), stop.Token);

        foreach (var step in result.Steps)
            Console.WriteLine($"  {(step.Works ? "да " : "нет")}  {step.Path}: {step.Detail}");

        Console.WriteLine();
        Console.WriteLine(result.Summary);

        return result.Applied is null && result.Steps.All(s => !s.Works) ? 1 : 0;
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
        Console.WriteLine("отменено.");
        return 130;
    }
    finally
    {
        Console.CancelKeyPress -= onCancel;
    }
}

// Как движок спрашивает имена, и переключение — то же, что список на
// вкладке DNS: пишется DnsVia (авто, напрямую, туннель), применяется при следующем запуске
// движков. Перезапустить их nz не может — прав администратора он не просит.
int DnsMode(string? choice)
{
    var settings = AppSettings.Load(AppSettings.DefaultPath);

    if (choice is { Length: > 0 })
    {
        var parsedMode = DnsModes.Parse(choice.Replace('-', ' '));

        if (parsedMode is null)
        {
            Console.Error.WriteLine("nz dns-mode раздельный | напрямую | туннель");
            return 2;
        }

        if (settings.EffectiveDnsMode != parsedMode || settings.DnsMode != parsedMode)
        {
            settings = settings.WithDnsMode(parsedMode.Value);
            settings.Save(AppSettings.DefaultPath);
            Console.WriteLine("записано; применится при следующем запуске движков");
        }
        else
        {
            Console.WriteLine("и так стоит");
        }
    }

    Console.WriteLine($"в настройках: {DnsModes.FormatCompact(settings)} ({DnsModes.Word(settings.EffectiveDnsMode)})");

    // Что делает работающий движок — может отставать от настроек до перезапуска.
    var config = RouteWhy.EngineConfig();

    if (!EngineAnswersDns() || config is null)
    {
        Console.WriteLine("движок:       не поднят — имена разрешает Windows сама");
        return 0;
    }

    var final = (string?)config["dns"]?["final"] ?? "?";
    Console.WriteLine($"движок:       {NetZapret.Proxy.DnsPath.Describe(config["dns"], final, string.Empty)}");

    return 0;
}

// Отвечает ли на DNS наш движок — туннель или движок только ради DNS (03.10).
bool EngineAnswersDns() =>
    SupervisorState.Load(SupervisorState.DefaultPath)?.EngineAnswersDns() == true;

// Обзор резолверов: задержки, кто отвечает на самом деле, подмена.
// Сокеты привязаны к физическому адаптеру — меряется сеть провайдера,
// а не наш туннель. Своего решения здесь нет: всё в DnsSurvey.
async Task<int> Dns()
{
    Console.WriteLine($"{"провайдер",-14} {"DoH",9} {"DoT",9} {"UDP",11}  {"реальный UDP-резолвер",-40} подмена");

    var rows = await NetZapret.Proxy.DnsSurvey.SurveyAllAsync();

    foreach (var row in rows)
    {
        static string Ms(double? ms, string failure) =>
            ms is { } v ? $"{v:0.0}мс" : failure.Length > 0 ? failure : "—";

        var udp = Ms(row.UdpMs, row.UdpFailure);

        if (row.UdpMs is not null && row.UdpAnswered < row.Provider.Udp.Count)
            udp += $" {row.UdpAnswered}/{row.Provider.Udp.Count}";

        var real = row.RealResolver is null
            ? "—"
            : $"{row.RealResolver}→{row.RealNetwork ?? "?"}" + (row.Intercepted ? " (чужая сеть)" : string.Empty);

        var spoof = row.SpoofChecked == 0 ? "—" : $"{row.Spoofed}/{row.SpoofChecked}";

        Console.WriteLine($"{row.Provider.Name,-14} {Ms(row.DohMs, row.DohFailure),9} {Ms(row.DotMs, row.DotFailure),9} {udp,11}  {real,-40} {spoof}");
    }

    return 0;
}

// Голос Discord: адреса звука из журнала Discord против списка голоса —
// что сторож окна (DiscordVoiceWatch) дописал бы. Ничего не пишет: чтобы
// проверить без звонков и попросить запустить того, у кого голос не идёт.
// Тот же текст уходит в отчёт (voice.txt).
int Voice()
{
    var (text, found) = NetZapret.Core.Services.DiscordVoiceLearn.Report();

    Console.Write(text);

    return found ? 0 : 1;
}

// Наблюдение — тот же сеанс, что раздел «Наблюдение» окна (ConnectionWatch),
// и тот же журнал runtime\watch.log. Владелец 10.10: «добавь в nz наблюдение».
//
// Единственная команда nz, которой нужны права администратора: сессия ETW
// ядра без них не создаётся. Просить их nz не станет (см. начало файла) —
// запускать из терминала администратора.
async Task<int> Watch(List<string> options)
{
    int? seconds = null;
    string? process = null;
    bool routed = false, force = false, journal = true;

    for (int i = 0; i < options.Count; i++)
    {
        switch (options[i])
        {
            case "--seconds" when i + 1 < options.Count && int.TryParse(options[i + 1], out var s) && s is > 0 and <= 2_147_483:
                seconds = s;
                i++;
                break;
            case "--process" when i + 1 < options.Count:
                process = options[++i];
                break;
            case "--routed":
                routed = true;
                break;
            case "--force":
                force = true;
                break;
            case "--no-log":
                journal = false;
                break;
            default:
                Console.Error.WriteLine($"не знаю «{options[i]}». nz watch [--seconds N] [--process имя.exe] [--routed] [--no-log] [--force]");
                return 2;
        }
    }

    // Имя сессии одно на машину, и новая останавливает прежнюю: без вопроса
    // nz молча оборвала бы наблюдение в окне.
    if (!force && NetZapret.Etw.EtwConnectionSource.SessionExists())
    {
        Console.Error.WriteLine("сессия наблюдения уже есть: наблюдает окно или осталась от прерванного запуска.");
        Console.Error.WriteLine("nz watch --force заберёт её себе (наблюдение в окне остановится).");
        return 1;
    }

    using var stop = seconds is { } limit ? new CancellationTokenSource(TimeSpan.FromSeconds(limit)) : new CancellationTokenSource();

    // Ctrl+C — остановка, а не убийство: сессия ETW переживает процесс,
    // и брошенная останется в системе до перезагрузки.
    ConsoleCancelEventHandler onCancel = (_, e) =>
    {
        e.Cancel = true;
        try { stop.Cancel(); }
        catch (ObjectDisposedException) { }
    };

    Console.CancelKeyPress += onCancel;

    try
    {
        ConnectionWatch watch;

        try
        {
            watch = ConnectionWatch.Start(AppSettings.Load(AppSettings.DefaultPath), journal ? ConnectionWatch.DefaultJournal : null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("наблюдение не началось: " + ex.GetBaseException().Message);
            Console.Error.WriteLine("сессии ETW нужны права администратора — запустите nz из терминала администратора.");
            return 1;
        }

        int shown = 0;

        await using (watch)
        {
            Console.WriteLine($"смотрю: режим «{watch.Mode}», правил {watch.RuleCount}"
                + (journal ? $", журнал {ConnectionWatch.DefaultJournal}" : ", без журнала")
                + (seconds is null ? "; Ctrl+C — остановить" : $"; {seconds} с"));
            Console.WriteLine("«куда» — что сказали бы правила, а не что сделал движок");
            Console.WriteLine();

            await foreach (var entry in watch.ReadAsync(stop.Token))
            {
                if (routed && !entry.Routed)
                    continue;

                if (process is not null && !string.Equals(entry.Process, process, StringComparison.OrdinalIgnoreCase))
                    continue;

                shown++;
                Console.WriteLine($"{entry.Time.ToLocalTime():HH:mm:ss.fff}  {entry.ModeWord,-8}  {entry.Protocol}  {entry.Process,-24}  {entry.Endpoint,-40}  {entry.RuleShown}");
            }
        }

        Console.WriteLine();

        // Кончилось без Ctrl+C и без срока — сессию погасили снаружи: окно,
        // начиная наблюдение, забирает её себе (имя одно на машину).
        if (!stop.IsCancellationRequested)
            Console.WriteLine("наблюдение прервано снаружи: сессию забрало окно («Наблюдение» → «Начать») или остановила система");

        Console.WriteLine($"соединений {watch.Total}, показано {shown}, под правило {watch.Matched}, имён узнано {watch.NamesKnown}"
            + (watch.Dropped > 0 ? $", потеряно при переполнении {watch.Dropped}" : string.Empty));

        return 0;
    }
    finally
    {
        Console.CancelKeyPress -= onCancel;
    }
}

// Те же проверки, что раздел «Диагностика» окна и doctor.txt в отчёте.
// Права не проверяются: nz идёт без администратора намеренно.
int DoctorCommand()
{
    var sections = Doctor.Run(AppSettings.Load(AppSettings.DefaultPath), elevation: false);

    Console.Write(Doctor.Describe(sections));

    return sections.SelectMany(s => s.Lines).Any(l => l.Level == DoctorLevel.Bad) ? 1 : 0;
}

// Противоречия в своих маршрутах и пинах.
//
// Нужна затем, что 21.09 разбор «почему инста не грузится» занял час,
// и ответ всё это время лежал в том, что имя прибито в hosts и потому
// выведено из-под десинка. Тем же RouteClashes.FromRules, что и карточка
// на вкладке «Маршруты». До 30.09 читала файл книги маршрутов, которого
// программа сама не заводила, и отвечала «книги нет».
int Routes(IReadOnlyList<string> extraArgs)
{
    var action = extraArgs.FirstOrDefault()?.Trim().ToLowerInvariant();
    var settings = AppSettings.Load(AppSettings.DefaultPath);
    var file = UserRulesFile.Load();

    if (action is "fix" or "починить" or "--fix")
    {
        var (engineForFix, _) = NetZapret.Zapret.RuleSetExpander.LoadFor(settings);
        var result = RouteShadowing.FixOrder(file, engineForFix.RuleSet);

        if (result.MovedCount > 0)
        {
            file.Save();
            Console.WriteLine($"переставлено правил: {result.MovedCount} (перезапустите движки: nz restart)");
        }
        else
        {
            Console.WriteLine("переставлять нечего");
        }

        if (result.Cycles.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"ВЗАИМНЫХ ЦИКЛОВ СПИСКОВ: {result.Cycles.Count}");
            foreach (var cycle in result.Cycles)
                Console.WriteLine($"  #{cycle.ShadowedPosition} {cycle.ShadowedValue} <-> #{cycle.BlockerPosition} {cycle.BlockerValue}: {cycle.Reason}");
        }

        if (result.RemainingConflicts.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"ОСТАЛОСЬ НЕРАЗРЕШИМЫХ ПЕРЕКРЫТИЙ: {result.RemainingConflicts.Count}");
            foreach (var c in result.RemainingConflicts)
                Console.WriteLine($"  #{c.ShadowedPosition} {c.ShadowedValue}: {c.Reason}");
        }

        return result.Cycles.Count == 0 && result.RemainingConflicts.Count == 0 ? 0 : 1;
    }

    var rules = file.Entries;
    var pins = NetZapret.Proxy.HostsEditor.Pins().Keys.ToList();
    var clashes = RouteClashes.FromRules(rules, pins, openToDesync: NetZapret.Proxy.HostsEditor.DesyncPins());
    var (engine, _) = NetZapret.Zapret.RuleSetExpander.LoadFor(settings);
    var shadow = RouteShadowing.Analyze(engine.RuleSet, rules);

    Console.WriteLine($"своих маршрутов: {rules.Count(r => r.Enabled)}, пинов: {pins.Count}");

    if (clashes.Count == 0 && !shadow.HasConflicts && shadow.Cycles.Count == 0)
    {
        Console.WriteLine("противоречий и перекрытий нет");
        return 0;
    }

    if (clashes.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine($"ПРОТИВОРЕЧИЙ С ПИНАМИ: {clashes.Count}");

        foreach (var clash in clashes)
        {
            Console.WriteLine();
            Console.WriteLine($"  {clash.Name}");
            Console.WriteLine($"    {clash.Outcome}");
        }
    }

    if (shadow.Conflicts.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine($"ПЕРЕКРЫТИЙ ПРИОРИТЕТА: {shadow.Conflicts.Count}");

        foreach (var conflict in shadow.Conflicts)
        {
            Console.WriteLine();
            Console.WriteLine($"  #{conflict.ShadowedPosition} {conflict.ShadowedValue}");
            Console.WriteLine($"    {conflict.Reason}");
        }
    }

    if (shadow.Cycles.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine($"ВЗАИМНЫХ ЦИКЛОВ СПИСКОВ: {shadow.Cycles.Count}");

        foreach (var cycle in shadow.Cycles)
        {
            Console.WriteLine();
            Console.WriteLine($"  #{cycle.ShadowedPosition} {cycle.ShadowedValue} <-> #{cycle.BlockerPosition} {cycle.BlockerValue}");
            Console.WriteLine($"    {cycle.Reason}");
        }
    }

    if (shadow.CanAutoFix)
    {
        Console.WriteLine();
        Console.WriteLine("для автопочинки порядка выполните: nz routes fix");
    }

    return 1;
}

// Снимок рабочих записей каталога Zapret в config\catalog.zapret.yaml.
// Проверяет каждую запись живым запросом — минуты, а не секунды.
async Task<int> Catalog()
{
    // Из своей копии Zapret GUI, когда она рядом: снимок — с того же каталога,
    // что уезжает в архив, а не с установки, которая живёт своей жизнью.
    var copy = Path.GetFullPath(NetZapret.Zapret.ZapretGuiCopy.Folder);
    var zapret = NetZapret.Zapret.ZapretCatalog.Discover(Directory.Exists(copy) ? copy : null);

    if (zapret is null)
    {
        Console.Error.WriteLine("каталог Zapret не найден — снимать не с чего");
        return 1;
    }

    var records = zapret.AllRecords();
    Console.WriteLine($"записей в каталоге Zapret: {records.Count}; проверяю каждую…");

    using var cts = new CancellationTokenSource();
    ConsoleCancelEventHandler onCancel = (_, e) =>
    {
        e.Cancel = true;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    };
    Console.CancelKeyPress += onCancel;

    NetZapret.Proxy.CatalogSnapshotResult result;
    try
    {
        result = await NetZapret.Proxy.CatalogSnapshot.BuildAsync(
            records, new SyncProgress(Console.WriteLine), cts.Token);
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine("прервано пользователем.");
        return 130;
    }
    finally
    {
        Console.CancelKeyPress -= onCancel;
    }

    OwnCatalog.WriteSnapshot(
        OwnCatalog.SnapshotPath,
        result.Services,
        result.Intermediaries,
        NetZapret.Proxy.CatalogSnapshot.Header(result, DateTime.Now));

    Console.WriteLine();
    Console.WriteLine($"имён {result.Hosts}, рабочих {result.Working}; записей в снимке {result.Services.Count}, "
        + $"посредников {result.Intermediaries.Count}");
    Console.WriteLine($"записано: {Path.GetFullPath(OwnCatalog.SnapshotPath)}");

    return result.Working > 0 ? 0 : 1;
}

// Своя копия файлов Zapret GUI в vendor\zapret-gui. Без аргумента — только
// что изменилось бы; «take» — снять. Снимается по слову владельца, как и
// снимок каталога: обновлённый Zapret GUI не должен попадать в архив сам.
int ZapretGui(string? action)
{
    bool take = action is "take" or "взять";

    if (action is not null && !take)
        return Unknown("zapret-gui " + action);

    // Только из рабочей копии: копия — часть репозитория, а установка
    // программы её не держит.
    if (!File.Exists("NetZapret.sln"))
    {
        Console.Error.WriteLine("копия Zapret GUI живёт в рабочей копии — запускайте nz из неё");
        return 1;
    }

    var install = NetZapret.Zapret.ZapretPaths.Installations
        .FirstOrDefault(p => Directory.Exists(Path.Combine(p, "lists")));

    if (install is null)
    {
        Console.Error.WriteLine("Zapret GUI не установлен — снимать не с чего");
        return 1;
    }

    var copy = Path.GetFullPath(NetZapret.Zapret.ZapretGuiCopy.Folder);

    Console.WriteLine($"установка: {install} — Zapret GUI {NetZapret.Zapret.ZapretGuiCopy.InstalledVersion(install) ?? "(версия не определилась)"}");
    Console.WriteLine($"копия:     {NetZapret.Zapret.ZapretGuiCopy.Folder} — {NetZapret.Zapret.ZapretGuiCopy.CopyVersion(copy) ?? "нет"}");
    Console.WriteLine();

    var diff = take
        ? NetZapret.Zapret.ZapretGuiCopy.Take(install, copy, DateTime.Now)
        : NetZapret.Zapret.ZapretGuiCopy.Compare(install, copy);

    if (diff.Same)
    {
        Console.WriteLine(take ? "копия и так совпадала с установкой; отметка о снятии обновлена" : "копия совпадает с установкой");
        return 0;
    }

    void List(string head, IEnumerable<string> lines)
    {
        var all = lines.ToList();

        if (all.Count == 0)
            return;

        Console.WriteLine($"{head} ({all.Count}):");

        foreach (var line in all)
            Console.WriteLine("  " + line);
    }

    List("новые", diff.Added);
    List("убраны", diff.Removed);
    List("изменены", diff.Changed.Select(c => c.Binary ? $"{c.Path} (двоичный)" : $"{c.Path} (+{c.LinesAdded} −{c.LinesRemoved})"));

    Console.WriteLine();
    Console.WriteLine(take
        ? "снято. Дальше: git diff vendor\\zapret-gui, сборка и проверка вживую"
        : "ничего не записано; снять — nz zapret-gui take");

    return 0;
}

// Тот же отчёт, что кнопка «Собрать» в «Диагностике»: сборка и вычистка — в библиотеке.
int Report()
{
    var version = typeof(SupportReport).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
        .FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "—";

    var result = SupportReport.Create(version + " (nz)", machine: true);

    Console.WriteLine($"записано: {result.Path}");
    Console.WriteLine($"внутри: {string.Join(", ", result.Files)}");

    return 0;
}

async Task<int> Youtube()
{
    Console.WriteLine($"узлов: {NetZapret.Proxy.VideoNodes.Hosts.Count}, каждый спрашивается по {NetZapret.Proxy.VideoNodes.Tries} раза по TCP и по QUIC…");

    var (report, why) = await VideoNodesRun.MeasureAsync(AppSettings.Load(AppSettings.DefaultPath), CancellationToken.None);

    if (report is null)
    {
        Console.WriteLine(why);
        return 1;
    }

    Console.WriteLine();

    foreach (var line in report.Details)
        Console.WriteLine(line);

    Console.WriteLine();
    Console.WriteLine(report.Summary is { } summary
        ? "зарубежные узлы видео YouTube " + summary
        : "судить не по чему: узлов с адресом слишком мало");

    // Тем же поиском, что итог проверки блокировок в окне: почерк, смысл и что делать.
    foreach (var finding in NetZapret.Proxy.Signatures.Find([], video: report))
    {
        Console.WriteLine();
        Console.WriteLine(finding.Signature.Meaning);
        Console.WriteLine();
        Console.WriteLine("что делать: " + finding.Signature.Remedy);
    }

    return report.Verdict is NetZapret.Proxy.VideoNodesVerdict.Lossy or NetZapret.Proxy.VideoNodesVerdict.Closed ? 1 : 0;
}

// Автонастройка YouTube (14.11): замер узлов → решение; с apply — запись, перезапуск
// движков, перезамер и откат, если стало хуже. С off — снять настройку.
async Task<int> YoutubeTune(List<string> options)
{
    if (options.Contains("off"))
    {
        var cur = AppSettings.Load(AppSettings.DefaultPath);
        if (!string.IsNullOrWhiteSpace(cur.Youtube?.AppliedServicePin))
        {
            var pinErr = VideoNodesRun.RollbackStoredServicePin(cur.Youtube.AppliedServicePin);
            if (pinErr is not null)
                Console.WriteLine("предупреждение: пин сервиса не снялся: " + pinErr);
        }

        VideoNodesRun.Save(null, who: "nz youtube tune off");
        Console.WriteLine("автонастройка YouTube снята — пресет как есть; перезапускаю движки…");
        return await Engines(EngineVerb.Restart, []);
    }

    var symptoms = YoutubeSymptoms.None;
    if (options.Contains("--site")) symptoms |= YoutubeSymptoms.SiteBroken;
    if (options.Contains("--thumbs")) symptoms |= YoutubeSymptoms.ThumbnailsBroken;
    if (options.Contains("--popular")) symptoms |= YoutubeSymptoms.PopularStall;
    if (options.Contains("--rare")) symptoms |= YoutubeSymptoms.RareOrSlow;
    if (options.Contains("--streams")) symptoms |= YoutubeSymptoms.StreamsFreeze;

    var settings = AppSettings.Load(AppSettings.DefaultPath);
    var progress = new SyncProgress(msg => Console.WriteLine("  " + msg));
    Console.WriteLine("замер YouTube (страница, превью, кэш и 10 узлов видео), ~20 с…");

    var (before, decision, why) = await VideoNodesRun.TuneAsync(settings, symptoms, progress, CancellationToken.None, "nz");

    if (decision is null)
    {
        Console.WriteLine(why ?? before?.Summary ?? "судить не по чему");
        return 1;
    }

    Console.WriteLine();

    foreach (var reason in decision.Reasons)
        Console.WriteLine("  " + reason);

    if (decision.Tune is not { } tune)
        return 1;

    Console.WriteLine();
    var ytSummaryParts = new List<string>();
    if (decision.RemoveForeignHosts.Count > 0)
        ytSummaryParts.Add($"убрать чужие hosts ({decision.RemoveForeignHosts.Count})");
    if (decision.RuleFixes.Count > 0)
        ytSummaryParts.Add($"исправить правила ({decision.RuleFixes.Count})");
    if (decision.ClearFakeSwaps.Count > 0)
        ytSummaryParts.Add($"сбросить подмены секций ({decision.ClearFakeSwaps.Count})");
    if (tune.Active)
        ytSummaryParts.Add(NetZapret.Zapret.YoutubeAddon.Describe(tune));
    if (decision.ServicePin is { Found: true } sp)
        ytSummaryParts.Add($"пин: «{sp.SolutionName}» ({sp.WorkingAddress})");
    Console.WriteLine("итог: " + (ytSummaryParts.Count == 0 ? "ничего не меняется" : string.Join("; ", ytSummaryParts)));

    if (!options.Contains("apply"))
    {
        Console.WriteLine("применить — nz youtube tune apply");
        return 0;
    }

    var previous = settings.Youtube;
    var info = VideoNodesRun.InspectPreset(settings);
    var appliedCleanup = TuneCleanupApplied.Empty;
    IReadOnlyList<AppliedServicePin> appliedPins = [];
    bool haveIpV6 = false;

    if (decision.RemoveForeignHosts.Count > 0 || decision.RuleFixes.Count > 0)
    {
        var cleanupRes = TuneCleanup.ApplyForeignHostsAndRules(decision.RemoveForeignHosts, decision.RuleFixes);
        if (!cleanupRes.Ok)
        {
            YoutubeTuneLog.Failed("не удалось убрать помехи: " + cleanupRes.Error, "nz");
            Console.WriteLine("не удалось убрать помехи: " + cleanupRes.Error);
            return 1;
        }

        appliedCleanup = cleanupRes.Applied;
    }

    if (decision.ServicePin is { Found: true } pin)
    {
        haveIpV6 = await NetZapret.Proxy.HostsEditor.HasIpV6Async(CancellationToken.None);
        var pinRes = VideoNodesRun.ApplyServicePin(pin, haveIpV6);
        if (!pinRes.Ok)
        {
            if (appliedCleanup.Any)
                TuneCleanup.RollbackForeignHostsAndRules(appliedCleanup);
            Console.WriteLine("не удалось записать пин сервиса: " + pinRes.Error);
            return 1;
        }

        appliedPins = pinRes.Applied;
    }

    _ = TuneCleanup.RemoveFakeSwaps(settings.FakeSwaps, decision.ClearFakeSwaps, out var ytExpectedSwaps);
    var ytCleanupSummary = (appliedCleanup with { RemovedFakeSwaps = ytExpectedSwaps }).Describe();
    var (_, ytRemovedSwaps) = VideoNodesRun.SaveWithRemovedSwaps(
        tune,
        who: "nz youtube tune apply",
        appliedPin: appliedPins.FirstOrDefault()?.SolutionId,
        clearFakeSwaps: decision.ClearFakeSwaps,
        cleanupSummary: ytCleanupSummary);
    appliedCleanup = appliedCleanup with { RemovedFakeSwaps = ytRemovedSwaps };

    if (appliedPins.Count == 0
        && !appliedCleanup.Any
        && NetZapret.Zapret.YoutubeAddon.SameLine(previous, tune, info.HasRecipe, info.HasQuicUpgrade))
    {
        Console.WriteLine("записано; в работе десинка ничего не меняется — движки не перезапускаю");
        return 0;
    }

    void RollbackYoutube(string who)
    {
        if (appliedPins.Count > 0)
        {
            var pinErr = VideoNodesRun.RollbackServicePin(appliedPins, haveIpV6);
            if (pinErr is not null)
                Console.WriteLine("предупреждение: пин сервиса не снялся — " + pinErr);
        }

        if (appliedCleanup.Any)
        {
            var cleanErr = TuneCleanup.RollbackForeignHostsAndRules(appliedCleanup);
            if (cleanErr is not null)
                Console.WriteLine("предупреждение: часть помех не вернулась — " + cleanErr);
        }

        VideoNodesRun.Save(
            previous,
            who: who,
            restoreFakeSwaps: appliedCleanup.RemovedFakeSwaps);
        if (appliedPins.Count > 0 || appliedCleanup.Any)
        {
            YoutubeTuneLog.RolledBack(
                previous,
                who,
                appliedPins.FirstOrDefault()?.SolutionId,
                appliedCleanup.Any ? appliedCleanup.Describe() : null);
        }
    }

    Console.WriteLine("записано; перезапускаю движки…");

    if (await Engines(EngineVerb.Restart, []) != 0)
        return 1;

    if (!await VideoNodesRun.WaitDesyncAsync(TimeSpan.FromSeconds(40), CancellationToken.None))
    {
        YoutubeTuneLog.Failed("десинк не поднялся за 40 с после перезапуска — откатываю настройку", "nz");
        RollbackYoutube("nz, откат — десинк не поднялся");
        Console.WriteLine("десинк не поднялся за 40 с — возвращаю прежнее и перезапускаю движки…");
        await Engines(EngineVerb.Restart, []);
        return 1;
    }

    Console.WriteLine("перезамер, ~20 с…");
    var (after, _) = await VideoNodesRun.MeasureAsync(AppSettings.Load(AppSettings.DefaultPath), CancellationToken.None);

    if (after is null || before is null)
        return 1;

    var (worse, said) = VideoNodesRun.Compare(before, after);
    YoutubeTuneLog.Compared(after, said, worse, "nz");
    Console.WriteLine(said);

    if (!worse)
    {
        Console.WriteLine("стало не хуже — настройка остаётся");
        return 0;
    }

    RollbackYoutube("nz, откат после перезамера");
    Console.WriteLine("стало хуже — возвращаю прежнее и перезапускаю движки…");
    await Engines(EngineVerb.Restart, []);
    return 1;
}

async Task<int> DiscordCheck()
{
    Console.WriteLine("проверяю части Discord (обновления, сайт, шлюз, CDN/картинки TCP+QUIC, голос 443/2083/UDP)…");

    var (report, why) = await DiscordTuneRun.MeasureAsync(AppSettings.Load(AppSettings.DefaultPath), CancellationToken.None);
    if (report is null)
    {
        Console.WriteLine(why);
        return 1;
    }

    Console.WriteLine();
    foreach (var line in report.Details)
        Console.WriteLine("  " + line);

    Console.WriteLine();
    Console.WriteLine("итог: " + report.Totals);
    return 0;
}

async Task<int> DiscordTuneCmd(List<string> options)
{
    if (options.Contains("off"))
    {
        var cur = AppSettings.Load(AppSettings.DefaultPath);
        if (cur.Discord?.AppliedServicePins is { Count: > 0 } storedPins)
        {
            var pinErr = DiscordTuneRun.RollbackStoredServicePins(storedPins);
            if (pinErr is not null)
                Console.WriteLine("предупреждение: часть пинов сервиса не снялась: " + pinErr);
        }

        DiscordTuneRun.Save(null, who: "nz discord tune off");
        Console.WriteLine("автонастройка Discord снята — пресет как есть; перезапускаю движки…");
        return await Engines(EngineVerb.Restart, []);
    }

    var symptoms = DiscordSymptoms.None;
    if (options.Contains("--updates")) symptoms |= DiscordSymptoms.StartupOrUpdates;
    if (options.Contains("--chat")) symptoms |= DiscordSymptoms.ChatOrGateway;
    if (options.Contains("--media")) symptoms |= DiscordSymptoms.MediaOrImages;
    if (options.Contains("--voice")) symptoms |= DiscordSymptoms.VoiceConnect;
    if (options.Contains("--unstable")) symptoms |= DiscordSymptoms.VoiceUnstable;

    var settings = AppSettings.Load(AppSettings.DefaultPath);
    var progress = new SyncProgress(msg => Console.WriteLine(msg));
    var (before, decision, why) = await DiscordTuneRun.TuneAsync(settings, symptoms, progress, CancellationToken.None, "nz");

    if (before is not null)
    {
        Console.WriteLine();
        foreach (var line in before.Details)
            Console.WriteLine("  " + line);
    }

    if (decision is null)
    {
        Console.WriteLine(why ?? "судить не по чему");
        return 1;
    }

    Console.WriteLine();
    foreach (var reason in decision.Reasons)
        Console.WriteLine("  " + reason);

    if (decision.Tune is not { } tune)
        return 1;

    Console.WriteLine();
    var summaryParts = new List<string>();
    if (decision.RemoveForeignHosts.Count > 0)
        summaryParts.Add($"убрать чужие hosts ({decision.RemoveForeignHosts.Count})");
    if (decision.RuleFixes.Count > 0)
        summaryParts.Add($"исправить правила ({decision.RuleFixes.Count})");
    if (decision.ClearFakeSwaps.Count > 0)
        summaryParts.Add($"сбросить подмены секций ({decision.ClearFakeSwaps.Count})");
    if (tune.Active)
        summaryParts.Add(NetZapret.Zapret.DiscordAddon.Describe(tune));
    if (decision.SuggestCapturePreset)
        summaryParts.Add("перехват → «Как в пресете»");
    if (decision.NewVoiceSubnets.Count > 0)
        summaryParts.Add($"дописать подсети голоса ({decision.NewVoiceSubnets.Count})");
    if (decision.ServicePins.Count > 0)
        summaryParts.Add("пин: " + string.Join(", ", decision.ServicePins.Select(p => $"«{p.SolutionName}» ({p.WorkingAddress})")));
    Console.WriteLine("итог: " + (summaryParts.Count == 0 ? "ничего не меняется" : string.Join("; ", summaryParts)));

    if (!options.Contains("apply"))
    {
        Console.WriteLine("применить — nz discord tune apply");
        return 0;
    }

    var previous = settings.Discord;
    var previousCapture = settings.Capture;
    CaptureWidth? newCapture = decision.SuggestCapturePreset ? CaptureWidth.Preset : null;

    var appliedCleanup = TuneCleanupApplied.Empty;
    if (decision.RemoveForeignHosts.Count > 0 || decision.RuleFixes.Count > 0)
    {
        var cleanupRes = TuneCleanup.ApplyForeignHostsAndRules(decision.RemoveForeignHosts, decision.RuleFixes);
        if (!cleanupRes.Ok)
        {
            DiscordTuneLog.Failed("не удалось убрать помехи: " + cleanupRes.Error, "nz");
            Console.WriteLine("не удалось убрать помехи: " + cleanupRes.Error);
            return 1;
        }

        appliedCleanup = cleanupRes.Applied;
    }

    IReadOnlyList<AppliedServicePin> appliedPins = [];
    bool haveIpV6 = false;
    if (decision.ServicePins.Count > 0)
    {
        haveIpV6 = await NetZapret.Proxy.HostsEditor.HasIpV6Async(CancellationToken.None);
        var pinResult = DiscordTuneRun.ApplyServicePins(decision.ServicePins, haveIpV6);
        if (!pinResult.Ok)
        {
            if (appliedCleanup.Any)
                TuneCleanup.RollbackForeignHostsAndRules(appliedCleanup);
            DiscordTuneLog.Failed("пины сервиса не записались: " + pinResult.Error, "nz");
            Console.WriteLine("не удалось записать пин сервиса: " + pinResult.Error);
            return 1;
        }

        appliedPins = pinResult.Applied;
    }

    var (hasQuic, hasVoiceIp, _, _) = DiscordTuneRun.InspectPreset(settings);
    _ = TuneCleanup.RemoveFakeSwaps(settings.FakeSwaps, decision.ClearFakeSwaps, out var dsExpectedSwaps);
    var dsCleanupSummary = (appliedCleanup with { RemovedFakeSwaps = dsExpectedSwaps }).Describe();
    var (_, dsRemovedSwaps) = DiscordTuneRun.SaveWithRemovedSwaps(
        tune,
        newCapture,
        decision.NewVoiceSubnets,
        who: "nz discord tune apply",
        appliedServicePins: appliedPins.Select(p => p.SolutionId).ToList(),
        clearFakeSwaps: decision.ClearFakeSwaps,
        cleanupSummary: dsCleanupSummary);
    appliedCleanup = appliedCleanup with { RemovedFakeSwaps = dsRemovedSwaps };

    if (newCapture is null
        && decision.NewVoiceSubnets.Count == 0
        && appliedPins.Count == 0
        && !appliedCleanup.Any
        && NetZapret.Zapret.DiscordAddon.SameLine(previous, tune, hasQuic, hasVoiceIp))
    {
        Console.WriteLine("записано; в работе десинка ничего не меняется — движки не перезапускаю");
        return 0;
    }

    void RollbackDiscord(string who)
    {
        if (appliedPins.Count > 0)
        {
            var pinErr = DiscordTuneRun.RollbackServicePins(appliedPins, haveIpV6);
            if (pinErr is not null)
                Console.WriteLine("предупреждение: часть пинов сервиса не снялась — " + pinErr);
        }

        if (appliedCleanup.Any)
        {
            var cleanErr = TuneCleanup.RollbackForeignHostsAndRules(appliedCleanup);
            if (cleanErr is not null)
                Console.WriteLine("предупреждение: часть помех не вернулась — " + cleanErr);
        }

        DiscordTuneRun.Save(
            previous,
            newCapture is not null ? previousCapture : null,
            who: who,
            restoreFakeSwaps: appliedCleanup.RemovedFakeSwaps);
        if (appliedPins.Count > 0 || appliedCleanup.Any)
        {
            DiscordTuneLog.RolledBack(
                previous,
                who,
                appliedPins.Select(p => p.SolutionId).ToList(),
                appliedCleanup.Any ? appliedCleanup.Describe() : null);
        }
    }

    Console.WriteLine("записано; перезапускаю движки…");
    if (await Engines(EngineVerb.Restart, []) != 0)
        return 1;

    if (!await VideoNodesRun.WaitDesyncAsync(TimeSpan.FromSeconds(40), CancellationToken.None))
    {
        DiscordTuneLog.Failed("десинк не поднялся за 40 с после перезапуска — откатываю настройку", "nz");
        RollbackDiscord("nz, откат — десинк не поднялся");
        Console.WriteLine("десинк не поднялся за 40 с — возвращаю прежнее и перезапускаю движки…");
        await Engines(EngineVerb.Restart, []);
        return 1;
    }

    Console.WriteLine("перезамер частей Discord…");
    var (after, _) = await DiscordTuneRun.MeasureAsync(AppSettings.Load(AppSettings.DefaultPath), CancellationToken.None);
    if (after is null || before is null)
        return 1;

    var (worse, said) = DiscordTuneRun.Compare(before, after);
    DiscordTuneLog.Compared(after, said, worse, "nz");
    Console.WriteLine(said);

    if (!worse)
    {
        Console.WriteLine("стало не хуже — настройка остаётся");
        return 0;
    }

    RollbackDiscord("nz, откат после перезамера");
    Console.WriteLine("стало хуже — возвращаю прежнее и перезапускаю движки…");
    await Engines(EngineVerb.Restart, []);
    return 1;
}

async Task<int> CheckSite(List<string> arguments)
{
    bool flaky = arguments.RemoveAll(a => a is "--flaky" or "--3x") > 0;
    bool direct = arguments.RemoveAll(a => a is "--direct" or "--no-desync") > 0;
    var input = string.Join(' ', arguments).Trim();

    if (input.Length == 0)
    {
        Console.Error.WriteLine("Укажите имя сайта: nz check <сайт> [--flaky] [--direct]");
        return 2;
    }

    var host = SiteFixer.HostOf(input);
    if (host is null)
    {
        Console.Error.WriteLine($"Не понял адрес «{input}». Укажите домен, например youtube.com.");
        return 2;
    }

    var settings = AppSettings.Load(AppSettings.DefaultPath);
    var state = SupervisorState.Load(SupervisorState.DefaultPath);
    bool running = state is not null && state.IsSupervisorAlive();
    bool canProbeWithoutDesync = !direct && running && settings.NeedsDesync
        && state?.Services.FirstOrDefault(s => s.Name == "winws2") is { KeepsProbesOut: true };

    bool throughTunnel = false;
    if (!direct && running && settings.TunnelCarriesRoutes)
    {
        try
        {
            var (engine, _) = NetZapret.Zapret.RuleSetExpander.LoadFor(settings);
            throughTunnel = engine.Evaluate(NetZapret.Core.Connections.ConnectionEvent.Describe(host)).Mode == RoutingMode.Proxy;
        }
        catch (Exception)
        {
        }
    }

    var report = direct
        ? await NetZapret.Proxy.BlockCheck.ProbeAroundTunnelAsync(host, null, desync: false, CancellationToken.None)
        : flaky
            ? await NetZapret.Proxy.BlockCheck.CheckFlakyAsync(host, null, CancellationToken.None, throughTunnel, tries: 3, checkWithoutDesync: canProbeWithoutDesync)
            : await NetZapret.Proxy.BlockCheck.CheckAsync(host, null, CancellationToken.None, throughTunnel, session: null, checkWithoutDesync: canProbeWithoutDesync);

    Console.WriteLine($"сайт:    {report.Host}");
    Console.WriteLine($"режим:   {(direct ? "мимо десинка (порты пробы)" : report.Tunnelled ? "через VPN (TUN)" : running ? "с десинком / напрямую" : "движки остановлены")}");
    Console.WriteLine($"вердикт: {report.Describe()}"
        + (report.IsFlaky ? $" (через раз: {report.FlakyPassed} из {report.FlakyTries})" : report.FlakyTries is > 1 ? $" ({report.FlakyPassed} из {report.FlakyTries})" : string.Empty));
    Console.WriteLine($"стадии:  TCP={report.Tcp.Describe()}, TLS={report.DescribeTls()}, 80={report.Http.Describe()}, Данные={report.DescribeData()}");

    if (report.Addresses.Count > 0)
        Console.WriteLine($"адреса:  {string.Join(", ", report.Addresses)}" + (report.Answered is not null ? $" (ответил {report.Answered})" : string.Empty));
    if (report.TlsFailedAddresses.Count > 0)
        Console.WriteLine($"TLS упал на: {string.Join(", ", report.TlsFailedAddresses)}");
    if (report.WorksWithoutDesync)
        Console.WriteLine($"ВНИМАНИЕ: мимо десинка отвечает ({report.WithoutDesyncDetail ?? "конфликт секции пресета"})");
    if (report.Why is { Length: > 0 } why)
        Console.WriteLine($"причина: {why}");
    if (report.Actionable)
        Console.WriteLine($"совет:   {report.Remedy()}");

    return report.Kind == NetZapret.Proxy.BlockKind.None ? 0 : 1;
}

int Help()
{
    Console.WriteLine("nz — разбор неисправностей NetZapret.");
    Console.WriteLine();
    Console.WriteLine("  nz status    что сейчас поднято");
    Console.WriteLine("  nz start | stop | restart [--no-wait]");
    Console.WriteLine("               запустить, погасить, перезапустить движки — просьбой к открытому окну");
    Console.WriteLine("               (оно делает то же, что его кнопки); ждёт, пока движки поднимутся");
    Console.WriteLine("  nz doctor    те же проверки, что раздел «Диагностика» окна");
    Console.WriteLine("  nz where <имя|программа.exe|адрес>");
    Console.WriteLine("               куда пойдёт и через что разрешится имя: по правилам,");
    Console.WriteLine("               выключателям, hosts и конфигу работающего движка");
    Console.WriteLine("  nz routes [fix]");
    Console.WriteLine("               противоречия с пинами и перекрытия приоритета в своих маршрутах;");
    Console.WriteLine("               fix — автоматически поднять более специфичные правила выше общих");
    Console.WriteLine("  nz check <сайт> [--flaky] [--direct]");
    Console.WriteLine("               быстрая проверка одного сайта тем же BlockCheck, что окно;");
    Console.WriteLine("               --flaky (3× стабильность), --direct (мимо десинка, порты пробы)");
    Console.WriteLine("  nz fix <сайт>  не открывается: по симптому подбирает путь — напрямую,");
    Console.WriteLine("               десинк с рецептом, VPN — и записывает сработавший;");
    Console.WriteLine("               рецепты пробуются только из терминала администратора");
    Console.WriteLine("  nz dns       обзор DNS-провайдеров: что отвечает и что подменяется");
    Console.WriteLine("  nz voice     голос Discord: адреса звука из его журнала против списка голоса —");
    Console.WriteLine("               что сторож окна дописал бы; ничего не пишет");
    Console.WriteLine("  nz youtube   зарубежные узлы видео YouTube — с них идёт то, чего нет в кэше провайдера:");
    Console.WriteLine("               TCP и QUIC своим именем узла и чужими именами мимо обхода; до полуминуты");
    Console.WriteLine("  nz youtube tune [apply|off]");
    Console.WriteLine("               автонастройка YouTube по замеру: рецепт узлов, ширина окна, QUIC;");
    Console.WriteLine("               apply — записать, перезапустить движки, перемерить, откатить, если хуже");
    Console.WriteLine("  nz discord   замер частей Discord: обновления, сайт, шлюз, картинки (TCP+QUIC), голос");
    Console.WriteLine("  nz discord tune [apply|off] [--updates|--chat|--media|--voice|--unstable]");
    Console.WriteLine("               автонастройка Discord по симптомам и замеру; apply — применить и перемерить");
    Console.WriteLine("  nz watch [--seconds N] [--process имя.exe] [--routed] [--no-log] [--force]");
    Console.WriteLine("               наблюдение: соединения и правило к каждому, как раздел окна;");
    Console.WriteLine("               пишет runtime\\watch.log; нужен терминал администратора");
    Console.WriteLine("  nz dns-mode [раздельный|напрямую|туннель]");
    Console.WriteLine("               как движок спрашивает имена; с аргументом — переключить");
    Console.WriteLine("  nz catalog   снимок рабочих записей каталога Zapret");
    Console.WriteLine("               в config\\catalog.zapret.yaml; идёт несколько минут");
    Console.WriteLine("  nz zapret-gui [take]");
    Console.WriteLine("               своя копия файлов Zapret GUI (vendor\\zapret-gui): что изменилось");
    Console.WriteLine("               в установке; take — снять, только по слову владельца");
    Console.WriteLine("  nz report    отчёт для разбора архивом в reports\\: журналы, настройки, сеть,");
    Console.WriteLine("               диагностика, голос Discord, hosts, сторож серверов, наблюдение —");
    Console.WriteLine("               без ссылок подписок и ключей");
    Console.WriteLine();
    Console.WriteLine("Без открытого окна поднять и погасить движки можно самой программой:");
    Console.WriteLine("  NetZapret.exe --start");
    Console.WriteLine("  NetZapret.exe --stop");
    Console.WriteLine("Им нужны права администратора — ставится драйвер перехвата.");

    return 0;
}

int Unknown(string? said)
{
    Console.Error.WriteLine($"не знаю команды «{said}». Список: nz help");

    return 2;
}

/// <summary>Синхронный вывод шагов без очереди ThreadPool — не перемешивается с итогом в консоли.</summary>
file sealed class SyncProgress(Action<string> report) : IProgress<string>
{
    public void Report(string value) => report(value);
}

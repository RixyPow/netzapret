using System.Net;
using System.Security.Principal;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Diagnostics;
using NetZapret.Core.Ipc;
using NetZapret.Core.Mods;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>Насколько строка диагностики плоха.</summary>
public enum DoctorLevel
{
    Ok,

    /// <summary>Оговорка: работает, но может подвести.</summary>
    Warn,

    /// <summary>Поломка: с этим не работает.</summary>
    Bad,
}

/// <summary>Одна строка диагностики.</summary>
/// <param name="Open">
/// Что открыть кнопкой рядом со строкой (оснастку Windows); <c>null</c> — кнопки нет.
/// Открывает окно: библиотеке запускать оснастки незачем.
/// </param>
/// <param name="OfferReport">
/// Предлагать ли по этой красной поломке отправить отчёт разработчику (<see cref="ProblemDetector.FromDoctor"/>).
/// Для внешних/пользовательских проблем с готовой инструкцией (подменённый DNS провайдера,
/// чужой VPN/обход, отсутствие подписки, пустой свой список) ставится <c>false</c>.
/// </param>
public sealed record DoctorCheck(
    string Text,
    DoctorLevel Level,
    string? ActionLabel = null,
    string? Open = null,
    bool OfferReport = true);

/// <summary>Раздел диагностики.</summary>
public sealed record DoctorSection(string Title, IReadOnlyList<DoctorCheck> Lines);

/// <summary>
/// Диагностика: всё, от чего зависит работа, разом.
/// </summary>
/// <remarks>
/// <para>
/// Ценность в порядке: проверки идут от того, без чего не работает ничего,
/// к тому, что ломает частности, — и первая же красная строка обычно и есть
/// ответ.
/// </para>
/// <para>
/// До 06.10 проверки жили в окне (раздел «Диагностика»), и в отчёт для разбора
/// не попадали: человек видел жёлтые строки у себя, а в присланном архиве их
/// не было (№18 — безопасный DNS Chrome и служба Flowseal пересказаны словами).
/// Теперь один источник для окна, отчёта и <c>nz doctor</c>.
/// </para>
/// </remarks>
public static class Doctor
{
    /// <summary>Общий снимок для одного запуска <see cref="Run"/> — без повторного чтения диска и процессов.</summary>
    private sealed class DoctorContext
    {
        public string InstallDir { get; }
        public bool IncompleteInstall { get; }
        public SupervisorState? State { get; }
        public bool SupervisorAlive { get; }
        public HashSet<int> Ours { get; }
        public ZapretPaths? ZapretPaths { get; }
        public RuleEngine? ExpandedEngine { get; set; }
        public IReadOnlyList<string>? Resolvers { get; set; }
        public IReadOnlyList<string>? LoopbackResolvers { get; set; }

        public DoctorContext()
        {
            InstallDir = OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(AppPaths.ProgramDirectory)
                ? Path.GetFullPath(AppPaths.ProgramDirectory)
                : Path.GetFullPath(".");
            IncompleteInstall = !string.IsNullOrWhiteSpace(AppPaths.ConfigDirectory)
                ? !File.Exists(AppPaths.ConfigPath("rules.yaml"))
                : InstallRoot.IsIncomplete(InstallDir);
            State = SupervisorState.Load(SupervisorState.DefaultPath);
            SupervisorAlive = State is not null && State.IsSupervisorAlive();
            Ours = SupervisorAlive
                ? State!.Services
                    .Where(s => s.ProcessId is not null)
                    .Select(s => s.ProcessId!.Value)
                    .ToHashSet()
                : [];
            ZapretPaths = NetZapret.Zapret.ZapretPaths.Discover();
        }
    }

    /// <param name="elevation">
    /// Проверять ли права. Они описывают процесс, который спрашивает, а не систему:
    /// nz и отчёт из него идут без администратора, и строка «обычные права» в отчёте
    /// звала бы чинить исправную установку.
    /// </param>
    public static IReadOnlyList<DoctorSection> Run(AppSettings settings, bool elevation = true)
    {
        var context = new DoctorContext();
        var sections = new List<DoctorSection>();

        if (elevation)
            sections.Add(new("Права", Elevation()));

        sections.Add(new("Папка программы", Place(context.InstallDir, incompleteInstall: context.IncompleteInstall)));
        sections.Add(new("Движки", Engines(context.IncompleteInstall)));
        sections.Add(new("Десинк", Zapret(settings, context)));
        sections.Add(new("Правила", Rules(settings, context)));
        sections.Add(new("Конфиг туннеля", Proxy(settings)));
        sections.Add(new("Другие VPN-клиенты", OtherVpns(settings, context)));
        sections.Add(new("Имена и hosts", Names(settings, context)));
        sections.Add(new("Браузеры и сертификаты", Browsers()));
        sections.Add(new("Супервизор", Supervisor()));

        if (settings.TelegramProxy)
            sections.Add(new("Прокси Telegram", TelegramProxy(settings, state: context.State)));

        var mods = Mods();
        if (mods.Count > 0)
            sections.Add(new("Моды", mods));

        return sections;
    }

    /// <summary>
    /// Преобразует результат живой проверки физического канала (<see cref="NetworkWitness"/>)
    /// в раздел диагностики (вызывается отдельно от быстрого локального <see cref="Run"/>).
    /// </summary>
    public static DoctorSection NetworkFromWitness(NetworkWitnessReport witness)
    {
        var lines = new List<DoctorCheck>();

        if (witness.CaptivePortal.Detected)
        {
            lines.Add(UserBad(
                $"Сеть перехватывает запросы (captive portal): {witness.CaptivePortal.Detail}. "
                + "Откройте обычный HTTP-сайт в браузере, чтобы завершить вход в Wi-Fi или оплатить интернет."));
        }
        else
        {
            lines.Add(Ok("Перехвата на страницу входа или оплаты (captive portal) не обнаружено."));
        }

        if (witness.RussianWitnesses.Count > 0)
        {
            if (witness.LooksLikeProviderOutage)
            {
                var failed = string.Join(", ", witness.RussianWitnesses.Select(w => w.Host));
                lines.Add(UserBad(
                    $"Российские свидетели ({failed}) не ответили напрямую мимо обхода — похоже, лежит сам канал провайдера или роутер."));
            }
            else if (witness.RussianAliveCount < witness.RussianWitnesses.Count)
            {
                var okList = string.Join(", ", witness.RussianWitnesses.Where(w => w.Ok).Select(w => w.Host));
                var badList = string.Join(", ", witness.RussianWitnesses.Where(w => !w.Ok).Select(w => w.Host));
                lines.Add(Warn($"Канал провайдера нестабилен: ответили {okList}, но не ответили {badList}."));
            }
            else
            {
                var okList = string.Join(", ", witness.RussianWitnesses.Select(w => $"{w.Host} ({w.Elapsed.TotalMilliseconds:0} мс)"));
                lines.Add(Ok($"Канал провайдера жив (мимо обхода): {okList}."));
            }
        }

        return new DoctorSection("Канал провайдера", lines);
    }

    /// <summary>Живая проверка канала провайдера (captive portal и 3 российских свидетеля) мимо обхода.</summary>
    public static async Task<DoctorSection> CheckNetworkAsync(CancellationToken cancellationToken) =>
        NetworkFromWitness(await NetworkWitness.CheckAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>Итог одной строкой — тот, что окно пишет над списком.</summary>
    public static string Verdict(IReadOnlyList<DoctorSection> sections)
    {
        var lines = sections.SelectMany(s => s.Lines).ToList();
        int bad = lines.Count(l => l.Level == DoctorLevel.Bad);
        int warn = lines.Count(l => l.Level == DoctorLevel.Warn);

        return bad == 0 && warn == 0
            ? $"Всё на месте: проверок {lines.Count}, ни одной жалобы."
            : $"Проверок {lines.Count}: поломок {bad}, оговорок {warn}. "
              + "Красное чинить первым — остальное часто следствие.";
    }

    /// <summary>Текстом — для отчёта и nz.</summary>
    public static string Describe(IReadOnlyList<DoctorSection> sections)
    {
        var text = new StringBuilder();

        text.AppendLine(Verdict(sections));
        text.AppendLine();

        foreach (var section in sections)
        {
            text.AppendLine(section.Title);

            foreach (var line in section.Lines)
            {
                var mark = line.Level switch
                {
                    DoctorLevel.Bad => "ПОЛОМКА",
                    DoctorLevel.Warn => "оговорка",
                    _ => "ок",
                };

                text.AppendLine($"  [{mark}] {line.Text}");
            }

            text.AppendLine();
        }

        return text.ToString();
    }

    private static DoctorCheck Ok(string text) => new(text, DoctorLevel.Ok);

    private static DoctorCheck Warn(string text, string? action = null, string? open = null) =>
        new(text, DoctorLevel.Warn, action, open);

    private static DoctorCheck Bad(string text) => new(text, DoctorLevel.Bad);

    /// <summary>
    /// Красная поломка в настройках пользователя, сети провайдера или стороннем ПО:
    /// в «Диагностике» видна как поломка с готовой инструкцией, но не дёргает
    /// всплывающее предложение «Отправить отчёт разработчику?» (отчёты NZ-1940A1, NZ-55F16B, 10.12).
    /// </summary>
    private static DoctorCheck UserBad(string text) => new(text, DoctorLevel.Bad, OfferReport: false);

    internal static bool IsOwnListProblem(string problem) =>
        problem.Contains(OwnLists.Folder, StringComparison.OrdinalIgnoreCase)
        || problem.Contains(OwnLists.Folder.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<DoctorCheck> Elevation()
    {
        if (OperatingSystem.IsLinux())
        {
            var socketPath = DaemonProtocol.DefaultSocketPath;
            bool reachable = false;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var client = new DaemonIpcClient(socketPath);
                _ = Task.Run(() => client.PingAsync(TimeSpan.FromSeconds(2), cts.Token)).GetAwaiter().GetResult();
                reachable = true;
            }
            catch (Exception)
            {
            }

            return FormatLinuxElevation(Environment.IsPrivilegedProcess, reachable, socketPath);
        }

        bool elevated;
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        else
        {
            elevated = Environment.IsPrivilegedProcess;
        }

        return
        [
            elevated
                ? Ok("Администратор: доступны TUN, winws2 и наблюдение.")
                : UserBad("Обычные права. Окно должно запускаться от администратора — "
                    + "иначе не поставить драйвер перехвата и не поднять TUN."),
        ];
    }

    internal static IReadOnlyList<DoctorCheck> FormatLinuxElevation(bool isRoot, bool daemonReachable, string socketPath)
    {
        if (daemonReachable)
        {
            return
            [
                Ok($"Демон netzapretd отвечает по сокету {socketPath} — окно и nz работают без root."),
            ];
        }

        if (isRoot)
        {
            return
            [
                Ok("Запущено с правами root: доступны TUN, nfqws2 и nftables."),
            ];
        }

        return
        [
            UserBad($"Демон netzapretd не отвечает по сокету {socketPath}. "
                + "Запустите службу (sudo systemctl start netzapretd) и проверьте, что пользователь состоит в группе netzapret."),
        ];
    }

    /// <summary>
    /// Где лежит программа: облачная синхронизация держит её файлы (CloudFolder).
    /// </summary>
    /// <remarks>
    /// Оговорка, а не поломка: движки в такой папке поднимаются, но обновление
    /// может не заменить занятый файл, а журналы и списки, переписываемые каждую
    /// минуту, гоняются в облако. Папка — текущая: окно при запуске переходит
    /// в корень установки (InstallRoot.MoveTo), nz — тоже.
    /// </remarks>
    public static IReadOnlyList<DoctorCheck> Place(
        string root,
        Func<string, string?>? variable = null,
        bool? incompleteInstall = null)
    {
        var lines = new List<DoctorCheck>();

        // Один вынесенный NetZapret.exe без config\rules.yaml и engines\ (отчёт NZ-749961, 27.12):
        // показываем красной пользовательской проверкой без предложения отчёта разработчику.
        if (incompleteInstall == true)
            lines.Add(UserBad(InstallRoot.DescribeIncomplete(root)));

        // Запуск из временной папки распаковки обновления (runtime\update\files-...\NetZapret):
        // там нет config\ и подписок, а при следующем обновлении папку может вычистить установщик
        // (отчёт NZ-6AB1F0, 20.12).
        if (IsInsideUpdateTempFolder(root))
        {
            lines.Add(Warn($"Программа запущена из временной папки обновления: {root}. "
                + "В ней нет ваших настроек и подписок, а следующее обновление может её удалить. "
                + "Закройте NetZapret через трей и запускайте его из основной папки установки."));
        }

        if (CloudFolder.Of(root, variable) is { } cloud)
        {
            lines.Add(Warn($"Программа лежит в папке {cloud}: {root}. {cloud} синхронизирует и занимает её файлы — "
                + "обновление может не заменить занятый файл, а журналы и списки, которые движки "
                + "переписывают постоянно, уходят в облако. Перенесите папку NetZapret в обычное место, "
                + @"например C:\NetZapret: закройте программу через трей, перенесите папку целиком "
                + "и запускайте оттуда; автозапуск помнит прежний путь — выключите и включите его "
                + "снова на «Главной». «Рабочий стол» тоже бывает внутри OneDrive — если включено "
                + "его резервное копирование."));
        }

        return lines.Count > 0 ? lines : [Ok($"Не в облачной папке: {root}.")];
    }

    internal static bool IsInsideUpdateTempFolder(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return false;

        var normalized = root.Replace('/', '\\');
        return normalized.Contains(@"\runtime\update\", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(@"\runtime\update", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Прокси для Telegram Desktop — есть ли он, есть ли секрет, поднят ли.</summary>
    /// <param name="executable">Путь к прокси; <c>null</c> — рядом с программой. Для тестов.</param>
    /// <param name="state">Состояние надзора движков; <c>null</c> — прочитать. Для тестов.</param>
    /// <param name="kept">Состояние прокси, которого держит окно (<see cref="TgWsProxyKeeper"/>); <c>null</c> — прочитать. Для тестов.</param>
    public static IReadOnlyList<DoctorCheck> TelegramProxy(
        AppSettings settings, string? executable = null, SupervisorState? state = null, SupervisorState? kept = null)
    {
        var lines = new List<DoctorCheck>();
        var path = executable ?? TgWsProxy.Executable();

        if (!File.Exists(path))
        {
            lines.Add(Bad($"Прокси включён, но его нет в поставке: {path}. Telegram через него не подключится."));
            return lines;
        }

        if (!TgWsProxy.IsSecret(settings.TelegramProxySecret))
        {
            lines.Add(UserBad("У прокси нет секрета — выключите и включите его на вкладке «TG Proxy»."));
            return lines;
        }

        state ??= SupervisorState.Load(SupervisorState.DefaultPath);

        // «Всегда» (с 0.15.2): прокси держит само окно, своим файлом состояния,
        // а надзор движков его не поднимает. До 20.10 проверка смотрела только
        // в надзор и при работающем прокси писала «движки запущены без него —
        // перезапустите их» (у владельца: прокси слушал 127.0.0.1:1443, а
        // «Диагностика» и nz doctor звали перезапускать). Надзор, запущенный
        // до включения настройки, держит свой — он тоже в счёт.
        if (settings.TelegramProxyAlways)
        {
            kept ??= SupervisorState.Load(TgWsProxyKeeper.StatePath);

            var held = Held(kept) ?? Held(state);

            if (held is null)
            {
                lines.Add(Ok($"Включён на 127.0.0.1:{settings.TelegramProxyPort}, без движков: "
                    + "поднимается вместе с окном программы."));
                return lines;
            }

            lines.Add(Running(held, settings));
            return lines;
        }

        if (state is null || !state.IsSupervisorAlive())
        {
            lines.Add(Ok($"Включён на 127.0.0.1:{settings.TelegramProxyPort}; поднимется вместе с движками."));
            return lines;
        }

        var service = state.Services.FirstOrDefault(s => s.Name == TgWsProxyService.ServiceName);

        lines.Add(service is null
            ? Warn("Прокси включён, но движки запущены без него — перезапустите их.")
            : Running(service, settings));

        return lines;
    }

    /// <summary>
    /// Отвечает ли резолвер работающего движка — по замеру надзора (DnsLadder);
    /// <c>null</c> — движки не работают или резолвер отвечает.
    /// </summary>
    /// <remarks>
    /// 25.10: умер Comss DNS, у владельца висело всё, а «Диагностика» писала
    /// «Апстрим туннеля: 83.220.169.155» зелёным — из настроек, не из замера.
    /// </remarks>
    public static DoctorCheck? EngineDns(SupervisorState? state)
    {
        if (state is null || !state.IsSupervisorAlive()
            || state.Services.FirstOrDefault(s => s.DnsNotice is { Length: > 0 }) is not { } service)
        {
            return null;
        }

        var said = char.ToUpper(service.DnsNotice![0]) + service.DnsNotice[1..] + ".";
        bool externalDnsCause = service.DnsNotice.Contains(DnsLadder.FirewallBlockedCode, StringComparison.OrdinalIgnoreCase)
            || service.DnsNotice.Contains(DnsLadder.NoInternetCode, StringComparison.OrdinalIgnoreCase)
            || service.DnsNotice.Contains(DnsLadder.ForeignBlockedCode, StringComparison.OrdinalIgnoreCase)
            || service.DnsNotice.Contains(DnsLadder.ForeignTunnelMarker, StringComparison.OrdinalIgnoreCase);

        return service.DnsDown
            ? UserBad(externalDnsCause ? said : said + " Выберите другой резолвер на вкладке DNS и перезапустите движки.")
            : Warn(said + " Вернётся сам, когда резолвер ответит; чтобы не зависеть от него — другой на вкладке DNS.");
    }

    private static IReadOnlyList<DoctorCheck> SystemDnsChecks()
    {
        SystemDnsVerdict verdict;

        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            verdict = Task.Run(() => SystemDnsCheck.CheckAsync(limit.Token)).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return [];
        }

        return FormatSystemDns(verdict, ResolverVerdicts.Load());
    }

    internal static IReadOnlyList<DoctorCheck> FormatSystemDns(
        SystemDnsVerdict verdict,
        IReadOnlyDictionary<string, ResolverVerdict>? resolverVerdicts = null,
        DateTime? now = null)
    {
        var lines = new List<DoctorCheck>();
        var spoofedBySurvey = verdict.Kind == SystemDnsKind.Honest
            ? FindFreshUdpSpoofed(verdict.Resolver, resolverVerdicts, now ?? DateTime.Now)
            : null;

        var main = verdict.Kind switch
        {
            SystemDnsKind.Forged => UserBad(SystemDnsCheck.Advice(verdict)),
            SystemDnsKind.Honest when spoofedBySurvey is { } rv => Warn(
                $"По обзору резолверов ({rv.At:dd.MM HH:mm}) открытый DNS {verdict.Resolver} подменяет ответы"
                + (string.IsNullOrWhiteSpace(rv.Detail) ? string.Empty : $" ({rv.Detail})")
                + ". В «Десинке» имена спрашивает сама Windows — на вкладке «DNS» выберите путь «через туннель» "
                + "и перезапустите движки (если сеть сменилась, перепроверьте резолверы на вкладке «DNS»)."),
            SystemDnsKind.Honest => Ok($"Резолвер системы {verdict.Resolver} отдаёт адреса закрытых имён — DNS не подменён."),
            _ when verdict.Resolver is null => null,
            _ => Warn($"Резолвер системы {verdict.Resolver} на проверку подмены не ответил — проверить DNS не вышло."),
        };

        if (main is not null)
            lines.Add(main);

        if (!string.IsNullOrWhiteSpace(verdict.DeadIpV6Resolver))
        {
            lines.Add(Warn($"Основной IPv6-резолвер системы {verdict.DeadIpV6Resolver} стоит перед IPv4 и не отвечает — "
                + "Windows тратит секунды на таймауты, и часть имён может не разрешаться. "
                + "Уберите нерабочий IPv6 DNS в настройках адаптера или выберите путь DNS «через туннель» на вкладке «DNS»."));
        }

        return lines;
    }

    /// <summary>
    /// Ищет свежую пометку <see cref="ResolverVerdictKind.UdpSpoofed"/> для системного резолвера
    /// (отчёт NZ-0D843B, 14.12): провайдер может отдавать рабочие адреса на часть имён, но подменять
    /// другие по UDP/53, что уже доказал недавний обзор резолверов.
    /// </summary>
    private static ResolverVerdict? FindFreshUdpSpoofed(
        string? resolver,
        IReadOnlyDictionary<string, ResolverVerdict>? verdicts,
        DateTime now)
    {
        if (string.IsNullOrWhiteSpace(resolver) || verdicts is null || verdicts.Count == 0)
            return null;

        ResolverVerdict? found = null;

        if (!verdicts.TryGetValue(resolver, out found))
        {
            var provider = DnsSurvey.ByAddress(resolver)
                ?? DnsSurvey.All.FirstOrDefault(p => p.Udp.Contains(resolver, StringComparer.Ordinal));

            if (provider is not null)
                verdicts.TryGetValue(ResolverVerdicts.Key(provider), out found);
        }

        return found is { Kind: ResolverVerdictKind.UdpSpoofed }
            && DnsSpare.IsFreshVerdict(found.At, now)
                ? found
                : null;
    }

    /// <summary>
    /// Идут ли имена «через VPN» в туннель: резолверы Windows в TUN и подставной
    /// адрес у имени, разрешённого самой Windows. Только в «Гибриде» при работающем туннеле.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Обсуждение №55 (05.11): с YogaDNS имена «через VPN» получали настоящий
    /// адрес и шли мимо туннеля, а ни одна строка «Диагностики» этого не видела.
    /// Замер у владельца в тот же день, движки подняты: 12 из 12 запросов
    /// Windows ответил резолвер движка, тот же запрос мимо туннеля провайдер
    /// подменяет за 3,6 мс — у него утечки нет.
    /// </para>
    /// <para>
    /// Резолверы читаются при сборке конфига, и смену сети надзор не замечает:
    /// резолвер нового роутера остаётся вне TUN до перезапуска движков.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<DoctorCheck> TunnelNames(AppSettings settings) =>
        TunnelNames(settings, context: null);

    private static IReadOnlyList<DoctorCheck> TunnelNames(AppSettings settings, DoctorContext? context)
    {
        if (settings.Mode != OperatingMode.Selective || !settings.TunnelCarriesRoutes)
            return [];

        var lines = new List<DoctorCheck>();

        try
        {
            var state = context is not null ? context.State : SupervisorState.Load(SupervisorState.DefaultPath);
            bool alive = context is not null ? context.SupervisorAlive : state is not null && state.IsSupervisorAlive();

            if (state is null || !alive
                || !state.Services.Any(s => s.Name == "sing-box" && s.Health is ServiceHealth.Healthy or ServiceHealth.Degraded))
            {
                return [];
            }

            var config = settings.ProxyConfigPath;
            if (CheckTunnelConfigExits(config) is { } noExits)
            {
                lines.Add(noExits);
                return lines;
            }

            var fake = TunnelEndpoints.FakeRanges(config);
            var (routes, _) = TunnelEndpoints.TunRoutes(config);

            if (fake.Count == 0 || routes is null)
                return [];

            var resolvers = context?.Resolvers ?? SystemResolvers.Discover();
            var loopback = context?.LoopbackResolvers ?? SystemResolvers.DiscoverLoopbackResolvers();
            var missed = SystemResolvers.MissedByConfig(config, () => resolvers);
            var linkLocal = resolvers.Where(TunnelNameCheck.IsLinkLocal).ToList();

            if (missed.Count > 0)
            {
                lines.Add(UserBad($"Резолвер системы {string.Join(", ", missed)} не заведён в туннель — "
                    + "видимо, сеть сменилась после запуска движков. Его ответы приходят мимо движка, "
                    + "и имена «через VPN» могут пойти мимо туннеля. Перезапустите движки."));
            }

            var engine = context?.ExpandedEngine;
            if (engine is null)
            {
                engine = RuleSetLoader.LoadFor(settings);
                RuleSetExpander.Expand(engine.RuleSet, (context?.ZapretPaths ?? NetZapret.Zapret.ZapretPaths.Discover())?.Root);
            }

            var pinned = HostsEditor.Parse()
                .Where(e => e.Enabled)
                .SelectMany(e => e.Names)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var names = TunnelNameCheck.Candidates(engine, pinned);

            if (names.Count == 0)
                return lines;

            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var verdict = Task.Run(() => TunnelNameCheck.CheckAsync(names, fake, limit.Token)).GetAwaiter().GetResult();

            switch (verdict?.Kind)
            {
                case TunnelNameKind.Fake:
                    lines.Add(Ok($"Имена «через VPN» получают подставной адрес движка: {verdict.Name} → {verdict.Addresses[0]}."));
                    break;

                case TunnelNameKind.Real:
                    bool dnsLeakGuardOff = !settings.DnsLeakGuardActive && !settings.KillSwitchActive;
                    lines.Add(BuildRealTunnelNameCheck(verdict, missed.Count > 0, linkLocal, loopback, dnsLeakGuardOff));
                    break;

                case TunnelNameKind.Unresolved:
                    lines.Add(Warn($"{verdict.Name} через Windows не разрешилось — проверить, что имена «через VPN» "
                        + "идут в туннель, не вышло."));
                    break;
            }
        }
        catch (Exception ex)
        {
            lines.Add(Warn("Не проверилось, идут ли имена «через VPN» в туннель: " + ex.GetBaseException().Message));
        }

        return lines;
    }

    internal static DoctorCheck BuildRealTunnelNameCheck(
        TunnelNameVerdict verdict,
        bool hasMissedResolvers,
        IReadOnlyList<string> linkLocalResolvers,
        IReadOnlyList<string>? loopbackResolvers = null,
        bool dnsLeakGuardOff = false)
    {
        var cause = FormatRealTunnelNameCause(hasMissedResolvers, linkLocalResolvers, loopbackResolvers, dnsLeakGuardOff);

        var text = $"{verdict.Name} по правилу «через VPN» получил настоящий адрес "
            + $"{string.Join(", ", verdict.Real.Take(3))}, а не подставной: DNS этого имени спрашивается "
            + "мимо движка, и соединение идёт мимо туннеля. " + cause;

        bool userConfigCause = hasMissedResolvers || loopbackResolvers is { Count: > 0 } || dnsLeakGuardOff;
        return userConfigCause ? UserBad(text) : Bad(text);
    }

    internal static string FormatRealTunnelNameCause(
        bool hasMissedResolvers,
        IReadOnlyList<string> linkLocalResolvers,
        IReadOnlyList<string>? loopbackResolvers = null,
        bool dnsLeakGuardOff = false)
    {
        if (hasMissedResolvers)
            return "Причина — резолвер вне туннеля, строка выше.";

        if (loopbackResolvers is { Count: > 0 })
        {
            var warp = loopbackResolvers.Where(SystemResolvers.IsWarpLoopbackDnsAddress).ToList();
            if (warp.Count > 0)
            {
                return $"Причина — локальный DNS-прокси Cloudflare WARP ({string.Join(", ", warp)}) на адаптере (строка выше): "
                    + "запросы на петлю идут мимо туннеля. Отключите Cloudflare WARP и перезапустите движки.";
            }

            var sample = string.Join(", ", loopbackResolvers.Take(4))
                + (loopbackResolvers.Count > 4 ? $" и ещё {loopbackResolvers.Count - 4}" : string.Empty);
            return $"Причина — локальный DNS-прокси ({sample}) на адаптере (строка выше): "
                + "запросы на петлю идут мимо туннеля. Отключите его или переведите DNS адаптера на автоматический и перезапустите движки.";
        }

        // Отчёт NZ-5080D5 (28.12): без WFP-фильтра на порт 53 служба DNS Windows (SMHNR)
        // отправляет копии запросов напрямую через физический адаптер в обход /32-маршрута TUN,
        // и локальный роутер успевает вернуть настоящий IP раньше подставного (замер 26.11).
        if (dnsLeakGuardOff)
        {
            return "У вас выключена «Защита от утечки DNS» — без неё служба DNS Windows отправляет копии "
                + "запросов напрямую через физический адаптер (мимо туннеля), и его ответ может приходить "
                + "раньше подставного адреса. Включите «Защиту от утечки DNS» на вкладке «DNS» и перезапустите движки.";
        }

        return linkLocalResolvers.Count > 0
            ? $"Возможная причина — резолвер роутера по локальному IPv6 ({string.Join(", ", linkLocalResolvers)}): "
              + "запросы к такому адресу Windows шлёт прямо в адаптер, мимо туннеля. "
              + "Также на Windows 11 запросы могут уходить мимо 53 порта через встроенный DoH "
              + "(«Шифрование DNS» у адаптера для 8.8.8.8 / 1.1.1.1) или сторонний VPN/DNS-клиент (Cloudflare WARP, YogaDNS)."
            : "Частая причина — встроенный DoH в Windows 11 (проверьте «Шифрование DNS» у адаптера) или "
              + "другая программа, перехватывающая DNS (YogaDNS, Simple DNSCrypt, AdGuard, другой VPN): "
              + "отключите их и перезапустите движки. Если всё то же — ipconfig /flushdns и проверить снова: "
              + "Windows могла запомнить адрес до запуска движков.";
    }

    /// <summary>
    /// Проверяет, есть ли в собранном <c>singbox.json</c> хотя бы один VPN-выход (отчёт NZ-7C5F6D, 14.12):
    /// без выходов движок сам не выдаёт fakeip, и проверять имена «через VPN» бессмысленно — это давало
    /// ложную красную поломку с обвинением YogaDNS/AdGuard.
    /// </summary>
    internal static DoctorCheck? CheckTunnelConfigExits(string configPath) =>
        TunnelEndpoints.TryHasProxyExits(configPath) == false
            ? UserBad("В собранном конфиге туннеля нет ни одного рабочего VPN-сервера — трафик «через VPN» идёт напрямую. "
                + "Проверьте подписку или ключи на вкладке «VPN» и перезапустите движки.")
            : null;

    /// <summary>Служба прокси у живого держателя; <c>null</c> — держателя нет или прокси у него нет.</summary>
    private static ServiceState? Held(SupervisorState? holder) =>
        holder is not null && holder.IsSupervisorAlive()
            ? holder.Services.FirstOrDefault(s => s.Name == TgWsProxyService.ServiceName)
            : null;

    private static DoctorCheck Running(ServiceState service, AppSettings settings)
    {
        if (service.Health == ServiceHealth.Healthy)
            return Ok($"Работает на 127.0.0.1:{settings.TelegramProxyPort}.");

        var ours = service.ProcessId is { } pid ? new HashSet<int> { pid } : null;
        var occupier = NetworkSnapshot.DescribePortOccupier(settings.TelegramProxyPort, ours);
        var hint = occupier is not null
            ? $@"Порт занят программой {occupier} — закройте её или смените порт на вкладке «TG Proxy»; журнал — runtime\tg-ws-proxy.log."
            : @"Частая причина — порт занят другим tg-ws-proxy; журнал — runtime\tg-ws-proxy.log.";

        return Warn($"127.0.0.1:{settings.TelegramProxyPort}: {EngineHealth.Status(service)}. {hint}");
    }

    private static IReadOnlyList<DoctorCheck> Engines(bool incompleteInstall = false)
    {
        var lines = new List<DoctorCheck>();
        var singBox = SingBoxExecutable.Shipped();

        if (File.Exists(singBox))
        {
            lines.Add(Ok("sing-box на месте."));

            // Отдельный wintun.dll не нужен: sing-box несёт драйвер в себе
            // (sing-tun/internal/wintun, загрузка из памяти — memmod; в exe
            // восемь встроенных образов, проверено 28.09 на 1.14.1-extended).
            // Прежде здесь стояло «нет wintun.dll — TUN не поднимется», и
            // красным это видел каждый, кто ставил из архива: в поставке
            // файла нет и не было (обсуждение #8, человек искал его на GitHub
            // wintun и решил, что из-за него не работает десинк).
        }
        else if (incompleteInstall)
        {
            lines.Add(UserBad($"sing-box не найден: {singBox}. Папка установки неполная — распакуйте архив NetZapret целиком."));
        }
        else
        {
            lines.Add(Bad($"sing-box не найден: {singBox}. VPN недоступен, десинк работает."));
        }

        // Проверки на консольную программу рядом здесь больше нет. Она стояла
        // с тех пор, когда окно звало её поднимать движки, и после перехода
        // на собственный супервизор ругалась на исправную установку: в поставке
        // консоли нет вовсе, а «запуск не сработает» — прямая неправда.
        return lines;
    }

    private static IReadOnlyList<DoctorCheck> Zapret(AppSettings settings, DoctorContext context)
    {
        var paths = context.ZapretPaths;

        if (paths is null)
            return [Warn("Установка Zapret не найдена — десинк недоступен.")];

        var lines = new List<DoctorCheck> { Ok($"Установка: {paths.Root}") };

        if (OperatingSystem.IsLinux())
        {
            var nfqws2 = paths.Nfqws2ExecutablePath;
            lines.Add(File.Exists(nfqws2)
                ? Ok($"nfqws2 на месте: {nfqws2}.")
                : Bad($"nfqws2 не найден: {nfqws2}. Установите движки через tools/linux/setup-engines.sh."));

            var nftPath = new[] { "/usr/sbin/nft", "/sbin/nft", "/usr/bin/nft", "/bin/nft" }
                .FirstOrDefault(File.Exists);
            lines.Add(nftPath is not null
                ? Ok($"nftables на месте: {nftPath}.")
                : Bad("Утилита nft не найдена — установите пакет nftables (например, sudo apt install nftables)."));
        }
        else
        {
            lines.Add(File.Exists(paths.ExecutablePath)
                ? Ok("winws2.exe на месте.")
                : Bad($"winws2.exe не найден: {paths.ExecutablePath}. Возможно, антивирус увёз "
                    + "его в карантин — WinDivert рядом с ним помечается как RiskTool."));
        }

        try
        {
            int count = ZapretPaths.PresetFiles.Count;

            lines.Add(count > 0
                ? Ok($"Пресетов: {count}.")
                : Warn("Пресетов не найдено."));
        }
        catch (Exception ex)
        {
            lines.Add(Warn("Пресеты не читаются: " + ex.GetBaseException().Message));
        }

        if (settings.DesyncEngine == DesyncEngineMode.Orchestra)
        {
            if (!OperatingSystem.IsWindows())
            {
                lines.Add(Warn("Оркестратор доступен только на Windows — на текущей системе будет использован пресет."));
            }
            else
            {
                var summary = NetZapret.Zapret.Orchestra.OrchestraStore.ReadSummary();
                var whiteList = Path.Combine(paths.Root, "lists", "ipset-ru-white.txt");

                lines.Add(Ok(summary.DatabaseExists
                    ? $"Движок десинка: Оркестратор (автоподбор). Изучено сайтов: {summary.TotalHosts}, закреплено: {summary.LockedHosts}"
                      + (summary.UserLockedHosts > 0 ? $" (вручную: {summary.UserLockedHosts})" : string.Empty) + "."
                    : "Движок десинка: Оркестратор (автоподбор). База обучения ещё пуста — заполнится после первого запуска."));

                if (!File.Exists(whiteList))
                    lines.Add(Warn("Список российских адресов ipset-ru-white.txt не найден — домашние сайты будут обучаться как обычные."));
            }
        }
        else if (settings.PresetName is { } chosen)
        {
            lines.Add(ZapretPaths.FindPreset(chosen) is not null
                ? Ok($"Выбран пресет: {chosen}.")
                : Bad($"Выбранного пресета «{chosen}» здесь нет — десинк не запустится."));
        }
        else
        {
            lines.Add(Warn("Пресет не выбран — десинк не запустится."));
        }

        // Второй обход рядом — GoodbyeDPI, служба Zapret от Flowseal, чужой
        // winws. Объединяем свежие PID надзора и проверку папки установки, чтобы свой
        // winws2 при перезапуске с новым PID не выглядел чужим (NZ-1A360B, 20.12).
        try
        {
            var ours = new HashSet<int>(context.Ours);
            ours.UnionWith(ReadKnownEnginePids());
            var others = OtherBypassScan.Find(ours, context.InstallDir);

            if (others.Count == 0)
            {
                lines.Add(Ok("Другого обхода рядом не видно."));
            }

            foreach (var other in others)
            {
                lines.Add(other.Running
                    ? UserBad($"Работает ещё один обход: {other.Name} ({other.Where}). Два перехватчика "
                        + "на одном трафике мешают друг другу — десинк может не работать ни у одного. "
                        + "Закройте его, пока работает NetZapret.")
                    : Warn($"{other.Name} поднимется при старте Windows: {other.Where}. Сейчас не работает, "
                        + "но после перезагрузки встанет рядом с NetZapret. Если он больше не нужен — "
                        + "отключите службу (services.msc) или удалите ту сборку."));
            }
        }
        catch (Exception ex)
        {
            lines.Add(Warn("Не удалось проверить, нет ли другого обхода: " + ex.GetBaseException().Message));
        }

        return lines;
    }

    /// <summary>
    /// Чужой VPN рядом: поднятый туннель — поломка, запущенный клиент — оговорка.
    /// </summary>
    /// <remarks>
    /// Владелец 01.10: туннель Zapret KVN рядом — и каждое новое имя разрешалось
    /// по 12 с, трафик шёл то в туннель, то мимо. Различие поломки и оговорки —
    /// в <see cref="OtherVpnScan"/>.
    /// </remarks>
    private static IReadOnlyList<DoctorCheck> OtherVpns(AppSettings settings, DoctorContext context)
    {
        var lines = new List<DoctorCheck>();

        try
        {
            // Объединяем свежие PID надзора и проверку папки установки, чтобы наш собственный
            // sing-box при перезапуске с новым PID не попадал в «Другие VPN-клиенты» (NZ-6AB1F0, 20.12).
            var ours = new HashSet<int>(context.Ours);
            ours.UnionWith(ReadKnownEnginePids());
            var clients = OtherVpnScan.Clients(ours, context.InstallDir);
            var tunnels = OtherVpnScan.Tunnels(new SingBoxOptions().TunInterfaceName);
            var names = string.Join(", ", clients.Select(c => c.Name));

            foreach (var tunnel in tunnels)
            {
                lines.Add(UserBad($"Поднят чужой туннель: {tunnel.Name} ({tunnel.Description})"
                    + (clients.Count > 0 ? $", рядом запущены: {names}" : string.Empty)
                    + ". Два туннеля спорят за маршруты: трафик идёт то через один, то через другой, "
                    + "имена разрешаются с задержкой, а замеры и проверки врут. "
                    + "Отключитесь в том клиенте, пока работает NetZapret."));
            }

            // Служба вроде happd работает и при закрытом клиенте — оговорку
            // даёт только сам клиент, иначе она висела бы у владельца всегда.
            var open = clients.Where(c => !c.Service).ToList();

            if (tunnels.Count == 0 && open.Count > 0)
            {
                lines.Add(Warn($"Запущен VPN-клиент: {string.Join(", ", open.Select(c => c.Name))}. "
                    + "Своего туннеля он сейчас не держит, но если подключиться в нём в режиме TUN, "
                    + "туннель встанет рядом с нашим и они будут мешать друг другу."));
            }

            if (tunnels.Count == 0 && open.Count == 0)
                lines.Add(Ok("Других VPN-клиентов рядом не видно."));
        }
        catch (Exception ex)
        {
            lines.Add(Warn("Не удалось проверить, нет ли другого VPN: " + ex.GetBaseException().Message));
        }

        // Сторонний системный прокси Windows часто остаётся включённым после других VPN/прокси
        // (например 127.0.0.1:9697 без слушателя — отчёт NZ-1A360B, 20.12) и ломает браузеры/приложения.
        try
        {
            var (readable, enabled, server, _) = NetworkSnapshot.ReadSystemProxy();
            if (readable && CheckSystemProxy(settings, enabled, server) is { } proxyWarning)
                lines.Add(proxyWarning);
        }
        catch (Exception)
        {
        }

        // Пересылка IPv4 на основном адаптере (Мобильный хотспот / ICS в Windows) ломает привязку
        // интерфейса у sing-box и зацикливает исходящий трафик обратно в TUN (отчёт NZ-8EA4C6, 24.12).
        try
        {
            if (CheckIpv4Forwarding(settings, NetworkSnapshot.FindIpv4ForwardingDefaultAdapters()) is { } fwdBad)
                lines.Add(fwdBad);
        }
        catch (Exception)
        {
        }

        return lines;
    }

    /// <summary>
    /// Предупреждает о включённой пересылке IPv4 (<c>IPv4 forwarding</c>) на основном адаптере
    /// Windows при режимах, поднимающих TUN (<c>sing-box</c>): Windows игнорирует привязку
    /// интерфейса и заворачивает исходящие соединения движка обратно в туннель (отчёт NZ-8EA4C6, 24.12).
    /// </summary>
    internal static DoctorCheck? CheckIpv4Forwarding(AppSettings settings, IReadOnlyList<string> forwardingAdapters)
    {
        if ((!settings.NeedsProxy && !settings.NeedsDnsEngine) || forwardingAdapters.Count == 0)
            return null;

        var sample = string.Join(", ", forwardingAdapters.Take(3))
            + (forwardingAdapters.Count > 3 ? $" и ещё {forwardingAdapters.Count - 3}" : string.Empty);

        return UserBad(
            $"На основном сетевом адаптере включена пересылка IPv4 (IPv4 forwarding): {sample}. "
            + "Из-за этого Windows игнорирует привязку интерфейса и заворачивает исходящий трафик туннеля обратно в TUN — "
            + "серверы VPN и DNS могут падать по таймауту. Обычно это включает «Мобильный хотспот» или "
            + "«Общий доступ к подключению к интернету» (ICS) в Windows: отключите их и перезапустите движки.");
    }

    /// <summary>
    /// Предупреждает о включённом стороннем системном прокси Windows (особенно если локальный порт
    /// никто не слушает); свой активный локальный прокси NetZapret не помечает.
    /// </summary>
    internal static DoctorCheck? CheckSystemProxy(
        AppSettings settings,
        bool enabled,
        string? server,
        Func<int, bool>? isLoopbackPortListening = null)
    {
        if (!enabled || string.IsNullOrWhiteSpace(server))
            return null;

        var raw = server.Trim();
        var endpoints = new List<(bool IsLoopback, int Port)>();

        foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (TryParseProxyEndpoint(part, out bool isLoopback, out int port))
                endpoints.Add((isLoopback, port));
        }

        if (settings.LocalProxyActive
            && endpoints.Count > 0
            && endpoints.All(e => e.IsLoopback && e.Port == settings.LocalProxyPort))
        {
            return null;
        }

        var safeServer = NetworkSnapshot.StripProxyCredentials(raw);
        var checkPort = isLoopbackPortListening ?? NetworkSnapshot.IsLocalPortListening;
        int deadPort = endpoints
            .Where(e => e.IsLoopback)
            .Select(e => e.Port)
            .Distinct()
            .FirstOrDefault(p => !checkPort(p));

        if (deadPort > 0)
        {
            return Warn(
                $"Включён системный прокси Windows ({safeServer}), но на порту {deadPort} никто не слушает — "
                + "сайты, браузеры и приложения Windows могут не открываться. "
                + "Часто остаётся от другого VPN или прокси: отключите его в параметрах Windows.",
                action: "Прокси Windows",
                open: "ms-settings:network-proxy");
        }

        return Warn(
            $"Включён сторонний системный прокси Windows ({safeServer}) — "
            + "браузеры и часть программ могут ходить через него мимо правил NetZapret. "
            + "Если он не нужен, отключите его в параметрах Windows.",
            action: "Прокси Windows",
            open: "ms-settings:network-proxy");
    }

    private static bool TryParseProxyEndpoint(string entry, out bool isLoopback, out int port)
    {
        isLoopback = false;
        port = 0;

        var s = entry.Trim();
        if (s.Length == 0)
            return false;

        int schemeIdx = s.IndexOf("://", StringComparison.Ordinal);
        int eqIdx = s.IndexOf('=');
        if (eqIdx >= 0 && (schemeIdx < 0 || eqIdx < schemeIdx))
            s = s[(eqIdx + 1)..].Trim();

        schemeIdx = s.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
            s = s[(schemeIdx + 3)..];

        int atIdx = s.LastIndexOf('@');
        if (atIdx >= 0)
            s = s[(atIdx + 1)..];

        int slashIdx = s.IndexOf('/');
        if (slashIdx >= 0)
            s = s[..slashIdx];

        string host;
        string portPart;

        if (s.StartsWith('['))
        {
            int close = s.IndexOf("]:", StringComparison.Ordinal);
            if (close <= 1)
                return false;

            host = s[1..close];
            portPart = s[(close + 2)..];
        }
        else
        {
            int colon = s.LastIndexOf(':');
            if (colon <= 0 || colon >= s.Length - 1)
                return false;

            host = s[..colon];
            portPart = s[(colon + 1)..];
        }

        if (!int.TryParse(portPart, out port) || port is <= 0 or > 65535)
            return false;

        isLoopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
        return true;
    }

    private static IReadOnlyList<DoctorCheck> Rules(AppSettings settings, DoctorContext context)
    {
        var lines = new List<DoctorCheck>();

        try
        {
            var engine = RuleSetLoader.LoadFor(settings);

            var problems = RuleSetExpander.Expand(engine.RuleSet, context.ZapretPaths?.Root);
            context.ExpandedEngine = engine;

            int own = engine.RuleSet.Rules.Count(r => r.Source == RuleSource.User);

            lines.Add(Ok($"Режим «{settings.DescribeMode()}», правил {engine.RuleSet.Rules.Count}"
                + (own > 0 ? $", из них ваших {own}." : ".")));

            // Ненайденный список не совпадает ни с чем, оставаясь на вид живым:
            // правило есть, а трафик мимо. Если пусты или удалены только свои
            // списки из config/lists/own/ — отчёт разработчику не нужен.
            bool onlyOwnLists = problems.Count > 0 && problems.All(IsOwnListProblem);
            lines.Add(problems.Count == 0
                ? Ok("Все списки на месте.")
                : onlyOwnLists
                    ? UserBad($"Списков не нашлось: {problems.Count}. Эти правила не действуют — "
                        + string.Join("; ", problems.Take(3)))
                    : Bad($"Списков не нашлось: {problems.Count}. Эти правила не действуют — "
                        + string.Join("; ", problems.Take(3))));

            var conflicts = RouteConflicts.Find(engine.RuleSet);

            lines.Add(conflicts.Count == 0
                ? Ok("Правила друг друга не перекрывают.")
                : Warn($"Правил, перекрытых другими: {conflicts.Count}. Побеждает то, "
                    + $"до которого очередь доходит раньше; например {conflicts[0].Loser.Value} "
                    + $"перекрыто {conflicts[0].Winner.Value}."));

            ZapretPreset? activePreset = null;
            if (settings.NeedsDesync && settings.PresetName is { } presetName
                && ZapretPaths.FindPreset(presetName) is { } presetPath)
            {
                try { activePreset = new PresetReader().Load(presetPath); }
                catch (Exception) { }
            }

            lines.AddRange(CheckProcessRules(settings, engine.RuleSet, activePreset));
        }
        catch (Exception ex)
        {
            lines.Add(context.IncompleteInstall
                ? UserBad("Базовый файл правил config\\rules.yaml не найден — папка установки неполная, распакуйте архив NetZapret целиком.")
                : Bad("Правила не читаются: " + ex.GetBaseException().Message));
        }

        // Свои маршруты против пинов — то же, что карточка «Маршрутов» и nz routes.
        // 21.09 час разбора «почему инста не грузится» кончился тем, что имя
        // прибито в hosts и потому выведено из-под десинка.
        try
        {
            var clashes = RouteClashes.FromRules(
                UserRulesFile.Load().Entries, HostsEditor.Pins().Keys.ToList(),
                openToDesync: HostsEditor.DesyncPins());

            foreach (var clash in clashes)
                lines.Add(Warn($"{clash.Name}: {clash.Outcome}"));
        }
        catch (Exception ex)
        {
            lines.Add(Warn("Свои маршруты с пинами не сверились: " + ex.GetBaseException().Message));
        }

        return lines;
    }

    /// <summary>
    /// Проверяет совместимость активных правил по программам (<see cref="MatchKind.Process"/>)
    /// с выбранным пресетом и шириной перехвата десинка.
    /// </summary>
    internal static IReadOnlyList<DoctorCheck> CheckProcessRules(
        AppSettings settings,
        RuleSet ruleSet,
        ZapretPreset? activePreset)
    {
        if (!settings.NeedsDesync)
            return [];

        var processRules = ruleSet.Rules
            .Where(r => r.Enabled && !r.Off && r.Match == MatchKind.Process)
            .ToList();

        var ipSetDesyncRules = ruleSet.Rules
            .Where(r => r.Enabled && !r.Off && r.Match == MatchKind.IpSet
                && r.Mode == RoutingMode.Desync
                && (!string.IsNullOrWhiteSpace(r.Recipe) || !string.IsNullOrWhiteSpace(r.UdpRecipe)))
            .ToList();

        if (processRules.Count == 0 && ipSetDesyncRules.Count == 0)
            return [];

        bool needsApplist = processRules.Any(r =>
            r.Mode == RoutingMode.Direct
            || (r.Mode == RoutingMode.Proxy && !settings.TunnelCarriesRoutes)
            || (r.Mode == RoutingMode.Desync
                && (!string.IsNullOrWhiteSpace(r.Recipe) || !string.IsNullOrWhiteSpace(r.UdpRecipe))));

        var recipeTargets = processRules
            .Concat(ipSetDesyncRules)
            .Where(r => r.Mode == RoutingMode.Desync
                && !string.IsNullOrWhiteSpace(r.Recipe)
                && !string.Equals(r.Recipe.Trim(), "pass", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(r.UdpRecipe?.Trim(), UdpRecipeCatalog.GameFilterId, StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Match == MatchKind.IpSet ? Path.GetFileName(r.Value) : r.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var wideUdpTargets = processRules
            .Concat(ipSetDesyncRules)
            .Where(r => r.Mode == RoutingMode.Desync
                && UdpRecipeCatalog.Find(r.UdpRecipe) is { } udp
                && (udp.NeedsWideUdp || udp.NeedsWideTcp))
            .Select(r => r.Match == MatchKind.IpSet ? Path.GetFileName(r.Value) : r.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var unknownUdp = processRules
            .Concat(ipSetDesyncRules)
            .Where(r => r.Mode == RoutingMode.Desync
                && !string.IsNullOrWhiteSpace(r.UdpRecipe)
                && UdpRecipeCatalog.Find(r.UdpRecipe) is null)
            .ToList();

        var checks = new List<DoctorCheck>();

        if (needsApplist && OperatingSystem.IsLinux())
        {
            checks.Add(Warn("На Linux движок nfqws2 (bol-van/zapret2) не поддерживает фильтр по процессам (--applist): "
                + "правила десинка по программам («напрямую» и свой рецепт) будут пропущены. "
                + "Для VPN в режимах «Туннель» и «Гибрид» правила sing-box по программам работают нативно."));
        }
        else if (needsApplist && activePreset is not null && WinwsCommandLine.HasConntrackDisabled(activePreset))
        {
            checks.Add(Warn($"В выбранном пресете «{activePreset.Name}» выключен conntrack (--ctrack-disable): "
                + "правила десинка по программам (--applist) не применятся. Выберите другой пресет на вкладке «Десинк»."));
        }

        if (wideUdpTargets.Count > 0 && activePreset is not null
            && activePreset.GlobalArguments.Any(a => a.StartsWith("--wf-raw=", StringComparison.OrdinalIgnoreCase)))
        {
            var sample = string.Join(", ", wideUdpTargets.Take(4))
                + (wideUdpTargets.Count > 4 ? $" и ещё {wideUdpTargets.Count - 4}" : string.Empty);
            checks.Add(Warn($"В выбранном пресете «{activePreset.Name}» задан сырой фильтр перехвата (--wf-raw=): "
                + $"автоматически расширить игровые порты 1024–65535 для {sample} не выйдет — выберите обычный пресет."));
        }

        if (unknownUdp.Count > 0)
        {
            var sample = string.Join(", ", unknownUdp.Take(3).Select(r => $"{(r.Match == MatchKind.IpSet ? Path.GetFileName(r.Value) : r.Value)} («{r.UdpRecipe}»)"));
            checks.Add(Warn($"Неизвестный UDP-рецепт в правилах маршрутов: {sample}. Выберите рецепт заново в «Маршрутах»."));
        }

        if (recipeTargets.Count > 0 && settings.Capture == CaptureWidth.Sites)
        {
            var sample = string.Join(", ", recipeTargets.Take(4))
                + (recipeTargets.Count > 4 ? $" и ещё {recipeTargets.Count - 4}" : string.Empty);
            checks.Add(Warn($"Для маршрутов со своим рецептом десинка ({sample}) сейчас выбран узкий перехват «Только сайты» (80/443): "
                + "нестандартные порты игр и клиентов в десинк не попадут. На вкладке «Десинк» выберите «Как в пресете» или «Шире»."));
        }

        // Предупреждения для широких / особых адресных списков Discord (24.12):
        // ipset-discord.txt держит подделку SYN для сайтов Cloudflare и голоса Discord,
        // а discord-voice-net.txt пересекается с автонастройкой голоса Discord.
        bool hasDiscordIpFallbackTcp = ipSetDesyncRules.Any(r =>
            !string.IsNullOrWhiteSpace(r.Recipe)
            && string.Equals(AddressSectionsOff.Bare(r.Value), "ipset-discord.txt", StringComparison.OrdinalIgnoreCase));

        if (hasDiscordIpFallbackTcp)
        {
            bool tuneExcluded = settings.Discord is { Active: true, IpFallback: DiscordIpFallbackMode.ExcludeDiscordCloudflare };
            checks.Add(Warn("Для «Запасного пути по адресам» Discord (ipset-discord.txt) задан свой TCP-рецепт: "
                + "он заменяет секцию «discord.com (IP fallback)» с подделкой SYN (3,4 млн адресов Cloudflare, Google Cloud и Amazon)"
                + (tuneExcluded ? " и отменяет поправку автонастройки Discord (исключение 162.159.128.0/17)" : string.Empty)
                + ". Если сайты Cloudflare или голос Discord перестали работать — верните рецепт «По пресету»."));
        }

        bool hasDiscordVoiceUdp = ipSetDesyncRules.Any(r =>
            !string.IsNullOrWhiteSpace(r.UdpRecipe)
            && string.Equals(AddressSectionsOff.Bare(r.Value), "discord-voice-net.txt", StringComparison.OrdinalIgnoreCase));

        if (hasDiscordVoiceUdp
            && settings.Discord is { Active: true } discordTune
            && (discordTune.VoiceIpFallback || !string.IsNullOrWhiteSpace(discordTune.VoiceFakeBlob)))
        {
            checks.Add(Warn("Для «Звука голоса (адреса)» Discord (discord-voice-net.txt) задан свой UDP-рецепт поверх активной автонастройки Discord: "
                + "он заменяет секцию «Discord voice (IP fallback)» и её подобранную подделку."));
        }

        return checks;
    }

    internal static IReadOnlyList<DoctorCheck> Proxy(AppSettings settings)
    {
        var lines = new List<DoctorCheck>();

        if (!settings.NeedsProxy)
        {
            lines.Add(Ok($"Режим «{settings.DescribeMode()}»: туннель не нужен."));
            return lines;
        }

        // Выход — подписка, отдельные ключи или WARP (0.9.0): с одними
        // ключами «подписка не задана» было бы ложной тревогой.
        // С 01.10 WARP — не запасной, а выбор пути: включён — подписки на паузе.
        lines.Add(settings.WarpEnabled
            ? Ok("Туннель идёт через WARP; подписки на паузе.")
            : !string.IsNullOrWhiteSpace(settings.SubscriptionUrl)
                ? Ok("Подписка задана.")
                : settings.KeysEnabled
                    ? Ok("Подписки нет, выход — отдельные ключи.")
                    : Core.Mods.ModContent.HasActiveTunnelExits()
                        ? Ok("Выход туннеля задан активным модом.")
                        : UserBad("Ни подписки, ни ключей, ни WARP, а режим требует туннеля: серверов нет."));

        var path = settings.ProxyConfigPath;

        // Время сборки — здесь с 11.11: прежде оно стояло нижней строкой
        // «Главной», а нужно только при разборе — поменялось ли что-то
        // после последнего запуска.
        lines.Add(File.Exists(path)
            ? Ok($"Конфиг собран {File.GetLastWriteTime(path):dd.MM.yyyy} в {File.GetLastWriteTime(path):HH:mm}: {path}")
            : Warn($"{path} не собран — соберётся при первом запуске движков."));

        if (TunnelStatus.EffectivePreferredExit(settings) is { } server)
        {
            lines.Add(TunnelEndpoints.TryHasServer(path, server) == false
                ? Warn($"Закреплённый сервер «{server}» пропал из подписки — туннель работает на автоподборе. "
                    + "Выберите другой сервер или переключитесь на автоподбор во вкладке «VPN».")
                : Ok($"Сервер выбран: {server}."));
        }
        else
        {
            lines.Add(Ok("Сервер подбирается по задержке."));
        }

        foreach (var pool in settings.EnginePools)
        {
            if (!string.IsNullOrWhiteSpace(pool.Preferred)
                && TunnelEndpoints.TryHasServer(path, pool.Preferred) == false)
            {
                lines.Add(Warn($"Пул «{pool.Name}»: закреплённый сервер «{pool.Preferred}» пропал из подписки — работает автоподбор пула."));
            }
        }

        if (settings.TunnelServerDesync)
        {
            lines.Add(settings.WarpEnabled
                ? Warn("Десинк для серверов VPN включён, но активен WARP (WARP уже проходит через десинк пресета — опция на него не влияет).")
                : Ok($"Десинк для серверов VPN включён: рецепт «{NetZapret.Zapret.TunnelServerDesync.RecipeTitle(settings.TunnelServerDesyncRecipe)}»."));
        }

        return lines;
    }

    internal static string FormatEngineDnsSummary(AppSettings settings)
    {
        if (settings.UseRouterDns)
            return $"DNS роутера: {settings.RouterDnsAddress}:53, UDP напрямую через LAN.";

        if (settings.DnsCryptActive is { } crypt)
            return $"DNS движка: {DnsCrypt.Describe(crypt).Title} через dnscrypt-proxy, {DnsCrypt.Address}:{DnsCrypt.Port}.";

        if (settings.ModDnsActive is { } modDns)
            return $"DNS движка: {modDns.Name} (мод, {modDns.ProtocolLabel} {modDns.EndpointDisplay}).";

        // В «Десинке» без туннеля движок ради DNS (NeedsDnsEngine) спрашивает
        // выбранный резолвер напрямую по DoH и использует запасной (отчёт NZ-2C3C98, 14.12).
        if (settings.NeedsDnsEngine)
        {
            return $"DNS движка: {settings.EffectiveDirectDnsServer}, движком, напрямую"
                + (settings.SpareDnsServer is { } dnsSpare
                    ? $", запасной — {DnsSpare.Describe(dnsSpare)}."
                    : ".");
        }

        if (settings.EffectiveDnsMode == DnsMode.Split)
        {
            var servers = string.Equals(settings.EffectiveDirectDnsServer, settings.EffectiveTunnelDnsServer, StringComparison.OrdinalIgnoreCase)
                ? settings.EffectiveDirectDnsServer
                : $"прямой {settings.EffectiveDirectDnsServer}, туннель {settings.EffectiveTunnelDnsServer}";
            return $"DNS движка: {servers}, режим — {DnsModes.Word(DnsMode.Split)}, десинк — {DnsModes.DesyncWord(settings.DesyncDnsVia)}"
                + (settings.SpareDnsServer is { } splitSpare
                    ? $", запасной — {DnsSpare.Describe(splitSpare)}."
                    : ".");
        }

        var modeServer = settings.EffectiveDnsMode == DnsMode.Tunnel
            ? settings.EffectiveTunnelDnsServer
            : settings.EffectiveDirectDnsServer;
        return $"DNS движка: {modeServer}, путь — {DnsModes.ShortWord(settings.EffectiveDnsMode)}"
            + (settings.SpareDnsServer is { } spare && settings.EffectiveDnsMode != DnsMode.Tunnel
                ? $", запасной — {DnsSpare.Describe(spare)}."
                : ".");
    }

    /// <summary>
    /// Проверки конфигурации Split-DNS: активность защиты от утечки, авто-десинк прямого DoH,
    /// ручной откат на открытый TCP:53 и корректность per-rule <c>dns:</c> в <c>rules.user.yaml</c>.
    /// </summary>
    internal static IReadOnlyList<DoctorCheck> CheckSplitDnsConfiguration(
        AppSettings settings,
        bool zapretAvailable,
        IReadOnlyList<UserRuleEntry>? userRules = null)
    {
        var lines = new List<DoctorCheck>();

        if (settings.DnsLeakGuard && !settings.DnsLeakGuardActive)
        {
            lines.Add(Warn("Защита от утечки DNS включена в настройках, но сейчас неактивна: "
                + "в режиме «Десинк» выключен DNS-движок NetZapret (TUN + DoH)."));
        }

        if (settings.AllowPlaintextTcpFallback)
        {
            lines.Add(Warn("Включён аварийный откат DNS на открытый TCP:53 — при отказе DoH запросы могут уходить без шифрования."));
        }

        var (dohHosts, _) = DohDesync.CollectTargets(DohDesyncTargets.FromSettings(settings, userRules));
        if (dohHosts.Count > 0)
        {
            var sample = string.Join(", ", dohHosts.Take(4))
                + (dohHosts.Count > 4 ? $" и ещё {dohHosts.Count - 4}" : string.Empty);

            if (settings.NeedsDesync && zapretAvailable)
                lines.Add(Ok($"Авто-десинк прямого DoH: активен для {sample}."));
            else
                lines.Add(Warn($"Авто-десинк прямого DoH настроен ({sample}), но десинк winws2 сейчас недоступен — при блокировке SNI прямой DoH может не отвечать."));
        }

        if (userRules is { Count: > 0 })
        {
            int validCustom = 0;
            var invalid = new List<string>();

            foreach (var entry in userRules)
            {
                if (!entry.Enabled || entry.Off || string.IsNullOrWhiteSpace(entry.Dns))
                    continue;

                if (DnsProfiles.TryValidateRuleDns(entry.Dns, settings.DnsProfiles, out _, out _))
                    validCustom++;
                else
                    invalid.Add($"{entry.Value} (dns: {entry.Dns})");
            }

            if (invalid.Count > 0)
            {
                var sample = string.Join(", ", invalid.Take(4))
                    + (invalid.Count > 4 ? $" и ещё {invalid.Count - 4}" : string.Empty);
                lines.Add(Warn($"В rules.user.yaml есть правила с неизвестным значением dns: {sample}. "
                    + "Они будут разрешаться по общему режиму DNS."));
            }
            else if (validCustom > 0)
            {
                lines.Add(Ok(settings.IgnoreRouteDns
                    ? $"Правил с собственным DNS: {validCustom} (временно игнорируются настройкой «Игнорировать DNS в маршрутах»)."
                    : $"Правил с собственным DNS: {validCustom}."));
            }
        }

        return lines;
    }

    private static IReadOnlyList<DoctorCheck> Names(AppSettings settings, DoctorContext context)
    {
        var lines = new List<DoctorCheck>
        {
            Ok(FormatEngineDnsSummary(settings)),
        };

        if (EngineDns(context.SupervisorAlive ? context.State : null) is { } dns)
            lines.Add(dns);

        IReadOnlyList<UserRuleEntry> userRules = [];
        try
        {
            userRules = UserRulesFile.Load().Entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
        {
        }

        foreach (var check in CheckSplitDnsConfiguration(settings, context.ZapretPaths is not null, userRules))
            lines.Add(check);

        try
        {
            var found = SystemResolvers.Discover();
            var loopback = SystemResolvers.DiscoverLoopbackResolvers();
            context.Resolvers = found;
            context.LoopbackResolvers = loopback;

            var loopbackCheck = CheckLoopbackDnsProxies(settings, loopback);

            if (found.Count > 0)
                lines.Add(Ok($"Резолверы системы: {string.Join(", ", found)}"));
            else if (loopbackCheck is null)
                lines.Add(loopback.Count > 0
                    ? Ok($"Резолверы системы: локальный DNS ({string.Join(", ", loopback)}).")
                    : Warn("Резолверы системы не нашлись."));

            if (loopbackCheck is not null)
                lines.Add(loopbackCheck);
        }
        catch (Exception ex)
        {
            lines.Add(Warn("Резолверы системы не читаются: " + ex.GetBaseException().Message));
        }

        // Обе сетевые проверки могут идти по нескольку секунд — когда применимы обе,
        // запускаем их параллельно.
        bool checkSystemDns = SystemDnsCheck.Applies(settings);
        bool checkTunnelNames = settings.Mode == OperatingMode.Selective && settings.TunnelCarriesRoutes
            && context.SupervisorAlive && context.State is { } st && st.Services.Any(s => s.Name == "sing-box");

        if (checkSystemDns && checkTunnelNames)
        {
            var sysTask = Task.Run(SystemDnsChecks);
            var tunTask = Task.Run(() => TunnelNames(settings, context));
            Task.WaitAll(sysTask, tunTask);

            lines.AddRange(sysTask.Result);
            lines.AddRange(tunTask.Result);
        }
        else
        {
            if (checkSystemDns)
                lines.AddRange(SystemDnsChecks());

            if (checkTunnelNames)
                lines.AddRange(TunnelNames(settings, context));
        }

        try
        {
            if (HostsEditor.WhoReplaced() is { } who)
            {
                lines.Add(UserBad($"Файл hosts переписан: {who}. Изменённый hosts он считает "
                    + "признаком заражения и вернул файл к своему умолчанию — вместе "
                    + "со всеми пинами."));
            }
            else
            {
                var ownPins = HostsEditor.Pins();
                int pins = ownPins.Count;

                lines.Add(pins == 0
                    ? Ok("Прибитых имён нет.")
                    : Ok($"Прибито имён: {pins}."));

                var foreignEntries = HostsEditor.ForeignHostEntries();
                var foreignNames = foreignEntries
                    .Select(e => e.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                bool fromFlowseal = HostsEditor.LooksLikeFlowsealDiscordHosts(foreignEntries);
                PresetZones? presetZones = foreignNames.Count > 0
                    ? LoadPresetZones(settings, context)
                    : null;

                if (CheckForeignHosts(settings, context.ExpandedEngine, foreignNames, ownPins.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), fromFlowseal, presetZones) is { } foreignWarn)
                    lines.Add(foreignWarn);

                if (File.Exists(UserRulesFile.DefaultPath))
                {
                    try
                    {
                        var userEntries = RulesShare.Read(UserRulesFile.DefaultPath);
                        lines.AddRange(CheckDeadSpecialPins(userEntries));
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lines.Add(Warn("Файл hosts не читается: " + ex.GetBaseException().Message));
        }

        if (settings.NeedsDesync && context.SupervisorAlive)
        {
            try
            {
                var stale = ShieldSync.FindStaleExcludedNames(settings, context.ExpandedEngine);
                if (CheckStaleShield(stale) is { } staleWarn)
                    lines.Add(staleWarn);
            }
            catch (Exception)
            {
            }
        }

        var guards = SecuritySoftware.Running();

        if (guards.Count > 0)
        {
            lines.Add(Warn($"Работает {string.Join(", ", guards.Select(g => g.Name))}. "
                + "Его сетевой фильтр встаёт на тот же слой, что и наш, и обесценивает "
                + "десинк, ничего об этом не сообщая."));
        }

        return lines;
    }

    /// <summary>
    /// Предупреждает о стороннем локальном DNS-прокси на петле (<c>127.0.2.2</c>/<c>127.0.2.3</c>
    /// у Cloudflare WARP либо <c>127.0.0.1</c>/<c>::1</c> у AdGuard, YogaDNS, Simple DNSCrypt),
    /// прописанном в DNS сетевого адаптера (отчёт NZ-75EDC3, 25.12).
    /// </summary>
    /// <remarks>
    /// Запросы на loopback Windows отправляет напрямую в локальный процесс мимо TUN
    /// <c>netzapret0</c>, поэтому при включённом туннеле или DNS-движке NetZapret имена
    /// «через VPN» не получают подставной адрес, а DNS движка не перехватывает запросы.
    /// </remarks>
    internal static DoctorCheck? CheckLoopbackDnsProxies(
        AppSettings settings,
        IReadOnlyList<string> loopbackResolvers)
    {
        if (loopbackResolvers.Count == 0)
            return null;

        bool tunnelDnsActive = settings.NeedsProxy || settings.NeedsDnsEngine;
        bool selectiveVpn = settings.Mode == OperatingMode.Selective && settings.TunnelCarriesRoutes;
        var warpAddresses = loopbackResolvers.Where(SystemResolvers.IsWarpLoopbackDnsAddress).ToList();

        if (warpAddresses.Count > 0)
        {
            var sample = string.Join(", ", warpAddresses);
            if (!tunnelDnsActive)
            {
                return Warn($"На сетевом адаптере прописан локальный DNS-прокси Cloudflare WARP ({sample}). "
                    + "В режиме «Десинк» без DNS-движка это не мешает, но при включении «Гибрида», "
                    + "«Туннеля» или DNS движка запросы пойдут мимо NetZapret.");
            }

            var effect = selectiveVpn
                ? "имена «через VPN» не получают подставной адрес и идут мимо туннеля, а DNS движка не работает"
                : "DNS движка не перехватывает запросы";

            return UserBad($"На сетевом адаптере прописан локальный DNS-прокси Cloudflare WARP ({sample}). "
                + $"Запросы на петлю Windows отправляет напрямую в службу WARP мимо туннеля NetZapret — {effect}. "
                + "Отключите Cloudflare WARP (в клиенте или службах Windows) и перезапустите движки.");
        }

        if (!tunnelDnsActive)
            return null;

        var list = string.Join(", ", loopbackResolvers.Take(4))
            + (loopbackResolvers.Count > 4 ? $" и ещё {loopbackResolvers.Count - 4}" : string.Empty);
        var proxyEffect = selectiveVpn
            ? "имена «через VPN» не получают подставной адрес и идут мимо туннеля"
            : "DNS движка не перехватывает запросы";

        return UserBad($"На сетевом адаптере прописан локальный DNS-адрес ({list}) — "
            + "похоже на сторонний локальный DNS-прокси (AdGuard, YogaDNS, Simple DNSCrypt и т. п.). "
            + $"Запросы на петлю Windows отправляет ему напрямую мимо туннеля NetZapret, поэтому {proxyEffect}. "
            + "Отключите сторонний DNS-прокси (или переведите DNS адаптера на автоматический) и перезапустите движки.");
    }

    /// <summary>
    /// Предупреждает, если в hosts вне блока NetZapret прибиты домены из активных правил VPN
    /// (в «Гибриде» чужой hosts подменяет FakeIP прямым адресом и пускает трафик мимо туннеля —
    /// отчёт NZ-6A71C6, 20.12) либо из правил десинка / доменных секций выбранного пресета
    /// (отчёты NZ-2247AF 11.12, NZ-511935 14.12): такие имена автоматически попадают в
    /// <c>desync-exclude.txt</c> и молча идут мимо десинка.
    /// </summary>
    internal static DoctorCheck? CheckForeignHosts(
        AppSettings settings,
        RuleEngine? engine,
        IReadOnlyCollection<string> foreignNames,
        IReadOnlySet<string> ownPins,
        bool fromFlowseal = false,
        PresetZones? presetZones = null)
    {
        bool checkDesync = settings.NeedsDesync;
        // В «Гибриде» (Selective) туннель заводит домены с mode: proxy по подставному адресу (FakeIP 198.18.x.x).
        // Чужая запись в hosts отдаёт Windows прямой IP вместо FakeIP — трафик идёт мимо VPN (а щит одновременно
        // выводит имя и из-под десинка). В «Туннеле» (ProxyAll/ProxyStrict) трафик заходит в TUN по 0.0.0.0/0.
        bool checkVpn = settings.Mode == OperatingMode.Selective && settings.TunnelCarriesRoutes;

        if ((!checkDesync && !checkVpn) || engine is null || foreignNames.Count == 0)
            return null;

        var vpnMatched = new List<string>();
        var desyncMatched = new List<string>();
        var now = DateTimeOffset.UtcNow;

        foreach (var name in foreignNames)
        {
            if (ownPins.Contains(name))
                continue;

            var decision = engine.Evaluate(new ConnectionEvent
            {
                Timestamp = now,
                Protocol = ProtocolKind.Tcp,
                Hostname = name,
                RemotePort = 443,
            });

            var effectiveMode = settings.Engines.Effective(decision.Mode, settings.TunnelCarriesRoutes);

            if (checkVpn && effectiveMode == RoutingMode.Proxy)
            {
                vpnMatched.Add(name);
                continue;
            }

            if (!checkDesync || effectiveMode != RoutingMode.Desync)
                continue;

            // Правила с явным рецептом pass (например, github.txt) и так не используют десинк —
            // не засоряем ими предупреждение, иначе за *.githubusercontent.com теряются discord.com
            // и telegram.org (отчёты NZ-BEFD6F и NZ-0A5577, 15.12).
            if (decision.Rule is { Recipe: { Length: > 0 } recipe }
                && string.Equals(recipe.Trim(), "pass", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // В базовом rules.yaml YouTube, Discord и часть других сервисов идут через
            // default: desync (decision.Rule == null) и чинятся доменными секциями пресета.
            // При этом чужие локальные домены (myapp.local) в пресет не входят и не вызывают шума.
            bool coveredByDesync = decision.Rule is not null
                || presetZones?.MatchFor(name) is { IsPassThrough: false };

            if (coveredByDesync)
                desyncMatched.Add(name);
        }

        if (vpnMatched.Count == 0 && desyncMatched.Count == 0)
            return null;

        // Ключевые заблокированные сервисы показываем первыми, чтобы они не скрывались в хвосте «и ещё N».
        static string FormatSample(List<string> list)
        {
            const int show = 5;
            var ordered = list
                .Select((name, index) => (name, index, priority: ForeignHostDisplayPriority(name)))
                .OrderBy(x => x.priority)
                .ThenBy(x => x.index)
                .Select(x => x.name)
                .ToList();
            var sample = string.Join(", ", ordered.Take(show));
            var more = ordered.Count > show ? $" и ещё {ordered.Count - show}" : string.Empty;
            return sample + more;
        }

        if (vpnMatched.Count > 0 && desyncMatched.Count > 0)
        {
            var vpnText = FormatSample(vpnMatched);
            var desyncText = FormatSample(desyncMatched);
            if (fromFlowseal)
            {
                return Warn($"В hosts вне блока NetZapret прибиты имена из правил VPN ({vpnText}) и десинка ({desyncText}). "
                    + "По адресам 162.159.128–138.x это похоже на записи из сборки Flowseal (.service/hosts). "
                    + "Для имён «через VPN» Windows берёт прямой адрес из hosts вместо подставного адреса туннеля — "
                    + "трафик идёт мимо VPN (а щит выводит их и из-под десинка); для остальных чужих записей отключается десинк — "
                    + "лучше удалить чужие записи из hosts и перезапустить движки.");
            }

            return Warn($"В hosts вне блока NetZapret прибиты имена из правил VPN ({vpnText}) и десинка ({desyncText}). "
                + "Для имён «через VPN» Windows берёт прямой адрес из hosts вместо подставного адреса туннеля, поэтому трафик идёт мимо VPN "
                + "(а щит выводит их и из-под десинка); имена из правил десинка NetZapret выводит из-под десинка — "
                + "удалите чужие записи из hosts и перезапустите движки.");
        }

        if (vpnMatched.Count > 0)
        {
            var vpnText = FormatSample(vpnMatched);
            if (fromFlowseal)
            {
                return Warn($"В hosts вне блока NetZapret прибиты имена с маршрутом «через VPN» ({vpnText}). "
                    + "По адресам 162.159.128–138.x это похоже на записи из сборки Flowseal (.service/hosts). "
                    + "Windows берёт прямой адрес из hosts вместо подставного адреса туннеля, поэтому трафик идёт мимо VPN "
                    + "(а щит одновременно выводит их и из-под десинка) — удалите чужие записи из hosts и перезапустите движки.");
            }

            return Warn($"В hosts вне блока NetZapret прибиты имена с маршрутом «через VPN» ({vpnText}). "
                + "Windows берёт прямой адрес из hosts вместо подставного адреса туннеля, поэтому трафик идёт мимо VPN "
                + "(а щит одновременно выводит их и из-под десинка) — удалите чужие записи из hosts и перезапустите движки.");
        }

        var desyncOnly = FormatSample(desyncMatched);

        if (fromFlowseal)
        {
            return Warn($"В hosts вне блока NetZapret прибиты имена из правил десинка ({desyncOnly}). "
                + "По адресам 162.159.128–138.x это похоже на записи из сборки Flowseal (.service/hosts). "
                + "Для родных адресов Discord 162.159.128–138.x NetZapret оставляет десинк, но остальные чужие записи выводит из-под десинка, "
                + "а жёсткие адреса в hosts мешают DNS и VPN — лучше удалить чужие записи из hosts и перезапустить движки.");
        }

        return Warn($"В hosts вне блока NetZapret прибиты имена из правил десинка ({desyncOnly}). "
            + "NetZapret выводит прибитые в hosts имена из-под десинка — если эти сайты или медиа не грузятся, "
            + "удалите чужие записи из hosts и перезапустите движки.");
    }

    /// <summary>
    /// Находит включённые особые маршруты пинов (<c>relay-pin</c> / <c>service-pin</c>),
    /// чьих строк в <c>hosts</c> уже нет (<c>0 из N</c>): осиротевший <c>relay-pin</c> с
    /// <c>mode: direct</c> продолжает перекрывать списки сервиса, отключая и десинк, и VPN
    /// (отчёт NZ-306BA7, 15.12: <c>*.discord.com → direct</c> при 0 из 4 строк в hosts).
    /// </summary>
    internal static IReadOnlyList<DoctorCheck> CheckDeadSpecialPins(
        IReadOnlyList<UserRuleEntry> entries,
        string? hostsPath = null,
        IReadOnlyList<PinSolution>? solutions = null)
    {
        if (entries.Count == 0)
            return [];

        var deadRelay = new List<string>();
        var deadService = new List<string>();

        foreach (var entry in entries)
        {
            if (!entry.Enabled || entry.Off || entry.Special is not (RouteSpecial.RelayPin or RouteSpecial.ServicePin))
                continue;

            var state = RoutePins.StateOf(entry, hostsPath, solutions);
            if (state.Total <= 0 || state.Pinned > 0 || state.Moved.Count > 0)
                continue;

            var label = $"{RulesShare.NameOf(entry)} (в hosts 0 из {state.Total})";
            if (entry.Special == RouteSpecial.RelayPin)
                deadRelay.Add(label);
            else
                deadService.Add(label);
        }

        var result = new List<DoctorCheck>();

        if (deadRelay.Count > 0)
        {
            var sample = string.Join(", ", deadRelay.Take(4))
                + (deadRelay.Count > 4 ? $" и ещё {deadRelay.Count - 4}" : string.Empty);
            result.Add(UserBad($"В «Маршрутах» осталось правило старого пина посредника без строк в hosts: {sample}. "
                + "Пока оно включено, эти адреса идут напрямую мимо десинка и VPN — удалите правило на вкладке «Маршруты» и перезапустите движки."));
        }

        if (deadService.Count > 0)
        {
            var sample = string.Join(", ", deadService.Take(4))
                + (deadService.Count > 4 ? $" и ещё {deadService.Count - 4}" : string.Empty);
            result.Add(Warn($"В «Маршрутах» осталось правило пина сервиса без строк в hosts: {sample} — "
                + "поставьте пин заново или удалите правило на вкладке «Маршруты»."));
        }

        return result;
    }

    private static int ForeignHostDisplayPriority(string name)
    {
        var clean = name.Trim().TrimEnd('.');
        if (MatchesAnySuffix(clean, "discord.com", "discordapp.com", "discordapp.net", "discord.media", "discord.gg",
                "youtube.com", "googlevideo.com", "ytimg.com", "ggpht.com"))
            return 0;

        if (MatchesAnySuffix(clean, "instagram.com", "telegram.org", "t.me", "rutracker.org", "twitter.com", "x.com", "spotify.com", "twitch.tv"))
            return 1;

        return 2;
    }

    private static bool MatchesAnySuffix(string host, params string[] zones)
    {
        foreach (var zone in zones)
        {
            if (host.Equals(zone, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static PresetZones? LoadPresetZones(AppSettings settings, DoctorContext context)
    {
        if (!settings.NeedsDesync || settings.PresetName is not { } presetName)
            return null;

        try
        {
            var presetPath = ZapretPaths.FindPreset(presetName);
            if (presetPath is null)
                return null;

            var preset = new PresetReader().Load(presetPath);
            return PresetZones.Build(preset, context.ZapretPaths?.Root);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Предупреждает, если в живом <c>runtime\desync-exclude.txt</c> остались домены,
    /// которых уже нет в <c>hosts</c> и правилах (например, после ручной очистки hosts
    /// без перезапуска движков — отчёт NZ-D886CB, 13.12).
    /// </summary>
    internal static DoctorCheck? CheckStaleShield(IReadOnlyList<string> staleNames)
    {
        if (staleNames.Count == 0)
            return null;

        const int show = 5;
        var sample = string.Join(", ", staleNames.Take(show));
        var more = staleNames.Count > show ? $" и ещё {staleNames.Count - show}" : string.Empty;

        return Warn($"В списке исключений десинка (runtime\\desync-exclude.txt) остались имена ({sample}{more}), "
            + "которых уже нет в hosts и правилах — например, после ручной очистки hosts без перезапуска движков. "
            + "Пока движки не перезапущены, winws2 пропускает их мимо десинка; перезапустите движки или запустите автонастройку.");
    }

    private static IReadOnlyList<DoctorCheck> Browsers()
    {
        var lines = new List<DoctorCheck>();

        try
        {
            var bypass = BrowserDns.Scan();

            if (bypass.Count == 0)
            {
                lines.Add(Ok("Браузеры спрашивают имена у системы — пины и маршруты на них действуют."));
            }

            foreach (var b in bypass)
            {
                // Скрываем личный путь/токен DoH (NextDNS / ControlD / AdGuard), оставляя хост провайдера.
                var safeProvider = string.IsNullOrWhiteSpace(b.Provider)
                    ? string.Empty
                    : NetworkSnapshot.SanitizeDohTemplate(b.Provider);
                var provider = string.IsNullOrEmpty(safeProvider) ? "" : $" ({safeProvider})";

                lines.Add(Warn($"{b.Browser} резолвит имена сам, через свой DNS{provider}. "
                    + "Такой браузер обходит и файл hosts, и туннель: пины на него не действуют, "
                    + "а «через VPN» для него не срабатывает. Выключить: " + b.Setting + "."));
            }
        }
        catch (Exception ex)
        {
            lines.Add(Warn("Настройки браузеров не читаются: " + ex.GetBaseException().Message));
        }

        try
        {
            var roots = RussianRoot.Find();

            if (roots.Count == 0)
                lines.Add(Ok("Сертификата НУЦ Минцифры в системе нет."));

            foreach (var root in roots)
            {
                // Окно своего хранилища: сертификаты компьютера — в certlm.msc
                // и только с правами администратора, пользователя — в certmgr.msc.
                // Удаляет человек сам: хранилище доверия — системная настройка
                // безопасности, и у удаления есть цена (сайты банков).
                var console = root.ForAllUsers ? "certlm.msc" : "certmgr.msc";

                lines.Add(Warn($"Установлен сертификат «{root.Subject}» — {root.Place.ToLowerInvariant()}"
                    + (root.ForAllUsers ? ", для всех пользователей" : "") + ". "
                    + "Владелец его ключа может выпустить сертификат на любой сайт, и браузер "
                    + "примет его без предупреждения: это путь к перехвату HTTPS. Цена удаления: "
                    + "сайты банков на сертификатах НУЦ (Сбербанк, ВТБ и другие с августа 2026) "
                    + $"перестанут открываться в Chrome и Edge. Удалить: в окне «{root.Place}» → "
                    + "«Сертификаты» → правой кнопкой по нему → «Удалить».",
                    "Открыть сертификаты",
                    console));
            }
        }
        catch (Exception ex)
        {
            lines.Add(Warn("Хранилище сертификатов не читается: " + ex.GetBaseException().Message));
        }

        return lines;
    }

    /// <summary>
    /// Движки от прошлого запуска, оставшиеся без присмотра.
    /// </summary>
    /// <remarks>
    /// Самая незаметная из неисправностей и потому первая, о которой стоит
    /// сказать. Осиротевший sing-box держит TUN-адаптер, осиротевший winws2 —
    /// WinDivert; новый движок поднимается процессом и не проходит проверку,
    /// а окно показывает «запущен, но не отвечает», не называя причины.
    /// Видно её было только в журнале супервизора.
    /// </remarks>
    private static IReadOnlyList<DoctorCheck> Orphans()
    {
        try
        {
            var installRoot = OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(AppPaths.ProgramDirectory)
                ? Path.GetFullPath(AppPaths.ProgramDirectory)
                : Directory.GetCurrentDirectory();
            var strays = FindOrphanProcesses(
                ProcessSnapshot.List,
                ReadKnownEnginePids,
                ProcessSnapshot.TryGetExecutablePath,
                EphemeralProcesses.IsRegistered,
                installRoot,
                static () => Thread.Sleep(250),
                out bool anySingBox,
                ProcessSnapshot.TryGetCommandLine);

            if (strays.Count == 0)
            {
                // Адаптер при живом sing-box — его собственный, а не брошенный.
                // Без этой оговорки строка звала «сиротой» рабочий netzapret0
                // рядом с «sing-box: работает» (владелец, 26.09): чужих движков
                // здесь уже нет, значит живой — наш.
                var ghost = anySingBox ? null : Ghost();

                return ghost is null
                    ? [Ok("Движков и адаптеров от прошлых запусков нет.")]
                    : [Bad($"В системе остался туннельный адаптер: {ghost}. Живого движка "
                        + "при этом нет — адаптер пережил его. Новый sing-box не сможет "
                        + "создать свой и будет падать с «Cannot create a file when that "
                        + "file already exists». Уберите адаптер в диспетчере устройств "
                        + "(«Сетевые адаптеры» → sing-tun Tunnel → Удалить) либо командой "
                        + "pnputil /remove-device, и запустите движки заново.")];
            }

            var interceptor = OperatingSystem.IsLinux() ? "TUN-адаптер и nftables" : "TUN-адаптер и WinDivert";
            return [Bad($"Движки без присмотра: {string.Join(", ", strays)}. Они держат "
                    + $"{interceptor}, и новый движок не поднимется — он будет "
                    + "числиться запущенным и не отвечать. Остановите движки и запустите "
                    + "заново: запуск из окна убирает такие сам.")];
        }
        catch (Exception ex)
        {
            return [Warn("Процессы не перечисляются: " + ex.GetBaseException().Message)];
        }
    }

    private static (SupervisorState? State, bool Alive) ReadLiveSupervisorState()
    {
        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        return (state, state is not null && state.IsSupervisorAlive());
    }

    private static HashSet<int> ReadKnownEnginePids()
    {
        var (state, alive) = ReadLiveSupervisorState();
        var tgState = SupervisorState.Load(TgWsProxyKeeper.StatePath);
        var tgAlive = tgState is not null && tgState.IsSupervisorAlive();

        var ours = new HashSet<int>();

        if (alive && state is not null)
        {
            foreach (var service in state.Services)
            {
                if (service.ProcessId is { } pid)
                    ours.Add(pid);
            }
        }

        if (tgAlive && tgState is not null)
        {
            foreach (var service in tgState.Services)
            {
                if (service.ProcessId is { } pid)
                    ours.Add(pid);
            }
        }

        return ours;
    }

    /// <summary>
    /// Ищет осиротевшие процессы наших движков без гонки со стартом/остановкой супервизора
    /// (отчёт NZ-777856, 18.12): список процессов снимается ДО свежего чтения файлов состояния,
    /// а при появлении кандидатов выполняется одна перепроверка после короткой паузы,
    /// чтобы не принять только что запущенный или завершающийся движок за «сироту».
    /// </summary>
    internal static IReadOnlyList<string> FindOrphanProcesses(
        Func<IReadOnlyList<ProcessSnapshot.ProcessEntry>> listProcesses,
        Func<IReadOnlySet<int>> readKnownPids,
        Func<int, string?> getExecutablePath,
        Func<int, bool> isEphemeral,
        string installRoot,
        Action? settleDelay,
        out bool anySingBox,
        Func<int, string?>? getCommandLine = null)
    {
        var watched = new HashSet<string>(
            ["sing-box", "winws2", "winws", "nfqws2", "dnscrypt-proxy", "tg-ws-proxy"],
            StringComparer.OrdinalIgnoreCase);

        bool IsTempProbe(ProcessSnapshot.ProcessEntry p) =>
            isEphemeral(p.Id)
            || (getCommandLine is not null
                && IsEphemeralProbeProcess(p.Name, getCommandLine(p.Id), installRoot));

        // Сначала перечисляем процессы, затем читаем свежее состояние надзора:
        // движок, поднявшийся после снимка процессов, сюда не попадёт, а уже поднявшийся
        // успеет оказаться в supervisor.state.json.
        var processes = listProcesses();
        var ours = readKnownPids();

        var candidates = new List<ProcessSnapshot.ProcessEntry>();
        anySingBox = false;

        foreach (var p in processes)
        {
            if (!watched.Contains(p.Name))
                continue;

            // Временные пробные sing-box (ProxyProbe / TunnelReach) работают без TUN-адаптера
            // и сами завершаются по окончании пробы — не считаем их осиротевшими движками (NZ-FB8EB5, 12.12).
            if (IsTempProbe(p))
                continue;

            if (p.Name.Equals("sing-box", StringComparison.OrdinalIgnoreCase))
                anySingBox = true;

            if (ours.Contains(p.Id))
                continue;

            // Чужой движок из другой папки (например Simple DNSCrypt — отчёт NZ-CC6434, или
            // служба чужого Zapret 2 winws2.exe — отчёт NZ-31F204) не является нашим осиротевшим
            // процессом; его уже покажет OtherBypassScan / OtherVpnScan без ложного совета перезапуска.
            if (IsForeignEngineProcess(p.Name, getExecutablePath(p.Id), installRoot))
                continue;

            candidates.Add(p);
        }

        if (candidates.Count == 0)
            return [];

        // Редкий путь: закрываем миллисекундный зазор между Process.Start и OnProcessStarted
        // (записью supervisor.state.json), а также штатное завершение процесса при остановке.
        settleDelay?.Invoke();

        var freshProcesses = listProcesses();
        var freshAlivePids = new HashSet<int>();
        anySingBox = false;

        foreach (var p in freshProcesses)
        {
            if (!watched.Contains(p.Name) || IsTempProbe(p))
                continue;

            freshAlivePids.Add(p.Id);
            if (p.Name.Equals("sing-box", StringComparison.OrdinalIgnoreCase))
                anySingBox = true;
        }

        var freshOurs = readKnownPids();
        var strays = new List<string>();

        foreach (var candidate in candidates)
        {
            if (!freshAlivePids.Contains(candidate.Id))
                continue;

            if (IsTempProbe(candidate) || freshOurs.Contains(candidate.Id))
                continue;

            strays.Add($"{candidate.Name} (PID {candidate.Id})");
        }

        return strays;
    }

    /// <summary>
    /// Распознаёт временный пробный процесс наших движков по командной строке — работает и из
    /// отдельного процесса супервизора, где in-process реестр <see cref="EphemeralProcesses"/> пуст:
    /// <list type="bullet">
    /// <item><c>sing-box</c> (<c>ProxyProbe</c> / <c>TunnelReach</c>, отчёт NZ-341F9D): конфиг <c>.json</c> строго в <c>runtime/probe/</c> или <c>runtime/reach/</c>;</item>
    /// <item><c>winws2</c> (<c>RecipeTrial</c> в автонастройках YouTube/Discord, подборе маршрута/сервера VPN и <c>--dry-run</c>, отчёт NZ-43BC6A): суженный на порты пробы фильтр <c>OnlyProbes</c> (без <c>? false : true</c>), профиль пробы серверов VPN или <c>--dry-run</c>;</item>
    /// <item><c>dnscrypt-proxy</c> (<c>DnsCryptProbe</c>): конфиг <c>.toml</c> строго в <c>runtime/dnscrypt-probe/</c>.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// Основные осиротевшие движки (<c>runtime/singbox.json</c>, <c>winws2</c> с <c>KeepProbesOut</c> /
    /// обычным фильтром, <c>dnscrypt-proxy</c> из <c>runtime/dnscrypt/</c> или процессы без читаемой
    /// командной строки) сюда не попадают и по-прежнему определяются как сироты.
    /// </remarks>
    internal static bool IsEphemeralProbeProcess(string processName, string? commandLine, string installRoot)
    {
        if (string.IsNullOrWhiteSpace(processName)
            || string.IsNullOrWhiteSpace(commandLine)
            || string.IsNullOrWhiteSpace(installRoot))
        {
            return false;
        }

        if (processName.Equals("sing-box", StringComparison.OrdinalIgnoreCase))
        {
            var configArg = ExtractConfigPath(commandLine, "-c", "--config");
            return IsConfigInsideAnyDirectory(
                configArg,
                installRoot,
                ".json",
                Path.Combine(installRoot, AppPaths.RuntimePath("probe")),
                Path.Combine(installRoot, AppPaths.RuntimePath("reach")));
        }

        if (processName.Equals("winws2", StringComparison.OrdinalIgnoreCase))
            return IsEphemeralWinwsCommandLine(commandLine);

        if (processName.Equals("dnscrypt-proxy", StringComparison.OrdinalIgnoreCase))
        {
            var configArg = ExtractConfigPath(commandLine, "-config", "--config");
            return IsConfigInsideAnyDirectory(
                configArg,
                installRoot,
                ".toml",
                Path.Combine(installRoot, AppPaths.RuntimePath("dnscrypt-probe")));
        }

        return false;
    }

    private static bool IsEphemeralWinwsCommandLine(string commandLine)
    {
        var tokens = TokenizeCommandLine(commandLine);
        if (tokens.Any(t => t.Equals("--dry-run", StringComparison.Ordinal)))
            return true;

        // Пробный winws2 из WinwsCommandLine.ProbeLine / SmallWindowProbeLine сужает перехват
        // строго до портов пробы (TunnelCapture.OnlyProbes), тогда как основной winws2 исключает
        // их через TunnelCapture.ProbeFilter («? false : true»).
        if (commandLine.Contains("--wf-raw-filter=", StringComparison.OrdinalIgnoreCase)
            && commandLine.Contains(ProbePorts.Packets, StringComparison.Ordinal)
            && !commandLine.Contains(TunnelCapture.ProbeFilter, StringComparison.Ordinal))
        {
            return true;
        }

        // Пробный winws2 автоподбора рецепта для VPN-сервера (TunnelServerDesync.BuildProbeLine).
        if (commandLine.Contains($"--name={TunnelServerDesync.ProfileNamePrefix}: проба", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static bool IsConfigInsideAnyDirectory(
        string? configArg,
        string installRoot,
        string requiredExtension,
        params string[] allowedDirectories)
    {
        if (string.IsNullOrWhiteSpace(configArg))
            return false;

        try
        {
            string fullConfig;
            if (!OperatingSystem.IsWindows() && (IsWindowsRooted(configArg) || LooksLikeWindowsPath(installRoot)))
            {
                // На Linux Path.IsPathRooted/GetFullPath не распознают Windows-пути вида C:\...,
                // поэтому нормализуем их вручную со свёрткой «..».
                fullConfig = IsWindowsRooted(configArg)
                    ? NormalizeWindowsPath(configArg)
                    : Path.IsPathRooted(configArg)
                        ? Path.GetFullPath(configArg)
                        : NormalizeWindowsPath(installRoot.TrimEnd('\\', '/') + "/" + configArg);
            }
            else
            {
                fullConfig = Path.IsPathRooted(configArg)
                    ? Path.GetFullPath(configArg)
                    : Path.GetFullPath(Path.Combine(installRoot, configArg));
            }

            if (!fullConfig.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase))
                return false;

            foreach (var dir in allowedDirectories)
            {
                if (IsInsideDirectory(fullConfig, dir))
                    return true;
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? ExtractConfigPath(string commandLine, string shortFlag, string longFlag)
    {
        var tokens = TokenizeCommandLine(commandLine);
        var shortPrefix = shortFlag + "=";
        var longPrefix = longFlag + "=";

        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if ((token.Equals(shortFlag, StringComparison.Ordinal) || token.Equals(longFlag, StringComparison.Ordinal))
                && i + 1 < tokens.Count)
            {
                return tokens[i + 1];
            }

            if (token.StartsWith(shortPrefix, StringComparison.Ordinal))
                return token[shortPrefix.Length..];

            if (token.StartsWith(longPrefix, StringComparison.Ordinal))
                return token[longPrefix.Length..];
        }

        return null;
    }

    private static List<string> TokenizeCommandLine(string commandLine)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        bool hasToken = false;

        for (int i = 0; i < commandLine.Length; i++)
        {
            char ch = commandLine[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }

                continue;
            }

            current.Append(ch);
            hasToken = true;
        }

        if (hasToken)
            tokens.Add(current.ToString());

        return tokens;
    }

    /// <summary>
    /// Является ли процесс с именем одного из наших движков (<c>winws2</c>, <c>winws</c>,
    /// <c>sing-box</c>, <c>tg-ws-proxy</c>, <c>dnscrypt-proxy</c>) чужой установкой вне папки
    /// NetZapret (например, чужая служба <c>winws2</c> — отчёт NZ-31F204, 18.12, или системный
    /// Simple DNSCrypt — отчёт NZ-CC6434, 11.12).
    /// </summary>
    /// <remarks>
    /// Если путь к <c>exe</c> не прочитался, для <c>dnscrypt-proxy</c> считаем его чужой
    /// системной службой, а для остальных движков возвращаем <c>false</c> (не пропускаем вслепую).
    /// </remarks>
    internal static bool IsForeignEngineProcess(string processName, string? executablePath, string installRoot)
    {
        if (processName.Equals("dnscrypt-proxy", StringComparison.OrdinalIgnoreCase))
            return IsForeignDnscrypt(processName, executablePath, installRoot);

        if (string.IsNullOrWhiteSpace(executablePath))
            return false;

        return !IsInsideDirectory(executablePath, installRoot);
    }

    /// <summary>
    /// Является ли процесс <c>dnscrypt-proxy</c> чужой системной установкой вне папки NetZapret
    /// (например Simple DNSCrypt — отчёт NZ-CC6434, 11.12).
    /// </summary>
    internal static bool IsForeignDnscrypt(string processName, string? executablePath, string installRoot)
    {
        if (!processName.Equals("dnscrypt-proxy", StringComparison.OrdinalIgnoreCase))
            return false;

        // Если путь не читается (служба от SYSTEM без прав доступа) — наш dnscrypt-proxy
        // запускается от имени пользователя/админа вместе с надзором, не как системная служба.
        if (string.IsNullOrWhiteSpace(executablePath))
            return true;

        return !IsInsideDirectory(executablePath, installRoot);
    }

    private static bool IsInsideDirectory(string executablePath, string directory)
    {
        try
        {
            if (!OperatingSystem.IsWindows() && (LooksLikeWindowsPath(executablePath) || LooksLikeWindowsPath(directory)))
            {
                var normExe = NormalizeWindowsPath(executablePath);
                var normDir = NormalizeWindowsPath(directory);
                if (normDir.Length == 0)
                    return false;

                var rootPrefix = normDir.EndsWith('/') ? normDir : normDir + "/";
                return normExe.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
            }

            var fullExe = Path.GetFullPath(executablePath);
            var fullRoot = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullExe.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool LooksLikeWindowsPath(string path)
    {
        var trimmed = path.Trim();
        return (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            || trimmed.Contains('\\');
    }

    private static bool IsWindowsRooted(string path)
    {
        var trimmed = path.Trim();
        return (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            || trimmed.StartsWith('\\');
    }

    internal static string NormalizeWindowsPath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        string prefix;
        string rest;
        bool rooted;

        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            if (normalized.Length >= 3 && normalized[2] == '/')
            {
                prefix = normalized[..3];
                rest = normalized[3..];
                rooted = true;
            }
            else
            {
                prefix = normalized[..2];
                rest = normalized[2..];
                rooted = false;
            }
        }
        else if (normalized.StartsWith("//", StringComparison.Ordinal))
        {
            prefix = "//";
            rest = normalized[2..];
            rooted = true;
        }
        else if (normalized.StartsWith('/'))
        {
            prefix = "/";
            rest = normalized[1..];
            rooted = true;
        }
        else
        {
            prefix = string.Empty;
            rest = normalized;
            rooted = false;
        }

        var parts = new List<string>();
        foreach (var part in rest.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
                continue;

            if (part == "..")
            {
                if (parts.Count > 0 && parts[^1] != "..")
                    parts.RemoveAt(parts.Count - 1);
                else if (!rooted)
                    parts.Add("..");
                continue;
            }

            parts.Add(part);
        }

        return prefix + string.Join('/', parts);
    }

    /// <summary>
    /// Туннельный адаптер, переживший свой движок.
    /// </summary>
    /// <remarks>
    /// Ищется по описанию, а не по имени: брошенный адаптер теряет имя
    /// <c>netzapret0</c> и остаётся в системе обычным Ethernet со своим
    /// номером, сохраняя описание «sing-tun Tunnel». Убитый жёстко sing-box
    /// его за собой не убирает — wintun рассчитывает на спокойный выход.
    /// </remarks>
    private static string? Ghost()
    {
        try
        {
            return System.Net.NetworkInformation.NetworkInterface
                .GetAllNetworkInterfaces()
                .Where(a => a.Description.Contains("sing-tun", StringComparison.OrdinalIgnoreCase))
                .Select(a => $"{a.Name} ({a.Description})")
                .FirstOrDefault();
        }
        catch (Exception)
        {
            // Не смогли посмотреть — молчим: догадка хуже отсутствия строки.
            return null;
        }
    }

    private static IReadOnlyList<DoctorCheck> Supervisor()
    {
        var lines = new List<DoctorCheck>(Orphans());

        // Свежее чтение после Orphans: пока шли разделы «Имена и hosts» и «Браузеры»
        // (1–3 с), надзор мог успеть подняться, и снимок начала Doctor.Run устарел (NZ-777856).
        var (state, alive) = ReadLiveSupervisorState();

        if (!alive)
        {
            lines.Add(Warn("Движки не запущены — обход не работает, трафик идёт напрямую."));
            return lines;
        }

        lines.AddRange(SupervisorServices(state!));

        return lines;
    }

    internal static IReadOnlyList<DoctorCheck> SupervisorServices(SupervisorState state)
    {
        var lines = new List<DoctorCheck>();

        foreach (var service in state.Services)
        {
            var code = service.LastErrorCode is { Length: > 0 } c ? $"[{c}] " : string.Empty;
            bool externalConflict = ProblemDetector.IsExternalConflict(service.LastErrorCode, service.LastError);

            lines.Add(service.Health switch
            {
                ServiceHealth.Healthy => Ok($"{service.Name}: работает."),

                // Самый коварный случай: процесс жив, а проверка не проходит.
                // Назвать его «работает» значит уверять в исправности молчащей
                // трубы.
                ServiceHealth.Degraded => Warn(service.LastError is { Length: > 0 } err
                    ? $"{service.Name}: {code}{err}"
                    : $"{service.Name}: запущен, но не отвечает."),

                // Одиночный сбой супервизор сам перезапустит через пару секунд —
                // красную строку оставляем, но всплывающий отчёт предлагаем только
                // при повторных падениях, как в ProblemDetector.DetectFromState
                // (отчёт NZ-5CC0D7, 14.12).
                ServiceHealth.Dead => new DoctorCheck(
                    service.LastError is { Length: > 0 } died
                        ? $"{service.Name}: процесс умер — {code}{died}"
                        : $"{service.Name}: процесс умер.",
                    DoctorLevel.Bad,
                    OfferReport: service.RestartCount >= 2 && !externalConflict),

                // Попытки исчерпаны — поломка, и с причиной: до 22.10 здесь было
                // «остановлен» оговоркой, а winws2 из обсуждения №33 шесть раз
                // подряд падал с кодом 433, и «Диагностика» об этом молчала.
                ServiceHealth.Faulted => new DoctorCheck(
                    service.LastError is { Length: > 0 } last
                        ? $"{service.Name}: не поднимается — {code}{last}"
                        : $"{service.Name}: не поднимается, попытки перезапуска исчерпаны.",
                    DoctorLevel.Bad,
                    OfferReport: !externalConflict),
                _ => Warn($"{service.Name}: остановлен."),
            });
        }

        return lines;
    }

    public static IReadOnlyList<DoctorCheck> Mods(string? modsDirectory = null, string? statePath = null)
    {
        var installed = ModDiscovery.Scan(modsDirectory);

        if (installed.Count == 0)
            return [];

        var state = ModsState.Load(statePath);
        var lines = new List<DoctorCheck>();

        foreach (var mod in installed)
        {
            var version = mod.Manifest is { } m ? $" v{m.Version}" : string.Empty;

            if (mod.Problem is not null)
            {
                lines.Add(Warn($"Мод «{mod.DisplayName}»{version}: {mod.Problem}"));
                continue;
            }

            bool enabled = state.IsEnabled(mod.Id);
            var trust = state.TrustOf(mod.Id, mod.IntegritySha256);
            var trustName = trust switch
            {
                ModTrust.Official => "от автора",
                ModTrust.Approved => "одобрен",
                _ => "сторонний",
            };

            if (!enabled)
            {
                lines.Add(Ok(mod.HasCode
                    ? $"Мод «{mod.DisplayName}»{version} ({trustName}): выключен."
                    : $"Контентный мод «{mod.DisplayName}»{version}: выключен."));
                continue;
            }

            bool needsHash = mod.RequiresTrustConfirmation || state.IsTamperedCatalogMod(mod.Id, mod.IntegritySha256);

            if (needsHash && !state.IsHashTrusted(mod.Id, mod.IntegritySha256))
            {
                lines.Add(Warn($"Мод «{mod.DisplayName}»{version}: файлы мода изменились на диске, нужно повторное подтверждение."));
                continue;
            }

            if (!mod.HasCode)
            {
                var desc = mod.Content.Describe();
                lines.Add(mod.RequiresTrustConfirmation && trust == ModTrust.Unverified
                    ? Warn(string.IsNullOrEmpty(desc)
                        ? $"Сторонний контентный мод «{mod.DisplayName}»{version} включён — не проверялся автором NetZapret."
                        : $"Сторонний контентный мод «{mod.DisplayName}»{version} включён ({desc}) — не проверялся автором NetZapret.")
                    : Ok(string.IsNullOrEmpty(desc)
                        ? $"Контентный мод «{mod.DisplayName}»{version}: включён."
                        : $"Контентный мод «{mod.DisplayName}»{version}: включён ({desc})."));
                continue;
            }

            lines.Add(trust == ModTrust.Unverified
                ? Warn($"Сторонний мод «{mod.DisplayName}»{version} включён — не проверялся автором NetZapret.")
                : Ok($"Мод «{mod.DisplayName}»{version} ({trustName}): включён."));
        }

        return lines;
    }
}

using System.Net;
using System.Net.Sockets;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;

namespace NetZapret.Core.Connections;

/// <summary>Что дописано в список программы.</summary>
/// <param name="Program">Программа.</param>
/// <param name="ListPath">
/// Список: домены или адреса (<see cref="ProgramRoutes"/>) — или адреса игры
/// из каталога (<see cref="GameServerLearn"/>).
/// </param>
/// <param name="Value">Дописанное: имя или сеть.</param>
public sealed record ProgramLearned(string Program, string ListPath, string Value)
{
    public bool IsDomain => ListPath.EndsWith(".domains.txt", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Автопополнение маршрутов программ по «Наблюдению» (владелец 13.10).
/// </summary>
/// <remarks>
/// <para>
/// На каждое замеченное соединение программы с включённым автопополнением:
/// имя узнано — оно в список доменов, нет — сеть адреса в список адресов.
/// Имя — как пришло, без сведения к зоне: <c>eu.game.example</c> не тянет
/// за собой весь <c>example</c>, а на адресе CDN имя бывает чужим, и зона
/// увела бы чужие сайты.
/// </para>
/// <para>
/// Адрес — сетью /24 (IPv6 — /64), как голос Discord сетью /20
/// (<see cref="Services.DiscordVoiceLearn"/>): серверы игры стоят кучно,
/// и по одному адресу каждый новый матч был бы промахом и перезапуском.
/// Лишнее в такой сети пойдёт тем же путём и, скорее всего, откроется.
/// Не замерено — выбрано по образцу голоса.
/// </para>
/// <para>
/// Мимо: домашняя сеть, мультикаст, подставные адреса движка без имени
/// (198.18.0.0/15 — по ним не узнать, куда шли). Наблюдение видит только
/// соединения, пока оно идёт: автопополнение без него ничего не дописывает.
/// </para>
/// <para>
/// С 21.10 так же — серверы игр из каталога (<see cref="GameServerLearn"/>):
/// только адреса без имени, в список части игры. Маршрут программы с тем же
/// именем файла важнее — он выбор человека.
/// </para>
/// </remarks>
public sealed class ProgramRouteLearner
{
    /// <summary>Как часто перечитывать настройки и списки — человек мог их поправить.</summary>
    public static readonly TimeSpan Reread = TimeSpan.FromSeconds(15);

    /// <summary>Длина сети IPv4.</summary>
    public const int PrefixV4 = 24;

    /// <summary>Длина сети IPv6.</summary>
    public const int PrefixV6 = 64;

    private static readonly IpCidrRange Fake = IpCidrRange.Parse("198.18.0.0/15");

    private readonly string _settingsPath;
    private readonly string? _rulesPath;
    private readonly string? _root;
    private readonly Func<DateTime> _clock;
    private readonly Func<IReadOnlyList<LearnedGame>>? _games;
    private readonly object _gate = new();

    private Dictionary<string, Known> _known = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _dnsNetworks = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _dnsDomains = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _readAt = DateTime.MinValue;

    /// <param name="games">
    /// Игры, чьи серверы дописывать сейчас (<see cref="GameServerLearn.Active"/>);
    /// спрашивается при каждом перечитывании. Нет — только маршруты программ.
    /// </param>
    public ProgramRouteLearner(
        string? settingsPath = null,
        string? root = null,
        Func<DateTime>? clock = null,
        Func<IReadOnlyList<LearnedGame>>? games = null,
        string? rulesPath = null)
    {
        _settingsPath = settingsPath ?? AppSettings.DefaultPath;
        _rulesPath = rulesPath;
        _root = root;
        _clock = clock ?? (() => DateTime.UtcNow);
        _games = games;
    }

    private sealed class Known
    {
        public required string Program { get; init; }

        /// <summary>Куда имена; <c>null</c> — имена мимо (игра из каталога).</summary>
        public required string? DomainsList { get; init; }

        public required string AddressesList { get; init; }

        public HashSet<string> Domains { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<IpCidrRange> Networks { get; } = [];
    }

    /// <summary>
    /// Смотрит на соединение и дописывает, если оно новое для программы.
    /// </summary>
    /// <param name="decision">
    /// Что о соединении решили правила (у наблюдения оно уже есть). Решил
    /// человек — своим правилом, выбором в «Маршрутах», настройкой или
    /// нижним слоем российских зон — ничего не дописывается
    /// (<see cref="DecidedByPerson"/>).
    /// </param>
    /// <returns>Дописанное; <c>null</c> — ничего.</returns>
    public ProgramLearned? Observe(ConnectionEvent connection, RuleDecision? decision = null)
    {
        if (connection.ExecutableName is not { } name || connection.IsLoopback)
            return null;

        if (decision?.Rule is { } rule && DecidedByPerson(rule))
            return null;

        lock (_gate)
        {
            if (_clock() - _readAt >= Reread)
                Read();

            if (!_known.TryGetValue(name, out var known))
                return null;

            if (connection.RemoteAddress is not { } remote)
                return null;

            if (remote.IsIPv4MappedToIPv6)
                remote = remote.MapToIPv4();

            if (LocalNetworks.IsLocal(remote) || WatchContext.IsMulticast(remote))
                return null;

            // Обычный DNS (53) и DoT (853) в маршруты программы не учим никогда:
            // иначе программа завернёт системный/приложенческий DNS в VPN и накроет апстрим движка (20.12.2026).
            if (connection.RemotePort is 53 or 853)
                return null;

            if (Host(connection.Hostname) is { } host)
            {
                // DoH/DoT-резолверы в список доменов программы не добавляем: иначе в «Гибриде»
                // их домен получит FakeIP (dns.rules → fake), ломая прямой DoH-апстрим движка.
                if (IsCovered(_dnsDomains, host))
                    return null;

                if (known.DomainsList is not { } domains || IsCovered(known.Domains, host))
                    return null;

                ProgramRoutes.Append(domains, host, _root);
                known.Domains.Add(host);

                return new ProgramLearned(known.Program, domains, host);
            }

            if (Fake.Contains(remote) || known.Networks.Any(n => n.Contains(remote)))
                return null;

            var network = Network(remote);

            // Не записываем немаршрутизируемые сети вроде 0.0.0.0/24 или ::/64 (например от
            // ::2 с нулевыми старшими 64 битами): в route_address TUN они ломают CreateIpForwardEntry2 (NZ-3756A5).
            if (network.StartsWith("0.", StringComparison.Ordinal)
                || network.StartsWith("::/", StringComparison.Ordinal))
            {
                return null;
            }

            // Не добавляем /24 (или /64), накрывающую известный или настроенный DNS-резолвер:
            // иначе эта подсеть попадёт в tun-in.route_address и route.rules → proxy, перехватив прямой DNS.
            if (_dnsNetworks.Contains(network))
                return null;

            ProgramRoutes.Append(known.AddressesList, network, _root);
            known.Networks.Add(IpCidrRange.Parse(network));

            return new ProgramLearned(known.Program, known.AddressesList, network);
        }
    }

    /// <summary>
    /// Решено ли это имя или адрес человеком, а не списком программы и не заводским правилом.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Список программы учится всему, что программа открывает, а действует
    /// для всех программ: правило — по имени и адресу, не по процессу. Браузер
    /// «через VPN» выучил бы так каждый сайт, на который в нём зашли, и увёл
    /// бы его в туннель у всех (07.11, vk.com из Chrome). То, о чём человек уже
    /// решил, учить незачем: его решение и так сильнее списка программы
    /// (<see cref="RuleEngine.Tier"/>), а выученная строка только путала бы.
    /// </para>
    /// <para>
    /// Российские зоны (нижний слой, <see cref="RuZones"/>) — тоже решение:
    /// «напрямую, если нет других правил». Выученный в список программы
    /// <c>*.ru</c> стал бы как раз таким другим правилом.
    /// </para>
    /// </remarks>
    public static bool DecidedByPerson(RoutingRule rule) =>
        rule.Source is RuleSource.User or RuleSource.Setting or RuleSource.Fallback
        && !(rule.Match == MatchKind.HostList && ProgramRoutes.IsProgramList(rule.Value))
        // Единое правило «программа → VPN» в «Гибриде» как раз требует обучения своих списков
        // выборочного захвата; а «программа → напрямую/десинк» работает нативно и обучения не требует.
        && !(rule.Match == MatchKind.Process && rule.Mode == RoutingMode.Proxy);

    /// <summary>Сеть адреса, от её начала: «45.82.160.17» → «45.82.160.0/24».</summary>
    public static string Network(IPAddress address)
    {
        int prefix = address.AddressFamily == AddressFamily.InterNetworkV6 ? PrefixV6 : PrefixV4;
        return AddressInput.Normalize($"{address}/{prefix}") ?? address.ToString();
    }

    /// <summary>Имя без точки в конце и в нижнем регистре; адрес вместо имени — не имя.</summary>
    private static string? Host(string? hostname)
    {
        var host = hostname?.Trim().TrimEnd('.').ToLowerInvariant();

        return string.IsNullOrEmpty(host) || IPAddress.TryParse(host, out _) || !host.Contains('.')
            ? null
            : host;
    }

    /// <summary>Проверяет за O(глубина поддоменов), покрыт ли домен или любой его родитель множеством зон.</summary>
    private static bool IsCovered(HashSet<string> zones, string host)
    {
        if (zones.Count == 0)
            return false;

        if (zones.Contains(host))
            return true;

        int dot = host.IndexOf('.');
        while (dot >= 0 && dot + 1 < host.Length)
        {
            if (zones.Contains(host[(dot + 1)..]))
                return true;

            dot = host.IndexOf('.', dot + 1);
        }

        return false;
    }

    private void Read()
    {
        _readAt = _clock();

        var known = new Dictionary<string, Known>(StringComparer.OrdinalIgnoreCase);
        var settings = AppSettings.Load(_settingsPath);
        var customDnsPath = Path.GetDirectoryName(_settingsPath) is { Length: > 0 } settingsDir
            ? Path.Combine(settingsDir, "dns.user.json")
            : Path.Combine("config", "dns.user.json");
        var (dnsNetworks, dnsDomains) = KnownDnsResolvers.Collect(settings, customDnsPath);

        // 1. Новые единые правила «программа → VPN» в «Гибриде»: списки доменов/адресов
        //    пополняются для выборочного захвата в TUN, пока включено автопополнение.
        var rulesPath = _rulesPath
            ?? (Path.GetDirectoryName(_settingsPath) is { Length: > 0 } dir
                ? Path.Combine(dir, "rules.user.yaml")
                : UserRulesFile.DefaultPath);

        IReadOnlyList<UserRuleEntry> userRules = [];
        try
        {
            if (File.Exists(rulesPath))
                userRules = RulesShare.Read(rulesPath);
        }
        catch (Exception)
        {
            userRules = [];
        }

        if (settings.Mode == OperatingMode.Selective && settings.TunnelCarriesRoutes)
        {
            foreach (var rule in userRules)
            {
                if (!rule.Enabled || rule.Off || rule.Match != MatchKind.Process || rule.Mode != RoutingMode.Proxy)
                    continue;

                if (ProgramRoutes.Normalize(rule.Value) is not { } program
                    || !ProgramRoutes.IsAutoFillEnabled(settings, program)
                    || known.ContainsKey(program))
                {
                    continue;
                }

                known[program] = LoadKnown(program);
            }
        }

        // 2. Устаревшие (смешанные) папки из settings.ProgramRoutes без единого правила по процессу.
        foreach (var route in settings.ProgramRoutes.Where(p => p.AutoFill))
        {
            if (known.ContainsKey(route.Program))
                continue;

            if (userRules.Any(e => e.Match == MatchKind.Process && ProgramRoutes.Same(e.Value, route.Program)))
                continue;

            known[route.Program] = LoadKnown(route.Program);
        }

        foreach (var game in Games())
        {
            if (known.ContainsKey(game.Program))
                continue;

            var entry = new Known { Program = game.Program, DomainsList = null, AddressesList = game.List };

            ReadNetworks(entry);
            known[game.Program] = entry;
        }

        _dnsNetworks = dnsNetworks;
        _dnsDomains = dnsDomains;
        _known = known;
    }

    private Known LoadKnown(string program)
    {
        var entry = new Known
        {
            Program = program,
            DomainsList = ProgramRoutes.DomainsPath(program),
            AddressesList = ProgramRoutes.AddressesPath(program),
        };

        foreach (var domain in ProgramRoutes.Entries(entry.DomainsList, _root))
        {
            if (AddressInput.Normalize(domain) is null)
                entry.Domains.Add(domain);
        }

        ReadNetworks(entry);
        return entry;
    }

    /// <summary>Игры к пополнению; не прочитались правила — никаких, до следующего раза.</summary>
    private IReadOnlyList<LearnedGame> Games()
    {
        try
        {
            return _games?.Invoke() ?? [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    private void ReadNetworks(Known entry)
    {
        foreach (var line in ProgramRoutes.Entries(entry.AddressesList, _root))
        {
            if (AddressInput.Normalize(line) is not { } address)
                continue;

            try
            {
                entry.Networks.Add(IpCidrRange.Parse(address));
            }
            catch (RuleConfigurationException)
            {
                // Строка, которую движок не поймёт, — не наша забота здесь.
            }
        }
    }
}

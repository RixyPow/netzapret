using NetZapret.Core.Connections;

namespace NetZapret.Core.Rules;

/// <summary>
/// Прогоняет соединение через набор правил и возвращает решение.
/// </summary>
/// <remarks>
/// <para>
/// Приоритет — как задан в ТЗ: сперва все <see cref="MatchKind.Process"/>,
/// затем <see cref="MatchKind.Domain"/>, затем <see cref="MatchKind.Ip"/>,
/// затем default. Внутри класса сохраняется порядок из файла. Сортировка
/// делается один раз в <see cref="Build"/>, а не на каждом соединении.
/// </para>
/// <para>
/// Класс не имеет изменяемого состояния и рассчитан на вызов из нескольких
/// потоков: WFP-подписка отдаёт события из своего пула.
/// </para>
/// </remarks>
public sealed class RuleEngine
{
    private readonly RuleSet _ruleSet;
    private FastIndex? _fastIndex;

    public RuleEngine(RuleSet ruleSet)
    {
        _ruleSet = ruleSet;
    }

    public RuleSet RuleSet => _ruleSet;

    /// <summary>
    /// Собирает движок из сырого списка правил: валидирует, компилирует шаблоны
    /// и раскладывает по приоритету.
    /// </summary>
    public static RuleEngine Build(
        IEnumerable<RoutingRule> rules,
        RoutingMode defaultMode,
        string? defaultServer = null,
        OperatingMode operating = OperatingMode.Selective)
    {
        // Выключенные правила отбрасываются здесь: дальше по конвейеру они
        // только мешали бы — попадали в конфиг движка и в подсчёты. Правило
        // «выключено» (RoutingRule.Off) — тоже: оно лишь гасит базовое
        // правило того же списка (RuleSetLoader.LoadLayered), а само
        // никуда не ведёт.
        var ordered = rules.Where(r => r.Enabled && !r.Off).ToList();

        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i].Ordinal = i;
            ordered[i].Compile();
        }

        // OrderBy устойчив в LINQ-to-objects, поэтому порядок внутри одной
        // группы останется таким же, как в файле. Сортировка двухуровневая:
        // сперва класс совпадения, затем слой — выбор человека проверяется
        // раньше заводской настройки того же класса.
        //
        // Третий уровень — своё имя раньше списка сервиса. Оба доменные
        // и оба выбор человека, и прежде решал порядок в файле: списки
        // сервисов пишутся книгой маршрутов выше, свои домены — ниже, и
        // «*.downloads.claude.ai → через VPN» молча проигрывал списку Claude
        // «напрямую», а «*.crunchyroll.com → через VPN» — списку Crunchyroll.
        // Решение владельца 23.09: своё правило побеждает. Имя, названное
        // человеком поимённо, — это и есть его выбор для этого имени.
        var sorted = PartOrder.Apply(ordered
            .OrderBy(r => Tier(r.Match, r.Source, r.Value))
            .ToList(), defaultMode);

        return new RuleEngine(new RuleSet
        {
            Rules = sorted,
            DefaultMode = defaultMode,
            DefaultServer = defaultServer,
            Operating = operating,
        });
    }

    /// <summary>Группа нижнего слоя — больше любой группы обычных классов.</summary>
    public const int FallbackTier = 100;

    /// <summary>
    /// Группа, внутри которой решает порядок в файле; меньше — раньше.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Три уровня сортировки из <see cref="Build"/> одним числом: класс
    /// совпадения, слой, своё имя раньше списка. Вынесено затем, чтобы
    /// перестановка в «Порядке вычисления» спрашивала то же, чем сортирует
    /// движок. Своя копия условия в окне разошлась бы с этой молча —
    /// и окно разрешало бы перетаскивать туда, где порядок ничего не решает.
    /// </para>
    /// <para>
    /// Свой список (<see cref="OwnLists"/>) идёт наравне со своим именем.
    /// С 26.09 свой домен — это файл, а не domain-правило, и без этой
    /// оговорки он встал бы в одну группу со списками сервисов и мог бы им
    /// проиграть — вопреки решению владельца от 23.09.
    /// </para>
    /// </remarks>
    public static int Tier(MatchKind match, RuleSource source, string? value = null)
    {
        // Нижний слой (RuZones, 15.10) — после всех классов, и адресных тоже:
        // «если нет никаких других правил» значит и своих по адресу.
        if (source == RuleSource.Fallback)
            return FallbackTier;

        bool user = source == RuleSource.User;
        bool ownName = match is MatchKind.Domain or MatchKind.Process
            || (match == MatchKind.HostList && OwnLists.IsOwn(value));

        // Правила из настроек («Прятать VPN», VpnHiding) — сразу за своими
        // именами и раньше своих списков. Стояли наравне с заводскими, то есть
        // после списков: 14.10 у владельца «*.checkip.amazonaws.com → напрямую»
        // перекрывал его же amazon.txt, и с Amazon «через VPN» приложение
        // узнало бы свой адрес уже через туннель — ровно то, от чего прячем.
        // Имя, вписанное человеком поимённо, остаётся сильнее (решение 23.09).
        //
        // Список программы (ProgramRoutes) — после всех выборов человека
        // и раньше заводских правил (08.11). Его пополняет «Наблюдение» тем,
        // что программа открыла, а не человек: Chrome «через VPN» выучил
        // vk.com, список программы стоял в файле первым и в той же группе,
        // что свои имена, — и «vk.com → напрямую» человека проигрывал ему,
        // vk у всех браузеров шёл через VPN (вопрос в чате 07.11).
        bool program = match == MatchKind.HostList && ProgramRoutes.IsProgramList(value);

        int layer = source == RuleSource.Setting ? 1
            : user ? (program ? 3 : ownName ? 0 : 2)
            : 4;

        return MatchKindPriority.Of(match) * 5 + layer;
    }

    /// <summary>
    /// Решает, куда направить соединение.
    /// </summary>
    public RuleDecision Evaluate(ConnectionEvent connection)
    {
        // Loopback и локальные сети никогда не уводим в туннель: для loopback это
        // гарантированная петля, если в TUN попадёт трафик самого sing-box, а для
        // LAN — потеря доступа к роутеру и принтерам.
        bool isLocal = connection.IsLoopback
            || (connection.RemoteAddress is not null && LocalNetworks.IsLocal(connection.RemoteAddress));

        if (isLocal)
        {
            return new RuleDecision
            {
                Mode = RoutingMode.Direct,
                Rule = null,
                Reason = connection.IsLoopback ? "loopback (жёсткое исключение)" : "локальная сеть (жёсткое исключение)",
            };
        }

        switch (_ruleSet.Operating)
        {
            case OperatingMode.Off:
                return new RuleDecision
                {
                    Mode = RoutingMode.Direct,
                    Rule = null,
                    Reason = "режим off — правила не вычисляются",
                };

            // «Без исключений» — единственный режим, где правила не смотрятся
            // вовсе. Прежде так вёл себя ProxyAll, то есть «кроме РФ»: он
            // отправлял в туннель и российские сервисы, ради исключения
            // которых и заведён. А ProxyStrict, чьё назначение как раз
            // не знать исключений, правила читал. Названия и поведение
            // стояли наоборот.
            case OperatingMode.ProxyStrict:
                return new RuleDecision
                {
                    Mode = RoutingMode.Proxy,
                    Rule = null,
                    Server = _ruleSet.DefaultServer,
                    Reason = "режим «всё через VPN без исключений» — правила не смотрятся",
                };
        }

        var evalHost = RoutingRule.NormalizeHost(connection.Hostname);

        var fast = GetOrBuildFastIndex();
        if (fast is not null)
            return EvaluateFast(fast, connection, evalHost);

        bool sawUnevaluableDomain = false;

        foreach (var rule in _ruleSet.Rules)
        {
            if (string.IsNullOrEmpty(evalHost)
                && (rule.Match == MatchKind.Domain
                    || (rule.Match == MatchKind.HostList && rule.HostListDomains.Count > 0 && rule.HostListCidrs.Count == 0)))
            {
                sawUnevaluableDomain = true;
                continue;
            }

            if (string.IsNullOrEmpty(evalHost) && rule.Match == MatchKind.HostList && rule.HostListDomains.Count > 0)
                sawUnevaluableDomain = true;

            if (!rule.Matches(connection, out var reason))
                continue;

            return MakeDecision(rule, reason, sawUnevaluableDomain);
        }

        return RuleDecision.FromDefault(_ruleSet, sawUnevaluableDomain);
    }

    private RuleDecision MakeDecision(RoutingRule rule, string reason, bool sawUnevaluableDomain)
    {
        // В «кроме РФ» десинк уступает туннелю. Правило, написанное ради
        // обхода, в этом режиме означает лишь «этот сервис закрыт», а как
        // его открывать, решает режим: туннель справляется со всем, с чем
        // справляется десинк, и ещё с отказом по стране. Исключения —
        // правила «напрямую», ради которых режим и назван «кроме РФ».
        var mode = _ruleSet.Operating == OperatingMode.ProxyAll && rule.Mode == RoutingMode.Desync
            ? RoutingMode.Proxy
            : rule.Mode;

        return new RuleDecision
        {
            Mode = mode,
            Rule = rule,
            Server = mode == RoutingMode.Proxy ? rule.Server ?? _ruleSet.DefaultServer : null,
            Reason = reason,
            HadUnevaluableDomainRules = sawUnevaluableDomain,
        };
    }

    private FastIndex? GetOrBuildFastIndex()
    {
        var rules = _ruleSet.Rules;
        if (rules.Count < 4)
            return null;

        // Списки правил догружаются после сборки движка (RuleSetExpander.Expand):
        // версия — сумма монотонных счётчиков правил, и любая догрузка её меняет.
        long version = 0;
        for (int i = 0; i < rules.Count; i++)
            version += rules[i].MutationVersion;

        var current = Volatile.Read(ref _fastIndex);
        if (current is not null && current.Version == version)
            return current;

        var built = FastIndex.Build(rules, version);
        Volatile.Write(ref _fastIndex, built);
        return built;
    }

    private RuleDecision EvaluateFast(FastIndex fast, ConnectionEvent connection, string? evalHost)
    {
        var rules = _ruleSet.Rules;
        int bestIdx = int.MaxValue;
        string? bestReason = null;

        if (connection.ExecutablePath is not null)
        {
            var procIndices = fast.ProcessIndices;
            for (int i = 0; i < procIndices.Length; i++)
            {
                int idx = procIndices[i];
                if (rules[idx].Matches(connection, out var r))
                {
                    bestIdx = idx;
                    bestReason = r;
                    break;
                }
            }
        }

        if (!string.IsNullOrEmpty(evalHost))
        {
            var hostSpan = evalHost.AsSpan();
            if (fast.ExactDomains.TryGetExact(hostSpan, out int exactIdx) && exactIdx < bestIdx)
            {
                bestIdx = exactIdx;
                bestReason = null;
            }

            int zoneIdx = fast.SuffixZones.FirstCovering(hostSpan);
            if (zoneIdx >= 0 && zoneIdx < bestIdx)
            {
                bestIdx = zoneIdx;
                bestReason = null;
            }

            // Зоны списков имён — в их собственных (общих между движками) индексах,
            // без копирования 117 тысяч зон реестра в каждый движок.
            var hostTries = fast.HostListTries;
            for (int i = 0; i < hostTries.Length; i++)
            {
                var (idx, trie) = hostTries[i];
                if (idx >= bestIdx)
                    break;

                if (trie.ContainsCovering(hostSpan))
                {
                    bestIdx = idx;
                    bestReason = null;
                    break;
                }
            }

            var fallback = fast.FallbackIndices;
            for (int i = 0; i < fallback.Length; i++)
            {
                int idx = fallback[i];
                if (idx >= bestIdx)
                    break;

                if (rules[idx].Matches(connection, out var r))
                {
                    bestIdx = idx;
                    bestReason = r;
                    break;
                }
            }

            if (bestIdx == int.MaxValue)
                return RuleDecision.FromDefault(_ruleSet, false);

            var winner = rules[bestIdx];
            bestReason ??= winner.Match == MatchKind.Domain
                ? $"domain {evalHost} ~ {winner.Value}"
                : $"domain {evalHost} в списке {winner.Value}";

            return MakeDecision(winner, bestReason, sawUnevaluableDomain: false);
        }

        var ipOnly = fast.IpOnlyIndices;
        for (int i = 0; i < ipOnly.Length; i++)
        {
            int idx = ipOnly[i];
            if (idx >= bestIdx)
                break;

            if (rules[idx].Matches(connection, out var r))
            {
                bestIdx = idx;
                bestReason = r;
                break;
            }
        }

        if (bestIdx == int.MaxValue)
            return RuleDecision.FromDefault(_ruleSet, fast.FirstUnevaluableDomainIndex < int.MaxValue);

        var matchedRule = rules[bestIdx];
        bool sawUnevaluable = fast.FirstUnevaluableDomainIndex < bestIdx
            || (matchedRule.Match == MatchKind.HostList && matchedRule.HostListDomains.Count > 0);

        return MakeDecision(matchedRule, bestReason!, sawUnevaluable);
    }

    private sealed class FastIndex
    {
        public required long Version { get; init; }
        public required (int Index, DomainTrie Trie)[] HostListTries { get; init; }
        public required int[] ProcessIndices { get; init; }
        public required int[] FallbackIndices { get; init; }
        public required int[] IpOnlyIndices { get; init; }
        public required DomainTrie ExactDomains { get; init; }
        public required DomainTrie SuffixZones { get; init; }
        public required int FirstUnevaluableDomainIndex { get; init; }

        public static FastIndex Build(IReadOnlyList<RoutingRule> rules, long version)
        {
            var process = new List<int>();
            var fallback = new List<int>();
            var ipOnly = new List<int>();
            var hostTries = new List<(int, DomainTrie)>();
            int exactEstimate = 0;
            int zoneEstimate = 0;

            for (int i = 0; i < rules.Count; i++)
            {
                var r = rules[i];
                if (r.Match == MatchKind.Domain && r.CompiledGlob is { } g)
                {
                    if (g.IsExact) exactEstimate++;
                    else if (g.IsDomainSuffix) zoneEstimate++;
                }
            }

            var exactDomains = new DomainTrie(Math.Max(16, exactEstimate));
            var suffixZones = new DomainTrie(Math.Max(16, zoneEstimate));
            int firstUnevaluable = int.MaxValue;

            for (int i = 0; i < rules.Count; i++)
            {
                var r = rules[i];
                switch (r.Match)
                {
                    case MatchKind.Process:
                        process.Add(i);
                        break;

                    case MatchKind.Domain:
                        if (firstUnevaluable == int.MaxValue)
                            firstUnevaluable = i;

                        if (r.CompiledGlob is { IsExact: true } exactGlob)
                            exactDomains.AddMin(exactGlob.Literal, i);
                        else if (r.CompiledGlob is { IsDomainSuffix: true } suffixGlob)
                            suffixZones.AddMin(suffixGlob.Literal, i);
                        else
                            fallback.Add(i);
                        break;

                    case MatchKind.HostList:
                        if (r.HostListDomains.Count > 0 && firstUnevaluable == int.MaxValue)
                            firstUnevaluable = i;

                        if (r.HostZoneTrie is { Count: > 0 } trie)
                            hostTries.Add((i, trie));

                        if ((r.HostGlobs is { Count: > 0 }) || r.HasHostCidrs)
                            fallback.Add(i);

                        if (r.HasHostCidrs)
                            ipOnly.Add(i);
                        break;

                    case MatchKind.Ip:
                    case MatchKind.IpSet:
                        fallback.Add(i);
                        ipOnly.Add(i);
                        break;
                }
            }

            return new FastIndex
            {
                Version = version,
                HostListTries = hostTries.ToArray(),
                ProcessIndices = process.ToArray(),
                FallbackIndices = fallback.ToArray(),
                IpOnlyIndices = ipOnly.ToArray(),
                ExactDomains = exactDomains,
                SuffixZones = suffixZones,
                FirstUnevaluableDomainIndex = firstUnevaluable,
            };
        }
    }

    /// <summary>Возвращает движок с заменённой секцией перехвата.</summary>
    internal RuleEngine WithCapture(IReadOnlyList<string> capture) =>
        new(_ruleSet with { CaptureEntries = capture });
}

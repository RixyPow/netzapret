using NetZapret.Core.Services;

namespace NetZapret.Core.Rules;

/// <summary>Вид перекрытия правил в порядке вычисления.</summary>
public enum RouteShadowKind
{
    /// <summary>Более широкая зона выше поддомена с другим режимом/DNS/рецептом/пулом.</summary>
    Subdomain,

    /// <summary>Маска <c>*.domain</c> выше точного правила <c>domain</c>.</summary>
    ExactUnderWildcard,

    /// <summary>Два правила на один и тот же домен/зону с разными настройками (перестановка не снимет дубль).</summary>
    ExactOverlap,

    /// <summary>Взаимный конфликт списков (цикл): каждый список содержит поддомены из другого.</summary>
    MutualCycle,
}

/// <summary>Одно обнаруженное перекрытие в порядке вычисления правил.</summary>
public sealed record RouteShadowConflict
{
    /// <summary>Порядковый номер перекрытого правила в движке (1-based для показа человеку).</summary>
    public required int ShadowedPosition { get; init; }

    /// <summary>Индекс перекрытого правила в <c>rules.user.yaml</c>; <c>-1</c> — не пользовательское.</summary>
    public int ShadowedUserIndex { get; init; } = -1;

    /// <summary>Тип перекрытого правила.</summary>
    public required MatchKind ShadowedMatch { get; init; }

    /// <summary>Значение перекрытого правила (домен или путь к списку).</summary>
    public required string ShadowedValue { get; init; }

    /// <summary>Порядковый номер перекрывающего правила в движке (1-based).</summary>
    public required int BlockerPosition { get; init; }

    /// <summary>Индекс перекрывающего правила в <c>rules.user.yaml</c>; <c>-1</c> — не пользовательское.</summary>
    public int BlockerUserIndex { get; init; } = -1;

    /// <summary>Тип перекрывающего правила.</summary>
    public required MatchKind BlockerMatch { get; init; }

    /// <summary>Значение перекрывающего правила.</summary>
    public required string BlockerValue { get; init; }

    /// <summary>Пример перекрываемого домена (например, <c>bm1.osu.ppy.sh</c>).</summary>
    public required string SampleDomain { get; init; }

    /// <summary>Домен/зона перекрывающего правила (например, <c>osu.ppy.sh</c>).</summary>
    public required string BlockerDomain { get; init; }

    /// <summary>Сколько доменов перекрытого правила затронуто этой парой правил.</summary>
    public int AffectedCount { get; init; } = 1;

    /// <summary>Вид перекрытия.</summary>
    public required RouteShadowKind Kind { get; init; }

    /// <summary>Оба правила лежат в одном слое <see cref="RuleEngine.Tier"/> (перестановка возможна).</summary>
    public required bool SameTier { get; init; }

    /// <summary>Может ли автопочинка снять конфликт перестановкой правил.</summary>
    public required bool CanAutoFix { get; init; }

    /// <summary>Понятное пояснение конфликта для человека.</summary>
    public required string Reason { get; init; }
}

/// <summary>Итог анализа перекрытий порядка вычисления.</summary>
public sealed record RouteShadowReport(
    IReadOnlyList<RouteShadowConflict> Conflicts,
    IReadOnlyList<RouteShadowConflict> Cycles)
{
    public static RouteShadowReport Empty { get; } = new([], []);

    public bool HasConflicts => Conflicts.Count > 0;

    public int AutoFixableCount => Conflicts.Count(c => c.CanAutoFix);

    public bool CanAutoFix => AutoFixableCount > 0;
}

/// <summary>Итог автоматического исправления порядка пользовательских правил.</summary>
public sealed record RouteOrderFixResult(
    int MovedCount,
    IReadOnlyList<RouteShadowConflict> RemainingConflicts,
    IReadOnlyList<RouteShadowConflict> Cycles);

/// <summary>
/// Детектор перекрытий приоритетов (Shadowing Detection) и топологическая «Автопочинка»
/// порядка пользовательских правил с защитой от взаимных циклов между списками.
/// </summary>
/// <remarks>
/// <para>
/// Движок проверяет правила сверху вниз (<c>first match wins</c>) внутри слоёв
/// <see cref="RuleEngine.Tier"/>. Если более общее правило (например, <c>osu.ppy.sh</c> или
/// <c>*.osu.ppy.sh</c>) стоит выше более специфичного (<c>bm1.osu.ppy.sh</c>) и отличается
/// режимом маршрутизации, точечным DNS, пулом VPN или рецептом десинка, нижнее правило для
/// этого поддомена никогда не сработает.
/// </para>
/// <para>
/// Проверка строится через суффиксный индекс за линейное время от числа доменов и пропускает
/// фоновые и массовые списки (<see cref="RuleSource.Fallback"/>, <see cref="ServicePart.Bulk"/>)
/// как цели перекрытия, чтобы не плодить шум вокруг <c>russia-blacklist.txt</c> и <c>RuZones</c>.
/// Автопочинка переставляет записи строго внутри своего слоя <see cref="RuleEngine.Tier"/>
/// с сохранением относительного порядка неконфликтующих строк (Kahn + очередь по исходному индексу),
/// а взаимные циклы между списками оставляет на месте и подсвечивает явно.
/// </para>
/// </remarks>
public static class RouteShadowing
{
    private static readonly Lazy<HashSet<string>> BulkLists = new(() =>
        ServiceCatalog.All
            .SelectMany(s => s.Parts)
            .Where(p => p.Bulk)
            .Select(p => NormalizeList(p.List))
            .ToHashSet(StringComparer.OrdinalIgnoreCase));

    private readonly record struct DomainPattern(string Domain, bool IsZone);

    private sealed record RuleInfo(
        int Index,
        RoutingRule Rule,
        int Tier,
        int UserIndex,
        bool IsBulk,
        IReadOnlyList<DomainPattern> Patterns);

    /// <summary>
    /// Ищет перекрытия приоритетов в собранном <paramref name="ruleSet"/>.
    /// </summary>
    public static RouteShadowReport Analyze(RuleSet ruleSet, IReadOnlyList<UserRuleEntry>? userEntries = null)
    {
        var rules = ruleSet.Rules;
        if (rules.Count < 2)
            return RouteShadowReport.Empty;

        var own = userEntries ?? [];

        // Находим последнее пользовательское доменное/списочное правило (не bulk):
        // правила ниже него (в том числе базовый russia-blacklist.txt на 117 тыс. строк)
        // никого из пользовательских правил перекрыть не могут, поэтому их не индексируем.
        int lastUserDomainIndex = -1;
        for (int i = rules.Count - 1; i >= 0; i--)
        {
            var r = rules[i];
            if (r.Source == RuleSource.User
                && r.Match is MatchKind.Domain or MatchKind.HostList
                && !IsBulkList(r))
            {
                lastUserDomainIndex = i;
                break;
            }
        }

        if (lastUserDomainIndex < 0)
            return RouteShadowReport.Empty;

        var infos = new List<RuleInfo>();
        for (int i = 0; i <= lastUserDomainIndex; i++)
        {
            var r = rules[i];
            if (r.Source == RuleSource.Fallback || r.Match is not (MatchKind.Domain or MatchKind.HostList))
                continue;

            var patterns = ExtractPatterns(r);
            if (patterns.Count == 0)
                continue;

            int userIdx = r.Source != RuleSource.User
                ? -1
                : userEntries is null
                    ? i
                    : FindUserIndex(own, r.Match, r.Value);
            int tier = RuleEngine.Tier(r.Match, r.Source, r.Value);
            infos.Add(new RuleInfo(i, r, tier, userIdx, IsBulkList(r), patterns));
        }

        if (infos.Count < 2)
            return RouteShadowReport.Empty;

        // 1. Сначала строим граф строгих зависимостей (U должен быть выше V) среди пользовательских
        // правил одного слоя — чтобы заранее выделить взаимные циклы (SCC размера >= 2).
        var (tierGraphs, cyclePairs, cycleNodeIndices) = BuildSameTierGraphs(infos);

        // 2. Суффиксный индекс по всем правилам выше проверяемого (линейный проход сверху вниз).
        var zoneProviders = new Dictionary<string, List<RuleInfo>>(StringComparer.OrdinalIgnoreCase);
        var exactProviders = new Dictionary<string, List<RuleInfo>>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new List<RouteShadowConflict>();
        var cycleConflicts = new List<RouteShadowConflict>();
        var reportedCyclePairs = new HashSet<(int, int)>();

        void IndexRule(RuleInfo info)
        {
            foreach (var p in info.Patterns)
            {
                var map = p.IsZone ? zoneProviders : exactProviders;
                if (!map.TryGetValue(p.Domain, out var list))
                {
                    list = [];
                    map[p.Domain] = list;
                }

                list.Add(info);
            }
        }

        foreach (var target in infos)
        {
            if (target.Rule.Source == RuleSource.User && !target.IsBulk)
            {
                // Собираем перекрытия для target от уже проиндексированных правил выше него,
                // схлопывая повторы по паре (blocker, target).
                var byBlocker = new Dictionary<int, (RuleInfo Blocker, RouteShadowKind Kind, string Sample, string BlockerDomain, int Count)>();

                void RecordHit(RuleInfo blocker, RouteShadowKind kind, string sample, string blockerDomain)
                {
                    if (!RulesDiffer(blocker.Rule, target.Rule))
                        return;

                    // Штатные переопределения не являются ошибкой порядка:
                    // 1) Своё точечное правило (например *.instagram.com в Tier 5) поверх списка сервиса
                    //    из каталога (config/lists/instagram.txt в Tier 7) — намеренное переопределение.
                    // 2) Точное пересечение двух заводских списков каталога (discord-api/discord,
                    //    youtube/google) — общие вспомогательные домены сервисов, пользователь их не правил.
                    if (kind == RouteShadowKind.ExactOverlap)
                    {
                        bool targetIsCatalog = target.Rule.Match == MatchKind.HostList && !OwnLists.IsOwn(target.Rule.Value);
                        bool blockerIsCatalog = blocker.Rule.Match == MatchKind.HostList && !OwnLists.IsOwn(blocker.Rule.Value);

                        if (targetIsCatalog && (blocker.Tier < target.Tier || blockerIsCatalog))
                            return;
                    }

                    if (byBlocker.TryGetValue(blocker.Index, out var prev))
                    {
                        // Строгий конфликт (поддомен / exact-под-wildcard) приоритетнее ExactOverlap.
                        var bestKind = PriorityOf(kind) < PriorityOf(prev.Kind) ? kind : prev.Kind;
                        byBlocker[blocker.Index] = (
                            blocker,
                            bestKind,
                            PriorityOf(kind) < PriorityOf(prev.Kind) ? sample : prev.Sample,
                            PriorityOf(kind) < PriorityOf(prev.Kind) ? blockerDomain : prev.BlockerDomain,
                            prev.Count + 1);
                    }
                    else
                    {
                        byBlocker[blocker.Index] = (blocker, kind, sample, blockerDomain, 1);
                    }
                }

                foreach (var pat in target.Patterns)
                {
                    // Строгие родительские зоны (bm1.osu.ppy.sh -> osu.ppy.sh -> ppy.sh).
                    foreach (var parent in StrictParentZones(pat.Domain))
                    {
                        if (zoneProviders.TryGetValue(parent, out var blockers))
                        {
                            foreach (var b in blockers)
                                RecordHit(b, RouteShadowKind.Subdomain, pat.Domain, parent);
                        }
                    }

                    // Точное совпадение домена: зона выше точного домена (ExactUnderWildcard)
                    // или одинаковая точность (ExactOverlap).
                    if (!pat.IsZone && zoneProviders.TryGetValue(pat.Domain, out var wildBlockers))
                    {
                        foreach (var b in wildBlockers)
                            RecordHit(b, RouteShadowKind.ExactUnderWildcard, pat.Domain, pat.Domain);
                    }

                    var sameMap = pat.IsZone ? zoneProviders : exactProviders;
                    if (sameMap.TryGetValue(pat.Domain, out var exactBlockers))
                    {
                        foreach (var b in exactBlockers)
                            RecordHit(b, RouteShadowKind.ExactOverlap, pat.Domain, pat.Domain);
                    }
                }

                foreach (var hit in byBlocker.Values.OrderBy(h => h.Blocker.Index))
                {
                    var blocker = hit.Blocker;
                    bool sameTier = blocker.Tier == target.Tier;
                    bool bothUser = blocker.Rule.Source == RuleSource.User && blocker.UserIndex >= 0 && target.UserIndex >= 0;
                    bool isStrict = hit.Kind is RouteShadowKind.Subdomain or RouteShadowKind.ExactUnderWildcard;
                    bool inCycle = sameTier && bothUser
                        && cycleNodeIndices.Contains(blocker.Index)
                        && cycleNodeIndices.Contains(target.Index)
                        && cyclePairs.Contains(OrderedPair(blocker.Index, target.Index));

                    if (inCycle)
                    {
                        if (reportedCyclePairs.Add(OrderedPair(blocker.Index, target.Index)))
                        {
                            var c1 = MakeCycleConflict(target, blocker, hit.Sample, hit.BlockerDomain, hit.Count);
                            var c2 = MakeCycleConflict(blocker, target, hit.BlockerDomain, hit.Sample, hit.Count);
                            conflicts.Add(c1);
                            conflicts.Add(c2);
                            cycleConflicts.Add(c1);
                            cycleConflicts.Add(c2);
                        }
                        continue;
                    }

                    // Если узел состоит в цикле своего слоя с кем-то ещё, автопочинка его не трогает.
                    bool canAutoFix = isStrict
                        && sameTier
                        && bothUser
                        && !cycleNodeIndices.Contains(blocker.Index)
                        && !cycleNodeIndices.Contains(target.Index);

                    conflicts.Add(new RouteShadowConflict
                    {
                        ShadowedPosition = target.Index + 1,
                        ShadowedUserIndex = target.UserIndex,
                        ShadowedMatch = target.Rule.Match,
                        ShadowedValue = target.Rule.Value,
                        BlockerPosition = blocker.Index + 1,
                        BlockerUserIndex = blocker.UserIndex,
                        BlockerMatch = blocker.Rule.Match,
                        BlockerValue = blocker.Rule.Value,
                        SampleDomain = hit.Sample,
                        BlockerDomain = hit.BlockerDomain,
                        AffectedCount = hit.Count,
                        Kind = hit.Kind,
                        SameTier = sameTier,
                        CanAutoFix = canAutoFix,
                        Reason = FormatReason(blocker, target, hit.Kind, hit.Sample, hit.BlockerDomain, hit.Count, sameTier, bothUser, canAutoFix),
                    });
                }
            }

            IndexRule(target);
        }

        // Добавляем взаимные циклы, в которых оба правила не пересеклись по индексу выше
        // (например, 3-сторонний цикл A -> B -> C -> A, где ребро замыкается снизу вверх).
        foreach (var (uIdx, vIdx) in cyclePairs.OrderBy(p => p.Item1).ThenBy(p => p.Item2))
        {
            if (!reportedCyclePairs.Add((uIdx, vIdx)))
                continue;

            var u = infos.First(i => i.Index == uIdx);
            var v = infos.First(i => i.Index == vIdx);
            var sampleU = FindSampleSubdomain(u, v) ?? u.Patterns[0].Domain;
            var sampleV = FindSampleSubdomain(v, u) ?? v.Patterns[0].Domain;

            var c1 = MakeCycleConflict(u, v, sampleU, sampleV, 1);
            var c2 = MakeCycleConflict(v, u, sampleV, sampleU, 1);
            conflicts.Add(c1);
            conflicts.Add(c2);
            cycleConflicts.Add(c1);
            cycleConflicts.Add(c2);
        }

        return new RouteShadowReport(conflicts, cycleConflicts);
    }

    /// <summary>
    /// Автоматически перестраивает порядок пользовательских правил в <paramref name="file"/>
    /// (топологическая сортировка внутри каждого слоя <see cref="RuleEngine.Tier"/>),
    /// поднимая более специфичные правила выше общих и сохраняя относительный порядок остальных.
    /// </summary>
    /// <remarks>
    /// Файл на диск не сохраняет — сохраняет вызывающий (после проверки <see cref="RouteOrderFixResult.MovedCount"/>).
    /// </remarks>
    public static RouteOrderFixResult FixOrder(UserRulesFile file, RuleSet ruleSet)
    {
        var entries = file.Entries.ToList();
        if (entries.Count < 2)
            return new RouteOrderFixResult(0, [], []);

        var beforeReport = Analyze(ruleSet, entries);
        if (!beforeReport.CanAutoFix)
            return new RouteOrderFixResult(0, beforeReport.Conflicts, beforeReport.Cycles);

        var rules = ruleSet.Rules;
        var infos = new List<RuleInfo>();
        for (int i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            if (r.Source != RuleSource.User || r.Match is not (MatchKind.Domain or MatchKind.HostList) || IsBulkList(r))
                continue;

            int userIdx = FindUserIndex(entries, r.Match, r.Value);
            if (userIdx < 0)
                continue;

            var patterns = ExtractPatterns(r);
            if (patterns.Count == 0)
                continue;

            infos.Add(new RuleInfo(i, r, RuleEngine.Tier(r.Match, r.Source, r.Value), userIdx, false, patterns));
        }

        var (tierGraphs, _, cycleNodeIndices) = BuildSameTierGraphs(infos);
        var updated = entries.ToList();
        int totalMoved = 0;

        foreach (var (tier, graph) in tierGraphs)
        {
            // Берём только нециклические узлы этого слоя, у которых есть хотя бы одно ребро или
            // которые участвуют в перестановке внутри слотов этого слоя.
            var movableNodes = graph.Nodes
                .Where(n => !cycleNodeIndices.Contains(n.Index))
                .OrderBy(n => n.UserIndex)
                .ToList();

            if (movableNodes.Count < 2)
                continue;

            var nodeSet = movableNodes.Select(n => n.Index).ToHashSet();
            var inDegree = movableNodes.ToDictionary(n => n.Index, _ => 0);
            var adj = movableNodes.ToDictionary(n => n.Index, _ => new List<int>());

            foreach (var (from, to) in graph.Edges)
            {
                if (!nodeSet.Contains(from) || !nodeSet.Contains(to))
                    continue;

                adj[from].Add(to);
                inDegree[to]++;
            }

            if (inDegree.Values.All(d => d == 0))
                continue;

            // Устойчивая топологическая сортировка Кана: при равных условиях раньше идёт правило
            // с меньшим исходным UserIndex, чтобы не трогать порядок неконфликтующих записей.
            var byRuleIdx = movableNodes.ToDictionary(n => n.Index);
            var queue = new PriorityQueue<int, int>();

            foreach (var node in movableNodes)
            {
                if (inDegree[node.Index] == 0)
                    queue.Enqueue(node.Index, node.UserIndex);
            }

            var sortedNodes = new List<RuleInfo>(movableNodes.Count);
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                sortedNodes.Add(byRuleIdx[cur]);

                foreach (int next in adj[cur])
                {
                    if (--inDegree[next] == 0)
                        queue.Enqueue(next, byRuleIdx[next].UserIndex);
                }
            }

            // Страховка на случай неожиданного цикла: ничего не ломаем.
            if (sortedNodes.Count != movableNodes.Count)
                continue;

            // Раскладываем отсортированные записи ровно в те же слоты entries, которые они занимали.
            var slots = movableNodes.Select(n => n.UserIndex).OrderBy(idx => idx).ToList();
            for (int k = 0; k < slots.Count; k++)
            {
                var placed = entries[sortedNodes[k].UserIndex];
                if (!ReferenceEquals(updated[slots[k]], placed))
                {
                    updated[slots[k]] = placed;
                    totalMoved++;
                }
            }
        }

        if (totalMoved == 0)
            return new RouteOrderFixResult(0, beforeReport.Conflicts, beforeReport.Cycles);

        file.ReplaceAll(updated);

        // Пересобираем облегчённый RuleSet с новым порядком пользовательских правил, чтобы вернуть
        // точный остаток конфликтов (межслойные, точные дубли и взаимные циклы).
        var reorderedRules = RebuildRulesInNewUserOrder(ruleSet, updated);
        var afterReport = Analyze(ruleSet with { Rules = reorderedRules }, updated);
        return new RouteOrderFixResult(totalMoved, afterReport.Conflicts, afterReport.Cycles);
    }

    private sealed record TierGraph(List<RuleInfo> Nodes, HashSet<(int From, int To)> Edges);

    private static (Dictionary<int, TierGraph> Graphs, HashSet<(int, int)> CyclePairs, HashSet<int> CycleNodes)
        BuildSameTierGraphs(List<RuleInfo> infos)
    {
        var graphs = new Dictionary<int, TierGraph>();
        var cyclePairs = new HashSet<(int, int)>();
        var cycleNodes = new HashSet<int>();

        foreach (var group in infos
            .Where(i => i.Rule.Source == RuleSource.User && i.UserIndex >= 0 && !i.IsBulk)
            .GroupBy(i => i.Tier))
        {
            var nodes = group.ToList();
            if (nodes.Count < 2)
                continue;

            var zoneIndex = new Dictionary<string, List<RuleInfo>>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in nodes)
            {
                foreach (var p in n.Patterns)
                {
                    if (!p.IsZone)
                        continue;

                    if (!zoneIndex.TryGetValue(p.Domain, out var list))
                    {
                        list = [];
                        zoneIndex[p.Domain] = list;
                    }

                    list.Add(n);
                }
            }

            // Ребро (specific -> broad): specific строго специфичнее broad и должен стоять ВЫШЕ.
            var edges = new HashSet<(int From, int To)>();

            foreach (var specific in nodes)
            {
                foreach (var pat in specific.Patterns)
                {
                    foreach (var parent in StrictParentZones(pat.Domain))
                    {
                        if (!zoneIndex.TryGetValue(parent, out var broads))
                            continue;

                        foreach (var broad in broads)
                        {
                            if (broad.Index != specific.Index && RulesDiffer(specific.Rule, broad.Rule))
                                edges.Add((specific.Index, broad.Index));
                        }
                    }

                    if (!pat.IsZone && zoneIndex.TryGetValue(pat.Domain, out var wildBroads))
                    {
                        foreach (var broad in wildBroads)
                        {
                            if (broad.Index != specific.Index && RulesDiffer(specific.Rule, broad.Rule))
                                edges.Add((specific.Index, broad.Index));
                        }
                    }
                }
            }

            graphs[group.Key] = new TierGraph(nodes, edges);

            if (edges.Count == 0)
                continue;

            // Алгоритм Тарьяна для компонент сильной связности (циклов любого размера >= 2).
            var sccs = FindStronglyConnectedComponents(nodes.Select(n => n.Index).ToList(), edges);
            foreach (var scc in sccs)
            {
                if (scc.Count < 2)
                    continue;

                var sccSet = scc.ToHashSet();
                foreach (int id in scc)
                    cycleNodes.Add(id);

                foreach (var (from, to) in edges)
                {
                    if (sccSet.Contains(from) && sccSet.Contains(to))
                        cyclePairs.Add(OrderedPair(from, to));
                }
            }
        }

        return (graphs, cyclePairs, cycleNodes);
    }

    private static List<List<int>> FindStronglyConnectedComponents(
        List<int> nodeIds,
        HashSet<(int From, int To)> edges)
    {
        var adj = nodeIds.ToDictionary(id => id, _ => new List<int>());
        foreach (var (from, to) in edges)
        {
            if (adj.TryGetValue(from, out var list))
                list.Add(to);
        }

        var indexMap = new Dictionary<int, int>();
        var lowLink = new Dictionary<int, int>();
        var onStack = new HashSet<int>();
        var stack = new Stack<int>();
        var result = new List<List<int>>();
        int currentIndex = 0;

        void StrongConnect(int v)
        {
            indexMap[v] = currentIndex;
            lowLink[v] = currentIndex;
            currentIndex++;
            stack.Push(v);
            onStack.Add(v);

            foreach (int w in adj[v])
            {
                if (!indexMap.ContainsKey(w))
                {
                    StrongConnect(w);
                    lowLink[v] = Math.Min(lowLink[v], lowLink[w]);
                }
                else if (onStack.Contains(w))
                {
                    lowLink[v] = Math.Min(lowLink[v], indexMap[w]);
                }
            }

            if (lowLink[v] == indexMap[v])
            {
                var component = new List<int>();
                while (true)
                {
                    int w = stack.Pop();
                    onStack.Remove(w);
                    component.Add(w);
                    if (w == v)
                        break;
                }

                result.Add(component);
            }
        }

        foreach (int id in nodeIds)
        {
            if (!indexMap.ContainsKey(id))
                StrongConnect(id);
        }

        return result;
    }

    private static IReadOnlyList<RoutingRule> RebuildRulesInNewUserOrder(RuleSet ruleSet, List<UserRuleEntry> updatedEntries)
    {
        var reordered = ruleSet.Rules.ToList();
        var userRank = new Dictionary<(MatchKind, string), int>();

        for (int i = 0; i < updatedEntries.Count; i++)
        {
            var e = updatedEntries[i];
            if (!e.Enabled || e.Off)
                continue;

            userRank.TryAdd((e.Match, NormalizeKey(e.Match, e.Value)), i);
        }

        // Сохраняем базовые слои и пересортировываем только пользовательские правила в их же слоях.
        var sorted = reordered
            .Select((rule, origIdx) => (
                Rule: rule,
                Tier: RuleEngine.Tier(rule.Match, rule.Source, rule.Value),
                Rank: rule.Source == RuleSource.User
                    && userRank.TryGetValue((rule.Match, NormalizeKey(rule.Match, rule.Value)), out var r)
                    ? r
                    : origIdx))
            .OrderBy(x => x.Tier)
            .ThenBy(x => x.Rank)
            .Select(x => x.Rule)
            .ToList();

        return PartOrder.Apply(sorted, ruleSet.DefaultMode);
    }

    private static RouteShadowConflict MakeCycleConflict(
        RuleInfo first,
        RuleInfo second,
        string sample,
        string blockerDomain,
        int count) => new()
    {
        ShadowedPosition = first.Index + 1,
        ShadowedUserIndex = first.UserIndex,
        ShadowedMatch = first.Rule.Match,
        ShadowedValue = first.Rule.Value,
        BlockerPosition = second.Index + 1,
        BlockerUserIndex = second.UserIndex,
        BlockerMatch = second.Rule.Match,
        BlockerValue = second.Rule.Value,
        SampleDomain = sample,
        BlockerDomain = blockerDomain,
        AffectedCount = count,
        Kind = RouteShadowKind.MutualCycle,
        SameTier = true,
        CanAutoFix = false,
        Reason = $"Взаимный конфликт списков с #{second.Index + 1} ({ShortRuleName(second.Rule)}) — для автосортировки разделите пересекающиеся домены.",
    };

    private static string FormatReason(
        RuleInfo blocker,
        RuleInfo target,
        RouteShadowKind kind,
        string sample,
        string blockerDomain,
        int count,
        bool sameTier,
        bool bothUser,
        bool canAutoFix)
    {
        var diff = DescribeDifference(blocker.Rule, target.Rule);
        var blockerName = ShortRuleName(blocker.Rule);
        var more = count > 1 ? $" и ещё {count - 1}" : string.Empty;

        return kind switch
        {
            RouteShadowKind.ExactOverlap =>
                $"Дубль домена {sample}{more}: правило #{blocker.Index + 1} ({blockerName}) выше и задаёт {diff} — уберите дубль из одного из правил.",

            RouteShadowKind.ExactUnderWildcard when canAutoFix =>
                $"Точное правило {sample} перекрывается маской #{blocker.Index + 1} ({blockerName}, {diff}) — поднимите выше кнопкой «Автопочинка».",

            RouteShadowKind.Subdomain when canAutoFix =>
                $"Поддомен {sample}{more} перекрывается более общим правилом #{blocker.Index + 1} ({blockerName}: {blockerDomain}, {diff}) — можно исправить кнопкой «Автопочинка».",

            _ when !sameTier =>
                $"Перекрывается правилом #{blocker.Index + 1} ({blockerName}: {blockerDomain}, {diff}) более высокого слоя приоритета (свой домен/список всегда выше списка сервиса — перестановка не поможет).",

            _ when !bothUser =>
                $"Перекрывается системным/базовым правилом #{blocker.Index + 1} ({blockerName}: {blockerDomain}, {diff}).",

            _ =>
                $"Перекрывается более общим правилом #{blocker.Index + 1} ({blockerName}: {blockerDomain}, {diff}).",
        };
    }

    private static string DescribeDifference(RoutingRule blocker, RoutingRule target)
    {
        var parts = new List<string>();
        if (blocker.Mode != target.Mode)
            parts.Add($"режим {ModeWord(blocker.Mode)} вместо {ModeWord(target.Mode)}");

        if (!SameOpt(DnsProfiles.NormalizeId(blocker.Dns), DnsProfiles.NormalizeId(target.Dns)))
            parts.Add($"другой DNS ({blocker.Dns ?? "по умолчанию"} вместо {target.Dns ?? "по умолчанию"})");

        if (blocker.Mode == RoutingMode.Proxy && target.Mode == RoutingMode.Proxy
            && !SameOpt(blocker.Server, target.Server))
        {
            parts.Add($"другой сервер/пул ({blocker.Server ?? "auto"} вместо {target.Server ?? "auto"})");
        }

        if (blocker.Mode == RoutingMode.Desync && target.Mode == RoutingMode.Desync
            && !SameOpt(blocker.Recipe, target.Recipe))
        {
            parts.Add($"другой рецепт ({blocker.Recipe ?? "пресет"} вместо {target.Recipe ?? "пресет"})");
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "другие настройки";
    }

    private static string ModeWord(RoutingMode mode) => mode switch
    {
        RoutingMode.Proxy => "VPN",
        RoutingMode.Desync => "десинк",
        _ => "напрямую",
    };

    private static string ShortRuleName(RoutingRule rule) =>
        rule.Match == MatchKind.HostList ? OwnLists.NameOf(rule.Value) : rule.Value;

    private static bool RulesDiffer(RoutingRule a, RoutingRule b)
    {
        if (a.Mode != b.Mode)
            return true;

        if (!SameOpt(DnsProfiles.NormalizeId(a.Dns), DnsProfiles.NormalizeId(b.Dns)))
            return true;

        if (a.Mode == RoutingMode.Proxy && !SameOpt(a.Server, b.Server))
            return true;

        if (a.Mode == RoutingMode.Desync && !SameOpt(a.Recipe, b.Recipe))
            return true;

        return false;
    }

    private static bool SameOpt(string? a, string? b)
    {
        var ca = string.IsNullOrWhiteSpace(a) ? null : a.Trim();
        var cb = string.IsNullOrWhiteSpace(b) ? null : b.Trim();
        return string.Equals(ca, cb, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<DomainPattern> ExtractPatterns(RoutingRule rule)
    {
        if (rule.Match == MatchKind.Domain)
        {
            var raw = rule.Value.Trim().TrimEnd('.').ToLowerInvariant();
            if (raw.Length == 0)
                return [];

            if (raw.StartsWith("*.", StringComparison.Ordinal))
            {
                var zone = raw[2..];
                if (zone.Length == 0 || zone.Contains('*') || zone.Contains('?'))
                    return [];
                return [new DomainPattern(zone, IsZone: true)];
            }

            if (raw.Contains('*') || raw.Contains('?'))
                return [];

            return [new DomainPattern(raw, IsZone: false)];
        }

        if (rule.Match == MatchKind.HostList && rule.HostListDomains.Count > 0)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<DomainPattern>(rule.HostListDomains.Count);

            foreach (var entry in rule.HostListDomains)
            {
                var clean = entry.Trim().TrimStart('*', '.').TrimEnd('.').ToLowerInvariant();
                if (clean.Length == 0 || clean.Contains('*') || clean.Contains('?'))
                    continue;

                if (set.Add(clean))
                    list.Add(new DomainPattern(clean, IsZone: true));
            }

            return list;
        }

        return [];
    }

    private static IEnumerable<string> StrictParentZones(string domain)
    {
        int dot = domain.IndexOf('.');
        while (dot >= 0 && dot + 1 < domain.Length)
        {
            // Отдаём и одноуровневые TLD-зоны (например *.gg над *.discord.gg):
            // фоновые RuZones (RuleSource.Fallback) отфильтрованы заранее.
            yield return domain[(dot + 1)..];

            dot = domain.IndexOf('.', dot + 1);
        }
    }

    private static string? FindSampleSubdomain(RuleInfo specific, RuleInfo broad)
    {
        var broadZones = broad.Patterns.Where(p => p.IsZone).Select(p => p.Domain).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var pat in specific.Patterns)
        {
            if (StrictParentZones(pat.Domain).Any(broadZones.Contains))
                return pat.Domain;
        }

        return null;
    }

    private static int PriorityOf(RouteShadowKind kind) => kind switch
    {
        RouteShadowKind.MutualCycle => 0,
        RouteShadowKind.Subdomain => 1,
        RouteShadowKind.ExactUnderWildcard => 2,
        _ => 3,
    };

    private static (int, int) OrderedPair(int a, int b) => a < b ? (a, b) : (b, a);

    private static bool IsBulkList(RoutingRule rule) =>
        rule.Match == MatchKind.HostList && BulkLists.Value.Contains(NormalizeList(rule.Value));

    private static string NormalizeList(string path) => path.Replace('\\', '/').Trim();

    private static string NormalizeKey(MatchKind match, string value) =>
        match is MatchKind.HostList or MatchKind.IpSet
            ? value.Replace('\\', '/').Trim().ToLowerInvariant()
            : value.Trim().ToLowerInvariant();

    private static int FindUserIndex(IReadOnlyList<UserRuleEntry> entries, MatchKind match, string value)
    {
        var targetKey = NormalizeKey(match, value);

        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Enabled
                && !entries[i].Off
                && entries[i].Match == match
                && string.Equals(NormalizeKey(entries[i].Match, entries[i].Value), targetKey, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}

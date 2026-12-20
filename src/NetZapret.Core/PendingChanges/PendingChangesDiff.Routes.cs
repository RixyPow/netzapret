using NetZapret.Core.Rules;

namespace NetZapret.Core.PendingChanges;

public static partial class PendingChangesDiff
{
    public const string RouteOrderKey = "route:__order__";
    public const string RouteBypassProgramsKey = "route:bypass_programs";

    private static string MatchKey(MatchKind match) => match switch
    {
        MatchKind.Domain => "domain",
        MatchKind.HostList => "hostlist",
        MatchKind.Process => "process",
        MatchKind.IpSet => "ipset",
        _ => "ip",
    };

    private static string RuleKey(UserRuleEntry entry) =>
        $"route:{MatchKey(entry.Match)}:{entry.Value.Trim().Replace('\\', '/').ToLowerInvariant()}";

    private static string ProgramKey(string program) =>
        $"route:program:{program.Trim().ToLowerInvariant()}";

    private static void ComputeRouteDiffs(
        List<PendingChange> items,
        ConfigSnapshot baseline,
        ConfigSnapshot pending,
        Func<string, string>? formatDns)
    {
        var baseMap = BuildRuleMap(baseline.UserRules);
        var pendMap = BuildRuleMap(pending.UserRules);

        // Сначала идём в порядке черновика, затем дописываем удалённые записи,
        // чтобы в Popover новые и правленые маршруты шли в привычном порядке списка.
        var orderedKeys = new List<string>(pendMap.Count + baseMap.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in pending.UserRules)
        {
            var key = RuleKey(entry);
            if (seen.Add(key))
                orderedKeys.Add(key);
        }

        foreach (var entry in baseline.UserRules)
        {
            var key = RuleKey(entry);
            if (seen.Add(key))
                orderedKeys.Add(key);
        }

        foreach (var key in orderedKeys)
        {
            baseMap.TryGetValue(key, out var oldEntry);
            pendMap.TryGetValue(key, out var newEntry);

            if (oldEntry is not null && newEntry is not null && RuleEquals(oldEntry, newEntry))
                continue;

            var subject = newEntry ?? oldEntry!;
            var oldText = oldEntry is null ? "по умолчанию" : DescribeRule(oldEntry, baseline.Settings.DnsProfiles, formatDns);
            var newText = newEntry is null ? "удалено" : DescribeRule(newEntry, pending.Settings.DnsProfiles, formatDns);

            if (oldEntry is not null && newEntry is not null && string.Equals(oldText, newText, StringComparison.Ordinal))
            {
                if (!PinHostsEqual(oldEntry.PinHosts, newEntry.PinHosts))
                {
                    if (oldEntry.PinHosts.Count != newEntry.PinHosts.Count)
                    {
                        oldText = $"{oldText} ({oldEntry.PinHosts.Count} имён)";
                        newText = $"{newText} ({newEntry.PinHosts.Count} имён)";
                    }
                    else
                    {
                        oldText = $"{oldText} (прежние адреса)";
                        newText = $"{newText} (новые адреса)";
                    }
                }
                else if (!Eq(oldEntry.Pin, newEntry.Pin))
                {
                    oldText = $"{oldText} ({oldEntry.Pin ?? "нет"})";
                    newText = $"{newText} ({newEntry.Pin ?? "нет"})";
                }
                else
                {
                    oldText = "прежнее";
                    newText = "изменено";
                }
            }

            items.Add(new PendingChange(
                key,
                CategoryRoutes,
                FormatRuleLabel(subject),
                oldText,
                newText));
        }

        // Проверяем перестановку только среди правил, присутствующих в обоих снимках,
        // чтобы добавление или удаление правила не порождало ложный пункт о порядке.
        var baseCommon = DistinctKeys(baseline.UserRules).Where(pendMap.ContainsKey).ToList();
        var pendCommon = DistinctKeys(pending.UserRules).Where(baseMap.ContainsKey).ToList();
        if (baseCommon.Count > 1 && !baseCommon.SequenceEqual(pendCommon, StringComparer.Ordinal))
        {
            items.Add(new PendingChange(
                RouteOrderKey,
                CategoryRoutes,
                "Порядок правил",
                "прежний",
                "изменён"));
        }

        ComputeProgramRouteDiffs(items, baseline.Settings.ProgramRoutes, pending.Settings.ProgramRoutes);

        if (!StringSetEqual(baseline.Settings.TunnelBypassPrograms, pending.Settings.TunnelBypassPrograms))
        {
            var (oldCount, newCount) = FormatCollectionCount(
                baseline.Settings.TunnelBypassPrograms.Count,
                pending.Settings.TunnelBypassPrograms.Count);
            items.Add(new PendingChange(
                RouteBypassProgramsKey,
                CategoryRoutes,
                "Программы мимо VPN",
                oldCount,
                newCount));
        }
    }

    private static ConfigSnapshot RevertRouteChange(ConfigSnapshot baseline, ConfigSnapshot current, string key)
    {
        if (string.Equals(key, RouteOrderKey, StringComparison.Ordinal))
            return current with { UserRules = RevertRuleOrder(baseline.UserRules, current.UserRules) };

        if (string.Equals(key, RouteBypassProgramsKey, StringComparison.Ordinal))
        {
            return current with
            {
                Settings = current.Settings with { TunnelBypassPrograms = baseline.Settings.TunnelBypassPrograms.ToList() },
            };
        }

        if (key.StartsWith("route:program:", StringComparison.Ordinal))
        {
            return current with
            {
                Settings = RevertProgramRoute(baseline.Settings, current.Settings, key),
            };
        }

        var list = current.UserRules.ToList();
        int baseIndex = FindLastIndex(baseline.UserRules, key);
        var oldEntry = baseIndex >= 0 ? baseline.UserRules[baseIndex] : null;
        int curIndex = FindLastIndex(list, key);

        if (oldEntry is null)
        {
            list.RemoveAll(e => string.Equals(RuleKey(e), key, StringComparison.Ordinal));
        }
        else if (curIndex >= 0)
        {
            list[curIndex] = oldEntry;
        }
        else
        {
            list.Insert(Math.Clamp(baseIndex, 0, list.Count), oldEntry);
        }

        return current with { UserRules = list };
    }

    private static IReadOnlyList<UserRuleEntry> RevertRuleOrder(
        IReadOnlyList<UserRuleEntry> baseline,
        IReadOnlyList<UserRuleEntry> current)
    {
        var baseRank = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < baseline.Count; i++)
            baseRank[RuleKey(baseline[i])] = i;

        // Возвращаем общие правила в их базовый порядок, а добавленные оставляем в конце
        // в том порядке, в котором пользователь их добавил.
        var shared = new List<(int Rank, UserRuleEntry Entry)>();
        var added = new List<UserRuleEntry>();

        foreach (var entry in current)
        {
            if (baseRank.TryGetValue(RuleKey(entry), out int rank))
                shared.Add((rank, entry));
            else
                added.Add(entry);
        }

        shared.Sort((x, y) => x.Rank.CompareTo(y.Rank));
        var result = new List<UserRuleEntry>(current.Count);
        foreach (var (_, entry) in shared)
            result.Add(entry);
        result.AddRange(added);
        return result;
    }

    private static void ComputeProgramRouteDiffs(
        List<PendingChange> items,
        IReadOnlyList<ProgramRoute> a,
        IReadOnlyList<ProgramRoute> b)
    {
        var mapA = a.GroupBy(p => ProgramKey(p.Program), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var mapB = b.GroupBy(p => ProgramKey(p.Program), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

        foreach (var key in mapB.Keys.Union(mapA.Keys, StringComparer.Ordinal))
        {
            mapA.TryGetValue(key, out var oldProg);
            mapB.TryGetValue(key, out var newProg);

            if (oldProg is not null && newProg is not null && oldProg.AutoFill == newProg.AutoFill)
                continue;

            var name = (newProg ?? oldProg)!.Program;
            items.Add(new PendingChange(
                key,
                CategoryRoutes,
                name,
                oldProg is null ? "нет" : oldProg.AutoFill ? "автопополнение" : "вручную",
                newProg is null ? "удалено" : newProg.AutoFill ? "автопополнение" : "вручную"));
        }
    }

    private static AppSettings RevertProgramRoute(AppSettings baseline, AppSettings current, string key)
    {
        var oldProg = baseline.ProgramRoutes.LastOrDefault(p => string.Equals(ProgramKey(p.Program), key, StringComparison.Ordinal));
        var list = current.ProgramRoutes.ToList();
        int idx = list.FindIndex(p => string.Equals(ProgramKey(p.Program), key, StringComparison.Ordinal));

        if (oldProg is null)
        {
            list.RemoveAll(p => string.Equals(ProgramKey(p.Program), key, StringComparison.Ordinal));
        }
        else if (idx >= 0)
        {
            list[idx] = oldProg;
        }
        else
        {
            list.Add(oldProg);
        }

        return current with { ProgramRoutes = list };
    }

    private static Dictionary<string, UserRuleEntry> BuildRuleMap(IReadOnlyList<UserRuleEntry> entries)
    {
        var map = new Dictionary<string, UserRuleEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
            map[RuleKey(entry)] = entry;
        return map;
    }

    private static List<string> DistinctKeys(IReadOnlyList<UserRuleEntry> entries)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(entries.Count);
        foreach (var entry in entries)
        {
            var key = RuleKey(entry);
            if (seen.Add(key))
                result.Add(key);
        }
        return result;
    }

    private static int FindLastIndex(IReadOnlyList<UserRuleEntry> entries, string key)
    {
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            if (string.Equals(RuleKey(entries[i]), key, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static bool RuleEquals(UserRuleEntry a, UserRuleEntry b) =>
        a.Match == b.Match
        && Eq(a.Value.Replace('\\', '/'), b.Value.Replace('\\', '/'))
        && a.Mode == b.Mode
        && a.Off == b.Off
        && a.Enabled == b.Enabled
        && Eq(a.Recipe, b.Recipe)
        && Eq(a.UdpRecipe, b.UdpRecipe)
        && Eq(a.Server, b.Server)
        && Eq(a.Dns, b.Dns)
        && a.Special == b.Special
        && Eq(a.Pin, b.Pin)
        && PinHostsEqual(a.PinHosts, b.PinHosts);

    public static bool PinHostsEqual(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? a,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? b)
    {
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA == 0 && countB == 0)
            return true;
        if (countA != countB || a is null || b is null)
            return false;

        foreach (var (host, addrsA) in a)
        {
            if (!TryGetPinAddresses(b, host, out var addrsB))
                return false;
            if (!StringSetEqual(addrsA, addrsB))
                return false;
        }

        return true;
    }

    private static bool TryGetPinAddresses(
        IReadOnlyDictionary<string, IReadOnlyList<string>> map,
        string host,
        out IReadOnlyList<string> addresses)
    {
        if (map.TryGetValue(host, out addresses!))
            return true;

        foreach (var kv in map)
        {
            if (string.Equals(kv.Key, host, StringComparison.OrdinalIgnoreCase))
            {
                addresses = kv.Value;
                return true;
            }
        }

        addresses = [];
        return false;
    }

    private static string FormatRuleLabel(UserRuleEntry entry)
    {
        var raw = entry.Value.Trim();
        if (entry.Match is MatchKind.HostList or MatchKind.IpSet)
        {
            var fileName = Path.GetFileName(raw.Replace('\\', '/'));
            if (!string.IsNullOrEmpty(fileName))
                return fileName;
        }
        return raw;
    }

    private static string DescribeRule(
        UserRuleEntry entry,
        IReadOnlyList<DnsProfile> profiles,
        Func<string, string>? formatDns)
    {
        if (!entry.Enabled)
            return "отключено";

        var parts = new List<string> { entry.DescribeMode() };

        if (!entry.Off && entry.Mode == RoutingMode.Proxy && !string.IsNullOrWhiteSpace(entry.Server))
            parts.Add(entry.Server);

        if (!entry.Off && entry.Mode == RoutingMode.Desync && !string.IsNullOrWhiteSpace(entry.Recipe))
            parts.Add(entry.Recipe);

        if (!entry.Off && entry.Mode == RoutingMode.Desync && !string.IsNullOrWhiteSpace(entry.UdpRecipe))
            parts.Add("UDP: " + entry.UdpRecipe.Trim());

        if (!entry.Off && !string.IsNullOrWhiteSpace(entry.Dns))
        {
            Func<string, string?>? resolver = formatDns is null ? null : ip => formatDns(ip);
            parts.Add("DNS: " + DnsProfiles.DescribeRuleDns(entry.Dns, profiles, resolver, compact: true));
        }

        return string.Join(" · ", parts);
    }
}

using NetZapret.Proxy;

namespace NetZapret.BenchMod;

// В журнал и буфер не переносим тег сервера, адреса и абсолютные времена проверок.
// Вкладка VPN хранит десять исходов, а задержку — только для последней пробы.
internal sealed record BenchHistory(bool[] Outcomes, int DayCount, double? LastPing, bool Dated)
{
    internal static BenchHistory? Read(string tag)
    {
        try { return From(ServerHealthCache.Load().Find(tag), DateTimeOffset.UtcNow); }
        catch (Exception) { return null; }
    }

    internal static BenchHistory? From(ServerHealth? entry, DateTimeOffset now)
    {
        if (entry == null || entry.Recent.Count == 0) return null;
        bool dated = entry.Recent.Count == entry.RecentAt.Count;
        if (!dated)
            return new(entry.Recent.TakeLast(ServerHealthCache.RecentSize).ToArray(), 0, null, false);
        var indexes = Enumerable.Range(0, entry.Recent.Count)
            .Where(i => entry.RecentAt[i] <= now && entry.RecentAt[i] >= now.AddHours(-72))
            .OrderBy(i => entry.RecentAt[i]).TakeLast(ServerHealthCache.RecentSize).ToArray();
        if (indexes.Length == 0) return null;
        var last = indexes[^1];
        return new(indexes.Select(i => entry.Recent[i]).ToArray(),
            indexes.Count(i => entry.RecentAt[i] >= now.AddHours(-24)),
            entry.Success && entry.Recent[last] && entry.CheckedAt == entry.RecentAt[last] ? entry.LatencyMs : null, true);
    }

    private static string Success(bool[] values)
    {
        if (values.Length == 0) return "нет проверок";
        int ok = values.Count(x => x);
        return values.Length < ServerHealth.ReliabilityMinimum ? $"{ok}/{values.Length}"
            : $"{ok}/{values.Length} ({100d * ok / values.Length:0} %)";
    }

    internal string Description => (Dated
        ? $"За 24 ч · {Success(Outcomes.TakeLast(DayCount).ToArray())}   /   За 72 ч · {Success(Outcomes)}"
        : $"Без дат · {Success(Outcomes)}")
        + (LastPing is double ms ? $"   /   Последний отклик · {ms:0.#} мс" : "");

    internal static int LongestGap(IEnumerable<bool> successes)
    {
        int run = 0, longest = 0;
        foreach (bool success in successes)
        {
            run = success ? 0 : run + 1;
            longest = Math.Max(longest, run);
        }
        return longest;
    }
}

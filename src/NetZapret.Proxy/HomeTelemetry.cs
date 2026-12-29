using System.Globalization;
using NetZapret.Core;
using NetZapret.Subscriptions;

namespace NetZapret.Proxy;

/// <summary>
/// Расчёт и форматирование текущей скорости трафика туннеля для карточки состояния.
/// </summary>
public static class TrafficRate
{
    /// <summary>Скорость входящего и исходящего трафика в байтах в секунду.</summary>
    public readonly record struct Reading(double DownBytesPerSec, double UpBytesPerSec);

    /// <summary>
    /// Вычисляет скорость по двум последовательным замерам счётчиков Clash API.
    /// Возвращает <c>null</c>, если интервал слишком мал или счётчики сбросились после перезапуска движка.
    /// </summary>
    public static Reading? Compute(
        long prevUp,
        long prevDown,
        DateTime prevAtUtc,
        long up,
        long down,
        DateTime atUtc)
    {
        double seconds = (atUtc - prevAtUtc).TotalSeconds;
        if (seconds < 0.05 || up < prevUp || down < prevDown)
            return null;

        return new Reading(
            DownBytesPerSec: (down - prevDown) / seconds,
            UpBytesPerSec: (up - prevUp) / seconds);
    }

    /// <summary>Короткая подпись скорости в единицах, согласованных с <see cref="SubscriptionUsage.Size"/>.</summary>
    public static string Format(double bytesPerSec)
    {
        if (double.IsNaN(bytesPerSec) || double.IsInfinity(bytesPerSec) || bytesPerSec < 1)
            return "0 Б/с";

        return bytesPerSec switch
        {
            >= 1024d * 1024d * 1024d => string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / (1024d * 1024d * 1024d):0.##} ГБ/с"),
            >= 1024d * 1024d => string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / (1024d * 1024d):0.#} МБ/с"),
            >= 1024d => string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / 1024d:0.#} КБ/с"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(bytesPerSec):0} Б/с"),
        };
    }
}

/// <summary>Пункт выпадающего меню мгновенного переключения сервера на «Главной».</summary>
public sealed record QuickServerOption(
    string Tag,
    string DisplayName,
    string CountryCode,
    int? LatencyMs,
    bool IsRecent,
    bool IsCurrent);

/// <summary>
/// Собирает список выходов для быстрого меню смены сервера без лишних сетевых замеров:
/// берёт живой список из селектора движка, историю задержек самого <c>sing-box</c> и недавние выходы.
/// </summary>
public static class ServerQuickPick
{
    public const string AutoLatencyTag = "auto-latency";

    /// <summary>Есть ли в селекторе <c>auto</c> группа автоподбора по задержке.</summary>
    public static bool SupportsAutoLatency(IReadOnlyList<string>? members) =>
        members is not null && members.Any(m => string.Equals(m, AutoLatencyTag, StringComparison.Ordinal));

    /// <summary>
    /// Последняя известная задержка выхода (мс) без сетевых проб: сперва из кэша
    /// самого <c>sing-box</c> (<c>/proxies</c>), затем из свежего локального <see cref="ServerHealthCache"/>.
    /// </summary>
    public static int? LatencyOf(
        string? tag,
        IReadOnlyDictionary<string, (double Ms, DateTimeOffset At)>? liveHistory,
        IReadOnlyDictionary<string, ServerHealth>? cachedHealth)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return null;

        if (liveHistory is not null && liveHistory.TryGetValue(tag, out var live) && live.Ms > 0)
            return Math.Max(1, (int)Math.Round(live.Ms));

        if (cachedHealth is not null
            && cachedHealth.TryGetValue(tag, out var health)
            && health.Success
            && health.LatencyMs is { } ms
            && ms > 0)
        {
            return Math.Max(1, (int)Math.Round(ms));
        }

        return null;
    }

    /// <summary>Ключ цвета темы для отклика в миллисекундах.</summary>
    public static string LatencyColorKey(int? latencyMs) => latencyMs switch
    {
        null => "Muted",
        < 150 => "Accent",
        < 350 => "Warn",
        _ => "Danger",
    };

    /// <summary>
    /// Формирует упорядоченный список серверов для быстрого переключения:
    /// текущий выход, затем недавние выходы, затем быстрейшие по известной задержке.
    /// </summary>
    public static IReadOnlyList<QuickServerOption> Build(
        IReadOnlyList<string> candidates,
        IReadOnlyDictionary<string, (double Ms, DateTimeOffset At)>? liveHistory,
        IReadOnlyList<ExitSeen>? recent,
        IReadOnlyDictionary<string, ServerHealth>? cachedHealth,
        string? currentExit,
        int maxItems = 14)
    {
        if (candidates.Count == 0 || maxItems <= 0)
            return [];

        var recentRank = new Dictionary<string, int>(StringComparer.Ordinal);
        if (recent is not null)
        {
            for (int i = 0; i < recent.Count; i++)
                recentRank.TryAdd(recent[i].Tag, i);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<(QuickServerOption Option, int RecentOrder)>();

        foreach (var raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var tag = raw.Trim();
            if (TunnelStatus.IsServiceGroupTag(tag)
                || string.Equals(tag, "direct", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tag, "block", StringComparison.OrdinalIgnoreCase)
                || !seen.Add(tag))
            {
                continue;
            }

            var split = CountryTag.Split(tag);
            var name = split.Name.Length > 0 ? split.Name : tag;
            var ms = LatencyOf(tag, liveHistory, cachedHealth);
            bool isCurrent = !string.IsNullOrWhiteSpace(currentExit)
                && string.Equals(tag, currentExit, StringComparison.Ordinal);
            bool isRecent = recentRank.TryGetValue(tag, out int order);

            items.Add((
                new QuickServerOption(tag, name, split.Country, ms, isRecent, isCurrent),
                isRecent ? order : int.MaxValue));
        }

        return items
            .OrderByDescending(x => x.Option.IsCurrent)
            .ThenBy(x => x.RecentOrder)
            .ThenBy(x => x.Option.LatencyMs ?? int.MaxValue)
            .ThenBy(x => x.Option.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Take(maxItems)
            .Select(x => x.Option)
            .ToList();
    }
}

/// <summary>
/// Строит краткую недублирующую строку телеметрии для нижней панели продвинутого вида «Главной».
/// </summary>
public static class HomeFooterSummary
{
    public static string Build(
        bool running,
        bool tunnelRunning,
        int? activeConnections,
        AppSettings settings,
        bool tgProxyRunning)
    {
        var parts = new List<string>(5);

        if (!running)
        {
            parts.Add("Движки остановлены");
        }
        else if (tunnelRunning)
        {
            parts.Add(activeConnections is { } count
                ? $"Соединений: {count}"
                : "Туннель активен");
        }
        else
        {
            parts.Add("Только десинк");
        }

        if (settings.DnsLeakGuardActive)
            parts.Add("Щит DNS");
        else if (settings.DnsLeakGuard)
            parts.Add("Щит DNS неактивен");

        if (settings.KillSwitchActive)
            parts.Add("Kill switch");

        if (settings.Engines.IgnoreExclusions && settings.NeedsProxy)
            parts.Add("Всё в VPN");

        if (settings.GameFilter && settings.NeedsDesync)
            parts.Add("Game filter");

        if (settings.LocalProxyActive)
            parts.Add($"Прокси :{settings.LocalProxyPort}");

        if (tgProxyRunning)
            parts.Add("TG Proxy");

        return string.Join(" · ", parts);
    }
}

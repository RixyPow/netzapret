namespace NetZapret.Subscriptions;

/// <summary>Сводное предупреждение по подпискам в работе (истечение срока, лимит трафика, заглушка панели).</summary>
public sealed record SubscriptionAlert(string ShortBadge, string Detail, bool IsDanger);

/// <summary>
/// Собирает компактное предупреждение по рабочим подпискам из локального запаса и истории расхода
/// (без сетевых запросов и без вывода ссылок-секретов).
/// </summary>
public static class SubscriptionAlerts
{
    public static SubscriptionAlert? Evaluate(
        IEnumerable<(string Name, string Url)> workingSubscriptions,
        Func<string, SubscriptionInfo?> readReserve,
        Func<string, IReadOnlyList<UsageSample>> readUsage,
        DateTimeOffset now)
    {
        var details = new List<string>();
        bool danger = false;
        string? shortBadge = null;

        foreach (var (rawName, url) in workingSubscriptions)
        {
            if (string.IsNullOrWhiteSpace(url))
                continue;

            var info = readReserve(url);
            if (info is null)
                continue;

            var name = string.IsNullOrWhiteSpace(rawName) ? "Подписка" : rawName.Trim();

            if (info.ExpiryWarningText(now) is { } expiry)
            {
                bool expired = info.ExpiresAt is { } until && until <= now;
                danger |= expired;
                shortBadge ??= expired ? "истекла" : "скоро истечёт";
                details.Add($"«{name}»: {expiry}.");
            }

            var forecast = SubscriptionUsage.Forecast(info, readUsage(url), now);
            if (!string.IsNullOrWhiteSpace(forecast.Warning))
            {
                bool empty = info.TotalBytes > 0 && info.RemainingBytes is 0;
                danger |= empty;
                shortBadge ??= empty ? "лимит исчерпан" : "быстрый расход";
                details.Add($"«{name}»: {forecast.Warning}");
            }

            if (info.StubNotice() is { } stub)
            {
                danger = true;
                shortBadge ??= "нет серверов";
                details.Add($"«{name}»: {stub}");
            }
        }

        return details.Count == 0
            ? null
            : new SubscriptionAlert(shortBadge ?? "внимание", string.Join("\n", details), danger);
    }
}

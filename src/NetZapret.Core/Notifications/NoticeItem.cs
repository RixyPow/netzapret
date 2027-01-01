using NetZapret.Core.Updates;

namespace NetZapret.Core.Notifications;

/// <summary>Происхождение элемента в колокольчике «Уведомления».</summary>
public enum NoticeKind
{
    /// <summary>Общее объявление разработчика из статического <c>notices.json</c>.</summary>
    Announcement,

    /// <summary>Личный ответ разработчика по отправленному с этого ПК отчёту.</summary>
    ReportReply,
}

/// <summary>Важность уведомления (определяет оттенок бейджа и показ однократного тоста).</summary>
public enum NoticeLevel
{
    /// <summary>Обычная новость или полезный совет.</summary>
    Info,

    /// <summary>Выход важного обновления.</summary>
    Release,

    /// <summary>Предупреждение или заметное изменение.</summary>
    Important,

    /// <summary>Срочное сообщение (критический фикс, блокировка GitHub и т. п.).</summary>
    Urgent,
}

/// <summary>Одно сообщение в ленте «Уведомления» (объявление или ответ по отчёту).</summary>
public sealed record NoticeItem
{
    public required string Id { get; init; }

    public NoticeKind Kind { get; init; } = NoticeKind.Announcement;

    public NoticeLevel Level { get; init; } = NoticeLevel.Info;

    public required string Title { get; init; }

    public required string Body { get; init; }

    public DateTimeOffset PublishedAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public string? MinVersion { get; init; }

    public string? MaxVersion { get; init; }

    public string? ActionLabel { get; init; }

    public string? ActionSection { get; init; }

    public string? Url { get; init; }

    /// <summary>Подпись второй кнопки-ссылки (например, партнёрская ссылка рядом с обзором); старые окна её не знают и показывают одну кнопку.</summary>
    public string? SecondaryLabel { get; init; }

    /// <summary>Публичная <c>https://</c>-ссылка второй кнопки.</summary>
    public string? SecondaryUrl { get; init; }

    /// <summary>Номер обращения (<c>NZ-XXXXXX</c>) для ответов по отчётам.</summary>
    public string? TicketId { get; init; }

    /// <summary>Собственное сообщение пользователя (продолжение обращения с новым отчётом).</summary>
    public bool FromUser { get; init; }
}

/// <summary>Локально сохранённое обращение, отправленное с этого ПК через «Собрать отчёт».</summary>
/// <remarks>
/// Хранится отдельно от <c>netzapret.json</c> в <c>runtime\report-tickets.json</c>,
/// не попадает в архивы поддержки и позволяет анонимно получать ответы разработчика
/// без указания Telegram или почты.
/// </remarks>
public sealed record SubmittedTicket
{
    public required string TicketId { get; init; }

    public required string ReplyToken { get; init; }

    public string? Summary { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public bool Closed { get; init; }
}

/// <summary>
/// Безопасная проверка полей объявлений и ответов: только белый список разделов окна
/// и только публичные <c>https://</c>-ссылки без учётных данных.
/// </summary>
public static class NoticeSafety
{
    public const int MaxIdChars = 80;
    public const int MaxTitleChars = 140;
    public const int MaxBodyChars = 4096;
    public const int MaxActionLabelChars = 48;

    /// <summary>Допустимые встроенные разделы окна NetZapret для кнопки перехода.</summary>
    public static readonly IReadOnlySet<string> AllowedSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "status",
        "vpn",
        "desync",
        "routes",
        "tgproxy",
        "check",
        "speed",
        "dns",
        "hosts",
        "watch",
        "doctor",
        "look",
        "mods",
        "more",
        "update",
    };

    /// <summary>Возвращает канонический ключ встроенного раздела либо <c>null</c>, если ключ неизвестен.</summary>
    public static string? NormalizeSection(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var key = raw.Trim().TrimStart('#').ToLowerInvariant();
        if (key is "youtube" or "discord")
            key = "desync";
        else if (key is "updates")
            key = "update";
        else if (key is "home")
            key = "status";

        return AllowedSections.Contains(key) ? key : null;
    }

    /// <summary>
    /// Принимает только абсолютные <c>https://</c>-адреса на публичных хостах без логина/пароля
    /// (защита от <c>file://</c>, <c>cmd:</c>, <c>javascript:</c>, локальной сети и подмены хоста).
    /// </summary>
    public static string? NormalizeHttpsUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.Length > 512)
            return null;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return null;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!string.IsNullOrEmpty(uri.UserInfo))
            return null;

        if (!UpdateDownloader.IsPublicRedirectHost(uri))
            return null;

        return uri.AbsoluteUri;
    }

    /// <summary>Подходит ли объявление под текущую версию программы (<c>minVersion &lt;= current &lt;= maxVersion</c>).</summary>
    public static bool MatchesVersion(string currentVersion, string? minVersion, string? maxVersion)
    {
        if (string.IsNullOrWhiteSpace(currentVersion))
            return true;

        var cur = currentVersion.Trim();

        if (!string.IsNullOrWhiteSpace(minVersion))
        {
            var min = minVersion.Trim();
            // Если min > cur, текущая версия слишком старая.
            if (UpdateCheck.IsNewer(min, cur))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(maxVersion))
        {
            var max = maxVersion.Trim();
            // Если cur > max, пользователь уже обновился выше целевого диапазона.
            if (UpdateCheck.IsNewer(cur, max))
                return false;
        }

        return true;
    }

    /// <summary>Истёк ли срок показа объявления.</summary>
    public static bool IsExpired(DateTimeOffset? expiresAt, DateTimeOffset now) =>
        expiresAt is { } exp && exp < now;

    /// <summary>Нормализует номер тикета (<c>NZ-XXXXXX</c>).</summary>
    public static string? NormalizeTicketId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var id = raw.Trim().ToUpperInvariant();
        if (id.Length is < 5 or > 24 || !id.StartsWith("NZ-", StringComparison.Ordinal))
            return null;

        for (int i = 3; i < id.Length; i++)
        {
            char c = id[i];
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || c == '-'))
                return null;
        }

        return id;
    }

    /// <summary>Короткая подпись кнопки перехода (для компактного ряда действий в одну строку).</summary>
    public static string ShortSectionLabel(string section) => section.ToLowerInvariant() switch
    {
        "status" => "Главная",
        "vpn" => "VPN",
        "desync" => "Десинк",
        "routes" => "Маршруты",
        "tgproxy" => "TG Proxy",
        "check" => "Блокчек",
        "speed" => "Скорость",
        "dns" => "DNS",
        "hosts" => "hosts",
        "watch" => "Наблюдение",
        "doctor" => "Диагностика",
        "look" => "Оформление",
        "mods" => "Моды",
        "more" => "Ещё",
        "update" => "Обновления",
        _ => "Открыть",
    };

    /// <summary>Подпись кнопки перехода по ключу встроенного раздела.</summary>
    public static string DefaultSectionLabel(string section) => section.ToLowerInvariant() switch
    {
        "status" => "Открыть «Главная»",
        "vpn" => "Открыть «VPN»",
        "desync" => "Открыть «Десинк»",
        "routes" => "Открыть «Маршруты»",
        "tgproxy" => "Открыть «TG Proxy»",
        "check" => "Открыть «Проверка блокировок»",
        "speed" => "Открыть «Замер скорости»",
        "dns" => "Открыть «DNS»",
        "hosts" => "Открыть «Файл hosts»",
        "watch" => "Открыть «Наблюдение»",
        "doctor" => "Открыть «Диагностика»",
        "look" => "Открыть «Оформление»",
        "mods" => "Открыть «Моды»",
        "more" => "Открыть «Ещё»",
        "update" => "Проверить обновления",
        _ => "Открыть",
    };

    public static string Clamp(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}

namespace NetZapret.Zapret.Orchestra;

/// <summary>Высокоуровневое состояние оркестратора (чистый конечный автомат, аналог <c>status.py</c> в Zapret GUI).</summary>
public enum OrchestraStatusKind
{
    /// <summary>Движок не запущен.</summary>
    Stopped,

    /// <summary>Не запустился (есть ошибка старта).</summary>
    Failed,

    /// <summary>Запущен, соединений с сайтами ещё не было (или провайдер показывает страницу входа/оплаты).</summary>
    Waiting,

    /// <summary>Подбирает стратегии, закреплений ещё нет.</summary>
    Learning,

    /// <summary>Есть закреплённые сайты, обход идёт штатно.</summary>
    Working,

    /// <summary>Недавно сменился DPI или сняты закрепления — идёт переобучение.</summary>
    Relearning,

    /// <summary>Не открываются даже обычные сайты без обхода — сбой у провайдера.</summary>
    ProviderDown,
}

/// <summary>Наблюдаемые факты для расчёта состояния оркестратора.</summary>
public sealed record OrchestraStatusFacts
{
    public bool Running { get; init; }
    public bool DesyncDisabledByMode { get; init; }
    public string? StartError { get; init; }
    public int EventsTotal { get; init; }
    public int Successes { get; init; }
    public int Failures { get; init; }
    public int LocksSession { get; init; }
    public int LockedSites { get; init; }
    public DateTimeOffset? LastDpiChangeAt { get; init; }
    public DateTimeOffset? LastUnlockAt { get; init; }
    public string? ActiveTunnel { get; init; }
    public DateTimeOffset? ProviderDownSince { get; init; }
    public string? ProviderPage { get; init; }
    public DateTimeOffset Now { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>Готовое представление состояния оркестратора для окна и <c>nz</c>.</summary>
public sealed record OrchestraStatusView(
    OrchestraStatusKind Kind,
    string Title,
    string Detail,
    string ToneKey,
    bool IsActive);

/// <summary>Чистый расчёт состояния оркестратора по фактам (без привязки к UI и диску).</summary>
public static class OrchestraStatus
{
    /// <summary>Как долго смена DPI или снятые закрепления считаются недавними (как <c>RELEARN_WINDOW_S</c> в Zapret GUI).</summary>
    public static readonly TimeSpan RelearnWindow = TimeSpan.FromSeconds(120);

    public static OrchestraStatusView Evaluate(OrchestraStatusFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        if (facts.DesyncDisabledByMode)
        {
            return new OrchestraStatusView(
                OrchestraStatusKind.Stopped,
                "Десинк выключен режимом",
                "В текущем режиме десинк не запускается — выберите «Десинк» или «Гибрид» на «Главной».",
                "Warn",
                IsActive: false);
        }

        if (!facts.Running)
        {
            if (!string.IsNullOrWhiteSpace(facts.StartError))
            {
                return new OrchestraStatusView(
                    OrchestraStatusKind.Failed,
                    "Не запустился",
                    facts.StartError.Trim(),
                    "Danger",
                    IsActive: false);
            }

            return new OrchestraStatusView(
                OrchestraStatusKind.Stopped,
                "Остановлен",
                "Запустите движки на «Главной»: оркестратор начнёт подбирать стратегии для сайтов, которые вы открываете.",
                "Muted",
                IsActive: false);
        }

        if (!string.IsNullOrWhiteSpace(facts.ProviderPage))
        {
            return new OrchestraStatusView(
                OrchestraStatusKind.Waiting,
                "Провайдер показывает свою страницу",
                $"Вместо сайтов открывается {facts.ProviderPage}: похоже, закончились деньги на счёте или сеть просит войти. Обход здесь не поможет — откройте эту страницу в браузере.",
                "Warn",
                IsActive: true);
        }

        if (facts.ProviderDownSince is { } downSince)
        {
            var minutes = Math.Max(1, (int)Math.Round(Math.Max(0, (facts.Now - downSince).TotalMinutes)));
            return new OrchestraStatusView(
                OrchestraStatusKind.ProviderDown,
                "Сбой у провайдера",
                $"Похоже, дело не в NetZapret: уже {minutes} мин не открываются даже обычные сайты без обхода. Менять настройки не нужно — перезагрузите роутер или проверьте линию провайдера.",
                "Warn",
                IsActive: true);
        }

        if (!string.IsNullOrWhiteSpace(facts.ActiveTunnel))
        {
            return new OrchestraStatusView(
                OrchestraStatusKind.Working,
                "Работает",
                $"Работает VPN-туннель «{facts.ActiveTunnel}»: трафик в нём обхода не требует, для остальных соединений оркестратор работает как обычно.",
                "Accent",
                IsActive: true);
        }

        bool IsRecent(DateTimeOffset? at) =>
            at is { } t && facts.Now - t <= RelearnWindow && facts.Now >= t - TimeSpan.FromSeconds(5);

        if (IsRecent(facts.LastDpiChangeAt))
        {
            return new OrchestraStatusView(
                OrchestraStatusKind.Relearning,
                "Переобучается",
                "Провайдер сменил блокировку: автозакрепления сброшены, стратегии подбираются заново.",
                "Warn",
                IsActive: true);
        }

        if (facts.EventsTotal == 0)
        {
            if (facts.LockedSites > 0)
            {
                return new OrchestraStatusView(
                    OrchestraStatusKind.Working,
                    "Работает",
                    "Закреплённые сайты открываются со своей стратегией. Новых соединений в этом запуске пока не было.",
                    "Accent",
                    IsActive: true);
            }

            return new OrchestraStatusView(
                OrchestraStatusKind.Waiting,
                "Ждёт соединений",
                "Откройте сайт в браузере: оркестратор начнёт пробовать стратегии и запомнит рабочую.",
                "Accent",
                IsActive: true);
        }

        if (IsRecent(facts.LastUnlockAt))
        {
            return new OrchestraStatusView(
                OrchestraStatusKind.Relearning,
                "Переобучается",
                "У части сайтов закреплённая стратегия перестала срабатывать — подбирается новая.",
                "Warn",
                IsActive: true);
        }

        if (Math.Max(facts.LockedSites, facts.LocksSession) > 0)
        {
            return new OrchestraStatusView(
                OrchestraStatusKind.Working,
                "Работает",
                "Закреплённые сайты открываются со своей стратегией, для новых сайтов она подбирается сама.",
                "Accent",
                IsActive: true);
        }

        return new OrchestraStatusView(
            OrchestraStatusKind.Learning,
            "Подбирает стратегии",
            "Пробует стратегии на сайтах, которые вы открываете; удачную закрепит после нескольких проверок подряд.",
            "Warn",
            IsActive: true);
    }
}

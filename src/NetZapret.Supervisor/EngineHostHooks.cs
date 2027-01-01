using NetZapret.Subscriptions;

namespace NetZapret.Supervisor;

/// <summary>
/// Обратные вызовы от ядра управления движками к клиентскому хосту (окно WPF/Avalonia, демон, CLI).
/// </summary>
/// <remarks>
/// По умолчанию все обработчики безопасны и ничего не требуют от UI — это позволяет
/// вызывать <see cref="TunnelConfig"/>, <see cref="SupervisorHost"/>, <see cref="EngineControl"/>
/// и <see cref="PendingChangesService"/> из безоконного CLI, системного демона или тестов.
/// </remarks>
public static class EngineHostHooks
{
    /// <summary>Возвращает <c>true</c>, когда хост уже завершается и фоновые службы поднимать не нужно.</summary>
    public static Func<bool> IsHostExiting { get; set; } = static () => false;

    /// <summary>
    /// Путь к исполняемому файлу, который умеет запускаться с ключом <see cref="SupervisorHost.Switch"/>.
    /// По умолчанию — текущий процесс (подходит для окна); консольная утилита <c>nz</c> или другой
    /// внешний клиент может подставить путь к <c>NetZapret.exe</c> / <c>netzapretd</c>.
    /// </summary>
    public static Func<string?> SupervisorExecutablePath { get; set; } = static () => Environment.ProcessPath;

    /// <summary>Подтверждение перезапуска движков у пользователя (например, предупреждение про Riot Vanguard).</summary>
    public static Func<bool> ConfirmRestart { get; set; } = static () => true;

    /// <summary>Показать пользователю уведомление об ошибке запуска/перезапуска движков.</summary>
    public static Action<ProblemNotice?, bool>? NotifyProblem { get; set; }

    /// <summary>Напомнить пользователю о скором истечении подписки.</summary>
    public static Action<string, string, SubscriptionInfo>? RemindSubscriptionExpiry { get; set; }

    /// <summary>Предупредить, что закреплённый сервер пропал из подписки.</summary>
    public static Action<string>? WarnMissingPinnedServer { get; set; }

    /// <summary>Сбросить предупреждение о пропавшем закреплённом сервере.</summary>
    public static Action? ClearMissingPinnedServer { get; set; }

    /// <summary>Запланировать фоновое перечитывание подписок, взятых при старте из запаса.</summary>
    public static Action<IReadOnlyList<PoolPart>>? ScheduleDeferredSubscriptionRecheck { get; set; }

    /// <summary>Вызывается после отката файла сетевого профиля на диске (для сброса кэшей UI).</summary>
    public static event Action? ProfileReverted;

    internal static void NotifyProfileReverted() => ProfileReverted?.Invoke();
}

namespace NetZapret.Core;

/// <summary>
/// Общая точка записи коротких сообщений библиотек в журнал приложения.
/// </summary>
/// <remarks>
/// Позволяет библиотекам <c>Core</c>, <c>Subscriptions</c>, <c>Proxy</c> и <c>Zapret</c>
/// писать в единый <c>runtime/supervisor.log</c> без ссылки на <c>NetZapret.Supervisor</c>
/// или конкретный UI: обработчик <see cref="Sink"/> подключает <c>SupervisorJournal</c>.
/// </remarks>
public static class AppJournal
{
    /// <summary>Приёмник строк журнала (<c>source</c>, <c>message</c>); <c>null</c> — записи отбрасываются.</summary>
    public static Action<string, string>? Sink { get; set; }

    /// <summary>Пишет строку в журнал через подключённый <see cref="Sink"/>, глотая ошибки записи.</summary>
    public static void Write(string source, string message)
    {
        try
        {
            Sink?.Invoke(source, message);
        }
        catch (Exception)
        {
            // Потеря строки журнала не должна ронять операцию, о которой она сообщает.
        }
    }
}

namespace NetZapret.Core.PendingChanges;

/// <summary>Состояние автомата виджета «Неприменённые изменения».</summary>
public enum PendingWidgetPhase
{
    /// <summary>Изменений нет или движки остановлены — виджет скрыт.</summary>
    Hidden,

    /// <summary>Есть отличия между запущенным конфигом и черновиком на диске.</summary>
    Dirty,

    /// <summary>Идёт перезапуск движков для применения изменений.</summary>
    Restarting,

    /// <summary>Перезапуск завершился успешно; держим галочку 1,5 с перед уходом.</summary>
    Success,

    /// <summary>Плавный уход и схлопывание высоты перед переходом в <see cref="Hidden"/>.</summary>
    Exiting,
}

/// <summary>
/// Одно неприменённое изменение конфигурации — для поштучного просмотра и отката.
/// </summary>
/// <param name="Key">Стабильный ключ настройки или правила (например <c>dns.direct</c>, <c>route:domain:*.example.com</c>).</param>
/// <param name="Category">Категория для группировки в списке («Режим», «DNS», «Split-DNS», «Десинк», «Маршруты», «VPN и туннель», «TG Proxy», «Журнал»).</param>
/// <param name="Label">Читаемое название настройки или правила.</param>
/// <param name="OldValue">Значение в запущенном конфиге.</param>
/// <param name="NewValue">Новое значение в черновике.</param>
/// <param name="CanRevert">Доступен ли поштучный откат этого пункта.</param>
public sealed record PendingChange(
    string Key,
    string Category,
    string Label,
    string OldValue,
    string NewValue,
    bool CanRevert = true)
{
    /// <summary>
    /// Компактная строка перехода «Было → Стало» для привязки в XAML.
    /// Для внешних уведомлений без исходного значения (<see cref="OldValue"/> пусто)
    /// выводит только <see cref="NewValue"/> без ведущей стрелки.
    /// </summary>
    public string Transition => string.IsNullOrEmpty(OldValue)
        ? NewValue
        : $"{OldValue} \u2192 {NewValue}";
}

/// <summary>Группа неприменённых изменений одной категории для отображения в Popover.</summary>
public sealed record PendingChangeGroup(
    string Category,
    IReadOnlyList<PendingChange> Items);

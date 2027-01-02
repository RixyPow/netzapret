using System.Windows;
using System.Windows.Controls;
using NetZapret.Core.PendingChanges;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>
/// Единая точка для уведомлений о необходимости перезапустить движки.
/// </summary>
/// <remarks>
/// <para>
/// Все уведомления о перезапуске в окне (отслеживаемые настройки <c>netzapret.json</c>,
/// маршруты <c>rules.user.yaml</c>, моды, подписки, пины <c>hosts</c>, модули пресета,
/// фоновое автообучение) идут в виджет «Неприменённые изменения» слева
/// (<see cref="PendingChangesService"/>) — без отдельного всплывающего тоста в окне.
/// </para>
/// <para>
/// Для фоновых событий (<see cref="Show"/>, <see cref="ShowExternal"/>,
/// <see cref="NotifyBackgroundSetting"/>), когда окно скрыто в трее, свёрнуто или неактивно,
/// дополнительно отправляется системное уведомление трея (<see cref="TrayIcon.OfferRestart"/>).
/// </para>
/// </remarks>
public static class RestartOffer
{
    private static readonly object HintGate = new();
    private static (WeakReference<TextBlock> Target, string Text)? _lastSettingHint;

    static RestartOffer()
    {
        PendingChangesService.Current.SettingHintsStale += ClearStaleSettingHint;
    }

    /// <summary>
    /// Внешнее или фоновое событие с произвольной строкой причины: добавляет пункт
    /// в виджет слева, а при скрытом/неактивном окне шлёт уведомление трея.
    /// </summary>
    public static void Show(string what)
    {
        if (string.IsNullOrWhiteSpace(what))
            return;

        var trimmed = what.Trim();
        ShowExternal(
            key: $"ext:notice:{NormalizeKeyPart(trimmed)}",
            category: InferCategory(trimmed),
            label: trimmed,
            oldValue: string.Empty,
            newValue: "применится после перезапуска",
            balloonTitle: trimmed);
    }

    /// <summary>
    /// Структурированное внешнее или фоновое событие: сразу регистрирует пункт в виджете слева,
    /// а если окно скрыто, свёрнуто или не в фокусе — дополнительно шлёт уведомление трея.
    /// </summary>
    public static void ShowExternal(
        string key,
        string category,
        string label,
        string oldValue,
        string newValue,
        string? balloonTitle = null)
    {
        PendingChangesService.Current.RecordExternalChange(key, category, label, oldValue, newValue);

        var title = string.IsNullOrWhiteSpace(balloonTitle) ? label : balloonTitle.Trim();
        NotifyTrayIfWindowNotSeen(title);
    }

    /// <summary>
    /// Внешнее изменение, сделанное прямо в окне (модальное окно, кнопка на вкладке):
    /// добавляет пункт в виджет слева без всплывающего тоста и без балуна трея.
    /// </summary>
    public static void OfferExternal(
        string key,
        string category,
        string label,
        string oldValue,
        string newValue)
    {
        PendingChangesService.Current.RecordExternalChange(key, category, label, oldValue, newValue);
    }

    /// <summary>Внешнее изменение в разделе окна (подписки, ключи, модули пресета) — только виджет слева.</summary>
    public static void OfferExternal(
        this UserControl view,
        string key,
        string category,
        string label,
        string oldValue,
        string newValue)
    {
        RememberSettingHint(view);
        PendingChangesService.Current.RecordExternalChange(key, category, label, oldValue, newValue);
    }

    /// <summary>
    /// Фоновое изменение отслеживаемой настройки (например автовыбор DNS):
    /// обновляет виджет без тоста в окне, а при скрытом/неактивном окне шлёт уведомление трея.
    /// </summary>
    public static void NotifyBackgroundSetting(string what)
    {
        PendingChangesService.Current.NotifyChanged();
        NotifyTrayIfWindowNotSeen(what);
    }

    /// <summary>Отслеживаемая правка настроек или маршрутов в разделе окна — только виджет слева.</summary>
    public static void Offer(this UserControl view, string what)
    {
        _ = what;
        RememberSettingHint(view);
        PendingChangesService.Current.NotifyChanged();
    }

    /// <summary>Нормализует часть ключа внешнего изменения (без пробелов и разницы регистра).</summary>
    internal static string NormalizeKeyPart(string value) =>
        value.Trim().ToLowerInvariant();

    private static void NotifyTrayIfWindowNotSeen(string what)
    {
        if (string.IsNullOrWhiteSpace(what))
            return;

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var app = Application.Current;
            if (app is null || App.Exiting)
                return;

            var window = app.Windows.OfType<MainWindow>().FirstOrDefault();
            bool seen = window is { IsVisible: true, IsActive: true } && window.WindowState != WindowState.Minimized;

            if (!seen)
                TrayIcon.Current?.OfferRestart(what);
        });
    }

    private static string InferCategory(string reason)
    {
        if (reason.Contains("мод", StringComparison.OrdinalIgnoreCase))
            return PendingChangesDiff.CategoryMods;
        if (reason.Contains("hosts", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("пин", StringComparison.OrdinalIgnoreCase))
            return PendingChangesDiff.CategoryHosts;
        if (reason.Contains("подписк", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("ключ", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("REALITY", StringComparison.OrdinalIgnoreCase))
            return PendingChangesDiff.CategoryVpn;
        if (reason.Contains("пресет", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("модуль", StringComparison.OrdinalIgnoreCase))
            return PendingChangesDiff.CategoryDesync;
        if (reason.Contains("маршрут", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("Discord", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("Roblox", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("ARC Raiders", StringComparison.OrdinalIgnoreCase))
            return PendingChangesDiff.CategoryRoutes;
        return PendingChangesDiff.CategoryOther;
    }

    /// <summary>
    /// Запоминает текущую строку <c>Status</c> вкладки (по слабой ссылке, чтобы не удерживать выгруженное окно),
    /// чтобы очистить её, если изменение вернут обратно вручную или применят перезапуском.
    /// </summary>
    internal static void RememberSettingHint(UserControl view)
    {
        if (view.FindName("Status") is TextBlock status && !string.IsNullOrEmpty(status.Text))
        {
            lock (HintGate)
                _lastSettingHint = (new WeakReference<TextBlock>(status), status.Text);
        }
    }

    /// <summary>
    /// Очищает запомненную подсказку <c>Status</c>, только если текст в ней не успел смениться
    /// на ошибку записи или статус другой операции (например, замера задержки).
    /// </summary>
    internal static void ClearStaleSettingHint()
    {
        (WeakReference<TextBlock> Target, string Text)? entry;
        lock (HintGate)
            entry = _lastSettingHint;

        if (entry is not { } hint || !hint.Target.TryGetTarget(out var status))
            return;

        void Apply()
        {
            if (string.Equals(status.Text, hint.Text, StringComparison.Ordinal))
            {
                status.Text = string.Empty;
                lock (HintGate)
                {
                    if (_lastSettingHint is { } cur && ReferenceEquals(cur.Target, hint.Target) && cur.Text == hint.Text)
                        _lastSettingHint = null;
                }
            }
        }

        if (status.Dispatcher.HasShutdownStarted || status.Dispatcher.HasShutdownFinished)
            return;

        if (status.CheckAccess())
            Apply();
        else
            _ = status.Dispatcher.BeginInvoke(Apply);
    }
}

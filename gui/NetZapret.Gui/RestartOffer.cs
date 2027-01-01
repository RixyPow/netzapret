using System.Windows;
using System.Windows.Controls;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>
/// Уведомления о необходимости перезапустить движки.
/// </summary>
/// <remarks>
/// <para>
/// Отслеживаемые настройки (<c>netzapret.json</c>) и маршруты (<c>rules.user.yaml</c>)
/// обновляют виджет «Неприменённые изменения» (<see cref="PendingChangesService"/>) через
/// <see cref="Offer"/> без всплывающего тоста.
/// </para>
/// <para>
/// Фоновые и внешние события (подписки, автообучение адресов игр, пины hosts, моды,
/// DNS адаптеров, модули пресетов) продолжают использовать прежний тост окна
/// (<see cref="Show"/> и <see cref="OfferToast"/>) и уведомление трея, когда окно скрыто.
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

    /// <summary>Внешнее или фоновое событие: обновляет виджет, показывает тост в видимом окне и шлёт уведомление трея, если окно не в фокусе.</summary>
    public static void Show(string what) => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        var app = Application.Current;
        if (app is null || App.Exiting)
            return;

        PendingChangesService.Current.NotifyChanged();

        var window = app.Windows.OfType<MainWindow>().FirstOrDefault();
        bool seen = window is { IsVisible: true, IsActive: true } && window.WindowState != WindowState.Minimized;

        if (window is { IsVisible: true } && window.WindowState != WindowState.Minimized)
            window.OfferRestart(what);

        if (!seen)
            TrayIcon.Current?.OfferRestart(what);
    });

    /// <summary>
    /// Фоновое изменение отслеживаемой настройки (например автовыбор DNS):
    /// обновляет виджет без тоста в окне, а при скрытом/неактивном окне шлёт уведомление трея.
    /// </summary>
    public static void NotifyBackgroundSetting(string what) => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        var app = Application.Current;
        if (app is null || App.Exiting)
            return;

        PendingChangesService.Current.NotifyChanged();

        var window = app.Windows.OfType<MainWindow>().FirstOrDefault();
        bool seen = window is { IsVisible: true, IsActive: true } && window.WindowState != WindowState.Minimized;

        if (!seen)
            TrayIcon.Current?.OfferRestart(what);
    });

    /// <summary>Отслеживаемая правка настроек или маршрутов в разделе окна — только виджет, без старого тоста.</summary>
    public static void Offer(this UserControl view, string what)
    {
        _ = what;
        RememberSettingHint(view);
        PendingChangesService.Current.NotifyChanged();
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

    /// <summary>Неотслеживаемое внешнее действие в разделе окна (подписки, модули пресета) — старый тост + обновление виджета.</summary>
    public static void OfferToast(this UserControl view, string what)
    {
        PendingChangesService.Current.NotifyChanged();
        (Window.GetWindow(view) as MainWindow
            ?? Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault())
        ?.OfferRestart(what);
    }
}

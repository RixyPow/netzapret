using System.Windows;
using System.Windows.Controls;

namespace NetZapret.Gui;

/// <summary>
/// Предложение перезапустить движки — из фона (плашкой или уведомлением трея)
/// и из разделов окна (только плашкой в главном окне).
/// </summary>
/// <remarks>
/// <para>
/// Адреса игры из «Наблюдения» (<see cref="ProgramRouteNotice"/>) и журналов
/// (<see cref="LogLearnWatch"/>) дописываются в фоне, когда окна может не быть
/// на экране: <see cref="Show"/> ставит плашку, если окно видно, и шлёт
/// уведомление трея (<see cref="TrayIcon.OfferRestart"/>), если окно не в фокусе.
/// </para>
/// <para>
/// Разделы окна пользуются <see cref="Offer"/>: синхронно в потоке интерфейса и
/// без всплывающего уведомления в трее.
/// </para>
/// </remarks>
public static class RestartOffer
{
    public static void Show(string what) => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        var app = Application.Current;
        if (app is null || App.Exiting)
            return;

        var window = app.Windows.OfType<MainWindow>().FirstOrDefault();
        bool seen = window is { IsVisible: true, IsActive: true } && window.WindowState != WindowState.Minimized;

        if (window is { IsVisible: true } && window.WindowState != WindowState.Minimized)
            window.OfferRestart(what);

        if (!seen)
            TrayIcon.Current?.OfferRestart(what);
    });

    /// <summary>Показывает плашку перезапуска в главном окне без уведомления трея.</summary>
    public static void Offer(this UserControl view, string what) =>
        (Window.GetWindow(view) as MainWindow
            // Раздел в своём окне (журнал, 07.10) — предложение показывает главное.
            ?? Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault())
        ?.OfferRestart(what);
}

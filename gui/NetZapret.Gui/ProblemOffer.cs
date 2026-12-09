using System.Windows;
using NetZapret.Core;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>
/// Показывает уведомление о возникшей проблеме с кнопкой сбора и отправки отчёта
/// разработчику — в окне (<see cref="MainWindow.OfferProblemReport"/>) или в трее
/// (<see cref="TrayIcon.OfferProblemReport"/>), если окно спрятано или свёрнуто.
/// </summary>
/// <remarks>
/// Уважает настройку <see cref="AppSettings.OfferReportSend"/> и завершение мастера
/// первого запуска (<see cref="AppSettings.OnboardingDone"/>), а от повторов и спама
/// защищается через <see cref="ProblemOfferGate"/>.
/// </remarks>
internal static class ProblemOffer
{
    private static readonly ProblemOfferGate Gate = new();

    public static void Notify(ProblemNotice? notice, bool immediateUserAction = false)
    {
        if (notice is null || App.Exiting)
            return;

        var app = Application.Current;
        if (app is null || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
            return;

        _ = app.Dispatcher.BeginInvoke(async () =>
        {
            if (App.Exiting)
                return;

            var window = app.Windows.OfType<MainWindow>().FirstOrDefault();
            var tray = TrayIcon.Current;

            // В изолированных тестах разделов нет ни главного окна, ни трея — выходим сразу,
            // не читая с диска пользовательские настройки.
            if (window is null && tray is null)
                return;

            if (window is { IsCollectingProblemReport: true })
                return;

            AppSettings settings;
            try
            {
                settings = await Task.Run(() => AppSettings.Load(AppSettings.DefaultPath));
            }
            catch (Exception)
            {
                return;
            }

            if (App.Exiting || !settings.OnboardingDone || !settings.OfferReportSend)
                return;

            if (!Gate.TryAccept(notice, immediateUserAction))
                return;

            window = app.Windows.OfType<MainWindow>().FirstOrDefault();
            bool visible = window is { IsVisible: true } && window.WindowState != WindowState.Minimized;
            bool seen = visible && window!.IsActive;

            if (visible)
                window!.OfferProblemReport(notice);

            if (!seen)
                TrayIcon.Current?.OfferProblemReport(notice);
        });
    }

    /// <summary>Прячет карточку проблемы движков, если все службы восстановились.</summary>
    public static void ClearEngineProblem()
    {
        var app = Application.Current;
        if (app is null || App.Exiting || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
            return;

        _ = app.Dispatcher.BeginInvoke(() =>
        {
            app.Windows.OfType<MainWindow>().FirstOrDefault()?.ClearEngineProblemToast();
        });
    }
}

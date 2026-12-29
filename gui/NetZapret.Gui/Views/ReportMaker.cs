using System.Diagnostics;
using System.IO;
using System.Net;
using System.Windows;
using NetZapret.Core;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Views;

/// <summary>
/// Отчёт для разбора — одно на «Диагностику» и простую «Главную».
/// </summary>
/// <remarks>
/// С 11.11 кнопка есть и внизу простой «Главной» («Собрать отчёт для разбора»):
/// за отчётом приходят, когда что-то не так, и идти за ним в «Диагностику» —
/// лишний шаг. Сборка и вычистка — в библиотеке (<see cref="SupportReport"/>),
/// ссылки подписок она находит сама; здесь запуск в фоне, предложение отправить
/// разработчику (<see cref="ReportSendWindow"/>) и проводник.
/// </remarks>
internal static class ReportMaker
{
    /// <summary>
    /// Собирает отчёт, при включённой настройке предлагает отправить его разработчику,
    /// а при отказе (или отключённом окне) показывает архив в проводнике.
    /// </summary>
    /// <returns>Итог словами: где отчёт и что внутри — или почему не собрался.</returns>
    public static Task<string> MakeAsync(Window? owner = null) =>
        MakeCoreAsync(owner, forceSendWindow: false, initialDescription: null, continueTicket: null);

    /// <summary>
    /// Собирает отчёт и сразу открывает форму отправки разработчику (из уведомления о проблеме),
    /// с предзаполненным кратким описанием проблемы.
    /// </summary>
    public static Task<string> MakeAndSendAsync(Window? owner, string? initialDescription = null) =>
        MakeCoreAsync(owner, forceSendWindow: true, initialDescription: initialDescription, continueTicket: null);

    /// <summary>
    /// Собирает свежий отчёт и открывает форму отправки в рамках уже открытого обращения
    /// (<c>NZ-XXXXXX</c>), чтобы ответ пользователя прикрепился к той же ветке.
    /// </summary>
    public static Task<string> MakeAndContinueTicketAsync(Window owner, Core.Notifications.SubmittedTicket ticket) =>
        MakeCoreAsync(owner, forceSendWindow: true, initialDescription: null, continueTicket: ticket);

    private static async Task<string> MakeCoreAsync(
        Window? owner,
        bool forceSendWindow,
        string? initialDescription,
        Core.Notifications.SubmittedTicket? continueTicket)
    {
        try
        {
            var result = await Task.Run(() => SupportReport.Create(MainWindow.Version(), machine: true));
            var offer = forceSendWindow || await Task.Run(() => AppSettings.Load(AppSettings.DefaultPath).OfferReportSend);

            if (offer && owner is not null && owner.IsLoaded && owner.IsVisible && !App.Exiting)
            {
                var tunnel = await Task.Run(TunnelForReport);
                if (!owner.IsLoaded || !owner.IsVisible || App.Exiting)
                    return $"Отчёт готов: {Path.GetFileName(result.Path)} — в папке reports.";

                var dialog = new ReportSendWindow(
                    result,
                    tunnel,
                    initialDescription: initialDescription,
                    continueTicket: continueTicket)
                {
                    Owner = owner,
                };
                dialog.ShowDialog();

                if (dialog.Sent && !string.IsNullOrWhiteSpace(dialog.OutcomeMessage))
                    return dialog.OutcomeMessage;
            }

            RevealInExplorer(result.Path);

            return $"Отчёт готов: {Path.GetFileName(result.Path)} — в папке reports. "
                + $"Внутри: {string.Join(", ", result.Files)}.";
        }
        catch (Exception ex)
        {
            return "Отчёт не собрался: " + ex.Message;
        }
    }

    private static void RevealInExplorer(string path)
    {
        try
        {
            Process.Start("explorer.exe", $"/select,\"{path}\"")?.Dispose();
        }
        catch (Exception)
        {
            // Проводник не открылся — путь назван в итоге, файл на месте.
        }
    }

    /// <summary>
    /// Вход работающего туннеля (<c>health-in</c>) для запасной отправки отчёта,
    /// если воркер недоступен напрямую; <c>null</c> — туннель не поднят.
    /// </summary>
    private static IWebProxy? TunnelForReport()
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);

            if (!settings.NeedsProxy || !settings.HasTunnelExit || !EngineControl.IsRunning)
                return null;

            return Proxy.EngineKeys.Current()?.Proxy(Proxy.EnginePorts.CurrentHealthPort());
        }
        catch (Exception)
        {
            return null;
        }
    }
}

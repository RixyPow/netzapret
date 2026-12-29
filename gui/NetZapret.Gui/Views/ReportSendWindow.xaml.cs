using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using NetZapret.Core;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Views;

/// <summary>
/// Форма отправки собранного отчёта разработчику: описание проблемы,
/// необязательный контакт, «Не показывать больше» и отправка через воркер
/// (напрямую, а при недоступности — через работающий туннель).
/// </summary>
public partial class ReportSendWindow : Window
{
    private readonly SupportReportResult _report;
    private readonly IWebProxy? _tunnelProxy;
    private readonly string? _endpointOverride;
    private readonly string _settingsPath;
    private readonly Core.Notifications.NotificationHub _notifications;
    private readonly Core.Notifications.SubmittedTicket? _continueTicket;
    private CancellationTokenSource? _sendCts;
    private bool _sending;
    private bool _preferenceSaved;

    /// <summary>Успешно ли отправлен отчёт.</summary>
    public bool Sent { get; private set; }

    /// <summary>Итоговое сообщение отправки (для строки статуса вызывающего раздела).</summary>
    public string? OutcomeMessage { get; private set; }

    public ReportSendWindow(
        SupportReportResult report,
        IWebProxy? tunnelProxy,
        string? endpointOverride = null,
        string? settingsPath = null,
        string? initialDescription = null,
        Core.Notifications.SubmittedTicket? continueTicket = null,
        Core.Notifications.NotificationHub? notificationsHub = null)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        _report = report;
        _tunnelProxy = tunnelProxy;
        _endpointOverride = endpointOverride;
        _settingsPath = settingsPath ?? AppSettings.DefaultPath;
        _notifications = notificationsHub ?? Core.Notifications.NotificationHub.Default;
        _continueTicket = continueTicket ?? _notifications.GetActiveTickets().FirstOrDefault();

        MaxHeight = SystemParameters.WorkArea.Height - 40;

        if (_continueTicket is not null)
        {
            ContinueTicketBox.Visibility = Visibility.Visible;
            ContinueTicketCheck.Content = $"Продолжить обращение {_continueTicket.TicketId} (сохранить прежний номер)";
            ContinueTicketCheck.IsChecked = true;
            ApplyContinueMode();
        }

        var fileName = Path.GetFileName(report.Path);
        var sizeLabel = FormatSize(report.Path);
        ArchiveNote.Text = $"Архив {fileName}{sizeLabel} уже сохранён в папке reports.";

        var meta = ReportSender.ExtractMeta(report.Path);
        var ispNote = string.IsNullOrWhiteSpace(meta.Isp) ? "оператор (без IP)" : $"оператор: {meta.Isp}";
        PrivacyNote.Text = $"Уйдёт: описание, журналы, маршруты, диагностика, {ispNote}. "
            + "Ссылки подписок, ключи серверов и домашний IP в отчёт не входят.";

        if (!string.IsNullOrWhiteSpace(initialDescription))
        {
            var trimmed = initialDescription.Trim();
            DescriptionBox.Text = trimmed.Length <= ReportSender.MaxDescriptionChars
                ? trimmed
                : trimmed[..ReportSender.MaxDescriptionChars];
            DescriptionBox.CaretIndex = DescriptionBox.Text.Length;
            SendButton.IsEnabled = true;
        }

        Closing += OnWindowClosing;
        Loaded += (_, _) => DescriptionBox.Focus();
    }

    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        WindowAutomation.PeerFor(this);

    private void OnContinueTicketToggle(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;

        ApplyContinueMode();
    }

    private void ApplyContinueMode()
    {
        bool continuing = _continueTicket is not null && ContinueTicketCheck.IsChecked == true;
        if (continuing)
        {
            Title = $"Ответ по обращению {_continueTicket!.TicketId}";
            HeaderTitle.Text = $"Ответ по обращению {_continueTicket.TicketId}";
            DescriptionHeading.Text = "Что изменилось после ответа разработчика?";
            Hint.SetText(DescriptionBox, "Опишите результат проверки: что помогло, а что по-прежнему не открывается…");
        }
        else
        {
            Title = "Отправить отчёт разработчику?";
            HeaderTitle.Text = "Хотите отправить отчёт разработчику?";
            DescriptionHeading.Text = "Опишите проблему";
            Hint.SetText(DescriptionBox, "Что именно не работает, с какого времени, открывается ли в инкогнито или через другой пресет…");
        }
    }

    private void OnDescriptionChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_sending || Sent)
            return;

        SendButton.IsEnabled = !string.IsNullOrWhiteSpace(DescriptionBox.Text);
    }

    private void OnOpenArchive(object sender, RoutedEventArgs e) =>
        ShellOpen.RevealInExplorer(_report.Path, this,
            ex => SayStatus("Не удалось открыть проводник: " + ex.GetBaseException().Message, "Danger"));

    private async void OnSend(object sender, RoutedEventArgs e)
    {
        if (_sending || Sent)
            return;

        var description = DescriptionBox.Text.Trim();
        if (description.Length == 0)
        {
            SayStatus("Опишите проблему перед отправкой.", "Danger");
            return;
        }

        _sending = true;
        SetInputsEnabled(false);
        SendButton.Content = "Отправляю…";
        SayStatus("Отправляю отчёт разработчику…", "Muted");

        var cts = new CancellationTokenSource();
        _sendCts = cts;
        var token = cts.Token;

        try
        {
            var useContinue = _continueTicket is not null && ContinueTicketCheck.IsChecked == true;
            var submission = new ReportSubmission(
                ArchivePath: _report.Path,
                Description: description,
                Contact: ContactBox.Text,
                TicketId: useContinue ? _continueTicket!.TicketId : null,
                ReplyToken: useContinue ? _continueTicket!.ReplyToken : null);

            var progress = new Progress<string>(text =>
            {
                if (IsLoaded && !token.IsCancellationRequested)
                    SayStatus(text, "Muted");
            });

            var result = await Task.Run(
                () => ReportSender.SendAsync(submission, _tunnelProxy, progress, token, _endpointOverride),
                token);

            if (!IsLoaded)
                return;

            OutcomeMessage = result.Message;

            if (result.Sent)
            {
                Sent = true;
                if (!string.IsNullOrWhiteSpace(result.TicketId) && !string.IsNullOrWhiteSpace(result.ReplyToken))
                {
                    try
                    {
                        if (result.Continued)
                        {
                            _notifications.RecordUserFollowUp(
                                result.TicketId,
                                result.ReplyToken,
                                description,
                                result.FollowUpId);
                        }
                        else
                        {
                            _notifications.RegisterTicket(
                                result.TicketId,
                                result.ReplyToken,
                                description);
                        }
                    }
                    catch (Exception)
                    {
                        // Не мешаем подтверждению отправки при сбое записи локального кэша обращений.
                    }
                }

                SayStatus(result.Message, "Accent");
                SendButton.Content = "Отправлено";
                SendButton.IsEnabled = false;
                CloseButton.Content = "Закрыть";
                CloseButton.IsEnabled = true;
                SavePreferenceIfRequested();
            }
            else
            {
                SayStatus(result.Message, "Danger");
                SendButton.Content = "Повторить";
                SetInputsEnabled(true);
                SendButton.IsEnabled = !string.IsNullOrWhiteSpace(DescriptionBox.Text);
            }
        }
        catch (OperationCanceledException)
        {
            if (IsLoaded)
            {
                SayStatus("Отправка отменена.", "Muted");
                SendButton.Content = "Отправить";
                SetInputsEnabled(true);
                SendButton.IsEnabled = !string.IsNullOrWhiteSpace(DescriptionBox.Text);
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                SayStatus("Ошибка отправки: " + ex.GetBaseException().Message, "Danger");
                SendButton.Content = "Повторить";
                SetInputsEnabled(true);
                SendButton.IsEnabled = !string.IsNullOrWhiteSpace(DescriptionBox.Text);
            }
        }
        finally
        {
            if (ReferenceEquals(_sendCts, cts))
                _sendCts = null;
            cts.Dispose();
            _sending = false;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        SavePreferenceIfRequested();
        DialogResult = Sent;
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Только отменяем: освобождает CTS сама OnSend в finally, иначе
        // закрытие окна во время отправки могло дать ObjectDisposedException.
        try { _sendCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        SavePreferenceIfRequested();
    }

    private void SetInputsEnabled(bool enabled)
    {
        DescriptionBox.IsEnabled = enabled;
        ContactBox.IsEnabled = enabled;
        ContinueTicketCheck.IsEnabled = enabled;
        SendButton.IsEnabled = enabled;
    }

    private void SayStatus(string text, string brushKey)
    {
        StatusText.Text = text;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        StatusText.Visibility = Visibility.Visible;
    }

    internal void SavePreferenceIfRequested()
    {
        if (_preferenceSaved || DontShowAgain.IsChecked != true)
            return;

        _preferenceSaved = true;

        try
        {
            var current = AppSettings.Load(_settingsPath);
            if (current.OfferReportSend)
                (current with { OfferReportSend = false }).Save(_settingsPath);
        }
        catch (Exception)
        {
            // Не удалось сохранить галочку — не мешаем закрытию окна.
        }
    }

    private static string FormatSize(string path)
    {
        try
        {
            var bytes = new FileInfo(path).Length;
            return bytes switch
            {
                >= 1024 * 1024 => $" ({bytes / (1024.0 * 1024.0):0.0} МБ)",
                >= 1024 => $" ({bytes / 1024.0:0} КБ)",
                _ => $" ({bytes} Б)",
            };
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }
}

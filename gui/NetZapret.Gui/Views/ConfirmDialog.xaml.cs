using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;

namespace NetZapret.Gui.Views;

/// <summary>Смысловой тон окна подтверждения.</summary>
internal enum ConfirmTone
{
    Neutral,
    Warn,
    Danger,
}

/// <summary>
/// Тематическое окно подтверждения и уведомления взамен белого Win32 <see cref="MessageBox"/>.
/// </summary>
public partial class ConfirmDialog : Window
{
    private readonly bool _destructive;

    internal ConfirmDialog(
        string title,
        string message,
        string confirmText,
        string? cancelText,
        ConfirmTone tone,
        bool destructive)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        _destructive = destructive;
        MaxHeight = Math.Max(260, SystemParameters.WorkArea.Height - 48);

        Title = title;
        Heading.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;

        if (string.IsNullOrEmpty(cancelText))
        {
            CancelButton.Visibility = Visibility.Collapsed;
            ConfirmButton.IsCancel = true;
            ConfirmButton.IsDefault = true;
        }
        else
        {
            CancelButton.Content = cancelText;
            // Для опасных операций Enter по умолчанию безопасно отменяет, а не подтверждает удаление.
            ConfirmButton.IsDefault = !destructive;
            CancelButton.IsDefault = destructive;
        }

        ConfirmButton.SetResourceReference(StyleProperty, destructive ? "Destructive" : "Primary");

        var (glyph, accentKey) = tone switch
        {
            ConfirmTone.Danger => ("\uE74D", "Danger"),
            ConfirmTone.Warn => ("\uE7BA", "Warn"),
            _ => ("\uE946", "Accent"),
        };

        ToneGlyph.Text = glyph;
        ToneGlyph.SetResourceReference(TextBlock.ForegroundProperty, accentKey);
        if (tone != ConfirmTone.Neutral)
            ToneTile.SetResourceReference(Border.BorderBrushProperty, accentKey);

        Loaded += (_, _) =>
        {
            if (_destructive && CancelButton.Visibility == Visibility.Visible)
                Keyboard.Focus(CancelButton);
            else
                Keyboard.Focus(ConfirmButton);
        };
    }

    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    /// <summary>Показывает тематическое подтверждение и возвращает <c>true</c>, если пользователь подтвердил действие.</summary>
    internal static bool Ask(
        DependencyObject? owner,
        string title,
        string message,
        string confirmText = "Продолжить",
        string cancelText = "Отмена",
        ConfirmTone tone = ConfirmTone.Neutral,
        bool destructive = false)
    {
        var dialog = new ConfirmDialog(title, message, confirmText, cancelText, tone, destructive);
        AttachOwner(dialog, owner);
        return dialog.ShowDialog() == true;
    }

    /// <summary>Показывает тематическое уведомление с одной кнопкой закрытия.</summary>
    internal static void Info(
        DependencyObject? owner,
        string title,
        string message,
        string closeText = "Понятно",
        ConfirmTone tone = ConfirmTone.Neutral)
    {
        var dialog = new ConfirmDialog(title, message, closeText, cancelText: null, tone, destructive: false);
        AttachOwner(dialog, owner);
        dialog.ShowDialog();
    }

    private static void AttachOwner(Window dialog, DependencyObject? owner)
    {
        var ownerWindow = owner as Window ?? (owner is not null ? Window.GetWindow(owner) : null);
        if (ownerWindow is null && Application.Current is { } app)
        {
            foreach (Window w in app.Windows)
            {
                if (w != dialog && w.IsLoaded && w.IsVisible)
                {
                    ownerWindow = w;
                    if (w.IsActive)
                        break;
                }
            }
        }

        if (ownerWindow is { IsLoaded: true })
        {
            dialog.Owner = ownerWindow;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}

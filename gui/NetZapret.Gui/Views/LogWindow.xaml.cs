using System.Windows;
using System.Windows.Automation.Peers;

namespace NetZapret.Gui.Views;

/// <summary>
/// Журналы движков отдельным окном — открывается из «Диагностики» и с «Главной».
/// </summary>
/// <remarks>
/// Одно на программу: второе нажатие поднимает уже открытое, а не плодит
/// копии, читающие те же файлы. Без владельца — его можно отодвинуть
/// за главное окно и держать рядом, пока разбираешься в разделе.
/// </remarks>
public partial class LogWindow : Window
{
    private static LogWindow? _open;

    public LogWindow()
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        Closed += (_, _) =>
        {
            if (ReferenceEquals(_open, this))
                _open = null;
        };

        // Esc закрывает окно журналов, если не перехвачен полем поиска (Hint.Clearable).
        KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape && !e.Handled)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    /// <summary>Показывает журнал: открытый — поднимает, иначе открывает новый.</summary>
    public static void Open()
    {
        if (_open is { } shown)
        {
            if (shown.WindowState == WindowState.Minimized)
                shown.WindowState = WindowState.Normal;

            shown.Activate();
            return;
        }

        _open = new LogWindow();
        _open.Show();
    }
}

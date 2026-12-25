using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace NetZapret.Gui.Views;

/// <summary>Окно настроек отдельного мода в цветах текущей темы NetZapret.</summary>
public partial class ModSettingsWindow : Window
{
    public ModSettingsWindow(string modName, string version, FrameworkElement content)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        Title = $"Настройки — {modName}";
        Heading.Text = modName;
        Subtitle.Text = $"Версия {version}";

        if (content is ScrollViewer scroll)
        {
            // Полноценная страница (ModUi.PageScroll): убираем вложенный ScrollViewer,
            // внешнюю карточку и лишний фон Chrome, чтобы не было двойных полей и заголовка.
            Width = 780;
            Height = 640;
            HeaderPanel.Visibility = Visibility.Collapsed;
            OuterCard.Visibility = Visibility.Collapsed;
            scroll.Background = Brushes.Transparent;
            // Запас под тени светлой темы (Lift) и полосу прокрутки PageScroll справа (10 + 8 = 18).
            scroll.Padding = new Thickness(12, 8, 28, 12);
            FullPageHost.Content = scroll;
            FullPageHost.Visibility = Visibility.Visible;
        }
        else
        {
            Body.Content = content;
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

using System.Windows;

namespace NetZapret.Gui.Views;

/// <summary>Окно настроек отдельного мода в цветах текущей темы NetZapret.</summary>
public partial class ModSettingsWindow : Window
{
    public ModSettingsWindow(string modName, string version, FrameworkElement content)
    {
        InitializeComponent();

        Title = $"Настройки — {modName}";
        Heading.Text = modName;
        Subtitle.Text = $"Версия {version}";
        Body.Content = content;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

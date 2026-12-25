using System.Windows;
using System.Windows.Automation.Peers;
using NetZapret.Core.Mods;

namespace NetZapret.Gui.Views;

/// <summary>
/// Предупреждение перед включением неодобренного мода или мода с изменившимся файлом.
/// </summary>
public partial class ModTrustWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    public bool Confirmed { get; private set; }

    public ModTrustWindow(InstalledMod mod, bool hashChanged)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        if (hashChanged)
        {
            Title = "Файлы мода изменились";
            Heading.Text = "Файлы мода изменились на диске";
            WarningText.Text = "Контрольная сумма файлов мода больше не совпадает с той, которую вы подтверждали раньше. "
                + "Если вы сами обновили мод — подтвердите включение; если нет, оставьте мод выключенным.";
        }
        else if (!mod.HasCode)
        {
            WarningText.Text = "Этот мод не содержит .dll, но включает скрипты Lua, пресеты winws2 или правила маршрутизации. "
                + "Он выполняется с правами NetZapret и может влиять на трафик и команды движка. Включайте его, только если доверяете автору.";
        }

        ModTitle.Text = mod.Manifest is { } m ? $"{m.Name} ({m.Version})" : mod.DisplayName;
        ModAuthor.Text = mod.Manifest?.Author ?? "—";
        ModFile.Text = mod.EntryPath ?? mod.Directory;
        var shaSource = mod.IntegritySha256 ?? mod.EntrySha256;
        ModHash.Text = shaSource is { Length: 64 } sha
            ? sha[..32] + "\n" + sha[32..]
            : shaSource ?? "—";
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        Close();
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        Confirmed = true;
        Close();
    }
}

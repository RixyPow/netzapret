using System.Windows;
using NetZapret.Core.Mods;

namespace NetZapret.Gui.Views;

/// <summary>
/// Предупреждение перед включением неодобренного мода или мода с изменившимся файлом.
/// </summary>
public partial class ModTrustWindow : Window
{
    public bool Confirmed { get; private set; }

    public ModTrustWindow(InstalledMod mod, bool hashChanged)
    {
        InitializeComponent();

        if (hashChanged)
        {
            Title = "Файлы мода изменились";
            Heading.Text = "Файлы мода изменились на диске";
            Subtitle.Text = "Прежнее согласие снято, пока вы не подтвердите новое содержимое.";
            WarningText.Text = "Контрольная сумма файлов мода больше не совпадает с той, которую вы подтверждали раньше. "
                + "Если вы сами обновили мод — подтвердите включение; если нет, оставьте мод выключенным.";
        }
        else if (!mod.HasCode)
        {
            Subtitle.Text = "Неодобренный мод меняет работу сети или скрипты движка (Lua, пресеты, маршруты).";
            WarningText.Text = "Этот мод не содержит .dll, но включает скрипты Lua, пресеты winws2 или правила маршрутизации. "
                + "Он выполняется с правами NetZapret и может влиять на трафик и команды движка. Включайте его, только если доверяете автору.";
        }
        else
        {
            Subtitle.Text = "Неодобренные моды устанавливаются и включаются пользователем на свой риск.";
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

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
            Title = "Файл мода изменился";
            Heading.Text = "Файл сборки изменился на диске";
            Subtitle.Text = "Прежнее согласие снято, пока вы не подтвердите новый файл.";
            WarningText.Text = "Контрольная сумма сборки мода больше не совпадает с той, которую вы подтверждали раньше. "
                + "Если вы сами обновили файл — подтвердите включение; если нет, оставьте мод выключенным.";
        }
        else
        {
            Subtitle.Text = "Неодобренные моды устанавливаются и включаются пользователем на свой риск.";
        }

        ModTitle.Text = mod.Manifest is { } m ? $"{m.Name} ({m.Version})" : mod.DisplayName;
        ModAuthor.Text = mod.Manifest?.Author ?? "—";
        ModFile.Text = mod.EntryPath ?? mod.Directory;
        ModHash.Text = mod.EntrySha256 is { Length: 64 } sha
            ? sha[..32] + "\n" + sha[32..]
            : mod.EntrySha256 ?? "—";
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

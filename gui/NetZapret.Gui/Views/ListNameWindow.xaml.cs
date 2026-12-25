using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using NetZapret.Core.Rules;

namespace NetZapret.Gui.Views;

/// <summary>
/// Спрашивает, заводить ли своему домену файл списка, и под каким названием.
/// </summary>
/// <remarks>
/// Отказ — это «Отмена» и крестик: ничего не создаётся, правило остаётся
/// одной строкой, как было.
/// </remarks>
public partial class ListNameWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    /// <summary>Выбранное название, уже приведённое к имени файла; <c>null</c> — отказались.</summary>
    public string? Chosen { get; private set; }

    /// <param name="domain">Свой домен, для которого заводится список.</param>
    /// <param name="clashes">
    /// Списки, где этот домен уже есть. С ними правило будет спорить, и сказать
    /// об этом надо до создания, а не после: ради этого окно и заведено.
    /// </param>
    /// <param name="address">
    /// Это свой адрес или подсеть, а не домен (владелец 13.10: «почему у своих
    /// адресов списка не может быть»): свой список держит и адреса.
    /// </param>
    public ListNameWindow(string domain, IReadOnlyList<string> clashes, bool address = false)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        Head.Text = $"Списка у «{domain}» нет";

        // Косая черта в имени файла не годится: «45.82.160.0/24» → «45.82.160.0-24».
        NameBox.Text = domain.Replace('/', '-');

        if (address)
        {
            NoteTip.Content = "Можно завести файл: в нём будет этот адрес, и к нему можно дописать адреса, "
                + "подсети и имена той же игры или программы. Маршрут не меняется.";
        }

        if (clashes.Count > 0)
        {
            ClashCard.Visibility = Visibility.Visible;
            ClashText.Text = $"«{domain}» уже есть в {(clashes.Count == 1 ? "списке" : "списках")}: "
                + string.Join(", ", clashes.Take(4))
                + (clashes.Count > 4 ? $" и ещё {clashes.Count - 4}" : string.Empty)
                + ". Ваш список проверяется раньше и победит, но в «Маршрутах» это будет видно как противоречие.";
        }

        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        Problem.Visibility = Visibility.Collapsed;
    }

    private void OnCreate(object sender, RoutedEventArgs e)
    {
        var name = OwnLists.Normalize(NameBox.Text);

        if (name is null)
        {
            Say("Название — буквы, цифры, точка, дефис или подчёркивание, до 64 знаков.");
            return;
        }

        if (OwnLists.Exists(name))
        {
            Say($"Список «{name}» уже есть. Выберите другое название.");
            return;
        }

        Chosen = name;
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Say(string text)
    {
        Problem.Text = text;
        Problem.Visibility = Visibility.Visible;
    }
}

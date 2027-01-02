using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>Строка окна выбора подделки.</summary>
/// <param name="Blob">Что пишется в настройки; <c>null</c> — как в пресете.</param>
public sealed record FakePickItem(string? Blob, string Title, string Note, string Mark);

/// <summary>
/// Выбор подделки для одного места секции пресета (<see cref="FakeChoice"/>).
/// </summary>
/// <remarks>
/// Окном, а не выпадающим списком в карточке: на прозрачном фоне темы список
/// сливался со строками под ним (владелец 03.11). Отказ — «Отмена» и крестик.
/// </remarks>
public partial class FakePickerWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    private readonly IReadOnlyList<FakePickItem> _all;

    /// <summary>Выбранный образец; <c>null</c> — как в пресете. Смотреть при <c>DialogResult == true</c>.</summary>
    public string? Picked { get; private set; }

    /// <param name="chosen">Выбранный сейчас вместо пресетовского; <c>null</c> — стоит пресетовский.</param>
    /// <param name="inactiveReason">Пояснение, почему секция сейчас не запускается (если выключена); <c>null</c> — секция активна.</param>
    public FakePickerWindow(FakeSlot slot, IReadOnlyList<FakeBlob> offer, string? chosen, string? zapretRoot, string? inactiveReason = null)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        Head.Text = $"Подделка для «{slot.Section}»";
        Step.Text = slot.StepLabel;

        if (!string.IsNullOrWhiteSpace(inactiveReason))
        {
            InactiveWarn.Text = $"Внимание: {inactiveReason}. Выбор сохранится, но начнёт действовать только после включения этой секции.";
            InactiveWarn.Visibility = Visibility.Visible;
        }

        var items = new List<FakePickItem>
        {
            new(null, $"Как в пресете — {slot.Blob}", string.Empty, chosen is null ? "сейчас" : string.Empty),
        };

        foreach (var blob in offer)
            items.Add(new FakePickItem(blob.Id, blob.Title, Describe(blob, zapretRoot), blob.Id == chosen ? "сейчас" : string.Empty));

        _all = items;

        if (slot.Udp)
        {
            HeadInfo.Content = "Файл пресета не меняется. Выбор действует со следующего запуска движков.\n\n"
                + "Для голоса Discord обычно пробуют ACTIVE_DISCORD_UDP и quic_initial_vk_com (stun2 может ломать браузерный WebRTC STUN).";
        }

        Status.Text = slot.Udp
            ? $"Образцов для UDP: {offer.Count}"
            : $"Образцов для TCP: {offer.Count}";

        ShowList();

        Loaded += (_, _) => Search.Focus();
    }

    private static string Describe(FakeBlob blob, string? zapretRoot)
    {
        var kind = FakeChoice.KindWord(blob.Kind) + (blob.Note is { } note ? $" ({note})" : string.Empty);

        if (blob.BuiltIn)
            return kind + " · встроен в winws2";

        try
        {
            var size = zapretRoot is null ? 0 : new FileInfo(Path.Combine(zapretRoot, "bin", blob.Id)).Length;
            return size > 0 ? $"{kind} · {size} Б · {blob.Id}" : $"{kind} · {blob.Id}";
        }
        catch (IOException)
        {
            return $"{kind} · {blob.Id}";
        }
    }

    private void OnSearch(object sender, TextChangedEventArgs e) => ShowList();

    private void ShowList()
    {
        var text = Search.Text.Trim();

        List.ItemsSource = text.Length == 0
            ? _all
            : _all.Where(i => i.Blob is null
                || i.Title.Contains(text, StringComparison.OrdinalIgnoreCase)
                || i.Blob.Contains(text, StringComparison.OrdinalIgnoreCase)
                || i.Note.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void OnPick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FakePickItem item })
        {
            Picked = item.Blob;
            DialogResult = true;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}

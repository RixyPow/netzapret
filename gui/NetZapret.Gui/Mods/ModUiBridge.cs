using System.Windows;
using System.Windows.Controls;
using NetZapret.ModApi;

namespace NetZapret.Gui.Mods;

/// <summary>
/// Подключает к <see cref="ModUi"/> родные элементы окна NetZapret (<see cref="Card"/> со стеклом и тенью,
/// подсказки <see cref="Hint"/> и значки <see cref="ButtonGlyph.LeadProperty"/>), сохраняя бинарную
/// совместимость <c>NetZapret.ModApi</c> v1 для уже собранных модов.
/// </summary>
internal static class ModUiBridge
{
    private static int _installed;

    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) != 0)
            return;

        ModUi.ConfigureHost(
            createCard: CreateNativeCard,
            configureTextBox: ConfigureTextBox,
            configurePasswordBox: ConfigurePasswordBox,
            setLeadGlyph: ButtonGlyph.SetLead,
            confirm: (owner, title, message, confirmText, cancelText, destructive) =>
                Views.ConfirmDialog.Ask(
                    owner,
                    title,
                    message,
                    confirmText,
                    cancelText,
                    destructive ? Views.ConfirmTone.Danger : Views.ConfirmTone.Warn,
                    destructive));
    }

    private static Border CreateNativeCard()
    {
        var card = new Card();
        card.SetResourceReference(FrameworkElement.StyleProperty, "Card");
        return card;
    }

    private static void ConfigureTextBox(TextBox box, string? placeholder, bool search, bool clearable)
    {
        if (!string.IsNullOrEmpty(placeholder))
            Hint.SetText(box, placeholder);
        if (search)
            Hint.SetSearch(box, true);
        if (clearable)
            Hint.SetClearable(box, true);
    }

    private static void ConfigurePasswordBox(PasswordBox box, string? placeholder)
    {
        if (!string.IsNullOrEmpty(placeholder))
            Hint.SetText(box, placeholder);
    }
}

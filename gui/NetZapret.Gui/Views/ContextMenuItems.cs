using System.Windows;
using System.Windows.Controls;

namespace NetZapret.Gui.Views;

/// <summary>Единый фабричный метод пунктов контекстного меню со значком из <c>IconFont</c>.</summary>
internal static class ContextMenuItems
{
    public static MenuItem Entry(string glyph, string text, Action act, bool enabled = true)
    {
        var icon = new TextBlock { Text = glyph, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");

        var item = new MenuItem { Header = text, Icon = icon, IsEnabled = enabled };
        item.Click += (_, _) => act();
        return item;
    }
}

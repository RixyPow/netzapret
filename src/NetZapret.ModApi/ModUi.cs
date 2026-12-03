using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace NetZapret.ModApi;

/// <summary>Стиль кнопки в оформлении NetZapret.</summary>
public enum ModButtonKind
{
    /// <summary>Обычная кнопка с рамкой (<c>Ghost</c>).</summary>
    Ghost,

    /// <summary>Главная кнопка действия в акцентном цвете темы (<c>Primary</c>).</summary>
    Primary,

    /// <summary>Кнопка опасного действия с красной рамкой (<c>Destructive</c>).</summary>
    Destructive,
}

/// <summary>Оттенок плашки-бейджа в оформлении NetZapret.</summary>
public enum ModBadgeTone
{
    /// <summary>Нейтральный (приглушённый) оттенок.</summary>
    Neutral,

    /// <summary>Акцентный цвет текущей темы.</summary>
    Accent,

    /// <summary>Предупреждающий (янтарный) оттенок.</summary>
    Warn,

    /// <summary>Тревожный (красный) оттенок.</summary>
    Danger,
}

/// <summary>
/// Фабрика готовых элементов интерфейса в родном стиле и цветах активной темы NetZapret.
/// </summary>
/// <remarks>
/// Все элементы привязываются к ресурсам темы через <c>SetResourceReference</c>,
/// поэтому автоматически перекрашиваются при смене темы и соблюдают требования
/// к толщине рамок и отступам окна.
/// </remarks>
public static class ModUi
{
    /// <summary>Крупный заголовок раздела (<c>Title</c>).</summary>
    public static TextBlock Title(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(FrameworkElement.StyleProperty, "Title");
        return block;
    }

    /// <summary>Приглушённая подпись (<c>Caption</c>).</summary>
    public static TextBlock Caption(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(FrameworkElement.StyleProperty, "Caption");
        return block;
    }

    /// <summary>Моноширинный текст для адресов, версий и логов (<c>Mono</c>).</summary>
    public static TextBlock Mono(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(FrameworkElement.StyleProperty, "Mono");
        return block;
    }

    /// <summary>Элемент иконки: знак шрифта, векторный путь или картинка.</summary>
    public static FrameworkElement Icon(ModIcon icon, double size = 16, string? brushKey = null)
    {
        ArgumentNullException.ThrowIfNull(icon);

        switch (icon.Kind)
        {
            case ModIconKind.Image when icon.Image is not null:
                var img = new Image
                {
                    Source = icon.Image,
                    Width = size,
                    Height = size,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                return img;

            case ModIconKind.Geometry when icon.Geometry is not null:
                var path = new System.Windows.Shapes.Path
                {
                    Data = icon.Geometry,
                    Width = size,
                    Height = size,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                path.SetResourceReference(Shape.FillProperty, brushKey ?? "Text");
                return path;

            default:
                var glyph = new TextBlock
                {
                    Text = icon.Glyph ?? "\uEA86",
                    FontSize = size,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                glyph.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
                if (brushKey is not null)
                    glyph.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
                return glyph;
        }
    }

    /// <summary>Карточка в стиле NetZapret (скругление 14, рамка 2, фон <c>Surface</c>).</summary>
    public static Border Card(UIElement content, string? borderBrushKey = null, Thickness? padding = null)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(2),
            Padding = padding ?? new Thickness(18, 16, 18, 16),
            Child = content,
        };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, borderBrushKey ?? "CardEdge");
        return card;
    }

    /// <summary>Прокручиваемая страница раздела с родными полями и фоном темы.</summary>
    public static ScrollViewer PageScroll(UIElement content)
    {
        var scroll = new ScrollViewer
        {
            Padding = new Thickness(32, 28, 32, 28),
            Content = content,
        };
        scroll.SetResourceReference(FrameworkElement.StyleProperty, "PageScroll");
        scroll.SetResourceReference(Control.BackgroundProperty, "Chrome");
        return scroll;
    }

    /// <summary>Кнопка в стиле NetZapret с необязательной иконкой слева.</summary>
    public static Button Button(
        string text,
        Action onClick,
        ModButtonKind kind = ModButtonKind.Ghost,
        ModIcon? icon = null,
        string? tooltip = null)
    {
        var styleKey = kind switch
        {
            ModButtonKind.Primary => "Primary",
            ModButtonKind.Destructive => "Destructive",
            _ => "Ghost",
        };

        var fgKey = kind switch
        {
            ModButtonKind.Primary => "OnAccent",
            ModButtonKind.Destructive => "Danger",
            _ => "Text",
        };

        object content;

        if (icon is not null)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var mark = Icon(icon, size: 14, brushKey: fgKey);
            mark.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(mark);

            var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
            label.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
            row.Children.Add(label);
            content = row;
        }
        else
        {
            content = text;
        }

        var button = new Button
        {
            Content = content,
            Padding = new Thickness(16, 8, 16, 8),
            ToolTip = tooltip,
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>Главная акцентная кнопка.</summary>
    public static Button PrimaryButton(string text, Action onClick, ModIcon? icon = null, string? tooltip = null) =>
        Button(text, onClick, ModButtonKind.Primary, icon, tooltip);

    /// <summary>Обычная вторичная кнопка.</summary>
    public static Button GhostButton(string text, Action onClick, ModIcon? icon = null, string? tooltip = null) =>
        Button(text, onClick, ModButtonKind.Ghost, icon, tooltip);

    /// <summary>Кнопка опасного действия.</summary>
    public static Button DangerButton(string text, Action onClick, ModIcon? icon = null, string? tooltip = null) =>
        Button(text, onClick, ModButtonKind.Destructive, icon, tooltip);

    /// <summary>Компактная кнопка-значок (<c>IconGhost</c>).</summary>
    public static Button IconButton(ModIcon icon, Action onClick, string? tooltip = null)
    {
        var button = new Button
        {
            Content = Icon(icon, size: 15, brushKey: "Text"),
            Padding = new Thickness(8, 8, 8, 8),
            MinWidth = 0,
            ToolTip = tooltip,
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "IconGhost");
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>Родной переключатель NetZapret (<c>Switch</c>).</summary>
    public static ToggleButton Switch(bool isChecked, Action<bool> onChanged, string? tooltip = null)
    {
        var toggle = new ToggleButton
        {
            IsChecked = isChecked,
            ToolTip = tooltip,
        };
        toggle.SetResourceReference(FrameworkElement.StyleProperty, "Switch");
        toggle.Click += (_, _) => onChanged(toggle.IsChecked == true);
        return toggle;
    }

    /// <summary>Цветная плашка-бейдж с рамкой 1,5.</summary>
    public static Border Badge(string text, ModBadgeTone tone = ModBadgeTone.Neutral)
    {
        var brushKey = tone switch
        {
            ModBadgeTone.Accent => "Accent",
            ModBadgeTone.Warn => "Warn",
            ModBadgeTone.Danger => "Danger",
            _ => "Muted",
        };

        var label = new TextBlock { Text = text, FontSize = 11 };
        label.SetResourceReference(TextBlock.ForegroundProperty, brushKey);

        var badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Raised");
        badge.SetResourceReference(Border.BorderBrushProperty, brushKey);
        return badge;
    }

    /// <summary>Поле ввода текста в стиле темы.</summary>
    public static TextBox TextBox(string? initialText = null, string? tooltip = null, Action<string>? onChanged = null)
    {
        var box = new TextBox
        {
            Text = initialText ?? string.Empty,
            ToolTip = tooltip,
        };
        if (onChanged is not null)
            box.TextChanged += (_, _) => onChanged(box.Text);
        return box;
    }

    /// <summary>Поле ввода секрета (ссылки, ключа, пароля) с маскировкой.</summary>
    public static PasswordBox PasswordBox(string? initialValue = null, string? tooltip = null, Action<string>? onChanged = null)
    {
        var box = new PasswordBox
        {
            Password = initialValue ?? string.Empty,
            ToolTip = tooltip,
        };
        if (onChanged is not null)
            box.PasswordChanged += (_, _) => onChanged(box.Password);
        return box;
    }

    /// <summary>Выпадающий список в стиле темы.</summary>
    public static ComboBox ComboBox(
        IEnumerable<string> items,
        int selectedIndex,
        Action<int> onChanged,
        string? tooltip = null)
    {
        var box = new ComboBox { ToolTip = tooltip };

        foreach (var item in items)
            box.Items.Add(item);

        if (box.Items.Count > 0)
            box.SelectedIndex = Math.Clamp(selectedIndex, 0, box.Items.Count - 1);

        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex >= 0)
                onChanged(box.SelectedIndex);
        };
        return box;
    }

    /// <summary>Строка настройки внутри карточки: заголовок и подпись слева, элемент управления справа.</summary>
    public static Grid Row(string title, UIElement rightControl, string? subtitle = null)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        left.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var note = Caption(subtitle);
            note.Margin = new Thickness(0, 4, 0, 0);
            left.Children.Add(note);
        }

        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        if (rightControl is FrameworkElement fe)
            fe.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(rightControl, 1);
        grid.Children.Add(rightControl);

        return grid;
    }
}

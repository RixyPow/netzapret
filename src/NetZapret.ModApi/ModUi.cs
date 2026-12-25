using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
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
    private static Func<Border>? _createCard;
    private static Action<TextBox, string?, bool, bool>? _configureTextBox;
    private static Action<PasswordBox, string?>? _configurePasswordBox;
    private static Action<Button, string>? _setLeadGlyph;
    private static Func<DependencyObject?, string, string, string, string, bool, bool>? _confirm;

    /// <summary>
    /// Регистрирует фабрики хоста NetZapret (настоящая карточка <c>Card</c> со стеклом и тенью,
    /// встроенные подсказки <c>Hint</c>, значки <c>ButtonGlyph.Lead</c> и тематический <c>ConfirmDialog</c>).
    /// Вызывается самим приложением при запуске; сторонним модам вызывать не нужно.
    /// </summary>
    public static void ConfigureHost(
        Func<Border>? createCard = null,
        Action<TextBox, string?, bool, bool>? configureTextBox = null,
        Action<PasswordBox, string?>? configurePasswordBox = null,
        Action<Button, string>? setLeadGlyph = null,
        Func<DependencyObject?, string, string, string, string, bool, bool>? confirm = null)
    {
        _createCard = createCard;
        _configureTextBox = configureTextBox;
        _configurePasswordBox = configurePasswordBox;
        _setLeadGlyph = setLeadGlyph;
        if (confirm is not null)
            _confirm = confirm;
    }

    /// <summary>Показывает тематическое окно подтверждения в стиле NetZapret (с откатом на MessageBox без хоста).</summary>
    public static bool Confirm(
        string title,
        string message,
        string confirmText = "Продолжить",
        string cancelText = "Отмена",
        bool destructive = false,
        DependencyObject? owner = null)
    {
        if (_confirm is not null)
            return _confirm(owner, title, message, confirmText, cancelText, destructive);

        var ownerWindow = owner as Window ?? (owner is not null ? Window.GetWindow(owner) : null);
        var image = destructive ? MessageBoxImage.Warning : MessageBoxImage.Question;
        var res = ownerWindow is not null
            ? MessageBox.Show(ownerWindow, message, title, MessageBoxButton.YesNo, image, MessageBoxResult.No)
            : MessageBox.Show(message, title, MessageBoxButton.YesNo, image, MessageBoxResult.No);
        return res == MessageBoxResult.Yes;
    }

    /// <summary>Крупный заголовок раздела (<c>Title</c>).</summary>
    public static TextBlock Title(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(FrameworkElement.StyleProperty, "Title");
        return block;
    }

    /// <summary>Заголовок группы/секции над карточкой (<c>SectionHeading</c>).</summary>
    public static TextBlock SectionHeading(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(FrameworkElement.StyleProperty, "SectionHeading");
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

    /// <summary>Значок всплывающей подсказки «i» (<c>Info</c>) — вместо длинных пояснений под заголовками.</summary>
    public static ContentControl Info(string tooltip)
    {
        var info = new ContentControl
        {
            Content = tooltip,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        info.SetResourceReference(FrameworkElement.StyleProperty, "Info");
        return info;
    }

    /// <summary>Тонкий разделитель строк внутри карточки (<c>RowLine</c>).</summary>
    public static Border RowLine(double horizontalMargin = 0)
    {
        var line = new Border
        {
            Height = 1,
            Margin = new Thickness(horizontalMargin, 12, horizontalMargin, 12),
        };
        line.SetResourceReference(Border.BackgroundProperty, "Border");
        return line;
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

    /// <summary>
    /// Карточка в стиле NetZapret (скругление 14, рамка 2, фон <c>Surface</c>,
    /// с тенью в светлых темах и матовым стеклом в темах с обоями).
    /// </summary>
    public static Border Card(UIElement content, string? borderBrushKey = null, Thickness? padding = null)
    {
        bool native = _createCard is not null;
        var card = _createCard?.Invoke() ?? new Border();
        card.Child = content;

        if (!native)
        {
            card.CornerRadius = new CornerRadius(14);
            card.BorderThickness = new Thickness(2);
            card.Padding = padding ?? new Thickness(18, 16, 18, 16);
            card.SetResourceReference(Border.BackgroundProperty, "Surface");
            card.SetResourceReference(Border.BorderBrushProperty, borderBrushKey ?? "CardEdge");
        }
        else
        {
            // Родной стиль Card уже задаёт Background=Surface (для Glass.cs), CardEdge, CornerRadius и Padding.
            if (padding is { } customPadding)
                card.Padding = customPadding;
            if (borderBrushKey is not null)
                card.SetResourceReference(Border.BorderBrushProperty, borderBrushKey);
        }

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

        var button = new Button
        {
            Padding = new Thickness(16, 8, 16, 8),
            ToolTip = tooltip,
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, styleKey);

        if (icon is { Kind: ModIconKind.Glyph, Glyph: { Length: > 0 } glyph } && _setLeadGlyph is not null)
        {
            button.Content = text;
            _setLeadGlyph(button, glyph);
        }
        else if (icon is not null)
        {
            var fgKey = kind switch
            {
                ModButtonKind.Primary => "OnAccent",
                ModButtonKind.Destructive => "Danger",
                _ => "Text",
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var mark = Icon(icon, size: 14, brushKey: fgKey);
            mark.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(mark);

            var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
            label.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
            row.Children.Add(label);
            button.Content = row;
        }
        else
        {
            button.Content = text;
        }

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

    /// <summary>Переключатель со словом состояния («вкл.» / «выкл.») слева — в стандарте NetZapret.</summary>
    public static StackPanel SwitchWithLabel(
        bool isChecked,
        Action<bool> onChanged,
        out ToggleButton toggle,
        out TextBlock stateWord,
        string? tooltip = null)
    {
        var word = Caption(isChecked ? "вкл." : "выкл.");
        word.Margin = new Thickness(0, 0, 10, 0);
        word.VerticalAlignment = VerticalAlignment.Center;
        stateWord = word;

        var sw = Switch(isChecked, on =>
        {
            word.Text = on ? "вкл." : "выкл.";
            onChanged(on);
        }, tooltip);
        // Синхронизируем подпись и при программном изменении IsChecked (без клика).
        sw.Checked += (_, _) => word.Text = "вкл.";
        sw.Unchecked += (_, _) => word.Text = "выкл.";
        toggle = sw;

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(word);
        panel.Children.Add(sw);
        return panel;
    }

    /// <summary>Цветная плашка-бейдж с рамкой 1,5.</summary>
    public static Border Badge(string text, ModBadgeTone tone = ModBadgeTone.Neutral)
    {
        var (textKey, borderKey) = BadgeBrushes(tone);

        var label = new TextBlock { Text = text, FontSize = 11 };
        label.SetResourceReference(TextBlock.ForegroundProperty, textKey);

        var badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Raised");
        badge.SetResourceReference(Border.BorderBrushProperty, borderKey);
        return badge;
    }

    /// <summary>Обновляет текст и оттенок существующего бейджа без пересоздания элемента.</summary>
    public static void SetBadge(Border badge, string text, ModBadgeTone tone = ModBadgeTone.Neutral)
    {
        var (textKey, borderKey) = BadgeBrushes(tone);
        badge.SetResourceReference(Border.BorderBrushProperty, borderKey);
        if (badge.Child is TextBlock label)
        {
            label.Text = text;
            label.SetResourceReference(TextBlock.ForegroundProperty, textKey);
        }
    }

    private static (string TextKey, string BorderKey) BadgeBrushes(ModBadgeTone tone) => tone switch
    {
        ModBadgeTone.Accent => ("Accent", "Accent"),
        ModBadgeTone.Warn => ("Warn", "Warn"),
        ModBadgeTone.Danger => ("Danger", "Danger"),
        _ => ("Muted", "Border"),
    };

    /// <summary>Поле ввода текста в стиле темы.</summary>
    public static TextBox TextBox(string? initialText = null, string? tooltip = null, Action<string>? onChanged = null)
    {
        var box = new TextBox
        {
            Text = initialText ?? string.Empty,
            ToolTip = tooltip,
        };
        // Короткую подсказку показываем и встроенным placeholder (Hint.Text),
        // чтобы уже собранные моды не оставались с пустыми «немыми» полями.
        if (!string.IsNullOrWhiteSpace(tooltip) && tooltip.Length <= 80)
            _configureTextBox?.Invoke(box, tooltip, false, false);

        if (onChanged is not null)
            box.TextChanged += (_, _) => onChanged(box.Text);
        return box;
    }

    /// <summary>Поле ввода с встроенным placeholder, опциональной лупой поиска и кнопкой очистки.</summary>
    public static TextBox TextBoxWithHint(
        string? initialText,
        string placeholder,
        bool search = false,
        bool clearable = true,
        string? tooltip = null,
        Action<string>? onChanged = null)
    {
        var box = new TextBox
        {
            Text = initialText ?? string.Empty,
            ToolTip = tooltip,
        };
        _configureTextBox?.Invoke(box, placeholder, search, clearable);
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
        if (!string.IsNullOrWhiteSpace(tooltip) && tooltip.Length <= 80)
            _configurePasswordBox?.Invoke(box, tooltip);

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

        bool ready = false;
        if (box.Items.Count > 0)
            box.SelectedIndex = Math.Clamp(selectedIndex, 0, box.Items.Count - 1);
        ready = true;

        box.SelectionChanged += (_, _) =>
        {
            if (ready && box.SelectedIndex >= 0)
                onChanged(box.SelectedIndex);
        };
        return box;
    }

    /// <summary>Тематическая полоса прогресса.</summary>
    public static ProgressBar ProgressBar(bool isIndeterminate = true) => new()
    {
        IsIndeterminate = isIndeterminate,
        Height = 4,
    };

    /// <summary>Сворачиваемая секция (<c>GroupExpander</c>) для редких настроек и подробностей.</summary>
    public static Expander Expander(string header, UIElement content, bool isExpanded = false, string? info = null)
    {
        object headerObj;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var tb = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            tb.Inlines.Add(new Run(header));
            tb.Inlines.Add(new InlineUIContainer(Info(info)) { BaselineAlignment = BaselineAlignment.Center });
            headerObj = tb;
        }
        else
        {
            headerObj = new TextBlock { Text = header, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        }

        var exp = new Expander
        {
            Header = headerObj,
            Content = content,
            IsExpanded = isExpanded,
        };
        exp.SetResourceReference(FrameworkElement.StyleProperty, "GroupExpander");
        return exp;
    }

    /// <summary>Сегментный переключатель в капсуле (<c>Segment</c>).</summary>
    public static (Border Container, IReadOnlyList<RadioButton> Buttons) SegmentGroup(
        IReadOnlyList<string> labels,
        int selectedIndex,
        Action<int> onChanged,
        string? groupName = null)
    {
        var group = groupName ?? ("ModSeg_" + Guid.NewGuid().ToString("N"));
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var buttons = new List<RadioButton>(labels.Count);

        for (int i = 0; i < labels.Count; i++)
        {
            int idx = i;
            var rb = new RadioButton
            {
                Content = labels[i],
                GroupName = group,
                IsChecked = i == selectedIndex,
                Padding = new Thickness(14, 0, 14, 0),
                Margin = i == 0 ? new Thickness(0) : new Thickness(4, 0, 0, 0),
            };
            rb.SetResourceReference(FrameworkElement.StyleProperty, "Segment");
            rb.Checked += (_, _) => onChanged(idx);
            buttons.Add(rb);
            panel.Children.Add(rb);
        }

        var box = new Border
        {
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(4),
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = panel,
        };
        box.SetResourceReference(Border.BackgroundProperty, "Surface");
        box.SetResourceReference(Border.BorderBrushProperty, "Border");
        return (box, buttons);
    }

    /// <summary>Строка настройки внутри карточки: заголовок и подпись слева, элемент управления справа.</summary>
    public static Grid Row(string title, UIElement rightControl, string? subtitle = null) =>
        Row(title, rightControl, subtitle, info: null);

    /// <summary>
    /// Строка настройки с необязательной подсказкой «i» у заголовка и необязательной подписью состояния.
    /// Пояснения следует передавать в <paramref name="info"/>, оставляя <paramref name="subtitle"/> пустым в покое.
    /// </summary>
    public static Grid Row(string title, UIElement rightControl, string? subtitle, string? info)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };

        if (!string.IsNullOrWhiteSpace(info))
        {
            var heading = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            heading.Inlines.Add(new Run(title));
            heading.Inlines.Add(new InlineUIContainer(Info(info)) { BaselineAlignment = BaselineAlignment.Center });
            left.Children.Add(heading);
        }
        else
        {
            left.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        }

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

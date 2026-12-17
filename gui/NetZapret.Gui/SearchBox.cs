using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace NetZapret.Gui;

/// <summary>
/// Единое поле поиска в стиле NetZapret: иконка лупы слева, автоматически появляющаяся
/// кнопка-крестик очистки справа и сброс ввода по клавише <c>Esc</c> (без закрытия
/// диалогового окна, пока в поле есть текст).
/// </summary>
public class SearchBox : TextBox
{
    private ButtonBase? _clearButton;

    public SearchBox()
    {
        SetResourceReference(StyleProperty, typeof(SearchBox));
    }

    public override void OnApplyTemplate()
    {
        if (_clearButton is not null)
            _clearButton.Click -= OnClearClick;

        base.OnApplyTemplate();

        _clearButton = GetTemplateChild("PART_ClearButton") as ButtonBase;
        if (_clearButton is not null)
            _clearButton.Click += OnClearClick;
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        Clear();
        Focus();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(Text))
        {
            Clear();
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }
}

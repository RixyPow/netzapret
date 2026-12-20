using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace NetZapret.Gui;

/// <summary>Элемент выпадающего списка резолверов с поиском (<see cref="ResolverPicker"/>).</summary>
public sealed record ResolverPickerItem(string Tag, string Label, string SearchText);

/// <summary>
/// Кнопка-селектор резолвера с выпадающим <see cref="Popup"/> и строкой поиска (<see cref="Hint.SearchProperty"/>),
/// единообразная с выбором резолвера в <c>PathWindow</c>.
/// </summary>
public partial class ResolverPicker : UserControl
{
    private IReadOnlyList<ResolverPickerItem> _items = [];
    private string _selectedTag = string.Empty;

    public ResolverPicker()
    {
        InitializeComponent();
    }

    /// <summary>Выбранный тег резолвера (IP-адрес или пустая строка для пункта по умолчанию).</summary>
    public string SelectedTag => _selectedTag;

    /// <summary>Количество доступных пунктов в списке.</summary>
    public int ItemCount => _items.Count;

    /// <summary>Куда открывать выпадающий список (<c>Bottom</c> по умолчанию; при <c>Top</c> поиск крепится снизу у кнопки).</summary>
    public PlacementMode PopupPlacement
    {
        get => PickerPopup.Placement;
        set
        {
            PickerPopup.Placement = value;
            bool top = value == PlacementMode.Top;
            TopRow.Height = top ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            BottomRow.Height = top ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            Grid.SetRow(PickerScroll, top ? 0 : 1);
            Grid.SetRow(PickerSearchHost, top ? 1 : 0);
            PickerPopupShell.Margin = top ? new Thickness(0, 0, 0, 4) : new Thickness(0, 4, 0, 0);
            PickerSearchHost.BorderThickness = top ? new Thickness(0, 1, 0, 0) : new Thickness(0, 0, 0, 1);
            PickerSearchHost.Padding = top ? new Thickness(2, 6, 2, 6) : new Thickness(2, 4, 2, 6);
            PickerScroll.Margin = top ? new Thickness(4, 4, 4, 0) : new Thickness(4, 4, 4, 4);
        }
    }

    /// <summary>Максимальная высота выпадающего списка (по умолчанию 300).</summary>
    public double PopupMaxHeight
    {
        get => PickerPopup.MaxHeight;
        set
        {
            PickerPopup.MaxHeight = value;
            PickerPopupShell.MaxHeight = value;
        }
    }

    /// <summary>Поднимается, когда пользователь выбрал другой пункт из списка.</summary>
    public event EventHandler<string>? SelectionChanged;

    /// <summary>Закрывает выпадающий список и переводит кнопку в режим только отображения подписи.</summary>
    public void SetDisplayOnly(string label)
    {
        PickerPopup.IsOpen = false;
        PickerButton.IsChecked = false;
        PickerButton.IsEnabled = false;
        SelectedLabel.Text = label;
        PickerButton.ToolTip = label;
    }

    /// <summary>Включает выбор из списка и отображает текущий выбранный пункт.</summary>
    public void EnableSelection()
    {
        PickerButton.IsEnabled = true;
    }

    /// <summary>Заполняет список пунктов и выставляет активный без поднятия <see cref="SelectionChanged"/>.</summary>
    public void SetItems(IReadOnlyList<ResolverPickerItem> items, string? selectedTag)
    {
        _items = items;
        SelectTagSilently(selectedTag);
    }

    /// <summary>Выбирает пункт по тегу без поднятия <see cref="SelectionChanged"/>.</summary>
    public void SelectTagSilently(string? tag)
    {
        var target = tag ?? string.Empty;
        var found = _items.FirstOrDefault(i => string.Equals(i.Tag, target, StringComparison.OrdinalIgnoreCase))
            ?? _items.FirstOrDefault();

        _selectedTag = found?.Tag ?? string.Empty;
        SelectedLabel.Text = found?.Label ?? string.Empty;
        PickerButton.ToolTip = SelectedLabel.Text;
    }

    /// <summary>Фильтрует пункты в списке (доступно тестам).</summary>
    internal void Filter(string query)
    {
        PickerSearch.Text = query;
        PopulateList(query);
    }

    /// <summary>Выбирает пункт по тегу так же, как клик в списке.</summary>
    internal void Pick(string tag)
    {
        PickerPopup.IsOpen = false;
        if (string.Equals(_selectedTag, tag, StringComparison.OrdinalIgnoreCase))
            return;

        SelectTagSilently(tag);
        SelectionChanged?.Invoke(this, _selectedTag);
    }

    private void OnButtonClick(object sender, RoutedEventArgs e)
    {
        PickerPopup.IsOpen = PickerButton.IsChecked == true;
    }

    private void OnPopupOpened(object? sender, EventArgs e)
    {
        PopulateList(PickerSearch.Text);
        PickerScroll.ScrollToTop();
        _ = Dispatcher.BeginInvoke(() =>
        {
            PickerSearch.Focus();
            Keyboard.Focus(PickerSearch);
        }, DispatcherPriority.Input);
    }

    private void OnPopupClosed(object? sender, EventArgs e)
    {
        PickerButton.IsChecked = false;
        if (!string.IsNullOrEmpty(PickerSearch.Text))
            PickerSearch.Text = string.Empty;
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!PickerPopup.IsOpen)
            return;

        PopulateList(PickerSearch.Text);
        PickerScroll.ScrollToTop();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && string.IsNullOrEmpty(PickerSearch.Text))
        {
            PickerPopup.IsOpen = false;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter
            && PickerList.Items.Count > 0
            && PickerList.Items[0] is Button { Tag: string firstTag })
        {
            Pick(firstTag);
            e.Handled = true;
        }
    }

    private void PopulateList(string? query)
    {
        PickerList.Items.Clear();

        foreach (var item in _items)
        {
            if (!MatchesQuery(item, query))
                continue;

            bool selected = string.Equals(item.Tag, _selectedTag, StringComparison.OrdinalIgnoreCase);
            PickerList.Items.Add(CreateItemButton(item, selected));
        }

        PickerEmpty.Visibility = PickerList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool MatchesQuery(ResolverPickerItem item, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            if (!item.Label.Contains(token, StringComparison.OrdinalIgnoreCase)
                && !item.SearchText.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private Button CreateItemButton(ResolverPickerItem item, bool selected)
    {
        var text = new TextBlock
        {
            Text = item.Label,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, selected ? "Accent" : "Text");

        var btn = new Button
        {
            Content = text,
            Tag = item.Tag,
            Cursor = Cursors.Hand,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 1, 0, 1),
        };

        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.Name = "ItemShape";
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        borderFactory.SetValue(Border.PaddingProperty, new Thickness(10, 7, 10, 7));
        if (selected)
            borderFactory.SetResourceReference(Border.BackgroundProperty, "Raised");
        else
            borderFactory.SetValue(Border.BackgroundProperty, Brushes.Transparent);

        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        borderFactory.AppendChild(presenterFactory);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("Raised"), "ItemShape"));
        template.Triggers.Add(hoverTrigger);
        btn.Template = template;

        btn.Click += (_, _) => Pick(item.Tag);
        return btn;
    }
}

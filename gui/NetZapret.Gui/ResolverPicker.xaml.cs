using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
    private sealed record ArrowAnims(double Speed, DoubleAnimation Open, DoubleAnimation Close);
    private static ArrowAnims? _arrowAnims;

    private static ArrowAnims CurrentArrowAnims()
    {
        double speed = Motion.Speed;
        var cached = _arrowAnims;
        if (cached is not null && cached.Speed == speed)
            return cached;

        var dur = Motion.ScaleDuration(160);
        var built = new ArrowAnims(
            speed,
            FreezeAnim(new DoubleAnimation(0, 180, dur) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }),
            FreezeAnim(new DoubleAnimation(180, 0, dur) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop }));
        _arrowAnims = built;
        return built;
    }

    private static DoubleAnimation FreezeAnim(DoubleAnimation anim)
    {
        anim.Freeze();
        return anim;
    }

    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private IReadOnlyList<ResolverPickerItem> _items = [];
    private string _selectedTag = string.Empty;

    public ResolverPicker()
    {
        InitializeComponent();
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            if (!PickerPopup.IsOpen)
                return;

            PopulateList(PickerSearch.Text);
            PickerScroll.ScrollToTop();
        };
        Unloaded += (_, _) => _searchDebounce.Stop();
    }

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

    /// <summary>Максимальная высота выпадающего списка (в логических точках до масштабирования; по умолчанию 300).</summary>
    public double PopupMaxHeight
    {
        get => PickerPopupShell.MaxHeight;
        set => PickerPopupShell.MaxHeight = value;
    }

    /// <summary>Поднимается, когда пользователь выбрал другой пункт из списка.</summary>
    public event EventHandler<string>? SelectionChanged;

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
        _searchDebounce.Stop();
        PopulateList(PickerSearch.Text);
        PickerScroll.ScrollToTop();
        AnimateArrow(open: true);
        Motion.PopupOpen(
            PickerPopupShell,
            PickerSlide,
            fromY: PickerPopup.Placement == PlacementMode.Top ? 6 : -6,
            ms: Motion.PopupOpenMs);
        _ = Dispatcher.BeginInvoke(() =>
        {
            PickerSearch.Focus();
            Keyboard.Focus(PickerSearch);
        }, DispatcherPriority.Input);
    }

    private void OnPopupClosed(object? sender, EventArgs e)
    {
        _searchDebounce.Stop();
        Motion.Cancel(PickerPopupShell);
        PickerSlide.BeginAnimation(TranslateTransform.YProperty, null);
        PickerSlide.Y = 0;
        PickerButton.IsChecked = false;
        AnimateArrow(open: false);
        if (!string.IsNullOrEmpty(PickerSearch.Text))
            PickerSearch.Text = string.Empty;
    }

    private void AnimateArrow(bool open)
    {
        if (PickerButton.Template?.FindName("PickerArrowRotate", PickerButton) is not RotateTransform rotate)
            return;

        if (!IsLoaded || !Motion.Enabled)
        {
            rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            return;
        }

        var anims = CurrentArrowAnims();
        rotate.BeginAnimation(RotateTransform.AngleProperty, open ? anims.Open : anims.Close);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!PickerPopup.IsOpen)
            return;

        if (string.IsNullOrEmpty(PickerSearch.Text))
        {
            _searchDebounce.Stop();
            PopulateList(string.Empty);
            PickerScroll.ScrollToTop();
            return;
        }

        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && string.IsNullOrEmpty(PickerSearch.Text))
        {
            PickerPopup.IsOpen = false;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (_searchDebounce.IsEnabled)
            {
                _searchDebounce.Stop();
                PopulateList(PickerSearch.Text);
            }

            if (PickerList.Items.Count > 0 && PickerList.Items[0] is Button { Tag: string firstTag })
            {
                Pick(firstTag);
                e.Handled = true;
            }
        }
    }

    private void PopulateList(string? query)
    {
        PickerList.Items.Clear();

        var tokens = string.IsNullOrWhiteSpace(query)
            ? null
            : query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var item in _items)
        {
            if (tokens is not null && !MatchesTokens(item, tokens))
                continue;

            bool selected = string.Equals(item.Tag, _selectedTag, StringComparison.OrdinalIgnoreCase);
            PickerList.Items.Add(CreateItemButton(item, selected));
        }

        PickerEmpty.Visibility = PickerList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool MatchesTokens(ResolverPickerItem item, string[] tokens)
    {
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
            Style = (Style)Resources[selected ? "ResolverItemButtonSelected" : "ResolverItemButton"],
        };

        btn.Click += (_, _) => Pick(item.Tag);
        return btn;
    }
}

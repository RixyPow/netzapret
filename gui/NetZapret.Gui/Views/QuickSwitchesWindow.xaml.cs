using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using NetZapret.Core;
using NetZapret.Gui.Mods;
using NetZapret.ModApi;

namespace NetZapret.Gui.Views;

/// <summary>
/// Окно настройки карточки «Быстрые переключатели» продвинутого вида «Главной»:
/// выбор любых тумблеров со всей программы, порядок показа и видимость чипов модов.
/// </summary>
public partial class QuickSwitchesWindow : Window
{
    private readonly List<string> _selected;
    private readonly HashSet<string> _hiddenMods;
    private readonly IReadOnlyList<RegisteredHomeAction> _modActions;
    private readonly Dictionary<string, ToggleButton> _catalogToggles = new(StringComparer.OrdinalIgnoreCase);

    public bool Saved { get; private set; }

    public IReadOnlyList<string>? ResultQuickSwitches { get; private set; }

    public IReadOnlyList<string>? ResultHiddenModActions { get; private set; }

    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        WindowAutomation.PeerFor(this);

    public QuickSwitchesWindow(AppSettings settings)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        _selected = [.. HomeQuickSwitches.ResolveSelected(settings.HomeQuickSwitches)];
        _hiddenMods = new HashSet<string>(settings.HomeHiddenModActions ?? [], StringComparer.OrdinalIgnoreCase);
        _modActions = ModRuntime.Current.ActiveHomeActions;

        RebuildSelectedList();
        RebuildCatalog(string.Empty);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) =>
        RebuildCatalog(SearchBox.Text.Trim());

    private void RebuildSelectedList()
    {
        SelectedList.Children.Clear();
        EmptySelectedText.Visibility = _selected.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        int visibleMods = _modActions.Count(m => !_hiddenMods.Contains(HomeQuickSwitches.ModActionKey(m.ModId, m.Action.Id)));
        int totalShown = _selected.Count + visibleMods;
        SelectedCountText.Text = visibleMods > 0
            ? $"На «Главной»: {totalShown} (модов: {visibleMods})"
            : $"На «Главной»: {totalShown}";

        for (int i = 0; i < _selected.Count; i++)
        {
            var id = _selected[i];
            if (HomeQuickSwitches.Find(id) is not { } spec)
                continue;

            if (i > 0)
                SelectedList.Children.Add(MakeRowLine());

            var section = HomeQuickSwitches.SectionOf(spec.SectionId);
            var (glyph, shape) = HomeQuickSwitches.EffectiveIcon(spec);

            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconBox = MakeIconBadge(glyph, shape, "Accent");
            Grid.SetColumn(iconBox, 0);
            row.Children.Add(iconBox);

            var title = new TextBlock
            {
                Text = spec.Title,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(10, 0, 8, 0),
            };
            Grid.SetColumn(title, 1);
            row.Children.Add(title);

            var tabPill = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            tabPill.SetResourceReference(Border.BackgroundProperty, "Raised");
            var tabText = new TextBlock { Text = section.Title, FontSize = 11 };
            tabText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            tabPill.Child = tabText;
            Grid.SetColumn(tabPill, 2);
            row.Children.Add(tabPill);

            int index = i;
            var upBtn = MakeMiniIconButton("\uE70E", "Выше", enabled: index > 0);
            upBtn.Click += (_, _) => MoveSelected(index, -1);
            Grid.SetColumn(upBtn, 3);
            row.Children.Add(upBtn);

            var downBtn = MakeMiniIconButton("\uE70D", "Ниже", enabled: index < _selected.Count - 1);
            downBtn.Click += (_, _) => MoveSelected(index, +1);
            Grid.SetColumn(downBtn, 4);
            row.Children.Add(downBtn);

            var removeBtn = MakeMiniIconButton("\uE711", "Убрать с «Главной»", enabled: true);
            removeBtn.Margin = new Thickness(4, 0, 0, 0);
            removeBtn.Click += (_, _) => SetSelected(id, on: false);
            Grid.SetColumn(removeBtn, 5);
            row.Children.Add(removeBtn);

            SelectedList.Children.Add(row);
        }
    }

    private void MoveSelected(int index, int delta)
    {
        int next = index + delta;
        if (index < 0 || index >= _selected.Count || next < 0 || next >= _selected.Count)
            return;

        (_selected[index], _selected[next]) = (_selected[next], _selected[index]);
        RebuildSelectedList();
    }

    private void SetSelected(string id, bool on)
    {
        bool changed;
        if (on)
        {
            if (_selected.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)))
                return;
            _selected.Add(id);
            changed = true;
        }
        else
        {
            changed = _selected.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)) > 0;
        }

        if (!changed)
            return;

        if (_catalogToggles.TryGetValue(id, out var sw) && sw.IsChecked != on)
            sw.IsChecked = on;

        RebuildSelectedList();
    }

    private void RebuildCatalog(string query)
    {
        CatalogPanel.Children.Clear();
        _catalogToggles.Clear();

        bool hasAny = false;

        foreach (var section in HomeQuickSwitches.Sections)
        {
            if (string.Equals(section.Id, "mods", StringComparison.OrdinalIgnoreCase))
                continue;

            var specs = HomeQuickSwitches.All
                .Where(s => string.Equals(s.SectionId, section.Id, StringComparison.OrdinalIgnoreCase))
                .Where(s => Matches(query, s.Title, s.ChipLabel, s.Description, section.Title))
                .ToList();

            if (specs.Count == 0)
                continue;

            hasAny = true;
            CatalogPanel.Children.Add(MakeSectionHeader(section.Title, section.IconGlyph, section.IconShape));

            var body = new StackPanel();
            for (int i = 0; i < specs.Count; i++)
            {
                if (i > 0)
                    body.Children.Add(MakeRowLine());

                var spec = specs[i];
                var (glyph, shape) = HomeQuickSwitches.EffectiveIcon(spec);
                bool chosen = _selected.Any(x => string.Equals(x, spec.Id, StringComparison.OrdinalIgnoreCase));

                var row = new Grid { Margin = new Thickness(0, 6, 0, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var iconBox = MakeIconBadge(glyph, shape, chosen ? "Accent" : "Muted");
                Grid.SetColumn(iconBox, 0);
                row.Children.Add(iconBox);

                var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0) };
                var name = new TextBlock
                {
                    Text = spec.Title,
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                left.Children.Add(name);

                var info = new ContentControl { Content = spec.Description, Margin = new Thickness(2, 0, 0, 0) };
                info.SetResourceReference(StyleProperty, "Info");
                left.Children.Add(info);

                Grid.SetColumn(left, 1);
                row.Children.Add(left);

                var sw = new ToggleButton { IsChecked = chosen, VerticalAlignment = VerticalAlignment.Center };
                sw.SetResourceReference(StyleProperty, "Switch");
                var capturedId = spec.Id;
                sw.Click += (_, _) =>
                {
                    bool isOn = sw.IsChecked == true;
                    SetSelected(capturedId, isOn);
                    UpdateBadgeColor(iconBox, isOn ? "Accent" : "Muted");
                };
                _catalogToggles[spec.Id] = sw;
                Grid.SetColumn(sw, 2);
                row.Children.Add(sw);

                body.Children.Add(row);
            }

            var card = new Card { Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 0, 12), Child = body };
            card.SetResourceReference(StyleProperty, "Card");
            CatalogPanel.Children.Add(card);
        }

        // Раздел активных модов (если установлены моды с быстрыми действиями на «Главной»).
        var matchedMods = _modActions
            .Where(m => Matches(query, m.Action.Title, m.Action.Note, m.ModName, "Моды"))
            .ToList();

        if (matchedMods.Count > 0)
        {
            hasAny = true;
            var modSec = HomeQuickSwitches.SectionOf("mods");
            CatalogPanel.Children.Add(MakeSectionHeader(modSec.Title, modSec.IconGlyph, modSec.IconShape));

            var body = new StackPanel();
            for (int i = 0; i < matchedMods.Count; i++)
            {
                if (i > 0)
                    body.Children.Add(MakeRowLine());

                var reg = matchedMods[i];
                var key = HomeQuickSwitches.ModActionKey(reg.ModId, reg.Action.Id);
                bool shown = !_hiddenMods.Contains(key);

                var row = new Grid { Margin = new Thickness(0, 6, 0, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var modIcon = ResolveModIcon(reg);
                var iconBox = new Border
                {
                    Width = 28,
                    Height = 28,
                    CornerRadius = new CornerRadius(7),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = ModUi.Icon(modIcon, 14, shown ? "Accent" : "Muted"),
                };
                iconBox.SetResourceReference(Border.BackgroundProperty, "Raised");
                Grid.SetColumn(iconBox, 0);
                row.Children.Add(iconBox);

                var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0) };
                left.Children.Add(new TextBlock
                {
                    Text = $"{reg.Action.Title} ({reg.ModName})",
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });

                var tip = !string.IsNullOrWhiteSpace(reg.Action.Tooltip) ? reg.Action.Tooltip : reg.Action.Note;
                if (!string.IsNullOrWhiteSpace(tip))
                {
                    var info = new ContentControl { Content = tip, Margin = new Thickness(2, 0, 0, 0) };
                    info.SetResourceReference(StyleProperty, "Info");
                    left.Children.Add(info);
                }

                Grid.SetColumn(left, 1);
                row.Children.Add(left);

                var sw = new ToggleButton { IsChecked = shown, VerticalAlignment = VerticalAlignment.Center };
                sw.SetResourceReference(StyleProperty, "Switch");
                sw.Click += (_, _) =>
                {
                    bool on = sw.IsChecked == true;
                    if (on)
                        _hiddenMods.Remove(key);
                    else
                        _hiddenMods.Add(key);

                    iconBox.Child = ModUi.Icon(modIcon, 14, on ? "Accent" : "Muted");
                    RebuildSelectedList();
                };
                Grid.SetColumn(sw, 2);
                row.Children.Add(sw);

                body.Children.Add(row);
            }

            var card = new Card { Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 0, 12), Child = body };
            card.SetResourceReference(StyleProperty, "Card");
            CatalogPanel.Children.Add(card);
        }

        EmptySearchText.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool Matches(string query, params string?[] fields)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        foreach (var f in fields)
        {
            if (!string.IsNullOrWhiteSpace(f) && f.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                return true;
        }

        return false;
    }

    private StackPanel MakeSectionHeader(string title, string? glyph, string? shape)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 4, 0, 6) };
        var icon = CreateIconElement(this, glyph, shape, 13, "Muted");
        icon.Margin = new Thickness(0, 0, 6, 0);
        panel.Children.Add(icon);

        var text = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        panel.Children.Add(text);
        return panel;
    }

    private Border MakeIconBadge(string? glyph, string? shape, string colorKey)
    {
        var icon = CreateIconElement(this, glyph, shape, 13.5, colorKey);
        var box = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(7),
            VerticalAlignment = VerticalAlignment.Center,
            Child = icon,
        };
        box.SetResourceReference(Border.BackgroundProperty, "Raised");
        return box;
    }

    private static void UpdateBadgeColor(Border box, string colorKey)
    {
        if (box.Child is TextBlock tb)
            tb.SetResourceReference(TextBlock.ForegroundProperty, colorKey);
        else if (box.Child is Path path)
            path.SetResourceReference(Shape.FillProperty, colorKey);
    }

    private static Border MakeRowLine()
    {
        var line = new Border();
        line.SetResourceReference(StyleProperty, "RowLine");
        return line;
    }

    private static Button MakeMiniIconButton(string glyph, string tooltip, bool enabled)
    {
        var btn = new Button
        {
            Content = glyph,
            IsEnabled = enabled,
            ToolTip = tooltip,
            Padding = new Thickness(6, 4, 6, 4),
            MinWidth = 26,
            MinHeight = 26,
            FontSize = 11,
            Margin = new Thickness(4, 0, 0, 0),
        };
        btn.SetResourceReference(StyleProperty, "IconGhost");
        return btn;
    }

    /// <summary>
    /// Строит тематический значок (шрифтовой глиф <c>IconFont</c> или векторный <c>Path</c>
    /// из словаря ресурсов окна) с живой привязкой цвета к теме.
    /// </summary>
    internal static FrameworkElement CreateIconElement(
        FrameworkElement resourceHost,
        string? glyph,
        string? shapeKey,
        double size,
        string colorKey)
    {
        if (!string.IsNullOrWhiteSpace(shapeKey) && resourceHost.TryFindResource(shapeKey) is Geometry geometry)
        {
            var path = new Path
            {
                Data = geometry,
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            path.SetResourceReference(Shape.FillProperty, colorKey);
            return path;
        }

        var tb = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(glyph) ? "\uE713" : glyph,
            FontSize = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        tb.SetResourceReference(TextBlock.ForegroundProperty, colorKey);
        return tb;
    }

    /// <summary>
    /// Значок действия мода: собственный значок действия, иначе значок вкладки мода,
    /// иначе общий значок раздела «Моды».
    /// </summary>
    internal static ModIcon ResolveModIcon(RegisteredHomeAction reg)
    {
        if (reg.Action.Icon is not null)
            return reg.Action.Icon;

        var tab = ModRuntime.Current.ActiveTabs.FirstOrDefault(t =>
            string.Equals(t.ModId, reg.ModId, StringComparison.OrdinalIgnoreCase));
        if (tab?.Icon is not null)
            return tab.Icon;

        return ModIcon.FromGlyph("\uEA86");
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        _selected.Clear();
        _selected.AddRange(HomeQuickSwitches.DefaultIds);
        _hiddenMods.Clear();
        RebuildSelectedList();
        RebuildCatalog(SearchBox.Text.Trim());
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        Saved = false;
        Close();
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        ResultQuickSwitches = HomeQuickSwitches.NormalizeForSave(_selected);
        ResultHiddenModActions = _hiddenMods.Count == 0 ? null : _hiddenMods.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        Saved = true;
        Close();
    }
}

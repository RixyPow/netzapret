using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>
/// Интерактивная таблица порядка вычисления правил отдельным окном:
/// drag-and-drop внутри группы, смена режима/сервера/DNS кликом в строке,
/// подсветка перекрытий приоритетов и кнопка «Автопочинка».
/// </summary>
public partial class RouteOrderWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    private readonly Action? _onReordered;
    private readonly string _rulesPath;
    private readonly string _settingsPath;
    private readonly Func<AppSettings, UserRulesFile, RuleEngine>? _reloadEngine;
    private RuleEngine? _engine;
    private AppSettings _settings = new();
    private RouteShadowReport _shadowReport = RouteShadowReport.Empty;
    private Point? _dragFrom;

    public RouteOrderWindow() : this(null, null)
    {
    }

    public RouteOrderWindow(RuleEngine? initialEngine, Action? onReordered)
        : this(initialEngine, onReordered, UserRulesFile.DefaultPath, AppSettings.DefaultPath, null)
    {
    }

    internal RouteOrderWindow(
        RuleEngine? initialEngine,
        Action? onReordered,
        string rulesPath,
        string settingsPath,
        Func<AppSettings, UserRulesFile, RuleEngine>? reloadEngine = null)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        MaxHeight = Math.Min(860, SystemParameters.WorkArea.Height - 40);
        _onReordered = onReordered;
        _rulesPath = rulesPath;
        _settingsPath = settingsPath;
        _reloadEngine = reloadEngine;

        try
        {
            _settings = AppSettings.Load(_settingsPath);
            var userRules = UserRulesFile.Load(_rulesPath);
            var engine = initialEngine ?? (_reloadEngine is not null ? _reloadEngine(_settings, userRules) : LoadExpandedEngine(_settings));
            Fill(engine, userRules, _settings);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось прочитать правила: " + ex.GetBaseException().Message;
        }

        Loaded += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            Themes.Changed += OnThemeChanged;
        };

        Closed += (_, _) => Themes.Changed -= OnThemeChanged;
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        try
        {
            ReloadTable();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Текущий отчёт о перекрытиях приоритета (для тестов и диагностики).</summary>
    internal RouteShadowReport ShadowReport => _shadowReport;

    private static RuleEngine LoadExpandedEngine(AppSettings settings) =>
        RuleSetExpander.LoadFor(settings).Engine;

    private void ReloadTable()
    {
        _settings = AppSettings.Load(_settingsPath);
        var file = UserRulesFile.Load(_rulesPath);
        var engine = _reloadEngine is not null ? _reloadEngine(_settings, file) : LoadExpandedEngine(_settings);
        Fill(engine, file, _settings);
    }

    internal void Fill(RuleEngine engine, UserRulesFile userRules, AppSettings? settings = null)
    {
        _engine = engine;
        _settings = settings ?? _settings;

        var ruleSet = engine.RuleSet;
        var own = userRules.Entries;

        _shadowReport = RouteShadowing.Analyze(ruleSet, own);

        Summary.Text = $"Правил: {ruleSet.Rules.Count}";

        Note.Text = ruleSet.Operating != OperatingMode.Selective
            ? "В этом режиме правила не вычисляются — они показаны для справки."
            : string.Empty;
        Note.Visibility = Note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateConflictBanner();

        var conflictsByPos = _shadowReport.Conflicts
            .GroupBy(c => c.ShadowedPosition)
            .ToDictionary(g => g.Key, g => g.ToList());

        int FindOwnIndex(MatchKind match, string value)
        {
            for (int i = 0; i < own.Count; i++)
            {
                if (own[i].Match == match && own[i].Matches(value))
                    return i;
            }

            return -1;
        }

        var defaultBorder = (Brush)FindResource("Border");
        var warnBrush = (Brush)FindResource("Warn");
        var dangerBrush = (Brush)FindResource("Danger");
        var mutedBrush = (Brush)FindResource("Muted");
        var accentBrush = (Brush)FindResource("Accent");

        var rows = new List<RuleRow>(ruleSet.Rules.Count + 1);

        for (int i = 0; i < ruleSet.Rules.Count; i++)
        {
            var rule = ruleSet.Rules[i];
            int pos = i + 1;
            conflictsByPos.TryGetValue(pos, out var rowConflicts);
            bool hasConflict = rowConflicts is { Count: > 0 };
            bool isCycle = hasConflict && rowConflicts!.Any(c => c.Kind == RouteShadowKind.MutualCycle);
            string? reason = hasConflict ? string.Join("\n", rowConflicts!.Select(c => c.Reason)) : null;

            var dnsLabel = FormatDnsShort(rule.Dns, _settings);
            bool customDns = !string.IsNullOrWhiteSpace(rule.Dns);

            rows.Add(new RuleRow(
                pos.ToString(),
                rule.Match.ToString().ToLowerInvariant(),
                rule.Value,
                ModeLabel(rule.Mode),
                FormatServerShort(rule.Mode, rule.Server, ruleSet.DefaultServer, _settings),
                (Brush)FindResource(ColorOf(rule.Mode)))
            {
                UserIndex = rule.Source == RuleSource.User
                    ? FindOwnIndex(rule.Match, rule.Value)
                    : -1,
                Tier = RuleEngine.Tier(rule.Match, rule.Source, rule.Value),
                MatchKind = rule.Match,
                Source = rule.Source,
                RawMode = rule.Mode,
                RawServer = rule.Server,
                RawRecipe = rule.Recipe,
                RawDns = rule.Dns,
                Dns = rule.Match is MatchKind.Domain or MatchKind.HostList ? dnsLabel : "—",
                DnsColor = customDns ? accentBrush : mutedBrush,
                ConflictReason = reason,
                ConflictBrush = isCycle ? dangerBrush : hasConflict ? warnBrush : defaultBorder,
            });
        }

        rows.Add(new RuleRow(
            "—",
            "default",
            "*",
            ModeLabel(ruleSet.DefaultMode),
            ruleSet.DefaultServer ?? "—",
            (Brush)FindResource(ColorOf(ruleSet.DefaultMode)))
        {
            IsDefaultRow = true,
            Dns = "—",
            DnsColor = mutedBrush,
            ConflictBrush = defaultBorder,
        });

        Order.ItemsSource = rows;
    }

    private void UpdateConflictBanner()
    {
        if (!_shadowReport.HasConflicts)
        {
            ConflictBanner.Visibility = Visibility.Collapsed;
            return;
        }

        ConflictBanner.Visibility = Visibility.Visible;
        int total = _shadowReport.Conflicts.Count;
        int fixable = _shadowReport.AutoFixableCount;
        int cycles = _shadowReport.Cycles.Count;

        var parts = new List<string>
        {
            $"Найдено перекрытий приоритета: {total}",
        };

        if (fixable > 0)
            parts.Add($"автопочинка исправит {fixable}");

        if (cycles > 0)
            parts.Add($"взаимных циклов списков: {cycles} (нужно разделить домены)");

        if (fixable == 0 && cycles == 0)
            parts.Add("межслойные перекрытия или дубли — наведите на значок ⚠ в строке для пояснения");

        ConflictBannerText.Text = string.Join(" · ", parts) + ".";
        AutoFixButton.Visibility = _shadowReport.CanAutoFix ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static string FormatDnsShort(string? dns, AppSettings settings)
    {
        var norm = DnsProfiles.NormalizeId(dns);
        if (norm is null)
            return "—";

        if (norm == DnsProfiles.Direct)
            return "прямой";

        if (norm == DnsProfiles.Tunnel)
            return "туннель";

        if (norm == DnsProfiles.Router)
            return "роутер";

        if (DnsProfiles.TryParseCustom(norm, out var server, out var viaTunnel))
        {
            var provider = DnsSurvey.All.FirstOrDefault(p =>
                string.Equals(p.TlsAddress, server, StringComparison.OrdinalIgnoreCase)
                || p.Udp.Any(u => string.Equals(u, server, StringComparison.OrdinalIgnoreCase)));
            var name = provider?.Name ?? server;
            return viaTunnel ? $"{name} (VPN)" : name;
        }

        if (DnsProfiles.Find(settings.DnsProfiles, norm) is { } profile)
            return profile.ViaTunnel ? $"{profile.Name} (VPN)" : profile.Name;

        return norm;
    }

    private static string FormatServerShort(RoutingMode mode, string? server, string? defaultServer, AppSettings settings)
    {
        if (mode != RoutingMode.Proxy)
            return "—";

        var chosen = string.IsNullOrWhiteSpace(server) ? defaultServer : server;
        if (string.IsNullOrWhiteSpace(chosen))
            return "auto";

        if (ServerPools.IdOf(chosen) is { } poolId)
        {
            var pool = ServerPools.Find(settings.Pools, poolId);
            return pool?.Name ?? chosen;
        }

        return chosen;
    }

    private static string ModeLabel(RoutingMode mode) => mode switch
    {
        RoutingMode.Proxy => "через VPN",
        RoutingMode.Desync => "десинк",
        _ => "напрямую",
    };

    private static string ColorOf(RoutingMode mode) => mode switch
    {
        RoutingMode.Direct => "Muted",
        RoutingMode.Desync => "Warn",
        _ => "Accent",
    };

    // ==================== Интерактивное редактирование в строке ====================

    private void OnModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RuleRow { CanEditMode: true } row } button)
            return;

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom,
        };

        var iconFont = (FontFamily)FindResource("IconFont");
        var accent = (Brush)FindResource("Accent");

        MenuItem MakeItem(string header, bool selected, Action action)
        {
            var item = new MenuItem { Header = header };
            if (selected)
                item.Icon = new TextBlock { Text = "\uE73E", FontFamily = iconFont, Foreground = accent };
            item.Click += (_, _) => action();
            return item;
        }

        menu.Items.Add(MakeItem("Напрямую", row.RawMode == RoutingMode.Direct, () => ApplyModeChange(row, RoutingMode.Direct)));
        menu.Items.Add(MakeItem("Десинк", row.RawMode == RoutingMode.Desync, () => ApplyModeChange(row, RoutingMode.Desync)));
        menu.Items.Add(MakeItem("Через VPN", row.RawMode == RoutingMode.Proxy, () => ApplyModeChange(row, RoutingMode.Proxy)));

        if (row.MatchKind is MatchKind.HostList or MatchKind.IpSet or MatchKind.Process)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeItem("Выключено (off)", false, () => ApplyOff(row)));
        }

        if (row.Source == RuleSource.User)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(MakeItem("Убрать своё правило", false, () => ApplyRemove(row)));
        }

        menu.IsOpen = true;
    }

    private void OnServerClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RuleRow { CanEditServer: true } row } button)
            return;

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom,
        };

        var iconFont = (FontFamily)FindResource("IconFont");
        var accent = (Brush)FindResource("Accent");

        MenuItem MakeItem(string header, bool selected, Action action)
        {
            var item = new MenuItem { Header = header };
            if (selected)
                item.Icon = new TextBlock { Text = "\uE73E", FontFamily = iconFont, Foreground = accent };
            item.Click += (_, _) => action();
            return item;
        }

        menu.Items.Add(MakeItem("По умолчанию (auto)", string.IsNullOrWhiteSpace(row.RawServer), () => ApplyServerChange(row, null)));

        if (_settings.Pools.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var pool in _settings.Pools)
            {
                var tag = ServerPools.RuleServer(pool.Id);
                bool selected = string.Equals(row.RawServer, tag, StringComparison.OrdinalIgnoreCase);
                menu.Items.Add(MakeItem($"Пул: {pool.Name}", selected, () => ApplyServerChange(row, tag)));
            }
        }

        menu.IsOpen = true;
    }

    private void OnDnsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RuleRow { CanEditDns: true } row } button)
            return;

        var menu = BuildDnsContextMenu(
            this,
            button,
            row.Value,
            row.RawDns,
            nextDns => ApplyDnsChange(row, nextDns));
        menu.IsOpen = true;
    }

    internal static ContextMenu BuildDnsContextMenu(
        Window owner,
        UIElement target,
        string titleSubject,
        string? currentRawDns,
        Action<string?> onSelected)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = target,
            Placement = PlacementMode.Bottom,
        };

        var iconFont = (FontFamily)owner.FindResource("IconFont");
        var accent = (Brush)owner.FindResource("Accent");
        var current = DnsProfiles.NormalizeId(currentRawDns);

        MenuItem MakeItem(string header, bool selected, Action action)
        {
            var item = new MenuItem { Header = header };
            if (selected)
                item.Icon = new TextBlock { Text = "\uE73E", FontFamily = iconFont, Foreground = accent };
            item.Click += (_, _) => action();
            return item;
        }

        menu.Items.Add(MakeItem("По умолчанию", current is null, () => onSelected(null)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem("Прямой DNS", current == DnsProfiles.Direct, () => onSelected(DnsProfiles.Direct)));
        menu.Items.Add(MakeItem("Туннельный DNS (через VPN)", current == DnsProfiles.Tunnel, () => onSelected(DnsProfiles.Tunnel)));
        menu.Items.Add(MakeItem("DNS роутера", current == DnsProfiles.Router, () => onSelected(DnsProfiles.Router)));

        menu.Items.Add(new Separator());
        foreach (var addr in DnsRouteProbe.CuratedCleanAddresses)
        {
            var provider = DnsSurvey.All.FirstOrDefault(p => string.Equals(p.TlsAddress, addr, StringComparison.OrdinalIgnoreCase));
            if (provider is null || DnsProfiles.MakeCustom(addr, viaTunnel: false) is not { } ruleDns)
                continue;

            menu.Items.Add(MakeItem($"{provider.Name} ({addr})",
                string.Equals(current, ruleDns, StringComparison.OrdinalIgnoreCase),
                () => onSelected(ruleDns)));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem("Выбрать из каталога…", false, () =>
        {
            if (PickCustomDnsFromCatalog(owner, titleSubject, currentRawDns) is { } custom)
                onSelected(custom);
        }));

        return menu;
    }

    internal static string? PickCustomDnsFromCatalog(Window owner, string titleSubject, string? currentRawDns)
    {
        var catalog = DnsSurvey.All
            .Where(p => p.Choosable && !string.IsNullOrWhiteSpace(p.TlsAddress))
            .ToList();

        var dialog = new Window
        {
            Title = $"DNS для {titleSubject}",
            Width = 460,
            Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ResizeMode = ResizeMode.NoResize,
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "Backdrop");

        var root = new Grid { Margin = new Thickness(20) };
        root.SetResourceReference(FrameworkElement.LayoutTransformProperty, "UiScaleTransform");
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var search = new TextBox { Margin = new Thickness(0, 0, 0, 10) };
        Hint.SetSearch(search, true);
        Hint.SetClearable(search, true);
        Hint.SetText(search, "Поиск резолвера по имени или IP…");
        Grid.SetRow(search, 0);
        dialog.Loaded += (_, _) => search.Focus();

        var list = new ListBox
        {
            BorderThickness = new Thickness(1.5),
            Margin = new Thickness(0, 0, 0, 10),
        };
        list.SetResourceReference(Control.BackgroundProperty, "Surface");
        list.SetResourceReference(Control.BorderBrushProperty, "Border");
        Grid.SetRow(list, 1);

        var viaTunnel = new CheckBox
        {
            Content = "Отправлять запросы к этому резолверу через VPN",
            Margin = new Thickness(0, 0, 0, 12),
        };
        if (DnsProfiles.TryParseCustom(currentRawDns, out _, out var curViaTunnel))
            viaTunnel.IsChecked = curViaTunnel;
        Grid.SetRow(viaTunnel, 2);

        void Populate(string query)
        {
            var needle = query.Trim();
            list.Items.Clear();
            foreach (var p in catalog)
            {
                if (needle.Length > 0
                    && !p.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    && !(p.TlsAddress?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    continue;
                }

                list.Items.Add(new ListBoxItem
                {
                    Content = $"{p.Name} ({p.TlsAddress})" + (p.Note is { Length: > 0 } n ? $" — {n}" : string.Empty),
                    Tag = p.TlsAddress,
                });
            }

            if (list.Items.Count > 0)
                list.SelectedIndex = 0;
        }

        search.TextChanged += (_, _) => Populate(search.Text);
        Populate(string.Empty);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var cancel = new Button { Content = "Отмена", IsCancel = true, Margin = new Thickness(0, 0, 8, 0), MinWidth = 90 };
        cancel.SetResourceReference(StyleProperty, "Ghost");
        var ok = new Button { Content = "Выбрать", IsDefault = true, MinWidth = 96 };
        ok.SetResourceReference(StyleProperty, "Primary");

        string? pickedAddr = null;
        void Accept()
        {
            if (list.SelectedItem is ListBoxItem { Tag: string addr })
            {
                pickedAddr = addr;
                dialog.DialogResult = true;
            }
        }

        ok.Click += (_, _) => Accept();
        list.MouseDoubleClick += (_, _) => Accept();

        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        Grid.SetRow(buttons, 3);

        root.Children.Add(search);
        root.Children.Add(list);
        root.Children.Add(viaTunnel);
        root.Children.Add(buttons);
        dialog.Content = root;

        if (dialog.ShowDialog() == true && pickedAddr is not null
            && DnsProfiles.MakeCustom(pickedAddr, viaTunnel.IsChecked == true) is { } customDns)
        {
            return customDns;
        }

        return null;
    }

    internal void ApplyModeChange(RuleRow row, RoutingMode nextMode)
    {
        try
        {
            var file = UserRulesFile.Load(_rulesPath);
            var before = CatalogWithin(row);
            file.Set(
                row.MatchKind,
                row.Value,
                nextMode,
                recipe: nextMode == RoutingMode.Desync ? row.RawRecipe : null,
                before: before,
                server: nextMode == RoutingMode.Proxy ? row.RawServer : null);
            file.Save();

            ReloadTable();
            Status.Text = $"Режим сохранён: {row.Value} → {ModeLabel(nextMode)}. Применится при следующем запуске движков.";
            _onReordered?.Invoke();
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось изменить режим: " + ex.GetBaseException().Message;
        }
    }

    internal void ApplyServerChange(RuleRow row, string? server)
    {
        try
        {
            var file = UserRulesFile.Load(_rulesPath);
            file.Set(
                row.MatchKind,
                row.Value,
                RoutingMode.Proxy,
                before: CatalogWithin(row),
                server: server);
            file.Save();

            ReloadTable();
            Status.Text = $"Сервер сохранён: {row.Value} → {FormatServerShort(RoutingMode.Proxy, server, _engine?.RuleSet.DefaultServer, _settings)}. Применится при следующем запуске движков.";
            _onReordered?.Invoke();
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось изменить сервер: " + ex.GetBaseException().Message;
        }
    }

    internal void ApplyDnsChange(RuleRow row, string? dns)
    {
        try
        {
            var file = UserRulesFile.Load(_rulesPath);
            file.Set(
                row.MatchKind,
                row.Value,
                row.RawMode,
                recipe: row.RawMode == RoutingMode.Desync ? row.RawRecipe : null,
                before: CatalogWithin(row),
                server: row.RawMode == RoutingMode.Proxy ? row.RawServer : null,
                dns: dns,
                clearDns: dns is null);
            file.Save();

            ReloadTable();
            var label = dns is null ? "по умолчанию" : FormatDnsShort(dns, _settings);
            Status.Text = $"DNS сохранён: {row.Value} → {label}. Применится при следующем запуске движков.";
            _onReordered?.Invoke();
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось изменить DNS: " + ex.GetBaseException().Message;
        }
    }

    private void ApplyOff(RuleRow row)
    {
        try
        {
            var file = UserRulesFile.Load(_rulesPath);
            file.SetOff(row.MatchKind, row.Value, before: CatalogWithin(row));
            file.Save();

            ReloadTable();
            Status.Text = $"Правило {row.Value} выключено. Применится при следующем запуске движков.";
            _onReordered?.Invoke();
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось выключить правило: " + ex.GetBaseException().Message;
        }
    }

    private void ApplyRemove(RuleRow row)
    {
        try
        {
            var file = UserRulesFile.Load(_rulesPath);
            if (!file.Remove(row.MatchKind, row.Value))
                return;

            file.Save();
            ReloadTable();
            Status.Text = $"Убрано своё правило: {row.Value}. Применится при следующем запуске движков.";
            _onReordered?.Invoke();
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось убрать правило: " + ex.GetBaseException().Message;
        }
    }

    private static string? CatalogWithin(RuleRow row) =>
        row.Source == RuleSource.Base && row.MatchKind is MatchKind.HostList or MatchKind.IpSet
            ? ServiceCatalog.All.SelectMany(s => s.Parts)
                .FirstOrDefault(p => string.Equals(p.List, row.Value, StringComparison.OrdinalIgnoreCase))?.Within
            : null;

    // ==================== Автопочинка перекрытий ====================

    internal void OnAutoFix(object sender, RoutedEventArgs e)
    {
        if (_engine is null)
            return;

        try
        {
            var file = UserRulesFile.Load(_rulesPath);
            var fix = RouteShadowing.FixOrder(file, _engine.RuleSet);

            if (fix.MovedCount == 0)
            {
                Status.Text = fix.Cycles.Count > 0
                    ? "Автопочинка не может развести взаимный конфликт списков — разделите пересекающиеся домены вручную."
                    : "Переставлять нечего: оставшиеся перекрытия — межслойные или дубли доменов.";
                return;
            }

            file.Save();
            ReloadTable();

            var extra = fix.RemainingConflicts.Count > 0
                ? $" Осталось нерешаемых перестановкой: {fix.RemainingConflicts.Count}."
                : " Конфликтов порядка больше нет.";
            Status.Text = $"Автопочинка: переставлено правил {fix.MovedCount}.{extra} Применится при следующем запуске движков.";
            _onReordered?.Invoke();
        }
        catch (Exception ex)
        {
            Status.Text = "Автопочинка не удалась: " + ex.GetBaseException().Message;
        }
    }

    // ==================== Drag-and-drop ====================

    private void OnRulePress(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Клик по кнопке режима/сервера/DNS внутри строки не должен запускать перетаскивание.
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            _dragFrom = null;
            return;
        }

        _dragFrom = sender is FrameworkElement { DataContext: RuleRow { Movable: true } }
            ? e.GetPosition(this)
            : null;
    }

    private static bool IsInsideButton(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is ButtonBase)
                return true;
            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnRuleDrag(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragFrom is not { } from || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
            return;

        var moved = e.GetPosition(this) - from;

        if (Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance
            && Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance)
        {
            return;
        }

        _dragFrom = null;

        if (sender is FrameworkElement { DataContext: RuleRow row } element)
            DragDrop.DoDragDrop(element, row, DragDropEffects.Move);
    }

    private void OnRuleDragOver(object sender, DragEventArgs e)
    {
        e.Effects = CanDrop(e, out _, out _) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnRuleDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;

        if (!CanDrop(e, out var source, out var target))
        {
            if (source is not null && target is not null && source != target)
            {
                Status.Text = "Переставить можно только внутри своей группы: процесс проверяется раньше домена, "
                    + "домен — раньше адреса, а своё правило — раньше заводского.";
            }

            return;
        }

        try
        {
            var file = UserRulesFile.Load(_rulesPath);

            if (!file.Move(source!.UserIndex, target!.UserIndex))
                return;

            file.Save();
            ReloadTable();

            Status.Text = $"Порядок сохранён: {source.Value} встал на место {target.Value}. Применится при следующем запуске движков.";
            _onReordered?.Invoke();
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось сохранить порядок: " + ex.GetBaseException().Message;
        }
    }

    private static bool CanDrop(DragEventArgs e, out RuleRow? source, out RuleRow? target)
    {
        source = e.Data.GetData(typeof(RuleRow)) as RuleRow;
        target = (e.OriginalSource as FrameworkElement)?.DataContext as RuleRow
            ?? (e.Source as FrameworkElement)?.DataContext as RuleRow;

        return source is { Movable: true }
            && target is { Movable: true }
            && source != target
            && source.Tier == target.Tier;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

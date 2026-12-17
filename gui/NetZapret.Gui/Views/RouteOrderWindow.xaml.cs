using System.Windows;
using System.Windows.Media;
using NetZapret.Core;
using NetZapret.Core.Rules;

namespace NetZapret.Gui.Views;

/// <summary>
/// Таблица порядка вычисления правил отдельным окном — освобождает низ вкладки «Маршруты».
/// </summary>
public partial class RouteOrderWindow : Window
{
    private readonly Action? _onReordered;
    private Point? _dragFrom;

    public RouteOrderWindow() : this(null, null)
    {
    }

    public RouteOrderWindow(RuleEngine? initialEngine, Action? onReordered)
    {
        InitializeComponent();

        MaxHeight = Math.Min(860, SystemParameters.WorkArea.Height - 40);
        _onReordered = onReordered;

        try
        {
            var engine = initialEngine ?? RuleSetLoader.LoadFor(AppSettings.Load(AppSettings.DefaultPath));
            Fill(engine, UserRulesFile.Load());
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось прочитать правила: " + ex.GetBaseException().Message;
        }
    }

    private void Fill(RuleEngine engine, UserRulesFile userRules)
    {
        var ruleSet = engine.RuleSet;
        var own = userRules.Entries;

        Summary.Text = $"{ruleSet.Rules.Count} правил, порядок: process → domain → ip → default.";

        Note.Text = ruleSet.Operating != OperatingMode.Selective
            ? "В этом режиме правила не вычисляются — они показаны для справки."
            : string.Empty;
        Note.Visibility = Note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        int FindOwnIndex(MatchKind match, string value)
        {
            for (int i = 0; i < own.Count; i++)
            {
                if (own[i].Match == match && own[i].Matches(value))
                    return i;
            }

            return -1;
        }

        var rows = ruleSet.Rules.Select(rule => new RuleRow(
            rule.Ordinal.ToString(),
            rule.Match.ToString().ToLowerInvariant(),
            rule.Value,
            rule.Mode.ToString().ToLowerInvariant(),
            rule.Mode == RoutingMode.Proxy ? rule.Server ?? ruleSet.DefaultServer ?? "auto" : "—",
            (Brush)FindResource(ColorOf(rule.Mode)))
        {
            UserIndex = rule.Source == RuleSource.User
                ? FindOwnIndex(rule.Match, rule.Value)
                : -1,
            Tier = RuleEngine.Tier(rule.Match, rule.Source, rule.Value),
        }).ToList();

        rows.Add(new RuleRow(
            "—",
            "default",
            "*",
            ruleSet.DefaultMode.ToString().ToLowerInvariant(),
            ruleSet.DefaultServer ?? "—",
            (Brush)FindResource(ColorOf(ruleSet.DefaultMode))));

        Order.ItemsSource = rows;
    }

    private static string ColorOf(RoutingMode mode) => mode switch
    {
        RoutingMode.Direct => "Muted",
        RoutingMode.Desync => "Warn",
        _ => "Accent",
    };

    private void OnRulePress(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _dragFrom = sender is FrameworkElement { DataContext: RuleRow { Movable: true } }
            ? e.GetPosition(this)
            : null;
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
            var file = UserRulesFile.Load();

            if (!file.Move(source!.UserIndex, target!.UserIndex))
                return;

            file.Save();

            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var engine = RuleSetLoader.LoadFor(settings);
            Fill(engine, file);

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

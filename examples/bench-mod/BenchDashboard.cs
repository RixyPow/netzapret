using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using NetZapret.ModApi;

namespace NetZapret.BenchMod;

internal static class BenchDashboard
{
    internal static TextBlock Text(string text, double size = 13, string brush = "Text", bool bold = false)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
        System.Windows.Documents.Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
        return label;
    }

    private static Grid Ring(int? score)
    {
        var box = new Grid { Width = 116, Height = 116, Margin = new Thickness(0, 0, 20, 0) };
        var track = new Ellipse { StrokeThickness = 9 };
        track.SetResourceReference(Shape.StrokeProperty, "Border");
        box.Children.Add(track);
        if (score > 0)
        {
            var angle = Math.Min(99.999, score.Value) * Math.PI / 50;
            var arc = new PathFigure { StartPoint = new Point(58, 4.5) };
            arc.Segments.Add(new ArcSegment(new Point(58 + 53.5 * Math.Sin(angle), 58 - 53.5 * Math.Cos(angle)),
                new Size(53.5, 53.5), 0, angle > Math.PI, SweepDirection.Clockwise, true));
            var stroke = new Path
            {
                Data = new PathGeometry([arc]), StrokeThickness = 9,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            stroke.SetResourceReference(Shape.StrokeProperty, BenchScore.Color(score / 100d));
            box.Children.Add(stroke);
        }
        var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var value = Text(score?.ToString() ?? "—", 34, bold: true);
        value.HorizontalAlignment = HorizontalAlignment.Center;
        center.Children.Add(value);
        var max = Text("из 100", 12, "Muted");
        max.HorizontalAlignment = HorizontalAlignment.Center;
        center.Children.Add(max);
        box.Children.Add(center);
        return box;
    }

    private static Grid Bar(ScorePart part)
    {
        var row = new Grid { Margin = new Thickness(0, 6, 0, 6), ToolTip = part.Method };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        row.Children.Add(Text(part.Name));
        var track = new Border { Height = 7, CornerRadius = new CornerRadius(4) };
        track.SetResourceReference(Border.BackgroundProperty, "Border");
        Grid.SetColumn(track, 1);
        row.Children.Add(track);
        double? ratio = (double?)part.Points / part.Maximum;
        if (ratio > 0)
        {
            var fill = new Border { Height = 7, CornerRadius = new CornerRadius(4) };
            fill.SetResourceReference(Border.BackgroundProperty, BenchScore.Color(ratio));
            var scale = new Grid();
            scale.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio.Value, GridUnitType.Star) });
            scale.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - ratio.Value, GridUnitType.Star) });
            scale.Children.Add(fill);
            Grid.SetColumn(scale, 1);
            row.Children.Add(scale);
        }
        var points = Text($"{part.Points?.ToString() ?? "—"} / {part.Maximum}", bold: true);
        points.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(points, 2);
        row.Children.Add(points);
        return row;
    }

    private static UniformGrid Responsive(double threshold, int columns)
    {
        var panel = new UniformGrid { Columns = 1 };
        panel.SizeChanged += (_, e) =>
        {
            int target = e.NewSize.Width >= threshold ? columns : columns == 4 && e.NewSize.Width >= 370 ? 2 : 1;
            if (panel.Columns != target) panel.Columns = target;
        };
        return panel;
    }

    internal static Border Overview(BenchReport report)
    {
        var score = new BenchScore(report);
        var main = Responsive(700, 2);
        var heading = new DockPanel { Margin = new Thickness(0, 0, 14, 0) };
        heading.Children.Add(Ring(score.Total));
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(Text($"NZ SCORE   /   {(report.Full ? "ПОЛНЫЙ" : "БЫСТРЫЙ")}   ·   {report.Started.LocalDateTime:HH:mm}", 11, "Muted", true));
        var verdict = Text(score.Title, 20, bold: true);
        verdict.Margin = new Thickness(0, 6, 0, 4);
        title.Children.Add(verdict);
        title.Children.Add(Text(score.Note, 13, "Muted"));
        heading.Children.Add(title);
        main.Children.Add(heading);
        var bars = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var part in score.Parts) bars.Children.Add(Bar(part));
        main.Children.Add(bars);
        var card = ModUi.Card(main);
        card.Margin = new Thickness(0, 12, 0, 0);
        return card;
    }

    private static Border Metric(string glyph, string name, double? value, string unit, string detail)
    {
        var panel = new StackPanel();
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(ModUi.Icon(ModIcon.FromGlyph(glyph), 16, "Accent"));
        var label = Text(name, 13, "Muted", true);
        label.Margin = new Thickness(8, 0, 0, 0);
        header.Children.Add(label);
        panel.Children.Add(header);
        var number = Text(BenchReport.Value(value), 25, bold: true);
        number.Margin = new Thickness(0, 6, 0, 4);
        var suffix = new System.Windows.Documents.Run(" " + unit) { FontSize = 12 };
        suffix.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Muted");
        number.Inlines.Add(suffix);
        panel.Children.Add(number);
        panel.Children.Add(Text(detail, 12, "Muted"));
        var card = ModUi.Card(panel, padding: new Thickness(15, 13, 15, 13));
        card.Margin = new Thickness(5);
        return card;
    }

    internal static StackPanel Introduction()
    {
        var intro = new StackPanel { Margin = new Thickness(0, 22, 0, 0) };
        intro.Children.Add(Text("Из чего складываются 100 баллов", 17, bold: true));
        var tiles = Responsive(800, 4);
        tiles.Margin = new Thickness(-5, 7, -5, 10);
        string[] icons = ["\uE896", "\uE9D9", "\uE720", "\uE774"];
        var parts = BenchScore.Breakdown();
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            tiles.Children.Add(Metric(icons[i], part.Name, part.Maximum, "баллов", part.Method));
        }
        intro.Children.Add(tiles);
        intro.Children.Add(Text("Сервер выбирается на вкладке «VPN». В режиме «Авто» NZ Bench закрепит текущий выход на время проверки. Цена в оценку не входит.", 13, "Muted"));
        return intro;
    }

    internal static UniformGrid Metrics(BenchReport report)
    {
        static string V(double? value) => BenchReport.Value(value);
        var tiles = Responsive(720, 4);
        tiles.Margin = new Thickness(-5, 7, -5, -5);
        var speed = report.Speed;
        var transfer = report.Transfer;
        string single = transfer?.Mbps == null && transfer != null
            ? $"Обрыв на {transfer.Received:N0} Б" : $"Один поток · {V(transfer?.Mbps)} Мбит/с";
        tiles.Children.Add(Metric("\uE896", "Приём", speed?.DownMbps, "Мбит/с", single));
        tiles.Children.Add(Metric("\uE898", "Отдача", speed?.UpMbps, "Мбит/с", $"Отклик · {V(report.LoadedUp)} мс"));
        tiles.Children.Add(Metric("\uE9D9", "Отклик", speed?.PingMs, "мс", $"При скачивании · {V(report.LoadedDown)} мс"));
        var udp = report.Udp;
        tiles.Children.Add(Metric("\uE720", "Голос · UDP", udp?.MedianMs, "мс", udp == null ? "Нет данных"
            : $"Джиттер {V(udp.JitterMs)} мс · {udp.Replies}/{udp.Sent}"));
        return tiles;
    }

    internal static Border Sites(BenchReport report)
    {
        var list = new StackPanel();
        var heading = new DockPanel();
        var help = ModUi.Info("Проверяется первый ответ HTTPS без входа и перехода по перенаправлениям. Доступность функций сайта отдельно не измеряется.");
        DockPanel.SetDock(help, Dock.Right);
        heading.Children.Add(help);
        heading.Children.Add(Text("Доступность сайтов", 15, bold: true));
        list.Children.Add(heading);
        var grid = Responsive(report.Full ? 860 : 630, report.Full ? 4 : 3);
        grid.Margin = new Thickness(0, 8, 0, 0);
        foreach (var item in report.Sites)
        {
            var group = new WrapPanel { Margin = new Thickness(0, 5, 12, 0) };
            var label = Text(item.Name, 13, bold: true);
            label.Margin = new Thickness(0, 3, 10, 3);
            group.Children.Add(label);
            var (status, tone) = item.Status switch
            {
                "Ответ получен" => ("Доступен", ModBadgeTone.Accent),
                "Перенаправление" => ("Переход", ModBadgeTone.Warn),
                "Проверка сайта" => ("Проверка", ModBadgeTone.Warn),
                "Не проверено" => ("Нет данных", ModBadgeTone.Neutral),
                _ => (item.Status, ModBadgeTone.Danger)
            };
            var badge = ModUi.Badge(status, tone);
            badge.ToolTip = item.Status;
            group.Children.Add(badge);
            grid.Children.Add(group);
        }
        list.Children.Add(grid);
        var card = ModUi.Card(list);
        card.Margin = new Thickness(0, 12, 0, 0);
        return card;
    }
}

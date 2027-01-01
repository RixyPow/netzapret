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

    private static Grid Ring(BenchScore result)
    {
        int? score = result.Total ?? result.Lower;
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
            stroke.SetResourceReference(Shape.StrokeProperty, result.Total == null ? "Muted" : BenchScore.Color(score / 100d));
            box.Children.Add(stroke);
        }
        var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var value = Text(result.Display, result.Display.Length > 3 ? 21 : 34, bold: true);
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
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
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
        var points = Text($"{part.Display} / {part.Maximum}", bold: true);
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
        heading.Children.Add(Ring(score));
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(Text($"{(report.Paired ? "NZ SCORE" : "ОРИЕНТИР")}   /   {(report.Full ? "ПОЛНЫЙ" : "БЫСТРЫЙ")}   ·   {report.Started.LocalDateTime:HH:mm}", 11, "Muted", true));
        var verdict = Text(score.Title, 20, bold: true);
        verdict.Margin = new Thickness(0, 6, 0, 4);
        title.Children.Add(verdict);
        title.Children.Add(Text(score.Note, 13, "Muted"));
        if (report.Series.Mismatch(report.Control) is { } reason)
            title.Children.Add(Text(reason, 12, "Muted"));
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
        intro.Children.Add(Text("Как оценивается VPN по сравнению с вашей сетью", 17, bold: true));
        var tiles = Responsive(800, 4);
        tiles.Margin = new Thickness(-5, 7, -5, 10);
        string[] icons = ["\uE896", "\uE9D9", "\uE720", "\uE774"];
        var parts = BenchScore.Breakdown(true);
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            tiles.Children.Add(Metric(icons[i], part.Name, part.Maximum, "баллов", part.Method));
        }
        intro.Children.Add(tiles);
        intro.Children.Add(Text("Сервер выбирается на вкладке «VPN». Без пары замеров вы увидите ориентир по фиксированным порогам. Цена в оценку не входит.", 13, "Muted"));
        return intro;
    }

    internal static UniformGrid Metrics(BenchReport report)
    {
        static string V(double? value) => BenchReport.Value(value);
        var tiles = Responsive(720, 4);
        tiles.Margin = new Thickness(-5, 7, -5, -5);
        var speed = report.Speed;
        var transfer = report.Transfer;
        string single = "Один поток · " + (transfer?.Mbps == null
            ? transfer?.Problem ?? "нет ответа" : $"{V(transfer.Mbps)} Мбит/с");
        tiles.Children.Add(Metric("\uE896", "Приём", speed?.DownMbps, "Мбит/с", single));
        tiles.Children.Add(Metric("\uE898", "Отдача", speed?.UpMbps, "Мбит/с", $"Отклик · {V(report.LoadedUp)} мс"));
        tiles.Children.Add(Metric("\uE9D9", "Отклик", speed?.PingMs, "мс", $"При скачивании · {V(report.LoadedDown)} мс"));
        var udp = report.Udp;
        tiles.Children.Add(Metric("\uE720", "Голос · UDP", udp?.MedianMs, "мс", udp == null ? report.UdpError ?? "Нет данных"
            : $"Джиттер {V(udp.JitterMs)} мс · {udp.Replies}/{udp.Sent}"));
        return tiles;
    }

    internal static Border Comparison(BenchReport report)
    {
        var list = new StackPanel();
        list.Children.Add(Text($"Без движков в {report.Control!.Started.LocalDateTime:HH:mm}   →   VPN в {report.Started.LocalDateTime:HH:mm}", 15, bold: true));
        var columns = Responsive(730, 2);
        var rows = ComparisonRow.Create(report.Series, report.Control);
        foreach (bool rate in new[] { true, false })
        {
            var group = new StackPanel { Margin = new Thickness(0, 6, 22, 0) };
            foreach (var row in rows.Where(r => r.Rate == rate))
            {
                var line = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                var change = Text(row.Difference, 13, row.Change == 0 ? "Muted" : row.Worse ? "Warn" : "Accent", true);
                change.Width = 78;
                change.TextAlignment = TextAlignment.Right;
                DockPanel.SetDock(change, Dock.Right);
                line.Children.Add(change);
                line.Children.Add(Text(row.Name, 13, "Muted"));
                var values = Text($"{row.Control:0.#} → {row.Vpn:0.#} {row.Unit}");
                values.TextAlignment = TextAlignment.Right;
                line.Children.Add(values);
                group.Children.Add(line);
            }
            columns.Children.Add(group);
        }
        list.Children.Add(columns);
        var card = ModUi.Card(list, padding: new Thickness(16, 12, 10, 12));
        card.Margin = new Thickness(0, 12, 0, 0);
        return card;
    }

    internal static Border Details(BenchReport report)
    {
        var lines = new StackPanel();
        var s = report.Series;
        lines.Children.Add(Text($"Качество замера   ·   полных прогонов {s.Rounds.Count(r => r.Complete)} из {s.Expected}", 15, bold: true));
        void Add(string detail)
        {
            var text = Text(detail, 13, "Muted");
            text.Margin = new Thickness(0, 5, 0, 0);
            lines.Children.Add(text);
        }
        Add(s.Repeatability);
        if (s.Missing is { } why) Add(why);
        if (s.Full)
        {
            Add($"Разброс в 4 потока   ↓ {s.Range(v => v.DownMbps) ?? "—"}   ↑ {s.Range(v => v.UpMbps) ?? "—"} Мбит/с. В карточках показаны медианы.");
            if (report.Paired)
                Add($"Без движков   ↓ {report.Control!.Range(v => v.DownMbps)}   ↑ {report.Control.Range(v => v.UpMbps)} Мбит/с");
        }
        foreach (var (name, detail) in s.Distributions()) Add($"{name} · {detail}");
        Add($"Джиттер HTTP · {BenchReport.Value(s.Speed?.JitterMs)} мс"
            + (s.Attempts > 0 ? $"   /   Ошибок под нагрузкой · {s.Missed} из {s.Attempts}" : ""));
        if (report.Udp is { Sent: > 0 } u)
            Add($"Без ответа STUN · {u.Sent - u.Replies} из {u.Sent} ({100d * (u.Sent - u.Replies) / u.Sent:0.#} %)"
                + $"   /   Подряд · {u.LongestGap}"
                + (u.P95 is { } tail ? $"   /   p95 {tail:0.#} мс" : "")
                + (u.P99 is { } p99 ? $"   /   p99 {p99:0.#} мс" : ""));
        if (report.Paired && s.Node != null && report.Control?.Node != null)
            Add(s.Node == report.Control.Node
                ? "Обе серии попали в один узел Cloudflare. Разница характеризует весь путь в момент замера."
                : "Узлы Cloudflare различаются. На результат влияют и VPN, и расстояние до узла.");
        else Add("Cloudflare может выбрать разные узлы. Результат характеризует весь путь в момент замера.");
        var card = ModUi.Card(lines);
        card.Margin = new Thickness(0, 6, 0, 0);
        return card;
    }

    internal static Border Stability(BenchReport report)
    {
        var panel = new StackPanel();
        panel.Children.Add(Text("Стабильность сервера", 15, bold: true));
        var history = report.History;
        if (history != null)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 7, 0, 4) };
            foreach (var ok in history.Outcomes)
            {
                var cell = new Border { Width = 13, Height = 14, CornerRadius = new CornerRadius(3),
                    Margin = new Thickness(0, 2, 4, 2), ToolTip = ok ? "Ответил" : "Нет ответа" };
                cell.SetResourceReference(Border.BackgroundProperty, ok ? "Accent" : "Danger");
                row.Children.Add(cell);
            }
            row.Children.Add(Text($"  {history.Description}   ·   Подряд без ответа · {BenchHistory.LongestGap(history.Outcomes)}"));
            panel.Children.Add(row);
            panel.Children.Add(Text("До 10 последних проверок вкладки «VPN» и надзора. Новые справа. Это выборка, непрерывная доступность не измерялась.", 12, "Muted"));
        }
        else panel.Children.Add(Text("Нет недавних проверок этого сервера на вкладке «VPN». На баллы это не влияет.", 13, "Muted"));
        void Line(string message)
        {
            var line = Text(message);
            line.Margin = new Thickness(0, 6, 0, 0);
            panel.Children.Add(line);
        }
        if (report.Full)
        {
            var single = report.Series.Rounds.Select(r => r.Transfer).ToArray();
            Line($"Cloudflare · один поток   {single.Count(t => t?.Finished == true)}/{report.Series.Expected} завершено   ·   "
                + string.Join("   /   ", single.Select(t => t?.Description ?? "Нет ответа").GroupBy(x => x)
                    .Select(g => g.Count() == 1 ? g.Key : $"{g.Key} × {g.Count()}")));
            if (report.Series.Independent is { } h)
                Line($"Hetzner · до 32 МиБ   /   {h.Description}"
                    + (h.ElapsedMs is { } elapsed ? $"   ·   {elapsed / 1000:0.#} с   ·   макс. пауза {h.PauseMs:0} мс" : ""));
            if (report.Control?.Independent is { } c && report.Paired)
                Line($"Hetzner без движков   /   {c.Description}");
        }
        var card = ModUi.Card(panel);
        card.Margin = new Thickness(0, 6, 0, 0);
        return card;
    }

    internal static Border Sites(BenchReport report)
    {
        var list = new StackPanel();
        var heading = new DockPanel();
        var help = ModUi.Info("Время до заголовков первого ответа HTTPS с подключением. Вход и функции сайта не проверяются. Перенаправление и проверка на робота дают половину балла.");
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
            var site = new StackPanel();
            site.Children.Add(label);
            if (item.HeaderMs is { } ms) site.Children.Add(Text($"{ms:0} мс", 11, "Muted"));
            group.Children.Add(site);
            var (status, tone) = item.Status switch
            {
                "Ответ получен" => ("Ответ 2xx", ModBadgeTone.Accent),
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
        if (report.Full)
        {
            var extra = Text($"YouTube · скрипт плеера — {report.Player ?? "не проверено"}   /   Discord · API — {report.Gateway ?? "не проверено"}", 13, "Muted");
            extra.Margin = new Thickness(0, 8, 0, 0);
            extra.ToolTip = "Дополнительные пробы без входа. Видео и голосовой вызов не запускаются. На баллы не влияют.";
            list.Children.Add(extra);
        }
        var card = ModUi.Card(list);
        card.Margin = new Thickness(0, 12, 0, 0);
        return card;
    }
}

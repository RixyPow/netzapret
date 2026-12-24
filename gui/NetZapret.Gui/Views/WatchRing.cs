using System.Windows;
using System.Windows.Media;

namespace NetZapret.Gui.Views;

/// <summary>
/// Кольцо долей «Куда» в «Наблюдении»: туннель, десинк, напрямую, локально, движок.
/// </summary>
/// <remarks>
/// Рисуется само (<see cref="OnRender"/>) и только по <see cref="Show"/>:
/// раздел зовёт его раз в секунду, а не на каждое соединение. Кольцо
/// вместо полосы — по слову владельца 10.10 («правая панель пустоватая,
/// я бы сделал всё равно кольцо»).
/// </remarks>
public sealed class WatchRing : FrameworkElement
{
    /// <summary>Толщина кольца.</summary>
    private const double Thickness = 16;

    /// <summary>Зазор между долями, в градусах: соседние цвета не сливаются.</summary>
    private const double Gap = 2.5;

    private IReadOnlyList<(double Value, Brush Brush)> _parts = [];
    private Brush _empty = Brushes.Gray;
    private readonly Dictionary<Brush, Pen> _pens = [];
    private Brush? _emptyPenFor;
    private Pen? _emptyPen;

    private Pen PenFor(Brush brush)
    {
        if (_pens.TryGetValue(brush, out var pen))
            return pen;

        // Ограничиваем словарь на случай частой смены тем.
        if (_pens.Count > 32)
            _pens.Clear();

        pen = new Pen(brush, Thickness) { StartLineCap = PenLineCap.Flat, EndLineCap = PenLineCap.Flat };
        if (pen.CanFreeze) pen.Freeze();
        _pens[brush] = pen;
        return pen;
    }

    /// <summary>Доли по порядку и кисть пустого кольца.</summary>
    public void Show(IReadOnlyList<(double Value, Brush Brush)> parts, Brush empty)
    {
        if (ReferenceEquals(_empty, empty) && SameParts(_parts, parts))
            return;

        _parts = parts;
        _empty = empty;
        InvalidateVisual();
    }

    private static bool SameParts(
        IReadOnlyList<(double Value, Brush Brush)> a,
        IReadOnlyList<(double Value, Brush Brush)> b)
    {
        if (a.Count != b.Count)
            return false;

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Value != b[i].Value || !ReferenceEquals(a[i].Brush, b[i].Brush))
                return false;
        }

        return true;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        double size = Math.Min(ActualWidth, ActualHeight);

        if (size <= Thickness * 2)
            return;

        var centre = new Point(ActualWidth / 2, ActualHeight / 2);
        double radius = (size - Thickness) / 2;

        if (!ReferenceEquals(_emptyPenFor, _empty) || _emptyPen is null)
        {
            _emptyPenFor = _empty;
            _emptyPen = new Pen(_empty, Thickness);
            if (_emptyPen.CanFreeze) _emptyPen.Freeze();
        }

        drawingContext.DrawEllipse(null, _emptyPen, centre, radius, radius);

        double total = 0;
        int shown = 0;
        for (int i = 0; i < _parts.Count; i++)
        {
            if (_parts[i].Value > 0)
            {
                total += _parts[i].Value;
                shown++;
            }
        }

        if (total <= 0)
            return;

        double start = -90;

        foreach (var (value, brush) in _parts)
        {
            if (value <= 0)
                continue;

            double sweep = 360 * value / total;
            double gap = shown > 1 ? Math.Min(Gap, sweep / 3) : 0;

            DrawArc(drawingContext, PenFor(brush),
                centre, radius, start + gap / 2, sweep - gap);

            start += sweep;
        }
    }

    private static void DrawArc(DrawingContext context, Pen pen, Point centre, double radius, double from, double sweep)
    {
        if (sweep >= 359.9)
        {
            context.DrawEllipse(null, pen, centre, radius, radius);
            return;
        }

        static Point At(Point c, double r, double degrees)
        {
            double a = degrees * Math.PI / 180;
            return new Point(c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a));
        }

        var geometry = new StreamGeometry();

        using (var g = geometry.Open())
        {
            g.BeginFigure(At(centre, radius, from), isFilled: false, isClosed: false);
            g.ArcTo(At(centre, radius, from + sweep), new Size(radius, radius), 0,
                isLargeArc: sweep > 180, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
        }

        geometry.Freeze();
        context.DrawGeometry(null, pen, geometry);
    }
}

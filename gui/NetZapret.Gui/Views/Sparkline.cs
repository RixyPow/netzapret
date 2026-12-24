using System.Windows;
using System.Windows.Media;

namespace NetZapret.Gui.Views;

/// <summary>
/// Кривая показаний под цифрой замера: как шла скорость, а не только чем кончилась.
/// </summary>
/// <remarks>
/// Макет владельца, 30.09: «графики и блоки хорошо выглядят». Итог «156 Мбит/с»
/// не отличает ровный поток от пилы между 20 и 300 — кривая отличает.
/// Рисуется сама (<see cref="OnRender"/>), без Polyline: точек полсотни,
/// приходят они семь раз в секунду, и пересобирать под них дерево элементов незачем.
/// </remarks>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    /// <summary>
    /// Во сколько раз верх рамки выше наибольшего показания.
    /// </summary>
    /// <remarks>
    /// У скорости — единица: кривая упирается в свой пик. У задержки показания
    /// почти равны, и при единице выходила не кривая, а закрашенная плашка
    /// во всю высоту (снимок 30.09) — ей нужен воздух сверху.
    /// </remarks>
    public double Headroom { get; set; } = 1;

    private IReadOnlyList<double> _values = [];
    private Brush? _cachedFor;
    private Pen? _restPen;
    private Pen? _linePen;
    private Brush? _areaBrush;
    private bool _bakedOpacity;

    private void EnsureBrushes(Brush stroke)
    {
        if (ReferenceEquals(_cachedFor, stroke))
            return;

        _cachedFor = stroke;

        if (stroke is SolidColorBrush solid)
        {
            var c = solid.Color;
            var restBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(c.A * 0.35), c.R, c.G, c.B));
            restBrush.Freeze();

            var areaBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(c.A * 0.16), c.R, c.G, c.B));
            areaBrush.Freeze();

            _restPen = new Pen(restBrush, 1) { DashStyle = new DashStyle([2, 4], 0) };
            _restPen.Freeze();
            _areaBrush = areaBrush;
            _bakedOpacity = true;
        }
        else
        {
            _restPen = new Pen(stroke, 1) { DashStyle = new DashStyle([2, 4], 0) };
            if (_restPen.CanFreeze) _restPen.Freeze();
            _areaBrush = stroke;
            _bakedOpacity = false;
        }

        _linePen = new Pen(stroke, 1.6) { LineJoin = PenLineJoin.Round };
        if (_linePen.CanFreeze) _linePen.Freeze();
    }

    public void Show(IReadOnlyList<double> values)
    {
        _values = values;
        InvalidateVisual();
    }

    /// <summary>
    /// Точки кривой в рамке: слева направо, наибольшее показание — у верхнего края.
    /// </summary>
    /// <remarks>
    /// Меньше двух показаний — пусто: одна точка не кривая.
    /// </remarks>
    public static IReadOnlyList<Point> Points(
        IReadOnlyList<double> values, double width, double height, double headroom = 1)
    {
        var points = new List<Point>(values.Count);
        FillPoints(values, width, height, headroom, points);
        return points;
    }

    private readonly List<Point> _pointBuf = [];

    private static void FillPoints(
        IReadOnlyList<double> values, double width, double height, double headroom, List<Point> destination)
    {
        destination.Clear();

        if (values.Count < 2 || width <= 0 || height <= 0)
            return;

        double max = 0;
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] > max)
                max = values[i];
        }

        double top = max * Math.Max(1, headroom);
        if (destination.Capacity < values.Count)
            destination.Capacity = values.Count;

        for (int i = 0; i < values.Count; i++)
        {
            double share = top > 0 ? Math.Max(0, values[i]) / top : 0;

            // Пиксель сверху и снизу — под толщину линии.
            destination.Add(new Point(width * i / (values.Count - 1), height - 1 - share * (height - 2)));
        }
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Stroke is not { } stroke)
            return;

        EnsureBrushes(stroke);
        FillPoints(_values, ActualWidth, ActualHeight, Headroom, _pointBuf);
        var points = _pointBuf;

        if (points.Count == 0)
        {
            // Замера ещё не было — черта на месте кривой, чтобы блок не зиял.
            if (!_bakedOpacity)
                drawingContext.PushOpacity(0.35);

            drawingContext.DrawLine(_restPen, new Point(0, ActualHeight - 1), new Point(ActualWidth, ActualHeight - 1));

            if (!_bakedOpacity)
                drawingContext.Pop();

            return;
        }

        var line = new StreamGeometry();

        using (var context = line.Open())
        {
            context.BeginFigure(points[0], isFilled: false, isClosed: false);
            for (int i = 1; i < points.Count; i++)
                context.LineTo(points[i], isStroked: true, isSmoothJoin: true);
        }

        line.Freeze();

        var area = new StreamGeometry();

        using (var context = area.Open())
        {
            context.BeginFigure(new Point(points[0].X, ActualHeight), isFilled: true, isClosed: true);
            context.PolyLineTo(points, isStroked: false, isSmoothJoin: false);
            context.LineTo(new Point(points[^1].X, ActualHeight), isStroked: false, isSmoothJoin: false);
        }

        area.Freeze();

        if (!_bakedOpacity)
            drawingContext.PushOpacity(0.16);

        drawingContext.DrawGeometry(_areaBrush, null, area);

        if (!_bakedOpacity)
            drawingContext.Pop();

        drawingContext.DrawGeometry(null, _linePen, line);
    }
}

using System.Windows;
using System.Windows.Media;

namespace NetZapret.Gui;

/// <summary>
/// Анимация карточки состояния «Главной»: волны туннельного эффекта сквозь
/// барьер, «веером» — девять вложенных копий горба (владелец 05.11).
/// </summary>
/// <remarks>
/// <para>
/// Заменила кольцо с шестиугольными волнами и огоньки на линиях (19–22.10):
/// они не говорили ничего, кроме «что-то движется». Здесь движение и есть
/// состояние: сколько волны проходит сквозь барьер (<see cref="TunnelShape"/>),
/// какого она цвета, мерцает ли барьер (запуск), частота и рост волн — от
/// трафика (<see cref="Traffic"/>).
/// </para>
/// <para>
/// Рисуется в <see cref="OnRender"/> ломаными, без эффектов: свечение —
/// широкая бледная линия под верхней, а не DropShadowEffect, — текст
/// «Работает» лежит поверх и под эффектом потерял бы ClearType.
/// </para>
/// <para>
/// Такт — от кадров отрисовки окна (<c>CompositionTarget.Rendering</c>), но кадр
/// волны — не чаще <see cref="MinFrame"/>: на 144 Гц это каждый второй кадр
/// экрана, 72 в секунду, на 60 Гц — каждый. До 05.11 такт шёл анимацией свойства
/// с 30 кадрами в секунду: шаг движения — ровно 33,3 мс на кадр, а сами кадры
/// приходили неровно — стенд волн 05.11 (окно размера карточки, 144 Гц):
/// медиана 32 мс, но 10 % кадров быстрее 20,6 мс и 10 % медленнее 47,6.
/// Одинаковый шаг в неровные моменты глаз видит рывками. Теперь шаг — само время
/// кадра: на «Главной» с настройками владельца 13,9 мс, при пропущенном кадре
/// экрана — 21, и движение от пропуска не дёргается.
/// </para>
/// <para>
/// И прежний такт шёл, пока окно спрятано в трей (до закрытия через минуту):
/// 11–22 % ядра на невидимую волну. Теперь при спрятанном окне её нет,
/// а с 09.11 — и при свёрнутом (<see cref="OnScreen"/>).
/// </para>
/// <para>
/// Кадр за это подешевел: форма горба считается один раз на кадр, а не для
/// каждой из девяти копий, шаг ломаной — 6 точек вместо 3 (отклонение на
/// верхушке горба — треть точки), ровные куски — только концами. Тот же стенд:
/// поток окна 0,33 мс на кадр вместо 2,0; отрисовка — около 4 мс вместо 7.
/// Кадров при этом вдвое больше, и открытая «Главная» стоит дороже: 33–41 % ядра
/// на весь процесс против 26–32 % (замер 05.11, два прогона).
/// Только пока элемент на экране и анимации включены (<see cref="Motion.Enabled"/>);
/// иначе — один неподвижный кадр.
/// </para>
/// </remarks>
public sealed class TunnelWave : FrameworkElement
{
    /// <summary>Кадр волны — не чаще: на 60 Гц ровно 30 кадров/с без джиттера пропусков, на 144 Гц ~36 кадров/с с ровным dt.</summary>
    private static readonly TimeSpan MinFrame = TimeSpan.FromMilliseconds(24);

    /// <summary>Шаг ломаной по горизонтали: на 1000 точек ширины — 167 вершин на линию.</summary>
    private const double Step = 6;

    /// <summary>Копий горба в «веере».</summary>
    private const int Layers = 9;

    /// <summary>Барьер — на этой доле ширины: левее хватает места надписи и разгону волны.</summary>
    private const double BarrierAt = 0.62;

    /// <summary>Откуда (долей ширины) волна в полную силу: левее — надпись «Работает».</summary>
    private const double TextZone = 0.38;

    /// <summary>За сколько секунд стена вырастает из линии при запуске.</summary>
    private const double WallRise = 0.8;

    private readonly List<TunnelShape.Packet> _packets = [];
    private readonly List<Point> _points = new(200);
    private readonly Random _random = new(5);
    private readonly DrawingVisual _visual = new();

    // Буферы точек и предвычисленного затухания переиспользуются между кадрами,
    // чтобы анимация не создавала массивы, List<Point> и тысячи вызовов Fade в секунду.
    private double[] _xs = [];
    private double[] _fade = [];
    private double[] _hump = [];
    private double[] _echoY = [];
    private double _sampledWidth = -1;

    /// <summary>Время кадра отрисовки, на котором волна рисовалась последний раз; <c>null</c> — ещё ни разу.</summary>
    private TimeSpan? _drawnAt;

    private double _time;
    private double _spawn;
    private double _pass;
    private double _passTarget;
    private double _traffic = 0.4;

    /// <summary>Сколько стены видно, 0–1: в покое её нет, при запуске растёт.</summary>
    private double _wallShown;

    /// <summary>Состояние уже показывалось: первое — без роста стены.</summary>
    private bool _known;

    private bool _want;
    private bool _moving;
    private bool _flicker;
    private bool _broken;
    private bool _idle = true;

    private Color _colour = Colors.Gray;
    private Color _wallColour = Colors.Gray;
    private (Color Colour, Color Wall, double Pass, bool Idle, bool Flicker, bool Broken, bool Motion)? _staticDrawn;
    private Pen[] _layers = [];
    private Pen? _glow;
    private Pen? _echo;
    private Pen? _wall;
    private Brush? _wallFill;

    public TunnelWave()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
        AddVisualChild(_visual);

        // Окно спрятано в трей или свёрнуто — кадры отрисовки ему ни к чему.
        // До 09.11 смотрели только IsVisible, а у свёрнутого окна он true:
        // волна шла полным ходом (OnScreen).
        OnScreen.Watch(this, seen =>
        {
            _seen = seen;
            Move(_want && seen && Motion.Enabled, keepWish: true);
        });

        Loaded += (_, _) => Motion.Changed += OnMotionChanged;
        Unloaded += (_, _) => Motion.Changed -= OnMotionChanged;
    }

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) =>
        index == 0 ? _visual : throw new ArgumentOutOfRangeException(nameof(index));

    private void OnMotionChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        bool move = !_idle && Motion.Enabled;
        _want = move;
        Move(move && _seen);

        if (!_moving)
        {
            _pass = _passTarget;
            _wallShown = _idle ? 0 : 1;
            _staticDrawn = null;
            if (_packets.Count == 0)
                Seed();
            DrawFrame();
        }
    }

    /// <summary>Элемент на экране: в окне, окно показано и не свёрнуто (<see cref="OnScreen"/>).</summary>
    private bool _seen;

    /// <summary>Сила трафика 0–1: частота, рост и скорость волн.</summary>
    public double Traffic
    {
        get => _traffic;
        set => _traffic = Math.Clamp(value, 0, 1);
    }

    /// <summary>Состояние волны.</summary>
    /// <param name="colour">Цвет состояния — тот же, что у точки внизу «Главной».</param>
    /// <param name="wall">Цвет барьера в покое (приглушённый текст темы).</param>
    /// <param name="pass">Доля, проходящая сквозь барьер, 0–1.</param>
    /// <param name="idle">Движки стоят: ровная линия, без волн и без барьера.</param>
    /// <param name="flicker">Запуск: барьер мерцает, проход то больше, то меньше.</param>
    /// <param name="broken">Движок упал: барьер цветом состояния, волны медленные.</param>
    public void Show(Color colour, Color wall, double pass, bool idle, bool flicker, bool broken)
    {
        if (colour != _colour || wall != _wallColour || _layers.Length == 0 || broken != _broken)
        {
            _colour = colour;
            _wallColour = wall;
            _broken = broken;
            BuildPens();
        }

        _passTarget = pass;
        _flicker = flicker;

        if (idle != _idle)
        {
            _idle = idle;
            _packets.Clear();
        }

        // Стена — только у работающего обхода: одна у ровной линии «Остановлено»
        // она стояла посреди карточки ни к чему (снимок владельца 05.11). Растёт
        // из линии, когда обход запускают. Первое состояние раздела — сразу как
        // есть: «Главная» пересоздаётся при каждом возврате, и стена росла бы
        // всякий раз, будто движки только что подняли.
        if (!_known || idle || !Motion.Enabled)
            _wallShown = idle ? 0 : 1;

        _known = true;

        // Неподвижный кадр — с готовым проходом, а не с тем, что был до смены.
        if (!Motion.Enabled || idle)
            _pass = pass;

        bool move = !idle && Motion.Enabled;
        _want = move;
        Move(move && _seen);

        if (!_moving)
        {
            var state = (colour, wall, pass, idle, flicker, broken, Motion.Enabled);
            if (_staticDrawn != state || (!idle && _packets.Count == 0))
            {
                _staticDrawn = state;
                Seed();
                DrawFrame();
            }
        }
        else
        {
            _staticDrawn = null;
        }
    }

    private void BuildPens()
    {
        _layers = new Pen[Layers];

        for (int i = 1; i <= Layers; i++)
        {
            double alpha = i == Layers ? 0.95 : 0.10 + 0.075 * i;
            // Нижние восемь копий толщиной 1 пт: при шаге 6 пт срез Bevel визуально
            // не отличается от Round, но убирает сотни круглых стыков на кадр в wpfgfx.
            _layers[i - 1] = Frozen(new Pen(Brush(_colour, alpha), i == Layers ? 1.7 : 1)
            {
                LineJoin = i == Layers ? PenLineJoin.Round : PenLineJoin.Bevel,
            });
        }

        _glow = Frozen(new Pen(Brush(_colour, 0.10), 8) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        _echo = Frozen(new Pen(Brush(_colour, 0.40), 1.1) { DashStyle = new DashStyle([3, 5], 0) });

        var wall = _broken ? _colour : _wallColour;
        _wall = Frozen(new Pen(Brush(wall, 0.55), 1.2));
        _wallFill = Brush(wall, _broken ? 0.30 : 0.14);
    }

    /// <summary>
    /// Два пакета на карточке сразу: один подходит к барьеру, другой проходит сквозь.
    /// </summary>
    /// <remarks>
    /// Неподвижный кадр (анимации выключены) — это они. И с них же начинается
    /// движение: первый пакет, выпущенный с левого края, доходит до барьера
    /// секунды за четыре, и всё это время карточка стояла бы пустой линией —
    /// так же, как «Остановлено» (снимок 05.11).
    /// </remarks>
    private void Seed()
    {
        _packets.Clear();

        double w = ActualWidth, h = ActualHeight;

        if (_idle || w <= 0 || h <= 0)
            return;

        double barrier = w * BarrierAt;
        _packets.Add(Packet(barrier - w * 0.17, w, h));
        _packets.Add(Packet(barrier + 8, w, h) with { Height = Rise(h) * 0.8 });
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);

        if (!_moving || _packets.Count == 0)
            Seed();

        DrawFrame();
    }

    /// <summary>Высота горба: от трафика, верхушка — чуть ниже надписи над волной.</summary>
    private double Rise(double h) => h * (0.20 + 0.12 * _traffic);

    private TunnelShape.Packet Packet(double x, double w, double h)
    {
        bool calm = _broken;
        double speed = w * (calm ? 0.06 : 0.10 + 0.10 * _traffic) * (0.9 + 0.2 * _random.NextDouble());
        double spread = 30 + 12 * _random.NextDouble();

        return new TunnelShape.Packet(x, Rise(h) * (calm ? 0.7 : 1), spread, speed);
    }

    // --- Такт ---------------------------------------------------------------------

    private void Move(bool on, bool keepWish = false)
    {
        if (!keepWish && !on)
            _want = false;

        if (on == _moving)
            return;

        _moving = on;

        if (!on)
        {
            CompositionTarget.Rendering -= OnFrame;
            return;
        }

        if (_packets.Count == 0)
            Seed();

        _drawnAt = null;
        CompositionTarget.Rendering += OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        if (!_moving || e is not RenderingEventArgs frame)
            return;

        // Время кадра, а не часы: по нему кадр и покажется. Кадр, вышедший раньше
        // срока, пропускается — на 144 Гц так рисуется каждый второй.
        var at = frame.RenderingTime;

        if (_drawnAt is { } drawn && at - drawn < MinFrame)
            return;

        double dt = _drawnAt is { } last ? Math.Clamp((at - last).TotalSeconds, 0, 0.1) : 0;
        _drawnAt = at;
        double scaledDt = dt * Motion.Speed;
        _time += scaledDt;

        Advance(scaledDt);
        DrawFrame();
    }

    private void Advance(double dt)
    {
        double w = ActualWidth, h = ActualHeight;

        if (w <= 0 || h <= 0)
            return;

        // Запуск: проход дышит, а не стоит на одном — барьер ещё не «пробит».
        double target = _flicker ? _passTarget * (0.5 + 0.5 * Math.Sin(_time * 2.5)) : _passTarget;
        _pass += (target - _pass) * Math.Min(1, dt * 3);

        if (!_idle && _wallShown < 1)
            _wallShown = Math.Min(1, _wallShown + dt / WallRise);

        for (int i = 0; i < _packets.Count; i++)
            _packets[i] = _packets[i] with { X = _packets[i].X + _packets[i].Speed * dt };

        double barrier = w * BarrierAt;
        for (int i = _packets.Count - 1; i >= 0; i--)
        {
            if (TunnelShape.Gone(_packets[i], barrier, w))
                _packets.RemoveAt(i);
        }

        _spawn -= dt;

        if (_spawn > 0)
            return;

        _spawn = _broken ? 3.2 : Math.Max(0.9, 2.6 - 1.7 * _traffic);

        var packet = Packet(0, w, h);
        _packets.Add(packet with { X = -packet.Spread * 3 });
    }

    // --- Рисование ----------------------------------------------------------------

    /// <summary>
    /// Рисует кадр прямо в дочерний <see cref="DrawingVisual"/> вместо <c>InvalidateVisual()</c>:
    /// канал отрисовки MIL обновляется без захода в <c>ContextLayoutManager</c>, поэтому волна
    /// не поднимает глобальный <c>LayoutUpdated</c> (и не будит карточки <see cref="Glass"/>) 36 раз/с.
    /// </summary>
    private void DrawFrame()
    {
        using var dc = _visual.RenderOpen();
        RenderFrame(dc);
    }

    internal void RenderFrame(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;

        if (w <= 0 || h <= 0 || _layers.Length == 0)
            return;

        double barrier = w * BarrierAt;
        double baseline = h * 0.70;
        double lane = baseline + h * 0.13;

        EnsureBuffers(w);
        var xs = _xs;
        var fade = _fade;
        int n = xs.Length;

        if (!_idle)
        {
            Array.Clear(_echoY, 0, n);
            bool anyEcho = false;
            double echoFactor = (1 - _pass) * 0.55;

            if (echoFactor > 0.0005 && _packets.Count > 0)
            {
                int barrierIdx = Math.Min(n - 1, (int)(barrier / Step));

                for (int p = 0; p < _packets.Count; p++)
                {
                    var packet = _packets[p];
                    if (packet.X < barrier - packet.Spread * 2.5)
                        continue;

                    double center = 2 * barrier - packet.X;
                    double reach = packet.Spread * 3.5;
                    int from = Math.Max(0, (int)((center - reach) / Step));
                    int to = Math.Min(barrierIdx, (int)((center + reach) / Step) + 1);
                    double invSpread = 1.0 / packet.Spread;
                    double scaleH = packet.Height * echoFactor;

                    for (int i = from; i <= to; i++)
                    {
                        if (xs[i] >= barrier)
                            break;

                        double u = (xs[i] - center) * invSpread;
                        double v = scaleH * Math.Exp(-u * u);
                        if (v > 0.001)
                        {
                            _echoY[i] += v;
                            anyEcho = true;
                        }
                    }
                }
            }

            if (anyEcho)
            {
                for (int i = 0; i < n; i++)
                    _echoY[i] *= fade[i];

                dc.DrawGeometry(null, _echo, Line(xs, lane, _echoY, 1, smooth: false));
            }
            else
            {
                dc.DrawLine(_echo, new Point(xs[0], lane), new Point(xs[n - 1], lane));
            }
        }

        // В покое волн нет — одна прямая линия без выделения StreamGeometry.
        if (_idle)
        {
            dc.DrawLine(_layers[0], new Point(0, baseline), new Point(w, baseline));
            return;
        }

        // Форма горба одна на все копии — копия отличается только ростом.
        Array.Clear(_hump, 0, n);
        double maxHump = 0;
        int firstActive = n;
        int lastActive = -1;

        if (_packets.Count > 0)
        {
            for (int p = 0; p < _packets.Count; p++)
            {
                var packet = _packets[p];
                double reach = packet.Spread * 3.5;
                int from = Math.Max(0, (int)((packet.X - reach) / Step));
                int to = Math.Min(n - 1, (int)((packet.X + reach) / Step) + 1);
                double invSpread = 1.0 / packet.Spread;

                for (int i = from; i <= to; i++)
                {
                    double u = (xs[i] - packet.X) * invSpread;
                    double factor = xs[i] < barrier ? 1.0 : _pass;
                    _hump[i] += packet.Height * Math.Exp(-u * u) * factor;
                }
            }

            for (int i = 0; i < n; i++)
            {
                double v = _hump[i] * fade[i];
                _hump[i] = v;
                if (v > 0.02)
                {
                    if (v > maxHump)
                        maxHump = v;
                    if (i < firstActive)
                        firstActive = i;
                    lastActive = i;
                }
            }
        }

        if (maxHump < 0.05 || lastActive < firstActive)
        {
            var start = new Point(xs[0], baseline);
            var end = new Point(xs[n - 1], baseline);
            dc.DrawLine(_glow, start, end);
            dc.DrawLine(_layers[Layers - 1], start, end);
        }
        else
        {
            // Нижние 8 тонких слоёв рисуем только на участке самого горба и с шагом вдвое реже:
            // плоскую базу целиком покрывает верхняя линия (1.7 пт, alpha 0.95), а 1 пт веер
            // с шагом 12 пт визуально неотличим при вдвое меньшем числе вершин и байт в wpfgfx.
            int fanFrom = Math.Max(0, firstActive - 1);
            int fanTo = Math.Min(n - 1, lastActive + 1);

            for (int i = 1; i < Layers; i++)
            {
                double scale = (double)i / Layers;
                if (maxHump * scale < 0.35)
                    continue;

                dc.DrawGeometry(null, _layers[i - 1], LineSlice(xs, baseline, _hump, scale, fanFrom, fanTo, stride: 2, smooth: false));
            }

            var topLine = Line(xs, baseline, _hump, 1.0, smooth: true);
            dc.DrawGeometry(null, _glow, topLine);
            dc.DrawGeometry(null, _layers[Layers - 1], topLine);
        }

        if (_wallShown <= 0)
            return;

        // Растёт из линии вверх и вниз разом, с замедлением к концу, и проявляется.
        double rise = 1 - Math.Pow(1 - _wallShown, 3);
        double top = baseline - (baseline - h * 0.12) * rise;
        double bottom = baseline + (h * 0.90 - baseline) * rise;
        double opacity = rise * (_flicker && _moving ? 0.45 + 0.4 * Math.Sin(_time * 5) : 1);
        var wallRect = new Rect(barrier - 3, top, 6, Math.Max(bottom - top, 1));

        // В устоявшемся режиме opacity == 1 — пропускаем лишний слой PushOpacity.
        if (opacity < 0.999)
        {
            dc.PushOpacity(opacity);
            dc.DrawRoundedRectangle(_wallFill, _wall, wallRect, 3, 3);
            dc.Pop();
        }
        else
        {
            dc.DrawRoundedRectangle(_wallFill, _wall, wallRect, 3, 3);
        }
    }

    /// <summary>Точки ломаной по горизонтали: через <see cref="Step"/>, последняя — у правого края.</summary>
    private void EnsureBuffers(double width)
    {
        if (_sampledWidth == width && _xs.Length > 0)
            return;

        int count = (int)Math.Ceiling(width / Step) + 1;

        if (_xs.Length != count)
        {
            _xs = new double[count];
            _fade = new double[count];
            _hump = new double[count];
            _echoY = new double[count];
        }

        for (int i = 0; i < count; i++)
        {
            double x = Math.Min(i * Step, width);
            _xs[i] = x;
            _fade[i] = TunnelShape.Fade(x, width, TextZone);
        }

        _sampledWidth = width;
    }

    /// <summary>
    /// Ломаная на высоте <paramref name="baseline"/>, поднятая на <paramref name="rise"/>
    /// с ростом <paramref name="scale"/>.
    /// </summary>
    /// <remarks>
    /// Ровный кусок — только концами: точки посреди прямой ничего не рисуют, а
    /// отрисовке стоят столько же, сколько точки горба.
    /// </remarks>
    private StreamGeometry Line(double[] xs, double baseline, double[] rise, double scale, bool smooth)
    {
        const double Flat = 0.02;
        var geometry = new StreamGeometry();
        var points = _points;
        points.Clear();

        for (int i = 1; i < xs.Length; i++)
        {
            bool flat = i < xs.Length - 1
                && Math.Abs(rise[i - 1] * scale) < Flat
                && Math.Abs(rise[i] * scale) < Flat
                && Math.Abs(rise[i + 1] * scale) < Flat;

            if (!flat)
                points.Add(new Point(xs[i], baseline - rise[i] * scale));
        }

        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(xs[0], baseline - rise[0] * scale), false, false);
            context.PolyLineTo(points, isStroked: true, isSmoothJoin: smooth);
        }

        geometry.Freeze();
        return geometry;
    }

    /// <summary>Ломаная только по активному участку горба (для нижних 1 пт слоёв веера).</summary>
    private StreamGeometry LineSlice(
        double[] xs, double baseline, double[] rise, double scale, int from, int to, int stride, bool smooth)
    {
        const double Flat = 0.02;
        var geometry = new StreamGeometry();
        var points = _points;
        points.Clear();

        for (int i = from + stride; i < to; i += stride)
        {
            if (Math.Abs(rise[i] * scale) >= Flat || Math.Abs(rise[Math.Max(from, i - stride)] * scale) >= Flat)
                points.Add(new Point(xs[i], baseline - rise[i] * scale));
        }

        points.Add(new Point(xs[to], baseline - rise[to] * scale));

        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(xs[from], baseline - rise[from] * scale), false, false);
            context.PolyLineTo(points, isStroked: true, isSmoothJoin: smooth);
        }

        geometry.Freeze();
        return geometry;
    }

    private static SolidColorBrush Brush(Color colour, double alpha) =>
        Frozen(new SolidColorBrush(Color.FromArgb((byte)Math.Round(alpha * 255), colour.R, colour.G, colour.B)));

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Avalonia.Threading;
using NetZapret.App.Theme;
using SkiaSharp;

namespace NetZapret.App.Controls;

/// <summary>
/// Skia-фон карточки состояния на «Главной» (по мотивам <c>probe/avalonia-home/RouteSkia.cs</c>):
/// при запущенных движках рисует плавные линии и бегущие импульсы в потоке композитора (30 кадр/с),
/// а в простое (<see cref="IsActive"/> = <c>false</c>) рисует статичные приглушённые линии
/// без фоновой нагрузки на процессор.
/// </summary>
public sealed class TunnelWaveControl : Control
{
    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<TunnelWaveControl, bool>(nameof(IsActive));

    public static readonly StyledProperty<Color> ActiveColorProperty =
        AvaloniaProperty.Register<TunnelWaveControl, Color>(nameof(ActiveColor), Color.Parse("#FF3FB950"));

    public static readonly StyledProperty<Color> IdleColorProperty =
        AvaloniaProperty.Register<TunnelWaveControl, Color>(nameof(IdleColor), Color.Parse("#FF6E7681"));

    private CompositionCustomVisual? _visual;

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public Color ActiveColor
    {
        get => GetValue(ActiveColorProperty);
        set => SetValue(ActiveColorProperty, value);
    }

    public Color IdleColor
    {
        get => GetValue(IdleColorProperty);
        set => SetValue(IdleColorProperty, value);
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);

        SyncColorsFromTheme(AppTheme.Current);
        AppTheme.Changed += OnThemeChanged;

        if (ElementComposition.GetElementVisual(this)?.Compositor is { } compositor)
        {
            _visual = compositor.CreateCustomVisual(new TunnelWaveHandler());
            ElementComposition.SetElementChildVisual(this, _visual);
            PushState();
        }
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        AppTheme.Changed -= OnThemeChanged;

        if (_visual is not null)
        {
            // Останавливаем цикл кадров в потоке композитора сразу при выгрузке элемента.
            _visual.SendHandlerMessage(new WaveFrame(0, 0, false, ActiveColor, IdleColor));
            ElementComposition.SetElementChildVisual(this, null);
            _visual = null;
        }

        base.OnUnloaded(e);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        PushState();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsActiveProperty
            || change.Property == ActiveColorProperty
            || change.Property == IdleColorProperty)
        {
            PushState();
        }
    }

    private void OnThemeChanged(ThemeChoice choice)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnThemeChanged(choice));
            return;
        }

        SyncColorsFromTheme(choice);
        PushState();
    }

    private void SyncColorsFromTheme(ThemeChoice choice)
    {
        ActiveColor = choice.AccentColor;
        IdleColor = AppTheme.ToAvaloniaColor(choice.Theme[NetZapret.Core.Themes.ThemeSlots.Faint]);
    }

    private void PushState()
    {
        if (_visual is null)
            return;

        _visual.Size = new Vector(Bounds.Width, Bounds.Height);
        _visual.SendHandlerMessage(new WaveFrame(Bounds.Width, Bounds.Height, IsActive, ActiveColor, IdleColor));
    }

    private sealed record WaveFrame(double Width, double Height, bool IsActive, Color ActiveColor, Color IdleColor);

    private sealed class TunnelWaveHandler : CompositionCustomVisualHandler
    {
        private static readonly TimeSpan FrameStep = TimeSpan.FromMilliseconds(1000.0 / 30.0 - 1.0);
        private static readonly (double Pace, double Delay)[] CometRuns =
            [(1.0, 0.0), (0.9, 2.4), (1.15, 4.8), (0.95, 1.3), (1.1, 3.7)];

        private WaveFrame _frame = new(0, 0, false, Color.Parse("#FF3FB950"), Color.Parse("#FF6E7681"));
        private TimeSpan _lastFrame;
        private TimeSpan? _startedAt;
        private double _time;

        public override void OnMessage(object message)
        {
            if (message is not WaveFrame next)
                return;

            bool wasActive = _frame.IsActive;
            _frame = next;

            // Запускаем цикл кадров композитора только при активных движках.
            // Когда IsActive == false, перерисовываем статичный кадр один раз и не будим таймер.
            if (next.IsActive && !wasActive)
            {
                _startedAt = CompositionNow - TimeSpan.FromSeconds(_time);
                RegisterForNextAnimationFrameUpdate();
            }

            Invalidate();
        }

        public override void OnAnimationFrameUpdate()
        {
            if (!_frame.IsActive)
                return;

            var now = CompositionNow;
            if (now - _lastFrame >= FrameStep)
            {
                _lastFrame = now;
                _startedAt ??= now;
                _time = (now - _startedAt.Value).TotalSeconds;
                Invalidate();
            }

            RegisterForNextAnimationFrameUpdate();
        }

        public override void OnRender(ImmediateDrawingContext context)
        {
            if (_frame.Width <= 4 || _frame.Height <= 4)
                return;

            // В headless-режиме (UseHeadlessDrawing = true) Skia-лизинга нет — выходим без исключений.
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } skia)
                return;

            using var lease = skia.Lease();
            DrawWaves(lease.SkCanvas, _frame, _frame.IsActive ? _time : 0.0);
        }

        private static void DrawWaves(SKCanvas canvas, WaveFrame frame, double time)
        {
            float w = (float)frame.Width;
            float h = (float)frame.Height;
            var color = frame.IsActive ? frame.ActiveColor : frame.IdleColor;
            float baseOpacity = frame.IsActive ? 1.0f : 0.45f;

            canvas.Save();
            canvas.ClipRoundRect(new SKRoundRect(new SKRect(0, 0, w, h), 13, 13), antialias: true);
            canvas.SaveLayer();

            double S(double period, double phase) => Math.Sin(2 * Math.PI * time / period + phase);
            double X(double u) => w * (0.24 + u * 0.52);
            static SKPoint P(double x, double y) => new((float)x, (float)y);

            double left = -36;
            double right = w + 36;
            double top1 = h * 0.22;
            double top2 = h * 0.36;
            double mid = h * 0.5;
            double bot2 = h * 0.64;
            double bot1 = h * 0.78;

            var fork = P(X(0.35 + 0.05 * S(17, 2.2)), mid + h * 0.05 * S(11, 1.1));

            var tracks = new (SKPath Path, float Strength, bool Dashed)[]
            {
                (Trace([P(left, top1), P(X(0.05 + 0.06 * S(13, 0.0)), top1), P(X(0.95 + 0.06 * S(17, 1.3)), bot2), P(right, bot2)]), 0.38f, false),
                (Trace([P(left, bot1), P(X(0.05 + 0.06 * S(15, 2.1)), bot1), P(X(0.95 + 0.06 * S(11, 0.4)), top2), P(right, top2)]), 0.38f, false),
                (Trace([P(left, top2), P(X(0.3 + 0.07 * S(14, 2.5)), h * (0.44 + 0.07 * S(12, 0.9))), P(X(0.75 + 0.05 * S(16, 1.7)), top1), P(right, top1)]), 0.26f, false),
                (Trace([P(left, bot2), P(X(0.65 + 0.07 * S(13, 4.2)), h * (0.56 - 0.07 * S(15, 2.8))), P(X(0.95 + 0.05 * S(12, 5.1)), bot1), P(right, bot1)]), 0.30f, true),
                (Trace([P(left, mid), fork, P(X(0.95), h * (0.34 + 0.05 * S(14, 0.2))), P(right, h * 0.34)]), 0.32f, false),
            };

            try
            {
                using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.25f };
                using var dash = SKPathEffect.CreateDash([4f, 4f], 0);

                foreach (var (path, strength, dashed) in tracks)
                {
                    stroke.Color = Fade(color, strength * baseOpacity);
                    stroke.PathEffect = dashed ? dash : null;
                    canvas.DrawPath(path, stroke);
                }

                using var dot = new SKPaint { IsAntialias = true, Color = Fade(color, 0.72f * baseOpacity) };
                canvas.DrawCircle(fork, 2.6f, dot);

                if (frame.IsActive)
                    DrawComets(canvas, tracks, color, time);

                // Плавное затухание по краям, чтобы текст слева и кнопки справа всегда легко читались.
                using var maskShader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0),
                    new SKPoint(w, 0),
                    [SKColors.Transparent, SKColors.Black, SKColors.Black, SKColors.Transparent],
                    [0.02f, 0.28f, 0.72f, 0.98f],
                    SKShaderTileMode.Clamp);
                using var mask = new SKPaint { BlendMode = SKBlendMode.DstIn, Shader = maskShader };
                canvas.DrawRect(0, 0, w, h, mask);
            }
            finally
            {
                foreach (var (path, _, _) in tracks)
                    path.Dispose();
            }

            canvas.Restore();
            canvas.Restore();
        }

        private static void DrawComets(
            SKCanvas canvas,
            (SKPath Path, float Strength, bool Dashed)[] tracks,
            Color color,
            double time)
        {
            const float tailLength = 28f;
            const double speed = 95.0;

            using var tailShader = SKShader.CreateLinearGradient(
                new SKPoint(-tailLength, 0),
                new SKPoint(0, 0),
                [Fade(color, 0), Fade(color, 0.8)],
                (float[]?)null,
                SKShaderTileMode.Clamp);
            using var haloShader = SKShader.CreateRadialGradient(
                new SKPoint(0, 0),
                5.5f,
                [Fade(color, 0.42), Fade(color, 0)],
                (float[]?)null,
                SKShaderTileMode.Clamp);

            using var tail = new SKPaint { IsAntialias = true, Shader = tailShader };
            using var halo = new SKPaint { IsAntialias = true, Shader = haloShader };
            using var head = new SKPaint { IsAntialias = true, Color = Fade(color, 0.95) };

            for (int i = 0; i < tracks.Length; i++)
            {
                var (pace, delay) = CometRuns[i % CometRuns.Length];
                double run = time - delay;
                if (run < 0)
                    continue;

                using var measure = new SKPathMeasure(tracks[i].Path, false);
                float length = measure.Length;
                if (length <= 1)
                    continue;

                double lap = length / (speed * pace);
                double progress = run / lap;
                progress -= Math.Floor(progress);

                if (!measure.GetPositionAndTangent((float)(progress * length), out var point, out var tangent))
                    continue;

                canvas.Save();
                canvas.Translate(point);
                canvas.RotateRadians(MathF.Atan2(tangent.Y, tangent.X));
                canvas.DrawRoundRect(new SKRect(-tailLength, -0.8f, 0, 0.8f), 0.8f, 0.8f, tail);
                canvas.DrawCircle(0, 0, 5.5f, halo);
                canvas.DrawCircle(0, 0, 1.7f, head);
                canvas.Restore();
            }
        }

        private static SKPath Trace(IReadOnlyList<SKPoint> points)
        {
            var path = new SKPath();
            path.MoveTo(points[0]);

            for (int i = 1; i < points.Count; i++)
            {
                var from = points[i - 1];
                var to = points[i];
                float half = (to.X - from.X) * 0.5f;
                path.CubicTo(from.X + half, from.Y, to.X - half, to.Y, to.X, to.Y);
            }

            return path;
        }

        private static SKColor Fade(Color color, double opacity) =>
            new(color.R, color.G, color.B, (byte)Math.Round(Math.Clamp(opacity, 0, 1) * 255));
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetZapret.Proxy;

namespace NetZapret.Gui.Views;

/// <summary>
/// Полоса стадий прохождения соединения: DNS → TCP → TLS → Данные → HTTP
/// (плюс боковые пробы Порт 80 и QUIC).
/// </summary>
/// <remarks>
/// Используется и в панели имени «Проверки блокировок», и в «Сайт не открывается?»
/// (<see cref="FixProgress"/>), чтобы в обоих местах ступень отказа читалась с одного взгляда.
/// </remarks>
public partial class StageChain : UserControl
{
    public static readonly DependencyProperty ReportProperty = DependencyProperty.Register(
        nameof(Report),
        typeof(TargetReport),
        typeof(StageChain),
        new PropertyMetadata(null, OnReportChanged));

    public static readonly DependencyProperty DnsInfoProperty = DependencyProperty.Register(
        nameof(DnsInfo),
        typeof(DnsResolutionInfo),
        typeof(StageChain),
        new PropertyMetadata(null, OnReportChanged));

    public StageChain()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>Отчёт проверки; <c>null</c> прячет полосу.</summary>
    public TargetReport? Report
    {
        get => (TargetReport?)GetValue(ReportProperty);
        set => SetValue(ReportProperty, value);
    }

    /// <summary>Сведения о пути DNS для обогащения чипа DNS; <c>null</c> — без уточнения резолвера.</summary>
    public DnsResolutionInfo? DnsInfo
    {
        get => (DnsResolutionInfo?)GetValue(DnsInfoProperty);
        set => SetValue(DnsInfoProperty, value);
    }

    private static void OnReportChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StageChain)d).Rebuild();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Themes.Changed -= OnThemeChanged;
        Themes.Changed += OnThemeChanged;
        Rebuild();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        Themes.Changed -= OnThemeChanged;

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        Rebuild();
    }

    private void Rebuild()
    {
        if (Report is not { } report)
        {
            MainChain.ItemsSource = null;
            SideChain.ItemsSource = null;
            SideChain.Visibility = Visibility.Collapsed;
            Visibility = Visibility.Collapsed;
            return;
        }

        var stages = ProbeChain.Of(report, DnsInfo);
        var main = new List<StageChip>(5);
        var side = new List<StageChip>(2);

        foreach (var stage in stages)
        {
            if (stage.Side)
                side.Add(Chip(stage, arrow: false));
            else
                main.Add(Chip(stage, arrow: main.Count > 0));
        }

        MainChain.ItemsSource = main;
        SideChain.ItemsSource = side;
        SideChain.Visibility = side.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Visibility = Visibility.Visible;
    }

    private StageChip Chip(ProbeStage stage, bool arrow)
    {
        var (glyph, glyphInk, background, border, nameInk, shortInk) = stage.Tone switch
        {
            StageTone.Ok => (
                Glyphs.Ok,
                Brush("Accent"),
                Brush("Raised"),
                Brush("Border"),
                Brush("Text"),
                Brush("Muted")),

            StageTone.Warn => (
                Glyphs.Warn,
                Brush("Warn"),
                Tint(Brush("Warn")),
                Brush("Warn"),
                Brush("Text"),
                Brush("Warn")),

            StageTone.Bad => (
                Glyphs.Bad,
                Brush("Danger"),
                Tint(Brush("Danger")),
                Brush("Danger"),
                Brush("Text"),
                Brush("Danger")),

            _ => (
                string.Empty,
                Brush("Faint"),
                Brushes.Transparent,
                Brush("Border"),
                Brush("Faint"),
                Brush("Faint")),
        };

        return new StageChip
        {
            Name = stage.Name,
            Short = stage.Short,
            ShortShown = stage.Short.Length > 0 ? Visibility.Visible : Visibility.Collapsed,
            Tip = $"{stage.Name}: {stage.Detail}",
            ArrowShown = arrow ? Visibility.Visible : Visibility.Collapsed,
            Glyph = glyph,
            GlyphShown = glyph.Length > 0 ? Visibility.Visible : Visibility.Collapsed,
            GlyphInk = glyphInk,
            Background = background,
            Border = border,
            NameInk = nameInk,
            ShortInk = shortInk,
        };
    }

    private Brush Brush(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Color, Brush> TintCache = new();

    /// <summary>Мягкая подложка (14 % цвета ступени) — потокобезопасный замороженный кэш по цвету.</summary>
    private static Brush Tint(Brush ink)
    {
        var color = ink is SolidColorBrush solid ? solid.Color : Colors.Gray;
        if (TintCache.TryGetValue(color, out var cached))
            return cached;

        if (TintCache.Count >= 32)
            TintCache.Clear();

        var brush = new SolidColorBrush(Color.FromArgb(36, color.R, color.G, color.B));
        brush.Freeze();
        return TintCache.GetOrAdd(color, brush);
    }

    private static class Glyphs
    {
        public const string Ok = "\uE73E";
        public const string Warn = "\uE7BA";
        public const string Bad = "\uE711";
    }
}

/// <summary>Один элемент полосы <see cref="StageChain"/> для привязки с <c>Mode=OneTime</c>.</summary>
public sealed class StageChip
{
    public required string Name { get; init; }

    public required string Short { get; init; }

    public required Visibility ShortShown { get; init; }

    public required string Tip { get; init; }

    public required Visibility ArrowShown { get; init; }

    public required string Glyph { get; init; }

    public required Visibility GlyphShown { get; init; }

    public required Brush GlyphInk { get; init; }

    public required Brush Background { get; init; }

    public required Brush Border { get; init; }

    public required Brush NameInk { get; init; }

    public required Brush ShortInk { get; init; }
}

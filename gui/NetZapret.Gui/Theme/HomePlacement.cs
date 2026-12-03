using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using NetZapret.Core.Themes;

namespace NetZapret.Gui;

/// <summary>
/// Картинка темы на «Главной», уложенная руками на миниатюре в редакторе тем.
/// </summary>
/// <remarks>
/// Владелец 15.10: «сделай миниатюру главной и дай возможность разместить там
/// фон, всё остальное заливается градиентом». Середина и высота — доли
/// страницы (<see cref="SideArtLayout.Place"/>); что картинка не закрывает —
/// градиент (<see cref="Ground"/>), край картинки в него растворяется
/// (<see cref="Feather"/>). Одно и то же рисует «Главная» и миниатюра.
/// </remarks>
public sealed record HomePlacement(double X, double Y, double Size)
{
    /// <summary>Ключ ресурса темы с местом картинки.</summary>
    public const string Key = "HomePlacement";

    /// <summary>Ключ ресурса темы с градиентом под картинкой.</summary>
    public const string GroundKey = "HomeGround";

    /// <summary>Доля края картинки, растворяемая в градиент, — с каждой стороны.</summary>
    private const double Edge = 0.1;

    /// <summary>Предвычисленная маска прозрачности 128×128 (Edge со всех сторон) — без живого VisualBrush.</summary>
    private static readonly BitmapSource FeatherMask = BuildFeatherMask();

    private static BitmapSource BuildFeatherMask()
    {
        const int Size = 128;
        var bitmap = new WriteableBitmap(Size, Size, 96, 96, PixelFormats.Bgra32, null);
        var pixels = new byte[Size * Size * 4];

        static double Ramp(double t) => Math.Clamp(Math.Min(t, 1 - t) / Edge, 0, 1);

        for (int y = 0; y < Size; y++)
        {
            double ry = Ramp((y + 0.5) / Size);
            int row = y * Size * 4;

            for (int x = 0; x < Size; x++)
            {
                double rx = Ramp((x + 0.5) / Size);
                byte alpha = (byte)Math.Round(rx * ry * 255);
                pixels[row + x * 4 + 3] = alpha;
            }
        }

        bitmap.WritePixels(new Int32Rect(0, 0, Size, Size), pixels, Size * 4, 0);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>
    /// Градиент из цвета фона окна в средний цвет картинки — сверху слева вниз направо.
    /// </summary>
    /// <remarks>
    /// Средний цвет, а не один выбранный: с ним градиент подходит к любой
    /// картинке без настройки, и край картинки, растворяясь, не даёт шва.
    /// </remarks>
    public static Brush Ground(BitmapSource? sample, ThemeColor backdrop) =>
        GroundFromBgra(sample is null ? null : ReadBgraPixels(sample), backdrop);

    /// <summary>Вариант по уже прочитанным пикселям BGRA32, чтобы не гонять FormatConvertedBitmap повторно.</summary>
    internal static Brush GroundFromBgra(byte[]? bgraPixels, ThemeColor backdrop)
    {
        var dark = Color.FromRgb(backdrop.R, backdrop.G, backdrop.B);
        var tone = bgraPixels is null ? dark : Average(bgraPixels);

        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops =
            {
                new GradientStop(dark, 0),
                new GradientStop(Mix(dark, tone, 0.55), 0.55),
                new GradientStop(tone, 1),
            },
        };
        brush.Freeze();
        return brush;
    }

    /// <summary>Маска, растворяющая края картинки со всех четырёх сторон.</summary>
    /// <remarks>
    /// Замороженная растрово-альфа кисть вместо живого VisualBrush: визуально
    /// повторяет перемножение двух линейных градиентов, но не заставляет WPF
    /// перерастеризировать промежуточную сцену на каждом кадре.
    /// </remarks>
    public static Brush Feather(Rect place)
    {
        var brush = new ImageBrush(FeatherMask)
        {
            Stretch = Stretch.Fill,
            TileMode = TileMode.None,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = place,
        };
        brush.Freeze();
        return brush;
    }

    private static byte[] ReadBgraPixels(BitmapSource sample)
    {
        var converted = sample.Format == PixelFormats.Bgra32
            ? sample
            : new FormatConvertedBitmap(sample, PixelFormats.Bgra32, null, 0);
        int stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static Color Average(byte[] pixels)
    {
        long r = 0, g = 0, b = 0, n = 0;

        for (int i = 0; i + 3 < pixels.Length; i += 4, n++)
        {
            b += pixels[i];
            g += pixels[i + 1];
            r += pixels[i + 2];
        }

        return n == 0 ? Colors.Black : Color.FromRgb((byte)(r / n), (byte)(g / n), (byte)(b / n));
    }

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t),
        (byte)Math.Round(a.G + (b.G - a.G) * t),
        (byte)Math.Round(a.B + (b.B - a.B) * t));
}

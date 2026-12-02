using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NetZapret.ModApi;

/// <summary>Вид значка мода: знак шрифта, векторная фигура или картинка.</summary>
public enum ModIconKind
{
    /// <summary>Знак из системного шрифта иконок Windows.</summary>
    Glyph,

    /// <summary>Векторный путь SVG/XAML, окрашиваемый в цвета темы.</summary>
    Geometry,

    /// <summary>Растровое изображение PNG/JPG/ICO.</summary>
    Image,
}

/// <summary>
/// Значок для вкладки, кнопки, пункта меню трея или карточки мода.
/// </summary>
/// <remarks>
/// Поддерживает три источника: знак из <c>Segoe Fluent Icons / MDL2</c>,
/// векторный путь SVG/XAML (красится цветами текущей темы) и растровую
/// картинку PNG/JPG/ICO из папки мода.
/// </remarks>
public sealed class ModIcon
{
    /// <summary>Тип источника значка.</summary>
    public ModIconKind Kind { get; }

    /// <summary>Символ шрифта иконок (задан при <see cref="ModIconKind.Glyph"/>).</summary>
    public string? Glyph { get; }

    /// <summary>Векторная геометрия (задана при <see cref="ModIconKind.Geometry"/>).</summary>
    public Geometry? Geometry { get; }

    /// <summary>Растровое изображение (задано при <see cref="ModIconKind.Image"/>).</summary>
    public ImageSource? Image { get; }

    private ModIcon(ModIconKind kind, string? glyph = null, Geometry? geometry = null, ImageSource? image = null)
    {
        Kind = kind;
        Glyph = glyph;
        Geometry = geometry;
        Image = image;
    }

    /// <summary>Значок из системного шрифта значков Windows (например, <c>"\uE734"</c>).</summary>
    public static ModIcon FromGlyph(string glyph) =>
        new(ModIconKind.Glyph, glyph: string.IsNullOrWhiteSpace(glyph) ? "\uEA86" : glyph.Trim());

    /// <summary>Векторный значок по строке пути SVG/XAML (<c>Geometry.Parse</c>).</summary>
    public static ModIcon FromGeometry(string pathData)
    {
        var geometry = System.Windows.Media.Geometry.Parse(pathData);
        if (geometry.CanFreeze)
            geometry.Freeze();
        return new ModIcon(ModIconKind.Geometry, geometry: geometry);
    }

    /// <summary>Векторный значок из готового объекта <see cref="System.Windows.Media.Geometry"/>.</summary>
    public static ModIcon FromGeometry(Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return new ModIcon(ModIconKind.Geometry, geometry: geometry);
    }

    /// <summary>Растровый значок из файла (PNG/JPG/ICO). Читается байтами, не блокируя файл на диске.</summary>
    public static ModIcon FromImageFile(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Файл иконки мода не найден.", filePath);

        var bytes = File.ReadAllBytes(filePath);
        using var stream = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = stream;
        bmp.EndInit();
        bmp.Freeze();
        return new ModIcon(ModIconKind.Image, image: bmp);
    }

    /// <summary>Растровый значок из готового <see cref="ImageSource"/>.</summary>
    public static ModIcon FromImageSource(ImageSource image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return new ModIcon(ModIconKind.Image, image: image);
    }
}

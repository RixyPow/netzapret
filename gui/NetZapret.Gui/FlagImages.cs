using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NetZapret.Gui;

/// <summary>
/// Картинки флагов из папки рядом с программой.
/// </summary>
/// <remarks>
/// <para>
/// Windows флаги стран не рисует: в Segoe UI Emoji их нет вовсе, и пара
/// региональных букв показывается как «de». Шрифтом это не лечится, поэтому
/// флаги лежат картинками в <c>Assets\flags\</c> и зовутся по коду страны:
/// <c>de.png</c>, <c>ru.png</c>, <c>us.png</c>.
/// </para>
/// <para>
/// Чего нет, того не выдумываем: для страны без картинки остаётся значок
/// с буквами. Пустая папка — рабочее состояние, а не поломка.
/// </para>
/// <para>
/// SVG не годится — WPF его не читает без сторонней библиотеки. Нужны
/// растровые: png, jpg, gif или bmp.
/// </para>
/// </remarks>
public static class FlagImages
{
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".gif", ".bmp"];

    /// <summary>Загруженное запоминается: строк с одной страной бывает много.</summary>
    private static readonly Dictionary<string, BitmapSource?> Loaded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Замороженные кисти флагов — общие для StatusView и VpnView, без пересоздания на каждый заход.</summary>
    private static readonly Dictionary<string, ImageBrush?> Brushes = new(StringComparer.OrdinalIgnoreCase);

    private static string Folder => Path.Combine(AppContext.BaseDirectory, "Assets", "flags");

    /// <summary>
    /// Флаг по коду страны; <c>null</c> — картинки нет.
    /// </summary>
    /// <param name="code">Две буквы, как в теге подписки: <c>DE</c>, <c>RU</c>.</param>
    public static BitmapSource? For(string code)
    {
        if (code.Length != 2)
            return null;

        lock (Loaded)
        {
            if (Loaded.TryGetValue(code, out var known))
                return known;
        }

        // Чтение файла и декодирование PNG вынесены за пределы замка, чтобы
        // параллельные запросы разных флагов не блокировали друг друга.
        var image = Load(code);

        lock (Loaded)
        {
            if (Loaded.TryGetValue(code, out var existing))
                return existing;

            Loaded[code] = image;
            return image;
        }
    }

    /// <summary>Замороженная <see cref="ImageBrush"/> флага по коду страны; <c>null</c> — картинки нет.</summary>
    public static ImageBrush? BrushFor(string code)
    {
        if (code.Length != 2)
            return null;

        lock (Brushes)
        {
            if (Brushes.TryGetValue(code, out var cached))
                return cached;
        }

        var flag = For(code);
        ImageBrush? brush = null;
        if (flag is not null)
        {
            brush = new ImageBrush(flag) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
        }

        lock (Brushes)
        {
            if (Brushes.TryGetValue(code, out var existing))
                return existing;

            Brushes[code] = brush;
            return brush;
        }
    }

    private static BitmapSource? Load(string code)
    {
        foreach (var extension in Extensions)
        {
            var path = Path.Combine(Folder, code.ToLowerInvariant() + extension);

            if (!File.Exists(path))
                continue;

            try
            {
                // Декодируем из памяти и копируем в замороженный WriteableBitmap:
                // файл не остаётся занят, зона безопасности через COM не опрашивается
                // и сжатый MemoryStream не удерживается внутри StreamSourceProperty.
                using var ms = new MemoryStream(File.ReadAllBytes(path));
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0)
                    return null;

                var bitmap = new WriteableBitmap(decoder.Frames[0]);
                bitmap.Freeze();
                return bitmap;
            }
            catch (Exception)
            {
                // Битый файл — не повод падать. Останется значок с буквами.
                return null;
            }
        }

        return null;
    }
}

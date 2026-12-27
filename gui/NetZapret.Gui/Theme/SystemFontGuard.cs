using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using NetZapret.Core.Themes;

namespace NetZapret.Gui;

/// <summary>
/// WPF-проверка системных шрифтов на размещение в <c>C:\Program Files\WindowsApps\</c>
/// и на отказ DirectWrite при чтении начертания (отчёты NZ-9CEBEA и др., 27.12).
/// </summary>
internal static class SystemFontGuard
{
    private static readonly ConcurrentDictionary<string, bool> UnsafeCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Возвращает <c>true</c>, если системное семейство указывает в <c>\WindowsApps\</c>
    /// либо DirectWrite бросает исключение при его чтении.
    /// </summary>
    public static bool IsUnsafeSystemFamilyName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var trimmed = name.Trim();
        if (BundledFonts.Find(trimmed) is not null)
            return false;

        return UnsafeCache.GetOrAdd(trimmed, static n => CheckFamily(new FontFamily(n)));
    }

    /// <summary>Та же проверка для уже полученного экземпляра <see cref="FontFamily"/>.</summary>
    public static bool IsUnsafeSystemFamily(FontFamily family)
    {
        if (string.IsNullOrWhiteSpace(family.Source))
            return false;

        var trimmed = family.Source.Trim();
        if (BundledFonts.Find(trimmed) is not null)
            return false;

        return UnsafeCache.GetOrAdd(trimmed, _ => CheckFamily(family));
    }

    /// <summary>Убирает небезопасные шрифты из списка имён через запятую.</summary>
    public static string Sanitize(string? names, string fallback) =>
        FontSafety.SanitizeFamilyNames(names, fallback, IsUnsafeSystemFamilyName);

    private static bool CheckFamily(FontFamily family)
    {
        try
        {
            var regular = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            if (regular.TryGetGlyphTypeface(out var normalGlyphs))
                return IsWindowsAppsUri(normalGlyphs.FontUri);

            foreach (var typeface in family.GetTypefaces())
            {
                if (typeface.TryGetGlyphTypeface(out var glyphs))
                    return IsWindowsAppsUri(glyphs.FontUri);
            }

            return false;
        }
        catch (Exception)
        {
            // Отказ DirectWrite (FileNotFoundException, UnauthorizedAccessException, COMException)
            // на чтении самого шрифта означает, что файл уже недоступен или повреждён.
            return true;
        }
    }

    private static bool IsWindowsAppsUri(Uri? uri)
    {
        if (uri is null)
            return false;

        if (FontSafety.IsWindowsAppsPath(uri.OriginalString))
            return true;

        return uri.IsFile && FontSafety.IsWindowsAppsPath(uri.LocalPath);
    }
}

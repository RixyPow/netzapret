using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using NetZapret.Core;
using NetZapret.Core.Themes;
using CoreTheme = NetZapret.Core.Themes.Theme;

namespace NetZapret.App.Theme;

/// <summary>
/// Карточка обнаруженной темы для отображения в разделе «Оформление» и применения в окне.
/// </summary>
public sealed record ThemeChoice(
    string Id,
    string Name,
    string? Author,
    bool IsLight,
    bool IsBuiltIn,
    Color BackdropColor,
    Color SurfaceColor,
    Color AccentColor,
    CoreTheme Theme);

/// <summary>
/// Мост между <see cref="ThemeLoader"/> из <c>NetZapret.Core</c> и словарём ресурсов
/// <see cref="Application.Current"/> в Avalonia: обновляет кисти-токены и вариант темы.
/// </summary>
public static class AppTheme
{
    public const string DarkId = "dark";
    public const string LightId = "light";

    /// <summary>Все обязательные ключи кистей, которые должны быть выставлены в ресурсах окна.</summary>
    public static IReadOnlyList<string> RequiredBrushKeys { get; } =
    [
        "Backdrop",
        "Surface",
        "Raised",
        "Border",
        "Text",
        "Muted",
        "Faint",
        "Accent",
        "AccentDim",
        "AccentFill",
        "OnAccent",
        "Danger",
        "Warn",
        "WarnFill",
        "LogoTop",
        "LogoBand",
        "LogoBottom",
    ];

    private static readonly CoreTheme FallbackDark = CreateFallbackTheme(
        DarkId,
        "Тёмная",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ThemeSlots.Backdrop] = "#0D1117",
            [ThemeSlots.Surface] = "#161B22",
            [ThemeSlots.Raised] = "#1C2128",
            [ThemeSlots.Border] = "#30363D",
            [ThemeSlots.Text] = "#E6EDF3",
            [ThemeSlots.Muted] = "#8B949E",
            [ThemeSlots.Faint] = "#6E7681",
            [ThemeSlots.Accent] = "#3FB950",
            [ThemeSlots.AccentDim] = "#2EA043",
            [ThemeSlots.Danger] = "#F85149",
            [ThemeSlots.Warn] = "#D29922",
            [ThemeSlots.AccentFill] = "#2EA043",
            [ThemeSlots.OnAccent] = "#06110A",
            [ThemeSlots.WarnFill] = "#D29922",
        });

    private static readonly CoreTheme FallbackLight = CreateFallbackTheme(
        LightId,
        "Светлая",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ThemeSlots.Backdrop] = "#F6F8FA",
            [ThemeSlots.Surface] = "#FFFFFF",
            [ThemeSlots.Raised] = "#F0F3F6",
            [ThemeSlots.Border] = "#D0D7DE",
            [ThemeSlots.Text] = "#1F2328",
            [ThemeSlots.Muted] = "#636C76",
            [ThemeSlots.Faint] = "#6E7781",
            [ThemeSlots.Accent] = "#1A7F37",
            [ThemeSlots.AccentDim] = "#116329",
            [ThemeSlots.Danger] = "#CF222E",
            [ThemeSlots.Warn] = "#8A5C00",
            [ThemeSlots.AccentFill] = "#1A7F37",
            [ThemeSlots.OnAccent] = "#FFFFFF",
            [ThemeSlots.WarnFill] = "#9A7400",
        });

    /// <summary>Идентификатор текущей применённой темы.</summary>
    public static string CurrentThemeId { get; private set; } = DarkId;

    /// <summary>Является ли текущая тема светлой (по яркости подложки WCAG).</summary>
    public static bool IsLight { get; private set; }

    /// <summary>Текущая применённая тема.</summary>
    public static ThemeChoice Current { get; private set; } = ToChoice(FallbackDark);

    /// <summary>Событие смены темы оформления.</summary>
    public static event Action<ThemeChoice>? Changed;

    /// <summary>
    /// Находит папку <c>themes/</c> рядом с программой, в рабочей папке или в корне исходников.
    /// </summary>
    public static string? ResolveThemesRoot(string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            return Directory.Exists(explicitRoot) ? Path.GetFullPath(explicitRoot) : null;

        var beside = Path.Combine(AppPaths.ProgramDirectory, "themes");
        if (Directory.Exists(beside))
            return Path.GetFullPath(beside);

        var defaultRoot = ThemeLoader.DefaultRoot;
        if (Directory.Exists(defaultRoot))
            return defaultRoot;

        // Подъём по каталогам при разработке (bin/Debug/net10.0 -> корень репозитория).
        var directory = new DirectoryInfo(AppPaths.ProgramDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "themes");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(directory.FullName, "NetZapret.sln")))
                return candidate;

            directory = directory.Parent;
        }

        return null;
    }

    /// <summary>
    /// Возвращает все доступные темы из <c>themes/</c> плюс гарантированные встроенные запасные
    /// («Тёмная» и «Светлая»), если папка тем не найдена.
    /// </summary>
    public static IReadOnlyList<ThemeChoice> Discover(string? themesRoot = null)
    {
        var choices = new List<ThemeChoice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var resolved = ResolveThemesRoot(themesRoot);
        if (resolved is not null)
        {
            // При дефолтном корне даём ThemeLoader подхватить и темы активных модов.
            string? loaderArg = themesRoot is null
                && string.Equals(resolved, ThemeLoader.DefaultRoot, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : resolved;

            foreach (var load in ThemeLoader.LoadAll(loaderArg))
            {
                if (!load.Ok || load.Theme is null)
                    continue;

                if (seen.Add(load.Theme.Id))
                    choices.Add(ToChoice(load.Theme));
            }
        }

        // Если папка themes/ отсутствует или неполна (например, в изолированных тестах),
        // добавляем встроенные тёмную и светлую палитры.
        if (seen.Add(DarkId))
            choices.Insert(0, ToChoice(FallbackDark));

        if (seen.Add(LightId))
            choices.Insert(Math.Min(1, choices.Count), ToChoice(FallbackLight));

        return choices;
    }

    /// <summary>
    /// Применяет тему по её идентификатору (по умолчанию — «dark») к <see cref="Application.Current"/>.
    /// </summary>
    public static ThemeChoice Apply(string? themeId, Application? application = null, string? themesRoot = null)
    {
        var requested = string.IsNullOrWhiteSpace(themeId) ? DarkId : themeId.Trim();
        var discovered = Discover(themesRoot);
        var chosen = discovered.FirstOrDefault(t => string.Equals(t.Id, requested, StringComparison.OrdinalIgnoreCase))
            ?? discovered.FirstOrDefault(t => string.Equals(t.Id, DarkId, StringComparison.OrdinalIgnoreCase))
            ?? ToChoice(FallbackDark);

        ApplyTheme(chosen, application);
        return chosen;
    }

    /// <summary>Применяет уже загруженную тему к словарю ресурсов приложения.</summary>
    public static void ApplyTheme(ThemeChoice choice, Application? application = null)
    {
        var app = application ?? Application.Current;
        var theme = choice.Theme;

        if (app is not null)
        {
            foreach (var slot in ThemeSlots.All)
            {
                var key = ThemeSlots.ResourceKey(slot);
                app.Resources[key] = new SolidColorBrush(ToAvaloniaColor(theme[slot]));
            }

            foreach (var slot in ThemeSlots.Logo)
            {
                var key = ThemeSlots.ResourceKey(slot);
                app.Resources[key] = new SolidColorBrush(ToAvaloniaColor(theme.Logo(slot)));
            }

            app.Resources["BackdropColor"] = ToAvaloniaColor(theme[ThemeSlots.Backdrop]);
            app.Resources["AccentColor"] = ToAvaloniaColor(theme[ThemeSlots.Accent]);
            app.Resources["MutedColor"] = ToAvaloniaColor(theme[ThemeSlots.Muted]);
            app.Resources["DangerColor"] = ToAvaloniaColor(theme[ThemeSlots.Danger]);
            app.Resources["WarnColor"] = ToAvaloniaColor(theme[ThemeSlots.Warn]);

            app.RequestedThemeVariant = choice.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
        }

        CurrentThemeId = choice.Id;
        IsLight = choice.IsLight;
        Current = choice;
        Changed?.Invoke(choice);
    }

    public static Color ToAvaloniaColor(ThemeColor color) =>
        Color.FromArgb(color.A, color.R, color.G, color.B);

    private static ThemeChoice ToChoice(CoreTheme theme)
    {
        bool isLight = theme[ThemeSlots.Backdrop].Luminance >= 0.5;
        bool isBuiltIn = ThemeLoader.BuiltIn.Contains(theme.Id, StringComparer.OrdinalIgnoreCase);

        return new ThemeChoice(
            Id: theme.Id,
            Name: theme.Name,
            Author: theme.Author,
            IsLight: isLight,
            IsBuiltIn: isBuiltIn,
            BackdropColor: ToAvaloniaColor(theme[ThemeSlots.Backdrop]),
            SurfaceColor: ToAvaloniaColor(theme[ThemeSlots.Surface]),
            AccentColor: ToAvaloniaColor(theme[ThemeSlots.Accent]),
            Theme: theme);
    }

    private static CoreTheme CreateFallbackTheme(string id, string name, IReadOnlyDictionary<string, string> hexSlots)
    {
        var colors = hexSlots.ToDictionary(
            pair => pair.Key,
            pair => ThemeColor.Parse(pair.Value),
            StringComparer.Ordinal);

        return new CoreTheme
        {
            Id = id,
            Name = name,
            Author = "NetZapret",
            Folder = string.Empty,
            Colors = colors,
            Fonts = new ThemeFonts
            {
                Ui = "Manrope",
                Mono = "monospace",
                Display = "Manrope",
            },
        };
    }
}

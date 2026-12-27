using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Themes;

namespace NetZapret.Gui;

/// <summary>Чем кончилось применение темы.</summary>
public sealed record ThemeApplied(string Id, bool Ok, IReadOnlyList<string> Problems);

/// <summary>
/// Применяет тему: подменяет словарь палитры на собранный из <c>theme.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// Стили про тему не знают: они берут кисти и шрифты по ключам через
/// DynamicResource. Поэтому тема из файла — это тот же словарь с теми же
/// ключами, только собранный в коде, а не прочитанный из XAML.
/// </para>
/// <para>
/// Palette.xaml и Light.xaml остаются запасом: если папки тем нет или
/// тема не прошла проверку, применяется встроенный XAML того же имени.
/// Их значения совпадают с themes\dark и themes\light — это сторожит тест.
/// </para>
/// </remarks>
public static class Themes
{
    // Полным адресом ресурса, а не относительным путём: относительный
    // находится только из самой программы, а из тестов и чужих сборок —
    // нет (найдено 24.09 тестом окон редактора).
    private const string DarkPath = "pack://application:,,,/NetZapret;component/Theme/Palette.xaml";
    private const string LightPath = "pack://application:,,,/NetZapret;component/Theme/Light.xaml";

    public const string DefaultId = "dark";

    /// <summary>Применённая сейчас тема.</summary>
    public static string Current { get; private set; } = DefaultId;

    /// <summary>Тёмная ли сейчас палитра окна (по яркости подложки BackdropColor).</summary>
    public static bool IsDark
    {
        get
        {
            if (Application.Current?.TryFindResource("BackdropColor") is Color c)
                return new ThemeColor(c.A, c.R, c.G, c.B).Luminance <= 0.4;

            return !string.Equals(Current, "light", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Применённая тема сама просит «Главную» на всю ширину (<see cref="Theme.HomeWide"/>);
    /// выбор человека для темы — в <see cref="AppSettings.HomeWide"/>.
    /// </summary>
    public static bool WideHome { get; internal set; }

    private static int _applyGeneration;
    private static (string WantedId, Theme Theme, Appearance Look, int Generation)? _pendingBackdrop;
    private static (string WantedId, Theme Theme, Appearance Look)? _activeBackdrop;
    private static bool _backdropLoading;

    /// <summary>
    /// Применяет тему по имени папки; при отказе — встроенную из XAML.
    /// </summary>
    /// <summary>
    /// Встроенная тёмная палитра без картинок и видео — для окна подмены.
    /// </summary>
    /// <remarks>
    /// Тема человека держит свой фон: картинку — пока читается, видео
    /// «Рыбки» — всё время показа. Окно подмены заменяет файлы той самой
    /// папки, и открытый им background.mp4 не дал бы его заменить.
    /// </remarks>
    public static void ApplyBuiltIn()
    {
        _applyGeneration++;
        _pendingBackdrop = null;
        _activeBackdrop = null;
        _backdropLoading = false;

        var builtIn = new ResourceDictionary { Source = new Uri(DarkPath, UriKind.Absolute) };
        builtIn["UiScaleTransform"] = Scale(1);

        Swap(builtIn, notify: false);
        Glass.Set(null, System.Windows.Media.Stretch.UniformToFill);
        BackdropVideo.Take(builtIn);
        Current = DefaultId;
        WideHome = true;
        Changed?.Invoke();
    }

    /// <summary>
    /// Быстрое применение темы в <c>App.OnStartup</c>: сразу ставит палитру, шрифты,
    /// цвета эмблемы трея и масштаб, но не декодирует файл обоев (и не запускает размытие стекла)
    /// синхронно на UI-потоке (личный отчёт 20.12: 5,8 с / 4,06 с CPU в <c>Themes.Load</c> при входе в систему).
    /// Полный фон подгружается через <see cref="EnsurePendingBackdropLoadedAsync"/> при показе окна.
    /// </summary>
    internal static ThemeApplied ApplyForStartup(string? id, AppSettings? settings = null)
    {
        var wanted = string.IsNullOrWhiteSpace(id) ? DefaultId : id.Trim();
        var look = Appearance.From(settings ?? AppSettings.Load(AppSettings.DefaultPath));

        ThemeLoad load;

        try
        {
            load = ThemeLoader.Load(wanted);
        }
        catch (Exception ex)
        {
            load = new ThemeLoad(wanted, string.Empty, null, [ex.GetBaseException().Message]);
        }

        if (load.Theme is not { } theme || load.Problems.Count > 0 || theme.Background is null || !look.Background)
            return Apply(id, settings);

        int gen = ++_applyGeneration;
        _pendingBackdrop = null;
        _activeBackdrop = null;
        _backdropLoading = false;

        var problems = new List<string>();

        try
        {
            var dictionary = Build(theme, problems, look, skipBackdrop: true);

            if (problems.Count == 0)
            {
                Swap(dictionary, notify: false);
                Glass.Set(null, System.Windows.Media.Stretch.UniformToFill);
                BackdropVideo.Take(dictionary);
                Current = wanted;
                WideHome = theme.HomeWide;
                _pendingBackdrop = (wanted, theme, look, gen);
                Changed?.Invoke();
                return new ThemeApplied(wanted, true, []);
            }

            BackdropVideo.Discard(dictionary);
        }
        catch (Exception ex)
        {
            problems.Add("не собралась: " + ex.GetBaseException().Message);
        }

        return ApplyFallback(wanted, theme, look, problems);
    }

    /// <summary>
    /// Завершает отложенную после <see cref="ApplyForStartup"/> загрузку фона темы:
    /// декодирует картинку на фоновом потоке (без фриза UI) и применяет полный словарь с фоном и стеклом.
    /// </summary>
    internal static async Task EnsurePendingBackdropLoadedAsync(Dispatcher dispatcher)
    {
        if (_pendingBackdrop is not { } pending || _backdropLoading)
            return;

        if (pending.Generation != _applyGeneration)
        {
            _pendingBackdrop = null;
            return;
        }

        _backdropLoading = true;
        BitmapSource? preloaded = null;
        Exception? preloadError = null;

        try
        {
            if (pending.Theme.Background is { IsVideo: false } bg)
            {
                (preloaded, preloadError) = await Task.Run(() => TryPreloadBitmap(bg.Image, decodeWidth: 2560))
                    .ConfigureAwait(false);
            }

            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished || pending.Generation != _applyGeneration)
                return;

            await dispatcher.InvokeAsync(
                () => CompletePendingBackdrop(pending, preloaded, preloadError),
                DispatcherPriority.Background);
        }
        catch (TaskCanceledException)
        {
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Ошибка фонового прогрева не должна валить приложение.
            if (pending.Generation == _applyGeneration)
                _backdropLoading = false;
        }
    }

    private static (BitmapSource? Image, Exception? Error) TryPreloadBitmap(string path, int decodeWidth)
    {
        try
        {
            return (Load(path, decodeWidth), null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    private static void CompletePendingBackdrop(
        (string WantedId, Theme Theme, Appearance Look, int Generation) pending,
        BitmapSource? preloaded,
        Exception? preloadError)
    {
        if (App.Exiting || pending.Generation != _applyGeneration)
            return;

        _pendingBackdrop = null;
        _backdropLoading = false;

        var problems = new List<string>();

        if (preloadError is not null)
        {
            problems.Add("не собралась: " + preloadError.GetBaseException().Message);
            ApplyFallback(pending.WantedId, pending.Theme, pending.Look, problems);
            return;
        }

        try
        {
            var dictionary = Build(pending.Theme, problems, pending.Look, skipBackdrop: false, preloadedImage: preloaded);

            if (problems.Count == 0)
            {
                Swap(dictionary, notify: false);
                ApplyGlass(dictionary, pending.Theme);
                BackdropVideo.Take(dictionary);
                Current = pending.WantedId;
                WideHome = pending.Theme.HomeWide;
                _activeBackdrop = pending.Theme.Background is not null && pending.Look.Background
                    ? (pending.WantedId, pending.Theme, pending.Look)
                    : null;
                Changed?.Invoke();
                return;
            }

            BackdropVideo.Discard(dictionary);
        }
        catch (Exception ex)
        {
            problems.Add("не собралась: " + ex.GetBaseException().Message);
        }

        ApplyFallback(pending.WantedId, pending.Theme, pending.Look, problems);
    }

    public static ThemeApplied Apply(string? id, AppSettings? settings = null)
    {
        _applyGeneration++;
        _pendingBackdrop = null;
        _activeBackdrop = null;
        _backdropLoading = false;

        var wanted = string.IsNullOrWhiteSpace(id) ? DefaultId : id.Trim();
        var look = Appearance.From(settings ?? AppSettings.Load(AppSettings.DefaultPath));

        ThemeLoad load;

        try
        {
            load = ThemeLoader.Load(wanted);
        }
        catch (Exception ex)
        {
            load = new ThemeLoad(wanted, string.Empty, null, [ex.GetBaseException().Message]);
        }

        var problems = new List<string>(load.Problems);

        if (load.Theme is { } theme && problems.Count == 0)
        {
            try
            {
                var dictionary = Build(theme, problems, look);

                if (problems.Count == 0)
                {
                    Swap(dictionary, notify: false);
                    ApplyGlass(dictionary, theme);
                    BackdropVideo.Take(dictionary);
                    Current = wanted;
                    WideHome = theme.HomeWide;
                    _activeBackdrop = theme.Background is not null && look.Background
                        ? (wanted, theme, look)
                        : null;
                    Changed?.Invoke();
                    return new ThemeApplied(wanted, true, []);
                }

                BackdropVideo.Discard(dictionary);
            }
            catch (Exception ex)
            {
                problems.Add("не собралась: " + ex.GetBaseException().Message);
            }
        }

        if (problems.Count == 0)
            problems.Add("темы нет в папке themes");

        return ApplyFallback(wanted, load.Theme, look, problems);
    }

    private static void ApplyGlass(ResourceDictionary dictionary, Theme theme)
    {
        var fit = theme.Background?.Fit ?? BackgroundFit.Cover;
        var (stretch, tile) = fit switch
        {
            BackgroundFit.Contain => (System.Windows.Media.Stretch.Uniform, TileMode.None),
            BackgroundFit.Tile => (System.Windows.Media.Stretch.None, TileMode.Tile),
            _ => (System.Windows.Media.Stretch.UniformToFill, TileMode.None),
        };
        Glass.Set(dictionary["GlassImage"] as ImageSource, stretch, tile);
    }

    private static ThemeApplied ApplyFallback(string wanted, Theme? theme, Appearance look, List<string> problems)
    {
        // Тема не применилась — остаётся встроенная, ближайшая по смыслу:
        // светлая, если просили её или подложка темы светлая (общий порог > 0.4, как в IsDark/Lift.For).
        var fallback = wanted == "light" || theme?.Colors[ThemeSlots.Backdrop].Luminance > 0.4
            ? LightPath
            : DarkPath;

        var builtIn = new ResourceDictionary { Source = new Uri(fallback, UriKind.Absolute) };

        if (fallback == LightPath
            && builtIn["BackdropColor"] is Color bgColor
            && builtIn["TextColor"] is Color textColor
            && builtIn["BorderColor"] is Color borderColor
            && builtIn["SurfaceColor"] is Color surfColor)
        {
            double lum = new ThemeColor(bgColor.A, bgColor.R, bgColor.G, bgColor.B).Luminance;
            if (Lift.For(textColor, lum) is { } lift)
            {
                builtIn[Card.LiftKey] = lift;
                byte Toward(byte from, byte to) => (byte)Math.Round(from + (to - from) * 0.4);
                var soft = Color.FromArgb(borderColor.A, Toward(borderColor.R, surfColor.R), Toward(borderColor.G, surfColor.G), Toward(borderColor.B, surfColor.B));
                builtIn["CardEdge"] = Frozen(new SolidColorBrush(soft));
            }
        }

        // Масштаб — настройка человека, а не темы: переживает и отказ темы.
        builtIn["UiScaleTransform"] = Scale(look.Scale);

        Swap(builtIn, notify: false);
        Glass.Set(null, System.Windows.Media.Stretch.UniformToFill);
        BackdropVideo.Take(builtIn);
        Current = fallback == LightPath ? "light" : DefaultId;
        WideHome = true; // встроенная — без картинки
        _activeBackdrop = null;
        Changed?.Invoke();

        return new ThemeApplied(wanted, false, problems);
    }

    /// <summary>
    /// Выгружает полноразмерную картинку обоев, размытое стекло и видеопроигрыватель темы,
    /// пока главное окно закрыто в трее (<c>MainWindow.Release</c>): палитра, шрифты и цвета
    /// меню трея остаются прежними, а при следующем <c>TrayIcon.Show</c> фон вернётся через
    /// <see cref="EnsurePendingBackdropLoadedAsync"/> без фриза UI.
    /// </summary>
    internal static bool SuspendBackdropForTray()
    {
        if (_activeBackdrop is not { } active || _pendingBackdrop is not null)
            return false;

        int gen = ++_applyGeneration;
        _backdropLoading = false;
        _activeBackdrop = null;

        var problems = new List<string>();

        try
        {
            var dictionary = Build(active.Theme, problems, active.Look, skipBackdrop: true);

            if (problems.Count == 0)
            {
                // notify: false — палитра и цвета значка не меняются, лишние перерисовки трея не нужны.
                Swap(dictionary, notify: false);
                Glass.Set(null, System.Windows.Media.Stretch.UniformToFill);
                BackdropVideo.Take(dictionary);
                _pendingBackdrop = (active.WantedId, active.Theme, active.Look, gen);
                return true;
            }

            BackdropVideo.Discard(dictionary);
        }
        catch (Exception)
        {
            // Ошибка выгрузки фона не критична — остаётся прежний словарь.
        }

        _activeBackdrop = active;
        return false;
    }

    /// <summary>
    /// Показывает тему, которой ещё нет на диске, — для редактора.
    /// </summary>
    /// <remarks>
    /// Правка в редакторе видна сразу (владелец, 24.09: «изменения должны
    /// сразу применяться»). Нечитаемую не показываем: окно редактора красится
    /// теми же ресурсами, и нечитаемая тема сделала бы нечитаемым и его —
    /// вместе с кнопкой, которой её чинить. Остаётся последняя читаемая,
    /// а причина возвращается словами.
    /// </remarks>
    /// <summary>
    /// Проверяет контраст и читаемость темы без подмены живого словаря окна
    /// (для подбора затемнения в <c>ThemeEditorWindow.OnFix</c>).
    /// </summary>
    internal static IReadOnlyList<string> Check(Theme theme, AppSettings? settings = null)
    {
        var problems = ThemeContrast.Check(theme).Select(f => "не читается: " + f).ToList();

        if (problems.Count > 0)
            return problems;

        try
        {
            var dictionary = Build(theme, problems, Appearance.From(settings ?? AppSettings.Load(AppSettings.DefaultPath)));
            BackdropVideo.Discard(dictionary);
        }
        catch (Exception ex)
        {
            problems.Add("не собралась: " + ex.GetBaseException().Message);
        }

        return problems;
    }

    public static IReadOnlyList<string> Preview(Theme theme, AppSettings? settings = null)
    {
        var problems = ThemeContrast.Check(theme).Select(f => "не читается: " + f).ToList();

        if (problems.Count > 0)
            return problems;

        try
        {
            var dictionary = Build(theme, problems, Appearance.From(settings ?? AppSettings.Load(AppSettings.DefaultPath)));

            if (problems.Count == 0)
            {
                _applyGeneration++;
                _pendingBackdrop = null;
                _activeBackdrop = null;
                _backdropLoading = false;
                Swap(dictionary, notify: false);
                ApplyGlass(dictionary, theme);
                BackdropVideo.Take(dictionary);
                WideHome = theme.HomeWide;
                Changed?.Invoke();
            }
            else
            {
                BackdropVideo.Discard(dictionary);
            }
        }
        catch (Exception ex)
        {
            problems.Add("не собралась: " + ex.GetBaseException().Message);
        }

        return problems;
    }

    /// <summary>Словарь с теми же ключами, что в Palette.xaml.</summary>
    internal static ResourceDictionary Build(
        Theme theme,
        List<string> problems,
        Appearance? appearance = null,
        bool skipBackdrop = false,
        BitmapSource? preloadedImage = null)
    {
        var look = appearance ?? Appearance.Default;
        var dictionary = new ResourceDictionary();

        foreach (var slot in ThemeSlots.All.Concat(ThemeSlots.Logo))
        {
            var key = ThemeSlots.ResourceKey(slot);
            var color = ToColor(ThemeSlots.Logo.Contains(slot) ? theme.Logo(slot) : theme[slot]);

            dictionary[key + "Color"] = color;
            dictionary[key] = Frozen(new SolidColorBrush(color));
        }

        // Производные состояния заливки главной кнопки (наведение и нажатие):
        // мягкий сдвиг светлоты AccentFill с сохранением контраста OnAccent >= 4.5:1
        // вместо чужой зелёной рамки Accent в цветных темах и пустого ховера в светлой.
        var (hoverFill, pressedFill) = DerivedAccentFill(theme[ThemeSlots.AccentFill], theme[ThemeSlots.OnAccent]);
        var hoverColor = ToColor(hoverFill);
        var pressedColor = ToColor(pressedFill);
        dictionary["AccentFillHoverColor"] = hoverColor;
        dictionary["AccentFillHover"] = Frozen(new SolidColorBrush(hoverColor));
        dictionary["AccentFillPressedColor"] = pressedColor;
        dictionary["AccentFillPressed"] = Frozen(new SolidColorBrush(pressedColor));

        // Шрифт человека — один на всю программу (владелец, 24.09: «лучше
        // было бы, если бы на всю программу был один шрифт»): интерфейс,
        // заголовки и данные. «Как в теме» — шрифты темы, как задумано.
        if (look.Font is { } font)
        {
            // Встроенный (Manrope) — из ресурсов программы: в Windows его нет,
            // и new FontFamily по имени молча дал бы шрифт по умолчанию.
            // Сторонний системный шрифт из WindowsApps отсекается (27.12, NZ-9CEBEA).
            var family = BundledFonts.Find(font)
                ?? new FontFamily(SystemFontGuard.Sanitize(font, FontSafety.DefaultUiFont));
            dictionary["UiFont"] = family;
            dictionary["MonoFont"] = family;
            dictionary["DisplayFont"] = family;
        }
        else
        {
            dictionary["UiFont"] = Font(theme, theme.Fonts.Ui, FontSafety.DefaultUiFont);
            dictionary["MonoFont"] = Font(theme, theme.Fonts.Mono, FontSafety.DefaultMonoFont);
            dictionary["DisplayFont"] = Font(theme, theme.Fonts.Display, FontSafety.DefaultUiFont);
        }
        dictionary["UiScaleTransform"] = Scale(look.Scale);

        var backdrop = (Brush)dictionary["Backdrop"];

        var lift = Lift.For(ToColor(theme[ThemeSlots.Text]), theme[ThemeSlots.Backdrop].Luminance);
        dictionary[Card.LiftKey] = lift;

        // Край карточки. Где есть тень, границу карточки задаёт она, и рамка
        // цвета border (он же у полей и кнопок) рисовала второй контур —
        // светлая тема выглядела чертежом. Рамка остаётся (владелец 21.10:
        // «границы тайлов пропадают»), но на 40 % ближе к самой карточке.
        // Поля и кнопки внутри карточек держат прежний border.
        var edge = theme[ThemeSlots.Border];

        if (lift is not null)
        {
            var surface = theme[ThemeSlots.Surface];

            byte Toward(byte from, byte to) => (byte)Math.Round(from + (to - from) * 0.4);

            edge = edge with { R = Toward(edge.R, surface.R), G = Toward(edge.G, surface.G), B = Toward(edge.B, surface.B) };
        }

        dictionary["CardEdge"] = Frozen(new SolidColorBrush(ToColor(edge)));

        dictionary["GlassImage"] = null;

        if (!skipBackdrop && theme.Background is { } background && look.Background)
        {
            try
            {
                // Настройка «темнее» прибавляет к задуманному, но не убавляет:
                // затемнение — то, чем тема проходит проверку читаемости.
                double dim = Math.Min(0.95, background.Dim + Appearance.DimStep * look.DimSteps);

                // Живой фон (07.10) картинки не имеет: он играет кистью, и стекла
                // под ним нет — карточки полупрозрачные прямо поверх (владелец:
                // «стекло не надо, пусть только прозрачность будет»).
                BitmapSource? image = background.IsVideo ? null : (preloadedImage ?? Load(background.Image, decodeWidth: 2560));

                // Контраст на картинке: заголовки и меню стоят прямо на ней.
                // Меряется по уменьшенной копии — нужны края яркости, а не детали.
                // У видео — по кадру, который показывает проводник (VideoPoster);
                // кадра нет — мерить не по чему, и проверка по картинке пропускается.
                // У видео заодно ищутся чёрные полосы по краям кадра: фон и арт
                // показывают его без них (Letterbox), и яркость мерится без них же.
                var content = new Rect(0, 0, 1, 1);
                BitmapSource? sample;

                if (background.IsVideo)
                {
                    sample = VideoPoster.Load(background.Image, size: 240);

                    if (sample is not null)
                    {
                        content = VideoPoster.Content(sample);
                        sample = VideoPoster.Crop(sample, content);
                    }
                }
                else
                {
                    // Уменьшаем уже декодированную картинку вместо повторного чтения
                    // и декодирования файла обоев с диска.
                    sample = image is not null && image.PixelWidth > 96
                        ? new TransformedBitmap(image, new ScaleTransform(96.0 / image.PixelWidth, 96.0 / image.PixelWidth))
                        : image;
                }

                byte[]? samplePixels = sample is null ? null : ReadBgraPixels(sample);

                (double Darkest, double Lightest)? range = samplePixels is null
                    ? null
                    : LuminanceRange(samplePixels, theme[ThemeSlots.Backdrop], dim);

                if (range is { } measured)
                {
                    foreach (var failure in ThemeContrast.Check(theme, measured))
                        problems.Add("не читается: " + failure);
                }

                if (image is not null)
                {
                    dictionary["BackdropImage"] = Frozen(Stretch(new ImageBrush(image), background.Fit, new Size(image.Width, image.Height)));

                    // Та же картинка для колонки справа на «Главной» (макет владельца
                    // 30.09: «арт сбоку»). Во всё окно персонаж, стоящий по центру
                    // картинки, оказывался под карточками; в своей колонке он стоит
                    // по центру её. Заполнением, а не вписыванием: колонка узкая
                    // и высокая, и вписанная картинка вышла бы полоской посередине.
                    dictionary["SideArt"] = Frozen(new ImageBrush(image) { Stretch = System.Windows.Media.Stretch.UniformToFill });
                }
                else
                {
                    // Кисть с видео в словарь не кладётся: WPF замораживает его
                    // содержимое, а проигрыватель не замораживается (сборка 1,
                    // 07.10 — падение). Здесь фон прозрачный, а видео лежит
                    // описанием; слою фона и колонке арта его ставит BackdropVideo,
                    // когда тема легла (Take).
                    dictionary[BackdropVideo.Key] = BackdropVideo.Create(background.Image, background.Fit, content);
                    dictionary["BackdropImage"] = Brushes.Transparent;
                    dictionary["SideArt"] = Brushes.Transparent;
                }

                dictionary["BackdropDim"] = dim;

                // Картинка на «Главной», уложенная руками, и градиент под ней
                // (SideArtLayout, владелец 15.10: «всё остальное заливается градиентом»).
                if (background.HomePlaced)
                {
                    dictionary[HomePlacement.Key] = new HomePlacement(background.HomeX!.Value, background.HomeY!.Value, background.HomeSize!.Value);
                    dictionary[HomePlacement.GroundKey] = Frozen(HomePlacement.GroundFromBgra(samplePixels, theme[ThemeSlots.Backdrop]));
                }

                // Разделы прозрачные: под ними тот же фон, что под всем окном
                // (владелец, 23.09: «давай попробуем и под боковым меню»).
                dictionary["Chrome"] = Brushes.Transparent;

                var surface = theme[ThemeSlots.Surface];

                if (image is not null && look.Blur && background.Blur > 0)
                {
                    var (glass, alpha, reads) = RenderGlass(image, theme, dim, background.Blur);

                    // Уплотнение помогает, только когда оттенок стекла тёмный
                    // под светлый текст (или наоборот). Светлое стекло под светлый
                    // текст от уплотнения только хуже — такое называется прямо,
                    // а не остаётся молча нечитаемым.
                    if (!reads)
                        problems.Add("не читается: текст на стекле под карточками — оттенок surface слишком близок к тексту; "
                            + "выключите размытие или возьмите surface темнее");

                    dictionary["GlassImage"] = glass;

                    // Пока стекло не легло (элемент ещё не в окне), меню —
                    // плашкой той же плотности, что стекло.
                    dictionary["RailFill"] = Frozen(new SolidColorBrush(ToColor(surface with { A = (byte)Math.Round(alpha * 255) })));
                }
                else
                {
                    // Подложка меню без размытия (владелец, 23.09: «шрифт
                    // становится слишком незаметен, стоит сделать подложку»).
                    // Не прозрачнее карточек и не меньше 85 %: пункты меню —
                    // тонкий текст, и картинка под ним рябит.
                    var plate = surface with { A = Math.Max(surface.A, (byte)217) };
                    dictionary["RailFill"] = Frozen(new SolidColorBrush(ToColor(plate)));

                    // Полупрозрачные карточки стоят прямо на картинке: текст
                    // на них сверяется с её краями под затемнением.
                    if (!surface.Opaque && range is { } under)
                        CheckOver(theme, surface, under, "карточка над картинкой", problems);
                }
            }
            catch
            {
                // Если сборка темы упала после создания MediaPlayer, не оставляем
                // проигрыватель открытым без владельца.
                BackdropVideo.Discard(dictionary);
                throw;
            }
        }
        else
        {
            dictionary["BackdropImage"] = Brushes.Transparent;
            dictionary["SideArt"] = Brushes.Transparent;
            dictionary["BackdropDim"] = 1.0;
            dictionary["Chrome"] = backdrop;
            dictionary["RailFill"] = backdrop;
        }

        return dictionary;
    }

    /// <summary>
    /// Размытая копия фона под затемнением, с оттенком карточки поверх.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Считается один раз при применении темы; карточки берут из неё кусок
    /// под собой (<see cref="Glass"/>). Размывать на лету при каждой
    /// перерисовке WPF не тянет.
    /// </para>
    /// <para>
    /// Плотность оттенка подбирается проверкой, а не на глаз: начинается
    /// с прозрачности карточки из темы и растёт, пока текст, пояснения
    /// и цвета состояния не станут читаться на самом светлом и самом тёмном
    /// месте стекла. Стекло, на котором не прочесть подпись, хуже
    /// непрозрачной карточки.
    /// </para>
    /// </remarks>
    private static (BitmapSource Glass, double Alpha, bool Reads) RenderGlass(BitmapSource image, Theme theme, double dim, double blur)
    {
        var surface = theme[ThemeSlots.Surface];
        double start = surface.Opaque ? 0.7 : surface.A / 255.0;

        // Размытие (Gaussian Quality) — самая тяжёлая часть, и от плотности
        // оттенка карточки оно не зависит. Считаем размытую подложку один раз,
        // подбираем alpha по её уменьшенной копии и один раз накладываем оттенок.
        var blurred = RenderBlurredBackdrop(image, theme, dim, blur);
        double sampleScale = Math.Min(1.0, 128.0 / Math.Max(1, blurred.PixelWidth));
        var small = new TransformedBitmap(blurred, new ScaleTransform(sampleScale, sampleScale));
        var samplePixels = ReadBgraPixels(small);

        double alpha = start;
        bool reads = false;

        foreach (var candidate in new[] { start, 0.8, 0.88, 0.95 }.Where(a => a >= start))
        {
            alpha = candidate;
            var range = LuminanceRange(samplePixels, surface, candidate);

            if (GlassReads(theme, range))
            {
                reads = true;
                break;
            }
        }

        var glass = CompositeTint(blurred, surface with { A = (byte)Math.Round(alpha * 255) });
        return (glass, alpha, reads);
    }

    private static bool GlassReads(Theme theme, (double Darkest, double Lightest) range)
    {
        foreach (var slot in new[] { ThemeSlots.Text, ThemeSlots.Muted, ThemeSlots.Accent, ThemeSlots.Danger, ThemeSlots.Warn })
        {
            double l = theme[slot].Luminance;

            if (Math.Min(ThemeContrast.Ratio(l, range.Darkest), ThemeContrast.Ratio(l, range.Lightest)) < ThemeContrast.Text)
                return false;
        }

        return true;
    }

    private static BitmapSource RenderBlurredBackdrop(BitmapSource image, Theme theme, double dim, double blur)
    {
        // Размытое стекло не содержит мелких деталей: 640 точек по ширине с половиной
        // радиуса размытия визуально не отличается при растяжении за карточками,
        // но даёт в ~8 раз более быстрый Gaussian-проход и в 4 раза меньше RAM.
        const double width = 640;
        double scaledBlur = blur * 0.5;
        double height = Math.Max(1, Math.Round(width * image.PixelHeight / Math.Max(1, image.PixelWidth)));

        var backdrop = Frozen(new SolidColorBrush(ToColor(theme[ThemeSlots.Backdrop])));

        var root = new System.Windows.Controls.Grid { Width = width, Height = height, Background = backdrop };

        // Картинка шире холста на радиус: края размытия иначе тянут
        // к прозрачному и дают тёмную рамку по краю окна.
        root.Children.Add(new System.Windows.Controls.Image
        {
            Source = image,
            Stretch = System.Windows.Media.Stretch.Fill,
            Margin = new Thickness(-scaledBlur),
            Effect = new System.Windows.Media.Effects.BlurEffect
            {
                Radius = scaledBlur,
                KernelType = System.Windows.Media.Effects.KernelType.Gaussian,
                RenderingBias = System.Windows.Media.Effects.RenderingBias.Quality,
            },
        });

        root.Children.Add(new System.Windows.Shapes.Rectangle { Fill = backdrop, Opacity = dim });

        var size = new Size(width, height);
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();

        var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        bitmap.Freeze();

        return bitmap;
    }

    private static BitmapSource CompositeTint(BitmapSource blurred, ThemeColor tint)
    {
        int width = blurred.PixelWidth;
        int height = blurred.PixelHeight;
        var rect = new Rect(0, 0, width, height);

        var visual = new DrawingVisual();

        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(blurred, rect);
            dc.DrawRectangle(Frozen(new SolidColorBrush(ToColor(tint))), null, rect);
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();

        return bitmap;
    }

    /// <summary>
    /// Полупрозрачный слой над картинкой: читается ли на нём текст.
    /// </summary>
    /// <remarks>
    /// Смешение считается в линейной яркости — приближение, но с запасом
    /// в пользу строгости не ошибается настолько, чтобы пропустить
    /// нечитаемое: крайние участки берутся по процентилям, а не средние.
    /// </remarks>
    private static void CheckOver(Theme theme, ThemeColor layer, (double Darkest, double Lightest) range, string what, List<string> problems)
    {
        double a = layer.A / 255.0;
        double ls = (layer with { A = 255 }).Luminance;
        var under = (Darkest: a * ls + (1 - a) * range.Darkest, Lightest: a * ls + (1 - a) * range.Lightest);

        foreach (var slot in new[] { ThemeSlots.Text, ThemeSlots.Muted })
        {
            double l = theme[slot].Luminance;
            double worst = Math.Min(ThemeContrast.Ratio(l, under.Darkest), ThemeContrast.Ratio(l, under.Lightest));

            if (worst < ThemeContrast.Text)
                problems.Add($"не читается: {slot} на слое «{what}»: {worst:0.00}:1, нужно 4.5:1 — сделайте surface плотнее");
        }
    }

    /// <summary>
    /// Шрифт темы: из её папки, если файлы есть, иначе системный.
    /// </summary>
    /// <remarks>
    /// Файл ищется по имени семейства внутри его папки («./fonts/#Имя»),
    /// а системное имя стоит запасом: не нашёлся файл — будет Segoe UI,
    /// а не квадраты вместо букв.
    /// </remarks>
    /// <summary>
    /// Вычисляет оттенки наведения и нажатия для <c>AccentFill</c>, сохраняя контраст
    /// подписи <c>OnAccent</c> не ниже 4.5:1 (для всех 14 встроенных и любых чужих тем).
    /// </summary>
    internal static (ThemeColor Hover, ThemeColor Pressed) DerivedAccentFill(ThemeColor fill, ThemeColor onAccent)
    {
        var (h, s, l) = ColorMath.ToHsl(fill);
        double onLum = onAccent.Luminance;

        ThemeColor ShiftKeepingContrast(double delta, double fallbackDelta)
        {
            foreach (double d in new[] { delta, fallbackDelta, delta * 0.6, fallbackDelta * 0.6 })
            {
                double nl = Math.Clamp(l + d, 0.04, 0.96);
                if (Math.Abs(nl - l) < 0.015)
                    continue;

                var candidate = ColorMath.FromHsl(h, s, nl, fill.A);
                if (ThemeContrast.Ratio(candidate.Luminance, onLum) >= ThemeContrast.Text)
                    return candidate;
            }

            // Крайний запас: двигаемся в сторону, увеличивающую контраст с OnAccent.
            double safeDir = onLum > 0.5 ? -0.06 : 0.06;
            return ColorMath.FromHsl(h, s, Math.Clamp(l + safeDir, 0.04, 0.96), fill.A);
        }

        bool lightText = onLum > 0.5;
        // При светлой подписи (белая на тёмно-зелёной/фиолетовой) ховер чуть светлее (или темнее, если на грани AA),
        // а нажатие уверенно темнее; при тёмной подписи ховер светлее (подъём), нажатие темнее.
        var hover = lightText
            ? ShiftKeepingContrast(delta: 0.065, fallbackDelta: -0.065)
            : ShiftKeepingContrast(delta: 0.075, fallbackDelta: 0.05);
        var pressed = lightText
            ? ShiftKeepingContrast(delta: -0.095, fallbackDelta: -0.065)
            : ShiftKeepingContrast(delta: -0.07, fallbackDelta: 0.11);

        if (pressed == hover)
            pressed = ColorMath.FromHsl(h, s, Math.Clamp(l + (lightText ? -0.10 : -0.08), 0.04, 0.96), fill.A);

        return (hover, pressed);
    }

    private static FontFamily Font(Theme theme, string names, string safeFallback)
    {
        var safeNames = SystemFontGuard.Sanitize(names, safeFallback);

        // Встроенный шрифт (Manrope) — из ресурсов программы: проверяем его всегда,
        // даже если в папке темы лежат .ttf-файлы для другого слота (например, display).
        if (BundledFonts.Family(safeNames) is { } bundled)
            return bundled;

        if (theme.Fonts.Files.Count == 0)
            return new FontFamily(safeNames);

        var folder = new Uri(theme.Folder.TrimEnd('\\') + "\\");

        var local = theme.Fonts.Files
            .Select(file => Path.GetRelativePath(theme.Folder, Path.GetDirectoryName(file)!).Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(dir => names.Split(',').Select(n => $"./{(dir == "." ? string.Empty : dir + "/")}#{n.Trim()}"));

        return new FontFamily(folder, string.Join(", ", local.Append(safeNames).Append("Segoe UI")));
    }

    internal static BitmapSource Load(string path, int decodeWidth)
    {
        // Читаем байты файла один раз (мимо COM-проверки зоны безопасности WPF
        // и повторного открытия файла) и считываем ширину из того же потока.
        var bytes = File.ReadAllBytes(path);
        using var stream = new MemoryStream(bytes, writable: false);

        int sourceWidth = 0;
        try
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count > 0)
                sourceWidth = decoder.Frames[0].PixelWidth;
        }
        catch (Exception)
        {
            // Не прочитали заголовок — используем ограничение decodeWidth как раньше.
        }

        stream.Position = 0;

        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = stream;

        // Под размер окна, а не целиком: обои 4K в полном размере —
        // сотня мегабайт памяти ради картинки, которую видно в 1080 точек.
        // Но если картинка уже меньше предела, оставляем её в родном размере.
        if (sourceWidth == 0 || sourceWidth > decodeWidth)
            image.DecodePixelWidth = decodeWidth;

        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();

        // Копируем уже масштабированные пиксели в замороженный WriteableBitmap:
        // иначе BitmapImage удерживает MemoryStream со сжатым файлом в StreamSourceProperty
        // всё время жизни темы.
        var copy = new WriteableBitmap(image);
        copy.Freeze();
        return copy;
    }

    internal static TileBrush Stretch(TileBrush brush, BackgroundFit fit, Size size)
    {
        switch (fit)
        {
            case BackgroundFit.Contain:
                brush.Stretch = System.Windows.Media.Stretch.Uniform;
                break;

            case BackgroundFit.Tile:
                brush.Stretch = System.Windows.Media.Stretch.None;
                brush.TileMode = TileMode.Tile;
                brush.ViewportUnits = BrushMappingMode.Absolute;
                brush.Viewport = new Rect(0, 0, size.Width, size.Height);
                break;

            default:
                brush.Stretch = System.Windows.Media.Stretch.UniformToFill;
                break;
        }

        return brush;
    }

    /// <summary>
    /// Яркость самого тёмного и самого светлого места картинки под затемнением.
    /// </summary>
    /// <remarks>
    /// По второму и девяносто восьмому процентилю, а не по крайним точкам:
    /// один белый пиксель в углу не должен забраковать тему, текст над ним
    /// всё равно не стоит.
    /// </remarks>
    internal static (double Darkest, double Lightest) LuminanceRange(BitmapSource image, ThemeColor backdrop, double dim) =>
        LuminanceRange(ReadBgraPixels(image), backdrop, dim);

    private static byte[] ReadBgraPixels(BitmapSource image)
    {
        var converted = image.Format == PixelFormats.Bgra32
            ? image
            : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static (double Darkest, double Lightest) LuminanceRange(byte[] pixels, ThemeColor backdrop, double dim)
    {
        var shade = backdrop with { A = (byte)Math.Round(dim * 255) };
        int count = pixels.Length / 4;

        if (count == 0)
            return (backdrop.Luminance, backdrop.Luminance);

        var values = new double[count];

        for (int i = 0, p = 0; p < count; i += 4, p++)
        {
            var pixel = new ThemeColor(255, pixels[i + 2], pixels[i + 1], pixels[i]);
            values[p] = shade.Over(pixel).Luminance;
        }

        Array.Sort(values);

        return (values[(int)(values.Length * 0.02)], values[Math.Min(values.Length - 1, (int)(values.Length * 0.98))]);
    }

    /// <summary>Подменяет словарь палитры — узнаётся по ключу, а не по месту.</summary>
    /// <summary>
    /// Словарь темы сменился — применённой, встроенной или показанной редактором.
    /// </summary>
    /// <remarks>
    /// Для того, что ресурсами не перекрашивается: значок окна и трея —
    /// картинки, собранные из цветов эмблемы темы (<see cref="Emblem"/>).
    /// </remarks>
    public static event Action? Changed;

    private static void Swap(ResourceDictionary dictionary, bool notify = true)
    {
        var application = Application.Current;

        if (application is null)
            return;

        var merged = application.Resources.MergedDictionaries;
        bool replaced = false;

        // По ключу, а не по индексу: словари могут переставить, и подмена
        // по месту однажды заменила бы стили.
        for (int i = 0; i < merged.Count; i++)
        {
            if (merged[i].Contains("BackdropColor"))
            {
                merged[i] = dictionary;
                replaced = true;
                break;
            }
        }

        if (!replaced)
            merged.Insert(0, dictionary);

        if (notify)
            Changed?.Invoke();
    }

    private static Color ToColor(ThemeColor color) => Color.FromArgb(color.A, color.R, color.G, color.B);

    private static ScaleTransform Scale(double scale) => Frozen(new ScaleTransform(scale, scale));

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}

/// <summary>
/// Что человек хочет видеть из задуманного темой: фон, стекло, затемнение.
/// </summary>
public sealed record Appearance(bool Background, bool Blur, int DimSteps,
    string? Font = null, double Scale = 1.0)
{
    /// <summary>Ступени масштаба окна — как в Telegram.</summary>
    public static IReadOnlyList<double> Scales { get; } = [0.9, 1.0, 1.1, 1.25, 1.5];

    /// <summary>На сколько темнее за одну ступень «темнее».</summary>
    public const double DimStep = 0.12;

    public static Appearance Default { get; } = new(true, true, 0);

    public static Appearance From(AppSettings settings) =>
        new(settings.ThemeBackgroundShown, settings.ThemeBlur, Math.Clamp(settings.ThemeDimSteps, 0, 2),
            Blank(settings.UiFont), Math.Clamp(settings.UiScale, 0.8, 1.75));

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

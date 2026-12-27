using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Themes;

namespace NetZapret.Gui.Views;

/// <summary>
/// Оформление: тема, фон, шрифт, размер, меню в трее.
/// </summary>
/// <remarks>
/// Вынесено из «Ещё» своим разделом 24.09 по просьбе владельца. Код
/// перенесён как был; своего здесь только сборка раздела при заходе.
/// </remarks>
public partial class AppearanceView : UserControl
{
    private int _themeLoadGen;
    private IReadOnlyList<ThemeLoad>? _loadedThemes;
    private readonly DispatcherTimer _speedSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private double? _pendingSpeedSave;

    public AppearanceView()
    {
        _showingLook = true;
        InitializeComponent();
        _showingLook = false;

        _speedSaveTimer.Tick += (_, _) => FlushAnimationSpeedSave();

        Loaded += async (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            Themes.Changed += OnThemeChanged;

            int gen = ++_themeLoadGen;
            try
            {
                var (settings, loads) = await Task.Run(() =>
                {
                    _ = SystemFonts.Value;
                    return (AppSettings.Load(AppSettings.DefaultPath), ThemeLoader.LoadAll());
                });

                if (IsLoaded && gen == _themeLoadGen)
                {
                    _loadedThemes = loads;
                    ShowTheme(settings, loads);
                }
            }
            catch (Exception ex)
            {
                if (IsLoaded && gen == _themeLoadGen)
                    Status.Text = "Темы не читаются: " + ex.GetBaseException().Message;
            }
        };

        Unloaded += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            FlushAnimationSpeedSave();
        };
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded || _loadedThemes is null)
            return;

        // Перекрашиваем рамки и подписи плиток тем при живой смене палитры (в т. ч. из редактора тем).
        ShowTiles(_loadedThemes, Themes.Current);
    }

    /// <summary>
    /// Плитки тем: встроенные первыми, затем из папки themes\.
    /// </summary>
    private void ShowTheme(AppSettings settings, IReadOnlyList<ThemeLoad>? preloaded = null)
    {
        var loads = preloaded ?? _loadedThemes ?? (_loadedThemes = ThemeLoader.LoadAll());
        var current = Themes.Current;

        ShowTiles(loads, current);

        var bad = loads.Where(l => !l.Ok).ToList();

        // Где лежат свои темы — в подсказке «i» у заголовка; строкой — только беда.
        ThemeHint.Text = bad.Count == 0
            ? string.Empty
            : $"Не применяются: {string.Join(", ", bad.Select(b => b.Theme?.Name ?? b.Id))} — "
              + "причина в подсказке плитки.";
        ThemeHint.Visibility = bad.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        // Настройка просила одну тему, а применилась другая — сказать сразу,
        // иначе человек решит, что выбор не сохранился.
        if (settings.Theme is { Length: > 0 } wanted && wanted != current)
            Status.Text = $"Тема «{wanted}» не применилась — стоит встроенная. Причина — в подсказке её плитки.";

        ShowLook(settings, loads.FirstOrDefault(l => l.Id == current)?.Theme);

        // У встроенной и темы из мода «Изменить» создаёт копию в themes\ — подпись говорит это заранее.
        EditThemeButton.Content = ThemeLoader.Shipped.Contains(current) || ThemeLoader.IsFromMod(current)
            ? "Изменить копию"
            : "Изменить";

        ShowFonts(settings);
        ShowTray(settings);
        ShowAnimations(settings);
        bool homeWide = settings.HomeWide(Themes.Current, Themes.WideHome);
        HomeWidthSwitch.IsChecked = homeWide;
        HomeWidthWord.Text = homeWide ? "вкл." : "выкл.";
    }

    /// <summary>Какой показ плиток последний — опоздавшие картинки старого не кладут.</summary>
    private int _tilesShown;

    /// <summary>
    /// Плитки тем; картинок, ещё не раскодированных, не ждать — они встанут следом.
    /// </summary>
    /// <remarks>
    /// Раскодирование картинок тем держало поток окна 390–405 мс на заходе
    /// (симуляция 05.11, стек — в <see cref="ThemeTile"/>). Теперь картинки
    /// раскодируются один раз за запуск и не в потоке окна: в первый заход
    /// плитки на долю секунды без картинки, дальше — сразу с ней.
    /// </remarks>
    private void ShowTiles(IReadOnlyList<ThemeLoad> loads, string current)
    {
        int shown = ++_tilesShown;
        bool ready = ThemeTile.Ready(loads);

        ThemeList.ItemsSource = Tiles(loads, current, decode: false);

        if (!ready)
            _ = ShowPicturesAsync(loads, current, shown);
    }

    private List<ThemeTile> Tiles(IReadOnlyList<ThemeLoad> loads, string current, bool decode) =>
        loads.Select(load => ThemeTile.From(load, load.Id == current, key => (Brush)FindResource(key), decode)).ToList();

    private async Task ShowPicturesAsync(IReadOnlyList<ThemeLoad> loads, string current, int shown)
    {
        try
        {
            await ThemeTile.PrepareAsync(loads);
        }
        catch (Exception ex)
        {
            // Плитки останутся цветом подложки — тема от этого не хуже.
            Journal.Write("окно", "картинки тем не раскодировались: " + ex.GetBaseException().Message);
            return;
        }

        // Пока раскодировалось, плитки могли показать заново — другой темой.
        if (IsLoaded && shown == _tilesShown)
            ThemeList.ItemsSource = Tiles(loads, current, decode: false);
    }

    private static readonly CultureInfo RuCulture = CultureInfo.GetCultureInfo("ru-RU");

    internal static string FormatAnimationSpeed(double speed) =>
        $"{AppSettings.ClampAnimationSpeed(speed).ToString("0.00", RuCulture)}×";

    private void ShowAnimations(AppSettings settings)
    {
        AnimationsSwitch.IsChecked = settings.Animations;
        AnimationsWord.Text = settings.Animations ? "вкл." : "выкл.";

        bool systemAnimations = Motion.OverrideForTests ?? SystemParameters.ClientAreaAnimation;
        double speed = AppSettings.ClampAnimationSpeed(settings.AnimationSpeed);
        bool prevShowing = _showingLook;
        _showingLook = true;
        try
        {
            AnimationSpeedSlider.Value = speed;
            AnimationSpeedText.Text = FormatAnimationSpeed(speed);
            AnimationSpeedReset.IsEnabled = Math.Abs(speed - AppSettings.DefaultAnimationSpeed) > 0.005;
            AnimationSpeedRow.IsEnabled = settings.Animations && systemAnimations;
        }
        finally
        {
            _showingLook = prevShowing;
        }

        // Выключены в Windows — наш выключатель ничего не решает, и сказать
        // это надо здесь же, а не оставлять человека щёлкать без толку.
        if (!systemAnimations)
        {
            AnimationsNote.Text = "Выключены в Windows: Параметры → Специальные возможности → Визуальные эффекты.";
            AnimationsNote.Visibility = Visibility.Visible;
        }
        else
        {
            AnimationsNote.Visibility = Visibility.Collapsed;
        }
    }

    private void OnAnimationSpeedChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_showingLook || AnimationSpeedText is null || AnimationSpeedReset is null)
            return;

        double speed = AppSettings.ClampAnimationSpeed(e.NewValue);
        AnimationSpeedText.Text = FormatAnimationSpeed(speed);
        AnimationSpeedReset.IsEnabled = Math.Abs(speed - AppSettings.DefaultAnimationSpeed) > 0.005;

        // Применяем мгновенно в памяти, чтобы человек сразу ощутил скорость,
        // а запись на диск сглаживаем коротким дебаунсом (сброс при уходе со вкладки).
        Motion.SetLiveSpeed(speed);
        _pendingSpeedSave = speed;
        _speedSaveTimer.Stop();
        _speedSaveTimer.Start();
    }

    private void OnAnimationSpeedReset(object sender, RoutedEventArgs e)
    {
        AnimationSpeedSlider.Value = AppSettings.DefaultAnimationSpeed;
        Motion.SetLiveSpeed(AppSettings.DefaultAnimationSpeed);
        _pendingSpeedSave = AppSettings.DefaultAnimationSpeed;
        FlushAnimationSpeedSave();
    }

    private void FlushAnimationSpeedSave()
    {
        _speedSaveTimer.Stop();
        if (_pendingSpeedSave is not { } speed)
            return;

        _pendingSpeedSave = null;

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            if (Math.Abs(settings.AnimationSpeed - speed) > 0.001)
                (settings with { AnimationSpeed = speed }).Save(AppSettings.DefaultPath);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не удалось сохранить скорость анимаций: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>Колонок у сетки тем: шесть на обычном окне, девять на развёрнутом.</summary>
    private void OnThemeListSize(object sender, SizeChangedEventArgs e)
    {
        // Ширина списка — с полем справа у последней колонки (Margin −12). Замер
        // 08.11 снимком из теста: окно владельца — список 714, развёрнутое — 1138. На 116
        // выходит 6 и 9 колонок (владелец просил так), плитка 107 и 114 при
        // прежних 112 — рисунок почти не меняет размер.
        int columns = Math.Max(3, (int)Math.Floor(e.NewSize.Width / 116));

        if (ThemeList.Tag is not int known || known != columns)
            ThemeList.Tag = columns;
    }

    /// <summary>
    /// Меню «⋯» у тем: загрузить и выгрузить файлом, папка тем, удалить.
    /// </summary>
    /// <remarks>
    /// Удалить — только свою: встроенные едут с программой, и обновление
    /// вернуло бы их; своя уходит в корзину Windows (21.10).
    /// </remarks>
    private void OnThemeMore(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor)
            return;

        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

        menu.Items.Add(MenuEntry("\uE8E5", "Загрузить из файла…", () => OnImportTheme(anchor, e)));
        menu.Items.Add(MenuEntry("\uEDE1", "Выгрузить в файл…", () => OnExportTheme(anchor, e)));
        menu.Items.Add(MenuEntry("\uE838", "Папка тем", () => OnThemesFolder(anchor, e)));
        menu.Items.Add(new Separator());

        var delete = MenuEntry("\uE74D", "Удалить", () => OnDeleteTheme(anchor, e));
        bool fromMod = ThemeLoader.IsFromMod(Themes.Current);
        bool own = !ThemeLoader.Shipped.Contains(Themes.Current) && !fromMod;
        delete.IsEnabled = own;
        delete.ToolTip = own
            ? "Папка темы уйдёт в корзину Windows — оттуда её можно вернуть"
            : fromMod
                ? "Тема установлена модом — отключите или удалите мод в разделе «Моды»"
                : "Встроенные темы едут с программой и не удаляются";
        ToolTipService.SetShowOnDisabled(delete, true);
        menu.Items.Add(delete);

        menu.IsOpen = true;
    }

    private static MenuItem MenuEntry(string glyph, string text, Action act) =>
        ContextMenuItems.Entry(glyph, text, act);

    private void OnHomeWidth(object sender, RoutedEventArgs e)
    {
        try
        {
            FlushAnimationSpeedSave();
            // Для темы, что стоит сейчас (владелец 20.10: «добавь настройку для
            // каждой темы на весь экран главная или с тайлом»); совпал выбор
            // с задуманным темой — запись снимается, и тема решает сама.
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            bool wide = !settings.HomeWide(Themes.Current, Themes.WideHome);
            var next = settings.WithHomeWide(Themes.Current, wide, Themes.WideHome);

            next.Save(AppSettings.DefaultPath);
            HomeWidthSwitch.IsChecked = wide;
            HomeWidthWord.Text = wide ? "вкл." : "выкл.";

            // «Главная» читает это при каждом показе: перезапускать ничего не надо.
            Status.Text = wide
                ? "«Главная» с этой темой — на всю ширину окна."
                : "«Главная» с этой темой — карточки слева, картинка темы в карточке справа.";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось сохранить: " + ex.GetBaseException().Message;
        }
    }

    private void OnAnimations(object sender, RoutedEventArgs e)
    {
        try
        {
            FlushAnimationSpeedSave();
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings with { Animations = !settings.Animations };

            next.Save(AppSettings.DefaultPath);
            Motion.Refresh();

            // Живой фон темы — тоже движение: с выключенными анимациями стоит.
            BackdropVideo.Update();
            ShowAnimations(next);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось сохранить: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>Ступени плотности подложки меню трея, в процентах.</summary>
    private static readonly int[] TrayDensities = [100, 90, 80, 70, 60, 50, 40, 30];

    private void ShowTray(AppSettings settings)
    {
        _showingLook = true;

        try
        {
            TrayBlurSwitch.IsChecked = settings.TrayBlur;
            TrayBlurWord.Text = settings.TrayBlur ? "вкл." : "выкл.";

            TrayDensityChoice.ItemsSource = TrayDensities
                .Select(d => d == 100 ? "Сплошная" : $"{d} %")
                .ToList();

            TrayDensityChoice.SelectedIndex = TrayDensities
                .Select((d, i) => (Distance: Math.Abs(d - settings.TrayDensity), Index: i))
                .MinBy(x => x.Distance).Index;
        }
        finally
        {
            _showingLook = false;
        }
    }

    // Тему не пересобираем: меню читает настройки само при каждом открытии.
    private void OnTrayBlur(object sender, RoutedEventArgs e)
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        SaveTray(settings with { TrayBlur = !settings.TrayBlur });
    }

    private void OnTrayDensity(object sender, SelectionChangedEventArgs e)
    {
        if (_showingLook || TrayDensityChoice.SelectedIndex is not (>= 0 and var i) || i >= TrayDensities.Length)
            return;

        SaveTray(AppSettings.Load(AppSettings.DefaultPath) with { TrayDensity = TrayDensities[i] });
    }

    private void SaveTray(AppSettings settings)
    {
        try
        {
            _speedSaveTimer.Stop();
            if (_pendingSpeedSave is { } speed)
            {
                _pendingSpeedSave = null;
                settings = settings with { AnimationSpeed = speed };
            }
            settings.Save(AppSettings.DefaultPath);
            ShowTray(settings);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось сохранить: " + ex.GetBaseException().Message;
        }
    }

    private bool _showingLook;

    /// <summary>Настройки оформления — только если у темы есть картинка фона.</summary>
    private void ShowLook(AppSettings settings, Theme? theme)
    {
        bool hasBackground = theme?.Background is not null;

        LookPanel.Visibility = hasBackground ? Visibility.Visible : Visibility.Collapsed;
        LookNone.Visibility = hasBackground ? Visibility.Collapsed : Visibility.Visible;

        BackgroundSwitch.IsChecked = settings.ThemeBackgroundShown;
        BackgroundWord.Text = settings.ThemeBackgroundShown ? "вкл." : "выкл.";
        BlurSwitch.IsChecked = settings.ThemeBlur;
        BlurWord.Text = settings.ThemeBlur ? "вкл." : "выкл.";

        // Размытию и затемнению без картинки делать нечего — видны,
        // но приглушены (без двойного Opacity на ComboBox).
        BlurRow.IsEnabled = settings.ThemeBackgroundShown;
        DimRow.IsEnabled = settings.ThemeBackgroundShown;
        DimRow.Opacity = 1.0;

        _showingLook = true;
        DimChoice.SelectedIndex = Math.Clamp(settings.ThemeDimSteps, 0, 2);
        _showingLook = false;
    }

    private const string ThemeFont = "Как в теме";

    /// <summary>Шрифт в списке: имя и само начертание — выбирают глазами.</summary>
    public sealed record FontItem(string Name, FontFamily Family)
    {
        public override string ToString() => Name;
    }

    /// <summary>
    /// Установленные шрифты и встроенные (<see cref="BundledFonts"/>) — один раз
    /// на запуск: перечень не меняется, а читается долго.
    /// </summary>
    /// <remarks>
    /// Встроенный стоит вместо установленного с тем же именем: тогда выбор
    /// «Manrope» значит одно и то же у всех, а не версию, что лежит у кого-то
    /// в Windows.
    /// </remarks>
    /// <summary>Все системные шрифты Windows — общий ленивый кэш для «Оформления» и редактора тем.</summary>
    internal static readonly Lazy<IReadOnlyList<FontItem>> RawSystemFonts = new(() =>
        Fonts.SystemFontFamilies
            .Where(f => !string.IsNullOrWhiteSpace(f.Source) && !SystemFontGuard.IsUnsafeSystemFamily(f))
            .GroupBy(f => f.Source, StringComparer.OrdinalIgnoreCase)
            .Select(g => new FontItem(g.Key, g.First()))
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList());

    internal static Lazy<IReadOnlyList<FontItem>> AllFonts => SystemFonts;

    private static readonly Lazy<IReadOnlyList<FontItem>> SystemFonts = new(() =>
        RawSystemFonts.Value
            .Where(f => BundledFonts.Find(f.Name) is null)
            .Concat(BundledFonts.Names.Select(n => new FontItem(n, BundledFonts.Find(n)!)))
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList());

    /// <summary>Списки шрифтов и размеров — с выбранным сейчас.</summary>
    private void ShowFonts(AppSettings settings)
    {
        _showingLook = true;

        try
        {
            var fonts = new List<FontItem> { new(ThemeFont, (FontFamily)FindResource("UiFont")) };
            fonts.AddRange(SystemFonts.Value);

            UiFontChoice.ItemsSource = fonts;
            UiFontChoice.SelectedItem = fonts.FirstOrDefault(f =>
                string.Equals(f.Name, settings.UiFont, StringComparison.OrdinalIgnoreCase)) ?? fonts[0];

            var scales = Appearance.Scales.Select(s => $"{s * 100:0} %").ToList();
            ScaleChoice.ItemsSource = scales;

            int nearest = Appearance.Scales
                .Select((s, i) => (Distance: Math.Abs(s - settings.UiScale), Index: i))
                .MinBy(x => x.Distance).Index;

            ScaleChoice.SelectedIndex = nearest;
        }
        finally
        {
            _showingLook = false;
        }
    }

    private void OnFontChoice(object sender, SelectionChangedEventArgs e)
    {
        if (_showingLook)
            return;

        static string? Pick(ComboBox box) =>
            box.SelectedItem is FontItem { Name: var name } && name != ThemeFont ? name : null;

        var scale = ScaleChoice.SelectedIndex is int i && i >= 0 && i < Appearance.Scales.Count
            ? Appearance.Scales[i]
            : 1.0;

        ApplyLook(AppSettings.Load(AppSettings.DefaultPath) with
        {
            UiFont = Pick(UiFontChoice),
            UiScale = scale,
        });
    }

    private void OnLook(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key })
            return;

        var settings = AppSettings.Load(AppSettings.DefaultPath);

        ApplyLook(key == "blur"
            ? settings with { ThemeBlur = !settings.ThemeBlur }
            : settings with { ThemeBackgroundShown = !settings.ThemeBackgroundShown });
    }

    private void OnDim(object sender, SelectionChangedEventArgs e)
    {
        if (_showingLook || DimChoice.SelectedIndex < 0)
            return;

        ApplyLook(AppSettings.Load(AppSettings.DefaultPath) with { ThemeDimSteps = DimChoice.SelectedIndex });
    }

    /// <summary>Записывает и сразу применяет: тема пересобирается с новыми настройками.</summary>
    private void ApplyLook(AppSettings settings)
    {
        try
        {
            _speedSaveTimer.Stop();
            if (_pendingSpeedSave is { } speed)
            {
                _pendingSpeedSave = null;
                settings = settings with { AnimationSpeed = speed };
            }
            settings.Save(AppSettings.DefaultPath);

            var result = Themes.Apply(Themes.Current, settings);

            Status.Text = result.Ok
                ? string.Empty
                : "Тема не применилась с этими настройками: " + string.Join("; ", result.Problems.Take(2));

            ShowTheme(settings);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось применить: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Применяет тему сразу, без перезапуска.
    /// </summary>
    /// <remarks>
    /// Подменяется один словарь ресурсов, а стили опираются только на его
    /// ключи. Записывается в настройки только применившаяся тема: иначе
    /// следующий запуск молча открылся бы встроенной, а в настройках
    /// значилась бы та, что не прошла проверку.
    /// </remarks>
    private void OnTheme(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        try
        {
            var result = Themes.Apply(id);

            var settings = AppSettings.Load(AppSettings.DefaultPath);

            if (result.Ok)
            {
                settings = settings with { Theme = id };
                settings.Save(AppSettings.DefaultPath);

                Status.Text = string.Empty;
            }
            else
            {
                Status.Text = $"Тема «{id}» не применена: {string.Join("; ", result.Problems.Take(3))}"
                    + (result.Problems.Count > 3 ? $" и ещё {result.Problems.Count - 3}." : ".");
            }

            ShowTheme(settings);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось сменить тему: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>Тема, выбранная сейчас, — с чего начинает редактор.</summary>
    private static Theme? CurrentTheme()
    {
        var load = ThemeLoader.Load(Themes.Current);

        return load.Theme ?? ThemeLoader.Load(Themes.DefaultId).Theme;
    }

    private void OnCreateTheme(object sender, RoutedEventArgs e) => OpenEditor(editing: false);

    private void OnEditTheme(object sender, RoutedEventArgs e) => OpenEditor(editing: true);

    /// <summary>
    /// Редактор темы. «Изменить» у встроенной ведёт себя как «Создать»:
    /// встроенные не перезаписываются, и сказать это лучше заранее.
    /// </summary>
    private void OpenEditor(bool editing)
    {
        if (CurrentTheme() is not { } theme)
        {
            Status.Text = "Не нашлось темы, с которой начать: папки themes нет рядом с программой.";
            return;
        }

        bool readOnly = ThemeLoader.Shipped.Contains(theme.Id) || ThemeLoader.IsFromMod(theme.Id);

        var window = new ThemeEditorWindow(theme, editing && !readOnly ? theme.Id : null)
        {
            Owner = Window.GetWindow(this),
        };

        if (window.ShowDialog() == true && window.SavedId is { } id)
        {
            Status.Text = window.SavedAsCopy
                ? $"Правка не читается — сохранена черновиком в themes\\{id}, рабочая тема не тронута."
                : editing && readOnly
                    ? $"Исходная тема не меняется — правка сохранена копией: themes\\{id}."
                    : $"Сохранено в themes\\{id} и применено.";
        }

        _loadedThemes = null;
        ShowTheme(AppSettings.Load(AppSettings.DefaultPath));
    }

    /// <summary>
    /// Удаляет тему, что стоит сейчас, — свою, не встроенную (владелец 21.10).
    /// </summary>
    /// <remarks>
    /// Сперва ставится тёмная: тема с живым фоном держит свой ролик открытым,
    /// и папку с ним Windows удалить не дала бы. Папка — в корзину
    /// (<see cref="ThemeWriter.Delete"/>), спросив перед этим.
    /// </remarks>
    private void OnDeleteTheme(object sender, RoutedEventArgs e)
    {
        var id = Themes.Current;

        if (ThemeLoader.Shipped.Contains(id))
        {
            Status.Text = "Встроенные темы едут с программой и не удаляются.";
            return;
        }

        if (ThemeLoader.IsFromMod(id))
        {
            Status.Text = "Эта тема установлена модом — отключите или удалите мод в разделе «Моды».";
            return;
        }

        var name = CurrentTheme()?.Name ?? id;
        var owner = Window.GetWindow(this);
        var prompt = $"Удалить тему «{name}»?\n\nПапка themes\\{id} уйдёт в корзину Windows — оттуда её можно вернуть. Вместо неё встанет тёмная.";

        if (!ConfirmDialog.Ask(owner ?? (DependencyObject)this, "Удалить тему", prompt, "Удалить", "Отмена", ConfirmTone.Danger, destructive: true))
            return;

        _loadedThemes = null;

        try
        {
            Themes.Apply(Themes.DefaultId);
            AppSettings.Load(AppSettings.DefaultPath).WithoutTheme(id).Save(AppSettings.DefaultPath);
            ThemeWriter.Delete(id);

            Status.Text = $"Тема «{name}» удалена — папка в корзине. Стоит тёмная.";
        }
        catch (Exception ex)
        {
            Status.Text = "Удалить не вышло: " + ex.GetBaseException().Message;
        }

        ShowTheme(AppSettings.Load(AppSettings.DefaultPath));
    }

    private void OnExportTheme(object sender, RoutedEventArgs e)
    {
        var id = Themes.Current;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Выгрузить тему",
            FileName = $"netzapret-{id}.zip",
            Filter = "Тема NetZapret (*.zip)|*.zip",
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        try
        {
            ThemeWriter.Export(id, dialog.FileName);
            Status.Text = $"Тема выгружена: {dialog.FileName}. Её можно передать — загружается кнопкой «Загрузить из файла…».";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось выгрузить: " + ex.GetBaseException().Message;
        }
    }

    private void OnImportTheme(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Загрузить тему",
            Filter = "Тема NetZapret (*.zip)|*.zip",
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        try
        {
            var id = ThemeWriter.Import(dialog.FileName);
            var load = ThemeLoader.Load(id);

            Status.Text = load.Ok
                ? $"Загружена «{load.Theme!.Name}» — выберите её плиткой."
                : $"Загружена в themes\\{id}, но не применится: {string.Join("; ", load.Problems.Take(2))}.";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось загрузить: " + ex.GetBaseException().Message;
        }

        _loadedThemes = null;
        ShowTheme(AppSettings.Load(AppSettings.DefaultPath));
    }

    private void OnThemesFolder(object sender, RoutedEventArgs e) =>
        ShellOpen.OpenFolder(ThemeLoader.DefaultRoot, this,
            ex => Status.Text = "Не удалось открыть папку тем: " + ex.GetBaseException().Message);

}

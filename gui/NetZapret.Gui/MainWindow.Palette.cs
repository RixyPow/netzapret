using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Gui.Views;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>Строка палитры: что сделать, в каком разделе и что для этого сделать окну.</summary>
internal sealed record PaletteRow(string Text, string Where, string Glyph, Geometry? Shape, Action Act, ImageSource? Image = null);

/// <summary>
/// Поиск «Что нужно сделать?» (Ctrl+K) и меню, свёрнутое до значков.
/// </summary>
/// <remarks>
/// 11.11, по образцу стенда разработчика: поиск по задачам разделов
/// (<see cref="TaskCatalog"/>, сопоставление слов — <see cref="TaskSearch"/>),
/// а вписанный сайт — сразу двумя делами: проверить его и показать его маршрут.
/// </remarks>
public partial class MainWindow
{
    /// <summary>Ширина меню: обычная и свёрнутого до значков.</summary>
    private const double RailWide = 236;

    private const double RailNarrow = 66;

    private bool _railCompact;
    private int _railAnimGen;
    private bool _railAnimating;
    private RectangleGeometry? _railClip;
    private bool _paletteClosing;
    private int _paletteAnimGen;

    internal bool IsRailAnimating => _railAnimating;

    private void OnPaletteOpen(object sender, RoutedEventArgs e) => OpenPalette();

    /// <summary>
    /// Открывает палитру строкой ввода поверх строки поиска в меню.
    /// </summary>
    /// <remarks>
    /// Координаты — в сетке окна (Root), там же, где лежит слой палитры:
    /// масштаб окна из «Оформления» они переживают сами.
    /// </remarks>
    private void OpenPalette()
    {
        // Мастер первого запуска — во всё окно, меню нет, и искать в нём нечего.
        if (RailBorder.Visibility != Visibility.Visible)
            return;

        PendingBar.ClosePopover();

        _paletteAnimGen++;
        _paletteClosing = false;

        var at = SearchButton.TranslatePoint(new Point(0, 0), Root);

        PaletteBox.Width = Math.Max(320, Math.Min(560, Root.ActualWidth - at.X - 24));
        PaletteBox.Margin = new Thickness(at.X, at.Y, 0, 0);
        PaletteList.MaxHeight = Math.Max(160, Root.ActualHeight - at.Y - 100);

        PaletteInput.Text = string.Empty;
        ShowPalette(string.Empty);
        PaletteLayer.IsHitTestVisible = true;
        PaletteLayer.Visibility = Visibility.Visible;
        Motion.PopupOpen(PaletteBox, PaletteSlide, fromY: -8, ms: 160);

        Dispatcher.BeginInvoke(() =>
        {
            PaletteInput.Focus();
            Keyboard.Focus(PaletteInput);
        }, DispatcherPriority.Input);
    }

    private void ClosePalette()
    {
        int gen = ++_paletteAnimGen;
        PaletteInput.Text = string.Empty;

        if (PaletteLayer.Visibility != Visibility.Visible)
        {
            _paletteClosing = false;
            PaletteLayer.IsHitTestVisible = false;
            return;
        }

        // Отключаем попадание кликов на время затухания, чтобы быстрый повторный
        // щелчок или Enter не запускал выбранный пункт дважды.
        PaletteLayer.IsHitTestVisible = false;

        if (!Motion.Enabled || !IsLoaded)
        {
            _paletteClosing = false;
            PaletteBox.BeginAnimation(OpacityProperty, null);
            PaletteBox.Opacity = 1;
            PaletteSlide.BeginAnimation(TranslateTransform.YProperty, null);
            PaletteSlide.Y = 0;
            PaletteLayer.Visibility = Visibility.Collapsed;
            return;
        }

        _paletteClosing = true;
        var duration = Motion.ScaleDuration(Motion.PopupCloseMs);

        // Без FillBehavior.Stop: Completed снимает часы и сразу сворачивает PaletteLayer,
        // исключая однокадровую вспышку возврата к Opacity=1.
        var fade = new System.Windows.Media.Animation.DoubleAnimation(PaletteBox.Opacity, 0, duration)
        {
            EasingFunction = Motion.EaseIn,
        };
        var lift = new System.Windows.Media.Animation.DoubleAnimation(PaletteSlide.Y, -6, duration)
        {
            EasingFunction = Motion.EaseIn,
        };
        lift.Freeze();

        fade.Completed += (_, _) =>
        {
            if (_paletteAnimGen != gen)
                return;

            _paletteClosing = false;
            PaletteBox.BeginAnimation(OpacityProperty, null);
            PaletteBox.Opacity = 1;
            PaletteSlide.BeginAnimation(TranslateTransform.YProperty, null);
            PaletteSlide.Y = 0;
            PaletteLayer.Visibility = Visibility.Collapsed;
        };

        PaletteBox.BeginAnimation(OpacityProperty, fade);
        PaletteSlide.BeginAnimation(TranslateTransform.YProperty, lift);
    }

    /// <summary>Строки палитры для запроса: дела с сайтом — первыми, затем задачи разделов.</summary>
    private void ShowPalette(string query)
    {
        var rows = new List<PaletteRow>();

        // Сайт в запросе — слово с точкой, хоть «youtube.com», хоть «проверить youtube.com».
        // Остальные слова ищут задачи как обычно.
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var siteWord = words.FirstOrDefault(w => w.Contains('.'));

        if (siteWord is not null && SiteFixer.HostOf(siteWord) is { } host)
        {
            rows.Add(Row($"Проверить {host}", "check", () => CheckHost(host)));
            rows.Add(Row($"Показать маршрут {host}", "routes", () => RevealRoute(host)));
            query = string.Join(' ', words.Where(w => w != siteWord));
        }

        if (siteWord is null || query.Trim().Length > 0)
        {
            foreach (var task in TaskSearch.Find(TaskCatalog.All, t => t.Text, t => $"{SectionTitle(t.Section)} {t.Keywords}", query))
            {
                var captured = task;
                Action act = string.Equals(captured.Action, "inbox", StringComparison.Ordinal)
                    ? OpenInbox
                    : () => Open(captured.Section);
                rows.Add(Row(captured.Text, captured.Section, act));
            }

            // Вкладки и задачи активных модов в поиске Ctrl+K.
            foreach (var tab in TaskSearch.Find(Mods.ModRuntime.Current.ActiveTabs, t => t.Title, t => $"{t.ModName} мод", query))
                rows.Add(RowFromModIcon(tab.Title, tab.ModName, tab.Icon, () => Open(tab.SectionKey)));

            foreach (var reg in TaskSearch.Find(Mods.ModRuntime.Current.ActiveSearchTasks, t => t.Task.Title, t => $"{t.ModName} {t.Task.SectionLabel} {t.Task.Keywords}", query))
            {
                var captured = reg;
                var icon = captured.Task.Icon ?? captured.FallbackIcon ?? ModApi.ModIcon.FromGlyph(Mods.ModRuntime.DefaultModGlyph);
                rows.Add(RowFromModIcon(
                    captured.Task.Title,
                    captured.Task.SectionLabel ?? captured.ModName,
                    icon,
                    () => Mods.ModRuntime.Current.InvokeSafe(captured.ModId, captured.Task.Title, captured.Task.OnSelect)));
            }
        }

        PaletteList.ItemsSource = rows;
        PaletteList.SelectedIndex = rows.Count > 0 ? 0 : -1;
        PaletteList.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PaletteEmpty.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

        if (rows.Count > 0)
            PaletteList.ScrollIntoView(rows[0]);
    }

    /// <summary>Строка палитры со значком и названием раздела — теми же, что в меню.</summary>
    private PaletteRow Row(string text, string section, Action act)
    {
        var item = RailItem(section);

        return new PaletteRow(
            text,
            SectionTitle(section),
            item is null ? string.Empty : MenuIcon.GetGlyph(item) ?? string.Empty,
            item is null ? null : MenuIcon.GetShape(item),
            act,
            item is null ? null : MenuIcon.GetImage(item));
    }

    private static PaletteRow RowFromModIcon(string text, string where, ModApi.ModIcon icon, Action act) =>
        new(
            text,
            where,
            icon.Kind == ModApi.ModIconKind.Glyph ? icon.Glyph ?? string.Empty : string.Empty,
            icon.Kind == ModApi.ModIconKind.Geometry ? icon.Geometry : null,
            act,
            icon.Kind == ModApi.ModIconKind.Image ? icon.Image : null);

    private RadioButton? RailItem(string section) =>
        Rail.Children.OfType<RadioButton>().FirstOrDefault(r => r.Tag as string == section);

    private string SectionTitle(string section) => RailItem(section)?.Content as string ?? section;

    private void Pick(PaletteRow? row)
    {
        if (row is null)
            return;

        ClosePalette();
        row.Act();
    }

    /// <summary>
    /// Проверить сайт в «Проверке блокировок» — тем же путём, что Enter в её поиске.
    /// </summary>
    /// <remarks>
    /// Раздел на экране — сразу ему; иначе заявкой: раздел создаётся заново при
    /// переходе, и проверку он начнёт, когда встанет (<see cref="CheckView.PendingHost"/>).
    /// </remarks>
    private void CheckHost(string host)
    {
        if (Section.Visibility == Visibility.Visible && Section.Content is CheckView shown)
        {
            shown.CheckHost(host);
            return;
        }

        CheckView.PendingHost = host;
        Open("check");
    }

    /// <summary>Показать в «Маршрутах» часть, чьё правило решает это имя, — как щелчок по имени в проверке.</summary>
    private void RevealRoute(string host)
    {
        if (RoutesHost.Visibility == Visibility.Visible)
        {
            RoutesView.Shared(RoutesHost).RevealNow(host);
            return;
        }

        RoutesView.PendingReveal = host;
        Open("routes");
    }

    private void OnPaletteText(object sender, TextChangedEventArgs e)
    {
        if (PaletteLayer.Visibility == Visibility.Visible && !_paletteClosing)
            ShowPalette(PaletteInput.Text);
    }

    /// <summary>Стрелки ходят по списку, не уводя ввод из строки; Enter — выбранное.</summary>
    private void OnPaletteKey(object sender, KeyEventArgs e)
    {
        if (_paletteClosing)
            return;

        int count = PaletteList.Items.Count;

        switch (e.Key)
        {
            case Key.Down when count > 0:
                PaletteList.SelectedIndex = Math.Min(PaletteList.SelectedIndex + 1, count - 1);
                PaletteList.ScrollIntoView(PaletteList.SelectedItem);
                e.Handled = true;
                break;

            case Key.Up when count > 0:
                PaletteList.SelectedIndex = Math.Max(PaletteList.SelectedIndex - 1, 0);
                PaletteList.ScrollIntoView(PaletteList.SelectedItem);
                e.Handled = true;
                break;

            case Key.Enter:
                Pick(PaletteList.SelectedItem as PaletteRow);
                e.Handled = true;
                break;
        }
    }

    /// <summary>Мышь ведёт выбор за собой — подсвечена всегда одна строка, та, что выберет Enter.</summary>
    private void OnPaletteHover(object sender, MouseEventArgs e)
    {
        if (sender is ListBoxItem item)
            item.IsSelected = true;
    }

    private void OnPaletteClick(object sender, MouseButtonEventArgs e)
    {
        if (_paletteClosing)
            return;

        if (ItemsControl.ContainerFromElement(PaletteList, e.OriginalSource as DependencyObject) is ListBoxItem item)
            Pick(item.DataContext as PaletteRow);
    }

    /// <summary>Щелчок мимо карточки закрывает палитру.</summary>
    private void OnPaletteBackdrop(object sender, MouseButtonEventArgs e)
    {
        if (_paletteClosing)
            return;

        if (e.OriginalSource == PaletteLayer)
            ClosePalette();
    }

    /// <summary>Ctrl+K — открыть и закрыть палитру откуда угодно; Esc — закрыть.</summary>
    private void OnWindowKey(object sender, KeyEventArgs e)
    {
        bool open = PaletteLayer.Visibility == Visibility.Visible && !_paletteClosing;

        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;

            if (open)
                ClosePalette();
            else
                OpenPalette();
        }
        else if (e.Key == Key.Escape && open)
        {
            e.Handled = true;
            ClosePalette();
        }
        else if (e.Key == Key.Escape && InboxLayer.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseInbox();
        }
        else if (e.Key == Key.Escape && PendingBar.IsPopoverOpen)
        {
            e.Handled = true;
            PendingBar.ClosePopover();
        }
    }

    /// <summary>
    /// Эмблема сворачивает и разворачивает меню (13.11, владелец; 12.11 она
    /// вела на «Главную», та — первым пунктом меню).
    /// </summary>
    private void OnLogoClick(object sender, MouseButtonEventArgs e) => SetRail(!_railCompact);

    private void OnLogoKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
        {
            e.Handled = true;
            SetRail(!_railCompact);
        }
    }

    private void OnRailToggle(object sender, RoutedEventArgs e) => SetRail(!_railCompact);

    /// <summary>Свернуть или развернуть меню — с движением — и запомнить.</summary>
    private void SetRail(bool compact)
    {
        ApplyRail(compact, animate: true);

        try
        {
            (AppSettings.Load(AppSettings.DefaultPath) with { RailCompact = compact }).Save(AppSettings.DefaultPath);
        }
        catch (Exception)
        {
            // Не записалось — меню свёрнуто до конца работы окна,
            // а при следующем запуске встанет как было. Ради этого не мешать.
        }
    }

    /// <summary>Сворачивание и разворот меню — базовая длительность движения при 1,0×.</summary>
    private const int RailMotionMs = 220;

    /// <summary>
    /// Меню во всю ширину или только значками.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 13.11 (владелец, два снимка поверх друг друга): при сворачивании ничего
    /// не сдвигается — ни значки, ни эмблема, ни поиск. Всё в меню стоит на одной
    /// оси (x 33): подложки пунктов и строка поиска с 8, значки с 24, эмблема
    /// с 13; свёрнутое меню — 66, ровно вдвое этой оси (было 58 — владелец
    /// попросил шире). Сворачивание только отрезает полосу
    /// справа и прячет подписи — до 13.11 свёрнутое меню было 72 и ставило
    /// значки посередине, и они съезжали на 7 точек вправо, эмблема — влево.
    /// </para>
    /// <para>
    /// Движение — шириной полосы (220 мс): разворот сразу показывает подписи,
    /// и полоса открывает их, как шторка; сворачивание прячет подписи в конце.
    /// Повторный клик на лету отменяет прежний Completed по поколению и мягко
    /// разворачивает движение обратно от текущей ширины без «залипания».
    /// </para>
    /// </remarks>
    internal void ApplyRail(bool compact, bool animate = false)
    {
        _railCompact = compact;
        int gen = ++_railAnimGen;

        double target = compact ? RailNarrow : RailWide;
        double current = _railAnimating && _railClip is not null
            ? _railClip.Rect.Width
            : (RailBorder.ActualWidth > 0 ? RailBorder.ActualWidth : RailBorder.Width);
        bool moving = animate && Motion.Enabled && RailBorder.IsLoaded && Math.Abs(current - target) > 1;

        RailBorder.ClipToBounds = true;

        if (!compact || !moving)
            ShowRailParts(compact);

        if (!moving)
        {
            FinishRailAnimation(target);
            return;
        }

        // GPU-переход без покадровой анимации Width: максимум одна перекладка содержимого
        // вместо 15–30 (особенно заметно в «Маршрутах» с сотней карточек MasonryPanel + Glass).
        _railAnimating = true;
        double clipH = Math.Max(4096, Root.ActualHeight + 256);

        // Держим полосу 236 на время шторки, чтобы подписи не дёргались, пока клип едет.
        RailBorder.BeginAnimation(WidthProperty, null);
        RailBorder.Width = RailWide;

        // В обоих направлениях держим RailSpacer = RailNarrow во время движения:
        // при сворачивании SectionArea расширяется один раз сразу и мягко въезжает влево
        // с (current - 66) до 0; при развороте уже широкая область едет вправо до +170,
        // а на Completed RailSpacer одним шагом фиксируется на 236.
        RailSpacer.Width = RailNarrow;

        _railClip ??= new RectangleGeometry();
        _railClip.BeginAnimation(RectangleGeometry.RectProperty, null);
        _railClip.Rect = new Rect(0, 0, current, clipH);
        RailBorder.Clip = _railClip;

        RailEdge.Visibility = Visibility.Visible;
        RailEdgeSlide.BeginAnimation(TranslateTransform.XProperty, null);
        RailEdgeSlide.X = current - 1.5;

        double sectionFrom = current - RailNarrow;
        double sectionTo = target - RailNarrow;
        SectionSlide.BeginAnimation(TranslateTransform.XProperty, null);
        SectionSlide.X = sectionFrom;

        var railMotion = Motion.ScaleDuration(RailMotionMs);

        var clipAnim = new System.Windows.Media.Animation.RectAnimation(
            new Rect(0, 0, current, clipH),
            new Rect(0, 0, target, clipH),
            railMotion)
        {
            EasingFunction = Motion.EaseOut,
        };

        var edgeAnim = new System.Windows.Media.Animation.DoubleAnimation(
            current - 1.5, target - 1.5, railMotion)
        {
            EasingFunction = Motion.EaseOut,
        };
        edgeAnim.Freeze();

        var sectionAnim = new System.Windows.Media.Animation.DoubleAnimation(
            sectionFrom, sectionTo, railMotion)
        {
            EasingFunction = Motion.EaseOut,
        };
        sectionAnim.Freeze();

        clipAnim.Completed += (_, _) =>
        {
            if (_railAnimGen != gen)
                return;

            FinishRailAnimation(target);

            if (compact)
                ShowRailParts(true);
        };

        _railClip.BeginAnimation(RectangleGeometry.RectProperty, clipAnim);
        RailEdgeSlide.BeginAnimation(TranslateTransform.XProperty, edgeAnim);
        SectionSlide.BeginAnimation(TranslateTransform.XProperty, sectionAnim);
    }

    private void FinishRailAnimation(double target)
    {
        _railAnimating = false;

        if (_railClip is not null)
            _railClip.BeginAnimation(RectangleGeometry.RectProperty, null);

        RailBorder.Clip = null;
        RailBorder.BeginAnimation(WidthProperty, null);
        RailBorder.Width = target;
        RailSpacer.Width = target;

        RailEdgeSlide.BeginAnimation(TranslateTransform.XProperty, null);
        RailEdgeSlide.X = 0;
        RailEdge.Visibility = Visibility.Collapsed;

        SectionSlide.BeginAnimation(TranslateTransform.XProperty, null);
        SectionSlide.X = 0;
    }

    /// <summary>Подписи и то, что в свёрнутом меню не помещается; места значков не трогает.</summary>
    internal void ShowRailParts(bool compact)
    {
        _railCompact = compact;
        RailCompact.SetIsOn(RailBorder, compact);
        PendingBar.SetCompact(compact);

        LogoText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        RailCollapse.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        LogoMark.ToolTip = compact ? "Развернуть меню" : "Свернуть меню";

        // Отступ эмблемы до имени — только при имени: в свёрнутом меню колонке
        // эмблемы не хватало места, и раскладка срезала ей правые углы (13.11).
        LogoMark.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 13, 0);

        SearchLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SearchChip.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SearchButton.Margin = compact ? new Thickness(8, 0, 8, 10) : new Thickness(8, 0, 10, 10);

        // Лупе в свёрнутой строке поля 16 по краям оставляют 14,6 на знак в 14,4,
        // и раскладка срезала ей край (12,8 из 14,4 при 125 %, 13.11). Правое
        // поле она может занять — лупа стоит слева и с места не сдвигается.
        SearchContent.Margin = compact ? new Thickness(0, 0, -12, 0) : new Thickness(0);

        foreach (var item in Rail.Children.OfType<RadioButton>())
        {
            item.ToolTip = compact
                ? item.Content
                : item.Tag is string tag && tag.StartsWith("mod:", StringComparison.Ordinal)
                    ? Mods.ModRuntime.Current.FindTab(tag)?.Tooltip
                    : null;
        }

        foreach (var button in Rail.Children.OfType<Button>())
        {
            button.ToolTip = compact
                ? button.Content
                : button.Tag is string tag && tag.StartsWith("modbtn:", StringComparison.Ordinal)
                    ? Mods.ModRuntime.Current.ActiveRailButtons
                        .FirstOrDefault(r => string.Equals($"modbtn:{r.ModId}:{r.Button.Id}", tag, StringComparison.Ordinal))
                        ?.Button.Tooltip
                    : null;
        }
    }
}

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.PendingChanges;
using NetZapret.Core.Themes;
using NetZapret.Core.Updates;
using NetZapret.Gui.Views;
using NetZapret.Zapret;
using Xunit;
using NetZapret.Supervisor;
using Path = System.IO.Path;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Регрессионные проверки Волны 3: рендер, кэширование кистей/иконок/геометрий,
/// освобождение исходных потоков обоев, живое переключение темы и полировка анимаций.
/// </summary>
public sealed class AuditWave3GuiTests
{
    private static void Pump(int ms = 30)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
    }

    private static Window HostOffscreen(UIElement content, double width = 1000, double height = 700)
    {
        var window = new Window
        {
            Width = width,
            Height = height,
            Left = -6000,
            Top = 0,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            UseLayoutRounding = true,
            Content = content,
        };
        window.Show();
        Pump(40);
        return window;
    }

    private static T? FindDescendant<T>(DependencyObject root, Func<T, bool>? predicate = null)
        where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && (predicate is null || predicate(match)))
                return match;

            if (FindDescendant(child, predicate) is { } deeper)
                return deeper;
        }

        return null;
    }

    [Fact]
    public void Chevrons_Turn_animates_on_first_click_from_frozen_style_transform_and_snaps_when_disabled()
    {
        Sta.Run(() =>
        {
            var arrow = new System.Windows.Shapes.Path
            {
                Style = (Style)Application.Current.FindResource("Chevron"),
            };
            var window = HostOffscreen(arrow, 120, 120);

            try
            {
                // Стиль ставит замороженный RotateTransform(0).
                var styleTransform = Assert.IsType<RotateTransform>(arrow.RenderTransform);
                Assert.True(styleTransform.IsFrozen);
                Assert.Equal(0, styleTransform.Angle);

                Motion.OverrideForTests = true;
                Chevrons.Turn(arrow, open: true);

                var active = Assert.IsType<RotateTransform>(arrow.RenderTransform);
                Assert.False(active.IsFrozen);
                Assert.True(active.HasAnimatedProperties,
                    "Первый щелчок по шеврону с замороженным RotateTransform из стиля обязан запускать анимацию.");

                // При выключенных анимациях — мгновенный переход без активных часов.
                Motion.OverrideForTests = false;
                Chevrons.Turn(arrow, open: false);

                Assert.False(active.HasAnimatedProperties);
                Assert.Equal(Chevrons.Shut, active.Angle);
            }
            finally
            {
                Motion.OverrideForTests = null;
                window.Hide();
            }
        });
    }

    [Fact]
    public void ControlsMotion_Expander_collapse_cancels_in_flight_ExpandSite_reveal()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = true;
            Window? window = null;
            try
            {
                var expander = new Expander
                {
                    Style = (Style)Application.Current.FindResource("GroupExpander"),
                    Header = "Раздел",
                    Content = new TextBlock { Text = "Содержимое" },
                    IsExpanded = false,
                };
                window = HostOffscreen(expander, 400, 260);
                Pump(30);

                expander.IsExpanded = true;
                Pump(20);

                var site = Assert.IsAssignableFrom<FrameworkElement>(expander.Template.FindName("ExpandSite", expander));
                Assert.True(site.HasAnimatedProperties);

                // Немедленное сворачивание на лету обязано снять анимацию проявления с ExpandSite.
                expander.IsExpanded = false;
                Pump(20);

                Assert.False(site.HasAnimatedProperties);
            }
            finally
            {
                Motion.OverrideForTests = null;
                window?.Hide();
            }
        });
    }

    [Fact]
    public void MainWindow_Palette_disables_hit_testing_and_ignores_input_during_close_animation()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = true;
            MainWindow? main = null;
            try
            {
                var settings = AppSettings.Fresh with { OnboardingDone = true, RailCompact = false };
                main = new MainWindow(settings, AppSettings.ReadResult.Read)
                {
                    Left = -6000,
                    Top = 0,
                    Width = 1100,
                    Height = 720,
                    ShowInTaskbar = false,
                };
                main.Show();
                Pump(50);

                var openPalette = typeof(MainWindow).GetMethod("OpenPalette", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var closePalette = typeof(MainWindow).GetMethod("ClosePalette", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var onKey = typeof(MainWindow).GetMethod("OnPaletteKey", BindingFlags.Instance | BindingFlags.NonPublic)!;

                openPalette.Invoke(main, null);
                Pump(30);

                Assert.Equal(Visibility.Visible, main.PaletteLayer.Visibility);
                Assert.True(main.PaletteLayer.IsHitTestVisible);

                // Подставляем контролируемую строку для проверки защиты от повторного запуска.
                int calls = 0;
                var rowType = typeof(MainWindow).Assembly.GetType("NetZapret.Gui.PaletteRow", throwOnError: true)!;
                var row = Activator.CreateInstance(rowType, "Тест", "Главная", "", null, new Action(() => calls++), null)!;
                main.PaletteList.ItemsSource = new[] { row };
                main.PaletteList.SelectedIndex = 0;

                closePalette.Invoke(main, null);

                // Сразу на старте 110-мс затухания клики и клавиши отключены.
                Assert.False(main.PaletteLayer.IsHitTestVisible);

                var enterArgs = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main)!, 0, Key.Enter)
                {
                    RoutedEvent = UIElement.PreviewKeyDownEvent,
                };
                onKey.Invoke(main, [main.PaletteInput, enterArgs]);
                Assert.Equal(0, calls);

                WaitUntil(() => main.PaletteLayer.Visibility == Visibility.Collapsed, maxMs: 2000);
                Assert.Equal(Visibility.Collapsed, main.PaletteLayer.Visibility);
            }
            finally
            {
                Motion.OverrideForTests = null;
                main?.Hide();
            }
        });
    }

    private static void WaitUntil(Func<bool> condition, int maxMs = 1500)
    {
        var until = DateTime.UtcNow.AddMilliseconds(maxMs);
        while (!condition() && DateTime.UtcNow < until)
            Pump(20);
    }

    [Fact]
    public void PendingChangesBar_disables_hit_testing_during_popover_close_and_exit()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-w3-pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var settingsPath = Path.Combine(dir, "netzapret.json");
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var snapshotPath = Path.Combine(dir, "running-snapshot.json");

            var initial = AppSettings.Fresh with { DirectDnsServer = "1.1.1.1", GameFilter = false };
            initial.Save(settingsPath);

            var service = new PendingChangesService(
                settingsPath,
                rulesPath,
                snapshotPath,
                liveSupervisorPid: () => 5555,
                restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")));
            service.InitializeOnStartup();

            (initial with { DirectDnsServer = "9.9.9.9", GameFilter = true }).Save(settingsPath);
            service.Refresh(force: true);
            Assert.Equal(PendingWidgetPhase.Dirty, service.Phase);

            Sta.Run(() =>
            {
                Motion.OverrideForTests = true;
                Window? window = null;
                try
                {
                    var bar = new PendingChangesBar();
                    bar.BindService(service);
                    window = HostOffscreen(bar, 260, 120);

                    var toggle = typeof(PendingChangesBar).GetMethod("OnTogglePopover", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var closeAnimated = typeof(PendingChangesBar).GetMethod("ClosePopoverAnimated", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var beginExit = typeof(PendingChangesBar).GetMethod("BeginExitAnimation", BindingFlags.Instance | BindingFlags.NonPublic)!;

                    toggle.Invoke(bar, [bar, new RoutedEventArgs()]);
                    Assert.True(bar.IsPopoverOpen);
                    Assert.True(bar.PopupSurface.IsHitTestVisible);

                    closeAnimated.Invoke(bar, [false]);
                    Assert.False(bar.PopupSurface.IsHitTestVisible);

                    WaitUntil(() => !bar.IsPopoverOpen);
                    Assert.False(bar.IsPopoverOpen);
                    // После закрытия Popup его собственное IsHitTestVisible может наследовать false,
                    // но локальное значение на PopupSurface сброшено в true и повторное открытие кликабельно.
                    Assert.Equal(true, bar.PopupSurface.ReadLocalValue(UIElement.IsHitTestVisibleProperty));

                    toggle.Invoke(bar, [bar, new RoutedEventArgs()]);
                    Assert.True(bar.IsPopoverOpen);
                    Assert.True(bar.PopupSurface.IsHitTestVisible);
                    bar.ClosePopover();
                    WaitUntil(() => !bar.IsPopoverOpen);

                    beginExit.Invoke(bar, [null]);
                    Assert.False(bar.BarVisualRoot.IsHitTestVisible);

                    WaitUntil(() => bar.BarVisualRoot.Visibility == Visibility.Collapsed);
                    Assert.Equal(Visibility.Collapsed, bar.BarVisualRoot.Visibility);
                    Assert.Equal(true, bar.BarVisualRoot.ReadLocalValue(UIElement.IsHitTestVisibleProperty));
                }
                finally
                {
                    Motion.OverrideForTests = null;
                    window?.Hide();
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ResolverPicker_cancels_popup_animation_on_close_and_filters_multi_token_queries()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = true;
            Window? window = null;
            try
            {
                var picker = new ResolverPicker();
                picker.SetItems(
                    [
                        new ResolverPickerItem("cf", "Cloudflare 1.1.1.1", "doh fast anycast"),
                        new ResolverPickerItem("qd", "Quad9 9.9.9.9", "security malware"),
                        new ResolverPickerItem("adg", "AdGuard DNS", "adblock filter"),
                    ],
                    "cf");
                window = HostOffscreen(picker, 360, 120);

                picker.Filter("quad security");
                var single = Assert.Single(picker.PickerList.Items);
                Assert.Equal("qd", Assert.IsType<Button>(single).Tag);

                picker.Filter("nonexistent token");
                Assert.Empty(picker.PickerList.Items);
                Assert.Equal(Visibility.Visible, picker.PickerEmpty.Visibility);

                var opened = typeof(ResolverPicker).GetMethod("OnPopupOpened", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var closed = typeof(ResolverPicker).GetMethod("OnPopupClosed", BindingFlags.Instance | BindingFlags.NonPublic)!;

                opened.Invoke(picker, [picker.PickerPopup, EventArgs.Empty]);
                Assert.True(picker.PickerPopupShell.HasAnimatedProperties || picker.PickerSlide.HasAnimatedProperties);

                closed.Invoke(picker, [picker.PickerPopup, EventArgs.Empty]);
                Assert.False(picker.PickerPopupShell.HasAnimatedProperties);
                Assert.False(picker.PickerSlide.HasAnimatedProperties);
                Assert.Equal(0, picker.PickerSlide.Y);
            }
            finally
            {
                Motion.OverrideForTests = null;
                window?.Hide();
            }
        });
    }

    [Fact]
    public void Motion_Leave_detaches_in_flight_Page_hook()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = true;
            Window? window = null;
            try
            {
                var panel = new Border { Width = 100, Height = 100 };
                window = HostOffscreen(panel, 160, 160);

                Motion.Page(panel);
                var detachProp = (DependencyProperty)typeof(Motion)
                    .GetField("PageDetachProperty", BindingFlags.Static | BindingFlags.NonPublic)!
                    .GetValue(null)!;
                Assert.NotNull(panel.GetValue(detachProp));

                Motion.Leave(panel, ms: 80);
                Assert.Null(panel.GetValue(detachProp));
            }
            finally
            {
                Motion.OverrideForTests = null;
                window?.Hide();
            }
        });
    }

    [Fact]
    public void DesyncView_RecipeItem_Edge_updates_live_on_theme_switch()
    {
        Sta.Run(() =>
        {
            var view = new DesyncView();
            var template = Assert.IsType<DataTemplate>(view.Resources["RecipeItem"]);

            var row = new CatalogRow
            {
                Id = "test",
                Title = "Тест",
                What = "Описание",
                Note = string.Empty,
                Detail = string.Empty,
                Complaint = "Не хватает",
                Missing = null,
            };

            var host = new ContentControl { ContentTemplate = template, Content = row };
            var window = HostOffscreen(host, 600, 220);

            try
            {
                var card = Assert.IsType<Card>(FindDescendant<Card>(host));
                var before = card.BorderBrush;
                Assert.Equal(row.Edge, before);

                // Подменяем Warn верхним временным словарём (как при смене темы) и снимаем его после:
                // локальный ключ в Application.Resources затенил бы темы в следующих тестах.
                var customWarn = new SolidColorBrush(Color.FromRgb(0x12, 0xAB, 0x34));
                customWarn.Freeze();
                var overlay = new ResourceDictionary { ["Warn"] = customWarn };
                try
                {
                    Application.Current.Resources.MergedDictionaries.Add(overlay);
                    row.RefreshTheme();
                    Pump(20);

                    Assert.Same(customWarn, card.BorderBrush);
                }
                finally
                {
                    Application.Current.Resources.MergedDictionaries.Remove(overlay);
                }
            }
            finally
            {
                window.Hide();
            }
        });
    }

    [Fact]
    public void Status_brushes_in_CheckView_RecipeWindow_WatchView_use_dynamic_resource_references()
    {
        Sta.Run(() =>
        {
            var customAccent = new SolidColorBrush(Color.FromRgb(0x21, 0x99, 0x55));
            customAccent.Freeze();
            var overlay = new ResourceDictionary { ["Accent"] = customAccent };

            Window? checkWindow = null;
            Window? watchWindow = null;
            try
            {
                // CheckView.ShowSetup
                var check = new CheckView();
                checkWindow = HostOffscreen(check, 900, 500);
                var showSetup = typeof(CheckView).GetMethod("ShowSetup", BindingFlags.Instance | BindingFlags.NonPublic)!;
                showSetup.Invoke(check, [true]);

                // WatchView.Mark
                var watch = new WatchView();
                watchWindow = HostOffscreen(watch, 900, 500);
                var mark = typeof(WatchView).GetMethod("Mark", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var routeBtn = (Button)watch.FindName("RouteButton");
                mark.Invoke(watch, [routeBtn, "Куда: всё", true]);

                // RecipeWindow.Say
                var preset = new ZapretPreset { Name = "test", FilePath = "test.txt", GlobalArguments = [], Sections = [] };
                var recipeWin = new RecipeWindow("example.com", "example.com", preset);
                var say = typeof(RecipeWindow).GetMethod("Say", BindingFlags.Instance | BindingFlags.NonPublic)!;
                say.Invoke(recipeWin, ["Готово", "Accent", "•"]);

                Application.Current.Resources.MergedDictionaries.Add(overlay);
                Pump(20);

                Assert.Same(customAccent, ((Ellipse)check.FindName("SetupDot")).Fill);
                Assert.Same(customAccent, routeBtn.Foreground);
                Assert.Same(customAccent, ((TextBlock)recipeWin.FindName("StatusMark")).Foreground);
            }
            finally
            {
                Application.Current.Resources.MergedDictionaries.Remove(overlay);

                checkWindow?.Hide();
                watchWindow?.Hide();
            }
        });
    }

    [Fact]
    public void TrayMenu_Render_does_not_reapply_Toggle_Style_when_stop_mode_unchanged()
    {
        Sta.Run(() =>
        {
            var menu = new TrayMenu(() => { }, _ => { }, () => { }, _ => { });
            try
            {
                var status = new TrayStatus(
                    Running: true,
                    AllHealthy: true,
                    Tunnel: NetZapret.Supervisor.ServiceHealth.Healthy,
                    Desync: NetZapret.Supervisor.ServiceHealth.Healthy,
                    Busy: false);

                menu.Render(status);

                var toggle = (Button)menu.FindName("Toggle");
                var stopStyle = toggle.Style;
                Assert.Same(Application.Current.FindResource("Ghost"), stopStyle);

                // Если переназначить маркерную локальную кисть на то же состояние —
                // повторный Render при том же stopMode не должен заново выставлять StyleProperty.
                var customStyle = new Style(typeof(Button), stopStyle);
                toggle.Style = customStyle;

                menu.Render(status);
                Assert.Same(customStyle, toggle.Style);

                // А при смене режима (остановлено) Style обязан обновиться на Primary.
                menu.Render(status with { Running = false });
                Assert.Same(Application.Current.FindResource("Primary"), toggle.Style);
            }
            finally
            {
                menu.Hide();
            }
        });
    }

    [Fact]
    public void Themes_Load_and_ThemeTile_decode_to_frozen_WriteableBitmap_without_retaining_stream()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-w3-bmp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "wall.png");

        try
        {
            Sta.Run(() =>
            {
                var src = new WriteableBitmap(640, 360, 96, 96, PixelFormats.Bgra32, null);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(src));
                using (var fs = File.Create(file))
                    enc.Save(fs);

                var loaded = Themes.Load(file, decodeWidth: 320);
                Assert.IsType<WriteableBitmap>(loaded);
                Assert.True(loaded.IsFrozen);
                Assert.Equal(320, loaded.PixelWidth);
                Assert.Equal(180, loaded.PixelHeight);

                var bg = new ThemeBackground { Image = file, Fit = BackgroundFit.Cover, Dim = 0.5, Blur = 0 };
                var decodeMethod = typeof(ThemeTile).GetMethod("Decode", BindingFlags.Static | BindingFlags.NonPublic)!;
                var thumb = Assert.IsAssignableFrom<BitmapSource>(decodeMethod.Invoke(null, [bg]));
                Assert.IsType<WriteableBitmap>(thumb);
                Assert.True(thumb.IsFrozen);
                Assert.Equal(240, thumb.PixelWidth);
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FlagImages_BrushFor_returns_same_frozen_ImageBrush_across_calls()
    {
        Sta.Run(() =>
        {
            Assert.Null(FlagImages.BrushFor(""));
            Assert.Null(FlagImages.BrushFor("ZZZ"));

            var first = FlagImages.BrushFor("de");
            var second = FlagImages.BrushFor("DE");
            if (first is not null)
            {
                Assert.True(first.IsFrozen);
                Assert.Same(first, second);
            }
        });
    }

    [Fact]
    public void WatchRing_and_SpeedView_Arc_and_Sparkline_keep_frozen_geometries_and_skip_redundant_renders()
    {
        Sta.Run(() =>
        {
            // SpeedView.Arc -> замороженный StreamGeometry
            var arc = SpeedView.Arc(0, 120);
            Assert.IsType<StreamGeometry>(arc);
            Assert.True(arc.IsFrozen);
            Assert.Same(Geometry.Empty, SpeedView.Arc(10, 10.2));

            // WatchRing.Show не сбрасывает визуал при одинаковом составе и той же кисти пустого кольца.
            var ring = new WatchRing { Width = 120, Height = 120 };
            var parts = new (double, Brush)[] { (10, Brushes.DeepSkyBlue), (5, Brushes.Orange) };
            ring.Show(parts, Brushes.Gray);

            var partsField = typeof(WatchRing).GetField("_parts", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var firstPartsRef = partsField.GetValue(ring);

            var equalCopy = new (double, Brush)[] { (10, Brushes.DeepSkyBlue), (5, Brushes.Orange) };
            ring.Show(equalCopy, Brushes.Gray);
            Assert.Same(firstPartsRef, partsField.GetValue(ring));

            var changed = new (double, Brush)[] { (12, Brushes.DeepSkyBlue), (5, Brushes.Orange) };
            ring.Show(changed, Brushes.Gray);
            Assert.Same(changed, partsField.GetValue(ring));

            // Sparkline.Points сохраняет прежнюю геометрию расчёта.
            var pts = Sparkline.Points([0, 50, 100], 100, 40, headroom: 1);
            Assert.Equal(3, pts.Count);
            Assert.Equal(0, pts[0].X, precision: 3);
            Assert.Equal(100, pts[2].X, precision: 3);
        });
    }

    [Fact]
    public void RoutesView_ServiceRow_Open_notifies_only_expand_properties()
    {
        Sta.Run(() =>
        {
            var part = new PartRow
            {
                Key = "list|youtube",
                Title = "YouTube",
                Detail = "youtube.com",
                Mode = "десинк",
                Color = Brushes.Orange,
                Choice = 1,
                Applied = 1,
                CanRoute = true,
                CanPin = false,
                Letter = "Y",
            };
            var row = new ServiceRow("YouTube", [part]) { IsFolder = true };

            var notified = new List<string?>();
            row.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

            row.Open = true;

            Assert.DoesNotContain(string.Empty, notified);
            Assert.DoesNotContain(null, notified);
            Assert.Contains(nameof(ServiceRow.Open), notified);
            Assert.Contains(nameof(ServiceRow.PartsShown), notified);
            Assert.Contains(nameof(ServiceRow.ChevronAngle), notified);
            Assert.Contains(nameof(ServiceRow.EmptyShown), notified);
            Assert.Contains(nameof(ServiceRow.AddShown), notified);
            Assert.Equal(5, notified.Count);
        });
    }

    [Fact]
    public void MasonryPanel_arranges_two_columns_without_overlap()
    {
        Sta.Run(() =>
        {
            var panel = new MasonryPanel { ColumnWidth = 200, MaxColumns = 2, Gap = 16, Width = 440 };
            for (int i = 0; i < 4; i++)
                panel.Children.Add(new Border { Height = 40 + i * 20 });

            panel.Measure(new Size(440, double.PositiveInfinity));
            panel.Arrange(new Rect(0, 0, 440, panel.DesiredSize.Height));

            Assert.True(panel.DesiredSize.Height > 100);
            Assert.Equal(440, panel.DesiredSize.Width, precision: 1);
        });
    }

    [Fact]
    public void HomeAction_Fit_caches_text_measurement_and_shrinks_title_when_narrow()
    {
        Sta.Run(() =>
        {
            var tile = new HomeAction
            {
                Glyph = "\uE721",
                Title = "Проверить блокировки сайтов",
                Note = "Быстрая проверка",
                Width = 175,
            };
            var window = HostOffscreen(tile, 220, 90);
            try
            {
                var titleBlock = (TextBlock)typeof(HomeAction)
                    .GetField("_title", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(tile)!;
                Assert.True(titleBlock.FontSize < 13.0 && titleBlock.FontSize >= 11.0);

                var keyField = typeof(HomeAction).GetField("_measuredKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.NotNull(keyField.GetValue(tile));
            }
            finally
            {
                window.Hide();
            }
        });
    }

    [Fact]
    public void Glass_OnLayout_handles_foreign_root_without_throwing()
    {
        Sta.Run(() =>
        {
            var prevRoot = Glass.Root;
            var prevImage = Glass.Image;
            var prevStretch = Glass.Stretch;
            Window? win1 = null;
            Window? win2 = null;

            try
            {
                var root1 = new Grid { Width = 300, Height = 200 };
                win1 = HostOffscreen(root1, 300, 200);

                var card = new Border { Width = 100, Height = 60 };
                Glass.SetIsOn(card, true);
                win2 = HostOffscreen(card, 200, 120);

                var bmp = new WriteableBitmap(16, 16, 96, 96, PixelFormats.Bgra32, null);
                bmp.Freeze();

                Glass.Root = root1;
                Glass.Set(bmp, Stretch.UniformToFill);
                Pump(30);

                // Карточка во втором окне не должна получить кисть стекла чужого Root.
                Assert.IsNotType<ImageBrush>(card.Background);
            }
            finally
            {
                Glass.Root = prevRoot;
                Glass.Set(prevImage, prevStretch);
                win1?.Hide();
                win2?.Hide();
            }
        });
    }

    [Fact]
    public void MainWindow_ShowIcon_skips_redecode_when_emblem_colors_unchanged()
    {
        Sta.Run(() =>
        {
            MainWindow? main = null;
            try
            {
                var settings = AppSettings.Fresh with { OnboardingDone = true };
                main = new MainWindow(settings, AppSettings.ReadResult.Read)
                {
                    Left = -6000,
                    Top = 0,
                    Width = 960,
                    Height = 640,
                    ShowInTaskbar = false,
                };
                main.Show();
                Pump(40);

                var firstIcon = main.Icon;
                Assert.NotNull(firstIcon);

                var showIcon = typeof(MainWindow).GetMethod("ShowIcon", BindingFlags.Instance | BindingFlags.NonPublic)!;
                showIcon.Invoke(main, null);

                // Цвета эмблемы не изменились — объект Icon остался тем же без повторного декодирования .ico.
                Assert.Same(firstIcon, main.Icon);
            }
            finally
            {
                main?.Hide();
            }
        });
    }

    [Fact]
    public void MainWindow_key_tabs_render_without_cut_borders_in_dark_and_light_at_standard_and_min_size()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = false;
            var prevDir = Environment.CurrentDirectory;
            var sandbox = CreateReadOnlySandbox();
            MainWindow? main = null;

            try
            {
                Environment.CurrentDirectory = sandbox;

                var settings = AppSettings.Fresh with
                {
                    OnboardingDone = true,
                    LastRunVersion = UpdateCheck.Current,
                    Theme = "dark",
                };
                settings.Save(AppSettings.DefaultPath);

                Themes.Apply("dark", settings);

                main = new MainWindow(settings, AppSettings.ReadResult.Read)
                {
                    Left = -6000,
                    Top = 0,
                    Width = 1280,
                    Height = 760,
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false,
                };
                main.Show();
                Pump(120);

                var tabs = new[] { "status", "vpn", "desync", "routes", "dns", "check", "watch", "doctor", "look" };
                var problems = new List<string>();

                foreach (var themeId in new[] { "dark", "light" })
                {
                    var themed = settings with { Theme = themeId };
                    themed.Save(AppSettings.DefaultPath);
                    Themes.Apply(themeId, themed);
                    Pump(60);

                    foreach (var tab in tabs)
                    {
                        main.Open(tab);
                        main.UpdateLayout();
                        Pump(80);
                        CollectCutBorders(main.Root, main.Root, $"{themeId}/1280x760/{tab}", problems);
                    }
                }

                // Минимальный размер окна (880×560): не должно падать и не должно срезать рамки боковой панели.
                main.Width = 880;
                main.Height = 560;
                main.Open("status");
                main.UpdateLayout();
                Pump(80);
                CollectCutBorders(main.RailBorder, main.RailBorder, "light/880x560/rail", problems);

                Assert.Empty(problems);
            }
            finally
            {
                Motion.OverrideForTests = null;
                main?.Hide();
                Themes.ApplyBuiltIn();
                Environment.CurrentDirectory = prevDir;
                CleanupSandbox(sandbox);
            }
        });
    }

    [Fact]
    public void Search_typed_right_before_leaving_section_is_applied_on_next_Loaded()
    {
        Sta.Run(() =>
        {
            var searchField = typeof(WatchView).GetField("_search", BindingFlags.Static | BindingFlags.NonPublic)!;
            var previousSearch = (string)searchField.GetValue(null)!;
            var host = new ContentControl();
            var window = HostOffscreen(host, 1000, 700);

            try
            {
                // WatchView: раздел создаётся заново при каждом заходе, отбор живёт в общем _search.
                var watch = new WatchView();
                host.Content = watch;
                Pump(60);

                var watchSearch = (TextBox)watch.FindName("Search");
                watchSearch.Text = "w3-pending-watch";
                host.Content = null; // ушли с вкладки раньше 100 мс дебаунса
                Pump(40);

                Assert.Equal("w3-pending-watch", searchField.GetValue(null));

                var watchAgain = new WatchView();
                host.Content = watchAgain;
                Pump(60);
                Assert.Equal("w3-pending-watch", ((TextBox)watchAgain.FindName("Search")).Text);

                // DoctorView: тот же экземпляр, отбор подробностей применяется на Loaded.
                var doctor = new DoctorView();
                host.Content = doctor;
                Pump(60);
                typeof(DoctorView).GetField("_detailsOpen", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(doctor, true);

                ((TextBox)doctor.FindName("Search")).Text = "w3-pending-doctor";
                Assert.True(doctor.SearchPending);
                host.Content = null;
                Pump(160);
                Assert.True(doctor.SearchPending);

                host.Content = doctor;
                WaitUntil(() => !doctor.SearchPending, maxMs: 2000);
                Assert.False(doctor.SearchPending);

                // RoutesView: раздел прячется, а не пересоздаётся; отбор применяется при возврате.
                var routes = new RoutesView();
                host.Content = routes;
                Pump(60);

                ((TextBox)routes.FindName("Search")).Text = "w3-pending-routes";
                Assert.True(routes.SearchPending);
                host.Content = null;
                Pump(160);
                Assert.True(routes.SearchPending);

                host.Content = routes;
                WaitUntil(() => !routes.SearchPending, maxMs: 2000);
                Assert.False(routes.SearchPending);
            }
            finally
            {
                host.Content = null;
                searchField.SetValue(null, previousSearch);
                window.Hide();
            }
        });
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "themes"))
                && Directory.Exists(Path.Combine(dir.FullName, "presets"))
                && Directory.Exists(Path.Combine(dir.FullName, "config")))
            {
                return dir.FullName;
            }
        }

        return Directory.GetCurrentDirectory();
    }

    private static string CreateReadOnlySandbox()
    {
        var repo = FindRepoRoot();
        var sandbox = Path.Combine(Path.GetTempPath(), "nz-w3-sandbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);

        CopyDir(Path.Combine(repo, "config"), Path.Combine(sandbox, "config"));
        CopyDir(Path.Combine(repo, "presets"), Path.Combine(sandbox, "presets"));
        CopyDir(Path.Combine(repo, "themes"), Path.Combine(sandbox, "themes"));

        return sandbox;
    }

    private static void CopyDir(string source, string dest)
    {
        if (!Directory.Exists(source))
            return;

        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);

        foreach (var dir in Directory.GetDirectories(source))
            CopyDir(dir, Path.Combine(dest, Path.GetFileName(dir)));
    }

    private static void CleanupSandbox(string sandbox)
    {
        try { Directory.Delete(sandbox, recursive: true); } catch { }
    }

    private static void CollectCutBorders(DependencyObject node, FrameworkElement root, string view, List<string> found)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);

            if (child is Border { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0, BorderBrush: not null } border
                && border.BorderThickness.Top > 0 && border.BorderThickness.Top == border.BorderThickness.Left
                && CutReason(border, root) is { } cut)
            {
                found.Add($"{view}: рамка {border.ActualWidth:0.#}×{border.ActualHeight:0.#} срезана — {cut}");
            }

            CollectCutBorders(child, root, view, found);
        }
    }

    private static string? CutReason(Border border, FrameworkElement root)
    {
        var rect = new Rect(0, 0, border.ActualWidth, border.ActualHeight);

        for (var up = VisualTreeHelper.GetParent(border); up is not null && up != root; up = VisualTreeHelper.GetParent(up))
        {
            if (up is ScrollContentPresenter or Canvas)
                return null;

            if (up is not Visual visual || VisualTreeHelper.GetClip(visual) is not { } clip)
                continue;

            var at = border.TransformToAncestor(visual).TransformBounds(rect);
            var room = clip.Bounds;
            double top = room.Top - at.Top, left = room.Left - at.Left, bottom = at.Bottom - room.Bottom, right = at.Right - room.Right;

            if (top > 0.01 || left > 0.01 || bottom > 0.01 || right > 0.01)
                return $"сверху {top:0.#}, слева {left:0.#}, снизу {bottom:0.#}, справа {right:0.#}";
        }

        return null;
    }
}

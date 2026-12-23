using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Core.Updates;
using NetZapret.Gui.Views;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

using Path = System.IO.Path;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Регрессионные тесты Волны 2 глубокого аудита GUI:
/// XAML-привязки (включая Mode=OneTime и составные опции), паритет светлой/тёмной
/// палитр, замороженные Freezable в XAML/коде, защита ControlsMotion от ресайклинга
/// контейнеров VirtualizingStackPanel, новые GPU-анимации (CheckBox/ComboBox/Segment),
/// живая смена темы в списках и окнах, жизненный цикл BackdropVideo/OnScreen/TaskbarPin,
/// освобождение файлов картинок и клавиатурная доступность.
/// </summary>
public sealed class AuditWave2GuiTests
{
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static string XamlFolder => Path.Combine(AppContext.BaseDirectory, "Xaml");

    // -------------------------------------------------------------------------
    // 1. Полная проверка XAML-привязок, палитр и заморозки Freezable
    // -------------------------------------------------------------------------

    private static readonly Regex FullBinding = new(
        @"\{Binding\s+(?:Path=)?(?<path>[A-Za-z_][\w\.]*)(?<rest>[^}]*)\}",
        RegexOptions.Compiled);

    [Fact]
    public void Every_xaml_binding_including_OneTime_and_converters_targets_existing_property()
    {
        var assemblies = new[]
        {
            typeof(PartRow).Assembly,
            typeof(RouteClash).Assembly,
            typeof(BlockCheck).Assembly,
            typeof(ProcessSupervisor).Assembly,
            typeof(NetZapret.Subscriptions.SubscriptionClient).Assembly,
            typeof(NetZapret.ModApi.ModTrayItem).Assembly,
            typeof(ZapretPreset).Assembly,
        };

        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assembly in assemblies)
        {
            foreach (var type in assembly.GetTypes())
            {
                foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                    known.Add(prop.Name);
            }
        }

        // Ключевые свойства, которые раньше не проверялись BindingPathTests из-за «, Mode=OneTime».
        Assert.Contains("Color", known);
        Assert.Contains("ListHint", known);
        Assert.Contains("DnsBadgeOpacity", known);

        var missing = new List<string>();
        foreach (var file in Directory.GetFiles(XamlFolder, "*.xaml"))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in FullBinding.Matches(text))
            {
                var rest = m.Groups["rest"].Value;
                // Привязки с RelativeSource/ElementName/Source смотрят на контролы WPF, а не на модели строк.
                if (rest.Contains("RelativeSource", StringComparison.Ordinal)
                    || rest.Contains("ElementName", StringComparison.Ordinal)
                    || rest.Contains("Source=", StringComparison.Ordinal))
                {
                    continue;
                }

                var path = m.Groups["path"].Value;
                // У привязок вида «{Binding ElementName=...}» или «{Binding Mode=OneWay}» имя — это опция, не путь.
                if (path is "Mode" or "Converter" or "ConverterParameter" or "StringFormat" or "FallbackValue"
                    or "TargetNullValue" or "UpdateSourceTrigger" or "ElementName" or "RelativeSource" or "Source")
                {
                    continue;
                }

                var root = path.Split('.')[0];
                if (!known.Contains(root))
                    missing.Add($"{Path.GetFileName(file)}: {path}");
            }
        }

        Assert.Empty(missing);
    }

    [Fact]
    public void Dark_and_light_theme_palettes_declare_identical_resource_keys()
    {
        Sta.Run(() =>
        {
            var dark = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/NetZapret;component/Theme/Palette.xaml", UriKind.Absolute),
            };
            var light = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/NetZapret;component/Theme/Light.xaml", UriKind.Absolute),
            };

            var darkKeys = dark.Keys.OfType<string>().ToHashSet(StringComparer.Ordinal);
            var lightKeys = light.Keys.OfType<string>().ToHashSet(StringComparer.Ordinal);

            var onlyDark = darkKeys.Except(lightKeys).OrderBy(k => k).ToList();
            var onlyLight = lightKeys.Except(darkKeys).OrderBy(k => k).ToList();

            Assert.Empty(onlyDark);
            Assert.Empty(onlyLight);
            Assert.True(darkKeys.Count >= 15);
        });
    }

    [Fact]
    public void Static_xaml_shadows_and_gradients_are_frozen()
    {
        var shadowTag = new Regex(@"<DropShadowEffect\b(?<attrs>[^>]*)/?>", RegexOptions.Compiled);
        var unfrozenShadows = new List<string>();

        foreach (var file in Directory.GetFiles(XamlFolder, "*.xaml"))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in shadowTag.Matches(text))
            {
                if (!m.Groups["attrs"].Value.Contains("po:Freeze=\"True\"", StringComparison.Ordinal))
                    unfrozenShadows.Add(Path.GetFileName(file) + ": " + m.Value);
            }
        }

        Assert.Empty(unfrozenShadows);

        Sta.Run(() =>
        {
            var tg = new TgProxyView();
            var brush = Assert.IsType<LinearGradientBrush>(tg.FindResource("TelegramBlue"));
            Assert.True(brush.IsFrozen);
        });
    }

    // -------------------------------------------------------------------------
    // 2. VirtualizingStackPanel + ControlsMotion и новые GPU-анимации контролов
    // -------------------------------------------------------------------------

    private sealed class SwitchItem(bool on)
    {
        public bool On { get; set; } = on;
    }

    [Fact]
    public void ControlsMotion_Switch_does_not_animate_when_VirtualizingStackPanel_recycles_containers()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = true;
            try
            {
                var items = new ObservableCollection<SwitchItem>(
                    Enumerable.Range(0, 48).Select(i => new SwitchItem(i % 2 == 0)));

                var switchStyle = (Style)Application.Current.FindResource("Switch");
                var factory = new FrameworkElementFactory(typeof(ToggleButton));
                factory.SetValue(FrameworkElement.StyleProperty, switchStyle);
                factory.SetBinding(ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding(nameof(SwitchItem.On)));

                var list = new ListBox
                {
                    Width = 180,
                    Height = 140,
                    ItemsSource = items,
                    ItemTemplate = new DataTemplate { VisualTree = factory },
                };
                VirtualizingPanel.SetIsVirtualizing(list, true);
                VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);

                var window = OffScreenWindow(list);
                window.Show();
                Pump(40);

                var scroll = FindDescendant<ScrollViewer>(list);
                Assert.NotNull(scroll);

                // Прокручиваем список, чтобы VirtualizingStackPanel переиспользовал контейнеры с противоположными IsChecked.
                for (int step = 1; step <= 6; step++)
                {
                    scroll!.ScrollToVerticalOffset(step * 5);
                    list.UpdateLayout();

                    foreach (var toggle in FindDescendants<ToggleButton>(list).Where(t => t.Style == switchStyle && t.DataContext is SwitchItem))
                    {
                        var item = (SwitchItem)toggle.DataContext;
                        var slide = Assert.IsType<TranslateTransform>(toggle.Template.FindName("KnobSlide", toggle));
                        double expectedX = item.On ? ControlsMotion.SwitchKnobTravel : 0.0;

                        Assert.False(slide.HasAnimatedProperties,
                            $"Переиспользованный Switch (On={item.On}) не должен запускать анимацию при прокрутке");
                        Assert.Equal(expectedX, slide.X, precision: 2);
                    }
                }

                // Даём DataBind успокоиться — теперь явное переключение живого тумблера плавно анимируется и доходит до цели.
                Pump(30);
                var live = FindDescendants<ToggleButton>(list).First(t => t.Style == switchStyle && t.DataContext is SwitchItem);
                var liveSlide = Assert.IsType<TranslateTransform>(live.Template.FindName("KnobSlide", live));
                bool nextState = live.IsChecked != true;
                double nextX = nextState ? ControlsMotion.SwitchKnobTravel : 0.0;

                live.IsChecked = nextState;
                PumpUntil(() => Math.Abs(liveSlide.X - nextX) < 0.1 && !liveSlide.HasAnimatedProperties, timeoutMs: 900);
                Assert.Equal(nextX, liveSlide.X, precision: 2);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void ControlsMotion_CheckBox_ComboBox_and_Segment_respect_motion_flag_and_release_clocks()
    {
        Sta.Run(() =>
        {
            try
            {
                var check = new CheckBox { Content = "Флажок", IsChecked = false };
                var combo = new ComboBox { Width = 140 };
                combo.Items.Add("Один");
                combo.Items.Add("Два");
                combo.SelectedIndex = 0;

                var seg1 = new RadioButton { Style = (Style)Application.Current.FindResource("Segment"), Content = "А", GroupName = "Seg", IsChecked = true };
                var seg2 = new RadioButton { Style = (Style)Application.Current.FindResource("Segment"), Content = "Б", GroupName = "Seg" };

                var panel = new StackPanel();
                panel.Children.Add(check);
                panel.Children.Add(combo);
                panel.Children.Add(seg1);
                panel.Children.Add(seg2);

                var window = OffScreenWindow(panel);
                window.Show();
                Pump(30);

                var checkScale = Assert.IsType<ScaleTransform>(check.Template.FindName("CheckScale", check));
                var comboToggle = Assert.IsType<ToggleButton>(combo.Template.FindName("Toggle", combo));
                var comboArrow = Assert.IsType<RotateTransform>(comboToggle.Template.FindName("ArrowRotate", comboToggle));
                var seg2Bg = Assert.IsType<Border>(seg2.Template.FindName("ActiveBg", seg2));

                // Без анимаций состояния применяются мгновенно и без активных часов.
                Motion.OverrideForTests = false;
                check.IsChecked = true;
                Assert.False(checkScale.HasAnimatedProperties);
                Assert.Equal(1.0, checkScale.ScaleX, precision: 2);
                Assert.Equal(1.0, checkScale.ScaleY, precision: 2);

                seg2.IsChecked = true;
                Assert.False(seg2Bg.HasAnimatedProperties);
                Assert.Equal(1.0, seg2Bg.Opacity, precision: 2);
                Assert.Equal(0.0, comboArrow.Angle, precision: 2);

                // С анимациями — завершаются мягко с FillBehavior.Stop и освобождают часы.
                Motion.OverrideForTests = true;
                check.IsChecked = false;
                check.IsChecked = true;
                PumpUntil(() => !checkScale.HasAnimatedProperties && Math.Abs(checkScale.ScaleX - 1.0) < 0.01, timeoutMs: 800);
                Assert.Equal(1.0, checkScale.ScaleX, precision: 2);
                Assert.Equal(1.0, checkScale.ScaleY, precision: 2);

                var seg1Bg = Assert.IsType<Border>(seg1.Template.FindName("ActiveBg", seg1));

                seg1.IsChecked = true;
                seg2.IsChecked = true;
                // Быстрое обратное переключение seg2 -> seg1 посреди 150-мс анимации должно
                // немедленно снять анимацию со снятого сегмента, чтобы два сегмента не светились одновременно.
                Pump(25);
                seg1.IsChecked = true;
                Assert.False(seg2Bg.HasAnimatedProperties);
                Assert.Equal(0.0, seg2Bg.Opacity, precision: 2);

                PumpUntil(() => !seg1Bg.HasAnimatedProperties && Math.Abs(seg1Bg.Opacity - 1.0) < 0.01, timeoutMs: 800);
                Assert.Equal(1.0, seg1Bg.Opacity, precision: 2);

                seg2.IsChecked = true;
                PumpUntil(() => !seg2Bg.HasAnimatedProperties && Math.Abs(seg2Bg.Opacity - 1.0) < 0.01, timeoutMs: 800);
                Assert.Equal(1.0, seg2Bg.Opacity, precision: 2);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void Motion_Page_repeated_calls_before_Loaded_detach_previous_handlers_cleanly()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = true;
            try
            {
                var page = new Border { Width = 160, Height = 80 };
                Motion.Page(page);
                Motion.Page(page);

                var window = OffScreenWindow(page);
                window.Show();
                PumpUntil(() => page.Opacity >= 0.999 && !page.HasAnimatedProperties, timeoutMs: 1200);

                Assert.Equal(1.0, page.Opacity, precision: 2);
                Assert.False(page.HasAnimatedProperties);

                // Повторная отмена на живом элементе не падает и оставляет видимость 1.
                Motion.Cancel(page);
                Assert.Equal(1.0, page.Opacity, precision: 2);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    // -------------------------------------------------------------------------
    // 3. Инфраструктура: BackdropVideo, OnScreen, TaskbarPin
    // -------------------------------------------------------------------------

    [Fact]
    public void BackdropVideo_Detach_clears_fill_and_stops_playing_state()
    {
        Sta.Run(() =>
        {
            var rect = new Rectangle { Width = 100, Height = 100, Fill = Brushes.Black };
            BackdropVideo.Attach(rect);
            BackdropVideo.Detach(rect);

            Assert.Null(rect.Fill);
            Assert.False(BackdropVideo.IsPlaying);
        });
    }

    [Fact]
    public void OnScreen_Watch_on_already_loaded_element_reports_immediately_and_tracks_visibility()
    {
        Sta.Run(() =>
        {
            var box = new Border { Width = 60, Height = 40 };
            var window = OffScreenWindow(box);
            window.Show();
            Pump(30);
            Assert.True(box.IsLoaded);

            var events = new List<bool>();
            OnScreen.Watch(box, seen => events.Add(seen));

            // Элемент уже загружен и виден — Watch обязан сообщить true сразу, не дожидаясь нового Loaded.
            Assert.Equal([true], events);

            box.Visibility = Visibility.Collapsed;
            Assert.Equal([true, false], events);

            box.Visibility = Visibility.Visible;
            Assert.Equal([true, false, true], events);

            window.Hide();
            Assert.False(events[^1]);
        });
    }

    [Fact]
    public async Task TaskbarPin_Schedule_is_safe_from_background_thread_and_Start_Stop_are_idempotent()
    {
        Dispatcher? staDispatcher = null;

        Sta.Run(() =>
        {
            staDispatcher = Dispatcher.CurrentDispatcher;
            TaskbarPin.Start(staDispatcher);
            TaskbarPin.Start(staDispatcher);
        });

        var schedule = typeof(TaskbarPin).GetMethod("Schedule", BindingFlags.Static | BindingFlags.NonPublic)!;
        // Вызов с фонового потока (как при событии FileSystemWatcher или Themes.Changed из другого контекста)
        // не должен бросать InvalidOperationException о чужом потоке DispatcherTimer.
        await Task.Run(() => schedule.Invoke(null, null));

        Sta.Run(() =>
        {
            TaskbarPin.Stop();
            TaskbarPin.Stop();
        });
    }

    // -------------------------------------------------------------------------
    // 4. Живая смена темы в строках и разделах (Themes.Changed)
    // -------------------------------------------------------------------------

    [Fact]
    public void Row_models_and_views_refresh_theme_brushes_live_on_Themes_Changed()
    {
        Sta.Run(() =>
        {
            var initialTheme = Themes.Current;
            try
            {
                Themes.Apply("dark");
                var darkAccent = ((SolidColorBrush)Application.Current.FindResource("Accent")).Color;

                var part = new PartRow
                {
                    Key = "own|*.example.com",
                    Title = "example.com",
                    Detail = "свой домен",
                    Mode = "через VPN",
                    ColorKey = "Accent",
                    Color = (Brush)Application.Current.FindResource("Accent"),
                    Choice = 2,
                    Applied = 2,
                    CanRoute = true,
                    CanPin = true,
                    Letter = "E",
                };
                var resolver = new ResolverRow
                {
                    Name = "Cloudflare",
                    Address = "https://1.1.1.1/dns-query",
                    Note = "быстрый",
                    Key = "Accent",
                    Chosen = true,
                };
                var preset = new PresetRow("Universal", "1.0", "fake")
                {
                    File = "universal.txt",
                    Detail = "покрытие",
                    Chosen = true,
                };
                var catalog = new CatalogRow
                {
                    Id = "r1",
                    Title = "Тест",
                    What = "описание",
                    Note = string.Empty,
                    Detail = string.Empty,
                    Complaint = "нет модуля",
                    Missing = null,
                };
                var checkLine = new CheckLine("example.com", "1.1.1.1", "test", "ok", "10 мс",
                    (Brush)Application.Current.FindResource("Accent"), selectable: true, brushKey: "Accent");
                var checkBlock = new CheckBlock("example.com", (Brush)Application.Current.FindResource("Accent"), "Accent");
                checkBlock.Lines.Add(checkLine);

                var recipe = new RecipeRow
                {
                    Name = "r",
                    Steps = ["--lua-desync=fake"],
                    Title = "fake",
                    Summary = "fake",
                    UsedBy = "test",
                };
                recipe.SetVerdictColour("Accent", k => (Brush)Application.Current.FindResource(k));
                recipe.SetEdge("Accent", k => (Brush)Application.Current.FindResource(k));

                Assert.Equal(darkAccent, ((SolidColorBrush)part.Color).Color);
                Assert.Equal(darkAccent, ((SolidColorBrush)resolver.Color).Color);
                Assert.Equal(darkAccent, ((SolidColorBrush)preset.Edge).Color);

                // Переключаемся на светлую тему и проверяем живое обновление кистей.
                Themes.Apply("light");
                var lightAccent = ((SolidColorBrush)Application.Current.FindResource("Accent")).Color;
                var lightWarn = ((SolidColorBrush)Application.Current.FindResource("Warn")).Color;
                Assert.NotEqual(darkAccent, lightAccent);

                part.RefreshTheme();
                resolver.RefreshTheme();
                preset.RefreshTheme();
                catalog.RefreshTheme();
                checkBlock.RefreshTheme(k => (Brush)Application.Current.FindResource(k));
                recipe.RefreshTheme(k => (Brush)Application.Current.FindResource(k));

                Assert.Equal(lightAccent, ((SolidColorBrush)part.Color).Color);
                Assert.Equal(lightAccent, ((SolidColorBrush)resolver.Color).Color);
                Assert.Equal(lightAccent, ((SolidColorBrush)preset.Edge).Color);
                Assert.Equal(lightWarn, ((SolidColorBrush)catalog.Edge).Color);
                Assert.Equal(lightAccent, ((SolidColorBrush)checkLine.Brush).Color);
                Assert.Equal(lightAccent, ((SolidColorBrush)checkBlock.TitleBrush).Color);
                Assert.Equal(lightAccent, ((SolidColorBrush)recipe.VerdictColour).Color);
                Assert.Equal(lightAccent, ((SolidColorBrush)recipe.Edge).Color);
            }
            finally
            {
                Themes.Apply(initialTheme);
            }
        });
    }

    // -------------------------------------------------------------------------
    // 5. Клавиатура, файловые дескрипторы, CTS-гонки и заморозка эффектов
    // -------------------------------------------------------------------------

    [Fact]
    public void LogWindow_closes_when_Escape_is_pressed()
    {
        Sta.Run(() =>
        {
            var window = new LogWindow
            {
                Left = -6000,
                Top = 0,
                ShowInTaskbar = false,
            };
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            window.Show();
            Pump(30);

            var args = new KeyEventArgs(
                Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(window)!,
                0,
                Key.Escape)
            {
                RoutedEvent = UIElement.KeyDownEvent,
            };
            window.RaiseEvent(args);

            Assert.True(closed);
        });
    }

    [Fact]
    public void ThemeEditorWindow_Poster_reads_via_MemoryStream_and_does_not_lock_file()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nz-poster-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, TinyPng);

        try
        {
            Sta.Run(() =>
            {
                var poster = typeof(ThemeEditorWindow).GetMethod("Poster", BindingFlags.Static | BindingFlags.NonPublic)!;
                var bmp = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(poster.Invoke(null, [path]));
                Assert.True(bmp.IsFrozen);
            });

            // Если BitmapImage держал бы UriSource/поток открытым, Delete упал бы с IOException.
            File.Delete(path);
            Assert.False(File.Exists(path));
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void TunnelSettingsWindow_CancelSafely_ignores_already_disposed_CTS()
    {
        var cancelSafely = typeof(TunnelSettingsWindow).GetMethod("CancelSafely", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cts = new CancellationTokenSource();
        cts.Dispose();

        var ex = Record.Exception(() => cancelSafely.Invoke(null, [cts]));
        Assert.Null(ex);
    }

    [Fact]
    public void RouteAddWindow_closing_while_program_icons_run_does_not_throw()
    {
        Sta.Run(() =>
        {
            var window = new RouteAddWindow(RouteAddTab.Program)
            {
                Left = -6000,
                Top = 0,
                ShowInTaskbar = false,
            };
            window.Show();
            Pump(30);
            window.Close();
            Pump(40);
        });
    }

    [Fact]
    public void UpdateWindow_Highlight_freezes_DropShadowEffect_in_dark_theme()
    {
        Sta.Run(() =>
        {
            var initialTheme = Themes.Current;
            try
            {
                Themes.Apply("dark");
                var release = new ReleaseInfo
                {
                    Version = "9.9.9",
                    Tag = "v9.9.9",
                    ArchiveUrl = "https://example.invalid/NetZapret-9.9.9.zip",
                    ArchiveSize = 1_000_000,
                    Notes = "# Что нового\n\n- Тестовый релиз.",
                };
                var window = new UpdateWindow(release)
                {
                    Left = -6000,
                    Top = 0,
                    ShowInTaskbar = false,
                };
                window.Show();
                Pump(30);

                var showTimeline = typeof(UpdateWindow).GetMethod("ShowTimeline", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var highlight = typeof(UpdateWindow).GetMethod("Highlight", BindingFlags.Instance | BindingFlags.NonPublic)!;
                showTimeline.Invoke(window, [new[] { release }]);
                highlight.Invoke(window, ["9.9.9"]);

                var dotsField = typeof(UpdateWindow).GetField("_dots", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var dots = (Dictionary<string, (Ellipse Dot, string Fill, double Size)>)dotsField.GetValue(window)!;
                Assert.True(dots.TryGetValue("9.9.9", out var entry));

                var glow = Assert.IsType<DropShadowEffect>(entry.Dot.Effect);
                Assert.True(glow.IsFrozen);

                window.Close();
            }
            finally
            {
                Themes.Apply(initialTheme);
            }
        });
    }

    [Fact]
    public void ResourceScanPanel_Cancel_is_idempotent_and_safe_on_unload()
    {
        Sta.Run(() =>
        {
            var panel = new ResourceScanPanel();
            var window = OffScreenWindow(panel);
            window.Show();
            Pump(20);

            var cts = new CancellationTokenSource();
            var field = typeof(ResourceScanPanel).GetField("_fixing", BindingFlags.Instance | BindingFlags.NonPublic)!;
            field.SetValue(panel, cts);

            // Cancel снимает ссылку и отменяет токен без Dispose (Dispose остаётся за FixRowsAsync).
            panel.Cancel();
            Assert.True(cts.IsCancellationRequested);
            Assert.Null(field.GetValue(panel));

            // Повторный Cancel и Dispose не бросают ObjectDisposedException.
            panel.Cancel();
            cts.Dispose();

            window.Hide();
        });
    }

    [Fact]
    public void ModProcessService_SanitizeFileName_never_produces_empty_log_name()
    {
        var sanitize = typeof(NetZapret.Gui.Mods.ModProcessService)
            .GetMethod("SanitizeFileName", BindingFlags.Static | BindingFlags.NonPublic)!;

        Assert.Equal("service", (string)sanitize.Invoke(null, ["---   :::"])!);
        Assert.Equal("demo-worker", (string)sanitize.Invoke(null, ["demo worker"])!);
    }

    [Fact]
    public void RoutesView_and_RouteOrderWindow_handle_live_Themes_Changed_without_error()
    {
        Sta.Run(() =>
        {
            var initialTheme = Themes.Current;
            try
            {
                Themes.Apply("dark");
                var routes = new RoutesView { Width = 900, Height = 600 };
                var win = OffScreenWindow(routes);
                win.Show();
                Pump(80);

                Themes.Apply("light");
                Pump(40);
                Themes.Apply("dark");
                Pump(40);

                win.Hide();
            }
            finally
            {
                Themes.Apply(initialTheme);
            }
        });
    }

    // -------------------------------------------------------------------------
    // Вспомогательные методы
    // -------------------------------------------------------------------------

    private static Window OffScreenWindow(UIElement content) => new()
    {
        SizeToContent = SizeToContent.WidthAndHeight,
        UseLayoutRounding = true,
        Left = -6000,
        Top = 0,
        ShowInTaskbar = false,
        WindowStyle = WindowStyle.None,
        ResizeMode = ResizeMode.NoResize,
        Content = content,
    };

    private static void Pump(int ms)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < until)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found)
                return found;
            if (FindDescendant<T>(child) is { } deeper)
                return deeper;
        }
        return null;
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found)
                yield return found;
            foreach (var deeper in FindDescendants<T>(child))
                yield return deeper;
        }
    }
}

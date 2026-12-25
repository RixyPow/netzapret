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
using NetZapret.Core.Themes;
using NetZapret.Gui.Mods;
using NetZapret.Gui.Views;
using NetZapret.ModApi;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Регрессионные тесты аудита дизайна, багов и оптимизации анимаций 25.12:
/// GPU-индикатор ProgressBar без LayoutUpdated, DrawingVisual в TunnelWave и SpeedView,
/// GPU-переход ApplyRail за одну перекладку, сохранение DynamicResource в Glass.Restore,
/// правки ColorPickerWindow, ResolverPicker, WatchView, ModsView, TuneWindow, Themes и ModUi.
/// </summary>
public sealed class Audit2512GuiTests
{
    [Fact]
    public void ProgressBar_indeterminate_runs_on_GPU_without_LayoutUpdated_and_pauses_when_minimized_or_disabled()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = true;
            try
            {
                var pb = new ProgressBar { Width = 320, IsIndeterminate = true };
                var window = OffScreenWindow(pb);
                window.Show();
                Pump(80);

                var slide = Assert.IsType<TranslateTransform>(pb.Template.FindName("IndeterminateSlide", pb));
                Assert.True(slide.HasAnimatedProperties);

                int layouts = 0;
                window.LayoutUpdated += (_, _) => layouts++;
                Pump(220);
                Assert.Equal(0, layouts);

                // При сворачивании окна анимация ставится на паузу и не гонит LayoutUpdated.
                window.WindowState = WindowState.Minimized;
                Pump(60);
                Assert.False(slide.HasAnimatedProperties);
                layouts = 0;
                Pump(160);
                Assert.Equal(0, layouts);

                // Разворачивание возобновляет GPU-анимацию.
                window.WindowState = WindowState.Normal;
                Pump(60);
                Assert.True(slide.HasAnimatedProperties);

                // При выключенных анимациях полоса стоит спокойно и не анимируется.
                Motion.OverrideForTests = false;
                pb.IsIndeterminate = false;
                pb.IsIndeterminate = true;
                Pump(40);
                Assert.False(slide.HasAnimatedProperties);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void TunnelWave_static_Show_does_not_reseed_packets_and_DrawFrame_fires_zero_LayoutUpdated()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = false;
            try
            {
                var wave = new TunnelWave { Width = 900, Height = 210 };
                var window = OffScreenWindow(wave);
                window.Show();
                Pump(60);

                wave.Show(Colors.LimeGreen, Colors.Gray, 0.72, idle: false, flicker: false, broken: false);

                var packetsField = typeof(TunnelWave).GetField("_packets", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var firstSnapshot = ((System.Collections.IEnumerable)packetsField.GetValue(wave)!).Cast<object>().ToList();
                Assert.NotEmpty(firstSnapshot);

                // Повторный вызов Show с теми же параметрами при выключенных анимациях не перегенерирует пакеты.
                wave.Show(Colors.LimeGreen, Colors.Gray, 0.72, idle: false, flicker: false, broken: false);
                var secondSnapshot = ((System.Collections.IEnumerable)packetsField.GetValue(wave)!).Cast<object>().ToList();
                Assert.Equal(firstSnapshot, secondSnapshot);

                // Прямой рендер в DrawingVisual не поднимает глобальный LayoutUpdated.
                var adv = typeof(TunnelWave).GetMethod("Advance", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var drawFrame = typeof(TunnelWave).GetMethod("DrawFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
                int layouts = 0;
                window.LayoutUpdated += (_, _) => layouts++;
                for (int i = 0; i < 30; i++)
                {
                    adv.Invoke(wave, [0.025]);
                    drawFrame.Invoke(wave, null);
                }
                Pump(40);
                Assert.Equal(0, layouts);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void SpeedView_dial_Move_fires_zero_LayoutUpdated_events()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = true;
            try
            {
                var view = new SpeedView { Width = 900, Height = 650 };
                var window = OffScreenWindow(view);
                window.Show();
                Pump(100);

                var move = typeof(SpeedView).GetMethod("Move", BindingFlags.Instance | BindingFlags.NonPublic)!;
                int layouts = 0;
                window.LayoutUpdated += (_, _) => layouts++;

                move.Invoke(view, [350.0]);
                Pump(250);

                Assert.Equal(0, layouts);
                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void MainWindow_ApplyRail_does_single_content_relayout_and_clears_clip_on_completion()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = true;
            try
            {
                var settings = AppSettings.Fresh with { OnboardingDone = true, RailCompact = false };
                var main = new MainWindow(settings, AppSettings.ReadResult.Read)
                {
                    Left = -6000,
                    Top = 0,
                    Width = 1100,
                    Height = 720,
                    ShowInTaskbar = false,
                };

                main.Show();
                Pump(160);

                var sectionArea = (FrameworkElement)main.FindName("SectionArea");
                var railSpacer = (FrameworkElement)main.FindName("RailSpacer");
                var railEdge = (FrameworkElement)main.FindName("RailEdge");
                var sectionSlide = (TranslateTransform)main.FindName("SectionSlide");

                int sizeChanges = 0;
                sectionArea.SizeChanged += (_, _) => sizeChanges++;

                main.ApplyRail(compact: true, animate: true);
                PumpUntil(() => !main.IsRailAnimating, timeoutMs: 2000);

                Assert.InRange(sizeChanges, 1, 2);
                Assert.Equal(66, main.RailBorder.Width, precision: 1);
                Assert.Equal(66, railSpacer.Width, precision: 1);
                Assert.Null(main.RailBorder.Clip);
                Assert.Equal(Visibility.Collapsed, railEdge.Visibility);
                Assert.Equal(0, sectionSlide.X, precision: 2);

                sizeChanges = 0;
                main.ApplyRail(compact: false, animate: true);
                PumpUntil(() => !main.IsRailAnimating, timeoutMs: 2000);

                Assert.InRange(sizeChanges, 1, 2);
                Assert.Equal(236, main.RailBorder.Width, precision: 1);
                Assert.Equal(236, railSpacer.Width, precision: 1);
                Assert.Null(main.RailBorder.Clip);
                Assert.Equal(Visibility.Collapsed, railEdge.Visibility);
                Assert.Equal(0, sectionSlide.X, precision: 2);

                main.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void Glass_Restore_preserves_local_DynamicResource_background()
    {
        Sta.Run(() =>
        {
            var prevRoot = Glass.Root;
            var prevImage = Glass.Image;
            var prevStretch = Glass.Stretch;
            var prevTile = Glass.TileMode;

            try
            {
                var card = new Border { Width = 120, Height = 60 };
                card.SetResourceReference(Border.BackgroundProperty, "Surface");
                Glass.SetIsOn(card, true);

                var root = new Grid { Width = 300, Height = 200 };
                root.Children.Add(card);

                var window = OffScreenWindow(root);
                window.Show();
                Pump(40);

                var wb = new WriteableBitmap(16, 16, 96, 96, PixelFormats.Bgra32, null);
                wb.Freeze();

                Glass.Root = root;
                Glass.Set(wb, Stretch.UniformToFill);
                Assert.IsType<ImageBrush>(card.Background);

                // Выключаем стекло — локальная DynamicResource-ссылка Surface должна вернуться, а не сброситься в null.
                Glass.Set(null, Stretch.UniformToFill);
                Assert.NotNull(card.Background);
                Assert.NotSame(DependencyProperty.UnsetValue, card.ReadLocalValue(Border.BackgroundProperty));

                Glass.SetIsOn(card, false);
                window.Hide();
            }
            finally
            {
                Glass.Root = prevRoot;
                Glass.Set(prevImage, prevStretch, prevTile);
            }
        });
    }

    [Fact]
    public void ColorPickerWindow_accepts_8_digit_hex_handles_Enter_and_uses_luminance_for_marker()
    {
        Sta.Run(() =>
        {
            var yellow = new ThemeColor(200, 255, 255, 0);
            var win = new ColorPickerWindow(yellow, "Тест")
            {
                Left = -6000,
                Top = 0,
                ShowInTaskbar = false,
            };
            win.Show();
            Pump(40);

            // Яркий жёлтый имеет высокую яркость -> кольцо контрастное чёрное, а не белое.
            var mark = (Ellipse)win.FindName("SquareMark");
            Assert.Same(Brushes.Black, mark.Stroke);

            // 8-значный HEX (#AARRGGBB из ThemeEditorWindow) парсится с сохранением исходной альфы.
            var hex = (TextBox)win.FindName("HexField");
            hex.Text = "#AA123456";
            var onFieldKey = typeof(ColorPickerWindow).GetMethod("OnFieldKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(hex)!, 0, Key.Enter)
            {
                RoutedEvent = UIElement.KeyDownEvent,
            };
            onFieldKey.Invoke(win, [hex, args]);

            Assert.True(args.Handled);
            Assert.Equal(0x12, win.Chosen.R);
            Assert.Equal(0x34, win.Chosen.G);
            Assert.Equal(0x56, win.Chosen.B);
            Assert.Equal(yellow.A, win.Chosen.A);

            win.Hide();
        });
    }

    [Fact]
    public void ResolverPicker_MaxHeight_lives_inside_UiScaleTransform_not_on_outer_Popup()
    {
        Sta.Run(() =>
        {
            var picker = new ResolverPicker();
            var popup = (Popup)picker.FindName("PickerPopup");
            var shell = (FrameworkElement)picker.FindName("PickerPopupShell");

            Assert.True(double.IsPositiveInfinity(popup.MaxHeight));
            Assert.Equal(300, shell.MaxHeight);

            picker.PopupMaxHeight = 240;
            Assert.True(double.IsPositiveInfinity(popup.MaxHeight));
            Assert.Equal(240, shell.MaxHeight);
        });
    }

    [Fact]
    public void WatchView_StopSession_stops_flush_timer_after_clearing_watch()
    {
        Sta.Run(() =>
        {
            var view = new WatchView();
            var window = OffScreenWindow(view);
            window.Show();
            Pump(40);

            var flushField = typeof(WatchView).GetField("_flush", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var openField = typeof(WatchView).GetField("_open", BindingFlags.Static | BindingFlags.NonPublic)!;
            var stopSession = typeof(WatchView).GetMethod("StopSession", BindingFlags.Static | BindingFlags.NonPublic)!;

            var flush = (DispatcherTimer)flushField.GetValue(view)!;
            openField.SetValue(null, view);
            flush.Start();
            Assert.True(flush.IsEnabled);

            stopSession.Invoke(null, [false]);
            Assert.False(flush.IsEnabled);

            window.Hide();
        });
    }

    [Fact]
    public void TuneWindows_SetDoneState_preserves_padding_and_moves_IsDefault_to_CloseButton()
    {
        Sta.Run(() =>
        {
            var discord = new DiscordTuneWindow();
            var dClose = (Button)discord.FindName("CloseButton");
            var dPrimary = (Button)discord.FindName("PrimaryAction");

            discord.SetDoneState(true);
            Assert.True(dClose.IsDefault);
            Assert.False(dPrimary.IsDefault);
            Assert.Equal(new Thickness(18, 8, 18, 8), dClose.Padding);
            Assert.Equal(new Thickness(0, 0, 0, 4), dClose.Margin);

            discord.SetDoneState(false);
            Assert.False(dClose.IsDefault);
            Assert.True(dPrimary.IsDefault);
            Assert.Equal(new Thickness(14, 8, 14, 8), dClose.Padding);
            Assert.Equal(new Thickness(0, 0, 8, 4), dClose.Margin);

            var youtube = new YoutubeTuneWindow();
            var yClose = (Button)youtube.FindName("CloseButton");
            var yPrimary = (Button)youtube.FindName("PrimaryAction");

            youtube.SetDoneState(true);
            Assert.True(yClose.IsDefault);
            Assert.False(yPrimary.IsDefault);
            Assert.Equal(new Thickness(18, 8, 18, 8), yClose.Padding);

            youtube.SetDoneState(false);
            Assert.False(yClose.IsDefault);
            Assert.True(yPrimary.IsDefault);
            Assert.Equal(new Thickness(14, 8, 14, 8), yClose.Padding);
        });
    }

    [Fact]
    public void ModUi_IconButton_preserves_IconGhost_geometry_and_SwitchWithLabel_syncs_programmatically()
    {
        Sta.Run(() =>
        {
            ModUiBridge.Install();

            var iconBtn = ModUi.IconButton(ModIcon.FromGlyph("\uE713"), () => { });
            Assert.Same(DependencyProperty.UnsetValue, iconBtn.ReadLocalValue(FrameworkElement.MinWidthProperty));
            Assert.Same(DependencyProperty.UnsetValue, iconBtn.ReadLocalValue(Control.PaddingProperty));

            _ = ModUi.SwitchWithLabel(false, _ => { }, out var toggle, out var word);
            Assert.Equal("выкл.", word.Text);

            toggle.IsChecked = true;
            Assert.Equal("вкл.", word.Text);

            toggle.IsChecked = false;
            Assert.Equal("выкл.", word.Text);
        });
    }

    [Fact]
    public void Themes_Preview_updates_WideHome()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? themesRoot = null;
        while (dir is not null)
        {
            var candidate = System.IO.Path.Combine(dir.FullName, "themes");
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "NetZapret.sln")) && Directory.Exists(candidate))
            {
                themesRoot = candidate;
                break;
            }
            dir = dir.Parent;
        }

        Assert.NotNull(themesRoot);

        Sta.Run(() =>
        {
            var prev = Themes.Current;
            try
            {
                var dark = ThemeLoader.Load("dark", themesRoot!).Theme!;
                var narrowTheme = dark with { HomeFullWidth = false };
                var problems = Themes.Preview(narrowTheme);
                Assert.Empty(problems);
                Assert.False(Themes.WideHome);

                var wideTheme = dark with { HomeFullWidth = true };
                problems = Themes.Preview(wideTheme);
                Assert.Empty(problems);
                Assert.True(Themes.WideHome);
            }
            finally
            {
                Themes.Apply(prev);
            }
        });
    }

    [Fact]
    public void ConfirmDialog_destructive_defaults_to_cancel_and_exposes_AutomationPeer()
    {
        Sta.Run(() =>
        {
            var danger = new ConfirmDialog("Удалить?", "Действие необратимо.", "Удалить", "Отмена", ConfirmTone.Danger, destructive: true);
            var confirmBtn = (Button)danger.FindName("ConfirmButton");
            var cancelBtn = (Button)danger.FindName("CancelButton");

            Assert.False(confirmBtn.IsDefault);
            Assert.True(cancelBtn.IsDefault);
            Assert.True(cancelBtn.IsCancel);
            Assert.NotNull(System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(danger));
            danger.Close();

            var neutral = new ConfirmDialog("Сохранить?", "Применить правки.", "Да", "Отмена", ConfirmTone.Neutral, destructive: false);
            Assert.True(((Button)neutral.FindName("ConfirmButton")).IsDefault);
            Assert.False(((Button)neutral.FindName("CancelButton")).IsDefault);
            neutral.Close();
        });
    }

    [Fact]
    public void DerivedAccentFill_preserves_AA_contrast_for_all_shipped_themes()
    {
        var themesRoot = FindThemesRoot();

        Sta.Run(() =>
        {
            foreach (var id in ThemeLoader.Shipped)
            {
                var loaded = ThemeLoader.Load(id, themesRoot);
                Assert.True(loaded.Ok, $"Тема {id} не загрузилась: {string.Join("; ", loaded.Problems)}");

                var problems = new List<string>();
                var dict = Themes.Build(loaded.Theme!, problems, skipBackdrop: true);
                var onAccent = Assert.IsType<Color>(dict["OnAccentColor"]);
                var hover = Assert.IsType<Color>(dict["AccentFillHoverColor"]);
                var pressed = Assert.IsType<Color>(dict["AccentFillPressedColor"]);

                var tcOn = new ThemeColor(onAccent.A, onAccent.R, onAccent.G, onAccent.B);
                var tcHover = new ThemeColor(hover.A, hover.R, hover.G, hover.B);
                var tcPressed = new ThemeColor(pressed.A, pressed.R, pressed.G, pressed.B);

                double hoverRatio = ThemeContrast.Ratio(tcOn.Luminance, tcHover.Luminance);
                double pressedRatio = ThemeContrast.Ratio(tcOn.Luminance, tcPressed.Luminance);

                Assert.True(hoverRatio >= 4.5,
                    $"Контраст OnAccent на AccentFillHover в теме «{id}» ниже 4.5: {hoverRatio:0.00}");
                Assert.True(pressedRatio >= 4.5,
                    $"Контраст OnAccent на AccentFillPressed в теме «{id}» ниже 4.5: {pressedRatio:0.00}");
            }
        });
    }

    [Fact]
    public void Emblem_SingleTrayIco_renders_one_frame_at_requested_size_and_caches()
    {
        Sta.Run(() =>
        {
            var (top, band, bottom) = Emblem.Default;
            var a = Emblem.SingleTrayIco(20, top, band, bottom);
            var b = Emblem.SingleTrayIco(20, top, band, bottom);

            Assert.Same(a, b);
            using var ms = new MemoryStream(a);
            var decoder = new IconBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = Assert.Single(decoder.Frames);
            Assert.Equal(20, frame.PixelWidth);
            Assert.Equal(20, frame.PixelHeight);
        });
    }

    [Fact]
    public void LogView_filters_loaded_lines_and_toggles_word_wrap()
    {
        Sta.Run(() =>
        {
            var view = new LogView { Width = 840, Height = 520 };
            var window = OffScreenWindow(view);
            window.Show();
            Pump(60);

            typeof(LogView).GetField("_loadedExists", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, true);
            typeof(LogView).GetField("_loadedPath", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, "runtime\\test.log");
            typeof(LogView).GetField("_loadedLines", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, new[]
            {
                "INFO startup ok",
                "WARN dns timeout on cloudflare",
                "ERROR winws2 failed to start",
            });

            var searchBox = (TextBox)view.FindName("SearchBox");
            var textBox = (TextBox)view.FindName("Text");
            var wrapToggle = (ToggleButton)view.FindName("WrapToggle");

            searchBox.Text = "cloudflare";
            Pump(30);
            Assert.Contains("cloudflare", textBox.Text);
            Assert.DoesNotContain("winws2", textBox.Text);

            wrapToggle.IsChecked = true;
            typeof(LogView).GetMethod("OnWrapToggle", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(view, [wrapToggle, new RoutedEventArgs()]);
            Assert.Equal(TextWrapping.Wrap, textBox.TextWrapping);

            window.Hide();
        });
    }

    [Fact]
    public void DnsSurveyWindow_shows_empty_state_and_emits_ResolverChosen()
    {
        Sta.Run(() =>
        {
            var win = new DnsSurveyWindow { Left = -6000, Top = 0, ShowInTaskbar = false };
            try
            {
                var cf = NetZapret.Proxy.DnsSurvey.All.First(p => p.Name == "Cloudflare");
                var row = new NetZapret.Proxy.DnsSurveyRow { Provider = cf, DohMs = 12.0, DotMs = 9.0, UdpMs = 4.0 };
                win.DisplaySnapshot([row], "OK", DateTime.Now);

                var search = (TextBox)win.FindName("SearchBox");
                var empty = (TextBlock)win.FindName("EmptyText");

                search.Text = "нет-такого-провайдера";
                Assert.Equal(Visibility.Visible, empty.Visibility);

                search.Text = "Cloud";
                Assert.Equal(Visibility.Collapsed, empty.Visibility);

                NetZapret.Proxy.DnsProvider? chosen = null;
                win.ResolverChosen += p => chosen = p;

                var surveyRow = SurveyRow.From(row);
                var btn = new Button { DataContext = surveyRow };
                typeof(DnsSurveyWindow).GetMethod("OnRowClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(win, [btn, new RoutedEventArgs()]);
                Assert.NotNull(chosen);
                Assert.Equal("Cloudflare", chosen!.Name);
            }
            finally
            {
                win.Close();
            }
        });
    }

    [Fact]
    public void All_Gui_Windows_override_OnCreateAutomationPeer()
    {
        var windowTypes = typeof(MainWindow).Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && typeof(Window).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(windowTypes);

        var missing = windowTypes
            .Where(t => t.GetMethod("OnCreateAutomationPeer", BindingFlags.Instance | BindingFlags.NonPublic)?.DeclaringType != t)
            .Select(t => t.Name)
            .ToList();

        Assert.Empty(missing);
    }

    [Fact]
    public void ThemeEditorWindow_disables_HomeResetButton_when_HomeWide_is_true()
    {
        var themesRoot = FindThemesRoot();

        Sta.Run(() =>
        {
            var prev = Themes.Current;
            try
            {
                var dark = ThemeLoader.Load("dark", themesRoot).Theme!;
                var editor = new ThemeEditorWindow(dark with { HomeFullWidth = true }, editing: null);
                try
                {
                    var resetBtn = (Button)editor.FindName("HomeResetButton");
                    Assert.False(resetBtn.IsEnabled);
                }
                finally
                {
                    editor.Close();
                }
            }
            finally
            {
                Themes.Apply(prev);
            }
        });
    }

    private static string FindThemesRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = System.IO.Path.Combine(dir.FullName, "themes");
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "NetZapret.sln")) && Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Не найдена папка themes репозитория.");
    }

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
}

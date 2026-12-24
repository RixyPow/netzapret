using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Themes;
using NetZapret.Gui.Views;
using NetZapret.Supervisor;
using Xunit;

using Arrow = System.Windows.Shapes.Path;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Регрессионные тесты аудита GUI/UX: защита от гонок анимаций (поколения и FillBehavior.Stop),
/// плавные GPU-анимации общих контролов, пауза фоновых таймеров и спиннеров при скрытии,
/// кэширование кистей и стилей, освобождение файловых дескрипторов плиток тем.
/// </summary>
public sealed class AuditSwarmGuiTests
{
    // Минимальный валидный 1×1 PNG (для проверки декодирования ThemeTile без удержания файла).
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public void Motion_shared_easings_are_frozen()
    {
        Assert.True(((Freezable)Motion.EaseOut).IsFrozen);
        Assert.True(((Freezable)Motion.EaseIn).IsFrozen);
        Assert.True(((Freezable)Motion.EaseInOut).IsFrozen);
        Assert.True(((Freezable)Motion.SineInOut).IsFrozen);
    }

    [Fact]
    public void Motion_Leave_interrupted_by_Arrive_does_not_hide_reshown_element()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = true;
            try
            {
                var box = new Border { Width = 100, Height = 40, Visibility = Visibility.Visible };
                var window = OffScreenWindow(box);
                window.Show();
                Pump(30);

                bool afterCalled = false;
                Motion.Leave(box, () => afterCalled = true, dy: 8, ms: 70);

                // Немедленно показываем элемент снова, пока угасание ещё идёт.
                Motion.Arrive(box, dy: 12, ms: 70);

                // Ждём дольше длительности исходного Leave: устаревший Completed не должен спрятать блок.
                Pump(220);

                Assert.Equal(Visibility.Visible, box.Visibility);
                Assert.False(afterCalled);
                Assert.Equal(1.0, box.Opacity, precision: 2);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void Motion_Page_on_already_loaded_element_finishes_promptly_and_respects_disabled_flag()
    {
        Sta.Run(() =>
        {
            try
            {
                var page = new Border { Width = 200, Height = 120 };
                var window = OffScreenWindow(page);
                window.Show();
                Pump(40);
                Assert.True(page.IsLoaded);

                // При выключенных анимациях элемент остаётся полностью видимым сразу.
                Motion.OverrideForTests = false;
                Motion.Page(page);
                Assert.Equal(1.0, page.Opacity);

                // При включённых анимациях уже загруженный элемент проявляет себя сразу,
                // не зависая на 5-секундном ожидании никогда не приходящего Loaded.
                Motion.OverrideForTests = true;
                Motion.Page(page);
                PumpUntil(() => page.Opacity >= 0.99, timeoutMs: 1200);
                Assert.Equal(1.0, page.Opacity, precision: 2);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void Chevrons_Turn_reuses_transform_snaps_when_disabled_and_reverses_midflight_when_enabled()
    {
        Sta.Run(() =>
        {
            try
            {
                var arrow = new Arrow { Style = (Style)Application.Current.FindResource("Chevron") };
                var window = OffScreenWindow(arrow);
                window.Show();
                Pump(30);

                Motion.OverrideForTests = false;
                Chevrons.Turn(arrow, open: true);
                var turn = Assert.IsType<RotateTransform>(arrow.RenderTransform);
                Assert.Equal(Chevrons.Open, turn.Angle);

                Chevrons.Turn(arrow, open: false);
                Assert.Same(turn, arrow.RenderTransform);
                Assert.Equal(Chevrons.Shut, turn.Angle);

                Motion.OverrideForTests = true;
                Chevrons.Turn(arrow, open: true);
                Pump(30);
                // Повторный клик на лету разворачивает стрелку обратно к 0° без залипания.
                Chevrons.Turn(arrow, open: false);
                PumpUntil(() => Math.Abs(turn.Angle - Chevrons.Shut) < 0.1 && !turn.HasAnimatedProperties, timeoutMs: 800);

                Assert.Same(turn, arrow.RenderTransform);
                Assert.Equal(Chevrons.Shut, turn.Angle, precision: 2);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void ControlsMotion_Switch_binds_knob_translation_and_handles_rapid_toggling()
    {
        Sta.Run(() =>
        {
            try
            {
                var toggle = new ToggleButton
                {
                    Style = (Style)Application.Current.FindResource("Switch"),
                    IsChecked = false,
                };
                var window = OffScreenWindow(toggle);
                window.Show();
                Pump(30);

                var knob = Assert.IsType<Ellipse>(toggle.Template.FindName("Knob", toggle));
                var slide = Assert.IsType<TranslateTransform>(toggle.Template.FindName("KnobSlide", toggle));

                Assert.Equal(HorizontalAlignment.Left, knob.HorizontalAlignment);

                // Без анимаций привязка сразу ставит кружок на 0 или 17 без перекладки HorizontalAlignment.
                Motion.OverrideForTests = false;
                Assert.Equal(0.0, slide.X, precision: 2);

                toggle.IsChecked = true;
                Pump(20);
                Assert.Equal(ControlsMotion.SwitchKnobTravel, slide.X, precision: 2);
                Assert.Equal(HorizontalAlignment.Left, knob.HorizontalAlignment);

                toggle.IsChecked = false;
                Pump(20);
                Assert.Equal(0.0, slide.X, precision: 2);

                // С анимациями быстрое переключение туда-обратно не залипает и освобождает часы FillBehavior.Stop.
                Motion.OverrideForTests = true;
                toggle.IsChecked = true;
                Pump(30);
                toggle.IsChecked = false;
                PumpUntil(() => Math.Abs(slide.X) < 0.1 && !slide.HasAnimatedProperties, timeoutMs: 800);
                Assert.Equal(0.0, slide.X, precision: 2);

                toggle.IsChecked = true;
                PumpUntil(() => Math.Abs(slide.X - ControlsMotion.SwitchKnobTravel) < 0.1 && !slide.HasAnimatedProperties, timeoutMs: 800);
                Assert.Equal(ControlsMotion.SwitchKnobTravel, slide.X, precision: 2);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void ControlsMotion_GroupExpander_binds_chevron_angle_and_ignores_nested_expander_events()
    {
        Sta.Run(() =>
        {
            try
            {
                var inner = new Expander
                {
                    Style = (Style)Application.Current.FindResource("GroupExpander"),
                    Header = "Внутренний",
                    Content = new TextBlock { Text = "внутри" },
                    IsExpanded = false,
                };
                var outer = new Expander
                {
                    Style = (Style)Application.Current.FindResource("GroupExpander"),
                    Header = "Внешний",
                    Content = inner,
                    IsExpanded = false,
                };

                var window = OffScreenWindow(outer);
                window.Show();
                Pump(30);

                var headerToggle = Assert.IsType<ToggleButton>(outer.Template.FindName("HeaderToggle", outer));
                var outerRotate = Assert.IsType<RotateTransform>(headerToggle.Template.FindName("ChevronRotate", headerToggle));

                Motion.OverrideForTests = false;
                Assert.Equal(0.0, outerRotate.Angle, precision: 2);

                outer.IsExpanded = true;
                Pump(20);
                Assert.Equal(Chevrons.Open, outerRotate.Angle, precision: 2);

                // Сворачивание/разворачивание вложенного Expander не должно сбрасывать угол внешней стрелки.
                Motion.OverrideForTests = true;
                inner.IsExpanded = true;
                Pump(50);
                inner.IsExpanded = false;
                Pump(50);
                Assert.Equal(Chevrons.Open, outerRotate.Angle, precision: 2);

                outer.IsExpanded = false;
                PumpUntil(() => Math.Abs(outerRotate.Angle) < 0.1 && !outerRotate.HasAnimatedProperties, timeoutMs: 800);
                Assert.Equal(0.0, outerRotate.Angle, precision: 2);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void ControlsMotion_RailItem_MarkScale_settles_to_one_without_holding_clock()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = true;
            try
            {
                var r1 = new RadioButton { Style = (Style)Application.Current.FindResource("RailItem"), Content = "Один", GroupName = "G", IsChecked = true };
                var r2 = new RadioButton { Style = (Style)Application.Current.FindResource("RailItem"), Content = "Два", GroupName = "G" };
                var stack = new StackPanel();
                stack.Children.Add(r1);
                stack.Children.Add(r2);

                var window = OffScreenWindow(stack);
                window.Show();
                Pump(30);

                var markScale = Assert.IsType<ScaleTransform>(r2.Template.FindName("MarkScale", r2));
                r2.IsChecked = true;

                PumpUntil(() => Math.Abs(markScale.ScaleY - 1.0) < 0.01 && !markScale.HasAnimatedProperties, timeoutMs: 800);
                Assert.Equal(1.0, markScale.ScaleY, precision: 2);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void PendingChangesBar_spins_only_active_icon_switches_on_compact_and_stops_when_hidden()
    {
        var dir = Path.Combine(System.IO.Path.GetTempPath(), "nz-audit-spin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var settingsPath = Path.Combine(dir, "netzapret.json");
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var snapshotPath = Path.Combine(dir, "running-snapshot.json");

            var initial = AppSettings.Fresh with { DirectDnsServer = "1.1.1.1" };
            initial.Save(settingsPath);

            var service = new PendingChangesService(
                settingsPath, rulesPath, snapshotPath,
                liveSupervisorPid: () => 5555,
                restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")));
            service.InitializeOnStartup();

            (initial with { DirectDnsServer = "9.9.9.9" }).Save(settingsPath);
            service.Refresh(force: true);

            Sta.Run(() =>
            {
                Motion.OverrideForTests = true;
                try
                {
                    var bar = new PendingChangesBar();
                    bar.BindService(service);
                    var host = new Border { Width = 236, Child = bar };
                    var window = OffScreenWindow(host);
                    window.Show();
                    Pump(40);

                    var startSpin = typeof(PendingChangesBar).GetMethod("StartSpin", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var stopSpin = typeof(PendingChangesBar).GetMethod("StopSpin", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var expandedRotate = (RotateTransform)bar.FindName("ExpandedSpin");
                    var collapsedRotate = (RotateTransform)bar.FindName("CollapsedSpin");

                    // В развёрнутом режиме вращается только развёрнутая иконка.
                    startSpin.Invoke(bar, null);
                    Assert.True(expandedRotate.HasAnimatedProperties);
                    Assert.False(collapsedRotate.HasAnimatedProperties);

                    // При сворачивании панели часы переносятся на компактную иконку.
                    bar.SetCompact(true);
                    Assert.False(expandedRotate.HasAnimatedProperties);
                    Assert.True(collapsedRotate.HasAnimatedProperties);

                    // Когда окно скрывается, OnScreen.Watch останавливает вращение обеих иконок.
                    window.Hide();
                    Pump(40);
                    Assert.False(expandedRotate.HasAnimatedProperties);
                    Assert.False(collapsedRotate.HasAnimatedProperties);

                    stopSpin.Invoke(bar, null);
                }
                finally
                {
                    Motion.OverrideForTests = null;
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception) { }
        }
    }

    [Fact]
    public void PendingChangesBar_reopening_popover_mid_close_cancels_close_cleanly()
    {
        var dir = Path.Combine(System.IO.Path.GetTempPath(), "nz-audit-pop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var settingsPath = Path.Combine(dir, "netzapret.json");
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var snapshotPath = Path.Combine(dir, "running-snapshot.json");

            var initial = AppSettings.Fresh with { DirectDnsServer = "1.1.1.1" };
            initial.Save(settingsPath);

            var service = new PendingChangesService(
                settingsPath, rulesPath, snapshotPath,
                liveSupervisorPid: () => 5555,
                restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")));
            service.InitializeOnStartup();

            (initial with { DirectDnsServer = "8.8.8.8" }).Save(settingsPath);
            service.Refresh(force: true);

            Sta.Run(() =>
            {
                Motion.OverrideForTests = true;
                try
                {
                    var bar = new PendingChangesBar();
                    bar.BindService(service);
                    var host = new Border { Width = 236, Child = bar };
                    var window = OffScreenWindow(host);
                    window.Show();
                    Pump(40);

                    var toggle = typeof(PendingChangesBar).GetMethod("OnTogglePopover", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var surface = (FrameworkElement)bar.FindName("PopupSurface");

                    // Открываем Popover, начинаем анимацию закрытия и сразу открываем снова на лету.
                    toggle.Invoke(bar, [bar, new RoutedEventArgs()]);
                    Pump(30);
                    Assert.True(bar.IsPopoverOpen);

                    bar.ClosePopover();
                    Pump(30);

                    toggle.Invoke(bar, [bar, new RoutedEventArgs()]);
                    PumpUntil(() => !surface.HasAnimatedProperties && Math.Abs(surface.Opacity - 1.0) < 0.01, timeoutMs: 2000);

                    // Устаревший Completed закрытия не должен захлопнуть заново открытый Popover.
                    Assert.True(bar.IsPopoverOpen);
                    Assert.Equal(1.0, surface.Opacity, precision: 2);

                    bar.ClosePopover();
                    PumpUntil(() => !bar.IsPopoverOpen, timeoutMs: 2000);
                    window.Hide();
                }
                finally
                {
                    Motion.OverrideForTests = null;
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception) { }
        }
    }

    [Fact]
    public void ResolverPicker_reuses_shared_xaml_styles_for_filtered_items()
    {
        Sta.Run(() =>
        {
            var picker = new ResolverPicker();
            picker.SetItems(
            [
                new ResolverPickerItem("1.1.1.1", "Cloudflare 1.1.1.1", "cloudflare"),
                new ResolverPickerItem("8.8.8.8", "Google 8.8.8.8", "google"),
                new ResolverPickerItem("9.9.9.9", "Quad9 9.9.9.9", "quad9"),
            ], selectedTag: "1.1.1.1");

            picker.Filter(string.Empty);

            var list = (ItemsControl)picker.FindName("PickerList");
            var buttons = list.Items.OfType<Button>().ToList();
            Assert.Equal(3, buttons.Count);

            var selectedStyle = (Style)picker.Resources["ResolverItemButtonSelected"];
            var normalStyle = (Style)picker.Resources["ResolverItemButton"];

            Assert.Same(selectedStyle, buttons[0].Style);
            Assert.Same(normalStyle, buttons[1].Style);
            Assert.Same(normalStyle, buttons[2].Style);
        });
    }

    [Fact]
    public void SpeedView_Move_snaps_immediately_without_rendering_loop_when_animations_disabled()
    {
        Sta.Run(() =>
        {
            Motion.OverrideForTests = false;
            try
            {
                var view = new SpeedView();
                var move = typeof(SpeedView).GetMethod("Move", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var movingField = typeof(SpeedView).GetField("_moving", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var shownField = typeof(SpeedView).GetField("_shown", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var needleField = typeof(SpeedView).GetField("_needle", BindingFlags.Instance | BindingFlags.NonPublic)!;

                move.Invoke(view, [145.5]);

                Assert.False((bool)movingField.GetValue(view)!);
                Assert.Equal(145.5, (double)shownField.GetValue(view)!, precision: 2);
                var needle = (RotateTransform)needleField.GetValue(view)!;
                Assert.Equal(SpeedGauge.Angle(145.5), needle.Angle, precision: 2);
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void CheckView_and_StageChain_Tint_cache_returns_reused_frozen_brushes()
    {
        Sta.Run(() =>
        {
            var checkTint = typeof(CheckView).GetMethod("Tint", BindingFlags.Static | BindingFlags.NonPublic)!;
            var stageTint = typeof(StageChain).GetMethod("Tint", BindingFlags.Static | BindingFlags.NonPublic)!;

            var input = new SolidColorBrush(Color.FromRgb(0x3A, 0x86, 0xFF));
            input.Freeze();

            var c1 = (Brush)checkTint.Invoke(null, [input])!;
            var c2 = (Brush)checkTint.Invoke(null, [input])!;
            Assert.True(c1.IsFrozen);
            Assert.Same(c1, c2);

            var s1 = (Brush)stageTint.Invoke(null, [input])!;
            var s2 = (Brush)stageTint.Invoke(null, [input])!;
            Assert.True(s1.IsFrozen);
            Assert.Same(s1, s2);
        });
    }

    [Fact]
    public async Task ThemeTile_PrepareAsync_decodes_from_memory_without_locking_image_file()
    {
        var dir = Path.Combine(System.IO.Path.GetTempPath(), "nz-audit-tile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var pngPath = Path.Combine(dir, "bg.png");

        try
        {
            await File.WriteAllBytesAsync(pngPath, TinyPng);

            var theme = new Theme
            {
                Id = "audit-temp",
                Name = "Audit Temp",
                Folder = dir,
                Fonts = new ThemeFonts { Ui = "Segoe UI", Mono = "Consolas", Display = "Segoe UI" },
                Colors = new Dictionary<string, ThemeColor>(StringComparer.OrdinalIgnoreCase)
                {
                    [ThemeSlots.Backdrop] = new(255, 18, 20, 26),
                    [ThemeSlots.Surface] = new(255, 28, 30, 38),
                    [ThemeSlots.AccentFill] = new(255, 70, 120, 240),
                    [ThemeSlots.Muted] = new(255, 140, 145, 160),
                    [ThemeSlots.Accent] = new(255, 90, 150, 255),
                },
                Background = new ThemeBackground
                {
                    Image = pngPath,
                    Dim = 0.4,
                    Fit = BackgroundFit.Cover,
                },
            };

            var load = new ThemeLoad("audit-temp", dir, theme, []);
            await ThemeTile.PrepareAsync([load]);
            Assert.True(ThemeTile.Ready([load]));

            // Файл не должен оставаться заблокированным в процессе после декодирования.
            File.Delete(pngPath);
            Assert.False(File.Exists(pngPath));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception) { }
        }
    }

    [Fact]
    public void UpdateApplyWindow_StepRow_Spinner_respects_Motion_Enabled()
    {
        Sta.Run(() =>
        {
            var stepRowType = typeof(UpdateApplyWindow).Assembly.GetType("NetZapret.Gui.Views.StepRow")!;
            var spinnerMethod = stepRowType.GetMethod("Spinner", BindingFlags.Static | BindingFlags.NonPublic)!;

            try
            {
                Motion.OverrideForTests = false;
                var staticRing = (FrameworkElement)spinnerMethod.Invoke(null, null)!;
                var staticTurn = Assert.IsType<RotateTransform>(staticRing.RenderTransform);
                Assert.False(staticTurn.HasAnimatedProperties);

                Motion.OverrideForTests = true;
                var animatedRing = (FrameworkElement)spinnerMethod.Invoke(null, null)!;
                var animatedTurn = Assert.IsType<RotateTransform>(animatedRing.RenderTransform);
                Assert.True(animatedTurn.HasAnimatedProperties);
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void MainWindow_ApplyRail_reversal_palette_reopen_and_pending_poll_pause_work_cleanly()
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

                var pollField = typeof(MainWindow).GetField("_pendingPoll", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var poll = (DispatcherTimer)pollField.GetValue(main)!;

                // Пока окно ещё не показано, фоновый опрос штампов не тикает.
                Assert.False(poll.IsEnabled);

                main.Show();
                Pump(60);
                Assert.True(poll.IsEnabled);

                // Быстрое сворачивание меню и немедленный разворот обратно на лету не должны
                // оставить боковую панель в свёрнутом состоянии после завершения старой анимации.
                main.ApplyRail(compact: true, animate: true);
                Pump(40);
                main.ApplyRail(compact: false, animate: true);
                PumpUntil(() => Math.Abs(main.RailBorder.Width - 236) < 0.1 && !main.RailBorder.HasAnimatedProperties, timeoutMs: 2000);

                Assert.Equal(236, main.RailBorder.Width, precision: 1);
                Assert.Equal(Visibility.Visible, main.LogoText.Visibility);

                // Быстрое закрытие и повторное открытие палитры Ctrl+K не должно её захлопнуть.
                var openPalette = typeof(MainWindow).GetMethod("OpenPalette", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var closePalette = typeof(MainWindow).GetMethod("ClosePalette", BindingFlags.Instance | BindingFlags.NonPublic)!;

                openPalette.Invoke(main, null);
                Pump(30);
                closePalette.Invoke(main, null);
                Pump(25);
                openPalette.Invoke(main, null);
                PumpUntil(() => !main.PaletteBox.HasAnimatedProperties && Math.Abs(main.PaletteBox.Opacity - 1.0) < 0.01, timeoutMs: 2000);

                Assert.Equal(Visibility.Visible, main.PaletteLayer.Visibility);
                Assert.Equal(1.0, main.PaletteBox.Opacity, precision: 2);

                closePalette.Invoke(main, null);
                PumpUntil(() => main.PaletteLayer.Visibility == Visibility.Collapsed, timeoutMs: 2000);
                Assert.Equal(Visibility.Collapsed, main.PaletteLayer.Visibility);

                // Скрытие окна в трей немедленно останавливает опрос _pendingPoll.
                main.Hide();
                Pump(30);
                Assert.False(poll.IsEnabled);
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void Motion_OverrideForTests_is_isolated_between_parallel_contexts()
    {
        Motion.OverrideForTests = null;
        using var ready = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        bool? siblingValue = true;

        var other = new Thread(() =>
        {
            ready.Wait();
            siblingValue = Motion.OverrideForTests;
            done.Set();
        });
        other.Start();

        try
        {
            Motion.OverrideForTests = false;
            ready.Set();
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            Assert.Null(siblingValue);
            Assert.False(Motion.Enabled);
        }
        finally
        {
            Motion.OverrideForTests = null;
        }
    }

    [Fact]
    public void Motion_Page_when_disabled_clears_previous_five_second_hold()
    {
        Sta.Run(() =>
        {
            try
            {
                // Показываем пустое окно, чтобы TimeManager потока STA тикал, пока page ещё не загружен.
                var window = OffScreenWindow(new Border { Width = 10, Height = 10 });
                window.Show();
                Pump(20);

                var page = new Border { Width = 120, Height = 80 };

                // На незагруженном элементе при включённых анимациях Motion.Page ставит 5-секундную заглушку Opacity=0.
                Motion.OverrideForTests = true;
                Motion.Page(page);
                Assert.True(page.HasAnimatedProperties);
                PumpUntil(() => page.Opacity < 0.01, timeoutMs: 1500);
                Assert.Equal(0.0, page.Opacity, precision: 2);

                // Повторный вызов после отключения анимаций обязан снять заглушку и вернуть видимость сразу.
                Motion.OverrideForTests = false;
                Motion.Page(page);
                Assert.False(page.HasAnimatedProperties);
                Assert.Equal(1.0, page.Opacity, precision: 2);

                window.Hide();
            }
            finally
            {
                Motion.OverrideForTests = null;
            }
        });
    }

    [Fact]
    public void WatchView_Answer_replaces_previous_cleanup_without_leaking_handlers()
    {
        Sta.Run(() =>
        {
            var answer = typeof(WatchView).GetMethod("Answer", BindingFlags.Static | BindingFlags.NonPublic)!;
            var tableField = typeof(WatchView).GetField("_answerTimers", BindingFlags.Static | BindingFlags.NonPublic)!;
            var table = (System.Runtime.CompilerServices.ConditionalWeakTable<Button, Action>)tableField.GetValue(null)!;

            var button = new Button { Content = "Копировать" };
            var host = new Border { Child = button };
            var window = OffScreenWindow(host);
            window.Show();
            Pump(30);

            answer.Invoke(null, [button, "Копировать", "Первый"]);
            Assert.True(table.TryGetValue(button, out var firstCleanup));

            // Повторный клик заменяет предыдущую очистку, не копя подписки на Unloaded.
            answer.Invoke(null, [button, "Копировать", "Второй"]);
            Assert.True(table.TryGetValue(button, out var secondCleanup));
            Assert.NotSame(firstCleanup, secondCleanup);
            Assert.Equal("Второй", button.Content);

            // Выгрузка кнопки запускает очистку и не бросает исключений.
            host.Child = null;
            Pump(30);
            window.Hide();
        });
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

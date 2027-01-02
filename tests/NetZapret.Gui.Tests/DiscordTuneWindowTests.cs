using System.Net;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NetZapret.Core;
using NetZapret.Core.Services;
using NetZapret.Gui.Views;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>Окно автонастройки Discord и карточка «Discord» на вкладке «Десинк» (12.12).</summary>
public sealed class DiscordTuneWindowTests
{
    [Fact]
    public void Symptoms_step_renders_five_toggles_and_updates_selection()
    {
        Sta.Run(() =>
        {
            var window = new DiscordTuneWindow();
            var body = (StackPanel)window.FindName("Body");
            var tiles = body.Children.OfType<Button>().ToList();

            Assert.Equal(5, tiles.Count);
            Assert.Equal("Проверить", ((Button)window.FindName("PrimaryAction")).Content);

            // Щёлкаем по «Картинки» (индекс 2) и «Подключение к голосу» (индекс 3).
            tiles[2].RaiseEvent(new System.Windows.RoutedEventArgs(ButtonBase.ClickEvent));
            tiles[3].RaiseEvent(new System.Windows.RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.True(window.SelectedSymptoms.HasFlag(DiscordSymptoms.MediaOrImages));
            Assert.True(window.SelectedSymptoms.HasFlag(DiscordSymptoms.VoiceConnect));

            // Повторный щелчок снимает симптом.
            tiles[2].RaiseEvent(new System.Windows.RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.False(window.SelectedSymptoms.HasFlag(DiscordSymptoms.MediaOrImages));
        });
    }

    [Fact]
    public void Decision_step_renders_choices_targets_and_attempts_tables()
    {
        Sta.Run(() =>
        {
            var window = new DiscordTuneWindow();
            var report = new DiscordProbeReport
            {
                Targets = DiscordNodes.Specs.Select(s => new DiscordTargetResult
                {
                    Kind = s.Kind,
                    Label = s.Label,
                    DnsHost = s.DnsHost,
                    Sni = s.Sni,
                    Port = s.Port,
                    Address = "162.159.135.232",
                    Tries = 2,
                    TcpOk = 2,
                    TlsOk = s.Kind == DiscordPartKind.VoiceControl2083 ? 0 : 2,
                    BestTcpMs = 20,
                    BestTlsMs = s.Kind == DiscordPartKind.VoiceControl2083 ? null : 55,
                    QuicTries = s.MeasureQuic ? 3 : 0,
                    QuicOk = s.MeasureQuic ? 0 : 0,
                    Detail = s.Kind == DiscordPartKind.VoiceControl2083 ? "TLS таймаут" : "отвечает (55 мс)",
                }).ToList(),
                Udp = new VoiceUdpResult("104.29.146.10:19298", false, false, 2500, "тишина (таймаут 2,5 с)"),
                Log = new DiscordLogInsights
                {
                    LogFound = true,
                    RecentAttempts =
                    [
                        new DiscordVoiceLearn.VoiceAttempt("2026-12-12 22:00:00", IPAddress.Parse("104.29.146.10"), 19298, "104.29.128.0/19", "NO_ROUTE"),
                    ],
                },
                Desync = true,
                Aside = true,
            };

            var decision = DiscordTuner.Decide(
                report,
                DiscordSymptoms.VoiceConnect | DiscordSymptoms.MediaOrImages,
                new DiscordTrialResults
                {
                    VoiceControl = new DiscordRecipePick("multidisorder", "Разрез по имени", "открыл finland1234.discord.media:2083", 2),
                },
                new DiscordTunerContext
                {
                    PresetHasQuic = true,
                    AvailableVoiceBlobs = DiscordTuner.VoiceBlobLadder,
                });

            window.ShowMeasureOutcome(report, decision, null);

            var primary = (Button)window.FindName("PrimaryAction");
            Assert.Equal("Применить", primary.Content);
            Assert.True(primary.IsEnabled);

            var body = (StackPanel)window.FindName("Body");
            var grids = body.Children.OfType<Grid>().ToList();
            Assert.Equal(3, grids.Count); // Что поменять + Проверка частей + Последние звонки
        });
    }

    [Fact]
    public void DesyncView_exposes_discord_card_and_logo_resource()
    {
        Sta.Run(() =>
        {
            Assert.NotNull(System.Windows.Application.Current.Resources["DiscordLogo"]);

            var view = new DesyncView();
            Assert.NotNull(view.FindName("DiscordState"));
            Assert.NotNull(view.FindName("DiscordStart"));
            Assert.NotNull(view.FindName("DiscordOff"));
            Assert.NotNull(view.FindName("TuneGrid"));
            Assert.NotNull(view.FindName("YoutubeCard"));
            Assert.NotNull(view.FindName("DiscordCard"));
        });
    }

    [Fact]
    public void DesyncView_places_youtube_and_discord_side_by_side_on_wide_and_stacked_on_narrow()
    {
        Sta.Run(() =>
        {
            var view = new DesyncView();
            var window = new System.Windows.Window
            {
                Width = 1400,
                Height = 800,
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                Content = view,
            };

            try
            {
                window.Show();
                window.UpdateLayout();

                var yt = (System.Windows.FrameworkElement)view.FindName("YoutubeCard");
                var ds = (System.Windows.FrameworkElement)view.FindName("DiscordCard");

                Assert.Equal(0, Grid.GetRow(yt));
                Assert.Equal(0, Grid.GetColumn(yt));
                Assert.Equal(0, Grid.GetRow(ds));
                Assert.Equal(2, Grid.GetColumn(ds));

                window.Width = 760;
                window.UpdateLayout();

                Assert.Equal(0, Grid.GetRow(yt));
                Assert.Equal(1, Grid.GetRow(ds));
                Assert.Equal(0, Grid.GetColumn(ds));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void FormatAttemptOutcome_renders_human_russian_verdicts()
    {
        Assert.Equal("подключился", DiscordTuneWindow.FormatAttemptOutcome("RTC_CONNECTED"));
        Assert.Equal("подключился", DiscordTuneWindow.FormatAttemptOutcome("CONNECTED"));
        Assert.Equal("нет маршрута (NO_ROUTE)", DiscordTuneWindow.FormatAttemptOutcome("NO_ROUTE"));
        Assert.Equal("обрыв (1006)", DiscordTuneWindow.FormatAttemptOutcome("закрыто (1006)"));
        Assert.Equal("разорвано до входа", DiscordTuneWindow.FormatAttemptOutcome("DISCONNECTED"));
        Assert.Equal("завис на подключении", DiscordTuneWindow.FormatAttemptOutcome("RTC_CONNECTING"));
    }

    [Fact]
    public void Decision_step_enables_apply_and_shows_service_pin_when_only_pin_is_proposed()
    {
        Sta.Run(() =>
        {
            var window = new DiscordTuneWindow();
            var report = new DiscordProbeReport
            {
                Targets = DiscordNodes.Specs.Select(s => new DiscordTargetResult
                {
                    Kind = s.Kind,
                    Label = s.Label,
                    DnsHost = s.DnsHost,
                    Sni = s.Sni,
                    Port = s.Port,
                    Address = "162.159.128.232",
                    Tries = 2,
                    TcpOk = s.Kind is DiscordPartKind.Media or DiscordPartKind.Images ? 0 : 2,
                    TlsOk = s.Kind is DiscordPartKind.Media or DiscordPartKind.Images ? 0 : 2,
                    AsideTcpOk = s.Kind is DiscordPartKind.Media or DiscordPartKind.Images ? false : null,
                    BestTcpMs = s.Kind is DiscordPartKind.Media or DiscordPartKind.Images ? null : 20,
                    BestTlsMs = s.Kind is DiscordPartKind.Media or DiscordPartKind.Images ? null : 55,
                    Detail = s.Kind is DiscordPartKind.Media or DiscordPartKind.Images ? "закрыт по IP" : "отвечает (55 мс)",
                }).ToList(),
                Log = new DiscordLogInsights(),
                Desync = true,
                Aside = true,
            };

            var pin = new DiscordServicePinPick(
                "discord-images",
                "Discord — картинки и вложения",
                "config/lists/discord-images.txt",
                "media.discordapp.net, images-ext-1.discordapp.net",
                "162.159.137.232");

            var decision = DiscordTuner.Decide(
                report,
                DiscordSymptoms.MediaOrImages,
                new DiscordTrialResults { ServicePins = [pin] });

            Assert.False(decision.Tune!.Active);
            Assert.Single(decision.ServicePins);

            window.ShowMeasureOutcome(report, decision, null);

            var primary = (Button)window.FindName("PrimaryAction");
            var status = (TextBlock)window.FindName("Status");
            Assert.Equal("Применить", primary.Content);
            Assert.True(primary.IsEnabled);
            Assert.Contains("пин:", status.Text);
            Assert.Contains("Discord — картинки и вложения", status.Text);
        });
    }

    [Fact]
    public void Footer_buttons_fit_without_overlap_at_min_width_with_clear_cache_visible()
    {
        Sta.Run(() =>
        {
            var window = new DiscordTuneWindow
            {
                Width = 760,
                Height = 520,
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
            };

            try
            {
                window.Show();

                var back = (Button)window.FindName("BackSymptoms");
                var remeasure = (Button)window.FindName("Remeasure");
                var rollback = (Button)window.FindName("Rollback");
                var clearCache = (Button)window.FindName("ClearCache");
                var close = (Button)window.FindName("CloseButton");
                var primary = (Button)window.FindName("PrimaryAction");

                back.Visibility = System.Windows.Visibility.Visible;
                remeasure.Visibility = System.Windows.Visibility.Visible;
                rollback.Visibility = System.Windows.Visibility.Visible;
                clearCache.Visibility = System.Windows.Visibility.Visible;
                primary.Content = "Обновить замер";

                window.UpdateLayout();

                var leftEnd = clearCache.TranslatePoint(new System.Windows.Point(clearCache.ActualWidth, 0), window).X;
                var rightStart = close.TranslatePoint(new System.Windows.Point(0, 0), window).X;
                var rightEnd = primary.TranslatePoint(new System.Windows.Point(primary.ActualWidth, 0), window).X;

                Assert.True(clearCache.ActualWidth > 0);
                Assert.True(leftEnd < rightStart, $"Левые кнопки ({leftEnd:F1}) налезли на правые ({rightStart:F1}) при MinWidth=760");
                Assert.True(rightEnd <= window.ActualWidth, $"Правая кнопка ({rightEnd:F1}) вылезла за край окна ({window.ActualWidth:F1})");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Decision_step_enables_apply_when_only_cleanup_fixes_are_proposed()
    {
        Sta.Run(() =>
        {
            var window = new DiscordTuneWindow();
            var report = new DiscordProbeReport
            {
                Targets = DiscordNodes.Specs.Select(s => new DiscordTargetResult
                {
                    Kind = s.Kind,
                    Label = s.Label,
                    DnsHost = s.DnsHost,
                    Sni = s.Sni,
                    Port = s.Port,
                    Address = "162.159.135.232",
                    Tries = 2,
                    TcpOk = 2,
                    TlsOk = 2,
                    BestTcpMs = 20,
                    BestTlsMs = 60,
                    Detail = "отвечает (60 мс)",
                }).ToList(),
                ForeignHosts = ["discord.com", "updates.discord.com"],
                ForeignHostsFromFlowseal = true,
                Log = new DiscordLogInsights(),
                Desync = true,
                Aside = true,
            };

            var decision = DiscordTuner.Decide(
                report,
                DiscordSymptoms.StartupOrUpdates,
                context: new DiscordTunerContext
                {
                    CanWriteHosts = true,
                    PresetFakeSwaps = [new FakeSwap("Universal V14 Lite", "updates.discord.com", 0, "fake_default_tls")],
                });

            Assert.False(decision.Tune!.Active);
            Assert.True(decision.HasCleanupFixes);

            window.ShowMeasureOutcome(report, decision, null);

            var primary = (Button)window.FindName("PrimaryAction");
            var status = (TextBlock)window.FindName("Status");
            Assert.Equal("Применить", primary.Content);
            Assert.True(primary.IsEnabled);
            Assert.Contains("убрать чужие hosts (2)", status.Text);
            Assert.Contains("сбросить подмены секций (1)", status.Text);
        });
    }

    [Fact]
    public void Rollback_session_accumulates_capture_and_cleanup_across_steps()
    {
        Sta.Run(() =>
        {
            var window = new DiscordTuneWindow();
            var initialTune = new DiscordTune { VoiceFakeBlob = "stun.bin" };
            var step1Cleanup = new NetZapret.Supervisor.TuneCleanupApplied(
                [new RemovedForeignHost("162.159.135.232", "discord.com", null)],
                "hosts.bak",
                [],
                []);

            window.RollbackSession.RecordStep(initialTune, CaptureWidth.Sites, stepChangedCapture: true, [], false, step1Cleanup);
            var rollbackBtn = (Button)window.FindName("Rollback");
            window.ShowRollback(saved: null);
            Assert.Equal(System.Windows.Visibility.Visible, rollbackBtn.Visibility);

            var beforeStep2 = window.RollbackSession.CaptureSnapshot();
            window.RollbackSession.RecordStep(
                new DiscordTune { VoiceFakeBlob = "stun2.bin" },
                CaptureWidth.Preset,
                stepChangedCapture: false,
                [],
                false,
                new NetZapret.Supervisor.TuneCleanupApplied([], null, [], [new FakeSwap("Universal V14", "updates.discord.com", 0, "fake_default_tls")]));

            Assert.Equal(initialTune, window.RollbackSession.InitialTune);
            Assert.Equal(CaptureWidth.Sites, window.RollbackSession.InitialCapture);
            Assert.True(window.RollbackSession.CaptureChanged);
            Assert.Single(window.RollbackSession.Cleanup.RemovedForeignHosts);
            Assert.Single(window.RollbackSession.Cleanup.RemovedFakeSwaps);

            window.RollbackSession.Restore(beforeStep2);
            window.ShowRollback(saved: null);
            Assert.Equal(System.Windows.Visibility.Visible, rollbackBtn.Visibility);
            Assert.True(window.RollbackSession.CaptureChanged);
            Assert.Equal(CaptureWidth.Sites, window.RollbackSession.InitialCapture);
            Assert.Single(window.RollbackSession.Cleanup.RemovedForeignHosts);
            Assert.Empty(window.RollbackSession.Cleanup.RemovedFakeSwaps);

            window.RollbackSession.Reset();
            window.ShowRollback(saved: null);
            Assert.Equal(System.Windows.Visibility.Collapsed, rollbackBtn.Visibility);
        });
    }

    [Fact]
    public void Voice_ladder_hints_tell_user_not_to_click_remove_before_next_blob()
    {
        var first = new DiscordTune { VoiceIpFallback = true, VoiceFakeBlob = "ACTIVE_DISCORD_UDP.bin" };
        var step1 = DiscordTuneWindow.BuildSymptomsStatus(first);
        Assert.Contains("1 из 4", step1);
        Assert.Contains("quic_initial_vk_com", step1);
        Assert.Contains("не нужно", step1);

        var applied1 = DiscordTuneWindow.BuildAppliedVoiceStatus(first);
        Assert.Contains("1 из 4", applied1);
        Assert.Contains("quic_initial_vk_com", applied1);
        Assert.Contains("не нажимайте «Снять»", applied1);

        var last = new DiscordTune { VoiceIpFallback = true, VoiceFakeBlob = "stun.bin" };
        var stepLast = DiscordTuneWindow.BuildSymptomsStatus(last);
        Assert.Contains("4 из 4", stepLast);
        Assert.Contains("последняя", stepLast);

        var appliedLast = DiscordTuneWindow.BuildAppliedVoiceStatus(last);
        Assert.Contains("4 из 4", appliedLast);
        Assert.Contains("последняя", appliedLast);
    }

    [Fact]
    public void FakePickerWindow_shows_warning_when_section_is_inactive()
    {
        Sta.Run(() =>
        {
            var slot = new NetZapret.Zapret.FakeSlot(
                "Discord voice (IP fallback)",
                0,
                "fake:blob=stun_pat",
                "stun_pat",
                "stun.bin",
                Udp: true);
            var offer = new[] { new NetZapret.Zapret.FakeBlob("stun2.bin", NetZapret.Zapret.FakeKind.Udp, false) };

            var activePicker = new FakePickerWindow(slot, offer, chosen: null, zapretRoot: null);
            var activeWarn = (TextBlock)activePicker.FindName("InactiveWarn");
            Assert.Equal(System.Windows.Visibility.Collapsed, activeWarn.Visibility);

            var inactivePicker = new FakePickerWindow(
                slot,
                offer,
                chosen: null,
                zapretRoot: null,
                inactiveReason: "секция не запущена — в «Маршрутах» → Discord → «Звук голоса (адреса)» выбран не «Десинк»");
            var inactiveWarn = (TextBlock)inactivePicker.FindName("InactiveWarn");
            Assert.Equal(System.Windows.Visibility.Visible, inactiveWarn.Visibility);
            Assert.Contains("Звук голоса (адреса)", inactiveWarn.Text);
        });
    }
}

using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NetZapret.Core;
using NetZapret.Gui.Views;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>Окно автонастройки YouTube (4 шага, 14.12).</summary>
public sealed class YoutubeTuneWindowTests
{
    private static VideoNode Node(int ping, int tcp, int quic, NodeFilter filter = NodeFilter.GoogleOnly) => new()
    {
        Host = $"rr1---sn-yt{ping}x{tcp}{VideoNodes.Zone}",
        Address = "173.194.10.38",
        Tries = 3,
        Tcp = tcp,
        QuicTries = 3,
        Quic = quic,
        Filter = filter,
        PingMs = ping,
    };

    [Fact]
    public void Symptoms_step_renders_five_toggles_and_updates_selection()
    {
        Sta.Run(() =>
        {
            var window = new YoutubeTuneWindow();
            var body = (StackPanel)window.FindName("Body");
            var tiles = body.Children.OfType<Button>().ToList();

            Assert.Equal(5, tiles.Count);
            Assert.Equal("Проверить", ((Button)window.FindName("PrimaryAction")).Content);

            bool hadThumb = window.SelectedSymptoms.HasFlag(YoutubeSymptoms.ThumbnailsBroken);
            bool hadStreams = window.SelectedSymptoms.HasFlag(YoutubeSymptoms.StreamsFreeze);

            // Щёлкаем по «Превью» (индекс 1) и «Стримы» (индекс 4).
            tiles[1].RaiseEvent(new System.Windows.RoutedEventArgs(ButtonBase.ClickEvent));
            tiles[4].RaiseEvent(new System.Windows.RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.Equal(!hadThumb, window.SelectedSymptoms.HasFlag(YoutubeSymptoms.ThumbnailsBroken));
            Assert.Equal(!hadStreams, window.SelectedSymptoms.HasFlag(YoutubeSymptoms.StreamsFreeze));

            // Повторный щелчок возвращает исходное состояние.
            tiles[1].RaiseEvent(new System.Windows.RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(hadThumb, window.SelectedSymptoms.HasFlag(YoutubeSymptoms.ThumbnailsBroken));
        });
    }

    [Fact]
    public void Decision_step_renders_choices_parts_and_nodes_tables()
    {
        Sta.Run(() =>
        {
            var window = new YoutubeTuneWindow();
            var report = new VideoNodesReport
            {
                Nodes = Enumerable.Range(0, 6).Select(i => Node(35 + i, 2, 2)).ToList(),
                Parts =
                [
                    new YoutubePartResult { Kind = YoutubePartKind.Site, Label = "Страница YouTube", Host = "www.youtube.com", Address = "142.250.74.78", Tries = 2, TcpOk = 2, TlsOk = 2, BestTlsMs = 42, QuicTries = 3, QuicOk = 3, Detail = "отвечает (42 мс)" },
                    new YoutubePartResult { Kind = YoutubePartKind.Thumbnails, Label = "Превью роликов", Host = "i.ytimg.com", Address = "192.178.41.6", Tries = 2, TcpOk = 2, TlsOk = 0, QuicTries = 3, QuicOk = 0, Detail = "TLS таймаут" },
                    new YoutubePartResult { Kind = YoutubePartKind.Avatars, Label = "Аватарки каналов", Host = "yt3.ggpht.com", Address = "142.250.74.65", Tries = 2, TcpOk = 2, TlsOk = 2, BestTlsMs = 39, QuicTries = 3, QuicOk = 3, Detail = "отвечает (39 мс)" },
                ],
                Desync = true,
            };

            var decision = YoutubeTuner.Decide(
                report,
                YoutubeSymptoms.ThumbnailsBroken | YoutubeSymptoms.StreamsFreeze,
                new YoutubeTrialResults { ThumbnailsExtraCidr = "192.178.0.0/16" },
                new YoutubeTunerContext
                {
                    RecipeOn = true,
                    PresetHasRecipe = true,
                    PresetHasQuicUpgrade = true,
                    AvailableQuicBlobs = YoutubeTuner.QuicBlobLadder,
                });

            window.ShowMeasureOutcome(report, decision, null);

            var primary = (Button)window.FindName("PrimaryAction");
            Assert.Equal("Применить", primary.Content);
            Assert.True(primary.IsEnabled);

            var body = (StackPanel)window.FindName("Body");
            var grids = body.Children.OfType<Grid>().ToList();
            Assert.Equal(3, grids.Count); // Что поменять + Страница и превью + Узлы видео
        });
    }

    [Fact]
    public void Decision_step_enables_apply_when_only_service_pin_is_proposed()
    {
        Sta.Run(() =>
        {
            var window = new YoutubeTuneWindow();
            var report = new VideoNodesReport
            {
                Nodes = Enumerable.Range(0, 6).Select(i => Node(25 + i, 3, 3, NodeFilter.Open)).ToList(),
                Parts =
                [
                    new YoutubePartResult
                    {
                        Kind = YoutubePartKind.Site,
                        Label = "Страница YouTube",
                        Host = "www.youtube.com",
                        Address = "142.250.74.78",
                        Tries = 2,
                        TcpOk = 0,
                        TlsOk = 0,
                        AsideTcpOk = false,
                        Detail = "TCP закрыт и мимо десинка",
                    },
                ],
                Desync = true,
            };

            var pin = new YoutubeServicePinPick("youtube", "YouTube", "config/lists/youtube.txt", "www.youtube.com", "64.233.162.198");
            var decision = YoutubeTuner.Decide(
                report,
                YoutubeSymptoms.SiteBroken,
                new YoutubeTrialResults { SitePin = pin },
                new YoutubeTunerContext { RecipeOn = true, PresetHasRecipe = true, PresetHasQuicUpgrade = true });

            Assert.False(decision.Tune!.Active);
            Assert.NotNull(decision.ServicePin);

            window.ShowMeasureOutcome(report, decision, null);

            var primary = (Button)window.FindName("PrimaryAction");
            var status = (TextBlock)window.FindName("Status");
            Assert.Equal("Применить", primary.Content);
            Assert.True(primary.IsEnabled);
            Assert.Contains("пин:", status.Text);
            Assert.Contains("YouTube", status.Text);
        });
    }

    [Fact]
    public void Footer_buttons_fit_without_overlap_at_min_width_with_all_buttons_visible()
    {
        Sta.Run(() =>
        {
            var window = new YoutubeTuneWindow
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
                var close = (Button)window.FindName("CloseButton");
                var primary = (Button)window.FindName("PrimaryAction");

                back.Visibility = System.Windows.Visibility.Visible;
                remeasure.Visibility = System.Windows.Visibility.Visible;
                rollback.Visibility = System.Windows.Visibility.Visible;
                primary.Content = "Обновить замер";

                window.UpdateLayout();

                var leftEnd = rollback.TranslatePoint(new System.Windows.Point(rollback.ActualWidth, 0), window).X;
                var rightStart = close.TranslatePoint(new System.Windows.Point(0, 0), window).X;
                var rightEnd = primary.TranslatePoint(new System.Windows.Point(primary.ActualWidth, 0), window).X;

                Assert.True(rollback.ActualWidth > 0);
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
    public void Decision_step_disables_primary_and_shows_partial_tcp_when_site_and_thumbs_fail()
    {
        Sta.Run(() =>
        {
            var window = new YoutubeTuneWindow();
            var report = new VideoNodesReport
            {
                Nodes = Enumerable.Range(0, 10).Select(i => Node(22 + i * 2, tcp: 0, quic: 3, NodeFilter.Closed)).ToList(),
                Parts =
                [
                    new YoutubePartResult { Kind = YoutubePartKind.Site, Label = "Страница YouTube", Host = "www.youtube.com", Address = "142.251.157.4", Tries = 2, TcpOk = 1, TlsOk = 0, QuicTries = 3, QuicOk = 3, Detail = "TLS таймаут" },
                    new YoutubePartResult { Kind = YoutubePartKind.Thumbnails, Label = "Превью роликов", Host = "i.ytimg.com", Address = "142.251.145.6", Tries = 2, TcpOk = 1, TlsOk = 0, QuicTries = 3, QuicOk = 3, Detail = "TLS таймаут" },
                ],
                Desync = true,
            };

            var decision = YoutubeTuner.Decide(
                report,
                YoutubeSymptoms.PopularStall,
                new YoutubeTrialResults
                {
                    Site = new YoutubeRecipePick(null, null, "ни один не открыл", 8),
                    Thumbnails = new YoutubeRecipePick(null, null, "ни один не открыл", 8),
                    Video = new YoutubeRecipePick(null, null, "ни один не открыл", 8),
                },
                new YoutubeTunerContext { RecipeOn = true, PresetHasRecipe = true, PresetHasQuicUpgrade = true });

            window.ShowMeasureOutcome(report, decision, null);

            var primary = (Button)window.FindName("PrimaryAction");
            var status = (TextBlock)window.FindName("Status");
            Assert.False(primary.IsEnabled);
            Assert.Contains("страница не открылась", status.Text);
            Assert.Contains("VPN", status.Text);
            Assert.DoesNotContain("только «Превью видео»", status.Text);

            // При TCP 1/2 не должно писать «TCP ок, TLS 0/2».
            var body = (StackPanel)window.FindName("Body");
            var texts = body.Children.OfType<Grid>()
                .SelectMany(g => g.Children.OfType<TextBlock>())
                .Select(t => t.Text)
                .ToList();
            Assert.Contains("TCP 1/2, TLS 0/2", texts);
            Assert.DoesNotContain("TCP ок, TLS 0/2", texts);
        });
    }

    [Fact]
    public void Decision_step_disables_primary_when_only_thumbnails_need_vpn()
    {
        Sta.Run(() =>
        {
            var window = new YoutubeTuneWindow();
            var report = new VideoNodesReport
            {
                Nodes = Enumerable.Range(0, 6).Select(i => Node(25 + i, tcp: 3, quic: 3)).ToList(),
                Parts =
                [
                    new YoutubePartResult { Kind = YoutubePartKind.Site, Label = "Страница YouTube", Host = "www.youtube.com", Address = "142.251.157.4", Tries = 2, TcpOk = 2, TlsOk = 2, BestTlsMs = 60, QuicTries = 3, QuicOk = 3, Detail = "отвечает (60 мс)" },
                    new YoutubePartResult { Kind = YoutubePartKind.Thumbnails, Label = "Превью роликов", Host = "i.ytimg.com", Address = "142.251.145.6", Tries = 2, TcpOk = 2, TlsOk = 0, QuicTries = 3, QuicOk = 0, Detail = "TLS таймаут" },
                ],
                Desync = true,
            };

            var decision = YoutubeTuner.Decide(
                report,
                YoutubeSymptoms.ThumbnailsBroken,
                new YoutubeTrialResults { Thumbnails = new YoutubeRecipePick(null, null, "ни один не открыл", 8) },
                new YoutubeTunerContext { RecipeOn = true, PresetHasRecipe = true, PresetHasQuicUpgrade = true });

            window.ShowMeasureOutcome(report, decision, null);

            var primary = (Button)window.FindName("PrimaryAction");
            var status = (TextBlock)window.FindName("Status");
            Assert.False(primary.IsEnabled);
            Assert.Contains("Превью (i.ytimg.com)", status.Text);
        });
    }

    [Fact]
    public void Decision_step_enables_apply_when_only_cleanup_fixes_are_proposed()
    {
        Sta.Run(() =>
        {
            var window = new YoutubeTuneWindow();
            var report = new VideoNodesReport
            {
                Nodes = Enumerable.Range(0, 6).Select(i => Node(25 + i, tcp: 3, quic: 3, NodeFilter.Open)).ToList(),
                ForeignHosts = ["www.youtube.com"],
                Desync = true,
            };

            var decision = YoutubeTuner.Decide(
                report,
                YoutubeSymptoms.SiteBroken,
                trials: null,
                new YoutubeTunerContext
                {
                    CanWriteHosts = true,
                    RecipeOn = true,
                    PresetHasRecipe = true,
                    PresetHasQuicUpgrade = true,
                });

            Assert.False(decision.Tune!.Active);
            Assert.True(decision.HasCleanupFixes);

            window.ShowMeasureOutcome(report, decision, null);

            var primary = (Button)window.FindName("PrimaryAction");
            var status = (TextBlock)window.FindName("Status");
            Assert.Equal("Применить", primary.Content);
            Assert.True(primary.IsEnabled);
            Assert.Contains("убрать чужие hosts (1)", status.Text);
        });
    }

    [Fact]
    public void Rollback_session_accumulates_multiple_steps_and_keeps_rollback_button_visible()
    {
        Sta.Run(() =>
        {
            var window = new YoutubeTuneWindow();
            var initialTune = new YoutubeTune { Nodes = false };
            var step1Cleanup = new NetZapret.Supervisor.TuneCleanupApplied(
                [new RemovedForeignHost("142.250.74.78", "www.youtube.com", null)],
                "hosts.bak",
                [],
                []);

            window.RollbackSession.RecordStep(initialTune, null, false, [], false, step1Cleanup);
            var rollbackBtn = (Button)window.FindName("Rollback");
            window.ShowRollback(saved: null);
            Assert.Equal(System.Windows.Visibility.Visible, rollbackBtn.Visibility);

            var beforeStep2 = window.RollbackSession.CaptureSnapshot();
            window.RollbackSession.RecordStep(
                new YoutubeTune { SiteRecipeId = "fake-multidisorder" },
                null,
                false,
                [],
                false,
                new NetZapret.Supervisor.TuneCleanupApplied([], null, [], [new FakeSwap("Universal V14", "youtube.com (QUIC)", 0, "fake_default_quic")]));

            Assert.Equal(initialTune, window.RollbackSession.InitialTune);
            Assert.Single(window.RollbackSession.Cleanup.RemovedForeignHosts);
            Assert.Single(window.RollbackSession.Cleanup.RemovedFakeSwaps);

            // Автооткат 2-го шага сохраняет 1-й шаг в истории, и кнопка «Откатить» остаётся видимой.
            window.RollbackSession.Restore(beforeStep2);
            window.ShowRollback(saved: null);
            Assert.Equal(System.Windows.Visibility.Visible, rollbackBtn.Visibility);
            Assert.Single(window.RollbackSession.Cleanup.RemovedForeignHosts);
            Assert.Empty(window.RollbackSession.Cleanup.RemovedFakeSwaps);

            // После ручного отката сессия сбрасывается и при отсутствии сохранённой настройки кнопка скрывается.
            window.RollbackSession.Reset();
            window.ShowRollback(saved: null);
            Assert.Equal(System.Windows.Visibility.Collapsed, rollbackBtn.Visibility);
        });
    }
}

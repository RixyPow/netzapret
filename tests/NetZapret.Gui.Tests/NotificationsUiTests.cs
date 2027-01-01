using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Notifications;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

public sealed class NotificationsUiTests
{
    [Fact]
    public void StatusView_bell_badge_tracks_unread_count_and_urgent_tone()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-ui-bell-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new NotificationStore(
                Path.Combine(dir, "notifications.json"),
                Path.Combine(dir, "report-tickets.json"));
            var hub = new NotificationHub(store);

            Sta.Run(() =>
            {
                var view = new StatusView(advanced: false) { Width = 900, Height = 700 };
                var window = new Window
                {
                    SizeToContent = SizeToContent.WidthAndHeight,
                    Left = -6000,
                    Top = 0,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    Content = view,
                };

                window.Show();
                Pump();

                view.BindNotificationsForTest(hub);
                Pump();

                var badge = (Border)view.FindName("NoticesBadge");
                var countText = (TextBlock)view.FindName("NoticesCount");
                Assert.Equal(Visibility.Collapsed, badge.Visibility);

                // Загружаем 2 непрочитанных (Info + Urgent).
                store.SaveState(new NotificationsState
                {
                    Announcements =
                    [
                        new NoticeItem
                        {
                            Id = "n1",
                            Level = NoticeLevel.Info,
                            Title = "Обычная новость",
                            Body = "Текст 1",
                            PublishedAt = DateTimeOffset.UtcNow,
                        },
                        new NoticeItem
                        {
                            Id = "n2",
                            Level = NoticeLevel.Urgent,
                            Title = "Срочно",
                            Body = "Текст 2",
                            PublishedAt = DateTimeOffset.UtcNow,
                        },
                    ],
                });

                var hub2 = new NotificationHub(store);
                view.BindNotificationsForTest(hub2);
                Pump();

                Assert.Equal(Visibility.Visible, badge.Visibility);
                Assert.Equal("2", countText.Text);

                // Бейдж обязан полностью помещаться внутри Page (иначе PART_ScrollContentPresenter
                // в PageScroll обрезает его по правому и верхнему краю).
                var page = (FrameworkElement)view.FindName("Page");
                var badgeBounds = badge.TransformToAncestor(page)
                    .TransformBounds(new Rect(0, 0, badge.ActualWidth, badge.ActualHeight));
                Assert.True(badge.ActualWidth >= 16 && badge.ActualHeight >= 16,
                    $"Ожидались ненулевые размеры бейджа: {badge.ActualWidth:F1}x{badge.ActualHeight:F1}");
                Assert.True(badgeBounds.Left >= -0.5 && badgeBounds.Top >= -0.5,
                    $"Бейдж выходит за левый/верхний край Page: ({badgeBounds.Left:F1}, {badgeBounds.Top:F1})");
                Assert.True(badgeBounds.Right <= page.ActualWidth + 0.5,
                    $"Бейдж обрезается правым краем Page: Right={badgeBounds.Right:F1} > Page={page.ActualWidth:F1}");

                hub2.MarkAllRead();
                Pump();

                Assert.Equal(Visibility.Collapsed, badge.Visibility);

                window.Hide();
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MainWindow_inbox_opens_renders_filters_marks_read_and_closes_ticket()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-ui-inbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new NotificationStore(
                Path.Combine(dir, "notifications.json"),
                Path.Combine(dir, "report-tickets.json"));
            store.AddTicket(new SubmittedTicket
            {
                TicketId = "NZ-976EA2",
                ReplyToken = "0123456789abcdef0123456789abcdef",
                Summary = "Проблема с DNS",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            store.SaveState(new NotificationsState
            {
                Announcements =
                [
                    new NoticeItem
                    {
                        Id = "ann-1",
                        Kind = NoticeKind.Announcement,
                        Level = NoticeLevel.Info,
                        Title = "Новая версия 1.15.0",
                        Body = "Появился центр уведомлений.",
                        PublishedAt = DateTimeOffset.UtcNow.AddHours(-2),
                        Url = "https://t.me/netzapret23",
                        ActionLabel = "Телеграм-канал",
                    },
                ],
                Replies =
                [
                    new NoticeItem
                    {
                        Id = "reply:NZ-976EA2:1",
                        Kind = NoticeKind.ReportReply,
                        Level = NoticeLevel.Important,
                        Title = "Ответ по NZ-976EA2 · Проблема с DNS",
                        Body = "Попробуйте переключить DNS на Cloudflare.",
                        PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                        ActionSection = "dns",
                        ActionLabel = "Открыть «DNS»",
                        TicketId = "NZ-976EA2",
                    },
                ],
                LastCheckedAt = DateTimeOffset.UtcNow,
                LastSource = "GitHub",
            });

            var hub = new NotificationHub(store);

            Sta.Run(() =>
            {
                var preloaded = AppSettings.Fresh with { OnboardingDone = true };
                var window = new MainWindow(preloaded, AppSettings.ReadResult.Read)
                {
                    Left = -6000,
                    Top = 0,
                    ShowInTaskbar = false,
                };
                window.Show();
                Pump();

                window.BindNotificationsForTest(hub);
                Pump();

                var railStatus = (RadioButton)window.FindName("RailStatus");
                Assert.True(RailBadge.GetShown(railStatus));

                window.OpenInbox();
                Pump();

                var inboxLayer = (Grid)window.FindName("InboxLayer");
                var itemsPanel = (StackPanel)window.FindName("InboxItemsPanel");
                var ticketsBanner = (Border)window.FindName("InboxTicketsBanner");
                var filterReplies = (RadioButton)window.FindName("InboxFilterReplies");

                Assert.Equal(Visibility.Visible, inboxLayer.Visibility);
                Assert.Equal(Visibility.Visible, ticketsBanner.Visibility);
                Assert.Equal(2, itemsPanel.Children.Count);

                // Фильтр «Мои отчёты» оставляет только ответ по тикету.
                filterReplies.IsChecked = true;
                window.RefreshInboxView();
                Assert.Single(itemsPanel.Children);

                // Закрытие тикета и отметка всех прочитанными.
                hub.CloseTicket("NZ-976EA2");
                hub.MarkAllRead();
                Pump();

                Assert.Equal(Visibility.Collapsed, ticketsBanner.Visibility);
                Assert.False(RailBadge.GetShown(railStatus));

                window.CloseInbox();
                Assert.Equal(Visibility.Collapsed, inboxLayer.Visibility);

                window.Hide();
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MoreView_has_CheckNoticesSwitch_reflecting_settings()
    {
        Sta.Run(() =>
        {
            var view = new MoreView { Width = 1000, Height = 800 };
            var window = new Window
            {
                SizeToContent = SizeToContent.WidthAndHeight,
                Left = -6000,
                Top = 0,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                Content = view,
            };

            window.Show();
            Pump();

            var toggle = Assert.IsType<ToggleButton>(view.FindName("CheckNoticesSwitch"));
            var word = Assert.IsType<TextBlock>(view.FindName("CheckNoticesWord"));
            Assert.NotNull(toggle.IsChecked);
            Assert.Contains(word.Text, new[] { "вкл.", "выкл." });

            window.Hide();
        });
    }

    [Fact]
    public void ReportSendWindow_offers_to_continue_open_ticket_and_updates_header()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-ui-cont-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var zipPath = Path.Combine(dir, "netzapret-report-test.zip");
            File.WriteAllBytes(zipPath, [0x50, 0x4B, 0x03, 0x04, 0x00, 0x00]);
            var report = new NetZapret.Supervisor.SupportReportResult(zipPath, ["summary.txt"]);

            var store = new NotificationStore(
                Path.Combine(dir, "notifications.json"),
                Path.Combine(dir, "report-tickets.json"));
            var hub = new NotificationHub(store);
            hub.RegisterTicket("NZ-77CC88", "0123456789abcdef0123456789abcdef", "Проблема с DNS");

            Sta.Run(() =>
            {
                var window = new ReportSendWindow(report, tunnelProxy: null, notificationsHub: hub)
                {
                    Left = -6000,
                    Top = 0,
                    ShowInTaskbar = false,
                };
                window.Show();
                Pump();

                var box = (Border)window.FindName("ContinueTicketBox");
                var check = (CheckBox)window.FindName("ContinueTicketCheck");
                var header = (TextBlock)window.FindName("HeaderTitle");

                Assert.Equal(Visibility.Visible, box.Visibility);
                Assert.True(check.IsChecked);
                Assert.Contains("NZ-77CC88", header.Text);

                check.IsChecked = false;
                Pump();
                Assert.DoesNotContain("NZ-77CC88", header.Text);

                window.Hide();
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MainWindow_inbox_collapses_and_expands_long_formatted_reply()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-ui-expand-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new NotificationStore(
                Path.Combine(dir, "notifications.json"),
                Path.Combine(dir, "report-tickets.json"));

            const string longBody = """
            Посмотрел твой отчёт — в логах видно **конфликт DNS** с роутером. Сделай по шагам:

            1. Перейди на вкладку **DNS** и переключи режим на `Split-DNS`.
            2. Поставь основным `Cloudflare (DoH)` и сохрани.
            - Если после перезапуска не откроется — глянь `discord.com` в «Проверке блокировок».

            ```
            nz check discord.com
            ```

            После проверки приложи свежий отчёт прямо сюда в это же обращение.
            """;

            store.SaveState(new NotificationsState
            {
                Replies =
                [
                    new NoticeItem
                    {
                        Id = "reply:NZ-55AA11:1",
                        Kind = NoticeKind.ReportReply,
                        Level = NoticeLevel.Important,
                        Title = "Ответ по NZ-55AA11",
                        Body = longBody,
                        PublishedAt = DateTimeOffset.UtcNow,
                        TicketId = "NZ-55AA11",
                    },
                ],
            });

            var hub = new NotificationHub(store);

            Sta.Run(() =>
            {
                var preloaded = AppSettings.Fresh with { OnboardingDone = true, Animations = false };
                var window = new MainWindow(preloaded, AppSettings.ReadResult.Read)
                {
                    Left = -6000,
                    Top = 0,
                    ShowInTaskbar = false,
                };
                window.Show();
                Pump();

                window.BindNotificationsForTest(hub);
                window.OpenInbox();
                Pump();

                var itemsPanel = (StackPanel)window.FindName("InboxItemsPanel");
                var expandLink = FindTextBlockByTag(itemsPanel, "expand");
                Assert.NotNull(expandLink);

                expandLink!.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                    System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonUpEvent,
                });
                Pump();

                var collapseLink = FindTextBlockByTag(itemsPanel, "collapse");
                Assert.NotNull(collapseLink);

                window.Hide();
            });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static TextBlock? FindTextBlockByTag(DependencyObject root, string tag)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tb && string.Equals(tb.Tag as string, tag, StringComparison.Ordinal))
                return tb;
            if (FindTextBlockByTag(child, tag) is { } found)
                return found;
        }
        return null;
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}

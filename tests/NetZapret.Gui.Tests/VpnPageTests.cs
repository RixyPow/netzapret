using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Gui.Views;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Список вкладки VPN меняется по месту, и элементы окна в нём не двоятся.
/// </summary>
/// <remarks>
/// 19.10 у владельца: свернул папку пула — окно упало в
/// VirtualizingStackPanel.OnItemsReplace. Плашка «Подписки» — элемент окна,
/// а не данные, — вставала на новое место, ещё стоя на старом.
/// </remarks>
public sealed class VpnPageTests
{
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static T? Below<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);

            if (child is T found)
                return found;

            if (Below<T>(child) is { } deeper)
                return deeper;
        }

        return null;
    }

    private static ServerRow Server(string tag) => new(
        tag, "Подписка", tag, "EE", Visibility.Collapsed, null, Visibility.Collapsed,
        "Vless", "1.2.3.4:443", "100 мс", Brushes.Gray, "выбрать", true, true);

    [Fact]
    public void Folding_a_pool_folder_does_not_break_the_list()
    {
        Sta.Run(() =>
        {
            var view = new VpnView();
            var window = new Window
            {
                Width = 1000, Height = 700, Left = -4000, Top = 0,
                ShowInTaskbar = false, WindowStyle = WindowStyle.None,
                Content = view,
            };

            window.Show();
            window.UpdateLayout();
            Pump();

            var pool = new PoolRow
            {
                Pool = new ServerPool("p1", "Россия", ["A", "B", "C"]),
                Servers = [Server("A"), Server("B"), Server("C")],
            };

            typeof(VpnView).GetField("_poolRows", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(view, new List<PoolRow> { pool });

            var show = typeof(VpnView).GetMethod("ShowPage", BindingFlags.NonPublic | BindingFlags.Instance)!;

            // Раскрыть, свернуть и снова — плашки подписок и подпись съезжают
            // в обе стороны.
            // Прокручено вниз, как у владельца: верх вкладки уже не нарисован.
            pool.Open = true;
            show.Invoke(view, null);
            window.UpdateLayout();
            Below<System.Windows.Controls.ScrollViewer>(view)?.ScrollToEnd();
            window.UpdateLayout();
            Pump();

            var items = (System.Collections.ObjectModel.ObservableCollection<object>)typeof(VpnView)
                .GetField("_items", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view)!;

            // Падение в тесте не повторяется — у владельца верх списка был не
            // нарисован, — поэтому сторожим саму причину: элемент окна ни
            // в одно мгновение не стоит в списке дважды.
            int worst = 0;
            items.CollectionChanged += (_, _) => worst = Math.Max(worst,
                items.OfType<UIElement>().GroupBy(e => e).Max(g => g.Count()));

            foreach (var open in new[] { false, true, false, true, false })
            {
                pool.Open = open;
                show.Invoke(view, null);
                window.UpdateLayout();
                Pump();
            }

            Assert.Equal(1, worst);

            // Закрыть нельзя: закрытие последнего окна гасит общее приложение тестов.
            window.Hide();
        });
    }

    [Fact]
    public void Vpn_sub_row_hides_unlimited_bar_and_collapses_announce_when_folded()
    {
        Sta.Run(() =>
        {
            var unlimited = new SubRow
            {
                Entry = new SubscriptionEntry { Name = "A", Url = "https://example.invalid/a" },
                Active = true,
                Open = false,
                Usage = new UsageForecast { Label = "152,1 ГБ / ∞", Fraction = null, Expires = "Истекает: 15.01.2027" },
                Announce = "Новости",
            };

            Assert.Equal(Visibility.Collapsed, unlimited.UsageBarShown);
            Assert.Equal(Visibility.Visible, unlimited.UsageInlineShown);
            Assert.Equal("· 152,1 ГБ · Истекает: 15.01.2027", unlimited.UsageInlineText);
            Assert.Equal(Visibility.Visible, unlimited.AnnounceBadgeShown);
            Assert.Equal(Visibility.Collapsed, unlimited.AnnounceExpandedShown);
            Assert.Equal(Application.Current.FindResource("Border"), unlimited.Edge);

            unlimited.Open = true;
            unlimited.IsCurrentOwner = true;
            Assert.Equal(Visibility.Collapsed, unlimited.AnnounceBadgeShown);
            Assert.Equal(Visibility.Visible, unlimited.AnnounceExpandedShown);
            Assert.Equal(Application.Current.FindResource("Accent"), unlimited.Edge);

            var limited = new SubRow
            {
                Entry = new SubscriptionEntry { Name = "B", Url = "https://example.invalid/b" },
                Usage = new UsageForecast { Label = "42 / 100 ГБ", Fraction = 0.42, Expires = "до 28.01" },
            };

            Assert.Equal(Visibility.Visible, limited.UsageBarShown);
            Assert.Equal(Visibility.Collapsed, limited.UsageInlineShown);
        });
    }

    [Fact]
    public void Vpn_feature_cards_arrange_side_by_side_and_recent_scrolls()
    {
        Sta.Run(() =>
        {
            var view = new VpnView();

            var showWarp = typeof(VpnView).GetMethod("ShowWarp", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var showKill = typeof(VpnView).GetMethod("ShowKillSwitch", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var showWidth = typeof(VpnView).GetMethod("ShowWidth", BindingFlags.NonPublic | BindingFlags.Instance)!;

            // Все три необязательные карточки скрыты -> блок свёрнут полностью.
            var allHidden = new AppSettings { WarpCard = false, LocalProxyCard = false, KillSwitchCard = false };
            showWarp.Invoke(view, [allHidden]);
            showKill.Invoke(view, [allHidden]);
            Assert.Equal(Visibility.Collapsed, view.FeatureGrid.Visibility);

            // Две видимые карточки на широком экране -> встают рядом в одну строку (2 колонки + 1 разделитель).
            showWidth.Invoke(view, [1400.0]);
            var twoShown = new AppSettings { WarpCard = false, LocalProxyCard = true, LocalProxyOn = true, KillSwitchCard = true };
            showWarp.Invoke(view, [twoShown]);
            showKill.Invoke(view, [twoShown]);
            Assert.Equal(Visibility.Visible, view.FeatureGrid.Visibility);
            Assert.Equal(3, view.FeatureGrid.ColumnDefinitions.Count);
            Assert.Equal(0, Grid.GetRow(view.LocalProxyCard));
            Assert.Equal(0, Grid.GetColumn(view.LocalProxyCard));
            Assert.Equal(0, Grid.GetRow(view.KillSwitchCard));
            Assert.Equal(2, Grid.GetColumn(view.KillSwitchCard));
            Assert.Equal("127.0.0.1:2080", view.LocalProxyLine.Text);
            Assert.Equal(Visibility.Collapsed, view.KillSwitchLine.Visibility);

            // На узком экране -> складываются стопкой (1 колонка, 2 строки).
            showWidth.Invoke(view, [900.0]);
            Assert.Single(view.FeatureGrid.ColumnDefinitions);
            Assert.Equal(2, view.FeatureGrid.RowDefinitions.Count);
            Assert.Equal(0, Grid.GetRow(view.LocalProxyCard));
            Assert.Equal(1, Grid.GetRow(view.KillSwitchCard));

            // Блок «Недавние серверы» ограничен по высоте и допускает вертикальную прокрутку.
            Assert.True(view.RecentScroll.MaxHeight > 0);
            Assert.Equal(ScrollBarVisibility.Auto, view.RecentScroll.VerticalScrollBarVisibility);
        });
    }
}

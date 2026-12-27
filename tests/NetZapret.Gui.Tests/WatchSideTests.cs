using System.Windows;
using System.Windows.Controls;
using NetZapret.Core.Connections;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Кольцо и правая колонка «Наблюдения» при «Куда: наружу» не считают
/// локальное и движок — владелец 10.10.
/// </summary>
public sealed class WatchSideTests
{
    [Fact]
    public void OutsideHidesLocalAndEngine() =>
        Assert.Equal([WatchRoute.Proxy, WatchRoute.Desync, WatchRoute.Direct], WatchView.SideRoutes(outsideOnly: true, route: null));

    [Fact]
    public void EverythingShowsAllFive() =>
        Assert.Equal(5, WatchView.SideRoutes(outsideOnly: false, route: null).Count);

    [Theory]
    [InlineData(WatchRoute.Proxy, 3)]
    [InlineData(WatchRoute.Local, 5)]
    [InlineData(WatchRoute.Engine, 5)]
    public void APickedRouteKeepsTheRingReadable(WatchRoute route, int shown) =>
        Assert.Equal(shown, WatchView.SideRoutes(outsideOnly: true, route).Count);

    /// <summary>
    /// Отчёт NZ-99E855 (27.12): «Проверить» на записи с нестандартным портом или игровым хостом
    /// возвращался раньше finally и оставлял в <c>_probe</c> освобождённый <c>CancellationTokenSource</c>,
    /// из-за чего закрытие карточки деталей роняло окно с <c>ObjectDisposedException</c>.
    /// </summary>
    [Fact]
    public void Check_non_web_entry_then_closing_details_does_not_throw_ObjectDisposedException()
    {
        Sta.Run(() =>
        {
            var view = new WatchView();
            var details = (UIElement)view.FindName("Details");
            var detailsText = (TextBlock)view.FindName("DetailsText");

            var udpGame = new WatchEntry(
                DateTimeOffset.Now,
                WatchRoute.Direct,
                "udp",
                "game.exe",
                "5.188.125.1:5055",
                "5.188.125.1:5055",
                "напрямую",
                Dropped: false);

            var t1 = view.CheckForTestAsync(udpGame);
            Assert.True(t1.IsCompletedSuccessfully);
            Assert.Equal(Visibility.Visible, details.Visibility);
            Assert.Contains("порт 5055", detailsText.Text);

            view.CloseDetailsForTest();
            Assert.Equal(Visibility.Collapsed, details.Visibility);

            var nonWebHost = new WatchEntry(
                DateTimeOffset.Now,
                WatchRoute.Direct,
                "tcp",
                "game.exe",
                "live03.ams.albion.zone:443",
                "5.188.125.2:443",
                "напрямую",
                Dropped: false);

            var t2 = view.CheckForTestAsync(nonWebHost);
            Assert.True(t2.IsCompletedSuccessfully);
            Assert.Equal(Visibility.Visible, details.Visibility);
            Assert.Contains("live03.ams.albion.zone", detailsText.Text);

            // Повторное закрытие и повторная проверка подряд не должны бросать ObjectDisposedException.
            view.CloseDetailsForTest();
            view.CloseDetailsForTest();
            Assert.Equal(Visibility.Collapsed, details.Visibility);
        });
    }
}

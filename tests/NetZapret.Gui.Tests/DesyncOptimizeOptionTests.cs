using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>Переключатель «Оптимизация winws2» на странице «Десинк» (13.12).</summary>
public sealed class DesyncOptimizeOptionTests
{
    [Fact]
    public void DesyncView_exposes_optimize_winws_toggle_and_responsive_rows()
    {
        Sta.Run(() =>
        {
            var view = new DesyncView { Width = 1290, Height = 794 };
            var tile = Assert.IsType<Button>(view.FindName("OptimizeWinwsTile"));
            var toggle = Assert.IsType<ToggleButton>(view.FindName("OptimizeWinwsSwitch"));
            var capture = Assert.IsType<Border>(view.FindName("CaptureTile"));
            Assert.NotNull(toggle);

            var window = new Window
            {
                SizeToContent = SizeToContent.WidthAndHeight,
                UseLayoutRounding = true,
                Left = -6000,
                Top = 0,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                Content = view,
            };

            window.Show();
            Pump(150);

            // На широком окне Game filter и Перехват в строке 0, Оптимизация — во всю ширину в строке 1.
            Assert.Equal(0, Grid.GetRow(capture));
            Assert.Equal(1, Grid.GetRow(tile));
            Assert.Equal(3, Grid.GetColumnSpan(tile));

            // На узком окне (< 760) все три плитки встают столбиком без наложения.
            view.Width = 680;
            Pump(150);

            Assert.Equal(1, Grid.GetRow(capture));
            Assert.Equal(2, Grid.GetRow(tile));
            Assert.Equal(3, Grid.GetColumnSpan(tile));

            window.Hide();
        });
    }

    private static void Pump(int ms)
    {
        var until = DateTime.Now.AddMilliseconds(ms);
        while (DateTime.Now < until)
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Подсказка значка «i» открывается щелчком, и щелчок не уходит в кнопку под ним
/// (жалоба 03.10: «значки вопроса не нажимаются и ничего не показывают»).
/// </summary>
public sealed class InfoTipTests
{
    private static MouseButtonEventArgs Press(RoutedEvent routed) =>
        new(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = routed };

    [Fact]
    public void A_click_opens_the_tip_and_stops_there()
    {
        Sta.Run(() =>
        {
            var info = new ContentControl { Content = "Пояснение" };
            info.SetResourceReference(FrameworkElement.StyleProperty, "Info");

            var window = new Window
            {
                Left = -6000, Width = 200, Height = 100, ShowInTaskbar = false,
                WindowStyle = WindowStyle.None, Content = info,
            };
            window.Show();
            info.ApplyTemplate();

            var border = (Border)VisualTreeHelper.GetChild(info, 0);

            // Стиль Info больше не создаёт лишний ToolTip заранее на каждый «i» —
            // хранит строку, а наведённый ToolTip строится WPF лениво при наведении.
            Assert.Equal("Пояснение", border.ToolTip);
            Assert.Equal(200, ToolTipService.GetInitialShowDelay(border));

            var down = Press(UIElement.PreviewMouseLeftButtonDownEvent);
            border.RaiseEvent(down);
            Assert.True(down.Handled);

            var up = Press(UIElement.PreviewMouseLeftButtonUpEvent);
            border.RaiseEvent(up);
            Assert.True(up.Handled);
            Assert.True(InfoTip.ClickTipOf(border) is { IsOpen: true, Content: TextBlock { Text: "Пояснение" } });

            // Открыта своя подсказка, наведённая на это время выключена — двух сразу не будет.
            Assert.False(ToolTipService.GetIsEnabled(border));

            // Второй щелчок закрывает и возвращает наведённую.
            border.RaiseEvent(Press(UIElement.PreviewMouseLeftButtonUpEvent));
            Assert.Null(InfoTip.ClickTipOf(border));
            Assert.True(ToolTipService.GetIsEnabled(border));

            // Обратная совместимость: явный ToolTip с TextBlock остаётся нетронутым службой WPF
            // (StaysOpen=true, IsOpen=false — иначе StaysOpen=false ронял окно 04.10).
            var explicitTip = new ToolTip { Content = new TextBlock { Text = "Явная подсказка" } };
            border.ToolTip = explicitTip;
            border.RaiseEvent(Press(UIElement.PreviewMouseLeftButtonUpEvent));
            Assert.True(InfoTip.ClickTipOf(border) is { IsOpen: true, Content: TextBlock { Text: "Явная подсказка" } });
            Assert.False(explicitTip.IsOpen);
            Assert.True(explicitTip.StaysOpen);
            border.RaiseEvent(Press(UIElement.PreviewMouseLeftButtonUpEvent));

            window.Close();
        });
    }
}

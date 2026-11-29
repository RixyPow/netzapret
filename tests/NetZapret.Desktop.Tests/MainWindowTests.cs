using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using NetZapret.Desktop;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(NetZapret.Desktop.Tests.HeadlessAppBuilder))]

namespace NetZapret.Desktop.Tests;

public static class HeadlessAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public sealed class MainWindowTests
{
    [AvaloniaFact]
    public async Task WindowButtonsSynchronizeWithEngineState()
    {
        var window = new MainWindow(new DashboardTests.TestController());
        window.Show();
        try
        {
            var start = window.FindControl<Button>("StartButton")!;
            var stop = window.FindControl<Button>("StopButton")!;
            var tunnel = window.FindControl<TextBlock>("TunnelLabel")!;
            var desync = window.FindControl<TextBlock>("DesyncLabel")!;

            Assert.Equal("Выключен", tunnel.Text);
            Assert.False(stop.IsEffectivelyEnabled);

            Click(window, start);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            Assert.Equal("Работает", tunnel.Text);
            Assert.Equal("Работает", desync.Text);
            Assert.True(stop.IsEffectivelyEnabled);
            Assert.False(start.IsEffectivelyEnabled);

            using (var frame = window.CaptureRenderedFrame())
            {
                Assert.NotNull(frame);
                Assert.True(frame.PixelSize.Width >= 500);
                if (Environment.GetEnvironmentVariable("NETZAPRET_TEST_UI_FRAME") is { Length: > 0 } path)
                    frame.Save(path, PngBitmapEncoderOptions.Default);
            }

            Click(window, stop);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            Assert.Equal("Выключен", tunnel.Text);
            Assert.True(start.IsEffectivelyEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    private static void Click(Window window, Button button)
    {
        window.UpdateLayout();
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
        Assert.True(center.HasValue);
        window.MouseDown(center.Value, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(center.Value, MouseButton.Left, RawInputModifiers.None);
    }
}

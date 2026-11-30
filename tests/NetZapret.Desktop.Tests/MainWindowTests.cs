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
    public void SidebarOpensTheLocalTools()
    {
        var window = new MainWindow(new DashboardTests.TestController());
        window.Show();
        try
        {
            var rail = window.FindControl<ListBox>("Sidebar")!;
            var telegram = window.FindControl<TelegramProxyView>("TelegramPage")!;
            var observation = window.FindControl<ObservationView>("ObservationPage")!;

            rail.SelectedItem = window.FindControl<ListBoxItem>("TelegramNavigation");
            Assert.True(telegram.IsVisible);
            Assert.False(telegram.FindControl<Button>("CopyButton")!.IsEffectivelyEnabled);
            Assert.False(observation.IsVisible);

            rail.SelectedItem = window.FindControl<ListBoxItem>("ObservationNavigation");
            Assert.True(observation.IsVisible);
            Assert.StartsWith("Всего соединений", observation.FindControl<TextBlock>("Status")!.Text);
            Assert.False(telegram.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MissingLinuxServiceOffersSetupAndKeepsStartDisabled()
    {
        var window = new MainWindow(new DashboardTests.SetupController());
        window.Show();

        try
        {
            Assert.True(window.FindControl<Button>("InstallServiceButton")!.IsVisible);
            Assert.False(window.FindControl<Button>("StartButton")!.IsEffectivelyEnabled);
        }
        finally
        {
            window.Close();
        }
    }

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

    [AvaloniaFact]
    public async Task ProfileTabOpensWithMaskedVpnAndValidatesEditedRules()
    {
        var window = new MainWindow(new DashboardTests.TestController()) { Height = 830 };
        window.Show();

        try
        {
            var rail = window.FindControl<ListBox>("Sidebar")!;
            Click(window, window.FindControl<ListBoxItem>("RoutesNavigation")!);
            Assert.Equal(3, rail.SelectedIndex);

            var editor = window.FindControl<ProfileView>("ProfileEditor")!;
            var routes = editor.FindControl<TextBox>("RoutesField")!;
            var vpn = editor.FindControl<TextBox>("VpnSourceField")!;
            var check = editor.FindControl<Button>("CheckRulesButton")!;
            var status = editor.FindControl<TextBlock>("ProfileStatus")!;

            Assert.False(vpn.RevealPassword);
            Assert.Equal('●', vpn.PasswordChar);
            routes.Focus();
            routes.SelectAll();
            window.KeyTextInput("rules: [");
            Click(window, check);
            await WaitForTextAsync(status, "YAML");

            routes.Focus();
            routes.SelectAll();
            window.KeyTextInput("mode: vpn");
            Click(window, check);
            await WaitForTextAsync(status, "Активных правил — 0");

            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            if (Environment.GetEnvironmentVariable("NETZAPRET_TEST_PROFILE_FRAME") is { Length: > 0 } path)
                frame.Save(path, PngBitmapEncoderOptions.Default);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task WaitForTextAsync(TextBlock status, string expected)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        while (status.Text?.Contains(expected, StringComparison.Ordinal) != true)
            await Task.Delay(10, deadline.Token);
    }

    private static void Click(Window window, Control control)
    {
        window.UpdateLayout();
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.True(center.HasValue);
        window.MouseDown(center.Value, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(center.Value, MouseButton.Left, RawInputModifiers.None);
    }
}

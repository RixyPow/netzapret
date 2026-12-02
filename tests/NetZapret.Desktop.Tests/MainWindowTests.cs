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
    public async Task ClosingHidesTheWindowAndExplicitExitStopsEngines()
    {
        var controller = new DashboardTests.TestController();
        var window = new MainWindow(controller);
        window.EnableTrayBehavior();
        window.SetTrayAvailable(true);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        var dashboard = Assert.IsType<DashboardViewModel>(window.DataContext);
        await dashboard.StartAsync();
        Assert.Equal(EnginePhase.Running, dashboard.State.Phase);

        window.Close();

        Assert.False(window.IsVisible);
        Assert.False(closed.Task.IsCompleted);
        Assert.Equal(EnginePhase.Running, (await controller.ReadAsync(CancellationToken.None)).Phase);
        window.RestoreFromTray();
        Assert.True(window.IsVisible);

        await window.StopAndExitAsync();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(EnginePhase.Stopped, (await controller.ReadAsync(CancellationToken.None)).Phase);
    }

    [AvaloniaFact]
    public async Task FirstRunAppliesTheWizardProfileAndRestoresItAfterRestart()
    {
        var folder = Directory.CreateTempSubdirectory("netzapret-wizard-test-");
        try
        {
            var profilePath = Path.Combine(folder.FullName, "profile.json");
            var controller = new DashboardTests.SetupController { Installed = true };
            var window = new MainWindow(controller, profilePath);
            window.Show();

            var sidebar = window.FindControl<ListBox>("Sidebar")!;
            var title = window.FindControl<TextBlock>("WizardStepTitle")!;
            await WaitForTextAsync(title, "1 из 3");
            Assert.Same(window.FindControl<ListBoxItem>("WizardNavigation"), sidebar.SelectedItem);
            var next = window.FindControl<Button>("WizardNext")!;
            next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitForTextAsync(title, "2 из 3");

            var editor = window.FindControl<ProfileView>("ProfileEditor")!;
            const string synthetic = "socks5://user:synthetic@proxy.example.test:1080";
            editor.Model.VpnInput = synthetic;
            editor.Model.SelectedDns = "Quad9";

            next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitForTextAsync(title, "3 из 3");
            window.FindControl<Button>("WizardApplyButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await WaitForTextAsync(window.FindControl<TextBlock>("StateTitleLabel")!, "Движки запущены");
            Assert.Equal(0, sidebar.SelectedIndex);
            Assert.True(controller.Started);
            Assert.NotNull(controller.UpdatedProfile);
            Assert.False(File.Exists(controller.UpdatedProfile));

            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var restored = new MainWindow(new DashboardTests.SetupController { Installed = true }, profilePath);
            restored.Show();
            try
            {
                var restoredEditor = restored.FindControl<ProfileView>("ProfileEditor")!;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                while (restoredEditor.Model.VpnSource != synthetic)
                    await Task.Delay(10, deadline.Token);

                Assert.Equal("Quad9", restoredEditor.Model.SelectedDns);
                Assert.Equal(0, restored.FindControl<ListBox>("Sidebar")!.SelectedIndex);
            }
            finally
            {
                restored.Close();
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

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
    public void MissingLinuxServiceDoesNotElevateThePortableApplication()
    {
        var window = new MainWindow(new DashboardTests.SetupController());
        window.Show();

        try
        {
            Assert.Null(window.FindControl<Button>("InstallServiceButton"));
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

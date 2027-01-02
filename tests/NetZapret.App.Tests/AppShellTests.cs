using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using NetZapret.App.Theme;
using NetZapret.App.ViewModels;
using NetZapret.App.Views;
using NetZapret.Core;
using NetZapret.Core.Rules;
using Xunit;

namespace NetZapret.App.Tests;

/// <summary>
/// Headless-проверки оболочки окна, дизайн-токенов тем и ViewModel всех разделов волны 1.
/// </summary>
[Collection(HeadlessAppCollection.Name)]
public sealed class AppShellTests
{
    private readonly HeadlessAppFixture _fixture;

    public AppShellTests(HeadlessAppFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task MainWindow_Creates_Measures_Arranges_And_Renders_InHeadless()
    {
        using var scope = new IsolatedAppPaths();

        await _fixture.RunOnUiThreadAsync(() =>
        {
            var service = new FakeEngineAppService(themesRoot: Path.Combine(scope.ProgramDirectory, "themes"));
            var viewModel = new MainWindowViewModel(service);
            var window = new MainWindow
            {
                DataContext = viewModel,
            };

            try
            {
                window.Show();
                window.Measure(new Size(1220, 780));
                window.Arrange(new Rect(0, 0, 1220, 780));
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs(null);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                Dispatcher.UIThread.RunJobs(null);

                Assert.True(window.Bounds.Width > 0);
                Assert.True(window.Bounds.Height > 0);
                Assert.IsType<HomeViewModel>(viewModel.CurrentPage);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs(null);
            }
        });
    }

    [Fact]
    public async Task MainWindow_Navigation_SwitchesAllSections_WithoutErrors()
    {
        using var scope = new IsolatedAppPaths();

        await _fixture.RunOnUiThreadAsync(() =>
        {
            var service = new FakeEngineAppService(themesRoot: Path.Combine(scope.ProgramDirectory, "themes"));
            var viewModel = new MainWindowViewModel(service);
            var window = new MainWindow
            {
                DataContext = viewModel,
            };

            try
            {
                window.Show();
                window.Measure(new Size(1220, 780));
                window.Arrange(new Rect(0, 0, 1220, 780));
                Dispatcher.UIThread.RunJobs(null);

                var visited = new HashSet<string>(StringComparer.Ordinal);

                foreach (var nav in viewModel.NavigationItems)
                {
                    nav.SelectCommand.Execute(null);
                    Dispatcher.UIThread.RunJobs(null);
                    window.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);

                    Assert.Equal(nav.Key, viewModel.SelectedNavItem.Key);
                    Assert.Equal(nav.Title, viewModel.CurrentPage.PageTitle);
                    Assert.True(nav.IsSelected);
                    visited.Add(nav.Key);
                }

                Assert.Equal(viewModel.NavigationItems.Count, visited.Count);
                Assert.Contains("home", visited);
                Assert.Contains("vpn", visited);
                Assert.Contains("desync", visited);
                Assert.Contains("routes", visited);
                Assert.Contains("diagnostics", visited);
                Assert.Contains("appearance", visited);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs(null);
            }
        });
    }

    [Fact]
    public async Task AppTheme_Apply_SetsAllRequiredTokens_ForDarkAndLight()
    {
        using var scope = new IsolatedAppPaths();
        var missingThemesDir = Path.Combine(scope.ProgramDirectory, "themes");

        await _fixture.RunOnUiThreadAsync(() =>
        {
            var app = Assert.IsType<App>(Application.Current);

            var dark = AppTheme.Apply(AppTheme.DarkId, app, themesRoot: missingThemesDir);
            Assert.Equal(AppTheme.DarkId, dark.Id);
            Assert.Equal(ThemeVariant.Dark, app.RequestedThemeVariant);

            foreach (var key in AppTheme.RequiredBrushKeys)
            {
                Assert.True(app.Resources.TryGetValue(key, out var value), $"Не найден токен «{key}» для тёмной темы.");
                Assert.IsAssignableFrom<ISolidColorBrush>(value);
            }

            var darkBackdrop = Assert.IsAssignableFrom<ISolidColorBrush>(app.Resources["Backdrop"]).Color;

            var light = AppTheme.Apply(AppTheme.LightId, app, themesRoot: missingThemesDir);
            Assert.Equal(AppTheme.LightId, light.Id);
            Assert.Equal(ThemeVariant.Light, app.RequestedThemeVariant);

            foreach (var key in AppTheme.RequiredBrushKeys)
            {
                Assert.True(app.Resources.TryGetValue(key, out var value), $"Не найден токен «{key}» для светлой темы.");
                Assert.IsAssignableFrom<ISolidColorBrush>(value);
            }

            var lightBackdrop = Assert.IsAssignableFrom<ISolidColorBrush>(app.Resources["Backdrop"]).Color;
            Assert.NotEqual(darkBackdrop, lightBackdrop);

            // Возвращаем тёмную тему, чтобы состояние приложения оставалось предсказуемым.
            AppTheme.Apply(AppTheme.DarkId, app, themesRoot: missingThemesDir);
        });
    }

    [Fact]
    public async Task HomeViewModel_SwitchesModes_And_ControlsEngines_WithMockService()
    {
        using var scope = new IsolatedAppPaths();
        var service = new FakeEngineAppService(themesRoot: Path.Combine(scope.ProgramDirectory, "themes"));
        var vm = new HomeViewModel(service);

        Assert.Equal(WorkMode.Route, vm.SelectedMode);
        Assert.False(vm.IsRunning);

        vm.SelectDesyncModeCommand.Execute(null);
        Assert.Equal(WorkMode.Desync, vm.SelectedMode);
        Assert.True(vm.IsDesyncMode);
        Assert.Equal(OperatingMode.DesyncOnly, service.Settings.Mode);

        vm.SelectTunnelModeCommand.Execute(null);
        Assert.Equal(WorkMode.Tunnel, vm.SelectedMode);
        Assert.True(vm.IsTunnelMode);
        Assert.Equal(OperatingMode.ProxyAll, service.Settings.Mode);

        vm.SelectHybridModeCommand.Execute(null);
        Assert.Equal(WorkMode.Route, vm.SelectedMode);
        Assert.True(vm.IsHybridMode);
        Assert.Equal(OperatingMode.Selective, service.Settings.Mode);

        await vm.StartCommand.ExecuteAsync(null);
        Assert.True(vm.IsRunning);
        Assert.Equal(1, service.StartCalls);

        await vm.RestartCommand.ExecuteAsync(null);
        Assert.True(vm.IsRunning);
        Assert.Equal(1, service.RestartCalls);

        await vm.StopCommand.ExecuteAsync(null);
        Assert.False(vm.IsRunning);
        Assert.Equal(1, service.StopCalls);
    }

    [Fact]
    public void VpnViewModel_TogglesOptions_And_NeverExposesSecrets()
    {
        using var scope = new IsolatedAppPaths();
        var service = new FakeEngineAppService(themesRoot: Path.Combine(scope.ProgramDirectory, "themes"));
        var vm = new VpnViewModel(service);

        Assert.Equal(2, vm.Subscriptions.Count);
        Assert.True(vm.Subscriptions[0].InPool);
        Assert.False(vm.Subscriptions[1].InPool);

        // В модели подписки и в сводке не должно быть ссылок и ключей.
        Assert.DoesNotContain("http://", vm.SubscriptionsSummary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", vm.SubscriptionsSummary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vless://", vm.KeysNote, StringComparison.OrdinalIgnoreCase);

        vm.Subscriptions[1].InPool = true;
        Assert.True(service.LoadSubscriptions(service.Settings).Items[1].InPool);

        var v2Option = vm.Subscriptions[0].UserAgentOptions.Single(o => o.Id == "v2rayn");
        vm.Subscriptions[0].SelectedUserAgent = v2Option;
        Assert.Equal("v2rayn", service.LoadSubscriptions(service.Settings).Items[0].UserAgentPreset);
        Assert.Contains("UA: v2rayN", vm.Subscriptions[0].StateText, StringComparison.Ordinal);

        vm.WarpEnabled = true;
        vm.KillSwitch = true;
        vm.DnsLeakGuard = false;

        Assert.True(service.Settings.WarpEnabled);
        Assert.True(service.Settings.KillSwitch);
        Assert.False(service.Settings.DnsLeakGuard);
    }

    [Fact]
    public void DesyncViewModel_SelectsPreset_And_SavesCaptureAndGameFilter()
    {
        using var scope = new IsolatedAppPaths();
        var service = new FakeEngineAppService(themesRoot: Path.Combine(scope.ProgramDirectory, "themes"));
        var vm = new DesyncViewModel(service);

        Assert.Equal(2, vm.Presets.Count);
        Assert.Equal("Universal V15 Lite", vm.ActivePresetName);

        vm.SelectPreset("Universal V15");
        Assert.Equal("Universal V15", vm.ActivePresetName);
        Assert.Equal("Universal V15", service.Settings.PresetName);

        vm.GameFilter = true;
        Assert.True(service.Settings.GameFilter);

        vm.OptimizeWinws = false;
        Assert.False(service.Settings.OptimizeWinws);

        var sitesOption = vm.CaptureOptions.Single(o => o.Width == CaptureWidth.Sites);
        vm.SelectedCaptureOption = sitesOption;
        Assert.Equal(CaptureWidth.Sites, service.Settings.Capture);
    }

    [Fact]
    public void RoutesViewModel_FiltersRoutes_And_SwitchesProfiles()
    {
        using var scope = new IsolatedAppPaths();
        var service = new FakeEngineAppService(themesRoot: Path.Combine(scope.ProgramDirectory, "themes"));
        var vm = new RoutesViewModel(service);

        Assert.Equal(2, vm.Profiles.Count);
        Assert.Equal("Основной", vm.ActiveProfileName);
        Assert.Equal(3, vm.FilteredRoutes.Count);

        vm.SearchQuery = "youtube";
        Assert.Single(vm.FilteredRoutes);
        Assert.Equal("*.youtube.com", vm.FilteredRoutes[0].Value);

        vm.ClearSearchCommand.Execute(null);
        Assert.Equal(3, vm.FilteredRoutes.Count);

        vm.SwitchProfile("work");
        Assert.Equal("Рабочий", vm.ActiveProfileName);
        Assert.Equal(2, vm.FilteredRoutes.Count);
        Assert.Contains(vm.FilteredRoutes, r => r.Value == "*.github.com");
    }

    [Fact]
    public async Task AppearanceViewModel_AppliesTheme_And_ClampsAnimationSpeed()
    {
        using var scope = new IsolatedAppPaths();
        var missingThemesDir = Path.Combine(scope.ProgramDirectory, "themes");

        await _fixture.RunOnUiThreadAsync(() =>
        {
            var service = new FakeEngineAppService(themesRoot: missingThemesDir);
            var vm = new AppearanceViewModel(service);

            Assert.True(vm.Themes.Count >= 2);

            vm.SelectTheme(AppTheme.LightId);
            Assert.Equal(AppTheme.LightId, AppTheme.CurrentThemeId);
            Assert.Equal(AppTheme.LightId, service.Settings.Theme);
            Assert.Equal(ThemeVariant.Light, Application.Current?.RequestedThemeVariant);

            vm.AnimationSpeed = 99.0;
            Assert.Equal(AppSettings.MaxAnimationSpeed, vm.AnimationSpeed);
            Assert.Equal(AppSettings.MaxAnimationSpeed, service.Settings.AnimationSpeed);

            vm.ResetAnimationSpeedCommand.Execute(null);
            Assert.Equal(AppSettings.DefaultAnimationSpeed, vm.AnimationSpeed);

            vm.SelectTheme(AppTheme.DarkId);
            Assert.Equal(AppTheme.DarkId, AppTheme.CurrentThemeId);
        });
    }

    [Fact]
    public void DiagnosticsViewModel_ReportsIsolatedAppPaths_And_ServiceStates()
    {
        using var scope = new IsolatedAppPaths();
        var service = new FakeEngineAppService(themesRoot: Path.Combine(scope.ProgramDirectory, "themes"))
        {
            IsRunning = true,
        };

        var vm = new DiagnosticsViewModel(service);

        Assert.Equal(Path.GetFullPath(scope.ConfigDirectory), vm.ConfigDirectory);
        Assert.Equal(Path.GetFullPath(scope.RuntimeDirectory), vm.RuntimeDirectory);
        Assert.Equal(Path.GetFullPath(scope.LogsDirectory), vm.LogsDirectory);
        Assert.True(vm.IsSupervisorRunning);
        Assert.Equal(2, vm.Services.Count);
        Assert.Contains(vm.Services, s => s.Name == "winws2" && s.IsHealthy);
        Assert.Contains(vm.Services, s => s.Name == "sing-box" && s.PidText == "PID 4200");
    }

    [Fact]
    public void Program_ClassifyHeadless_RoutesSwitchesCorrectly()
    {
        Assert.Equal(Program.HeadlessKind.Supervisor, Program.ClassifyHeadless(["--supervisor"]));
        Assert.Equal(Program.HeadlessKind.Stop, Program.ClassifyHeadless(["--stop"]));
        Assert.Equal(Program.HeadlessKind.Quit, Program.ClassifyHeadless(["--quit"]));
        Assert.Equal(Program.HeadlessKind.None, Program.ClassifyHeadless(["--tray"]));
        Assert.Equal(Program.HeadlessKind.None, Program.ClassifyHeadless(["--start"]));
        Assert.Equal(Program.HeadlessKind.None, Program.ClassifyHeadless(Array.Empty<string>()));
    }

    [Fact]
    public void App_ShouldAutoStartEngines_ForTrayAndStartSwitches()
    {
        Assert.True(App.ShouldAutoStartEngines(["--tray"]));
        Assert.True(App.ShouldAutoStartEngines(["--start"]));
        Assert.False(App.ShouldAutoStartEngines(Array.Empty<string>()));
    }

    [Fact]
    public void UnixSingleInstanceHost_BlocksSecondInstance_AndDeliversShowAndQuit()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nz-si-{Guid.NewGuid():N}"[..16]);
        Directory.CreateDirectory(dir);
        var lockPath = Path.Combine(dir, "app.lock");
        var sockPath = Path.Combine(dir, "app.sock");

        try
        {
            using var first = new UnixSingleInstanceHost(lockPath, sockPath);
            Assert.True(first.TryClaim());

            using var second = new UnixSingleInstanceHost(lockPath, sockPath);
            Assert.False(second.TryClaim());

            using var shown = new ManualResetEventSlim(false);
            using var quitReceived = new ManualResetEventSlim(false);

            first.OnShowRequested(() => shown.Set());
            first.OnQuitRequested(() =>
            {
                quitReceived.Set();
                first.Dispose();
            });

            Assert.True(UnixSingleInstanceHost.SendCommand(sockPath, "show", TimeSpan.FromSeconds(2)));
            Assert.True(shown.Wait(TimeSpan.FromSeconds(3)));

            Assert.True(UnixSingleInstanceHost.RequestQuit(lockPath, sockPath, TimeSpan.FromSeconds(3)));
            Assert.True(quitReceived.Wait(TimeSpan.FromSeconds(3)));

            // После освобождения замка новый экземпляр снова может его занять.
            using var third = new UnixSingleInstanceHost(lockPath, sockPath);
            Assert.True(third.TryClaim());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

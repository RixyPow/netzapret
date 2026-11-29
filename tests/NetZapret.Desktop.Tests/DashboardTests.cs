using NetZapret.Desktop;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class DashboardTests
{
    [Fact]
    public async Task StartAndStopUseConfirmedServiceStates()
    {
        var controller = new TestController();
        var view = new DashboardViewModel(controller);

        await view.RefreshAsync();
        Assert.True(view.StartCommand.CanExecute(null));
        Assert.False(view.StopCommand.CanExecute(null));

        await view.StartAsync();
        Assert.Equal("Работает", view.State.Tunnel);
        Assert.False(view.StartCommand.CanExecute(null));
        Assert.True(view.StopCommand.CanExecute(null));

        await view.StopAsync();
        Assert.Equal(EnginePhase.Stopped, view.State.Phase);
    }

    [Fact]
    public async Task FailedActionIsVisibleWithoutPretendingTheServiceStarted()
    {
        var view = new DashboardViewModel(new TestController { RefuseStart = true });

        await view.RefreshAsync();
        await view.StartAsync();

        Assert.NotEmpty(view.ActionError);
        Assert.Equal(EnginePhase.Stopped, view.State.Phase);
        Assert.True(view.StartCommand.CanExecute(null));
    }

    [Fact]
    public async Task PendingActionLocksActionsAndSkipsPeriodicRefresh()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new TestController { StartGate = gate };
        var view = new DashboardViewModel(controller);
        await view.RefreshAsync();

        var pending = view.StartAsync();

        Assert.False(view.StartCommand.CanExecute(null));
        Assert.False(view.StopCommand.CanExecute(null));
        await view.RefreshAsync();
        Assert.Equal(1, controller.StatusReads);

        gate.SetResult();
        await pending;
        Assert.Equal(EnginePhase.Running, view.State.Phase);
    }

    [Fact]
    public async Task InstallingLinuxServiceEnablesStartAfterConfirmation()
    {
        var controller = new SetupController();
        var dashboard = new DashboardViewModel(controller);
        await dashboard.RefreshAsync();
        Assert.True(dashboard.ShowServiceSetup);
        Assert.False(dashboard.StartCommand.CanExecute(null));

        await dashboard.InstallServiceAsync("/home/test/sing-box.json");

        Assert.Equal("/home/test/sing-box.json", controller.InstalledProfile);
        Assert.False(dashboard.ShowServiceSetup);
        Assert.True(dashboard.StartCommand.CanExecute(null));
    }

    [Fact]
    public async Task RejectedInstallationDoesNotEnableStart()
    {
        var dashboard = new DashboardViewModel(new SetupController { RejectInstall = true });
        await dashboard.RefreshAsync();

        await dashboard.InstallServiceAsync("/home/test/sing-box.json");

        Assert.Equal("Установка отменена.", dashboard.ActionError);
        Assert.True(dashboard.ShowServiceSetup);
        Assert.False(dashboard.StartCommand.CanExecute(null));
    }

    [Fact]
    public async Task CanApplyAProfileOnlyAfterInstallationAndWhileStopped()
    {
        var controller = new SetupController();
        var dashboard = new DashboardViewModel(controller);

        await dashboard.RefreshAsync();
        Assert.False(dashboard.ShowProfileUpdate);
        await dashboard.InstallServiceAsync("/home/test/initial.json");
        Assert.True(dashboard.CanUpdateProfile);

        await dashboard.UpdateProfileAsync("/home/test/changed.json");

        Assert.Equal("/home/test/changed.json", controller.UpdatedProfile);
        Assert.Equal(EnginePhase.Stopped, dashboard.State.Phase);
        Assert.True(dashboard.StartCommand.CanExecute(null));
    }

    internal sealed class SetupController : IEngineController, IServiceInstaller, IServiceProfileUpdater
    {
        public string PlatformName => "Linux";
        public bool CanInstall => true;
        public bool CanUpdateProfile => true;
        public bool RejectInstall { get; init; }
        public string? InstalledProfile { get; private set; }
        public string? UpdatedProfile { get; private set; }

        public Task<EngineStatus> ReadAsync(CancellationToken token) => Task.FromResult(
            InstalledProfile is null
                ? new EngineStatus(EnginePhase.SetupRequired, "Служба не установлена.", "—", "—")
                : new EngineStatus(EnginePhase.Stopped, "Движки остановлены.", "Выключен", "Выключен"));

        public Task InstallAsync(string profile, CancellationToken token)
        {
            if (RejectInstall)
                throw new InvalidOperationException("Установка отменена.");

            InstalledProfile = profile;
            return Task.CompletedTask;
        }

        public Task ApplyProfileAsync(string profile, CancellationToken token)
        {
            UpdatedProfile = profile;
            return Task.CompletedTask;
        }

        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
    }

    internal sealed class TestController : IEngineController
    {
        public string PlatformName => "Linux · systemd";

        public bool RefuseStart { get; init; }

        public TaskCompletionSource? StartGate { get; init; }

        public int StatusReads { get; private set; }

        private bool _running;

        public Task<EngineStatus> ReadAsync(CancellationToken token)
        {
            StatusReads++;
            return Task.FromResult(_running
                ? new EngineStatus(EnginePhase.Running, "Служба подтвердила готовность движков.", "Работает", "Работает")
                : new EngineStatus(EnginePhase.Stopped, "Движки остановлены.", "Выключен", "Выключен"));
        }

        public async Task StartAsync(CancellationToken token)
        {
            if (RefuseStart)
                throw new InvalidOperationException("Пользователь отклонил запрос.");

            if (StartGate is not null)
                await StartGate.Task.WaitAsync(token);

            _running = true;
        }

        public Task StopAsync(CancellationToken token)
        {
            _running = false;
            return Task.CompletedTask;
        }
    }
}

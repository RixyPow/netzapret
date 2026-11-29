using NetZapret.Desktop;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class WindowsStatusTests
{
    private static readonly DateTimeOffset ProcessStartedAt = DateTimeOffset.Parse("2026-11-29T01:00:00+00:00");

    [Fact]
    public void ReusedPidCannotReportRunningEngines()
    {
        var status = WindowsEngineController.ParseState(
            Snapshot("""{"Name":"sing-box","Health":1}"""),
            _ => new("NetZapret", ProcessStartedAt.AddMinutes(1)));

        Assert.Equal(EnginePhase.Stopped, status.Phase);
        Assert.DoesNotContain("Работает", status.Tunnel);
    }

    [Fact]
    public void AnotherProcessCannotReportRunningEngines()
    {
        var status = WindowsEngineController.ParseState(
            Snapshot("""{"Name":"sing-box","Health":1}"""),
            _ => new("notepad", ProcessStartedAt));

        Assert.Equal(EnginePhase.Stopped, status.Phase);
    }

    [Fact]
    public void DnsOnlySingBoxIsDistinguishedFromVpn()
    {
        var status = WindowsEngineController.ParseState(
            Snapshot("""{"Name":"DNS","Health":1},{"Name":"winws2","Health":1}"""),
            _ => new("NetZapret", ProcessStartedAt));

        Assert.Equal(EnginePhase.Running, status.Phase);
        Assert.Equal("Только DNS", status.Tunnel);
        Assert.Equal("Работает", status.Desync);
    }

    [Fact]
    public void UnhealthyEngineIsVisibleAlongsideRunningEngine()
    {
        var status = WindowsEngineController.ParseState(
            Snapshot("""{"Name":"sing-box","Health":2},{"Name":"winws2","Health":1}"""),
            _ => new("NetZapret", ProcessStartedAt));

        Assert.Equal(EnginePhase.Degraded, status.Phase);
        Assert.Equal("Проверка не пройдена", status.Tunnel);
        Assert.Equal("Работает", status.Desync);
    }

    [Fact]
    public async Task FailedEnginesUnderALiveSupervisorRemainStoppable()
    {
        var status = WindowsEngineController.ParseState(
            Snapshot("""{"Name":"sing-box","Health":4},{"Name":"winws2","Health":3}"""),
            _ => new("NetZapret", ProcessStartedAt));
        var dashboard = new DashboardViewModel(new SnapshotController(status));

        await dashboard.RefreshAsync();

        Assert.False(dashboard.StartCommand.CanExecute(null));
        Assert.True(dashboard.StopCommand.CanExecute(null));
    }

    private sealed class SnapshotController(EngineStatus status) : IEngineController
    {
        public string PlatformName => "Windows";
        public Task<EngineStatus> ReadAsync(CancellationToken token) => Task.FromResult(status);
        public Task StartAsync(CancellationToken token) => throw new InvalidOperationException();
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
    }

    private static string Snapshot(string services) => $$"""
        {
            "SupervisorProcessId": 302,
            "StartedAt": "2026-11-29T01:00:04+00:00",
            "UpdatedAt": "2026-11-29T01:00:18+00:00",
            "Services": [{{services}}]
        }
        """;
}

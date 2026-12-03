using NetZapret.Desktop;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class LinuxStatusTests
{
    [Fact]
    public void DnsConflictIsShownInsteadOfTheGenericSystemdFailure()
    {
        var status = LinuxEngineController.ParseStatus("LoadState=loaded\nActiveState=failed\nResult=exit-code\nExecMainStatus=78");

        Assert.Equal(EnginePhase.Failed, status.Phase);
        Assert.Contains("systemd-resolved", status.Detail);
    }

    [Fact]
    public void ShowsOnlyTheEnginesDeclaredByTheReadyService()
    {
        var status = LinuxEngineController.ParseStatus("""
            LoadState=loaded
            ActiveState=active
            StatusText=netzapret: tunnel=1 desync=0
            """);

        Assert.Equal(EnginePhase.Running, status.Phase);
        Assert.Equal("Работает", status.Tunnel);
        Assert.Equal("Выключен", status.Desync);
    }

    [Fact]
    public void StartingServiceDoesNotUseAnOldReadyMessage()
    {
        var status = LinuxEngineController.ParseStatus("""
            LoadState=loaded
            ActiveState=activating
            StatusText=netzapret: tunnel=1 desync=1
            """);

        Assert.Equal(EnginePhase.Starting, status.Phase);
        Assert.Equal("—", status.Tunnel);
        Assert.Equal("—", status.Desync);
    }

    [Fact]
    public void UninstalledServiceRequiresSetup()
    {
        var status = LinuxEngineController.ParseStatus("LoadState=not-found\nActiveState=inactive");

        Assert.Equal(EnginePhase.SetupRequired, status.Phase);
    }

    [Fact]
    public void SkippedStartReportsThatAProfileMustBeApplied()
    {
        var status = LinuxEngineController.ParseStatus("LoadState=loaded\nActiveState=inactive\nResult=success");
        var error = Assert.Throws<InvalidOperationException>(() => LinuxEngineController.RequireStarted(status));
        Assert.Contains("профиль", error.Message);
    }

    [Fact]
    public void InactiveServiceShowsBothEnginesStopped()
    {
        var status = LinuxEngineController.ParseStatus("LoadState=loaded\nActiveState=inactive");
        Assert.Equal(EnginePhase.Stopped, status.Phase);
        Assert.Equal("Выключен", status.Tunnel);
        Assert.Equal("Выключен", status.Desync);
    }
}

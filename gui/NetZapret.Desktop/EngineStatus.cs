namespace NetZapret.Desktop;

internal enum EnginePhase
{
    Unavailable,
    SetupRequired,
    Unknown,
    Stopped,
    Starting,
    Running,
    Degraded,
    Stopping,
    Failed,
}

internal sealed record EngineStatus(EnginePhase Phase, string Detail, string Tunnel, string Desync);

internal interface IEngineController
{
    string PlatformName { get; }

    Task<EngineStatus> ReadAsync(CancellationToken token);

    Task StartAsync(CancellationToken token);

    Task StopAsync(CancellationToken token);
}

internal interface IServiceInstaller
{
    bool CanInstall { get; }

    Task InstallAsync(string profile, CancellationToken token);
}

internal interface IServiceProfileUpdater
{
    bool CanUpdateProfile { get; }

    Task ApplyProfileAsync(string profile, CancellationToken token);
}

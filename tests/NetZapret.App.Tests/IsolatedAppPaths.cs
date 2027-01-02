using NetZapret.Core;

namespace NetZapret.App.Tests;

/// <summary>
/// Изолирует каталоги <see cref="AppPaths"/> во временной папке на время теста,
/// чтобы проверки никогда не читали и не изменяли рабочие конфиги пользователя.
/// </summary>
internal sealed class IsolatedAppPaths : IDisposable
{
    private readonly string _previousProgramDirectory;
    private readonly string? _previousConfigDirectory;
    private readonly string? _previousRuntimeDirectory;
    private readonly string? _previousLogsDirectory;
    private readonly string? _previousModsDirectory;
    private int _disposed;

    public IsolatedAppPaths()
    {
        RootDirectory = Path.Combine(
            Path.GetTempPath(),
            "netzapret-app-tests",
            Guid.NewGuid().ToString("N"));

        ProgramDirectory = Path.Combine(RootDirectory, "program");
        ConfigDirectory = Path.Combine(RootDirectory, "config");
        RuntimeDirectory = Path.Combine(RootDirectory, "runtime");
        LogsDirectory = Path.Combine(RootDirectory, "logs");
        ModsDirectory = Path.Combine(RootDirectory, "mods");

        Directory.CreateDirectory(ProgramDirectory);
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(RuntimeDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(ModsDirectory);

        _previousProgramDirectory = AppPaths.ProgramDirectory;
        _previousConfigDirectory = AppPaths.ConfigDirectory;
        _previousRuntimeDirectory = AppPaths.RuntimeDirectory;
        _previousLogsDirectory = AppPaths.LogsDirectory;
        _previousModsDirectory = AppPaths.ModsDirectory;

        AppPaths.ProgramDirectory = ProgramDirectory;
        AppPaths.ConfigDirectory = ConfigDirectory;
        AppPaths.RuntimeDirectory = RuntimeDirectory;
        AppPaths.LogsDirectory = LogsDirectory;
        AppPaths.ModsDirectory = ModsDirectory;
    }

    public string RootDirectory { get; }

    public string ProgramDirectory { get; }

    public string ConfigDirectory { get; }

    public string RuntimeDirectory { get; }

    public string LogsDirectory { get; }

    public string ModsDirectory { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        AppPaths.ProgramDirectory = _previousProgramDirectory;
        AppPaths.ConfigDirectory = _previousConfigDirectory;
        AppPaths.RuntimeDirectory = _previousRuntimeDirectory;
        AppPaths.LogsDirectory = _previousLogsDirectory;
        AppPaths.ModsDirectory = _previousModsDirectory;

        try
        {
            if (Directory.Exists(RootDirectory))
                Directory.Delete(RootDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

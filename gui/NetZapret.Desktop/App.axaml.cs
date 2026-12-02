using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using NetZapret.Core;

namespace NetZapret.Desktop;

public sealed partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow(SelectController(desktop.Args ?? []), MainWindow.LocalProfilePath());
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static IEngineController SelectController(string[] args)
    {
        if (OperatingSystem.IsLinux())
            return new LinuxEngineController();

        if (OperatingSystem.IsWindows())
        {
            var installation = args is ["--windows-install", var directory]
                ? Path.GetFullPath(directory)
                : InstallRoot.Find(AppContext.BaseDirectory, AppContext.BaseDirectory) ?? AppContext.BaseDirectory;
            return new WindowsEngineController(installation);
        }

        return new UnsupportedController();
    }

    private sealed class UnsupportedController : IEngineController
    {
        public string PlatformName => "NetZapret";

        public Task<EngineStatus> ReadAsync(CancellationToken token) =>
            Task.FromResult(new EngineStatus(EnginePhase.Unavailable, "Окно поддерживает Windows и Linux.", "—", "—"));

        public Task StartAsync(CancellationToken token) => throw new PlatformNotSupportedException();

        public Task StopAsync(CancellationToken token) => throw new PlatformNotSupportedException();
    }
}

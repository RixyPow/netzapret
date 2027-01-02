using System.Runtime.CompilerServices;
using Avalonia;
using NetZapret.Core;
using NetZapret.Core.Ipc;
using NetZapret.Platform.Linux;
using NetZapret.Supervisor;

namespace NetZapret.App;

/// <summary>
/// Точка входа кроссплатформенного приложения: безоконные роли супервизора
/// (<c>--supervisor</c>, <c>--stop</c>, <c>--quit</c>) выполняются без инициализации Avalonia.
/// </summary>
internal static class Program
{
    internal const string QuitSwitch = "--quit";
    internal const string TraySwitch = "--tray";
    internal const string StartSwitch = "--start";

    internal enum HeadlessKind
    {
        None,
        Supervisor,
        Stop,
        Quit,
    }

    [STAThread]
    public static int Main(string[] args)
    {
        var headless = ClassifyHeadless(args);
        if (headless != HeadlessKind.None)
            return RunHeadless(headless, args);

        ConfigurePaths();
        SupervisorJournal.Attach();

        if (!SingleInstance.Claim())
        {
            SingleInstance.RequestShow();
            return 0;
        }

        try
        {
            return RunAvalonia(args);
        }
        finally
        {
            SingleInstance.Release();
        }
    }

    private static void ConfigurePaths()
    {
        if (!OperatingSystem.IsLinux())
        {
            InstallRoot.MoveTo();
            return;
        }

        if (InstallRoot.Find(Directory.GetCurrentDirectory(), AppPaths.ProgramDirectory) is { } localRoot)
        {
            Directory.SetCurrentDirectory(localRoot);
            LinuxPaths.Apply(portableRoot: localRoot);
        }
        else
        {
            LinuxPaths.Apply();
        }

        LinuxPlatform.Register();
    }

    internal static HeadlessKind ClassifyHeadless(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, SupervisorHost.Switch, StringComparison.Ordinal))
                return HeadlessKind.Supervisor;
            if (string.Equals(arg, SupervisorHost.StopSwitch, StringComparison.Ordinal))
                return HeadlessKind.Stop;
            if (string.Equals(arg, QuitSwitch, StringComparison.Ordinal))
                return HeadlessKind.Quit;
        }

        return HeadlessKind.None;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunAvalonia(string[] args) =>
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    private static int RunHeadless(HeadlessKind kind, string[] args)
    {
        ConfigurePaths();
        SupervisorJournal.Attach();

        return kind switch
        {
            HeadlessKind.Supervisor => RunSupervisor(args),
            HeadlessKind.Stop => RunStop("--stop", quitGui: false),
            HeadlessKind.Quit => RunStop("--quit", quitGui: true),
            _ => 1,
        };
    }

    private static int RunSupervisor(string[] args)
    {
        using var cancelCts = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancelCts.Token,
            SupervisorStop.Listen());

        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cancelCts.Cancel();
        };

        Console.CancelKeyPress += cancelHandler;

        try
        {
            return SupervisorHost.RunAsync(args, linked.Token).GetAwaiter().GetResult();
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static int RunStop(string label, bool quitGui)
    {
        if (quitGui)
            SingleInstance.RequestQuit(TimeSpan.FromSeconds(5));

        string message;
        if (OperatingSystem.IsLinux() && !Environment.IsPrivilegedProcess)
        {
            // На Linux окно и --stop/--quit запускаются от обычного пользователя:
            // остановка привилегированных движков идёт по Unix-сокету демона netzapretd.
            try
            {
                var client = new DaemonIpcClient(DaemonProtocol.DefaultSocketPath);
                var result = client.StopAsync(label, unloadDriver: true, timeout: TimeSpan.FromSeconds(15))
                    .GetAwaiter()
                    .GetResult();
                message = result.Message;
            }
            catch (Exception ex)
            {
                message = $"демон netzapretd недоступен: {ex.GetBaseException().Message}";
            }
        }
        else
        {
            message = SupervisorHost.StopAsync(CancellationToken.None, unloadDriver: true)
                .GetAwaiter()
                .GetResult();
        }

        SupervisorJournal.Write("движки", $"остановка ({label}): {message}");
        return 0;
    }
}

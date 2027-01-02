using System.Runtime.CompilerServices;
using Avalonia;
using NetZapret.Core;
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
        return RunAvalonia(args);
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
            HeadlessKind.Stop => RunStop("--stop"),
            HeadlessKind.Quit => RunStop("--quit"),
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

    private static int RunStop(string label)
    {
        var message = SupervisorHost.StopAsync(CancellationToken.None, unloadDriver: true)
            .GetAwaiter()
            .GetResult();
        SupervisorJournal.Write("движки", $"остановка ({label}): {message}");
        return 0;
    }
}

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NetZapret.Linux;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("Служба NetZapret доступна на Linux.");
            return 1;
        }

        try
        {
            return await RunLinuxAsync(args);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    [SupportedOSPlatform("linux")]
    private static async Task<int> RunLinuxAsync(string[] args)
    {
        switch (args)
        {
            case ["run", var configuration, var state]:
                using (var stopping = new CancellationTokenSource())
                using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => Stop(context, stopping)))
                using (PosixSignalRegistration.Create(PosixSignal.SIGINT, context => Stop(context, stopping)))
                {
                    try
                    {
                        await LinuxService.RunAsync(ServicePlan.Read(configuration), state, stopping.Token);
                    }
                    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                }
                return 0;

            case ["cleanup", var state]:
                await LinuxService.CleanupAsync(state);
                return 0;

            default:
                Console.Error.WriteLine("Usage: netzapret-linux run CONFIG STATE_DIRECTORY | cleanup STATE_DIRECTORY");
                return 2;
        }
    }

    private static void Stop(PosixSignalContext context, CancellationTokenSource stopping)
    {
        context.Cancel = true;
        stopping.Cancel();
    }
}

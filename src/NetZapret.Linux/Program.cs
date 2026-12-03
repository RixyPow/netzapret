using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NetZapret.Core;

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
        catch (LinuxDnsConflictException error)
        {
            Console.Error.WriteLine(error.Message);
            return LinuxDnsConflictException.ExitStatus;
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

            case ["unlock", var state]:
                await LinuxService.UnlockAsync(state);
                return 0;

            case ["cleanup", var state]:
                await LinuxService.CleanupAsync(state);
                return 0;

            case ["validate-tunnel", var engine, var profile]:
                var tunnel = new TunnelPlan { Executable = engine, ConfigFile = profile };
                tunnel.ReadRouting();
                await Command.RunAsync(engine, ["check", "-c", profile], CancellationToken.None,
                    workingDirectory: Path.GetDirectoryName(profile));
                return 0;

            case ["capabilities"]:
                Console.WriteLine("managed-profile-safe-v1");
                return 0;

            case ["prepare-profile", var profile, var engineRoot, var configRoot, var output, .. var validation]
                when validation.Length <= 1:
                await ManagedProfilePreparation.PrepareAsync(profile, engineRoot, configRoot, output,
                    validation.FirstOrDefault() ?? engineRoot, CancellationToken.None);
                return 0;

            default:
                Console.Error.WriteLine("Usage: netzapret-linux run CONFIG STATE_DIRECTORY | cleanup STATE_DIRECTORY | unlock STATE_DIRECTORY | validate-tunnel SING_BOX PROFILE | prepare-profile PROFILE ENGINE_ROOT CONFIG_ROOT OUTPUT [VALIDATION_ENGINE_ROOT]");
                return 2;
        }
    }

    private static void Stop(PosixSignalContext context, CancellationTokenSource stopping)
    {
        context.Cancel = true;
        stopping.Cancel();
    }
}

using NetZapret.Linux;
using Xunit;

namespace NetZapret.Portable.Tests;

public sealed class LinuxProcessTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task WaitReceivesExitCodeAndPreservesArgumentsAndWorkingDirectory()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("nz-process-");
        try
        {
            await using var process = LinuxProcess.Start("/bin/sh",
                ["-c", """test "$1" = "two words" && test "$PWD" = "$2" && exit 23; exit 19""",
                 "test", "two words", directory.FullName], directory.FullName);

            Assert.Equal(23, await process.WaitAsync(default).WaitAsync(Timeout));
            Assert.True(process.HasExited);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentStopsLetTheEngineHandleSigterm()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("nz-process-");
        try
        {
            await using var process = LinuxProcess.Start("/bin/sh",
                ["-c", "trap 'exit 17' TERM; : > ready; while :; do sleep 0.05; done"], directory.FullName);
            await AwaitReadyAsync(directory);

            await Task.WhenAll(process.StopAsync(), process.StopAsync()).WaitAsync(Timeout);
            Assert.Equal(17, await process.WaitAsync(default).WaitAsync(Timeout));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CancellingAWaitLeavesTheEngineRunning()
    {
        if (!OperatingSystem.IsLinux())
            return;

        await using var process = LinuxProcess.Start("/bin/sleep", ["30"]);
        using var cancellation = new CancellationTokenSource();
        var activeWait = process.WaitAsync(cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeWait);
        Assert.False(process.HasExited);
    }

    [Fact]
    public async Task StopKillsAnEngineThatIgnoresSigterm()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var directory = Directory.CreateTempSubdirectory("nz-process-");
        try
        {
            await using var process = LinuxProcess.Start("/bin/sh",
                ["-c", "trap '' TERM; : > ready; exec /bin/sleep 30"], directory.FullName);
            await AwaitReadyAsync(directory);

            await process.StopAsync().WaitAsync(Timeout);

            Assert.True(process.HasExited);
            Assert.Equal(137, await process.WaitAsync(default).WaitAsync(Timeout));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task AwaitReadyAsync(DirectoryInfo directory)
    {
        var path = Path.Combine(directory.FullName, "ready");
        using var cancellation = new CancellationTokenSource(Timeout);
        while (!File.Exists(path))
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellation.Token);
    }
}

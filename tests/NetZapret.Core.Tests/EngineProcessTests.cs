using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Core;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class EngineProcessTests
{
    private sealed class FakeEngineProcess : IEngineProcess
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _hasExited;
        private int _exitCode;

        public FakeEngineProcess(int id, string stdout = "", string stderr = "")
        {
            Id = id;
            StandardOutput = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(stdout)), Encoding.UTF8);
            StandardError = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(stderr)), Encoding.UTF8);
        }

        public int Id { get; }
        public bool HasExited => Volatile.Read(ref _hasExited) != 0;
        public int ExitCode => Volatile.Read(ref _exitCode);
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }
        public bool Killed { get; private set; }
        public bool KilledTree { get; private set; }
        public bool Disposed { get; private set; }

        public void Complete(int exitCode)
        {
            Volatile.Write(ref _exitCode, exitCode);
            if (Interlocked.Exchange(ref _hasExited, 1) == 0)
                _exited.TrySetResult();
        }

        public void Kill(bool entireProcessTree)
        {
            Killed = true;
            KilledTree = entireProcessTree;
            Complete(-1);
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken) =>
            _exited.Task.WaitAsync(cancellationToken);

        public void Dispose()
        {
            Disposed = true;
            StandardOutput.Dispose();
            StandardError.Dispose();
        }
    }

    private sealed class FakeSupervisedService(string readyMarker = "READY") : SupervisedService
    {
        private int _readySeen;

        public override string Name => "fake-engine";
        public override IReadOnlyList<string> EngineProcessNames => ["fake-engine"];
        public override string? ValidatePrerequisites() => null;

        protected override ProcessStartInfo BuildStartInfo() => new("fake-engine")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        protected override void Observe(string line)
        {
            if (line.Contains(readyMarker, StringComparison.Ordinal))
            {
                Volatile.Write(ref _readySeen, 1);
                SignalReady();
            }
        }

        public override Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Volatile.Read(ref _readySeen) != 0 ? ServiceCheck.Healthy : ServiceCheck.Broken);
    }

    [Fact]
    public async Task SupervisedService_runs_full_lifecycle_via_EngineLauncher_without_os_process()
    {
        var fake = new FakeEngineProcess(id: 42424, stdout: "booting...\nREADY\n");
        object? capturedOwner = null;
        ProcessStartInfo? capturedStartInfo = null;

        using var _ = EngineLauncher.UseScope((owner, psi) =>
        {
            capturedOwner = owner;
            capturedStartInfo = psi;
            return fake;
        });

        using var service = new FakeSupervisedService();
        bool started = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.True(started);
        Assert.Same(service, capturedOwner);
        Assert.Equal("fake-engine", capturedStartInfo?.FileName);
        Assert.Equal(42424, service.ProcessId);
        Assert.True(service.IsProcessAlive);

        await service.StopAsync(CancellationToken.None);

        Assert.True(fake.Killed);
        Assert.True(fake.KilledTree);
        Assert.True(fake.Disposed);
        Assert.Null(service.ProcessId);
        Assert.False(service.IsProcessAlive);
    }

    [Fact]
    public async Task SupervisedService_captures_exit_code_from_IEngineProcess_on_early_exit()
    {
        var fake = new FakeEngineProcess(id: 51515, stderr: "FATAL: broken config\n");
        fake.Complete(exitCode: 7);

        using var _ = EngineLauncher.UseScope((_, _) => fake);
        using var service = new FakeSupervisedService();

        bool started = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.False(started);
        Assert.Equal(7, service.LastExitCode);
        Assert.False(service.IsProcessAlive);
    }

    [Fact]
    public async Task SingBoxRunner_uses_EngineLauncher_and_stops_cleanly()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var fake = new FakeEngineProcess(id: 61616);
        object? capturedOwner = null;

        using var _ = EngineLauncher.UseScope((owner, _) =>
        {
            capturedOwner = owner;
            return fake;
        });

        await using var runner = new SingBoxRunner("sing-box", "singbox.json");
        bool ready = await runner.StartAsync(port, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.True(ready);
        Assert.Same(runner, capturedOwner);
        Assert.True(runner.IsRunning);
        Assert.Equal(61616, runner.ProcessId);

        await runner.StopAsync(TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.True(fake.Killed);
        Assert.True(fake.KilledTree);
        Assert.False(runner.IsRunning);
        Assert.Equal(-1, runner.ExitCode);
    }

    [Fact]
    public async Task SingBoxRunner_returns_false_promptly_when_fake_process_exits_early()
    {
        var fake = new FakeEngineProcess(id: 71717);
        fake.Complete(exitCode: 2);

        using var _ = EngineLauncher.UseScope((_, _) => fake);

        await using var runner = new SingBoxRunner("sing-box", "singbox.json");
        var sw = Stopwatch.StartNew();
        bool ready = await runner.StartAsync(1, TimeSpan.FromSeconds(10), CancellationToken.None);
        sw.Stop();

        Assert.False(ready);
        Assert.Equal(2, runner.ExitCode);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected prompt exit, took {sw.Elapsed}");
    }
}

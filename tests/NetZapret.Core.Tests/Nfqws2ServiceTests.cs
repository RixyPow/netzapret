using System.Net;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Platform;
using NetZapret.Platform.Linux;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Проверка Linux-службы <see cref="Nfqws2Service"/>: валидация предпосылок,
/// атомарное применение и гарантированная очистка <c>nftables</c>, готовность и реакция на сбой <c>nft</c>.
/// </summary>
public sealed class Nfqws2ServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"nz-nfqws2-svc-{Guid.NewGuid():N}");

    public Nfqws2ServiceTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class FakeDesyncFirewall(bool supported = true, bool applySucceeds = true, string? error = null) : IPlatformDesyncFirewall
    {
        public List<string> AppliedScripts { get; } = [];
        public int ClearDesyncCalls { get; private set; }
        public int ClearAllCalls { get; private set; }

        public bool IsSupported => supported;

        public bool ApplyScript(string script, out string? applyError)
        {
            AppliedScripts.Add(script);
            applyError = applySucceeds ? null : (error ?? "permission denied");
            return applySucceeds;
        }

        public void ClearDesync() => ClearDesyncCalls++;

        public void ClearAll() => ClearAllCalls++;
    }

    private sealed class FakeEngineProcess(int pid = 7777) : IEngineProcess
    {
        private readonly TaskCompletionSource<bool> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Id { get; } = pid;
        public bool HasExited { get; private set; }
        public int ExitCode => 0;
        public StreamReader StandardOutput { get; } = new(new MemoryStream(Encoding.UTF8.GetBytes("we have 2 user defined desync profile(s)\n")));
        public StreamReader StandardError { get; } = new(new MemoryStream());

        public void Kill(bool entireProcessTree = false)
        {
            HasExited = true;
            _exited.TrySetResult(true);
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
            _exited.Task.WaitAsync(cancellationToken);

        public bool WaitForExit(int milliseconds) => HasExited;

        public void Dispose() => Kill();
    }

    private string CreateDummyBinary()
    {
        var path = Path.Combine(_tempDir, "nfqws2");
        File.WriteAllText(path, "#!/bin/sh\n");
        return path;
    }

    private static Nfqws2Launch SampleLaunch() =>
        Nfqws2CommandLine.Build(
            ["--wf-tcp-out=80,443", "--wf-udp-out=443", "--filter-tcp=443", "--lua-desync=multisplit"],
            new Nfqws2DesktopHost { QueueNumber = 1717, DesyncMark = 0x40000000 });

    [Fact]
    public void ValidatePrerequisites_ReportsMissingBinaryAndUnavailableFirewall()
    {
        var launch = SampleLaunch();
        var missingPath = Path.Combine(_tempDir, "missing-nfqws2");
        var okFw = new FakeDesyncFirewall(supported: true);

        using var missingBin = new Nfqws2Service(missingPath, launch, _tempDir, desyncFirewall: okFw);
        Assert.Contains("nfqws2 не найден", missingBin.ValidatePrerequisites());

        var existingPath = CreateDummyBinary();
        var badFw = new FakeDesyncFirewall(supported: false);
        using var noNft = new Nfqws2Service(existingPath, launch, _tempDir, desyncFirewall: badFw);
        Assert.Contains("nftables", noNft.ValidatePrerequisites());

        using var ready = new Nfqws2Service(existingPath, launch, _tempDir, desyncFirewall: okFw);
        Assert.Null(ready.ValidatePrerequisites());
    }

    [Fact]
    public async Task StartAndStop_AppliesNftablesScriptWithExclusions_AndClearsOnStop()
    {
        var exe = CreateDummyBinary();
        var fw = new FakeDesyncFirewall();
        var exclusions = new FirewallExclusions
        {
            Servers = [IPAddress.Parse("203.0.113.10")],
            FakeRange = "198.18.0.0/15",
            ExcludedProbePorts = [(ProbePorts.First, ProbePorts.Last)],
        };

        using var service = new Nfqws2Service(exe, SampleLaunch(), _tempDir, exclusions, desyncFirewall: fw)
        {
            StartEngineProcessFunc = _ => new FakeEngineProcess(),
        };

        Assert.True(service.KeepsProbesOut);
        Assert.True(await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Single(fw.AppliedScripts);
        Assert.Contains("table inet netzapret_desync", fw.AppliedScripts[0]);
        Assert.Contains("203.0.113.10", fw.AppliedScripts[0]);
        Assert.Contains("198.18.0.0/15", fw.AppliedScripts[0]);
        Assert.Contains("queue num 1717 bypass", fw.AppliedScripts[0]);
        Assert.Equal(ServiceCheck.Healthy, await service.CheckFunctionalAsync(CancellationToken.None));

        await service.StopAsync(CancellationToken.None);
        Assert.Equal(1, fw.ClearDesyncCalls);
    }

    [Fact]
    public async Task FirewallApplyFailure_MakesFunctionalCheckReportBrokenWithoutLeakingClear()
    {
        var exe = CreateDummyBinary();
        var fw = new FakeDesyncFirewall(supported: true, applySucceeds: false, error: "Operation not permitted");

        using var service = new Nfqws2Service(exe, SampleLaunch(), _tempDir, desyncFirewall: fw)
        {
            StartEngineProcessFunc = _ => new FakeEngineProcess(),
        };

        Assert.False(await service.StartAsync(TimeSpan.FromMilliseconds(400), CancellationToken.None));
        Assert.Contains("Operation not permitted", service.FirewallError);
        Assert.Equal(ServiceCheck.Broken, await service.CheckFunctionalAsync(CancellationToken.None));
        Assert.Contains("Operation not permitted", service.LastError);
        Assert.Equal(0, fw.ClearDesyncCalls);
    }

    [Fact]
    public void NftablesFirewall_ImplementsDesyncFirewallContract()
    {
        var executed = new List<string>();
        var executor = new CapturingNftExecutor(executed);
        var fw = new NftablesFirewall(executor);

        Assert.True(fw.ApplyScript("table inet netzapret_desync\n", out var error));
        Assert.Null(error);
        fw.ClearDesync();
        fw.ClearAll();

        Assert.Equal(3, executed.Count);
        Assert.Contains("delete table inet netzapret_desync", executed[1]);
        Assert.Contains("delete table inet netzapret_killswitch", executed[2]);
        Assert.Contains("delete table inet netzapret_dnsguard", executed[2]);
    }

    [Fact]
    public void BuildStartInfo_Passes40KbArgumentsDirectlyWithoutTruncatingResponseFile()
    {
        var exe = CreateDummyBinary();
        var longIpset = "--ipset-ip=" + string.Join(',', Enumerable.Range(0, 800).Select(i => $"198.51.{i / 256}.{i % 256}/32"));
        var rawArgs = new List<string> { "--wf-tcp-out=80,443", "--filter-tcp=443", longIpset, "--lua-desync=multisplit" };
        // Добираем свыше Windows-порога 30 КБ (как в реальном Universal V15 Lite после WinwsOptimizer).
        for (int i = 0; i < 40; i++)
        {
            rawArgs.Add("--new");
            rawArgs.Add("--filter-tcp=443");
            rawArgs.Add($"--hostlist-domains=example{i}.com," + new string('a', 600) + ".test");
            rawArgs.Add("--lua-desync=multisplit");
        }

        var launch = Nfqws2CommandLine.Build(rawArgs, new Nfqws2DesktopHost());
        Assert.True(WinwsOptimizer.EstimateCommandLineLength(launch.Arguments) > WinwsService.ResponseFileThreshold);

        using var service = new Nfqws2Service(exe, launch, _tempDir, desyncFirewall: new FakeDesyncFirewall());
        var psi = service.BuildStartInfoForTest();

        Assert.True(psi.ArgumentList.Count > 100);
        Assert.DoesNotContain(psi.ArgumentList, a => a.StartsWith('@') && a.EndsWith("nfqws2-launch.args", StringComparison.Ordinal));
        Assert.Contains(longIpset, psi.ArgumentList);
    }

    private sealed class CapturingNftExecutor(List<string> scripts) : INftExecutor
    {
        public bool IsAvailable => true;

        public NftExecutionResult Execute(string script)
        {
            scripts.Add(script);
            return new NftExecutionResult(true, 0, string.Empty, string.Empty);
        }
    }
}

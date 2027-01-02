using NetZapret.Core.Services;
using NetZapret.Etw;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class AuditBatch3Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nz-audit3-" + Guid.NewGuid().ToString("N"));

    public AuditBatch3Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (Exception) { }
    }

    [Fact]
    public async Task AbaTestRunner_reports_RolledBackToA_true_when_apply_variant_B_fails_and_rollback_succeeds()
    {
        var settingsPath = Path.Combine(_dir, "netzapret.json");
        var rulesPath = Path.Combine(_dir, "rules.user.yaml");
        var ownRoot = Path.Combine(_dir, "own");
        File.WriteAllText(settingsPath, "{\"Mode\":\"Selective\"}");
        File.WriteAllText(rulesPath, "entries: []\n");

        using var store = new ConfigSnapshotStore(settingsPath, rulesPath, ownRoot);
        var runner = new AbaTestRunner();
        int restartCount = 0;

        var result = await runner.RunAsync(
            hypothesis: "тест отказа применения B",
            targets: ["example.com"],
            repeats: 1,
            pinResolvedIps: false,
            waitAfterRestart: TimeSpan.Zero,
            snapshots: store,
            applyVariantBAsync: _ =>
            {
                File.WriteAllText(settingsPath, "{\"Mode\":\"Broken\"}");
                return Task.FromResult<(bool Ok, string? Error)>((false, "ошибка правки"));
            },
            restartEnginesAsync: (_, _) =>
            {
                restartCount++;
                return Task.FromResult((true, "ok"));
            },
            probeHostAsync: (host, _, _) => Task.FromResult(new AbaProbeSample(host, true, "OK", "ok", "1.1.1.1", 50.0)));

        Assert.False(result.Ok);
        Assert.True(result.RolledBackToA);
        Assert.Equal(1, restartCount);
        Assert.Equal("{\"Mode\":\"Selective\"}", File.ReadAllText(settingsPath));
    }

    [Fact]
    public async Task EngineRequests_SendAsync_withdraws_pending_request_when_cancelled()
    {
        var reqPath = Path.Combine(_dir, "engines.request.json");
        var replyPath = Path.Combine(_dir, "engines.reply.json");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EngineRequests.SendAsync(
                EngineVerb.Restart,
                "test",
                take: TimeSpan.FromSeconds(5),
                answer: TimeSpan.FromSeconds(5),
                taken: null,
                cancellationToken: cts.Token,
                requestPath: reqPath,
                replyPath: replyPath));

        Assert.False(File.Exists(reqPath));
    }

    [Fact]
    public void LogTail_reads_only_new_lines_and_handles_removed_files()
    {
        var log1 = Path.Combine(_dir, "a.log");
        var log2 = Path.Combine(_dir, "b.log");
        File.WriteAllText(log1, "line1\n");
        File.WriteAllText(log2, "line2\n");

        var tail = new LogTail();
        var first = tail.ReadNew([log1, log2]);
        Assert.Contains("line1", first);
        Assert.Contains("line2", first);

        // Без роста файлов повторное чтение возвращает пусто.
        Assert.Equal(string.Empty, tail.ReadNew([log1, log2]));

        // Убираем log2 и дописываем в log1.
        File.Delete(log2);
        File.AppendAllText(log1, "line3\n");

        var second = tail.ReadNew([log1]);
        Assert.Equal("line3\n", second);
    }

    [Fact]
    public void ProcessImageResolver_resolves_current_process_image_path()
    {
        // ProcessImageResolver вызывает Win32 OpenProcess и QueryFullProcessImageNameW (kernel32.dll).
        if (!OperatingSystem.IsWindows())
            return;

        var resolver = new ProcessImageResolver();
        var resolved = resolver.Resolve(Environment.ProcessId);

        Assert.False(string.IsNullOrWhiteSpace(resolved));
        Assert.True(File.Exists(resolved));
    }
}

using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class AbaAndSnapshotTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsPath;
    private readonly string _rulesPath;
    private readonly string _ownListsRoot;

    public AbaAndSnapshotTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nz-aba-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _settingsPath = Path.Combine(_tempDir, "netzapret.json");
        _rulesPath = Path.Combine(_tempDir, "rules.user.yaml");
        _ownListsRoot = Path.Combine(_tempDir, "own");
    }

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

    [Fact]
    public void SnapshotStore_RestoresSettingsRulesAndRemovesExtraOwnLists()
    {
        Directory.CreateDirectory(Path.Combine(_ownListsRoot, "programs"));
        File.WriteAllText(_settingsPath, "{\"PresetName\":\"A\"}");
        File.WriteAllText(_rulesPath, "rules: []\n");
        var keepList = Path.Combine(_ownListsRoot, "programs", "game.exe.domains.txt");
        File.WriteAllText(keepList, "example.com\n");

        using var store = new ConfigSnapshotStore(_settingsPath, _rulesPath, _ownListsRoot);
        var snap = store.Create("before");

        File.WriteAllText(_settingsPath, "{\"PresetName\":\"B\"}");
        File.WriteAllText(_rulesPath, "rules:\n  - match: domain\n");
        var extraList = Path.Combine(_ownListsRoot, "extra.txt");
        File.WriteAllText(extraList, "extra.org\n");
        File.WriteAllText(keepList, "changed.com\n");

        bool restored = store.TryRestore(snap.Id, out var meta, out var err);

        Assert.True(restored, err);
        Assert.Equal(snap.Id, meta?.Id);
        Assert.Equal("{\"PresetName\":\"A\"}", File.ReadAllText(_settingsPath));
        Assert.Equal("rules: []\n", File.ReadAllText(_rulesPath));
        Assert.Equal("example.com\n", File.ReadAllText(keepList));
        Assert.False(File.Exists(extraList));
    }

    [Fact]
    public void SnapshotStore_ConfirmCancelsAutoRollback()
    {
        File.WriteAllText(_settingsPath, "A");
        using var store = new ConfigSnapshotStore(_settingsPath, _rulesPath, _ownListsRoot);
        var snap = store.Create("base");
        File.WriteAllText(_settingsPath, "B");

        var pending = store.ArmAutoRollback(snap.Id, "test", TimeSpan.FromSeconds(10));
        Assert.Equal(snap.Id, pending.SnapshotId);
        Assert.NotNull(store.GetPending());

        Assert.True(store.Confirm(out var confirmed));
        Assert.Equal(snap.Id, confirmed?.SnapshotId);
        Assert.Null(store.GetPending());
        Assert.Equal("B", File.ReadAllText(_settingsPath));
    }

    [Fact]
    public async Task AbaTestRunner_PinsIpFromA1_DetectsBBetter_AndRollsBackToA()
    {
        File.WriteAllText(_settingsPath, "A");
        using var store = new ConfigSnapshotStore(_settingsPath, _rulesPath, _ownListsRoot);
        var runner = new AbaTestRunner();

        var seenPins = new List<string?>();
        int restartCount = 0;

        var result = await runner.RunAsync(
            hypothesis: "Включить Game Filter",
            targets: ["example.com"],
            repeats: 2,
            pinResolvedIps: true,
            waitAfterRestart: TimeSpan.Zero,
            snapshots: store,
            applyVariantBAsync: _ =>
            {
                File.WriteAllText(_settingsPath, "B");
                return Task.FromResult((true, (string?)null));
            },
            restartEnginesAsync: (_, _) =>
            {
                restartCount++;
                return Task.FromResult((true, "ok"));
            },
            probeHostAsync: (host, pinnedIp, _) =>
            {
                seenPins.Add(pinnedIp);
                bool isB = File.ReadAllText(_settingsPath) == "B";
                return Task.FromResult(new AbaProbeSample(
                    host,
                    Opens: isB,
                    Kind: isB ? "None" : "TlsDpi",
                    Verdict: isB ? "доступен" : "DPI по TLS",
                    AnsweredIp: "1.2.3.4",
                    ElapsedMs: isB ? 45 : null));
            });

        Assert.True(result.Ok);
        Assert.True(result.RolledBackToA);
        Assert.Equal("B_BETTER", result.Verdict);
        Assert.Equal("A", File.ReadAllText(_settingsPath));
        Assert.Equal(2, restartCount);
        Assert.Equal("1.2.3.4", result.PinnedIps["example.com"]);
        // Первая проба в A1 без пина, все последующие 5 (вторая в A1, две в B, две в A2) — с зафиксированным IP 1.2.3.4.
        Assert.Equal(6, seenPins.Count);
        Assert.Null(seenPins[0]);
        Assert.All(seenPins.Skip(1), ip => Assert.Equal("1.2.3.4", ip));
    }

    [Fact]
    public async Task AbaTestRunner_AlwaysRollsBackToA_WhenPhaseBThrows()
    {
        File.WriteAllText(_settingsPath, "A");
        using var store = new ConfigSnapshotStore(_settingsPath, _rulesPath, _ownListsRoot);
        var runner = new AbaTestRunner();

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(
            hypothesis: "сломанная фаза B",
            targets: ["example.com"],
            repeats: 1,
            pinResolvedIps: true,
            waitAfterRestart: TimeSpan.Zero,
            snapshots: store,
            applyVariantBAsync: _ =>
            {
                File.WriteAllText(_settingsPath, "B");
                return Task.FromResult((true, (string?)null));
            },
            restartEnginesAsync: (_, _) => Task.FromResult((true, "ok")),
            probeHostAsync: (host, _, _) =>
            {
                if (File.ReadAllText(_settingsPath) == "B")
                    throw new InvalidOperationException("сеть пропала на фазе B");

                return Task.FromResult(new AbaProbeSample(host, true, "None", "доступен", "1.2.3.4", 30));
            }));

        // Откат обязан вернуть A даже при исключении посреди фазы B.
        Assert.Equal("A", File.ReadAllText(_settingsPath));
    }

    [Fact]
    public async Task AbaTestRunner_DetectsUnstableBaseline_WhenA1DiffersFromA2()
    {
        File.WriteAllText(_settingsPath, "A");
        using var store = new ConfigSnapshotStore(_settingsPath, _rulesPath, _ownListsRoot);
        var runner = new AbaTestRunner();

        int call = 0;
        var result = await runner.RunAsync(
            hypothesis: "мигающая сеть",
            targets: ["example.com"],
            repeats: 1,
            pinResolvedIps: false,
            waitAfterRestart: TimeSpan.Zero,
            snapshots: store,
            applyVariantBAsync: _ => Task.FromResult((true, (string?)null)),
            restartEnginesAsync: (_, _) => Task.FromResult((true, "ok")),
            probeHostAsync: (host, _, _) =>
            {
                call++;
                // A1: закрыто, B: открыто, A2: тоже открыто — база нестабильна.
                bool opens = call >= 2;
                return Task.FromResult(new AbaProbeSample(host, opens, opens ? "None" : "TlsDpi", opens ? "ок" : "dpi", "5.6.7.8", 40));
            });

        Assert.True(result.Ok);
        Assert.Equal("UNSTABLE_BASELINE", result.Verdict);
    }
}

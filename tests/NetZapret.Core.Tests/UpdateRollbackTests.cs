using NetZapret.Core;
using NetZapret.Core.Updates;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Отбор прошлых выпусков и подготовка настроек для отката версии.
/// </summary>
public sealed class UpdateRollbackTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"netzapret-rollback-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static ReleaseInfo Release(string version, string? archiveUrl = null) => new()
    {
        Version = version,
        Tag = "v" + version,
        ArchiveUrl = archiveUrl ?? $"https://example/NetZapret-{version}.zip",
        ArchiveSize = 100_000_000,
    };

    [Theory]
    [InlineData("1.7.1", "1.7.2", true)]
    [InlineData("1.6.5", "1.7.2", true)]
    [InlineData("1.7.2", "1.7.2", false)]
    [InlineData("1.7.3", "1.7.2", false)]
    [InlineData("не версия", "1.7.2", false)]
    public void IsOlderComparesByNumber(string candidate, string current, bool expected) =>
        Assert.Equal(expected, UpdateCheck.IsOlder(candidate, current));

    [Fact]
    public void RollbackCandidatesKeepOnlyCompatiblePastReleasesWithArchives()
    {
        ReleaseInfo[] releases =
        [
            Release("1.7.3"),
            Release("1.7.2"),
            Release("1.7.1"),
            Release("1.7.1"),
            Release("1.7.0", archiveUrl: ""),
            Release("1.6.7"),
            Release("1.5.0"),
            Release("1.4.1"),
            Release("0.17.1"),
        ];

        var candidates = UpdateCheck.RollbackCandidates(releases, current: "1.7.2");

        Assert.Equal(["1.7.1", "1.6.7", "1.5.0"], candidates.Select(r => r.Version));
    }

    [Fact]
    public void RollbackCandidatesRespectLimitAndOrderNewestFirst()
    {
        var releases = Enumerable.Range(0, 20)
            .Select(i => Release($"1.6.{i}"))
            .ToList();

        var candidates = UpdateCheck.RollbackCandidates(releases, current: "1.7.0", minVersion: "1.5.0", limit: 15);

        Assert.Equal(15, candidates.Count);
        Assert.Equal("1.6.19", candidates[0].Version);
        Assert.Equal("1.6.5", candidates[^1].Version);
    }

    [Fact]
    public void PrepareSettingsDisablesAutoUpdateAndDismissesCurrentVersion()
    {
        var before = new AppSettings
        {
            AutoInstallUpdates = true,
            CheckForUpdates = true,
            DismissedUpdate = null,
            LastRunVersion = "1.7.2",
            PresetName = "Universal V13 Lite",
        };

        var after = UpdateRollback.PrepareSettings(before, fromVersion: "1.7.2", toVersion: "1.7.1");

        Assert.False(after.AutoInstallUpdates);
        Assert.True(after.CheckForUpdates);
        Assert.Equal("1.7.2", after.DismissedUpdate);
        Assert.Equal("1.7.1", after.LastRunVersion);
        Assert.Equal("Universal V13 Lite", after.PresetName);
    }

    [Fact]
    public void BackupSettingsFileCopiesNextToOriginalWithoutMovingIt()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "netzapret.json");
        File.WriteAllText(path, "{\"DnsLeakGuard\":true}");

        var backup = UpdateRollback.BackupSettingsFile(path);

        Assert.Equal(path + ".bak", backup);
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(backup));
        Assert.Equal("{\"DnsLeakGuard\":true}", File.ReadAllText(backup!));
    }

    [Fact]
    public void BackupSettingsFileReturnsNullWhenMissing()
    {
        Assert.Null(UpdateRollback.BackupSettingsFile(Path.Combine(_root, "missing.json")));
    }

    [Fact]
    public void GreetingDoesNotFireOnRollback()
    {
        var settings = new AppSettings { OnboardingDone = true, LastRunVersion = "1.7.3" };
        Assert.False(UpdateGreeting.Due(settings, "1.7.2"));
    }

    [Fact]
    public void PreservedIncludesAllPersonalConfigs()
    {
        var names = UpdateInstaller.Preserved.Select(Path.GetFileName).ToList();

        Assert.Contains("netzapret.json", names);
        Assert.Contains("subscriptions.json", names);
        Assert.Contains("warp.json", names);
        Assert.Contains("dns.user.json", names);
        Assert.Contains("preset-order.json", names);
        Assert.Contains("mods.json", names);
        Assert.Contains("rules.user.yaml", names);
    }
}

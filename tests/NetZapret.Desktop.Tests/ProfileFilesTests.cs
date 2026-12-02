using System.Text;
using NetZapret.Desktop;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class ProfileFilesTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("netzapret-profiles-");

    [Fact]
    public async Task ProfileRoundTripsAsVersionedUtf8()
    {
        var path = InDirectory("draft.netzapret.json");
        var document = new ProfileDocument("# Основной профиль\nmode: vpn\n", "socks5://user:test@proxy.example:1080");

        await ProfileFiles.SaveAsync(path, document, TestContext.Current.CancellationToken);

        Assert.Equal(document, await ProfileFiles.OpenAsync(path, TestContext.Current.CancellationToken));
        var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal((byte)'{', bytes[0]);
        Assert.Contains("\"version\"", Encoding.UTF8.GetString(bytes));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFileSystemEntries(_directory.FullName)));
    }

    [Fact]
    public async Task PrivateSessionRestoresVpnSourceOptionsAndSetupProgress()
    {
        var path = InDirectory("session.json");
        var source = "https://vpn.example.test/subscription/synthetic";
        var first = new ProfileEditorViewModel { VpnSource = source, SelectedMode = ProfileCompiler.HybridMode,
            SelectedDns = "Quad9", OutputInterface = "eth0", DesyncDomains = "example.test", DnsThroughTunnel = true };
        var snapshot = first.Snapshot() with { SetupComplete = true };

        await ProfileFiles.SaveAsync(path, snapshot, TestContext.Current.CancellationToken);
        var saved = await ProfileFiles.OpenAsync(path, TestContext.Current.CancellationToken);
        var restored = new ProfileEditorViewModel();
        restored.Restore(saved);

        Assert.True(saved.SetupComplete);
        Assert.Equal(snapshot with { SetupComplete = false }, restored.Snapshot());
        if (OperatingSystem.IsLinux())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Theory]
    [InlineData("""{"version":2,"rulesYaml":"mode: vpn","vpnSource":"LOCAL_SECRET"}""")]
    [InlineData("""{"version":1,"vpnSource":"LOCAL_SECRET"}""")]
    [InlineData("""{"version":1,"rulesYaml":null,"vpnSource":"LOCAL_SECRET"}""")]
    [InlineData("""{"version":1,"rulesYaml":"LOCAL_SECRET","vpnSource":4}""")]
    [InlineData("""{"version":1,"version":1,"rulesYaml":"mode: vpn","vpnSource":"LOCAL_SECRET"}""")]
    [InlineData("""{"version":1,"rulesYaml":"mode: vpn","vpnSource":"LOCAL_SECRET" """)]
    public async Task InvalidProfileDoesNotExposeItsCredentials(string json)
    {
        var path = InDirectory("bad.netzapret.json");
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ProfileFiles.OpenAsync(path, TestContext.Current.CancellationToken));

        Assert.DoesNotContain("LOCAL_SECRET", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TextImportHandlesWindowsBomAndPreservesTheContent()
    {
        var path = InDirectory("rules.yaml");
        const string yaml = "# Профиль\r\nmode: vpn\r\n";
        await File.WriteAllTextAsync(path, yaml, Encoding.Unicode, TestContext.Current.CancellationToken);

        Assert.Equal(yaml, await ProfileFiles.ReadTextAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TextImportRejectsOversizedInput()
    {
        var path = InDirectory("subscription.txt");
        using (var file = File.Create(path))
            file.SetLength(5_000_001);

        await Assert.ThrowsAsync<InvalidDataException>(() => ProfileFiles.ReadTextAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CancelledWriteLeavesTheExistingFile()
    {
        var path = InDirectory("config.json");
        await File.WriteAllTextAsync(path, "existing", TestContext.Current.CancellationToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProfileFiles.WriteTextAsync(path, "replacement", cancellation.Token));

        Assert.Equal("existing", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFileSystemEntries(_directory.FullName)));
    }

    [Fact]
    public async Task FailedReplacementLeavesNoTemporaryFile()
    {
        var path = InDirectory("directory.json");
        Directory.CreateDirectory(path);

        var error = await Record.ExceptionAsync(() => ProfileFiles.WriteTextAsync(path, "replacement", TestContext.Current.CancellationToken));

        Assert.IsAssignableFrom<IOException>(error);
        Assert.True(Directory.Exists(path));
        Assert.Equal(path, Assert.Single(Directory.EnumerateFileSystemEntries(_directory.FullName)));
    }

    [Fact]
    public async Task LinuxExportsReplacePreviousPermissionsWithPrivateMode()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var path = InDirectory("sing-box.json");
        await File.WriteAllTextAsync(path, "old", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

        await ProfileFiles.WriteTextAsync(path, "{\"new\":true}", TestContext.Current.CancellationToken);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal("{\"new\":true}", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private string InDirectory(string name) => Path.Combine(_directory.FullName, name);
}

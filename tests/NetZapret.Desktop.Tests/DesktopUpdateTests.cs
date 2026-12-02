using System.Net;
using System.Security.Cryptography;
using NetZapret.Desktop;
using Xunit;

namespace NetZapret.Desktop.Tests;

public sealed class DesktopUpdateTests
{
    private static readonly byte[] Payload = "verified synthetic package"u8.ToArray();
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Payload)).ToLowerInvariant();

    private static string Release(string digest = "", long size = 0) => $$"""
        {
          "tag_name":"v1.6.9","draft":false,"prerelease":false,
          "assets":[
            {"name":"unexpected.zip","size":1,"digest":"sha256:{{Digest}}"},
            {"name":"NetZapret-Setup-x64.exe","state":"uploaded","size":{{Payload.Length}},"digest":"sha256:{{Digest}}"},
            {"name":"netzapret_1.6.9_amd64.deb","state":"uploaded","size":{{(size == 0 ? Payload.Length : size)}},"digest":"sha256:{{(digest.Length == 0 ? Digest : digest)}}"}
          ]
        }
        """;

    [Fact]
    public void SelectsOnlyNewerPackagesForTheRequestedPlatform()
    {
        Assert.Equal("netzapret_1.6.9_amd64.deb", DesktopUpdates.Select(Release(), DesktopPlatform.Linux, "1.6.8")!.Name);
        var setup = DesktopUpdates.Select(Release(), DesktopPlatform.Windows, "1.6.8")!;
        Assert.Equal("NetZapret-Setup-x64.exe", setup.Name);
        Assert.Equal("https://github.com/HikariRisser/netzapret/releases/download/v1.6.9/NetZapret-Setup-x64.exe", setup.Url.AbsoluteUri);
        Assert.Null(DesktopUpdates.Select(Release(), DesktopPlatform.Linux, "1.6.9"));
        Assert.Null(DesktopUpdates.Select(Release(), DesktopPlatform.Linux, "1.6.10"));
        Assert.Null(DesktopUpdates.Select(Release("invalid"), DesktopPlatform.Linux, "1.6.8"));
        Assert.Null(DesktopUpdates.Select(Release().Replace("\"prerelease\":false", "\"prerelease\":true"), DesktopPlatform.Linux, "1.6.8"));
    }

    [Fact]
    public async Task VerifiedDownloadReplacesTheTarget()
    {
        using var scratch = new Scratch();
        using var http = new HttpClient(new Reply(Payload));
        var release = DesktopUpdates.Select(Release(), DesktopPlatform.Linux, "1.6.8")!;

        await DesktopUpdates.DownloadAsync(http, release, scratch.Target, null, TestContext.Current.CancellationToken);

        Assert.Equal(Payload, await File.ReadAllBytesAsync(scratch.Target, TestContext.Current.CancellationToken));
        Assert.Single(Directory.GetFiles(scratch.Folder.FullName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptOrOversizedDownloadPreservesTheExistingFile(bool oversized)
    {
        using var scratch = new Scratch();
        using var http = new HttpClient(new Reply(oversized ? new byte[Payload.Length + 1] : new byte[Payload.Length]));
        var release = DesktopUpdates.Select(Release(), DesktopPlatform.Linux, "1.6.8")!;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            DesktopUpdates.DownloadAsync(http, release, scratch.Target, null, TestContext.Current.CancellationToken));

        Assert.Equal("existing", await File.ReadAllTextAsync(scratch.Target, TestContext.Current.CancellationToken));
        Assert.Single(Directory.GetFiles(scratch.Folder.FullName));
    }

    private sealed class Reply(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }

    private sealed class Scratch : IDisposable
    {
        public DirectoryInfo Folder { get; } = Directory.CreateTempSubdirectory("netzapret-update-test-");
        public string Target => Path.Combine(Folder.FullName, "update.deb");

        public Scratch() => File.WriteAllText(Target, "existing");
        public void Dispose() => Folder.Delete(recursive: true);
    }
}

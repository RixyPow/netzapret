using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using NetZapret.Core.Updates;

namespace NetZapret.Desktop;

internal enum DesktopPlatform { Linux, Windows }

internal sealed record DesktopUpdate(string Version, string Name, Uri Url, long Size, string Sha256);

internal static class DesktopUpdates
{
    private const long MaxSize = 1024L * 1024 * 1024;

    private static readonly HttpClient Http = new()
    {
        DefaultRequestHeaders = { UserAgent = { new("NetZapret", UpdateCheck.Current) } }
    };

    internal static async Task<DesktopUpdate?> CheckAsync(DesktopPlatform platform, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await Http.GetAsync($"https://api.github.com/repos/{UpdateCheck.Repository}/releases/latest",
            deadline.Token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return Select(await response.Content.ReadAsStringAsync(deadline.Token), platform, UpdateCheck.Current);
    }

    internal static DesktopUpdate? Select(string metadata, DesktopPlatform platform, string current)
    {
        using var document = JsonDocument.Parse(metadata);
        var release = document.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()
            || release.GetProperty("tag_name").GetString() is not { Length: > 1 } tag
            || !Version.TryParse(tag.AsSpan(1), out var version) || version.Build < 0 || version.Revision >= 0
            || tag != $"v{version.ToString(3)}" || !UpdateCheck.IsNewer(version.ToString(3), current))
            return null;

        var name = platform == DesktopPlatform.Windows
            ? "NetZapret-Setup-x64.exe"
            : $"netzapret_{version.ToString(3)}_amd64.deb";

        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name)
                continue;

            if (asset.GetProperty("state").GetString() != "uploaded"
                || !asset.GetProperty("size").TryGetInt64(out long size) || size is <= 0 or > MaxSize
                || !asset.TryGetProperty("digest", out var digestValue)
                || digestValue.GetString() is not { Length: 71 } digest
                || !digest.StartsWith("sha256:", StringComparison.Ordinal)
                || !digest[7..].All(Uri.IsHexDigit))
                return null;

            var uri = new Uri($"https://github.com/{UpdateCheck.Repository}/releases/download/{tag}/{name}");
            return new DesktopUpdate(version.ToString(3), name, uri, size, digest[7..]);
        }

        return null;
    }

    internal static Task DownloadAsync(DesktopUpdate package, string destination, IProgress<int> progress,
        CancellationToken token) => DownloadAsync(Http, package, destination, progress, token);

    internal static async Task DownloadAsync(HttpClient client, DesktopUpdate package, string destination,
        IProgress<int>? progress, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        token = deadline.Token;
        var target = Path.GetFullPath(destination);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".netzapret-{Guid.NewGuid():N}.part");

        using var response = await client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != package.Size)
            throw InvalidPackage();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = await response.Content.ReadAsStreamAsync(token);
        var created = false;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 64 * 1024, FileOptions.Asynchronous))
            {
                created = true;
                var buffer = new byte[64 * 1024];
                long total = 0;
                int reported = -1;
                while (true)
                {
                    int read = await input.ReadAsync(buffer, token);
                    if (read == 0)
                        break;

                    total += read;
                    if (total > package.Size)
                        throw InvalidPackage();

                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    int percent = (int)(100 * total / package.Size);
                    if (percent != reported)
                    {
                        progress?.Report(percent);
                        reported = percent;
                    }
                }

                if (total != package.Size || !Convert.ToHexString(hash.GetHashAndReset())
                        .Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw InvalidPackage();

                await output.FlushAsync(token);
            }

            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }

        static InvalidDataException InvalidPackage() => new("Размер или SHA-256 пакета не совпадает с данными релиза.");
    }
}

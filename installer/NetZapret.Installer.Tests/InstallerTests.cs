using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NetZapret.Installer.Logic;
using Xunit;

namespace NetZapret.Installer.Tests
{
    public sealed class InstallerTests : IDisposable
    {
        private readonly string _tempDir;

        public InstallerTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "nz-installer-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
            }
        }

        [Fact]
        public void ReleaseResolver_parses_api_json_with_digest()
        {
            const string hash = "367cc461b1b2cb880b5d84e78a222b29604e1a18aa746f18598afe82bb1fcf8c";
            var json = $@"{{
                ""tag_name"": ""v1.9.1"",
                ""html_url"": ""https://github.com/RixyPow/netzapret/releases/tag/v1.9.1"",
                ""body"": ""## Что нового"",
                ""assets"": [
                    {{
                        ""name"": ""checksums.txt"",
                        ""size"": 128,
                        ""browser_download_url"": ""https://example.invalid/checksums.txt""
                    }},
                    {{
                        ""name"": ""NetZapret-1.9.1.zip"",
                        ""size"": 124741028,
                        ""digest"": ""sha256:{hash}"",
                        ""browser_download_url"": ""https://github.com/RixyPow/netzapret/releases/download/v1.9.1/NetZapret-1.9.1.zip""
                    }}
                ]
            }}";

            var release = ReleaseResolver.ParseApiJson(json);

            Assert.NotNull(release);
            Assert.Equal("v1.9.1", release!.Tag);
            Assert.Equal("1.9.1", release.Version);
            Assert.Equal("NetZapret-1.9.1.zip", release.ArchiveName);
            Assert.Equal(124741028, release.ArchiveSize);
            Assert.Equal(hash, release.Sha256);
        }

        [Fact]
        public void ReleaseResolver_falls_back_to_sha256_in_body()
        {
            const string hash = "cc0624de0f5040cfea27a53a30b816dc6b8a4adb6a8afbaeecd0e9070c1eb041";
            var json = $@"{{
                ""tag_name"": ""v1.9.0"",
                ""body"": ""## Чем это собрано\nNetZapret-1.9.0.zip   {hash}\nNetZapret.exe   0000"",
                ""assets"": [
                    {{
                        ""name"": ""NetZapret-1.9.0.zip"",
                        ""size"": 124697918,
                        ""browser_download_url"": ""https://example.invalid/NetZapret-1.9.0.zip""
                    }}
                ]
            }}";

            var release = ReleaseResolver.ParseApiJson(json);

            Assert.NotNull(release);
            Assert.Equal(hash, release!.Sha256);
        }

        [Theory]
        [InlineData(@"C:\Users\demo\OneDrive\Desktop\NetZapret", "OneDrive")]
        [InlineData(@"D:\Dropbox\Apps\NetZapret", "Dropbox")]
        [InlineData(@"C:\Users\demo\YandexDisk\NetZapret", "YandexDisk")]
        [InlineData(@"C:\Users\demo\AppData\Local\NetZapret", null)]
        [InlineData(@"C:\NetZapret", null)]
        public void CloudFolderGuard_detects_cloud_paths(string path, string? expected)
        {
            var actual = CloudFolderGuard.DetectCloudFolder(path);
            Assert.Equal(expected, actual);
        }

        [Fact]
        public void ArchiveExtractor_preserves_personal_files_on_reinstall()
        {
            var zipPath = Path.Combine(_tempDir, "release.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "NetZapret.exe", "new-exe");
                WriteEntry(zip, "config/rules.yaml", "new-base-rules");
                WriteEntry(zip, "config/netzapret.json", "default-settings");
                WriteEntry(zip, "config/subscriptions.json", "empty-subs");
                WriteEntry(zip, "config/rules.user.yaml", "empty-user-rules");
                WriteEntry(zip, "mods/adblock/data/state.json", "default-mod-data");
            }

            var target = Path.Combine(_tempDir, "install");
            Directory.CreateDirectory(Path.Combine(target, "config"));
            Directory.CreateDirectory(Path.Combine(target, "mods", "adblock", "data"));
            File.WriteAllText(Path.Combine(target, "NetZapret.exe"), "old-exe");
            File.WriteAllText(Path.Combine(target, "config", "rules.yaml"), "old-base-rules");
            File.WriteAllText(Path.Combine(target, "config", "netzapret.json"), "my-settings");
            File.WriteAllText(Path.Combine(target, "config", "subscriptions.json"), "my-secret-subs");
            File.WriteAllText(Path.Combine(target, "config", "rules.user.yaml"), "my-rules");
            File.WriteAllText(Path.Combine(target, "mods", "adblock", "data", "state.json"), "my-mod-state");

            var result = ArchiveExtractor.Extract(zipPath, target, null, CancellationToken.None);

            Assert.Equal(Path.Combine(target, "NetZapret.exe"), result.ExecutablePath);
            Assert.Equal(2, result.ExtractedFiles);
            Assert.Equal(4, result.PreservedFiles);
            Assert.Equal("new-exe", File.ReadAllText(Path.Combine(target, "NetZapret.exe")));
            Assert.Equal("new-base-rules", File.ReadAllText(Path.Combine(target, "config", "rules.yaml")));
            Assert.Equal("my-settings", File.ReadAllText(Path.Combine(target, "config", "netzapret.json")));
            Assert.Equal("my-secret-subs", File.ReadAllText(Path.Combine(target, "config", "subscriptions.json")));
            Assert.Equal("my-rules", File.ReadAllText(Path.Combine(target, "config", "rules.user.yaml")));
            Assert.Equal("my-mod-state", File.ReadAllText(Path.Combine(target, "mods", "adblock", "data", "state.json")));
        }

        [Fact]
        public void ArchiveExtractor_strips_single_root_folder()
        {
            var zipPath = Path.Combine(_tempDir, "nested.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "NetZapret-1.9.1/NetZapret.exe", "exe-bytes");
                WriteEntry(zip, "NetZapret-1.9.1/presets/Universal V14.txt", "preset");
            }

            var target = Path.Combine(_tempDir, "nested-install");
            var result = ArchiveExtractor.Extract(zipPath, target, null, CancellationToken.None);

            Assert.True(File.Exists(Path.Combine(target, "NetZapret.exe")));
            Assert.True(File.Exists(Path.Combine(target, "presets", "Universal V14.txt")));
            Assert.Equal(2, result.ExtractedFiles);
        }

        [Fact]
        public void ArchiveExtractor_blocks_zip_slip()
        {
            var zipPath = Path.Combine(_tempDir, "slip.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "NetZapret.exe", "exe");
                WriteEntry(zip, "../escaped.txt", "boom");
            }

            var target = Path.Combine(_tempDir, "slip-install");
            Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract(zipPath, target, null, CancellationToken.None));
            Assert.False(File.Exists(Path.Combine(_tempDir, "escaped.txt")));
        }

        [Fact]
        public void ArchiveExtractor_preserves_personal_file_even_with_dotdot_entry()
        {
            var zipPath = Path.Combine(_tempDir, "dotdot-preserve.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "NetZapret.exe", "new-exe");
                WriteEntry(zip, "config/../config/netzapret.json", "overwritten");
            }

            var target = Path.Combine(_tempDir, "dotdot-install");
            Directory.CreateDirectory(Path.Combine(target, "config"));
            File.WriteAllText(Path.Combine(target, "config", "netzapret.json"), "my-real-settings");

            var result = ArchiveExtractor.Extract(zipPath, target, null, CancellationToken.None);

            Assert.Equal(1, result.PreservedFiles);
            Assert.Equal("my-real-settings", File.ReadAllText(Path.Combine(target, "config", "netzapret.json")));
        }

        [Fact]
        public void ArchiveExtractor_rejects_trailing_space_folder_and_ntfs_ads_entries()
        {
            var spaceZip = Path.Combine(_tempDir, "trailing-space.zip");
            using (var zip = ZipFile.Open(spaceZip, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "NetZapret.exe", "exe");
                WriteEntry(zip, "config /netzapret.json", "bad");
            }

            var target = Path.Combine(_tempDir, "space-install");
            Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract(spaceZip, target, null, CancellationToken.None));

            var adsZip = Path.Combine(_tempDir, "ads.zip");
            using (var zip = ZipFile.Open(adsZip, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "NetZapret.exe", "exe");
                WriteEntry(zip, "config/file.txt:stream", "bad");
            }

            Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract(adsZip, target, null, CancellationToken.None));
        }

        [Fact]
        public void ReleaseResolver_rejects_non_https_download_and_sanitizes_html_url()
        {
            var nonHttps = @"{
                ""tag_name"": ""v1.9.1"",
                ""html_url"": ""https://evil.example/phish"",
                ""assets"": [
                    { ""name"": ""NetZapret-1.9.1.zip"", ""size"": 100, ""browser_download_url"": ""http://evil.example/NetZapret-1.9.1.zip"" }
                ]
            }";
            Assert.Null(ReleaseResolver.ParseApiJson(nonHttps));

            var hostileHtml = @"{
                ""tag_name"": ""v1.9.1"",
                ""html_url"": ""file:///C:/Windows/System32/calc.exe"",
                ""assets"": [
                    { ""name"": ""NetZapret-1.9.1.zip"", ""size"": 100, ""browser_download_url"": ""https://github.com/RixyPow/netzapret/releases/download/v1.9.1/NetZapret-1.9.1.zip"" }
                ]
            }";
            var parsed = ReleaseResolver.ParseApiJson(hostileHtml);
            Assert.NotNull(parsed);
            Assert.Equal("https://github.com/RixyPow/netzapret/releases/tag/v1.9.1", parsed!.HtmlUrl);
            Assert.Contains("https://codeberg.org/RixyPow/netzapret/releases/download/v1.9.1/NetZapret-1.9.1.zip", parsed.FallbackArchiveUrls);
        }

        [Fact]
        public async Task ReleaseResolver_falls_back_to_codeberg_when_github_fails()
        {
            const string hash = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
            var codebergJson = $@"{{
                ""tag_name"": ""v1.12.0"",
                ""html_url"": ""https://codeberg.org/RixyPow/netzapret/releases/tag/v1.12.0"",
                ""body"": ""## Чем это собрано\nNetZapret-1.12.0.zip   {hash}"",
                ""draft"": false,
                ""prerelease"": false,
                ""assets"": [
                    {{
                        ""name"": ""NetZapret-1.12.0.zip"",
                        ""size"": 124000000,
                        ""browser_download_url"": ""https://codeberg.org/RixyPow/netzapret/releases/download/v1.12.0/NetZapret-1.12.0.zip""
                    }}
                ]
            }}";

            using var handler = new StubHttpHandler(req =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                if (url.IndexOf("github.com", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new HttpRequestException("github blocked");

                if (url.StartsWith("https://codeberg.org/api/v1/repos/RixyPow/netzapret/releases/latest", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(codebergJson, Encoding.UTF8, "application/json"),
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var client = new HttpClient(handler);
            var release = await ReleaseResolver.ResolveCoreAsync(client, client, CancellationToken.None);

            Assert.Equal("v1.12.0", release.Tag);
            Assert.Equal("1.12.0", release.Version);
            Assert.Equal("Codeberg", release.Source);
            Assert.Equal(hash, release.Sha256);
            Assert.Equal("https://codeberg.org/RixyPow/netzapret/releases/tag/v1.12.0", release.HtmlUrl);
            Assert.Contains("https://github.com/RixyPow/netzapret/releases/download/v1.12.0/NetZapret-1.12.0.zip", release.FallbackArchiveUrls);
        }

        [Fact]
        public async Task ReleaseResolver_does_not_touch_codeberg_when_github_succeeds()
        {
            bool touchedCodeberg = false;
            var ghJson = @"{
                ""tag_name"": ""v1.12.0"",
                ""html_url"": ""https://github.com/RixyPow/netzapret/releases/tag/v1.12.0"",
                ""assets"": [
                    { ""name"": ""NetZapret-1.12.0.zip"", ""size"": 1000, ""browser_download_url"": ""https://github.com/RixyPow/netzapret/releases/download/v1.12.0/NetZapret-1.12.0.zip"" }
                ]
            }";

            using var handler = new StubHttpHandler(req =>
            {
                if (req.RequestUri!.Host.IndexOf("codeberg", StringComparison.OrdinalIgnoreCase) >= 0)
                    touchedCodeberg = true;

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ghJson, Encoding.UTF8, "application/json"),
                };
            });

            using var client = new HttpClient(handler);
            var release = await ReleaseResolver.ResolveCoreAsync(client, client, CancellationToken.None);

            Assert.False(touchedCodeberg);
            Assert.Equal("GitHub", release.Source);
            Assert.Contains("https://codeberg.org/RixyPow/netzapret/releases/download/v1.12.0/NetZapret-1.12.0.zip", release.FallbackArchiveUrls);
        }

        private sealed class StubHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;

            public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
            {
                _respond = (req, _) => Task.FromResult(respond(req));
            }

            public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
            {
                _respond = respond;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return _respond(request, cancellationToken);
            }
        }

        [Fact]
        public async Task ReleaseResolver_redirect_respects_cancellation_when_fetching_tag_html()
        {
            using var cts = new CancellationTokenSource();
            var htmlFetchStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var handler = new StubHttpHandler(async (req, ct) =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                if (url.IndexOf("/api.github.com/", StringComparison.OrdinalIgnoreCase) >= 0)
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);

                if (url.EndsWith("/releases/latest", StringComparison.OrdinalIgnoreCase))
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri("https://github.com/RixyPow/netzapret/releases/tag/v1.99.0");
                    return redirect;
                }

                if (url.IndexOf("/releases/tag/v1.99.0", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    htmlFetchStarted.TrySetResult(true);
                    await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var client = new HttpClient(handler);
            var resolveTask = ReleaseResolver.ResolveCoreAsync(client, client, cts.Token);

            await htmlFetchStarted.Task;
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolveTask);
        }

        [Fact]
        public void ArchiveExtractor_cancellation_and_mid_file_limit_remove_partial_output()
        {
            var zipPath = Path.Combine(_tempDir, "large.zip");
            var payload = new byte[256 * 1024];
            new Random(123).NextBytes(payload);
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "NetZapret.exe", "exe");
                for (int i = 0; i < 15; i++)
                    WriteEntry(zip, $"files/f{i:D2}.txt", "ok");
                var big = zip.CreateEntry("zzz/big.bin", CompressionLevel.NoCompression);
                using var s = big.Open();
                s.Write(payload, 0, payload.Length);
            }

            // 1. Отмена по прогрессу на 15-м файле останавливает распаковку до zzz/big.bin.
            var cancelTarget = Path.Combine(_tempDir, "cancel-install");
            using var cts = new CancellationTokenSource();
            var progress = new SyncProgress<ExtractProgress>(p =>
            {
                if (p.Done >= 15)
                    cts.Cancel();
            });

            Assert.Throws<OperationCanceledException>(() =>
                ArchiveExtractor.Extract(zipPath, cancelTarget, progress, cts.Token));
            Assert.False(File.Exists(Path.Combine(cancelTarget, "zzz", "big.bin")));

            // 2. Превышение лимита посреди копирования zzz/big.bin удаляет недописанный файл.
            var limitTarget = Path.Combine(_tempDir, "limit-install");
            long prevLimit = ArchiveExtractor.MaxTotalExtractedBytes;
            try
            {
                ArchiveExtractor.MaxTotalExtractedBytes = 100 * 1024;
                Assert.Throws<InvalidDataException>(() =>
                    ArchiveExtractor.Extract(zipPath, limitTarget, null, CancellationToken.None));
                Assert.False(File.Exists(Path.Combine(limitTarget, "zzz", "big.bin")));
            }
            finally
            {
                ArchiveExtractor.MaxTotalExtractedBytes = prevLimit;
            }
        }

        private sealed class SyncProgress<T> : IProgress<T>
        {
            private readonly Action<T> _onReport;
            public SyncProgress(Action<T> onReport) => _onReport = onReport;
            public void Report(T value) => _onReport(value);
        }

        [Fact]
        public void ArchiveExtractor_rejects_archive_without_netzapret_exe()
        {
            var zipPath = Path.Combine(_tempDir, "other.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "readme.txt", "hello");
            }

            var target = Path.Combine(_tempDir, "other-install");
            Assert.Throws<InvalidDataException>(() => ArchiveExtractor.Extract(zipPath, target, null, CancellationToken.None));
        }

        [Fact]
        public async Task ChunkedDownloader_downloads_in_parallel_and_verifies_sha256()
        {
            var payload = new byte[2_500_000];
            new Random(42).NextBytes(payload);
            var expectedHash = Sha256Hex(payload);

            int rangeRequests = 0;
            int port = GetFreePort();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            using var serverCts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync(); }
                    catch { break; }

                    _ = Task.Run(() =>
                    {
                        try
                        {
                            var range = ctx.Request.Headers["Range"];
                            if (!string.IsNullOrEmpty(range) && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Increment(ref rangeRequests);
                                var parts = range.Substring(6).Split('-');
                                long start = long.Parse(parts[0]);
                                long end = string.IsNullOrEmpty(parts[1]) ? payload.Length - 1 : long.Parse(parts[1]);
                                int count = (int)(end - start + 1);
                                ctx.Response.StatusCode = 206;
                                ctx.Response.AddHeader("Content-Range", $"bytes {start}-{end}/{payload.Length}");
                                ctx.Response.ContentLength64 = count;
                                ctx.Response.OutputStream.Write(payload, (int)start, count);
                            }
                            else
                            {
                                ctx.Response.StatusCode = 200;
                                ctx.Response.ContentLength64 = payload.Length;
                                ctx.Response.OutputStream.Write(payload, 0, payload.Length);
                            }
                        }
                        finally
                        {
                            try { ctx.Response.Close(); } catch { }
                        }
                    });
                }
            });

            var prevMin = ChunkedDownloader.ParallelMinSize;
            var prevChunk = ChunkedDownloader.ChunkSize;
            try
            {
                ChunkedDownloader.ParallelMinSize = 100_000;
                ChunkedDownloader.ChunkSize = 512 * 1024;

                var dest = Path.Combine(_tempDir, "downloaded.zip");
                var actualHash = await ChunkedDownloader.DownloadAndVerifyAsync(
                    $"http://127.0.0.1:{port}/NetZapret.zip",
                    dest,
                    payload.Length,
                    expectedHash,
                    progress: null,
                    CancellationToken.None);

                Assert.Equal(expectedHash, actualHash);
                Assert.True(rangeRequests >= 5, $"Ожидалась многопоточная закачка по Range, получено запросов: {rangeRequests}");
                Assert.Equal(payload, File.ReadAllBytes(dest));
            }
            finally
            {
                ChunkedDownloader.ParallelMinSize = prevMin;
                ChunkedDownloader.ChunkSize = prevChunk;
                serverCts.Cancel();
                listener.Stop();
                await serverTask;
            }
        }

        [Fact]
        public async Task ChunkedDownloader_single_stream_for_codeberg_uses_one_get_without_range_probe()
        {
            Assert.True(ChunkedDownloader.ShouldUseSingleStream("https://codeberg.org/RixyPow/netzapret/releases/download/v1.13.0/NetZapret-1.13.0.zip"));
            Assert.False(ChunkedDownloader.ShouldUseSingleStream("https://github.com/RixyPow/netzapret/releases/download/v1.13.0/NetZapret-1.13.0.zip"));
            Assert.False(ChunkedDownloader.ShouldUseSingleStream("https://evilcodeberg.org/file.zip"));

            var payload = new byte[300_000];
            new Random(7).NextBytes(payload);
            var expectedHash = Sha256Hex(payload);

            int totalRequests = 0;
            int rangeRequests = 0;
            int port = GetFreePort();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            using var serverCts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync(); }
                    catch { break; }

                    Interlocked.Increment(ref totalRequests);
                    if (!string.IsNullOrEmpty(ctx.Request.Headers["Range"]))
                        Interlocked.Increment(ref rangeRequests);

                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = payload.Length;
                    ctx.Response.OutputStream.Write(payload, 0, payload.Length);
                    ctx.Response.Close();
                }
            });

            var prevMin = ChunkedDownloader.ParallelMinSize;
            var prevForce = ChunkedDownloader.ForceSingleStreamForTest;
            try
            {
                ChunkedDownloader.ParallelMinSize = 100_000;
                ChunkedDownloader.ForceSingleStreamForTest = true;

                var dest = Path.Combine(_tempDir, "codeberg-single.zip");
                var actualHash = await ChunkedDownloader.DownloadAndVerifyAsync(
                    $"http://127.0.0.1:{port}/NetZapret.zip",
                    dest,
                    payload.Length,
                    expectedHash,
                    progress: null,
                    CancellationToken.None);

                Assert.Equal(expectedHash, actualHash);
                Assert.Equal(1, totalRequests);
                Assert.Equal(0, rangeRequests);
                Assert.Equal(payload, File.ReadAllBytes(dest));
            }
            finally
            {
                ChunkedDownloader.ParallelMinSize = prevMin;
                ChunkedDownloader.ForceSingleStreamForTest = prevForce;
                serverCts.Cancel();
                listener.Stop();
                await serverTask;
            }
        }

        [Fact]
        public async Task ChunkedDownloader_rejects_mismatched_sha256_and_cleans_part_file()
        {
            var payload = Encoding.UTF8.GetBytes("tampered payload");
            int port = GetFreePort();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            var serveTask = Task.Run(async () =>
            {
                for (int i = 0; i < 2; i++)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync(); }
                    catch { break; }
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = payload.Length;
                    ctx.Response.OutputStream.Write(payload, 0, payload.Length);
                    ctx.Response.Close();
                }
            });

            try
            {
                var dest = Path.Combine(_tempDir, "bad.zip");
                var wrongHash = new string('a', 64);

                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    ChunkedDownloader.DownloadAndVerifyAsync(
                        $"http://127.0.0.1:{port}/bad.zip",
                        dest,
                        payload.Length,
                        wrongHash,
                        progress: null,
                        CancellationToken.None));

                Assert.False(File.Exists(dest));
                Assert.False(File.Exists(dest + ".part"));
            }
            finally
            {
                listener.Stop();
                await serveTask;
            }
        }

        [Fact]
        public void ShortcutCreator_creates_non_empty_lnk_file()
        {
            var fakeExe = Path.Combine(_tempDir, "NetZapret.exe");
            File.WriteAllText(fakeExe, "stub");
            var lnk = Path.Combine(_tempDir, "NetZapret.lnk");

            ShortcutCreator.Create(lnk, fakeExe);

            Assert.True(File.Exists(lnk));
            Assert.True(new FileInfo(lnk).Length > 100);
        }

        [Fact]
        public void ArchiveExtractor_rejects_win32_device_with_space_blocks_junction_and_overwrites_readonly()
        {
            // 1. Зарезервированное имя устройства Win32 с пробелом перед точкой («CON .txt»).
            var devZip = Path.Combine(_tempDir, "device-space.zip");
            using (var zip = ZipFile.Open(devZip, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "NetZapret.exe", "exe");
                WriteEntry(zip, "config/CON .txt", "bad");
            }
            Assert.Throws<InvalidDataException>(() =>
                ArchiveExtractor.Extract(devZip, Path.Combine(_tempDir, "dev-dst"), null, CancellationToken.None));

            // 2. Существующий read-only файл (не из списка сохранённых) успешно перезаписывается.
            var roZip = Path.Combine(_tempDir, "ro-update.zip");
            using (var zip = ZipFile.Open(roZip, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "NetZapret.exe", "new-exe");
                WriteEntry(zip, "presets/p.txt", "new-preset");
            }
            var roTarget = Path.Combine(_tempDir, "ro-dst");
            Directory.CreateDirectory(Path.Combine(roTarget, "presets"));
            var roFile = Path.Combine(roTarget, "presets", "p.txt");
            File.WriteAllText(roFile, "old-preset");
            File.SetAttributes(roFile, FileAttributes.ReadOnly);

            var roRes = ArchiveExtractor.Extract(roZip, roTarget, null, CancellationToken.None);
            Assert.Equal(2, roRes.ExtractedFiles);
            Assert.Equal("new-preset", File.ReadAllText(roFile));

            // 3. NTFS junction внутри целевой папки блокирует перезапись файлов за пределами папки установки.
            var juncTarget = Path.Combine(_tempDir, "junc-dst");
            var outside = Path.Combine(_tempDir, "outside-victim");
            Directory.CreateDirectory(juncTarget);
            Directory.CreateDirectory(outside);
            var victimFile = Path.Combine(outside, "p.txt");
            File.WriteAllText(victimFile, "victim-original");

            using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "cmd.exe", $"/c mklink /J \"{Path.Combine(juncTarget, "presets")}\" \"{outside}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            })!)
            {
                mk.WaitForExit();
                Assert.Equal(0, mk.ExitCode);
            }

            Assert.Throws<InvalidDataException>(() =>
                ArchiveExtractor.Extract(roZip, juncTarget, null, CancellationToken.None));
            Assert.Equal("victim-original", File.ReadAllText(victimFile));
        }

        [Fact]
        public async Task ReleaseResolver_blocks_https_downgrade_and_cross_host_redirect_without_sending()
        {
            var sentUrls = new System.Collections.Generic.List<string>();
            using var handler = new StubHttpHandler(req =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                sentUrls.Add(url);

                if (url.IndexOf("api.github.com", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var downgrade = new HttpResponseMessage(HttpStatusCode.Found);
                    downgrade.Headers.Location = new Uri("http://evil.example/api");
                    return downgrade;
                }

                if (url.EndsWith("/releases/latest", StringComparison.OrdinalIgnoreCase))
                {
                    var crossHost = new HttpResponseMessage(HttpStatusCode.Found);
                    crossHost.Headers.Location = new Uri("https://evil.example/RixyPow/netzapret/releases/tag/v9.9.9");
                    return crossHost;
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var client = new HttpClient(handler);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ReleaseResolver.ResolveCoreAsync(client, client, CancellationToken.None));

            Assert.DoesNotContain(sentUrls, u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(sentUrls, u => u.IndexOf("evil.example", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        [Fact]
        public async Task ChunkedDownloader_single_stream_resumes_on_drop_and_enforces_expected_size_and_https()
        {
            // 1. Внешний HTTP (не loopback) отклоняется сразу.
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ChunkedDownloader.DownloadAndVerifyAsync(
                    "http://example.invalid/NetZapret.zip",
                    Path.Combine(_tempDir, "bad-http.zip"),
                    expectedSize: 10,
                    expectedSha256: null,
                    progress: null,
                    CancellationToken.None));

            // 2. Однопоточный режим при обрыве посреди потока докачивает с точного смещения по Range.
            var payload = new byte[200_000];
            new Random(99).NextBytes(payload);
            var expectedHash = Sha256Hex(payload);
            int split = payload.Length / 2;
            int attempt = 0;
            long? resumedFrom = null;

            int port = GetFreePort();
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();

            using var serverCts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(); }
                    catch { break; }

                    using (client)
                    using (var stream = client.GetStream())
                    {
                        var buf = new byte[4096];
                        int n = await stream.ReadAsync(buf, 0, buf.Length);
                        var reqText = Encoding.ASCII.GetString(buf, 0, n);
                        int cur = Interlocked.Increment(ref attempt);

                        if (cur == 1)
                        {
                            var hdr = $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                            var hdrBytes = Encoding.ASCII.GetBytes(hdr);
                            await stream.WriteAsync(hdrBytes, 0, hdrBytes.Length);
                            await stream.WriteAsync(payload, 0, split);
                            await stream.FlushAsync();
                        }
                        else if (cur == 2)
                        {
                            // Неожиданный 204 на Range-запросе должен отклоняться и вести к повтору,
                            // не портя смещение уже скачанного файла.
                            var hdrBytes = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(hdrBytes, 0, hdrBytes.Length);
                            await stream.FlushAsync();
                        }
                        else
                        {
                            long start = 0;
                            foreach (var line in reqText.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                if (line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                                {
                                    var spec = line.Substring("Range: bytes=".Length).Trim();
                                    start = long.Parse(spec.Split('-')[0]);
                                }
                            }

                            resumedFrom = start;
                            int rem = payload.Length - (int)start;
                            var hdr = $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {start}-{payload.Length - 1}/{payload.Length}\r\nContent-Length: {rem}\r\nConnection: close\r\n\r\n";
                            var hdrBytes = Encoding.ASCII.GetBytes(hdr);
                            await stream.WriteAsync(hdrBytes, 0, hdrBytes.Length);
                            await stream.WriteAsync(payload, (int)start, rem);
                            await stream.FlushAsync();
                        }
                    }
                }
            });

            bool prevForce = ChunkedDownloader.ForceSingleStreamForTest;
            try
            {
                ChunkedDownloader.ForceSingleStreamForTest = true;
                var dest = Path.Combine(_tempDir, "single-resumed.zip");
                var actualHash = await ChunkedDownloader.DownloadAndVerifyAsync(
                    $"http://127.0.0.1:{port}/NetZapret.zip",
                    dest,
                    payload.Length,
                    expectedHash,
                    progress: null,
                    CancellationToken.None);

                Assert.Equal(expectedHash, actualHash);
                Assert.Equal(3, attempt);
                Assert.Equal(split, resumedFrom);
                Assert.Equal(payload, File.ReadAllBytes(dest));
            }
            finally
            {
                ChunkedDownloader.ForceSingleStreamForTest = prevForce;
                serverCts.Cancel();
                listener.Stop();
                try { await serverTask; } catch { }
            }
        }

        [Fact]
        public void MainWindow_creates_and_renders_cleanly()
        {
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    if (System.Windows.Application.Current == null)
                    {
                        System.Windows.Application.ResourceAssembly = typeof(App).Assembly;
                        var app = new App { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                        app.InitializeComponent();
                    }

                    var win = new MainWindow
                    {
                        Left = -20000,
                        Top = -20000,
                        ShowActivated = false,
                    };
                    win.Show();
                    win.UpdateLayout();

                    var shotDir = Environment.GetEnvironmentVariable("NZ_INSTALLER_SHOT_DIR");
                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        Directory.CreateDirectory(shotDir!);
                        win.ReleaseSubtitle.Text = "Актуальный выпуск: v1.9.1 · 119,0 МБ · проверка SHA-256";
                        win.UpdateLayout();
                        SaveShot(win, Path.Combine(shotDir!, "installer_idle.png"));

                        win.PathBox.Text = @"C:\Users\demo\OneDrive\Desktop\NetZapret";
                        win.StatusCard.Visibility = System.Windows.Visibility.Visible;
                        win.StatusTitle.Text = "Скачивание NetZapret v1.9.1…";
                        win.StatusRight.Text = "64 %";
                        win.Progress.Value = 64;
                        win.StatusDetail.Text = "76,1 МБ из 119,0 МБ · 18,4 МБ/с";
                        win.ActionButton.Content = "Отмена";
                        win.UpdateLayout();
                        SaveShot(win, Path.Combine(shotDir!, "installer_busy.png"));
                    }

                    win.Close();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            Assert.Null(error);
        }

        private static void SaveShot(System.Windows.Window win, string path)
        {
            var root = (System.Windows.Media.Visual)System.Windows.Media.VisualTreeHelper.GetChild(win, 0);
            var fe = (System.Windows.FrameworkElement)root;
            int w = Math.Max(1, (int)Math.Ceiling(fe.ActualWidth * 1.25));
            int h = Math.Max(1, (int)Math.Ceiling(fe.ActualHeight * 1.25));
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 120, 120, System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(root);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            enc.Save(fs);
        }

        private static void WriteEntry(ZipArchive zip, string path, string text)
        {
            var entry = zip.CreateEntry(path);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(text);
        }

        private static string Sha256Hex(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static int GetFreePort()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            return port;
        }
    }
}

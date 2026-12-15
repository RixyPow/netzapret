using System;
using System.IO;
using System.IO.Compression;
using System.Net;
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

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using NetZapret.Core.Mods;
using NetZapret.Core.Themes;
using NetZapret.Core.Updates;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Регрессионные тесты Волны 2 (безопасность, обновления, темы, моды).
/// </summary>
[Collection("UpdateDownloader")]
public sealed class AuditWave2SecModsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nz-audit-w2-secmods-{Guid.NewGuid():N}");

    public AuditWave2SecModsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        UpdateApplier.Attempts = 10;
        UpdateApplier.Pause = TimeSpan.FromSeconds(1);
        ModInstaller.ReadStallTimeout = TimeSpan.FromSeconds(30);

        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    // -------------------------------------------------------------------------
    // 1. Обновления: UpdateApplier, UpdateInstaller, UpdateDownloader, UpdateCheck
    // -------------------------------------------------------------------------

    [Fact]
    public async Task UpdateApplier_RollBack_retains_failed_files_for_retry_and_clears_restored_ones()
    {
        // На POSIX File.Move и File.Delete свободно работают с файлами, открытыми с FileShare.Read;
        // частичный отказ отката из-за файловой блокировки воспроизводится только в Windows.
        if (!OperatingSystem.IsWindows())
            return;

        var source = Path.Combine(_root, "applier-src");
        var target = Path.Combine(_root, "applier-dst");
        var backup = Path.Combine(_root, "applier-bak");

        WriteFile(source, "a.txt", "new-a");
        WriteFile(source, "b.txt", "new-b");
        WriteFile(source, "added.txt", "new-added");
        WriteFile(target, "a.txt", "old-a");
        WriteFile(target, "b.txt", "old-b");

        UpdateApplier.Attempts = 1;
        UpdateApplier.Pause = TimeSpan.FromMilliseconds(10);

        var applier = new UpdateApplier(source, target, backup);
        Assert.Null(await applier.CopyAsync(null, CancellationToken.None));
        Assert.True(applier.CanRollBack);

        // Держим b.txt и added.txt открытыми без права записи/удаления — откат падает частично.
        int failedFirst;
        using (new FileStream(Path.Combine(target, "b.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        using (new FileStream(Path.Combine(target, "added.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failedFirst = applier.RollBack();
        }

        Assert.Equal(2, failedFirst);
        // a.txt уже вернулся, а для b.txt и added.txt повторный откат остался доступен!
        Assert.Equal("old-a", File.ReadAllText(Path.Combine(target, "a.txt")));
        Assert.True(applier.CanRollBack);

        // Повторный откат после освобождения файлов завершает откат без ошибок.
        int failedSecond = applier.RollBack();
        Assert.Equal(0, failedSecond);
        Assert.False(applier.CanRollBack);
        Assert.Equal(0, applier.Done);
        Assert.Equal("old-a", File.ReadAllText(Path.Combine(target, "a.txt")));
        Assert.Equal("old-b", File.ReadAllText(Path.Combine(target, "b.txt")));
        Assert.False(File.Exists(Path.Combine(target, "added.txt")));
    }

    [Fact]
    public async Task UpdateApplier_CopyAsync_and_RollBack_handle_readonly_target_files()
    {
        var source = Path.Combine(_root, "ro-src");
        var target = Path.Combine(_root, "ro-dst");
        var backup = Path.Combine(_root, "ro-bak");

        WriteFile(source, "cfg.txt", "new-cfg");
        var targetFile = WriteFile(target, "cfg.txt", "old-cfg");
        File.SetAttributes(targetFile, FileAttributes.ReadOnly);

        UpdateApplier.Attempts = 1;
        UpdateApplier.Pause = TimeSpan.FromMilliseconds(10);

        var applier = new UpdateApplier(source, target, backup);
        Assert.Null(await applier.CopyAsync(null, CancellationToken.None));
        Assert.Equal("new-cfg", File.ReadAllText(targetFile));

        File.SetAttributes(targetFile, FileAttributes.ReadOnly);
        Assert.Equal(0, applier.RollBack());
        Assert.Equal("old-cfg", File.ReadAllText(targetFile));
    }

    [Theory]
    [InlineData("CON .txt", false)]
    [InlineData("sub/NUL  .exe", false)]
    [InlineData("COM1 .json", false)]
    [InlineData("config/rules.yaml", true)]
    public void UpdateInstaller_IsSafeArchiveEntryPath_blocks_win32_device_with_spaces_before_dot(string path, bool expected)
    {
        Assert.Equal(expected, UpdateInstaller.IsSafeArchiveEntryPath(path));
    }

    [Fact]
    public async Task UpdateInstaller_UnpackAsync_cleans_partial_directory_on_unsafe_archive()
    {
        var zipPath = Path.Combine(_root, "bad-update.zip");
        var staging = Path.Combine(_root, "staging-clean");
        Directory.CreateDirectory(staging);

        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "NetZapret.exe", "exe");
            WriteZipEntry(zip, "../escape.txt", "boom");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpdateInstaller.UnpackAsync(zipPath, staging, CancellationToken.None, deleteArchive: false));

        Assert.Empty(Directory.GetDirectories(staging));
    }

    [Fact]
    public async Task UpdateDownloader_rejects_non_https_primary_and_ssrf_redirects_and_cleans_on_last_failure()
    {
        var dest = Path.Combine(_root, "dl-reject.zip");

        // 1. Внешний HTTP-адрес в ArchiveUrl отклоняется до запроса.
        var httpRelease = new ReleaseInfo
        {
            Version = "9.9.9",
            Tag = "v9.9.9",
            ArchiveUrl = "http://example.invalid/NetZapret.zip",
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpdateDownloader.DownloadReleaseAsync(httpRelease, dest, null, null, null, null, CancellationToken.None));

        // 2. Внешний HTTPS не может редиректить на localhost / loopback / link-local.
        var pub = new Uri("https://github.com/RixyPow/netzapret/releases/download/v1.0.0/a.zip");
        Assert.Throws<InvalidOperationException>(() => UpdateDownloader.EnsureSafeRedirectHost(pub, new Uri("https://127.0.0.1/x")));
        Assert.Throws<InvalidOperationException>(() => UpdateDownloader.EnsureSafeRedirectHost(pub, new Uri("https://localhost/x")));
        Assert.Throws<InvalidOperationException>(() => UpdateDownloader.EnsureSafeRedirectHost(pub, new Uri("https://169.254.169.254/latest")));
        Assert.Throws<InvalidOperationException>(() => UpdateDownloader.EnsureSafeRedirectHost(pub, new Uri("https://[::1]/x")));
        Assert.Throws<InvalidOperationException>(() => UpdateDownloader.EnsureSafeRedirectHost(pub, new Uri("https://[::ffff:127.0.0.1]/x")));
        UpdateDownloader.EnsureSafeRedirectHost(pub, new Uri("https://objects.githubusercontent.com/file.zip"));

        // 3. При сбое последнего кандидата частичный файл удаляется.
        int prevRetries = UpdateDownloader.MaxRetries;
        bool prevSingle = UpdateDownloader.ForceSingleStreamForTest;
        try
        {
            UpdateDownloader.MaxRetries = 0;
            UpdateDownloader.ForceSingleStreamForTest = true;

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var serve = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                var reqBuf = new byte[4096];
                _ = await stream.ReadAsync(reqBuf);
                var header = "HTTP/1.1 200 OK\r\nContent-Length: 50000\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
                await stream.WriteAsync(new byte[1024]);
                await stream.FlushAsync();
            });

            var release = new ReleaseInfo
            {
                Version = "9.9.9",
                Tag = "v9.9.9",
                ArchiveUrl = $"http://127.0.0.1:{port}/truncated.zip",
                ArchiveSize = 50000,
            };

            await Assert.ThrowsAnyAsync<Exception>(() =>
                UpdateDownloader.DownloadReleaseAsync(release, dest, null, null, null, null, CancellationToken.None));
            await serve;

            Assert.False(File.Exists(dest));
        }
        finally
        {
            UpdateDownloader.MaxRetries = prevRetries;
            UpdateDownloader.ForceSingleStreamForTest = prevSingle;
        }
    }

    [Fact]
    public async Task UpdateCheck_blocks_https_downgrade_and_cross_host_tag_redirect_and_malformed_versions()
    {
        var requestedUrls = new List<string>();
        using var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            requestedUrls.Add(url);

            if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                var downgrade = new HttpResponseMessage(HttpStatusCode.Found);
                downgrade.Headers.Location = new Uri("http://evil.example/api-downgrade");
                return downgrade;
            }

            if (url.EndsWith("/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                var hijack = new HttpResponseMessage(HttpStatusCode.Found);
                hijack.Headers.Location = new Uri("https://github.com/attacker/fake/releases/tag/v9.9.9");
                return hijack;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new HttpClient(handler);
        var release = await UpdateCheck.LatestCoreAsync(
            (_, _) => client,
            ownsClient: _ => false,
            tunnelProvider: null,
            CancellationToken.None);

        Assert.Null(release);
        Assert.DoesNotContain(requestedUrls, u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase));

        // Битые форматы версий не должны молча усекаться или обнулять суффикс.
        Assert.False(UpdateCheck.IsNewer("1..2", "1.0.0"));
        Assert.False(UpdateCheck.IsNewer("1.2.3.4.5", "1.0.0"));
        Assert.False(UpdateCheck.IsNewer("1.0.0-pre.999999999999999", "0.9.0"));

        // DownloadStats не падает на не-массиве JSON.
        Assert.Equal((0, 0), DownloadStats.Sum("""{ "message": "API rate limit exceeded" }"""));

        // UpdateNotice.PageOf не принимает чужой https-хост и экранирует тег.
        var phish = new ReleaseInfo
        {
            Version = "1.0.0",
            Tag = "v1.0.0 beta",
            ArchiveUrl = "https://github.com/RixyPow/netzapret/releases/download/v1.0.0/NetZapret.zip",
            PageUrl = "https://evil.example/phish",
        };
        var page = UpdateNotice.PageOf(phish);
        Assert.StartsWith("https://github.com/RixyPow/netzapret/releases/tag/", page, StringComparison.Ordinal);
        Assert.Contains("v1.0.0%20beta", page, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 2. Моды: ModInstaller, ModsCatalog, ModManifest / ModDiscovery
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("http://evil.example/mod.nzmod")]
    [InlineData("https://127.0.0.1:21095/mcp")]
    [InlineData("https://localhost:8443/internal")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    public async Task ModInstaller_and_ModsCatalog_block_downgrade_and_ssrf_redirects_before_sending(string evilLocation)
    {
        var modsDir = Path.Combine(_root, "mods-redir");
        var statePath = Path.Combine(_root, "config", "mods-redir.json");
        var staging = Path.Combine(_root, "staging-redir");
        var cache = Path.Combine(_root, "cache-redir.json");

        var sentUrls = new List<string>();
        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            sentUrls.Add(req.RequestUri!.AbsoluteUri);
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri(evilLocation);
            return resp;
        }));

        var mod = new CatalogMod
        {
            Id = "redir-mod",
            Name = "Redir",
            Author = "Dev",
            Trust = ModTrust.Official,
            Version = "1.0.0",
            ApiVersion = 1,
            DownloadUrl = "https://example.test/redir-mod.nzmod",
            Sha256 = new string('a', 64),
        };

        var installRes = await ModInstaller.InstallFromCatalogCoreAsync(
            mod,
            isCurrentlyLoaded: false,
            progress: null,
            CancellationToken.None,
            modsDir,
            statePath,
            staging,
            clientFactory: _ => http,
            ownsClient: _ => false,
            enforceHttpsRedirect: true,
            tunnelProvider: null);

        Assert.False(installRes.Ok);
        // Критично: запрос к evilLocation НЕ должен быть отправлен вообще!
        Assert.DoesNotContain(sentUrls, u => u.StartsWith(evilLocation, StringComparison.OrdinalIgnoreCase));
        Assert.Single(sentUrls);

        sentUrls.Clear();
        var catRes = await ModsCatalog.FetchAsync(
            CancellationToken.None,
            url: "https://example.test/catalog.json",
            cachePath: cache,
            localPath: Path.Combine(_root, "no-local.json"),
            httpClient: http);

        Assert.Equal(ModCatalogSource.Empty, catRes.Source);
        Assert.DoesNotContain(sentUrls, u => u.StartsWith(evilLocation, StringComparison.OrdinalIgnoreCase));
        Assert.Single(sentUrls);
    }

    [Fact]
    public async Task ModsCatalog_does_not_clobber_valid_cache_with_invalid_format_json()
    {
        var validSha = new string('f', 64);
        var validCacheJson = $$"""
        {
          "format": 1,
          "mods": [
            {
              "id": "cached-mod",
              "name": "Кэш",
              "author": "RixyPow",
              "trust": "official",
              "version": "1.0.0",
              "apiVersion": 1,
              "downloadUrl": "https://example.test/cached.nzmod",
              "sha256": "{{validSha}}"
            }
          ]
        }
        """;

        var cachePath = Path.Combine(_root, "mods-catalog-cache.json");
        File.WriteAllText(cachePath, validCacheJson, new UTF8Encoding(false));

        // Сервер вернул 200 OK с JSON-объектом ошибки (без format=1 и mods).
        using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"error":"rate limited"}""", Encoding.UTF8, "application/json"),
        }));

        var res = await ModsCatalog.FetchAsync(
            CancellationToken.None,
            url: "https://example.test/catalog.json",
            cachePath: cachePath,
            localPath: Path.Combine(_root, "missing-local.json"),
            httpClient: http);

        Assert.Equal(ModCatalogSource.Cache, res.Source);
        Assert.Single(res.Mods);
        Assert.Equal("cached-mod", res.Mods[0].Id);
        Assert.Contains("cached-mod", File.ReadAllText(cachePath, Encoding.UTF8));
    }

    [Fact]
    public async Task ModInstaller_times_out_stalled_body_and_falls_back_to_mirror()
    {
        ModInstaller.ReadStallTimeout = TimeSpan.FromMilliseconds(250);

        var modsDir = Path.Combine(_root, "mods-stall");
        var statePath = Path.Combine(_root, "config", "mods-stall.json");
        var staging = Path.Combine(_root, "staging-stall");

        var zipPath = Path.Combine(_root, "ok-mod.nzmod");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(z, "mod.json", """{"id":"stall-mod","name":"Stall","version":"1.0.0","author":"Dev","apiVersion":1}""");
            WriteZipEntry(z, "themes/t/theme.json", """{"name":"T","base":"dark"}""");
        }
        var zipBytes = File.ReadAllBytes(zipPath);
        var sha = ModInstaller.Sha256File(zipPath);

        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            if (req.RequestUri!.Host == "primary.example.test")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new HangingStream()),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes),
            };
        }));

        var mod = new CatalogMod
        {
            Id = "stall-mod",
            Name = "Stall",
            Author = "Dev",
            Trust = ModTrust.Official,
            Version = "1.0.0",
            ApiVersion = 1,
            DownloadUrl = "https://primary.example.test/stall-mod.nzmod",
            MirrorUrls = ["https://mirror.example.test/stall-mod.nzmod"],
            Sha256 = sha,
        };

        var res = await ModInstaller.InstallFromCatalogCoreAsync(
            mod,
            isCurrentlyLoaded: false,
            progress: null,
            CancellationToken.None,
            modsDir,
            statePath,
            staging,
            clientFactory: _ => http,
            ownsClient: _ => false,
            enforceHttpsRedirect: true,
            tunnelProvider: null);

        Assert.True(res.Ok, res.Message);
    }

    [Theory]
    [InlineData("--blob=leak:@../../../config/warp.json")]
    [InlineData("--blob=leak:+0@../../../config/warp.json")]
    [InlineData("--blob=leak:@C:/Windows/win.ini")]
    [InlineData("--blob")]
    [InlineData("--hostlist=../../../config/subscriptions.json")]
    [InlineData("--hostlist-exclude=C:/secret.txt")]
    [InlineData("--ipset=lists/../secret.txt")]
    [InlineData("--ipset-exclude=../secret.txt")]
    [InlineData("--wf-raw-part=@../evil.txt")]
    [InlineData("--wf-raw-filter=@../evil.txt")]
    [InlineData("--wf-raw-filter")]
    public void FindDangerousWinwsFlag_blocks_file_traversal_in_blob_lists_and_wfraw(string flag)
    {
        var path = Path.Combine(_root, $"flag-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, flag);
        Assert.NotNull(ModDiscovery.FindDangerousWinwsFlag(path));
    }

    [Fact]
    public void FindDangerousWinwsFlag_allows_all_shipped_presets()
    {
        var repo = FindRepoRoot();
        var presetsDir = Path.Combine(repo, "presets");
        Assert.True(Directory.Exists(presetsDir));

        var files = Directory.GetFiles(presetsDir, "*.txt");
        Assert.NotEmpty(files);

        foreach (var preset in files)
        {
            var found = ModDiscovery.FindDangerousWinwsFlag(preset);
            if (found is "--writable")
            {
                // Встроенный доверенный пресет (white sni circular) использует --writable=user/winws2,
                // что намеренно запрещено для сторонних модов. Все остальные флаги в нём должны проходить.
                var filtered = Path.Combine(_root, "no-writable-" + Path.GetFileName(preset));
                var lines = File.ReadAllLines(preset)
                    .Where(l => !l.TrimStart().StartsWith("--writable", StringComparison.OrdinalIgnoreCase));
                File.WriteAllLines(filtered, lines);
                Assert.Null(ModDiscovery.FindDangerousWinwsFlag(filtered));
                continue;
            }

            Assert.Null(found);
        }
    }

    [Fact]
    public void ModManifest_Parse_handles_null_entry_and_IsSafeEntry_blocks_win32_device_names()
    {
        var parsed = ModManifest.Parse(
            """{"id":"content-null","name":"Null Entry","version":"1.0.0","author":"Dev","apiVersion":1,"entry":null}""",
            out var error);

        Assert.Null(error);
        Assert.Equal(string.Empty, parsed.Entry);

        Assert.False(ModManifest.IsSafeEntry("CON.dll"));
        Assert.False(ModManifest.IsSafeEntry("CON .dll"));
        Assert.False(ModManifest.IsSafeEntry("sub/NUL.dll"));
        Assert.False(ModManifest.IsSafeEntry("dir./Mod.dll"));
        Assert.False(ModManifest.IsSafeEntry("dir /Mod.dll"));
        Assert.False(ModManifest.IsSafeEntry("a:b.dll"));
        Assert.True(ModManifest.IsSafeEntry("sub/Good.dll"));
    }

    [Fact]
    public void ModInstaller_ApplyPending_rejects_intermediate_junction_in_staged_path()
    {
        var modsDir = Path.Combine(_root, "mods-junc-stage");
        var statePath = Path.Combine(_root, "config", "mods-junc-stage.json");
        var staging = Path.Combine(_root, "staging-root");
        var outside = Path.Combine(_root, "outside-target");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(Path.Combine(outside, "inner"));
        File.WriteAllText(Path.Combine(outside, "inner", "keep.txt"), "precious");

        var junction = Path.Combine(staging, "link");
        CreateJunction(junction, outside);

        new ModsState
        {
            PendingInstalls = new Dictionary<string, PendingModInstall>(StringComparer.OrdinalIgnoreCase)
            {
                ["junc-stage"] = new PendingModInstall
                {
                    StagedDirectory = Path.Combine(junction, "inner"),
                    Trust = ModTrust.Unverified,
                    EnableAfterInstall = false,
                },
            },
        }.Save(statePath);

        var log = ModInstaller.ApplyPending(modsDir, statePath, staging);
        Assert.Contains(log, l => l.Contains("отклонено", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(Path.Combine(outside, "inner", "keep.txt")));
    }

    // -------------------------------------------------------------------------
    // 3. Темы: VideoFile, Letterbox, ThemeLoader, ThemeWriter, SideArtLayout
    // -------------------------------------------------------------------------

    [Fact]
    public void VideoFile_fuzz_malformed_mp4_boxes_never_hangs_or_crashes()
    {
        static byte[] Box32(string type, byte[] body)
        {
            uint size = (uint)(8 + body.Length);
            var buf = new byte[size];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), size);
            Encoding.ASCII.GetBytes(type, buf.AsSpan(4, 4));
            body.CopyTo(buf, 8);
            return buf;
        }

        static byte[] Box64(string type, ulong declaredSize, byte[] body)
        {
            var buf = new byte[16 + body.Length];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 1);
            Encoding.ASCII.GetBytes(type, buf.AsSpan(4, 4));
            BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(8, 8), declaredSize);
            body.CopyTo(buf, 16);
            return buf;
        }

        // 1. Корректная 64-битная коробка moov + tkhd версии 1 (64-битные времена).
        var tkhdV1 = new byte[96];
        tkhdV1[0] = 1; // version 1
        BinaryPrimitives.WriteUInt32BigEndian(tkhdV1.AsSpan(88, 4), 1920u << 16);
        BinaryPrimitives.WriteUInt32BigEndian(tkhdV1.AsSpan(92, 4), 1080u << 16);
        var trak = Box32("trak", Box32("tkhd", tkhdV1));
        var valid64 = Box64("moov", (ulong)(16 + trak.Length), trak);
        Assert.Equal((1920, 1080), VideoFile.FrameSize(new MemoryStream(valid64)));

        // 2. Неизвестная версия tkhd (2) должна отклоняться, а не читаться как версия 0.
        var tkhdV2 = new byte[96];
        tkhdV2[0] = 2;
        BinaryPrimitives.WriteUInt32BigEndian(tkhdV2.AsSpan(76, 4), 640u << 16);
        BinaryPrimitives.WriteUInt32BigEndian(tkhdV2.AsSpan(80, 4), 480u << 16);
        var badVer = Box32("moov", Box32("trak", Box32("tkhd", tkhdV2)));
        Assert.Null(VideoFile.FrameSize(new MemoryStream(badVer)));

        // 3. tkhd на верхнем уровне (вне moov/trak) игнорируется.
        Assert.Null(VideoFile.FrameSize(new MemoryStream(Box32("tkhd", tkhdV1))));

        // 4. Битые largesize: ulong.MaxValue, long.MaxValue, 8 (<16), усечённый 12-байтный заголовок.
        Assert.Null(VideoFile.FrameSize(new MemoryStream(Box64("moov", ulong.MaxValue, []))));
        Assert.Null(VideoFile.FrameSize(new MemoryStream(Box64("moov", (ulong)long.MaxValue, []))));
        Assert.Null(VideoFile.FrameSize(new MemoryStream(Box64("moov", 8, []))));
        Assert.Null(VideoFile.FrameSize(new MemoryStream([0, 0, 0, 1, (byte)'m', (byte)'o', (byte)'o', (byte)'v', 0, 0, 0, 0])));

        // 5. size == 0 (до конца контейнера) внутри moov и size < 8 (size == 4).
        byte[] sizeZero = [0, 0, 0, 0, (byte)'m', (byte)'o', (byte)'o', (byte)'v', 0, 0, 0, 0, (byte)'t', (byte)'r', (byte)'a', (byte)'k'];
        Assert.Null(VideoFile.FrameSize(new MemoryStream(sizeZero)));
        byte[] tinySize = [0, 0, 0, 4, (byte)'m', (byte)'o', (byte)'o', (byte)'v'];
        Assert.Null(VideoFile.FrameSize(new MemoryStream(tinySize)));

        // 6. DoS-файл с 100 000 пустых 8-байтных коробок «free» обрывается по лимиту MaxBoxes мгновенно.
        var manyBoxes = new byte[100_000 * 8];
        for (int i = 0; i < 100_000; i++)
        {
            int o = i * 8;
            manyBoxes[o + 3] = 8;
            manyBoxes[o + 4] = (byte)'f';
            manyBoxes[o + 5] = (byte)'r';
            manyBoxes[o + 6] = (byte)'e';
            manyBoxes[o + 7] = (byte)'e';
        }
        var sw = Stopwatch.StartNew();
        Assert.Null(VideoFile.FrameSize(new MemoryStream(manyBoxes)));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Разбор 100 000 коробок занял {sw.Elapsed}");

        // 7. Непозиционируемый поток не роняет вызов.
        Assert.Null(VideoFile.FrameSize(new NonSeekableStream()));
    }

    [Fact]
    public void Letterbox_handles_short_buffer_and_bad_stride_without_throwing()
    {
        var tiny = new byte[16];
        Assert.Equal((0, 0, 100, 100), Letterbox.Content(tiny, 100, 100, 400));
        Assert.Equal((0, 0, 10, 10), Letterbox.Content(tiny, 10, 10, 12));
        Assert.Equal((0, 0, 10, 10), Letterbox.Content(tiny, 10, 10, -40));
    }

    [Fact]
    public void ThemeLoader_and_ThemeWriter_block_non_object_json_nan_ads_export_traversal_and_bad_slugs()
    {
        var themesRoot = Path.Combine(_root, "themes-sec");
        Directory.CreateDirectory(themesRoot);

        // 1. theme.json с массивом/null/строкой не бросает необработанный InvalidOperationException.
        foreach (var badJson in new[] { "[]", "null", "\"hello\"", "123" })
        {
            var id = "bad-" + Guid.NewGuid().ToString("N")[..6];
            var dir = Path.Combine(themesRoot, id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ThemeLoader.FileName), badJson);

            var load = ThemeLoader.Load(id, themesRoot);
            Assert.False(load.Ok);
            Assert.Null(load.Theme);
        }

        // 2. Переполнение числа JSON (1e309 -> Infinity) и ADS-имя файла отклоняются.
        var darkSrc = Path.Combine(FindRepoRoot(), "themes", "dark", "theme.json");
        Directory.CreateDirectory(Path.Combine(themesRoot, "dark"));
        File.Copy(darkSrc, Path.Combine(themesRoot, "dark", "theme.json"));

        var infDir = Path.Combine(themesRoot, "inf-dim");
        Directory.CreateDirectory(infDir);
        File.WriteAllBytes(Path.Combine(infDir, "bg.jpg"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(infDir, ThemeLoader.FileName), """{"base":"dark","background":{"image":"bg.jpg","dim":1e309}}""");
        var infLoad = ThemeLoader.Load("inf-dim", themesRoot);
        Assert.False(infLoad.Ok);

        var adsDir = Path.Combine(themesRoot, "ads-bg");
        Directory.CreateDirectory(adsDir);
        File.WriteAllText(Path.Combine(adsDir, ThemeLoader.FileName), """{"base":"dark","background":{"image":"bg.jpg:stream.jpg"}}""");
        var adsLoad = ThemeLoader.Load("ads-bg", themesRoot);
        Assert.False(adsLoad.Ok);

        // 3. Path traversal в FindFolder и ThemeWriter.Export заблокирован.
        Assert.Null(ThemeLoader.FindFolder(@"..\config", themesRoot));
        Assert.Throws<ArgumentException>(() => ThemeWriter.Export(@"..\config", Path.Combine(_root, "out.zip"), themesRoot));

        // 4. ThemeWriter.Import не падает на theme.json = "[]", а отклоняет ведущий "/" и "CON .txt".
        var arrZip = Path.Combine(_root, "arr-theme.zip");
        using (var z = ZipFile.Open(arrZip, ZipArchiveMode.Create))
            WriteZipEntry(z, "theme.json", "[]");
        var importedId = ThemeWriter.Import(arrZip, themesRoot);
        Assert.False(ThemeLoader.Load(importedId, themesRoot).Ok);

        var rootedZip = Path.Combine(_root, "rooted-theme.zip");
        using (var z = ZipFile.Open(rootedZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(z, "theme.json", """{"base":"dark"}""");
            WriteZipEntry(z, "/evil.txt", "x");
        }
        Assert.Throws<InvalidDataException>(() => ThemeWriter.Import(rootedZip, themesRoot));

        var deviceZip = Path.Combine(_root, "device-theme.zip");
        using (var z = ZipFile.Open(deviceZip, ZipArchiveMode.Create))
        {
            WriteZipEntry(z, "theme.json", """{"base":"dark"}""");
            WriteZipEntry(z, "CON .txt", "x");
        }
        Assert.Throws<InvalidDataException>(() => ThemeWriter.Import(deviceZip, themesRoot));

        // 5. Slug: CON.foo → theme, длинное имя с точкой на границе 40 не оставляет хвостовую точку.
        Assert.Equal("theme", ThemeWriter.Slug("CON.theme"));
        var longSlug = ThemeWriter.Slug(new string('a', 39) + ".rest");
        Assert.False(longSlug.EndsWith('.'));

        // 6. SideArtLayout не выдаёт NaN/Infinity при нулевых размерах/пропорциях.
        var fit = SideArtLayout.Fit(1200, 800, 600, aspect: 0);
        Assert.True(double.IsFinite(fit.Width) && double.IsFinite(fit.Height));
        var measured = SideArtLayout.Measure(0, 0, (0, 0, 100, 100));
        Assert.True(double.IsFinite(measured.X) && double.IsFinite(measured.Y) && double.IsFinite(measured.Size));
    }

    // -------------------------------------------------------------------------
    // Вспомогательные классы и методы
    // -------------------------------------------------------------------------

    private static string WriteFile(string root, string rel, string content)
    {
        var path = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static void WriteZipEntry(ZipArchive zip, string path, string content)
    {
        var e = zip.CreateEntry(path);
        using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
        w.Write(content);
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            // На Unix эквивалентом NTFS junction выступает символическая ссылка на каталог.
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return;
        }

        using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        proc.WaitForExit();
        Assert.Equal(0, proc.ExitCode);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NetZapret.sln")))
                return dir.FullName;
        }

        throw new DirectoryNotFoundException("Не найден корень репозитория NetZapret.sln.");
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task UpdateCheck_GetStringSafeHttpsAsync_enforces_4MB_body_limit_and_same_host_redirect()
    {
        // 1. Потоковый ответ > 4 МБ без Content-Length должен обрываться с InvalidDataException,
        // даже если используется HttpClient с дефолтным MaxResponseContentBufferSize.
        var bigPayload = new byte[UpdateCheck.MaxResponseBytes + 1024];
        using var bigHttp = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekablePayloadStream(bigPayload)),
        }));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateCheck.GetStringSafeHttpsAsync(bigHttp, "https://api.github.com/repos/RixyPow/netzapret/releases/latest", CancellationToken.None));

        // 2. Редирект метаданных на сторонний домен отклоняется до отправки второго запроса.
        var sent = new List<string>();
        using var redirectHttp = new HttpClient(new StubHttpHandler(req =>
        {
            sent.Add(req.RequestUri!.AbsoluteUri);
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://evil.example/releases/latest");
            return resp;
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpdateCheck.GetStringSafeHttpsAsync(redirectHttp, "https://api.github.com/repos/RixyPow/netzapret/releases/latest", CancellationToken.None));
        Assert.DoesNotContain(sent, u => u.Contains("evil.example", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class NonSeekablePayloadStream(byte[] data) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = Math.Min(count, data.Length - _pos);
            if (n <= 0)
                return 0;
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NonSeekableStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

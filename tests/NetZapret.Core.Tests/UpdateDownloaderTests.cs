using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using NetZapret.Core.Updates;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Проверка многопоточной докачки по Range, скользящего сторожа скорости,
/// таймаута тишины и отмены в <see cref="UpdateDownloader"/>.
/// </summary>
[Collection("UpdateDownloader")]
public sealed class UpdateDownloaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"netzapret-dl-{Guid.NewGuid():N}");

    private readonly TimeSpan _origStall = UpdateDownloader.ReadStallTimeout;
    private readonly int _origConnections = UpdateDownloader.ParallelConnections;
    private readonly long _origMinSize = UpdateDownloader.ParallelMinSize;
    private readonly long _origChunkSize = UpdateDownloader.ChunkSize;
    private readonly int _origRetries = UpdateDownloader.MaxRetries;
    private readonly TimeSpan _origSlowWindow = UpdateDownloader.SlowWindow;
    private readonly long _origSlowBps = UpdateDownloader.SlowBytesPerSecond;
    private readonly bool _origForceSingle = UpdateDownloader.ForceSingleStreamForTest;

    public UpdateDownloaderTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        UpdateDownloader.ReadStallTimeout = _origStall;
        UpdateDownloader.ParallelConnections = _origConnections;
        UpdateDownloader.ParallelMinSize = _origMinSize;
        UpdateDownloader.ChunkSize = _origChunkSize;
        UpdateDownloader.MaxRetries = _origRetries;
        UpdateDownloader.SlowWindow = _origSlowWindow;
        UpdateDownloader.SlowBytesPerSecond = _origSlowBps;
        UpdateDownloader.ForceSingleStreamForTest = _origForceSingle;

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private byte[] CreatePayload(int sizeBytes, out string sha256)
    {
        var data = new byte[sizeBytes];
        new Random(42).NextBytes(data);
        sha256 = Convert.ToHexString(SHA256.HashData(data));
        return data;
    }

    private ReleaseInfo ReleaseFor(string url, long size, string? sha256 = null) => new()
    {
        Version = "9.9.9",
        Tag = "v9.9.9",
        ArchiveUrl = url,
        ArchiveSize = size,
        ArchiveSha256 = sha256,
    };

    /// <summary>Многопоточная закачка по HTTP Range скачивает чанки параллельно и собирает точный файл.</summary>
    [Fact]
    public async Task Parallel_range_download_splits_into_chunks_and_matches_sha256()
    {
        UpdateDownloader.ParallelMinSize = 128 * 1024;
        UpdateDownloader.ChunkSize = 128 * 1024;
        UpdateDownloader.ParallelConnections = 4;

        var payload = CreatePayload(512 * 1024, out var expectedSha);
        int rangeRequests = 0;
        int active = 0;
        int maxConcurrent = 0;

        await using var server = new MiniHttpServer(async (ctx, ct) =>
        {
            if (ctx.Range is { } r)
            {
                if (r.End > 0)
                    Interlocked.Increment(ref rangeRequests);

                int now = Interlocked.Increment(ref active);
                UpdateMax(ref maxConcurrent, now);
                try
                {
                    if (r.End > 0)
                        await Task.Delay(60, ct);

                    await ctx.SendPartialAsync(payload, r.Start, r.End, etag: "\"v1\"", ct);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            }
            else
            {
                await ctx.SendOkAsync(payload, ct);
            }
        });

        var dest = Path.Combine(_root, "parallel.zip");
        var actualSha = await UpdateDownloader.DownloadReleaseAsync(
            ReleaseFor(server.Url, payload.Length, expectedSha),
            dest,
            progress: null,
            detailedProgress: null,
            note: null,
            tunnelProvider: null,
            CancellationToken.None);

        Assert.Equal(expectedSha, actualSha, ignoreCase: true);
        Assert.Equal(payload, File.ReadAllBytes(dest));
        Assert.True(rangeRequests >= 4, $"ожидалось >= 4 чанковых запросов Range, получено {rangeRequests}");
        Assert.True(maxConcurrent >= 2, $"ожидалась параллельная закачка (>=2 потоков), было {maxConcurrent}");
    }

    /// <summary>При обрыве TCP посередине чанка загрузчик докачивает с точного смещения, а не с нуля.</summary>
    [Fact]
    public async Task Mid_chunk_disconnect_resumes_from_exact_offset()
    {
        UpdateDownloader.ParallelMinSize = 64 * 1024;
        UpdateDownloader.ChunkSize = 128 * 1024;
        UpdateDownloader.ParallelConnections = 2;
        UpdateDownloader.MaxRetries = 3;

        var payload = CreatePayload(256 * 1024, out var expectedSha);
        int droppedOnce = 0;
        var seenOffsets = new ConcurrentBag<long>();

        await using var server = new MiniHttpServer(async (ctx, ct) =>
        {
            var r = ctx.Range!.Value;
            if (r.End > 0)
                seenOffsets.Add(r.Start);

            // На первом полном запросе первого чанка (0..131071) отдаём половину и рвём сокет.
            if (r.Start == 0 && r.End > 0 && Interlocked.CompareExchange(ref droppedOnce, 1, 0) == 0)
            {
                int half = 64 * 1024;
                await ctx.SendTruncatedPartialAsync(payload, r.Start, r.End, bytesToSend: half, etag: "\"v1\"", ct);
                return;
            }

            await ctx.SendPartialAsync(payload, r.Start, r.End, etag: "\"v1\"", ct);
        });

        var dest = Path.Combine(_root, "resume.zip");
        var actualSha = await UpdateDownloader.DownloadReleaseAsync(
            ReleaseFor(server.Url, payload.Length, expectedSha),
            dest,
            progress: null,
            detailedProgress: null,
            note: null,
            tunnelProvider: null,
            CancellationToken.None);

        Assert.Equal(expectedSha, actualSha, ignoreCase: true);
        Assert.Equal(payload, File.ReadAllBytes(dest));
        Assert.Contains(64 * 1024, seenOffsets);
    }

    /// <summary>
    /// Скользящий сторож скорости ловит просадку ПОСЛЕ быстрого старта и переключается на туннель,
    /// сохраняя уже скачанные напрямую чанки без повторной закачки.
    /// </summary>
    [Fact]
    public async Task Rolling_watchdog_switches_to_tunnel_after_fast_start_and_keeps_downloaded_chunks()
    {
        UpdateDownloader.ParallelMinSize = 64 * 1024;
        UpdateDownloader.ChunkSize = 64 * 1024;
        UpdateDownloader.ParallelConnections = 2;
        // Окно 1 с (не 350 мс): на загруженном CI-раннере пробный Range=0-0 и старт двух
        // потоков могли занять >350 мс и сорвать прямую закачку ещё до записи первых чанков.
        // Первые 128 КБ дают >128 КБ/с (>60 КБ/с), а медленные чанки ~8 КБ/с гарантированно
        // переводят закачку в туннель на следующем окне.
        UpdateDownloader.SlowWindow = TimeSpan.FromMilliseconds(1000);
        UpdateDownloader.SlowBytesPerSecond = 60 * 1024;
        UpdateDownloader.ReadStallTimeout = TimeSpan.FromSeconds(5);

        var payload = CreatePayload(256 * 1024, out var expectedSha);
        var proxyOffsets = new ConcurrentBag<long>();

        // Прямой сервер: первые два чанка (0..64К, 64К..128К) отдаёт мгновенно (быстрее порога),
        // а на следующих чанках (>= 128 КБ) начинает ползти по 512 Б каждые 100 мс (~5 КБ/с).
        await using var directServer = new MiniHttpServer(async (ctx, ct) =>
        {
            var r = ctx.Range!.Value;
            if (r.End == 0 || r.Start < 128 * 1024)
            {
                await ctx.SendPartialAsync(payload, r.Start, r.End, etag: "\"same\"", ct);
                return;
            }

            await ctx.SendSlowPartialAsync(payload, r.Start, r.End, chunkBytes: 512, delayMs: 120, etag: "\"same\"", ct);
        });

        // Прокси-туннель: перехватывает HTTP-запрос с абсолютным URI и отдаёт быстро.
        await using var tunnelProxy = new MiniHttpServer(async (ctx, ct) =>
        {
            var r = ctx.Range!.Value;
            if (r.End > 0)
                proxyOffsets.Add(r.Start);

            await ctx.SendPartialAsync(payload, r.Start, r.End, etag: "\"same\"", ct);
        });

        string? switchNote = null;
        var note = new SyncProgress<string>(s => switchNote = s);

        var dest = Path.Combine(_root, "fallback.zip");
        var actualSha = await UpdateDownloader.DownloadReleaseAsync(
            ReleaseFor(directServer.Url, payload.Length, expectedSha),
            dest,
            progress: null,
            detailedProgress: null,
            note,
            tunnelProvider: () => new WebProxy(tunnelProxy.Url),
            CancellationToken.None);

        Assert.Equal(expectedSha, actualSha, ignoreCase: true);
        Assert.Equal(payload, File.ReadAllBytes(dest));
        Assert.NotNull(switchNote);
        Assert.Contains("туннель", switchNote!, StringComparison.OrdinalIgnoreCase);

        // Первые два чанка уже были скачаны напрямую и не должны перекачиваться через туннель.
        Assert.DoesNotContain(0L, proxyOffsets);
        Assert.DoesNotContain(64L * 1024, proxyOffsets);
        Assert.NotEmpty(proxyOffsets);
    }

    /// <summary>Если сервер замолчал после отдачи заголовков, закачка не висит вечно, а падает по ReadStallTimeout.</summary>
    [Fact]
    public async Task Stalled_body_read_times_out_instead_of_hanging_forever()
    {
        UpdateDownloader.ReadStallTimeout = TimeSpan.FromMilliseconds(350);
        UpdateDownloader.MaxRetries = 0;

        await using var server = new MiniHttpServer(async (ctx, ct) =>
        {
            // Отдаём 200 OK с Content-Length и замолкаем, не закрывая сокет.
            var headers = "HTTP/1.1 200 OK\r\nContent-Length: 100000\r\nConnection: close\r\n\r\n";
            await ctx.Stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
            await ctx.Stream.WriteAsync(new byte[1024], ct);
            await ctx.Stream.FlushAsync(ct);
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        });

        var dest = Path.Combine(_root, "stalled.zip");
        var started = DateTime.UtcNow;

        await Assert.ThrowsAsync<TimeoutException>(() => UpdateDownloader.DownloadReleaseAsync(
            ReleaseFor(server.Url, 100_000),
            dest,
            progress: null,
            detailedProgress: null,
            note: null,
            tunnelProvider: null,
            CancellationToken.None));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4));
    }

    /// <summary>Отмена пользователем прерывает закачку и удаляет недокачанный временный файл.</summary>
    [Fact]
    public async Task Cancellation_aborts_download_and_removes_partial_file()
    {
        UpdateDownloader.ParallelMinSize = 64 * 1024;
        UpdateDownloader.ChunkSize = 64 * 1024;
        UpdateDownloader.ParallelConnections = 2;

        var payload = CreatePayload(256 * 1024, out _);

        await using var server = new MiniHttpServer(async (ctx, ct) =>
        {
            var r = ctx.Range!.Value;
            if (r.End == 0)
                await ctx.SendPartialAsync(payload, 0, 0, etag: "\"c1\"", ct);
            else
                await ctx.SendSlowPartialAsync(payload, r.Start, r.End, chunkBytes: 1024, delayMs: 80, etag: "\"c1\"", ct);
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var dest = Path.Combine(_root, "canceled.zip");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UpdateDownloader.DownloadReleaseAsync(
            ReleaseFor(server.Url, payload.Length),
            dest,
            progress: null,
            detailedProgress: null,
            note: null,
            tunnelProvider: null,
            cts.Token));

        Assert.False(File.Exists(dest));
    }

    /// <summary>Если сервер не поддерживает Range (отвечает 200 OK на Range: 0-0), файл скачивается одним потоком за один запрос.</summary>
    [Fact]
    public async Task Server_without_range_support_downloads_in_single_request()
    {
        var payload = CreatePayload(96 * 1024, out var expectedSha);
        int requests = 0;

        await using var server = new MiniHttpServer(async (ctx, ct) =>
        {
            Interlocked.Increment(ref requests);
            await ctx.SendOkAsync(payload, ct);
        });

        var dest = Path.Combine(_root, "single200.zip");
        var actualSha = await UpdateDownloader.DownloadReleaseAsync(
            ReleaseFor(server.Url, payload.Length, expectedSha),
            dest,
            progress: null,
            detailedProgress: null,
            note: null,
            tunnelProvider: null,
            CancellationToken.None);

        Assert.Equal(expectedSha, actualSha, ignoreCase: true);
        Assert.Equal(payload, File.ReadAllBytes(dest));
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(-5, "")]
    [InlineData(512, "< 1 КБ/с")]
    [InlineData(256_000, "250 КБ/с")]
    [InlineData(5_033_165, "4,8 МБ/с")]
    public void FormatSpeed_renders_russian_units(double bps, string expected) =>
        Assert.Equal(expected, UpdateDownloadProgress.FormatSpeed(bps));

    private static void UpdateMax(ref int target, int candidate)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < candidate)
        {
            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
                break;
        }
    }

    /// <summary>Если основной адрес архива отказал и туннеля нет, загрузчик переключается на запасную ссылку.</summary>
    [Fact]
    public async Task Falls_back_to_mirror_url_when_primary_fails()
    {
        UpdateDownloader.ParallelMinSize = 64 * 1024;
        UpdateDownloader.ChunkSize = 64 * 1024;
        UpdateDownloader.ParallelConnections = 2;
        UpdateDownloader.MaxRetries = 0;

        var payload = CreatePayload(192 * 1024, out var expectedSha);
        int primaryHits = 0;
        int mirrorHits = 0;

        await using var primary = new MiniHttpServer(async (ctx, ct) =>
        {
            Interlocked.Increment(ref primaryHits);
            await ctx.SendErrorAsync(502, ct);
        });

        await using var mirror = new MiniHttpServer(async (ctx, ct) =>
        {
            Interlocked.Increment(ref mirrorHits);
            if (ctx.Range is { } r)
                await ctx.SendPartialAsync(payload, r.Start, r.End, etag: "\"m1\"", ct);
            else
                await ctx.SendOkAsync(payload, ct);
        });

        var notes = new List<string>();
        var release = ReleaseFor(primary.Url, payload.Length, expectedSha) with
        {
            FallbackArchiveUrls = [mirror.Url],
        };

        var dest = Path.Combine(_root, "mirror.zip");
        var actualSha = await UpdateDownloader.DownloadReleaseAsync(
            release,
            dest,
            progress: null,
            detailedProgress: null,
            note: new SyncProgress<string>(notes.Add),
            tunnelProvider: null,
            CancellationToken.None);

        Assert.True(primaryHits > 0);
        Assert.True(mirrorHits > 0);
        Assert.Equal(expectedSha, actualSha, ignoreCase: true);
        Assert.Equal(payload, await File.ReadAllBytesAsync(dest));
        Assert.Contains(notes, n => n.Contains("запасного адреса", StringComparison.OrdinalIgnoreCase)
            || n.Contains("зеркал", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("https://codeberg.org/RixyPow/netzapret/releases/download/v1.13.0/NetZapret-1.13.0.zip", true)]
    [InlineData("https://files.codeberg.org/attachments/abc", true)]
    [InlineData("https://github.com/RixyPow/netzapret/releases/download/v1.13.0/NetZapret-1.13.0.zip", false)]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/1", false)]
    [InlineData("https://evilcodeberg.org/file.zip", false)]
    public void ShouldUseSingleStream_matches_only_codeberg_hosts(string url, bool expected)
    {
        UpdateDownloader.ForceSingleStreamForTest = false;
        Assert.Equal(expected, UpdateDownloader.ShouldUseSingleStream(new Uri(url)));
    }

    /// <summary>
    /// Однопоточный режим (Codeberg) скачивает файл ровно одним GET без пробы Range 0-0,
    /// а при обрыве посреди потока докачивает остаток по Range.
    /// </summary>
    [Fact]
    public async Task Single_stream_mode_downloads_in_one_get_without_range_probe_and_resumes_on_drop()
    {
        UpdateDownloader.ParallelMinSize = 64 * 1024;
        UpdateDownloader.ChunkSize = 64 * 1024;
        UpdateDownloader.ParallelConnections = 4;
        UpdateDownloader.ForceSingleStreamForTest = true;

        var payload = CreatePayload(512 * 1024, out var expectedSha);

        // 1. Нормальная загрузка: ровно 1 HTTP GET, ни одного Range-запроса.
        int totalRequests = 0;
        int rangeRequests = 0;
        await using (var server = new MiniHttpServer(async (ctx, ct) =>
        {
            Interlocked.Increment(ref totalRequests);
            if (ctx.Range is not null)
                Interlocked.Increment(ref rangeRequests);
            await ctx.SendOkAsync(payload, ct);
        }))
        {
            var dest = Path.Combine(_root, "codeberg-single.zip");
            var actualSha = await UpdateDownloader.DownloadReleaseAsync(
                ReleaseFor(server.Url, payload.Length, expectedSha),
                dest,
                progress: null,
                detailedProgress: null,
                note: null,
                tunnelProvider: null,
                CancellationToken.None);

            Assert.Equal(1, totalRequests);
            Assert.Equal(0, rangeRequests);
            Assert.Equal(expectedSha, actualSha, ignoreCase: true);
            Assert.Equal(payload, await File.ReadAllBytesAsync(dest));
        }

        // 2. Обрыв на половине: второй запрос приходит с Range с точного смещения и докачивает остаток.
        int attempt = 0;
        long? resumedFrom = null;
        int split = payload.Length / 2;
        await using (var flaky = new MiniHttpServer(async (ctx, ct) =>
        {
            int n = Interlocked.Increment(ref attempt);
            if (n == 1)
            {
                await ctx.SendTruncatedOkAsync(payload, split, ct);
                return;
            }

            if (ctx.Range is { } r)
            {
                resumedFrom = r.Start;
                await ctx.SendPartialAsync(payload, r.Start, r.End, etag: "\"cb1\"", ct);
            }
            else
            {
                await ctx.SendOkAsync(payload, ct);
            }
        }))
        {
            var dest = Path.Combine(_root, "codeberg-resumed.zip");
            var actualSha = await UpdateDownloader.DownloadReleaseAsync(
                ReleaseFor(flaky.Url, payload.Length, expectedSha),
                dest,
                progress: null,
                detailedProgress: null,
                note: null,
                tunnelProvider: null,
                CancellationToken.None);

            Assert.Equal(2, attempt);
            Assert.Equal(split, resumedFrom);
            Assert.Equal(expectedSha, actualSha, ignoreCase: true);
            Assert.Equal(payload, await File.ReadAllBytesAsync(dest));
        }
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    /// <summary>Простой локальный HTTP/1.1-сервер на TcpListener без прав администратора.</summary>
    private sealed class MiniHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public string Url { get; }

        public MiniHttpServer(Func<RequestContext, CancellationToken, Task> handler)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"http://127.0.0.1:{port}/release.zip";
            _acceptLoop = AcceptAsync(handler);
        }

        private async Task AcceptAsync(Func<RequestContext, CancellationToken, Task> handler)
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                using var stream = client.GetStream();
                                var ctx = await ReadRequestAsync(stream, _cts.Token).ConfigureAwait(false);
                                if (ctx is not null)
                                    await handler(ctx, _cts.Token).ConfigureAwait(false);
                            }
                            catch (Exception)
                            {
                                // Клиент оборвал соединение — для тестов отмены и таймаута это нормально.
                            }
                        }
                    });
                }
            }
            catch (Exception)
            {
            }
        }

        private static async Task<RequestContext?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var sb = new StringBuilder();
            var buf = new byte[1];
            while (sb.Length < 16384)
            {
                int read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (read == 0)
                    return null;

                sb.Append((char)buf[0]);
                if (sb.Length >= 4
                    && sb[^4] == '\r' && sb[^3] == '\n'
                    && sb[^2] == '\r' && sb[^1] == '\n')
                {
                    break;
                }
            }

            (long Start, long End)? range = null;
            foreach (var line in sb.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                {
                    var spec = line["Range:".Length..].Trim();
                    if (spec.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = spec["bytes=".Length..].Split('-');
                        long start = long.Parse(parts[0]);
                        long end = parts.Length > 1 && parts[1].Length > 0 ? long.Parse(parts[1]) : -1;
                        range = (start, end);
                    }
                }
            }

            return new RequestContext(stream, range);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            _cts.Dispose();
        }
    }

    private sealed class RequestContext(NetworkStream stream, (long Start, long End)? range)
    {
        public NetworkStream Stream => stream;
        public (long Start, long End)? Range => range;

        public async Task SendOkAsync(byte[] payload, CancellationToken ct)
        {
            var headers = $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
            await stream.WriteAsync(payload, ct);
            await stream.FlushAsync(ct);
        }

        public async Task SendTruncatedOkAsync(byte[] payload, int bytesToSend, CancellationToken ct)
        {
            var headers = $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
            await stream.WriteAsync(payload.AsMemory(0, Math.Min(bytesToSend, payload.Length)), ct);
            await stream.FlushAsync(ct);
        }

        public async Task SendErrorAsync(int statusCode, CancellationToken ct)
        {
            var headers = $"HTTP/1.1 {statusCode} Error\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
            await stream.FlushAsync(ct);
        }

        public async Task SendPartialAsync(byte[] payload, long start, long end, string? etag, CancellationToken ct)
        {
            long actualEnd = end < 0 || end >= payload.Length ? payload.Length - 1 : end;
            int length = (int)(actualEnd - start + 1);
            var etagHeader = etag is not null ? $"ETag: {etag}\r\n" : string.Empty;
            var headers = $"HTTP/1.1 206 Partial Content\r\nAccept-Ranges: bytes\r\n{etagHeader}"
                + $"Content-Range: bytes {start}-{actualEnd}/{payload.Length}\r\n"
                + $"Content-Length: {length}\r\nConnection: close\r\n\r\n";

            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
            await stream.WriteAsync(payload.AsMemory((int)start, length), ct);
            await stream.FlushAsync(ct);
        }

        public async Task SendTruncatedPartialAsync(byte[] payload, long start, long end, int bytesToSend, string? etag, CancellationToken ct)
        {
            long actualEnd = end < 0 || end >= payload.Length ? payload.Length - 1 : end;
            int length = (int)(actualEnd - start + 1);
            var etagHeader = etag is not null ? $"ETag: {etag}\r\n" : string.Empty;
            var headers = $"HTTP/1.1 206 Partial Content\r\nAccept-Ranges: bytes\r\n{etagHeader}"
                + $"Content-Range: bytes {start}-{actualEnd}/{payload.Length}\r\n"
                + $"Content-Length: {length}\r\nConnection: close\r\n\r\n";

            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
            await stream.WriteAsync(payload.AsMemory((int)start, Math.Min(bytesToSend, length)), ct);
            await stream.FlushAsync(ct);
        }

        public async Task SendSlowPartialAsync(byte[] payload, long start, long end, int chunkBytes, int delayMs, string? etag, CancellationToken ct)
        {
            long actualEnd = end < 0 || end >= payload.Length ? payload.Length - 1 : end;
            int length = (int)(actualEnd - start + 1);
            var etagHeader = etag is not null ? $"ETag: {etag}\r\n" : string.Empty;
            var headers = $"HTTP/1.1 206 Partial Content\r\nAccept-Ranges: bytes\r\n{etagHeader}"
                + $"Content-Range: bytes {start}-{actualEnd}/{payload.Length}\r\n"
                + $"Content-Length: {length}\r\nConnection: close\r\n\r\n";

            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
            int sent = 0;
            while (sent < length)
            {
                int step = Math.Min(chunkBytes, length - sent);
                await stream.WriteAsync(payload.AsMemory((int)start + sent, step), ct);
                await stream.FlushAsync(ct);
                sent += step;
                if (sent < length)
                    await Task.Delay(delayMs, ct);
            }
        }
    }
}

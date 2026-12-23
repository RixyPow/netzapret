using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace NetZapret.Installer.Logic
{
    public enum DownloadPhase
    {
        Downloading,
        Verifying,
    }

    public sealed class DownloadProgress
    {
        public DownloadPhase Phase { get; set; }
        public double Fraction { get; set; }
        public long DownloadedBytes { get; set; }
        public long TotalBytes { get; set; }
        public double BytesPerSecond { get; set; }

        public static string FormatMegabytes(long bytes)
        {
            return (bytes / (1024.0 * 1024.0))
                .ToString("0.0", CultureInfo.InvariantCulture)
                .Replace('.', ',') + " МБ";
        }

        public static string FormatSpeed(double bytesPerSecond)
        {
            if (bytesPerSecond <= 0 || double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond))
                return string.Empty;

            if (bytesPerSecond >= 1024.0 * 1024.0)
                return (bytesPerSecond / (1024.0 * 1024.0))
                    .ToString("0.0", CultureInfo.InvariantCulture)
                    .Replace('.', ',') + " МБ/с";

            if (bytesPerSecond >= 1024.0)
                return Math.Round(bytesPerSecond / 1024.0)
                    .ToString("0", CultureInfo.InvariantCulture) + " КБ/с";

            return "< 1 КБ/с";
        }
    }

    /// <summary>
    /// Многопоточный загрузчик архива с HTTP Range (4 потока по HTTP/1.1),
    /// докачкой оборвавшихся чанков, таймаутом тишины и проверкой SHA-256.
    /// Нужен, потому что у части операторов в РФ одиночное соединение к
    /// release-assets.githubusercontent.com замедляется до десятков КБ/с или рвётся.
    /// </summary>
    public static class ChunkedDownloader
    {
        public static int ParallelConnections { get; set; } = 4;
        public static long ParallelMinSize { get; set; } = 2L * 1024 * 1024;
        public static long ChunkSize { get; set; } = 4L * 1024 * 1024;
        public static TimeSpan ReadStallTimeout { get; set; } = TimeSpan.FromSeconds(25);
        public static int MaxRetries { get; set; } = 4;
        public const long MaxArchiveBytes = 512L * 1024 * 1024;
        internal static bool ForceSingleStreamForTest { get; set; }
        private const int MaxRedirects = 5;

        /// <summary>
        /// Для Codeberg (Forgejo) качаем в один поток без пробы <c>Range: bytes=0-0</c> и без 4 потоков:
        /// Forgejo считает каждый Range-запрос отдельным скачиванием, а в 1 поток отдаёт ~30 МБ/с (замерено 20.12.2026).
        /// </summary>
        internal static bool ShouldUseSingleStream(string url)
        {
            if (ForceSingleStreamForTest)
                return true;

            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
                return false;

            return string.Equals(uri.Host, ReleaseResolver.MirrorHost, StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("." + ReleaseResolver.MirrorHost, StringComparison.OrdinalIgnoreCase);
        }

        private const int ReadBufferSize = 64 * 1024;

        private sealed class ChunkState
        {
            public long Start { get; }
            public long End { get; }
            public long Current { get; set; }
            public int Attempts { get; set; }
            public bool Done => Current > End;

            public ChunkState(long start, long end)
            {
                Start = start;
                End = end;
                Current = start;
            }
        }

        private sealed class SpeedMeter
        {
            private const long WindowMs = 3000;
            private readonly object _sync = new object();
            private readonly Queue<Tuple<long, long>> _samples = new Queue<Tuple<long, long>>();
            private readonly Stopwatch _watch = Stopwatch.StartNew();

            public double Record(long totalDownloaded)
            {
                long now = _watch.ElapsedMilliseconds;
                lock (_sync)
                {
                    _samples.Enqueue(Tuple.Create(now, totalDownloaded));
                    while (_samples.Count > 1 && now - _samples.Peek().Item1 > WindowMs)
                        _samples.Dequeue();

                    if (_samples.Count < 2)
                        return 0;

                    var oldest = _samples.Peek();
                    long dt = now - oldest.Item1;
                    if (dt < 400)
                        return 0;

                    long db = totalDownloaded - oldest.Item2;
                    return db > 0 ? db * 1000.0 / dt : 0;
                }
            }
        }

        /// <summary>
        /// Скачивает файл по <paramref name="url"/> в <paramref name="destinationFile"/>
        /// и сверяет SHA-256 (если передан <paramref name="expectedSha256"/>).
        /// </summary>
        public static async Task<string> DownloadAndVerifyAsync(
            string url,
            string destinationFile,
            long expectedSize,
            string? expectedSha256,
            IProgress<DownloadProgress>? progress,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var initialUri)
                || (initialUri.Scheme != Uri.UriSchemeHttps && !(initialUri.Scheme == Uri.UriSchemeHttp && initialUri.IsLoopback)))
            {
                throw new InvalidDataException("Скачивание архива допускается только по HTTPS.");
            }

            if (!initialUri.IsLoopback && !ReleaseResolver.IsPublicHost(initialUri))
                throw new InvalidDataException("Скачивание архива с локального или частного адреса запрещено.");

            var dir = Path.GetDirectoryName(destinationFile);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir!);

            var partFile = destinationFile + ".part";
            TryDelete(partFile);

            try
            {
                using var http = CreateDownloadClient();

                if (ShouldUseSingleStream(url))
                {
                    if (expectedSize > MaxArchiveBytes)
                        throw new InvalidDataException($"Размер архива ({expectedSize} Б) превышает допустимый предел.");

                    await DownloadSingleAsync(
                        http,
                        url: url,
                        partFile: partFile,
                        expectedSize: expectedSize,
                        progress: progress,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var probe = await ProbeRangeAsync(http, url, cancellationToken).ConfigureAwait(false);
                    long totalSize = probe.TotalSize > 0 ? probe.TotalSize : expectedSize;
                    if (totalSize > MaxArchiveBytes)
                        throw new InvalidDataException($"Размер архива ({totalSize} Б) превышает допустимый предел.");

                    var effectiveUrl = probe.FinalUrl ?? url;

                    if (probe.SupportsRange && totalSize >= ParallelMinSize && ParallelConnections > 1)
                    {
                        await DownloadParallelAsync(
                            http,
                            originalUrl: url,
                            initialFinalUrl: effectiveUrl,
                            partFile: partFile,
                            totalSize: totalSize,
                            progress: progress,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await DownloadSingleAsync(
                            http,
                            url: url,
                            partFile: partFile,
                            expectedSize: totalSize,
                            progress: progress,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                }

                var actualSize = new FileInfo(partFile).Length;
                if (expectedSize > 0 && actualSize != expectedSize)
                {
                    throw new InvalidDataException(
                        $"Размер скачанного архива не совпал с ожидаемым ({actualSize} Б вместо {expectedSize} Б).");
                }

                progress?.Report(new DownloadProgress
                {
                    Phase = DownloadPhase.Verifying,
                    Fraction = 1.0,
                    DownloadedBytes = actualSize,
                    TotalBytes = actualSize,
                    BytesPerSecond = 0,
                });

                var actualHash = await ComputeSha256Async(partFile, cancellationToken).ConfigureAwait(false);
                var expectedNorm = ReleaseResolver.NormalizeDigest(expectedSha256);

                if (expectedNorm != null && !string.Equals(actualHash, expectedNorm, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Контрольная сумма SHA-256 не совпала (ожидалось {expectedNorm.Substring(0, 12)}…, получено {actualHash.Substring(0, 12)}…). Возможно, файл повредился при загрузке.");
                }

                TryDelete(destinationFile);
                File.Move(partFile, destinationFile);
                return actualHash;
            }
            catch
            {
                TryDelete(partFile);
                throw;
            }
        }

        private sealed class ProbeInfo
        {
            public bool SupportsRange { get; set; }
            public long TotalSize { get; set; }
            public string? FinalUrl { get; set; }
        }

        private static async Task<ProbeInfo> ProbeRangeAsync(
            HttpClient http,
            string url,
            CancellationToken cancellationToken)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(ReadStallTimeout);

                using var resp = await SendPreservingSchemeAsync(
                    http,
                    url,
                    range: new RangeHeaderValue(0, 0),
                    cts.Token).ConfigureAwait(false);

                var finalUrl = resp.RequestMessage?.RequestUri?.AbsoluteUri;

                if (resp.StatusCode == HttpStatusCode.PartialContent
                    && resp.Content.Headers.ContentRange?.Length is long total
                    && total > 0)
                {
                    return new ProbeInfo
                    {
                        SupportsRange = true,
                        TotalSize = total,
                        FinalUrl = finalUrl,
                    };
                }

                if (resp.StatusCode == HttpStatusCode.NotFound
                    || resp.StatusCode == HttpStatusCode.Forbidden
                    || resp.StatusCode == HttpStatusCode.Gone
                    || resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
                }

                long len = resp.StatusCode == HttpStatusCode.OK
                    ? (resp.Content.Headers.ContentLength ?? 0)
                    : 0;
                return new ProbeInfo
                {
                    SupportsRange = false,
                    TotalSize = len,
                    FinalUrl = resp.IsSuccessStatusCode ? finalUrl : null,
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (HttpRequestException)
            {
                throw;
            }
            catch
            {
                return new ProbeInfo { SupportsRange = false, TotalSize = 0 };
            }
        }

        private static async Task DownloadParallelAsync(
            HttpClient http,
            string originalUrl,
            string initialFinalUrl,
            string partFile,
            long totalSize,
            IProgress<DownloadProgress>? progress,
            CancellationToken cancellationToken)
        {
            // Заранее выделяем файл, чтобы потоки могли писать в свои диапазоны одновременно.
            using (var init = new FileStream(partFile, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                init.SetLength(totalSize);
            }

            int connections = Math.Max(1, ParallelConnections);
            long effectiveChunk = Math.Max(64 * 1024, ChunkSize);
            if (totalSize / effectiveChunk < connections)
                effectiveChunk = Math.Max(64 * 1024, (totalSize + connections - 1) / connections);

            var queue = new ConcurrentQueue<ChunkState>();
            for (long offset = 0; offset < totalSize; offset += effectiveChunk)
            {
                long end = Math.Min(totalSize - 1, offset + effectiveChunk - 1);
                queue.Enqueue(new ChunkState(offset, end));
            }

            long downloaded = 0;
            var speed = new SpeedMeter();
            long lastReportMs = 0;
            var reportWatch = Stopwatch.StartNew();
            string currentUrl = initialFinalUrl;

            using var failCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Exception? firstError = null;

            async Task WorkerAsync()
            {
                var buffer = new byte[ReadBufferSize];
                using var fs = new FileStream(
                    partFile,
                    FileMode.Open,
                    FileAccess.Write,
                    FileShare.ReadWrite,
                    ReadBufferSize,
                    useAsync: true);

                while (queue.TryDequeue(out var chunk))
                {
                    failCts.Token.ThrowIfCancellationRequested();

                    while (!chunk.Done)
                    {
                        failCts.Token.ThrowIfCancellationRequested();
                        try
                        {
                            var targetUrl = Volatile.Read(ref currentUrl);
                            HttpResponseMessage? resp = null;
                            try
                            {
                                using var headerTimeout = CreateStallRegistration(null, failCts.Token);
                                resp = await SendPreservingSchemeAsync(
                                    http,
                                    targetUrl,
                                    range: new RangeHeaderValue(chunk.Current, chunk.End),
                                    headerTimeout.Token).ConfigureAwait(false);

                                // Подписанная ссылка GitHub Azure/S3 могла протухнуть — обновляем через исходный URL.
                                if ((resp.StatusCode == HttpStatusCode.Unauthorized
                                        || resp.StatusCode == HttpStatusCode.Forbidden
                                        || resp.StatusCode == HttpStatusCode.Gone)
                                    && !string.Equals(targetUrl, originalUrl, StringComparison.Ordinal))
                                {
                                    Volatile.Write(ref currentUrl, originalUrl);
                                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
                                }

                                if (resp.StatusCode != HttpStatusCode.PartialContent)
                                    throw new HttpRequestException($"Сервер вернул HTTP {(int)resp.StatusCode} вместо 206 Partial Content.");

                                var contentRange = resp.Content.Headers.ContentRange;
                                if (contentRange?.From is not long rangeFrom || rangeFrom != chunk.Current)
                                    throw new IOException($"Сервер вернул неожиданный диапазон начиная с {contentRange?.From} вместо {chunk.Current}.");

                                if (contentRange.HasLength && contentRange.Length != totalSize)
                                    throw new IOException($"Размер файла на сервере изменился во время загрузки ({contentRange.Length} вместо {totalSize}).");

                                var resolved = resp.RequestMessage?.RequestUri?.AbsoluteUri;
                                if (!string.IsNullOrEmpty(resolved))
                                    Volatile.Write(ref currentUrl, resolved!);

                                using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                                fs.Seek(chunk.Current, SeekOrigin.Begin);

                                while (!chunk.Done)
                                {
                                    int toRead = (int)Math.Min(buffer.Length, chunk.End - chunk.Current + 1);
                                    int read = await ReadWithStallTimeoutAsync(
                                        stream,
                                        resp,
                                        buffer,
                                        toRead,
                                        failCts.Token).ConfigureAwait(false);

                                    if (read <= 0)
                                        throw new IOException("Соединение оборвалось раньше конца чанка.");

                                    await fs.WriteAsync(buffer, 0, read, failCts.Token).ConfigureAwait(false);
                                    chunk.Current += read;
                                    long nowDl = Interlocked.Add(ref downloaded, read);

                                    long nowMs = reportWatch.ElapsedMilliseconds;
                                    long prevMs = Volatile.Read(ref lastReportMs);
                                    if (nowMs - prevMs >= 100 && Interlocked.CompareExchange(ref lastReportMs, nowMs, prevMs) == prevMs)
                                    {
                                        progress?.Report(new DownloadProgress
                                        {
                                            Phase = DownloadPhase.Downloading,
                                            Fraction = Math.Min(1.0, (double)nowDl / totalSize),
                                            DownloadedBytes = nowDl,
                                            TotalBytes = totalSize,
                                            BytesPerSecond = speed.Record(nowDl),
                                        });
                                    }
                                }
                            }
                            finally
                            {
                                resp?.Dispose();
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (InvalidDataException ex)
                        {
                            Interlocked.CompareExchange(ref firstError, ex, null);
                            failCts.Cancel();
                            throw;
                        }
                        catch (Exception ex)
                        {
                            if (failCts.IsCancellationRequested)
                                throw;

                            chunk.Attempts++;
                            if (chunk.Attempts > MaxRetries)
                            {
                                Interlocked.CompareExchange(ref firstError, ex, null);
                                failCts.Cancel();
                                throw;
                            }

                            await Task.Delay(TimeSpan.FromMilliseconds(400 * chunk.Attempts), failCts.Token)
                                .ConfigureAwait(false);
                        }
                    }
                }
            }

            var workers = new List<Task>(connections);
            for (int i = 0; i < connections; i++)
                workers.Add(Task.Run(WorkerAsync, cancellationToken));

            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                if (firstError != null)
                    throw firstError;
                throw;
            }

            progress?.Report(new DownloadProgress
            {
                Phase = DownloadPhase.Downloading,
                Fraction = 1.0,
                DownloadedBytes = totalSize,
                TotalBytes = totalSize,
                BytesPerSecond = speed.Record(totalSize),
            });
        }

        private static async Task DownloadSingleAsync(
            HttpClient http,
            string url,
            string partFile,
            long expectedSize,
            IProgress<DownloadProgress>? progress,
            CancellationToken cancellationToken)
        {
            var buffer = new byte[ReadBufferSize];
            var speed = new SpeedMeter();
            long downloaded = 0;
            long total = expectedSize;
            bool supportsRange = true;
            var reportWatch = Stopwatch.StartNew();
            long lastReportMs = 0;

            using var fs = new FileStream(partFile, FileMode.Create, FileAccess.Write, FileShare.None, ReadBufferSize, useAsync: true);

            for (int attempt = 1; attempt <= MaxRetries + 1; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                HttpResponseMessage? resp = null;
                try
                {
                    var range = supportsRange && downloaded > 0 ? new RangeHeaderValue(downloaded, null) : null;
                    using var headerTimeout = CreateStallRegistration(null, cancellationToken);
                    resp = await SendPreservingSchemeAsync(
                        http,
                        url,
                        range: range,
                        headerTimeout.Token).ConfigureAwait(false);

                    if (range != null)
                    {
                        if (resp.StatusCode == HttpStatusCode.OK)
                        {
                            // Сервер не поддержал докачку по Range — начинаем с нуля.
                            downloaded = 0;
                            supportsRange = false;
                            fs.SetLength(0);
                            fs.Seek(0, SeekOrigin.Begin);
                        }
                        else if (resp.StatusCode != HttpStatusCode.PartialContent)
                        {
                            throw new HttpRequestException(
                                $"Сервер вернул неожиданный код {(int)resp.StatusCode} при докачке фрагмента.");
                        }
                    }
                    else if (resp.StatusCode != HttpStatusCode.OK)
                    {
                        throw new HttpRequestException(
                            $"Сервер вернул неожиданный код {(int)resp.StatusCode} при загрузке архива.");
                    }

                    if (resp.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var cr = resp.Content.Headers.ContentRange;
                        if (cr == null || !cr.HasRange || cr.From != downloaded)
                            throw new IOException($"Сервер вернул фрагмент со смещения {cr?.From} вместо {downloaded}.");

                        if (cr.HasLength)
                        {
                            if (total > 0 && cr.Length!.Value != total)
                                throw new IOException($"Размер файла на сервере изменился во время загрузки ({cr.Length} вместо {total}).");

                            total = cr.Length!.Value;
                        }
                    }
                    else if (resp.StatusCode == HttpStatusCode.OK && resp.Content.Headers.ContentLength is long cl)
                    {
                        total = cl;
                    }

                    if (total > MaxArchiveBytes)
                        throw new InvalidDataException($"Размер архива ({total} Б) превышает допустимый предел.");

                    using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);

                    while (true)
                    {
                        int read = await ReadWithStallTimeoutAsync(
                            stream,
                            resp,
                            buffer,
                            buffer.Length,
                            cancellationToken).ConfigureAwait(false);

                        if (read <= 0)
                            break;

                        if (downloaded + read > MaxArchiveBytes)
                            throw new InvalidDataException("Размер скачиваемого архива превышает допустимый предел.");

                        await fs.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                        downloaded += read;

                        long nowMs = reportWatch.ElapsedMilliseconds;
                        if (nowMs - lastReportMs >= 100)
                        {
                            lastReportMs = nowMs;
                            progress?.Report(new DownloadProgress
                            {
                                Phase = DownloadPhase.Downloading,
                                Fraction = total > 0 ? Math.Min(1.0, (double)downloaded / total) : 0,
                                DownloadedBytes = downloaded,
                                TotalBytes = total,
                                BytesPerSecond = speed.Record(downloaded),
                            });
                        }
                    }

                    if (total > 0 && downloaded != total)
                        throw new IOException($"Скачано {downloaded} из {total} байт.");

                    progress?.Report(new DownloadProgress
                    {
                        Phase = DownloadPhase.Downloading,
                        Fraction = 1.0,
                        DownloadedBytes = downloaded,
                        TotalBytes = downloaded,
                        BytesPerSecond = speed.Record(downloaded),
                    });
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (InvalidDataException)
                {
                    throw;
                }
                catch
                {
                    if (attempt > MaxRetries)
                        throw;

                    if (!supportsRange)
                    {
                        downloaded = 0;
                        fs.SetLength(0);
                        fs.Seek(0, SeekOrigin.Begin);
                    }
                    else
                    {
                        downloaded = fs.Position;
                        fs.SetLength(downloaded);
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    resp?.Dispose();
                }
            }
        }

        private static CancellationTokenSource CreateStallRegistration(IDisposable? response, CancellationToken outer)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
            cts.CancelAfter(ReadStallTimeout);
            if (response != null)
            {
                cts.Token.Register(() =>
                {
                    try { response.Dispose(); } catch { }
                });
            }
            return cts;
        }

        private static async Task<int> ReadWithStallTimeoutAsync(
            Stream stream,
            HttpResponseMessage response,
            byte[] buffer,
            int count,
            CancellationToken cancellationToken)
        {
            // В .NET Framework 4.8 ReadAsync не всегда немедленно отменяется по токену на зависшем сокете;
            // закрытие ответа при срабатывании таймаута гарантированно разблокирует чтение.
            using var stall = CreateStallRegistration(response, cancellationToken);
            try
            {
                return await stream.ReadAsync(buffer, 0, count, stall.Token).ConfigureAwait(false);
            }
            catch (Exception) when (stall.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Таймаут ожидания данных от сервера.");
            }
        }

        public static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken)
        {
            using var sha = SHA256.Create();
            var buffer = new byte[256 * 1024];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, useAsync: true);

            while (true)
            {
                int read = await fs.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                    break;
                sha.TransformBlock(buffer, 0, read, null, 0);
            }

            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return BitConverter.ToString(sha.Hash!).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static async Task<HttpResponseMessage> SendPreservingSchemeAsync(
            HttpClient http,
            string url,
            RangeHeaderValue? range,
            CancellationToken cancellationToken)
        {
            var initial = new Uri(url, UriKind.Absolute);
            var current = initial;
            bool requireHttps = current.Scheme == Uri.UriSchemeHttps;

            for (int hop = 0; ; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, current);
                req.Version = HttpVersion.Version11;
                if (range != null)
                    req.Headers.Range = range;

                var resp = await http.SendAsync(
                    req,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);

                int code = (int)resp.StatusCode;
                if ((code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                    && resp.Headers.Location != null)
                {
                    if (hop >= MaxRedirects)
                    {
                        resp.Dispose();
                        throw new InvalidDataException("Слишком много перенаправлений при скачивании архива.");
                    }

                    var next = resp.Headers.Location.IsAbsoluteUri
                        ? resp.Headers.Location
                        : new Uri(current, resp.Headers.Location);
                    resp.Dispose();

                    if (requireHttps && next.Scheme != Uri.UriSchemeHttps)
                        throw new InvalidDataException("Перенаправление с HTTPS на HTTP запрещено.");

                    if (next.Scheme != Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttp)
                        throw new InvalidDataException("Перенаправление на небезопасную схему запрещено.");

                    if (!initial.IsLoopback && !ReleaseResolver.IsPublicHost(next))
                        throw new InvalidDataException("Перенаправление на локальный или частный адрес запрещено.");

                    if (next.Scheme == Uri.UriSchemeHttps)
                        requireHttps = true;

                    current = next;
                    continue;
                }

                return resp;
            }
        }

        private static HttpClient CreateDownloadClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
            };

            var http = new HttpClient(handler)
            {
                // Таймаут чтения держим на каждом чтении вручную, а не на всём 120-МБ файле целиком.
                Timeout = Timeout.InfiniteTimeSpan,
            };

            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ReleaseResolver.UserAgent);
            return http;
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }
    }
}

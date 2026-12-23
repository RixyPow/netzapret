using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace NetZapret.Core.Updates;

/// <summary>Ход скачивания обновления: доля, объём, сглаженная скорость и путь.</summary>
public readonly record struct UpdateDownloadProgress(
    double Fraction,
    long DownloadedBytes,
    long TotalBytes,
    double BytesPerSecond,
    bool ViaTunnel)
{
    /// <summary>Короткая подпись скорости по-русски; пусто, пока скорость ещё не определилась.</summary>
    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0 || double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond))
            return string.Empty;

        // Без GetCultureInfo("ru-RU"): в режиме InvariantGlobalization оно бросает CultureNotFoundException.
        if (bytesPerSecond >= 1024.0 * 1024.0)
            return (bytesPerSecond / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + " МБ/с";

        if (bytesPerSecond >= 1024.0)
            return Math.Round(bytesPerSecond / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " КБ/с";

        return "< 1 КБ/с";
    }
}

/// <summary>
/// Загрузчик архива обновления: многопоточная докачка по HTTP Range,
/// скользящий сторож скорости с переходом на туннель и таймаут тишины.
/// </summary>
/// <remarks>
/// <para>
/// До 09.12 закачка шла одним потоком, сторож скорости проверял её ровно один раз
/// на 15-й секунде, а <see cref="HttpClient.Timeout"/> при
/// <see cref="HttpCompletionOption.ResponseHeadersRead"/> не ограничивал чтение тела.
/// Если стартовый буфер проскакивал больше 3 МБ, а потом провайдер душил
/// <c>release-assets.githubusercontent.com</c> до ~10 КБ/с (жалобы на 1.9.0:
/// 15 % за полчаса), закачка часами висела без перехода на туннель и без обрыва.
/// </para>
/// <para>
/// Многопоточные запросы намеренно идут по HTTP/1.1: HTTP/2 сложил бы все потоки
/// в одно TCP-соединение и не помог бы против шейпера на одно соединение.
/// Докачка сохраняет уже скачанные чанки при обрыве потока и при переключении
/// с прямой сети на туннель.
/// </para>
/// </remarks>
internal static class UpdateDownloader
{
    /// <summary>Порог тишины на чтении/ответе, после которого сокет рвётся и чанк повторяется.</summary>
    internal static TimeSpan ReadStallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Сколько параллельных соединений открывать при поддержке Range.</summary>
    internal static int ParallelConnections { get; set; } = 4;

    /// <summary>С какого размера архива включать многопоточную закачку.</summary>
    internal static long ParallelMinSize { get; set; } = 2L * 1024 * 1024;

    /// <summary>Размер одного чанка в очереди воркеров.</summary>
    internal static long ChunkSize { get; set; } = 4L * 1024 * 1024;

    /// <summary>Повторов на один чанк (или на одиночный поток) при обрыве/таймауте.</summary>
    internal static int MaxRetries { get; set; } = 3;

    /// <summary>Окно скользящей оценки скорости для переключения на туннель (переопределяется в тестах).</summary>
    internal static TimeSpan SlowWindow { get; set; } = UpdateInstaller.SlowJudgeAfter;

    /// <summary>Нижняя граница скорости для прямой закачки (переопределяется в тестах).</summary>
    internal static long SlowBytesPerSecond { get; set; } = UpdateInstaller.SlowBytesPerSecond;

    /// <summary>Принудительный однопоточный режим для модульных тестов (на loopback).</summary>
    internal static bool ForceSingleStreamForTest { get; set; }

    /// <summary>
    /// Для зеркала Codeberg (Forgejo) качаем в один поток без пробного <c>Range: bytes=0-0</c>
    /// и без 4-поточного разбиения: Codeberg отдаёт архив без редиректа и засчитывает каждый
    /// <c>Range</c>-запрос отдельным скачиванием (+31 на один архив ~124 МБ), при этом в 1 поток
    /// отдаёт ~30 МБ/с без шейпинга (замерено 20.12.2026). Докачка по <c>Range</c> при обрыве сохраняется.
    /// </summary>
    internal static bool ShouldUseSingleStream(Uri uri) =>
        ForceSingleStreamForTest
        || string.Equals(uri.Host, UpdateCheck.MirrorHost, StringComparison.OrdinalIgnoreCase)
        || uri.Host.EndsWith("." + UpdateCheck.MirrorHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>Размер буфера чтения из сети.</summary>
    private const int ReadBufferSize = 64 * 1024;

    /// <summary>Размер буфера подсчёта SHA-256 по открытому файлу.</summary>
    private const int HashBufferSize = 256 * 1024;

    /// <summary>Состояние одного чанка: [Start..End] включительно, Current — следующий нескачанный байт.</summary>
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

    /// <summary>Общее состояние многопоточной докачки, переживающее переход на туннель.</summary>
    private sealed class ChunkedPlan
    {
        public long TotalSize { get; }
        public string? ETag { get; }
        public List<ChunkState> Chunks { get; }
        public long DownloadedBytes;

        public ChunkedPlan(long totalSize, string? etag, long chunkSize, int connections)
        {
            TotalSize = totalSize;
            ETag = etag;

            long effectiveChunk = Math.Max(64 * 1024, chunkSize);
            if (connections > 1 && totalSize / effectiveChunk < connections)
                effectiveChunk = Math.Max(64 * 1024, (totalSize + connections - 1) / connections);

            Chunks = new List<ChunkState>();
            for (long offset = 0; offset < totalSize; offset += effectiveChunk)
            {
                long end = Math.Min(totalSize - 1, offset + effectiveChunk - 1);
                Chunks.Add(new ChunkState(offset, end));
            }
        }
    }

    /// <summary>Сглаженный измеритель текущей скорости по скользящему окну 3 секунды.</summary>
    private sealed class SpeedMeter
    {
        private const long WindowMs = 3000;
        private const long MinElapsedMs = 500;
        private readonly object _sync = new();
        private readonly Queue<(long TickMs, long Bytes)> _samples = new();
        private long _phaseStartTick;
        private long _phaseStartBytes;
        private long _lastSampleTick;

        public SpeedMeter(long startBytes, long nowTick)
        {
            Reset(startBytes, nowTick);
        }

        public void Reset(long startBytes, long nowTick)
        {
            lock (_sync)
            {
                _samples.Clear();
                _phaseStartTick = nowTick;
                _phaseStartBytes = startBytes;
                _lastSampleTick = nowTick;
                _samples.Enqueue((nowTick, startBytes));
            }
        }

        public double Sample(long currentBytes, long nowTick)
        {
            lock (_sync)
            {
                if (nowTick - _lastSampleTick >= 100)
                {
                    _samples.Enqueue((nowTick, currentBytes));
                    _lastSampleTick = nowTick;
                }

                while (_samples.Count > 1 && nowTick - _samples.Peek().TickMs > WindowMs)
                    _samples.Dequeue();

                long totalElapsed = nowTick - _phaseStartTick;
                if (totalElapsed < MinElapsedMs)
                    return 0;

                var oldest = _samples.Peek();
                long spanMs = nowTick - oldest.TickMs;
                if (spanMs < MinElapsedMs)
                    return Math.Max(0, (currentBytes - _phaseStartBytes) / (totalElapsed / 1000.0));

                return Math.Max(0, (currentBytes - oldest.Bytes) / (spanMs / 1000.0));
            }
        }
    }

    /// <summary>
    /// Скользящий сторож прямой закачки: проверяет скорость за последнее окно <see cref="SlowWindow"/>
    /// на протяжении всей закачки, а не один раз на 15-й секунде.
    /// </summary>
    private sealed class RollingSlowWatchdog : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationToken _stopToken;
        private readonly Task _loop;
        private IWebProxy? _resolvedTunnel;

        public IWebProxy? ResolvedTunnel => Volatile.Read(ref _resolvedTunnel);

        public RollingSlowWatchdog(
            Func<long> readBytes,
            Func<IWebProxy?> tunnelProvider,
            CancellationTokenSource phaseCts,
            TimeSpan window,
            long minBytesPerSecond)
        {
            _stopToken = _stop.Token;
            long pollMs = Math.Clamp((long)(window.TotalMilliseconds / 5), 25, 1000);
            _loop = RunAsync(readBytes, tunnelProvider, phaseCts, window, minBytesPerSecond, TimeSpan.FromMilliseconds(pollMs));
        }

        private async Task RunAsync(
            Func<long> readBytes,
            Func<IWebProxy?> tunnelProvider,
            CancellationTokenSource phaseCts,
            TimeSpan window,
            long minBytesPerSecond,
            TimeSpan poll)
        {
            var history = new Queue<(long TickMs, long Bytes)>();
            long startTick = Environment.TickCount64;
            history.Enqueue((startTick, readBytes()));
            long windowMs = Math.Max(50, (long)window.TotalMilliseconds);

            try
            {
                while (!_stopToken.IsCancellationRequested && !phaseCts.IsCancellationRequested)
                {
                    await Task.Delay(poll, _stopToken).ConfigureAwait(false);

                    long now = Environment.TickCount64;
                    long bytes = readBytes();
                    history.Enqueue((now, bytes));

                    if (now - startTick < windowMs)
                        continue;

                    // Оставляем самый свежий замер, который отстоит минимум на windowMs назад.
                    var anchor = history.Peek();
                    while (history.Count > 1)
                    {
                        var next = history.ElementAt(1);
                        if (now - next.TickMs >= windowMs)
                        {
                            history.Dequeue();
                            anchor = next;
                        }
                        else
                        {
                            break;
                        }
                    }

                    double elapsedSec = (now - anchor.TickMs) / 1000.0;
                    if (elapsedSec <= 0)
                        continue;

                    double speed = (bytes - anchor.Bytes) / elapsedSec;
                    if (speed < minBytesPerSecond)
                    {
                        // Переспрашиваем провайдер туннеля: движки могли успеть подняться уже во время закачки.
                        var tunnel = UpdateCheck.SafeResolveTunnel(tunnelProvider);
                        if (tunnel is not null)
                        {
                            Volatile.Write(ref _resolvedTunnel, tunnel);
                            try
                            {
                                phaseCts.Cancel();
                            }
                            catch (ObjectDisposedException)
                            {
                            }

                            return;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            try
            {
                _stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _stop.Dispose();
        }
    }

    /// <summary>Ограничитель частоты уведомлений о прогрессе для UI.</summary>
    private sealed class ProgressReporter
    {
        private readonly object _sync = new();
        private readonly IProgress<double>? _fraction;
        private readonly IProgress<UpdateDownloadProgress>? _detailed;
        private readonly SpeedMeter _speed;
        private double _lastShare = -1;
        private long _lastTick;
        private bool _viaTunnel;

        public ProgressReporter(
            IProgress<double>? fraction,
            IProgress<UpdateDownloadProgress>? detailed,
            bool viaTunnel,
            long startBytes)
        {
            _fraction = fraction;
            _detailed = detailed;
            _viaTunnel = viaTunnel;
            _speed = new SpeedMeter(startBytes, Environment.TickCount64);
        }

        public void SwitchToTunnel(long currentBytes) => SwitchSource(viaTunnel: true, currentBytes);

        public void SwitchSource(bool viaTunnel, long currentBytes)
        {
            lock (_sync)
            {
                _viaTunnel = viaTunnel;
                _lastShare = -1;
                _lastTick = 0;
                _speed.Reset(currentBytes, Environment.TickCount64);
            }
        }

        public void Report(long downloaded, long total, bool force = false)
        {
            if (_fraction is null && _detailed is null)
                return;

            double share = total > 0 ? Math.Clamp((double)downloaded / total, 0, 1) : 0;
            long tick = Environment.TickCount64;
            double bps;
            bool viaTunnel;

            lock (_sync)
            {
                bps = _speed.Sample(downloaded, tick);

                if (!force && total > 0 && share < 1
                    && share - _lastShare < 0.005
                    && tick - _lastTick < 150)
                {
                    return;
                }

                _lastShare = share;
                _lastTick = tick;
                viaTunnel = _viaTunnel;
            }

            if (total > 0)
                _fraction?.Report(share);

            _detailed?.Report(new UpdateDownloadProgress(share, downloaded, total, bps, viaTunnel));
        }
    }

    /// <summary>Сессия скачивания: держит открытый дескриптор файла и план чанков между фазами.</summary>
    private sealed class DownloadSession : IDisposable
    {
        public ChunkedPlan? Plan { get; set; }
        public SafeFileHandle? Handle { get; set; }

        public void ResetFile()
        {
            Handle?.Dispose();
            Handle = null;
            Plan = null;
        }

        public void Dispose() => ResetFile();
    }

    private sealed class RangeNotSupportedException : Exception;

    /// <summary>
    /// Скачивает архив в <paramref name="destination"/>, при торможении или обрыве
    /// напрямую переходит в туннель (с сохранением уже скачанных чанков), а при отказе
    /// основного адреса пробует запасные ссылки (<see cref="ReleaseInfo.FallbackArchiveUrls"/>,
    /// например зеркало Codeberg), и возвращает SHA-256.
    /// </summary>
    public static async Task<string> DownloadReleaseAsync(
        ReleaseInfo release,
        string destination,
        IProgress<double>? progress,
        IProgress<UpdateDownloadProgress>? detailedProgress,
        IProgress<string>? note,
        Func<IWebProxy?>? tunnelProvider,
        CancellationToken cancellationToken)
    {
        var candidates = BuildDownloadUrls(release);
        var reporter = new ProgressReporter(progress, detailedProgress, viaTunnel: false, startBytes: 0);
        using var session = new DownloadSession();
        Exception? lastError = null;

        try
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                var url = candidates[i];
                var candidateRelease = i == 0 ? release : release with { ArchiveUrl = url };

                if (i > 0)
                {
                    session.ResetFile();
                    reporter.SwitchSource(viaTunnel: false, currentBytes: 0);
                    progress?.Report(0);

                    var hostLabel = Uri.TryCreate(url, UriKind.Absolute, out var uri)
                        && string.Equals(uri.Host, UpdateCheck.MirrorHost, StringComparison.OrdinalIgnoreCase)
                        ? "зеркала Codeberg"
                        : "запасного адреса";
                    note?.Report($"основной адрес не отдал архив — качаю с {hostLabel}");
                }

                try
                {
                    return await DownloadFromSingleUrlAsync(
                        candidateRelease,
                        destination,
                        progress,
                        note,
                        tunnelProvider,
                        reporter,
                        session,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (i < candidates.Count - 1)
                {
                    lastError = ex;
                    session.ResetFile();
                    TryDeleteQuietly(destination);
                }
            }

            if (lastError is not null)
                ExceptionDispatchInfo.Capture(lastError).Throw();

            throw new InvalidOperationException("Нет адреса для скачивания архива обновления.");
        }
        catch
        {
            session.ResetFile();
            TryDeleteQuietly(destination);
            throw;
        }
    }

    private static List<string> BuildDownloadUrls(ReleaseInfo release)
    {
        var list = new List<string>();

        static void TryAdd(List<string> target, string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;

            var trimmed = raw.Trim();
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
                return;

            // Разрешаем HTTPS (и loopback HTTP только для модульных тестов).
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && !(string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback))
            {
                return;
            }

            if (!target.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                target.Add(trimmed);
        }

        TryAdd(list, release.ArchiveUrl);

        if (release.FallbackArchiveUrls is not null)
        {
            foreach (var raw in release.FallbackArchiveUrls)
                TryAdd(list, raw);
        }

        return list;
    }

    private static async Task<string> DownloadFromSingleUrlAsync(
        ReleaseInfo release,
        string destination,
        IProgress<double>? progress,
        IProgress<string>? note,
        Func<IWebProxy?>? tunnelProvider,
        ProgressReporter reporter,
        DownloadSession session,
        CancellationToken cancellationToken)
    {
        var (completed, sha256, fallbackTunnel) = await TryPhaseAsync(
            release,
            destination,
            proxy: null,
            tunnelProvider,
            reporter,
            session,
            cancellationToken).ConfigureAwait(false);

        if (completed)
        {
            session.ResetFile();
            var mismatch = ValidateDownloadedFile(destination, sha256, release);
            if (mismatch is null)
                return sha256;

            TryDeleteQuietly(destination);

            var retryTunnel = UpdateCheck.SafeResolveTunnel(tunnelProvider);
            if (retryTunnel is null)
                throw new InvalidOperationException(mismatch);

            note?.Report("архив напрямую не прошёл проверку — пробую через туннель");
            reporter.SwitchToTunnel(0);
            progress?.Report(0);

            var (_, retrySha, _) = await TryPhaseAsync(
                release,
                destination,
                proxy: retryTunnel,
                tunnelProvider: null,
                reporter,
                session,
                cancellationToken).ConfigureAwait(false);

            session.ResetFile();
            var retryMismatch = ValidateDownloadedFile(destination, retrySha, release);
            if (retryMismatch is not null)
            {
                TryDeleteQuietly(destination);
                throw new InvalidOperationException(retryMismatch);
            }

            return retrySha;
        }

        var tunnel = fallbackTunnel ?? UpdateCheck.SafeResolveTunnel(tunnelProvider);
        if (tunnel is null)
            throw new InvalidOperationException("Не удалось скачать обновление напрямую, а туннель недоступен.");

        note?.Report("напрямую сервер не отдал или отдаёт медленно — качаю через туннель");

        long carried = session.Plan is not null ? Interlocked.Read(ref session.Plan.DownloadedBytes) : 0;
        reporter.SwitchToTunnel(carried);
        if (carried > 0 && session.Plan is not null)
            reporter.Report(carried, session.Plan.TotalSize, force: true);
        else
            progress?.Report(0);

        var (_, tunnelSha, _) = await TryPhaseAsync(
            release,
            destination,
            proxy: tunnel,
            tunnelProvider: null,
            reporter,
            session,
            cancellationToken).ConfigureAwait(false);

        session.ResetFile();
        var tunnelMismatch = ValidateDownloadedFile(destination, tunnelSha, release);
        if (tunnelMismatch is not null)
        {
            TryDeleteQuietly(destination);
            throw new InvalidOperationException(tunnelMismatch);
        }

        return tunnelSha;
    }

    private static string? ValidateDownloadedFile(string destination, string actualSha, ReleaseInfo release)
    {
        if (release.ArchiveSize > 0)
        {
            long actual = File.Exists(destination) ? new FileInfo(destination).Length : 0;
            if (actual != release.ArchiveSize)
                return $"Скачано {actual} Б вместо обещанных {release.ArchiveSize} Б — закачка оборвалась.";
        }

        if (release.ArchiveSha256 is { } expected
            && !string.Equals(actualSha, expected, StringComparison.OrdinalIgnoreCase))
        {
            return "Скачанный архив не совпал с отпечатком выпуска на GitHub (SHA-256): он испорчен в дороге или подменён. Обновление отменено.";
        }

        return null;
    }

    private static async Task<(bool Completed, string Sha256, IWebProxy? FallbackTunnel)> TryPhaseAsync(
        ReleaseInfo release,
        string destination,
        IWebProxy? proxy,
        Func<IWebProxy?>? tunnelProvider,
        ProgressReporter reporter,
        DownloadSession session,
        CancellationToken cancellationToken)
    {
        bool canFallback = proxy is null && tunnelProvider is not null;

        using var http = CreateHttpClient(proxy);
        using var phaseCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        long singlePhaseBytes = 0;

        long CurrentBytes() => session.Plan is { } active
            ? Interlocked.Read(ref active.DownloadedBytes)
            : Interlocked.Read(ref singlePhaseBytes);

        using var watchdog = canFallback
            ? new RollingSlowWatchdog(CurrentBytes, tunnelProvider!, phaseCts, SlowWindow, SlowBytesPerSecond)
            : null;

        try
        {
            var originalUri = new Uri(release.ArchiveUrl);

            if (ShouldUseSingleStream(originalUri))
            {
                session.ResetFile();

                var singleSha = await DownloadSingleWithResumeAsync(
                    http,
                    originalUri,
                    originalUri,
                    destination,
                    release.ArchiveSize,
                    supportsRange: true,
                    reporter,
                    bytes => Interlocked.Exchange(ref singlePhaseBytes, bytes),
                    () => canFallback && UpdateCheck.SafeResolveTunnel(tunnelProvider) is not null,
                    phaseCts.Token).ConfigureAwait(false);

                return (true, singleSha, null);
            }

            // Пробный запрос Range: bytes=0-0 сразу проверяет реальную поддержку 206,
            // отдаёт точный общий размер и конечный адрес после редиректа (например release-assets).
            using var probeResponse = await SendWithStallTimeoutAsync(
                http,
                () => CreateGetRequest(originalUri, rangeFrom: 0, rangeTo: 0),
                phaseCts.Token).ConfigureAwait(false);

            if (probeResponse.StatusCode == HttpStatusCode.PartialContent)
            {
                var contentRange = probeResponse.Content.Headers.ContentRange;
                long total = contentRange?.Length ?? release.ArchiveSize;
                var effectiveUri = probeResponse.RequestMessage?.RequestUri ?? originalUri;
                EnsureNoHttpsDowngrade(originalUri, effectiveUri);
                EnsureArchiveSizeWithinLimit(total);
                var etag = probeResponse.Headers.ETag?.Tag;

                if (total >= ParallelMinSize && ParallelConnections > 1)
                {
                    // Если переключились с прямой сети на туннель и файл на сервере тот же —
                    // докачиваем только незавершённые чанки поверх того же файла.
                    bool canReuse = session.Plan is not null
                        && session.Handle is not null
                        && session.Plan.TotalSize == total
                        && (session.Plan.ETag is null || etag is null || string.Equals(session.Plan.ETag, etag, StringComparison.Ordinal));

                    if (!canReuse)
                    {
                        session.ResetFile();
                        session.Plan = new ChunkedPlan(total, etag, ChunkSize, ParallelConnections);
                        session.Handle = File.OpenHandle(
                            destination,
                            FileMode.Create,
                            FileAccess.ReadWrite,
                            FileShare.Read,
                            FileOptions.Asynchronous | FileOptions.RandomAccess);
                        RandomAccess.SetLength(session.Handle, total);
                    }
                    else
                    {
                        foreach (var chunk in session.Plan!.Chunks)
                            chunk.Attempts = 0;
                    }

                    try
                    {
                        await DownloadChunkedAsync(
                            http,
                            originalUri,
                            effectiveUri,
                            session.Plan!,
                            session.Handle!,
                            reporter,
                            phaseCts.Token).ConfigureAwait(false);

                        reporter.Report(total, total, force: true);
                        var sha = await ComputeSha256Async(session.Handle!, total, cancellationToken).ConfigureAwait(false);
                        return (true, sha, null);
                    }
                    catch (RangeNotSupportedException)
                    {
                        // Редкий прокси вернул 200 вместо 206 на одном из чанков — откатываемся на один поток.
                        session.ResetFile();
                    }
                }

                // Небольшой файл или один поток: качаем одним потоком с поддержкой докачки по Range.
                session.ResetFile();

                var singleSha = await DownloadSingleWithResumeAsync(
                    http,
                    originalUri,
                    effectiveUri,
                    destination,
                    total,
                    supportsRange: true,
                    reporter,
                    bytes => Interlocked.Exchange(ref singlePhaseBytes, bytes),
                    () => canFallback && UpdateCheck.SafeResolveTunnel(tunnelProvider) is not null,
                    phaseCts.Token).ConfigureAwait(false);

                return (true, singleSha, null);
            }

            if (probeResponse.StatusCode == HttpStatusCode.OK)
            {
                // Сервер проигнорировал Range и сразу отдал весь файл — читаем этот же ответ без лишнего запроса.
                session.ResetFile();

                long total = probeResponse.Content.Headers.ContentLength ?? release.ArchiveSize;
                var sha = await ReadWholeResponseAsync(
                    probeResponse,
                    destination,
                    total,
                    reporter,
                    bytes => Interlocked.Exchange(ref singlePhaseBytes, bytes),
                    phaseCts.Token).ConfigureAwait(false);

                return (true, sha, null);
            }

            if (probeResponse.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // Например, пустой файл или сервер не принял Range 0-0 — делаем обычный GET.
                session.ResetFile();

                var sha = await DownloadSingleWithResumeAsync(
                    http,
                    originalUri,
                    originalUri,
                    destination,
                    release.ArchiveSize,
                    supportsRange: false,
                    reporter,
                    bytes => Interlocked.Exchange(ref singlePhaseBytes, bytes),
                    () => canFallback && UpdateCheck.SafeResolveTunnel(tunnelProvider) is not null,
                    phaseCts.Token).ConfigureAwait(false);

                return (true, sha, null);
            }

            probeResponse.EnsureSuccessStatusCode();
            throw new HttpRequestException($"Неожиданный ответ сервера: {(int)probeResponse.StatusCode}.");
        }
        catch (Exception ex) when (canFallback && !cancellationToken.IsCancellationRequested
            && (ex is OperationCanceledException or IOException or HttpRequestException or TimeoutException))
        {
            var fallback = watchdog?.ResolvedTunnel ?? UpdateCheck.SafeResolveTunnel(tunnelProvider);
            if (fallback is not null)
                return (false, string.Empty, fallback);

            // Туннеля нет — пробрасываем понятную причину сбоя прямой закачки.
            if (ex is TimeoutException)
                throw new TimeoutException("Загрузка прервалась: сервер перестал отдавать данные.", ex);

            throw;
        }
        catch (TimeoutException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Загрузка прервалась: сервер перестал отдавать данные.", ex);
        }
    }

    private static async Task DownloadChunkedAsync(
        HttpClient http,
        Uri originalUri,
        Uri initialEffectiveUri,
        ChunkedPlan plan,
        SafeFileHandle handle,
        ProgressReporter reporter,
        CancellationToken phaseToken)
    {
        var queue = new ConcurrentQueue<ChunkState>();
        foreach (var chunk in plan.Chunks)
        {
            if (!chunk.Done)
                queue.Enqueue(chunk);
        }

        if (queue.IsEmpty)
            return;

        Uri sharedUri = initialEffectiveUri;
        object uriLock = new();
        int workerCount = Math.Min(Math.Max(1, ParallelConnections), queue.Count);
        int maxRetries = Math.Max(0, MaxRetries);

        using var workersCts = CancellationTokenSource.CreateLinkedTokenSource(phaseToken);
        var workersToken = workersCts.Token;

        async Task WorkerAsync()
        {
            var buffer = new byte[ReadBufferSize];

            while (queue.TryDequeue(out var chunk))
            {
                while (!chunk.Done)
                {
                    workersToken.ThrowIfCancellationRequested();
                    Uri targetUri;
                    lock (uriLock)
                        targetUri = sharedUri;

                    try
                    {
                        using var response = await SendWithStallTimeoutAsync(
                            http,
                            () => CreateGetRequest(targetUri, chunk.Current, chunk.End),
                            workersToken).ConfigureAwait(false);

                        // У временных ссылок GitHub (Azure Blob SAS/JWT) может истечь токен — обновляем через исходный URL.
                        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone
                            && !Uri.Equals(targetUri, originalUri))
                        {
                            using var refreshed = await SendWithStallTimeoutAsync(
                                http,
                                () => CreateGetRequest(originalUri, chunk.Current, chunk.End),
                                workersToken).ConfigureAwait(false);

                            if (refreshed.StatusCode == HttpStatusCode.PartialContent && refreshed.RequestMessage?.RequestUri is { } freshUri)
                            {
                                lock (uriLock)
                                    sharedUri = freshUri;
                            }

                            await ConsumeChunkResponseAsync(refreshed, chunk, plan, handle, buffer, reporter, workersToken).ConfigureAwait(false);
                            continue;
                        }

                        await ConsumeChunkResponseAsync(response, chunk, plan, handle, buffer, reporter, workersToken).ConfigureAwait(false);
                    }
                    catch (RangeNotSupportedException)
                    {
                        workersCts.Cancel();
                        throw;
                    }
                    catch (OperationCanceledException) when (phaseToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException)
                    {
                        chunk.Attempts++;
                        if (chunk.Attempts > maxRetries)
                        {
                            // Гасим остальных воркеров сразу, чтобы без задержки уйти в туннель или вернуть ошибку.
                            workersCts.Cancel();
                            throw;
                        }

                        // Короткая пауза перед докачкой того же чанка с нового смещения.
                        int delayMs = Math.Min(1500, 250 * chunk.Attempts);
                        await Task.Delay(delayMs, workersToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Неповторяемая ошибка (например, отклонённый редирект или превышение лимита):
                        // сразу останавливаем остальных воркеров.
                        workersCts.Cancel();
                        throw;
                    }
                }
            }
        }

        var workers = new Task[workerCount];
        for (int i = 0; i < workerCount; i++)
            workers[i] = Task.Run(WorkerAsync, workersToken);

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch
        {
            workersCts.Cancel();
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch
            {
                // Гарантируем, что все воркеры закончили работу с handle до его закрытия.
            }

            // Если один из воркеров получил 200 вместо 206, а другой раньше упал с IOException,
            // Task.WhenAll пробрасывает только первое исключение — поднимаем RangeNotSupportedException явно.
            if (workers.Any(t => t.Exception?.InnerExceptions.Any(e => e is RangeNotSupportedException) == true))
                throw new RangeNotSupportedException();

            // Если первый по индексу воркер получил TaskCanceledException от workersCts.Cancel(),
            // а другой воркер упал с реальной сетевой ошибкой (и внешняя фаза не отменялась),
            // пробрасываем первопричину вместо ложной отмены.
            if (!phaseToken.IsCancellationRequested)
            {
                var rootCause = workers
                    .SelectMany(t => t.Exception?.InnerExceptions ?? Enumerable.Empty<Exception>())
                    .FirstOrDefault(e => e is not OperationCanceledException);

                if (rootCause is not null)
                    ExceptionDispatchInfo.Capture(rootCause).Throw();
            }

            throw;
        }
    }

    private static async Task ConsumeChunkResponseAsync(
        HttpResponseMessage response,
        ChunkState chunk,
        ChunkedPlan plan,
        SafeFileHandle handle,
        byte[] buffer,
        ProgressReporter reporter,
        CancellationToken workersToken)
    {
        if (response.StatusCode == HttpStatusCode.OK)
            throw new RangeNotSupportedException();

        if (response.StatusCode != HttpStatusCode.PartialContent)
            response.EnsureSuccessStatusCode();

        var range = response.Content.Headers.ContentRange;
        if (range is not { HasRange: true } || range.From != chunk.Current)
            throw new IOException($"Сервер вернул фрагмент со смещения {range?.From} вместо {chunk.Current}.");

        if (range.HasLength && range.Length != plan.TotalSize)
            throw new IOException($"Размер файла на сервере изменился во время загрузки ({range.Length} вместо {plan.TotalSize}).");

        await using var stream = await response.Content.ReadAsStreamAsync(workersToken).ConfigureAwait(false);

        while (!chunk.Done)
        {
            int read = await ReadWithStallTimeoutAsync(stream, buffer, workersToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (!chunk.Done)
                    throw new IOException("Соединение закрылось до конца фрагмента.");

                break;
            }

            long remaining = chunk.End - chunk.Current + 1;
            int toWrite = (int)Math.Min(read, remaining);

            await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, toWrite), chunk.Current, workersToken).ConfigureAwait(false);
            chunk.Current += toWrite;

            long totalNow = Interlocked.Add(ref plan.DownloadedBytes, toWrite);
            reporter.Report(totalNow, plan.TotalSize);
        }
    }

    private static async Task<string> DownloadSingleWithResumeAsync(
        HttpClient http,
        Uri originalUri,
        Uri effectiveUri,
        string destination,
        long expectedTotal,
        bool supportsRange,
        ProgressReporter reporter,
        Action<long> onBytes,
        Func<bool> hasTunnelFallback,
        CancellationToken phaseToken)
    {
        using var handle = File.OpenHandle(
            destination,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.Read,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        long written = 0;
        long total = expectedTotal;
        int attempts = 0;
        int maxRetries = Math.Max(0, MaxRetries);
        var buffer = new byte[ReadBufferSize];
        Uri targetUri = effectiveUri;

        while (true)
        {
            phaseToken.ThrowIfCancellationRequested();

            try
            {
                long? from = supportsRange && written > 0 ? written : null;
                using var response = await SendWithStallTimeoutAsync(
                    http,
                    () => CreateGetRequest(targetUri, from, rangeTo: null),
                    phaseToken).ConfigureAwait(false);

                if (from is not null && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone
                    && !Uri.Equals(targetUri, originalUri))
                {
                    targetUri = originalUri;
                    continue;
                }

                EnsureNoHttpsDowngrade(originalUri, response.RequestMessage?.RequestUri ?? targetUri);

                if (from is not null && response.StatusCode == HttpStatusCode.OK)
                {
                    // Сервер не поддержал докачку — начинаем с нуля.
                    written = 0;
                    onBytes(0);
                    RandomAccess.SetLength(handle, 0);
                    supportsRange = false;
                }
                else if (from is not null && response.StatusCode != HttpStatusCode.PartialContent)
                {
                    response.EnsureSuccessStatusCode();
                }
                else
                {
                    response.EnsureSuccessStatusCode();
                }

                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var cr = response.Content.Headers.ContentRange;
                    if (cr is not { HasRange: true } || cr.From != written)
                        throw new IOException($"Сервер вернул фрагмент со смещения {cr?.From} вместо {written}.");

                    if (cr is { HasLength: true })
                    {
                        if (total > 0 && cr.Length!.Value != total)
                            throw new IOException($"Размер файла на сервере изменился во время загрузки ({cr.Length} вместо {total}).");

                        total = cr.Length!.Value;
                    }
                }
                else if (response.StatusCode == HttpStatusCode.OK
                    && response.Content.Headers.ContentLength is { } cl)
                {
                    total = cl;
                }

                EnsureArchiveSizeWithinLimit(total);

                await using var stream = await response.Content.ReadAsStreamAsync(phaseToken).ConfigureAwait(false);

                while (true)
                {
                    int read = await ReadWithStallTimeoutAsync(stream, buffer, phaseToken).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    if (written + read > MaxArchiveBytes)
                        throw new InvalidOperationException("Размер скачиваемого архива превышает допустимый предел.");

                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), written, phaseToken).ConfigureAwait(false);
                    written += read;
                    onBytes(written);
                    reporter.Report(written, total);
                }

                if (total > 0 && written < total)
                    throw new IOException($"Скачано {written} Б из {total} Б — соединение оборвалось.");

                break;
            }
            catch (OperationCanceledException) when (phaseToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException)
            {
                attempts++;
                if (hasTunnelFallback() || attempts > maxRetries || (!supportsRange && written > 0 && attempts > 1))
                    throw;

                if (!supportsRange)
                {
                    written = 0;
                    onBytes(0);
                    RandomAccess.SetLength(handle, 0);
                }

                await Task.Delay(Math.Min(1500, 250 * attempts), phaseToken).ConfigureAwait(false);
            }
        }

        if (total > 0)
            reporter.Report(written, total, force: true);

        return await ComputeSha256Async(handle, written, phaseToken).ConfigureAwait(false);
    }

    private static async Task<string> ReadWholeResponseAsync(
        HttpResponseMessage response,
        string destination,
        long total,
        ProgressReporter reporter,
        Action<long> onBytes,
        CancellationToken phaseToken)
    {
        EnsureArchiveSizeWithinLimit(total);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var source = await response.Content.ReadAsStreamAsync(phaseToken).ConfigureAwait(false);
        await using var target = File.Create(destination);

        var buffer = new byte[ReadBufferSize];
        long written = 0;

        while (true)
        {
            int read = await ReadWithStallTimeoutAsync(source, buffer, phaseToken).ConfigureAwait(false);
            if (read == 0)
                break;

            if (written + read > MaxArchiveBytes)
                throw new InvalidOperationException("Размер скачиваемого архива превышает допустимый предел.");

            hasher.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), phaseToken).ConfigureAwait(false);
            written += read;
            onBytes(written);
            reporter.Report(written, total);
        }

        if (total > 0 && written < total)
            throw new IOException($"Скачано {written} Б из {total} Б — соединение оборвалось.");

        if (total > 0)
            reporter.Report(written, total, force: true);

        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private const int MaxRedirects = 8;

    private static async Task<HttpResponseMessage> SendWithStallTimeoutAsync(
        HttpClient http,
        Func<HttpRequestMessage> buildRequest,
        CancellationToken outerToken)
    {
        HttpRequestMessage? firstRequest = buildRequest();
        var initialUri = firstRequest.RequestUri ?? throw new InvalidOperationException("Запрос обновления без адреса.");
        var range = firstRequest.Headers.Range;
        var currentUri = initialUri;

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = hop == 0 ? firstRequest! : CreateGetRequest(currentUri, rangeFrom: null, rangeTo: null);
            firstRequest = null;
            if (hop > 0 && range is not null)
                request.Headers.Range = range;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
            timeoutCts.CancelAfter(ReadStallTimeout);

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
            {
                throw new TimeoutException("Сервер не ответил вовремя.");
            }

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                && response.Headers.Location is { } location)
            {
                if (hop == MaxRedirects)
                {
                    response.Dispose();
                    throw new HttpRequestException("Слишком много перенаправлений при загрузке обновления.");
                }

                Uri? next = location.IsAbsoluteUri
                    ? location
                    : Uri.TryCreate(currentUri, location, out var resolved) ? resolved : null;

                response.Dispose();

                if (next is null
                    || (!string.Equals(next.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(next.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException("Некорректное перенаправление при загрузке обновления.");
                }

                EnsureNoHttpsDowngrade(initialUri, next);
                EnsureNoHttpsDowngrade(currentUri, next);
                EnsureSafeRedirectHost(initialUri, next);
                currentUri = next;
                continue;
            }

            EnsureNoHttpsDowngrade(initialUri, response.RequestMessage?.RequestUri ?? currentUri);
            return response;
        }

        throw new HttpRequestException("Слишком много перенаправлений при загрузке обновления.");
    }

    /// <summary>Запрещает внешнему адресу обновления перенаправлять запрос на localhost или частные IP (SSRF).</summary>
    internal static void EnsureSafeRedirectHost(Uri initialUri, Uri nextUri)
    {
        if (initialUri.IsLoopback)
            return;

        if (!IsPublicRedirectHost(nextUri))
            throw new InvalidOperationException("Перенаправление загрузки обновления на локальный или частный адрес отклонено.");
    }

    internal static bool IsPublicRedirectHost(Uri uri)
    {
        var host = uri.IdnHost;
        if (string.IsNullOrWhiteSpace(host))
            return false;

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
            return !IsLocalOrPrivateAddress(ip);

        return true;
    }

    internal static bool IsLocalOrPrivateAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return true;

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] is 0 or 10 or 127
                || (b[0] == 100 && (b[1] & 0xC0) == 64)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || b[0] >= 224;
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (b[0] & 0xFE) == 0xFC;
        }

        return true;
    }

    /// <summary>Верхний предел размера скачиваемого архива обновления (защита от подменённого Content-Range / OOM).</summary>
    private const long MaxArchiveBytes = 512L * 1024 * 1024;

    private static void EnsureArchiveSizeWithinLimit(long total)
    {
        if (total > MaxArchiveBytes)
            throw new InvalidOperationException("Размер архива обновления превышает допустимый предел.");
    }

    private static void EnsureNoHttpsDowngrade(Uri originalUri, Uri effectiveUri)
    {
        if (string.Equals(originalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(effectiveUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Перенаправление загрузки обновления на небезопасный HTTP отклонено.");
        }
    }

    private static async Task<int> ReadWithStallTimeoutAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken outerToken)
    {
        // Новый связанный CTS на каждое чтение исключает гонку повторного использования:
        // сработавший сразу после ReadAsync таймер не портит следующее чтение.
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        stallCts.CancelAfter(ReadStallTimeout);
        try
        {
            return await stream.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
        {
            throw new TimeoutException("Соединение перестало отдавать данные.");
        }
    }

    /// <summary>
    /// Считает SHA-256 по уже открытому дескриптору файла — до его закрытия,
    /// пока антивирус не успел заблокировать свежий архив на проверку.
    /// </summary>
    private static async Task<string> ComputeSha256Async(SafeFileHandle handle, long length, CancellationToken cancellationToken)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[HashBufferSize];
        long offset = 0;

        while (offset < length)
        {
            int toRead = (int)Math.Min(buffer.Length, length - offset);
            int read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, toRead), offset, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;

            hasher.AppendData(buffer, 0, read);
            offset += read;
        }

        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static HttpRequestMessage CreateGetRequest(Uri uri, long? rangeFrom, long? rangeTo)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri)
        {
            // HTTP/1.1 гарантирует отдельные TCP-соединения для параллельных потоков:
            // HTTP/2 сложил бы их в одно соединение и не помог бы против шейпера на сокет.
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        if (rangeFrom is not null)
            request.Headers.Range = new RangeHeaderValue(rangeFrom, rangeTo);

        return request;
    }

    private static HttpClient CreateHttpClient(IWebProxy? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            AllowAutoRedirect = false,
            MaxConnectionsPerServer = Math.Max(4, ParallelConnections + 2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.None,
        };

        var http = new HttpClient(handler, disposeHandler: true)
        {
            // Таймауты контролируются точечно на каждый запрос и каждое чтение (ReadStallTimeout),
            // а не общим Timeout на заголовки.
            Timeout = Timeout.InfiniteTimeSpan,
        };

        http.DefaultRequestHeaders.Add("User-Agent", "NetZapret");
        return http;
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
        }
    }
}

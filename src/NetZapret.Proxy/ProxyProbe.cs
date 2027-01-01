using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using NetZapret.Subscriptions;
using NetZapret.Core;

namespace NetZapret.Proxy;

public sealed record ProbeOptions
{
    /// <summary>
    /// Предпочтительный локальный порт для инбаунда пробника; <c>0</c> — свободный порт от ОС.
    /// </summary>
    /// <remarks>
    /// До 22.12.2026 (отчёт NZ-F03E89) использовался фиксированный диапазон 21080..21088,
    /// из-за чего два наложившихся замера попадали на чужие процессы <c>sing-box</c> и падали
    /// с <c>socks5: authentication failed</c>. При <c>0</c> (и при занятости указанного порта)
    /// каждая проба получает свободный порт от ОС через <see cref="ProbePortPool"/>.
    /// </remarks>
    public int ListenPort { get; init; }

    /// <summary>
    /// Сколько ждать, пока поднимется движок проверки.
    /// </summary>
    /// <remarks>
    /// Поднимается он за доли секунды: ни TUN, ни маршрутов, ни правил —
    /// один инбаунд и один исходящий. Восемь секунд были запасом на случай
    /// занятого диска, но платил за этот запас каждый мёртвый сервер.
    /// </remarks>
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Сколько ждать ответа по одному адресу проверки связности.
    /// </summary>
    /// <remarks>
    /// Адреса нарочно лёгкие и отдают пустой ответ. Сервер, которому нужно
    /// больше трёх секунд на такой запрос, для работы всё равно непригоден:
    /// это не медленный сервер, а недоступный.
    /// </remarks>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Общий бюджет времени на один сервер — потолок проверки.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Обязателен: без него мёртвый сервер съедает таймаут за каждый адрес
    /// подряд, и проверка занимает минуты вместо десятков секунд.
    /// </para>
    /// <para>
    /// Было четырнадцать секунд. На подписке в три десятка серверов, где
    /// половина молчит, это минута с лишним ожидания — и всё это время окно
    /// выглядело зависшим. Восьми хватает: запуск движка плюс два адреса
    /// подряд по три секунды.
    /// </para>
    /// </remarks>
    public TimeSpan TotalTimeout { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Сколько серверов проверять одновременно.
    /// </summary>
    /// <remarks>
    /// Каждая проверка поднимает свой процесс sing-box на своём порту,
    /// так что они независимы. Ограничение нужно, чтобы не поднимать
    /// полтора десятка движков разом. Восемь — компромисс: тридцать четыре
    /// сервера укладываются в полминуты даже когда молчат все.
    /// </remarks>
    public int Parallelism { get; init; } = 8;

    /// <summary>Каталог для конфигов и логов пробника.</summary>
    public string WorkDirectory { get; init; } = AppPaths.RuntimePath("probe");

    /// <summary>
    /// Оставлять временные файлы после проверки.
    /// </summary>
    /// <remarks>
    /// По умолчанию конфиги удаляются: они одноразовые и содержат UUID
    /// и пароли открытым текстом, а копятся по одному на каждый сервер.
    /// Логи неудачных попыток сохраняются — по ним разбирают причину.
    /// Флаг нужен только при отладке самого пробника.
    /// </remarks>
    public bool KeepArtifacts { get; init; }

    public string LogLevel { get; init; } = "debug";

    /// <summary>
    /// Адреса, по которым определяется, идёт ли через сервер трафик.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отдельно от определения внешнего IP, и это принципиально. Раньше
    /// признаком работоспособности был полученный внешний адрес, а когда
    /// провайдер перекрыл службы его определения, проверка стала показывать
    /// ноль рабочих серверов из четырнадцати — при полностью живом VPN.
    /// Замер это подтвердил: через каждый сервер <c>generate_204</c>
    /// отвечает за 63–568 мс, а ipify не доходит ни через один.
    /// </para>
    /// <para>
    /// Здесь нарочно лёгкие и общеизвестные адреса, отдающие пустой ответ:
    /// вопрос «доходит ли трафик» не должен зависеть от живости стороннего
    /// сервиса. Их несколько, чтобы отказ одного не выглядел отказом сервера.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> ConnectivityUrls { get; init; } =
    [
        Ping.Cloudflare,
        Ping.Google,
        Ping.Microsoft,
    ];

    /// <summary>Фрагментация рукопожатия с сервером — та же, что в конфиге туннеля.</summary>
    public TlsFragment Fragment { get; init; }

    /// <summary>Принудительный постквантовый REALITY (<c>support_x25519mlkem768</c>) — для всех серверов REALITY.</summary>
    public bool RealityMlkem { get; init; }

    /// <summary>
    /// Автовыбор постквантового REALITY по каждому серверу (<see cref="AppSettings.RealityMlkemAuto"/>):
    /// при отказе REALITY на коротком приветствии повторять пробу с <c>support_x25519mlkem768: true</c>.
    /// </summary>
    public bool RealityMlkemAuto { get; init; } = true;

    /// <summary>Теги серверов REALITY, для которых автоподбор уже запомнил необходимость ML-KEM.</summary>
    public IReadOnlySet<string>? KnownRealityMlkem { get; init; }

    /// <summary>
    /// После успешного пинга определять двухбуквенный код страны выхода через
    /// <c>cloudflare.com/cdn-cgi/trace</c> по тому же временному прокси (без сохранения IP).
    /// </summary>
    public bool DetectCountry { get; init; }

    /// <summary>
    /// После успешного пинга делать лёгкий замер скорости скачивания (по умолчанию 512 КБ)
    /// через тот же временный прокси.
    /// </summary>
    public bool MeasureSpeed { get; init; }

    /// <summary>Сколько байт скачать для лёгкого замера скорости (ограничено 64 КБ .. 2 МБ).</summary>
    public int SpeedTestBytes { get; init; } = 524_288;

    /// <summary>
    /// Обязательная проверка передачи реального объёма данных (в байтах, <c>0</c> — выключена).
    /// Когда задано (например, 131 072 или 262 144 Б), сервер с обрывом/заморозкой ТСПУ на 16–32 КБ
    /// признаётся нерабочим (<see cref="ProbeResult.Success"/> = <c>false</c>), а для выживших сразу
    /// заполняется <see cref="ProbeResult.DownloadMbps"/> без повторного запуска <c>sing-box</c>.
    /// </summary>
    public int VerifyPayloadBytes { get; init; }

    /// <summary>
    /// В пакетном режиме (<see cref="ProxyProbe.RunManyBatchAsync"/>) заранее отсеивать мёртвые
    /// TCP-порты быстрым параллельным <c>TcpClient.ConnectAsync</c> (UDP-протоколы не трогает).
    /// </summary>
    public bool TcpPrecheck { get; init; }

    /// <summary>Таймаут быстрого TCP-предфильтра в миллисекундах (400..4000).</summary>
    public int TcpPrecheckTimeoutMs { get; init; } = 1200;

    /// <summary>Сколько серверов объединять в один временный процесс <c>sing-box</c> в пакетном режиме (10..120).</summary>
    public int BatchSize { get; init; } = 80;
}

public sealed record ProbeResult
{
    public required string ServerTag { get; init; }
    public required bool Success { get; init; }

    /// <summary>
    /// Время отклика через сервер — по нему и сортируют.
    /// </summary>
    /// <remarks>
    /// Отдельно от <see cref="Elapsed"/>: тот включает запуск sing-box,
    /// то есть больше говорит о нашей машине, чем о сервере. Сравнивать
    /// серверы по нему нельзя.
    /// </remarks>
    public TimeSpan? Latency { get; init; }

    public TimeSpan Elapsed { get; init; }
    public string? Error { get; init; }
    public string? LogPath { get; init; }

    /// <summary>Последние строки лога sing-box — если пробник упал, причина обычно здесь.</summary>
    public IReadOnlyList<string> LogTail { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Для удачной проверки сервера REALITY — с каким режимом <c>support_x25519mlkem768</c>
    /// он ответил; <c>null</c> — не REALITY или проверка не прошла.
    /// </summary>
    public bool? RealityMlkemUsed { get; init; }

    /// <summary>Двухбуквенный ISO-код страны выхода (если включено <see cref="ProbeOptions.DetectCountry"/>).</summary>
    public string? CountryCode { get; init; }

    /// <summary>Оценка скорости скачивания в Мбит/с (если включено <see cref="ProbeOptions.MeasureSpeed"/>).</summary>
    public double? DownloadMbps { get; init; }
}

/// <summary>
/// Проверяет, что через сервер действительно идёт трафик.
/// </summary>
/// <remarks>
/// Проверка функциональная, а не «порт слушает»: sing-box поднимает инбаунд
/// раньше, чем выясняет, что до сервера не достучаться. Единственный надёжный
/// признак — HTTP-запрос, ушедший через прокси и вернувший чужой внешний адрес.
/// </remarks>
public sealed class ProxyProbe
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
    private static readonly Regex BatchOutboundIndexPattern = new(
        @"\boutbounds\[(\d+)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));
    private readonly string _singBoxPath;
    private readonly SingBoxConfigCompiler _compiler = new();

    public ProxyProbe(string singBoxPath)
    {
        _singBoxPath = singBoxPath;
    }

    /// <summary>
    /// Какой порт достанется проверке под этим номером.
    /// </summary>
    /// <remarks>
    /// Вход глубокой проверки обходится стороной, и это исправление, а не
    /// предосторожность. Порты раздавались подряд от 21080, то есть
    /// одиннадцатому серверу списка доставался 21090 — тот самый, на котором
    /// висит вход работающего движка. Занять его не выходило, проба падала
    /// на старте, и сервер объявлялся мёртвым. Каждый прогон, всегда на одном
    /// и том же месте списка, и только при поднятом туннеле — то есть ровно
    /// тогда, когда в результат и смотрят.
    /// </remarks>
    internal static int PortForTesting(int first, int index)
    {
        int port = first + index;

        return port >= SingBoxOptions.DefaultHealthPort ? port + 1 : port;
    }

    /// <summary>
    /// Проверяет несколько серверов одновременно.
    /// </summary>
    /// <param name="onResult">Вызывается по мере готовности каждого результата.</param>
    public Task<IReadOnlyList<ProbeResult>> RunManyAsync(
        IReadOnlyList<ProxyServer> servers,
        ProbeOptions options,
        Action<ProbeResult>? onResult,
        CancellationToken cancellationToken) =>
        RunManyAsync(servers, options, onResult, cancellationToken, cleanWorkDirectory: true);

    internal async Task<IReadOnlyList<ProbeResult>> RunManyAsync(
        IReadOnlyList<ProxyServer> servers,
        ProbeOptions options,
        Action<ProbeResult>? onResult,
        CancellationToken cancellationToken,
        bool cleanWorkDirectory)
    {
        if (cleanWorkDirectory && !options.KeepArtifacts)
            await Task.Run(() => CleanWorkDirectory(options.WorkDirectory), CancellationToken.None).ConfigureAwait(false);

        var results = new List<ProbeResult>();
        var sync = new object();

        using var limit = new SemaphoreSlim(Math.Max(1, options.Parallelism));

        var tasks = servers.Select(async (server, index) =>
        {
            await limit.WaitAsync(cancellationToken).ConfigureAwait(false);

            ProbeResult result;

            try
            {
                // Если задан явный базовый порт — разводим параллельные пробы по слотам;
                // при 0 (по умолчанию) каждая проба выделит свободный порт у ОС в RunOnceAsync.
                var own = options.ListenPort > 0
                    ? options with { ListenPort = PortForTesting(options.ListenPort, index) }
                    : options;
                result = await RunAsync(server, own, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Один сервер не вправе оборвать проверку остальных. Любая
                // его беда — это его отрицательный результат, а не отказ
                // всей проверки: иначе отчёт молча недосчитывается серверов,
                // и понять, каких именно, уже нельзя.
                result = new ProbeResult
                {
                    ServerTag = server.Tag,
                    Success = false,
                    Error = ex.GetBaseException().Message,
                };
            }
            finally
            {
                limit.Release();
            }

            lock (sync)
            {
                results.Add(result);
                onResult?.Invoke(result);
            }
        });

        // Дожидаемся всех, не пробрасывая исключение: тело задачи уже
        // превращает любую беду в отрицательный результат, а наружу отсюда
        // может выйти разве что отмена пользователем. Пробросить её значило бы
        // потерять то, что успели измерить, и уничтожить семафор под теми,
        // кто ещё не вернулся.
        await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        return results;
    }

    /// <summary>
    /// Быстрая пакетная проверка большого списка серверов (десятки и сотни кандидатов):
    /// при <see cref="ProbeOptions.TcpPrecheck"/> сперва отсеивает мёртвые TCP-порты за секунды,
    /// затем валидирует пачку через <c>sing-box check</c> и проверяет до <see cref="ProbeOptions.BatchSize"/>
    /// серверов внутри <b>одного</b> временного процесса <c>sing-box</c> (разводка по <c>auth_user</c>
    /// на одном SOCKS5-порту). Для серверов REALITY, не ответивших без ML-KEM, при включённом
    /// <see cref="ProbeOptions.RealityMlkemAuto"/> делается второй пакетный проход с ML-KEM.
    /// </summary>
    /// <remarks>
    /// Гарантирует ровно один вызов <paramref name="onResult"/> на каждый переданный сервер
    /// (если проверка не отменена извне). Конечные точки (<c>WireGuard</c>) проверяются штатной
    /// одиночной пробой <see cref="RunManyAsync"/>.
    /// </remarks>
    public async Task<IReadOnlyList<ProbeResult>> RunManyBatchAsync(
        IReadOnlyList<ProxyServer> servers,
        ProbeOptions options,
        Action<ProbeResult>? onResult,
        CancellationToken cancellationToken)
    {
        if (servers.Count == 0)
            return [];

        Directory.CreateDirectory(options.WorkDirectory);
        if (!options.KeepArtifacts)
            await Task.Run(() => CleanWorkDirectory(options.WorkDirectory), CancellationToken.None).ConfigureAwait(false);

        var results = new List<ProbeResult>(servers.Count);
        var sync = new object();

        void Emit(ProbeResult result)
        {
            lock (sync)
                results.Add(result);
            try { onResult?.Invoke(result); } catch { }
        }

        var endpoints = servers.Where(s => s.IsEndpoint).ToList();
        var outbounds = servers.Where(s => !s.IsEndpoint).ToList();

        if (endpoints.Count > 0)
        {
            await RunManyAsync(endpoints, options, Emit, cancellationToken, cleanWorkDirectory: false)
                .ConfigureAwait(false);
        }

        if (outbounds.Count == 0)
            return results;

        // Фаза 1: параллельное предварительное разрешение DNS (через DoH мимо TUN) + опциональный TCP-предфильтр.
        var prechecked = new List<(ProxyServer Server, string? ResolvedAddress, long TcpRttMs)>(outbounds.Count);
        int preTimeoutMs = Math.Clamp(options.TcpPrecheckTimeoutMs, 400, 4000);
        var preTimeout = TimeSpan.FromMilliseconds(preTimeoutMs);

        using (var preGate = new SemaphoreSlim(64))
        {
            var preTasks = outbounds.Select(async server =>
            {
                await preGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var sw = Stopwatch.StartNew();
                    string? resolved = IPAddress.TryParse(server.Host, out _)
                        ? server.Host
                        : await EphemeralSingBoxProxy.ResolveServerAddressAsync(server.Host, preTimeout, cancellationToken)
                            .ConfigureAwait(false);

                    if (options.TcpPrecheck && IsTcpBasedServer(server))
                    {
                        var connectHost = resolved ?? server.Host;
                        var tcpSw = Stopwatch.StartNew();
                        bool open = await TcpConnectCheckAsync(connectHost, server.Port, preTimeout, cancellationToken)
                            .ConfigureAwait(false);
                        tcpSw.Stop();

                        if (!open)
                        {
                            sw.Stop();
                            Emit(Failure(server, sw.Elapsed, null, "TCP-порт не отвечает", Array.Empty<string>()));
                            return;
                        }

                        lock (prechecked)
                            prechecked.Add((server, resolved, tcpSw.ElapsedMilliseconds));
                    }
                    else
                    {
                        lock (prechecked)
                            prechecked.Add((server, resolved, 0));
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Emit(Failure(server, TimeSpan.Zero, null, ProxyLogScrubber.Scrub(ex.GetBaseException().Message), Array.Empty<string>()));
                }
                finally
                {
                    preGate.Release();
                }
            });

            await Task.WhenAll(preTasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (prechecked.Count == 0)
            return results;

        // В режиме TCP-предфильтра сначала проверяем узлы с самым быстрым TCP-откликом (UDP-протоколы идут первыми с rtt=0).
        if (options.TcpPrecheck)
            prechecked.Sort((a, b) => a.TcpRttMs.CompareTo(b.TcpRttMs));

        int batchSize = Math.Clamp(options.BatchSize, 10, 120);
        var mlkemRetryQueue = new List<(ProxyServer Server, string? ResolvedAddress)>();

        // Фаза 2: пакетный проход (1 процесс sing-box на пачку до batchSize серверов).
        for (int offset = 0; offset < prechecked.Count; offset += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = prechecked.GetRange(offset, Math.Min(batchSize, prechecked.Count - offset));
            var entries = new List<SingBoxConfigCompiler.BatchProbeEntry>(slice.Count);

            for (int i = 0; i < slice.Count; i++)
            {
                var (server, resolved, _) = slice[i];
                bool isReality = server.Security.Equals("reality", StringComparison.OrdinalIgnoreCase);
                bool initialMlkem = isReality
                    && (options.RealityMlkem
                        || server.RealityMlkemHint
                        || (options.RealityMlkemAuto && options.KnownRealityMlkem?.Contains(server.Tag) == true));

                entries.Add(new SingBoxConfigCompiler.BatchProbeEntry(
                    server,
                    OutboundTag: $"bp-{i}",
                    AuthUser: $"u{i}",
                    ResolvedAddress: resolved,
                    RealityMlkem: initialMlkem));
            }

            await ProbeBatchSliceAsync(
                entries,
                options,
                allowMlkemDefer: options.RealityMlkemAuto && !options.RealityMlkem,
                mlkemRetryQueue,
                Emit,
                cancellationToken).ConfigureAwait(false);
        }

        // Фаза 3: пакетный повтор с ML-KEM для серверов REALITY, не ответивших на короткое приветствие.
        if (mlkemRetryQueue.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            for (int offset = 0; offset < mlkemRetryQueue.Count; offset += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var slice = mlkemRetryQueue.GetRange(offset, Math.Min(batchSize, mlkemRetryQueue.Count - offset));
                var entries = new List<SingBoxConfigCompiler.BatchProbeEntry>(slice.Count);

                for (int i = 0; i < slice.Count; i++)
                {
                    var (server, resolved) = slice[i];
                    entries.Add(new SingBoxConfigCompiler.BatchProbeEntry(
                        server,
                        OutboundTag: $"pq-{i}",
                        AuthUser: $"q{i}",
                        ResolvedAddress: resolved,
                        RealityMlkem: true));
                }

                await ProbeBatchSliceAsync(
                    entries,
                    options,
                    allowMlkemDefer: false,
                    mlkemRetryQueue: null,
                    Emit,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return results;
    }

    private async Task ProbeBatchSliceAsync(
        List<SingBoxConfigCompiler.BatchProbeEntry> rawEntries,
        ProbeOptions options,
        bool allowMlkemDefer,
        List<(ProxyServer Server, string? ResolvedAddress)>? mlkemRetryQueue,
        Action<ProbeResult> emit,
        CancellationToken cancellationToken)
    {
        if (rawEntries.Count == 0)
            return;

        using var portLease = ProbePortPool.Shared.Acquire(0);
        int port = portLease.Port;
        string batchPassword = EngineKeys.Generate().Password;
        var batchId = Guid.NewGuid().ToString("N")[..8];
        var configPath = Path.Combine(options.WorkDirectory, $"batch-{batchId}-{port}.json");
        var logPath = Path.Combine(options.WorkDirectory, $"batch-{batchId}-{port}.log");

        var (validEntries, rejectedEntries) = await ValidateBatchEntriesAsync(
            rawEntries, port, batchPassword, logPath, options.Fragment, cancellationToken).ConfigureAwait(false);

        foreach (var (badServer, reason) in rejectedEntries)
            emit(Failure(badServer, TimeSpan.Zero, null, reason, Array.Empty<string>()));

        if (validEntries.Count == 0)
            return;

        var json = _compiler.CompileBatchProbeConfig(
            validEntries, port, batchPassword, logPath, logLevel: "error", fragment: options.Fragment);

        SingBoxRunner? runner = null;
        try
        {
            SingBoxConfigCompiler.WriteToFile(configPath, json);
            runner = new SingBoxRunner(_singBoxPath, configPath);

            var startupTimeout = options.StartupTimeout < TimeSpan.FromSeconds(6)
                ? TimeSpan.FromSeconds(6)
                : options.StartupTimeout;

            bool ready;
            try
            {
                ready = await runner.StartAsync(port, startupTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                ready = false;
            }

            if (!ready)
            {
                string err = runner.ExitCode is { } code
                    ? $"пакетный sing-box завершился с кодом {code}"
                    : "пакетный sing-box не поднял инбаунд вовремя";
                foreach (var entry in validEntries)
                    emit(Failure(entry.Server, TimeSpan.Zero, null, err, Array.Empty<string>()));
                return;
            }

            int maxConcurrency = Math.Clamp(options.Parallelism, 1, 32);
            using var gate = new SemaphoreSlim(maxConcurrency);

            var tasks = validEntries.Select(async entry =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                var sw = Stopwatch.StartNew();
                bool isReality = entry.Server.Security.Equals("reality", StringComparison.OrdinalIgnoreCase);

                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    budget.CancelAfter(options.TotalTimeout);

                    var creds = new EngineKeys(string.Empty, entry.AuthUser, batchPassword);
                    using var handler = new HttpClientHandler
                    {
                        Proxy = creds.Proxy(port),
                        UseProxy = true,
                        AllowAutoRedirect = true,
                    };
                    using var http = new HttpClient(handler, disposeHandler: false)
                    {
                        Timeout = Timeout.InfiniteTimeSpan,
                    };

                    var (latency, error, timedOut, fastRefusal) = await MeasureFastBatchAsync(
                        http, options.ConnectivityUrls, options.RequestTimeout, budget.Token).ConfigureAwait(false);

                    if (latency is null)
                    {
                        // В пакетном режиме на второй проход с ML-KEM отправляем только узлы REALITY,
                        // которые активно оборвали рукопожатие (fastRefusal), а не молча ушли в таймаут —
                        // иначе каждый мёртвый узел REALITY удваивает время сканирования (замер 25.12: 76 с).
                        if (allowMlkemDefer
                            && mlkemRetryQueue is not null
                            && isReality
                            && !entry.RealityMlkem
                            && fastRefusal
                            && !timedOut
                            && !cancellationToken.IsCancellationRequested)
                        {
                            lock (mlkemRetryQueue)
                                mlkemRetryQueue.Add((entry.Server, entry.ResolvedAddress));
                            return;
                        }

                        sw.Stop();
                        var reason = timedOut || (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                            ? "превышен бюджет времени"
                            : ProxyLogScrubber.Scrub(error ?? "трафик через сервер не пошёл");
                        emit(Failure(entry.Server, sw.Elapsed, null, reason, Array.Empty<string>()));
                        return;
                    }

                    string? country = options.DetectCountry
                        ? await DetectCountryAsync(http, budget.Token).ConfigureAwait(false)
                        : null;

                    double? speedMbps = null;
                    int payloadBytes = Math.Max(
                        options.VerifyPayloadBytes,
                        options.MeasureSpeed ? options.SpeedTestBytes : 0);
                    if (payloadBytes > 0)
                    {
                        speedMbps = await MeasureDownloadSpeedAsync(http, payloadBytes, budget.Token)
                            .ConfigureAwait(false);
                    }

                    sw.Stop();

                    if (options.VerifyPayloadBytes > 0 && speedMbps is null)
                    {
                        emit(Failure(
                            entry.Server,
                            sw.Elapsed,
                            null,
                            "обрыв при передаче данных (заморозка ТСПУ 16–32 КБ)",
                            Array.Empty<string>()));
                        return;
                    }

                    emit(new ProbeResult
                    {
                        ServerTag = entry.Server.Tag,
                        Success = true,
                        Latency = latency,
                        Elapsed = sw.Elapsed,
                        CountryCode = country,
                        DownloadMbps = speedMbps,
                        RealityMlkemUsed = isReality ? entry.RealityMlkem : null,
                    });
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    sw.Stop();
                    emit(Failure(entry.Server, sw.Elapsed, null, "превышен бюджет времени", Array.Empty<string>()));
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    emit(Failure(entry.Server, sw.Elapsed, null, ProxyLogScrubber.Scrub(ex.GetBaseException().Message), Array.Empty<string>()));
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            if (runner is not null)
            {
                try { await runner.StopAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false); } catch { }
                try { await runner.DisposeAsync().ConfigureAwait(false); } catch { }
            }

            if (!options.KeepArtifacts)
            {
                EphemeralSingBoxProxy.DeleteQuietly(configPath);
                EphemeralSingBoxProxy.DeleteQuietly(configPath + ".built-by");
                EphemeralSingBoxProxy.DeleteQuietly(logPath);
            }
        }
    }

    private async Task<(List<SingBoxConfigCompiler.BatchProbeEntry> Valid, List<(ProxyServer Server, string Reason)> Rejected)>
        ValidateBatchEntriesAsync(
            List<SingBoxConfigCompiler.BatchProbeEntry> entries,
            int port,
            string password,
            string logPath,
            TlsFragment fragment,
            CancellationToken cancellationToken)
    {
        var active = new List<SingBoxConfigCompiler.BatchProbeEntry>(entries);
        var rejected = new List<(ProxyServer Server, string Reason)>();

        // До 10 быстрых снятий по outbounds[N] в stderr sing-box check; если ошибка без индекса — дихотомия.
        for (int step = 0; step < 10 && active.Count > 0; step++)
        {
            var json = _compiler.CompileBatchProbeConfig(active, port, password, logPath, "error", fragment);
            var (ok, err) = await SingBoxOutboundValidator.RunSingBoxCheckAsync(_singBoxPath, json, cancellationToken)
                .ConfigureAwait(false);
            if (ok)
                return (active, rejected);

            var m = err is not null ? BatchOutboundIndexPattern.Match(err) : Match.Empty;
            if (m.Success
                && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int outIdx))
            {
                int idx = outIdx - 1; // outbounds[0] — direct
                if (idx >= 0 && idx < active.Count)
                {
                    rejected.Add((active[idx].Server, "отклонён sing-box check: " + (err ?? "неверный исходящий")));
                    active.RemoveAt(idx);
                    continue;
                }
            }

            // Запасной путь: бинарная дихотомия по половинам пачки (бюджет 12 проверок).
            int checksLeft = 12;
            var good = await FilterBatchByDichotomyAsync(
                active,
                port,
                password,
                logPath,
                fragment,
                () => checksLeft > 0,
                () => checksLeft--,
                rejected,
                cancellationToken).ConfigureAwait(false);
            return (good, rejected);
        }

        if (active.Count > 0)
        {
            var finalJson = _compiler.CompileBatchProbeConfig(active, port, password, logPath, "error", fragment);
            var (ok, err) = await SingBoxOutboundValidator.RunSingBoxCheckAsync(_singBoxPath, finalJson, cancellationToken)
                .ConfigureAwait(false);
            if (!ok)
            {
                foreach (var e in active)
                    rejected.Add((e.Server, "отклонён sing-box check: " + (err ?? "неверный исходящий")));
                active.Clear();
            }
        }

        return (active, rejected);
    }

    private async Task<List<SingBoxConfigCompiler.BatchProbeEntry>> FilterBatchByDichotomyAsync(
        List<SingBoxConfigCompiler.BatchProbeEntry> slice,
        int port,
        string password,
        string logPath,
        TlsFragment fragment,
        Func<bool> hasBudget,
        Action consumeBudget,
        List<(ProxyServer Server, string Reason)> rejected,
        CancellationToken cancellationToken)
    {
        if (slice.Count == 0 || !hasBudget())
            return [];

        if (slice.Count == 1)
        {
            consumeBudget();
            var json = _compiler.CompileBatchProbeConfig(slice, port, password, logPath, "error", fragment);
            var (ok, err) = await SingBoxOutboundValidator.RunSingBoxCheckAsync(_singBoxPath, json, cancellationToken)
                .ConfigureAwait(false);
            if (ok)
                return slice;

            rejected.Add((slice[0].Server, "отклонён sing-box check: " + (err ?? "неверный исходящий")));
            return [];
        }

        int mid = slice.Count / 2;
        var left = slice.GetRange(0, mid);
        var right = slice.GetRange(mid, slice.Count - mid);
        var kept = new List<SingBoxConfigCompiler.BatchProbeEntry>(slice.Count);

        foreach (var half in new[] { left, right })
        {
            if (!hasBudget())
                break;

            consumeBudget();
            var json = _compiler.CompileBatchProbeConfig(half, port, password, logPath, "error", fragment);
            var (ok, err) = await SingBoxOutboundValidator.RunSingBoxCheckAsync(_singBoxPath, json, cancellationToken)
                .ConfigureAwait(false);
            if (ok)
                kept.AddRange(half);
            else if (half.Count == 1)
                rejected.Add((half[0].Server, "отклонён sing-box check: " + (err ?? "неверный исходящий")));
            else
                kept.AddRange(await FilterBatchByDichotomyAsync(
                    half, port, password, logPath, fragment, hasBudget, consumeBudget, rejected, cancellationToken)
                    .ConfigureAwait(false));
        }

        return kept;
    }

    internal static bool IsTcpBasedServer(ProxyServer server)
    {
        if (server.Protocol is ProxyProtocol.Hysteria2
            or ProxyProtocol.Hysteria
            or ProxyProtocol.Tuic
            or ProxyProtocol.Wireguard)
        {
            return false;
        }

        if (server.Transport.Equals("mkcp", StringComparison.OrdinalIgnoreCase)
            || server.Transport.Equals("quic", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static async Task<bool> TcpConnectCheckAsync(
        string host,
        int port,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
            return false;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Нужно ли повторить пробу сервера REALITY с обратным значением <c>support_x25519mlkem768</c>.
    /// </summary>
    internal static bool ShouldRetryMlkem(bool isReality, bool initialMlkem, ProbeOptions options, ProbeResult first)
    {
        if (first.Success || !isReality || options.RealityMlkem || !options.RealityMlkemAuto)
            return false;

        // Короткое приветствие (false) повторяем с ML-KEM только при явном отказе REALITY
        // или чужом сертификате маскировки — иначе мёртвые узлы тратили бы второй таймаут.
        // Запомненный ранее ML-KEM (true) при любом сбое перепроверяем без него: длинный
        // ClientHello мог начать резаться провайдером или сервер мог сменить ядро.
        return initialMlkem || RealityRefusal.LooksLikeMlkemRefusal(first.LogTail);
    }

    public async Task<ProbeResult> RunAsync(ProxyServer server, ProbeOptions options, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(options.WorkDirectory);

        // Имя сервера разрешается один раз до попыток, а не внутри sing-box. При работающем
        // движке запрос к резолверу перехватывает TUN, и проверка падала на разрешении имени,
        // ни разу не дойдя до сервера — притом что сервер был жив. Неудача не фатальна:
        // тогда имя уходит в конфиг как есть, и разрешать его будет sing-box, как и прежде.
        var address = await EphemeralSingBoxProxy
            .ResolveServerAddressAsync(server.Host, options.RequestTimeout, cancellationToken)
            .ConfigureAwait(false);

        bool isReality = server.Security.Equals("reality", StringComparison.OrdinalIgnoreCase);
        bool initialMlkem = isReality
            && (options.RealityMlkem
                || server.RealityMlkemHint
                || (options.RealityMlkemAuto && options.KnownRealityMlkem?.Contains(server.Tag) == true));

        var first = await RunOnceAsync(server, options, isReality, initialMlkem, address, cancellationToken).ConfigureAwait(false);

        if (first.Success)
            return isReality ? first with { RealityMlkemUsed = initialMlkem } : first;

        if (!ShouldRetryMlkem(isReality, initialMlkem, options, first) || cancellationToken.IsCancellationRequested)
            return first;

        var second = await RunOnceAsync(server, options, isReality, !initialMlkem, address, cancellationToken).ConfigureAwait(false);

        if (second.Success)
        {
            // Повтор с другим режимом ML-KEM удался — стираем журнал неудачной первой попытки,
            // чтобы он не оставался в runtime/probe и не путал разбор отчёта.
            if (!options.KeepArtifacts && !string.IsNullOrEmpty(first.LogPath))
                EphemeralSingBoxProxy.DeleteQuietly(first.LogPath);

            return second with { RealityMlkemUsed = !initialMlkem };
        }

        // Обе попытки не прошли: дописываем итог повтора в первый журнал и убираем второй файл,
        // чтобы на один сервер оставался один лог в пределах лимита отчёта.
        if (!string.IsNullOrEmpty(first.LogPath))
        {
            AppendRetrySummary(
                first.LogPath,
                second.Elapsed,
                !initialMlkem,
                second.Error ?? "трафик через сервер не пошёл");
        }

        if (!options.KeepArtifacts
            && !string.IsNullOrEmpty(second.LogPath)
            && !string.Equals(second.LogPath, first.LogPath, StringComparison.OrdinalIgnoreCase))
        {
            EphemeralSingBoxProxy.DeleteQuietly(second.LogPath);
        }

        return first;
    }

    private async Task<ProbeResult> RunOnceAsync(
        ProxyServer server,
        ProbeOptions options,
        bool isReality,
        bool realityMlkem,
        string? address,
        CancellationToken cancellationToken)
    {
        // Общий бюджет на попытку: иначе мёртвый узел удерживает проверку
        // столько, сколько адресов мы перебираем.
        var outer = cancellationToken;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(options.TotalTimeout);
        cancellationToken = budget.Token;

        // Удерживаем выделенный порт до полного завершения sing-box и записи журнала:
        // параллельные пробы внутри процесса физически не смогут занять один порт или файл.
        using var portLease = ProbePortPool.Shared.Acquire(options.ListenPort);
        int port = portLease.Port;

        // Порт в имени файла разводит параллельные проверки серверов с одинаковыми
        // первыми 48 знаками тега — иначе один перезаписывал бы конфиг и лог другого.
        var safeTag = MakeFileSafe(server.Tag);
        var configPath = Path.Combine(options.WorkDirectory, $"probe-{safeTag}-{port}.json");
        var logPath = Path.Combine(options.WorkDirectory, $"probe-{safeTag}-{port}.log");

        // WireGuard о неудачном рукопожатии пишет только на уровне debug: на warn
        // журнал неудачной проверки был пуст, и в отчёте №40 (28.10) не было видно,
        // дошёл ли сервер хоть до ответа. Ключей wireguard-go в журнал не пишет.
        var level = server.IsEndpoint ? "debug" : options.LogLevel;

        var stopwatch = Stopwatch.StartNew();
        ProbeResult? succeeded = null;
        string? failureError = null;

        try
        {
            await using var proxy = EphemeralSingBoxProxy.Create(
                _compiler, _singBoxPath, server, port,
                configPath, logPath, level, address, options.Fragment, realityMlkem,
                keepConfig: options.KeepArtifacts);

            try
            {
                bool ready;

                try
                {
                    ready = await proxy.StartAsync(options.StartupTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!outer.IsCancellationRequested)
                {
                    stopwatch.Stop();
                    failureError = "превышен бюджет времени при запуске";
                    ready = false;
                }

                if (failureError is null && !ready)
                {
                    stopwatch.Stop();
                    failureError = proxy.ExitCode is { } code
                        ? $"sing-box завершился с кодом {code}, инбаунд не поднялся"
                        : "инбаунд не начал принимать соединения за отведённое время";
                }
                else if (failureError is null)
                {
                    using var http = proxy.CreateHttpClient(Timeout.InfiniteTimeSpan);
                    var (latency, error) = await MeasureAsync(
                        http, options.ConnectivityUrls, options.RequestTimeout, cancellationToken).ConfigureAwait(false);

                    if (latency is null)
                    {
                        stopwatch.Stop();
                        failureError = budget.IsCancellationRequested && !outer.IsCancellationRequested
                            ? "превышен бюджет времени"
                            : error ?? "трафик через сервер не пошёл";
                    }
                    else
                    {
                        string? country = options.DetectCountry
                            ? await DetectCountryAsync(http, cancellationToken).ConfigureAwait(false)
                            : null;
                        double? speedMbps = null;
                        int payloadBytes = Math.Max(
                            options.VerifyPayloadBytes,
                            options.MeasureSpeed ? options.SpeedTestBytes : 0);
                        if (payloadBytes > 0)
                        {
                            speedMbps = await MeasureDownloadSpeedAsync(http, payloadBytes, cancellationToken).ConfigureAwait(false);
                        }

                        stopwatch.Stop();

                        if (options.VerifyPayloadBytes > 0 && speedMbps is null)
                        {
                            failureError = "обрыв при передаче данных (заморозка ТСПУ 16–32 КБ)";
                        }
                        else
                        {
                            succeeded = new ProbeResult
                            {
                                ServerTag = server.Tag,
                                Success = true,
                                Latency = latency,
                                Elapsed = stopwatch.Elapsed,
                                LogPath = options.KeepArtifacts ? logPath : null,
                                CountryCode = country,
                                DownloadMbps = speedMbps,
                            };
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!outer.IsCancellationRequested)
            {
                // Исчерпанный бюджет — обычный отрицательный результат, а не сбой.
                // Без этого отмена уходила наружу и роняла Task.WhenAll: первый же
                // сервер, упёршийся в таймаут, обрывал проверку остальных, и
                // из четырнадцати серверов до отчёта доходило восемь.
                stopwatch.Stop();
                failureError = "превышен бюджет времени";
            }
        }
        catch (OperationCanceledException) when (outer.IsCancellationRequested)
        {
            // Внешняя отмена (например, ручной замер прервал фоновый) — убираем
            // оборванный журнал, чтобы он не выглядел отказом сервера в отчёте.
            if (!options.KeepArtifacts)
                EphemeralSingBoxProxy.DeleteQuietly(logPath);

            throw;
        }

        // Журнал читаем и удаляем только после остановки sing-box: пока процесс
        // жив, на Windows файл открыт им на запись, и File.ReadLines возвращал
        // пустой LogTail (03.12, живой прогон против Xray 26.11.9).
        if (succeeded is not null)
        {
            if (!options.KeepArtifacts)
                EphemeralSingBoxProxy.DeleteQuietly(logPath);

            return succeeded;
        }

        // Вычищаем возможные секреты (ключи WireGuard/UAPI из debug-лога, UUID, ссылки) на диске
        // сразу после остановки sing-box, до чтения LogTail и сохранения файла в runtime/probe.
        ProxyLogScrubber.ScrubFileQuietly(logPath);

        // Хвост читаем ДО дописывания нашей итоговой строки, чтобы разбор отказов REALITY
        // (RealityRefusal.LooksLikeMlkemRefusal) видел только подлинный вывод sing-box.
        var logTail = ReadLogTail(logPath, 15);
        var finalError = ProxyLogScrubber.Scrub(failureError ?? "трафик через сервер не пошёл");
        AppendFailureSummary(logPath, stopwatch.Elapsed, port, options.Fragment, isReality, realityMlkem, finalError);

        return Failure(server, stopwatch.Elapsed, logPath, finalError, logTail);
    }

    /// <summary>
    /// Убирает файлы прошлых проверок.
    /// </summary>
    /// <remarks>
    /// Конфиги содержат UUID и пароли открытым текстом, поэтому уходят все.
    /// Логи тоже: они относятся к прошлому прогону и только сбивают с толку
    /// при разборе текущего.
    /// </remarks>
    internal static void CleanWorkDirectory(string directory)
    {
        if (!Directory.Exists(directory))
            return;

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            var extension = Path.GetExtension(file);

            if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".log", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".built-by", StringComparison.OrdinalIgnoreCase))
            {
                EphemeralSingBoxProxy.DeleteQuietly(file);
            }
        }
    }

    /// <summary>
    /// Замеряет отклик через прокси; <c>null</c> — трафик не пошёл.
    /// </summary>
    private static async Task<(TimeSpan? Latency, string? Error)> MeasureAsync(
        HttpClient http,
        IReadOnlyList<string> urls,
        TimeSpan requestTimeout,
        CancellationToken cancellationToken)
    {
        var reasons = new List<string>();

        foreach (var url in urls)
        {
            var stopwatch = Stopwatch.StartNew();

            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                reqCts.CancelAfter(requestTimeout);

                using var response = await http.GetAsync(
                    url,
                    HttpCompletionOption.ResponseHeadersRead,
                    reqCts.Token).ConfigureAwait(false);

                stopwatch.Stop();

                if (IsConnectivitySuccess(url, response.StatusCode))
                    return (stopwatch.Elapsed, null);

                reasons.Add($"{Short(url)}: {(int)response.StatusCode}");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                reasons.Add($"{Short(url)}: таймаут");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Причины по каждому адресу, а не общее «не ответило»: без них
                // разбор упирался в догадки, и мы приняли сломанную проверку
                // за сломанный VPN.
                reasons.Add($"{Short(url)}: {ex.GetBaseException().Message}");
            }
        }

        return (null, reasons.Count > 0 ? string.Join("; ", reasons) : null);
    }

    /// <summary>
    /// Быстрая проверка связности для пакетного сканирования сотен кандидатов:
    /// на таймауте или сетевом отказе первого адреса прекращает попытки сразу (вместо 3 последовательных
    /// таймаутов по 2,5 с = 7,5 с на каждый мёртвый узел), а второй адрес пробует только если первый
    /// реально ответил чужим HTTP-кодом (например, WAF 403 на публичном IP).
    /// </summary>
    private static async Task<(TimeSpan? Latency, string? Error, bool TimedOut, bool FastRefusal)> MeasureFastBatchAsync(
        HttpClient http,
        IReadOnlyList<string> urls,
        TimeSpan requestTimeout,
        CancellationToken cancellationToken)
    {
        if (urls.Count == 0)
            return (null, "нет адресов проверки", false, false);

        var reasons = new List<string>(2);
        int maxAttempts = Math.Min(urls.Count, 2);

        for (int i = 0; i < maxAttempts; i++)
        {
            var url = urls[i];
            var stopwatch = Stopwatch.StartNew();

            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                reqCts.CancelAfter(requestTimeout);

                using var response = await http.GetAsync(
                    url,
                    HttpCompletionOption.ResponseHeadersRead,
                    reqCts.Token).ConfigureAwait(false);

                stopwatch.Stop();

                if (IsConnectivitySuccess(url, response.StatusCode))
                    return (stopwatch.Elapsed, null, false, false);

                // Прокси реально доставил HTTP-ответ (например 403/503), но этот конкретный адрес
                // не дал 204 — пробуем запасной адрес (google.com/generate_204).
                reasons.Add($"{Short(url)}: {(int)response.StatusCode}");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                stopwatch.Stop();
                reasons.Add($"{Short(url)}: таймаут");
                return (null, string.Join("; ", reasons), true, false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                stopwatch.Stop();
                reasons.Add($"{Short(url)}: {ex.GetBaseException().Message}");
                bool fast = stopwatch.Elapsed < requestTimeout - TimeSpan.FromMilliseconds(200);
                return (null, string.Join("; ", reasons), false, fast);
            }
        }

        return (null, reasons.Count > 0 ? string.Join("; ", reasons) : null, false, false);
    }

    /// <summary>
    /// Защита от подставных ответов HTTP 200 (заглушек оператора и captive-порталов):
    /// для <c>generate_204</c> засчитывается строго <c>204 No Content</c>, как в <c>SupervisedService</c>.
    /// </summary>
    internal static bool IsConnectivitySuccess(string url, HttpStatusCode status) =>
        url.Contains("generate_204", StringComparison.OrdinalIgnoreCase)
            ? status == HttpStatusCode.NoContent
            : (int)status is >= 200 and < 300;

    /// <summary>
    /// Извлекает двухбуквенный ISO-код страны из ответа <c>cloudflare.com/cdn-cgi/trace</c>
    /// (<c>loc=DE</c>); сырой IP не сохраняется и не возвращается.
    /// </summary>
    public static string? ParseCloudflareTraceCountry(string? traceBody)
    {
        if (string.IsNullOrWhiteSpace(traceBody))
            return null;

        foreach (var raw in traceBody.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("loc=", StringComparison.OrdinalIgnoreCase))
                continue;

            var code = line[4..].Trim().ToUpperInvariant();
            if (code.Length == 2
                && char.IsAsciiLetterUpper(code[0])
                && char.IsAsciiLetterUpper(code[1])
                && code is not ("XX" or "T1"))
            {
                return code;
            }
        }

        return null;
    }

    private static async Task<string?> DetectCountryAsync(HttpClient http, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await http.GetAsync(
                "https://www.cloudflare.com/cdn-cgi/trace",
                HttpCompletionOption.ResponseHeadersRead,
                cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return ParseCloudflareTraceCountry(body);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<double?> MeasureDownloadSpeedAsync(
        HttpClient http,
        int requestedBytes,
        CancellationToken cancellationToken)
    {
        int bytes = Math.Clamp(requestedBytes, 65_536, 2_097_152);
        // Требуем реального скачивания не меньше 85 % запрошенного объёма (и строго ≥ 64 КБ),
        // чтобы гарантированно отсеивать ТСПУ-заморозку на 16–32 КБ (замер 25.12: AWS Shadowsocks
        // рвался ровно на 31 446 Б по HTTP и >16 КБ по HTTPS при живом generate_204).
        long minRequired = Math.Max(65_536L, (long)bytes * 85 / 100);
        var dlTimeout = TimeSpan.FromSeconds(bytes >= 524_288 ? 8 : 6);

        var primary = await TryDownloadPayloadAsync(
            http,
            () => new HttpRequestMessage(HttpMethod.Get, $"https://speed.cloudflare.com/__down?bytes={bytes}"),
            bytes,
            minRequired,
            dlTimeout,
            cancellationToken).ConfigureAwait(false);

        if (primary.Mbps is { } mbps)
            return mbps;

        // Запасной источник пробуем только при HTTP-отказе Cloudflare (например, WAF 403 на публичном IP),
        // но не при таймауте/обрыве потока — иначе потеряли бы ещё 6 с на узле с заморозкой ТСПУ.
        if (!primary.HttpRejected)
            return null;

        var fallback = await TryDownloadPayloadAsync(
            http,
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, "https://fsn1-speed.hetzner.com/100MB.bin");
                req.Headers.Range = new RangeHeaderValue(0, bytes - 1);
                return req;
            },
            bytes,
            minRequired,
            dlTimeout,
            cancellationToken).ConfigureAwait(false);

        return fallback.Mbps;
    }

    private static async Task<(double? Mbps, bool HttpRejected)> TryDownloadPayloadAsync(
        HttpClient http,
        Func<HttpRequestMessage> buildRequest,
        int bytes,
        long minRequired,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            var sw = Stopwatch.StartNew();
            using var request = buildRequest();
            using var response = await http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return (null, true);

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var buffer = new byte[16 * 1024];
            long total = 0;
            while (total < bytes * 2L)
            {
                int read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                total += read;
            }

            sw.Stop();
            if (total < minRequired || sw.Elapsed.TotalSeconds < 0.005)
                return (null, false);

            double mbps = total * 8.0 / sw.Elapsed.TotalSeconds / 1_000_000.0;
            return (Math.Round(mbps, 2), false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, false);
        }
    }

    private static string Short(string service) =>
        Uri.TryCreate(service, UriKind.Absolute, out var url) ? url.Host : service;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static ProbeResult Failure(
        ProxyServer server,
        TimeSpan elapsed,
        string? logPath,
        string error,
        IReadOnlyList<string> logTail) => new()
    {
        ServerTag = server.Tag,
        Success = false,
        Elapsed = elapsed,
        Error = error,
        LogPath = logPath,
        LogTail = logTail,
    };

    /// <summary>
    /// Дописывает в журнал неудачной пробы её итог (время, параметры и причину отказа):
    /// на уровне <c>warn</c> при таймауте и принудительной остановке <c>sing-box</c> часто
    /// не успевает записать ни одной строки, и <c>probe-*.log</c> в отчёте оказывался пустым
    /// (отчёт NZ-F03E89, 22.12.2026). Секретов здесь нет.
    /// </summary>
    internal static void AppendFailureSummary(
        string logPath,
        TimeSpan elapsed,
        int port,
        TlsFragment fragment,
        bool isReality,
        bool realityMlkem,
        string error)
    {
        try
        {
            var mode = isReality
                ? $"порт {port}, fragment={fragment}, mlkem={(realityMlkem ? "да" : "нет")}"
                : $"порт {port}, fragment={fragment}";
            var safeError = ProxyLogScrubber.Scrub(error);
            var line = $"[пробник {DateTime.Now:yyyy-MM-dd HH:mm:ss}] отказ за {elapsed.TotalMilliseconds:0} мс ({mode}): {safeError}{Environment.NewLine}";
            File.AppendAllText(logPath, line, Utf8NoBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Диагностическая строка не вправе уронить сам замер.
        }
    }

    private static void AppendRetrySummary(
        string logPath,
        TimeSpan elapsed,
        bool realityMlkem,
        string error)
    {
        try
        {
            var safeError = ProxyLogScrubber.Scrub(error);
            var line = $"[пробник {DateTime.Now:yyyy-MM-dd HH:mm:ss}] повтор (mlkem={(realityMlkem ? "да" : "нет")}) тоже не прошёл за {elapsed.TotalMilliseconds:0} мс: {safeError}{Environment.NewLine}";
            File.AppendAllText(logPath, line, Utf8NoBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static IReadOnlyList<string> ReadLogTail(string logPath, int lines)
    {
        try
        {
            if (!File.Exists(logPath))
                return Array.Empty<string>();

            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var tail = new Queue<string>(lines + 1);

            while (reader.ReadLine() is { } line)
            {
                if (tail.Count == lines)
                    tail.Dequeue();

                tail.Enqueue(line);
            }

            return tail.ToList();
        }
        catch (IOException)
        {
            return Array.Empty<string>();
        }
    }

    private static string MakeFileSafe(string value)
    {
        var chars = value.Select(c => InvalidFileNameChars.Contains(c) || c == ' ' ? '_' : c).ToArray();
        var name = new string(chars).Trim('_');

        return name.Length == 0 ? "server" : name[..Math.Min(name.Length, 48)];
    }
}

/// <summary>
/// Лёгкая вычистка секретов в временных журналах <c>probe-*.log</c> и <c>reach-*.log</c>
/// (в сборке <c>NetZapret.Proxy</c>, которая не ссылается на <c>NetZapret.Supervisor</c>).
/// </summary>
internal static class ProxyLogScrubber
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    private const string ProxySchemeList =
        @"vless|vmess|trojan|ss|ssr|shadowsocks|hysteria2?|hy2|tuic|juicity|wireguard|wg|vpn|socks(?:4a?|5h?)?|anytls|naive\+https|naive\+quic|molt|happ|clash|mihomo|sn|snell|shadowtls";

    private static readonly System.Text.RegularExpressions.Regex ProxyLink = new(
        @"\b(?:" + ProxySchemeList + @")://[^\s)\]""'<>]+",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly System.Text.RegularExpressions.Regex EscapedProxyLink = new(
        @"\b(?:" + ProxySchemeList + @")(?::\\/\\/|:\\u002[fF]\\u002[fF]|%3[aA]%2[fF]%2[fF])[^\s)\]""'<>]+",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly System.Text.RegularExpressions.Regex Base64ProxyLink = new(
        @"(?<![A-Za-z0-9+/_=-])(?:dmxlc3M6Ly8|dm1lc3M6Ly8|dHJvamFuOi8v|c3M6Ly8|aHlzdGVyaWEyOi8v|aHlzdGVyaWE6Ly8|aHkyOi8v|dHVpYzovLw|d2c6Ly8|d2lyZWd1YXJkOi8v|YW55dGxzOi8v|c2hhZG93c29ja3M6Ly8)[A-Za-z0-9+/_=-]{6,}",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly System.Text.RegularExpressions.Regex HttpCredentials = new(
        @"\b(https?://)[^\s/""'<>]+@",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly System.Text.RegularExpressions.Regex EscapedSlashHttpCredentials = new(
        @"\b(https?(?::\\/\\/|:\\u002[fF]\\u002[fF]))[^\s/\\""'<>]+@",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly System.Text.RegularExpressions.Regex PercentHttpCredentials = new(
        @"\b(https?%3[aA]%2[fF]%2[fF])(?:[^%\s""'<>]|%(?!2[fF]))+(?:%40|@)",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly System.Text.RegularExpressions.Regex TelegramSecret = new(
        @"((?:Secret:\s+|secret=)(?:dd|ee)?)[0-9a-fA-F]{32,}",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly System.Text.RegularExpressions.Regex KeyField = new(
        @"((?:\\?[""'])?(?:password|passwd|passphrase|private[_-]?key|public[_-]?key|pre[_-]?shared[_-]?key|header[_-]?protection[_-]?key|secret[_-]?key|access[_-]?key|master[_-]?key|psk|pbk|short[_-]?id|shortId|uuid|token|gate[_-]?token|(?:server|client)[_-]?priv(?:ate)?(?:[_-]?key)?|reality[_-]?priv(?:ate)?(?:[_-]?key)?|x[_-]?api[_-]?key|api[_-]?key|auth[_-]?key|secret|auth[_-]?str|obfs[_-]?password|(?:proxy[_-])?authorization)(?:\\?[""'])?\s*[:=]\s*)(?!(?:Bearer|Basic)\b)(\\""[^""]*\\""|""[^""]*""|'[^']*'|[^\s,}\]]+)",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly System.Text.RegularExpressions.Regex BearerOrBasic = new(
        @"\b((?:Bearer|Basic)\s+)[A-Za-z0-9+/=._-]{4,}",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly System.Text.RegularExpressions.Regex CliSecretFlag = new(
        @"(--(?:password|passwd|passphrase|token|secret|api-key|auth-key|private-key)(?:\s+|=))(""[^""]*""|'[^']*'|[^\s""']+)",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly System.Text.RegularExpressions.Regex Uuid = new(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var result = text;
        if (result.Contains("://", StringComparison.Ordinal))
        {
            result = ReplaceSafe(ProxyLink, result, "<ссылка прокси скрыта>");
            if (result.Contains('@'))
                result = ReplaceSafe(HttpCredentials, result, "$1<учётка скрыта>@");
        }

        if (result.Contains(@":\/", StringComparison.Ordinal) || result.Contains(@":\u002", StringComparison.OrdinalIgnoreCase))
        {
            result = ReplaceSafe(EscapedProxyLink, result, "<ссылка прокси скрыта>");
            if (result.Contains('@'))
                result = ReplaceSafe(EscapedSlashHttpCredentials, result, "$1<учётка скрыта>@");
        }

        if (result.Contains("%3A%2F%2F", StringComparison.OrdinalIgnoreCase))
        {
            result = ReplaceSafe(EscapedProxyLink, result, "<ссылка прокси скрыта>");
            if (result.Contains("%40", StringComparison.OrdinalIgnoreCase) || result.Contains('@'))
                result = ReplaceSafe(PercentHttpCredentials, result, "$1<учётка скрыта>@");
        }

        if (result.Contains("6Ly8", StringComparison.Ordinal)
            || result.Contains("Oi8v", StringComparison.Ordinal)
            || result.Contains("ovLw", StringComparison.Ordinal))
        {
            result = ReplaceSafe(Base64ProxyLink, result, "<ссылка прокси скрыта>");
        }

        if (result.Contains("secret", StringComparison.OrdinalIgnoreCase))
            result = ReplaceSafe(TelegramSecret, result, "$1<скрыт>");

        result = ReplaceSafe(BearerOrBasic, result, "$1<скрыто>");
        result = ReplaceSafe(KeyField, result, "$1\"<скрыто>\"");

        if (result.Contains("--", StringComparison.Ordinal))
            result = ReplaceSafe(CliSecretFlag, result, "$1<скрыто>");

        result = ReplaceSafe(Uuid, result, "<uuid>");
        return result;
    }

    private static string ReplaceSafe(System.Text.RegularExpressions.Regex regex, string input, string replacement)
    {
        try
        {
            return regex.Replace(input, replacement);
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return input;
        }
    }

    public static void ScrubFileQuietly(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;

            var raw = File.ReadAllText(path, Utf8NoBom);
            var scrubbed = Scrub(raw);
            if (!string.Equals(raw, scrubbed, StringComparison.Ordinal))
                File.WriteAllText(path, scrubbed, Utf8NoBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

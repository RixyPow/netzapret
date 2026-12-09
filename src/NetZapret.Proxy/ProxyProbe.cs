using System.Diagnostics;
using System.Net;
using NetZapret.Subscriptions;
using NetZapret.Core;

namespace NetZapret.Proxy;

public sealed record ProbeOptions
{
    /// <summary>Локальный порт для инбаунда пробника.</summary>
    public int ListenPort { get; init; } = 21080;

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
    public string WorkDirectory { get; init; } = "runtime/probe";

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
    /// Отдельно от <see cref="IpServices"/>, и это принципиально. Раньше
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
        "http://cp.cloudflare.com/generate_204",
        "http://www.gstatic.com/generate_204",
        "http://www.msftconnecttest.com/connecttest.txt",
    ];

    /// <summary>
    /// Определять внешний адрес после успешной проверки связности.
    /// </summary>
    /// <remarks>
    /// Отключается там, где адрес не показывают. Службы бывают перекрыты —
    /// у этого провайдера так и есть, — и тогда на каждом живом сервере
    /// впустую перебираются все три подряд.
    /// </remarks>
    public bool LookupExternalIp { get; init; } = true;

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
    /// Службы, возвращающие внешний адрес открытым текстом.
    /// </summary>
    /// <remarks>
    /// Сведения приятные, но не решающие: адрес показывает, куда именно
    /// вышел трафик, а вот его отсутствие сервер не порочит — служба может
    /// быть перекрыта, что у этого провайдера и произошло.
    /// </remarks>
    public IReadOnlyList<string> IpServices { get; init; } =
    [
        "https://api.ipify.org",
        "https://ifconfig.me/ip",
        "https://icanhazip.com",
    ];
}

public sealed record ProbeResult
{
    public required string ServerTag { get; init; }
    public required bool Success { get; init; }

    /// <summary>Внешний адрес, увиденный через прокси; может отсутствовать.</summary>
    public string? ExternalIp { get; init; }

    /// <summary>
    /// Время отклика через сервер — по нему и сортируют.
    /// </summary>
    /// <remarks>
    /// Отдельно от <see cref="Elapsed"/>: тот включает запуск sing-box
    /// и определение внешнего адреса, то есть больше говорит о нашей машине,
    /// чем о сервере. Сравнивать серверы по нему нельзя.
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
    private static readonly HttpClient SharedDohHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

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
                // Каждой проверке свой порт: процессы sing-box поднимаются
                // одновременно и за один порт подрались бы.
                var own = options with { ListenPort = PortForTesting(options.ListenPort, index) };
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
        string? address = null;
        try
        {
            using var dohCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            dohCts.CancelAfter(options.RequestTimeout);
            address = await DohResolver.ResolveAsync(server.Host, SharedDohHttp, dohCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Таймаут DoH — не повод отменять пробу, sing-box попробует разрешить сам.
        }

        bool isReality = server.Security.Equals("reality", StringComparison.OrdinalIgnoreCase);
        bool initialMlkem = isReality
            && (options.RealityMlkem
                || (options.RealityMlkemAuto && options.KnownRealityMlkem?.Contains(server.Tag) == true));

        var first = await RunOnceAsync(server, options, initialMlkem, address, cancellationToken).ConfigureAwait(false);

        if (first.Success)
            return isReality ? first with { RealityMlkemUsed = initialMlkem } : first;

        if (!ShouldRetryMlkem(isReality, initialMlkem, options, first) || cancellationToken.IsCancellationRequested)
            return first;

        var second = await RunOnceAsync(server, options, !initialMlkem, address, cancellationToken).ConfigureAwait(false);

        return second.Success
            ? second with { RealityMlkemUsed = !initialMlkem }
            : first;
    }

    private async Task<ProbeResult> RunOnceAsync(
        ProxyServer server,
        ProbeOptions options,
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

        // Порт в имени файла разводит параллельные проверки серверов с одинаковыми
        // первыми 48 знаками тега — иначе один перезаписывал бы конфиг и лог другого.
        var safeTag = MakeFileSafe(server.Tag);
        var configPath = Path.Combine(options.WorkDirectory, $"probe-{safeTag}-{options.ListenPort}.json");
        var logPath = Path.Combine(options.WorkDirectory, $"probe-{safeTag}-{options.ListenPort}.log");

        // Старый лог мешает читать причину текущей неудачи.
        if (File.Exists(logPath))
            Delete(logPath);

        var keys = EngineKeys.Generate();
        // WireGuard о неудачном рукопожатии пишет только на уровне debug: на warn
        // журнал неудачной проверки был пуст, и в отчёте №40 (28.10) не было видно,
        // дошёл ли сервер хоть до ответа. Ключей wireguard-go в журнал не пишет.
        var level = server.IsEndpoint ? "debug" : options.LogLevel;
        var json = _compiler.CompileProbeConfig(
            server, options.ListenPort, logPath, level, address, keys, options.Fragment, realityMlkem);
        SingBoxConfigCompiler.WriteToFile(configPath, json);

        var stopwatch = Stopwatch.StartNew();
        ProbeResult? succeeded = null;
        string? failureError = null;

        await using (var runner = new SingBoxRunner(_singBoxPath, configPath))
        {
            // finally ставится сразу после записи конфига: раньше при раннем отказе
            // StartAsync временный json с открытыми UUID и паролями оставался на диске.
            try
            {
                bool ready;

                try
                {
                    ready = await runner.StartAsync(options.ListenPort, options.StartupTimeout, cancellationToken).ConfigureAwait(false);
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
                    failureError = runner.ExitCode is { } code
                        ? $"sing-box завершился с кодом {code}, инбаунд не поднялся"
                        : "инбаунд не начал принимать соединения за отведённое время";
                }
                else if (failureError is null)
                {
                    using var handler = new HttpClientHandler
                    {
                        // Инбаунд mixed обслуживает и SOCKS, и HTTP CONNECT. С 27.09
                        // через SOCKS5: с паролем HTTP-путь у .NET 8 рвётся (см. EngineKeys.Proxy).
                        Proxy = keys.Proxy(options.ListenPort),
                        UseProxy = true,
                    };

                    using var http = new HttpClient(handler) { Timeout = options.RequestTimeout };

                    var (latency, error) = await MeasureAsync(http, options.ConnectivityUrls, cancellationToken).ConfigureAwait(false);

                    if (latency is null)
                    {
                        stopwatch.Stop();
                        failureError = budget.IsCancellationRequested && !outer.IsCancellationRequested
                            ? "превышен бюджет времени"
                            : error ?? "трафик через сервер не пошёл";
                    }
                    else
                    {
                        // Внешний адрес — сведения сверх необходимого. Его недоступность
                        // сервер не порочит: службы определения адреса бывают перекрыты,
                        // и раньше именно это выдавалось за неисправность сервера.
                        var ip = options.LookupExternalIp
                            ? (await TryServicesAsync(http, options.IpServices, cancellationToken).ConfigureAwait(false)).Ip
                            : null;

                        stopwatch.Stop();

                        succeeded = new ProbeResult
                        {
                            ServerTag = server.Tag,
                            Success = true,
                            ExternalIp = ip,
                            Latency = latency,
                            Elapsed = stopwatch.Elapsed,
                            LogPath = options.KeepArtifacts ? logPath : null,
                        };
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
            finally
            {
                await runner.StopAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);

                // Конфиг содержит учётные данные и больше не нужен — удаляем
                // сразу, не дожидаясь следующего запуска.
                if (!options.KeepArtifacts)
                {
                    Delete(configPath);
                    Delete(configPath + ".built-by");
                }
            }
        }

        // Журнал читаем и удаляем только после остановки sing-box: пока процесс
        // жив, на Windows файл открыт им на запись, и File.ReadLines возвращал
        // пустой LogTail (03.12, живой прогон против Xray 26.11.9).
        if (succeeded is not null)
        {
            if (!options.KeepArtifacts)
                Delete(logPath);

            return succeeded;
        }

        return Failure(server, stopwatch.Elapsed, logPath, failureError ?? "трафик через сервер не пошёл");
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
                Delete(file);
            }
        }
    }

    private static void Delete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Файл мог быть занят движком, который ещё не завершился.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Замеряет отклик через прокси; <c>null</c> — трафик не пошёл.
    /// </summary>
    private static async Task<(TimeSpan? Latency, string? Error)> MeasureAsync(
        HttpClient http,
        IReadOnlyList<string> urls,
        CancellationToken cancellationToken)
    {
        var reasons = new List<string>();

        foreach (var url in urls)
        {
            var stopwatch = Stopwatch.StartNew();

            try
            {
                using var response = await http.GetAsync(
                    url,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);

                stopwatch.Stop();

                if (IsConnectivitySuccess(url, response.StatusCode))
                    return (stopwatch.Elapsed, null);

                reasons.Add($"{Short(url)}: {(int)response.StatusCode}");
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
    /// Защита от подставных ответов HTTP 200 (заглушек оператора и captive-порталов):
    /// для <c>generate_204</c> засчитывается строго <c>204 No Content</c>, как в <c>SupervisedService</c>.
    /// </summary>
    internal static bool IsConnectivitySuccess(string url, HttpStatusCode status) =>
        url.Contains("generate_204", StringComparison.OrdinalIgnoreCase)
            ? status == HttpStatusCode.NoContent
            : (int)status is >= 200 and < 300;

    private static async Task<(string? Ip, IReadOnlyList<string> Reasons)> TryServicesAsync(
        HttpClient http,
        IReadOnlyList<string> services,
        CancellationToken cancellationToken)
    {
        var reasons = new List<string>();

        foreach (var service in services)
        {
            try
            {
                var text = await http.GetStringAsync(service, cancellationToken).ConfigureAwait(false);
                var ip = text.Trim();

                if (IPAddress.TryParse(ip, out _))
                    return (ip, reasons);

                reasons.Add($"{Short(service)}: ответ не похож на адрес");
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                reasons.Add($"{Short(service)}: {ex.GetBaseException().Message}");
            }
        }

        return (null, reasons);
    }

    private static string Short(string service) =>
        Uri.TryCreate(service, UriKind.Absolute, out var url) ? url.Host : service;

    private static ProbeResult Failure(ProxyServer server, TimeSpan elapsed, string logPath, string error) => new()
    {
        ServerTag = server.Tag,
        Success = false,
        Elapsed = elapsed,
        Error = error,
        LogPath = logPath,
        LogTail = ReadLogTail(logPath, 15),
    };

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

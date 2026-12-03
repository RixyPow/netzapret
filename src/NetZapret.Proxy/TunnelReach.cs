using System.Diagnostics;
using System.Net;
using NetZapret.Core;
using NetZapret.Subscriptions;

namespace NetZapret.Proxy;

/// <summary>Чем кончилась попытка достать имя через туннель.</summary>
public sealed record TunnelReading
{
    public required string Host { get; init; }

    /// <summary>Ответ получен — неважно какой, важно что дошло.</summary>
    public required bool Reached { get; init; }

    /// <summary>Код ответа, если он был.</summary>
    public int? Status { get; init; }

    public TimeSpan Elapsed { get; init; }

    /// <summary>Почему не дошло.</summary>
    public string? Detail { get; init; }
}

/// <summary>Выход для контрольной пробы и совпал ли он с активным сервером туннеля.</summary>
/// <param name="Server">Сервер подписки или WARP, через который пойдёт отдельная проба.</param>
/// <param name="MatchesActiveServer">Правда, только если это тот же самый выход, что назвал живой движок.</param>
/// <param name="ActiveServer">Конкретный сервер из ответа движка (не служебное имя вроде auto/direct).</param>
public sealed record TunnelReachTarget(
    ProxyServer Server,
    bool MatchesActiveServer,
    string? ActiveServer);

/// <summary>Вывод контрольной пробы для карточки и отчёта.</summary>
public sealed record TunnelReachVerdict(
    string Title,
    string Note,
    string Cure,
    bool IsFailure);

/// <summary>
/// Проверяет цель через сам туннель, минуя TUN.
/// </summary>
/// <remarks>
/// <para>
/// Отвечает на вопрос, на который отчёт до сих пор отвечал догадкой.
/// Вердикт «туннель не доставил» ставится по неудаче соединения с адресом
/// fakeip — а это не то же самое, что «сервер подписки не дотянулся». Между
/// нами и туннелем стоит ещё winws2: имя в рукопожатии настоящее, его
/// доменный список совпадает, и рецепт десинка правит ровно тот пакет,
/// который мы отправляем внутрь туннеля.
/// </para>
/// <para>
/// Здесь TUN не поднимается. sing-box запускается с локальным входом, как
/// при проверке серверов подписки, и соединение к нему идёт на
/// <c>127.0.0.1</c> — петлю winws2 не трогает. Наружу же уходит соединение
/// к серверу подписки, чьего имени нет ни в одном доменном списке, так что
/// и там рецепт не сработает.
/// </para>
/// <para>
/// Отсюда и различающая сила. Если имя доходит здесь и не доходит через TUN,
/// виноват не сервер, а мы сами. Если не доходит и здесь — дело в сервере
/// либо в самом сайте, и совет сменить сервер наконец обоснован.
/// </para>
/// <para>
/// Прав администратора не нужно: ни драйвера, ни адаптера, ни правки
/// маршрутов. Это тоже важно — проверку зовут из меню, которое человек мог
/// открыть без повышения.
/// </para>
/// </remarks>
public static class TunnelReach
{
    /// <summary>Сколько ждать ответа от одной цели.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    private static readonly HttpClient SharedDohHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
    };

    /// <summary>
    /// Выбирает сервер для контрольной пробы и честно отмечает, совпал ли он с живым выходом.
    /// </summary>
    /// <remarks>
    /// Не подменяет активный сервер молча: если тег из ответа движка отсутствует
    /// в пуле (например, панель уже сменила список) либо движок назвал служебное
    /// имя вроде <c>auto-latency</c>, проба всё равно может проверить запасной
    /// сервер, но <see cref="TunnelReachTarget.MatchesActiveServer"/> останется
    /// <c>false</c>, чтобы не обвинять сборку конфига по чужому выходу.
    /// </remarks>
    public static TunnelReachTarget? PickTarget(
        IReadOnlyList<ProxyServer> servers,
        string? live,
        string? preferred)
    {
        var active = IsConcreteServer(live) ? live!.Trim() : null;

        if (active is not null && FindUsable(servers, active) is { } exact)
            return new TunnelReachTarget(exact, MatchesActiveServer: true, ActiveServer: active);

        var fallback = FindUsable(servers, preferred)
            ?? servers.FirstOrDefault(s => s.IsUsableOutbound);

        return fallback is null
            ? null
            : new TunnelReachTarget(fallback, MatchesActiveServer: false, ActiveServer: active);
    }

    /// <summary>
    /// Формулирует заголовок и вывод контрольной пробы с учётом того, тот ли это сервер.
    /// </summary>
    public static TunnelReachVerdict Summarize(
        TunnelReachTarget target,
        IReadOnlyList<TunnelReading> readings)
    {
        int reached = readings.Count(r => r.Reached);
        bool all = readings.Count > 0 && reached == readings.Count;
        bool any = reached > 0;

        if (target.MatchesActiveServer)
        {
            return new TunnelReachVerdict(
                Title: $"Через сервер «{target.Server.Tag}»",
                Note: all
                    ? "Сервер довозит их все, а туннель — нет: виноват не сервер, а то, как собран конфиг."
                    : any
                        ? "Часть сервер довозит: эти — беда конфига, остальные — сервера либо сайта."
                        : "Сервер не довозит ни одного.",
                Cure: any ? string.Empty : "Сменить сервер подписки",
                IsFailure: !any);
        }

        // Другой сервер нельзя сравнивать с боевым конфигом: при успехе
        // совет один — переключиться на проверенный выход.
        string intro = target.ActiveServer is { } active
            ? $"Активный выход «{active}» в текущем списке не найден — проверен другой сервер «{target.Server.Tag}»"
            : $"Активный выход туннеля определить не удалось — проверен сервер «{target.Server.Tag}»";

        return new TunnelReachVerdict(
            Title: $"Через другой сервер «{target.Server.Tag}»",
            Note: all
                ? $"{intro}. Он довозит их все: переключитесь на него во вкладке «VPN»."
                : any
                    ? $"{intro}: часть он довозит, остальные — сервера либо сайта."
                    : $"{intro}: он тоже не довозит ни одного.",
            Cure: any
                ? $"Переключиться на «{target.Server.Tag}» во вкладке «VPN»"
                : "Сменить сервер подписки",
            IsFailure: !any);
    }

    private static bool IsConcreteServer(string? tag) =>
        !string.IsNullOrWhiteSpace(tag)
        && !TunnelStatus.IsServiceGroupTag(tag)
        && !string.Equals(tag.Trim(), "direct", StringComparison.OrdinalIgnoreCase);

    private static ProxyServer? FindUsable(IReadOnlyList<ProxyServer> servers, string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return null;

        var trimmed = tag.Trim();

        return servers.FirstOrDefault(s => s.IsUsableOutbound && string.Equals(s.Tag, trimmed, StringComparison.Ordinal))
            ?? servers.FirstOrDefault(s => s.IsUsableOutbound && string.Equals(s.Tag, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Пробует достать каждое имя через выбранный сервер.
    /// </summary>
    /// <param name="singBoxPath">Путь к движку.</param>
    /// <param name="server">Сервер подписки, через который проверяем.</param>
    /// <param name="hosts">Имена, о которых отчёт сказал «туннель не доставил».</param>
    /// <param name="workDirectory">Куда класть временный конфиг и журнал.</param>
    /// <param name="listenPort">Порт локального входа.</param>
    public static async Task<IReadOnlyList<TunnelReading>> CheckAsync(
        string singBoxPath,
        ProxyServer server,
        IReadOnlyList<string> hosts,
        string workDirectory,
        int listenPort,
        CancellationToken cancellationToken,
        TlsFragment fragment = TlsFragment.Off,
        bool realityMlkem = false)
    {
        if (hosts.Count == 0)
            return [];

        Directory.CreateDirectory(workDirectory);

        var configPath = Path.Combine(workDirectory, $"reach-{listenPort}.json");
        var logPath = Path.Combine(workDirectory, $"reach-{listenPort}.log");

        if (File.Exists(logPath))
            Delete(logPath);

        // Имя сервера разрешается заранее и честным резолвером. При работающих
        // движках обычный запрос перехватывает наш же TUN, и проверка падала бы
        // на разрешении имени, ни разу не дойдя до сервера, — притом что сервер
        // жив. Ровно эта беда уже ловилась в проверке подписки.
        string? address = null;

        try
        {
            using var dohCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            dohCts.CancelAfter(Timeout);
            address = await DohResolver.ResolveAsync(server.Host, SharedDohHttp, dohCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            address = null;
        }

        var keys = EngineKeys.Generate();

        var json = new SingBoxConfigCompiler()
            .CompileProbeConfig(server, listenPort, logPath, "warn", address, keys, fragment, realityMlkem);

        SingBoxConfigCompiler.WriteToFile(configPath, json);

        await using var runner = new SingBoxRunner(singBoxPath, configPath);

        // Временный конфиг содержит открытые ключи сервера — обязан удаляться
        // при любом исходе проверки, включая неудачный старт и отмену.
        try
        {
            bool ready;

            try
            {
                ready = await runner.StartAsync(listenPort, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Unavailable(hosts, "движок не успел подняться");
            }

            if (!ready)
            {
                return Unavailable(hosts, runner.ExitCode is { } code
                    ? $"sing-box завершился с кодом {code}"
                    : "локальный вход не начал принимать соединения");
            }

            using var handler = new HttpClientHandler
            {
                Proxy = keys.Proxy(listenPort),
                UseProxy = true,

                // Перенаправления не нужны: вопрос в том, дошли ли мы до хоста,
                // а не в том, куда он потом отправит. Лишний переход к тому же
                // добавил бы второе имя, о котором мы не спрашивали.
                AllowAutoRedirect = false,
            };

            using var http = new HttpClient(handler) { Timeout = Timeout };
            var results = new List<TunnelReading>();

            foreach (var host in hosts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(await ReachAsync(http, host, cancellationToken).ConfigureAwait(false));
            }

            return results;
        }
        finally
        {
            await runner.StopAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            Delete(configPath);
            Delete(configPath + ".built-by");
        }
    }

    private static void Delete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<TunnelReading> ReachAsync(
        HttpClient http,
        string host,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/");
            request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");

            using var response = await http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            // Любой ответ означает, что туннель довёз. Даже 403: он приходит
            // от сайта, а чтобы прийти, ему нужно было сначала нас услышать.
            // Различать «дошло» и «понравилось» здесь незачем — второе
            // выясняет обычная проба.
            return new TunnelReading
            {
                Host = host,
                Reached = true,
                Status = (int)response.StatusCode,
                Elapsed = stopwatch.Elapsed,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new TunnelReading
            {
                Host = host,
                Reached = false,
                Elapsed = stopwatch.Elapsed,
                Detail = Describe(ex),
            };
        }
    }

    /// <summary>Отказ на человеческом языке.</summary>
    private static string Describe(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is OperationCanceledException or TaskCanceledException)
                return $"нет ответа за {Timeout.TotalSeconds:0} с";
        }

        return ex.GetBaseException().Message;
    }

    /// <summary>
    /// Движок не поднялся — сказать об этом, а не выдать за отказ целей.
    /// </summary>
    /// <remarks>
    /// Различие существенное. Не поднявшийся движок означает, что проверка
    /// не состоялась вовсе; выдать это за «через туннель тоже не работает»
    /// значило бы подтвердить приговор замером, которого не было.
    /// </remarks>
    private static IReadOnlyList<TunnelReading> Unavailable(IReadOnlyList<string> hosts, string why) =>
        hosts.Select(host => new TunnelReading
        {
            Host = host,
            Reached = false,
            Detail = "проверить не удалось: " + why,
        }).ToList();
}

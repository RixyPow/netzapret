using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NetZapret.Proxy;

/// <summary>Чем закончился замер выхода через Clash API.</summary>
public enum ClashMeasureStatus
{
    /// <summary>Выход ответил, задержка измерена.</summary>
    Ok,

    /// <summary>Clash API ответил ошибкой — не ответил сам прокси-сервер (таймаут или сбой соединения).</summary>
    ServerFailed,

    /// <summary>Не ответил сам локальный Clash API (движок остановлен, упал, сменил секрет или порт закрыт).</summary>
    ApiUnavailable,
}

/// <summary>Итог замера выхода через Clash API с различением отказа прокси и самого движка.</summary>
public readonly record struct ClashMeasureResult(ClashMeasureStatus Status, TimeSpan? Delay)
{
    public bool IsOk => Status == ClashMeasureStatus.Ok;

    public bool IsApiUnavailable => Status == ClashMeasureStatus.ApiUnavailable;
}

/// <summary>Снимок трафика и живых соединений из Clash API (<c>/connections</c>).</summary>
public readonly record struct ClashTrafficSnapshot(long Up, long Down, int ActiveConnections);

/// <summary>
/// Разговор с работающим движком через его Clash API.
/// </summary>
/// <remarks>
/// <para>
/// Нужен там, где пробник бессилен. Тот поднимает свой экземпляр sing-box
/// и проверяет сервер в одиночку — способ честный, но применимый не ко всем:
/// у MASQUE учётная запись лежит в кэше работающего движка, а файл кэша занят
/// им же. Пробник обязан регистрироваться заново, и ему для этого не через что
/// дозвониться. Отсюда подпись «только в работе», которая ничего не измеряла
/// и выглядела отговоркой.
/// </para>
/// <para>
/// Движок, однако, умеет замерить свой выход сам — и именно тот, который
/// поднят и работает. Это лучше пробника, а не хуже: меряется то, через что
/// пойдёт трафик, а не его копия.
/// </para>
/// <para>
/// Доступен только пока движок работает. Остановлен — здесь ничего нет,
/// и это не сбой, а отсутствие собеседника.
/// </para>
/// </remarks>
public sealed class ClashApi : IDisposable
{
    // Общий клиент для локального Clash API: создание и уничтожение HttpClient
    // на каждый опрос каждые несколько секунд плодило сокеты в TIME_WAIT.
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        UseProxy = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(40),
    };

    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private readonly EngineKeys? _keys;

    /// <param name="keys">
    /// Пароли движка; <c>null</c> — взять из конфига работающего движка
    /// (<see cref="EngineKeys.Current"/>). С 27.09 Clash API под секретом,
    /// и запрос без него получает 401.
    /// </param>
    public ClashApi(string? listen = null, HttpClient? http = null, EngineKeys? keys = null)
    {
        Address = listen ?? EnginePorts.CurrentClashListen();
        _ownsClient = false;
        _keys = keys ?? EngineKeys.Current();

        _http = http ?? SharedHttp;
    }

    public string Address { get; }

    private string Root => $"http://{Address}";

    /// <summary>
    /// Отправляет запрос с секретом. Заголовок — на запрос, а не на клиент:
    /// клиент у сторожа общий на все разговоры с движком.
    /// </summary>
    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, HttpContent? content, CancellationToken cancellationToken) =>
        SendAsync(method, url, content, HttpCompletionOption.ResponseContentRead, cancellationToken);

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string url,
        HttpContent? content,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        EngineKeys.Authorize(request, _keys);
        return await _http.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Отзывается ли движок вообще.</summary>
    public async Task<bool> AliveAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, $"{Root}/version", null, cancellationToken).ConfigureAwait(false);

            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Просит движок замерить свой выход; <c>null</c> — не отозвался.
    /// </summary>
    /// <param name="tag">Тег выхода ровно как в конфиге.</param>
    public async Task<TimeSpan?> MeasureAsync(
        string tag,
        string url,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        (await MeasureDetailedAsync(tag, url, timeout, cancellationToken).ConfigureAwait(false)).Delay;

    /// <summary>
    /// Просит движок замерить свой выход, отличая отказ самого прокси (<see cref="ClashMeasureStatus.ServerFailed"/>)
    /// от недоступности локального Clash API (<see cref="ClashMeasureStatus.ApiUnavailable"/>).
    /// </summary>
    /// <remarks>
    /// При остановке или падении <c>sing-box</c> локальный порт <c>127.0.0.1:9090</c> мгновенно
    /// отвечает отказом соединения; если принимать это за отказ прокси-сервера, фоновый перебор
    /// за секунду пролетает по всей подписке и отравляет <c>server-health.json</c> ложными промахами
    /// (отчёт NZ-4B40E9, 17.12).
    /// </remarks>
    public async Task<ClashMeasureResult> MeasureDetailedAsync(
        string tag,
        string url,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            var query = $"{Root}/proxies/{Uri.EscapeDataString(tag)}/delay"
                + $"?timeout={(int)timeout.TotalMilliseconds}"
                + $"&url={Uri.EscapeDataString(url)}";

            // Страховочный потолок поверх timeout самого sing-box: если Clash API зависнет
            // без ответа, не ждём 100 с HttpClient.Timeout, а возвращаем ApiUnavailable.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout + TimeSpan.FromSeconds(3));

            using var response = await SendAsync(HttpMethod.Get, query, null, limit.Token).ConfigureAwait(false);

            // 401/403 — перезапустился движок с новым секретом или на порту чужой слушатель;
            // 404 — тега нет в текущем конфиге. В обоих случаях сам прокси не проверялся.
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                return new ClashMeasureResult(ClashMeasureStatus.ApiUnavailable, null);

            var body = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);

            // Неудачный замер приходит с HTTP 5xx/504 и телом {"message":"Timeout"}.
            if (!response.IsSuccessStatusCode)
                return new ClashMeasureResult(ClashMeasureStatus.ServerFailed, null);

            return JsonNode.Parse(body)?["delay"]?.GetValue<int>() is { } ms
                ? new ClashMeasureResult(ClashMeasureStatus.Ok, TimeSpan.FromMilliseconds(ms))
                : new ClashMeasureResult(ClashMeasureStatus.ServerFailed, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Прерванный замер — не отказ сервера: иначе ThroughEngineAsync
            // записывал бы в кэш здоровья «не отвечает» для всех оставшихся.
            throw;
        }
        catch (Exception)
        {
            // Отказ сокета (Connection refused), обрыв ответа Clash API при выходе sing-box
            // или таймаут локального HTTP-запроса — сам движок не ответил, не прокси.
            return new ClashMeasureResult(ClashMeasureStatus.ApiUnavailable, null);
        }
    }

    /// <summary>Из каких выходов состоит группа; <c>null</c> — движок не отозвался.</summary>
    /// <remarks>
    /// Замер всей группы одним запросом (/group/…/delay) здесь нарочно
    /// не используется: движок бьёт по всем выходам разом. 28.09 я так
    /// замерил селектор из 42 выходов, 26 из них — один вход Trust с одним
    /// ключом, и владелец увидел, что Trust лёг. Меряем по одному, с потолком
    /// на вход (<see cref="MeasureGentlyDetailedAsync"/>).
    /// </remarks>
    public async Task<IReadOnlyList<string>?> MembersAsync(string group, CancellationToken cancellationToken)
    {
        try
        {
            using var info = await SendAsync(
                HttpMethod.Get, $"{Root}/proxies/{Uri.EscapeDataString(group)}", null, cancellationToken).ConfigureAwait(false);

            if (!info.IsSuccessStatusCode)
                return null;

            return (JsonNode.Parse(await info.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))?["all"] as JsonArray)?
                .Select(n => n?.GetValue<string>())
                .OfType<string>()
                .ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Меряет выходы руками движка, бережно к продавцам, передаёт полный <see cref="ClashMeasureResult"/>
    /// и прекращает новые запросы, если локальный Clash API перестал отвечать.
    /// </summary>
    /// <remarks>
    /// Не больше <paramref name="perEntry"/> проверок разом на один вход
    /// (адрес и порт сервера) и не больше <paramref name="total"/> всего.
    /// У многих продавцов ограничено число одновременных подключений на ключ,
    /// а у Trust все страны сидят на одном входе с одним ключом — залп
    /// из двух десятков проверок для него выглядит как злоупотребление.
    /// Процесса на сервер, как у пробника, при этом не нужно — это и есть
    /// выигрыш во времени.
    /// </remarks>
    /// <param name="servers">Тег выхода и вход, к которому он подключается.</param>
    public async Task MeasureGentlyDetailedAsync(
        IReadOnlyList<(string Tag, string Entry)> servers,
        string url,
        TimeSpan timeout,
        Action<string, ClashMeasureResult> onResult,
        CancellationToken cancellationToken,
        int perEntry = 1,
        int total = 8)
    {
        using var all = new SemaphoreSlim(total);
        int apiUnavailable = 0;

        var byEntry = servers
            .GroupBy(s => s.Entry, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, _ => new SemaphoreSlim(perEntry), StringComparer.OrdinalIgnoreCase);

        try
        {
            await Task.WhenAll(servers.Select(async server =>
            {
                var entry = byEntry[server.Entry];

                await entry.WaitAsync(cancellationToken).ConfigureAwait(false);

                try
                {
                    await all.WaitAsync(cancellationToken).ConfigureAwait(false);

                    try
                    {
                        ClashMeasureResult result;

                        if (Volatile.Read(ref apiUnavailable) != 0)
                        {
                            result = new ClashMeasureResult(ClashMeasureStatus.ApiUnavailable, null);
                        }
                        else
                        {
                            result = await MeasureDetailedAsync(server.Tag, url, timeout, cancellationToken).ConfigureAwait(false);
                            if (result.IsApiUnavailable)
                                Volatile.Write(ref apiUnavailable, 1);
                        }

                        onResult(server.Tag, result);
                    }
                    finally
                    {
                        all.Release();
                    }
                }
                finally
                {
                    entry.Release();
                }
            })).ConfigureAwait(false);
        }
        finally
        {
            foreach (var semaphore in byEntry.Values)
                semaphore.Dispose();
        }
    }

    /// <summary>
    /// Переключает группу на указанный выход.
    /// </summary>
    /// <remarks>
    /// Мгновенно и без перезапуска: это и есть способ попробовать выход,
    /// не трогая настроек. Правка <c>PreferredServer</c> требует пересборки
    /// конфига и перезапуска движков, то есть обрыва всего трафика на полминуты
    /// — цена, несоразмерная слову «попробовать».
    /// </remarks>
    public async Task<bool> SelectAsync(string group, string tag, CancellationToken cancellationToken)
    {
        try
        {
            // Байтами, а не строкой с кодировкой. StringContent дописывает
            // к типу «; charset=utf-8», и Clash API движка отвечал на это
            // кодом 400 — при совершенно верном теле. Ловилось на тегах
            // с флагами стран: «🇫🇮 Финляндия» не выбирался вовсе, а причина
            // выглядела как «сервер не existует».
            using var body = new ByteArrayContent(Encoding.UTF8.GetBytes(
                new JsonObject { ["name"] = tag }.ToJsonString()));

            body.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            using var response = await SendAsync(HttpMethod.Put,
                $"{Root}/proxies/{Uri.EscapeDataString(group)}", body, cancellationToken).ConfigureAwait(false);

            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Переключает основной селектор <c>auto</c> и синхронно зеркалирует выбор
    /// в селекторе локального прокси (<see cref="SingBoxOptions.ProxyExitTag"/>),
    /// если тот присутствует в текущем конфиге и содержит этот выход.
    /// </summary>
    public async Task<bool> SelectWithProxyMirrorAsync(string tag, CancellationToken cancellationToken)
    {
        if (!await SelectAsync("auto", tag, cancellationToken).ConfigureAwait(false))
            return false;

        try
        {
            var mirror = await MembersAsync(SingBoxOptions.ProxyExitTag, cancellationToken).ConfigureAwait(false);
            if (mirror is not null && mirror.Contains(tag, StringComparer.Ordinal))
                await SelectAsync(SingBoxOptions.ProxyExitTag, tag, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Ошибка зеркала локального прокси не отменяет уже выполненный перевод auto.
        }

        return true;
    }

    /// <summary>
    /// Ставит режим Clash (<c>PATCH /configs</c>); <c>true</c> — движок принял.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Режим у нас — рычаг для правил DNS (<see cref="SingBoxOptions.DnsTcpMode"/>):
    /// маршруты его не смотрят, и смена режима трогает только их. Имя режима —
    /// любое из названных в правилах: движок собирает список сам
    /// (<c>mode-list</c>), опыт 20.10 — <c>204</c>, в журнале
    /// «clash-mode: updated mode».
    /// </para>
    /// <para>
    /// Перезапуск движка режим по умолчанию <b>не</b> возвращает, если в конфиге
    /// есть файл кэша (память подставных адресов, MASQUE): sing-box хранит там
    /// режим и выбор селекторов и при запуске ставит их обратно. Опыт 08.11
    /// отдельным движком: <c>Rule</c> → <c>dns-spare</c> → <c>Kill</c> → новый
    /// запуск — <c>dns-spare</c>. Прежде здесь было написано обратное, и надзор
    /// на это полагался (обсуждение №55): см. <see cref="ModeAsync"/>.
    /// </para>
    /// </remarks>
    public async Task<bool> SetModeAsync(string mode, CancellationToken cancellationToken)
    {
        try
        {
            using var body = new ByteArrayContent(Encoding.UTF8.GetBytes(
                new JsonObject { ["mode"] = mode }.ToJsonString()));

            body.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            using var response = await SendAsync(HttpMethod.Patch, $"{Root}/configs", body, cancellationToken).ConfigureAwait(false);

            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Читает полный JSON активных соединений <c>GET /connections</c> (для наблюдения на Linux).</summary>
    public async Task<string?> ReadConnectionsJsonAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(5));

            using var response = await SendAsync(
                HttpMethod.Get, $"{Root}/connections", null, limit.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return null;

            return await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Закрывает все текущие соединения движка (<c>DELETE /connections</c>);
    /// <c>true</c> — движок принял запрос.
    /// </summary>
    /// <remarks>
    /// После выхода из сна / Modern Standby в sing-box могут часами висеть
    /// полуоткрытые соединения, начатые до сна (наблюдалось 10.12: соединения
    /// висели 103m43s до ручной остановки движка). Сброс через Clash API
    /// рвёт только старые потоки, не перезапуская процесс и не трогая TUN и FakeIP.
    /// Проверено 10.12 на sing-box 1.14.6-extended-2.7.4: отвечает <c>204 No Content</c>.
    /// </remarks>
    public async Task<bool> CloseAllConnectionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Delete, $"{Root}/connections", null, cancellationToken)
                .ConfigureAwait(false);

            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Последний удачный замер каждого выхода, как его помнит движок;
    /// <c>null</c> — движок не ответил.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Одним запросом и без единой проверки: движок сам хранит итог каждого
    /// замера — автоподбора по его интервалу, /delay сторожа и окна. Поэтому
    /// читать это можно хоть каждые несколько секунд, продавцы не заметят.
    /// </para>
    /// <para>
    /// Только удачные: неудачный замер sing-box не записывает, а стирает
    /// прежний. Отсутствие записи не значит «не отвечает» — могли и не мерить.
    /// Замер 30.09: при выбранном руками сервере автоподбор движком
    /// не используется и не мерится вовсе — последний его замер был сделан
    /// при запуске движка, за 41 минуту до вопроса, при интервале в минуту.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, (double Ms, DateTimeOffset At)>?> HistoryAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, $"{Root}/proxies", null, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return null;

            var proxies = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))?["proxies"] as JsonObject;
            var found = new Dictionary<string, (double, DateTimeOffset)>(StringComparer.Ordinal);

            if (proxies is null)
                return found;

            foreach (var (tag, node) in proxies)
            {
                if ((node?["history"] as JsonArray)?.LastOrDefault() is not { } last)
                    continue;

                int delay = last["delay"]?.GetValue<int>() ?? 0;
                var time = last["time"]?.GetValue<string>();

                if (delay <= 0 || time is null || !DateTimeOffset.TryParse(time, out var at))
                    continue;

                found[tag] = (delay, at);
            }

            return found;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Сколько движок провёз с запуска (байтами) и сколько соединений активно прямо сейчас;
    /// <c>null</c> — движок не ответил.
    /// </summary>
    /// <remarks>
    /// Читается тем же потоковым <see cref="Utf8JsonReader"/> без построения DOM,
    /// поэтому не создаёт лишней нагрузки на GC даже при сотнях соединений.
    /// </remarks>
    public async Task<ClashTrafficSnapshot?> TrafficSnapshotAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(
                HttpMethod.Get, $"{Root}/connections", null, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await ReadTrafficSnapshotStreamAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static async Task<ClashTrafficSnapshot?> ReadTrafficSnapshotStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        const int InitialBufferSize = 8 * 1024;
        const int MaxBufferSize = 4 * 1024 * 1024;
        const int MaxDrainBytes = 1024 * 1024;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(InitialBufferSize);
        int filled = 0;
        bool checkedBom = false;
        int depth = 0;
        bool rootStarted = false;
        int expecting = 0; // 0 = нет, 1 = uploadTotal, 2 = downloadTotal, 3 = connections
        bool hasUp = false;
        bool hasDown = false;
        bool inConnectionsArray = false;
        bool connectionsDone = false;
        long upVal = 0;
        long downVal = 0;
        int activeConnections = 0;
        var state = new JsonReaderState(new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });

        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), cancellationToken).ConfigureAwait(false);
                bool isFinalBlock = read == 0;
                filled += read;

                if (!checkedBom)
                {
                    if (filled < 3 && !isFinalBlock)
                        continue;

                    checkedBom = true;
                    if (filled >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                    {
                        filled -= 3;
                        if (filled > 0)
                            Buffer.BlockCopy(buffer, 3, buffer, 0, filled);
                    }
                }

                if (filled == 0 && isFinalBlock)
                    return hasUp && hasDown ? new ClashTrafficSnapshot(upVal, downVal, activeConnections) : null;

                TotalsParseStep step;
                int consumed;

                try
                {
                    step = ParseSnapshotChunk(
                        buffer.AsSpan(0, filled),
                        isFinalBlock,
                        ref state,
                        ref depth,
                        ref rootStarted,
                        ref expecting,
                        ref hasUp,
                        ref upVal,
                        ref hasDown,
                        ref downVal,
                        ref inConnectionsArray,
                        ref connectionsDone,
                        ref activeConnections,
                        out consumed);
                }
                catch (JsonException)
                {
                    return null;
                }

                if (step == TotalsParseStep.Invalid)
                    return null;

                if (step == TotalsParseStep.FoundBoth)
                {
                    if (!isFinalBlock)
                    {
                        int drained = 0;
                        while (drained < MaxDrainBytes)
                        {
                            int n = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                            if (n == 0)
                                break;
                            drained += n;
                        }
                    }

                    return new ClashTrafficSnapshot(upVal, downVal, activeConnections);
                }

                if (step == TotalsParseStep.Done || isFinalBlock)
                    return hasUp && hasDown ? new ClashTrafficSnapshot(upVal, downVal, activeConnections) : null;

                if (consumed > 0)
                {
                    int leftover = filled - consumed;
                    if (leftover > 0)
                        Buffer.BlockCopy(buffer, consumed, buffer, 0, leftover);
                    filled = leftover;
                }
                else if (filled == buffer.Length)
                {
                    if (buffer.Length >= MaxBufferSize)
                        return null;

                    int nextSize = Math.Min(buffer.Length * 2, MaxBufferSize);
                    byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
                    Buffer.BlockCopy(buffer, 0, grown, 0, filled);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = grown;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static TotalsParseStep ParseSnapshotChunk(
        ReadOnlySpan<byte> data,
        bool isFinalBlock,
        ref JsonReaderState state,
        ref int depth,
        ref bool rootStarted,
        ref int expecting,
        ref bool hasUp,
        ref long upVal,
        ref bool hasDown,
        ref long downVal,
        ref bool inConnectionsArray,
        ref bool connectionsDone,
        ref int activeConnections,
        out int consumed)
    {
        var reader = new Utf8JsonReader(data, isFinalBlock, state);

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    if (!rootStarted && depth == 0)
                        rootStarted = true;
                    else if (depth == 2 && inConnectionsArray)
                        activeConnections++;

                    depth++;
                    if (depth == 2)
                        expecting = 0;
                    break;

                case JsonTokenType.StartArray:
                    if (!rootStarted && depth == 0)
                    {
                        consumed = (int)reader.BytesConsumed;
                        state = reader.CurrentState;
                        return TotalsParseStep.Invalid;
                    }

                    if (depth == 1 && expecting == 3)
                    {
                        inConnectionsArray = true;
                        expecting = 0;
                    }
                    else if (depth == 1)
                    {
                        expecting = 0;
                    }

                    depth++;
                    break;

                case JsonTokenType.EndObject:
                    depth--;
                    if (rootStarted && depth == 0)
                    {
                        consumed = (int)reader.BytesConsumed;
                        state = reader.CurrentState;
                        return TotalsParseStep.Done;
                    }

                    break;

                case JsonTokenType.EndArray:
                    depth--;
                    if (depth == 1 && inConnectionsArray)
                    {
                        inConnectionsArray = false;
                        connectionsDone = true;
                        if (hasUp && hasDown)
                        {
                            consumed = (int)reader.BytesConsumed;
                            state = reader.CurrentState;
                            return TotalsParseStep.FoundBoth;
                        }
                    }

                    break;

                case JsonTokenType.PropertyName:
                    if (depth == 1)
                    {
                        if (reader.ValueTextEquals("uploadTotal"u8))
                            expecting = 1;
                        else if (reader.ValueTextEquals("downloadTotal"u8))
                            expecting = 2;
                        else if (reader.ValueTextEquals("connections"u8))
                            expecting = 3;
                        else
                            expecting = 0;
                    }

                    break;

                case JsonTokenType.Number:
                    if (depth == 1 && expecting is 1 or 2)
                    {
                        if (expecting == 1 && reader.TryGetInt64(out long u))
                        {
                            upVal = u;
                            hasUp = true;
                        }
                        else if (expecting == 2 && reader.TryGetInt64(out long d))
                        {
                            downVal = d;
                            hasDown = true;
                        }

                        expecting = 0;

                        if (hasUp && hasDown && connectionsDone)
                        {
                            consumed = (int)reader.BytesConsumed;
                            state = reader.CurrentState;
                            return TotalsParseStep.FoundBoth;
                        }
                    }

                    break;

                case JsonTokenType.Null:
                    if (depth == 1 && expecting == 3)
                    {
                        connectionsDone = true;
                        expecting = 0;
                        if (hasUp && hasDown)
                        {
                            consumed = (int)reader.BytesConsumed;
                            state = reader.CurrentState;
                            return TotalsParseStep.FoundBoth;
                        }
                    }
                    else if (depth == 1)
                    {
                        expecting = 0;
                    }

                    break;

                default:
                    if (depth == 1)
                        expecting = 0;
                    break;
            }
        }

        consumed = (int)reader.BytesConsumed;
        state = reader.CurrentState;
        return TotalsParseStep.NeedMore;
    }

    /// <summary>
    /// Сколько движок провёз с запуска: отдано и получено, байтами;
    /// <c>null</c> — не ответил.
    /// </summary>
    /// <remarks>
    /// Итоги <c>/connections</c> — счётчик движка, а не сумма живых соединений:
    /// закрытые в нём остаются. Ответ несёт и сами соединения (замер 19.10:
    /// 18 соединений — 8,7 КБ), их здесь не разбираем.
    /// </remarks>
    public async Task<(long Up, long Down)?> TotalsAsync(CancellationToken cancellationToken)
    {
        try
        {
            // ResponseHeadersRead + потоковый Utf8JsonReader: на «Главной» опрос идёт раз в 2 с,
            // а /connections несёт сотни объектов соединений — не строим JsonDocument и не буферизуем
            // весь массив соединений в память ради двух корневых чисел uploadTotal / downloadTotal.
            using var response = await SendAsync(
                HttpMethod.Get, $"{Root}/connections", null, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await ReadTotalsStreamAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private enum TotalsParseStep
    {
        NeedMore,
        FoundBoth,
        Done,
        Invalid,
    }

    /// <summary>
    /// Извлекает корневые <c>uploadTotal</c> и <c>downloadTotal</c> из потока JSON <c>/connections</c>
    /// без построения DOM (<see cref="JsonDocument"/>), используя пул буферов и <see cref="Utf8JsonReader"/>.
    /// </summary>
    internal static async Task<(long Up, long Down)?> ReadTotalsStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        const int InitialBufferSize = 8 * 1024;
        const int MaxBufferSize = 4 * 1024 * 1024;
        const int MaxDrainBytes = 1024 * 1024;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(InitialBufferSize);
        int filled = 0;
        bool checkedBom = false;
        int depth = 0;
        bool rootStarted = false;
        int expecting = 0; // 0 = нет, 1 = uploadTotal, 2 = downloadTotal
        bool hasUp = false;
        bool hasDown = false;
        long upVal = 0;
        long downVal = 0;
        var state = new JsonReaderState(new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });

        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), cancellationToken).ConfigureAwait(false);
                bool isFinalBlock = read == 0;
                filled += read;

                // Снимаем UTF-8 BOM (если встретился в самом начале потока).
                // Если поток отдаёт по 1–2 байта, добираем минимум 3 байта до первого Utf8JsonReader.Read().
                if (!checkedBom)
                {
                    if (filled < 3 && !isFinalBlock)
                        continue;

                    checkedBom = true;
                    if (filled >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                    {
                        filled -= 3;
                        if (filled > 0)
                            Buffer.BlockCopy(buffer, 3, buffer, 0, filled);
                    }
                }

                if (filled == 0 && isFinalBlock)
                    return hasUp && hasDown ? (upVal, downVal) : null;

                TotalsParseStep step;
                int consumed;

                try
                {
                    step = ParseTotalsChunk(
                        buffer.AsSpan(0, filled),
                        isFinalBlock,
                        ref state,
                        ref depth,
                        ref rootStarted,
                        ref expecting,
                        ref hasUp,
                        ref upVal,
                        ref hasDown,
                        ref downVal,
                        out consumed);
                }
                catch (JsonException)
                {
                    return null;
                }

                if (step == TotalsParseStep.Invalid)
                    return null;

                if (step == TotalsParseStep.FoundBoth)
                {
                    // Дочитываем хвост ответа в пуловой буфер (без аллокаций), чтобы HTTP/1.1
                    // keep-alive сокет вернулся в пул и не переоткрывался каждые 2 секунды.
                    if (!isFinalBlock)
                    {
                        int drained = 0;
                        while (drained < MaxDrainBytes)
                        {
                            int n = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                            if (n == 0)
                                break;
                            drained += n;
                        }
                    }

                    return (upVal, downVal);
                }

                if (step == TotalsParseStep.Done)
                    return hasUp && hasDown ? (upVal, downVal) : null;

                if (isFinalBlock)
                    return hasUp && hasDown ? (upVal, downVal) : null;

                if (consumed > 0)
                {
                    int leftover = filled - consumed;
                    if (leftover > 0)
                        Buffer.BlockCopy(buffer, consumed, buffer, 0, leftover);
                    filled = leftover;
                }
                else if (filled == buffer.Length)
                {
                    // Один JSON-токен длиннее текущего буфера — расширяем буфер до лимита.
                    if (buffer.Length >= MaxBufferSize)
                        return null;

                    int nextSize = Math.Min(buffer.Length * 2, MaxBufferSize);
                    byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
                    Buffer.BlockCopy(buffer, 0, grown, 0, filled);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = grown;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static TotalsParseStep ParseTotalsChunk(
        ReadOnlySpan<byte> data,
        bool isFinalBlock,
        ref JsonReaderState state,
        ref int depth,
        ref bool rootStarted,
        ref int expecting,
        ref bool hasUp,
        ref long upVal,
        ref bool hasDown,
        ref long downVal,
        out int consumed)
    {
        var reader = new Utf8JsonReader(data, isFinalBlock, state);

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    if (!rootStarted && depth == 0)
                        rootStarted = true;
                    depth++;
                    expecting = 0;
                    break;

                case JsonTokenType.StartArray:
                    if (!rootStarted && depth == 0)
                    {
                        consumed = (int)reader.BytesConsumed;
                        state = reader.CurrentState;
                        return TotalsParseStep.Invalid;
                    }

                    depth++;
                    expecting = 0;
                    break;

                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    depth--;
                    expecting = 0;
                    if (rootStarted && depth == 0)
                    {
                        consumed = (int)reader.BytesConsumed;
                        state = reader.CurrentState;
                        return TotalsParseStep.Done;
                    }

                    break;

                case JsonTokenType.PropertyName:
                    if (depth == 1)
                    {
                        if (reader.ValueTextEquals("uploadTotal"u8))
                            expecting = 1;
                        else if (reader.ValueTextEquals("downloadTotal"u8))
                            expecting = 2;
                        else
                            expecting = 0;
                    }
                    else
                    {
                        expecting = 0;
                    }

                    break;

                case JsonTokenType.Number:
                    if (depth == 1 && expecting != 0)
                    {
                        if (expecting == 1 && reader.TryGetInt64(out long u))
                        {
                            upVal = u;
                            hasUp = true;
                        }
                        else if (expecting == 2 && reader.TryGetInt64(out long d))
                        {
                            downVal = d;
                            hasDown = true;
                        }

                        expecting = 0;

                        if (hasUp && hasDown)
                        {
                            consumed = (int)reader.BytesConsumed;
                            state = reader.CurrentState;
                            return TotalsParseStep.FoundBoth;
                        }
                    }

                    break;

                default:
                    if (depth == 1)
                        expecting = 0;
                    break;
            }
        }

        consumed = (int)reader.BytesConsumed;
        state = reader.CurrentState;
        return TotalsParseStep.NeedMore;
    }

    /// <summary>Какой режим Clash стоит сейчас (<c>GET /configs</c>); <c>null</c> — движок не ответил.</summary>
    /// <remarks>
    /// Нужен затем, чтобы не считать режим заводским после перезапуска: с файлом
    /// кэша движок поднимается с прежним (<see cref="SetModeAsync"/>).
    /// </remarks>
    public async Task<string?> ModeAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, $"{Root}/configs", null, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return null;

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            return JsonNode.Parse(body)?["mode"]?.GetValue<string>();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>На что сейчас указывает группа; <c>null</c> — не выяснилось.</summary>
    public async Task<string?> SelectedAsync(string group, CancellationToken cancellationToken)
    {
        var (ok, now) = await TrySelectedAsync(group, cancellationToken).ConfigureAwait(false);
        return ok ? now : null;
    }

    /// <summary>
    /// Различает отказ запроса (<c>Ok = false</c>) и успешный ответ с пустым <c>now</c>
    /// (группа автоподбора ещё не закончила первый замер).
    /// </summary>
    internal async Task<(bool Ok, string? Now)> TrySelectedAsync(string group, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(
                HttpMethod.Get, $"{Root}/proxies/{Uri.EscapeDataString(group)}", null, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return (false, null);

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var now = JsonNode.Parse(body)?["now"]?.GetValue<string>();
            return (true, string.IsNullOrWhiteSpace(now) ? null : now);
        }
        catch (Exception)
        {
            return (false, null);
        }
    }

    /// <summary>
    /// Проба задержки выхода с различением трёх исходов: <c>true</c> — 2xx,
    /// <c>false</c> — HTTP-ошибка движка, <c>null</c> — Clash API не ответил.
    /// </summary>
    internal async Task<bool?> ProbeDelayStatusAsync(
        string tag,
        string url,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            var query = $"{Root}/proxies/{Uri.EscapeDataString(tag)}/delay"
                + $"?timeout={(int)timeout.TotalMilliseconds}"
                + $"&url={Uri.EscapeDataString(url)}";

            using var response = await SendAsync(HttpMethod.Get, query, null, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
            _http.Dispose();
    }
}
using NetZapret.Core;
using NetZapret.Subscriptions;

namespace NetZapret.Proxy;

/// <summary>
/// Замер всех серверов — «Замерить все» на вкладке VPN и тот же замер
/// при запуске программы.
/// </summary>
/// <remarks>
/// <para>
/// До 07.10 жил в окне вкладки, и замерить серверы мог только человек,
/// открывший её. Владелец 07.10: «добавь возможность включить это
/// в настройках впн» — замер при запуске (<c>AppSettings.MeasureOnStart</c>);
/// звать его надо и без вкладки, поэтому он здесь.
/// </para>
/// <para>
/// Продавцов не бить залпом (CLAUDE.md, «Туннель и серверы»): у Trust все
/// страны — один вход с одним ключом, и пачка из 16–26 проверок разом
/// закрывала его на минуту. Работающий движок меряет свои выходы сам —
/// на вход не больше <see cref="PerEntry"/> разом, всего не больше восьми
/// (<see cref="ClashApi.MeasureGentlyDetailedAsync"/>). Пробнику — до восьми серверов
/// разом без оглядки на вход: волны по два с входа владелец 07.10 вернул
/// назад как слишком медленные.
/// </para>
/// </remarks>
public static class ServerSweep
{
    /// <summary>
    /// Общий координатор ручного замера вкладки VPN и фонового замера при запуске
    /// (<c>StartupSweep</c>): не даёт двум замерам идти параллельно.
    /// </summary>
    public static SweepCoordinator Coordinator { get; } = new();

    /// <summary>Проверок одного входа разом — у замера руками движка.</summary>
    /// <remarks>
    /// Было по одному; владелец 07.10: «на двух он стабильно работал, просто
    /// не надо перебарщивать» — Trust держит две проверки разом. Вход ронял
    /// не «Замерить все» по двое, а пачка общего замера движка по всем
    /// двадцати серверам Trust раз в минуту вместе с «лучшим из двух»
    /// (12:57, см. Ping).
    /// </remarks>
    public const int PerEntry = 2;

    /// <summary>
    /// Меряет серверы и пишет замеры в <paramref name="health"/>; сохраняет в конце.
    /// </summary>
    /// <param name="servers">Замеряемые пробником (<see cref="ProxyServer.IsMeasurable"/>), с тегами пула.</param>
    /// <param name="singBox">Путь к sing-box для пробника.</param>
    /// <param name="engineRunning">Работает ли движок туннеля — тогда свои выходы меряет он.</param>
    /// <param name="onMeasured">Тег замеренного — по мере готовности, из любого потока.</param>
    /// <param name="settings">
    /// Адрес проверки (<see cref="Ping"/>) и фрагментация;
    /// <c>null</c> — значения по умолчанию.
    /// </param>
    /// <returns>Сколько серверов ответило.</returns>
    /// <exception cref="OperationCanceledException">Замер прерван; замеренное не сохраняется.</exception>
    public static async Task<int> RunAsync(
        IReadOnlyList<ProxyServer> servers,
        string singBox,
        bool engineRunning,
        ServerHealthCache health,
        Action<string>? onMeasured,
        CancellationToken cancellationToken,
        AppSettings? settings = null,
        string selectorGroup = "auto",
        Action<string, bool>? onRealityMlkemChanged = null)
    {
        settings ??= new AppSettings();

        var url = Ping.UrlOf(settings);

        // Сколько ждать ответа сервера, прежде чем счесть его неработающим
        // (владелец 07.10: «какой потолок проверки… давай в настройки»).
        var timeout = Ping.TimeoutOf(settings);

        var sync = new object();
        var knownMlkem = health.RealityMlkemTags();
        bool autoMlkem = settings.RealityMlkemAuto && !settings.RealityMlkem;

        void Record(string tag, bool success, double? latencyMs, bool? realityMlkem = null)
        {
            // Прерванный замер — не «не отвечает».
            if (cancellationToken.IsCancellationRequested)
                return;

            bool changed = false;

            lock (sync)
            {
                if (realityMlkem is { } used)
                {
                    bool had = knownMlkem.Contains(tag);
                    if (used != had)
                    {
                        if (used)
                            knownMlkem.Add(tag);
                        else
                            knownMlkem.Remove(tag);
                        changed = true;
                    }
                }

                health.Set(new ServerHealth
                {
                    Tag = tag,
                    Success = success,
                    LatencyMs = latencyMs,
                    CheckedAt = DateTimeOffset.Now,
                    RealityMlkem = realityMlkem,
                });
            }

            if (changed && realityMlkem is { } next)
                onRealityMlkemChanged?.Invoke(tag, next);

            onMeasured?.Invoke(tag);
        }

        var rest = servers;
        var failedRealityInEngine = new List<ProxyServer>();

        // Движок поднят — всё, что лежит в конфиге, меряет сам движок: без
        // процесса на сервер, как у пробника (владелец 28.09: «ускорь проверку
        // ключей»). Пробнику остаётся то, чего в движке нет.
        if (engineRunning)
        {
            using var api = new ClashApi();

            if (await api.MembersAsync(selectorGroup, cancellationToken).ConfigureAwait(false) is { } members)
            {
                var inEngine = members.ToHashSet(StringComparer.Ordinal);
                var byTag = servers.Where(s => inEngine.Contains(s.Tag))
                    .GroupBy(s => s.Tag, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

                rest = servers.Where(s => !inEngine.Contains(s.Tag)).ToList();
                var fallbackToProbe = new List<ProxyServer>();

                await api.MeasureGentlyDetailedAsync(
                    servers.Where(s => inEngine.Contains(s.Tag)).Select(s => (s.Tag, Entry(s))).ToList(),
                    url,
                    timeout,
                    (tag, result) =>
                    {
                        // Движок остановился или Clash API перестал отвечать посреди замера —
                        // не пишем промах в server-health.json, а отдаём сервер отдельному пробнику.
                        if (result.IsApiUnavailable)
                        {
                            if (byTag.TryGetValue(tag, out var unavailable))
                            {
                                lock (sync)
                                    fallbackToProbe.Add(unavailable);
                            }

                            return;
                        }

                        // В режиме автовыбора ML-KEM молчащий в движке сервер REALITY
                        // мог отказать именно из-за постквантового ключа (или его отсутствия):
                        // отложим запись промаха и перепроверим пробником в обратном режиме.
                        if (!result.IsOk && autoMlkem
                            && byTag.TryGetValue(tag, out var server)
                            && server.Security.Equals("reality", StringComparison.OrdinalIgnoreCase))
                        {
                            lock (sync)
                                failedRealityInEngine.Add(server);
                            return;
                        }

                        Record(tag, result.IsOk, result.Delay?.TotalMilliseconds);
                    },
                    cancellationToken,
                    perEntry: PerEntry).ConfigureAwait(false);

                if (fallbackToProbe.Count > 0)
                    rest = [.. rest, .. fallbackToProbe];
            }
        }

        // Остановлен посреди замера движком — дальше не идём, и итог не сохраняем:
        // это решает зовущий («Остановить» сохраняет замеренное, уход с вкладки — нет).
        cancellationToken.ThrowIfCancellationRequested();

        var probe = new ProxyProbe(singBox);

        // Выбранный адрес проверки — первым, прочие — запасом: отказ одного
        // адреса не должен выглядеть отказом сервера.
        var defaults = new ProbeOptions();

        // Потолок ожидания сервера — тот же, что у движка; пробнику сверху —
        // время поднять свой sing-box, сервер тут ни при чём.
        var options = defaults with
        {
            LogLevel = "warn",
            ConnectivityUrls = [url, .. defaults.ConnectivityUrls.Where(u => !string.Equals(u, url, StringComparison.OrdinalIgnoreCase))],
            Fragment = settings.TlsFragment,
            RealityMlkem = settings.RealityMlkem,
            RealityMlkemAuto = settings.RealityMlkemAuto,
            KnownRealityMlkem = new HashSet<string>(knownMlkem, StringComparer.Ordinal),
            RequestTimeout = timeout,
            TotalTimeout = defaults.StartupTimeout + timeout,
        };

        // Пробнику — все разом, до восьми одновременно (ProbeOptions.Parallelism),
        // без оглядки на вход. С 07.10 (a931cc9) он шёл волнами, не больше двух
        // с входа, и двадцать серверов Trust мерились десятью волнами; владелец
        // в тот же вечер: «верни проверку как была, а то 2 за раз это очень
        // медленно». Что восемь разом закрывают вход Trust, не замерено:
        // закрывали 16–26 (28.09).
        // Чистим каталог проб один раз в начале прогона, чтобы повторные подволны
        // (tryWithMlkem / tryWithoutMlkem) не стирали журналы неудач первой волны.
        if (!options.KeepArtifacts && (rest.Count > 0 || failedRealityInEngine.Count > 0))
            await Task.Run(() => ProxyProbe.CleanWorkDirectory(options.WorkDirectory), CancellationToken.None).ConfigureAwait(false);

        if (rest.Count > 0)
        {
            await probe.RunManyAsync(
                rest,
                options,
                result => Record(result.ServerTag, result.Success, result.Latency?.TotalMilliseconds, result.RealityMlkemUsed),
                cancellationToken,
                cleanWorkDirectory: false).ConfigureAwait(false);
        }

        // Перепроверка молчавших в движке серверов REALITY в обратном режиме ML-KEM.
        if (failedRealityInEngine.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var tryWithMlkem = failedRealityInEngine.Where(s => !knownMlkem.Contains(s.Tag)).ToList();
            var tryWithoutMlkem = failedRealityInEngine.Where(s => knownMlkem.Contains(s.Tag)).ToList();

            if (tryWithMlkem.Count > 0)
            {
                await probe.RunManyAsync(
                    tryWithMlkem,
                    options with { RealityMlkem = true, RealityMlkemAuto = false, KnownRealityMlkem = null },
                    result => Record(result.ServerTag, result.Success, result.Latency?.TotalMilliseconds,
                        result.Success ? true : null),
                    cancellationToken,
                    cleanWorkDirectory: false).ConfigureAwait(false);
            }

            if (tryWithoutMlkem.Count > 0)
            {
                await probe.RunManyAsync(
                    tryWithoutMlkem,
                    options with { RealityMlkem = false, RealityMlkemAuto = false, KnownRealityMlkem = null },
                    result => Record(result.ServerTag, result.Success, result.Latency?.TotalMilliseconds,
                        result.Success ? false : null),
                    cancellationToken,
                    cleanWorkDirectory: false).ConfigureAwait(false);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        health.Save();

        return servers.Count(s => health.Find(s.Tag) is { Success: true });
    }

    /// <summary>
    /// Меряет выходы руками работающего движка — тех, кого пробник не берёт.
    /// </summary>
    /// <remarks>
    /// У MASQUE (WARP) учётная запись лежит в кэше движка, а файл занят им же,
    /// и отдельный экземпляр обязан регистрироваться заново — дозвониться ему
    /// для этого не через что. Движок же меряет свой выход сам, и меряет именно
    /// тот, через который пойдёт трафик. Движок не работает — мерить нечем.
    /// </remarks>
    public static async Task ThroughEngineAsync(
        IEnumerable<ProxyServer> servers,
        ServerHealthCache health,
        CancellationToken cancellationToken,
        AppSettings? settings = null)
    {
        var list = servers.ToList();

        if (list.Count == 0)
            return;

        settings ??= new AppSettings();

        using var api = new ClashApi();

        if (!await api.AliveAsync(cancellationToken).ConfigureAwait(false))
            return;

        foreach (var server in list)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = await api.MeasureDetailedAsync(server.Tag, Ping.UrlOf(settings), TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            // Движок остановился посреди замера — не списываем отказ Clash API в промах сервера.
            if (result.IsApiUnavailable)
                break;

            health.Set(new ServerHealth
            {
                Tag = server.Tag,
                Success = result.IsOk,
                LatencyMs = result.Delay?.TotalMilliseconds,
                CheckedAt = DateTimeOffset.Now,
            });
        }

        health.Save();
    }

    private static string Entry(ProxyServer server) => $"{server.Host}:{server.Port}";
}

/// <summary>
/// Координирует ручной замер вкладки VPN и фоновый замер при запуске (<c>StartupSweep</c>).
/// </summary>
/// <remarks>
/// <para>
/// Отчёт NZ-F03E89 (22.12.2026): без общей координации фоновый замер при запуске и ручной
/// замер со вкладки VPN шли одновременно — били подписку двойным залпом и сталкивались на
/// локальных портах и файлах пробника.
/// </para>
/// <para>
/// Приоритет у человека: ручной замер немедленно отменяет активный фоновый и дожидается
/// завершения его процессов <c>sing-box</c>; фоновый при уже идущем или ожидающем ручном
/// (либо другом фоновом) просто пропускается, не вставая в очередь на повторный залп.
/// </para>
/// </remarks>
public sealed class SweepCoordinator
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _manualPendingOrActive;
    private CancellationTokenSource? _backgroundCts;

    /// <summary>
    /// Захватывает слот для ручного замера: отменяет активный фоновый (если идёт)
    /// и дожидается освобождения слота.
    /// </summary>
    public async Task<SweepLease> BeginManualAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? bgToCancel;
        lock (_sync)
        {
            _manualPendingOrActive++;
            bgToCancel = _backgroundCts;
        }

        if (bgToCancel is not null)
        {
            try { bgToCancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_sync)
                _manualPendingOrActive--;
            throw;
        }

        return new SweepLease(this, isManual: true, linkedCts: null, cancellationToken);
    }

    /// <summary>
    /// Пытается без ожидания захватить слот для фонового замера.
    /// Возвращает <c>null</c>, если уже идёт (или ждёт) ручной замер либо другой фоновый.
    /// </summary>
    public SweepLease? TryBeginBackground(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_manualPendingOrActive > 0 || _backgroundCts is not null)
                return null;

            // Создаём linked CTS ДО захвата _gate: если cancellationToken уже освобождён
            // (ObjectDisposedException), семафор _gate не останется захваченным навсегда.
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (!_gate.Wait(0))
            {
                linked.Dispose();
                return null;
            }

            _backgroundCts = linked;
            return new SweepLease(this, isManual: false, linkedCts: linked, linked.Token);
        }
    }

    internal void Release(bool isManual, CancellationTokenSource? linkedCts)
    {
        lock (_sync)
        {
            if (isManual)
            {
                _manualPendingOrActive--;
            }
            else if (ReferenceEquals(_backgroundCts, linkedCts))
            {
                _backgroundCts = null;
            }
        }

        try
        {
            linkedCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        _gate.Release();
    }
}

/// <summary>Активный слот замера, выданный <see cref="SweepCoordinator"/>.</summary>
public sealed class SweepLease : IDisposable
{
    private SweepCoordinator? _coordinator;
    private readonly bool _isManual;
    private readonly CancellationTokenSource? _linkedCts;

    internal SweepLease(
        SweepCoordinator coordinator,
        bool isManual,
        CancellationTokenSource? linkedCts,
        CancellationToken token)
    {
        _coordinator = coordinator;
        _isManual = isManual;
        _linkedCts = linkedCts;
        Token = token;
    }

    /// <summary>Токен отмены этого замера (у фонового отменяется также при старте ручного).</summary>
    public CancellationToken Token { get; }

    public void Dispose()
    {
        var coordinator = Interlocked.Exchange(ref _coordinator, null);
        coordinator?.Release(_isManual, _linkedCts);
    }
}

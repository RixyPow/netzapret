using System.Runtime.CompilerServices;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Etw;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>
/// Сеанс наблюдения: события ядра о соединениях, решение правил по каждому
/// и запись в журнал <c>runtime\watch.log</c>.
/// </summary>
/// <remarks>
/// <para>
/// Одно на окно и <c>nz watch</c>. Прежде всё это жило в разделе окна,
/// журнала не было, а в nz наблюдения не было вовсе — консоль с ним
/// удалена 23.09 (владелец 10.10: «добавь в nz наблюдение», «пусть
/// попадает» в отчёт).
/// </para>
/// <para>
/// В журнал идёт каждое соединение, и прямое тоже, — отбор окна («только
/// туннель и десинк», одна программа) касается только показа: разбирают
/// журнал потом, и что окажется нужным, заранее не знает никто.
/// </para>
/// <para>
/// Нужны права администратора: сессия ETW ядра без них не создаётся.
/// </para>
/// </remarks>
public sealed class ConnectionWatch : IAsyncDisposable
{
    /// <summary>Журнал наблюдения относительно корня установки.</summary>
    public static string DefaultJournal => AppPaths.RuntimePath("watch.log");

    /// <summary>
    /// Предел журнала: 4 МБ и одно прошлое поколение.
    /// </summary>
    /// <remarks>
    /// Строка — около 120 байт, так что это ~35 тысяч соединений в файле,
    /// около часа браузера с десятком вкладок; вдвое — с прошлым поколением.
    /// Оба файла едут в отчёт целиком.
    /// </remarks>
    private const long JournalBytes = 4 * 1024 * 1024;

    private readonly IConnectionEventSource _source;
    private readonly EtwConnectionSource? _etw;
    private readonly LinuxConnectionSource? _linux;
    private readonly RuleEngine _engine;
    private readonly RollingLog? _journal;

    private long _total;
    private long _matched;
    private bool _disposed;

    private readonly WatchContext _context;

    /// <summary>Автопополнение маршрутов программ (13.10); <c>null</c> — не пополнять.</summary>
    private readonly ProgramRouteLearner? _learner;

    private readonly bool _includeActiveConnections;

    /// <summary>
    /// Дописано в список программы. Зовётся из потока чтения — подписчик
    /// сам переходит в свой поток.
    /// </summary>
    public event Action<ProgramLearned>? Learned;

    private ConnectionWatch(
        IConnectionEventSource source,
        RuleEngine engine,
        RollingLog? journal,
        string mode,
        WatchContext context,
        ProgramRouteLearner? learner,
        bool includeActiveConnections)
    {
        _learner = learner;
        _source = source;
        _etw = source as EtwConnectionSource;
        _linux = source as LinuxConnectionSource;
        _engine = engine;
        _journal = journal;
        _context = context;
        _includeActiveConnections = includeActiveConnections;
        Mode = mode;
    }

    /// <summary>
    /// Подставные адреса и серверы VPN из конфига движка — если движки подняты.
    /// </summary>
    /// <remarks>
    /// Конфиг от прошлого запуска лежит и при остановленных движках, а адрес
    /// 198.18.x тогда выдаёт чужой VPN-клиент (обсуждение №8) — назвать его
    /// «туннелем» значило бы соврать.
    /// </remarks>
    private static WatchContext Context(AppSettings settings)
    {
        try
        {
            var state = SupervisorState.Load(SupervisorState.DefaultPath);

            if (state is null || !state.IsSupervisorAlive() || !File.Exists(settings.ProxyConfigPath))
                return WatchContext.None;

            // Мимо ли туннеля — только в «Гибриде»: там TUN выборочный. Конфиг
            // туннеля лежит и в «Десинке» от прошлого запуска, и его сети
            // о нынешнем пути не говорят ничего.
            var (routes, excluded) = settings.Mode == OperatingMode.Selective && settings.NeedsProxy
                ? NetZapret.Proxy.TunnelEndpoints.TunRoutes(settings.ProxyConfigPath)
                : (null, []);

            return new WatchContext(
                NetZapret.Proxy.TunnelEndpoints.FakeRanges(settings.ProxyConfigPath),
                NetZapret.Proxy.TunnelEndpoints.Read(settings.ProxyConfigPath),
                routes,
                excluded,
                NetZapret.Proxy.TunnelEndpoints.FakeForEveryName(settings.ProxyConfigPath));
        }
        catch (Exception)
        {
            return WatchContext.None;
        }
    }

    /// <summary>Режим работы словами — на момент начала.</summary>
    public string Mode { get; }

    /// <summary>Сколько правил смотрится.</summary>
    public int RuleCount => _engine.RuleSet.Rules.Count;

    public long Total => Interlocked.Read(ref _total);

    public long Matched => Interlocked.Read(ref _matched);

    /// <summary>Сколько пар «адрес — имя» узнано из DNS / Clash API.</summary>
    public int NamesKnown => _etw?.DnsNames.Count ?? _linux?.NamesKnown ?? 0;

    /// <summary>Сколько событий потеряно при переполнении очереди.</summary>
    public long Dropped => _etw?.DroppedCount ?? 0;

    /// <summary>
    /// Начинает наблюдение по тем же правилам, по которым собирается конфиг.
    /// </summary>
    /// <param name="journal">Куда писать; <c>null</c> — не писать.</param>
    /// <param name="learner">Автопополнение маршрутов программ; <c>null</c> — не пополнять.</param>
    /// <param name="includeActiveConnections">
    /// Включить разовый снимок уже открытых TCP-соединений ОС в начале чтения (для <c>capture_watch</c>,
    /// чтобы видеть долгоживущие сокеты вроде YouTube SABR).
    /// </param>
    /// <exception cref="Exception">Сессия ETW не создалась — обычно нет прав администратора.</exception>
    public static ConnectionWatch Start(
        AppSettings settings,
        string? journal,
        ProgramRouteLearner? learner = null,
        bool includeActiveConnections = false)
    {
        // Оба слоя правил, как у сборки конфига: наблюдатель показывает, какое
        // правило применилось бы, и читать он обязан ровно то же. Иначе он
        // не диагностика, а источник ложных выводов.
        var engine = RuleSetLoader.LoadFor(settings);

        RuleSetExpander.Expand(engine.RuleSet, ZapretPaths.Discover()?.Root);

        IConnectionEventSource source;
        if (OperatingSystem.IsWindows())
        {
            var etw = new EtwConnectionSource(new EtwConnectionSourceOptions
            {
                SkipLoopback = true,
                ObserveDns = true,
            });
            source = etw;
        }
        else
        {
            source = new LinuxConnectionSource(skipLoopback: true);
        }

        RollingLog? log = null;

        try
        {
            if (source is EtwConnectionSource etwSource)
                etwSource.Start();

            log = journal is null ? null : new RollingLog(journal, JournalBytes, generations: 1);
            var watch = new ConnectionWatch(source, engine, log, settings.DescribeMode(), Context(settings), learner, includeActiveConnections);

            log?.AppendLine(WatchEntry.Session(DateTimeOffset.Now,
                $"{WatchEntry.Started}: режим «{watch.Mode}», правил {watch.RuleCount}, источник {source.Name}"));

            return watch;
        }
        catch
        {
            log?.Dispose();
            source.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    /// <summary>Соединения по мере появления, с решением правил; каждое — в журнал.</summary>
    public async IAsyncEnumerable<WatchEntry> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        HashSet<(int? ProcessId, System.Net.IPAddress? Remote, ushort Port)>? snapshotKeys = null;

        if (_includeActiveConnections && !cancellationToken.IsCancellationRequested)
        {
            snapshotKeys = [];
            IReadOnlyList<ConnectionEvent> activeList = _etw is not null
                ? ActiveTcpConnections.Snapshot(_etw.DnsNames, skipLoopback: true)
                : _linux is not null
                    ? await _linux.SnapshotAsync(cancellationToken).ConfigureAwait(false)
                    : [];

            foreach (var active in activeList)
            {
                if (cancellationToken.IsCancellationRequested)
                    yield break;

                snapshotKeys.Add((active.ProcessId, active.RemoteAddress, active.RemotePort));
                yield return EvaluateAndRecord(active, allowLearn: active.Hostname is not null);
            }
        }

        IAsyncEnumerator<ConnectionEvent> events = _source.ReadEventsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);

        try
        {
            while (true)
            {
                try
                {
                    if (!await events.MoveNextAsync())
                        yield break;
                }
                catch (OperationCanceledException)
                {
                    yield break;
                }

                var connection = events.Current;
                // Если новое ETW-событие принесло доменное имя (которого не было в снимке),
                // не подавляем его — иначе потеряется обучение маршрутов программ (QA #6).
                if (snapshotKeys is not null
                    && connection.Hostname is null
                    && snapshotKeys.Remove((connection.ProcessId, connection.RemoteAddress, connection.RemotePort)))
                {
                    continue;
                }

                yield return EvaluateAndRecord(connection, allowLearn: true);
            }
        }
        finally
        {
            await events.DisposeAsync();
        }
    }

    private WatchEntry EvaluateAndRecord(ConnectionEvent connection, bool allowLearn)
    {
        // Подставной адрес в «Туннеле» о пути не говорит — судят по имени.
        // По адресу правила сочли бы подставной fc00:: домашней сетью
        // (жёсткое исключение) и написали бы «напрямую» и имени через VPN.
        var judged = _context.FakeForEveryName && connection.RemoteAddress is { } remote && _context.IsFake(remote)
            ? connection with { RemoteAddress = null }
            : connection;

        var decision = _engine.Evaluate(judged);

        Interlocked.Increment(ref _total);

        if (decision.Rule is not null)
            Interlocked.Increment(ref _matched);

        var entry = WatchEntry.From(connection, decision, _context);

        _journal?.AppendLine(entry.ToLine());

        if (allowLearn)
            Learn(connection, decision);

        return entry;
    }

    /// <remarks>
    /// Сбой записи списка не обрывает наблюдение: оно нужно и без пополнения.
    /// </remarks>
    private void Learn(ConnectionEvent connection, RuleDecision decision)
    {
        if (_learner is null)
            return;

        try
        {
            if (_learner.Observe(connection, decision) is { } learned)
            {
                _journal?.AppendLine(WatchEntry.Session(DateTimeOffset.Now,
                    $"маршрут программы {learned.Program}: дописано {learned.Value}"));
                Learned?.Invoke(learned);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Останавливает сессию — синхронно и до конца.
    /// </summary>
    /// <remarks>
    /// Сессия ETW переживает процесс, и брошенная она останется в системе
    /// до перезагрузки.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;

        await _source.DisposeAsync();

        _journal?.AppendLine(WatchEntry.Session(DateTimeOffset.Now,
            $"наблюдение остановлено: соединений {Total}, под правило {Matched}, потеряно {Dropped}"));
        _journal?.Dispose();
    }
}

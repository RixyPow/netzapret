using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;
using NetZapret.Core.Connections;

namespace NetZapret.Etw;

public sealed class EtwConnectionSourceOptions
{
    /// <summary>Пропускать loopback.</summary>
    public bool SkipLoopback { get; init; } = true;

    public int BufferCapacity { get; init; } = 8192;

    /// <summary>
    /// Окно подавления повторов для UDP. ETW сообщает о каждой датаграмме,
    /// поэтому один QUIC-поток иначе выдал бы тысячи одинаковых строк.
    /// </summary>
    public TimeSpan UdpDeduplicationWindow { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Наблюдать за ответами DNS, чтобы доменные правила можно было проверить
    /// без ручной карты имён.
    /// </summary>
    public bool ObserveDns { get; init; } = true;
}

/// <summary>
/// Источник соединений на основе ETW-провайдера ядра.
/// </summary>
/// <remarks>
/// <para>
/// Заменил WFP net-events в роли основного источника PoC по результатам проверки:
/// на Windows 11 26200 события FWPM_NET_EVENT_TYPE_CLASSIFY_ALLOW не приходят
/// даже при включённом сборе, принятом ключевом слове CLASSIFY_ALLOW и
/// включённой подкатегории аудита «Filtering Platform Connection» — событий 5156
/// в журнале безопасности при этом тоже нет. Приходят только CLASSIFY_DROP,
/// а по ним диспетчер маршрутизации построить нельзя.
/// </para>
/// <para>
/// Ядерный провайдер отдаёт ровно то, что нужно классификатору: PID, адрес и порт
/// назначения — и не требует общесистемных настроек, кроме прав администратора
/// на создание ETW-сессии.
/// </para>
/// </remarks>
public sealed class EtwConnectionSource : IConnectionEventSource
{
    private const string SessionName = "NetZapret-KernelNetwork";

    /// <summary>Microsoft-Windows-DNS-Client.</summary>
    private static readonly Guid DnsClientProvider = new("1C95126E-7EEA-49A9-A3FE-A378B03DDB4D");

    /// <summary>DNS_QUERY_COMPLETE — запрос завершён, в полезной нагрузке есть адреса.</summary>
    private const int DnsQueryCompleteEventId = 3008;

    private readonly record struct UdpKey(int ProcessId, IPAddress RemoteAddress, ushort RemotePort);

    private readonly EtwConnectionSourceOptions _options;
    private readonly ProcessImageResolver _imageResolver;
    private readonly Channel<ConnectionEvent> _channel;
    // Доступ только из одного потока насоса ETW (_pumpThread): обычный Dictionary
    // быстрее ConcurrentDictionary и не выделяет узлы на каждую UDP-датаграмму.
    private readonly Dictionary<UdpKey, DateTime> _recentUdp = new();
    private readonly List<UdpKey> _staleUdp = [];
    private readonly DnsNameCache _dnsNames = new();

    private const int MaxRecentUdp = 50_000;

    private readonly object _lifecycleSync = new();
    private TraceEventSession? _session;
    private Thread? _pumpThread;
    private bool _starting;
    private long _droppedCount;
    private DateTime _lastPruneUtc = DateTime.UtcNow;
    private int _disposed;

    public EtwConnectionSource(
        EtwConnectionSourceOptions? options = null,
        ProcessImageResolver? imageResolver = null)
    {
        _options = options ?? new EtwConnectionSourceOptions();
        _imageResolver = imageResolver ?? new ProcessImageResolver();

        _channel = Channel.CreateBounded<ConnectionEvent>(
            new BoundedChannelOptions(_options.BufferCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            _ => Interlocked.Increment(ref _droppedCount));
    }

    public string Name => "ETW Microsoft-Windows-Kernel-Network";

    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    /// <summary>
    /// Имена, подсмотренные в ответах DNS. Пусто, если наблюдение отключено.
    /// </summary>
    public DnsNameCache DnsNames => _dnsNames;

    public void Start()
    {
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);

            if (_session is not null || _starting)
                throw new InvalidOperationException("Источник уже запущен.");

            // Отмечаем старт под замком до StopStaleSession(), чтобы два параллельных
            // вызова Start() не сносили только что созданную друг другом ядерную сессию ETW.
            _starting = true;
        }

        TraceEventSession? session = null;

        try
        {
            StopStaleSession();

            session = new TraceEventSession(SessionName) { StopOnDispose = true };
            session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP);

            var kernel = session.Source.Kernel;
            kernel.TcpIpConnect += OnTcpConnect;
            kernel.TcpIpConnectIPV6 += OnTcpConnectV6;
            kernel.UdpIpSend += OnUdpSend;
            kernel.UdpIpSendIPV6 += OnUdpSendV6;

            if (_options.ObserveDns)
            {
                // DNS-клиент — обычный user-mode провайдер, его можно поднять
                // в той же сессии, что и ядерный. Одна сессия проще в уборке,
                // и порядок событий между провайдерами сохраняется, а он важен:
                // ответ DNS должен успеть записаться до события о соединении.
                // Событие 3008 (DNS_QUERY_COMPLETE) имеет уровень Informational:
                // ограничение уровня отсекает поток Verbose-событий до Dynamic.All.
                session.EnableProvider(DnsClientProvider, TraceEventLevel.Informational);
                session.Source.Dynamic.All += OnDynamicEvent;
            }

            Thread pump;
            lock (_lifecycleSync)
            {
                if (_disposed != 0)
                    throw new ObjectDisposedException(nameof(EtwConnectionSource));

                if (_session is not null)
                    throw new InvalidOperationException("Источник уже запущен.");

                _session = session;
                _starting = false;
                // Process() блокирует до остановки сессии, поэтому живёт на своём потоке.
                // Стартуем внутри замка: иначе параллельный DisposeAsync успеет позвать Join
                // на нестартовавшем потоке и упадёт с ThreadStateException.
                pump = new Thread(PumpEvents)
                {
                    IsBackground = true,
                    Name = "netzapret-etw",
                };
                _pumpThread = pump;
                pump.Start();
            }
        }
        catch
        {
            lock (_lifecycleSync)
            {
                if (!ReferenceEquals(_session, session))
                    _starting = false;
            }

            // Ошибка включения провайдера или параллельный Dispose не должны оставлять живую
            // ядерную сессию ETW (она пережила бы процесс, 02.12), и освобождаем её ровно один раз.
            if (session is not null && !ReferenceEquals(Volatile.Read(ref _session), session))
            {
                try { session.Stop(noThrow: true); } catch (Exception) { }
                session.Dispose();
            }

            throw;
        }
    }

    /// <summary>
    /// Есть ли уже сессия наблюдения — у окна, у <c>nz watch</c> или
    /// оставшаяся от убитого запуска.
    /// </summary>
    /// <remarks>
    /// Имя сессии одно на машину, и <see cref="Start"/> чужую останавливает.
    /// <c>nz watch</c> спрашивает раньше, чтобы молча не оборвать наблюдение
    /// в окне.
    /// </remarks>
    public static bool SessionExists()
    {
        try
        {
            return TraceEventSession.GetActiveSessionNames().Contains(SessionName);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Останавливает сессию, оставшуюся от прерванного запуска.
    /// </summary>
    /// <remarks>
    /// ETW-сессии переживают завершение создавшего их процесса. Если предыдущий
    /// запуск убили, сессия с этим именем всё ещё существует, и создание новой
    /// упало бы с «уже существует».
    /// </remarks>
    private static void StopStaleSession()
    {
        try
        {
            if (!TraceEventSession.GetActiveSessionNames().Contains(SessionName))
                return;

            using var stale = new TraceEventSession(SessionName, TraceEventSessionOptions.Attach);
            stale.Stop();
        }
        catch (Exception)
        {
            // Если убрать не вышло, создание новой сессии всё равно сообщит об этом внятнее.
        }
    }

    private void OnDynamicEvent(TraceEvent data)
    {
        if (data.ProviderGuid != DnsClientProvider || (int)data.ID != DnsQueryCompleteEventId)
            return;

        try
        {
            if (data.PayloadByName("QueryName") is not string queryName || queryName.Length == 0)
                return;

            var results = data.PayloadByName("QueryResults") as string;

            foreach (var address in DnsNameCache.ParseQueryResults(results))
                _dnsNames.Record(address, queryName);
        }
        catch (Exception)
        {
            // Полезная нагрузка события может отличаться между версиями Windows;
            // потеря одного имени не повод ронять сессию.
        }
    }

    private void PumpEvents()
    {
        try
        {
            Volatile.Read(ref _session)?.Source.Process();
        }
        catch (Exception)
        {
            // Остановка сессии (своя или чужим nz watch) и системные сбои ETW
            // не должны ронять весь процесс необработанным исключением фонового потока.
        }
        finally
        {
            _channel.Writer.TryComplete();
        }
    }

    private void OnTcpConnect(TcpIpConnectTraceData data)
    {
        try
        {
            var remote = NormalizeAddress(data.daddr);
            if (!TryPrepare(ProtocolKind.Tcp, data.ProcessID, remote, (ushort)data.dport, out var loopback))
                return;

            PublishPrepared(ProtocolKind.Tcp, data.ProcessID, NormalizeAddress(data.saddr), (ushort)data.sport, remote, (ushort)data.dport, loopback);
        }
        catch (Exception)
        {
            // Колбэк ETW: исключение отсюда убило бы поток обработки сессии.
        }
    }

    private void OnTcpConnectV6(TcpIpV6ConnectTraceData data)
    {
        try
        {
            var remote = NormalizeAddress(data.daddr);
            if (!TryPrepare(ProtocolKind.Tcp, data.ProcessID, remote, (ushort)data.dport, out var loopback))
                return;

            PublishPrepared(ProtocolKind.Tcp, data.ProcessID, NormalizeAddress(data.saddr), (ushort)data.sport, remote, (ushort)data.dport, loopback);
        }
        catch (Exception)
        {
        }
    }

    private void OnUdpSend(UdpIpTraceData data)
    {
        try
        {
            // Проверяем loopback и подавление UDP до чтения data.saddr:
            // это убирает выделение IPAddress на каждой подавленной датаграмме.
            var remote = NormalizeAddress(data.daddr);
            if (!TryPrepare(ProtocolKind.Udp, data.ProcessID, remote, (ushort)data.dport, out var loopback))
                return;

            PublishPrepared(ProtocolKind.Udp, data.ProcessID, NormalizeAddress(data.saddr), (ushort)data.sport, remote, (ushort)data.dport, loopback);
        }
        catch (Exception)
        {
        }
    }

    private void OnUdpSendV6(UpdIpV6TraceData data)
    {
        try
        {
            var remote = NormalizeAddress(data.daddr);
            if (!TryPrepare(ProtocolKind.Udp, data.ProcessID, remote, (ushort)data.dport, out var loopback))
                return;

            PublishPrepared(ProtocolKind.Udp, data.ProcessID, NormalizeAddress(data.saddr), (ushort)data.sport, remote, (ushort)data.dport, loopback);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Разворачивает IPv4-mapped IPv6 (<c>::ffff:127.0.0.1</c>, <c>::ffff:1.2.3.4</c>) в IPv4:
    /// иначе <see cref="IPAddress.IsLoopback"/> пропускал бы loopback на dual-stack сокетах,
    /// а UDP-дедупликация держала бы раздельные ключи.
    /// </summary>
    internal static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    internal bool TryPrepare(
        ProtocolKind protocol,
        int processId,
        IPAddress remoteAddress,
        ushort remotePort,
        out bool loopback)
    {
        remoteAddress = NormalizeAddress(remoteAddress);
        loopback = IPAddress.IsLoopback(remoteAddress);
        if (_options.SkipLoopback && loopback)
            return false;

        if (protocol == ProtocolKind.Udp && !ShouldReportUdp(processId, remoteAddress, remotePort))
            return false;

        return true;
    }

    private void PublishPrepared(
        ProtocolKind protocol,
        int processId,
        IPAddress localAddress,
        ushort localPort,
        IPAddress remoteAddress,
        ushort remotePort,
        bool loopback)
    {
        var connection = new ConnectionEvent
        {
            Timestamp = DateTimeOffset.Now,
            Protocol = protocol,
            LocalAddress = localAddress,
            LocalPort = localPort,
            RemoteAddress = remoteAddress,
            RemotePort = remotePort,
            ExecutablePath = _imageResolver.Resolve(processId),
            ProcessId = processId,
            Hostname = _dnsNames.Resolve(remoteAddress),
            Direction = ConnectionDirection.Outbound,
            IsLoopback = loopback,
            Verdict = ObservedVerdict.Allowed,
        };

        _channel.Writer.TryWrite(connection);
    }

    private bool ShouldReportUdp(int processId, IPAddress remoteAddress, ushort remotePort)
    {
        var now = DateTime.UtcNow;
        var key = new UdpKey(processId, remoteAddress, remotePort);

        if (_recentUdp.TryGetValue(key, out var seenAt) && now - seenAt < _options.UdpDeduplicationWindow)
            return false;

        _recentUdp[key] = now;

        if (now - _lastPruneUtc > _options.UdpDeduplicationWindow || _recentUdp.Count > MaxRecentUdp)
        {
            _lastPruneUtc = now;
            _staleUdp.Clear();

            foreach (var (staleKey, staleTime) in _recentUdp)
            {
                if (now - staleTime >= _options.UdpDeduplicationWindow)
                    _staleUdp.Add(staleKey);
            }

            foreach (var staleKey in _staleUdp)
                _recentUdp.Remove(staleKey);

            _staleUdp.Clear();

            if (_recentUdp.Count > MaxRecentUdp)
                _recentUdp.Clear();
        }

        return true;
    }

    public IAsyncEnumerable<ConnectionEvent> ReadEventsAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        TraceEventSession? session;
        Thread? pump;

        lock (_lifecycleSync)
        {
            if (_disposed != 0)
                return;

            _disposed = 1;
            session = _session;
            _session = null;
            pump = _pumpThread;
            _pumpThread = null;
        }

        // Останавливает ETW-сессию и ждёт поток-насос вне вызывающего потока,
        // чтобы UI-поток при остановке наблюдения не блокировался на Join до 3 секунд.
        if (session is not null || pump is not null)
        {
            await Task.Run(() =>
            {
                try { session?.Stop(noThrow: true); }
                catch (Exception) { }

                try { pump?.Join(TimeSpan.FromSeconds(3)); }
                catch (Exception) { }

                try { session?.Dispose(); }
                catch (Exception) { }
            }).ConfigureAwait(false);
        }

        _channel.Writer.TryComplete();
    }
}

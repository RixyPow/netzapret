using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Zapret.Orchestra;

namespace NetZapret.Supervisor.Orchestra;

/// <summary>Одно живое событие нативного C-оркестратора <c>winws2</c> из канала <c>events=</c> (или синтетическое событие сторожей).</summary>
public sealed record OrchestraEvent(
    DateTimeOffset Timestamp,
    string Event,
    string Pool,
    string Host,
    string Strategy,
    double Ok,
    double Fail,
    int Count,
    string? Ip,
    int? Port,
    string? App,
    string? Why,
    double? LatencyMs,
    double? SpeedMbit,
    string RawLine,
    string? Sni = null,
    string? FromStrategy = null,
    double? TtfbMs = null,
    long? BytesIn = null,
    double? SpeedKbs = null,
    double? DurationSeconds = null,
    string? Location = null,
    string? Driver = null,
    string? ProbeVerdict = null,
    string? GoodIp = null,
    string? DetailNote = null)
{
    private static readonly HashSet<string> ImportantEvents = new(StringComparer.Ordinal)
    {
        "lock", "relock", "unlock", "dpi_changed", "fail", "unreach",
        "addr_blocked", "addr_fallback", "dns_forged", "storm",
        "server", "refused", "srv_refuses", "browser_refuses",
        "line_down", "line_up", "provider_down", "provider_up",
        "portal", "portal_over", "tunnel", "tunnel_over",
        "part", "hung", "resumed", "direct_off",
    };

    /// <summary>Является ли событие важным для переключателя «Только важное» (как <c>IMPORTANT_KINDS</c> в Zapret GUI).</summary>
    public bool IsImportant => ImportantEvents.Contains(Event);

    /// <summary>Показывать ли событие в основной живой ленте (частый <c>choose</c> остаётся скрытым по умолчанию).</summary>
    public bool IsFeedVisible => !string.Equals(Event, "choose", StringComparison.Ordinal);

    /// <summary>Отображаемое имя сайта (полный SNI для видеосерверов, если отличается от базового домена).</summary>
    public string DisplayHost
    {
        get
        {
            var raw = !string.IsNullOrWhiteSpace(Sni) ? Sni.Trim()
                : !string.IsNullOrWhiteSpace(Host) ? Host.Trim()
                : Ip ?? string.Empty;
            if (raw.EndsWith("#6", StringComparison.Ordinal))
                return raw[..^2] + " (IPv6)";
            return raw;
        }
    }

    /// <summary>Уровень важности для подсветки в интерфейсе: <c>ok</c>, <c>warn</c>, <c>danger</c>, <c>info</c>, <c>muted</c>.</summary>
    public string Severity => Event switch
    {
        "lock" or "relock" or "faster" or "success" or "late" or "resumed"
            or "line_up" or "provider_up" or "portal_over" or "tunnel_over" or "rest_over" => "ok",
        "addr_blocked" or "dns_forged" or "line_down" or "direct_off" or "unreach" => "danger",
        "fail" or "unlock" or "dpi_changed" or "syn_broken" or "portal" or "lag"
            or "refused" or "srv_refuses" or "browser_refuses" or "provider_down"
            or "addr_fallback" or "storm" or "server" or "part" or "hung" => "warn",
        "direct" or "direct_over" or "torrent" or "tunnel" or "tunnel_past" or "load" => "info",
        _ => "muted",
    };

    /// <summary>Человекопонятное русское описание события (паритет с <c>event_view.py</c> Zapret GUI).</summary>
    public string Describe()
    {
        var pool = string.IsNullOrEmpty(Pool) ? string.Empty : $"[{OrchestraCatalog.PoolShortTitle(Pool)}] ";
        var host = DisplayHost;
        var strat = string.IsNullOrEmpty(Strategy) ? string.Empty : OrchestraCatalog.StrategyTitle(Pool, Strategy);
        var appTag = string.IsNullOrWhiteSpace(App) ? string.Empty : $" ‹{App}›";

        var ttfb = TtfbMs ?? LatencyMs;
        var metrics = new List<string>(3);
        if (ttfb is > 0)
            metrics.Add(ttfb.Value < 1000 ? $"{ttfb.Value:0} мс" : $"{ttfb.Value / 1000.0:0.0} с");
        if (BytesIn is > 0)
            metrics.Add(FormatBytes(BytesIn.Value));
        if (SpeedKbs is > 0)
            metrics.Add(SpeedKbs.Value >= 1024 ? $"{SpeedKbs.Value / 1024.0:0.0} МБ/с" : $"{SpeedKbs.Value:0} КБ/с");
        var metricsSuffix = metrics.Count > 0 ? $" ({string.Join(", ", metrics)})" : string.Empty;

        return Event switch
        {
            "choose" => $"{pool}{host}{appTag}: пробую «{strat}»",
            "success" => $"{pool}{host}{appTag}: сработала «{strat}» (✓{Ok:0.#} ✗{Fail:0.#}){metricsSuffix}",
            "fail" => $"{pool}{host}{appTag}: не подошла «{strat}» — {OrchestraBlockKinds.Describe(Why, Pool)} (✓{Ok:0.#} ✗{Fail:0.#})",
            "late" => $"{pool}{host}{appTag}: неудача снята — сервер всё же ответил{metricsSuffix}",
            "lock" => $"{pool}{host}{appTag}: закреплена «{strat}»" + (Count > 0 ? $" (после {Count} проверок)" : string.Empty),
            "relock" => $"{pool}{host}{appTag}: закрепление возвращено на «{strat}»",
            "faster" => $"{pool}{host}{appTag}: найдена более быстрая «{strat}»"
                + (!string.IsNullOrWhiteSpace(FromStrategy) ? $" вместо «{OrchestraCatalog.StrategyTitle(Pool, FromStrategy)}»" : string.Empty),
            "unlock" => $"{pool}{host}{appTag}: снято закрепление «{strat}» — ищу заново",
            "reset" => $"{pool}{host}: сайт забыт — подбор начнётся заново",
            "dpi_changed" => $"Провайдер сменил блокировку — перепроверка стратегий" + (Count > 0 ? $" (сброшено закреплений: {Count})" : string.Empty),
            "addr_blocked" => $"{pool}{host}{appTag}: адрес {Ip ?? "?"} молчит на всех стратегиях — проверяю уровень блокировки",
            "addr_fallback" => DescribeAddrFallback(pool, host),
            "unreach" => $"{pool}{(string.IsNullOrEmpty(host) ? Ip : host)}{appTag}: не принимает соединение TCP ({Ip ?? "?"}:{Port ?? 443})",
            "syn_broken" => $"{pool}{host}{appTag}: стратегия «{strat}» сломала соединение на SYN",
            "dns_forged" => $"[DNS] {host}: отброшен поддельный ответ DNS от {Ip ?? "?"}",
            "storm" => $"{pool}{host}: поток соединений без ответа — пауза на перебор",
            "peers" => $"{pool}{host}{appTag}: чужие узлы молчат (это не сайты)",
            "torrent" => $"{pool}{host}{appTag}: торрент, пропущен без обхода",
            "direct" => $"{pool}{host}{appTag}: тяжёлая передача идёт мимо движка (WN_DIRECT)",
            "direct_over" => $"Прямой обход (WN_DIRECT) завершён для {Ip ?? host}",
            "direct_off" => $"Прямой обход (WN_DIRECT) отключён системой ({Why ?? "ошибка WFP"})",
            "server" => $"{pool}{host}: выделен отдельный подбор для сервера ({Ip ?? "?"})",
            "part" => $"{pool}{host}: отдельный подбор для части сайта",
            "refused" => $"{pool}{host}: сервер закрыт, переключение на запасной",
            "srv_refuses" => $"{pool}{host}: сервер сам отказывает в соединении",
            "browser_refuses" => $"{pool}{host}: браузер не принял сертификат сайта",
            "rest" => $"{pool}{host}: адрес {Ip ?? "?"} молчит — перебор временно остановлен",
            "rest_over" => $"{pool}{(string.IsNullOrEmpty(host) ? Ip : host)}: адрес снова отвечает — подбор возобновлён",
            "hung" => $"{pool}{host}: зависшее соединение закрыто",
            "resumed" => $"{pool}{host}: ответ сервера продолжился",
            "chat_end" => $"{pool}{host}: служебный канал звонка закрыт",
            "unjudged" => $"{pool}{host}: оценить стратегию не удалось",
            "provider_down" => DetailNote ?? "Похоже, сбой у провайдера: не открываются даже обычные сайты без обхода. Стратегии ни при чём.",
            "provider_up" => DetailNote ?? "Связь у провайдера восстановилась: обычные сайты снова открываются.",
            "line_down" => "Линия провайдера не отвечает — обучение на паузе",
            "line_up" => "Линия провайдера снова отвечает — обучение возобновлено",
            "portal" => $"Провайдер показывает страницу входа/оплаты ({Location ?? "captive portal"}) — обучение на паузе",
            "portal_over" => "Страница провайдера пройдена — сайты снова открываются",
            "tunnel" or "tunnel_past" => $"Трафик идёт через VPN-туннель ({Driver ?? "TUN"}) — без обхода десинком",
            "tunnel_over" => "VPN-туннель отключился — обход в штатном режиме",
            "load" when SpeedMbit is { } mb => $"Нагрузка перехвата: {mb:0} Мбит/с",
            "lag" when LatencyMs is { } ms => $"Задержка обработки пакетов: {ms:0} мс",
            _ => $"{pool}{Event}{(string.IsNullOrEmpty(host) ? string.Empty : " " + host)}{(string.IsNullOrEmpty(strat) ? string.Empty : " → " + strat)}",
        };
    }

    private string DescribeAddrFallback(string pool, string host)
    {
        if (!string.IsNullOrWhiteSpace(DetailNote))
            return $"{pool}{host}: {DetailNote}";

        if (!string.IsNullOrWhiteSpace(GoodIp))
            return $"{pool}{host}: закрытый адрес {Ip ?? "?"} → найден рабочий сосед {GoodIp} (WN_REDIRECT на 24 ч)";

        return ProbeVerdict switch
        {
            "ip_banned" => $"{pool}{host}: адрес {Ip ?? "?"} закрыт по IP (записан в closed-ips.txt на 1 ч, можно перевести в VPN)",
            "tls_silent" => $"{pool}{host}: TLS к адресу {Ip ?? "?"} режут целиком (записан в closed-ips.txt на 1 ч, нужен VPN)",
            "sni_block" => $"{pool}{host}: адрес {Ip ?? "?"} открыт, режут имя сайта (SNI) — продолжаю подбор стратегий",
            "net_down" => $"{pool}{host}: молчат и контрольные адреса — сбой сети, адрес {Ip ?? "?"} не помечен закрытым",
            _ => $"{pool}{host}: проверка адреса {Ip ?? "?"} завершена",
        };
    }

    private static string FormatBytes(long bytes) =>
        bytes < 1024 ? $"{bytes} Б"
        : bytes < 1024 * 1024 ? $"{Math.Max(1, bytes / 1024)} КБ"
        : $"{bytes / (1024.0 * 1024.0):0.1} МБ";

    /// <summary>Сериализует синтетическое событие в JSONL-строку того же формата, что шлёт <c>winws2</c>.</summary>
    public string ToJsonLine()
    {
        var payload = new Dictionary<string, object?>
        {
            ["t"] = Timestamp.ToUnixTimeSeconds(),
            ["ev"] = Event,
            ["pool"] = Pool,
            ["host"] = Host,
            ["strategy"] = Strategy,
            ["ok"] = Ok,
            ["fail"] = Fail,
            ["n"] = Count,
        };
        if (Ip is not null) payload["ip"] = Ip;
        if (Port is not null) payload["port"] = Port.Value;
        if (App is not null) payload["app"] = App;
        if (Why is not null) payload["why"] = Why;
        if (Sni is not null) payload["sni"] = Sni;
        if (FromStrategy is not null) payload["from"] = FromStrategy;
        if (TtfbMs is not null) payload["ttfb"] = TtfbMs.Value;
        if (BytesIn is not null) payload["in"] = BytesIn.Value;
        if (SpeedKbs is not null) payload["kbs"] = SpeedKbs.Value;
        if (DurationSeconds is not null) payload["sec"] = DurationSeconds.Value;
        if (Location is not null) payload["loc"] = Location;
        if (Driver is not null) payload["driver"] = Driver;
        if (ProbeVerdict is not null) payload["probe"] = ProbeVerdict;
        if (GoodIp is not null) payload["good_ip"] = GoodIp;
        if (DetailNote is not null) payload["reason"] = DetailNote;

        return JsonSerializer.Serialize(payload, OrchestraPipeListener.CompactJson);
    }
}

/// <summary>Хост, отмеченный оркестратором как заблокированный по IP или недостижимый (кандидат в VPN).</summary>
public sealed record OrchestraBlockedHost(
    string Host,
    string Pool,
    string? Ip,
    string Event,
    DateTimeOffset LastSeen,
    int Count,
    string? Verdict = null,
    string? RedirectGoodIp = null);

/// <summary>
/// Принимает поток JSONL-событий от нативного C-оркестратора <c>winws2</c> через Windows Named Pipe
/// и зеркалирует ограниченный буфер последних событий в <c>runtime/orchestra/live-events.jsonl</c>
/// для окна и утилиты <c>nz</c>.
/// </summary>
public sealed class OrchestraPipeListener : IAsyncDisposable
{
    internal static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _pipeName;
    private readonly string _liveEventsPath;
    private readonly int _maxEvents;
    private readonly Action<OrchestraEvent>? _onEvent;
    private readonly object _sync = new();
    private readonly Queue<string> _recentLines = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _workers = [];
    private Task? _acceptLoop;
    private long _lastFlushTicks;
    private volatile bool _dirty;
    private Timer? _flushTimer;
    private bool _disposed;

    public OrchestraPipeListener(
        string pipeName,
        string? liveEventsPath = null,
        int maxEvents = 300,
        Action<OrchestraEvent>? onEvent = null)
    {
        _pipeName = pipeName;
        _liveEventsPath = Path.GetFullPath(liveEventsPath ?? OrchestraDefaults.LiveEventsPath);
        _maxEvents = Math.Clamp(maxEvents, 20, 2000);
        _onEvent = onEvent;
    }

    public string PipeName => _pipeName;

    public string PipePath => $@"\\.\pipe\{_pipeName}";

    /// <summary>Запускает сервер Named Pipe в фоне (только на Windows).</summary>
    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _acceptLoop is not null || _disposed)
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_liveEventsPath)!);
            // Сбрасываем старый файл событий от прошлого запуска надзора.
            AtomicFile.WriteAllText(_liveEventsPath, string.Empty);
        }
        catch (IOException)
        {
        }

        _flushTimer = new Timer(_ => FlushIfDirty(), null, TimeSpan.FromMilliseconds(750), TimeSpan.FromMilliseconds(750));
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                var connected = server;
                server = null;
                var readerTask = Task.Run(() => ReadClientAsync(connected, ct), CancellationToken.None);

                lock (_sync)
                {
                    _workers.RemoveAll(t => t.IsCompleted);
                    _workers.Add(readerTask);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                server?.Dispose();
                break;
            }
            catch (Exception)
            {
                server?.Dispose();
                try { await Task.Delay(250, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task ReadClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            using (pipe)
            using (var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true))
            {
                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null)
                        break;

                    IngestLine(line);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Добавляет одну JSONL-строку в кольцевой буфер и передаёт разбор подписчику (публично для тестов).</summary>
    public void IngestLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        var trimmed = line.Trim();
        var parsed = TryParseLine(trimmed);
        if (parsed is null)
            return;

        EnqueueRaw(trimmed);

        if (_onEvent is not null)
        {
            try { _onEvent(parsed); }
            catch (Exception) { }
        }
    }

    /// <summary>Добавляет синтетическое событие (от <c>ProviderWatch</c>, <c>UnansweredWatch</c>, <c>AddressProbe</c>) без повторного рекурсивного вызова <c>_onEvent</c>.</summary>
    public void EmitSyntheticEvent(OrchestraEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        EnqueueRaw(ev.ToJsonLine());
    }

    private void EnqueueRaw(string trimmedLine)
    {
        lock (_sync)
        {
            _recentLines.Enqueue(trimmedLine);
            while (_recentLines.Count > _maxEvents)
                _recentLines.Dequeue();

            _dirty = true;
        }
    }

    /// <summary>Сразу сбрасывает накопленный буфер на диск, если были новые строки.</summary>
    public void FlushIfDirty()
    {
        if (!_dirty)
            return;

        string content;
        lock (_sync)
        {
            if (!_dirty)
                return;

            var now = Environment.TickCount64;
            if (now - _lastFlushTicks < 250 && !_disposed)
                return;

            _dirty = false;
            _lastFlushTicks = now;
            content = string.Join('\n', _recentLines) + (_recentLines.Count > 0 ? "\n" : string.Empty);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_liveEventsPath)!);
            AtomicFile.WriteAllText(_liveEventsPath, content);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _flushTimer?.Dispose();
        _flushTimer = null;

        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception) { }
        }

        Task[] workers;
        lock (_sync)
            workers = _workers.ToArray();

        if (workers.Length > 0)
        {
            try { await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception) { }
        }

        FlushIfDirty();
        _cts.Dispose();
    }

    /// <summary>Разбирает одну JSONL-строку, отправленную <c>winws2.exe</c> или сторожами.</summary>
    public static OrchestraEvent? TryParseLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{'))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var ev = ReadString(root, "ev") ?? ReadString(root, "event");
            if (string.IsNullOrWhiteSpace(ev))
                return null;

            var ts = DateTimeOffset.UtcNow;
            if (ReadDouble(root, "t") is { } epoch and > 1_000_000_000)
            {
                try { ts = DateTimeOffset.FromUnixTimeSeconds((long)epoch); }
                catch (ArgumentOutOfRangeException) { }
            }

            return new OrchestraEvent(
                Timestamp: ts,
                Event: ev,
                Pool: ReadString(root, "pool") ?? string.Empty,
                Host: ReadString(root, "host") ?? string.Empty,
                Strategy: ReadString(root, "strategy") ?? string.Empty,
                Ok: ReadDouble(root, "ok") ?? 0,
                Fail: ReadDouble(root, "fail") ?? 0,
                Count: ReadInt(root, "n") ?? 0,
                Ip: NonEmpty(ReadString(root, "ip")),
                Port: ReadInt(root, "port"),
                App: NonEmpty(ReadString(root, "app")),
                Why: NonEmpty(ReadString(root, "why")) ?? NonEmpty(ReadString(root, "code")),
                LatencyMs: ReadDouble(root, "ms"),
                SpeedMbit: ReadDouble(root, "mbit"),
                RawLine: trimmed,
                Sni: NonEmpty(ReadString(root, "sni")),
                FromStrategy: NonEmpty(ReadString(root, "from")),
                TtfbMs: ReadDouble(root, "ttfb"),
                BytesIn: ReadLong(root, "in"),
                SpeedKbs: ReadDouble(root, "kbs"),
                DurationSeconds: ReadDouble(root, "sec"),
                Location: NonEmpty(ReadString(root, "loc")),
                Driver: NonEmpty(ReadString(root, "driver")) ?? NonEmpty(ReadString(root, "name")),
                ProbeVerdict: NonEmpty(ReadString(root, "probe")),
                GoodIp: NonEmpty(ReadString(root, "good_ip")),
                DetailNote: NonEmpty(ReadString(root, "reason")));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Читает последние живые события из <c>runtime/orchestra/live-events.jsonl</c> (сначала свежие).</summary>
    public static IReadOnlyList<OrchestraEvent> ReadRecentEvents(int maxCount = 200, string? liveEventsPath = null)
    {
        var path = Path.GetFullPath(liveEventsPath ?? OrchestraDefaults.LiveEventsPath);
        if (!File.Exists(path))
            return [];

        try
        {
            var lines = File.ReadAllLines(path, Encoding.UTF8);
            var list = new List<OrchestraEvent>(Math.Min(lines.Length, maxCount));

            for (int i = lines.Length - 1; i >= 0 && list.Count < maxCount; i--)
            {
                if (TryParseLine(lines[i]) is { } parsed)
                    list.Add(parsed);
            }

            return list;
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Возвращает домены, по которым оркестратор зафиксировал возможную блокировку по IP
    /// (<c>addr_blocked</c> / <c>unreach</c> / <c>addr_fallback</c>) — кандидаты для перевода в VPN в один клик.
    /// </summary>
    public static IReadOnlyList<OrchestraBlockedHost> ReadBlockedHosts(string? liveEventsPath = null)
    {
        var events = ReadRecentEvents(maxCount: 500, liveEventsPath: liveEventsPath);
        if (events.Count == 0)
            return [];

        var map = new Dictionary<string, OrchestraBlockedHost>(StringComparer.OrdinalIgnoreCase);

        foreach (var ev in events)
        {
            bool isFallbackBlock = ev.Event == "addr_fallback" && ev.ProbeVerdict is "ip_banned" or "tls_silent";
            if (ev.Event is not ("addr_blocked" or "unreach") && !isFallbackBlock)
                continue;

            var host = ev.Host.Trim();
            if (host.EndsWith("#6", StringComparison.Ordinal))
                host = host[..^2];
            if (host.Length == 0 || !host.Contains('.') || IPAddress.TryParse(host, out _))
                continue;

            if (!map.TryGetValue(host, out var existing))
            {
                map[host] = new OrchestraBlockedHost(
                    Host: host,
                    Pool: ev.Pool,
                    Ip: ev.Ip,
                    Event: ev.Event,
                    LastSeen: ev.Timestamp,
                    Count: 1,
                    Verdict: ev.ProbeVerdict,
                    RedirectGoodIp: ev.GoodIp);
            }
            else
            {
                map[host] = existing with
                {
                    Count = existing.Count + 1,
                    LastSeen = ev.Timestamp > existing.LastSeen ? ev.Timestamp : existing.LastSeen,
                    Ip = existing.Ip ?? ev.Ip,
                    Verdict = existing.Verdict ?? ev.ProbeVerdict,
                    RedirectGoodIp = existing.RedirectGoodIp ?? ev.GoodIp,
                };
            }
        }

        return map.Values
            .OrderByDescending(b => b.LastSeen)
            .ThenByDescending(b => b.Count)
            .ToList();
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static double? ReadDouble(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
            return null;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var d))
            return d;

        if (prop.ValueKind == JsonValueKind.String
            && double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static int? ReadInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
            return null;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var i))
            return i;

        return null;
    }

    private static long? ReadLong(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
            return null;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var l))
            return l;

        return null;
    }

    private static string? NonEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

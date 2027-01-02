using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Zapret.Orchestra;

namespace NetZapret.Supervisor.Orchestra;

/// <summary>Одно живое событие нативного C-оркестратора <c>winws2</c> из канала <c>events=</c>.</summary>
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
    string RawLine)
{
    /// <summary>Уровень важности для подсветки в интерфейсе: <c>ok</c>, <c>warn</c>, <c>danger</c>, <c>info</c>, <c>muted</c>.</summary>
    public string Severity => Event switch
    {
        "lock" or "relock" or "faster" or "success" or "line_up" or "portal_over" or "tunnel_over" => "ok",
        "addr_blocked" or "dns_forged" or "line_down" or "direct_off" => "danger",
        "fail" or "unlock" or "dpi_changed" or "unreach" or "syn_broken" or "portal" or "lag" or "refused" => "warn",
        "direct" or "torrent" or "tunnel" or "load" => "info",
        _ => "muted",
    };

    /// <summary>Человекопонятное русское описание события для вкладки «Десинк» и <c>nz orchestra events</c>.</summary>
    public string Describe()
    {
        var pool = string.IsNullOrEmpty(Pool) ? string.Empty : $"[{OrchestraCatalog.PoolShortTitle(Pool)}] ";
        var host = string.IsNullOrEmpty(Host) ? (string.IsNullOrEmpty(Ip) ? string.Empty : Ip) : Host;
        var strat = string.IsNullOrEmpty(Strategy) ? string.Empty : OrchestraCatalog.StrategyTitle(Pool, Strategy);

        return Event switch
        {
            "choose" => $"{pool}{host}: пробую «{strat}»",
            "success" => $"{pool}{host}: сработала «{strat}» (успехов {Ok:0.#})",
            "fail" => $"{pool}{host}: не подошла «{strat}» (промахов {Fail:0.#})",
            "lock" => $"{pool}{host}: закреплена «{strat}»",
            "relock" => $"{pool}{host}: переключено на «{strat}»",
            "faster" => $"{pool}{host}: найдена более быстрая «{strat}»",
            "unlock" => $"{pool}{host}: снято закрепление «{strat}» — ищу заново",
            "dpi_changed" => $"Обнаружена смена DPI — перепроверка стратегий",
            "addr_blocked" => $"{pool}{host}: возможна блокировка по IP ({Ip ?? "?"}) — десинк здесь не поможет, нужен VPN",
            "unreach" => $"{pool}{(string.IsNullOrEmpty(host) ? Ip : host)}: узел недоступен (таймаут TCP)",
            "syn_broken" => $"{pool}{host}: сброс после SYN со стратегией «{strat}»",
            "dns_forged" => $"[DNS] {host}: отброшен поддельный ответ от {Ip ?? "?"}",
            "torrent" => $"{pool}{host}: распознан торрент ({App ?? "?"}) — пропущен мимо обучения",
            "direct" => $"{pool}{host}: тяжёлая загрузка уведена в прямой обход (WN_DIRECT)",
            "direct_over" => $"Прямой обход (WN_DIRECT) завершён для {Ip ?? host}",
            "direct_off" => $"Прямой обход (WN_DIRECT) отключён системой ({Why ?? "ошибка WFP"})",
            "tunnel" => $"Обнаружен активный VPN-туннель — обучение на этом интерфейсе на паузе",
            "tunnel_over" => $"VPN-туннель завершён — обучение возобновлено",
            "line_down" => $"Обрыв канала провайдера — обучение на паузе",
            "line_up" => $"Канал провайдера восстановлен — обучение возобновлено",
            "portal" => $"Обнаружен captive portal — обучение на паузе",
            "portal_over" => $"Captive portal пройден — обучение возобновлено",
            "load" when SpeedMbit is { } mb => $"Нагрузка перехвата: {mb:0} Мбит/с",
            "lag" when LatencyMs is { } ms => $"Задержка обработки пакетов: {ms:0} мс",
            _ => $"{pool}{Event}{(string.IsNullOrEmpty(host) ? string.Empty : " " + host)}{(string.IsNullOrEmpty(strat) ? string.Empty : " → " + strat)}",
        };
    }
}

/// <summary>Хост, отмеченный оркестратором как заблокированный по IP или недостижимый (кандидат в VPN).</summary>
public sealed record OrchestraBlockedHost(
    string Host,
    string Pool,
    string? Ip,
    string Event,
    DateTimeOffset LastSeen,
    int Count);

/// <summary>
/// Принимает поток JSONL-событий от нативного C-оркестратора <c>winws2</c> через Windows Named Pipe
/// и зеркалирует ограниченный буфер последних событий в <c>runtime/orchestra/live-events.jsonl</c>
/// для окна и утилиты <c>nz</c>.
/// </summary>
public sealed class OrchestraPipeListener : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly string _liveEventsPath;
    private readonly int _maxEvents;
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
        int maxEvents = 300)
    {
        _pipeName = pipeName;
        _liveEventsPath = Path.GetFullPath(liveEventsPath ?? OrchestraDefaults.LiveEventsPath);
        _maxEvents = Math.Clamp(maxEvents, 20, 2000);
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

    /// <summary>Добавляет одну JSONL-строку в кольцевой буфер (публично для тестов).</summary>
    public void IngestLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        var trimmed = line.Trim();
        if (TryParseLine(trimmed) is null)
            return;

        lock (_sync)
        {
            _recentLines.Enqueue(trimmed);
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

    /// <summary>Разбирает одну JSONL-строку, отправленную <c>winws2.exe</c>.</summary>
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
                RawLine: trimmed);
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
    /// (<c>addr_blocked</c> / <c>unreach</c>) — кандидаты для перевода в VPN в один клик.
    /// </summary>
    public static IReadOnlyList<OrchestraBlockedHost> ReadBlockedHosts(string? liveEventsPath = null)
    {
        var events = ReadRecentEvents(maxCount: 500, liveEventsPath: liveEventsPath);
        if (events.Count == 0)
            return [];

        var map = new Dictionary<string, OrchestraBlockedHost>(StringComparer.OrdinalIgnoreCase);

        foreach (var ev in events)
        {
            if (ev.Event is not ("addr_blocked" or "unreach"))
                continue;

            var host = ev.Host.Trim();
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
                    Count: 1);
            }
            else
            {
                map[host] = existing with
                {
                    Count = existing.Count + 1,
                    LastSeen = ev.Timestamp > existing.LastSeen ? ev.Timestamp : existing.LastSeen,
                    Ip = existing.Ip ?? ev.Ip,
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

    private static string? NonEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

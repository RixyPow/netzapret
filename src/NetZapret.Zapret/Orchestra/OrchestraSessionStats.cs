using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using NetZapret.Core;

namespace NetZapret.Zapret.Orchestra;

/// <summary>Двухминутный столбик активности за последний час (аналог <c>Bar</c> в <c>session_stats.py</c>).</summary>
public sealed record OrchestraActivityBar(long StartUnixSeconds, int Opened, int Failed);

/// <summary>Краткая сводка по сайту для блоков «Часто открываете» и «С проблемами».</summary>
public sealed record OrchestraSessionSiteLine(
    string Host,
    int Count,
    int LatencyMs,
    bool UsesBypass,
    string App,
    string BlockKind,
    string ShortReason);

/// <summary>Снимок статистики сеанса (аналог <c>SessionView</c> в <c>session_stats.py</c>).</summary>
public sealed record OrchestraSessionSnapshot
{
    public int Opened { get; init; }
    public int Failed { get; init; }
    public int Sites { get; init; }
    public int Bypassed { get; init; }
    public int MedianAnswerMs { get; init; }
    public int Seconds { get; init; }
    public IReadOnlyList<OrchestraActivityBar> Bars { get; init; } = [];
    public IReadOnlyList<OrchestraSessionSiteLine> Favourites { get; init; } = [];
    public IReadOnlyList<OrchestraSessionSiteLine> Troubled { get; init; } = [];

    /// <summary>Процент удачных соединений: 100 % показывается только при нуле неудач (как в Zapret GUI).</summary>
    public int SuccessPercent
    {
        get
        {
            int total = Opened + Failed;
            if (total <= 0) return 0;
            return Failed == 0 ? 100 : Math.Min(99, (int)Math.Round(100.0 * Opened / total));
        }
    }
}

/// <summary>
/// Живой снимок состояния супервизора оркестратора (<c>runtime/orchestra/live-status.json</c>),
/// который читают окно WPF/Avalonia и утилита <c>nz</c> без парсинга сотен событий на каждом тике.
/// </summary>
public sealed record OrchestraLiveStatus
{
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public int EventsTotal { get; init; }
    public int Successes { get; init; }
    public int Failures { get; init; }
    public int LocksSession { get; init; }
    public DateTimeOffset? LastDpiChangeAt { get; init; }
    public DateTimeOffset? LastUnlockAt { get; init; }
    public string? ActiveTunnel { get; init; }
    public string? ProviderPage { get; init; }
    public DateTimeOffset? ProviderDownSince { get; init; }
    /// <summary>Состояние провайдера: <c>good</c>, <c>bad</c> или пусто (нет данных).</summary>
    public string ProviderState { get; init; } = string.Empty;
    public int ActiveClosedIps { get; init; }
    public int ActiveRedirects { get; init; }
    public OrchestraSessionSnapshot Session { get; init; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static OrchestraLiveStatus? Load(string? path = null)
    {
        var full = Path.GetFullPath(path ?? OrchestraDefaults.LiveStatusPath);
        if (!File.Exists(full))
            return null;

        try
        {
            var json = File.ReadAllText(full, Encoding.UTF8);
            return JsonSerializer.Deserialize<OrchestraLiveStatus>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Save(string? path = null)
    {
        var full = Path.GetFullPath(path ?? OrchestraDefaults.LiveStatusPath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            AtomicFile.WriteAllText(full, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Расшифровка причин отказов <c>why</c> от <c>winws2</c> (аналог <c>block_picture.py</c>).</summary>
public static class OrchestraBlockKinds
{
    public static string Describe(string? why, string? pool = null)
    {
        if (string.IsNullOrWhiteSpace(why))
            return "не отвечает";

        if (why == "udp_no_answer" && !string.Equals(pool, OrchestraCatalog.PoolQuic, StringComparison.OrdinalIgnoreCase))
            return "UDP не отвечает";

        return why switch
        {
            "cut" or "stalled" or "cut_late" or "stalled_late" => "обрыв по объёму",
            "throttled" => "замедление",
            "retrans" or "no_answer" => "запрос не доходит (по имени)",
            "silent" => "тишина после запроса",
            "rst" => "сброс соединения",
            "alert" => "подмена ответа TLS",
            "udp_no_answer" or "quic_stuck" => "UDP/QUIC режут",
            "udp_cut" => "UDP режут после первых пакетов",
            "client_alert" or "client_alert_late" or "fake_reached" or "unheard" => "стратегия ломает соединение",
            "dpi_redirect" => "заглушка провайдера вместо сайта (HTTP)",
            "closed_early" => "сервер сразу закрывает соединение",
            "syn_broken" => "стратегия с данными в SYN ломает соединение",
            "udp_stalled_late" or "voice_lost" => "звонок обрывается посреди разговора",
            "voice_cut" => "звонок замолкает после первых пакетов",
            "chat_cut" or "chat_late" => "служебный канал звонка замолкает",
            "addr_down" => "адрес закрыт (по IP)",
            "gave_up" => "браузер не дождался",
            _ => why,
        };
    }

    public static string Short(string? why, string? pool = null)
    {
        var full = Describe(why, pool);
        return full switch
        {
            "обрыв по объёму" => "обрывают ответ",
            "замедление" => "замедляют",
            "запрос не доходит (по имени)" => "режут по имени",
            "тишина после запроса" => "молчит",
            "сброс соединения" => "сбрасывают",
            "подмена ответа TLS" => "подмена ответа",
            "UDP/QUIC режут" => "режут QUIC",
            "стратегия ломает соединение" or "стратегия с данными в SYN ломает соединение" => "мешает стратегия",
            "адрес закрыт (по IP)" => "адрес закрыт",
            "заглушка провайдера вместо сайта (HTTP)" => "заглушка",
            "сервер сразу закрывает соединение" => "сервер отказал",
            _ => "не отвечает",
        };
    }
}

/// <summary>
/// Потокобезопасный счётчик статистики текущего запуска оркестратора по именованным сайтам
/// (аналог <c>SessionStats</c> в Zapret GUI — игнорирует безымянные IP/подсети торрентов и Tailscale).
/// </summary>
public sealed class OrchestraSessionStats
{
    public const int BarSeconds = 120;
    public const int HourBars = 30;
    private const int MaxSites = 3000;
    private const double TroubleWindowSeconds = 900.0;

    private static readonly HashSet<string> NamedPools = new(StringComparer.OrdinalIgnoreCase)
    {
        OrchestraCatalog.PoolTls,
        OrchestraCatalog.PoolHttp,
        OrchestraCatalog.PoolQuic,
        OrchestraCatalog.PoolDiscord,
        OrchestraCatalog.PoolMtproto,
    };

    private sealed class SiteBucket
    {
        public int Opened;
        public int ConsecutiveFails;
        public double LastAt;
        public string Why = string.Empty;
        public string Pool = string.Empty;
        public string App = string.Empty;
        public readonly Dictionary<string, int> Strategies = new(StringComparer.OrdinalIgnoreCase);
        public readonly Queue<double> Latencies = new();
    }

    private readonly object _sync = new();
    private readonly Func<double> _clock;
    private readonly double _started;
    private int _opened;
    private int _failed;
    private readonly Dictionary<long, int[]> _bars = new();
    private readonly Queue<double> _allLatencies = new();
    private readonly Dictionary<string, SiteBucket> _sites = new(StringComparer.OrdinalIgnoreCase);

    public OrchestraSessionStats(Func<double>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        _started = _clock();
    }

    /// <summary>Учитывает одно событие (<c>success</c>, <c>fail</c>, <c>late</c>) по именованному сайту.</summary>
    public void Record(string ev, string pool, string host, string strategy, double? ttfbMs, string? why, string? app)
    {
        if (ev is not ("success" or "fail" or "late"))
            return;

        var cleanHost = CleanSiteName(host);
        if (cleanHost.Length == 0 || cleanHost.Contains('/') || !NamedPools.Contains(pool))
            return;

        var now = _clock();
        lock (_sync)
        {
            if (!_sites.TryGetValue(cleanHost, out var site))
            {
                if (_sites.Count >= MaxSites)
                    return;
                site = new SiteBucket { Pool = pool };
                _sites[cleanHost] = site;
            }

            site.LastAt = now;
            if (!string.IsNullOrWhiteSpace(app))
                site.App = app.Trim();

            long barKey = (long)Math.Floor(now / BarSeconds);
            if (!_bars.TryGetValue(barKey, out var bar))
            {
                bar = [0, 0];
                _bars[barKey] = bar;
            }

            if (ev == "success")
            {
                _opened++;
                bar[0]++;
                site.Opened++;
                site.ConsecutiveFails = 0;
                if (!string.IsNullOrWhiteSpace(strategy))
                {
                    site.Strategies.TryGetValue(strategy, out var c);
                    site.Strategies[strategy] = c + 1;
                }
                if (ttfbMs is > 0 and < 60_000)
                {
                    EnqueueBounded(_allLatencies, ttfbMs.Value, 400);
                    EnqueueBounded(site.Latencies, ttfbMs.Value, 9);
                }
            }
            else if (ev == "fail")
            {
                _failed++;
                bar[1]++;
                site.ConsecutiveFails++;
                site.Why = why ?? string.Empty;
            }
            else
            {
                // Поздний ответ сервера («late»): снимаем ложную неудачу.
                _failed = Math.Max(0, _failed - 1);
                bar[1] = Math.Max(0, bar[1] - 1);
                site.ConsecutiveFails = Math.Max(0, site.ConsecutiveFails - 1);
            }

            if (_bars.Count > HourBars * 2)
            {
                var cutoff = barKey - HourBars;
                foreach (var oldKey in _bars.Keys.Where(k => k < cutoff).ToList())
                    _bars.Remove(oldKey);
            }
        }
    }

    public OrchestraSessionSnapshot Snapshot(int limit = 5)
    {
        var now = _clock();
        lock (_sync)
        {
            long lastBar = (long)Math.Floor(now / BarSeconds);
            var bars = new List<OrchestraActivityBar>(HourBars);
            for (long key = lastBar - HourBars + 1; key <= lastBar; key++)
            {
                if (_bars.TryGetValue(key, out var b))
                    bars.Add(new OrchestraActivityBar(key * BarSeconds, b[0], b[1]));
                else
                    bars.Add(new OrchestraActivityBar(key * BarSeconds, 0, 0));
            }

            var openedSites = _sites.Where(kv => kv.Value.Opened > 0).ToList();
            var favourites = openedSites
                .OrderByDescending(kv => kv.Value.Opened)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .Select(kv => ToLine(kv.Key, kv.Value, kv.Value.Opened))
                .ToList();

            var troubled = _sites
                .Where(kv => kv.Value.ConsecutiveFails >= 2 && now - kv.Value.LastAt <= TroubleWindowSeconds)
                .OrderBy(kv => kv.Value.Opened > 0)
                .ThenByDescending(kv => kv.Value.ConsecutiveFails)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .Select(kv => ToLine(kv.Key, kv.Value, kv.Value.ConsecutiveFails))
                .ToList();

            int bypassed = openedSites.Count(kv => !MainStrategy(kv.Value).StartsWith("pass", StringComparison.OrdinalIgnoreCase));

            return new OrchestraSessionSnapshot
            {
                Opened = _opened,
                Failed = _failed,
                Sites = openedSites.Count,
                Bypassed = bypassed,
                MedianAnswerMs = Median(_allLatencies),
                Seconds = (int)Math.Max(0, now - _started),
                Bars = bars,
                Favourites = favourites,
                Troubled = troubled,
            };
        }
    }

    private static OrchestraSessionSiteLine ToLine(string host, SiteBucket site, int count)
    {
        var main = MainStrategy(site);
        var app = site.App.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? site.App[..^4]
            : site.App;
        return new OrchestraSessionSiteLine(
            Host: host,
            Count: count,
            LatencyMs: Median(site.Latencies),
            UsesBypass: !main.StartsWith("pass", StringComparison.OrdinalIgnoreCase),
            App: app,
            BlockKind: OrchestraBlockKinds.Describe(site.Why, site.Pool),
            ShortReason: OrchestraBlockKinds.Short(site.Why, site.Pool));
    }

    private static string MainStrategy(SiteBucket site)
    {
        string best = string.Empty;
        int max = 0;
        foreach (var (id, count) in site.Strategies)
        {
            if (count > max)
            {
                max = count;
                best = id;
            }
        }
        return best;
    }

    private static void EnqueueBounded(Queue<double> queue, double value, int max)
    {
        queue.Enqueue(value);
        while (queue.Count > max)
            queue.Dequeue();
    }

    private static int Median(Queue<double> values)
    {
        if (values.Count == 0)
            return 0;

        var arr = values.ToArray();
        Array.Sort(arr);
        return (int)Math.Round(arr[arr.Length / 2]);
    }

    private static string CleanSiteName(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return string.Empty;

        var trimmed = host.Trim();
        return trimmed.EndsWith("#6", StringComparison.Ordinal) ? trimmed[..^2] : trimmed;
    }
}

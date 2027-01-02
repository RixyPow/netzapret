using System.Text.RegularExpressions;
using NetZapret.Zapret.Orchestra;

namespace NetZapret.Supervisor.Orchestra;

/// <summary>
/// Пассивный детектор сбоев у провайдера (аналог <c>provider_watch.py</c> в Zapret GUI).
/// Следит за «свидетелями» — сайтами, которые на этом ПК уже открывались без обхода (<c>pass</c>)
/// минимум 3 раза и почти без неудач. Если одновременно замолкают >= 3 разные сети (включая хотя бы
/// одну российскую из <c>ipset-ru-white.txt</c>) на >= 2 минуты, выпускает событие <c>provider_down</c>,
/// а после восстановления спокойной работы — <c>provider_up</c>.
/// </summary>
public sealed class OrchestraProviderWatch
{
    public const double WindowSeconds = 180.0;
    public const double HoldSeconds = 120.0;
    public const double CalmSeconds = 120.0;
    public const int NetworksThreshold = 3;
    public const double SilentShare = 0.6;
    public const double ProvenMinOk = 3.0;
    public const double ForgetSeconds = 1800.0;

    private static readonly HashSet<string> SilentReasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "silent", "retrans", "cut", "stalled", "no_answer",
    };

    private static readonly Regex PassStrategyRegex = new(@"^pass(?:_[0-9a-f]{4})?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private sealed record WitnessSample(double At, string Host, string Network, bool Opened, bool IsHome);

    private readonly object _sync = new();
    private readonly Func<string, bool> _isHome;
    private readonly Func<double> _clock;
    private readonly Dictionary<string, double[]> _proven = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<WitnessSample> _seen = new();
    private readonly Queue<(double At, bool Opened)> _all = new();
    private double _badSince;
    private double _badLast;
    private double _calmSince;
    private double _openedAt;
    private double _downSince;

    public OrchestraProviderWatch(
        IEnumerable<OrchestraPassWitness>? initialWitnesses,
        Func<string, bool> isHome,
        Func<double>? clock = null)
    {
        _isHome = isHome ?? (_ => false);
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        if (initialWitnesses is not null)
        {
            foreach (var w in initialWitnesses)
            {
                if (string.IsNullOrWhiteSpace(w.Host))
                    continue;
                if (!_proven.TryGetValue(w.Host, out var arr))
                {
                    arr = [0.0, 0.0];
                    _proven[w.Host] = arr;
                }
                arr[0] += w.Ok;
                arr[1] += w.Fail;
            }
        }
    }

    public DateTimeOffset? DownSince
    {
        get
        {
            lock (_sync)
                return _downSince > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)_downSince) : null;
        }
    }

    public DateTimeOffset? LastOpenedWithoutBypassAt
    {
        get
        {
            lock (_sync)
                return _openedAt > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)_openedAt) : null;
        }
    }

    /// <summary>Возвращает <c>bad</c> при сбое провайдера, <c>good</c> если недавно открывались сайты без обхода, иначе пусто.</summary>
    public string GetState()
    {
        double now = _clock();
        lock (_sync)
        {
            if (_downSince > 0)
                return "bad";
            if (_openedAt > 0 && now - _openedAt <= 900.0)
                return "good";
            return string.Empty;
        }
    }

    /// <summary>Учитывает одно событие движка; возвращает синтетическое событие <c>provider_down</c>/<c>provider_up</c> при смене состояния.</summary>
    public OrchestraEvent? Note(OrchestraEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);

        double now = _clock();
        lock (_sync)
        {
            if (ev.Event == "line_down" || (ev.Event == "line_up" && ev.Count >= NetworksThreshold))
            {
                int count = Math.Clamp(ev.Count > 0 ? ev.Count : NetworksThreshold, 1, 8);
                for (int i = 0; i < count; i++)
                    _seen.Enqueue(new WitnessSample(now, string.Empty, $"line-{i}", Opened: false, IsHome: false));
            }
            else if (ev.Event is "success" or "fail" && string.Equals(ev.Pool, OrchestraCatalog.PoolTls, StringComparison.OrdinalIgnoreCase))
            {
                NoteConnection(ev, opened: ev.Event == "success", now);
            }
            else
            {
                return null;
            }

            return Judge(now);
        }
    }

    private void NoteConnection(OrchestraEvent ev, bool opened, double now)
    {
        _all.Enqueue((now, opened));
        while (_all.Count > 4000)
            _all.Dequeue();

        if (!PassStrategyRegex.IsMatch(ev.Strategy ?? string.Empty))
            return;

        var host = ev.Host.Trim();
        if (host.Length == 0)
            return;

        if (!_proven.TryGetValue(host, out var counts))
        {
            counts = [0.0, 0.0];
            _proven[host] = counts;
        }

        if (counts[0] >= ProvenMinOk
            && counts[1] * 4.0 <= counts[0]
            && (opened || (!string.IsNullOrWhiteSpace(ev.Why) && SilentReasons.Contains(ev.Why))))
        {
            var ip = (ev.Ip ?? string.Empty).Trim().Trim('[', ']');
            var net = NetworkOf(ip);
            if (net.Length == 0)
                net = host;
            bool home = ip.Length > 0 && _isHome(ip);
            _seen.Enqueue(new WitnessSample(now, !string.IsNullOrWhiteSpace(ev.Sni) ? ev.Sni : host, net, opened, home));
        }

        if (opened)
        {
            counts[0] += 1.0;
            _openedAt = now;
        }
        else if (_badSince <= 0)
        {
            // Пока плохо всем, свидетель не теряет статус свидетеля.
            counts[1] += 1.0;
        }
    }

    private OrchestraEvent? Judge(double now)
    {
        while (_seen.Count > 0 && now - _seen.Peek().At > WindowSeconds)
            _seen.Dequeue();

        var latestByNet = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var sample in _seen)
            latestByNet[sample.Network] = sample.Opened;

        var silent = new HashSet<string>(StringComparer.Ordinal);
        var answering = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (net, opened) in latestByNet)
        {
            if (opened) answering.Add(net);
            else silent.Add(net);
        }

        if (_badSince > 0 && now - _badLast > ForgetSeconds)
        {
            _badSince = 0;
            if (_downSince > 0)
                return BuildEvent("provider_up", now, [], 0, forgotten: true);
        }

        int totalNets = silent.Count + answering.Count;
        if (silent.Count >= NetworksThreshold && totalNets > 0 && silent.Count >= SilentShare * totalNets)
        {
            _calmSince = 0;
            _badLast = now;
            if (_badSince <= 0)
                _badSince = now;

            if (_downSince <= 0 && now - _badSince >= HoldSeconds && MostConnectionsFail(now) && HomeNetworkIsSilent(silent))
            {
                _downSince = _badSince;
                return BuildEvent("provider_down", now, CollectSilentSites(), silent.Count, forgotten: false);
            }
        }
        else if (_badSince > 0 && answering.Count >= 2 && answering.Count > silent.Count)
        {
            if (_calmSince <= 0)
                _calmSince = now;

            if (_downSince <= 0 || now - _calmSince >= CalmSeconds)
            {
                bool wasDown = _downSince > 0;
                _badSince = 0;
                _calmSince = 0;
                if (wasDown)
                    return BuildEvent("provider_up", now, [], 0, forgotten: false);
            }
        }
        else
        {
            _calmSince = 0;
        }

        return null;
    }

    private bool MostConnectionsFail(double now)
    {
        while (_all.Count > 0 && now - _all.Peek().At > WindowSeconds)
            _all.Dequeue();

        if (_all.Count == 0)
            return false;

        int fails = 0;
        foreach (var (_, opened) in _all)
        {
            if (!opened)
                fails++;
        }

        return fails * 2 >= _all.Count;
    }

    private bool HomeNetworkIsSilent(HashSet<string> silent)
    {
        foreach (var sample in _seen)
        {
            if (sample.IsHome && silent.Contains(sample.Network))
                return true;
        }
        return false;
    }

    private List<string> CollectSilentSites()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var homeSites = new List<string>();
        var otherSites = new List<string>();

        foreach (var sample in _seen.Reverse())
        {
            if (sample.Opened || string.IsNullOrWhiteSpace(sample.Host) || sample.Host.Contains('/'))
                continue;

            var name = sample.Host.EndsWith("#6", StringComparison.Ordinal) ? sample.Host[..^2] : sample.Host;
            if (!seen.Add(name))
                continue;

            if (sample.IsHome) homeSites.Add(name);
            else otherSites.Add(name);
        }

        return homeSites.Concat(otherSites).Take(3).ToList();
    }

    private OrchestraEvent BuildEvent(string kind, double now, List<string> sites, int networks, bool forgotten)
    {
        double since = _downSince > 0 ? _downSince : now;
        int sec = Math.Max(0, (int)Math.Round(now - since));
        int minutes = Math.Max(1, (int)Math.Round(sec / 60.0));

        if (kind == "provider_up")
            _downSince = 0;

        string text = kind == "provider_up"
            ? (forgotten
                ? "Сайтов без обхода давно не открывали: чем закончился сбой у провайдера, неизвестно."
                : $"Сайты без обхода снова открываются, сбой у провайдера длился {minutes} мин.")
            : $"Похоже, проблема у провайдера: уже {minutes} мин в {networks} разных сетях не открываются сайты без обхода"
                + (sites.Count > 0 ? $" ({string.Join(", ", sites)})" : string.Empty)
                + ". Стратегии тут ни при чём.";

        return new OrchestraEvent(
            Timestamp: DateTimeOffset.FromUnixTimeSeconds((long)now),
            Event: kind,
            Pool: OrchestraCatalog.PoolTls,
            Host: "провайдер",
            Strategy: string.Empty,
            Ok: 0,
            Fail: 0,
            Count: networks,
            Ip: null,
            Port: null,
            App: null,
            Why: null,
            LatencyMs: null,
            SpeedMbit: null,
            RawLine: string.Empty,
            DurationSeconds: sec,
            DetailNote: text);
    }

    private static string NetworkOf(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
            return string.Empty;

        if (ip.Contains(':'))
        {
            var parts = ip.Split(':');
            return string.Join(':', parts.Take(3));
        }

        var lastDot = ip.LastIndexOf('.');
        return lastDot > 0 ? ip[..lastDot] : ip;
    }
}

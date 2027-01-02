using System.Collections.Concurrent;
using NetZapret.Core;
using NetZapret.Zapret.Orchestra;

namespace NetZapret.Supervisor.Orchestra;

/// <summary>
/// Живой координатор оркестратора внутри супервизора (аналог <c>OrchestraRunner</c> в Zapret GUI,
/// но без телеметрии и без скрытых правок системного файла <c>hosts</c>).
/// Связывает <see cref="OrchestraPipeListener"/>, <see cref="OrchestraSessionStats"/>,
/// <see cref="OrchestraSiteApps"/>, <see cref="OrchestraProviderWatch"/>,
/// <see cref="OrchestraUnansweredWatch"/>, <see cref="OrchestraAddressProbe"/>,
/// живую перепроверку <see cref="OrchestraClosedAddresses"/> и публикацию снимка
/// <c>runtime/orchestra/live-status.json</c>.
/// </summary>
public sealed class OrchestraRuntimeCoordinator : IAsyncDisposable
{
    private const double SynBrokenHoldSeconds = 120.0;
    private const double ProbeCooldownSeconds = 600.0;

    private readonly OrchestraPipeListener _pipe;
    private readonly OrchestraHomeNetworks _homeNetworks;
    private readonly OrchestraSiteApps _siteApps;
    private readonly OrchestraSessionStats _sessionStats;
    private readonly OrchestraProviderWatch _providerWatch;
    private readonly OrchestraUnansweredWatch _unansweredWatch;
    private readonly string _closedIpsPath;
    private readonly string _redirectsPath;
    private readonly string _liveStatusPath;
    private readonly bool _enableRedirects;

    private readonly object _stateSync = new();
    private readonly Dictionary<string, string> _activeTunnels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Queue<string>> _seenHostsByIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, double> _synBrokenAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, double> _probedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _probeGate = new(2, 2);

    private readonly CancellationTokenSource _cts = new();
    private Task? _backgroundLoop;
    private int _eventsTotal;
    private int _successes;
    private int _failures;
    private int _locksSession;
    private DateTimeOffset? _lastDpiChangeAt;
    private DateTimeOffset? _lastUnlockAt;
    private string? _providerPage;
    private volatile bool _statusDirty = true;
    private bool _disposed;

    public OrchestraRuntimeCoordinator(
        string pipeName,
        string? zapretRoot = null,
        string? dbPath = null,
        string? liveEventsPath = null,
        string? liveStatusPath = null,
        string? closedIpsPath = null,
        string? redirectsPath = null,
        string? siteAppsPath = null,
        bool enableRedirects = true)
    {
        _closedIpsPath = Path.GetFullPath(closedIpsPath ?? OrchestraDefaults.ClosedIpsPath);
        _redirectsPath = Path.GetFullPath(redirectsPath ?? OrchestraDefaults.RedirectsPath);
        _liveStatusPath = Path.GetFullPath(liveStatusPath ?? OrchestraDefaults.LiveStatusPath);
        _enableRedirects = enableRedirects;

        var homePath = OrchestraHomeNetworks.ResolvePath(zapretRoot);
        _homeNetworks = OrchestraHomeNetworks.Load(homePath);
        _siteApps = new OrchestraSiteApps(siteAppsPath);
        _sessionStats = new OrchestraSessionStats();

        var witnesses = OrchestraStore.ReadProvenPassWitnesses(dbPath);
        _providerWatch = new OrchestraProviderWatch(witnesses, ip => _homeNetworks.Contains(ip));

        _pipe = new OrchestraPipeListener(pipeName, liveEventsPath, maxEvents: 350, onEvent: HandleEngineEvent);

        _unansweredWatch = new OrchestraUnansweredWatch(
            tableReader: OrchestraUnansweredWatch.ReadWindowsTcpTable,
            namesFor: KnownNamesForIp,
            emit: HandleUnansweredEvent);
    }

    public string PipePath => _pipe.PipePath;

    public void Start()
    {
        if (_disposed || _backgroundLoop is not null)
            return;

        _pipe.Start();
        PublishStatusSnapshot();
        _backgroundLoop = Task.Run(() => BackgroundLoopAsync(_cts.Token));
    }

    /// <summary>Принимает одно событие (публично для тестов и внутреннего вызова).</summary>
    public void HandleEngineEvent(OrchestraEvent ev)
    {
        if (_disposed)
            return;

        var ipKey = (ev.Ip ?? string.Empty).Trim().Trim('[', ']');
        var monoNow = Environment.TickCount64 / 1000.0;

        if (ev.Event == "syn_broken" && ipKey.Length > 0)
            _synBrokenAt[ipKey] = monoNow;

        if (!string.IsNullOrWhiteSpace(ev.App) && !string.IsNullOrWhiteSpace(ev.Host))
            _siteApps.Note(ev.Pool, ev.Host, ev.App, ev.Timestamp);

        if (ipKey.Length > 0 && !string.IsNullOrWhiteSpace(ev.Host) && !ev.Host.Contains('/'))
            RememberIpHost(ipKey, !string.IsNullOrWhiteSpace(ev.Sni) ? ev.Sni : ev.Host);

        _sessionStats.Record(ev.Event, ev.Pool, ev.Host, ev.Strategy, ev.TtfbMs ?? ev.LatencyMs, ev.Why, ev.App);

        lock (_stateSync)
        {
            _eventsTotal++;
            switch (ev.Event)
            {
                case "success":
                    _successes++;
                    break;
                case "fail":
                    _failures++;
                    break;
                case "late":
                    _failures = Math.Max(0, _failures - 1);
                    break;
                case "lock":
                    _locksSession++;
                    break;
                case "dpi_changed":
                    if (_lastDpiChangeAt is null || ev.Timestamp > _lastDpiChangeAt)
                        _lastDpiChangeAt = ev.Timestamp;
                    break;
                case "unlock":
                    if (_lastUnlockAt is null || ev.Timestamp > _lastUnlockAt)
                        _lastUnlockAt = ev.Timestamp;
                    break;
                case "portal":
                    _providerPage = ev.Location ?? "страница провайдера";
                    break;
                case "portal_over":
                    _providerPage = null;
                    break;
                case "tunnel":
                case "tunnel_past":
                    var name = ev.Driver ?? "VPN";
                    _activeTunnels[name] = name;
                    break;
                case "tunnel_over":
                    var ended = ev.Driver ?? "VPN";
                    _activeTunnels.Remove(ended);
                    break;
            }
            _statusDirty = true;
        }

        if (_providerWatch.Note(ev) is { } providerChange)
        {
            _pipe.EmitSyntheticEvent(providerChange);
            _statusDirty = true;
        }

        if (ev.Event == "addr_blocked" && ipKey.Length > 0)
            ScheduleAddressProbe(ev.Host, ev.Pool, ipKey, ev.Port ?? 443);
    }

    private void HandleUnansweredEvent(OrchestraEvent ev)
    {
        if (_disposed)
            return;

        var ipKey = (ev.Ip ?? string.Empty).Trim().Trim('[', ']');
        var monoNow = Environment.TickCount64 / 1000.0;

        if (ipKey.Length > 0
            && _synBrokenAt.TryGetValue(ipKey, out var synAt)
            && monoNow - synAt < SynBrokenHoldSeconds)
        {
            // Тишина вызвана стратегией с данными в SYN — движок уже учёл это, не бан по IP.
            return;
        }

        _pipe.EmitSyntheticEvent(ev);
        HandleEngineEvent(ev);

        if (ipKey.Length > 0)
            ScheduleAddressProbe(ev.Host, ev.Pool, ipKey, ev.Port ?? 443);
    }

    private void ScheduleAddressProbe(string host, string pool, string ip, int port)
    {
        if (!OrchestraAddressProbe.IsProbeableGlobalIp(ip) || _homeNetworks.Contains(ip))
            return;

        var now = Environment.TickCount64 / 1000.0;
        if (_probedAt.TryGetValue(ip, out var last) && now - last < ProbeCooldownSeconds)
            return;

        _probedAt[ip] = now;
        _ = Task.Run(() => ProbeAndHealAsync(host, pool, ip, port, _cts.Token), CancellationToken.None);
    }

    private async Task ProbeAndHealAsync(string host, string pool, string ip, int port, CancellationToken ct)
    {
        try
        {
            await _probeGate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            var probe = await OrchestraAddressProbe.ProbeAddressAsync(ip, port, ct: ct).ConfigureAwait(false);
            if (probe.Verdict is AddressProbeVerdict.Skipped)
                return;

            string? goodIp = null;
            if (probe.Verdict is AddressProbeVerdict.IpBanned or AddressProbeVerdict.TlsSilent)
            {
                bool tlsOnly = probe.Verdict == AddressProbeVerdict.TlsSilent;
                OrchestraClosedAddresses.Add(ip, tlsOnly: tlsOnly, path: _closedIpsPath);

                // Для видеосерверов (googlevideo.com / c.youtube.com) подмена на соседа даёт 400/421;
                // закрытие в closed-ips.txt само переводит плеер на запасной узел.
                if (_enableRedirects && !string.IsNullOrWhiteSpace(host) && !OrchestraAddressProbe.HasSpareServers(host))
                {
                    goodIp = await OrchestraAddressProbe.FindAlternativeIpv4Async(host, ip, ct: ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(goodIp))
                        OrchestraRedirects.AddVerified(ip, goodIp, host, path: _redirectsPath);
                }
            }

            var fallbackEvent = new OrchestraEvent(
                Timestamp: DateTimeOffset.UtcNow,
                Event: "addr_fallback",
                Pool: string.IsNullOrWhiteSpace(pool) ? OrchestraCatalog.PoolTls : pool,
                Host: string.IsNullOrWhiteSpace(host) ? ip : host,
                Strategy: string.Empty,
                Ok: 0,
                Fail: 0,
                Count: 1,
                Ip: ip,
                Port: port,
                App: null,
                Why: probe.VerdictCode,
                LatencyMs: probe.TcpMs >= 0 ? probe.TcpMs : null,
                SpeedMbit: null,
                RawLine: string.Empty,
                ProbeVerdict: probe.VerdictCode,
                GoodIp: goodIp);

            _pipe.EmitSyntheticEvent(fallbackEvent);
            _statusDirty = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            _probeGate.Release();
        }
    }

    private async Task BackgroundLoopAsync(CancellationToken ct)
    {
        long lastStatusPublish = Environment.TickCount64;
        long lastClosedRecheck = Environment.TickCount64;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (OperatingSystem.IsWindows())
            {
                try { _unansweredWatch.Scan(); }
                catch (Exception) { }
            }

            long now = Environment.TickCount64;
            if (_statusDirty || now - lastStatusPublish >= 5_000)
            {
                PublishStatusSnapshot();
                lastStatusPublish = now;
            }

            if (now - lastClosedRecheck >= (long)OrchestraClosedAddresses.RecheckInterval.TotalMilliseconds)
            {
                lastClosedRecheck = now;
                try
                {
                    var reopened = await OrchestraClosedAddresses.FindReopenedAsync(_closedIpsPath, ct: ct).ConfigureAwait(false);
                    if (reopened.Count > 0 && OrchestraClosedAddresses.Remove(reopened, _closedIpsPath))
                    {
                        foreach (var ip in reopened)
                        {
                            _pipe.EmitSyntheticEvent(new OrchestraEvent(
                                Timestamp: DateTimeOffset.UtcNow,
                                Event: "rest_over",
                                Pool: OrchestraCatalog.PoolTls,
                                Host: KnownNamesForIp(ip).FirstOrDefault() ?? ip,
                                Strategy: string.Empty,
                                Ok: 0,
                                Fail: 0,
                                Count: 1,
                                Ip: ip,
                                Port: 443,
                                App: null,
                                Why: null,
                                LatencyMs: null,
                                SpeedMbit: null,
                                RawLine: string.Empty));
                        }
                        _statusDirty = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                }
            }
        }
    }

    public OrchestraLiveStatus BuildLiveStatus()
    {
        int eventsTotal, successes, failures, locksSession;
        DateTimeOffset? lastDpi, lastUnlock;
        string? activeTunnel, providerPage;

        lock (_stateSync)
        {
            eventsTotal = _eventsTotal;
            successes = _successes;
            failures = _failures;
            locksSession = _locksSession;
            lastDpi = _lastDpiChangeAt;
            lastUnlock = _lastUnlockAt;
            activeTunnel = _activeTunnels.Values.FirstOrDefault();
            providerPage = _providerPage;
            _statusDirty = false;
        }

        return new OrchestraLiveStatus
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            EventsTotal = eventsTotal,
            Successes = successes,
            Failures = failures,
            LocksSession = locksSession,
            LastDpiChangeAt = lastDpi,
            LastUnlockAt = lastUnlock,
            ActiveTunnel = activeTunnel,
            ProviderPage = providerPage,
            ProviderDownSince = _providerWatch.DownSince,
            ProviderState = _providerWatch.GetState(),
            ActiveClosedIps = OrchestraClosedAddresses.ReadActive(_closedIpsPath).Count,
            ActiveRedirects = OrchestraRedirects.ReadActive(_redirectsPath).Count,
            Session = _sessionStats.Snapshot(limit: 5),
        };
    }

    private void PublishStatusSnapshot()
    {
        try { BuildLiveStatus().Save(_liveStatusPath); }
        catch (Exception) { }
    }

    private void RememberIpHost(string ip, string host)
    {
        var clean = host.Trim();
        if (clean.EndsWith("#6", StringComparison.Ordinal))
            clean = clean[..^2];

        lock (_stateSync)
        {
            if (!_seenHostsByIp.TryGetValue(ip, out var q))
            {
                q = new Queue<string>();
                _seenHostsByIp[ip] = q;
            }
            if (!q.Contains(clean, StringComparer.OrdinalIgnoreCase))
            {
                q.Enqueue(clean);
                while (q.Count > 8)
                    q.Dequeue();
            }
            if (_seenHostsByIp.Count > 4096)
                _seenHostsByIp.Clear();
        }
    }

    private IReadOnlyList<string> KnownNamesForIp(string ip)
    {
        lock (_stateSync)
        {
            if (_seenHostsByIp.TryGetValue(ip, out var q))
                return q.Reverse().ToList();
        }
        return [];
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }

        if (_backgroundLoop is not null)
        {
            try { await _backgroundLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception) { }
        }

        PublishStatusSnapshot();
        _siteApps.Save();
        await _pipe.DisposeAsync().ConfigureAwait(false);
        _probeGate.Dispose();
        _cts.Dispose();
    }
}

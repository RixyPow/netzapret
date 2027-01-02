using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using NetZapret.Core;

namespace NetZapret.Zapret.Orchestra;

/// <summary>
/// Хранит соответствие <c>(пул, сайт) → какие программы его открывали</c>
/// (аналог <c>site_apps.json</c> в Zapret GUI), чтобы в таблице сайтов были видны значки
/// вроде <c>chrome.exe</c>, <c>discord.exe</c> или <c>steam.exe</c>.
/// </summary>
public sealed class OrchestraSiteApps
{
    private const int MaxEntries = 20_000;

    private sealed record Row(string Pool, string Host, string App, long SeenUnixSeconds);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _path;
    private readonly object _sync = new();
    private readonly Dictionary<(string Pool, string Host), Dictionary<string, long>> _map = new();
    private long _lastSavedTicks;
    private bool _dirty;

    public OrchestraSiteApps(string? path = null)
    {
        _path = Path.GetFullPath(path ?? OrchestraDefaults.SiteAppsPath);
        LoadExisting();
    }

    /// <summary>Запоминает, что программа <paramref name="app"/> открыла сайт <paramref name="host"/> в пуле <paramref name="pool"/>.</summary>
    public void Note(string pool, string host, string? app, DateTimeOffset? seenAt = null)
    {
        if (string.IsNullOrWhiteSpace(app) || string.IsNullOrWhiteSpace(host) || host.Contains('/'))
            return;

        var p = pool.Trim().ToLowerInvariant();
        var h = host.Trim().ToLowerInvariant();
        var a = app.Trim();
        long ts = (seenAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();

        bool shouldSave;
        lock (_sync)
        {
            if (!_map.TryGetValue((p, h), out var apps))
            {
                apps = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                _map[(p, h)] = apps;
            }

            bool fresh = !apps.ContainsKey(a);
            apps[a] = ts;
            _dirty = true;

            var elapsedMs = Environment.TickCount64 - _lastSavedTicks;
            shouldSave = elapsedMs > (fresh ? 5_000 : 60_000);
        }

        if (shouldSave)
            Save();
    }

    /// <summary>Возвращает программы сайта (самые свежие первыми).</summary>
    public IReadOnlyList<string> AppsFor(string pool, string host)
    {
        var key = (pool.Trim().ToLowerInvariant(), host.Trim().ToLowerInvariant());
        lock (_sync)
        {
            if (!_map.TryGetValue(key, out var apps) || apps.Count == 0)
                return [];

            return apps.OrderByDescending(kv => kv.Value)
                .Select(kv => kv.Key)
                .ToList();
        }
    }

    /// <summary>Сбрасывает накопленный словарь на диск (атомарно, не больше 20 000 записей).</summary>
    public void Save()
    {
        List<Row> rows;
        lock (_sync)
        {
            if (!_dirty)
                return;

            _dirty = false;
            _lastSavedTicks = Environment.TickCount64;
            rows = [];
            foreach (var ((pool, host), apps) in _map)
            {
                foreach (var (app, seen) in apps)
                    rows.Add(new Row(pool, host, app, seen));
            }
        }

        if (rows.Count > MaxEntries)
        {
            rows.Sort(static (a, b) => a.SeenUnixSeconds.CompareTo(b.SeenUnixSeconds));
            rows = rows[^MaxEntries..];
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(rows, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Статическое чтение снимка с диска для окна и <c>nz</c>.</summary>
    public static IReadOnlyDictionary<(string Pool, string Host), IReadOnlyList<string>> ReadAll(string? path = null)
    {
        var full = Path.GetFullPath(path ?? OrchestraDefaults.SiteAppsPath);
        if (!File.Exists(full))
            return new Dictionary<(string, string), IReadOnlyList<string>>();

        try
        {
            var json = File.ReadAllText(full, Encoding.UTF8);
            var rows = JsonSerializer.Deserialize<List<Row>>(json, JsonOptions);
            if (rows is null || rows.Count == 0)
                return new Dictionary<(string, string), IReadOnlyList<string>>();

            return rows
                .GroupBy(r => (r.Pool.ToLowerInvariant(), r.Host.ToLowerInvariant()))
                .ToDictionary(
                    g => g.Key,
                    g => (IReadOnlyList<string>)g
                        .GroupBy(x => x.App, StringComparer.OrdinalIgnoreCase)
                        .Select(a => (App: a.First().App, Seen: a.Max(x => x.SeenUnixSeconds)))
                        .OrderByDescending(x => x.Seen)
                        .Select(x => x.App)
                        .ToList());
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Dictionary<(string, string), IReadOnlyList<string>>();
        }
    }

    private void LoadExisting()
    {
        if (!File.Exists(_path))
            return;

        try
        {
            var json = File.ReadAllText(_path, Encoding.UTF8);
            var rows = JsonSerializer.Deserialize<List<Row>>(json, JsonOptions);
            if (rows is null)
                return;

            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.Pool) || string.IsNullOrWhiteSpace(row.Host) || string.IsNullOrWhiteSpace(row.App))
                    continue;

                var key = (row.Pool.ToLowerInvariant(), row.Host.ToLowerInvariant());
                if (!_map.TryGetValue(key, out var apps))
                {
                    apps = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    _map[key] = apps;
                }
                apps[row.App] = row.SeenUnixSeconds;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
        }
    }
}

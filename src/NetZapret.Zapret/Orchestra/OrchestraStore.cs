using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NetZapret.Core;

namespace NetZapret.Zapret.Orchestra;

/// <summary>Статистика последнего сеанса работы оркестратора (таблица <c>run</c>).</summary>
public sealed record OrchestraRunInfo(
    long Id,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    long Chooses,
    long Successes,
    long Fails,
    long Locks,
    long Unlocks,
    long DpiChanges);

/// <summary>Сводка базы знаний оркестратора (без персональных доменов — годится для отчёта поддержки).</summary>
public sealed record OrchestraSummary(
    bool DatabaseExists,
    int TotalHosts,
    int LockedHosts,
    int UserLockedHosts,
    int UserBlockedCount,
    int StrategyCount,
    IReadOnlyDictionary<string, int> LockedByPool,
    OrchestraRunInfo? LastRun);

/// <summary>Изученный хост в базе оркестратора.</summary>
public sealed record OrchestraHostEntry(
    string Pool,
    string Host,
    string? LockedStrategy,
    bool IsUserLocked,
    double Ok,
    double Fail,
    double? LatencyMs,
    double? SpeedKbs,
    DateTimeOffset? UpdatedAt,
    IReadOnlyList<string> BlockedStrategies)
{
    /// <summary>Доля успехов (0..100), если были наблюдения.</summary>
    public double? SuccessRatePercent =>
        Ok + Fail > 0.001 ? Math.Round(Ok / (Ok + Fail) * 100.0, 1) : null;
}

/// <summary>Статистика конкретной стратегии для выбранного хоста.</summary>
public sealed record OrchestraHostStrategyStat(
    string StrategyId,
    string Title,
    double Ok,
    double Fail,
    double? LatencyMs,
    double? SpeedKbs,
    bool IsLocked,
    bool IsUserLocked,
    bool IsUserBlocked);

/// <summary>Переносимый снимок базы знаний оркестратора (экспорт/импорт между ПК).</summary>
public sealed record OrchestraKnowledgeExport
{
    public int FormatVersion { get; init; } = 1;
    public DateTimeOffset ExportedAt { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<OrchestraLockRecord> UserLocks { get; init; } = [];
    public IReadOnlyList<OrchestraLockRecord> HostLocks { get; init; } = [];
    public IReadOnlyList<OrchestraLockRecord> UserBlocks { get; init; } = [];
}

public sealed record OrchestraLockRecord(string Pool, string Host, string StrategyId);

/// <summary>Одна запрещённая пользователем стратегия для вкладки «Запреты».</summary>
public sealed record OrchestraBanEntry(string Pool, string Host, string StrategyId, string StrategyTitle);

/// <summary>Свидетель <c>pass</c> из базы знаний для детектора сбоев провайдера (<c>ProviderWatch</c>).</summary>
public sealed record OrchestraPassWitness(string Host, double Ok, double Fail);

/// <summary>Резервная копия знаний оркестратора перед сбросом или импортом (аналог <c>knowledge_copy.py</c>).</summary>
public sealed record OrchestraKnowledgeCopy(
    DateTimeOffset CreatedAt,
    string Reason,
    int Sites,
    string FilePath)
{
    public const string ReasonReset = "reset";
    public const string ReasonImport = "import";

    public string ReasonWord => Reason switch
    {
        ReasonImport => "до импорта знаний",
        _ => "до сброса обучения",
    };

    public string SummaryText =>
        $"{CreatedAt.ToLocalTime():dd.MM HH:mm}, {ReasonWord}, сайтов: {Sites}";
}

/// <summary>
/// Чтение и ручное управление SQLite-базой обучения нативного C-оркестратора <c>winws2</c>.
/// </summary>
/// <remarks>
/// Использует ту же схему таблиц WAL, которую создаёт <c>winws2.exe</c>
/// (<c>meta</c>, <c>strategy</c>, <c>strategy_stat</c>, <c>host_stat</c>,
/// <c>host_lock</c>, <c>user_lock</c>, <c>user_block</c>, <c>run</c>).
/// Все подключения открываются с <c>Pooling=False</c>, чтобы не удерживать дескрипторы
/// файла после закрытия и не мешать перезапуску или сбросу базы.
/// </remarks>
public static class OrchestraStore
{
    private const string EnsureSchemaSql = """
        PRAGMA journal_mode=WAL;
        PRAGMA synchronous=NORMAL;
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);
        CREATE TABLE IF NOT EXISTS strategy(pool TEXT, id TEXT, tier INTEGER, PRIMARY KEY(pool, id));
        CREATE TABLE IF NOT EXISTS strategy_stat(pool TEXT, id TEXT, ok REAL, fail REAL, t REAL, PRIMARY KEY(pool, id));
        CREATE TABLE IF NOT EXISTS host_stat(pool TEXT, host TEXT, id TEXT, ok REAL, fail REAL, t REAL, ms REAL, nms INTEGER, kbs REAL, nkbs INTEGER, PRIMARY KEY(pool, host, id));
        CREATE TABLE IF NOT EXISTS host_lock(pool TEXT, host TEXT, id TEXT, t REAL, PRIMARY KEY(pool, host));
        CREATE TABLE IF NOT EXISTS user_block(pool TEXT, host TEXT, id TEXT, PRIMARY KEY(pool, host, id));
        CREATE TABLE IF NOT EXISTS user_lock(pool TEXT, host TEXT, id TEXT, PRIMARY KEY(pool, host));
        CREATE TABLE IF NOT EXISTS run(id INTEGER PRIMARY KEY, started REAL, ended REAL, chooses INTEGER, successes INTEGER, fails INTEGER, locks INTEGER, unlocks INTEGER, dpi_changes INTEGER);
        INSERT OR IGNORE INTO meta VALUES('schema_version', '1');
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Читает обезличенную сводку базы обучения (без имён доменов).</summary>
    public static OrchestraSummary ReadSummary(string? dbPath = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        if (!File.Exists(path))
            return EmptySummary(exists: false);

        try
        {
            using var conn = OpenReadOnly(path);
            int totalHosts = QueryInt(conn, """
                SELECT COUNT(*) FROM (
                    SELECT pool, host FROM host_stat
                    UNION SELECT pool, host FROM host_lock
                    UNION SELECT pool, host FROM user_lock
                )
                """);
            int lockedHosts = QueryInt(conn, """
                SELECT COUNT(*) FROM (
                    SELECT pool, host FROM host_lock
                    UNION SELECT pool, host FROM user_lock
                )
                """);
            int userLocked = QueryInt(conn, "SELECT COUNT(*) FROM user_lock");
            int userBlocked = QueryInt(conn, "SELECT COUNT(*) FROM user_block");
            int strategyCount = QueryInt(conn, "SELECT COUNT(*) FROM strategy");

            var lockedByPool = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT pool, COUNT(*) FROM (
                        SELECT pool, host FROM host_lock
                        UNION SELECT pool, host FROM user_lock
                    ) GROUP BY pool
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(0))
                        lockedByPool[reader.GetString(0)] = reader.GetInt32(1);
                }
            }

            OrchestraRunInfo? lastRun = null;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT id, started, ended, chooses, successes, fails, locks, unlocks, dpi_changes
                    FROM run ORDER BY id DESC LIMIT 1
                    """;
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    lastRun = new OrchestraRunInfo(
                        Id: reader.GetInt64(0),
                        StartedAt: ReadUnixTime(reader, 1),
                        EndedAt: ReadUnixTime(reader, 2),
                        Chooses: ReadInt64OrZero(reader, 3),
                        Successes: ReadInt64OrZero(reader, 4),
                        Fails: ReadInt64OrZero(reader, 5),
                        Locks: ReadInt64OrZero(reader, 6),
                        Unlocks: ReadInt64OrZero(reader, 7),
                        DpiChanges: ReadInt64OrZero(reader, 8));
                }
            }

            return new OrchestraSummary(
                DatabaseExists: true,
                TotalHosts: totalHosts,
                LockedHosts: lockedHosts,
                UserLockedHosts: userLocked,
                UserBlockedCount: userBlocked,
                StrategyCount: strategyCount,
                LockedByPool: lockedByPool,
                LastRun: lastRun);
        }
        catch (SqliteException)
        {
            return EmptySummary(exists: true);
        }
        catch (IOException)
        {
            return EmptySummary(exists: true);
        }
    }

    /// <summary>Читает список изученных и закреплённых хостов из базы.</summary>
    public static IReadOnlyList<OrchestraHostEntry> ReadHosts(
        string? poolFilter = null,
        string? search = null,
        string? dbPath = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        if (!File.Exists(path))
            return [];

        try
        {
            using var conn = OpenReadOnly(path);

            var userLocks = new Dictionary<(string Pool, string Host), string>();
            var hostLocks = new Dictionary<(string Pool, string Host), (string Id, DateTimeOffset? At)>();
            var userBlocks = new Dictionary<(string Pool, string Host), List<string>>();
            var stats = new Dictionary<(string Pool, string Host), (double Ok, double Fail, double? Ms, double? Kbs, DateTimeOffset? At, string? BestId, double BestOk)>();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT pool, host, id FROM user_lock";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(0) && !r.IsDBNull(1) && !r.IsDBNull(2))
                        userLocks[(r.GetString(0), r.GetString(1))] = r.GetString(2);
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT pool, host, id, t FROM host_lock";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(0) && !r.IsDBNull(1) && !r.IsDBNull(2))
                        hostLocks[(r.GetString(0), r.GetString(1))] = (r.GetString(2), ReadUnixTime(r, 3));
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT pool, host, id FROM user_block";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (r.IsDBNull(0) || r.IsDBNull(1) || r.IsDBNull(2))
                        continue;

                    var key = (r.GetString(0), r.GetString(1));
                    if (!userBlocks.TryGetValue(key, out var list))
                    {
                        list = [];
                        userBlocks[key] = list;
                    }
                    list.Add(r.GetString(2));
                }
            }

            bool hasSpeedCols = TableHasColumn(conn, "host_stat", "ms");
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = hasSpeedCols
                    ? "SELECT pool, host, id, ok, fail, t, ms, kbs FROM host_stat"
                    : "SELECT pool, host, id, ok, fail, t, NULL, NULL FROM host_stat";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (r.IsDBNull(0) || r.IsDBNull(1) || r.IsDBNull(2))
                        continue;

                    var key = (r.GetString(0), r.GetString(1));
                    var id = r.GetString(2);
                    double ok = r.IsDBNull(3) ? 0 : r.GetDouble(3);
                    double fail = r.IsDBNull(4) ? 0 : r.GetDouble(4);
                    var at = ReadUnixTime(r, 5);
                    double? ms = r.IsDBNull(6) ? null : r.GetDouble(6);
                    double? kbs = r.IsDBNull(7) ? null : r.GetDouble(7);

                    if (!stats.TryGetValue(key, out var cur))
                    {
                        stats[key] = (ok, fail, ms, kbs, at, id, ok);
                    }
                    else
                    {
                        bool isLockedId = (userLocks.TryGetValue(key, out var ul) && ul == id)
                            || (hostLocks.TryGetValue(key, out var hl) && hl.Id == id);
                        bool pickMetrics = isLockedId || ok > cur.BestOk;
                        stats[key] = (
                            cur.Ok + ok,
                            cur.Fail + fail,
                            pickMetrics && ms is > 0 ? ms : cur.Ms,
                            pickMetrics && kbs is > 0 ? kbs : cur.Kbs,
                            at is not null && (cur.At is null || at > cur.At) ? at : cur.At,
                            pickMetrics ? id : cur.BestId,
                            Math.Max(cur.BestOk, ok));
                    }
                }
            }

            var allKeys = new HashSet<(string Pool, string Host)>(stats.Keys);
            allKeys.UnionWith(hostLocks.Keys);
            allKeys.UnionWith(userLocks.Keys);

            var needle = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
            var pool = string.IsNullOrWhiteSpace(poolFilter) ? null : poolFilter.Trim();

            var result = new List<OrchestraHostEntry>(allKeys.Count);

            foreach (var key in allKeys)
            {
                if (pool is not null && !string.Equals(key.Pool, pool, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (needle is not null
                    && !key.Host.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    && !(userLocks.TryGetValue(key, out var uTmp) && uTmp.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    && !(hostLocks.TryGetValue(key, out var hTmp) && hTmp.Id.Contains(needle, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                bool isUserLocked = userLocks.TryGetValue(key, out var userLockId);
                hostLocks.TryGetValue(key, out var autoLock);
                stats.TryGetValue(key, out var st);
                userBlocks.TryGetValue(key, out var blocked);

                string? locked = isUserLocked ? userLockId : autoLock.Id;
                DateTimeOffset? updatedAt = st.At ?? autoLock.At;

                result.Add(new OrchestraHostEntry(
                    Pool: key.Pool,
                    Host: key.Host,
                    LockedStrategy: locked,
                    IsUserLocked: isUserLocked,
                    Ok: Math.Round(st.Ok, 1),
                    Fail: Math.Round(st.Fail, 1),
                    LatencyMs: st.Ms is > 0 ? Math.Round(st.Ms.Value, 0) : null,
                    SpeedKbs: st.Kbs is > 0 ? Math.Round(st.Kbs.Value, 0) : null,
                    UpdatedAt: updatedAt,
                    BlockedStrategies: blocked ?? []));
            }

            return result
                .OrderByDescending(e => e.IsUserLocked)
                .ThenByDescending(e => e.LockedStrategy is not null)
                .ThenByDescending(e => e.UpdatedAt ?? DateTimeOffset.MinValue)
                .ThenBy(e => e.Host, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (SqliteException)
        {
            return [];
        }
        catch (IOException)
        {
            return [];
        }
    }

    /// <summary>Возвращает статистику всех стратегий для конкретного <paramref name="host"/> в пуле <paramref name="pool"/>.</summary>
    public static IReadOnlyList<OrchestraHostStrategyStat> ReadHostStrategies(
        string pool,
        string host,
        string? dbPath = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        if (!File.Exists(path) || string.IsNullOrWhiteSpace(pool) || string.IsNullOrWhiteSpace(host))
            return [];

        try
        {
            using var conn = OpenReadOnly(path);

            string? userLock = QueryString(conn, "SELECT id FROM user_lock WHERE pool=@p AND host=@h", pool, host);
            string? hostLock = QueryString(conn, "SELECT id FROM host_lock WHERE pool=@p AND host=@h", pool, host);
            var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id FROM user_block WHERE pool=@p AND host=@h";
                cmd.Parameters.AddWithValue("@p", pool);
                cmd.Parameters.AddWithValue("@h", host);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(0))
                        blocked.Add(r.GetString(0));
                }
            }

            var byId = new Dictionary<string, OrchestraHostStrategyStat>(StringComparer.OrdinalIgnoreCase);
            bool hasSpeedCols = TableHasColumn(conn, "host_stat", "ms");

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = hasSpeedCols
                    ? "SELECT id, ok, fail, ms, kbs FROM host_stat WHERE pool=@p AND host=@h"
                    : "SELECT id, ok, fail, NULL, NULL FROM host_stat WHERE pool=@p AND host=@h";
                cmd.Parameters.AddWithValue("@p", pool);
                cmd.Parameters.AddWithValue("@h", host);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (r.IsDBNull(0))
                        continue;

                    var id = r.GetString(0);
                    byId[id] = new OrchestraHostStrategyStat(
                        StrategyId: id,
                        Title: OrchestraCatalog.StrategyTitle(pool, id),
                        Ok: r.IsDBNull(1) ? 0 : Math.Round(r.GetDouble(1), 1),
                        Fail: r.IsDBNull(2) ? 0 : Math.Round(r.GetDouble(2), 1),
                        LatencyMs: r.IsDBNull(3) ? null : Math.Round(r.GetDouble(3), 0),
                        SpeedKbs: r.IsDBNull(4) ? null : Math.Round(r.GetDouble(4), 0),
                        IsLocked: string.Equals(hostLock, id, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(userLock, id, StringComparison.OrdinalIgnoreCase),
                        IsUserLocked: string.Equals(userLock, id, StringComparison.OrdinalIgnoreCase),
                        IsUserBlocked: blocked.Contains(id));
                }
            }

            foreach (var extraId in new[] { userLock, hostLock }.Concat(blocked).Where(s => !string.IsNullOrWhiteSpace(s)))
            {
                if (!byId.ContainsKey(extraId!))
                {
                    byId[extraId!] = new OrchestraHostStrategyStat(
                        StrategyId: extraId!,
                        Title: OrchestraCatalog.StrategyTitle(pool, extraId),
                        Ok: 0,
                        Fail: 0,
                        LatencyMs: null,
                        SpeedKbs: null,
                        IsLocked: string.Equals(hostLock, extraId, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(userLock, extraId, StringComparison.OrdinalIgnoreCase),
                        IsUserLocked: string.Equals(userLock, extraId, StringComparison.OrdinalIgnoreCase),
                        IsUserBlocked: blocked.Contains(extraId!));
                }
            }

            return byId.Values
                .OrderByDescending(s => s.IsUserLocked)
                .ThenByDescending(s => s.IsLocked)
                .ThenBy(s => s.IsUserBlocked)
                .ThenByDescending(s => s.Ok)
                .ThenBy(s => s.Fail)
                .ToList();
        }
        catch (SqliteException)
        {
            return [];
        }
    }

    /// <summary>Закрепляет стратегию за хостом вручную (<c>user_lock</c> + <c>host_lock</c>). Действует после перезапуска <c>winws2</c>.</summary>
    public static void SetUserLock(string pool, string host, string strategyId, string? dbPath = null)
    {
        var p = NormalizeToken(pool);
        var h = NormalizeToken(host);
        var s = NormalizeToken(strategyId);
        if (p.Length == 0 || h.Length == 0 || s.Length == 0)
            return;

        using var conn = OpenReadWrite(dbPath);
        using var tx = conn.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Exec(conn, tx, "DELETE FROM user_block WHERE pool=@p AND host=@h AND id=@s", p, h, s);
        Exec(conn, tx, "INSERT OR REPLACE INTO user_lock(pool, host, id) VALUES(@p, @h, @s)", p, h, s);
        Exec(conn, tx, "INSERT OR REPLACE INTO host_lock(pool, host, id, t) VALUES(@p, @h, @s, @t)", p, h, s, now);

        tx.Commit();
    }

    /// <summary>Снимает закрепление стратегии (и ручное, и автоматическое) с хоста.</summary>
    public static void ClearUserLock(string pool, string host, string? dbPath = null)
    {
        var p = NormalizeToken(pool);
        var h = NormalizeToken(host);
        if (p.Length == 0 || h.Length == 0)
            return;

        using var conn = OpenReadWrite(dbPath);
        using var tx = conn.BeginTransaction();
        Exec(conn, tx, "DELETE FROM user_lock WHERE pool=@p AND host=@h", p, h);
        Exec(conn, tx, "DELETE FROM host_lock WHERE pool=@p AND host=@h", p, h);
        tx.Commit();
    }

    /// <summary>Запрещает оркестратору использовать конкретную стратегию для хоста (<c>user_block</c>).</summary>
    public static void AddUserBlock(string pool, string host, string strategyId, string? dbPath = null)
    {
        var p = NormalizeToken(pool);
        var h = NormalizeToken(host);
        var s = NormalizeToken(strategyId);
        if (p.Length == 0 || h.Length == 0 || s.Length == 0)
            return;

        using var conn = OpenReadWrite(dbPath);
        using var tx = conn.BeginTransaction();

        Exec(conn, tx, "INSERT OR IGNORE INTO user_block(pool, host, id) VALUES(@p, @h, @s)", p, h, s);
        Exec(conn, tx, "DELETE FROM user_lock WHERE pool=@p AND host=@h AND id=@s", p, h, s);
        Exec(conn, tx, "DELETE FROM host_lock WHERE pool=@p AND host=@h AND id=@s", p, h, s);

        tx.Commit();
    }

    /// <summary>Читает все запрещённые пользователем стратегии (для вкладки «Запреты»).</summary>
    public static IReadOnlyList<OrchestraBanEntry> ReadUserBlocks(string? dbPath = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        if (!File.Exists(path))
            return [];

        try
        {
            using var conn = OpenReadOnly(path);
            var list = new List<OrchestraBanEntry>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT pool, host, id FROM user_block ORDER BY host COLLATE NOCASE, pool, id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(0) || r.IsDBNull(1) || r.IsDBNull(2))
                    continue;
                var pool = r.GetString(0);
                var host = r.GetString(1);
                var id = r.GetString(2);
                list.Add(new OrchestraBanEntry(pool, host, id, OrchestraCatalog.StrategyTitle(pool, id)));
            }
            return list;
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            return [];
        }
    }

    /// <summary>Снимает запрет конкретной стратегии для хоста (<c>user_block</c>).</summary>
    public static bool RemoveUserBlock(string pool, string host, string strategyId, string? dbPath = null)
    {
        var p = NormalizeToken(pool);
        var h = NormalizeToken(host);
        var s = NormalizeToken(strategyId);
        if (p.Length == 0 || h.Length == 0 || s.Length == 0)
            return false;

        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        if (!File.Exists(path))
            return false;

        using var conn = OpenReadWrite(path);
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM user_block WHERE pool=@p AND host=@h AND id=@s";
        cmd.Parameters.AddWithValue("@p", p);
        cmd.Parameters.AddWithValue("@h", h);
        cmd.Parameters.AddWithValue("@s", s);
        int affected = cmd.ExecuteNonQuery();
        tx.Commit();
        return affected > 0;
    }

    /// <summary>Снимает все ручные запреты стратегий (<c>user_block</c>).</summary>
    public static int ClearAllUserBlocks(string? dbPath = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        if (!File.Exists(path))
            return 0;

        using var conn = OpenReadWrite(path);
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM user_block";
        int affected = cmd.ExecuteNonQuery();
        tx.Commit();
        return affected;
    }

    /// <summary>Читает сайты, ранее открывавшиеся в пуле TLS без обхода (<c>pass*</c>), для <c>ProviderWatch</c>.</summary>
    public static IReadOnlyList<OrchestraPassWitness> ReadProvenPassWitnesses(string? dbPath = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        if (!File.Exists(path))
            return [];

        try
        {
            using var conn = OpenReadOnly(path);
            var map = new Dictionary<string, (double Ok, double Fail)>(StringComparer.OrdinalIgnoreCase);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT host, ok, fail FROM host_stat WHERE pool='tls' AND (id='pass' OR id LIKE 'pass_%')";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(0))
                    continue;
                var host = r.GetString(0);
                double ok = r.IsDBNull(1) ? 0 : r.GetDouble(1);
                double fail = r.IsDBNull(2) ? 0 : r.GetDouble(2);
                if (map.TryGetValue(host, out var cur))
                    map[host] = (cur.Ok + ok, cur.Fail + fail);
                else
                    map[host] = (ok, fail);
            }
            return map.Select(kv => new OrchestraPassWitness(kv.Key, kv.Value.Ok, kv.Value.Fail)).ToList();
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            return [];
        }
    }

    /// <summary>
    /// Забывает изученные стратегии и закрепления для сайта (и его выделенных частей <c>*.host</c>)
    /// в указанном пуле (или во всех пулах, если <paramref name="pool"/> пуст).
    /// Ручные запреты стратегий (<c>user_block</c>) и ручные закрепления на отдельных поддоменах сохраняются
    /// (как в <c>native_store.py:forget_host</c> Zapret GUI).
    /// </summary>
    public static void ForgetHost(string? pool, string host, string? dbPath = null)
    {
        var h = NormalizeToken(host);
        if (h.Length == 0)
            return;

        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        if (!File.Exists(path))
            return;

        var escapedPart = "%." + h.Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);

        using var conn = OpenReadWrite(path);
        using var tx = conn.BeginTransaction();

        if (string.IsNullOrWhiteSpace(pool))
        {
            foreach (var table in new[] { "host_stat", "host_lock", "user_lock" })
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"DELETE FROM {table} WHERE host=@h";
                cmd.Parameters.AddWithValue("@h", h);
                cmd.ExecuteNonQuery();
            }

            foreach (var table in new[] { "host_stat", "host_lock" })
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"DELETE FROM {table} WHERE host LIKE @part ESCAPE '\\'";
                cmd.Parameters.AddWithValue("@part", escapedPart);
                cmd.ExecuteNonQuery();
            }
        }
        else
        {
            var p = NormalizeToken(pool);
            foreach (var table in new[] { "host_stat", "host_lock", "user_lock" })
                Exec(conn, tx, $"DELETE FROM {table} WHERE pool=@p AND host=@h", p, h);

            foreach (var table in new[] { "host_stat", "host_lock" })
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"DELETE FROM {table} WHERE pool=@p AND host LIKE @part ESCAPE '\\'";
                cmd.Parameters.AddWithValue("@p", p);
                cmd.Parameters.AddWithValue("@part", escapedPart);
                cmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    /// <summary>
    /// Сохраняет самостоятельную SQLite-копию текущих знаний перед сбросом или импортом
    /// (до 3 последних копий, аналог <c>knowledge_copy.py</c>). Возвращает путь к копии или <c>null</c>, если база пуста.
    /// </summary>
    public static string? SaveKnowledgeBackup(string reason, string? dbPath = null, string? backupsDir = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        if (!File.Exists(path) || IsEmpty(path))
            return null;

        var dir = Path.GetFullPath(backupsDir ?? ResolveBackupsDir(path));
        Directory.CreateDirectory(dir);

        var existing = ListBackupFiles(dir);
        long epoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (existing.Count > 0 && epoch <= existing[0].Epoch)
            epoch = existing[0].Epoch + 1;

        var safeReason = string.Equals(reason, OrchestraKnowledgeCopy.ReasonImport, StringComparison.OrdinalIgnoreCase)
            ? OrchestraKnowledgeCopy.ReasonImport
            : OrchestraKnowledgeCopy.ReasonReset;

        var finalPath = Path.Combine(dir, $"{epoch}-{safeReason}.sqlite");
        var partPath = finalPath + ".part";

        try
        {
            using (var source = OpenReadOnly(path))
            using (var target = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = partPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString()))
            {
                target.Open();
                source.BackupDatabase(target);
                using var cmd = target.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode=DELETE;";
                cmd.ExecuteNonQuery();
            }

            File.Move(partPath, finalPath, overwrite: true);

            // Храним не больше 3 последних копий.
            foreach (var old in ListBackupFiles(dir).Skip(3))
            {
                try { File.Delete(old.FilePath); }
                catch (IOException) { }
            }

            return finalPath;
        }
        catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException)
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); }
            catch (IOException) { }
            return null;
        }
    }

    /// <summary>Возвращает последнюю сохранённую копию знаний для кнопки «Вернуть прежние знания».</summary>
    public static OrchestraKnowledgeCopy? GetLastBackup(string? dbPath = null, string? backupsDir = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        var dir = Path.GetFullPath(backupsDir ?? ResolveBackupsDir(path));
        var files = ListBackupFiles(dir);
        if (files.Count == 0)
            return null;

        var newest = files[0];
        var summary = ReadSummary(newest.FilePath);
        return new OrchestraKnowledgeCopy(
            CreatedAt: DateTimeOffset.FromUnixTimeSeconds(newest.Epoch),
            Reason: newest.Reason,
            Sites: summary.TotalHosts,
            FilePath: newest.FilePath);
    }

    /// <summary>
    /// Восстанавливает знания из последней сохранённой копии одной транзакцией и удаляет использованную копию
    /// (следующая по давности становится последней, как в <c>knowledge_copy.py:bring_back</c>).
    /// </summary>
    public static OrchestraKnowledgeCopy RestoreLastBackup(string? dbPath = null, string? backupsDir = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        var dir = Path.GetFullPath(backupsDir ?? ResolveBackupsDir(path));
        var copy = GetLastBackup(path, dir)
            ?? throw new InvalidOperationException("Сохранённой копии прежних знаний нет.");

        string[] tables = ["host_stat", "host_lock", "user_lock", "user_block", "strategy_stat"];

        using (var conn = OpenReadWrite(path))
        {
            using (var attach = conn.CreateCommand())
            {
                attach.CommandText = "ATTACH DATABASE @old AS old_backup";
                attach.Parameters.AddWithValue("@old", copy.FilePath);
                attach.ExecuteNonQuery();
            }

            try
            {
                using var tx = conn.BeginTransaction();
                foreach (var table in tables)
                {
                    var mainCols = ReadColumns(conn, tx, "main", table);
                    var oldCols = ReadColumns(conn, tx, "old_backup", table);
                    var common = mainCols.Where(c => oldCols.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();

                    using (var del = conn.CreateCommand())
                    {
                        del.Transaction = tx;
                        del.CommandText = $"DELETE FROM main.{table}";
                        del.ExecuteNonQuery();
                    }

                    if (common.Count > 0)
                    {
                        var colList = string.Join(", ", common);
                        using var ins = conn.CreateCommand();
                        ins.Transaction = tx;
                        ins.CommandText = $"INSERT INTO main.{table}({colList}) SELECT {colList} FROM old_backup.{table}";
                        ins.ExecuteNonQuery();
                    }
                }
                tx.Commit();
            }
            finally
            {
                using var detach = conn.CreateCommand();
                detach.CommandText = "DETACH DATABASE old_backup";
                detach.ExecuteNonQuery();
            }
        }

        try { File.Delete(copy.FilePath); }
        catch (IOException) { }

        return copy;
    }

    /// <summary>
    /// Сбрасывает обучение и закрепления, но сохраняет ручные запреты (<c>user_block</c>)
    /// и предварительно делает копию знаний для отката (как «Сбросить обучение» в Zapret GUI).
    /// </summary>
    public static string? ClearLearned(string? dbPath = null, string? backupsDir = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        if (!File.Exists(path))
            return null;

        var backupPath = SaveKnowledgeBackup(OrchestraKnowledgeCopy.ReasonReset, path, backupsDir);

        using var conn = OpenReadWrite(path);
        using var tx = conn.BeginTransaction();
        foreach (var table in new[] { "host_stat", "host_lock", "user_lock", "strategy_stat" })
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"DELETE FROM {table}";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();

        return backupPath;
    }

    /// <summary>
    /// Сбрасывает всю базу обучения оркестратора (включая запреты), предварительно сохранив
    /// резервную копию знаний для отката.
    /// </summary>
    public static string? ResetAll(string? dbPath = null, string? backupsDir = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        if (!File.Exists(path))
            return null;

        var backupPath = SaveKnowledgeBackup(OrchestraKnowledgeCopy.ReasonReset, path, backupsDir);
        if (backupPath is null)
        {
            try
            {
                backupPath = path + ".bak";
                File.Copy(path, backupPath, overwrite: true);
            }
            catch (IOException)
            {
                backupPath = null;
            }
        }

        using var conn = OpenReadWrite(path);
        using var tx = conn.BeginTransaction();
        foreach (var table in new[] { "host_stat", "host_lock", "user_lock", "user_block", "strategy_stat", "run" })
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"DELETE FROM {table}";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();

        return backupPath;
    }

    /// <summary>Экспортирует закреплённые стратегии и блокировки в переносимый JSON-файл.</summary>
    public static OrchestraKnowledgeExport ExportJson(string targetFilePath, string? dbPath = null)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        var userLocks = new List<OrchestraLockRecord>();
        var hostLocks = new List<OrchestraLockRecord>();
        var userBlocks = new List<OrchestraLockRecord>();

        if (File.Exists(path))
        {
            using var conn = OpenReadOnly(path);
            ReadTriples(conn, "SELECT pool, host, id FROM user_lock ORDER BY pool, host", userLocks);
            ReadTriples(conn, "SELECT pool, host, id FROM host_lock ORDER BY pool, host", hostLocks);
            ReadTriples(conn, "SELECT pool, host, id FROM user_block ORDER BY pool, host, id", userBlocks);
        }

        var snapshot = new OrchestraKnowledgeExport
        {
            FormatVersion = 1,
            ExportedAt = DateTimeOffset.UtcNow,
            UserLocks = userLocks,
            HostLocks = hostLocks,
            UserBlocks = userBlocks,
        };

        AtomicFile.WriteAllText(targetFilePath, JsonSerializer.Serialize(snapshot, JsonOptions));
        return snapshot;
    }

    /// <summary>Импортирует закреплённые стратегии и блокировки из JSON-файла в базу обучения (с автокопией прежних знаний).</summary>
    public static (int ImportedLocks, int ImportedBlocks) ImportJson(string sourceFilePath, string? dbPath = null, string? backupsDir = null)
    {
        var json = File.ReadAllText(sourceFilePath, Encoding.UTF8);
        var snapshot = JsonSerializer.Deserialize<OrchestraKnowledgeExport>(json, JsonOptions)
            ?? throw new InvalidDataException("Файл базы знаний оркестратора пуст или повреждён.");

        SaveKnowledgeBackup(OrchestraKnowledgeCopy.ReasonImport, dbPath, backupsDir);

        using var conn = OpenReadWrite(dbPath);
        using var tx = conn.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int locks = 0, blocks = 0;

        foreach (var item in snapshot.HostLocks ?? [])
        {
            if (IsValidTriple(item))
            {
                Exec(conn, tx, "INSERT OR REPLACE INTO host_lock(pool, host, id, t) VALUES(@p, @h, @s, @t)",
                    item.Pool.Trim(), item.Host.Trim(), item.StrategyId.Trim(), now);
                locks++;
            }
        }

        foreach (var item in snapshot.UserLocks ?? [])
        {
            if (IsValidTriple(item))
            {
                Exec(conn, tx, "INSERT OR REPLACE INTO user_lock(pool, host, id) VALUES(@p, @h, @s)",
                    item.Pool.Trim(), item.Host.Trim(), item.StrategyId.Trim());
                Exec(conn, tx, "INSERT OR REPLACE INTO host_lock(pool, host, id, t) VALUES(@p, @h, @s, @t)",
                    item.Pool.Trim(), item.Host.Trim(), item.StrategyId.Trim(), now);
                locks++;
            }
        }

        foreach (var item in snapshot.UserBlocks ?? [])
        {
            if (IsValidTriple(item))
            {
                Exec(conn, tx, "INSERT OR IGNORE INTO user_block(pool, host, id) VALUES(@p, @h, @s)",
                    item.Pool.Trim(), item.Host.Trim(), item.StrategyId.Trim());
                blocks++;
            }
        }

        tx.Commit();
        return (locks, blocks);
    }

    /// <summary>
    /// Форматирует обезличенную сводку оркестратора для <c>SupportReport</c> (<c>orchestra-summary.txt</c>):
    /// строго без имён посещённых сайтов и личных путей.
    /// </summary>
    public static string FormatAnonymousReport(AppSettings settings, string? dbPath = null)
    {
        var summary = ReadSummary(dbPath);
        var sb = new StringBuilder();
        sb.AppendLine($"Режим десинка: {OrchestraDefaults.Word(settings.DesyncEngine)}");
        sb.AppendLine($"Правила закрепления: успехов {OrchestraDefaults.ClampLockSuccesses(settings.OrchestraLockSuccesses)}, неудач для снятия {OrchestraDefaults.ClampUnlockFails(settings.OrchestraUnlockFails)}");
        sb.AppendLine($"Программы оркестратора: {OrchestraDefaults.ProgramsModeWord(settings.OrchestraProgramsMode)}"
            + (settings.OrchestraProgramsMode != OrchestraProgramsMode.All
                ? $" ({OrchestraDefaults.NormalizeProgramNames(settings.OrchestraPrograms).Count})"
                : string.Empty));
        sb.AppendLine($"Быстрый YouTube QUIC и голос Discord: {(settings.OrchestraPinMediaUdp ? "вкл." : "выкл.")}");
        sb.AppendLine($"Игровой UDP / прочий TCP: {(settings.OrchestraGameUdp ? "вкл." : "выкл.")}");
        sb.AppendLine($"Прямой обход тяжёлых загрузок (WN_DIRECT): {(settings.OrchestraDirectBypass ? "вкл." : "выкл.")}");
        sb.AppendLine($"Возврат TCP-окна после wssize (WN_WINDOW): {(settings.OrchestraWindowRestore ? "вкл." : "выкл.")}");
        sb.AppendLine($"Подмена закрытых по IP адресов (WN_REDIRECT): {(settings.OrchestraRedirectClosedIps ? "вкл." : "выкл.")}");
        sb.AppendLine($"База знаний: {(summary.DatabaseExists ? "есть" : "ещё не создавалась")}");

        if (summary.DatabaseExists)
        {
            sb.AppendLine($"Изучено хостов: {summary.TotalHosts}");
            sb.AppendLine($"Закреплено хостов: {summary.LockedHosts} (вручную: {summary.UserLockedHosts})");
            sb.AppendLine($"Заблокировано стратегий вручную: {summary.UserBlockedCount}");
            sb.AppendLine($"Стратегий в таблице базы: {summary.StrategyCount}");

            if (summary.LockedByPool.Count > 0)
            {
                var pools = string.Join(", ", summary.LockedByPool
                    .OrderByDescending(kv => kv.Value)
                    .Select(kv => $"{kv.Key}={kv.Value}"));
                sb.AppendLine($"Закреплено по пулам: {pools}");
            }

            if (summary.LastRun is { } run)
            {
                sb.AppendLine($"Последний сеанс #{run.Id}: выборов {run.Chooses}, успехов {run.Successes}, отказов {run.Fails}, закреплений {run.Locks}, снятий {run.Unlocks}, смен DPI {run.DpiChanges}");
            }
        }

        return sb.ToString();
    }

    private static OrchestraSummary EmptySummary(bool exists) =>
        new(exists, 0, 0, 0, 0, 0, new Dictionary<string, int>(), null);

    private static SqliteConnection OpenReadOnly(string path)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 3,
        };
        var conn = new SqliteConnection(builder.ToString());
        conn.Open();
        return conn;
    }

    private static SqliteConnection OpenReadWrite(string? dbPath)
    {
        var path = Path.GetFullPath(dbPath ?? OrchestraDefaults.DatabasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 3,
        };
        var conn = new SqliteConnection(builder.ToString());
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA busy_timeout=3000; " + EnsureSchemaSql;
            cmd.ExecuteNonQuery();
        }

        return conn;
    }

    private static int QueryInt(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var val = cmd.ExecuteScalar();
        return val is null or DBNull ? 0 : Convert.ToInt32(val, CultureInfo.InvariantCulture);
    }

    private static string? QueryString(SqliteConnection conn, string sql, string pool, string host)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@p", pool);
        cmd.Parameters.AddWithValue("@h", host);
        var val = cmd.ExecuteScalar();
        return val is string s ? s : null;
    }

    private static bool TableHasColumn(SqliteConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!r.IsDBNull(1) && string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void ReadTriples(SqliteConnection conn, string sql, List<OrchestraLockRecord> target)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!r.IsDBNull(0) && !r.IsDBNull(1) && !r.IsDBNull(2))
                target.Add(new OrchestraLockRecord(r.GetString(0), r.GetString(1), r.GetString(2)));
        }
    }

    private static void Exec(SqliteConnection conn, SqliteTransaction tx, string sql, string pool, string host, string? strategy = null, long? time = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@p", pool);
        cmd.Parameters.AddWithValue("@h", host);
        if (strategy is not null)
            cmd.Parameters.AddWithValue("@s", strategy);
        if (time is not null)
            cmd.Parameters.AddWithValue("@t", time.Value);
        cmd.ExecuteNonQuery();
    }

    private static DateTimeOffset? ReadUnixTime(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return null;

        var sec = reader.GetDouble(ordinal);
        if (!double.IsFinite(sec) || sec <= 0)
            return null;

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds((long)sec);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static long ReadInt64OrZero(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0 : reader.GetInt64(ordinal);

    private static bool IsValidTriple(OrchestraLockRecord? item) =>
        item is not null
        && !string.IsNullOrWhiteSpace(item.Pool)
        && !string.IsNullOrWhiteSpace(item.Host)
        && !string.IsNullOrWhiteSpace(item.StrategyId);

    private static string NormalizeToken(string? value) => value?.Trim() ?? string.Empty;

    private static bool IsEmpty(string path)
    {
        try
        {
            using var conn = OpenReadOnly(path);
            foreach (var table in new[] { "host_stat", "host_lock", "user_lock", "user_block", "strategy_stat" })
            {
                if (QueryInt(conn, $"SELECT EXISTS(SELECT 1 FROM {table} LIMIT 1)") > 0)
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            return true;
        }
    }

    private static string ResolveBackupsDir(string dbFullPath)
    {
        var defaultDb = Path.GetFullPath(OrchestraDefaults.DatabasePath);
        if (string.Equals(dbFullPath, defaultDb, StringComparison.OrdinalIgnoreCase))
            return OrchestraDefaults.KnowledgeBackupsDirectory;

        var parent = Path.GetDirectoryName(dbFullPath) ?? ".";
        var grandParent = Path.GetDirectoryName(parent) ?? parent;
        return Path.Combine(grandParent, "orchestra-copies");
    }

    private static List<(long Epoch, string Reason, string FilePath)> ListBackupFiles(string dir)
    {
        var result = new List<(long Epoch, string Reason, string FilePath)>();
        if (!Directory.Exists(dir))
            return result;

        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.sqlite"))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                var dash = stem.IndexOf('-');
                if (dash <= 0 || dash >= stem.Length - 1)
                    continue;

                if (!long.TryParse(stem[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out long epoch))
                    continue;

                var reason = stem[(dash + 1)..];
                if (reason is OrchestraKnowledgeCopy.ReasonReset or OrchestraKnowledgeCopy.ReasonImport)
                    result.Add((epoch, reason, file));
            }
        }
        catch (IOException)
        {
        }

        result.Sort(static (a, b) => b.Epoch.CompareTo(a.Epoch));
        return result;
    }

    private static List<string> ReadColumns(SqliteConnection conn, SqliteTransaction tx, string schema, string table)
    {
        var cols = new List<string>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA {schema}.table_info({table})";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!r.IsDBNull(1))
                cols.Add(r.GetString(1));
        }
        return cols;
    }
}

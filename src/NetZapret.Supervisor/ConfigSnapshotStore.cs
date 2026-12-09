using System.Text;
using NetZapret.Core;
using NetZapret.Core.Rules;

namespace NetZapret.Supervisor;

/// <summary>Метаданные сохранённого снимка настроек, правил и своих списков.</summary>
public sealed record ConfigSnapshotMeta(string Id, string Label, DateTime CreatedAtUtc);

/// <summary>Активный таймер автоматического отката, ждущий подтверждения.</summary>
public sealed record PendingAutoRollback(string SnapshotId, string Reason, DateTime ExpiresAtUtc)
{
    /// <summary>Сколько целых секунд осталось до автоматического отката.</summary>
    public int SecondsRemaining => Math.Max(0, (int)Math.Ceiling((ExpiresAtUtc - DateTime.UtcNow).TotalSeconds));
}

/// <summary>
/// Потокобезопасное хранилище снимков конфигурации NetZapret и таймер автоотката.
/// </summary>
/// <remarks>
/// Защищает пользователя от ситуации, когда ИИ-агент меняет пресет, режим, DNS или
/// сервер, теряет связь со своим облачным API и не может сам вернуть прежние настройки.
/// Хранит копии <c>netzapret.json</c>, <c>rules.user.yaml</c> и файлов из <c>config/lists/own/</c>.
/// </remarks>
public sealed class ConfigSnapshotStore : IDisposable
{
    private const int MaxSnapshots = 20;
    private const long MaxOwnListBytes = 5 * 1024 * 1024;

    private sealed record StoredSnapshot(
        ConfigSnapshotMeta Meta,
        byte[]? SettingsBytes,
        byte[]? UserRulesBytes,
        IReadOnlyDictionary<string, byte[]> OwnLists);

    private readonly string _settingsPath;
    private readonly string _userRulesPath;
    private readonly string _ownListsRoot;
    private readonly Action<string>? _log;

    private readonly object _sync = new();
    private readonly List<StoredSnapshot> _snapshots = [];

    private CancellationTokenSource? _rollbackTimerCts;
    private PendingAutoRollback? _pending;
    private bool _disposed;

    public ConfigSnapshotStore(
        string? settingsPath = null,
        string? userRulesPath = null,
        string? ownListsRoot = null,
        Action<string>? log = null)
    {
        _settingsPath = Path.GetFullPath(settingsPath ?? AppSettings.DefaultPath);
        _userRulesPath = Path.GetFullPath(userRulesPath ?? UserRulesFile.DefaultPath);
        _ownListsRoot = Path.GetFullPath(ownListsRoot ?? Path.Combine("config", "lists", "own"));
        _log = log;
    }

    /// <summary>Создаёт снимок текущих настроек, правил и своих списков.</summary>
    public ConfigSnapshotMeta Create(string label)
    {
        var cleanLabel = string.IsNullOrWhiteSpace(label) ? "снимок" : label.Trim();
        var id = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var meta = new ConfigSnapshotMeta(id, cleanLabel, DateTime.UtcNow);

        var settingsBytes = TryReadBytes(_settingsPath);
        var userRulesBytes = TryReadBytes(_userRulesPath);
        var ownLists = CaptureOwnLists();

        lock (_sync)
        {
            _snapshots.Add(new StoredSnapshot(meta, settingsBytes, userRulesBytes, ownLists));

            while (_snapshots.Count > MaxSnapshots)
                _snapshots.RemoveAt(0);
        }

        return meta;
    }

    /// <summary>Возвращает список сохранённых снимков от новых к старым.</summary>
    public IReadOnlyList<ConfigSnapshotMeta> List()
    {
        lock (_sync)
            return _snapshots.Select(s => s.Meta).Reverse().ToList();
    }

    /// <summary>Восстанавливает состояние файлов из указанного (или последнего) снимка.</summary>
    public bool TryRestore(string? snapshotId, out ConfigSnapshotMeta? restored, out string? error)
    {
        StoredSnapshot? snap;

        lock (_sync)
        {
            if (_snapshots.Count == 0)
            {
                restored = null;
                error = "Нет ни одного сохранённого снимка.";
                return false;
            }

            snap = string.IsNullOrWhiteSpace(snapshotId)
                ? _snapshots[^1]
                : _snapshots.LastOrDefault(s => string.Equals(s.Meta.Id, snapshotId.Trim(), StringComparison.OrdinalIgnoreCase));

            if (snap is null)
            {
                restored = null;
                error = $"Снимок «{snapshotId}» не найден.";
                return false;
            }
        }

        try
        {
            RestoreFile(_settingsPath, snap.SettingsBytes);
            RestoreFile(_userRulesPath, snap.UserRulesBytes);
            RestoreOwnLists(snap.OwnLists);

            restored = snap.Meta;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            restored = null;
            error = "Не удалось восстановить снимок: " + ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>
    /// Взводит таймер автоматического отката. Если <see cref="Confirm"/> не вызван вовремя,
    /// автоматически восстанавливает снимок и зовёт <paramref name="onRolledBackAsync"/>.
    /// </summary>
    public PendingAutoRollback ArmAutoRollback(
        string snapshotId,
        string reason,
        TimeSpan timeout,
        Func<ConfigSnapshotMeta, Task>? onRolledBackAsync = null)
    {
        if (timeout < TimeSpan.FromSeconds(5))
            timeout = TimeSpan.FromSeconds(5);
        if (timeout > TimeSpan.FromMinutes(10))
            timeout = TimeSpan.FromMinutes(10);

        CancellationTokenSource nextCts = new();
        PendingAutoRollback pending = new(snapshotId, reason, DateTime.UtcNow + timeout);

        lock (_sync)
        {
            if (_disposed)
            {
                nextCts.Dispose();
                return pending;
            }

            CancelTimerLocked();
            _rollbackTimerCts = nextCts;
            _pending = pending;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(timeout, nextCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            bool shouldRestore = false;
            lock (_sync)
            {
                if (!_disposed && ReferenceEquals(_rollbackTimerCts, nextCts))
                {
                    _pending = null;
                    _rollbackTimerCts = null;
                    shouldRestore = true;
                }
            }

            if (!shouldRestore)
                return;

            nextCts.Dispose();

            if (TryRestore(snapshotId, out var meta, out var err) && meta is not null)
            {
                _log?.Invoke($"автооткат: подтверждение не получено, возвращён снимок «{meta.Label}» ({meta.Id})");
                if (onRolledBackAsync is not null)
                {
                    try
                    {
                        await onRolledBackAsync(meta).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke("автооткат: ошибка перезапуска после отката: " + LogSecrets.Scrub(ex.GetBaseException().Message));
                    }
                }
            }
            else if (err is not null)
            {
                _log?.Invoke("автооткат не сработал: " + LogSecrets.Scrub(err));
            }
        });

        return pending;
    }

    /// <summary>Возвращает текущий активный таймер автоотката или <c>null</c>.</summary>
    public PendingAutoRollback? GetPending()
    {
        lock (_sync)
            return _pending;
    }

    /// <summary>Подтверждает изменения и снимает таймер автоотката.</summary>
    public bool Confirm(out PendingAutoRollback? confirmed)
    {
        lock (_sync)
        {
            confirmed = _pending;
            if (_pending is null)
                return false;

            CancelTimerLocked();
            return true;
        }
    }

    /// <summary>Снимает таймер автоотката без подтверждения (например, при ручном откате).</summary>
    public void CancelPending()
    {
        lock (_sync)
            CancelTimerLocked();
    }

    private void CancelTimerLocked()
    {
        _pending = null;

        if (_rollbackTimerCts is not null)
        {
            try
            {
                _rollbackTimerCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _rollbackTimerCts.Dispose();
            _rollbackTimerCts = null;
        }
    }

    private IReadOnlyDictionary<string, byte[]> CaptureOwnLists()
    {
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(_ownListsRoot))
            return result;

        long totalBytes = 0;

        try
        {
            foreach (var file in Directory.EnumerateFiles(_ownListsRoot, "*.txt", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(_ownListsRoot, file);
                var bytes = TryReadBytes(file);
                if (bytes is null)
                    continue;

                if (totalBytes + bytes.Length > MaxOwnListBytes)
                    break;

                totalBytes += bytes.Length;
                result[rel] = bytes;
            }
        }
        catch (Exception)
        {
        }

        return result;
    }

    private void RestoreOwnLists(IReadOnlyDictionary<string, byte[]> saved)
    {
        if (Directory.Exists(_ownListsRoot))
        {
            foreach (var existing in Directory.EnumerateFiles(_ownListsRoot, "*.txt", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(_ownListsRoot, existing);
                if (!saved.ContainsKey(rel))
                {
                    try
                    {
                        File.Delete(existing);
                    }
                    catch (IOException)
                    {
                    }
                }
            }
        }

        foreach (var (rel, bytes) in saved)
        {
            var full = Path.GetFullPath(Path.Combine(_ownListsRoot, rel));
            var rootPrefix = _ownListsRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            RestoreFile(full, bytes);
        }
    }

    private static byte[]? TryReadBytes(string path)
    {
        if (!File.Exists(path))
            return null;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                return File.ReadAllBytes(path);
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(40);
            }
        }

        return null;
    }

    private static void RestoreFile(string path, byte[]? bytes)
    {
        if (bytes is null)
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 9)
                {
                    Thread.Sleep(40);
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception)
            {
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            CancelTimerLocked();
        }
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetZapret.Core;

namespace NetZapret.Zapret.Orchestra;

/// <summary>Проверенная пара подмены закрытого по IP адреса (<c>WN_REDIRECT</c>, только IPv4).</summary>
public sealed record OrchestraRedirectPair(string BadIp, string GoodIp, long UntilUnixSeconds, string? Host = null);

/// <summary>
/// Управляет проверенными парами подмены закрытых адресов для <c>winws2</c> (<c>WN_REDIRECT</c> +
/// <c>--wf-raw-part=@redirect.filter.txt</c>, аналог <c>address_redirect.py</c> в Zapret GUI).
/// Работает целиком внутри <c>winws2</c>, не трогает системный файл <c>hosts</c> и действует даже с DoH в браузере.
/// </summary>
public static class OrchestraRedirects
{
    /// <summary>Срок действия проверенной пары — 24 часа (как <c>TTL_S = 24 * 3600</c> в Zapret GUI).</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);

    /// <summary>
    /// Предел числа пар в фильтре WinDivert: каждая пара добавляет ~5 BPF-инструкций,
    /// а фильтр ограничен ~256 инструкциями (как <c>MAX_PAIRS = 12</c> в Zapret GUI).
    /// </summary>
    public const int MaxPairs = 12;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private sealed record StoredEntry(
        [property: JsonPropertyName("good")] string Good,
        [property: JsonPropertyName("until")] double Until,
        [property: JsonPropertyName("verified")] bool Verified,
        [property: JsonPropertyName("host")] string? Host = null);

    /// <summary>Возвращает действующие проверенные пары (самые свежие, не больше <paramref name="limit"/>, отсортированные по BadIp).</summary>
    public static IReadOnlyList<OrchestraRedirectPair> ReadActive(
        string? path = null,
        DateTimeOffset? now = null,
        int limit = MaxPairs)
    {
        var full = Path.GetFullPath(path ?? OrchestraDefaults.RedirectsPath);
        long moment = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var map = LoadMap(full);

        var live = new List<OrchestraRedirectPair>();
        foreach (var (bad, entry) in map)
        {
            if (!entry.Verified || entry.Until <= moment)
                continue;
            if (!IsIPv4(bad) || !IsIPv4(entry.Good) || string.Equals(bad, entry.Good, StringComparison.Ordinal))
                continue;

            live.Add(new OrchestraRedirectPair(bad, entry.Good, (long)entry.Until, entry.Host));
        }

        return live
            .OrderByDescending(p => p.UntilUnixSeconds)
            .Take(Math.Max(0, limit))
            .OrderBy(p => p.BadIp, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Запоминает проверенную пару <paramref name="badIp"/> → <paramref name="goodIp"/> на 24 ч.
    /// Возвращает <c>true</c>, если пара новая или изменился рабочий адрес (движку нужен перезапуск).
    /// </summary>
    public static bool AddVerified(
        string badIp,
        string goodIp,
        string? host = null,
        string? path = null,
        DateTimeOffset? now = null,
        TimeSpan? ttl = null)
    {
        if (!TryNormalizeIPv4(badIp, out var bad) || !TryNormalizeIPv4(goodIp, out var good) || bad == good)
            return false;

        var full = Path.GetFullPath(path ?? OrchestraDefaults.RedirectsPath);
        long moment = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        long until = moment + (long)Math.Max(300, (ttl ?? DefaultTtl).TotalSeconds);

        var data = LoadMap(full)
            .Where(kv => kv.Value.Verified && kv.Value.Until > moment && IsIPv4(kv.Key) && IsIPv4(kv.Value.Good))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        bool fresh = !data.TryGetValue(bad, out var prev) || !string.Equals(prev.Good, good, StringComparison.Ordinal);
        data[bad] = new StoredEntry(good, until, Verified: true, Host: string.IsNullOrWhiteSpace(host) ? prev?.Host : host.Trim());

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            AtomicFile.WriteAllText(full, JsonSerializer.Serialize(data, JsonOptions));
            return fresh;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Удаляет одну пару подмены из файла.</summary>
    public static bool Remove(string badIp, string? path = null)
    {
        if (!TryNormalizeIPv4(badIp, out var bad))
            return false;

        var full = Path.GetFullPath(path ?? OrchestraDefaults.RedirectsPath);
        var data = LoadMap(full);
        if (!data.Remove(bad))
            return false;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            AtomicFile.WriteAllText(full, JsonSerializer.Serialize(data, JsonOptions));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Значение переменной окружения <c>WN_REDIRECT</c> (<c>bad1&gt;good1;bad2&gt;good2</c>).</summary>
    public static string BuildEnvValue(IReadOnlyList<OrchestraRedirectPair> pairs) =>
        string.Join(';', pairs.Select(p => $"{p.BadIp}>{p.GoodIp}"));

    /// <summary>Текст части фильтра WinDivert (<c>ip.DstAddr==bad or ip.SrcAddr==good</c>).</summary>
    public static string BuildFilterText(IReadOnlyList<OrchestraRedirectPair> pairs) =>
        string.Join(" or ", pairs.Select(p => $"ip.DstAddr=={p.BadIp} or ip.SrcAddr=={p.GoodIp}"));

    /// <summary>
    /// Записывает файл <c>redirect.filter.txt</c> для <c>--wf-raw-part=@...</c> и возвращает его путь,
    /// либо <c>null</c>, если активных пар нет.
    /// </summary>
    public static string? WriteFilterFile(IReadOnlyList<OrchestraRedirectPair> pairs, string? filterPath = null)
    {
        var full = Path.GetFullPath(filterPath ?? OrchestraDefaults.RedirectFilterPath);
        if (pairs.Count == 0)
        {
            try
            {
                if (File.Exists(full))
                    File.Delete(full);
            }
            catch (IOException)
            {
            }
            return null;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            AtomicFile.WriteAllText(full, BuildFilterText(pairs) + "\n");
            return full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Dictionary<string, StoredEntry> LoadMap(string fullPath)
    {
        if (!File.Exists(fullPath))
            return new Dictionary<string, StoredEntry>(StringComparer.Ordinal);

        try
        {
            var json = File.ReadAllText(fullPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<Dictionary<string, StoredEntry>>(json, JsonOptions)
                ?? new Dictionary<string, StoredEntry>(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return new Dictionary<string, StoredEntry>(StringComparer.Ordinal);
        }
    }

    private static bool IsIPv4(string? text) => TryNormalizeIPv4(text, out _);

    private static bool TryNormalizeIPv4(string? text, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        if (!IPAddress.TryParse(text.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;

        normalized = ip.ToString();
        return true;
    }
}

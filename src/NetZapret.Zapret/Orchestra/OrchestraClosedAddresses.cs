using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using NetZapret.Core;

namespace NetZapret.Zapret.Orchestra;

/// <summary>Одна запись в <c>closed-ips.txt</c>.</summary>
public sealed record OrchestraClosedIpEntry(string Ip, long UntilUnixSeconds, bool IsTlsOnly);

/// <summary>
/// Управляет файлом <c>closed-ips.txt</c>, который <c>winws2</c> перечитывает на лету
/// (<c>:closed_ips=...</c>, аналог <c>closed_addresses.py</c> в Zapret GUI).
/// Формат строки строго совпадает с движком: <c>&lt;ip&gt; &lt;unix_epoch_until&gt; [tls]\n</c>.
/// </summary>
public static class OrchestraClosedAddresses
{
    /// <summary>Срок жизни записи по умолчанию — 1 час (как <c>TTL_S = 3600</c> в Zapret GUI).</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(1);

    /// <summary>Интервал фоновой перепроверки — 2 минуты (как <c>RECHECK_S = 120</c> в Zapret GUI).</summary>
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(120);

    private const string TlsMarker = "tls";
    private const string NeutralTlsSni = "example.com";

    /// <summary>Читает все действующие записи (не истёкшие к <paramref name="now"/>).</summary>
    public static IReadOnlyList<OrchestraClosedIpEntry> ReadActive(string? path = null, DateTimeOffset? now = null)
    {
        var full = Path.GetFullPath(path ?? OrchestraDefaults.ClosedIpsPath);
        long moment = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        return ReadRows(full)
            .Where(kv => kv.Value.UntilUnixSeconds > moment)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Value)
            .ToList();
    }

    /// <summary>Добавляет или продлевает закрытый IP (на <paramref name="ttl"/>), удаляя просроченные.</summary>
    public static bool Add(string ip, bool tlsOnly = false, string? path = null, DateTimeOffset? now = null, TimeSpan? ttl = null)
    {
        var clean = CleanIp(ip);
        if (clean is null)
            return false;

        var full = Path.GetFullPath(path ?? OrchestraDefaults.ClosedIpsPath);
        long moment = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        long until = moment + (long)Math.Max(60, (ttl ?? DefaultTtl).TotalSeconds);

        var rows = ReadRows(full)
            .Where(kv => kv.Value.UntilUnixSeconds > moment)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        rows[clean] = new OrchestraClosedIpEntry(clean, until, tlsOnly);
        return WriteRows(full, rows);
    }

    /// <summary>Удаляет указанные IP из <c>closed-ips.txt</c> (они снова отвечают).</summary>
    public static bool Remove(IEnumerable<string> ips, string? path = null, DateTimeOffset? now = null)
    {
        var drop = new HashSet<string>(
            ips.Select(CleanIp).Where(s => s is not null)!,
            StringComparer.Ordinal);
        if (drop.Count == 0)
            return false;

        var full = Path.GetFullPath(path ?? OrchestraDefaults.ClosedIpsPath);
        long moment = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var existing = ReadRows(full);
        var kept = existing
            .Where(kv => kv.Value.UntilUnixSeconds > moment && !drop.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        if (kept.Count == existing.Count)
            return false;

        return WriteRows(full, kept);
    }

    /// <summary>
    /// Перепроверяет активные адреса в <c>closed-ips.txt</c>: для IP-бана — TCP-соединение,
    /// для <c>tls</c>-бана — нейтральное TLS-рукопожатие (<c>example.com</c>).
    /// Возвращает адреса, которые снова отвечают.
    /// </summary>
    public static async Task<IReadOnlyList<string>> FindReopenedAsync(
        string? path = null,
        int port = 443,
        TimeSpan? timeout = null,
        Func<string, int, CancellationToken, Task<bool>>? tcpProbe = null,
        Func<string, int, CancellationToken, Task<bool>>? tlsProbe = null,
        DateTimeOffset? now = null,
        CancellationToken ct = default)
    {
        var active = ReadActive(path, now);
        if (active.Count == 0)
            return [];

        var wait = timeout ?? TimeSpan.FromSeconds(3);
        var reopened = new List<string>();

        foreach (var entry in active)
        {
            ct.ThrowIfCancellationRequested();

            bool alive = entry.IsTlsOnly
                ? (tlsProbe is not null
                    ? await tlsProbe(entry.Ip, port, ct).ConfigureAwait(false)
                    : await NeutralTlsRespondsAsync(entry.Ip, port, wait + TimeSpan.FromSeconds(1), ct).ConfigureAwait(false))
                : (tcpProbe is not null
                    ? await tcpProbe(entry.Ip, port, ct).ConfigureAwait(false)
                    : await TcpConnectsAsync(entry.Ip, port, wait, ct).ConfigureAwait(false));

            if (alive)
                reopened.Add(entry.Ip);
        }

        return reopened;
    }

    /// <summary>Проверяет, отвечает ли сервер на нейтральное TLS-приветствие (даже отказом/alert — значит, TLS не режут целиком).</summary>
    public static async Task<bool> NeutralTlsRespondsAsync(string ip, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(ip, port, linked.Token).ConfigureAwait(false);
            using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, static (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = NeutralTlsSni,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            }, linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false; // тишина на TLS
        }
        catch (System.Security.Authentication.AuthenticationException)
        {
            // Сервер прислал TLS alert (unrecognized_name / handshake_failure) — это живой ответ!
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
        {
            // Сброс посреди приветствия (так отвечает Facebook на чужой SNI — см. address_fallback.py).
            return true;
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task<bool> TcpConnectsAsync(string ip, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(ip, port, linked.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static Dictionary<string, OrchestraClosedIpEntry> ReadRows(string fullPath)
    {
        var result = new Dictionary<string, OrchestraClosedIpEntry>(StringComparer.Ordinal);
        if (!File.Exists(fullPath))
            return result;

        try
        {
            foreach (var raw in File.ReadLines(fullPath, Encoding.ASCII))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length is not (2 or 3))
                    continue;

                var ip = CleanIp(parts[0]);
                if (ip is null)
                    continue;

                if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var untilFloat)
                    || !double.IsFinite(untilFloat))
                {
                    continue;
                }

                bool tlsOnly = parts.Length == 3 && string.Equals(parts[2], TlsMarker, StringComparison.OrdinalIgnoreCase);
                result[ip] = new OrchestraClosedIpEntry(ip, (long)untilFloat, tlsOnly);
            }
        }
        catch (IOException)
        {
        }

        return result;
    }

    private static bool WriteRows(string fullPath, Dictionary<string, OrchestraClosedIpEntry> rows)
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var entry in rows.Values.OrderBy(e => e.Ip, StringComparer.Ordinal))
            {
                sb.Append(entry.Ip)
                    .Append(' ')
                    .Append(entry.UntilUnixSeconds.ToString(CultureInfo.InvariantCulture));
                if (entry.IsTlsOnly)
                    sb.Append(' ').Append(TlsMarker);
                sb.Append('\n');
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            AtomicFile.WriteAllText(fullPath, sb.ToString());
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? CleanIp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim().Trim('[', ']');
        if (!IPAddress.TryParse(trimmed, out var parsed))
            return null;

        if (parsed.IsIPv4MappedToIPv6)
            parsed = parsed.MapToIPv4();

        return parsed.ToString();
    }
}

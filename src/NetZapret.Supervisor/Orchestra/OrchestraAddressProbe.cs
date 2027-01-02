using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using NetZapret.Zapret.Orchestra;

namespace NetZapret.Supervisor.Orchestra;

/// <summary>Вердикт поуровневой пробы адреса (аналог <c>AddressProbe</c> в <c>address_fallback.py</c> Zapret GUI).</summary>
public enum AddressProbeVerdict
{
    /// <summary>Адрес пропущен (локальный, Tailscale, FakeIP или российская сеть).</summary>
    Skipped,

    /// <summary>TCP молчит (повторно и после паузы), а контрольные адреса отвечают — блокировка по IP.</summary>
    IpBanned,

    /// <summary>Молчат и контрольные адреса — проблема сети, адрес ни при чём.</summary>
    NetDown,

    /// <summary>TCP принят, но на нейтральный TLS (<c>example.com</c>) тишина — TLS к адресу режут целиком.</summary>
    TlsSilent,

    /// <summary>TCP и нейтральный TLS отвечают — режут имя сайта (SNI), адрес живой, нужна стратегия.</summary>
    SniBlock,
}

/// <summary>Результат поуровневой пробы IP-адреса.</summary>
public sealed record AddressProbeResult(
    AddressProbeVerdict Verdict,
    int TcpMs,
    bool? NeutralTlsResponded)
{
    public string VerdictCode => Verdict switch
    {
        AddressProbeVerdict.IpBanned => "ip_banned",
        AddressProbeVerdict.NetDown => "net_down",
        AddressProbeVerdict.TlsSilent => "tls_silent",
        AddressProbeVerdict.SniBlock => "sni_block",
        _ => "skipped",
    };
}

/// <summary>
/// Поуровневая диагностика молчащих адресов и поиск рабочего соседа IPv4 для <c>WN_REDIRECT</c>
/// (аналог <c>address_fallback.py</c> в Zapret GUI, но строго без правки системного файла <c>hosts</c>!).
/// </summary>
public static class OrchestraAddressProbe
{
    /// <summary>Контрольные адреса, открытые в РФ всегда: если молчат и они — лежит сеть, а не сайт.</summary>
    public static readonly string[] ControlAddresses = ["77.88.55.242", "87.240.132.78", "1.1.1.1"];

    /// <summary>Пауза перепроверки, чтобы кратковременный сбой маршрута не пометил адрес закрытым.</summary>
    public static readonly TimeSpan DefaultRecheckDelay = TimeSpan.FromSeconds(15);

    /// <summary>Диапазон соседних адресов в той же /24 подсети (<c>±1..±8</c>).</summary>
    public const int SameSubnetSpan = 8;

    private static readonly string[] SpareServerDomains = ["googlevideo.com", "c.youtube.com"];

    /// <summary>
    /// Сайты, где у каждого имени свой сервер видео, а клиент сам переключается на запасной:
    /// подмена на соседа там ломает видео (HTTP 400/421), поэтому пишем только <c>closed-ips.txt</c>.
    /// </summary>
    public static bool HasSpareServers(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var clean = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (clean.EndsWith("#6", StringComparison.Ordinal))
            clean = clean[..^2];

        foreach (var domain in SpareServerDomains)
        {
            if (clean == domain || clean.EndsWith("." + domain, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>Возвращает <c>true</c>, только если адрес публичный глобальный (не LAN, не CGNAT/Tailscale, не FakeIP).</summary>
    public static bool IsProbeableGlobalIp(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return false;

        if (!IPAddress.TryParse(address.Trim().Trim('[', ']'), out var ip))
            return false;

        return IsProbeableGlobalIp(ip);
    }

    /// <summary>Проверяет, что IP-адрес публичный и не относится к частным/служебным подсетям.</summary>
    public static bool IsProbeableGlobalIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip))
            return false;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            ip.TryWriteBytes(b, out _);

            if (b[0] is 0 or 10 or 127) return false;
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return false;       // Tailscale / CGNAT 100.64.0.0/10
            if (b[0] == 169 && b[1] == 254) return false;                    // Link-local
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return false;        // RFC1918 + sing-box TUN 172.19.x
            if (b[0] == 192 && b[1] == 168) return false;                    // RFC1918
            if (b[0] == 198 && b[1] is 18 or 19) return false;               // FakeIP 198.18.0.0/15
            if (b[0] >= 224) return false;                                   // Multicast / reserved
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.Equals(IPAddress.IPv6Any))
                return false;

            Span<byte> b = stackalloc byte[16];
            ip.TryWriteBytes(b, out _);
            if ((b[0] & 0xFE) == 0xFC) return false; // fc00::/7 ULA (в т. ч. Tailscale fd7a::)
            return true;
        }

        return false;
    }

    /// <summary>Возвращает ближайших соседей IPv4 в той же /24 подсети (<c>±1..±span</c>).</summary>
    public static IReadOnlyList<string> SameSubnetNeighbours(string? ipv4, int span = SameSubnetSpan)
    {
        if (string.IsNullOrWhiteSpace(ipv4)
            || !IPAddress.TryParse(ipv4.Trim(), out var ip)
            || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return [];
        }

        Span<byte> b = stackalloc byte[4];
        ip.TryWriteBytes(b, out _);
        int last = b[3];

        var list = new List<string>(span * 2);
        for (int step = 1; step <= span; step++)
        {
            foreach (int candidate in new[] { last - step, last + step })
            {
                if (candidate is >= 1 and <= 254)
                    list.Add($"{b[0]}.{b[1]}.{b[2]}.{candidate}");
            }
        }
        return list;
    }

    /// <summary>
    /// Поуровневая проба адреса: TCP ×2 (+ повтор через <paramref name="recheckDelay"/>) →
    /// контрольные адреса (<c>77.88.55.242</c>, <c>87.240.132.78</c>, <c>1.1.1.1</c>) →
    /// нейтральный TLS (<c>example.com</c>).
    /// </summary>
    public static async Task<AddressProbeResult> ProbeAddressAsync(
        string ip,
        int port = 443,
        TimeSpan? timeout = null,
        TimeSpan? recheckDelay = null,
        Func<string, int, TimeSpan, CancellationToken, Task<int>>? tcpConnectMs = null,
        Func<string, int, TimeSpan, CancellationToken, Task<bool>>? neutralTls = null,
        IReadOnlyList<string>? controlAddresses = null,
        CancellationToken ct = default)
    {
        var clean = ip.Trim().Trim('[', ']');
        if (!IsProbeableGlobalIp(clean))
            return new AddressProbeResult(AddressProbeVerdict.Skipped, -1, null);

        var wait = timeout ?? TimeSpan.FromSeconds(3);
        var delay = recheckDelay ?? DefaultRecheckDelay;
        var tcp = tcpConnectMs ?? DefaultTcpConnectMsAsync;
        var tls = neutralTls ?? OrchestraClosedAddresses.NeutralTlsRespondsAsync;
        var controls = controlAddresses ?? ControlAddresses;

        int ms = await tcp(clean, port, wait, ct).ConfigureAwait(false);
        if (ms < 0)
            ms = await tcp(clean, port, wait, ct).ConfigureAwait(false);

        if (ms < 0 && delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            ms = await tcp(clean, port, wait, ct).ConfigureAwait(false);
        }

        if (ms < 0)
        {
            bool netAlive = false;
            foreach (var ctrl in controls)
            {
                if (string.Equals(ctrl, clean, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (await tcp(ctrl, 443, wait, ct).ConfigureAwait(false) >= 0)
                {
                    netAlive = true;
                    break;
                }
            }

            return new AddressProbeResult(
                netAlive ? AddressProbeVerdict.IpBanned : AddressProbeVerdict.NetDown,
                -1,
                null);
        }

        bool tlsOk = await tls(clean, port, wait + TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        return new AddressProbeResult(
            tlsOk ? AddressProbeVerdict.SniBlock : AddressProbeVerdict.TlsSilent,
            ms,
            tlsOk);
    }

    /// <summary>
    /// Ищет рабочий IPv4 для <paramref name="host"/> взамен закрытого <paramref name="badIp"/>
    /// среди ответов DNS и соседей в той же /24 подсети. Проверяет реальное TLS-рукопожатие с именем сайта.
    /// </summary>
    public static async Task<string?> FindAlternativeIpv4Async(
        string host,
        string badIp,
        TimeSpan? timeout = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null,
        Func<string, int, TimeSpan, CancellationToken, Task<int>>? tcpConnectMs = null,
        Func<string, string, TimeSpan, CancellationToken, Task<bool>>? tlsHostVerify = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host) || HasSpareServers(host))
            return null;

        if (!IPAddress.TryParse(badIp.Trim(), out var parsedBad) || parsedBad.AddressFamily != AddressFamily.InterNetwork)
            return null;

        var bad = parsedBad.ToString();
        var wait = timeout ?? TimeSpan.FromSeconds(2.5);
        var tcp = tcpConnectMs ?? DefaultTcpConnectMsAsync;
        var verify = tlsHostVerify ?? DefaultVerifyHostTlsAsync;

        var dnsCandidates = new List<string>();
        try
        {
            var resolved = resolver is not null
                ? await resolver(host, ct).ConfigureAwait(false)
                : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

            foreach (var ip in resolved)
            {
                var v4 = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
                if (v4.AddressFamily == AddressFamily.InterNetwork && IsProbeableGlobalIp(v4))
                {
                    var text = v4.ToString();
                    if (text != bad && !dnsCandidates.Contains(text, StringComparer.Ordinal))
                        dnsCandidates.Add(text);
                }
            }
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
        }

        var neighbours = SameSubnetNeighbours(bad)
            .Where(ip => ip != bad && !dnsCandidates.Contains(ip, StringComparer.Ordinal))
            .ToList();

        var allCandidates = dnsCandidates.Concat(neighbours).Take(20).ToList();
        if (allCandidates.Count == 0)
            return null;

        // Параллельный быстрый TCP-отсев с ограничением одновременных сокетов.
        using var gate = new SemaphoreSlim(6);
        var tasks = allCandidates.Select(async candidate =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                int ms = await tcp(candidate, 443, wait, ct).ConfigureAwait(false);
                return (Ip: candidate, Ms: ms, IsDns: dnsCandidates.Contains(candidate, StringComparer.Ordinal));
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var ordered = results
            .Where(r => r.Ms >= 0)
            .OrderByDescending(r => r.IsDns)
            .ThenBy(r => r.Ms)
            .Take(6)
            .ToList();

        foreach (var cand in ordered)
        {
            ct.ThrowIfCancellationRequested();
            if (await verify(cand.Ip, host, wait + TimeSpan.FromSeconds(1), ct).ConfigureAwait(false))
                return cand.Ip;
        }

        return null;
    }

    private static async Task<int> DefaultTcpConnectMsAsync(string ip, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(ip, port, linked.Token).ConfigureAwait(false);
            return (int)sw.ElapsedMilliseconds;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static async Task<bool> DefaultVerifyHostTlsAsync(string ip, string host, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(ip, 443, linked.Token).ConfigureAwait(false);
            using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            }, linked.Token).ConfigureAwait(false);
            return ssl.IsAuthenticated;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

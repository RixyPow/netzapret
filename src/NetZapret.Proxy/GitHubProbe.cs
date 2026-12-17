using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using NetZapret.Core.Updates;

namespace NetZapret.Proxy;

/// <summary>Цель живой пробы узла GitHub (или резервного CDN).</summary>
public sealed record GitHubProbeTarget(
    string Host,
    string Role,
    string? HttpMethod,
    string? HttpPath,
    bool IsMirror = false);

/// <summary>Результат пробы одного узла GitHub / резервного CDN по текущему маршруту машины.</summary>
public sealed record GitHubHostProbe(
    string Host,
    string Role,
    string? ResolvedIp,
    bool ViaTunnel,
    bool IsSinkhole,
    bool TcpOk,
    bool TlsOk,
    string? TlsProtocol,
    int? HttpStatus,
    string? RateLimitRemaining,
    int ElapsedMs,
    string Detail,
    bool IsMirror = false)
{
    /// <summary>Считается ли узел рабочим с точки зрения прохождения сетевой блокировки.</summary>
    public bool Reachable =>
        !IsSinkhole
        && TcpOk
        && TlsOk
        && (HttpStatus is null || (HttpStatus is >= 200 and < 500 && HttpStatus != 451));
}

/// <summary>Результат контрольной пробы <c>api.github.com</c> через работающий туннель <c>health-in</c>.</summary>
public sealed record GitHubTunnelProbe(
    bool Ok,
    int? HttpStatus,
    string? RateLimitRemaining,
    int ElapsedMs,
    string Detail);

/// <summary>Итог живой пробы GitHub для <c>github.txt</c> в отчёте поддержки.</summary>
public sealed record GitHubProbeResult(
    IReadOnlyList<GitHubHostProbe> Hosts,
    GitHubTunnelProbe? Tunnel,
    string Verdict)
{
    public string Format(string? routeSummary = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Живая проба GitHub и резервного CDN (по текущему маршруту)");

        if (!string.IsNullOrWhiteSpace(routeSummary))
        {
            sb.AppendLine();
            sb.AppendLine(routeSummary.TrimEnd());
        }

        sb.AppendLine();
        sb.AppendLine("Узлы по текущему маршруту");

        foreach (var h in Hosts)
        {
            var addr = h.ResolvedIp is null
                ? "DNS не ответил"
                : h.IsSinkhole
                    ? $"{h.ResolvedIp} (заглушка DNS)"
                    : h.ViaTunnel
                        ? $"{h.ResolvedIp} (подменный, через VPN)"
                        : $"{h.ResolvedIp} (настоящий, мимо VPN)";

            sb.AppendLine($"  {h.Host} [{h.Role}] → {addr}");
            sb.AppendLine($"    {h.Detail}");
        }

        sb.AppendLine();
        sb.AppendLine("Контрольная проба через туннель (health-in)");
        if (Tunnel is null)
            sb.AppendLine("  не проводилась (туннель не запущен или не настроен)");
        else
            sb.AppendLine($"  api.github.com через health-in: {Tunnel.Detail}");

        sb.AppendLine();
        sb.AppendLine($"Итог пробы: {Verdict}");
        return sb.ToString();
    }
}

/// <summary>
/// Живая диагностическая проба узлов GitHub для отчёта поддержки (<c>github.txt</c>):
/// проверяет DNS, TCP:443, TLS (с проверкой сертификата) и лёгкий HTTP-ответ по текущему
/// маршруту на узлах сайта, REST API, raw/каталога модов, загрузки релизов, вики и
/// резервного <c>cdn.jsdelivr.net</c>, а также контрольно через туннель <c>health-in</c>.
/// </summary>
public static class GitHubProbe
{
    public static IReadOnlyList<GitHubProbeTarget> Targets { get; } =
    [
        new("github.com", "сайт и 302-резерв", "HEAD", $"/{UpdateCheck.Repository}/releases/latest"),
        new("api.github.com", "REST API обновлений", "GET", $"/repos/{UpdateCheck.Repository}/releases/latest"),
        new("raw.githubusercontent.com", "каталог модов и raw", "HEAD", $"/{UpdateCheck.Repository}/master/mods/catalog.json"),
        new("release-assets.githubusercontent.com", "скачивание архивов", null, null),
        new("objects.githubusercontent.com", "вложения и загрузки", null, null),
        new("rixypow.github.io", "вики (GitHub Pages)", "HEAD", "/netzapret-wiki/"),
        new("cdn.jsdelivr.net", "резервный CDN (моды и списки)", "HEAD", $"/gh/{UpdateCheck.Repository}@master/mods/catalog.json", IsMirror: true),
        new(UpdateCheck.MirrorHost, "зеркало Codeberg (релизы и моды)", "HEAD", $"/{UpdateCheck.MirrorRepository}/releases/latest", IsMirror: true),
    ];

    private static readonly TimeSpan StepTimeout = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan TunnelTimeout = TimeSpan.FromMilliseconds(4000);
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(8);
    private const int MaxHeaderBytes = 8192;

    /// <summary>Выполняет живую пробу всех узлов GitHub параллельно в пределах 8 секунд.</summary>
    public static async Task<GitHubProbeResult> RunAsync(
        IWebProxy? tunnelProxy = null,
        CancellationToken cancellationToken = default)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TotalBudget);
        var token = budget.Token;

        var hostTasks = Targets
            .Select(t => ProbeHostAsync(t, token, cancellationToken))
            .ToArray();

        Task<GitHubTunnelProbe>? tunnelTask = tunnelProxy is not null
            ? ProbeTunnelAsync(tunnelProxy, token, cancellationToken)
            : null;

        var hosts = await Task.WhenAll(hostTasks).ConfigureAwait(false);
        var tunnel = tunnelTask is not null ? await tunnelTask.ConfigureAwait(false) : null;

        return new GitHubProbeResult(hosts, tunnel, Diagnose(hosts, tunnel));
    }

    private static async Task<GitHubHostProbe> ProbeHostAsync(
        GitHubProbeTarget target,
        CancellationToken budgetToken,
        CancellationToken outerToken)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(budgetToken);
        step.CancelAfter(StepTimeout);
        var token = step.Token;

        var sw = Stopwatch.StartNew();

        IPAddress? ip;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(target.Host, token).ConfigureAwait(false);
            ip = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault();
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
        {
            return new GitHubHostProbe(target.Host, target.Role, null, false, false, false, false, null, null, null,
                (int)sw.ElapsedMilliseconds, "DNS таймаут", target.IsMirror);
        }
        catch (Exception ex) when (!outerToken.IsCancellationRequested)
        {
            return new GitHubHostProbe(target.Host, target.Role, null, false, false, false, false, null, null, null,
                (int)sw.ElapsedMilliseconds, "DNS ошибка (" + Short(ex) + ")", target.IsMirror);
        }

        if (ip is null)
        {
            return new GitHubHostProbe(target.Host, target.Role, null, false, false, false, false, null, null, null,
                (int)sw.ElapsedMilliseconds, "DNS не вернул адресов", target.IsMirror);
        }

        bool viaTunnel = TunnelHealth.IsFakeIp(ip);
        bool sinkhole = DnsSpoof.IsSinkhole(ip);
        if (sinkhole)
        {
            return new GitHubHostProbe(target.Host, target.Role, ip.ToString(), viaTunnel, IsSinkhole: true, false, false, null, null, null,
                (int)sw.ElapsedMilliseconds, $"DNS вернул заглушку {ip}", target.IsMirror);
        }

        bool tcpOk = false;
        bool tlsOk = false;
        int tcpMs = 0;
        string? proto = null;
        SslPolicyErrors certErrors = SslPolicyErrors.None;

        try
        {
            using var client = new TcpClient(ip.AddressFamily);
            await client.ConnectAsync(ip, 443, token).ConfigureAwait(false);
            tcpOk = true;
            tcpMs = (int)sw.ElapsedMilliseconds;

            using var ssl = new SslStream(
                client.GetStream(),
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: (_, _, _, errors) =>
                {
                    certErrors = errors;
                    return true;
                });

            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = target.Host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, token).ConfigureAwait(false);

            proto = ssl.SslProtocol switch
            {
                SslProtocols.Tls13 => "TLS 1.3",
                SslProtocols.Tls12 => "TLS 1.2",
                _ => ssl.SslProtocol.ToString(),
            };

            if (certErrors != SslPolicyErrors.None)
            {
                sw.Stop();
                return new GitHubHostProbe(target.Host, target.Role, ip.ToString(), viaTunnel, false,
                    TcpOk: true, TlsOk: false, proto, null, null, (int)sw.ElapsedMilliseconds,
                    $"TCP ок ({tcpMs} мс), подмена/ошибка сертификата ({certErrors})", target.IsMirror);
            }

            tlsOk = true;
            int tlsMs = (int)sw.ElapsedMilliseconds;

            if (target.HttpMethod is null || target.HttpPath is null)
            {
                sw.Stop();
                return new GitHubHostProbe(target.Host, target.Role, ip.ToString(), viaTunnel, false,
                    TcpOk: true, TlsOk: true, proto, null, null, tlsMs,
                    $"TCP ок ({tcpMs} мс), {proto} ок ({tlsMs} мс)", target.IsMirror);
            }

            var accept = string.Equals(target.Host, "api.github.com", StringComparison.OrdinalIgnoreCase)
                ? "application/vnd.github+json"
                : "*/*";
            var reqBytes = Encoding.ASCII.GetBytes(
                $"{target.HttpMethod} {target.HttpPath} HTTP/1.1\r\n"
                + $"Host: {target.Host}\r\n"
                + "User-Agent: NetZapret\r\n"
                + $"Accept: {accept}\r\n"
                + "Connection: close\r\n\r\n");

            await ssl.WriteAsync(reqBytes, token).ConfigureAwait(false);
            await ssl.FlushAsync(token).ConfigureAwait(false);

            var headerText = await ReadHeadersAsync(ssl, token).ConfigureAwait(false);
            sw.Stop();
            int totalMs = (int)sw.ElapsedMilliseconds;

            var (status, rateRemaining) = ParseHttpHeaders(headerText);
            if (status is null)
            {
                return new GitHubHostProbe(target.Host, target.Role, ip.ToString(), viaTunnel, false,
                    TcpOk: true, TlsOk: true, proto, null, null, totalMs,
                    $"TCP/TLS ок ({tlsMs} мс), пустой или нечитаемый ответ HTTP", target.IsMirror);
            }

            var rateNote = rateRemaining is not null ? $", лимит API осталось {rateRemaining}" : string.Empty;
            var statusNote = status == 403 && rateRemaining == "0"
                ? "HTTP 403 (исчерпан лимит API на этом IP)"
                : status == 451
                    ? "HTTP 451 (отказ по региону/закону)"
                    : $"HTTP {status}{rateNote}";

            return new GitHubHostProbe(target.Host, target.Role, ip.ToString(), viaTunnel, false,
                TcpOk: true, TlsOk: true, proto, status, rateRemaining, totalMs,
                $"TCP ок ({tcpMs} мс), {proto} ок, {statusNote} ({totalMs} мс)", target.IsMirror);
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
        {
            sw.Stop();
            var detail = tlsOk
                ? $"TCP/TLS ок, HTTP таймаут ({(int)sw.ElapsedMilliseconds} мс — поток замер после рукопожатия)"
                : tcpOk
                    ? $"TCP ок ({tcpMs} мс), TLS таймаут (режут рукопожатие по имени или нет ответа)"
                    : "TCP таймаут (адрес или порт 443 закрыт)";
            return new GitHubHostProbe(target.Host, target.Role, ip.ToString(), viaTunnel, false,
                tcpOk, tlsOk, proto, null, null, (int)sw.ElapsedMilliseconds, detail, target.IsMirror);
        }
        catch (Exception ex) when (!outerToken.IsCancellationRequested)
        {
            sw.Stop();
            var detail = tlsOk
                ? $"TCP/TLS ок, HTTP обрыв ({Short(ex)})"
                : tcpOk
                    ? $"TCP ок ({tcpMs} мс), TLS отказ ({Short(ex)})"
                    : $"TCP отказ ({Short(ex)})";
            return new GitHubHostProbe(target.Host, target.Role, ip.ToString(), viaTunnel, false,
                tcpOk, tlsOk, proto, null, null, (int)sw.ElapsedMilliseconds, detail, target.IsMirror);
        }
    }

    private static async Task<GitHubTunnelProbe> ProbeTunnelAsync(
        IWebProxy tunnelProxy,
        CancellationToken budgetToken,
        CancellationToken outerToken)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(budgetToken);
        step.CancelAfter(TunnelTimeout);

        var sw = Stopwatch.StartNew();
        try
        {
            using var handler = new SocketsHttpHandler
            {
                Proxy = tunnelProxy,
                UseProxy = true,
            };
            using var http = new HttpClient(handler)
            {
                Timeout = TunnelTimeout,
            };
            http.DefaultRequestHeaders.Add("User-Agent", "NetZapret");
            http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");

            using var resp = await http.GetAsync(
                $"https://api.github.com/repos/{UpdateCheck.Repository}/releases/latest",
                HttpCompletionOption.ResponseHeadersRead,
                step.Token).ConfigureAwait(false);

            sw.Stop();
            int ms = (int)sw.ElapsedMilliseconds;
            int code = (int)resp.StatusCode;
            string? remaining = resp.Headers.TryGetValues("X-RateLimit-Remaining", out var vals)
                ? vals.FirstOrDefault()?.Trim()
                : null;

            bool ok = code is >= 200 and < 500 && code != 451;
            var rateNote = remaining is not null ? $", лимит API осталось {remaining}" : string.Empty;
            var detail = code == 403 && remaining == "0"
                ? $"HTTP 403 (исчерпан лимит API на выходе туннеля) за {ms} мс"
                : $"HTTP {code}{rateNote} за {ms} мс";

            return new GitHubTunnelProbe(ok, code, remaining, ms, detail);
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
        {
            sw.Stop();
            return new GitHubTunnelProbe(false, null, null, (int)sw.ElapsedMilliseconds, "таймаут (туннель не ответил за 4 с)");
        }
        catch (Exception ex) when (!outerToken.IsCancellationRequested)
        {
            sw.Stop();
            return new GitHubTunnelProbe(false, null, null, (int)sw.ElapsedMilliseconds, "ошибка (" + Short(ex) + ")");
        }
    }

    private static async Task<string> ReadHeadersAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[1024];
        var ms = new MemoryStream(1024);

        while (ms.Length < MaxHeaderBytes)
        {
            int read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0)
                break;

            int toWrite = Math.Min(read, MaxHeaderBytes - (int)ms.Length);
            ms.Write(buffer, 0, toWrite);

            if (ContainsHeaderEnd(ms.GetBuffer().AsSpan(0, (int)ms.Length)))
                break;
        }

        return Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static bool ContainsHeaderEnd(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return true;
        }

        return false;
    }

    internal static (int? Status, string? RateLimitRemaining) ParseHttpHeaders(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null);

        var lines = raw.Split('\n');
        var first = lines[0].Trim();
        int? status = null;

        // HTTP/1.1 200 OK
        var parts = first.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2
            && parts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedCode))
        {
            status = parsedCode;
        }

        string? remaining = null;
        for (int i = 1; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
                break;

            if (line.StartsWith("X-RateLimit-Remaining:", StringComparison.OrdinalIgnoreCase))
                remaining = line["X-RateLimit-Remaining:".Length..].Trim();
        }

        return (status, remaining);
    }

    internal static string Diagnose(IReadOnlyList<GitHubHostProbe> hosts, GitHubTunnelProbe? tunnel)
    {
        var githubHosts = hosts.Where(h => !h.IsMirror).ToList();
        var mirrors = hosts.Where(h => h.IsMirror).ToList();
        var failed = githubHosts.Where(h => !h.Reachable).ToList();

        if (failed.Count == 0)
        {
            var failedMirrors = mirrors.Where(m => !m.Reachable).Select(m => m.Host).ToList();
            var mirrorNote = failedMirrors.Count switch
            {
                0 => string.Empty,
                1 => $"; резервный {failedMirrors[0]} не отвечает",
                _ => $"; резервные {string.Join(", ", failedMirrors)} не отвечают",
            };
            var rateNote = githubHosts.Any(h => h.HttpStatus == 403 && h.RateLimitRemaining == "0")
                ? " (на api.github.com исчерпан лимит запросов, сработает 302-резерв)"
                : string.Empty;
            return $"все узлы GitHub ({githubHosts.Count} из {githubHosts.Count}) отвечают по текущему маршруту{rateNote}{mirrorNote}";
        }

        var failedNames = string.Join(", ", failed.Select(h => h.Host));
        var tunnelNote = tunnel switch
        {
            { Ok: true } => $"; контрольно через туннель health-in отвечает (HTTP {tunnel.HttpStatus})",
            { Ok: false } => "; контрольно через туннель health-in тоже не ответил",
            null => "; туннель не запущен",
        };
        var okMirrors = mirrors.Where(m => m.Reachable).Select(m => m.Host).ToList();
        var badMirrors = mirrors.Where(m => !m.Reachable).Select(m => m.Host).ToList();
        var cdnNote = mirrors.Count switch
        {
            0 => string.Empty,
            1 when okMirrors.Count == 1 => $"; резервный {okMirrors[0]} доступен",
            1 => $"; резервный {badMirrors[0]} тоже недоступен",
            _ when okMirrors.Count == mirrors.Count => $"; резервные {string.Join(" и ", okMirrors)} доступны",
            _ when okMirrors.Count == 0 => $"; резервные {string.Join(" и ", badMirrors)} тоже недоступны",
            _ => $"; резервный {string.Join(", ", okMirrors)} доступен, {string.Join(", ", badMirrors)} недоступен",
        };

        if (failed.Count == githubHosts.Count)
            return $"ни один узел GitHub не ответил по текущему маршруту ({failedNames}){tunnelNote}{cdnNote}";

        return $"часть узлов GitHub не отвечает ({failedNames}){tunnelNote}{cdnNote}";
    }

    private static string Short(Exception ex)
    {
        var msg = ex.GetBaseException().Message.Trim();
        return msg.Length > 100 ? msg[..100] + "…" : msg;
    }
}

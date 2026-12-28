using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>Результат проверки на страницу входа / оплаты (captive portal).</summary>
public sealed record CaptivePortalCheck(
    bool Detected,
    string? RedirectHost,
    string? Detail);

/// <summary>Результат контрольной пробы одного российского «белого» свидетеля сети.</summary>
public sealed record WitnessProbe(
    string Host,
    bool Ok,
    TimeSpan Elapsed,
    string? Detail);

/// <summary>
/// Состояние физического канала провайдера мимо десинка и туннеля:
/// проверяет страницу оплаты/входа (captive portal) и доступность базовых российских сайтов,
/// чтобы при массовом отказе отличать поломку интернета от сбоя обхода.
/// </summary>
public sealed record NetworkWitnessReport(
    CaptivePortalCheck CaptivePortal,
    IReadOnlyList<WitnessProbe> RussianWitnesses)
{
    public bool AllRussianFailed => RussianWitnesses.Count > 0 && RussianWitnesses.All(w => !w.Ok);

    public bool AnyRussianAlive => RussianWitnesses.Any(w => w.Ok);

    public int RussianAliveCount => RussianWitnesses.Count(w => w.Ok);

    /// <summary>Страницы входа нет, но все российские свидетели молчат — похоже на обрыв канала у провайдера.</summary>
    public bool LooksLikeProviderOutage => !CaptivePortal.Detected && AllRussianFailed;
}

/// <summary>
/// Проверяет физический канал интернета мимо десинка (порты пробы) и мимо туннеля:
/// перехват на страницу оплаты/авторизации Wi-Fi и доступность 3 российских свидетелей.
/// </summary>
public static class NetworkWitness
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Базовые российские площадки, не попадающие под блокировки ТСПУ.</summary>
    public static IReadOnlyList<string> DefaultRussianWitnesses { get; } =
        ["ya.ru", "vk.com", "dzen.ru"];

    private static readonly (string Host, string Path, string[] AllowedRedirectDomains, string? ExpectedBodyToken)[] CaptiveEndpoints =
    [
        ("www.msftconnecttest.com", "/connecttest.txt", ["msftconnecttest.com", "microsoft.com", "msn.com"], "Microsoft Connect Test"),
        ("connectivitycheck.gstatic.com", "/generate_204", ["gstatic.com", "google.com"], null),
    ];

    /// <summary>
    /// Запускает обе проверки (captive portal и 3 российских свидетеля) параллельно мимо десинка и туннеля.
    /// </summary>
    public static async Task<NetworkWitnessReport> CheckAsync(CancellationToken cancellationToken)
    {
        var captiveTask = CheckCaptivePortalAsync(cancellationToken);
        var russianTask = CheckRussianWitnessesAsync(cancellationToken);

        await Task.WhenAll(captiveTask, russianTask).ConfigureAwait(false);
        return new NetworkWitnessReport(captiveTask.Result, russianTask.Result);
    }

    /// <summary>Точка расширения для модульных тестов без реальной сети.</summary>
    internal static async Task<NetworkWitnessReport> CheckWithAsync(
        Func<CancellationToken, Task<CaptivePortalCheck>> captiveProbe,
        Func<string, CancellationToken, Task<WitnessProbe>> witnessProbe,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? witnesses = null)
    {
        var list = witnesses ?? DefaultRussianWitnesses;
        var captiveTask = captiveProbe(cancellationToken);
        var witnessTasks = list.Select(h => witnessProbe(h, cancellationToken)).ToArray();

        await Task.WhenAll(witnessTasks).ConfigureAwait(false);
        var captive = await captiveTask.ConfigureAwait(false);
        return new NetworkWitnessReport(captive, witnessTasks.Select(t => t.Result).ToList());
    }

    /// <summary>
    /// Проверяет, не перехватывает ли оператор/Wi-Fi обычный HTTP на страницу оплаты или входа.
    /// </summary>
    public static async Task<CaptivePortalCheck> CheckCaptivePortalAsync(CancellationToken cancellationToken)
    {
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());
        using var ports = ProbePorts.Use();

        foreach (var (host, path, allowedDomains, expectedToken) in CaptiveEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var (status, location, bodyPrefix) = await SendPlainHttpAsync(host, path, cancellationToken)
                    .ConfigureAwait(false);

                if (status is null)
                    continue;

                var verdict = EvaluateCaptiveResponse(host, status, location, bodyPrefix, allowedDomains, expectedToken);
                if (verdict.Detected)
                    return verdict;

                // Проверочный адрес ответил штатно — дальше запасной не спрашиваем.
                return verdict;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Пробуем второй проверочный адрес.
            }
        }

        return new CaptivePortalCheck(Detected: false, RedirectHost: null, Detail: null);
    }

    /// <summary>
    /// Чистая оценка ответа проверочного HTTP-узла (Microsoft / Google) на признаки captive portal.
    /// </summary>
    internal static CaptivePortalCheck EvaluateCaptiveResponse(
        string probeHost,
        int? status,
        string? location,
        string? bodyPrefix,
        IReadOnlyList<string>? allowedRedirectDomains = null,
        string? expectedBodyToken = null)
    {
        var allowed = allowedRedirectDomains ?? ["msftconnecttest.com", "microsoft.com", "msn.com", "gstatic.com", "google.com"];

        if (status is 301 or 302 or 303 or 307 or 308 && !string.IsNullOrWhiteSpace(location))
        {
            if (Uri.TryCreate(location.Trim(), UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https"
                && !string.IsNullOrWhiteSpace(uri.Host))
            {
                var target = uri.Host.TrimEnd('.');
                bool sameFamily = allowed.Any(d =>
                    target.Equals(d, StringComparison.OrdinalIgnoreCase)
                    || target.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));

                if (!sameFamily)
                {
                    return new CaptivePortalCheck(
                        Detected: true,
                        RedirectHost: target,
                        Detail: $"переадресация {probeHost} → {target} — похоже на страницу оплаты интернета или входа в Wi-Fi");
                }
            }
        }

        // Часть провайдеров отдаёт HTML-заглушку прямо кодом 200 без 302-редиректа.
        if (status == 200 && !string.IsNullOrWhiteSpace(bodyPrefix))
        {
            bool looksHtml = bodyPrefix.Contains("<html", StringComparison.OrdinalIgnoreCase)
                || bodyPrefix.Contains("<!doctype", StringComparison.OrdinalIgnoreCase);

            if (looksHtml && (expectedBodyToken is null || !bodyPrefix.Contains(expectedBodyToken, StringComparison.OrdinalIgnoreCase)))
            {
                return new CaptivePortalCheck(
                    Detected: true,
                    RedirectHost: null,
                    Detail: $"вместо проверочного ответа {probeHost} пришла HTML-страница — похоже на заглушку оплаты или входа Wi-Fi");
            }
        }

        return new CaptivePortalCheck(Detected: false, RedirectHost: null, Detail: null);
    }

    /// <summary>
    /// Параллельно проверяет 3 российских базовых сайта мимо десинка и туннеля (TCP + TLS на порту 443).
    /// </summary>
    public static async Task<IReadOnlyList<WitnessProbe>> CheckRussianWitnessesAsync(
        CancellationToken cancellationToken,
        IReadOnlyList<string>? hosts = null)
    {
        var list = hosts ?? DefaultRussianWitnesses;
        var tasks = list.Select(h => ProbeWitnessHostAsync(h, cancellationToken)).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return tasks.Select(t => t.Result).ToList();
    }

    private static async Task<(int? Status, string? Location, string? BodyPrefix)> SendPlainHttpAsync(
        string host,
        string path,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(ProbeTimeout);

        var addresses = await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
        var ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !TunnelHealth.IsFakeIp(a));
        if (ipv4 is null)
            return (null, null, null);

        using var client = ProbePorts.Client(AddressFamily.InterNetwork);
        await client.ConnectAsync(ipv4, 80, cts.Token).ConfigureAwait(false);

        var req = Encoding.ASCII.GetBytes(
            $"GET {path} HTTP/1.1\r\nHost: {host}\r\nUser-Agent: Microsoft Connect Test\r\nConnection: close\r\n\r\n");

        var stream = client.GetStream();
        await stream.WriteAsync(req, cts.Token).ConfigureAwait(false);

        var buffer = new byte[2048];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cts.Token).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
            if (BlockCheck.HeaderLength(buffer, total) > 0 && total >= 512)
                break;
        }

        if (total == 0)
            return (null, null, null);

        int? status = BlockCheck.ParseStatus(buffer, total);
        string? location = BlockCheck.HeaderValue(buffer, total, "Location");
        int headerLen = BlockCheck.HeaderLength(buffer, total);
        string? body = headerLen > 0 && total > headerLen
            ? Encoding.UTF8.GetString(buffer, headerLen, total - headerLen)
            : null;

        return (status, location, body);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA5359:Do not disable certificate validation",
        Justification = "Проверяется живой канал провайдера до российского свидетеля, а не доверие.")]
    private static async Task<WitnessProbe> ProbeWitnessHostAsync(string host, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());
        using var ports = ProbePorts.Use();

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(ProbeTimeout);

            var addresses = await Dns.GetHostAddressesAsync(host, cts.Token).ConfigureAwait(false);
            var ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !TunnelHealth.IsFakeIp(a));
            if (ipv4 is null)
                return new WitnessProbe(host, Ok: false, sw.Elapsed, "не разрешился в IPv4");

            using var client = ProbePorts.Client(AddressFamily.InterNetwork);
            await client.ConnectAsync(ipv4, 443, cts.Token).ConfigureAwait(false);

            await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
            }, cts.Token).ConfigureAwait(false);

            return new WitnessProbe(host, Ok: true, sw.Elapsed, $"{ipv4}, {sw.Elapsed.TotalMilliseconds:0} мс");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new WitnessProbe(host, Ok: false, sw.Elapsed, $"нет ответа за {ProbeTimeout.TotalSeconds:0} с");
        }
        catch (Exception ex)
        {
            return new WitnessProbe(host, Ok: false, sw.Elapsed, ex.GetBaseException().Message);
        }
    }
}

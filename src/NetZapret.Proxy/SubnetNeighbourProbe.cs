using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>Найденный рабочий соседний адрес из подсети <c>/24</c> с совпавшим сертификатом.</summary>
public sealed record SubnetNeighbourHit(
    IPAddress Address,
    TargetReport Report,
    TimeSpan TcpElapsed);

/// <summary>Итог поиска рабочего соседа в подсети <c>/24</c>.</summary>
public sealed record SubnetNeighbourOutcome(
    SubnetNeighbourHit? Match,
    int ProbedTcp,
    int TcpAlive,
    int VerifiedCandidates,
    IReadOnlyList<string> Details);

/// <summary>
/// Ищет рабочий соседний адрес того же сервиса в подсети <c>/24</c> (<c>±1..±8</c>),
/// подтверждая принадлежность совпавшим сертификатом TLS и полной проверкой страницы.
/// </summary>
/// <remarks>
/// Расширяет идею запасных адресов Cloudflare (<see cref="CloudflareNet.Spares"/>) на любые
/// многоузловые CDN и хостинги (Fastly, Akamai, Hetzner, Amazon, Google): когда один адрес
/// заблокирован по IP, соседний адрес в той же <c>/24</c> часто обслуживает тот же сайт
/// и не попадает под точечный блок.
/// </remarks>
public static class SubnetNeighbourProbe
{
    private const int DefaultRadius = 8;
    private const int MaxVerifyCandidates = 4;
    private const int TcpConcurrency = 8;
    private static readonly TimeSpan FastTcpTimeout = TimeSpan.FromMilliseconds(600);

    /// <summary>
    /// Генерирует до <c>2 * radius</c> соседних IPv4 в той же <c>/24</c> (<c>+1, -1, +2, -2, …</c>),
    /// строго в пределах октета <c>1..254</c>, пропуская <paramref name="badIp"/>, уже известные мёртвые адреса
    /// и частные/служебные сети.
    /// </summary>
    public static IReadOnlyList<IPAddress> GenerateCandidates(
        IPAddress badIp,
        IReadOnlySet<string>? skipIps = null,
        int radius = DefaultRadius)
    {
        if (badIp.AddressFamily != AddressFamily.InterNetwork
            || radius <= 0
            || DnsSpoof.IsPrivate(badIp)
            || DnsSpoof.IsSinkhole(badIp)
            || TunnelHealth.IsFakeIp(badIp))
        {
            return [];
        }

        var b = badIp.GetAddressBytes();
        int center = b[3];
        var result = new List<IPAddress>(radius * 2);

        for (int delta = 1; delta <= radius; delta++)
        {
            TryAdd(center + delta);
            TryAdd(center - delta);
        }

        return result;

        void TryAdd(int lastOctet)
        {
            if (lastOctet is < 1 or > 254 || lastOctet == center)
                return;

            var candidate = new IPAddress([b[0], b[1], b[2], (byte)lastOctet]);
            if (skipIps is not null && skipIps.Contains(candidate.ToString()))
                return;

            result.Add(candidate);
        }
    }

    /// <summary>
    /// Быстро проверяет TCP:443 по соседям <c>±1..±8</c> в той же <c>/24</c>, затем проверяет до 4 самых быстрых
    /// полной пробой <see cref="BlockCheck.CheckAtAsync"/> (сверка сертификата SAN + данные + отсутствие геоотказа).
    /// </summary>
    public static Task<SubnetNeighbourOutcome> ProbeAsync(
        string host,
        IPAddress badIp,
        IReadOnlySet<string>? skipIps,
        CancellationToken cancellationToken,
        int radius = DefaultRadius) =>
        ProbeWithAsync(
            host,
            badIp,
            skipIps,
            FastTcpConnectAsync,
            (h, ip, ct) => BlockCheck.CheckAtAsync(h, ip, ct),
            cancellationToken,
            radius);

    /// <summary>Точка расширения для модульных тестов без реальной сети.</summary>
    internal static async Task<SubnetNeighbourOutcome> ProbeWithAsync(
        string host,
        IPAddress badIp,
        IReadOnlySet<string>? skipIps,
        Func<IPAddress, CancellationToken, Task<(bool Ok, TimeSpan Elapsed)>> tcpConnectAsync,
        Func<string, IPAddress, CancellationToken, Task<TargetReport>> verifyHostAsync,
        CancellationToken cancellationToken,
        int radius = DefaultRadius)
    {
        var candidates = GenerateCandidates(badIp, skipIps, radius);
        var details = new List<string>();

        if (candidates.Count == 0)
            return new SubnetNeighbourOutcome(null, 0, 0, 0, details);

        // Фаза 1: быстрый параллельный TCP:443 опрос соседей, чтобы не тратить 4-секундные
        // таймауты на мёртвые адреса.
        using var slots = new SemaphoreSlim(TcpConcurrency);
        var tcpResults = await Task.WhenAll(candidates.Select(async ip =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (ok, elapsed) = await tcpConnectAsync(ip, cancellationToken).ConfigureAwait(false);
                return (Ip: ip, Ok: ok, Elapsed: elapsed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return (Ip: ip, Ok: false, Elapsed: TimeSpan.Zero);
            }
            finally
            {
                slots.Release();
            }
        })).ConfigureAwait(false);

        var alive = tcpResults
            .Where(r => r.Ok)
            .OrderBy(r => r.Elapsed)
            .ToList();

        details.Add($"соседи /24 от {badIp}: TCP:443 ответили {alive.Count} из {candidates.Count}");

        if (alive.Count == 0)
            return new SubnetNeighbourOutcome(null, candidates.Count, 0, 0, details);

        // Фаза 2: полная проверка (TLS SAN + HTTP + данные) на 4 самых быстрых соседях.
        int verified = 0;
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());

        foreach (var item in alive.Take(MaxVerifyCandidates))
        {
            cancellationToken.ThrowIfCancellationRequested();
            verified++;

            TargetReport report;
            try
            {
                report = await verifyHostAsync(host, item.Ip, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                details.Add($"  {item.Ip}: ошибка проверки ({ex.GetBaseException().Message})");
                continue;
            }

            // Строго требуем совпадения сертификата (без чужого SAN) и реального открытия страницы.
            bool validMatch = report.Opens && report.Spoof.Verdict == DnsVerdict.Clean;
            details.Add($"  {item.Ip} (TCP {item.Elapsed.TotalMilliseconds:0} мс): {(validMatch ? "открылся, сертификат совпал" : report.Describe())}");

            if (validMatch)
            {
                return new SubnetNeighbourOutcome(
                    new SubnetNeighbourHit(item.Ip, report, item.Elapsed),
                    candidates.Count,
                    alive.Count,
                    verified,
                    details);
            }
        }

        return new SubnetNeighbourOutcome(null, candidates.Count, alive.Count, verified, details);
    }

    private static async Task<(bool Ok, TimeSpan Elapsed)> FastTcpConnectAsync(
        IPAddress ip,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());
        using var client = ProbePorts.Client(AddressFamily.InterNetwork);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(FastTcpTimeout);

        try
        {
            await client.ConnectAsync(ip, 443, cts.Token).ConfigureAwait(false);
            return (true, sw.Elapsed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (false, sw.Elapsed);
        }
    }
}

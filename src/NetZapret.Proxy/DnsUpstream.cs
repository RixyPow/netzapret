using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>
/// Фактическая DNS-конфигурация, с которой собран работающий <c>singbox.json</c>
/// (для честной строки «Сейчас» до перезапуска движков).
/// </summary>
public sealed record DnsLiveConfig(
    bool IsSplit,
    bool IsTunnel,
    bool IsRouter,
    bool IsLocalProxy,
    string? DirectServer,
    string? TunnelServer,
    string? RemoteServer,
    int? RemotePort);

/// <summary>
/// Резолвер движка (<c>remote</c> в конфиге) — для проверки прямого пути к нему.
/// </summary>
/// <remarks>
/// <para>
/// Нужен DNS «авто» (19.10, владелец: «„авто“ напрямую с уходом в туннель только
/// при отказе прямого DoH»). Прежде «авто» уводило запросы в туннель, как только
/// туннель пропускал трафик, и сайты мимо VPN получали адреса рядом с выходом:
/// замер 06.10 — TLS 141–151 мс против 65–73 от прямого DoH.
/// </para>
/// <para>
/// Спрашивается тот резолвер, что в конфиге, а не тот, что в настройках: движок
/// собран с ним, и мерить другой значило бы решать за движок по чужому замеру.
/// Запрос идёт через физический адаптер (<see cref="DnsSurvey.PhysicalInterface"/>),
/// мимо TUN, — тем же путём, каким его делает сам движок при «напрямую».
/// </para>
/// </remarks>
public sealed record DnsUpstream(string Type, string Server, string? Name, string? Path)
{
    /// <summary>
    /// В конфиге есть ступень «по TCP» (<see cref="SingBoxOptions.DnsTcpTag"/>):
    /// при отказе прямого DoH надзор сперва пробует её, и лишь потом туннель.
    /// </summary>
    public bool TcpFallback { get; init; }

    /// <summary>
    /// Запасной резолвер из конфига (<see cref="SingBoxOptions.DnsSpareTag"/>); <c>null</c> — его нет.
    /// </summary>
    public DnsUpstream? Spare { get; init; }

    /// <summary>
    /// В конфиге есть шифрованный аварийный переход прямого DNS в туннель через режим Clash API
    /// (<see cref="SingBoxOptions.DnsTunnelFallbackMode"/> в <see cref="NetZapret.Core.DnsMode.Split"/>).
    /// </summary>
    public bool TunnelFallback { get; init; }

    /// <summary>Есть ли в <c>outbounds</c> селектор пути DNS (<see cref="SingBoxOptions.DnsPathTag"/>).</summary>
    public bool HasDnsPath { get; init; }

    /// <summary>Нестандартный порт резолвера (<c>server_port</c>), если задан в конфиге.</summary>
    public int? Port { get; init; }

    /// <summary>Резолвер <c>remote</c> или <c>dns-direct</c> (Split-DNS) из конфига; <c>null</c> — конфига нет или резолвера в нём нет.</summary>
    public static DnsUpstream? FromConfig(string configPath)
    {
        try
        {
            return FromJson(File.ReadAllText(configPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Резолвер <c>remote</c> или <c>dns-direct</c> (Split-DNS) из JSON-текста конфига.</summary>
    public static DnsUpstream? FromJson(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;

        try
        {
            using var document = JsonDocument.Parse(rawJson);

            if (!document.RootElement.TryGetProperty("dns", out var dns)
                || !dns.TryGetProperty("servers", out var servers))
            {
                return null;
            }

            DnsUpstream? remote = null;
            bool hasRemoteServer = false;
            DnsUpstream? direct = null;
            DnsUpstream? spare = null;
            bool tcp = false;
            bool tunnelFallback = false;
            bool hasDnsPath = false;

            if (document.RootElement.TryGetProperty("outbounds", out var outbounds) && outbounds.ValueKind == JsonValueKind.Array)
            {
                foreach (var outbound in outbounds.EnumerateArray())
                {
                    if (Text(outbound, "tag") == SingBoxOptions.DnsPathTag)
                    {
                        hasDnsPath = true;
                        break;
                    }
                }
            }

            foreach (var server in servers.EnumerateArray())
            {
                var tag = Text(server, "tag");

                if (tag == SingBoxOptions.DnsTcpTag)
                    tcp = true;

                if (tag == "remote")
                    hasRemoteServer = true;

                if (tag is not ("remote" or SingBoxOptions.DnsDirectTag or SingBoxOptions.DnsSpareTag)
                    || Text(server, "server") is not { Length: > 0 } address)
                {
                    continue;
                }

                // Туннельный remote (detour: "auto" и др., кроме "dns-path") не является прямым
                // апстримом: прямой DNS-сторож не должен мерить его через физический адаптер.
                if (tag == "remote"
                    && Text(server, "detour") is { Length: > 0 } detour
                    && !string.Equals(detour, SingBoxOptions.DnsPathTag, StringComparison.Ordinal))
                {
                    continue;
                }

                string? name = server.TryGetProperty("tls", out var tls) ? Text(tls, "server_name") : null;
                int? port = server.TryGetProperty("server_port", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pv) && pv is > 0 and <= 65535
                    ? pv
                    : null;
                var upstream = new DnsUpstream(Text(server, "type") ?? "udp", address, name, Text(server, "path")) { Port = port };

                if (tag == "remote")
                    remote = upstream;
                else if (tag == SingBoxOptions.DnsDirectTag)
                    direct = upstream;
                else
                    spare = upstream;
            }

            if (dns.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array)
            {
                foreach (var rule in rules.EnumerateArray())
                {
                    if (Text(rule, "clash_mode") == SingBoxOptions.DnsTunnelFallbackMode)
                    {
                        tunnelFallback = true;
                        break;
                    }
                }
            }

            // В не-Split режимах существует сервер "remote" (прямой или туннельный);
            // точечный dns-direct по требованию в DnsMode.Tunnel не должен подменять основной апстрим сторожа.
            var primary = hasRemoteServer ? remote : direct;
            return primary is null
                ? null
                : primary with { TcpFallback = tcp, Spare = spare, TunnelFallback = tunnelFallback, HasDnsPath = hasDnsPath };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Читает фактический режим и резолверы, с которыми собран <c>singbox.json</c>,
    /// чтобы строка статуса на вкладке DNS не выдавала ещё не применённые настройки за работающие.
    /// </summary>
    public static DnsLiveConfig? ReadLiveConfig(string configPath)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(configPath));

            if (!document.RootElement.TryGetProperty("dns", out var dns)
                || !dns.TryGetProperty("servers", out var servers)
                || servers.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? remoteServer = null;
            string? remoteType = null;
            string? remoteDetour = null;
            int? remotePort = null;
            string? directServer = null;
            string? tunnelServer = null;

            foreach (var server in servers.EnumerateArray())
            {
                var tag = Text(server, "tag");
                var address = Text(server, "server");
                if (string.IsNullOrEmpty(address))
                    continue;

                if (tag == "remote")
                {
                    remoteServer = address;
                    remoteType = Text(server, "type");
                    remoteDetour = Text(server, "detour");
                    if (server.TryGetProperty("server_port", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pv))
                        remotePort = pv;
                }
                else if (tag == SingBoxOptions.DnsDirectTag)
                {
                    directServer = address;
                }
                else if (tag == SingBoxOptions.DnsTunnelTag)
                {
                    tunnelServer = address;
                }
            }

            if (remoteServer is null && directServer is null && tunnelServer is null)
                return null;

            bool isSplit = remoteServer is null && directServer is not null && tunnelServer is not null;
            bool isLocalProxy = remoteServer is not null
                && (string.Equals(remoteServer, "localhost", StringComparison.OrdinalIgnoreCase)
                    || (System.Net.IPAddress.TryParse(remoteServer, out var ip) && System.Net.IPAddress.IsLoopback(ip)));
            bool isRouter = !isSplit && !isLocalProxy && remoteType == "udp" && string.IsNullOrEmpty(remoteDetour);
            bool isTunnel = !isSplit && !isLocalProxy && !isRouter
                && !string.IsNullOrEmpty(remoteDetour)
                && !string.Equals(remoteDetour, SingBoxOptions.DnsPathTag, StringComparison.Ordinal);

            return new DnsLiveConfig(
                IsSplit: isSplit,
                IsTunnel: isTunnel,
                IsRouter: isRouter,
                IsLocalProxy: isLocalProxy,
                DirectServer: directServer ?? remoteServer,
                TunnelServer: tunnelServer ?? (isTunnel ? remoteServer : null),
                RemoteServer: remoteServer,
                RemotePort: remotePort);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Результат быстрой проверки прямого выхода в интернет мимо TUN и десинка.</summary>
    public enum DirectInternetState
    {
        /// <summary>Ни российские, ни зарубежные контрольные узлы не ответили по TCP:443.</summary>
        Offline,

        /// <summary>Российские узлы (Яндекс) отвечают, а зарубежные (1.1.1.1, 8.8.8.8) молчат — «белые списки» или сбой зарубежного канала.</summary>
        DomesticOnly,

        /// <summary>Зарубежные контрольные узлы отвечают по TCP:443 — прямой выход в интернет есть.</summary>
        Full,
    }

    private static readonly IPAddress[] DomesticInternetCanaries =
    [
        IPAddress.Parse("77.88.55.242"), // Яндекс (не режется по IP в РФ)
        IPAddress.Parse("77.88.8.8"),    // Яндекс DNS DoH (443)
    ];

    private static readonly IPAddress[] ForeignInternetCanaries =
    [
        IPAddress.Parse("1.1.1.1"),      // Cloudflare
        IPAddress.Parse("8.8.8.8"),      // Google
    ];

    /// <summary>
    /// Быстрая проверка прямого выхода в интернет мимо TUN и десинка (TCP:443 на российские
    /// и зарубежные контрольные IP параллельно, до 2,5 с). Отличает полный обрыв сети (отчёт NZ-DA0B43, 24.12)
    /// и режим «белых списков» / сбой зарубежных IP (отчёт NZ-F20869, 31.12) от поломки конкретного резолвера.
    /// </summary>
    public static async Task<DirectInternetState> ProbeDirectInternetAsync(CancellationToken cancellationToken)
    {
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());
        using var ports = ProbePorts.Use();

        async Task<bool> ProbeGroupAsync(IPAddress[] ips)
        {
            using var stopGroup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            async Task<bool> TryOneAsync(IPAddress ip)
            {
                try
                {
                    using var client = ProbePorts.Client(ip.AddressFamily);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopGroup.Token);
                    limit.CancelAfter(TimeSpan.FromMilliseconds(2500));
                    await client.ConnectAsync(ip, 443, limit.Token).ConfigureAwait(false);
                    stopGroup.Cancel();
                    return true;
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return false;
                }
            }

            var groupResults = await Task.WhenAll(ips.Select(TryOneAsync)).ConfigureAwait(false);
            return groupResults.Any(ok => ok);
        }

        var domesticTask = ProbeGroupAsync(DomesticInternetCanaries);
        var foreignTask = ProbeGroupAsync(ForeignInternetCanaries);
        await Task.WhenAll(domesticTask, foreignTask).ConfigureAwait(false);

        if (foreignTask.Result)
            return DirectInternetState.Full;

        return domesticTask.Result
            ? DirectInternetState.DomesticOnly
            : DirectInternetState.Offline;
    }

    /// <summary>
    /// Быстрая проверка наличия прямого выхода в интернет мимо TUN и десинка (любая из групп ответила).
    /// </summary>
    public static async Task<bool> IsDirectInternetReachableAsync(CancellationToken cancellationToken) =>
        await ProbeDirectInternetAsync(cancellationToken).ConfigureAwait(false) != DirectInternetState.Offline;

    /// <summary>Результат прямой пробы резолвера с короткой причиной отказа для журнала.</summary>
    public readonly record struct DirectProbeResult(bool Ok, bool BlockedByFirewall, string? Failure = null);

    /// <summary>
    /// Проверяет прямой путь к резолверу и возвращает короткую причину отказа
    /// (<c>TIMEOUT</c>, <c>SYN DROP</c>, <c>TLS DROP</c>, <c>CERT</c>, <c>FW BLOCK</c>, <c>ADDR ERR</c>, <c>HTTP N</c>).
    /// </summary>
    public async Task<DirectProbeResult> ProbeDetailedAsync(CancellationToken cancellationToken)
    {
        // Локальный DNS-прокси на петле (dnscrypt-proxy или мод): через адаптер до него не достать,
        // а живые серверы он выбирает сам; упадёт сам процесс — поднимет надзор.
        if (string.Equals(Server, "localhost", StringComparison.OrdinalIgnoreCase)
            || (System.Net.IPAddress.TryParse(Server, out var address) && System.Net.IPAddress.IsLoopback(address)))
            return new DirectProbeResult(true, false);

        var nic = DnsSurvey.PhysicalInterface();
        var provider = new DnsProvider("движок", [Server], Server, Name ?? Server, Path ?? "/dns-query");

        switch (Type)
        {
            case "https":
            {
                // Сторожу достаточно одного ответа (а не 3 замеров задержки для таблицы обзора).
                var (ms, failure) = await DnsSurvey.DohAsync(provider, nic, cancellationToken, Port, tries: 1).ConfigureAwait(false);
                return new DirectProbeResult(
                    ms is not null,
                    failure == DnsSurvey.FirewallBlocked,
                    ms is null && !string.IsNullOrWhiteSpace(failure) ? failure : null);
            }

            case "tls":
            {
                var (ms, failure) = await DnsSurvey.DotAsync(provider, nic, cancellationToken, Port, tries: 1).ConfigureAwait(false);
                return new DirectProbeResult(
                    ms is not null,
                    failure == DnsSurvey.FirewallBlocked,
                    ms is null && !string.IsNullOrWhiteSpace(failure) ? failure : null);
            }

            case "udp":
            {
                var (answer, _, failure) = await DnsSurvey.UdpAsync(Server, "example.com", DnsWire.TypeA, nic, cancellationToken, Port ?? 53).ConfigureAwait(false);
                bool ok = answer is not null;
                return new DirectProbeResult(
                    ok,
                    !ok && failure == DnsSurvey.FirewallBlocked,
                    ok ? null : (string.IsNullOrWhiteSpace(failure) ? "TIMEOUT" : failure));
            }

            case "tcp":
            {
                var (answer, failure) = await DnsSurvey.TcpDetailedAsync(Server, "example.com", DnsWire.TypeA, nic, cancellationToken, Port ?? 53).ConfigureAwait(false);
                bool ok = answer is not null;
                return new DirectProbeResult(
                    ok,
                    !ok && failure == DnsSurvey.FirewallBlocked,
                    ok ? null : (string.IsNullOrWhiteSpace(failure) ? "TIMEOUT" : failure));
            }

            default:
                return new DirectProbeResult(true, false);
        }
    }

    /// <summary>
    /// Отвечает ли тот же резолвер по TCP, порт 53, честно — закрытое имя
    /// с адресами, а не отказом.
    /// </summary>
    /// <remarks>
    /// Имя закрытое нарочно (<see cref="DnsSurvey.SpoofProbes"/>): заворот
    /// на НСДИ отдаёт на него NXDOMAIN, и такой «ответ» ступени не годится —
    /// ради закрытых имён она и нужна. Замер 20.10 у владельца: TCP к 8.8.4.4
    /// и 1.1.1.1 — rutracker.org с адресами за 11–59 мс, UDP — отказ.
    /// </remarks>
    public async Task<bool> AnswersByTcpAsync(CancellationToken cancellationToken)
    {
        if (!TcpFallback)
            return false;

        var answer = await DnsSurvey.TcpAsync(Server, DnsSurvey.SpoofProbes[0], DnsWire.TypeA, DnsSurvey.PhysicalInterface(), cancellationToken);

        return answer is { Code: 0, Addresses.Count: > 0 };
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

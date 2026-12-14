using System.Text.Json;

namespace NetZapret.Proxy;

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

    /// <summary>Нестандартный порт резолвера (<c>server_port</c>), если задан в конфиге.</summary>
    public int? Port { get; init; }

    /// <summary>Резолвер <c>remote</c> из конфига; <c>null</c> — конфига нет или резолвера в нём нет.</summary>
    public static DnsUpstream? FromConfig(string configPath)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(configPath));

            if (!document.RootElement.TryGetProperty("dns", out var dns)
                || !dns.TryGetProperty("servers", out var servers))
            {
                return null;
            }

            DnsUpstream? remote = null;
            DnsUpstream? spare = null;
            bool tcp = false;

            foreach (var server in servers.EnumerateArray())
            {
                var tag = Text(server, "tag");

                if (tag == SingBoxOptions.DnsTcpTag)
                    tcp = true;

                if (tag is not ("remote" or SingBoxOptions.DnsSpareTag) || Text(server, "server") is not { Length: > 0 } address)
                    continue;

                string? name = server.TryGetProperty("tls", out var tls) ? Text(tls, "server_name") : null;
                int? port = server.TryGetProperty("server_port", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pv) && pv is > 0 and <= 65535
                    ? pv
                    : null;
                var upstream = new DnsUpstream(Text(server, "type") ?? "udp", address, name, Text(server, "path")) { Port = port };

                if (tag == "remote")
                    remote = upstream;
                else
                    spare = upstream;
            }

            return remote is null ? null : remote with { TcpFallback = tcp, Spare = spare };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Отвечает ли резолвер напрямую, мимо туннеля.</summary>
    /// <remarks>
    /// Тип, которого проверка не знает, считается отвечающим: тогда «авто» остаётся
    /// «напрямую», как собран конфиг, — а не уходит в туннель по незнанию.
    /// </remarks>
    public async Task<bool> AnswersDirectlyAsync(CancellationToken cancellationToken) =>
        (await ProbeDirectlyAsync(cancellationToken).ConfigureAwait(false)).Ok;

    /// <summary>Результат прямой пробы резолвера с короткой причиной отказа для журнала.</summary>
    public readonly record struct DirectProbeResult(bool Ok, bool BlockedByFirewall, string? Failure = null);

    /// <summary>
    /// Проверяет прямой путь к резолверу и отдельно отмечает блокировку исходящего сокета
    /// (<see cref="DnsSurvey.FirewallBlocked"/>, WSAEACCES / 10013 — отчёт NZ-CB0469, 12.12).
    /// </summary>
    public async Task<(bool Ok, bool BlockedByFirewall)> ProbeDirectlyAsync(CancellationToken cancellationToken)
    {
        var result = await ProbeDetailedAsync(cancellationToken).ConfigureAwait(false);
        return (result.Ok, result.BlockedByFirewall);
    }

    /// <summary>
    /// Проверяет прямой путь к резолверу и возвращает короткую причину отказа
    /// (<c>TIMEOUT</c>, <c>SYN DROP</c>, <c>TLS DROP</c>, <c>CERT</c>, <c>FW BLOCK</c>, <c>HTTP N</c>).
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
                var (ms, failure) = await DnsSurvey.DohAsync(provider, nic, cancellationToken).ConfigureAwait(false);
                return new DirectProbeResult(
                    ms is not null,
                    failure == DnsSurvey.FirewallBlocked,
                    ms is null && !string.IsNullOrWhiteSpace(failure) ? failure : null);
            }

            case "tls":
            {
                var (ms, failure) = await DnsSurvey.DotAsync(provider, nic, cancellationToken).ConfigureAwait(false);
                return new DirectProbeResult(
                    ms is not null,
                    failure == DnsSurvey.FirewallBlocked,
                    ms is null && !string.IsNullOrWhiteSpace(failure) ? failure : null);
            }

            case "udp":
            {
                bool ok = (await DnsSurvey.UdpAsync(Server, "example.com", DnsWire.TypeA, nic, cancellationToken, Port ?? 53).ConfigureAwait(false)).Answer is not null;
                return new DirectProbeResult(ok, false, ok ? null : "TIMEOUT");
            }

            case "tcp":
            {
                bool ok = await DnsSurvey.TcpAsync(Server, "example.com", DnsWire.TypeA, nic, cancellationToken, Port ?? 53).ConfigureAwait(false) is not null;
                return new DirectProbeResult(ok, false, ok ? null : "TIMEOUT");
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

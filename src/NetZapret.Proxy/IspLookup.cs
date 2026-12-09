using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NetZapret.Proxy;

/// <summary>
/// Оператор связи по номеру автономной системы (ASN) и имени сети — без IP-адреса и региона.
/// </summary>
public sealed record IspInfo(string Asn, string Name, string? Country)
{
    /// <summary>Короткая строка для сводки отчёта: «AS12389 · ROSTELECOM-AS (RU)».</summary>
    public string Format()
    {
        var head = !string.IsNullOrWhiteSpace(Name) && !string.Equals(Name, Asn, StringComparison.OrdinalIgnoreCase)
            ? $"{Asn} · {Name}"
            : Asn;

        return string.IsNullOrWhiteSpace(Country) ? head : $"{head} ({Country})";
    }
}

/// <summary>
/// Определяет оператора пользователя (ASN и название сети) для отчёта поддержки,
/// не сохраняя и не возвращая сам домашний IP-адрес и не запрашивая регион/город.
/// </summary>
/// <remarks>
/// <para>
/// Внешний IPv4 узнаётся строго мимо туннеля — через физический адаптер
/// (<see cref="DnsSurvey.PhysicalInterface"/>, <c>IP_UNICAST_IF</c>) и честный DoH
/// (<see cref="DnsSurvey.HonestAsync"/>), чтобы в «Туннеле» и «Гибриде» не мерился
/// адрес VPN-сервера и не мешал fakeip.
/// </para>
/// <para>
/// Полученный IPv4 живёт только в локальной переменной на время двух TXT-запросов
/// к Team Cymru (<c>origin.asn.cymru.com</c> и <c>asn.cymru.com</c>) по честному DoH
/// и никуда не пишется. Регион и город не запрашиваются намеренно.
/// </para>
/// </remarks>
public static class IspLookup
{
    private static readonly (string Host, string Path)[] IpEndpoints =
    [
        ("ipv4-internet.yandex.net", "/api/v0/ip"),
        ("api.ipify.org", "/"),
        ("ifconfig.me", "/ip"),
    ];

    private static readonly TimeSpan EndpointTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Определяет оператора связи мимо туннеля; сам IP-адрес наружу не возвращается.
    /// </summary>
    /// <param name="killSwitchActive">
    /// Активен ли Kill Switch: с ним исходящие соединения мимо TUN заблокированы WFP,
    /// поэтому запрос не запускается.
    /// </param>
    public static async Task<(IspInfo? Info, string? Reason)> DetectAsync(
        bool killSwitchActive,
        CancellationToken cancellationToken = default)
    {
        if (killSwitchActive)
            return (null, "не определён (включён Kill switch)");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TotalBudget);
        var token = budget.Token;

        var nic = DnsSurvey.PhysicalInterface();

        // Если наш TUN активен, а физического адаптера с маршрутом не нашлось,
        // непривязанный сокет ушёл бы внутрь VPN и вернул бы ASN/IP сервера подписки.
        if (nic is null && Core.PhysicalNetwork.TunnelActive())
            return (null, "не определён (нет физического адаптера мимо туннеля)");

        var ip = await DiscoverDirectIpv4Async(nic, token).ConfigureAwait(false);

        if (ip is null)
            return (null, "не определён (нет ответа мимо туннеля)");

        var info = await LookupAsync(ip, nic, token).ConfigureAwait(false);
        return info is not null ? (info, null) : (null, "не определён");
    }

    /// <summary>Запрашивает ASN и имя сети адреса через Team Cymru по честному DoH.</summary>
    internal static async Task<IspInfo?> LookupAsync(IPAddress address, int? nic, CancellationToken cancellationToken)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return null;

        var octets = address.GetAddressBytes();
        if (octets.Length != 4)
            return null;

        var originName = $"{octets[3]}.{octets[2]}.{octets[1]}.{octets[0]}.origin.asn.cymru.com";
        var originAnswer = await DnsSurvey.HonestAsync(originName, DnsWire.TypeTxt, nic, cancellationToken).ConfigureAwait(false);
        var originTxt = originAnswer?.Texts.FirstOrDefault();

        if (ParseOriginRecord(originTxt) is not var (asn, country))
            return null;

        var asnAnswer = await DnsSurvey.HonestAsync($"{asn}.asn.cymru.com", DnsWire.TypeTxt, nic, cancellationToken).ConfigureAwait(false);
        var asnTxt = asnAnswer?.Texts.FirstOrDefault();
        var owner = ParseAsnName(asnTxt) ?? asn;

        return new IspInfo(asn, owner, country);
    }

    /// <summary>Извлекает публичный IPv4 из ответа текстового/JSON-сервиса определения адреса.</summary>
    internal static IPAddress? ParsePublicIpv4(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var clean = text.Trim().Trim('"', '\'', ' ', '\t', '\r', '\n');

        if (!IPAddress.TryParse(clean, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return null;

        var b = ip.GetAddressBytes();

        // Отсекаем частные, локальные, CGNAT, служебные и fakeip (198.18.0.0/15).
        if (b[0] is 0 or 10 or 127 || b[0] >= 224)
            return null;
        if (b[0] == 100 && (b[1] & 0xC0) == 64)
            return null;
        if (b[0] == 169 && b[1] == 254)
            return null;
        if (b[0] == 172 && b[1] is >= 16 and <= 31)
            return null;
        if (b[0] == 192 && b[1] == 168)
            return null;
        if (b[0] == 198 && (b[1] & 0xFE) == 18)
            return null;

        return ip;
    }

    /// <summary>
    /// Разбирает TXT-ответ <c>origin.asn.cymru.com</c>:
    /// «12389 | 95.165.0.0/16 | RU | ripencc | 2005-03-01».
    /// </summary>
    internal static (string Asn, string? Country)? ParseOriginRecord(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var digits = DnsSurvey.ParseCymruAsn(text);
        if (digits is null)
            return null;

        string? country = null;
        var parts = text.Split('|');

        if (parts.Length >= 3)
        {
            var code = parts[2].Trim().ToUpperInvariant();
            if (code.Length == 2 && char.IsAsciiLetter(code[0]) && char.IsAsciiLetter(code[1]))
                country = code;
        }

        return ($"AS{digits}", country);
    }

    /// <summary>
    /// Разбирает название сети из TXT-ответа <c>asn.cymru.com</c>:
    /// «12389 | RU | ripencc | 1999-03-08 | ROSTELECOM-AS, RU» → «ROSTELECOM-AS».
    /// </summary>
    internal static string? ParseAsnName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var parts = text.Split('|');
        if (parts.Length < 5)
            return null;

        var name = parts[4].Trim();
        int comma = name.LastIndexOf(',');

        if (comma > 0)
        {
            var tail = name[(comma + 1)..].Trim();
            if (tail.Length == 2 && char.IsAsciiLetter(tail[0]) && char.IsAsciiLetter(tail[1]))
                name = name[..comma].Trim();
        }

        if (name.Length == 0)
            return null;

        // Схлопываем повторные пробелы и ограничиваем длину на случай необычных записей реестра.
        var sb = new StringBuilder(Math.Min(name.Length, 80));
        bool prevSpace = false;

        foreach (char c in name)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace && sb.Length > 0)
                    sb.Append(' ');
                prevSpace = true;
            }
            else if (!char.IsControl(c))
            {
                sb.Append(c);
                prevSpace = false;
            }

            if (sb.Length >= 80)
                break;
        }

        var result = sb.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    private static async Task<IPAddress?> DiscoverDirectIpv4Async(int? nic, CancellationToken cancellationToken)
    {
        foreach (var (host, path) in IpEndpoints)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            step.CancelAfter(EndpointTimeout);

            try
            {
                // Разрешаем адрес по честному DoH мимо TUN, чтобы не попасть в fakeip (198.18.x).
                var resolved = await DnsSurvey.HonestAsync(host, DnsWire.TypeA, nic, step.Token).ConfigureAwait(false);
                var target = resolved?.Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);

                if (target is null)
                    continue;

                using var handler = new SocketsHttpHandler
                {
                    UseProxy = false,
                    AllowAutoRedirect = false,
                    ConnectTimeout = EndpointTimeout,
                    ConnectCallback = async (context, ct) =>
                    {
                        var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                        try
                        {
                            DnsSurvey.Bind(socket, nic);
                            await socket.ConnectAsync(target, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch
                        {
                            socket.Dispose();
                            throw;
                        }
                    },
                };

                using var http = new HttpClient(handler) { Timeout = EndpointTimeout };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("NetZapret");

                using var response = await http.GetAsync($"https://{host}{path}", HttpCompletionOption.ResponseHeadersRead, step.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    continue;

                var body = await ReadBodyCappedAsync(response.Content, 4096, step.Token).ConfigureAwait(false);
                if (ParsePublicIpv4(body) is { } ip)
                    return ip;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Следующая точка определения адреса.
            }
        }

        return null;
    }

    private static async Task<string> ReadBodyCappedAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream(Math.Min(maxBytes, 1024));
        var chunk = new byte[1024];
        int total = 0;

        while (total < maxBytes)
        {
            int toRead = Math.Min(chunk.Length, maxBytes - total);
            int got = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (got == 0)
                break;

            buffer.Write(chunk, 0, got);
            total += got;
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}

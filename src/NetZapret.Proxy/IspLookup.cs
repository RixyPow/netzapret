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

    private static readonly (string Address, string TlsName, string Path)[] DohResolvers =
    [
        // Первым — Яндекс DoH: в РФ не режется и отвечает за десятки миллисекунд,
        // тогда как 1.1.1.1/8.8.4.4/9.9.9.9 у части операторов (например, Ростелеком)
        // висят в таймауте и съедали весь бюджет времени (отчёт NZ-FA5845, 09.12).
        ("77.88.8.8", "common.dot.dns.yandex.net", "/dns-query"),
        ("8.8.4.4", "dns.google", "/dns-query"),
        ("1.1.1.1", "cloudflare-dns.com", "/dns-query"),
        ("9.9.9.9", "dns.quad9.net", "/dns-query"),
    ];

    // Холодные TXT-запросы к Team Cymru (origin.asn.cymru.com / asn.cymru.com) регулярно
    // идут 2,2–3,5 с (живой замер 09.12: Cloudflare 2 435 мс, последовательный шаг 2 с
    // отменял ответ до прихода и ронял DetectAsync через 8,5 с). Запрашиваем DoH-серверы
    // параллельно с форой preferredDoh 250 мс и шагом 5 с.
    private static readonly TimeSpan DohStepTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DohStagger = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan UdpStepTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan EndpointTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(12);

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

        try
        {
            var nic = DnsSurvey.PhysicalInterface();
            bool tunnelActive = Core.PhysicalNetwork.TunnelActive();

            // Если наш TUN активен, а физического адаптера с маршрутом не нашлось,
            // непривязанный сокет ушёл бы внутрь VPN и вернул бы ASN/IP сервера подписки.
            if (nic is null && tunnelActive)
                return (null, "не определён (нет физического адаптера мимо туннеля)");

            int preferredDoh = 0;
            var ip = await DiscoverDirectIpv4Async(nic, i => preferredDoh = i, () => preferredDoh, token).ConfigureAwait(false);

            if (ip is null)
                return (null, "не определён (нет ответа мимо туннеля)");

            // Когда все публичные DoH по IP закрыты или не ответили (отчёты NZ-A4423C 09.12,
            // NZ-D886CB 13.12), системный DNS физического адаптера по UDP/53 обычно отдаёт TXT
            // Team Cymru. В «Гибриде» это тоже безопасно: внешний IPv4 уже получен мимо туннеля,
            // SystemResolvers.Discover() пропускает наш TUN, а сокет UDP привязан к nic.
            var fallbackUdp = ParseSystemDnsServers(SystemResolvers.Discover());
            var info = await LookupAsync(ip, nic, preferredDoh, fallbackUdp, udpPort: 53, token).ConfigureAwait(false);
            return info is not null ? (info, null) : (null, "не определён");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Внутренний бюджет времени истёк — не отдаём наружу «A task was canceled.».
            return (null, "не определён (таймаут)");
        }
    }

    /// <summary>Запрашивает ASN и имя сети адреса через Team Cymru по DoH мимо туннеля.</summary>
    internal static Task<IspInfo?> LookupAsync(IPAddress address, int? nic, CancellationToken cancellationToken) =>
        LookupAsync(address, nic, preferredDoh: 0, fallbackUdpServers: [], udpPort: 53, cancellationToken);

    /// <summary>Запрашивает ASN и имя сети адреса напрямую по UDP DNS (для тестов и отката без DoH).</summary>
    internal static async Task<IspInfo?> LookupViaUdpAsync(
        IPAddress address,
        IReadOnlyList<string> udpServers,
        int udpPort,
        CancellationToken cancellationToken)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return null;

        var octets = address.GetAddressBytes();
        if (octets.Length != 4)
            return null;

        var originName = $"{octets[3]}.{octets[2]}.{octets[1]}.{octets[0]}.origin.asn.cymru.com";
        var (originAnswer, workingServer) = await QueryUdpTxtAsync(originName, nic: null, udpServers, udpPort, cancellationToken)
            .ConfigureAwait(false);

        if (ParseOriginRecord(originAnswer?.Texts.FirstOrDefault()) is not var (asn, country))
            return null;

        var ordered = workingServer is not null ? new[] { workingServer } : udpServers;
        var (asnAnswer, _) = await QueryUdpTxtAsync($"{asn}.asn.cymru.com", nic: null, ordered, udpPort, cancellationToken)
            .ConfigureAwait(false);
        var owner = ParseAsnName(asnAnswer?.Texts.FirstOrDefault()) ?? asn;
        return new IspInfo(asn, owner, country);
    }

    private static async Task<IspInfo?> LookupAsync(
        IPAddress address,
        int? nic,
        int preferredDoh,
        IReadOnlyList<string> fallbackUdpServers,
        int udpPort,
        CancellationToken cancellationToken)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return null;

        var octets = address.GetAddressBytes();
        if (octets.Length != 4)
            return null;

        var originName = $"{octets[3]}.{octets[2]}.{octets[1]}.{octets[0]}.origin.asn.cymru.com";
        var (originAnswer, usedDoh) = await QueryDohAsync(originName, DnsWire.TypeTxt, nic, preferredDoh, cancellationToken).ConfigureAwait(false);
        string? workingUdp = null;

        if (originAnswer is null && fallbackUdpServers.Count > 0)
            (originAnswer, workingUdp) = await QueryUdpTxtAsync(originName, nic, fallbackUdpServers, udpPort, cancellationToken).ConfigureAwait(false);

        var originTxt = originAnswer?.Texts.FirstOrDefault();

        if (ParseOriginRecord(originTxt) is not var (asn, country))
            return null;

        DnsWire.Answer? asnAnswer;
        if (workingUdp is not null)
        {
            // Первый запрос прошёл только через системный UDP — не тратим 5 с на повторную гонку мёртвых DoH.
            (asnAnswer, _) = await QueryUdpTxtAsync($"{asn}.asn.cymru.com", nic, [workingUdp], udpPort, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            (asnAnswer, _) = await QueryDohAsync($"{asn}.asn.cymru.com", DnsWire.TypeTxt, nic, usedDoh, cancellationToken).ConfigureAwait(false);
            if (asnAnswer is null && fallbackUdpServers.Count > 0)
                (asnAnswer, _) = await QueryUdpTxtAsync($"{asn}.asn.cymru.com", nic, fallbackUdpServers, udpPort, cancellationToken).ConfigureAwait(false);
        }

        var asnTxt = asnAnswer?.Texts.FirstOrDefault();
        var owner = ParseAsnName(asnTxt) ?? asn;

        return new IspInfo(asn, owner, country);
    }

    /// <summary>
    /// Извлекает из префиксов <see cref="SystemResolvers.Discover"/> до 3 пригодных адресов
    /// системных DNS-серверов (сначала IPv4, без loopback/fakeip/заглушек Windows).
    /// </summary>
    internal static IReadOnlyList<string> ParseSystemDnsServers(IReadOnlyList<string> prefixes)
    {
        var v4 = new List<string>();
        var v6 = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in prefixes)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            int slash = raw.IndexOf('/');
            var host = (slash > 0 ? raw[..slash] : raw).Trim();
            if (!IPAddress.TryParse(host, out var ip))
                continue;

            if (SystemResolvers.IsLoopbackAddress(ip) || SystemResolvers.IsWindowsSiteLocalDns(ip))
                continue;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                // Отсекаем 0.0.0.0/8, fakeip (198.18.0.0/15) и адрес нашего TUN-резолвера (172.19.0.0/24).
                if (b[0] == 0
                    || (b[0] == 198 && (b[1] & 0xFE) == 18)
                    || (b[0] == 172 && b[1] == 19 && b[2] == 0))
                    continue;

                var text = ip.ToString();
                if (seen.Add(text))
                    v4.Add(text);
            }
            else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var b = ip.GetAddressBytes();
                // Отсекаем ULA нашего TUN-адаптера (fdfe:dcba:9876::/48).
                if (b.Length == 16 && b[0] == 0xFD && b[1] == 0xFE && b[2] == 0xDC && b[3] == 0xBA && b[4] == 0x98 && b[5] == 0x76)
                    continue;

                var text = ip.ToString();
                if (seen.Add(text))
                    v6.Add(text);
            }
        }

        v4.AddRange(v6);
        return v4.Count <= 3 ? v4 : v4.GetRange(0, 3);
    }

    private static async Task<(DnsWire.Answer? Answer, string? Server)> QueryUdpTxtAsync(
        string name,
        int? nic,
        IReadOnlyList<string> servers,
        int port,
        CancellationToken cancellationToken)
    {
        foreach (var server in servers)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            try
            {
                using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                step.CancelAfter(UdpStepTimeout);
                var (answer, _, _) = await DnsSurvey.UdpAsync(server, name, DnsWire.TypeTxt, nic, step.Token, port)
                    .ConfigureAwait(false);
                if (IsUsableAnswer(answer, DnsWire.TypeTxt))
                    return (answer, server);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        return (null, null);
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

    /// <summary>
    /// Пригоден ли DNS-ответ: без ошибки (<c>NOERROR</c>) и с нужной записью (TXT или A).
    /// Без этой проверки <c>SERVFAIL</c>/<c>NXDOMAIN</c> от первого резолвера обрывал гонку.
    /// </summary>
    internal static bool IsUsableAnswer(DnsWire.Answer? answer, ushort type)
    {
        if (answer is null || answer.Code != 0)
            return false;

        return type == DnsWire.TypeTxt
            ? answer.Texts.Count > 0
            : answer.Addresses.Count > 0;
    }

    private static async Task<(DnsWire.Answer? Answer, int UsedIndex)> QueryDohAsync(
        string name,
        ushort type,
        int? nic,
        int startIndex,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return (null, startIndex);

        var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = new List<Task<(DnsWire.Answer? Answer, int Index)>>(DohResolvers.Length);

        for (int offset = 0; offset < DohResolvers.Length; offset++)
        {
            int index = (startIndex + offset) % DohResolvers.Length;
            int delayMs = offset == 0 ? 0 : (int)DohStagger.TotalMilliseconds;
            tasks.Add(QuerySingleDohAsync(index, name, type, nic, delayMs, raceCts.Token));
        }

        var remaining = new List<Task<(DnsWire.Answer? Answer, int Index)>>(tasks);

        try
        {
            while (remaining.Count > 0)
            {
                var finished = await Task.WhenAny(remaining).ConfigureAwait(false);
                remaining.Remove(finished);

                (DnsWire.Answer? Answer, int Index) result;
                try
                {
                    result = await finished.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    continue;
                }

                if (IsUsableAnswer(result.Answer, type))
                {
                    raceCts.Cancel();
                    return result;
                }
            }

            return (null, startIndex);
        }
        finally
        {
            try { raceCts.Cancel(); } catch (ObjectDisposedException) { }
            _ = Task.WhenAll(tasks).ContinueWith(_ => raceCts.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static async Task<(DnsWire.Answer? Answer, int Index)> QuerySingleDohAsync(
        int index,
        string name,
        ushort type,
        int? nic,
        int delayMs,
        CancellationToken cancellationToken)
    {
        try
        {
            if (delayMs > 0)
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);

            var (address, tlsName, path) = DohResolvers[index];
            using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            step.CancelAfter(DohStepTimeout);

            var answer = await DnsSurvey.DohQueryAsync(address, tlsName, path, name, type, nic, DohStepTimeout, step.Token)
                .ConfigureAwait(false);

            return IsUsableAnswer(answer, type) ? (answer, index) : (null, index);
        }
        catch (Exception)
        {
            return (null, index);
        }
    }

    private static async Task<IPAddress?> ResolveDirectIpv4Async(
        string host,
        int? nic,
        Action<int> rememberDoh,
        int preferredDoh,
        CancellationToken cancellationToken)
    {
        var (resolved, usedDoh) = await QueryDohAsync(host, DnsWire.TypeA, nic, preferredDoh, cancellationToken)
            .ConfigureAwait(false);

        if (resolved is not null)
        {
            rememberDoh(usedDoh);
            var dohTarget = resolved.Addresses.FirstOrDefault(a => ParsePublicIpv4(a.ToString()) is not null);
            if (dohTarget is not null)
                return dohTarget;
        }

        // Запасной путь на случай, если все DoH закрыты: системный резолвер, но строго
        // с отсечкой подменных (198.18.0.0/15) и локальных адресов.
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            return addresses.FirstOrDefault(a => ParsePublicIpv4(a.ToString()) is not null);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<IPAddress?> DiscoverDirectIpv4Async(
        int? nic,
        Action<int> rememberDoh,
        Func<int> getPreferredDoh,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return null;

        // Опрашиваем все 3 независимых сервиса параллельно и отменяем остальных,
        // как только первый вернул валидный публичный IPv4.
        var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int initialDoh = getPreferredDoh();

        var tasks = IpEndpoints
            .Select(ep => ProbeSingleIpEndpointAsync(ep.Host, ep.Path, nic, rememberDoh, initialDoh, raceCts.Token))
            .ToList();
        var remaining = new List<Task<IPAddress?>>(tasks);

        try
        {
            while (remaining.Count > 0)
            {
                var finished = await Task.WhenAny(remaining).ConfigureAwait(false);
                remaining.Remove(finished);

                IPAddress? ip;
                try
                {
                    ip = await finished.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    continue;
                }

                if (ip is not null)
                {
                    raceCts.Cancel();
                    return ip;
                }
            }

            return null;
        }
        finally
        {
            try { raceCts.Cancel(); } catch (ObjectDisposedException) { }
            _ = Task.WhenAll(tasks).ContinueWith(
                _ => raceCts.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private static async Task<IPAddress?> ProbeSingleIpEndpointAsync(
        string host,
        string path,
        int? nic,
        Action<int> rememberDoh,
        int preferredDoh,
        CancellationToken cancellationToken)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        step.CancelAfter(EndpointTimeout);

        try
        {
            var target = await ResolveDirectIpv4Async(host, nic, rememberDoh, preferredDoh, step.Token)
                .ConfigureAwait(false);

            if (target is null)
                return null;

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
                return null;

            var body = await ReadBodyCappedAsync(response.Content, 4096, step.Token).ConfigureAwait(false);
            return ParsePublicIpv4(body);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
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

using System.Net;
using System.Text.Json;

namespace NetZapret.Proxy;

/// <summary>
/// Разрешает имена через DNS поверх HTTPS.
/// </summary>
/// <remarks>
/// <para>
/// Нужен там, где обычным DNS пользоваться нельзя, — а при работающем движке
/// это вся система. TUN перехватывает запросы к любому резолверу, включая
/// названный явно: замер показал, что <c>8.8.8.8</c> отвечает адресом
/// из диапазона fakeip, то есть отвечает не он.
/// </para>
/// <para>
/// Обращение идёт по адресу, а не по имени: резолвер, которому надо сперва
/// разрешить собственное имя, бесполезен ровно в тех случаях, ради которых
/// он здесь и заведён.
/// </para>
/// </remarks>
public static class DohResolver
{
    /// <summary>Резолверы по адресу; спрашиваются по очереди.</summary>
    /// <remarks>
    /// Порядок не случаен. Обращение по имени идёт первым, хотя выглядит
    /// хуже: имя надо сперва разрешить. Зато адрес <c>1.1.1.1</c> при
    /// работающих движках перехватываем мы сами — DoH к системным резолверам
    /// закрыт внутри туннеля, — и запрос уходит к тому, кто отвечает петлёй.
    /// Именно так в файл однажды попал адрес, который молчит.
    /// </remarks>
    private static readonly string[] Endpoints =
    [
        "https://cloudflare-dns.com/dns-query",
        "https://dns.quad9.net:5053/dns-query",
        "https://1.1.1.1/dns-query",
        "https://8.8.4.4/resolve",
        "https://94.140.14.14/resolve",
    ];

    private static readonly TimeSpan PerEndpointTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Ответ-заглушка: петля или нулевой адрес.</summary>
    /// <remarks>
    /// Такой ответ — это и есть та неисправность, ради которой сюда пришли,
    /// и принимать его за адрес нельзя.
    /// </remarks>
    private static bool IsStub(string address) =>
        address.StartsWith("127.", StringComparison.Ordinal) || address == "0.0.0.0";

    /// <summary>
    /// Первый адрес IPv4 для имени; <c>null</c> — не выяснилось.
    /// </summary>
    /// <remarks>
    /// Имя, уже являющееся адресом, возвращается как есть: спрашивать о нём
    /// нечего, а неудача резолвера не должна лишать нас того, что и так известно.
    /// </remarks>
    public static async Task<string?> ResolveAsync(
        string host,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
            return literal.ToString();

        foreach (var endpoint in Endpoints)
        {
            try
            {
                using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                step.CancelAfter(PerEndpointTimeout);

                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{endpoint}?name={Uri.EscapeDataString(host)}&type=A");

                request.Headers.Accept.Add(new("application/dns-json"));

                using var response = await http.SendAsync(request, step.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    continue;

                var json = await response.Content.ReadAsStringAsync(step.Token).ConfigureAwait(false);

                // Заглушка — не ответ, а та самая неисправность. Прежде первый
                // же успех принимался за истину, и когда движок закрывал DoH
                // к 1.1.1.1, опрос доходил до Google — того самого резолвера,
                // который отдаёт по image.tmdb.org петлю. Проверка честно
                // отбрасывала её и сообщала «набор не покрывает ни одного
                // имени», хотя честный ответ существовал этажом выше.
                if (FirstAddress(json) is { } address && !IsStub(address))
                    return address;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Один резолвер не отвечает — спрашиваем следующего.
            }
        }

        // DoH молчит — возможно, его режут по имени. Обычный DNS по TCP
        // тогда обычно проходит.
        return (await TcpAddressesAsync(host, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    // 24.12: добавлены AdGuard (94.140.14.14) и резервный IP Cloudflare (1.0.0.1) на случай
    // одновременной блокировки 1.1.1.1 и 8.8.4.4 у оператора (сообщение с мобильного Билайна 23.12).
    // Живой замер 24.12: оба возвращают HTTP 200 application/dns-json за 0,08–0,14 с с валидным
    // IP-сертификатом (9.9.9.9:5053 дал таймаут, а 9.9.9.9:443 принимает только бинарный RFC 8484).
    private static readonly string[] IpEndpoints =
    [
        "https://1.1.1.1/dns-query",
        "https://8.8.4.4/resolve",
        "https://94.140.14.14/resolve",
        "https://1.0.0.1/dns-query",
    ];

    private static readonly string[] IpFirstEndpoints =
    [
        "https://1.1.1.1/dns-query",
        "https://8.8.4.4/resolve",
        "https://94.140.14.14/resolve",
        "https://1.0.0.1/dns-query",
        "https://cloudflare-dns.com/dns-query",
        "https://dns.quad9.net:5053/dns-query",
    ];

    /// <summary>
    /// Адреса IPv4 для диагностических проб: сначала опрашивает DoH по IP (<c>1.1.1.1</c>,
    /// <c>8.8.4.4</c>) и останавливается на первом не-заглушечном ответе, затем доменные DoH
    /// и обычный DNS по TCP/53.
    /// </summary>
    /// <remarks>
    /// При отказавшем системном DNS (отчёт NZ-5B1816, 20.12) обычный <see cref="CandidatesAsync"/>
    /// тратил 4 с на два доменных эндпоинта (<c>cloudflare-dns.com</c>, <c>dns.quad9.net</c>),
    /// упирающихся в мёртвый системный DNS, прежде чем дойти до <c>1.1.1.1</c>/<c>8.8.4.4</c>.
    /// </remarks>
    public static Task<IReadOnlyList<string>> CandidatesIpFirstAsync(
        string host,
        HttpClient http,
        CancellationToken cancellationToken) =>
        CandidatesIpFirstAsync(host, http, includeTcpFallback: true, cancellationToken);

    internal static async Task<IReadOnlyList<string>> CandidatesIpFirstAsync(
        string host,
        HttpClient http,
        bool includeTcpFallback,
        CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
            return [literal.ToString()];

        foreach (var endpoint in IpFirstEndpoints)
        {
            try
            {
                using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                step.CancelAfter(PerEndpointTimeout);

                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{endpoint}?name={Uri.EscapeDataString(host)}&type=A");

                request.Headers.Accept.Add(new("application/dns-json"));

                using var response = await http.SendAsync(request, step.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    continue;

                var json = await response.Content.ReadAsStringAsync(step.Token).ConfigureAwait(false);

                var clean = new List<string>();
                foreach (var address in AllAddresses(json))
                {
                    if (!IsStub(address) && !clean.Contains(address, StringComparer.Ordinal))
                        clean.Add(address);
                }

                if (clean.Count > 0)
                    return clean;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        if (!includeTcpFallback)
            return [];

        return await TcpAddressesAsync(host, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Первый адрес IPv4 без обращения к системному DNS — только DoH по IP и TCP/53.
    /// </summary>
    /// <remarks>
    /// Нужен, когда системный резолвер уже не ответил или закрыт правилами WFP
    /// (<see cref="TunnelEndpoints.Read(string, IReadOnlyList{string})"/>):
    /// спрашивать доменные DoH-адреса вроде <c>cloudflare-dns.com</c> в такой момент
    /// бесполезно, они снова упрутся в системный DNS.
    /// </remarks>
    internal static async Task<string?> ResolveByIpAsync(
        string host,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
            return literal.ToString();

        foreach (var endpoint in IpEndpoints)
        {
            try
            {
                using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                step.CancelAfter(PerEndpointTimeout);

                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{endpoint}?name={Uri.EscapeDataString(host)}&type=A");

                request.Headers.Accept.Add(new("application/dns-json"));

                using var response = await http.SendAsync(request, step.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    continue;

                var json = await response.Content.ReadAsStringAsync(step.Token).ConfigureAwait(false);

                if (FirstAddress(json) is { } address && !IsStub(address))
                    return address;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        return (await TcpAddressesAsync(host, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    /// <summary>
    /// Текст записи HTTPS имени (тип 65) — первой из ответа; <c>null</c> — её нет
    /// или резолверы не ответили.
    /// </summary>
    /// <remarks>
    /// Нужна ради ECH (<see cref="EchRecord"/>). Спрашиваются те же резолверы
    /// по очереди; записи HTTPS подменять некому, и первый ответ — ответ.
    /// </remarks>
    internal static async Task<string?> HttpsRecordAsync(
        string host,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out _))
            return null;

        foreach (var endpoint in Endpoints)
        {
            try
            {
                using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                step.CancelAfter(PerEndpointTimeout);

                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{endpoint}?name={Uri.EscapeDataString(host)}&type=HTTPS");

                request.Headers.Accept.Add(new("application/dns-json"));

                using var response = await http.SendAsync(request, step.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    continue;

                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(step.Token).ConfigureAwait(false));

                // Код 0 без записи — ответ «записи нет», дальше спрашивать незачем.
                if (!document.RootElement.TryGetProperty("Status", out var status) || status.GetInt32() != 0)
                    continue;

                if (!document.RootElement.TryGetProperty("Answer", out var answers))
                    return null;

                foreach (var answer in answers.EnumerateArray())
                {
                    if (answer.TryGetProperty("type", out var type) && type.GetInt32() == 65
                        && answer.TryGetProperty("data", out var data))
                    {
                        return data.GetString();
                    }
                }

                return null;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Один резолвер не отвечает — спрашиваем следующего.
            }
        }

        return null;
    }

    /// <summary>
    /// Все адреса имени, какие удалось собрать у разных резолверов.
    /// </summary>
    /// <remarks>
    /// Перебор нужен потому, что «честный ответ» — не одно число. Сеть
    /// доставки держит десятки шардов, часть их отвечает, часть нет, и какой
    /// достанется — зависит от того, кого спросили. Ровно так нашёлся рабочий
    /// адрес для <c>image.tmdb.org</c>: один резолвер отдал петлю, другой —
    /// шард, который вернул постер с кодом 200.
    /// </remarks>
    public static async Task<IReadOnlyList<string>> CandidatesAsync(
        string host,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
            return [literal.ToString()];

        var found = new List<string>();

        foreach (var endpoint in Endpoints)
        {
            try
            {
                using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                step.CancelAfter(PerEndpointTimeout);

                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{endpoint}?name={Uri.EscapeDataString(host)}&type=A");

                request.Headers.Accept.Add(new("application/dns-json"));

                using var response = await http.SendAsync(request, step.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    continue;

                var json = await response.Content.ReadAsStringAsync(step.Token).ConfigureAwait(false);

                foreach (var address in AllAddresses(json))
                {
                    if (!IsStub(address) && !found.Contains(address, StringComparer.Ordinal))
                        found.Add(address);
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        // И обычный DNS по TCP — мимо туннеля, разом ко всем. Там, где
        // шифрованный DNS режут по имени (август 2026), выше не ответит
        // никто, и без этого автоподбору не из чего было бы выбирать.
        foreach (var address in await TcpAddressesAsync(host, cancellationToken).ConfigureAwait(false))
        {
            if (!found.Contains(address, StringComparer.Ordinal))
                found.Add(address);
        }

        return found;
    }

    /// <summary>Резолверы для запроса по TCP, порт 53.</summary>
    /// <remarks>8.8.4.4, а не 8.8.8.8: первый оставлен операторами открытым (см. AppSettings.GoogleDns).</remarks>
    private static readonly string[] TcpServers = ["8.8.4.4", "1.1.1.1", "9.9.9.9"];

    /// <summary>Адреса имени от обычного DNS по TCP; петля и нуль отброшены.</summary>
    internal static async Task<IReadOnlyList<string>> TcpAddressesAsync(string host, CancellationToken cancellationToken)
    {
        var nic = DnsSurvey.PhysicalInterface();

        var answers = await Task.WhenAll(TcpServers.Select(server =>
            DnsSurvey.TcpAsync(server, host, DnsWire.TypeA, nic, cancellationToken)));

        return answers
            .Where(a => a is { Code: 0 })
            .SelectMany(a => a!.Addresses)
            .Select(a => a.ToString())
            .Where(a => !IsStub(a))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Все записи A из ответа.</summary>
    internal static IEnumerable<string> AllAddresses(string json)
    {
        JsonDocument document;

        try { document = JsonDocument.Parse(json); }
        catch (JsonException) { yield break; }

        using (document)
        {
            if (!document.RootElement.TryGetProperty("Answer", out var answers)
                || answers.ValueKind != JsonValueKind.Array)
            {
                yield break;
            }

            foreach (var answer in answers.EnumerateArray())
            {
                if (answer.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.Number
                    && type.GetInt32() == 1
                    && answer.TryGetProperty("data", out var data)
                    && IPAddress.TryParse(data.GetString(), out var address))
                {
                    yield return address.ToString();
                }
            }
        }
    }

    /// <summary>
    /// Отвечает ли адрес за это имя на самом деле.
    /// </summary>
    /// <remarks>
    /// Порт мало что доказывает: у сетей доставки он открыт и у шардов,
    /// которые ничего не отдают. Проверяется рукопожатие с нужным именем
    /// и ответ на запрос — только это отличает рабочий адрес от живого.
    /// </remarks>
    public static async Task<bool> ServesAsync(
        string address,
        string host,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(host) || host.AsSpan().ContainsAny('\r', '\n'))
                return false;

            using var client = new System.Net.Sockets.TcpClient();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(6));

            await client.ConnectAsync(address, 443, budget.Token);

            // Проверка сертификата обязательна: иначе заглушка провайдера или чужой узел
            // на порту 443 прошёл бы проверку и попал в hosts в качестве пина.
            using var ssl = new System.Net.Security.SslStream(
                client.GetStream(), leaveInnerStreamOpen: false);

            await ssl.AuthenticateAsClientAsync(
                new System.Net.Security.SslClientAuthenticationOptions { TargetHost = host },
                budget.Token);

            var request = System.Text.Encoding.ASCII.GetBytes(
                $"HEAD / HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n");

            await ssl.WriteAsync(request, budget.Token);

            var buffer = new byte[128];
            int read = await ssl.ReadAsync(buffer, budget.Token);

            return read > 0
                && System.Text.Encoding.ASCII.GetString(buffer, 0, read).StartsWith("HTTP/", StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Первая запись A из ответа; тип 1 по RFC 1035.</summary>
    internal static string? FirstAddress(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);

            if (!document.RootElement.TryGetProperty("Answer", out var answers)
                || answers.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var answer in answers.EnumerateArray())
            {
                // Ответ бывает цепочкой из CNAME и лишь в конце — адресом.
                // Берём первую запись типа A, а не первую вообще: иначе
                // в конфиг уехало бы имя вместо адреса.
                if (answer.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.Number
                    && type.GetInt32() == 1
                    && answer.TryGetProperty("data", out var data)
                    && IPAddress.TryParse(data.GetString(), out var address))
                {
                    return address.ToString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using NetZapret.Core;

namespace NetZapret.Subscriptions;

/// <summary>
/// Панель подписки мимо туннеля — когда через туннель она не ответила.
/// </summary>
/// <remarks>
/// <para>
/// Отчёт DxHell 27.10: две подписки из трёх с 26.10 читались только из запаса —
/// «панель не ответила за 12 с». У одной панель на hynet.click, а у человека
/// своё правило <c>*.hynet.click → VPN</c>: запрос уходил в туннель, туннель
/// лежал на сервере из того самого устаревшего запаса, и подписка, которая
/// могла бы его починить, не обновлялась. Порочный круг.
/// </para>
/// <para>
/// Понять, что запрос ушёл в туннель, можно по ответу системы на имя: движок
/// отдаёт именам «через VPN» подставные адреса (198.18.0.0/15, fc00::/18).
/// Тогда — ещё раз: настоящий адрес по DoH, соединение привязано к физическому
/// адаптеру (<see cref="PhysicalNetwork.Interface"/>, IP_UNICAST_IF — тот же
/// способ, что у проб проверки блокировок), имя — в SNI и Host, как было.
/// Сперва туннель, потом напрямую: правило человек ставил не зря — панель
/// может быть закрыта у провайдера.
/// </para>
/// <para>
/// Не проверено вживую: ответит ли панель DxHell напрямую, неизвестно.
/// В 21:06:57 она не ответила и при остановленных движках — но остановка
/// шла 14 с, и туннель мог быть ещё жив.
/// </para>
/// </remarks>
internal static class PanelBypass
{
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Цепочка DoH-резолверов по IP для обхода туннеля: если Cloudflare (1.1.1.1)
    /// и Google (8.8.4.4) закрыты у провайдера, пробуем AdGuard (94.140.14.14),
    /// резервный Cloudflare (1.0.0.1) и Quad9 (9.9.9.9:5053).
    /// Живой замер 24.12: 94.140.14.14 и 1.0.0.1 отвечают application/dns-json на 443
    /// за 0,08–0,14 с, тогда как 9.9.9.9:5053 давал таймаут.
    /// </summary>
    internal static readonly (string Address, int Port, string Path)[] DohServers =
    [
        ("1.1.1.1", 443, "/dns-query"),
        ("8.8.4.4", 443, "/resolve"),
        ("94.140.14.14", 443, "/resolve"),
        ("1.0.0.1", 443, "/dns-query"),
        ("9.9.9.9", 5053, "/dns-query"),
    ];

    /// <summary>
    /// Мог ли запрос уйти в туннель: либо поднят наш TUN-адаптер (в полном
    /// перехвате туда попадают и настоящие адреса, и голые IP), либо система
    /// отдала имени подставной адрес движка.
    /// </summary>
    public static async Task<bool> TunnelledAsync(string host, CancellationToken cancellationToken)
    {
        if (PhysicalNetwork.TunnelActive())
            return true;

        if (IPAddress.TryParse(host, out _))
            return false;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ResolveTimeout);

            var addresses = await Dns.GetHostAddressesAsync(host, timeout.Token).ConfigureAwait(false);
            return addresses.Length > 0 && addresses.All(IsFake);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Подставной адрес движка: 198.18.0.0/15 или fc00::/18.</summary>
    internal static bool IsFake(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out _))
            return false;

        return address.AddressFamily == AddressFamily.InterNetwork
            ? bytes[0] == 198 && (bytes[1] & 0xFE) == 18
            : bytes[0] == 0xFC && bytes[1] == 0x00 && (bytes[2] & 0xC0) == 0;
    }

    /// <summary>
    /// Клиент мимо туннеля; <c>null</c> — физического адаптера нет, идти некуда.
    /// </summary>
    public static HttpClient? Client(TimeSpan timeout)
    {
        if (PhysicalNetwork.Interface() is not { } nic)
            return null;

        return new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = timeout,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var address = await ResolveAsync(context.DnsEndPoint.Host, nic, cancellationToken).ConfigureAwait(false)
                    ?? throw new HttpRequestException($"имя {context.DnsEndPoint.Host} мимо туннеля не разрешилось");

                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

                try
                {
                    Bind(socket, nic);
                    await socket.ConnectAsync(address, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        })
        {
            Timeout = timeout,
        };
    }

    /// <summary>Настоящий адрес IPv4 по DoH, мимо туннеля и с запасными резолверами.</summary>
    private static async Task<IPAddress?> ResolveAsync(string host, int nic, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
            return literal;

        foreach (var (server, port, path) in DohServers)
        {
            if (await QueryDohAsync(server, port, path, host, nic, cancellationToken).ConfigureAwait(false) is { } address)
                return address;
        }

        return null;
    }

    private static async Task<IPAddress?> QueryDohAsync(
        string server, int port, string path, string host, int nic, CancellationToken cancellationToken)
    {
        using var doh = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (_, token) =>
            {
                var ip = IPAddress.Parse(server);
                var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

                try
                {
                    Bind(socket, nic);
                    await socket.ConnectAsync(ip, port, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        })
        {
            Timeout = ResolveTimeout,
            MaxResponseContentBufferSize = 64 * 1024,
        };

        doh.DefaultRequestHeaders.Accept.Add(new("application/dns-json"));

        try
        {
            var authority = port == 443 ? server : $"{server}:{port}";
            using var answer = await doh.GetFromJsonAsync<JsonDocument>(
                $"https://{authority}{path}?name={Uri.EscapeDataString(host)}&type=A", cancellationToken).ConfigureAwait(false);

            if (answer is null || !answer.RootElement.TryGetProperty("Answer", out var records))
                return null;

            foreach (var record in records.EnumerateArray())
            {
                if (record.TryGetProperty("data", out var data)
                    && IPAddress.TryParse(data.GetString(), out var address)
                    && address.AddressFamily == AddressFamily.InterNetwork)
                {
                    return address;
                }
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
        }

        return null;
    }

    /// <summary>IP_UNICAST_IF / IPV6_UNICAST_IF: исходящие сокета — через этот адаптер.</summary>
    private static void Bind(Socket socket, int nic) =>
        PhysicalNetwork.BindSocket(socket, nic);
}

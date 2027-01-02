using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetZapret.Core.Platform;

namespace NetZapret.Proxy;

/// <summary>
/// Читает адреса резолверов, настроенных в системе.
/// </summary>
/// <remarks>
/// Только чтение: настройки DNS не меняются. Адреса нужны, чтобы при
/// выборочном перехвате завести в туннель сами запросы DNS — иначе fakeip
/// нечего подменять.
/// </remarks>
public static class SystemResolvers
{
    /// <summary>
    /// Признаки собственного туннельного адаптера в описании драйвера.
    /// </summary>
    private static readonly string[] TunnelMarkers = ["sing-tun", "wintun", "netzapret"];

    /// <summary>
    /// Возвращает адреса резолверов активных интерфейсов в виде префиксов.
    /// </summary>
    /// <remarks>
    /// Собственный TUN пропускается намеренно. Его резолвер живёт внутри
    /// туннеля, и заведя этот адрес в перехват, мы получили бы петлю:
    /// запрос к резолверу туннеля отправлялся бы в тот же туннель.
    /// Адаптер вдобавок может остаться поднятым после жёсткой остановки,
    /// и тогда его DNS попадёт в выборку, даже когда sing-box не работает.
    /// </remarks>
    public static IReadOnlyList<string> Discover()
    {
        if (PlatformServices.Dns is { } platformDns)
            return platformDns.DiscoverSystemResolvers();

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        NetworkInterface[] adapters;
        try
        {
            adapters = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return result;
        }

        foreach (var adapter in adapters)
        {
            try
            {
                if (adapter.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                if (IsOwnTunnel(adapter))
                    continue;

                foreach (var address in adapter.GetIPProperties().DnsAddresses)
                {
                    if (IsIgnoredResolverAddress(address))
                        continue;

                    var cidr = ToPrefix(address);

                    if (seen.Add(cidr))
                        result.Add(cidr);
                }
            }
            catch (NetworkInformationException)
            {
                // Адаптер исчез или перестраивается — пропускаем его, не роняя остальные.
            }
        }

        return result;
    }

    /// <summary>
    /// Адреса DNS, которые нельзя заводить в <c>route_address</c> туннеля:
    /// петля (<c>127.0.0.0/8</c>, <c>::1</c>, а также IPv4-mapped IPv6 вроде
    /// <c>::ffff:127.0.2.2</c> от Cloudflare WARP — отчёт NZ-75EDC3, 25.12),
    /// пустые и широковещательные адреса (<c>0.0.0.0</c>, <c>::</c>,
    /// <c>255.255.255.255</c> — отчёт NZ-1671B9, 16.12), а также заглушки
    /// Windows без IPv6 DNS (<c>fec0:0:0:ffff::1..3</c>).
    /// </summary>
    internal static bool IsIgnoredResolverAddress(IPAddress address)
    {
        if (IsLoopbackAddress(address))
            return true;

        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (normalized.Equals(IPAddress.Any)
            || normalized.Equals(IPAddress.IPv6Any)
            || normalized.Equals(IPAddress.Broadcast))
        {
            return true;
        }

        return IsWindowsSiteLocalDns(address);
    }

    /// <summary>
    /// Является ли адрес петлёй (<c>127.0.0.0/8</c>, <c>::1</c>) — включая
    /// IPv4-mapped IPv6 вроде <c>::ffff:127.0.2.2</c>, которые Cloudflare WARP
    /// прописывает в DNS адаптера Windows (отчёт NZ-75EDC3, 25.12):
    /// стандартный <see cref="IPAddress.IsLoopback"/> для IPv4-mapped IPv6
    /// возвращает <c>false</c>.
    /// </summary>
    internal static bool IsLoopbackAddress(IPAddress address) =>
        IPAddress.IsLoopback(address)
        || (address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4()));

    /// <summary>
    /// Является ли адрес локальным DNS-прокси Cloudflare WARP (<c>127.0.2.2</c> / <c>127.0.2.3</c>,
    /// включая IPv4-mapped IPv6 <c>::ffff:127.0.2.2</c> / <c>::ffff:127.0.2.3</c>).
    /// </summary>
    public static bool IsWarpLoopbackDns(IPAddress address)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (normalized.AddressFamily != AddressFamily.InterNetwork)
            return false;

        Span<byte> b = stackalloc byte[4];
        return normalized.TryWriteBytes(b, out int written)
            && written == 4
            && b[0] == 127 && b[1] == 0 && b[2] == 2 && (b[3] == 2 || b[3] == 3);
    }

    /// <summary>Строковая перегрузка <see cref="IsWarpLoopbackDns(IPAddress)"/> (принимает адрес или префикс).</summary>
    public static bool IsWarpLoopbackDnsAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return false;

        int slash = address.IndexOf('/');
        var host = (slash > 0 ? address[..slash] : address).Trim();
        return IPAddress.TryParse(host, out var ip) && IsWarpLoopbackDns(ip);
    }

    /// <summary>
    /// Возвращает нормализованные адреса локальных DNS-прокси на петле (<c>127.x.x.x</c>, <c>::1</c>),
    /// прописанные в DNS активных не-туннельных адаптеров Windows (например <c>127.0.2.2</c>/<c>127.0.2.3</c>
    /// у Cloudflare WARP или <c>127.0.0.1</c> у AdGuard/YogaDNS/Simple DNSCrypt).
    /// </summary>
    public static IReadOnlyList<string> DiscoverLoopbackResolvers()
    {
        var raw = new List<IPAddress>();

        NetworkInterface[] adapters;
        try
        {
            adapters = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return [];
        }

        foreach (var adapter in adapters)
        {
            try
            {
                if (adapter.OperationalStatus != OperationalStatus.Up
                    || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback
                    || IsOwnTunnel(adapter))
                {
                    continue;
                }

                foreach (var address in adapter.GetIPProperties().DnsAddresses)
                    raw.Add(address);
            }
            catch (NetworkInformationException)
            {
            }
        }

        return ExtractLoopbackResolvers(raw);
    }

    /// <summary>
    /// Отбирает и дедуплицирует адреса петли (разворачивая IPv4-mapped IPv6 вроде
    /// <c>::ffff:127.0.2.2</c> в <c>127.0.2.2</c>) с сохранением порядка.
    /// </summary>
    internal static IReadOnlyList<string> ExtractLoopbackResolvers(IEnumerable<IPAddress> addresses)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var address in addresses)
        {
            if (!IsLoopbackAddress(address))
                continue;

            var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            var text = normalized.AddressFamily == AddressFamily.InterNetworkV6
                ? new IPAddress(normalized.GetAddressBytes()).ToString()
                : normalized.ToString();

            if (seen.Add(text))
                result.Add(text);
        }

        return result;
    }

    /// <summary>
    /// Устаревшие site-local адреса DNS по умолчанию Windows (<c>fec0:0:0:ffff::1/2/3</c>),
    /// которые ОС подставляет интерфейсам без настроенного IPv6-резолвера.
    /// </summary>
    internal static bool IsWindowsSiteLocalDns(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return false;

        Span<byte> b = stackalloc byte[16];
        if (!address.TryWriteBytes(b, out int written) || written != 16)
            return false;

        return b[0] == 0xFE && b[1] == 0xC0
            && b[2] == 0x00 && b[3] == 0x00 && b[4] == 0x00 && b[5] == 0x00
            && b[6] == 0xFF && b[7] == 0xFF;
    }

    /// <summary>
    /// Ждёт появления хотя бы одного системного резолвера (поднятие Wi-Fi/Ethernet
    /// после входа в Windows) не дольше <paramref name="timeout"/>.
    /// </summary>
    /// <remarks>
    /// Если сеть уже готова — возвращает сразу без ожидания. При холодном автозапуске
    /// до поднятия USB Wi-Fi или виртуального адаптера (отчёт 06.12) конфиг гибрида
    /// раньше собирался с пустым списком резолверов, а «Защита от утечки DNS» потом
    /// резала запросы к появившимся позже DNS мимо туннеля.
    /// </remarks>
    public static async Task<IReadOnlyList<string>> WaitForAnyAsync(
        TimeSpan timeout,
        TimeSpan pollInterval,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<string>>? discover = null)
    {
        var probe = discover ?? Discover;
        var found = probe();

        if (found.Count > 0 || timeout <= TimeSpan.Zero)
            return found;

        var step = pollInterval > TimeSpan.Zero ? pollInterval : TimeSpan.FromMilliseconds(250);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        while (clock.Elapsed < timeout)
        {
            var remaining = timeout - clock.Elapsed;
            var wait = remaining < step ? remaining : step;

            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);

            found = probe();

            if (found.Count > 0)
                return found;
        }

        return found;
    }

    /// <summary>
    /// Резолверы системы, которых нет в <c>route_address</c> действующего конфига TUN;
    /// пусто, если конфиг забирает весь трафик или все резолверы уже заведены в туннель.
    /// </summary>
    public static IReadOnlyList<string> MissedByConfig(
        string configPath,
        Func<IReadOnlyList<string>>? discover = null)
    {
        var (routes, _) = TunnelEndpoints.TunRoutes(configPath);

        if (routes is null || routes.Count == 0)
            return [];

        var discovered = (discover ?? Discover)();

        // Если TUN собран без IPv6 (TunnelIpv6=Off или нет IPv6 в системе),
        // IPv6-резолверы в route_address намеренно не заводились — считать их
        // «пропущенными» означало бы бесконечный ложный перезапуск и ошибку в Doctor.
        var tunAddresses = TunnelEndpoints.TunAddresses(configPath);
        bool tunIpv4Only = tunAddresses.Count > 0 && tunAddresses.All(a => a.AddressFamily == AddressFamily.InterNetwork);

        if (tunIpv4Only)
            discovered = discovered.Where(r => !r.Contains(':')).ToList();

        return TunnelNameCheck.Outside(discovered, routes);
    }

    /// <summary>
    /// Адрес резолвера префиксом — без номера адаптера.
    /// </summary>
    /// <remarks>
    /// У link-local IPv6 (резолвер роутера, <c>fe80::…</c>) <c>ToString</c>
    /// дописывает номер адаптера: <c>fe80::f2b4:d2ff:fec8:b5e6%6</c>. sing-box
    /// такой префикс не принимает — «IPv6 zones cannot be present in a
    /// prefix» — и отвергает весь конфиг: туннель не поднимался вовсе
    /// (обсуждение #5, 25.09). Номер отрезается, адрес остаётся, и маршрут
    /// через TUN конфиг ставит. Но запрос к link-local адресу Windows шлёт
    /// с номером адаптера — по устройству IPv6, в тот адаптер, мимо маршрутов,
    /// и тогда движок его не видит (не замерено: у владельца такого резолвера
    /// нет; прежде здесь стояло, что запрос заводится в туннель, — не проверялось).
    /// «Диагностика» называет такой резолвер, когда имя «через VPN» получает
    /// настоящий адрес (<see cref="TunnelNameCheck.IsLinkLocal"/>).
    /// </remarks>
    public static string ToPrefix(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return $"{new IPAddress(address.GetAddressBytes())}/128";

        return $"{address}/32";
    }

    internal static bool IsOwnTunnel(NetworkInterface adapter)
    {
        foreach (var marker in TunnelMarkers)
        {
            if (adapter.Description.Contains(marker, StringComparison.OrdinalIgnoreCase)
                || adapter.Name.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

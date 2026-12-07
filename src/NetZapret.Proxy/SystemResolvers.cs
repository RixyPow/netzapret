using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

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
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up)
                continue;

            if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            if (IsOwnTunnel(adapter))
                continue;

            foreach (var address in adapter.GetIPProperties().DnsAddresses)
            {
                // Петлевые резолверы заводить в туннель бессмысленно и опасно:
                // получилась бы петля через собственный процесс.
                if (IPAddress.IsLoopback(address))
                    continue;

                var cidr = ToPrefix(address);

                if (seen.Add(cidr))
                    result.Add(cidr);
            }
        }

        return result;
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

        return TunnelNameCheck.Outside((discover ?? Discover)(), routes);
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

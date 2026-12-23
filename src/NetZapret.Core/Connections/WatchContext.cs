using System.Net;
using System.Net.Sockets;
using NetZapret.Core.Rules;

namespace NetZapret.Core.Connections;

/// <summary>Куда в наблюдении ушло соединение.</summary>
/// <remarks>
/// Шире <see cref="RoutingMode"/>: кроме ответа правил тут есть то, что
/// наблюдение знает само, — локальное и соединения движка.
/// </remarks>
public enum WatchRoute
{
    Direct,
    Proxy,
    Desync,

    /// <summary>Домашняя сеть, loopback, мультикаст — правила их не касаются.</summary>
    Local,

    /// <summary>Соединение самого sing-box: к серверу VPN или выход «напрямую» из туннеля.</summary>
    Engine,
}

/// <summary>
/// Что наблюдению известно о движке: подставные адреса и серверы VPN.
/// </summary>
/// <remarks>
/// <para>
/// Нужен затем, что правила (<see cref="RuleEngine"/>) про движок не знают.
/// Замер 10.10 у владельца, 301 соединение: api.anthropic.com записан
/// «туннель» 18 раз (подставной 198.18.0.11) и «напрямую, локальная сеть»
/// 13 раз (подставной <c>[fc00::b]</c> — правила считают весь fc00::/7
/// домашней сетью), а маршрут Windows вёл оба в <c>netzapret0</c>.
/// sing-box.exe к серверу VPN — «десинк» 29 раз; мультикаст Spotify, Steam
/// и ChatGPT — тоже «десинк».
/// </para>
/// <para>
/// Подставной адрес — единственное, что наблюдение знает о маршруте точно:
/// движок выдаёт его только именам, идущим через VPN.
/// </para>
/// </remarks>
public sealed class WatchContext
{
    /// <summary>Программы движка: их соединения правилами не судятся.</summary>
    private static readonly HashSet<string> EngineProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "sing-box.exe",
        "tg-ws-proxy.exe",
        "dnscrypt-proxy.exe",
    };

    private readonly CidrLookup _fake;
    private readonly bool _hasFake;
    private readonly HashSet<IPAddress> _servers;

    /// <summary>Сети, которые забирает TUN; <c>null</c> — неизвестно или всё.</summary>
    private readonly CidrLookup? _tunRoutes;

    /// <summary>Сети, выведенные из TUN (<c>route_exclude_address</c>).</summary>
    private readonly CidrLookup _tunExcluded;

    /// <param name="fakeRanges">Диапазоны подставных адресов движка (<c>inet4_range</c>, <c>inet6_range</c>).</param>
    /// <param name="servers">Адреса серверов VPN из конфига движка.</param>
    /// <param name="tunRoutes">
    /// Что забирает выборочный TUN (<c>route_address</c>); <c>null</c> — не судить,
    /// мимо ли туннеля соединение: перехват полный или о нём ничего не известно.
    /// </param>
    /// <param name="tunExcluded">Что из TUN выведено (<c>route_exclude_address</c>).</param>
    /// <param name="fakeForEveryName">
    /// Движок отдаёт подставной адрес любому имени («Туннель»): тогда подставной
    /// адрес значит только «через движок», а путь решают правила по имени.
    /// </param>
    public WatchContext(
        IEnumerable<string> fakeRanges,
        IEnumerable<IPAddress> servers,
        IEnumerable<string>? tunRoutes = null,
        IEnumerable<string>? tunExcluded = null,
        bool fakeForEveryName = false)
    {
        var fake = Ranges(fakeRanges);
        _hasFake = fake.Count > 0;
        _fake = CidrLookup.Build(fake);
        _servers = servers.Select(Normal).ToHashSet();
        _tunRoutes = tunRoutes is null ? null : CidrLookup.Build(Ranges(tunRoutes));
        _tunExcluded = CidrLookup.Build(Ranges(tunExcluded ?? []));
        FakeForEveryName = fakeForEveryName;
    }

    /// <summary>
    /// Подставной адрес у всех имён, не только у «через VPN»
    /// (<c>TunnelEndpoints.FakeForEveryName</c>).
    /// </summary>
    public bool FakeForEveryName { get; }

    private static List<IpCidrRange> Ranges(IEnumerable<string> cidrs) => cidrs
        .Select(r => { try { return IpCidrRange.Parse(r); } catch (RuleConfigurationException) { return null; } })
        .OfType<IpCidrRange>()
        .ToList();

    /// <summary>Без движка: ни подставных адресов, ни серверов.</summary>
    public static WatchContext None { get; } = new([], []);

    public bool IsFake(IPAddress address) => _fake.Contains(Normal(address));

    /// <summary>
    /// Уходит ли соединение с этим адресом мимо выборочного TUN.
    /// </summary>
    /// <remarks>
    /// Обсуждение №55 (05.11): при YogaDNS имя 2ip.io по правилу «через VPN»
    /// получило настоящий 188.40.167.81, а не подставной, и наблюдение писало
    /// «туннель» по ответу правил, хотя адрес в TUN не попадал вовсе. Подставной
    /// адрес TUN забирает всегда; настоящий — только когда он в его сетях
    /// (правила по адресу, пины, резолверы) и не выведен из них.
    /// </remarks>
    public bool BypassesTun(IPAddress address)
    {
        if (_tunRoutes is null || !_hasFake)
            return false;

        address = Normal(address);

        return !_tunRoutes.Contains(address) || _tunExcluded.Contains(address);
    }

    public bool IsServer(IPAddress address) => _servers.Contains(Normal(address));

    public static bool IsEngine(string? executableName) => executableName is not null && EngineProcesses.Contains(executableName);

    public static bool IsTgProxy(string? executableName) =>
        string.Equals(executableName, "tg-ws-proxy.exe", StringComparison.OrdinalIgnoreCase);

    public static bool IsDnsCrypt(string? executableName) =>
        string.Equals(executableName, "dnscrypt-proxy.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>Мультикаст и широковещание — поиск устройств в сети, а не выход наружу.</summary>
    public static bool IsMulticast(IPAddress address)
    {
        address = Normal(address);

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6Multicast;

        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out _))
            return false;

        return bytes[0] is >= 224 and <= 239 || address.Equals(IPAddress.Broadcast);
    }

    private static IPAddress Normal(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>
    /// Слитый отсортированный индекс CIDR для горячего пути ETW:
    /// поиск по IPv4 за O(log N) без выделений вместо линейного сканирования списков TUN.
    /// </summary>
    private sealed class CidrLookup
    {
        private readonly (uint Start, uint End)[] _ipv4;
        private readonly IpCidrRange[] _ipv6;

        private CidrLookup((uint Start, uint End)[] ipv4, IpCidrRange[] ipv6)
        {
            _ipv4 = ipv4;
            _ipv6 = ipv6;
        }

        public static CidrLookup Build(List<IpCidrRange> ranges)
        {
            var ipv4 = new List<(uint Start, uint End)>();
            var ipv6 = new List<IpCidrRange>();

            foreach (var range in ranges)
            {
                if (range.TryGetIpv4Range(out uint start, out uint end))
                    ipv4.Add((start, end));
                else
                    ipv6.Add(range);
            }

            if (ipv4.Count > 1)
            {
                ipv4.Sort((a, b) =>
                {
                    int cmp = a.Start.CompareTo(b.Start);
                    return cmp != 0 ? cmp : b.End.CompareTo(a.End);
                });

                var merged = new List<(uint Start, uint End)>(ipv4.Count);

                foreach (var (s, e) in ipv4)
                {
                    if (merged.Count == 0)
                    {
                        merged.Add((s, e));
                        continue;
                    }

                    var last = merged[^1];

                    if (last.End == uint.MaxValue || s <= last.End || s <= last.End + 1)
                    {
                        if (e > last.End)
                            merged[^1] = (last.Start, e);
                    }
                    else
                    {
                        merged.Add((s, e));
                    }
                }

                ipv4 = merged;
            }

            return new CidrLookup(ipv4.ToArray(), ipv6.ToArray());
        }

        public bool Contains(IPAddress address)
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                if (_ipv4.Length == 0)
                    return false;

                Span<byte> bytes = stackalloc byte[4];
                if (!address.TryWriteBytes(bytes, out int len) || len != 4)
                    return false;

                uint target = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes);
                int lo = 0;
                int hi = _ipv4.Length - 1;

                while (lo <= hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    var (start, end) = _ipv4[mid];

                    if (target < start)
                        hi = mid - 1;
                    else if (target > end)
                        lo = mid + 1;
                    else
                        return true;
                }

                return false;
            }

            for (int i = 0; i < _ipv6.Length; i++)
            {
                if (_ipv6[i].Contains(address))
                    return true;
            }

            return false;
        }
    }
}

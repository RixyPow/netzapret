using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace NetZapret.Proxy;

/// <summary>
/// Адреса серверов туннеля из его конфига — чтобы вывести их из перехвата десинка.
/// </summary>
/// <remarks>
/// <para>
/// Замер владельца 30.09, A/B/A через вход проверки туннеля (Эстония, VLESS
/// на 443): с поднятым десинком скачивание 14,6 / 15,2 / 15,4 Мбит/с, отдача
/// 1,3 / 1,4 / 1,3, задержка 0,27 / 0,25 / 0,27 с; без десинка — 149,3
/// и 24,1 Мбит/с, 0,12 с. winws2 при этом занимал 88–98 % одного ядра,
/// а он однопоточный. Пресет перехватывает весь исходящий TCP на 443–65535,
/// и соединение самого туннеля с сервером шло через winws2 пакет за пакетом.
/// Десинку в нём делать нечего: ни адреса серверов, ни их имена не лежат
/// ни в одном его списке (проверено в тот же день).
/// </para>
/// <para>
/// Имя сервера вместо адреса разрешается здесь же, всё разом и с общим
/// коротким сроком: адрес нужен до запуска winws2, а зависший резолвер
/// не должен держать запуск десинка. Не разрешилось — сервер остаётся
/// в перехвате, как было до 30.09.
/// </para>
/// <para>
/// Не проверено: сервер за CDN. Его имя разрешается в общий адрес CDN, и вместе
/// с туннелем из перехвата уйдут чужие сайты на том же адресе. У владельца все
/// серверы заданы адресами, и проверить это было не на чем.
/// </para>
/// </remarks>
/// <summary>TCP-серверы из конфига sing-box (разрешённые адреса и уникальные TCP-порты).</summary>
public sealed record TunnelTcpTargets(IReadOnlyList<IPAddress> Addresses, IReadOnlyList<int> Ports);

public static class TunnelEndpoints
{
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SystemLookupTimeout = TimeSpan.FromMilliseconds(1500);
    private const int MaxResolvedHosts = 64;

    private static readonly HttpClient FallbackHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        UseProxy = false,
    });

    private sealed record ConfigSnapshot(
        string? FakeRange,
        IReadOnlyList<string> FakeRanges,
        bool FakeForEveryName,
        IReadOnlyList<string>? TunRoutes,
        IReadOnlyList<string> TunExcluded,
        IReadOnlyList<IPAddress> TunAddresses,
        bool HasProxyExits,
        IReadOnlySet<string> ServerTags);

    private static readonly object SnapshotGate = new();
    private static string? _snapshotPath;
    private static DateTime _snapshotWriteUtc;
    private static long _snapshotLength;
    private static ConfigSnapshot? _snapshotValue;

    /// <summary>Сбрасывает кэш снимка конфига после перезаписи <c>singbox.json</c>.</summary>
    public static void Invalidate(string? configPath = null)
    {
        lock (SnapshotGate)
        {
            if (configPath is null || string.Equals(_snapshotPath, Path.GetFullPath(configPath), StringComparison.OrdinalIgnoreCase))
            {
                _snapshotPath = null;
                _snapshotValue = null;
            }
        }
    }

    private static ConfigSnapshot? ReadSnapshot(string configPath)
    {
        try
        {
            var full = Path.GetFullPath(configPath);
            var info = new FileInfo(full);

            if (!info.Exists)
                return null;

            bool cacheable = (DateTime.UtcNow - info.LastWriteTimeUtc) > TimeSpan.FromSeconds(2);

            if (cacheable)
            {
                lock (SnapshotGate)
                {
                    if (_snapshotValue is not null
                        && string.Equals(_snapshotPath, full, StringComparison.OrdinalIgnoreCase)
                        && _snapshotWriteUtc == info.LastWriteTimeUtc
                        && _snapshotLength == info.Length)
                    {
                        return _snapshotValue;
                    }
                }
            }

            var root = JsonNode.Parse(Core.AtomicFile.ReadAllTextWithRetry(full, attempts: 3, delayMs: 15));
            var dnsServers = (root?["dns"]?["servers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var fakeServers = dnsServers.Where(s => (string?)s["type"] == "fakeip").ToList();

            var fakeRange = fakeServers
                .Select(s => (string?)s["inet4_range"])
                .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));

            var fakeRanges = fakeServers
                .SelectMany(s => new[] { (string?)s["inet4_range"], (string?)s["inet6_range"] })
                .OfType<string>()
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Distinct()
                .ToList();

            var dnsRules = (root?["dns"]?["rules"] as JsonArray ?? []).OfType<JsonObject>();
            bool fakeForAll = dnsRules.Any(r => (string?)r["server"] == "fake"
                && !r.ContainsKey("domain") && !r.ContainsKey("domain_suffix")
                && !r.ContainsKey("domain_regex") && !r.ContainsKey("domain_keyword")
                && !r.ContainsKey("rule_set"));

            var inbounds = (root?["inbounds"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var tunInbounds = inbounds.Where(i => (string?)i["type"] == "tun").ToList();
            var firstTun = tunInbounds.FirstOrDefault();

            static List<string> Cidrs(JsonNode? node) =>
                [.. (node as JsonArray ?? []).Select(n => (string?)n).OfType<string>().Where(c => !string.IsNullOrWhiteSpace(c))];

            IReadOnlyList<string>? routes = null;
            IReadOnlyList<string> excluded = [];

            if (firstTun is not null)
            {
                var r = Cidrs(firstTun["route_address"]);
                routes = r.Count > 0 ? r : null;
                excluded = Cidrs(firstTun["route_exclude_address"]);
            }

            var addresses = tunInbounds
                .SelectMany(i => i["address"] as JsonArray ?? [])
                .Select(a => ((string?)a)?.Split('/')[0])
                .Select(a => IPAddress.TryParse(a, out var address) ? address : null)
                .OfType<IPAddress>()
                .ToList();

            var outbounds = (root?["outbounds"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var endpoints = (root?["endpoints"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var serverTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var endpoint in endpoints)
            {
                if ((string?)endpoint["tag"] is { Length: > 0 } epTag)
                    serverTags.Add(epTag);
            }

            foreach (var outbound in outbounds)
            {
                if ((string?)outbound["type"] is not { Length: > 0 } t
                    || string.Equals(t, "direct", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t, "block", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t, "dns", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t, "selector", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t, "urltest", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if ((string?)outbound["tag"] is { Length: > 0 } outTag)
                    serverTags.Add(outTag);
            }

            bool hasProxyExits = endpoints.Count > 0
                || outbounds.Any(o => (string?)o["type"] is { Length: > 0 } t
                    && !string.Equals(t, "direct", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(t, "block", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(t, "dns", StringComparison.OrdinalIgnoreCase));

            var snapshot = new ConfigSnapshot(fakeRange, fakeRanges, fakeForAll, routes, excluded, addresses, hasProxyExits, serverTags);

            if (cacheable)
            {
                lock (SnapshotGate)
                {
                    _snapshotPath = full;
                    _snapshotWriteUtc = info.LastWriteTimeUtc;
                    _snapshotLength = info.Length;
                    _snapshotValue = snapshot;
                }
            }

            return snapshot;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Есть ли в собранном конфиге sing-box хотя бы один VPN-выход (помимо <c>direct</c>/<c>block</c>/<c>dns</c>);
    /// <c>null</c> — файл конфига не существует или не прочитался.
    /// </summary>
    /// <remarks>
    /// Отчёт NZ-7C5F6D (14.12): если подписка отдала только заглушку вроде «Limit of devices reached» (0.0.0.0:1),
    /// в старом конфиге оставался один <c>direct</c> без группы выбора — <c>Doctor.TunnelNames</c> ложно винил
    /// сторонний DNS-перехватчик, а сторож бесконечно писал «выход «» не ответил».
    /// </remarks>
    public static bool? TryHasProxyExits(string configPath) =>
        ReadSnapshot(configPath)?.HasProxyExits;

    /// <inheritdoc cref="TryHasProxyExits"/>
    public static bool HasProxyExits(string configPath) =>
        TryHasProxyExits(configPath) == true;

    /// <summary>
    /// Есть ли указанный тег VPN-сервера среди выходов собранного конфига sing-box;
    /// <c>null</c> — конфиг не существует, не прочитался или в нём вовсе нет VPN-выходов.
    /// </summary>
    public static bool? TryHasServer(string configPath, string? serverTag)
    {
        if (string.IsNullOrWhiteSpace(serverTag))
            return null;

        return ReadSnapshot(configPath) is { HasProxyExits: true } snap
            ? snap.ServerTags.Contains(serverTag.Trim())
            : null;
    }

    /// <summary>Адреса серверов из конфига sing-box; не прочитался — пусто.</summary>
    /// <param name="first">
    /// Тег выхода, чей адрес идёт первым, — закреплённый сервер. В фильтр
    /// перехвата помещаются не все адреса, и закреплённый не должен остаться за чертой.
    /// </param>
    public static IReadOnlyList<IPAddress> Read(string configPath, string? first = null) =>
        Read(configPath, first is null ? [] : [first]);

    /// <summary>Адреса серверов из конфига sing-box; не прочитался — пусто.</summary>
    /// <param name="configPath">Конфиг sing-box.</param>
    /// <param name="first">Теги выходов, чьи адреса идут первыми, по порядку (<see cref="Hosts(JsonNode?, IReadOnlyList{string})"/>).</param>
    public static IReadOnlyList<IPAddress> Read(string configPath, IReadOnlyList<string> first) =>
        Read(configPath, first, systemResolve: null, fallbackResolve: null);

    /// <summary>
    /// Разрешённые адреса и TCP-порты только TCP-серверов VPN (VLESS, VMess, Trojan, AnyTLS, Shadowsocks, HTTP/SOCKS)
    /// из конфига sing-box — для опции десинка перед серверами VPN (UDP-протоколы Hysteria/TUIC/WireGuard сюда не попадают).
    /// </summary>
    public static TunnelTcpTargets ReadTcpTargets(string configPath, IReadOnlyList<string>? first = null) =>
        ReadTcpTargets(configPath, first ?? [], systemResolve: null, fallbackResolve: null);

    internal static TunnelTcpTargets ReadTcpTargets(
        string configPath,
        IReadOnlyList<string> first,
        Func<string, CancellationToken, Task<IPAddress[]>>? systemResolve,
        Func<string, CancellationToken, Task<IPAddress[]>>? fallbackResolve)
    {
        JsonNode? config;

        try
        {
            config = JsonNode.Parse(File.ReadAllText(configPath));
        }
        catch (Exception)
        {
            return new TunnelTcpTargets([], []);
        }

        var (hosts, ports) = TcpHostsAndPorts(config, first);
        if (hosts.Count == 0 || ports.Count == 0)
            return new TunnelTcpTargets([], []);

        var addresses = ResolveHosts(hosts, systemResolve, fallbackResolve);
        return new TunnelTcpTargets(addresses, ports);
    }

    /// <summary>
    /// Разрешает серверы с запасным DoH/TCP-резолвом на случай отказа системного DNS
    /// (подмена UDP/53 на НСДИ, кэш fakeip или активный WFP на порт 53).
    /// </summary>
    internal static IReadOnlyList<IPAddress> Read(
        string configPath,
        IReadOnlyList<string> first,
        Func<string, CancellationToken, Task<IPAddress[]>>? systemResolve,
        Func<string, CancellationToken, Task<IPAddress[]>>? fallbackResolve)
    {
        JsonNode? config;

        try
        {
            config = JsonNode.Parse(File.ReadAllText(configPath));
        }
        catch (Exception)
        {
            return [];
        }

        return ResolveHosts(Hosts(config, first), systemResolve, fallbackResolve);
    }

    private static IReadOnlyList<IPAddress> ResolveHosts(
        IReadOnlyList<string> hosts,
        Func<string, CancellationToken, Task<IPAddress[]>>? systemResolve,
        Func<string, CancellationToken, Task<IPAddress[]>>? fallbackResolve)
    {
        // Не оборачиваем budget в using: зависшие фоновые задачи ResolveHostAsync
        // могут ещё обращаться к budget.Token после выхода из Task.WaitAll.
        // Освобождаем CTS только когда все задачи действительно завершатся.
        var budget = new CancellationTokenSource(ResolveTimeout);
        var system = systemResolve ?? Dns.GetHostAddressesAsync;
        var fallback = fallbackResolve ?? ResolveByDohAsync;

        // Порядок серверов сохраняется: готовый адрес — уже решённая задача;
        // число одновременно разрешаемых доменных имён ограничено, чтобы огромная
        // подписка не устраивала шторм сокетов.
        var lookups = new List<Task<IPAddress[]>>();
        int dnsQueued = 0;

        foreach (var host in hosts)
        {
            if (IPAddress.TryParse(host, out var address))
            {
                lookups.Add(Task.FromResult(Usable([address])));
            }
            else if (dnsQueued < MaxResolvedHosts)
            {
                dnsQueued++;
                lookups.Add(ResolveHostAsync(host, system, fallback, budget.Token));
            }
        }

        try
        {
            Task.WaitAll([.. lookups], ResolveTimeout);
        }
        catch (Exception)
        {
            // Не разрешилось — этот сервер десинк по-прежнему видит, и только.
        }
        finally
        {
            budget.Cancel();

            if (lookups.All(t => t.IsCompleted))
                budget.Dispose();
            else
                _ = Task.WhenAll(lookups).ContinueWith(
                    t =>
                    {
                        _ = t.Exception;
                        budget.Dispose();
                    },
                    TaskScheduler.Default);
        }

        return lookups
            .Where(l => l.IsCompletedSuccessfully)
            .SelectMany(l => l.Result)
            .Distinct()
            .ToList();
    }

    private static async Task<IPAddress[]> ResolveHostAsync(
        string host,
        Func<string, CancellationToken, Task<IPAddress[]>> systemResolve,
        Func<string, CancellationToken, Task<IPAddress[]>> fallbackResolve,
        CancellationToken cancellationToken)
    {
        try
        {
            using var systemLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            systemLimit.CancelAfter(SystemLookupTimeout);

            var usable = Usable(await systemResolve(host, systemLimit.Token).ConfigureAwait(false));
            if (usable.Length > 0)
                return usable;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Системный резолвер не ответил или закрыт — пробуем прямой DoH по IP.
        }

        if (cancellationToken.IsCancellationRequested)
            return [];

        try
        {
            return Usable(await fallbackResolve(host, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static async Task<IPAddress[]> ResolveByDohAsync(string host, CancellationToken cancellationToken)
    {
        var text = await DohResolver.ResolveByIpAsync(host, FallbackHttp, cancellationToken).ConfigureAwait(false);
        return IPAddress.TryParse(text, out var address) ? [address] : [];
    }

    private static IPAddress[] Usable(IEnumerable<IPAddress> addresses) =>
        addresses
            .Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a)
            .Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            .Where(a => !IPAddress.IsLoopback(a)
                && !a.Equals(IPAddress.Any)
                && !a.Equals(IPAddress.IPv6Any)
                && !TunnelHealth.IsFakeIp(a))
            .Distinct()
            .ToArray();

    /// <summary>
    /// Диапазон подменных адресов IPv4 из конфига движка; нет его — <c>null</c>.
    /// </summary>
    /// <remarks>
    /// Подменные адреса раздаются только при выборочном перехвате. При полном
    /// их нет, и в туннель идёт всё по настоящим адресам — такое из перехвата
    /// десинка по адресу не вывести.
    /// </remarks>
    public static string? FakeRange(string configPath) =>
        ReadSnapshot(configPath)?.FakeRange;

    /// <summary>
    /// Оба диапазона подставных адресов — IPv4 и IPv6; нет их — пусто.
    /// </summary>
    /// <remarks>
    /// Для наблюдения: IPv6-подставной (<c>fc00::/18</c>) правила считают
    /// домашней сетью, и без него api.anthropic.com через туннель писался
    /// «напрямую» (замер 10.10).
    /// </remarks>
    public static IReadOnlyList<string> FakeRanges(string configPath) =>
        ReadSnapshot(configPath)?.FakeRanges ?? [];

    /// <summary>
    /// Отдаёт ли движок подставной адрес любому имени, а не только именам «через VPN».
    /// </summary>
    /// <remarks>
    /// Так в «Туннеле»: правило DNS без условий по имени — <c>A</c>/<c>AAAA</c>
    /// → <c>fake</c>, — и куда идти, движок решает уже по имени: <c>*.ru</c>
    /// выходит из него напрямую. Наблюдение считало подставной адрес признаком
    /// VPN и писало «туннель» всем российским сайтам (обсуждение №55, 08.11:
    /// 196 строк <c>.ru</c> в журнале наблюдения человека).
    /// </remarks>
    public static bool FakeForEveryName(string configPath) =>
        ReadSnapshot(configPath)?.FakeForEveryName ?? false;

    /// <summary>
    /// Что забирает TUN: сети <c>route_address</c> и <c>route_exclude_address</c>
    /// у входа <c>tun</c>.
    /// </summary>
    /// <returns>
    /// <c>Routes</c> — <c>null</c>, когда сетей нет: тогда TUN забирает всё
    /// (полный перехват) либо конфиг не прочёлся — о маршруте ничего не известно.
    /// </returns>
    /// <remarks>
    /// Для наблюдения (обсуждение №55, 05.11): при выборочном перехвате в TUN
    /// попадают только эти сети, и соединение по правилу «через VPN» с настоящим
    /// адресом вне них уходит мимо туннеля — имя получило адрес не от движка.
    /// </remarks>
    public static (IReadOnlyList<string>? Routes, IReadOnlyList<string> Excluded) TunRoutes(string configPath) =>
        ReadSnapshot(configPath) is { } snap ? (snap.TunRoutes, snap.TunExcluded) : (null, []);

    /// <summary>
    /// Адреса нашего TUN (<c>address</c> у входа <c>tun</c>) — без длины префикса.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Пакет с таким адресом источника идёт в туннель, с таким назначением —
    /// из него. WinDivert снимает их на адаптере TUN, и при полном перехвате
    /// (правило для программы) winws2 видел каждое соединение дважды: по дороге
    /// в TUN с настоящим адресом назначения и на выходе из sing-box.
    /// </para>
    /// <para>
    /// Замер 01.10 у владельца (полный перехват — правила Telegram.exe
    /// и ChatGPT.exe): голос Discord — шесть UDP-соединений к 104.29.158.5:19316,
    /// по 36 КБ отправлено, ноль получено, Discord пишет «Не установлен маршрут».
    /// Движок опознал в этих соединениях www.google.com: первым пакетом каждого
    /// к нему пришла подделка секции «Голосовые звонки/чаты»
    /// (<c>fake:blob=quic_google</c>, десять повторов). В TUN поддельный пакет
    /// не теряется по TTL, как рассчитано, а уходит серверу обычным.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<IPAddress> TunAddresses(string configPath) =>
        ReadSnapshot(configPath)?.TunAddresses ?? [];

    /// <summary>
    /// Куда подключается туннель: <c>server</c> у выходов и адреса пиров WireGuard.
    /// </summary>
    /// <remarks>
    /// <para>
    /// WARP (MASQUE) сюда не попадает — узла в конфиге у него нет, — и это
    /// оставлено намеренно, по замеру. 01.10 его узлы (162.159.198.1–2 и пара
    /// IPv6) выводились из перехвата так же, как серверы подписки, ради нагрузки:
    /// весь WARP — одно соединение к 162.159.198.2:443, и winws2 под замером
    /// скорости сидел на 86–87 % ядра (184 и 187 Мбит/с вниз, 171 и 175 вверх).
    /// </para>
    /// <para>
    /// Без десинка WARP умер: соединение с узлом замерзало, движок писал
    /// «connected party did not properly respond» каждые 20–50 с, замер через
    /// движок не отвечал, проверка прохода трафика увела сеть в обход. Его
    /// рукопожатие через оператора проводит секция пресета «Cloudflare TCP»
    /// (имя узла в cloudflare.txt) — та же заморозка Cloudflare, что у списков
    /// отзыва Let's Encrypt (CLAUDE.md). Нагрузка на winws2 — цена работающего WARP.
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<string> Hosts(JsonNode? config, string? first = null) =>
        Hosts(config, first is null ? [] : [first]);

    /// <param name="config">Конфиг sing-box.</param>
    /// <param name="first">
    /// Теги выходов, чьи адреса идут первыми и в этом порядке: закреплённый
    /// сервер, за ним серверы пулов (идеи №6, 19.10) — маршрут, ведущий
    /// в пул, должен выйти из перехвата так же, как пул по умолчанию.
    /// </param>
    internal static IReadOnlyList<string> Hosts(JsonNode? config, IReadOnlyList<string> first)
    {
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < first.Count; i++)
            ranks.TryAdd(first[i], i);

        var front = new List<(int Rank, string Host)>();
        var hosts = new List<string>();

        foreach (var outbound in (config?["outbounds"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((string?)outbound["server"] is not { Length: > 0 } server)
                continue;

            int rank = (string?)outbound["tag"] is { } tag && ranks.TryGetValue(tag, out var r) ? r : -1;

            if (rank >= 0)
                front.Add((rank, server));
            else
                hosts.Add(server);
        }

        foreach (var endpoint in (config?["endpoints"] as JsonArray ?? []).OfType<JsonObject>())
        {
            int rank = (string?)endpoint["tag"] is { } tag && ranks.TryGetValue(tag, out var r) ? r : -1;

            foreach (var peer in (endpoint["peers"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if ((string?)peer["address"] is not { Length: > 0 } address)
                    continue;

                if (rank >= 0)
                    front.Add((rank, address));
                else
                    hosts.Add(address);
            }
        }

        hosts.InsertRange(0, front.OrderBy(f => f.Rank).Select(f => f.Host));

        return hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static (IReadOnlyList<string> Hosts, IReadOnlyList<int> Ports) TcpHostsAndPorts(
        JsonNode? config,
        IReadOnlyList<string> first)
    {
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < first.Count; i++)
            ranks.TryAdd(first[i], i);

        var front = new List<(int Rank, string Host)>();
        var hosts = new List<string>();
        var ports = new HashSet<int>();

        foreach (var outbound in (config?["outbounds"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var type = (string?)outbound["type"];
            if (!IsTcpTunnelOutboundType(type))
                continue;

            var transportType = (string?)outbound["transport"]?["type"];
            if (string.Equals(transportType, "mkcp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(transportType, "quic", StringComparison.OrdinalIgnoreCase))
                continue;

            if ((string?)outbound["server"] is not { Length: > 0 } server)
                continue;

            int port = 0;
            if (outbound["server_port"] is JsonValue portNode && portNode.TryGetValue<int>(out var parsedPort))
                port = parsedPort;
            if (port is <= 0 or > 65535)
                continue;

            // Локальные прокси транспортных модов (127.0.0.1 / ::1) не являются внешними VPN-серверами.
            if (IPAddress.TryParse(server, out var literal) && IPAddress.IsLoopback(literal))
                continue;

            ports.Add(port);

            int rank = (string?)outbound["tag"] is { } tag && ranks.TryGetValue(tag, out var r) ? r : -1;
            if (rank >= 0)
                front.Add((rank, server));
            else
                hosts.Add(server);
        }

        hosts.InsertRange(0, front.OrderBy(f => f.Rank).Select(f => f.Host));

        return (
            hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            ports.OrderBy(p => p).ToList());
    }

    private static bool IsTcpTunnelOutboundType(string? type) =>
        type is not null && (
            type.Equals("vless", StringComparison.OrdinalIgnoreCase)
            || type.Equals("vmess", StringComparison.OrdinalIgnoreCase)
            || type.Equals("trojan", StringComparison.OrdinalIgnoreCase)
            || type.Equals("anytls", StringComparison.OrdinalIgnoreCase)
            || type.Equals("shadowsocks", StringComparison.OrdinalIgnoreCase)
            || type.Equals("http", StringComparison.OrdinalIgnoreCase)
            || type.Equals("socks", StringComparison.OrdinalIgnoreCase));
}

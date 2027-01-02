using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NetZapret.Zapret;

/// <summary>
/// Исключения перехвата <c>nfqws2</c> на Linux — аналог <see cref="TunnelCapture"/> для <c>nftables</c>.
/// </summary>
/// <remarks>
/// В отличие от фильтра WinDivert с жёстким пределом в 40 адресов, именованные множества
/// <c>nftables</c> (<c>flags interval; auto-merge</c>) проверяются ядром за логарифмическое время
/// и не требуют вырезания длинного списка серверов подписки.
/// </remarks>
public sealed record FirewallExclusions
{
    /// <summary>Стандартные шаблоны туннельных интерфейсов, трафик через которые не отдаётся в десинк.</summary>
    public static IReadOnlyList<string> DefaultTunnelInterfaces { get; } =
        ["tun*", "wg*", "netzapret*", "tap*", "ipsec*"];

    /// <summary>Адреса серверов туннеля — трафик к ним и от них не должен проходить через десинк.</summary>
    public IReadOnlyList<IPAddress> Servers { get; init; } = [];

    /// <summary>Подменный диапазон адресов туннеля (<c>198.18.0.0/15</c>); <c>null</c> — нет.</summary>
    public string? FakeRange { get; init; }

    /// <summary>Сети, UDP к которым десинку не отдаётся (например игровой UDP Riot).</summary>
    public IReadOnlyList<string> UdpOff { get; init; } = [];

    /// <summary>Виртуальные локальные сети (Radmin, Hamachi и т. п.).</summary>
    public IReadOnlyList<string> Lans { get; init; } = [];

    /// <summary>
    /// Локальные TCP-порты проб рецептов (<see cref="Core.ProbePorts"/>), которые основной
    /// десинк пропускает мимо очереди; объединяются с <see cref="CapturePlan.ExcludedProbePorts"/>.
    /// </summary>
    public IReadOnlyList<(int First, int Last)> ExcludedProbePorts { get; init; } = [];

    /// <summary>Шаблоны имён туннельных интерфейсов (например <c>tun*</c>, <c>wg*</c>, <c>netzapret*</c>).</summary>
    public IReadOnlyList<string> TunnelInterfaces { get; init; } = DefaultTunnelInterfaces;
}

/// <summary>
/// Чистый генератор атомарных сценариев <c>nftables</c> (<c>nft -f</c>) для десинка <c>nfqws2</c>.
/// </summary>
/// <remarks>
/// <para>
/// Таблица <c>inet netzapret_desync</c> строится единой netlink-транзакцией: сначала
/// идемпотентно очищается и удаляется старая таблица, затем создаётся новая с цепочками
/// <c>output</c>, <c>out_queue</c>, <c>input</c>, <c>in_queue</c> и <c>input_icmp</c>.
/// </para>
/// <para>
/// У каждого правила постановки в очередь стоит <c>bypass</c>: при падении или перезапуске
/// <c>nfqws2</c> пакеты идут в сеть напрямую, не подвешивая интернет.
/// </para>
/// </remarks>
public static class NftablesDesyncFirewall
{
    /// <summary>Имя таблицы <c>nftables</c> в семействе <c>inet</c>.</summary>
    public const string TableName = "netzapret_desync";

    /// <summary>Защитный предел числа адресов серверов туннеля в множестве исключений.</summary>
    public const int ServerLimit = 512;

    /// <summary>Локальные сети — совпадают с <c>DIVERT_NO_LOCALNETSv4/6</c> в <c>zapret2</c>.</summary>
    private static readonly string[] Lan4 = ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16"];

    private static readonly string[] Lan6 = ["fc00::/7", "fe80::/10", "ff00::/8", "2001::/32"];

    /// <summary>
    /// Генерирует атомарный скрипт <c>nft -f</c> для применения таблицы <c>inet netzapret_desync</c>.
    /// </summary>
    /// <param name="plan">План перехвата портов, протоколов и бюджета из <see cref="Nfqws2CommandLine"/>.</param>
    /// <param name="exclusions">Исключения серверов туннеля, локалок, UDP и портов пробы.</param>
    /// <param name="queue">Номер очереди NFQUEUE (совпадает с <c>--qnum</c> у <c>nfqws2</c>).</param>
    /// <param name="mark">Метка пакетов <c>nfqws2</c> (совпадает с <c>--fwmark</c>) для анти-петли и ICMP-фильтра.</param>
    /// <param name="dropTtlExpiredIcmp">
    /// Отбрасывать ли входящие <c>ICMP time-exceeded</c> для соединений с подделками малого TTL
    /// (аналог <c>FILTER_TTL_EXPIRED_ICMP</c> из zapret: иначе Linux рвёт сокет в <c>SYN_SENT</c>).
    /// </param>
    public static string BuildApplyScript(
        CapturePlan plan,
        FirewallExclusions? exclusions = null,
        ushort queue = Nfqws2CommandLine.DefaultQueue,
        uint mark = Nfqws2CommandLine.DefaultMark,
        bool dropTtlExpiredIcmp = true)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var ex = exclusions ?? new FirewallExclusions();
        var markHex = Nfqws2CommandLine.Mark(mark);
        var queueText = queue.ToString(CultureInfo.InvariantCulture);

        int tcpOutBudget = Math.Max(1, plan.Budget.TcpOut);
        int udpOutBudget = Math.Max(1, plan.Budget.UdpOut);
        int tcpInBudget = Math.Max(1, plan.Budget.TcpIn);
        int udpInBudget = Math.Max(1, plan.Budget.UdpIn);

        var bypassV4 = plan.Ipv4 ? CollectBypass(plan, ex, isV6: false) : [];
        var bypassV6 = plan.Ipv6 ? CollectBypass(plan, ex, isV6: true) : [];
        var udpOffV4 = plan.Ipv4 ? CollectCidrs(ex.UdpOff, isV6: false) : [];
        var udpOffV6 = plan.Ipv6 ? CollectCidrs(ex.UdpOff, isV6: true) : [];

        var probePorts = Nfqws2CommandLine.Merge(plan.ExcludedProbePorts.Concat(ex.ExcludedProbePorts));
        var interfaces = CollectInterfaces(plan.FilterLoopback, ex.TunnelInterfaces);
        bool anyFamily = plan.Ipv4 || plan.Ipv6;

        var sb = new StringBuilder(2048);

        // Идемпотентная атомарная замена: создание пустой таблицы гарантирует, что flush/delete
        // не упадут на первом запуске, когда таблицы ещё нет в ядре.
        sb.Append("# NetZapret: правила перехвата nfqws2 (атомарное применение через nft -f)\n");
        sb.Append($"table inet {TableName}\n");
        sb.Append($"flush table inet {TableName}\n");
        sb.Append($"delete table inet {TableName}\n\n");

        sb.Append($"table inet {TableName} {{\n");

        AppendAddressSet(sb, "bypass_v4", "ipv4_addr", bypassV4);
        AppendAddressSet(sb, "bypass_v6", "ipv6_addr", bypassV6);
        AppendAddressSet(sb, "udp_off_v4", "ipv4_addr", udpOffV4);
        AppendAddressSet(sb, "udp_off_v6", "ipv6_addr", udpOffV6);

        // Цепочка исходящего перехвата: сначала быстрые отсечки и бюджет, затем переход в out_queue.
        sb.Append("    chain output {\n");
        sb.Append("        type filter hook output priority mangle; policy accept;\n");

        if (!anyFamily)
        {
            sb.Append("        return\n");
        }
        else
        {
            AppendFamilyGuard(sb, plan);

            if (dropTtlExpiredIcmp)
            {
                // Помечаем соединение в conntrack, чтобы input_icmp отбросил ICMP time-exceeded
                // от наших поддельных пакетов с малым TTL, не затрагивая обычный traceroute.
                sb.Append($"        meta mark and {markHex} != 0 ct mark set ct mark or {markHex}\n");
            }

            // Анти-петля: пакеты, отправленные самим nfqws2, повторно в очередь не попадают.
            sb.Append($"        meta mark and {markHex} != 0 return\n");

            if (interfaces.Count > 0)
                sb.Append($"        oifname {FormatStrings(interfaces)} return\n");

            if (probePorts.Count > 0)
                sb.Append($"        tcp sport {FormatPorts(probePorts)} return\n");

            if (plan.TcpOut.Count > 0)
            {
                var tcpOutExpr = FormatPorts(plan.TcpOut);
                sb.Append($"        tcp dport {tcpOutExpr} ct original packets 1-{tcpOutBudget.ToString(CultureInfo.InvariantCulture)} jump out_queue\n");
                // FIN и RST закрывают запись conntrack внутри nfqws2 независимо от длины потока.
                sb.Append($"        tcp dport {tcpOutExpr} tcp flags & (fin|rst) != 0 jump out_queue\n");
            }

            if (plan.UdpOut.Count > 0)
            {
                var udpOutExpr = FormatPorts(plan.UdpOut);
                sb.Append($"        udp dport {udpOutExpr} ct original packets 1-{udpOutBudget.ToString(CultureInfo.InvariantCulture)} jump out_queue\n");
            }

            AppendRawPartRules(sb, plan.RawParts, udpOutBudget);
        }

        sb.Append("    }\n\n");

        // Цепочка исключений для исходящих кандидатов + постановка в очередь с bypass.
        sb.Append("    chain out_queue {\n");

        if (bypassV4.Count > 0)
            sb.Append("        ip daddr @bypass_v4 return\n");

        if (plan.Ipv4)
            sb.Append("        ip daddr { 224.0.0.0/4, 255.255.255.255 } return\n");

        if (bypassV6.Count > 0)
            sb.Append("        ip6 daddr @bypass_v6 return\n");

        if (plan.Ipv6 && !plan.FilterLan)
            sb.Append("        ip6 daddr ff00::/8 return\n");

        if (udpOffV4.Count > 0)
            sb.Append("        meta l4proto udp ip daddr @udp_off_v4 return\n");

        if (udpOffV6.Count > 0)
            sb.Append("        meta l4proto udp ip6 daddr @udp_off_v6 return\n");

        sb.Append($"        queue num {queueText} bypass\n");
        sb.Append("    }\n\n");

        // Цепочка входящего перехвата: SYN+ACK/FIN/RST для ip_autottl и conntrack + явные --wf-*-in.
        sb.Append("    chain input {\n");
        sb.Append("        type filter hook input priority mangle; policy accept;\n");

        if (!anyFamily)
        {
            sb.Append("        return\n");
        }
        else
        {
            AppendFamilyGuard(sb, plan);

            if (interfaces.Count > 0)
                sb.Append($"        iifname {FormatStrings(interfaces)} return\n");

            if (probePorts.Count > 0)
                sb.Append($"        tcp dport {FormatPorts(probePorts)} return\n");

            if (plan.TcpOut.Count > 0)
            {
                var tcpOutExpr = FormatPorts(plan.TcpOut);
                sb.Append($"        tcp sport {tcpOutExpr} tcp flags & (syn|ack) == (syn|ack) jump in_queue\n");
                sb.Append($"        tcp sport {tcpOutExpr} tcp flags & (fin|rst) != 0 jump in_queue\n");
            }

            if (plan.TcpIn.Count > 0)
            {
                var tcpInExpr = FormatPorts(plan.TcpIn);
                sb.Append($"        tcp sport {tcpInExpr} ct reply packets 1-{tcpInBudget.ToString(CultureInfo.InvariantCulture)} jump in_queue\n");
            }

            if (plan.UdpIn.Count > 0)
            {
                var udpInExpr = FormatPorts(plan.UdpIn);
                sb.Append($"        udp sport {udpInExpr} ct reply packets 1-{udpInBudget.ToString(CultureInfo.InvariantCulture)} jump in_queue\n");
            }
        }

        sb.Append("    }\n\n");

        // Цепочка исключений для входящих кандидатов + постановка в очередь с bypass.
        sb.Append("    chain in_queue {\n");

        if (bypassV4.Count > 0)
            sb.Append("        ip saddr @bypass_v4 return\n");

        if (bypassV6.Count > 0)
            sb.Append("        ip6 saddr @bypass_v6 return\n");

        if (udpOffV4.Count > 0)
            sb.Append("        meta l4proto udp ip saddr @udp_off_v4 return\n");

        if (udpOffV6.Count > 0)
            sb.Append("        meta l4proto udp ip6 saddr @udp_off_v6 return\n");

        sb.Append($"        queue num {queueText} bypass\n");
        sb.Append("    }\n");

        if (dropTtlExpiredIcmp && anyFamily)
        {
            sb.Append('\n');
            sb.Append("    chain input_icmp {\n");
            sb.Append("        type filter hook input priority filter - 10; policy accept;\n");

            if (plan.Ipv4)
                sb.Append($"        icmp type time-exceeded ct mark and {markHex} != 0 drop\n");

            if (plan.Ipv6)
                sb.Append($"        icmpv6 type time-exceeded ct mark and {markHex} != 0 drop\n");

            sb.Append("    }\n");
        }

        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>
    /// Генерирует идемпотентный скрипт безопасного удаления таблицы <c>inet netzapret_desync</c>.
    /// </summary>
    public static string BuildTeardownScript() =>
        "# NetZapret: снятие правил перехвата nfqws2\n"
        + $"table inet {TableName}\n"
        + $"delete table inet {TableName}\n";

    private static void AppendFamilyGuard(StringBuilder sb, CapturePlan plan)
    {
        if (plan.Ipv4 && !plan.Ipv6)
            sb.Append("        meta nfproto != ipv4 return\n");
        else if (!plan.Ipv4 && plan.Ipv6)
            sb.Append("        meta nfproto != ipv6 return\n");
    }

    private static void AppendAddressSet(StringBuilder sb, string name, string type, IReadOnlyList<string> elements)
    {
        if (elements.Count == 0)
            return;

        sb.Append($"    set {name} {{\n");
        sb.Append($"        type {type}\n");
        // flags interval + auto-merge не падают на перекрывающихся CIDR и одиночных адресах.
        sb.Append("        flags interval\n");
        sb.Append("        auto-merge\n");
        sb.Append($"        elements = {{ {string.Join(", ", elements)} }}\n");
        sb.Append("    }\n\n");
    }

    /// <summary>
    /// Переводит <c>--wf-raw-part</c> (STUN, Discord IP Discovery, WireGuard handshake)
    /// в нативные выражения <c>nftables</c> по смещению от транспортного заголовка (<c>@th</c>).
    /// </summary>
    private static void AppendRawPartRules(StringBuilder sb, IReadOnlySet<RawPart> parts, int udpOutBudget)
    {
        var budget = udpOutBudget.ToString(CultureInfo.InvariantCulture);

        if (parts.Contains(RawPart.Stun))
        {
            // UDP >= 28 байт (8 заголовок + >=20 STUN), magic cookie 0x2112A442 на байте 12 (бит 96),
            // два старших бита типа и два младших бита длины (байт 8, бит 64) нулевые.
            sb.Append($"        udp length >= 28 @th,96,32 0x2112a442 @th,64,32 & 0xc0000003 == 0 ct original packets 1-{budget} jump out_queue\n");
        }

        if (parts.Contains(RawPart.DiscordMedia))
        {
            // Discord IP Discovery: 82 байта UDP (0x52), тип 0x0001 и длина 0x0046 на байте 8 (бит 64),
            // нулевые слова на байтах 16 (бит 128) и 76 (бит 608).
            sb.Append("        udp dport { 19294-19344, 50000-50099 } udp length 82 @th,64,32 0x00010046 @th,128,32 0x0 @th,608,32 0x0 jump out_queue\n");
        }

        if (parts.Contains(RawPart.WireGuard))
        {
            // Три типа рукопожатия WireGuard по длине UDP (156/100/72) и первому слову payload.
            sb.Append($"        udp length 156 @th,64,32 0x01000000 ct original packets 1-{budget} jump out_queue\n");
            sb.Append($"        udp length 100 @th,64,32 0x02000000 ct original packets 1-{budget} jump out_queue\n");
            sb.Append($"        udp length 72 @th,64,32 0x03000000 ct original packets 1-{budget} jump out_queue\n");
        }
    }

    private static List<string> CollectBypass(CapturePlan plan, FirewallExclusions ex, bool isV6)
    {
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string value)
        {
            if (seen.Add(value))
                items.Add(value);
        }

        if (plan.FilterLan)
        {
            foreach (var lan in isV6 ? Lan6 : Lan4)
                Add(lan);
        }

        if (!string.IsNullOrWhiteSpace(ex.FakeRange)
            && TryNormalizeCidr(ex.FakeRange, out var fakeCidr, out bool fakeV6)
            && fakeV6 == isV6)
        {
            Add(fakeCidr);
        }

        foreach (var cidr in CollectCidrs(ex.Lans, isV6))
            Add(cidr);

        int serverCount = 0;

        foreach (var raw in ex.Servers)
        {
            if (raw is null)
                continue;

            var normalized = NormalizeIp(raw);
            if ((normalized.AddressFamily == AddressFamily.InterNetworkV6) != isV6)
                continue;

            var text = normalized.ToString();
            if (seen.Add(text))
            {
                items.Add(text);
                serverCount++;

                if (serverCount >= ServerLimit)
                    break;
            }
        }

        return items;
    }

    private static List<string> CollectCidrs(IEnumerable<string> entries, bool isV6)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (TryNormalizeCidr(entry, out var cidr, out bool entryV6) && entryV6 == isV6 && seen.Add(cidr))
                result.Add(cidr);
        }

        return result;
    }

    private static List<string> CollectInterfaces(bool filterLoopback, IReadOnlyList<string> tunnelInterfaces)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (filterLoopback && seen.Add("lo"))
            result.Add("lo");

        foreach (var raw in tunnelInterfaces)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var name = raw.Trim();
            if (IsSafeInterfacePattern(name) && seen.Add(name))
                result.Add(name);
        }

        return result;
    }

    /// <summary>Допускает только безопасные символы имени интерфейса Linux с маской <c>*</c> (защита от инъекции в скрипт).</summary>
    internal static bool IsSafeInterfacePattern(string name)
    {
        if (name.Length is 0 or > 15)
            return false;

        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '*'))
                return false;
        }

        return true;
    }

    private static string FormatStrings(IReadOnlyList<string> values)
    {
        if (values.Count == 1)
            return $"\"{values[0]}\"";

        return "{ " + string.Join(", ", values.Select(v => $"\"{v}\"")) + " }";
    }

    private static string FormatPorts(IReadOnlyList<(int First, int Last)> ranges)
    {
        static string One((int First, int Last) r) =>
            r.First == r.Last
                ? r.First.ToString(CultureInfo.InvariantCulture)
                : $"{r.First.ToString(CultureInfo.InvariantCulture)}-{r.Last.ToString(CultureInfo.InvariantCulture)}";

        if (ranges.Count == 1)
            return One(ranges[0]);

        return "{ " + string.Join(", ", ranges.Select(One)) + " }";
    }

    private static IPAddress NormalizeIp(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            return address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
            return new IPAddress(address.GetAddressBytes());

        return address;
    }

    /// <summary>
    /// Нормализует запись IP/CIDR для множества <c>nftables</c>: обнуляет хостовые биты подсети
    /// и опускает суффикс <c>/32</c>/<c>/128</c> у одиночных адресов.
    /// </summary>
    internal static bool TryNormalizeCidr(string? raw, out string cidr, out bool isV6)
    {
        cidr = string.Empty;
        isV6 = false;

        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var text = raw.Trim();
        int hash = text.IndexOf('#');
        if (hash >= 0)
            text = text[..hash].Trim();

        if (text.Length == 0 || text.Contains('%'))
            return false;

        int slash = text.IndexOf('/');
        var addrPart = slash < 0 ? text : text[..slash];

        if (!IPAddress.TryParse(addrPart, out var address))
            return false;

        // Отсекаем сокращённые IPv4 вроде «42» или «10.1».
        if (address.AddressFamily == AddressFamily.InterNetwork && addrPart.Count(c => c == '.') != 3)
            return false;

        int width = address.AddressFamily switch
        {
            AddressFamily.InterNetwork => 32,
            AddressFamily.InterNetworkV6 => 128,
            _ => 0,
        };

        if (width == 0)
            return false;

        int prefix = width;

        if (slash >= 0)
        {
            if (!int.TryParse(text[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out prefix)
                || prefix < 0 || prefix > width)
            {
                return false;
            }
        }

        if (address.IsIPv4MappedToIPv6 && prefix >= 96)
        {
            address = address.MapToIPv4();
            width = 32;
            prefix -= 96;
        }

        isV6 = address.AddressFamily == AddressFamily.InterNetworkV6;

        if (prefix == width)
        {
            cidr = new IPAddress(address.GetAddressBytes()).ToString();
            return true;
        }

        var bytes = address.GetAddressBytes();
        int fullBytes = prefix / 8;
        int remBits = prefix % 8;

        if (fullBytes < bytes.Length)
        {
            if (remBits > 0)
            {
                bytes[fullBytes] = (byte)(bytes[fullBytes] & (0xFF << (8 - remBits)));
                fullBytes++;
            }

            for (int i = fullBytes; i < bytes.Length; i++)
                bytes[i] = 0;
        }

        cidr = $"{new IPAddress(bytes)}/{prefix.ToString(CultureInfo.InvariantCulture)}";
        return true;
    }
}

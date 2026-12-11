using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using NetZapret.Core;
using NetZapret.Core.Diagnostics;
using NetZapret.Proxy;

namespace NetZapret.Supervisor;

/// <summary>
/// Что вокруг нашей программы: чужие обходы, VPN-клиенты, адаптеры, DNS.
/// </summary>
/// <remarks>
/// <para>
/// Три отчёта подряд 28.09 упирались в «пришлите вывод команды». Обсуждение #8:
/// при остановленных движках имена разрешались в 198.18.x — подменные адреса
/// чужого клиента в режиме TUN, — а списка процессов и адаптеров в отчёте не
/// было, и доказать это было нечем. Пользователь после GoodbyeDPI: системный
/// DNS не разрешал youtube.com, а какие DNS стоят на адаптерах и не осталась ли
/// служба GoodbyeDPI, из отчёта не видно.
/// </para>
/// <para>
/// Только чтение. Адреса самого компьютера в отчёт не идут — только DNS-серверы
/// адаптеров: по ним и разбирают, а свои адреса человеку в общий чат незачем.
/// </para>
/// </remarks>
public static class NetworkSnapshot
{
    /// <summary>Имена для проверки DNS: заблокированное и обычное.</summary>
    private static readonly string[] Probes = ["youtube.com", "discord.com", "ya.ru"];

    /// <summary>Порты, занятость которых проверяется по умолчанию (наши и частые прокси).</summary>
    private static readonly HashSet<int> DefaultWatchPorts =
    [
        TunnelStatus.DefaultClashPort,
        SingBoxOptions.DefaultHealthPort,
        LocalProxy.DefaultPort,
        TgWsProxy.DefaultPort,
        TgWsProxy.DefaultSocksPort,
        DnsCrypt.Port,
        7890,
        10808,
    ];

    /// <param name="ours">Номера процессов нашего надзора: свой winws2 и sing-box не чужие.</param>
    public static string Describe(IReadOnlySet<int> ours) => Describe(ours, DefaultWatchPorts);

    /// <param name="ours">Номера процессов нашего надзора: свой winws2 и sing-box не чужие.</param>
    /// <param name="watchPorts">Какие локальные порты проверять среди слушающих (в дополнение к типовым).</param>
    public static string Describe(IReadOnlySet<int> ours, IReadOnlySet<int> watchPorts)
    {
        var text = new StringBuilder();
        var ports = new HashSet<int>(DefaultWatchPorts);
        ports.UnionWith(watchPorts);

        Section(text, "Другие обходы (WinDivert)", () =>
        {
            var others = OtherBypassScan.Find(ours);

            return others.Count == 0
                ? ["не найдено"]
                : others.Select(o => $"{o.Name}: {o.Where}{(o.Running ? ", работает" : ", служба с автозапуском")}");
        });

        Section(text, "Драйверы WinDivert", WinDivertDrivers);

        Section(text, "Драйвер и PnP-устройства Wintun / TUN", WintunDevices);

        Section(text, "Античит ядра", () => [VanguardScan.Detect().Describe()]);

        Section(text, "VPN-клиенты рядом", () => Clients(ours));

        Section(text, "Системный прокси Windows", SystemProxy);

        Section(text, "Сетевые адаптеры", Adapters);

        Section(text, "Маршруты по умолчанию и TUN", DefaultRoutes);

        Section(text, "Слушающие локальные порты (наши и типовые прокси)", () => ListeningPorts(ours, ports));

        Section(text, "DNS: системный и честный (DoH)", Resolution);

        return text.ToString();
    }

    private static void Section(StringBuilder text, string title, Func<IEnumerable<string>> lines)
    {
        text.AppendLine(title);

        try
        {
            foreach (var line in lines())
                text.AppendLine("  " + line);
        }
        catch (Exception ex)
        {
            // Отчёт собирается и тогда, когда что-то не читается: главное —
            // журналы, это дополнение к ним.
            text.AppendLine("  не прочиталось: " + ex.GetBaseException().Message);
        }

        text.AppendLine();
    }

    /// <remarks>Список клиентов общий с «Диагностикой» — <see cref="OtherVpnScan"/>.</remarks>
    private static IEnumerable<string> Clients(IReadOnlySet<int> ours)
    {
        var found = OtherVpnScan.Clients(ours)
            .Select(c => $"{c.Name}: процесс №{string.Join(", №", c.Processes)}")
            .ToList();

        return found.Count == 0 ? ["не найдено"] : found;
    }

    private static IEnumerable<string> Adapters()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()
                     .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                     .OrderByDescending(n => n.OperationalStatus == OperationalStatus.Up))
        {
            var dns = string.Empty;
            var ipv6 = string.Empty;

            try
            {
                var props = nic.GetIPProperties();
                var servers = props.DnsAddresses.Select(a => a.ToString()).ToList();

                if (servers.Count > 0)
                    dns = " · DNS " + string.Join(", ", servers);

                if (nic.OperationalStatus == OperationalStatus.Up)
                {
                    bool hasGlobalV6 = false;
                    bool hasUlaV6 = false;

                    foreach (var unicast in props.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetworkV6)
                            continue;

                        var b = unicast.Address.GetAddressBytes();

                        if (unicast.Address.IsIPv6LinkLocal || unicast.Address.Equals(IPAddress.IPv6Loopback))
                            continue;

                        if ((b[0] & 0xFE) == 0xFC)
                            hasUlaV6 = true;
                        else
                            hasGlobalV6 = true;
                    }

                    if (hasGlobalV6)
                        ipv6 = " · глобальный IPv6";
                    else if (hasUlaV6)
                        ipv6 = " · ULA IPv6";
                }
            }
            catch (NetworkInformationException)
            {
            }

            // TUN чужого клиента — то, из-за чего спорят за маршруты: Wintun,
            // TAP, «sing-tun», «SocksTunnel» у Happ.
            bool tunnel = OtherVpnScan.IsTunnel(nic.Description, nic.NetworkInterfaceType);

            // Выключенный обычный адаптер — Wi-Fi Direct, Bluetooth — ни о чём
            // не говорит; выключенный туннель говорит о клиенте, что его завёл.
            if (nic.OperationalStatus != OperationalStatus.Up && !tunnel)
                continue;

            yield return $"{nic.Name} — {nic.Description} · {Status(nic.OperationalStatus)}"
                + (tunnel ? " · туннель" : string.Empty) + ipv6 + dns;
        }
    }

    private static string Status(OperationalStatus status) => status switch
    {
        OperationalStatus.Up => "включён",
        OperationalStatus.Down => "выключен",
        _ => status.ToString(),
    };

    private static IEnumerable<string> Resolution()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };

        // Параллельный опрос всех имён с собственным CancellationToken:
        // общий предел падает с ~39 с до ~8 с, а http не закрывается до отмены задач DoH.
        var tasks = Probes.Select(async name =>
        {
            var systemTask = ResolveSystemAsync(name);
            var honestTask = ResolveHonestAsync(name, http);
            await Task.WhenAll(systemTask, honestTask).ConfigureAwait(false);

            var system = systemTask.Result;
            var honest = honestTask.Result;

            return $"{name}: система — {Shown(system?.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => a.ToString()))}; "
                + $"DoH — {Shown(honest?.Take(4))}";
        }).ToArray();

        return Task.WhenAll(tasks).GetAwaiter().GetResult();
    }

    private static async Task<IPAddress[]?> ResolveSystemAsync(string name)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            return await Dns.GetHostAddressesAsync(name, cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<IReadOnlyList<string>?> ResolveHonestAsync(string name, HttpClient http)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            return await DohResolver.CandidatesAsync(name, http, cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Адреса с пометкой подмены: fakeip, петля, ноль — это не настоящий сайт.</summary>
    private static string Shown(IEnumerable<string>? addresses)
    {
        if (addresses is null)
            return "не ответил";

        var list = addresses.ToList();

        if (list.Count == 0)
            return "пусто";

        return string.Join(", ", list.Select(a =>
            IPAddress.TryParse(a, out var ip) && TunnelHealth.IsFakeIp(ip) ? a + " (подменный, TUN)"
            : a is "127.0.0.1" or "0.0.0.0" ? a + " (заглушка)"
            : a));
    }

    /// <summary>
    /// Состояние служб драйвера WinDivert (наш «Monkey» и чужие «WinDivert» / «WinDivert14»).
    /// </summary>
    /// <remarks>
    /// Только чтение через SCM (<c>SERVICE_QUERY_STATUS</c>, прав администратора не требует).
    /// При коде 433 у winws2 сразу видно, какой драйвер остался висеть в системе.
    /// </remarks>
    private static IEnumerable<string> WinDivertDrivers()
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);

        if (scm == IntPtr.Zero)
            return ["SCM не открылся"];

        try
        {
            var found = new List<string>();

            foreach (var name in new[] { "Monkey", "WinDivert", "WinDivert14" })
            {
                var svc = OpenServiceW(scm, name, ServiceQueryStatus);

                if (svc == IntPtr.Zero)
                    continue;

                try
                {
                    if (QueryServiceStatus(svc, out var status))
                    {
                        var word = status.CurrentState switch
                        {
                            1 => "остановлена",
                            2 => "запускается",
                            3 => "останавливается",
                            4 => "работает",
                            7 => "на паузе",
                            _ => $"состояние {status.CurrentState}",
                        };
                        found.Add($"{name}: {word}");
                    }
                }
                finally
                {
                    CloseServiceHandle(svc);
                }
            }

            return found.Count == 0 ? ["не установлены"] : found;
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    /// <summary>
    /// Состояние службы драйвера Wintun (через SCM) и PnP-устройств Wintun / sing-tun
    /// (включая скрытые и зависшие с кодом проблемы вроде Code 38 / Code 22).
    /// </summary>
    private static IEnumerable<string> WintunDevices()
    {
        var lines = new List<string>();

        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm != IntPtr.Zero)
        {
            try
            {
                var svc = OpenServiceW(scm, "Wintun", ServiceQueryStatus);
                if (svc != IntPtr.Zero)
                {
                    try
                    {
                        if (QueryServiceStatus(svc, out var status))
                        {
                            var word = status.CurrentState switch
                            {
                                1 => "остановлена",
                                2 => "запускается",
                                3 => "останавливается",
                                4 => "работает",
                                7 => "на паузе",
                                _ => $"состояние {status.CurrentState}",
                            };
                            lines.Add($"служба Wintun: {word}");
                        }
                    }
                    finally
                    {
                        CloseServiceHandle(svc);
                    }
                }
                else
                {
                    lines.Add("служба Wintun: не установлена");
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                var oem = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);

                var psi = new ProcessStartInfo
                {
                    FileName = "pnputil.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = oem,
                    StandardErrorEncoding = oem,
                };
                psi.ArgumentList.Add("/enum-devices");
                psi.ArgumentList.Add("/class");
                psi.ArgumentList.Add("Net");

                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    var outTask = proc.StandardOutput.ReadToEndAsync();
                    var errTask = proc.StandardError.ReadToEndAsync();

                    if (proc.WaitForExit(3000))
                    {
                        var output = outTask.GetAwaiter().GetResult();
                        _ = errTask.GetAwaiter().GetResult();
                        var pnp = ParsePnpTunDevices(output);
                        if (pnp.Count == 0)
                            lines.Add("PnP-устройства Wintun/sing-tun: не найдены");
                        else
                            lines.AddRange(pnp);
                    }
                    else
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        lines.Add("pnputil /enum-devices: таймаут 3 с");
                    }
                }
            }
            catch (Exception ex)
            {
                lines.Add("pnputil: " + ex.GetBaseException().Message);
            }
        }

        return lines.Count == 0 ? ["не прочиталось"] : lines;
    }

    /// <summary>
    /// Извлекает из вывода <c>pnputil /enum-devices /class Net</c> только блоки,
    /// относящиеся к Wintun / sing-tun / netzapret (и на русской, и на английской Windows).
    /// </summary>
    public static IReadOnlyList<string> ParsePnpTunDevices(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return [];

        var result = new List<string>();
        var blocks = output.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries);

        foreach (var block in blocks)
        {
            if (!block.Contains("Wintun", StringComparison.OrdinalIgnoreCase)
                && !block.Contains("sing-tun", StringComparison.OrdinalIgnoreCase)
                && !block.Contains("netzapret", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? desc = null;
            string? status = null;
            string? problem = null;
            string? problemStatus = null;

            foreach (var rawLine in block.Split('\n'))
            {
                int colon = rawLine.IndexOf(':');
                if (colon <= 0)
                    continue;

                var key = rawLine[..colon].Trim();
                var val = rawLine[(colon + 1)..].Trim();
                if (val.Length == 0)
                    continue;

                if (key.Contains("Description", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("Описание", StringComparison.OrdinalIgnoreCase))
                {
                    desc ??= val;
                }
                else if (key.Equals("Status", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("Состояние", StringComparison.OrdinalIgnoreCase))
                {
                    status ??= val;
                }
                else if (key.Contains("Problem Code", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("Код проблемы", StringComparison.OrdinalIgnoreCase))
                {
                    problem ??= val;
                }
                else if (key.Contains("Problem Status", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("Состояние проблемы", StringComparison.OrdinalIgnoreCase))
                {
                    problemStatus ??= val;
                }
            }

            if (desc is null && status is null)
                continue;

            var sb = new StringBuilder();
            sb.Append("PnP: ");
            sb.Append(desc ?? "Wintun/TUN");
            if (status is not null)
                sb.Append($" · {status}");
            if (problem is not null)
                sb.Append($" · проблема: {problem}");
            if (problemStatus is not null)
                sb.Append($" ({problemStatus})");
            result.Add(sb.ToString());
        }

        return result;
    }

    /// <summary>Системный прокси Windows (только чтение реестра текущего пользователя).</summary>
    private static IEnumerable<string> SystemProxy()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");

        if (key is null)
            return ["не прочитался"];

        bool enabled = key.GetValue("ProxyEnable") is int v && v != 0;
        var server = key.GetValue("ProxyServer") as string;
        var pac = key.GetValue("AutoConfigURL") as string;
        var lines = new List<string>();

        if (enabled)
            lines.Add($"включён: {(string.IsNullOrWhiteSpace(server) ? "(пусто)" : StripProxyCredentials(server.Trim()))}");
        else if (!string.IsNullOrWhiteSpace(server))
            lines.Add($"выключен (сохранён адрес: {StripProxyCredentials(server.Trim())})");
        else
            lines.Add("выключен");

        if (!string.IsNullOrWhiteSpace(pac))
            lines.Add($"PAC (AutoConfigURL): {pac.Trim()}");

        return lines;
    }

    /// <summary>Убирает «user:pass@» из строки ProxyServer, если прокси задан с паролем.</summary>
    public static string StripProxyCredentials(string server)
    {
        if (!server.Contains('@'))
            return server;

        var parts = server.Split(';');

        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            int at = part.LastIndexOf('@');

            if (at < 0)
                continue;

            int schemeEnd = part.IndexOf("://", StringComparison.Ordinal);
            int eq = part.IndexOf('=');
            int start = schemeEnd >= 0 && schemeEnd < at ? schemeEnd + 3
                : eq >= 0 && eq < at ? eq + 1
                : 0;
            parts[i] = part[..start] + "<учётка скрыта>@" + part[(at + 1)..];
        }

        return string.Join(';', parts);
    }

    /// <summary>
    /// Маршруты по умолчанию и половинные маршруты TUN (<c>0.0.0.0/0</c>, <c>0.0.0.0/1</c>,
    /// <c>128.0.0.0/1</c>, <c>::/0</c>, <c>::/1</c>, <c>8000::/1</c>) с именами адаптеров и метриками.
    /// </summary>
    /// <remarks>
    /// Адреса шлюзов не пишутся — только факт наличия шлюза или on-link и имя адаптера.
    /// По ним сразу видно отсутствие маршрута по умолчанию, спор двух TUN и утечку IPv6.
    /// </remarks>
    private static IEnumerable<string> DefaultRoutes()
    {
        var namesByIndex = InterfaceNamesByIndex();
        var routes = new List<(string Family, string Prefix, string Hop, string Adapter, uint Metric)>();

        if (GetIpForwardTable2(0, out var tablePtr) != 0 || tablePtr == IntPtr.Zero)
            return ["не прочитались"];

        try
        {
            uint count = (uint)Marshal.ReadInt32(tablePtr, 0);

            // На x64 за uint NumEntries идут 4 байта выравнивания перед NET_LUID (ulong).
            const int TableOffset = 8;
            const int RowSize = 104;

            for (uint i = 0; i < count; i++)
            {
                var rowPtr = IntPtr.Add(tablePtr, TableOffset + (int)i * RowSize);
                ushort family = (ushort)Marshal.ReadInt16(rowPtr, 12);
                byte prefixLen = Marshal.ReadByte(rowPtr, 40);

                if (prefixLen > 1 && prefixLen != 15)
                    continue;

                if (family == AfInet)
                {
                    var dest = ReadIpv4(rowPtr, 16);
                    var prefix = $"{dest}/{prefixLen}";

                    if (prefix is not ("0.0.0.0/0" or "0.0.0.0/1" or "128.0.0.0/1" or "198.18.0.0/15"))
                        continue;

                    var nextHop = ReadIpv4(rowPtr, 48);
                    uint ifIndex = (uint)Marshal.ReadInt32(rowPtr, 8);
                    uint metric = (uint)Marshal.ReadInt32(rowPtr, 84);
                    var hop = nextHop.Equals(IPAddress.Any) ? "on-link" : "через шлюз";
                    var adapter = namesByIndex.TryGetValue(ifIndex, out var n) ? n : $"if#{ifIndex}";
                    routes.Add(("IPv4", prefix, hop, adapter, metric));
                }
                else if (family == AfInet6)
                {
                    var dest = ReadIpv6(rowPtr, 20);
                    var prefix = $"{dest}/{prefixLen}";

                    if (prefix is not ("::/0" or "::/1" or "8000::/1"))
                        continue;

                    var nextHop = ReadIpv6(rowPtr, 52);
                    uint ifIndex = (uint)Marshal.ReadInt32(rowPtr, 8);
                    uint metric = (uint)Marshal.ReadInt32(rowPtr, 84);
                    var hop = nextHop.Equals(IPAddress.IPv6None) || nextHop.Equals(IPAddress.IPv6Any) ? "on-link" : "через шлюз";
                    var adapter = namesByIndex.TryGetValue(ifIndex, out var n) ? n : $"if#{ifIndex}";
                    routes.Add(("IPv6", prefix, hop, adapter, metric));
                }
            }
        }
        finally
        {
            FreeMibTable(tablePtr);
        }

        if (routes.Count == 0)
            return ["маршрутов по умолчанию не найдено"];

        return routes
            .OrderBy(r => r.Family, StringComparer.Ordinal)
            .ThenBy(r => r.Prefix, StringComparer.Ordinal)
            .ThenBy(r => r.Metric)
            .Select(r => $"{r.Family} {r.Prefix} → {r.Adapter} ({r.Hop}, метрика {r.Metric})");
    }

    /// <summary>
    /// Процессы, слушающие наши и типовые прокси-порты на локальной машине (TCP IPv4 и IPv6).
    /// </summary>
    /// <remarks>
    /// Разбор #85 (WSAEADDRINUSE): сразу видно, кто занял 9090, 18080, 2080, 1443 или 1080.
    /// </remarks>
    private static IEnumerable<string> ListeningPorts(IReadOnlySet<int> ours, IReadOnlySet<int> watchPorts)
    {
        var entries = new List<(int Port, string Bind, int Pid)>();

        ReadTcpListeners(AfInet, watchPorts, entries);
        ReadTcpListeners(AfInet6, watchPorts, entries);

        if (entries.Count == 0)
            return ["ни один из проверяемых портов не слушается"];

        return entries
            .Distinct()
            .OrderBy(e => e.Port)
            .ThenBy(e => e.Bind, StringComparer.Ordinal)
            .Select(e =>
            {
                var proc = ProcessNameOf(e.Pid);
                var mine = ours.Contains(e.Pid) ? ", наш" : string.Empty;
                return $"{e.Bind}:{e.Port} — {proc} (PID {e.Pid}{mine})";
            });
    }

    /// <summary>
    /// Возвращает имя и PID процесса, слушающего указанный локальный TCP-порт (кроме <paramref name="ignorePids"/>),
    /// например <c>TgWsProxy_windows (PID 11188)</c>; <c>null</c>, если порт свободен или не прочитался.
    /// </summary>
    public static string? DescribePortOccupier(int port, IReadOnlySet<int>? ignorePids = null)
    {
        if (!OperatingSystem.IsWindows() || port is <= 0 or > 65535)
            return null;

        try
        {
            var watch = new HashSet<int> { port };
            var entries = new List<(int Port, string Bind, int Pid)>();
            ReadTcpListeners(AfInet, watch, entries);
            ReadTcpListeners(AfInet6, watch, entries);

            foreach (var entry in entries)
            {
                if (entry.Pid <= 0 || ignorePids?.Contains(entry.Pid) == true)
                    continue;

                var name = ProcessNameOf(entry.Pid);
                return $"{name} (PID {entry.Pid})";
            }

            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void ReadTcpListeners(int family, IReadOnlySet<int> watchPorts, List<(int Port, string Bind, int Pid)> into)
    {
        const int TcpTableOwnerPidListener = 3;
        const uint ErrorInsufficientBuffer = 122;

        int size = 0;

        // Первый вызов узнаёт размер буфера (ERROR_INSUFFICIENT_BUFFER = 122).
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, true, family, TcpTableOwnerPidListener, 0);

        if (size <= 0)
            return;

        // Между замером размера и чтением в системе могут открыться новые слушатели —
        // даём небольшой запас и при 122 повторяем до 3 раз.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int alloc = size + 1024;
            int requestSize = alloc;
            var buffer = Marshal.AllocHGlobal(alloc);

            try
            {
                uint status = GetExtendedTcpTable(buffer, ref requestSize, true, family, TcpTableOwnerPidListener, 0);

                if (status == ErrorInsufficientBuffer)
                {
                    size = Math.Max(requestSize, alloc);
                    continue;
                }

                if (status != 0)
                    return;

                int count = Marshal.ReadInt32(buffer, 0);

                if (family == AfInet)
                {
                    // MIB_TCPROW_OWNER_PID: 6 uint = 24 байта (dwState, dwLocalAddr, dwLocalPort, dwRemoteAddr, dwRemotePort, dwOwningPid).
                    for (int i = 0; i < count; i++)
                    {
                        int offset = 4 + i * 24;
                        int port = ReadNetworkPort(Marshal.ReadInt32(buffer, offset + 8));

                        if (!watchPorts.Contains(port))
                            continue;

                        var ip = ReadIpv4(buffer, offset + 4);
                        int pid = Marshal.ReadInt32(buffer, offset + 20);
                        into.Add((port, ip.ToString(), pid));
                    }
                }
                else if (family == AfInet6)
                {
                    // MIB_TCP6ROW_OWNER_PID: LocalAddr(16) + Scope(4) + LocalPort(4) + RemoteAddr(16) + Scope(4) + RemotePort(4) + State(4) + Pid(4) = 56 байт.
                    for (int i = 0; i < count; i++)
                    {
                        int offset = 4 + i * 56;
                        int port = ReadNetworkPort(Marshal.ReadInt32(buffer, offset + 20));

                        if (!watchPorts.Contains(port))
                            continue;

                        var ip = ReadIpv6(buffer, offset);
                        int pid = Marshal.ReadInt32(buffer, offset + 52);
                        into.Add((port, $"[{ip}]", pid));
                    }
                }

                return;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static int ReadNetworkPort(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);

    private static IPAddress ReadIpv4(IntPtr ptr, int offset)
    {
        var bytes = new byte[4];
        Marshal.Copy(IntPtr.Add(ptr, offset), bytes, 0, 4);
        return new IPAddress(bytes);
    }

    private static IPAddress ReadIpv6(IntPtr ptr, int offset)
    {
        var bytes = new byte[16];
        Marshal.Copy(IntPtr.Add(ptr, offset), bytes, 0, 16);
        return new IPAddress(bytes);
    }

    private static Dictionary<uint, string> InterfaceNamesByIndex()
    {
        var map = new Dictionary<uint, string>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var props = nic.GetIPProperties();

                try
                {
                    var v4 = props.GetIPv4Properties();
                    if (v4 is not null)
                        map[(uint)v4.Index] = nic.Name;
                }
                catch (NetworkInformationException)
                {
                }

                try
                {
                    var v6 = props.GetIPv6Properties();
                    if (v6 is not null)
                        map.TryAdd((uint)v6.Index, nic.Name);
                }
                catch (NetworkInformationException)
                {
                }
            }
        }
        catch (NetworkInformationException)
        {
        }

        return map;
    }

    private static string ProcessNameOf(int pid)
    {
        if (pid == 0)
            return "System Idle";

        if (pid == 4)
            return "System";

        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch (Exception)
        {
            return "?";
        }
    }

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpForwardTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(IntPtr memory);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(
        IntPtr tcpTable,
        ref int outBufLen,
        [MarshalAs(UnmanagedType.Bool)] bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);
}

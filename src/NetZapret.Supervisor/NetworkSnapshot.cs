using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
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
    public static string Describe(IReadOnlySet<int> ours) => Describe(ours, DefaultWatchPorts, null);

    /// <param name="ours">Номера процессов нашего надзора: свой winws2 и sing-box не чужие.</param>
    /// <param name="watchPorts">Какие локальные порты проверять среди слушающих (в дополнение к типовым).</param>
    /// <param name="installRoot">Папка установки NetZapret для проверки исключения в Windows Defender (без печати пути).</param>
    public static string Describe(IReadOnlySet<int> ours, IReadOnlySet<int> watchPorts, string? installRoot = null)
    {
        var text = new StringBuilder();
        var ports = new HashSet<int>(DefaultWatchPorts);
        ports.UnionWith(watchPorts);

        Section(text, "Другие обходы (WinDivert)", () =>
        {
            var others = OtherBypassScan.Find(ours, installRoot);

            return others.Count == 0
                ? ["не найдено"]
                : others.Select(o => $"{o.Name}: {o.Where}{(o.Running ? ", работает" : ", служба с автозапуском")}");
        });

        Section(text, "Драйверы WinDivert", WinDivertDrivers);

        Section(text, "Драйвер и PnP-устройства Wintun / TUN", WintunDevices);

        Section(text, "Античит ядра", () => [VanguardScan.Detect().Describe()]);

        Section(text, "Привилегии процесса (токен)", ProcessPrivileges);

        Section(text, "Защита системы (антивирус, Defender, HVCI)", () => SystemProtection(installRoot));

        Section(text, "Подсистема фильтрации (WFP / брандмауэр)", WfpStatus);

        Section(text, "VPN-клиенты рядом", () => Clients(ours, installRoot));

        Section(text, "Системный прокси Windows", SystemProxy);

        Section(text, "Сетевые адаптеры", Adapters);

        Section(text, "Маршруты по умолчанию и TUN", DefaultRoutes);

        Section(text, "Маршруты к системным DNS", SystemDnsRoutes);

        Section(text, "Шифрование DNS Windows (DoH) и NRPT", WindowsDnsEncryptionAndNrpt);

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
    private static IEnumerable<string> Clients(IReadOnlySet<int> ours, string? installRoot)
    {
        var found = OtherVpnScan.Clients(ours, installRoot)
            .Select(c => $"{c.Name}: процесс №{string.Join(", №", c.Processes)}")
            .ToList();

        return found.Count == 0 ? ["не найдено"] : found;
    }

    private static IEnumerable<string> Adapters()
    {
        var ipv4Forwarding = ReadIpv4ForwardingInterfaces();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()
                     .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                     .OrderByDescending(n => n.OperationalStatus == OperationalStatus.Up))
        {
            var dns = string.Empty;
            var ipv6 = string.Empty;
            var forwarding = string.Empty;

            // TUN чужого клиента — то, из-за чего спорят за маршруты: Wintun,
            // TAP, «sing-tun», «SocksTunnel» у Happ.
            bool tunnel = OtherVpnScan.IsTunnel(nic.Description, nic.NetworkInterfaceType);

            try
            {
                var props = nic.GetIPProperties();
                var servers = props.DnsAddresses.Select(a => a.ToString()).ToList();

                if (servers.Count > 0)
                    dns = " · DNS " + string.Join(", ", servers);

                if (nic.OperationalStatus == OperationalStatus.Up)
                {
                    if (!tunnel && ipv4Forwarding is { Count: > 0 })
                    {
                        try
                        {
                            int ipv4Index = props.GetIPv4Properties().Index;
                            if (ipv4Index >= 0 && ipv4Forwarding.Contains((uint)ipv4Index))
                                forwarding = " · IPv4 forwarding";
                        }
                        catch (NetworkInformationException)
                        {
                        }
                    }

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

            // Выключенный обычный адаптер — Wi-Fi Direct, Bluetooth — ни о чём
            // не говорит; выключенный туннель говорит о клиенте, что его завёл.
            if (nic.OperationalStatus != OperationalStatus.Up && !tunnel)
                continue;

            yield return $"{nic.Name} — {nic.Description} · {Status(nic.OperationalStatus)}"
                + (tunnel ? " · туннель" : string.Empty) + forwarding + ipv6 + dns;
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
        // Игнорируем системный прокси Windows, чтобы мёртвый прокси вроде 127.0.0.1:9697
        // не валил диагностический DoH (отчёт NZ-1A360B, 20.12).
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(4),
        };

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
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var found = await DohResolver.CandidatesIpFirstAsync(name, http, cts.Token).ConfigureAwait(false);
            return found.Count > 0 ? found : null;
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
        if (!OperatingSystem.IsWindows())
            return ["только на Windows"];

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
        if (!OperatingSystem.IsWindows())
            return ["только на Windows"];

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
                var psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "pnputil.exe"),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add("/enum-devices");
                psi.ArgumentList.Add("/class");
                psi.ArgumentList.Add("Net");

                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    // Читаем сырые байты stdout: без консоли (CreateNoWindow из GUI) pnputil.exe
                    // на русской Windows пишет в ANSI (CP1251), а при запуске из консоли — в OEM (CP866).
                    // Жёсткий OEMCodePage превращал «Описание устройства:» в кракозябры и обнулял список (20.12).
                    using var stdoutBytes = new MemoryStream();
                    var outTask = proc.StandardOutput.BaseStream.CopyToAsync(stdoutBytes);
                    var errTask = proc.StandardError.ReadToEndAsync();

                    if (proc.WaitForExit(3000))
                    {
                        outTask.GetAwaiter().GetResult();
                        _ = errTask.GetAwaiter().GetResult();
                        var output = DecodePnpUtilOutput(stdoutBytes.ToArray());
                        var pnp = ParsePnpTunDevices(output);
                        if (pnp.Count == 0)
                            lines.Add("PnP-устройства Wintun/sing-tun: не найдены");
                        else
                            lines.AddRange(pnp);
                    }
                    else
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        // Дожидаемся закрытия труб после Kill, чтобы CopyToAsync не бросил
                        // ObjectDisposedException в закрытый stdoutBytes.
                        try { Task.WhenAll(outTask, errTask).Wait(TimeSpan.FromMilliseconds(500)); } catch { }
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

    private static readonly string[] PnpUtilMarkers =
    [
        "Instance ID:",
        "Device Description:",
        "Status:",
        "Microsoft PnP Utility",
        "ИД экземпляра:",
        "Описание устройства:",
        "Состояние:",
        "Служебная программа PnP",
    ];

    /// <summary>
    /// Декодирует сырой stdout <c>pnputil.exe</c>: автоматически различает ANSI (CP1251 при запуске
    /// из GUI без консоли), OEM (CP866 в консоли), UTF-8 и UTF-16 LE по известным меткам полей.
    /// </summary>
    internal static string DecodePnpUtilOutput(byte[] bytes)
    {
        if (bytes.Length == 0)
            return string.Empty;

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var seenPages = new HashSet<int>();
        var candidates = new List<Encoding>(5);

        void AddCodePage(int page)
        {
            if (page <= 0 || !seenPages.Add(page))
                return;

            try { candidates.Add(Encoding.GetEncoding(page)); } catch (Exception) { }
        }

        AddCodePage(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
        AddCodePage(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        AddCodePage(1251);
        AddCodePage(866);
        if (seenPages.Add(Encoding.UTF8.CodePage))
            candidates.Add(Encoding.UTF8);

        string? bestText = null;
        int bestScore = -1;

        foreach (var encoding in candidates)
        {
            var decoded = encoding.GetString(bytes);
            int score = 0;

            foreach (var marker in PnpUtilMarkers)
            {
                if (decoded.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    score++;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestText = decoded;
            }
        }

        return bestText ?? Encoding.UTF8.GetString(bytes);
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
        var span = output.AsSpan();
        int len = span.Length;
        int pos = 0;

        while (pos < len)
        {
            int blockStart = pos;
            int blockEnd = len;

            while (pos < len)
            {
                int nl = span[pos..].IndexOf('\n');
                int lineEnd = nl >= 0 ? pos + nl : len;
                var line = span.Slice(pos, lineEnd - pos);
                if (!line.IsEmpty && line[^1] == '\r')
                    line = line[..^1];

                pos = nl >= 0 ? lineEnd + 1 : len;

                if (line.IsEmpty)
                {
                    blockEnd = lineEnd;
                    break;
                }
            }

            var block = span.Slice(blockStart, blockEnd - blockStart);
            if (block.IsEmpty)
                continue;

            if (block.IndexOf("Wintun", StringComparison.OrdinalIgnoreCase) < 0
                && block.IndexOf("sing-tun", StringComparison.OrdinalIgnoreCase) < 0
                && block.IndexOf("netzapret", StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            string? desc = null;
            string? status = null;
            string? problem = null;
            string? problemStatus = null;

            int linePos = 0;
            while (linePos < block.Length)
            {
                int nl = block[linePos..].IndexOf('\n');
                var rawLine = nl >= 0 ? block.Slice(linePos, nl) : block[linePos..];
                linePos = nl >= 0 ? linePos + nl + 1 : block.Length;

                if (!rawLine.IsEmpty && rawLine[^1] == '\r')
                    rawLine = rawLine[..^1];

                int colon = rawLine.IndexOf(':');
                if (colon <= 0)
                    continue;

                var key = rawLine[..colon].Trim();
                var val = rawLine[(colon + 1)..].Trim();
                if (val.IsEmpty)
                    continue;

                if (key.IndexOf("Description", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("Описание", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    desc ??= val.ToString();
                }
                else if (key.Equals("Status", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("Состояние", StringComparison.OrdinalIgnoreCase))
                {
                    status ??= val.ToString();
                }
                else if (key.IndexOf("Problem Code", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("Код проблемы", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    problem ??= val.ToString();
                }
                else if (key.IndexOf("Problem Status", StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf("Состояние проблемы", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    problemStatus ??= val.ToString();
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

    /// <summary>Читает системный прокси Windows из реестра текущего пользователя (только чтение).</summary>
    internal static (bool Readable, bool Enabled, string? Server, string? Pac) ReadSystemProxy()
    {
        if (!OperatingSystem.IsWindows())
            return (false, false, null, null);

        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");

        if (key is null)
            return (false, false, null, null);

        bool enabled = key.GetValue("ProxyEnable") is int v && v != 0;
        var server = key.GetValue("ProxyServer") as string;
        var pac = key.GetValue("AutoConfigURL") as string;
        return (true, enabled, server, pac);
    }

    /// <summary>Системный прокси Windows (только чтение реестра текущего пользователя).</summary>
    private static IEnumerable<string> SystemProxy()
    {
        var (readable, enabled, server, pac) = ReadSystemProxy();

        if (!readable)
            return ["не прочитался"];

        var lines = new List<string>();

        if (enabled)
            lines.Add($"включён: {(string.IsNullOrWhiteSpace(server) ? "(пусто)" : StripProxyCredentials(server.Trim()))}");
        else if (!string.IsNullOrWhiteSpace(server))
            lines.Add($"выключен (сохранён адрес: {StripProxyCredentials(server.Trim())})");
        else
            lines.Add("выключен");

        if (!string.IsNullOrWhiteSpace(pac))
            lines.Add($"PAC (AutoConfigURL): {StripPacSecrets(pac.Trim())}");

        return lines;
    }

    /// <summary>Убирает учётные данные, путь и параметры запроса из URL PAC-скрипта (могут содержать токен).</summary>
    public static string StripPacSecrets(string pac)
    {
        if (Uri.TryCreate(pac, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var authority = uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}";
            return $"{uri.Scheme}://{authority}/…";
        }

        return StripProxyCredentials(pac);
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

    internal readonly record struct AdapterInfo(
        string Name,
        string Description,
        NetworkInterfaceType Type,
        OperationalStatus Status);

    /// <summary>
    /// Возвращает индексы IPv4-интерфейсов Windows, у которых включена пересылка IPv4
    /// (<c>MIB_IPINTERFACE_ROW.ForwardingEnabled</c>, чтение через <c>GetIpInterfaceTable</c>).
    /// </summary>
    internal static HashSet<uint>? ReadIpv4ForwardingInterfaces()
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8)
            return null;

        try
        {
            if (GetIpInterfaceTable(AfInet, out var tablePtr) != 0 || tablePtr == IntPtr.Zero)
                return null;

            try
            {
                uint count = (uint)Marshal.ReadInt32(tablePtr, 0);
                var result = new HashSet<uint>();

                // На x64 за uint NumEntries идут 4 байта выравнивания; sizeof(MIB_IPINTERFACE_ROW) = 168,
                // Family = +0 (ushort), InterfaceIndex = +16 (uint), ForwardingEnabled = +41 (byte).
                // Проверено 24.12 на Windows x64 против Get-NetIPInterface -AddressFamily IPv4 (13 из 13).
                const int TableOffset = 8;
                const int RowSize = 168;

                uint limit = Math.Min(count, 1024u);
                for (uint i = 0; i < limit; i++)
                {
                    var rowPtr = IntPtr.Add(tablePtr, TableOffset + (int)i * RowSize);
                    ushort family = (ushort)Marshal.ReadInt16(rowPtr, 0);
                    if (family != AfInet)
                        continue;

                    if (Marshal.ReadByte(rowPtr, 41) != 0)
                        result.Add((uint)Marshal.ReadInt32(rowPtr, 16));
                }

                return result;
            }
            finally
            {
                FreeMibTable(tablePtr);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Находит активные не-туннельные адаптеры с маршрутом по умолчанию <c>0.0.0.0/0</c>,
    /// на которых включена пересылка IPv4 (отчёт NZ-8EA4C6, 24.12: из-за неё Windows
    /// игнорирует привязку интерфейса и заворачивает исходящие соединения <c>sing-box</c> обратно в TUN).
    /// </summary>
    internal static IReadOnlyList<string> FindIpv4ForwardingDefaultAdapters()
    {
        var forwarding = ReadIpv4ForwardingInterfaces();
        if (forwarding is null || forwarding.Count == 0)
            return [];

        var routes = ReadForwardTable();
        if (routes is null || routes.Count == 0)
            return [];

        var adapters = new Dictionary<uint, AdapterInfo>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                int idx = nic.GetIPProperties().GetIPv4Properties().Index;
                if (idx >= 0)
                    adapters[(uint)idx] = new AdapterInfo(nic.Name, nic.Description, nic.NetworkInterfaceType, nic.OperationalStatus);
            }
            catch (NetworkInformationException)
            {
            }
        }

        return FindIpv4ForwardingDefaultAdapters(routes, forwarding, adapters);
    }

    internal static IReadOnlyList<string> FindIpv4ForwardingDefaultAdapters(
        IReadOnlyList<ForwardRouteRow> routes,
        IReadOnlySet<uint> forwardingIndices,
        IReadOnlyDictionary<uint, AdapterInfo> adapters)
    {
        if (routes.Count == 0 || forwardingIndices.Count == 0 || adapters.Count == 0)
            return [];

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in routes
                     .Where(r => r.Family == AddressFamily.InterNetwork
                         && r.PrefixLength == 0
                         && r.Destination.Equals(IPAddress.Any))
                     .OrderBy(r => r.Metric))
        {
            if (!forwardingIndices.Contains(row.InterfaceIndex))
                continue;

            if (!adapters.TryGetValue(row.InterfaceIndex, out var adapter))
                continue;

            if (adapter.Status != OperationalStatus.Up || adapter.Type == NetworkInterfaceType.Loopback)
                continue;

            if (OtherVpnScan.IsTunnel(adapter.Description, adapter.Type))
                continue;

            if (seen.Add(adapter.Name))
                found.Add(adapter.Name);
        }

        return found;
    }

    internal readonly record struct ForwardRouteRow(
        AddressFamily Family,
        IPAddress Destination,
        byte PrefixLength,
        IPAddress NextHop,
        uint InterfaceIndex,
        uint Metric);

    private static List<ForwardRouteRow>? ReadForwardTable()
    {
        if (GetIpForwardTable2(0, out var tablePtr) != 0 || tablePtr == IntPtr.Zero)
            return null;

        try
        {
            uint count = (uint)Marshal.ReadInt32(tablePtr, 0);
            var rows = new List<ForwardRouteRow>((int)Math.Min(count, 4096u));

            // На x64 за uint NumEntries идут 4 байта выравнивания перед NET_LUID (ulong).
            const int TableOffset = 8;
            const int RowSize = 104;

            for (uint i = 0; i < count; i++)
            {
                var rowPtr = IntPtr.Add(tablePtr, TableOffset + (int)i * RowSize);
                ushort family = (ushort)Marshal.ReadInt16(rowPtr, 12);
                byte prefixLen = Marshal.ReadByte(rowPtr, 40);
                uint ifIndex = (uint)Marshal.ReadInt32(rowPtr, 8);
                uint metric = (uint)Marshal.ReadInt32(rowPtr, 84);

                if (family == AfInet)
                {
                    rows.Add(new ForwardRouteRow(
                        AddressFamily.InterNetwork,
                        ReadIpv4(rowPtr, 16),
                        prefixLen,
                        ReadIpv4(rowPtr, 48),
                        ifIndex,
                        metric));
                }
                else if (family == AfInet6)
                {
                    rows.Add(new ForwardRouteRow(
                        AddressFamily.InterNetworkV6,
                        ReadIpv6(rowPtr, 20),
                        prefixLen,
                        ReadIpv6(rowPtr, 52),
                        ifIndex,
                        metric));
                }
            }

            return rows;
        }
        finally
        {
            FreeMibTable(tablePtr);
        }
    }

    private static string DescribeHop(AddressFamily family, IPAddress nextHop) =>
        family == AddressFamily.InterNetwork
            ? (nextHop.Equals(IPAddress.Any) ? "on-link" : "через шлюз")
            : (nextHop.Equals(IPAddress.IPv6None) || nextHop.Equals(IPAddress.IPv6Any) ? "on-link" : "через шлюз");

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
        var table = ReadForwardTable();
        if (table is null)
            return ["не прочитались"];

        var namesByIndex = InterfaceNamesByIndex();
        var routes = new List<(string Family, string Prefix, string Hop, string Adapter, uint Metric)>();

        foreach (var row in table)
        {
            if (row.Family == AddressFamily.InterNetwork)
            {
                var destBytes = row.Destination.GetAddressBytes();
                bool isTunSubnet = destBytes[0] == 172 && destBytes[1] == 19 && row.PrefixLength is >= 16 and <= 32;
                var prefix = $"{row.Destination}/{row.PrefixLength}";

                if (!isTunSubnet && prefix is not ("0.0.0.0/0" or "0.0.0.0/1" or "128.0.0.0/1" or "198.18.0.0/15"))
                    continue;

                var hop = DescribeHop(row.Family, row.NextHop);
                var adapter = namesByIndex.TryGetValue(row.InterfaceIndex, out var n) ? n : $"if#{row.InterfaceIndex}";
                routes.Add(("IPv4", prefix, hop, adapter, row.Metric));
            }
            else if (row.Family == AddressFamily.InterNetworkV6)
            {
                if (row.PrefixLength > 1)
                    continue;

                var prefix = $"{row.Destination}/{row.PrefixLength}";

                if (prefix is not ("::/0" or "::/1" or "8000::/1"))
                    continue;

                var hop = DescribeHop(row.Family, row.NextHop);
                var adapter = namesByIndex.TryGetValue(row.InterfaceIndex, out var n) ? n : $"if#{row.InterfaceIndex}";
                routes.Add(("IPv6", prefix, hop, adapter, row.Metric));
            }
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
    /// Показывает, через какой адаптер и префикс таблицы маршрутизации Windows отправляет
    /// пакеты к системным DNS-серверам активных адаптеров (отчёт NZ-31E66E, 23.12):
    /// сразу видно, попадают ли запросы DNS в <c>netzapret0</c> (<c>/32</c>) или уходят мимо туннеля.
    /// </summary>
    private static IEnumerable<string> SystemDnsRoutes()
    {
        var table = ReadForwardTable();
        if (table is null)
            return ["не прочитались"];

        var dnsAddresses = new List<IPAddress>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cidr in SystemResolvers.Discover())
        {
            int slash = cidr.IndexOf('/');
            var raw = slash > 0 ? cidr[..slash] : cidr;
            if (IPAddress.TryParse(raw, out var ip) && seen.Add(raw))
                dnsAddresses.Add(ip);
        }

        if (dnsAddresses.Count == 0)
            return ["системных DNS на активных физических адаптерах не найдено"];

        return FormatSystemDnsRoutes(dnsAddresses, table, InterfaceNamesByIndex());
    }

    /// <summary>Проверяет попадание IP-адреса в префикс маршрута <c>network/prefixLength</c>.</summary>
    internal static bool MatchesPrefix(IPAddress address, IPAddress network, byte prefixLength)
    {
        if (address.AddressFamily != network.AddressFamily)
            return false;

        Span<byte> addrBytes = stackalloc byte[16];
        Span<byte> netBytes = stackalloc byte[16];
        if (!address.TryWriteBytes(addrBytes, out int addrLen)
            || !network.TryWriteBytes(netBytes, out int netLen)
            || addrLen != netLen)
        {
            return false;
        }

        if (prefixLength > addrLen * 8)
            return false;

        int fullBytes = prefixLength / 8;
        for (int i = 0; i < fullBytes; i++)
        {
            if (addrBytes[i] != netBytes[i])
                return false;
        }

        int remBits = prefixLength % 8;
        if (remBits > 0)
        {
            byte mask = (byte)(0xFF << (8 - remBits));
            if ((addrBytes[fullBytes] & mask) != (netBytes[fullBytes] & mask))
                return false;
        }

        return true;
    }

    /// <summary>Форматирует активный (самый длинный префикс, наименьшая метрика) маршрут для каждого системного DNS.</summary>
    internal static IReadOnlyList<string> FormatSystemDnsRoutes(
        IReadOnlyList<IPAddress> dnsAddresses,
        IReadOnlyList<ForwardRouteRow> routes,
        IReadOnlyDictionary<uint, string> adapterNames)
    {
        var lines = new List<string>(dnsAddresses.Count);

        foreach (var ip in dnsAddresses)
        {
            if (ip.IsIPv6LinkLocal)
            {
                lines.Add($"{ip} → напрямую через адаптер (link-local IPv6, всегда мимо TUN)");
                continue;
            }

            var matched = routes
                .Where(r => MatchesPrefix(ip, r.Destination, r.PrefixLength))
                .OrderByDescending(r => r.PrefixLength)
                .ThenBy(r => r.Metric)
                .ToList();

            if (matched.Count == 0)
            {
                lines.Add($"{ip} → маршрут не найден");
                continue;
            }

            var best = matched[0];
            var adapter = adapterNames.TryGetValue(best.InterfaceIndex, out var name) ? name : $"if#{best.InterfaceIndex}";
            var hop = DescribeHop(best.Family, best.NextHop);

            // Если на том же самом длинном префиксе есть конкурирующий маршрут на другом адаптере — отметим это.
            var tied = matched
                .Skip(1)
                .Where(r => r.PrefixLength == best.PrefixLength && r.InterfaceIndex != best.InterfaceIndex)
                .Select(r => adapterNames.TryGetValue(r.InterfaceIndex, out var n) ? $"{n} (м.{r.Metric})" : $"if#{r.InterfaceIndex} (м.{r.Metric})")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(2)
                .ToList();

            var tieNote = tied.Count > 0 ? $"; также: {string.Join(", ", tied)}" : string.Empty;
            lines.Add($"{ip} → {adapter} ({best.Destination}/{best.PrefixLength}, {hop}, метрика {best.Metric}{tieNote})");
        }

        return lines;
    }

    /// <summary>
    /// Встроенное шифрование DNS Windows 11 (DoH, DDR, групповая политика) и правила NRPT
    /// (<c>DnsPolicyConfig</c>, только чтение реестра HKLM — отчёт NZ-31E66E, 23.12).
    /// Помогает отловить тихий обход <c>netzapret0</c> / fakeip через встроенный DoH Windows или NRPT.
    /// </summary>
    internal static IEnumerable<string> WindowsDnsEncryptionAndNrpt()
    {
        if (!OperatingSystem.IsWindows())
            return ["только на Windows"];

        var lines = new List<string>();

        // 1. Глобальные параметры Dnscache (EnableAutoDoh, EnableDdr).
        try
        {
            using var dnsParams = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters");
            int? autoDoh = TryReadDword(dnsParams, "EnableAutoDoh");
            lines.Add($"EnableAutoDoh (Dnscache): {DescribeAutoDohValue(autoDoh)}");

            if (TryReadDword(dnsParams, "EnableDdr") is { } ddr)
                lines.Add($"EnableDdr (Dnscache): {(ddr != 0 ? $"{ddr} (включён)" : "0 (выключен)")}");
        }
        catch (Exception ex)
        {
            lines.Add("Dnscache\\Parameters: не прочиталось (" + ex.GetBaseException().GetType().Name + ")");
        }

        // 2. Групповая политика DoH (если задана).
        try
        {
            using var policyKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient");
            if (TryReadDword(policyKey, "DoHPolicy") is { } dohPolicy)
                lines.Add($"DoHPolicy (политика Windows): {DescribeDohGroupPolicy(dohPolicy)}");
        }
        catch (Exception)
        {
        }

        // 3. DoH по адаптерам: DohInterfaceSettings и DohProfileSettings (IPv4 и IPv6).
        var adaptersByGuid = new Dictionary<string, (string Name, OperationalStatus Status)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var guid = NormalizeGuid(nic.Id);
                if (guid.Length > 0)
                    adaptersByGuid[guid] = (nic.Name, nic.OperationalStatus);
            }
        }
        catch (NetworkInformationException)
        {
        }

        var activeDohEntries = new List<string>();
        int staleProfileCount = 0;

        try
        {
            using var ispKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters");
            if (ispKey is not null)
            {
                (string SubPath, string Label)[] branches =
                [
                    (@"DohInterfaceSettings\Doh", "IPv4"),
                    (@"DohInterfaceSettings\Doh6", "IPv6"),
                    (@"DohProfileSettings\Doh", "профиль IPv4"),
                    (@"DohProfileSettings\Doh6", "профиль IPv6"),
                ];

                foreach (var guidName in ispKey.GetSubKeyNames())
                {
                    var normGuid = NormalizeGuid(guidName);
                    bool knownAdapter = adaptersByGuid.TryGetValue(normGuid, out var adapterInfo);

                    foreach (var (subPath, label) in branches)
                    {
                        using var branchKey = ispKey.OpenSubKey(guidName + @"\" + subPath);
                        if (branchKey is null)
                            continue;

                        foreach (var serverIp in branchKey.GetSubKeyNames())
                        {
                            using var serverKey = branchKey.OpenSubKey(serverIp);
                            if (serverKey is null)
                                continue;

                            ulong flags = TryReadUInt64(serverKey, "DohFlags") ?? 0UL;
                            var tpl = SanitizeDohTemplate(serverKey.GetValue("DohTemplate") as string ?? string.Empty);

                            if (!knownAdapter)
                            {
                                staleProfileCount++;
                                continue;
                            }

                            var statusNote = adapterInfo.Status == OperationalStatus.Up ? string.Empty : ", выключен";
                            var tplNote = tpl.Length > 0 ? $" · {tpl}" : string.Empty;
                            activeDohEntries.Add(
                                $"DoH [{adapterInfo.Name}{statusNote}, {label}]: {serverIp} — {DescribeDohFlags(flags)}{tplNote}");
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lines.Add("DoH на адаптерах: не прочиталось (" + ex.GetBaseException().GetType().Name + ")");
        }

        if (activeDohEntries.Count == 0)
        {
            lines.Add("DoH на адаптерах: не настроен");
        }
        else
        {
            activeDohEntries.Sort(StringComparer.OrdinalIgnoreCase);
            lines.AddRange(activeDohEntries.Take(20));
            if (activeDohEntries.Count > 20)
                lines.Add($"DoH на адаптерах: и ещё {activeDohEntries.Count - 20}");
        }

        if (staleProfileCount > 0)
            lines.Add($"DoH на удалённых/неактивных профилях в реестре: {staleProfileCount}");

        // 4. Правила NRPT (Name Resolution Policy Table) — локальные и из групповой политики.
        var nrptRules = new List<string>();
        ReadNrptBranch(@"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig", "локально", nrptRules);
        ReadNrptBranch(@"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig", "политика", nrptRules);

        if (nrptRules.Count == 0)
        {
            lines.Add("правила NRPT: нет");
        }
        else
        {
            lines.AddRange(nrptRules.Take(20));
            if (nrptRules.Count > 20)
                lines.Add($"правила NRPT: и ещё {nrptRules.Count - 20}");
        }

        return lines;
    }

    private static void ReadNrptBranch(string registryPath, string sourceLabel, List<string> into)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(registryPath);
            if (root is null)
                return;

            foreach (var subName in root.GetSubKeyNames())
            {
                using var ruleKey = root.OpenSubKey(subName);
                if (ruleKey is null)
                    continue;

                var names = ruleKey.GetValue("Name") switch
                {
                    string[] arr => arr,
                    string single => [single],
                    _ => null,
                };
                var genericDns = ruleKey.GetValue("GenericDNSServers") as string;
                var configOptions = TryReadDword(ruleKey, "ConfigOptions");

                if (names is null && string.IsNullOrWhiteSpace(genericDns) && configOptions is null)
                    continue;

                into.Add(FormatNrptRule(sourceLabel, names, genericDns, configOptions));
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Убирает пользовательский путь и параметры запроса из шаблона DoH (могут содержать личный ID
    /// NextDNS / ControlD / AdGuard), оставляя схему, хост и стандартный путь <c>/dns-query</c>.
    /// Поддерживает несколько шаблонов через пробел (формат политики Chrome / Edge).
    /// </summary>
    public static string SanitizeDohTemplate(string template)
    {
        if (string.IsNullOrWhiteSpace(template))
            return string.Empty;

        var trimmed = template.Trim();
        if (trimmed.IndexOfAny([' ', '\t', '\r', '\n']) >= 0)
        {
            var items = trimmed.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < items.Length; i++)
                items[i] = SanitizeSingleDohTemplate(items[i]);

            return string.Join(' ', items);
        }

        return SanitizeSingleDohTemplate(trimmed);
    }

    private static string SanitizeSingleDohTemplate(string trimmed)
    {
        // Шаблон RFC 8484 может содержать суффикс "{?dns}" — убираем его перед разбором URI.
        var candidate = trimmed;
        int templateVar = candidate.IndexOf('{');
        if (templateVar >= 0)
            candidate = candidate[..templateVar];

        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            var authority = uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}";
            bool standardPath = string.IsNullOrEmpty(uri.Query)
                && string.IsNullOrEmpty(uri.UserInfo)
                && (string.IsNullOrEmpty(uri.AbsolutePath)
                    || uri.AbsolutePath == "/"
                    || uri.AbsolutePath.Equals("/dns-query", StringComparison.OrdinalIgnoreCase));

            return standardPath
                ? $"{uri.Scheme}://{authority}{uri.AbsolutePath}"
                : $"{uri.Scheme}://{authority}/…";
        }

        return LogSecrets.Scrub(StripProxyCredentials(trimmed));
    }

    internal static string DescribeDohFlags(ulong flags)
    {
        bool enableAuto = (flags & 0x1UL) != 0;
        bool enable = (flags & 0x2UL) != 0;
        bool fallbackUdp = (flags & 0x4UL) != 0;
        bool autoUpgrade = (flags & 0x8UL) != 0;

        if (enable)
            return fallbackUdp ? "вкл (с откатом на UDP)" : "вкл (только DoH)";

        if (enableAuto || autoUpgrade)
            return fallbackUdp ? "авто (с откатом на UDP)" : "авто";

        return flags == 0 ? "выкл" : $"флаги 0x{flags:X}";
    }

    internal static string DescribeAutoDohValue(int? value) => value switch
    {
        null => "не задан (по умолчанию Windows)",
        0 => "0 (выключен)",
        1 => "1 (при наличии / авто)",
        2 => "2 (включён принудительно)",
        int v => v.ToString(CultureInfo.InvariantCulture),
    };

    internal static string DescribeDohGroupPolicy(int? value) => value switch
    {
        1 => "1 (отключён политикой)",
        2 => "2 (разрешён / авто)",
        3 => "3 (обязательный DoH)",
        int v => v.ToString(CultureInfo.InvariantCulture),
        null => string.Empty,
    };

    internal static string FormatNrptRule(string sourceLabel, string[]? names, string? genericDnsServers, int? configOptions)
    {
        var cleanNames = (names ?? [])
            .Select(n => n?.Trim())
            .Where(n => !string.IsNullOrEmpty(n))
            .Cast<string>()
            .ToList();

        var nsPart = cleanNames.Count == 0
            ? "(без имени)"
            : string.Join(", ", cleanNames.Take(4)) + (cleanNames.Count > 4 ? $" и ещё {cleanNames.Count - 4}" : string.Empty);

        var parts = new List<string> { $"NRPT ({sourceLabel}): {nsPart}" };

        if (!string.IsNullOrWhiteSpace(genericDnsServers))
        {
            var servers = genericDnsServers
                .Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Take(6);
            parts.Add("DNS " + string.Join(", ", servers));
        }

        if (configOptions is { } opt && opt != 0)
            parts.Add($"опции 0x{opt:X}");

        return string.Join(" · ", parts);
    }

    private static string NormalizeGuid(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().Trim('{', '}');

    private static int? TryReadDword(RegistryKey? key, string valueName)
    {
        if (!OperatingSystem.IsWindows() || key is null)
            return null;

        return key.GetValue(valueName) switch
        {
            int i => i,
            long l => unchecked((int)l),
            _ => null,
        };
    }

    private static ulong? TryReadUInt64(RegistryKey? key, string valueName)
    {
        if (!OperatingSystem.IsWindows() || key is null)
            return null;

        return key.GetValue(valueName) switch
        {
            long l => unchecked((ulong)l),
            int i => unchecked((uint)i),
            ulong u => u,
            uint u => u,
            _ => null,
        };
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

    /// <summary>Слушает ли кто-нибудь указанный локальный TCP-порт (IPv4 или IPv6).</summary>
    internal static bool IsLocalPortListening(int port)
    {
        if (!OperatingSystem.IsWindows() || port is <= 0 or > 65535)
            return false;

        try
        {
            var watch = new HashSet<int> { port };
            var entries = new List<(int Port, string Bind, int Pid)>();
            ReadTcpListeners(AfInet, watch, entries);
            ReadTcpListeners(AfInet6, watch, entries);
            return entries.Count > 0;
        }
        catch (Exception)
        {
            return false;
        }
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

    private static readonly string[] KeyPrivileges =
    [
        "SeLoadDriverPrivilege",
        "SeDebugPrivilege",
        "SeSecurityPrivilege",
        "SeTakeOwnershipPrivilege",
        "SeImpersonatePrivilege",
        "SeCreateGlobalPrivilege",
    ];

    /// <summary>
    /// Привилегии токена текущего процесса (только чтение через <c>GetTokenInformation</c>).
    /// При ошибке Wintun <c>ERROR_PRIVILEGE_NOT_HELD (1314)</c> (отчёт NZ-C5C628, 15.12)
    /// сразу показывает, вырезаны ли <c>SeLoadDriverPrivilege</c> / <c>SeDebugPrivilege</c>
    /// из токена даже при правах администратора.
    /// </summary>
    internal static IEnumerable<string> ProcessPrivileges()
    {
        if (!OperatingSystem.IsWindows())
            return ["только на Windows"];

        bool isAdmin = false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            isAdmin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
        }

        var lines = new List<string> { $"права администратора: {(isAdmin ? "да" : "нет")}" };

        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
        {
            lines.Add($"токен процесса не открылся (Win32 {Marshal.GetLastWin32Error()})");
            return lines;
        }

        try
        {
            _ = GetTokenInformation(token, TokenInformationPrivileges, IntPtr.Zero, 0, out uint needed);
            if (needed == 0)
            {
                lines.Add("привилегии токена не прочитались");
                return lines;
            }

            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!GetTokenInformation(token, TokenInformationPrivileges, buffer, needed, out _))
                {
                    lines.Add($"GetTokenInformation отказал (Win32 {Marshal.GetLastWin32Error()})");
                    return lines;
                }

                uint count = (uint)Marshal.ReadInt32(buffer, 0);
                var found = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);

                // TOKEN_PRIVILEGES: uint PrivilegeCount (4 Б), затем LUID_AND_ATTRIBUTES[count] по 12 Б.
                for (uint i = 0; i < count; i++)
                {
                    var itemPtr = IntPtr.Add(buffer, 4 + (int)i * 12);
                    var luid = new Luid
                    {
                        LowPart = (uint)Marshal.ReadInt32(itemPtr, 0),
                        HighPart = Marshal.ReadInt32(itemPtr, 4),
                    };
                    uint attrs = (uint)Marshal.ReadInt32(itemPtr, 8);

                    int nameLen = 128;
                    var nameBuf = new StringBuilder(nameLen);
                    if (LookupPrivilegeNameW(null, ref luid, nameBuf, ref nameLen))
                        found[nameBuf.ToString()] = attrs;
                }

                lines.Add($"всего привилегий в токене: {found.Count}");

                foreach (var priv in KeyPrivileges)
                {
                    if (!found.TryGetValue(priv, out uint attrs))
                        lines.Add($"{priv}: отсутствует в токене");
                    else if ((attrs & SePrivilegeEnabled) != 0)
                        lines.Add($"{priv}: включена");
                    else
                        lines.Add($"{priv}: в токене (отключена)");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            CloseHandle(token);
        }

        return lines;
    }

    private static readonly (string Name, string[] Services, string[] Processes)[] KnownAntiviruses =
    [
        ("Kaspersky", ["AVP", "AVP21.3", "AVP21.14", "AVP21.15", "AVP21.16", "AVP21.17", "AVP21.18", "AVP21.19", "AVP21.20", "AVP21.21", "AVP21.22", "AVP22.0", "KSDE5.0"], ["avp", "avpui"]),
        ("Dr.Web", ["DrWebEngine", "dwservice", "spideragent"], ["dwengine", "dwservice", "spideragent"]),
        ("ESET", ["ekrn"], ["ekrn", "egui"]),
        ("Avast", ["avast! Antivirus", "AvastSvc"], ["AvastSvc"]),
        ("AVG", ["AVGSvc"], ["AVGSvc"]),
        ("Bitdefender", ["VSSERV", "bdagent"], ["vsserv", "bdagent"]),
        ("Malwarebytes", ["MBAMService"], ["MBAMService"]),
        ("AdGuard", ["AdGuardSvc"], ["AdguardSvc", "Adguard"]),
        ("360 Total Security", ["QHActiveDefense"], ["QHActiveDefense"]),
        ("Norton", ["NortonSecurity", "NS"], ["NortonSecurity"]),
        ("McAfee", ["McAfeeFramework", "mfemms"], ["mfemms"]),
    ];

    /// <summary>
    /// Защита системы: HVCI («Целостность памяти»), Windows Defender, попадание папки NetZapret
    /// в исключения Defender (без печати путей пользователя) и сторонние антивирусы.
    /// </summary>
    internal static IEnumerable<string> SystemProtection(string? installRoot)
    {
        if (!OperatingSystem.IsWindows())
            return ["только на Windows"];

        var lines = new List<string>();

        // HVCI («Целостность памяти») — частая причина NZ-WD-1275 и блокировки неподписанных/старых драйверов.
        try
        {
            using var hvciKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity");
            if (hvciKey is null)
            {
                lines.Add("HVCI (Целостность памяти): не задана (выключена)");
            }
            else
            {
                bool enabled = hvciKey.GetValue("Enabled") is int v && v != 0;
                lines.Add($"HVCI (Целостность памяти): {(enabled ? "включена" : "выключена")}");
            }
        }
        catch (Exception ex)
        {
            lines.Add("HVCI (Целостность памяти): не прочиталась (" + ex.GetBaseException().GetType().Name + ")");
        }

        // Служба Windows Defender и сторонние антивирусы через SCM (без COM/WMI, <5 мс).
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        var detectedAv = new List<string>();
        try
        {
            if (scm != IntPtr.Zero)
            {
                var defState = QueryServiceState(scm, "WinDefend");
                lines.Add($"Windows Defender (WinDefend): {defState ?? "не установлена"}");
            }

            var runningProcs = new HashSet<string>(
                ProcessSnapshot.List().Select(p => p.Name),
                StringComparer.OrdinalIgnoreCase);

            foreach (var av in KnownAntiviruses)
            {
                string? svcState = null;
                if (scm != IntPtr.Zero)
                {
                    foreach (var svcName in av.Services)
                    {
                        svcState = QueryServiceState(scm, svcName);
                        if (svcState is not null)
                            break;
                    }
                }

                bool procUp = av.Processes.Any(runningProcs.Contains);
                if (svcState is not null || procUp)
                {
                    var note = procUp
                        ? (svcState is not null ? $"работает (служба: {svcState})" : "процесс работает")
                        : $"служба: {svcState}";
                    detectedAv.Add($"{av.Name} — {note}");
                }
            }
        }
        finally
        {
            if (scm != IntPtr.Zero)
                CloseServiceHandle(scm);
        }

        // Проверка исключения папки установки в Defender: печатается только булев результат, без путей.
        var targetRoot = string.IsNullOrWhiteSpace(installRoot) ? Environment.CurrentDirectory : installRoot;
        try
        {
            using var exclKey = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows Defender\Exclusions\Paths");
            if (exclKey is null)
            {
                lines.Add("папка NetZapret в исключениях Defender: нет (ветка исключений пуста)");
            }
            else
            {
                var paths = exclKey.GetValueNames();
                bool covered = IsCoveredByDefenderExclusion(paths, targetRoot);
                lines.Add($"папка NetZapret в исключениях Defender: {(covered ? "да" : "нет")}");
            }
        }
        catch (UnauthorizedAccessException)
        {
            lines.Add("папка NetZapret в исключениях Defender: нет доступа к ветке (нужны права администратора / Tamper Protection)");
        }
        catch (System.Security.SecurityException)
        {
            lines.Add("папка NetZapret в исключениях Defender: нет доступа к ветке (Tamper Protection)");
        }
        catch (Exception ex)
        {
            lines.Add("папка NetZapret в исключениях Defender: не проверено (" + ex.GetBaseException().GetType().Name + ")");
        }

        if (detectedAv.Count == 0)
            lines.Add("сторонние антивирусы / фильтрация: не обнаружены");
        else
            lines.Add("сторонние антивирусы / фильтрация: " + string.Join("; ", detectedAv));

        return lines;
    }

    /// <summary>
    /// Проверяет, покрывает ли хотя бы один путь из исключений Windows Defender папку
    /// <paramref name="installRoot"/> (точное совпадение или родительская папка / диск).
    /// </summary>
    public static bool IsCoveredByDefenderExclusion(IEnumerable<string> exclusionPaths, string installRoot)
    {
        if (string.IsNullOrWhiteSpace(installRoot))
            return false;

        if (!OperatingSystem.IsWindows() && Doctor.LooksLikeWindowsPath(installRoot))
        {
            // На Linux Path.GetFullPath приклеивает к C:\... текущий рабочий каталог,
            // поэтому Windows-пути исключений Defender сравниваем нормализованно по '/'.
            var winTarget = Doctor.NormalizeWindowsPath(installRoot).TrimEnd('/');
            if (winTarget.Length == 0)
                return false;

            foreach (var raw in exclusionPaths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var item = Doctor.NormalizeWindowsPath(raw).TrimEnd('/');
                if (item.Length == 0)
                    continue;

                if (string.Equals(winTarget, item, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (winTarget.StartsWith(item + "/", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        string target;
        try
        {
            target = Path.GetFullPath(installRoot).TrimEnd('\\', '/');
        }
        catch (Exception)
        {
            target = installRoot.Trim().TrimEnd('\\', '/');
        }

        if (target.Length == 0)
            return false;

        foreach (var raw in exclusionPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var item = raw.Trim().TrimEnd('\\', '/');
            if (item.Length == 0)
                continue;

            if (string.Equals(target, item, StringComparison.OrdinalIgnoreCase))
                return true;

            if (target.StartsWith(item + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Состояние служб <c>BFE</c>/<c>mpssvc</c>, сторонние WFP-провайдеры и оставшиеся подслои
    /// NetZapret / WinDivert в подсистеме фильтрации Windows (только чтение).
    /// </summary>
    internal static IEnumerable<string> WfpStatus()
    {
        if (!OperatingSystem.IsWindows())
            return ["только на Windows"];

        var lines = new List<string>();
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm != IntPtr.Zero)
        {
            try
            {
                lines.Add($"служба BFE (базовая фильтрация): {QueryServiceState(scm, "BFE") ?? "не установлена"}");
                lines.Add($"служба mpssvc (брандмауэр Windows): {QueryServiceState(scm, "mpssvc") ?? "не установлена"}");
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        uint openCode = FwpmEngineOpen0ReadOnly(IntPtr.Zero, RpcAuthnWinNt, IntPtr.Zero, IntPtr.Zero, out var engine);
        if (openCode != 0)
        {
            var reason = openCode is 5 or 0x8032000D
                ? "нет доступа (нужны права администратора)"
                : $"код 0x{openCode:X8}";
            lines.Add($"WFP: не открылся ({reason})");
            return lines;
        }

        try
        {
            var (provStatus, totalProviders, thirdParty) = EnumWfpThirdPartyProviders(engine);
            if (provStatus != 0)
            {
                var reason = provStatus is 5 or 0x8032000D
                    ? "нет доступа (нужны права администратора)"
                    : $"код 0x{provStatus:X8}";
                lines.Add($"WFP-провайдеры: не прочитались ({reason})");
            }
            else
            {
                lines.Add($"WFP-провайдеров всего: {totalProviders}");
                lines.Add(thirdParty.Count == 0
                    ? "сторонние WFP-провайдеры: не найдены"
                    : "сторонние WFP-провайдеры: " + string.Join("; ", thirdParty.Take(25))
                        + (thirdParty.Count > 25 ? $" и ещё {thirdParty.Count - 25}" : string.Empty));
            }

            var (subStatus, oursSublayers) = EnumMatchingWfpSubLayers(engine);
            if (subStatus != 0)
            {
                var reason = subStatus is 5 or 0x8032000D
                    ? "нет доступа (нужны права администратора)"
                    : $"код 0x{subStatus:X8}";
                lines.Add($"подслои NetZapret / WinDivert: не прочитались ({reason})");
            }
            else
            {
                lines.Add(oursSublayers.Count == 0
                    ? "активные подслои NetZapret / WinDivert: нет"
                    : $"активные подслои NetZapret / WinDivert ({oursSublayers.Count}): " + string.Join("; ", oursSublayers.Take(10)));
            }
        }
        finally
        {
            _ = FwpmEngineClose0(engine);
        }

        return lines;
    }

    private static (uint Status, int Total, List<string> ThirdParty) EnumWfpThirdPartyProviders(IntPtr engine)
    {
        int total = 0;
        var thirdParty = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        uint createStatus = FwpmProviderCreateEnumHandle0(engine, IntPtr.Zero, out var enumHandle);
        if (createStatus != 0)
            return (createStatus, 0, thirdParty);

        try
        {
            while (true)
            {
                uint status = FwpmProviderEnum0(engine, enumHandle, 128, out var entries, out uint returned);
                if (status != 0)
                    return (status, total, thirdParty);
                if (returned == 0 || entries == IntPtr.Zero)
                    break;

                try
                {
                    total += (int)returned;
                    for (int i = 0; i < returned; i++)
                    {
                        var itemPtr = Marshal.ReadIntPtr(entries, i * IntPtr.Size);
                        if (itemPtr == IntPtr.Zero)
                            continue;

                        var provider = Marshal.PtrToStructure<FwpmProvider0>(itemPtr);
                        var name = provider.Name != IntPtr.Zero ? Marshal.PtrToStringUni(provider.Name)?.Trim() : null;
                        var svc = provider.ServiceName != IntPtr.Zero ? Marshal.PtrToStringUni(provider.ServiceName)?.Trim() : null;

                        if (string.IsNullOrWhiteSpace(name))
                            continue;

                        if (IsBuiltInWfpProvider(name, svc))
                            continue;

                        var label = !string.IsNullOrWhiteSpace(svc) && !name.Contains(svc, StringComparison.OrdinalIgnoreCase)
                            ? $"{name} ({svc})"
                            : name;

                        if (seen.Add(label))
                            thirdParty.Add(label);
                    }
                }
                finally
                {
                    FwpmFreeMemory0(ref entries);
                }
            }
        }
        finally
        {
            _ = FwpmProviderDestroyEnumHandle0(engine, enumHandle);
        }

        thirdParty.Sort(StringComparer.OrdinalIgnoreCase);
        return (0, total, thirdParty);
    }

    private static (uint Status, List<string> Matches) EnumMatchingWfpSubLayers(IntPtr engine)
    {
        var matches = new List<string>();
        uint createStatus = FwpmSubLayerCreateEnumHandle0(engine, IntPtr.Zero, out var enumHandle);
        if (createStatus != 0)
            return (createStatus, matches);

        try
        {
            while (true)
            {
                uint status = FwpmSubLayerEnum0(engine, enumHandle, 128, out var entries, out uint returned);
                if (status != 0)
                    return (status, matches);
                if (returned == 0 || entries == IntPtr.Zero)
                    break;

                try
                {
                    for (int i = 0; i < returned; i++)
                    {
                        var itemPtr = Marshal.ReadIntPtr(entries, i * IntPtr.Size);
                        if (itemPtr == IntPtr.Zero)
                            continue;

                        var subLayer = Marshal.PtrToStructure<FwpmSubLayer0>(itemPtr);
                        var name = subLayer.Name != IntPtr.Zero ? Marshal.PtrToStringUni(subLayer.Name)?.Trim() : null;
                        if (string.IsNullOrWhiteSpace(name))
                            continue;

                        if (name.Contains("NetZapret", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("WinDivert", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("Monkey", StringComparison.OrdinalIgnoreCase))
                        {
                            matches.Add(name);
                        }
                    }
                }
                finally
                {
                    FwpmFreeMemory0(ref entries);
                }
            }
        }
        finally
        {
            _ = FwpmSubLayerDestroyEnumHandle0(engine, enumHandle);
        }

        return (0, matches);
    }

    /// <summary>Отсекает стандартные встроенные WFP-провайдеры Microsoft/Windows, чтобы в отчёте были видны сторонние фильтры.</summary>
    public static bool IsBuiltInWfpProvider(string name, string? serviceName)
    {
        if (name.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Windows ", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Built-in", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("WFP ", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("TCP/IP", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("IPsec", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("IKE", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("RPC", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Teredo", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("DHCP", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("DNS", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("QoS", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("DirectAccess", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("BranchCache", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("SharedAccess", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("AppContainer", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Edge Traversal", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Secure Socket", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("HNS", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Встроенн", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Брандмауэр Windows", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Корпорация Майкрософт", StringComparison.OrdinalIgnoreCase)
            || name.Equals("BFE", StringComparison.OrdinalIgnoreCase)
            || name.Equals("mpssvc", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return serviceName is not null && serviceName.Equals("mpssvc", StringComparison.OrdinalIgnoreCase);
    }

    private static string? QueryServiceState(IntPtr scm, string serviceName)
    {
        var svc = OpenServiceW(scm, serviceName, ServiceQueryStatus);
        if (svc == IntPtr.Zero)
            return null;

        try
        {
            if (!QueryServiceStatus(svc, out var status))
                return null;

            return status.CurrentState switch
            {
                1 => "остановлена",
                2 => "запускается",
                3 => "останавливается",
                4 => "работает",
                7 => "на паузе",
                _ => $"состояние {status.CurrentState}",
            };
        }
        finally
        {
            CloseServiceHandle(svc);
        }
    }

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint TokenQuery = 0x0008;
    private const int TokenInformationPrivileges = 3;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const uint RpcAuthnWinNt = 10;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmByteBlob
    {
        public uint Size;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmProvider0
    {
        public Guid ProviderKey;
        public IntPtr Name;
        public IntPtr Description;
        public uint Flags;
        public FwpmByteBlob ProviderData;
        public IntPtr ServiceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FwpmSubLayer0
    {
        public Guid SubLayerKey;
        public IntPtr Name;
        public IntPtr Description;
        public uint Flags;
        public IntPtr ProviderKey;
        public FwpmByteBlob ProviderData;
        public ushort Weight;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeNameW(
        string? systemName,
        ref Luid luid,
        StringBuilder name,
        ref int nameLength);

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

    [DllImport("fwpuclnt.dll", EntryPoint = "FwpmEngineOpen0")]
    private static extern uint FwpmEngineOpen0ReadOnly(
        IntPtr serverName,
        uint authnService,
        IntPtr authIdentity,
        IntPtr session,
        out IntPtr engine);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr engine);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmProviderCreateEnumHandle0(IntPtr engine, IntPtr enumTemplate, out IntPtr enumHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmProviderEnum0(IntPtr engine, IntPtr enumHandle, uint numEntriesRequested, out IntPtr entries, out uint numEntriesReturned);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmProviderDestroyEnumHandle0(IntPtr engine, IntPtr enumHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerCreateEnumHandle0(IntPtr engine, IntPtr enumTemplate, out IntPtr enumHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerEnum0(IntPtr engine, IntPtr enumHandle, uint numEntriesRequested, out IntPtr entries, out uint numEntriesReturned);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerDestroyEnumHandle0(IntPtr engine, IntPtr enumHandle);

    [DllImport("fwpuclnt.dll")]
    private static extern void FwpmFreeMemory0(ref IntPtr pointer);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpForwardTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpInterfaceTable(ushort family, out IntPtr table);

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

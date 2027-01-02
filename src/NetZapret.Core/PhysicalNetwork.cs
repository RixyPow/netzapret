using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace NetZapret.Core;

/// <summary>
/// Есть ли у машины выход в сеть мимо туннелей: физический адаптер с маршрутом по умолчанию.
/// </summary>
/// <remarks>
/// <para>
/// Без него отказы панелей подписок и выходов туннеля ничего не говорят о панелях
/// и выходах. 23.10 (выход из сна) и 24.10 (включение) Wi-Fi у владельца подключался
/// через 3–4 минуты (журнал WLAN: 10:27:37 и 11:30:40), а программа всё это время писала
/// «панель недоступна — соединение не установилось» и «похоже, мёртв выход подписки»;
/// владелец четырежды перезапускал движки и пришёл с «проблемой чтения подписок».
/// Первое же чтение после подключения прочло обе панели.
/// </para>
/// <para>
/// Туннель sing-box — тоже адаптер с адресом и шлюзом, и отличить его
/// можно только по имени: он наш, и назван нами.
/// </para>
/// <para>
/// Адаптеры виртуальных локалок (Radmin VPN, Hamachi) — только если другого
/// нет (<see cref="Pick"/>). Обсуждение №33, 22.10: у человека с Radmin «Обзор
/// резолверов» давал TIMEOUT всем четырём резолверам по DoH, DoT и UDP, а DNS
/// «авто» весь день считал прямой путь мёртвым и спрашивал имена через туннель.
/// Адаптер Radmin стоял в списке Windows раньше Ethernet, а брался первый
/// со шлюзом — Radmin даёт своему адаптеру шлюз в 26.0.0.0/8, и все «прямые»
/// проверки (их сокеты привязаны к этому адаптеру) уходили в его сеть.
/// Шлюза Radmin в отчёте человека нет — снят он не был; без такого шлюза
/// выбор остаётся прежним.
/// </para>
/// </remarks>
public static class PhysicalNetwork
{
    /// <summary>Что сказать вместо отказа панели или выхода, когда сети нет.</summary>
    public const string Offline = "нет сети — компьютер не подключён к Wi-Fi или кабелю";

    /// <summary>
    /// Короткий кэш снимка адаптеров (02.12): <c>GetAllNetworkInterfaces</c>
    /// на Windows дергает <c>GetAdaptersAddresses</c> и при частых вызовах
    /// (замер серверов, вкладка TG Proxy, сторож) стоил секунд задержки.
    /// Сбрасывается сразу при системном событии смены адресов/доступности.
    /// </summary>
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(2);
    private static readonly object CacheGate = new();
    private static List<Candidate>? _cachedCandidates;
    private static bool _cachedTunnelActive;
    private static long _cachedAtTicks;
    private static long _generation;
    private static bool _eventsHooked;

    private static void EnsureEventsHooked()
    {
        if (_eventsHooked)
            return;

        _eventsHooked = true;

        try
        {
            NetworkChange.NetworkAddressChanged += (_, _) => Invalidate();
            NetworkChange.NetworkAvailabilityChanged += (_, _) => Invalidate();
        }
        catch (Exception)
        {
            // Без подписки остаётся короткий срок жизни кэша.
        }
    }

    /// <summary>Сбрасывает кэш снимка сетевых адаптеров.</summary>
    public static void Invalidate()
    {
        lock (CacheGate)
        {
            _cachedAtTicks = 0;
            _generation++;
        }
    }

    private static (List<Candidate>? Candidates, bool TunnelActive) Snapshot()
    {
        long now = Environment.TickCount64;
        long gen;

        lock (CacheGate)
        {
            EnsureEventsHooked();

            if (_cachedAtTicks != 0 && now - _cachedAtTicks < (long)CacheLifetime.TotalMilliseconds)
                return (_cachedCandidates, _cachedTunnelActive);

            gen = _generation;
        }

        var fresh = ReadAll();
        long taken = Environment.TickCount64;

        lock (CacheGate)
        {
            // Если пока шёл ReadAll(), сеть сменилась и Invalidate() увеличил
            // поколение — не штампуем устаревший снимок на 2 секунды.
            if (gen == _generation)
            {
                _cachedCandidates = fresh.Candidates;
                _cachedTunnelActive = fresh.TunnelActive;
                _cachedAtTicks = taken;
            }
        }

        return fresh;
    }

    /// <summary>Краткое состояние основного физического адаптера без записи IP-адресов (для журнала надзора).</summary>
    public sealed record PrimaryNetworkState(int Index, string Name, int NetworkFingerprint);

    /// <summary>
    /// Основной физический адаптер с маршрутом по умолчанию и хэш его шлюзов/адресов;
    /// <c>null</c> — выхода в сеть нет. Внешние и локальные IP наружу не отдаются.
    /// </summary>
    public static PrimaryNetworkState? PrimaryState()
    {
        if (Snapshot().Candidates is not { } candidates || Pick(candidates) is not { } index)
            return null;

        var chosen = candidates.First(c => c.Index == index);
        var hash = new HashCode();

        foreach (var gw in chosen.Gateways
                     .Where(g => g.AddressFamily == AddressFamily.InterNetwork && !g.Equals(IPAddress.Any))
                     .Select(g => g.ToString())
                     .OrderBy(s => s, StringComparer.Ordinal))
        {
            hash.Add(gw, StringComparer.Ordinal);
        }

        foreach (var ip in chosen.Addresses
                     .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                     .Select(a => a.ToString())
                     .OrderBy(s => s, StringComparer.Ordinal))
        {
            hash.Add(ip, StringComparer.Ordinal);
        }

        var name = string.IsNullOrWhiteSpace(chosen.Name) ? $"#{chosen.Index}" : chosen.Name;
        return new PrimaryNetworkState(chosen.Index, name, hash.ToHashCode());
    }

    /// <summary>
    /// Индекс физического адаптера с маршрутом по умолчанию; <c>null</c> — не нашли.
    /// </summary>
    public static int? Interface() => Snapshot().Candidates is { } candidates ? Pick(candidates) : null;

    /// <summary>
    /// Свой IPv4-адрес в домашней сети — у того же адаптера, что <see cref="Interface"/>;
    /// <c>null</c> — сети нет.
    /// </summary>
    /// <remarks>
    /// Для ссылки прокси Telegram с телефона (обсуждение №70): адрес TUN или
    /// виртуальной локалки телефон в той же сети Wi-Fi не достанет.
    /// </remarks>
    public static IPAddress? LocalAddress()
    {
        if (Snapshot().Candidates is not { } candidates || Pick(candidates) is not { } index)
            return null;

        return candidates.First(c => c.Index == index).Addresses.FirstOrDefault(a =>
            a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal));
    }

    private static (List<Candidate>? Candidates, bool TunnelActive) ReadAll()
    {
        var candidates = new List<Candidate>();
        bool tunnelActive = false;

        NetworkInterface[] nics;

        try
        {
            nics = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            // Windows не отдала список адаптеров — считаем, что не нашли.
            return (null, tunnelActive);
        }

        foreach (var nic in nics)
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
                continue;

            if (nic.Name.StartsWith("netzapret", StringComparison.OrdinalIgnoreCase))
            {
                tunnelActive = true;
                continue;
            }

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                || nic.Description.Contains("wintun", StringComparison.OrdinalIgnoreCase)
                || nic.Description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase)
                || IsLinuxVirtualTunnelName(nic.Name))
            {
                continue;
            }

            // Адаптер без IPv4 (Hyper-V vSwitch, Bluetooth PAN, IPv6-only) бросает
            // NetworkInformationException(ProtocolNotSupported) на GetIPv4Properties() —
            // один такой адаптер не должен обрывать обход остальных.
            if (!nic.Supports(NetworkInterfaceComponent.IPv4))
                continue;

            try
            {
                var props = nic.GetIPProperties();

                if (props.GetIPv4Properties()?.Index is not { } index)
                    continue;

                candidates.Add(new Candidate(
                    index,
                    props.GatewayAddresses.Select(g => g.Address).ToList(),
                    props.UnicastAddresses.Select(u => u.Address).ToList(),
                    nic.Name));
            }
            catch (NetworkInformationException)
            {
                // Не удалось прочитать свойства отдельного адаптера — идём к следующему.
            }
        }

        return (candidates, tunnelActive);
    }

    /// <summary>Включённый адаптер-кандидат: индекс IPv4, шлюзы, свои адреса и имя адаптера.</summary>
    internal sealed record Candidate(
        int Index,
        IReadOnlyList<IPAddress> Gateways,
        IReadOnlyList<IPAddress> Addresses,
        string Name = "");

    /// <summary>
    /// Первый адаптер со шлюзом IPv4, кроме виртуальных локалок; их — только
    /// если другого нет.
    /// </summary>
    internal static int? Pick(IReadOnlyList<Candidate> candidates)
    {
        static bool HasGateway(Candidate nic) => nic.Gateways.Any(g =>
            g.AddressFamily == AddressFamily.InterNetwork && !g.Equals(IPAddress.Any));

        static bool VirtualLan(Candidate nic) =>
            nic.Gateways.Concat(nic.Addresses).Any(a =>
                a.AddressFamily == AddressFamily.InterNetwork && Rules.LocalNetworks.IsVirtualLan(a));

        var withGateway = candidates.Where(HasGateway).ToList();

        return (withGateway.FirstOrDefault(nic => !VirtualLan(nic)) ?? withGateway.FirstOrDefault())?.Index;
    }

    /// <summary>Подключена ли машина к сети.</summary>
    public static bool Up() => Interface() is not null;

    /// <summary>
    /// Привязывает сокет к сетевому адаптеру по индексу (<c>IP_UNICAST_IF</c> / <c>IPV6_UNICAST_IF</c>
    /// на Windows и <c>SO_BINDTODEVICE</c> на Linux), чтобы исходящие пакеты шли через
    /// выбранный интерфейс мимо TUN.
    /// </summary>
    public static void BindSocket(Socket socket, int? interfaceIndex)
    {
        if (interfaceIndex is not { } value)
            return;

        if (OperatingSystem.IsWindows())
        {
            const SocketOptionName ipUnicastIf = (SocketOptionName)31;

            if (socket.AddressFamily == AddressFamily.InterNetwork)
            {
                // IP_UNICAST_IF = 31; индекс IPv4 передаётся в сетевом порядке байт.
                socket.SetSocketOption(SocketOptionLevel.IP, ipUnicastIf, IPAddress.HostToNetworkOrder(value));
            }
            else if (socket.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // IPV6_UNICAST_IF = 31; индекс IPv6 передаётся в порядке байт хоста (MSDN).
                socket.SetSocketOption(SocketOptionLevel.IPv6, ipUnicastIf, value);
            }

            return;
        }

        if (OperatingSystem.IsLinux())
        {
            var ifName = ResolveLinuxInterfaceName(value);
            if (!string.IsNullOrWhiteSpace(ifName))
                TryBindSocketLinux(socket, ifName);
        }
    }

    /// <summary>
    /// Проверяет, относится ли имя сетевого интерфейса к виртуальным туннелям Linux
    /// (<c>tun0</c>, <c>wg0</c>, <c>utun0</c>, <c>tailscale0</c>), которые .NET часто
    /// отдаёт с типом <see cref="NetworkInterfaceType.Unknown"/>.
    /// </summary>
    internal static bool IsLinuxVirtualTunnelName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var trimmed = name.Trim();
        return HasPrefixFollowedByDigit(trimmed, "tun")
            || HasPrefixFollowedByDigit(trimmed, "wg")
            || HasPrefixFollowedByDigit(trimmed, "utun")
            || HasPrefixFollowedByDigit(trimmed, "tailscale")
            || trimmed.Equals("tailscale", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("CloudflareWARP", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasPrefixFollowedByDigit(string value, string prefix) =>
        value.Length > prefix.Length
        && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && char.IsAsciiDigit(value[prefix.Length]);

    internal static string? FindInterfaceName(IReadOnlyList<Candidate>? candidates, int interfaceIndex) =>
        candidates?.FirstOrDefault(c => c.Index == interfaceIndex)?.Name;

    private static string? ResolveLinuxInterfaceName(int interfaceIndex)
    {
        if (FindInterfaceName(Snapshot().Candidates, interfaceIndex) is { Length: > 0 } cached)
            return cached;

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.Supports(NetworkInterfaceComponent.IPv4)
                    && nic.GetIPProperties().GetIPv4Properties()?.Index == interfaceIndex
                    && !string.IsNullOrWhiteSpace(nic.Name))
                {
                    return nic.Name;
                }
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    /// <summary>
    /// Привязывает Linux-сокет к сетевому интерфейсу через <c>setsockopt(SOL_SOCKET, SO_BINDTODEVICE)</c>.
    /// Требует <c>CAP_NET_RAW</c> (или ядро Linux 5.7+ для непривилегированного режима); при отказе
    /// по правам возвращает <c>false</c> без исключения, чтобы прямые пробы от обычного пользователя не падали.
    /// </summary>
    internal static bool TryBindSocketLinux(Socket socket, string interfaceName)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(interfaceName))
            return false;

        // IFNAMSIZ в Linux = 16 байт включая завершающий NUL.
        var nameBytes = Encoding.UTF8.GetBytes(interfaceName.Trim() + '\0');
        if (nameBytes.Length > 16)
            return false;

        const int solSocket = 1;
        const int soBindToDevice = 25;

        try
        {
            var handle = socket.SafeHandle;
            bool addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                int fd = unchecked((int)handle.DangerousGetHandle());
                return LinuxSetSockOpt(fd, solSocket, soBindToDevice, nameBytes, nameBytes.Length) == 0;
            }
            finally
            {
                if (addedRef)
                    handle.DangerousRelease();
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    [DllImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    private static extern int LinuxSetSockOpt(int sockfd, int level, int optname, byte[] optval, int optlen);

    /// <summary>Поднят ли наш TUN-адаптер (движок туннеля сейчас перехватывает трафик).</summary>
    public static bool TunnelActive() => Snapshot().TunnelActive;

    /// <summary>
    /// Ждёт сети не дольше <paramref name="limit"/>; <c>true</c> — появилась.
    /// </summary>
    /// <remarks>
    /// Опросом раз в 2 с, а не событием <see cref="NetworkChange"/>: событие
    /// приходит и на подъём нашего же TUN, и проверять адаптеры пришлось бы всё равно.
    /// </remarks>
    public static async Task<bool> WaitAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        // Монотонные часы не ломаются при синхронизации времени NTP или скачке после сна.
        long started = Stopwatch.GetTimestamp();

        while (!Up())
        {
            var remaining = limit - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return false;

            var delay = remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2);
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }
}

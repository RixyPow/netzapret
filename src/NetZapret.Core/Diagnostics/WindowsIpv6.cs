using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace NetZapret.Core.Diagnostics;

/// <summary>
/// Доступен ли IPv6 в Windows для TUN-адаптера: проверка реестра и активных адаптеров.
/// </summary>
/// <remarks>
/// <para>
/// Issue №34 (22.10): у человека туннель не поднимался ни в «Гибриде», ни
/// в «Туннеле» — sing-box падал при запуске «configure tun interface: set ipv6
/// address: Element not found». В реестре стояло <c>DisabledComponents</c>
/// = 0xffffffff (так IPv6 выключают «оптимизаторы»); галочка IPv6 на своём
/// адаптере не помогла — TUN новый адаптер, на него действует системный
/// запрет. Поставил 0, перезагрузился — туннель заработал.
/// </para>
/// <para>
/// Бит 0x10 — «IPv6 выключен на всех адаптерах, кроме туннельных». Туннельные
/// у Windows — ISATAP, 6to4, Teredo (тип 131); Wintun объявляет себя
/// виртуальным (тип 53) и под этот бит попадает. Один бит 0x01 (выключены
/// только Teredo и прочие туннели — частая настройка) нам не мешает и
/// выключенным не считается. Значение читается при загрузке Windows: после
/// правки без перезагрузки реестр и действительность расходятся.
/// </para>
/// <para>
/// Issue №102 (09.12): если человек снял галочку IPv6 на своём адаптере в
/// <c>ncpa.cpl</c>, реестр остаётся чистым, а TUN продолжал получать адрес IPv6
/// и раздавать подставные адреса <c>fc00::/18</c>. Поэтому в режиме
/// <see cref="TunnelIpv6Mode.Auto"/> проверяется ещё и поддержка IPv6 на активных
/// сетевых адаптерах (с приоритетом адаптеров со шлюзом, чтобы виртуальный
/// <c>vEthernet (WSL)</c> не вводил в заблуждение).
/// </para>
/// <para>Только чтение: системные настройки мы не меняем.</para>
/// </remarks>
public static class WindowsIpv6
{
    private const string Key = @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters";

    /// <summary>Бит «выключить IPv6 на всех нетуннельных адаптерах».</summary>
    private const uint NonTunnel = 0x10;

    /// <summary>Снимок сетевого адаптера для проверки поддержки IPv6.</summary>
    public readonly record struct AdapterInfo(
        string Name,
        string Description,
        NetworkInterfaceType Type,
        bool IsUp,
        bool SupportsIpv6,
        bool HasGateway);

    /// <summary>Выключен ли IPv6 в реестре Windows для адаптеров вроде нашего TUN.</summary>
    public static bool Disabled()
    {
        // Параметр DisabledComponents живёт в реестре Windows; на других ОС системного
        // запрета через реестр нет (состояние активных адаптеров проверяется отдельно).
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(Key);
            return Disables(key?.GetValue("DisabledComponents"));
        }
        catch (Exception)
        {
            // Не прочли — считаем, что IPv6 есть: так было всегда.
            return false;
        }
    }

    /// <summary>Значение <c>DisabledComponents</c> выключает IPv6 нашему адаптеру.</summary>
    /// <remarks>REG_DWORD приходит как <see cref="int"/>: 0xffffffff — это −1.</remarks>
    public static bool Disables(object? value) => value switch
    {
        int number => (unchecked((uint)number) & NonTunnel) != 0,
        long number => (unchecked((uint)number) & NonTunnel) != 0,
        _ => false,
    };

    /// <summary>Включать ли IPv6 на TUN с учётом выбора пользователя, реестра и активных адаптеров.</summary>
    public static bool Effective(TunnelIpv6Mode mode) =>
        Resolve(mode, Disabled(), mode == TunnelIpv6Mode.Auto && AnyActiveAdapterSupportsIpv6());

    /// <summary>Чистая логика выбора IPv6 для TUN (проверяется тестами без чтения реестра и адаптеров).</summary>
    public static bool Resolve(TunnelIpv6Mode mode, bool registryDisabled, bool activeAdapterSupportsIpv6)
    {
        // Запрет в реестре (№34) перебивает и ручной «включён»: иначе sing-box
        // упадёт на старте с «set ipv6 address: Element not found».
        if (registryDisabled)
            return false;

        return mode switch
        {
            TunnelIpv6Mode.Off => false,
            TunnelIpv6Mode.On => true,
            _ => activeAdapterSupportsIpv6,
        };
    }

    /// <summary>Поддерживает ли IPv6 хотя бы один активный нетуннельный сетевой адаптер.</summary>
    public static bool AnyActiveAdapterSupportsIpv6()
    {
        try
        {
            var adapters = new List<AdapterInfo>();

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                bool up = nic.OperationalStatus == OperationalStatus.Up;
                bool hasGateway = false;
                bool supportsIpv6 = nic.Supports(NetworkInterfaceComponent.IPv6);

                if (up && !IsIgnoredAdapter(nic.Name, nic.Description, nic.NetworkInterfaceType))
                {
                    try
                    {
                        var props = nic.GetIPProperties();
                        hasGateway = props.GatewayAddresses.Any(g =>
                            (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
                            || (g.Address.AddressFamily == AddressFamily.InterNetworkV6 && !g.Address.Equals(IPAddress.IPv6Any)));

                        // На Linux каждый поднятый интерфейс получает link-local fe80::/64, из-за чего
                        // nic.Supports(IPv6) всегда true даже в сети только с IPv4. Если дать TUN адрес
                        // global IPv6 (fdfe:…), getaddrinfo начнёт выбирать AAAA и сайты вроде YouTube
                        // повиснут по таймауту (замер на Ubuntu 24.04, 02.01.2027). Проверяем реальный
                        // маршрутизируемый IPv6 (глобальный адрес или IPv6-шлюз).
                        if (OperatingSystem.IsLinux())
                        {
                            bool hasV6Gateway = props.GatewayAddresses.Any(g =>
                                g.Address.AddressFamily == AddressFamily.InterNetworkV6
                                && !g.Address.Equals(IPAddress.IPv6Any));
                            bool hasGlobalV6 = props.UnicastAddresses.Any(u =>
                                IsRoutableLinuxIpv6(u.Address));
                            supportsIpv6 = hasV6Gateway || hasGlobalV6;
                        }
                    }
                    catch (NetworkInformationException)
                    {
                    }
                }

                adapters.Add(new AdapterInfo(
                    nic.Name,
                    nic.Description,
                    nic.NetworkInterfaceType,
                    up,
                    supportsIpv6,
                    hasGateway));
            }

            return HasActiveIpv6Adapter(adapters);
        }
        catch (Exception)
        {
            // Ошибка чтения адаптеров — сохраняем прежнее поведение, чтобы не отключить IPv6 случайно.
            return true;
        }
    }

    /// <summary>
    /// Есть ли среди активных сетевых адаптеров поддержка IPv6.
    /// </summary>
    /// <remarks>
    /// Если есть активные адаптеры со шлюзом (физическая сеть/интернет), смотрим только
    /// на них — виртуальные <c>vEthernet (WSL)</c> без шлюза не перевешивают снятую
    /// галочку IPv6 на Ethernet/Wi-Fi. Если активных адаптеров нет вовсе (например,
    /// старт до поднятия сети), возвращаем <c>true</c>, как было до этой проверки.
    /// </remarks>
    public static bool HasActiveIpv6Adapter(IEnumerable<AdapterInfo> adapters)
    {
        var active = adapters
            .Where(a => a.IsUp && !IsIgnoredAdapter(a.Name, a.Description, a.Type))
            .ToList();

        if (active.Count == 0)
            return true;

        var withGateway = active.Where(a => a.HasGateway).ToList();
        var relevant = withGateway.Count > 0 ? withGateway : active;

        return relevant.Any(a => a.SupportsIpv6);
    }

    /// <summary>Является ли IPv6-адрес на Linux глобально маршрутизируемым (не loopback и не link-local <c>fe80::/10</c>).</summary>
    public static bool IsRoutableLinuxIpv6(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return false;

        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            return false;

        if (address.Equals(IPAddress.IPv6Any))
            return false;

        var bytes = address.GetAddressBytes();
        // ULA (fc00::/7) без IPv6-шлюза не даёт выхода в интернет, но может стоять локально.
        return (bytes[0] & 0xFE) != 0xFC;
    }

    private static bool IsIgnoredAdapter(string name, string description, NetworkInterfaceType type) =>
        type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
        || name.StartsWith("netzapret", StringComparison.OrdinalIgnoreCase)
        || description.Contains("sing-tun", StringComparison.OrdinalIgnoreCase)
        || description.Contains("wintun", StringComparison.OrdinalIgnoreCase)
        || description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase)
        || description.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase)
        || description.Contains("OpenVPN", StringComparison.OrdinalIgnoreCase)
        || description.Contains("Radmin", StringComparison.OrdinalIgnoreCase)
        || description.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase)
        || description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
        || description.Contains("Amnezia", StringComparison.OrdinalIgnoreCase);
}

using System.Diagnostics;
using System.Net.NetworkInformation;

namespace NetZapret.Core.Diagnostics;

/// <summary>Чужой VPN-клиент, запущенный рядом с нашим.</summary>
/// <param name="Name">Как его называют люди.</param>
/// <param name="Processes">Номера его процессов — чтобы можно было проверить.</param>
/// <param name="Service">
/// Служба, которая работает и при закрытом клиенте (<c>happd</c>). Сама по себе
/// не мешает: подключится — поднимет туннель, и его поймает <see cref="OtherVpnScan.Tunnels"/>.
/// </param>
public sealed record OtherVpnClient(string Name, IReadOnlyList<int> Processes, bool Service);

/// <summary>Поднятый туннель не нашего движка.</summary>
/// <param name="Name">Имя адаптера в Windows.</param>
/// <param name="Description">Чей драйвер: «sing-tun Tunnel», «Wintun…», «TAP-Windows…».</param>
public sealed record OtherTunnel(string Name, string Description);

/// <summary>Сетевой адаптер — ровно то, по чему судим о туннеле.</summary>
public sealed record AdapterInfo(string Name, string Description, NetworkInterfaceType Type, bool Up);

/// <summary>
/// Ищет VPN-клиенты и их туннели рядом с нашим.
/// </summary>
/// <remarks>
/// <para>
/// Владелец 01.10 держал разом Happ, Zapret GUI, Zapret KVN и NetZapret.
/// Туннель KVN стоял рядом с нашим путём: Windows вела трафик то через
/// Wi-Fi, то в туннель, каждое новое имя разрешалось по 12 с, и замер
/// скорости не мог даже соединиться. До того такие клиенты были видны только
/// в отчёте (<c>network.txt</c>), а «Диагностика» знала лишь чужой десинк.
/// </para>
/// <para>
/// Поломкой считается поднятый чужой туннель, а не запущенный клиент: Happ
/// у владельца открыт почти всегда, и без подключения в режиме TUN он не
/// мешает никому. Запущенный клиент без туннеля — оговорка: подключится —
/// встанет рядом.
/// </para>
/// <para>
/// Только чтение, как и <see cref="OtherBypassScan"/>: закрывать чужое — решение человека.
/// </para>
/// </remarks>
public static class OtherVpnScan
{
    /// <summary>Имя исполняемого файла без расширения → как его назвать.</summary>
    /// <remarks>
    /// sing-box и xray здесь же: Zapret KVN, v2rayN и Throne держат их отдельными
    /// процессами. Свои отличаем по номеру процесса из состояния надзора.
    /// </remarks>
    internal static readonly (string Process, string Name)[] Known =
    [
        ("happ", "Happ"),
        (ServicePrefix + "happd", "Happ (служба)"),
        ("ZapretKVN", "Zapret KVN"),
        ("karing", "Karing"),
        ("Throne", "Throne"),
        ("v2rayN", "v2rayN"),
        ("v2ray", "V2Ray"),
        ("xray", "Xray"),
        ("hiddify", "Hiddify"),
        ("HiddifyNext", "Hiddify"),
        ("HiddifyCli", "Hiddify"),
        ("clash", "Clash"),
        ("clash-verge", "Clash Verge"),
        ("verge-mihomo", "Clash Verge (mihomo)"),
        ("mihomo", "mihomo"),
        ("nekoray", "NekoRay"),
        ("nekobox", "NekoBox"),
        ("AmneziaVPN", "AmneziaVPN"),
        ("Cloudflare WARP", "Cloudflare WARP"),
        (ServicePrefix + "warp-svc", "Cloudflare WARP (служба)"),
        ("Outline", "Outline"),
        ("wireguard", "WireGuard"),
        ("openvpn", "OpenVPN"),
        ("sing-box", "sing-box"),
    ];

    /// <summary>
    /// Пометка службы в <see cref="Known"/>: у владельца 01.10 служба Happ
    /// работала при закрытом Happ, и считать её запущенным клиентом значило
    /// держать в «Диагностике» вечную оговорку.
    /// </summary>
    private const string ServicePrefix = "service:";

    private static readonly Dictionary<string, (string Name, bool Service, int Order)> KnownByProcess = BuildKnownMap();

    private static Dictionary<string, (string Name, bool Service, int Order)> BuildKnownMap()
    {
        var map = new Dictionary<string, (string Name, bool Service, int Order)>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < Known.Length; i++)
        {
            var (entry, name) = Known[i];
            bool service = entry.StartsWith(ServicePrefix, StringComparison.Ordinal);
            var process = service ? entry[ServicePrefix.Length..] : entry;
            map[process] = (name, service, i);
        }

        return map;
    }

    /// <param name="ours">Номера процессов нашего надзора — их не считаем.</param>
    /// <param name="installRoot">
    /// Папка установки NetZapret; если задана, свой <c>sing-box</c> внутри неё не считается
    /// чужим VPN-клиентом даже во время перезапуска с новым PID (отчёт NZ-6AB1F0, 20.12).
    /// </param>
    /// <remarks>По одной записи на клиента: у Hiddify и Happ процессов по несколько.</remarks>
    public static IReadOnlyList<OtherVpnClient> Clients(IReadOnlySet<int> ours, string? installRoot = null)
    {
        if (!ProcessSnapshot.TryList(out var all))
            return [];

        var found = new Dictionary<string, (List<int> Ids, bool Service, int Order)>(StringComparer.Ordinal);

        foreach (var p in all)
        {
            if (ours.Contains(p.Id) || EphemeralProcesses.IsRegistered(p.Id))
                continue;

            if (!KnownByProcess.TryGetValue(p.Name, out var info))
                continue;

            if (p.Name.Equals("sing-box", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(installRoot)
                && IsOwnSingBox(p.Name, ProcessSnapshot.TryGetExecutablePath(p.Id), installRoot))
            {
                continue;
            }

            if (!found.TryGetValue(info.Name, out var entryFound))
                found[info.Name] = entryFound = ([], info.Service, info.Order);

            entryFound.Ids.Add(p.Id);
        }

        return found
            .OrderBy(f => f.Value.Order)
            .Select(f => new OtherVpnClient(f.Key, f.Value.Ids, f.Value.Service))
            .ToList();
    }

    /// <summary>
    /// Является ли процесс <c>sing-box</c> собственным экземпляром внутри папки установки
    /// <paramref name="installRoot"/> (а не чужим клиентом вроде Zapret KVN / Throne / v2rayN).
    /// </summary>
    internal static bool IsOwnSingBox(string processName, string? executablePath, string? installRoot)
    {
        if (!processName.Equals("sing-box", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(executablePath)
            || string.IsNullOrWhiteSpace(installRoot))
        {
            return false;
        }

        return OtherBypassScan.IsPathInsideDirectory(executablePath, installRoot);
    }

    /// <summary>Поднятые туннели, кроме нашего.</summary>
    /// <param name="ourTunnel">Имя адаптера нашего движка (<c>interface_name</c> в конфиге sing-box).</param>
    public static IReadOnlyList<OtherTunnel> Tunnels(string ourTunnel)
    {
        NetworkInterface[] all;

        try
        {
            all = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return [];
        }

        return Foreign(
            all.Select(n => new AdapterInfo(n.Name, n.Description, n.NetworkInterfaceType,
                n.OperationalStatus == OperationalStatus.Up)),
            ourTunnel);
    }

    /// <summary>Чужие поднятые туннели из списка адаптеров.</summary>
    public static IReadOnlyList<OtherTunnel> Foreign(IEnumerable<AdapterInfo> adapters, string ourTunnel) =>
        adapters
            .Where(a => a.Up
                && IsTunnel(a.Description, a.Type)
                && !IsOurTunnel(a.Name, ourTunnel))
            .Select(a => new OtherTunnel(a.Name, a.Description))
            .ToList();

    private static bool IsOurTunnel(string name, string ourTunnel) =>
        string.Equals(name, ourTunnel, StringComparison.OrdinalIgnoreCase)
        || (IsDefaultNetZapretName(ourTunnel) && IsDefaultNetZapretName(name));

    private static bool IsDefaultNetZapretName(string name) =>
        string.Equals(name, "netzapret0", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "netzapret1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "netzapret2", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "netzapret3", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Туннель ли это: Wintun, «sing-tun», TAP, WireGuard.
    /// </summary>
    /// <remarks>
    /// Служебные адаптеры Windows для IPv6 — Teredo, ISATAP, 6to4, IP-HTTPS —
    /// тоже значатся туннелями по типу, но к VPN отношения не имеют, и Teredo
    /// бывает поднят на обычной машине. Принять его за чужой VPN значило бы
    /// показывать красное там, где всё в порядке.
    /// </remarks>
    public static bool IsTunnel(string description, NetworkInterfaceType type)
    {
        foreach (var service in (string[])["Teredo", "ISATAP", "6to4", "IP-HTTPS", "IPHTTPS"])
        {
            if (description.Contains(service, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return description.Contains("tun", StringComparison.OrdinalIgnoreCase)
            || description.Contains("TAP", StringComparison.Ordinal)
            || description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase)
            || description.Contains("tailscale", StringComparison.OrdinalIgnoreCase)
            || (description.Length >= 3
                && description.StartsWith("wg", StringComparison.OrdinalIgnoreCase)
                && char.IsAsciiDigit(description[2]))
            || type == NetworkInterfaceType.Tunnel;
    }
}

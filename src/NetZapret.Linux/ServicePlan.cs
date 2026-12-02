using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NetZapret.Core;

namespace NetZapret.Linux;

internal sealed class ServicePlan
{
    public TunnelPlan? Tunnel { get; init; }

    public CapturePlan? Capture { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ManageSystemDns { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool StrictTunnel { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ClassifierOnly { get; init; }

    public static ServicePlan Read(string path)
    {
        var options = new JsonSerializerOptions { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true };
        var plan = JsonSerializer.Deserialize<ServicePlan>(File.ReadAllText(path), options);

        if (plan is null || (plan.Tunnel is null && plan.Capture is null))
            throw new ArgumentException("Укажите Tunnel, Capture или оба движка.");

        if (plan.StrictTunnel && (plan.Tunnel is null || plan.Capture is not null))
            throw new ArgumentException("Строгий туннель требует VPN без десинка.");

        if (plan.ManageSystemDns && plan.Tunnel is null)
            throw new ArgumentException("Изменение системного DNS требует туннеля.");

        return plan;
    }
}

internal sealed class TunnelPlan
{
    public required string Executable { get; init; }

    public required string ConfigFile { get; init; }

    public TunnelRouting ReadRouting()
    {
        if (!Path.IsPathFullyQualified(ConfigFile) || !Path.IsPathFullyQualified(Executable))
            throw new ArgumentException("Исполняемый файл и конфигурация sing-box требуют абсолютных путей.");

        using var config = JsonDocument.Parse(File.ReadAllText(ConfigFile));
        var inputs = config.RootElement.GetProperty("inbounds").EnumerateArray();
        var tun = inputs.Single(inbound => inbound.GetProperty("type").GetString() == "tun");
        var name = tun.GetProperty("interface_name").GetString() ?? "";

        if (!tun.GetProperty("auto_route").GetBoolean()
            || (tun.TryGetProperty("auto_redirect", out var redirect) && redirect.GetBoolean()))
            throw new ArgumentException("TUN требует auto_route и выключенный auto_redirect.");

        var table = tun.GetProperty("iproute2_table_index").GetInt32();
        var priority = tun.GetProperty("iproute2_rule_index").GetInt32();

        if (!InterfaceName.IsValid(name) || name == "lo" || table < 256 || priority is < 1 or > 32755)
            throw new ArgumentException("Укажите имя TUN, отдельную таблицу и блок приоритетов Linux до lookup main.");

        var addresses = tun.GetProperty("address").EnumerateArray()
            .Select(address => IPAddress.Parse((address.GetString() ?? "").Split('/', 2)[0])).ToArray();

        if (!addresses.Any(a => a.AddressFamily == AddressFamily.InterNetwork))
            throw new ArgumentException("Для этого запуска TUN требуется адрес IPv4.");

        return new TunnelRouting(name, table, priority, addresses.Any(a => a.AddressFamily == AddressFamily.InterNetworkV6));
    }
}

internal sealed record TunnelRouting(string Interface, int TableIndex, int RuleIndex, bool Ipv6);

internal sealed class CapturePlan
{
    public const string TableName = "netzapret_capture";
    public const string GeneratedMark = "0x40000000";
    private static readonly string[] ReservedArguments =
        ["--qnum", "--fwmark", "--daemon", "--pidfile", "--dry-run", "--intercept", "--fuzz"];

    public required string Executable { get; init; }

    public required string OutputInterface { get; init; }

    public required ushort Queue { get; init; }

    public required string[] Destinations { get; init; }

    public ushort[] TcpPorts { get; init; } = [];

    public ushort[] UdpPorts { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProcessTrafficOnly { get; init; }

    public string[] Arguments { get; init; } = [];

    public string[] EngineArguments(string readyFile) =>
        [$"--qnum={Queue}", $"--fwmark={GeneratedMark}", $"--pidfile={readyFile}", .. Arguments];

    public string BuildBatch(Guid key)
    {
        Validate();
        var destinations = Destinations.Select(ParseDestination).ToArray();
        var batch = new StringBuilder()
            .AppendLine($"create table inet {TableName} {{ comment \"{Owner(key)}\"; }}")
            .AppendLine($"add chain inet {TableName} capture {{ type filter hook postrouting priority mangle; policy accept; }}");

        string processFilter = ProcessTrafficOnly
            ? $"meta mark & 0x{ManagedLinuxProfile.DesyncProcessMark:X} != 0 "
            : "";

        foreach (var family in destinations.GroupBy(address => address.Family))
        {
            var selector = family.Key == AddressFamily.InterNetwork ? "ip" : "ip6";
            var targets = string.Join(", ", family.Select(item => item.Text).Distinct(StringComparer.Ordinal));

            AddRules("tcp", TcpPorts);
            AddRules("udp", UdpPorts);

            void AddRules(string protocol, ushort[] ports)
            {
                if (ports.Length == 0)
                    return;

                batch.AppendLine($"add rule inet {TableName} capture oifname \"{OutputInterface}\" meta iif 0 meta mark & {GeneratedMark} == 0 "
                    + processFilter + $"{selector} daddr {{ {targets} }} {protocol} dport {{ {string.Join(", ", ports.Distinct())} }} "
                    + $"counter queue num {Queue} bypass");
            }
        }

        return batch.ToString();
    }

    public static string Owner(Guid key) => $"netzapret-{key:N}";

    private void Validate()
    {
        if (!Path.IsPathFullyQualified(Executable) || !InterfaceName.IsValid(OutputInterface)
            || Queue == 0 || Destinations.Length == 0 || TcpPorts.Length + UdpPorts.Length == 0
            || TcpPorts.Contains((ushort)0) || UdpPorts.Contains((ushort)0))
            throw new ArgumentException("Для NFQUEUE нужны путь к nfqws2, интерфейс, номер очереди, адреса и порты.");

        foreach (var argument in Arguments)
        {
            var option = argument.Split('=', 2)[0];
            if (option.Length <= 2 || !option.StartsWith("--", StringComparison.Ordinal)
                || ReservedArguments.Any(reserved => reserved.StartsWith(option, StringComparison.Ordinal)))
                throw new ArgumentException("Аргументы nfqws2 не могут менять очередь, метку или способ запуска.");
        }
    }

    private static (AddressFamily Family, string Text) ParseDestination(string value)
    {
        if (value.Contains('%'))
            throw new ArgumentException("Укажите адрес без идентификатора зоны IPv6.");

        if (IPAddress.TryParse(value, out var address))
            return (address.AddressFamily, address.ToString());

        if (IPNetwork.TryParse(value, out var network))
            return (network.BaseAddress.AddressFamily, network.ToString());

        throw new ArgumentException("Адрес перехвата должен быть IP или сетью CIDR.");
    }
}

internal static class InterfaceName
{
    public static bool IsValid(string name) =>
        name.Length is > 0 and <= 15 && name[0] != '-' && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
}

using System.Text.Json;
using System.Text.Json.Nodes;

namespace NetZapret.Linux;

internal static class TunnelGuard
{
    internal const string TableName = "netzapret_tunnel_guard";
    private const int SocketMark = 0x20000000;

    public static NftLease Lease(string state) => new(state, TableName, "tunnel-guard-owner");

    public static string SetSocketMark(string config)
    {
        using var document = JsonDocument.Parse(config);
        CheckProxyRoutes(document.RootElement);
        var root = JsonNode.Parse(config)!.AsObject();
        var route = root["route"]!.AsObject();
        route["default_mark"] = SocketMark;
        return root.ToJsonString();
    }

    public static void CheckSocketMark(string configPath)
    {
        using var config = JsonDocument.Parse(File.ReadAllText(configPath));
        if (!config.RootElement.TryGetProperty("route", out var route)
            || !route.TryGetProperty("default_mark", out var mark) || !mark.TryGetInt32(out var value)
            || value != SocketMark)
            throw new InvalidDataException("Строгий туннель требует профиль с зарезервированной меткой исходящего трафика.");
        CheckProxyRoutes(config.RootElement);
    }

    private static void CheckProxyRoutes(JsonElement root)
    {
        if (!root.TryGetProperty("route", out var route) || !route.TryGetProperty("final", out var final)
            || final.ValueKind != JsonValueKind.String || !root.TryGetProperty("outbounds", out var outbounds))
            throw NoProxy();

        var direct = outbounds.EnumerateArray().Where(item => item.GetProperty("type").GetString() == "direct")
            .Select(item => item.GetProperty("tag").GetString()).ToHashSet(StringComparer.Ordinal);
        if (!outbounds.EnumerateArray().Any(item => item.GetProperty("tag").GetString() == final.GetString())
            || direct.Contains(final.GetString()) || UsesDirect(route) || UsesDirect(outbounds))
            throw NoProxy();

        bool UsesDirect(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.Array => element.EnumerateArray().Any(UsesDirect),
            JsonValueKind.Object => element.EnumerateObject().Any(property => property.Name switch
            {
                "outbound" or "detour" or "default" => property.Value.ValueKind == JsonValueKind.String
                    && direct.Contains(property.Value.GetString()),
                "outbounds" => property.Value.EnumerateArray().Any(tag => direct.Contains(tag.GetString())),
                _ => UsesDirect(property.Value),
            }),
            _ => false,
        };

        static InvalidDataException NoProxy() =>
            new("В строгом туннеле маршруты приложений не могут использовать прямой выход.");
    }

    public static string BuildBatch(string tun, Guid key)
    {
        if (!InterfaceName.IsValid(tun) || tun == "lo")
            throw new ArgumentException("Недопустимый интерфейс строгого туннеля.");

        return $$"""
            create table inet {{TableName}} { comment "{{CapturePlan.Owner(key)}}"; }
            add chain inet {{TableName}} local_output { type filter hook output priority filter; policy drop; }
            add rule inet {{TableName}} local_output oifname { "lo", "{{tun}}" } accept
            add rule inet {{TableName}} local_output meta skuid 0 meta mark {{SocketMark}} accept
            add rule inet {{TableName}} local_output meta l4proto ipv6-icmp icmpv6 type { nd-router-solicit, nd-neighbor-solicit, nd-neighbor-advert } accept
            add rule inet {{TableName}} local_output ip daddr 255.255.255.255 udp sport 68 udp dport 67 accept
            add rule inet {{TableName}} local_output ip6 daddr ff02::1:2 udp sport 546 udp dport 547 accept

            """;
    }
}

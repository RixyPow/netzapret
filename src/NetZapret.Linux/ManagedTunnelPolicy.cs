using System.Net;
using System.Text.Json;
using NetZapret.Core;

namespace NetZapret.Linux;

internal static class ManagedTunnelPolicy
{
    public static void Validate(string config, bool desyncByProcess = false)
    {
        using var json = JsonDocument.Parse(config, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = json.RootElement;
        Only(root, "log", "certificate", "inbounds", "outbounds", "dns", "route", "experimental", "endpoints");

        if (!root.TryGetProperty("inbounds", out var inputs) || inputs.ValueKind != JsonValueKind.Array
            || inputs.GetArrayLength() != 1 || Text(inputs[0], "type") != "tun")
            throw Unsupported();

        if (root.TryGetProperty("log", out var log))
            Only(log, "disabled", "level", "timestamp");
        if (root.TryGetProperty("certificate", out var certificate))
        {
            Only(certificate, "store");
            if (Text(certificate, "store") is not (null or "mozilla" or "system"))
                throw Unsupported();
        }
        if (root.TryGetProperty("route", out var route))
            Only(route, "rules", "final", "auto_detect_interface", "default_mark", "default_domain_resolver");

        CheckTypes(root, "outbounds", "direct", "block", "selector", "urltest", "vless", "vmess",
            "trojan", "shadowsocks", "hysteria2", "hysteria", "tuic", "anytls", "socks", "http");
        CheckTypes(root, "endpoints", "wireguard", "masque");
        if (root.TryGetProperty("dns", out var dns))
            CheckTypes(dns, "servers", "https", "tls", "quic", "tcp", "udp", "fakeip", "local");

        if (root.TryGetProperty("experimental", out var experimental))
        {
            Only(experimental, "clash_api", "cache_file");
            if (experimental.TryGetProperty("clash_api", out var api))
            {
                Only(api, "external_controller", "secret");
                if (!IPEndPoint.TryParse(Text(api, "external_controller").AsSpan(), out var endpoint)
                    || !IPAddress.IsLoopback(endpoint.Address) || endpoint.Port == 0
                    || Text(api, "secret") is not { Length: >= 24 })
                    throw Unsupported();
            }
            if (experimental.TryGetProperty("cache_file", out var cache))
            {
                Only(cache, "enabled", "path", "store_masque_config", "store_fakeip");
                if (Text(cache, "path") != "/var/lib/netzapret/engine-cache.db")
                    throw Unsupported();
            }
        }

        CheckNested(root);
        if (desyncByProcess)
        {
            var outbounds = root.GetProperty("outbounds").EnumerateArray();
            if (outbounds.Count(item => Text(item, "tag") == ManagedLinuxProfile.DesyncProcessOutbound
                && Text(item, "type") == "direct" && item.TryGetProperty("routing_mark", out var mark)
                && mark.TryGetInt32(out int value) && value == ManagedLinuxProfile.DesyncProcessMark) != 1
                || !root.GetProperty("route").GetProperty("rules").EnumerateArray().Any(rule =>
                    Text(rule, "outbound") == ManagedLinuxProfile.DesyncProcessOutbound
                    && (rule.TryGetProperty("process_name", out _) || rule.TryGetProperty("process_path", out _))))
                throw Unsupported();
        }
    }

    private static void CheckTypes(JsonElement section, string key, params string[] supported)
    {
        if (!section.TryGetProperty(key, out var list))
            return;
        if (list.ValueKind != JsonValueKind.Array || list.EnumerateArray().Any(item => !supported.Contains(Text(item, "type"))))
            throw Unsupported();
    }

    private static void Only(JsonElement element, params string[] fields)
    {
        if (element.ValueKind != JsonValueKind.Object || element.EnumerateObject().Any(property => !fields.Contains(property.Name)))
            throw Unsupported();
    }

    private static string? Text(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void CheckNested(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                CheckNested(item);
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name == "insecure" && property.Value.ValueKind != JsonValueKind.False
                    || property.Name.EndsWith("_path", StringComparison.Ordinal) && property.Name != "process_path"
                    || property.Name.EndsWith("_directory", StringComparison.Ordinal)
                    || property.Name is "network_namespace" or "netns" or "loopback_address" or "system_interface")
                    throw Unsupported();

                // User-defined HTTP header names are data, not engine configuration fields.
                if (property.Name != "headers")
                    CheckNested(property.Value);
            }
        }
    }

    private static InvalidDataException Unsupported() =>
        new("Профиль содержит возможности sing-box, запрещённые при управляемой установке.");
}

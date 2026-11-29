using System.Globalization;
using System.Text.Json;

namespace NetZapret.Linux;

/// <summary>DNS systemd-resolved for the TUN owned by the current service session.</summary>
internal static class TunnelDns
{
    public const string ResolverAddress = "172.19.0.2";

    public static void CheckProfile(string path)
    {
        using var config = JsonDocument.Parse(File.ReadAllText(path));
        var tun = config.RootElement.GetProperty("inbounds").EnumerateArray()
            .Single(inbound => inbound.GetProperty("type").GetString() == "tun");

        if (!tun.TryGetProperty("address", out var addresses) || addresses.ValueKind != JsonValueKind.Array
            || !addresses.EnumerateArray().Any(address => address.GetString() == "172.19.0.1/30")
            || !tun.TryGetProperty("dns_address", out var dns) || dns.ValueKind != JsonValueKind.Array
            || dns.EnumerateArray().Select(address => address.GetString()).ToArray() is not [ResolverAddress])
            throw new InvalidDataException("Соберите профиль DNS из NetZapret. Для системного DNS нужен резолвер внутри TUN.");
    }

    public static async Task CheckAvailabilityAsync(CancellationToken token)
    {
        var domains = await Command.RunAsync("resolvectl", ["domain"], token);
        EnsureExclusiveRouting(domains);
    }

    internal static void EnsureExclusiveRouting(string domains)
    {
        foreach (var line in domains.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon >= 0 && !string.IsNullOrWhiteSpace(line[(colon + 1)..]))
                throw new InvalidOperationException("В systemd-resolved уже настроены домены DNS. Отключите системный DNS NetZapret или устраните пересечение настроек.");
        }
    }

    public static Task ConfigureAsync(int index, CancellationToken token) =>
        ConfigureAsync(index, (arguments, ct) => Command.RunAsync("resolvectl", arguments, ct), token);

    internal static async Task ConfigureAsync(int index,
        Func<string[], CancellationToken, Task> run, CancellationToken token)
    {
        var link = index.ToString(CultureInfo.InvariantCulture);
        await run(["dns", link, ResolverAddress], token);
        await run(["domain", link, "~."], token);
        await run(["default-route", link, "yes"], token);
    }

    public static Task RevertAsync(int index, CancellationToken token) =>
        Command.RunAsync("resolvectl", ["revert", index.ToString(CultureInfo.InvariantCulture)], token);
}

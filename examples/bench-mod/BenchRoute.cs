using System.IO;
using System.Text.Json.Nodes;
using NetZapret.ModApi;
using NetZapret.Proxy;

namespace NetZapret.BenchMod;

// Не сохраняем тег, ключи или путь к подписке в отчёте. Одна пара на прогон,
// даже если за время теста сторож изменит выбор в auto или перезапустит движок.
internal sealed class BenchRoute(int port, EngineKeys keys, string tag)
{
    internal BenchHistory? History() => BenchHistory.Read(tag);
    internal int Port { get; } = port;
    internal EngineKeys Keys { get; } = keys;
    private const string Prefix = "nzbench-";

    private static JsonObject? Health(JsonObject config) =>
        (config["inbounds"] as JsonArray)?.OfType<JsonObject>().SingleOrDefault(i =>
            (string?)i["tag"] == "health-in" && (string?)i["type"] == "mixed"
            && (string?)i["listen"] == "127.0.0.1");

    private static IEnumerable<string> Servers(JsonObject config)
    {
        if (config["outbounds"] is not JsonArray exits) yield break;
        var selector = exits.OfType<JsonObject>().SingleOrDefault(o =>
            (string?)o["tag"] == "auto" && (string?)o["type"] == "selector");
        if (selector?["outbounds"] is not JsonArray list) yield break;
        var members = list.Select(m => (string?)m).ToHashSet(StringComparer.Ordinal);
        foreach (var o in exits.Concat(config["endpoints"] as JsonArray ?? []).OfType<JsonObject>())
        {
            // Переход на другую группу здесь вновь сделал бы путь зависимым от автоподбора.
            if ((string?)o["tag"] is not { Length: > 0 } tag || !members.Contains(tag)
                || tag is "direct" or "auto" or "auto-latency"
                || (string?)o["detour"] is not (null or "" or "direct")) continue;
            if ((string?)o["type"] is "vless" or "vmess" or "trojan" or "shadowsocks" or "hysteria2"
                or "tuic" or "hysteria" or "anytls" or "socks" or "http" or "masque" or "wireguard")
                yield return tag;
        }
    }

    internal static void Apply(SingBoxHookContext hook)
    {
        var config = hook.Config;
        if (hook.DnsOnly || Health(config)?["users"] is not JsonArray { Count: 1 } users
            || users[0]?["username"]?.GetValue<string>() is not { Length: > 0 } original
            || config["route"]?["rules"] is not JsonArray rules) return;

        var first = new JsonArray();
        foreach (string tag in Servers(config))
        {
            var key = EngineKeys.Generate();
            string name = Prefix + key.User;
            users.Add(new JsonObject { ["username"] = name, ["password"] = key.Password });
            first.Add(new JsonObject
            {
                ["inbound"] = new JsonArray("health-in"),
                ["auth_user"] = new JsonArray(name),
                ["outbound"] = tag
            });
        }
        if (first.Count == 0) return;

        // До прежнего health-in → auto допускается только штатный пользователь.
        // В частности, отсутствие имени при обработке UDP должно давать отказ.
        first.Add(new JsonObject
        {
            ["type"] = "logical", ["mode"] = "and", ["action"] = "reject",
            ["rules"] = new JsonArray(
                new JsonObject { ["inbound"] = new JsonArray("health-in") },
                new JsonObject { ["auth_user"] = new JsonArray(original), ["invert"] = true })
        });
        var rest = rules.ToArray();
        rules.Clear();
        foreach (var rule in rest) first.Add(rule);
        config["route"]!["rules"] = first;
    }

    internal static async Task<BenchRoute> CaptureAsync(ModStatusSnapshot state, CancellationToken ct)
    {
        if (!state.SupervisorAlive || !state.TunnelEnabled) throw new NoTunnelException();
        string? tag = state.WarpEnabled ? "Cloudflare WARP" : state.PreferredServer;
        if (string.IsNullOrWhiteSpace(tag))
        {
            tag = state.ActiveExit;
            if (tag == "auto-latency")
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(3));
                using var clash = new ClashApi();
                tag = await clash.SelectedAsync("auto-latency", limit.Token);
            }
        }
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(tag) || tag is "auto-latency" or "auto" or "direct")
            throw new NoTunnelException();
        var config = JsonNode.Parse(await File.ReadAllTextAsync(EngineKeys.DefaultConfigPath, ct))!.AsObject();
        return Resolve(config, tag);
    }

    internal static BenchRoute Resolve(JsonObject config, string tag)
    {
        var inbound = Health(config);
        if (inbound?["users"] is not JsonArray { Count: > 1 } users
            || inbound["listen_port"]?.GetValue<int>() is not (> 0 and <= 65535)
            || config["route"]?["rules"] is not JsonArray rules) throw new MissingHookException();
        if (!Servers(config).Contains(tag, StringComparer.Ordinal)) throw new UnavailableExitException();

        // Если другой мод поставил впереди неизвестное правило, не гадаем, куда оно ведёт.
        foreach (var rule in rules.OfType<JsonObject>())
        {
            if (rule.Count != 3 || rule["inbound"] is not JsonArray { Count: 1 } targets
                || (string?)targets[0] != "health-in" || rule["auth_user"] is not JsonArray { Count: 1 } auth
                || (string?)auth[0] is not { } name || !name.StartsWith(Prefix, StringComparison.Ordinal))
                break;
            if ((string?)rule["outbound"] != tag) continue;
            var user = users.Skip(1).SingleOrDefault(u => (string?)u?["username"] == name);
            if ((string?)user?["password"] is not { Length: > 0 } password) break;
            return new BenchRoute((int)inbound["listen_port"]!, new EngineKeys("", name, password), tag);
        }
        throw new MissingHookException();
    }
}

internal sealed class MissingHookException : Exception;
internal sealed class UnavailableExitException : Exception;

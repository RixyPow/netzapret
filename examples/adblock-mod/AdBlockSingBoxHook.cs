using System.IO;
using System.Text.Json.Nodes;
using NetZapret.ModApi;

namespace NetZapret.AdBlockMod;

/// <summary>Параметры файлов rule_set, передаваемые в хук sing-box.</summary>
internal sealed record AdBlockHookFiles(
    string BlockPath,
    string AllowPath,
    string Format,
    bool BlockInRoute);

/// <summary>
/// Модификация JSON-конфига <c>sing-box</c> через <see cref="IModContext.RegisterSingBoxHook"/>:
/// подключает два локальных <c>rule_set</c> (<c>mod-adblock</c> и <c>mod-adblock-allow</c>)
/// и вставляет логическое DNS-правило <c>predefined/NXDOMAIN</c> строго до <c>fakeip</c>.
/// </summary>
internal static class AdBlockSingBoxHook
{
    public const string BlockTag = "mod-adblock";
    public const string AllowTag = "mod-adblock-allow";

    /// <summary>
    /// Применяет правки AdBlock к JSON-дереву <c>singbox.json</c>.
    /// Работает в режимах с туннелем и в режиме <c>DnsOnly</c> («Десинк» с DNS-движком).
    /// </summary>
    public static bool Apply(SingBoxHookContext hook, AdBlockHookFiles files)
    {
        if (string.IsNullOrWhiteSpace(files.BlockPath) || !File.Exists(files.BlockPath))
        {
            hook.Log("файл списка блокировки не найден — хук пропущен");
            return false;
        }

        if (string.IsNullOrWhiteSpace(files.AllowPath) || !File.Exists(files.AllowPath))
        {
            hook.Log("файл исключений не найден — хук пропущен");
            return false;
        }

        if (hook.Config["route"] is not JsonObject route ||
            hook.Config["dns"]?["rules"] is not JsonArray dnsRules)
        {
            return false;
        }

        var ruleSets = route["rule_set"] as JsonArray;
        if (ruleSets is null)
        {
            ruleSets = [];
            route["rule_set"] = ruleSets;
        }

        UpsertLocalRuleSet(ruleSets, BlockTag, files.Format, files.BlockPath);
        UpsertLocalRuleSet(ruleSets, AllowTag, files.Format, files.AllowPath);

        // Удаляем старое правило мода, если хук вызывается повторно на том же дереве.
        RemoveExistingAdBlockRule(dnsRules);

        // Вставляем после служебных правил начала списка (use-application-dns.net,
        // hosts-override, DirectBypassDomains), но строго до fakeip и WithoutAddressHints.
        // Без query_type — чтобы NXDOMAIN возвращался на A, AAAA, HTTPS и SVCB сразу.
        int dnsInsertAt = FindDnsInsertIndex(dnsRules);
        dnsRules.Insert(dnsInsertAt, CreateLogicalRule(
            action: "predefined",
            extraPropName: "rcode",
            extraPropValue: "NXDOMAIN"));

        // Опциональное правило в route.rules для отсечения хвостов уже закэшированных FakeIP.
        if (files.BlockInRoute && !hook.DnsOnly && route["rules"] is JsonArray routeRules)
        {
            RemoveExistingAdBlockRule(routeRules);
            int routeInsertAt = FindRouteInsertIndex(routeRules);
            routeRules.Insert(routeInsertAt, CreateLogicalRule(action: "reject"));
        }

        hook.Log($"подключён AdBlock ({files.Format}, режим={hook.Mode}, dnsOnly={hook.DnsOnly})");
        return true;
    }

    /// <summary>Проверяет, содержит ли уже записанный на диск <c>singbox.json</c> наши <c>rule_set</c>.</summary>
    public static bool IsActiveInConfigFile(string singBoxConfigPath)
    {
        try
        {
            if (!File.Exists(singBoxConfigPath))
                return false;

            var text = File.ReadAllText(singBoxConfigPath);
            return text.Contains($"\"{BlockTag}\"", StringComparison.Ordinal)
                && text.Contains($"\"{AllowTag}\"", StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void UpsertLocalRuleSet(JsonArray ruleSets, string tag, string format, string path)
    {
        for (int i = ruleSets.Count - 1; i >= 0; i--)
        {
            if (ruleSets[i] is JsonObject existing &&
                string.Equals((string?)existing["tag"], tag, StringComparison.Ordinal))
            {
                ruleSets.RemoveAt(i);
            }
        }

        ruleSets.Add(new JsonObject
        {
            ["tag"] = tag,
            ["type"] = "local",
            ["format"] = format,
            ["path"] = path,
        });
    }

    private static JsonObject CreateLogicalRule(
        string action,
        string? extraPropName = null,
        string? extraPropValue = null)
    {
        // Логическое правило "в чёрном списке И НЕ в исключениях":
        // исключённый сайт (или его поддомен) падает дальше в штатные правила DNS NetZapret,
        // сохраняя и VPN-маршрутизацию (fakeip), и прямой/десинк-путь без потерь.
        var rule = new JsonObject
        {
            ["type"] = "logical",
            ["mode"] = "and",
            ["rules"] = new JsonArray
            {
                new JsonObject
                {
                    ["rule_set"] = new JsonArray { BlockTag },
                },
                new JsonObject
                {
                    ["rule_set"] = new JsonArray { AllowTag },
                    ["invert"] = true,
                },
            },
            ["action"] = action,
        };

        if (extraPropName is not null && extraPropValue is not null)
            rule[extraPropName] = extraPropValue;

        return rule;
    }

    private static void RemoveExistingAdBlockRule(JsonArray rules)
    {
        for (int i = rules.Count - 1; i >= 0; i--)
        {
            if (rules[i] is not JsonObject obj)
                continue;

            if (string.Equals((string?)obj["type"], "logical", StringComparison.Ordinal) &&
                obj["rules"] is JsonArray sub &&
                sub.Any(n => n?["rule_set"] is JsonArray rs && rs.Any(t => (string?)t == BlockTag)))
            {
                rules.RemoveAt(i);
            }
        }
    }

    private static int FindDnsInsertIndex(JsonArray dnsRules)
    {
        int insertAt = 0;

        for (int i = 0; i < dnsRules.Count; i++)
        {
            if (dnsRules[i] is not JsonObject rule)
                break;

            // Пропускаем в самом начале:
            // 1) сигнал Firefox (use-application-dns.net -> predefined NXDOMAIN);
            // 2) подставленные адреса (server == "pinned");
            // 3) служебный bootstrap-резолв (DirectBypassDomains транспортных модов);
            // 4) прямое точное правило DirectBypassDomains (без bootstrap).
            if (IsFirefoxCanaryRule(rule) ||
                string.Equals((string?)rule["server"], "pinned", StringComparison.Ordinal) ||
                string.Equals((string?)rule["server"], "bootstrap", StringComparison.Ordinal) ||
                (rule.ContainsKey("domain") && !rule.ContainsKey("domain_suffix") && string.Equals((string?)rule["server"], "remote", StringComparison.Ordinal)))
            {
                insertAt = i + 1;
                continue;
            }

            break;
        }

        return insertAt;
    }

    private static bool IsFirefoxCanaryRule(JsonObject rule)
    {
        if (rule["domain"] is not JsonArray domains)
            return false;

        return domains.Any(n => string.Equals((string?)n, "use-application-dns.net", StringComparison.OrdinalIgnoreCase));
    }

    private static int FindRouteInsertIndex(JsonArray routeRules)
    {
        // Между sniff и hijack-dns стоят ранние правила обхода (health-in, процессы,
        // серверы модов и т. п.), поэтому ищем последний hijack-dns / sniff по всему массиву.
        int lastPreRule = -1;

        for (int i = 0; i < routeRules.Count; i++)
        {
            if (routeRules[i] is not JsonObject rule)
                continue;

            var action = (string?)rule["action"];
            if (action is "sniff" or "hijack-dns")
                lastPreRule = i;
        }

        return lastPreRule + 1;
    }
}

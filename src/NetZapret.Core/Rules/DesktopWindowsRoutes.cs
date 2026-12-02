using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace NetZapret.Core.Rules;

/// <summary>Domain routing changes passed from the shared desktop to the Windows engine.</summary>
public static class DesktopWindowsRoutes
{
    public const string Switch = "--apply-desktop-routes";
    public const int InvalidRequest = 2;
    public const int EnginesRunning = 3;
    public const int UnsupportedMode = 4;

    private const int MaxPayloadLength = 16_000;

    public sealed record DomainRoute([property: JsonRequired] string Value, [property: JsonRequired] RoutingMode Mode);

    public static string Encode(string yaml)
    {
        var rules = RuleSetLoader.Load(yaml, strict: true).RuleSet.Rules;
        if (rules.Any(rule => rule.Match != MatchKind.Domain))
            throw new RuleConfigurationException("В Windows из общего профиля можно применить только правила по доменам.");

        var routes = Validate(rules.Select(rule => new DomainRoute(rule.Value, rule.Mode)));
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(routes));
        if (payload.Length > MaxPayloadLength)
            throw new RuleConfigurationException("Слишком много доменов для одного применения в Windows.");

        return payload;
    }

    public static IReadOnlyList<DomainRoute> Decode(string payload)
    {
        if (payload.Length is 0 or > MaxPayloadLength)
            throw Invalid();

        try
        {
            return Validate(JsonSerializer.Deserialize<DomainRoute[]>(Convert.FromBase64String(payload)) ?? []);
        }
        catch (Exception error) when (error is JsonException or FormatException)
        {
            throw Invalid();
        }
    }

    public static string Merge(string? existingYaml, IReadOnlyList<DomainRoute> routes, string? defaultDesyncRecipe)
    {
        var root = new YamlMappingNode();
        if (existingYaml is not null)
        {
            RuleSetLoader.Load(existingYaml);
            var input = new YamlStream();
            input.Load(new StringReader(existingYaml));
            root = input.Documents.Count == 1 && input.Documents[0].RootNode is YamlMappingNode existing
                ? existing : throw Invalid();
        }

        var rulesKey = new YamlScalarNode("rules");
        if (!root.Children.TryGetValue(rulesKey, out var node) || node is YamlScalarNode)
            root.Children[rulesKey] = node = new YamlSequenceNode();

        if (node is not YamlSequenceNode rules)
            throw Invalid();

        var changed = new List<YamlNode>();
        foreach (var route in routes)
        {
            var entry = rules.Children.OfType<YamlMappingNode>().FirstOrDefault(candidate =>
                string.Equals(Read(candidate, "match")?.Trim(), "domain", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Read(candidate, "value")?.Trim(), route.Value, StringComparison.OrdinalIgnoreCase));

            var mode = route.Mode switch
            {
                RoutingMode.Desync => "desync",
                RoutingMode.Proxy => "proxy",
                _ => "direct",
            };

            if (entry is null)
            {
                entry = new YamlMappingNode { { "match", "domain" }, { "value", route.Value } };
                changed.Add(entry);
            }
            else if (!SameMode(entry, mode))
            {
                // Server selection, recipes and pins belong to the previous route.
                foreach (var field in new[] { "server", "recipe", "special", "pin", "pin_hosts" })
                    entry.Children.Remove(new YamlScalarNode(field));
            }

            entry.Children[new YamlScalarNode("mode")] = new YamlScalarNode(mode);
            entry.Children.Remove(new YamlScalarNode("enabled"));

            if (route.Mode == RoutingMode.Desync && string.IsNullOrWhiteSpace(Read(entry, "recipe"))
                && defaultDesyncRecipe is not null)
                entry.Children[new YamlScalarNode("recipe")] = new YamlScalarNode(defaultDesyncRecipe);
        }

        for (int i = 0; i < changed.Count; i++)
            rules.Children.Insert(i, changed[i]);

        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(root)).Save(writer);
        var merged = writer.ToString();
        RuleSetLoader.Load(merged);
        return merged;
    }

    private static string? Read(YamlMappingNode map, string field) =>
        map.Children.TryGetValue(new YamlScalarNode(field), out var node) && node is YamlScalarNode scalar
            ? scalar.Value : null;

    private static bool SameMode(YamlMappingNode entry, string mode)
    {
        var stored = Read(entry, "mode")?.Trim();
        return string.Equals(stored, mode, StringComparison.OrdinalIgnoreCase)
            || (mode == "desync" && string.Equals(stored, "zapret", StringComparison.OrdinalIgnoreCase));
    }

    private static DomainRoute[] Validate(IEnumerable<DomainRoute> routes)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<DomainRoute>();
        var idn = new IdnMapping { UseStd3AsciiRules = true };
        foreach (var route in routes)
        {
            if (route?.Value is not { Length: > 0 and <= 253 } value
                || route.Mode is not (RoutingMode.Direct or RoutingMode.Desync or RoutingMode.Proxy))
                throw Invalid();

            bool suffix = value.StartsWith("*.", StringComparison.Ordinal);
            string host;
            try
            {
                host = idn.GetAscii((suffix ? value[2..] : value).TrimEnd('.')).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                throw Invalid();
            }

            if (!host.Contains('.') || Uri.CheckHostName(host) != UriHostNameType.Dns)
                throw Invalid();

            var normalized = suffix ? "*." + host : host;
            if (!seen.Add(normalized))
                throw new RuleConfigurationException($"Повторяющийся домен в профиле: {normalized}.");

            result.Add(new DomainRoute(normalized, route.Mode));
        }

        if (result.Count == 0)
            throw new RuleConfigurationException("В профиле нет активных правил по доменам.");

        return result.ToArray();
    }

    private static RuleConfigurationException Invalid() =>
        new("Некорректный запрос маршрутов для Windows. Укажите домен, например example.org или *.example.org.");
}

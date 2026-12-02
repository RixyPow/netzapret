using NetZapret.Core.Rules;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace NetZapret.Desktop;

internal sealed record RoutingTemplate(string Id, string Title, string Mode, string Operating, string Default,
    string Description, (string Host, RoutingMode Mode)[] Domains)
{
    public override string ToString() => Title;
}

internal static class RoutingTemplates
{
    private static readonly string[] Video = ["*.youtube.com", "*.googlevideo.com", "*.ytimg.com", "youtu.be"];
    private static readonly string[] Chat = ["*.discord.com", "*.discord.gg", "*.discordapp.com", "*.discordapp.net"];

    internal static IReadOnlyList<RoutingTemplate> Selections { get; } =
    [
        new("vpn", "Весь трафик через VPN", ProfileCompiler.VpnMode, "vpn", "proxy",
            "VPN для всего трафика по умолчанию. Можно добавить прямые исключения.", []),
        new("selected", "Только выбранное через VPN", ProfileCompiler.VpnMode, "selective", "direct",
            "Домены Discord добавляются через VPN. Остальные подключения идут напрямую.",
            Chat.Select(host => (host, RoutingMode.Proxy)).ToArray()),
        new("zapret", "Только Zapret", ProfileCompiler.DesyncMode, "desync", "direct",
            "Профиль без VPN-ключа. Домены YouTube добавляются в Zapret.",
            Video.Select(host => (host, RoutingMode.Desync)).ToArray()),
        new("hybrid", "Гибрид · VPN и Zapret", ProfileCompiler.HybridMode, "selective", "direct",
            "Discord через VPN, YouTube через Zapret. Для VPN по доменам в Linux требуется системный DNS.",
            [.. Chat.Select(host => (host, RoutingMode.Proxy)), .. Video.Select(host => (host, RoutingMode.Desync))]),
    ];

    internal static RoutingTemplate Recommend(string mode) => Selections.First(item => item.Mode == mode);

    internal static string Apply(string yaml, RoutingTemplate template)
    {
        var root = Read(yaml);
        root.Children[new YamlScalarNode("mode")] = new YamlScalarNode(template.Operating);
        if (!root.Children.TryGetValue(new YamlScalarNode("default"), out var setting))
        {
            setting = new YamlMappingNode();
            root.Add("default", setting);
        }

        if (setting is not YamlMappingNode map)
            throw InvalidYaml();

        map.Children[new YamlScalarNode("mode")] = new YamlScalarNode(template.Default);
        var rules = Rules(root);
        foreach (var (host, mode) in template.Domains)
        {
            if (Find(rules, "domain", host) < 0)
                rules.Add(Create("domain", host, mode));
        }

        return Write(root);
    }

    internal static string Upsert(string yaml, MatchKind match, string input, RoutingMode mode)
    {
        var (key, value) = Normalize(match, input);
        var root = Read(yaml);
        var rules = Rules(root);
        int index = Find(rules, key, value);
        var rule = Create(key, value, mode);
        if (index >= 0)
            rules.Children[index] = rule;
        else
            rules.Children.Insert(0, rule);

        return Write(root);
    }

    internal static string Remove(string yaml, MatchKind match, string input)
    {
        var (key, value) = Normalize(match, input);
        var root = Read(yaml);
        var rules = Rules(root);
        int index = Find(rules, key, value);
        if (index >= 0)
            rules.Children.RemoveAt(index);
        return Write(root);
    }

    private static (string Match, string Value) Normalize(MatchKind match, string input)
    {
        var value = input.Trim();
        if (value.Length is 0 or > 1024 || value.Any(char.IsControl))
            throw new RuleConfigurationException("Введите одно имя домена или программы.");

        if (match == MatchKind.Process)
            return ("process", value);

        bool suffix = value.StartsWith("*.", StringComparison.Ordinal);
        try
        {
            var name = new System.Globalization.IdnMapping().GetAscii(suffix ? value[2..].TrimEnd('.') : value.TrimEnd('.'));
            if (Uri.CheckHostName(name) == UriHostNameType.Dns && name.Contains('.'))
                return ("domain", (suffix ? "*." : "") + name.ToLowerInvariant());
        }
        catch (ArgumentException) { }

        throw new RuleConfigurationException("Укажите домен, например example.org или *.example.org.");
    }

    private static int Find(YamlSequenceNode rules, string match, string value)
    {
        for (int i = 0; i < rules.Children.Count; i++)
        {
            if (rules.Children[i] is YamlMappingNode rule
                && Text(rule, "match") == match && string.Equals(Text(rule, "value"), value,
                    match == "process" && !OperatingSystem.IsWindows()
                        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static string? Text(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) && value is YamlScalarNode text ? text.Value : null;

    private static YamlMappingNode Create(string match, string value, RoutingMode mode) => new()
    {
        { "match", match },
        { "value", new YamlScalarNode(value) { Style = ScalarStyle.DoubleQuoted } },
        { "mode", mode switch { RoutingMode.Proxy => "proxy", RoutingMode.Desync => "desync", _ => "direct" } },
    };

    private static YamlMappingNode Read(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            return new YamlMappingNode();
        var stream = new YamlStream();
        try { stream.Load(new StringReader(yaml)); }
        catch (YamlException) { throw InvalidYaml(); }

        return stream.Documents.Count == 1 && stream.Documents[0].RootNode is YamlMappingNode root
            ? root : throw InvalidYaml();
    }

    private static YamlSequenceNode Rules(YamlMappingNode root)
    {
        if (!root.Children.TryGetValue(new YamlScalarNode("rules"), out var node))
        {
            node = new YamlSequenceNode();
            root.Add("rules", node);
        }

        return node as YamlSequenceNode ?? throw InvalidYaml();
    }

    private static string Write(YamlMappingNode root)
    {
        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(root)).Save(writer, assignAnchors: false);
        var yaml = writer.ToString();
        RuleSetLoader.Load(yaml, strict: true);
        return yaml;
    }

    private static RuleConfigurationException InvalidYaml() =>
        new("Исправьте YAML в редакторе маршрутов перед изменением правил.");
}

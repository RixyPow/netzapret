using System.Net;
using System.Text.Json.Nodes;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Подсети в «Маршрутах» и адреса в своих списках (владелец 12.10).
/// </summary>
/// <remarks>
/// До этого поле «Маршрутов» принимало «45.82.160.0/24» за имя без маски,
/// а свой список R.E.P.O. из пяти адресов при правиле по именам не совпадал
/// ни с чем — молча: <c>nz where 45.82.160.159</c> отвечал «по умолчанию».
/// </remarks>
public sealed class SubnetRoutesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"netzapret-subnet-{Guid.NewGuid():N}");

    public SubnetRoutesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("45.82.160.159", "45.82.160.159")]
    [InlineData(" 45.82.160.0/24 ", "45.82.160.0/24")]
    [InlineData("45.82.160.159/24", "45.82.160.0/24")]
    [InlineData("10.1.2.3/32", "10.1.2.3")]
    [InlineData("161.156.0.0/18", "161.156.0.0/18")]
    [InlineData("2001:db8::1/48", "2001:db8::/48")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    public void AnAddressOrSubnetIsRecognised(string typed, string expected)
    {
        Assert.Equal(expected, AddressInput.Normalize(typed));
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("45")]
    [InlineData("1.2")]
    [InlineData("1.2.3")]
    [InlineData("0.0.0.0/0")]
    [InlineData("1.2.3.4/33")]
    [InlineData("1.2.3.4/x")]
    [InlineData("1.2.3.4 # сервер")]
    [InlineData("")]
    [InlineData(null)]
    public void NotAnAddressIsRefused(string? typed)
    {
        Assert.Null(AddressInput.Normalize(typed));
    }

    /// <summary>Адрес — не имя сайта: прежде маску срезало, и адрес уходил в правило по имени.</summary>
    [Theory]
    [InlineData("45.82.160.0/24")]
    [InlineData("45.82.160.159")]
    public void AnAddressIsNotADomain(string typed)
    {
        Assert.Null(DomainInput.Normalize(typed));
        Assert.Equal("example.com", DomainInput.Normalize("https://example.com/page"));
    }

    private string OwnList(params string[] lines)
    {
        var value = OwnLists.Create("repo", lines, _root);
        return value;
    }

    private (RuleEngine Engine, RuleSet RuleSet) Load(string value, string mode)
    {
        var loaded = RuleSetLoader.Load($"mode: selective\nrules:\n  - match: hostlist\n    value: \"{value}\"\n    mode: {mode}\n");
        RuleSetExpander.Expand(loaded.RuleSet, _root);
        return (loaded, loaded.RuleSet);
    }

    private static ConnectionEvent To(string address, string? host = null) => new()
    {
        Timestamp = DateTimeOffset.Now,
        Protocol = ProtocolKind.Udp,
        RemoteAddress = IPAddress.Parse(address),
        RemotePort = 27001,
        Hostname = host,
    };

    /// <summary>Свой список с адресами совпадает и по адресу, и по имени — одним маршрутом.</summary>
    [Fact]
    public void OwnListAddressesRouteLikeItsNames()
    {
        var value = OwnList("exitgames.com", "45.82.160.0/24", "216.120.180.19");
        var (engine, _) = Load(value, "proxy");

        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(To("45.82.160.159")).Mode);
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(To("216.120.180.19")).Mode);
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(To("8.8.8.8", "gclux1113.exitgames.com")).Mode);
        Assert.NotEqual(RoutingMode.Proxy, engine.Evaluate(To("45.82.161.1")).Mode);
    }

    /// <summary>
    /// В конфиг туннеля адреса своего списка идут ip_cidr того же правила и в маршруты
    /// TUN — иначе при выборочном перехвате UDP к ним в туннель не попал бы.
    /// Имена — без адресов: адрес именем дал бы fakeip несуществующему имени.
    /// </summary>
    [Fact]
    public void OwnListAddressesReachTheTunnelConfig()
    {
        var value = OwnList("exitgames.com", "45.82.160.0/24");
        var (_, ruleSet) = Load(value, "proxy");

        var json = new SingBoxConfigCompiler().Compile(ruleSet, [], new SingBoxOptions()).Json;
        var root = JsonNode.Parse(json)!;

        var rule = root["route"]!["rules"]!.AsArray().OfType<JsonObject>()
            .Single(r => r["ip_cidr"] is JsonArray cidrs && cidrs.Any(c => c!.GetValue<string>() == "45.82.160.0/24"));

        Assert.Contains("exitgames.com", rule["domain_suffix"]!.AsArray().Select(d => d!.GetValue<string>()));
        Assert.DoesNotContain("45.82.160.0/24", rule["domain_suffix"]!.AsArray().Select(d => d!.GetValue<string>()));
        Assert.Contains("45.82.160.0/24", json);
    }

    /// <summary>Список из одних адресов не выпадает из конфига как «пустой».</summary>
    [Fact]
    public void AnAddressOnlyListIsNotDropped()
    {
        var value = OwnList("45.82.160.159", "216.120.180.19");
        var (engine, ruleSet) = Load(value, "proxy");

        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(To("216.120.180.19")).Mode);

        var json = new SingBoxConfigCompiler().Compile(ruleSet, [], new SingBoxOptions()).Json;
        Assert.Contains("216.120.180.19", json);
    }

    /// <summary>
    /// Одиночный адрес — сетью /32 и в маршрутах TUN, и в правиле. 13.10 у
    /// владельца адрес «через VPN» из «Маршрутов» шёл в route_address без
    /// маски, и sing-box отвергал весь конфиг — туннель не поднимался.
    /// Тест выше этого не ловил: он искал адрес в тексте, а движком не проверял.
    /// </summary>
    [Fact]
    public void ASingleAddressGoesAsANetworkAndTheEngineTakesIt()
    {
        var value = OwnList("216.120.180.19", "2001:db8::7");
        var (_, fromList) = Load(value, "proxy");
        var single = RuleSetLoader.Load("mode: selective\nrules:\n  - match: ip\n    value: \"35.190.80.1\"\n    mode: proxy\n").RuleSet;

        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = "NL",
            Host = "nl.example.com",
            Port = 443,
            Credential = "PLACEHOLDER",
            Transport = "tcp",
            Security = "tls",
            Sni = "nl.example.com",
        };

        foreach (var (ruleSet, expected) in new[] { (fromList, "216.120.180.19/32"), (single, "35.190.80.1/32") })
        {
            var json = new SingBoxConfigCompiler().Compile(ruleSet, [server], new SingBoxOptions { Scope = TunnelScope.ProxyOnly }).Json;
            var root = JsonNode.Parse(json)!;

            var routed = root["inbounds"]!.AsArray().OfType<JsonObject>()
                .SelectMany(i => i["route_address"]?.AsArray() ?? [])
                .Select(a => a!.GetValue<string>())
                .ToList();

            Assert.Contains(expected, routed);
            Assert.All(routed, a => Assert.Contains("/", a));

            var check = SingBoxCheck.Run(json);
            Assert.True(check.Ok, check.Said);
        }
    }

    [Theory]
    [InlineData("35.190.80.1", "35.190.80.1/32")]
    [InlineData("2001:db8::7", "2001:db8::7/128")]
    [InlineData("45.82.160.0/24", "45.82.160.0/24")]
    [InlineData("45.82.160.17/24", "45.82.160.0/24")]
    [InlineData("::ffff:8.8.8.8/128", "8.8.8.8/32")]
    [InlineData(" 8.8.8.8 ", "8.8.8.8/32")]
    public void AnAddressBecomesANetwork(string value, string expected) =>
        Assert.Equal(expected, SingBoxConfigCompiler.Prefix(value));

    /// <summary>
    /// Отчёт NZ-3756A5 (26.12): неканонические CIDR с ненулевыми хостовыми битами и
    /// немаршрутизируемые Windows-префиксы в <c>route_address</c> проходят <c>sing-box check</c>,
    /// но валят запуск TUN с <c>starting TUN interface: The parameter is incorrect.</c>
    /// </summary>
    [Fact]
    public void TunRouteAddressCanonicalizesHostBitsAndDropsNonRoutablePrefixes()
    {
        var ruleSet = RuleSetLoader.Load("""
            mode: selective
            rules:
              - match: domain
                value: "example.com"
                mode: proxy
            """).RuleSet;

        var server = new ProxyServer
        {
            Tag = "nl",
            Protocol = ProxyProtocol.Vless,
            Host = "198.51.100.10",
            Port = 443,
            Credential = "PLACEHOLDER",
            Transport = "tcp",
            Security = "tls",
            Sni = "nl.example.com",
        };

        var compiled = new SingBoxConfigCompiler().Compile(ruleSet, [server], new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
            Ipv6 = true,
            DnsServerAddresses = ["8.8.8.8/32", "192.168.1.1/32", "fe80::1/128"],
            HybridProcessCaptureAddresses =
            [
                "198.51.100.77/24",        // ненулевые биты хоста → 198.51.100.0/24
                "2001:db8::abcd/64",       // ненулевые биты хоста IPv6 → 2001:db8::/64
                "::ffff:203.0.113.5/128",  // IPv4-mapped → 203.0.113.5/32
                "0.0.0.0/24",
                "0.0.0.0/0",
                "127.0.2.2/32",
                "::ffff:127.0.2.2/128",
                "224.0.0.251/32",
                "240.0.0.0/24",
                "255.255.255.255/32",
                "172.19.0.0/24",
                "172.19.0.1/32",
                "::/64",
                "::1/128",
                "ff02::/16",
                "::ffff:0:0/80",
                "fec0:0:0:ffff::1/128",
                "fdfe:dcba:9876::/64",
                "bad/cidr",
            ],
        });

        var root = JsonNode.Parse(compiled.Json)!;
        var routed = root["inbounds"]!.AsArray().OfType<JsonObject>()
            .SelectMany(i => i["route_address"]?.AsArray() ?? [])
            .Select(a => a!.GetValue<string>())
            .ToList();

        Assert.Contains("198.18.0.0/15", routed);
        Assert.Contains("fc00::/18", routed);
        Assert.Contains("8.8.8.8/32", routed);
        Assert.Contains("192.168.1.1/32", routed);
        Assert.Contains("fe80::1/128", routed);
        Assert.Contains("198.51.100.0/24", routed);
        Assert.Contains("2001:db8::/64", routed);
        Assert.Contains("203.0.113.5/32", routed);

        Assert.DoesNotContain("198.51.100.77/24", routed);
        Assert.DoesNotContain("2001:db8::abcd/64", routed);
        Assert.DoesNotContain(routed, r => r.StartsWith("0.", StringComparison.Ordinal));
        Assert.DoesNotContain(routed, r => r.StartsWith("127.", StringComparison.Ordinal));
        Assert.DoesNotContain(routed, r => r.StartsWith("224.", StringComparison.Ordinal));
        Assert.DoesNotContain(routed, r => r.StartsWith("240.", StringComparison.Ordinal));
        Assert.DoesNotContain(routed, r => r.StartsWith("255.", StringComparison.Ordinal));
        Assert.DoesNotContain(routed, r => r.StartsWith("172.19.", StringComparison.Ordinal));
        Assert.DoesNotContain(routed, r => r.StartsWith("::/", StringComparison.Ordinal));
        Assert.DoesNotContain(routed, r => r.StartsWith("::1/", StringComparison.Ordinal));
        Assert.DoesNotContain(routed, r => r.StartsWith("ff02:", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(routed, r => r.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(routed, r => r.StartsWith("fec0:", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(routed, r => r.StartsWith("fdfe:dcba:9876:", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("bad/cidr", routed);

        Assert.NotEmpty(compiled.DroppedTunRoutes);
        Assert.Contains(compiled.DroppedTunRoutes, d => d.Contains("0.0.0.0/24", StringComparison.Ordinal));
        Assert.Contains(compiled.DroppedTunRoutes, d => d.Contains("172.19.0.0/24", StringComparison.Ordinal));
        Assert.Contains(compiled.DroppedTunRoutes, d => d.Contains("::/64", StringComparison.Ordinal));

        var check = SingBoxCheck.Run(compiled.Json);
        Assert.True(check.Ok, check.Said);
    }
}

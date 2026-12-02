using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;

if (args is not [var output, var strictOutput, var processOutput, var desyncClientPath])
{
    Console.Error.WriteLine("Usage: Config OUTPUT_JSON STRICT_OUTPUT_JSON PROCESS_PROFILE_JSON DESYNC_CLIENT_PATH");
    return 2;
}

var ruleSet = RuleSetLoader.Load("""
    rules:
      - match: ip
        value: "198.51.100.1/32"
        mode: proxy
      - match: ip
        value: "2001:db8:2::1/128"
        mode: proxy
    default:
      mode: direct
    """).RuleSet;

if (!ProxyUriParser.TryParse("socks5://192.0.2.1:1080#lab", out var proxy, out var error) || proxy is null)
    throw new InvalidOperationException(error);
static SingBoxOptions Options(bool byProcess = false) => new()
{
    TunInterfaceName = "nz-lab",
    LinuxTun = new LinuxTunRouting(4122, 14122),
    Scope = byProcess ? TunnelScope.Everything : TunnelScope.ProxyOnly,
    DnsServer = "198.51.100.1",
    DnsServerType = "udp",
    DnsThroughTunnel = true,
    DnsServerAddresses = ["198.51.100.1/32", "2001:db8:2::1/128"],
    DesyncAddresses = byProcess ? [] : ["192.0.2.1/32", "2001:db8:1::1/128"],
    DesyncProcessRouting = byProcess,
    LatencyTestUrl = "http://192.0.2.9:8080/probe.txt",
    LogLevel = "debug",
    HealthInbound = false,
    Keys = EngineKeys.Generate(),
    BootstrapThroughDirectDns = true,
};

var options = Options();
var config = new SingBoxConfigCompiler().Compile(ruleSet, [proxy], options);
SingBoxConfigCompiler.WriteToFile(output, config.Json);
var strictConfig = new SingBoxConfigCompiler().Compile(ruleSet with { Operating = OperatingMode.ProxyStrict },
    [proxy], options);
SingBoxConfigCompiler.WriteToFile(strictOutput, strictConfig.Json);

var processRules = RuleSetLoader.Load($$"""
    rules:
      - match: process
        value: nz-lab-vpn
        mode: proxy
      - match: process
        value: {{JsonSerializer.Serialize(desyncClientPath)}}
        mode: desync
    default:
      mode: direct
    """).RuleSet;
var processConfig = new SingBoxConfigCompiler().Compile(processRules, [proxy], Options(byProcess: true));
File.WriteAllText(processOutput, JsonSerializer.Serialize(new ManagedLinuxProfile
{
    SingBox = processConfig.Json,
    OutputInterface = "lab-client",
    DesyncByProcess = true,
}, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
return 0;

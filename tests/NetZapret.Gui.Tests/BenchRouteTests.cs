using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using NetZapret.BenchMod;
using NetZapret.ModApi;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Gui.Tests;

public sealed class BenchRouteTests
{
    private static JsonObject Config(int health = 21090, int clash = 9090, int a = 30001, int b = 30002)
    {
        var config = JsonNode.Parse("""
            {
              "log":{"level":"error"},
              "inbounds":[{"type":"mixed","tag":"health-in","listen":"127.0.0.1",
                "users":[{"username":"standard","password":"fixture"}]}],
              "outbounds":[
                {"type":"direct","tag":"direct"},
                {"type":"socks","tag":"A","server":"127.0.0.1","version":"5"},
                {"type":"socks","tag":"B","server":"127.0.0.1","version":"5"},
                {"type":"selector","tag":"auto","outbounds":["A","B","direct"],"default":"A"}
              ],
              "route":{"rules":[{"inbound":["health-in"],"outbound":"auto"}],"final":"direct"},
              "experimental":{"clash_api":{"secret":"fixture"}}
            }
            """)!.AsObject();
        config["inbounds"]![0]!["listen_port"] = health;
        config["experimental"]!["clash_api"]!["external_controller"] = $"127.0.0.1:{clash}";
        config["outbounds"]![1]!["server_port"] = a;
        config["outbounds"]![2]!["server_port"] = b;
        return config;
    }

    private static void Apply(JsonObject config, bool dnsOnly = false) =>
        BenchRoute.Apply(new SingBoxHookContext(config, "Selective", dnsOnly, _ => { }));

    [Fact]
    public void NoDefaultCredentialsOrGroupFallback()
    {
        var config = Config();
        Apply(config, true);
        Assert.Throws<MissingHookException>(() => BenchRoute.Resolve(config, "A"));
        Apply(config);
        var once = config.ToJsonString();
        Apply(config);
        Assert.True(once == config.ToJsonString());
        Assert.Equal("standard", EngineKeys.Parse(once)!.User);
        Assert.True(BenchRoute.Resolve(config, "A").Keys.User != BenchRoute.Resolve(config, "B").Keys.User);
        foreach (var tag in new[] { "auto", "auto-latency", "direct", "missing" })
            Assert.Throws<UnavailableExitException>(() => BenchRoute.Resolve(config, tag));
        var other = Config();
        Apply(other);
        Assert.True(BenchRoute.Resolve(config, "A").Keys.Password != BenchRoute.Resolve(other, "A").Keys.Password);
        config["route"]!["rules"]!.AsArray().Insert(0, new JsonObject { ["outbound"] = "direct" });
        Assert.Throws<MissingHookException>(() => BenchRoute.Resolve(config, "A"));
    }

    [Fact]
    public void DoesNotFollowDetoursOrNestedSelectors()
    {
        var config = Config();
        config["outbounds"]![1]!["detour"] = "auto";
        config["outbounds"]![2]!["type"] = "urltest";
        Apply(config);
        Assert.Throws<MissingHookException>(() => BenchRoute.Resolve(config, "A"));
    }

    [Fact]
    public async Task SwitchAndFailureWithRealEngine()
    {
        // Только локальные имитаторы. Ни одного запроса к подпискам или к рабочему Clash API.
        var engine = Environment.GetEnvironmentVariable("NZ_BENCH_TEST_SINGBOX");
        if (string.IsNullOrEmpty(engine)) return;
        using var a = Listen();
        using var b = Listen();
        using var direct = Listen();
        using var health = Listen();
        using var clash = Listen();
        int port = Port(health);
        int control = Port(clash);
        var config = Config(port, control, Port(a), Port(b));
        Apply(config);
        var route = BenchRoute.Resolve(config, "A");
        var normal = EngineKeys.Parse(config.ToJsonString())!;
        var temp = Directory.CreateTempSubdirectory("nz-bench-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        try
        {
            string path = Path.Combine(temp.FullName, "config.json");
            await File.WriteAllTextAsync(path, config.ToJsonString(), ct);
            await using var runner = new SingBoxRunner(engine, path);
            health.Stop();
            clash.Stop();
            Assert.True(await runner.StartAsync(port, TimeSpan.FromSeconds(5), ct));
            using var api = new ClashApi($"127.0.0.1:{control}", keys: normal);
            async Task<string> Request(EngineKeys keys)
            {
                using var http = new HttpClient(new SocketsHttpHandler { Proxy = keys.Proxy(port), UseProxy = true });
                return await http.GetStringAsync($"http://127.0.0.1:{Port(direct)}/", ct);
            }

            async Task Expect(TcpListener server, string expected, EngineKeys keys)
            {
                var response = Serve(server, expected, ct);
                Assert.Equal(expected, await Request(keys));
                await response;
            }

            await Expect(a, "A", route.Keys);
            Assert.True(await api.SelectAsync("auto", "B", ct));
            await Expect(b, "B", normal);
            await Expect(a, "A", route.Keys);
            Assert.True(await api.SelectAsync("auto", "direct", ct));
            await Expect(a, "A", route.Keys);
            var udpServer = ServeUdp(a, ct);
            var sample = await BenchUdp.MeasureAsync(port, route.Keys, false, ct);
            Assert.Equal(20, sample.Replies);
            await udpServer;
            a.Stop();
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => Request(route.Keys));
            Assert.False(direct.Pending());
            Assert.False(b.Pending());
        }
        finally { temp.Delete(true); }
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static async Task Handshake(NetworkStream stream, byte command, int port, CancellationToken ct)
    {
        var bytes = new byte[256];
        await stream.ReadExactlyAsync(bytes.AsMemory(0, 2), ct);
        await stream.ReadExactlyAsync(bytes.AsMemory(0, bytes[1]), ct);
        await stream.WriteAsync(new byte[] { 5, 0 }, ct);
        await stream.ReadExactlyAsync(bytes.AsMemory(0, 4), ct);
        Assert.Equal(command, bytes[1]);
        int size = bytes[3] switch { 1 => 4, 4 => 16, _ => stream.ReadByte() };
        await stream.ReadExactlyAsync(bytes.AsMemory(0, size + 2), ct);
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, (byte)(port >> 8), (byte)port }, ct);
    }

    private static async Task Serve(TcpListener listener, string marker, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        using var stream = client.GetStream();
        await Handshake(stream, 1, 1, ct);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Length: 1\r\nConnection: close\r\n\r\n{marker}"), ct);
    }

    private static async Task ServeUdp(TcpListener listener, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await Handshake(client.GetStream(), 3, ((IPEndPoint)udp.Client.LocalEndPoint!).Port, ct);
        for (int i = 0; i < BenchUdp.Count(false); i++)
        {
            var packet = await udp.ReceiveAsync(ct);
            // SOCKS5 + STUN Binding Success с тем же номером запроса.
            packet.Buffer[^20] = 1;
            await udp.SendAsync(packet.Buffer, packet.RemoteEndPoint, ct);
        }
    }
}

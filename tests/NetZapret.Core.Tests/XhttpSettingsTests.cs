using System.Diagnostics;
using System.Text.Json;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Настройки XHTTP из подписки доходят до движка.
/// </summary>
/// <remarks>
/// 23.09 подписка из девяти серверов XHTTP целиком молчала через движок:
/// в <c>extra</c> поставщик требовал набивку «1», а мы писали свою
/// «100-1000», и сервер отвергал каждый запрос. Весь трафик VPN уходил
/// в WARP — единственный живой выход, — и с ним ложились Telegram и Instagram.
/// </remarks>
public sealed class XhttpSettingsTests
{
    // Форма та же, что у поставщика; адрес, ключ и путь выдуманы.
    private const string Link =
        "vless://00000000-0000-0000-0000-000000000000@xh.example.com:443" +
        "?encryption=none&type=xhttp&path=%2Fp&host=xh.example.com&mode=auto" +
        "&extra=%7B%22xmux%22%3A%7B%22maxConnections%22%3A%222-4%22%2C%22hKeepAlivePeriod%22%3A5%7D" +
        "%2C%22noSSEHeader%22%3Atrue%2C%22noGRPCHeader%22%3Atrue%2C%22xPaddingBytes%22%3A%221%22%7D" +
        "&security=tls&sni=xh.example.com&fp=firefox&alpn=h2%2Chttp%2F1.1#XH";

    [Fact]
    public void LinkExtraReachesTheTransport()
    {
        var transport = Transport(Parse(Link));

        Assert.Equal("auto", transport.GetProperty("mode").GetString());
        Assert.Equal("1", transport.GetProperty("x_padding_bytes").GetString());
        Assert.True(transport.GetProperty("no_sse_header").GetBoolean());
        Assert.True(transport.GetProperty("no_grpc_header").GetBoolean());

        var xmux = transport.GetProperty("xmux");
        Assert.Equal("2-4", xmux.GetProperty("max_connections").GetString());
        Assert.Equal(5, xmux.GetProperty("h_keep_alive_period").GetInt64());
    }

    /// <summary>
    /// Поставщик своей набивки не назвал — остаётся наша по умолчанию:
    /// без неё движок не читает конфиг.
    /// </summary>
    [Theory]
    [InlineData("""{"noSSEHeader":true}""")]
    [InlineData("""{"xPaddingBytes":0}""")]
    [InlineData("""{"xPaddingBytes":"0"}""")]
    public void PaddingFallsBackWhenNotGiven(string extra)
    {
        var server = Parse(Link) with { XhttpOptions = XhttpSettings.FromXrayText(extra) };

        Assert.Equal("100-1000", Transport(server).GetProperty("x_padding_bytes").GetString());
    }

    /// <summary>
    /// Незнакомое поле sing-box не пропускает, а отвергает конфиг целиком —
    /// с туннелем вместе. Такое отсеивается ещё при разборе.
    /// </summary>
    [Fact]
    public void UnknownFieldsAndHostHeaderAreDropped()
    {
        var options = XhttpSettings.FromXrayText("""
            {"xPaddingBytes":"1","unknownBlock":{"address":"x"},"someFutureKnob":7,
             "headers":{"Host":"evil.example.com","X-Test":"1"}}
            """);

        using var parsed = JsonDocument.Parse(options!);
        var names = parsed.RootElement.EnumerateObject().Select(p => p.Name).ToList();

        Assert.Equal(["x_padding_bytes", "headers"], names);
        Assert.False(parsed.RootElement.GetProperty("headers").TryGetProperty("Host", out _));
    }

    /// <summary>
    /// Mihomo YAML кладёт настройки мультиплексирования XHTTP в <c>reuse-settings</c>,
    /// а <c>sing-box-extended</c> ждёт <c>xmux</c>.
    /// </summary>
    [Fact]
    public void ReuseSettingsInMihomoYamlMapsToXmuxAndPassesSingBoxCheck()
    {
        const string yaml = """
            proxies:
              - name: "NL XHTTP"
                type: vless
                server: xh.example.com
                port: 443
                uuid: 00000000-0000-0000-0000-000000000000
                tls: true
                servername: xh.example.com
                network: xhttp
                xhttp-opts:
                  path: /api
                  mode: auto
                  reuse-settings:
                    max-concurrency: "16-32"
                    max-connections: "2-4"
                    h-keep-alive-period: 30
            """;

        var (servers, errors) = MihomoConfigParser.Parse(yaml);
        Assert.Empty(errors);
        var server = Assert.Single(servers);

        var transport = Transport(server);
        var xmux = transport.GetProperty("xmux");
        Assert.Equal("16-32", xmux.GetProperty("max_concurrency").GetString());
        // sing-box-extended отвергает одновременные max_concurrency и max_connections:
        // конфликтный max_connections должен быть отброшен.
        Assert.False(xmux.TryGetProperty("max_connections", out _));
        Assert.Equal(30, xmux.GetProperty("h_keep_alive_period").GetInt64());

        var engine = RuleSetLoader.Load("mode: selective\nrules: []");
        var json = new SingBoxConfigCompiler().Compile(engine.RuleSet, [server], new SingBoxOptions()).Json;
        var (ok, said) = SingBoxCheck.Run(json);
        Assert.True(ok, said);
    }

    /// <summary>
    /// Split XHTTP <c>downloadSettings</c> с TLS переносится в <c>transport.download</c>
    /// и проходит проверку настоящим <c>sing-box check</c>.
    /// </summary>
    [Fact]
    public void DownloadSettingsTlsReachesSingBoxAndPassesCheck()
    {
        const string extra = """
            {
              "xPaddingBytes": "100-1000",
              "downloadSettings": {
                "address": "dl.example.com",
                "port": 443,
                "security": "tls",
                "tlsSettings": { "serverName": "dl.example.com", "fingerprint": "chrome" },
                "xhttpSettings": {
                  "path": "/dl",
                  "headers": { "Host": "ignored.example", "X-Tag": "ok" },
                  "reuseSettings": { "maxConnections": "1-2" }
                }
              }
            }
            """;

        var server = Parse(Link) with { XhttpOptions = XhttpSettings.FromXrayText(extra) };
        var transport = Transport(server);
        var dl = transport.GetProperty("download");

        Assert.Equal("dl.example.com", dl.GetProperty("server").GetString());
        Assert.Equal(443, dl.GetProperty("server_port").GetInt32());
        Assert.Equal("/dl", dl.GetProperty("path").GetString());
        Assert.Equal("100-1000", dl.GetProperty("x_padding_bytes").GetString());
        Assert.Equal("1-2", dl.GetProperty("xmux").GetProperty("max_connections").GetString());
        Assert.Equal("ok", dl.GetProperty("headers").GetProperty("X-Tag").GetString());
        Assert.False(dl.GetProperty("headers").TryGetProperty("Host", out _));
        Assert.Equal("dl.example.com", dl.GetProperty("tls").GetProperty("server_name").GetString());
        Assert.Equal("chrome", dl.GetProperty("tls").GetProperty("utls").GetProperty("fingerprint").GetString());

        var engine = RuleSetLoader.Load("mode: selective\nrules: []");
        var json = new SingBoxConfigCompiler().Compile(engine.RuleSet, [server], new SingBoxOptions()).Json;
        var (ok, said) = SingBoxCheck.Run(json);
        Assert.True(ok, said);
    }

    /// <summary>
    /// Split XHTTP <c>downloadSettings</c> с REALITY обязан содержать <c>utls</c> (иначе
    /// <c>sing-box-extended</c> отвергает весь конфиг) и не должен переписывать <c>mode=auto</c>
    /// на <c>stream-one</c>.
    /// </summary>
    [Fact]
    public void DownloadSettingsRealityAddsUtlsKeepsAutoModeAndPassesCheck()
    {
        const string extra = """
            {
              "downloadSettings": {
                "address": "dl-r.example.com",
                "port": 443,
                "security": "reality",
                "realitySettings": {
                  "serverName": "dl-sni.example.com",
                  "publicKey": "jNXHt1yRo0vDuchQlIP6Z0ZvjT3KtzVI-T4E7RoLJS0",
                  "shortId": "1234",
                  "mldsa65Verify": "dummy-pqv"
                },
                "xhttpSettings": { "path": "/dl" }
              }
            }
            """;

        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = "xh-reality-dl",
            Host = "up.example.com",
            Port = 443,
            Credential = "00000000-0000-0000-0000-000000000000",
            Transport = "xhttp",
            Path = "/up",
            XhttpMode = "auto",
            XhttpOptions = XhttpSettings.FromXrayText(extra),
            Security = "reality",
            Sni = "up-sni.example.com",
            RealityPublicKey = "jNXHt1yRo0vDuchQlIP6Z0ZvjT3KtzVI-T4E7RoLJS0",
            RealityShortId = "abcd",
            Fingerprint = "firefox",
        };

        var transport = Transport(server);
        Assert.Equal("auto", transport.GetProperty("mode").GetString());

        var dlTls = transport.GetProperty("download").GetProperty("tls");
        Assert.True(dlTls.GetProperty("utls").GetProperty("enabled").GetBoolean());
        Assert.Equal("firefox", dlTls.GetProperty("utls").GetProperty("fingerprint").GetString());
        Assert.True(dlTls.GetProperty("reality").GetProperty("support_x25519mlkem768").GetBoolean());

        var engine = RuleSetLoader.Load("mode: selective\nrules: []");
        var json = new SingBoxConfigCompiler().Compile(engine.RuleSet, [server], new SingBoxOptions()).Json;
        var (ok, said) = SingBoxCheck.Run(json);
        Assert.True(ok, said);
    }

    /// <summary>
    /// Если в <c>downloadSettings</c> указан REALITY без валидного 32-байтного ключа,
    /// блок <c>download</c> безопасно отбрасывается вместо падения <c>sing-box</c>.
    /// </summary>
    [Fact]
    public void DownloadSettingsRealityWithInvalidPublicKeyIsDroppedSafely()
    {
        const string extra = """
            {
              "xPaddingBytes": "100-500",
              "downloadSettings": {
                "address": "dl-bad.example.com",
                "port": 443,
                "security": "reality",
                "realitySettings": { "serverName": "bad.example.com", "publicKey": "not-a-32-byte-key" }
              }
            }
            """;

        var options = XhttpSettings.FromXrayText(extra);
        Assert.NotNull(options);
        using var doc = JsonDocument.Parse(options!);
        Assert.False(doc.RootElement.TryGetProperty("download", out _));
        Assert.Equal("100-500", doc.RootElement.GetProperty("x_padding_bytes").GetString());
    }

    /// <summary>Битый extra не стоит сервера.</summary>
    [Fact]
    public void BrokenExtraKeepsTheServer()
    {
        Assert.Null(XhttpSettings.FromXrayText("{not json"));
    }

    [Fact]
    public void UnknownModeIsLeftToTheEngineDefault()
    {
        Assert.Null(XhttpSettings.Mode("gun"));
        Assert.Equal("packet-up", XhttpSettings.Mode("packet-up"));
    }

    /// <summary>
    /// В конфиге Xray поля лежат и прямо в xhttpSettings, и в extra;
    /// extra важнее. Диапазон объектом приводится к строке.
    /// </summary>
    [Fact]
    public void XraySectionMergesExtraOverTopLevel()
    {
        using var section = JsonDocument.Parse("""
            {"mode":"auto","path":"/p","xPaddingBytes":{"from":5,"to":9},"noSSEHeader":false,
             "extra":{"noSSEHeader":true,"scMaxEachPostBytes":1000000}}
            """);

        using var options = JsonDocument.Parse(XhttpSettings.FromXraySection(section.RootElement)!);
        var root = options.RootElement;

        Assert.Equal("5-9", root.GetProperty("x_padding_bytes").GetString());
        Assert.True(root.GetProperty("no_sse_header").GetBoolean());
        Assert.Equal(1000000, root.GetProperty("sc_max_each_post_bytes").GetInt64());
        Assert.False(root.TryGetProperty("path", out _));
    }

    /// <summary>
    /// Для XHTTP + REALITY с mode=auto или без mode ставим stream-one: sing-box-extended
    /// иначе проваливается в packet-up и делит GET/POST между разными IP round-robin DNS.
    /// Явный mode=packet-up и обычный TLS+auto не трогаются.
    /// </summary>
    [Fact]
    public void RealityXhttpAutoResolvesToStreamOneWhileExplicitAndTlsStayAsGiven()
    {
        var realityBase = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = "xh-reality",
            Host = "cdn-eu2.example.com",
            Port = 2053,
            Credential = "00000000-0000-0000-0000-000000000000",
            Transport = "xhttp",
            Path = "/p",
            Security = "reality",
            Sni = "cdn-fra1.example.com",
            RealityPublicKey = "jNXHt1yRo0vDuchQlIP6Z0ZvjT3KtzVI-T4E7RoLJS0",
            RealityShortId = "0123456789abcdef",
            Fingerprint = "firefox",
        };

        Assert.Equal("stream-one", Transport(realityBase with { XhttpMode = "auto" }).GetProperty("mode").GetString());
        Assert.Equal("stream-one", Transport(realityBase with { XhttpMode = null }).GetProperty("mode").GetString());
        Assert.Equal("packet-up", Transport(realityBase with { XhttpMode = "packet-up" }).GetProperty("mode").GetString());
        Assert.Equal("auto", Transport(Parse(Link)).GetProperty("mode").GetString());

        var engine = RuleSetLoader.Load("mode: selective\nrules: []");
        var json = new SingBoxConfigCompiler().Compile(engine.RuleSet, [realityBase with { XhttpMode = "auto" }], new SingBoxOptions()).Json;
        var (ok, said) = SingBoxCheck.Run(json);
        Assert.True(ok, said);
    }

    /// <summary>Настоящий движок принимает то, что получилось.</summary>
    [Fact]
    public void ConfigWithProviderSettingsPassesSingBoxCheck()
    {
        var singBox = FindSingBox();
        if (singBox is null)
            return;

        var engine = RuleSetLoader.Load("mode: selective\nrules: []");
        var result = new SingBoxConfigCompiler().Compile(engine.RuleSet, [Parse(Link)], new SingBoxOptions());

        var path = Path.Combine(Path.GetTempPath(), $"netzapret-xhttp-check-{Guid.NewGuid():N}.json");

        try
        {
            SingBoxConfigCompiler.WriteToFile(path, result.Json);

            var process = Process.Start(new ProcessStartInfo
            {
                FileName = singBox,
                ArgumentList = { "check", "-c", path },
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            })!;

            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();

            Assert.True(process.ExitCode == 0, $"sing-box check не пройден: {stderr}");
        }
        finally
        {
            File.Delete(path);
            File.Delete(SingBoxConfigCompiler.StampPathFor(path));
        }
    }

    private static ProxyServer Parse(string link)
    {
        Assert.True(ProxyUriParser.TryParse(link, out var server, out var error), error);
        return server!;
    }

    private static JsonElement Transport(ProxyServer server)
    {
        var engine = RuleSetLoader.Load("mode: selective\nrules: []");
        var json = new SingBoxConfigCompiler().Compile(engine.RuleSet, [server], new SingBoxOptions()).Json;

        return JsonDocument.Parse(json).RootElement
            .GetProperty("outbounds").EnumerateArray()
            .First(o => o.GetProperty("tag").GetString() == server.Tag)
            .GetProperty("transport").Clone();
    }

    private static string? FindSingBox() => SingBoxCheck.Find();
}

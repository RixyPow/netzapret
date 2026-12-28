using System.Text;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Разбор подписок формата mihomo / Clash Meta (обсуждение №87).
/// </summary>
public sealed class MihomoConfigParserTests
{
    private const string SampleMihomo = """
        mixed-port: 7890
        mode: rule
        proxies:
          - name: "🇩🇪 Германия Reality"
            type: vless
            server: de.example.com
            port: 443
            uuid: 11111111-1111-1111-1111-111111111111
            network: tcp
            tls: true
            udp: true
            flow: xtls-rprx-vision
            servername: www.google.com
            client-fingerprint: chrome
            reality-opts:
              public-key: jNXHt1yRo0vDuchQlIP6Z0ZvjT3KtzVI-T4E7RoLJS0
              short-id: abcd
          - {name: "🇳🇱 Нидерланды WS", type: vless, server: nl.example.com, port: 443, uuid: 22222222-2222-2222-2222-222222222222, network: ws, tls: true, servername: nl.example.com, alpn: [h2, http/1.1], ws-opts: {path: /ws, headers: {Host: cdn.example.com}}}
          - name: "🇫🇮 Финляндия Trojan"
            type: trojan
            server: fi.example.com
            port: 443
            password: secret-password
            sni: fi.example.com
            skip-cert-verify: true
          - name: "🇺🇸 США SS"
            type: ss
            server: us.example.com
            port: 8388
            cipher: 2022-blake3-aes-128-gcm
            password: c2VjcmV0MTIzNDU2Nzg5MA==
          - name: "🇵🇱 Польша Hysteria2"
            type: hysteria2
            server: pl.example.com
            port: 443
            ports: 20000-50000
            password: hy2-password
            sni: pl.example.com
            obfs: salamander
            obfs-password: obfs-secret
            up: 100 Mbps
            down: 200 Mbps
          - name: "🇯🇵 Япония TUIC"
            type: tuic
            server: jp.example.com
            port: 443
            uuid: 33333333-3333-3333-3333-333333333333
            password: tuic-password
            sni: jp.example.com
            congestion-controller: bbr
            udp-relay-mode: native
          - name: "🇸🇪 Швеция AnyTLS"
            type: anytls
            server: se.example.com
            port: 443
            password: anytls-password
            sni: se.example.com
            client-fingerprint: firefox
          - name: "🇨🇭 Швейцария VMess gRPC"
            type: vmess
            server: ch.example.com
            port: 443
            uuid: 44444444-4444-4444-4444-444444444444
            alterId: 0
            cipher: auto
            tls: true
            network: grpc
            servername: ch.example.com
            grpc-opts:
              grpc-service-name: gun
          - name: "DIRECT"
            type: direct
        proxy-groups:
          - name: PROXY
            type: url-test
            url: https://cp.cloudflare.com/generate_204
            proxies:
              - "🇩🇪 Германия Reality"
        rules:
          - MATCH,PROXY
        """;

    [Fact]
    public void Parses_all_common_mihomo_protocols_and_passes_singbox_check()
    {
        var (servers, errors) = SubscriptionParser.ParseBody(SampleMihomo);

        Assert.Empty(errors);
        Assert.Equal(8, servers.Count);

        var reality = servers[0];
        Assert.Equal(ProxyProtocol.Vless, reality.Protocol);
        Assert.Equal("reality", reality.Security);
        Assert.Equal("xtls-rprx-vision", reality.Flow);
        Assert.Equal("jNXHt1yRo0vDuchQlIP6Z0ZvjT3KtzVI-T4E7RoLJS0", reality.RealityPublicKey);
        Assert.Equal("abcd", reality.RealityShortId);

        var ws = servers[1];
        Assert.Equal("ws", ws.Transport);
        Assert.Equal("/ws", ws.Path);
        Assert.Equal("cdn.example.com", ws.HostHeader);
        Assert.Equal(["h2", "http/1.1"], ws.Alpn);

        var hy2 = servers[4];
        Assert.Equal(ProxyProtocol.Hysteria2, hy2.Protocol);
        Assert.Equal("20000:50000", hy2.HopPorts);
        Assert.Equal("salamander", hy2.ObfsType);
        Assert.Equal("obfs-secret", hy2.ObfsPassword);

        var tuic = servers[5];
        Assert.Equal(ProxyProtocol.Tuic, tuic.Protocol);
        Assert.Equal("bbr", tuic.CongestionControl);
        Assert.Equal("native", tuic.UdpRelayMode);

        var anytls = servers[6];
        Assert.Equal(ProxyProtocol.AnyTls, anytls.Protocol);

        var vmess = servers[7];
        Assert.Equal(ProxyProtocol.Vmess, vmess.Protocol);
        Assert.Equal("grpc", vmess.Transport);
        Assert.Equal("gun", vmess.ServiceName);

        Assert.All(servers, s => Assert.True(s.IsUsableOutbound, $"{s.Tag}: {s.Unusable}"));

        // Проверяем сборку в реальном sing-box check.
        var engine = RuleSetLoader.Load("mode: selective\nrules: []");
        var json = new SingBoxConfigCompiler().Compile(engine.RuleSet, servers, new SingBoxOptions
        {
            HealthInbound = true,
            Keys = EngineKeys.Generate(),
        }).Json;

        var (ok, said) = SingBoxCheck.Run(json);
        Assert.True(ok, $"sing-box check не пройден: {said}");
    }

    [Fact]
    public void Base64_wrapped_mihomo_and_yaml_anchors_are_parsed()
    {
        const string yaml = """
            x-common: &common
              type: trojan
              port: 443
              password: shared-password
            proxies:
              - <<: *common
                name: "DE"
                server: de.example.com
                sni: de.example.com
            """;

        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(yaml));
        var (servers, errors) = SubscriptionParser.ParseBody(b64);

        Assert.Empty(errors);
        var only = Assert.Single(servers);
        Assert.Equal(ProxyProtocol.Trojan, only.Protocol);
        Assert.Equal("DE", only.Tag);
        Assert.Equal("shared-password", only.Credential);
    }

    [Fact]
    public void Mihomo_install_link_is_unwrapped()
    {
        var raw = new Uri("mihomo://install-config?url=https%3A%2F%2Fpanel.example%2Fsub%2Fabc&name=Test");
        Assert.Equal(new Uri("https://panel.example/sub/abc"), SubscriptionClient.Unwrap(raw));
    }

    [Fact]
    public void ProxyProviders_only_yaml_with_anchor_extracts_subscription_urls()
    {
        const string singleProviderYaml = """
            p: &p
              type: http
              interval: 86400
            proxy-providers:
              CyberPortal:
                <<: *p
                url: "https://sub.example.invalid/mihomo/main"
                path: ./providers/main.yaml
            proxy-groups:
              - name: PROXY
                type: select
                use: [CyberPortal]
            """;

        Assert.True(MihomoConfigParser.LooksLikeConfig(singleProviderYaml));
        var foundOne = KeyImport.FromText(singleProviderYaml, "v14.35_Mihomo_Clash_Meta");
        Assert.Null(foundOne.Problem);
        Assert.Equal("https://sub.example.invalid/mihomo/main", foundOne.SubscriptionUrl);
        Assert.Equal("CyberPortal", foundOne.Note);
        Assert.Single(foundOne.SubscriptionUrls!);

        const string multiProviderYaml = """
            "proxy-providers":
              sub_ru_bs:
                type: http
                url: https://sub.example.invalid/bs
              sub_main:
                type: http
                url: mihomo://install-config?url=https%3A%2F%2Fsub.example.invalid%2Fmain
              placeholder:
                type: http
                url: "ССЫЛКА_НА_ВАШУ_ПОДПИСКУ"
            """;

        Assert.True(MihomoConfigParser.LooksLikeConfig(multiProviderYaml));
        var foundMulti = KeyImport.FromText(multiProviderYaml);
        Assert.Null(foundMulti.Problem);
        Assert.Null(foundMulti.SubscriptionUrl);
        Assert.Equal(2, foundMulti.SubscriptionUrls!.Count);
        Assert.Equal("https://sub.example.invalid/bs", foundMulti.SubscriptionUrls[0].Url);
        Assert.Equal("https://sub.example.invalid/main", foundMulti.SubscriptionUrls[1].Url);
    }

    [Fact]
    public void ProxyProviders_inline_payload_and_combined_proxies_are_both_imported()
    {
        const string yaml = """
            Proxies:
              - name: "Inline DE"
                type: trojan
                server: de.example.com
                port: 443
                password: pass1
                sni: de.example.com
            proxy-providers:
              inline_nodes:
                type: inline
                payload:
                  - name: "Payload NL"
                    type: socks
                    server: nl.example.com
                    port: 1080
              remote_sub:
                type: http
                url: https://sub.example.invalid/extra
            """;

        var found = KeyImport.FromText(yaml);
        Assert.Null(found.Problem);
        Assert.NotNull(found.SubscriptionBody);
        Assert.Equal(2, found.ServerCount);
        Assert.Equal(2, found.UsableCount);
        Assert.Single(found.SubscriptionUrls!);
        Assert.Equal("https://sub.example.invalid/extra", found.SubscriptionUrls![0].Url);
    }

    [Fact]
    public void Broken_unused_sections_like_rules_or_dns_do_not_break_proxies_parsing()
    {
        const string yaml = """
            x-base: &base
              type: vless
              port: 443
              tls: true
            dns:
              enable: true
              nameserver: [1.1.1.1]
              nameserver: [8.8.8.8]
            proxies:
              - <<: *base
                name: "Survived DE"
                server: de.example.com
                uuid: 11111111-1111-1111-1111-111111111111
                servername: de.example.com
            rules:
              - DOMAIN-SUFFIX,broken: [unclosed
            """;

        var (servers, errors) = SubscriptionParser.ParseBody(yaml);
        Assert.Empty(errors);
        var only = Assert.Single(servers);
        Assert.Equal("Survived DE", only.Tag);
        Assert.Equal(ProxyProtocol.Vless, only.Protocol);
    }

    [Fact]
    public void File_only_proxy_providers_returns_clear_error()
    {
        const string yaml = """
            proxies: []
            proxy-providers:
              local_only:
                type: file
                path: ./providers/local.yaml
            """;

        var found = KeyImport.FromText(yaml);
        Assert.Null(found.SubscriptionBody);
        Assert.Null(found.SubscriptionUrl);
        Assert.Contains("локальные файлы", found.Problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parses_amneziawg_xhttp_opts_https_and_utls_fingerprint_fallback_and_passes_singbox_check()
    {
        const string yaml = """
            proxies:
              - name: "XHTTP Reality"
                type: vless
                server: xh.example.com
                port: 443
                uuid: 11111111-1111-1111-1111-111111111111
                network: xhttp
                servername: www.google.com
                fingerprint: chrome
                reality-opts:
                  public_key: jNXHt1yRo0vDuchQlIP6Z0ZvjT3KtzVI-T4E7RoLJS0
                  short_id: abcd
                xhttp-opts:
                  path: /xhttp
                  host: cdn.example.com
                  mode: packet-up
                  x-padding-bytes: "1"
                  no-grpc-header: true
              - name: "CertHexIgnored"
                type: trojan
                server: cert.example.com
                port: 443
                password: pwd
                sni: cert.example.com
                fingerprint: 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef
                allow-insecure: true
              - name: "Legacy WS"
                type: vmess
                server: ws.example.com
                port: 443
                uuid: 22222222-2222-2222-2222-222222222222
                cipher: auto
                tls: true
                network: ws
                ws-path: /legacy
                ws-headers:
                  Host: ws.example.com
              - name: "AWG Peer"
                type: wireguard
                private-key: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
                ip: 10.0.0.2/32
                peers:
                  - server: wg.example.com
                    port: 51820
                    public-key: BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
                amnezia-wg-option:
                  jc: 4
                  jmin: 40
                  jmax: 70
                  s1: 15
                  s2: 20
                  h1: 100
                  h2: 200
                  h3: 300
                  h4: 400
              - name: "HTTPS Proxy"
                type: https
                server: hp.example.com
                port: 8443
                username: user1
                password: secret
                sni: hp.example.com
            """;

        var (servers, errors) = SubscriptionParser.ParseBody(yaml);
        Assert.Empty(errors);
        Assert.Equal(5, servers.Count);

        var xhttp = servers[0];
        Assert.Equal("xhttp", xhttp.Transport);
        Assert.Equal("packet-up", xhttp.XhttpMode);
        Assert.Equal("chrome", xhttp.Fingerprint);
        Assert.Contains("\"x_padding_bytes\"", xhttp.XhttpOptions);
        Assert.Contains("\"no_grpc_header\":true", xhttp.XhttpOptions);

        // 64-значный hex fingerprint сертификата не подставляется в uTLS Fingerprint и не уходит в SPKI pin.
        var certHex = servers[1];
        Assert.Null(certHex.Fingerprint);
        Assert.Null(certHex.CertPublicKeySha256);
        Assert.True(certHex.AllowInsecure);

        var legacyWs = servers[2];
        Assert.Equal("/legacy", legacyWs.Path);
        Assert.Equal("ws.example.com", legacyWs.HostHeader);

        var awg = servers[3];
        Assert.Equal(ProxyProtocol.Wireguard, awg.Protocol);
        Assert.Equal("wg.example.com", awg.Host);
        Assert.Equal(51820, awg.Port);
        Assert.Contains("\"jc\":4", awg.AmneziaOptions);
        Assert.Contains("\"h1\":100", awg.AmneziaOptions);

        var https = servers[4];
        Assert.Equal(ProxyProtocol.Http, https.Protocol);
        Assert.Equal("tls", https.Security);

        Assert.All(servers, s => Assert.True(s.IsUsableOutbound, $"{s.Tag}: {s.Unusable}"));

        var engine = RuleSetLoader.Load("mode: selective\nrules: []");
        var json = new SingBoxConfigCompiler().Compile(engine.RuleSet, servers, new SingBoxOptions
        {
            HealthInbound = true,
            Keys = EngineKeys.Generate(),
        }).Json;

        var (ok, said) = SingBoxCheck.Run(json);
        Assert.True(ok, $"sing-box check не пройден: {said}");
    }
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Golden-корпус ссылок из реальных и грязных источников, новые поля TLS/REALITY
/// (Xray 26 / sing-box 1.14), pass-through JSON sing-box и валидатор с дихотомией.
/// </summary>
public sealed class ProxyUriGoldenTests
{
    private const string Uuid = "11111111-2222-3333-4444-555555555555";
    private const string ValidRealityPbk = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string FakeSha256Hex = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly string FakeSha256B64 = Convert.ToBase64String(Convert.FromHexString(FakeSha256Hex));
    private static readonly string FakeEchB64 = Convert.ToBase64String(Encoding.ASCII.GetBytes("test-ech-config-bytes-123456"));

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    public static IEnumerable<object[]> GoldenLinks()
    {
        var cases = new (string Name, string Link, ProxyProtocol Protocol, string Host, ushort Port, string? ExpectedTag)[]
        {
            // --- VLESS (1..16) ---
            ("vless-reality-basic",
                $"vless://{Uuid}@192.0.2.1:443?type=tcp&security=reality&sni=example.com&fp=firefox&pbk=PUBKEY&sid=ab12&flow=xtls-rprx-vision#DE-1",
                ProxyProtocol.Vless, "192.0.2.1", 443, "DE-1"),
            ("vless-reality-pqv-xray26",
                $"vless://{Uuid}@192.0.2.2:443?security=reality&sni=example.com&pbk=PUBKEY&pqv=MLDSA65KEY#PQV",
                ProxyProtocol.Vless, "192.0.2.2", 443, "PQV"),
            ("vless-reality-mldsa65verify",
                $"vless://{Uuid}@192.0.2.3:443?security=reality&server_name=example.com&pbk=PUBKEY&mldsa65Verify=KEY#MLDSA",
                ProxyProtocol.Vless, "192.0.2.3", 443, "MLDSA"),
            ("vless-reality-support-mlkem",
                $"vless://{Uuid}@192.0.2.4:443?security=reality&sni=example.com&pbk=PUBKEY&support_x25519mlkem768=1#MLKEM",
                ProxyProtocol.Vless, "192.0.2.4", 443, "MLKEM"),
            ("vless-tls-ech-and-pcs-hex",
                $"vless://{Uuid}@192.0.2.5:443?security=tls&sni=cdn.example&ech={FakeEchB64}&pcs={FakeSha256Hex}#ECH-PCS",
                ProxyProtocol.Vless, "192.0.2.5", 443, "ECH-PCS"),
            ("vless-tls-ech-true-pcs-b64",
                $"vless://{Uuid}@192.0.2.6:443?security=tls&sni=cdn.example&ech=true&pinned_peer_cert_sha256={Uri.EscapeDataString(FakeSha256B64)}#ECH-TRUE",
                ProxyProtocol.Vless, "192.0.2.6", 443, "ECH-TRUE"),
            ("vless-html-amp-query",
                $"vless://{Uuid}@192.0.2.7:443?type=ws&amp;security=tls&amp;sni=ws.example&#38;path=%2Fws&#x26;allow_insecure=1#HTML-AMP",
                ProxyProtocol.Vless, "192.0.2.7", 443, "HTML-AMP"),
            ("vless-broken-percent-in-tag",
                $"vless://{Uuid}@192.0.2.8:443?security=tls&sni=a.example#USA 100% Fast",
                ProxyProtocol.Vless, "192.0.2.8", 443, "USA 100% Fast"),
            ("vless-utf8-emoji-tag",
                $"vless://{Uuid}@192.0.2.9:443?security=tls&sni=a.example#%F0%9F%87%A9%F0%9F%87%AA%20%D0%93%D0%B5%D1%80%D0%BC%D0%B0%D0%BD%D0%B8%D1%8F",
                ProxyProtocol.Vless, "192.0.2.9", 443, "🇩🇪 Германия"),
            ("vless-bom-zwsp-backticks",
                $"\uFEFF\u200B`vless://{Uuid}@192.0.2.10:443?security=tls&sni=a.example#Wrapped`\u200C",
                ProxyProtocol.Vless, "192.0.2.10", 443, "Wrapped"),
            ("vless-angle-brackets",
                $"<vless://{Uuid}@192.0.2.11:443?security=tls&sni=a.example#Angle>",
                ProxyProtocol.Vless, "192.0.2.11", 443, "Angle"),
            ("vless-double-quotes",
                $"\"vless://{Uuid}@192.0.2.12:443?security=tls&sni=a.example#Quoted\"",
                ProxyProtocol.Vless, "192.0.2.12", 443, "Quoted"),
            ("vless-ipv6-grpc-canonical",
                $"vless://{Uuid}@[2001:db8::1]:8443?type=grpc&security=tls&server-name=v6.example&service_name=mygrpc&packet-encoding=xudp&skip-cert-verify=true#V6-GRPC",
                ProxyProtocol.Vless, "2001:db8::1", 8443, "V6-GRPC"),
            ("vless-ws-early-data",
                $"vless://{Uuid}@192.0.2.13:443?type=ws&security=tls&sni=ws.example&host=ws.example&path=%2Fchat%3Fed%3D2048#WS-ED",
                ProxyProtocol.Vless, "192.0.2.13", 443, "WS-ED"),
            ("vless-xhttp-mode",
                $"vless://{Uuid}@192.0.2.14:443?type=xhttp&security=reality&sni=a.example&pbk=PUBKEY&path=%2Fxh&mode=packet-up#XHTTP",
                ProxyProtocol.Vless, "192.0.2.14", 443, "XHTTP"),
            ("vless-empty-fragment",
                $"vless://{Uuid}@192.0.2.15:443?security=tls&sni=a.example#",
                ProxyProtocol.Vless, "192.0.2.15", 443, "192.0.2.15:443"),

            // --- Trojan (17..23) ---
            ("trojan-basic",
                "trojan://secretpass@192.0.2.20:443?sni=tr.example&alpn=h2,http/1.1#TR-1",
                ProxyProtocol.Trojan, "192.0.2.20", 443, "TR-1"),
            ("trojan-raw-hash-in-password-with-tag",
                "trojan://p#ss123@192.0.2.21:443?sni=tr.example#TR-HASH",
                ProxyProtocol.Trojan, "192.0.2.21", 443, "TR-HASH"),
            ("trojan-raw-hash-in-password-no-tag",
                "trojan://p#ss123@192.0.2.22:443?sni=tr.example",
                ProxyProtocol.Trojan, "192.0.2.22", 443, "192.0.2.22:443"),
            ("trojan-multi-hash-password-and-tag",
                "trojan://a#b#c@192.0.2.23:443#Tag#One",
                ProxyProtocol.Trojan, "192.0.2.23", 443, "Tag#One"),
            ("trojan-insecure-synonyms",
                "trojan://pass@192.0.2.24:443?peer=tr.example&allow-insecure=1#TR-INS",
                ProxyProtocol.Trojan, "192.0.2.24", 443, "TR-INS"),
            ("trojan-ws-html-amp",
                "trojan://pass@192.0.2.25:443?type=ws&amp;path=/t&amp;host=tr.example&amp;insecure=true#TR-WS",
                ProxyProtocol.Trojan, "192.0.2.25", 443, "TR-WS"),
            ("trojan-ipv6-hash-pass",
                "trojan://x#y@[2001:db8::20]:443#TR-V6",
                ProxyProtocol.Trojan, "2001:db8::20", 443, "TR-V6"),

            // --- Shadowsocks (24..30) ---
            ("ss-sip002-b64",
                $"ss://{B64("aes-256-gcm:pass123")}@192.0.2.30:8388#SS-1",
                ProxyProtocol.Shadowsocks, "192.0.2.30", 8388, "SS-1"),
            ("ss-sip002-percent-b64",
                $"ss://{Uri.EscapeDataString(B64("chacha20-ietf-poly1305:p/a+s=s"))}@192.0.2.31:8388#SS-2",
                ProxyProtocol.Shadowsocks, "192.0.2.31", 8388, "SS-2"),
            ("ss-full-b64",
                $"ss://{B64("aes-128-gcm:secret@192.0.2.32:8388")}#SS-3",
                ProxyProtocol.Shadowsocks, "192.0.2.32", 8388, "SS-3"),
            ("ss-raw-hash-in-password",
                "ss://aes-256-gcm:p#ss@192.0.2.33:8388#SS-HASH",
                ProxyProtocol.Shadowsocks, "192.0.2.33", 8388, "SS-HASH"),
            ("ss-numeric-prefix-hash-in-password",
                "ss://aes-256-gcm:1234#pass@192.0.2.34:8388#SS-NUMHASH",
                ProxyProtocol.Shadowsocks, "192.0.2.34", 8388, "SS-NUMHASH"),
            ("ss-outline-slash-query",
                $"ss://{B64("chacha20-ietf-poly1305:pw")}@192.0.2.35:45907/?outline=1#Outline",
                ProxyProtocol.Shadowsocks, "192.0.2.35", 45907, "Outline"),
            ("ss-ipv6",
                $"ss://{B64("aes-256-gcm:pw")}@[2001:db8::30]:8388#SS-V6",
                ProxyProtocol.Shadowsocks, "2001:db8::30", 8388, "SS-V6"),

            // --- VMess (31..34) ---
            ("vmess-basic",
                "vmess://" + B64($"{{\"v\":\"2\",\"ps\":\"VM-1\",\"add\":\"192.0.2.40\",\"port\":\"443\",\"id\":\"{Uuid}\",\"aid\":\"0\",\"net\":\"ws\",\"path\":\"/vm\",\"host\":\"vm.example\",\"tls\":\"tls\",\"sni\":\"vm.example\"}}"),
                ProxyProtocol.Vmess, "192.0.2.40", 443, "VM-1"),
            ("vmess-fragment-overrides-ps",
                "vmess://" + B64($"{{\"add\":\"192.0.2.41\",\"port\":8443,\"id\":\"{Uuid}\",\"ps\":\"Old\",\"tls\":\"tls\"}}") + "#VM-50%",
                ProxyProtocol.Vmess, "192.0.2.41", 8443, "VM-50%"),
            ("vmess-ech-pcs-insecure",
                "vmess://" + B64($"{{\"add\":\"192.0.2.42\",\"port\":\"443\",\"id\":\"{Uuid}\",\"tls\":\"tls\",\"sni\":\"vm.example\",\"allow_insecure\":\"1\",\"ech\":\"{FakeEchB64}\",\"pcs\":\"{FakeSha256Hex}\"}}"),
                ProxyProtocol.Vmess, "192.0.2.42", 443, "192.0.2.42:443"),
            ("vmess-urlsafe-nopad",
                "vmess://" + B64($"{{\"add\":\"192.0.2.43\",\"port\":443,\"id\":\"{Uuid}\",\"ps\":\"NoPad\"}}").TrimEnd('=').Replace('+', '-').Replace('/', '_'),
                ProxyProtocol.Vmess, "192.0.2.43", 443, "NoPad"),

            // --- Hysteria2 / hy2 (35..39) ---
            ("hy2-basic",
                "hy2://pw@192.0.2.50:443/?sni=hy.example&obfs=salamander&obfs-password=obfspw&insecure=1#HY2-1",
                ProxyProtocol.Hysteria2, "192.0.2.50", 443, "HY2-1"),
            ("hysteria2-canonical-obfs-mport",
                "hysteria2://pw@192.0.2.51:443/?server_name=hy.example&obfs=salamander&obfs_password=obfspw&mport=20000-20050#HY2-2",
                ProxyProtocol.Hysteria2, "192.0.2.51", 443, "HY2-2"),
            ("hysteria2-address-port-hopping",
                "hysteria2://pw@192.0.2.52:443,20000-20050/?sni=hy.example#HY2-HOP",
                ProxyProtocol.Hysteria2, "192.0.2.52", 443, "HY2-HOP"),
            ("hy2-hash-password-with-hopping",
                "hy2://p#ss@192.0.2.53:443,30000-30010/?sni=hy.example#HY2-HASH",
                ProxyProtocol.Hysteria2, "192.0.2.53", 443, "HY2-HASH"),
            ("hy2-ech-pcs",
                $"hy2://pw@192.0.2.54:443/?sni=hy.example&ech=true&pcs={FakeSha256Hex}#HY2-ECH",
                ProxyProtocol.Hysteria2, "192.0.2.54", 443, "HY2-ECH"),

            // --- TUIC (40..42) ---
            ("tuic-colon-password",
                $"tuic://{Uuid}:secret@192.0.2.60:443?congestion_control=bbr&udp_relay_mode=native&alpn=h3&sni=t.example#TUIC-1",
                ProxyProtocol.Tuic, "192.0.2.60", 443, "TUIC-1"),
            ("tuic-query-password-canonical",
                $"tuic://{Uuid}@192.0.2.61:443?password=secret&congestion-control=cubic&udp-relay-mode=quic&skip-cert-verify=1#TUIC-2",
                ProxyProtocol.Tuic, "192.0.2.61", 443, "TUIC-2"),
            ("tuic-hash-password",
                $"tuic://{Uuid}:p#ss@192.0.2.62:443?sni=t.example#TUIC-HASH",
                ProxyProtocol.Tuic, "192.0.2.62", 443, "TUIC-HASH"),

            // --- Hysteria v1 (43..44) ---
            ("hysteria1-classic",
                "hysteria://192.0.2.70:443?auth=secret&peer=h1.example&upmbps=20&downmbps=100&obfsParam=xplus&insecure=1#HY1-1",
                ProxyProtocol.Hysteria, "192.0.2.70", 443, "HY1-1"),
            ("hysteria1-underscores",
                "hysteria://192.0.2.71:443?auth_str=secret&server_name=h1.example&up_mbps=30&down_mbps=80&obfs_password=xplus#HY1-2",
                ProxyProtocol.Hysteria, "192.0.2.71", 443, "HY1-2"),

            // --- AnyTLS (45..46) ---
            ("anytls-basic",
                "anytls://pass@192.0.2.80:443?sni=any.example&fp=firefox&allow_insecure=1#ANY-1",
                ProxyProtocol.AnyTls, "192.0.2.80", 443, "ANY-1"),
            ("anytls-hash-password",
                "anytls://p#ss@192.0.2.81:443?sni=any.example#ANY-HASH",
                ProxyProtocol.AnyTls, "192.0.2.81", 443, "ANY-HASH"),

            // --- WireGuard / AmneziaWG (47..49) ---
            ("wg-slash-in-key",
                "wireguard://ab/cd+ef==@192.0.2.90:51820?publickey=PUBKEY123&address=10.0.0.2/32&mtu=1380#WG-1",
                ProxyProtocol.Wireguard, "192.0.2.90", 51820, "WG-1"),
            ("wg-canonical-synonyms",
                "wg://privkey=@192.0.2.91:51820?peer-public-key=PUB&local-address=10.0.0.3/32&pre-shared-key=PSK&persistent-keepalive=25#WG-2",
                ProxyProtocol.Wireguard, "192.0.2.91", 51820, "WG-2"),
            ("wg-amnezia-params",
                "wireguard://privkey=@192.0.2.92:51820?pbk=PUB&ip=10.0.0.4/32&jc=4&jmin=40&jmax=70&s1=15&s2=25&h1=1&h2=2&h3=3&h4=4#AWG",
                ProxyProtocol.Wireguard, "192.0.2.92", 51820, "AWG"),

            // --- SOCKS & HTTP proxies (50..55) ---
            ("socks5-user-pass-hash",
                "socks5://user:p#ss@192.0.2.100:1080#SOCKS-HASH",
                ProxyProtocol.Socks, "192.0.2.100", 1080, "SOCKS-HASH"),
            ("socks5-b64-creds",
                $"socks://{B64("alice:secret")}@192.0.2.101:1080#SOCKS-B64",
                ProxyProtocol.Socks, "192.0.2.101", 1080, "SOCKS-B64"),
            ("socks4a-no-auth",
                "socks4a://192.0.2.102:1080#SOCKS4A",
                ProxyProtocol.Socks, "192.0.2.102", 1080, "SOCKS4A"),
            ("http-proxy-hash-pass",
                "http://user:p#ss@192.0.2.103:8080#HTTP-HASH",
                ProxyProtocol.Http, "192.0.2.103", 8080, "HTTP-HASH"),
            ("https-proxy-basic",
                "https://192.0.2.104:8443#HTTPS-P",
                ProxyProtocol.Http, "192.0.2.104", 8443, "HTTPS-P"),
            ("http-proxy-trailing-slash",
                "http://192.0.2.105:3128/#HTTP-SLASH",
                ProxyProtocol.Http, "192.0.2.105", 3128, "HTTP-SLASH"),
        };

        foreach (var c in cases)
            yield return [c.Name, c.Link, c.Protocol, c.Host, c.Port, c.ExpectedTag ?? string.Empty];
    }

    [Theory]
    [MemberData(nameof(GoldenLinks))]
    public void Golden_corpus_links_parse_cleanly(
        string name, string link, ProxyProtocol protocol, string host, ushort port, string expectedTag)
    {
        bool ok = ProxyUriParser.TryParse(link, out var server, out var error);

        Assert.True(ok, $"[{name}] failed: {error}");
        Assert.NotNull(server);
        Assert.Equal(protocol, server!.Protocol);
        Assert.Equal(host, server.Host);
        Assert.Equal(port, server.Port);
        Assert.Equal(expectedTag, server.Tag);
    }

    [Fact]
    public void Raw_hash_in_passwords_is_preserved_across_protocols()
    {
        Assert.True(ProxyUriParser.TryParse("trojan://p#ss123@192.0.2.1:443?sni=a.example#MyTag", out var tr, out _));
        Assert.Equal("p#ss123", tr!.Credential);
        Assert.Equal("MyTag", tr.Tag);

        Assert.True(ProxyUriParser.TryParse("trojan://p#ss123@192.0.2.1:443", out var trNoTag, out _));
        Assert.Equal("p#ss123", trNoTag!.Credential);
        Assert.Equal("192.0.2.1:443", trNoTag.Tag);

        Assert.True(ProxyUriParser.TryParse("ss://aes-256-gcm:1234#pass@192.0.2.2:8388#Tag", out var ss, out _));
        Assert.Equal("aes-256-gcm", ss!.Method);
        Assert.Equal("1234#pass", ss.Credential);
        Assert.Equal("Tag", ss.Tag);

        Assert.True(ProxyUriParser.TryParse("hy2://p#ss@192.0.2.3:443,20000-20010/?sni=a.example#HyTag", out var hy2, out _));
        Assert.Equal("p#ss", hy2!.Credential);
        Assert.Equal("HyTag", hy2.Tag);
        Assert.Contains("20000:20010", hy2.HopPorts);

        Assert.True(ProxyUriParser.TryParse("http://user:p#ss@192.0.2.4:8080#HttpTag", out var http, out _));
        Assert.Equal("user", http!.Credential);
        Assert.Equal("p#ss", http.Password);
        Assert.Equal("HttpTag", http.Tag);
    }

    [Fact]
    public void ReplaceFragment_preserves_raw_hash_in_password()
    {
        var updated = ProxyUriParser.ReplaceFragment("trojan://p#ss@192.0.2.1:443?sni=a.example#Old", "New Tag");
        Assert.Equal("trojan://p#ss@192.0.2.1:443?sni=a.example#New%20Tag", updated);

        Assert.True(ProxyUriParser.TryParse(updated, out var parsed, out _));
        Assert.Equal("p#ss", parsed!.Credential);
        Assert.Equal("New Tag", parsed.Tag);

        var stripped = ProxyUriParser.ReplaceFragment("trojan://p#ss@192.0.2.1:443#Old", null);
        Assert.Equal("trojan://p#ss@192.0.2.1:443", stripped);
    }

    [Fact]
    public void UnescapeLenient_decodes_utf8_and_leaves_broken_percent_for_validation()
    {
        Assert.Equal("🇩🇪 DE 100%", ProxyUriParser.UnescapeLenient("%F0%9F%87%A9%F0%9F%87%AA%20DE%20100%"));
        Assert.Equal("/a%2", ProxyUriParser.UnescapeLenient("/a%2"));
        Assert.Equal("50%ZZ", ProxyUriParser.UnescapeLenient("50%ZZ"));

        // Битый escape в транспортном пути по-прежнему отсеивается до sing-box.
        Assert.True(ProxyUriParser.TryParse(
            $"vless://{Uuid}@192.0.2.1:443?type=ws&security=tls&sni=a.example&path=/a%2#BrokenPath",
            out var srv, out _));
        Assert.Equal("/a%2", srv!.Path);
        Assert.True(ProxyServer.HasBrokenEscape(srv.Path));
        Assert.False(srv.IsUsableOutbound);
    }

    [Fact]
    public void ExtractLinks_and_SubscriptionParser_handle_dirty_telegram_markdown_posts()
    {
        const string post = """
            Новые ключи на сегодня (проверено https://t.me/example_channel):
            1) `vless://11111111-2222-3333-4444-555555555555@192.0.2.1:443?security=reality&amp;sni=a.example&amp;pbk=KEY#DE%20(1)`,
            2) (trojan://p#ss@192.0.2.2:443?sni=b.example#NL) и сразу http://192.0.2.3:8080;
            Подписка: https://panel.example.com/sub/secret-token — это не прокси!
            """;

        var links = ProxyUriParser.ExtractLinks(post);
        Assert.Equal(3, links.Count);
        Assert.EndsWith("#DE%20(1)", links[0]);
        Assert.EndsWith("#NL", links[1]);
        Assert.Equal("http://192.0.2.3:8080", links[2]);

        var (servers, errors) = SubscriptionParser.ParseBody(post);
        Assert.Equal(3, servers.Count);
        Assert.Equal("DE (1)", servers[0].Tag);
        Assert.Equal("p#ss", servers[1].Credential);
        Assert.Equal(ProxyProtocol.Http, servers[2].Protocol);
        Assert.True(errors.Count <= 2);
    }

    [Fact]
    public void Xray26_and_singbox114_fields_compile_across_uri_xray_mihomo_and_singbox()
    {
        // 1. URI: pqv -> RealityMlkemHint
        Assert.True(ProxyUriParser.TryParse(
            $"vless://{Uuid}@192.0.2.1:443?security=reality&sni=a.example&pbk={ValidRealityPbk}&pqv=MLDSAKEY#PQ",
            out var pqUri, out _));
        Assert.True(pqUri!.RealityMlkemHint);

        // 2. URI: ech + pcs -> EchConfig + CertPublicKeySha256
        Assert.True(ProxyUriParser.TryParse(
            $"vless://{Uuid}@192.0.2.2:443?security=tls&sni=a.example&ech={FakeEchB64}&pcs={FakeSha256Hex}#TLS",
            out var tlsUri, out _));
        Assert.Equal(FakeEchB64, tlsUri!.EchConfig);
        Assert.Equal(FakeSha256Hex, tlsUri.CertPublicKeySha256);

        // 3. Xray JSON: mldsa65Verify + echConfigList + pinnedPeerCertSha256
        var xrayJson = $$"""
            {
              "outbounds": [
                {
                  "tag": "xray-pq",
                  "protocol": "vless",
                  "settings": { "vnext": [{ "address": "192.0.2.3", "port": 443, "users": [{ "id": "{{Uuid}}" }] }] },
                  "streamSettings": {
                    "network": "tcp",
                    "security": "reality",
                    "realitySettings": { "serverName": "a.example", "publicKey": "KEY", "mldsa65Verify": "PQKEY" }
                  }
                },
                {
                  "tag": "xray-tls",
                  "protocol": "vless",
                  "settings": { "vnext": [{ "address": "192.0.2.4", "port": 443, "users": [{ "id": "{{Uuid}}" }] }] },
                  "streamSettings": {
                    "network": "tcp",
                    "security": "tls",
                    "tlsSettings": {
                      "serverName": "b.example",
                      "echConfigList": "{{FakeEchB64}}",
                      "pinnedPeerCertSha256": "{{FakeSha256Hex}}"
                    }
                  }
                }
              ]
            }
            """;
        var (xrayServers, xrayErrors) = SubscriptionParser.ParseBody(xrayJson);
        Assert.Empty(xrayErrors);
        Assert.Equal(2, xrayServers.Count);
        Assert.True(xrayServers[0].RealityMlkemHint);
        Assert.Equal(FakeEchB64, xrayServers[1].EchConfig);
        Assert.Equal(FakeSha256Hex, xrayServers[1].CertPublicKeySha256);

        // 4. Mihomo YAML: ech-opts + mldsa65-verify
        var mihomoYaml = $"""
            proxies:
              - name: mihomo-pq
                type: vless
                server: 192.0.2.5
                port: 443
                uuid: {Uuid}
                tls: true
                servername: a.example
                reality-opts:
                  public-key: KEY
                  mldsa65-verify: PQKEY
              - name: mihomo-ech
                type: trojan
                server: 192.0.2.6
                port: 443
                password: secret
                sni: b.example
                ech-opts:
                  enable: true
                  config: {FakeEchB64}
            """;
        var (mihomoServers, mihomoErrors) = SubscriptionParser.ParseBody(mihomoYaml);
        Assert.Empty(mihomoErrors);
        Assert.Equal(2, mihomoServers.Count);
        Assert.True(mihomoServers[0].RealityMlkemHint);
        Assert.Equal(FakeEchB64, mihomoServers[1].EchConfig);

        // 5. Компилятор выставляет support_x25519mlkem768 по RealityMlkemHint, ech PEM и certificate_public_key_sha256 base64
        var engine = RuleSetLoader.Load("mode: selective\nrules: []\n");
        var compiled = new SingBoxConfigCompiler().Compile(engine.RuleSet, [pqUri, tlsUri], new SingBoxOptions
        {
            RealityMlkem = false,
        });

        using var doc = JsonDocument.Parse(compiled.Json);
        var outbounds = doc.RootElement.GetProperty("outbounds").EnumerateArray().ToList();
        var pqOut = outbounds.First(o => o.GetProperty("tag").GetString() == "PQ");
        Assert.True(pqOut.GetProperty("tls").GetProperty("reality").GetProperty("support_x25519mlkem768").GetBoolean());

        var tlsOut = outbounds.First(o => o.GetProperty("tag").GetString() == "TLS");
        var echNode = tlsOut.GetProperty("tls").GetProperty("ech");
        Assert.True(echNode.GetProperty("enabled").GetBoolean());
        Assert.Contains("BEGIN ECH CONFIGS", echNode.GetProperty("config")[0].GetString());
        Assert.Equal(FakeSha256B64, tlsOut.GetProperty("tls").GetProperty("certificate_public_key_sha256")[0].GetString());
    }

    [Fact]
    public void SubscriptionDigest_reports_only_safe_unknown_query_key_names()
    {
        Assert.True(ProxyUriParser.TryParse(
            $"vless://{Uuid}@192.0.2.1:443?security=reality&sni=a.example&pbk=KEY&pqv=ML&allow_insecure=1&future_opt=SECRET_VALUE&my-flag=1&bad key=x#S1",
            out var s1, out _));
        Assert.True(ProxyUriParser.TryParse(
            $"vless://{Uuid}@192.0.2.2:443?security=tls&sni=b.example&ech=true&pcs={FakeSha256Hex}&futureOpt=ANOTHER_SECRET#S2",
            out var s2, out _));

        var unknown = SubscriptionDigest.UnknownQueryKeys([s1!, s2!]);
        Assert.Equal(2, unknown.Count);
        Assert.Equal("futureopt", unknown[0].Key);
        Assert.Equal(2, unknown[0].Value);
        Assert.Equal("myflag", unknown[1].Key);
        Assert.Equal(1, unknown[1].Value);

        var tempDir = Path.Combine(Path.GetTempPath(), $"nz-digest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var localUrl = LocalSubscriptions.Save(
                $"vless://{Uuid}@192.0.2.1:443?security=reality&sni=a.example&pbk=KEY&pqv=ML&allow_insecure=1&future_opt=SECRET_VALUE&my-flag=1&bad key=x#S1\n"
                + $"vless://{Uuid}@192.0.2.2:443?security=tls&sni=b.example&ech=true&pcs={FakeSha256Hex}&futureOpt=ANOTHER_SECRET#S2",
                directory: tempDir);
            var text = SubscriptionDigest.Describe([localUrl], localDirectory: tempDir);
            Assert.Contains("futureopt (2)", text);
            Assert.Contains("myflag (1)", text);
            Assert.DoesNotContain("SECRET_VALUE", text);
            Assert.DoesNotContain("ANOTHER_SECRET", text);
            Assert.DoesNotContain("bad key", text);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SingBox_passthrough_preserves_future_fields_and_strips_dangerous_routing_fields()
    {
        var singBoxSub = $$"""
            {
              "outbounds": [
                {
                  "type": "vless",
                  "tag": "SB-Future",
                  "server": "192.0.2.50",
                  "server_port": "8443",
                  "uuid": "{{Uuid}}",
                  "flow": "xtls-rprx-vision-udp443",
                  "tcp_fast_open": true,
                  "multiplex": { "enabled": true, "protocol": "h2mux", "max_connections": 4 },
                  "detour": "foreign-chain",
                  "bind_interface": "eth99",
                  "domain_resolver": "foreign-dns",
                  "domain_strategy": "prefer_ipv4",
                  "routing_mark": 255,
                  "tls": {
                    "enabled": true,
                    "server_name": "sb.example",
                    "min_version": "1.3",
                    "utls": { "enabled": true, "fingerprint": "firefox" },
                    "reality": { "enabled": true, "public_key": "{{ValidRealityPbk}}", "short_id": "1234", "support_x25519mlkem768": true }
                  }
                }
              ]
            }
            """;

        var (servers, errors) = SubscriptionParser.ParseBody(singBoxSub);
        Assert.Empty(errors);
        Assert.Single(servers);
        Assert.NotNull(servers[0].RawSingBoxOutboundJson);
        Assert.True(servers[0].RealityMlkemHint);

        var engine = RuleSetLoader.Load("mode: selective\nrules: []\n");
        var compiled = new SingBoxConfigCompiler().Compile(engine.RuleSet, servers, new SingBoxOptions());

        using var doc = JsonDocument.Parse(compiled.Json);
        var outObj = doc.RootElement.GetProperty("outbounds").EnumerateArray()
            .First(o => o.GetProperty("tag").GetString() == "SB-Future");

        // Сохранены будущие/дополнительные поля sing-box
        Assert.True(outObj.GetProperty("tcp_fast_open").GetBoolean());
        Assert.Equal("h2mux", outObj.GetProperty("multiplex").GetProperty("protocol").GetString());
        Assert.Equal("1.3", outObj.GetProperty("tls").GetProperty("min_version").GetString());

        // Нормализованы числовой порт и flow
        Assert.Equal(JsonValueKind.Number, outObj.GetProperty("server_port").ValueKind);
        Assert.Equal(8443, outObj.GetProperty("server_port").GetInt32());
        Assert.Equal("xtls-rprx-vision", outObj.GetProperty("flow").GetString());
        Assert.True(outObj.GetProperty("tls").GetProperty("reality").GetProperty("support_x25519mlkem768").GetBoolean());

        // Срезаны опасные чужие поля маршрутизации/интерфейсов
        Assert.False(outObj.TryGetProperty("detour", out _));
        Assert.False(outObj.TryGetProperty("bind_interface", out _));
        Assert.False(outObj.TryGetProperty("domain_resolver", out _));
        Assert.False(outObj.TryGetProperty("domain_strategy", out _));
        Assert.False(outObj.TryGetProperty("routing_mark", out _));
    }

    [Fact]
    public async Task Validator_fast_path_checks_once_when_valid()
    {
        var engine = RuleSetLoader.Load("mode: selective\nrules: []\n");
        var servers = MakeTestServers(4);
        int calls = 0;

        var res = await SingBoxOutboundValidator.CompileAndValidateAsync(
            new SingBoxConfigCompiler(),
            engine.RuleSet,
            servers,
            new SingBoxOptions(),
            singBoxPath: null,
            CancellationToken.None,
            checker: (_, _) =>
            {
                calls++;
                return Task.FromResult<(bool, string?)>((true, null));
            });

        Assert.False(res.CheckSkipped);
        Assert.Equal(1, res.CheckCalls);
        Assert.Equal(1, calls);
        Assert.Empty(res.Rejected);
        Assert.Equal(4, res.Compilation.UsedServers.Count);
    }

    [Fact]
    public async Task Validator_skips_when_engine_path_missing_and_no_checker()
    {
        var engine = RuleSetLoader.Load("mode: selective\nrules: []\n");
        var res = await SingBoxOutboundValidator.CompileAndValidateAsync(
            new SingBoxConfigCompiler(),
            engine.RuleSet,
            MakeTestServers(2),
            new SingBoxOptions(),
            singBoxPath: null,
            CancellationToken.None);

        Assert.True(res.CheckSkipped);
        Assert.Equal(0, res.CheckCalls);
        Assert.Empty(res.Rejected);
        Assert.Equal(2, res.Compilation.UsedServers.Count);
    }

    [Fact]
    public async Task Validator_drops_named_culprit_by_index_in_two_checks()
    {
        var engine = RuleSetLoader.Load("mode: selective\nrules: []\n");
        var servers = MakeTestServers(5);

        var res = await SingBoxOutboundValidator.CompileAndValidateAsync(
            new SingBoxConfigCompiler(),
            engine.RuleSet,
            servers,
            new SingBoxOptions(),
            singBoxPath: null,
            CancellationToken.None,
            checker: (json, _) =>
            {
                // Считаем S3 (outbounds[3], т.к. outbounds[0] == direct) битым.
                bool hasBad = json.Contains("\"tag\": \"S3\"", StringComparison.Ordinal);
                return Task.FromResult<(bool, string?)>(
                    hasBad ? (false, "FATAL[0000] decode config: outbounds[3]: unknown field") : (true, null));
            });

        Assert.Equal(2, res.CheckCalls);
        Assert.Single(res.Rejected);
        Assert.Equal("S3", res.Rejected[0].Server.Tag);
        Assert.Equal(4, res.Compilation.UsedServers.Count);
        Assert.DoesNotContain(res.Compilation.UsedServers, s => s.Tag == "S3");
    }

    [Fact]
    public async Task Validator_drops_named_culprit_by_tag_in_two_checks()
    {
        var engine = RuleSetLoader.Load("mode: selective\nrules: []\n");
        var servers = MakeTestServers(5);

        var res = await SingBoxOutboundValidator.CompileAndValidateAsync(
            new SingBoxConfigCompiler(),
            engine.RuleSet,
            servers,
            new SingBoxOptions(),
            singBoxPath: null,
            CancellationToken.None,
            checker: (json, _) =>
            {
                bool hasBad = json.Contains("\"tag\": \"S4\"", StringComparison.Ordinal);
                return Task.FromResult<(bool, string?)>(
                    hasBad ? (false, "FATAL[0000] initialize outbound/vless[S4]: invalid parameter") : (true, null));
            });

        Assert.Equal(2, res.CheckCalls);
        Assert.Single(res.Rejected);
        Assert.Equal("S4", res.Rejected[0].Server.Tag);
        Assert.Equal(4, res.Compilation.UsedServers.Count);
    }

    [Fact]
    public async Task Validator_dichotomy_isolates_multiple_broken_outbounds_without_stderr_hints()
    {
        var engine = RuleSetLoader.Load("mode: selective\nrules: []\n");
        var servers = MakeTestServers(16);
        var badTags = new HashSet<string>(StringComparer.Ordinal) { "S2", "S9", "S15" };

        var res = await SingBoxOutboundValidator.CompileAndValidateAsync(
            new SingBoxConfigCompiler(),
            engine.RuleSet,
            servers,
            new SingBoxOptions(),
            singBoxPath: null,
            CancellationToken.None,
            checker: (json, _) =>
            {
                bool hasBad = badTags.Any(t => json.Contains($"\"tag\": \"{t}\"", StringComparison.Ordinal));
                return Task.FromResult<(bool, string?)>(
                    hasBad ? (false, "FATAL[0000] generic decode failure") : (true, null));
            },
            maxChecks: 32);

        Assert.Equal(3, res.Rejected.Count);
        Assert.Equal(badTags, res.Rejected.Select(r => r.Server.Tag).ToHashSet(StringComparer.Ordinal));
        Assert.Equal(13, res.Compilation.UsedServers.Count);
        Assert.True(res.CheckCalls <= 26, $"Ожидалось экономное число проверок, было {res.CheckCalls}");
    }

    [Fact]
    public async Task Validator_keeps_initial_when_skeleton_itself_fails()
    {
        var engine = RuleSetLoader.Load("mode: selective\nrules: []\n");
        var servers = MakeTestServers(4);

        var res = await SingBoxOutboundValidator.CompileAndValidateAsync(
            new SingBoxConfigCompiler(),
            engine.RuleSet,
            servers,
            new SingBoxOptions(),
            singBoxPath: null,
            CancellationToken.None,
            checker: (_, _) => Task.FromResult<(bool, string?)>((false, "FATAL[0000] broken dns section")));

        Assert.Equal(2, res.CheckCalls);
        Assert.Empty(res.Rejected);
        Assert.Equal(4, res.Compilation.UsedServers.Count);
    }

    [Fact]
    public void Validator_SanitizeError_strips_paths_uuids_and_secrets()
    {
        var raw = $"FATAL[0000] decode config at C:\\Temp\\netzapret-check-123.json: id {Uuid} password=\"topsecret\"";
        var clean = SingBoxOutboundValidator.SanitizeError(raw, @"C:\Temp\netzapret-check-123.json");

        Assert.DoesNotContain("netzapret-check-123.json", clean);
        Assert.DoesNotContain(Uuid, clean);
        Assert.DoesNotContain("topsecret", clean);
        Assert.Contains("<config>", clean);
        Assert.Contains("<uuid>", clean);
        Assert.Contains("<скрыто>", clean);
    }

    [Fact]
    public async Task Live_singbox_check_accepts_new_tls_fields_and_filters_broken_passthrough()
    {
        var singBox = FindSingBoxExecutable();
        if (singBox is null)
            return;

        Assert.True(ProxyUriParser.TryParse(
            $"vless://{Uuid}@192.0.2.1:443?security=reality&sni=example.com&pbk=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA&pqv=MLDSAKEY#Good-PQ",
            out var goodPq, out _));
        Assert.True(ProxyUriParser.TryParse(
            $"vless://{Uuid}@192.0.2.2:443?security=tls&sni=example.com&ech={FakeEchB64}&pcs={FakeSha256Hex}#Good-ECH",
            out var goodEch, out _));

        // Валидный pass-through с multiplex и tcp_fast_open.
        var goodPassJson = $$"""
            {
              "outbounds": [
                {
                  "type": "vless",
                  "tag": "Good-Pass",
                  "server": "192.0.2.3",
                  "server_port": 443,
                  "uuid": "{{Uuid}}",
                  "tcp_fast_open": true,
                  "multiplex": { "enabled": true, "protocol": "h2mux" },
                  "tls": { "enabled": true, "server_name": "example.com" }
                },
                {
                  "type": "vless",
                  "tag": "Bad-UnknownField",
                  "server": "192.0.2.4",
                  "server_port": 443,
                  "uuid": "{{Uuid}}",
                  "totally_nonexistent_singbox_field_xyz": true,
                  "tls": { "enabled": true, "server_name": "example.com" }
                }
              ]
            }
            """;
        var (parsedSb, sbErrors) = SubscriptionParser.ParseBody(goodPassJson);
        Assert.Empty(sbErrors);

        var engine = RuleSetLoader.Load("mode: selective\nrules: []\n");
        var all = new List<ProxyServer> { goodPq!, goodEch!, parsedSb[0], parsedSb[1] };

        var validated = await SingBoxOutboundValidator.CompileAndValidateAsync(
            new SingBoxConfigCompiler(),
            engine.RuleSet,
            all,
            new SingBoxOptions(),
            singBox,
            CancellationToken.None);

        Assert.False(validated.CheckSkipped);
        Assert.Single(validated.Rejected);
        Assert.Equal("Bad-UnknownField", validated.Rejected[0].Server.Tag);
        Assert.Equal(3, validated.Compilation.UsedServers.Count);

        var recheck = await SingBoxOutboundValidator.RunSingBoxCheckAsync(
            singBox, validated.Compilation.Json, CancellationToken.None);
        Assert.True(recheck.Ok, recheck.Error);
    }

    private static List<ProxyServer> MakeTestServers(int count)
    {
        var list = new List<ProxyServer>(count);
        for (int i = 1; i <= count; i++)
        {
            list.Add(new ProxyServer
            {
                Protocol = ProxyProtocol.Vless,
                Tag = $"S{i}",
                Host = $"192.0.2.{i}",
                Port = 443,
                Credential = Uuid,
                Transport = "tcp",
                Security = "tls",
                Sni = "example.com",
            });
        }

        return list;
    }

    private static string? FindSingBoxExecutable()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "build", "engines", "sing-box", "sing-box.exe");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        return null;
    }
}

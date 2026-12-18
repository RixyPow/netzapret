using System.Buffers.Binary;
using System.Net;
using NetZapret.Core.Mods;
using NetZapret.Core.Updates;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class SecurityHardeningTests
{
    [Theory]
    [InlineData("--writable=/tmp")]
    [InlineData("--writable")]
    [InlineData("--wf-save=out.txt")]
    [InlineData("--hostlist-auto=auto.txt")]
    [InlineData("--hostlist-auto-debug=dbg.txt")]
    [InlineData("--chdir=C:/Windows")]
    [InlineData("--interpreter")]
    [InlineData("--lua-mods=1")]
    [InlineData("--lua-desync=orchestra:key=tls:db=C:/tmp/a.db")]
    [InlineData("@evil.txt")]
    [InlineData("$evil.txt")]
    [InlineData("--lua-init=os.execute('calc')")]
    public void FindDangerousWinwsFlag_blocks_unsafe_flags(string flag)
    {
        var path = Path.Combine(Path.GetTempPath(), "nz-flag-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(path, flag);
            Assert.NotNull(ModDiscovery.FindDangerousWinwsFlag(path));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Theory]
    [InlineData("--lua-init=@lua/nz-video.lua")]
    [InlineData("--lua-desync=fake:blob=fake_default_tls")]
    [InlineData("--filter-tcp=443")]
    public void FindDangerousWinwsFlag_allows_safe_flags(string flag)
    {
        var path = Path.Combine(Path.GetTempPath(), "nz-flag-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(path, flag);
            Assert.Null(ModDiscovery.FindDangerousWinwsFlag(path));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void FakeChoice_rejects_path_traversal_and_ads_blob_names()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-sec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(temp, "bin"));
        try
        {
            File.WriteAllBytes(Path.Combine(temp, "secret.bin"), [1, 2, 3]);
            var args = new List<string>
            {
                "--blob=tls_test:@bin/tls.bin",
                "--new",
                "--name=s",
                "--filter-tcp=443",
                "--lua-desync=fake:blob=tls_test",
            };
            IReadOnlyList<FakeSwap> malicious =
            [
                new FakeSwap("test", "s", 0, "../secret.bin"),
                new FakeSwap("test", "s", 0, "tls.bin:stream"),
            ];

            int replaced = FakeChoice.Apply(args, "test", malicious, temp);
            Assert.Equal(0, replaced);
            Assert.Contains("--blob=tls_test:@bin/tls.bin", args);
            Assert.DoesNotContain(args, a => a.Contains("secret.bin", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PrepareWritable_refuses_escape_outside_zapret_root()
    {
        var temp = Path.Combine(Path.GetTempPath(), "nz-pw-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(temp, "zapret");
        var escaped = Path.Combine(temp, "outside");
        Directory.CreateDirectory(root);
        try
        {
            WinwsCommandLine.PrepareWritable(["--writable=../outside"], root);
            Assert.False(Directory.Exists(escaped));
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MihomoConfigParser_stops_billion_laughs_yaml_bomb()
    {
        var bomb = """
            a: &a ["lol", "lol", "lol", "lol", "lol"]
            b: &b [*a, *a, *a, *a, *a]
            c: &c [*b, *b, *b, *b, *b]
            d: &d [*c, *c, *c, *c, *c]
            e: &e [*d, *d, *d, *d, *d]
            f: &f [*e, *e, *e, *e, *e]
            g: &g [*f, *f, *f, *f, *f]
            proxies: *g
            """;

        var parsed = MihomoConfigParser.Parse(bomb);
        Assert.Empty(parsed.Servers);
    }

    [Fact]
    public void UpdateApplyScript_quotes_log_variable()
    {
        Directory.CreateDirectory(UpdateInstaller.StagingDirectory);
        var path = UpdateInstaller.WriteApplyScript(
            new UpdatePlan { StagedAt = @"C:\nz\runtime\update\NetZapret-9.9.9", Files = 1, Kept = [] },
            @"C:\Users\A&B\NetZapret",
            relaunch: "NetZapret.exe");

        var script = File.ReadAllText(path);
        Assert.Contains("echo Details: \"%LOG%\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("echo Details: %LOG%\r\n", script, StringComparison.Ordinal);
    }

    [Fact]
    public void LogSecrets_scrubs_basic_auth_passphrase_and_extra_schemes()
    {
        var raw = "Authorization: Basic dXNlcjpwYXNzMTIzNDU= passphrase=topsecret secret_key=abcd shadowsocks://secret@host:443 juicity://uuid:pw@host:443";
        var scrubbed = LogSecrets.Scrub(raw);

        Assert.DoesNotContain("dXNlcjpwYXNzMTIzNDU=", scrubbed);
        Assert.DoesNotContain("topsecret", scrubbed);
        Assert.DoesNotContain("abcd", scrubbed);
        Assert.DoesNotContain("shadowsocks://", scrubbed);
        Assert.DoesNotContain("juicity://", scrubbed);
    }

    [Fact]
    public void StripPacSecrets_strips_credentials_path_and_query()
    {
        var clean = NetworkSnapshot.StripPacSecrets("https://user:pass@proxy.example.com:8443/pac/secret-token?key=123");
        Assert.Equal("https://proxy.example.com:8443/…", clean);
    }

    [Fact]
    public void PanelError_fallback_scrubs_urls_and_proxy_links()
    {
        var ex = new InvalidOperationException("Failed fetching https://panel.example/sub/very-secret-token and vless://11111111-2222-3333-4444-555555555555@host:443");
        var message = PanelError.Describe(ex);

        Assert.DoesNotContain("very-secret-token", message);
        Assert.DoesNotContain("vless://", message);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("1.1.1.1", false)]
    [InlineData("198.18.0.42", false)]
    public void PageResources_ssrf_guard_blocks_local_but_allows_public_and_fakeip(string ipText, bool expectedForbidden)
    {
        Assert.Equal(expectedForbidden, PageResources.IsForbiddenLocalAddress(IPAddress.Parse(ipText)));
    }

    [Fact]
    public void DnsWire_Parse_verifies_transaction_id_when_provided()
    {
        var query = DnsWire.Query("example.com", DnsWire.TypeA);
        var txId = BinaryPrimitives.ReadUInt16BigEndian(query);

        var response = (byte[])query.Clone();
        response[2] |= 0x80; // QR = response

        Assert.NotNull(DnsWire.Parse(response, txId));
        Assert.Null(DnsWire.Parse(response, (ushort)(txId ^ 1)));
    }
}

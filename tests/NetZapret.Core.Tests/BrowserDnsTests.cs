using NetZapret.Core.Diagnostics;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Браузер со своим DNS и сертификат НУЦ — разбор по тексту настроек.
/// </summary>
/// <remarks>
/// Сами браузеры и хранилища в тестах не трогаются: проверяется только
/// чтение. Ложная тревога здесь так же вредна, как пропуск: режим Chromium
/// «автоматически» стоит у всех, и жалоба на него стояла бы у каждого.
/// </remarks>
public sealed class BrowserDnsTests
{
    [Fact]
    public void Chromium_secure_mode_is_found_with_its_provider()
    {
        var state = """{"dns_over_https":{"mode":"secure","templates":"https://dns.example/dns-query"}}""";

        Assert.Equal("https://dns.example/dns-query", BrowserDns.ChromiumSecure(state));
    }

    [Theory]
    [InlineData("""{"dns_over_https":{"mode":"automatic"}}""")]
    [InlineData("""{"dns_over_https":{"mode":"off"}}""")]
    [InlineData("""{"browser":{}}""")]
    [InlineData("")]
    [InlineData("не json")]
    public void Automatic_off_and_absent_are_not_a_bypass(string state)
    {
        Assert.Null(BrowserDns.ChromiumSecure(state));
    }

    [Theory]
    [InlineData("2")]
    [InlineData("3")]
    public void Firefox_trr_on_is_found(string mode)
    {
        var prefs = $"""
            user_pref("network.trr.mode", {mode});
            user_pref("network.trr.uri", "https://mozilla.cloudflare-dns.com/dns-query");
            """;

        Assert.Equal("https://mozilla.cloudflare-dns.com/dns-query", BrowserDns.FirefoxTrr(prefs));
    }

    [Theory]
    [InlineData("""user_pref("network.trr.mode", 5);""")]
    [InlineData("""user_pref("network.trr.mode", 0);""")]
    [InlineData("""user_pref("network.trr.mode", 5); user_pref("network.trr.use_ohttp", true);""")]
    [InlineData("""user_pref("browser.startup.page", 3);""")]
    public void Firefox_trr_off_is_not_a_bypass(string prefs)
    {
        Assert.Null(BrowserDns.FirefoxTrr(prefs));
    }

    [Fact]
    public void Firefox_trr_reads_custom_uri_and_waterfox_ohttp()
    {
        var custom = """
            user_pref("network.trr.mode", 3);
            user_pref("network.trr.custom_uri", "https://dns.google/dns-query");
            """;
        Assert.Equal("https://dns.google/dns-query", BrowserDns.FirefoxTrr(custom));

        var ohttp = """user_pref("network.trr.use_ohttp", true);""";
        Assert.Equal("", BrowserDns.FirefoxTrr(ohttp));
    }

    [Fact]
    public void Scan_detects_chromium_and_gecko_forks()
    {
        var root = Path.Combine(Path.GetTempPath(), "nz-browser-dns-" + Guid.NewGuid().ToString("N"));
        var local = Path.Combine(root, "Local");
        var roaming = Path.Combine(root, "Roaming");

        try
        {
            static void Write(string path, string content)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, content);
            }

            Write(Path.Combine(local, "imput", "Helium", "User Data", "Local State"),
                """{"dns_over_https":{"mode":"secure","templates":"https://cloudflare-dns.com/dns-query"}}""");
            Write(Path.Combine(roaming, "Opera Software", "Opera GX Stable", "Local State"),
                """{"dns_over_https":{"mode":"secure","templates":"https://dns.google/dns-query"}}""");
            Write(Path.Combine(local, "Chromium", "User Data", "Local State"),
                """{"dns_over_https":{"mode":"automatic"}}""");
            Write(Path.Combine(roaming, "zen", "Profiles", "abc.default", "prefs.js"),
                """
                user_pref("network.trr.mode", 3);
                user_pref("network.trr.custom_uri", "https://dns.google/dns-query");
                """);
            Write(Path.Combine(roaming, "Waterfox", "Profiles", "wf.default", "prefs.js"),
                """user_pref("network.trr.use_ohttp", true);""");
            Write(Path.Combine(roaming, "librewolf", "Profiles", "lw.default", "prefs.js"),
                """user_pref("network.trr.mode", 2); user_pref("network.trr.uri", "https://dns.quad9.net/dns-query");""");
            Write(Path.Combine(roaming, "Floorp", "Profiles", "fl.default", "prefs.js"),
                """user_pref("network.trr.mode", 5);""");

            var found = BrowserDns.Scan(local, roaming, _ => null);

            Assert.Contains(found, b => b.Browser == "Helium" && b.Provider == "https://cloudflare-dns.com/dns-query");
            Assert.Contains(found, b => b.Browser == "Opera GX" && b.Provider == "https://dns.google/dns-query");
            Assert.Contains(found, b => b.Browser == "Zen" && b.Provider == "https://dns.google/dns-query");
            Assert.Contains(found, b => b.Browser == "Waterfox" && b.Provider == "");
            Assert.Contains(found, b => b.Browser == "LibreWolf" && b.Provider == "https://dns.quad9.net/dns-query");
            Assert.DoesNotContain(found, b => b.Browser == "Chromium");
            Assert.DoesNotContain(found, b => b.Browser == "Floorp");
            Assert.Equal(5, found.Count);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("CN=Russian Trusted Root CA, O=The Ministry of Digital Development and Communications, C=RU", true)]
    [InlineData("CN=Russian Trusted Sub CA, O=The Ministry of Digital Development and Communications, C=RU", true)]
    [InlineData("CN=ISRG Root X1, O=Internet Security Research Group, C=US", false)]
    public void Russian_root_is_recognised_by_name(string subject, bool expected)
    {
        Assert.Equal(expected, RussianRoot.IsRussianRoot(subject));
    }
}

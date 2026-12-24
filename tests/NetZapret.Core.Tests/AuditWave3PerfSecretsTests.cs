using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Волна 3: регрессии оптимизаций горячих путей, устойчивость регулярных выражений
/// к катастрофическому откату (ReDoS) и сквозная защита секретов.
/// </summary>
public sealed class AuditWave3PerfSecretsTests : IDisposable
{
    // Выдуманные значения: настоящим секретам в тестах не место.
    private const string Uuid = "0b3e6d2c-3333-4a2b-9c3d-123456789abc";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nz-w3-perf-{Guid.NewGuid():N}");

    public AuditWave3PerfSecretsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "runtime"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static void AssertFast(Action action, int budgetMs, string what)
    {
        action(); // прогрев JIT
        var sw = Stopwatch.StartNew();
        action();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < budgetMs, $"{what}: {sw.ElapsedMilliseconds} мс (порог {budgetMs} мс)");
    }

    // =====================================================================
    // GlobMatcher — линейное сопоставление без Regex
    // =====================================================================

    [Theory]
    [InlineData("*.foo*bar", "fooXbar", true)]
    [InlineData("*.foo*bar", "sub.fooXbar", true)]
    [InlineData("*.foo*bar", "subfooXbar", false)]
    [InlineData("*game*.exe", "MyGameLauncher.EXE", true)]
    [InlineData("*game*.exe", "launcher.exe", false)]
    [InlineData("a?c", "abc", true)]
    [InlineData("a?c", "ac", false)]
    [InlineData("a*", "a", true)]
    [InlineData("*", "anything", true)]
    [InlineData("**x**", "yyxyy", true)]
    [InlineData("ab*cd*ef", "abXXcdYYef", true)]
    [InlineData("ab*cd*ef", "abcdef", true)]
    [InlineData("ab*cd*ef", "abef", false)]
    [InlineData("ab*ab", "ab", false)]
    [InlineData("ab*ab", "abab", true)]
    [InlineData("*.ex?mple.*", "www.example.org", true)]
    [InlineData("*.ex?mple.*", "example.org", true)]
    [InlineData("*.ex?mple.*", "exmple.org", false)]
    public void GlobMatcherKeepsWildcardSemantics(string pattern, string input, bool expected) =>
        Assert.Equal(expected, GlobMatcher.Compile(pattern).IsMatch(input));

    [Fact]
    public void GlobMatcherSurvivesBacktrackingBomb()
    {
        var input = new string('a', 100_000);
        var glob = GlobMatcher.Compile("*a*a*a*a*a*a*a*a*b");

        AssertFast(() => Assert.False(glob.IsMatch(input)), 500, "glob *a*a*…*b на 100 КБ");
        Assert.True(glob.IsMatch(input + "b"));
    }

    // =====================================================================
    // DomainTrie / ZoneIndex / RuleEngine — индекс без аллокаций
    // =====================================================================

    [Fact]
    public void DomainTrieFindsCoveringZoneCaseInsensitively()
    {
        var trie = new DomainTrie();
        trie.AddMin("Example.COM", 5);
        trie.AddMin("sub.example.com", 2);
        trie.AddMin("example.com", 9); // не уменьшает 5 → 5 остаётся минимумом? нет: 9 > 5

        Assert.Equal(2, trie.FirstCovering("a.SUB.example.com"));
        Assert.Equal(5, trie.FirstCovering("other.example.com"));
        Assert.Equal(-1, trie.FirstCovering("example.org"));
        Assert.True(trie.ContainsCovering("deep.a.b.example.com"));
        Assert.False(trie.ContainsCovering("notexample.com"));
    }

    [Fact]
    public void ZoneIndexPicksLowestRuleAndDoesNotAllocate()
    {
        var index = new ZoneIndex([["openai.com"], ["*.api.openai.com", "chatgpt.com"], ["com"]]);

        Assert.Equal(0, index.First("api.openai.com"));
        Assert.Equal(1, index.First("chatgpt.com"));
        Assert.Equal(2, index.First("random.com"));
        Assert.Equal(-1, index.First("random.org"));

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            index.First("x.y.api.openai.com");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 1024, $"ZoneIndex.First выделил {allocated} Б на 1000 вызовов");
    }

    private static ConnectionEvent Ev(string? host = null, string? ip = null, string? exe = null) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        Protocol = ProtocolKind.Tcp,
        Hostname = host,
        RemoteAddress = ip is null ? null : IPAddress.Parse(ip),
        RemotePort = 443,
        ExecutablePath = exe,
    };

    private static RoutingRule Rule(MatchKind match, string value, RoutingMode mode, RuleSource source = RuleSource.Base) =>
        new() { Match = match, Value = value, Mode = mode, Source = source };

    /// <summary>Эталон: та же логика «первое совпавшее правило», что до индекса.</summary>
    private static (RoutingMode Mode, RoutingRule? Rule, bool Unevaluable) Reference(RuleSet set, ConnectionEvent ev)
    {
        bool saw = false;
        var host = ev.Hostname?.TrimEnd('.');
        foreach (var rule in set.Rules)
        {
            if (string.IsNullOrEmpty(host)
                && (rule.Match == MatchKind.Domain
                    || (rule.Match == MatchKind.HostList && rule.HostListDomains.Count > 0 && rule.HostListCidrs.Count == 0)))
            {
                saw = true;
                continue;
            }

            if (string.IsNullOrEmpty(host) && rule.Match == MatchKind.HostList && rule.HostListDomains.Count > 0)
                saw = true;

            if (rule.Matches(ev, out _))
                return (rule.Mode, rule, saw);
        }

        return (set.DefaultMode, null, saw);
    }

    [Fact]
    public void RuleEngineIndexMatchesReferenceFirstMatchWins()
    {
        var zones = Rule(MatchKind.HostList, "zones.txt", RoutingMode.Desync);
        zones.LoadHostList(["youtube.com", "*.googlevideo.com", "*cdn*.example.net"]);
        var mixed = Rule(MatchKind.HostList, "mixed.txt", RoutingMode.Proxy, RuleSource.User);
        mixed.LoadHostList(["openai.com"]);
        mixed.LoadHostListAddresses(["198.51.100.0/24"]);
        var ipset = Rule(MatchKind.IpSet, "ipset.txt", RoutingMode.Desync);
        ipset.LoadIpSet(["203.0.113.0/24"]);

        var engine = RuleEngine.Build(
        [
            Rule(MatchKind.Domain, "chat.openai.com", RoutingMode.Direct, RuleSource.User),
            Rule(MatchKind.Domain, "*.youtube.com", RoutingMode.Proxy),
            Rule(MatchKind.Domain, "*.foo*bar", RoutingMode.Direct),
            Rule(MatchKind.Process, "game.exe", RoutingMode.Direct, RuleSource.User),
            zones,
            mixed,
            ipset,
            Rule(MatchKind.Ip, "192.0.2.0/24", RoutingMode.Proxy),
        ], RoutingMode.Direct);

        var events = new[]
        {
            Ev("chat.openai.com"), Ev("api.openai.com"), Ev("www.youtube.com"), Ev("youtube.com"),
            Ev("r1.googlevideo.com"), Ev("acdn1.example.net"), Ev("fooXbar"), Ev("s.fooXbar"),
            Ev("unknown.org"), Ev("unknown.org", "203.0.113.5"), Ev(null, "198.51.100.7"),
            Ev(null, "203.0.113.9"), Ev(null, "192.0.2.1"), Ev(null, "8.8.8.8"),
            Ev("x.youtube.com", exe: @"C:\Games\game.exe"), Ev("YOUTUBE.COM."),
        };

        // Несколько проходов: индекс строится лениво и потом переиспользуется.
        for (int pass = 0; pass < 3; pass++)
        {
            foreach (var ev in events)
            {
                var expected = Reference(engine.RuleSet, ev);
                var actual = engine.Evaluate(ev);

                Assert.Same(expected.Rule, actual.Rule);
                Assert.Equal(expected.Mode, actual.Mode);
                Assert.Equal(expected.Unevaluable, actual.HadUnevaluableDomainRules);
            }
        }
    }

    [Fact]
    public void RuleEngineIndexSeesListsLoadedAfterBuild()
    {
        // RuleSetExpander.Expand догружает списки уже после RuleEngine.Build.
        var list = Rule(MatchKind.HostList, "late.txt", RoutingMode.Proxy);
        var engine = RuleEngine.Build(
        [
            Rule(MatchKind.Domain, "a.example", RoutingMode.Direct),
            Rule(MatchKind.Domain, "b.example", RoutingMode.Direct),
            Rule(MatchKind.Domain, "c.example", RoutingMode.Direct),
            list,
        ], RoutingMode.Direct);

        Assert.Null(engine.Evaluate(Ev("late.example.org")).Rule);

        list.LoadHostList(["example.org"]);

        Assert.Same(list, engine.Evaluate(Ev("late.example.org")).Rule);
    }

    // =====================================================================
    // HTML: линейный разбор вместо Regex (ReDoS)
    // =====================================================================

    [Fact]
    public void PageResourcesExtractsSameAsBeforeAndSkipsComments()
    {
        const string html = """
            <html><head>
            <!-- <script src="https://dead.example-old.com/a.js"></script> -->
            <script src='https://cdn.jsdelivr.net/npm/x.js'></script>
            <link rel="stylesheet preload" href="https://fonts.googleapis.com/css?family=A">
            <link rel=modulepreload href=//static.cdnsite.net/m.js>
            <link rel="dns-prefetch" href="https://i1.ytimg.com">
            <script src="https://www.google-analytics.com/ga.js"></script>
            </head><body>
            <iframe src="https://www.youtube-nocookie.com/embed/x"></iframe>
            <img src="/local.png" srcset="https://img.cdnhost.org/a.png 1x, https://img2.cdnhost.org/b.png 2x">
            <video poster="https://posters.example.io/p.jpg" src="https://media.example.io/v.mp4"></video>
            </body></html>
            """;

        var result = PageResources.Extract("page.example.com", html, limit: 50);
        var hosts = result.Resources.Select(r => r.Host).ToList();

        Assert.DoesNotContain(hosts, h => h.Contains("dead.example-old", StringComparison.Ordinal));
        Assert.Contains("cdn.jsdelivr.net", hosts);
        Assert.Contains("fonts.googleapis.com", hosts);
        Assert.Contains("static.cdnsite.net", hosts);
        Assert.Contains(hosts, h => h.EndsWith("ytimg.com", StringComparison.Ordinal));
        Assert.Contains(hosts, h => h.Contains("youtube-nocookie.com", StringComparison.Ordinal));
        Assert.Contains(hosts, h => h.Contains("cdnhost.org", StringComparison.Ordinal));
        Assert.Contains(hosts, h => h.Contains("example.io", StringComparison.Ordinal));
        Assert.Equal(1, result.SkippedTrackers);

        Assert.Equal(PageResourceKind.Script, result.Resources.First(r => r.Host == "cdn.jsdelivr.net").Kind);
        Assert.Equal(PageResourceKind.Style, result.Resources.First(r => r.Host == "fonts.googleapis.com").Kind);
    }

    [Fact]
    public void PageAssetsKeepsBundleOrderingAndSameHost()
    {
        const string html = """
            <script src="/js/matomo.js"></script>
            <script src="https://shop.example/js/vendors.bundle.js?v=1"></script>
            <script src="https://other.example/x.js"></script>
            <link rel="modulepreload" href="/_app/entry.start.js">
            <link rel="stylesheet" href="/css/site.css">
            """;

        var paths = PageAssets.SameSite("shop.example", html);

        Assert.Equal(["/js/vendors.bundle.js?v=1", "/_app/entry.start.js", "/js/matomo.js", "/css/site.css"], paths);
    }

    [Fact]
    public void HtmlParsersAreLinearOnAdversarialInput()
    {
        var scripts = string.Concat(Enumerable.Repeat("<script ", 25_000));
        var comments = string.Concat(Enumerable.Repeat("<!-- ", 50_000));
        var imgs = string.Concat(Enumerable.Repeat("<img src=\"", 25_000));
        var unclosedScript = string.Concat(Enumerable.Repeat("<script>", 25_000));

        AssertFast(() => PageAssets.SameSite("x.example", scripts), 1000, "PageAssets.SameSite <script x25000");
        AssertFast(() => PageResources.Extract("x.example", scripts), 1000, "PageResources <script x25000");
        AssertFast(() => PageResources.Extract("x.example", comments), 1000, "PageResources <!-- x50000");
        AssertFast(() => PageResources.Extract("x.example", imgs), 1000, "PageResources <img x25000");
        AssertFast(() => BlockCheck.VisibleText(unclosedScript), 1000, "BlockCheck.VisibleText <script> x25000");
    }

    [Fact]
    public void VisibleTextDropsScriptsStylesAndTags()
    {
        const string html = "<html><head><style>.a{}</style><SCRIPT type=x>cookies blocked</script ></head>"
            + "<body><h1>Not&nbsp;available   in your\n region</h1><p>ok &amp; more</p></body></html>";

        var text = BlockCheck.VisibleText(html);

        Assert.DoesNotContain("cookies", text);
        Assert.DoesNotContain(".a{}", text);
        Assert.Contains("available in your region", text.Replace('\u00A0', ' '));
        Assert.Contains("ok & more", text);
    }

    [Fact]
    public void HeaderParsingIsByteExact()
    {
        var raw = Encoding.ASCII.GetBytes(
            "HTTP/1.1 403 Forbidden\r\nContent-Length: 1234\r\ncf-mitigated: Challenge\r\n"
            + "Alt-Svc: h3=\":443\"\r\nTransfer-Encoding: gzip\r\nTransfer-Encoding: chunked\r\nLocation:  /en/ \r\n\r\nbody");

        Assert.Equal(403, BlockCheck.ParseStatus(raw, raw.Length));
        Assert.Equal(1234, BlockCheck.ParseContentLength(raw, raw.Length));
        Assert.True(BlockCheck.IsBotChallenge(raw, raw.Length));
        Assert.Equal(["gzip", "chunked"], BlockCheck.HeaderValues(raw, raw.Length, "transfer-encoding"));
        Assert.Equal("/en/", BlockCheck.HeaderValue(raw, raw.Length, "LOCATION"));
        Assert.Equal(raw.Length - 4, BlockCheck.HeaderLength(raw, raw.Length));

        var bad = Encoding.ASCII.GetBytes("HTTP/1.1 4x3 Oops\r\nContent-Length: -5\r\n\r\n");
        Assert.Null(BlockCheck.ParseStatus(bad, bad.Length));
        Assert.Null(BlockCheck.ParseContentLength(bad, bad.Length));
        Assert.Null(BlockCheck.ParseStatus("SSH-2.0\r\n"u8.ToArray(), 9));
    }

    [Fact]
    public void ChunkedGzipBodyDecodesFromMemorySlice()
    {
        var html = "<html>" + new string('x', 20_000) + "<script src=\"/app.js\"></script></html>";
        byte[] gz;
        using (var ms = new MemoryStream())
        {
            using (var z = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                z.Write(Encoding.UTF8.GetBytes(html));
            gz = ms.ToArray();
        }

        var chunked = new MemoryStream();
        chunked.Write(Encoding.ASCII.GetBytes("HEADERS"));
        int half = gz.Length / 2;
        chunked.Write(Encoding.ASCII.GetBytes($"{half:x};ext=1\r\n"));
        chunked.Write(gz, 0, half);
        chunked.Write(Encoding.ASCII.GetBytes($"\r\n{gz.Length - half:X}\r\n"));
        chunked.Write(gz, half, gz.Length - half);
        chunked.Write(Encoding.ASCII.GetBytes("\r\n0\r\n\r\n"));

        var decoded = PageAssets.Decode(chunked.GetBuffer().AsMemory(7, (int)chunked.Length - 7), chunked: true, "gzip");

        Assert.Equal(html, decoded);
        Assert.Null(PageAssets.Unchunk(Encoding.ASCII.GetBytes("zz\r\nabc")));
    }

    [Fact]
    public void TrackerLookupStillMatchesSuffixesOnly()
    {
        Assert.True(PageResources.IsTracker("www.Google-Analytics.com."));
        Assert.True(PageResources.IsTracker("mc.yandex.ru"));
        Assert.False(PageResources.IsTracker("yandex.ru"));
        Assert.False(PageResources.IsTracker("notdoubleclick.net"));
        Assert.False(PageResources.IsTracker("  "));
    }

    // =====================================================================
    // Подписки, снимок сети, коды ошибок
    // =====================================================================

    private static ProxyServer Server(string tag, string host, string credential, string? sni = null) => new()
    {
        Protocol = ProxyProtocol.Vless,
        Tag = tag,
        Host = host,
        Port = 443,
        Credential = credential,
        Sni = sni,
    };

    [Fact]
    public void PoolIdentityComparerMatchesStringIdentity()
    {
        var a = Server("DE", "Host.example", Uuid, "a.example");
        var aCopy = Server("NL", " host.EXAMPLE ", Uuid, "a.example");
        var b = Server("DE", "host.example", Uuid, "b.example");

        var tags = SubscriptionPool.Tag([("one", [a, b]), ("two", [aCopy])]);
        var copies = SubscriptionPool.Copies([("one", [a, aCopy, b])]);

        Assert.Equal(SubscriptionPool.Identity(a), SubscriptionPool.Identity(aCopy));
        Assert.Equal("DE", tags[0][0]);
        Assert.Equal("DE #2", tags[0][1]);
        Assert.Equal("DE", tags[1][0]);
        Assert.Equal([null, "DE", null], copies[0]);
        Assert.True(SubscriptionPool.SameServers([a with { Tag = "x" }], [aCopy with { Tag = "x" }]));
        Assert.False(SubscriptionPool.SameServers([a], [b]));
    }

    [Theory]
    [InlineData("/a%2Fb", false)]
    [InlineData("/a%2", true)]
    [InlineData("/a%zz", true)]
    [InlineData("/a%", true)]
    [InlineData("/plain", false)]
    [InlineData(null, false)]
    public void BrokenEscapeDetectionWithoutRegex(string? path, bool broken) =>
        Assert.Equal(broken, ProxyServer.HasBrokenEscape(path));

    [Fact]
    public void PnpParserHandlesMixedNewlinesWithoutSplit()
    {
        var output = "Instance ID: ROOT\\NET\\0001\r\nDevice Description: Wintun Userspace Tunnel\r\nStatus: Problem\r\n"
            + "Problem Code: 38\r\n\r\nInstance ID: X\nDevice Description: Realtek\nStatus: Started\n\n"
            + "ИД экземпляра: Y\nОписание устройства: netzapret0\nСостояние: Запущено\n";

        var parsed = NetworkSnapshot.ParsePnpTunDevices(output);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("PnP: Wintun Userspace Tunnel · Problem · проблема: 38", parsed[0]);
        Assert.Equal("PnP: netzapret0 · Запущено", parsed[1]);
    }

    [Fact]
    public void EngineErrorScanSkipsInfoNoiseButFindsFatal()
    {
        var log = new StringBuilder();
        for (int i = 0; i < 20_000; i++)
            log.Append("INFO[").Append(i).Append("] inbound/tun[tun-in]: inbound connection to 1.2.3.4:443\n");
        log.Append("FATAL[0015] start service: configure tun interface: previous version of the driver is still in memory\n");

        IReadOnlyList<ReportErrorFinding> found = [];
        AssertFast(() => found = EngineErrors.ScanReport(null, null, [("sing-box.log", log.ToString())]), 1500, "ScanReport 20k строк");

        Assert.Contains(found, f => f.Code == "NZ-SB-WINTUN-MEM");
    }

    // =====================================================================
    // Секреты: экзотические кодировки
    // =====================================================================

    [Theory]
    [InlineData("cfg {\"link\":\"vless:\\/\\/" + Uuid + "@1.2.3.4:443?pbk=K\"}")]
    [InlineData("cfg vless:\\u002F\\u002F" + Uuid + "@1.2.3.4:443")]
    [InlineData("url=vless%3A%2F%2F" + Uuid + "%401.2.3.4%3A443")]
    [InlineData("b64 dmxlc3M6Ly8wYjNlNmQyYy0zMzMzLTRhMmItOWMzZC0xMjM0NTY3ODlhYmNAMS4yLjMuNDo0NDM=")]
    [InlineData("b64 dHJvamFuOi8vc2VjcmV0cGFzc0BleGFtcGxlLmNvbTo0NDM")]
    public void EscapedAndEncodedProxyLinksAreHidden(string line)
    {
        var scrubbed = LogSecrets.Scrub(line);

        Assert.Contains("<ссылка прокси скрыта>", scrubbed);
        Assert.DoesNotContain(Uuid, scrubbed);
        Assert.DoesNotContain("1.2.3.4", scrubbed);
        Assert.Equal(scrubbed, ProxyLogScrubber.Scrub(line));
    }

    [Theory]
    [InlineData("GET https:\\/\\/alice:p%40ss@panel.example\\/sub", "panel.example")]
    [InlineData("GET https%3A%2F%2Falice%3Ap4ss%40panel.example%2Fsub", "panel.example")]
    [InlineData("GET https://alice:p@ss:123@panel.example/sub", "panel.example")]
    public void EscapedHttpCredentialsAreHiddenButHostStays(string line, string host)
    {
        var scrubbed = LogSecrets.Scrub(line);

        Assert.DoesNotContain("alice", scrubbed);
        Assert.Contains("<учётка скрыта>", scrubbed);
        Assert.Contains(host, scrubbed);
    }

    [Theory]
    [InlineData("winws2: capture is started")]
    [InlineData("INFO[0004] [3280520913 3ms] inbound/mixed[in]: inbound connection to 192.168.1.120:8917")]
    [InlineData("[супервизор] DNS (авто): напрямую — Comss.one отвечает")]
    [InlineData("progress 6Ly8 Oi8v ovLw short tokens are not base64 links")]
    [InlineData("https://example.com/path?email=user@mail.example")]
    public void OrdinaryLinesStayUntouched(string line) =>
        Assert.Equal(line, LogSecrets.Scrub(line));

    [Fact]
    public void ScrubbersSurviveHundredKilobyteGarbage()
    {
        var garbage = new[]
        {
            new string('a', 120_000),
            "vless://" + new string('x', 120_000),
            string.Concat(Enumerable.Repeat("password=\"", 15_000)),
            string.Concat(Enumerable.Repeat("https://a:b", 12_000)),
            string.Concat(Enumerable.Repeat("%3A%2F%2F", 15_000)),
            string.Concat(Enumerable.Repeat("dmxlc3M6Ly8", 12_000)),
            string.Concat(Enumerable.Repeat("0b3e6d2c-3333-", 9_000)),
        };

        foreach (var text in garbage)
        {
            AssertFast(() => LogSecrets.Scrub(text), 1500, $"LogSecrets {text[..12]}…");
            AssertFast(() => ProxyLogScrubber.Scrub(text), 1500, $"ProxyLogScrubber {text[..12]}…");
            AssertFast(() => SupportReport.Redact(text, ["https://panel.example/sub/TOKEN"]), 2000, $"Redact {text[..12]}…");
            AssertFast(() => PanelError.SanitizeFallback(text), 1500, $"PanelError {text[..12]}…");
            AssertFast(() => KeyRing.Split(text), 1500, $"KeyRing {text[..12]}…");
        }
    }

    [Fact]
    public void PanelErrorFallbackHidesTokensAndUuids()
    {
        var text = PanelError.SanitizeFallback(
            $"bad body near \"password\": \"hunter2\" id {Uuid} at https:\\/\\/panel.example\\/sub\\/TOKEN Bearer abc.def");

        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain(Uuid, text);
        Assert.DoesNotContain("TOKEN", text);
        Assert.DoesNotContain("abc.def", text);
    }

    [Fact]
    public void MalformedConfigErrorsDoNotEchoSecrets()
    {
        var (_, xrayErrors) = XrayConfigParser.Parse($"{{\"outbounds\":[{{\"password\":\"hunter2\" \"id\":\"{Uuid}\"");
        var (_, yamlErrors) = MihomoConfigParser.Parse($"proxies:\n  - {{ name: a, password: hunter2, uuid: {Uuid}\n  bad: [");

        foreach (var error in xrayErrors.Concat(yamlErrors))
        {
            Assert.DoesNotContain("hunter2", error);
            Assert.DoesNotContain(Uuid, error);
        }
    }

    // =====================================================================
    // SupportReport: домены панелей (#63), DoH-пути, профиль, обрезка
    // =====================================================================

    [Fact]
    public void PanelHostsAreHiddenOnHostBoundariesOnly()
    {
        const string panel = "https://my-panel.vpnshop.example/api/sub/ABCDEF";
        var text = string.Join('\n',
            "chrome.exe my-panel.vpnshop.example:443 → VPN",
            "summary vpnshop.example 3",
            "sibling api.vpnshop.example:443",
            "keep my-panel.vpnshop.example.org and notvpnshop.example",
            "keep github.com raw.githubusercontent.com localhost",
            "full " + panel);

        var redacted = SupportReport.Redact(text, [panel, "https://raw.githubusercontent.com/u/r/main/sub.txt"]);

        Assert.DoesNotContain("my-panel.vpnshop.example:443", redacted);
        Assert.DoesNotContain("ABCDEF", redacted);
        Assert.DoesNotContain("summary vpnshop.example ", redacted);
        Assert.DoesNotContain("api.vpnshop.example", redacted);
        Assert.Contains("my-panel.vpnshop.example.org", redacted);
        Assert.Contains("notvpnshop.example", redacted);
        Assert.Contains("github.com", redacted);
        Assert.Contains("raw.githubusercontent.com", redacted);
        Assert.Contains("localhost", redacted);
    }

    [Fact]
    public void WatchJournalDoesNotLeakPanelHostButRulesStay()
    {
        const string book = "https://sub2.example.org/api/BOOKTOKEN";
        File.WriteAllText(Path.Combine(_root, "config", "subscriptions.json"),
            $"{{ \"Entries\": [ {{ \"Name\": \"вторая\", \"Url\": \"{book}\" }} ] }}");
        File.WriteAllText(Path.Combine(_root, "config", "rules.user.yaml"),
            "rules:\n  - match: domain\n    value: \"*.example.org\"\n    mode: proxy\n");

        var entry = WatchEntry.From(
            new ConnectionEvent
            {
                Timestamp = DateTimeOffset.Now,
                Protocol = ProtocolKind.Tcp,
                RemoteAddress = IPAddress.Parse("203.0.113.40"),
                RemotePort = 443,
                ExecutablePath = @"C:\NetZapret\NetZapret.exe",
                Hostname = "sub2.example.org",
            },
            new RuleDecision { Mode = RoutingMode.Direct, Reason = "default" });
        File.WriteAllLines(Path.Combine(_root, "runtime", "watch.log"), [entry.ToLine()]);

        // Свой DoH с личным путём — тоже секрет (dns.user.json).
        File.WriteAllText(Path.Combine(_root, "config", "dns.user.json"),
            """[{ "name": "Next", "address": "45.90.28.0", "dohName": "dns.nextdns.io", "dohPath": "/PrivProfile77" }]""");
        File.AppendAllText(Path.Combine(_root, "runtime", "supervisor.log"), "dns upstream https://dns.nextdns.io/PrivProfile77 failed\n");

        var result = SupportReport.Create("w3", root: _root);
        var text = ReadAll(result.Path);

        Assert.DoesNotContain("sub2.example.org", text);
        Assert.DoesNotContain("BOOKTOKEN", text);
        Assert.DoesNotContain("PrivProfile77", text);
        Assert.Contains("*.example.org", text);
        Assert.Contains("<панель подписки скрыта>", text);
    }

    [Fact]
    public void KnownSecretsCoverEscapedAndBase64Spellings()
    {
        const string sub = "https://panel.example.net/sub/Zx9TOKENqQ7?flag=1&x=2";
        File.WriteAllText(Path.Combine(_root, "config", "netzapret.json"), $"{{ \"SubscriptionUrl\": \"{sub}\" }}");

        var secrets = SupportReport.CollectKnownSecrets(_root);
        var text = string.Join('\n',
            "json " + sub.Replace("/", "\\/"),
            "pct " + Uri.EscapeDataString(sub),
            "b64 " + Convert.ToBase64String(Encoding.UTF8.GetBytes(sub)).TrimEnd('='),
            "u " + sub.Replace("&", "\\u0026"));

        var redacted = SupportReport.Redact(text, secrets);

        Assert.DoesNotContain("Zx9TOKEN", redacted);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(sub))[..20], redacted);
    }

    [Fact]
    public void ProfileIsHiddenWhenQuadEscapedOrColonEncoded()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(profile) || profile.Length < 3 || profile[1] != ':')
            return;

        var quad = profile.Replace("\\", "\\\\\\\\");
        var colon = "file:///" + profile[0] + "%3A/" + string.Join('/', profile[3..].Split('\\').Select(Uri.EscapeDataString));
        var redacted = SupportReport.Redact($"a {quad}\\\\\\\\x\nb {colon}/y", []);

        Assert.DoesNotContain(Path.GetFileName(profile), redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, redacted.Split("%USERPROFILE%").Length - 1);
    }

    [Fact]
    public void SetupApiTruncationHappensAfterRedaction()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(profile))
            return;

        var longLine = new string('z', 400) + " " + profile + "\\AppData\\wintun.inf " + new string('q', 200);
        var content = ">>>  [Device Install - wintun]\n" + longLine + "\n<<<  [Exit status: SUCCESS]\n";

        var result = SupportReport.ExtractWintunSetupApiSections(content, maxChars: 300);

        Assert.NotNull(result);
        Assert.DoesNotContain(Path.GetFileName(profile), result!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProblemNoticesScrubBeforeTrimming()
    {
        var state = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = DateTimeOffset.Now,
            Services =
            [
                new ServiceState
                {
                    Name = "sing-box",
                    Health = ServiceHealth.Faulted,
                    LastErrorCode = "NZ-SB-CONFIG",
                    LastError = $"decode config: vless://{Uuid}@203.0.113.9:443?pbk=KEY and password=hunter2",
                },
            ],
        };

        var notice = ProblemDetector.DetectFromState(state, supervisorAlive: true);

        Assert.NotNull(notice);
        Assert.DoesNotContain(Uuid, notice!.Body + notice.SuggestedDescription);
        Assert.DoesNotContain("hunter2", notice.Body + notice.SuggestedDescription);
    }

    [Fact]
    public void ChromeTemplateListsAreSanitizedEachItem()
    {
        var safe = NetworkSnapshot.SanitizeDohTemplate(
            "https://dns.nextdns.io/abc123{?dns} https://dns.google/dns-query");

        Assert.Equal("https://dns.nextdns.io/… https://dns.google/dns-query", safe);
    }

    // =====================================================================
    // WinwsService: @file при длинной командной строке (#65)
    // =====================================================================

    [Fact]
    public void LongWinwsCommandLineGoesThroughResponseFile()
    {
        var responsePath = Path.Combine(_root, "runtime", "winws2-launch.args");
        var args = new List<string> { "--wf-tcp-out=443", "--name=My Profile (v1) # x", @"--hostlist=C:\dir with spaces\list.txt", "--filter-tcp=\"q\"" };
        for (int i = 0; i < 2_000; i++)
            args.Add($"--hostlist-domains=site{i}.example.com");

        var service = new WinwsService(@"C:\nz\winws2.exe", args, _root) { ResponseFilePath = responsePath };
        var psi = service.BuildStartInfoForTest();

        Assert.Single(psi.ArgumentList);
        Assert.Equal("@" + Path.GetFullPath(responsePath), psi.ArgumentList[0]);

        var lines = File.ReadAllText(responsePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(args.Count, lines.Length);
        Assert.Equal("--wf-tcp-out=443", lines[0]);
        Assert.Equal("\"--name=My Profile (v1) # x\"", lines[1]);
        Assert.Equal("\"--hostlist=C:\\\\dir with spaces\\\\list.txt\"", lines[2]);
        Assert.Equal("\"--filter-tcp=\\\"q\\\"\"", lines[3]);

        var shortService = new WinwsService(@"C:\nz\winws2.exe", ["--wf-tcp-out=443", "--new"], _root) { ResponseFilePath = responsePath + ".2" };
        var shortPsi = shortService.BuildStartInfoForTest();
        Assert.Equal(2, shortPsi.ArgumentList.Count);
        Assert.False(File.Exists(responsePath + ".2"));
    }

    private static string ReadAll(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var text = new StringBuilder();

        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            text.AppendLine(reader.ReadToEnd());
        }

        return text.ToString();
    }
}

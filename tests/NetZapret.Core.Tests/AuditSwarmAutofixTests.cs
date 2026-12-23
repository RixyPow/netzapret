using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Core;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Регрессионные тесты аудита автоподбора и проверки блокировок:
/// обход системного прокси в <see cref="PageResources"/>, сохранение <see cref="ProbeOutcome.BotWall"/>
/// при повторном keep-alive GET, выбор разных подсетей <c>/24</c> и кэш DoH в <see cref="BlockCheck"/>,
/// служебное имя <c>relay.check</c> в <see cref="IntermediaryDns"/>, <see cref="PinPicker.SameSite"/>,
/// отсев запасных адресов с <c>BotWall</c> в <see cref="SiteFixer"/>, пропуск лишнего <c>FilterAsync</c>
/// в <see cref="VideoNodes"/>, защита <c>DropCacheQuicIp</c> в <see cref="YoutubeTuner"/> и
/// проверка HTTPS-потока при подборе пина сервиса в <see cref="DiscordTuneRun"/>.
/// </summary>
public sealed class AuditSwarmAutofixTests
{
    [Fact]
    public void PageResources_CreateSafeHandler_DisablesSystemProxy()
    {
        using var handler = PageResources.CreateSafeHandler(TimeSpan.FromSeconds(2));
        Assert.False(handler.UseProxy);
    }

    [Theory]
    [InlineData("www.ru", "www.ru")]
    [InlineData("WWW.RU", "WWW.RU")]
    [InlineData("www.example.com", "example.com")]
    [InlineData("WWW.Example.Org", "Example.Org")]
    [InlineData("example.com", "example.com")]
    public void PageResources_StripWww_PreservesTwoLabelWwwDomain(string input, string expected)
    {
        Assert.Equal(expected, PageResources.StripWww(input));
    }

    [Fact]
    public void BlockCheck_PickDistinctSubnets_KeepsFirstPrioritizesDistinctSubnetsAndCaps()
    {
        IPAddress[] pool =
        [
            IPAddress.Parse("104.21.16.1"),
            IPAddress.Parse("104.21.16.2"),
            IPAddress.Parse("104.21.16.1"), // дубликат
            IPAddress.Parse("104.21.16.3"),
            IPAddress.Parse("104.21.32.1"),
            IPAddress.Parse("172.67.1.1"),
            IPAddress.Parse("188.114.96.1"),
        ];

        var picked = BlockCheck.PickDistinctSubnets(pool, maxCount: 3);

        Assert.Equal(
            [IPAddress.Parse("104.21.16.1"), IPAddress.Parse("104.21.32.1"), IPAddress.Parse("172.67.1.1")],
            picked);
    }

    [Fact]
    public void BlockCheck_PickDistinctSubnets_FillsSameSubnetTailUpToCap()
    {
        // Покрывает случай updates.discord.com: 5 адресов в одном /24, из которых 1 закрыт.
        IPAddress[] pool =
        [
            IPAddress.Parse("162.159.136.232"),
            IPAddress.Parse("162.159.136.233"),
            IPAddress.Parse("162.159.136.234"),
            IPAddress.Parse("162.159.136.235"),
            IPAddress.Parse("162.159.136.236"),
        ];

        var picked = BlockCheck.PickDistinctSubnets(pool, maxCount: 5);

        Assert.Equal(pool, picked);
        Assert.Empty(BlockCheck.PickDistinctSubnets(pool, maxCount: 0));
        Assert.Empty(BlockCheck.PickDistinctSubnets([], maxCount: 3));
    }

    [Fact]
    public async Task BlockCheck_ProbeStream_RepeatGetOnBotWall_DoesNotClearBotWall()
    {
        var requests = new List<string>();
        var html = "<html><body>Проверка безопасности: подтвердите, что вы человек"
            + new string(' ', 20_000) + "</body></html>";
        var htmlBytes = Encoding.UTF8.GetBytes(html);

        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                for (int i = 0; i < 2; i++)
                {
                    requests.Add(await ReadRequestLineAsync(serverStream));
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {htmlBytes.Length}\r\nConnection: keep-alive\r\n\r\n");
                    await serverStream.WriteAsync(header);
                    await serverStream.WriteAsync(htmlBytes);
                }
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "captcha.example", [IPAddress.Loopback], "/",
                allowSameHostRedirect: true, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(250)));

        Assert.Equal(["GET / HTTP/1.1", "GET / HTTP/1.1"], requests);
        Assert.True(result.Data.Ok);
        Assert.True(result.Data.Received >= BlockCheck.FreezeProbeFloor);
        // Повторный GET той же капчи не доказывает доступность самого сайта — BotWall сохраняется.
        Assert.True(result.Data.BotWall);
    }

    [Fact]
    public async Task BlockCheck_ProbeStream_RealAssetOnBotWall_ClearsBotWall()
    {
        var requests = new List<string>();
        var html = "<html><head><script src=\"/_dfjs/b.js\"></script></head>"
            + "<body>Проверка безопасности: подтвердите, что вы человек"
            + new string(' ', 2_000) + "</body></html>";
        var htmlBytes = Encoding.UTF8.GetBytes(html);
        var assetBytes = new byte[38_000];
        Array.Fill(assetBytes, (byte)'j');

        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                requests.Add(await ReadRequestLineAsync(serverStream));
                await serverStream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {htmlBytes.Length}\r\nConnection: keep-alive\r\n\r\n"));
                await serverStream.WriteAsync(htmlBytes);

                requests.Add(await ReadRequestLineAsync(serverStream));
                await serverStream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {assetBytes.Length}\r\nConnection: keep-alive\r\n\r\n"));
                await serverStream.WriteAsync(assetBytes);
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "lolz.example", [IPAddress.Loopback], "/",
                allowSameHostRedirect: true, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(250)));

        Assert.Equal(["GET / HTTP/1.1", "GET /_dfjs/b.js HTTP/1.1"], requests);
        Assert.True(result.Data.Ok);
        Assert.True(result.Data.Received >= BlockCheck.FreezeProbeFloor);
        // Настоящий подресурс >= 36 КБ в том же соединении доказал проходимость пути — BotWall снят.
        Assert.False(result.Data.BotWall);
        Assert.Empty(result.Data.Assets);
    }

    [Fact]
    public async Task BlockCheck_ProbeStream_RepeatGetOnBotWall_StillCatchesFreeze()
    {
        var html = "<html><body>Checking your browser — Just a moment"
            + new string(' ', 20_000) + "</body></html>";
        var htmlBytes = Encoding.UTF8.GetBytes(html);

        var result = await RunOnLoopbackAsync(
            async serverStream =>
            {
                _ = await ReadRequestLineAsync(serverStream);
                await serverStream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {htmlBytes.Length}\r\nConnection: keep-alive\r\n\r\n"));
                await serverStream.WriteAsync(htmlBytes);

                // Повторный GET замирает — почерк ТСПУ-заморозки на ~24 КБ.
                _ = await ReadRequestLineAsync(serverStream);
                await Task.Delay(400);
            },
            clientStream => BlockCheck.ProbeStreamAsync(
                clientStream, "frozen-captcha.example", [IPAddress.Loopback], "/",
                allowSameHostRedirect: true, allowRepeatOnKeepAlive: true,
                CancellationToken.None, stallWindow: TimeSpan.FromMilliseconds(120)));

        Assert.False(result.Data.Ok);
        Assert.True(result.Data.Started);
        Assert.True(result.Data.Received >= 20_000);
    }

    [Fact]
    public async Task BlockCheck_Session_ResolveDohAsync_CachesNonEmptyAndEvictsEmptyOrFaulted()
    {
        var session = new BlockCheck.Session();
        int okCalls = 0;

        Task<IReadOnlySet<string>> ResolveOk(string host, CancellationToken ct)
        {
            Interlocked.Increment(ref okCalls);
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(["1.1.1.1"], StringComparer.Ordinal));
        }

        var first = await session.ResolveDohAsync("Example.COM.", ResolveOk, CancellationToken.None);
        var second = await session.ResolveDohAsync("example.com", ResolveOk, CancellationToken.None);
        Assert.Equal(1, okCalls);
        Assert.Contains("1.1.1.1", first);
        Assert.Same(first, second);

        // Пустой ответ вытесняется и не отравляет следующий запрос.
        int emptyCalls = 0;
        Task<IReadOnlySet<string>> ResolveEmptyThenOk(string host, CancellationToken ct)
        {
            int n = Interlocked.Increment(ref emptyCalls);
            IReadOnlySet<string> set = n == 1
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(["8.8.8.8"], StringComparer.Ordinal);
            return Task.FromResult(set);
        }

        Assert.Empty(await session.ResolveDohAsync("transient.example", ResolveEmptyThenOk, CancellationToken.None));
        var recovered = await session.ResolveDohAsync("transient.example", ResolveEmptyThenOk, CancellationToken.None);
        var cachedRecovered = await session.ResolveDohAsync("transient.example", ResolveEmptyThenOk, CancellationToken.None);
        Assert.Equal(2, emptyCalls);
        Assert.Contains("8.8.8.8", recovered);
        Assert.Same(recovered, cachedRecovered);

        // Исключение тоже вытесняется из кэша.
        int faultCalls = 0;
        Task<IReadOnlySet<string>> ResolveFaultThenOk(string host, CancellationToken ct)
        {
            if (Interlocked.Increment(ref faultCalls) == 1)
                return Task.FromException<IReadOnlySet<string>>(new InvalidOperationException("transient"));

            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(["9.9.9.9"], StringComparer.Ordinal));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.ResolveDohAsync("flaky.example", ResolveFaultThenOk, CancellationToken.None));
        var afterFault = await session.ResolveDohAsync("flaky.example", ResolveFaultThenOk, CancellationToken.None);
        Assert.Equal(2, faultCalls);
        Assert.Contains("9.9.9.9", afterFault);
    }

    [Fact]
    public async Task BlockCheck_CheckDirectOpensAsync_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => BlockCheck.CheckDirectOpensAsync("example.com", cts.Token));
    }

    [Fact]
    public void SiteFixer_SpareOpens_RejectsBotWallAndFailures_AcceptsOpensAndForbidden()
    {
        static TargetReport Make(BlockKind kind, bool botWall = false) => new()
        {
            Host = "example.com",
            Tcp = new ProbeOutcome { Ok = true },
            Tls = new ProbeOutcome { Ok = true },
            Http = new ProbeOutcome { Ok = false },
            Data = new ProbeOutcome { Ok = kind is BlockKind.None or BlockKind.Forbidden, BotWall = botWall },
            Kind = kind,
        };

        Assert.True(SiteFixer.SpareOpens(Make(BlockKind.None)));
        Assert.True(SiteFixer.SpareOpens(Make(BlockKind.Forbidden)));
        Assert.False(SiteFixer.SpareOpens(Make(BlockKind.None, botWall: true)));
        Assert.False(SiteFixer.SpareOpens(Make(BlockKind.Stall)));
        Assert.False(SiteFixer.SpareOpens(Make(BlockKind.GeoBlock)));
        Assert.False(SiteFixer.SpareOpens(Make(BlockKind.LongHello)));
        Assert.False(SiteFixer.SpareOpens(Make(BlockKind.TlsDpi)));
    }

    [Fact]
    public void IntermediaryDns_ReachProxies_IncludesRelayCheckAndFiltersStubs()
    {
        // Контрольные ИИ разошлись (нет пары >= 2 с одним IP), но служебный relay.check вернул рабочий прокси.
        var answers = new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.OrdinalIgnoreCase)
        {
            ["chatgpt.com"] = [IPAddress.Parse("185.4.64.180")],
            ["claude.ai"] = [IPAddress.Parse("104.18.1.1")],
        };

        IPAddress[] relayCheck =
        [
            IPAddress.Parse("185.4.64.180"),
            IPAddress.Parse("0.0.0.0"),
            IPAddress.Parse("127.0.0.1"),
            IPAddress.IPv6Loopback,
        ];

        var proxies = IntermediaryDns.ReachProxies(answers, relayCheck);

        Assert.Single(proxies);
        Assert.Contains("185.4.64.180", proxies);

        // При совпадении 2+ контрольных ИИ оба источника объединяются.
        answers["grok.com"] = [IPAddress.Parse("206.223.1.1")];
        answers["gemini.google.com"] = [IPAddress.Parse("206.223.1.1")];

        var combined = IntermediaryDns.ReachProxies(answers, relayCheck);
        Assert.Contains("185.4.64.180", combined);
        Assert.Contains("206.223.1.1", combined);
    }

    [Theory]
    [InlineData("example.com.", "www.example.com", true)]
    [InlineData("WWW.Example.Com.", "api.example.com.", true)]
    [InlineData(" example.com. ", "sub.example.com", true)]
    [InlineData("example.com.", "other.net.", false)]
    public void PinPicker_SameSite_IgnoresTrailingDotAndCase(string a, string b, bool expected)
    {
        Assert.Equal(expected, PinPicker.SameSite(a, b));
    }

    [Theory]
    [InlineData(null, 0, true)]
    [InlineData(null, 1, false)]
    [InlineData(25, 0, false)]
    [InlineData(25, 3, false)]
    public void VideoNodes_ShouldSkipFilterProbe_OnlyWhenPingNullAndTcpZero(int? pingMs, int tcpOk, bool expected)
    {
        Assert.Equal(expected, VideoNodes.ShouldSkipFilterProbe(pingMs, tcpOk));
    }

    [Fact]
    public void YoutubeTuner_Decide_SuppressesNewDropCacheQuicWhenForeignHostsOrShieldBlocksVideo()
    {
        static VideoNodesReport MakeReport(IReadOnlyList<string> foreignHosts) => new()
        {
            Desync = true,
            ForeignHosts = foreignHosts,
            CacheNode = new VideoNode
            {
                Host = "rr1---sn-isp-cache.googlevideo.com",
                Address = "95.165.10.20",
                Tries = 3,
                Tcp = 3,
                QuicTries = 3,
                Quic = 0,
                PingMs = 8,
            },
            Nodes =
            [
                new VideoNode { Host = "rr1---sn-4g5ednsd.googlevideo.com", Address = "74.125.1.1", Tries = 3, Tcp = 3, QuicTries = 3, Quic = 3, PingMs = 45, Filter = NodeFilter.Open },
                new VideoNode { Host = "rr1---sn-4g5e6ns7.googlevideo.com", Address = "74.125.1.2", Tries = 3, Tcp = 3, QuicTries = 3, Quic = 3, PingMs = 46, Filter = NodeFilter.Open },
                new VideoNode { Host = "rr1---sn-4g5lznes.googlevideo.com", Address = "74.125.1.3", Tries = 3, Tcp = 3, QuicTries = 3, Quic = 3, PingMs = 47, Filter = NodeFilter.Open },
                new VideoNode { Host = "rr1---sn-4g5lzned.googlevideo.com", Address = "74.125.1.4", Tries = 3, Tcp = 3, QuicTries = 3, Quic = 3, PingMs = 48, Filter = NodeFilter.Open },
            ],
        };

        // 1. Чужая запись hosts для googlevideo — новый DropCacheQuicIp не включаем.
        var withForeign = YoutubeTuner.Decide(
            MakeReport(["rr1---sn-isp-cache.googlevideo.com"]),
            YoutubeSymptoms.PopularStall,
            trials: null,
            new YoutubeTunerContext { RecipeOn = true });
        Assert.NotNull(withForeign.Tune);
        Assert.Null(withForeign.Tune!.DropCacheQuicIp);

        // 2. Щит выводит googlevideo мимо обхода — новый DropCacheQuicIp тоже не включаем.
        var withShield = YoutubeTuner.Decide(
            MakeReport([]),
            YoutubeSymptoms.PopularStall,
            trials: null,
            new YoutubeTunerContext
            {
                RecipeOn = true,
                ShieldBypassedDomains = ["googlevideo.com (правило «напрямую»)"],
            });
        Assert.NotNull(withShield.Tune);
        Assert.Null(withShield.Tune!.DropCacheQuicIp);

        // 3. Уже настроенный DropCacheQuicIp на этот же IP сохраняется.
        var preserved = YoutubeTuner.Decide(
            MakeReport(["rr1---sn-isp-cache.googlevideo.com"]),
            YoutubeSymptoms.PopularStall,
            trials: null,
            new YoutubeTunerContext
            {
                RecipeOn = true,
                CurrentTune = new YoutubeTune { DropCacheQuicIp = "95.165.10.20" },
            });
        Assert.Equal("95.165.10.20", preserved.Tune?.DropCacheQuicIp);

        // 4. Без помех hosts/щита и при симптоме PopularStall — DropCacheQuicIp предлагается.
        var clean = YoutubeTuner.Decide(
            MakeReport([]),
            YoutubeSymptoms.PopularStall,
            trials: null,
            new YoutubeTunerContext { RecipeOn = true });
        Assert.Equal("95.165.10.20", clean.Tune?.DropCacheQuicIp);
    }

    [Fact]
    public void DiscordTuneRun_SelectServicePinHttpTarget_MatchesHttpProbePathEvenWhenNotHttpStalled()
    {
        DiscordTargetResult[] failed =
        [
            new DiscordTargetResult
            {
                Kind = DiscordPartKind.Cdn,
                Label = "CDN",
                DnsHost = "cdn.discordapp.com",
                Sni = "cdn.discordapp.com",
                Port = 443,
                Address = "162.159.133.233",
                Tries = 3,
                TcpOk = 3,
                TlsOk = 0,
                HttpStalled = false,
                HttpProbePath = "/assets/app.js",
                HttpProbeRange = "bytes=0-36863",
            },
            new DiscordTargetResult
            {
                Kind = DiscordPartKind.Gateway,
                Label = "Шлюз",
                DnsHost = "gateway.discord.gg",
                Sni = "gateway.discord.gg",
                Port = 443,
                Address = "162.159.135.234",
                Tries = 3,
                TcpOk = 3,
                TlsOk = 0,
                HttpStalled = false,
                HttpProbePath = null,
            },
            new DiscordTargetResult
            {
                Kind = DiscordPartKind.Main,
                Label = "Главная",
                DnsHost = "discord.com",
                Sni = "discord.com",
                Port = 443,
                Address = "162.159.128.233",
                Tries = 3,
                TcpOk = 3,
                TlsOk = 3,
                HttpStalled = true,
                HttpProbePath = null,
            },
        ];

        var cdnTarget = DiscordTuneRun.SelectServicePinHttpTarget(failed, "cdn.discordapp.com");
        Assert.NotNull(cdnTarget);
        Assert.Equal("/assets/app.js", cdnTarget.HttpProbePath);
        Assert.Equal("bytes=0-36863", cdnTarget.HttpProbeRange);

        Assert.Null(DiscordTuneRun.SelectServicePinHttpTarget(failed, "gateway.discord.gg"));

        var mainTarget = DiscordTuneRun.SelectServicePinHttpTarget(failed, "discord.com");
        Assert.NotNull(mainTarget);
        Assert.True(mainTarget.HttpStalled);
    }

    [Fact]
    public void DiscordTuneRun_ShouldSkipCurrentRecipe_BlocksSkipWhenShadowedOrStateChanged()
    {
        var tune = new DiscordTune
        {
            IpFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare,
            MainRecipeId = "fake-fakedsplit",
            VoiceControlRecipeId = "fake-fakedsplit",
        };
        var cleanContext = new DiscordTunerContext();

        // Чистые условия: IP fallback уже выключен, помех нет, все оставшиеся группы на этом рецепте.
        Assert.True(DiscordTuneRun.ShouldSkipCurrentRecipe(
            "fake-fakedsplit", ["main"], tune, cleanContext, ipFallbackRestoredVoice: false));

        // Шаг 0 восстановил голос — состояние изменилось, рецепт нельзя пропускать.
        Assert.False(DiscordTuneRun.ShouldSkipCurrentRecipe(
            "fake-fakedsplit", ["main"], tune, cleanContext, ipFallbackRestoredVoice: true));

        // Щит, ручные подмены секций или чужие hosts могли перекрыть рецепт в живом замере.
        Assert.False(DiscordTuneRun.ShouldSkipCurrentRecipe(
            "fake-fakedsplit", ["main"], tune,
            cleanContext with { ShieldBypassedDomains = ["discord.com (правило «напрямую»)"] },
            ipFallbackRestoredVoice: false));
        Assert.False(DiscordTuneRun.ShouldSkipCurrentRecipe(
            "fake-fakedsplit", ["main"], tune,
            cleanContext with { PresetFakeSwaps = [new FakeSwap("Universal V14", "Discord", 0, "fake.bin")] },
            ipFallbackRestoredVoice: false));
        Assert.False(DiscordTuneRun.ShouldSkipCurrentRecipe(
            "fake-fakedsplit", ["main"], tune, cleanContext,
            ipFallbackRestoredVoice: false, hasForeignHosts: true));

        // Ручной рецепт голоса перекрывает именно группу voice (NZ-7CC682), но не main.
        var manualVoiceCtx = cleanContext with { VoiceControlManualRecipe = "custom-voice" };
        Assert.False(DiscordTuneRun.ShouldSkipCurrentRecipe(
            "fake-fakedsplit", ["voice"], tune, manualVoiceCtx, ipFallbackRestoredVoice: false));
        Assert.True(DiscordTuneRun.ShouldSkipCurrentRecipe(
            "fake-fakedsplit", ["main"], tune, manualVoiceCtx, ipFallbackRestoredVoice: false));

        // При включённом IP fallback пропуск запрещён (нужна детекция конфликта IP fallback).
        Assert.False(DiscordTuneRun.ShouldSkipCurrentRecipe(
            "fake-fakedsplit", ["main"],
            tune with { IpFallback = DiscordIpFallbackMode.Keep },
            cleanContext, ipFallbackRestoredVoice: false));

        // Если хотя бы одна оставшаяся группа на другом рецепте — не пропускаем.
        Assert.False(DiscordTuneRun.ShouldSkipCurrentRecipe(
            "fake-fakedsplit", ["main", "images"], tune, cleanContext, ipFallbackRestoredVoice: false));
    }

    [Fact]
    public async Task IntermediaryDns_RouteCacheKeyAndEviction_HandlesOwnEditsAndSkipsDeadCachedIp()
    {
        var baseServer = new Intermediary(
            "My Relay", "audit-own-relay", "dns.example.test", ["1.2.3.4", "5.6.7.8"],
            Path: "/dns-query", Own: true);
        var changedHost = baseServer with { DohName = "dns2.example.test" };
        var changedPath = baseServer with { Path = "/custom" };
        var changedFallback = baseServer with { Fallback = ["9.9.9.9"] };

        var k0 = IntermediaryDns.RouteCacheKey(baseServer, nic: 12);
        Assert.NotEqual(k0, IntermediaryDns.RouteCacheKey(changedHost, nic: 12));
        Assert.NotEqual(k0, IntermediaryDns.RouteCacheKey(changedPath, nic: 12));
        Assert.NotEqual(k0, IntermediaryDns.RouteCacheKey(changedFallback, nic: 12));
        Assert.NotEqual(k0, IntermediaryDns.RouteCacheKey(baseServer, nic: 99));

        IntermediaryDns.ClearRouteCache();
        try
        {
            // 1. Первичный поиск кэширует 1.2.3.4.
            int resolveCalls = 0;
            var probed = new List<string>();
            var r1 = await IntermediaryDns.RouteCoreAsync(
                baseServer,
                nic: 12,
                ct =>
                {
                    resolveCalls++;
                    return Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("1.2.3.4")]);
                },
                (addr, _, _) =>
                {
                    probed.Add(addr);
                    return Task.FromResult(addr == "1.2.3.4");
                },
                CancellationToken.None);
            Assert.Equal("1.2.3.4", r1);
            Assert.Equal(1, resolveCalls);
            Assert.Equal(["1.2.3.4"], probed);

            // 2. Попадание в кэш не дёргает resolveNamed.
            probed.Clear();
            var r2 = await IntermediaryDns.RouteCoreAsync(
                baseServer,
                nic: 12,
                _ =>
                {
                    resolveCalls++;
                    return Task.FromResult<IReadOnlyList<IPAddress>>([]);
                },
                (addr, _, _) =>
                {
                    probed.Add(addr);
                    return Task.FromResult(addr == "1.2.3.4");
                },
                CancellationToken.None);
            Assert.Equal("1.2.3.4", r2);
            Assert.Equal(1, resolveCalls);
            Assert.Equal(["1.2.3.4"], probed);

            // 3. Кэшированный 1.2.3.4 умер: проверяется 1 раз, вытесняется и НЕ повторяется в цикле.
            probed.Clear();
            var r3 = await IntermediaryDns.RouteCoreAsync(
                baseServer,
                nic: 12,
                _ =>
                {
                    resolveCalls++;
                    return Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("1.2.3.4")]);
                },
                (addr, _, _) =>
                {
                    probed.Add(addr);
                    return Task.FromResult(addr == "5.6.7.8");
                },
                CancellationToken.None);
            Assert.Equal("5.6.7.8", r3);
            Assert.Equal(2, resolveCalls);
            Assert.Equal(["1.2.3.4", "5.6.7.8"], probed);

            // 4. После правки Fallback у своего посредника с тем же Key старый кэш (5.6.7.8) не используется.
            probed.Clear();
            var r4 = await IntermediaryDns.RouteCoreAsync(
                changedFallback,
                nic: 12,
                _ => Task.FromResult<IReadOnlyList<IPAddress>>([]),
                (addr, _, _) =>
                {
                    probed.Add(addr);
                    return Task.FromResult(addr == "9.9.9.9");
                },
                CancellationToken.None);
            Assert.Equal("9.9.9.9", r4);
            Assert.Equal(["9.9.9.9"], probed);
        }
        finally
        {
            IntermediaryDns.ClearRouteCache();
        }
    }

    private static async Task<BlockCheck.StreamProbeResult> RunOnLoopbackAsync(
        Func<NetworkStream, Task> serverHandler,
        Func<NetworkStream, Task<BlockCheck.StreamProbeResult>> clientAction)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync();
            using var stream = accepted.GetStream();
            try
            {
                await serverHandler(stream);
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        });

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var clientStream = client.GetStream();

        var result = await clientAction(clientStream);
        client.Close();
        await serverTask;
        return result;
    }

    private static async Task<string> ReadRequestLineAsync(NetworkStream stream)
    {
        var sb = new StringBuilder();
        var buf = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(buf);
            if (n <= 0)
                break;

            sb.Append((char)buf[0]);
            if (sb.Length >= 4 && sb[^4] == '\r' && sb[^3] == '\n' && sb[^2] == '\r' && sb[^1] == '\n')
                break;
        }

        var raw = sb.ToString();
        int cr = raw.IndexOf('\r');
        return cr >= 0 ? raw[..cr] : raw;
    }
}

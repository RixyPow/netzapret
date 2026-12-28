using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Покрывает все 10 улучшений Блока А (A1–A10): троттлинг после 16 КБ, порог поздней заморозки 40 КБ,
/// пробу малого окна nz_first2, переупорядочивание рецептов при дошедшей подделке / syndata,
/// различение QUIC по имени против узла без QUIC, допроверку запасных IP при TlsByAddress,
/// DPI-редирект на порту 80 и свидетелей сети (captive portal / российские сайты),
/// спокойный почерк недоверенного сертификата, поиск соседа в /24 и парное A/B-сравнение.
/// </summary>
public sealed class BlockAImprovementsTests
{
    private static TargetReport MakeReport(
        string host,
        BlockKind kind,
        ProbeOutcome? tcp = null,
        ProbeOutcome? tls = null,
        ProbeOutcome? http = null,
        ProbeOutcome? data = null,
        string? answered = null,
        IReadOnlyList<string>? addresses = null,
        bool tunnelled = false) =>
        new()
        {
            Host = host,
            Tcp = tcp ?? new ProbeOutcome { Ok = kind is not (BlockKind.Full or BlockKind.HttpsPort or BlockKind.Dns or BlockKind.Sinkhole or BlockKind.NoAddress) },
            Tls = tls ?? new ProbeOutcome { Ok = kind is BlockKind.None or BlockKind.Stall or BlockKind.Throttled or BlockKind.GeoBlock or BlockKind.Forbidden },
            Http = http ?? new ProbeOutcome { Ok = kind == BlockKind.HttpsPort },
            Data = data ?? new ProbeOutcome { Ok = kind is BlockKind.None or BlockKind.Throttled or BlockKind.GeoBlock or BlockKind.Forbidden, Started = true },
            Kind = kind,
            Answered = answered,
            Addresses = addresses ?? (answered is not null ? [answered] : []),
            Tunnelled = tunnelled,
        };

    // ── A1: Троттлинг после 16 КБ ─────────────────────────────────────────

    [Fact]
    public void A1_EvaluateTailThrottle_DetectsSlowTrickleAndAvoidsFalsePositives()
    {
        // Медленное цежение 16 КБ после порога 16 КБ за 3 с (5,3 КБ/с, 6 чтений) — троттлинг.
        var (throttled, kbps) = BlockCheck.EvaluateTailThrottle(
            totalBytes: 32 * 1024,
            bytesAtThreshold: 16 * 1024,
            tailElapsed: TimeSpan.FromSeconds(3),
            tailReads: 6);
        Assert.True(throttled);
        Assert.NotNull(kbps);
        Assert.InRange(kbps!.Value, 5.0, 5.6);

        // Быстрый хвост (100 КБ/с) — не троттлинг.
        var (fast, _) = BlockCheck.EvaluateTailThrottle(
            totalBytes: 216 * 1024,
            bytesAtThreshold: 16 * 1024,
            tailElapsed: TimeSpan.FromSeconds(2),
            tailReads: 12);
        Assert.False(fast);

        // Маленькая страница (< 24 КБ всего, короткий хвост) — не троттлинг.
        var (small, _) = BlockCheck.EvaluateTailThrottle(
            totalBytes: 20 * 1024,
            bytesAtThreshold: 16 * 1024,
            tailElapsed: TimeSpan.FromSeconds(2.5),
            tailReads: 4);
        Assert.False(small);

        // Одиночная пауза генерации на сервере (tailReads < 3) — не троттлинг.
        var (singleFlush, _) = BlockCheck.EvaluateTailThrottle(
            totalBytes: 40 * 1024,
            bytesAtThreshold: 16 * 1024,
            tailElapsed: TimeSpan.FromSeconds(3),
            tailReads: 1);
        Assert.False(singleFlush);

        // Слишком короткое окно хвоста (< 2 с) — не троттлинг.
        var (brief, _) = BlockCheck.EvaluateTailThrottle(
            totalBytes: 32 * 1024,
            bytesAtThreshold: 16 * 1024,
            tailElapsed: TimeSpan.FromSeconds(1.2),
            tailReads: 4);
        Assert.False(brief);
    }

    [Fact]
    public async Task A1_ProbeStream_DetectsLoopbackThrottlingAndRoutesToWhiteNameOrder()
    {
        var firstBurst = new byte[17 * 1024];
        Array.Fill(firstBurst, (byte)'a');
        var trickleChunk = new byte[3 * 1024];
        Array.Fill(trickleChunk, (byte)'b');
        int bodyLen = firstBurst.Length + trickleChunk.Length * 4;

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync();
            using var s = accepted.GetStream();
            var buf = new byte[1024];
            _ = await s.ReadAsync(buf);

            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {bodyLen}\r\nConnection: close\r\n\r\n");
            await s.WriteAsync(headers);
            await s.WriteAsync(firstBurst);
            await s.FlushAsync();

            // 4 порции по 3 КБ с паузой 560 мс (~2,24 с, ~5,3 КБ/с — ниже 24 КБ/с, но быстрее StallWindow 3 с).
            for (int i = 0; i < 4; i++)
            {
                await Task.Delay(560);
                await s.WriteAsync(trickleChunk);
                await s.FlushAsync();
            }
        });

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var streamResult = await BlockCheck.ProbeStreamAsync(
            client.GetStream(), "throttled.example", [IPAddress.Loopback], "/",
            allowSameHostRedirect: false, allowRepeatOnKeepAlive: false,
            CancellationToken.None, stallWindow: TimeSpan.FromSeconds(3));
        await serverTask;

        Assert.True(streamResult.Data.Ok);
        Assert.True(streamResult.Data.Throttled);
        Assert.NotNull(streamResult.Data.TailKbps);
        Assert.True(streamResult.Data.TailKbps < 24.0);

        var directKind = BlockCheck.Classify(
            new ProbeOutcome { Ok = true }, new ProbeOutcome { Ok = true },
            new ProbeOutcome { Ok = false }, streamResult.Data, throughTunnel: false);
        Assert.Equal(BlockKind.Throttled, directKind);

        // Через туннель медленная скорость сервера подписки не объявляется троттлингом ТСПУ.
        var tunnelKind = BlockCheck.Classify(
            new ProbeOutcome { Ok = true }, new ProbeOutcome { Ok = true },
            new ProbeOutcome { Ok = false }, streamResult.Data, throughTunnel: true);
        Assert.Equal(BlockKind.None, tunnelKind);

        var report = MakeReport("throttled.example", BlockKind.Throttled, data: streamResult.Data);
        Assert.Equal(Reach.Limited, report.Reach);
        Assert.True(report.Actionable);
        Assert.True(DnsRouteProbe.CanTryDesyncOn(report));

        var dataStage = ProbeChain.Of(report).Single(s => s.Name == "Данные");
        Assert.Equal(StageTone.Warn, dataStage.Tone);
        Assert.Contains("КБ/с", dataStage.Short);

        var sig = Assert.Single(Signatures.Find([report]), f => f.Signature == Signatures.Throttled);
        Assert.Equal(["throttled.example"], sig.Hosts);

        var plan = RoutePlan.For(report, RoutingMode.Desync, desync: true, tunnel: true);
        var recipesStep = Assert.Single(plan.Steps, s => s.Kind == RouteTry.Recipes);
        Assert.Equal(RoutePlan.WhiteNameOrder, recipesStep.Recipes);
    }

    // ── A2: Потолок поздней заморозки 40 КБ и порог догрузки 48 КБ ────────

    [Fact]
    public void A2_LateFreezeCeilingIs40KbAndProbeFloorIs48Kb()
    {
        Assert.Equal(40_960, Signatures.LateFreezeTo);
        Assert.Equal(48 * 1024, BlockCheck.FreezeProbeFloor);
        Assert.Contains("40", Signatures.LateFreeze.Title);

        var found = Signatures.Find(
        [
            MakeReport("cut36k.example", BlockKind.Stall, data: new ProbeOutcome { Ok = false, Started = true, Received = 36_864 }),
            MakeReport("cut40k.example", BlockKind.Stall, data: new ProbeOutcome { Ok = false, Started = true, Received = 40_960 }),
            MakeReport("slow45k.example", BlockKind.Stall, data: new ProbeOutcome { Ok = false, Started = true, Received = 45_000 }),
        ]);

        var late = Assert.Single(found, f => f.Signature == Signatures.LateFreeze);
        Assert.Equal(["cut36k.example", "cut40k.example"], late.Hosts);
    }

    // ── A3: Малое окно nz_first2 против жёсткого бана IP ──────────────────

    [Fact]
    public void A3_SmallWindowProbeLine_AndRoutePlanPlacement()
    {
        var preset = new ZapretPreset
        {
            Name = "Test",
            FilePath = "test.txt",
            GlobalArguments = ["--wf-tcp-out=80,443", "--lua-init=@lua/zapret-lib.lua"],
            Sections = [],
        };

        var line = WinwsCommandLine.SmallWindowProbeLine(preset, IPAddress.Parse("173.194.164.241"));
        Assert.NotNull(line);
        Assert.Contains(YoutubeAddon.LuaInit, line!);
        Assert.Contains("--filter-tcp=443", line);
        Assert.Contains("--ipset-ip=173.194.164.241", line);
        Assert.Contains("--lua-desync=nz_first2:syn:always", line);
        Assert.Contains("--lua-desync=nz_first2", line);
        Assert.Contains(line, a => a.StartsWith("--wf-raw-filter=", StringComparison.Ordinal) && a.Contains(ProbePorts.Packets, StringComparison.Ordinal));

        var tlsByIp = MakeReport("video.example", BlockKind.TlsByAddress, answered: "173.194.164.241");
        var plan = RoutePlan.For(tlsByIp, RoutingMode.Desync, desync: true, tunnel: true, dns: true, subnetNeighbour: true, smallWindow: true);
        Assert.Equal(RouteTry.SmallWindow, plan.Steps[0].Kind);
        Assert.Contains(plan.Steps, s => s.Kind == RouteTry.SubnetNeighbour);

        // Для Full (TCP не встаёт вообще) малое окно бессмысленно и в план не ставится.
        var fullBlock = MakeReport("dead.example", BlockKind.Full, answered: "173.194.164.241");
        var fullPlan = RoutePlan.For(fullBlock, RoutingMode.Desync, desync: true, tunnel: true, dns: true, smallWindow: true);
        Assert.DoesNotContain(fullPlan.Steps, s => s.Kind == RouteTry.SmallWindow);
    }

    // ── A4: Переупорядочивание рецептов при дошедшей подделке и syndata ───

    [Fact]
    public void A4_FakeReachedServer_AndSyndataBrokeTcp_AndPlainPrioritization()
    {
        var fakeRecipe = RecipeCatalog.Find("hostfakesplit")!;
        var plainRecipe = RecipeCatalog.Find("multidisorder")!;
        var syndataRecipe = RecipeCatalog.Find("syndata")!;

        Assert.True(fakeRecipe.Fakes);
        Assert.False(plainRecipe.Fakes);

        var silentBaseline = MakeReport("site.example", BlockKind.TlsDpi,
            tcp: new ProbeOutcome { Ok = true },
            tls: new ProbeOutcome { Ok = false, Reset = false, Elapsed = TimeSpan.FromSeconds(4) });

        // TLS Alert от сервера (Unsupported) при фейковом рецепте → подделка дошла до сервера.
        var alertTrial = MakeReport("site.example", BlockKind.Handshake,
            tcp: new ProbeOutcome { Ok = true },
            tls: new ProbeOutcome { Ok = false, Unsupported = true, Elapsed = TimeSpan.FromMilliseconds(90) });
        Assert.True(SiteFixer.FakeLikelyReachedServer(fakeRecipe, alertTrial, silentBaseline));
        Assert.False(SiteFixer.FakeLikelyReachedServer(plainRecipe, alertTrial, silentBaseline));

        // Быстрый RST (< 500 мс) там, где базово была тишина → подделка дошла до сервера.
        var fastRstTrial = MakeReport("site.example", BlockKind.TlsDpi,
            tcp: new ProbeOutcome { Ok = true },
            tls: new ProbeOutcome { Ok = false, Reset = true, Elapsed = TimeSpan.FromMilliseconds(120) });
        Assert.True(SiteFixer.FakeLikelyReachedServer(fakeRecipe, fastRstTrial, silentBaseline));

        // Медленный таймаут — не признак дошедшей подделки.
        var slowTimeout = MakeReport("site.example", BlockKind.TlsDpi,
            tcp: new ProbeOutcome { Ok = true },
            tls: new ProbeOutcome { Ok = false, Reset = false, Elapsed = TimeSpan.FromSeconds(4) });
        Assert.False(SiteFixer.FakeLikelyReachedServer(fakeRecipe, slowTimeout, silentBaseline));

        // syndata сломала SYN на живом IP.
        var brokenTcpTrial = MakeReport("site.example", BlockKind.Full,
            tcp: new ProbeOutcome { Ok = false, Elapsed = TimeSpan.FromSeconds(4) });
        Assert.True(SiteFixer.SyndataBrokeTcp(syndataRecipe, brokenTcpTrial, silentBaseline));
        Assert.False(SiteFixer.SyndataBrokeTcp(fakeRecipe, brokenTcpTrial, silentBaseline));

        // В WhiteNameOrder после seqovl-4pda идут 9 рецептов с подделками, а чистые разрезы (multidisorder, tls-multisplit-sni) в хвосте:
        // после PrioritizePlainRecipes(queue, 2) они мгновенно поднимаются на позиции 2 и 3.
        var queue = SiteFixer.SelectRecipesToTry(RoutePlan.WhiteNameOrder, null, budget: int.MaxValue).ToList();
        Assert.True(queue[1].Fakes);
        Assert.True(queue[2].Fakes);
        Assert.True(SiteFixer.PrioritizePlainRecipes(queue, 2));
        Assert.False(queue[2].Fakes);
        Assert.Equal("multidisorder", queue[2].Id);
        Assert.False(queue[3].Fakes);
        Assert.Equal("tls-multisplit-sni", queue[3].Id);
    }

    // ── A5: Различение QUIC по SNI и узла без QUIC ────────────────────────

    [Fact]
    public void A5_QuicBlockedByName_DistinguishesSniBlockFromNoQuicNode()
    {
        var quicFail = new ProbeOutcome { Ok = false, Detail = "QUIC молчит 4 с" };

        var sniBlocked = MakeReport("youtube.com", BlockKind.None, answered: "142.250.74.46") with
        {
            Quic = quicFail,
            QuicBlockedByName = true,
        };
        var noQuicNode = MakeReport("site.example", BlockKind.None, answered: "93.184.216.34") with
        {
            Quic = quicFail,
            QuicBlockedByName = false,
        };

        Assert.Equal("QUIC молчит", sniBlocked.Brief());
        Assert.Equal("нет QUIC на узле", noQuicNode.Brief());

        Assert.Equal("по имени", ProbeChain.Of(sniBlocked).Single(s => s.Name == "QUIC").Short);
        Assert.Equal("нет на узле", ProbeChain.Of(noQuicNode).Single(s => s.Name == "QUIC").Short);

        var sig = Assert.Single(Signatures.Find([sniBlocked, noQuicNode]), f => f.Signature == Signatures.QuicSilent);
        Assert.DoesNotContain("не поможет", sig.Lines[0]);
        Assert.Contains("не поможет", sig.Lines[1]);

        var planNoQuic = RoutePlan.For(noQuicNode, RoutingMode.Desync, desync: true, tunnel: true);
        Assert.Contains("не поможет", planNoQuic.Advice);
    }

    // ── A6: Проверка чужих SNI на запасных DNS IP при TlsByAddress ────────

    [Fact]
    public async Task A6_RefineNamesWithAlternates_UpgradesWhenSecondIpIsSniBlocked()
    {
        var ip1 = IPAddress.Parse("142.250.1.1");
        var ip2 = IPAddress.Parse("142.250.2.2");

        var initial = MakeReport("youtubei.googleapis.com", BlockKind.TlsDpi, answered: ip1.ToString(),
            addresses: [ip1.ToString(), ip2.ToString()]);

        var refined = await BlockCheck.RefineNamesWithAlternatesAsync(
            initial,
            ip1,
            [ip2],
            ip => Task.FromResult(ip.Equals(ip1)
                ? (BlockKind.TlsByAddress, "ни с example.com, ни с 4pda.to адрес не отвечает")
                : (BlockKind.TlsDpi, "с чужим именем example.com тот же адрес отвечает")),
            _ => Task.FromResult(false),
            CancellationToken.None);

        Assert.Equal(BlockKind.TlsDpi, refined.Kind);
        Assert.Equal(ip2.ToString(), refined.Answered);
        Assert.Contains(ip1.ToString(), refined.TlsFailedAddresses);
        Assert.Contains(ip2.ToString(), refined.Tls.Detail);

        // Если и второй IP заблокирован по адресу — остаётся TlsByAddress.
        var stillIpBlocked = await BlockCheck.RefineNamesWithAlternatesAsync(
            initial,
            ip1,
            [ip2],
            _ => Task.FromResult((BlockKind.TlsByAddress, "режут адрес")),
            _ => Task.FromResult(false),
            CancellationToken.None);

        Assert.Equal(BlockKind.TlsByAddress, stillIpBlocked.Kind);
        Assert.Equal(ip1.ToString(), stillIpBlocked.Answered);
    }

    // ── A7: DPI-редирект на порту 80 и свидетели сети (captive / outage) ──

    [Fact]
    public void A7_DetectForeignHttpRedirect_CatchesIspStubsAndSkipsLegitRedirects()
    {
        Assert.Equal("blocked.mgts.ru",
            BlockCheck.DetectForeignHttpRedirect("rutracker.org", 302, "http://blocked.mgts.ru/?url=rutracker.org"));
        Assert.Equal("warning.rt.ru",
            BlockCheck.DetectForeignHttpRedirect("discord.com", 302, "https://warning.rt.ru/block?id=123"));
        Assert.Equal("lk.isp.ru",
            BlockCheck.DetectForeignHttpRedirect("github.com", 307, "http://lk.isp.ru/pay"));

        // Легитимные переадресации на свой сайт или кросс-доменный https без слов заглушки не срабатывают.
        Assert.Null(BlockCheck.DetectForeignHttpRedirect("youtube.com", 301, "https://www.youtube.com/"));
        Assert.Null(BlockCheck.DetectForeignHttpRedirect("youtu.be", 301, "https://www.youtube.com/"));
        Assert.Null(BlockCheck.DetectForeignHttpRedirect("example.com", 302, "/login"));
        Assert.Null(BlockCheck.DetectForeignHttpRedirect("example.com", 200, "http://blocked.mgts.ru/"));

        var report = MakeReport("rutracker.org", BlockKind.HttpsPort,
            http: new ProbeOutcome { Ok = true, StatusCode = 302, HttpRedirectTarget = "blocked.mgts.ru", Detail = "HTTP/1.1 302 Found → заглушка blocked.mgts.ru" });

        var port80 = ProbeChain.Of(report).Single(s => s.Name == "Порт 80");
        Assert.Equal(StageTone.Bad, port80.Tone);
        Assert.Equal("редирект", port80.Short);

        var sig = Assert.Single(Signatures.Find([report]), f => f.Signature == Signatures.HttpDpiRedirect);
        Assert.Equal(["rutracker.org"], sig.Hosts);
    }

    [Fact]
    public void A7_NetworkWitness_CaptivePortalAndProviderOutage_AndDoctorSection()
    {
        var captive = NetworkWitness.EvaluateCaptiveResponse(
            "www.msftconnecttest.com", 302, "http://wifi.airport.ru/login", null);
        Assert.True(captive.Detected);
        Assert.Equal("wifi.airport.ru", captive.RedirectHost);

        var htmlStub = NetworkWitness.EvaluateCaptiveResponse(
            "www.msftconnecttest.com", 200, null, "<!DOCTYPE html><html><body>Оплатите интернет</body></html>",
            expectedBodyToken: "Microsoft Connect Test");
        Assert.True(htmlStub.Detected);

        var clean = NetworkWitness.EvaluateCaptiveResponse(
            "www.msftconnecttest.com", 200, null, "Microsoft Connect Test",
            expectedBodyToken: "Microsoft Connect Test");
        Assert.False(clean.Detected);

        var massReports = Enumerable.Range(0, 12)
            .Select(i => MakeReport($"site{i}.com", BlockKind.Full, addresses: [$"1.2.3.{i + 1}"]))
            .ToList();

        // 1. Captive portal перебивает массовый отказ.
        var captiveWitness = new NetworkWitnessReport(captive, [new WitnessProbe("ya.ru", false, TimeSpan.FromSeconds(3), "таймаут")]);
        var cpFinding = Assert.Single(Signatures.Find(massReports, witness: captiveWitness));
        Assert.Equal(Signatures.CaptivePortal, cpFinding.Signature);

        // 2. Все 3 российских свидетеля молчат → ProviderOutage вместо MassFailure.
        var outageWitness = new NetworkWitnessReport(
            clean,
            [
                new WitnessProbe("ya.ru", false, TimeSpan.FromSeconds(3), "таймаут"),
                new WitnessProbe("vk.com", false, TimeSpan.FromSeconds(3), "таймаут"),
                new WitnessProbe("dzen.ru", false, TimeSpan.FromSeconds(3), "таймаут"),
            ]);
        var outageFinding = Assert.Single(Signatures.Find(massReports, witness: outageWitness));
        Assert.Equal(Signatures.ProviderOutage, outageFinding.Signature);

        // 3. Российские свидетели живы → MassFailure с пояснением, что канал интернета работает.
        var aliveWitness = new NetworkWitnessReport(
            clean,
            [
                new WitnessProbe("ya.ru", true, TimeSpan.FromMilliseconds(40), "ок"),
                new WitnessProbe("vk.com", true, TimeSpan.FromMilliseconds(50), "ок"),
                new WitnessProbe("dzen.ru", true, TimeSpan.FromMilliseconds(60), "ок"),
            ]);
        var massFinding = Assert.Single(Signatures.Find(massReports, witness: aliveWitness));
        Assert.Equal(Signatures.MassFailure, massFinding.Signature);
        Assert.Contains(massFinding.Lines, l => l.Contains("российские свидетели отвечают", StringComparison.OrdinalIgnoreCase));

        // Doctor.NetworkFromWitness отражает все три состояния.
        Assert.Contains(Doctor.NetworkFromWitness(captiveWitness).Lines, l => l.Level == DoctorLevel.Bad && l.Text.Contains("captive portal", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(Doctor.NetworkFromWitness(outageWitness).Lines, l => l.Level == DoctorLevel.Bad && l.Text.Contains("канал провайдера", StringComparison.OrdinalIgnoreCase));
        Assert.All(Doctor.NetworkFromWitness(aliveWitness).Lines, l => Assert.Equal(DoctorLevel.Ok, l.Level));
    }

    // ── A8: Спокойный почерк недоверенного / просроченного сертификата ────

    [Fact]
    public void A8_CertTrustInspection_AndCalmSignature()
    {
        using var rsa = RSA.Create(2048);

        var expiredReq = new CertificateRequest("CN=expired.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var expiredCert = expiredReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(-1));
        var (expIssue, expDetail) = DnsSpoof.InspectCertificateTrust(expiredCert, chain: null, SslPolicyErrors.RemoteCertificateChainErrors);
        Assert.Equal(CertTrustIssue.Expired, expIssue);
        Assert.Contains("истёк", expDetail);

        var validReq = new CertificateRequest("CN=selfsigned.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var selfSigned = validReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var (caIssue, caDetail) = DnsSpoof.InspectCertificateTrust(selfSigned, chain: null, SslPolicyErrors.RemoteCertificateChainErrors);
        Assert.Equal(CertTrustIssue.UntrustedCa, caIssue);
        Assert.Contains("самоподписанный", caDetail);

        // Чистый валидный без ошибок цепи — None.
        var (okIssue, okDetail) = DnsSpoof.InspectCertificateTrust(selfSigned, chain: null, SslPolicyErrors.None);
        Assert.Equal(CertTrustIssue.None, okIssue);
        Assert.Null(okDetail);

        // Спокойный почерк не ломает доступность сайта и подавляется при ForeignCertificate.
        var untrustedReport = MakeReport("gosuslugi.ru", BlockKind.None) with
        {
            CertIssue = CertTrustIssue.UntrustedCa,
            CertIssueDetail = "недоверенный издатель (Russian Trusted Root CA)",
        };
        Assert.True(untrustedReport.Opens);
        Assert.Equal(Reach.Open, untrustedReport.Reach);

        var spoofedReport = MakeReport("spoof.test", BlockKind.Dns) with
        {
            Spoof = new DnsSpoofResult { Verdict = DnsVerdict.ForeignCertificate, Detail = "чужой сертификат" },
            CertIssue = CertTrustIssue.UntrustedCa,
            CertIssueDetail = "недоверенный издатель",
        };

        var finding = Assert.Single(Signatures.Find([untrustedReport, spoofedReport]), f => f.Signature == Signatures.CertUntrusted);
        Assert.True(finding.Calm);
        Assert.Equal(["gosuslugi.ru"], finding.Hosts);
        Assert.Contains("Russian Trusted Root CA", finding.Lines[0]);
    }

    // ── A9: Поиск рабочего соседа в /24 по сертификату SAN ────────────────

    [Fact]
    public async Task A9_SubnetNeighbourProbe_GeneratesCandidatesAndPicksCleanCertMatch()
    {
        // Граница .1 не генерирует .0, пропускает skipIps.
        var edge = SubnetNeighbourProbe.GenerateCandidates(
            IPAddress.Parse("185.199.108.1"),
            skipIps: new HashSet<string> { "185.199.108.2" },
            radius: 3);
        Assert.Equal(["185.199.108.3", "185.199.108.4"], edge.Select(ip => ip.ToString()).ToList());

        // Частные, петля, fakeip и IPv6 не сканируются.
        Assert.Empty(SubnetNeighbourProbe.GenerateCandidates(IPAddress.Parse("192.168.1.10")));
        Assert.Empty(SubnetNeighbourProbe.GenerateCandidates(IPAddress.Parse("127.0.0.1")));
        Assert.Empty(SubnetNeighbourProbe.GenerateCandidates(IPAddress.Parse("198.18.0.5")));
        Assert.Empty(SubnetNeighbourProbe.GenerateCandidates(IPAddress.Parse("2001:db8::1")));

        // Быстрейший сосед (.11) отдаёт чужой сертификат (отвергается), второй (.9) открывается с чистым SAN (выбирается).
        var badIp = IPAddress.Parse("151.101.65.10");
        var outcome = await SubnetNeighbourProbe.ProbeWithAsync(
            "cdn.example",
            badIp,
            skipIps: null,
            tcpConnectAsync: (ip, _) => Task.FromResult(ip.ToString() switch
            {
                "151.101.65.11" => (true, TimeSpan.FromMilliseconds(20)),
                "151.101.65.9" => (true, TimeSpan.FromMilliseconds(45)),
                _ => (false, TimeSpan.FromMilliseconds(600)),
            }),
            verifyHostAsync: (host, ip, _) => Task.FromResult(ip.ToString() == "151.101.65.11"
                ? MakeReport(host, BlockKind.Dns, answered: ip.ToString()) with
                {
                    Spoof = new DnsSpoofResult { Verdict = DnsVerdict.ForeignCertificate, Detail = "чужой cert" },
                }
                : MakeReport(host, BlockKind.None, answered: ip.ToString()) with
                {
                    Spoof = DnsSpoofResult.Clean,
                }),
            CancellationToken.None,
            radius: 4);

        Assert.NotNull(outcome.Match);
        Assert.Equal("151.101.65.9", outcome.Match!.Address.ToString());
        Assert.Equal(2, outcome.TcpAlive);
        Assert.Equal(2, outcome.VerifiedCandidates);

        // RoutePlan ставит SubnetNeighbour только для не-Cloudflare адресов.
        var nonCfPlan = RoutePlan.For(
            MakeReport("cdn.example", BlockKind.Full), RoutingMode.Desync, desync: true, tunnel: true,
            cloudflare: false, dns: true, subnetNeighbour: true);
        Assert.Contains(nonCfPlan.Steps, s => s.Kind == RouteTry.SubnetNeighbour);

        var cfPlan = RoutePlan.For(
            MakeReport("cf.example", BlockKind.Full), RoutingMode.Desync, desync: true, tunnel: true,
            cloudflare: true, dns: true, subnetNeighbour: true);
        Assert.DoesNotContain(cfPlan.Steps, s => s.Kind == RouteTry.SubnetNeighbour);
        Assert.Contains(cfPlan.Steps, s => s.Kind == RouteTry.CloudflareSpare);
    }

    // ── A10: Парное A/B-сравнение BlockCheckDiff.CompareAb ────────────────

    [Fact]
    public void A10_BlockCheckDiff_CompareAb_SummarizesOpenedBrokenAndStillClosed()
    {
        var without = new[]
        {
            MakeReport("youtube.com", BlockKind.TlsDpi, answered: "142.250.74.46"),
            MakeReport("good.ru", BlockKind.None, answered: "77.88.55.242"),
            MakeReport("broken-by-desync.example", BlockKind.None, answered: "162.159.128.10"),
            MakeReport("ipban.example", BlockKind.TlsByAddress, answered: "104.26.1.1"),
            MakeReport("zone-marker.net", BlockKind.NoAddress),
        };

        var with = new[]
        {
            MakeReport("youtube.com", BlockKind.None, answered: "142.250.74.46"),
            MakeReport("good.ru", BlockKind.None, answered: "77.88.55.242"),
            MakeReport("broken-by-desync.example", BlockKind.HttpsPort, answered: "162.159.128.10"),
            MakeReport("ipban.example", BlockKind.TlsByAddress, answered: "104.26.1.1"),
            MakeReport("zone-marker.net", BlockKind.NoAddress),
        };

        var ab = BlockCheckDiff.CompareAb(without, with);

        Assert.Equal(4, ab.Total);
        Assert.Equal(2, ab.ClosedWithoutBypass);
        Assert.Single(ab.OpenedByBypass);
        Assert.Contains("youtube.com", ab.OpenedByBypass[0]);
        Assert.Single(ab.BrokenByBypass);
        Assert.Contains("broken-by-desync.example", ab.BrokenByBypass[0]);
        Assert.Single(ab.StillClosed);
        Assert.Contains("ipban.example", ab.StillClosed[0]);
        Assert.Single(ab.OpenBoth);
        Assert.Equal("good.ru", ab.OpenBoth[0]);

        var text = ab.Describe();
        Assert.Contains("без обхода закрыто 2", text);
        Assert.Contains("с обходом открылось 1", text);
        Assert.Contains("сломалось обходом 1", text);
        Assert.Contains("осталось закрыто 1", text);
    }
}

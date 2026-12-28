using System.Text;
using NetZapret.Core;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Проверка улучшений автонастроек YouTube и Discord на базе блока А (28–29.12):
/// 48 КБ порог заморозки, троттлинг после 16 КБ, защита от 5xx, captive portal (NetworkWitness),
/// контрольный QUIC (example.com), сверка с честным DoH, переупорядочивание рецептов при дошедшей подделке / заморозке
/// и малое окно nz_first2 для www.youtube.com / yt3.ggpht.com.
/// </summary>
public sealed class TuneBlockAImprovementsTests
{
    private sealed class ThrottledHttpStream : Stream
    {
        private readonly byte[][] _chunks;
        private readonly int[] _delaysMs;
        private int _index;
        private int _offset;

        public ThrottledHttpStream(byte[][] chunks, int[] delaysMs)
        {
            _chunks = chunks;
            _delaysMs = delaysMs;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_index >= _chunks.Length)
                return 0;

            if (_offset == 0)
            {
                int delay = _delaysMs[_index];
                if (delay > 0)
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            var chunk = _chunks[_index];
            int take = Math.Min(buffer.Length, chunk.Length - _offset);
            chunk.AsMemory(_offset, take).CopyTo(buffer);
            _offset += take;
            if (_offset >= chunk.Length)
            {
                _index++;
                _offset = 0;
            }

            return take;
        }
    }

    [Fact]
    public void ProbeRangesAndThumbnailPathCover40KbFreezeFloor()
    {
        Assert.Equal("bytes=0-49151", DiscordNodes.CdnProbeRange);
        Assert.Equal("bytes=0-49151", DiscordNodes.UpdateDownloadRange);
        Assert.Equal(48 * 1024, DiscordNodes.TryParseRangeLength(DiscordNodes.CdnProbeRange));
        Assert.Equal("/vi/dQw4w9WgXcQ/maxresdefault.jpg", VideoNodes.ThumbnailsProbePath);
    }

    [Fact]
    public async Task ReadHttpResponseDetailed_DetectsTailThrottleAfter16Kb()
    {
        var headers = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 32768\r\n\r\n");
        var head16k = new byte[16 * 1024];
        var first = new byte[headers.Length + head16k.Length];
        Buffer.BlockCopy(headers, 0, first, 0, headers.Length);
        Buffer.BlockCopy(head16k, 0, first, headers.Length, head16k.Length);

        // После первых 16 КБ приходит 4 чанка по 4 КБ с паузами по 650 мс (~6 КБ/с < 24 КБ/с, 2,6 с >= 2 с).
        var tailChunk = new byte[4 * 1024];
        using var stream = new ThrottledHttpStream(
            [first, tailChunk, tailChunk, tailChunk, tailChunk],
            [0, 650, 650, 650, 650]);

        var res = await DiscordNodes.ReadHttpResponseDetailedAsync(stream, null, 64 * 1024, false, CancellationToken.None);

        Assert.False(res.Ok);
        Assert.True(res.Throttled);
        Assert.False(res.ServerError);
        Assert.Contains("троттлинг после 16 КБ", res.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadHttpResponseDetailed_SeparatesPlain5xxFromCloudflareChallenge()
    {
        var raw522 = Encoding.ASCII.GetBytes("HTTP/1.1 522 Origin Connection Time-out\r\nContent-Length: 5\r\n\r\nerror");
        using (var s522 = new MemoryStream(raw522))
        {
            var res = await DiscordNodes.ReadHttpResponseDetailedAsync(s522, null, 64 * 1024, false, CancellationToken.None);
            Assert.False(res.Ok);
            Assert.True(res.ServerError);
            Assert.Equal(522, res.ServerStatus);
            Assert.Contains("522", res.Detail, StringComparison.Ordinal);
        }

        // Cloudflare 503 с cf-mitigated: challenge — это бот-чек, не падение сервера.
        var rawChallenge = Encoding.ASCII.GetBytes("HTTP/1.1 503 Service Unavailable\r\ncf-mitigated: challenge\r\nContent-Length: 4\r\n\r\nwait");
        using (var sChallenge = new MemoryStream(rawChallenge))
        {
            var res = await DiscordNodes.ReadHttpResponseDetailedAsync(sChallenge, null, 64 * 1024, false, CancellationToken.None);
            Assert.True(res.Ok);
            Assert.False(res.ServerError);
            Assert.Null(res.ServerStatus);
        }
    }

    [Fact]
    public void YoutubeAndDiscordTuners_StopWithClearAdviceOnCaptivePortal()
    {
        var ytReport = new VideoNodesReport
        {
            Nodes = [],
            Desync = true,
            InternetReachable = false,
            CaptivePortalTarget = "http://login.hotel.local/pay",
        };
        var ytDecision = YoutubeTuner.Decide(ytReport, YoutubeSymptoms.SiteBroken, null, new YoutubeTunerContext());
        Assert.Null(ytDecision.Tune);
        Assert.Contains(ytDecision.Choices, c => c.What.Contains("captive portal", StringComparison.OrdinalIgnoreCase) && c.Why.Contains("login.hotel.local", StringComparison.Ordinal));

        var dcReport = new DiscordProbeReport
        {
            Targets = [],
            Log = new DiscordLogInsights(),
            Desync = true,
            InternetReachable = false,
            CaptivePortalTarget = "http://cabinet.isp.local/",
        };
        var dcDecision = DiscordTuner.Decide(dcReport, DiscordSymptoms.ChatOrGateway);
        Assert.Null(dcDecision.Tune);
        Assert.Contains(dcDecision.Choices, c => c.What.Contains("captive portal", StringComparison.OrdinalIgnoreCase) && c.Why.Contains("cabinet.isp.local", StringComparison.Ordinal));
    }

    [Fact]
    public void YoutubeTunerAndCompare_Ignore5xxServerErrorWithoutVpnOrRollback()
    {
        var nodes = Enumerable.Range(0, 6).Select(i => new VideoNode
        {
            Host = $"rr1---sn-n{i}{VideoNodes.Zone}",
            Address = $"173.194.10.{30 + i}",
            Tries = 3,
            Tcp = 3,
            QuicTries = 3,
            Quic = 3,
            Filter = NodeFilter.Open,
            PingMs = 25,
        }).ToList();

        var site522 = new YoutubePartResult
        {
            Kind = YoutubePartKind.Site,
            Label = "Страница YouTube",
            Host = "www.youtube.com",
            Address = "142.251.152.4",
            Tries = 2,
            TcpOk = 2,
            TlsOk = 2,
            BestTlsMs = 45,
            ServerStatus = 522,
            Detail = "TLS ок (45 мс), но сервер вернул ошибку HTTP 522",
        };

        var report = new VideoNodesReport { Nodes = nodes, Parts = [site522], Desync = true };

        // Подбор рецептов не запускается на 5xx.
        var (needSite, _) = VideoNodesRun.SelectPartsForRecipeTrial(report, canWriteHosts: true);
        Assert.False(needSite);

        var decision = YoutubeTuner.Decide(report, YoutubeSymptoms.SiteBroken, null, new YoutubeTunerContext());
        Assert.False(decision.NothingLeft);
        Assert.Contains(decision.Choices, c => c.What == "Страница YouTube" && c.Verdict.Contains("522", StringComparison.Ordinal) && c.EffectiveTone == YoutubeChoiceTone.Warn);

        // Временный 502 после применения не вызывает ложный автооткат.
        var before = new VideoNodesReport
        {
            Nodes = nodes,
            Parts = [site522 with { ServerStatus = null, Detail = "отвечает (45 мс)" }],
            Desync = true,
        };
        var after = new VideoNodesReport
        {
            Nodes = nodes,
            Parts = [site522 with { ServerStatus = 502 }],
            Desync = true,
        };
        var (worse, _) = VideoNodesRun.Compare(before, after);
        Assert.False(worse);
    }

    [Fact]
    public void DiscordTunerAndCompare_Ignore5xxServerErrorWithoutVpnOrRollback()
    {
        DiscordTargetResult Make(DiscordPartKind kind, int? serverStatus = null)
        {
            var spec = DiscordNodes.Specs.First(s => s.Kind == kind);
            return new DiscordTargetResult
            {
                Kind = kind,
                Label = spec.Label,
                DnsHost = spec.DnsHost,
                Sni = spec.Sni,
                Port = spec.Port,
                Address = "162.159.135.232",
                Tries = 2,
                TcpOk = 2,
                TlsOk = 2,
                BestTlsMs = 55,
                ServerStatus = serverStatus,
                QuicTries = spec.MeasureQuic ? 3 : 0,
                QuicOk = spec.MeasureQuic ? 3 : 0,
            };
        }

        var targetsWith503 = DiscordNodes.Specs
            .Select(s => Make(s.Kind, s.Kind is DiscordPartKind.Main or DiscordPartKind.Gateway ? 503 : null))
            .ToList();
        var report503 = new DiscordProbeReport { Targets = targetsWith503, Log = new DiscordLogInsights(), Desync = true, Aside = true };

        // 5xx не попадает ни в подбор рецептов, ни в пины сервиса.
        var failedGroups = DiscordTuneRun.SelectFailedGroupsForRecipeTrial(report503, DiscordSymptoms.ChatOrGateway, canWriteHosts: true);
        Assert.DoesNotContain("main", failedGroups.Keys);

        var pinCands = DiscordTuneRun.SelectServicePinCandidates(report503, DiscordSymptoms.ChatOrGateway, new DiscordTrialResults(), []);
        Assert.DoesNotContain(pinCands, c => c.SolutionId == "discord");

        var decision = DiscordTuner.Decide(report503, DiscordSymptoms.ChatOrGateway);
        Assert.False(decision.NothingLeft);
        Assert.Contains(decision.Choices, c => c.What == "Сайт, API и шлюз" && c.Verdict.Contains("503", StringComparison.Ordinal) && c.Tone == DiscordChoiceTone.Warn);

        // Временный 503 на одной части после применения не откатывает рабочую настройку.
        var beforeHealthy = new DiscordProbeReport
        {
            Targets = DiscordNodes.Specs.Select(s => Make(s.Kind)).ToList(),
            Log = new DiscordLogInsights(),
            Desync = true,
            Aside = true,
        };
        var (worse, _) = DiscordTuneRun.Compare(beforeHealthy, report503);
        Assert.False(worse);
    }

    [Fact]
    public void DiscordTuner_UsesQuicControlProbeToSkipUselessEnsureFakeWhenUdp443IsDead()
    {
        DiscordTargetResult Make(DiscordPartKind kind, int quicOk, bool? quicByName)
        {
            var spec = DiscordNodes.Specs.First(s => s.Kind == kind);
            return new DiscordTargetResult
            {
                Kind = kind,
                Label = spec.Label,
                DnsHost = spec.DnsHost,
                Sni = spec.Sni,
                Port = spec.Port,
                Address = "162.159.135.232",
                Tries = 2,
                TcpOk = 2,
                TlsOk = 2,
                BestTlsMs = 45,
                QuicTries = spec.MeasureQuic ? 3 : 0,
                QuicOk = spec.MeasureQuic ? quicOk : 0,
                QuicBlockedByName = spec.MeasureQuic ? quicByName : null,
            };
        }

        var oldPresetCtx = new DiscordTunerContext { PresetHasQuic = false };

        // 1. example.com по UDP 443 тоже молчит → порт закрыт целиком, EnsureFake бессмысленен → сразу Drop.
        var udpDeadReport = new DiscordProbeReport
        {
            Targets = DiscordNodes.Specs.Select(s => Make(s.Kind, quicOk: 0, quicByName: false)).ToList(),
            Log = new DiscordLogInsights(),
            Desync = true,
            Aside = true,
        };
        var dropDecision = DiscordTuner.Decide(udpDeadReport, DiscordSymptoms.MediaOrImages, context: oldPresetCtx);
        Assert.Equal(DiscordQuicMode.Drop, dropDecision.Tune!.QuicMode);
        Assert.Contains(dropDecision.Choices, c => c.What == "QUIC к Discord" && c.Why.Contains("example.com", StringComparison.Ordinal));

        // 2. example.com по UDP 443 отвечает → режут по SNI → добавляем секцию EnsureFake.
        var sniBlockedReport = new DiscordProbeReport
        {
            Targets = DiscordNodes.Specs.Select(s => Make(s.Kind, quicOk: 0, quicByName: true)).ToList(),
            Log = new DiscordLogInsights(),
            Desync = true,
            Aside = true,
        };
        var fakeDecision = DiscordTuner.Decide(sniBlockedReport, DiscordSymptoms.MediaOrImages, context: oldPresetCtx);
        Assert.Equal(DiscordQuicMode.EnsureFake, fakeDecision.Tune!.QuicMode);
        Assert.Contains(fakeDecision.Choices, c => c.What == "QUIC к Discord" && c.Why.Contains("режут по имени", StringComparison.Ordinal));
    }

    [Fact]
    public void YoutubeAndDiscordTuners_SuggestWorkingDohOnIpBlock()
    {
        var nodes = Enumerable.Range(0, 6).Select(i => new VideoNode
        {
            Host = $"rr1---sn-d{i}{VideoNodes.Zone}",
            Address = $"173.194.10.{40 + i}",
            Tries = 3,
            Tcp = 3,
            QuicTries = 3,
            Quic = 3,
            Filter = NodeFilter.Open,
            PingMs = 20,
        }).ToList();

        var siteBlocked = new YoutubePartResult
        {
            Kind = YoutubePartKind.Site,
            Label = "Страница YouTube",
            Host = "www.youtube.com",
            Address = "142.250.74.99",
            Tries = 2,
            TcpOk = 0,
            TlsOk = 0,
            AsideTcpOk = false,
            WorkingDohResolver = "Google",
            WorkingDohAddress = "142.251.152.4",
        };

        var ytDecision = YoutubeTuner.Decide(new VideoNodesReport { Nodes = nodes, Parts = [siteBlocked], Desync = true }, YoutubeSymptoms.SiteBroken, null, new YoutubeTunerContext());
        Assert.False(ytDecision.NothingLeft);
        Assert.Contains(ytDecision.Choices, c => c.What == "Страница YouTube" && c.Verdict.Contains("Google", StringComparison.Ordinal) && c.Why.Contains("142.251.152.4", StringComparison.Ordinal));

        var dcTargets = DiscordNodes.Specs.Select(s => new DiscordTargetResult
        {
            Kind = s.Kind,
            Label = s.Label,
            DnsHost = s.DnsHost,
            Sni = s.Sni,
            Port = s.Port,
            Address = "162.159.135.232",
            Tries = 2,
            TcpOk = s.Kind is DiscordPartKind.Main or DiscordPartKind.Gateway ? 0 : 2,
            TlsOk = s.Kind is DiscordPartKind.Main or DiscordPartKind.Gateway ? 0 : 2,
            AsideTcpOk = s.Kind is DiscordPartKind.Main or DiscordPartKind.Gateway ? false : null,
            WorkingDohResolver = s.Kind == DiscordPartKind.Main ? "Cloudflare" : null,
            WorkingDohAddress = s.Kind == DiscordPartKind.Main ? "162.159.138.232" : null,
        }).ToList();

        var dcDecision = DiscordTuner.Decide(new DiscordProbeReport { Targets = dcTargets, Log = new DiscordLogInsights(), Desync = true, Aside = true }, DiscordSymptoms.ChatOrGateway);
        Assert.Contains(dcDecision.Choices, c => c.What == "Сайт, API и шлюз" && c.Verdict.Contains("Cloudflare", StringComparison.Ordinal) && c.Why.Contains("162.159.138.232", StringComparison.Ordinal));
    }

    [Fact]
    public void SiteFixerHelpers_DetectFakeReachedAndPrioritizeStallRecipes()
    {
        var hostfakesplit = RecipeCatalog.Find("hostfakesplit")!;
        var multidisorder = RecipeCatalog.Find("multidisorder")!;
        var syndata = RecipeCatalog.Find("syndata")!;

        Assert.True(SiteFixer.FakeLikelyReachedServer(hostfakesplit, tcpOk: true, tlsOk: false, HelloAnswer.Refused, 80));
        Assert.True(SiteFixer.FakeLikelyReachedServer(hostfakesplit, tcpOk: true, tlsOk: false, HelloAnswer.Reset, 120));
        Assert.False(SiteFixer.FakeLikelyReachedServer(hostfakesplit, tcpOk: true, tlsOk: false, HelloAnswer.Reset, 1200));
        Assert.False(SiteFixer.FakeLikelyReachedServer(hostfakesplit, tcpOk: true, tlsOk: false, HelloAnswer.Silence, 3000));
        Assert.False(SiteFixer.FakeLikelyReachedServer(multidisorder, tcpOk: true, tlsOk: false, HelloAnswer.Refused, 80));

        Assert.True(SiteFixer.SyndataBrokeTcp(syndata, trialTcpOk: false, baselineTcpOk: true));
        Assert.False(SiteFixer.SyndataBrokeTcp(syndata, trialTcpOk: false, baselineTcpOk: false));
        Assert.False(SiteFixer.SyndataBrokeTcp(multidisorder, trialTcpOk: false, baselineTcpOk: true));

        var dcRecipes = DiscordTuneRun.CandidateRecipes.Select(RecipeCatalog.Find).OfType<CatalogRecipe>().ToList();
        var reordered = SiteFixer.PrioritizeForStall(dcRecipes);
        Assert.Equal("seqovl-4pda", reordered[0].Id);
        Assert.Equal(dcRecipes.Count, reordered.Count);
    }

    [Fact]
    public void YoutubeExtraWindow_ExtendsToSiteAndAvatarsAndAppliesInDecide()
    {
        var site = new YoutubePartResult
        {
            Kind = YoutubePartKind.Site,
            Label = "Страница YouTube",
            Host = "www.youtube.com",
            Address = "142.251.152.4",
            Tries = 2,
            TcpOk = 2,
            TlsOk = 0,
        };
        var thumbs = new YoutubePartResult
        {
            Kind = YoutubePartKind.Thumbnails,
            Label = "Превью роликов",
            Host = "i.ytimg.com",
            Address = "192.178.41.6",
            Tries = 2,
            TcpOk = 2,
            TlsOk = 0,
        };
        var avatars = new YoutubePartResult
        {
            Kind = YoutubePartKind.Avatars,
            Label = "Аватарки каналов",
            Host = "yt3.ggpht.com",
            Address = "142.250.74.14",
            Tries = 2,
            TcpOk = 2,
            TlsOk = 0,
        };

        var extra = VideoNodesRun.SelectExtraWindowParts(site, thumbs, avatars, null, null, [], canWriteHosts: true);
        Assert.Equal(3, extra.Count);
        Assert.Contains(extra, x => x.Part.Kind == YoutubePartKind.Site && x.Cidr == "142.251.0.0/16");
        Assert.Contains(extra, x => x.Part.Kind == YoutubePartKind.Thumbnails && x.Cidr == "192.178.0.0/16");
        Assert.Contains(extra, x => x.Part.Kind == YoutubePartKind.Avatars && x.Cidr == "142.250.0.0/16");

        var nodes = Enumerable.Range(0, 6).Select(i => new VideoNode
        {
            Host = $"rr1---sn-w{i}{VideoNodes.Zone}",
            Address = $"173.194.10.{50 + i}",
            Tries = 3,
            Tcp = 3,
            QuicTries = 3,
            Quic = 3,
            Filter = NodeFilter.Open,
            PingMs = 22,
        }).ToList();

        var trials = new YoutubeTrialResults
        {
            SiteExtraCidr = "142.251.0.0/16",
            ThumbnailsExtraCidr = "192.178.0.0/16",
            AvatarsExtraCidr = "142.250.0.0/16",
        };
        var decision = YoutubeTuner.Decide(
            new VideoNodesReport { Nodes = nodes, Parts = [site, thumbs, avatars], Desync = true },
            YoutubeSymptoms.SiteBroken | YoutubeSymptoms.ThumbnailsBroken,
            trials,
            new YoutubeTunerContext());

        Assert.False(decision.NothingLeft);
        Assert.False(decision.SuggestThumbnailsVpn);
        Assert.NotNull(decision.Tune?.ExtraWindowCidrs);
        Assert.Contains("142.251.0.0/16", decision.Tune!.ExtraWindowCidrs!);
        Assert.Contains("192.178.0.0/16", decision.Tune.ExtraWindowCidrs!);
        Assert.Contains("142.250.0.0/16", decision.Tune.ExtraWindowCidrs!);
    }
}

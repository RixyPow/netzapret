using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Цепочка стадий <see cref="ProbeChain"/>: каждый вид отказа подсвечивает
/// именно ту ступень, на которой встало соединение, а последующие пропускаются.
/// </summary>
public sealed class ProbeChainTests
{
    private static readonly ProbeOutcome TcpOk = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(24) };

    private static readonly ProbeOutcome TlsOk = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(65) };

    private static readonly ProbeOutcome DataOk = new()
    {
        Ok = true,
        Elapsed = TimeSpan.FromMilliseconds(120),
        Received = 42 * 1024,
        StatusCode = 200,
        Detail = "43008 Б",
    };

    private static readonly ProbeOutcome Empty = new() { Ok = false };

    private static TargetReport Base(
        BlockKind kind,
        ProbeOutcome? tcp = null,
        ProbeOutcome? tls = null,
        ProbeOutcome? http = null,
        ProbeOutcome? data = null,
        ProbeOutcome? quic = null,
        DnsSpoofResult? spoof = null,
        bool tunnelled = false,
        bool ech = false) => new()
    {
        Host = "example.com",
        Addresses = [tunnelled ? "198.18.0.5" : "104.26.0.147"],
        Answered = tunnelled ? "198.18.0.5" : "104.26.0.147",
        Tcp = tcp ?? TcpOk,
        Tls = tls ?? TlsOk,
        Version = (tls ?? TlsOk).Ok ? "TLS 1.3" : null,
        Http = http ?? Empty,
        Data = data ?? DataOk,
        Kind = kind,
        Quic = quic,
        Spoof = spoof ?? DnsSpoofResult.Unknown,
        Tunnelled = tunnelled,
        EchName = ech ? "cloudflare-ech.com" : null,
        EchHelloAccepted = ech,
    };

    [Fact]
    public void Open_site_passes_all_five_main_stages()
    {
        var stages = ProbeChain.Of(Base(BlockKind.None));

        Assert.Equal(["DNS", "TCP", "TLS", "Данные", "HTTP"], stages.Select(s => s.Name));
        Assert.All(stages, s => Assert.Equal(StageTone.Ok, s.Tone));
        Assert.Equal("24 мс", stages[1].Short);
        Assert.Equal("1.3", stages[2].Short);
        Assert.Equal("42 КБ", stages[3].Short);
        Assert.Equal("200", stages[4].Short);
    }

    [Fact]
    public void Tls_dpi_stops_at_tls_and_skips_data_and_http()
    {
        var report = Base(
            BlockKind.TlsDpi,
            tls: new() { Ok = false, Reset = true, Detail = "соединение сброшено" },
            data: Empty);

        var stages = ProbeChain.Of(report);

        Assert.Equal(
            [StageTone.Ok, StageTone.Ok, StageTone.Bad, StageTone.Skip, StageTone.Skip],
            stages.Select(s => s.Tone));
        Assert.Equal("RST", stages[2].Short);
    }

    [Fact]
    public void Tls_dpi_with_working_ech_marks_tls_as_warning()
    {
        var report = Base(
            BlockKind.TlsDpi,
            tls: new() { Ok = false, Detail = "нет ответа за 4 с" },
            data: Empty,
            ech: true);

        var stages = ProbeChain.Of(report);

        Assert.Equal(StageTone.Warn, stages[2].Tone);
        Assert.Equal("ECH", stages[2].Short);
        Assert.Contains("cloudflare-ech.com", stages[2].Detail);
    }

    [Fact]
    public void Long_hello_marks_tls_bad_even_when_short_tls_succeeded()
    {
        // При LongHello короткое системное приветствие проходит (Tls.Ok == true),
        // но браузерное с ML-KEM режут — цепочка обязана показать обрыв на TLS.
        var report = Base(
            BlockKind.LongHello,
            tls: new() { Ok = true, Detail = "короткое проходит, длинное с ML-KEM молчит" });

        var stages = ProbeChain.Of(report);

        Assert.Equal(
            [StageTone.Ok, StageTone.Ok, StageTone.Bad, StageTone.Skip, StageTone.Skip],
            stages.Select(s => s.Tone));
        Assert.Equal("длинное", stages[2].Short);
    }

    [Fact]
    public void Stall_marks_data_stage_bad_with_byte_count()
    {
        var report = Base(
            BlockKind.Stall,
            data: new() { Ok = false, Started = true, Received = 16384, Detail = "оборвано на 16384 Б" });

        var stages = ProbeChain.Of(report);

        Assert.Equal(
            [StageTone.Ok, StageTone.Ok, StageTone.Ok, StageTone.Bad, StageTone.Skip],
            stages.Select(s => s.Tone));
        Assert.Equal("16 КБ", stages[3].Short);
    }

    [Fact]
    public void Geoblock_passes_network_stages_and_fails_only_at_http()
    {
        var report = Base(
            BlockKind.GeoBlock,
            data: DataOk with { Refused = true, StatusCode = 451, Detail = "сайт ответил 451" });

        var stages = ProbeChain.Of(report);

        Assert.Equal(
            [StageTone.Ok, StageTone.Ok, StageTone.Ok, StageTone.Ok, StageTone.Bad],
            stages.Select(s => s.Tone));
        Assert.Equal("451", stages[4].Short);
    }

    [Fact]
    public void Forbidden_and_bot_wall_mark_http_as_warning()
    {
        var forbidden = ProbeChain.Of(Base(
            BlockKind.Forbidden,
            data: DataOk with { Forbidden = true, StatusCode = 403 }));

        Assert.Equal(StageTone.Warn, forbidden[4].Tone);
        Assert.Equal("403", forbidden[4].Short);

        var bot = ProbeChain.Of(Base(
            BlockKind.None,
            data: DataOk with { BotWall = true }));

        Assert.Equal(StageTone.Warn, bot[4].Tone);
        Assert.Equal("капча", bot[4].Short);
    }

    [Fact]
    public void Server_silent_and_5xx_mark_data_or_http_as_warning()
    {
        var silent = ProbeChain.Of(Base(
            BlockKind.None,
            data: new()
            {
                Ok = false,
                Started = false,
                ServerError = true,
                Detail = "TLS прошёл, но сервер не ответил на HTTP-запрос за 4 с",
            }));

        Assert.Equal(
            [StageTone.Ok, StageTone.Ok, StageTone.Ok, StageTone.Warn, StageTone.Skip],
            silent.Select(s => s.Tone));
        Assert.Equal("молчит", silent[3].Short);
        Assert.Equal("—", silent[4].Short);

        var err522 = ProbeChain.Of(Base(
            BlockKind.None,
            data: DataOk with
            {
                StatusCode = 522,
                ServerError = true,
                Detail = "сервер сайта ответил ошибкой 522 — связь исправна, неполадка на стороне сайта",
            }));

        Assert.Equal(
            [StageTone.Ok, StageTone.Ok, StageTone.Ok, StageTone.Ok, StageTone.Warn],
            err522.Select(s => s.Tone));
        Assert.Equal("522", err522[4].Short);
    }

    [Theory]
    [InlineData(BlockKind.Dns, "неверен")]
    [InlineData(BlockKind.Sinkhole, "заглушка")]
    [InlineData(BlockKind.BrokenCname, "CNAME")]
    [InlineData(BlockKind.NoAddress, "нет A")]
    [InlineData(BlockKind.ForeignFakeIp, "чужой VPN")]
    [InlineData(BlockKind.RouterFakeIp, "роутер")]
    public void Dns_failures_stop_at_dns_and_skip_following_stages(BlockKind kind, string expectedShort)
    {
        var report = Base(
            kind,
            tcp: new() { Ok = false, Detail = "ошибка резолвера" },
            tls: Empty,
            data: Empty);

        var stages = ProbeChain.Of(report);

        Assert.Equal(
            [StageTone.Bad, StageTone.Skip, StageTone.Skip, StageTone.Skip, StageTone.Skip],
            stages.Select(s => s.Tone));
        Assert.Equal(expectedShort, stages[0].Short);
    }

    [Fact]
    public void Foreign_certificate_marks_dns_spoof_and_tls_wrong_cert()
    {
        var spoof = new DnsSpoofResult { Verdict = DnsVerdict.ForeignCertificate, Detail = "чужой сертификат" };
        var report = Base(BlockKind.Dns, spoof: spoof);

        var stages = ProbeChain.Of(report);

        Assert.Equal(
            [StageTone.Bad, StageTone.Ok, StageTone.Bad, StageTone.Skip, StageTone.Skip],
            stages.Select(s => s.Tone));
        Assert.Equal("подмена", stages[0].Short);
        Assert.Equal("чужой cert", stages[2].Short);
    }

    [Fact]
    public void Https_port_and_quic_appear_as_side_probes()
    {
        var portBlocked = ProbeChain.Of(Base(
            BlockKind.HttpsPort,
            tcp: new() { Ok = false, Detail = "нет ответа за 4 с" },
            tls: Empty,
            http: new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(31) },
            data: Empty));

        Assert.Equal(6, portBlocked.Count);
        Assert.Equal(StageTone.Bad, portBlocked[1].Tone);
        Assert.True(portBlocked[5].Side);
        Assert.Equal("Порт 80", portBlocked[5].Name);
        Assert.Equal(StageTone.Ok, portBlocked[5].Tone);

        var silentQuic = ProbeChain.Of(Base(
            BlockKind.None,
            quic: new() { Ok = false, Detail = "QUIC молчит" }));

        Assert.Equal(6, silentQuic.Count);
        Assert.True(silentQuic[5].Side);
        Assert.Equal("QUIC", silentQuic[5].Name);
        Assert.Equal(StageTone.Warn, silentQuic[5].Tone);
        Assert.Equal("молчит", silentQuic[5].Short);
    }

    [Fact]
    public void Tunnelled_dns_shows_fakeip_and_every_block_kind_produces_five_main_stages()
    {
        var viaTunnel = ProbeChain.Of(Base(BlockKind.None, tunnelled: true));
        Assert.Equal("fakeip", viaTunnel[0].Short);

        foreach (var kind in Enum.GetValues<BlockKind>())
        {
            var stages = ProbeChain.Of(Base(kind));
            var main = stages.Where(s => !s.Side).ToList();
            Assert.Equal(["DNS", "TCP", "TLS", "Данные", "HTTP"], main.Select(s => s.Name));
            Assert.All(main, s => Assert.False(string.IsNullOrWhiteSpace(s.Detail), $"{kind}/{s.Name}"));
        }
    }
}

using System.Net;
using System.Net.Http;
using System.Text;
using NetZapret.BenchMod;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Gui.Tests;

public sealed class BenchEvidenceTests
{
    [Fact]
    public void HistoryFiltersByDateWithoutImportingServerIdentity()
    {
        var now = DateTimeOffset.UtcNow;
        var source = new ServerHealth
        {
            Tag = "private", CheckedAt = now, Success = true, LatencyMs = 57,
            Recent = [false, true, false, false, true, true],
            RecentAt = [now.AddHours(-73), now.AddHours(-72), now.AddHours(-36),
                now.AddHours(-24), now.AddHours(-2), now]
        };
        var h = BenchHistory.From(source, now)!;
        Assert.Equal(5, h.Outcomes.Length);
        Assert.Equal(3, h.DayCount);
        Assert.Equal(57, h.LastPing);
        Assert.Contains("2/3", h.Description);
        Assert.Contains("3/5", h.Description);
        Assert.DoesNotContain("private", h.Description);
        Assert.Equal(2, BenchHistory.LongestGap(h.Outcomes));
        Assert.Null(BenchHistory.From(null, now));
        Assert.Null(BenchHistory.From(source, now.AddDays(4)));
        var legacy = BenchHistory.From(source with { RecentAt = [] }, now)!;
        Assert.False(legacy.Dated);
        Assert.DoesNotContain("72 ч", legacy.Description);
        Assert.Null(BenchHistory.From(source with { Success = false }, now)!.LastPing);
    }

    [Fact]
    public void TailAndBurstCountUseProbeOrderAndRealSampleSize()
    {
        var values = Enumerable.Range(1, 100).Select(i => (double?)i).ToArray();
        var ok = BenchUdp.Summarize(values);
        Assert.Equal(99, ok.P99);
        Assert.Equal(95, ok.P95);
        Assert.Equal(0, ok.LongestGap);
        values[2] = values[3] = values[4] = values[80] = null;
        var loss = BenchUdp.Summarize(values);
        Assert.Equal(3, loss.LongestGap);
        Assert.Equal(96, loss.Replies);
        Assert.Null(loss.P99);
        var dead = BenchUdp.Summarize(new double?[20]);
        Assert.Equal(20, dead.LongestGap);
        Assert.Equal(0, dead.Replies);
        Assert.Null(dead.MedianMs);
    }

    [Fact]
    public void TimeoutDoesNotDiscardCompletedMetricsOrUseLiveRates()
    {
        var sampler = new BenchRun.LoadSampler(null);
        sampler.Report(new(SpeedPhase.Ping, 0, 1, 80, true));
        sampler.Report(new(SpeedPhase.Download, 42, 1, Done: true));
        sampler.Report(new(SpeedPhase.Upload, 500, 0.9));
        var result = sampler.Result(null, "Время истекло");
        Assert.Equal(80, result.PingMs);
        Assert.Equal(42, result.DownMbps);
        Assert.Null(result.UpMbps);
        Assert.Equal("Время истекло", result.Problem);
        var clean = sampler.Result(new SpeedResult { Address = "private", Problem = "private" }, null);
        Assert.Null(clean.Address);
        Assert.DoesNotContain("private", clean.Problem!);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    [Fact]
    public async Task SingleStreamShowsRejectionShortBodyAndTimeoutWithoutLeakingDetails()
    {
        using var rejected = new HttpClient(new Handler(_ => new(HttpStatusCode.Forbidden)));
        Assert.Equal("HTTP 403", (await BenchEvidence.DownloadAsync(rejected, true, false, default)).Problem);
        using var truncated = new HttpClient(new Handler(_ =>
        {
            var data = new ByteArrayContent(new byte[16384]);
            data.Headers.ContentLength = 1048576;
            return new(HttpStatusCode.OK) { Content = data };
        }));
        var sample = await BenchEvidence.DownloadAsync(truncated, false, false, default);
        Assert.Equal(16384, sample.Received);
        Assert.Null(sample.Mbps);
        Assert.Equal("Ранний конец файла", sample.Problem);
        using var timeout = new HttpClient(new Handler(_ => throw new TaskCanceledException("private")));
        var expired = await BenchEvidence.DownloadAsync(timeout, false, false, default);
        Assert.Equal("Время истекло", expired.Problem);
        using var identity = new HttpClient(new Handler(_ =>
        {
            var data = new ByteArrayContent(new byte[1048576]);
            data.Headers.ContentEncoding.Add("identity");
            return new(HttpStatusCode.OK) { Content = data };
        }));
        Assert.True((await BenchEvidence.DownloadAsync(identity, false, false, default)).Finished);
    }

    [Fact]
    public async Task IndependentSourceUsesABoundedRangeAndRejectsAnUnexpectedOffset()
    {
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Equal("fsn1-speed.hetzner.com", request.RequestUri!.Host);
            Assert.Equal("bytes=0-33554431", request.Headers.Range!.ToString());
            var data = new ByteArrayContent(new byte[1024]);
            data.Headers.ContentRange = new(12, 1035, 33554432);
            return new(HttpStatusCode.PartialContent) { Content = data };
        }));
        var result = await BenchEvidence.DownloadAsync(client, true, true, default);
        Assert.False(result.Finished);
        Assert.Equal("Другой диапазон байтов", result.Problem);
    }

    [Fact]
    public async Task ServiceChecksRequireExpectedContentAndNeverFollowAPayloadUrl()
    {
        using var valid = new HttpClient(new Handler(req => new(HttpStatusCode.OK)
        {
            Content = req.RequestUri!.Host == "www.youtube.com"
                ? new StringContent("window.YT = {}; www-widgetapi", Encoding.UTF8, "text/javascript")
                : new StringContent("""{"url":"wss://gateway.discord.gg/"}""")
        }));
        Assert.Equal("Скрипт загружен", await BenchEvidence.ServiceAsync(valid, true, default));
        Assert.Equal("Адрес шлюза получен", await BenchEvidence.ServiceAsync(valid, false, default));
        using var wrong = new HttpClient(new Handler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"url":"wss://gateway.discord.gg.example.org/"}""")
        }));
        Assert.Equal("Скрипт не распознан", await BenchEvidence.ServiceAsync(wrong, true, default));
        Assert.Equal("Ответ не распознан", await BenchEvidence.ServiceAsync(wrong, false, default));
    }
}

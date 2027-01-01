using NetZapret.Core.Mods;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using NetZapret.BenchMod;
using NetZapret.Gui.Mods;
using NetZapret.ModApi;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Gui.Tests;

public sealed class BenchModTests
{
    private const string Token = "v1.1798761600.abcdefghijklmnop.q.DE.43.157.88.abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ";

    [Fact]
    public void LinkHasFixedOriginAndMode()
    {
        var origin = BenchWitness.Origin;
        var parsed = BenchWitness.Parse(Token, false, origin);
        Assert.Equal(origin.Host, parsed.Link.Host);
        Assert.Equal(43, parsed.Ping);
        Assert.Equal(53.43, parsed.Down, 2);
        Assert.Throws<InvalidDataException>(() => BenchWitness.Parse(Token, true, origin));
        foreach (var bad in new[] { "../" + Token, Token + "?ping=1", Token + "\n", Token.Replace(".43.", ".0.") })
            Assert.Throws<InvalidDataException>(() => BenchWitness.Parse(bad, false, origin));
    }

    [Fact]
    public void LocalSummaryOmitsSensitiveDataAndReceipt()
    {
        var result = Report();
        var summary = result.Summary();
        Assert.DoesNotContain("private", summary);
        Assert.DoesNotContain(Token, summary);
        Assert.Contains("без подтверждения", summary);
        Assert.Contains("из 1", summary);
    }

    private static BenchReport Report() => new(new(false, DateTimeOffset.UtcNow, new(1, 2),
        [new(new(16384, 1048576, null), new SpeedResult { Address = "private", Node = "private", Problem = "private" }, null, null)]),
        BenchWitness.Parse(Token, false, BenchWitness.Origin), null, [new("youtube.com", "Не проверено")]);

    [Fact]
    public async Task SiteProbeDoesNotFollowRedirectsOrAcceptChallenges()
    {
        using var http = new HttpClient(new SiteHandler());
        Assert.Equal("Перенаправление", await BenchRun.ProbeSiteAsync(http, "redirect.test", default));
        Assert.Equal("Проверка сайта", await BenchRun.ProbeSiteAsync(http, "challenge.test", default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BenchWitness.MeasureAsync(BenchWitness.Origin, null, false, default));
    }

    private sealed class SiteHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "redirect.test")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found));
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Add("cf-mitigated", "challenge");
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task TimeoutDoesNotSwallowUserCancellation()
    {
        using var cts = new CancellationTokenSource();
        Assert.Null(await BenchRun.Stage<string>(_ => throw new HttpRequestException(), 1, cts.Token));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BenchRun.Stage(_ => Task.FromResult(""), 1, cts.Token));
    }

    [Fact]
    public void UdpStaysOnLoopbackAndRequiresMatchingResponse()
    {
        byte[] relay = [5, 0, 0, 1, 127, 0, 0, 1, 1, 0];
        Assert.Equal(256, BenchUdp.RelayPort(relay));
        relay[4] = 8;
        Assert.Throws<InvalidDataException>(() => BenchUdp.RelayPort(relay));
        byte[] id = new byte[12];
        byte[] packet = [0,0,0,1,1,1,1,1,0x0d,0x96,1,1,0,0,0x21,0x12,0xa4,0x42,.. id];
        Assert.True(BenchUdp.Matches(packet, id));
        for (int i = 0; i < packet.Length; i++)
            Assert.False(BenchUdp.Matches(packet.AsSpan(0, i), id));
        id[0]++;
        Assert.False(BenchUdp.Matches(packet, id));
    }

    [Fact]
    public void PackedPluginLoadsUsingHostAssemblies()
    {
        string? path = Environment.GetEnvironmentVariable("NZ_BENCH_ARCHIVE");
        if (path == null) return;
        using var archive = ZipFile.OpenRead(path);
        Assert.Equal(2, archive.Entries.Count);
        Assert.NotNull(archive.GetEntry("mod.json"));
        var root = Directory.CreateTempSubdirectory("bench-check-");
        try
        {
            string file = Path.Combine(root.FullName, "NetZapret.BenchMod.dll");
            archive.GetEntry("NetZapret.BenchMod.dll")!.ExtractToFile(file);
            var context = new ModLoadContext("nz-bench", file);
            var assembly = context.LoadModAssembly(file);
            var reference = Assert.Single(assembly.GetReferencedAssemblies(), a => a.Name == "NetZapret.Proxy");
            Assert.Equal(new Version(1, 15, 1, 0), reference.Version);
            Assert.Same(typeof(SpeedTest).Assembly, context.LoadFromAssemblyName(reference));
            var core = Assert.Single(assembly.GetReferencedAssemblies(), a => a.Name == "NetZapret.Core");
            Assert.Equal(new Version(1, 15, 1, 0), core.Version);
            Assert.Same(typeof(NetZapret.Core.PhysicalNetwork).Assembly, context.LoadFromAssemblyName(core));
            var entry = Assert.Single(assembly.GetExportedTypes(), t => typeof(IMod).IsAssignableFrom(t));
            Assert.IsAssignableFrom<IMod>(Activator.CreateInstance(entry));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void DashboardFitsNarrowAndWideWindows()
    {
        Sta.Run(() =>
        {
            foreach (int width in new[] { 450, 520, 820, 1120, 1240, 1250, 1360, 1640 })
            {
                var mod = new BenchModEntry();
                var sample = width == 450 ? Report() : Completed();
                if (width is 520 or 1120) sample = PairedFull();
                if (width == 1360) sample = MissingSingle();
                if (width == 1250) sample = sample with { Receipt = null };
                bool initial = width == 1240;
                if (!initial) mod.SetReport(sample);
                var view = Assert.IsType<ScrollViewer>(mod.BuildView());
                var panel = Assert.IsType<StackPanel>(view.Content);
                var output = Assert.IsType<StackPanel>(panel.Children[panel.Children.Count - 1]);
                int height = sample.Full ? 1400 : 790;
                view.Measure(new Size(width, height));
                view.Arrange(new Rect(0, 0, width, height));
                view.UpdateLayout();
                Assert.Equal(initial ? 1 : 6 + (sample.Paired ? 1 : 0) + (sample.Receipt == null ? 0 : 1), output.Children.Count);
                Assert.True(view.ScrollableWidth < 1);
                var dir = Environment.GetEnvironmentVariable("NZ_BENCH_RENDER");
                if (!string.IsNullOrEmpty(dir))
                {
                    var image = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96,
                        System.Windows.Media.PixelFormats.Pbgra32);
                    image.Render(view);
                    var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                    using var file = File.Create(Path.Combine(dir, $"bench-{width}.png"));
                    png.Save(file);
                }
                mod.Shutdown();
            }
        });
    }

    private static BenchReport Completed() => Report() with
    {
        Series = new(false, DateTimeOffset.UtcNow, new(1, 2), [new(new(1048576, 1048576, 44.9),
            new SpeedResult { DownMbps = 68.8, UpMbps = 13.2, PingMs = 114.9 }, 178.4, 295.8)]),
        Udp = new(6, 6, 109.3, 11.6),
        Sites = BenchRun.Targets.Take(3).Select(host => new SiteSample(host, "Ответ получен")).ToList()
    };

    private static BenchReport PairedFull()
    {
        var start = DateTimeOffset.UtcNow;
        BenchRound Round(double down, double up, double offset = 0) =>
            new(new(10485760, 10485760, 46 + offset),
                new SpeedResult { DownMbps = down, UpMbps = up, PingMs = 114 - offset, JitterMs = 7 },
                159 - offset, 291 - offset, Enumerable.Range(0, 34).Select(i => 109 + i % 10 - offset).ToArray(), 0, 28,
                Enumerable.Range(152, 14).Select(i => i - offset).ToArray(), Enumerable.Range(284, 14).Select(i => i - offset).ToArray());
        var sample = Completed();
        return sample with
        {
            Receipt = null, Udp = new(100, 100, 105.9, 9.5, 135, 160),
            History = new([true, true, false, false, true, true, true, true, true, true], 5, 107, true),
            Player = "Скрипт загружен", Gateway = "Адрес шлюза получен",
            Series = new(true, start, new(1, 2), [Round(107, 21), Round(100, 19), Round(112, 22)],
                new(33554432, 33554432, 51, null, 5263, 125)),
            Control = new(true, start.AddMinutes(-4), new(1, 2), [Round(150, 25, 80), Round(140, 27, 80), Round(148, 26, 80)],
                new(33554432, 33554432, 120, null, 2237, 49)),
            Sites = BenchRun.Targets.Select((host, i) => new SiteSample(host, i switch
                { 3 => "Проверка сайта", 6 => "Перенаправление", _ => "Ответ получен" }, 310 + i * 53)).ToList()
        };
    }

    private static BenchReport MissingSingle()
    {
        var report = PairedFull();
        var rounds = report.Series.Rounds.Select((r, i) => r with
        {
            Transfer = new(0, 10485760, null, "HTTP 403"),
            Speed = r.Speed! with { DownMbps = new[] { 3.1, 3.3, 116.3 }[i], UpMbps = new[] { 2.5, 6.3, 25.8 }[i], PingMs = 127.3 },
            LoadedDown = 130.6, LoadedUp = 129.5,
            Idle = Enumerable.Range(0, 34).Select(j => 127.3 + (j % 2 == 0 ? 3.5 : -3.5)).ToArray(),
            DownloadTimes = Enumerable.Repeat(130.6, 14).ToArray(),
            UploadTimes = Enumerable.Repeat(129.5, 14).ToArray()
        }).ToArray();
        return report with
        {
            Series = report.Series with { Rounds = rounds }, Control = null,
            Udp = new(100, 100, 109.2, 23.6, 170, 205),
            Sites = report.Sites.Select(s => s.Status == "Перенаправление" ? s with { Status = "Ответ получен" } : s).ToArray()
        };
    }

    private static BenchReport WithRound(BenchReport report, BenchRound round) =>
        report with { Series = report.Series with { Rounds = [round] } };

    [Fact]
    public void ScoreRequiresAllCategoriesAndDoesNotUseTheReceipt()
    {
        var complete = Completed();
        Assert.Null(new BenchScore(Report()).Total);
        var round = complete.Series.Rounds[0];
        Assert.Null(new BenchScore(WithRound(complete, round with { LoadedDown = null })).Total);
        Assert.Null(new BenchScore(complete with { Sites = [] }).Total);
        Assert.Null(new BenchScore(complete with { Udp = null }).Total);
        var score = new BenchScore(complete);
        Assert.Equal(68, score.Total);
        Assert.Contains("181", score.Note);
        Assert.Equal(score.Total, new BenchScore(complete with { Receipt = null }).Total);
        Assert.Contains("68/100", complete.Summary());
        Assert.Equal(100, new BenchScore(WithRound(complete with { Udp = new(6, 6, 18, 1) }, round with
        {
            Transfer = new(1048576, 1048576, 500),
            Speed = new SpeedResult { DownMbps = 1000, UpMbps = 1000, PingMs = 20 },
            LoadedDown = 30, LoadedUp = 40
        })).Total);
        Assert.Equal(49, new BenchScore(complete with { Udp = new(6, 0, null, null) }).Total);
        Assert.Equal(100, BenchScore.Breakdown().Sum(p => p.Maximum));
        var partialSites = complete with
        {
            Sites = [new("a", "Ответ получен"), new("b", "Перенаправление"), new("c", "Нет ответа")]
        };
        Assert.Equal(58, new BenchScore(partialSites).Total);
        var full = complete.Series with { Full = true, Rounds = [round, round, round] };
        Assert.Null(new BenchScore(complete with { Series = full }).Total);
        Assert.Equal(68, new BenchScore(complete with
        {
            Series = full, Sites = BenchRun.Targets.Select(host => new SiteSample(host, "Ответ получен")).ToList()
        }).Total);
    }

    [Fact]
    public void PairedScoreUsesOnlyComparableSeriesInEitherOrder()
    {
        var vpn = Completed();
        var round = vpn.Series.Rounds[0];
        var control = vpn.Series with
        {
            Started = vpn.Started.AddMinutes(10),
            Rounds = [round with
            {
                Transfer = new(1048576, 1048576, 89.8),
                Speed = new SpeedResult { DownMbps = 137.6, UpMbps = 26.4, PingMs = 64.9 },
                LoadedDown = 128.4, LoadedUp = 245.8
            }]
        };
        var pair = vpn with { Control = control };
        var score = new BenchScore(pair);
        Assert.True(pair.Paired);
        Assert.Equal(15, score.Parts[0].Points);
        Assert.Equal(15, score.Parts[1].Points);
        Assert.Equal(69, score.Total);
        Assert.Contains("Без движков", pair.Summary());
        var rows = ComparisonRow.Create(vpn.Series, control);
        Assert.Equal(6, rows.Length);
        Assert.Equal(-50, rows[0].Change, 6);
        Assert.Equal(50, rows[4].Change, 6);
        var same = new BenchScore(vpn with { Control = vpn.Series });
        Assert.Equal(99, same.Total);
        Assert.Equal(99, new BenchScore(vpn with { Series = control with { Started = vpn.Started,
            Rounds = [round with { Speed = round.Speed! with { DownMbps = 500, UpMbps = 200, PingMs = 10 } }] },
            Control = vpn.Series }).Total);
        Assert.True((vpn with { Control = control with { Started = vpn.Started.AddMinutes(-15) } }).Paired);
        foreach (var invalid in new[]
        {
            control with { Network = null }, control with { Network = new(1, 3) }, control with { Full = true },
            control with { Started = vpn.Started.AddMinutes(-16) }, control with { Started = vpn.Started.AddMinutes(16) },
            control with { Rounds = [round with { Speed = round.Speed! with { UpMbps = 0 } }] },
            control with { Rounds = [round with { LoadedDown = null }] }
        })
        {
            var fallback = vpn with { Control = invalid };
            Assert.False(fallback.Paired);
            Assert.Empty(ComparisonRow.Create(vpn.Series, invalid));
            Assert.Equal(68, new BenchScore(fallback).Total);
            Assert.DoesNotContain("Без движков", fallback.Summary());
        }
    }

    [Fact]
    public void MedianTailAndFailedRepetitions()
    {
        var report = PairedFull();
        Assert.Equal(107, report.Speed!.DownMbps);
        Assert.Equal(21, report.Speed.UpMbps);
        Assert.Equal(118, report.Series.P95);
        Assert.Null(BenchSeries.Tail([2, 1, 100]));
        Assert.Equal(19, BenchSeries.Tail(Enumerable.Range(1, 20).Select(i => (double)i)));
        Assert.Equal("100–112", report.Series.Range(s => s.DownMbps));
        Assert.Equal(18, new BenchScore(report).Parts[3].Points);
        var partial = report with { Series = report.Series with { Rounds = report.Series.Rounds.Take(2).ToArray() } };
        Assert.True(partial.Paired);
        Assert.NotNull(new BenchScore(partial).Total);
        var insufficient = report with { Series = report.Series with { Rounds = report.Series.Rounds.Take(1).ToArray() } };
        Assert.False(insufficient.Paired);
        Assert.Null(new BenchScore(insufficient).Total);
        var broken = report.Series.Rounds.ToArray();
        broken[1] = broken[1] with { Transfer = null };
        var incomplete = report with { Series = report.Series with { Rounds = broken } };
        Assert.True(incomplete.Paired);
        Assert.Equal(new BenchScore(report).Total, new BenchScore(incomplete).Total);
        Assert.False(incomplete.Series.Complete);
        Assert.NotNull(incomplete.Series.Missing);
        Assert.Equal(46, incomplete.Transfer!.Mbps);
        var missing = MissingSingle();
        Assert.Null(new BenchScore(missing).Total);
        Assert.Equal("60–65", new BenchScore(missing).Display);
        Assert.Contains("большой разброс", missing.Series.Repeatability);
        Assert.Contains("HTTP 403", missing.Summary());
        var pairedMissing = missing with { Control = report.Control };
        Assert.True(pairedMissing.Paired);
        Assert.DoesNotContain(ComparisonRow.Create(pairedMissing.Series, pairedMissing.Control), r => r.Name == "Один поток");
    }

    [Fact]
    public async Task DirectControlChecksBeforeSendingAndCancelsIfStateChanges()
    {
        int calls = 0;
        var sample = Completed().Series;
        Task<BenchSeries> Measure(BenchNetwork _, CancellationToken ct)
        {
            calls++;
            return Task.FromResult(sample);
        }
        await Assert.ThrowsAsync<ControlUnavailableException>(() => BenchControl.RunAsync(
            () => throw new ControlUnavailableException("busy"), Measure, default));
        Assert.Equal(0, calls);
        Assert.Same(sample, await BenchControl.RunAsync(() => new(1, 2), Measure, default));
        Assert.Equal(1, calls);
        var checks = 0;
        var stopped = false;
        await Assert.ThrowsAsync<ControlUnavailableException>(() => BenchControl.RunAsync(
            () => new BenchNetwork(1, checks++), async (_, ct) =>
            {
                try { await Task.Delay(Timeout.Infinite, ct); return sample; }
                finally { stopped = true; }
            }, default));
        Assert.True(stopped);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BenchControl.RunAsync(() => new(1, 2), Measure, new CancellationToken(true)));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task LiveQuickRun()
    {
        if (Environment.GetEnvironmentVariable("NZ_BENCH_QUICK") != "1") return;
        var old = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = Environment.GetEnvironmentVariable("NZ_BENCH_ROOT")!;
            using var api = new ModAutomationHost(_ => { });
            var report = await new BenchRun(api, new Progress<string>()).RunAsync(false, true, CancellationToken.None);
            Assert.NotNull(report.Receipt);
            Assert.True(report.Transfer?.Received == 1048576);
            Assert.True(report.Speed?.DownMbps > 0);
            Assert.True(report.Speed?.UpMbps > 0);
            Assert.True(report.Udp?.Replies > 0);
            Assert.Equal(3, report.Sites.Count);
            Assert.Contains(report.Sites, s => s.Status == "Ответ получен");
        }
        finally { Environment.CurrentDirectory = old; }
    }

    [Fact]
    public async Task WorkerRoundTrip()
    {
        // В CI сеть не нужна. Локальный адрес передаёт test.cjs после старта workerd.
        var local = Environment.GetEnvironmentVariable("BENCH_LOCAL");
        var live = Environment.GetEnvironmentVariable("NZ_BENCH_LIVE") == "1";
        if (!live && local == null) return;
        var origin = live ? BenchWitness.Origin : new Uri(local!);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        IWebProxy? proxy = null;
        if (live)
        {
            var path = Path.Combine(Environment.GetEnvironmentVariable("NZ_BENCH_ROOT")!, "runtime", "singbox.json");
            var old = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = Path.GetDirectoryName(Path.GetDirectoryName(path))!;
                using var api = new ModAutomationHost(_ => { });
                var route = await BenchRoute.CaptureAsync(api.GetStatus(), timeout.Token);
                proxy = route.Keys.Proxy(route.Port);
            }
            finally { Environment.CurrentDirectory = old; }
        }
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, Proxy = proxy, UseProxy = live });
        foreach (bool full in new[] { false, true })
        {
            var receipt = await BenchWitness.MeasureAsync(origin, proxy, full, timeout.Token);
            var html = await http.GetStringAsync(receipt.Link, timeout.Token);
            Assert.Contains("Подлинность подтверждена", html);
            Assert.Contains(full ? "Полный" : "Быстрый", html);
            using var invalid = await http.GetAsync(receipt.Link.AbsoluteUri.Replace(full ? ".f." : ".q.", full ? ".q." : ".f."), timeout.Token);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
    }
}

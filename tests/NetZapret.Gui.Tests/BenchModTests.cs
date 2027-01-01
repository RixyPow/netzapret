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

    private static BenchReport Report() => new(false, DateTimeOffset.UtcNow,
        BenchWitness.Parse(Token, false, BenchWitness.Origin), new(16384, 1048576, null),
        new SpeedResult { Address = "private", Node = "private", Problem = "private" },
        null, null, null, [new("youtube.com", "Не проверено")]);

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
            foreach (int width in new[] { 450, 820, 1240, 1250, 1640 })
            {
                var mod = new BenchModEntry();
                var view = Assert.IsType<ScrollViewer>(mod.BuildView());
                var panel = Assert.IsType<StackPanel>(view.Content);
                var output = Assert.IsType<StackPanel>(panel.Children[panel.Children.Count - 1]);
                var sample = width == 450 ? Report() : Completed();
                if (width == 1250) sample = sample with { Receipt = null };
                bool initial = width == 1240;
                if (!initial) mod.Render(output, sample);
                view.Measure(new Size(width, 790));
                view.Arrange(new Rect(0, 0, width, 790));
                view.UpdateLayout();
                Assert.Equal(initial ? 1 : sample.Receipt == null ? 4 : 5, output.Children.Count);
                Assert.True(view.ScrollableWidth < 1);
                var dir = Environment.GetEnvironmentVariable("NZ_BENCH_RENDER");
                if (!string.IsNullOrEmpty(dir))
                {
                    var image = new System.Windows.Media.Imaging.RenderTargetBitmap(width, 790, 96, 96,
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
        Transfer = new(1048576, 1048576, 44.9),
        Speed = new SpeedResult { DownMbps = 68.8, UpMbps = 13.2, PingMs = 114.9 },
        LoadedDown = 178.4, LoadedUp = 295.8, Udp = new(6, 6, 109.3, 11.6),
        Sites = BenchRun.Targets.Take(3).Select(host => new SiteSample(host, "Ответ получен")).ToList()
    };

    [Fact]
    public void ScoreRequiresAllCategoriesAndDoesNotUseTheReceipt()
    {
        var complete = Completed();
        Assert.Null(new BenchScore(Report()).Total);
        Assert.Null(new BenchScore(complete with { LoadedDown = null }).Total);
        Assert.Null(new BenchScore(complete with { Sites = [] }).Total);
        Assert.Null(new BenchScore(complete with { Udp = null }).Total);
        var score = new BenchScore(complete);
        Assert.Equal(68, score.Total);
        Assert.Contains("181", score.Note);
        Assert.Equal(score.Total, new BenchScore(complete with { Receipt = null }).Total);
        Assert.Contains("68/100", complete.Summary());
        Assert.Equal(100, new BenchScore(complete with
        {
            Transfer = new(1048576, 1048576, 500), Udp = new(6, 6, 18, 1),
            Speed = new SpeedResult { DownMbps = 1000, UpMbps = 1000, PingMs = 20 },
            LoadedDown = 30, LoadedUp = 40
        }).Total);
        Assert.Equal(49, new BenchScore(complete with { Udp = new(6, 0, null, null) }).Total);
        Assert.Equal(100, BenchScore.Breakdown().Sum(p => p.Maximum));
        var partialSites = complete with
        {
            Sites = [new("a", "Ответ получен"), new("b", "Перенаправление"), new("c", "Нет ответа")]
        };
        Assert.Equal(58, new BenchScore(partialSites).Total);
        Assert.Null(new BenchScore(complete with { Full = true }).Total);
        Assert.Equal(68, new BenchScore(complete with
        {
            Full = true, Sites = BenchRun.Targets.Select(host => new SiteSample(host, "Ответ получен")).ToList()
        }).Total);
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

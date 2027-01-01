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
    public void MissedRouteAndChallengeAreNotSuccess()
    {
        var site = new ModProbeResult
        {
            Host = "example.org", ProbeMode = "tunnel", Opens = true, Tcp = "", Tls = "",
            Data = "", Verdict = "", Kind = "", DnsSpoof = "", Tunnelled = true
        };
        Assert.Equal("Открывается", BenchRun.Classify(site));
        Assert.NotEqual("Открывается", BenchRun.Classify(site with { Tunnelled = false }));
        Assert.NotEqual("Открывается", BenchRun.Classify(site with { TunnelMissed = true }));
        Assert.NotEqual("Открывается", BenchRun.Classify(site with { BehindBotWall = true }));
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
    public void BuildsPageAndBothCardsOnSta()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var mod = new BenchModEntry();
                var view = Assert.IsType<ScrollViewer>(mod.BuildView());
                var panel = Assert.IsType<StackPanel>(view.Content);
                var output = Assert.IsType<StackPanel>(panel.Children[panel.Children.Count - 1]);
                mod.Render(output, Report());
                view.Measure(new Size(450, 700));
                view.Arrange(new Rect(0, 0, 450, 700));
                Assert.Equal(2, output.Children.Count);
                mod.Shutdown();
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(error);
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
            Assert.Contains(report.Sites, s => s.Status == "Открывается");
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
            var keys = EngineKeys.Current(path);
            Assert.NotNull(keys);
            proxy = keys.Proxy(EnginePorts.CurrentHealthPort(path));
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

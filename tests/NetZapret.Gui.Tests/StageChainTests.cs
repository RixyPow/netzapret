using System.Windows;
using System.Windows.Controls;
using NetZapret.Core;
using NetZapret.Gui.Views;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Полоса стадий <see cref="StageChain"/> и её вывод в <see cref="FixProgress"/>.
/// </summary>
public sealed class StageChainTests
{
    private static TargetReport TlsBlocked() => new()
    {
        Host = "example.com",
        Addresses = ["104.26.0.147"],
        Answered = "104.26.0.147",
        Tcp = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(22) },
        Tls = new() { Ok = false, Reset = true, Detail = "соединение сброшено" },
        Http = new() { Ok = false },
        Data = new() { Ok = false },
        Kind = BlockKind.TlsDpi,
    };

    [Fact]
    public void StageChain_renders_main_and_side_chips_and_hides_on_null()
    {
        Sta.Run(() =>
        {
            var chain = new StageChain();
            Assert.Equal(Visibility.Collapsed, chain.Visibility);

            var openWithSilentQuic = new TargetReport
            {
                Host = "youtube.com",
                Addresses = ["142.250.74.46"],
                Answered = "142.250.74.46",
                Tcp = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(18) },
                Tls = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(45) },
                Version = "TLS 1.3",
                Http = new() { Ok = false },
                Data = new() { Ok = true, Received = 52 * 1024, StatusCode = 200 },
                Quic = new() { Ok = false, Detail = "нет ответа за 4 с" },
                Kind = BlockKind.None,
            };

            chain.Report = openWithSilentQuic;

            var main = (ItemsControl)chain.FindName("MainChain");
            var side = (ItemsControl)chain.FindName("SideChain");

            Assert.Equal(Visibility.Visible, chain.Visibility);
            Assert.Equal(5, main.Items.Count);
            Assert.Equal(Visibility.Visible, side.Visibility);
            Assert.Single(side.Items);

            var chips = main.Items.Cast<StageChip>().ToList();
            Assert.Equal(Visibility.Collapsed, chips[0].ArrowShown);
            Assert.All(chips.Skip(1), c => Assert.Equal(Visibility.Visible, c.ArrowShown));

            chain.Report = null;
            Assert.Equal(Visibility.Collapsed, chain.Visibility);
            Assert.Equal(Visibility.Collapsed, side.Visibility);
        });
    }

    [Fact]
    public void FixProgress_shows_stage_chain_when_step_carries_report_and_clears_on_start()
    {
        Sta.Run(() =>
        {
            var fix = new FixProgress();
            var chainBox = (UIElement)fix.FindName("ChainBox");
            var chain = (StageChain)fix.FindName("Chain");

            fix.Start();
            Assert.Equal(Visibility.Collapsed, chainBox.Visibility);
            Assert.Null(chain.Report);

            var report = TlsBlocked();
            fix.Add(new SiteFixStep("как есть (напрямую)", false, "DPI по TLS", Report: report));

            Assert.Equal(Visibility.Visible, chainBox.Visibility);
            Assert.Same(report, chain.Report);

            fix.Start();
            Assert.Equal(Visibility.Collapsed, chainBox.Visibility);
            Assert.Null(chain.Report);
        });
    }

    [Fact]
    public void WikiBasics_points_to_existing_basics_article_path()
    {
        Assert.StartsWith(About.Wiki + "/blob/master/", About.WikiBasics, StringComparison.Ordinal);
        Assert.EndsWith(".md", About.WikiBasics, StringComparison.Ordinal);
    }
}

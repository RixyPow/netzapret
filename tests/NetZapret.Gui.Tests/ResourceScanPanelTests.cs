using System.Windows;
using System.Windows.Controls;
using NetZapret.Gui.Views;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Панель проверки сторонних ресурсов страницы (<see cref="ResourceScanPanel"/>),
/// кнопка в <see cref="PathWindow"/> и вывод в <see cref="FixProgress"/>.
/// </summary>
public sealed class ResourceScanPanelTests
{
    private static TargetReport MakeReport(string host, BlockKind kind) => new()
    {
        Host = host,
        Tcp = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(20) },
        Tls = new() { Ok = kind == BlockKind.None, Reset = kind == BlockKind.TlsDpi },
        Http = new() { Ok = false },
        Data = new() { Ok = kind == BlockKind.None, StatusCode = kind == BlockKind.None ? 200 : null },
        Kind = kind,
    };

    [Fact]
    public void Panel_shows_fix_all_only_when_two_or_more_resources_are_broken()
    {
        Sta.Run(() =>
        {
            var panel = new ResourceScanPanel();
            var list = (ItemsControl)panel.FindName("List");
            var fixAll = (Button)panel.FindName("FixAllButton");

            Assert.Equal(Visibility.Collapsed, panel.Visibility);

            // Один сломанный ресурс — кнопка «Починить все» не нужна.
            var oneBroken = new PageResourcesReport("seriesgraph.com", "seriesgraph.com",
            [
                new("image.tmdb.org", PageResourceKind.Media, 149, MakeReport("image.tmdb.org", BlockKind.TlsDpi)),
                new("fonts.gstatic.com", PageResourceKind.Style, 2, MakeReport("fonts.gstatic.com", BlockKind.None)),
            ], 2, 1);

            panel.Show(oneBroken);

            Assert.Equal(Visibility.Visible, panel.Visibility);
            Assert.Single(list.Items);
            Assert.Equal(Visibility.Collapsed, fixAll.Visibility);

            // Два сломанных ресурса — кнопка «Починить все» появляется.
            var twoBroken = new PageResourcesReport("seriesgraph.com", "seriesgraph.com",
            [
                new("image.tmdb.org", PageResourceKind.Media, 149, MakeReport("image.tmdb.org", BlockKind.TlsDpi)),
                new("cdn.example.net", PageResourceKind.Script, 4, MakeReport("cdn.example.net", BlockKind.Stall)),
                new("fonts.gstatic.com", PageResourceKind.Style, 2, MakeReport("fonts.gstatic.com", BlockKind.None)),
            ], 3, 2);

            panel.Show(twoBroken);

            Assert.Equal(2, list.Items.Count);
            Assert.Equal(Visibility.Visible, fixAll.Visibility);

            panel.Clear();
            Assert.Equal(Visibility.Collapsed, panel.Visibility);
        });
    }

    [Fact]
    public void PathWindow_shows_resources_button_only_when_probe_host_is_present()
    {
        Sta.Run(() =>
        {
            var withProbe = new PathWindow("Mistral", PathPick.Desync, null, "десинк", true, "по умолчанию", null, probe: "mistral.ai");
            var btnWith = (Button)withProbe.FindName("ResourcesButton");
            Assert.Equal(Visibility.Visible, btnWith.Visibility);

            var withoutProbe = new PathWindow("Игровые адреса", PathPick.Direct, null, "напрямую", false, "по адресам", null, probe: null);
            var btnWithout = (Button)withoutProbe.FindName("ResourcesButton");
            Assert.Equal(Visibility.Collapsed, btnWithout.Visibility);
        });
    }

    [Fact]
    public void FixProgress_shows_and_clears_resources_panel()
    {
        Sta.Run(() =>
        {
            var fix = new FixProgress();
            var resPanel = (ResourceScanPanel)fix.FindName("ResourcesPanel");

            var report = new PageResourcesReport("example.com", "example.com",
            [
                new("cdn.other.net", PageResourceKind.Script, 3, MakeReport("cdn.other.net", BlockKind.TlsDpi)),
            ], 1, 0);

            fix.ShowResources(report);
            Assert.Equal(Visibility.Visible, resPanel.Visibility);

            fix.Start();
            Assert.Equal(Visibility.Collapsed, resPanel.Visibility);
        });
    }

    [Fact]
    public void FixProgress_renders_resources_step_title_and_warning_on_skip()
    {
        Sta.Run(() =>
        {
            var fix = new FixProgress();
            var steps = (ItemsControl)fix.FindName("Steps");

            fix.Start();
            fix.Add(new SiteFixStep("как есть (напрямую)", true, "доступен"));
            fix.Add(new SiteFixStep("ресурсы страницы", false, "не грузятся 1 из 3: cdn.example.net"));
            fix.Add(new SiteFixStep("ресурсы страницы", false, "не проверял: страница вернула 403"));

            var rows = steps.Items.Cast<FixStepRow>().ToList();
            Assert.Equal(3, rows.Count);
            Assert.Equal("Как есть · напрямую", rows[0].Title);
            Assert.Equal("Ресурсы страницы", rows[1].Title);
            Assert.Equal(FixProgress.Glyphs.No, rows[1].Glyph);
            Assert.Equal("Ресурсы страницы", rows[2].Title);
            Assert.Equal(FixProgress.Glyphs.Warning, rows[2].Glyph);
        });
    }

    [Fact]
    public void Panel_Show_cancels_in_progress_fix_when_switching_to_another_report()
    {
        Sta.Run(() =>
        {
            var panel = new ResourceScanPanel();
            var fixingField = typeof(ResourceScanPanel).GetField(
                "_fixing",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(fixingField);

            var activeCts = new CancellationTokenSource();
            var token = activeCts.Token;
            fixingField!.SetValue(panel, activeCts);

            var other = new PageResourcesReport("other.example", "other.example",
            [
                new("cdn.other.example", PageResourceKind.Script, 1, MakeReport("cdn.other.example", BlockKind.TlsDpi)),
            ], 1, 0);

            panel.Show(other);

            Assert.True(token.IsCancellationRequested);
            Assert.Null(fixingField.GetValue(panel));
        });
    }
}

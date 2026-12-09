using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using NetZapret.Gui.Views;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;
using IoPath = System.IO.Path;

namespace NetZapret.Gui.Tests;

/// <summary>Регрессионные тесты правок Batch 4 (утечки, гонки и UI-полировка WPF).</summary>
public sealed class AuditBatch4Tests
{
    [Fact]
    public void BackdropVideo_Detach_ClearsLiveDrawingBrush()
    {
        Sta.Run(() =>
        {
            var layer = new Rectangle();
            var drawing = new VideoDrawing { Player = new MediaPlayer(), Rect = new Rect(0, 0, 16, 9) };
            var brush = new DrawingBrush(drawing);
            layer.Fill = brush;

            BackdropVideo.Detach(layer);

            Assert.Null(layer.Fill);
        });
    }

    [Fact]
    public void Themes_Changed_SeesUpdatedCurrentAndWideHome()
    {
        Sta.Run(() =>
        {
            string? observedCurrent = null;
            bool? observedWideHome = null;

            void OnChanged()
            {
                observedCurrent = Themes.Current;
                observedWideHome = Themes.WideHome;
            }

            Themes.WideHome = false;
            Themes.Changed += OnChanged;
            try
            {
                Themes.ApplyBuiltIn();
                Assert.Equal(Themes.DefaultId, observedCurrent);
                Assert.True(observedWideHome);
            }
            finally
            {
                Themes.Changed -= OnChanged;
            }
        });
    }

    [Fact]
    public void AutoFillWatch_Running_FindsCurrentProcessViaToolhelpSnapshot()
    {
        var currentName = IoPath.GetFileNameWithoutExtension(Environment.ProcessPath);
        Assert.False(string.IsNullOrEmpty(currentName));

        var running = AutoFillWatch.Running();

        Assert.Contains(currentName, running, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void MoreView_ContainsExclusionPath_MatchesExactAndParentButNotSiblingPrefix()
    {
        const string output = "C:\\Users\\Иван\\Projects\nD:\\\nC:\\App\n";

        Assert.True(MoreView.ContainsExclusionPath(output, @"C:\Users\Иван\Projects"));
        Assert.True(MoreView.ContainsExclusionPath(output, @"C:\Users\Иван\Projects\NetZapret"));
        Assert.True(MoreView.ContainsExclusionPath(output, @"c:\users\иван\projects\netzapret\sub\"));
        Assert.True(MoreView.ContainsExclusionPath(output, @"D:\NetZapret"));
        Assert.True(MoreView.ContainsExclusionPath(output, @"C:\App\bin"));
        Assert.False(MoreView.ContainsExclusionPath(output, @"C:\App2"));
        Assert.False(MoreView.ContainsExclusionPath(output, @"C:\Users\Пётр\Projects\NetZapret"));
    }

    [Fact]
    public void MoreView_BuildAddExclusionStartInfo_PassesPathThroughEnvironmentVariable()
    {
        const string tricky = @"C:\Users\O'Connor\$dir\NetZapret";
        var psi = MoreView.BuildAddExclusionStartInfo(tricky);

        Assert.Equal("powershell", psi.FileName);
        Assert.Contains("$env:NZ_EXCL_PATH", psi.ArgumentList[^1]);
        Assert.DoesNotContain(tricky, psi.ArgumentList[^1]);
        Assert.Equal(tricky, psi.Environment["NZ_EXCL_PATH"]);
    }

    [Fact]
    public void FakePickerWindow_SearchMatchesTitleBlobAndNote()
    {
        Sta.Run(() =>
        {
            var slot = new FakeSlot("Discord", 0, "fake", "tls_clienthello", "tls_clienthello_www_google_com.bin", Udp: true);
            var offer = new[]
            {
                new FakeBlob("stun2.bin", FakeKind.Udp, BuiltIn: false, Note: "голос Discord"),
                new FakeBlob("quic_initial.bin", FakeKind.Quic, BuiltIn: false, Note: "браузер"),
            };

            var window = new FakePickerWindow(slot, offer, chosen: null, zapretRoot: null);
            var search = (TextBox)window.FindName("Search");
            var list = (ItemsControl)window.FindName("List");

            search.Text = "голос";
            var byNote = ((IEnumerable<FakePickItem>)list.ItemsSource).ToList();
            Assert.Contains(byNote, i => i.Blob == "stun2.bin");
            Assert.DoesNotContain(byNote, i => i.Blob == "quic_initial.bin");

            search.Text = "quic_initial.bin";
            var byBlob = ((IEnumerable<FakePickItem>)list.ItemsSource).ToList();
            Assert.Contains(byBlob, i => i.Blob == "quic_initial.bin");
            Assert.DoesNotContain(byBlob, i => i.Blob == "stun2.bin");
        });
    }

    [Fact]
    public void ServiceRow_AutoFill_RaisesPropertyChangedOnToggle()
    {
        var row = new ServiceRow("Game", [])
        {
            Program = "game.exe",
            AutoFill = false,
        };

        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.AutoFill = true;

        Assert.True(row.AutoFill);
        Assert.Contains(nameof(ServiceRow.AutoFill), raised);
    }

    [Fact]
    public void ReportSendWindow_ShowsDisabledSendTooltip()
    {
        Sta.Run(() =>
        {
            var report = new SupportReportResult(@"C:\nonexistent\netzapret-report-test.zip", ["summary.txt"]);
            var window = new ReportSendWindow(report, tunnelProxy: null);
            var send = (Button)window.FindName("SendButton");

            Assert.True(ToolTipService.GetShowOnDisabled(send));
            Assert.NotNull(send.ToolTip);
        });
    }
}

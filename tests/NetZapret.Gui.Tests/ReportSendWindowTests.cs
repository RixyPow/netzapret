using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using NetZapret.Core;
using NetZapret.Gui.Views;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Gui.Tests;

public sealed class ReportSendWindowTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nz-report-win-" + Guid.NewGuid().ToString("N"));

    public ReportSendWindowTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Window_stretches_enables_send_with_description_and_persists_dont_show_again()
    {
        var zipPath = Path.Combine(_dir, "netzapret-report-20261208-215000.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("summary.txt");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.WriteLine("NetZapret 1.8.0");
            writer.WriteLine("Оператор: AS12389 · ROSTELECOM-AS (RU)");
        }

        var settingsPath = Path.Combine(_dir, "netzapret.json");
        new AppSettings { OfferReportSend = true }.Save(settingsPath);

        Sta.Run(() =>
        {
            var window = new ReportSendWindow(
                new SupportReportResult(zipPath, ["summary.txt"]),
                tunnelProxy: null,
                settingsPath: settingsPath);

            Assert.NotEqual(ResizeMode.NoResize, window.ResizeMode);
            Assert.False(window.SendButton.IsEnabled);
            Assert.Contains("AS12389 · ROSTELECOM-AS (RU)", window.PrivacyNote.Text);
            Assert.Contains("netzapret-report-20261208-215000.zip", window.ArchiveNote.Text);

            window.DescriptionBox.Text = "Не открывается Discord";
            Assert.True(window.SendButton.IsEnabled);

            window.DescriptionBox.Text = "   ";
            Assert.False(window.SendButton.IsEnabled);

            window.DontShowAgain.IsChecked = true;
            window.SavePreferenceIfRequested();

            // Раскладка должна без ошибок переживать и минимальную, и широкую ширину.
            window.Measure(new Size(460, 440));
            window.Arrange(new Rect(0, 0, 460, 440));
            window.Measure(new Size(1200, 800));
            window.Arrange(new Rect(0, 0, 1200, 800));
        });

        Assert.False(AppSettings.Load(settingsPath).OfferReportSend);
    }

    [Fact]
    public void Offer_report_send_is_enabled_by_default()
    {
        Assert.True(new AppSettings().OfferReportSend);
    }
}

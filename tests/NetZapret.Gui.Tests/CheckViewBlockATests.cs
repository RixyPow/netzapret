using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetZapret.Gui.Views;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>Проверяет отображение новых полей блока А в <see cref="CheckView"/>.</summary>
public sealed class CheckViewBlockATests
{
    [Fact]
    public void CheckView_ExposesAbButton_AndDetailsShowQuicCertAndHttpRedirect()
    {
        Sta.Run(() =>
        {
            var view = new CheckView();
            var abButton = Assert.IsType<Button>(view.FindName("AbButton"));
            Assert.Equal("С обходом и без", abButton.Content);

            var report = new TargetReport
            {
                Host = "example.org",
                Tcp = new ProbeOutcome { Ok = true },
                Tls = new ProbeOutcome { Ok = true },
                Http = new ProbeOutcome { Ok = true, HttpRedirectTarget = "blocked.mgts.ru" },
                Data = new ProbeOutcome { Ok = true, Started = true },
                Kind = BlockKind.None,
                Quic = new ProbeOutcome { Ok = false, Detail = "QUIC молчит 4 с" },
                QuicBlockedByName = false,
                CertIssue = CertTrustIssue.UntrustedCa,
                CertIssueDetail = "недоверенный издатель (Russian Trusted Root CA)",
            };

            var row = new CheckRow
            {
                Report = report,
                Host = report.Host,
                Title = report.Host,
                Mark = string.Empty,
                MarkShown = Visibility.Collapsed,
                Tcp = "ок",
                Tls = "1.3",
                Http = "ок",
                Data = "ок",
                Verdict = report.Describe(),
                Why = string.Empty,
                WhyShown = Visibility.Collapsed,
                Bypass = string.Empty,
                Warning = string.Empty,
                Section = string.Empty,
                Remedy = string.Empty,
                Actionable = false,
                Status = "С ограничениями",
                StatusInk = Brushes.Orange,
                StatusWordInk = Brushes.Orange,
                StatusTint = Brushes.Transparent,
                Latency = "42 мс",
                LatencyInk = Brushes.Black,
                Route = "десинк",
                RouteGlyph = "",
                RouteInk = Brushes.Black,
                RouteTip = "",
                Network = "—",
                Brief = "нет QUIC на узле",
                Explain = "",
            };

            var details = CheckView.DetailsOf(row);
            Assert.Contains(details, d => d.Label == "QUIC" && d.Value.Contains("узел не отвечает по QUIC"));
            Assert.Contains(details, d => d.Label == "Сертификат" && d.Value.Contains("Russian Trusted Root CA"));
            Assert.Contains(details, d => d.Label == "Порт 80" && d.Value.Contains("blocked.mgts.ru"));
        });
    }
}

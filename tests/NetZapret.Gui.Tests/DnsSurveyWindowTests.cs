using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NetZapret.Gui.Views;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Обзор резолверов вынесен из вкладки DNS во всплывающее окно (18.12):
/// изменяемый размер, закрытие по Esc, отображение снимка таблицы и кнопка «Таблица» на вкладке.
/// </summary>
public sealed class DnsSurveyWindowTests
{
    [Fact]
    public void DnsSurveyWindow_is_resizable_and_renders_snapshot_rows()
    {
        Sta.Run(() =>
        {
            var window = new DnsSurveyWindow();
            Assert.Equal(ResizeMode.CanResize, window.ResizeMode);
            Assert.True(window.MinWidth >= 700);
            Assert.True(window.MinHeight >= 400);
            Assert.True(window.CloseButton.IsCancel);

            var rows = new[]
            {
                new DnsSurveyRow
                {
                    Provider = DnsSurvey.Providers[0],
                    DohMs = 43.3,
                    DotMs = 27.7,
                    UdpMs = 2.8,
                    UdpAnswered = 2,
                    RealResolver = "193.232.93.82",
                    RealNetwork = "RIPN-NS5-RU-MSK",
                    Intercepted = true,
                    SpoofChecked = 5,
                    Spoofed = 4,
                },
                new DnsSurveyRow
                {
                    Provider = DnsSurvey.Providers[1],
                    DohMs = 10.5,
                    DotMs = 4.1,
                    UdpMs = 3.3,
                    UdpAnswered = 2,
                    RealResolver = "193.232.160.48",
                    RealNetwork = "RIPN-NS5-RU-MSK",
                    Intercepted = true,
                    SpoofChecked = 5,
                    Spoofed = 4,
                },
            };

            window.DisplaySnapshot(rows, "По UDP подменяют ответы: Google, Cloudflare.", new DateTime(2026, 12, 18, 0, 15, 0));

            var until = DateTime.Now.AddMilliseconds(200);
            while (DateTime.Now < until)
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

            var items = Assert.IsType<ObservableCollection<SurveyRow>>(window.Survey.ItemsSource);
            Assert.Equal(2, items.Count);
            Assert.Equal(Visibility.Visible, window.SummaryText.Visibility);
            Assert.Contains("Cloudflare", window.SummaryText.Text);
            Assert.Equal("Проверить снова", window.RunButton.Content);
            Assert.Equal(Visibility.Collapsed, window.BusyBar.Visibility);
        });
    }

    [Fact]
    public void DnsView_no_longer_embeds_survey_table_and_has_table_button()
    {
        Sta.Run(() =>
        {
            var view = new DnsView();
            Assert.Null(view.FindName("SurveyHead"));
            Assert.Null(view.FindName("Survey"));

            var tableButton = Assert.IsType<Button>(view.FindName("SurveyTableButton"));
            Assert.Equal(Visibility.Collapsed, tableButton.Visibility);
        });
    }
}

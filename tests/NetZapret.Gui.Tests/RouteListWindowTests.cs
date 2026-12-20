using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using NetZapret.Core.Rules;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>«Добавить списком» (19.10): разметка разбирается, итог считается сразу и при правке.</summary>
public sealed class RouteListWindowTests
{
    [Fact]
    public void The_window_counts_what_will_be_added_before_anything_is_pressed()
    {
        Sta.Run(() =>
        {
            var window = new RouteListWindow("7tv.app\ncdn.7tv.app\n7tv.io\nkws2.pclead.co.uk", engine: null, [], folder: "Twitch", reserved: []);

            // «Сводить к сайту» выключено по умолчанию — поддомен cdn.7tv.app остаётся отдельным именем.
            Assert.False(((ToggleButton)window.FindName("ToSite")).IsChecked);
            Assert.Equal("Добавить 3", ((Button)window.FindName("Confirm")).Content);
            Assert.Equal("Twitch", ((TextBox)window.FindName("FolderBox")).Text);
            Assert.Contains("прокси Telegram", ((TextBlock)window.FindName("Summary")).Text);
        });
    }

    [Fact]
    public void Turning_on_the_reduction_collapses_subdomains_to_site()
    {
        Sta.Run(() =>
        {
            var window = new RouteListWindow("7tv.app\ncdn.7tv.app", engine: null, [], folder: null, reserved: []);
            var toSite = (ToggleButton)window.FindName("ToSite");

            Assert.Equal("Добавить 2", ((Button)window.FindName("Confirm")).Content);

            toSite.IsChecked = true;
            toSite.RaiseEvent(new System.Windows.RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.Equal("Добавить 1", ((Button)window.FindName("Confirm")).Content);
        });
    }

    [Fact]
    public void An_empty_window_has_nothing_to_add()
    {
        Sta.Run(() =>
        {
            UserRuleEntry[] own = [new() { Match = MatchKind.Domain, Value = "*.7tv.app", Mode = RoutingMode.Direct }];
            var window = new RouteListWindow(string.Empty, engine: null, own, folder: null, reserved: []);

            Assert.False(((Button)window.FindName("Confirm")).IsEnabled);
        });
    }

    /// <summary>
    /// Вставка списка доменов в поиск «Маршрутов» не должна открывать диалог синхронно
    /// внутри DataObject.PastingEvent, пока WPF держит Dispatcher.DisableProcessing()
    /// (отчёт NZ-DD8569, 12.12).
    /// </summary>
    [Fact]
    public void Pasting_a_list_into_routes_search_defers_dialog_until_dispatcher_resumes()
    {
        Sta.Run(() =>
        {
            var view = new RoutesView();
            string? opened = null;
            view.OpenListForTests = text => opened = text;

            var search = (TextBox)view.FindName("Search");
            const string sample = "a.example.com\nb.example.com";
            var data = new DataObject(DataFormats.UnicodeText, sample);
            var args = new DataObjectPastingEventArgs(data, isDragDrop: false, DataFormats.UnicodeText);

            using (Dispatcher.CurrentDispatcher.DisableProcessing())
            {
                search.RaiseEvent(args);

                Assert.True(args.CommandCancelled);
                Assert.Null(opened);
            }

            // Прокачиваем очередь диспетчера после выхода из DisableProcessing().
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);

            Assert.Equal(sample, opened);
        });
    }
}

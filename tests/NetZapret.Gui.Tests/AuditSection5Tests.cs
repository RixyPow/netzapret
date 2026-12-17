using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Регрессионные проверки доработок интерфейса по разделу 5 аудита 16.12:
/// общие стили контролов, Hint.Clearable, шаг 4 мастеров автонастройки,
/// фильтр и пустое состояние VPN, контекстная панель hosts, заглушка наблюдения,
/// сворачиваемая ручная настройка TG Proxy и адаптивная сетка тем мастера.
/// </summary>
public sealed class AuditSection5Tests
{
    [Fact]
    public void Hint_clearable_updates_has_text_and_clears_via_command()
    {
        Sta.Run(() =>
        {
            var box = new TextBox { Text = "youtube.com" };
            Hint.SetClearable(box, true);

            Assert.True(Hint.GetHasText(box));

            var window = new Window
            {
                Width = 320,
                Height = 100,
                Left = -4000,
                Top = 0,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                Content = box,
            };

            window.Show();
            window.UpdateLayout();

            Assert.True(Hint.ClearCommand.CanExecute(null, box));
            Hint.ClearCommand.Execute(null, box);

            Assert.Equal(string.Empty, box.Text);
            Assert.False(Hint.GetHasText(box));
            Assert.False(Hint.ClearCommand.CanExecute(null, box));

            window.Hide();
        });
    }

    [Fact]
    public void Implicit_styles_for_progressbar_slider_and_listbox_instantiate_cleanly()
    {
        Sta.Run(() =>
        {
            var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 40, IsIndeterminate = true };
            var slider = new Slider { Minimum = 0, Maximum = 10, Value = 5 };
            var list = new ListBox();
            list.Items.Add("Один");
            list.Items.Add("Два");
            list.SelectedIndex = 0;

            var host = new StackPanel();
            host.Children.Add(bar);
            host.Children.Add(slider);
            host.Children.Add(list);

            var window = new Window
            {
                Width = 420,
                Height = 260,
                Left = -4000,
                Top = 0,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                Content = host,
            };

            window.Show();
            window.UpdateLayout();

            Assert.NotNull(bar.Template);
            Assert.NotNull(slider.Template);
            Assert.NotNull(list.Template);
            Assert.True(bar.ActualHeight > 0);
            Assert.True(slider.ActualHeight > 0);
            Assert.True(list.ActualHeight > 0);

            window.Hide();
        });
    }

    [Fact]
    public void Tune_windows_hide_primary_action_and_promote_close_to_done_on_step_4()
    {
        Sta.Run(() =>
        {
            var discord = new DiscordTuneWindow();
            Assert.Equal(Visibility.Visible, discord.PrimaryAction.Visibility);
            Assert.Equal("Закрыть", discord.CloseButton.Content);
            Assert.Equal(Visibility.Collapsed, discord.BusyBar.Visibility);

            discord.SetDoneState(true);
            Assert.Equal(Visibility.Collapsed, discord.PrimaryAction.Visibility);
            Assert.Equal("Готово", discord.CloseButton.Content);
            Assert.Same(Application.Current.Resources["Primary"], discord.CloseButton.Style);

            discord.SetDoneState(false);
            Assert.Equal(Visibility.Visible, discord.PrimaryAction.Visibility);
            Assert.Equal("Закрыть", discord.CloseButton.Content);
            Assert.Same(Application.Current.Resources["Ghost"], discord.CloseButton.Style);

            var youtube = new YoutubeTuneWindow();
            Assert.Equal(Visibility.Visible, youtube.PrimaryAction.Visibility);
            Assert.Equal(Visibility.Collapsed, youtube.BusyBar.Visibility);

            youtube.SetDoneState(true);
            Assert.Equal(Visibility.Collapsed, youtube.PrimaryAction.Visibility);
            Assert.Equal("Готово", youtube.CloseButton.Content);
            Assert.Same(Application.Current.Resources["Primary"], youtube.CloseButton.Style);

            youtube.SetDoneState(false);
            Assert.Equal(Visibility.Visible, youtube.PrimaryAction.Visibility);
            Assert.Equal("Закрыть", youtube.CloseButton.Content);
            Assert.Same(Application.Current.Resources["Ghost"], youtube.CloseButton.Style);
        });
    }

    [Fact]
    public void Vpn_server_filter_matches_name_country_address_protocol_chip_and_description()
    {
        var row = new ServerRow(
            Tag: "de-1",
            Owner: "Основная",
            Name: "Frankfurt Premium",
            Country: "DE",
            CountryShown: Visibility.Visible,
            Flag: null,
            FlagShown: Visibility.Collapsed,
            Protocol: "Vless",
            Address: "185.10.20.30:443",
            Latency: "42 мс",
            Color: Brushes.Green,
            ChooseLabel: "Выбрать",
            CanChoose: true,
            Measurable: true,
            Chip: "Reality TCP")
        {
            Description = "Для WiFi (без лимита)",
        };

        Assert.True(VpnView.MatchesServerFilter(row, ""));
        Assert.True(VpnView.MatchesServerFilter(row, "frank"));
        Assert.True(VpnView.MatchesServerFilter(row, "de"));
        Assert.True(VpnView.MatchesServerFilter(row, "185.10.20"));
        Assert.True(VpnView.MatchesServerFilter(row, "vless"));
        Assert.True(VpnView.MatchesServerFilter(row, "reality"));
        Assert.True(VpnView.MatchesServerFilter(row, "wifi"));
        Assert.False(VpnView.MatchesServerFilter(row, "japan"));
    }

    [Fact]
    public void Hosts_bulk_bar_watch_empty_state_and_tg_manual_block_have_expected_defaults()
    {
        Sta.Run(() =>
        {
            var hosts = new HostsView();
            Assert.Equal(Visibility.Collapsed, hosts.BulkBar.Visibility);

            var watch = new WatchView();
            Assert.Equal(Visibility.Visible, watch.EmptyState.Visibility);

            var tg = new TgProxyView();
            Assert.Equal(Visibility.Collapsed, tg.ManualBody.Visibility);
            Assert.Equal("Показать", tg.ManualToggleWord.Text);
            tg.ManualToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(Visibility.Visible, tg.ManualBody.Visibility);
            Assert.Equal("Скрыть", tg.ManualToggleWord.Text);
        });
    }

    [Theory]
    [InlineData(520, 3)]
    [InlineData(659, 3)]
    [InlineData(660, 4)]
    [InlineData(859, 4)]
    [InlineData(860, 5)]
    [InlineData(1200, 5)]
    public void Onboarding_theme_columns_adapt_to_width(double width, int expected)
    {
        Assert.Equal(expected, OnboardingView.ThemeColumnsForWidth(width));
    }
}

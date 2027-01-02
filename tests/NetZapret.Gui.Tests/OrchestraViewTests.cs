using System.Windows;
using System.Windows.Controls;
using NetZapret.Core;
using NetZapret.Gui.Views;
using NetZapret.Supervisor.Orchestra;
using NetZapret.Zapret.Orchestra;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Проверка WPF-интерфейса оркестратора в <see cref="DesyncView"/> и <see cref="StatusView"/>:
/// переключение панелей «Пресет / Оркестратор», рендер карточек сайтов и живых событий,
/// переключение тем без исключений.
/// </summary>
public sealed class OrchestraViewTests
{
    [Fact]
    public void DesyncView_SwitchesBetweenPresetAndOrchestraPanelsCleanly()
    {
        Sta.Run(() =>
        {
            var prevTheme = Themes.Current;
            try
            {
                Themes.Apply("dark");
                var view = new DesyncView { Width = 1200, Height = 820 };

                var window = new Window
                {
                    Width = 1200,
                    Height = 820,
                    Left = -6000,
                    Top = 0,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    Content = view,
                };
                window.Show();

                var presetPanel = Assert.IsType<StackPanel>(view.FindName("PresetPanel"));
                var orchPanel = Assert.IsType<StackPanel>(view.FindName("OrchestraPanel"));
                var modePreset = Assert.IsType<RadioButton>(view.FindName("ModePresetRadio"));
                var modeOrch = Assert.IsType<RadioButton>(view.FindName("ModeOrchestraRadio"));

                view.SyncOrchestraView(new AppSettings { DesyncEngine = DesyncEngineMode.Preset });
                Assert.Equal(Visibility.Visible, presetPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, orchPanel.Visibility);
                Assert.True(modePreset.IsChecked);

                view.SyncOrchestraView(new AppSettings
                {
                    DesyncEngine = DesyncEngineMode.Orchestra,
                    OrchestraGameUdp = true,
                    OrchestraPinMediaUdp = true,
                    OrchestraDirectBypass = true,
                    OrchestraWindowRestore = false,
                });
                Assert.Equal(Visibility.Collapsed, presetPanel.Visibility);
                Assert.Equal(Visibility.Visible, orchPanel.Visibility);
                Assert.True(modeOrch.IsChecked);
                Assert.True(Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(view.FindName("OrchMediaUdpSwitch")).IsChecked);

                // Проверяем рендер строк хостов и живых событий и живую смену темы.
                var hostsList = Assert.IsType<ItemsControl>(view.FindName("OrchestraHostsList"));
                var eventsList = Assert.IsType<ItemsControl>(view.FindName("OrchestraEventsList"));
                hostsList.ItemsSource = new[]
                {
                    new OrchestraHostRow
                    {
                        Pool = OrchestraCatalog.PoolTls,
                        Host = "youtube.com",
                        PoolLabel = "TLS",
                        LockedStrategy = "wssize_1_1_multidisorder_complex",
                        IsUserLocked = true,
                        StrategyLine = "Малое окно 1:1 + разрез (видео Google)",
                        MetricsLine = "успехов 14, промахов 0 (100%) · 84 мс · 4.2 МБ/с",
                        CanSendToVpn = true,
                    },
                    new OrchestraHostRow
                    {
                        Pool = OrchestraCatalog.PoolTls,
                        Host = "blocked-ip.example",
                        PoolLabel = "TLS",
                        IsBlockedByIp = true,
                        StrategyLine = "Возможна блокировка по IP-адресу — нужен VPN",
                        MetricsLine = "Зафиксировано 3× · IP 198.51.100.9",
                        CanSendToVpn = true,
                    },
                };
                eventsList.ItemsSource = new[]
                {
                    new OrchestraEventRow
                    {
                        Time = "12:34:56",
                        Badge = "lock",
                        Text = "[TLS] youtube.com: закреплена «Малое окно 1:1 + разрез (видео Google)»",
                        ToneKey = "Accent",
                    },
                    new OrchestraEventRow
                    {
                        Time = "12:34:58",
                        Badge = "addr_blocked",
                        Text = "[TLS] blocked-ip.example: возможна блокировка по IP (198.51.100.9) — десинк здесь не поможет, нужен VPN",
                        ToneKey = "Danger",
                    },
                };

                window.UpdateLayout();
                Themes.Apply("light");
                window.UpdateLayout();
                Themes.Apply("dark");
                window.UpdateLayout();

                window.Hide();
            }
            finally
            {
                Themes.Apply(prevTheme);
            }
        });
    }
}

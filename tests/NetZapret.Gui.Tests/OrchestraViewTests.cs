using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
                    OrchestraRedirectClosedIps = true,
                    OrchestraLockSuccesses = 3,
                    OrchestraUnlockFails = 4,
                    OrchestraProgramsMode = OrchestraProgramsMode.Skip,
                    OrchestraPrograms = ["steam.exe"],
                });
                Assert.Equal(Visibility.Collapsed, presetPanel.Visibility);
                Assert.Equal(Visibility.Visible, orchPanel.Visibility);
                Assert.True(modeOrch.IsChecked);
                Assert.True(Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(view.FindName("OrchMediaUdpSwitch")).IsChecked);
                Assert.True(Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(view.FindName("OrchRedirectSwitch")).IsChecked);
                Assert.Equal("3", Assert.IsType<TextBox>(view.FindName("OrchLockSuccessesBox")).Text);
                Assert.Equal("4", Assert.IsType<TextBox>(view.FindName("OrchUnlockFailsBox")).Text);

                // Проверяем рендер строк хостов, запретов, живых событий и 30-барового графика, а также смену тем.
                var hostsList = Assert.IsType<ItemsControl>(view.FindName("OrchestraHostsList"));
                var bansList = Assert.IsType<ItemsControl>(view.FindName("OrchestraBansList"));
                var eventsList = Assert.IsType<ItemsControl>(view.FindName("OrchestraEventsList"));
                var barsList = Assert.IsType<ItemsControl>(view.FindName("OrchSessionBars"));
                hostsList.ItemsSource = new[]
                {
                    new OrchestraHostRow
                    {
                        Pool = OrchestraCatalog.PoolTls,
                        Host = "youtube.com",
                        PoolLabel = "TLS",
                        LockedStrategy = "wssize_1_1_multidisorder_complex",
                        IsUserLocked = true,
                        AppsLine = "chrome.exe",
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
                        RedirectLine = "→ 198.51.100.40",
                        StrategyLine = "Возможна блокировка по IP-адресу — нужен VPN",
                        MetricsLine = "Зафиксировано 3× · IP 198.51.100.9",
                        CanSendToVpn = true,
                    },
                };
                bansList.ItemsSource = new[]
                {
                    new OrchestraBanRow
                    {
                        Pool = OrchestraCatalog.PoolTls,
                        Host = "youtube.com",
                        PoolLabel = "TLS",
                        StrategyId = "pass",
                        StrategyLine = "Без обхода (pass) (pass)",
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
                        Pool = OrchestraCatalog.PoolTls,
                        Host = "youtube.com",
                        Strategy = "wssize_1_1_multidisorder_complex",
                        IsImportant = true,
                    },
                    new OrchestraEventRow
                    {
                        Time = "12:34:58",
                        Badge = "addr_blocked",
                        Text = "[TLS] blocked-ip.example: возможна блокировка по IP (198.51.100.9) — десинк здесь не поможет, нужен VPN",
                        ToneKey = "Danger",
                        Pool = OrchestraCatalog.PoolTls,
                        Host = "blocked-ip.example",
                        IsImportant = true,
                    },
                };
                barsList.ItemsSource = Enumerable.Range(0, 30)
                    .Select(i => new OrchestraBarRow(i % 5 * 6, i % 7 == 0 ? 8 : 0, $"bar {i}"))
                    .ToList();

                var tabHosts = Assert.IsType<RadioButton>(view.FindName("OrchTabHosts"));
                var tabBans = Assert.IsType<RadioButton>(view.FindName("OrchTabBans"));
                var tabEvents = Assert.IsType<RadioButton>(view.FindName("OrchTabEvents"));
                var tabSettings = Assert.IsType<RadioButton>(view.FindName("OrchTabSettings"));

                var shotDir = Environment.GetEnvironmentVariable("NZ_ORCH_SHOTS");
                void MaybeShot(string name)
                {
                    if (string.IsNullOrWhiteSpace(shotDir))
                        return;
                    Directory.CreateDirectory(shotDir);
                    window.UpdateLayout();
                    var rtb = new RenderTargetBitmap(1200, 820, 96, 96, PixelFormats.Pbgra32);
                    rtb.Render(view);
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(rtb));
                    using var fs = File.Create(Path.Combine(shotDir, name + ".png"));
                    enc.Save(fs);
                }

                window.UpdateLayout();
                MaybeShot("orch-dark-sites");

                tabBans.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                tabBans.IsChecked = true;
                MaybeShot("orch-dark-bans");

                tabEvents.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                tabEvents.IsChecked = true;
                MaybeShot("orch-dark-events");

                tabSettings.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                tabSettings.IsChecked = true;
                MaybeShot("orch-dark-settings");

                Themes.Apply("light");
                tabHosts.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                tabHosts.IsChecked = true;
                MaybeShot("orch-light-sites");

                tabSettings.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                tabSettings.IsChecked = true;
                MaybeShot("orch-light-settings");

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

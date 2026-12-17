using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using NetZapret.Core.Rules;
using NetZapret.Gui.Mods;
using NetZapret.ModApi;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Меню трея — окно WPF в стиле программы (24.09): создаётся, берёт цвета
/// темы и говорит о состоянии то же, что «Главная».
/// </summary>
public sealed class TrayMenuTests
{
    [Fact]
    public void TheMenuShowsTheStateInThemeColors()
    {
        Sta.Run(() =>
        {
            var menu = new TrayMenu(() => { }, _ => { }, () => { }, _ => { });

            menu.Render(new TrayStatus(
                Running: true,
                AllHealthy: true,
                Tunnel: ServiceHealth.Healthy,
                Desync: ServiceHealth.Healthy,
                Busy: false));

            var dot = (Ellipse)menu.FindName("Dot");
            var toggle = (Button)menu.FindName("Toggle");
            var accent = (SolidColorBrush)Application.Current.FindResource("Accent");

            // Цвет — из темы, а не зашитый: в этом и была вся правка.
            Assert.Equal(accent.Color, ((SolidColorBrush)dot.Fill).Color);
            Assert.Equal("Остановить", toggle.Content);
            Assert.Equal("работает", ((TextBlock)menu.FindName("Tunnel")).Text);

            menu.Render(new TrayStatus(
                Running: true,
                AllHealthy: false,
                Tunnel: ServiceHealth.Healthy,
                Desync: null,
                Busy: true,
                Stopping: true));

            var warn = (SolidColorBrush)Application.Current.FindResource("Warn");

            Assert.Equal(warn.Color, ((SolidColorBrush)dot.Fill).Color);
            Assert.Equal("Останавливаю…", toggle.Content);
            Assert.False(toggle.IsEnabled);

            // Службы нет в состоянии — её выключили, а не остановили.
            Assert.Equal("выключен", ((TextBlock)menu.FindName("Desync")).Text);

            menu.Close();
        });
    }

    [Fact]
    public void StoppedSaysSoAndOffersToStart()
    {
        var status = new TrayStatus(false, false, null, null, Busy: false);

        Assert.Equal("Остановлено", status.Headline);

        Sta.Run(() =>
        {
            var menu = new TrayMenu(() => { }, _ => { }, () => { }, _ => { });
            menu.Render(status);

            Assert.Equal("Запустить", ((Button)menu.FindName("Toggle")).Content);
            Assert.Equal("—", ((TextBlock)menu.FindName("Tunnel")).Text);

            menu.Close();
        });
    }

    /// <summary>
    /// Пока надзор поднимает движки, трей говорит «Запускается…» и не предлагает
    /// запустить второй раз (владелец 04.10: «несколько раз нажимаю на него»).
    /// </summary>
    [Fact]
    public void StartingSaysSoAndOffersToStop()
    {
        var status = new TrayStatus(Running: false, AllHealthy: false, Tunnel: null, Desync: null, Busy: false, Starting: true);

        Assert.Equal("Запускается…", status.Headline);
        Assert.Equal("Перезапускается…", (status with { Running = true, Busy = true, Starting = false }).Headline);
        Assert.Equal("Останавливается…", (status with { Running = true, Busy = true, Stopping = true }).Headline);

        Sta.Run(() =>
        {
            var menu = new TrayMenu(() => { }, _ => { }, () => { }, _ => { });
            menu.Render(status);

            var toggle = (Button)menu.FindName("Toggle");

            Assert.Equal("Остановить", toggle.Content);
            Assert.True(toggle.IsEnabled);
            Assert.Equal("запускается", ((TextBlock)menu.FindName("Tunnel")).Text);

            menu.Render(status with { Busy = true });
            Assert.Equal("Запускаю…", toggle.Content);
            Assert.False(toggle.IsEnabled);

            menu.Close();
        });
    }

    /// <summary>Режим выбирается в трее теми же тремя названиями, что на «Главной» (04.10).</summary>
    [Fact]
    public void ModesAreChosenByTheirNames()
    {
        Sta.Run(() =>
        {
            WorkMode? chosen = null;
            var menu = new TrayMenu(() => { }, mode => chosen = mode, () => { }, _ => { });
            menu.Render(new TrayStatus(Running: false, AllHealthy: false, Tunnel: null, Desync: null, Busy: false));

            Assert.Equal(WorkModes.RouteName, ((TextBlock)menu.FindName("ModeRouteName")).Text);

            ((RadioButton)menu.FindName("ModeRoute")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(WorkMode.Route, chosen);

            menu.Close();
        });
    }

    [Fact]
    public void MenuRowUsesThemeUiFontAndAlignsModItems()
    {
        Sta.Run(() =>
        {
            var menu = new TrayMenu(() => { }, _ => { }, () => { }, _ => { });
            var rowStyle = (Style)menu.FindResource("MenuRow");
            Assert.Contains(rowStyle.Setters.OfType<Setter>(), s => s.Property == Control.FontFamilyProperty);
            Assert.Contains(rowStyle.Setters.OfType<Setter>(), s => s.Property == Control.FontSizeProperty && Equals(s.Value, 12.5));

            var fallback = ModIcon.FromGlyph("\uE99A");
            var items = new[]
            {
                new RegisteredTrayItem("adblock", "AdBlock", new ModTrayItem("a", "Открыть AdBlock", () => { }, Icon: ModIcon.FromGlyph("\uE7E8"))),
                new RegisteredTrayItem("mcp", "MCP", new ModTrayItem("m", "Открыть MCP", () => { }), FallbackIcon: fallback),
                new RegisteredTrayItem("plain", "Plain", new ModTrayItem("p", "Без значка", () => { }, IsDanger: true)),
            };

            menu.RenderModItems(items);
            Assert.Equal(Visibility.Visible, menu.ModSection.Visibility);
            Assert.Equal(3, menu.ModItems.Children.Count);

            var firstButton = menu.ModItems.Children[0];
            // Повторный вызов с тем же набором не пересобирает дерево кнопок.
            menu.RenderModItems(items);
            Assert.Same(firstButton, menu.ModItems.Children[0]);

            menu.Left = -10000;
            menu.Top = -10000;
            menu.Show();
            menu.UpdateLayout();

            var uiFont = (FontFamily)Application.Current.FindResource("UiFont");
            var danger = ((SolidColorBrush)Application.Current.FindResource("Danger")).Color;

            double[] labelXs = new double[3];
            for (int i = 0; i < 3; i++)
            {
                var btn = (Button)menu.ModItems.Children[i];
                Assert.Equal(uiFont, btn.FontFamily);
                Assert.Equal(12.5, btn.FontSize);

                var grid = Assert.IsType<Grid>(btn.Content);
                Assert.Equal(16, grid.ColumnDefinitions[0].Width.Value);

                var label = grid.Children.OfType<TextBlock>().Single(t => Grid.GetColumn(t) == 1);
                Assert.Equal(12.5, label.FontSize);
                labelXs[i] = label.TranslatePoint(new Point(0, 0), menu.ModItems).X;

                // Второй пункт получил значок из FallbackIcon, третий — без значка, но с красной подписью.
                if (i == 1)
                    Assert.Contains(grid.Children.Cast<UIElement>(), c => Grid.GetColumn(c) == 0);
                if (i == 2)
                {
                    Assert.DoesNotContain(grid.Children.Cast<UIElement>(), c => Grid.GetColumn(c) == 0);
                    Assert.Equal(danger, ((SolidColorBrush)label.Foreground).Color);
                }
            }

            Assert.Equal(labelXs[0], labelXs[1], precision: 1);
            Assert.Equal(labelXs[0], labelXs[2], precision: 1);

            menu.Close();
        });
    }
}

/// <summary>Мёртвые выходы VPN трей называет прямо, а не «с оговорками» (26.09).</summary>
public sealed class TrayDeadExitsTests
{
    [Fact]
    public void DeadExitsAreNamed()
    {
        var status = new TrayStatus(
            Running: true,
            AllHealthy: false,
            Tunnel: ServiceHealth.Degraded,
            Desync: ServiceHealth.Healthy,
            Busy: false);

        Assert.Equal("Выходы VPN не отвечают", status.Headline);
        Assert.Equal("выходы VPN не отвечают", TrayStatus.Describe(status.Tunnel, tunnel: true));
        Assert.Equal("не отвечает", TrayStatus.Describe(ServiceHealth.Degraded));
    }
}

/// <summary>Наблюдатель панели задач ловит рассылку TaskbarCreated (10.12).</summary>
public sealed class TrayShellWatcherTests
{
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string message);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessage(nint hwnd, int msg, nint wParam, nint lParam);

    [Fact]
    public void ShellWatcherReaddsOnTaskbarCreated()
    {
        Sta.Run(() =>
        {
            int calls = 0;
            var watcher = new TrayIcon.ShellWatcher(() => calls++);

            try
            {
                Assert.NotEqual(nint.Zero, watcher.Handle);

                int msg = RegisterWindowMessage("TaskbarCreated");
                Assert.NotEqual(0, msg);

                SendMessage(watcher.Handle, msg, nint.Zero, nint.Zero);
                Assert.Equal(1, calls);
            }
            finally
            {
                watcher.DestroyHandle();
            }
        });
    }
}

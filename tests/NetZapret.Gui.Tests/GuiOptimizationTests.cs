using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using NetZapret.Core.Themes;
using NetZapret.Gui.Views;
using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Проверки исправлений интерфейса, найденных при аудите 02.12.
/// </summary>
public sealed class GuiOptimizationTests
{
    private sealed class AutomationProbeWindow : Window
    {
        protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void WindowAutomation_ShouldExpose_respects_setting_and_screen_reader(
        bool setting, bool screenReader, bool expected)
    {
        Assert.Equal(expected, WindowAutomation.ShouldExpose(setting, screenReader));
    }

    [Fact]
    public void WindowAutomation_PeerFor_hides_and_exposes_children_live_and_on_screen_reader()
    {
        var originalProbe = WindowAutomation.ScreenReaderProbe;
        var originalEnabled = WindowAutomation.Enabled;

        try
        {
            bool fakeScreenReader = false;
            WindowAutomation.ScreenReaderProbe = () => fakeScreenReader;

            Sta.Run(() =>
            {
                var window = new AutomationProbeWindow
                {
                    Width = 300,
                    Height = 200,
                    Left = -6000,
                    Top = 0,
                    ShowInTaskbar = false,
                    Content = new StackPanel
                    {
                        Children = { new Button { Content = "Кнопка" }, new TextBlock { Text = "Текст" } },
                    },
                };

                window.Show();

                try
                {
                    WindowAutomation.Apply(false);
                    var peer = UIElementAutomationPeer.CreatePeerForElement(window);
                    Assert.Empty(peer.GetChildren());

                    // Ручное включение настройки сразу сбрасывает кэш и отдаёт дочерние элементы без переоткрытия окна.
                    WindowAutomation.Apply(true);
                    Assert.NotEmpty(peer.GetChildren());

                    // Обратное выключение сразу скрывает дерево.
                    WindowAutomation.Apply(false);
                    Assert.Empty(peer.GetChildren());

                    // При активном экранном дикторе Windows дерево отдаётся автоматически даже при setting = false.
                    fakeScreenReader = true;
                    WindowAutomation.InvalidateScreenReaderCache();
                    peer.ResetChildrenCache();
                    Assert.NotEmpty(peer.GetChildren());
                }
                finally
                {
                    window.Hide();
                }
            });
        }
        finally
        {
            WindowAutomation.ScreenReaderProbe = originalProbe;
            WindowAutomation.Apply(originalEnabled);
        }
    }

    [Theory]
    [InlineData("свой рецепт fake + split", "свой рецепт fake + split")]
    [InlineData("секция #3 tcp 443", "#3 tcp 443")]
    [InlineData("секция: ни одна доменная не совпала", "ни одна по имени не совпала")]
    public void CheckView_FormatSectionDetail_does_not_corrupt_custom_recipe_text(string raw, string expected)
    {
        Assert.Equal(expected, CheckView.FormatSectionDetail(raw));
    }

    [Fact]
    public void SiteIcons_treats_zero_byte_disk_marker_as_known_miss()
    {
        var host = $"zero-marker-{Guid.NewGuid():N}.invalid";
        var folder = Path.Combine("runtime", "icons");
        var marker = Path.Combine(folder, host + ".ico");
        Directory.CreateDirectory(folder);

        try
        {
            File.WriteAllBytes(marker, []);

            Assert.Null(SiteIcons.Cached(host));
            Assert.True(SiteIcons.Known(host), "Пустой файл-заглушка (0 Б) обязан кэшироваться в памяти как Known.");
        }
        finally
        {
            try { File.Delete(marker); } catch { }
        }
    }

    [Fact]
    public void ColorRow_Swatch_is_frozen_and_cached()
    {
        var row = new ColorRow("accent", "Акцент", "тест", new ThemeColor(255, 0x3A, 0x86, 0xFF), null);

        var first = row.Swatch;
        var second = row.Swatch;

        Assert.True(first.IsFrozen);
        Assert.Same(first, second);
    }

    [Fact]
    public void HostsLine_Note_caches_cleaned_value()
    {
        var line = new HostsLine(new HostsRow
        {
            Line = 1,
            Name = "example.com",
            Address = "1.2.3.4",
            Enabled = true,
            Ours = true,
            Kind = HostsPinKind.Proxy,
            Note = "проверка nz:desync nz:via=comss",
        });

        Assert.Equal("проверка", line.Note);
        Assert.Same(line.Note, line.Note);
    }
}

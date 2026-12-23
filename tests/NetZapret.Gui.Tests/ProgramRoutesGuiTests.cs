using System.Windows;
using System.Windows.Controls;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Проверка GUI-части реворка маршрутов по программам (17.12):
/// <see cref="RouteKeys.TakesRecipe"/> для программ и <see cref="PathWindow"/> с <see cref="PathProgramOptions"/>.
/// </summary>
public sealed class ProgramRoutesGuiTests
{
    [Fact]
    public void RouteKeys_allows_recipe_for_program_rules()
    {
        Assert.True(RouteKeys.TakesRecipe(RouteKeys.Program));
        Assert.True(RouteKeys.TakesRecipe(RouteKeys.HostList));
        Assert.True(RouteKeys.TakesRecipe(RouteKeys.Own));
        Assert.True(RouteKeys.TakesRecipe(RouteKeys.IpSet));
        Assert.False(RouteKeys.TakesRecipe(RouteKeys.Subnet));
    }

    [Fact]
    public void PathWindow_for_program_shows_applist_notes_and_hybrid_etw_controls()
    {
        Sta.Run(() =>
        {
            bool? autoFillChanged = null;

            var window = new PathWindow(
                title: "Diablo IV.exe",
                current: PathPick.Proxy,
                pool: null,
                defaultLabel: null,
                canRecipe: true,
                desyncNote: "Выводит программу из VPN.",
                pools: null,
                probe: null,
                specials: null,
                program: new PathProgramOptions
                {
                    Program = "Diablo IV.exe",
                    HybridMode = true,
                    CaptureSitesOnly = true,
                    AutoFill = true,
                    DomainCount = 3,
                    AddressCount = 2,
                    OnAutoFillChanged = on => autoFillChanged = on,
                });

            try
            {
                window.ApplyTemplate();

                var texts = CollectTexts(window);
                Assert.Contains(texts, t => t.Contains("Мимо VPN и мимо десинка", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("Только сайты", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("Автопополнение списков при запуске программы", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("Домены (3)", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("Адреса (2)", StringComparison.Ordinal));
                Assert.Null(autoFillChanged);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void PathWindow_for_program_desync_shows_tcp_and_udp_recipe_controls()
    {
        Sta.Run(() =>
        {
            var window = new PathWindow(
                title: "Helldivers2.exe",
                current: PathPick.Desync,
                pool: null,
                defaultLabel: null,
                canRecipe: true,
                desyncNote: "TCP: по секциям пресета",
                pools: null,
                probe: null,
                specials: null,
                program: new PathProgramOptions
                {
                    Program = "Helldivers2.exe",
                    HybridMode = true,
                    CaptureSitesOnly = true,
                    UdpRecipe = "game-filter",
                });

            try
            {
                window.ApplyTemplate();

                Assert.Equal("game-filter", window.UdpRecipe);

                var texts = CollectTexts(window);
                Assert.Contains(texts, t => t.Contains("Рецепт TCP", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("UDP и игры: Game Filter", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("Game Filter (игры TCP + UDP)", StringComparison.Ordinal));
                // При выбранном game-filter перехват 1024-65535 расширяется сам — предупреждения про «Только сайты» нет.
                Assert.DoesNotContain(texts, t => t.Contains("Только сайты", StringComparison.Ordinal));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void PathWindow_for_ipset_desync_shows_tcp_and_udp_recipe_controls_without_dns_picker()
    {
        Sta.Run(() =>
        {
            var window = new PathWindow(
                title: "Игровые серверы (адреса)",
                current: PathPick.Desync,
                pool: null,
                defaultLabel: "выключено",
                canRecipe: true,
                desyncNote: "TCP: по секциям пресета",
                pools: null,
                probe: null,
                specials: null,
                program: null,
                dns: null,
                dnsSettings: new AppSettings(),
                defaultRouteMode: RoutingMode.Desync,
                ipSet: new PathIpSetOptions
                {
                    CaptureSitesOnly = false,
                    UdpRecipe = "game-udp-fake",
                    DesyncWarning = "Тестовое предупреждение по списку адресов.",
                });

            try
            {
                window.ApplyTemplate();

                Assert.Equal("game-udp-fake", window.UdpRecipe);
                Assert.Null(window.SelectedDns);

                var texts = CollectTexts(window);
                Assert.Contains(texts, t => t.Contains("Рецепт TCP", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("UDP и игры: Игровой UDP", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("Подделка игрового UDP", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("Тестовое предупреждение по списку адресов.", StringComparison.Ordinal));
                // Для списков IP блок выбора доменного DNS не показывается.
                Assert.DoesNotContain(texts, t => t.Contains("DNS для этого маршрута", StringComparison.Ordinal));
            }
            finally
            {
                window.Close();
            }
        });

        var settings = new AppSettings
        {
            Discord = new DiscordTune
            {
                IpFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare,
                VoiceIpFallback = true,
            },
        };
        Assert.Contains("3,4 млн", RoutesView.IpSetDesyncWarning("config/lists/ipset-discord.txt", settings));
        Assert.Contains("162.159.128.0/17", RoutesView.IpSetDesyncWarning("config/lists/ipset-discord.txt", settings));
        Assert.Contains("автонастройки Discord", RoutesView.IpSetDesyncWarning("config/lists/discord-voice-net.txt", settings));
        Assert.Contains("Через VPN", RoutesView.IpSetDesyncWarning("config/lists/roblox-network.txt", settings));
        Assert.Null(RoutesView.IpSetDesyncWarning("config/lists/albion-network.txt", settings));
    }

    private static List<string> CollectTexts(DependencyObject root)
    {
        var result = new List<string>();
        Collect(root, result);
        return result;
    }

    private static void Collect(object? node, List<string> result)
    {
        if (node is null)
            return;

        if (node is TextBlock tb && !string.IsNullOrEmpty(tb.Text))
            result.Add(tb.Text);

        if (node is ContentControl cc)
        {
            if (cc.Content is string s && !string.IsNullOrEmpty(s))
                result.Add(s);
            else
                Collect(cc.Content, result);
        }

        if (node is Panel panel)
        {
            foreach (var child in panel.Children)
                Collect(child, result);
        }
        else if (node is Decorator dec)
        {
            Collect(dec.Child, result);
        }
    }
}

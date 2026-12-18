using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetZapret.AdBlockMod;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Gui.Mods;
using NetZapret.Gui.Views;
using NetZapret.ModApi;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Регрессионные GUI/мод-тесты по итогам аудита коммитов после v1.11.2 (C1, H8, H9, H11, M7, M23–M25, L1–L6).
/// </summary>
public sealed class AuditPost1112GuiTests
{
    [Fact]
    public void C1_SupervisorHost_omits_dns_via_auto_in_ProxyStrict_even_when_DnsMode_is_Split()
    {
        var settings = new AppSettings
        {
            SubscriptionUrl = "https://panel.example/sub",
            DnsMode = DnsMode.Split,
        }.With(new EngineChoice { Desync = false, Tunnel = true, IgnoreExclusions = true });

        var args = SupervisorHost.BuildArguments(settings);

        Assert.DoesNotContain("--dns-via-auto", args, StringComparison.Ordinal);
    }

    [Fact]
    public void H8_and_H9_PathWindow_ShowPick_does_not_fall_through_on_unavailable_ServicePin_and_tracks_HasFoundRecipe()
    {
        Sta.Run(() =>
        {
            var window = new PathWindow("Site", PathPick.Direct, null, "напрямую", true, "десинк", null,
                probe: "example.com",
                dns: "direct:77.88.8.8",
                dnsSettings: new AppSettings { DnsMode = DnsMode.Split }.With(new EngineChoice { Desync = true, Tunnel = true }));

            // ServicePin без _specials.Solution не должен проваливаться в голый Desync.
            window.ShowPick(new SiteFixResult(
                Host: "example.com",
                Steps: [new SiteFixStep("пин сервиса", true, "открылся")],
                Applied: null,
                NeedsRestart: false,
                Summary: "Подошёл пин сервиса",
                Found: RoutingMode.Desync,
                Special: RouteSpecial.ServicePin));
            Assert.Equal(PathPick.Direct, window.Picked);
            Assert.False(window.HasFoundRecipe);

            // Подбор «десинка пресета» (RecipeId == null) выставляет HasFoundRecipe = true и очищает старый DNS.
            window.ShowPick(new SiteFixResult(
                Host: "example.com",
                Steps: [new SiteFixStep("десинк пресета", true, "открылся")],
                Applied: null,
                NeedsRestart: false,
                Summary: "Открывается с десинком пресета",
                Found: RoutingMode.Desync,
                RecipeId: null));
            Assert.Equal(PathPick.Desync, window.Picked);
            Assert.True(window.HasFoundRecipe);
            Assert.Null(window.FoundRecipe);
            Assert.Null(window.SelectedDns);

            // Подбор VPN сбрасывает HasFoundRecipe и SelectedDns.
            window.ShowPick(new SiteFixResult(
                Host: "example.com",
                Steps: [new SiteFixStep("через VPN", true, "открылся")],
                Applied: null,
                NeedsRestart: false,
                Summary: "Открывается через VPN",
                Found: RoutingMode.Proxy));
            Assert.Equal(PathPick.Proxy, window.Picked);
            Assert.False(window.HasFoundRecipe);
            Assert.Null(window.SelectedDns);
        });
    }

    [Fact]
    public void H11_SiteFix_Show_renders_Accent_after_dead_pin_removed_and_site_opens()
    {
        Sta.Run(() =>
        {
            var fix = new FixProgress();
            var result = new SiteFixResult(
                Host: "example.com",
                Steps:
                [
                    new SiteFixStep("как есть", false, "мёртвый пин в hosts") { Report = new TargetReport { Host = "example.com", Kind = BlockKind.Full, Tcp = new() { Ok = false }, Tls = new() { Ok = false }, Http = new() { Ok = false }, Data = new() { Ok = false } } },
                    new SiteFixStep("снять мёртвый пин", true, "убран из hosts") { Report = new TargetReport { Host = "example.com", Kind = BlockKind.None, Tcp = new() { Ok = true }, Tls = new() { Ok = true }, Http = new() { Ok = true }, Data = new() { Ok = true, StatusCode = 200 } } },
                ],
                Applied: null,
                NeedsRestart: false,
                Summary: "Мёртвый пин снят — сайт открывается.");

            SiteFix.Show(result, fix);

            var plate = (Border)fix.FindName("Plate");
            var plateHead = (TextBlock)fix.FindName("PlateHead");
            var plateNote = (TextBlock)fix.FindName("PlateNote");
            var accent = (SolidColorBrush)Application.Current.FindResource("Accent");
            Assert.Equal(accent.Color, ((SolidColorBrush)plate.BorderBrush).Color);
            Assert.Contains("открывается после снятия мёртвого пина", plateHead.Text);
            Assert.Contains("Мёртвый пин снят", plateNote.Text);
        });
    }

    [Fact]
    public void M7_AdBlockSingBoxHook_places_block_rules_below_remote_spare_and_remote_tcp_bypass_clones()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "nz-adblock-hook-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var blockFile = Path.Combine(tempDir, "block.srs");
            var allowFile = Path.Combine(tempDir, "allow.srs");
            File.WriteAllBytes(blockFile, [1, 2, 3]);
            File.WriteAllBytes(allowFile, [1, 2, 3]);

            var root = JsonNode.Parse("""
                {
                  "dns": {
                    "rules": [
                      { "domain": ["use-application-dns.net"], "action": "predefined", "rcode": "NXDOMAIN" },
                      { "domain": ["panel.example"], "server": "dns-direct" },
                      { "domain": ["panel.example"], "clash_mode": "dns-spare", "server": "remote-spare" },
                      { "domain": ["panel.example"], "clash_mode": "dns-tcp", "server": "remote-tcp" },
                      { "domain_suffix": ["google.com"], "server": "dns-direct" }
                    ]
                  },
                  "route": { "rules": [] }
                }
                """)!.AsObject();

            var hook = new SingBoxHookContext(root, "Selective", dnsOnly: false, _ => { });
            var files = new AdBlockHookFiles(blockFile, allowFile, "binary", BlockInRoute: false);

            Assert.True(AdBlockSingBoxHook.Apply(hook, files));

            var dnsRules = root["dns"]!["rules"]!.AsArray().Select(n => n!.AsObject()).ToList();
            int tcpCloneIdx = dnsRules.FindIndex(r => (string?)r["server"] == "remote-tcp");
            int adblockIdx = dnsRules.FindIndex(r =>
                (string?)r["type"] == "logical"
                && r.ToJsonString().Contains(AdBlockSingBoxHook.BlockTag, StringComparison.Ordinal));

            Assert.True(tcpCloneIdx >= 0);
            Assert.True(adblockIdx > tcpCloneIdx, "Правило AdBlock должно вставать ниже failover-клонов DirectBypassDomains");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void M23_ModAutomationHost_ParseNslookupAnswered_handles_bare_ipv6_and_ModApi_preserves_v1_arity()
    {
        const string ipv6Out = """
            Server:  UnKnown
            Address:  1.1.1.1

            Name:    example.com
            2606:2800:220:1:248:1893:25c8:1946
            """;

        Assert.True(ModAutomationHost.ParseNslookupAnswered(ipv6Out, "1.1.1.1"));
        Assert.False(ModAutomationHost.ParseNslookupAnswered(ipv6Out, "2606:2800:220:1:248:1893:25c8:1946"));

        // Бинарная совместимость apiVersion: 1 — 10-аргументный конструктор/Deconstruct у ModUserRuleInfo
        // и 13-аргументный конструктор/Deconstruct у ModProgramRouteInfo.
        var rule = new ModUserRuleInfo(0, "domain", "example.com", "direct", false, true, null, null, null, null);
        var (idx, _, val, _, _, _, _, _, _, _) = rule;
        Assert.Equal(0, idx);
        Assert.Equal("example.com", val);
        Assert.Null(rule.UdpRecipe);
        Assert.Null(rule.Dns);

        var prog = new ModProgramRouteInfo("app.exe", true, "d.txt", "proxy", false, null, null, [], "a.txt", "proxy", false, null, []);
        var (pName, autoFill, _, _, _, _, _, _, _, _, _, _, _) = prog;
        Assert.Equal("app.exe", pName);
        Assert.True(autoFill);
        Assert.False(prog.IsUnified);
    }

    [Fact]
    public void L1_FixProgress_preserves_combo_prefix_instead_of_collapsing_into_generic_recipe_row()
    {
        Sta.Run(() =>
        {
            var fix = new FixProgress();
            var steps = (ItemsControl)fix.FindName("Steps");

            fix.Start();
            fix.Add(new SiteFixStep("DNS «Google» + fake-tls", true, "открылся", RouteTry.Recipes) { Recipe = "fake-tls" });

            var rows = steps.Items.Cast<FixStepRow>().ToList();
            var single = Assert.Single(rows);
            Assert.Contains("DNS «Google» + fake-tls", single.Title);
        });
    }

    [Fact]
    public void L3_RouteAddWindow_ShowSiteRecipePick_does_not_offer_vpn_on_bot_wall()
    {
        Sta.Run(() =>
        {
            var window = new RouteAddWindow(RouteAddTab.Site, initialText: "example.com");
            window.ShowSiteRecipePick(new SiteFixResult(
                Host: "example.com",
                Steps:
                [
                    new SiteFixStep("как есть", false, "проверка на робота")
                    {
                        Report = new TargetReport
                        {
                            Host = "example.com",
                            Kind = BlockKind.None,
                            Tcp = new() { Ok = true },
                            Tls = new() { Ok = true },
                            Http = new() { Ok = true },
                            Data = new() { Ok = true, StatusCode = 403, BotWall = true },
                        },
                    },
                ],
                Applied: null,
                NeedsRestart: false,
                Summary: "Сайт отвечает проверкой на робота."));

            var fix = (FixProgress)window.FindName("SiteFix");
            var actionBtn = (Button)fix.FindName("PlateAction");
            Assert.Equal(Visibility.Collapsed, actionBtn.Visibility);
        });
    }

    [Fact]
    public void L6_TrayMenu_rebuilds_mod_items_when_OnClick_delegate_changes()
    {
        Sta.Run(() =>
        {
            var menu = new TrayMenu(() => { }, _ => { }, () => { }, _ => { });
            int firstHits = 0;
            int secondHits = 0;

            menu.RenderModItems([new RegisteredTrayItem("m1", "Mod", new ModTrayItem("act", "Action", () => firstHits++), null)]);
            menu.RenderModItems([new RegisteredTrayItem("m1", "Mod", new ModTrayItem("act", "Action", () => secondHits++), null)]);

            var panel = (StackPanel)menu.FindName("ModItems");
            var button = Assert.Single(panel.Children.OfType<Button>());
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Equal(0, firstHits);
            Assert.Equal(1, secondHits);
            menu.Close();
        });
    }
}

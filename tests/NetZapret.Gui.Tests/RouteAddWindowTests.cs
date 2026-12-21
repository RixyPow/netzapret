using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Gui.Views;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Gui.Tests;

public sealed class RouteAddWindowTests
{
    [Fact]
    public void RouteAddWindow_switches_between_all_three_tabs()
    {
        Sta.Run(() =>
        {
            var window = new RouteAddWindow(RouteAddTab.Site);

            Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("SitePanel")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((UIElement)window.FindName("ProgramPanel")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((UIElement)window.FindName("FilePanel")).Visibility);

            ((RadioButton)window.FindName("TabProgram")).IsChecked = true;
            Assert.Equal(Visibility.Collapsed, ((UIElement)window.FindName("SitePanel")).Visibility);
            Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("ProgramPanel")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((UIElement)window.FindName("FilePanel")).Visibility);

            ((RadioButton)window.FindName("TabFile")).IsChecked = true;
            Assert.Equal(Visibility.Collapsed, ((UIElement)window.FindName("SitePanel")).Visibility);
            Assert.Equal(Visibility.Collapsed, ((UIElement)window.FindName("ProgramPanel")).Visibility);
            Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("FilePanel")).Visibility);

            window.Close();
        });
    }

    [Fact]
    public void RouteAddWindow_counts_sites_and_subnets_on_first_tab()
    {
        Sta.Run(() =>
        {
            var window = new RouteAddWindow(
                RouteAddTab.Site,
                initialText: "example.com\n203.0.113.0/24",
                folder: "Работа");

            var confirm = (Button)window.FindName("Confirm");
            var hostListPanel = (UIElement)window.FindName("HostListPanel");
            var separate = (ToggleButton)window.FindName("SeparateRulesCheck");
            var toSite = (ToggleButton)window.FindName("ToSite");
            var posTop = (RadioButton)window.FindName("SitePosTop");

            // По умолчанию: «Сводить к сайту» выкл., позиция «В начало», 2+ записи → единый hostlist.
            Assert.False(toSite.IsChecked);
            Assert.True(posTop.IsChecked);
            Assert.Equal(Visibility.Visible, hostListPanel.Visibility);
            Assert.False(separate.IsChecked);
            Assert.True(confirm.IsEnabled);
            Assert.Equal("Создать список", confirm.Content);
            Assert.Equal("Работа", ((TextBox)window.FindName("FolderBox")).Text);

            // Переключение «Отдельными правилами» возвращает прежний счётчик правил.
            separate.IsChecked = true;
            separate.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal("Добавить 2", confirm.Content);

            window.Close();
        });
    }

    [Fact]
    public void RouteAddWindow_shows_desync_recipe_and_autopick_only_for_desync_mode()
    {
        Sta.Run(() =>
        {
            var window = new RouteAddWindow(RouteAddTab.Site);

            var desyncRow = (UIElement)window.FindName("SiteDesyncRow");
            var autoPick = (Button)window.FindName("SiteAutoPickButton");
            var listBox = (TextBox)window.FindName("ListBox");
            var siteDesync = (RadioButton)window.FindName("SiteDesync");
            var siteVpn = (RadioButton)window.FindName("SiteVpn");

            Assert.Equal(Visibility.Collapsed, desyncRow.Visibility);

            siteDesync.IsChecked = true;
            Assert.Equal(Visibility.Visible, desyncRow.Visibility);
            Assert.False(autoPick.IsEnabled);

            // Только подсеть — автоподбор рецепта по домену недоступен.
            listBox.Text = "203.0.113.0/24";
            Assert.False(autoPick.IsEnabled);

            // Полная ссылка с доменом — автоподбор активен.
            listBox.Text = "https://open.spotify.com/desktop/auth/success";
            Assert.True(autoPick.IsEnabled);

            // Смена пути на VPN прячет строку рецепта.
            siteVpn.IsChecked = true;
            Assert.Equal(Visibility.Collapsed, desyncRow.Visibility);

            window.Close();
        });
    }

    [Fact]
    public void RouteAddWindow_applies_picked_desync_recipe_and_updates_summary()
    {
        Sta.Run(() =>
        {
            var window = new RouteAddWindow(RouteAddTab.Site, initialText: "example.com");

            ((RadioButton)window.FindName("SiteDesync")).IsChecked = true;

            var result = new SiteFixResult(
                Host: "example.com",
                Steps: [new SiteFixStep("рецепт «Наложение приветствием 4pda»", true, "открывается", RouteTry.Recipes, "Наложение приветствием 4pda")],
                Applied: null,
                NeedsRestart: true,
                Summary: "example.com открывается с рецептом «Наложение приветствием 4pda».",
                Recipe: "Наложение приветствием 4pda",
                Found: RoutingMode.Desync,
                RecipeId: "seqovl-4pda");

            window.ShowSiteRecipePick(result);

            var recipeButton = (Button)window.FindName("SiteRecipeButton");
            Assert.Equal("Наложение приветствием 4pda", recipeButton.Content);

            // Переключение на «Через VPN» при неудаче десинка через кнопку плашки итога.
            var failed = new SiteFixResult(
                Host: "example.com",
                Steps: [new SiteFixStep("как есть (напрямую)", false, "режут по адресу")],
                Applied: null,
                NeedsRestart: false,
                Summary: "example.com режут по адресу — десинк это не снимет.",
                Advice: "Выберите путь «Через VPN».");

            window.ShowSiteRecipePick(failed);

            var siteFix = (FixProgress)window.FindName("SiteFix");
            var plateAction = (Button)siteFix.FindName("PlateAction");
            Assert.Equal(Visibility.Visible, plateAction.Visibility);
            Assert.Equal("Выбрать «Через VPN»", plateAction.Content);

            plateAction.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.True(((RadioButton)window.FindName("SiteVpn")).IsChecked);

            window.Close();
        });
    }

    [Fact]
    public void RouteAddWindow_inspects_txt_file_and_switches_to_site_tab()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nz-add-list-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, "one.example.org\ntwo.example.net\n");

        try
        {
            Sta.Run(() =>
            {
                var window = new RouteAddWindow(RouteAddTab.File);
                window.InspectFile(path);

                Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("SitePanel")).Visibility);
                Assert.Contains("one.example.org", ((TextBox)window.FindName("ListBox")).Text);
                Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("HostListPanel")).Visibility);
                Assert.Equal("Создать список", ((Button)window.FindName("Confirm")).Content);

                window.Close();
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RouteAddWindow_inspects_yaml_routes_file_and_shows_preview()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nz-add-rules-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path,
            "rules:\n"
            + "  - match: domain\n"
            + "    value: \"*.nz-test-preview-domain.invalid\"\n"
            + "    mode: proxy\n");

        try
        {
            Sta.Run(() =>
            {
                var window = new RouteAddWindow(RouteAddTab.File);
                window.InspectFile(path);

                Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("FilePreviewCard")).Visibility);
                Assert.NotNull(window.FileFullRules);
                Assert.Single(window.FileFullRules!);
                Assert.True(((Button)window.FindName("Confirm")).IsEnabled);
                Assert.Equal("Загрузить", ((Button)window.FindName("Confirm")).Content);

                window.Close();
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RouteOrderWindow_loads_and_has_cancel_button()
    {
        Sta.Run(() =>
        {
            var window = new RouteOrderWindow();
            Assert.NotNull(window.FindName("Order"));
            window.Close();
        });
    }

    [Fact]
    public void RoutesSettingsWindow_shows_tools_section_when_actions_passed()
    {
        Sta.Run(() =>
        {
            RouteOrderBy? changedTo = null;
            var actions = new RoutesSettingsActions(
                CurrentOrder: RouteOrderBy.Catalog,
                OnOrderChanged: o => changedTo = o,
                IsAllExpanded: () => false,
                OnToggleAllFolders: () => true,
                OnCreateFolder: () => { },
                OnReload: () => { },
                OnOpenOrder: _ => { },
                OnSaveRoutes: _ => { },
                OnLoadRoutes: _ => { },
                OrderSummary: "10 правил",
                SaveSummary: "Своих маршрутов: 2.");

            var withActions = new RoutesSettingsWindow(actions);
            Assert.Equal(Visibility.Visible, ((UIElement)withActions.FindName("ToolsSection")).Visibility);

            var sort = (ComboBox)withActions.FindName("SortBox");
            sort.SelectedIndex = (int)RouteOrderBy.Name;
            Assert.Equal(RouteOrderBy.Name, changedTo);
            withActions.Close();

            var plain = new RoutesSettingsWindow();
            Assert.Equal(Visibility.Collapsed, ((UIElement)plain.FindName("ToolsSection")).Visibility);
            plain.Close();
        });
    }

    [Fact]
    public void RoutesView_exposes_simplified_header_and_programs_filter()
    {
        Sta.Run(() =>
        {
            var view = new RoutesView();

            Assert.NotNull(view.FindName("SettingsButton"));
            Assert.NotNull(view.FindName("AddRuleButton"));
            Assert.NotNull(view.FindName("FilterPrograms"));
            Assert.NotNull(view.FindName("CountPrograms"));

            // Убранные элементы не должны возвращаться в разметку.
            Assert.Null(view.FindName("Sort"));
            Assert.Null(view.FindName("ExpandButton"));
            Assert.Null(view.FindName("ReloadButton"));
            Assert.Null(view.FindName("OrderPanel"));
            Assert.Null(view.FindName("ExportButton"));
        });
    }

    [Fact]
    public void RouteAddWindow_does_not_offer_direct_when_our_syn_section_blocks_site()
    {
        Sta.Run(() =>
        {
            var window = new RouteAddWindow(RouteAddTab.Site, initialText: "discord.com");
            ((RadioButton)window.FindName("SiteDesync")).IsChecked = true;

            var ours = new SiteFixResult(
                Host: "discord.com",
                Steps:
                [
                    new SiteFixStep("как есть (десинк)", false, "порт 443 закрыт"),
                    new SiteFixStep("мимо десинка", true, "соединение встаёт", RouteTry.Around),
                ],
                Applied: null,
                NeedsRestart: false,
                Summary: "discord.com закрывает наш десинк — «напрямую» тут не поможет.",
                Advice: "Выключите часть с IP fallback.",
                Ours: "discord.com (IP fallback)");

            window.ShowSiteRecipePick(ours);

            var siteFix = (FixProgress)window.FindName("SiteFix");
            var plateAction = (Button)siteFix.FindName("PlateAction");
            var plateHead = (TextBlock)siteFix.FindName("PlateHead");
            Assert.Equal(Visibility.Collapsed, plateAction.Visibility);
            Assert.Contains("Закрывает наш десинк", plateHead.Text);

            // А если сайт действительно открывается напрямую — кнопка «Выбрать „Напрямую“» показывается и работает.
            var direct = new SiteFixResult(
                Host: "example.com",
                Steps:
                [
                    new SiteFixStep("как есть (десинк)", false, "DPI по TLS"),
                    new SiteFixStep("напрямую", true, "открывается", RouteTry.Direct),
                ],
                Applied: null,
                NeedsRestart: false,
                Summary: "example.com открывается напрямую, а десинк ему мешал.",
                Advice: "Переключите путь на «Напрямую».",
                Found: RoutingMode.Direct);

            window.ShowSiteRecipePick(direct);
            Assert.Equal(Visibility.Visible, plateAction.Visibility);
            Assert.Equal("Выбрать «Напрямую»", plateAction.Content);
            plateAction.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.True(((RadioButton)window.FindName("SiteDirect")).IsChecked);

            window.Close();
        });
    }

    [Fact]
    public void SiteFix_OfferMessage_describes_dns_relay_and_direct_accurately()
    {
        var dnsRes = new SiteFixResult("example.com", [], RoutingMode.Direct, true, "", Dns: "direct:1.1.1.1", DnsLabel: "Cloudflare");
        Assert.Equal("DNS «Cloudflare» для example.com", SiteFix.OfferMessage(dnsRes));

        var relayRes = new SiteFixResult("claude.ai", [], RoutingMode.Direct, true, "", Special: RouteSpecial.RelayPin, PinSource: "Comss");
        Assert.Equal("Пин посредника для claude.ai", SiteFix.OfferMessage(relayRes));

        var directRes = new SiteFixResult("sub.example.com", [], RoutingMode.Direct, true, "");
        Assert.Equal("Маршрут для sub.example.com: напрямую", SiteFix.OfferMessage(directRes));

        var proxyRes = new SiteFixResult("example.org", [], RoutingMode.Proxy, true, "");
        Assert.Equal("Маршрут для example.org: через VPN", SiteFix.OfferMessage(proxyRes));

        var desyncRes = new SiteFixResult("modrinth.com", [], RoutingMode.Desync, true, "", Recipe: "Наложение 4pda");
        Assert.Equal("Маршрут для modrinth.com: десинк, Наложение 4pda", SiteFix.OfferMessage(desyncRes));
    }

    [Fact]
    public void SiteFix_Show_renders_relay_pin_unapplied_dns_warn_and_direct_restart_honestly()
    {
        Sta.Run(() =>
        {
            var fix = new FixProgress();
            var head = (TextBlock)fix.FindName("PlateHead");
            var note = (TextBlock)fix.FindName("PlateNote");
            var glyph = (TextBlock)fix.FindName("PlateGlyph");

            // Пин посредника не должен маскироваться под «Записан маршрут напрямую».
            var relay = new SiteFixResult(
                Host: "claude.ai",
                Steps: [new SiteFixStep("посредник Comss 1.2.3.4", true, "ответ 200", RouteTry.RelayPin)],
                Applied: RoutingMode.Direct,
                NeedsRestart: false,
                Summary: "Прибито через Comss.",
                Found: RoutingMode.Direct,
                Special: RouteSpecial.RelayPin,
                PinSource: "Comss");

            SiteFix.Show(relay, fix);
            Assert.Contains("Прибито через посредника Comss", head.Text);
            Assert.Contains("Действует уже сейчас", note.Text);
            Assert.Equal(FixProgress.Glyphs.Ok, glyph.Text);

            // Неприменимый DNS показывается жёлтым предупреждением, а не красной ошибкой.
            var unappliedDns = new SiteFixResult(
                Host: "image.tmdb.org",
                Steps: [new SiteFixStep("DNS Cloudflare", true, "даёт 1.2.3.4", RouteTry.Dns)],
                Applied: null,
                NeedsRestart: false,
                Summary: "Через Cloudflare открывается.",
                Advice: "Включите DNS-движок на вкладке DNS.",
                Dns: "direct:1.1.1.1",
                DnsLabel: "Cloudflare");

            SiteFix.Show(unappliedDns, fix);
            Assert.Equal(FixProgress.Glyphs.Warning, glyph.Text);
            Assert.Contains("С DNS «Cloudflare» сайт открывается", head.Text);
            Assert.Contains("Включите DNS-движок", note.Text);

            // Direct с NeedsRestart == true честно предупреждает о перезапуске.
            var directRestart = new SiteFixResult(
                Host: "sub.example.com",
                Steps: [new SiteFixStep("напрямую", true, "открывается", RouteTry.Direct)],
                Applied: RoutingMode.Direct,
                NeedsRestart: true,
                Summary: "Открывается напрямую.",
                Found: RoutingMode.Direct);

            SiteFix.Show(directRestart, fix);
            Assert.Contains("напрямую", head.Text);
            Assert.Contains("после перезапуска движков", note.Text);
        });
    }

    [Fact]
    public void PathWindow_ShowPick_syncs_picked_route_with_dns_and_shows_warn_for_unapplied_dns_or_ours()
    {
        Sta.Run(() =>
        {
            var settings = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                SubscriptionUrl = "https://panel.example/sub",
                DirectDnsServer = "77.88.8.8",
                TunnelDnsServer = "1.1.1.1",
            }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

            var window = new PathWindow(
                title: "TMDB",
                current: PathPick.Proxy,
                pool: null,
                defaultLabel: null,
                canRecipe: true,
                desyncNote: string.Empty,
                pools: null,
                dns: null,
                dnsSettings: settings,
                defaultRouteMode: RoutingMode.Direct,
                routerAddress: "192.168.31.1");

            // Автоподбор нашёл рабочий DNS при пути Direct: окно должно синхронизировать Picked с Found.
            var dnsPick = new SiteFixResult(
                Host: "image.tmdb.org",
                Steps: [new SiteFixStep("DNS Cloudflare", true, "даёт 1.2.3.4", RouteTry.Dns)],
                Applied: null,
                NeedsRestart: true,
                Summary: "Открывается с Cloudflare.",
                Found: RoutingMode.Direct,
                Dns: "direct:1.1.1.1",
                DnsLabel: "Cloudflare");

            window.ShowPick(dnsPick);
            Assert.Equal(PathPick.Direct, window.Picked);
            Assert.Equal("direct:1.1.1.1", window.SelectedDns);

            // Неприменимый DNS (Found == null) — жёлтое предупреждение, не красная ошибка.
            var fix = (FixProgress)window.FindName("Fix");
            var glyph = (TextBlock)fix.FindName("PlateGlyph");
            var head = (TextBlock)fix.FindName("PlateHead");

            var unappliedDns = new SiteFixResult(
                Host: "image.tmdb.org",
                Steps: [new SiteFixStep("DNS Cloudflare", true, "даёт 1.2.3.4", RouteTry.Dns)],
                Applied: null,
                NeedsRestart: false,
                Summary: "Через Cloudflare открывается.",
                Advice: "Выключите «Игнорировать DNS в маршрутах».",
                Dns: "direct:1.1.1.1",
                DnsLabel: "Cloudflare");

            window.ShowPick(unappliedDns);
            Assert.Equal(FixProgress.Glyphs.Warning, glyph.Text);
            Assert.Contains("С DNS «Cloudflare» сайт открывается", head.Text);

            // Наша SYN-секция — жёлтое предупреждение с именем секции, а не красное «не открылся».
            var ours = new SiteFixResult(
                Host: "discord.com",
                Steps: [new SiteFixStep("как есть (десинк)", false, "порт 443 закрыт")],
                Applied: null,
                NeedsRestart: false,
                Summary: "Закрывает наша секция.",
                Advice: "Выключите часть с IP fallback.",
                Ours: "discord.com (IP fallback)");

            window.ShowPick(ours);
            Assert.Equal(FixProgress.Glyphs.Warning, glyph.Text);
            Assert.Contains("закрывает наш десинк", head.Text);

            window.Close();
        });
    }

    [Fact]
    public void SiteFix_and_PathWindow_render_combo_dns_desync_and_service_pin_with_recipe()
    {
        var dnsDesyncSteps = new[]
        {
            new SiteFixStep("другой DNS", false, "проверено новых адресов: 1 — ни один не открыл", RouteTry.Dns),
            new SiteFixStep("DNS прямой DNS (Google · 8.8.4.4) (57.144.34.34) + рецепт «Наложение 4pda»", true, "ответ 301", RouteTry.Recipes, "Наложение 4pda"),
        };

        var dnsCombo = new SiteFixResult(
            Host: "instagram.com",
            Steps: dnsDesyncSteps,
            Applied: RoutingMode.Desync,
            NeedsRestart: true,
            Summary: "Открывается с DNS и рецептом.",
            Recipe: "Наложение 4pda",
            Found: RoutingMode.Desync,
            RecipeId: "seqovl-4pda",
            Dns: "direct",
            DnsLabel: "прямой DNS (Google · 8.8.4.4)");

        Assert.Equal("DNS «прямой DNS (Google · 8.8.4.4)» + десинк (Наложение 4pda) для instagram.com", SiteFix.OfferMessage(dnsCombo));

        var servicePinWithRecipe = new SiteFixResult(
            Host: "instagram.com",
            Steps: [new SiteFixStep("пин сервиса 163.70.151.174 + рецепт «Наложение 4pda»", true, "ответ 301", RouteTry.Recipes, "Наложение 4pda")],
            Applied: RoutingMode.Desync,
            NeedsRestart: true,
            Summary: "Открывается с пином сервиса.",
            Recipe: "Наложение 4pda",
            Found: RoutingMode.Desync,
            RecipeId: "seqovl-4pda",
            Special: RouteSpecial.ServicePin,
            PinSource: "instagram");

        Assert.Equal("Пин сервиса + десинк (Наложение 4pda) для instagram.com", SiteFix.OfferMessage(servicePinWithRecipe));

        var servicePinPreset = servicePinWithRecipe with { Recipe = null, RecipeId = null, NeedsRestart = false };
        Assert.Equal("Пин сервиса для instagram.com", SiteFix.OfferMessage(servicePinPreset));

        Sta.Run(() =>
        {
            var fix = new FixProgress();
            var head = (TextBlock)fix.FindName("PlateHead");
            var note = (TextBlock)fix.FindName("PlateNote");

            SiteFix.Show(dnsCombo, fix);
            Assert.Contains("DNS «прямой DNS (Google · 8.8.4.4)» + десинк («Наложение 4pda»)", head.Text);
            Assert.DoesNotContain("без смены пути", note.Text);

            SiteFix.Show(servicePinWithRecipe, fix);
            Assert.Contains("Записан пин сервиса для instagram.com (рецепт «Наложение 4pda»)", head.Text);
            Assert.Contains("после перезапуска движков", note.Text);

            SiteFix.Show(servicePinPreset, fix);
            Assert.Contains("Записан пин сервиса для instagram.com", head.Text);
            Assert.Contains("Действует уже сейчас", note.Text);

            var settings = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                SubscriptionUrl = "https://panel.example/sub",
                DirectDnsServer = "8.8.4.4",
                TunnelDnsServer = "8.8.4.4",
            }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

            var solution = new PinSolution
            {
                Id = "instagram",
                Name = "Instagram",
                Desync = true,
                Pins = [new PinSolutionGroup(["163.70.151.174"], ["instagram.com", "www.instagram.com"])],
            };

            var window = new PathWindow(
                title: "Instagram",
                current: PathPick.Proxy,
                pool: null,
                defaultLabel: null,
                canRecipe: true,
                desyncNote: string.Empty,
                pools: null,
                specials: new PathSpecials { Solution = solution },
                dns: "tunnel",
                dnsSettings: settings,
                defaultRouteMode: RoutingMode.Desync);

            window.ShowPick(dnsCombo with { Applied = null });
            Assert.Equal(PathPick.Desync, window.Picked);
            Assert.Equal("direct", window.SelectedDns);
            Assert.Equal("seqovl-4pda", window.FoundRecipe);
            var winFix = (FixProgress)window.FindName("Fix");
            var winHead = (TextBlock)winFix.FindName("PlateHead");
            Assert.Contains("DNS «прямой DNS (Google · 8.8.4.4)» + десинк («Наложение 4pda»)", winHead.Text);

            window.ShowPick(servicePinWithRecipe with { Applied = null });
            Assert.Equal(PathPick.ServicePin, window.Picked);
            Assert.Equal("seqovl-4pda", window.FoundRecipe);
            Assert.Contains("пином сервиса и рецептом «Наложение 4pda»", winHead.Text);

            window.Close();
        });
    }

    [Fact]
    public void CheckView_ApplyFixOutcome_updates_stale_row_to_open_and_preserves_fix_details()
    {
        Sta.Run(() =>
        {
            var view = new CheckView();

            var staleReport = new TargetReport
            {
                Host = "vencord.dev",
                Service = "Discord · Клиент",
                Addresses = ["188.114.97.1"],
                Answered = "188.114.97.1",
                Tcp = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(17) },
                Tls = new() { Ok = false, Detail = "нет ответа за 4 с" },
                Http = new() { Ok = false },
                Data = new() { Ok = false },
                Kind = BlockKind.TlsDpi,
            };

            var staleRow = new CheckRow
            {
                Report = staleReport,
                Host = "vencord.dev",
                Title = "Discord",
                Mark = string.Empty,
                MarkShown = Visibility.Collapsed,
                Tcp = "ок",
                Tls = "нет",
                Http = "—",
                Data = "—",
                Verdict = "DPI по TLS",
                Why = "нет ответа за 4 с",
                WhyShown = Visibility.Visible,
                Bypass = string.Empty,
                Warning = string.Empty,
                Section = string.Empty,
                Remedy = "Десинк.",
                Actionable = true,
                Status = "Недоступен",
                StatusInk = Brushes.Red,
                StatusWordInk = Brushes.Red,
                StatusTint = Brushes.Transparent,
                Latency = "—",
                LatencyInk = Brushes.Black,
                Route = "десинк",
                RouteGlyph = "\uE9E9",
                RouteInk = Brushes.Black,
                RouteTip = "Десинк",
                Network = "Cloudflare",
                Brief = "DPI по TLS",
                Explain = "DPI по TLS.",
            };

            var freshReport = new TargetReport
            {
                Host = "vencord.dev",
                Addresses = ["188.114.97.1"],
                Answered = "188.114.97.1",
                Tcp = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(15) },
                Tls = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(42) },
                Version = "1.3",
                Http = new() { Ok = false },
                Data = new() { Ok = true, Received = 4096, StatusCode = 200 },
                Kind = BlockKind.None,
            };

            var fixResult = new SiteFixResult(
                Host: "vencord.dev",
                Steps:
                [
                    new SiteFixStep("как есть (десинк)", true, "доступен, 188.114.97.1", Report: freshReport),
                    new SiteFixStep("ресурсы страницы", true, "сторонних ресурсов на странице нет"),
                ],
                Applied: null,
                NeedsRestart: false,
                Summary: "vencord.dev открывается как есть (десинк) — маршрут менять незачем.");

            var updated = view.ApplyFixOutcome(staleRow, fixResult, DesyncBypass.None);

            // Строка должна стать зелёной «Доступен», а не спорить с итогом подбора.
            Assert.NotSame(staleRow, updated);
            Assert.Equal("Доступен", updated.Status);
            Assert.Equal(BlockKind.None, updated.Report.Kind);
            Assert.Equal("Discord · Клиент", updated.Report.Service);
            Assert.Equal("Discord", updated.Title);
            Assert.False(updated.Actionable);
            Assert.Equal(2, updated.FixLines.Count);
            Assert.Contains("открывается как есть", updated.FixSummary);
            Assert.Equal(Visibility.Collapsed, updated.RevealShown);

            // Если подбор записал точечный DNS — кнопка «Показать в „Маршрутах“» должна появиться.
            var dnsFix = new SiteFixResult(
                Host: "vencord.dev",
                Steps:
                [
                    new SiteFixStep("как есть (десинк)", false, "DPI по TLS", Report: staleReport),
                    new SiteFixStep("DNS Cloudflare", true, "даёт 1.2.3.4", RouteTry.Dns),
                ],
                Applied: RoutingMode.Desync,
                NeedsRestart: true,
                Summary: "Записан точечный DNS.",
                Found: RoutingMode.Desync,
                Dns: "direct:1.1.1.1",
                DnsLabel: "Cloudflare");

            var updatedDns = view.ApplyFixOutcome(staleRow, dnsFix, DesyncBypass.None);
            Assert.Equal(Visibility.Visible, updatedDns.RevealShown);
            Assert.Equal(2, updatedDns.FixLines.Count);
        });
    }

    [Fact]
    public void RouteAddWindow_hides_hostlist_options_for_single_domain_and_validates_manual_list_name()
    {
        Sta.Run(() =>
        {
            var window = new RouteAddWindow(RouteAddTab.Site, initialText: "bm1.osu.ppy.sh");
            var hostListPanel = (UIElement)window.FindName("HostListPanel");
            var confirm = (Button)window.FindName("Confirm");
            var listBox = (TextBox)window.FindName("ListBox");
            var listNameBox = (TextBox)window.FindName("ListNameBox");

            // Один домен — быстрое одиночное правило без панели списка.
            Assert.Equal(Visibility.Collapsed, hostListPanel.Visibility);
            Assert.Equal("Добавить 1", confirm.Content);

            // Добавляем второй домен — включается режим hostlist.
            listBox.Text = "bm1.osu.ppy.sh\nosu.ppy.sh";
            Assert.Equal(Visibility.Visible, hostListPanel.Visibility);
            Assert.Equal("Создать список", confirm.Content);

            // Невалидное имя файла списка (слэш / путь) блокирует кнопку подтверждения.
            listNameBox.Text = "../evil";
            Assert.False(confirm.IsEnabled);

            listNameBox.Text = "osu-maps";
            Assert.True(confirm.IsEnabled);

            window.Close();
        });
    }

    [Fact]
    public void RouteOrderWindow_edits_mode_and_dns_and_autofixes_shadowing_conflicts()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nz-order-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var settingsPath = Path.Combine(dir, "netzapret.json");

            var userFile = UserRulesFile.Load(rulesPath);
            userFile.Set(MatchKind.Domain, "*.osu.ppy.sh", RoutingMode.Proxy);
            userFile.Set(MatchKind.Domain, "*.bm1.osu.ppy.sh", RoutingMode.Direct);
            userFile.Save();

            static RuleEngine BuildEngine(AppSettings _, UserRulesFile f) =>
                new(new RuleSet
                {
                    DefaultMode = RoutingMode.Direct,
                    Rules = f.Entries.Select((e, i) => new RoutingRule
                    {
                        Match = e.Match,
                        Value = e.Value,
                        Mode = e.Mode,
                        Dns = e.Dns,
                        Server = e.Server,
                        Recipe = e.Recipe,
                        Ordinal = i,
                        Source = RuleSource.User,
                    }).ToList(),
                });

            Sta.Run(() =>
            {
                int callbacks = 0;
                var window = new RouteOrderWindow(
                    initialEngine: null,
                    onReordered: () => callbacks++,
                    rulesPath: rulesPath,
                    settingsPath: settingsPath,
                    reloadEngine: BuildEngine);

                var banner = (UIElement)window.FindName("ConflictBanner");
                var autoFixBtn = (Button)window.FindName("AutoFixButton");
                var orderList = (ItemsControl)window.FindName("Order");

                Assert.True(window.ShadowReport.HasConflicts);
                Assert.Equal(Visibility.Visible, banner.Visibility);
                Assert.Equal(Visibility.Visible, autoFixBtn.Visibility);

                // Нажимаем «Автопочинка» — поддомен поднимается выше родителя, баннер исчезает.
                autoFixBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.False(window.ShadowReport.HasConflicts);
                Assert.Equal(Visibility.Collapsed, banner.Visibility);
                Assert.True(callbacks >= 1);

                var afterFix = UserRulesFile.Load(rulesPath);
                Assert.Equal("*.bm1.osu.ppy.sh", afterFix.Entries[0].Value);
                Assert.Equal("*.osu.ppy.sh", afterFix.Entries[1].Value);

                // Интерактивная смена DNS и режима в строке сохраняется на диск.
                var firstRow = Assert.IsType<RuleRow>(orderList.Items[0]);
                window.ApplyDnsChange(firstRow, DnsProfiles.Direct);
                var afterDns = UserRulesFile.Load(rulesPath);
                Assert.Equal(DnsProfiles.Direct, afterDns.Entries[0].Dns);

                var updatedFirstRow = Assert.IsType<RuleRow>(orderList.Items[0]);
                window.ApplyModeChange(updatedFirstRow, RoutingMode.Desync);
                var afterMode = UserRulesFile.Load(rulesPath);
                Assert.Equal(RoutingMode.Desync, afterMode.Entries[0].Mode);
                // Смена режима сохраняет точечный DNS правила.
                Assert.Equal(DnsProfiles.Direct, afterMode.Entries[0].Dns);

                window.Close();
            });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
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

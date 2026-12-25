using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Gui;
using NetZapret.Gui.Views;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Проверки честной индикации dnsLeakGuard, разделения DNS-движка в «Десинке»
/// и выбора per-rule DNS в PathWindow.
/// </summary>
public sealed class DnsPlusUiTests
{
    [Fact]
    public void DnsView_shows_honest_inactive_dnsLeakGuard_when_DesyncOnly_disables_DNS_engine()
    {
        Sta.Run(() =>
        {
            var view = new DnsView();
            var showLeakGuard = typeof(DnsView).GetMethod("ShowDnsLeakGuard", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var desyncOff = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                DnsLeakGuard = true,
                DnsEngineInDesync = false,
            }.With(new EngineChoice { Desync = true, Tunnel = false });

            showLeakGuard.Invoke(view, [desyncOff]);

            var word = (TextBlock)view.FindName("DnsLeakGuardWord");
            var hint = (TextBlock)view.FindName("DnsLeakGuardHint");
            var toggle = (ToggleButton)view.FindName("DnsLeakGuardSwitch");

            Assert.Equal("неактивно", word.Text);
            Assert.Equal(Visibility.Visible, hint.Visibility);
            Assert.Contains("НСДИ", hint.Text);
            Assert.True(toggle.Opacity < 0.8);

            var desyncOn = desyncOff with { DnsEngineInDesync = true };
            showLeakGuard.Invoke(view, [desyncOn]);

            Assert.Equal("вкл.", word.Text);
            Assert.Equal(Visibility.Collapsed, hint.Visibility);
            Assert.Equal(1.0, toggle.Opacity);
        });
    }

    [Fact]
    public void PathWindow_provides_five_dns_modes_resolver_combo_and_custom_route_toggle()
    {
        Sta.Run(() =>
        {
            var settings = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                SubscriptionUrl = "https://panel.example/sub",
                DnsServer = "8.8.4.4",
                DirectDnsServer = "77.88.8.8",
                TunnelDnsServer = "1.1.1.1",
            }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

            var window = new PathWindow(
                title: "Proton",
                current: PathPick.Proxy,
                pool: null,
                defaultLabel: null,
                canRecipe: true,
                desyncNote: string.Empty,
                pools: null,
                dns: null,
                dnsSettings: settings,
                defaultRouteMode: RoutingMode.Proxy,
                routerAddress: "192.168.31.1");

            var row = (Border)window.FindName("DnsRuleRow");
            var expander = (Expander)window.FindName("DnsRuleExpander");
            var summary = (TextBlock)window.FindName("DnsRuleSummary");
            var modeChoice = (ComboBox)window.FindName("DnsRuleChoice");
            var customRow = (Grid)window.FindName("DnsCustomRow");
            var picker = (ResolverPicker)window.FindName("DnsResolverPicker");
            var resolverLabel = (TextBlock)picker.FindName("SelectedLabel");
            var directRadio = (RadioButton)window.FindName("DnsCustomDirectRadio");
            var tunnelRadio = (RadioButton)window.FindName("DnsCustomTunnelRadio");

            // По умолчанию блок DNS свёрнут, в сводке показан текущий резолвер режима (1.1.1.1).
            Assert.Equal(Visibility.Visible, row.Visibility);
            Assert.False(expander.IsExpanded);
            Assert.Equal(Visibility.Visible, summary.Visibility);
            Assert.Contains("1.1.1.1", summary.Text);
            Assert.Equal(5, modeChoice.Items.Count);
            Assert.Null(window.SelectedDns);
            Assert.Equal(Visibility.Collapsed, customRow.Visibility);

            // Повторный выбор того же резолвера НЕ переключает верхний список на «свой резолвер…».
            window.SelectResolverFromPopup("1.1.1.1");
            Assert.Equal(string.Empty, ((ComboBoxItem)modeChoice.SelectedItem).Tag as string);
            Assert.Null(window.SelectedDns);
            Assert.Equal(Visibility.Collapsed, customRow.Visibility);

            // Выбор ДРУГОГО резолвера в Popup автоматически ставит верхний в «свой резолвер…»
            // и открывает компактную строку с выбором резолвера и пути напрямую / через VPN.
            window.SelectResolverFromPopup("9.9.9.9");
            Assert.Equal("custom", ((ComboBoxItem)modeChoice.SelectedItem).Tag as string);
            Assert.Equal(Visibility.Visible, customRow.Visibility);
            Assert.True(tunnelRadio.IsChecked);
            Assert.Equal("tunnel:9.9.9.9", window.SelectedDns);
            Assert.Contains("9.9.9.9", resolverLabel.Text);

            // Переключение на «напрямую» меняет SelectedDns на direct:9.9.9.9.
            directRadio.IsChecked = true;
            directRadio.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal("direct:9.9.9.9", window.SelectedDns);

            // Переход на «прямой DNS» показывает прямой резолвер (77.88.8.8) в пункте списка и прячет строку «свой…».
            var directItem = modeChoice.Items.OfType<ComboBoxItem>().First(i => (i.Tag as string) == DnsProfiles.Direct);
            modeChoice.SelectedItem = directItem;
            Assert.Equal(DnsProfiles.Direct, window.SelectedDns);
            Assert.Contains("77.88.8.8", (string)directItem.Content);
            Assert.Equal(Visibility.Collapsed, customRow.Visibility);

            // Переход на «свой резолвер…» из «прямого DNS» сохраняет ранее активный резолвер (77.88.8.8).
            modeChoice.SelectedItem = modeChoice.Items.OfType<ComboBoxItem>().First(i => (i.Tag as string) == "custom");
            Assert.Contains("77.88.8.8", resolverLabel.Text);
            Assert.Equal(Visibility.Visible, customRow.Visibility);
            Assert.True(directRadio.IsChecked);
            Assert.Equal("direct:77.88.8.8", window.SelectedDns);

            // Выбор «DNS роутера» показывает IP роутера в пункте списка и прячет строку «свой…».
            var routerItem = modeChoice.Items.OfType<ComboBoxItem>().First(i => (i.Tag as string) == DnsProfiles.Router);
            modeChoice.SelectedItem = routerItem;
            Assert.Equal(DnsProfiles.Router, window.SelectedDns);
            Assert.Contains("192.168.31.1", (string)routerItem.Content);
            Assert.Equal(Visibility.Collapsed, customRow.Visibility);

            // При открытии окна с уже заданным точечным DNS блок сразу раскрыт.
            var withCustom = new PathWindow(
                title: "Proton",
                current: PathPick.Proxy,
                pool: null,
                defaultLabel: null,
                canRecipe: true,
                desyncNote: string.Empty,
                pools: null,
                dns: "tunnel:9.9.9.10",
                dnsSettings: settings,
                defaultRouteMode: RoutingMode.Proxy,
                routerAddress: "192.168.31.1");
            Assert.True(((Expander)withCustom.FindName("DnsRuleExpander")).IsExpanded);
            Assert.Equal(Visibility.Visible, ((Grid)withCustom.FindName("DnsCustomRow")).Visibility);
        });
    }

    [Fact]
    public void SupervisorHost_arguments_respect_DnsEngineInDesync_and_SplitDns()
    {
        var desyncWithEngine = new AppSettings
        {
            PresetName = "Universal V14 Lite",
            DnsEngineInDesync = true,
        }.With(new EngineChoice { Desync = true, Tunnel = false });

        var argsOn = SupervisorHost.BuildArguments(desyncWithEngine);
        Assert.Contains(SupervisorHost.DnsOnlySwitch, argsOn);

        var desyncWithoutEngine = desyncWithEngine with { DnsEngineInDesync = false };
        var argsOff = SupervisorHost.BuildArguments(desyncWithoutEngine);
        Assert.Contains("--no-proxy", argsOff);
        Assert.DoesNotContain(SupervisorHost.DnsOnlySwitch, argsOff);

        var hybridSplit = new AppSettings
        {
            PresetName = "Universal V14 Lite",
            SubscriptionUrl = "https://panel.example/sub",
        }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

        var argsSplit = SupervisorHost.BuildArguments(hybridSplit);
        Assert.Contains("--dns-via-auto", argsSplit);
    }

    [Fact]
    public void Search_textbox_clear_button_and_escape_key_reset_text_without_closing_dialog()
    {
        Sta.Run(() =>
        {
            var box = new TextBox
            {
                Style = (Style)Application.Current.FindResource(typeof(TextBox)),
                Width = 260,
            };
            Hint.SetSearch(box, true);
            Hint.SetClearable(box, true);
            Hint.SetText(box, "Поиск по названию, IP или тегу…");
            box.ApplyTemplate();
            box.Measure(new Size(260, 40));
            box.Arrange(new Rect(0, 0, 260, 40));
            box.UpdateLayout();

            // Каретка ввода должна стоять ровно в начале текста подсказки (с учётом встроенной лупы).
            var hint = (TextBlock)box.Template.FindName("HintText", box);
            var hintStart = hint.TranslatePoint(new Point(hint.Padding.Left, 0), box);
            var caret = box.GetRectFromCharacterIndex(0);
            Assert.Equal(caret.X, hintStart.X, 0.01);

            var searchGlyph = (TextBlock)box.Template.FindName("PART_SearchGlyph", box);
            Assert.NotNull(searchGlyph);
            Assert.Equal(Visibility.Visible, searchGlyph.Visibility);

            var clearBtn = (Button)box.Template.FindName("PART_ClearButton", box);
            Assert.NotNull(clearBtn);
            Assert.Equal(Visibility.Collapsed, clearBtn.Visibility);

            box.Text = "cloudflare";
            Assert.True(Hint.GetHasText(box));
            Assert.Equal(Visibility.Visible, clearBtn.Visibility);

            // Команда кнопки очистки очищает поле.
            Assert.True(Hint.ClearCommand.CanExecute(null, box));
            Hint.ClearCommand.Execute(null, box);
            Assert.Equal(string.Empty, box.Text);
            Assert.False(Hint.GetHasText(box));
            Assert.False(Hint.ClearCommand.CanExecute(null, box));
            Assert.Equal(Visibility.Collapsed, clearBtn.Visibility);

            // Esc при непустом тексте очищает ввод и ставит e.Handled = true (не закрывает диалог).
            box.Text = "quad9";
            var escWithText = new KeyEventArgs(Keyboard.PrimaryDevice, new DummyPresentationSource(), 0, Key.Escape)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent,
            };
            box.RaiseEvent(escWithText);
            Assert.Equal(string.Empty, box.Text);
            Assert.True(escWithText.Handled);

            // Esc при пустом тексте НЕ перехватывается.
            var escEmpty = new KeyEventArgs(Keyboard.PrimaryDevice, new DummyPresentationSource(), 0, Key.Escape)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent,
            };
            box.RaiseEvent(escEmpty);
            Assert.False(escEmpty.Handled);
        });
    }

    [Fact]
    public void PathWindow_resolver_popup_opens_upwards_with_search_and_empty_placeholder()
    {
        Sta.Run(() =>
        {
            var settings = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                SubscriptionUrl = "https://panel.example/sub",
                DnsServer = "8.8.4.4",
                DirectDnsServer = "77.88.8.8",
                TunnelDnsServer = "1.1.1.1",
            }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

            var window = new PathWindow(
                title: "Proton",
                current: PathPick.Proxy,
                pool: null,
                defaultLabel: null,
                canRecipe: true,
                desyncNote: string.Empty,
                pools: null,
                dns: null,
                dnsSettings: settings,
                defaultRouteMode: RoutingMode.Proxy);

            var modeChoice = (ComboBox)window.FindName("DnsRuleChoice");
            var picker = (ResolverPicker)window.FindName("DnsResolverPicker");
            var popup = (Popup)picker.FindName("PickerPopup");
            var list = (ItemsControl)picker.FindName("PickerList");
            var empty = (TextBlock)picker.FindName("PickerEmpty");
            var search = (TextBox)picker.FindName("PickerSearch");

            Assert.Equal(PlacementMode.Top, popup.Placement);
            // MaxHeight задаётся внутри UiScaleTransform (на PickerPopupShell), а не на внешнем Popup,
            // чтобы при масштабе > 100 % строка поиска внизу не обрезалась.
            Assert.Equal(280, picker.PopupMaxHeight);
            Assert.Equal(280, ((FrameworkElement)picker.FindName("PickerPopupShell")).MaxHeight);

            // Поиск по названию "quad" фильтрует список, не переключая верхний ComboBox.
            window.FilterResolverList("quad");
            var filteredByName = list.Items.OfType<Button>().ToList();
            Assert.NotEmpty(filteredByName);
            Assert.Equal(Visibility.Collapsed, empty.Visibility);
            Assert.Equal(string.Empty, ((ComboBoxItem)modeChoice.SelectedItem).Tag as string);
            Assert.Null(window.SelectedDns);

            // Поиск по IP "1.1.1.1" находит Cloudflare.
            window.FilterResolverList("1.1.1.1");
            Assert.Contains(list.Items.OfType<Button>(), b => (b.Tag as string) == "1.1.1.1");
            Assert.Equal(Visibility.Collapsed, empty.Visibility);

            // Если ничего не найдено — показывается заглушка «Ничего не найдено».
            window.FilterResolverList("несуществующий-dns-xyz");
            Assert.Empty(list.Items);
            Assert.Equal(Visibility.Visible, empty.Visibility);
            Assert.Equal("Ничего не найдено", empty.Text);

            // Закрытие Popup автоматически очищает строку поиска.
            typeof(ResolverPicker).GetMethod("OnPopupClosed", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(picker, [popup, EventArgs.Empty]);
            Assert.Equal(string.Empty, search.Text);
        });
    }

    [Fact]
    public void DnsView_search_filters_by_name_ip_tags_and_badges_and_collapses_empty_groups()
    {
        Sta.Run(() =>
        {
            var view = new DnsView();
            var cf = new ResolverRow
            {
                Name = "Cloudflare",
                Address = "1.1.1.1",
                Note = "быстрый, без фильтрации",
                Udp = "1.1.1.1",
                Badge = "UDP подменяют",
            };
            var yandex = new ResolverRow
            {
                Name = "Yandex",
                Address = "77.88.8.8",
                Note = "российский, быстрый",
                Udp = "77.88.8.8",
                Badge = "не тронут",
            };
            var quad9 = new ResolverRow
            {
                Name = "Quad9",
                Address = "9.9.9.9",
                Note = "без рекламы, защита",
                Udp = "9.9.9.9",
                Badge = "блокируется",
            };

            Assert.True(DnsView.MatchesResolverRow(cf, "cloud"));
            Assert.True(DnsView.MatchesResolverRow(cf, "1.1.1.1"));
            Assert.True(DnsView.MatchesResolverRow(cf, "подменяют"));
            Assert.True(DnsView.MatchesResolverRow(yandex, "российский"));
            Assert.True(DnsView.MatchesResolverRow(quad9, "рекламы"));
            Assert.False(DnsView.MatchesResolverRow(yandex, "cloudflare"));

            var popular = new ResolverGroup { Title = "Популярные", TotalCount = 2 };
            var filtering = new ResolverGroup { Title = "С фильтрацией", TotalCount = 1 };
            // Изначально категории свёрнуты.
            Assert.False(popular.IsExpanded);
            Assert.False(filtering.IsExpanded);
            var plan = new List<(ResolverGroup, IReadOnlyList<ResolverRow>)>
            {
                (popular, [cf, yandex]),
                (filtering, [quad9]),
            };

            typeof(DnsView).GetField("_fullPlan", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(view, plan);

            view.ApplyResolverFilter("9.9.9.9");
            Assert.Equal(Visibility.Collapsed, popular.GroupVisibility);
            Assert.Equal(Visibility.Visible, filtering.GroupVisibility);
            Assert.Equal("1", filtering.Count);
            Assert.Single(filtering.Rows);

            var empty = (TextBlock)view.FindName("ResolverSearchEmpty");
            Assert.Equal(Visibility.Collapsed, empty.Visibility);

            view.ApplyResolverFilter("несуществующий-резолвер-xyz");
            Assert.Equal(Visibility.Visible, empty.Visibility);
            Assert.Equal(Visibility.Collapsed, popular.GroupVisibility);
            Assert.Equal(Visibility.Collapsed, filtering.GroupVisibility);

            view.ApplyResolverFilter(string.Empty);
            Assert.Equal(Visibility.Collapsed, empty.Visibility);
            Assert.Equal(Visibility.Visible, popular.GroupVisibility);
            Assert.Equal(2, popular.Rows.Count);
            Assert.Equal(Visibility.Visible, filtering.GroupVisibility);
            Assert.Single(filtering.Rows);
        });
    }

    [Fact]
    public void DoctorView_has_five_chain_links_with_LinkDns_and_lays_out_wide_and_narrow()
    {
        Sta.Run(() =>
        {
            var view = new DoctorView();
            var chain = (Grid)view.FindName("Chain");
            var linkProgram = (ContentControl)view.FindName("LinkProgram");
            var linkRule = (ContentControl)view.FindName("LinkRule");
            var linkPath = (ContentControl)view.FindName("LinkPath");
            var linkDns = (ContentControl)view.FindName("LinkDns");
            var linkTarget = (ContentControl)view.FindName("LinkTarget");
            var arrow3 = (UIElement)view.FindName("Arrow3");
            var arrow4 = (UIElement)view.FindName("Arrow4");

            Assert.NotNull(linkDns);
            Assert.NotNull(arrow4);
            Assert.Equal(9, chain.ColumnDefinitions.Count);

            var dnsLink = new RouteLink("\uE968", "DNS", "fakeip · Quad9 · 9.9.9.10 (VPN)", "подставной адрес (fakeip)", "Accent");
            view.ShowChain(
                new RouteLink("\uE71D", "Программа", "не задано", null, "Muted", Empty: true),
                new RouteLink("\uE8FD", "Правило", "ваше правило", "domain «*.proton.me»", "Muted"),
                new RouteLink("\uE774", "Путь", "через VPN", null, "Accent"),
                dnsLink,
                new RouteLink("\uE909", "Назначение", "proton.me:443", null, "Muted"));

            Assert.Same(dnsLink, linkDns.Content);
            Assert.Equal(Visibility.Visible, chain.Visibility);

            // Узкий режим: 3 звена в 1-м ряду (0..4), DNS -> Назначение во 2-м ряду (0..2).
            view.LayChain(narrow: true);
            Assert.Equal(0, Grid.GetRow(linkProgram));
            Assert.Equal(0, Grid.GetRow(linkRule));
            Assert.Equal(0, Grid.GetRow(linkPath));
            Assert.Equal(1, Grid.GetRow(linkDns));
            Assert.Equal(0, Grid.GetColumn(linkDns));
            Assert.Equal(1, Grid.GetRow(arrow4));
            Assert.Equal(1, Grid.GetColumn(arrow4));
            Assert.Equal(1, Grid.GetRow(linkTarget));
            Assert.Equal(2, Grid.GetColumn(linkTarget));
            Assert.Equal(Visibility.Collapsed, arrow3.Visibility);
            for (int c = 5; c < 9; c++)
                Assert.Equal(0, chain.ColumnDefinitions[c].Width.Value);

            // Широкий режим: все 5 звеньев в одном ряду (колонки 0, 2, 4, 6, 8).
            view.LayChain(narrow: false);
            Assert.Equal(0, Grid.GetRow(linkDns));
            Assert.Equal(6, Grid.GetColumn(linkDns));
            Assert.Equal(0, Grid.GetRow(arrow4));
            Assert.Equal(7, Grid.GetColumn(arrow4));
            Assert.Equal(0, Grid.GetRow(linkTarget));
            Assert.Equal(8, Grid.GetColumn(linkTarget));
            Assert.Equal(Visibility.Visible, arrow3.Visibility);
            Assert.True(chain.ColumnDefinitions[6].Width.IsStar);
            Assert.True(chain.ColumnDefinitions[8].Width.IsStar);

            Assert.Equal("Accent", DoctorView.DnsLinkKind(DnsResolutionKind.FakeIp));
            Assert.Equal("Accent", DoctorView.DnsLinkKind(DnsResolutionKind.Tunnel));
            Assert.Equal("Warn", DoctorView.DnsLinkKind(DnsResolutionKind.CustomDirect));
            Assert.Equal("Warn", DoctorView.DnsLinkKind(DnsResolutionKind.Router));
            Assert.Equal("Muted", DoctorView.DnsLinkKind(DnsResolutionKind.Direct));
            Assert.Equal("Muted", DoctorView.DnsLinkKind(DnsResolutionKind.System));
        });
    }

    [Fact]
    public void StageChain_and_FixProgress_render_enriched_dns_chip_and_note()
    {
        Sta.Run(() =>
        {
            var report = new TargetReport
            {
                Host = "example.com",
                Addresses = ["104.26.0.147"],
                Answered = "104.26.0.147",
                Tcp = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(20) },
                Tls = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(40) },
                Version = "TLS 1.3",
                Http = new() { Ok = false },
                Data = new() { Ok = true, Received = 4096, StatusCode = 200 },
                Kind = BlockKind.None,
            };

            var dnsInfo = new DnsResolutionInfo(
                DnsResolutionKind.Direct,
                "прямой",
                "Cloudflare · 1.1.1.1 (прям.)",
                "прямой DNS (раздельный): Cloudflare · 1.1.1.1 напрямую");

            var chain = new StageChain { Report = report, DnsInfo = dnsInfo };
            var main = (ItemsControl)chain.FindName("MainChain");
            var dnsChip = Assert.IsType<StageChip>(main.Items[0]);

            Assert.Equal("DNS", dnsChip.Name);
            Assert.Equal("прямой", dnsChip.Short);
            Assert.Equal(Visibility.Visible, dnsChip.ShortShown);
            Assert.Contains("Cloudflare · 1.1.1.1", dnsChip.Tip);

            var fix = new FixProgress();
            var note = (TextBlock)fix.FindName("ChainDnsNote");
            fix.ApplyDnsInfo(dnsInfo);
            Assert.Equal(Visibility.Visible, note.Visibility);
            Assert.Equal("DNS: Cloudflare · 1.1.1.1 (прям.)", note.Text);
            Assert.Equal(dnsInfo.Detail, note.ToolTip);

            fix.ApplyDnsInfo(null);
            Assert.Equal(Visibility.Collapsed, note.Visibility);
        });
    }

    [Fact]
    public void StatusView_displays_SplitDns_compact_summary_and_details_tooltip()
    {
        Sta.Run(() =>
        {
            var view = new StatusView(advanced: true);
            var dnsValue = (TextBlock)view.FindName("DnsValue");

            var split = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                SubscriptionUrl = "https://panel.example/sub",
                DirectDnsServer = "1.1.1.1",
                TunnelDnsServer = "9.9.9.10",
            }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

            view.ShowDnsValue(split);
            Assert.Equal("Split · 1.1.1.1 / 9.9.9.10", dnsValue.Text);
            var tip = Assert.IsType<string>(dnsValue.ToolTip);
            Assert.Contains("1.1.1.1", tip);
            Assert.Contains("9.9.9.10", tip);

            var desyncOff = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                DnsEngineInDesync = false,
            }.With(new EngineChoice { Desync = true, Tunnel = false });

            view.ShowDnsValue(desyncOff);
            Assert.Equal("Системный (движок выкл.)", dnsValue.Text);
        });
    }

    [Fact]
    public void RoutesView_marks_per_rule_dns_badge_tooltip_signature_and_search()
    {
        Sta.Run(() =>
        {
            var view = new RoutesView();
            Assert.NotNull(view);

            var part = new PartRow
            {
                Key = RouteKeys.Make(RouteKeys.Own, "*.proton.me"),
                Title = "proton.me",
                Detail = "свой домен",
                Mode = "через VPN",
                Color = Brushes.SteelBlue,
                Choice = 2,
                Applied = 2,
                CanRoute = true,
                CanPin = true,
                Own = true,
                Letter = "P",
            };
            var service = new ServiceRow("proton.me", [part]);
            var sigBefore = service.Signature();

            Assert.Equal(Visibility.Collapsed, part.DnsShown);

            var rules = UserRulesFile.Empty();
            rules.Set(MatchKind.Domain, "*.proton.me", RoutingMode.Proxy, dns: "tunnel:9.9.9.10");

            var settings = new AppSettings();
            RoutesView.MarkCustomDns([service], rules, settings);

            Assert.Equal("tunnel:9.9.9.10", part.DnsKey);
            Assert.Equal(Visibility.Visible, part.DnsShown);
            Assert.NotNull(part.DnsBadge);
            Assert.StartsWith("DNS: ", part.DnsBadge);
            Assert.Contains("Quad9", part.DnsBadge, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(part.DnsTip);
            Assert.Contains("9.9.9.10", part.DnsTip);
            Assert.Contains(part.DnsTip, part.ModeHint);
            Assert.NotEqual(sigBefore, service.Signature());

            var matches = typeof(RoutesView).GetMethod("Matches", BindingFlags.Static | BindingFlags.NonPublic)!;
            Assert.True((bool)matches.Invoke(null, ["proton.me", part, "quad9"])!);
            Assert.True((bool)matches.Invoke(null, ["proton.me", part, "dns"])!);
            Assert.True((bool)matches.Invoke(null, ["proton.me", part, "9.9.9.10"])!);
        });
    }

    [Fact]
    public void CheckView_details_show_dns_path_rename_spoof_label_and_annotate_fakeip_upstream()
    {
        Sta.Run(() =>
        {
            var view = new CheckView();
            var detailPane = (StackPanel)view.FindName("DetailPane");
            Assert.NotNull(detailPane.Children.OfType<StageChain>().FirstOrDefault());

            var report = new TargetReport
            {
                Host = "proton.me",
                Addresses = ["198.18.0.5"],
                Answered = "198.18.0.5",
                Tcp = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(5) },
                Tls = new() { Ok = true, Elapsed = TimeSpan.FromMilliseconds(90) },
                Version = "TLS 1.3",
                Http = new() { Ok = false },
                Data = new() { Ok = true, Received = 2048, StatusCode = 200 },
                Kind = BlockKind.None,
                Tunnelled = true,
            };

            var row = new CheckRow
            {
                Report = report,
                Host = "proton.me",
                Title = "Proton",
                Mark = "чз",
                MarkShown = Visibility.Visible,
                Tcp = "5 мс",
                Tls = "TLS 1.3",
                Http = "—",
                Data = "200",
                Verdict = "доступен",
                Why = string.Empty,
                WhyShown = Visibility.Collapsed,
                Bypass = string.Empty,
                Warning = string.Empty,
                Section = string.Empty,
                Remedy = string.Empty,
                Actionable = false,
                Status = "Доступен",
                StatusInk = Brushes.Green,
                StatusWordInk = Brushes.Black,
                StatusTint = Brushes.Transparent,
                Latency = "90 мс",
                LatencyInk = Brushes.Black,
                Route = "через VPN",
                RouteGlyph = "\uE774",
                RouteInk = Brushes.Black,
                RouteTip = "VPN",
                Network = "—",
                Brief = "—",
                Explain = "Сайт открывается.",
            };

            var dnsInfo = new DnsResolutionInfo(
                DnsResolutionKind.FakeIp,
                "fakeip",
                "fakeip · Quad9 · 9.9.9.10 (VPN)",
                "подставной адрес (fakeip) для VPN; реальный резолв: Quad9 · 9.9.9.10 (VPN)",
                UsesFakeIp: true,
                RealUpstreamLabel: "Quad9 · 9.9.9.10 (VPN)");

            var details = CheckView.DetailsOf(row, dnsInfo);

            Assert.DoesNotContain(details, d => d.Label == "DNS");
            Assert.Contains(details, d => d.Label == "Подмена DNS");
            Assert.Contains(details, d => d.Label == "DNS-путь" && d.Value == dnsInfo.Detail);
            Assert.Contains(details, d => d.Label == "Адреса" && d.Value.Contains("Quad9 · 9.9.9.10 (VPN)"));
        });
    }

    [Fact]
    public void WatchView_labels_engine_dns_upstreams_and_per_rule_dns_without_breaking_entry_rule_name()
    {
        Sta.Run(() =>
        {
            var settings = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                SubscriptionUrl = "https://panel.example/sub",
                DirectDnsServer = "1.1.1.1",
                TunnelDnsServer = "9.9.9.10",
                UseRouterForLocalZones = true,
                RouterDnsAddress = "192.168.1.1",
            }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

            var rules = UserRulesFile.Empty();
            rules.Set(MatchKind.Domain, "*.proton.me", RoutingMode.Proxy, dns: "tunnel:9.9.9.10");

            var ctx = WatchDnsContext.Build(settings, rules);

            var directCheck = new WatchEntry(
                DateTimeOffset.Now, WatchRoute.Direct, "tcp", "netzapret.exe",
                "1.1.1.1:443", "1.1.1.1:443", "#33 ip 1.1.1.1 in ipset-ru", false);
            var directRow = WatchView.BuildRow(directCheck, ctx);
            Assert.Equal("прямой DoH · Cloudflare (1.1.1.1)", directRow.RuleName);

            var tunnelDoh = new WatchEntry(
                DateTimeOffset.Now, WatchRoute.Engine, "tcp", "sing-box.exe",
                "9.9.9.10:443", "9.9.9.10:443", "движок: выход «напрямую» из туннеля или его DNS", false);
            var tunnelRow = WatchView.BuildRow(tunnelDoh, ctx);
            Assert.Contains("туннельный DoH", tunnelRow.RuleName);
            Assert.Contains("9.9.9.10", tunnelRow.RuleName);

            var routerUdp = new WatchEntry(
                DateTimeOffset.Now, WatchRoute.Engine, "udp", "sing-box.exe",
                "192.168.1.1:53", "192.168.1.1:53", "локальная сеть", false);
            var routerRow = WatchView.BuildRow(routerUdp, ctx);
            Assert.Equal("DNS роутера", routerRow.RuleName);

            var appConn = new WatchEntry(
                DateTimeOffset.Now, WatchRoute.Proxy, "tcp", "chrome.exe",
                "mail.proton.me:443", "198.18.0.10:443", "#5 domain mail.proton.me ~ *.proton.me", false);
            var appRow = WatchView.BuildRow(appConn, ctx);
            Assert.Contains(" · DNS: ", appRow.RuleName);
            Assert.Contains("Quad9", appRow.RuleName, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("#5 *.proton.me", appRow.Entry.RuleName);

            // При IgnoreRouteDns=true Наблюдение не подписывает проигнорированный per-rule DNS.
            var ignoredCtx = WatchDnsContext.Build(settings with { IgnoreRouteDns = true }, rules);
            var ignoredRow = WatchView.BuildRow(appConn, ignoredCtx);
            Assert.DoesNotContain(" · DNS: ", ignoredRow.RuleName);

            // Inline direct:<ip> регистрируется как собственный DoH-апстрим движка,
            // а при наличии RuleEngine более раннее правило без dns: затеняет нижнее правило с dns:.
            var customRules = UserRulesFile.Empty();
            customRules.Set(MatchKind.Domain, "api.example.org", RoutingMode.Direct);
            customRules.Set(MatchKind.Domain, "*.example.org", RoutingMode.Direct, dns: "direct:94.140.15.16");

            var engine = RuleSetLoader.Load("""
                mode: selective
                rules:
                  - match: domain
                    value: "api.example.org"
                    mode: direct
                  - match: domain
                    value: "*.example.org"
                    mode: direct
                    dns: "direct:94.140.15.16"
                default:
                  mode: direct
                """);

            var engineCtx = WatchDnsContext.Build(settings, customRules, engine: engine);
            Assert.True(engineCtx.TryDescribeEngineDns("sing-box.exe", "94.140.15.16", 443, out var adgDesc));
            Assert.Contains("94.140.15.16", adgDesc);
            Assert.False(engineCtx.TryDescribeRuleDns("api.example.org", out _, out _));
            Assert.True(engineCtx.TryDescribeRuleDns("www.example.org", out var wwwCompact, out var wwwFull));
            Assert.Contains("AdGuard", wwwCompact, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("94.140.15.16", wwwFull);
        });
    }

    [Fact]
    public void DnsView_unified_card_adapts_mode_tiles_engine_toggle_and_ignore_route_dns()
    {
        Sta.Run(() =>
        {
            var view = new DnsView();
            var showChosen = typeof(DnsView).GetMethod("ShowChosen", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var engineTogglePanel = (FrameworkElement)view.FindName("DnsEngineTogglePanel");
            var engineBody = (FrameworkElement)view.FindName("DnsEngineBody");
            var directTile = (RadioButton)view.FindName("DnsModeDirectTile");
            var tunnelTile = (RadioButton)view.FindName("DnsModeTunnelTile");
            var splitTile = (RadioButton)view.FindName("DnsModeSplitTile");
            var splitGrid = (FrameworkElement)view.FindName("SplitUpstreamsGrid");
            var simpleRow = (FrameworkElement)view.FindName("SimpleResolverRow");
            var ignoreSwitch = (ToggleButton)view.FindName("IgnoreRouteDnsSwitch");
            var countWord = (TextBlock)view.FindName("RouteDnsCountWord");
            var advancedSummary = (TextBlock)view.FindName("DnsAdvancedSummary");

            // Гибрид + Раздельный: нет мёртвого тумблера DNS-движка, видны 3 колонки Split, плитка «Раздельный» выбрана.
            var hybridSplit = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                WarpEnabled = true,
                DnsServer = "1.1.1.1",
                DirectDnsServer = "1.1.1.1",
                TunnelDnsServer = "9.9.9.10",
                IgnoreRouteDns = false,
            }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

            showChosen.Invoke(view, [hybridSplit, null, null]);

            Assert.Equal(Visibility.Collapsed, engineTogglePanel.Visibility);
            Assert.Equal(1.0, engineBody.Opacity);
            Assert.True(engineBody.IsEnabled);
            Assert.True(splitTile.IsChecked);
            Assert.True(tunnelTile.IsEnabled);
            Assert.True(splitTile.IsEnabled);
            Assert.Equal(Visibility.Visible, splitGrid.Visibility);
            Assert.Equal(Visibility.Collapsed, simpleRow.Visibility);
            Assert.Equal(Visibility.Visible, ignoreSwitch.Visibility);
            Assert.False(ignoreSwitch.IsChecked);
            Assert.StartsWith("(правил:", countWord.Text);
            Assert.Equal(Visibility.Collapsed, advancedSummary.Visibility);

            // Простой режим «Через туннель» + IgnoreRouteDns=true: 3 колонки Split скрыты, виден основной резолвер, в шапке «Дополнительно» — пометка.
            // Тумблер отката на TCP:53 при этом НЕ блокируется.
            var hybridTunnel = hybridSplit.WithDnsMode(DnsMode.Tunnel) with { IgnoreRouteDns = true };
            showChosen.Invoke(view, [hybridTunnel, null, null]);

            Assert.True(tunnelTile.IsChecked);
            Assert.Equal(Visibility.Collapsed, splitGrid.Visibility);
            Assert.Equal(Visibility.Visible, simpleRow.Visibility);
            Assert.True(ignoreSwitch.IsChecked);
            Assert.Equal(Visibility.Visible, advancedSummary.Visibility);
            Assert.Contains("игнорируются", advancedSummary.Text);

            var tcpSwitch = (ToggleButton)view.FindName("PlaintextTcpFallbackSwitch");
            Assert.True(tcpSwitch.IsEnabled);

            var directPicker = Assert.IsType<ResolverPicker>(view.FindName("DirectDnsMode"));
            var tunnelPicker = Assert.IsType<ResolverPicker>(view.FindName("TunnelDnsMode"));
            var sparePicker = Assert.IsType<ResolverPicker>(view.FindName("SpareDnsMode"));
            Assert.True(directPicker.ItemCount > 1);
            Assert.True(tunnelPicker.ItemCount > 1);
            Assert.True(sparePicker.ItemCount > 1);

            directPicker.Filter("9.9.9.10");
            var list = (ItemsControl)directPicker.FindName("PickerList");
            var empty = (TextBlock)directPicker.FindName("PickerEmpty");
            Assert.NotEmpty(list.Items);
            Assert.Equal(Visibility.Collapsed, empty.Visibility);

            directPicker.Filter("несуществующий-dns-xyz");
            Assert.Empty(list.Items);
            Assert.Equal(Visibility.Visible, empty.Visibility);

            // Режим «Десинк» с выключенным DNS-движком: тумблер DNS-движка виден, тело приглушено, туннельные плитки выключены,
            // но настройка DnsLeakGuard не сброшена и предупреждение видно ярко.
            var desyncOff = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                DnsLeakGuard = true,
                DnsEngineInDesync = false,
            }.With(new EngineChoice { Desync = true, Tunnel = false });

            showChosen.Invoke(view, [desyncOff, null, null]);

            Assert.Equal(Visibility.Visible, engineTogglePanel.Visibility);
            // Тело не получает вторичную Opacity поверх IsEnabled=False плиток (иначе 0.45×0.45=0.20);
            // приглушается сама строка выбранного резолвера, а плитки — собственным триггером стиля.
            Assert.Equal(1.0, engineBody.Opacity);
            Assert.True(simpleRow.Opacity < 0.7);
            Assert.False(engineBody.IsEnabled);
            Assert.False(tunnelTile.IsEnabled);
            Assert.False(splitTile.IsEnabled);
            Assert.Equal(Visibility.Collapsed, splitGrid.Visibility);
            Assert.Equal(Visibility.Visible, simpleRow.Visibility);

            var leakToggle = (ToggleButton)view.FindName("DnsLeakGuardSwitch");
            var leakHint = (TextBlock)view.FindName("DnsLeakGuardHint");
            Assert.True(leakToggle.IsChecked);
            Assert.Equal(Visibility.Visible, leakHint.Visibility);
        });
    }

    [Fact]
    public void RoutesView_strikes_through_and_dims_per_rule_dns_badge_when_IgnoreRouteDns_enabled()
    {
        Sta.Run(() =>
        {
            var part = new PartRow
            {
                Key = RouteKeys.Make(RouteKeys.Own, "*.proton.me"),
                Title = "proton.me",
                Detail = "свой домен",
                Mode = "через VPN",
                Color = Brushes.SteelBlue,
                Choice = 2,
                Applied = 2,
                CanRoute = true,
                CanPin = true,
                Own = true,
                Letter = "P",
            };
            var service = new ServiceRow("proton.me", [part]);
            var rules = UserRulesFile.Empty();
            rules.Set(MatchKind.Domain, "*.proton.me", RoutingMode.Proxy, dns: "tunnel:9.9.9.10");

            RoutesView.MarkCustomDns([service], rules, new AppSettings { IgnoreRouteDns = false });
            var sigActive = service.Signature();
            Assert.False(part.DnsIgnored);
            Assert.Equal(1.0, part.DnsBadgeOpacity);
            Assert.Null(part.DnsTextDecorations);

            RoutesView.MarkCustomDns([service], rules, new AppSettings { IgnoreRouteDns = true });
            var sigIgnored = service.Signature();
            Assert.True(part.DnsIgnored);
            Assert.True(part.DnsBadgeOpacity < 0.8);
            Assert.Equal(TextDecorations.Strikethrough, part.DnsTextDecorations);
            Assert.Contains("Игнорировать DNS в маршрутах", part.DnsTip);
            Assert.NotEqual(sigActive, sigIgnored);
        });
    }

    [Fact]
    public void PathWindow_shows_ignore_warning_when_IgnoreRouteDns_enabled_and_DnsView_warns_on_overridden_Split_choose()
    {
        Sta.Run(() =>
        {
            var settingsOn = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                WarpEnabled = true,
                IgnoreRouteDns = true,
            }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

            var winWithWarn = new PathWindow(
                title: "Proton",
                current: PathPick.Proxy,
                pool: null,
                defaultLabel: null,
                canRecipe: true,
                desyncNote: string.Empty,
                pools: null,
                dns: "tunnel:1.1.1.1",
                dnsSettings: settingsOn,
                defaultRouteMode: RoutingMode.Proxy);

            var warnBlock = (TextBlock)winWithWarn.FindName("DnsIgnoreWarning");
            Assert.Equal(Visibility.Visible, warnBlock.Visibility);
            Assert.Contains("Игнорировать DNS в маршрутах", warnBlock.Text);

            var winNoWarn = new PathWindow(
                title: "Proton",
                current: PathPick.Proxy,
                pool: null,
                defaultLabel: null,
                canRecipe: true,
                desyncNote: string.Empty,
                pools: null,
                dns: "tunnel:1.1.1.1",
                dnsSettings: settingsOn with { IgnoreRouteDns = false },
                defaultRouteMode: RoutingMode.Proxy);

            var hiddenWarn = (TextBlock)winNoWarn.FindName("DnsIgnoreWarning");
            Assert.Equal(Visibility.Collapsed, hiddenWarn.Visibility);
        });

        // DnsView.OnChoose: в Split с явно заданными обоими DNS честно подсказывает выбрать «из каталога».
        var splitBoth = new AppSettings
        {
            WarpEnabled = true,
            DnsServer = "8.8.4.4",
            DirectDnsServer = "77.88.8.8",
            TunnelDnsServer = "1.1.1.1",
        }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

        var bothMsg = DnsView.FormatChooseStatus(splitBoth, "Quad9", isCrypt: false, isModDns: false);
        Assert.Contains("Базовый резолвер каталога обновлён: Quad9", bothMsg);
        Assert.Contains("из каталога", bothMsg);

        // Если хотя бы один из списков использует каталог — обычное сообщение.
        var splitOneCatalog = splitBoth with { DirectDnsServer = null };
        var normalMsg = DnsView.FormatChooseStatus(splitOneCatalog, "Quad9", isCrypt: false, isModDns: false);
        Assert.Equal("DNS движка: Quad9. Применится при следующем запуске движков.", normalMsg);
    }

    [Fact]
    public void DnsView_catalog_choice_in_simple_modes_updates_effective_tunnel_and_direct_servers()
    {
        var afterSplitInTunnel = new AppSettings
        {
            WarpEnabled = true,
            DnsServer = "8.8.4.4",
            DirectDnsServer = "77.88.8.8",
            TunnelDnsServer = "1.1.1.1",
        }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Tunnel);

        Assert.Equal("1.1.1.1", DnsView.ActiveSimpleResolverAddress(afterSplitInTunnel));

        var pickedTunnel = DnsView.ApplyCatalogResolverChoice(afterSplitInTunnel, "9.9.9.9", sameAsSpare: false);
        Assert.Equal("9.9.9.9", pickedTunnel.DnsServer);
        Assert.Equal("9.9.9.9", pickedTunnel.EffectiveTunnelDnsServer);
        Assert.Equal("77.88.8.8", pickedTunnel.DirectDnsServer);

        var afterSplitInDirect = afterSplitInTunnel.WithDnsMode(DnsMode.Direct);
        Assert.Equal("77.88.8.8", DnsView.ActiveSimpleResolverAddress(afterSplitInDirect));

        var pickedDirect = DnsView.ApplyCatalogResolverChoice(afterSplitInDirect, "9.9.9.9", sameAsSpare: false);
        Assert.Equal("9.9.9.9", pickedDirect.DnsServer);
        Assert.Equal("9.9.9.9", pickedDirect.EffectiveDirectDnsServer);
        Assert.Equal("1.1.1.1", pickedDirect.TunnelDnsServer);
    }

    [Fact]
    public void PathWindow_hides_dns_picker_for_unified_program_process_rule()
    {
        Sta.Run(() =>
        {
            var settings = new AppSettings
            {
                PresetName = "Universal V14 Lite",
                WarpEnabled = true,
            }.With(new EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

            var window = new PathWindow(
                title: "game.exe",
                current: PathPick.Proxy,
                pool: null,
                defaultLabel: null,
                canRecipe: true,
                desyncNote: string.Empty,
                pools: null,
                program: new PathProgramOptions { Program = "game.exe" },
                dns: "direct:77.88.8.8",
                dnsSettings: settings);

            var row = (Border)window.FindName("DnsRuleRow");
            Assert.Equal(Visibility.Collapsed, row.Visibility);
            Assert.Null(window.SelectedDns);
        });
    }

    [Fact]
    public void PathWindow_ApplyPickedDns_selects_resolver_and_expands_dns_spoiler()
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
                current: PathPick.Direct,
                pool: null,
                defaultLabel: null,
                canRecipe: true,
                desyncNote: string.Empty,
                pools: null,
                dns: null,
                dnsSettings: settings,
                defaultRouteMode: RoutingMode.Direct,
                routerAddress: "192.168.31.1");

            var expander = (Expander)window.FindName("DnsRuleExpander");
            var customRow = (Grid)window.FindName("DnsCustomRow");
            var modeChoice = (ComboBox)window.FindName("DnsRuleChoice");
            var directRadio = (RadioButton)window.FindName("DnsCustomDirectRadio");

            Assert.False(expander.IsExpanded);

            window.ApplyPickedDns("direct:1.1.1.1");
            Assert.True(expander.IsExpanded);
            Assert.Equal("direct:1.1.1.1", window.SelectedDns);
            Assert.Equal("custom", ((ComboBoxItem)modeChoice.SelectedItem).Tag as string);
            Assert.Equal(Visibility.Visible, customRow.Visibility);
            Assert.True(directRadio.IsChecked);

            window.ApplyPickedDns(DnsProfiles.Tunnel);
            Assert.True(expander.IsExpanded);
            Assert.Equal(DnsProfiles.Tunnel, window.SelectedDns);
            Assert.Equal(DnsProfiles.Tunnel, ((ComboBoxItem)modeChoice.SelectedItem).Tag as string);
            Assert.Equal(Visibility.Collapsed, customRow.Visibility);
        });
    }

    private sealed class DummyPresentationSource : PresentationSource
    {
        public override Visual? RootVisual { get; set; }
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => null!;
    }
}

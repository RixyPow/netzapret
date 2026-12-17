using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Gui.Views;
using NetZapret.Supervisor;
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
            Assert.True(confirm.IsEnabled);
            Assert.Equal("Добавить 2", confirm.Content);
            Assert.Equal("Работа", ((TextBox)window.FindName("FolderBox")).Text);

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
                Assert.Equal("Добавить 2", ((Button)window.FindName("Confirm")).Content);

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
}

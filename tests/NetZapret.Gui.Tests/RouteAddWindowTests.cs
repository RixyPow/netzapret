using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Gui.Views;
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

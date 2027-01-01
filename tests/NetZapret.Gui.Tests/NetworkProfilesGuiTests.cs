using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Profiles;
using NetZapret.Gui.Views;
using Xunit;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Tests;

public sealed class NetworkProfilesGuiTests
{
    [Fact]
    public void TrayMenuShowsProfilesSectionOnlyWhenMultipleProfilesExist()
    {
        Sta.Run(() =>
        {
            string? picked = null;
            var menu = new TrayMenu(() => { }, _ => { }, () => { }, _ => { }, id => picked = id);
            var status = new TrayStatus(Running: true, AllHealthy: true, null, null, Busy: false);

            var single = new[]
            {
                new NetworkProfileSummary("default", "Основной", true, "Гибрид · Universal V15 Lite", 5, DateTime.UtcNow),
            };
            menu.Render(status, AppSettings.Fresh, single);
            var section = (FrameworkElement)menu.FindName("ProfileSection");
            Assert.Equal(Visibility.Collapsed, section.Visibility);

            var three = new[]
            {
                new NetworkProfileSummary("default", "Домашний", true, "Гибрид", 10, DateTime.UtcNow),
                new NetworkProfileSummary("mobile", "Мобильный", false, "Туннель", 4, DateTime.UtcNow),
                new NetworkProfileSummary("work", "Работа", false, "Десинк", 2, DateTime.UtcNow),
            };
            menu.Render(status, AppSettings.Fresh, three);
            Assert.Equal(Visibility.Visible, section.Visibility);

            var grid = (UniformGrid)menu.FindName("TrayProfiles");
            Assert.Equal(3, grid.Columns);
            Assert.Equal(3, grid.Children.Count);

            // Клик по активному профилю не вызывает переключение, клик по неактивному — вызывает.
            var firstBtn = Assert.IsType<RadioButton>(grid.Children[0]);
            var secondBtn = Assert.IsType<RadioButton>(grid.Children[1]);
            firstBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Null(picked);

            secondBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal("mobile", picked);

            // 4 профиля складываются в 2 колонки.
            var four = three.Append(new NetworkProfileSummary("cafe", "Кафе", false, "Туннель", 1, DateTime.UtcNow)).ToList();
            menu.Render(status, AppSettings.Fresh, four);
            Assert.Equal(2, grid.Columns);
            Assert.Equal(4, grid.Children.Count);
        });
    }

    [Fact]
    public void StatusViewShowsProfileButtonOnlyInAdvancedView()
    {
        Sta.Run(() =>
        {
            var simple = new StatusView(advanced: false);
            simple.ApplyView(false, AppSettings.Fresh);
            var simpleBtn = (FrameworkElement)simple.FindName("HomeProfileButton");
            Assert.Equal(Visibility.Collapsed, simpleBtn.Visibility);

            var advanced = new StatusView(advanced: true);
            advanced.ApplyView(true, AppSettings.Fresh);
            var advBtn = (FrameworkElement)advanced.FindName("HomeProfileButton");
            Assert.Equal(Visibility.Visible, advBtn.Visibility);

            advanced.ShowHomeProfile(
            [
                new NetworkProfileSummary("default", "Домашний", false, "Гибрид", 12, DateTime.UtcNow),
                new NetworkProfileSummary("mobile", "Мобильный", true, "Туннель · WARP", 3, DateTime.UtcNow),
            ]);

            var label = (TextBlock)advanced.FindName("HomeProfileLabel");
            Assert.Equal("Мобильный", label.Text);
        });
    }

    [Fact]
    public void ProfileDialogValidatesNamesAndModes()
    {
        Sta.Run(() =>
        {
            var existing = new[]
            {
                new NetworkProfileMeta("default", "Домашний", DateTime.UtcNow, DateTime.UtcNow),
            };

            var create = ProfileDialog.ForCreate(existing, "Домашний");
            Assert.True(create.CopyCurrent);
            Assert.True(create.SwitchNow);
            Assert.Equal("Мобильный", ((TextBox)create.FindName("NameBox")).Text);

            var rename = ProfileDialog.ForRename(existing, existing[0]);
            Assert.Equal("Домашний", ((TextBox)rename.FindName("NameBox")).Text);

            var dup = ProfileDialog.ForDuplicate(existing, existing[0]);
            Assert.Equal("Домашний (копия)", ((TextBox)dup.FindName("NameBox")).Text);

            var preview = new ProfileImportPreview(
                new NetworkProfileDocument
                {
                    Id = "imp",
                    Name = "Домашний",
                    Settings = NetworkProfileSettings.Default,
                    Rules = [],
                },
                SuggestedName: "Домашний (2)",
                RulesCount: 0,
                PinCount: 0,
                MissingLists: [],
                OwnListsCount: 0,
                SummaryText: "Гибрид · Universal V15 Lite · 0 маршрутов");

            var import = ProfileDialog.ForImport(existing, preview);
            Assert.Equal("Домашний (2)", ((TextBox)import.FindName("NameBox")).Text);
            Assert.Equal(Visibility.Visible, ((FrameworkElement)import.FindName("ImportCard")).Visibility);
        });
    }

    [Fact]
    public void PendingChangesServiceRevertAllRestoresPreviousProfileWithoutOverwritingNewProfile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nz-pending-prof-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var settingsPath = Path.Combine(dir, "netzapret.json");
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var snapshotPath = Path.Combine(dir, "running-snapshot.json");
            var profilesDir = Path.Combine(dir, "profiles");

            (AppSettings.Fresh with { PresetName = "Universal V15 Lite", GameFilter = false }).Save(settingsPath);
            NetworkProfileStore.Rename(NetworkProfileStore.DefaultId, "Домашний", profilesDir, settingsPath, rulesPath);
            var (mobile, _) = NetworkProfileStore.Create("Мобильный", copyCurrent: false, switchToNew: true, profilesDir, settingsPath, rulesPath);
            (AppSettings.Fresh with { PresetName = "Universal V15 Max", GameFilter = true }).Save(settingsPath);

            // Переключаемся обратно на Домашний (при этом Мобильный сохранился на диск с V15 Max + GameFilter).
            NetworkProfileStore.Switch(NetworkProfileStore.DefaultId, profilesDir, settingsPath, rulesPath);

            var service = new PendingChangesService(
                settingsPath,
                rulesPath,
                snapshotPath,
                liveSupervisorPid: () => 4242,
                restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")),
                profilesDir: profilesDir);

            // Захватываем базу на работающем профиле «Домашний».
            service.InitializeOnStartup();
            Assert.Equal(0, service.Count);

            // Переключаемся на «Мобильный» без перезапуска движков.
            NetworkProfileStore.Switch(mobile.Id, profilesDir, settingsPath, rulesPath);
            service.Refresh(force: true);

            Assert.True(service.Count >= 2);
            Assert.Contains(service.Changes, c => c.Key == NetZapret.Core.PendingChanges.PendingChangesDiff.ActiveProfileKey
                && c.OldValue == "Домашний" && c.NewValue == "Мобильный");

            // Откатываем всё — активным снова становится «Домашний», а файл «Мобильный» не затёрт!
            Assert.True(service.RevertAll());
            Assert.Equal(0, service.Count);
            Assert.Equal(NetworkProfileStore.DefaultId, NetworkProfileStore.LoadIndex(profilesDir).ActiveId);
            Assert.Equal("Universal V15 Lite", AppSettings.Load(settingsPath).PresetName);

            var mobileSummary = NetworkProfileStore.ListSummaries(null, null, profilesDir, settingsPath, rulesPath)
                .Single(s => s.Id == mobile.Id);
            Assert.Contains("Universal V15 Max", mobileSummary.SummaryText);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception) { }
        }
    }

    [Fact]
    public void RoutesViewProfileBarDoesNotClipBordersAtNativeWidth()
    {
        var found = new List<string>();

        Sta.Run(() =>
        {
            var view = new RoutesView { Width = 1290, Height = 794 };
            var window = new Window
            {
                SizeToContent = SizeToContent.WidthAndHeight,
                UseLayoutRounding = true,
                Left = -6000,
                Top = 0,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                Content = view,
            };

            window.Show();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

            var showProfiles = typeof(RoutesView).GetMethod(
                "ShowProfiles",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            showProfiles.Invoke(view, [new[]
            {
                new NetworkProfileSummary("default", "Домашний", true, "Гибрид · Universal V15 Lite", 40, DateTime.UtcNow),
                new NetworkProfileSummary("mobile", "Мобильный", false, "Туннель · WARP", 12, DateTime.UtcNow),
                new NetworkProfileSummary("work", "Работа (Wi-Fi)", false, "Десинк · V15 Max", 8, DateTime.UtcNow),
            }]);

            window.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

            var bar = (FrameworkElement)view.FindName("ProfileBar");
            Assert.True(bar.ActualHeight > 30);

            var pills = (WrapPanel)view.FindName("ProfilePills");
            Assert.Equal(3, pills.Children.Count);

            // Проверяем, что ни одна рамка в полосе профилей не срезана раскладкой.
            CheckBorders(bar, view, found);

            window.Hide();
        });

        Assert.Empty(found);
    }

    private static void CheckBorders(DependencyObject node, FrameworkElement root, List<string> found)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);

            if (child is Border { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0, BorderBrush: not null } border
                && border.BorderThickness.Top > 0 && border.BorderThickness.Top == border.BorderThickness.Left)
            {
                var rect = new Rect(0, 0, border.ActualWidth, border.ActualHeight);
                for (var up = VisualTreeHelper.GetParent(border); up is not null && up != root; up = VisualTreeHelper.GetParent(up))
                {
                    if (up is ScrollContentPresenter or Canvas)
                        break;

                    if (up is not Visual visual || VisualTreeHelper.GetClip(visual) is not { } clip)
                        continue;

                    var at = border.TransformToAncestor(visual).TransformBounds(rect);
                    var room = clip.Bounds;
                    if (room.Top - at.Top > 0.01 || room.Left - at.Left > 0.01
                        || at.Bottom - room.Bottom > 0.01 || at.Right - room.Right > 0.01)
                    {
                        found.Add($"срезана рамка {border.ActualWidth:0.#}×{border.ActualHeight:0.#}");
                    }
                }
            }

            CheckBorders(child, root, found);
        }
    }
}

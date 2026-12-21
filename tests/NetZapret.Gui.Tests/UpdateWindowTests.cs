using System.IO;
using System.Xml.Linq;
using NetZapret.Core.Updates;
using NetZapret.Gui.Views;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Окно «Доступно обновление» (владелец, 06.10, по образцу Zapret GUI).
/// </summary>
public sealed class UpdateWindowTests
{
    [Fact]
    public void TheWindowIsCreatedAndClosingMeansLater()
    {
        // Разметка разбирается, «Что нового» строится из примечаний.
        // Крестик — это «Позже»: о версии напомнят при следующем запуске.
        Sta.Run(() =>
        {
            var window = new UpdateWindow(new ReleaseInfo
            {
                Version = "9.9.9",
                Tag = "v9.9.9",
                ArchiveUrl = "https://example/NetZapret-9.9.9.zip",
                ArchiveSize = 1_000_000,
                Notes = "# Что нового\n\n## Новое:\n\n**Проверка.** Текст.",
            });

            Assert.Equal(UpdateChoice.Later, window.Choice);
            Assert.NotEmpty(window.Notes.Children);
            Assert.NotEmpty(window.Details.Children);
            Assert.True(window.OffersInstall);
            Assert.Equal(System.Windows.Visibility.Visible, window.SkipButton.Visibility);
            Assert.Equal("Позже", window.LaterButton.Content);

            window.Close();
        });
    }

    [Theory]
    [InlineData("0.13.0", true)]
    [InlineData("v0.12.0", true)]
    [InlineData("1.0.0", true)]
    [InlineData("0.13.1", false)]
    [InlineData("0.10", false)]
    public void RoundVersionsAreMilestones(string version, bool round)
    {
        // Владелец 06.10: «круглые версии типа 0.12.0 и 0.13.0 — большими кружками».
        Assert.Equal(round, UpdateWindow.IsRound(version));
    }

    [Theory]
    [InlineData(0, 0, "")]
    [InlineData(1, 0, "1 новое")]
    [InlineData(3, 2, "3 новых · 2 исправления")]
    [InlineData(0, 5, "5 исправлений")]
    [InlineData(21, 11, "21 новое · 11 исправлений")]
    public void SummaryCountsInRussian(int added, int fixedCount, string expected) =>
        Assert.Equal(expected, UpdateWindow.Summary(added, fixedCount).Replace(' ', ' '));

    [Theory]
    [InlineData(2, 0, 1, "2 новых · 1 удаление")]
    [InlineData(0, 0, 3, "3 удаления")]
    [InlineData(1, 1, 5, "1 новое · 1 исправление · 5 удалений")]
    public void SummaryCountsRemovals(int added, int fixedCount, int removed, string expected) =>
        Assert.Equal(expected, UpdateWindow.Summary(added, fixedCount, removed).Replace(' ', ' '));

    /// <summary>
    /// Разделы чейнджлога — пункты меню окна, со значками меню (владелец 07.10).
    /// Окно обновления держит знаки у себя; здесь сверяется, что меню и список
    /// разделов не разошлись: новый пункт меню без раздела, переименованный
    /// или со сменённым значком — падение.
    /// </summary>
    [Fact]
    public void ChangelogSectionsMatchTheMenu()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);

        while (root is not null && !File.Exists(Path.Combine(root.FullName, "NetZapret.sln")))
            root = root.Parent;

        Assert.NotNull(root);

        var doc = XDocument.Load(Path.Combine(root!.FullName, "gui", "NetZapret.Gui", "MainWindow.xaml"));
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace local = "clr-namespace:NetZapret.Gui";

        var items = doc.Descendants(wpf + "RadioButton")
            .Where(e => (string?)e.Attribute("Style") == "{StaticResource RailItem}")
            .ToList();

        Assert.True(items.Count >= 13, $"пунктов меню нашлось {items.Count}: разметка меню поменялась, тест её не узнаёт");

        foreach (var item in items)
        {
            var name = (string?)item.Attribute("Content");
            var key = (string?)item.Attribute("Tag");
            Assert.False(string.IsNullOrEmpty(name));
            Assert.False(string.IsNullOrEmpty(key));

            var category = NotesCategories.All.SingleOrDefault(c => c.Key == key);

            Assert.True(category is not null, $"у пункта меню «{name}» нет раздела чейнджлога");
            Assert.Equal(name, category!.Name);

            // Значок меню — знак шрифта или фигура (MenuIcon.Shape, самолётик Telegram с 22.10).
            var shapeAttr = (string?)item.Attribute(local + "MenuIcon.Shape");
            var glyphAttr = (string?)item.Attribute(local + "MenuIcon.Glyph");

            if (shapeAttr is not null)
            {
                const string prefix = "{StaticResource ";
                Assert.True(shapeAttr.StartsWith(prefix, StringComparison.Ordinal) && shapeAttr.EndsWith('}'),
                    $"неожиданный MenuIcon.Shape у «{name}»: {shapeAttr}");
                var shapeName = shapeAttr[prefix.Length..^1].Trim();
                Assert.Equal(shapeName, UpdateWindow.Shapes[key!]);
            }
            else
            {
                Assert.False(string.IsNullOrEmpty(glyphAttr), $"у пункта меню «{name}» нет ни Glyph, ни Shape");
                Assert.Equal(glyphAttr, UpdateWindow.Glyphs[key!]);
            }
        }

        Assert.All(NotesCategories.All, c => Assert.True(
            UpdateWindow.Glyphs.ContainsKey(c.Key) || UpdateWindow.Shapes.ContainsKey(c.Key), $"у раздела «{c.Name}» нет значка"));
    }

    [Fact]
    public void ProgramSectionsBecomeCards()
    {
        Sta.Run(() =>
        {
            var window = new UpdateWindow(new ReleaseInfo
            {
                Version = "9.9.1",
                Tag = "v9.9.1",
                ArchiveUrl = "https://example/NetZapret-9.9.1.zip",
                Notes = "# Что нового\n\n## Десинк\n\n### Новое:\n\n**Первое.** Текст.\n\n## TG Proxy\n\n### Удаления:\n\n**Второе.** Текст.",
            });

            // Шапка версии и две карточки разделов.
            Assert.Equal(3, window.Notes.Children.Count);
            Assert.All(window.Notes.Children.OfType<System.Windows.UIElement>().Skip(1), c => Assert.IsType<System.Windows.Controls.Border>(c));

            window.Close();
        });
    }

    [Fact]
    public void TheFoundVersionIsSelectedInTheTimeline()
    {
        Sta.Run(() =>
        {
            var window = new UpdateWindow(new ReleaseInfo
            {
                Version = "9.9.0",
                Tag = "v9.9.0",
                ArchiveUrl = "https://example/NetZapret-9.9.0.zip",
                Notes = "## Новое:\n\n**Первое.** Текст.",
            });

            Assert.Equal("9.9.0", window.Selected);
            Assert.Single(window.Timeline.Children);

            window.Close();
        });
    }

    [Fact]
    public void AtTheLatestVersionInstallIsOff()
    {
        // «Проверить» при последней версии открывает то же окно с тем же
        // чейнджлогом, но «Обновить» погашена (владелец, 06.10).
        Sta.Run(() =>
        {
            var window = new UpdateWindow(new ReleaseInfo
            {
                Version = UpdateCheck.Current,
                Tag = "v" + UpdateCheck.Current,
                ArchiveUrl = "https://example/NetZapret.zip",
                Notes = "## Новое:\n\n**Проверка.** Текст.",
            });

            Assert.False(window.OffersInstall);
            Assert.Equal("Установлена последняя версия", window.Heading.Text);
            Assert.NotEmpty(window.Notes.Children);

            // Пропускать нечего, напоминать не о чем (владелец, 06.10).
            Assert.Equal(System.Windows.Visibility.Collapsed, window.SkipButton.Visibility);
            Assert.Equal("Закрыть", window.LaterButton.Content);

            window.Close();
        });
    }

    /// <summary>
    /// При уходе с «Главной» и возврате во время скачивания пересозданная карточка
    /// показывает текущий прогресс и не даёт нажать «Обновить» повторно (issue #78).
    /// </summary>
    [Fact]
    public void ActiveDownloadSurvivesTabSwitchAndDisablesInstall()
    {
        var release = new ReleaseInfo
        {
            Version = "9.9.9",
            Tag = "v9.9.9",
            ArchiveUrl = "https://example/NetZapret-9.9.9.zip",
            ArchiveSize = 1_000_000,
            Notes = "## Новое:\n\n**Проверка.** Текст.",
        };

        Sta.Run(() =>
        {
            try
            {
                UpdateRun.SetStateForTest(release, "Скачиваю 9.9.9… 42 %", 0.42);

                // Новая карточка в простом виде «Главной» (как после переключения вкладки).
                var panel = new UpdatePanel();
                panel.ShowView(advanced: false);

                Assert.Equal(System.Windows.Visibility.Visible, panel.Visibility);
                Assert.Equal(System.Windows.Visibility.Visible, panel.InstallButton.Visibility);
                Assert.False(panel.InstallButton.IsEnabled);
                Assert.Equal("42 %", panel.InstallButton.Content);
                Assert.Equal("Скачиваю 9.9.9… 42 %", panel.UpdateValue.Text);
                Assert.False(panel.UpdateButton.IsEnabled);
                Assert.Equal(System.Windows.Visibility.Visible, panel.CancelButton.Visibility);
                Assert.True(panel.CancelButton.IsEnabled);

                // На этапе остановки движков (CanCancel = false) кнопка «Отмена» прячется.
                UpdateRun.SetStateForTest(release, "Останавливаю движки…", null, canCancel: false);
                panel.SyncRunState();
                Assert.Equal(System.Windows.Visibility.Collapsed, panel.CancelButton.Visibility);

                // В окне «Доступно обновление» кнопка «Обновить» тоже погашена.
                var window = new UpdateWindow(release);
                Assert.False(window.OffersInstall);
                window.Close();
            }
            finally
            {
                UpdateRun.SetStateForTest(null, null, null, null);
            }
        });
    }

    [Fact]
    public void RollbackModeLetsUserSwitchTargetVersionAndHidesAutoUpdate()
    {
        ReleaseInfo[] candidates =
        [
            new()
            {
                Version = "1.7.1",
                Tag = "v1.7.1",
                ArchiveUrl = "https://example/NetZapret-1.7.1.zip",
                ArchiveSize = 124_000_000,
                Notes = "## Новое:\n\n**Первая.** Текст 1.7.1.",
            },
            new()
            {
                Version = "1.6.5",
                Tag = "v1.6.5",
                ArchiveUrl = "https://example/NetZapret-1.6.5.zip",
                ArchiveSize = 120_000_000,
                Notes = "## Исправления:\n\n**Вторая.** Текст 1.6.5.",
            },
        ];

        Sta.Run(() =>
        {
            var window = UpdateWindow.ForRollback(candidates);

            Assert.Equal("Откат на прошлую версию", window.Title);
            Assert.Equal("Откат на прошлую версию", window.Heading.Text);
            Assert.Equal(System.Windows.Visibility.Collapsed, window.AutoUpdatePanel.Visibility);
            Assert.Equal(System.Windows.Visibility.Collapsed, window.SkipButton.Visibility);
            Assert.Equal("Отмена", window.LaterButton.Content);
            Assert.True(window.OffersInstall);
            Assert.Equal("1.7.1", window.ChosenRelease.Version);
            Assert.Equal("Откатиться на 1.7.1", window.InstallButtonText.Text);
            Assert.Equal("v1.7.1", window.BadgeVersion.Text);
            Assert.Equal(2, window.Timeline.Children.Count);

            window.Select("1.6.5");

            Assert.Equal("1.6.5", window.ChosenRelease.Version);
            Assert.Equal("Откатиться на 1.6.5", window.InstallButtonText.Text);
            Assert.Equal("v1.6.5", window.BadgeVersion.Text);
            Assert.Contains("1.6.5", window.Subtitle.Text);

            window.Close();
        });
    }

    [Fact]
    public void UpdatePanelShowsRollbackWordingOnActiveAndFailedDowngrade()
    {
        var older = new ReleaseInfo
        {
            Version = "1.6.5",
            Tag = "v1.6.5",
            ArchiveUrl = "https://example/NetZapret-1.6.5.zip",
            ArchiveSize = 120_000_000,
        };

        Sta.Run(() =>
        {
            try
            {
                UpdateRun.SetStateForTest(older, "Скачиваю 1.6.5… 55 %", 0.55);
                var panel = new UpdatePanel();
                panel.ShowView(advanced: false);

                Assert.Equal($"{UpdateCheck.Current} → 1.6.5", panel.VersionValue.Text);
                Assert.Equal("55 %", panel.InstallButton.Content);
                Assert.False(panel.InstallButton.IsEnabled);

                UpdateRun.SetStateForTest(older, null, null);
                panel.SyncRunState();
                Assert.Equal("Откат…", panel.InstallButton.Content);

                UpdateRun.SetStateForTest(older, null, null, error: "таймаут");
                panel.SyncRunState();
                Assert.Equal("Откатиться не вышло: таймаут", panel.UpdateValue.Text);
                Assert.Equal("Откатиться", panel.InstallButton.Content);
                Assert.True(panel.InstallButton.IsEnabled);
            }
            finally
            {
                UpdateRun.SetStateForTest(null, null, null, null);
            }
        });
    }
}

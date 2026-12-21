using System.IO;
using System.Xml.Linq;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>Задачи поиска «Что нужно сделать?» ведут в существующие разделы.</summary>
public sealed class TaskCatalogTests
{
    private static List<string> MenuTags()
    {
        var doc = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Xaml", "MainWindow.xaml"));
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        return doc.Descendants(wpf + "RadioButton")
            .Where(e => (string?)e.Attribute("Style") == "{StaticResource RailItem}")
            .Select(e => (string?)e.Attribute("Tag"))
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Select(tag => tag!)
            .ToList();
    }

    /// <summary>
    /// Раздел задачи — <c>Tag</c> пункта меню. Переименовали пункт, а задачу забыли —
    /// выбор в поиске молча никуда бы не вёл.
    /// </summary>
    [Fact]
    public void Every_task_opens_a_section_of_the_menu()
    {
        var tags = MenuTags().ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(tags);

        foreach (var task in TaskCatalog.All)
            Assert.True(tags.Contains(task.Section), $"«{task.Text}»: раздела «{task.Section}» в меню нет");
    }

    /// <summary>У каждого раздела меню есть хоть одна задача — иначе поиск о нём не знает.</summary>
    [Fact]
    public void Every_section_has_a_task()
    {
        var tags = MenuTags();
        Assert.NotEmpty(tags);

        foreach (var tag in tags)
            Assert.Contains(TaskCatalog.All, t => t.Section == tag);
    }
}

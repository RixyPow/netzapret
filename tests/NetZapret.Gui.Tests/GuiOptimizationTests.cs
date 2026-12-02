using System.IO;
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

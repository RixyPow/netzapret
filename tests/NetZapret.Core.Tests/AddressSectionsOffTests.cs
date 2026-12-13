using NetZapret.Core.Rules;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Выключенная в «Маршрутах» часть по адресам гасит и секцию пресета (№52, 03.11).
/// «Запасной путь по адресам» Discord с 04.11 по умолчанию «десинк»: на «discord.com
/// (IP fallback)» по его списку держится голос Discord, и гасит её только своё «выключено».
/// </summary>
public sealed class AddressSectionsOffTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"netzapret-ipsetoff-{Guid.NewGuid():N}");

    public AddressSectionsOffTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private UserRulesFile Rules(string body)
    {
        var path = Path.Combine(_root, "rules.user.yaml");
        File.WriteAllText(path, "rules:\n" + body);
        return UserRulesFile.Load(path);
    }

    private static ZapretPreset? DefaultPreset()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "NetZapret.sln")))
            directory = directory.Parent;

        var file = directory is null ? null : Path.Combine(directory.FullName, "presets", AppSettings.DefaultPresetName + ".txt");

        return file is not null && File.Exists(file) ? new PresetReader().Load(file) : null;
    }

    [Fact]
    public void PartsOnByDefaultKeepTheirSections()
    {
        // Запасной путь Discord, Telegram, YouTube, Twitter по адресам — секции не трогаются.
        var off = AddressSectionsOff.Choose(Rules(""));

        Assert.DoesNotContain("ipset-discord.txt", off);
        Assert.DoesNotContain("ipset-telegram.txt", off);
        Assert.DoesNotContain("ipset-youtube.txt", off);
        Assert.DoesNotContain("ipset-twitter.txt", off);
    }

    [Fact]
    public void OwnDesyncTurnsItBackOn()
    {
        var off = AddressSectionsOff.Choose(Rules("""
              - match: ipset
                value: "config/lists/ipset-discord.txt"
                mode: desync

            """));

        Assert.DoesNotContain("ipset-discord.txt", off);
    }

    [Theory]
    [InlineData("ipset-telegram.txt")]
    [InlineData("ipset-discord.txt")]
    public void OwnDirectTurnsAddressSectionOff(string list)
    {
        // Явное «напрямую» на части по адресам (NZ-2DCFFF, 13.12) гасит секцию пресета —
        // иначе «напрямую» на ipset-discord.txt оставляло IP fallback включённым.
        var off = AddressSectionsOff.Choose(Rules($"""
              - match: ipset
                value: "config/lists/{list}"
                mode: direct

            """));

        Assert.Contains(list, off);
    }

    [Theory]
    [InlineData("ipset-telegram.txt")]
    [InlineData("ipset-discord.txt")]
    public void OwnOffTurnsAPartOff(string list)
    {
        var off = AddressSectionsOff.Choose(Rules($"""
              - match: ipset
                value: "config/lists/{list}"
                mode: off

            """));

        Assert.Contains(list, off);
    }

    [Fact]
    public void PartsOffByDefaultStayOff()
    {
        // Photon и серверы ARC Raiders по адресам выключены по умолчанию — их
        // список считается выключенным, как и прежде.
        var off = AddressSectionsOff.Choose(Rules(""));

        Assert.Contains("photon-network.txt", off);
        Assert.Contains("arc-raiders-network.txt", off);
    }

    [Fact]
    public void DefaultPresetLosesOnlyTheDiscordAddressSections()
    {
        if (DefaultPreset() is not { } preset)
            return;

        var stripped = AddressSectionsOff.Strip(preset, ["ipset-discord.txt"], out var removed);

        Assert.Contains("discord.com (IP fallback)", removed);
        Assert.All(removed, name => Assert.Contains("Discord", name, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(preset.Sections.Count - removed.Count, stripped.Sections.Count);

        // Секции по именам с тем же списком адресов, если есть, остаются.
        Assert.All(stripped.Sections, s => Assert.False(
            s.HostListPaths.Count == 0 && s.InlineDomains.Count == 0
            && s.IpSetPaths.Count > 0 && s.IpSetPaths.All(p => p.EndsWith("ipset-discord.txt", StringComparison.OrdinalIgnoreCase))));
    }

    [Fact]
    public void NothingOffLeavesThePresetAlone()
    {
        if (DefaultPreset() is not { } preset)
            return;

        Assert.Same(preset, AddressSectionsOff.Strip(preset, [], out var removed));
        Assert.Empty(removed);
    }

    [Fact]
    public void OurPrefixedCopyIsTheSameList()
    {
        if (DefaultPreset() is not { } preset)
            return;

        // nz-ipset-cloudflare-8.txt в пресете — наш config/lists/ipset-cloudflare-8.txt.
        AddressSectionsOff.Strip(preset, ["ipset-cloudflare-8.txt"], out var removed);

        Assert.Contains("Cloudflare 8.6 (рецепт AnyDesk TCP)", removed);
    }

    [Fact]
    public void WrittenAndReadBackIncludingEmpty()
    {
        var path = Path.Combine(_root, "off.txt");

        AddressSectionsOff.Write(["ipset-discord.txt"], path);
        Assert.Equal(["ipset-discord.txt"], AddressSectionsOff.Read(path));

        AddressSectionsOff.Write([], path);
        Assert.Empty(AddressSectionsOff.Read(path));
    }

    [Fact]
    public void DiscordVoiceFallbackSectionIsOptInOnlyForDesync()
    {
        // По умолчанию («напрямую» в rules.yaml), при «напрямую», «через VPN» и «выключено»
        // новая IP-секция голоса вырезана, чтобы ничего не менять тем, кто её не включал.
        Assert.Contains("discord-voice-net.txt", AddressSectionsOff.Choose(Rules("")));
        Assert.Contains("discord-voice-net.txt", AddressSectionsOff.Choose(Rules("""
              - match: ipset
                value: "config/lists/discord-voice-net.txt"
                mode: direct

            """)));
        Assert.Contains("discord-voice-net.txt", AddressSectionsOff.Choose(Rules("""
              - match: ipset
                value: "config/lists/discord-voice-net.txt"
                mode: proxy

            """)));
        Assert.Contains("discord-voice-net.txt", AddressSectionsOff.Choose(Rules("""
              - match: ipset
                value: "config/lists/discord-voice-net.txt"
                mode: off

            """)));

        // Явный «десинк» включает секцию.
        Assert.DoesNotContain("discord-voice-net.txt", AddressSectionsOff.Choose(Rules("""
              - match: ipset
                value: "config/lists/discord-voice-net.txt"
                mode: desync

            """)));

        if (DefaultPreset() is { } preset)
        {
            var stripped = AddressSectionsOff.Strip(preset, ["discord-voice-net.txt"], out var removed);
            Assert.Equal(["Discord voice (IP fallback)"], removed);
            Assert.Contains(stripped.Sections, s => s.Name == "Голосовые звонки/чаты");
            Assert.Contains(stripped.Sections, s => s.Name == "discord.com (IP fallback)");
        }
    }
}

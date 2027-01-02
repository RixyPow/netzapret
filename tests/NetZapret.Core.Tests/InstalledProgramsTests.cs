using NetZapret.Core.Programs;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class InstalledProgramsTests
{
    [Fact]
    public void ScanSteam_finds_games_across_libraries_and_prioritizes_ue_shipping_and_game_binary()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nz-steam-{Guid.NewGuid():N}");
        var extraLib = Path.Combine(root, "SecondLib");
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "KLETKA", "KLETKA", "Binaries", "Win64"));
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "KLETKA", "Engine", "Binaries", "Win64"));
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "KLETKA", "_CommonRedist"));
        Directory.CreateDirectory(Path.Combine(extraLib, "steamapps", "common", "Crusader Kings III", "binaries"));
        Directory.CreateDirectory(Path.Combine(extraLib, "steamapps", "common", "Crusader Kings III", "launcher"));

        try
        {
            var escapedExtra = extraLib.Replace("\\", "\\\\");
            File.WriteAllText(Path.Combine(root, "steamapps", "libraryfolders.vdf"),
                $"\"libraryfolders\"\n{{\n  \"0\" {{ \"path\" \"{root.Replace("\\", "\\\\")}\" }}\n  \"1\" {{ \"path\" \"{escapedExtra}\" }}\n}}\n");

            File.WriteAllText(Path.Combine(root, "steamapps", "appmanifest_100.acf"),
                "\"AppState\"\n{\n  \"name\" \"КЛЕТЬ\"\n  \"installdir\" \"KLETKA\"\n}\n");
            File.WriteAllText(Path.Combine(root, "steamapps", "appmanifest_228980.acf"),
                "\"AppState\"\n{\n  \"name\" \"Steamworks Common Redistributables\"\n  \"installdir\" \"Steamworks Shared\"\n}\n");

            File.WriteAllText(Path.Combine(extraLib, "steamapps", "appmanifest_200.acf"),
                "\"AppState\"\n{\n  \"name\" \"Crusader Kings III\"\n  \"installdir\" \"Crusader Kings III\"\n}\n");

            File.WriteAllBytes(Path.Combine(root, "steamapps", "common", "KLETKA", "KLETKA.exe"), new byte[128]);
            File.WriteAllBytes(Path.Combine(root, "steamapps", "common", "KLETKA", "KLETKA", "Binaries", "Win64", "KLETKA-Win64-Shipping.exe"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(root, "steamapps", "common", "KLETKA", "Engine", "Binaries", "Win64", "CrashReportClient.exe"), new byte[512]);
            File.WriteAllBytes(Path.Combine(root, "steamapps", "common", "KLETKA", "_CommonRedist", "vcredist_x64.exe"), new byte[512]);

            File.WriteAllBytes(Path.Combine(extraLib, "steamapps", "common", "Crusader Kings III", "binaries", "ck3.exe"), new byte[2048]);
            File.WriteAllBytes(Path.Combine(extraLib, "steamapps", "common", "Crusader Kings III", "launcher", "dowser.exe"), new byte[256]);

            var games = InstalledPrograms.ScanSteam(root);

            var kletka = games.Where(g => g.DisplayName == "КЛЕТЬ").ToList();
            Assert.Equal(2, kletka.Count);
            Assert.Equal("KLETKA-Win64-Shipping.exe", kletka[0].ExeName);
            Assert.Equal("KLETKA.exe", kletka[1].ExeName);
            Assert.All(kletka, g =>
            {
                Assert.Equal(ProgramCategory.Games, g.Category);
                Assert.Equal("Steam", g.Source);
            });

            var ck3 = Assert.Single(games, g => g.DisplayName == "Crusader Kings III");
            Assert.Equal("ck3.exe", ck3.ExeName);

            Assert.DoesNotContain(games, g => g.ExeName.Contains("CrashReport", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(games, g => g.ExeName.Contains("vcredist", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ScanEpic_reads_complete_game_manifests_and_skips_incomplete_and_engine()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nz-epic-{Guid.NewGuid():N}");
        var manifests = Path.Combine(root, "Manifests");
        var gameDir = Path.Combine(root, "SampleGame");
        Directory.CreateDirectory(manifests);
        Directory.CreateDirectory(Path.Combine(gameDir, "Binaries", "Win64"));

        try
        {
            File.WriteAllBytes(Path.Combine(gameDir, "SampleGame.exe"), new byte[64]);
            File.WriteAllBytes(Path.Combine(gameDir, "Binaries", "Win64", "SampleGame-Win64-Shipping.exe"), new byte[512]);

            var escapedDir = gameDir.Replace("\\", "\\\\");
            File.WriteAllText(Path.Combine(manifests, "game.item"),
                $"{{\"DisplayName\":\"Sample Game\",\"InstallLocation\":\"{escapedDir}\",\"LaunchExecutable\":\"SampleGame.exe\",\"bIsIncompleteInstall\":false}}");
            File.WriteAllText(Path.Combine(manifests, "incomplete.item"),
                $"{{\"DisplayName\":\"Half Downloaded\",\"InstallLocation\":\"{escapedDir}\",\"LaunchExecutable\":\"SampleGame.exe\",\"bIsIncompleteInstall\":true}}");
            File.WriteAllText(Path.Combine(manifests, "ue.item"),
                $"{{\"DisplayName\":\"Unreal Engine 5.4\",\"InstallLocation\":\"{escapedDir}\",\"LaunchExecutable\":\"SampleGame.exe\",\"bIsIncompleteInstall\":false}}");

            var games = InstalledPrograms.ScanEpic(manifests);

            Assert.Equal(2, games.Count);
            Assert.Equal("SampleGame-Win64-Shipping.exe", games[0].ExeName);
            Assert.Equal("SampleGame.exe", games[1].ExeName);
            Assert.All(games, g => Assert.Equal("Epic", g.Source));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("\"C:\\Apps\\Discord\\Discord.exe\",0", "C:\\Apps\\Discord\\Discord.exe")]
    [InlineData("C:\\Apps\\Tool\\tool.exe,-101", "C:\\Apps\\Tool\\tool.exe")]
    [InlineData("\"C:\\Apps\\My App\\app.exe\"", "C:\\Apps\\My App\\app.exe")]
    [InlineData("C:\\Apps\\icon.ico", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ExtractExePath_parses_display_icon_values(string? raw, string? expected)
    {
        Assert.Equal(expected, InstalledPrograms.ExtractExePath(raw));
    }

    [Theory]
    [InlineData("КЛЕТЬ", true)]
    [InlineData("shipping", true)]
    [InlineData("steam", true)]
    [InlineData("d:\\steamlibrary", true)]
    [InlineData("valorant", false)]
    [InlineData("", true)]
    public void Matches_checks_display_name_exe_path_and_source(string query, bool expected)
    {
        var item = new DiscoveredProgram(
            "КЛЕТЬ",
            "KLETKA-Win64-Shipping.exe",
            @"D:\SteamLibrary\steamapps\common\KLETKA\KLETKA-Win64-Shipping.exe",
            ProgramCategory.Games,
            "Steam");

        Assert.Equal(expected, InstalledPrograms.Matches(item, query));
    }

    [Fact]
    public void Live_discovery_methods_return_valid_executables_without_throwing()
    {
        // Живой перебор процессов и установленных программ рассчитан на исполняемые файлы Windows (*.exe) и реестр Windows.
        if (!OperatingSystem.IsWindows())
            return;

        var running = InstalledPrograms.ListRunning();
        var games = InstalledPrograms.ListGames();
        var installed = InstalledPrograms.ListInstalled();

        Assert.NotEmpty(running);
        Assert.All(running.Concat(games).Concat(installed), p =>
        {
            Assert.False(string.IsNullOrWhiteSpace(p.DisplayName));
            Assert.EndsWith(".exe", p.ExeName, StringComparison.OrdinalIgnoreCase);
            Assert.False(string.IsNullOrWhiteSpace(p.Path));
        });
    }
}

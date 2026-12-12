using System.IO.Compression;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Оптимизация командной строки <c>winws2.exe</c> (<see cref="WinwsOptimizer"/>):
/// таймауты conntrack, инлайн статических списков в пределах лимита Windows,
/// вырезка неиспользуемых блобов и слияние однотипных доменных профилей без нарушения порядка.
/// </summary>
public sealed class WinwsOptimizerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"netzapret-opt-{Guid.NewGuid():N}");

    public WinwsOptimizerTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "lists"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string WriteList(string relative, params string[] lines)
    {
        var full = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllLines(full, lines);
        return full;
    }

    private static List<List<string>> SplitProfiles(IReadOnlyList<string> args)
    {
        var list = new List<List<string>> { new() };

        foreach (var arg in args)
        {
            if (arg == "--new")
                list.Add([]);
            else
                list[^1].Add(arg);
        }

        return list;
    }

    [Fact]
    public void AddsConntrackTimeoutsWhenEnabledAndNotExplicitlySet()
    {
        var args = new List<string>
        {
            "--ctrack-disable=0",
            "--wf-tcp-out=80,443",
            "--name=test",
            "--filter-tcp=443",
            "--hostlist-domains=example.com",
            "--lua-desync=pass",
        };

        var summary = WinwsOptimizer.Apply(args, _root);

        Assert.True(summary.AddedConntrackTimeouts);
        Assert.Contains($"--ctrack-timeouts={WinwsOptimizer.DefaultConntrackTimeouts}", args);
    }

    [Fact]
    public void OptimizeWinwsSettingDefaultsToTrueAndRoundTrips()
    {
        var path = Path.Combine(_root, "settings.json");

        // Старый файл без поля OptimizeWinws должен включать оптимизацию по умолчанию.
        File.WriteAllText(path, """{"PresetName":"Universal V14 Lite"}""");
        var loaded = NetZapret.Core.AppSettings.Load(path);
        Assert.True(loaded.OptimizeWinws);

        // Явное выключение сохраняется и читается обратно.
        (loaded with { OptimizeWinws = false }).Save(path);
        Assert.False(NetZapret.Core.AppSettings.Load(path).OptimizeWinws);
    }

    [Fact]
    public void DoesNotOverrideExplicitConntrackTimeoutsOrDisabledConntrack()
    {
        var custom = new List<string>
        {
            "--ctrack-timeouts=30:600:30:30",
            "--filter-tcp=443",
            "--lua-desync=pass",
        };
        var s1 = WinwsOptimizer.Apply(custom, _root);
        Assert.False(s1.AddedConntrackTimeouts);
        Assert.Single(custom, a => a.StartsWith("--ctrack-timeouts=", StringComparison.Ordinal));
        Assert.Contains("--ctrack-timeouts=30:600:30:30", custom);

        var disabled = new List<string>
        {
            "--ctrack-disable=1",
            "--filter-tcp=443",
            "--lua-desync=pass",
        };
        var s2 = WinwsOptimizer.Apply(disabled, _root);
        Assert.False(s2.AddedConntrackTimeouts);
        Assert.DoesNotContain(disabled, a => a.StartsWith("--ctrack-timeouts=", StringComparison.Ordinal));
    }

    [Fact]
    public void InlinesStaticListsAndKeepsDynamicAutoEmptyGzipAndHugeFiles()
    {
        var shield = WriteList("desync-exclude.txt", "vk.ru", "habr.com");
        var keep = WriteList("desync-keep.txt", "blocked.ru");
        var autoFile = WriteList("auto.txt", "auto.example");
        WriteList("lists/small.txt", "# comment", "example.com  # inline comment", "test.org");
        WriteList("lists/small-ex.txt", "skip.example");
        WriteList("lists/empty.txt", "# only comment");
        WriteList("lists/ip-small.txt", "1.1.1.1", "8.8.8.0/24");
        WriteList("lists/ip-ex.txt", "10.0.0.0/8");

        // Файл в gzip (без расширения .gz) тоже должен остаться файлом.
        var gzPath = Path.Combine(_root, "lists", "packed.txt");
        using (var fs = File.Create(gzPath))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        using (var sw = new StreamWriter(gz))
            sw.WriteLine("packed.example");

        // Крупный файл (> 64 КБ) остаётся файлом.
        var hugeLines = Enumerable.Range(0, 4000).Select(i => $"site-{i:D4}.example.com").ToArray();
        WriteList("lists/huge.txt", hugeLines);

        var args = new List<string>
        {
            "--wf-tcp-out=80,443",
            "--name=NetZapret: не трогать",
            "--filter-tcp=*",
            $"--hostlist={WinwsCommandLine.Forward(shield)}",
            $"--hostlist-exclude={WinwsCommandLine.Forward(keep)}",
            "--lua-desync=pass",
            "--new",
            "--name=Small",
            "--filter-tcp=443",
            "--hostlist=lists/small.txt",
            "--hostlist-exclude=lists/small-ex.txt",
            "--lua-desync=fake:blob=tls_google",
            "--new",
            "--name=EmptyAndGzAndHuge",
            "--filter-tcp=443",
            "--hostlist=lists/empty.txt",
            "--hostlist=lists/packed.txt",
            "--hostlist=lists/huge.txt",
            $"--hostlist-auto={WinwsCommandLine.Forward(autoFile)}",
            "--lua-desync=fake:blob=tls_google",
            "--new",
            "--name=IpsetProfile",
            "--filter-tcp=443",
            "--ipset=lists/ip-small.txt",
            "--ipset-exclude=lists/ip-ex.txt",
            "--lua-desync=pass",
        };

        var summary = WinwsOptimizer.Apply(args, _root, [shield, keep]);

        Assert.Equal(4, summary.InlinedLists);
        Assert.Contains($"--hostlist={WinwsCommandLine.Forward(shield)}", args);
        Assert.Contains($"--hostlist-exclude={WinwsCommandLine.Forward(keep)}", args);
        Assert.Contains($"--hostlist-auto={WinwsCommandLine.Forward(autoFile)}", args);
        Assert.Contains("--hostlist=lists/empty.txt", args);
        Assert.Contains("--hostlist=lists/packed.txt", args);
        Assert.Contains("--hostlist=lists/huge.txt", args);
        Assert.Contains("--hostlist-domains=example.com,test.org", args);
        Assert.Contains("--hostlist-exclude-domains=skip.example", args);
        Assert.Contains("--ipset-ip=1.1.1.1,8.8.8.0/24", args);
        Assert.Contains("--ipset-exclude-ip=10.0.0.0/8", args);
    }

    [Fact]
    public void StripsUnusedBlobsWithWholeTokenMatchingAndKeepsOrchestratorBlobs()
    {
        var normal = new List<string>
        {
            "--lua-init=@lua/zapret-antidpi.lua",
            "--blob=tls1:@bin/tls1.bin",
            "--blob=tls10:@bin/tls10.bin",
            "--blob=tls_4pda:@bin/tls_4pda.bin",
            "--blob=unused_blob:@bin/unused.bin",
            "--name=A",
            "--filter-tcp=443",
            "--hostlist-domains=a.example",
            "--lua-desync=fake:blob=tls10:repeats=4",
            "--lua-desync=multisplit:pos=1:seqovl=568:seqovl_pattern=tls_4pda",
        };

        var s1 = WinwsOptimizer.Apply(normal, _root);

        // tls1 не должен считаться использованным из-за tls10!
        Assert.Equal(2, s1.RemovedBlobs);
        Assert.DoesNotContain(normal, a => a.StartsWith("--blob=tls1:", StringComparison.Ordinal));
        Assert.DoesNotContain(normal, a => a.StartsWith("--blob=unused_blob:", StringComparison.Ordinal));
        Assert.Contains("--blob=tls10:@bin/tls10.bin", normal);
        Assert.Contains("--blob=tls_4pda:@bin/tls_4pda.bin", normal);

        var circular = new List<string>
        {
            "--lua-init=@lua/zapret-auto.lua",
            "--blob=tls1:@bin/tls1.bin",
            "--blob=tls2:@bin/tls2.bin",
            "--name=Auto",
            "--filter-tcp=443",
            "--lua-desync=circular:fails=3",
            "--lua-desync=fake:blob=tls1:strategy=1",
        };

        var s2 = WinwsOptimizer.Apply(circular, _root);
        Assert.Equal(0, s2.RemovedBlobs);
        Assert.Contains("--blob=tls2:@bin/tls2.bin", circular);
    }

    [Fact]
    public void CoalescesIdenticalDomainProfilesAcrossUdpAndDisjointTcpButNotAcrossOverlapsOrIpsets()
    {
        WriteList("lists/a.txt", "alpha.example");
        WriteList("lists/b.txt", "beta.example");
        WriteList("lists/c.txt", "gamma.example");
        WriteList("lists/discord-upd.txt", "updates.discord.com");
        WriteList("lists/discord.txt", "discord.com");
        WriteList("lists/after-ipset.txt", "after.example");
        WriteList("lists/ipset-ru.txt", "1.1.1.1");

        var args = new List<string>
        {
            "--wf-tcp-out=80,443-65535",
            "--name=A",
            "--filter-tcp=80,443-65535,443",
            "--hostlist=lists/a.txt",
            "--out-range=-d8",
            "--lua-desync=hostfakesplit:host=ozon.ru",
            "--new",
            "--name=Voice",
            "--filter-l7=stun,discord",
            "--lua-desync=fake:blob=quic_google",
            "--new",
            "--name=OtherRecipe",
            "--filter-tcp=80,443",
            "--hostlist=lists/c.txt",
            "--out-range=-d8",
            "--lua-desync=pass",
            "--new",
            "--name=B",
            "--filter-tcp=80,443,443-65535",
            "--hostlist=lists/b.txt",
            "--out-range=-d8",
            "--lua-desync=hostfakesplit:host=ozon.ru",
            "--new",
            "--name=DiscordUpdates",
            "--filter-tcp=80,443-65535",
            "--hostlist=lists/discord-upd.txt",
            "--out-range=-d8",
            "--lua-desync=pass",
            "--new",
            "--name=Discord",
            "--filter-tcp=80,443-65535",
            "--hostlist=lists/discord.txt",
            "--out-range=-d8",
            "--lua-desync=hostfakesplit:host=ozon.ru",
            "--new",
            "--name=RU",
            "--filter-tcp=80,443-65535",
            "--ipset=lists/ipset-ru.txt",
            "--lua-desync=pass",
            "--new",
            "--name=AfterIpset",
            "--filter-tcp=80,443-65535",
            "--hostlist=lists/after-ipset.txt",
            "--out-range=-d8",
            "--lua-desync=hostfakesplit:host=ozon.ru",
        };

        var summary = WinwsOptimizer.Apply(args, _root);

        // A и B слились (нормализация портов 80,443-65535 + UDP и непересекающийся gamma не барьеры).
        // Discord НЕ перепрыгнул через DiscordUpdates (пересечение updates.discord.com ⊂ discord.com!).
        // AfterIpset НЕ перепрыгнул через ipset-профиль RU!
        Assert.Equal(8, summary.ProfilesBefore);
        Assert.Equal(7, summary.ProfilesAfter);

        var profiles = SplitProfiles(args);
        Assert.Contains("--hostlist-domains=alpha.example,beta.example", profiles[0]);
        Assert.Contains("--filter-tcp=80,443-65535", profiles[0]);

        int updIdx = profiles.FindIndex(p => p.Contains("--hostlist-domains=updates.discord.com"));
        int discIdx = profiles.FindIndex(p => p.Contains("--hostlist-domains=discord.com"));
        int ruIdx = profiles.FindIndex(p => p.Contains("--ipset-ip=1.1.1.1"));
        int afterIdx = profiles.FindIndex(p => p.Contains("--hostlist-domains=after.example"));

        Assert.True(updIdx >= 0 && discIdx > updIdx, "discord.com не должен обгонять updates.discord.com");
        Assert.True(ruIdx > discIdx && afterIdx > ruIdx, "AfterIpset не должен обгонять адресный профиль RU");
    }

    [Fact]
    public void RespectsCommandLineLengthBudget()
    {
        WriteList("lists/tiny.txt", "a.ru");
        WriteList("lists/medium.txt", Enumerable.Range(0, 120).Select(i => $"subdomain-{i:D3}.example.org").ToArray());

        var args = new List<string>
        {
            "--wf-tcp-out=80,443",
            "--name=Tiny",
            "--filter-tcp=443",
            "--hostlist=lists/tiny.txt",
            "--lua-desync=pass",
            "--new",
            "--name=Medium",
            "--filter-tcp=443",
            "--hostlist=lists/medium.txt",
            "--lua-desync=fake:blob=tls_google",
        };

        // Жёсткий бюджет 1000 знаков: tiny влезет (он даже короче пути!), а medium (~3 КБ) останется файлом.
        var summary = WinwsOptimizer.Apply(args, _root, maxCommandLineLength: 1000);

        Assert.True(summary.CommandLineLengthAfter <= 1000);
        Assert.Contains("--hostlist-domains=a.ru", args);
        Assert.Contains("--hostlist=lists/medium.txt", args);
        Assert.Contains(summary.RemainingFiles, f => f.Path == "lists/medium.txt" && f.Reason == "бюджет строки");
    }

    [Fact]
    public void ReportRecordsRemainingReasonsMergedGroupsAndSummaries()
    {
        var shield = WriteList("desync-exclude.txt", "vk.ru");
        WriteList("lists/a.txt", "alpha.example");
        WriteList("lists/b.txt", "beta.example");
        WriteList("lists/huge.txt", Enumerable.Range(0, 4000).Select(i => $"host-{i:D4}.example.org").ToArray());

        var args = new List<string>
        {
            "--wf-tcp-out=80,443",
            "--name=Щит",
            "--filter-tcp=*",
            $"--hostlist={WinwsCommandLine.Forward(shield)}",
            "--lua-desync=pass",
            "--new",
            "--name=A",
            "--filter-tcp=443",
            "--hostlist=lists/a.txt",
            "--lua-desync=pass",
            "--new",
            "--name=B",
            "--filter-tcp=443",
            "--hostlist=lists/b.txt",
            "--lua-desync=pass",
            "--new",
            "--name=HugeAndMissing",
            "--filter-tcp=443",
            "--hostlist=lists/huge.txt",
            "--hostlist=lists/missing.txt",
            "--lua-desync=pass",
        };

        var summary = WinwsOptimizer.Apply(args, _root, [shield]);

        Assert.Contains(summary.RemainingFiles, f => f.Path == "desync-exclude.txt" && f.Reason == "живой щит");
        Assert.Contains(summary.RemainingFiles, f => f.Path == "lists/huge.txt" && f.Reason == "крупный >64 КБ");
        Assert.Contains(summary.RemainingFiles, f => f.Path == "lists/missing.txt" && f.Reason == "отсутствует на диске");
        Assert.Single(summary.MergedGroups);
        Assert.Equal("A (+1)", summary.MergedGroups[0].Name);
        Assert.Contains("мс", summary.FormatLogLine());
        Assert.Contains("desync-exclude.txt [живой щит", summary.FormatRemainingFilesLine());

        var report = WinwsOptimizer.FormatReport("Universal V14", enabled: true, summary);
        Assert.Contains("Пресет: Universal V14", report);
        Assert.Contains("Оставшиеся файловые списки (3):", report);
        Assert.Contains("Слитые доменные группы (1):", report);
        Assert.DoesNotContain(_root, report, StringComparison.OrdinalIgnoreCase);

        var oneLine = WinwsOptimizer.SummarizeReportText(report);
        Assert.NotNull(oneLine);
        Assert.Contains("включена", oneLine);
        Assert.Contains("профили 4 → 3", oneLine);

        var offLine = WinwsOptimizer.SummarizeReportText(WinwsOptimizer.FormatReport("Universal V14", enabled: false, null));
        Assert.Equal("выключена в настройках", offLine);

        var errLine = WinwsOptimizer.SummarizeReportText(WinwsOptimizer.FormatReport("Universal V14", enabled: true, null, "IOException: disk full"));
        Assert.Contains("ошибка оптимизатора", errLine);
        Assert.Contains("IOException: disk full", errLine);
    }

    [Fact]
    public void EveryShippedPresetOptimizesWithinWindowsLimitAndDropsStatStorm()
    {
        if (Repository() is not { } repo)
            return;

        var vendorLists = Path.Combine(repo, "vendor", "zapret-gui", "lists");
        if (!Directory.Exists(vendorLists))
            return;

        // Собираем временный каталог lists/ точно так же, как делает build.cmd:
        // базовые списки из vendor/zapret-gui/lists и наши из config/lists с префиксом nz-.
        // Это работает одинаково локально и на CI, где каталога build/ нет.
        var stagedRoot = Path.Combine(_root, "staged-zapret");
        var stagedLists = Path.Combine(stagedRoot, "lists");
        Directory.CreateDirectory(stagedLists);

        foreach (var src in Directory.GetFiles(vendorLists, "*.txt"))
            File.Copy(src, Path.Combine(stagedLists, Path.GetFileName(src)), overwrite: true);

        var ownLists = Path.Combine(repo, "config", "lists");
        if (Directory.Exists(ownLists))
        {
            foreach (var src in Directory.GetFiles(ownLists, "*.txt"))
                File.Copy(src, Path.Combine(stagedLists, "nz-" + Path.GetFileName(src)), overwrite: true);
        }

        var shield = WriteList("desync-exclude.txt", "vk.ru", "habr.com");
        var keep = WriteList("desync-keep.txt", "blocked1.ru", "blocked2.ru");

        var presetFiles = Directory.GetFiles(Path.Combine(repo, "presets"), "*.txt");
        Assert.NotEmpty(presetFiles);

        foreach (var file in presetFiles)
        {
            var preset = new PresetReader().Load(file);
            var built = WinwsCommandLine.Build(preset, shield, own: [], keepList: keep).ToList();
            var summary = WinwsOptimizer.Apply(built, stagedRoot, [shield, keep]);

            Assert.True(
                summary.CommandLineLengthAfter < 32_767,
                $"{preset.Name}: строка {summary.CommandLineLengthAfter} превысила лимит Windows 32 767");

            // Живой щит всегда остаётся файлами.
            Assert.Contains($"--hostlist={WinwsCommandLine.Forward(shield)}", built);
            Assert.Contains($"--hostlist-exclude={WinwsCommandLine.Forward(keep)}", built);

            if (preset.Name.StartsWith("Universal V14", StringComparison.Ordinal))
            {
                // На Universal V14 статические мелкие списки переезжают в память, остаётся ≤ 5 файлов
                // (щит ×2, russia-blacklist, ipset-ru, ipset-amazon), а лишние блобы и ramp сняты.
                Assert.True(summary.FileListsAfter <= 5, $"{preset.Name}: осталось {summary.FileListsAfter} файлов");
                Assert.True(summary.RemovedBlobs >= 50, $"{preset.Name}: убрано только {summary.RemovedBlobs} блобов");
                Assert.True(summary.StrippedScaleRamps >= 5, $"{preset.Name}: снято только {summary.StrippedScaleRamps} ramp");
                Assert.True(summary.AddedConntrackTimeouts);
                Assert.True(summary.ProfilesAfter < summary.ProfilesBefore);

                // Проверяем и тяжёлый случай: GameFilter + 40 адресов серверов туннеля (предел TunnelCapture).
                var fortyServers = Enumerable.Range(1, 40)
                    .Select(i => System.Net.IPAddress.Parse($"198.51.100.{i}"))
                    .ToList();
                var heavy = WinwsCommandLine.Build(
                    preset,
                    shield,
                    [],
                    true,
                    fortyServers,
                    "198.18.0.0/15",
                    [],
                    [System.Net.IPAddress.Parse("172.19.0.1")],
                    NetZapret.Core.CaptureWidth.Preset,
                    keep).ToList();
                var heavySummary = WinwsOptimizer.Apply(heavy, stagedRoot, [shield, keep]);
                Assert.True(
                    heavySummary.CommandLineLengthAfter <= WinwsOptimizer.DefaultMaxCommandLineLength,
                    $"{preset.Name} (GF+40srv): строка {heavySummary.CommandLineLengthAfter} превысила бюджет");
            }

            if (preset.Name.Contains("circular", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(0, summary.RemovedBlobs);
            }
        }
    }

    private static string? Repository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "NetZapret.sln")))
                return directory.FullName;

            directory = directory.Parent;
        }

        return null;
    }
}

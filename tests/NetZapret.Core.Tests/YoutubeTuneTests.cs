using NetZapret.Core;
using NetZapret.Proxy;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Автонастройка YouTube (14.11): решение по замеру узлов и надстройка к любому пресету.
/// Картины — настоящие замеры: дом владельца 14.11, обсуждение №63 (Сибирь), Тула 11.11.
/// </summary>
public sealed class YoutubeTuneTests
{
    private static VideoNode Node(int ping, int tcp, int quic, NodeFilter filter = NodeFilter.GoogleOnly, int quicTries = 3) => new()
    {
        Host = $"rr1---sn-n{ping}x{tcp}{quic}{(int)filter}{VideoNodes.Zone}",
        Address = "173.194.10.38",
        Tries = 3,
        Tcp = tcp,
        QuicTries = quicTries,
        Quic = quic,
        Filter = filter,
        PingMs = ping,
    };

    private static VideoNodesReport Report(params VideoNode[] nodes) => new() { Nodes = nodes, Desync = true };

    /// <summary>Дом 14.11: узлы под фильтром, пинг 21–43, QUIC живой.</summary>
    [Fact]
    public void HomeGetsTheRecipeAWiderWindowAndKeepsQuic()
    {
        var decision = YoutubeTuner.Decide(Report(
            Node(42, 3, 2), Node(43, 2, 2), Node(22, 3, 1), Node(22, 2, 1), Node(22, 2, 3),
            Node(23, 3, 1), Node(43, 3, 2), Node(20, 1, 3),
            Node(43, 3, 3, NodeFilter.Open), Node(43, 2, 3, NodeFilter.Open)), recipeOn: true);

        var tune = Assert.IsType<YoutubeTune>(decision.Tune);
        Assert.True(tune.Nodes);
        Assert.True(tune.Doubled);
        Assert.Equal(41, tune.FarMs);
        Assert.False(tune.DropQuic);
        Assert.True(tune.QuicUpgrade);
        Assert.False(decision.NothingLeft);
    }

    /// <summary>№63: все узлы далеко, QUIC почти мёртв — выбросить его, окно шире.</summary>
    [Fact]
    public void FarNodesWithDeadQuicDropQuic()
    {
        var decision = YoutubeTuner.Decide(Report(
            Node(69, 1, 0, NodeFilter.Closed), Node(70, 1, 0, NodeFilter.Closed), Node(47, 3, 1, NodeFilter.Closed),
            Node(51, 2, 0), Node(47, 2, 0), Node(49, 3, 1), Node(75, 1, 0, NodeFilter.Closed), Node(52, 2, 0),
            Node(73, 3, 3, NodeFilter.Open), Node(74, 3, 3, NodeFilter.Open)), recipeOn: true);

        var tune = Assert.IsType<YoutubeTune>(decision.Tune);
        Assert.True(tune.Nodes);
        Assert.True(tune.Doubled);
        Assert.True(tune.DropQuic);
        Assert.False(tune.QuicUpgrade);
        Assert.False(decision.NothingLeft);
    }

    /// <summary>Фильтра нет и всё отвечает — рецепт не нужен.</summary>
    [Fact]
    public void OpenNodesNeedNothing()
    {
        var nodes = Enumerable.Range(0, 6).Select(i => Node(20 + i, 3, 3, NodeFilter.Open)).ToArray();
        var tune = Assert.IsType<YoutubeTune>(YoutubeTuner.Decide(Report(nodes), recipeOn: false).Tune);

        Assert.False(tune.Nodes);
        Assert.False(tune.Doubled);
        Assert.False(tune.DropQuic);
        Assert.False(tune.QuicUpgrade);
        Assert.False(tune.Active);
    }

    /// <summary>Тула 11.11: рецепт работал, узлы под фильтром 0 из 24 — десинку нечего предложить.</summary>
    [Fact]
    public void ClosedEvenWithTheRecipeLeavesNothing()
    {
        var nodes = new[] { 44, 47, 24, 28, 25, 24, 45, 29 }.Select(p => Node(p, 0, 0, NodeFilter.Closed, quicTries: 0))
            .Append(Node(45, 2, 0, NodeFilter.Open, quicTries: 0)).Append(Node(44, 2, 0, NodeFilter.Open, quicTries: 0)).ToArray();

        var decision = YoutubeTuner.Decide(Report(nodes), recipeOn: true);

        Assert.True(decision.NothingLeft);
        Assert.Contains(decision.Reasons, r => r.Contains("VPN", StringComparison.Ordinal));

        // Без рецепта во время замера VPN не предлагается: сперва — рецепт.
        Assert.False(YoutubeTuner.Decide(Report(nodes), recipeOn: false).NothingLeft);
    }

    /// <summary>
    /// Рецепт и quic_upgrade в самом пресете (V14 / V14 Lite): не обещать того, что надстройка
    /// не применит (14.11 — три решения на экране, строка winws2 та же).
    /// </summary>
    [Fact]
    public void APresetWithItsOwnRecipeIsNotPromisedAnything()
    {
        var decision = YoutubeTuner.Decide(Report(
            Node(42, 3, 2), Node(43, 2, 2), Node(22, 3, 1), Node(22, 2, 1), Node(22, 2, 3),
            Node(43, 3, 3, NodeFilter.Open), Node(43, 2, 3, NodeFilter.Open)), recipeOn: true, presetHasRecipe: true, presetHasQuicUpgrade: true);

        var tune = Assert.IsType<YoutubeTune>(decision.Tune);
        Assert.False(tune.Nodes);
        Assert.False(tune.Doubled);
        Assert.False(tune.QuicUpgrade);
        Assert.False(tune.Active);
        Assert.Contains(decision.Choices, c => c.Verdict == "уже в пресете");
        Assert.Contains(decision.Choices, c => c.Verdict == "усилен в пресете");
        Assert.DoesNotContain(decision.Choices, c => c.What == "Малое окно");
    }

    /// <summary>Пресет с рецептом, но без quic_upgrade (V13 YT FIX) при потерях QUIC получает только QuicUpgrade.</summary>
    [Fact]
    public void YtFixWithoutQuicUpgradeGetsOnlyQuicUpgrade()
    {
        var decision = YoutubeTuner.Decide(Report(
            Node(42, 3, 2), Node(43, 2, 2), Node(22, 3, 2), Node(22, 2, 2), Node(22, 2, 3),
            Node(43, 3, 3, NodeFilter.Open), Node(43, 2, 3, NodeFilter.Open)), recipeOn: true, presetHasRecipe: true, presetHasQuicUpgrade: false);

        var tune = Assert.IsType<YoutubeTune>(decision.Tune);
        Assert.False(tune.Nodes);
        Assert.False(tune.DropQuic);
        Assert.True(tune.QuicUpgrade);
        Assert.True(tune.Active);
    }

    [Fact]
    public void TooFewNodesDecideNothing() =>
        Assert.Null(YoutubeTuner.Decide(Report(Node(20, 3, 3), Node(21, 3, 3)), recipeOn: false).Tune);

    private static ZapretPreset Shipped(string name) =>
        new PresetReader().Load(Path.Combine(Repository()!, "presets", name + ".txt"));

    private static string? Repository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NetZapret.sln")))
                return dir.FullName;
        }

        return null;
    }

    /// <summary>Надстройка на V13 Lite даёт то же, что несёт пресет YT FIX.</summary>
    [Fact]
    public void TheAddonTurnsAnyPresetIntoYtFix()
    {
        if (Repository() is null)
            return;

        var tune = new YoutubeTune { Nodes = true, Doubled = true, FarMs = 41 };
        var preset = YoutubeAddon.Apply(Shipped("Universal V13 Lite"), tune);

        Assert.Contains(YoutubeAddon.LuaInit, preset.GlobalArguments);
        Assert.Contains("--wf-tcp-empty=1", preset.GlobalArguments);
        Assert.Contains(preset.GlobalArguments, a => a.StartsWith("--wf-raw-filter=", StringComparison.Ordinal) && a.Contains("74.125.0.0"));

        // Шаг по имени — первым в секциях googlevideo и youtube.
        var named = preset.Sections.Where(YoutubeAddon.IsVideoNameSection).ToList();
        Assert.NotEmpty(named);
        Assert.All(named, s => Assert.Equal("nz_first2:reset:far=41", s.DesyncRecipes[0]));

        // Секции SYN — прямо над IP fallback.
        int fallback = preset.Sections.ToList().FindIndex(s => s.Name.Contains("IP fallback", StringComparison.Ordinal));
        Assert.Equal("nz_first2:syn:far=41:scale=1", preset.Sections[fallback - 2].DesyncRecipes[0]);
        Assert.Equal("nz_first2:syn:far=41", preset.Sections[fallback - 1].DesyncRecipes[0]);

        // Строка: пересчёт окна встал в секции, свой рецепт уносит шаг по имени.
        Assert.Contains(ScaleRamp.Step, WinwsCommandLine.Build(preset));
        Assert.Equal(["nz_first2:reset:far=41"], PresetCompanions.ForDomains(preset, Path.Combine(Repository()!, "vendor", "zapret-gui"), ["rr1---sn-abc.googlevideo.com"]));
    }

    /// <summary>Пресет со своим рецептом (YT FIX) решил за себя; QUIC выбрасывается и у него.</summary>
    [Fact]
    public void YtFixKeepsItsOwnRecipeButQuicCanStillGo()
    {
        if (Repository() is null)
            return;

        var original = Shipped("Universal V13 YT FIX");
        var preset = YoutubeAddon.Apply(original, new YoutubeTune { Nodes = true, Doubled = true, DropQuic = true });

        Assert.Equal(original.GlobalArguments, preset.GlobalArguments);
        Assert.Equal(original.Sections.Count + 1, preset.Sections.Count);
        Assert.Equal(["drop"], preset.Sections[0].DesyncRecipes);
        Assert.Contains("--filter-udp=443", preset.Sections[0].RawArguments);
        // Выброс QUIC ограничен зарубежными сетями видео Google — кэш провайдера не трогается (№63, Aclerr).
        Assert.Contains("--ipset-ip=74.125.0.0/16,173.194.0.0/16,209.85.128.0/17,172.217.0.0/16", preset.Sections[0].RawArguments);
    }

    /// <summary>Надстройка QuicUpgrade добавляет nz-quic-upgrade.lua и шаг после fake в QUIC-секции YouTube, но не дублирует в V14.</summary>
    [Fact]
    public void QuicUpgradeAddonAppliesToV13AndSkipsV14()
    {
        if (Repository() is null)
            return;

        var v13 = YoutubeAddon.Apply(Shipped("Universal V13 Lite"), new YoutubeTune { QuicUpgrade = true });
        Assert.Contains(YoutubeAddon.QuicUpgradeLuaInit, v13.GlobalArguments);
        var quicSections = v13.Sections.Where(YoutubeAddon.IsVideoQuicSection).ToList();
        Assert.Equal(2, quicSections.Count);
        Assert.All(quicSections, s => Assert.Equal(YoutubeAddon.QuicUpgradeStep, s.DesyncRecipes[^1]));

        // V14 Lite уже несёт quic_upgrade: надстройка не дублирует ни --lua-init, ни шаг.
        var v14Original = Shipped("Universal V14 Lite");
        var v14 = YoutubeAddon.Apply(v14Original, new YoutubeTune { QuicUpgrade = true });
        Assert.Equal(v14Original.GlobalArguments, v14.GlobalArguments);
        Assert.All(v14.Sections.Where(YoutubeAddon.IsVideoQuicSection),
            s => Assert.Single(s.DesyncRecipes, r => r == YoutubeAddon.QuicUpgradeStep));
    }

    /// <summary>
    /// Если после применения перестал отвечать живой кэш провайдера (№63, Aclerr, 14.11:
    /// rostelecom-ovb5 жил на QUIC 3 из 3 и стал 0 из 3), перезамер обязан откатить настройку,
    /// даже когда зарубежные узлы по TCP не просели.
    /// </summary>
    [Fact]
    public void ABrokenProviderCacheTriggersRollback()
    {
        var foreign = Enumerable.Range(0, 10).Select(i => Node(65, 2, 0)).ToArray();
        var cacheBefore = new VideoNode
        {
            Host = "rr1---rostelecom-ovb5" + VideoNodes.Zone,
            Address = "79.133.76.44",
            Cache = true,
            Tries = 3,
            Tcp = 0,
            QuicTries = 3,
            Quic = 3,
            PingMs = 5,
        };
        var cacheAfter = cacheBefore with { Quic = 0 };

        var before = Report(foreign) with { CacheNode = cacheBefore };
        var after = Report(foreign) with { CacheNode = cacheAfter };

        var (worse, said) = Supervisor.VideoNodesRun.Compare(before, after);

        Assert.True(worse);
        Assert.Contains("кэш провайдера перестал отвечать", said);

        // Если ещё до применения HTTPS /generate_204 на «кэше» не работал (отчёт NZ-306BA7,
        // 15.12: зарубежный rr1---tzfraa-cd с таймаутом HTTPS), ложного отката быть не должно.
        var beforeBrokenHttp = before with { CacheHttpOk = false };
        var (worseAfterDeadHttp, saidAfterDeadHttp) = Supervisor.VideoNodesRun.Compare(beforeBrokenHttp, after);
        Assert.False(worseAfterDeadHttp);
        Assert.DoesNotContain("кэш провайдера перестал отвечать", saidAfterDeadHttp);
    }

    /// <summary>При рецепте с удвоением окна сводка честно указывает 131 КБ.</summary>
    [Fact]
    public void DoubledWindowRecipeIsNotedInDetails()
    {
        var report = Report(Node(50, 3, 0)) with
        {
            Recipe = "Пресет: Universal V13 YT FIX; рецепт узлов видео есть: nz_first2:syn:far=35:scale=1.",
        };

        Assert.Contains(report.Details, line => line.Contains("131 КБ", StringComparison.Ordinal));
    }

    /// <summary>
    /// «Записать» без изменений строки — без перезапуска (14.11: перезапуск и перезамер
    /// показали разброс 27 → 21 как «стало хуже»).
    /// </summary>
    [Fact]
    public void OnlyARealChangeOfTheLineCounts()
    {
        Assert.True(YoutubeAddon.SameLine(null, new YoutubeTune()));
        Assert.True(YoutubeAddon.SameLine(new YoutubeTune { Doubled = true, FarMs = 41 }, null));
        Assert.True(YoutubeAddon.SameLine(new YoutubeTune { Nodes = true, FarMs = 41 }, new YoutubeTune { Nodes = true, FarMs = 41, Summary = "другой замер" }));
        Assert.False(YoutubeAddon.SameLine(null, new YoutubeTune { DropQuic = true }));
        Assert.False(YoutubeAddon.SameLine(new YoutubeTune { Nodes = true, FarMs = 41 }, new YoutubeTune { Nodes = true, FarMs = 20 }));

        // YT FIX: рецепт пресета, надстройка его не трогает — «рецепт, окно вдвое» и «ничего» одно.
        Assert.True(YoutubeAddon.SameLine(new YoutubeTune { Nodes = true, Doubled = true, FarMs = 41 }, new YoutubeTune(), presetHasRecipe: true));
        Assert.False(YoutubeAddon.SameLine(new YoutubeTune { Nodes = true }, new YoutubeTune { DropQuic = true }, presetHasRecipe: true));
        Assert.False(YoutubeAddon.SameLine(null, new YoutubeTune { QuicUpgrade = true }, presetHasRecipe: true, presetHasQuicUpgrade: false));
        Assert.True(YoutubeAddon.SameLine(null, new YoutubeTune { QuicUpgrade = true }, presetHasRecipe: true, presetHasQuicUpgrade: true));
    }

    /// <summary>
    /// Перезамер без десинка — голая сеть, а не настройка: не повод откатывать (14.11,
    /// greyoceanx: перемерили до подъёма движков, 23 → 14, автонастройка откатилась).
    /// </summary>
    [Fact]
    public void AMeasureWithoutDesyncIsNotWorse()
    {
        var nodes = Enumerable.Range(0, 10).Select(i => Node(50, 3, 0)).ToArray();
        var before = Report(nodes);
        var bare = new VideoNodesReport { Nodes = nodes.Select(n => n with { Tcp = 1 }).ToArray(), Desync = false };

        Assert.False(Supervisor.VideoNodesRun.Compare(before, bare).Worse);
        Assert.True(Supervisor.VideoNodesRun.Compare(before, bare with { Desync = true }).Worse);
    }

    [Fact]
    public void NoTuneNoChange()
    {
        if (Repository() is null)
            return;

        var original = Shipped("Universal V13 Lite");

        Assert.Same(original, YoutubeAddon.Apply(original, null));
        Assert.Same(original, YoutubeAddon.Apply(original, new YoutubeTune()));
    }

    [Fact]
    public void V14OverridesApplyFarAlwaysResetAfterDisableDoubledAndExtraCidrs()
    {
        if (Repository() is null)
            return;

        var v14 = Shipped("Universal V14");
        Assert.Equal(35, YoutubeAddon.PresetFarMs(v14));
        Assert.True(YoutubeAddon.PresetHasDoubled(v14));

        var tuned = YoutubeAddon.Apply(v14, new YoutubeTune
        {
            OverrideFarMs = 45,
            AlwaysSmallWindow = true,
            ResetAfterSeconds = 1.6,
            ExtraWindowCidrs = ["192.178.0.0/16"],
        });

        Assert.Equal(45, YoutubeAddon.PresetFarMs(tuned));
        var resetSteps = tuned.Sections.SelectMany(s => s.DesyncRecipes)
            .Where(r => r.StartsWith("nz_first2:reset", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(resetSteps);
        Assert.All(resetSteps, r =>
        {
            Assert.Contains("far=45", r);
            Assert.Contains("resetafter=1.6", r);
        });

        var synSections = tuned.Sections
            .Where(s => s.DesyncRecipes.Any(r => r.StartsWith("nz_first2:syn", StringComparison.Ordinal)))
            .ToList();
        Assert.Equal(2, synSections.Count);
        Assert.All(synSections, s => Assert.Contains(s.DesyncRecipes, r => r.Contains("far=45") && r.Contains(":always")));
        Assert.Contains(synSections[1].RawArguments, a => a.StartsWith("--ipset-ip=", StringComparison.Ordinal) && a.Contains("192.178.0.0/16"));

        // DisableDoubled снимает scale=1, --out-range=a, --payload=all и --wf-tcp-empty=1.
        var light = YoutubeAddon.Apply(v14, new YoutubeTune { DisableDoubled = true });
        Assert.False(YoutubeAddon.PresetHasDoubled(light));
        Assert.DoesNotContain("--wf-tcp-empty=1", light.GlobalArguments);
        var mainSyn = light.Sections.First(s => s.DesyncRecipes.Any(r => r.StartsWith("nz_first2:syn", StringComparison.Ordinal)));
        Assert.DoesNotContain("--out-range=a", mainSyn.RawArguments);
        Assert.DoesNotContain("--payload=all", mainSyn.RawArguments);
    }

    [Fact]
    public void CustomTcpRecipesKeepNzFirst2ResetFirstAndOrderThumbnailsAboveSite()
    {
        if (Repository() is null)
            return;

        Assert.NotNull(RecipeCatalog.Find("fake-fakedsplit"));

        var v14 = Shipped("Universal V14");
        var tuned = YoutubeAddon.Apply(v14, new YoutubeTune
        {
            SiteRecipeId = "fake-fakedsplit",
            ThumbnailsRecipeId = "seqovl-4pda",
            VideoRecipeId = "fake-multidisorder",
        });

        int idxVideo = tuned.Sections.ToList().FindIndex(s => s.Name == "YouTube: автонастройка (узлы видео)");
        int idxThumb = tuned.Sections.ToList().FindIndex(s => s.Name == "YouTube: автонастройка (превью)");
        int idxSite = tuned.Sections.ToList().FindIndex(s => s.Name == "YouTube: автонастройка (сайт)");

        Assert.True(idxVideo >= 0);
        Assert.True(idxThumb >= 0);
        Assert.True(idxSite > idxThumb, "Секция превью (nz-i-ytimg.txt) обязана стоять выше сайта (nz-youtube.txt)");

        foreach (int idx in new[] { idxVideo, idxThumb, idxSite })
            Assert.StartsWith("nz_first2:reset", tuned.Sections[idx].DesyncRecipes[0], StringComparison.Ordinal);
    }

    [Fact]
    public void QuicFakeBlobAndDropCacheQuicIpApplyCleanlyOnV14()
    {
        if (Repository() is null)
            return;

        var v14 = Shipped("Universal V14");
        var tuned = YoutubeAddon.Apply(v14, new YoutubeTune
        {
            QuicFakeBlob = "nz-quic_initial_www_google_com_2.bin",
            DropCacheQuicIp = "79.133.76.44",
        });

        Assert.Contains($"--blob={YoutubeAddon.QuicBlobAlias}:@bin/nz-quic_initial_www_google_com_2.bin", tuned.GlobalArguments);
        Assert.Equal("YouTube: QUIC к кэшу провайдера — выброшен", tuned.Sections[0].Name);
        Assert.Contains("--ipset-ip=79.133.76.44", tuned.Sections[0].RawArguments);

        var quicSections = tuned.Sections.Where(YoutubeAddon.IsVideoQuicSection).ToList();
        Assert.NotEmpty(quicSections);
        Assert.All(quicSections, s => Assert.Contains(s.DesyncRecipes, r => r.Contains($"blob={YoutubeAddon.QuicBlobAlias}")));
    }

    [Fact]
    public void OfflineAndAllVpnGuardsProduceNoTune()
    {
        var offline = new VideoNodesReport
        {
            Nodes = [Node(50, 0, 0, NodeFilter.Closed)],
            Desync = true,
            InternetReachable = false,
        };
        var offDecision = YoutubeTuner.Decide(offline, YoutubeSymptoms.None, null, null);
        Assert.Null(offDecision.Tune);
        Assert.Contains(offDecision.Choices, c => c.What == "Интернет" && c.EffectiveTone == YoutubeChoiceTone.Danger);

        var allVpn = new VideoNodesReport
        {
            Nodes = Enumerable.Range(0, 6).Select(i => new VideoNode
            {
                Host = $"rr1---sn-v{i}{VideoNodes.Zone}",
                Address = $"198.18.0.{i + 10}",
                Tunnelled = true,
            }).ToList(),
            Parts =
            [
                new YoutubePartResult { Kind = YoutubePartKind.Site, Label = "Страница YouTube", Host = "www.youtube.com", Address = "198.18.0.2", Tunnelled = true },
            ],
            Desync = true,
        };
        var vpnDecision = YoutubeTuner.Decide(allVpn, YoutubeSymptoms.None, null, null);
        Assert.Null(vpnDecision.Tune);
        Assert.Contains(vpnDecision.Choices, c => c.Verdict == "идёт через VPN");
    }

    [Fact]
    public void ForeignHostsShieldAndCustomRecipesAutoFixWhenAllowedAndWarnWithoutAdmin()
    {
        var nodes = Enumerable.Range(0, 6).Select(i => Node(40, 2, 0, NodeFilter.GoogleOnly)).ToArray();
        var report = Report(nodes) with { ForeignHosts = ["www.youtube.com", "rr1---sn.googlevideo.com"] };

        // Без прав администратора и без структурированных правок — предупреждения и защита от ложного DropQuic.
        var warnOnly = YoutubeTuner.Decide(
            report,
            YoutubeSymptoms.RareOrSlow,
            trials: null,
            new YoutubeTunerContext
            {
                CanWriteHosts = false,
                RecipeOn = true,
                PresetHasRecipe = true,
                PresetHasQuicUpgrade = true,
                ShieldBypassedDomains = ["www.youtube.com ← правило «youtube.com» (напрямую)"],
                CustomYoutubeRecipes = ["«YouTube — видео» (рецепт Разрез по имени)"],
                BrowserDohBrowsers = ["Chrome (Cloudflare)"],
            });

        Assert.NotNull(warnOnly.Tune);
        Assert.False(warnOnly.Tune!.DropQuic);
        Assert.Empty(warnOnly.RemoveForeignHosts);
        Assert.Contains(warnOnly.Choices, c => c.What == "Чужие строки hosts" && c.EffectiveTone == YoutubeChoiceTone.Warn);
        Assert.Contains(warnOnly.Choices, c => c.What == "Щит десинка" && c.EffectiveTone == YoutubeChoiceTone.Warn);
        Assert.Contains(warnOnly.Choices, c => c.What == "Свой рецепт в «Маршрутах»" && c.EffectiveTone == YoutubeChoiceTone.Warn);
        Assert.Contains(warnOnly.Choices, c => c.What == "DNS в браузере (DoH)" && c.EffectiveTone == YoutubeChoiceTone.Warn);
        Assert.Contains(warnOnly.Choices, c => c.Verdict.Contains("hosts/щит", StringComparison.Ordinal));

        // С правами администратора и конкретными правками — автонастройка чистит hosts, щит, ручной рецепт и подмену QUIC.
        var autoFix = YoutubeTuner.Decide(
            report,
            YoutubeSymptoms.RareOrSlow,
            trials: null,
            new YoutubeTunerContext
            {
                CanWriteHosts = true,
                RecipeOn = true,
                PresetHasRecipe = true,
                PresetHasQuicUpgrade = true,
                ShieldBypassedDomains = ["www.youtube.com ← правило «youtube.com» (напрямую)"],
                ShieldRuleFixes = [new TuneRuleFix(TuneRuleFixKind.RemoveShieldRule, Core.Rules.MatchKind.Domain, "www.youtube.com", "www.youtube.com", "правило «напрямую»")],
                CustomYoutubeRecipeFixes = [new TuneRuleFix(TuneRuleFixKind.ClearManualRecipe, Core.Rules.MatchKind.HostList, "config/lists/googlevideo.txt", "YouTube — видео", "перекрывает nz_first2")],
                PresetFakeSwaps =
                [
                    new FakeSwap("Universal V14", "youtube.com (QUIC по имени)", 0, "fake_default_quic"),
                    new FakeSwap("Universal V14", "Steam", 0, "fake_default_tls"),
                ],
            });

        Assert.True(autoFix.HasCleanupFixes);
        Assert.False(autoFix.Tune!.DropQuic);
        Assert.Equal(["www.youtube.com", "rr1---sn.googlevideo.com"], autoFix.RemoveForeignHosts);
        Assert.Equal(2, autoFix.RuleFixes.Count);
        var swap = Assert.Single(autoFix.ClearFakeSwaps);
        Assert.Equal("youtube.com (QUIC по имени)", swap.Section);
        Assert.Contains(autoFix.Choices, c => c.What == "Чужие строки hosts" && c.On && c.EffectiveTone == YoutubeChoiceTone.Accent);
        Assert.Contains(autoFix.Choices, c => c.What == "Щит десинка" && c.On && c.EffectiveTone == YoutubeChoiceTone.Accent);
        Assert.Contains(autoFix.Choices, c => c.What == "Свой рецепт в «Маршрутах»" && c.On && c.EffectiveTone == YoutubeChoiceTone.Accent);
        Assert.Contains(autoFix.Choices, c => c.What == "Подделки секций" && c.On && c.EffectiveTone == YoutubeChoiceTone.Accent);
    }

    [Fact]
    public void V14QuicBlobLadderStepsThroughBlobsBeforeExhausting()
    {
        var nodes = Enumerable.Range(0, 6).Select(i => Node(30, 3, 2, NodeFilter.GoogleOnly)).ToArray();
        var report = Report(nodes);

        var first = YoutubeTuner.Decide(
            report,
            YoutubeSymptoms.StreamsFreeze,
            trials: null,
            new YoutubeTunerContext
            {
                RecipeOn = true,
                PresetHasRecipe = true,
                PresetHasQuicUpgrade = true,
                AvailableQuicBlobs = YoutubeTuner.QuicBlobLadder,
            });
        Assert.Equal("nz-quic_initial_www_google_com_2.bin", first.Tune!.QuicFakeBlob);

        var second = YoutubeTuner.Decide(
            report,
            YoutubeSymptoms.StreamsFreeze,
            trials: null,
            new YoutubeTunerContext
            {
                CurrentTune = first.Tune,
                RecipeOn = true,
                PresetHasRecipe = true,
                PresetHasQuicUpgrade = true,
                AvailableQuicBlobs = YoutubeTuner.QuicBlobLadder,
            });
        Assert.Equal("nz-quic_initial_www_google_com_3.bin", second.Tune!.QuicFakeBlob);

        Assert.Null(YoutubeTuner.PickNextQuicBlob(YoutubeTuner.QuicBlobLadder[^1], YoutubeTuner.QuicBlobLadder));
    }

    [Fact]
    public void ProviderCacheDeadQuicGetsDropCacheIpAndQuicOnlyCacheIsProtected()
    {
        var foreign = Enumerable.Range(0, 6).Select(i => Node(30, 3, 3, NodeFilter.Open)).ToArray();
        var tcpOnlyCache = new VideoNode
        {
            Host = "rr1---rtk-tula1" + VideoNodes.Zone,
            Address = "79.133.76.44",
            Cache = true,
            Tries = 3,
            Tcp = 3,
            QuicTries = 3,
            Quic = 0,
            PingMs = 6,
        };

        var dropCache = YoutubeTuner.Decide(
            Report(foreign) with { CacheNode = tcpOnlyCache },
            YoutubeSymptoms.PopularStall,
            trials: null,
            new YoutubeTunerContext { RecipeOn = true, PresetHasRecipe = true, PresetHasQuicUpgrade = true });
        Assert.Equal("79.133.76.44", dropCache.Tune!.DropCacheQuicIp);

        var quicOnlyCache = tcpOnlyCache with { Tcp = 0, Quic = 3 };
        var keepCache = YoutubeTuner.Decide(
            Report(foreign) with { CacheNode = quicOnlyCache },
            YoutubeSymptoms.PopularStall,
            trials: null,
            new YoutubeTunerContext { RecipeOn = true, PresetHasRecipe = true, PresetHasQuicUpgrade = true });
        Assert.Null(keepCache.Tune!.DropCacheQuicIp);
        Assert.Contains(keepCache.Choices, c => c.Verdict == "живёт только на QUIC");
    }

    [Fact]
    public void MetrosetAllClosedPassingWithSmallWindowEnablesAlwaysAndFarOverrideOnV14()
    {
        var nodes = new[] { 38, 39, 40, 41, 37 }.Select(p => Node(p, 1, 0, NodeFilter.Closed))
            .Append(Node(39, 3, 3, NodeFilter.Open))
            .ToArray();

        var decision = YoutubeTuner.Decide(
            Report(nodes),
            YoutubeSymptoms.RareOrSlow,
            trials: null,
            new YoutubeTunerContext
            {
                RecipeOn = true,
                PresetHasRecipe = true,
                PresetHasQuicUpgrade = true,
                PresetFarMs = 35,
                PresetHasDoubled = true,
            });

        Assert.True(decision.Tune!.AlwaysSmallWindow);
        Assert.Equal(41, decision.Tune.OverrideFarMs);
        Assert.True(decision.Tune.DropQuic);
        Assert.False(decision.NothingLeft);
    }

    [Fact]
    public void ThumbnailsExtraCidrAndSitePinAreAppliedInDecision()
    {
        Assert.Equal("192.178.0.0/16", VideoNodes.ExtraWindowCidrFor("192.178.41.6"));
        Assert.Null(VideoNodes.ExtraWindowCidrFor("74.125.10.1"));
        Assert.Null(VideoNodes.ExtraWindowCidrFor("1.2.3.4"));

        var foreign = Enumerable.Range(0, 6).Select(i => Node(28, 3, 3, NodeFilter.GoogleOnly)).ToArray();
        var report = Report(foreign) with
        {
            Parts =
            [
                new YoutubePartResult
                {
                    Kind = YoutubePartKind.Site,
                    Label = "Страница YouTube",
                    Host = "www.youtube.com",
                    Address = "142.250.74.78",
                    Tries = 2,
                    TcpOk = 0,
                    TlsOk = 0,
                    AsideTcpOk = false,
                    Detail = "TCP закрыт и мимо десинка",
                },
                new YoutubePartResult
                {
                    Kind = YoutubePartKind.Thumbnails,
                    Label = "Превью роликов",
                    Host = "i.ytimg.com",
                    Address = "192.178.41.6",
                    Tries = 2,
                    TcpOk = 2,
                    TlsOk = 0,
                    Detail = "TLS таймаут",
                },
            ],
        };

        var pin = new YoutubeServicePinPick("youtube", "YouTube", "config/lists/youtube.txt", "www.youtube.com", "64.233.162.198");
        var decision = YoutubeTuner.Decide(
            report,
            YoutubeSymptoms.SiteBroken | YoutubeSymptoms.ThumbnailsBroken,
            new YoutubeTrialResults { SitePin = pin, ThumbnailsExtraCidr = "192.178.0.0/16" },
            new YoutubeTunerContext { RecipeOn = true, PresetHasRecipe = true, PresetHasQuicUpgrade = true });

        Assert.Equal(pin, decision.ServicePin);
        Assert.Equal("youtube", decision.Tune!.AppliedServicePin);
        Assert.Contains("192.178.0.0/16", decision.Tune.ExtraWindowCidrs!);
    }

    [Fact]
    public void CompareCatchesBrokenPartsAndForeignHttpStall()
    {
        var nodes = Enumerable.Range(0, 6).Select(i => Node(30, 3, 3, NodeFilter.GoogleOnly)).ToArray();
        var okSite = new YoutubePartResult
        {
            Kind = YoutubePartKind.Site,
            Label = "Страница YouTube",
            Host = "www.youtube.com",
            Address = "142.250.74.78",
            Tries = 2,
            TcpOk = 2,
            TlsOk = 2,
            BestTlsMs = 45,
        };
        var deadSite = okSite with { TlsOk = 0, BestTlsMs = null };

        var before = Report(nodes) with { Parts = [okSite], ForeignHttpOk = true };
        var brokenPart = Report(nodes) with { Parts = [deadSite], ForeignHttpOk = true };
        var brokenHttp = Report(nodes) with { Parts = [okSite], ForeignHttpOk = false };

        var (worsePart, saidPart) = Supervisor.VideoNodesRun.Compare(before, brokenPart);
        Assert.True(worsePart);
        Assert.Contains("сломалось ранее работавших частей YouTube", saidPart);

        var (worseHttp, saidHttp) = Supervisor.VideoNodesRun.Compare(before, brokenHttp);
        Assert.True(worseHttp);
        Assert.Contains("HTTPS /generate_204", saidHttp);
    }

    [Fact]
    public void ServicePinApplyAndRollbackStoredWorksInTempFiles()
    {
        if (Repository() is null)
            return;

        var dir = Path.Combine(Path.GetTempPath(), $"nz-yt-pin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var hostsPath = Path.Combine(dir, "hosts");
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var solutionsPath = Path.Combine(Repository()!, "config", "pin-solutions.yaml");
            File.WriteAllText(hostsPath, "127.0.0.1 localhost\r\n");

            var pin = new YoutubeServicePinPick("youtube", "YouTube", "config/lists/youtube.txt", "www.youtube.com", "64.233.162.198");
            var applied = Supervisor.VideoNodesRun.ApplyServicePin(pin, haveIpV6: false, rulesPath, hostsPath, solutionsPath);
            Assert.True(applied.Ok, applied.Error);
            Assert.Single(applied.Applied);
            Assert.Contains("www.youtube.com", File.ReadAllText(hostsPath));
            Assert.Contains("youtube", File.ReadAllText(rulesPath));

            var err = Supervisor.VideoNodesRun.RollbackStoredServicePin("youtube", rulesPath, hostsPath, solutionsPath);
            Assert.Null(err);
            Assert.DoesNotContain("www.youtube.com", File.ReadAllText(hostsPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void WinwsDryRunAcceptsAllYoutubeAddonModesWhenBinaryExists()
    {
        // winws2.exe — бинарник Windows PE, на Linux/macOS его запускать нельзя.
        if (!OperatingSystem.IsWindows())
            return;

        var repo = Repository();
        if (repo is null)
            return;

        var zapretRoot = Path.Combine(repo, "build", "engines", "zapret");
        var winws = Path.Combine(zapretRoot, "exe", "winws2.exe");
        if (!File.Exists(winws))
            return;

        var providers = LuaModules.Providers(LuaModules.Scan(Path.Combine(zapretRoot, "lua")));
        var v14 = Shipped("Universal V14");
        var v13 = Shipped("Universal V13 Lite");

        void CheckDryRun(string label, ZapretPreset preset, bool probe)
        {
            var args = probe
                ? WinwsCommandLine.ProbeLine(preset, null)
                : WinwsCommandLine.Build(preset);
            Assert.NotNull(args);

            var psi = new System.Diagnostics.ProcessStartInfo(winws)
            {
                WorkingDirectory = zapretRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["__COMPAT_LAYER"] = "RunAsInvoker";
            psi.ArgumentList.Add("--dry-run");
            bool shiftedUdp = false;
            foreach (var a in args!)
            {
                if (!shiftedUdp && a.StartsWith("--wf-udp-out=", StringComparison.Ordinal))
                {
                    psi.ArgumentList.Add(a + ",65531");
                    shiftedUdp = true;
                }
                else
                {
                    psi.ArgumentList.Add(a);
                }
            }
            if (!shiftedUdp)
                psi.ArgumentList.Add("--wf-udp-out=65531");

            using var p = System.Diagnostics.Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(15_000);
            Assert.True(p.ExitCode == 0, $"{label}: exit={p.ExitCode}\nERR: {stderr}\nOUT: {stdout}");
        }

        var fullV14 = YoutubeAddon.Apply(v14, new YoutubeTune
        {
            SiteRecipeId = "fake-fakedsplit",
            ThumbnailsRecipeId = "seqovl-4pda",
            VideoRecipeId = "fake-multidisorder",
            QuicFakeBlob = "nz-quic_initial_www_google_com_2.bin",
            DropCacheQuicIp = "79.133.76.44",
            OverrideFarMs = 45,
            AlwaysSmallWindow = true,
            ResetAfterSeconds = 1.6,
            ExtraWindowCidrs = ["192.178.0.0/16"],
        }, zapretRoot, providers);
        CheckDryRun("V14 full overrides + recipes + quic blob + cache drop", fullV14, probe: false);
        CheckDryRun("V14 ProbeLine full overrides", fullV14, probe: true);

        CheckDryRun("V14 DisableDoubled", YoutubeAddon.Apply(v14, new YoutubeTune { DisableDoubled = true }, zapretRoot, providers), probe: false);
        CheckDryRun("V14 DropQuic + cache drop", YoutubeAddon.Apply(v14, new YoutubeTune { DropQuic = true, DropCacheQuicIp = "79.133.76.44" }, zapretRoot, providers), probe: false);
        CheckDryRun("V13 Lite Nodes + Doubled + QuicUpgrade + fake-fakedsplit", YoutubeAddon.Apply(v13, new YoutubeTune
        {
            Nodes = true,
            Doubled = true,
            FarMs = 41,
            QuicUpgrade = true,
            SiteRecipeId = "fake-fakedsplit",
        }, zapretRoot, providers), probe: false);
    }

    /// <summary>
    /// Случай 21.12 11:45: страница www.youtube.com, превью и TCP узлов видео не открылись (0/30),
    /// QUIC 30/30 прошёл — нельзя советовать «переведите только Превью видео, само видео останется на десинке».
    /// </summary>
    [Fact]
    public void SiteFailureWithDeadTcpDoesNotSuggestThumbnailsOnlyVpnAndSetsNothingLeft()
    {
        var nodes = Enumerable.Range(0, 10).Select(i => Node(22 + i * 2, tcp: 0, quic: 3, NodeFilter.Closed)).ToArray();
        var report = Report(nodes) with
        {
            Parts =
            [
                new YoutubePartResult { Kind = YoutubePartKind.Site, Label = "Страница YouTube", Host = "www.youtube.com", Address = "142.251.157.4", Tries = 2, TcpOk = 1, TlsOk = 0, QuicTries = 3, QuicOk = 3, Detail = "TLS таймаут" },
                new YoutubePartResult { Kind = YoutubePartKind.Thumbnails, Label = "Превью роликов", Host = "i.ytimg.com", Address = "142.251.145.6", Tries = 2, TcpOk = 1, TlsOk = 0, QuicTries = 3, QuicOk = 3, Detail = "TLS таймаут" },
                new YoutubePartResult { Kind = YoutubePartKind.Avatars, Label = "Аватарки каналов", Host = "yt3.ggpht.com", Address = "142.251.153.13", Tries = 2, TcpOk = 1, TlsOk = 0, QuicTries = 3, QuicOk = 0, Detail = "TLS таймаут" },
            ],
        };

        var trials = new YoutubeTrialResults
        {
            Site = new YoutubeRecipePick(null, null, "ни один не открыл", 8),
            Thumbnails = new YoutubeRecipePick(null, null, "ни один не открыл", 8),
            Video = new YoutubeRecipePick(null, null, "ни один не открыл", 8),
        };

        var decision = YoutubeTuner.Decide(
            report,
            YoutubeSymptoms.PopularStall,
            trials,
            new YoutubeTunerContext { RecipeOn = true, PresetHasRecipe = true, PresetHasQuicUpgrade = true });

        Assert.True(decision.NothingLeft);
        Assert.False(decision.SuggestThumbnailsVpn);
        Assert.Contains(decision.Choices, c => c.What == "Страница YouTube" && c.Verdict.Contains("VPN", StringComparison.Ordinal) && c.EffectiveTone == YoutubeChoiceTone.Danger);
        Assert.DoesNotContain(decision.Choices, c => c.Why.Contains("только часть «Превью видео»", StringComparison.Ordinal));
        Assert.Contains(decision.Choices, c => c.What == "Рецепт узлов видео" && c.EffectiveTone == YoutubeChoiceTone.Warn && c.Why.Contains("проверено TCP-рецептов: 8", StringComparison.Ordinal));
    }

    /// <summary>
    /// Совет «только Превью видео в VPN» уместен, только когда страница и видео работают;
    /// при мёртвых узлах видео (NothingLeft) он снимается.
    /// </summary>
    [Fact]
    public void ThumbnailsOnlyVpnDependsOnSiteAndVideoHealth()
    {
        var okSite = new YoutubePartResult { Kind = YoutubePartKind.Site, Label = "Страница YouTube", Host = "www.youtube.com", Address = "142.251.157.4", Tries = 2, TcpOk = 2, TlsOk = 2, BestTlsMs = 60, QuicTries = 3, QuicOk = 3, Detail = "отвечает (60 мс)" };
        var deadThumbs = new YoutubePartResult { Kind = YoutubePartKind.Thumbnails, Label = "Превью роликов", Host = "i.ytimg.com", Address = "142.251.145.6", Tries = 2, TcpOk = 2, TlsOk = 0, QuicTries = 3, QuicOk = 0, Detail = "TLS таймаут" };
        var trials = new YoutubeTrialResults { Thumbnails = new YoutubeRecipePick(null, null, "ни один не открыл", 8) };
        var ctx = new YoutubeTunerContext { RecipeOn = true, PresetHasRecipe = true, PresetHasQuicUpgrade = true };

        var okNodes = Enumerable.Range(0, 6).Select(i => Node(25 + i, tcp: 3, quic: 3)).ToArray();
        var thumbsOnly = YoutubeTuner.Decide(Report(okNodes) with { Parts = [okSite, deadThumbs] }, YoutubeSymptoms.ThumbnailsBroken, trials, ctx);
        Assert.True(thumbsOnly.SuggestThumbnailsVpn);
        Assert.False(thumbsOnly.NothingLeft);

        var deadNodes = Enumerable.Range(0, 6).Select(i => Node(45 + i, tcp: 0, quic: 0, NodeFilter.Closed)).ToArray();
        var allDead = YoutubeTuner.Decide(Report(deadNodes) with { Parts = [okSite, deadThumbs] }, YoutubeSymptoms.ThumbnailsBroken, trials, ctx);
        Assert.True(allDead.NothingLeft);
        Assert.False(allDead.SuggestThumbnailsVpn);
        Assert.DoesNotContain(allDead.Choices, c => c.Why.Contains("только часть «Превью видео»", StringComparison.Ordinal));
    }

    /// <summary>Если первая попытка встала по TCP и сорвалась по TLS, последующий TCP таймаут не затирает причину.</summary>
    [Fact]
    public void PickTcpTlsFailureDetailPreservesTlsFailureOverLaterTcpTimeout()
    {
        Assert.Equal("TLS таймаут", DiscordNodes.PickTcpTlsFailureDetail("TLS таймаут", "TCP таймаут", tcpOk: 1));
        Assert.Equal("TLS: ответа нет", DiscordNodes.PickTcpTlsFailureDetail("ответа нет", "TCP таймаут", tcpOk: 1));
        Assert.Equal("TCP таймаут", DiscordNodes.PickTcpTlsFailureDetail(null, "TCP таймаут", tcpOk: 0));
    }

    [Fact]
    public void YoutubeTuneCleanup_applies_and_rolls_back_hosts_rules_and_swaps()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nz-yt-clean-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var hostsPath = Path.Combine(dir, "hosts");
            var rulesPath = Path.Combine(dir, "rules.user.yaml");
            var settingsPath = Path.Combine(dir, "netzapret.json");

            File.WriteAllText(hostsPath, "127.0.0.1 localhost\r\n142.250.74.78 www.youtube.com\r\n");

            var rules = Core.Rules.UserRulesFile.Load(rulesPath);
            rules.Set(Core.Rules.MatchKind.Domain, "www.youtube.com", Core.Rules.RoutingMode.Direct);
            rules.Set(Core.Rules.MatchKind.HostList, "config/lists/googlevideo.txt", Core.Rules.RoutingMode.Desync, recipe: "multidisorder");
            rules.Set(Core.Rules.MatchKind.HostList, "config/lists/i-ytimg.txt", Core.Rules.RoutingMode.Proxy);
            rules.Save();

            var settings = AppSettings.Fresh with
            {
                PresetName = "Universal V14",
                FakeSwaps = [new FakeSwap("Universal V14", "youtube.com (QUIC по имени)", 0, "fake_default_quic")],
            };
            settings.Save(settingsPath);

            var recipeFixes = Supervisor.TuneCleanup.FindCustomYoutubeRecipeFixes(rulesPath);
            Assert.Single(recipeFixes, f => f.Value == "config/lists/googlevideo.txt");

            var allFixes = new List<TuneRuleFix>(recipeFixes)
            {
                new(TuneRuleFixKind.RemoveShieldRule, Core.Rules.MatchKind.Domain, "www.youtube.com", "www.youtube.com", "правило «напрямую»"),
            };

            var applied = Supervisor.TuneCleanup.ApplyForeignHostsAndRules(["www.youtube.com"], allFixes, rulesPath, hostsPath);
            Assert.True(applied.Ok, applied.Error);

            var clearSwaps = new[] { new TuneFakeSwapFix("Universal V14", "youtube.com (QUIC по имени)", 0, "fake_default_quic", "конфликт") };
            var (saved, removedSwaps) = Supervisor.VideoNodesRun.SaveWithRemovedSwaps(new YoutubeTune(), settingsPath, clearFakeSwaps: clearSwaps);
            Assert.Empty(saved.FakeSwaps);
            Assert.Single(removedSwaps);
            Assert.DoesNotContain("www.youtube.com", File.ReadAllText(hostsPath));
            var afterRules = Core.Rules.RulesShare.Read(rulesPath);
            Assert.Contains(afterRules, r => r.Matches("config/lists/i-ytimg.txt") && r.Mode == Core.Rules.RoutingMode.Proxy);
            Assert.DoesNotContain(afterRules, r => r.Matches("www.youtube.com"));
            Assert.DoesNotContain(afterRules, r => r.Matches("config/lists/googlevideo.txt") && !string.IsNullOrWhiteSpace(r.Recipe));

            var err = Supervisor.TuneCleanup.RollbackForeignHostsAndRules(applied.Applied, rulesPath, hostsPath);
            Assert.Null(err);
            var restored = Supervisor.VideoNodesRun.Save(null, settingsPath, restoreFakeSwaps: removedSwaps);
            Assert.Single(restored.FakeSwaps);
            Assert.Contains("142.250.74.78 www.youtube.com", File.ReadAllText(hostsPath));
            var backRules = Core.Rules.RulesShare.Read(rulesPath);
            Assert.Contains(backRules, r => r.Matches("www.youtube.com") && r.Mode == Core.Rules.RoutingMode.Direct);
            Assert.Contains(backRules, r => r.Matches("config/lists/googlevideo.txt") && r.Recipe == "multidisorder");
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void YoutubeTuner_thumbs_covered_by_removable_foreign_hosts_defers_vpn_and_cleans_hosts()
    {
        var nodes = Enumerable.Range(0, 6).Select(i => Node(25 + i, tcp: 3, quic: 3, NodeFilter.Open)).ToList();
        var brokenThumbs = new YoutubePartResult
        {
            Kind = YoutubePartKind.Thumbnails,
            Label = "Превью видео",
            Host = "i.ytimg.com",
            Address = "142.250.74.78",
            Tries = 2,
            TcpOk = 2,
            TlsOk = 0,
            Detail = "TLS не прошёл",
        };
        var report = new VideoNodesReport
        {
            Nodes = nodes,
            Parts = [brokenThumbs],
            ForeignHosts = ["i.ytimg.com"],
            Desync = true,
        };

        var adminDecision = YoutubeTuner.Decide(
            report,
            YoutubeSymptoms.ThumbnailsBroken,
            trials: null,
            new YoutubeTunerContext
            {
                CanWriteHosts = true,
                RecipeOn = true,
                PresetHasRecipe = true,
                PresetHasQuicUpgrade = true,
            });

        Assert.False(adminDecision.SuggestThumbnailsVpn);
        Assert.False(adminDecision.NothingLeft);
        Assert.Contains("i.ytimg.com", adminDecision.RemoveForeignHosts);
        Assert.Contains(adminDecision.Choices, c =>
            c.What.Contains("i.ytimg.com")
            && c.Verdict.Contains("очистки hosts")
            && c.EffectiveTone == YoutubeChoiceTone.Warn);

        // Без прав администратора снять hosts нельзя — совет про VPN для превью остаётся.
        var nonAdminDecision = YoutubeTuner.Decide(
            report,
            YoutubeSymptoms.ThumbnailsBroken,
            trials: null,
            new YoutubeTunerContext
            {
                CanWriteHosts = false,
                RecipeOn = true,
                PresetHasRecipe = true,
                PresetHasQuicUpgrade = true,
            });

        Assert.Empty(nonAdminDecision.RemoveForeignHosts);
        Assert.True(nonAdminDecision.SuggestThumbnailsVpn);
    }

    [Fact]
    public void VideoNodesRun_SelectPartsForRecipeTrial_skips_parts_covered_by_removable_foreign_hosts()
    {
        var site = new YoutubePartResult
        {
            Kind = YoutubePartKind.Site,
            Label = "Сайт",
            Host = "www.youtube.com",
            Address = "142.250.74.78",
            Tries = 2,
            TcpOk = 2,
            TlsOk = 0,
            Detail = "TLS не прошёл",
        };
        var thumbs = new YoutubePartResult
        {
            Kind = YoutubePartKind.Thumbnails,
            Label = "Превью",
            Host = "i.ytimg.com",
            Address = "142.250.74.79",
            Tries = 2,
            TcpOk = 2,
            TlsOk = 0,
            Detail = "TLS не прошёл",
        };
        var report = new VideoNodesReport
        {
            Nodes = [],
            Parts = [site, thumbs],
            ForeignHosts = ["i.ytimg.com"],
            Desync = true,
        };

        var withAdmin = Supervisor.VideoNodesRun.SelectPartsForRecipeTrial(report, canWriteHosts: true);
        Assert.True(withAdmin.NeedSite);
        Assert.False(withAdmin.NeedThumbs);

        var bothForeign = report with { ForeignHosts = ["www.youtube.com", "i.ytimg.com"] };
        var bothSkipped = Supervisor.VideoNodesRun.SelectPartsForRecipeTrial(bothForeign, canWriteHosts: true);
        Assert.False(bothSkipped.NeedSite);
        Assert.False(bothSkipped.NeedThumbs);

        // Без прав администратора чужие hosts не снимаются — подбор рецептов не пропускается.
        var withoutAdmin = Supervisor.VideoNodesRun.SelectPartsForRecipeTrial(bothForeign, canWriteHosts: false);
        Assert.True(withoutAdmin.NeedSite);
        Assert.True(withoutAdmin.NeedThumbs);
    }

    [Fact]
    public void YoutubeAddon_DropQuic_and_DropCacheQuic_insert_after_leading_pass_through_sections()
    {
        var passSection = new ZapretSection
        {
            Name = "Исключения (pass)",
            HostListPaths = ["lists/exclude.txt"],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = ["pass"],
            IsPassThrough = true,
            RawArguments = ["--name=Исключения (pass)", "--filter-tcp=443", "--lua-desync=pass"],
        };
        var quicSection = new ZapretSection
        {
            Name = "youtube.com (QUIC)",
            HostListPaths = ["lists/youtube.txt"],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = ["fake:blob=quic_google"],
            RawArguments = ["--name=youtube.com (QUIC)", "--filter-udp=443", "--lua-desync=fake:blob=quic_google"],
        };
        var preset = new ZapretPreset
        {
            Name = "PassFirst",
            FilePath = "PassFirst.txt",
            GlobalArguments = ["--blob=quic_google:@bin/quic_initial_www_google_com.bin"],
            Sections = [passSection, quicSection],
        };

        var withDropQuic = YoutubeAddon.Apply(preset, new YoutubeTune { DropQuic = true });
        Assert.Equal("Исключения (pass)", withDropQuic.Sections[0].Name);
        Assert.Contains("QUIC к узлам видео", withDropQuic.Sections[1].Name);

        var withCacheDrop = YoutubeAddon.Apply(preset, new YoutubeTune { DropCacheQuicIp = "185.221.46.44" });
        Assert.Equal("Исключения (pass)", withCacheDrop.Sections[0].Name);
        Assert.Contains("QUIC к кэшу провайдера", withCacheDrop.Sections[1].Name);
    }

    [Fact]
    public void YoutubeAddon_and_DiscordAddon_skip_recipe_with_missing_lua_module_when_providers_passed()
    {
        var preset = new ZapretPreset
        {
            Name = "MinimalNo16kb",
            FilePath = "MinimalNo16kb.txt",
            GlobalArguments = ["--lua-init=@lua/zapret-antidpi.lua"],
            Sections =
            [
                new ZapretSection
                {
                    Name = "youtube.com",
                    HostListPaths = ["lists/youtube.txt"],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["multidisorder"],
                    RawArguments = ["--name=youtube.com", "--filter-tcp=443", "--hostlist=lists/youtube.txt", "--lua-desync=multidisorder"],
                },
                new ZapretSection
                {
                    Name = "discord.com",
                    HostListPaths = ["lists/discord.txt"],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["multidisorder"],
                    RawArguments = ["--name=discord.com", "--filter-tcp=443", "--hostlist=lists/discord.txt", "--lua-desync=multidisorder"],
                },
            ],
        };

        // Имитируем карту Lua-модулей, в которой функция рецепта ttl-ladder живёт в неподключённом zapret-16kb.lua.
        var ttlRecipe = RecipeCatalog.Find("ttl-ladder")!;
        var stepFn = ttlRecipe.Steps[0].Split(':')[0];
        var providers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [stepFn] = "zapret-16kb.lua",
        };

        var ytWithProviders = YoutubeAddon.Apply(preset, new YoutubeTune { SiteRecipeId = "ttl-ladder" }, zapretRoot: null, providers);
        Assert.DoesNotContain(ytWithProviders.Sections, s => s.Name.Contains("автонастройка (сайт)"));

        var dcWithProviders = DiscordAddon.Apply(preset, new DiscordTune { MainRecipeId = "ttl-ladder" }, zapretRoot: null, providers);
        Assert.DoesNotContain(dcWithProviders.Sections, s => s.Name.Contains("автонастройка (сайт и чат)"));
    }
}

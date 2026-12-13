using System.Globalization;
using System.Net;
using System.Net.Sockets;
using NetZapret.Core;

namespace NetZapret.Zapret;

/// <summary>
/// Надстройка автонастройки YouTube поверх любого пресета (<see cref="YoutubeTune"/>):
/// рецепт узлов видео <c>nz_first2</c> (и подстройка его параметров поверх V14 / YT FIX),
/// подобранные TCP-рецепты сайта, превью и узлов видео, смена QUIC-подделки, <c>quic_upgrade</c>
/// и выброс мёртвого QUIC.
/// </summary>
public static class YoutubeAddon
{
    /// <summary>Модуль, который несёт шаг <c>nz_first2</c>.</summary>
    public const string LuaInit = "--lua-init=@lua/nz-video.lua";

    /// <summary>Модуль, который несёт шаг <c>quic_upgrade</c> (Flowseal 2.0.0, MIT).</summary>
    public const string QuicUpgradeLuaInit = "--lua-init=@lua/nz-quic-upgrade.lua";

    /// <summary>Имя шага усиления QUIC (ставится после <c>fake</c> в QUIC-секциях YouTube).</summary>
    public const string QuicUpgradeStep = "quic_upgrade";

    /// <summary>Псевдоним поддельного QUIC-пакета, подбираемого автонастройкой.</summary>
    public const string QuicBlobAlias = "nz_yt_quic";

    /// <summary>Сети узлов видео, где множитель окна можно занизить: их подтверждения в перехвате.</summary>
    public static IReadOnlyList<(string From, string To)> MainNets { get; } =
        [("74.125.0.0", "74.125.255.255"), ("173.194.0.0", "173.194.255.255")];

    private const string MainCidr = "74.125.0.0/16,173.194.0.0/16";

    /// <summary>Запасные сети узлов — среди фронтов Google: здесь окно без множителя, 64 КБ.</summary>
    private const string SpareCidr = "209.85.128.0/17,172.217.0.0/16";

    /// <summary>Применяет настройку; без неё или без нужды — тот же пресет.</summary>
    public static ZapretPreset Apply(
        ZapretPreset preset,
        YoutubeTune? tune,
        string? zapretRoot = null,
        IReadOnlyDictionary<string, string>? luaProviders = null)
    {
        if (tune is not { Active: true })
            return preset;

        var globals = preset.GlobalArguments.ToList();
        var sections = preset.Sections.ToList();
        var declaredBlobs = LuaModules.BlobsOf(preset);
        var extraCidrs = CleanIpv4Cidrs(tune.ExtraWindowCidrs);

        bool hasRecipe = globals.Concat(sections.SelectMany(s => s.RawArguments))
            .Any(a => a.StartsWith("--lua-desync=nz_first2", StringComparison.Ordinal));

        int effectiveFar = tune.OverrideFarMs ?? tune.FarMs;
        string resetStep = BuildResetStep(effectiveFar, tune.ResetAfterSeconds);
        bool nzActive = hasRecipe;

        // 1. Добавление nz_first2 на пресеты без него (например V13 Lite) либо ради доп. подсети.
        if ((tune.Nodes || extraCidrs.Count > 0) && !hasRecipe)
        {
            bool doubled = tune.Nodes && tune.Doubled && !tune.DisableDoubled && Capture(globals);

            if (!globals.Contains(LuaInit))
                globals.Add(LuaInit);

            for (int i = 0; i < sections.Count; i++)
            {
                if (IsVideoNameSection(sections[i]))
                    sections[i] = WithNameStep(sections[i], resetStep);
            }

            // Над IP fallback, как в YT FIX: SYN к узлам должна взять секция по адресам узлов.
            int at = sections.FindIndex(s => s.Name.Contains("IP fallback", StringComparison.OrdinalIgnoreCase));
            if (at < 0)
                at = sections.Count;

            var synSections = new List<ZapretSection>(2);
            if (tune.Nodes)
            {
                synSections.Add(SynSection(
                    "YouTube: узлы видео, малое окно по надобности",
                    MainCidr,
                    BuildSynStep(effectiveFar, scale: doubled, always: tune.AlwaysSmallWindow),
                    doubled));
            }

            var spareList = new List<string>();
            if (tune.Nodes)
                spareList.Add(SpareCidr);
            spareList.AddRange(extraCidrs);

            if (spareList.Count > 0)
            {
                synSections.Add(SynSection(
                    "YouTube: узлы видео, малое окно по надобности, запасные сети",
                    string.Join(',', spareList),
                    BuildSynStep(effectiveFar, scale: false, always: tune.AlwaysSmallWindow),
                    all: false));
            }

            sections.InsertRange(at, synSections);
            nzActive = true;
        }
        else if (hasRecipe && HasWindowOverride(tune, extraCidrs))
        {
            // 2. Точечная подстройка nz_first2 поверх пресета (V14 / V14 Lite / YT FIX).
            int presetFar = PresetFarMs(preset) ?? 35;
            int targetFar = tune.OverrideFarMs ?? presetFar;
            resetStep = BuildResetStep(targetFar, tune.ResetAfterSeconds);

            bool anyScaledSynLeft = false;
            int lastSynIndex = -1;
            int spareSynIndex = -1;

            for (int i = 0; i < sections.Count; i++)
            {
                var updated = RewriteNzFirst2Section(
                    sections[i],
                    tune.OverrideFarMs,
                    tune.AlwaysSmallWindow,
                    tune.ResetAfterSeconds,
                    tune.DisableDoubled);
                sections[i] = updated;

                if (IsNzFirst2SynSection(updated))
                {
                    lastSynIndex = i;
                    bool scaled = updated.DesyncRecipes.Any(IsScaleSynStep);
                    if (scaled)
                        anyScaledSynLeft = true;
                    else
                        spareSynIndex = i;
                }
            }

            if (tune.DisableDoubled && !anyScaledSynLeft)
                globals.RemoveAll(a => a.Equals("--wf-tcp-empty=1", StringComparison.Ordinal));

            if (extraCidrs.Count > 0)
            {
                if (spareSynIndex >= 0)
                {
                    sections[spareSynIndex] = AppendIpSetCidrs(sections[spareSynIndex], extraCidrs);
                }
                else
                {
                    int insertAt = lastSynIndex >= 0
                        ? lastSynIndex + 1
                        : sections.FindIndex(s => s.Name.Contains("IP fallback", StringComparison.OrdinalIgnoreCase));
                    if (insertAt < 0)
                        insertAt = sections.Count;

                    sections.Insert(insertAt, SynSection(
                        "YouTube: дополнительные сети малого окна",
                        string.Join(',', extraCidrs),
                        BuildSynStep(targetFar, scale: false, always: tune.AlwaysSmallWindow),
                        all: false));
                }
            }
        }
        else if (hasRecipe)
        {
            // Сохраняем актуальный шаг reset из пресета для вставки в пользовательские TCP-секции ниже.
            resetStep = FindPresetResetStep(sections) ?? resetStep;
        }

        // 3. Подобранные TCP-рецепты каталога (ставятся непосредственно перед соответствующей секцией пресета
        //    и обязательно несут nz_first2:reset первым шагом, чтобы не ломать малое окно — разбор 11.11).
        if (ResolveSteps(tune.VideoRecipeId, preset, luaProviders, declaredBlobs) is { } videoSteps)
        {
            int at = FindFirstSection(sections, IsGooglevideoTcpSection);
            if (at < 0)
                at = FirstNonPassIndex(sections);

            var full = nzActive ? PrependReset(resetStep, videoSteps) : videoSteps;
            sections.Insert(at, TcpHostlistSection(
                "YouTube: автонастройка (узлы видео)",
                "80,443",
                "lists/nz-googlevideo.txt",
                full));
        }

        // Превью (i-ytimg.txt) обязаны стоять ВЫШЕ youtube.txt (в youtube.txt лежит ytimg.com).
        int siteAt = FindFirstSection(sections, IsYoutubeSiteTcpSection);
        if (siteAt < 0)
            siteAt = FirstNonPassIndex(sections);

        if (ResolveSteps(tune.ThumbnailsRecipeId, preset, luaProviders, declaredBlobs) is { } thumbSteps)
        {
            var full = nzActive ? PrependReset(resetStep, thumbSteps) : thumbSteps;
            sections.Insert(siteAt, TcpHostlistSection(
                "YouTube: автонастройка (превью)",
                "80,443",
                "lists/nz-i-ytimg.txt",
                full));
            siteAt++;
        }

        if (ResolveSteps(tune.SiteRecipeId, preset, luaProviders, declaredBlobs) is { } siteSteps)
        {
            var full = nzActive ? PrependReset(resetStep, siteSteps) : siteSteps;
            sections.Insert(siteAt, TcpHostlistSection(
                "YouTube: автонастройка (сайт)",
                "80,443",
                "lists/nz-youtube.txt",
                full));
        }

        // 4. QUIC: выброс мёртвого QUIC, смена образца подделки либо усиление quic_upgrade.
        var cacheDropIp = NormalizeIpv4(tune.DropCacheQuicIp);

        if (tune.DropQuic)
        {
            sections.Insert(0, DropQuicSection(cacheDropIp));
        }
        else
        {
            if (cacheDropIp is not null)
                sections.Insert(0, DropCacheQuicSection(cacheDropIp));

            string? quicBlob = ResolveQuicBlob(tune.QuicFakeBlob, zapretRoot, globals);
            if (quicBlob is not null)
            {
                for (int i = 0; i < sections.Count; i++)
                {
                    if (!IsVideoQuicSection(sections[i]))
                        continue;

                    sections[i] = ReplaceFakeBlob(sections[i], quicBlob);
                }
            }

            if (tune.QuicUpgrade)
            {
                bool hasQuicUpgrade = globals.Concat(sections.SelectMany(s => s.RawArguments))
                    .Any(a => a.StartsWith("--lua-desync=" + QuicUpgradeStep, StringComparison.Ordinal));

                if (!hasQuicUpgrade)
                {
                    bool applied = false;

                    for (int i = 0; i < sections.Count; i++)
                    {
                        if (!IsVideoQuicSection(sections[i]))
                            continue;

                        sections[i] = WithTrailingStep(sections[i], QuicUpgradeStep);
                        applied = true;
                    }

                    if (applied && !globals.Contains(QuicUpgradeLuaInit))
                        globals.Add(QuicUpgradeLuaInit);
                }
            }
        }

        return preset with { GlobalArguments = globals, Sections = sections };
    }

    /// <summary>Порог <c>far</c> (мс) шага <c>nz_first2</c> в пресете; <c>null</c> — шага или параметра нет.</summary>
    public static int? PresetFarMs(ZapretPreset preset)
    {
        foreach (var step in preset.Sections.SelectMany(s => s.DesyncRecipes))
        {
            if (!step.StartsWith("nz_first2:", StringComparison.Ordinal))
                continue;

            foreach (var part in step.Split(':').Skip(1))
            {
                if (part.StartsWith("far=", StringComparison.Ordinal)
                    && int.TryParse(part["far=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int far))
                {
                    return far;
                }
            }
        }

        return null;
    }

    /// <summary>Есть ли в пресете удвоение окна (<c>nz_first2:syn:…:scale=</c>).</summary>
    public static bool PresetHasDoubled(ZapretPreset preset) =>
        preset.Sections.SelectMany(s => s.DesyncRecipes).Any(IsScaleSynStep);

    /// <summary>Текущий файл подделки QUIC в QUIC-секции YouTube пресета; <c>null</c> — нет.</summary>
    public static string? PresetQuicBlob(ZapretPreset preset)
    {
        var slot = FakeChoice.Slots(preset)
            .FirstOrDefault(s => s.Udp && (s.Section.Contains("youtube", StringComparison.OrdinalIgnoreCase)
                                           || s.Hints.Contains("quic_google", StringComparison.OrdinalIgnoreCase)));
        return slot is null ? null : (slot.BlobFile ?? slot.Blob);
    }

    /// <summary>
    /// Даёт ли смена настройки другую строку winws2. Нет — перезапуск движков и перезамер
    /// ни к чему: 14.11 «Записать» без изменений перезапустило движки, перемерило, и разброс
    /// (27 → 21 из 30) читался как «стало хуже».
    /// </summary>
    public static bool SameLine(YoutubeTune? a, YoutubeTune? b, bool presetHasRecipe = false, bool presetHasQuicUpgrade = false)
    {
        string Key(YoutubeTune? raw)
        {
            var t = raw is { Active: true } ? raw : new YoutubeTune();

            bool nodes = !presetHasRecipe && t.Nodes;
            bool doubled = nodes && t.Doubled && !t.DisableDoubled;
            int far = nodes ? (t.OverrideFarMs ?? t.FarMs) : 0;
            bool quicUpgrade = !presetHasQuicUpgrade && !t.DropQuic && t.QuicUpgrade;
            string quicBlob = t.DropQuic ? string.Empty : Norm(t.QuicFakeBlob);
            string cacheIp = NormalizeIpv4(t.DropCacheQuicIp) ?? string.Empty;
            int? overrideFar = presetHasRecipe ? t.OverrideFarMs : null;
            bool always = (nodes || presetHasRecipe) && t.AlwaysSmallWindow;
            double? resetAfter = (nodes || presetHasRecipe) ? t.ResetAfterSeconds : null;
            bool disableDoubled = presetHasRecipe && t.DisableDoubled;
            string cidrs = string.Join(',', CleanIpv4Cidrs(t.ExtraWindowCidrs).OrderBy(x => x, StringComparer.Ordinal));

            return string.Join('|',
                nodes ? "1" : "0",
                doubled ? "1" : "0",
                far.ToString(CultureInfo.InvariantCulture),
                t.DropQuic ? "1" : "0",
                quicUpgrade ? "1" : "0",
                Norm(t.SiteRecipeId),
                Norm(t.ThumbnailsRecipeId),
                Norm(t.VideoRecipeId),
                quicBlob,
                cacheIp,
                overrideFar?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                always ? "1" : "0",
                resetAfter?.ToString("0.##", CultureInfo.InvariantCulture) ?? string.Empty,
                disableDoubled ? "1" : "0",
                cidrs);
        }

        return string.Equals(Key(a), Key(b), StringComparison.Ordinal);

        static string Norm(string? s) => string.IsNullOrWhiteSpace(s) ? string.Empty : s.Trim().ToLowerInvariant();
    }

    /// <summary>Что включено — словами, для журнала и карточки.</summary>
    public static string Describe(YoutubeTune tune)
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(tune.SiteRecipeId))
            parts.Add($"сайт: {RecipeTitle(tune.SiteRecipeId)}");

        if (!string.IsNullOrWhiteSpace(tune.ThumbnailsRecipeId))
            parts.Add($"превью: {RecipeTitle(tune.ThumbnailsRecipeId)}");

        if (!string.IsNullOrWhiteSpace(tune.VideoRecipeId))
            parts.Add($"узлы видео: {RecipeTitle(tune.VideoRecipeId)}");

        if (tune.Nodes)
            parts.Add($"рецепт узлов видео{(tune.Doubled && !tune.DisableDoubled ? ", окно вдвое шире" : string.Empty)}, далёкие — от {tune.OverrideFarMs ?? tune.FarMs} мс");
        else if (tune.OverrideFarMs is { } far)
            parts.Add($"далёкие узлы от {far} мс");

        if (tune.AlwaysSmallWindow)
            parts.Add("малое окно сразу (always)");

        if (tune.DisableDoubled)
            parts.Add("окно 64 КБ (без scale=1)");

        if (tune.ResetAfterSeconds is { } ra)
            parts.Add($"сброс через {ra:0.#} с");

        if (tune.ExtraWindowCidrs is { Count: > 0 } cidrs)
            parts.Add($"малое окно на {string.Join(", ", cidrs)}");

        if (tune.DropQuic)
        {
            parts.Add(string.IsNullOrWhiteSpace(tune.DropCacheQuicIp)
                ? "QUIC к узлам видео выброшен"
                : $"QUIC к узлам видео и кэшу {tune.DropCacheQuicIp} выброшен");
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(tune.DropCacheQuicIp))
                parts.Add($"QUIC выброшен на кэше {tune.DropCacheQuicIp}");

            if (!string.IsNullOrWhiteSpace(tune.QuicFakeBlob))
                parts.Add($"подделка QUIC: {Path.GetFileNameWithoutExtension(tune.QuicFakeBlob)}");

            if (tune.QuicUpgrade)
                parts.Add("QUIC усилен (quic_upgrade)");
        }

        return parts.Count == 0 ? "ничего не меняется" : string.Join("; ", parts);
    }

    private static string RecipeTitle(string id) => RecipeCatalog.Find(id)?.Title ?? id;

    private static bool HasWindowOverride(YoutubeTune tune, IReadOnlyList<string> extraCidrs) =>
        tune.OverrideFarMs is not null
        || tune.AlwaysSmallWindow
        || tune.ResetAfterSeconds is not null
        || tune.DisableDoubled
        || extraCidrs.Count > 0;

    private static string BuildResetStep(int farMs, double? resetAfter)
    {
        var sb = new System.Text.StringBuilder("nz_first2:reset:far=");
        sb.Append(farMs.ToString(CultureInfo.InvariantCulture));
        if (resetAfter is { } ra and > 0)
            sb.Append(":resetafter=").Append(ra.ToString("0.##", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private static string BuildSynStep(int farMs, bool scale, bool always)
    {
        var sb = new System.Text.StringBuilder("nz_first2:syn:far=");
        sb.Append(farMs.ToString(CultureInfo.InvariantCulture));
        if (scale)
            sb.Append(":scale=1");
        if (always)
            sb.Append(":always");
        return sb.ToString();
    }

    private static IReadOnlyList<string> PrependReset(string resetStep, IReadOnlyList<string> steps) =>
        RecipeCatalog.IsPass(steps) ? steps : [resetStep, .. steps];

    private static string? FindPresetResetStep(List<ZapretSection> sections) =>
        sections.SelectMany(s => s.DesyncRecipes)
            .FirstOrDefault(r => r.StartsWith("nz_first2:reset", StringComparison.Ordinal));

    private static ZapretSection RewriteNzFirst2Section(
        ZapretSection section,
        int? overrideFarMs,
        bool alwaysSmallWindow,
        double? resetAfterSeconds,
        bool disableDoubled)
    {
        bool touched = false;
        bool strippedScaleFromThisSection = false;
        var raw = new List<string>(section.RawArguments.Count);
        var recipes = new List<string>(section.DesyncRecipes.Count);

        foreach (var arg in section.RawArguments)
        {
            if (arg.StartsWith("--lua-desync=nz_first2:", StringComparison.Ordinal))
            {
                var step = arg["--lua-desync=".Length..];
                var rewritten = RewriteNzFirst2Step(step, overrideFarMs, alwaysSmallWindow, resetAfterSeconds, disableDoubled, out bool strippedScale);
                if (!string.Equals(rewritten, step, StringComparison.Ordinal))
                    touched = true;
                if (strippedScale)
                    strippedScaleFromThisSection = true;

                raw.Add("--lua-desync=" + rewritten);
                recipes.Add(rewritten);
            }
            else
            {
                if (arg.StartsWith("--lua-desync=", StringComparison.Ordinal))
                    recipes.Add(arg["--lua-desync=".Length..]);
                raw.Add(arg);
            }
        }

        if (strippedScaleFromThisSection)
        {
            raw.RemoveAll(a => a.Equals("--out-range=a", StringComparison.Ordinal)
                               || a.Equals("--payload=all", StringComparison.Ordinal));
            touched = true;
        }

        return touched ? section with { RawArguments = raw, DesyncRecipes = recipes } : section;
    }

    private static string RewriteNzFirst2Step(
        string step,
        int? overrideFarMs,
        bool alwaysSmallWindow,
        double? resetAfterSeconds,
        bool disableDoubled,
        out bool strippedScale)
    {
        strippedScale = false;
        var tokens = step.Split(':').ToList();
        if (tokens.Count < 2 || tokens[0] != "nz_first2")
            return step;

        bool isSyn = tokens.Skip(1).Any(t => t == "syn");
        bool isReset = tokens.Skip(1).Any(t => t == "reset");
        bool isRamp = tokens.Skip(1).Any(t => t == "ramp");
        if (isRamp)
            return step;

        if (overrideFarMs is { } far && (isSyn || isReset))
        {
            int idx = tokens.FindIndex(1, t => t.StartsWith("far=", StringComparison.Ordinal));
            var val = $"far={far.ToString(CultureInfo.InvariantCulture)}";
            if (idx >= 0)
                tokens[idx] = val;
            else
                tokens.Add(val);
        }

        if (isSyn && disableDoubled)
        {
            int removed = tokens.RemoveAll(t => t.StartsWith("scale=", StringComparison.Ordinal));
            if (removed > 0)
                strippedScale = true;
        }

        if (isSyn && alwaysSmallWindow && !tokens.Skip(1).Contains("always"))
            tokens.Add("always");

        if (isReset && resetAfterSeconds is { } ra and > 0)
        {
            int idx = tokens.FindIndex(1, t => t.StartsWith("resetafter=", StringComparison.Ordinal));
            var val = $"resetafter={ra.ToString("0.##", CultureInfo.InvariantCulture)}";
            if (idx >= 0)
                tokens[idx] = val;
            else
                tokens.Add(val);
        }

        return string.Join(':', tokens);
    }

    private static ZapretSection AppendIpSetCidrs(ZapretSection section, IReadOnlyList<string> cidrs)
    {
        var raw = section.RawArguments.ToList();
        int idx = raw.FindIndex(a => a.StartsWith("--ipset-ip=", StringComparison.Ordinal));
        if (idx < 0)
        {
            raw.Add("--ipset-ip=" + string.Join(',', cidrs));
            return section with { RawArguments = raw };
        }

        var existing = raw[idx]["--ipset-ip=".Length..]
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        foreach (var c in cidrs)
        {
            if (!existing.Contains(c, StringComparer.OrdinalIgnoreCase))
                existing.Add(c);
        }

        raw[idx] = "--ipset-ip=" + string.Join(',', existing);
        return section with { RawArguments = raw };
    }

    private static IReadOnlyList<string>? ResolveSteps(
        string? recipeId,
        ZapretPreset preset,
        IReadOnlyDictionary<string, string>? providers,
        IReadOnlySet<string> declaredBlobs)
    {
        if (string.IsNullOrWhiteSpace(recipeId))
            return null;

        var recipe = RecipeCatalog.Find(recipeId);
        if (recipe is null || recipe.Steps.Count == 0)
            return null;

        if (providers is not null)
        {
            if (!RecipeCatalog.Check(recipe, preset, providers).Runnable)
                return null;
        }
        else if (recipe.Blobs.Any(b => !declaredBlobs.Contains(b)))
        {
            return null;
        }

        return recipe.Steps;
    }

    private static string? ResolveQuicBlob(string? blobId, string? zapretRoot, List<string> globals)
    {
        if (string.IsNullOrWhiteSpace(blobId))
            return null;

        var clean = blobId.Trim();
        if (clean.Contains('/') || clean.Contains('\\') || clean.Contains("..", StringComparison.Ordinal))
            return null;

        if (FakeChoice.BuiltIns.Any(b => string.Equals(b.Id, clean, StringComparison.Ordinal)))
            return clean;

        if (!string.IsNullOrWhiteSpace(zapretRoot))
        {
            var binPath = Path.Combine(zapretRoot, "bin", clean);
            if (!File.Exists(binPath))
                return null;
        }

        var declaration = $"--blob={QuicBlobAlias}:@bin/{clean}";
        if (!globals.Contains(declaration))
            globals.Add(declaration);

        return QuicBlobAlias;
    }

    private static ZapretSection ReplaceFakeBlob(ZapretSection section, string blobName)
    {
        bool changed = false;
        var raw = new List<string>(section.RawArguments.Count);
        var recipes = new List<string>(section.DesyncRecipes.Count);

        foreach (var arg in section.RawArguments)
        {
            if (arg.StartsWith("--lua-desync=fake:", StringComparison.Ordinal))
            {
                var step = arg["--lua-desync=".Length..];
                var parts = step.Split(':').ToList();
                int idx = parts.FindIndex(1, p => p.StartsWith("blob=", StringComparison.Ordinal));
                if (idx >= 0)
                    parts[idx] = "blob=" + blobName;
                else
                    parts.Insert(1, "blob=" + blobName);

                var updated = string.Join(':', parts);
                if (!string.Equals(updated, step, StringComparison.Ordinal))
                    changed = true;
                raw.Add("--lua-desync=" + updated);
                recipes.Add(updated);
            }
            else
            {
                if (arg.StartsWith("--lua-desync=", StringComparison.Ordinal))
                    recipes.Add(arg["--lua-desync=".Length..]);
                raw.Add(arg);
            }
        }

        return changed ? section with { RawArguments = raw, DesyncRecipes = recipes } : section;
    }

    private static IReadOnlyList<string> CleanIpv4Cidrs(IReadOnlyList<string>? cidrs)
    {
        if (cidrs is not { Count: > 0 })
            return [];

        var result = new List<string>();
        foreach (var raw in cidrs)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var parts = raw.Trim().Split('/');
            if (parts.Length != 2
                || !IPAddress.TryParse(parts[0], out var ip)
                || ip.AddressFamily != AddressFamily.InterNetwork
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int prefix)
                || prefix is < 8 or > 32)
            {
                continue;
            }

            var norm = $"{ip}/{prefix}";
            if (!result.Contains(norm, StringComparer.Ordinal))
                result.Add(norm);
        }

        return result;
    }

    private static string? NormalizeIpv4(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return IPAddress.TryParse(value.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
            ? ip.ToString()
            : null;
    }

    private static bool IsNzFirst2SynSection(ZapretSection section) =>
        section.DesyncRecipes.Any(r => r.StartsWith("nz_first2:syn", StringComparison.Ordinal));

    private static bool IsScaleSynStep(string recipe) =>
        recipe.StartsWith("nz_first2:syn", StringComparison.Ordinal)
        && recipe.Split(':').Skip(2).Any(p => p.StartsWith("scale=", StringComparison.Ordinal));

    /// <summary>
    /// Пустые подтверждения к сетям узлов — в перехват (<c>--wf-tcp-empty=1</c> и условие в
    /// сыром фильтре); <c>false</c> — у пресета фильтр файлом или полный, слить не с чем.
    /// </summary>
    private static bool Capture(List<string> globals)
    {
        const string raw = "--wf-raw-filter=";

        if (globals.Any(a => a.StartsWith("--wf-raw=", StringComparison.Ordinal))
            || globals.Any(a => a.StartsWith(raw + "@", StringComparison.Ordinal)))
        {
            return false;
        }

        var nets = string.Join(" or ", MainNets.Select(n => $"(ip.DstAddr>={n.From} and ip.DstAddr<={n.To})"));
        var ours = $"(!tcp or tcp.Syn or tcp.Rst or tcp.Fin or tcp.PayloadLength>0 or (outbound and tcp.DstPort==443 and ({nets})))";

        int index = globals.FindIndex(a => a.StartsWith(raw, StringComparison.Ordinal));

        if (index >= 0)
            globals[index] = $"{raw}({globals[index][raw.Length..]}) and {ours}";
        else
            globals.Add(raw + ours);

        if (!globals.Contains("--wf-tcp-empty=1"))
            globals.Add("--wf-tcp-empty=1");

        return true;
    }

    /// <summary>Секция по имени узлов видео: TCP, списки googlevideo или youtube, не «пропустить».</summary>
    public static bool IsVideoNameSection(ZapretSection section) =>
        !section.IsPassThrough
        && section.DesyncRecipes.Count > 0
        && section.RawArguments.Any(a => a.StartsWith("--filter-tcp=", StringComparison.Ordinal))
        && section.HostListPaths.Any(p => Bare(p) is "googlevideo.txt" or "youtube.txt");

    private static bool IsGooglevideoTcpSection(ZapretSection section) =>
        !section.IsPassThrough
        && section.RawArguments.Any(a => a.StartsWith("--filter-tcp=", StringComparison.Ordinal))
        && section.HostListPaths.Any(p => Bare(p).Equals("googlevideo.txt", StringComparison.OrdinalIgnoreCase));

    private static bool IsYoutubeSiteTcpSection(ZapretSection section) =>
        !section.IsPassThrough
        && section.RawArguments.Any(a => a.StartsWith("--filter-tcp=", StringComparison.Ordinal))
        && section.HostListPaths.Any(p => Bare(p).Equals("youtube.txt", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// QUIC-секция YouTube с <c>fake</c>: <c>quic_upgrade</c> работает только в паре после
    /// <c>fake</c> (замер 07.12: без <c>fake</c> — 0 из 30).
    /// </summary>
    public static bool IsVideoQuicSection(ZapretSection section) =>
        !section.IsPassThrough
        && section.RawArguments.Any(MatchesUdp443)
        && section.DesyncRecipes.Any(r => r.StartsWith("fake:", StringComparison.Ordinal) || r == "fake")
        && (section.HostListPaths.Any(p => Bare(p) is "googlevideo.txt" or "youtube.txt")
            || section.IpSetPaths.Any(p => Bare(p) is "ipset-youtube.txt"));

    private static bool MatchesUdp443(string arg)
    {
        const string prefix = "--filter-udp=";
        if (!arg.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        foreach (var part in arg[prefix.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part == "443")
                return true;

            int dash = part.IndexOf('-');
            if (dash > 0
                && int.TryParse(part[..dash], out int lo)
                && int.TryParse(part[(dash + 1)..], out int hi)
                && lo <= 443 && 443 <= hi)
            {
                return true;
            }
        }

        return false;
    }

    private static int FindFirstSection(List<ZapretSection> sections, Func<ZapretSection, bool> predicate)
    {
        for (int i = 0; i < sections.Count; i++)
        {
            if (predicate(sections[i]))
                return i;
        }

        return -1;
    }

    private static int FirstNonPassIndex(List<ZapretSection> sections)
    {
        for (int i = 0; i < sections.Count; i++)
        {
            if (!sections[i].IsPassThrough)
                return i;
        }

        return sections.Count;
    }

    private static ZapretSection TcpHostlistSection(string name, string ports, string hostlist, IReadOnlyList<string> steps)
    {
        var raw = new List<string>
        {
            $"--name={name}",
            $"--filter-tcp={ports}",
            $"--hostlist={hostlist}",
            "--out-range=-d8",
        };
        raw.AddRange(steps.Select(s => "--lua-desync=" + s));

        return new ZapretSection
        {
            Name = name,
            HostListPaths = [hostlist],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = steps.ToList(),
            RawArguments = raw,
        };
    }

    private static ZapretSection WithTrailingStep(ZapretSection section, string step)
    {
        var raw = section.RawArguments.ToList();
        raw.Add("--lua-desync=" + step);

        return section with { RawArguments = raw, DesyncRecipes = [.. section.DesyncRecipes, step] };
    }

    private static string Bare(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/'));
        return name.StartsWith("nz-", StringComparison.OrdinalIgnoreCase) ? name[3..] : name;
    }

    private static ZapretSection WithNameStep(ZapretSection section, string step)
    {
        var raw = section.RawArguments.ToList();
        int first = raw.FindIndex(a => a.StartsWith("--lua-desync=", StringComparison.Ordinal));
        raw.Insert(first < 0 ? raw.Count : first, "--lua-desync=" + step);

        return section with { RawArguments = raw, DesyncRecipes = [step, .. section.DesyncRecipes] };
    }

    private static ZapretSection SynSection(string name, string cidr, string step, bool all)
    {
        var raw = new List<string> { $"--name={name}", "--filter-tcp=443", $"--ipset-ip={cidr}" };

        // Пересчёт окна видит каждый исходящий пакет, пустые тоже (ScaleRamp).
        if (all)
            raw.AddRange(["--out-range=a", "--payload=all"]);

        raw.Add("--lua-desync=" + step);

        return new ZapretSection
        {
            Name = name,
            HostListPaths = [],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = [step],
            RawArguments = raw,
        };
    }

    /// <summary>
    /// QUIC к зарубежным узлам видео — выбросить первые пакеты: плеер сразу уходит на TCP.
    /// Только зарубежные сети Google (плюс опционально IP кэша провайдера, если он мёртв по QUIC и жив по TCP).
    /// </summary>
    private static ZapretSection DropQuicSection(string? extraCacheIp = null)
    {
        const string name = "YouTube: QUIC к узлам видео — выброшен";
        const string step = "drop";
        var ipset = string.IsNullOrEmpty(extraCacheIp)
            ? $"{MainCidr},{SpareCidr}"
            : $"{MainCidr},{SpareCidr},{extraCacheIp}";

        return new ZapretSection
        {
            Name = name,
            HostListPaths = ["lists/googlevideo.txt"],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = [step],
            RawArguments =
            [
                $"--name={name}", "--filter-udp=443", "--filter-l7=quic", "--hostlist=lists/googlevideo.txt",
                $"--ipset-ip={ipset}",
                "--out-range=-n8", "--payload=all", "--lua-desync=" + step,
            ],
        };
    }

    /// <summary>Выброс QUIC только на IP кэша провайдера, когда кэш мёртв по QUIC, но отвечает по TCP.</summary>
    private static ZapretSection DropCacheQuicSection(string cacheIp)
    {
        const string name = "YouTube: QUIC к кэшу провайдера — выброшен";
        const string step = "drop";

        return new ZapretSection
        {
            Name = name,
            HostListPaths = ["lists/googlevideo.txt"],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = [step],
            RawArguments =
            [
                $"--name={name}", "--filter-udp=443", "--filter-l7=quic", "--hostlist=lists/googlevideo.txt",
                $"--ipset-ip={cacheIp}",
                "--out-range=-n8", "--payload=all", "--lua-desync=" + step,
            ],
        };
    }
}

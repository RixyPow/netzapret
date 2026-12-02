namespace NetZapret.Core.Mods;

/// <summary>Сколько контента лежит внутри папки мода (помимо или вместо .dll).</summary>
public sealed record ModContentSummary(
    int ThemesCount,
    int PresetsCount,
    int ListsCount,
    int BlobsCount,
    int LuaCount,
    bool HasRules)
{
    public static ModContentSummary Empty { get; } = new(0, 0, 0, 0, 0, false);

    public bool HasAny =>
        ThemesCount > 0 || PresetsCount > 0 || ListsCount > 0 || BlobsCount > 0 || LuaCount > 0 || HasRules;

    /// <summary>Краткое описание состава контента для карточки мода.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (HasRules) parts.Add("маршруты");
        if (PresetsCount > 0) parts.Add($"пресетов: {PresetsCount}");
        if (ListsCount > 0) parts.Add($"списков: {ListsCount}");
        if (BlobsCount > 0) parts.Add($"подделок: {BlobsCount}");
        if (LuaCount > 0) parts.Add($"Lua: {LuaCount}");
        if (ThemesCount > 0) parts.Add($"тем: {ThemesCount}");
        return string.Join(", ", parts);
    }
}

/// <summary>Файл правил <c>rules.yaml</c> активного мода.</summary>
public sealed record ModRulesSource(string ModId, string ModDirectory, string RulesPath);

/// <summary>
/// Подключение контента включённых модов: темы, пресеты, маршруты, списки,
/// подделки <c>.bin</c> и Lua-модули для <c>winws2</c>.
/// </summary>
/// <remarks>
/// Учитываются только включённые и валидные моды (для модов с <c>.dll</c> — ещё и
/// с подтверждённой контрольной суммой сборки). При выключении мода или запуске
/// с <c>--no-mods</c> его контент перестаёт действовать.
/// </remarks>
public static class ModContent
{
    /// <summary>Если <c>true</c> (безопасный режим <c>--no-mods</c>), контент модов игнорируется.</summary>
    public static bool Disabled { get; set; }

    /// <summary>
    /// Необязательный делегат хоста окна, сообщающий, предоставляет ли сейчас хотя бы один
    /// активный мод собственный выход туннеля (<c>RegisterTunnelExit</c>).
    /// </summary>
    public static Func<bool>? HasTunnelExitCallback { get; set; }

    /// <summary><c>true</c>, если сейчас активен хотя бы один выход туннеля от модов.</summary>
    public static bool HasActiveTunnelExits()
    {
        if (Disabled)
            return false;

        try
        {
            return HasTunnelExitCallback?.Invoke() ?? false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Префикс синхронизированных файлов модов в папках движка Zapret.</summary>
    public const string AssetPrefix = "mod-";

    /// <summary>Подсчитывает, какой контент лежит в папке конкретного мода.</summary>
    public static ModContentSummary Inspect(string modDirectory)
    {
        if (!Directory.Exists(modDirectory))
            return ModContentSummary.Empty;

        int themes = 0;
        var themesDir = Path.Combine(modDirectory, "themes");
        if (Directory.Exists(themesDir))
        {
            themes = Directory.EnumerateDirectories(themesDir)
                .Count(d => File.Exists(Path.Combine(d, "theme.json")));
        }

        int presets = CountFiles(Path.Combine(modDirectory, "presets"), "*.txt");
        int lists = CountFiles(Path.Combine(modDirectory, "lists"), "*.txt");
        int blobs = CountFiles(Path.Combine(modDirectory, "blobs"), "*.bin")
            + CountFiles(Path.Combine(modDirectory, "blobs"), "*.hex");
        int lua = CountFiles(Path.Combine(modDirectory, "lua"), "*.lua");
        bool rules = File.Exists(Path.Combine(modDirectory, "rules.yaml"));

        return new ModContentSummary(themes, presets, lists, blobs, lua, rules);
    }

    /// <summary>Все включённые и допущенные к работе моды на диске.</summary>
    public static IReadOnlyList<InstalledMod> ActiveMods(string? modsDirectory = null, string? statePath = null)
    {
        if (Disabled)
            return [];

        var root = Path.GetFullPath(modsDirectory ?? ModDiscovery.DefaultDirectory);
        if (!Directory.Exists(root))
            return [];

        var state = ModsState.Load(statePath ?? ModsState.DefaultPath);
        if (state.Enabled.Count == 0)
            return [];

        var result = new List<InstalledMod>();

        // Проверяем state.IsEnabled / PendingDeletes по имени папки ДО InspectFolder,
        // чтобы не хэшировать все файлы выключенных и удаляемых модов.
        foreach (var sub in Directory.EnumerateDirectories(root).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            var folder = Path.GetFileName(sub);

            if (string.IsNullOrEmpty(folder) || folder.StartsWith('.'))
                continue;

            if (!state.IsEnabled(folder) || state.PendingDeletes.Contains(folder, StringComparer.OrdinalIgnoreCase))
                continue;

            var mod = ModDiscovery.InspectFolder(sub, folder);

            if (mod.Problem is not null || mod.Manifest is null)
                continue;

            if (!state.IsEnabled(mod.Id) || state.PendingDeletes.Contains(mod.Id, StringComparer.OrdinalIgnoreCase))
                continue;

            bool needsHash = mod.RequiresTrustConfirmation || state.IsTamperedCatalogMod(mod.Id, mod.IntegritySha256);
            if (needsHash && !state.IsHashTrusted(mod.Id, mod.IntegritySha256))
                continue;

            result.Add(mod);
        }

        return result;
    }

    /// <summary>Папки тем (<c>mods\&lt;id&gt;\themes\&lt;theme&gt;</c>) всех активных модов.</summary>
    public static IReadOnlyList<string> ThemeFolders(string? modsDirectory = null, string? statePath = null)
    {
        var folders = new List<string>();

        foreach (var mod in ActiveMods(modsDirectory, statePath))
        {
            var dir = Path.Combine(mod.Directory, "themes");
            if (!Directory.Exists(dir))
                continue;

            foreach (var sub in Directory.EnumerateDirectories(dir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                if (File.Exists(Path.Combine(sub, "theme.json")))
                    folders.Add(sub);
            }
        }

        return folders;
    }

    /// <summary>Файлы пресетов (<c>mods\&lt;id&gt;\presets\*.txt</c>) всех активных модов.</summary>
    public static IReadOnlyList<string> PresetFiles(string? modsDirectory = null, string? statePath = null)
    {
        var files = new List<string>();

        foreach (var mod in ActiveMods(modsDirectory, statePath))
        {
            var dir = Path.Combine(mod.Directory, "presets");
            if (!Directory.Exists(dir))
                continue;

            files.AddRange(Directory.EnumerateFiles(dir, "*.txt").OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
        }

        return files;
    }

    /// <summary>Файлы маршрутов (<c>mods\&lt;id&gt;\rules.yaml</c>) всех активных модов.</summary>
    public static IReadOnlyList<ModRulesSource> RuleFiles(string? modsDirectory = null, string? statePath = null)
    {
        var files = new List<ModRulesSource>();

        foreach (var mod in ActiveMods(modsDirectory, statePath))
        {
            var path = Path.Combine(mod.Directory, "rules.yaml");
            if (File.Exists(path))
                files.Add(new ModRulesSource(mod.Id, mod.Directory, path));
        }

        return files;
    }

    /// <summary>
    /// Синхронизирует списки, подделки и Lua-модули активных модов в папки движка Zapret
    /// под префиксом <c>mod-&lt;id&gt;-</c>, не трогая файлы Zapret GUI и <c>nz-*</c>.
    /// Устаревшие <c>mod-*</c> от выключенных или удалённых модов вычищаются.
    /// </summary>
    public static IReadOnlyList<string> SyncZapretAssets(
        string zapretRoot,
        string? modsDirectory = null,
        string? statePath = null)
    {
        if (string.IsNullOrWhiteSpace(zapretRoot) || !Directory.Exists(zapretRoot))
            return [];

        var copied = new List<string>();
        var desired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        (string ModSub, string ZapretSub, string Pattern)[] mappings =
        [
            ("lists", "lists", "*.txt"),
            ("blobs", "bin", "*.bin"),
            ("blobs", "bin", "*.hex"),
            ("lua", "lua", "*.lua"),
        ];

        foreach (var mod in ActiveMods(modsDirectory, statePath))
        {
            foreach (var (modSub, zapretSub, pattern) in mappings)
            {
                var srcDir = Path.Combine(mod.Directory, modSub);
                if (!Directory.Exists(srcDir) || ModDiscovery.IsReparsePoint(srcDir))
                    continue;

                var dstDir = Path.Combine(zapretRoot, zapretSub);
                Directory.CreateDirectory(dstDir);

                foreach (var srcFile in Directory.EnumerateFiles(srcDir, pattern))
                {
                    if (ModDiscovery.IsReparsePoint(srcFile))
                        continue;

                    var name = Path.GetFileName(srcFile);
                    var targetName = $"{AssetPrefix}{mod.Id}-{name}";
                    var targetPath = Path.Combine(dstDir, targetName);
                    desired.Add(Path.GetFullPath(targetPath));

                    try
                    {
                        if (!SameFileContent(srcFile, targetPath))
                            File.Copy(srcFile, targetPath, overwrite: true);

                        copied.Add(Path.Combine(zapretSub, targetName));
                    }
                    catch (Exception)
                    {
                        // Занятый файл не должен ронять запуск движка.
                    }
                }
            }
        }

        // Убираем устаревшие mod-* файлы от отключённых или удалённых модов.
        foreach (var (_, zapretSub, pattern) in mappings)
        {
            var dstDir = Path.Combine(zapretRoot, zapretSub);
            if (!Directory.Exists(dstDir))
                continue;

            foreach (var existing in Directory.EnumerateFiles(dstDir, AssetPrefix + pattern))
            {
                if (desired.Contains(Path.GetFullPath(existing)))
                    continue;

                try
                {
                    File.Delete(existing);
                }
                catch (Exception)
                {
                    // Не критично.
                }
            }
        }

        return copied;
    }

    private static int CountFiles(string dir, string pattern) =>
        Directory.Exists(dir) ? Directory.EnumerateFiles(dir, pattern).Count() : 0;

    private static bool SameFileContent(string source, string target)
    {
        if (!File.Exists(target))
            return false;

        var srcInfo = new FileInfo(source);
        var dstInfo = new FileInfo(target);

        if (srcInfo.Length != dstInfo.Length)
            return false;

        if (srcInfo.LastWriteTimeUtc == dstInfo.LastWriteTimeUtc)
            return true;

        using var a = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var b = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bufA = new byte[8192];
        var bufB = new byte[8192];

        while (true)
        {
            int readA = a.Read(bufA, 0, bufA.Length);
            int readB = b.Read(bufB, 0, bufB.Length);

            if (readA != readB)
                return false;

            if (readA == 0)
                return true;

            if (!bufA.AsSpan(0, readA).SequenceEqual(bufB.AsSpan(0, readB)))
                return false;
        }
    }
}

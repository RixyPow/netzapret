namespace NetZapret.Zapret;

/// <summary>
/// Общие помощники надстроек пресета (<see cref="YoutubeAddon"/>, <see cref="DiscordAddon"/>,
/// <see cref="FakeChoice"/>): безопасная проверка имён файлов подделок (<c>bin/</c>),
/// разрешение рецептов и поиск позиций секций.
/// </summary>
internal static class PresetAddonHelpers
{
    private static readonly char[] InvalidFileChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// Проверяет, что имя файла образца в <c>bin/</c> — чистое имя без обхода пути,
    /// разделителей, двоеточий (NTFS ADS / смещение blob в winws2) и пробелов.
    /// </summary>
    public static bool IsSafeBlobFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var clean = name.Trim();
        if (clean.Length == 0
            || clean is "." or ".."
            || clean.Contains('/')
            || clean.Contains('\\')
            || clean.Contains(':')
            || clean.Contains("..", StringComparison.Ordinal)
            || clean.IndexOfAny(InvalidFileChars) >= 0)
        {
            return false;
        }

        foreach (var ch in clean)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                return false;
        }

        return string.Equals(Path.GetFileName(clean), clean, StringComparison.Ordinal);
    }

    /// <summary>
    /// Возвращает канонический путь <c>zapretRoot\bin\&lt;clean&gt;</c> и проверяет,
    /// что он строго лежит внутри <c>bin\</c> (без обхода пути).
    /// </summary>
    public static bool TryResolveBinBlobPath(string zapretRoot, string cleanName, out string fullPath)
    {
        fullPath = string.Empty;
        if (!IsSafeBlobFileName(cleanName) || string.IsNullOrWhiteSpace(zapretRoot))
            return false;

        try
        {
            var binRoot = Path.GetFullPath(Path.Combine(zapretRoot, "bin"));
            var prefix = binRoot.EndsWith(Path.DirectorySeparatorChar) ? binRoot : binRoot + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(binRoot, cleanName));
            if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            fullPath = candidate;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static string? ResolveBlobOrBuiltIn(string? blobId, string alias, string? zapretRoot, out string? declaration)
    {
        declaration = null;
        if (string.IsNullOrWhiteSpace(blobId))
            return null;

        var clean = blobId.Trim();
        if (FakeChoice.BuiltIns.Any(b => string.Equals(b.Id, clean, StringComparison.Ordinal)))
            return clean;

        if (!IsSafeBlobFileName(clean))
            return null;

        if (!string.IsNullOrWhiteSpace(zapretRoot))
        {
            if (!TryResolveBinBlobPath(zapretRoot, clean, out var binPath) || !File.Exists(binPath))
                return null;
        }

        declaration = $"--blob={alias}:@bin/{clean}";
        return alias;
    }

    /// <summary>
    /// Добавляет объявление <c>--blob=&lt;alias&gt;:...</c> либо заменяет уже существующее с тем же именем
    /// (убирая возможные дубли, иначе <c>winws2.exe</c> завершается с «duplicate blob name»).
    /// </summary>
    public static bool UpsertBlobDeclaration(List<string> globals, string alias, string declaration)
    {
        var prefix = $"--blob={alias}:";
        int existing = -1;

        for (int i = 0; i < globals.Count; i++)
        {
            if (globals[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                existing = i;
                break;
            }
        }

        if (existing < 0)
        {
            globals.Add(declaration);
            return true;
        }

        bool changed = !string.Equals(globals[existing], declaration, StringComparison.Ordinal);
        globals[existing] = declaration;

        for (int i = globals.Count - 1; i > existing; i--)
        {
            if (globals[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                globals.RemoveAt(i);
                changed = true;
            }
        }

        return changed;
    }

    public static IReadOnlyList<string>? ResolveSteps(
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

    public static int FindFirstSection(List<ZapretSection> sections, Func<ZapretSection, bool> predicate)
    {
        for (int i = 0; i < sections.Count; i++)
        {
            if (predicate(sections[i]))
                return i;
        }

        return -1;
    }

    public static int FirstNonPassIndex(List<ZapretSection> sections)
    {
        for (int i = 0; i < sections.Count; i++)
        {
            if (!sections[i].IsPassThrough)
                return i;
        }

        return sections.Count;
    }

    public static string RecipeTitle(string id) => RecipeCatalog.Find(id)?.Title ?? id;

    public static string Bare(string step) =>
        step.StartsWith("--lua-desync=", StringComparison.Ordinal)
            ? step["--lua-desync=".Length..]
            : step;

    /// <summary>Короткое имя файла списка без пути и префикса <c>nz-</c>.</summary>
    public static string BareListName(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/'));
        return name.StartsWith("nz-", StringComparison.OrdinalIgnoreCase) ? name[3..] : name;
    }
}

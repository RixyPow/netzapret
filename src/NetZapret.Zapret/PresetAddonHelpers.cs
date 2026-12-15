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

    public static ZapretSection TcpHostlistSection(
        string name,
        string hostlistArg,
        IReadOnlyList<string> steps,
        string outRange)
    {
        var raw = new List<string>
        {
            $"--name={name}",
            "--filter-tcp=443",
            hostlistArg,
            $"--out-range={outRange}",
            "--payload=tls_client_hello",
        };

        var recipes = new List<string>(steps.Count);
        foreach (var step in steps)
        {
            raw.Add(step);
            recipes.Add(Bare(step));
        }

        var hostListPaths = hostlistArg.StartsWith("--hostlist=", StringComparison.Ordinal)
            ? new[] { hostlistArg["--hostlist=".Length..] }
            : Array.Empty<string>();
        var inlineDomains = hostlistArg.StartsWith("--hostlist-domains=", StringComparison.Ordinal)
            ? hostlistArg["--hostlist-domains=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : Array.Empty<string>();

        return new ZapretSection
        {
            Name = name,
            HostListPaths = hostListPaths,
            InlineDomains = inlineDomains,
            IpSetPaths = [],
            RawArguments = raw,
            DesyncRecipes = recipes,
        };
    }
}

using NetZapret.Core;

namespace NetZapret.Zapret;

/// <summary>
/// Согласует активную автонастройку YouTube / Discord с пользовательскими рецептами
/// из <c>rules.user.yaml</c> (отчёт NZ-511935, 14.12).
/// </summary>
/// <remarks>
/// <para>
/// Пользовательские профили (<see cref="OwnDesyncProfile"/>) стоят в строке winws2
/// выше пресета, чтобы перекрывать заводские секции. Но когда человек включает
/// автонастройку YouTube или Discord, прежний свой рецепт на <c>googlevideo.txt</c>,
/// <c>youtube.txt</c> или <c>discord.txt</c> перехватывал трафик раньше секций
/// автонастройки — подобранный рабочий рецепт молча не срабатывал, а перезамер
/// показывал прежние цифры.
/// </para>
/// <para>
/// Развязывается на двух уровнях: узкие секции автонастройки (узлы видео, превью,
/// обновления, управление голосом, картинки и CDN) ставятся в
/// <see cref="WinwsCommandLine"/> выше обычных пользовательских профилей (ниже щита
/// и явного <c>pass</c>), а для всех частей с подобранным рецептом (включая широкие
/// «сайт» и «сайт и чат», которые обязаны оставаться ниже узких секций пресета вроде
/// <c>updates.discord.com</c>) совпадающие домены снимаются с обычных своих профилей
/// на время действия автонастройки. При снятии автонастройки правила из
/// <c>rules.user.yaml</c> возвращаются сами, ничего из файла пользователя не удаляется.
/// </para>
/// </remarks>
public static class AutoTuneOverrides
{
    /// <summary>
    /// Узкие TCP-секции автонастройки YouTube и Discord, которые безопасно поднять выше
    /// обычных пользовательских профилей: они не пересекаются с более специфичными
    /// секциями пресета (в отличие от широких «сайт» и «сайт и чат»).
    /// </summary>
    private static readonly HashSet<string> PrioritySectionNames = new(StringComparer.Ordinal)
    {
        "YouTube: автонастройка (узлы видео)",
        "YouTube: автонастройка (превью)",
        "Discord: автонастройка (обновления)",
        "Discord: автонастройка (файлы обновлений)",
        "Discord: автонастройка (управление голосом)",
        "Discord: автонастройка (картинки)",
        "Discord: автонастройка (CDN)",
    };

    /// <summary>
    /// Должна ли секция пресета вставать выше обычных пользовательских профилей
    /// (<see cref="OwnDesyncProfile"/>, кроме <c>pass</c>).
    /// </summary>
    public static bool IsPrioritySection(ZapretSection section) =>
        !string.IsNullOrWhiteSpace(section.Name) && PrioritySectionNames.Contains(section.Name);

    /// <summary>
    /// Домены, для которых активная автонастройка YouTube или Discord явно назначила
    /// свой TCP-рецепт — обычным пользовательским профилям они должны уступить.
    /// </summary>
    public static HashSet<string> CoveredDomains(
        YoutubeTune? youtube,
        DiscordTune? discord,
        string? zapretRoot = null)
    {
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (youtube is { Active: true })
        {
            if (!string.IsNullOrWhiteSpace(youtube.VideoRecipeId))
                AddList(covered, "lists/nz-googlevideo.txt", "config/lists/googlevideo.txt", zapretRoot, ["googlevideo.com"]);

            if (!string.IsNullOrWhiteSpace(youtube.ThumbnailsRecipeId))
                AddList(covered, "lists/nz-i-ytimg.txt", "config/lists/i-ytimg.txt", zapretRoot, ["i.ytimg.com", "i1.ytimg.com", "i2.ytimg.com", "i3.ytimg.com", "i4.ytimg.com", "i9.ytimg.com"]);

            if (!string.IsNullOrWhiteSpace(youtube.SiteRecipeId))
                AddList(covered, "lists/nz-youtube.txt", "config/lists/youtube.txt", zapretRoot, ["youtube.com", "youtu.be", "ytimg.com", "ggpht.com"]);
        }

        if (discord is { Active: true })
        {
            if (!string.IsNullOrWhiteSpace(discord.UpdatesRecipeId))
            {
                AddList(covered, "lists/nz-discord-updates.txt", "config/lists/discord-updates.txt", zapretRoot, ["updates.discord.com"]);
                if (discord.UpdatesIncludeDownload)
                    covered.Add("stable.dl2.discordapp.net");
            }

            if (!string.IsNullOrWhiteSpace(discord.VoiceControlRecipeId))
                AddList(covered, "lists/nz-discord-media.txt", "config/lists/discord-media.txt", zapretRoot, ["discord.media"]);

            if (!string.IsNullOrWhiteSpace(discord.ImagesRecipeId))
            {
                AddList(covered, "lists/nz-discord-images.txt", "config/lists/discord-images.txt", zapretRoot,
                    ["media.discordapp.net", "images-ext-1.discordapp.net", "images-ext-2.discordapp.net", "cdn.discordapp.com"]);
                if (discord.ImagesIncludeCdn)
                    covered.Add("cdn.discordapp.com");
            }

            if (!string.IsNullOrWhiteSpace(discord.MainRecipeId))
                AddList(covered, "lists/nz-discord.txt", "config/lists/discord.txt", zapretRoot,
                    ["discord.com", "discordapp.com", "discordapp.net", "discord.gg"]);
        }

        return covered;
    }

    /// <summary>
    /// Убирает из пользовательского профиля домены, которые уже ведёт активная
    /// автонастройка YouTube или Discord. Явный <c>pass</c> («не трогать») не трогается.
    /// </summary>
    /// <remarks>
    /// Сопоставляется точное имя (и его <c>www.</c>-форма), а не произвольные поддомены:
    /// так автонастройка основного <c>discord.com</c> уберёт свой старый рецепт с
    /// <c>discord.com</c>, но не тронет отдельный ручной рецепт на <c>updates.discord.com</c>,
    /// если обновления автонастройка не меняла.
    /// </remarks>
    public static IReadOnlyList<string> FilterOwnDomains(
        IReadOnlyList<string> domains,
        IReadOnlyList<string> steps,
        IReadOnlySet<string> covered,
        out int stripped)
    {
        stripped = 0;

        if (domains.Count == 0 || covered.Count == 0 || RecipeCatalog.IsPass(steps))
            return domains;

        var kept = new List<string>(domains.Count);

        foreach (var raw in domains)
        {
            var norm = Normalize(raw);
            if (norm.Length > 0 && IsCovered(norm, covered))
            {
                stripped++;
                continue;
            }

            kept.Add(raw);
        }

        return stripped == 0 ? domains : kept;
    }

    private static bool IsCovered(string normalizedDomain, IReadOnlySet<string> covered)
    {
        if (covered.Contains(normalizedDomain))
            return true;

        if (normalizedDomain.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return covered.Contains(normalizedDomain[4..]);

        return false;
    }

    private static void AddList(
        HashSet<string> target,
        string zapretRelative,
        string configRelative,
        string? zapretRoot,
        string[] fallback)
    {
        bool loaded = false;

        if (!string.IsNullOrWhiteSpace(zapretRoot))
            loaded = TryLoadLines(Path.Combine(zapretRoot, zapretRelative.Replace('/', Path.DirectorySeparatorChar)), target);

        if (!loaded)
            loaded = TryLoadLines(configRelative.Replace('/', Path.DirectorySeparatorChar), target);

        if (!loaded)
        {
            foreach (var name in fallback)
                target.Add(name);
        }
    }

    private static bool TryLoadLines(string path, HashSet<string> target)
    {
        try
        {
            if (!File.Exists(path))
                return false;

            int added = 0;
            foreach (var line in File.ReadLines(path))
            {
                var norm = Normalize(line);
                if (norm.Length == 0 || norm.StartsWith('#'))
                    continue;

                target.Add(norm);
                added++;
            }

            return added > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string Normalize(string value)
    {
        var trimmed = value.Trim();
        int comment = trimmed.IndexOf('#');
        if (comment >= 0)
            trimmed = trimmed[..comment].Trim();

        return trimmed.Trim('*', '.');
    }
}

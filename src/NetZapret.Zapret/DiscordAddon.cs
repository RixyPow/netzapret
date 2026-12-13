using NetZapret.Core;

namespace NetZapret.Zapret;

/// <summary>
/// Надстройка автонастройки Discord (<see cref="DiscordTune"/>) поверх любого пресета winws2.
/// </summary>
/// <remarks>
/// <para>
/// Преобразует модель пресета до <see cref="WinwsCommandLine.Build"/> — так же, как
/// <see cref="YoutubeAddon"/>. Файл пресета не трогается, а откат возвращает пресет целиком.
/// </para>
/// <para>
/// Порядок секций соблюдается строго: узкие списки (обновления, картинки, CDN) встают
/// перед широким <c>nz-discord.txt</c>, QUIC-секция — перед <c>Discord UDP</c>, а
/// <c>Discord voice (IP fallback)</c> — перед «Голосовые звонки/чаты».
/// </para>
/// </remarks>
public static class DiscordAddon
{
    /// <summary>Порты TCP, на которых работает Discord (включая запасные порты Cloudflare).</summary>
    public const string DiscordTcpPorts = "80,443,1080,2053,2083,2087,2096,8443";

    /// <summary>Диапазон Cloudflare, на котором живут основные узлы Discord и discord.media.</summary>
    public const string DiscordCloudflareCidr = "162.159.128.0/17";

    /// <summary>Имя объявления блоба голоса, добавляемого автонастройкой.</summary>
    public const string VoiceBlobAlias = "nz_dt_voice";

    /// <summary>Список подсетей звука голоса Discord в папке Zapret.</summary>
    public const string VoiceIpSetList = "lists/nz-discord-voice-net.txt";

    /// <summary>Применяет автонастройку Discord поверх пресета; без неё — возвращает тот же пресет.</summary>
    public static ZapretPreset Apply(
        ZapretPreset preset,
        DiscordTune? tune,
        string? zapretRoot = null,
        IReadOnlyDictionary<string, string>? providers = null)
    {
        if (tune is not { Active: true })
            return preset;

        var globals = preset.GlobalArguments.ToList();
        var sections = preset.Sections.ToList();
        var declaredBlobs = LuaModules.BlobsOf(preset);
        bool changed = false;

        // 1. Обновления (updates.discord.com и при необходимости раздача stable.dl2.discordapp.net) —
        //    выше секции updates пресета и выше широкого discord.txt.
        if (ResolveSteps(tune.UpdatesRecipeId, preset, providers, declaredBlobs) is { } updatesSteps)
        {
            int at = FindFirstSection(sections, IsUpdatesSection);
            if (at < 0)
                at = FindFirstSection(sections, IsMainDiscordTcpSection);
            if (at < 0)
                at = FirstNonPassIndex(sections);

            sections.Insert(at, TcpHostlistSection(
                "Discord: автонастройка (обновления)",
                "443",
                "lists/nz-discord-updates.txt",
                updatesSteps));

            if (tune.UpdatesIncludeDownload)
            {
                sections.Insert(at + 1, TcpInlineDomainSection(
                    "Discord: автонастройка (файлы обновлений)",
                    "443",
                    "stable.dl2.discordapp.net",
                    updatesSteps));
            }

            changed = true;
        }

        // 2. Управляющий канал голоса (*.discord.media) — выше discord.media (voice RTC) пресета.
        if (ResolveSteps(tune.VoiceControlRecipeId, preset, providers, declaredBlobs) is { } voiceCtrlSteps)
        {
            int at = FindFirstSection(sections, IsVoiceControlSection);
            if (at < 0)
                at = FindFirstSection(sections, IsMainDiscordTcpSection);
            if (at < 0)
                at = FirstNonPassIndex(sections);

            sections.Insert(at, TcpHostlistSection(
                "Discord: автонастройка (управление голосом)",
                DiscordTcpPorts,
                "lists/nz-discord-media.txt",
                voiceCtrlSteps));
            changed = true;
        }

        // 3. Основной Discord (сайт, API, шлюз) — непосредственно перед секцией discord.com пресета,
        //    чтобы не перекрывать стоящую выше секцию updates.discord.com, если ей рецепт не менялся.
        int mainAt = FindFirstSection(sections, IsMainDiscordTcpSection);
        if (mainAt < 0)
            mainAt = FirstNonPassIndex(sections);

        // Картинки (media.discordapp.net, images-ext-*) и при необходимости cdn.discordapp.com
        // обязаны стоять ВЫШЕ широкого nz-discord.txt (в котором лежат discordapp.net и discordapp.com).
        if (ResolveSteps(tune.ImagesRecipeId, preset, providers, declaredBlobs) is { } imagesSteps)
        {
            var insertAt = mainAt;
            sections.Insert(insertAt, TcpHostlistSection(
                "Discord: автонастройка (картинки)",
                "80,443",
                "lists/nz-discord-images.txt",
                imagesSteps));
            insertAt++;
            mainAt++;

            if (tune.ImagesIncludeCdn)
            {
                sections.Insert(insertAt, TcpInlineDomainSection(
                    "Discord: автонастройка (CDN)",
                    "80,443",
                    "cdn.discordapp.com",
                    imagesSteps));
                mainAt++;
            }

            changed = true;
        }

        if (ResolveSteps(tune.MainRecipeId, preset, providers, declaredBlobs) is { } mainSteps)
        {
            sections.Insert(mainAt, TcpHostlistSection(
                "Discord: автонастройка (сайт и чат)",
                DiscordTcpPorts,
                "lists/nz-discord.txt",
                mainSteps));
            changed = true;
        }

        // 4. QUIC (UDP 443) к Discord: либо добавить секцию по имени (для пресетов < V14),
        //    либо выбросить QUIC, чтобы клиент сразу уходил на TCP без таймаутов.
        if (tune.QuicMode == DiscordQuicMode.Drop)
        {
            int at = FindFirstSection(sections, IsDiscordQuicOrUdpSection);
            if (at < 0)
                at = FindFirstSection(sections, IsIpFallbackSection);
            if (at < 0)
                at = sections.Count;

            sections.Insert(at, DropQuicSection());
            changed = true;
        }
        else if (tune.QuicMode == DiscordQuicMode.EnsureFake && !PresetHasQuicSection(preset))
        {
            int at = FindFirstSection(sections, IsDiscordUdpIpSection);
            if (at < 0)
                at = FindFirstSection(sections, IsIpFallbackSection);
            if (at < 0)
                at = sections.Count;

            var quicBlob = declaredBlobs.Contains("quic_google") ? "quic_google" : "fake_default_quic";
            sections.Insert(at, FakeQuicSection(quicBlob));
            changed = true;
        }

        // 5. Исключение 162.159.128.0/17 из подделки SYN в «discord.com (IP fallback)» (случай №52).
        if (tune.IpFallback == DiscordIpFallbackMode.ExcludeDiscordCloudflare)
        {
            for (int i = 0; i < sections.Count; i++)
            {
                if (!IsIpFallbackSection(sections[i]))
                    continue;

                var updated = AddIpSetExclude(sections[i], DiscordCloudflareCidr);
                if (!ReferenceEquals(updated, sections[i]))
                {
                    sections[i] = updated;
                    changed = true;
                }
            }
        }

        // 6. Звук голоса по UDP: опциональная секция «Discord voice (IP fallback)» + подделка.
        string? voiceBlob = ResolveVoiceBlob(tune.VoiceFakeBlob, zapretRoot, globals);

        if (tune.VoiceIpFallback && !sections.Any(IsVoiceIpFallbackSection))
        {
            int at = FindFirstSection(sections, IsVoiceL7Section);
            if (at < 0)
                at = FindFirstSection(sections, IsDiscordUdpIpSection);
            if (at < 0)
                at = FindFirstSection(sections, IsIpFallbackSection);
            if (at < 0)
                at = sections.Count;

            var blob = voiceBlob ?? (declaredBlobs.Contains("stun_pat") ? "stun_pat" : "fake_default_udp");
            sections.Insert(at, VoiceIpFallbackSection(blob));
            changed = true;
        }

        if (voiceBlob is not null)
        {
            for (int i = 0; i < sections.Count; i++)
            {
                if (!IsVoiceL7Section(sections[i]) && !IsVoiceIpFallbackSection(sections[i]))
                    continue;

                var updated = ReplaceFakeBlob(sections[i], voiceBlob);
                if (!ReferenceEquals(updated, sections[i]))
                {
                    sections[i] = updated;
                    changed = true;
                }
            }
        }

        return changed
            ? preset with { GlobalArguments = globals, Sections = sections }
            : preset;
    }

    /// <summary>Есть ли в пресете уже своя секция QUIC по имени для Discord (как в V14 / V14 Lite).</summary>
    public static bool PresetHasQuicSection(ZapretPreset preset) =>
        preset.Sections.Any(IsDiscordQuicByNameSection);

    /// <summary>Есть ли в пресете (после AddressSectionsOff) уже секция «Discord voice (IP fallback)».</summary>
    public static bool PresetHasVoiceIpFallback(ZapretPreset preset) =>
        preset.Sections.Any(IsVoiceIpFallbackSection);

    /// <summary>
    /// Текущая подделка (имя файла .bin или встроенный blob) в секции «Голосовые звонки/чаты» пресета;
    /// <c>null</c> — такой секции или подделки нет.
    /// </summary>
    public static string? PresetVoiceBlob(ZapretPreset preset)
    {
        var slot = FakeChoice.Slots(preset)
            .FirstOrDefault(s => s.Udp && (s.Hints.Contains("stun", StringComparison.OrdinalIgnoreCase)
                                           || s.Hints.Contains("discord", StringComparison.OrdinalIgnoreCase)));
        return slot is null ? null : (slot.BlobFile ?? slot.Blob);
    }

    /// <summary>Даёт ли смена настройки другую строку winws2 (нужен ли перезапуск движков).</summary>
    public static bool SameLine(
        DiscordTune? a,
        DiscordTune? b,
        bool presetHasQuic = false,
        bool presetHasVoiceIpFallback = false)
    {
        (string?, string?, bool, string?, bool, string?, DiscordQuicMode, DiscordIpFallbackMode, bool, string?) Key(DiscordTune? t)
        {
            if (t is not { Active: true })
                return (null, null, false, null, false, null, DiscordQuicMode.Keep, DiscordIpFallbackMode.Keep, false, null);

            var quic = t.QuicMode == DiscordQuicMode.EnsureFake && presetHasQuic
                ? DiscordQuicMode.Keep
                : t.QuicMode;

            bool voiceIp = t.VoiceIpFallback && !presetHasVoiceIpFallback;

            return (
                Norm(t.MainRecipeId),
                Norm(t.UpdatesRecipeId),
                !string.IsNullOrWhiteSpace(t.UpdatesRecipeId) && t.UpdatesIncludeDownload,
                Norm(t.ImagesRecipeId),
                !string.IsNullOrWhiteSpace(t.ImagesRecipeId) && t.ImagesIncludeCdn,
                Norm(t.VoiceControlRecipeId),
                quic,
                t.IpFallback,
                voiceIp,
                Norm(t.VoiceFakeBlob));
        }

        return Key(a) == Key(b);

        static string? Norm(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().ToLowerInvariant();
    }

    /// <summary>Что включено — словами, для журнала и карточки «Десинка».</summary>
    public static string Describe(DiscordTune tune)
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(tune.UpdatesRecipeId))
            parts.Add($"обновления: {RecipeTitle(tune.UpdatesRecipeId)}");

        if (!string.IsNullOrWhiteSpace(tune.MainRecipeId))
            parts.Add($"чат и шлюз: {RecipeTitle(tune.MainRecipeId)}");

        if (!string.IsNullOrWhiteSpace(tune.ImagesRecipeId))
            parts.Add($"картинки{(tune.ImagesIncludeCdn ? " и CDN" : string.Empty)}: {RecipeTitle(tune.ImagesRecipeId)}");

        if (!string.IsNullOrWhiteSpace(tune.VoiceControlRecipeId))
            parts.Add($"управление голосом: {RecipeTitle(tune.VoiceControlRecipeId)}");

        if (tune.QuicMode == DiscordQuicMode.EnsureFake)
            parts.Add("добавлен QUIC по имени");
        else if (tune.QuicMode == DiscordQuicMode.Drop)
            parts.Add("QUIC к Discord выброшен");

        if (tune.IpFallback == DiscordIpFallbackMode.ExcludeDiscordCloudflare)
            parts.Add("IP fallback снят с 162.159.128.0/17");

        if (tune.VoiceIpFallback)
            parts.Add("включена UDP-секция голоса");

        if (!string.IsNullOrWhiteSpace(tune.VoiceFakeBlob))
            parts.Add($"подделка голоса: {Path.GetFileNameWithoutExtension(tune.VoiceFakeBlob)}");

        return parts.Count == 0 ? "ничего не меняется" : string.Join("; ", parts);
    }

    private static string RecipeTitle(string id) => RecipeCatalog.Find(id)?.Title ?? id;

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

    private static string? ResolveVoiceBlob(string? blobId, string? zapretRoot, List<string> globals)
    {
        if (string.IsNullOrWhiteSpace(blobId))
            return null;

        var clean = blobId.Trim();
        if (FakeChoice.BuiltIns.Any(b => string.Equals(b.Id, clean, StringComparison.Ordinal)))
            return clean;

        if (!string.IsNullOrWhiteSpace(zapretRoot))
        {
            var binPath = Path.Combine(zapretRoot, "bin", clean);
            if (!File.Exists(binPath))
                return null;
        }

        var declaration = $"--blob={VoiceBlobAlias}:@bin/{clean}";
        if (!globals.Contains(declaration))
            globals.Add(declaration);

        return VoiceBlobAlias;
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

    private static bool IsUpdatesSection(ZapretSection s) =>
        HasTcp(s) && s.HostListPaths.Any(p => Bare(p).Equals("discord-updates.txt", StringComparison.OrdinalIgnoreCase));

    private static bool IsVoiceControlSection(ZapretSection s) =>
        HasTcp(s) && s.HostListPaths.Any(p => Bare(p).Equals("discord-media.txt", StringComparison.OrdinalIgnoreCase));

    private static bool IsMainDiscordTcpSection(ZapretSection s) =>
        HasTcp(s) && s.HostListPaths.Any(p => Bare(p).Equals("discord.txt", StringComparison.OrdinalIgnoreCase));

    private static bool IsDiscordQuicByNameSection(ZapretSection s) =>
        !s.IsPassThrough
        && HasUdp(s)
        && s.RawArguments.Any(a => a.Equals("--filter-l7=quic", StringComparison.OrdinalIgnoreCase))
        && s.HostListPaths.Any(p => Bare(p).Equals("discord.txt", StringComparison.OrdinalIgnoreCase));

    private static bool IsDiscordUdpIpSection(ZapretSection s) =>
        HasUdp(s)
        && s.HostListPaths.Count == 0
        && s.IpSetPaths.Any(p => Bare(p).Equals("ipset-discord.txt", StringComparison.OrdinalIgnoreCase));

    private static bool IsDiscordQuicOrUdpSection(ZapretSection s) =>
        IsDiscordQuicByNameSection(s) || IsDiscordUdpIpSection(s);

    private static bool IsIpFallbackSection(ZapretSection s) =>
        HasTcp(s)
        && s.HostListPaths.Count == 0
        && s.InlineDomains.Count == 0
        && s.IpSetPaths.Any(p => Bare(p).Equals("ipset-discord.txt", StringComparison.OrdinalIgnoreCase));

    private static bool IsVoiceL7Section(ZapretSection s) =>
        s.RawArguments.Any(a => a.StartsWith("--filter-l7=", StringComparison.OrdinalIgnoreCase)
                                && a.Contains("discord", StringComparison.OrdinalIgnoreCase));

    private static bool IsVoiceIpFallbackSection(ZapretSection s) =>
        HasUdp(s)
        && s.IpSetPaths.Any(p => Bare(p).Equals("discord-voice-net.txt", StringComparison.OrdinalIgnoreCase));

    private static bool HasTcp(ZapretSection s) =>
        s.RawArguments.Any(a => a.StartsWith("--filter-tcp=", StringComparison.OrdinalIgnoreCase));

    private static bool HasUdp(ZapretSection s) =>
        s.RawArguments.Any(a => a.StartsWith("--filter-udp=", StringComparison.OrdinalIgnoreCase));

    private static string Bare(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/'));
        return name.StartsWith("nz-", StringComparison.OrdinalIgnoreCase) ? name[3..] : name;
    }

    private static ZapretSection TcpHostlistSection(string name, string ports, string hostlist, IReadOnlyList<string> steps)
    {
        var raw = new List<string>
        {
            $"--name={name}",
            $"--filter-tcp={ports}",
            $"--hostlist={hostlist}",
            "--out-range=-d10",
        };
        raw.AddRange(steps.Select(s => "--lua-desync=" + s));

        return new ZapretSection
        {
            Name = name,
            HostListPaths = [hostlist],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = steps,
            RawArguments = raw,
        };
    }

    private static ZapretSection TcpInlineDomainSection(string name, string ports, string domain, IReadOnlyList<string> steps)
    {
        var raw = new List<string>
        {
            $"--name={name}",
            $"--filter-tcp={ports}",
            $"--hostlist-domains={domain}",
            "--out-range=-d10",
        };
        raw.AddRange(steps.Select(s => "--lua-desync=" + s));

        return new ZapretSection
        {
            Name = name,
            HostListPaths = [],
            InlineDomains = [domain],
            IpSetPaths = [],
            DesyncRecipes = steps,
            RawArguments = raw,
        };
    }

    private static ZapretSection FakeQuicSection(string blob)
    {
        const string name = "Discord: QUIC по имени (автонастройка)";
        var step = $"fake:blob={blob}:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=10:payload=all";

        return new ZapretSection
        {
            Name = name,
            HostListPaths = ["lists/nz-discord.txt"],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = [step],
            RawArguments =
            [
                $"--name={name}",
                "--filter-udp=443",
                "--filter-l7=quic",
                "--hostlist=lists/nz-discord.txt",
                "--out-range=-n8",
                "--payload=all",
                "--lua-desync=" + step,
            ],
        };
    }

    private static ZapretSection DropQuicSection()
    {
        const string name = "Discord: QUIC — выброшен (автонастройка)";
        const string step = "drop";

        return new ZapretSection
        {
            Name = name,
            HostListPaths = ["lists/nz-discord.txt"],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = [step],
            RawArguments =
            [
                $"--name={name}",
                "--filter-udp=443",
                "--filter-l7=quic",
                "--hostlist=lists/nz-discord.txt",
                "--out-range=-n8",
                "--payload=all",
                "--lua-desync=" + step,
            ],
        };
    }

    private static ZapretSection VoiceIpFallbackSection(string blob)
    {
        const string name = "Discord voice (IP fallback)";
        var step = $"fake:blob={blob}:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all";

        return new ZapretSection
        {
            Name = name,
            HostListPaths = [],
            InlineDomains = [],
            IpSetPaths = [VoiceIpSetList],
            DesyncRecipes = [step],
            RawArguments =
            [
                $"--name={name}",
                "--filter-udp=19294-19344,50000-51000",
                $"--ipset={VoiceIpSetList}",
                "--out-range=-n12",
                "--payload=all",
                "--lua-desync=" + step,
            ],
        };
    }

    private static ZapretSection AddIpSetExclude(ZapretSection section, string cidr)
    {
        const string key = "--ipset-exclude-ip=";
        var raw = section.RawArguments.ToList();
        int idx = raw.FindIndex(a => a.StartsWith(key, StringComparison.OrdinalIgnoreCase));

        if (idx >= 0)
        {
            var existing = raw[idx][key.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (existing.Any(e => e.Equals(cidr, StringComparison.OrdinalIgnoreCase)))
                return section;

            raw[idx] = $"{raw[idx]},{cidr}";
        }
        else
        {
            int afterIpset = raw.FindLastIndex(a => a.StartsWith("--ipset=", StringComparison.OrdinalIgnoreCase));
            raw.Insert(afterIpset >= 0 ? afterIpset + 1 : raw.Count, key + cidr);
        }

        return section with { RawArguments = raw };
    }

    private static ZapretSection ReplaceFakeBlob(ZapretSection section, string blob)
    {
        var raw = section.RawArguments.ToList();
        var recipes = section.DesyncRecipes.ToList();
        bool changed = false;
        int recipeIndex = 0;

        for (int i = 0; i < raw.Count; i++)
        {
            if (!raw[i].StartsWith("--lua-desync=", StringComparison.Ordinal))
                continue;

            var step = raw[i]["--lua-desync=".Length..];
            if (FakeChoice.BlobOf(step) is not null)
            {
                var updatedStep = string.Join(':', step.Split(':').Select((p, idx) =>
                    idx > 0 && p.StartsWith("blob=", StringComparison.Ordinal) ? "blob=" + blob : p));

                if (updatedStep != step)
                {
                    raw[i] = "--lua-desync=" + updatedStep;
                    if (recipeIndex < recipes.Count)
                        recipes[recipeIndex] = updatedStep;
                    changed = true;
                }
            }

            recipeIndex++;
        }

        return changed
            ? section with { RawArguments = raw, DesyncRecipes = recipes }
            : section;
    }
}

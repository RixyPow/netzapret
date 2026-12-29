using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>Запись о применённой автонастройкой правке правила в <c>rules.user.yaml</c> — для точного отката.</summary>
public sealed record AppliedRuleFix(
    TuneRuleFix Fix,
    UserRuleEntry Previous,
    bool Removed);

/// <summary>Снимок всех побочных правок автонастройки (чужие hosts, правила маршрутов, снятые подмены секций) для отката.</summary>
public sealed record TuneCleanupApplied(
    IReadOnlyList<RemovedForeignHost> RemovedForeignHosts,
    string? HostsBackup,
    IReadOnlyList<AppliedRuleFix> AppliedRuleFixes,
    IReadOnlyList<FakeSwap> RemovedFakeSwaps)
{
    public static TuneCleanupApplied Empty { get; } = new([], null, [], []);

    public bool Any =>
        RemovedForeignHosts.Count > 0
        || AppliedRuleFixes.Count > 0
        || RemovedFakeSwaps.Count > 0;

    /// <summary>Короткая сводка того, что реально поменялось — для журнала и статуса окна.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (RemovedForeignHosts.Count > 0)
            parts.Add($"снято чужих записей hosts: {RemovedForeignHosts.Count}");
        if (AppliedRuleFixes.Count > 0)
            parts.Add($"исправлено правил маршрутов: {AppliedRuleFixes.Count} ({string.Join(", ", AppliedRuleFixes.Select(r => $"«{r.Fix.Label}»"))})");
        if (RemovedFakeSwaps.Count > 0)
            parts.Add($"сброшено подмен секций: {RemovedFakeSwaps.Count} ({string.Join(", ", RemovedFakeSwaps.Select(s => s.Section).Distinct())})");
        return string.Join("; ", parts);
    }
}

/// <summary>Итог применения чистки чужих строк <c>hosts</c> и правил <c>rules.user.yaml</c>.</summary>
public sealed record TuneCleanupResult(
    TuneCleanupApplied Applied,
    string? Error)
{
    public bool Ok => string.IsNullOrWhiteSpace(Error);
}

/// <summary>
/// Общая безопасная чистка помех перед сохранением автонастройки Discord / YouTube
/// (чужие пины в <c>hosts</c>, мешающие правила в <c>rules.user.yaml</c>, конфликтующие <see cref="FakeSwap"/>)
/// с полным откатом при неудачном перезамере или по кнопке «Откатить».
/// </summary>
public static class TuneCleanup
{
    private static readonly string[] DiscordOwnedHostLists =
    [
        "config/lists/discord.txt",
        "config/lists/discord-updates.txt",
        "config/lists/discord-api.txt",
        "config/lists/discord-images.txt",
        "config/lists/discord-media.txt",
    ];

    private static readonly string[] YoutubeOwnedHostLists =
    [
        "config/lists/youtube.txt",
        "config/lists/googlevideo.txt",
        "config/lists/i-ytimg.txt",
    ];

    /// <summary>Принадлежит ли пользовательское правило исключительно Discord (не затрагивает другие сервисы).</summary>
    public static bool IsOwnedDiscordRule(UserRuleEntry entry)
    {
        if (entry.Match == MatchKind.HostList)
            return DiscordOwnedHostLists.Any(entry.Matches);

        if (entry.Match == MatchKind.Domain)
            return DiscordNodes.IsDiscordHost(entry.Value.TrimStart('*', '.'));

        return false;
    }

    /// <summary>Принадлежит ли пользовательское правило исключительно YouTube (не затрагивает другие сервисы).</summary>
    public static bool IsOwnedYoutubeRule(UserRuleEntry entry)
    {
        if (entry.Match == MatchKind.HostList)
            return YoutubeOwnedHostLists.Any(entry.Matches);

        if (entry.Match == MatchKind.Domain)
            return VideoNodes.IsYoutubeHost(entry.Value.TrimStart('*', '.'));

        return false;
    }

    /// <summary>Находит пользовательские рецепты YouTube в <c>rules.user.yaml</c>, которые можно сбросить на «Как в пресете».</summary>
    public static IReadOnlyList<TuneRuleFix> FindCustomYoutubeRecipeFixes(string? rulesPath = null)
    {
        var path = rulesPath ?? UserRulesFile.DefaultPath;
        if (!File.Exists(path))
            return [];

        try
        {
            var entries = RulesShare.Read(path);
            var fixes = new List<TuneRuleFix>();

            foreach (var e in entries)
            {
                if (!e.Enabled || e.Off || e.Mode != RoutingMode.Desync || string.IsNullOrWhiteSpace(e.Recipe))
                    continue;

                if (!IsOwnedYoutubeRule(e))
                    continue;

                var recipeTitle = RecipeCatalog.Find(e.Recipe)?.Title ?? e.Recipe;
                var label = RulesShare.NameOf(e);
                fixes.Add(new TuneRuleFix(
                    TuneRuleFixKind.ClearManualRecipe,
                    e.Match,
                    e.Value,
                    label,
                    $"рецепт «{recipeTitle}» перекрывает шаг nz_first2:reset пресета"));
            }

            return fixes;
        }
        catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Применяет снятие чужих записей <c>hosts</c> и правки <c>rules.user.yaml</c> единым шагом с откатом
    /// при ошибке на полпути. Снятие конфликтующих <see cref="FakeSwap"/> делается атомарно внутри сохранения
    /// <see cref="AppSettings"/> через <see cref="RemoveFakeSwaps"/>.
    /// </summary>
    public static TuneCleanupResult ApplyForeignHostsAndRules(
        IReadOnlyList<string> foreignHosts,
        IReadOnlyList<TuneRuleFix> ruleFixes,
        string? rulesPath = null,
        string? hostsPath = null)
    {
        IReadOnlyList<RemovedForeignHost> removedHosts = [];
        string? hostsBackup = null;

        if (foreignHosts.Count > 0)
        {
            try
            {
                var res = HostsEditor.RemoveForeignNames(foreignHosts, hostsPath);
                removedHosts = res.Removed;
                hostsBackup = string.IsNullOrEmpty(res.Backup) ? null : res.Backup;
            }
            catch (UnauthorizedAccessException)
            {
                return new(TuneCleanupApplied.Empty, "для снятия чужих записей из hosts нужны права администратора");
            }
            catch (IOException ex)
            {
                return new(TuneCleanupApplied.Empty, "не удалось очистить чужие записи в hosts: " + ex.Message);
            }
        }

        var appliedRules = new List<AppliedRuleFix>();
        if (ruleFixes.Count > 0)
        {
            try
            {
                var file = UserRulesFile.Load(rulesPath);
                bool rulesChanged = false;

                foreach (var fix in ruleFixes)
                {
                    int idx = FindEntryIndex(file.Entries, fix.Match, fix.Value);
                    if (idx < 0)
                        continue;

                    var entry = file.Entries[idx];
                    switch (fix.Kind)
                    {
                        case TuneRuleFixKind.EnableIpFallback:
                            if (entry.Enabled && (entry.Off || entry.Mode == RoutingMode.Direct))
                            {
                                file.Remove(entry.Match, entry.Value);
                                appliedRules.Add(new AppliedRuleFix(fix, entry, Removed: true));
                                rulesChanged = true;
                            }
                            break;

                        case TuneRuleFixKind.RemoveShieldRule:
                            if (entry.Enabled && !entry.Off
                                && (entry.Mode == RoutingMode.Direct || entry.Special == RouteSpecial.RelayPin))
                            {
                                file.Remove(entry.Match, entry.Value);
                                appliedRules.Add(new AppliedRuleFix(fix, entry, Removed: true));
                                rulesChanged = true;
                            }
                            break;

                        case TuneRuleFixKind.ClearManualRecipe:
                            if (entry.Enabled && !entry.Off && entry.Mode == RoutingMode.Desync
                                && !string.IsNullOrWhiteSpace(entry.Recipe))
                            {
                                bool bareDesync = entry.Special == RouteSpecial.None
                                    && string.IsNullOrWhiteSpace(entry.UdpRecipe)
                                    && string.IsNullOrWhiteSpace(entry.Dns)
                                    && string.IsNullOrWhiteSpace(entry.Server);

                                if (bareDesync)
                                {
                                    file.Remove(entry.Match, entry.Value);
                                    appliedRules.Add(new AppliedRuleFix(fix, entry, Removed: true));
                                }
                                else
                                {
                                    file.ReplaceAt(idx, entry with { Recipe = null });
                                    appliedRules.Add(new AppliedRuleFix(fix, entry, Removed: false));
                                }

                                rulesChanged = true;
                            }
                            break;
                    }
                }

                if (rulesChanged)
                    file.Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
            {
                if (removedHosts.Count > 0)
                {
                    try { HostsEditor.RestoreForeignEntries(removedHosts, hostsPath); }
                    catch (Exception restoreEx) when (restoreEx is IOException or UnauthorizedAccessException) { }
                }

                return new(TuneCleanupApplied.Empty, "не удалось исправить правила в rules.user.yaml: " + ex.Message);
            }
        }

        if (removedHosts.Count > 0 && hostsPath is null)
            HostsEditor.FlushDns();

        return new(new TuneCleanupApplied(removedHosts, hostsBackup, appliedRules, []), null);
    }

    /// <summary>Откатывает снятые чужие строки <c>hosts</c> и исправления правил в <c>rules.user.yaml</c>.</summary>
    public static string? RollbackForeignHostsAndRules(
        TuneCleanupApplied applied,
        string? rulesPath = null,
        string? hostsPath = null)
    {
        var errors = new List<string>();

        if (applied.AppliedRuleFixes.Count > 0)
        {
            try
            {
                var file = UserRulesFile.Load(rulesPath);
                for (int i = applied.AppliedRuleFixes.Count - 1; i >= 0; i--)
                    RestoreUserRuleEntry(file, applied.AppliedRuleFixes[i].Previous);
                file.Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
            {
                errors.Add("rules.user.yaml: " + ex.Message);
            }
        }

        if (applied.RemovedForeignHosts.Count > 0)
        {
            try
            {
                HostsEditor.RestoreForeignEntries(applied.RemovedForeignHosts, hostsPath);
                if (hostsPath is null)
                    HostsEditor.FlushDns();
            }
            catch (UnauthorizedAccessException)
            {
                errors.Add("hosts: нужны права администратора для возврата снятых строк");
            }
            catch (IOException ex)
            {
                errors.Add("hosts: " + ex.Message);
            }
        }

        return errors.Count == 0 ? null : string.Join("; ", errors);
    }

    /// <summary>Убирает перечисленные конфликтующие подмены из списка <see cref="AppSettings.FakeSwaps"/>.</summary>
    public static IReadOnlyList<FakeSwap> RemoveFakeSwaps(
        IReadOnlyList<FakeSwap> current,
        IReadOnlyList<TuneFakeSwapFix>? clear,
        out IReadOnlyList<FakeSwap> removed)
    {
        if (clear is not { Count: > 0 } || current.Count == 0)
        {
            removed = [];
            return current;
        }

        var kept = new List<FakeSwap>(current.Count);
        var dropped = new List<FakeSwap>();

        foreach (var swap in current)
        {
            if (clear.Any(c => c.Matches(swap)))
                dropped.Add(swap);
            else
                kept.Add(swap);
        }

        removed = dropped;
        return dropped.Count == 0 ? current : kept;
    }

    /// <summary>Возвращает ранее снятые подмены обратно в <see cref="AppSettings.FakeSwaps"/> без дублей.</summary>
    public static IReadOnlyList<FakeSwap> RestoreFakeSwaps(
        IReadOnlyList<FakeSwap> current,
        IReadOnlyList<FakeSwap>? restore)
    {
        if (restore is not { Count: > 0 })
            return current;

        var result = current.ToList();
        bool changed = false;

        foreach (var swap in restore)
        {
            bool exists = result.Any(s =>
                string.Equals(s.Preset, swap.Preset, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Section, swap.Section, StringComparison.Ordinal)
                && s.Slot == swap.Slot);

            if (!exists)
            {
                result.Add(swap);
                changed = true;
            }
        }

        return changed ? result : current;
    }

    /// <summary>Восстанавливает точную прежнюю запись <see cref="UserRuleEntry"/> в <see cref="UserRulesFile"/>.</summary>
    internal static void RestoreUserRuleEntry(UserRulesFile file, UserRuleEntry previous)
    {
        int idx = FindEntryIndex(file.Entries, previous.Match, previous.Value);
        if (idx >= 0)
        {
            file.ReplaceAt(idx, previous);
            return;
        }

        if (previous.Off)
        {
            file.SetOff(previous.Match, previous.Value);
        }
        else if (previous.Special != RouteSpecial.None)
        {
            file.SetSpecial(
                previous.Match,
                previous.Value,
                previous.Special,
                previous.Recipe,
                previous.Pin,
                previous.PinHosts,
                dns: previous.Dns,
                clearDns: previous.Dns is null);
        }
        else
        {
            file.Set(
                previous.Match,
                previous.Value,
                previous.Mode,
                previous.Recipe,
                server: previous.Server,
                udpRecipe: previous.UdpRecipe,
                dns: previous.Dns,
                clearDns: previous.Dns is null);
        }
    }

    /// <summary>
    /// Понятная причина остановки автонастройки Discord/YouTube, когда <c>winws2</c> не работает:
    /// различает штатный режим «Туннель» / «Без исключений» (где десинк выключен по выбору режима),
    /// выключенный десинк, невыбранный пресет, неперезапущенные/упавшие движки и полную остановку.
    /// (Отчёт NZ-26E47D, 29.12: в режиме «Туннель» строка «десинк не работает — настраивать нечего;
    /// запустите движки» вводила пользователя в заблуждение, будто сломан десинк.)
    /// </summary>
    public static string ExplainNoDesync(AppSettings settings, bool supervisorAlive, string targetName)
    {
        var engines = settings.Engines;

        if (engines.TunnelTakesAll)
        {
            var modeLabel = engines.IgnoreExclusions ? "Туннель (без исключений)" : "Туннель";
            return supervisorAlive
                ? $"Сейчас включён режим «{modeLabel}» — десинк в нём выключен, {targetName} идёт через VPN; чтобы настроить десинк, переключите режим на «{WorkModes.RouteName}» или «Десинк» на «Главной»."
                : $"Выбран режим «{modeLabel}» — десинк в нём выключен, а движки остановлены; чтобы настроить десинк для {targetName}, переключите режим на «{WorkModes.RouteName}» или «Десинк» на «Главной» и запустите движки.";
        }

        if (!engines.DesyncRuns)
            return $"Десинк выключен — выберите режим «{WorkModes.RouteName}» или «Десинк» на «Главной» и запустите движки.";

        if (string.IsNullOrWhiteSpace(settings.PresetName))
            return "Пресет десинка не выбран — выберите пресет на вкладке «Десинк» и запустите движки.";

        if (supervisorAlive)
            return "Движок десинка (winws2) сейчас не запущен — перезапустите движки на «Главной» и повторите проверку.";

        return "Десинк не работает — настраивать нечего; запустите движки.";
    }

    private static int FindEntryIndex(IReadOnlyList<UserRuleEntry> entries, MatchKind match, string value)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Match == match && entries[i].Matches(value))
                return i;
        }

        return -1;
    }
}

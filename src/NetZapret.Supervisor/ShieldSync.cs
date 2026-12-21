using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>Итог сверки живого щита <c>runtime/desync-exclude.txt</c> с текущими правилами и файлом <c>hosts</c>.</summary>
public sealed record ShieldSyncResult(
    bool Updated,
    IReadOnlyList<string> RemovedNames,
    IReadOnlyList<string> AddedNames);

/// <summary>
/// Проверяет и при необходимости на лету синхронизирует живой щит <c>runtime/desync-exclude.txt</c>
/// (и <c>runtime/desync-keep.txt</c>), когда пользователь изменил или вычистил системный файл
/// <c>hosts</c> снаружи без перезапуска движков (отчёт NZ-D886CB, 13.12).
/// </summary>
/// <remarks>
/// <c>winws2</c> сам перечитывает <c>--hostlist=desync-exclude.txt</c> по изменению файла без
/// перезапуска. Но если пользователь почистил чужие строки в <c>hosts</c> вручную, файл щита
/// оставался прежним до следующего перезапуска движков, и удалённые домены Discord продолжали
/// попадать под <c>NetZapret: не трогать</c> (<c>pass</c>).
/// </remarks>
public static class ShieldSync
{
    /// <summary>Читает непустые домены из файла живого щита (<c>desync-exclude.txt</c> или <c>desync-keep.txt</c>).</summary>
    public static IReadOnlyList<string> ReadListFile(string path)
    {
        if (!File.Exists(path))
            return [];

        try
        {
            return File.ReadAllLines(path)
                .Select(l => l.Trim().TrimEnd('.'))
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Возвращает устаревшие домены, которые всё ещё лежат в живом <c>desync-exclude.txt</c>,
    /// хотя по текущим правилам и текущему <c>hosts</c> их там больше быть не должно.
    /// </summary>
    /// <remarks>
    /// Если пользователь правил <c>rules.user.yaml</c> уже после сборки щита (не перезапуская движки),
    /// метод возвращает пусто, чтобы не путать неприменённое правило маршрутов с устаревшим <c>hosts</c>.
    /// </remarks>
    public static IReadOnlyList<string> FindStaleExcludedNames(
        AppSettings settings,
        RuleEngine? preloadedEngine = null,
        string? root = null,
        string? rulesPath = null,
        string? hostsPath = null,
        string? excludePath = null)
    {
        var exPath = excludePath ?? ResolvePath(root, WinwsCommandLine.DefaultExcludeListPath);
        if (!File.Exists(exPath))
            return [];

        var uPath = rulesPath ?? ResolvePath(root, UserRulesFile.DefaultPath);
        var sPath = rulesPath is null ? ResolvePath(root, AppSettings.DefaultPath) : null;
        if (ConfigNewerThanExclude(uPath, sPath, exPath))
            return [];

        var described = ComputeFreshExclusions(settings, preloadedEngine, root, uPath, hostsPath);
        if (described is null)
            return [];

        var fresh = described.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var live = ReadListFile(exPath);

        return live.Where(n => !fresh.Contains(n)).ToList();
    }

    /// <summary>
    /// Если <c>rules.user.yaml</c> не новее живого щита, а фактический <c>desync-exclude.txt</c>
    /// разошёлся с текущими <c>hosts</c> и правилами — атомарно переписывает <c>desync-exclude.txt</c>
    /// и <c>desync-keep.txt</c>, чтобы работающий <c>winws2</c> сразу подхватил изменения без перезапуска.
    /// </summary>
    public static ShieldSyncResult SyncIfStale(
        AppSettings settings,
        string? root = null,
        string? rulesPath = null,
        string? hostsPath = null,
        string? excludePath = null,
        string? keepPath = null)
    {
        var exPath = excludePath ?? ResolvePath(root, WinwsCommandLine.DefaultExcludeListPath);
        var kpPath = keepPath ?? ResolvePath(root, WinwsCommandLine.DefaultKeepListPath);

        var uPath = rulesPath ?? ResolvePath(root, UserRulesFile.DefaultPath);
        var sPath = rulesPath is null ? ResolvePath(root, AppSettings.DefaultPath) : null;

        SiteFixer.ShieldGate.Wait();
        try
        {
            if (!File.Exists(exPath))
                return new(false, [], []);

            if (ConfigNewerThanExclude(uPath, sPath, exPath))
                return new(false, [], []);

            var engine = LoadEngine(settings, root, uPath);
            if (engine is null)
                return new(false, [], []);

            var described = HostsFile.DescribeDesyncExclusions(engine.RuleSet, hostsPath, tunnelUp: settings.TunnelCarriesRoutes);
            var freshList = described.Select(e => e.Name).ToList();
            var freshSet = freshList.ToHashSet(StringComparer.OrdinalIgnoreCase);

            var liveList = ReadListFile(exPath);
            var liveSet = liveList.ToHashSet(StringComparer.OrdinalIgnoreCase);

            var removed = liveList.Where(n => !freshSet.Contains(n)).ToList();
            var added = freshList.Where(n => !liveSet.Contains(n)).ToList();

            if (removed.Count == 0 && added.Count == 0)
                return new(false, [], []);

            // Не удаляем файл при пустом списке: работающий winws2 игнорирует пропавший --hostlist
            // и держит старые домены в памяти. Комментарий «# empty» заставляет его перечитать пустой список.
            AtomicFile.WriteAllLines(exPath, freshList.Count > 0 ? freshList : ["# empty"]);

            var holes = HostsFile.CollectShieldHoles(engine.RuleSet, described);
            if (holes.Count > 0)
                AtomicFile.WriteAllLines(kpPath, holes);
            else if (File.Exists(kpPath))
                AtomicFile.WriteAllLines(kpPath, ["# empty"]);

            return new(true, removed, added);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, [], []);
        }
        finally
        {
            SiteFixer.ShieldGate.Release();
        }
    }

    /// <summary>
    /// Пересобирает живой щит <c>desync-exclude.txt</c> / <c>desync-keep.txt</c> строго по снимку
    /// работающего конфига (<paramref name="settings"/> + <paramref name="userRules"/>) и текущему
    /// <c>hosts</c>. Вызывается при откате правила маршрута из виджета, если правило затрагивало
    /// пины <c>hosts</c> или живой щит, чтобы не оставить в работающем <c>winws2</c> осиротевшие имена
    /// и не применить раньше времени другие неприменённые правила.
    /// </summary>
    public static ShieldSyncResult RebuildForSnapshot(
        AppSettings settings,
        IReadOnlyList<UserRuleEntry> userRules,
        string? root = null,
        string? hostsPath = null,
        string? excludePath = null,
        string? keepPath = null)
    {
        if (!settings.NeedsDesync)
            return new(false, [], []);

        var exPath = excludePath ?? ResolvePath(root, WinwsCommandLine.DefaultExcludeListPath);
        var kpPath = keepPath ?? ResolvePath(root, WinwsCommandLine.DefaultKeepListPath);

        string? tempRules = null;
        SiteFixer.ShieldGate.Wait();
        try
        {
            if (!File.Exists(exPath))
                return new(false, [], []);

            tempRules = Path.Combine(Path.GetTempPath(), $"nz-shield-{Guid.NewGuid():N}.yaml");
            var rulesFile = UserRulesFile.Empty(tempRules);
            rulesFile.ReplaceAll(userRules);
            rulesFile.Save();

            var engine = LoadEngine(settings, root, tempRules);
            if (engine is null)
                return new(false, [], []);

            var described = HostsFile.DescribeDesyncExclusions(engine.RuleSet, hostsPath, tunnelUp: settings.TunnelCarriesRoutes);
            var freshList = described.Select(e => e.Name).ToList();
            var freshSet = freshList.ToHashSet(StringComparer.OrdinalIgnoreCase);

            var liveList = ReadListFile(exPath);
            var liveSet = liveList.ToHashSet(StringComparer.OrdinalIgnoreCase);

            var removed = liveList.Where(n => !freshSet.Contains(n)).ToList();
            var added = freshList.Where(n => !liveSet.Contains(n)).ToList();

            var holes = HostsFile.CollectShieldHoles(engine.RuleSet, described);
            var liveHoles = File.Exists(kpPath) ? ReadListFile(kpPath) : [];
            bool holesChanged = !holes.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(liveHoles);

            if (removed.Count == 0 && added.Count == 0 && !holesChanged)
                return new(false, [], []);

            AtomicFile.WriteAllLines(exPath, freshList.Count > 0 ? freshList : ["# empty"]);

            if (holes.Count > 0)
                AtomicFile.WriteAllLines(kpPath, holes);
            else if (File.Exists(kpPath))
                AtomicFile.WriteAllLines(kpPath, ["# empty"]);

            return new(true, removed, added);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
        {
            return new(false, [], []);
        }
        finally
        {
            SiteFixer.ShieldGate.Release();
            if (tempRules is not null)
            {
                try { File.Delete(tempRules); }
                catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// Покрыт ли конкретный домен (или его родительская зона) списком живого файла <c>desync-exclude.txt</c>
    /// без дыры в <c>desync-keep.txt</c>.
    /// </summary>
    internal static bool IsLiveShielded(string host, IReadOnlySet<string> liveExcluded, IReadOnlySet<string> liveKeep)
    {
        if (MatchesAnyZone(host, liveKeep))
            return false;

        return MatchesAnyZone(host, liveExcluded);
    }

    private static bool MatchesAnyZone(string host, IReadOnlySet<string> zones)
    {
        if (zones.Count == 0)
            return false;

        var candidate = host.Trim().TrimEnd('.');
        while (candidate.Length > 0)
        {
            if (zones.Contains(candidate))
                return true;

            int dot = candidate.IndexOf('.');
            if (dot < 0)
                break;
            candidate = candidate[(dot + 1)..];
        }

        return false;
    }

    /// <summary>
    /// Находит домены из <paramref name="checkHosts"/>, которым по правилам назначен VPN (<see cref="RoutingMode.Proxy"/>)
    /// при работающем туннеле — чтобы в <see cref="DiscordTuner"/> распознать конфликт с чужими строками в <c>hosts</c>
    /// (отчёт NZ-7CC682, 20.12.2026: чужая запись в hosts отдаёт реальный IP вместо FakeIP и оставляет домен без VPN и без десинка).
    /// </summary>
    internal static IReadOnlyList<string> FindVpnDomains(
        AppSettings settings,
        IReadOnlyList<(string Host, string Label)> checkHosts,
        string? rulesPath = null,
        string? baseRulesPath = null)
    {
        if (!settings.TunnelCarriesRoutes)
            return [];

        try
        {
            var effectiveBase = baseRulesPath ?? settings.RulesPath;
            if (string.IsNullOrWhiteSpace(effectiveBase) || !File.Exists(effectiveBase))
                return [];

            var effectiveSettings = string.Equals(effectiveBase, settings.RulesPath, StringComparison.OrdinalIgnoreCase)
                ? settings
                : settings with { RulesPath = effectiveBase };

            var mode = effectiveSettings.Engines.Mode;
            var uPath = rulesPath ?? UserRulesFile.DefaultPath;
            var loaded = RuleSetLoader.LoadFor(effectiveSettings, mode, userPath: uPath);
            var ruleSet = loaded.RuleSet with { Operating = mode };
            RuleSetExpander.Expand(ruleSet, ZapretPaths.Discover()?.Root);
            if (Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(effectiveBase))) is { Length: > 0 } appRoot
                && ruleSet.Rules.Any(r => r.Match == MatchKind.HostList && r.HostListDomains.Count == 0))
            {
                RuleSetExpander.Expand(ruleSet, appRoot);
            }
            var engine = new RuleEngine(ruleSet);
            var now = DateTimeOffset.Now;

            var result = new List<string>();
            foreach (var (host, _) in checkHosts)
            {
                var decision = engine.Evaluate(new Core.Connections.ConnectionEvent
                {
                    Timestamp = now,
                    Protocol = Core.Connections.ProtocolKind.Tcp,
                    Hostname = host,
                    RemotePort = 443,
                });

                if (decision.Mode == RoutingMode.Proxy)
                    result.Add(host);
            }

            return result;
        }
        catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Находит домены из <paramref name="checkHosts"/>, выведенные из-под десинка щитом
    /// («напрямую», «через VPN» при выключенном туннеле или устаревшим файлом <c>desync-exclude.txt</c>),
    /// с указанием конкретного правила-виновника.
    /// </summary>
    internal static IReadOnlyList<string> FindBypassedDomains(
        AppSettings settings,
        IReadOnlyList<(string Host, string Label)> checkHosts,
        string? rulesPath = null,
        string? hostsPath = null,
        string? baseRulesPath = null,
        string? excludePath = null,
        string? keepPath = null) =>
        AnalyzeBypassedDomains(settings, checkHosts, isOwnedRule: null, rulesPath, hostsPath, baseRulesPath, excludePath, keepPath).AllNotes;

    /// <summary>
    /// Подробный разбор доменов, выведенных щитом из-под десинка: возвращает все заметки,
    /// отдельно те заметки, которые нельзя снять автоматически (например, «через VPN» без туннеля
    /// или широкие/базовые правила), и список конкретных пользовательских правил для автоисправления.
    /// </summary>
    internal static (IReadOnlyList<string> AllNotes, IReadOnlyList<string> UnfixableNotes, IReadOnlyList<TuneRuleFix> FixableRules) AnalyzeBypassedDomains(
        AppSettings settings,
        IReadOnlyList<(string Host, string Label)> checkHosts,
        Func<UserRuleEntry, bool>? isOwnedRule,
        string? rulesPath = null,
        string? hostsPath = null,
        string? baseRulesPath = null,
        string? excludePath = null,
        string? keepPath = null)
    {
        try
        {
            var effectiveBase = baseRulesPath ?? settings.RulesPath;
            if (string.IsNullOrWhiteSpace(effectiveBase) || !File.Exists(effectiveBase))
                return ([], [], []);

            var effectiveSettings = string.Equals(effectiveBase, settings.RulesPath, StringComparison.OrdinalIgnoreCase)
                ? settings
                : settings with { RulesPath = effectiveBase };

            var mode = effectiveSettings.Engines.Mode;
            var uPath = rulesPath ?? UserRulesFile.DefaultPath;
            var loaded = RuleSetLoader.LoadFor(effectiveSettings, mode, userPath: uPath);
            var ruleSet = loaded.RuleSet with { Operating = mode };
            RuleSetExpander.Expand(ruleSet, ZapretPaths.Discover()?.Root);
            if (Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(effectiveBase))) is { Length: > 0 } appRoot
                && ruleSet.Rules.Any(r => r.Match == MatchKind.HostList && r.HostListDomains.Count == 0))
            {
                RuleSetExpander.Expand(ruleSet, appRoot);
            }
            var engine = new RuleEngine(ruleSet);
            var exclusions = HostsFile.DescribeDesyncExclusions(ruleSet, hostsPath, tunnelUp: effectiveSettings.TunnelCarriesRoutes);
            var holes = HostsFile.ShieldHoleSet(HostsFile.CollectShieldHoles(ruleSet, exclusions));

            IReadOnlyList<UserRuleEntry> userRules = [];
            if (File.Exists(uPath))
            {
                try { userRules = RulesShare.Read(uPath); }
                catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException) { }
            }

            var liveExPath = excludePath ?? WinwsCommandLine.DefaultExcludeListPath;
            var liveKpPath = keepPath ?? WinwsCommandLine.DefaultKeepListPath;
            var liveExcluded = ReadListFile(liveExPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var liveKeep = ReadListFile(liveKpPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var grouped = new Dictionary<string, (List<string> Labels, bool Fixable)>(StringComparer.OrdinalIgnoreCase);
            var fixableByKey = new Dictionary<(MatchKind Match, string Value), (UserRuleEntry Entry, string Name, string Why, List<string> Labels)>();
            var now = DateTimeOffset.Now;

            void AddNote(string ruleNote, string label, bool fixable)
            {
                if (!grouped.TryGetValue(ruleNote, out var entry))
                    grouped[ruleNote] = entry = ([], fixable);

                if (!entry.Labels.Contains(label, StringComparer.OrdinalIgnoreCase))
                    entry.Labels.Add(label);

                if (entry.Fixable && !fixable)
                    grouped[ruleNote] = (entry.Labels, false);
            }

            foreach (var (host, label) in checkHosts)
            {
                var why = HostsFile.BypassFor(exclusions, host, holes);
                if (why is DesyncBypass.Direct or DesyncBypass.VpnWithoutTunnel)
                {
                    var decision = engine.Evaluate(new Core.Connections.ConnectionEvent
                    {
                        Timestamp = now,
                        Protocol = Core.Connections.ProtocolKind.Tcp,
                        Hostname = host,
                        RemotePort = 443,
                    });

                    string ruleNote;
                    bool canFix = false;
                    if (decision.Rule is { } rule)
                    {
                        var name = RulesShare.NameOf(new UserRuleEntry
                        {
                            Match = rule.Match,
                            Value = rule.Value,
                            Mode = rule.Mode,
                        });

                        var userEntry = rule.Source == RuleSource.User
                            ? userRules.FirstOrDefault(e => e.Enabled && !e.Off && e.Match == rule.Match && e.Matches(rule.Value))
                            : null;
                        bool deadRelayPin = userEntry is { Special: RouteSpecial.RelayPin }
                            && RoutePins.StateOf(userEntry, hostsPath).Pinned == 0;

                        if (deadRelayPin)
                            ruleNote = $"правило «{name}» (старый пин посредника без строк в hosts → напрямую)";
                        else if (why == DesyncBypass.VpnWithoutTunnel)
                            ruleNote = $"правило «{name}» (через VPN, но туннель не поднят)";
                        else
                            ruleNote = $"правило «{name}» (напрямую)";

                        // Автоматически снимаем ТОЛЬКО собственные пользовательские правила «напрямую» или мёртвый relay-pin,
                        // принадлежащие настраиваемому сервису. Маршруты «через VPN» (даже при выключенном туннеле) не удаляем.
                        if (why == DesyncBypass.Direct
                            && userEntry is not null
                            && isOwnedRule is not null
                            && isOwnedRule(userEntry)
                            && (userEntry.Mode == RoutingMode.Direct || deadRelayPin))
                        {
                            canFix = true;
                            var fixKey = (userEntry.Match, userEntry.Value.ToLowerInvariant());
                            if (!fixableByKey.TryGetValue(fixKey, out var item))
                            {
                                var fixWhy = deadRelayPin
                                    ? "старый пин посредника без строк в hosts"
                                    : "правило «напрямую»";
                                fixableByKey[fixKey] = item = (userEntry, name, fixWhy, []);
                            }

                            if (!item.Labels.Contains(label, StringComparer.OrdinalIgnoreCase))
                                item.Labels.Add(label);
                        }
                    }
                    else
                    {
                        ruleNote = why == DesyncBypass.VpnWithoutTunnel ? "через VPN без туннеля" : "напрямую";
                    }

                    AddNote(ruleNote, label, canFix);
                }
                else if (why == DesyncBypass.None && liveExcluded.Count > 0 && IsLiveShielded(host, liveExcluded, liveKeep))
                {
                    AddNote("устаревший файл щита desync-exclude.txt (перезапустите движки)", label, false);
                }
            }

            var allNotes = grouped
                .Select(p => $"{string.Join(", ", p.Value.Labels)} ← {p.Key}")
                .ToList();
            var unfixableNotes = grouped
                .Where(p => !p.Value.Fixable)
                .Select(p => $"{string.Join(", ", p.Value.Labels)} ← {p.Key}")
                .ToList();
            var fixes = fixableByKey.Values
                .Select(item => new TuneRuleFix(
                    TuneRuleFixKind.RemoveShieldRule,
                    item.Entry.Match,
                    item.Entry.Value,
                    item.Name,
                    $"{item.Why} выводит из-под десинка {string.Join(", ", item.Labels)}"))
                .ToList();

            return (allNotes, unfixableNotes, fixes);
        }
        catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException)
        {
            return ([], [], []);
        }
    }

    private static bool ConfigNewerThanExclude(string userRulesPath, string? settingsPath, string excludePath)
    {
        try
        {
            // Небольшой запас в 2 с: при старте движков файлы могут сохраняться почти одновременно.
            var threshold = File.GetLastWriteTimeUtc(excludePath).AddSeconds(2);

            if (File.Exists(userRulesPath) && File.GetLastWriteTimeUtc(userRulesPath) > threshold)
                return true;

            if (!string.IsNullOrWhiteSpace(settingsPath)
                && File.Exists(settingsPath)
                && File.GetLastWriteTimeUtc(settingsPath) > threshold)
            {
                return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static IReadOnlyList<(string Name, DesyncBypass Why)>? ComputeFreshExclusions(
        AppSettings settings,
        RuleEngine? preloadedEngine,
        string? root,
        string userRulesPath,
        string? hostsPath)
    {
        var engine = preloadedEngine ?? LoadEngine(settings, root, userRulesPath);
        if (engine is null)
            return null;

        try
        {
            return HostsFile.DescribeDesyncExclusions(engine.RuleSet, hostsPath, tunnelUp: settings.TunnelCarriesRoutes);
        }
        catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static RuleEngine? LoadEngine(AppSettings settings, string? root, string userRulesPath)
    {
        try
        {
            var baseRules = ResolvePath(root, settings.RulesPath);
            if (string.IsNullOrWhiteSpace(baseRules) || !File.Exists(baseRules))
                return null;

            var effectiveSettings = string.Equals(baseRules, settings.RulesPath, StringComparison.OrdinalIgnoreCase)
                ? settings
                : settings with { RulesPath = baseRules };

            var mode = settings.Engines.Mode;
            var loaded = RuleSetLoader.LoadFor(effectiveSettings, mode, userPath: userRulesPath);
            var ruleSet = loaded.RuleSet with { Operating = mode };
            var zapretRoot = ZapretPaths.Discover()?.Root;
            RuleSetExpander.Expand(ruleSet, zapretRoot);
            return new RuleEngine(ruleSet);
        }
        catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ResolvePath(string? root, string relativeOrAbsolute) =>
        string.IsNullOrEmpty(root) || Path.IsPathRooted(relativeOrAbsolute)
            ? relativeOrAbsolute
            : Path.Combine(root, relativeOrAbsolute);
}

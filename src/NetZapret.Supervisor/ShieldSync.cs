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
        if (UserRulesNewerThanExclude(uPath, exPath))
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

        if (!File.Exists(exPath))
            return new(false, [], []);

        var uPath = rulesPath ?? ResolvePath(root, UserRulesFile.DefaultPath);
        if (UserRulesNewerThanExclude(uPath, exPath))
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

        try
        {
            WinwsCommandLine.WriteExcludeList(freshList, exPath);
            var holes = HostsFile.CollectShieldHoles(engine.RuleSet, described);
            if (holes.Count > 0 || File.Exists(kpPath))
                WinwsCommandLine.WriteKeepList(holes, kpPath);

            return new(true, removed, added);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, [], []);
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

    private static bool UserRulesNewerThanExclude(string userRulesPath, string excludePath)
    {
        try
        {
            if (!File.Exists(userRulesPath))
                return false;

            // Небольшой запас в 2 с: при старте движков файлы могут сохраняться почти одновременно.
            return File.GetLastWriteTimeUtc(userRulesPath) > File.GetLastWriteTimeUtc(excludePath).AddSeconds(2);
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

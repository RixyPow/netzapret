namespace NetZapret.Core.Rules;

/// <summary>
/// Программы, чей трафик в sing-box идёт напрямую мимо VPN-сервера
/// (<c>process_name → direct</c>) без списков адресов и перезапусков при новых IP.
/// </summary>
/// <remarks>
/// <para>
/// Заведено как надстройка поверх папок программ «Маршрутов»
/// (<see cref="ProgramRoutes"/>): папки доменов и адресов с автопополнением
/// годятся для игр с кучными серверами, но для P2P-программ вроде торрентов
/// дописывают тысячи случайных сетей /24 и постоянно просят перезапускать
/// движки.
/// </para>
/// <para>
/// В «Туннеле» и «Гибриде» это правило выводит трафик процесса из VPN на
/// уровне sing-box и не включает полный перехват в «Гибриде»
/// (<see cref="RuleSet.RoutesProgramIntoTunnel"/> смотрит только на
/// <see cref="RoutingMode.Proxy"/>). В «Десинке» и «Игнорировать исключения»
/// не действует; на winws2 (десинк) не влияет, потому что WinDivert сетевого
/// уровня процессы не различает.
/// </para>
/// </remarks>
public static class TunnelBypassPrograms
{
    /// <summary>Имя исполняемого файла без пути (<c>uTorrent.exe</c>); <c>null</c> — не программа.</summary>
    public static string? Normalize(string? text) => ProgramRoutes.Normalize(text);

    /// <summary>Очищенный список уникальных имён программ с сохранением порядка.</summary>
    public static IReadOnlyList<string> Clean(IEnumerable<string>? programs)
    {
        if (programs is null)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        foreach (var raw in programs)
        {
            if (Normalize(raw) is { } name && seen.Add(name))
                result.Add(name);
        }

        return result;
    }

    /// <summary>Есть ли программа в списке исключений.</summary>
    public static bool Contains(IEnumerable<string>? programs, string? program)
    {
        if (programs is null || Normalize(program) is not { } target)
            return false;

        foreach (var raw in programs)
        {
            if (Normalize(raw) is { } item && string.Equals(item, target, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Возвращает настройки с добавленной программой; <c>null</c>, если имя
    /// некорректно или программа уже есть в списке.
    /// </summary>
    public static AppSettings? TryAdd(AppSettings settings, string? program, out string? normalized, out bool alreadyExists)
    {
        normalized = Normalize(program);
        alreadyExists = false;

        if (normalized is null)
            return null;

        var clean = Clean(settings.TunnelBypassPrograms);
        var target = normalized;

        if (clean.Any(p => string.Equals(p, target, StringComparison.OrdinalIgnoreCase)))
        {
            alreadyExists = true;
            return null;
        }

        return settings with { TunnelBypassPrograms = [.. clean, target] };
    }

    /// <summary>Возвращает настройки без указанной программы.</summary>
    public static AppSettings Remove(AppSettings settings, string? program)
    {
        var target = Normalize(program) ?? program?.Trim();

        if (string.IsNullOrEmpty(target))
            return settings;

        var kept = Clean(settings.TunnelBypassPrograms)
            .Where(p => !string.Equals(p, target, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return settings with { TunnelBypassPrograms = kept };
    }

    /// <summary>Правила для движка маршрутов: имя процесса → напрямую (слой настроек).</summary>
    public static IReadOnlyList<RoutingRule> Rules(IEnumerable<string>? programs) =>
        Clean(programs).Select(name => new RoutingRule
        {
            Match = MatchKind.Process,
            Value = name,
            Mode = RoutingMode.Direct,
            Source = RuleSource.Setting,
        }).ToList();
}

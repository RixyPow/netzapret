using System.Text;

namespace NetZapret.Core.Rules;

/// <summary>Программа в «Маршрутах»: папка из двух своих списков.</summary>
/// <param name="Program">Имя файла программы: «Diablo IV.exe».</param>
/// <param name="AutoFill">Дописывать ли в списки то, что программа открывает (<see cref="Connections.ProgramRouteLearner"/>).</param>
public sealed record ProgramRoute(string Program, bool AutoFill = true);

/// <summary>
/// Маршрут программы — не правило по процессу, а два своих списка:
/// домены и адреса, которые программа открывает.
/// </summary>
/// <remarks>
/// <para>
/// Правило по процессу sing-box узнаёт только внутри TUN, а в «Гибриде»
/// TUN забирает лишь адреса из правил: серверы игры по голым адресам шли
/// мимо, и «через VPN» для программы не значило ничего (04.10, прежние
/// правила снимались разовой миграцией). Списки имён и адресов действуют при
/// любом перехвате и у обоих движков — так же, как свой список сайта.
/// </para>
/// <para>
/// Владелец 13.10: папка программы на два маршрута — домены и адреса,
/// изначально пустые и выключенные, пополняются по «Наблюдению», у каждой
/// программы — выключатель автопополнения. Маршрут у каждого списка свой:
/// домены можно отправить в VPN, а адреса — оставить напрямую.
/// </para>
/// <para>
/// Списки лежат среди своих (<see cref="OwnLists.Folder"/>), в подпапке
/// <c>programs/</c>: они личные, в git и в поставку не идут, а движок
/// разбирает в них и имена, и адреса (<see cref="AddressInput.Split"/>).
/// Какие программы есть и пополняются ли — в настройках
/// (<see cref="AppSettings.ProgramRoutes"/>), имя файла списка из имени
/// программы не восстановить.
/// </para>
/// </remarks>
public static class ProgramRoutes
{
    /// <summary>Папка списков программ — в том виде, в каком путь пишется в правило.</summary>
    public const string Folder = OwnLists.Folder + "programs/";

    /// <summary>Имя программы так, как оно хранится: имя файла без пути.</summary>
    /// <returns><c>null</c> — не программа.</returns>
    /// <remarks>
    /// На Windows исполняемые файлы маршрутов обязаны оканчиваться на <c>.exe</c>
    /// (отсеиваются служебные процессы вроде <c>hosted-compute-agent</c> и <c>mode.com</c>).
    /// На Linux имена бинарников обычно без расширения (<c>firefox</c>, <c>curl</c>, <c>discord</c>),
    /// при этом явные Windows-пути (<c>C:\...</c>) по-прежнему требуют <c>.exe</c>.
    /// </remarks>
    public static string? Normalize(string? text) =>
        Normalize(text, requireExeExtension: OperatingSystem.IsWindows());

    /// <summary>Нормализация имени программы с явным выбором строгости <c>.exe</c> (для тестов и кроссплатформенной логики).</summary>
    internal static string? Normalize(string? text, bool requireExeExtension)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim().Trim('"');
        if (trimmed.Length == 0 || trimmed.Any(char.IsControl))
            return null;

        bool looksLikeWindowsPath = (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            || trimmed.Contains('\\');

        // Приводим '\' к '/', чтобы Windows-пути (C:\Games\app.exe) разбирались и на Linux.
        var name = Path.GetFileName(trimmed.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(name)
            || name is "." or ".."
            || name.StartsWith('#')
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
        {
            return null;
        }

        if (requireExeExtension || looksLikeWindowsPath)
        {
            return name.Length > 4 && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? name
                : null;
        }

        // На Linux отсекаем пустое расширение «.exe» и имена без букв/цифр.
        if (name.Equals(".exe", StringComparison.OrdinalIgnoreCase) || !name.Any(char.IsLetterOrDigit))
            return null;

        return name;
    }

    /// <summary>Основа имени файла: «Diablo IV.exe» → «diablo-iv.exe».</summary>
    internal static string Slug(string program) =>
        new(program.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-')
            .ToArray());

    /// <summary>Список доменов программы — значение правила.</summary>
    public static string DomainsPath(string program) => Folder + Slug(program) + ".domains.txt";

    /// <summary>Список адресов программы — значение правила.</summary>
    public static string AddressesPath(string program) => Folder + Slug(program) + ".addresses.txt";

    /// <summary>Список ли это программы, а не свой список сайта.</summary>
    public static bool IsProgramList(string? value) =>
        value is not null
        && value.Replace('\\', '/').StartsWith(Folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Заводит программу: два пустых списка и два выключенных маршрута на них.
    /// </summary>
    /// <returns><c>false</c> — такая программа уже есть.</returns>
    /// <remarks>
    /// Маршруты встают первыми в файле правил: у программы они узкие и
    /// выбраны человеком нарочно, а движок берёт первое совпавшее. Выключены —
    /// пока человек сам не выберет путь: пополненный наблюдением список
    /// без спроса не должен уводить имена программы куда-либо.
    /// </remarks>
    public static bool Add(string program, string settingsPath, string rulesPath, string? root = null)
    {
        var settings = AppSettings.Load(settingsPath);

        if (settings.ProgramRoutes.Any(p => Same(p.Program, program)))
            return false;

        WriteHeader(DomainsPath(program), program, "домены", root);
        WriteHeader(AddressesPath(program), program, "адреса", root);

        var rules = UserRulesFile.Load(rulesPath);
        rules.SetOff(MatchKind.HostList, DomainsPath(program));
        rules.SetOff(MatchKind.HostList, AddressesPath(program));

        // SetOff пишет в конец (или на место прежней записи) — переносим наверх:
        // домены, затем адреса. Ищем по значению, а не по месту в конце.
        rules.Move(IndexOf(rules, DomainsPath(program)), 0);
        rules.Move(IndexOf(rules, AddressesPath(program)), 1);
        rules.Save();

        (settings with { ProgramRoutes = [.. settings.ProgramRoutes, new ProgramRoute(program)] }).Save(settingsPath);

        return true;
    }

    /// <summary>Убирает программу целиком: маршруты, списки и запись в настройках.</summary>
    public static void Remove(string program, string settingsPath, string rulesPath, string? root = null)
    {
        var rules = UserRulesFile.Load(rulesPath);
        rules.Remove(MatchKind.HostList, DomainsPath(program));
        rules.Remove(MatchKind.HostList, AddressesPath(program));
        rules.Save();

        OwnLists.Delete(DomainsPath(program), root);
        OwnLists.Delete(AddressesPath(program), root);

        var settings = AppSettings.Load(settingsPath);
        (settings with { ProgramRoutes = settings.ProgramRoutes.Where(p => !Same(p.Program, program)).ToList() })
            .Save(settingsPath);
    }

    /// <summary>
    /// Заводит единое правило программы (<see cref="MatchKind.Process"/>) в начале файла правил.
    /// </summary>
    /// <returns><c>false</c> — имя не похоже на <c>*.exe</c> или правило по этой программе уже есть.</returns>
    /// <remarks>
    /// В новой модели (17.12) программа — одна строка, а не папка из двух списков:
    /// «напрямую» и «десинк» работают нативно через <c>winws2 --applist</c> и <c>sing-box</c>,
    /// а «через VPN» в «Туннеле» — нативно через <c>sing-box</c>. Файлы списков
    /// (<see cref="DomainsPath"/>, <see cref="AddressesPath"/>) создаются только по мере
    /// надобности (для выборочного захвата VPN в «Гибриде» — <see cref="EnsureLists"/>).
    /// </remarks>
    public static bool AddProcess(
        string program,
        string settingsPath,
        string rulesPath,
        bool off = true,
        RoutingMode mode = RoutingMode.Direct,
        string? recipe = null,
        string? server = null,
        string? root = null,
        string? udpRecipe = null,
        bool prepend = true)
    {
        if (Normalize(program) is not { } normalized)
            return false;

        var rules = UserRulesFile.Load(rulesPath);

        if (rules.Entries.Any(e => e.Match == MatchKind.Process && Same(e.Value, normalized)))
            return false;

        if (off)
            rules.SetOff(MatchKind.Process, normalized, prepend: prepend);
        else
            rules.Set(MatchKind.Process, normalized, mode, recipe: recipe, server: server, udpRecipe: udpRecipe, prepend: prepend);

        rules.Save();

        if (!off && mode == RoutingMode.Proxy)
            EnsureLists(normalized, root);

        return true;
    }

    /// <summary>
    /// Убирает единое правило программы, её вспомогательные списки, настройку автопополнения
    /// и возможное устаревшее исключение из <see cref="AppSettings.TunnelBypassPrograms"/>.
    /// </summary>
    public static void RemoveProcess(string program, string settingsPath, string rulesPath, string? root = null)
    {
        var raw = program.Trim();
        var target = Normalize(program) ?? raw;

        var rules = UserRulesFile.Load(rulesPath);
        rules.Remove(MatchKind.Process, target);
        if (!string.Equals(raw, target, StringComparison.OrdinalIgnoreCase))
            rules.Remove(MatchKind.Process, raw);
        rules.Remove(MatchKind.HostList, DomainsPath(target));
        rules.Remove(MatchKind.HostList, AddressesPath(target));
        rules.Save();

        OwnLists.Delete(DomainsPath(target), root);
        OwnLists.Delete(AddressesPath(target), root);

        var settings = AppSettings.Load(settingsPath);
        var keptRoutes = settings.ProgramRoutes.Where(p => !Same(p.Program, target)).ToList();
        var keptBypass = TunnelBypassPrograms.Clean(settings.TunnelBypassPrograms)
            .Where(p => !Same(p, target))
            .ToList();

        if (keptRoutes.Count != settings.ProgramRoutes.Count || keptBypass.Count != settings.TunnelBypassPrograms.Count)
        {
            (settings with { ProgramRoutes = keptRoutes, TunnelBypassPrograms = keptBypass }).Save(settingsPath);
        }
    }

    /// <summary>Создаёт пустые вспомогательные списки доменов и адресов программы, если их ещё нет.</summary>
    public static void EnsureLists(string program, string? root = null)
    {
        WriteHeader(DomainsPath(program), program, "домены", root);
        WriteHeader(AddressesPath(program), program, "адреса", root);
    }

    /// <summary>Включено ли автопополнение списков для программы (по умолчанию включено).</summary>
    public static bool IsAutoFillEnabled(AppSettings settings, string program) =>
        settings.ProgramRoutes.FirstOrDefault(p => Same(p.Program, program))?.AutoFill ?? true;

    /// <summary>
    /// Есть ли в пользовательских правилах прежняя папка из списков <c>programs/*.txt</c> для этой программы
    /// (остаётся после миграции только для смешанных ручных настроек, где домены и адреса ведут в разные пути).
    /// </summary>
    public static bool HasLegacyLists(IReadOnlyList<UserRuleEntry> entries, string program)
    {
        var domains = DomainsPath(program);
        var addresses = AddressesPath(program);

        return entries.Any(e => e.Match == MatchKind.HostList && (e.Matches(domains) || e.Matches(addresses)));
    }

    /// <summary>
    /// Программы с активным единым правилом «через VPN» (<see cref="MatchKind.Process"/>),
    /// которым в «Гибриде» нужен выборочный захват списков в TUN.
    /// </summary>
    public static IReadOnlyList<string> HybridProxyPrograms(RuleSet ruleSet) =>
        ruleSet.Rules
            .Where(r => r.Enabled && !r.Off && r.Match == MatchKind.Process && r.Mode == RoutingMode.Proxy)
            .Select(r => Normalize(r.Value))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Программы, ради которых в данный момент нужно запускать фоновое ETW-наблюдение:
    /// в «Гибриде» — единые правила «через VPN» с включённым автопополнением и уцелевшие
    /// смешанные старые папки с активным правилом. В «Туннеле» и «Десинке» ETW для программ не нужен.
    /// </summary>
    public static IReadOnlyList<string> ActiveAutoFillPrograms(
        AppSettings settings,
        IReadOnlyList<UserRuleEntry> userRules)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool hybridTunnel = settings.Mode == OperatingMode.Selective && settings.TunnelCarriesRoutes;

        if (hybridTunnel)
        {
            foreach (var entry in userRules)
            {
                if (!entry.Enabled || entry.Off || entry.Match != MatchKind.Process || entry.Mode != RoutingMode.Proxy)
                    continue;

                if (Normalize(entry.Value) is { } name
                    && IsAutoFillEnabled(settings, name)
                    && seen.Add(name))
                {
                    result.Add(name);
                }
            }
        }

        // Устаревшие (смешанные) папки, оставшиеся без единого MatchKind.Process:
        // продолжаем их пополнять, пока у папки включено AutoFill и хотя бы один список активен.
        var bypassActive = settings.Engines.Tunnel && !settings.Engines.IgnoreExclusions;

        foreach (var route in settings.ProgramRoutes)
        {
            if (!route.AutoFill || !seen.Add(route.Program))
                continue;

            if (userRules.Any(e => e.Match == MatchKind.Process && Same(e.Value, route.Program)))
                continue;

            if (bypassActive && TunnelBypassPrograms.Contains(settings.TunnelBypassPrograms, route.Program))
                continue;

            if (!HasLegacyLists(userRules, route.Program))
                continue;

            result.Add(route.Program);
        }

        return result;
    }

    /// <summary>Включает или выключает автопополнение программы.</summary>
    public static void SetAutoFill(string program, bool on, string settingsPath)
    {
        var target = Normalize(program) ?? program.Trim();
        var settings = AppSettings.Load(settingsPath);
        bool found = false;

        var updated = settings.ProgramRoutes
            .Select(p =>
            {
                if (!Same(p.Program, target))
                    return p;

                found = true;
                return p with { AutoFill = on };
            })
            .ToList();

        if (!found)
            updated.Add(new ProgramRoute(target, on));

        (settings with { ProgramRoutes = updated }).Save(settingsPath);
    }

    /// <summary>Строки списка — домены или адреса, без комментариев.</summary>
    public static IReadOnlyList<string> Entries(string listPath, string? root = null) =>
        OwnLists.Names(listPath, root);

    /// <summary>
    /// Убирает из доменов программ имена, о которых решил человек.
    /// </summary>
    /// <remarks>
    /// Выученное до 08.11, когда учитель ещё не смотрел на чужие решения
    /// (<see cref="Connections.ProgramRouteLearner.DecidedByPerson"/>): у человека
    /// из чата Chrome «через VPN» успел выучить vk.com. Порядок движка его
    /// решение теперь и так ставит выше, но строка в списке программы
    /// осталась бы ловушкой — сними он своё правило, vk снова ушёл бы в VPN.
    /// Только домены: адрес в списке — сеть /24, и чужое решение о соседнем
    /// адресе ещё не значит, что эта сеть лишняя.
    /// </remarks>
    /// <param name="engine">Правила со всеми списками (<c>RuleSetExpander.LoadFor</c>).</param>
    /// <returns>Убранное: программа и имя.</returns>
    public static IReadOnlyList<(string Program, string Name)> Prune(
        RuleEngine engine, string settingsPath, string? root = null)
    {
        var removed = new List<(string, string)>();
        var programs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var route in AppSettings.Load(settingsPath).ProgramRoutes)
        {
            if (seen.Add(route.Program))
                programs.Add(route.Program);
        }

        // Учитываем и единые правила MatchKind.Process → Proxy (rules.user.yaml):
        // их вспомогательные списки доменов живут на диске без обязательной записи в settings.ProgramRoutes.
        foreach (var program in HybridProxyPrograms(engine.RuleSet))
        {
            if (seen.Add(program))
                programs.Add(program);
        }

        foreach (var program in programs)
        {
            var list = DomainsPath(program);

            var decided = Entries(list, root)
                .Where(name => AddressInput.Normalize(name) is null)
                .Where(name => engine.Evaluate(Connections.ConnectionEvent.Describe(name)).Rule is { } rule
                    && Connections.ProgramRouteLearner.DecidedByPerson(rule))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (decided.Count == 0)
                continue;

            RemoveLines(list, decided, root);
            removed.AddRange(decided.Select(name => (program, name)));
        }

        return removed;
    }

    /// <summary>Убирает строки списка, не трогая шапку и прочее.</summary>
    private static void RemoveLines(string listPath, IReadOnlySet<string> names, string? root)
    {
        var full = Full(listPath, root);

        if (!File.Exists(full))
            return;

        // Нормализуем строку так же, как Entries(): иначе дописанные руками
        // «*.vk.com» или «vk.com # заметка» попадали бы в отчёт Prune, но оставались в файле.
        var kept = File.ReadAllLines(full)
            .Where(line =>
            {
                var normalized = line.Split('#')[0].Trim().TrimStart('*', '.');
                return normalized.Length == 0 || !names.Contains(normalized);
            })
            .ToList();

        AtomicFile.WriteAllText(full, string.Join("\r\n", kept) + "\r\n");
    }

    /// <summary>Дописывает строку в список программы.</summary>
    internal static void Append(string listPath, string value, string? root = null)
    {
        var full = Full(listPath, root);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        var prefix = NeedsLeadingNewLine(full) ? "\r\n" : string.Empty;

        File.AppendAllText(full, prefix + value + "\r\n", new UTF8Encoding(false));
    }

    private static bool NeedsLeadingNewLine(string path)
    {
        if (!File.Exists(path))
            return false;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        if (stream.Length == 0)
            return false;

        stream.Seek(-1, SeekOrigin.End);
        return stream.ReadByte() != '\n';
    }

    private static int IndexOf(UserRulesFile rules, string value)
    {
        for (int i = 0; i < rules.Entries.Count; i++)
        {
            if (rules.Entries[i].Match == MatchKind.HostList && rules.Entries[i].Matches(value))
                return i;
        }

        return -1;
    }

    internal static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void WriteHeader(string listPath, string program, string what, string? root)
    {
        var full = Full(listPath, root);

        // Оставшийся от прежнего раза список не переписываем: в нём может быть
        // дописанное руками.
        if (File.Exists(full))
            return;

        AtomicFile.WriteAllText(full, Header(program, what));
    }

    /// <summary>Шапка списка программы — одна и у заведённого здесь, и у привезённого пакетом (<see cref="RouteBundles"/>).</summary>
    /// <param name="what">«домены» или «адреса».</param>
    internal static string Header(string program, string what) =>
        $"# Маршрут программы {program}: {what}.\r\n"
        + "#\r\n"
        + "# Пополняется сам, пока у программы включено автопополнение и идёт\r\n"
        + "# «Наблюдение». Дописывать можно и руками, по одному в строке.\r\n"
        + "# Правка действует со следующего запуска движков.\r\n";

    private static string Full(string value, string? root) =>
        Path.GetFullPath(Path.Combine(root ?? Directory.GetCurrentDirectory(), value));
}

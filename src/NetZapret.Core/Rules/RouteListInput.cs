using System.Text.RegularExpressions;
using NetZapret.Core.Connections;

namespace NetZapret.Core.Rules;

/// <summary>Итог записи списка доменов/адресов в единый файл <c>hostlist</c>.</summary>
public sealed record RouteHostListWriteResult(
    string Path,
    string Name,
    int AddedEntries,
    bool AppendedToExisting);

/// <summary>Что вышло из вставленного списка и что с ним будет.</summary>
public sealed record RouteListPlan
{
    /// <summary>Что запишется: имена сайтов (без <c>*.</c>) и подсети, по порядку вставки.</summary>
    public IReadOnlyList<string> Sites { get; init; } = [];

    /// <summary>Подсети и адреса — правилом <c>ip</c>.</summary>
    public IReadOnlyList<string> Subnets { get; init; } = [];

    /// <summary>Из записываемых — те, что сейчас ведёт правило сервиса другим путём: своё его перекроет.</summary>
    public IReadOnlyList<string> Overrides { get; init; } = [];

    /// <summary>Уже есть своё правило — путь меняется в его строке.</summary>
    public IReadOnlyList<string> AlreadyOwn { get; init; } = [];

    /// <summary>Уже идут выбранным путём по правилу сервиса — своё правило было бы двойником.</summary>
    public IReadOnlyList<string> SameRoute { get; init; } = [];

    /// <summary>Имена самой программы — прокси Telegram, проверка сети Windows.</summary>
    public IReadOnlyList<string> ProgramOwn { get; init; } = [];

    /// <summary>Не похоже ни на сайт, ни на адрес.</summary>
    public IReadOnlyList<string> NotNames { get; init; } = [];

    /// <summary>Сколько всего запишется.</summary>
    public int Count => Sites.Count + Subnets.Count;
}

/// <summary>
/// Список сайтов, вставленный в «Маршруты» разом (идея №14, владелец 19.10: «делай»).
/// </summary>
/// <remarks>
/// <para>
/// Откуда взялось: 10.10 владелец скопировал из «Наблюдения» 77 имён и спросил,
/// удобно ли вписывать их в «Маршруты». Поле принимало одно имя, а список —
/// только по одному.
/// </para>
/// <para>
/// Один путь на всю вставку: выбор на каждую строку — снова сорок решений,
/// а поправить отдельное потом можно в его строке. Разбор имени тот же, что
/// у поля «Маршрутов» (<see cref="DomainInput"/>, <see cref="AddressInput"/>).
/// </para>
/// </remarks>
public static class RouteListInput
{
    /// <summary>
    /// Зоны подставных имён прокси Telegram (tg-ws-proxy): <c>kwsN.&lt;зона&gt;</c>.
    /// </summary>
    /// <remarks>
    /// Из журналов наблюдения владельца, 10.10–19.10: процесс tg-ws-proxy.exe
    /// ходил ровно на эти зоны, и больше их не открывал никто. Открытым текстом
    /// в самом tg-ws-proxy их нет. Маршрут на них уведёт прокси Telegram мимо
    /// того пути, на котором он работает.
    /// </remarks>
    private static readonly string[] TelegramProxyZones =
    [
        "pclead.co.uk", "offshor.co.uk", "cakeisalie.co.uk", "noskomnadzor.co.uk", "notelega.co.uk",
        "kartoshka.co.uk", "sorokdva.co.uk", "sorokodin.co.uk", "lovetrue.co.uk",
        "pyatdesyatdva.co.uk", "pyatdesyatodin.co.uk",
    ];

    /// <summary>Проверка сети Windows: по ней система решает, есть ли интернет.</summary>
    private static readonly string[] WindowsChecks = ["msftncsi.com", "msftconnecttest.com"];

    private static readonly Regex TelegramProxyName = new(
        @"^kws\d+\.[a-z0-9-]+\.co\.uk$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    /// <summary>
    /// Части вставленного: строки, запятые, точки с запятой, пробелы. Комментарий
    /// с <c>#</c> до конца строки отбрасывается — так пишутся наши списки.
    /// </summary>
    public static IReadOnlyList<string> Split(string? text) =>
        [.. (text ?? string.Empty)
            .Split('\n')
            .Select(line => line.IndexOf('#') is var at and >= 0 ? line[..at] : line)
            .SelectMany(line => line.Split([',', ';', ' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries))
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)];

    /// <summary>Список ли это, а не одно имя: две части и больше.</summary>
    public static bool IsList(string? text) => Split(text).Count >= 2;

    /// <summary>Имя самой программы — его в маршруты не пускаем.</summary>
    public static bool IsProgramOwn(string name)
    {
        var host = name.Trim().TrimEnd('.').ToLowerInvariant();

        return TelegramProxyName.IsMatch(host)
            || TelegramProxyZones.Concat(WindowsChecks).Any(zone => host == zone || host.EndsWith("." + zone, StringComparison.Ordinal));
    }

    /// <summary>
    /// Что запишется из вставленного и почему остальное — нет.
    /// </summary>
    /// <param name="engine">
    /// Движок правил последней сборки — тот же, что у <c>nz where</c>: он
    /// говорит, какое правило ведёт имя сейчас. <c>null</c> — не собран;
    /// тогда своё правило ищется только по точному значению в <paramref name="own"/>.
    /// </param>
    /// <param name="own">Свои правила файла — для случая без движка.</param>
    /// <param name="chosen">Путь, выбранный для всей вставки.</param>
    /// <param name="toSite">
    /// Сводить имя к сайту (<see cref="WatchEntry.SiteOf"/>): длинные имена CDN
    /// меняются, и правило на точное имя завтра ни с чем не совпало бы.
    /// </param>
    public static RouteListPlan Plan(
        string? text,
        RuleEngine? engine,
        IReadOnlyList<UserRuleEntry> own,
        RoutingMode chosen,
        bool toSite = true)
    {
        var sites = new List<string>();
        var subnets = new List<string>();
        var overrides = new List<string>();
        var already = new List<string>();
        var same = new List<string>();
        var program = new List<string>();
        var notNames = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in Split(text))
        {
            string value;
            bool subnet = false;

            if (AddressInput.Normalize(part) is { } address)
            {
                value = address;
                subnet = true;
            }
            else if (DomainInput.Normalize(part) is { } name)
            {
                value = toSite ? WatchEntry.SiteOf(name) : name;
            }
            else
            {
                if (seen.Add("?" + part))
                    notNames.Add(part);

                continue;
            }

            if (!seen.Add(value))
                continue;

            if (!subnet && IsProgramOwn(value))
            {
                program.Add(value);
                continue;
            }

            switch (Judge(value, subnet, engine, own, chosen))
            {
                case Verdict.Own:
                    already.Add(value);
                    continue;
                case Verdict.Same:
                    same.Add(value);
                    continue;
                case Verdict.Override:
                    overrides.Add(value);
                    break;
            }

            (subnet ? subnets : sites).Add(value);
        }

        return new RouteListPlan
        {
            Sites = sites,
            Subnets = subnets,
            Overrides = overrides,
            AlreadyOwn = already,
            SameRoute = same,
            ProgramOwn = program,
            NotNames = notNames,
        };
    }

    /// <summary>
    /// Подбирает свободное имя файла для нового своего списка (<see cref="OwnLists"/>):
    /// из имени импортированного файла, названия папки или общего суффикса доменов.
    /// </summary>
    public static string SuggestListName(
        RouteListPlan plan,
        string? folder = null,
        string? sourceFileName = null,
        string? root = null)
    {
        string? raw = null;

        if (!string.IsNullOrWhiteSpace(sourceFileName))
            raw = OwnLists.Normalize(System.IO.Path.GetFileNameWithoutExtension(sourceFileName.Trim()));

        if (raw is null && !string.IsNullOrWhiteSpace(folder))
            raw = OwnLists.Normalize(folder);

        if (raw is null && plan.Sites.Count > 0)
        {
            var basis = CommonSuffix(plan.Sites) ?? WatchEntry.SiteOf(plan.Sites[0]);
            if (basis.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && basis.IndexOf('.', 4) > 0)
                basis = basis[4..];
            raw = OwnLists.Normalize(basis);
        }

        if (raw is null && plan.Subnets.Count > 0)
            raw = OwnLists.Normalize(plan.Subnets[0].Replace('/', '-'));

        var stem = raw ?? "my-list";
        if (!OwnLists.Exists(stem, root))
            return stem;

        var baseStem = stem.Length > 58 ? stem[..58].TrimEnd('-', '.', '_') : stem;
        if (baseStem.Length == 0)
            baseStem = "list";

        for (int n = 2; n < 10_000; n++)
        {
            var candidate = $"{baseStem}-{n}";
            if (!OwnLists.Exists(candidate, root))
                return candidate;
        }

        return $"{baseStem}-{Guid.NewGuid():N}"[..Math.Min(64, baseStem.Length + 9)];
    }

    /// <summary>
    /// Записывает план в единый свой <c>hostlist</c> (<c>config/lists/own/&lt;name&gt;.txt</c>)
    /// и одно правило <see cref="MatchKind.HostList"/>. Сохраняет <paramref name="file"/> вызывающий.
    /// </summary>
    /// <remarks>
    /// Свой список (<see cref="OwnLists"/>) поддерживает и домены, и адреса/подсети в одном файле
    /// (разбирается через <see cref="AddressInput.Split"/> в <c>RuleSetExpander</c>). Если файл
    /// с указанным именем уже есть — новые строки дописываются без дублей и потери комментариев.
    /// </remarks>
    public static RouteHostListWriteResult? WriteAsHostList(
        RouteListPlan plan,
        string listName,
        RoutingMode mode,
        UserRulesFile file,
        string? recipe = null,
        string? dns = null,
        bool prepend = true,
        string? root = null)
    {
        var cleanName = OwnLists.Normalize(listName)
            ?? throw new ArgumentException($"Недопустимое название списка «{listName}».", nameof(listName));

        if (plan.Count == 0)
            return null;

        var orderedSites = OrderBatchSpecificFirst(plan.Sites);
        var entries = new List<string>(orderedSites.Count + plan.Subnets.Count);
        entries.AddRange(orderedSites);
        entries.AddRange(plan.Subnets);

        var (path, added, existed) = OwnLists.AppendOrCreate(cleanName, entries, root);

        var appliedRecipe = mode == RoutingMode.Desync && plan.Sites.Count > 0 && !string.IsNullOrWhiteSpace(recipe)
            ? recipe.Trim()
            : null;

        // Точечный DNS имеет смысл только если в списке есть доменные имена.
        var appliedDns = plan.Sites.Count > 0 && !string.IsNullOrWhiteSpace(dns)
            ? dns.Trim()
            : null;

        file.Set(
            MatchKind.HostList,
            path,
            mode,
            recipe: appliedRecipe,
            dns: appliedDns,
            prepend: prepend);

        return new RouteHostListWriteResult(path, cleanName, added, existed);
    }

    /// <summary>
    /// Записывает план в файл своих правил — тем же видом, что поле «Маршрутов»:
    /// сайт — <c>*.имя</c>, адрес — правилом <c>ip</c>. Рецепт десинка (<paramref name="recipe"/>)
    /// и точечный DNS (<paramref name="dns"/>) применяются только к доменам — у адресных
    /// правил их нет. Сохраняет вызывающий.
    /// </summary>
    /// <param name="prepend">
    /// Вставлять новые правила в начало файла (сохраняя порядок вставки и ставя более специфичные
    /// поддомены внутри пачки выше их родительских доменов, чтобы пачка не перекрывала сама себя).
    /// </param>
    /// <returns>Записанные значения правил по порядку.</returns>
    public static IReadOnlyList<(MatchKind Match, string Value)> Write(
        RouteListPlan plan,
        RoutingMode mode,
        UserRulesFile file,
        string? recipe = null,
        bool prepend = false,
        string? dns = null)
    {
        var appliedRecipe = mode == RoutingMode.Desync && !string.IsNullOrWhiteSpace(recipe)
            ? recipe.Trim()
            : null;
        var appliedDns = !string.IsNullOrWhiteSpace(dns) ? dns.Trim() : null;

        // Более длинные/глубокие поддомены внутри одной пачки ставим раньше родительских,
        // сохраняя порядок несвязанных строк (устойчивая сортировка по глубине не нужна —
        // только поддомены, чей родитель тоже есть в этой пачке, поднимаются перед ним).
        var orderedSites = OrderBatchSpecificFirst(plan.Sites);

        var items = new List<(MatchKind Match, string Value, string? Recipe, string? Dns)>(orderedSites.Count + plan.Subnets.Count);
        foreach (var site in orderedSites)
            items.Add((MatchKind.Domain, "*." + site, appliedRecipe, appliedDns));

        foreach (var subnet in plan.Subnets)
            items.Add((MatchKind.Ip, subnet, null, null));

        if (prepend)
        {
            // При вставке в начало идём с хвоста, чтобы итоговый порядок в начале файла совпал с items.
            for (int i = items.Count - 1; i >= 0; i--)
                file.Set(items[i].Match, items[i].Value, mode, recipe: items[i].Recipe, dns: items[i].Dns, prepend: true);
        }
        else
        {
            foreach (var item in items)
                file.Set(item.Match, item.Value, mode, recipe: item.Recipe, dns: item.Dns, prepend: false);
        }

        return items.Select(i => (i.Match, i.Value)).ToList();
    }

    /// <summary>Общий доменный суффикс (минимум 2 метки) для всех сайтов в списке, если он есть.</summary>
    private static string? CommonSuffix(IReadOnlyList<string> sites)
    {
        if (sites.Count == 0)
            return null;

        var firstLabels = sites[0].Split('.', StringSplitOptions.RemoveEmptyEntries);
        int common = firstLabels.Length;

        for (int i = 1; i < sites.Count && common >= 2; i++)
        {
            var labels = sites[i].Split('.', StringSplitOptions.RemoveEmptyEntries);
            int matched = 0;
            int max = Math.Min(common, labels.Length);

            while (matched < max
                && string.Equals(
                    firstLabels[firstLabels.Length - 1 - matched],
                    labels[labels.Length - 1 - matched],
                    StringComparison.OrdinalIgnoreCase))
            {
                matched++;
            }

            common = matched;
        }

        if (common < 2)
            return null;

        return string.Join('.', firstLabels[^common..]);
    }

    private static IReadOnlyList<string> OrderBatchSpecificFirst(IReadOnlyList<string> sites)
    {
        if (sites.Count < 2)
            return sites;

        var result = sites.ToList();
        // Простая устойчивая перестановка: если в пачке есть пара (parent, sub.parent),
        // поднимаем sub.parent непосредственно перед parent.
        for (int i = 0; i < result.Count; i++)
        {
            for (int j = i + 1; j < result.Count; j++)
            {
                var parent = result[i];
                var candidate = result[j];
                if (candidate.Length > parent.Length
                    && candidate[candidate.Length - parent.Length - 1] == '.'
                    && candidate.EndsWith(parent, StringComparison.OrdinalIgnoreCase))
                {
                    result.RemoveAt(j);
                    result.Insert(i, candidate);
                    j = i;
                }
            }
        }

        return result;
    }

    private enum Verdict { New, Override, Own, Same }

    private static Verdict Judge(string value, bool subnet, RuleEngine? engine, IReadOnlyList<UserRuleEntry> own, RoutingMode chosen)
    {
        if (engine is null)
        {
            var exact = subnet ? value : "*." + value;

            return own.Any(e => e.Match == (subnet ? MatchKind.Ip : MatchKind.Domain)
                    && string.Equals(e.Value, exact, StringComparison.OrdinalIgnoreCase))
                ? Verdict.Own
                : Verdict.New;
        }

        // Подсеть спрашивается своим началом: правило по адресу, накрывшее
        // начало, накрывает и сеть — точнее без перебора адресов не сказать.
        var target = subnet ? value.Split('/')[0] : value;
        var decision = engine.Evaluate(ConnectionEvent.Describe(target));

        if (decision.Rule is not { } rule || rule.Source == RuleSource.Fallback)
            return Verdict.New;

        // Своё — домен и адрес человека и его списки; часть сервиса, которой
        // он выбрал путь, тоже записана им, но своим правилом не считается.
        bool mine = rule.Source == RuleSource.User
            && (rule.Match is MatchKind.Domain or MatchKind.Ip
                || (rule.Match == MatchKind.HostList && OwnLists.IsOwn(rule.Value)));

        if (mine)
            return Verdict.Own;

        return decision.Mode == chosen ? Verdict.Same : Verdict.Override;
    }
}

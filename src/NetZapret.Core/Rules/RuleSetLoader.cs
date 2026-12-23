using NetZapret.Core.Mods;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace NetZapret.Core.Rules;

/// <summary>
/// Загружает набор правил из YAML (или JSON — YAML является его надмножеством).
/// </summary>
public static class RuleSetLoader
{
    public static RuleEngine LoadFromFile(string path)
    {
        if (!File.Exists(path))
            throw new RuleConfigurationException($"Файл конфига не найден: {path}");

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (IOException ex)
        {
            throw new RuleConfigurationException($"Не удалось прочитать {path}: {ex.Message}", ex);
        }

        try
        {
            return Load(text);
        }
        catch (RuleConfigurationException ex)
        {
            throw new RuleConfigurationException($"{path}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Загружает базовый набор и накладывает поверх пользовательский.
    /// </summary>
    /// <param name="basePath">Выверенный набор: то, что заблокировано наверняка.</param>
    /// <param name="userPath">Выбор пользователя; может отсутствовать.</param>
    /// <remarks>
    /// Два файла, а не один: базовый обновляется вместе с программой, и правки
    /// человека в нём затирались бы. Разделение позволяет обновлять первый,
    /// не трогая второй.
    /// </remarks>
    /// <param name="mode">
    /// Режим из настроек. Перекрывает записанный в файле.
    /// </param>
    /// <remarks>
    /// <para>
    /// Параметр появился поздно и по нужде. Комментарий ниже с самого начала
    /// утверждал, что «общие настройки живут в меню», — но передать их сюда
    /// было нечем, и режим всегда брался из <c>rules.yaml</c>, где стоит
    /// <c>selective</c>. Человек переключал «всё через VPN», а правила
    /// вычислялись по-прежнему.
    /// </para>
    /// <para>
    /// Умолчание пересчитывается вместе с режимом. Иначе «всё через VPN»
    /// оставляло бы десинк тем, что не покрыто правилами, — то есть
    /// большинству.
    /// </para>
    /// </remarks>
    public static RuleEngine LoadLayered(string basePath, string? userPath, OperatingMode? mode = null) =>
        LoadLayeredWithSilenced(basePath, userPath, mode).Engine;

    private static string RuleKey(RoutingRule rule) => rule.Match + "|" + rule.Value.Replace('\\', '/');

    private sealed record LayeredRaw(
        IReadOnlyList<RoutingRule> Own,
        IReadOnlyList<RoutingRule> BaseKept,
        RoutingMode DefaultMode,
        string? DefaultServer,
        OperatingMode Operating,
        IReadOnlyList<string> Capture,
        HashSet<string>? Silenced);

    private static LayeredRaw LoadLayeredRaw(
        string basePath,
        string? userPath,
        OperatingMode? mode)
    {
        var baseParsed = ParseFile(ReadFileWithRetry(basePath));

        if (userPath is null || !File.Exists(userPath))
        {
            var operatingOnly = mode ?? baseParsed.Operating;
            return new LayeredRaw(
                Own: [],
                BaseKept: baseParsed.Rules,
                DefaultMode: mode is null ? baseParsed.DefaultMode : DefaultFor(operatingOnly),
                DefaultServer: baseParsed.DefaultServer,
                Operating: operatingOnly,
                Capture: baseParsed.Capture,
                Silenced: null);
        }

        // Один проход чтения и разбора userPath вместо двух (LoadFromFile + LoadRawRules):
        // сырые записи сразу дают и активные правила, и выключенные «mode: off» (02.12).
        var userParsed = ParseFile(ReadFileWithRetry(userPath));
        var userRules = new List<RoutingRule>(userParsed.Rules.Count);
        HashSet<string>? silenced = null;

        foreach (var rule in userParsed.Rules)
        {
            if (!rule.Enabled)
                continue;

            if (rule.Off)
            {
                (silenced ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(RuleKey(rule));
                continue;
            }

            rule.Source = RuleSource.User;
            userRules.Add(rule);
        }

        var kept = silenced is null
            ? baseParsed.Rules
            : baseParsed.Rules.Where(r => !silenced.Contains(RuleKey(r))).ToList();

        var operating = mode ?? baseParsed.Operating;

        // Режим и умолчание берутся из базового: пользовательский файл описывает
        // только отдельные маршруты, общие настройки живут в меню.
        var capture = baseParsed.Capture
            .Concat(userParsed.Capture)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new LayeredRaw(
            Own: userRules,
            BaseKept: kept,
            DefaultMode: mode is null ? baseParsed.DefaultMode : DefaultFor(operating),
            DefaultServer: baseParsed.DefaultServer,
            Operating: operating,
            Capture: capture,
            Silenced: silenced);
    }

    private static (RuleEngine Engine, HashSet<string>? Silenced) LoadLayeredWithSilenced(
        string basePath,
        string? userPath,
        OperatingMode? mode)
    {
        var raw = LoadLayeredRaw(basePath, userPath, mode);
        var merged = raw.Own.Count == 0 ? raw.BaseKept : raw.Own.Concat(raw.BaseKept).ToList();
        var engine = RuleEngine.Build(merged, raw.DefaultMode, raw.DefaultServer, raw.Operating);

        return (raw.Capture.Count > 0 ? engine.WithCapture(raw.Capture) : engine, raw.Silenced);
    }

    /// <summary>
    /// Правила по настройкам: оба файла, режим и правила выключателей.
    /// </summary>
    /// <param name="mode">Режим, если он не тот, что в настройках (запуск движков решает свой).</param>
    /// <param name="userPath">Свои правила; <c>null</c> — <see cref="UserRulesFile.DefaultPath"/>. Для тестов.</param>
    /// <remarks>
    /// Одна загрузка на всех: движки, «Маршруты», «Куда пойдёт соединение»,
    /// проверка блокировок. Правило выключателя, добавленное только при
    /// сборке конфига, разошлось бы с «Куда пойдёт» — а тот обещает отвечать
    /// тем же движком, что решает судьбу настоящих соединений.
    /// Правила выключателей встают после своих и перед базовыми.
    /// </remarks>
    public static RuleEngine LoadFor(AppSettings settings, OperatingMode? mode = null, string? userPath = null) =>
        LoadFor(settings, mode, userPath, includeMods: userPath is null);

    public static RuleEngine LoadFor(AppSettings settings, OperatingMode? mode, string? userPath, bool includeMods) =>
        LoadForWithMods(settings, mode, userPath, includeMods ? ModContent.RuleFiles() : []);

    internal static RuleEngine LoadForWithMods(
        AppSettings settings,
        OperatingMode? mode,
        string? userPath,
        IReadOnlyList<ModRulesSource> modSources)
    {
        // Берём сырые слои и строим RuleEngine один раз вместо двойного RuleEngine.Build.
        var raw = LoadLayeredRaw(settings.RulesPath, userPath ?? UserRulesFile.DefaultPath, mode ?? settings.Mode);

        var hiding = settings.HideVpnFromRussianApps ? VpnHiding.Rules() : [];

        // Устаревший список исключений программ из настроек (TunnelBypassPrograms):
        // обычные установки мигрируют его в MatchKind.Process (ProgramRoutesMigration),
        // но при записи через API модов или старом конфиге правило действует и в «Десинке»
        // (через winws2 --applist), и в «Гибриде» / «Туннеле». В ProxyStrict не применяется.
        var bypassPrograms = raw.Operating is OperatingMode.DesyncOnly or OperatingMode.Selective or OperatingMode.ProxyAll
            && settings.TunnelBypassPrograms.Count > 0
                ? TunnelBypassPrograms.Rules(settings.TunnelBypassPrograms)
                : [];

        // Правила включённых модов (mods\<id>\rules.yaml): ниже выбора человека,
        // но выше базовых правил. Пользовательское «mode: off» подавляет и их.
        var (rawModRules, modCapture) = modSources.Count > 0 ? LoadModRules(modSources) : ([], []);
        var modRules = raw.Silenced is null
            ? rawModRules
            : rawModRules.Where(r => !raw.Silenced.Contains(RuleKey(r))).ToList();

        var allRules = new List<RoutingRule>(raw.Own.Count + bypassPrograms.Count + hiding.Count + modRules.Count + raw.BaseKept.Count + 8);
        allRules.AddRange(raw.Own);
        allRules.AddRange(bypassPrograms);
        allRules.AddRange(hiding);
        allRules.AddRange(modRules);
        allRules.AddRange(raw.BaseKept);
        allRules.AddRange(RuZones.Rules());

        // Российские зоны — всегда, нижним слоем (RuZones, владелец 15.10):
        // решают, только если ничто выше не решило.
        var capture = modCapture.Count == 0
            ? raw.Capture
            : raw.Capture.Concat(modCapture).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return RuleEngine.Build(allRules, raw.DefaultMode, raw.DefaultServer, raw.Operating)
            .WithCapture(capture);
    }

    /// <summary>
    /// Читает правила и capture из файлов <c>rules.yaml</c> активных модов;
    /// относительные пути к спискам разрешаются внутри папки мода, если файл там есть.
    /// </summary>
    public static (IReadOnlyList<RoutingRule> Rules, IReadOnlyList<string> Capture) LoadModRules(
        IReadOnlyList<ModRulesSource> sources)
    {
        if (sources.Count == 0)
            return ([], []);

        var rules = new List<RoutingRule>();
        var capture = new List<string>();

        foreach (var source in sources)
        {
            try
            {
                var modRoot = Path.GetFullPath(source.ModDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                var parsed = ParseFile(ReadFileWithRetry(source.RulesPath));

                foreach (var rule in parsed.Rules)
                {
                    if (!rule.Enabled || rule.Off)
                        continue;

                    var value = rule.Value;

                    if (rule.Match is MatchKind.HostList or MatchKind.IpSet && !Path.IsPathRooted(value))
                    {
                        var inMod = Path.GetFullPath(Path.Combine(source.ModDirectory, value));
                        if (inMod.StartsWith(modRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(inMod))
                            value = inMod;
                    }

                    rules.Add(new RoutingRule
                    {
                        Match = rule.Match,
                        Value = value,
                        Mode = rule.Mode,
                        Server = rule.Server,
                        Recipe = rule.Recipe,
                        UdpRecipe = rule.UdpRecipe,
                        Dns = rule.Dns,
                        Special = rule.Special,
                        Pin = rule.Pin,
                        PinHosts = rule.PinHosts,
                        Enabled = true,
                        Source = RuleSource.Base,
                    });
                }

                foreach (var cap in parsed.Capture)
                {
                    if (!Path.IsPathRooted(cap))
                    {
                        var inMod = Path.GetFullPath(Path.Combine(source.ModDirectory, cap));
                        capture.Add(inMod.StartsWith(modRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(inMod) ? inMod : cap);
                    }
                    else
                    {
                        capture.Add(cap);
                    }
                }
            }
            catch (Exception)
            {
                // Битый rules.yaml одного мода не должен ломать правила всей программы.
            }
        }

        return (rules, capture);
    }

    /// <summary>Куда идёт то, что не покрыто ни одним правилом.</summary>
    private static RoutingMode DefaultFor(OperatingMode mode) => mode switch
    {
        OperatingMode.ProxyAll or OperatingMode.ProxyStrict => RoutingMode.Proxy,
        OperatingMode.Selective or OperatingMode.DesyncOnly => RoutingMode.Desync,
        _ => RoutingMode.Direct,
    };

    /// <summary>
    /// Разбирает правила из файла, не отбрасывая выключенные.
    /// </summary>
    /// <remarks>
    /// Нужен редактору пользовательского слоя: движок выключенные правила
    /// отбрасывает, и файл-модель, читая через него, теряла бы их при
    /// первом же сохранении.
    /// </remarks>
    public static IReadOnlyList<RoutingRule> LoadRawRules(string path)
    {
        if (!File.Exists(path))
            return Array.Empty<RoutingRule>();

        return ParseRules(ReadFileWithRetry(path));
    }

    private static string ReadFileWithRetry(string path)
    {
        try
        {
            return AtomicFile.ReadAllTextWithRetry(path, attempts: 5, delayMs: 40);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RuleConfigurationException($"Не удалось прочитать {path}: {ex.Message}", ex);
        }
    }

    // YamlDotNet кэширует методы состояния в обычном Dictionary внутри DefaultObjectFactory,
    // поэтому один IDeserializer нельзя делить между потоками — держим свой экземпляр на поток.
    private static readonly ThreadLocal<IDeserializer> YamlDeserializer = new(() => new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build());

    private static IReadOnlyList<RoutingRule> ParseRules(string yaml) => ParseFile(yaml).Rules;

    public static RuleEngine Load(string yaml)
    {
        var parsed = ParseFile(yaml);

        var engine = RuleEngine.Build(
            parsed.Rules,
            parsed.DefaultMode,
            parsed.DefaultServer,
            parsed.Operating);

        return parsed.Capture.Count > 0 ? engine.WithCapture(parsed.Capture) : engine;
    }

    private readonly record struct ParsedFile(
        IReadOnlyList<RoutingRule> Rules,
        RoutingMode DefaultMode,
        string? DefaultServer,
        OperatingMode Operating,
        IReadOnlyList<string> Capture);

    private static ParsedFile ParseFile(string yaml)
    {
        RuleFileDto? dto;
        try
        {
            dto = YamlDeserializer.Value!.Deserialize<RuleFileDto>(yaml);
        }
        catch (Exception ex) when (ex is not RuleConfigurationException)
        {
            throw new RuleConfigurationException($"YAML не разбирается: {ex.Message}", ex);
        }

        if (dto is null)
            throw new RuleConfigurationException("Конфиг пуст.");

        var rules = new List<RoutingRule>();
        var rawRules = dto.Rules ?? new List<RuleDto>();

        for (int i = 0; i < rawRules.Count; i++)
        {
            var raw = rawRules[i];

            if (raw is null)
                throw new RuleConfigurationException($"Правило #{i}: пустая запись правила.");

            if (string.IsNullOrWhiteSpace(raw.Value))
                throw new RuleConfigurationException($"Правило #{i}: не задано поле 'value'.");

            var match = ParseMatchKind(raw.Match, i);
            bool off = IsOff(raw.Mode);

            rules.Add(new RoutingRule
            {
                Match = match,
                Value = match is MatchKind.HostList or MatchKind.IpSet
                    ? Relocate(raw.Value.Trim())
                    : match == MatchKind.Domain
                        ? DomainInput.ToAsciiPattern(raw.Value.Trim()) ?? raw.Value.Trim()
                        : raw.Value.Trim(),

                // У выключенной части режима нет: в движок она не идёт.
                Mode = off ? RoutingMode.Direct : ParseMode(raw.Mode, $"правило #{i}"),
                Off = off,
                Server = string.IsNullOrWhiteSpace(raw.Server) ? null : raw.Server.Trim(),
                Recipe = string.IsNullOrWhiteSpace(raw.Recipe) ? null : raw.Recipe.Trim(),
                UdpRecipe = string.IsNullOrWhiteSpace(raw.UdpRecipe) ? null : raw.UdpRecipe.Trim(),
                Dns = DnsProfiles.IsResetToken(raw.Dns) ? null : DnsProfiles.NormalizeId(raw.Dns),
                Enabled = raw.Enabled ?? true,
                Ordinal = i,
                Special = off ? RouteSpecial.None : RouteSpecials.Parse(raw.Special),
                Pin = string.IsNullOrWhiteSpace(raw.Pin) ? null : raw.Pin.Trim(),
                PinHosts = PinHostsOf(raw.PinHosts),
            });
        }

        var operating = ParseOperatingMode(dto.Mode);

        // Если default не задан явно, он вытекает из глобального режима: в
        // selective «всё остальное» — это десинк, а не прямой проход. Иначе
        // пользователю пришлось бы дублировать выбор режима в двух местах.
        var defaultMode = dto.Default?.Mode is { } explicitMode
            ? ParseMode(explicitMode, "секция 'default'")
            : operating switch
            {
                OperatingMode.ProxyAll or OperatingMode.ProxyStrict => RoutingMode.Proxy,
                OperatingMode.Selective or OperatingMode.DesyncOnly => RoutingMode.Desync,
                _ => RoutingMode.Direct,
            };

        var defaultServer = string.IsNullOrWhiteSpace(dto.Default?.Server) ? null : dto.Default!.Server!.Trim();

        var capture = (dto.Capture ?? [])
            .Where(entry => !string.IsNullOrWhiteSpace(entry))
            .Select(entry => Relocate(entry.Trim()))
            .ToList();

        return new ParsedFile(rules, defaultMode, defaultServer, operating, capture);
    }

    /// <summary>
    /// Куда переехали списки, которые мы теперь ведём сами.
    /// </summary>
    /// <remarks>
    /// Строится из <see cref="Services.ServiceCatalog"/>, а не выписывается
    /// рядом: список переехавших должен совпадать с тем, что каталог
    /// действительно объявляет своим, иначе две таблицы разойдутся при первом
    /// же добавлении сервиса — и разойдутся молча.
    /// </remarks>
    private static readonly Dictionary<string, string> Moved =
        Services.ServiceCatalog.All
            .SelectMany(service => service.Parts)
            .Select(part => part.List)

            // Российские сети сервисом не выражаются — их незачем «направлять»,
            // они и так идут напрямую, — а переехать должны наравне с прочими:
            // правило на пропавший файл увело бы весь российский трафик
            // в туннель, и это самая дорогая из здешних молчаливых поломок.
            .Append("config/lists/ipset-ru.txt")
            .Where(path => path.StartsWith("config/lists/", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                path => "lists/" + Path.GetFileName(path),
                path => path,
                StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Переписывает ссылку на список Zapret в нашу, если такой список у нас есть.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Нужно ради уже написанных правил. Файл <c>rules.user.yaml</c> переживает
    /// обновление намеренно — в нём работа человека, — и записи вида
    /// <c>lists/whatsapp.txt</c> остались бы в нём навсегда. Работать они
    /// продолжали бы (списки Zapret едут в архиве), но каталог сравнивает
    /// значение правила со своим путём, и в меню часть числилась бы
    /// ненаправленной при живом правиле.
    /// </para>
    /// <para>
    /// Переписывается только то, что у нас действительно есть. Ссылку на чужой
    /// список, которого мы не ведём — <c>lists/refilter-domains_all.txt</c>,
    /// скажем, — трогать нельзя: она указывает ровно туда, куда написана,
    /// и подмена превратила бы её в ссылку в никуда.
    /// </para>
    /// </remarks>
    private static string Relocate(string value) =>
        Moved.TryGetValue(value.Replace('\\', '/'), out var ours) ? ours : value;

    private static OperatingMode ParseOperatingMode(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "off" or "disabled" => OperatingMode.Off,
            "selective" => OperatingMode.Selective,
            "desync" or "desync_only" => OperatingMode.DesyncOnly,
            "proxy" or "proxy_all" or "vpn" => OperatingMode.ProxyAll,
            "proxy_strict" or "vpn_only" => OperatingMode.ProxyStrict,
            "" => OperatingMode.Selective,
            var other => throw new RuleConfigurationException(
                $"Неизвестный режим работы '{other}'. Допустимы: off, selective, " +
                "desync, proxy, proxy_strict."),
        };

    private static MatchKind ParseMatchKind(string? value, int index) =>
        (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "process" => MatchKind.Process,
            "domain" => MatchKind.Domain,
            "ip" or "cidr" => MatchKind.Ip,
            "ipset" or "iplist" => MatchKind.IpSet,
            "hostlist" or "domainlist" => MatchKind.HostList,
            "" => throw new RuleConfigurationException($"Правило #{index}: не задано поле 'match'."),
            var other => throw new RuleConfigurationException(
                $"Правило #{index}: неизвестный тип совпадения '{other}'. " +
                "Допустимы: process, domain, ip, ipset, hostlist."),
        };

    /// <summary>Записана ли часть выключенной (<see cref="RoutingRule.Off"/>).</summary>
    private static bool IsOff(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant() is "off" or "выключено";

    private static RoutingMode ParseMode(string? value, string context) =>
        (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "direct" => RoutingMode.Direct,
            "proxy" => RoutingMode.Proxy,
            "desync" or "zapret" => RoutingMode.Desync,
            "" => throw new RuleConfigurationException($"{context}: не задано поле 'mode'."),
            var other => throw new RuleConfigurationException(
                $"{context}: неизвестный режим '{other}'. Допустимы: direct, proxy, desync, off."),
        };

    private sealed class RuleFileDto
    {
        /// <summary>Глобальный режим работы: off | selective | proxy.</summary>
        public string? Mode { get; set; }

        public List<RuleDto>? Rules { get; set; }
        public DefaultDto? Default { get; set; }

        /// <summary>Что дополнительно заводить в туннель: CIDR или пути к спискам.</summary>
        public List<string>? Capture { get; set; }
    }

    private sealed class RuleDto
    {
        public string? Match { get; set; }
        public string? Value { get; set; }
        public string? Mode { get; set; }
        public string? Server { get; set; }

        /// <summary>Чем чинить имя при <c>mode: desync</c>.</summary>
        public string? Recipe { get; set; }

        /// <summary>UDP- или игровой рецепт для правила программы при <c>mode: desync</c>.</summary>
        public string? UdpRecipe { get; set; }

        /// <summary>Точечный DNS для маршрута (<c>direct</c>, <c>tunnel</c>, <c>router</c> или профиль).</summary>
        public string? Dns { get; set; }

        /// <summary>Выключенное правило хранится, но не применяется.</summary>
        public bool? Enabled { get; set; }

        /// <summary>Особый маршрут (<see cref="RouteSpecial"/>): service-pin, relay-pin, tg-proxy.</summary>
        public string? Special { get; set; }

        public string? Pin { get; set; }

        /// <summary>Имя — адреса, прибитые ради маршрута.</summary>
        public Dictionary<string, List<string>>? PinHosts { get; set; }
    }

    /// <summary>Имена и адреса пина: имена в нижнем регистре, пустые и повторы — прочь.</summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<string>> PinHostsOf(Dictionary<string, List<string>>? raw)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, addresses) in raw ?? [])
        {
            var host = name?.Trim().TrimEnd('.').ToLowerInvariant();
            var list = (addresses ?? []).Select(a => a?.Trim() ?? string.Empty).Where(a => a.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            if (!string.IsNullOrEmpty(host) && list.Count > 0)
                result[host] = list;
        }

        return result;
    }

    private sealed class DefaultDto
    {
        public string? Mode { get; set; }
        public string? Server { get; set; }
    }
}

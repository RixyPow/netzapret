using System.Text;

namespace NetZapret.Core.Rules;

/// <summary>
/// Пользовательский слой правил: читается и перезаписывается программой.
/// </summary>
/// <remarks>
/// <para>
/// Отдельный файл от базового набора намеренно. Базовый обновляется вместе
/// с программой, и правки человека в нём затирались бы; кроме того, он
/// написан руками, с комментариями и осмысленным порядком, а перезапись
/// из меню всё это уничтожает.
/// </para>
/// <para>
/// Этот файл, наоборот, целиком принадлежит программе: комментариев в нём
/// не держат, порядок задаётся кодом. Записи хранятся вместе с признаком
/// включённости, чтобы выбор можно было отключить, не потеряв.
/// </para>
/// </remarks>
public sealed class UserRulesFile
{
    private readonly List<UserRuleEntry> _entries;

    private UserRulesFile(string path, List<UserRuleEntry> entries)
    {
        Path = path;
        _entries = entries;
    }

    public string Path { get; }

    public IReadOnlyList<UserRuleEntry> Entries => _entries;

    public static string DefaultPath => System.IO.Path.Combine("config", "rules.user.yaml");

    /// <summary>
    /// Записывает свой домен — зоной «*.имя», «напрямую».
    /// </summary>
    /// <returns>Значение правила («*.example.com»); <c>null</c> — вписанное не похоже на имя сайта.</returns>
    /// <remarks>
    /// <para>
    /// Жило в «Маршрутах», в поле поиска. С 11.11 свой домен заводит и поле
    /// «Сайт не открывается?» на «Главной», и правило должно выходить одно
    /// и то же.
    /// </para>
    /// <para>
    /// Звёздочка ставится сама: имя означает зону, и <c>example.com</c> должен
    /// покрывать поддомены — иначе картинки с <c>cdn.example.com</c> пойдут мимо
    /// правила. По той же причине снимается «www.»: «*.www.example.com» не
    /// покрыло бы сам сайт. «Напрямую», а не выбранное заранее (владелец, 23.09):
    /// режим, рецепт и пин правятся в строке части — там же, где у всех.
    /// </para>
    /// </remarks>
    public static string? AddOwnDomain(string? text, string? path = null, bool prepend = false)
    {
        if (DomainInput.Normalize(text) is not { } name)
            return null;

        if (name.StartsWith("www.", StringComparison.Ordinal) && name.IndexOf('.', 4) > 0)
            name = name[4..];

        var value = "*." + name;
        var file = Load(path);

        file.Set(MatchKind.Domain, value, RoutingMode.Direct, recipe: null, prepend: prepend);
        file.Save();

        return value;
    }

    /// <summary>Пустой набор правил в памяти без чтения диска (до фоновой загрузки).</summary>
    public static UserRulesFile Empty(string? path = null) => new(path ?? DefaultPath, []);

    public static UserRulesFile Load(string? path = null)
    {
        var target = path ?? DefaultPath;

        if (!File.Exists(target))
            return new UserRulesFile(target, []);

        try
        {
            // Через LoadRawRules, а не через движок: тот отбрасывает выключенные
            // правила, и они пропали бы при первом же сохранении.
            var entries = RuleSetLoader.LoadRawRules(target)
                .Select(r => new UserRuleEntry
                {
                    Match = r.Match,
                    Value = r.Value,
                    Mode = r.Mode,
                    Recipe = r.Recipe,
                    UdpRecipe = r.Mode == RoutingMode.Desync && r.Match is MatchKind.Process or MatchKind.IpSet ? r.UdpRecipe : null,
                    Server = r.Mode == RoutingMode.Proxy ? r.Server : null,
                    Dns = r.Dns,
                    Enabled = r.Enabled,
                    Off = r.Off,
                    Special = r.Special,
                    Pin = r.Pin,
                    PinHosts = r.PinHosts,
                })
                .ToList();

            return new UserRulesFile(target, entries);
        }
        catch (RuleConfigurationException ex) when (ex.InnerException is not (IOException or UnauthorizedAccessException))
        {
            // Испорченный файл не должен мешать работе, но и пропадать
            // не должен: следующее сохранение перезаписало бы его пустым,
            // и правки человека исчезли бы вместе с опечаткой, из-за которой
            // файл не разобрался. Отодвигаем в сторону — починить или
            // подсмотреть можно, работе не мешает.
            // Временная блокировка файла (IOException) — не порча YAML:
            // файл не трогаем, иначе при гонке двух процессов правила пропадали (02.12).
            SetAside(target);
            return new UserRulesFile(target, []);
        }
    }

    /// <summary>Расширение, под которым сохраняется неразобранный файл.</summary>
    public const string BrokenSuffix = ".broken";

    private static void SetAside(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;

            var broken = path + BrokenSuffix;

            // Затираем предыдущий сохранённый атомарно: две поломки подряд означают,
            // что чинят прямо сейчас, и интересна последняя.
            File.Move(path, broken, overwrite: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Добавляет или заменяет запись. Совпадением считается пара «тип + значение».
    /// </summary>
    /// <param name="recipe">
    /// Чем чинить имя при <see cref="RoutingMode.Desync"/>; <c>null</c> —
    /// решает пресет, как было до появления выбора.
    /// </param>
    /// <param name="before">
    /// Значение более широкого правила того же типа, раньше которого встаёт
    /// новая запись. Часть сервиса, лежащая внутри другого списка
    /// (<c>ServicePart.Within</c>), иначе встала бы после него и не сработала
    /// никогда: движок берёт первое совпавшее правило.
    /// </param>
    /// <param name="server">
    /// Куда в VPN при <see cref="RoutingMode.Proxy"/>: пул (<see cref="ServerPools.RuleServer"/>);
    /// <c>null</c> — пул по умолчанию.
    /// </param>
    /// <remarks>
    /// Пометку особого маршрута (<see cref="UserRuleEntry.Special"/>) запись
    /// сохраняет, пока режим остаётся тем, каким особый маршрут работает: смена
    /// рецепта у пина сервиса пин не снимает. Другой режим — другой путь,
    /// и пометка уходит.
    /// </remarks>
    public void Set(MatchKind match, string value, RoutingMode mode, string? recipe = null, string? before = null,
        string? server = null, string? udpRecipe = null, string? dns = null, bool clearDns = false, bool prepend = false)
    {
        var was = _entries.FirstOrDefault(e => e.Match == match && e.Matches(value.Trim()));
        bool keep = was is { Off: false } && was.Special != RouteSpecial.None && RouteSpecials.ModeOf(was.Special) == mode;

        // Если caller не передаёт dns (SiteFixer, перекладка, старые вызовы),
        // прежний выбор DNS для доменного правила сохраняется; явный сброс —
        // clearDns: true либо любой токен сброса (DnsProfiles.IsResetToken: "", default, none и т.д.).
        // Для process/ip/ipset dns не действует.
        string? nextDns = ResolveNextDns(match, dns, clearDns, was);

        Put(new UserRuleEntry
        {
            Match = match,
            Value = value.Trim(),
            Mode = mode,

            // Рецепт хранится только у десинка: у прочих режимов ему нечего
            // означать, а оставленный при смене режима он всплыл бы потом
            // необъяснимой строкой в файле. Пул — так же, только у VPN.
            // UDP-рецепт — у программы и у списка адресов в режиме десинка.
            Recipe = mode == RoutingMode.Desync ? recipe : null,
            UdpRecipe = mode == RoutingMode.Desync && match is MatchKind.Process or MatchKind.IpSet && !string.IsNullOrWhiteSpace(udpRecipe)
                ? udpRecipe.Trim()
                : null,
            Server = mode == RoutingMode.Proxy && !string.IsNullOrWhiteSpace(server) ? server.Trim() : null,
            Dns = nextDns,
            Enabled = true,
            Special = keep ? was!.Special : RouteSpecial.None,
            Pin = keep ? was!.Pin : null,
            PinHosts = keep ? was!.PinHosts : UserRuleEntry.NoHosts,
        }, before, prepend);
    }

    /// <summary>
    /// Записывает особый маршрут: режим — тот, каким он работает, и что ради него поставлено.
    /// </summary>
    /// <param name="recipe">Рецепт десинка — у пина сервиса и прокси Telegram; <c>null</c> — пресет.</param>
    /// <param name="pin">Чей пин: решение из pin-solutions.yaml или источник адреса.</param>
    /// <param name="hosts">Имена и адреса, прибитые ради маршрута; у пина сервиса не нужны.</param>
    public void SetSpecial(MatchKind match, string value, RouteSpecial special, string? recipe = null, string? pin = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? hosts = null, string? before = null,
        string? dns = null, bool clearDns = false, bool prepend = false)
    {
        if (special == RouteSpecial.None)
            throw new ArgumentException("Особый маршрут не задан.", nameof(special));

        var was = _entries.FirstOrDefault(e => e.Match == match && e.Matches(value.Trim()));
        var mode = RouteSpecials.ModeOf(special);
        string? nextDns = ResolveNextDns(match, dns, clearDns, was);

        Put(new UserRuleEntry
        {
            Match = match,
            Value = value.Trim(),
            Mode = mode,
            Recipe = mode == RoutingMode.Desync ? recipe : null,
            Dns = nextDns,
            Enabled = true,
            Special = special,
            Pin = string.IsNullOrWhiteSpace(pin) ? null : pin.Trim(),
            PinHosts = hosts is null
                ? UserRuleEntry.NoHosts
                : hosts.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase),
        }, before, prepend);
    }

    private static string? ResolveNextDns(MatchKind match, string? dns, bool clearDns, UserRuleEntry? was)
    {
        if (match is not (MatchKind.Domain or MatchKind.HostList))
            return null;

        if (dns is not null)
            return DnsProfiles.IsResetToken(dns) ? null : DnsProfiles.NormalizeId(dns);

        if (clearDns)
            return null;

        return was is { Off: false } ? was.Dns : null;
    }

    /// <summary>
    /// Меняет адреса пина в записях, которые его держат, — за автозаменой пинов.
    /// </summary>
    /// <returns>Сколько записей изменилось.</returns>
    /// <remarks>
    /// Автозамена (<c>PinRefresh</c>) переводит имя на новый адрес посредника
    /// раз в 6 часов. Без этого запись в файле врала бы об адресе с первой же
    /// замены — а по ней читают отчёт и ставят пины чужой машины.
    /// </remarks>
    public int Repin(
        IReadOnlyDictionary<string, IReadOnlyList<string>> moved,
        IReadOnlyDictionary<string, string>? via = null)
    {
        int changed = 0;

        for (int i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];

            if (entry.Special != RouteSpecial.RelayPin)
                continue;

            bool hostsChanged = entry.PinHosts.Any(p => moved.TryGetValue(p.Key, out var now) && now.Count > 0
                && !now.SequenceEqual(p.Value, StringComparer.OrdinalIgnoreCase));

            // Если автозамена перевела пины на другого посредника, обновляем и entry.Pin,
            // чтобы при экспорте/перезаписи hosts запись не возвращала старый мёртвый ключ.
            string? nextPin = entry.Pin;
            if (via is not null && entry.PinHosts.Count > 0)
            {
                var movedKeys = entry.PinHosts.Keys
                    .Where(k => via.TryGetValue(k, out var key) && !string.IsNullOrWhiteSpace(key))
                    .Select(k => via[k])
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (movedKeys.Count == 1)
                    nextPin = movedKeys[0];
            }

            bool pinChanged = !string.Equals(nextPin, entry.Pin, StringComparison.OrdinalIgnoreCase);

            if (!hostsChanged && !pinChanged)
                continue;

            var hosts = entry.PinHosts.ToDictionary(
                p => p.Key,
                p => moved.TryGetValue(p.Key, out var now) && now.Count > 0 ? now : p.Value,
                StringComparer.OrdinalIgnoreCase);

            _entries[i] = entry with { PinHosts = hosts, Pin = nextPin };
            changed++;
        }

        return changed;
    }

    /// <summary>
    /// Переписывает адреса пинов в файле маршрутов за автозаменой; не прочиталось — молча.
    /// </summary>
    /// <returns>Сколько записей изменилось.</returns>
    public static int RepinSaved(
        IReadOnlyDictionary<string, IReadOnlyList<string>> moved,
        string? path = null,
        IReadOnlyDictionary<string, string>? via = null)
    {
        try
        {
            var file = Load(path);
            int changed = file.Repin(moved, via);

            if (changed > 0)
                file.Save();

            return changed;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Выключает часть: не действует ни своё правило, ни базовое на тот же список.
    /// </summary>
    /// <remarks>См. <see cref="RoutingRule.Off"/>. Место в файле — как у <see cref="Set"/>.</remarks>
    public void SetOff(MatchKind match, string value, string? before = null, bool prepend = false) =>
        Put(new UserRuleEntry
        {
            Match = match,
            Value = value.Trim(),
            Mode = RoutingMode.Direct,
            Enabled = true,
            Off = true,
        }, before, prepend);

    private void Put(UserRuleEntry entry, string? before, bool prepend = false)
    {
        int index = _entries.FindIndex(e => e.Match == entry.Match && e.Matches(entry.Value));

        if (index >= 0)
        {
            // Правка уже существующего правила сохраняет его место в порядке вычисления.
            _entries[index] = entry;
            return;
        }

        if (prepend)
        {
            _entries.Insert(0, entry);
            return;
        }

        int wider = before is null ? -1 : _entries.FindIndex(e => e.Match == entry.Match && e.Matches(before.Trim()));

        if (wider >= 0)
            _entries.Insert(wider, entry);
        else
            _entries.Add(entry);
    }

    public bool Remove(MatchKind match, string value)
    {
        int index = _entries.FindIndex(e => e.Match == match && e.Matches(value.Trim()));

        if (index < 0)
            return false;

        _entries.RemoveAt(index);
        return true;
    }

    /// <summary>
    /// Удаляет запись по номеру в списке.
    /// </summary>
    /// <remarks>
    /// Отдельно от <see cref="Remove(MatchKind, string)"/>: тот ищет по паре
    /// «тип и значение», а редактор показывает нумерованный список, и
    /// восстанавливать по номеру пару ради поиска — лишний шаг, на котором
    /// можно ошибиться.
    /// </remarks>
    public UserRuleEntry? RemoveAt(int index)
    {
        if (index < 0 || index >= _entries.Count)
            return null;

        var removed = _entries[index];
        _entries.RemoveAt(index);
        return removed;
    }

    /// <summary>
    /// Переставляет запись: вынимает с места <paramref name="from"/>
    /// и ставит на место <paramref name="to"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Для перетаскивания в «Порядке вычисления» (владелец, 26.09). Внутри
    /// своей группы движок проверяет правила в порядке файла, и прежде
    /// поменять его можно было только руками — а файл ведёт программа.
    /// </para>
    /// <para>
    /// Порядок переживает дальнейшие правки: <see cref="Set"/> заменяет
    /// запись на её же месте, а новая встаёт в конец.
    /// </para>
    /// </remarks>
    public bool Move(int from, int to)
    {
        if (from < 0 || from >= _entries.Count || to < 0 || to >= _entries.Count)
            return false;

        if (from == to)
            return true;

        var entry = _entries[from];
        _entries.RemoveAt(from);
        _entries.Insert(to, entry);
        return true;
    }

    /// <summary>Заменяет запись на её же месте.</summary>
    public void ReplaceAt(int index, UserRuleEntry entry) => _entries[index] = entry;

    /// <summary>Заменяет все записи чужими — загрузка маршрутов из файла (<see cref="RulesShare"/>).</summary>
    public void ReplaceAll(IEnumerable<UserRuleEntry> entries)
    {
        _entries.Clear();
        _entries.AddRange(entries);
    }

    public bool Toggle(int index)
    {
        if (index < 0 || index >= _entries.Count)
            return false;

        _entries[index] = _entries[index] with { Enabled = !_entries[index].Enabled };
        return true;
    }

    public void Save()
    {
        var directory = System.IO.Path.GetDirectoryName(Path);

        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var builder = new StringBuilder();

        builder.AppendLine("# Ваши маршруты.");
        builder.AppendLine("#");
        builder.AppendLine("# Файл ведёт программа: правьте его на вкладке «Маршруты».");
        builder.AppendLine("# Комментарии, добавленные вручную, при следующей записи пропадут.");
        builder.AppendLine("#");
        builder.AppendLine("# Эти правила проверяются раньше базовых из rules.yaml, поэтому");
        builder.AppendLine("# ваш выбор перекрывает заводскую настройку. Выключенная запись");
        builder.AppendLine("# (enabled: false) сохраняется, но не применяется — действует");
        builder.AppendLine("# заводская. mode: off выключает часть целиком: не действует");
        builder.AppendLine("# ни эта запись, ни заводское правило на тот же список.");
        builder.AppendLine("#");
        builder.AppendLine("# special — особый маршрут: service-pin (пин на адреса самого сервиса,");
        builder.AppendLine("# с десинком), relay-pin (пин на посредника, напрямую), tg-proxy");
        builder.AppendLine("# (Telegram через свой прокси). pin — чей пин, pin_hosts — какие имена");
        builder.AppendLine("# к каким адресам прибиты в hosts. Сами пины стоят в hosts; загрузка");
        builder.AppendLine("# этого файла на другой машине ставит их по этим строкам.");
        builder.AppendLine();

        if (_entries.Count == 0)
        {
            builder.AppendLine("rules: []");
        }
        else
        {
            builder.AppendLine("rules:");

            foreach (var entry in _entries)
            {
                builder.AppendLine($"  - match: {Describe(entry.Match)}");
                builder.AppendLine($"    value: {Quote(entry.Value)}");
                builder.AppendLine($"    mode: {(entry.Off ? "off" : Describe(entry.Mode))}");

                if (!entry.Off && entry.Mode == RoutingMode.Proxy && !string.IsNullOrWhiteSpace(entry.Server))
                    builder.AppendLine($"    server: {Quote(entry.Server)}");

                if (!string.IsNullOrWhiteSpace(entry.Recipe))
                    builder.AppendLine($"    recipe: {Quote(entry.Recipe)}");

                if (!entry.Off && entry.Mode == RoutingMode.Desync && entry.Match is MatchKind.Process or MatchKind.IpSet
                    && !string.IsNullOrWhiteSpace(entry.UdpRecipe))
                {
                    builder.AppendLine($"    udp_recipe: {Quote(entry.UdpRecipe)}");
                }

                if (!entry.Off && !string.IsNullOrWhiteSpace(entry.Dns))
                    builder.AppendLine($"    dns: {Quote(entry.Dns)}");

                if (!entry.Off && RouteSpecials.Word(entry.Special) is { } special)
                {
                    builder.AppendLine($"    special: {special}");

                    if (!string.IsNullOrWhiteSpace(entry.Pin))
                        builder.AppendLine($"    pin: {Quote(entry.Pin)}");

                    if (entry.PinHosts.Count > 0)
                    {
                        builder.AppendLine("    pin_hosts:");

                        foreach (var (host, addresses) in entry.PinHosts.OrderBy(p => p.Key, StringComparer.Ordinal))
                            builder.AppendLine($"      {Quote(host)}: [{string.Join(", ", addresses.Select(Quote))}]");
                    }
                }

                if (!entry.Enabled)
                    builder.AppendLine("    enabled: false");
            }
        }

        // Атомарная запись через уникальный временный файл: прямая перезапись
        // обнуляла файл, и параллельное чтение могло счесть его испорченным (02.12).
        AtomicFile.WriteAllText(Path, builder.ToString());
    }

    private static string Describe(MatchKind match) => match switch
    {
        MatchKind.Process => "process",
        MatchKind.Domain => "domain",
        MatchKind.IpSet => "ipset",
        MatchKind.HostList => "hostlist",
        _ => "ip",
    };

    /// <summary>Строка YAML в двойных кавычках — с экранированием и косой черты.</summary>
    /// <remarks>
    /// Прежде экранировалась одна кавычка. Путь программы вида
    /// <c>C:\Program Files\App\app.exe</c> YAML читает как управляющие
    /// последовательности <c>\P</c>, <c>\A</c> — и отвергает файл целиком:
    /// одно правило по программе стоило бы всех своих маршрутов. Нашлось
    /// 23.09 на тесте, где список лёг путём Windows.
    /// </remarks>
    private static string Quote(string value)
    {
        var sb = new StringBuilder(value.Length + 2).Append('"');

        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append(@"\r"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\t': sb.Append(@"\t"); break;
                case '\0': sb.Append(@"\0"); break;
                default:
                    // Прочие управляющие знаки C0 (0x01..0x1F) и 0x7F запрещены в сыром виде в YAML:
                    // экранируем их, чтобы запись правила не превратила файл в .broken при следующем чтении.
                    if (c < 0x20 || c == 0x7F)
                        sb.Append($"\\x{(int)c:x2}");
                    else
                        sb.Append(c);
                    break;
            }
        }

        return sb.Append('"').ToString();
    }

    private static string Describe(RoutingMode mode) => mode switch
    {
        RoutingMode.Proxy => "proxy",
        RoutingMode.Desync => "desync",
        _ => "direct",
    };
}

public sealed record UserRuleEntry
{
    public required MatchKind Match { get; init; }

    public required string Value { get; init; }

    public required RoutingMode Mode { get; init; }

    /// <summary>Чем чинить имя; <c>null</c> — решает пресет.</summary>
    public string? Recipe { get; init; }

    /// <summary>UDP- или игровой рецепт программы (<see cref="MatchKind.Process"/>); <c>null</c> — по пресету.</summary>
    public string? UdpRecipe { get; init; }

    /// <summary>
    /// Куда в VPN: пул (<see cref="ServerPools.RuleServer"/>) или тег сервера;
    /// <c>null</c> — пул по умолчанию.
    /// </summary>
    /// <remarks>
    /// Поле правила было и прежде (<see cref="RoutingRule.Server"/>), но файл
    /// своих маршрутов его не хранил: до пулов выбрать сервер маршруту было
    /// негде, и при первой же записи файла оно пропало бы.
    /// </remarks>
    public string? Server { get; init; }

    /// <summary>
    /// Переопределение DNS для маршрута (<c>direct</c>, <c>tunnel</c>, <c>router</c> или имя
    /// профиля из <see cref="AppSettings.DnsProfiles"/>); <c>null</c> — по режиму DNS.
    /// </summary>
    public string? Dns { get; init; }

    public bool Enabled { get; init; } = true;

    /// <summary>Часть выключена целиком (<see cref="RoutingRule.Off"/>); <see cref="Mode"/> тогда не значит ничего.</summary>
    public bool Off { get; init; }

    /// <summary>Особый маршрут (<see cref="RouteSpecial"/>); <see cref="Mode"/> — режим, которым он работает.</summary>
    public RouteSpecial Special { get; init; }

    /// <summary>Чей пин: решение из pin-solutions.yaml или источник адреса.</summary>
    public string? Pin { get; init; }

    /// <summary>Имена и адреса, прибитые ради маршрута.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> PinHosts { get; init; } = NoHosts;

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> NoHosts { get; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    public bool Matches(string value) =>
        Match is MatchKind.HostList or MatchKind.IpSet
            ? string.Equals(
                Value.Trim().Replace('\\', '/'),
                value.Trim().Replace('\\', '/'),
                StringComparison.OrdinalIgnoreCase)
            : string.Equals(Value, value, StringComparison.OrdinalIgnoreCase);

    public string DescribeMode() => Off ? "выключено"
        : Special != RouteSpecial.None ? RouteSpecials.Describe(Special, Pin)
        : Mode switch
    {
        RoutingMode.Proxy => "VPN",
        RoutingMode.Desync => "десинк",
        _ => "напрямую",
    };

}

using System.Net;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;

namespace NetZapret.Zapret;

/// <summary>
/// Куда сейчас идёт часть сервиса и как это изменить.
/// </summary>
/// <remarks>
/// <para>
/// Сервис — способ показа и редактирования, а не новая сущность. Выбор
/// «голос Discord через VPN» разворачивается в обычное правило
/// <c>match: hostlist, value: lists/discord-media.txt</c> в пользовательском
/// слое. Второго формата, который пришлось бы согласовывать с первым,
/// не появляется.
/// </para>
/// <para>
/// Нынешний режим не хранится, а вычисляется: берётся домен из списка
/// и прогоняется через тот же движок правил, что решает судьбу настоящих
/// соединений. Поэтому список не врёт даже тогда, когда правило написано
/// руками или пришло из базового набора.
/// </para>
/// </remarks>
public static class ServiceRouting
{
    /// <summary>Положение одной части сервиса.</summary>
    public sealed record PartStatus
    {
        public required ServicePart Part { get; init; }

        /// <summary>Куда пойдёт трафик этой части.</summary>
        public required RoutingMode Mode { get; init; }

        /// <summary>Доменов в списке; ноль означает, что список не нашёлся.</summary>
        public required int DomainCount { get; init; }

        /// <summary>Правило задано человеком, а не унаследовано.</summary>
        public required bool Explicit { get; init; }

        /// <summary>
        /// Часть выключена (<see cref="RoutingRule.Off"/>): <see cref="Mode"/> тогда —
        /// куда её имена уводят другие правила или умолчание.
        /// </summary>
        public bool Off { get; init; }

        /// <summary>Первый домен списка — чтобы было видно, о чём речь.</summary>
        public string? Example { get; init; }

        /// <summary>
        /// Состав части целиком: имена либо подсети.
        /// </summary>
        /// <remarks>
        /// Список уже прочитан здесь, и отдавать его наружу дешевле, чем
        /// читать второй раз. Нужен, чтобы ответить, какая секция пресета
        /// заберёт эти имена себе, — без этого показ говорит «десинк»,
        /// не уточняя, будет ли с именем сделано хоть что-нибудь.
        /// </remarks>
        public IReadOnlyList<string> Domains { get; init; } = [];

        /// <summary>
        /// Куда часть пойдёт, если снять своё правило на неё, — для «по умолчанию»
        /// в меню пути (владелец 13.10: «кнопку по умолчанию каждому маршруту»).
        /// </summary>
        /// <remarks>
        /// Считается тем же движком без своего правила на этот список: базовые
        /// правила, режим и прочие свои правила остаются, и ответ тот же, что
        /// покажет строка после сброса. Без своего правила — то же, что сейчас.
        /// </remarks>
        public RoutingMode DefaultMode { get; init; }

        /// <summary>Выключена ли часть по умолчанию (<see cref="ServicePart.DefaultOff"/>).</summary>
        public bool DefaultOff { get; init; }

        public string DescribeDefault() => DefaultOff ? "выключено" : DefaultMode switch
        {
            RoutingMode.Proxy => "VPN",
            RoutingMode.Desync => "десинк",
            _ => "напрямую",
        };

        public string DescribeMode() => Off ? "выключено" : Mode switch
        {
            RoutingMode.Proxy => "VPN",
            RoutingMode.Desync => "десинк",
            _ => "напрямую",
        };
    }

    /// <summary>
    /// Участвует ли часть каталога в общей проверке блокировок («Проверить всё»).
    /// </summary>
    /// <remarks>
    /// Части, выключенные по умолчанию (<see cref="ServicePart.DefaultOff"/>),
    /// в общую проверку попадают, только когда человек сам задал им активный
    /// путь (не <see cref="RoutingRule.Off"/>): иначе десятки необязательных игр
    /// и сервисов замедляют проверку и дают шум по сервисам, которыми человек
    /// не пользуется. В точечной проверке цели они по-прежнему доступны.
    /// </remarks>
    public static bool IsActiveForGlobalCheck(ServicePart part, UserRulesFile? userRules)
    {
        if (!part.DefaultOff)
            return true;

        if (userRules is null)
            return false;

        var kind = part.ByAddress ? MatchKind.IpSet : MatchKind.HostList;
        var own = userRules.Entries.FirstOrDefault(e =>
            e.Match == kind && e.Enabled && e.Matches(part.List));

        return own is { Off: false };
    }

    /// <summary>
    /// Определяет, куда сейчас идёт каждая часть сервиса.
    /// </summary>
    public static IReadOnlyList<PartStatus> Describe(
        ServiceDefinition service,
        RuleEngine engine,
        string? zapretRoot,
        UserRulesFile userRules)
    {
        var result = new List<PartStatus>();

        foreach (var part in service.Parts)
        {
            // Адресные части спрашиваются по адресу, доменные — по домену.
            // Спросить не тем способом значит получить ответ про другой
            // трафик: Telegram показывался идущим через десинк, потому что
            // его правило работает по подсетям, а спрашивали мы про домен.
            var entries = part.ByAddress
                ? AddressListReader.Expand([part.List], zapretRoot, out _)
                : HostListReader.Read(part.List, zapretRoot, out _);

            if (entries.Count == 0)
            {
                result.Add(new PartStatus
                {
                    Part = part,
                    Mode = RoutingMode.Direct,
                    DomainCount = 0,
                    Explicit = false,
                });

                continue;
            }

            var kind = part.ByAddress ? MatchKind.IpSet : MatchKind.HostList;

            var own = userRules.Entries.FirstOrDefault(e =>
                e.Match == kind && e.Enabled && e.Matches(part.List));

            // Путь части — по имени, которое не забрала узкая часть внутри неё
            // (ServicePart.Within): её правило проверяется раньше. 05.11 «Квесты
            // и API» (discord.com) ушли через VPN, и «Сайт и переписка», чьё
            // первое имя тоже discord.com, показывалась «через VPN» при своём
            // правиле «десинк» — владелец принял это за зависимость маршрутов.
            var probe = part.ByAddress ? entries[0] : OwnName(service, part, entries, zapretRoot);

            var mode = part.ByAddress ? AddressMode(probe, engine) : ModeFor(probe, engine);
            var plain = own is null ? engine : Without(engine, kind, part.List);
            var byDefault = own is null ? mode : part.ByAddress ? AddressMode(probe, plain) : ModeFor(probe, plain);

            // Список берёт секция пресета, а движок правил о нём не знает
            // (ServicePart.PresetDesync): без своего правила часть ведёт десинк —
            // там, где winws2 вообще работает.
            if (part.PresetDesync && engine.RuleSet.Operating is OperatingMode.Selective or OperatingMode.DesyncOnly)
            {
                byDefault = RoutingMode.Desync;

                if (own is null)
                    mode = RoutingMode.Desync;
            }

            result.Add(new PartStatus
            {
                Part = part,
                Mode = mode,
                DefaultMode = byDefault,
                DefaultOff = part.DefaultOff,
                DomainCount = entries.Count,
                Explicit = own is not null,

                // Своё «выключено» — либо ничего своего у части, выключенной
                // по умолчанию (ServicePart.DefaultOff).
                Off = own is { Off: true } || own is null && part.DefaultOff,
                Example = probe,
                Domains = entries,
            });
        }

        return result;
    }

    /// <summary>
    /// Первое имя списка, которого нет у узких частей этой же части; все забраны — первое.
    /// </summary>
    internal static string OwnName(
        ServiceDefinition service,
        ServicePart part,
        IReadOnlyList<string> entries,
        string? zapretRoot)
    {
        var narrow = service.Parts
            .Where(p => !p.ByAddress && p.Within is { } within
                && string.Equals(within, part.List, StringComparison.OrdinalIgnoreCase))
            .SelectMany(p => HostListReader.Read(p.List, zapretRoot, out _))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return narrow.Count == 0
            ? entries[0]
            : entries.FirstOrDefault(e => !narrow.Contains(e) && !narrow.Any(n => e.EndsWith("." + n, StringComparison.OrdinalIgnoreCase)))
                ?? entries[0];
    }

    /// <summary>Тот же движок без своего правила на этот список.</summary>
    /// <remarks>
    /// Правила уже скомпилированы, отсортированы и развёрнуты — создаём новый
    /// <see cref="RuleSet"/> напрямую без <see cref="RuleEngine.Build"/>, чтобы
    /// не перезаписывать <see cref="RoutingRule.Ordinal"/> у общих экземпляров правил.
    /// </remarks>
    private static RuleEngine Without(RuleEngine engine, MatchKind kind, string list) =>
        new(engine.RuleSet with
        {
            Rules = engine.RuleSet.Rules
                .Where(r => !(r.Source == RuleSource.User && r.Match == kind
                    && string.Equals(r.Value, list, StringComparison.OrdinalIgnoreCase)))
                .ToList(),
        });

    /// <summary>
    /// Куда движок отправит соединение на этот адрес.
    /// </summary>
    /// <remarks>
    /// Имя не подставляется по той же причине, по которой не подставляется
    /// адрес в <see cref="ModeFor"/>: выдуманное значение попадает в чужие
    /// правила и уводит ответ.
    /// </remarks>
    internal static RoutingMode AddressMode(string cidr, RuleEngine engine)
    {
        var text = cidr.Split('/')[0].Trim();

        if (!IPAddress.TryParse(text, out var address))
            return RoutingMode.Direct;

        return engine.Evaluate(new ConnectionEvent
        {
            Timestamp = DateTimeOffset.Now,
            Protocol = ProtocolKind.Tcp,
            RemoteAddress = address,
            RemotePort = 443,
            Hostname = null,
        }).Mode;
    }

    /// <summary>
    /// Куда движок отправит соединение к этому домену.
    /// </summary>
    /// <remarks>
    /// Через настоящий движок, а не поиском правила по совпадению строк:
    /// иначе показанное разошлось бы с действительным ровно в тех случаях,
    /// ради которых список и смотрят — при перекрытии правил.
    /// </remarks>
    private static RoutingMode ModeFor(string domain, RuleEngine engine)
    {
        var host = domain.StartsWith("*.", StringComparison.Ordinal) ? domain[2..] : domain;

        return engine.Evaluate(new ConnectionEvent
        {
            Timestamp = DateTimeOffset.Now,
            Protocol = ProtocolKind.Tcp,

            // Адрес не подставляется намеренно. Мы спрашиваем про домен,
            // адреса у него сейчас нет, и выдуманный не остаётся без
            // последствий: IPAddress.None — это 255.255.255.255, и он попадал
            // в список российских подсетей, отчего все сервисы показывались
            // как идущие напрямую. Верным оставался только RuTracker, и лишь
            // потому, что доменные правила проверяются раньше адресных.
            RemoteAddress = null,
            RemotePort = 443,
            Hostname = host,
        }).Mode;
    }

}

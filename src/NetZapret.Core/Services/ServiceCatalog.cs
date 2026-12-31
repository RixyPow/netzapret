using NetZapret.Core.Rules;

namespace NetZapret.Core.Services;

/// <summary>
/// Часть сервиса: то, что можно направить отдельно от остального.
/// </summary>
public sealed record ServicePart
{
    /// <summary>Что это по сути: «Голос», «Видео», «Текст и картинки».</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Наш список, задающий состав части.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ссылка на файл, а не выписанные домены или подсети: список можно
    /// поправить, не пересобирая программу.
    /// </para>
    /// <para>
    /// Все пути ведут в <c>config/lists/</c> — то есть в наши файлы, которые
    /// едут в архиве и обновляются вместе с программой. Прежде они вели
    /// в <c>lists/</c> установки Zapret, и это выходило боком дважды. Во-первых,
    /// правило молча переставало действовать, если установки нет: непрогруженный
    /// список не совпадает ни с чем, а в меню часть по-прежнему числилась
    /// направленной. Во-вторых, состав задавал не тот, кто отвечает за
    /// последствия: в <c>discord.txt</c> лежало два десятка чужих сайтов
    /// о Discord, в <c>roblox.txt</c> — зоны Akamai и Amazon целиком.
    /// </para>
    /// <para>
    /// Доменный (<c>config/lists/discord-media.txt</c>) либо адресный
    /// (<c>config/lists/ipset-telegram.txt</c>) — см. <see cref="ByAddress"/>.
    /// </para>
    /// </remarks>
    public required string List { get; init; }

    /// <summary>
    /// Часть задана подсетями, а не доменами.
    /// </summary>
    /// <remarks>
    /// Так устроен Telegram: у него в пресете вообще нет доменной секции —
    /// клиент ходит по адресам, не спрашивая DNS. Различать это обязательно,
    /// иначе показ врёт: спросив про домен там, где правило работает
    /// по адресу, мы получим ответ про совсем другой трафик. Именно так
    /// Telegram и показывался идущим через десинк, хотя шёл через VPN.
    /// </remarks>
    public bool ByAddress { get; init; }

    /// <summary>
    /// Имя, на котором проверять рецепты, если первая запись списка не годится.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Обычно проверять берут первую запись списка — она заведомо им покрыта,
    /// и её же видно в подписи «например …». Но запись — это зона, а фильтр
    /// стоит на имени, и одно с другим совпадает не всегда.
    /// </para>
    /// <para>
    /// Голос Discord ровно такой случай. Замер с одного адреса, меняя только
    /// SNI: <c>discord.media</c> отвечает за 133 мс, любой его поддомен молчит
    /// шесть секунд, а три контрольных несуществующих имени в чужих зонах
    /// отвечают за 55 мс. Фильтр стоит на суффиксе, и апекс из-под него
    /// выпадает — то есть единственная запись списка это единственное имя
    /// зоны, которое открывается само. Проверка на нём отвечала «рецепт
    /// не нужен» и не начиналась вовсе.
    /// </para>
    /// <para>
    /// Настоящее имя сюда не впишешь: голосовые серверы выдаются под звонок,
    /// и <c>frankfurt1234.discord.media</c> сегодня не разрешается ни у кого —
    /// DoH отвечает NOERROR без записей. Поэтому имя выдуманное, а проба
    /// не спрашивает DNS: соединяется с адресом зоны и шлёт это имя в SNI.
    /// Хостлист winws2 сопоставляет по зонам, так что профиль встанет тот же,
    /// что на настоящий голосовой сервер.
    /// </para>
    /// </remarks>
    public string? Probe { get; init; }

    /// <summary>
    /// Имя в <see cref="Probe"/> выдуманное и не имеет собственной DNS-записи (например,
    /// <c>probe.discord.media</c>): адрес берётся у ближайшей родительской зоны, а в SNI идёт <see cref="Probe"/>.
    /// </summary>
    public bool SyntheticProbe { get; init; }

    /// <summary>Пояснение, зачем эту часть трогать.</summary>
    public string? Note { get; init; }

    /// <summary>
    /// Пока человек не выбрал режим, часть показана «выключено».
    /// </summary>
    /// <remarks>
    /// Для частей, чей список шире самого сервиса. Заводского правила у таких
    /// нет, и прежде «Маршруты» показывали режим, которым движок решает первый
    /// адрес списка, — «напрямую» у запасного пути Discord, хотя части не
    /// действовало ничего. Владелец 06.10, по разбору пересечений: запасной
    /// путь — 3,4 млн адресов, из них ~791 тыс. Cloudflare и ~664 тыс. Google,
    /// почти весь список YouTube QUIC и куски голоса Discord и X, — «вот это
    /// выключи, остальное пока оставь». С 04.11 запасной путь — <see cref="PresetDesync"/>:
    /// «выключено» в окне не значило ничего, секция пресета по нему работала.
    /// </remarks>
    public bool DefaultOff { get; init; }

    /// <summary>
    /// Пока человек не выбрал режим, часть показана «десинк»: её список берёт
    /// секция пресета по адресам, а заводского правила движка у неё нет.
    /// </summary>
    /// <remarks>
    /// Запасной путь Discord. Секция «discord.com (IP fallback)» по его списку
    /// стоит во всех Universal с V8 и работала у всех, а окно с 06.10 показывало
    /// часть «выключено» (<see cref="DefaultOff"/>). 03.11 выключатель стал гасить
    /// и секцию, и с «выключено» по умолчанию у всех пропал голос Discord:
    /// управляющее соединение к discord.media на 162.159.x замерзало через 14 с
    /// (04.11, A/B у владельца). Теперь показ — как есть: «десинк», пока человек
    /// не выключит часть сам. Правило движку по-прежнему не пишется: 3,4 млн
    /// адресов перебили бы голос Discord, YouTube QUIC и X «через VPN».
    /// </remarks>
    public bool PresetDesync { get; init; }

    /// <summary>
    /// Секция пресета по этому списку адресов активна только при явно выбранном «десинке»
    /// (<see cref="RoutingMode.Desync"/>); при «напрямую», «через VPN» и «выключено» (в т. ч.
    /// по умолчанию) секция вырезается (<c>AddressSectionsOff</c>).
    /// </summary>
    public bool DesyncSectionOptIn { get; init; }

    /// <summary>
    /// Более широкий список, внутри которого лежат имена этой части.
    /// </summary>
    /// <remarks>
    /// updates.discord.com — внутри discord.com, картинки Discord — внутри
    /// discordapp.net. Правило такой части записывается раньше правила
    /// широкого списка, иначе движок, берущий первое совпадение, до неё
    /// не дошёл бы (UserRulesFile.Set, <c>before</c>).
    /// </remarks>
    public string? Within { get; init; }

    /// <summary>
    /// Список соседней узкой части (той же <see cref="Within"/>), в зонах которого лежат имена этой.
    /// </summary>
    /// <remarks>
    /// updates.discord.com («Обновления») — внутри discord.com «Квестов и API».
    /// Без своего правила такая часть идёт путём широкой, а не соседки
    /// (<see cref="Rules.PartOrder"/>): 10.11 у владельца «Квесты и API» шли
    /// через VPN, и «по умолчанию» у «Обновлений» показывало VPN, хотя
    /// «Сайт и переписка», куда обновления входят, — десинк.
    /// </remarks>
    public string? InsideOf { get; init; }

    /// <summary>
    /// Перечень на десятки тысяч имён, а не состав одного сервиса.
    /// </summary>
    /// <remarks>
    /// «Реестр блокировок РФ» (владелец 15.10): 117 тысяч имён. Проверка
    /// блокировок его имена не берёт — первые записи реестра мёртвые домены
    /// вроде a1b1.ru, от них в отчёте только шум. Пометка «есть пин» ему
    /// не нужна, а сверка полутора сотен пинов со 117 тысячами зон шла бы
    /// на каждом обновлении «Маршрутов». Компилятор конфига не пишет такой
    /// список в sing-box, пока он ведёт мимо туннеля: десинк и «напрямую»
    /// для sing-box одно и то же (<c>SingBoxConfigCompiler</c>).
    /// </remarks>
    public bool Bulk { get; init; }

    /// <summary>
    /// Дополнительные поддомены, которые всегда включаются в «Проверку блокировок»
    /// вместе с этой частью (и в общей, и в точечной проверке).
    /// </summary>
    /// <remarks>
    /// Для случаев, когда в списке части лежит только голая зона CDN (пропущенная
    /// в <see cref="NotWorthChecking"/> из-за отсутствия записи A), а ломаются
    /// конкретные рабочие поддомены. Замер 15.12: <c>steamstatic.com</c> в
    /// <c>steam.txt</c> пропускался, а <c>store.akamai.steamstatic.com</c> и
    /// <c>shared.akamai.steamstatic.com</c> получали от 1.1.1.2 мёртвые адреса
    /// <c>2.21.89/173.x</c>, и проверка Steam оставалась зелёной.
    /// </remarks>
    public IReadOnlyList<string>? ExtraCheckHosts { get; init; }
}

/// <summary>
/// Сервис в том виде, в каком о нём думает человек.
/// </summary>
public sealed record ServiceDefinition
{
    public required string Name { get; init; }

    public required IReadOnlyList<ServicePart> Parts { get; init; }

    /// <summary>
    /// Это полка с разными сервисами, а не один сервис из частей.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Разница видна сразу, как только её назвать. У Discord части — стороны
    /// одного сервиса: голос, переписка, запасной путь. Они ломаются врозь,
    /// и держать их вместе осмысленно. А «Мессенджеры» — это Signal и Viber,
    /// два чужих друг другу сервиса, и общего у них ровно то, что мы положили
    /// их на одну полку.
    /// </para>
    /// <para>
    /// Показ от этого расходится. Одному сервису идёт папка со стрелкой:
    /// свернул — и не мешает. Полке папка не идёт вовсе: человек ищет Signal,
    /// а не «мессенджеры», и лишний щелчок стоит между ним и его сервисом.
    /// Части такой полки показываются сразу, каждая своей строкой.
    /// </para>
    /// </remarks>
    public bool Grouping { get; init; }
}

/// <summary>
/// Какие домены к какому сервису относятся.
/// </summary>
/// <remarks>
/// <para>
/// Разбиение на части взято из пресета Universal V6: там отдельные секции
/// для голоса, переписки, видеопотока и интерфейса. Ценность появляется
/// там, где части расходятся: у Discord голос ломается иначе, чем текст,
/// и лечится иначе. Сервис без такого разделения смысла не добавляет —
/// его и одной строкой можно направить.
/// </para>
/// <para>
/// А вот состав частей теперь наш. Списки лежат в <c>config/lists/</c>
/// и ведутся вместе с программой; за основу взяты списки Zapret, из которых
/// убраны три группы записей. Чужие сайты о сервисе (disboard.org, top.gg,
/// mee6.xyz у Discord) — они ломаются сами по себе, а в отчёте выглядели
/// поломкой сервиса. Целые сети доставки (akamai.net, amazonaws.com
/// у Roblox, akamaihd.net у Steam) — правило на такую зону уводит в туннель
/// половину интернета. И зеркала: тридцать восемь страновых зон Microsoft,
/// тринадцать доменов RuTracker, два десятка адресов Roblox.
/// </para>
/// <para>
/// Часть списков не из Zapret вовсе, а написана с нуля: Spotify, Netflix,
/// Reddit, Signal, Viber, Proton, Figma, Slack, Battle.net, PlayStation
/// и прочие, которых там нет. Правило у них то же: сначала имя, по которому
/// сервис узнают, затем его собственные зоны — раздача файлов, вход, поток, —
/// и ни одной чужой сети доставки. Поэтому у Figma нет хранилища: оно лежит
/// в S3 под именем Amazon, и правило на эту зону увело бы в туннель половину
/// интернета.
/// </para>
/// <para>
/// Заодно починены две молчаливые ошибки. У Discord второй прокси картинок
/// записан как <c>mages-ext-2.discordapp.net</c> — без первой буквы, — и не
/// совпадал ни с чем. У X и GitHub картинки и raw-файлы лежат на
/// <c>twimg.com</c> и <c>githubusercontent.com</c>, которые в Zapret вынесены
/// отдельными файлами, и на них не ссылалась ни одна часть.
/// </para>
/// </remarks>
public static class ServiceCatalog
{
    /// <summary>Список маршрута «Реестр блокировок РФ».</summary>
    public const string RegistryList = "config/lists/russia-blacklist.txt";

    /// <summary>Большой ли это перечень (<see cref="ServicePart.Bulk"/>) — по пути списка.</summary>
    /// <remarks>
    /// Выводится из частей каталога лениво: статические поля встают по порядку
    /// текста, а <see cref="All"/> объявлен ниже.
    /// </remarks>
    public static bool IsBulk(string? list) =>
        list is not null
        && (_bulk ??= All.SelectMany(s => s.Parts).Where(p => p.Bulk).Select(p => p.List)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)).Contains(list.Trim());

    private static HashSet<string>? _bulk;

    /// <summary>
    /// Является ли имя синтетической пробой каталога (<see cref="ServicePart.SyntheticProbe"/>):
    /// у такого имени нет собственной DNS-записи, поэтому подбор маршрута берёт адрес ближайшей
    /// родительской зоны (<see cref="HostNames.ZoneChain"/>) и шлёт это имя в TLS SNI.
    /// </summary>
    public static bool IsSyntheticProbe(string? host) =>
        !string.IsNullOrWhiteSpace(host)
        && (_syntheticProbes ??= All.SelectMany(s => s.Parts)
            .Where(p => p.SyntheticProbe && !string.IsNullOrWhiteSpace(p.Probe))
            .Select(p => p.Probe!.Trim().TrimEnd('.'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase))
            .Contains(host.Trim().TrimEnd('.'));

    private static HashSet<string>? _syntheticProbes;

    /// <summary>Дополнительные цели проверки блокировок (<see cref="ServicePart.ExtraCheckHosts"/>) по пути списка.</summary>
    public static IReadOnlyList<string> ExtraCheckHostsFor(string? list)
    {
        if (string.IsNullOrWhiteSpace(list))
            return [];

        var map = _extraCheckHosts ??= All
            .SelectMany(s => s.Parts)
            .Where(p => p.ExtraCheckHosts is { Count: > 0 })
            .GroupBy(p => p.List, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<string>)g.SelectMany(p => p.ExtraCheckHosts!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                StringComparer.OrdinalIgnoreCase);

        return map.TryGetValue(list.Trim(), out var hosts) ? hosts : [];
    }

    private static Dictionary<string, IReadOnlyList<string>>? _extraCheckHosts;

    /// <summary>
    /// Видео Amazon IVS (live-video.net) — одна часть у Twitch и Kick.
    /// </summary>
    /// <remarks>
    /// До 02.10 имя лежало и в списке Twitch, и в списке видео Kick, и у двух
    /// правил выходили разные пути: у пользователя Twitch через VPN, видео Kick
    /// напрямую — имя заходило в туннель и выходило из движка напрямую, видео
    /// Kick и трансляция на Twitch рвались (отчёт 02.10). Правило пишется по
    /// файлу списка, так что один файл в двух сервисах — один путь на оба.
    /// </remarks>
    /// <param name="name">
    /// Название в сервисе: у Kick это само видео, у Twitch — приём трансляции
    /// из OBS (смотрят Twitch с ttvnw.net, часть «Эфиры»). Файл один — путь один.
    /// </param>
    /// <param name="note">Пояснение под названием.</param>
    private static ServicePart AmazonIvs(string name, string note) => new()
    {
        Name = name,
        List = "config/lists/kick-video.txt",
        Note = note,
    };

    public static IReadOnlyList<ServiceDefinition> All { get; } =
    [
        new ServiceDefinition
        {
            Name = "Discord",
            Parts =
            [
                new ServicePart
                {
                    Name = "Голос",
                    List = "config/lists/discord-media.txt",

                    // Апекс зоны из блокировки выпадает, поддомены закрыты —
                    // см. ServicePart.Probe. Проверять надо поддомен, любой.
                    Probe = "probe.discord.media",
                    SyntheticProbe = true,
                    Note = "голосовые серверы; ломается отдельно от переписки",
                },

                // Сам звук — UDP на голые адреса, которые Discord сообщает
                // клиенту без DNS: правило «Голоса» по имени их не видит,
                // и при десинке звук в туннель не попадал ни при «Голосе»,
                // ни при Discord.exe через VPN (01.10, замер у владельца).
                new ServicePart
                {
                    Name = "Звук голоса (адреса)",
                    List = "config/lists/discord-voice-net.txt",
                    ByAddress = true,
                    DesyncSectionOptIn = true,
                    Note = "сам разговор: UDP на адреса Cloudflare/Google; «напрямую» — мимо VPN (как раньше), "
                        + "«десинк» включает секцию «Discord voice (IP fallback)», «через VPN» — заводит звук в туннель",
                },
                // Одной строкой, а не тремя, и это не упрощение показа.
                // Записи в списках — зоны: discordapp.net в discord.txt
                // покрывает и media.discordapp.net, и обе images-ext, а
                // discord.com покрывает updates.discord.com. Отдельные части
                // «Картинки» и «Обновления» решали судьбу имён, которые
                // и так решены соседней строкой, — и какая из них победит,
                // зависело от порядка правил в файле.
                //
                // Видно это стало, когда с «текста и входа» сняли рецепт:
                // отвалился весь Discord разом, включая картинки и обновления,
                // у которых свой маршрут стоял нетронутым.
                new ServicePart
                {
                    Name = "Сайт и переписка",
                    List = "config/lists/discord.txt",
                    Note = "всё, кроме голоса: переписка, шлюз, приглашения, "
                        + "картинки, вложения и обновления",
                },
                new ServicePart
                {
                    Name = "Картинки",
                    List = "config/lists/discord-images.txt",
                    Within = "config/lists/discord.txt",
                    Note = "картинки и вложения в чатах; ломаются отдельно от переписки",
                },
                new ServicePart
                {
                    Name = "Обновления",
                    List = "config/lists/discord-updates.txt",
                    Within = "config/lists/discord.txt",
                    InsideOf = "config/lists/discord-api.txt",
                    Note = "обновления клиента; без них Discord зависает на запуске",
                },

                // Квесты и Orbs выдаются по стране запроса к API (05.11: напрямую
                // и через пин — RU, через туннель — FI), а своего имени у них нет:
                // это тот же discord.com. Отдельной частью — чтобы через VPN шёл
                // только API, а шлюз, картинки и голос оставались на своём пути.
                new ServicePart
                {
                    Name = "Квесты и API",
                    List = "config/lists/discord-api.txt",
                    Within = "config/lists/discord.txt",
                    Note = "запросы клиента к discord.com: квесты и Orbs выдаются по стране этого пути — "
                        + "через VPN будут квесты страны выхода; сюда же отправка сообщений и настройки",
                },
                new ServicePart
                {
                    Name = "Vencord",
                    List = "config/lists/vencord.txt",
                    Note = "сторонний клиент-дополнение",
                },
                new ServicePart
                {
                    Name = "Запасной путь по адресам",
                    List = "config/lists/ipset-discord.txt",
                    ByAddress = true,
                    Note = "секция пресета «IP fallback»: 3,4 млн адресов Cloudflare, Google Cloud и Amazon — на ней держатся голос Discord и сайты Cloudflare",
                    PresetDesync = true,
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "YouTube",
            Parts =
            [
                new ServicePart
                {
                    Name = "Видеопоток",
                    List = "config/lists/googlevideo.txt",

                    // Голое googlevideo.com — не сервер видео: уводит на
                    // google.com или отдаёт чужой сертификат, и окно «Чем
                    // чинить» отвечало про каждый рецепт «страницы нет»
                    // (снимок пользователя 03.10). redirector — те же
                    // фронтенды видео: 404 за 0,18 с напрямую (замер 04.10).
                    Probe = "redirector.googlevideo.com",
                    Note = "сам просмотр; отдельно от страницы",
                },
                new ServicePart
                {
                    Name = "Интерфейс",
                    List = "config/lists/youtube.txt",
                    Note = "страница, поиск, комментарии",
                },
                new ServicePart
                {
                    Name = "Превью",
                    List = "config/lists/i-ytimg.txt",
                    Within = "config/lists/youtube.txt",
                },
                new ServicePart
                {
                    Name = "QUIC по адресам",
                    List = "config/lists/ipset-youtube.txt",
                    ByAddress = true,
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Telegram",
            Parts =
            [
                new ServicePart
                {
                    Name = "Приложение",
                    List = "config/lists/ipset-telegram.txt",
                    ByAddress = true,
                    Note = "клиент ходит по адресам, не спрашивая DNS — поэтому подсети, а не домены",
                },
                new ServicePart
                {
                    Name = "Сайт и веб-версия",
                    List = "config/lists/telegram.txt",
                },
                new ServicePart
                {
                    Name = "Tribute",
                    List = "config/lists/tribute.txt",
                    Probe = "app.tribute.tg",
                    Note = "мини-приложение в Telegram (через VPN по умолчанию — на десинке замирает на 16 КБ)",
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Instagram и Facebook",
            Grouping = true,
            Parts =
            [
                new ServicePart { Name = "Instagram", List = "config/lists/instagram.txt" },
                new ServicePart { Name = "Facebook", List = "config/lists/facebook.txt" },
            ],
        },

        // Эфиры отдельно от сайта (03.10): сайт и gql на Fastly, а плейлисты,
        // видео и hermes — на Amazon, и у пользователя с ошибкой #2000 Amazon
        // напрямую не доходил и без NetZapret, когда сайт открывался.
        new ServiceDefinition
        {
            Name = "Twitch",
            Parts =
            [
                new ServicePart { Name = "Сайт и чат", List = "config/lists/twitch.txt" },
                new ServicePart
                {
                    Name = "Эфиры",
                    List = "config/lists/twitch-video.txt",
                    Within = "config/lists/twitch.txt",
                    Note = "плейлисты и видео; при ошибке #2000 — «десинк» или VPN, сайт не трогая",
                },
                AmazonIvs("Приём трансляции (Amazon IVS)", "общая с Kick: трансляция из OBS"),
            ],
        },

        // Не заблокирован — по умолчанию «напрямую» (config/rules.yaml,
        // владелец 01.10). Видео — у Amazon IVS, той же частью, что у Twitch.
        new ServiceDefinition
        {
            Name = "Kick",
            Parts =
            [
                new ServicePart { Name = "Сайт и чат", List = "config/lists/kick.txt" },
                AmazonIvs("Видео (Amazon IVS)", "общая с Twitch: те же серверы, у Twitch — приём трансляции"),
            ],
        },

        // Донаты и виджеты для стримов. Не заблокирован — по умолчанию
        // «напрямую» (config/rules.yaml): десинку здесь чинить нечего.
        new ServiceDefinition
        {
            Name = "DonationAlerts",
            Parts = [new ServicePart { Name = "Всё", List = "config/lists/donationalerts.txt" }],
        },

        // Реестр блокировок РФ (владелец 15.10) — перечень Zapret GUI
        // russia-blacklist, 117 тысяч имён. Стоит выше правила «.ru, .su, .рф —
        // напрямую» (RuZones): заблокированный российский сайт решает этот
        // маршрут, остальной российский трафик — зона. Заводское правило —
        // «десинк» (config/rules.yaml): эти имена лечит секция пресета
        // «Russia blacklist TCP 443», как и до маршрута; в «Туннеле» это VPN.
        new ServiceDefinition
        {
            Name = "Реестр блокировок РФ",
            Parts =
            [
                new ServicePart
                {
                    Name = "Всё",
                    List = RegistryList,
                    Note = "перечень заблокированных в России сайтов из Zapret GUI, 117 тысяч имён; "
                        + "по умолчанию их лечит десинк, в «Туннеле» — VPN",
                    Bulk = true,
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Roblox",
            Parts =
            [
                new ServicePart { Name = "Игра и сайт", List = "config/lists/roblox.txt" },
                new ServicePart
                {
                    Name = "Превью предметов",
                    List = "config/lists/roblox-cdn.txt",
                    Within = "config/lists/roblox.txt",

                    // Прежде здесь стояло «имя оборвано в DNS». Замер 2026-09-03
                    // это опроверг: Roblox перевёл имя на Akamai, цепочка
                    // разрешается до конца и адрес есть. Подстановка осталась
                    // на случай, если поломка вернётся, но постоянной быть
                    // перестала — иначе она замораживает адрес сети доставки,
                    // который живёт днями.
                    Note = "если превью не грузятся — пункт «Закрепить пин», вариант с честным резолвером",
                },

                // Матч — UDP на голые адреса серверов плейса, без DNS: правило
                // «Игры и сайта» по имени их не видит (обсуждение №16, 04.10:
                // ошибка 279, пока весь трафик не пущен в туннель).
                new ServicePart
                {
                    Name = "Игровые серверы (адреса)",
                    List = "config/lists/roblox-network.txt",
                    ByAddress = true,
                    Note = "сам матч: UDP на сети Roblox; при ошибке 279 — сюда тот же путь, что у «Игры и сайта»",
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Steam",
            Parts =
            [
                new ServicePart
                {
                    Name = "Сайт и сообщество",
                    List = "config/lists/steam-web.txt",
                    Within = "config/lists/steam.txt",
                    Note = "страницы; ломаются отдельно от загрузок и лечатся иначе",
                },
                new ServicePart
                {
                    Name = "Загрузки и всё прочее",
                    List = "config/lists/steam.txt",
                    Note = "игры идут десятками гигабайт — через туннель не стоит",
                    ExtraCheckHosts = ["store.akamai.steamstatic.com", "shared.akamai.steamstatic.com"],
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Valheim",
            Parts = [new ServicePart { Name = "Сайт", List = "config/lists/valheim.txt" }],
        },

        new ServiceDefinition
        {
            Name = "Кино и сериалы",
            Grouping = true,
            Parts =
            [
                new ServicePart
                {
                    Name = "TMDB: постеры и описания",
                    List = "config/lists/tmdb.txt",
                    Note = "на нём держатся трекеры сериалов; без него страницы открываются без картинок",
                },
                new ServicePart
                {
                    Name = "Netflix",
                    List = "config/lists/netflix.txt",
                    Note = "поток отделён от интерфейса: каталог листается, а фильм не запускается",
                },
                new ServicePart { Name = "Vimeo", List = "config/lists/vimeo.txt" },
                new ServicePart { Name = "Crunchyroll", List = "config/lists/crunchyroll.txt" },
                new ServicePart
                {
                    Name = "SeriesGraph",
                    List = "config/lists/seriesgraph.txt",
                    Note = "по умолчанию десинк с рецептом pass: рецепт пресета рвал загрузку страницы",
                },
            ],
        },

        new ServiceDefinition
        {
            // Spotify сам себе сервис, а не полка. Полкой он был, пока
            // назывался «Музыкой», и от этого в списке выходило две строки
            // подряд, обе начинающиеся со слова Spotify: «Spotify — сайт
            // и вход», «Spotify — музыка и обложки». Читалось это как
            // задвоение, хотя частей и вправду две.
            //
            // Части здесь — стороны одного сервиса, и ломаются они врозь:
            // страница открывается, вход проходит, плейлисты на месте —
            // а трек не играет и обложки пустые. Ровно тот случай, ради
            // которого папка и заведена.
            Name = "Spotify",
            Parts =
            [
                new ServicePart
                {
                    Name = "Сайт и вход",
                    List = "config/lists/spotify.txt",
                    Note = "страница, вход, поиск, плейлисты",
                },

                // Раздача вынесена отдельной частью, и это не дробление ради
                // дробления. Ломается она врозь с сайтом: страница открывается,
                // вход проходит, плейлисты на месте — а трек не играет
                // и обложки пустые. Лечится тоже врозь, а выбор маршрута
                // и рецепта в меню один на часть: пока они были одной строкой,
                // выбрать разное было нечем.
                //
                // Картинки отдельной части не просят: они лежат на i.scdn.co,
                // то есть под той же зоной. Но зона тут ничего не решает —
                // в пресете эти имена перечислены поимённо, потому что
                // --hostlist-domains у winws2 сопоставляет буквально
                // и поддомены не покрывает.
                new ServicePart
                {
                    Name = "Музыка и обложки",
                    List = "config/lists/spotify-cdn.txt",
                    Probe = "i.scdn.co",
                    Note = "раздача: не играет звук, не грузятся обложки",
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Мессенджеры",
            Grouping = true,
            Parts =
            [
                new ServicePart { Name = "Signal", List = "config/lists/signal.txt" },
                new ServicePart { Name = "Viber", List = "config/lists/viber.txt" },
            ],
        },

        new ServiceDefinition
        {
            Name = "Pinterest",
            Parts =
            [
                new ServicePart
                {
                    Name = "Сайт и картинки",
                    List = "config/lists/pinterest.txt",
                    Note = "в списках Zapret его нет, десинк к нему не применяется",
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "TikTok",
            Parts = [new ServicePart { Name = "Всё", List = "config/lists/tiktok.txt" }],
        },

        new ServiceDefinition
        {
            Name = "SoundCloud",
            Parts = [new ServicePart { Name = "Всё", List = "config/lists/soundcloud.txt" }],
        },

        new ServiceDefinition
        {
            Name = "WhatsApp",
            Parts = [new ServicePart { Name = "Всё", List = "config/lists/whatsapp.txt" }],
        },

        new ServiceDefinition
        {
            Name = "GitHub",
            Parts = [new ServicePart { Name = "Всё", List = "config/lists/github.txt" }],
        },

        // Владелец 26.09: вход через GitHub падал с auth/network-request-failed,
        // документация открывалась пустой. Сайт закрыт по имени и лечится
        // десинком — его берёт секция «Выбрано вручную: *.virustotal»
        // в Universal V10. Три прочие части закрыты по адресу, и каждая
        // лечится своим способом: окно входа только туннелем, API Google
        // и CDN документации только пином. Замеры — в самих списках.
        new ServiceDefinition
        {
            Name = "VirusTotal",
            Parts =
            [
                new ServicePart { Name = "Сайт", List = "config/lists/virustotal.txt" },
                new ServicePart
                {
                    Name = "Документация",
                    List = "config/lists/virustotal-docs.txt",
                    Probe = "cdn.readme.io",
                    Note = "Закрыта по адресу — лечится пином, адрес подберёт автоподбор.",
                },
                new ServicePart
                {
                    Name = "Вход",
                    List = "config/lists/virustotal-login.txt",
                    Note = "Окно входа Firebase: живого адреса нет, только VPN.",
                },
                new ServicePart
                {
                    Name = "Вход — API Google",
                    List = "config/lists/virustotal-google-api.txt",
                    Within = "config/lists/google.txt",
                    Note = "Только пин, не VPN: браузер не пускает страницу к адресам туннеля.",
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Нейросети",
            Grouping = true,
            Parts =
            [
                new ServicePart { Name = "ChatGPT", List = "config/lists/chatgpt.txt" },
                new ServicePart { Name = "DeepSeek", List = "config/lists/deepseek.txt" },
                new ServicePart { Name = "Perplexity", List = "config/lists/perplexity.txt" },
                new ServicePart { Name = "Grok", List = "config/lists/grok.txt" },
                new ServicePart { Name = "Mistral", List = "config/lists/mistral.txt" },
                new ServicePart
                {
                    Name = "Hugging Face",
                    List = "config/lists/huggingface.txt",
                    Note = "туда же ходят библиотеки при загрузке моделей",
                },
            ],
        },

        // Gemini и Antigravity — своей папкой, как Claude (21.11): обе части
        // закрыты от России по стране, но редактор кода Antigravity и Gemini
        // Code Assist удобно вести отдельным правилом или пулом. Список
        // «Gemini» — прежний gemini.txt, прежние правила и пины сохраняются.
        new ServiceDefinition
        {
            Name = "Gemini и Antigravity",
            Parts =
            [
                new ServicePart { Name = "Gemini", List = "config/lists/gemini.txt" },
                new ServicePart
                {
                    Name = "Antigravity",
                    List = "config/lists/antigravity.txt",
                    Note = "редактор кода Google и Gemini Code Assist",
                },
            ],
        },

        // Claude — своей папкой, а не строкой на полке «Нейросети» (владелец,
        // 26.09): у него две части, которые ломаются врозь. Содержимое —
        // артефакты и превью файлов — живёт на отдельном домене, и при своём
        // правиле «через VPN» браузер не пускал к нему страницу claude.ai,
        // открытую через пин (отказ за 14 мс). Список «Сайта» — прежний
        // claude.txt, так что выбранный маршрут и пины сохраняются.
        // downloads.claude.ai отдельной частью не вынесен: он под зоной
        // claude.ai, и два списка спорили бы об одном имени.
        new ServiceDefinition
        {
            Name = "Claude",
            Parts =
            [
                new ServicePart { Name = "Сайт", List = "config/lists/claude.txt" },
                new ServicePart
                {
                    Name = "Содержимое",
                    List = "config/lists/claude-content.txt",
                    Probe = "www.claudeusercontent.com",
                    Note = "артефакты и превью файлов; тем же способом, что сайт — не VPN, если сайт на пине",
                },
            ],
        },

        // Riot — отдельной папкой с полки игр (владелец, 30.09): вход и игра
        // ломаются врозь и лечатся врозь. Вход по именам, TCP — у части провайдеров
        // без десинка или VPN не проходит. Игра — UDP по голым адресам сетей
        // Riot Direct, и ей не нужно ни то, ни другое: игрокам советуют «VPN
        // только на вход» (обсуждение №11). «Напрямую» у игровой части выводит
        // её UDP из перехвата winws2 (UdpOffDesync) — щит по именам его
        // не узнал бы. Имя папки — прежнее имя строки, чтобы выбранный
        // порядок в «Маршрутах» не потерял её.
        new ServiceDefinition
        {
            Name = "Riot и Valorant",
            Parts =
            [
                new ServicePart
                {
                    Name = "Вход и клиент",
                    List = "config/lists/riot-valorant.txt",
                    Note = "по именам: вход, клиент, магазин, чат; античиты плохо переносят и десинк, и туннель",
                },
                new ServicePart
                {
                    Name = "Игровой UDP",
                    List = ProgramCapture.RiotNetwork,
                    ByAddress = true,
                    Note = "сети Riot Direct, игровые серверы; «напрямую» — мимо десинка целиком",
                },
            ],
        },

        // Photon — своей папкой, как Riot (владелец 12.10): облако мультиплеера
        // Unity-игр, R.E.P.O. в их числе. «Ошибка подключения» в R.E.P.O.
        // у владельца 11.10 — не десинк: UDP игры V11 Lite не перехватывает
        // (порты не те, game filter выключен), а игровые серверы Photon
        // в его сети недоступны напрямую ни по TCP, ни, видимо, по UDP —
        // через туннель отвечают (замер 12.10). Матч — UDP к голым адресам,
        // поэтому вторая часть по сетям: по имени его не узнать.
        //
        // Обе части выключены, пока человек не выберет путь (владелец 12.10:
        // «пусть выключено изначально будет, просто как возможность починить»):
        // саму игру через туннель не проверял никто.
        new ServiceDefinition
        {
            Name = "Photon: R.E.P.O. и другие",
            Parts =
            [
                new ServicePart
                {
                    Name = "Сервер и лобби",
                    List = "config/lists/photon.txt",
                    Probe = "ns.photonengine.io",
                    Note = "по именам: сервер имён и игровые серверы по TCP; в сети владельца игровые серверы закрыты напрямую — чинится VPN",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Игровые серверы (адреса)",
                    List = "config/lists/photon-network.txt",
                    ByAddress = true,
                    Note = "сам матч: UDP на голые адреса серверов Photon — сюда тот же путь, что у «Сервера и лобби»",
                    DefaultOff = true,
                },
            ],
        },

        // ARC Raiders — своей папкой (владелец 21.10: «расширим папку arc raiders,
        // там сделаем маршруты»), после обсуждения №32: с обновления игры 20.10
        // в Сибири и Якутии 200 мс и на Европе, и на Азии, а помогают
        // «оптимизаторы» — то есть другой путь до серверов, а не десинк. Путь
        // меняет только VPN, и матч — UDP на голые адреса в Google Cloud — в
        // туннель попадает лишь адресом из списка; список пополняется сам
        // (GameServerLearn). Все части выключены, пока человек не выберет путь:
        // игры нет ни у кого из нас, через туннель её не проверял никто.
        new ServiceDefinition
        {
            Name = "ARC Raiders",
            Parts =
            [
                new ServicePart
                {
                    Name = "Сервисы Embark",
                    List = "config/lists/arc-raiders.txt",
                    Probe = "api-gateway.europe.es-pio.net",
                    Note = "вход, подбор матча и сайт игры; из России работают и так",
                    DefaultOff = true,
                },

                // Голос — Epic Online Services, внутри зоны Epic. Выключен до выбора
                // (владелец 07.10): из России, по сообщениям, голос идёт только через
                // VPN. Зона сама адреса не имеет — рецепты пробуются на сигнальном
                // сервере. До 21.10 стоял на полке «Игры» как «ARC Raiders — голос»;
                // выбранный путь переезжает с ним — правило пишется по файлу списка.
                new ServicePart
                {
                    Name = "Голос",
                    List = "config/lists/arc-raiders-voice.txt",
                    Within = "config/lists/epicgames-fortnite.txt",
                    Probe = "signaling-service-prod.euc1.live.rtcp.on.epicgames.com",
                    Note = "голосовой чат через Epic Online Services; из России, по сообщениям, работает только через VPN",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Игровые серверы (адреса)",
                    List = GameServerLearn.ArcRaidersList,
                    ByAddress = true,
                    Note = "сам матч: UDP на серверы в Google Cloud; «через VPN» — и адреса дописываются сами, пока игра запущена",
                    DefaultOff = true,
                },
            ],
        },

        // Albion Online (issue #102, 09.12): вход и игровые серверы (UDP 5055, Photon)
        // живут на albion.zone и сети 5.188.125.0/24, лаунчер — albiononline.com,
        // античит BattlEye — albion1.battleye.com. Выключено до выбора человека:
        // в игре вживую не проверялось.
        new ServiceDefinition
        {
            Name = "Albion Online",
            Parts =
            [
                new ServicePart
                {
                    Name = "Вход и лаунчер",
                    List = "config/lists/albion.txt",
                    Probe = "live.albiononline.com",
                    ExtraCheckHosts = ["live.albiononline.com"],
                    Note = "вход, статус серверов, лаунчер и BattlEye; для игры через VPN укажите тот же путь и для адресов ниже",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Игровые серверы (адреса)",
                    List = "config/lists/albion-network.txt",
                    ByAddress = true,
                    Note = "игровой трафик (UDP 5055) на серверы Albion; сюда тот же путь, что у «Входа и лаунчера»",
                    DefaultOff = true,
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Игры",
            Grouping = true,
            Parts =
            [
                new ServicePart { Name = "Epic Games и Fortnite", List = "config/lists/epicgames-fortnite.txt" },
                new ServicePart { Name = "Ubisoft", List = "config/lists/ubisoft.txt" },

                // Wardogs — имена от владельца 12.10. У пользователя на V10
                // с game filter заходит на серверы, на V11 Lite — нет (11.10);
                // какие соединения ломаются, не выяснено.
                new ServicePart
                {
                    Name = "Wardogs",
                    List = "config/lists/wardogs.txt",
                    Probe = "live.wardogs.bulkhead.pragmaengine.com",
                    Note = "на V11 Lite, по сообщению, не заходит в игру, на V10 — заходит",
                },
                new ServicePart { Name = "itch.io", List = "config/lists/itch.txt" },
                new ServicePart
                {
                    Name = "Battle.net и Blizzard",
                    List = "config/lists/battlenet.txt",
                    Note = "античиты плохо переносят и десинк, и туннель — как у Riot",
                },
                new ServicePart { Name = "PlayStation Network", List = "config/lists/playstation.txt" },
                new ServicePart { Name = "Xbox Live", List = "config/lists/xbox.txt" },
                new ServicePart { Name = "Nintendo", List = "config/lists/nintendo.txt" },
                new ServicePart { Name = "EA и Origin", List = "config/lists/ea.txt" },
                new ServicePart { Name = "GOG", List = "config/lists/gog.txt" },
                new ServicePart { Name = "Rockstar", List = "config/lists/rockstar.txt" },
                new ServicePart
                {
                    Name = "Minecraft",
                    List = "config/lists/minecraft.txt",
                    Note = "без mojang.com игра запускается только в оффлайне — похоже на слетевшую учётку",
                },
                new ServicePart { Name = "HoYoverse: Genshin и Honkai", List = "config/lists/hoyoverse.txt" },
            ],
        },

        // Необязательные игры и античиты (24.12): собраны в одну свёрнутую папку
        // (Grouping = false), чтобы не раздувать основной список «Маршрутов» —
        // поиском по названию или домену папка раскрывается сама. Все части
        // выключены до выбора человека (DefaultOff = true), в общую проверку
        // блокировок не попадают, пока не включены, и в играх не проверялись.
        new ServiceDefinition
        {
            Name = "Каталог игр",
            Parts =
            [
                new ServicePart
                {
                    Name = "VRChat",
                    List = "config/lists/vrchat.txt",
                    Note = "сайт, вход, миры, аватары и CDN; для инстансов (Photon UDP 27000–27002) используйте также папку «Photon» или UDP-рецепт для VRChat.exe",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "VRChat Creator Companion (пакеты)",
                    List = "config/lists/vrchat-vcc.txt",
                    Note = "репозитории пакетов VRChat Creator Companion",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Path of Exile и PoE 2",
                    List = "config/lists/poe.txt",
                    Note = "сайт, вход, патчи и CDN Grinding Gear Games",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Minecraft: моды (CurseForge, Modrinth, NeoForge)",
                    List = "config/lists/minecraft-mods.txt",
                    Note = "каталоги и загрузчики модов отдельно от основного маршрута Minecraft",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "FACEIT",
                    List = "config/lists/faceit.txt",
                    Note = "сайт, клиент, античит и CDN FACEIT",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Nexus Mods",
                    List = "config/lists/nexusmods.txt",
                    Note = "каталог и загрузка модов (сайт и CDN)",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Warface — голосовой чат (Tencent GME)",
                    List = "config/lists/warface-voice.txt",
                    Note = "домены голосового чата Warface; если десинк ломает войс — выберите «напрямую»",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Arma Reforger",
                    List = "config/lists/arma-reforger.txt",
                    Note = "мастерская модов, вход и сервисы Bohemia Interactive",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Supercell",
                    List = "config/lists/supercell.txt",
                    Note = "Supercell ID, Brawl Stars, Clash Royale, Clash of Clans",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Wuthering Waves",
                    List = "config/lists/wuthering-waves.txt",
                    Note = "сайт, лаунчер и серверы Kuro Games",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Warframe",
                    List = "config/lists/warframe.txt",
                    Note = "сайт, обновления и серверы Digital Extremes",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "osu!",
                    List = "config/lists/osu.txt",
                    Note = "сайт, карты и серверы osu! (ppy.sh)",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Arknights: Endfield",
                    List = "config/lists/arknights-endfield.txt",
                    Note = "лаунчер, вход и CDN Gryphline; античит — отдельно в Anti-Cheat Expert (Tencent); при блокировке IP Cloudflare нужен VPN",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Arknights и Yostar",
                    List = "config/lists/arknights.txt",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Aion 2 и NCSoft Purple",
                    List = "config/lists/aion-plaync.txt",
                    Note = "Aion 2, лаунчер Purple и сайты NCSoft",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Easy Anti-Cheat",
                    List = "config/lists/easyanticheat.txt",
                    Note = "античит Apex Legends, Fortnite, Dead by Daylight и др.; трогать с осторожностью — античиты плохо переносят десинк и VPN",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Anti-Cheat Expert (Tencent)",
                    List = "config/lists/anticheatexpert.txt",
                    Note = "античит Arknights: Endfield, Delta Force, Arena Breakout и др.; трогать с осторожностью — античиты плохо переносят десинк и VPN",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Dead by Daylight",
                    List = "config/lists/dbd.txt",
                    Note = "серверы Behaviour Interactive; античит — отдельно в Easy Anti-Cheat",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Goose Goose Duck",
                    List = "config/lists/goose-goose-duck.txt",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Nexon и Blue Archive",
                    List = "config/lists/nexon.txt",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "MTG Arena",
                    List = "config/lists/mtg-arena.txt",
                    Note = "Magic: The Gathering Arena и сервисы Wizards of the Coast",
                    DefaultOff = true,
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Google",
            Parts =
            [
                new ServicePart
                {
                    Name = "Сервисы",
                    List = "config/lists/google.txt",
                    Note = "почта, диск, поиск — отдельно от YouTube",
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Соцсети",
            Grouping = true,
            Parts =
            [
                new ServicePart { Name = "Twitter / X", List = "config/lists/twitter.txt" },
                new ServicePart
                {
                    Name = "Twitter / X по адресам",
                    List = "config/lists/ipset-twitter.txt",
                    ByAddress = true,
                },
                new ServicePart { Name = "LinkedIn", List = "config/lists/linkedin.txt" },
                new ServicePart
                {
                    Name = "Reddit",
                    List = "config/lists/reddit.txt",
                    Note = "без redd.it страница открывается голой, и это выглядит поломкой самого Reddit",
                },
            ],
        },

        // Bluesky — своей папкой, а не строкой полки «Соцсети» (владелец,
        // 26.09): картинки, скрипты и видео идут через сеть доставки Bunny,
        // а она ломается отдельно от самого приложения. DNS отдаёт случайный
        // узел, и 79.127.134.x в сети владельца мертвы для всех имён —
        // страница висела на заставке, фото не грузились. Лечится пином
        // на живой узел (кандидаты в config/catalog.yaml).
        //
        // Имена сети доставки лежат и под зоной bsky.app «Приложения»: маршрут
        // у обеих частей держать одинаковым, иначе они заспорят.
        new ServiceDefinition
        {
            Name = "Bluesky",
            Parts =
            [
                new ServicePart { Name = "Приложение", List = "config/lists/bluesky.txt" },
                new ServicePart
                {
                    Name = "Картинки и видео",
                    List = "config/lists/bluesky-cdn.txt",
                    Within = "config/lists/bluesky.txt",
                    Note = "узлы 79.127.134.x мертвы — прибейте живой; маршрут — как у «Приложения»",
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Торренты",
            Grouping = true,
            Parts =
            [
                new ServicePart { Name = "RuTracker", List = "config/lists/rutracker.txt" },
                new ServicePart { Name = "Rutor", List = "config/lists/rutor.txt" },
            ],
        },

        new ServiceDefinition
        {
            Name = "Работа и заметки",
            Grouping = true,
            Parts =
            [
                new ServicePart { Name = "Notion", List = "config/lists/notion.txt" },
                new ServicePart { Name = "Obsidian", List = "config/lists/obsidian.txt" },
                new ServicePart { Name = "Fandom", List = "config/lists/fandom.txt" },
                new ServicePart { Name = "Figma", List = "config/lists/figma.txt" },
                new ServicePart { Name = "Miro", List = "config/lists/miro.txt" },
                new ServicePart
                {
                    Name = "Slack",
                    List = "config/lists/slack.txt",
                    Note = "переписка ломается отдельно от вложений",
                },
                new ServicePart { Name = "Zoom", List = "config/lists/zoom.txt" },
                new ServicePart
                {
                    Name = "Atlassian: Jira, Confluence, Trello",
                    List = "config/lists/atlassian.txt",
                    Note = "на atlassian.net живут рабочие доски компаний, а не сайт производителя",
                },
                new ServicePart
                {
                    Name = "Dropbox",
                    List = "config/lists/dropbox.txt",
                    Note = "выдача файлов отдельно от интерфейса: папка открывается, файл не скачивается",
                },
                new ServicePart { Name = "Proton: почта и диск", List = "config/lists/proton.txt" },
            ],
        },

        new ServiceDefinition
        {
            Name = "Разработка",
            Grouping = true,
            Parts =
            [
                new ServicePart { Name = "Stack Overflow", List = "config/lists/stackoverflow.txt" },
                new ServicePart
                {
                    Name = "npm",
                    List = "config/lists/npm.txt",
                    Note = "туда ходит сама установка пакетов, а не только сайт",
                },
                new ServicePart
                {
                    Name = "PyPI и python.org",
                    List = "config/lists/pypi.txt",
                    Note = "pythonhosted.org раздаёт сами пакеты: pip находит версию и обрывается на скачивании",
                },
                new ServicePart { Name = "Docker Hub", List = "config/lists/docker.txt" },
                new ServicePart { Name = "JetBrains", List = "config/lists/jetbrains.txt" },
            ],
        },

        new ServiceDefinition
        {
            Name = "Знание и архивы",
            Grouping = true,
            Parts =
            [
                new ServicePart
                {
                    Name = "Википедия",
                    List = "config/lists/wikipedia.txt",
                    Note = "без wikimedia.org статьи открываются без иллюстраций",
                },
                new ServicePart { Name = "Интернет-архив", List = "config/lists/archive.txt" },
                new ServicePart { Name = "Medium", List = "config/lists/medium.txt" },
            ],
        },

        new ServiceDefinition
        {
            Name = "Платформы и CDN",
            Grouping = true,
            Parts =
            [
                new ServicePart
                {
                    Name = "Cloudflare",
                    List = "config/lists/cloudflare.txt",
                    Note = "за ним стоит множество сайтов; трогать с осторожностью",
                },
                new ServicePart { Name = "CloudFront", List = "config/lists/cloudfront.txt" },
                new ServicePart { Name = "Amazon", List = "config/lists/amazon.txt" },
                new ServicePart { Name = "Apple", List = "config/lists/apple.txt" },
                new ServicePart { Name = "Microsoft Store", List = "config/lists/microsoft-store.txt" },
            ],
        },

        // Владелец 01.10: «капча подозрительно отваливается, и не только
        // reCAPTCHA, помнишь тот прикол с Discord?» Капча идёт путём того
        // списка, где её имя оказалось, а не путём сайта, который её
        // показывает: у VirusTotal сайт через VPN, а reCAPTCHA — с Google
        // напрямую; у Discord 30.09 hCaptcha шла напрямую при Discord через
        // VPN, и капча отказывала. Почему именно — не выяснено, догадка:
        // сверка адреса.
        //
        // «Пока оставь всё как есть» — поэтому базовых правил у частей нет,
        // а имена остались и в прежних списках. Без выбора капча идёт как
        // раньше; выбранная, её правило встаёт раньше широкого списка
        // (Within) — и действует для всех сайтов на этой капче.
        new ServiceDefinition
        {
            Name = "Капчи",
            Parts =
            [
                new ServicePart
                {
                    Name = "reCAPTCHA (Google)",
                    List = "config/lists/captcha-recaptcha.txt",
                    Within = "config/lists/google.txt",
                    Probe = "www.recaptcha.net",
                    Note = "только запасное имя recaptcha.net: основная капча Google живёт на www.google.com "
                        + "и идёт путём Google — правила по пути не бывает",
                },
                new ServicePart
                {
                    Name = "hCaptcha",
                    List = "config/lists/captcha-hcaptcha.txt",
                    Within = "config/lists/discord.txt",
                    Note = "Discord и многие сайты; без своего выбора идёт как Discord",
                },
                new ServicePart
                {
                    Name = "Cloudflare Turnstile",
                    List = "config/lists/captcha-turnstile.txt",
                    Within = "config/lists/cloudflare.txt",
                    Note = "проверка «вы человек?» перед сайтами за Cloudflare; без своего выбора идёт как Cloudflare",
                },
                new ServicePart
                {
                    Name = "Arkose Labs (FunCaptcha)",
                    List = "config/lists/captcha-arkose.txt",
                    Within = "config/lists/roblox.txt",
                    Note = "вход и регистрация в Roblox, Microsoft, EA, GitHub, OpenAI; без своего выбора идёт как Roblox",
                },
                new ServicePart
                {
                    Name = "GeeTest",
                    List = "config/lists/captcha-geetest.txt",
                    Note = "вход HoYoverse и китайских сервисов",
                },
            ],
        },

        // Дополнительные сервисы и расширения (24.12): свёрнутая папка
        // (Grouping = false), все части выключены до выбора человека (DefaultOff = true)
        // и не тормозят общую проверку блокировок, пока не включены.
        new ServiceDefinition
        {
            Name = "Дополнительные сервисы",
            Parts =
            [
                new ServicePart
                {
                    Name = "Расширения Twitch и гифки Discord (7TV, BTTV, FFZ, Klipy)",
                    List = "config/lists/stream-addons.txt",
                    Note = "смайлы 7TV / BetterTTV / FFZ для Twitch и гифки Klipy для Discord",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Fluxer",
                    List = "config/lists/fluxer.txt",
                    Note = "открытый мессенджер (аналог Discord)",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Хостинги картинок (трекеры и форумы)",
                    List = "config/lists/image-hosts.txt",
                    Note = "скриншоты и обложки на RuTracker и форумах (postimg, fastpic, imgur, imgbb)",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Canva",
                    List = "config/lists/canva.txt",
                    Note = "онлайн-редактор Canva (часто отказывает по стране — нужен VPN или пин посредника)",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Patreon",
                    List = "config/lists/patreon.txt",
                    Note = "сайт и вложения Patreon",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Chess.com",
                    List = "config/lists/chess.txt",
                    Note = "сайт и статика Chess.com",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "Last.fm",
                    List = "config/lists/lastfm.txt",
                    Note = "скробблинг и сайт Last.fm",
                    DefaultOff = true,
                },
                new ServicePart
                {
                    Name = "ArtStation и Behance",
                    List = "config/lists/art-portfolios.txt",
                    Note = "портфолио и галереи ArtStation и Behance",
                    DefaultOff = true,
                },
            ],
        },

        new ServiceDefinition
        {
            Name = "Speedtest",
            Parts = [new ServicePart { Name = "Всё", List = "config/lists/speedtest.txt" }],
        },
    ];

    public static ServiceDefinition? Find(string name) =>
        All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
}

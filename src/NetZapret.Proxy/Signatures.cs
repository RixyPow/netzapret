using System.Net;

namespace NetZapret.Proxy;

/// <summary>
/// Почерк поломки: признак в замере, по которому узнаётся причина, и что с ней делать.
/// </summary>
/// <remarks>
/// Вердикт проверки (<see cref="BlockKind"/>) говорит про одно имя. Почерк
/// смотрит шире — на число байт до обрыва, на адрес из hosts, на то, что
/// несколько имён застряли на одном узле, — и называет то, что одно имя
/// не покажет. Каждый записан по живому случаю, разбор которого стоил вечера:
/// записанный почерк экономит этот вечер следующему.
/// </remarks>
public sealed record Signature
{
    /// <summary>Постоянное имя для тестов и отчётов.</summary>
    public required string Id { get; init; }

    public required string Title { get; init; }

    /// <summary>Что это значит.</summary>
    public required string Meaning { get; init; }

    /// <summary>Что с этим делать.</summary>
    public required string Remedy { get; init; }

    /// <summary>Откуда почерк известен: случай и замер.</summary>
    public required string Origin { get; init; }
}

/// <summary>Почерк, найденный в одном прогоне проверки.</summary>
public sealed record SignatureFinding
{
    public required Signature Signature { get; init; }

    /// <summary>Заголовок с подробностью: «Пин в hosts не работает: 72.56.93.144».</summary>
    public required string Headline { get; init; }

    /// <summary>Имена, у которых почерк найден.</summary>
    public required IReadOnlyList<string> Hosts { get; init; }

    /// <summary>По строке на имя: имя и чем именно оно подошло.</summary>
    public required IReadOnlyList<string> Lines { get; init; }

    /// <summary>Сведения, а не поломка: сайт работает, но стоит знать.</summary>
    public bool Calm { get; init; }

    /// <summary>Текст под заголовком — для окна и файла отчёта.</summary>
    public string Describe(int shown = 8) =>
        string.Join("\n", Lines.Take(shown))
        + (Lines.Count > shown ? $"\n… и ещё {Lines.Count - shown}" : string.Empty)
        + $"\n\n{Signature.Meaning}\n\nЧто делать: {Signature.Remedy}\n\nПочерк известен: {Signature.Origin}";
}

/// <summary>
/// Каталог почерков и их поиск в результатах проверки блокировок.
/// </summary>
/// <remarks>
/// Нашёл новый почерк — дописать сюда, с признаком и случаем, по которому
/// он узнан (идея №7 в docs/ideas.md, владелец 14.10: «делай»).
/// </remarks>
public static class Signatures
{
    /// <summary>Сколько имён нужно, чтобы доля «не ответили» что-то значила.</summary>
    public const int MassFloor = 10;

    /// <summary>Пределы заморозки ТСПУ, байт.</summary>
    /// <remarks>
    /// Замеры: 14 381 Б у steamcommunity.com, 13 505 Б у skinsrestorer.net,
    /// ~16 КБ у списков отзыва Let's Encrypt (28.09). С запасом в обе стороны.
    /// </remarks>
    public const int FreezeFrom = 12_000;

    public const int FreezeTo = 20_000;

    /// <summary>Пределы поздней заморозки — 20–40 КБ (<see cref="LateFreeze"/>).</summary>
    /// <remarks>
    /// 20.09 26 011 Б у itch.io и x.ai я записал теснотой самой проверки: в тишине
    /// оба дочитались. 27.10 это опровергнуто — curl в одиночку встаёт ровно там же.
    /// 23.12 у reporank.net (Cloudflare 104.21.16.1 / 104.21.32.1) поток замерзал
    /// на 22–24 КБ — граница снижена с 25 500 до 20 001 без мёртвого зазора после <see cref="FreezeTo"/>.
    /// 28.12 верхняя граница поднята с 28 000 до 40 960 Б (40 КБ): по замерам Zapret BlockCheck
    /// 95 % обрывов по объёму укладываются до 40 КБ.
    /// </remarks>
    public const int LateFreezeFrom = 20_001;

    public const int LateFreezeTo = 40_960;

    /// <summary>Сколько закрытых имён на одном адресе — уже узел, а не совпадение.</summary>
    public const int NodeFloor = 3;

    public static Signature MassFailure { get; } = new()
    {
        Id = "mass-failure",
        Title = "Больше половины имён не ответили вовсе",
        Meaning = "Блокируют выборочно, а не всё подряд. Когда соединение не встаёт с большинством имён, "
            + "так выглядит сбой сети, заминка роутера или теснота самой проверки, а не новые блокировки. "
            + "Другие почерки в такую минуту не ищутся: они бы врали.",
        Remedy = "ничего не менять по этой проверке. Убедиться, что интернет вообще есть, и повторить через пару минут.",
        Origin = "29.09 автозамена пинов приняла такую минуту за смерть 68 адресов и «заменила» живые адреса Spotify.",
    };

    public static Signature DeadPin { get; } = new()
    {
        Id = "dead-pin",
        Title = "Пин в hosts не работает",
        Meaning = "Имя прибито в файле hosts, и проба шла именно на этот адрес — а он сайт не открывает: молчит, "
            + "рвёт рукопожатие, отдаёт чужой сертификат или отказ. Запись hosts сильнее любого маршрута: "
            + "ни десинк, ни VPN это имя не вылечат, пока строка стоит.",
        Remedy = "свой пин — снять или «Проверить актуальные адреса» на вкладке «Файл hosts». Чужую строку "
            + "(от Zapret GUI или другой программы) — удалить в самом hosts или в той программе.",
        Origin = "сентябрь — ChatGPT не открывался ничем: 670 имён в hosts прибиты к давно молчащему прокси; "
            + "октябрь — 531 чужая строка на прокси, который отдаёт сертификат другого сайта.",
    };

    public static Signature Freeze { get; } = new()
    {
        Id = "freeze-16k",
        Title = $"Поток замер на {FreezeFrom / 1000}–{FreezeTo / 1000} КБ",
        Meaning = "Рукопожатие прошло, данные пошли — и встали на первых полутора десятках килобайт. "
            + "Так ТСПУ замораживает соединение, опознанное по рукопожатию: опознаёт в начале, режет позже. "
            + "Медленная страница встаёт где придётся, а не в этих пределах.",
        Remedy = "другой рецепт десинка для этого имени в «Маршрутах» — сорванное опознание отменяет "
            + "и заморозку. Не помог — VPN.",
        Origin = "steamcommunity.com — 14 381 Б три раза из трёх; skinsrestorer.net — 13 505 Б, вылечен "
            + "рецептом на ClientHello; списки отзыва Let's Encrypt — около 16 КБ (28.09).",
    };

    public static Signature LateFreeze { get; } = new()
    {
        Id = "freeze-26k",
        Title = $"Поток замер на {LateFreezeFrom / 1000}–{LateFreezeTo / 1024} КБ",
        Meaning = "Рукопожатие прошло, страница пошла — и встала на 20–40 КБ (например 24 082, 26 011, 27 380 или 36 000 Б). "
            + "У разных сайтов число повторяется, и curl в одиночку встаёт там же — это не медленный сайт и не теснота проверки, "
            + "а заморозка по объёму одного соединения, как у полутора десятков килобайт, только позже. Встречалась у сайтов "
            + "на Cloudflare (104.21.x, 104.26.x).",
        Remedy = "рецепт с подделкой разрешённого имени — «Наложение приветствием 4pda». Его сам подберёт "
            + "«Автоподбор» в окне пути маршрута или «Сайт не открывается?». Не помог — VPN.",
        Origin = "27.10 — itch.io 26 011 Б (curl: 25 140 Б тела), seriesgraph.com 26 011 Б (curl: 24 796 Б тела "
            + "и 1 209 Б заголовков), firstlook.gg 27 380 Б; itch.io и firstlook.gg вылечило наложение 4pda "
            + "(itch.io после него — 229 374 Б за 0,6 с). 23.12 — reporank.net (104.21.16.1 / 104.21.32.1) "
            + "замерзал на 24 082 Б; 28.12 потолок расширен до 40 КБ (40 960 Б) по наблюдениям Zapret BlockCheck.",
    };

    public static Signature Throttled { get; } = new()
    {
        Id = "throttled-16k",
        Title = "Поток замедлен после 16 КБ",
        Meaning = "Рукопожатие и первые 16 КБ прошли, но дальше скорость потока упала ниже 24 КБ/с. "
            + "Так ТСПУ душит трафик ограничителем скорости (троттлинг): соединение не рвётся целиком, "
            + "но в браузере страница, картинки или видео грузятся мучительно долго.",
        Remedy = "подобрать рецепт десинка с подделкой разрешённого имени («Автоподбор» в «Маршрутах» или «Сайт не открывается?»), "
            + "иначе перевести сайт на VPN.",
        Origin = "28.12 — добавлено по почерку ограничителя скорости ТСПУ после 16 КБ (аналогично Zapret BlockCheck): "
            + "при цежении данных ниже 24 КБ/с старый порог тишины в 3 с не срабатывал и сайт выглядел «доступным».",
    };

    public static Signature CaptivePortal { get; } = new()
    {
        Id = "captive-portal",
        Title = "Сеть перехватывает запросы (страница входа или оплаты)",
        Meaning = "Контрольный HTTP-запрос проверки подключения (Windows/Google) перенаправляется на чужой адрес "
            + "или получает HTML-заглушку. Так бывает при неоплаченном тарифе, блокировке лицевого счёта "
            + "или незавершённой авторизации в гостевом Wi-Fi — обход тут ни при чём.",
        Remedy = "откройте любой обычный HTTP-сайт в браузере, завершите вход в Wi-Fi или проверьте баланс у провайдера, "
            + "затем повторите проверку.",
        Origin = "28.12 — проверка проверочного узла msftconnecttest / gstatic мимо десинка и туннеля, "
            + "чтобы неоплаченный интернет не выглядел массовой поломкой NetZapret.",
    };

    public static Signature ProviderOutage { get; } = new()
    {
        Id = "provider-outage",
        Title = "Похоже, нет интернета у провайдера",
        Meaning = "Не ответили не только проверяемые сервисы, но и все базовые российские свидетели "
            + "(ya.ru, vk.com, dzen.ru) напрямую мимо десинка и туннеля. Значит, лежит сам канал провайдера "
            + "или роутер, а не обход NetZapret.",
        Remedy = "ничего не менять в маршрутах и пресетах — проверьте кабель, Wi-Fi, роутер и состояние сети у провайдера.",
        Origin = "28.12 — контрольная сверка трёх российских свидетелей мимо winws2 и TUN при массовом отказе "
            + "(дополняет случай 29.09 с массовым отказом).",
    };

    public static Signature HttpDpiRedirect { get; } = new()
    {
        Id = "http-dpi-redirect",
        Title = "Порт 80 перенаправляет на заглушку провайдера",
        Meaning = "Порт 443 закрыт, а при обращении к порту 80 пришёл быстрый HTTP-редирект на чужой адрес "
            + "(страницу-заглушку провайдера). Это явный перехват незашифрованного трафика на стороне оператора.",
        Remedy = "обычно одновременно режут и HTTPS на этом узле — проверьте другой DNS, запасной адрес или переведите сайт на VPN.",
        Origin = "28.12 — разбор заголовка Location в ответе порта 80 (почерк HTTP DPI-инъекции из Zapret BlockCheck).",
    };

    public static Signature CertUntrusted { get; } = new()
    {
        Id = "cert-untrusted",
        Title = "Недоверенный или просроченный сертификат",
        Meaning = "Соединение и рукопожатие прошли и сертификат выписан на верное имя (подмены DNS нет), "
            + "но Windows не доверяет его издателю (например, сертификат Минцифры / Russian Trusted CA либо "
            + "самоподписанный) или у сертификата истёк срок действия. В браузере такой сайт может показать предупреждение.",
        Remedy = "маршрут и VPN тут не помогут — проверьте системную дату/время на ПК; для российских банков и госсайтов "
            + "с сертификатом Минцифры нужен браузер с его поддержкой или корневой сертификат Russian Trusted Root CA.",
        Origin = "28.12 — проверка цепочки доверия в колбэке SslStream (без лишних соединений; с фильтрацией ошибок CRL/OCSP).",
    };

    public static Signature SharedNode { get; } = new()
    {
        Id = "shared-node",
        Title = "Закрыт общий узел",
        Meaning = "Несколько закрытых имён стоят за одним адресом, и проба застревала на нём у всех. "
            + "Решает узел, а не имя: обычно это адрес сети доставки (Cloudflare и подобные), а секция "
            + "пресета по адресам забирает такие соединения раньше секций по именам.",
        Remedy = "посмотреть, какая секция берёт адрес: nz where <адрес>. Помогает рецепт этой секции или "
            + "VPN для этих имён; рецепт одного имени тут обычно не помогает.",
        Origin = "03.10 — секции по адресам («discord.com (IP fallback)», «AnyDesk TCP») забирали 22 % имён "
            + "«Russia blacklist» раньше их секций по именам; 14.10 — fandom.com на 172.66.2.166 брала секция Twitter.",
    };

    public static Signature PartlySilent { get; } = new()
    {
        Id = "partly-silent",
        Title = "Отвечают не все адреса имени",
        Meaning = "У имени несколько адресов, и часть молчит. Проба нашла отвечающий, браузер тоже найдёт — "
            + "но после ожидания, поэтому сайт открывается «через раз» или с задержкой.",
        Remedy = "если сайт тормозит на открытии — nz where <молчащий адрес>: его может забирать секция пресета "
            + "по адресам. Иначе — пин на отвечающий адрес.",
        Origin = "05.10 — два фронта Google (142.251.142.206, 173.194.222.100) при поднятых движках "
            + "не принимали соединение, третий отвечал.",
    };

    public static Signature EchHidden { get; } = new()
    {
        Id = "ech-hidden",
        Title = "В браузере с ECH откроется",
        Meaning = "Имя закрыто по рукопожатию с настоящим именем, а приветствие с общим именем ECH из его "
            + "записи HTTPS тот же адрес принимает. Браузер с включённым защищённым DNS шлёт именно "
            + "общее имя, настоящее — зашифрованным, и провайдер его не видит. Проба ECH не шлёт, "
            + "поэтому её вердикт — о браузере без ECH.",
        Remedy = "рецепт десинка этому имени нужен и на общее имя ECH (обычно cloudflare-ech.com): "
            + "его-то провайдер и видит. Без десинка — включить в браузере защищённый DNS (DoH): "
            + "с ним браузер получает запись HTTPS и шлёт ECH.",
        Origin = "ntc.party, zapret-Checker (№88–98, 08.2026): lostfilm.tv открылся, когда cloudflare-ech.com "
            + "добавили в список стратегии; проверка рецепта — curl --ech hard (TesterTi, №102).",
    };

    public static Signature QuicSilent { get; } = new()
    {
        Id = "quic-silent",
        Title = "QUIC молчит, а TCP работает",
        Meaning = "Сайт объявляет HTTP/3, по TCP он открывается, а рукопожатие QUIC (UDP 443) с тем же адресом "
            + "не проходит. Браузер пробует и HTTP/3 и ждёт его — страница открывается с задержкой или «зависает», "
            + "хотя проверка по TCP говорит «доступен». DPI режет UDP хуже и непредсказуемее, чем TCP.",
        Remedy = "подделка QUIC по имени для этих имён — секция вроде «youtube.com (QUIC по имени)» в V11 и V12 "
            + "или рецепт QUIC в «Маршрутах». Без десинка — выключить QUIC в браузере "
            + "(chrome://flags/#enable-quic → Disabled): браузер уйдёт на TCP.",
        Origin = "15.10 — YouTube подвисал в Хроме: QUIC к googlevideo и www.youtube.com резали по имени, TCP шёл "
            + "на 187 Мбит/с; вики zapret.moe, «Отключение QUIC как обход таймаутов ТСПУ» (прочитано 27.10).",
    };

    public static Signature VideoNodesLossy { get; } = new()
    {
        Id = "video-nodes",
        Title = "Зарубежные узлы видео YouTube открываются не всегда",
        Meaning = "Чего нет в кэше провайдера — редкий или старый ролик, свежую загрузку, дальнее место при перемотке, — "
            + "YouTube отдаёт с зарубежного узла Google. На большинстве таких узлов стоит фильтр по адресу: "
            + "рукопожатие проходит только с именем Google, со своим именем узла — нет. Когда и через обход часть "
            + "соединений к ним не встаёт, такие ролики идут с заминками или не идут вовсе, хотя популярное, "
            + "из кэша провайдера, играет. Проверка youtube.com этого не видит: она спрашивает узел провайдера.",
        Remedy = "пресет Universal V11–V13 из NetZapret 1.5.1 или новее: в прежних подделка SYN закрывала TCP к этим "
            + "узлам совсем. Часть соединений узлы под фильтром теряют и мимо обхода, с именем Google, — случайно, "
            + "около пятой части; рецепт десинка этого не поднимет, плеер переспрашивает сам, отсюда заминки. "
            + "Ролики не идут вовсе — YouTube целиком через VPN в «Маршрутах» (и страница, и видео: ссылка потока "
            + "привязана к адресу, с которого открыта страница).",
        Origin = "10.11 — YouTube вставал посреди видео: TCP к зарубежным узлам через обход 0 из 6, мимо него 12 из 12 — "
            + "SYN с приветствием внутри фильтр не пропускал; после правки пресетов — 82 из 96 через обход, "
            + "78 из 96 мимо него с именем Google, QUIC 47 из 60; чистые узлы тех же сетей не теряли ничего "
            + "(24 из 24), к порту отправителя отказ не привязан. Вики zapret.moe, страница "
            + "DPI/tspu-tls-ip-filter-tcp-window-october-2026; ntc.party, «Zapret2» №1367–1372.",
    };

    public static Signature DesyncBroke { get; } = new()
    {
        Id = "desync-broke",
        Title = "Часть сайтов закрывает сам десинк",
        Meaning = "Через работающий десинк соединение не прошло, а контрольная проба мимо winws2 (с портов пробы) "
            + "к тому же адресу прошла. Значит, провайдер эти адреса не режет — мешает секция пресета "
            + "(обычно «IP fallback» с подделкой SYN или неподходящий рецепт).",
        Remedy = "в «Маршрутах» поставить этим сайтам «Напрямую» (или нажать «Подобрать маршрут»), либо для Discord "
            + "запустить автонастройку на вкладке «Десинк» — она отключает конфликтующий IP fallback.",
        Origin = "05.10 — фронты Google (142.251.142.206, 173.194.222.100) закрывала секция «discord.com (IP fallback)»; "
            + "13.12 (отчёт NZ-D886CB, МТС AS8359) — подделка SYN в IP fallback рвала TLS на 162.159.128.0/17.",
    };

    public static Signature CdnSubnet { get; } = new()
    {
        Id = "cdn-subnet",
        Title = "Закрыта подсеть провайдера или CDN",
        Meaning = "Несколько закрытых имён сидят на разных адресах, но внутри одной подсети /16 (часто Cloudflare, "
            + "Hetzner, Amazon или Fastly). Провайдер режет диапазон целиком — подбор рецепта по одному имени "
            + "обычно не помогает или нужен общий рецепт/пин для всего диапазона.",
        Remedy = "попробовать пресет с подделкой SYN / наложением 4pda (Universal V15 или Universal V15 Max), «Пин сервиса» на открытый "
            + "адрес либо перевести эти сервисы на VPN.",
        Origin = "03.10 и 19.10 — ковровые блокировки диапазонов Cloudflare (104.26/16, 162.159/16) и Hetzner "
            + "(95.217/16); 13.12 — частичная блокировка пула 162.159.128–134.x у части операторов.",
    };

    public static Signature ShieldExcluded { get; } = new()
    {
        Id = "shield-excluded",
        Title = "Закрытые имена выведены из-под десинка щитом",
        Meaning = "До этих имён десинк не доходил: они стоят в щите (правило «Напрямую», чужая строка в файле hosts "
            + "или осиротевший старый пин). Поэтому прогон проверял их голой сетью, а не пресетом.",
        Remedy = "проверить «Файл hosts» (убрать чужие строки) и «Маршруты» (снять лишнее «Напрямую» или старый пин "
            + "без записей в hosts), затем перезапустить движки и повторить проверку.",
        Origin = "11–15.12 (отчёты NZ-2247AF, NZ-BEFD6F, NZ-306BA7) — чужие строки hosts и осиротевший relay-pin "
            + "в rules.user.yaml выводили Discord и другие сайты в desync-exclude.txt мимо десинка.",
    };

    /// <summary>Все почерки — в том порядке, в каком их показывают.</summary>
    public static IReadOnlyList<Signature> All { get; } =
    [
        CaptivePortal, ProviderOutage, MassFailure, DeadPin, DesyncBroke, ShieldExcluded,
        Freeze, LateFreeze, Throttled, HttpDpiRedirect,
        SharedNode, CdnSubnet, PartlySilent, EchHidden, QuicSilent, CertUntrusted, VideoNodesLossy,
    ];

    /// <summary>
    /// Почерки в результатах одного прогона.
    /// </summary>
    /// <param name="hosts">Файл hosts целиком (<see cref="HostsFile.Read"/>); <c>null</c> — не читали.</param>
    /// <param name="video">Замер зарубежных узлов видео (<see cref="VideoNodes"/>); <c>null</c> — не мерили.</param>
    /// <param name="bypasses">Какие имена выведены из-под десинка щитом (<see cref="HostsFile.DescribeDesyncExclusions"/>).</param>
    /// <param name="witness">Сведения контрольной проверки канала провайдера (<see cref="NetworkWitness"/>); <c>null</c> — не запускалась.</param>
    public static IReadOnlyList<SignatureFinding> Find(
        IReadOnlyList<TargetReport> reports,
        IReadOnlyDictionary<string, List<IPAddress>>? hosts = null,
        VideoNodesReport? video = null,
        IReadOnlyDictionary<string, DesyncBypass>? bypasses = null,
        NetworkWitnessReport? witness = null)
    {
        // Если сеть перехватывает контрольный адрес на страницу входа/оплаты —
        // всё остальное в прогоне лишено смысла.
        if (witness is { CaptivePortal.Detected: true })
        {
            var cp = witness.CaptivePortal;
            return
            [
                new SignatureFinding
                {
                    Signature = CaptivePortal,
                    Headline = cp.RedirectHost is { Length: > 0 } rh
                        ? $"{CaptivePortal.Title}: {rh}"
                        : CaptivePortal.Title,
                    Hosts = reports.Select(r => r.Host).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList(),
                    Lines = [cp.Detail ?? "перехват проверочного адреса сети"],
                },
            ];
        }

        // Мимо туннеля: через туннель адрес подменный, и узел, пин или байты
        // говорят о трубе, а не о сайте.
        var direct = reports.Where(r => !r.Tunnelled).ToList();

        // Сперва — не легла ли сеть. Если легла, остальное не ищется вовсе:
        // мёртвыми выглядели бы и живые пины, и живые узлы.
        int silentAll = direct.Count(r => r.Kind is BlockKind.Full or BlockKind.HttpsPort);

        if (direct.Count >= MassFloor && silentAll * 2 > direct.Count)
        {
            var mute = direct.Where(r => r.Kind is BlockKind.Full or BlockKind.HttpsPort).ToList();

            if (witness is { LooksLikeProviderOutage: true })
            {
                var witnessLines = witness.RussianWitnesses
                    .Select(w => $"{w.Host} — не ответил ({w.Detail ?? "таймаут"})")
                    .ToList();
                witnessLines.Add($"из прогона не ответили {silentAll} из {direct.Count}");

                return
                [
                    new SignatureFinding
                    {
                        Signature = ProviderOutage,
                        Headline = $"{ProviderOutage.Title} (свидетели 0 из {witness.RussianWitnesses.Count})",
                        Hosts = mute.Select(r => r.Host).ToList(),
                        Lines = witnessLines,
                    },
                ];
            }

            var lines = new List<string>
            {
                string.Join(", ", mute.Select(r => r.Host).Take(12)) + (mute.Count > 12 ? " …" : ""),
            };

            if (witness is { AnyRussianAlive: true })
            {
                var aliveNames = string.Join(", ", witness.RussianWitnesses.Where(w => w.Ok).Select(w => w.Host));
                lines.Add($"при этом российские свидетели отвечают ({witness.RussianAliveCount} из {witness.RussianWitnesses.Count}: {aliveNames}) — сам интернет есть, сбой на зарубежном канале или в настройке обхода");
            }

            return
            [
                new SignatureFinding
                {
                    Signature = MassFailure,
                    Headline = $"{MassFailure.Title}: {silentAll} из {direct.Count}",
                    Hosts = mute.Select(r => r.Host).ToList(),
                    Lines = lines,
                },
            ];
        }

        // Даже на небольшом прогоне (< MassFloor), если все прямые цели легли и все 3 российских
        // свидетеля не ответили — это обрыв канала провайдера, а не блокировка.
        if (witness is { LooksLikeProviderOutage: true } && direct.Count > 0 && silentAll == direct.Count)
        {
            return
            [
                new SignatureFinding
                {
                    Signature = ProviderOutage,
                    Headline = $"{ProviderOutage.Title} (свидетели 0 из {witness.RussianWitnesses.Count})",
                    Hosts = direct.Select(r => r.Host).ToList(),
                    Lines = witness.RussianWitnesses
                        .Select(w => $"{w.Host} — не ответил ({w.Detail ?? "таймаут"})")
                        .ToList(),
                },
            ];
        }

        var found = new List<SignatureFinding>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hostsLookup = NormalizeHosts(hosts);

        found.AddRange(DeadPins(direct, hostsLookup, taken));
        found.AddRange(DesyncBrokenNames(direct, taken));
        found.AddRange(ShieldExcludedNames(direct, bypasses, taken));
        found.AddRange(Freezes(direct));
        found.AddRange(ThrottledNames(direct));
        found.AddRange(HttpDpiRedirectNames(direct));
        found.AddRange(SharedNodes(direct, taken));
        found.AddRange(CdnSubnets(direct, taken));
        found.AddRange(PartlySilentNames(direct));
        found.AddRange(EchHiddenNames(direct));
        found.AddRange(QuicSilentNames(direct, hostsLookup));
        found.AddRange(CertUntrustedNames(reports));
        found.AddRange(VideoNodesFinding(video));

        return found;
    }

    private static IReadOnlyDictionary<string, List<IPAddress>>? NormalizeHosts(
        IReadOnlyDictionary<string, List<IPAddress>>? hosts)
    {
        if (hosts is null || hosts.Count == 0)
            return hosts;

        if (hosts is Dictionary<string, List<IPAddress>> dict
            && ReferenceEquals(dict.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return dict;
        }

        var normalized = new Dictionary<string, List<IPAddress>>(hosts.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, addresses) in hosts)
            normalized.TryAdd(name, addresses);

        return normalized;
    }

    private static IEnumerable<SignatureFinding> VideoNodesFinding(VideoNodesReport? video)
    {
        // Фильтра нет и всё встаёт — говорить не о чем; узлов мало — судить не по чему.
        if (video is null || video.Verdict is VideoNodesVerdict.NotMeasured or VideoNodesVerdict.Fine)
            yield break;

        yield return new SignatureFinding
        {
            Signature = VideoNodesLossy,
            Headline = $"Зарубежные узлы видео YouTube {video.Summary}",
            Hosts = video.Measured.Select(n => n.Host).ToList(),
            Lines = video.Lines,

            // Фильтр стоит, но соединения встают — знать стоит, чинить нечего.
            Calm = video.Verdict == VideoNodesVerdict.FilteredButPasses,
        };
    }

    private static IEnumerable<SignatureFinding> QuicSilentNames(
        List<TargetReport> reports,
        IReadOnlyDictionary<string, List<IPAddress>>? hosts)
    {
        var silent = reports.Where(r => r.Kind == BlockKind.None && r.Quic is { Ok: false }).ToList();

        if (silent.Count == 0)
            yield break;

        // Посредник из hosts везёт по имени только TCP (27.10: spotify.com на
        // AstraCat 217.60.179.6 — QUIC молчит 4 с), и секция QUIC тут ни при чём.
        bool Pinned(TargetReport r) =>
            hosts is not null && r.Answered is { } a && PinOf(hosts, r.Host) is { } pinned
            && pinned.Any(p => p.ToString() == a);

        yield return new SignatureFinding
        {
            Signature = QuicSilent,
            Headline = QuicSilent.Title,
            Hosts = silent.Select(r => r.Host).ToList(),
            Lines = silent.Select(r => $"{r.Host} — по TCP доступен, {r.Quic!.Detail}"
                + (r.Answered is { } a ? $" ({a})" : string.Empty)
                + (Pinned(r)
                    ? "; адрес из hosts — посредник везёт только TCP, поможет лишь выключить QUIC в браузере"
                    : r.QuicBlockedByName == false
                        ? "; подделка QUIC по имени не поможет — выключите QUIC в браузере"
                        : string.Empty))
                .ToList(),
        };
    }

    private static IEnumerable<SignatureFinding> ThrottledNames(List<TargetReport> reports)
    {
        var throttled = reports.Where(r => r.Kind == BlockKind.Throttled).ToList();
        if (throttled.Count == 0)
            yield break;

        yield return new SignatureFinding
        {
            Signature = Throttled,
            Headline = Throttled.Title,
            Hosts = throttled.Select(r => r.Host).ToList(),
            Lines = throttled.Select(r =>
            {
                var rate = r.Data.TailKbps is { } k ? $"{k:0.#} КБ/с" : "ниже 24 КБ/с";
                var got = r.Data.Received is { } b ? $", {b:N0} Б" : string.Empty;
                return $"{r.Host} — {rate}{got}";
            }).ToList(),
        };
    }

    private static IEnumerable<SignatureFinding> HttpDpiRedirectNames(List<TargetReport> reports)
    {
        var redirected = reports.Where(r => r.Http.HttpRedirectTarget is { Length: > 0 }).ToList();
        if (redirected.Count == 0)
            yield break;

        yield return new SignatureFinding
        {
            Signature = HttpDpiRedirect,
            Headline = HttpDpiRedirect.Title,
            Hosts = redirected.Select(r => r.Host).ToList(),
            Lines = redirected.Select(r => $"{r.Host} — порт 80 перенаправляет на {r.Http.HttpRedirectTarget}").ToList(),
        };
    }

    private static IEnumerable<SignatureFinding> CertUntrustedNames(IReadOnlyList<TargetReport> reports)
    {
        var untrusted = reports
            .Where(r => r.CertIssue != CertTrustIssue.None && !r.Spoof.Spoofed)
            .ToList();

        if (untrusted.Count == 0)
            yield break;

        yield return new SignatureFinding
        {
            Signature = CertUntrusted,
            Headline = CertUntrusted.Title,
            Hosts = untrusted.Select(r => r.Host).ToList(),
            Lines = untrusted.Select(r =>
                $"{r.Host} — {r.CertIssueDetail ?? (r.CertIssue == CertTrustIssue.Expired ? "срок сертификата истёк" : "недоверенный издатель")}")
                .ToList(),
            Calm = true,
        };
    }

    private static IEnumerable<SignatureFinding> EchHiddenNames(List<TargetReport> reports)
    {
        var hidden = reports.Where(r => r.EchName is not null && r.EchHelloAccepted).ToList();

        if (hidden.Count == 0)
            yield break;

        yield return new SignatureFinding
        {
            Signature = EchHidden,
            Headline = EchHidden.Title,
            Hosts = hidden.Select(r => r.Host).ToList(),
            Lines = hidden.Select(r => $"{r.Host} — {Verdict(r)}, с именем {r.EchName} приветствие принято").ToList(),
            Calm = true,
        };
    }

    private static IEnumerable<SignatureFinding> DeadPins(
        List<TargetReport> reports,
        IReadOnlyDictionary<string, List<IPAddress>>? hosts,
        HashSet<string> taken)
    {
        if (hosts is null || hosts.Count == 0)
            yield break;

        var hits = new List<(string Address, TargetReport Report)>();

        foreach (var report in reports)
        {
            bool broken = report.Actionable || report.Spoof.Verdict == DnsVerdict.ForeignCertificate;

            if (!broken || PinOf(hosts, report.Host) is not { Count: > 0 } pinned)
                continue;

            // Проба шла на прибитый адрес — иначе судить о пине не по чему.
            // При BlockKind.Dns с подбором альтернативы DoH поле Addresses перезаписывается
            // рабочими адресами, поэтому проверяем и исходные пробитые адреса (ProbedAddresses).
            var texts = pinned.Select(a => a.ToString()).ToList();
            var hit = report.Answered is { } answered && texts.Contains(answered)
                ? answered
                : report.ProbedAddresses.FirstOrDefault(texts.Contains)
                    ?? report.Addresses.FirstOrDefault(texts.Contains);

            if (hit is not null)
                hits.Add((hit, report));
        }

        foreach (var group in hits.GroupBy(h => h.Address))
        {
            foreach (var (_, report) in group)
                taken.Add(report.Host);

            yield return new SignatureFinding
            {
                Signature = DeadPin,
                Headline = $"{DeadPin.Title}: {group.Key}",
                Hosts = group.Select(h => h.Report.Host).ToList(),
                Lines = group.Select(h => $"{h.Report.Host} — {Verdict(h.Report)}").ToList(),
            };
        }
    }

    private static List<IPAddress>? PinOf(IReadOnlyDictionary<string, List<IPAddress>> hosts, string host) =>
        hosts.TryGetValue(host, out var pinned) ? pinned : null;

    private static IEnumerable<SignatureFinding> Freezes(List<TargetReport> reports)
    {
        foreach (var (signature, from, to) in new[] { (Freeze, FreezeFrom, FreezeTo), (LateFreeze, LateFreezeFrom, LateFreezeTo) })
        {
            var frozen = reports
                .Where(r => r.Kind == BlockKind.Stall && r.Data.Received is { } got && got >= from && got <= to)
                .ToList();

            if (frozen.Count == 0)
                continue;

            yield return new SignatureFinding
            {
                Signature = signature,
                Headline = signature.Title,
                Hosts = frozen.Select(r => r.Host).ToList(),
                Lines = frozen.Select(r => $"{r.Host} — {r.Data.Received:N0} Б").ToList(),
            };
        }
    }

    private static IEnumerable<SignatureFinding> SharedNodes(List<TargetReport> reports, HashSet<string> taken)
    {
        var groups = reports
            .Where(r => r.Kind is BlockKind.Full or BlockKind.HttpsPort or BlockKind.TlsDpi or BlockKind.Stall
                    or BlockKind.Throttled or BlockKind.TlsWhiteOnly or BlockKind.TlsByAddress or BlockKind.LongHello
                && !taken.Contains(r.Host))
            .Select(r => (Node: r.Answered ?? r.Addresses.FirstOrDefault(), Report: r))
            .Where(x => x.Node is not null)
            .GroupBy(x => x.Node!)
            .Where(g => g.Select(x => x.Report.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= NodeFloor)
            .OrderByDescending(g => g.Count());

        foreach (var group in groups)
        {
            foreach (var item in group)
                taken.Add(item.Report.Host);

            yield return new SignatureFinding
            {
                Signature = SharedNode,
                Headline = $"{SharedNode.Title}: {group.Key}",
                Hosts = group.Select(x => x.Report.Host).ToList(),
                Lines = group.Select(x => $"{x.Report.Host} — {Verdict(x.Report)}").ToList(),
            };
        }
    }

    private static IEnumerable<SignatureFinding> DesyncBrokenNames(List<TargetReport> reports, HashSet<string> taken)
    {
        var broken = reports.Where(r => r.WorksWithoutDesync && !taken.Contains(r.Host)).ToList();
        if (broken.Count == 0)
            yield break;

        foreach (var r in broken)
            taken.Add(r.Host);

        yield return new SignatureFinding
        {
            Signature = DesyncBroke,
            Headline = $"{DesyncBroke.Title} ({broken.Count})",
            Hosts = broken.Select(r => r.Host).ToList(),
            Lines = broken.Select(r => $"{r.Host} — {Verdict(r)}; {r.WithoutDesyncDetail ?? "мимо десинка отвечает"}").ToList(),
        };
    }

    private static IEnumerable<SignatureFinding> ShieldExcludedNames(
        List<TargetReport> reports,
        IReadOnlyDictionary<string, DesyncBypass>? bypasses,
        HashSet<string> taken)
    {
        if (bypasses is null || bypasses.Count == 0)
            yield break;

        var hit = new List<(TargetReport Report, DesyncBypass Reason)>();
        foreach (var r in reports)
        {
            if (taken.Contains(r.Host)
                || r.Kind is not (BlockKind.Full or BlockKind.HttpsPort or BlockKind.TlsDpi
                    or BlockKind.Stall or BlockKind.Throttled or BlockKind.TlsWhiteOnly or BlockKind.TlsByAddress or BlockKind.LongHello))
            {
                continue;
            }

            if (LookupBypass(bypasses, r.Host) is { } reason
                && reason is not (DesyncBypass.None or DesyncBypass.Tunnel))
            {
                hit.Add((r, reason));
            }
        }

        if (hit.Count == 0)
            yield break;

        foreach (var item in hit)
            taken.Add(item.Report.Host);

        yield return new SignatureFinding
        {
            Signature = ShieldExcluded,
            Headline = $"{ShieldExcluded.Title} ({hit.Count})",
            Hosts = hit.Select(x => x.Report.Host).ToList(),
            Lines = hit.Select(x => $"{x.Report.Host} — {Verdict(x.Report)} ({DescribeBypass(x.Reason)})").ToList(),
        };
    }

    private static DesyncBypass? LookupBypass(IReadOnlyDictionary<string, DesyncBypass> bypasses, string host)
    {
        var current = host.Trim().TrimEnd('.');
        while (current.Length > 0)
        {
            if (bypasses.TryGetValue(current, out var reason))
                return reason;

            int dot = current.IndexOf('.');
            if (dot < 0 || dot == current.Length - 1)
                break;

            current = current[(dot + 1)..];
        }

        return null;
    }

    private static string DescribeBypass(DesyncBypass reason) => reason switch
    {
        DesyncBypass.Direct => "правило «Напрямую»",
        DesyncBypass.Pin => "запись в hosts (щит)",
        DesyncBypass.VpnWithoutTunnel => "правило «Через VPN» без туннеля",
        _ => "щит",
    };

    private static IEnumerable<SignatureFinding> CdnSubnets(List<TargetReport> reports, HashSet<string> taken)
    {
        var candidates = new List<(string Subnet, string Ip, TargetReport Report)>();
        Span<byte> b = stackalloc byte[4];

        foreach (var r in reports)
        {
            if (taken.Contains(r.Host))
                continue;

            if (r.Kind is not (BlockKind.Full or BlockKind.HttpsPort or BlockKind.TlsDpi or BlockKind.Stall
                or BlockKind.Throttled or BlockKind.TlsWhiteOnly or BlockKind.TlsByAddress or BlockKind.LongHello))
            {
                continue;
            }

            var ipText = r.Answered ?? r.Addresses.FirstOrDefault();
            if (!IPAddress.TryParse(ipText, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                continue;

            if (!ip.TryWriteBytes(b, out int written) || written != 4)
                continue;

            candidates.Add(($"{b[0]}.{b[1]}.0.0/16", ip.ToString(), r));
        }

        var groups = candidates
            .GroupBy(c => c.Subnet, StringComparer.Ordinal)
            .Where(g => g.Select(x => x.Report.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= NodeFloor
                && g.Select(x => x.Ip).Distinct(StringComparer.Ordinal).Count() >= 2)
            .OrderByDescending(g => g.Count());

        foreach (var group in groups)
        {
            yield return new SignatureFinding
            {
                Signature = CdnSubnet,
                Headline = $"{CdnSubnet.Title}: {group.Key}",
                Hosts = group.Select(x => x.Report.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Lines = group.Select(x => $"{x.Report.Host} ({x.Ip}) — {Verdict(x.Report)}").ToList(),
            };
        }
    }

    private static IEnumerable<SignatureFinding> PartlySilentNames(List<TargetReport> reports)
    {
        var partly = reports.Where(r => r.Tcp.Silent.Count > 0 || r.TlsFailedAddresses.Count > 0).ToList();

        if (partly.Count == 0)
            yield break;

        yield return new SignatureFinding
        {
            Signature = PartlySilent,
            Headline = PartlySilent.Title,
            Hosts = partly.Select(r => r.Host).ToList(),
            Lines = partly.Select(r =>
            {
                var notes = new List<string>();
                if (r.Tcp.Silent.Count > 0)
                    notes.Add($"молчали {string.Join(", ", r.Tcp.Silent)}");
                if (r.TlsFailedAddresses.Count > 0)
                    notes.Add($"рвался TLS на {string.Join(", ", r.TlsFailedAddresses)}");
                return $"{r.Host} — {string.Join("; ", notes)}"
                    + (r.Answered is { } a ? $", ответил {a}" : string.Empty);
            }).ToList(),
            Calm = true,
        };
    }

    private static string Verdict(TargetReport report) =>
        report.Spoof.Verdict == DnsVerdict.ForeignCertificate && report.Spoof.Detail.Length > 0
            ? report.Spoof.Detail
            : report.Describe();
}

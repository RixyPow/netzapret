using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>Чем именно закрыт доступ.</summary>
public enum BlockKind
{
    /// <summary>Открыт.</summary>
    None,

    /// <summary>Соединение рвётся на рукопожатии TLS — почерк DPI.</summary>
    TlsDpi,

    /// <summary>
    /// Имя заведено в туннель, и туннель до него не дотянулся.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отличается от <see cref="TlsDpi"/> тем, кого мы измерили. Внутрь
    /// туннеля DPI не заглядывает — он видит шифрованный поток к серверу
    /// подписки и не знает, какое имя внутри. Значит рукопожатие оборвал
    /// не он, а сам туннель: сервер не дотянулся до хоста, отказал по своим
    /// причинам либо вышел там, где хост закрыт.
    /// </para>
    /// <para>
    /// Прежде такие цели получали «DPI по TLS», и в отчёте выходило шесть
    /// таких строк из девяти. Совет к ним прилагался про десинк — то есть
    /// про вмешательство в рукопожатие, которого DPI и не видел. Лечится
    /// это другим: сменой сервера, а не рецепта.
    /// </para>
    /// </remarks>
    TunnelFailed,

    /// <summary>
    /// Рукопожатие проходит, но поток обрывается на первых килобайтах.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Найдено разбором живого случая: <c>steamcommunity.com</c> перестал
    /// открываться, при том что проверка называла его доступным. Рукопожатие
    /// и вправду проходило — десинк своё дело делал, — а дальше приходило
    /// ровно 14381 байт, три раза из трёх, и поток замирал навсегда.
    /// </para>
    /// <para>
    /// Сперва я счёл это неизлечимым десинком: секция пресета помечена
    /// <c>--payload=tls_client_hello</c>, то есть трогает только рукопожатие,
    /// а обрыв случается много позже. Вывод оказался неверен, и опровергнут
    /// он замером: <c>skinsrestorer.net</c> рвался на 13 505 байтах из 154 921
    /// и вылечился именно десинком — рецептом на ClientHello.
    /// </para>
    /// <para>
    /// Объясняется тем, что DPI разбирает соединение на рукопожатии,
    /// а убивает поток позже. Сорвав опознание в начале, отменяешь и то,
    /// что должно было случиться потом. Поэтому сначала другой рецепт,
    /// и только если не помог — туннель.
    /// </para>
    /// </remarks>
    Stall,

    /// <summary>
    /// Не встаёт соединение на 443, тогда как 80 отвечает.
    /// </summary>
    /// <remarks>
    /// Маршрут до хоста жив — иначе не ответил бы и 80. Закрыт именно порт,
    /// и рукопожатия, в которое мог бы вмешаться десинк, попросту не
    /// происходит: остаётся туннель.
    /// </remarks>
    HttpsPort,

    /// <summary>Не отвечает ничего, включая обычный HTTP.</summary>
    Full,

    /// <summary>
    /// Системный резолвер имя не разрешает, а честный — разрешает.
    /// </summary>
    /// <remarks>
    /// Названо по тому, что измерено. Подменой это звать нельзя: снаружи
    /// не отличить подставленный ответ от честного, до которого не дошёл
    /// запрос. Лечится и то и другое одинаково — сменой резолвера.
    /// </remarks>
    Dns,

    /// <summary>
    /// Имя разрешается в заглушку: петлю или нулевой адрес.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Найдено на <c>seriesgraph.com</c>, у которого не грузились картинки.
    /// <c>image.tmdb.org</c> — это CNAME на <c>tmdb-image-prod.b-cdn.net</c>,
    /// и адресом оттуда приходит <c>127.0.0.1</c>: так сеть доставки
    /// отшивает регион.
    /// </para>
    /// <para>
    /// Здесь стояло, что петлю отдают все резолверы без исключения. Замер
    /// 2026-08-30 это опроверг: Google отвечает петлёй, а Cloudflare —
    /// настоящим адресом шарда, и тот работает. Сертификат выписан на
    /// <c>image.tmdb.org</c>, запрос постера возвращает 200. Значит отказ
    /// зависит от того, кого спрашивают, и подстановка адреса лечит его
    /// без всякого туннеля — см. <c>config\addresses.yaml</c>.
    /// </para>
    /// <para>
    /// Само по себе разрешение имени в петлю маршрутом по-прежнему
    /// не лечится: направлять её некуда. Лечится либо подстановкой адреса,
    /// либо туннелем — проксируемым именам выдаётся fakeip, а настоящее
    /// разрешение происходит на выходе, где спрашивают уже не из России.
    /// </para>
    /// </remarks>
    Sinkhole,

    /// <summary>
    /// Всё работает, но сайт отказывает по стране.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отказ не от оператора, а от самого сайта, и потому неотличим от успеха
    /// всеми прежними мерками: TCP встаёт, рукопожатие проходит, данные идут.
    /// Идёт при этом страница «нам жаль, но не в вашей стране».
    /// </para>
    /// <para>
    /// Найдено на ChatGPT. Десинк отрабатывал безупречно — рукопожатие
    /// за семь сотых секунды, — а приходил 403 от Cloudflare с московского
    /// узла. Проверка называла это «доступен», и по её же меркам была права.
    /// </para>
    /// <para>
    /// Десинку тут делать нечего: он влияет на то, как выглядит соединение
    /// для DPI, а решение принимает сайт, уже разобрав запрос. Помогает
    /// только выход в другой стране.
    /// </para>
    /// </remarks>
    GeoBlock,

    /// <summary>
    /// Имя ведёт на другое имя, а у того адреса нет.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Поломка, а не свойство. <c>tr.rbxcdn.com</c> — CNAME на
    /// <c>trns1.rbxcdn.com</c>, у которого записи A нет ни у одного резолвера.
    /// На это имя ссылается сам Roblox, отдавая по нему ссылки на превью:
    /// картинки не грузятся, и починить это нельзя ничем из обычного набора.
    /// </para>
    /// <para>
    /// Ни десинк, ни туннель тут ни при чём: соединяться попросту не с чем.
    /// Лечится единственным способом — подставить адрес вручную. Тем и
    /// отличается от <see cref="NoAddress"/>, где адреса нет и не нужно.
    /// </para>
    /// </remarks>
    BrokenCname,

    /// <summary>
    /// У имени нет адреса вовсе.
    /// </summary>
    /// <remarks>
    /// Не блокировка. Так устроены базовые домены сетей доставки —
    /// <c>akamai.net</c>, <c>cloudfront.net</c>: записи A у них нет и не было,
    /// работают только поддомены. Выдавать это за подмену значит советовать
    /// VPN там, где лечить нечего.
    /// </remarks>
    NoAddress,

    /// <summary>
    /// Сторона не приняла наше приветствие, а браузерное приняла.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Не блокировка, и это теперь не догадка. При отказе рукопожатия проба
    /// задаёт тот же вопрос второй раз — приветствием, собранным по образцу
    /// Chrome (см. <see cref="BrowserHello"/>). Пришёл ServerHello — значит
    /// путь до стороны исправен, TLS она даёт, и отказало именно то
    /// приветствие, которое выдаёт нам Windows.
    /// </para>
    /// <para>
    /// Лечить нечем и не нужно: в браузере имя открывается. Прежде этот вид
    /// ставился по одному лишь типу исключения и назывался «настройкой
    /// стороны» — так <c>speedtest.net</c> и <c>nflxvideo.net</c> числились
    /// мёртвыми, работая.
    /// </para>
    /// </remarks>
    Handshake,

    /// <summary>
    /// Имя разрешилось в подменный адрес, а нашего туннеля нет.
    /// </summary>
    /// <remarks>
    /// Адрес из 198.18.0.0/15 при остановленных движках выдаёт чужой
    /// VPN-клиент в режиме TUN: Happ, Hiddify, Clash. Отчёт 28.09
    /// (обсуждение #8) снят при остановленных движках, и десяток имён —
    /// Discord, YouTube, Telegram — получили «туннель не доставил». Чинить
    /// предлагалось сервер подписки, которой у человека не было вовсе.
    /// </remarks>
    ForeignFakeIp,

    /// <summary>
    /// Подменный адрес, а туннеля на этой машине нет ни нашего, ни чужого.
    /// </summary>
    /// <remarks>
    /// Значит, его выдал резолвер за пределами машины — обычно роутер
    /// с Podkop или другим sing-box. В том же обсуждении #8 человек и сказал:
    /// стоит поднять VPN в Podkop'е — и всё открывается. Совет «закройте
    /// VPN-клиент» ему был не по адресу: на ПК клиента не было (01.10).
    /// </remarks>
    RouterFakeIp,

    /// <summary>
    /// Рукопожатие тот же адрес пропускает только с разрешённым именем.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Уточнение <see cref="TlsDpi"/> пробой с чужим именем (<see cref="BlockCheck.NameProbeNeutral"/>,
    /// <see cref="BlockCheck.NameProbeAllowed"/>): с нейтральным адрес молчит, с разрешённым — отвечает.
    /// Так выглядит подсеть облака под «белым списком»: пропускают только имена
    /// из перечня, остальные рубят «ковром» (вики zapret.moe, 27.10: «16к-блок»
    /// Cloudflare 23.06, Hetzner у 7tv; у нас 7tv 19.10 — с приветствием 4pda
    /// ответ целиком, с example.com и vk.com замерзает).
    /// </para>
    /// <para>
    /// Лечится не обычным рецептом, а подделкой разрешённого имени — наложением
    /// приветствия 4pda («Hetzner TCP» в V12): прятать своё имя мало, нужно
    /// показать чужое из белого списка.
    /// </para>
    /// </remarks>
    TlsWhiteOnly,

    /// <summary>
    /// Рукопожатие с этим адресом не проходит ни с каким именем.
    /// </summary>
    /// <remarks>
    /// Уточнение <see cref="TlsDpi"/>: ни нейтральное, ни разрешённое имя тот же
    /// адрес не пропускает, хотя TCP встаёт. Режут адрес на уровне TLS, а не имя
    /// (вики zapret.moe, «Инспекторы ТСПУ»: «рукопожатие рвётся с любым именем —
    /// блок по адресу или подсети»; 7tv 65.109.41.220 — «рабочий белый SNI
    /// подобрать не удалось»). Десинку, прячущему имя, тут прятать нечего:
    /// нужен другой адрес того же CDN или туннель.
    /// </remarks>
    TlsByAddress,

    /// <summary>
    /// Связь исправна, сайт ответил 403 и причину не назвал.
    /// </summary>
    /// <remarks>
    /// <para>
    /// До 27.10 любой 403 звался <see cref="GeoBlock"/>. Отчёт владельца
    /// 27.10: themoviedb.org «отказывает по стране», а в браузере открыт.
    /// Это была его собственная проверка на робота («Just a moment…» через
    /// CloudFront, без метки Cloudflare). ns.photonengine.io отвечает
    /// «403 HTTP not supported»: это сервер игры, а не сайт. Все настоящие
    /// отказы того же прогона страну называли: x.ai — «not available in your
    /// region», Miro — «countries and regions».
    /// </para>
    /// <para>
    /// Почему отказали, проба не знает: робот, адрес или страна без
    /// объяснений. Решает браузер: открылся там — отказали только пробе.
    /// </para>
    /// </remarks>
    Forbidden,

    /// <summary>
    /// Короткое приветствие проходит, длинное — браузерное, с постквантовым ключом, — нет.
    /// </summary>
    /// <remarks>
    /// <para>
    /// С ключом ML-KEM приветствие браузера под две тысячи байт и уходит двумя
    /// пакетами TCP. На ntc.party (тема 17013, 29.10–02.11) у сайтов Cloudflare
    /// на 188.114.96.0/22, 104.16.0.0/12 и 172.64.0.0/13 такое приветствие резали:
    /// Chrome 124+, Firefox 132+ и свежий curl не открывали сайт, curl без ключа
    /// и Chrome 123 открывали. 02.11 блок сняли, но ECH там же снимали и
    /// возвращали кругами — ждём и этот.
    /// </para>
    /// <para>
    /// Проба без него звала такое «доступен»: системное приветствие короткое
    /// и проходит, а браузер стоит. Или «режут адрес», если короткое не дошло
    /// по другой причине, — и советовала VPN. Различие ставится пробой
    /// <see cref="BrowserHello"/> с ключом и без, только на адресах Cloudflare
    /// (<see cref="CloudflareNet"/>): там это видели, а лишнее соединение
    /// к каждому открытому имени дорого. Вживую не пойман — блок сняли до правки.
    /// </para>
    /// </remarks>
    LongHello,
}

/// <summary>Открывается ли имя — ступенью, без вида блокировки (<see cref="TargetReport.Reach"/>).</summary>
public enum Reach
{
    Open,

    /// <summary>Откроется, но не целиком или не сразу.</summary>
    Limited,

    Closed,

    /// <summary>Судить не о чем: адреса нет у имени или отвергнуто наше приветствие.</summary>
    Unknown,
}

/// <summary>Исход одной пробы.</summary>
public sealed record ProbeOutcome
{
    public required bool Ok { get; init; }

    /// <summary>Соединение оборвано удалённой стороной — признак DPI.</summary>
    public bool Reset { get; init; }

    /// <summary>
    /// Ответ получен, но это отказ самого сайта.
    /// </summary>
    /// <remarks>
    /// Отличается от всех прочих неудач тем, что связь исправна. Отказал
    /// не канал, а собеседник, и лечится это не тем же самым.
    /// С 27.10 — только отказ, который называет страну или регион сам
    /// (или 451, или переадресация на страницу отказа); прочий 403 — <see cref="Forbidden"/>.
    /// </remarks>
    public bool Refused { get; init; }

    /// <summary>Сайт ответил 403, страну не назвал и робота не проверял.</summary>
    public bool Forbidden { get; init; }

    /// <summary>
    /// Сторона отказалась от версии протокола, а не оборвала разговор.
    /// </summary>
    /// <remarks>
    /// Различие видно по тому, как именно провалилось рукопожатие. Сервер,
    /// не умеющий TLS 1.2, отвечает отказом согласования — быстро и словами.
    /// Фильтр не отвечает вовсе: он либо рвёт соединение, либо молчит до
    /// истечения срока.
    /// </remarks>
    public bool Unsupported { get; init; }

    /// <summary>
    /// Пришёл хоть один байт — то есть разговор начался.
    /// </summary>
    /// <remarks>
    /// Различает две совсем разные неудачи пробы данных: поток оборвали
    /// посреди ответа и соединение не подняли вовсе. Первое говорит о сайте,
    /// второе — только о том, что этого замера не состоялось.
    /// </remarks>
    public bool Started { get; init; }

    public TimeSpan Elapsed { get; init; }

    public string? Detail { get; init; }

    /// <summary>Код ответа HTTP (200, 403, 451…), если его успели прочитать; у прочих стадий — <c>null</c>.</summary>
    public int? StatusCode { get; init; }

    /// <summary>
    /// Сколько байт ответа пришло, пока стадия шла; у стадий без передачи — <c>null</c>.
    /// </summary>
    /// <remarks>
    /// Полем, а не только словами в <see cref="Detail"/>: по числу узнаётся
    /// почерк (<see cref="Signatures"/>) — заморозка ТСПУ встаёт на одних
    /// и тех же 13–20 КБ, медленная страница — где придётся.
    /// </remarks>
    public int? Received { get; init; }

    /// <summary>
    /// Куда сайт переадресовал — другое имя той же зоны; <c>null</c> — никуда.
    /// </summary>
    /// <remarks>
    /// Браузер туда и идёт, и открывается или нет уже там (<see cref="BlockCheck.SameSiteRedirect"/>).
    /// </remarks>
    public string? Moved { get; init; }

    /// <summary>
    /// Адреса имени, которые молчали, пока другой ответил; у прочих стадий пусто.
    /// </summary>
    public IReadOnlyList<string> Silent { get; init; } = [];

    /// <summary>
    /// Скрипты и стили той же зоны, которые стоит докачать: страница
    /// пришла целиком, но слишком мала, чтобы показать заморозку.
    /// </summary>
    /// <remarks>
    /// Пусто у большой страницы, у отказа и у стадий без передачи.
    /// Что с ними делать, решает проба (<see cref="PageAssets"/>).
    /// </remarks>
    public IReadOnlyList<string> Assets { get; init; } = [];

    /// <summary>Сайт объявил HTTP/3 (<c>alt-svc: h3</c>) — браузер пойдёт к нему и по QUIC.</summary>
    public bool OffersHttp3 { get; init; }

    /// <summary>
    /// Вместо страницы пришла проверка на робота с ответом 200: самого сайта проба не видела.
    /// </summary>
    /// <remarks>
    /// Маленькая страница проверки проходит там, где сайт замерзает. 05.11
    /// lolz.team (ddosfilter на 5.196.180.36, маршрут «напрямую»): пробе —
    /// капча «Проверка безопасности» на 1330 Б, трижды «доступен»; браузеру —
    /// заглушка на 370 Б и её скрипт <c>/_dfjs/b.js</c> на 35 132 Б, который
    /// замерзал на 16 092 Б три раза из трёх, а за ним и сам форум. Снимается,
    /// если подресурс той же зоны пришёл целиком и больше порога заморозки:
    /// путь тогда проверен и без страницы.
    /// </remarks>
    public bool BotWall { get; init; }

    public string Describe() => Ok
        ? "ок"
        : Reset ? "RST"
        : Unsupported ? "н/д"
        : Detail is null ? "—" : "нет";
}

/// <summary>Что выяснилось про одну цель.</summary>
public sealed record TargetReport
{
    public required string Host { get; init; }

    /// <summary>Сервис, к которому цель относится; для показа.</summary>
    public string? Service { get; init; }

    public required ProbeOutcome Tcp { get; init; }

    /// <summary>
    /// Рукопожатие: одно, с обеими версиями сразу.
    /// </summary>
    /// <remarks>
    /// Прежде их было два — отдельно 1.2, отдельно 1.3, — и это стоило двух
    /// лишних соединений к каждому имени. Браузер делает одно: предлагает обе
    /// версии и берёт ту, которую выбрала сторона. Так теперь и здесь, а какую
    /// выбрали — сказано в <see cref="Version"/>.
    /// </remarks>
    public required ProbeOutcome Tls { get; init; }

    /// <summary>
    /// Версия, на которой сошлись; пусто, если рукопожатия не вышло.
    /// </summary>
    /// <remarks>
    /// Показывается вместо прежних двух колонок. Одна отвергнутая версия
    /// при другой работающей — это настройка сайта, а не блокировка, и целой
    /// колонки с «н/д» напротив каждого исправного имени она не стоила.
    /// </remarks>
    public string? Version { get; init; }

    public required ProbeOutcome Http { get; init; }

    /// <summary>Идут ли данные после того, как рукопожатие состоялось.</summary>
    public required ProbeOutcome Data { get; init; }

    public required BlockKind Kind { get; init; }

    /// <summary>
    /// Подменён ли ответ DNS.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отдельно от <see cref="Kind"/>, а не ещё одним его значением. Вид
    /// блокировки отвечает на «чем лечится», а подмена — на «тому ли адресу
    /// мы верим»; смешав их, получили бы вердикт, отменяющий сам себя:
    /// «DPI по TLS» при том, что до настоящего сайта мы и не доходили.
    /// </para>
    /// <para>
    /// Ровно так я и ошибся 19.09: мерил QUIC по адресу из подменённого
    /// ответа и получал «QUIC не доходит» при исправном QUIC.
    /// </para>
    /// </remarks>
    public DnsSpoofResult Spoof { get; init; } = DnsSpoofResult.Unknown;

    public IReadOnlyList<string> Addresses { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Адрес, с которым встало соединение; <c>null</c> — не встало ни с одним.
    /// </summary>
    /// <remarks>
    /// Не первый из <see cref="Addresses"/>: проба перебирает адреса, и закрытый
    /// узел виден только по тому, на котором она на деле застряла
    /// (<see cref="Signatures"/>, 14.10 — fandom.com на 172.66.2.166).
    /// </remarks>
    public string? Answered { get; init; }

    /// <summary>
    /// Замер вправду ушёл в туннель — по адресу, в который разрешилось имя.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Замеренный факт, а не вычитанное из правил намерение. Прежде вердикты
    /// про туннель ставились по ответу движка правил — «этому имени положено
    /// идти через VPN», — и никто не проверял, что так и вышло. Разойтись
    /// им легко: пин в hosts бьёт любой резолв, правило могло быть перекрыто
    /// более ранним, а в ветке с honest DNS проба и вовсе берёт настоящие
    /// адреса от 1.1.1.1 и стучится прямо в них, мимо fakeip.
    /// </para>
    /// <para>
    /// Во всех этих случаях измерялось прямое соединение, а подписывалось
    /// оно «туннель не доставил» — то есть человека отправляли чинить трубу,
    /// которой замер не касался.
    /// </para>
    /// </remarks>
    public bool Tunnelled { get; init; }

    /// <summary>
    /// Правила ведут имя в туннель, а замер прошёл мимо него.
    /// </summary>
    /// <remarks>
    /// Само по себе не поломка: так выглядит имя, прибитое в hosts или
    /// перекрытое более ранним правилом. Но вердикт по такому замеру
    /// описывает прямой путь, а не туннель, и об этом надо сказать —
    /// иначе «закрыт полностью» у проксируемого имени читается как беда
    /// подписки.
    /// </remarks>
    public bool ExpectedTunnel { get; init; }

    public bool TunnelMissed => ExpectedTunnel && !Tunnelled;

    /// <summary>
    /// Нейросеть, закрытая по стране (<see cref="CountryClosed"/>), шла мимо туннеля
    /// и не прибита в hosts: первым советом — пин на посредника, VPN — вторым.
    /// </summary>
    /// <remarks>
    /// Пин дешевле VPN: ни трафика подписки, ни подписки вовсе, а посредник
    /// отвечает из-за границы. Порядок — решение владельца 05.11.
    /// </remarks>
    public bool PinFirst { get; init; }

    /// <summary>
    /// Общее имя ECH из записи HTTPS; <c>null</c> — ECH у имени нет или не спрашивали.
    /// </summary>
    /// <remarks>
    /// Спрашивается только у закрытых по TLS и у замёрзших мимо туннеля
    /// (<see cref="EchRecord"/>): у открытых и так всё ясно.
    /// </remarks>
    public string? EchName { get; init; }

    /// <summary>
    /// Приветствие с общим именем ECH тот же адрес принял: в браузере с ECH
    /// имя откроется, хотя проба с настоящим именем закрыта.
    /// </summary>
    public bool EchHelloAccepted { get; init; }

    /// <summary>
    /// Рукопожатие QUIC с тем же адресом; <c>null</c> — не спрашивали.
    /// </summary>
    /// <remarks>
    /// Спрашивается только у открытых по TCP, объявивших HTTP/3: браузер к ним
    /// пойдёт и по QUIC, и молчащий QUIC он ждёт (<see cref="QuicProbe"/>).
    /// На вердикт не влияет — по TCP сайт открывается.
    /// </remarks>
    public ProbeOutcome? Quic { get; init; }

    /// <summary>
    /// Ячейка рукопожатия: версия при успехе, причина отказа при неудаче.
    /// </summary>
    /// <remarks>
    /// Здесь, а не в окне и не в консоли, потому что показывают обе, и
    /// разойдись они — сравнивать два отчёта стало бы нельзя. Ровно так
    /// и вышло за вечер 16.09: четыре расхождения консоли и окна.
    /// </remarks>
    public string DescribeTls() => Tls.Ok ? Version ?? "ок" : Tls.Describe();

    /// <summary>
    /// Ячейка передачи: «нет» только там, где разговор вправду оборвали.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Замер, которого не случилось, и обрыв — разные вещи, а показывались
    /// одинаково. В отчёте 17.09 у <c>whatsapp.net</c> стояло «ДАННЫЕ: нет»
    /// рядом с вердиктом «доступен» и без строки в разделе «ПОЧЕМУ» — читалось
    /// как противоречие самому себе, и владелец про это спрашивал.
    /// </para>
    /// <para>
    /// Вердикт при этом верен: рукопожатие прошло, значит путь до хоста
    /// исправен, а из ответа не пришло ни байта — судить не о чем. Неверна
    /// была ячейка. Теперь в ней «н/с» — не состоялось, — и это ровно то,
    /// что произошло.
    /// </para>
    /// </remarks>
    public string DescribeData() => Data.Ok || Data.Started || Data.Detail is null
        ? Data.Describe()
        : "н/с";

    /// <summary>
    /// Открылся — и проба видела сам сайт, а не проверку на робота перед ним
    /// (<see cref="ProbeOutcome.BotWall"/>).
    /// </summary>
    /// <remarks>
    /// Этим судит подбор маршрута: за проверкой на робота «как есть» не значит
    /// «открывается», и записать путь по такому замеру нельзя.
    /// </remarks>
    public bool Opens => Kind == BlockKind.None && !Data.BotWall;

    /// <summary>Открыт по всем меркам, но видна только проверка на робота.</summary>
    public bool BehindBotWall => Kind == BlockKind.None && Data.BotWall;

    /// <summary>
    /// Цепочка прохождения соединения по шагам: DNS → TCP → TLS → Данные → HTTP
    /// (плюс боковые пробы Порт 80 и QUIC, если они выполнялись).
    /// </summary>
    public IReadOnlyList<ProbeStage> Stages() => ProbeChain.Of(this);

    public string Describe() => Kind switch
    {
        BlockKind.None when Data.BotWall => "за проверкой на робота",
        BlockKind.None => "доступен",
        BlockKind.TlsDpi => "DPI по TLS",
        BlockKind.TunnelFailed => "туннель не доставил",
        BlockKind.ForeignFakeIp => "подменный адрес не от NetZapret",
        BlockKind.RouterFakeIp => "подменный адрес от роутера",
        BlockKind.Stall => "обрыв после рукопожатия",
        BlockKind.HttpsPort => "порт 443 закрыт",
        BlockKind.Full => "закрыт полностью",
        BlockKind.Sinkhole => "адрес-заглушка",

        // Одним словом про два случая: имя не разрешилось вовсе либо
        // разрешилось в адрес, который молчит. Разные они только в подробности
        // под строкой; лечатся оба сменой резолвера, и делить их на два
        // вердикта значило бы предлагать одно и то же дважды.
        BlockKind.Dns => "резолвер даёт нерабочий адрес",
        BlockKind.GeoBlock => "сайт отказывает по стране",
        BlockKind.BrokenCname => "оборванный CNAME",

        // «Сторона не даёт наш TLS» звучало приговором сайту, а замер
        // 2026-09-16 показал обратное: на speedtest.net и i.scdn.co
        // приветствие Chrome принимается там же, где наше отвергают.
        // Значит дело в нашем приветствии, а не в TLS у стороны.
        BlockKind.Handshake => "наше приветствие TLS отвергнуто",
        BlockKind.TlsWhiteOnly => "пропускают только разрешённые имена",
        BlockKind.TlsByAddress => "рукопожатие режут по адресу",
        BlockKind.Forbidden => "сайт отказал, причину не назвал",
        BlockKind.LongHello => "режут длинное приветствие браузера",
        _ => "нет адреса у имени",
    };

    /// <summary>
    /// Ступень для плиток и таблицы проверки: открывается, с ограничениями, нет.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Редизайн 27.10 по макету владельца: человеку нужен ответ «открывается ли»,
    /// а вид блокировки — уже в панели. Здесь, а не в окне: ступень показывают
    /// и плитки, и отбор, и файл отчёта.
    /// </para>
    /// <para>
    /// С ограничениями — то, что в браузере, скорее всего, откроется, но не целиком
    /// или не сразу: заморозка после рукопожатия (страница грузится не вся), отказ
    /// одной пробе без названной страны, закрытое имя с ECH, которое браузер с DoH
    /// откроет, и открытый по TCP сайт с молчащим QUIC — браузер ждёт его
    /// и подвисает (YouTube, 15.10).
    /// </para>
    /// </remarks>
    public Reach Reach => Kind switch
    {
        BlockKind.None when Data.BotWall => Reach.Unknown,
        BlockKind.None => Quic is { Ok: false } ? Reach.Limited : Reach.Open,
        BlockKind.NoAddress or BlockKind.Handshake => Reach.Unknown,
        BlockKind.Stall or BlockKind.Forbidden => Reach.Limited,
        BlockKind.TlsDpi when EchHelloAccepted => Reach.Limited,
        _ => Reach.Closed,
    };

    /// <summary>
    /// Вердикт двумя-тремя словами — для колонки «Почему»; <c>null</c> — сказать нечего.
    /// </summary>
    /// <remarks>
    /// Полный вердикт (<see cref="Describe"/>) в колонку не влезал: «обрыв после
    /// рукопожатия» переносился, и строка таблицы выходила выше соседних.
    /// </remarks>
    public string? Brief() =>
        Spoof.Spoofed ? "подмена DNS"
        : Kind == BlockKind.TlsDpi && EchHelloAccepted ? "откроется с ECH"
        : Kind switch
        {
            BlockKind.None when Data.BotWall => "проверка на робота",
            BlockKind.None => Quic is { Ok: false } ? "QUIC молчит" : null,
            BlockKind.TlsDpi => "DPI по TLS",
            BlockKind.TunnelFailed => "туннель не довёз",
            BlockKind.ForeignFakeIp => "чужой VPN",
            BlockKind.RouterFakeIp => "подмена роутера",
            BlockKind.Stall => "заморозка",
            BlockKind.HttpsPort => "порт 443 закрыт",
            BlockKind.Full => "закрыт полностью",
            BlockKind.Sinkhole => "заглушка",
            BlockKind.Dns => "резолвер",
            BlockKind.GeoBlock => "отказ по стране",
            BlockKind.BrokenCname => "оборван CNAME",
            BlockKind.Handshake => "не наш TLS",
            BlockKind.TlsWhiteOnly => "белый список",
            BlockKind.TlsByAddress => "режут по адресу",
            BlockKind.Forbidden => "отказ пробе",
            BlockKind.LongHello => "режут длинное",
            _ => "нет адреса",
        };

    /// <summary>Нужно ли вообще о нём говорить в итоге.</summary>
    /// <remarks>
    /// Имя без адреса — свойство списка, а не сети: советовать по нему
    /// нечего, и в перечне закрытого оно только сбивает.
    /// </remarks>
    public bool Actionable => Kind is not (BlockKind.None or BlockKind.NoAddress or BlockKind.Handshake);

    /// <summary>
    /// Отчего именно вердикт таков — словами той пробы, что его решила.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Берётся стадия, а не первая непустая деталь. Прежде выбиралась первая,
    /// и у имени с убитым рукопожатием в отчёт попадал рассказ про удавшийся
    /// TCP — то есть про то, что как раз сработало. Читать это было
    /// невозможно: строка объясняла не ту стадию, на которой сломалось.
    /// </para>
    /// <para>
    /// Время добавляется к отказам рукопожатия: полсекунды и полные четыре —
    /// это разные поломки. Быстрый отказ означает ответ, четыре секунды —
    /// тишину, а тишина и есть почерк отбрасывания.
    /// </para>
    /// </remarks>
    public string? Why
    {
        get
        {
            var decisive = Kind switch
            {
                BlockKind.None when Data.BotWall => Data,
                BlockKind.None => null,
                BlockKind.GeoBlock or BlockKind.Forbidden or BlockKind.Stall => Data,
                BlockKind.TlsDpi or BlockKind.Handshake or BlockKind.TlsWhiteOnly or BlockKind.TlsByAddress
                    or BlockKind.LongHello => Tls,
                BlockKind.HttpsPort or BlockKind.Full or BlockKind.Dns
                    or BlockKind.Sinkhole or BlockKind.BrokenCname => Tcp,
                BlockKind.TunnelFailed or BlockKind.ForeignFakeIp or BlockKind.RouterFakeIp
                    => Data.Detail is not null ? Data : Tls,
                _ => null,
            };

            if (decisive?.Detail is not { Length: > 0 } detail)
                return null;

            // Время приписывается только там, где сторона ответила: обрыв
            // и отказ согласования сами по себе не говорят, быстро это было
            // или на исходе срока, а разница тут и есть весь смысл.
            //
            // К истёкшему ожиданию не приписывается: оно и так названо
            // словами — «нет ответа за 4 с», — и вторая цифра рядом
            // повторяла то же самое: «нет ответа за 4 с, …, 4,0 с».
            return (decisive.Reset || decisive.Unsupported) && decisive.Elapsed > TimeSpan.Zero
                ? $"{detail}, {decisive.Elapsed.TotalSeconds:0.0} с"
                : detail;
        }
    }

    /// <summary>
    /// Чем лечится.
    /// </summary>
    /// <remarks>
    /// Десинк работает с рукопожатием TLS: если рвут именно его, подмена
    /// пакетов помогает. Если же не отвечает ничего, включая обычный HTTP,
    /// значит закрыт сам маршрут до хоста, и вмешательство в рукопожатие
    /// бессмысленно — остаётся туннель.
    /// </remarks>
    public string Remedy() => Kind switch
    {
        BlockKind.None when Data.BotWall => "открыть в браузере: грузится целиком — ничего не нужно, "
            + "встаёт на полпути (без стилей, без картинок) — другой маршрут: «десинк» или «через VPN»",
        BlockKind.None => "ничего не нужно",
        BlockKind.TlsDpi => "десинк",
        BlockKind.TunnelFailed => "другой сервер подписки — десинк тут ни при чём",
        BlockKind.ForeignFakeIp => "закрыть другой VPN-клиент или выключить в нём TUN",
        BlockKind.RouterFakeIp => "на роутере (Podkop и подобные): поднять в нём VPN либо выключить подмену DNS — "
            + "десинк на ПК тут ни при чём",
        BlockKind.Stall => "другой рецепт десинка, иначе VPN",
        BlockKind.HttpsPort => "только VPN",
        BlockKind.Full => "только VPN",
        BlockKind.Sinkhole => "только VPN",
        // Адрес даёт либо резолвер, либо пин в hosts — и тогда смена резолвера
        // не поможет: в отчёте 27.10 оба таких имени (notion.so, elevenlabs.io)
        // были прибиты.
        BlockKind.Dns => "свой DNS, а прибитое в hosts — снять пин",
        BlockKind.GeoBlock when PinFirst => "пин на посредника («Маршруты» → путь маршрута → «Пин посредника»), "
            + "не нашёлся рабочий — VPN с выходом не в России; десинк не поможет",
        BlockKind.GeoBlock => "только VPN — десинк не поможет",
        BlockKind.BrokenCname => "подставить адрес",
        // Браузеру этот сайт открывается: у него приветствие TLS другое
        // по составу — с GREASE, с расширениями, которых SChannel не шлёт
        // вовсе. Замерено 2026-09-16 на speedtest.net и i.scdn.co.
        BlockKind.Handshake => "ничего не нужно — в браузере откроется",
        BlockKind.TlsWhiteOnly => "рецепт с подделкой разрешённого имени (наложение 4pda), иначе VPN",
        BlockKind.TlsByAddress => "другой адрес того же CDN или VPN — десинк по имени не поможет",
        BlockKind.Forbidden => "открыть в браузере: открывается — ничего не нужно, отказ и там — VPN",
        BlockKind.LongHello => "запасной адрес Cloudflare в hosts («Сайт не открывается?» пробует его сам) или десинк, иначе VPN",
        _ => "ничего — у имени нет адреса",
    };

    /// <summary>
    /// Чем лечится — несколькими словами, для итога проверки.
    /// </summary>
    /// <remarks>
    /// Итог перечисляет виды блокировок разом, и полный совет у каждого
    /// превращал его в стену текста (жалоба владельца 08.11). Полный
    /// (<see cref="Remedy"/>) остаётся в панели имени и в «Сайт не открывается?».
    /// </remarks>
    public string RemedyBrief() => Kind switch
    {
        BlockKind.None when Data.BotWall => "открыть в браузере",
        BlockKind.None => "ничего",
        BlockKind.TlsDpi => "десинк",
        BlockKind.TunnelFailed => "другой сервер подписки",
        BlockKind.ForeignFakeIp => "закрыть другой VPN-клиент",
        BlockKind.RouterFakeIp => "выключить подмену DNS на роутере",
        BlockKind.Stall => "другой рецепт десинка или VPN",
        BlockKind.HttpsPort or BlockKind.Full or BlockKind.Sinkhole => "только VPN",
        BlockKind.Dns => "другой DNS или снять пин",
        BlockKind.GeoBlock when PinFirst => "пин на посредника или VPN не в России",
        BlockKind.GeoBlock => "VPN с выходом не в России",
        BlockKind.BrokenCname => "подставить адрес",
        BlockKind.Handshake => "ничего — в браузере откроется",
        BlockKind.TlsWhiteOnly => "рецепт с разрешённым именем или VPN",
        BlockKind.TlsByAddress => "другой адрес того же CDN или VPN",
        BlockKind.Forbidden => "открыть в браузере, отказ и там — VPN",
        BlockKind.LongHello => "запасной адрес Cloudflare или VPN",
        _ => "ничего",
    };
}

/// <summary>Что вообще умеет эта сеть.</summary>
public sealed record NetworkBaseline
{
    public required bool Tls { get; init; }
    public required bool Http { get; init; }
    public required bool Doh { get; init; }
    public required bool Icmp { get; init; }
    public required bool IpV6 { get; init; }
}

/// <summary>
/// Измеряет, что и как закрыто в этой сети.
/// </summary>
/// <remarks>
/// <para>
/// Отвечает на вопрос «чем лечить», а не только «работает ли». Различие
/// в почерке: обрыв на рукопожатии TLS при живом TCP означает DPI, который
/// разбирает SNI, — с таким справляется десинк. Молчание по всем протоколам
/// означает закрытый маршрут, и десинку там делать нечего.
/// </para>
/// <para>
/// Проверка идёт по настоящим соединениям, а не по спискам блокировок:
/// списки говорят, что должно быть закрыто, а нас интересует, что закрыто
/// у этого человека на этом операторе сегодня.
/// </para>
/// </remarks>
public static class BlockCheck
{
    /// <summary>
    /// Сколько ждать ответа на одну пробу.
    /// </summary>
    /// <remarks>
    /// Было шесть секунд, стало четыре. Проверка идёт по сорока с лишним
    /// целям, каждая неудача повторяется, и на каждой лишней секунде набегает
    /// больше минуты общего ожидания. Четырёх достаточно: закрытое молчит
    /// вовсе, а открытое отвечает за десятые доли.
    /// </remarks>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Сколько ждать очередной порции данных, прежде чем счесть поток замершим.
    /// </summary>
    /// <remarks>
    /// Отсчёт идёт от последнего полученного байта, а не от начала. Медленная
    /// страница успевает подавать признаки жизни и проверку проходит; убитый
    /// поток замолкает совсем, и это видно за три секунды.
    /// </remarks>
    private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Сколько данных считать достаточным доказательством, что поток идёт.
    /// </summary>
    /// <remarks>
    /// Больше качать незачем: если четверть мегабайта прошла, дело не в сети.
    /// Порог заодно ограничивает трафик самой проверки — она ходит по всему
    /// справочнику, и тянуть страницы целиком было бы расточительно.
    /// </remarks>
    private const int EnoughBytes = 256 * 1024;

    /// <summary>Нейтральное чужое имя — для пробы «режут имя или адрес».</summary>
    /// <remarks>
    /// Ни у кого не заблокировано и в белые списки облаков не входит: у 7tv
    /// с ним приветствие замерзало там же, где со своим (замер 19.10). dpi-ch
    /// берёт cf.com и google.com (вики zapret.moe, «Инспекторы ТСПУ»), но
    /// популярное имя само может стоять в белом списке, и проба спутала бы
    /// «режут это имя» с «пропускают только разрешённые».
    /// </remarks>
    public const string NameProbeNeutral = "example.com";

    /// <summary>Разрешённое имя — им же подделывает приветствие наш рецепт для белых списков.</summary>
    /// <remarks>
    /// У 7tv на Hetzner с приветствием 4pda.to ответ шёл целиком (замер 19.10),
    /// и это же имя в рецепте «Наложение приветствием 4pda» и секции «Hetzner TCP»:
    /// прошло с ним — у рецепта есть шанс.
    /// </remarks>
    public const string NameProbeAllowed = "4pda.to";

    /// <summary>
    /// Выясняет, что доступно в принципе.
    /// </summary>
    /// <remarks>
    /// Без этого выводы поплывут: недоступный ICMP легко принять за блокировку,
    /// а отсутствие IPv6 — за подмену адресов. Сперва отделяем свойства сети
    /// от следов вмешательства.
    /// </remarks>
    public static async Task<NetworkBaseline> MeasureBaselineAsync(CancellationToken cancellationToken)
    {
        var tls = await TlsAsync("www.google.com", SslProtocols.None, cancellationToken);
        var http = await HttpAsync("www.google.com", cancellationToken);

        var doh = await DnsSurvey.DohQueryAsync(
            "1.1.1.1", "1.1.1.1", "/dns-query", "example.com", DnsWire.TypeA, nic: null, cancellationToken);

        bool icmp;
        try
        {
            using var ping = new System.Net.NetworkInformation.Ping();
            var reply = await ping.SendPingAsync("1.1.1.1", (int)Timeout.TotalMilliseconds);
            icmp = reply.Status == System.Net.NetworkInformation.IPStatus.Success;
        }
        catch (Exception)
        {
            icmp = false;
        }

        bool ipv6;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync("ipv6.google.com", cancellationToken);
            ipv6 = addresses.Any(a => a.AddressFamily == AddressFamily.InterNetworkV6)
                && await TcpAsync("ipv6.google.com", 443, AddressFamily.InterNetworkV6, cancellationToken) is { Ok: true };
        }
        catch (Exception)
        {
            ipv6 = false;
        }

        return new NetworkBaseline
        {
            Tls = tls.Ok,
            Http = http.Ok,
            Doh = doh is { Code: 0, Addresses.Count: > 0 },
            Icmp = icmp,
            IpV6 = ipv6,
        };
    }

    /// <summary>
    /// Проверяет цель одной пробой.
    /// </summary>
    /// <remarks>
    /// <para>
    /// До 03.11 неудача пробовалась трижды: второй заход здесь же и третий —
    /// «в тишине», по одному, после всего прогона. Повторы ловили разовый
    /// таймаут и тесноту: <c>updates.discord.com</c> однажды вышел закрытым
    /// полностью и при повторе — доступным, <c>whatsapp.net</c> в прогоне
    /// на 71 имя — закрытым, а на четыре — доступным. Но платили за них
    /// закрытые, и дорого: замер 19.10 на 166 именах — 74 с перепроверки
    /// из 178, вердикт сменился у одного имени из восьми. С тех пор пробы
    /// идут по восемь, а не по семьдесят, и решено мерить один раз.
    /// </para>
    /// <para>
    /// Цена решения: разовый таймаут теперь сразу становится вердиктом.
    /// </para>
    /// </remarks>
    /// <param name="throughTunnel">
    /// Имя заведено в туннель — тогда вердикты про DPI к нему неприменимы.
    /// </param>
    public static async Task<TargetReport> CheckAsync(
        string host,
        string? service,
        CancellationToken cancellationToken,
        bool throughTunnel = false)
    {
        var report = await ProbeAsync(host, service, cancellationToken, throughTunnel);

        return report.Kind == BlockKind.None ? report : await NamesAsync(report, cancellationToken);
    }

    /// <summary>
    /// Одна проба с портов пробы (<see cref="ProbePorts"/>) — для пробного winws2 с рецептом.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Соединения — только с портов пробы: их перехватывает пробный winws2,
    /// а основной не трогает (подбор маршрута, 27.10). Те же стадии, что у
    /// обычной пробы, — TCP, рукопожатие, передача с заморозкой и подресурсами:
    /// рецепт должен довести до страницы, а не только до рукопожатия.
    /// </para>
    /// <para>
    /// Без переспроса браузерным приветствием, ECH, QUIC, чужих имён и сверок
    /// через DoH: вопрос один — открывается ли имя с этим рецептом, а каждая
    /// лишняя проба стоила бы секунд на каждом рецепте подбора.
    /// </para>
    /// </remarks>
    public static async Task<TargetReport> TrialAsync(string host, CancellationToken cancellationToken)
    {
        using var ports = ProbePorts.Use();

        return await ProbeAsync(host, null, cancellationToken, throughTunnel: false, trial: true);
    }

    /// <summary>
    /// Проба мимо туннеля — через физический адаптер и по настоящему адресу.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Кнопки «Десинк» и «Напрямую» в панели проверки блокировок (владелец 27.10):
    /// обычная проба идёт тем путём, каким имя ведут правила, и про имя «через VPN»
    /// не скажет, открылось бы оно без VPN. Здесь соединения привязаны к адаптеру
    /// с маршрутом по умолчанию (<see cref="ProbePorts.Through"/>), а подставной
    /// адрес движка заменён ответом DoH.
    /// </para>
    /// <para>
    /// <paramref name="desync"/> — с обычных портов: десинк обрабатывает соединение,
    /// как любое прямое, — секцией пресета по имени, а щит пропускает имена
    /// «напрямую». Без него — с портов пробы, которые основной winws2 не перехватывает
    /// (<see cref="ProbePorts"/>): видно то, что режет сама сеть. Десинк старой сборки
    /// порты пробы перехватывает — это проверяет вызывающий.
    /// </para>
    /// <para>
    /// Стадии те же, что у пробы рецепта (<see cref="TrialAsync"/>), без переспросов:
    /// они открывают соединения мимо общего конструктора и ушли бы в туннель.
    /// </para>
    /// </remarks>
    public static async Task<TargetReport> ProbeAroundTunnelAsync(
        string host,
        string? service,
        bool desync,
        CancellationToken cancellationToken)
    {
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());
        using var ports = desync ? null : ProbePorts.Use();

        return await ProbeAsync(host, service, cancellationToken, throughTunnel: false, trial: true, honestDns: true);
    }

    /// <summary>
    /// Уточняет «DPI по TLS» пробой с чужим именем на тот же адрес.
    /// </summary>
    /// <remarks>
    /// <para>
    /// «Рукопожатие рвётся» лечится тремя разными способами, и выбор решает
    /// одна проба (вики zapret.moe, «Инспекторы ТСПУ», 27.10): с чужим именем
    /// проходит — режут имя, это десинк; рвётся с любым — режут адрес, это
    /// другой адрес или туннель; проходит только с разрешённым — подсеть под
    /// белым списком, это подделка разрешённого имени. dpi-ch делает так же:
    /// при отказе повторяет рукопожатие с чужими именами.
    /// </para>
    /// <para>
    /// Тем же браузерным приветствием, каким уже спрошено своё имя
    /// (<see cref="AskBrowserHelloAsync"/>), — сравнение отличается только именем.
    /// Только по окончательному вердикту: у закрытого имени две пробы, и чужие
    /// имена в каждой стоили бы до восьми секунд вдвое.
    /// </para>
    /// </remarks>
    private static async Task<TargetReport> NamesAsync(TargetReport report, CancellationToken cancellationToken)
    {
        // С общим именем ECH тот же адрес уже ответил — это и была проба
        // с чужим именем, и ответ известен: режут своё.
        if (report.Kind != BlockKind.TlsDpi || report.Tunnelled || report.EchHelloAccepted
            || !IPAddress.TryParse(report.Answered, out var via))
        {
            return report;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var (kind, said) = await AskNamesAsync(
            name => BrowserHello.AskAsync(via, name, Timeout, cancellationToken));

        // Чужие имена спрошены длинным приветствием и не прошли — «режут адрес».
        // Но если короткое с тем же чужим именем проходит, режут не адрес, а длину
        // (BlockKind.LongHello), и совет «только VPN» был бы неверен.
        if (kind == BlockKind.TlsByAddress && CloudflareNet.Contains(via)
            && await BrowserHello.AskAsync(via, NameProbeNeutral, Timeout, cancellationToken, compact: true) is var brief
            && Reached(brief))
        {
            return report with
            {
                Kind = BlockKind.LongHello,
                Tls = report.Tls with { Detail = Join(report.Tls.Detail, $"{said}; {ShortPassed}") },
            };
        }

        return report with
        {
            Kind = kind,
            Tls = report.Tls with { Detail = report.Tls.Detail is { Length: > 0 } before ? $"{before}; {said}" : said },
        };
    }

    private const string ShortPassed =
        "с " + NameProbeNeutral + " приветствие без постквантового ключа, одним пакетом, принято, "
        + "а с ключом, двумя пакетами, — нет: режут длину, а не имя";

    private static string Join(string? before, string said) =>
        before is { Length: > 0 } ? $"{before}; {said}" : said;

    /// <summary>
    /// Пройдёт ли браузерное приветствие там, где прошло системное; режут длину — что сказать.
    /// <c>null</c> — длинное прошло, или режут не длину.
    /// </summary>
    /// <remarks>
    /// Длину судит чужое имя, а не своё. Своё под десинком проходит через раз:
    /// 05.11 obsidian.md на 104.26.1.147 через десинк — длинное 1 из 4, короткое
    /// 2 из 4, а мимо десинка 0 из 4 оба (режут имя; example.com там же — 4 из 4
    /// любой длины). Первая версия судила своим именем и по одной удаче короткого
    /// назвала obsidian.md «режут длинное» — ложно. Блок 29.10 резал длинное
    /// на подсети с любым именем, значит, его почерк — чужое имя: длинное
    /// не проходит, короткое проходит.
    /// </remarks>
    private static async Task<string?> LongHelloCutAsync(IPAddress via, string host, CancellationToken cancellationToken)
    {
        var full = await BrowserHello.AskAsync(via, host, Timeout, cancellationToken);

        if (Reached(full))
            return null;

        var neutral = await BrowserHello.AskAsync(via, NameProbeNeutral, Timeout, cancellationToken);

        if (Reached(neutral))
            return null;

        var brief = await BrowserHello.AskAsync(via, NameProbeNeutral, Timeout, cancellationToken, compact: true);

        return Reached(brief)
            ? $"браузерное приветствие с постквантовым ключом не прошло ({full.Detail}); {ShortPassed}"
            : null;
    }

    /// <summary>
    /// Проба имени на заданном адресе — для подбора запасного адреса Cloudflare.
    /// </summary>
    /// <remarks>
    /// Те же стадии, что у обычной пробы (одно соединение: TCP, рукопожатие, ответ),
    /// и та же сверка длинного приветствия: запасной адрес годится, только если
    /// откроется и в браузере. Восьмидесятый порт не спрашивается — закрыт ли
    /// маршрут, здесь неважно, адрес либо годится, либо нет.
    /// </remarks>
    public static async Task<TargetReport> CheckAtAsync(string host, IPAddress address, CancellationToken cancellationToken)
    {
        var walk = await WalkAsync(host, [address], cancellationToken);
        var tls = walk.Tls;
        var kind = Classify(walk.Tcp, tls, Failed(null), walk.Data);

        if (kind == BlockKind.None && CloudflareNet.Contains(address)
            && await LongHelloCutAsync(address, host, cancellationToken) is { } cut)
        {
            kind = BlockKind.LongHello;
            tls = tls with { Detail = cut };
        }

        return new TargetReport
        {
            Host = host,
            Tcp = walk.Tcp,
            Tls = tls,
            Version = walk.Version,
            Http = Failed(null),
            Data = walk.Data,
            Kind = kind,
            Spoof = walk.Spoof,
            Addresses = [address.ToString()],
            Answered = address.ToString(),
        };
    }

    /// <summary>
    /// Первый адрес, если все адреса имени — домашние или петля; <c>null</c> — есть публичный или нет никакого.
    /// </summary>
    internal static string? PrivateOnly(IReadOnlyCollection<string> addresses)
    {
        var parsed = addresses.Select(text => IPAddress.TryParse(text, out var address) ? address : null).ToList();

        return parsed.Count > 0 && parsed.All(a => a is not null && (DnsSpoof.IsPrivate(a) || DnsSpoof.IsSinkhole(a)))
            ? parsed[0]!.ToString()
            : null;
    }

    /// <summary>Спрашивает адрес чужими именами и судит по ответам.</summary>
    /// <remarks>
    /// Разрешённое прошло, а нейтральное — нет: прежде чем звать подсеть белым
    /// списком, нейтральное спрашивается ещё раз. Ответ на разрешённое уже
    /// доказал, что адрес жив в эту секунду, так что повтор стоит до трёх секунд
    /// и только в этой ветке. 27.10 22:20 obsidian.md на 104.26.1.147 вышел
    /// «пропускают только разрешённые имена» по одному молчанию example.com,
    /// а следом мимо десинка и через него example.com на том же адресе принят
    /// 7 из 7 — и после четырёх заглушённых obsidian.md подряд, как в проверке.
    /// </remarks>
    internal static async Task<(BlockKind Kind, string Said)> AskNamesAsync(Func<string, Task<HelloResult>> ask)
    {
        var neutral = await ask(NameProbeNeutral);

        HelloResult? allowed = Reached(neutral) ? null : await ask(NameProbeAllowed);

        if (allowed is { } white && Reached(white))
            neutral = await ask(NameProbeNeutral);

        return ByNames(neutral, allowed);
    }

    /// <summary>Дошло ли приветствие до стороны: ответ словами — тоже ответ.</summary>
    /// <remarks>
    /// Отказ alert'ом засчитывается как дошедший, как в «ТСПУ Probe» (вики):
    /// сервер, не знающий имени, отвечает alert'ом, а фильтр — молчанием
    /// или обрывом.
    /// </remarks>
    internal static bool Reached(HelloResult answer) => answer.Answer is HelloAnswer.Accepted or HelloAnswer.Refused;

    /// <summary>
    /// Вердикт по ответам на приветствия с чужими именами; <paramref name="allowed"/>
    /// не спрашивали, если нейтральное дошло.
    /// </summary>
    /// <remarks>
    /// Закрытие без единого слова по адресу не судит: так закрывает и сервер,
    /// не знающий имени (вики: «сервер сам отвергает чужое имя»). Тогда вердикт
    /// остаётся прежним — неизвестное не выдаётся за блок по адресу.
    /// </remarks>
    internal static (BlockKind Kind, string Said) ByNames(HelloResult neutral, HelloResult? allowed)
    {
        if (Reached(neutral))
        {
            return (BlockKind.TlsDpi,
                $"с чужим именем {NameProbeNeutral} тот же адрес отвечает — режут именно это имя");
        }

        if (allowed is { } white && Reached(white))
        {
            return (BlockKind.TlsWhiteOnly,
                $"с {NameProbeNeutral} адрес молчит, с {NameProbeAllowed} отвечает — пропускают только разрешённые имена");
        }

        if (neutral.Detail == BrowserHello.ClosedSilently || allowed?.Detail == BrowserHello.ClosedSilently)
        {
            return (BlockKind.TlsDpi,
                "чужие имена тоже не прошли, но сторона закрывает молча — режут ли адрес, отсюда не видно");
        }

        return (BlockKind.TlsByAddress,
            $"ни с {NameProbeNeutral}, ни с {NameProbeAllowed} адрес не отвечает — режут адрес, а не имя");
    }

    /// <summary>
    /// Меряет имя нарочно через туннель, чем бы его ни вели правила.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отвечает на вопрос, которого прямая проба не задаёт: «поможет ли этому
    /// имени VPN». Прежде он решался догадкой — лесенка в советах предлагала
    /// ступень по виду блокировки, — а теперь его можно померить.
    /// </para>
    /// <para>
    /// Стадии те же и тем же кодом: разойдись прямой и туннельный замеры
    /// реализацией, сравнивать их было бы нельзя. Разница ровно одна —
    /// соединение открывает служебный вход, и потому <see cref="TargetReport
    /// .Tunnelled"/> здесь не вычисляется, а known: мы сами туда и отправили.
    /// </para>
    /// <para>
    /// Адресов в отчёте нет намеренно. Имя разрешает сам движок на своей
    /// стороне, и назвать адрес мы не можем — а выдумать его значило бы
    /// показать не тот, по которому шёл замер.
    /// </para>
    /// </remarks>
    /// <param name="port">Порт служебного входа <c>health-in</c>.</param>
    public static async Task<TargetReport> ProbeThroughTunnelAsync(
        string host,
        string? service,
        int port,
        CancellationToken cancellationToken)
    {
        var walk = await WalkAsync(host, [], cancellationToken, through: port);

        return new TargetReport
        {
            Host = host,
            Service = service,
            Tcp = walk.Tcp,
            Tls = walk.Tls,
            Version = walk.Version,

            // Восьмидесятый через туннель не спрашиваем: он различает закрытый
            // маршрут и вмешательство в рукопожатие, а внутри туннеля ни то,
            // ни другое от нашего оператора не зависит.
            Http = Failed(null),
            Data = walk.Data,
            Kind = Classify(walk.Tcp, walk.Tls, Failed(null), walk.Data, throughTunnel: true),
            Spoof = walk.Spoof,
            Tunnelled = true,
            ExpectedTunnel = true,
        };
    }

    /// <summary>
    /// Кто выдал подменный адрес, когда нашего TUN нет.
    /// </summary>
    /// <remarks>
    /// Чужой туннель на машине — его клиент. Нет и чужого — адрес пришёл
    /// снаружи, от резолвера роутера: на самой машине подменному адресу
    /// без TUN деваться некуда.
    /// </remarks>
    /// <param name="foreignTunnels">Поднятые туннели, кроме нашего (<see cref="NetZapret.Core.Diagnostics.OtherVpnScan.Tunnels"/>).</param>
    public static BlockKind FakeIpSource(IReadOnlyList<NetZapret.Core.Diagnostics.OtherTunnel> foreignTunnels) =>
        foreignTunnels.Count > 0 ? BlockKind.ForeignFakeIp : BlockKind.RouterFakeIp;

    /// <param name="followed">Это уже имя из переадресации — дальше не идти.</param>
    /// <param name="trial">Проба рецепта (<see cref="TrialAsync"/>): только стадии, без лишних вопросов.</param>
    /// <param name="honestDns">Подставной адрес движка заменить ответом DoH (<see cref="ProbeAroundTunnelAsync"/>).</param>
    private static async Task<TargetReport> ProbeAsync(
        string host,
        string? service,
        CancellationToken cancellationToken,
        bool throughTunnel,
        bool followed = false,
        bool trial = false,
        bool honestDns = false)
    {
        IPAddress[] addresses;

        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        }
        catch (Exception)
        {
            addresses = [];
        }

        // Имени «через VPN» система отдаёт подставной адрес движка: соединение
        // по нему ушло бы в туннель, какой бы адаптер ни выбрали. Настоящий — у DoH,
        // как в окне рецептов (3064bee).
        if (honestDns && addresses.Any(a => TunnelHealth.IsFakeIp(a)))
        {
            addresses = (await DohResolveAsync(host, cancellationToken))
                .Select(IPAddress.Parse)
                .ToArray();
        }

        if (addresses.All(a => a.AddressFamily != AddressFamily.InterNetwork))
        {
            // Спрашиваем у DoH, прежде чем объявить, что адреса нет. Иначе
            // два разных случая сливаются в один: у akamai.net записи A нет
            // ни у кого, и лечить там нечего, а вот имя, которое честный
            // резолвер разрешает, а системный нет, — это отказ, и решается
            // он сменой резолвера.
            var honest = await DohResolveAsync(host, cancellationToken);

            if (honest.Count > 0)
            {
                return new TargetReport
                {
                    Host = host,
                    Service = service,
                    Tcp = Failed("системный DNS не разрешает имя"),
                    Tls = Failed(null),
                    Http = Failed(null),
                    Data = Failed(null),
                    Kind = BlockKind.Dns,
                    Addresses = honest.Take(3).ToList(),

                    // Имя не разрешилось вовсе — соединения не было, и путь
                    // ему взяться неоткуда. Правило при этом называется:
                    // по нему видно, чего от имени ждали.
                    Tunnelled = false,
                    ExpectedTunnel = throughTunnel,
                };
            }

            // Адреса нет ни у кого — и вот тут решает CNAME. Если имя ведёт
            // на другое, значит на него ссылаются и ждут ответа, а цепочка
            // оборвана: это поломка. Если же не ведёт никуда, перед нами
            // просто маркер зоны вроде akamai.net, и лечить нечего.
            var alias = await DohCanonicalNameAsync(host, cancellationToken);

            return new TargetReport
            {
                Host = host,
                Service = service,
                Tcp = Failed(alias is null
                    ? "записи A нет"
                    : $"ведёт на {alias}, а у того адреса нет"),
                Tls = Failed(null),
                Http = Failed(null),
                Data = Failed(null),
                Kind = alias is null ? BlockKind.NoAddress : BlockKind.BrokenCname,
                Tunnelled = false,
                ExpectedTunnel = throughTunnel,
            };
        }

        // Заглушка распознаётся до всяких проб: стучаться в 127.0.0.1 и потом
        // объявлять хост закрытым — значит назвать чужой отказ своим.
        var real = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList();

        if (real.All(IsStub))
        {
            return new TargetReport
            {
                Host = host,
                Service = service,
                Tcp = Failed($"адрес-заглушка {real[0]}"),
                Tls = Failed(null),
                Http = Failed(null),
                Data = Failed(null),
                Kind = BlockKind.Sinkhole,

                // Тот же вердикт и полем: иначе отчёт знал бы о заглушке
                // дважды и говорил бы об этом по-разному — Kind называет
                // её, а Spoof молчал бы «не выяснено».
                Spoof = DnsSpoof.Judge(host, real, certificate: null),

                Addresses = real.Select(a => a.ToString()).Take(3).ToList(),

                // Заглушка — это настоящий адрес, пусть и негодный: fakeip
                // он не является, и соединение по нему пошло бы напрямую.
                Tunnelled = false,
                ExpectedTunnel = throughTunnel,
            };
        }

        // Через туннель или мимо — решает адрес, в который разрешилось имя,
        // а не правило. Fakeip выдаётся только тем именам, которые движок
        // заводит в туннель, и это единственный признак, видный снаружи:
        // настоящий адрес означает, что соединение пойдёт напрямую, какое бы
        // правило на имя ни стояло.
        //
        // Прежде сюда приходило намерение из правил, и всякий раз, когда
        // они расходились с делом — пин в hosts, перекрытое правило, честный
        // резолвер вместо fakeip, — прямое соединение получало вердикт
        // «туннель не доставил».
        bool viaTunnel = real.Any(a => TunnelHealth.IsFakeIp(a));

        // Одно соединение на все стадии: TCP, рукопожатие и передача идут
        // по нему подряд, как у браузера.
        var walk = await WalkAsync(host, real, cancellationToken);
        var (answered, tcp, tls, data) = (walk.Answered, walk.Tcp, walk.Tls, walk.Data);

        // Объявление HTTP/3 — у страницы, а не у подресурса: его докачка ниже
        // заменит исход передачи.
        bool offersHttp3 = data.OffersHttp3;

        // Страница прошла, но была мала для заморозки — за ней докачивается
        // её скрипт или стиль, как сделал бы браузер (PageAssets).
        if (data.Assets.Count > 0)
            data = await WeighAssetsAsync(host, answered, real, data, cancellationToken);

        // Восьмидесятый порт спрашивается только тогда, когда не встал 443,
        // и лишь затем, чтобы отличить закрытый маршрут от вмешательства
        // в рукопожатие. Больше он не значит ничего: разбор вердикта смотрит
        // на него ровно в одной ветке — той, где TCP на 443 не поднялся.
        //
        // Прежде его спрашивали всегда, и это стоило дважды. Во времени:
        // современные сайты на восьмидесятом не отвечают, и каждая цель
        // с закрытым портом съедала полный срок ожидания — четыре секунды,
        // а с повтором восемь, и так на сотне с лишним имён.
        //
        // И в понятности, что хуже. В строке стояло «HTTP: RST» рядом
        // с вердиктом «доступен», и это читалось как противоречие самому
        // себе, хотя было правдой: сайт жив, просто незашифрованный порт
        // у него закрыт — как и положено.
        var http = tcp.Ok ? Failed(null) : await HttpAsync(host, cancellationToken, real, answered);

        // Отвергнутое рукопожатие спрашивается второй раз — приветствием
        // по образцу браузера. Это единственное место, где проба открывает
        // второе соединение, и открывает она его только там, где первое
        // уже провалилось.
        if (!tls.Ok && tcp.Ok && answered is not null && !trial)
            tls = await AskBrowserHelloAsync(tls, answered, host, cancellationToken);

        // Разбор идёт по замеренному пути, а не по обещанному правилами.
        var kind = Classify(tcp, tls, http, data, viaTunnel);

        // Подменный адрес, а нашего TUN нет — его выдал чужой клиент,
        // и судить по такому замеру ни о туннеле, ни о сайте нельзя.
        if (viaTunnel && kind != BlockKind.None && !TunnelHealth.OwnTunnelUp())
            kind = FakeIpSource(NetZapret.Core.Diagnostics.OtherVpnScan.Tunnels(new SingBoxOptions().TunInterfaceName));

        // Системное приветствие прошло — а браузерное, длинное, пройдёт ли?
        // Только у Cloudflare: там его и резали (BlockKind.LongHello).
        if (kind == BlockKind.None && !viaTunnel && !trial && answered is not null && CloudflareNet.Contains(answered)
            && await LongHelloCutAsync(answered, host, cancellationToken) is { } cut)
        {
            kind = BlockKind.LongHello;
            tls = tls with { Detail = cut };
        }

        var shown = real.Select(a => a.ToString()).Take(3).ToList();

        // Маркер зоны, спрятанный за fakeip.
        //
        // Имя без записи A — akamai.net, scdn.co, spotifycdn.com,
        // whatsapp.com — напрямую опознаётся сразу: адреса нет, проверять
        // нечего, строка в таблицу не идёт. Но заведённому в туннель
        // движок выдаёт fakeip, то есть адрес появляется, и опознание
        // не срабатывает вовсе.
        //
        // Дальше всё выглядит хостом, который не отвечает: TUN принимает
        // всякое соединение мгновенно, поэтому TCP «ок», а затем движок
        // не находит, к кому идти, и закрывает. В отчёте это выходило
        // «туннель не доставил» — обвинение трубе за имя, которого нет.
        //
        // Замер 2026-09-16: у scdn.co и spotifycdn.com записи A нет
        // ни у одного резолвера, whatsapp.com не существует вовсе,
        // а i.scdn.co отвечает двумя адресами. Три из четырёх строк
        // «туннель не доставил» в отчёте 21:59 были маркерами зон.
        //
        // Спрашивается только у провалившихся: на каждое проксируемое имя
        // это был бы лишний запрос к DoH, а их два десятка.
        if (viaTunnel && kind == BlockKind.TunnelFailed)
        {
            var exists = await DohResolveAsync(host, cancellationToken);

            if (exists.Count == 0)
            {
                var missing = await DohCanonicalNameAsync(host, cancellationToken);

                return new TargetReport
                {
                    Host = host,
                    Service = service,
                    Tcp = Failed(missing is null
                        ? "записи A нет ни у кого — имя покрывает зону, а не хост"
                        : $"ведёт на {missing}, а у того адреса нет"),
                    Tls = Failed(null),
                    Http = Failed(null),
                    Data = Failed(null),
                    Kind = missing is null ? BlockKind.NoAddress : BlockKind.BrokenCname,
                    Tunnelled = viaTunnel,
                    ExpectedTunnel = throughTunnel,
                };
            }

            // Адрес есть, но только домашний или петля — так записан сам домен:
            // это ответ честного DoH, а не подмена. У zapret.moe 27.10 запись A —
            // 192.168.0.1 (сайты на wiki. и git.). Проверка весь вечер звала его
            // «туннель не доставил», а отдельный движок с тем же сервером —
            // «вот теперь совет сменить сервер обоснован». Выход VPN к домашнему
            // адресу не пойдёт ни с какого сервера.
            if (PrivateOnly(exists) is { } home)
            {
                return new TargetReport
                {
                    Host = host,
                    Service = service,
                    Tcp = Failed($"у имени только частный адрес {home} — оно покрывает зону, а сайты на поддоменах"),
                    Tls = Failed(null),
                    Http = Failed(null),
                    Data = Failed(null),
                    Kind = BlockKind.NoAddress,
                    Tunnelled = viaTunnel,
                    ExpectedTunnel = throughTunnel,
                };
            }
        }

        // «Не ответило ничего» бывает двух видов, и лечатся они разным.
        // Закрыт может быть маршрут до хоста — тогда нужен туннель. А может
        // не отвечать ровно тот адрес, который выдал резолвер, тогда как
        // соседний живёт: у этого пользователя все три имени WhatsApp
        // системный DNS разрешал в 157.240.205.60, куда соединение не встаёт,
        // а 1.1.1.1 давал 57.144.249.32, который отвечает за десятые доли.
        // Первое лечится VPN, второе — сменой резолвера, и путать их дорого.
        if (kind == BlockKind.Full && !viaTunnel && !trial)
        {
            // Сравнивается весь набор системного резолвера, а не первые три
            // из него. Обрезанный список давал ложное «резолвер виноват» там,
            // где резолверы отвечают одинаково: у updates.discord.com пять
            // адресов, и четвёртый честного набора неизбежно «отсутствовал»
            // в показанной тройке.
            //
            // Спрашиваем три независимых эталонных DoH (Google, Cloudflare, Quad9),
            // а не один 1.1.1.1: 15.12 при выбранном Cloudflare 1.1.1.2 сам 1.1.1.1
            // отдавал тот же мёртвый пул Akamai 2.21.89/173.x, тогда как Google
            // (2.17.144.x) и Quad9 (2.18.64.x) отвечали напрямую за 0,14–0,27 с.
            var mine = real.Select(a => a.ToString()).ToHashSet(StringComparer.Ordinal);

            if (await FindWorkingAlternativeAsync(host, mine, cancellationToken) is { } alt)
            {
                return new TargetReport
                {
                    Host = host,
                    Service = service,
                    Tcp = Failed($"{real[0]} молчит, а {alt.Address} ({alt.Provider}) отвечает"),
                    Tls = tls,
                    Version = walk.Version,
                    Http = http,
                    Data = data,
                    Kind = BlockKind.Dns,
                    Addresses = alt.Addresses.Take(3).ToList(),

                    // Адреса взяты у честного резолвера, мимо fakeip, —
                    // значит замер заведомо шёл не через туннель, что бы
                    // ни говорили правила.
                    Tunnelled = false,
                    ExpectedTunnel = throughTunnel,
                };
            }
        }

        // Переадресация на другое имя той же зоны — ещё не ответ сайта.
        // 19.10 star-history.com отвечал 301 на www за 167 Б и звался
        // «доступен», а www.star-history.com замерзал на 3 261 Б, 4 из 4, —
        // владелец открыл его только через VPN. Браузер идёт по Location,
        // туда же идёт и проба: один шаг, вердикт — того имени, строка — этого.
        if (!followed && kind == BlockKind.None && data.Moved is { } next)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var there = await ProbeAsync(next, service, cancellationToken, throughTunnel, followed: true, trial: trial, honestDns: honestDns);

            return there with
            {
                Host = host,
                Data = there.Data with { Detail = $"переадресует на {next}: {there.Data.Detail ?? there.Data.Describe()}" },
            };
        }

        // Закрыто по имени — а каким именем пойдёт браузер? С ECH открытым
        // стоит общее имя из записи HTTPS, и если приветствие с ним тот же
        // адрес принимает, в браузере с ECH сайт откроется (Signatures.EchHidden).
        string? echName = null;
        bool echAccepted = false;

        if (!viaTunnel && !trial && kind is BlockKind.TlsDpi or BlockKind.Stall && answered is not null)
        {
            echName = await EchRecord.PublicNameAsync(host, Timeout, cancellationToken);

            if (echName is not null)
                echAccepted = (await BrowserHello.AskAsync(answered, echName, Timeout, cancellationToken)).Answer == HelloAnswer.Accepted;
        }

        // Открыт по TCP и объявил HTTP/3 — браузер пойдёт к нему и по QUIC,
        // а молчащий QUIC он ждёт: 15.10 YouTube подвисал в Хроме при TCP
        // на 187 Мбит/с. Мимо туннеля: через TUN проба мерила бы трубу.
        var quic = !viaTunnel && !trial && kind == BlockKind.None && offersHttp3 && answered is not null
            ? await QuicProbe.AskAsync(answered, host, Timeout, cancellationToken)
            : null;

        // Через туннель вердикт о подмене не выносится, и это важно.
        // Проксируемому имени движок выдаёт fakeip из 198.18.0.0/15,
        // а настоящее разрешение происходит на выходе — судить по тому,
        // что мы видим здесь, значило бы объявлять подменой собственную
        // работу туннеля.
        var spoof = viaTunnel ? DnsSpoofResult.Unknown : trial ? walk.Spoof : await SettleSpoofAsync(host, real, walk.Spoof, cancellationToken);

        // Чужой сертификат — сайт не открывается, сколько бы байт ни прошло:
        // браузер на таком рукопожатии остановится. До 27.10 вердикт оставался
        // «доступен», а подмена жила отдельной строкой: в отчёте 23:06 elevenlabs.io
        // стоял «доступен» и тут же «по адресу отвечает не elevenlabs.io, а
        // instaposts.halahala.ru» — пин в hosts на чужой прокси. Это тот же случай,
        // что пин на молчащий адрес: адрес даёт резолвер (или hosts), и лечится
        // он там же.
        (kind, tcp) = WithSpoof(kind, tcp, spoof);

        // Нейросеть, закрытая по стране, мимо туннеля и без пина: страница
        // могла и открыться (Gemini), но отказ придёт на запрос — вердикт по
        // списку. С пином имя отвечает посредник из-за границы — его не трогаем.
        var pinFirst = !viaTunnel && !trial && CountryClosed.Covers(host) && PinnedTo(host, real) is null;
        (kind, data) = ClosedByCountry(kind, data, pinFirst);

        return new TargetReport
        {
            Host = host,
            Service = service,
            Tcp = tcp,
            Tls = tls,
            Version = walk.Version,
            Http = http,
            Data = data,
            Kind = kind,
            EchName = echName,
            EchHelloAccepted = echAccepted,
            Quic = quic,
            Spoof = spoof,

            Addresses = shown,
            Answered = answered?.ToString(),
            Tunnelled = viaTunnel,
            ExpectedTunnel = throughTunnel,
            PinFirst = pinFirst,
        };
    }

    /// <summary>«Доступен» у закрытой по стране нейросети без пина — это отказ по стране, по списку.</summary>
    internal static (BlockKind Kind, ProbeOutcome Data) ClosedByCountry(BlockKind kind, ProbeOutcome data, bool pinFirst) =>
        pinFirst && kind == BlockKind.None
            ? (BlockKind.GeoBlock, data with
            {
                Detail = "закрыт для России по стране (по списку): страница может открыться, "
                    + "а отказ придёт на запрос",
            })
            : (kind, data);

    /// <summary>«Доступен» с чужим сертификатом — это «резолвер даёт нерабочий адрес», с подменой в причине.</summary>
    internal static (BlockKind Kind, ProbeOutcome Tcp) WithSpoof(BlockKind kind, ProbeOutcome tcp, DnsSpoofResult spoof) =>
        kind == BlockKind.None && spoof.Verdict == DnsVerdict.ForeignCertificate
            ? (BlockKind.Dns, tcp with { Detail = spoof.Detail })
            : (kind, tcp);

    /// <summary>
    /// Сверяет чужой сертификат с тем, что даёт честный адрес.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Чужой сертификат — признак подмены, только если настоящий сайт
    /// предъявляет свой. У googlevideo.com голое имя не обслуживается вовсе:
    /// честные адреса Google отдают на него сертификат www.google.com
    /// (замер 26.09, 108.177.14.x через 1.1.1.1 — SEC_E_WRONG_PRINCIPAL).
    /// Без сверки это звалось подменой, и жёлтая строка ставила её в один
    /// ряд с настоящей — jetbrains.com на чужом прокси.
    /// </para>
    /// <para>
    /// Та же точка отсчёта, что у <see cref="FindBadSystemAddressesAsync"/>:
    /// сперва выясняется, что честный адрес сертификат на это имя
    /// предъявляет, и лишь тогда чужой у нашего адреса что-то значит.
    /// </para>
    /// <para>
    /// Не дошли до честного адреса — вердикт остаётся: опровергнуть его
    /// нечем, а пропущенная подмена здесь дороже лишней строки. Лишнее
    /// соединение стоит только подозреваемым, их в прогоне единицы.
    /// </para>
    /// </remarks>
    private static async Task<DnsSpoofResult> SettleSpoofAsync(
        string host,
        IReadOnlyList<IPAddress> real,
        DnsSpoofResult spoof,
        CancellationToken cancellationToken)
    {
        if (spoof.Verdict != DnsVerdict.ForeignCertificate)
            return spoof;

        var pinned = PinnedTo(host, real);
        var honest = await DohResolveAsync(host, cancellationToken);

        // Тот же адрес дал и честный резолвер — значит, так отвечает
        // сам сайт, и подменять тут нечего. Пин на честный адрес не в счёт
        // тем более.
        if (honest.Overlaps(real.Select(a => a.ToString())))
            return DnsSpoofResult.Clean;

        foreach (var address in honest.Take(2))
        {
            switch (await NameMatchesAtAsync(host, address, cancellationToken))
            {
                case false:
                    return DnsSpoofResult.Clean;

                case true:
                    return new DnsSpoofResult
                    {
                        Verdict = spoof.Verdict,
                        Detail = spoof.Detail,
                        PinnedTo = pinned,
                        Honest = address,
                    };
            }
        }

        return new DnsSpoofResult { Verdict = spoof.Verdict, Detail = spoof.Detail, PinnedTo = pinned };
    }

    private sealed record CachedHostsMap(DateTime WriteUtc, long Length, IReadOnlyDictionary<string, List<IPAddress>> Entries);
    private static CachedHostsMap? _hostsMapCache;

    private static IReadOnlyDictionary<string, List<IPAddress>> ReadHostsCached()
    {
        var path = HostsFile.DefaultPath;
        var info = new FileInfo(path);
        if (!info.Exists)
            return new Dictionary<string, List<IPAddress>>(StringComparer.OrdinalIgnoreCase);

        if (Volatile.Read(ref _hostsMapCache) is { } hit
            && hit.WriteUtc == info.LastWriteTimeUtc
            && hit.Length == info.Length)
        {
            return hit.Entries;
        }

        var entries = HostsFile.Read(path);
        Volatile.Write(ref _hostsMapCache, new CachedHostsMap(info.LastWriteTimeUtc, info.Length, entries));
        return entries;
    }

    /// <summary>К какому из наших адресов имя прибито в hosts; <c>null</c> — не прибито.</summary>
    private static string? PinnedTo(string host, IReadOnlyList<IPAddress> real)
    {
        try
        {
            return ReadHostsCached().TryGetValue(host, out var pins)
                ? pins.FirstOrDefault(real.Contains)?.ToString() ?? pins.FirstOrDefault()?.ToString()
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Выписан ли на имя сертификат, который предъявляет адрес.
    /// </summary>
    /// <returns>
    /// <c>true</c> — да, <c>false</c> — адрес ответил сертификатом на другое
    /// имя, <c>null</c> — рукопожатия не было, судить не по чему.
    /// </returns>
    /// <remarks>
    /// Три ответа, а не два, как у <see cref="CertificateMatchesAsync"/>.
    /// Там провал рукопожатия и чужое имя слиты в одно «нет», а здесь они
    /// значат противоположное: чужое имя на честном адресе снимает подозрение,
    /// а несостоявшееся рукопожатие не значит ничего. Доверие не проверяется —
    /// вопрос, как и у <see cref="DnsSpoof.MatchesHost"/>, только в имени.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA5359:Do not disable certificate validation",
        Justification = "Сверяется имя в сертификате, а не доверие к нему; соединение сразу закрывается.")]
    private static async Task<bool?> NameMatchesAtAsync(
        string host,
        string address,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);

            await client.ConnectAsync(IPAddress.Parse(address), 443, timeout.Token);

            using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);

            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions { TargetHost = host },
                timeout.Token);

            if (ssl.RemoteCertificate is not { } raw)
                return null;

            using var certificate = new System.Security.Cryptography.X509Certificates.X509Certificate2(raw);

            return DnsSpoof.MatchesHost(certificate, host);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Встаёт ли соединение на 443 к конкретному адресу.</summary>
    /// <remarks>
    /// По адресу, а не по имени: весь вопрос в том, что имя разрешается
    /// не туда, и спрашивать снова через тот же резолвер бессмысленно.
    /// </remarks>
    private static async Task<bool> AnswersAsync(string address, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);

            await client.ConnectAsync(IPAddress.Parse(address), 443, timeout.Token);

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Резолвер из списка вкладки DNS, который даёт имени рабочий адрес.
    /// </summary>
    /// <remarks>
    /// <para>
    /// При «резолвер даёт нерабочий адрес» подбор говорил «маршрут не поможет:
    /// свой DNS» — а какой DNS, не говорил. 08.11 у человека из чата Google (8.8.4.4)
    /// отдавал shared.akamai.steamstatic.com узел 2.21.173.161, который из его сети
    /// не принимает соединение (curl: 0 байт за 21,7 с), и картинки Steam не
    /// грузились; 1.1.1.1 давал 23.215.2.24, и тот отвечал. Помогла смена
    /// резолвера движка на Zapret DNS. Сеть доставки выбирает узел по резолверу
    /// (Google передаёт ей часть адреса клиента, Cloudflare — нет), так что
    /// разные резолверы и дают разные узлы.
    /// </para>
    /// <para>
    /// Вопросы — по DoH через физический адаптер, всем разом, по одному на сервер;
    /// соединение на 443 — по порядку списка, первый ответивший и называется.
    /// Резолвер движка и адреса, что уже молчат, пропускаются.
    /// </para>
    /// </remarks>
    /// <param name="dead">Адреса, которые дал резолвер движка, — они молчат.</param>
    /// <param name="current">Адрес DoH резолвера движка (<c>AppSettings.DnsServer</c>).</param>
    public static async Task<(DnsProvider Provider, string Address)?> WorkingResolverAsync(
        string host, IEnumerable<string> dead, string? current, CancellationToken cancellationToken)
    {
        var silent = dead.ToHashSet(StringComparer.Ordinal);
        var candidates = DnsSurvey.All
            .Where(p => p.Choosable && !string.Equals(p.TlsAddress, current, StringComparison.Ordinal))
            .ToList();
        int? nic = DnsSurvey.PhysicalInterface();

        async Task<IReadOnlyList<string>> AskAsync(DnsProvider provider)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(Timeout);

                var answer = await DnsSurvey.DohQueryAsync(
                    provider.TlsAddress!, provider.TlsName!, provider.DohPath!, host, 1, nic, timeout.Token);

                return answer is { Code: 0 }
                    ? answer.Addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => a.ToString()).ToList()
                    : [];
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return [];
            }
        }

        var answers = await Task.WhenAll(candidates.Select(AskAsync));
        var checkedAddresses = new Dictionary<string, bool>(StringComparer.Ordinal);

        for (int i = 0; i < candidates.Count; i++)
        {
            foreach (var address in answers[i].Where(a => !silent.Contains(a)))
            {
                // Подставной адрес и заглушки (0.0.0.0, частные) — не адрес сайта.
                if (!IPAddress.TryParse(address, out var ip) || TunnelHealth.IsFakeIp(ip)
                    || DnsSpoof.IsSinkhole(ip) || DnsSpoof.IsPrivate(ip))
                {
                    continue;
                }

                if (!checkedAddresses.TryGetValue(address, out bool works))
                    checkedAddresses[address] = works = await AnswersAsync(address, cancellationToken);

                if (works)
                    return (candidates[i], address);
            }
        }

        return null;
    }

    /// <summary>
    /// Ставит диагноз по совокупности проб.
    /// </summary>
    /// <remarks>
    /// Порядок проверок отражает то, насколько уверенно каждый признак говорит
    /// о вмешательстве. Живой TCP при мёртвом TLS — самый ясный след: до хоста
    /// достучались, а разговор оборвали, разобрав имя в рукопожатии.
    /// </remarks>
    /// <param name="throughTunnel">
    /// Имя заведено в туннель. Тогда вердикты про DPI неприменимы: внутрь
    /// туннеля он не заглядывает, и оборвать рукопожатие по имени не может.
    /// </param>
    internal static BlockKind Classify(
        ProbeOutcome tcp,
        ProbeOutcome tls,
        ProbeOutcome http,
        ProbeOutcome data,
        bool throughTunnel = false)
    {
        var kind = Decide(tcp, tls, http, data);

        // Переименование, а не другой разбор: измерения те же, а вот кто
        // за ними стоит — другой. Виды, говорящие о вмешательстве в наше
        // рукопожатие, через туннель означают лишь, что туннель не довёз.
        //
        // Отказ согласования сюда НЕ входит, и это отмена прежнего решения.
        // Оно было принято из соображения, что закрывшийся выход подписки
        // выглядит так же, как сайт, отвергнувший версию, — и соображение
        // оказалось неверным. Замер 2026-09-16 на четырёх видах поведения
        // собеседника (принял и закрыл; подождал и закрыл; оборвал с RST;
        // молчит) даёт IOException либо отмену по сроку, но ни разу —
        // AuthenticationException без сокетной причины, а только она
        // считается отказом согласования.
        //
        // Обратное же верно всегда: отказ согласования — это ответ, пришедший
        // словами. Чтобы он дошёл, туннель должен был доставить и запрос,
        // и ответ. Называть доставку недоставкой — прямое противоречие,
        // и оно стояло в отчёте двумя строками подряд: вердикт «туннель
        // не доставил» и причина «сторона не согласовала TLS 1.3 — это её
        // настройка, не фильтр». Так speedtest.net и nflxvideo.net числились
        // мёртвыми, работая.
        return throughTunnel && kind is BlockKind.TlsDpi or BlockKind.Stall
            or BlockKind.Full or BlockKind.HttpsPort
            ? BlockKind.TunnelFailed
            : kind;
    }

    private static BlockKind Decide(
        ProbeOutcome tcp,
        ProbeOutcome tls,
        ProbeOutcome http,
        ProbeOutcome data)
    {
        // Состоявшееся рукопожатие больше не считается ответом на вопрос.
        // Раньше считалось — и проверка называла steamcommunity.com доступным,
        // пока он не открывался: рукопожатие проходило, а поток умирал
        // на четырнадцатой тысяче байт.
        if (tls.Ok)
        {
            if (!data.Ok)
            {
                // Оборвали посреди ответа — это про сайт. Не начали разговор
                // вовсе — это про наш способ спрашивать.
                //
                // Проверка осталась и после того, как соединение стало одним.
                // Рукопожатие по нему уже прошло, то есть путь до хоста
                // исправен, — и объявлять обрыв по ответу, из которого
                // не пришло ни байта, значило бы обвинять сайт в том, чего
                // мы не измерили.
                //
                // Замер 2026-09-16 на whatsapp.net, три захода из трёх:
                // четыре соединения подряд, TCP и оба рукопожатия ок,
                // четвёртое падает с «Получено непредвиденное сообщение».
                // По одному то же соединение проходит двадцать раз
                // из двадцати, а сам сайт отвечает «302 Found».
                if (!data.Started)
                    return BlockKind.None;

                return BlockKind.Stall;
            }

            // Данные пришли, но это отказ самого сайта. Всё, что мы умеем
            // мерить, говорит «работает», и по своим меркам оно право —
            // работает связь, а отказывает сайт.
            if (data.Refused)
                return BlockKind.GeoBlock;

            return data.Forbidden ? BlockKind.Forbidden : BlockKind.None;
        }

        if (tcp.Ok && tls.Reset)
            return BlockKind.TlsDpi;

        // Приветствие отвергнуто, и отвергнуто словами — а браузерное та же
        // сторона приняла. Это её разборчивость, а не фильтр: десинк такому
        // не поможет, и предлагать его значит посылать чинить исправное.
        if (tcp.Ok && tls.Unsupported)
            return BlockKind.Handshake;

        // TCP есть, TLS не отвечает без обрыва — так выглядит тихое
        // отбрасывание пакетов, и лечится оно тем же десинком.
        if (tcp.Ok)
            return BlockKind.TlsDpi;

        // Дальше TCP на 443 не встал, и всё решает 80-й порт. Если он ответил,
        // маршрут до хоста жив и закрыт именно 443 — говорить «закрыт
        // полностью», показывая рядом «HTTP ок», значит противоречить самому
        // себе в одной строке.
        return http.Ok ? BlockKind.HttpsPort : BlockKind.Full;
    }

    /// <summary>
    /// Адрес, по которому никого нет и быть не может.
    /// </summary>
    /// <remarks>
    /// Петля и нулевой адрес — два способа сказать «сюда не ходи». Первый
    /// отдаёт BunnyCDN, отшивая регион; второй принято отдавать блокировщикам
    /// рекламы. Различать их незачем: ни туда, ни туда идти не надо.
    /// </remarks>
    /// <summary>
    /// Адрес-заглушка.
    /// </summary>
    /// <remarks>
    /// Тем же правилом, что у <see cref="DnsSpoof"/>: вопрос один — может ли
    /// по этому адресу кто-нибудь ответить, — и два ответа на него означали бы
    /// отчёт, спорящий сам с собой. Заодно добавилось <c>0.0.0.0/8</c> целиком:
    /// прежде ловился один лишь <c>0.0.0.0</c>, а весь диапазон одинаково
    /// никуда не ведёт.
    /// </remarks>
    internal static bool IsStub(IPAddress address) => DnsSpoof.IsSinkhole(address);

    private static ProbeOutcome Failed(string? detail) => new()
    {
        Ok = false,
        Detail = detail,
    };

    /// <summary>
    /// Обходит адреса имени по одному, каждому давая свой срок.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Найдено на <c>updates.discord.com</c>. У него пять адресов, из которых
    /// закрыт один — <c>162.159.136.232</c>, — а четыре отвечают. Замер
    /// 2026-09-06: и Google, и Cloudflare, и Яндекс возвращают все пять,
    /// различаясь лишь порядком.
    /// </para>
    /// <para>
    /// Прежде мы звали <c>ConnectAsync(host, port)</c> с одним сроком на всю
    /// попытку. Он перебирает адреса сам, но закрытый адрес молчит, съедая
    /// весь бюджет целиком, — и до остальных дело не доходило никогда.
    /// Имя объявлялось закрытым, тогда как настоящий клиент открывает его
    /// со второй попытки и даже не замечает.
    /// </para>
    /// <para>
    /// Свой срок каждому — это и есть поведение клиента. Хост достижим, если
    /// отвечает хоть один его адрес; обратное утверждение требует опросить
    /// все, а не первый попавшийся.
    /// </para>
    /// </remarks>
    /// <returns>
    /// Адрес, который ответил, <b>живое соединение</b> с ним и исход пробы.
    /// Соединение закрывает вызывающий; при неудаче оно пустое.
    /// </returns>
    /// <remarks>
    /// Соединение отдаётся наружу, а не закрывается здесь, и это не мелочь
    /// удобства. По нему дальше идут рукопожатие и передача — теми же тремя
    /// пакетами, что у браузера. Прежде каждая стадия открывала своё, и
    /// четвёртое по счёту площадки отшивали при живых первых трёх.
    /// </remarks>
    private static async Task<(IPAddress? Answered, TcpClient? Client, ProbeOutcome Outcome)> ConnectAnyAsync(
        string host,
        int port,
        AddressFamily family,
        IReadOnlyList<IPAddress>? dialled,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var targets = dialled?.Where(a => a.AddressFamily == family).ToList() ?? [];

        // Адресов не дали — спрашиваем именем, как раньше. Так работает
        // измерение сети, где имени соответствует известно что.
        if (targets.Count == 0)
        {
            var client = ProbePorts.Client(family);

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(Timeout);

                await client.ConnectAsync(host, port, timeout.Token);

                return (null, client, new ProbeOutcome { Ok = true, Elapsed = stopwatch.Elapsed });
            }
            catch (Exception ex)
            {
                client.Dispose();

                return (null, null, new ProbeOutcome
                {
                    Ok = false,
                    Reset = IsReset(ex),
                    Elapsed = stopwatch.Elapsed,
                    Detail = Explain(ex, dialled, port),
                });
            }
        }

        Exception? last = null;
        var silent = new List<IPAddress>();

        foreach (var address in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var client = ProbePorts.Client(family);

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(Timeout);

                await client.ConnectAsync(address, port, timeout.Token);

                return (address, client, new ProbeOutcome
                {
                    Ok = true,
                    Elapsed = stopwatch.Elapsed,

                    // Молчавшие называются и при успехе: часть адресов имени
                    // закрыта, и это стоит знать, даже когда обошлось.
                    Detail = silent.Count == 0
                        ? null
                        : $"{address}:{port} ответил; молчали {string.Join(", ", silent)}",
                    Silent = silent.Select(a => a.ToString()).ToList(),
                });
            }
            catch (Exception ex)
            {
                client.Dispose();
                last = ex;
                silent.Add(address);
            }
        }

        return (null, null, new ProbeOutcome
        {
            Ok = false,
            Reset = last is not null && IsReset(last),
            Elapsed = stopwatch.Elapsed,
            Detail = last is null ? null : Explain(last, targets, port),
        });
    }

    private static async Task<ProbeOutcome> TcpAsync(
        string host,
        int port,
        AddressFamily family,
        CancellationToken cancellationToken,
        IReadOnlyList<IPAddress>? dialled = null)
    {
        var (_, client, outcome) = await ConnectAnyAsync(host, port, family, dialled, cancellationToken);

        client?.Dispose();

        return outcome;
    }

    /// <summary>Что вышло из одного соединения, прожитого до конца.</summary>
    private sealed record Walk
    {
        public IPAddress? Answered { get; init; }
        public required ProbeOutcome Tcp { get; init; }
        public required ProbeOutcome Tls { get; init; }
        public required ProbeOutcome Data { get; init; }

        /// <summary>Версия, на которой сошлись; пусто, если не сошлись.</summary>
        public string? Version { get; init; }

        /// <summary>
        /// Подменён ли ответ DNS.
        /// </summary>
        /// <remarks>
        /// Выясняется попутно, без единого лишнего соединения: адреса мы
        /// и так получили, разрешая имя, а сертификат сторона предъявила
        /// в том самом рукопожатии, которое мы и так проводим.
        /// </remarks>
        public DnsSpoofResult Spoof { get; init; } = DnsSpoofResult.Unknown;
    }

    /// <summary>
    /// Проживает одно соединение целиком: TCP, рукопожатие, ответ.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Одно на все стадии, и в этом весь смысл метода. Прежде их было четыре
    /// подряд к одному адресу — отдельно TCP, отдельно рукопожатие 1.2,
    /// отдельно 1.3, отдельно передача, — а браузер делает одно. Часть
    /// площадок такую очередь отшивает, и отказ доставался четвёртому при
    /// живых первых трёх: <c>whatsapp.net</c>, три захода из трёх, тогда как
    /// по одному то же соединение проходило двадцать раз из двадцати.
    /// </para>
    /// <para>
    /// Версии предлагаются обе сразу, как и положено клиенту: сторона берёт
    /// ту, которую умеет, и какую взяла — сказано в <see cref="Walk.Version"/>.
    /// Спрашивать их по очереди значило бы мерить не доступность имени,
    /// а состав настроек сайта, и платить за это лишним соединением.
    /// </para>
    /// <para>
    /// Проверка сертификата отключена намеренно: мерится доходимость
    /// рукопожатия, а не доверие. Подлинность проверяется отдельно
    /// и строго — в <see cref="CertificateMatchesAsync"/>.
    /// </para>
    /// </remarks>
    /// <param name="through">
    /// Порт служебного входа: идти нарочно через туннель, а не по адресу.
    /// Тогда имя уезжает движку именем, и правила по доменам срабатывают
    /// так же, как для настоящего приложения.
    /// </param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA5359:Do not disable certificate validation",
        Justification = "Измеряется доходимость рукопожатия, а не доверие. " +
            "Подлинность проверяется отдельно, в CertificateMatchesAsync, и строго.")]
    private static async Task<Walk> WalkAsync(
        string host,
        IReadOnlyList<IPAddress> real,
        CancellationToken cancellationToken,
        int? through = null)
    {
        IPAddress? answered = null;
        TcpClient? client;
        ProbeOutcome tcp;

        if (through is { } inbound)
        {
            var reach = Stopwatch.StartNew();

            try
            {
                client = await TunnelProbe.ConnectAsync(inbound, host, 443, Timeout, cancellationToken);
                tcp = new ProbeOutcome { Ok = true, Elapsed = reach.Elapsed };
            }
            catch (Exception ex)
            {
                client = null;
                tcp = new ProbeOutcome
                {
                    Ok = false,
                    Reset = IsReset(ex),
                    Elapsed = reach.Elapsed,
                    Detail = ex is IOException
                        ? ex.Message
                        : "служебный вход не отозвался — движки запущены без него",
                };
            }
        }
        else
        {
            (answered, client, tcp) = await ConnectAnyAsync(
                host, 443, AddressFamily.InterNetwork, real, cancellationToken);
        }

        if (client is null)
        {
            return new Walk
            {
                Answered = answered,
                Tcp = tcp,
                Tls = Failed(null),
                Data = Failed(null),

                // Служебный адрес виден и без соединения — он-то и объясняет,
                // почему соединения не вышло. Ровно этот случай прежде
                // выглядел как «TCP не проходит» без всякого намёка на причину.
                Spoof = DnsSpoof.Judge(host, real, certificate: null),
            };
        }

        using var live = client;
        using var ssl = new SslStream(live.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);

        // Дальше разговор идёт с одним адресом — тем, что принял соединение,
        // и отказ называется им. Прежде называлось первое из всех адресов
        // имени: 19.10 у ai.google.dev, grok.com и notion.so отчёт писал
        // «нет ответа за 4 с, 157.22.177.90:443», а тот не принял и TCP —
        // молчало рукопожатие на 132.243.112.221.
        IReadOnlyList<IPAddress> talked = answered is null ? real : [answered];

        var handshake = Stopwatch.StartNew();

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Timeout);

            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,

                    // Только HTTP/1.1, тогда как браузер предлагает ещё и h2.
                    // Предложи мы h2 — сторона его и выберет, а говорить
                    // на нём мы не умеем: следом идёт обычный GET строкой.
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                },
                limit.Token);
        }
        catch (Exception ex)
        {
            return new Walk
            {
                Answered = answered,
                Tcp = tcp,
                Tls = Refusal(ex, handshake.Elapsed, talked),
                Data = Failed(null),
                Spoof = DnsSpoof.Judge(host, real, certificate: null),
            };
        }

        // Сертификат берётся здесь, пока поток жив: после Dispose обращение
        // к нему даёт уже освобождённый объект.
        //
        // Проверка рукопожатия принимает любой сертификат — ей измеряется
        // доходимость, а не доверие, — и именно поэтому подменный сертификат
        // до нас доходит целым, вместо того чтобы оборвать соединение.
        using var shown = ssl.RemoteCertificate is { } raw
            ? new System.Security.Cryptography.X509Certificates.X509Certificate2(raw)
            : null;

        return new Walk
        {
            Answered = answered,
            Tcp = tcp,
            Tls = new ProbeOutcome { Ok = true, Elapsed = handshake.Elapsed },
            Version = Name(ssl.SslProtocol),
            Spoof = DnsSpoof.Judge(host, real, shown),
            Data = await ReadBodyAsync(ssl, host, talked, cancellationToken, DefaultProbePath(host)),
        };
    }

    /// <summary>
    /// Путь HTTP-запроса по умолчанию для проверки хоста.
    /// </summary>
    /// <remarks>
    /// У <c>store/community.{akamai,fastly}.steamstatic.com</c> голый корень
    /// <c>/</c> всегда отвечает 403 Access Denied (замер 15.12), из-за чего
    /// исправный CDN выглядел бы жёлтым «сайт отказал»; при этом базовый
    /// стилевой файл Steam отвечает 200 OK на всех живых узлах.
    /// </remarks>
    internal static string DefaultProbePath(string host)
    {
        var clean = host.Trim().TrimEnd('.');

        return clean.Equals("store.akamai.steamstatic.com", StringComparison.OrdinalIgnoreCase)
            || clean.Equals("community.akamai.steamstatic.com", StringComparison.OrdinalIgnoreCase)
            || clean.Equals("store.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase)
            || clean.Equals("community.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase)
            ? "/public/shared/css/motiva_sans.css"
            : "/";
    }

    /// <summary>Несостоявшееся рукопожатие — словами.</summary>
    private static ProbeOutcome Refusal(
        Exception ex,
        TimeSpan elapsed,
        IReadOnlyList<IPAddress>? dialled)
    {
        bool unsupported = RefusedVersion(ex);

        return new ProbeOutcome
        {
            Ok = false,
            Reset = IsReset(ex),
            Unsupported = unsupported,
            Elapsed = elapsed,

            // Причина здесь не называется, и это нарочно: у отказа
            // согласования её отсюда не видно. Назовёт её следующий шаг —
            // тот же вопрос, заданный браузерным приветствием.
            Detail = unsupported ? "приветствие не принято" : Explain(ex, dialled, 443),
        };
    }

    /// <summary>
    /// Переспрашивает отвергнутое рукопожатие приветствием браузера.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отвечает на вопрос, который прежде решался догадкой: отказало
    /// приветствие или отказал путь. Ответ измеряется — то же соединение,
    /// тот же адрес, та же минута, и разница ровно в составе приветствия.
    /// </para>
    /// <para>
    /// Второе соединение здесь открывается только там, где первое уже
    /// провалилось. У исправного имени соединение одно — не считая
    /// подресурса маленькой страницы (<see cref="WeighAssetsAsync"/>).
    /// </para>
    /// </remarks>
    /// <param name="ours">Чем кончилось рукопожатие системным приветствием.</param>
    private static async Task<ProbeOutcome> AskBrowserHelloAsync(
        ProbeOutcome ours,
        IPAddress via,
        string host,
        CancellationToken cancellationToken)
    {
        var answer = await BrowserHello.AskAsync(via, host, Timeout, cancellationToken);

        return answer.Answer switch
        {
            // Браузерное принято, наше нет. Значит путь до стороны исправен,
            // TLS она даёт, и отвергнуто именно то приветствие, которое
            // выдаёт нам Windows. Лечить тут нечего.
            HelloAnswer.Accepted => ours with
            {
                Unsupported = true,
                Reset = false,
                Detail = "наше приветствие отвергнуто, браузерное принято — "
                    + "в браузере имя откроется",
            },

            // Отказано и браузерному, но отказано словами. Сторона ответила,
            // то есть дошло и туда, и обратно: это её разборчивость,
            // а не вмешательство по дороге.
            HelloAnswer.Refused => ours with
            {
                Unsupported = true,
                Reset = false,
                Detail = $"отказано и браузерному приветствию: {answer.Detail}",
            },

            // Браузерное постигла та же участь — молчание или обрыв. Значит
            // дело не в составе приветствия, и признак «это её настройка»
            // снимается: он увёл бы от вмешательства, которое тут и есть.
            _ => ours with
            {
                Unsupported = false,
                Detail = ours.Detail is { Length: > 0 } said
                    ? $"{said}; браузерное тоже не прошло: {answer.Detail}"
                    : $"браузерное приветствие тоже не прошло: {answer.Detail}",
            },
        };
    }

    /// <summary>
    /// Рукопожатие само по себе — для замера того, что эта сеть вообще умеет.
    /// </summary>
    /// <remarks>
    /// Отдельно от <see cref="WalkAsync"/> потому, что вопрос другой. Там
    /// меряется имя, и ответ сайта — часть замера; здесь меряется сеть,
    /// и качать что-либо с <c>google.com</c> ради этого незачем.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA5359:Do not disable certificate validation",
        Justification = "Измеряется доходимость рукопожатия, а не доверие.")]
    private static async Task<ProbeOutcome> TlsAsync(
        string host,
        SslProtocols protocol,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);

            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(host, 443, timeout.Token);

            using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);

            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = protocol,
                },
                timeout.Token);

            return new ProbeOutcome { Ok = true, Elapsed = stopwatch.Elapsed };
        }
        catch (Exception ex)
        {
            return Refusal(ex, stopwatch.Elapsed, null);
        }
    }

    /// <summary>Как называется версия, на которой сошлись.</summary>
    private static string Name(SslProtocols protocol) => protocol switch
    {
        SslProtocols.Tls12 => "1.2",
        SslProtocols.Tls13 => "1.3",
        _ => protocol.ToString(),
    };

    /// <summary>
    /// Отказ согласования, а не обрыв разговора.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Половина «нет» в таблице — вовсе не блокировка. Сторона может отвергнуть
    /// приветствие по составу, и делает это словами: отказ приходит
    /// <see cref="System.Security.Authentication.AuthenticationException"/>
    /// и приходит быстро. Фильтр так не отвечает — он рвёт соединение
    /// или молчит до истечения срока, а это уже сокетная ошибка либо отмена.
    /// </para>
    /// <para>
    /// Признак этот — лишь повод переспросить. Кто именно отказал, решает
    /// <see cref="AskBrowserHelloAsync"/>, и решает замером.
    /// </para>
    /// </remarks>
    private static bool RefusedVersion(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Security.Authentication.AuthenticationException)
                return e.InnerException is not System.Net.Sockets.SocketException;
        }

        return false;
    }

    /// <summary>
    /// Читает ответ по уже установленному рукопожатию.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Единственная проба, отвечающая на вопрос «работает ли сайт». Остальные
    /// отвечают на «устанавливается ли соединение», а это, как выяснилось,
    /// разные вопросы: <c>steamcommunity.com</c> проходил все прежние проверки
    /// и при этом не открывался.
    /// </para>
    /// <para>
    /// Замершим поток считается по молчанию, а не по объёму: отсчёт идёт от
    /// последнего полученного байта. Медленный сайт подаёт признаки жизни
    /// и проходит, убитый замолкает совсем. Порогом по объёму такое не поймать —
    /// у страниц он разный, и всякое число было бы взято с потолка.
    /// </para>
    /// </remarks>
    /// <param name="path">
    /// Что просить: «/» у страницы, путь скрипта или стиля у подресурса.
    /// Подресурсы ищутся только у страницы — у подресурса их нет.
    /// </param>
    private static async Task<ProbeOutcome> ReadBodyAsync(
        SslStream ssl,
        string host,
        IReadOnlyList<IPAddress>? dialled,
        CancellationToken cancellationToken,
        string path = "/")
    {
        var stopwatch = Stopwatch.StartNew();
        int total = 0;
        bool page = path == "/";

        try
        {
            // Сжатие просим, как браузер, и это не косметика.
            //
            // Стояло identity — «отдай как есть», — и проверка тянула то,
            // чего браузер не тянет никогда. Замер 20.09: itch.io отдаёт
            // 110 636 Б без сжатия против 20 748 со сжатием, x.ai — 249 325
            // против 38 983. Второе число у x.ai почти упирается в потолок
            // в четверть мегабайта, то есть на одно имя уходил почти весь
            // отведённый объём.
            //
            // Платили за это ложными обрывами. Проверка идёт по ста семнадцати
            // именам подряд, и лишние двести килобайт на каждое — это та самая
            // теснота, из-за которой поток замирает и сайт объявляется
            // сломанным. В ту ночь itch.io и x.ai замерли на одном и том же
            // байте — 26 011, потом оба на 27 380: они стоят за одним узлом
            // 8.47.69.6, и узел одинаково отшивал обоих. Через минуту, в тишине,
            // оба дочитались целиком.
            //
            // Тело мы не разбираем вовсе — только считаем байты и читаем
            // строку состояния, а заголовки не сжимаются никогда. Значит
            // сжатие не стоит нам ничего, а Content-Length описывает сжатое
            // тело, и сравнение «дошло ли обещанное» остаётся верным: обе
            // стороны сравнения в одних и тех же байтах.
            var request = System.Text.Encoding.ASCII.GetBytes(
                $"GET {path} HTTP/1.1\r\nHost: {host}\r\n" +
                "User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64)\r\n" +
                $"Accept: {(page ? "text/html" : "*/*")}\r\nAccept-Encoding: gzip, deflate, br\r\n" +
                "Connection: close\r\n\r\n");

            using (var writeLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                writeLimit.CancelAfter(StallWindow);
                await ssl.WriteAsync(request, writeLimit.Token).ConfigureAwait(false);
            }

            var buffer = new byte[16 * 1024];
            int? status = null;
            long? promised = null;
            bool challenged = false;
            bool regionRefusal = false;
            bool offersHttp3 = false;
            bool chunked = false;
            string? moved = null;
            string? contentEncoding = null;
            bool headersParsed = false;

            // Буфер накопления заголовков: сервер вправе разбить строку статуса
            // и заголовки на несколько TLS-записей.
            var headerAcc = new MemoryStream(2048);

            // Последние байты потока — узнать конец ответа кусками (LastChunk) без аллокаций на каждый Read.
            var tailBuf = new byte[LastChunk.Length];
            int tailLen = 0;

            // Тело страницы целиком — ради ссылок на скрипты и стили, если
            // страница окажется слишком мала для заморозки (PageAssets).
            // Хранится, лишь пока она мала: большой и так достаточно.
            var kept = page ? new MemoryStream() : null;

            // Длина заголовков считается отдельно: Content-Length обещает
            // только тело, а total растёт с первого байта ответа. Без поправки
            // сравнение завышало бы полученное и объявляло страницу дочитанной
            // раньше времени.
            int header = 0;

            void ParseHeadersFrom(byte[] src, int len)
            {
                status = ParseStatus(src, len);
                promised = ParseContentLength(src, len);
                header = HeaderLength(src, len);
                challenged = IsBotChallenge(src, len);
                offersHttp3 = OffersHttp3(HeaderValue(src, len, "alt-svc"));

                // Отказ по стране бывает и переадресацией (в т. ч. относительной,
                // вида Location: /app-unavailable-in-region): claude.ai по настоящему
                // адресу — 302 на app-unavailable-in-region (замер 10.10).
                var rawLocation = HeaderValue(src, len, "Location");
                Uri? location = null;
                if (status is >= 300 and < 400 && !string.IsNullOrWhiteSpace(rawLocation))
                {
                    if (!Uri.TryCreate(rawLocation, UriKind.Absolute, out location))
                        Uri.TryCreate(new Uri($"https://{host}/"), rawLocation, out location);
                }

                regionRefusal = location is not null && PinPicker.IsRegionRefusal(location);

                chunked = HeaderValue(src, len, "Transfer-Encoding")?
                    .Contains("chunked", StringComparison.OrdinalIgnoreCase) == true;
                contentEncoding = HeaderValue(src, len, "Content-Encoding");

                if (status is >= 300 and < 400 && !regionRefusal)
                    moved = SameSiteRedirect(host, rawLocation);
            }

            const int KeptCap = 64 * 1024;

            while (total < EnoughBytes)
            {
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                silence.CancelAfter(StallWindow);

                int read;

                try
                {
                    read = await ssl.ReadAsync(buffer, silence.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Тишина при живом соединении — то самое, что ищем.
                    // Пара «пришло из обещанного» опознаёт класс с одного
                    // взгляда: обрыв на десятой доле — это убитый поток,
                    // а на девяти десятых — просто медленная страница.
                    return new ProbeOutcome
                    {
                        Ok = false,

                        // Тишина застала нас уже в разговоре — иначе читать
                        // было бы нечего. Это обрыв, а не несостоявшийся замер.
                        Started = total > 0,
                        Elapsed = stopwatch.Elapsed,
                        Detail = promised is { } expected
                            ? $"поток замер на {total} из {expected} Б, тишина {StallWindow.TotalSeconds:0} с"
                            : $"поток замер на {total} Б, тишина {StallWindow.TotalSeconds:0} с",
                        Received = total,
                    };
                }

                // Конец ответа: сервер сказал всё, что хотел. Для короткой
                // страницы это штатный и самый частый исход.
                if (read == 0)
                    break;

                if (!headersParsed)
                {
                    int take = (int)Math.Min(read, 16 * 1024 - headerAcc.Length);
                    if (take > 0)
                        headerAcc.Write(buffer, 0, take);

                    var raw = headerAcc.GetBuffer();
                    int rawLen = (int)headerAcc.Length;

                    if (HeaderLength(raw, rawLen) > 0 || rawLen >= 16 * 1024)
                    {
                        ParseHeadersFrom(raw, rawLen);
                        headersParsed = true;
                    }
                }

                total += read;
                AppendTail(tailBuf, ref tailLen, buffer, read);

                if (kept is not null && kept.Length < KeptCap)
                {
                    int keepTake = (int)Math.Min(read, KeptCap - kept.Length);
                    if (keepTake > 0)
                        kept.Write(buffer, 0, keepTake);
                }

                // Тело пришло целиком — дальше ждать нечего.
                //
                // Прежде выход был только через закрытие соединения или через
                // четверть мегабайта, и сайт, отдавший всё обещанное, но
                // соединение не закрывший, попадал в тишину на три секунды
                // и объявлялся оборванным. Разница между «поток убили» и «ответ
                // закончился» — в том, дошло ли обещанное; закрытие сокета
                // сервером к этому отношения не имеет и зависит от его
                // настроек, а не от нашей связи.
                if (promised is { } body && header > 0 && total - header >= body)
                    break;

                // Ответ кусками закончен последним, пустым куском — длины у него
                // нет, и прежде проба читала до закрытия соединения. На закрытии
                // и падала: 14.10 reborder.app (Next.js на Vercel, через туннель)
                // восемь раз из восьми — «оборвано на 3844 Б: указанные данные
                // не могут быть расшифрованы», при том что 3844 Б — это весь ответ
                // (643 Б заголовков, 3179 Б brotli и разметка кусков), а curl,
                // знающий конец кусков, получал страницу шесть раз из шести.
                // Вердикт выходил «туннель не доставил» у работающего сайта.
                if (chunked && tailLen == LastChunk.Length && tailBuf.AsSpan().SequenceEqual(LastChunk))
                    break;

                // Ответ, которому тело не положено, закончен на заголовках.
                // Перенаправление несёт всё нужное в Location, у 204 и 304
                // содержимого нет по определению — и Content-Length такие
                // ответы обычно не шлют вовсе, так что проверка выше
                // не срабатывает и читать приходится «до упора».
                //
                // Упор оказывался закрытием сессии, и стоило это строки
                // в отчёте: whatsapp.net отвечает «302 Found» в 403 байтах,
                // а проба звала это «Получено непредвиденное сообщение или
                // оно имеет неправильный формат» — то есть объявляла
                // мессенджер сломанным при работающем мессенджере.
                if (header > 0 && status is >= 300 and < 400 or 204 or 304)
                    break;
            }

            if (!headersParsed && headerAcc.Length > 0)
                ParseHeadersFrom(headerAcc.GetBuffer(), (int)headerAcc.Length);

            // Проверка на робота — не отказ. Cloudflare отвечает на неё тем же
            // 403, но с меткой cf-mitigated: challenge, и браузер её проходит
            // сам, а проба — нет. Замер 23.09: openai.com и claude.ai через
            // пин в hosts отвечали именно так, с узла во Франкфурте, и числились
            // «отказывает по стране», пока ChatGPT в браузере работал.
            bool cloudflare = challenged;

            // И отказ по стране — только тот, что страну называет. 27.10
            // themoviedb.org звался «отказывает по стране» при открытом в
            // браузере сайте: 403 был его собственной проверкой на робота,
            // «Just a moment…» через CloudFront, без метки Cloudflare. Настоящие
            // отказы того же прогона говорили словами: x.ai — «not available
            // in your region», Miro — «countries and regions». 451 — отказ
            // по закону, называть ему ничего не нужно.
            var said = status is 403 && kept is not null && header > 0 && kept.Length > header
                && PageAssets.Decode(kept.ToArray()[header..], chunked, contentEncoding) is { } refusal
                    ? VisibleText(refusal)
                    : null;

            var region = RegionPhrase(said);
            bool refused = regionRefusal || status is 451 || status is 403 && region is not null;

            challenged = !refused && (challenged || status is 403 && LooksLikeBotCheck(said));
            bool forbidden = status is 403 && !refused && !challenged;

            // Маленькая страница, пришедшая целиком, заморозки показать
            // не могла — в разметке ищутся скрипты и стили той же зоны,
            // и проба докачает их отдельно (WeighAssetsAsync).
            IReadOnlyList<string> assets = [];
            bool wall = false;

            if (kept is not null && header > 0 && kept.Length > header && NeedsAsset(status, refused, moved, total)
                && PageAssets.Decode(kept.ToArray()[header..], chunked, contentEncoding) is { } html)
            {
                assets = PageAssets.SameSite(host, html);

                // Проверка на робота с ответом 200 — метки Cloudflare у неё нет,
                // узнаётся по словам. Её скрипты своей зоны тоже докачиваются:
                // браузер их грузит, и заморозку ловят именно они (BotWall).
                wall = LooksLikeBotCheck(VisibleText(html));
            }

            return new ProbeOutcome
            {
                Ok = true,
                Refused = refused,
                Forbidden = forbidden,
                Elapsed = stopwatch.Elapsed,
                Detail = refused
                    ? region is not null
                        ? $"сайт ответил {status}: «{region}» — связь исправна, отказывает он сам"
                        : $"сайт ответил {status} — связь исправна, отказывает он сам"
                    : forbidden
                        ? $"сайт ответил {status} и причину не назвал — связь исправна"
                    : challenged
                        ? $"{(cloudflare ? "Cloudflare" : "сайт")} проверяет на робота — связь исправна, браузер проверку пройдёт"
                    : wall
                        ? $"вместо сайта — проверка на робота, {total} Б: саму страницу проба не видит"
                        : promised is { } size ? $"{total} из {size} Б" : $"{total} Б",
                Received = total,
                StatusCode = status,
                Moved = moved,
                Assets = assets,
                BotWall = wall,
                OffersHttp3 = offersHttp3,
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ProbeOutcome
            {
                Ok = false,
                Reset = IsReset(ex),
                Started = total > 0,
                Elapsed = stopwatch.Elapsed,
                Detail = total > 0
                    ? $"оборвано на {total} Б: {Explain(ex, dialled, 443)}"
                    : Explain(ex, dialled, 443),
                Received = total,
            };
        }
    }

    /// <summary>
    /// Стоит ли за этой страницей докачивать подресурс.
    /// </summary>
    /// <remarks>
    /// Только у ответа 200: отказ и переадресация уже сказали своё, а страница
    /// от <see cref="Signatures.FreezeTo"/> и больше заморозку показала бы сама.
    /// Порог по полученному целиком, с заголовками: ТСПУ считает байты
    /// соединения, а не тела. Проверка на робота с ответом 200 — тоже: её
    /// скрипт браузер качает первым, и на нём заморозка видна (lolz.team 05.11,
    /// <see cref="ProbeOutcome.BotWall"/>). До 05.11 проверку на робота пропускали.
    /// </remarks>
    internal static bool NeedsAsset(int? status, bool refused, string? moved, int total) =>
        status is 200 && !refused && moved is null && total < Signatures.FreezeTo;

    /// <summary>
    /// Докачивает подресурсы маленькой страницы и возвращает исход передачи
    /// с их учётом.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Замерший подресурс — это исход страницы: браузер без него её не
    /// покажет. Так 7tv.io со 148 Б главной и замерзающим API получает
    /// «обрыв после рукопожатия», а не «доступен» (замер 19.10).
    /// </para>
    /// <para>
    /// Подресурс, который не поднялся вовсе — не встал TCP, не прошло
    /// рукопожатие, — исход не меняет: страница по тому же адресу только
    /// что прошла, и один неудавшийся повтор говорит о тесноте проверки,
    /// а не о сайте. Пришедший целиком и большой закрывает вопрос; маленький
    /// уступает место следующему, но не больше <see cref="PageAssets.Tries"/>.
    /// </para>
    /// </remarks>
    private static async Task<ProbeOutcome> WeighAssetsAsync(
        string host,
        IPAddress? answered,
        IReadOnlyList<IPAddress> real,
        ProbeOutcome data,
        CancellationToken cancellationToken)
    {
        int silent = 0;

        foreach (var path in data.Assets.Take(PageAssets.Tries))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var asset = await FetchAssetAsync(host, answered, real, path, cancellationToken);

            // Тишина с нулевого байта у подресурса — не то же, что у страницы.
            // Страница с нулём байт зовётся «не состоялось»: соединение могло
            // быть отшито за очередь (whatsapp.net, 16.09). Но здесь страница
            // по тому же адресу только что прошла, и подресурс молчит после
            // удавшегося рукопожатия — так замерзал API 7tv на 0–3,6 КБ (19.10).
            // Один такой случай ещё прощается следующему подресурсу, два
            // подряд — обрыв.
            bool frozenAtStart = !asset.Ok && !asset.Started && asset.Received == 0;

            if (frozenAtStart)
                silent++;

            if (!asset.Ok && (asset.Started || silent >= 2))
            {
                return asset with
                {
                    Started = true,
                    Detail = $"страница {data.Received} Б прошла, {Shorten(path)}: {asset.Detail}",
                    Assets = [],
                };
            }

            // Большой подресурс пришёл целиком — путь проверен и без страницы,
            // так что и за проверкой на робота судить уже есть по чему.
            if (asset.Ok && !asset.Refused && !asset.Forbidden && asset.Received >= Signatures.FreezeTo)
            {
                return data with
                {
                    Detail = data.BotWall
                        ? $"проверка на робота {data.Received} Б; {Shorten(path)} {asset.Received} Б"
                        : $"{data.Detail}; {Shorten(path)} {asset.Received} Б",
                    Assets = [],
                    BotWall = false,
                };
            }
        }

        return data with { Assets = [] };
    }

    /// <summary>Путь подресурса для строки отчёта: без запроса и не длиннее полусотни знаков.</summary>
    private static string Shorten(string path)
    {
        var bare = path.Split('?')[0];

        return bare.Length <= 50 ? bare : "…" + bare[^49..];
    }

    /// <summary>
    /// Один подресурс отдельным соединением к тому же адресу.
    /// </summary>
    /// <remarks>
    /// К тому, что ответил за страницу: заморозка — свойство пути до адреса,
    /// и замер на соседнем адресе мерил бы другой путь.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA5359:Do not disable certificate validation",
        Justification = "Измеряется доходимость, а не доверие — как у страницы в WalkAsync.")]
    private static async Task<ProbeOutcome> FetchAssetAsync(
        string host,
        IPAddress? answered,
        IReadOnlyList<IPAddress> real,
        string path,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<IPAddress> talked = answered is null ? real : [answered];
        var (_, client, tcp) = await ConnectAnyAsync(host, 443, AddressFamily.InterNetwork, talked, cancellationToken);

        if (client is null)
            return tcp;

        using var live = client;
        using var ssl = new SslStream(live.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Timeout);

            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                },
                limit.Token);
        }
        catch (Exception ex)
        {
            return Refusal(ex, TimeSpan.Zero, talked);
        }

        return await ReadBodyAsync(ssl, host, talked, cancellationToken, path);
    }

    /// <summary>
    /// Длина заголовков вместе с пустой строкой; <c>0</c> — конец не найден.
    /// </summary>
    /// <remarks>
    /// Нужна, чтобы отличить полученное тело от полученного ответа целиком.
    /// Ноль означает «заголовки не поместились в первую порцию» — случай
    /// редкий, и полагаться на длину тогда нельзя.
    /// </remarks>
    internal static int HeaderLength(byte[] buffer, int length)
    {
        for (int i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n'
                && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i + 4;
            }
        }

        return 0;
    }

    /// <summary>Последний кусок ответа кусками: пустой кусок без хвостовых заголовков.</summary>
    /// <remarks>
    /// Узнаётся по концу потока, а не разбором кусков: тело сжатое и двоичное,
    /// и эти семь байт посреди него на границе чтения почти невозможны.
    /// Хвостовые заголовки после пустого куска сайты не шлют; пришли бы —
    /// проба дочитала бы до закрытия, как раньше.
    /// </remarks>
    internal static readonly byte[] LastChunk = "\r\n0\r\n\r\n"u8.ToArray();

    /// <summary>Обновляет кольцевой хвост последних <c>tailBuf.Length</c> байт без аллокаций.</summary>
    private static void AppendTail(byte[] tailBuf, ref int tailLen, byte[] buffer, int read)
    {
        int keep = tailBuf.Length;
        if (read >= keep)
        {
            Buffer.BlockCopy(buffer, read - keep, tailBuf, 0, keep);
            tailLen = keep;
            return;
        }

        int total = tailLen + read;
        if (total <= keep)
        {
            Buffer.BlockCopy(buffer, 0, tailBuf, tailLen, read);
            tailLen = total;
            return;
        }

        int shift = total - keep;
        Buffer.BlockCopy(tailBuf, shift, tailBuf, 0, tailLen - shift);
        Buffer.BlockCopy(buffer, 0, tailBuf, tailLen - shift, read);
        tailLen = keep;
    }

    /// <summary>Последние <paramref name="keep"/> байт потока после очередного чтения.</summary>
    internal static byte[] Tail(byte[] previous, byte[] buffer, int read, int keep)
    {
        if (keep <= 0)
            return [];

        if (read >= keep)
        {
            var only = new byte[keep];
            Buffer.BlockCopy(buffer, read - keep, only, 0, keep);
            return only;
        }

        int takePrev = Math.Min(previous.Length, keep - read);
        var result = new byte[takePrev + read];

        if (takePrev > 0)
            Buffer.BlockCopy(previous, previous.Length - takePrev, result, 0, takePrev);

        if (read > 0)
            Buffer.BlockCopy(buffer, 0, result, takePrev, read);

        return result;
    }

    /// <summary>
    /// Код состояния из начала ответа; <c>null</c>, если это не HTTP.
    /// </summary>
    /// <remarks>
    /// Различаются только 403 и 451, и намеренно. Прочие коды говорят о самой
    /// странице — 404, 500 и им подобные встречаются у исправных сайтов
    /// на корневом пути сплошь и рядом, и объявлять их блокировкой значило бы
    /// поднимать ложную тревогу вместо диагноза. А 451 введён именно для
    /// «недоступно по правовым причинам», и 403 у сетей доставки означает
    /// то же самое на деле.
    /// </remarks>
    /// <summary>
    /// Сколько байт обещано заголовком; <c>null</c>, если не сказано.
    /// </summary>
    /// <remarks>
    /// Заголовка может не быть вовсе — при <c>chunked</c> объём заранее
    /// неизвестен, и это не повод для тревоги. Пара «пришло из обещанного»
    /// нужна ровно затем, чтобы отличить убитый поток от медленного, а без
    /// обещанного остаётся просто «пришло», как и было.
    /// </remarks>
    internal static long? ParseContentLength(byte[] buffer, int length) =>
        HeaderValue(buffer, length, "Content-Length") is { } text && long.TryParse(text, out var size)
            ? size
            : null;

    /// <summary>
    /// Ответ — проверка Cloudflare «не робот ли вы», а не отказ сайта.
    /// </summary>
    /// <remarks>
    /// Код у неё тот же 403, что у отказа по стране, и по коду их
    /// не различить. Различает заголовок <c>cf-mitigated: challenge</c>:
    /// Cloudflare ставит его именно на проверку.
    /// </remarks>
    internal static bool IsBotChallenge(byte[] buffer, int length) =>
        string.Equals(HeaderValue(buffer, length, "cf-mitigated"), "challenge", StringComparison.OrdinalIgnoreCase);

    /// <summary>То, что человек увидел бы на странице: без скриптов, стилей и разметки.</summary>
    /// <remarks>
    /// Скрипты вырезаются целиком: страница отказа x.ai по стране тянет
    /// <c>/cdn-cgi/challenge-platform/…</c>, а в скрипте проверки TMDB есть
    /// «cookies blocked» — по ним вердикт решался бы чужими словами.
    /// </remarks>
    private static readonly System.Text.RegularExpressions.Regex ScriptStyleTag = new(
        @"<(script|style)\b[^>]*>.*?</\1\s*>",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline,
        TimeSpan.FromSeconds(1));

    private static readonly System.Text.RegularExpressions.Regex HtmlTag = new(
        "<[^>]*>",
        System.Text.RegularExpressions.RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly System.Text.RegularExpressions.Regex MultiWhitespace = new(
        @"\s+",
        System.Text.RegularExpressions.RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    internal static string VisibleText(string body)
    {
        if (string.IsNullOrEmpty(body))
            return string.Empty;

        try
        {
            var text = ScriptStyleTag.Replace(body, " ");
            text = HtmlTag.Replace(text, " ");
            return MultiWhitespace.Replace(WebUtility.HtmlDecode(text), " ").Trim();
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Фраза ответа, где сайт отказывает по стране или региону; <c>null</c> — страну он не назвал.
    /// </summary>
    /// <remarks>
    /// Нужны оба слова, отказа и места: «region» встречается и в разметке
    /// обычной страницы. Ответ API — тот же текст без разметки: у OpenAI это
    /// «Country, region, or territory not supported».
    /// </remarks>
    internal static string? RegionPhrase(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        var lower = text.ToLowerInvariant();

        if (!RefusalWords.Any(lower.Contains))
            return null;

        foreach (var place in PlaceWords)
        {
            int at = lower.IndexOf(place, StringComparison.Ordinal);

            if (at < 0)
                continue;

            int start = at == 0 ? 0 : text.LastIndexOfAny(PhraseEnds, at - 1) + 1;
            int end = text.IndexOfAny(PhraseEnds, at);

            if (end < 0)
                end = text.Length;

            // Длинная фраза режется вокруг слова о месте, а не с начала: у Miro
            // с начала в 120 знаков «countries» не попадало (27.10).
            if (end - start > 120)
            {
                int from = Math.Max(start, at - 70);
                int to = Math.Min(end, at + 50);

                if (from > start && text.IndexOf(' ', from) is var space and >= 0 && space < at)
                    from = space + 1;

                if (to < end && text.LastIndexOf(' ', to) is var last && last > at)
                    to = last;

                return (from > start ? "…" : "") + text[from..to].Trim() + (to < end ? "…" : "");
            }

            return text[start..end].Trim();
        }

        return null;
    }

    private static readonly string[] RefusalWords =
    [
        "not available", "unavailable", "not supported", "unsupported", "restrict", "blocked",
        "denied", "banned", "недоступ", "не доступ", "заблокир", "ограничен", "запрещ",
    ];

    // «Стран» без окончания нельзя: оно же начало «страницы».
    private static readonly string[] PlaceWords =
        ["region", "country", "countries", "territor", "стране", "страны", "регион"];

    private static readonly char[] PhraseEnds = ['.', '!', '?', '"', '{', '}'];

    /// <summary>Страница проверки на робота — по тексту, когда метки Cloudflare нет.</summary>
    /// <remarks>
    /// TMDB проверяет сам, через CloudFront, и метки <c>cf-mitigated</c> у него
    /// нет, а заголовок тот же: «Just a moment…», дальше «Checking your browser…»
    /// (замер 27.10).
    /// </remarks>
    internal static bool LooksLikeBotCheck(string? text) =>
        text is not null && BotCheckWords.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));

    /// <remarks>
    /// Русские слова и «enable JavaScript and cookies» — с 05.11, по ddosfilter
    /// у lolz.team: капча «Проверка безопасности… Подтвердите, что вы человек»
    /// и заглушка, где видна одна строка из noscript. Голое «enable JavaScript»
    /// не годится: так пишет в noscript любое одностраничное приложение.
    /// </remarks>
    private static readonly string[] BotCheckWords =
    [
        "just a moment", "checking your browser", "verify you are human", "verifying you are human",
        "captcha", "are you a robot", "ddos-guard", "enable javascript and cookies",
        "проверка безопасности", "что вы человек", "вы не робот",
    ];

    /// <summary>
    /// Объявлен ли в <c>alt-svc</c> HTTP/3: <c>h3=":443"</c>, а не старые черновики
    /// <c>h3-29</c> и не одно <c>clear</c>.
    /// </summary>
    internal static bool OffersHttp3(string? altSvc) =>
        altSvc is not null
        && altSvc.Split(',').Any(entry => entry.TrimStart().StartsWith("h3=", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Имя, на которое переадресует ответ, если это другое имя той же зоны.
    /// </summary>
    /// <remarks>
    /// Только https и только своя зона, как в окне выбора рецепта: апекс
    /// на www и обратно — самое частое, а уход на чужую зону — уже другой
    /// сайт со своим вердиктом. Тот же хост с другим путём — не переход:
    /// соединение, фильтр и адрес у него те же.
    /// </remarks>
    public static string? SameSiteRedirect(string host, string? location)
    {
        if (!Uri.TryCreate(location?.Trim(), UriKind.Absolute, out var target)
            || target.Scheme != Uri.UriSchemeHttps
            || !target.IsDefaultPort
            || target.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var a = target.Host.TrimEnd('.');
        var b = host.TrimEnd('.');

        return a.EndsWith("." + b, StringComparison.OrdinalIgnoreCase)
            || b.EndsWith("." + a, StringComparison.OrdinalIgnoreCase)
            ? a.ToLowerInvariant()
            : null;
    }

    internal static string? HeaderValue(byte[] buffer, int length, string name)
    {
        var head = System.Text.Encoding.ASCII.GetString(buffer, 0, Math.Min(length, 16 * 1024));

        foreach (var line in head.Split("\r\n"))
        {
            // Пустая строка — конец заголовков; дальше тело, и искать там
            // нечего.
            if (line.Length == 0)
                break;

            if (line.Length > name.Length && line[name.Length] == ':'
                && line.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(name.Length + 1)..].Trim();
            }
        }

        return null;
    }

    internal static int? ParseStatus(byte[] buffer, int length)
    {
        var head = System.Text.Encoding.ASCII.GetString(buffer, 0, Math.Min(length, 64));

        if (!head.StartsWith("HTTP/", StringComparison.Ordinal))
            return null;

        var parts = head.Split(' ');

        return parts.Length >= 2 && int.TryParse(parts[1], out var code) ? code : null;
    }

    /// <summary>
    /// Обычный HTTP на 80 порту.
    /// </summary>
    /// <remarks>
    /// Нужен, чтобы отличить вмешательство в TLS от закрытого маршрута:
    /// если по 80 порту хост отвечает, значит он достижим, и дело именно
    /// в рукопожатии.
    /// </remarks>
    private static async Task<ProbeOutcome> HttpAsync(
        string host,
        CancellationToken cancellationToken,
        IReadOnlyList<IPAddress>? dialled = null,
        IPAddress? via = null)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            TcpClient? client = null;

            try
            {
                if (via is not null)
                {
                    client = ProbePorts.Client(AddressFamily.InterNetwork);
                    using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    connectTimeout.CancelAfter(Timeout);
                    await client.ConnectAsync(via, 80, connectTimeout.Token).ConfigureAwait(false);
                }
                else if (dialled is { Count: > 0 })
                {
                    Exception? last = null;

                    foreach (var candidate in dialled)
                    {
                        if (candidate.AddressFamily != AddressFamily.InterNetwork)
                            continue;

                        // Новый сокет и таймаут на каждого кандидата: повторный ConnectAsync
                        // на уже отказавшем TcpClient падает в .NET на Windows.
                        var attempt = ProbePorts.Client(AddressFamily.InterNetwork);
                        try
                        {
                            using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            attemptTimeout.CancelAfter(Timeout);
                            await attempt.ConnectAsync(candidate, 80, attemptTimeout.Token).ConfigureAwait(false);
                            client = attempt;
                            break;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                        {
                            attempt.Dispose();
                            last = ex;
                        }
                        catch
                        {
                            attempt.Dispose();
                            throw;
                        }
                    }

                    if (client is null)
                    {
                        if (last is not null)
                            throw last;

                        client = ProbePorts.Client(AddressFamily.InterNetwork);
                        using var fallbackTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        fallbackTimeout.CancelAfter(Timeout);
                        await client.ConnectAsync(host, 80, fallbackTimeout.Token).ConfigureAwait(false);
                    }
                }
                else
                {
                    client = ProbePorts.Client(AddressFamily.InterNetwork);
                    using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    connectTimeout.CancelAfter(Timeout);
                    await client.ConnectAsync(host, 80, connectTimeout.Token).ConfigureAwait(false);
                }

                using var ioTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                ioTimeout.CancelAfter(Timeout);

                var request = System.Text.Encoding.ASCII.GetBytes(
                    $"HEAD / HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\nUser-Agent: NetZapret\r\n\r\n");

                var stream = client.GetStream();
                await stream.WriteAsync(request, ioTimeout.Token).ConfigureAwait(false);

                var buffer = new byte[512];
                int read = await stream.ReadAsync(buffer, ioTimeout.Token).ConfigureAwait(false);

                if (read <= 0)
                    return new ProbeOutcome { Ok = false, Elapsed = stopwatch.Elapsed, Detail = "пустой ответ" };

                var head = System.Text.Encoding.ASCII.GetString(buffer, 0, read);

                return new ProbeOutcome
                {
                    Ok = head.StartsWith("HTTP/", StringComparison.Ordinal),
                    Elapsed = stopwatch.Elapsed,
                    Detail = head.Split('\r')[0],
                };
            }
            finally
            {
                client?.Dispose();
            }
        }
        catch (Exception ex)
        {
            return new ProbeOutcome
            {
                Ok = false,
                Reset = IsReset(ex),
                Elapsed = stopwatch.Elapsed,
                Detail = Explain(ex, dialled, 80),
            };
        }
    }

    /// <summary>
    /// Переводит отказ на язык, на котором о нём можно думать.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Истёкший у нас таймаут приходит как «операция отменена», и в отчёте это
    /// выглядело сообщением от сети — будто хост так ответил. На деле ответа
    /// не было вовсе, и читающий вправе знать, что ждали мы, а не нам отказали.
    /// </para>
    /// <para>
    /// Отказ сокета называется своим именем и кодом. Прежде он приходил
    /// в отчёт системным текстом Windows — «Попытка установить соединение была
    /// безуспешной…», — где не различить отвергнутое соединение от
    /// недостижимой сети, а это разные поломки с разными виновниками.
    /// </para>
    /// <para>
    /// И то и другое сопровождается адресом, к которому шли. Без него строка
    /// говорит о хосте, а отвечал за неё, случалось, прибитый в hosts адрес
    /// или fakeip нашего же туннеля, — и человек чинил сайт, тогда как чинить
    /// надо было запись в файле.
    /// </para>
    /// </remarks>
    private static string Explain(Exception ex, IReadOnlyList<IPAddress>? dialled = null, int port = 0)
    {
        var where = At(dialled, port);

        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException socket)
                return $"{Name(socket.SocketErrorCode)} ({socket.ErrorCode}){where}";
        }

        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is OperationCanceledException)
                return $"нет ответа за {Timeout.TotalSeconds:0} с{where}";
        }

        // Обрыв посреди рукопожатия .NET называет по-английски — «Received an
        // unexpected EOF or 0 bytes from the transport stream.», — и эта строка
        // шла в отчёт и в ход подбора как есть (13.11, снимок владельца: колонка
        // итога из английских обрывков на каждом рецепте). Смысл один: сторона
        // закрыла соединение, ничего не ответив.
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is IOException io && io.Message.Contains("EOF", StringComparison.OrdinalIgnoreCase))
                return $"соединение закрыто без ответа{where}";
        }

        return ex.GetBaseException().Message + where;
    }

    /// <summary>Куда стучались — адрес и порт, а не только имя.</summary>
    private static string At(IReadOnlyList<IPAddress>? dialled, int port)
    {
        if (dialled is null || dialled.Count == 0)
            return string.Empty;

        var first = $", {dialled[0]}:{port}";

        // Соединение пробует все адреса подряд, поэтому назвать один и умолчать
        // об остальных значило бы приписать отказ ему одному.
        return dialled.Count == 1 ? first : $"{first} — всего адресов {dialled.Count}";
    }

    /// <summary>
    /// Как называется отказ сокета.
    /// </summary>
    /// <remarks>
    /// Имя из перечисления оставлено в скобках намеренно: по нему ищется
    /// объяснение, а перевод нужен, чтобы понять, не ища.
    /// </remarks>
    private static string Name(SocketError error) => error switch
    {
        SocketError.ConnectionRefused => "соединение отвергнуто, ConnectionRefused",
        SocketError.ConnectionReset => "соединение сброшено, ConnectionReset",
        SocketError.ConnectionAborted => "соединение прервано, ConnectionAborted",
        SocketError.TimedOut => "истекло время у системы, TimedOut",
        SocketError.HostUnreachable => "хост недостижим, HostUnreachable",
        SocketError.NetworkUnreachable => "сеть недостижима, NetworkUnreachable",
        SocketError.HostNotFound => "имя не разрешается, HostNotFound",
        SocketError.TryAgain => "имя не разрешилось с первого раза, TryAgain",
        SocketError.NoData => "у имени нет записи нужного типа, NoData",
        SocketError.AddressNotAvailable => "адрес недоступен, AddressNotAvailable",
        SocketError.NetworkDown => "сеть выключена, NetworkDown",
        SocketError.AccessDenied => "доступ запрещён, AccessDenied",
        _ => $"отказ сокета {error}",
    };

    /// <summary>
    /// Оборвано ли соединение удалённой стороной.
    /// </summary>
    /// <remarks>
    /// Именно этот признак отличает DPI от заглохшего маршрута: пакет RST
    /// приходит быстро и намеренно, тогда как закрытый маршрут даёт тишину
    /// до истечения времени.
    /// </remarks>
    private static bool IsReset(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException socket)
            {
                if (socket.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
                    return true;
            }

            // Обрыв посреди рукопожатия TLS приходит как неожиданный конец
            // потока — на уровне сокета его уже не видно.
            if (e is IOException io && io.Message.Contains("EOF", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Ищет имена, где системный резолвер даёт нерабочий адрес.
    /// </summary>
    /// <returns>Имена, у которых адрес от DoH работает, а системный — нет.</returns>
    /// <remarks>
    /// <para>
    /// Задумывалось как поиск подмены DNS, но так называть результат нельзя:
    /// снаружи не отличить подставленный оператором адрес от честного, до
    /// которого закрыт маршрут. Зато измеряемое различие само по себе
    /// осмысленно — и лечится сменой резолвера, что программа умеет.
    /// </para>
    /// <para>
    /// Две проверки, и обе нужны. Одного расхождения адресов мало: у крупных
    /// сайтов они раздаются по географии, и на этом проверка обвинила пять имён
    /// подряд (<c>youtube.com</c>, <c>telegram.org</c>, <c>facebook.com</c>
    /// и другие), где оба резолвера ответили честно. Одного сертификата тоже
    /// мало: <c>googlevideo.com</c> не обслуживает голое имя вовсе, и «адрес
    /// не предъявил сертификат» там ничего не значит. Поэтому сперва
    /// устанавливается точка отсчёта — что честный адрес сертификат
    /// предъявляет, — и лишь затем то же спрашивается у системного.
    /// </para>
    /// </remarks>
    public static async Task<IReadOnlyList<string>> FindBadSystemAddressesAsync(
        IReadOnlyList<string> hosts,
        CancellationToken cancellationToken)
    {
        // По четыре разом, а не по одному. Имена закрытые, и почти каждое
        // ждёт свои четыре секунды на молчащем адресе: замер 19.10 у владельца,
        // 12 имён по одному — 21–24 с в конце каждой проверки блокировок.
        // Порядок ответа — порядок имён: по нему строка и читается.
        using var slots = new SemaphoreSlim(4);

        var verdicts = await Task.WhenAll(hosts.Select(async host =>
        {
            await slots.WaitAsync(cancellationToken);

            try
            {
                return await SystemAddressIsBadAsync(host, cancellationToken);
            }
            finally
            {
                slots.Release();
            }
        }));

        return hosts.Where((_, i) => verdicts[i]).ToList();
    }

    /// <summary>Системный адрес имени не предъявляет его сертификата, а честный предъявляет.</summary>
    private static async Task<bool> SystemAddressIsBadAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            var system = (await Dns.GetHostAddressesAsync(host, cancellationToken))
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.ToString())
                .ToHashSet(StringComparer.Ordinal);

            if (system.Count == 0)
                return false;

            var doh = await DohResolveAsync(host, cancellationToken);

            if (doh.Count == 0)
                return false;

            if (system.Overlaps(doh))
                return false;

            // Адрес от DoH — точка отсчёта. Если и он не предъявляет
            // сертификата на это имя, сравнивать не с чем: так ведут себя
            // домены, у которых TLS живёт только на поддоменах
            // (googlevideo.com — ровно такой). Молчим.
            if (!await CertificateMatchesAsync(host, doh.First(), cancellationToken))
                return false;

            // Точка отсчёта есть: имя обслуживается по TLS, и честный
            // адрес это подтверждает. Раз системный не подтверждает,
            // дело именно в адресе — SNI-то в обоих случаях настоящий.
            return !await CertificateMatchesAsync(host, system.First(), cancellationToken);
        }
        catch (Exception)
        {
            // Неразрешимое имя — забота другой проверки.
            return false;
        }
    }

    /// <summary>
    /// Предъявляет ли адрес настоящий сертификат этого имени.
    /// </summary>
    /// <remarks>
    /// Единственный надёжный способ отличить подмену от географии. Проверка
    /// строгая, с цепочкой доверия: подставленный оператором адрес честного
    /// сертификата не покажет, а вот узел той же сети доставки — покажет.
    /// </remarks>
    private static async Task<bool> CertificateMatchesAsync(
        string host,
        string address,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);

            await client.ConnectAsync(IPAddress.Parse(address), 443, timeout.Token);

            using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);

            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions { TargetHost = host },
                timeout.Token);

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Имя, на которое ведёт CNAME; <c>null</c>, если не ведёт никуда.
    /// </summary>
    /// <remarks>
    /// Спрашивается только тогда, когда адреса не нашлось, и служит ровно
    /// одному различию: поломанная цепочка против пустой зоны. Ответ берётся
    /// у DoH, потому что системный резолвер на имя без адреса часто отвечает
    /// «нет такого хоста», не показав CNAME вовсе.
    /// </remarks>
    private static readonly HttpClient SharedDohJsonHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
    };

    private static async Task<string?> DohCanonicalNameAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Timeout);

            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(host)}&type=A");
            request.Headers.Accept.Add(new("application/dns-json"));

            using var response = await SharedDohJsonHttp.SendAsync(request, cts.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

            using var document = System.Text.Json.JsonDocument.Parse(json);

            if (!document.RootElement.TryGetProperty("Answer", out var answers))
                return null;

            foreach (var answer in answers.EnumerateArray())
            {
                // Тип 5 — CNAME. Числом, а не именем: в ответе формата
                // dns-json тип приходит числом.
                if (answer.TryGetProperty("type", out var type) && type.GetInt32() == 5
                    && answer.TryGetProperty("data", out var data))
                {
                    return data.GetString()?.TrimEnd('.');
                }
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    private sealed record HonestDoh(string Name, string Address, string TlsName, string Path);

    /// <summary>
    /// Независимые честные DoH-эталоны без цензуры для сверки мёртвых адресов и подмен.
    /// </summary>
    /// <remarks>
    /// Запросы идут по физическому адаптеру (<see cref="DnsSurvey.DohClient"/>)
    /// поверх HTTP/2, поэтому не попадают под <c>BuildDohRejects</c> в TUN
    /// и не зависят от одного-единственного 1.1.1.1 (у которого может быть
    /// тот же мёртвый пул CDN, что у 1.1.1.2, либо блок DoH у оператора).
    /// </remarks>
    private static readonly HonestDoh[] HonestDohResolvers =
    [
        new("Google", "8.8.4.4", "dns.google", "/dns-query"),
        new("Cloudflare", "1.1.1.1", "cloudflare-dns.com", "/dns-query"),
        new("Quad9", "9.9.9.9", "dns.quad9.net", "/dns-query"),
    ];

    private static readonly ConcurrentDictionary<(string Address, int? Nic), HttpClient> SharedHonestDohClients = new();

    private static HttpClient HonestDohClient(string address, int? nic) =>
        SharedHonestDohClients.GetOrAdd((address, nic), key => DnsSurvey.DohClient(key.Address, key.Nic, Timeout));

    private static async Task<IReadOnlyList<string>> QueryHonestDohAsync(
        HonestDoh resolver,
        string host,
        int? nic,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Timeout);

            var client = HonestDohClient(resolver.Address, nic);
            var answer = await DnsSurvey.DohQueryAsync(client, resolver.TlsName, resolver.Path, host, 1, cts.Token)
                .ConfigureAwait(false);

            if (answer is not { Code: 0 })
                return [];

            return answer.Addresses
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.ToString())
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    private static Task<(string Provider, string Address, IReadOnlyList<string> Addresses)?> FindWorkingAlternativeAsync(
        string host,
        IReadOnlySet<string> dead,
        CancellationToken cancellationToken)
    {
        int? nic = DnsSurvey.PhysicalInterface();
        var byName = HonestDohResolvers.ToDictionary(r => r.Name, StringComparer.Ordinal);

        return PickWorkingAlternativeAsync(
            HonestDohResolvers.Select(r => r.Name).ToList(),
            dead,
            (name, ct) => QueryHonestDohAsync(byName[name], host, nic, ct),
            AnswersAsync,
            cancellationToken);
    }

    /// <summary>
    /// Ищет рабочий IPv4-адрес у независимых эталонных резолверов взамен молчащих <paramref name="dead"/>.
    /// </summary>
    /// <remarks>
    /// Все резолверы опрашиваются параллельно, и первый подтверждённый рабочий адрес
    /// отменяет оставшиеся запросы — один заблокированный DoH не задерживает проверку.
    /// </remarks>
    internal static async Task<(string Provider, string Address, IReadOnlyList<string> Addresses)?> PickWorkingAlternativeAsync(
        IReadOnlyList<string> providers,
        IReadOnlySet<string> dead,
        Func<string, CancellationToken, Task<IReadOnlyList<string>>> resolve,
        Func<string, CancellationToken, Task<bool>> answers,
        CancellationToken cancellationToken)
    {
        if (providers.Count == 0)
            return null;

        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = linked.Token;
        var checkedIps = new ConcurrentDictionary<string, Task<bool>>(StringComparer.Ordinal);

        async Task<(string Provider, string Address, IReadOnlyList<string> Addresses)?> ProbeProviderAsync(string provider)
        {
            try
            {
                var raw = await resolve(provider, token).ConfigureAwait(false);
                var valid = new List<string>();

                foreach (var item in raw)
                {
                    if (!IPAddress.TryParse(item, out var ip)
                        || ip.AddressFamily != AddressFamily.InterNetwork
                        || IsStub(ip)
                        || TunnelHealth.IsFakeIp(ip)
                        || DnsSpoof.IsPrivate(ip))
                    {
                        continue;
                    }

                    valid.Add(ip.ToString());
                }

                // Пробуем до двух новых адресов от резолвера: у CDN вроде Akamai один
                // ответ может содержать адреса из двух разных /24-подсетей.
                int tried = 0;

                foreach (var candidate in valid)
                {
                    if (dead.Contains(candidate))
                        continue;

                    if (tried >= 2)
                        break;

                    tried++;

                    var ok = await checkedIps.GetOrAdd(
                        candidate,
                        ip => SafeAnswersAsync(ip, answers, token)).ConfigureAwait(false);

                    if (ok)
                        return (provider, candidate, valid);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }

            return null;
        }

        static async Task<bool> SafeAnswersAsync(
            string ip,
            Func<string, CancellationToken, Task<bool>> probe,
            CancellationToken ct)
        {
            try
            {
                return await probe(ip, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        }

        var pending = providers.Select(ProbeProviderAsync).ToList();

        try
        {
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(finished);

                if (await finished.ConfigureAwait(false) is { } hit)
                {
                    linked.Cancel();
                    return hit;
                }
            }

            return null;
        }
        finally
        {
            // Гасим оставшиеся ветки и освобождаем linked только после их завершения,
            // чтобы не получить ObjectDisposedException в ещё идущей ветке.
            linked.Cancel();
            if (pending.Count > 0)
            {
                _ = Task.WhenAll(pending).ContinueWith(
                    _ => linked.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                linked.Dispose();
            }
        }
    }

    private static async Task<HashSet<string>> DohResolveAsync(string host, CancellationToken cancellationToken)
    {
        int? nic = DnsSurvey.PhysicalInterface();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = linked.Token;
        var pending = HonestDohResolvers
            .Select(r => QueryHonestDohAsync(r, host, nic, token))
            .ToList();

        try
        {
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(finished);

                IReadOnlyList<string> ips;
                try
                {
                    ips = await finished.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    continue;
                }

                if (ips.Count > 0)
                {
                    linked.Cancel();
                    return ips.ToHashSet(StringComparer.Ordinal);
                }
            }
        }
        finally
        {
            linked.Cancel();
            if (pending.Count > 0)
            {
                _ = Task.WhenAll(pending).ContinueWith(
                    _ => linked.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                linked.Dispose();
            }
        }

        // Запасной JSON-запрос к 1.1.1.1, если все прямые HTTP/2-клиенты не ответили.
        var fallback = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(Timeout);

            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(host)}&type=A");
            request.Headers.Accept.Add(new("application/dns-json"));

            using var response = await SharedDohJsonHttp.SendAsync(request, cts.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

            using var document = System.Text.Json.JsonDocument.Parse(json);

            if (!document.RootElement.TryGetProperty("Answer", out var answers))
                return fallback;

            foreach (var answer in answers.EnumerateArray())
            {
                if (answer.TryGetProperty("data", out var data)
                    && IPAddress.TryParse(data.GetString(), out var address)
                    && address.AddressFamily == AddressFamily.InterNetwork)
                {
                    fallback.Add(address.ToString());
                }
            }
        }
        catch (Exception)
        {
        }

        return fallback;
    }
}

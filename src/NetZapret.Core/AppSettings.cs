using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetZapret.Core.Rules;

namespace NetZapret.Core;

/// <summary>
/// Выбор пользователя: что запускать и как.
/// </summary>
/// <remarks>
/// Появились ради меню. До него режим жил в файле правил, а пресет и сервер —
/// в аргументах командной строки, и запомнить выбор между запусками было негде.
/// Здесь же лежит то, что человек выбирает руками; сами правила остаются
/// в своём YAML и этим файлом не переписываются.
/// </remarks>
public sealed record AppSettings
{
    /// <summary>Ссылка на подписку.</summary>
    public string? SubscriptionUrl { get; init; }

    /// <summary>
    /// Базовый файл правил. Поверх него накладывается пользовательский слой
    /// из <see cref="Rules.UserRulesFile.DefaultPath"/>.
    /// </summary>
    /// <remarks>
    /// По умолчанию — рабочий <c>rules.yaml</c>, а не <c>rules.example.yaml</c>.
    /// Ссылка на пример однажды уже стоила поломки: конфиг пересобрался
    /// из примера, и Telegram потерял маршрут через VPN.
    /// </remarks>
    public string RulesPath { get; init; } = AppPaths.ConfigPath("rules.yaml");

    /// <summary>
    /// Режим работы. Перекрывает значение из файла правил.
    /// </summary>
    /// <remarks>
    /// Перекрытие, а не правка YAML: файл правил пишет человек, там комментарии
    /// и порядок строк, и лезть в него из меню значит рано или поздно его испортить.
    /// </remarks>
    public OperatingMode Mode { get; init; } = OperatingMode.Selective;

    /// <summary>
    /// Поднимать ли winws2; <c>null</c> — выводится из режима.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Допускает пустоту намеренно, и это устройство перехода. У людей
    /// в настройках записан режим и больше ничего; прочитав пустое поле
    /// как «выключено», мы сняли бы им десинк молча — при том, что они
    /// ничего не просили.
    /// </para>
    /// <para>
    /// Пустое значит «не задавали», и тогда ответ берётся у режима.
    /// Заполняется оно при первом же щелчке по выключателю, и с этого
    /// мгновения решает уже оно.
    /// </para>
    /// </remarks>
    public bool? DesyncEnabled { get; init; }

    /// <summary>Поднимать ли туннель; <c>null</c> — выводится из режима.</summary>
    public bool? TunnelEnabled { get; init; }

    /// <summary>
    /// Отправлять в туннель всё, включая «напрямую» и «десинк».
    /// </summary>
    /// <remarks>
    /// <para>
    /// См. <see cref="EngineChoice.IgnoreExclusions"/>. До 23.09 отменяла
    /// одно правило, на российские сети; ключ в файле остался прежним,
    /// чтобы записанный выбор не пропал при обновлении.
    /// </para>
    /// <para>
    /// Допускает пустоту наравне с прочими тремя, и это выяснилось
    /// проверкой. Прежний режим «без исключений» означал в точности эту
    /// настройку, и у того, кто им пользовался, поле не записано — а
    /// прочитанное как «выключено» вернуло бы ему российские сети
    /// напрямую, молча изменив поведение.
    /// </para>
    /// </remarks>
    [JsonPropertyName("IgnoreRussianExclusions")]
    public bool? IgnoreExclusions { get; init; }

    /// <summary>
    /// Что поднято, двумя выключателями.
    /// </summary>
    /// <remarks>
    /// Задумка владельца 21.09: вместо одного поля с пятью значениями —
    /// два выключателя движков и охват туннеля. Прежний режим остаётся
    /// и выводится отсюда: на его языке говорят конфиг движка, отчёты
    /// и правила, и переводить их все разом значило бы менять полпрограммы
    /// одной правкой.
    ///
    /// В файл не пишется: собирается из <see cref="DesyncEnabled"/>,
    /// <see cref="TunnelEnabled"/> и <see cref="IgnoreExclusions"/>, а при
    /// чтении выводится заново. Прежде блок «Engines» ложился в netzapret.json
    /// вместе с вычисляемыми TunnelTakesAll, DesyncRuns и прочими — и читался
    /// как второе, спорящее с первым место тех же настроек.
    /// </remarks>
    [JsonIgnore]
    public EngineChoice Engines
    {
        get
        {
            var fromMode = EngineChoice.FromMode(Mode);

            return new EngineChoice
            {
                Desync = DesyncEnabled ?? fromMode.Desync,
                Tunnel = TunnelEnabled ?? fromMode.Tunnel,
                IgnoreExclusions = IgnoreExclusions ?? fromMode.IgnoreExclusions,
            };
        }
    }

    /// <summary>
    /// Записывает выбор — и выключатели, и выведенный из них режим.
    /// </summary>
    /// <remarks>
    /// Режим пишется тоже, а не только выключатели. Его читают конфиг
    /// движка, отчёты и консоль, и оставленный отставшим он развёл бы
    /// показания: окно говорило бы одно, движок делал другое.
    /// </remarks>
    public AppSettings With(EngineChoice choice) => this with
    {
        Mode = choice.Mode,
        DesyncEnabled = choice.Desync,
        TunnelEnabled = choice.Tunnel,
        IgnoreExclusions = choice.IgnoreExclusions,
    };

    /// <summary>Название пресета Zapret; <c>null</c> — не запускать десинк.</summary>
    /// <remarks>
    /// <para>
    /// По умолчанию — Universal V15 Lite: он идёт в сборке и покрывает больше всего
    /// случаев (включая YT FIX для зарубежных узлов YouTube, QUIC для Discord и чистую
    /// IP-секцию Cloudflare TCP с наложением 4pda). Пустое значение означало бы, что при первом запуске десинк
    /// молча не работает, а человек об этом узнаёт по неоткрывающимся сайтам.
    /// Если такого пресета нет, обзор состояния скажет об этом прямо.
    /// </para>
    /// <para>
    /// Был V8, стал V9: тот же набор плюс семь секций с рецептами, которые
    /// владелец подобрал вручную и проверил на живой сети — Valheim,
    /// Instagram, Facebook, SoundCloud, Speedtest, Medium, VirusTotal.
    /// Прежде они жили переопределениями в rules.user.yaml и терялись
    /// при сбросе настроек; теперь это часть пресета.
    /// </para>
    /// <para>
    /// Был V9, стал V10: те же секции, но имена в них идут списками.
    /// В V9 они стояли строкой <c>--hostlist-domains</c>, а она поддоменов
    /// не покрывает, и www.facebook.com проходил мимо своей секции.
    /// Плюс GitHub и приложение Bluesky, которым рецепт выбран после V9.
    /// </para>
    /// <para>
    /// Был V10, стал V11 Lite (владелец, 03.10) — по замерам того же дня.
    /// UDP в winws2 — только QUIC, голос Discord и AnyDesk: всё прочее под
    /// перехватом платило winws2 за каждый новый поток, игры в том числе.
    /// «discord.com (IP fallback)» стоит последней — её подделка SYN нужна
    /// сайтам Cloudflare, а ClientHello достаётся их секциям по именам; и своя
    /// секция для Cloudflare 8.6.112.x. На 14 нейтральных сайтах — 31 удачное
    /// рукопожатие из 42 против 12–18 у V10; полная проверка блокировок —
    /// 149 имён из 153.
    /// </para>
    /// <para>
    /// Был V11 Lite, стал V12 Lite (владелец, 19.10): тот же пресет и секция
    /// «Hetzner TCP» над IP fallback. Провайдер пускает к иностранному хостингу
    /// только «белые» имена; замер 19.10 на V12 Lite, A/B/A профилем pass:
    /// ответ API 7tv в 112 КБ — 10 из 10 с секцией, 0 из 5 без неё;
    /// www.hetzner.com и docs.hetzner.com — 4 из 4 и 0 из 2, nextcloud.com —
    /// 4 из 4 и 1 из 2; keys.openpgp.org, forum.syncthing.net и framagit.org
    /// открываются и так, с секцией — тоже (12 из 12).
    /// </para>
    /// <para>
    /// Был V12 Lite, стал V13 Lite (владелец, 10.11): тот же пресет, у X —
    /// наложение приветствием 4pda и по адресам, и новой секцией по именам
    /// (x.com и t.co переехали на Cloudflare вне ipset-twitter). Замер 10.11
    /// тем рецептом через живой десинк — 17 запросов к X из 18.
    /// </para>
    /// <para>
    /// Был V13 Lite, стал V14 Lite (07.12): встроенный YT FIX (малое окно с удвоением
    /// до 131 КБ и quic_upgrade из Flowseal 2.0.0 в QUIC-секциях YouTube — A/B/A 120/120
    /// против 127/150) и секция «discord.com (QUIC по имени)» выше «Discord UDP» (15/15
    /// против 0/15). Полный V14 — те же правки поверх полного UDP от V13.
    /// </para>
    /// <para>
    /// Был V14 Lite, стала тройка V15 (27.12): <c>Universal V15 Lite</c> (основной,
    /// узкий UDP) и <c>Universal V15</c> (полный UDP) добавляют чистую IP-секцию
    /// «Cloudflare TCP (IP)» (15 официальных IPv4 CIDR с <c>--filter-l7=tls,http</c>
    /// и наложением 4pda: A/B/A 27.12 — 6/6 сломанных Cloudflare и 0/34 регрессий),
    /// а <c>Universal V15 Max</c> добавляет рискованный широкий охват (<c>ipset-all</c>
    /// с исключением РФ, DigitalOcean и OVH + подделка QUIC для Cloudflare и зарубежных сетей).
    /// </para>
    /// <para>
    /// Смена касается только новых установок. Настройки переживают обновление
    /// намеренно — в них работа человека, — поэтому у тех, кто уже запускался,
    /// останется прежний выбор, и меняется он в меню. Исключения — разовые
    /// переводы: всех на V11 Lite (<see cref="PresetOnce"/>, 03.10), с V11 Lite
    /// на V12 Lite (<see cref="LiteToV12Once"/>, 19.10), с V12 на V13
    /// (<see cref="V12ToV13Once"/>, 10.11), с V13 / V13 YT FIX на V14 и с V13 Lite
    /// на V14 Lite (<see cref="V13ToV14Once"/>, 07.12) и с V14 / V14 Lite на V15 / V15 Lite
    /// (<see cref="V14ToV15Once"/>, 27.12).
    /// </para>
    /// </remarks>
    public string? PresetName { get; init; } = DefaultPresetName;

    public const string DefaultPresetName = "Universal V15 Lite";

    /// <summary>Тег сервера либо <c>null</c> для автоподбора по задержке.</summary>
    public string? PreferredServer { get; init; }

    public string ProxyConfigPath { get; init; } = AppPaths.RuntimePath("singbox.json");

    /// <summary>Заводить в туннель только трафик прокси.</summary>
    public bool ProxyOnly { get; init; } = true;

    /// <summary>Проверять не только порт, но и реальный проход трафика.</summary>
    public bool VerifyTraffic { get; init; }

    /// <summary>
    /// Как движок туннеля спрашивает имена: напрямую, через туннель или сам решает.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Через туннель запрос от прочего трафика неотличим, и перекрыть его
    /// отдельно нельзя — в августе 2026 несколько российских операторов
    /// перекрывали прямой DoH. Цена — зависимость от туннеля: 30.09 у владельца
    /// при «через туннель» заминка выхода клала DNS всей машины.
    /// </para>
    /// <para>
    /// «Авто» — по умолчанию с 05.10 (владелец). С 19.10 оно значит «напрямую,
    /// туннель — только при отказе прямого пути»: раз в проверку надзор
    /// спрашивает резолвер движка через физический адаптер, и, пока тот
    /// не отвечает по DoH, ступени идут по очереди — тот же резолвер по TCP
    /// (с 20.10), запасной резолвер (с 25.10), туннель, если он пропускает
    /// трафик; назад — после двух ответов подряд (<c>DnsLadder</c>,
    /// <c>SupervisedService.ApplyDnsPathAsync</c>). До 19.10 «авто» уводило
    /// DNS в туннель, как только тот пропускал трафик, и сайты мимо VPN
    /// получали адреса у выхода — замер 06.10.
    /// Прежний выключатель «через туннель» (<c>DnsThroughTunnel</c>)
    /// не читается: у всех, кто обновился, стоит «авто».
    /// </para>
    /// <para>
    /// Без туннеля («Десинк») «авто» значит «напрямую»: поднимать движок
    /// ради одного DNS (<see cref="NeedsDnsEngine"/>) — только по прямому
    /// выбору «через туннель».
    /// </para>
    /// </remarks>
    public DnsRoute DnsVia { get; init; } = DnsRoute.Auto;

    /// <summary>
    /// Режим маршрутизации DNS движка (<see cref="Core.DnsMode"/>); <c>null</c> — выводится
    /// из прежнего <see cref="DnsVia"/> ради плавного перехода существующих конфигов.
    /// </summary>
    public DnsMode? DnsMode { get; init; }

    /// <summary>Действующий режим маршрутизации DNS с учётом обратной миграции <see cref="DnsVia"/>.</summary>
    [JsonIgnore]
    public DnsMode EffectiveDnsMode => DnsMode ?? DnsModes.FromLegacyRoute(DnsVia);

    /// <summary>
    /// Включать ли DNS-движок (<c>sing-box</c> в режиме TUN + DoH) в режиме «Десинк» без VPN;
    /// <c>null</c> — выводится из прежнего <c>DnsVia == DnsRoute.Tunnel</c> (обратная совместимость).
    /// </summary>
    /// <remarks>
    /// Отделено от пути DNS после аудита 17.12.2026: прежде один выпадающий список в «Десинке»
    /// одновременно включал DNS-движок, из-за чего выбор «через туннель» работал напрямую, а при
    /// «напрямую» тумблер <see cref="DnsLeakGuard"/> оставался зелёным при снятой защите WFP.
    /// </remarks>
    public bool? DnsEngineInDesync { get; init; }

    /// <summary>Действующий флаг запуска DNS-движка в режиме «Десинк».</summary>
    [JsonIgnore]
    public bool EffectiveDnsEngineInDesync => DnsEngineInDesync ?? (DnsVia == DnsRoute.Tunnel);

    /// <summary>
    /// Отдельный резолвер для прямого DNS в режиме <see cref="Core.DnsMode.Split"/>;
    /// <c>null</c> — используется общий <see cref="DnsServer"/> (умолчания NetZapret не навязываются).
    /// </summary>
    public string? DirectDnsServer { get; init; }

    /// <summary>
    /// Отдельный резолвер для туннельного DNS в режиме <see cref="Core.DnsMode.Split"/>;
    /// <c>null</c> — используется общий <see cref="DnsServer"/>.
    /// </summary>
    public string? TunnelDnsServer { get; init; }

    /// <summary>Действующий адрес прямого DNS (<see cref="DirectDnsServer"/> или <see cref="DnsServer"/>).</summary>
    [JsonIgnore]
    public string EffectiveDirectDnsServer =>
        string.IsNullOrWhiteSpace(DirectDnsServer) ? DnsServer : DirectDnsServer.Trim();

    /// <summary>Действующий адрес туннельного DNS (<see cref="TunnelDnsServer"/> или <see cref="DnsServer"/>).</summary>
    [JsonIgnore]
    public string EffectiveTunnelDnsServer =>
        string.IsNullOrWhiteSpace(TunnelDnsServer) ? DnsServer : TunnelDnsServer.Trim();

    /// <summary>
    /// Куда отправлять DNS-запросы доменов категории <c>desync</c> в режиме <see cref="Core.DnsMode.Split"/>.
    /// По умолчанию — напрямую (с авто-десинком SNI), чтобы десинк не зависел от здоровья VPN.
    /// </summary>
    public DesyncDnsRoute DesyncDnsVia { get; init; } = DesyncDnsRoute.Direct;

    /// <summary>
    /// Разрешить автоматический откат на нешифрованный <c>TCP:53</c> (<c>remote-tcp</c>) при отказе DoH.
    /// Выключено по умолчанию (аудит 17.12.2026): при блокировке DoH сторож должен уходить только
    /// на запасной шифрованный DoH или в туннель, не сливая имена открытым текстом провайдеру/НСДИ.
    /// </summary>
    public bool AllowPlaintextTcpFallback { get; init; }

    /// <summary>
    /// Автоматически добавлять SNI прямых зарубежных DoH/DoT-резолверов в профиль десинка <c>winws2</c>
    /// (<c>runtime/desync-doh.txt</c>), исключая российские резолверы.
    /// </summary>
    public bool AutoDesyncDirectDoh { get; init; } = true;

    /// <summary>
    /// Направлять локальные зоны домашней сети (<c>.lan</c>, <c>.local</c>, <c>.home.arpa</c>)
    /// в DNS роутера при включённом <see cref="DnsLeakGuard"/> (если роутер доступен в LAN),
    /// иначе отвечать <c>NXDOMAIN</c> без утечки наружу.
    /// </summary>
    public bool UseRouterForLocalZones { get; init; } = true;

    /// <summary>
    /// Игнорировать персональные настройки <c>dns:</c> в правилах маршрутов (<c>rules.user.yaml</c>)
    /// и резолвить все домены строго по глобальному режиму DNS. По умолчанию выключено.
    /// </summary>
    public bool IgnoreRouteDns { get; init; }

    /// <summary>Именованные профили DNS для точечного назначения правилам в <c>rules.user.yaml</c> (поле <c>dns:</c>).</summary>
    public IReadOnlyList<DnsProfile> DnsProfiles { get; init; } = [];

    /// <summary>
    /// Ставит <see cref="DnsMode"/> и синхронизирует прежнее поле <see cref="DnsVia"/>
    /// для совместимости со старыми модами и диагностикой, сохраняя выбор <see cref="DnsEngineInDesync"/>.
    /// </summary>
    public AppSettings WithDnsMode(DnsMode mode) => this with
    {
        DnsMode = mode,
        DnsVia = DnsModes.ToLegacyRoute(mode),
        DnsEngineInDesync = DnsEngineInDesync ?? EffectiveDnsEngineInDesync,
    };

    /// <summary>
    /// Что делать с DNS адаптеров Windows: не трогать, поставить «автоматически»
    /// или вписать выбранный резолвер (<c>AdapterDns</c> в NetZapret.Proxy).
    /// </summary>
    /// <remarks>
    /// <para>
    /// С 08.11 (обсуждение №55, решение владельца). До того программа DNS
    /// адаптеров только читала: подмена системного резолвера ломает то, что
    /// от него зависит, и переживает удаление программы. Теперь — по выбору
    /// человека, и по умолчанию по-прежнему «не трогать».
    /// </para>
    /// <para>
    /// Записанное остаётся, как ручная правка в свойствах адаптера: ни
    /// остановка движков, ни выход его не возвращают (тоже решение владельца).
    /// Окно при запуске ставит выбранное заново — тем адаптерам, у которых
    /// стоит не оно (новый адаптер, правка руками).
    /// </para>
    /// </remarks>
    public AdapterDnsMode AdapterDns { get; init; } = AdapterDnsMode.Keep;


    /// <summary>Апстрим DNS; адресом, не именем.</summary>
    /// <remarks>
    /// 8.8.4.4, а не 8.8.8.8: с 3 июля многие операторы закрыли 8.8.8.8
    /// по TCP — DoH и DoT, — а 8.8.4.4 оставили (вики Zapret GUI). Туннель
    /// ходит к апстриму именно по DoH, и там, где закрыто, он оставался
    /// без имён. У владельца 27.09 отвечают оба, 200 за 80 мс, так что
    /// смена ничего не стоит и там, где блокировки нет.
    /// </remarks>
    public string DnsServer { get; init; } = GoogleDns;

    /// <summary>
    /// Запасной резолвер движка по DoH (<c>DnsSpare</c>); <c>null</c> — подбирается
    /// автоматически (Google <c>8.8.4.4</c>, или Cloudflare <c>1.1.1.1</c>, если основным выбран Google).
    /// </summary>
    public string? SpareDnsServer { get; init; }

    /// <summary>
    /// Сама раз в 6 часов (до 05.11 — раз в сутки) менять мёртвые пины к посредникам на живые (<c>PinRefresh</c>).
    /// </summary>
    /// <remarks>
    /// Владелец 03.11: «их банят только так… стоит внедрить автозамену серверов»,
    /// «добавь возможность вкл выкл автозамену». Включено по умолчанию: выбрано
    /// «сама, с проверкой». Кнопка «Проверить» на вкладке DNS работает и при выключенной.
    /// </remarks>
    public bool AutoRepin { get; init; } = true;

    /// <summary>
    /// Подделки, выбранные у секций пресета в «Десинке» (<c>FakeChoice</c>).
    /// </summary>
    /// <remarks>
    /// Обсуждение №51 (03.11): выбор фейков в окне, без правки файлов пресета.
    /// Пусто — всё как в пресете.
    /// </remarks>
    public IReadOnlyList<FakeSwap> FakeSwaps { get; init; } = [];

    /// <summary>Для PBR роутер должен получить реальные DNS-запросы, а не только прямой трафик сайта.</summary>
    public bool UseRouterDns { get; init; }
    public string RouterDnsAddress { get; init; } = "192.168.1.1";

    /// <summary>
    /// Шифрованный DNS через dnscrypt-proxy (<see cref="NetZapret.Core.DnsCrypt"/>): ключ режима;
    /// <c>null</c> — резолвер по DoH из <see cref="DnsServer"/>. DNS роутера сильнее.
    /// </summary>
    public string? DnsCrypt { get; init; }

    /// <summary>Режим dnscrypt-proxy, если он действует: выбран и не перебит DNS роутера.</summary>
    [JsonIgnore]
    public DnsCryptMode? DnsCryptActive => UseRouterDns ? null : NetZapret.Core.DnsCrypt.Parse(DnsCrypt);

    /// <summary>
    /// Пользовательский DNS-резолвер от активного мода (<see cref="CustomDnsResolvers"/>):
    /// квалифицированный ключ вида <c>&lt;modId&gt;:&lt;resolverId&gt;</c>;
    /// <c>null</c> — обычный резолвер из <see cref="DnsServer"/>. DNS роутера и <see cref="DnsCrypt"/> сильнее.
    /// </summary>
    public string? ModDns { get; init; }

    /// <summary>
    /// Активный DNS-резолвер от мода, если выбран, мод сейчас загружен и выбор не перебит DNS роутера или <see cref="DnsCrypt"/>.
    /// Если мод выключен или удалён, возвращает <c>null</c>, и программа безопасно возвращается на <see cref="DnsServer"/>.
    /// </summary>
    [JsonIgnore]
    public CustomDnsResolver? ModDnsActive =>
        UseRouterDns || DnsCryptActive is not null || string.IsNullOrWhiteSpace(ModDns)
            ? null
            : CustomDnsResolvers.Find(ModDns);

    /// <summary>Адрес Google, который работает по DoH и там, где 8.8.8.8 закрыт.</summary>
    public const string GoogleDns = "8.8.4.4";

    /// <summary>Адрес Mullvad, убранного из резолверов 10.10: DoH у владельца не отвечал.</summary>
    internal const string MullvadDns = "194.242.2.2";

    /// <summary>
    /// Выбирать апстрим самому — быстрейший по DoH после каждого обзора.
    /// </summary>
    /// <remarks>
    /// Отзыв пользователя 25.09: резолвер при знакомстве не выбирается,
    /// а подобрать его по задержке из места человека — дело программы.
    /// Выбор руками автовыбор выключает: иначе следующий обзор молча
    /// отменил бы решение человека.
    /// </remarks>
    public bool DnsAuto { get; init; }

    /// <summary>Перечитать подписку только после того, как штатный сторож не нашёл живых выходов.</summary>
    public bool RefreshSubscriptionWhenNoLiveExits { get; init; }

    /// <summary>
    /// Game filter поверх пресета: десинк начала соединений игр.
    /// </summary>
    /// <remarks>
    /// Выключен по умолчанию: экспериментальный, перенесён с Flowseal
    /// по просьбе пользователя 25.09. Выключенный не меняет в запуске
    /// winws2 ничего. См. NetZapret.Zapret.GameFilter.
    /// </remarks>
    public bool GameFilter { get; init; }

    /// <summary>
    /// Автонастройка YouTube на вкладке «Десинк»: рецепт узлов видео и QUIC к ним поверх
    /// выбранного пресета; <c>null</c> — не настраивалась, пресет как есть.
    /// </summary>
    public YoutubeTune? Youtube { get; init; }

    /// <summary>
    /// Автонастройка Discord на вкладке «Десинк»: рецепты частей Discord, QUIC, IP fallback
    /// и голосовые UDP-секции поверх выбранного пресета; <c>null</c> — не настраивалась.
    /// </summary>
    public DiscordTune? Discord { get; init; }

    /// <summary>
    /// Ширина перехвата десинка поверх пресета — см. <see cref="CaptureWidth"/>.
    /// </summary>
    /// <remarks>
    /// Настройка — по слову владельца 03.10. По умолчанию — как в пресете:
    /// кто её не трогал, у того запуск winws2 тот же, что был. Game filter,
    /// если включён, расширяет перехват поверх выбранного уровня.
    /// </remarks>
    public CaptureWidth Capture { get; init; }

    /// <summary>
    /// Автоматическая оптимизация строки запуска <c>winws2</c> (<c>WinwsOptimizer</c>):
    /// продление таймаутов <c>conntrack</c>, перенос мелких статических списков в память,
    /// вырезка неиспользуемых образцов, слияние одинаковых доменных профилей и снятие
    /// лишних <c>nz_first2:ramp</c> без изменения файлов пресетов.
    /// </summary>
    /// <remarks>
    /// Включена по умолчанию (13.12): снимает регулярные 1,5–2,5-секундные залипания
    /// однопоточного <c>winws2</c> из-за шторма <c>stat()</c> на долгоживущих TCP-соединениях
    /// вне <c>conntrack</c>. Выключается на странице «Десинк», если нужно сравнить работу
    /// без оптимизации или править мелкие <c>lists/*.txt</c> на лету без перезапуска.
    /// </remarks>
    public bool OptimizeWinws { get; init; } = true;

    /// <summary>
    /// Как работает движок десинка (<c>winws2</c>) в режимах «Десинк» и «Гибрид»:
    /// классический пресет (<see cref="DesyncEngineMode.Preset"/>) или встроенный
    /// самообучающийся C-оркестратор (<see cref="DesyncEngineMode.Orchestra"/>).
    /// </summary>
    public DesyncEngineMode DesyncEngine { get; init; } = DesyncEngineMode.Preset;

    /// <summary>
    /// Включать ли в оркестраторе широкие пулы <c>unknown</c> (игровой UDP 1–65535)
    /// и <c>tcp_other</c> (TCP 444–65535). Выключено по умолчанию ради низких задержек
    /// и безопасности сетевых игр (аналог <see cref="GameFilter"/>).
    /// </summary>
    public bool OrchestraGameUdp { get; init; }

    /// <summary>
    /// Разрешить нативному <c>winws2</c> динамический обход тяжёлых загрузок мимо WinDivert
    /// (<c>WN_DIRECT=1</c>) в режиме оркестратора для снижения нагрузки на процессор.
    /// </summary>
    public bool OrchestraDirectBypass { get; init; } = true;

    /// <summary>
    /// Включить C-восстановление TCP-окна после <c>wssize</c> (<c>WN_WINDOW=1</c>)
    /// в режиме оркестратора (разгон видео Google/YouTube с 32 КБ/с без Lua-модуля).
    /// </summary>
    public bool OrchestraWindowRestore { get; init; } = true;

    /// <summary>
    /// Закреплять поверх пулов оркестратора проверенные лёгкие секции YouTube QUIC,
    /// Discord QUIC и голоса Discord/STUN UDP ради мгновенного старта с первого пакета
    /// без задержек на обучение (замер A/B 02.01.2027: 31/38 сайтов, Discord 16/16 TLS +
    /// 9/9 QUIC + UDP 79 мс, <c>www.youtube.com</c> 2/2 за 156 мс, <c>i.ytimg.com</c> QUIC 3/3).
    /// Выключение отдаёт QUIC YouTube и голос Discord на полный автоподбор оркестратора.
    /// </summary>
    public bool OrchestraPinMediaUdp { get; init; } = true;

    /// <summary>
    /// Имена процессов торрент-клиентов для параметра <c>torrent_apps</c> оркестратора;
    /// <c>null</c> — список по умолчанию (<see cref="OrchestraDefaults.DefaultTorrentApps"/>).
    /// </summary>
    public IReadOnlyList<string>? OrchestraTorrentApps { get; init; }

    /// <summary>Число успехов подряд для закрепления стратегии за сайтом (1–10, по умолчанию 2).</summary>
    public int OrchestraLockSuccesses { get; init; } = OrchestraDefaults.DefaultLockSuccesses;

    /// <summary>Число неудач подряд для снятия автозакрепления стратегии (1–10, по умолчанию 3).</summary>
    public int OrchestraUnlockFails { get; init; } = OrchestraDefaults.DefaultUnlockFails;

    /// <summary>Режим фильтрации программ для оркестратора (все / только выбранные / кроме выбранных).</summary>
    public OrchestraProgramsMode OrchestraProgramsMode { get; init; } = OrchestraProgramsMode.All;

    /// <summary>Имена процессов для правила <see cref="OrchestraProgramsMode"/> (например <c>steam.exe</c>).</summary>
    public IReadOnlyList<string>? OrchestraPrograms { get; init; }

    /// <summary>
    /// Разрешить живую подмену проверенных закрытых по IP адресов (<c>WN_REDIRECT</c> + <c>closed-ips.txt</c>).
    /// Не трогает системный файл <c>hosts</c>; пары действуют 24 ч только внутри <c>winws2</c>.
    /// </summary>
    public bool OrchestraRedirectClosedIps { get; init; } = true;

    /// <summary>Поддерживается ли нативный C-оркестратор <c>winws2</c> на текущей платформе (только Windows).</summary>
    [JsonIgnore]
    public bool OrchestraSupported => OperatingSystem.IsWindows();

    /// <summary>Выбран ли оркестратор в настройках и доступен ли он на текущей платформе (безотносительно режима работы).</summary>
    [JsonIgnore]
    public bool UseOrchestra => DesyncEngine == DesyncEngineMode.Orchestra && OrchestraSupported;

    /// <summary>Будет ли реально запускаться оркестратор в текущем режиме работы (в «Десинке» и «Гибриде» на Windows).</summary>
    [JsonIgnore]
    public bool OrchestraActive => Engines.DesyncRuns && UseOrchestra;

    /// <summary>
    /// Вести журнал супервизора.
    /// </summary>
    /// <remarks>
    /// По умолчанию включён, и выключать его стоит с осторожностью: без
    /// журнала разбор сбоя сводится к догадкам. Выключатель заведён для тех,
    /// кого смущает рост файла — winws2 пишет строку на соединение.
    /// </remarks>
    public bool LogsEnabled { get; init; } = true;

    /// <summary>
    /// Предлагать перезапуск Discord после смены маршрута.
    /// </summary>
    /// <remarks>
    /// Discord запоминает голосовые серверы на сеанс, и до перезапуска ходит
    /// по-старому. Само собой это не делается никогда: перезапуск посреди
    /// звонка хуже задержки с применением.
    /// </remarks>
    public bool OfferDiscordRestart { get; init; }

    /// <summary>
    /// Дописывать адреса звука из журнала Discord в список голоса (<see cref="Services.DiscordVoiceLearn"/>).
    /// </summary>
    /// <remarks>
    /// Включено по умолчанию (владелец, 04.10: «сделать эту настройку
    /// переключаемой»). Действует только пока голос стоит «через VPN» —
    /// выключают те, кто хочет держать список руками.
    /// </remarks>
    public bool LearnDiscordVoice { get; init; } = true;

    /// <summary>
    /// Дописывать адреса игровых серверов Roblox из его журнала в список части
    /// «Игровые серверы (адреса)» (<see cref="Services.RobloxServerLearn"/>).
    /// </summary>
    /// <remarks>
    /// Владелец 21.10: «по аналогии с дискордом сделаем автопополнение адресов
    /// серверов роблокс». Включено по умолчанию, как у Discord: действует, только
    /// пока часть стоит «через VPN», и выключают те, кто держит список руками.
    /// </remarks>
    public bool LearnRobloxServers { get; init; } = true;

    /// <summary>
    /// Дописывать сети серверов ARC Raiders из соединений игры в список части
    /// «Игровые серверы (адреса)» (<see cref="Services.GameServerLearn"/>).
    /// </summary>
    /// <remarks>
    /// Владелец 21.10, после обсуждения №32. Включено по умолчанию, как у Roblox:
    /// действует, только пока часть стоит «через VPN» и игра запущена.
    /// </remarks>
    public bool LearnArcRaidersServers { get; init; } = true;

    /// <summary>Программы в «Маршрутах» — папки из двух списков (<see cref="Rules.ProgramRoutes"/>, 13.10).</summary>
    public IReadOnlyList<Rules.ProgramRoute> ProgramRoutes { get; init; } = [];

    /// <summary>
    /// Куда человек переложил маршрут: ключ строки «Маршрутов» → папка;
    /// пустая строка — вне папки (<see cref="Services.RouteFolders"/>, 13.10).
    /// </summary>
    public IReadOnlyDictionary<string, string> RouteFolders { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Порядок маршрутов «Маршрутов», оставленный перетаскиванием: ключи строк
    /// (<see cref="Services.RouteFolders"/>, 13.10). Пусто — порядок каталога.
    /// </summary>
    public IReadOnlyList<string> RouteOrder { get; init; } = [];

    /// <summary>Папки, заведённые человеком кнопкой «Добавить папку», — и пустыми не исчезают.</summary>
    public IReadOnlyList<string> MadeFolders { get; init; } = [];

    /// <summary>Переименованные папки: прежнее имя → имя на экране.</summary>
    /// <remarks>
    /// Имя папки — её ключ в перекладке (<see cref="RouteFolders"/>), и
    /// переименование его не трогает: иначе пришлось бы переписывать каждую
    /// перекладку в неё, а папка каталога («Discord») и вовсе не наша.
    /// </remarks>
    public IReadOnlyDictionary<string, string> FolderLabels { get; init; } = new Dictionary<string, string>();

    /// <summary>Поднимать прокси для Telegram Desktop вместе с движками (<see cref="TgWsProxy"/>).</summary>
    /// <remarks>Выключен по умолчанию: Telegram надо ещё подключить к нему ссылкой.</remarks>
    public bool TelegramProxy { get; init; }

    /// <summary>Порт прокси Telegram на 127.0.0.1.</summary>
    public int TelegramProxyPort { get; init; } = TgWsProxy.DefaultPort;

    /// <summary>
    /// Поднимать локальный прокси (SOCKS5 и HTTP на 127.0.0.1) вместе с туннелем
    /// (<see cref="LocalProxy"/>).
    /// </summary>
    /// <remarks>Выключен по умолчанию: прокси нужен тому, кто его пропишет в программе.</remarks>
    public bool LocalProxyOn { get; init; }

    /// <summary>Порт локального прокси.</summary>
    public int LocalProxyPort { get; init; } = LocalProxy.DefaultPort;

    /// <summary>
    /// Локальный прокси принимает соединения из локальной сети (<c>0.0.0.0</c>),
    /// а не только с этой машины (<c>127.0.0.1</c>) — обсуждение №70.
    /// </summary>
    /// <remarks>
    /// Выключено по умолчанию: прокси без пароля (браузеры SOCKS с паролем не умеют),
    /// поэтому при включении VPN становится доступен всем устройствам в той же сети.
    /// </remarks>
    public bool LocalProxyLan { get; init; }

    /// <summary>
    /// Карточка локального прокси на вкладке VPN — по выключателю в «Настройках туннеля».
    /// </summary>
    /// <remarks>
    /// Решение владельца 06.11: прокси и WARP нужны не всем, и их карточки
    /// показываются по настройке. <c>null</c> — не задано: карточка видна,
    /// если прокси уже включён (с e0e51d9 он включался в окне настроек).
    /// </remarks>
    public bool? LocalProxyCard { get; init; }

    /// <summary>
    /// Пул серверов локального прокси (ключ пула); <c>null</c> — пул по умолчанию.
    /// </summary>
    /// <remarks>
    /// Выбирается, только когда включён Selective Routing (<see cref="EnginePools"/>):
    /// без него пулов нет, и прокси идёт через любые серверы, как маршруты.
    /// </remarks>
    public string? LocalProxyPool { get; init; }

    /// <summary>Пул прокси значением поля сервера правила; <c>null</c> — пул по умолчанию.</summary>
    [JsonIgnore]
    public string? LocalProxyServer =>
        LocalProxyPool is { Length: > 0 } id && ServerPools.Find(EnginePools, id) is not null
            ? ServerPools.RuleServer(id)
            : null;

    /// <summary>
    /// «VPN только через прокси»: в «Гибриде» туннель не забирает трафик Windows
    /// по маршрутам «через VPN», через VPN идёт только локальный прокси.
    /// </summary>
    /// <remarks>
    /// Решение владельца 06.11. Движок туннеля поднимается ради прокси, а TUN
    /// остаётся только ради DNS — как у движка ради DNS при одном десинке
    /// (<c>DnsEngine</c>): заводит адреса резолверов Windows, имена спрашивает
    /// по DoH. Маршруты «через VPN» при этом идут мимо туннеля (напрямую, под
    /// щитом десинка — как при выключенном туннеле в <see cref="EngineChoice.Effective"/>).
    /// Действует, только пока прокси поднимается (<see cref="LocalProxyActive"/>)
    /// и туннель не забирает всё («Туннель», «Игнорировать исключения»).
    /// </remarks>
    public bool HybridProxyOnly { get; init; }

    /// <summary>Действует ли <see cref="HybridProxyOnly"/> сейчас.</summary>
    [JsonIgnore]
    public bool HybridProxyOnlyActive => HybridProxyOnly && LocalProxyActive && Engines.Tunnel && !Engines.TunnelTakesAll;

    /// <summary>
    /// Идут ли маршруты «через VPN» в туннель: туннель поднимается и не занят
    /// одним прокси (<see cref="HybridProxyOnlyActive"/>).
    /// </summary>
    [JsonIgnore]
    public bool TunnelCarriesRoutes => NeedsProxy && !HybridProxyOnlyActive;

    /// <summary>Видна ли карточка локального прокси (<see cref="LocalProxyCard"/>).</summary>
    [JsonIgnore]
    public bool LocalProxyCardShown => LocalProxyCard ?? LocalProxyOn;

    /// <summary>Поднимается ли прокси: включён и карточка не спрятана.</summary>
    [JsonIgnore]
    public bool LocalProxyActive => LocalProxyOn && LocalProxyCardShown;

    /// <summary>
    /// Карточка WARP на вкладке VPN — по выключателю в «Настройках туннеля».
    /// </summary>
    /// <remarks>
    /// <c>null</c> — не задано: видна, как была всегда. Включённый WARP
    /// видно при любой настройке — спрятанный путь туннеля не объяснял бы,
    /// почему подписки на паузе.
    /// </remarks>
    public bool? WarpCard { get; init; }

    /// <summary>Видна ли карточка WARP (<see cref="WarpCard"/>).</summary>
    [JsonIgnore]
    public bool WarpCardShown => (WarpCard ?? true) || WarpEnabled;

    /// <summary>
    /// Карточка «Kill switch» на вкладке VPN — по выключателю в «Настройках туннеля».
    /// </summary>
    /// <remarks>
    /// <c>null</c> — не задано: карточка скрыта, пока сам <see cref="KillSwitch"/> выключен,
    /// как у локального прокси (<see cref="LocalProxyCard"/>). Если <see cref="KillSwitch"/>
    /// уже включён в прежних настройках, карточка остаётся на месте.
    /// </remarks>
    public bool? KillSwitchCard { get; init; }

    /// <summary>Видна ли карточка «Kill switch» (<see cref="KillSwitchCard"/>).</summary>
    [JsonIgnore]
    public bool KillSwitchCardShown => KillSwitchCard ?? KillSwitch;

    /// <summary>
    /// Секрет прокси Telegram — один на всё время, иначе после каждого
    /// перезапуска Telegram пришлось бы подключать заново.
    /// </summary>
    /// <remarks>Ключом к чему-то внешнему не служит: прокси слушает только эту машину.</remarks>
    public string? TelegramProxySecret { get; init; }

    /// <summary>
    /// Держать прокси Telegram и без движков — пока открыто окно, в том числе в трее.
    /// </summary>
    /// <remarks>
    /// Владелец 12.10: «где настройка держать тг вс прокси включенным даже без
    /// движков? она должна быть на вкладке тг прокси». Тогда прокси поднимает
    /// само окно (TgWsProxyKeeper), а надзор движков его не трогает — иначе два
    /// прокси дрались бы за один порт. Без десинка соединения прокси у части
    /// провайдеров режет DPI — вкладка об этом говорит.
    /// </remarks>
    public bool TelegramProxyAlways { get; init; }

    /// <summary>
    /// Прокси Telegram принимает соединения из локальной сети — для телефона
    /// в том же Wi-Fi (обсуждение №70).
    /// </summary>
    /// <remarks>
    /// Выключено по умолчанию: включённый прокси видит вся сеть — гостевой
    /// Wi-Fi, общежитие, кафе. Чужого без секрета он не пустит, но и светить его
    /// незачем, пока не нужен.
    /// </remarks>
    public bool TelegramProxyLan { get; init; }

    /// <summary>
    /// Поднимать у прокси Telegram отдельный вход SOCKS5 без пароля (только к
    /// дата-центрам Telegram, ключ <c>--socks-enabled</c> — обсуждение №70).
    /// </summary>
    /// <remarks>
    /// Выключено по умолчанию: нужен не всем (MTProto-клиенты и юзерботы, не HTTP
    /// Bot API), а при включённом <see cref="TelegramProxyLan"/> слушает всю сеть
    /// без пароля.
    /// </remarks>
    public bool TelegramProxySocks { get; init; }

    /// <summary>Порт входа SOCKS5 прокси Telegram (<see cref="TgWsProxy.DefaultSocksPort"/>).</summary>
    public int TelegramProxySocksPort { get; init; } = TgWsProxy.DefaultSocksPort;

    /// <summary>Прокси поднимает надзор движков — включён и не держится окном сам.</summary>
    [JsonIgnore]
    public bool TelegramProxyWithEngines => TelegramProxy && !TelegramProxyAlways;

    /// <summary>Прокси Telegram ходит к DC2 и DC4 напрямую (<see cref="TgWsProxy.DirectMain"/>).</summary>
    /// <remarks>
    /// Без прямых адресов весь Telegram идёт через домены Cloudflare общего
    /// списка, и 21.10 они почти все отвечали 503 (см. <see cref="TgWsProxy.Arguments"/>);
    /// с ними — 149.154.167.220 у владельца отвечал за 101–112 мс. Но выключено
    /// по умолчанию (владелец 21.10, в тот же день: «эту настройку по умолчанию
    /// выкл»): у кого закрыт сам 149.154.167.220, первое соединение ждало бы
    /// таймаут, а не уходило сразу в Cloudflare. Включают на вкладке «TG Proxy».
    /// </remarks>
    public bool TelegramProxyDirect { get; init; }

    /// <summary>
    /// Автонастройка прокси Telegram (<c>TgProxyTune</c>): прямой путь к DC2 и DC4
    /// и порядок доменов Cloudflare решает замер, а не <see cref="TelegramProxyDirect"/>.
    /// </summary>
    /// <remarks>
    /// Владелец 03.11 («давай сделаем», по образцу Zapret-Zen). Включена по умолчанию:
    /// прямой путь она включает, только если он ответил, — опасение 21.10 («у кого
    /// закрыт адрес, первое соединение ждало бы таймаут») замер снимает.
    /// </remarks>
    public bool TelegramProxyAuto { get; init; } = true;

    /// <summary>Прокси Telegram ходит к DC1, DC3 и DC5 напрямую (<see cref="TgWsProxy.DirectOther"/>).</summary>
    /// <remarks>Выключено по умолчанию: адреса отвечают по TLS, а настоящие соединения через них не проверены (21.10).</remarks>
    public bool TelegramProxyDirectOther { get; init; }

    /// <summary>Сколько прокси ждёт один домен Cloudflare, секунды; у самого прокси — 10.</summary>
    public int TelegramProxyCfTimeout { get; init; } = TgWsProxy.DefaultCfConnectTimeout;

    /// <summary>
    /// Режим TLS для ступеней Cloudflare (<c>cfproxy</c> и <c>cfworker</c>) в прокси Telegram
    /// (обсуждение №50, 23.12): стандартный TLS на порту 443, откат на HTTP (порт 80) при таймауте
    /// (<c>--cf-http-fallback</c>) или сразу без TLS на порту 80 (<c>--cf-disable-tls</c>).
    /// </summary>
    public TgCfTlsMode TelegramProxyCfTls { get; init; } = TgCfTlsMode.Tls;

    /// <summary>
    /// Свои воркеры Cloudflare для прокси Telegram — домены через запятую
    /// (<see cref="TgWsProxy.WorkerDomains"/>); пусто — только общий список.
    /// </summary>
    /// <remarks>
    /// Общие домены Cloudflare упираются в его рейтлимит — отсюда 503 пачками
    /// (Flowseal на ntc.party 22.10: «503 CF-проксирования = рейтлимит от
    /// Cloudflare… советую настроить CF-worker»). Свой воркер бесплатный и без
    /// домена, инструкция — <see cref="TgWsProxy.WorkerGuideUrl"/>.
    /// </remarks>
    public string? TelegramProxyWorkerDomains { get; init; }

    /// <summary>
    /// Держать автоподбор сервера подальше от отечественных выходов.
    /// </summary>
    /// <remarks>
    /// Включено по умолчанию. Автоподбор идёт по задержке и потому всегда
    /// сползает на ближайший сервер — свой же, — а через него не работает
    /// ровно то, ради чего туннель обычно и нужен: сервисы, закрывающиеся
    /// от страны. Выбрать отечественный вручную это не мешает.
    /// </remarks>
    public bool ForeignExitsOnly { get; init; } = true;

    /// <summary>
    /// Сначала стабильные: мигающие серверы (ServerHealth.Flaky) — после стабильных
    /// в автоподборе, в ленте и при сортировке.
    /// </summary>
    /// <remarks>
    /// Владелец 01.10: «нестабильные — это те, которые через раз работают».
    /// С 29.09 такие выводились из автоподбора всегда, с 01.10 — по этому
    /// выключателю. С 27.10 не выводятся, а идут после стабильных (владелец:
    /// «они просто должны идти после зеленых»).
    /// </remarks>
    public bool StableFirst { get; init; } = true;

    /// <summary>
    /// Прятать VPN от российских приложений: имена, по которым они узнают
    /// свой адрес, — всегда напрямую (<see cref="Rules.VpnHiding"/>).
    /// </summary>
    /// <remarks>
    /// Выключено по умолчанию: в режиме «всё через VPN» человек, проверяя
    /// туннель на ifconfig.me, увидел бы домашний адрес и решил бы, что VPN
    /// не работает.
    /// </remarks>
    public bool HideVpnFromRussianApps { get; init; }

    /// <summary>
    /// Программы, чей трафик в sing-box идёт напрямую мимо VPN-сервера
    /// (<c>process_name → direct</c>, <see cref="Rules.TunnelBypassPrograms"/>).
    /// </summary>
    /// <remarks>
    /// Надстройка поверх папок программ «Маршрутов» (<see cref="ProgramRoutes"/>):
    /// не требует списков IP и перезапусков при новых пирах (торренты, загрузчики),
    /// работает в «Туннеле» и «Гибриде» без полного перехвата в «Гибриде»,
    /// на winws2 (десинк) не влияет.
    /// </remarks>
    public List<string> TunnelBypassPrograms { get; init; } = [];

    /// <summary>
    /// Туннель через Cloudflare WARP вместо подписок (с 01.10 — выбор пути).
    /// </summary>
    /// <remarks>
    /// <para>
    /// До 01.10 WARP подмешивался к серверам подписок запасным. Владелец
    /// 01.10 развёл их: включённый WARP ставит подписки на паузу, и туннель
    /// идёт только через него (Warp.TunnelExits). Старые настройки переводятся
    /// один раз — см. <see cref="WarpIsPath"/>.
    /// </para>
    /// <para>
    /// Выключен по умолчанию: WARP выпускает трафик в ближайшем городе
    /// Cloudflare, из России — в Москве. От блокировок оператора он спасает,
    /// от отказов по стране — нет.
    /// </para>
    /// </remarks>
    public bool WarpEnabled { get; init; }

    /// <summary>
    /// Уводить трафик мимо туннеля, когда его выходы перестали отвечать.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Жалоба владельца 20.09: «при падении серверов сделать так, чтоб вся
    /// остальная сеть не страдала». Движок при мёртвой подписке жив и трафик
    /// исправно принимает — а наружу тот не выходит; в режиме «всё через VPN»
    /// это вся сеть целиком. Обход переключает группу выбора на прямой выход
    /// и возвращает обратно, как только выход оживёт.
    /// </para>
    /// <para>
    /// <b>Это компромисс, а не бесплатное улучшение.</b> Трафик, который
    /// просили вести через туннель, пойдёт мимо — открыто и с домашнего
    /// адреса. Для обхода блокировок цена приемлема: закрытый сайт просто
    /// останется закрытым. Для скрытности — нет, и потому настройка есть.
    /// </para>
    /// <para>
    /// Включён по умолчанию, потому что беда, от которой он спасает, у людей
    /// случается, а скрытность программа и так нигде не обещает: она про
    /// обход блокировок. Срабатывание говорится вслух — в журнале и
    /// в состоянии, — а не делается тихо.
    /// </para>
    /// </remarks>
    public bool BypassWhenTunnelDead { get; init; } = true;

    /// <summary>
    /// Kill switch: в режиме «Туннель» трафик мимо туннеля блокируется фильтрами Windows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Владелец 27.10: «давай сделаем килсвитч как настройку на вкладке впн»;
    /// выбран жёсткий и только для «Туннеля». Вопрос из чата того же дня:
    /// «чтобы трафик не шёл через домашний адрес в случае падения VPN».
    /// До этого защиты не было вовсе: при мёртвых выходах трафик уводил
    /// в обход <see cref="BypassWhenTunnelDead"/>, а при падении или
    /// перезапуске sing-box исчезал TUN, и всё шло напрямую.
    /// </para>
    /// <para>
    /// Действует только в «Туннеле» (<see cref="KillSwitchActive"/>): в «Гибриде»
    /// десинк и «напрямую» идут мимо туннеля по замыслу. Выключен по умолчанию:
    /// при мёртвом туннеле сети нет совсем, и человек должен выбрать это сам.
    /// </para>
    /// </remarks>
    public bool KillSwitch { get; init; }

    /// <summary>Действует ли kill switch при нынешних выключателях: включён и режим «Туннель».</summary>
    [JsonIgnore]
    public bool KillSwitchActive => KillSwitch && Engines.TunnelTakesAll;

    /// <summary>
    /// Защита от утечки DNS: пока работает движок туннеля или DNS через движок,
    /// запросы к порту 53 мимо TUN блокируются фильтрами Windows (WFP).
    /// </summary>
    /// <remarks>
    /// Замер 26.11 (ipleak.net, параллельные запросы IPv4 + IPv6): служба DNS Windows
    /// (SMHNR) привязывает второй сокет прямо к физическому адаптеру и шлёт запросы
    /// роутеру в его локальную сеть в обход маршрутов TUN — провайдер видел 12–24
    /// запроса и в «Десинке» с DNS через движок, и в «Гибриде», и в полном «Туннеле»
    /// даже при пути DNS «через туннель». Фильтр WFP на порт 53 сводит их в ноль,
    /// не трогая прочий трафик и настройки Windows.
    /// </remarks>
    public bool DnsLeakGuard { get; init; } = true;

    /// <summary>Действует ли защита от утечки DNS при нынешних настройках.</summary>
    [JsonIgnore]
    public bool DnsLeakGuardActive => DnsLeakGuard && (NeedsProxy || NeedsDnsEngine);

    /// <summary>
    /// Подменять выбранный руками сервер, пока он молчит.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Владелец 30.09 — о заминках туннеля при выбранном сервере: «сделай это
    /// как настройку в настройках VPN». Выбранный сервер не ответил дважды
    /// подряд — на его место встаёт первый ответивший из автоподбора; сам он
    /// проверяется дальше и возвращается, ответив дважды подряд.
    /// </para>
    /// <para>
    /// Выключено по умолчанию: сервер выбирают руками и ради страны, а замена
    /// может оказаться в другой. Решать это за человека нельзя.
    /// </para>
    /// </remarks>
    public bool ReplaceSilentServer { get; init; }

    /// <summary>
    /// Как часто сторож проверяет подключённый сервер, секунды; 0 — не проверять.
    /// </summary>
    /// <remarks>
    /// Проверка — одно соединение через выход, который держит движок. Настройки
    /// проверки вынесены по слову владельца 28.09: «пусть каждый сам настраивает».
    /// Продавцы разные: одни держат нагрузку, другие (Trust, один вход на все
    /// страны) закрывают вход от частых проверок.
    /// </remarks>
    public int ExitCheckSeconds { get; init; } = 30;

    /// <summary>Как часто движок перемеряет все серверы автоподбора, минуты.</summary>
    /// <remarks>
    /// Этот замер бьёт по всем участникам разом. Было раз в минуту, 28.09 стало
    /// пять: 16 серверов Trust на одном входе получали пачку в 16 соединений.
    /// </remarks>
    public int FullCheckMinutes { get; init; } = 5;

    /// <summary>
    /// «Замерить все» само при запуске программы — серверы подписок в работе и ключи.
    /// </summary>
    /// <remarks>
    /// Владелец 07.10: «добавь возможность включить это в настройках впн». Без
    /// него серверы в списке вкладки VPN показывали прошлые замеры, пока кнопку
    /// не нажмут: движок при запуске меряет только участников автоподбора,
    /// а после прогрева не меряет вовсе. Выключено по умолчанию — замер стоит
    /// трафика и запросов к продавцам.
    /// </remarks>
    public bool MeasureOnStart { get; init; }

    /// <summary>Адрес проверки серверов; <c>null</c> — Cloudflare (<see cref="Ping"/>).</summary>
    public string? PingUrl { get; init; }

    /// <summary>
    /// Сколько секунд замер ждёт ответа сервера, прежде чем счесть его неработающим (<see cref="Ping.TimeoutOf"/>).
    /// </summary>
    /// <remarks>
    /// Владелец 07.10: «какой потолок проверки неработающего сервера? давай
    /// в настройки добавим возможность выбирать». По умолчанию 5 — сколько
    /// и было у замера через движок. Сторожа не касается: он ждёт 3 с,
    /// и от этого зависит, как быстро туннель уйдёт с мёртвого сервера.
    /// </remarks>
    public int PingTimeoutSeconds { get; init; } = 5;

    /// <summary>
    /// Проверки серверов старше стольких дней забываются; 0 — не забывать.
    /// </summary>
    /// <remarks>
    /// Владелец 07.10, по умолчанию неделя. Память — задержки и исходы последних
    /// проверок: по ней сервер становится «нестабильным» и уходит из автоподбора
    /// и, починившись, сам оттуда почти не выбирается. Забываются проверки
    /// по одной, не вся память (NetZapret.Proxy.ServerMemory).
    /// </remarks>
    public int ServerMemoryDays { get; init; } = 7;

    /// <summary>Фрагментация рукопожатия TLS с сервером (<see cref="Core.TlsFragment"/>).</summary>
    public TlsFragment TlsFragment { get; init; }

    /// <summary>
    /// Пропускать подключения туннеля к TCP-серверам VPN через десинк <c>winws2</c>
    /// (выключено по умолчанию: на рабочих серверах лишний перехват пакетов туннеля нагружает CPU).
    /// </summary>
    public bool TunnelServerDesync { get; init; }

    /// <summary>
    /// Идентификатор рецепта десинка из каталога для <see cref="TunnelServerDesync"/>;
    /// <c>null</c> — рецепт по умолчанию (<c>multidisorder</c>).
    /// </summary>
    public string? TunnelServerDesyncRecipe { get; init; }

    /// <summary>Стек TUN-адаптера sing-box: <c>gvisor</c> (по умолчанию), <c>mixed</c> или <c>system</c>.</summary>
    public TunStack TunStack { get; init; } = TunStack.Gvisor;

    /// <summary>Режим IPv6 внутри туннеля и FakeIP (<see cref="TunnelIpv6Mode"/>): по умолчанию <c>Auto</c>.</summary>
    public TunnelIpv6Mode TunnelIpv6 { get; init; } = TunnelIpv6Mode.Auto;

    /// <summary>
    /// Выдавать подставные адреса (FakeIP, <c>198.18.0.0/15</c>) в режиме «Туннель» (полный перехват).
    /// </summary>
    /// <remarks>
    /// По умолчанию включено (как прежде). При выключении в режимах «Туннель» и
    /// «Без исключений» (где TUN и так забирает 0.0.0.0/0) движок отдаёт настоящие IP
    /// от DNS-резолвера — доменные исключения продолжают работать через <c>action: sniff</c>
    /// и адресные списки (<c>ipset-ru</c>). Помогает играм (Photon/Unity, Albion Online,
    /// issue #102), которые не работают с подставными адресами 198.18.x.x. На «Гибрид»
    /// (выборочный TUN) не влияет.
    /// </remarks>
    public bool FakeIpInFullTunnel { get; init; } = true;

    /// <summary>
    /// Принудительный постквантовый обмен ключами (<c>X25519MLKEM768</c>) для всех серверов REALITY.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Начиная с Xray 26.9.8 (XTLS/REALITY, 08.09.2026) сервер REALITY отвергает
    /// ClientHello без доли ключа X25519MLKEM768 перед X25519 и молча уводит клиента
    /// на сайт маскировки. В то же время старые серверы REALITY (до Xray 25.5 / 12.05.2025)
    /// при постквантовом ответе сайта маскировки рвут рукопожатие, а длинный ClientHello
    /// (~1750–1890 Б, два TCP-сегмента) режется частью провайдеров.
    /// </para>
    /// <para>
    /// Взаимоисключается с <see cref="RealityMlkemAuto"/>: по умолчанию включён автовыбор,
    /// а этот флаг выключен. Если выключены оба — постквантовый ключ не шлётся никому.
    /// </para>
    /// </remarks>
    public bool RealityMlkem { get; init; }

    /// <summary>
    /// Автовыбор постквантового REALITY (<c>X25519MLKEM768</c>) по каждому серверу отдельно.
    /// </summary>
    /// <remarks>
    /// <para>
    /// По умолчанию REALITY подключается коротким приветствием без ML-KEM (работает со старыми
    /// серверами и не попадает под блокировку длинного ClientHello). Если на проверке сервер
    /// REALITY отвечает отказом (<c>reality verification failed</c> или чужим сертификатом
    /// маскировки <c>x509: certificate is valid for …</c>), пробник перепроверяет его с
    /// <c>support_x25519mlkem768: true</c> и запоминает пометку в <c>server-health.json</c>.
    /// </para>
    /// <para>
    /// Взаимоисключается с принудительным <see cref="RealityMlkem"/>.
    /// </para>
    /// </remarks>
    public bool RealityMlkemAuto { get; init; } = true;

    /// <summary>
    /// Разовый перевод настройки <see cref="RealityMlkem"/> после 1.6.7, где принудительный
    /// режим был включён по умолчанию и ломал часть серверов REALITY (<c>null</c> — старый файл).
    /// </summary>
    public bool? RealityMlkemReset { get; init; }

    /// <summary>Надо ли включать постквантовый REALITY для указанного тега сервера.</summary>
    public bool UseRealityMlkemFor(string tag, IReadOnlySet<string>? autoServers = null) =>
        RealityMlkem || (RealityMlkemAuto && autoServers is not null && autoServers.Contains(tag));

    /// <summary>
    /// Помнить подставные адреса между перезапусками движка: таблица
    /// «fakeip → имя» хранится в файле кэша sing-box.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Именам «через VPN» движок отдаёт подставные адреса из 198.18.0.0/15
    /// по порядку обращения и с TTL 600 с, а при перезапуске раздаёт заново.
    /// Замер 20.10: github.com до перезапуска — 198.18.0.7, после — 198.18.0.5,
    /// а соединение на старый адрес получает отказ. Кэш DNS Windows надзор
    /// сбрасывает сам, но у браузера кэш имён свой, и в минуты после
    /// перезапуска часть сайтов «через VPN» у него не открывается.
    /// </para>
    /// <para>
    /// Включено по умолчанию; выключатель — в настройках туннеля (владелец
    /// 20.10: «сделай, только чтобы это можно было выключить в настройках
    /// VPN, потом сравним работу»). Цена: файл кэша хранит и выбор
    /// в селекторе — надзор при подъёме ставит его на место сам
    /// (<c>SupervisedService.OnReadyAsync</c>).
    /// </para>
    /// </remarks>
    public bool FakeIpMemory { get; init; } = true;

    /// <summary>Сколько серверов с одного входа (адрес:порт) берёт автоподбор; 0 — всех.</summary>
    public int AutoPickPerEntry { get; init; } = 2;

    /// <summary>
    /// Серверы, которые человек убрал из автоподбора; выбрать их руками можно по-прежнему.
    /// </summary>
    /// <remarks>
    /// Владелец 29.09: ОБС у SecureWay отвечают через раз на домашней сети
    /// (замер: 2–3 из 5) и сбивают автоподбор, а на мобильной, вероятно, нужны.
    /// </remarks>
    public IReadOnlyList<string> AutoPickExcluded { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Пулы серверов, заведённые человеком (<see cref="Core.ServerPools"/>, 19.10).
    /// </summary>
    /// <remarks>
    /// Пула по умолчанию здесь нет: он — все серверы, и закрепление у него
    /// прежнее (<see cref="PreferredServer"/>). Пусто — у человека один пул,
    /// как до пулов.
    /// </remarks>
    public IReadOnlyList<ServerPool> Pools { get; init; } = [];

    /// <summary>
    /// «Включить Selective Routing» — пулы серверов действуют и видны на вкладке VPN;
    /// <c>null</c> — настройки старше 21.10.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Владелец 21.10: «сделай поле пулов серверов отдельной настройкой
    /// вкладки впн». Пулы нужны немногим, а блок их стоял над подписками
    /// у всех. Выключено — блока нет, «В пул» из меню сервера пропадает,
    /// окно пути маршрута пулов не предлагает, а движок их не берёт: маршруты
    /// в пулы идут в пул по умолчанию. Сами пулы и ссылки маршрутов на них
    /// не стираются и с включением возвращаются.
    /// </para>
    /// <para>
    /// По умолчанию выключено. У кого пулы уже есть (с 1.0.0-pre.1), при
    /// чтении — включено (<see cref="SelectiveRoutingOnce"/>): иначе
    /// обновление молча увело бы их маршруты из пулов.
    /// </para>
    /// </remarks>
    public bool? SelectiveRouting { get; init; }

    /// <summary>
    /// Пулы, которые берёт движок: без «Selective Routing» и при WARP — никаких.
    /// </summary>
    /// <remarks>
    /// При WARP подписки на паузе, и пулам вести некуда — их маршруты идут
    /// в пул по умолчанию, то есть в WARP.
    /// </remarks>
    [JsonIgnore]
    public IReadOnlyList<ServerPool> EnginePools => SelectiveRouting == true && !WarpEnabled ? Pools : [];

    /// <summary>
    /// Пул без живых серверов уводит свои маршруты в пул по умолчанию; иначе — ждёт.
    /// </summary>
    /// <remarks>
    /// Выбор владельца 19.10 — настройкой. По умолчанию уводить: пул заводят
    /// ради страны или скорости, но молчащий пул — это сайты, которые
    /// не открываются вовсе. Кому страна важнее, выключит. Уведённые
    /// возвращаются, как только пул ответит.
    /// </remarks>
    public bool DeadPoolToDefault { get; init; } = true;

    /// <summary>
    /// Тема окна — имя папки в <c>themes\</c>: <c>dark</c>, <c>light</c> или чужая.
    /// </summary>
    /// <remarks>
    /// Строкой, а не логическим полем: тем может стать больше двух, и тогда
    /// <c>LightTheme: false</c> пришлось бы читать как «какая-то из
    /// остальных». Так и вышло 23.09 с темами художников — прежние значения
    /// <c>dark</c> и <c>light</c> остались именами встроенных папок.
    /// Неизвестная или непрошедшая проверку тема — тёмная.
    /// </remarks>
    public string? Theme { get; init; }

    /// <summary>
    /// Показывать картинку фона темы.
    /// </summary>
    /// <remarks>
    /// Настройки оформления — у человека, а не в теме (владелец, 23.09:
    /// «добавь настройки оформления, по типу размытие вкл/выкл»). Тема
    /// говорит, как задумано; здесь — что из задуманного он хочет видеть.
    /// </remarks>
    public bool ThemeBackgroundShown { get; init; } = true;

    /// <summary>Матовое стекло под карточками и меню, если у темы есть фон.</summary>
    public bool ThemeBlur { get; init; } = true;

    /// <summary>
    /// Насколько темнее задуманного затемнять фон: 0, 1 или 2 ступени.
    /// </summary>
    /// <remarks>
    /// Только темнее, не светлее: затемнение — то, чем тема проходит
    /// проверку читаемости, и ослабить его значило бы пустить нечитаемый
    /// текст в обход проверки.
    /// </remarks>
    public int ThemeDimSteps { get; init; }

    /// <summary>
    /// Размытие под меню трея: снимок экрана под ним, размытый.
    /// </summary>
    /// <remarks>
    /// Выключенное — меню прозрачно ровно настолько, насколько задано
    /// <see cref="TrayDensity"/>: сквозь него видно то, что под ним.
    /// Владелец 24.09: «добавь в настройки оформления вид трея».
    /// </remarks>
    public bool TrayBlur { get; init; } = true;

    /// <summary>
    /// Плотность подложки меню трея в процентах: 100 — сплошная.
    /// </summary>
    /// <remarks>
    /// Шестьдесят по умолчанию — близко к тому, что владелец видел
    /// и одобрил 24.09: размытое заметно, текст читается.
    /// </remarks>
    public int TrayDensity { get; init; } = 60;

    /// <summary>
    /// Шрифт всей программы поверх темы; <c>null</c> — шрифты темы.
    /// </summary>
    /// <remarks>
    /// Один на всё — интерфейс, заголовки и данные (владелец, 24.09: «лучше
    /// было бы, если бы на всю программу был один шрифт»). Прежде их было
    /// два, и шрифт данных не менялся вовсе. Цена известна: не моноширинный
    /// шрифт не держит цифры столбиком, адреса в таблицах чуть гуляют.
    /// </remarks>
    public string? UiFont { get; init; }

    /// <summary>
    /// Масштаб окна: 1 — как задумано, 1.25 — на четверть крупнее.
    /// </summary>
    /// <remarks>
    /// Масштабом всего окна, а не размером шрифта: подписи вшиты в разметку
    /// десятками разных кеглей, и крупнее ставший текст в неизменных
    /// карточках вылезал бы за края. Так же устроен «масштаб» в Telegram.
    /// </remarks>
    public double UiScale { get; init; } = 1.0;

    /// <summary>Проверять наличие новой версии при запуске.</summary>
    /// <remarks>
    /// Только проверять. Установка — отдельное действие с отдельным согласием:
    /// подменять работающий обход молча нельзя.
    /// </remarks>
    public bool CheckForUpdates { get; init; } = true;

    /// <summary>Ставить найденное при запуске обновление самой, не спрашивая (12.11).</summary>
    /// <remarks>
    /// <para>
    /// Решение владельца 12.11: обновление без нажатия «Обновить» — только при
    /// запуске программы, когда человек ещё ничем не занят; найденное позже
    /// ставится как прежде, по согласию. Выбирает человек в мастере первого
    /// запуска; у прежних пользователей поле в файле не записано и читается
    /// выключенным — их не трогаем.
    /// </para>
    /// <para>
    /// Работает поверх <see cref="CheckForUpdates"/>: не ищем — и ставить
    /// нечего. Пропущенную версию (<see cref="DismissedUpdate"/>) не ставит.
    /// </para>
    /// </remarks>
    public bool AutoInstallUpdates { get; init; }

    /// <summary>
    /// Версия, о которой сказали «не сейчас»: карточка на «Главной» о ней
    /// больше не напоминает, о следующей — напомнит.
    /// </summary>
    public string? DismissedUpdate { get; init; }

    /// <summary>
    /// Сценарий первого запуска показан и закрыт.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Без этого поля программа не могла бы отличить человека, который
    /// впервые открыл окно, от того, кто уже всё настроил и просто зашёл
    /// на «Главную». Файла настроек ещё нет — значение по умолчанию
    /// <c>false</c>, и мастер показывается.
    /// </para>
    /// <para>
    /// Ставится и при пропуске мастера, не только при его завершении:
    /// «пропустить» — тоже решение, и показывать мастер второй раз человеку,
    /// который его уже закрыл, значит не уважать этот выбор.
    /// </para>
    /// </remarks>
    public bool OnboardingDone { get; init; }

    /// <summary>
    /// Нажимал ли человек «Скрыть» у просьбы о звезде на «Главной» (01.10). С 08.11 показ
    /// решает <see cref="Updates.SupportAsk"/> по <see cref="SupportCardHiddenFor"/>; эта
    /// отметка только хранится.
    /// </summary>
    public bool SupportCardHidden { get; init; }

    /// <summary>
    /// Какой показ карточки «Нравится NetZapret?» человек скрыл (<see cref="Updates.SupportAsk.Campaign"/>, 08.11).
    /// </summary>
    public string? SupportCardHiddenFor { get; init; }

    /// <summary>Анимации окна: смена разделов, появление карточек, уведомления, схема мастера.</summary>
    /// <remarks>
    /// Включены по умолчанию (владелец, 28.09: «добавим анимаций по всей
    /// программе, с возможностью их выключить»). Выключенные в самой Windows
    /// отключают их тоже, что бы здесь ни стояло.
    /// </remarks>
    public bool Animations { get; init; } = true;

    /// <summary>Допустимый диапазон множителя скорости анимаций интерфейса.</summary>
    public const double MinAnimationSpeed = 0.25;
    public const double MaxAnimationSpeed = 3.0;
    public const double DefaultAnimationSpeed = 0.4;

    /// <summary>
    /// Множитель скорости анимаций окна (0,25×…3,0×; по умолчанию 0,40× — мягкие переходы).
    /// Большее значение — короче и резвее переходы; меньшее — плавнее.
    /// </summary>
    public double AnimationSpeed { get; init; } = DefaultAnimationSpeed;

    /// <summary>Приводит множитель скорости анимаций к безопасному диапазону 0,25…3,0.</summary>
    public static double ClampAnimationSpeed(double value) =>
        !double.IsFinite(value) || value <= 0
            ? DefaultAnimationSpeed
            : Math.Clamp(Math.Round(value, 2), MinAnimationSpeed, MaxAnimationSpeed);

    /// <summary>
    /// Отдавать ли дерево элементов окна клиентам UI Automation (экранному диктору и утилитам автоматизации).
    /// </summary>
    /// <remarks>
    /// По умолчанию выключено (02.12): сторонние клиенты UI Automation обходят дерево
    /// из тысяч узлов и держат поток окна 1–2,8 с при смене разделов (замер 09.11).
    /// При активном экранном дикторе Windows (<c>SPI_GETSCREENREADER</c>) дерево
    /// отдаётся автоматически независимо от этой настройки.
    /// </remarks>
    public bool UiAutomation { get; init; }

    /// <summary>
    /// Предлагать отправить собранный отчёт разработчику (окно-форма после «Собрать отчёт»).
    /// </summary>
    /// <remarks>
    /// Включено по умолчанию (08.12): после нажатия «Собрать отчёт» открывается форма
    /// с описанием проблемы и кнопкой отправки через воркер. Отключается галочкой
    /// «Не показывать больше» в самой форме и включается обратно на вкладке «Ещё».
    /// </remarks>
    public bool OfferReportSend { get; init; } = true;

    /// <summary>
    /// Проверять объявления разработчика (<c>notices.json</c> по цепочке зеркал GitHub / Codeberg / Worker)
    /// для колокольчика «Уведомления» (29.12). Без идентификаторов ПК и телеметрии; отключается в «Ещё».
    /// </summary>
    public bool CheckNotices { get; init; } = true;

    /// <summary>Меню слева свёрнуто до значков (11.11, кнопка внизу меню).</summary>
    public bool RailCompact { get; init; }

    /// <summary>
    /// «Главная» в подробном виде — живая скорость, параметры подключения,
    /// движки с номерами, быстрые переключатели и быстрые действия. По умолчанию
    /// простой (выбор справа в шапке «Главной»).
    /// </summary>
    public bool HomeAdvanced { get; init; }

    /// <summary>
    /// Набор и порядок встроенных мини-переключателей в карточке «Быстрые переключатели»
    /// продвинутого вида «Главной» (<see cref="HomeQuickSwitches"/>); <c>null</c> — набор по умолчанию.
    /// </summary>
    public IReadOnlyList<string>? HomeQuickSwitches { get; init; }

    /// <summary>
    /// Ключи быстрых действий модов (<c>mod:&lt;id&gt;:&lt;actionId&gt;</c>), скрытых пользователем
    /// с карточки «Быстрые переключатели» на «Главной»; <c>null</c> — показаны все активные.
    /// </summary>
    public IReadOnlyList<string>? HomeHiddenModActions { get; init; }

    /// <summary>
    /// Отпечаток значка программы при прошлом запуске: сменился — Windows
    /// перечитывает кеш значков (<see cref="IconCache"/>, 21.10).
    /// </summary>
    public string? IconStamp { get; init; }

    /// <summary>До 20.10: «Главная» на всю ширину при любой теме; читается только разовым переводом.</summary>
    /// <remarks>
    /// Владелец 01.10: «для тех, кто сидит с базовыми темами». С 20.10 выбор —
    /// у каждой темы свой (<see cref="HomeWideThemes"/>, «пусть все темы без
    /// фона растягивают главную по умолчанию… добавь настройку для каждой
    /// темы»), а этот выключатель переводится один раз (<see cref="HomeWideOnce"/>).
    /// </remarks>
    public bool HomeFullWidth { get; init; }

    /// <summary>
    /// «Главная» на всю ширину или с картинкой в карточке — выбор человека
    /// для каждой темы: ключ — папка темы. Темы, которых здесь нет, берут
    /// выбор самой темы (<see cref="Themes.Theme.HomeWide"/>).
    /// </summary>
    /// <remarks>
    /// В настройках, а не в теме: встроенные темы редактор не перезаписывает
    /// (правка ложится копией), и выбор для них иначе не сохранить.
    /// </remarks>
    public IReadOnlyDictionary<string, bool>? HomeWideThemes { get; init; }

    /// <summary>Во всю ли ширину «Главная» с темой <paramref name="themeId"/>, если сама тема просит <paramref name="themeWide"/>.</summary>
    public bool HomeWide(string themeId, bool themeWide) =>
        HomeWideThemes is not null && HomeWideThemes.TryGetValue(themeId, out var wide) ? wide : themeWide;

    /// <summary>
    /// Запоминает выбор для темы <paramref name="themeId"/>; совпал с выбором
    /// самой темы — запись снимается, и тема дальше решает сама.
    /// </summary>
    public AppSettings WithHomeWide(string themeId, bool wide, bool themeWide)
    {
        var map = new Dictionary<string, bool>(HomeWideThemes ?? new Dictionary<string, bool>(), StringComparer.OrdinalIgnoreCase);

        if (wide == themeWide)
            map.Remove(themeId);
        else
            map[themeId] = wide;

        return this with { HomeWideThemes = map.Count == 0 ? null : map };
    }

    /// <summary>
    /// Настройки без удалённой темы <paramref name="themeId"/>: стояла она — встанет
    /// тема по умолчанию, и её выбор ширины «Главной» забывается.
    /// </summary>
    public AppSettings WithoutTheme(string themeId)
    {
        var map = HomeWideThemes?
            .Where(pair => !string.Equals(pair.Key, themeId, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        return this with
        {
            Theme = string.Equals(Theme, themeId, StringComparison.OrdinalIgnoreCase) ? null : Theme,
            HomeWideThemes = map is { Count: > 0 } ? map : null,
        };
    }

    /// <summary>
    /// Разовый перевод общего выключателя «Главная на всю ширину» (до 20.10)
    /// в выбор для темы, стоявшей при нём.
    /// </summary>
    /// <remarks>
    /// Включали его ради тем без картинки — им с 20.10 вся ширина и так по
    /// умолчанию. Тема с картинкой, стоявшая при включённом, сохраняет всю
    /// ширину; прочие темы с картинкой встают с карточкой, как задуманы.
    /// Отметки не нужно: перевод снимает сам выключатель.
    /// </remarks>
    private static AppSettings HomeWideOnce(AppSettings read)
    {
        if (!read.HomeFullWidth)
            return read;

        var map = new Dictionary<string, bool>(read.HomeWideThemes ?? new Dictionary<string, bool>(), StringComparer.OrdinalIgnoreCase);
        map.TryAdd(string.IsNullOrWhiteSpace(read.Theme) ? DefaultThemeId : read.Theme, true);

        return read with { HomeFullWidth = false, HomeWideThemes = map };
    }

    /// <summary>Тема по умолчанию — та же, что <c>Themes.DefaultId</c> окна.</summary>
    private const string DefaultThemeId = "dark";

    public static string DefaultPath => AppPaths.ConfigPath("netzapret.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Как прошло чтение настроек.</summary>
    public enum ReadResult
    {
        /// <summary>Прочитаны.</summary>
        Read,

        /// <summary>Файла нет — свежая установка.</summary>
        Missing,

        /// <summary>Файл есть, но не прочитался: занят либо испорчен.</summary>
        Unreadable,
    }

    public static AppSettings Load(string? path = null) => TryLoad(path, out _);

    /// <summary>
    /// Настройки и то, как они прочитались.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Нужно тем, кому «файла нет» и «файл не прочитался» — разные ответы.
    /// Владелец 30.09: «почему у меня уже второй раз программа первого запуска
    /// появляется». Мастер показывался, когда <see cref="OnboardingDone"/>
    /// читалось как false, а читалось оно так всякий раз, когда чтение
    /// не удавалось: вместо настроек возвращались значения по умолчанию.
    /// Чем именно не удалось чтение у владельца, не установлено — в журнале
    /// причина не писалась.
    /// </para>
    /// <para>
    /// Занятый файл — не испорченный: окно, надзор и nz читают и пишут его
    /// из разных процессов. Такое чтение повторяется несколько раз с короткой
    /// паузой, прежде чем сдаться.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Имя выхода WARP — то же, что <c>Warp.MasqueTag</c>: библиотека настроек
    /// о подписках не знает, а сверить выбор с ним надо здесь.
    /// </summary>
    private const string WarpTag = "Cloudflare WARP";

    /// <summary>
    /// Переведён ли WARP в «выбор пути» (01.10); <c>null</c> — настройки старше.
    /// </summary>
    public bool? WarpIsPath { get; init; }

    /// <summary>
    /// Разовый перевод WARP из запасного в выбор пути (01.10).
    /// </summary>
    /// <remarks>
    /// <para>
    /// До 01.10 включённый WARP подмешивался к подпискам запасным; с 01.10 он
    /// ставит их на паузу. Прочитанный как есть, старый выключатель увёл бы
    /// в WARP целиком каждого, кто включал его запасным, — молча, с выходом
    /// в Москве вместо его серверов.
    /// </para>
    /// <para>
    /// Поэтому один раз: WARP был выбран сервером — он и есть путь, а выбор
    /// снимается (с выключением WARP туннель вернётся к автоподбору подписок);
    /// включён лишь запасным — выключается. Дальше выключатель значит то,
    /// что значит.
    /// </para>
    /// </remarks>
    private static AppSettings WarpAsPath(AppSettings read)
    {
        if (read.WarpIsPath == true)
            return read;

        bool chosen = read.PreferredServer == WarpTag;

        return read with
        {
            WarpEnabled = chosen || (read.WarpEnabled && !read.HasSubscriptionExit),
            PreferredServer = chosen ? null : read.PreferredServer,
            WarpIsPath = true,
        };
    }

    /// <summary>
    /// Выключен ли game filter разовым переводом (01.10); <c>null</c> — настройки старше.
    /// </summary>
    public bool? GameFilterReset { get; init; }

    /// <summary>
    /// Разовое выключение game filter у всех (владелец, 01.10).
    /// </summary>
    /// <remarks>
    /// Выключен по умолчанию он был и прежде, но включали его многие —
    /// советом из обсуждений, — и забывали. Цена измерена: при включённом
    /// десинк подделывал начало игрового UDP Valorant по сетям Riot из
    /// ipset-all (30.09), и под подозрением пинг Genshin (обсуждение #12).
    /// Один раз: включивший его после перевода сохраняет и отметку,
    /// и выключатель дальше значит то, что значит.
    /// </remarks>
    private static AppSettings GameFilterOnce(AppSettings read) =>
        read.GameFilterReset == true ? read : read with { GameFilter = false, GameFilterReset = true };

    /// <summary>
    /// Переведён ли пресет на Universal V11 Lite разовым переводом (03.10); <c>null</c> — настройки старше.
    /// </summary>
    public bool? PresetV11Lite { get; init; }

    /// <summary>
    /// Разовый перевод всех на Universal V11 Lite (владелец, 03.10).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Умолчание сменилось в тот же день (см. <see cref="PresetName"/>), но оно
    /// касается только новых установок, а замеры того дня — у всех: на V10
    /// игровой UDP платил winws2 за каждый новый поток, а сайты Cloudflare
    /// забирала по адресу секция IP fallback.
    /// </para>
    /// <para>
    /// Переводится всякий выбранный пресет. «Не запускать десинк»
    /// (<c>null</c>) остаётся как был: перевод молча включил бы десинк тому,
    /// кто его выключил. Один раз: выбравший после перевода другой пресет
    /// его и сохраняет.
    /// </para>
    /// <para>
    /// Переводит на нынешнее умолчание: с 19.10 настройки старше 03.10
    /// встают сразу на V12 Lite.
    /// </para>
    /// </remarks>
    private static AppSettings PresetOnce(AppSettings read) =>
        read.PresetV11Lite == true
            ? read
            : read with
            {
                PresetName = read.PresetName is null ? null : DefaultPresetName,
                PresetV11Lite = true,
            };

    /// <summary>
    /// Переведён ли V11 Lite на Universal V12 Lite разовым переводом (19.10); <c>null</c> — настройки старше.
    /// </summary>
    public bool? PresetV12Lite { get; init; }

    /// <summary>
    /// Разовый перевод с Universal V11 Lite на V12 Lite (владелец, 19.10).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Владелец: «переводи разово всех с V11 Lite на V12 Lite — как перевод
    /// 03.10, остальные пресеты не трогай». V12 Lite — тот же V11 Lite
    /// и секция «Hetzner TCP» (замер — у <see cref="PresetName"/>), а на
    /// V11 Lite стоит почти всякий: он был умолчанием и целью перевода 03.10.
    /// </para>
    /// <para>
    /// В отличие от 03.10 переводится только V11 Lite: выбравший другой пресет
    /// выбрал его сам. Один раз: вернувшийся после перевода на V11 Lite
    /// на нём и остаётся.
    /// </para>
    /// </remarks>
    private static AppSettings LiteToV12Once(AppSettings read) =>
        read.PresetV12Lite == true
            ? read
            : read with
            {
                PresetName = string.Equals(read.PresetName, "Universal V11 Lite", StringComparison.OrdinalIgnoreCase)
                    ? "Universal V12 Lite"
                    : read.PresetName,
                PresetV12Lite = true,
            };

    /// <summary>
    /// Переведён ли пресет с V12 на V13 разовым переводом (10.11); <c>null</c> — настройки старше.
    /// </summary>
    public bool? PresetV13 { get; init; }

    /// <summary>Пары разового перевода 10.11: с чего — на что.</summary>
    private static readonly (string From, string To)[] V13Moves =
    [
        ("Universal V12 Lite", "Universal V13 Lite"),
        ("Universal V12", "Universal V13"),
    ];

    /// <summary>
    /// Разовый перевод с Universal V12 Lite на V13 Lite и с V12 на V13 (владелец, 10.11).
    /// </summary>
    /// <remarks>
    /// <para>
    /// V13 и V13 Lite — те же V12 и V12 Lite, у X — наложение приветствием
    /// 4pda по адресам и по именам (замер — у <see cref="PresetName"/>). Пара
    /// сохраняет выбор ширины перехвата UDP: сидевший на полном V12 ради игр
    /// встаёт на полный V13, а не на Lite.
    /// </para>
    /// <para>
    /// Подделки, выбранные у секций V12 и V12 Lite (<see cref="FakeSwaps"/>),
    /// копируются на V13 и V13 Lite: секции у пар те же, с теми же местами,
    /// а без копии перевод молча вернул бы человеку подделки пресета. Прежние
    /// остаются — вернувшийся на V12 найдёт свои. Прочие пресеты и выключенный
    /// десинк не трогаются. Один раз: вернувшийся на V12 на нём и остаётся.
    /// </para>
    /// </remarks>
    private static AppSettings V12ToV13Once(AppSettings read)
    {
        if (read.PresetV13 == true)
            return read;

        var name = read.PresetName;

        foreach (var (from, to) in V13Moves)
        {
            if (string.Equals(read.PresetName, from, StringComparison.OrdinalIgnoreCase))
                name = to;
        }

        var swaps = read.FakeSwaps.ToList();

        foreach (var (from, to) in V13Moves)
        {
            foreach (var swap in read.FakeSwaps.Where(s => string.Equals(s.Preset, from, StringComparison.OrdinalIgnoreCase)))
            {
                bool taken = swaps.Any(s =>
                    string.Equals(s.Preset, to, StringComparison.OrdinalIgnoreCase)
                    && s.Section == swap.Section
                    && s.Slot == swap.Slot);

                if (!taken)
                    swaps.Add(swap with { Preset = to });
            }
        }

        return read with { PresetName = name, FakeSwaps = swaps, PresetV13 = true };
    }

    /// <summary>
    /// Переведён ли пресет с V13 на V14 разовым переводом (07.12); <c>null</c> — настройки старше.
    /// </summary>
    public bool? PresetV14 { get; init; }

    /// <summary>Пары разового перевода 07.12: с чего — на что.</summary>
    private static readonly (string From, string To)[] V14Moves =
    [
        ("Universal V13 Lite", "Universal V14 Lite"),
        ("Universal V13", "Universal V14"),
        ("Universal V13 YT FIX", "Universal V14"),
    ];

    /// <summary>
    /// Разовый перевод с Universal V13 и V13 YT FIX на V14, а с V13 Lite на V14 Lite (07.12).
    /// </summary>
    /// <remarks>
    /// <para>
    /// В V14 и V14 Lite встроен YT FIX (<c>nz-video.lua</c> с удвоением окна до 131 КБ и
    /// <c>nz-quic-upgrade.lua</c>) и секция «discord.com (QUIC по имени)» выше «Discord UDP».
    /// Подделки секций (<see cref="FakeSwaps"/>) копируются на целевой пресет (приоритет у
    /// активного пресета, если у пользователя были подделки сразу у V13 и V13 YT FIX); прежние
    /// остаются. Прочие пресеты и выключенный десинк не трогаются. Один раз: вернувшийся на
    /// V13 на нём и остаётся.
    /// </para>
    /// </remarks>
    private static AppSettings V13ToV14Once(AppSettings read)
    {
        if (read.PresetV14 == true)
            return read;

        var name = read.PresetName;

        foreach (var (from, to) in V14Moves)
        {
            if (string.Equals(read.PresetName, from, StringComparison.OrdinalIgnoreCase))
                name = to;
        }

        var swaps = read.FakeSwaps.ToList();

        // Активный пресет копируем первым, чтобы его подделки победили старые при слиянии V13 и V13 YT FIX в V14.
        var orderedMoves = V14Moves.OrderByDescending(m =>
            string.Equals(read.PresetName, m.From, StringComparison.OrdinalIgnoreCase));

        foreach (var (from, to) in orderedMoves)
        {
            foreach (var swap in read.FakeSwaps.Where(s => string.Equals(s.Preset, from, StringComparison.OrdinalIgnoreCase)))
            {
                bool taken = swaps.Any(s =>
                    string.Equals(s.Preset, to, StringComparison.OrdinalIgnoreCase)
                    && s.Section == swap.Section
                    && s.Slot == swap.Slot);

                if (!taken)
                    swaps.Add(swap with { Preset = to });
            }
        }

        return read with { PresetName = name, FakeSwaps = swaps, PresetV14 = true };
    }

    /// <summary>
    /// Переведён ли пресет с V14 на V15 разовым переводом (27.12); <c>null</c> — настройки старше.
    /// </summary>
    public bool? PresetV15 { get; init; }

    /// <summary>Пары разового перевода 27.12: с чего — на что (Max никому не навязывается).</summary>
    private static readonly (string From, string To)[] V15Moves =
    [
        ("Universal V14 Lite", "Universal V15 Lite"),
        ("Universal V14", "Universal V15"),
    ];

    /// <summary>
    /// Разовый перевод с Universal V14 на V15 и с V14 Lite на V15 Lite (27.12).
    /// </summary>
    /// <remarks>
    /// <para>
    /// В V15 и V15 Lite добавлена чистая IP-секция «Cloudflare TCP (IP)» (15 официальных
    /// IPv4 CIDR с <c>--filter-l7=tls,http</c> и наложением приветствия 4pda), которая
    /// снимает заморозку 16–26 КБ на сайтах Cloudflare вне доменных списков пресета, не
    /// трогая SYN и давая 0 регрессий на контрольных сайтах (живой A/B/A 27.12).
    /// Подделки секций (<see cref="FakeSwaps"/>) копируются на целевой пресет; прежние
    /// остаются. Прочие пресеты и выключенный десинк не трогаются; вернувшийся на V14
    /// на нём и остаётся.
    /// </para>
    /// </remarks>
    private static AppSettings V14ToV15Once(AppSettings read)
    {
        if (read.PresetV15 == true)
            return read;

        var name = read.PresetName;

        foreach (var (from, to) in V15Moves)
        {
            if (string.Equals(read.PresetName, from, StringComparison.OrdinalIgnoreCase))
                name = to;
        }

        var swaps = read.FakeSwaps.ToList();

        foreach (var (from, to) in V15Moves)
        {
            foreach (var swap in read.FakeSwaps.Where(s => string.Equals(s.Preset, from, StringComparison.OrdinalIgnoreCase)))
            {
                bool taken = swaps.Any(s =>
                    string.Equals(s.Preset, to, StringComparison.OrdinalIgnoreCase)
                    && s.Section == swap.Section
                    && s.Slot == swap.Slot);

                if (!taken)
                    swaps.Add(swap with { Preset = to });
            }
        }

        return read with { PresetName = name, FakeSwaps = swaps, PresetV15 = true };
    }

    /// <summary>
    /// «Selective Routing» для настроек старше 21.10: включён, если пулы уже заведены.
    /// </summary>
    /// <remarks>
    /// Отметки разового перевода не нужно: прочитанное значение пишется
    /// первым же сохранением, и дальше выключатель значит то, что значит.
    /// </remarks>
    private static AppSettings SelectiveRoutingOnce(AppSettings read) =>
        read.SelectiveRouting is null ? read with { SelectiveRouting = read.Pools.Count > 0 } : read;

    /// <summary>
    /// Теги серверов в настройках — без хвоста описания (<see cref="ServerDescription"/>).
    /// </summary>
    /// <remarks>
    /// С 27.10 разбор подписки отрезает «?serverDescription=…» от имени, и записанные
    /// прежде теги с хвостом не нашлись бы: закреплённый сервер ушёл бы в автоподбор,
    /// исключённые вернулись бы в него, пулы опустели. Снимать хвост можно при каждом
    /// чтении — второй раз снимать нечего.
    /// </remarks>
    private static AppSettings WithoutServerDescriptions(AppSettings read)
    {
        static string? Clean(string? tag) => tag is null ? null : ServerDescription.Strip(tag);

        return read with
        {
            PreferredServer = Clean(read.PreferredServer),
            AutoPickExcluded = [.. read.AutoPickExcluded.Where(s => s is not null).Select(ServerDescription.Strip).Distinct()],
            Pools = [.. read.Pools.Where(p => p is not null).Select(p => p with
            {
                Servers = [.. (p.Servers ?? []).Where(s => s is not null).Select(ServerDescription.Strip).Distinct()],
                Preferred = Clean(p.Preferred),
                Held = Clean(p.Held),
            })],
        };
    }

    /// <summary>
    /// Сняты ли правила по программе прежней разовой миграцией 04.10 (устарело, сбрасывается <see cref="Rules.ProgramRoutesMigration"/>); <c>null</c> — ещё нет.
    /// </summary>
    public bool? ProgramRulesRemoved { get; init; }

    /// <summary>
    /// Какие правила по программе сняты — словами, «Diablo IV.exe → VPN»: вернуть их, когда обход по программе переделают.
    /// </summary>
    public IReadOnlyList<string>? RemovedProgramRules { get; init; }

    /// <summary>
    /// Переведена ли часть «Звук голоса (адреса)» с прежнего «десинка» на «напрямую» разовым переводом
    /// (09.12, <see cref="Rules.DiscordVoiceDirectOnce"/>); <c>null</c> — ещё нет.
    /// </summary>
    public bool? DiscordVoiceDirectReset { get; init; }

    /// <summary>
    /// Переведены ли прежние <see cref="TunnelBypassPrograms"/> и однозначные папки
    /// <see cref="ProgramRoutes"/> на единые правила по процессу (<see cref="Rules.ProgramRoutesMigration"/>, 17.12);
    /// <c>null</c> — ещё нет.
    /// </summary>
    public bool? ProgramRoutesV2Migrated { get; init; }

    /// <summary>
    /// Версия программы, запущенная последней, — для уведомления после обновления (03.10).
    /// </summary>
    /// <remarks>
    /// Без сборки, одни три числа (<see cref="Updates.UpdateCheck.Current"/>): своя
    /// пересборка обновлением не считается. Решение — в <see cref="Updates.UpdateGreeting"/>.
    /// </remarks>
    public string? LastRunVersion { get; init; }

    /// <summary>
    /// Где стояло окно и какого размера, — чтобы открыться там же (10.11).
    /// </summary>
    /// <remarks>
    /// До того окно всегда вставало посередине экрана в 1080×720, а из трея
    /// оно через минуту закрывается по-настоящему и создаётся заново — так
    /// что забывалось и положение внутри одного запуска. <c>null</c> — прежнее
    /// поведение: посередине.
    /// </remarks>
    public WindowPlace? Window { get; init; }

    /// <summary>
    /// Разовый перевод постквантового REALITY с 1.6.7 на автовыбор и защита от одновременного
    /// включения взаимоисключающих <see cref="RealityMlkem"/> и <see cref="RealityMlkemAuto"/>.
    /// </summary>
    /// <remarks>
    /// В 1.6.7 <see cref="RealityMlkem"/> стоял включённым по умолчанию и переписывал
    /// отпечаток на Chrome — это ломало часть серверов REALITY TCP. Старые файлы настроек
    /// переводятся один раз в режим автовыбора (<see cref="RealityMlkemReset"/> = true),
    /// а дальше выбор человека не трогается. Если в файле руками выставлены оба флага,
    /// побеждает принудительный <see cref="RealityMlkem"/>.
    /// </remarks>
    private static AppSettings RealityMlkemOnce(AppSettings read)
    {
        if (read.RealityMlkemReset != true)
            return read with { RealityMlkem = false, RealityMlkemAuto = true, RealityMlkemReset = true };

        return read.RealityMlkem && read.RealityMlkemAuto
            ? read with { RealityMlkemAuto = false }
            : read;
    }

    /// <summary>
    /// Настройки с нуля — с отметками разовых переводов.
    /// </summary>
    /// <remarks>
    /// Без отметок первое сохранение таких настроек выглядело бы старым файлом,
    /// и следующее чтение перевело бы их ещё раз: включённый человеком game
    /// filter молча выключился бы.
    /// </remarks>
    public static AppSettings Fresh => new() { WarpIsPath = true, GameFilterReset = true, PresetV11Lite = true, PresetV12Lite = true, PresetV13 = true, PresetV14 = true, PresetV15 = true, RealityMlkemReset = true, DiscordVoiceDirectReset = true, ProgramRoutesV2Migrated = true };

    /// <summary>Есть ли выход кроме WARP: подписка или отдельные ключи.</summary>
    [JsonIgnore]
    private bool HasSubscriptionExit => !string.IsNullOrWhiteSpace(SubscriptionUrl) || KeysEnabled;

    public static AppSettings TryLoad(string? path, out ReadResult result)
    {
        var target = path ?? DefaultPath;

        if (!File.Exists(target))
        {
            result = ReadResult.Missing;
            return Fresh;
        }

        string? text;
        try
        {
            text = AtomicFile.ReadAllTextWithRetry(target, attempts: 5, delayMs: 60);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            text = null;
        }

        if (text is null)
        {
            result = ReadResult.Unreadable;
            return Fresh;
        }

        try
        {
            var read = JsonSerializer.Deserialize<AppSettings>(text, Options)
                ?? throw new JsonException("пустой файл настроек");

            result = ReadResult.Read;

            // Режим сводится к выключателям при каждом чтении. 0.7.0 писала
            // «выборочный» рядом с включённым «игнорировать исключения»:
            // тогда настройка режима не меняла. С 23.09 меняет, и прочитанный
            // как есть записанный режим развёл бы окно и движок — окно
            // показывало бы «всё в туннель», а конфиг собирался бы по книге.
            //
            // 8.8.8.8 переводится на 8.8.4.4: это тот же Google с тем же
            // сертификатом, а записан он почти у всех потому, что стоял
            // по умолчанию, а не потому, что выбран. Без перевода смена
            // умолчания 27.09 досталась бы только новым установкам.
            //
            // Mullvad тоже: его убрали из списка 10.10, и выбравший его
            // остался бы с DoH на адрес без имени для сертификата — туннель
            // без имён.
            // При ручной правке JSON в коллекциях мог оказаться явный null —
            // подменяем пустыми коллекциями до разовых миграций, иначе LINQ/Where
            // упадёт с ArgumentNullException и сбросит все настройки к умолчанию.
            read = read with
            {
                AutoPickExcluded = read.AutoPickExcluded ?? [],
                Pools = read.Pools ?? [],
                FakeSwaps = read.FakeSwaps ?? [],
                ProgramRoutes = read.ProgramRoutes ?? [],
                RouteFolders = read.RouteFolders ?? new Dictionary<string, string>(),
                RouteOrder = read.RouteOrder ?? [],
                MadeFolders = read.MadeFolders ?? [],
                FolderLabels = read.FolderLabels ?? new Dictionary<string, string>(),
                TunnelBypassPrograms = read.TunnelBypassPrograms ?? [],
                DnsProfiles = read.DnsProfiles ?? [],
                Mode = read.Engines.Mode,
                DnsServer = string.IsNullOrWhiteSpace(read.DnsServer) || read.DnsServer.Trim() is "8.8.8.8" or MullvadDns ? GoogleDns : read.DnsServer.Trim(),
                DirectDnsServer = NormalizeOptionalDns(read.DirectDnsServer),
                TunnelDnsServer = NormalizeOptionalDns(read.TunnelDnsServer),
                SpareDnsServer = NormalizeOptionalDns(read.SpareDnsServer),
            };

            return RealityMlkemOnce(WithoutServerDescriptions(SelectiveRoutingOnce(HomeWideOnce(V14ToV15Once(V13ToV14Once(V12ToV13Once(LiteToV12Once(PresetOnce(GameFilterOnce(WarpAsPath(read)))))))))));
        }
        catch (Exception)
        {
            // Испорченный файл настроек не повод не запуститься: берём значения
            // по умолчанию, а сохранение перезапишет его корректным.
            result = ReadResult.Unreadable;
            return Fresh;
        }
    }

    private static string? NormalizeOptionalDns(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim() == MullvadDns
            ? null
            : value.Trim() is "8.8.8.8" ? GoogleDns : value.Trim();

    /// <summary>
    /// Записывает настройки целиком и разом.
    /// </summary>
    /// <remarks>
    /// Через временный файл и подмену: прежняя запись поверх открытого файла
    /// сперва обрезала его до нуля, и чтение из другого процесса в это мгновение
    /// получало пустоту — то есть настройки по умолчанию, вплоть до мастера
    /// первого запуска (30.09). Подмена файла на Windows падает, пока его держит
    /// читающий, — поэтому несколько попыток.
    /// </remarks>
    public void Save(string? path = null) =>
        AtomicFile.WriteAllText(path ?? DefaultPath, JsonSerializer.Serialize(this, Options));

    /// <remarks>
    /// <para>
    /// Имена — те же, что в окне с 04.10 (<see cref="WorkModes"/>). До 06.10
    /// здесь стояли прежние пять («выборочно», «всё через VPN, кроме РФ»), и
    /// отчёт владельца 06.10 называл один режим двумя языками: сводка —
    /// «Гибрид», «Диагностика» и проверка блокировок — «выборочно».
    /// </para>
    /// <para>
    /// Режим с туннелем без выхода называется тем, чем он на деле и является.
    /// Иначе выходит обман в одну строку: человек читает «Гибрид», ждёт, что
    /// часть имён пойдёт через VPN, а туннеля нет вовсе — и не понимает,
    /// почему правило «через VPN» ничего не меняет.
    /// </para>
    /// </remarks>
    public string DescribeMode()
    {
        var engines = Engines;

        if (WorkModes.Of(engines) is not { } mode)
            return "выключено";

        var name = WorkModes.Name(mode);

        if (engines.Tunnel && !HasTunnelExit)
            return engines.Desync ? $"{name} — VPN не задан, работает только десинк" : $"{name} — VPN не задан";

        return engines.Tunnel && engines.IgnoreExclusions ? $"{name} без исключений" : name;
    }

    /// <summary>Нужен ли в этом режиме туннель.</summary>
    /// <remarks>
    /// <para>
    /// Поднимать sing-box там, где он никуда не ведёт, значит без причины
    /// держать TUN и путать поиск неисправностей: адаптер есть, маршруты
    /// стоят, а трафик через них не идёт.
    /// </para>
    /// <para>
    /// Не сохраняется: выводится из режима. Попав в файл, такое поле выглядит
    /// настройкой — его правят, а оно не действует, потому что при чтении
    /// пересчитывается заново.
    /// </para>
    /// </remarks>
    /// <remarks>
    /// Выключатель спрашивается первым, и это исправление 21.09. Он тогда
    /// только появился, а здесь по-прежнему спрашивался режим — и туннель
    /// поднимался бы при погашенном выключателе, потому что режим при этом
    /// остаётся «выборочным». Щелчок не делал ничего, и узнать об этом
    /// можно было бы только по живому TUN.
    /// </remarks>
    [JsonIgnore]
    public bool NeedsProxy => Engines.Tunnel && Mode switch
    {
        // Выборочный без выхода — это просто десинк, и поднимать ради него
        // TUN незачем. В этом режиме всё и так идёт мимо туннеля, кроме
        // выведенных в него правилами; без подписки выводить некуда,
        // и правила «через VPN» молча не срабатывают — ровно как если бы
        // человек выбрал «только десинк» руками.
        //
        // Прежде здесь смотрели на один режим, и без подписки не поднималось
        // НИЧЕГО: сборка конфига отвечала «Подписка не задана», запуск
        // отказывался, и десинк не получал своего шанса. Программа без
        // подписки выглядела нерабочей целиком, хотя половина её работы
        // подписки не требует вовсе.
        OperatingMode.Selective => HasTunnelExit,

        // А вот «всё через VPN» без выхода молча превратилось бы в «ничего
        // через VPN» — то есть в обратное обещанному, и трафик, который
        // человек просил спрятать, пошёл бы открыто. Здесь отказ громче
        // и честнее: пусть сборка конфига скажет, чего не хватает.
        OperatingMode.ProxyAll or OperatingMode.ProxyStrict => true,

        _ => false,
    };

    /// <summary>
    /// Есть ли куда заворачивать трафик.
    /// </summary>
    /// <remarks>
    /// WARP считается выходом наравне с подпиской: он и заведён затем, чтобы
    /// работать, когда подписки нет. Прежде сборка конфига отказывалась
    /// при пустой ссылке, не глядя на выключатель, и включённый WARP
    /// в одиночку не поднимался вовсе.
    /// </remarks>
    [JsonIgnore]
    public bool HasTunnelExit =>
        !string.IsNullOrWhiteSpace(SubscriptionUrl)
        || WarpEnabled
        || KeysEnabled
        || Mods.ModContent.HasActiveTunnelExits();

    /// <summary>
    /// Есть ли отдельные ключи в работе (0.9.0).
    /// </summary>
    /// <remarks>
    /// Сами ключи — в subscriptions.json рядом со ссылками: это пароли,
    /// и в настройках им не место. Здесь только признак, чтобы с одними
    /// ключами, без подписки и WARP, программа не решала, что выхода нет.
    /// Ставит его окно (SubscriptionBook); консоль ключей не читает.
    /// </remarks>
    public bool KeysEnabled { get; init; }

    /// <summary>
    /// Нужен ли десинк.
    /// </summary>
    /// <remarks>
    /// <para>
    /// По выключателю, а не по режиму, и это исправление 21.09. Прежде
    /// здесь стояло «режим не выключен и пресет задан», и выключенный
    /// десинк поднимался бы как ни в чём не бывало: режимом «туннель
    /// без десинка» оказывается ProxyAll, а условие пропускало его
    /// насквозь.
    /// </para>
    /// <para>
    /// Глубже причина в том, что сочетаний четыре, а режимов пять, и одно
    /// из сочетаний режимом не выражается вовсе — «туннель по маршрутам
    /// без десинка». Спрашивать режим о том, чего он не знает, значит
    /// получать неверный ответ молча.
    /// </para>
    /// </remarks>
    /// <remarks>
    /// С 23.09 — по <see cref="EngineChoice.DesyncRuns"/>: при игнорируемых
    /// исключениях всё уходит в туннель, и у десинка работы нет.
    /// </remarks>
    [JsonIgnore]
    public bool NeedsDesync => Engines.DesyncRuns && (UseOrchestra || PresetName is not null);

    /// <summary>
    /// Поднимать ли движок туннеля ради одного DNS — при десинке без туннеля.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Замер 03.10 у владельца: открытый DNS (UDP/53) к 8.8.4.4 и 1.0.0.1
    /// подменяется — <c>whoami.akamai.net</c> отвечает 193.232.93.x, а
    /// www.youtube.com и rutracker.org получают NXDOMAIN с флагом aa (по вики
    /// Zapret GUI — DNAT ТСПУ на резолверы НСДИ, с августа 2026). Без туннеля
    /// имена разрешает сама Windows, и десинку тогда нечего чинить: имя
    /// не разрешилось.
    /// </para>
    /// <para>
    /// Владелец 03.10: пробовать, если DNS стоит «через туннель». Туннеля здесь
    /// нет, поэтому «через туннель» значит «через движок»: sing-box ловит
    /// запросы Windows к её же резолверам в узком TUN и спрашивает выбранный
    /// резолвер по DoH напрямую. Выхода VPN в таком конфиге нет, системный
    /// DNS не трогается. По умолчанию выключено вместе с «через туннель».
    /// </para>
    /// </remarks>
    [JsonIgnore]
    public bool NeedsDnsEngine => !NeedsProxy && NeedsDesync
        && (UseRouterDns || DnsCryptActive is not null || ModDnsActive is not null
            || EffectiveDnsEngineInDesync || CustomDnsResolvers.AnyModRequiresDnsEngine);

    public string DescribeServer() => PreferredServer ?? "авто (по задержке)";

    public string DescribePreset() => PresetName ?? "не запускать";

    /// <summary>Название активного способа десинка: «Оркестратор» либо имя выбранного пресета.</summary>
    public string DescribeDesync() => UseOrchestra ? "Оркестратор (автоподбор)" : DescribePreset();
}

/// <summary>
/// Обычное (не развёрнутое) место окна в точках экрана и развёрнуто ли оно.
/// </summary>
/// <remarks>
/// Числа — как их отдаёт и берёт <c>GetWindowPlacement</c> (координаты рабочей
/// области, физические пиксели): так развёрнутое окно помнит, куда вернуться,
/// а мониторы с разным масштабом не путают размер.
/// </remarks>
public sealed record WindowPlace
{
    public int Left { get; init; }

    public int Top { get; init; }

    public int Right { get; init; }

    public int Bottom { get; init; }

    public bool Maximized { get; init; }
}

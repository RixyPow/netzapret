namespace NetZapret.Zapret.Orchestra;

/// <summary>Одна стратегия в пуле нативного C-оркестратора <c>winws2</c>.</summary>
/// <param name="Pool">Имя пула (<c>tls</c>, <c>http</c>, <c>quic</c>, <c>discord</c>, <c>stun</c>, <c>mtproto</c>, <c>unknown</c>, <c>tcp_other</c>, <c>dns</c>).</param>
/// <param name="Id">Стабильный текстовый идентификатор (<c>:strategy=&lt;id&gt;</c> в SQLite-базе; порядок можно менять без потери обучения).</param>
/// <param name="Tier">Эшелон приоритета (<c>r</c> — рекомендуемые, <c>s</c> — стандартные, <c>k</c> — усиленные, <c>e</c> — редкие).</param>
/// <param name="Title">Человекопонятное русское название для интерфейса и <c>nz orchestra</c>.</param>
/// <param name="Steps">Шаги <c>--lua-desync</c> без ключа и без тегов <c>:strategy=</c>/<c>:stier=</c> (они добавляются при сборке).</param>
/// <param name="OptionalLuaModule">Опциональный Lua-модуль (например <c>nz-quic-upgrade.lua</c>); если файла нет на диске, стратегия пропускается.</param>
/// <param name="OptionalBlobFile">Опциональный файл образца (например <c>bin/nz-quic_initial_www_google_com_2.bin</c>); если файла нет на диске, стратегия пропускается.</param>
public sealed record OrchestraStrategy(
    string Pool,
    string Id,
    string Tier,
    string Title,
    IReadOnlyList<string> Steps,
    string? OptionalLuaModule = null,
    string? OptionalBlobFile = null);

/// <summary>Описание пула оркестратора для отображения в окне и диагностике.</summary>
public sealed record OrchestraPoolInfo(string Key, string Title, string ShortTitle, bool Optional = false);

/// <summary>Объявление образца пакета (<c>--blob=</c>) для каталога оркестратора.</summary>
public sealed record OrchestraBlobDecl(string Name, string Spec, string? RelativeFile = null);

/// <summary>
/// Выверенный каталог стратегий для нативного C-оркестратора <c>winws2</c>.
/// </summary>
/// <remarks>
/// <para>
/// В отличие от сырого <c>circular-config.txt</c> с сотнями дублей, здесь собраны
/// проверенные на живых российских сетях приёмы из <c>Universal V15</c>, <see cref="RecipeCatalog"/>
/// и базового набора Zapret2, разнесённые по эшелонам <c>stier=r/s/k/e</c> ради быстрой сходимости.
/// </para>
/// <para>
/// Служебные идентификаторы <c>pass</c>, <c>drop</c>, <c>wssize_1_1_multidisorder_complex</c>
/// и <c>wssize_1_1_multisplit_complex</c> сохранены дословно: нативный C-оркестратор
/// <c>winws2</c> распознаёт их при работе с <c>home_ipset</c>, <c>skip_pass</c> и
/// видеосерверами Google (<c>74.125.*</c>, <c>173.194.*</c>).
/// </para>
/// </remarks>
public static class OrchestraCatalog
{
    public const string PoolTls = "tls";
    public const string PoolHttp = "http";
    public const string PoolQuic = "quic";
    public const string PoolDiscord = "discord";
    public const string PoolWireguard = "wireguard";
    public const string PoolStun = "stun";
    public const string PoolMtproto = "mtproto";
    public const string PoolUnknown = "unknown";
    public const string PoolTcpOther = "tcp_other";
    public const string PoolDns = "dns";

    /// <summary>Метаданные всех поддерживаемых пулов.</summary>
    public static IReadOnlyList<OrchestraPoolInfo> Pools { get; } =
    [
        new(PoolTls, "HTTPS (TLS 443)", "TLS"),
        new(PoolHttp, "HTTP (порт 80)", "HTTP"),
        new(PoolQuic, "QUIC / HTTP3 (UDP 443)", "QUIC"),
        new(PoolDiscord, "Голос Discord (UDP)", "Discord"),
        new(PoolWireguard, "WireGuard (UDP 51820)", "WireGuard", Optional: true),
        new(PoolStun, "Звонки и WebRTC (STUN)", "STUN"),
        new(PoolMtproto, "Telegram (MTProto)", "MTProto"),
        new(PoolUnknown, "Игровой и прочий UDP", "Игры UDP", Optional: true),
        new(PoolTcpOther, "Прочие порты TCP (444–65535)", "Прочий TCP", Optional: true),
        new(PoolDns, "Защита открытого DNS (UDP 53)", "DNS 53", Optional: true),
    ];

    /// <summary>Все образцы пакетов из <c>vendor/zapret-gui/bin</c>, <c>config/blobs</c> (для <see cref="RecipeCatalog"/>) и встроенные hex-маски.</summary>
    public static IReadOnlyList<OrchestraBlobDecl> Blobs { get; } =
    [
        new("tls_google", "@bin/tls_clienthello_www_google_com.bin", "bin/tls_clienthello_www_google_com.bin"),
        new("tls_4pda", "@bin/tls_clienthello_4pda_to.bin", "bin/tls_clienthello_4pda_to.bin"),
        new("tls_vk", "@bin/tls_clienthello_vk_com.bin", "bin/tls_clienthello_vk_com.bin"),
        new("tls_vk_kyber", "@bin/tls_clienthello_vk_com_kyber.bin", "bin/tls_clienthello_vk_com_kyber.bin"),
        new("tls_max", "@bin/tls_clienthello_max_ru.bin", "bin/tls_clienthello_max_ru.bin"),
        new("tls_sber", "@bin/tls_clienthello_sberbank_ru.bin", "bin/tls_clienthello_sberbank_ru.bin"),
        new("tls_gosuslugi", "@bin/tls_clienthello_gosuslugi_ru.bin", "bin/tls_clienthello_gosuslugi_ru.bin"),
        new("tls_sferum", "@bin/tls_clienthello_www_sferum_ru.bin", "bin/tls_clienthello_www_sferum_ru.bin"),
        new("tls_iana", "@bin/tls_clienthello_iana_org.bin", "bin/tls_clienthello_iana_org.bin"),
        // Образцы NetZapret (config/blobs → bin/nz-*), необходимые для совместимости со всеми ручными рецептами RecipeCatalog.
        new("tls_awswaf", "@bin/nz-tls_clienthello_awswaf_com.bin", "bin/nz-tls_clienthello_awswaf_com.bin"),
        new("tls_steam_chat", "@bin/nz-tls_clienthello_steam_chat_com.bin", "bin/nz-tls_clienthello_steam_chat_com.bin"),
        new("tls_steamstatic", "@bin/nz-tls_clienthello_steamstatic_com.bin", "bin/nz-tls_clienthello_steamstatic_com.bin"),
        new("tls_teamspeak", "@bin/nz-tls_clienthello_teamspeak_com.bin", "bin/nz-tls_clienthello_teamspeak_com.bin"),
        new("tls_4", "@bin/tls_clienthello_4.bin", "bin/tls_clienthello_4.bin"),
        new("tls_5", "@bin/tls_clienthello_5.bin", "bin/tls_clienthello_5.bin"),
        new("tls_7", "@bin/tls_clienthello_7.bin", "bin/tls_clienthello_7.bin"),
        new("syndata3", "@bin/tls_clienthello_3.bin", "bin/tls_clienthello_3.bin"),
        new("stun_pat", "@bin/stun.bin", "bin/stun.bin"),
        new("stun2", "@bin/stun2.bin", "bin/stun2.bin"),
        new("active_discord", "@bin/ACTIVE_DISCORD_UDP.bin", "bin/ACTIVE_DISCORD_UDP.bin"),
        new("active_game", "@bin/ACTIVE_GAME_UDP.bin", "bin/ACTIVE_GAME_UDP.bin"),
        new("quic_google", "@bin/quic_initial_www_google_com.bin", "bin/quic_initial_www_google_com.bin"),
        new("quic_google2", "@bin/nz-quic_initial_www_google_com_2.bin", "bin/nz-quic_initial_www_google_com_2.bin"),
        new("quic_vk", "@bin/quic_initial_vk_com.bin", "bin/quic_initial_vk_com.bin"),
        new("quic_4pda", "@bin/quic_initial_4pda_to.bin", "bin/quic_initial_4pda_to.bin"),
        new("quic_5ka", "@bin/quic_initial_5ka_ru.bin", "bin/quic_initial_5ka_ru.bin"),
        new("quic_lemana", "@bin/nz-quic_initial_lemana_pro.bin", "bin/nz-quic_initial_lemana_pro.bin"),
        new("quic_steam_chat", "@bin/nz-quic_initial_steam_chat_com.bin", "bin/nz-quic_initial_steam_chat_com.bin"),
        new("quic_steamstatic", "@bin/nz-quic_initial_steamstatic_com.bin", "bin/nz-quic_initial_steamstatic_com.bin"),
        new("quic1", "@bin/quic_1.bin", "bin/quic_1.bin"),
        new("fake_quic", "@bin/fake_quic.bin", "bin/fake_quic.bin"),
        new("fake_default_udp", "0x00000000000000000000000000000000"),
        new("hex_zeros16", "0x00000000000000000000000000000000"),
        new("hex_00", "0x00"),
    ];

    /// <summary>Полный каталог стратегий по всем пулам.</summary>
    public static IReadOnlyList<OrchestraStrategy> All { get; } =
    [
        // ==================== TLS (HTTPS 443) ====================
        // Порядок эшелона r выверен по живому A/B-замеру 02.01.2027 (B1–B5):
        // - seqovl_4pda дал 379 успехов / 31 промах (92,4 %) и разблокировал speed.cloudflare.com до 96–117 Мбит/с;
        // - hostfakesplit_multi, hostfakesplit_ozon, clone_fake_multidisorder и wssize_1_1_multisplit_complex
        //   стабильно пробивали youtube.com / i.ytimg.com, тогда как wssize_1_1_multidisorder_complex ушёл в s.
        new(PoolTls, "pass", "r", "Без обхода (pass)",
            ["pass"]),
        new(PoolTls, "seqovl_4pda", "r", "Наложение приветствием 4pda",
            ["multisplit:pos=1:seqovl=568:seqovl_pattern=tls_4pda"]),
        new(PoolTls, "multidisorder_complex", "r", "Разрез по имени (multidisorder)",
            ["multidisorder:pos=1,host+2,sld+2,sld+5,sniext+1,sniext+2,endhost-2:seqovl=1"]),
        new(PoolTls, "hostfakesplit_multi", "r", "Разрез с белыми именами (Google/Vimeo)",
            ["hostfakesplit_multi:hosts=google.com,vimeo.com:tcp_ts=-1000:tcp_md5:repeats=2"],
            OptionalLuaModule: "zapret-multishake.lua"),
        new(PoolTls, "hostfakesplit_ozon", "r", "Разрез с белым именем (Ozon)",
            ["hostfakesplit:host=ozon.ru:tcp_ts=-1000:tcp_md5:repeats=4"]),
        new(PoolTls, "clone_fake_multidisorder", "r", "Клон ClientHello + разрез по имени",
            [
                "tls_client_hello_clone:blob=cloned_hello:fallback=tls_google:sni_del:sni_first=www.google.com",
                "fake:blob=cloned_hello:ip_autottl=-1,3-20:ip6_autottl=-1,3-20:repeats=6:tcp_ack=-66000",
                "multidisorder:pos=1,host+2,sld+2,sld+5,sniext+1,sniext+2,endhost-2:seqovl=1",
            ]),
        new(PoolTls, "wssize_1_1_multisplit_complex", "r", "Малое окно 1:1 + сплит (видео Google)",
            [
                "wssize:wsize=1:scale=1",
                "multisplit:pos=1,host+2,sld+2,sld+5,sniext+1,sniext+2,endhost-2:seqovl=1",
            ]),
        new(PoolTls, "fake_multidisorder", "r", "Подделка Google + разрез по имени",
            [
                "fake:blob=tls_google:ip_autottl=-1,3-20:ip6_autottl=-1,3-20:repeats=6:tcp_ack=-66000",
                "multidisorder:pos=1,host+2,sld+2,sld+5,sniext+1,sniext+2,endhost-2:seqovl=1",
            ]),
        new(PoolTls, "fake_multisplit_google", "r", "Подделка Google + сплит по имени",
            [
                "fake:blob=tls_google:ip_autottl=-1,3-20:ip6_autottl=-1,3-20:repeats=6:tcp_ack=-66000",
                "multisplit:pos=1,host+2,sld+2,sld+5,sniext+1,sniext+2,endhost-2:seqovl=1",
            ]),
        new(PoolTls, "tls_multisplit_sni_google", "r", "Наложение по SNI (Google)",
            ["tls_multisplit_sni:seqovl=652:seqovl_pattern=tls_google"],
            OptionalLuaModule: "custom_funcs.lua"),
        new(PoolTls, "fake_fakedsplit_ts", "r", "Подделка и обманка (Flowseal ALT)",
            [
                "fake:blob=tls_google:tcp_ts=-600000:repeats=6:ip_id=zero",
                "fakedsplit:pos=midsld:tcp_ts=-600000:ip_id=zero",
            ]),
        new(PoolTls, "wssize_1_1_multidisorder_complex", "s", "Малое окно 1:1 + разрез (видео Google)",
            [
                "wssize:wsize=1:scale=1",
                "multidisorder:pos=1,host+2,sld+2,sld+5,sniext+1,sniext+2,endhost-2:seqovl=1",
            ]),
        new(PoolTls, "syndata_hostfakesplit_multi", "s", "SYN-данные + белые имена",
            [
                "send:repeats=2",
                "syndata:blob=stun_pat",
                "hostfakesplit_multi:hosts=google.com,vimeo.com:tcp_ts=-1000:tcp_md5:repeats=2",
            ],
            OptionalLuaModule: "zapret-multishake.lua"),
        new(PoolTls, "syndata_tls_multisplit_sni", "s", "SYN-данные + наложение SNI",
            [
                "send:repeats=2",
                "syndata:blob=stun_pat",
                "tls_multisplit_sni:seqovl=652:seqovl_pattern=tls_google",
            ],
            OptionalLuaModule: "custom_funcs.lua"),
        new(PoolTls, "seqovl_google_652", "s", "Наложение приветствием Google (652)",
            ["multisplit:pos=2:seqovl=652:seqovl_pattern=tls_google"]),
        new(PoolTls, "seqovl_max", "s", "Наложение приветствием Max.ru",
            ["multisplit:pos=1:seqovl=650:seqovl_pattern=tls_max"]),
        new(PoolTls, "seqovl_vk", "s", "Наложение приветствием VK",
            ["multisplit:pos=1:seqovl=620:seqovl_pattern=tls_vk"]),
        new(PoolTls, "seqovl_sber", "s", "Наложение приветствием Сбер",
            ["multisplit:pos=1:seqovl=650:seqovl_pattern=tls_sber"]),
        new(PoolTls, "seqovl_gosuslugi", "s", "Наложение приветствием Госуслуги",
            ["multisplit:pos=1:seqovl=650:seqovl_pattern=tls_gosuslugi"]),
        new(PoolTls, "multisplit_stun_740", "s", "Наложение STUN (740)",
            ["multisplit:pos=1:seqovl=740:seqovl_pattern=stun_pat"]),
        new(PoolTls, "multidisorder_midsld", "s", "Простой разрез по середине домена",
            ["multidisorder:payload=tls_client_hello:pos=1,midsld"]),
        new(PoolTls, "fakedsplit_autottl", "s", "FakedSplit с autoTTL и badseq",
            ["fakedsplit:pos=1:repeats=8:tcp_ack=-66000:tcp_ts_up:ip_autottl=-1,3-20:ip6_autottl=-1,3-20"]),
        // По замеру B1 02.01.2027 голый tcp_ts=-600000 долетал до серверов без TCP timestamps (fake_reached + RST);
        // добавлены ip_autottl и tcp_ack=-66000, эшелон понижен до k.
        new(PoolTls, "seqovl_sferum_661", "k", "Подделка и наложение Sferum (661)",
            [
                "fake:blob=tls_sferum:ip_autottl=-1,3-20:ip6_autottl=-1,3-20:tcp_ack=-66000:repeats=6",
                "multisplit:pos=1:seqovl=661:seqovl_pattern=tls_sferum",
            ]),
        new(PoolTls, "fake_google_badseq_split", "k", "Подделка Google badseq + сплит",
            [
                "fake:blob=tls_google:repeats=6:tcp_ack=-66000:tcp_ts_up:ip_autottl=2,3-20:ip6_autottl=2,3-20",
                "multisplit:pos=midsld",
            ]),
        new(PoolTls, "fake_google_ts600k", "k", "Подделка Google со сдвигом времени",
            ["fake:blob=tls_google:repeats=6:tcp_ts=-600000"]),
        new(PoolTls, "syndata_google_split", "k", "SYN-данные Google + сплит",
            [
                "send:repeats=2",
                "syndata:blob=tls_google",
                "multisplit:pos=midsld",
            ]),
        new(PoolTls, "syndata_max_split", "k", "SYN-данные Max.ru + сплит",
            [
                "send:repeats=2",
                "syndata:blob=tls_max",
                "multisplit:pos=midsld",
            ]),
        new(PoolTls, "fake_md5_multidisorder", "k", "Подделка MD5 + разрез",
            [
                "fake:blob=tls_google:repeats=6:tcp_md5",
                "multidisorder:payload=tls_client_hello:pos=1,midsld:tcp_md5",
            ]),
        new(PoolTls, "fake_badsum_disorder", "e", "Подделка badsum + разрез",
            [
                "fake:blob=fake_default_tls:repeats=6:badsum",
                "multidisorder:payload=tls_client_hello:pos=1,midsld",
            ]),
        new(PoolTls, "fake_ttl2_disorder", "e", "Подделка TTL=2 + разрез",
            [
                "fake:blob=tls_google:ip_ttl=2:ip6_ttl=2:repeats=6",
                "multidisorder:payload=tls_client_hello:pos=1,midsld",
            ]),
        new(PoolTls, "multisplit_unset_ack", "e", "Сплит со сбросом ACK",
            ["multisplit:payload=tls_client_hello:pos=1:tcp_flags_unset=ack"]),

        // ==================== HTTP (порт 80) ====================
        new(PoolHttp, "pass", "r", "Без обхода (pass)",
            ["pass"]),
        new(PoolHttp, "http_methodeol", "r", "Перенос строки перед HTTP-методом",
            ["http_methodeol"]),
        new(PoolHttp, "http_methodeol_split", "r", "Перенос метода + разрез Host",
            ["http_methodeol", "multisplit:pos=host+1"]),
        new(PoolHttp, "http_hostfakesplit_google", "r", "Подмена Host (Google)",
            ["hostfakesplit:host=google.com:midhost=midsld"]),
        new(PoolHttp, "http_hostfakesplit_yandex", "s", "Подмена Host (Яндекс)",
            ["hostfakesplit:host=yandex.ru:midhost=midsld"]),
        new(PoolHttp, "http_multidisorder_host", "s", "Разрез HTTP Host",
            ["multidisorder:pos=method+2,host+1"]),
        new(PoolHttp, "http_hostcase_split", "s", "Регистр заголовка HoSt + разрез",
            ["http_hostcase:spell=HoSt", "multisplit:pos=1,host+1,midsld"]),
        new(PoolHttp, "http_fake_autottl_disorder", "s", "Подделка HTTP autoTTL + разрез",
            [
                "fake:blob=fake_default_http:repeats=6:ip_autottl=2,3-20:ip6_autottl=2,3-20:tcp_md5",
                "multidisorder:pos=host+1",
            ]),
        new(PoolHttp, "http_fake_badsum_disorder", "k", "Подделка HTTP badsum + разрез",
            [
                "fake:blob=fake_default_http:repeats=8:badsum:ip_ttl=1:ip6_ttl=1",
                "multidisorder:pos=host+1",
            ]),
        new(PoolHttp, "http_syndata_disorder", "k", "SYN-данные + разрез HTTP",
            ["syndata", "multidisorder:pos=host+1"]),

        // ==================== QUIC / HTTP3 (UDP 443) ====================
        // По замеру 02.01.2027 quic_google2_upgrade (8/10 в B3, пробивает i.ytimg.com 3/3)
        // и quic_google_upgrade (6/7 в B1) стабильно опережают простой quic_google_autottl.
        new(PoolQuic, "pass", "r", "Без обхода (pass)",
            ["pass"]),
        new(PoolQuic, "quic_google2_upgrade", "r", "Подделка QUIC Google v2 + quic_upgrade",
            [
                "fake:blob=quic_google2:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all:out_range=-n2",
                "quic_upgrade",
            ],
            OptionalLuaModule: "nz-quic-upgrade.lua",
            OptionalBlobFile: "bin/nz-quic_initial_www_google_com_2.bin"),
        new(PoolQuic, "quic_google_upgrade", "r", "Подделка QUIC Google + quic_upgrade",
            [
                "fake:blob=quic_google:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all:out_range=-n2",
                "quic_upgrade",
            ],
            OptionalLuaModule: "nz-quic-upgrade.lua"),
        new(PoolQuic, "quic_google_autottl", "r", "Подделка QUIC Google (autoTTL)",
            ["fake:blob=quic_google:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all:out_range=-n2"]),
        new(PoolQuic, "quic_vk_autottl", "r", "Подделка QUIC VK (autoTTL)",
            ["fake:blob=quic_vk:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all:out_range=-n2"]),
        new(PoolQuic, "quic_4pda_autottl", "r", "Подделка QUIC 4pda (autoTTL)",
            ["fake:blob=quic_4pda:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all:out_range=-n2"]),
        new(PoolQuic, "quic_google_rep6", "s", "Подделка QUIC Google ×6",
            ["fake:blob=quic_google:repeats=6:payload=all:out_range=-n2"]),
        new(PoolQuic, "quic_5ka_autottl", "s", "Подделка QUIC 5ka.ru (autoTTL)",
            ["fake:blob=quic_5ka:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all:out_range=-n2"]),
        new(PoolQuic, "quic_google_udplen", "s", "Подделка QUIC Google + удлинение UDP",
            [
                "fake:blob=quic_google:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all:out_range=-n3",
                "udplen:increment=4",
            ]),
        new(PoolQuic, "quic_zero_autottl", "s", "Нулевая подделка UDP (autoTTL)",
            ["fake:blob=hex_zeros16:ip_autottl=0,3-20:ip6_autottl=0,3-20:repeats=4:payload=all:out_range=-n2"]),
        new(PoolQuic, "quic_google_rep12", "k", "Усиленная подделка QUIC Google ×12",
            ["fake:blob=quic_google:ip_autottl=2,3-20:ip6_autottl=2,3-20:repeats=12:payload=all:out_range=-n3"]),
        new(PoolQuic, "quic_fake_ipfrag", "k", "Подделка QUIC + IP-фрагментация",
            [
                "fake:blob=quic1:repeats=3:payload=all:out_range=-n3",
                "send:ipfrag:ipfrag_pos_udp=8",
                "drop",
            ]),
        new(PoolQuic, "drop", "e", "Сброс QUIC (переход браузера на TCP)",
            ["drop"]),

        // ==================== Discord Voice (L7 discord) ====================
        // Замер 02.01.2027: ACTIVE_DISCORD_UDP и QUIC Google идут первыми в эшелоне r;
        // stun2/stun.bin понижены, т. к. несут заголовок STUN (0x2112A442) и ломают WebRTC STUN.
        new(PoolDiscord, "pass", "r", "Без обхода (pass)",
            ["pass"]),
        new(PoolDiscord, "discord_active_autottl", "r", "Подделка ACTIVE_DISCORD_UDP (autoTTL)",
            ["fake:blob=active_discord:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:out_range=-n8"]),
        new(PoolDiscord, "discord_quic_google", "r", "Подделка QUIC Google ×6",
            ["fake:blob=quic_google:repeats=6:out_range=-d3"]),
        new(PoolDiscord, "discord_quic_vk", "s", "Подделка QUIC VK (autoTTL)",
            ["fake:blob=quic_vk:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:out_range=-n8"]),
        new(PoolDiscord, "discord_quic_5ka", "s", "Подделка QUIC 5ka.ru (autoTTL)",
            ["fake:blob=quic_5ka:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:out_range=-n8"]),
        new(PoolDiscord, "discord_stun2_autottl", "s", "Подделка stun2 (autoTTL)",
            ["fake:blob=stun2:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:out_range=-n8"]),
        new(PoolDiscord, "discord_stun_pat_autottl", "k", "Подделка stun.bin (autoTTL)",
            ["fake:blob=stun_pat:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:out_range=-n8"]),
        new(PoolDiscord, "discord_zero_udp", "k", "Подделка нулями UDP ×6",
            ["fake:blob=hex_zeros16:repeats=6:out_range=-d10"]),

        // ==================== WireGuard (UDP 51820, опционально; sing-box и WARP защищены выше) ====================
        new(PoolWireguard, "pass", "r", "Без обхода (pass)",
            ["pass"]),
        new(PoolWireguard, "wg_quic_google_autottl", "r", "Подделка QUIC Google (autoTTL)",
            ["fake:blob=quic_google:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all:out_range=-n2"]),
        new(PoolWireguard, "wg_zero_udp", "s", "Подделка нулями UDP",
            ["fake:blob=hex_zeros16:repeats=6:payload=all:out_range=-n4"]),
        new(PoolWireguard, "wg_udplen_inc4", "s", "Удлинение пакетов WireGuard (+4 Б)",
            ["udplen:increment=4"]),

        // ==================== STUN / WebRTC ====================
        // Замер 02.01.2027 (5 STUN-серверов, A/B/A): ACTIVE_DISCORD_UDP прошёл 15/15 (включая
        // Cloudflare, Azure, AWS и Hetzner), QUIC Google — 9/15 (Cloudflare/Azure/AWS 3/3),
        // а stun2/stun.bin активно ломали рабочий STUN (0/6..0/12) и убраны в запасной эшелон k.
        new(PoolStun, "pass", "r", "Без обхода (pass)",
            ["pass"]),
        new(PoolStun, "stun_active_discord", "r", "Подделка ACTIVE_DISCORD_UDP",
            ["fake:blob=active_discord:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:out_range=-n8"]),
        new(PoolStun, "stun_quic_google", "r", "Подделка QUIC Google",
            ["fake:blob=quic_google:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:out_range=-n8"]),
        new(PoolStun, "stun_zero_udp", "s", "Подделка нулями UDP",
            ["fake:blob=hex_zeros16:repeats=6:out_range=-n8"]),
        new(PoolStun, "stun_stun2_autottl", "k", "Подделка stun2 (autoTTL)",
            ["fake:blob=stun2:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:out_range=-n8"]),
        new(PoolStun, "stun_pat_autottl", "k", "Подделка stun.bin (autoTTL)",
            ["fake:blob=stun_pat:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:out_range=-n8"]),

        // ==================== MTProto / Telegram (TCP 443, 5222) ====================
        new(PoolMtproto, "pass", "r", "Без обхода (pass)",
            ["pass"]),
        new(PoolMtproto, "mtproto_multidisorder", "r", "Разрез начала MTProto",
            ["multidisorder:pos=1,2"]),
        new(PoolMtproto, "mtproto_multisplit", "r", "Сплит начала MTProto",
            ["multisplit:pos=1,2"]),
        new(PoolMtproto, "mtproto_fake_autottl", "s", "Подделка TLS Google + разрез",
            [
                "fake:blob=tls_google:ip_autottl=-1,3-20:ip6_autottl=-1,3-20:repeats=6:tcp_ack=-66000",
                "multidisorder:pos=1",
            ]),
        new(PoolMtproto, "mtproto_fake_ts", "s", "Подделка TLS Google со сдвигом времени",
            ["fake:blob=tls_google:tcp_ts=-600000:repeats=6", "multisplit:pos=1"]),
        new(PoolMtproto, "mtproto_syndata", "k", "SYN-данные + разрез",
            ["send:repeats=2", "syndata:blob=stun_pat", "multidisorder:pos=1"]),

        // ==================== Unknown / Игровой UDP (опционально) ====================
        new(PoolUnknown, "pass", "r", "Без обхода (pass)",
            ["pass"]),
        new(PoolUnknown, "game_active_udp_autottl", "r", "Игровая подделка ACTIVE_GAME_UDP (autoTTL)",
            ["fake:blob=active_game:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=8:payload=all:out_range=-n4"]),
        new(PoolUnknown, "game_stun2_autottl", "r", "Игровая подделка stun2 (autoTTL)",
            ["fake:blob=stun2:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all:out_range=-n4"]),
        new(PoolUnknown, "game_quic_google_autottl", "r", "Игровая подделка QUIC Google (autoTTL)",
            ["fake:blob=quic_google:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=8:payload=all:out_range=-n4"]),
        new(PoolUnknown, "game_quic_4pda_autottl", "s", "Игровая подделка QUIC 4pda (autoTTL)",
            ["fake:blob=quic_4pda:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=8:payload=all:out_range=-n4"]),
        new(PoolUnknown, "game_quic_vk_ttl5", "s", "Мягкая подделка QUIC VK (TTL 5, 1 повтор)",
            ["fake:blob=quic_vk:ip_ttl=5:ip6_ttl=5:repeats=1:payload=all:out_range=-n2"]),
        new(PoolUnknown, "game_udplen_inc2", "s", "Удлинение пакетов UDP (+2 Б)",
            ["udplen:increment=2:min=64"]),
        new(PoolUnknown, "game_zero_udp", "k", "Подделка нулями UDP",
            ["fake:blob=hex_zeros16:repeats=6:payload=all:out_range=-n4"]),

        // ==================== Прочие порты TCP (444-65535, опционально) ====================
        new(PoolTcpOther, "pass", "r", "Без обхода (pass)",
            ["pass"]),
        new(PoolTcpOther, "tcp_other_multisplit", "r", "Сплит по 1 байту",
            ["multisplit:pos=1"]),
        new(PoolTcpOther, "tcp_other_multidisorder", "r", "Разрез по 1 байту",
            ["multidisorder:pos=1"]),
        new(PoolTcpOther, "tcp_other_seqovl1", "s", "Сплит с наложением",
            ["multisplit:pos=2:seqovl=1"]),
        new(PoolTcpOther, "tcp_other_fake_badseq", "s", "Подделка badseq",
            ["fake:blob=fake_default_tls:repeats=6:tcp_ack=-66000:tcp_ts_up"]),
        new(PoolTcpOther, "tcp_other_fake_autottl", "s", "Подделка autoTTL",
            ["fake:blob=fake_default_tls:repeats=6:ip_autottl=-1,3-20:ip6_autottl=-1,3-20"]),
        new(PoolTcpOther, "tcp_other_syndata", "k", "SYN-данные",
            ["send:repeats=2", "syndata"]),

        // ==================== DNS (UDP 53 — только без DNS-движка sing-box) ====================
        // В пуле dns «dns_forged_drop» всегда привязывается к --payload=dns_response в OrchestraCommandLine:
        // движок отбрасывает только поддельные входящие ответы NXDOMAIN, не трогая исходящие dns_query.
        new(PoolDns, "pass", "r", "Без обхода (pass)",
            ["pass"]),
        new(PoolDns, "dns_forged_drop", "k", "Отбрасывать поддельные ответы DNS",
            ["drop:payload=all"]),
    ];

    private static readonly Dictionary<string, IReadOnlyList<OrchestraStrategy>> ByPoolMap =
        All.GroupBy(s => s.Pool, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<OrchestraStrategy>)g.ToList(), StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<(string Pool, string Id), OrchestraStrategy> ByPoolAndId =
        All.ToDictionary(s => (s.Pool.ToLowerInvariant(), s.Id.ToLowerInvariant()));

    private static readonly Dictionary<string, OrchestraPoolInfo> PoolInfoMap =
        Pools.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>Стратегии пула с фильтрацией опциональных Lua-модулей и образцов по корню Zapret.</summary>
    public static IReadOnlyList<OrchestraStrategy> ForPool(string pool, string? zapretRoot = null)
    {
        if (!ByPoolMap.TryGetValue(pool, out var list))
            return [];

        if (string.IsNullOrWhiteSpace(zapretRoot))
            return list;

        return list.Where(s =>
                (string.IsNullOrWhiteSpace(s.OptionalLuaModule)
                    || File.Exists(Path.Combine(zapretRoot, "lua", s.OptionalLuaModule)))
                && (string.IsNullOrWhiteSpace(s.OptionalBlobFile)
                    || File.Exists(Path.Combine(zapretRoot, s.OptionalBlobFile.Replace('/', Path.DirectorySeparatorChar)))))
            .ToList();
    }

    /// <summary>Находит стратегию по пулу и идентификатору.</summary>
    public static OrchestraStrategy? Find(string pool, string strategyId) =>
        !string.IsNullOrWhiteSpace(pool) && !string.IsNullOrWhiteSpace(strategyId)
            && ByPoolAndId.TryGetValue((pool.Trim().ToLowerInvariant(), strategyId.Trim().ToLowerInvariant()), out var found)
                ? found
                : null;

    /// <summary>Человекопонятное название стратегии (или исходный ID, если стратегия неизвестна).</summary>
    public static string StrategyTitle(string? pool, string? strategyId)
    {
        if (string.IsNullOrWhiteSpace(strategyId))
            return "—";

        var id = strategyId.Trim();
        if (!string.IsNullOrWhiteSpace(pool) && Find(pool, id) is { } found)
            return found.Title;

        if (id.Equals("pass", StringComparison.OrdinalIgnoreCase))
            return "Без обхода (pass)";

        if (id.Equals("drop", StringComparison.OrdinalIgnoreCase))
            return "Сброс (drop)";

        return id;
    }

    /// <summary>Читаемое название пула.</summary>
    public static string PoolTitle(string? pool) =>
        !string.IsNullOrWhiteSpace(pool) && PoolInfoMap.TryGetValue(pool.Trim(), out var info)
            ? info.Title
            : pool ?? string.Empty;

    /// <summary>Короткое название пула для таблицы.</summary>
    public static string PoolShortTitle(string? pool) =>
        !string.IsNullOrWhiteSpace(pool) && PoolInfoMap.TryGetValue(pool.Trim(), out var info)
            ? info.ShortTitle
            : pool ?? string.Empty;
}

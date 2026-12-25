namespace NetZapret.ModApi;

/// <summary>
/// Результат выполнения команды управления или настройки через <see cref="IModAutomation"/>.
/// </summary>
/// <param name="Ok">Успешно ли выполнена операция.</param>
/// <param name="Message">Человекочитаемое описание итога или ошибки.</param>
/// <param name="NeedsRestart">Требуется ли перезапуск движков, чтобы правка вступила в силу.</param>
/// <param name="SnapshotId">Идентификатор снимка для отката, если был создан.</param>
public sealed record ModActionResult(
    bool Ok,
    string Message,
    bool NeedsRestart = false,
    string? SnapshotId = null);

/// <summary>Состояние одной фоновой службы супервизора.</summary>
public sealed record ModServiceStateInfo(
    string Name,
    string Status,
    int? ProcessId,
    int RestartCount,
    double? CpuCores,
    long? MemoryBytes,
    string? Detail);

/// <summary>Сводка текущего состояния NetZapret и его движков.</summary>
public sealed record ModStatusSnapshot
{
    /// <summary>Версия NetZapret.</summary>
    public required string Version { get; init; }

    /// <summary>Режим работы (строка: Selective, ProxyAll, ProxyStrict, DesyncOnly, Bypass).</summary>
    public required string Mode { get; init; }

    /// <summary>Человекочитаемое описание активных движков.</summary>
    public required string EnginesDescription { get; init; }

    /// <summary>Включён ли десинк (winws2).</summary>
    public required bool DesyncEnabled { get; init; }

    /// <summary>Включён ли туннель (sing-box).</summary>
    public required bool TunnelEnabled { get; init; }

    /// <summary>Игнорируются ли исключения («всё через VPN»).</summary>
    public required bool IgnoreExclusions { get; init; }

    /// <summary>Выбранный пресет winws2.</summary>
    public string? PresetName { get; init; }

    /// <summary>Включён ли Game Filter.</summary>
    public bool GameFilter { get; init; }

    /// <summary>Ширина перехвата десинка (Preset, Sites, All).</summary>
    public required string CaptureWidth { get; init; }

    /// <summary>Жив ли фоновый супервизор.</summary>
    public bool SupervisorAlive { get; init; }

    /// <summary>Поднимаются ли движки прямо сейчас.</summary>
    public bool EnginesStarting { get; init; }

    /// <summary>Режим DNS (Auto, Direct, Tunnel).</summary>
    public required string DnsVia { get; init; }

    /// <summary>Режим маршрутизации DNS (Split, Tunnel, Direct).</summary>
    public string DnsMode { get; init; } = "Split";

    /// <summary>Основной резолвер DoH.</summary>
    public required string DnsServer { get; init; }

    /// <summary>Действующий адрес прямого DNS для Split-DNS.</summary>
    public string? DirectDnsServer { get; init; }

    /// <summary>Действующий адрес туннельного DNS для Split-DNS.</summary>
    public string? TunnelDnsServer { get; init; }

    /// <summary>Путь DNS для категории desync в Split-DNS (Direct, Tunnel).</summary>
    public string DesyncDnsVia { get; init; } = "Direct";

    /// <summary>Включён ли DNS-движок NetZapret в режиме «Десинк».</summary>
    public bool DnsEngineInDesync { get; init; }

    /// <summary>Активен ли шифрованный DNS через dnscrypt-proxy.</summary>
    public string? DnsCrypt { get; init; }

    /// <summary>Включён ли DNS роутера.</summary>
    public bool UseRouterDns { get; init; }

    /// <summary>Включена ли защита от утечки DNS (WFP порт 53).</summary>
    public bool DnsLeakGuard { get; init; }

    /// <summary>Действует ли защита от утечки DNS (WFP порт 53) прямо сейчас.</summary>
    public bool DnsLeakGuardActive { get; init; }

    /// <summary>Включён ли авто-десинк SNI для прямого зарубежного DoH.</summary>
    public bool AutoDesyncDirectDoh { get; init; } = true;

    /// <summary>Разрешён ли откат на открытый TCP:53 при отказе DoH.</summary>
    public bool AllowPlaintextTcpFallback { get; init; }

    /// <summary>Отправлять ли локальные зоны (.lan/.local) через роутер.</summary>
    public bool UseRouterForLocalZones { get; init; } = true;

    /// <summary>Игнорируются ли персональные настройки <c>dns:</c> в правилах маршрутов.</summary>
    public bool IgnoreRouteDns { get; init; }

    /// <summary>Компактная сводка активного DNS (как на «Главной»).</summary>
    public string? DnsSummary { get; init; }

    /// <summary>Режим DNS сетевых адаптеров Windows (Keep, Automatic, Resolver).</summary>
    public string AdapterDns { get; init; } = "Keep";

    /// <summary>Закреплённый вручную сервер VPN (или <c>null</c> для автоподбора).</summary>
    public string? PreferredServer { get; init; }

    /// <summary>Активный сейчас выход туннеля по данным супервизора/Clash API.</summary>
    public string? ActiveExit { get; init; }

    /// <summary>Включён ли WARP вместо подписок.</summary>
    public bool WarpEnabled { get; init; }

    /// <summary>Включён ли Kill Switch (режим «Туннель»).</summary>
    public bool KillSwitch { get; init; }

    /// <summary>Включены ли пулы Selective Routing.</summary>
    public bool SelectiveRouting { get; init; }

    /// <summary>Включён ли локальный прокси (HTTP/SOCKS5).</summary>
    public bool LocalProxyOn { get; init; }

    /// <summary>Включён ли прокси Telegram.</summary>
    public bool TelegramProxy { get; init; }

    /// <summary>Включена ли оптимизация командной строки <c>winws2</c>.</summary>
    public bool OptimizeWinws { get; init; } = true;

    /// <summary>Активна ли надстройка автонастройки Discord поверх пресета.</summary>
    public bool DiscordTuneActive { get; init; }

    /// <summary>Включён ли десинк для TCP-серверов VPN.</summary>
    public bool TunnelServerDesync { get; init; }

    /// <summary>Рецепт десинка для серверов VPN (или <c>null</c> для рецепта по умолчанию).</summary>
    public string? TunnelServerDesyncRecipe { get; init; }

    /// <summary>Стек TUN-адаптера <c>sing-box</c> (<c>Gvisor</c>, <c>Mixed</c>, <c>System</c>).</summary>
    public string TunStack { get; init; } = "Gvisor";

    /// <summary>Режим IPv6 внутри туннеля (<c>Auto</c>, <c>On</c>, <c>Off</c>).</summary>
    public string TunnelIpv6 { get; init; } = "Auto";

    /// <summary>Выдавать ли FakeIP в режиме полного «Туннеля».</summary>
    public bool FakeIpInFullTunnel { get; init; } = true;

    /// <summary>Активный резолвер DNS от мода (<c>modId:resolverId</c>), если выбран.</summary>
    public string? ModDns { get; init; }

    /// <summary>Службы супервизора и их текущее состояние.</summary>
    public IReadOnlyList<ModServiceStateInfo> Services { get; init; } = [];
}

/// <summary>Настройка автонастройки Discord поверх пресета (<c>DiscordTune</c>).</summary>
public sealed record ModDiscordTuneInfo
{
    /// <summary>Активна ли надстройка поверх пресета.</summary>
    public bool Active { get; init; }

    /// <summary>Рецепт каталога для основного Discord (сайт, API, шлюз).</summary>
    public string? MainRecipeId { get; init; }

    /// <summary>Рецепт каталога для обновлений (<c>updates.discord.com</c>).</summary>
    public string? UpdatesRecipeId { get; init; }

    /// <summary>Применяется ли рецепт обновлений также к <c>stable.dl2.discordapp.net</c>.</summary>
    public bool UpdatesIncludeDownload { get; init; }

    /// <summary>Рецепт каталога для картинок и вложений.</summary>
    public string? ImagesRecipeId { get; init; }

    /// <summary>Применяется ли рецепт картинок также к <c>cdn.discordapp.com</c>.</summary>
    public bool ImagesIncludeCdn { get; init; }

    /// <summary>Рецепт каталога для управляющего канала голоса (<c>*.discord.media</c>).</summary>
    public string? VoiceControlRecipeId { get; init; }

    /// <summary>Обращение с QUIC (UDP 443) к Discord (<c>Keep</c>, <c>EnsureFake</c>, <c>Drop</c>).</summary>
    public string QuicMode { get; init; } = "Keep";

    /// <summary>Поведение секции <c>discord.com (IP fallback)</c> (<c>Keep</c>, <c>ExcludeDiscordCloudflare</c>).</summary>
    public string IpFallback { get; init; } = "Keep";

    /// <summary>Включена ли UDP-секция <c>Discord voice (IP fallback)</c> поверх пресета.</summary>
    public bool VoiceIpFallback { get; init; }

    /// <summary>Подделка (файл или blob) для голосовых UDP-секций.</summary>
    public string? VoiceFakeBlob { get; init; }

    /// <summary>Итог замера одной строкой.</summary>
    public string? Summary { get; init; }

    /// <summary>Идентификаторы пинов сервиса, записанных автонастройкой Discord.</summary>
    public IReadOnlyList<string> AppliedServicePins { get; init; } = [];
}

/// <summary>Именованный профиль DNS из <c>AppSettings.DnsProfiles</c>.</summary>
public sealed record ModDnsProfileInfo(
    string Id,
    string Name,
    string Server,
    string Type,
    string? ServerName,
    string? Path,
    int? Port,
    bool ViaTunnel);

/// <summary>Пользовательский DNS-резолвер, зарегистрированный активным модом (<c>CustomDnsResolvers</c>).</summary>
public sealed record ModModDnsResolverInfo(
    string Id,
    string ModId,
    string Name,
    string Protocol,
    string Endpoint,
    bool IsLoopback,
    string? Note);

/// <summary>Подмена одного фейка в секции пресета.</summary>
public sealed record ModFakeSwapInfo(string Preset, string Section, int Slot, string Blob);

/// <summary>Настройка автонастройки YouTube поверх пресета.</summary>
public sealed record ModYoutubeTuneInfo(
    bool Nodes,
    bool Doubled,
    int FarMs,
    bool DropQuic,
    string? Summary)
{
    /// <summary>Усиление QUIC к YouTube (<c>quic_upgrade</c>).</summary>
    public bool QuicUpgrade { get; init; }
}

/// <summary>Пул серверов Selective Routing.</summary>
public sealed record ModServerPoolInfo(
    string Id,
    string Name,
    IReadOnlyList<string> Servers,
    string? Preferred);

/// <summary>
/// Безопасный снимок всех настроек NetZapret (без ссылок подписок и секретов).
/// </summary>
public sealed record ModSettingsSnapshot
{
    /// <summary>Режим работы (Selective, ProxyAll, ProxyStrict, DesyncOnly, Bypass).</summary>
    public required string Mode { get; init; }

    /// <summary>Включён ли десинк.</summary>
    public bool DesyncEnabled { get; init; }

    /// <summary>Включён ли туннель.</summary>
    public bool TunnelEnabled { get; init; }

    /// <summary>Игнорируются ли исключения.</summary>
    public bool IgnoreExclusions { get; init; }

    /// <summary>Выбранный пресет winws2.</summary>
    public string? PresetName { get; init; }

    /// <summary>Включён ли Game Filter поверх пресета.</summary>
    public bool GameFilter { get; init; }

    /// <summary>Ширина перехвата (Preset, Sites, All).</summary>
    public required string CaptureWidth { get; init; }

    /// <summary>Выбранные замены подделок секций пресета.</summary>
    public IReadOnlyList<ModFakeSwapInfo> FakeSwaps { get; init; } = [];

    /// <summary>Надстройка автонастройки YouTube (или <c>null</c>).</summary>
    public ModYoutubeTuneInfo? YoutubeTune { get; init; }

    /// <summary>Путь DNS (Auto, Direct, Tunnel).</summary>
    public required string DnsVia { get; init; }

    /// <summary>Режим маршрутизации DNS (Split, Tunnel, Direct).</summary>
    public string DnsMode { get; init; } = "Split";

    /// <summary>Включён ли DNS-движок NetZapret в режиме «Десинк».</summary>
    public bool DnsEngineInDesync { get; init; }

    /// <summary>Действует ли защита от утечки DNS (WFP порт 53) прямо сейчас.</summary>
    public bool DnsLeakGuardActive { get; init; }

    /// <summary>Основной DoH-сервер.</summary>
    public required string DnsServer { get; init; }

    /// <summary>Прямой DNS для Split-DNS (если задан отдельно).</summary>
    public string? DirectDnsServer { get; init; }

    /// <summary>Туннельный DNS для Split-DNS (если задан отдельно).</summary>
    public string? TunnelDnsServer { get; init; }

    /// <summary>Путь DNS для категории desync в Split-DNS (Direct, Tunnel).</summary>
    public string DesyncDnsVia { get; init; } = "Direct";

    /// <summary>Разрешён ли откат на открытый TCP:53 при отказе DoH.</summary>
    public bool AllowPlaintextTcpFallback { get; init; }

    /// <summary>Включён ли авто-десинк SNI для прямого зарубежного DoH.</summary>
    public bool AutoDesyncDirectDoh { get; init; } = true;

    /// <summary>Отправлять ли локальные зоны (.lan/.local) через роутер.</summary>
    public bool UseRouterForLocalZones { get; init; } = true;

    /// <summary>Игнорировать персональные настройки <c>dns:</c> в правилах маршрутов.</summary>
    public bool IgnoreRouteDns { get; init; }

    /// <summary>Запасной DoH-сервер.</summary>
    public string? SpareDnsServer { get; init; }

    /// <summary>Автовыбор самого быстрого DNS.</summary>
    public bool DnsAuto { get; init; }

    /// <summary>Режим dnscrypt-proxy (или <c>null</c>).</summary>
    public string? DnsCrypt { get; init; }

    /// <summary>Использовать DNS роутера.</summary>
    public bool UseRouterDns { get; init; }

    /// <summary>Адрес DNS роутера.</summary>
    public required string RouterDnsAddress { get; init; }

    /// <summary>Защита от утечки DNS (WFP порт 53).</summary>
    public bool DnsLeakGuard { get; init; }

    /// <summary>Что программа делает с DNS адаптеров Windows (Keep, Automatic, Resolver).</summary>
    public string AdapterDns { get; init; } = "Keep";

    /// <summary>Автозамена мёртвых пинов раз в 6 часов.</summary>
    public bool AutoRepin { get; init; }

    /// <summary>Закреплённый вручную сервер VPN.</summary>
    public string? PreferredServer { get; init; }

    /// <summary>Режим Cloudflare WARP.</summary>
    public bool WarpEnabled { get; init; }

    /// <summary>Обход напрямую при падении всех серверов туннеля.</summary>
    public bool BypassWhenTunnelDead { get; init; }

    /// <summary>Жёсткий Kill Switch (в режиме «Туннель»).</summary>
    public bool KillSwitch { get; init; }

    /// <summary>Исключать российские выходы из автоподбора.</summary>
    public bool ForeignExitsOnly { get; init; }

    /// <summary>Предпочитать стабильные серверы мигающим.</summary>
    public bool StableFirst { get; init; }

    /// <summary>Прятать VPN от российских приложений.</summary>
    public bool HideVpnFromRussianApps { get; init; }

    /// <summary>Подменять замолчавший ручной сервер из автоподбора.</summary>
    public bool ReplaceSilentServer { get; init; }

    /// <summary>Фрагментация TLS-рукопожатия до сервера VPN.</summary>
    public required string TlsFragment { get; init; }

    /// <summary>Принудительный постквантовый REALITY (X25519MLKEM768).</summary>
    public bool RealityMlkem { get; init; }

    /// <summary>Автовыбор постквантового REALITY по каждому серверу.</summary>
    public bool RealityMlkemAuto { get; init; }

    /// <summary>Сохранять таблицу fakeip между перезапусками.</summary>
    public bool FakeIpMemory { get; init; }

    /// <summary>Включён ли Selective Routing (пулы серверов).</summary>
    public bool SelectiveRouting { get; init; }

    /// <summary>Уводить маршруты мёртвого пула в пул по умолчанию.</summary>
    public bool DeadPoolToDefault { get; init; }

    /// <summary>Настроенные пулы серверов.</summary>
    public IReadOnlyList<ModServerPoolInfo> Pools { get; init; } = [];

    /// <summary>Серверы, исключённые из автоподбора.</summary>
    public IReadOnlyList<string> AutoPickExcluded { get; init; } = [];

    /// <summary>Включён ли локальный прокси HTTP/SOCKS5.</summary>
    public bool LocalProxyOn { get; init; }

    /// <summary>Порт локального прокси.</summary>
    public int LocalProxyPort { get; init; }

    /// <summary>Слушать локальный прокси на 0.0.0.0 (LAN).</summary>
    public bool LocalProxyLan { get; init; }

    /// <summary>Пул серверов для локального прокси.</summary>
    public string? LocalProxyPool { get; init; }

    /// <summary>В «Гибриде» вести через VPN только локальный прокси.</summary>
    public bool HybridProxyOnly { get; init; }

    /// <summary>Включён ли прокси Telegram Desktop.</summary>
    public bool TelegramProxy { get; init; }

    /// <summary>Порт прокси Telegram.</summary>
    public int TelegramProxyPort { get; init; }

    /// <summary>Держать прокси Telegram включённым без движков.</summary>
    public bool TelegramProxyAlways { get; init; }

    /// <summary>Автонастройка прокси Telegram перед запуском.</summary>
    public bool TelegramProxyAuto { get; init; }

    /// <summary>Прямые адреса DC2/DC4 для прокси Telegram.</summary>
    public bool TelegramProxyDirect { get; init; }

    /// <summary>Прямые адреса DC1/DC3/DC5 для прокси Telegram.</summary>
    public bool TelegramProxyDirectOther { get; init; }

    /// <summary>Вход SOCKS5 для прокси Telegram.</summary>
    public bool TelegramProxySocks { get; init; }

    /// <summary>Порт SOCKS5 для прокси Telegram.</summary>
    public int TelegramProxySocksPort { get; init; }

    /// <summary>Свои воркеры Cloudflare для прокси Telegram.</summary>
    public string? TelegramProxyWorkerDomains { get; init; }

    /// <summary>Автопополнение адресов голоса Discord.</summary>
    public bool LearnDiscordVoice { get; init; }

    /// <summary>Автопополнение игровых серверов Roblox.</summary>
    public bool LearnRobloxServers { get; init; }

    /// <summary>Автопополнение серверов ARC Raiders.</summary>
    public bool LearnArcRaidersServers { get; init; }

    /// <summary>Ведутся ли журналы движков.</summary>
    public bool LogsEnabled { get; init; }

    /// <summary>Программы, чей трафик в <c>sing-box</c> идёт напрямую мимо VPN (<c>process_name → direct</c>).</summary>
    public IReadOnlyList<string> TunnelBypassPrograms { get; init; } = [];

    /// <summary>Показана ли карточка Cloudflare WARP на вкладке VPN.</summary>
    public bool WarpCard { get; init; } = true;

    /// <summary>Показана ли карточка локального прокси на вкладке VPN.</summary>
    public bool LocalProxyCard { get; init; }

    /// <summary>Проверять ли реальный проход трафика через туннель (а не только открытость порта).</summary>
    public bool VerifyTraffic { get; init; }

    /// <summary>Интервал проверки подключённого сервера сторожем, секунды (0 — не проверять).</summary>
    public int ExitCheckSeconds { get; init; } = 30;

    /// <summary>Интервал общего замера серверов автоподбора, минуты.</summary>
    public int FullCheckMinutes { get; init; } = 5;

    /// <summary>Сколько серверов с одного входа (адрес:порт) берёт автоподбор (0 — все).</summary>
    public int AutoPickPerEntry { get; init; } = 2;

    /// <summary>Адрес URL для проверки серверов (<c>PingUrl</c>, по умолчанию Cloudflare).</summary>
    public string PingUrl { get; init; } = "http://cp.cloudflare.com/generate_204";

    /// <summary>Сколько секунд замер ждёт ответа сервера.</summary>
    public int PingTimeoutSeconds { get; init; } = 5;

    /// <summary>Замерять ли все серверы автоматически при запуске программы.</summary>
    public bool MeasureOnStart { get; init; }

    /// <summary>Перечитывать ли подписку автоматически, когда не осталось живых серверов.</summary>
    public bool RefreshSubscriptionWhenNoLiveExits { get; init; }

    /// <summary>Забывать проверки серверов старше указанного числа дней (0 — не забывать).</summary>
    public int ServerMemoryDays { get; init; } = 7;

    /// <summary>Предлагать ли отправку собранного отчёта разработчику в окне.</summary>
    public bool OfferReportSend { get; init; } = true;

    /// <summary>Включена ли оптимизация командной строки <c>winws2</c>.</summary>
    public bool OptimizeWinws { get; init; } = true;

    /// <summary>Надстройка автонастройки Discord (или <c>null</c>).</summary>
    public ModDiscordTuneInfo? DiscordTune { get; init; }

    /// <summary>Десинк для TCP-серверов VPN (<c>TunnelServerDesync</c>).</summary>
    public bool TunnelServerDesync { get; init; }

    /// <summary>Идентификатор рецепта десинка для серверов VPN (<c>null</c> — по умолчанию <c>multidisorder</c>).</summary>
    public string? TunnelServerDesyncRecipe { get; init; }

    /// <summary>Стек TUN-адаптера <c>sing-box</c> (<c>Gvisor</c>, <c>Mixed</c>, <c>System</c>).</summary>
    public string TunStack { get; init; } = "Gvisor";

    /// <summary>Режим IPv6 внутри туннеля (<c>Auto</c>, <c>On</c>, <c>Off</c>).</summary>
    public string TunnelIpv6 { get; init; } = "Auto";

    /// <summary>Выдавать ли FakeIP в режиме полного «Туннеля».</summary>
    public bool FakeIpInFullTunnel { get; init; } = true;

    /// <summary>Показана ли карточка Kill Switch на вкладке VPN.</summary>
    public bool KillSwitchCard { get; init; }

    /// <summary>Принимает ли прокси Telegram подключения из локальной сети (LAN).</summary>
    public bool TelegramProxyLan { get; init; }

    /// <summary>Таймаут подключения к домену Cloudflare в прокси Telegram, секунды.</summary>
    public int TelegramProxyCfTimeout { get; init; } = 10;

    /// <summary>Режим TLS для ступеней Cloudflare в прокси Telegram (<c>Tls</c>, <c>HttpFallback</c>, <c>NoTls</c>).</summary>
    public string TelegramProxyCfTls { get; init; } = "Tls";

    /// <summary>Выбранный DNS-резолвер от активного мода (<c>modId:resolverId</c>), либо <c>null</c>.</summary>
    public string? ModDns { get; init; }

    /// <summary>Именованные профили DNS из <c>AppSettings.DnsProfiles</c>.</summary>
    public IReadOnlyList<ModDnsProfileInfo> DnsProfiles { get; init; } = [];
}

/// <summary>
/// Частичное обновление настроек NetZapret (любое <c>null</c>-поле не изменяется).
/// </summary>
public sealed record ModSettingsPatch
{
    /// <summary>Режим работы (Selective, ProxyAll, ProxyStrict, DesyncOnly, Bypass).</summary>
    public string? Mode { get; init; }

    /// <summary>Включить/выключить десинк.</summary>
    public bool? DesyncEnabled { get; init; }

    /// <summary>Включить/выключить туннель.</summary>
    public bool? TunnelEnabled { get; init; }

    /// <summary>Игнорировать исключения («всё через VPN»).</summary>
    public bool? IgnoreExclusions { get; init; }

    /// <summary>Имя пресета winws2.</summary>
    public string? PresetName { get; init; }

    /// <summary>Включить/выключить Game Filter.</summary>
    public bool? GameFilter { get; init; }

    /// <summary>Ширина перехвата (Preset, Sites, All).</summary>
    public string? CaptureWidth { get; init; }

    /// <summary>Установить подмену фейка для слота секции пресета.</summary>
    public ModFakeSwapInfo? SetFakeSwap { get; init; }

    /// <summary>Снять подмену фейка для указанной секции (и слота, если задан).</summary>
    public ModFakeSwapInfo? ClearFakeSwap { get; init; }

    /// <summary>Сбросить все подмены фейков.</summary>
    public bool? ClearAllFakeSwaps { get; init; }

    /// <summary>Включить/выключить рецепт узлов видео YouTube.</summary>
    public bool? YoutubeNodes { get; init; }

    /// <summary>Вдвое расширить малое окно YouTube.</summary>
    public bool? YoutubeDoubled { get; init; }

    /// <summary>Порог далёких узлов YouTube, мс.</summary>
    public int? YoutubeFarMs { get; init; }

    /// <summary>Выбрасывать QUIC к узлам видео YouTube.</summary>
    public bool? YoutubeDropQuic { get; init; }

    /// <summary>Усиление QUIC к YouTube (<c>quic_upgrade</c>).</summary>
    public bool? YoutubeQuicUpgrade { get; init; }

    /// <summary>Сбросить автонастройку YouTube целиком.</summary>
    public bool? ClearYoutubeTune { get; init; }

    /// <summary>Путь DNS (Auto, Direct, Tunnel).</summary>
    public string? DnsVia { get; init; }

    /// <summary>Режим маршрутизации DNS (Split, Tunnel, Direct).</summary>
    public string? DnsMode { get; init; }

    /// <summary>Включать ли DNS-движок NetZapret (TUN + DoH) в режиме «Десинк».</summary>
    public bool? DnsEngineInDesync { get; init; }

    /// <summary>Основной DoH-сервер (IP).</summary>
    public string? DnsServer { get; init; }

    /// <summary>Отдельный прямой DNS для Split-DNS (IP или пустая строка «как основной»).</summary>
    public string? DirectDnsServer { get; init; }

    /// <summary>Отдельный туннельный DNS для Split-DNS (IP или пустая строка «как основной»).</summary>
    public string? TunnelDnsServer { get; init; }

    /// <summary>Путь DNS для категории desync в Split-DNS (Direct, Tunnel).</summary>
    public string? DesyncDnsVia { get; init; }

    /// <summary>Разрешить откат на открытый TCP:53 (по умолчанию false).</summary>
    public bool? AllowPlaintextTcpFallback { get; init; }

    /// <summary>Авто-десинк SNI для прямого зарубежного DoH в winws2.</summary>
    public bool? AutoDesyncDirectDoh { get; init; }

    /// <summary>Отправлять локальные зоны (.lan/.local) через роутер.</summary>
    public bool? UseRouterForLocalZones { get; init; }

    /// <summary>Игнорировать персональные настройки <c>dns:</c> в правилах маршрутов.</summary>
    public bool? IgnoreRouteDns { get; init; }

    /// <summary>Запасной DoH-сервер (IP или пустая строка для авто).</summary>
    public string? SpareDnsServer { get; init; }

    /// <summary>Автовыбор самого быстрого DNS.</summary>
    public bool? DnsAuto { get; init; }

    /// <summary>Режим dnscrypt-proxy (ключ или пустая строка для выключения).</summary>
    public string? DnsCrypt { get; init; }

    /// <summary>Использовать DNS роутера.</summary>
    public bool? UseRouterDns { get; init; }

    /// <summary>Адрес DNS роутера.</summary>
    public string? RouterDnsAddress { get; init; }

    /// <summary>Защита от утечки DNS (WFP порт 53).</summary>
    public bool? DnsLeakGuard { get; init; }

    /// <summary>DNS адаптеров Windows через штатный AdapterDns.ApplyAsync (Keep, Automatic, Resolver).</summary>
    public string? AdapterDns { get; init; }

    /// <summary>Автозамена мёртвых пинов.</summary>
    public bool? AutoRepin { get; init; }

    /// <summary>Закрепить конкретный сервер VPN по тегу.</summary>
    public string? PreferredServer { get; init; }

    /// <summary>Снять закрепление сервера и вернуться к автоподбору.</summary>
    public bool? ClearPreferredServer { get; init; }

    /// <summary>Включить/выключить Cloudflare WARP.</summary>
    public bool? WarpEnabled { get; init; }

    /// <summary>Обход напрямую при падении туннеля.</summary>
    public bool? BypassWhenTunnelDead { get; init; }

    /// <summary>Включить/выключить Kill Switch.</summary>
    public bool? KillSwitch { get; init; }

    /// <summary>Держать автоподбор подальше от российских выходов.</summary>
    public bool? ForeignExitsOnly { get; init; }

    /// <summary>Стабильные серверы перед мигающими.</summary>
    public bool? StableFirst { get; init; }

    /// <summary>Прятать VPN от российских приложений.</summary>
    public bool? HideVpnFromRussianApps { get; init; }

    /// <summary>Подменять замолчавший ручной сервер.</summary>
    public bool? ReplaceSilentServer { get; init; }

    /// <summary>Фрагментация TLS до сервера (Off, Soft, Strict и т. д.).</summary>
    public string? TlsFragment { get; init; }

    /// <summary>Принудительный постквантовый REALITY.</summary>
    public bool? RealityMlkem { get; init; }

    /// <summary>Автовыбор постквантового REALITY.</summary>
    public bool? RealityMlkemAuto { get; init; }

    /// <summary>Память fakeip между перезапусками.</summary>
    public bool? FakeIpMemory { get; init; }

    /// <summary>Включить/выключить Selective Routing (пулы серверов).</summary>
    public bool? SelectiveRouting { get; init; }

    /// <summary>Уводить мёртвый пул в пул по умолчанию.</summary>
    public bool? DeadPoolToDefault { get; init; }

    /// <summary>Локальный прокси HTTP/SOCKS5.</summary>
    public bool? LocalProxyOn { get; init; }

    /// <summary>Порт локального прокси.</summary>
    public int? LocalProxyPort { get; init; }

    /// <summary>Слушать локальный прокси из LAN.</summary>
    public bool? LocalProxyLan { get; init; }

    /// <summary>Пул локального прокси (пустая строка — по умолчанию).</summary>
    public string? LocalProxyPool { get; init; }

    /// <summary>VPN только через локальный прокси в «Гибриде».</summary>
    public bool? HybridProxyOnly { get; init; }

    /// <summary>Прокси Telegram Desktop.</summary>
    public bool? TelegramProxy { get; init; }

    /// <summary>Порт прокси Telegram.</summary>
    public int? TelegramProxyPort { get; init; }

    /// <summary>Держать прокси Telegram без движков.</summary>
    public bool? TelegramProxyAlways { get; init; }

    /// <summary>Автонастройка прокси Telegram.</summary>
    public bool? TelegramProxyAuto { get; init; }

    /// <summary>Прямой путь к DC2/DC4 для прокси Telegram.</summary>
    public bool? TelegramProxyDirect { get; init; }

    /// <summary>Прямой путь к DC1/DC3/DC5 для прокси Telegram.</summary>
    public bool? TelegramProxyDirectOther { get; init; }

    /// <summary>Вход SOCKS5 прокси Telegram.</summary>
    public bool? TelegramProxySocks { get; init; }

    /// <summary>Порт SOCKS5 прокси Telegram.</summary>
    public int? TelegramProxySocksPort { get; init; }

    /// <summary>Домены своих воркеров Cloudflare для прокси Telegram.</summary>
    public string? TelegramProxyWorkerDomains { get; init; }

    /// <summary>Автопополнение адресов голоса Discord.</summary>
    public bool? LearnDiscordVoice { get; init; }

    /// <summary>Автопополнение игровых серверов Roblox.</summary>
    public bool? LearnRobloxServers { get; init; }

    /// <summary>Автопополнение серверов ARC Raiders.</summary>
    public bool? LearnArcRaidersServers { get; init; }

    /// <summary>Вести ли журналы движков.</summary>
    public bool? LogsEnabled { get; init; }

    /// <summary>Полностью заменить список программ мимо VPN (<c>TunnelBypassPrograms</c>, имена <c>*.exe</c>).</summary>
    public IReadOnlyList<string>? TunnelBypassPrograms { get; init; }

    /// <summary>Добавить программы (<c>*.exe</c>) в список «Программы мимо VPN».</summary>
    public IReadOnlyList<string>? AddTunnelBypassPrograms { get; init; }

    /// <summary>Убрать программы (<c>*.exe</c>) из списка «Программы мимо VPN».</summary>
    public IReadOnlyList<string>? RemoveTunnelBypassPrograms { get; init; }

    /// <summary>Показать/спрятать карточку Cloudflare WARP на вкладке VPN (при <c>false</c> также выключает WARP).</summary>
    public bool? WarpCard { get; init; }

    /// <summary>Показать/спрятать карточку локального прокси на вкладке VPN (при <c>false</c> также выключает прокси).</summary>
    public bool? LocalProxyCard { get; init; }

    /// <summary>Проверять ли реальный проход трафика через туннель.</summary>
    public bool? VerifyTraffic { get; init; }

    /// <summary>Интервал проверки подключённого сервера сторожем, секунды (0 — выкл., 5..600).</summary>
    public int? ExitCheckSeconds { get; init; }

    /// <summary>Интервал общего замера серверов автоподбора, минуты (1..1440).</summary>
    public int? FullCheckMinutes { get; init; }

    /// <summary>Сколько серверов с одного входа берёт автоподбор (0 — все, 1..20).</summary>
    public int? AutoPickPerEntry { get; init; }

    /// <summary>Адрес проверки серверов (<c>cloudflare</c>, <c>google</c>, пустая строка для сброса, либо URL <c>http(s)://…</c>).</summary>
    public string? PingUrl { get; init; }

    /// <summary>Сколько секунд замер ждёт ответа сервера (1..30).</summary>
    public int? PingTimeoutSeconds { get; init; }

    /// <summary>Замерять ли все серверы автоматически при запуске программы.</summary>
    public bool? MeasureOnStart { get; init; }

    /// <summary>Перечитывать ли подписку при отсутствии живых выходов.</summary>
    public bool? RefreshSubscriptionWhenNoLiveExits { get; init; }

    /// <summary>Забывать проверки серверов старше указанного числа дней (0 — не забывать, 1..365).</summary>
    public int? ServerMemoryDays { get; init; }

    /// <summary>Очистить всю память замеров серверов (<c>ServerMemory.ClearAll</c>).</summary>
    public bool? ClearServerMemory { get; init; }

    /// <summary>Предлагать ли отправку собранного отчёта разработчику в окне.</summary>
    public bool? OfferReportSend { get; init; }

    /// <summary>Включить/выключить оптимизацию командной строки <c>winws2</c>.</summary>
    public bool? OptimizeWinws { get; init; }

    /// <summary>Сбросить надстройку автонастройки Discord (<c>AppSettings.Discord = null</c>).</summary>
    public bool? ClearDiscordTune { get; init; }

    /// <summary>Включить/выключить десинк для TCP-серверов VPN.</summary>
    public bool? TunnelServerDesync { get; init; }

    /// <summary>Идентификатор рецепта десинка для серверов VPN (или пустая строка для <c>multidisorder</c>).</summary>
    public string? TunnelServerDesyncRecipe { get; init; }

    /// <summary>Стек TUN-адаптера <c>sing-box</c>: <c>Gvisor</c>, <c>Mixed</c>, <c>System</c>.</summary>
    public string? TunStack { get; init; }

    /// <summary>Режим IPv6 внутри туннеля: <c>Auto</c>, <c>On</c>, <c>Off</c>.</summary>
    public string? TunnelIpv6 { get; init; }

    /// <summary>Выдавать ли FakeIP в режиме полного «Туннеля».</summary>
    public bool? FakeIpInFullTunnel { get; init; }

    /// <summary>Показать/спрятать карточку Kill Switch на вкладке VPN (при <c>false</c> также выключает Kill Switch).</summary>
    public bool? KillSwitchCard { get; init; }

    /// <summary>Принимать ли прокси Telegram подключения из локальной сети (LAN).</summary>
    public bool? TelegramProxyLan { get; init; }

    /// <summary>Таймаут подключения к домену Cloudflare в прокси Telegram, секунды (2..30).</summary>
    public int? TelegramProxyCfTimeout { get; init; }

    /// <summary>Режим TLS для ступеней Cloudflare в прокси Telegram: <c>Tls</c>, <c>HttpFallback</c>, <c>NoTls</c>.</summary>
    public string? TelegramProxyCfTls { get; init; }

    /// <summary>Выбрать DNS-резолвер от активного мода (<c>modId:resolverId</c> или пустая строка для сброса).</summary>
    public string? ModDns { get; init; }
}

/// <summary>Сведения об одном пресете winws2.</summary>
public sealed record ModPresetInfo(
    string Name,
    bool IsActive,
    bool HasYoutubeVideoRecipe,
    bool FromMod);

/// <summary>Сведения о рецепте десинка из каталога.</summary>
public sealed record ModRecipeInfo(
    string Id,
    string Title,
    string What,
    string Note,
    bool UsesFakes,
    IReadOnlyList<string> Steps);

/// <summary>Слот подделки в секции пресета.</summary>
public sealed record ModFakeSlotInfo(
    string Section,
    int Slot,
    string Step,
    string DefaultBlob,
    string? DefaultBlobFile,
    string? CurrentSwapBlob,
    bool IsUdp,
    string Hints);

/// <summary>Доступный образец подделки (.bin или встроенный).</summary>
public sealed record ModFakeBlobInfo(
    string Id,
    string Title,
    string Kind,
    bool BuiltIn,
    string? Note);

/// <summary>Сводка слотов подделок пресета и доступных образцов.</summary>
public sealed record ModFakesCatalogInfo(
    string PresetName,
    IReadOnlyList<ModFakeSlotInfo> Slots,
    IReadOnlyList<ModFakeBlobInfo> Blobs,
    IReadOnlyList<ModFakeSwapInfo> ActiveSwaps);

/// <summary>Безопасное описание сервера VPN (без ключей, ссылок и учётных данных).</summary>
public sealed record ModServerInfo(
    string Tag,
    string Protocol,
    string? Country,
    string Source,
    int? LatencyMs,
    string HealthStatus,
    bool IsPreferred,
    bool IsActive,
    bool ExcludedFromAutoPick,
    IReadOnlyList<string> InPools);

/// <summary>Сведения о провайдере DNS.</summary>
public sealed record ModDnsProviderInfo(
    string Name,
    string Group,
    string? DoHAddress,
    string? TlsName,
    bool ForTunnel,
    string? Note)
{
    /// <summary>Является ли резолвер российским (исключается из авто-десинка прямого DoH).</summary>
    public bool IsRussian { get; init; }

    /// <summary>Путь DoH (например <c>/dns-query</c>), если поддерживается.</summary>
    public string? DohPath { get; init; }
}

/// <summary>Сведения о части сервиса из каталога маршрутов.</summary>
public sealed record ModServicePartInfo(
    string ServiceName,
    string PartName,
    string ListPath,
    bool ByAddress,
    string Mode,
    bool Off,
    bool Explicit,
    string DefaultMode,
    bool DefaultOff,
    string? Recipe,
    string? Server,
    string? Special,
    string? Pin,
    int EntryCount,
    string? Example,
    string? Note)
{
    /// <summary>Точечный DNS для части сервиса (<c>direct</c>, <c>tunnel</c>, <c>router</c>, <c>direct:&lt;ip&gt;</c>, <c>tunnel:&lt;ip&gt;</c> или ИД профиля).</summary>
    public string? Dns { get; init; }

    /// <summary>UDP-/игровой рецепт десинка для адресной части сервиса (<c>ipset</c>).</summary>
    public string? UdpRecipe { get; init; }
}

/// <summary>Запись из пользовательского файла правил (<c>rules.user.yaml</c>).</summary>
public sealed record ModUserRuleInfo(
    int Index,
    string Match,
    string Value,
    string Mode,
    bool Off,
    bool Enabled,
    string? Recipe,
    string? Server,
    string? Special,
    string? Pin,
    string? UdpRecipe = null,
    string? Dns = null)
{
    /// <summary>Конструктор совместимости с модами <c>apiVersion: 1</c> (до добавления <c>UdpRecipe</c> и <c>Dns</c>).</summary>
    public ModUserRuleInfo(
        int Index,
        string Match,
        string Value,
        string Mode,
        bool Off,
        bool Enabled,
        string? Recipe,
        string? Server,
        string? Special,
        string? Pin)
        : this(Index, Match, Value, Mode, Off, Enabled, Recipe, Server, Special, Pin, UdpRecipe: null, Dns: null)
    {
    }

    /// <summary>Деконструктор совместимости с модами <c>apiVersion: 1</c>.</summary>
    public void Deconstruct(
        out int Index,
        out string Match,
        out string Value,
        out string Mode,
        out bool Off,
        out bool Enabled,
        out string? Recipe,
        out string? Server,
        out string? Special,
        out string? Pin)
    {
        Index = this.Index;
        Match = this.Match;
        Value = this.Value;
        Mode = this.Mode;
        Off = this.Off;
        Enabled = this.Enabled;
        Recipe = this.Recipe;
        Server = this.Server;
        Special = this.Special;
        Pin = this.Pin;
    }
}

/// <summary>Запрос на добавление или изменение правила в <c>rules.user.yaml</c>.</summary>
public sealed record ModSetRuleRequest
{
    /// <summary>Тип сопоставления: domain, process, ip, hostlist, ipset.</summary>
    public required string Match { get; init; }

    /// <summary>Значение правила (домен/маска, имя exe, IP/CIDR, путь к списку).</summary>
    public required string Value { get; init; }

    /// <summary>Режим: proxy (vpn), desync, direct, off.</summary>
    public required string Mode { get; init; }

    /// <summary>Идентификатор рецепта десинка (только при mode=desync).</summary>
    public string? Recipe { get; init; }

    /// <summary>UDP- или игровой рецепт программы (<c>game-filter</c>, <c>game-udp-fake</c>, <c>game-udp-stun</c>, <c>udp-udplen</c>, <c>udp-quic</c>, <c>pass</c>; только для match=process при mode=desync).</summary>
    public string? UdpRecipe { get; init; }

    /// <summary>Пул (<c>pool:id</c>) или тег сервера (только при mode=proxy).</summary>
    public string? Server { get; init; }

    /// <summary>Точечный DNS для маршрута (<c>direct</c>, <c>tunnel</c>, <c>router</c>, <c>direct:&lt;ip&gt;</c>, <c>tunnel:&lt;ip&gt;</c>, ИД профиля DNS или пустая строка / <c>default</c> для сброса).</summary>
    public string? Dns { get; init; }

    /// <summary>Значение более широкого правила того же типа, перед которым встать.</summary>
    public string? Before { get; init; }

    /// <summary>Позиция нового правила в <c>rules.user.yaml</c>: <c>top</c> (по умолчанию) или <c>bottom</c> (не действует при заданном <see cref="Before"/> и при обновлении уже существующего правила).</summary>
    public string? Position { get; init; }

    /// <summary>Особый маршрут: <c>service-pin</c>, <c>relay-pin</c>, <c>tg-proxy</c> (необязательно).</summary>
    public string? Special { get; init; }

    /// <summary>Подпись источника пина или решения для особого маршрута (необязательно).</summary>
    public string? Pin { get; init; }
}

/// <summary>Маршрут программы: единое правило <c>MatchKind.Process</c> (<c>IsUnified = true</c>) либо прежняя смешанная папка из двух списков.</summary>
public sealed record ModProgramRouteInfo(
    string Program,
    bool AutoFill,
    string DomainsListPath,
    string DomainsMode,
    bool DomainsOff,
    string? DomainsRecipe,
    string? DomainsServer,
    IReadOnlyList<string> Domains,
    string AddressesListPath,
    string AddressesMode,
    bool AddressesOff,
    string? AddressesServer,
    IReadOnlyList<string> Addresses,
    bool IsUnified = false,
    string? Mode = null,
    string? Recipe = null,
    string? UdpRecipe = null,
    string? Server = null)
{
    /// <summary>Конструктор совместимости с модами <c>apiVersion: 1</c> (до единых правил программ).</summary>
    public ModProgramRouteInfo(
        string Program,
        bool AutoFill,
        string DomainsListPath,
        string DomainsMode,
        bool DomainsOff,
        string? DomainsRecipe,
        string? DomainsServer,
        IReadOnlyList<string> Domains,
        string AddressesListPath,
        string AddressesMode,
        bool AddressesOff,
        string? AddressesServer,
        IReadOnlyList<string> Addresses)
        : this(
            Program, AutoFill, DomainsListPath, DomainsMode, DomainsOff, DomainsRecipe, DomainsServer, Domains,
            AddressesListPath, AddressesMode, AddressesOff, AddressesServer, Addresses,
            IsUnified: false, Mode: null, Recipe: null, UdpRecipe: null, Server: null)
    {
    }

    /// <summary>Деконструктор совместимости с модами <c>apiVersion: 1</c>.</summary>
    public void Deconstruct(
        out string Program,
        out bool AutoFill,
        out string DomainsListPath,
        out string DomainsMode,
        out bool DomainsOff,
        out string? DomainsRecipe,
        out string? DomainsServer,
        out IReadOnlyList<string> Domains,
        out string AddressesListPath,
        out string AddressesMode,
        out bool AddressesOff,
        out string? AddressesServer,
        out IReadOnlyList<string> Addresses)
    {
        Program = this.Program;
        AutoFill = this.AutoFill;
        DomainsListPath = this.DomainsListPath;
        DomainsMode = this.DomainsMode;
        DomainsOff = this.DomainsOff;
        DomainsRecipe = this.DomainsRecipe;
        DomainsServer = this.DomainsServer;
        Domains = this.Domains;
        AddressesListPath = this.AddressesListPath;
        AddressesMode = this.AddressesMode;
        AddressesOff = this.AddressesOff;
        AddressesServer = this.AddressesServer;
        Addresses = this.Addresses;
    }

    /// <summary>Точечный DNS для списка доменов программы.</summary>
    public string? DomainsDns { get; init; }
}

/// <summary>Свой список имён/адресов из <c>config/lists/own/</c>.</summary>
public sealed record ModOwnListInfo(
    string Name,
    string ListPath,
    string? Mode,
    bool Off,
    string? Recipe,
    string? Server,
    IReadOnlyList<string> Entries)
{
    /// <summary>Точечный DNS для правила этого списка.</summary>
    public string? Dns { get; init; }
}

/// <summary>Строка диагностики (<see cref="IModAutomation.RunDoctor"/>).</summary>
public sealed record ModDoctorLineInfo(string Text, string Level);

/// <summary>Раздел диагностики.</summary>
public sealed record ModDoctorSectionInfo(string Title, IReadOnlyList<ModDoctorLineInfo> Lines);

/// <summary>Итог полной диагностики NetZapret.</summary>
public sealed record ModDoctorReport(
    string Verdict,
    int BadCount,
    int WarnCount,
    int OkCount,
    IReadOnlyList<ModDoctorSectionInfo> Sections);

/// <summary>Объяснение маршрута и пути DNS для цели.</summary>
public sealed record ModWhereResult(
    string Target,
    IReadOnlyList<string> Lines)
{
    /// <summary>Режим по правилам (<c>proxy</c>, <c>desync</c>, <c>direct</c>).</summary>
    public string? RouteMode { get; init; }

    /// <summary>Итоговый режим с учётом включённых движков (<c>proxy</c>, <c>desync</c>, <c>direct</c>).</summary>
    public string? EffectiveMode { get; init; }

    /// <summary>Сработавшее правило (или <c>null</c>, если по умолчанию).</summary>
    public string? Rule { get; init; }

    /// <summary>Точечный ключ <c>dns:</c> сработавшего правила (если задан).</summary>
    public string? RuleDns { get; init; }

    /// <summary>Категория разрешения DNS (<c>Hosts</c>, <c>FakeIp</c>, <c>Direct</c>, <c>Tunnel</c>, <c>Router</c>, <c>CustomDirect</c>, <c>CustomTunnel</c>, <c>System</c>, <c>Predefined</c>).</summary>
    public string? DnsKind { get; init; }

    /// <summary>Читаемое описание резолвера DNS для этой цели.</summary>
    public string? DnsResolver { get; init; }

    /// <summary>Тег DNS-сервера в конфиге <c>sing-box</c> (например <c>dns-direct</c>, <c>dns-tunnel</c>, <c>fake</c>).</summary>
    public string? DnsServerTag { get; init; }

    /// <summary>Использует ли цель подставной адрес <c>fakeip</c>.</summary>
    public bool UsesFakeIp { get; init; }

    /// <summary>Реальный апстрим DNS для <c>fakeip</c> (WireGuard / HTTPS).</summary>
    public string? RealUpstreamForFakeIp { get; init; }
}

/// <summary>Сработавший почерк поломки (<c>Signatures</c>).</summary>
public sealed record ModSignatureInfo(
    string Title,
    string Meaning,
    string Advice,
    string Level);

/// <summary>Итог сетевой пробы одного домена/сайта.</summary>
public sealed record ModProbeResult
{
    /// <summary>Проверяемый хост.</summary>
    public required string Host { get; init; }

    /// <summary>Режим пробы: auto, direct, desync, tunnel, pinned.</summary>
    public required string ProbeMode { get; init; }

    /// <summary>Открылся ли сайт (без блокировки и стены от роботов).</summary>
    public bool Opens { get; init; }

    /// <summary>За проверкой на робота (Cloudflare challenge и т. п.).</summary>
    public bool BehindBotWall { get; init; }

    /// <summary>Код классификации (<c>BlockKind</c>).</summary>
    public required string Kind { get; init; }

    /// <summary>Человекочитаемый вердикт.</summary>
    public required string Verdict { get; init; }

    /// <summary>Статус TCP-соединения.</summary>
    public required string Tcp { get; init; }

    /// <summary>Статус TLS-рукопожатия.</summary>
    public required string Tls { get; init; }

    /// <summary>Статус передачи данных после рукопожатия.</summary>
    public required string Data { get; init; }

    /// <summary>Статус QUIC (если проверялся).</summary>
    public string? Quic { get; init; }

    /// <summary>Признак подмены DNS.</summary>
    public required string DnsSpoof { get; init; }

    /// <summary>Разрешённые адреса.</summary>
    public IReadOnlyList<string> Addresses { get; init; } = [];

    /// <summary>Конкретный IP-адрес, с которым шла проба.</summary>
    public string? AnsweredIp { get; init; }

    /// <summary>Задержка рукопожатия/ответа, мс.</summary>
    public double? ElapsedMs { get; init; }

    /// <summary>Ушёл ли замер в туннель.</summary>
    public bool Tunnelled { get; init; }

    /// <summary>Ожидался ли туннель по правилам, но проба пошла мимо.</summary>
    public bool TunnelMissed { get; init; }

    /// <summary>Имя ECH из HTTPS-записи, если найдено.</summary>
    public string? EchName { get; init; }

    /// <summary>Принял ли сервер приветствие с общим именем ECH.</summary>
    public bool EchHelloAccepted { get; init; }

    /// <summary>Совпавшие почерки поломок.</summary>
    public IReadOnlyList<ModSignatureInfo> Signatures { get; init; } = [];

    /// <summary>Категория разрешения DNS для этого хоста (<c>Hosts</c>, <c>FakeIp</c>, <c>Direct</c>, <c>Tunnel</c>, <c>Router</c> и т. д.).</summary>
    public string? DnsKind { get; init; }

    /// <summary>Читаемое описание резолвера DNS для этого хоста.</summary>
    public string? DnsResolver { get; init; }

    /// <summary>Открылся ли сайт при контрольной пробе мимо десинка (<c>checkWithoutDesync</c>).</summary>
    public bool? WorksWithoutDesync { get; init; }

    /// <summary>Подробность контрольной пробы мимо десинка.</summary>
    public string? WithoutDesyncDetail { get; init; }

    /// <summary>Сколько повторов прошли в режиме проверки нестабильности (<c>flaky</c>).</summary>
    public int? FlakyPassed { get; init; }

    /// <summary>Сколько всего повторов сделано в режиме проверки нестабильности (<c>flaky</c>).</summary>
    public int? FlakyTries { get; init; }
}

/// <summary>Результат пакетной проверки нескольких хостов.</summary>
public sealed record ModBatchProbeResult(
    IReadOnlyList<ModProbeResult> Results,
    IReadOnlyList<ModSignatureInfo> BatchSignatures);

/// <summary>Результат проверки DNS.</summary>
public sealed record ModDnsCheckResult(
    IReadOnlyList<string> SystemResolvers,
    bool? SystemSpoofed,
    string? RouterCheckVerdict,
    IReadOnlyList<string> Notes,
    IReadOnlyList<ModDnsSurveyRowInfo> Survey)
{
    /// <summary>Результаты проверки конкретных хостов (если передан <c>testHosts</c>).</summary>
    public IReadOnlyList<ModDnsHostCheckInfo> HostResults { get; init; } = [];

    /// <summary>Точечные замеры активных апстримов DNS (если включён <c>testActiveUpstreams</c>).</summary>
    public IReadOnlyList<ModDnsUpstreamCheckInfo> UpstreamChecks { get; init; } = [];

    /// <summary>Результат пробы защиты от утечки открытого UDP:53 (если включён <c>testLeakGuard</c>).</summary>
    public ModDnsLeakGuardProbeInfo? LeakGuardProbe { get; init; }
}

/// <summary>Сетевой адаптер Windows, которому программа может вписывать DNS.</summary>
public sealed record ModDnsAdapterInfo(
    int Index,
    string Name,
    IReadOnlyList<string> StaticV4,
    IReadOnlyList<string> StaticV6,
    bool GlobalIpv6);

/// <summary>Текущее состояние настройки DNS адаптеров Windows (<c>AdapterDns</c>).</summary>
public sealed record ModAdapterDnsStatus(
    string Mode,
    IReadOnlyList<string> ResolverAddresses,
    string? ResolverRefusal,
    string? RouterIpv6Warning,
    IReadOnlyList<ModDnsAdapterInfo> Adapters);

/// <summary>Итог применения <c>AdapterDns.ApplyAsync</c> на адаптерах Windows.</summary>
public sealed record ModAdapterDnsApplyResult(
    bool Ok,
    string Mode,
    IReadOnlyList<string> Changed,
    IReadOnlyList<string> Failed,
    string? Refused,
    string Message);

/// <summary>Одна строка системного файла <c>hosts</c>.</summary>
public sealed record ModHostsEntryInfo(
    int Line,
    string Address,
    IReadOnlyList<string> Names,
    bool Enabled,
    bool InNetZapretBlock,
    string? Via,
    bool WithDesync,
    string? Note);

/// <summary>Готовое решение пинов из <c>pin-solutions.yaml</c> и его состояние.</summary>
public sealed record ModPinSolutionInfo(
    string Id,
    string Name,
    int PinnedCount,
    int TotalCount,
    int ElsewhereCount,
    string? Note);

/// <summary>DoH-посредник для «Пина посредника».</summary>
public sealed record ModIntermediaryInfo(
    string Key,
    string Name,
    bool IsCustom,
    string? Note);

/// <summary>Полный снимок файла <c>hosts</c>, пинов NetZapret, решений и посредников.</summary>
public sealed record ModHostsAndPinsSnapshot(
    int TotalEntries,
    int NetZapretPinsCount,
    IReadOnlyList<ModHostsEntryInfo> Entries,
    IReadOnlyList<ModPinSolutionInfo> Solutions,
    IReadOnlyList<ModIntermediaryInfo> Intermediaries);

/// <summary>Здоровье одного IP-адреса из пинов <c>hosts</c>.</summary>
public sealed record ModPinHealthInfo(
    string Address,
    int NamesCount,
    bool Alive,
    bool Tested,
    string? Skipped,
    double ElapsedMs);

/// <summary>Итог проверки и автозамены мёртвых пинов посредников (<c>PinRefresh</c>).</summary>
public sealed record ModPinRefreshResultInfo(
    int Checked,
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> Moved,
    IReadOnlyList<string> Reordered,
    IReadOnlyList<string> Dead,
    IReadOnlyList<string> Silent,
    int Suspects,
    string? Backup,
    string? Error);

/// <summary>Итог подбора пина для одного имени (<c>PinPicker</c>).</summary>
public sealed record ModPinPickItemInfo(
    string Host,
    string? ChosenAddress,
    string? ChosenSource,
    string? ChosenViaKey,
    double? LatencyMs,
    string RejectionsSummary);

/// <summary>Итог подбора пинов для списка доменов.</summary>
public sealed record ModPinPickResultInfo(
    bool Applied,
    string Summary,
    string? Backup,
    IReadOnlyList<ModPinPickItemInfo> Picks);

/// <summary>Один подобранный домен Cloudflare для TG Proxy.</summary>
public sealed record ModTgBridgeInfo(string Domain, int LatencyMs, string? Address);

/// <summary>Состояние прокси Telegram Desktop (без секрета и ссылок <c>tg://</c>).</summary>
public sealed record ModTgProxyStatus(
    bool Enabled,
    bool AlwaysOn,
    bool RunningInSupervisor,
    bool RunningInKeeper,
    int Port,
    bool LanEnabled,
    bool SocksEnabled,
    int SocksPort,
    bool AutoTuneEnabled,
    bool DirectMain,
    bool DirectOther,
    string? WorkerDomains,
    string LastTuneSummary,
    DateTimeOffset? LastTuneAt,
    bool? LastTuneDirectOk,
    int? LastTuneDirectMs,
    IReadOnlyList<ModTgBridgeInfo> LastTuneBridges)
{
    /// <summary>Таймаут подключения к домену Cloudflare, секунды.</summary>
    public int CfTimeoutSeconds { get; init; } = 10;

    /// <summary>Режим TLS для ступеней Cloudflare (<c>Tls</c>, <c>HttpFallback</c>, <c>NoTls</c>).</summary>
    public string CfTlsMode { get; init; } = "Tls";
}

/// <summary>Итог автонастройки прокси Telegram (<c>TgProxyTune</c>).</summary>
public sealed record ModTgProxyTuneResult(
    bool Saved,
    string Summary,
    bool DirectOk,
    int? DirectMs,
    IReadOnlyList<ModTgBridgeInfo> LiveBridges);

/// <summary>Сведения об одном установленном моде NetZapret.</summary>
public sealed record ModInstalledInfo(
    string Id,
    string Name,
    string Version,
    string Author,
    string? Description,
    bool Enabled,
    bool Active,
    bool HasCode,
    bool HashTrusted,
    string Trust,
    bool PendingDelete,
    bool PendingInstall,
    string? RuntimeError)
{
    /// <summary>Минимальная требуемая версия NetZapret из <c>mod.json</c> (<c>minAppVersion</c>).</summary>
    public string? MinAppVersion { get; init; }

    /// <summary>Причина несовместимости API или версии NetZapret, если есть.</summary>
    public string? CompatibilityProblem { get; init; }
}

/// <summary>Сводка полного блокчека по одному сервису каталога.</summary>
public sealed record ModBlockCheckServiceSummary(
    string ServiceName,
    int Total,
    int Open,
    int Limited,
    int Closed,
    int Unknown);

/// <summary>Итог полного блокчека по каталогу сервисов NetZapret.</summary>
public sealed record ModBlockCheckReport(
    string ProbeMode,
    int TotalHosts,
    int OpenCount,
    int LimitedCount,
    int ClosedCount,
    int UnknownCount,
    IReadOnlyList<ModSignatureInfo> Signatures,
    IReadOnlyList<ModBlockCheckServiceSummary> ByService,
    IReadOnlyList<ModProbeResult> Problems,
    IReadOnlyList<ModProbeResult>? AllResults)
{
    /// <summary>Короткая сводка сравнения с последним сохранённым отчётом <c>reports\blockcheck-*.txt</c>.</summary>
    public string? ComparisonSummary { get; init; }

    /// <summary>Хосты, открывшиеся по сравнению с прошлым отчётом.</summary>
    public IReadOnlyList<string>? ComparisonOpened { get; init; }

    /// <summary>Хосты, сломавшиеся по сравнению с прошлым отчётом.</summary>
    public IReadOnlyList<string>? ComparisonBroken { get; init; }
}

/// <summary>Состояние фоновой ETW-сессии «Наблюдения».</summary>
public sealed record ModWatchControlStatus(
    bool Running,
    string? Mode,
    long TotalEvents,
    long MatchedEvents,
    int KnownDnsNames,
    long DroppedEvents,
    bool ProgramLearningEnabled,
    IReadOnlyList<string> RecentlyLearned);

/// <summary>Результат живого захвата ETW-наблюдения за указанный интервал.</summary>
public sealed record ModWatchCaptureResult(
    bool Ok,
    string Message,
    int DurationSeconds,
    int CapturedEvents,
    IReadOnlyList<string> Learned,
    IReadOnlyList<string> Entries,
    IReadOnlyList<ModWatchProgramSummary> ProgramSummaries);

/// <summary>Строка замера одного DNS-провайдера.</summary>
public sealed record ModDnsSurveyRowInfo(
    string Name,
    string Group,
    double? DohMs,
    double? DotMs,
    double? UdpMs,
    string? Problem);

/// <summary>Итог проверки узлов видео YouTube и рекомендаций автонастройки.</summary>
public sealed record ModYoutubeCheckResult(
    bool Measured,
    string Summary,
    string? RecipeInfo,
    int TotalNodes,
    int TcpOkCount,
    int QuicOkCount,
    IReadOnlyList<string> DecisionReasons,
    bool NothingLeftForDesync,
    ModYoutubeTuneInfo? RecommendedTune,
    bool Applied);

/// <summary>Итог одиночной проверки одного сервера VPN.</summary>
public sealed record ModServerProbeResult(
    string ServerTag,
    bool Ok,
    double? LatencyMs,
    string? ExitCountry,
    string? ExitIp,
    string Detail);

/// <summary>Итог замера скорости.</summary>
public sealed record ModSpeedTestResult(
    bool ThroughTunnel,
    double? PingMs,
    double? JitterMs,
    double? DownMbps,
    double? UpMbps,
    long DownBytes,
    long UpBytes,
    string? ExitCountry,
    string? Node,
    string? Problem);

/// <summary>Шаг автоподбора маршрута сайта (<c>SiteFixer</c>).</summary>
public sealed record ModSiteFixStepInfo(
    string Path,
    bool Works,
    string Detail,
    string? Recipe);

/// <summary>Итог автоподбора маршрута сайта.</summary>
public sealed record ModSiteFixResult(
    string? Host,
    bool Applied,
    string? AppliedMode,
    string? FoundMode,
    string? Recipe,
    string? RecipeId,
    string? PinnedIp,
    string? ClosedByOwnDesyncSection,
    bool NeedsRestart,
    string Summary,
    string? Advice,
    IReadOnlyList<ModSiteFixStepInfo> Steps);

/// <summary>Итог чтения журнала (уже очищенного от секретов).</summary>
public sealed record ModLogsResult(
    string Source,
    string? FilePath,
    int TotalLinesReturned,
    IReadOnlyList<string> Lines);

/// <summary>Сводка по одной программе в журнале «Наблюдения».</summary>
public sealed record ModWatchProgramSummary(
    string Program,
    int TotalConnections,
    IReadOnlyList<string> TopDomains,
    IReadOnlyList<string> TopAddresses,
    IReadOnlyDictionary<string, int> ModeCounts);

/// <summary>Итог чтения журнала «Наблюдения» (<c>runtime\watch.log</c>).</summary>
public sealed record ModWatchResult(
    bool LogExists,
    int ReturnedEntries,
    IReadOnlyList<string> Entries,
    IReadOnlyList<ModWatchProgramSummary> ProgramSummaries);

/// <summary>Сведения о сохранённом снимке настроек и правил.</summary>
public sealed record ModSnapshotInfo(
    string Id,
    string Label,
    DateTime CreatedAtUtc);

/// <summary>Сведения об ожидающем подтверждения изменении с таймером автоотката.</summary>
public sealed record ModPendingConfirmInfo(
    string SnapshotId,
    string Reason,
    DateTime ExpiresAtUtc,
    int SecondsRemaining);

/// <summary>Временное изменение маршрута сервиса в фазе B A/B/A-теста.</summary>
public sealed record ModAbaServiceChange(
    string ServiceOrList,
    string? PartName,
    string Mode,
    string? Recipe = null,
    string? Server = null)
{
    /// <summary>Точечный DNS для части сервиса на фазе B.</summary>
    public string? Dns { get; init; }
}

/// <summary>Запрос на проведение атомарного A/B/A-теста с гарантированным откатом к A.</summary>
public sealed record ModAbaTestRequest
{
    /// <summary>Человекочитаемое описание проверяемой гипотезы B.</summary>
    public required string Hypothesis { get; init; }

    /// <summary>Домены/сайты для сравнения (1..10). Можно оставить пустым, если включён <see cref="MeasureYoutube"/>.</summary>
    public IReadOnlyList<string> Targets { get; init; } = [];

    /// <summary>Сколько повторов пробы делать на каждой цели в каждой фазе (1..3).</summary>
    public int Repeats { get; init; } = 1;

    /// <summary>Режим пробы: auto, desync, tunnel.</summary>
    public string ProbeMode { get; init; } = "auto";

    /// <summary>Фиксировать ли IP-адреса, полученные в фазе A1, для фаз B и A2 (убирает шум DNS).</summary>
    public bool PinResolvedIps { get; init; } = true;

    /// <summary>Мерить ли узлы видео YouTube в каждой фазе.</summary>
    public bool MeasureYoutube { get; init; }

    /// <summary>Изменения настроек для фазы B (пресет, GameFilter, CaptureWidth, FakeSwap, DNS, режим, сервер и т. д.).</summary>
    public ModSettingsPatch? SettingsPatchB { get; init; }

    /// <summary>Временные пользовательские правила для фазы B.</summary>
    public IReadOnlyList<ModSetRuleRequest> RuleChangesB { get; init; } = [];

    /// <summary>Временные изменения маршрутов частей сервисов для фазы B.</summary>
    public IReadOnlyList<ModAbaServiceChange> ServiceChangesB { get; init; } = [];

    /// <summary>Пауза стабилизации после перезапуска движков, секунды (1..15).</summary>
    public int WaitAfterRestartSeconds { get; init; } = 3;
}

/// <summary>Показатели одной цели в одной фазе A/B/A-теста.</summary>
public sealed record ModAbaTargetPhaseResult(
    string Host,
    string? PinnedIp,
    int Attempts,
    int OpensCount,
    double? MedianMs,
    IReadOnlyList<string> Verdicts,
    IReadOnlyList<string> Kinds);

/// <summary>Сводка одной фазы (A1, B или A2) A/B/A-теста.</summary>
public sealed record ModAbaPhaseResult(
    string Phase,
    DateTime StartedAtUtc,
    IReadOnlyList<ModAbaTargetPhaseResult> Targets,
    ModYoutubeCheckResult? Youtube);

/// <summary>Итоговый отчёт A/B/A-теста (исходное состояние A всегда восстанавливается).</summary>
public sealed record ModAbaTestResult
{
    /// <summary>Успешно ли завершён прогон (и выполнен откат).</summary>
    public bool Ok { get; init; }

    /// <summary>Проверяемая гипотеза.</summary>
    public required string Hypothesis { get; init; }

    /// <summary>Восстановлено ли исходное состояние A.</summary>
    public bool RolledBackToA { get; init; }

    /// <summary>Итоговый вывод: B_BETTER, B_WORSE, NO_DIFFERENCE, UNSTABLE_BASELINE, FAILED.</summary>
    public required string Verdict { get; init; }

    /// <summary>Подробное пояснение вердикта.</summary>
    public required string Summary { get; init; }

    /// <summary>Зафиксированные IP-адреса по хостам (если включён PinResolvedIps).</summary>
    public IReadOnlyDictionary<string, string> PinnedIps { get; init; } = new Dictionary<string, string>();

    /// <summary>Фаза A1 (до изменения).</summary>
    public ModAbaPhaseResult? PhaseA1 { get; init; }

    /// <summary>Фаза B (с применённым изменением).</summary>
    public ModAbaPhaseResult? PhaseB { get; init; }

    /// <summary>Фаза A2 (контрольный замер после отката к A).</summary>
    public ModAbaPhaseResult? PhaseA2 { get; init; }

    /// <summary>Ошибки/предупреждения во время прогона.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Полный безопасный фасад автоматизации NetZapret для модов: чтение состояния,
/// диагностика, тестирование сети, A/B/A-тесты, управление правилами, программами,
/// Game Filter, пресетами, фейками, DNS, серверами и движками.
/// </summary>
public interface IModAutomation
{
    // --- Чтение состояния и каталогов ---

    /// <summary>Текущее состояние NetZapret, движков и нагрузки.</summary>
    ModStatusSnapshot GetStatus();

    /// <summary>Безопасный снимок настроек (без ссылок подписок и секретов).</summary>
    ModSettingsSnapshot GetSettings();

    /// <summary>Список всех доступных пресетов winws2.</summary>
    IReadOnlyList<ModPresetInfo> ListPresets();

    /// <summary>Каталог рецептов десинка.</summary>
    IReadOnlyList<ModRecipeInfo> ListRecipes();

    /// <summary>Слоты подделок пресета и доступные образцы фейков.</summary>
    ModFakesCatalogInfo ListFakes(string? presetName = null);

    /// <summary>Список серверов VPN из подписок и ключей (без секретов).</summary>
    IReadOnlyList<ModServerInfo> ListServers();

    /// <summary>Список доступных DNS-провайдеров.</summary>
    IReadOnlyList<ModDnsProviderInfo> ListDnsProviders();

    /// <summary>Доступные режимы шифрованного DNS (dnscrypt-proxy).</summary>
    IReadOnlyList<string> ListDnsCryptModes();

    /// <summary>Читает хвост журнала (supervisor, sing-box, winws2, tg-proxy, watch) с очисткой секретов.</summary>
    ModLogsResult ReadLogs(string source, int maxLines = 120, string? filter = null);

    /// <summary>Читает свежие записи «Наблюдения» и строит сводку по программам.</summary>
    ModWatchResult ReadWatch(int maxEntries = 100, string? processFilter = null, string? hostFilter = null, string? modeFilter = null);

    /// <summary>Снимок сетевого окружения (адаптеры, системный DNS, чужие VPN/обходы).</summary>
    string GetNetworkSnapshot();

    // --- Маршруты, правила, программы и свои списки ---

    /// <summary>Список сервисов каталога и текущего маршрута каждой их части.</summary>
    IReadOnlyList<ModServicePartInfo> ListServices(string? filter = null);

    /// <summary>Список пользовательских правил из <c>rules.user.yaml</c> с их порядком.</summary>
    IReadOnlyList<ModUserRuleInfo> ListUserRules();

    /// <summary>Добавляет или изменяет пользовательское правило.</summary>
    ModActionResult SetUserRule(ModSetRuleRequest request);

    /// <summary>Удаляет пользовательское правило по индексу или паре «тип + значение».</summary>
    ModActionResult RemoveUserRule(string? match = null, string? value = null, int? index = null);

    /// <summary>Перемещает пользовательское правило в порядке вычисления.</summary>
    ModActionResult MoveUserRule(int fromIndex, int toIndex);

    /// <summary>Включает или выключает пользовательское правило по индексу.</summary>
    ModActionResult ToggleUserRule(int index, bool? enabled = null);

    /// <summary>Задаёт маршрут для части сервиса из каталога (или «default» для сброса).</summary>
    ModActionResult SetServicePartRoute(string serviceOrList, string? partName, string mode, string? recipe = null, string? server = null);

    /// <summary>Список маршрутов по программам (папок программ с доменами и адресами).</summary>
    IReadOnlyList<ModProgramRouteInfo> ListProgramRoutes();

    /// <summary>Создаёт маршрут по программе (два списка + автопополнение) и опционально задаёт режимы и начальные записи.</summary>
    ModActionResult AddProgramRoute(
        string programExe,
        bool autoFill = true,
        string? domainsMode = null,
        string? addressesMode = null,
        string? domainsRecipe = null,
        string? server = null,
        IReadOnlyList<string>? initialDomains = null,
        IReadOnlyList<string>? initialAddresses = null);

    /// <summary>Обновляет настройки и списки маршрута по программе.</summary>
    ModActionResult UpdateProgramRoute(
        string programExe,
        bool? autoFill = null,
        string? domainsMode = null,
        string? addressesMode = null,
        string? domainsRecipe = null,
        string? server = null,
        IReadOnlyList<string>? addDomains = null,
        IReadOnlyList<string>? removeDomains = null,
        IReadOnlyList<string>? addAddresses = null,
        IReadOnlyList<string>? removeAddresses = null);

    /// <summary>Удаляет маршрут по программе вместе с её списками.</summary>
    ModActionResult RemoveProgramRoute(string programExe);

    /// <summary>Список собственных списков из <c>config/lists/own/</c>.</summary>
    IReadOnlyList<ModOwnListInfo> ListOwnLists();

    /// <summary>Создаёт или обновляет собственный список и опционально назначает ему маршрут.</summary>
    ModActionResult SaveOwnList(
        string name,
        IReadOnlyList<string> entries,
        bool replace = false,
        string? mode = null,
        string? recipe = null,
        string? server = null);

    /// <summary>Удаляет собственный список и связанное правило.</summary>
    ModActionResult RemoveOwnList(string name);

    // --- Изменение настроек и пулов ---

    /// <summary>Применяет частичное обновление настроек NetZapret (режим, пресет, Game Filter, DNS, VPN и др.).</summary>
    ModActionResult UpdateSettings(ModSettingsPatch patch);

    /// <summary>Создаёт или обновляет пул серверов Selective Routing.</summary>
    ModActionResult SaveServerPool(string? poolId, string name, IReadOnlyList<string>? servers = null, string? preferredServer = null, bool clearPreferred = false);

    /// <summary>Удаляет пул серверов Selective Routing.</summary>
    ModActionResult RemoveServerPool(string poolId);

    /// <summary>Исключает сервер из автоподбора или возвращает его обратно.</summary>
    ModActionResult SetServerAutoPickExcluded(string serverTag, bool excluded);

    // --- Диагностика и тестирование сети ---

    /// <summary>Запускает полную диагностику NetZapret (<c>Doctor</c>).</summary>
    ModDoctorReport RunDoctor();

    /// <summary>Объясняет маршрут и путь DNS для домена, IP-адреса или имени программы.</summary>
    ModWhereResult ExplainRoute(string target);

    /// <summary>Проверяет доступность одного сайта (auto, direct, desync, tunnel или по фиксированному IP).</summary>
    Task<ModProbeResult> ProbeSiteAsync(string host, string mode = "auto", string? pinnedIp = null, CancellationToken cancellationToken = default);

    /// <summary>Пакетно проверяет список сайтов (до 20 шт.) с анализом общих почерков поломок.</summary>
    Task<ModBatchProbeResult> ProbeBatchAsync(IReadOnlyList<string> hosts, string mode = "auto", CancellationToken cancellationToken = default);

    /// <summary>Проверяет DNS: системные резолверы, подмену, (опционально) провайдеров и роутер.</summary>
    Task<ModDnsCheckResult> CheckDnsAsync(bool surveyProviders = false, bool checkRouter = false, CancellationToken cancellationToken = default);

    /// <summary>Читает текущий режим <c>AdapterDns</c> и список целевых адаптеров Windows с их статическими DNS.</summary>
    ModAdapterDnsStatus GetAdapterDns() => new("Keep", [], "Не поддерживается этой версией хоста.", null, []);

    /// <summary>Задаёт режим <c>AdapterDns</c> (Keep, Automatic, Resolver) и применяет его через штатный <c>AdapterDns.ApplyAsync</c>.</summary>
    Task<ModAdapterDnsApplyResult> SetAdapterDnsAsync(string mode, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModAdapterDnsApplyResult(false, mode, [], [], "Не поддерживается этой версией хоста.", "Не поддерживается этой версией хоста."));

    /// <summary>Мерит зарубежные узлы видео YouTube и считает/применяет рекомендации автонастройки.</summary>
    Task<ModYoutubeCheckResult> CheckYoutubeAsync(bool computeAutoTune = true, bool applyAutoTune = false, CancellationToken cancellationToken = default);

    /// <summary>Одиночно проверяет выбранный сервер VPN через <c>health-in</c> (с защитой от залпов).</summary>
    Task<ModServerProbeResult> CheckServerAsync(string serverTag, CancellationToken cancellationToken = default);

    /// <summary>Замеряет скорость интернета (напрямую или через туннель).</summary>
    Task<ModSpeedTestResult> RunSpeedTestAsync(bool throughTunnel = false, int seconds = 5, CancellationToken cancellationToken = default);

    /// <summary>Запускает штатный автоподбор маршрута сайта (<c>SiteFixer</c>).</summary>
    Task<ModSiteFixResult> FixSiteAsync(string hostOrUrl, bool apply = false, CancellationToken cancellationToken = default);

    // --- Движки, снимки, автооткат и A/B/A-тесты ---

    /// <summary>Запускает движки NetZapret через общую очередь <c>EngineControl</c>.</summary>
    Task<ModActionResult> StartEnginesAsync(string reason, CancellationToken cancellationToken = default);

    /// <summary>Останавливает движки NetZapret.</summary>
    Task<ModActionResult> StopEnginesAsync(string reason, CancellationToken cancellationToken = default);

    /// <summary>Перезапускает движки NetZapret.</summary>
    Task<ModActionResult> RestartEnginesAsync(string reason, CancellationToken cancellationToken = default);

    /// <summary>Сохраняет снимок настроек, правил и своих списков для последующего отката.</summary>
    ModSnapshotInfo CreateSnapshot(string label);

    /// <summary>Возвращает список сохранённых снимков.</summary>
    IReadOnlyList<ModSnapshotInfo> ListSnapshots();

    /// <summary>Откатывает настройки и правила к указанному (или последнему) снимку.</summary>
    Task<ModActionResult> RollbackSnapshotAsync(string? snapshotId = null, bool restartEngines = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Запускает таймер автоотката: если <see cref="ConfirmPendingChange"/> не будет вызван
    /// за <paramref name="timeoutSeconds"/>, хост сам откатит настройки к <paramref name="snapshotId"/>
    /// и перезапустит движки.
    /// </summary>
    ModPendingConfirmInfo ArmAutoRollback(string snapshotId, string reason, int timeoutSeconds = 90);

    /// <summary>Возвращает активный таймер автоотката или <c>null</c>.</summary>
    ModPendingConfirmInfo? GetPendingConfirmation();

    /// <summary>Подтверждает изменения и отменяет таймер автоотката.</summary>
    ModActionResult ConfirmPendingChange();

    /// <summary>Проводит атомарный A/B/A-тест (A1 → B → откат к A → A2) с фиксацией IP и гарантированным откатом.</summary>
    Task<ModAbaTestResult> RunAbaTestAsync(ModAbaTestRequest request, CancellationToken cancellationToken = default);

    // --- Пины и файл hosts ---

    /// <summary>Читает файл <c>hosts</c>, пины NetZapret, готовые решения пинов и список DoH-посредников.</summary>
    ModHostsAndPinsSnapshot GetHostsAndPins() => new(0, 0, [], [], []);

    /// <summary>Прибивает домены к IP-адресам в блоке NetZapret файла <c>hosts</c> (с бекапом и сбросом кэша DNS).</summary>
    Task<ModActionResult> PinHostsAsync(
        IReadOnlyDictionary<string, IReadOnlyList<string>> entries,
        bool withDesync = false,
        string? viaIntermediaryKey = null,
        string? note = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModActionResult(false, "Не поддерживается этой версией хоста."));

    /// <summary>Снимает пины указанных доменов из блока NetZapret файла <c>hosts</c>.</summary>
    Task<ModActionResult> UnpinHostsAsync(IReadOnlyList<string> names, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModActionResult(false, "Не поддерживается этой версией хоста."));

    /// <summary>Включает или выключает готовое решение пинов из <c>pin-solutions.yaml</c>.</summary>
    Task<ModActionResult> SetPinSolutionAsync(string solutionId, bool enable, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModActionResult(false, "Не поддерживается этой версией хоста."));

    /// <summary>Включает, комментирует или удаляет указанные номера строк в <c>hosts</c> (с бекапом и FlushDns).</summary>
    Task<ModActionResult> EditHostsLinesAsync(string action, IReadOnlyList<int> lineNumbers, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModActionResult(false, "Не поддерживается этой версией хоста."));

    /// <summary>Проверяет доступность адресов текущих пинов в <c>hosts</c>.</summary>
    Task<IReadOnlyList<ModPinHealthInfo>> CheckPinsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ModPinHealthInfo>>([]);

    /// <summary>Запускает штатную проверку и автозамену мёртвых пинов посредников (<c>PinRefresh</c>).</summary>
    Task<ModPinRefreshResultInfo> RefreshPinsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModPinRefreshResultInfo(0, [], [], [], [], [], 0, null, "Не поддерживается этой версией хоста."));

    /// <summary>Подбирает живые пины для доменов через <c>PinPicker</c> и (опционально) сразу записывает их в <c>hosts</c>.</summary>
    Task<ModPinPickResultInfo> PickPinsAsync(IReadOnlyList<string> hosts, bool apply = false, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModPinPickResultInfo(false, "Не поддерживается этой версией хоста.", null, []));

    // --- TG Proxy ---

    /// <summary>Возвращает состояние и последнюю автонастройку прокси Telegram Desktop (без секрета).</summary>
    ModTgProxyStatus GetTgProxyStatus() =>
        new(false, false, false, false, 1443, false, false, 1080, true, false, false, null, "Не поддерживается.", null, null, null, []);

    /// <summary>Запускает автонастройку прокси Telegram (<c>TgProxyTune</c>) и опционально сохраняет результат.</summary>
    Task<ModTgProxyTuneResult> TuneTgProxyAsync(bool save = true, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModTgProxyTuneResult(false, "Не поддерживается этой версией хоста.", false, null, []));

    /// <summary>Управляет процессом TG Proxy (sync, restart, stop).</summary>
    ModActionResult ControlTgProxy(string action) =>
        new(false, "Не поддерживается этой версией хоста.");

    // --- Моды ---

    /// <summary>Возвращает список всех установленных модов NetZapret и их состояние.</summary>
    IReadOnlyList<ModInstalledInfo> ListMods() => [];

    /// <summary>Включает или выключает установленный мод (не обходя подтверждение доверия для новых .dll).</summary>
    ModActionResult SetModEnabled(string modId, bool enabled, bool allowSelfDisable = false) =>
        new(false, "Не поддерживается этой версией хоста.");

    // --- Полный блокчек ---

    /// <summary>Прогоняет полный блокчек по каталогу сервисов NetZapret с анализом почерков <c>Signatures</c>.</summary>
    Task<ModBlockCheckReport> RunBlockCheckAsync(
        IReadOnlyList<string>? services = null,
        string mode = "auto",
        int maxHosts = 60,
        bool includeAllResults = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModBlockCheckReport(mode, 0, 0, 0, 0, 0, [], [], [], null));

    // --- Живое «Наблюдение» (ETW) ---

    /// <summary>Возвращает статус фоновой ETW-сессии «Наблюдения».</summary>
    ModWatchControlStatus GetWatchStatus() => new(false, null, 0, 0, 0, 0, false, []);

    /// <summary>Запускает фоновую ETW-сессию «Наблюдения» (с записью в <c>watch.log</c> и опциональным автопополнением программ).</summary>
    ModActionResult StartWatch(bool enableProgramLearning = true) =>
        new(false, "Не поддерживается этой версией хоста.");

    /// <summary>Останавливает фоновую ETW-сессию «Наблюдения».</summary>
    Task<ModActionResult> StopWatchAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModActionResult(false, "Не поддерживается этой версией хоста."));

    /// <summary>Запускает ETW-наблюдение на указанное время (3..60 с), собирает живые соединения и возвращает сводку.</summary>
    Task<ModWatchCaptureResult> CaptureWatchAsync(
        int durationSeconds = 10,
        string? processFilter = null,
        string? hostFilter = null,
        bool enableProgramLearning = true,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModWatchCaptureResult(false, "Не поддерживается этой версией хоста.", 0, 0, [], [], []));

    // --- Свои DNS-резолверы и DoH-посредники (1.7.2+) ---

    /// <summary>Возвращает список пользовательских DNS-резолверов и DoH-посредников из <c>config/dns.user.json</c>.</summary>
    IReadOnlyList<ModCustomDnsInfo> ListCustomDns() => [];

    /// <summary>Добавляет или обновляет пользовательский DNS-резолвер или DoH-посредник (с автоопределением IPv4 для DoH).</summary>
    Task<ModActionResult> SaveCustomDnsAsync(
        string? name,
        string? address,
        string? secondary = null,
        string? dohName = null,
        string? dohPath = null,
        bool intermediary = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModActionResult(false, "Не поддерживается этой версией хоста."));

    /// <summary>Удаляет пользовательский DNS-резолвер по первичному IPv4-адресу.</summary>
    ModActionResult RemoveCustomDns(string address) =>
        new(false, "Не поддерживается этой версией хоста.");

    // --- Бекапы hosts и особые маршруты (1.7.2+) ---

    /// <summary>Возвращает список резервных копий <c>hosts.netzapret-*.bak</c>.</summary>
    IReadOnlyList<ModHostsBackupInfo> ListHostsBackups() => [];

    /// <summary>Восстанавливает системный <c>hosts</c> из резервной копии NetZapret (с предварительным бекапом и сбросом DNS).</summary>
    Task<ModActionResult> RestoreHostsBackupAsync(string fileName, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModActionResult(false, "Не поддерживается этой версией хоста."));

    /// <summary>Задаёт особый маршрут (<c>service-pin</c>, <c>relay-pin</c>, <c>tg-proxy</c>) для части сервиса из каталога.</summary>
    ModActionResult SetServicePartSpecialRoute(
        string serviceOrList,
        string? partName,
        string special,
        string? pin = null,
        string? recipe = null) =>
        new(false, "Не поддерживается этой версией хоста.");

    /// <summary>Расширенный автоподбор маршрута (<c>SiteFixer</c>): с учётом списка сервиса либо режима Telegram.</summary>
    Task<ModSiteFixResult> FixSiteExtendedAsync(
        string? hostOrUrl,
        string? serviceOrList = null,
        bool telegram = false,
        bool apply = false,
        CancellationToken cancellationToken = default) =>
        FixSiteAsync(hostOrUrl ?? string.Empty, apply, cancellationToken);

    // --- Инспекция пресетов, winws2 --dry-run и копирование пресетов (1.7.2+) ---

    /// <summary>Разбирает секции пресета <c>winws2</c> и определяет, какая секция поймает указанный домен.</summary>
    ModPresetInspectResult InspectPreset(string? presetName = null, string? matchHost = null) =>
        new(false, "Не поддерживается этой версией хоста.", string.Empty, null, false, [], [], null, null);

    /// <summary>Запускает <c>winws2 --dry-run</c> для проверки пресета и рецептов без перезапуска движков.</summary>
    Task<ModWinwsDryRunResult> DryRunWinwsAsync(string? presetName = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModWinwsDryRunResult(false, -1, string.Empty, 0, "Не поддерживается этой версией хоста."));

    /// <summary>Копирует или переименовывает файл пользовательского пресета (<c>duplicate</c>, <c>rename</c>).</summary>
    ModActionResult ManagePresetFile(string action, string presetName, string? newName = null) =>
        new(false, "Не поддерживается этой версией хоста.");

    // --- Живой туннель через Clash API (1.7.2+) ---

    /// <summary>Читает состояние работающего <c>sing-box</c> через Clash API (выбранные узлы, трафик, сохранённые задержки без залпов).</summary>
    Task<ModLiveTunnelState> GetLiveTunnelStateAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModLiveTunnelState(false, null, 0, 0, [], "Не поддерживается этой версией хоста."));

    /// <summary>Переключает активный сервер в группе Clash API на лету без перезапуска движков.</summary>
    Task<ModActionResult> SelectLiveServerAsync(string group, string serverTag, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModActionResult(false, "Не поддерживается этой версией хоста."));

    // --- Отчёт поддержки, экспорт/импорт маршрутов и обновления (1.7.2+) ---

    /// <summary>Собирает диагностический архив поддержки в <c>reports\netzapret-report-*.zip</c> (очищенный от секретов).</summary>
    Task<ModSupportReportResult> CreateSupportReportAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModSupportReportResult(false, null, 0, [], "Не поддерживается этой версией хоста."));

    /// <summary>Экспортирует маршрут, сервис или папку маршрутов в пакет <c>RouteBundle</c> в папке <c>reports\</c>.</summary>
    ModRouteBundleResult ExportRouteBundle(string serviceOrFolder, string? fileName = null) =>
        new(false, "Не поддерживается этой версией хоста.", null, null, [], null);

    /// <summary>Читает пакет <c>RouteBundle</c> (при <paramref name="apply"/> = <c>false</c> показывает план, при <c>true</c> применяет).</summary>
    ModRouteBundleResult ImportRouteBundle(string filePath, bool apply = false) =>
        new(false, "Не поддерживается этой версией хоста.", null, null, [], null);

    /// <summary>Проверяет обновления NetZapret на GitHub и онлайн-каталог официальных/одобренных модов.</summary>
    Task<ModUpdatesStatus> CheckUpdatesAndCatalogAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModUpdatesStatus(string.Empty, null, false, null, "empty", [], "Не поддерживается этой версией хоста."));

    /// <summary>Скачивает и устанавливает (или обновляет) официальный/одобренный мод из каталога с проверкой SHA-256.</summary>
    Task<ModActionResult> InstallCatalogModAsync(string modId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModActionResult(false, "Не поддерживается этой версией хоста."));

    // --- Мост автоматизации других модов (1.7.2+) ---

    /// <summary>Возвращает список действий автоматизации, зарегистрированных активными модами (например, AdBlock).</summary>
    IReadOnlyList<ModRegisteredActionInfo> ListModActions() => [];

    /// <summary>Вызывает зарегистрированное действие другого активного мода с переданными аргументами.</summary>
    Task<ModAutomationActionResult> InvokeModActionAsync(
        string modId,
        string actionId,
        IReadOnlyDictionary<string, string?> arguments,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModAutomationActionResult(false, "Не поддерживается этой версией хоста."));

    // --- Отправка отчёта разработчику и сводка настроек туннеля (1.8.1+) ---

    /// <summary>
    /// Собирает (либо использует существующий в <c>reports\</c>) очищенный архив поддержки и отправляет его
    /// разработчику через штатный <c>ReportSender</c> вместе с описанием проблемы и необязательным контактом.
    /// </summary>
    Task<ModReportSendResult> SendSupportReportAsync(
        string description,
        string? contact = null,
        string? archivePath = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModReportSendResult(false, false, archivePath, null, null, null, null, null, "Не поддерживается этой версией хоста."));

    /// <summary>Возвращает полную сводку окна «Настройки туннеля», включая программы мимо VPN, параметры проверки серверов и память замеров.</summary>
    ModTunnelSettingsSnapshot GetTunnelSettings() =>
        new() { Mode = "Selective", TlsFragment = "Off", PingUrl = "http://cp.cloudflare.com/generate_204" };

    /// <summary>Очищает всю память замеров серверов (<c>ServerMemory.ClearAll</c>).</summary>
    ModActionResult ClearServerMemory() =>
        new(false, "Не поддерживается этой версией хоста.");

    // --- Split-DNS, инспекция DNS-конфига и точечный DNS для маршрутов (1.13+) ---

    /// <summary>Безопасно разбирает скомпилированную секцию DNS конфига <c>sing-box</c>, список авто-десинка DoH и замечание сторожа (без секретов).</summary>
    ModDnsInspectResult InspectDnsConfig() =>
        throw new NotSupportedException("Не поддерживается этой версией хоста.");

    /// <summary>
    /// Расширенная проверка DNS: системные резолверы, подмена, опциональный обзор провайдеров,
    /// проверка роутера, точечная проверка хостов, замер активных апстримов и проба WFP Leak Guard (UDP:53).
    /// </summary>
    Task<ModDnsCheckResult> CheckDnsExtendedAsync(
        bool surveyProviders = false,
        bool checkRouter = false,
        IReadOnlyList<string>? testHosts = null,
        bool testActiveUpstreams = false,
        bool testLeakGuard = false,
        CancellationToken cancellationToken = default) =>
        CheckDnsAsync(surveyProviders, checkRouter, cancellationToken);

    /// <summary>Задаёт маршрут для части сервиса из каталога с опциональным точечным DNS (<c>dns:</c>).</summary>
    ModActionResult SetServicePartRouteWithDns(
        string serviceOrList,
        string? partName,
        string mode,
        string? recipe = null,
        string? server = null,
        string? dns = null) =>
        SetServicePartRoute(serviceOrList, partName, mode, recipe, server);

    /// <summary>Создаёт или обновляет собственный список и опционально назначает ему маршрут с точечным DNS (<c>dns:</c>).</summary>
    ModActionResult SaveOwnListWithDns(
        string name,
        IReadOnlyList<string> entries,
        bool replace = false,
        string? mode = null,
        string? recipe = null,
        string? server = null,
        string? dns = null) =>
        SaveOwnList(name, entries, replace, mode, recipe, server);

    /// <summary>Создаёт маршрут по программе с опциональными режимами, начальными записями и точечным DNS для доменов.</summary>
    ModActionResult AddProgramRouteWithDns(
        string programExe,
        bool autoFill = true,
        string? domainsMode = null,
        string? addressesMode = null,
        string? domainsRecipe = null,
        string? server = null,
        IReadOnlyList<string>? initialDomains = null,
        IReadOnlyList<string>? initialAddresses = null,
        string? domainsDns = null) =>
        AddProgramRoute(programExe, autoFill, domainsMode, addressesMode, domainsRecipe, server, initialDomains, initialAddresses);

    /// <summary>Обновляет настройки, списки и точечный DNS для доменов маршрута по программе.</summary>
    ModActionResult UpdateProgramRouteWithDns(
        string programExe,
        bool? autoFill = null,
        string? domainsMode = null,
        string? addressesMode = null,
        string? domainsRecipe = null,
        string? server = null,
        IReadOnlyList<string>? addDomains = null,
        IReadOnlyList<string>? removeDomains = null,
        IReadOnlyList<string>? addAddresses = null,
        IReadOnlyList<string>? removeAddresses = null,
        string? domainsDns = null) =>
        UpdateProgramRoute(programExe, autoFill, domainsMode, addressesMode, domainsRecipe, server, addDomains, removeDomains, addAddresses, removeAddresses);

    // --- Порядок вычисления, перекрытия приоритета и позиция вставки (1.13+) ---

    /// <summary>Проверяет противоречия маршрутов с пинами и перекрытия приоритета (shadowing) в порядке вычисления правил.</summary>
    ModRouteConflictsResult CheckRouteConflicts() =>
        throw new NotSupportedException("Не поддерживается этой версией хоста.");

    /// <summary>Автоматически перестраивает порядок пользовательских правил (топологическая сортировка) для снятия перекрытий, защищаясь от взаимных циклов между списками.</summary>
    ModFixRouteOrderResult FixRouteOrder() =>
        new(false, 0, [], [], "Не поддерживается этой версией хоста.");

    /// <summary>Создаёт или обновляет собственный список и опционально назначает ему маршрут с точечным DNS и позицией (<c>top</c> / <c>bottom</c>).</summary>
    ModActionResult SaveOwnListWithPosition(
        string name,
        IReadOnlyList<string> entries,
        bool replace = false,
        string? mode = null,
        string? recipe = null,
        string? server = null,
        string? dns = null,
        string? position = null) =>
        SaveOwnListWithDns(name, entries, replace, mode, recipe, server, dns);

    /// <summary>Создаёт маршрут по программе с опциональными режимами, начальными записями, точечным DNS и позицией (<c>top</c> / <c>bottom</c>).</summary>
    ModActionResult AddProgramRouteWithPosition(
        string programExe,
        bool autoFill = true,
        string? domainsMode = null,
        string? addressesMode = null,
        string? domainsRecipe = null,
        string? server = null,
        IReadOnlyList<string>? initialDomains = null,
        IReadOnlyList<string>? initialAddresses = null,
        string? domainsDns = null,
        string? position = null) =>
        AddProgramRouteWithDns(programExe, autoFill, domainsMode, addressesMode, domainsRecipe, server, initialDomains, initialAddresses, domainsDns);

    // --- Расширения 1.14+: Discord, PageResources, TunnelServerDesync, UDP-рецепты, профили DNS (MCP 1.4.0) ---

    /// <summary>Возвращает каталог UDP- и игровых рецептов десинка для программ и списков адресов (<c>UdpRecipeCatalog</c>).</summary>
    IReadOnlyList<ModUdpRecipeInfo> ListUdpRecipes() => [];

    /// <summary>Задаёт маршрут части сервиса с поддержкой TCP-рецепта, UDP-рецепта (для адресных списков), пула и точечного DNS.</summary>
    ModActionResult SetServicePartRouteExtended(
        string serviceOrList,
        string? partName,
        string mode,
        string? recipe = null,
        string? udpRecipe = null,
        string? server = null,
        string? dns = null) =>
        SetServicePartRouteWithDns(serviceOrList, partName, mode, recipe, server, dns);

    /// <summary>Возвращает именованные профили DNS из <c>AppSettings.DnsProfiles</c>.</summary>
    IReadOnlyList<ModDnsProfileInfo> ListDnsProfiles() => [];

    /// <summary>Возвращает пользовательские DNS-резолверы, зарегистрированные активными модами.</summary>
    IReadOnlyList<ModModDnsResolverInfo> ListModDnsResolvers() => [];

    /// <summary>Создаёт или обновляет именованный профиль DNS в <c>AppSettings.DnsProfiles</c>.</summary>
    ModActionResult SaveDnsProfile(
        string id,
        string name,
        string server,
        string type = "https",
        string? serverName = null,
        string? path = null,
        int? port = null,
        bool viaTunnel = false) =>
        new(false, "Не поддерживается этой версией хоста.");

    /// <summary>Удаляет именованный профиль DNS из <c>AppSettings.DnsProfiles</c>.</summary>
    ModActionResult RemoveDnsProfile(string id) =>
        new(false, "Не поддерживается этой версией хоста.");

    /// <summary>
    /// Живая проба частей Discord (обновления, сайт, шлюз, картинки 36 КБ, QUIC, голос 443/2083 и UDP IP Discovery)
    /// и (опционально) расчёт/применение автонастройки <c>DiscordTuner</c>.
    /// </summary>
    Task<ModDiscordCheckResult> CheckDiscordAsync(
        bool computeAutoTune = true,
        bool applyAutoTune = false,
        IReadOnlyList<string>? symptoms = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModDiscordCheckResult
        {
            Measured = false,
            Summary = "Не поддерживается этой версией хоста.",
        });

    /// <summary>Проверяет сторонние ресурсы 1-го уровня HTML (скрипты, стили, встройки, медиа без трекеров) через <c>PageResources</c>.</summary>
    Task<ModPageResourcesResult> ProbePageResourcesAsync(
        string hostOrUrl,
        int limit = 12,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModPageResourcesResult
        {
            Host = hostOrUrl,
            FinalHost = hostOrUrl,
            PageError = "Не поддерживается этой версией хоста.",
        });

    /// <summary>Подбирает рабочий TCP-рецепт десинка для заблокированного сервера VPN (<c>TunnelServerDesyncPicker</c>).</summary>
    Task<ModTunnelServerDesyncPickResult> PickTunnelServerDesyncAsync(
        string? serverTag = null,
        bool apply = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModTunnelServerDesyncPickResult
        {
            Found = false,
            Summary = "Не поддерживается этой версией хоста.",
        });
}

// =============================================================================
// Модели расширений автоматизации (1.7.2+)
// =============================================================================

/// <summary>Описание параметра действия автоматизации, регистрируемого модом.</summary>
public sealed record ModAutomationParam(
    string Name,
    string Type,
    string Description,
    bool Required = false);

/// <summary>Результат выполнения действия автоматизации другого мода.</summary>
public sealed record ModAutomationActionResult(
    bool Ok,
    string Message,
    string? DataJson = null,
    bool NeedsRestart = false);

/// <summary>Действие автоматизации, регистрируемое модом через <see cref="IModContext.RegisterAutomationAction"/>.</summary>
public sealed record ModAutomationAction(
    string Id,
    string Title,
    string Description,
    bool RequiresControl,
    Func<IReadOnlyDictionary<string, string?>, CancellationToken, Task<ModAutomationActionResult>> Execute,
    IReadOnlyList<ModAutomationParam>? Parameters = null);

/// <summary>Метаданные зарегистрированного действия активного мода.</summary>
public sealed record ModRegisteredActionInfo(
    string ModId,
    string ModName,
    string ActionId,
    string Title,
    string Description,
    bool RequiresControl,
    IReadOnlyList<ModAutomationParam> Parameters);

/// <summary>Пользовательский DNS-резолвер или DoH-посредник из <c>config/dns.user.json</c>.</summary>
public sealed record ModCustomDnsInfo(
    string Name,
    string PrimaryAddress,
    string? SecondaryAddress,
    string? DohName,
    string? DohPath,
    bool Intermediary,
    string? Note);

/// <summary>Резервная копия системного файла <c>hosts</c>.</summary>
public sealed record ModHostsBackupInfo(
    string FileName,
    long SizeBytes,
    DateTime LastWriteUtc);

/// <summary>Описание одной секции пресета <c>winws2</c>.</summary>
public sealed record ModPresetSectionInfo(
    int Ordinal,
    string Name,
    IReadOnlyList<string> HostLists,
    IReadOnlyList<string> IpSets,
    IReadOnlyList<string> Recipes,
    bool IsPassThrough);

/// <summary>Результат инспекции пресета <c>winws2</c> и сопоставления домена.</summary>
public sealed record ModPresetInspectResult(
    bool Ok,
    string Message,
    string PresetName,
    string? FileName,
    bool Shipped,
    IReadOnlyList<string> MissingFiles,
    IReadOnlyList<ModPresetSectionInfo> Sections,
    string? MatchedHost,
    string? MatchedSection);

/// <summary>Результат сухой проверки <c>winws2 --dry-run</c>.</summary>
public sealed record ModWinwsDryRunResult(
    bool Ok,
    int ExitCode,
    string PresetName,
    int ArgumentCount,
    string Output);

/// <summary>Состояние одной группы/селектора работающего <c>sing-box</c> через Clash API.</summary>
public sealed record ModLiveGroupInfo(
    string Group,
    string? Selected,
    int MemberCount,
    IReadOnlyList<string> TopMembers,
    IReadOnlyDictionary<string, double> CachedDelaysMs);

/// <summary>Живое состояние туннеля из Clash API без отправки лишних проверок к серверам.</summary>
public sealed record ModLiveTunnelState(
    bool Alive,
    string? ClashMode,
    long UploadBytes,
    long DownloadBytes,
    IReadOnlyList<ModLiveGroupInfo> Groups,
    string? Note);

/// <summary>Итог сборки архива поддержки <c>SupportReport</c>.</summary>
public sealed record ModSupportReportResult(
    bool Ok,
    string? ArchivePath,
    long SizeBytes,
    IReadOnlyList<string> IncludedFiles,
    string Message);

/// <summary>Один шаг плана импорта пакета маршрутов <c>RouteBundle</c>.</summary>
public sealed record ModRouteBundleStepInfo(
    string Route,
    string Action,
    string Mode,
    string? Note);

/// <summary>Итог экспорта или импорта пакета маршрутов <c>RouteBundle</c>.</summary>
public sealed record ModRouteBundleResult(
    bool Ok,
    string Message,
    string? FilePath,
    string? Caption,
    IReadOnlyList<ModRouteBundleStepInfo> Steps,
    string? PreviewYaml);

/// <summary>Запись мода из онлайн-каталога с сопоставлением установленной версии.</summary>
public sealed record ModCatalogEntryInfo(
    string Id,
    string Name,
    string Author,
    string Trust,
    string CatalogVersion,
    string? InstalledVersion,
    bool HasUpdate,
    bool CompatibleApi,
    long SizeBytes,
    string Description,
    string? SourceUrl)
{
    /// <summary>Минимальная требуемая версия NetZapret из каталога (<c>minAppVersion</c>).</summary>
    public string? MinAppVersion { get; init; }

    /// <summary>Причина несовместимости API или версии NetZapret, если мод нельзя установить на текущую версию.</summary>
    public string? CompatibilityProblem { get; init; }
}

/// <summary>Сводка обновлений NetZapret и онлайн-каталога модов.</summary>
public sealed record ModUpdatesStatus(
    string CurrentVersion,
    string? LatestVersion,
    bool UpdateAvailable,
    string? ReleaseUrl,
    string CatalogSource,
    IReadOnlyList<ModCatalogEntryInfo> CatalogMods,
    string? Warning);

/// <summary>Итог сборки и отправки диагностического отчёта разработчику.</summary>
public sealed record ModReportSendResult(
    bool Sent,
    bool ViaTunnel,
    string? ArchivePath,
    string? TicketId,
    string? Version,
    string? Mode,
    string? Isp,
    string? ErrorCodes,
    string Message);

/// <summary>Полный снимок раздела «Настройки туннеля» (включая программы мимо VPN, проверку серверов и память замеров).</summary>
public sealed record ModTunnelSettingsSnapshot
{
    /// <summary>Режим работы (Selective, ProxyAll, ProxyStrict, DesyncOnly, Bypass).</summary>
    public required string Mode { get; init; }

    /// <summary>Включён ли туннель.</summary>
    public bool TunnelEnabled { get; init; }

    /// <summary>Игнорировать исключения («всё через VPN»).</summary>
    public bool IgnoreExclusions { get; init; }

    /// <summary>Прятать VPN от российских приложений.</summary>
    public bool HideVpnFromRussianApps { get; init; }

    /// <summary>Включён ли Selective Routing (пулы серверов).</summary>
    public bool SelectiveRouting { get; init; }

    /// <summary>Программы мимо VPN (<c>process_name → direct</c> в <c>sing-box</c>).</summary>
    public IReadOnlyList<string> TunnelBypassPrograms { get; init; } = [];

    /// <summary>Закреплённый вручную сервер VPN (или <c>null</c> для автоподбора).</summary>
    public string? PreferredServer { get; init; }

    /// <summary>Включён ли Cloudflare WARP.</summary>
    public bool WarpEnabled { get; init; }

    /// <summary>Показана ли карточка Cloudflare WARP на вкладке VPN.</summary>
    public bool WarpCard { get; init; } = true;

    /// <summary>Показана ли карточка локального прокси на вкладке VPN.</summary>
    public bool LocalProxyCard { get; init; }

    /// <summary>Включён ли локальный прокси HTTP/SOCKS5.</summary>
    public bool LocalProxyOn { get; init; }

    /// <summary>Порт локального прокси.</summary>
    public int LocalProxyPort { get; init; }

    /// <summary>Слушать локальный прокси на 0.0.0.0 (LAN).</summary>
    public bool LocalProxyLan { get; init; }

    /// <summary>Пул серверов для локального прокси.</summary>
    public string? LocalProxyPool { get; init; }

    /// <summary>В «Гибриде» вести через VPN только локальный прокси.</summary>
    public bool HybridProxyOnly { get; init; }

    /// <summary>Подменять замолчавший ручной сервер из автоподбора.</summary>
    public bool ReplaceSilentServer { get; init; }

    /// <summary>Уводить маршруты мёртвого пула в пул по умолчанию.</summary>
    public bool DeadPoolToDefault { get; init; }

    /// <summary>Обход напрямую при падении всех серверов туннеля.</summary>
    public bool BypassWhenTunnelDead { get; init; }

    /// <summary>Жёсткий Kill Switch (в режиме «Туннель»).</summary>
    public bool KillSwitch { get; init; }

    /// <summary>Исключать российские выходы из автоподбора.</summary>
    public bool ForeignExitsOnly { get; init; }

    /// <summary>Предпочитать стабильные серверы мигающим.</summary>
    public bool StableFirst { get; init; }

    /// <summary>Фрагментация TLS-рукопожатия до сервера VPN (Off, Records, Packets).</summary>
    public required string TlsFragment { get; init; }

    /// <summary>Автовыбор постквантового REALITY по каждому серверу.</summary>
    public bool RealityMlkemAuto { get; init; }

    /// <summary>Принудительный постквантовый REALITY (X25519MLKEM768).</summary>
    public bool RealityMlkem { get; init; }

    /// <summary>Сохранять таблицу fakeip между перезапусками.</summary>
    public bool FakeIpMemory { get; init; }

    /// <summary>Проверять ли реальный проход трафика через туннель.</summary>
    public bool VerifyTraffic { get; init; }

    /// <summary>Интервал проверки подключённого сервера сторожем, секунды (0 — выкл.).</summary>
    public int ExitCheckSeconds { get; init; }

    /// <summary>Интервал общего замера серверов автоподбора, минуты.</summary>
    public int FullCheckMinutes { get; init; }

    /// <summary>Сколько серверов с одного входа берёт автоподбор (0 — все).</summary>
    public int AutoPickPerEntry { get; init; }

    /// <summary>Адрес URL для проверки серверов.</summary>
    public required string PingUrl { get; init; }

    /// <summary>Таймаут ожидания ответа сервера при замере, секунды.</summary>
    public int PingTimeoutSeconds { get; init; }

    /// <summary>Замерять ли все серверы при запуске программы.</summary>
    public bool MeasureOnStart { get; init; }

    /// <summary>Перечитывать ли подписку при отсутствии живых серверов.</summary>
    public bool RefreshSubscriptionWhenNoLiveExits { get; init; }

    /// <summary>Забывать проверки серверов старше указанного числа дней (0 — не забывать).</summary>
    public int ServerMemoryDays { get; init; }

    /// <summary>Сколько серверов сейчас сохранено в памяти замеров (<c>server-health.json</c>).</summary>
    public int ServerMemoryCount { get; init; }

    /// <summary>Время самой давней проверки в памяти замеров (UTC), если есть.</summary>
    public DateTimeOffset? ServerMemoryOldestCheckUtc { get; init; }

    /// <summary>Настроенные пулы серверов Selective Routing.</summary>
    public IReadOnlyList<ModServerPoolInfo> Pools { get; init; } = [];

    /// <summary>Пояснения о настройках, которые сейчас перекрыты другими флагами (как в окне «Настройки туннеля»).</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>Десинк для TCP-серверов VPN (<c>TunnelServerDesync</c>).</summary>
    public bool TunnelServerDesync { get; init; }

    /// <summary>Идентификатор рецепта десинка для серверов VPN (<c>null</c> — по умолчанию <c>multidisorder</c>).</summary>
    public string? TunnelServerDesyncRecipe { get; init; }

    /// <summary>Стек TUN-адаптера <c>sing-box</c> (<c>Gvisor</c>, <c>Mixed</c>, <c>System</c>).</summary>
    public string TunStack { get; init; } = "Gvisor";

    /// <summary>Режим IPv6 внутри туннеля (<c>Auto</c>, <c>On</c>, <c>Off</c>).</summary>
    public string TunnelIpv6 { get; init; } = "Auto";

    /// <summary>Выдавать ли FakeIP в режиме полного «Туннеля».</summary>
    public bool FakeIpInFullTunnel { get; init; } = true;

    /// <summary>Показана ли карточка Kill Switch на вкладке VPN.</summary>
    public bool KillSwitchCard { get; init; }
}

// =============================================================================
// Модели Split-DNS и расширенной диагностики DNS (1.13+)
// =============================================================================

/// <summary>Один DNS-сервер из скомпилированной секции <c>dns.servers</c> файла <c>singbox.json</c>.</summary>
public sealed record ModCompiledDnsServerInfo(
    string Tag,
    string Type,
    string? Server,
    string? Detour,
    string? ServerName);

/// <summary>Безопасный разбор скомпилированной DNS-конфигурации движка, авто-десинка DoH и защиты от утечек.</summary>
public sealed record ModDnsInspectResult
{
    /// <summary>Путь к файлу конфигурации <c>sing-box</c>.</summary>
    public required string ConfigPath { get; init; }

    /// <summary>Существует ли файл конфигурации на диске.</summary>
    public bool ConfigExists { get; init; }

    /// <summary>Действующий режим маршрутизации DNS (<c>Split</c>, <c>Tunnel</c>, <c>Direct</c>).</summary>
    public required string DnsMode { get; init; }

    /// <summary>Компактная сводка активного DNS.</summary>
    public required string DnsSummary { get; init; }

    /// <summary>Список скомпилированных DNS-серверов из секции <c>dns.servers</c>.</summary>
    public IReadOnlyList<ModCompiledDnsServerInfo> CompiledServers { get; init; } = [];

    /// <summary>Присутствует ли в конфиге нешифрованный резерв <c>remote-tcp</c> (TCP:53).</summary>
    public bool HasPlaintextTcpFallback { get; init; }

    /// <summary>Количество правил в секции <c>dns.rules</c>.</summary>
    public int RuleCount { get; init; }

    /// <summary>Теги пользовательских и точечных профилей DNS (<c>dns-profile-*</c>) в конфиге.</summary>
    public IReadOnlyList<string> ProfileTags { get; init; } = [];

    /// <summary>Включён ли авто-десинк SNI для прямого зарубежного DoH в настройках.</summary>
    public bool DohDesyncEnabled { get; init; }

    /// <summary>Домены прямого зарубежного DoH, вычисленные из текущих настроек.</summary>
    public IReadOnlyList<string> DohDesyncConfiguredHosts { get; init; } = [];

    /// <summary>Домены, фактически записанные в <c>runtime/desync-doh.txt</c>.</summary>
    public IReadOnlyList<string> DohDesyncFileHosts { get; init; } = [];

    /// <summary>Присутствует ли профиль авто-десинка DoH в последнем снимке аргументов <c>runtime/winws2-args.txt</c>.</summary>
    public bool DohDesyncInWinwsArgs { get; init; }

    /// <summary>Действует ли защита от утечки DNS (WFP порт 53) при текущих настройках.</summary>
    public bool DnsLeakGuardActive { get; init; }

    /// <summary>Игнорируются ли персональные настройки <c>dns:</c> в правилах маршрутов.</summary>
    public bool IgnoreRouteDns { get; init; }

    /// <summary>Замечание сторожа супервизора по DNS (если DNS падал или переключался на резерв).</summary>
    public string? WatchdogNotice { get; init; }
}

/// <summary>Результат проверки разрешения одного хоста через системный DNS с сопоставлением правил Split-DNS.</summary>
public sealed record ModDnsHostCheckInfo(
    string Host,
    IReadOnlyList<string> Addresses,
    bool IsFakeIp,
    string? DnsKind,
    string? DnsResolver,
    string? RealUpstream,
    double ElapsedMs,
    string? Error);

/// <summary>Точечный замер активного апстрима DNS (прямого или туннельного) по DoH/DoT.</summary>
public sealed record ModDnsUpstreamCheckInfo(
    string Role,
    string Address,
    string? Name,
    double? DohMs,
    double? DotMs,
    string? Failure);

/// <summary>Результат безопасной пробы защиты от утечки открытого UDP:53 (WFP Leak Guard).</summary>
public sealed record ModDnsLeakGuardProbeInfo(
    bool Tested,
    bool AllBlocked,
    IReadOnlyList<string> Details);

/// <summary>Противоречие между правилом маршрута и пином в системном hosts.</summary>
public sealed record ModRoutePinClashInfo(
    string Name,
    string Outcome);

/// <summary>Перекрытие приоритета (shadowing) или взаимный цикл между двумя правилами в порядке вычисления.</summary>
public sealed record ModRouteShadowConflictInfo(
    string Kind,
    int BlockedOrdinal,
    string BlockedMatch,
    string BlockedValue,
    string BlockedPattern,
    int ShadowingOrdinal,
    string ShadowingMatch,
    string ShadowingValue,
    string ShadowingPattern,
    bool SameTier,
    bool CanAutoFix,
    string Reason);

/// <summary>Результат проверки конфликтов порядка вычисления маршрутов и противоречий с пинами.</summary>
public sealed record ModRouteConflictsResult(
    int UserRuleCount,
    int PinCount,
    IReadOnlyList<ModRoutePinClashInfo> PinClashes,
    IReadOnlyList<ModRouteShadowConflictInfo> ShadowConflicts,
    IReadOnlyList<ModRouteShadowConflictInfo> MutualCycles,
    bool HasAutoFixable);

/// <summary>Результат автоматической перестановки правил для снятия перекрытий приоритета.</summary>
public sealed record ModFixRouteOrderResult(
    bool Ok,
    int MovedCount,
    IReadOnlyList<ModRouteShadowConflictInfo> RemainingConflicts,
    IReadOnlyList<ModRouteShadowConflictInfo> MutualCycles,
    string Message,
    bool NeedsRestart = false);

// =============================================================================
// Модели расширений 1.14+ (MCP 1.4.0)
// =============================================================================

/// <summary>UDP- или игровой рецепт десинка из каталога <c>UdpRecipeCatalog</c>.</summary>
public sealed record ModUdpRecipeInfo(
    string Id,
    string Title,
    string ShortTitle,
    string What,
    string Ports,
    bool IsGameFilter,
    bool IsPass);

/// <summary>Результат проверки одной части Discord в <see cref="ModDiscordCheckResult"/>.</summary>
public sealed record ModDiscordTargetInfo(
    string Kind,
    string Label,
    string Host,
    int Port,
    string? Address,
    bool Tunnelled,
    bool Healthy,
    int TcpOk,
    int TlsOk,
    int Tries,
    int? BestTlsMs,
    bool HttpStalled,
    int QuicOk,
    int QuicTries,
    bool? AsideTcpOk,
    string Detail);

/// <summary>Итог проверки и автонастройки Discord (<c>DiscordTuneRun</c>).</summary>
public sealed record ModDiscordCheckResult
{
    /// <summary>Удалось ли выполнить замер частей Discord.</summary>
    public bool Measured { get; init; }

    /// <summary>Краткая сводка замера и решения.</summary>
    public required string Summary { get; init; }

    /// <summary>Был ли активен десинк во время замера.</summary>
    public bool DesyncActive { get; init; }

    /// <summary>Отвечали ли контрольные узлы интернета (или <c>null</c>, если не требовалось проверять).</summary>
    public bool? InternetReachable { get; init; }

    /// <summary>Сколько проверенных целей Discord исправно отвечают по TCP/TLS.</summary>
    public int HealthyTargets { get; init; }

    /// <summary>Сколько целей Discord измерено напрямую через десинк.</summary>
    public int MeasuredTargets { get; init; }

    /// <summary>Сколько целей Discord уже идут через VPN-туннель.</summary>
    public int TunnelledTargets { get; init; }

    /// <summary>Сколько QUIC-проб прошли успешно.</summary>
    public int QuicOk { get; init; }

    /// <summary>Всего выполнено QUIC-проб.</summary>
    public int QuicTries { get; init; }

    /// <summary>Ответил ли голосовой сервер на 74-байтный пакет UDP IP Discovery.</summary>
    public bool? UdpResponded { get; init; }

    /// <summary>Проверенный голосовой адрес <c>ip:port</c> из журнала Discord.</summary>
    public string? UdpTarget { get; init; }

    /// <summary>Подробность UDP-пробы голоса.</summary>
    public string? UdpDetail { get; init; }

    /// <summary>Чужие строки в системном <c>hosts</c>, затрагивающие домены Discord.</summary>
    public IReadOnlyList<string> ForeignHosts { get; init; } = [];

    /// <summary>Результаты по каждой проверенной цели Discord.</summary>
    public IReadOnlyList<ModDiscordTargetInfo> Targets { get; init; } = [];

    /// <summary>Причины и пояснения решения автонастройки.</summary>
    public IReadOnlyList<string> DecisionReasons { get; init; } = [];

    /// <summary>Есть ли части Discord, которые десинк не пробил (нужен VPN).</summary>
    public bool NothingLeftForDesync { get; init; }

    /// <summary>Требуется ли перевод звука голоса Discord в VPN.</summary>
    public bool VoiceNeedsVpn { get; init; }

    /// <summary>Рекомендованная надстройка <c>DiscordTune</c>.</summary>
    public ModDiscordTuneInfo? RecommendedTune { get; init; }

    /// <summary>Была ли рекомендованная настройка сразу сохранена.</summary>
    public bool Applied { get; init; }

    /// <summary>Нужен ли перезапуск движков после применения.</summary>
    public bool NeedsRestart { get; init; }
}

/// <summary>Проверенный сторонний ресурс 1-го уровня HTML страницы (<c>PageResources</c>).</summary>
public sealed record ModPageResourceItemInfo(
    string Host,
    string Kind,
    int Occurrences,
    bool Broken,
    string Verdict,
    string BlockKind,
    string Reach,
    double? ElapsedMs);

/// <summary>Итог проверки сторонних ресурсов страницы (<c>PageResources</c>).</summary>
public sealed record ModPageResourcesResult
{
    /// <summary>Запрошенный хост страницы.</summary>
    public required string Host { get; init; }

    /// <summary>Итоговый хост после перенаправлений.</summary>
    public required string FinalHost { get; init; }

    /// <summary>Ошибка чтения HTML главной страницы (если страница не загрузилась).</summary>
    public string? PageError { get; init; }

    /// <summary>Сколько всего сторонних доменов найдено в HTML.</summary>
    public int TotalFound { get; init; }

    /// <summary>Сколько рекламных сетей и счётчиков отсеяно.</summary>
    public int SkippedTrackers { get; init; }

    /// <summary>Сколько проверенных сторонних доменов доступны.</summary>
    public int OpenCount { get; init; }

    /// <summary>Сколько проверенных сторонних доменов сломаны или заблокированы.</summary>
    public int BrokenCount { get; init; }

    /// <summary>Детальный список проверенных сторонних ресурсов.</summary>
    public IReadOnlyList<ModPageResourceItemInfo> Items { get; init; } = [];
}

/// <summary>Один шаг автоподбора рецепта десинка для сервера VPN.</summary>
public sealed record ModTunnelServerDesyncPickStep(
    string Label,
    bool Works,
    string Detail);

/// <summary>Итог автоподбора рецепта десинка для TCP-сервера VPN (<c>TunnelServerDesyncPicker</c>).</summary>
public sealed record ModTunnelServerDesyncPickResult
{
    /// <summary>Найден ли рабочий TCP-рецепт десинка.</summary>
    public bool Found { get; init; }

    /// <summary>Отвечает ли сервер напрямую без десинка.</summary>
    public bool AlreadyWorksWithoutDesync { get; init; }

    /// <summary>Идентификатор найденного рецепта десинка.</summary>
    public string? RecipeId { get; init; }

    /// <summary>Читаемое название найденного рецепта.</summary>
    public string? RecipeTitle { get; init; }

    /// <summary>Тег проверенного TCP-сервера VPN.</summary>
    public string? ServerTag { get; init; }

    /// <summary>Задержка ответа сервера с найденным рецептом, мс.</summary>
    public double? LatencyMs { get; init; }

    /// <summary>Была ли опция <c>TunnelServerDesync</c> сразу включена с найденным рецептом.</summary>
    public bool Applied { get; init; }

    /// <summary>Нужен ли перезапуск движков после применения.</summary>
    public bool NeedsRestart { get; init; }

    /// <summary>Краткое пояснение итога автоподбора.</summary>
    public required string Summary { get; init; }

    /// <summary>Шаги перебора рецептов.</summary>
    public IReadOnlyList<ModTunnelServerDesyncPickStep> Steps { get; init; } = [];
}

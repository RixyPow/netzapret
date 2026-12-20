namespace NetZapret.Zapret;

/// <summary>
/// Образец пакета (<c>--blob=</c>), требуемый UDP-рецепту программы.
/// </summary>
/// <param name="Name">Имя образца в командной строке <c>winws2</c> (с приставкой <c>nz_</c>, чтобы не сталкиваться с именами пресета).</param>
/// <param name="File">Путь относительно корня Zapret, например <c>@bin/ACTIVE_GAME_UDP.bin</c>.</param>
public sealed record UdpRecipeBlob(string Name, string File);

/// <summary>
/// Готовый UDP- или игровой рецепт для отдельной программы (<c>winws2 --filter-applist</c>).
/// </summary>
public sealed record UdpRecipe
{
    public required string Id { get; init; }

    /// <summary>Полное название в меню и диагностике.</summary>
    public required string Title { get; init; }

    /// <summary>Короткое название на кнопке и в карточке маршрута.</summary>
    public required string ShortTitle { get; init; }

    /// <summary>Короткое пояснение, что именно делает рецепт и когда его выбирать.</summary>
    public required string What { get; init; }

    /// <summary>Порты для <c>--filter-udp=</c> (например <c>1024-65535</c>, <c>443</c> или <c>*</c>).</summary>
    public required string Ports { get; init; }

    /// <summary>Ключ глубины обработки (например <c>--out-range=-n4</c>); <c>null</c> — для пустого щита.</summary>
    public string? OutRange { get; init; }

    /// <summary>Ключ отбора полезной нагрузки (например <c>--payload=all</c> или <c>--payload=quic_initial</c>).</summary>
    public string? Payload { get; init; }

    /// <summary>Шаги <c>--lua-desync</c> по порядку, без ключа; пусто — для щита «Не трогать UDP».</summary>
    public IReadOnlyList<string> Steps { get; init; } = [];

    /// <summary>Образцы <c>--blob=</c>, нужные профилю.</summary>
    public IReadOnlyList<UdpRecipeBlob> RequiredBlobs { get; init; } = [];

    /// <summary>
    /// Точечный Game Filter (Flowseal ALT11): к UDP-профилю добавляет также TCP-профиль на портах <c>1024-65535</c>,
    /// если у программы не выбран отдельный TCP-рецепт.
    /// </summary>
    public bool IsGameFilter { get; init; }

    /// <summary>Пустой щит на весь UDP программы без Lua (пропускает UDP мимо пресета и глобального Game Filter).</summary>
    public bool IsPass { get; init; }

    /// <summary>Нужно ли автоматически расширить <c>--wf-tcp-out=</c> до <c>1024-65535</c>.</summary>
    public bool NeedsWideTcp { get; init; }

    /// <summary>Нужно ли автоматически расширить <c>--wf-udp-out=</c> до <c>1024-65535</c>.</summary>
    public bool NeedsWideUdp { get; init; }

    /// <summary>Дописывать ли шаг <c>quic_upgrade</c>, если в активном пресете подключён модуль <c>nz-quic-upgrade.lua</c>.</summary>
    public bool OptionalQuicUpgrade { get; init; }
}

/// <summary>
/// Каталог UDP- и игровых рецептов для правил по программам (<see cref="Core.Rules.MatchKind.Process"/>).
/// </summary>
/// <remarks>
/// В отличие от глобального <see cref="GameFilter"/> (который бьёт по всем процессам через <c>ipset-all</c>)
/// и от TCP-рецептов из <see cref="RecipeCatalog"/>, эти рецепты привязываются к конкретному <c>*.exe</c>
/// через <c>winws2 --filter-applist</c> и работают с игровым UDP, QUIC/HTTP3 и точечным Game Filter.
/// </remarks>
public static class UdpRecipeCatalog
{
    public const string GameFilterId = "game-filter";
    public const string PassId = "pass";

    /// <summary>Имя образца QUIC для программного рецепта <c>udp-quic</c>.</summary>
    internal const string BlobQuic = "nz_prog_quic";

    /// <summary>Имя и файл российского образца QUIC (lemana.pro) для мягкого игрового рецепта с TTL 5.</summary>
    internal const string BlobRuQuic = "nz_prog_ru_quic";
    internal const string BlobRuQuicFile = "@bin/nz-quic_initial_lemana_pro.bin";

    /// <summary>Дополнительный шаг подделки QUIC v2 (из <c>lua/nz-quic-upgrade.lua</c>).</summary>
    internal const string QuicUpgradeStep = "quic_upgrade";

    /// <summary>Маркер подключения модуля <c>nz-quic-upgrade.lua</c> в глобальных аргументах пресета.</summary>
    internal const string QuicUpgradeModule = "nz-quic-upgrade.lua";

    public static IReadOnlyList<UdpRecipe> All { get; } =
    [
        new()
        {
            Id = GameFilterId,
            Title = "Game Filter (игры TCP + UDP)",
            ShortTitle = "Game Filter",
            What = "Точечный Game Filter (Flowseal ALT11) только для этой игры: игровые порты 1024–65535 по TCP и UDP без включения для всей системы.",
            Ports = GameFilter.Ports,
            OutRange = "--out-range=-n4",
            Payload = "--payload=all",
            Steps = [$"fake:blob={GameFilter.BlobUdp}:repeats=10:payload=all"],
            RequiredBlobs =
            [
                new(GameFilter.BlobStun, GameFilter.BlobStunFile),
                new(GameFilter.BlobTls, GameFilter.BlobTlsFile),
                new(GameFilter.BlobUdp, GameFilter.BlobUdpFile),
            ],
            IsGameFilter = true,
            NeedsWideTcp = true,
            NeedsWideUdp = true,
        },
        new()
        {
            Id = "game-udp-fake",
            Title = "Подделка игрового UDP (ACTIVE_GAME_UDP)",
            ShortTitle = "Игровой UDP",
            What = "Шлёт 10 поддельных пакетов ACTIVE_GAME_UDP на первых пакетах игровых потоков (порты 1024–65535). Основной приём против блокировок UDP-матчмейкинга.",
            Ports = GameFilter.Ports,
            OutRange = "--out-range=-n4",
            Payload = "--payload=all",
            Steps = [$"fake:blob={GameFilter.BlobUdp}:repeats=10:payload=all"],
            RequiredBlobs = [new(GameFilter.BlobUdp, GameFilter.BlobUdpFile)],
            NeedsWideUdp = true,
        },
        new()
        {
            Id = "game-udp-ru-quic-ttl",
            Title = "Игровой UDP: 1 подделка RU-QUIC с TTL 5",
            ShortTitle = "Игровой UDP (TTL 5)",
            What = "Шлёт 1 поддельный пакет QUIC (lemana.pro) с фиксированным TTL 5 на первых двух пакетах игрового UDP (порты 1024–65535). Мягче, чем 10 повторов ACTIVE_GAME_UDP — подходит, когда ТСПУ режет игры после 25 пакетов (например, ошибка #5 в Fortnite).",
            Ports = GameFilter.Ports,
            OutRange = "--out-range=-n2",
            Payload = "--payload=all",
            Steps = [$"fake:blob={BlobRuQuic}:ip_ttl=5:ip6_ttl=5:repeats=1:payload=all"],
            RequiredBlobs = [new(BlobRuQuic, BlobRuQuicFile)],
            NeedsWideUdp = true,
        },
        new()
        {
            Id = "game-udp-stun",
            Title = "Подделка UDP пакетом STUN (stun2)",
            ShortTitle = "UDP STUN",
            What = "Шлёт 6 поддельных пакетов STUN (stun2) на игровых портах 1024–65535. Мягче, чем ACTIVE_GAME_UDP — полезно для голосовых чатов и P2P.",
            Ports = GameFilter.Ports,
            OutRange = "--out-range=-n4",
            Payload = "--payload=all",
            Steps = [$"fake:blob={GameFilter.BlobStun}:repeats=6:payload=all"],
            RequiredBlobs = [new(GameFilter.BlobStun, GameFilter.BlobStunFile)],
            NeedsWideUdp = true,
        },
        new()
        {
            Id = "udp-udplen",
            Title = "Увеличение UDP-пакетов (udplen)",
            ShortTitle = "UDP udplen",
            What = "Дописывает 2 байта к исходящим UDP-пакетам (от 64 байт) на портах 1024–65535. Помогает там, где DPI режет игровые пакеты по фиксированной длине.",
            Ports = GameFilter.Ports,
            OutRange = "--out-range=-n8",
            Payload = "--payload=all",
            Steps = ["udplen:increment=2:min=64"],
            NeedsWideUdp = true,
        },
        new()
        {
            Id = "udp-quic",
            Title = "QUIC / HTTP3 (порт 443)",
            ShortTitle = "QUIC / HTTP3",
            What = "Подделка рукопожатия QUIC Initial на UDP/443 (и QUIC v2 при наличии модуля в пресете) — для браузеров и клиентов на HTTP/3.",
            Ports = "443",
            OutRange = "--out-range=-n8",
            Payload = "--payload=quic_initial",
            Steps = [$"fake:blob={BlobQuic}:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=10"],
            RequiredBlobs = [new(BlobQuic, "@bin/quic_initial_www_google_com.bin")],
            OptionalQuicUpgrade = true,
        },
        new()
        {
            Id = PassId,
            Title = "Не трогать UDP (пропускать)",
            ShortTitle = "UDP не трогать",
            What = "Защищает весь UDP программы от секций пресета и глобального Game Filter (пустой щит без Lua), оставляя TCP в десинке.",
            Ports = "*",
            IsPass = true,
        },
    ];

    /// <summary>Находит UDP-рецепт по идентификатору без учёта регистра; <c>null</c> — не найден.</summary>
    public static UdpRecipe? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var trimmed = id.Trim();
        return All.FirstOrDefault(r => string.Equals(r.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Подключён ли в пресете модуль <c>nz-quic-upgrade.lua</c>.</summary>
    public static bool HasQuicUpgrade(ZapretPreset? preset) =>
        preset is not null && preset.GlobalArguments.Any(a =>
            a.StartsWith("--lua-init=", StringComparison.OrdinalIgnoreCase)
            && a.Contains(QuicUpgradeModule, StringComparison.OrdinalIgnoreCase));
}

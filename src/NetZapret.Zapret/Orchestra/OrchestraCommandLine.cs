using System.Globalization;
using System.Net;
using System.Text;
using NetZapret.Core;

namespace NetZapret.Zapret.Orchestra;

/// <summary>Входные параметры сборки командной строки <c>winws2</c> в режиме нативного C-оркестратора.</summary>
public sealed record OrchestraBuildOptions
{
    /// <summary>Корень каталога Zapret (<c>engines/zapret</c>, рабочий каталог процесса).</summary>
    public required string ZapretRoot { get; init; }

    /// <summary>Полный путь к базе знаний SQLite WAL (<c>config/orchestra/orchestra.db</c>).</summary>
    public required string DatabasePath { get; init; }

    /// <summary>Путь Windows Named Pipe (<c>\\.\pipe\nz-orchestra-&lt;pid&gt;</c>) либо файла событий; <c>null</c> — без потока событий.</summary>
    public string? EventsPipePath { get; init; }

    /// <summary>Файл заведомо заблокированных доменов (<c>skip_pass=</c>); <c>null</c> — не задавать.</summary>
    public string? SkipPassPath { get; init; }

    /// <summary>Файл адресов, закрытых по IP (<c>closed_ips=</c>); <c>null</c> — не задавать.</summary>
    public string? ClosedIpsPath { get; init; }

    /// <summary>Локальный файл подсказок порядка проб (<c>hints=</c>, без телеметрии); <c>null</c> — не задавать.</summary>
    public string? HintsPath { get; init; }

    /// <summary>Часть фильтра WinDivert для <c>WN_REDIRECT</c> (<c>--wf-raw-part=@...</c>); <c>null</c> — без подмены.</summary>
    public string? RedirectFilterPath { get; init; }

    /// <summary>Число успехов подряд для закрепления стратегии (1–10).</summary>
    public int LockSuccesses { get; init; } = OrchestraDefaults.DefaultLockSuccesses;

    /// <summary>Число неудач подряд для снятия автозакрепления (1–10).</summary>
    public int UnlockFails { get; init; } = OrchestraDefaults.DefaultUnlockFails;

    /// <summary>Уровень домена группировки знаний (<c>nld=2</c> как в Zapret GUI).</summary>
    public int Nld { get; init; } = OrchestraDefaults.DefaultNld;

    /// <summary>Правило программ для самого оркестратора (все / только выбранные / кроме выбранных).</summary>
    public OrchestraProgramsMode ProgramsMode { get; init; } = OrchestraProgramsMode.All;

    /// <summary>Список имён процессов для <see cref="ProgramsMode"/>.</summary>
    public IReadOnlyList<string>? Programs { get; init; }

    /// <summary>Временный файл <c>--applist</c> для <see cref="Programs"/> (пишется при <see cref="ProgramsMode"/> != All).</summary>
    public string? ProgramsAppListPath { get; init; }

    /// <summary>Поднимается ли рядом <c>sing-box</c> (туннель VPN или DNS-движок).</summary>
    public bool HasSingBox { get; init; }

    /// <summary>Путь к файлу <c>--applist</c> со строкой <c>sing-box.exe</c> (щит поверх оркестратора).</summary>
    public string? SingBoxShieldAppListPath { get; init; }

    /// <summary>Включён ли путь Cloudflare WARP (его узлам нужен фиксированный десинк выше щита <c>sing-box.exe</c>).</summary>
    public bool WarpEnabled { get; init; }

    /// <summary>Включать ли широкие пулы <c>unknown</c> (игровой UDP 1024–65535) и <c>tcp_other</c> (TCP 444–65535).</summary>
    public bool IncludeGameUdp { get; init; }

    /// <summary>
    /// Закреплять поверх пулов оркестратора (Слой 4.5) проверенные лёгкие секции YouTube QUIC,
    /// Discord QUIC и голоса Discord/STUN UDP для мгновенного старта с первого пакета без прогрева.
    /// По умолчанию включено (по результатам A/B-замера B4 02.01.2027).
    /// </summary>
    public bool PinMediaUdp { get; init; } = true;

    /// <summary>
    /// Включать ли пул <c>dns</c> (UDP 53 — отбрасывание поддельных ответов провайдера).
    /// Имеет смысл только при выключенном DNS-движке <c>sing-box</c> (<c>!HasSingBox</c>).
    /// </summary>
    public bool IncludeDnsPool { get; init; }

    /// <summary>Торрент-клиенты для параметра <c>torrent_apps=</c>; <c>null</c> — список по умолчанию.</summary>
    public IReadOnlyList<string>? TorrentApps { get; init; }

    /// <summary>Доменный щит «не трогать» (<c>runtime/desync-exclude.txt</c>).</summary>
    public string? ExcludeList { get; init; }

    /// <summary>Дыры в щите (<c>runtime/desync-keep.txt</c>).</summary>
    public string? KeepList { get; init; }

    /// <summary>Свои доменные профили из «Маршрутов» (включая <see cref="DohDesync"/>).</summary>
    public IReadOnlyList<OwnDesyncProfile>? OwnProfiles { get; init; }

    /// <summary>Правила десинка по процессам (<c>--applist</c>).</summary>
    public ProcessDesyncConfig? ProcessDesync { get; init; }

    /// <summary>Правила десинка по спискам адресов (<c>--ipset</c>).</summary>
    public IpSetDesyncConfig? IpSetDesync { get; init; }

    /// <summary>Фиксированный профиль десинка TCP-серверов VPN (если включён <c>TunnelServerDesync</c>).</summary>
    public TunnelServerDesyncProfile? TunnelServerDesync { get; init; }

    /// <summary>IP-адреса серверов туннеля для исключения в <see cref="TunnelCapture"/>.</summary>
    public IReadOnlyList<IPAddress>? TunnelServers { get; init; }

    /// <summary>Диапазон подменных адресов FakeIP (<c>198.18.0.0/15</c>).</summary>
    public string? TunnelFakeRange { get; init; }

    /// <summary>Сети, UDP к которым выводится из WinDivert (<see cref="UdpOffDesync"/>, Riot).</summary>
    public IReadOnlyList<string>? UdpOff { get; init; }

    /// <summary>Адреса адаптера TUN (<c>172.19.0.1</c> и др.).</summary>
    public IReadOnlyList<IPAddress>? TunAddresses { get; init; }

    /// <summary>Виртуальные локалки Radmin/Hamachi.</summary>
    public IReadOnlyList<string>? VirtualLans { get; init; }
}

/// <summary>
/// Собирает полную командную строку <c>winws2.exe</c> для работы нативного C-оркестратора
/// поверх всех слоёв маршрутизации NetZapret (VPN, щиты, программы, ручные рецепты).
/// </summary>
/// <remarks>
/// <para>
/// Слои профилей (first-match, сверху вниз):
/// </para>
/// <list type="number">
///   <item>Слой 0: <c>TunnelServerDesync</c> (если включён — TCP-серверы VPN фиксированным рецептом).</item>
///   <item>Слой 1: <c>Cloudflare WARP</c> (если включён WARP) и <c>DohDesync</c> (прямой DoH <c>sing-box</c>).</item>
///   <item>Слой 2: программные щиты — <c>sing-box.exe</c> (защищает 41-й..N-й серверы VPN сверх лимита 40 в <c>TunnelCapture</c>),
///     программы «Напрямую» и транспортные службы модов, программные/адресные UDP-щиты.</item>
///   <item>Слой 3: доменный щит <c>NetZapret: не трогать</c> (<c>desync-exclude.txt</c> минус <c>desync-keep.txt</c>).</item>
///   <item>Слой 4: явные ручные рецепты пользователя из «Маршрутов» (домены, программы, списки адресов).</item>
///   <item>Слой 5: пулы нативного C-оркестратора (<c>tls</c>, <c>http</c>, <c>quic</c>, <c>discord</c>, <c>stun</c>,
///     <c>mtproto</c>, а при включении — <c>unknown</c>, <c>tcp_other</c> и <c>dns</c>).</item>
/// </list>
/// </remarks>
public static class OrchestraCommandLine
{
    /// <summary>Имя списка процессов <c>sing-box.exe</c> для защиты VPN от оркестратора.</summary>
    public const string SingBoxShieldAppListName = "nz_app_singbox";

    /// <summary>Имя списка процессов правила «Только выбранные программы» оркестратора.</summary>
    public const string OrchestraOnlyAppListName = "nz_orch_only";

    /// <summary>Имя списка процессов правила «Все, кроме выбранных программ» оркестратора.</summary>
    public const string OrchestraSkipAppListName = "nz_orch_skip";

    /// <summary>Публичные адреса конечных точек Cloudflare WARP (выводить из десинка нельзя — см. tunnel.md).</summary>
    private const string WarpEndpointsIpSet = "162.159.198.1,162.159.198.2,2606:4700:d0::a29f:c601,2606:4700:d0::a29f:c602";

    /// <summary>
    /// Списки заведомо заблокированных доменов для стартового <c>skip_pass</c>
    /// (по аналогии с <c>KNOWN_BLOCKED_LISTS</c> в Zapret GUI — <c>pass</c> пробуется последним, а не запрещается).
    /// </summary>
    private static readonly string[] DefaultSkipPassLists =
    [
        "youtube.txt",
        "youtube-media.txt",
        "discord.txt",
        "discord-api.txt",
        "discord-images.txt",
        "discord-media.txt",
        "discord-updates.txt",
        "instagram.txt",
        "twitter.txt",
        "facebook.txt",
        "twitch.txt",
        "tiktok.txt",
        "whatsapp.txt",
        "telegram.txt",
        "soundcloud.txt",
        "rutracker.txt",
        "patreon.txt",
        "medium.txt",
        "bluesky.txt",
        "roblox.txt",
        "linkedin.txt",
        "signal.txt",
        "ntcparty.txt",
        "spotify.txt",
    ];

    /// <summary>
    /// Готовит служебные файлы оркестратора на диске перед запуском <c>winws2</c>:
    /// <c>singbox-shield.txt</c>, <c>skip-pass.txt</c>, <c>closed-ips.txt</c> и папку базы.
    /// </summary>
    public static (string DatabasePath, string SingBoxShieldPath, string SkipPassPath, string ClosedIpsPath) PrepareFiles(
        string? databasePath = null,
        string? runtimeDir = null,
        string? listsDirectory = null)
    {
        var dbPath = Path.GetFullPath(databasePath ?? OrchestraDefaults.DatabasePath);
        var rtDir = Path.GetFullPath(runtimeDir ?? OrchestraDefaults.RuntimeDirectory);

        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        Directory.CreateDirectory(rtDir);

        var singBoxPath = Path.Combine(rtDir, "singbox-shield.txt");
        AtomicFile.WriteAllText(singBoxPath, "sing-box.exe" + Environment.NewLine);

        var skipPassPath = Path.Combine(rtDir, "skip-pass.txt");
        WriteSkipPassFile(skipPassPath, listsDirectory ?? AppPaths.ConfigPath("lists"));

        var closedIpsPath = Path.Combine(rtDir, "closed-ips.txt");
        if (!File.Exists(closedIpsPath))
            AtomicFile.WriteAllText(closedIpsPath, string.Empty);

        return (dbPath, singBoxPath, skipPassPath, closedIpsPath);
    }

    /// <summary>
    /// Экранирует путь для значения параметра внутри <c>--lua-desync=orchestra:key=value</c>:
    /// прямые слэши + экранирование двоеточия диска (<c>C:/...</c> → <c>C\:/...</c>), потому что
    /// двоеточие разделяет аргументы Lua-функции (проверено <c>winws2 --dry-run</c>).
    /// </summary>
    public static string EscapeLuaArgPath(string path) =>
        EscapeLuaArgValue(path);

    /// <summary>
    /// Экранирует произвольное значение параметра <c>orchestra:key=value</c> по правилам парсера
    /// <c>zapret2-fork</c> (<c>native_pool.py:lua_arg_value</c>): обратные слэши → прямые,
    /// двоеточие → <c>\:</c>, запрет запятой и апострофа.
    /// </summary>
    public static string EscapeLuaArgValue(string value)
    {
        var text = value.Replace('\\', '/').Replace(",", string.Empty).Replace("'", string.Empty);
        return text.Replace(":", @"\:");
    }

    /// <summary>
    /// Возвращает синтетический <see cref="ZapretPreset"/> с теми же Lua-модулями и образцами пакетов,
    /// которые загружает <see cref="Build"/>. Нужен <c>TunnelConfig</c> для проверки и разрешения
    /// ручных рецептов из «Маршрутов», <c>DohDesync</c> и <c>TunnelServerDesync</c> без опоры на файл пресета.
    /// </summary>
    public static ZapretPreset CreateSyntheticPreset(string zapretRoot)
    {
        var globals = new List<string>();
        AppendLuaModules(globals, zapretRoot, includeOrchestraStub: false);
        AppendBlobs(globals, zapretRoot);

        return new ZapretPreset
        {
            Name = "Оркестратор",
            FilePath = string.Empty,
            GlobalArguments = globals,
            Sections = [],
        };
    }

    private static void AppendLuaModules(List<string> args, string root, bool includeOrchestraStub)
    {
        args.Add("--lua-init=@lua/zapret-lib.lua");
        args.Add("--lua-init=@lua/zapret-antidpi.lua");

        string[] optional =
        [
            "zapret-auto.lua",
            "custom_funcs.lua",
            "zapret-multishake.lua",
            "nz-quic-upgrade.lua",
            "nz-video.lua",
        ];

        foreach (var module in optional)
        {
            if (File.Exists(Path.Combine(root, "lua", module)))
                args.Add($"--lua-init=@lua/{module}");
        }

        if (includeOrchestraStub)
            args.Add("--lua-init=orchestra=function()end");
    }

    private static void AppendBlobs(List<string> args, string root)
    {
        foreach (var blob in OrchestraCatalog.Blobs)
        {
            if (blob.RelativeFile is null || File.Exists(Path.Combine(root, blob.RelativeFile.Replace('/', Path.DirectorySeparatorChar))))
                args.Add($"--blob={blob.Name}:{blob.Spec}");
        }
    }

    /// <summary>Собирает список аргументов запуска <c>winws2.exe</c>.</summary>
    public static List<string> Build(OrchestraBuildOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var args = new List<string>(256);
        var root = options.ZapretRoot;
        bool includeDnsPool = options.IncludeDnsPool && !options.HasSingBox;

        // 1. Глобальные Lua-модули и заглушка orchestra=function()end для парсера bol-van
        //    (реальное исполнение перехватывается нативным C-оркестратором winws2).
        AppendLuaModules(args, root, includeOrchestraStub: true);

        // 2. Conntrack и кэш имён по IP (критично для syndata на SYN — см. circular-config.txt).
        args.Add("--ctrack-disable=0");
        args.Add($"--ctrack-timeouts={WinwsOptimizer.DefaultConntrackTimeouts}");
        args.Add("--ipcache-lifetime=8400");
        args.Add("--ipcache-hostname=1");

        // 3. Фильтры WinDivert:
        //    - TCP: исходящие + входящие (входящие данные в v1.0.9-386 идут через sniff-хэндл split.c).
        //    - UDP: при IncludeGameUdp=false перехватываются только QUIC 443 и порты голоса + L7 raw parts;
        //      при IncludeGameUdp=true — все порты кроме DHCP 67-68, NetBIOS 137-138, DHCPv6 546-547,
        //      SSDP 1900, mDNS 5353, LLMNR 5355 (и без 53, когда работает DNS-движок sing-box).
        var tcpPorts = BuildTcpCapturePorts(options);
        args.Add($"--wf-tcp-out={tcpPorts}");
        args.Add($"--wf-tcp-in={tcpPorts}");

        var udpPorts = BuildUdpCapturePorts(options.IncludeGameUdp, includeDnsPool);
        args.Add($"--wf-udp-out={udpPorts}");
        args.Add($"--wf-udp-in={udpPorts}");

        // При широком игровом UDP (443,1024-65535) все порты QUIC/Discord/STUN/игр уже покрыты
        // самим --wf-udp-out/in; дублирующие --wf-raw-part раздували BPF-фильтр свыше лимита
        // WinDivert (255 инструкций) и вызывали error 87 на втором sniff-хэндле split.c (замер B5 02.01.2027).
        if (!options.IncludeGameUdp)
        {
            AddRawPartIfPresent(args, root, "windivert_part.quic_bidirectional.txt");
            AddRawPartIfPresent(args, root, "windivert_part.discord_bidirectional.txt");
            AddRawPartIfPresent(args, root, "windivert_part.stun_bidirectional.txt");
        }

        // Подмена проверенных закрытых по IP адресов (WN_REDIRECT): добираем их ответы целиком.
        if (!string.IsNullOrWhiteSpace(options.RedirectFilterPath) && HasEntries(options.RedirectFilterPath))
            args.Add($"--wf-raw-part=@{Forward(Path.GetFullPath(options.RedirectFilterPath))}");

        // 4. Образцы пакетов (--blob=), присутствующие на диске.
        AppendBlobs(args, root);

        // 5. Разбор списков процессов и ручных профилей.
        bool hasTunnelServerDesync = options.TunnelServerDesync is { Steps.Count: > 0, Ports.Count: > 0 }
            && HasEntries(options.TunnelServerDesync.IpSetPath);
        bool tunnelServerAppList = hasTunnelServerDesync
            && HasEntries(options.TunnelServerDesync!.SingBoxAppListPath);

        bool useSingBoxShield = options.HasSingBox && HasEntries(options.SingBoxShieldAppListPath);
        bool processDirect = options.ProcessDesync is { HasAny: true } && HasEntries(options.ProcessDesync.DirectAppListPath);

        var processPass = new List<(string ListName, ProcessDesyncProfile Profile)>();
        var processActive = new List<(string ListName, ProcessDesyncProfile Profile)>();
        var processUdpPass = new List<(string ListName, ProcessUdpDesyncProfile Profile)>();
        var processUdpActive = new List<(string ListName, ProcessUdpDesyncProfile Profile)>();

        if (options.ProcessDesync is { HasAny: true })
        {
            int pIdx = 0, aIdx = 0, upIdx = 0, uaIdx = 0;

            foreach (var p in options.ProcessDesync.Profiles)
            {
                if (p.Steps.Count == 0 || !HasEntries(p.AppListPath))
                    continue;

                if (RecipeCatalog.IsPass(p.Steps))
                    processPass.Add(($"nz_app_p{pIdx++}", p));
                else
                    processActive.Add(($"nz_app_r{aIdx++}", p));
            }

            foreach (var u in options.ProcessDesync.UdpProfiles)
            {
                if (!HasEntries(u.AppListPath))
                    continue;

                if (u.IsPass)
                    processUdpPass.Add(($"nz_app_up{upIdx++}", u));
                else if (u.IsGameFilterTcp || u.Steps.Count > 0)
                    processUdpActive.Add(($"nz_app_u{uaIdx++}", u));
            }
        }

        // Глобальные объявления --applist=@file.
        if (tunnelServerAppList)
            args.Add($"--applist={TunnelServerDesync.AppListName}:@{Forward(options.TunnelServerDesync!.SingBoxAppListPath!)}");

        if (useSingBoxShield)
            args.Add($"--applist={SingBoxShieldAppListName}:@{Forward(options.SingBoxShieldAppListPath!)}");

        if (processDirect)
            args.Add($"--applist=nz_app_direct:@{Forward(options.ProcessDesync!.DirectAppListPath!)}");

        foreach (var (listName, profile) in processPass)
            args.Add($"--applist={listName}:@{Forward(profile.AppListPath)}");

        foreach (var (listName, profile) in processUdpPass)
            args.Add($"--applist={listName}:@{Forward(profile.AppListPath)}");

        foreach (var (listName, profile) in processActive)
            args.Add($"--applist={listName}:@{Forward(profile.AppListPath)}");

        foreach (var (listName, profile) in processUdpActive)
            args.Add($"--applist={listName}:@{Forward(profile.AppListPath)}");

        // Правило программ самого оркестратора (как «Настройки оркестратора → Программы» в Zapret GUI).
        var orchPrograms = OrchestraDefaults.NormalizeProgramNames(options.Programs);
        bool hasOrchProgramRule = options.ProgramsMode != OrchestraProgramsMode.All && orchPrograms.Count > 0;
        string? orchProgramListName = null;
        if (hasOrchProgramRule)
        {
            orchProgramListName = options.ProgramsMode == OrchestraProgramsMode.Only
                ? OrchestraOnlyAppListName
                : OrchestraSkipAppListName;

            if (!string.IsNullOrWhiteSpace(options.ProgramsAppListPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.ProgramsAppListPath))!);
                AtomicFile.WriteAllText(options.ProgramsAppListPath, string.Join(Environment.NewLine, orchPrograms) + Environment.NewLine);
                args.Add($"--applist={orchProgramListName}:@{Forward(Path.GetFullPath(options.ProgramsAppListPath))}");
            }
            else
            {
                args.Add($"--applist={orchProgramListName}:{string.Join(',', orchPrograms)}");
            }
        }

        // Разделяем доменные профили на DohDesync (идёт в Слой 1 до щита sing-box), pass и обычные ручные рецепты.
        OwnDesyncProfile? dohProfile = null;
        var ownPass = new List<OwnDesyncProfile>();
        var ownActive = new List<OwnDesyncProfile>();

        foreach (var profile in options.OwnProfiles ?? [])
        {
            if (profile.Steps.Count == 0 || string.IsNullOrWhiteSpace(profile.HostListPath) || !HasEntries(profile.HostListPath))
                continue;

            if (string.Equals(profile.Name, DohDesync.ProfileName, StringComparison.OrdinalIgnoreCase))
            {
                dohProfile = profile;
                continue;
            }

            if (RecipeCatalog.IsPass(profile.Steps))
                ownPass.Add(profile);
            else
                ownActive.Add(profile);
        }

        var ipSetPass = new List<IpSetDesyncProfile>();
        var ipSetActive = new List<IpSetDesyncProfile>();
        var ipSetUdpPass = new List<IpSetUdpDesyncProfile>();
        var ipSetUdpActive = new List<IpSetUdpDesyncProfile>();

        if (options.IpSetDesync is { HasAny: true })
        {
            foreach (var p in options.IpSetDesync.Profiles)
            {
                if (p.Steps.Count == 0 || !HasEntries(p.IpSetPath))
                    continue;

                if (RecipeCatalog.IsPass(p.Steps))
                    ipSetPass.Add(p);
                else
                    ipSetActive.Add(p);
            }

            foreach (var u in options.IpSetDesync.UdpProfiles)
            {
                if (!HasEntries(u.IpSetPath))
                    continue;

                if (u.IsPass)
                    ipSetUdpPass.Add(u);
                else if (u.IsGameFilterTcp || u.Steps.Count > 0)
                    ipSetUdpActive.Add(u);
            }
        }

        bool emittedProfile = false;
        void StartProfile()
        {
            if (emittedProfile)
                args.Add("--new");
            emittedProfile = true;
        }

        // ==================== СЛОЙ 0: Десинк серверов VPN ====================
        if (hasTunnelServerDesync)
        {
            args.AddRange(TunnelServerDesync.BuildProfile(options.TunnelServerDesync!, tunnelServerAppList, leadingNew: emittedProfile));
            emittedProfile = true;
        }

        // ==================== СЛОЙ 1: WARP и прямой DoH sing-box ====================
        if (options.WarpEnabled && options.HasSingBox)
        {
            StartProfile();
            args.Add("--name=NetZapret: Cloudflare WARP");
            args.Add("--filter-tcp=443");
            if (useSingBoxShield)
                args.Add($"--filter-applist={SingBoxShieldAppListName}");
            args.Add($"--ipset-ip={WarpEndpointsIpSet}");
            args.Add("--out-range=-d8");
            args.Add("--lua-desync=multisplit:pos=1:seqovl=568:seqovl_pattern=tls_4pda");
        }

        if (dohProfile is not null)
        {
            StartProfile();
            args.Add($"--name=NetZapret: {dohProfile.Name}");
            args.Add("--filter-tcp=" + (string.IsNullOrWhiteSpace(dohProfile.Ports) ? "443" : dohProfile.Ports));
            if (useSingBoxShield)
                args.Add($"--filter-applist={SingBoxShieldAppListName}");
            args.Add($"--hostlist={Forward(dohProfile.HostListPath)}");
            args.Add("--out-range=-d8");
            foreach (var step in dohProfile.Steps)
                args.Add($"--lua-desync={step}");
        }

        // ==================== СЛОЙ 2: Программные и служебные щиты ====================
        if (useSingBoxShield)
        {
            StartProfile();
            args.Add("--name=NetZapret: sing-box мимо оркестратора");
            args.Add($"--filter-applist={SingBoxShieldAppListName}");
        }

        if (processDirect)
        {
            StartProfile();
            args.Add("--name=NetZapret: программы напрямую");
            args.Add("--filter-applist=nz_app_direct");
        }

        foreach (var (listName, profile) in processPass)
        {
            StartProfile();
            args.Add($"--name=NetZapret: программа ({profile.Name})");
            args.Add("--filter-tcp=*");
            args.Add($"--filter-applist={listName}");
        }

        foreach (var (listName, _) in processUdpPass)
        {
            StartProfile();
            args.Add("--name=NetZapret: программа UDP не трогать");
            args.Add("--filter-udp=*");
            args.Add($"--filter-applist={listName}");
        }

        foreach (var udpPass in ipSetUdpPass)
        {
            StartProfile();
            args.Add("--name=NetZapret: адреса UDP не трогать");
            args.Add("--filter-udp=*");
            args.Add($"--ipset={Forward(udpPass.IpSetPath)}");
        }

        // ==================== СЛОЙ 3: Доменный щит («Напрямую» и пины посредников) ====================
        bool shielded = HasEntries(options.ExcludeList);
        if (shielded)
        {
            StartProfile();
            args.Add("--name=NetZapret: не трогать");
            args.Add("--filter-tcp=*");
            args.Add("--filter-udp=443");
            args.Add($"--hostlist={Forward(options.ExcludeList!)}");
            if (HasEntries(options.KeepList))
                args.Add($"--hostlist-exclude={Forward(options.KeepList!)}");
            args.Add("--out-range=-d8");
            args.Add("--lua-desync=pass");
        }

        // ==================== СЛОЙ 4: Явные ручные рецепты из «Маршрутов» ====================
        string? ruIpsetRel = ResolveRuIpsetRel(root);
        bool useExcludeIpset = File.Exists(Path.Combine(root, "lists", "ipset-exclude.txt"));

        foreach (var profile in ownPass)
        {
            StartProfile();
            args.Add($"--name=NetZapret: {profile.Name}");
            args.Add("--filter-tcp=*");
            args.Add("--filter-udp=443");
            args.Add($"--hostlist={Forward(profile.HostListPath)}");
            args.Add("--out-range=-d8");
            args.Add("--lua-desync=pass");
        }

        foreach (var profile in ownActive)
        {
            StartProfile();
            args.Add($"--name=NetZapret: {profile.Name}");
            args.Add("--filter-tcp=" + (string.IsNullOrWhiteSpace(profile.Ports) ? PresetPorts.Default : profile.Ports));
            args.Add($"--hostlist={Forward(profile.HostListPath)}");
            args.Add("--out-range=-d8");
            foreach (var step in profile.Steps)
                args.Add($"--lua-desync={step}");
        }

        foreach (var (listName, profile) in processActive)
        {
            StartProfile();
            args.Add($"--name=NetZapret: программа ({profile.Name})");
            args.Add("--filter-tcp=*");
            args.Add($"--filter-applist={listName}");
            if (ruIpsetRel is not null)
                args.Add($"--ipset-exclude={ruIpsetRel}");
            args.Add("--out-range=-d8");
            foreach (var step in profile.Steps)
                args.Add($"--lua-desync={step}");
        }

        foreach (var (listName, udpProfile) in processUdpActive)
        {
            StartProfile();
            args.Add($"--name=NetZapret: программа ({udpProfile.Name})");
            args.Add(udpProfile.IsGameFilterTcp ? $"--filter-tcp={udpProfile.Ports}" : $"--filter-udp={udpProfile.Ports}");
            args.Add($"--filter-applist={listName}");
            if (useExcludeIpset)
                args.Add("--ipset-exclude=lists/ipset-exclude.txt");
            if (ruIpsetRel is not null)
                args.Add($"--ipset-exclude={ruIpsetRel}");
            if (!string.IsNullOrWhiteSpace(udpProfile.OutRange))
                args.Add(udpProfile.OutRange);
            if (udpProfile.IsGameFilterTcp)
            {
                args.AddRange(GameFilter.TcpSteps);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(udpProfile.Payload))
                    args.Add(udpProfile.Payload);
                foreach (var step in udpProfile.Steps)
                    args.Add($"--lua-desync={step}");
            }
        }

        foreach (var profile in ipSetPass)
        {
            StartProfile();
            args.Add($"--name=NetZapret: адреса ({profile.Name})");
            args.Add("--filter-tcp=*");
            args.Add($"--ipset={Forward(profile.IpSetPath)}");
        }

        foreach (var profile in ipSetActive)
        {
            StartProfile();
            args.Add($"--name=NetZapret: адреса ({profile.Name})");
            args.Add("--filter-tcp=*");
            args.Add($"--ipset={Forward(profile.IpSetPath)}");
            if (useExcludeIpset)
                args.Add("--ipset-exclude=lists/ipset-exclude.txt");
            if (ruIpsetRel is not null)
                args.Add($"--ipset-exclude={ruIpsetRel}");
            args.Add("--out-range=-d8");
            foreach (var step in profile.Steps)
                args.Add($"--lua-desync={step}");
        }

        foreach (var udpProfile in ipSetUdpActive)
        {
            StartProfile();
            args.Add($"--name=NetZapret: адреса ({udpProfile.Name})");
            args.Add(udpProfile.IsGameFilterTcp ? $"--filter-tcp={udpProfile.Ports}" : $"--filter-udp={udpProfile.Ports}");
            args.Add($"--ipset={Forward(udpProfile.IpSetPath)}");
            if (useExcludeIpset)
                args.Add("--ipset-exclude=lists/ipset-exclude.txt");
            if (ruIpsetRel is not null)
                args.Add($"--ipset-exclude={ruIpsetRel}");
            if (!string.IsNullOrWhiteSpace(udpProfile.OutRange))
                args.Add(udpProfile.OutRange);
            if (udpProfile.IsGameFilterTcp)
            {
                args.AddRange(GameFilter.TcpSteps);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(udpProfile.Payload))
                    args.Add(udpProfile.Payload);
                foreach (var step in udpProfile.Steps)
                    args.Add($"--lua-desync={step}");
            }
        }

        if (processUdpActive.Count > 0 || ipSetUdpActive.Count > 0)
        {
            GameFilter.EnsureModulesAndBlobs(
                args,
                processUdpActive.SelectMany(p => p.Profile.RequiredBlobs)
                    .Concat(ipSetUdpActive.SelectMany(p => p.RequiredBlobs)));
        }

        // ==================== СЛОЙ 4.2: Правило программ оркестратора ====================
        // Стоит ПОСЛЕ щитов VPN/sing-box (Слой 1–2) и явных ручных рецептов (Слой 4),
        // чтобы фильтр программ оркестратора никогда не ломал туннель, WARP или прямой DoH.
        if (hasOrchProgramRule && orchProgramListName is not null)
        {
            StartProfile();
            args.Add("--name=NetZapret: оркестратор — программы без обхода");
            args.Add($"--filter-applist={orchProgramListName}");
            if (options.ProgramsMode == OrchestraProgramsMode.Only)
            {
                args.Add("--filter-applist-neg");
                StartProfile();
                args.Add("--name=NetZapret: оркестратор — неузнанные программы без обхода");
                args.Add("--filter-app-status=unknown");
            }
        }

        // ==================== СЛОЙ 4.5: Быстрый старт YouTube QUIC и голоса Discord ====================
        // Замер A/B 02.01.2027 (B4 vs B1–B3): закрепление лёгких UDP-секций поверх пулов оркестратора
        // снимает задержку прогрева на чувствительных к первой попытке YouTube QUIC и голосе Discord
        // (i.ytimg.com QUIC 3/3, Discord 16/16 TLS + 9/9 QUIC + UDP 79 мс, 31/38 сайтов, 107,3 Мбит/с CF).
        bool pinnedVoiceUdp = false;
        if (options.PinMediaUdp)
        {
            string? quicBlob = File.Exists(Path.Combine(root, "bin", "nz-quic_initial_www_google_com_2.bin"))
                ? "quic_google2"
                : File.Exists(Path.Combine(root, "bin", "quic_initial_www_google_com.bin"))
                    ? "quic_google"
                    : null;
            bool hasQuicUpgrade = File.Exists(Path.Combine(root, "lua", "nz-quic-upgrade.lua"));

            if (quicBlob is not null)
            {
                string? ytList = ResolveHostlistRel(root, "nz-youtube.txt", "youtube.txt");
                if (ytList is not null)
                {
                    StartProfile();
                    args.Add("--name=NetZapret: оркестратор — быстрый YouTube QUIC");
                    args.Add("--filter-udp=443");
                    args.Add("--filter-l7=quic");
                    args.Add($"--hostlist={ytList}");
                    args.Add("--out-range=-n4");
                    args.Add("--payload=quic_initial");
                    args.Add($"--lua-desync=fake:blob={quicBlob}:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all:out_range=-n2");
                    if (hasQuicUpgrade)
                        args.Add("--lua-desync=quic_upgrade");
                }

                string? dcList = ResolveHostlistRel(root, "nz-discord.txt", "discord.txt");
                if (dcList is not null)
                {
                    StartProfile();
                    args.Add("--name=NetZapret: оркестратор — быстрый Discord QUIC");
                    args.Add("--filter-udp=443");
                    args.Add("--filter-l7=quic");
                    args.Add($"--hostlist={dcList}");
                    args.Add("--out-range=-n4");
                    args.Add("--payload=quic_initial");
                    args.Add($"--lua-desync=fake:blob={quicBlob}:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:payload=all:out_range=-n2");
                    if (hasQuicUpgrade)
                        args.Add("--lua-desync=quic_upgrade");
                }
            }

            // Замер 02.01.2027 (живой A/B/A по 5 STUN-серверам и браузерному Discord WebRTC):
            // stun2.bin и stun.bin сами несут заголовок STUN (0x2112A442), а на первом UDP-пакете
            // ip_autottl ещё не знает incoming_ttl и шлёт подделки с полным TTL — браузерный STUN
            // падал в 0/6 (Cloudflare/Azure) с stun2 и 0/12 с stun.bin, тогда как ACTIVE_DISCORD_UDP
            // прошёл 15/15 по всем STUN-серверам и 2/2 по Discord IP Discovery (104.29.x и 35.217.x).
            string? voiceBlob = File.Exists(Path.Combine(root, "bin", "ACTIVE_DISCORD_UDP.bin"))
                ? "active_discord"
                : File.Exists(Path.Combine(root, "bin", "quic_initial_www_google_com.bin"))
                    ? "quic_google"
                    : File.Exists(Path.Combine(root, "bin", "stun2.bin"))
                        ? "stun2"
                        : File.Exists(Path.Combine(root, "bin", "stun.bin"))
                            ? "stun_pat"
                            : null;
            if (voiceBlob is not null)
            {
                StartProfile();
                args.Add("--name=NetZapret: оркестратор — быстрый голос Discord и STUN");
                args.Add("--filter-l7=discord,stun");
                args.Add("--out-range=-n8");
                args.Add("--payload=discord_ip_discovery,stun");
                args.Add($"--lua-desync=fake:blob={voiceBlob}:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:repeats=6:out_range=-n8");
                pinnedVoiceUdp = true;
            }
        }

        // ==================== СЛОЙ 5: Пулы нативного C-оркестратора ====================
        string? homeIpsetRel = File.Exists(Path.Combine(root, "lists", "ipset-ru-white.txt"))
            ? "lists/ipset-ru-white.txt"
            : ruIpsetRel;

        string escapedDb = EscapeLuaArgPath(Path.GetFullPath(options.DatabasePath));
        string? escapedPipe = string.IsNullOrWhiteSpace(options.EventsPipePath)
            ? null
            : EscapeLuaArgValue(options.EventsPipePath.Trim());
        string? escapedSkipPass = HasEntries(options.SkipPassPath)
            ? EscapeLuaArgPath(Path.GetFullPath(options.SkipPassPath!))
            : null;
        // Путь closed_ips передаётся всегда, когда задан: winws2 следит за файлом и перечитывает
        // его на лету, как только координатор запишет туда закрытый по IP адрес.
        string? escapedClosedIps = !string.IsNullOrWhiteSpace(options.ClosedIpsPath)
            ? EscapeLuaArgPath(Path.GetFullPath(options.ClosedIpsPath))
            : null;
        string? escapedHints = !string.IsNullOrWhiteSpace(options.HintsPath) && File.Exists(options.HintsPath)
            ? EscapeLuaArgPath(Path.GetFullPath(options.HintsPath))
            : null;
        // В zapret2-fork (orch_engine.c / orchestra_runner.py) списки quiet_apps и torrent_apps
        // разделяются строго знаком «+» (запятая запрещена в значениях аргументов orchestra).
        string quietApps = string.Join('+', OrchestraDefaults.QuietApps);
        var torrents = OrchestraDefaults.EffectiveTorrentApps(options.TorrentApps);
        string? torrentApps = torrents.Count > 0 ? string.Join('+', torrents) : null;

        int lockSuccesses = OrchestraDefaults.ClampLockSuccesses(options.LockSuccesses);
        int unlockFails = OrchestraDefaults.ClampUnlockFails(options.UnlockFails);
        int nld = Math.Clamp(options.Nld <= 0 ? OrchestraDefaults.DefaultNld : options.Nld, 2, 4);

        string BuildOrchCall(
            string poolKey,
            int poolLockSuccesses,
            int poolUnlockFails,
            int poolNld,
            bool useSkipPass,
            bool useHomeIpset,
            string? extra = null)
        {
            var sb = new StringBuilder();
            sb.Append("--lua-desync=orchestra:key=").Append(poolKey);
            sb.Append(":db=").Append(escapedDb);

            if (escapedPipe is not null)
                sb.Append(":events=").Append(escapedPipe);

            sb.Append(":lock_successes=").Append(poolLockSuccesses.ToString(CultureInfo.InvariantCulture));
            sb.Append(":unlock_fails=").Append(poolUnlockFails.ToString(CultureInfo.InvariantCulture));
            sb.Append(":nld=").Append(poolNld.ToString(CultureInfo.InvariantCulture));

            if (useHomeIpset && homeIpsetRel is not null)
                sb.Append(":home_ipset=").Append(homeIpsetRel);

            if (useSkipPass && escapedSkipPass is not null)
                sb.Append(":skip_pass=").Append(escapedSkipPass);

            if (escapedClosedIps is not null)
                sb.Append(":closed_ips=").Append(escapedClosedIps);

            if (escapedHints is not null)
                sb.Append(":hints=").Append(escapedHints);

            if (quietApps.Length > 0)
                sb.Append(":quiet_apps=").Append(quietApps);

            if (torrentApps is not null)
                sb.Append(":torrent_apps=").Append(torrentApps);

            if (!string.IsNullOrWhiteSpace(extra))
                sb.Append(':').Append(extra);

            return sb.ToString();
        }

        void EmitPool(
            string poolKey,
            string displayName,
            IEnumerable<string> filters,
            string inRange,
            string outRange,
            string orchCall,
            string? payload = null)
        {
            var strategies = OrchestraCatalog.ForPool(poolKey, root);
            if (strategies.Count == 0)
                return;

            StartProfile();
            args.Add($"--name=NetZapret: оркестратор ({displayName})");
            args.AddRange(filters);
            args.Add(inRange);
            args.Add(outRange);
            args.Add(orchCall);

            if (!string.IsNullOrWhiteSpace(payload))
                args.Add(payload);

            foreach (var strategy in strategies)
            {
                foreach (var step in strategy.Steps)
                    args.Add($"--lua-desync={step}:strategy={strategy.Id}:stier={strategy.Tier}");
            }
        }

        // 5.1. TLS (HTTPS 443): nld=2 (регистрируемый домен) и настраиваемые lock_successes/unlock_fails.
        EmitPool(
            OrchestraCatalog.PoolTls,
            "TLS",
            ["--filter-tcp=443"],
            "--in-range=-d1000",
            "--out-range=-d10",
            BuildOrchCall(OrchestraCatalog.PoolTls, lockSuccesses, unlockFails, nld, useSkipPass: true, useHomeIpset: true));

        // 5.2. HTTP (порт 80)
        EmitPool(
            OrchestraCatalog.PoolHttp,
            "HTTP",
            ["--filter-l7=http", "--filter-tcp=80"],
            "--in-range=-d1000",
            "--out-range=-d10",
            BuildOrchCall(OrchestraCatalog.PoolHttp, lockSuccesses, unlockFails, nld, useSkipPass: true, useHomeIpset: true),
            "--payload=http_req");

        // 5.3. QUIC (UDP 443)
        EmitPool(
            OrchestraCatalog.PoolQuic,
            "QUIC",
            ["--filter-l7=quic", "--filter-udp=443"],
            "--in-range=-d100",
            "--out-range=-d100",
            BuildOrchCall(OrchestraCatalog.PoolQuic, lockSuccesses, unlockFails, nld, useSkipPass: true, useHomeIpset: true, extra: "udp_out=3:udp_in=1"),
            "--payload=quic_initial");

        // 5.4–5.5. Discord Voice и STUN / WebRTC (если не закрыты быстрыми секциями Слоя 4.5).
        if (!pinnedVoiceUdp)
        {
            EmitPool(
                OrchestraCatalog.PoolDiscord,
                "Discord",
                ["--filter-l7=discord"],
                "--in-range=-d100",
                "--out-range=-d100",
                BuildOrchCall(OrchestraCatalog.PoolDiscord, lockSuccesses, unlockFails, nld, useSkipPass: false, useHomeIpset: false, extra: "udp_out=3:udp_in=1"),
                "--payload=discord_ip_discovery");

            EmitPool(
                OrchestraCatalog.PoolStun,
                "STUN",
                ["--filter-l7=stun"],
                "--in-range=-d100",
                "--out-range=-d100",
                BuildOrchCall(OrchestraCatalog.PoolStun, lockSuccesses, unlockFails, nld, useSkipPass: false, useHomeIpset: false, extra: "udp_out=3:udp_in=1"),
                "--payload=stun");
        }

        // 5.6. MTProto / Telegram (TCP 443, 5222)
        EmitPool(
            OrchestraCatalog.PoolMtproto,
            "MTProto",
            ["--filter-l7=mtproto", "--filter-tcp=443,5222"],
            "--in-range=-d1000",
            "--out-range=-d10",
            BuildOrchCall(OrchestraCatalog.PoolMtproto, lockSuccesses, unlockFails, nld, useSkipPass: false, useHomeIpset: false),
            "--payload=mtproto_initial");

        // 5.7. Опционально: WireGuard (UDP 51820), игровой UDP (unknown, 1024-65535) и прочий TCP (444-65535).
        if (options.IncludeGameUdp)
        {
            EmitPool(
                OrchestraCatalog.PoolWireguard,
                "WireGuard",
                ["--filter-l7=wireguard", "--filter-udp=51820"],
                "--in-range=-d100",
                "--out-range=-d100",
                BuildOrchCall(OrchestraCatalog.PoolWireguard, lockSuccesses, unlockFails, nld, useSkipPass: false, useHomeIpset: false, extra: "udp_out=3:udp_in=1"),
                "--payload=wireguard_initiation");

            var udpFilters = new List<string> { "--filter-l7=unknown", "--filter-udp=1024-65535" };
            if (useExcludeIpset)
                udpFilters.Add("--ipset-exclude=lists/ipset-exclude.txt");
            if (ruIpsetRel is not null)
                udpFilters.Add($"--ipset-exclude={ruIpsetRel}");

            EmitPool(
                OrchestraCatalog.PoolUnknown,
                "Игры UDP",
                udpFilters,
                "--in-range=-d100",
                "--out-range=-d100",
                BuildOrchCall(OrchestraCatalog.PoolUnknown, lockSuccesses, unlockFails, nld, useSkipPass: false, useHomeIpset: false, extra: "udp_out=3:udp_in=1:udp_hold=3000"),
                "--payload=all");

            var tcpOtherFilters = new List<string> { "--filter-tcp=444-65535" };
            if (useExcludeIpset)
                tcpOtherFilters.Add("--ipset-exclude=lists/ipset-exclude.txt");
            if (ruIpsetRel is not null)
                tcpOtherFilters.Add($"--ipset-exclude={ruIpsetRel}");

            EmitPool(
                OrchestraCatalog.PoolTcpOther,
                "Прочий TCP",
                tcpOtherFilters,
                "--in-range=-d1000",
                "--out-range=-d10",
                BuildOrchCall(OrchestraCatalog.PoolTcpOther, Math.Max(lockSuccesses, 3), unlockFails, nld, useSkipPass: false, useHomeIpset: true, extra: "judge=start"));
        }

        // 5.8. DNS (UDP 53) — строго только когда DNS-движок sing-box не запущен.
        // Как в Zapret GUI (native_pool.py DNS_FORGED_DROP_LINES): сброс привязан строго к
        // --payload=dns_response, чтобы движок отбрасывал только поддельные входящие ответы NXDOMAIN
        // и никогда не сбрасывал исходящие dns_query.
        if (includeDnsPool)
        {
            StartProfile();
            args.Add("--name=NetZapret: оркестратор (DNS 53)");
            args.Add("--filter-l7=dns");
            args.Add("--filter-udp=53");
            args.Add("--in-range=-d100");
            args.Add("--out-range=-d100");
            args.Add(BuildOrchCall(OrchestraCatalog.PoolDns, lockSuccesses, unlockFails, nld, useSkipPass: false, useHomeIpset: false, extra: "udp_out=3:udp_in=1"));
            args.Add("--payload=dns_query");
            args.Add("--lua-desync=pass:strategy=pass:stier=r");
            args.Add("--payload=dns_response");
            args.Add("--lua-desync=drop:payload=all:strategy=dns_forged_drop:stier=k");
        }

        // 6. Исключения уровня WinDivert: FakeIP, TUN, серверы VPN, Riot UDP, локалки и порты пробы.
        TunnelCapture.Apply(
            args,
            options.TunnelServers,
            options.TunnelFakeRange,
            options.UdpOff,
            options.TunAddresses,
            options.VirtualLans);

        TunnelCapture.KeepProbesOut(args);

        return args;
    }

    private static string BuildTcpCapturePorts(OrchestraBuildOptions options)
    {
        if (options.IncludeGameUdp)
            return "80,443-65535";

        bool needsWideTcp =
            (options.ProcessDesync?.UdpProfiles.Any(p => !p.IsPass && p.NeedsWideTcp && HasEntries(p.AppListPath)) == true)
            || (options.IpSetDesync?.UdpProfiles.Any(p => !p.IsPass && p.NeedsWideTcp && HasEntries(p.IpSetPath)) == true);

        if (needsWideTcp)
            return "80,443-65535";

        var ports = new SortedSet<int> { 80, 443, 5222 };

        foreach (var profile in options.OwnProfiles ?? [])
        {
            if (string.IsNullOrWhiteSpace(profile.Ports))
                continue;

            foreach (var range in PresetCapture.Ranges(profile.Ports))
            {
                if (range.Last - range.First <= 32)
                {
                    for (int p = range.First; p <= range.Last; p++)
                        ports.Add(p);
                }
                else
                {
                    return "80,443-65535";
                }
            }
        }

        if (options.TunnelServerDesync is { Ports.Count: > 0, Steps.Count: > 0 } && HasEntries(options.TunnelServerDesync.IpSetPath))
        {
            foreach (var p in options.TunnelServerDesync.Ports)
            {
                if (p is > 0 and <= 65535)
                    ports.Add(p);
            }
        }

        return string.Join(',', ports);
    }

    private static string BuildUdpCapturePorts(bool includeGameUdp, bool includeDnsPool)
    {
        if (!includeGameUdp)
            return includeDnsPool ? "53,443,19294-19344,50000-51000" : "443,19294-19344,50000-51000";

        // Компактный двухдиапазонный фильтр (вместо 9 разрозненных интервалов):
        // - системные порты <1024 (DHCP 67-68, NTP 123, NetBIOS 137-138, IKE 500, DHCPv6 546-547)
        //   исключены автоматически;
        // - локальные широковещательные/multicast-порты (SSDP 1900, mDNS 5353, LLMNR 5355)
        //   отсекаются встроенным --wf-filter-lan=1;
        // - экономит ~36 инструкций BPF и предотвращает error 87 на втором sniff-хэндле split.c
        //   при большом числе серверов VPN и сетей Riot в TunnelCapture (замер B5 02.01.2027).
        return includeDnsPool ? "53,443,1024-65535" : "443,1024-65535";
    }

    private static string? ResolveHostlistRel(string zapretRoot, params string[] candidates)
    {
        foreach (var file in candidates)
        {
            if (File.Exists(Path.Combine(zapretRoot, "lists", file)))
                return $"lists/{file}";
        }

        return null;
    }

    private static void AddRawPartIfPresent(List<string> args, string zapretRoot, string fileName)
    {
        var full = Path.Combine(zapretRoot, "windivert.filter", fileName);
        if (File.Exists(full))
            args.Add($"--wf-raw-part=@windivert.filter/{fileName}");
    }

    private static string? ResolveRuIpsetRel(string zapretRoot)
    {
        if (File.Exists(Path.Combine(zapretRoot, "lists", "nz-ipset-ru.txt")))
            return "lists/nz-ipset-ru.txt";

        if (File.Exists(Path.Combine(zapretRoot, "lists", "ipset-ru.txt")))
            return "lists/ipset-ru.txt";

        return null;
    }

    private static void WriteSkipPassFile(string targetPath, string listsDir)
    {
        var domains = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(listsDir))
        {
            foreach (var fileName in DefaultSkipPassLists)
            {
                var full = Path.Combine(listsDir, fileName);
                if (!File.Exists(full))
                    continue;

                try
                {
                    foreach (var raw in File.ReadLines(full))
                    {
                        var line = raw.Trim().TrimStart('*').TrimStart('.');
                        if (line.Length == 0 || line.StartsWith('#') || line.Contains(' ') || !line.Contains('.'))
                            continue;

                        if (seen.Add(line))
                            domains.Add(line);
                    }
                }
                catch (IOException)
                {
                }
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("# Заведомо заблокированные сайты: оркестратор пробует обход сразу, без холостой попытки pass");
        foreach (var domain in domains)
            sb.AppendLine(domain);

        AtomicFile.WriteAllText(targetPath, sb.ToString());
    }

    private static bool HasEntries(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        try
        {
            return File.ReadLines(path).Any(line =>
                line.Trim() is { Length: > 0 } text && !text.StartsWith('#'));
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string Forward(string path) => path.Replace('\\', '/');
}

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using NetZapret.Core;

namespace NetZapret.Zapret;

/// <summary>
/// Параметры окружения десктопного Linux для запуска <c>nfqws2</c>.
/// </summary>
/// <remarks>
/// В отличие от Android, где процесс всегда сбрасывает права на uid приложения и пишет
/// журнал в фиксированный файл, на десктопном Linux <c>nfqws2</c> часто запускается под
/// <c>systemd</c> с <c>AmbientCapabilities</c> или из-под супервизора — поэтому <see cref="Uid"/>,
/// <see cref="Gid"/> и <see cref="PidFile"/> здесь опциональны.
/// </remarks>
public sealed record Nfqws2DesktopHost
{
    /// <summary>Рабочий каталог <c>nfqws2</c> (корень Zapret, от которого заданы пути пресета).</summary>
    public string? ZapretRoot { get; init; }

    /// <summary>Путь к исполняемому файлу <c>nfqws2</c> (например <c>/opt/netzapret/engines/zapret/nfqws2</c>).</summary>
    public string? Executable { get; init; }

    /// <summary>Опциональный UID для сброса прав после захвата очереди (<c>--uid=UID[:GID]</c>).</summary>
    public int? Uid { get; init; }

    /// <summary>Опциональный GID для сброса прав; применяется совместно с <see cref="Uid"/>.</summary>
    public int? Gid { get; init; }

    /// <summary>Опциональный путь к PID-файлу (<c>--pidfile=</c>); <c>null</c> — ключ не передаётся.</summary>
    public string? PidFile { get; init; }

    /// <summary>Номер очереди NFQUEUE (<c>--qnum=</c>).</summary>
    public ushort QueueNumber { get; init; } = Nfqws2CommandLine.DefaultQueue;

    /// <summary>Метка исходящих пакетов самого <c>nfqws2</c> (<c>--fwmark=</c>) для защиты от петли в netfilter.</summary>
    public uint DesyncMark { get; init; } = Nfqws2CommandLine.DefaultMark;

    /// <summary>Добавлять ли <c>--bind-fix4</c> и <c>--bind-fix6</c> для корректной привязки исходящего интерфейса.</summary>
    public bool BindFix { get; init; } = true;

    /// <summary>Опциональный режим отладки <c>nfqws2</c> (<c>--debug=</c>, например <c>syslog</c> или <c>1</c>).</summary>
    public string? Debug { get; init; }

    /// <summary>
    /// Формирует параметры запуска <c>nfqws2</c> для текущего Linux-хоста с корректным <c>--uid</c>.
    /// </summary>
    /// <remarks>
    /// Проверено вживую на Ubuntu 24.04 (02.01.2027): при запуске под <c>root</c> без <c>--uid</c>
    /// <c>nfqws2</c> сбрасывает права на <c>UID=2147483647</c> и снимает <c>CAP_DAC_OVERRIDE</c>,
    /// из-за чего не может открыть списки внутри домашнего каталога с правами <c>0750</c> (и даже
    /// <c>--uid=0:0</c> без <c>CAP_DAC_OVERRIDE</c> получает <c>Permission denied</c>).
    /// Передача владельца каталога (<c>--uid=UID:GID</c>) сохраняет права <c>CAP_NET_ADMIN</c> и
    /// доступ к файлам, а при непривилегированном запуске (<c>--dry-run</c> без <c>sudo</c>)
    /// <c>--uid</c> не передаётся, чтобы не вызывать <c>setgroups: Operation not permitted</c>.
    /// </remarks>
    public static Nfqws2DesktopHost ForCurrentHost(string? zapretRoot, string? executable)
    {
        var (uid, gid) = ResolveDropUidGid(
            isLinux: OperatingSystem.IsLinux(),
            isPrivileged: Environment.IsPrivilegedProcess,
            zapretRoot,
            AppPaths.RuntimeDirectory);

        return new Nfqws2DesktopHost
        {
            ZapretRoot = zapretRoot,
            Executable = executable,
            Uid = uid,
            Gid = gid,
        };
    }

    internal static (int? Uid, int? Gid) ResolveDropUidGid(
        bool isLinux,
        bool isPrivileged,
        string? zapretRoot,
        string? runtimeDirectory,
        Func<string, (int Uid, int Gid)?>? ownerProbe = null)
    {
        if (!isLinux || !isPrivileged)
            return (null, null);

        var probe = ownerProbe ?? TryReadUnixOwner;

        if (!string.IsNullOrWhiteSpace(zapretRoot) && probe(zapretRoot) is { Uid: > 0 } rootOwner)
            return (rootOwner.Uid, rootOwner.Gid);

        if (!string.IsNullOrWhiteSpace(runtimeDirectory) && probe(runtimeDirectory) is { } rtOwner)
        {
            if (rtOwner.Uid > 0)
                return (rtOwner.Uid, rtOwner.Gid);

            // Системная FHS-установка (root:netzapret): сбрасываемся на nobody с группой службы.
            if (rtOwner.Gid > 0)
                return (65534, rtOwner.Gid);
        }

        return (null, null);
    }

    private static (int Uid, int Gid)? TryReadUnixOwner(string path)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            if (!Directory.Exists(path) && !File.Exists(path))
                return null;

            var psi = new ProcessStartInfo
            {
                FileName = "stat",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("%u:%g");
            psi.ArgumentList.Add(path);

            using var proc = Process.Start(psi);
            if (proc is null)
                return null;

            var output = proc.StandardOutput.ReadToEnd().Trim();
            if (!proc.WaitForExit(3_000) || proc.ExitCode != 0)
                return null;

            return TryParseUnixOwner(output);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static (int Uid, int Gid)? TryParseUnixOwner(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var parts = text.Trim().Split(':');
        if (parts.Length != 2)
            return null;

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int uid) || uid < 0)
            return null;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int gid) || gid < 0)
            return null;

        return (uid, gid);
    }
}

/// <summary>Части фильтра WinDivert пресетов (<c>--wf-raw-part</c>), переводимые в правила netfilter.</summary>
public enum RawPart
{
    Stun,
    DiscordMedia,
    WireGuard,
}

/// <summary>Сколько пакетов каждого соединения отдавать в очередь <c>nfqws2</c> по счётчику conntrack.</summary>
public sealed record CaptureBudget(int TcpOut = 20, int UdpOut = 20, int TcpIn = 10, int UdpIn = 10);

/// <summary>Что ключи <c>--wf-*</c> просили перехватить — без привязки к WinDivert.</summary>
public sealed record CapturePlan
{
    public IReadOnlyList<(int First, int Last)> TcpOut { get; init; } = [];

    public IReadOnlyList<(int First, int Last)> UdpOut { get; init; } = [];

    /// <summary>Явно запрошенный входящий TCP (<c>--wf-tcp-in</c>).</summary>
    public IReadOnlyList<(int First, int Last)> TcpIn { get; init; } = [];

    /// <summary>Явно запрошенный входящий UDP (<c>--wf-udp-in</c>).</summary>
    public IReadOnlyList<(int First, int Last)> UdpIn { get; init; } = [];

    public IReadOnlySet<RawPart> RawParts { get; init; } = new HashSet<RawPart>();

    /// <summary>
    /// Локальные TCP-порты проб рецептов (<see cref="ProbePorts"/>), которые основной
    /// перехват должен пропускать мимо очереди <c>nfqws2</c>.
    /// </summary>
    public IReadOnlyList<(int First, int Last)> ExcludedProbePorts { get; init; } = [];

    /// <summary><c>--wf-filter-lan</c>, по умолчанию <c>true</c>.</summary>
    public bool FilterLan { get; init; } = true;

    /// <summary><c>--wf-filter-loopback</c>, по умолчанию <c>true</c>.</summary>
    public bool FilterLoopback { get; init; } = true;

    /// <summary>Обрабатывать ли IPv4 (<c>--wf-l3</c>).</summary>
    public bool Ipv4 { get; init; } = true;

    /// <summary>Обрабатывать ли IPv6 (<c>--wf-l3</c>).</summary>
    public bool Ipv6 { get; init; } = true;

    public CaptureBudget Budget { get; init; } = new();

    /// <summary>Ключи только для Windows, убранные без полной замены — для журнала.</summary>
    public IReadOnlyList<string> Dropped { get; init; } = [];

    /// <summary>Секции, чьё окно <c>--out-range</c>/<c>--in-range</c> шире потолка бюджета — для журнала.</summary>
    public IReadOnlyList<string> BeyondBudget { get; init; } = [];
}

/// <summary>Готовая командная строка <c>nfqws2</c> и план перехвата для правил <c>nftables</c>.</summary>
public sealed record Nfqws2Launch(IReadOnlyList<string> Arguments, CapturePlan Capture);

/// <summary>
/// Собирает и переводит командную строку <c>winws2</c> в аргументы десктопного Linux <c>nfqws2</c>.
/// </summary>
/// <remarks>
/// <para>
/// Пайплайн пресетов общий с Windows (<see cref="WinwsCommandLine.Build"/> и
/// <see cref="WinwsOptimizer.Apply"/>): щит, свои рецепты, адресные и программные профили,
/// ширина перехвата, game filter и инлайн статических списков.
/// </para>
/// <para>
/// <c>nfqws2</c> отвергает любые ключи WinDivert (<c>--wf-*</c>) и фильтры сетей Windows
/// (<c>--ssid-filter*</c>, <c>--nlm-*</c>) при разборе аргументов, поэтому <see cref="Translate"/>
/// выносит их в <see cref="CapturePlan"/>, по которому <see cref="NftablesDesyncFirewall"/>
/// строит атомарную таблицу <c>nftables</c>.
/// </para>
/// </remarks>
public static class Nfqws2CommandLine
{
    /// <summary>
    /// Номер очереди по умолчанию: не пересекается с типовыми 200/300 штатных скриптов zapret,
    /// чтобы сторонний обход на том же хосте не делил с нами очередь.
    /// </summary>
    public const ushort DefaultQueue = 1717;

    /// <summary>Метка пакетов, отправленных самим <c>nfqws2</c> — защищает от повторного перехвата.</summary>
    public const uint DefaultMark = 0x40000000;

    /// <summary>Метка исходящих пакетов <c>sing-box</c> на Linux (<c>route.default_mark</c>) для <c>--filter-mark</c>.</summary>
    public const uint SingBoxLinuxMark = 0x20000000;

    /// <summary>Потолок бюджета пакетов на одно соединение в conntrack.</summary>
    public const int BudgetCeiling = 64;

    /// <summary>Шаблон исключения диапазона портов пробы из <c>--wf-raw-filter</c>.</summary>
    private static readonly Regex ProbeFilterPattern = new(
        @"\(\s*\(tcp\.SrcPort>=(\d+)\s+and\s+tcp\.SrcPort<=(\d+)\)\s+or\s+\(tcp\.DstPort>=\1\s+and\s+tcp\.DstPort<=\2\)\s*\?\s*false\s*:\s*true\s*\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Собирает запуск <c>nfqws2</c> из уже подготовленных аргументов <c>winws2</c>
    /// (в том числе после <see cref="WinwsOptimizer.Apply"/> и хуков модов).
    /// </summary>
    public static Nfqws2Launch Build(IReadOnlyList<string> winwsArguments, Nfqws2DesktopHost host)
    {
        ArgumentNullException.ThrowIfNull(winwsArguments);
        ArgumentNullException.ThrowIfNull(host);

        var (arguments, plan) = Translate(winwsArguments);

        // Глобальные ключи Linux от позиции не зависят — ставим в начало, чтобы их было сразу видно в логах.
        arguments.InsertRange(0, LinuxGlobals(host));

        return new Nfqws2Launch(arguments, plan);
    }

    /// <summary>
    /// Собирает запуск <c>nfqws2</c> напрямую из <see cref="ZapretPreset"/>, используя общую с Windows
    /// сборку <see cref="WinwsCommandLine.Build"/> (исключения туннеля и локалок на Linux уходят в <c>nftables</c>).
    /// </summary>
    public static Nfqws2Launch Build(
        ZapretPreset preset,
        Nfqws2DesktopHost host,
        string? excludeList = null,
        IReadOnlyList<OwnDesyncProfile>? own = null,
        bool gameFilter = false,
        CaptureWidth capture = CaptureWidth.Preset,
        string? keepList = null,
        string? zapretRoot = null,
        ProcessDesyncConfig? processDesync = null,
        TunnelServerDesyncProfile? tunnelServerDesync = null,
        IpSetDesyncConfig? ipSetDesync = null,
        bool optimize = false,
        IEnumerable<string>? dynamicFiles = null)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(host);

        var effectiveRoot = zapretRoot ?? host.ZapretRoot;

        // Исключения туннеля (серверы, подменная подсеть, UDP Riot, виртуальные локалки) в --wf-raw-filter
        // не пишем: на Linux они передаются в NftablesDesyncFirewall без ограничения WinDivert в 40 адресов.
        var winws = WinwsCommandLine.Build(
            preset,
            excludeList: excludeList,
            own: own,
            gameFilter: gameFilter,
            tunnelServers: null,
            tunnelFakeRange: null,
            udpOff: null,
            tunAddresses: null,
            capture: capture,
            keepList: keepList,
            lans: null,
            zapretRoot: effectiveRoot,
            processDesync: processDesync,
            tunnelServerDesync: tunnelServerDesync,
            ipSetDesync: ipSetDesync).ToList();

        if (optimize)
        {
            WinwsOptimizer.Apply(
                winws,
                effectiveRoot,
                dynamicFiles,
                WinwsOptimizer.ResponseFileMaxCommandLineLength);
        }

        return Build(winws, host);
    }

    /// <summary>
    /// Переводит аргументы <c>winws2</c> в аргументы <c>nfqws2</c>: убирает Windows-only ключи
    /// (<c>--wf-*</c>, <c>--ssid-filter*</c>, <c>--nlm-*</c>, <c>--applist*</c>) и собирает <see cref="CapturePlan"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Проверено вживую на Ubuntu 24.04 с <c>bol-van/zapret2 v1.0.9</c> (02.01.2027):
    /// апстримный Linux <c>nfqws2</c> не поддерживает ключи <c>--applist=</c> / <c>--filter-applist=</c>
    /// (это расширение Windows-сборки <c>winws2</c> и без очистки <c>nfqws2</c> падает с кодом 1).
    /// </para>
    /// <para>
    /// Профиль <c>TunnelServerDesync</c> (<c>--filter-applist=nz_app_tunnel</c>) переводится в
    /// нативный <c>--filter-mark=0x20000000</c> (метка <c>route.default_mark</c> у <c>sing-box</c>),
    /// а пользовательские профили <c>--filter-applist</c> удаляются целиком, чтобы снятие фильтра
    /// не превратило <c>pass</c>-профиль в безусловное отключение десинка для всех сайтов.
    /// </para>
    /// </remarks>
    public static (List<string> Arguments, CapturePlan Plan) Translate(IReadOnlyList<string> winwsArguments)
    {
        ArgumentNullException.ThrowIfNull(winwsArguments);

        var arguments = new List<string>(winwsArguments.Count);
        var tcpOut = new List<(int First, int Last)>();
        var udpOut = new List<(int First, int Last)>();
        var tcpIn = new List<(int First, int Last)>();
        var udpIn = new List<(int First, int Last)>();
        var excludedProbePorts = new List<(int First, int Last)>();
        var raw = new HashSet<RawPart>();
        var dropped = new List<string>();
        bool filterLan = true;
        bool filterLoopback = true;
        bool ipv4 = true;
        bool ipv6 = true;
        bool sawPorts = false;
        bool sawRaw = false;

        foreach (var argument in winwsArguments)
        {
            if (!IsWindowsOnly(argument))
            {
                arguments.Add(argument);
                continue;
            }

            var (key, value) = Split(argument);

            switch (key.ToLowerInvariant())
            {
                case "--wf-tcp-out":
                {
                    var (included, excluded) = ParsePorts(value);
                    tcpOut.AddRange(included);
                    CollectProbeOverlap(excluded, excludedProbePorts);
                    sawPorts = true;
                    break;
                }

                case "--wf-udp-out":
                {
                    var (included, _) = ParsePorts(value);
                    udpOut.AddRange(included);
                    sawPorts = true;
                    break;
                }

                case "--wf-tcp-in":
                {
                    var (included, excluded) = ParsePorts(value);
                    tcpIn.AddRange(included);
                    CollectProbeOverlap(excluded, excludedProbePorts);
                    break;
                }

                case "--wf-udp-in":
                {
                    var (included, _) = ParsePorts(value);
                    udpIn.AddRange(included);
                    break;
                }

                case "--wf-raw-part":
                    if (TryParseRawPart(value, out var part))
                        raw.Add(part);
                    else
                        dropped.Add($"часть фильтра {value} на Linux не переводится");
                    break;

                case "--wf-raw-filter":
                {
                    var probeRanges = ExtractProbeExclusions(value, out bool hasOtherExpression);
                    excludedProbePorts.AddRange(probeRanges);

                    // Если кроме исключения ProbePorts в --wf-raw-filter было собственное WinDivert-выражение
                    // (например фильтр пустых ACK в V15), фиксируем это в журнале.
                    if (hasOtherExpression)
                        dropped.Add("часть фильтра --wf-raw-filter не переводится напрямую на Linux/nftables");
                    break;
                }

                case "--wf-raw":
                    sawRaw = true;
                    dropped.Add("полный фильтр WinDivert (--wf-raw) на Linux не переводится — перехват по портам «всё»");
                    break;

                case "--wf-filter-lan":
                    filterLan = value.Trim() != "0";
                    break;

                case "--wf-filter-loopback":
                    filterLoopback = value.Trim() != "0";
                    break;

                case "--wf-l3":
                {
                    var families = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    ipv4 = families.Any(f => f.Equals("ipv4", StringComparison.OrdinalIgnoreCase));
                    ipv6 = families.Any(f => f.Equals("ipv6", StringComparison.OrdinalIgnoreCase));
                    break;
                }

                case "--wf-save":
                case "--wf-dup-check":
                case "--wf-tcp-empty":
                    // На Linux netfilter не отбрасывает пустые TCP ACK сам по себе и не использует отладочные ключи WinDivert.
                    break;

                case "--applist":
                    // Глобальные списки процессов winws2 (--applist=name:@file) в апстримном Linux nfqws2 отсутствуют.
                    break;

                default:
                    dropped.Add($"{key} на Linux не переводится");
                    break;
            }
        }

        // Убираем неподдерживаемые профили --filter-applist (а профиль серверов VPN nz_app_tunnel
        // переводим на нативный --filter-mark=0x20000000 по метке sing-box).
        arguments = TranslateOrDropAppListProfiles(arguments, dropped);

        // Полный фильтр без портов — переводим в ширину «всё» (CaptureWidth.All).
        if (sawRaw && !sawPorts && PresetCapture.PortsOf(CaptureWidth.All) is { } all)
        {
            tcpOut.AddRange(ParsePorts(all.Tcp).Included);
            udpOut.AddRange(ParsePorts(all.Udp).Included);
            sawPorts = true;
        }

        // Без портов и raw-частей захват был бы пустым — берём порты по умолчанию и пишем в журнал.
        if (!sawPorts && raw.Count == 0)
        {
            tcpOut.AddRange(ParsePorts(PresetPorts.Default).Included);
            udpOut.AddRange(ParsePorts("443").Included);
            dropped.Add($"у пресета нет портов перехвата — взяты TCP {PresetPorts.Default}, UDP 443");
        }

        var budget = BudgetFor(arguments, out var beyond);

        var plan = new CapturePlan
        {
            TcpOut = Merge(tcpOut),
            UdpOut = Merge(udpOut),
            TcpIn = Merge(tcpIn),
            UdpIn = Merge(udpIn),
            RawParts = raw,
            ExcludedProbePorts = Merge(excludedProbePorts),
            FilterLan = filterLan,
            FilterLoopback = filterLoopback,
            Ipv4 = ipv4,
            Ipv6 = ipv6,
            Budget = budget,
            Dropped = dropped,
            BeyondBudget = beyond,
        };

        return (arguments, plan);
    }

    /// <summary>Ключ только для Windows: <c>--wf-*</c>, глобальные фильтры сетей Windows (<c>--ssid-filter*</c>, <c>--nlm-*</c>) и <c>--applist</c>.</summary>
    public static bool IsWindowsOnly(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
            return false;

        if (argument.StartsWith("--wf-", StringComparison.OrdinalIgnoreCase))
            return true;

        var (key, _) = Split(argument);

        return key.ToLowerInvariant() is "--ssid-filter" or "--ssid-filter-neg"
            or "--nlm-filter" or "--nlm-filter-neg" or "--nlm-list"
            or "--applist";
    }

    private static List<string> TranslateOrDropAppListProfiles(List<string> arguments, List<string> dropped)
    {
        if (!arguments.Any(IsAppListFilterArg))
            return arguments;

        // Разделяем вход на ведущие глобальные ключи и профили (каждый профиль разделён --new).
        var globals = new List<string>();
        var profiles = new List<List<string>>();
        List<string>? currentProfile = null;

        foreach (var arg in arguments)
        {
            if (arg.Equals("--new", StringComparison.OrdinalIgnoreCase))
            {
                if (currentProfile is not null)
                    profiles.Add(currentProfile);

                currentProfile = [];
                continue;
            }

            if (currentProfile is null)
            {
                if (IsProfileScopedArgument(arg))
                {
                    currentProfile = [arg];
                }
                else
                {
                    globals.Add(arg);
                }
            }
            else
            {
                currentProfile.Add(arg);
            }
        }

        if (currentProfile is not null)
            profiles.Add(currentProfile);

        var keptProfiles = new List<List<string>>(profiles.Count);
        int droppedAppProfiles = 0;

        foreach (var profile in profiles)
        {
            var appFilters = profile.Where(IsAppListFilterArg).ToList();
            if (appFilters.Count == 0)
            {
                if (profile.Count > 0)
                    keptProfiles.Add(profile);
                continue;
            }

            // Профиль десинка серверов VPN (nz_app_tunnel) на Linux привязываем к fwmark sing-box (0x20000000).
            bool onlyTunnelMark = appFilters.All(a =>
            {
                var (k, v) = Split(a);
                return k.Equals("--filter-applist", StringComparison.OrdinalIgnoreCase)
                    && v.Trim().Equals(TunnelServerDesync.AppListName, StringComparison.OrdinalIgnoreCase);
            });

            if (onlyTunnelMark)
            {
                var rewritten = new List<string>(profile.Count);
                foreach (var arg in profile)
                {
                    rewritten.Add(IsAppListFilterArg(arg)
                        ? $"--filter-mark={Mark(SingBoxLinuxMark)}"
                        : arg);
                }

                keptProfiles.Add(rewritten);
                continue;
            }

            // Пользовательские профили по процессам удаляем целиком, иначе без --filter-applist
            // профиль pass превратился бы в безусловный пропуск всего трафика мимо десинка.
            droppedAppProfiles++;
        }

        if (droppedAppProfiles > 0)
        {
            dropped.Add($"профили десинка по процессам (--applist, шт.: {droppedAppProfiles}) не поддерживаются в nfqws2 на Linux и пропущены");
        }

        var rebuilt = new List<string>(arguments.Count);
        rebuilt.AddRange(globals);
        for (int i = 0; i < keptProfiles.Count; i++)
        {
            if (i > 0)
                rebuilt.Add("--new");

            rebuilt.AddRange(keptProfiles[i]);
        }

        return rebuilt;
    }

    private static bool IsAppListFilterArg(string argument)
    {
        var (key, _) = Split(argument);
        return key.Equals("--filter-applist", StringComparison.OrdinalIgnoreCase)
            || key.Equals("--filter-app-status", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsProfileScopedArgument(string argument)
    {
        var (key, _) = Split(argument);
        var lower = key.ToLowerInvariant();
        return lower is "--name" or "--cookie" or "--payload" or "--out-range" or "--in-range" or "--lua-desync"
            || lower.StartsWith("--filter-", StringComparison.Ordinal)
            || lower.StartsWith("--hostlist", StringComparison.Ordinal)
            || lower.StartsWith("--ipset", StringComparison.Ordinal);
    }

    /// <summary>Глобальные ключи Linux для <c>nfqws2</c>: очередь, метка, сброс прав, PID-файл, bind-fix.</summary>
    public static IReadOnlyList<string> LinuxGlobals(Nfqws2DesktopHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        var globals = new List<string>
        {
            $"--qnum={host.QueueNumber.ToString(CultureInfo.InvariantCulture)}",
            $"--fwmark={Mark(host.DesyncMark)}",
        };

        if (host.Uid is { } uid)
        {
            var uidText = uid.ToString(CultureInfo.InvariantCulture);
            globals.Add(host.Gid is { } gid
                ? $"--uid={uidText}:{gid.ToString(CultureInfo.InvariantCulture)}"
                : $"--uid={uidText}");
        }

        if (!string.IsNullOrWhiteSpace(host.PidFile))
            globals.Add($"--pidfile={host.PidFile.Trim()}");

        if (host.BindFix)
            globals.AddRange(["--bind-fix4", "--bind-fix6"]);

        if (!string.IsNullOrWhiteSpace(host.Debug))
            globals.Add($"--debug={host.Debug.Trim()}");

        return globals;
    }

    /// <summary>Форматирует метку пакета для <c>nfqws2</c> и <c>nftables</c>: <c>0x40000000</c>.</summary>
    public static string Mark(uint mark) => "0x" + mark.ToString("X8", CultureInfo.InvariantCulture);

    /// <summary>
    /// Вычисляет бюджет пакетов на соединение по <c>--out-range</c>/<c>--in-range</c> секций.
    /// </summary>
    /// <remarks>
    /// <para>
    /// В <c>nftables</c> счётчик <c>ct original packets</c> / <c>ct reply packets</c> ограничивает
    /// поток первыми N пакетами каждого соединения, чтобы однопоточный <c>nfqws2</c> не пропускал
    /// через себя гигабайты уже установленных потоков. Базовый бюджет — 20/20/10/10; секции
    /// с более широким окном поднимают его до <see cref="BudgetCeiling"/>.
    /// </para>
    /// <para>
    /// Оценка: TCP <c>nN</c> — N, <c>dN</c> — 2N+2 (данные + ACK + рукопожатие), <c>sN</c> — 2·⌈N/1200⌉+4;
    /// UDP <c>n</c>/<c>d</c> — N, <c>s</c> — ⌈N/1200⌉+2. Секции с <c>a</c> («всегда») или оценкой
    /// выше потолка попадают в <paramref name="beyond"/>.
    /// </para>
    /// </remarks>
    public static CaptureBudget BudgetFor(IReadOnlyList<string> arguments, out IReadOnlyList<string> beyond)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var defaults = new CaptureBudget();
        int tcpOut = defaults.TcpOut;
        int udpOut = defaults.UdpOut;
        int tcpIn = defaults.TcpIn;
        int udpIn = defaults.UdpIn;
        var past = new List<string>();

        foreach (var section in Sections(arguments))
        {
            bool tcp = new ZapretSection
            {
                Name = string.Empty,
                HostListPaths = [],
                InlineDomains = [],
                IpSetPaths = [],
                DesyncRecipes = [],
                RawArguments = section,
            }.CarriesTcp;

            var name = section
                .FirstOrDefault(a => a.StartsWith("--name=", StringComparison.OrdinalIgnoreCase))?["--name=".Length..]
                ?? "без имени";

            foreach (var argument in section)
            {
                bool outgoing = argument.StartsWith("--out-range=", StringComparison.OrdinalIgnoreCase);
                bool incoming = argument.StartsWith("--in-range=", StringComparison.OrdinalIgnoreCase);

                if (!outgoing && !incoming)
                    continue;

                var estimate = Estimate(argument[(argument.IndexOf('=') + 1)..], tcp);

                if (estimate is null)
                    continue;

                if (estimate.Value > BudgetCeiling && !past.Contains(name))
                    past.Add(name);

                // «Всегда» (a) бюджет не поднимает до потолка, иначе одна секция вроде Discord UDP
                // (udplen на каждом пакете) заставила бы весь перехваченный UDP идти по 64 пакета на поток.
                if (estimate.Value == int.MaxValue)
                    continue;

                int value = Math.Clamp(estimate.Value, 0, BudgetCeiling);

                if (outgoing && tcp)
                    tcpOut = Math.Max(tcpOut, value);
                else if (outgoing)
                    udpOut = Math.Max(udpOut, value);
                else if (tcp)
                    tcpIn = Math.Max(tcpIn, value);
                else
                    udpIn = Math.Max(udpIn, value);
            }
        }

        beyond = past;
        return new CaptureBudget(tcpOut, udpOut, tcpIn, udpIn);
    }

    /// <summary>
    /// Строка проверки синтаксиса и списков с <c>--dry-run</c>.
    /// Без <paramref name="keepUid"/> ключ <c>--uid</c> убирается для непривилегированной проверки;
    /// под <c>root</c> (<paramref name="keepUid"/> = <c>true</c>) <c>--uid</c> сохраняется,
    /// чтобы <c>nfqws2</c> не сбрасывался на <c>UID=2147483647</c> и мог читать каталоги <c>0750</c>.
    /// </summary>
    public static IReadOnlyList<string> DryRun(IReadOnlyList<string> arguments, bool keepUid = false)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        return arguments
            .Where(a =>
                (keepUid || !a.StartsWith("--uid=", StringComparison.OrdinalIgnoreCase))
                && !a.StartsWith("--pidfile=", StringComparison.OrdinalIgnoreCase)
                && !a.Equals("--daemon", StringComparison.OrdinalIgnoreCase))
            .Append("--dry-run")
            .ToList();
    }

    /// <summary>Строка проверки Lua-модулей без захвата очереди: без <c>--pidfile</c>, с <c>--intercept=0</c>.</summary>
    public static IReadOnlyList<string> LuaCheck(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        return arguments
            .Where(a =>
                !a.StartsWith("--pidfile=", StringComparison.OrdinalIgnoreCase)
                && !a.Equals("--daemon", StringComparison.OrdinalIgnoreCase))
            .Append("--intercept=0")
            .ToList();
    }

    private static bool TryParseRawPart(string value, out RawPart part)
    {
        var normalized = Path.GetFileName(value.Trim().TrimStart('@').Replace('\\', '/')).ToLowerInvariant();

        switch (normalized)
        {
            case "windivert_part.stun.txt":
            case "stun":
                part = RawPart.Stun;
                return true;

            case "windivert_part.discord_media.txt":
            case "discord_media":
                part = RawPart.DiscordMedia;
                return true;

            case "windivert_part.wireguard.txt":
            case "wireguard":
                part = RawPart.WireGuard;
                return true;

            default:
                part = default;
                return false;
        }
    }

    private static List<(int First, int Last)> ExtractProbeExclusions(string filterValue, out bool hasOtherExpression)
    {
        var found = new List<(int First, int Last)>();
        var remainder = filterValue.Trim();

        if (remainder.Length == 0)
        {
            hasOtherExpression = false;
            return found;
        }

        if (remainder.Contains(TunnelCapture.ProbeFilter, StringComparison.Ordinal))
        {
            found.Add((ProbePorts.First, ProbePorts.Last));
            remainder = remainder.Replace(TunnelCapture.ProbeFilter, string.Empty, StringComparison.Ordinal);
        }

        remainder = ProbeFilterPattern.Replace(remainder, match =>
        {
            if (int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int first)
                && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int last)
                && first >= 1 && last <= 65535 && first <= last)
            {
                found.Add((first, last));
            }

            return string.Empty;
        });

        // Убираем оставшиеся связки «and» и пустые скобки, чтобы отличить чистый ProbeFilter
        // от фильтра, в котором было дополнительное WinDivert-условие.
        var cleaned = Regex.Replace(remainder, @"\band\b", string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        cleaned = cleaned.Replace("(", string.Empty, StringComparison.Ordinal)
            .Replace(")", string.Empty, StringComparison.Ordinal)
            .Trim();

        hasOtherExpression = cleaned.Length > 0;
        return found;
    }

    private static void CollectProbeOverlap(
        IReadOnlyList<(int First, int Last)> excluded,
        List<(int First, int Last)> target)
    {
        foreach (var (first, last) in excluded)
        {
            if (first <= ProbePorts.Last && last >= ProbePorts.First)
                target.Add((Math.Max(first, ProbePorts.First), Math.Min(last, ProbePorts.Last)));
        }
    }

    /// <summary>
    /// Разбирает перечень портов <c>winws2</c> (<c>80,443-65535,~39100-39199</c>):
    /// отрицания вычитаются из положительных диапазонов, а при отсутствии положительных — из <c>1-65535</c>.
    /// </summary>
    private static (List<(int First, int Last)> Included, List<(int First, int Last)> Excluded) ParsePorts(string value)
    {
        var positive = new List<(int First, int Last)>();
        var negative = new List<(int First, int Last)>();

        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith('~'))
                negative.AddRange(PresetCapture.Ranges(part[1..]));
            else
                positive.AddRange(PresetCapture.Ranges(part));
        }

        var mergedExcluded = Merge(negative);

        if (positive.Count == 0 && mergedExcluded.Count > 0)
            positive.Add((1, 65535));

        var mergedIncluded = Merge(positive);
        if (mergedExcluded.Count > 0)
            mergedIncluded = Subtract(mergedIncluded, mergedExcluded);

        return (mergedIncluded, mergedExcluded);
    }

    private static (string Key, string Value) Split(string argument)
    {
        int eq = argument.IndexOf('=');
        int space = argument.IndexOf(' ');
        int at = eq >= 0 ? eq : space;

        return at < 0 ? (argument.Trim(), string.Empty) : (argument[..at].Trim(), argument[(at + 1)..].Trim());
    }

    /// <summary>Оценка числа пакетов по диапазону; <c>int.MaxValue</c> — «всегда»; <c>null</c> — нечего считать.</summary>
    private static int? Estimate(string range, bool tcp)
    {
        var text = range.Trim();

        if (text.Length == 0)
            return null;

        int split = Math.Max(text.LastIndexOf('-'), text.LastIndexOf('<'));
        var upper = split >= 0 ? text[(split + 1)..] : text;

        if (upper.Length == 0)
            return null;

        char mode = char.ToLowerInvariant(upper[0]);

        if (mode == 'a')
            return int.MaxValue;

        if (mode == 'x')
            return null;

        if (!long.TryParse(upper[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            return null;

        long packets = (mode, tcp) switch
        {
            ('n', _) => n,
            ('d', true) => 2 * n + 2,
            ('d', false) => n,
            ('s', true) => 2 * ((n + 1199) / 1200) + 4,
            ('s', false) => (n + 1199) / 1200 + 2,
            _ => -1,
        };

        return packets < 0 ? null : (int)Math.Min(packets, int.MaxValue);
    }

    private static IEnumerable<List<string>> Sections(IReadOnlyList<string> arguments)
    {
        var current = new List<string>();

        foreach (var argument in arguments)
        {
            if (argument.Equals("--new", StringComparison.OrdinalIgnoreCase))
            {
                yield return current;
                current = [];
                continue;
            }

            current.Add(argument);
        }

        yield return current;
    }

    /// <summary>Сортирует, сливает пересекающиеся и смежные диапазоны, отсекает порт 0.</summary>
    internal static List<(int First, int Last)> Merge(IEnumerable<(int First, int Last)> ranges)
    {
        var sorted = ranges
            .Select(r => (First: Math.Max(r.First, 1), Last: Math.Min(r.Last, 65535)))
            .Where(r => r.First <= r.Last)
            .OrderBy(r => r.First)
            .ThenBy(r => r.Last)
            .ToList();

        var merged = new List<(int First, int Last)>();

        foreach (var range in sorted)
        {
            if (merged.Count > 0 && range.First <= merged[^1].Last + 1)
                merged[^1] = (merged[^1].First, Math.Max(merged[^1].Last, range.Last));
            else
                merged.Add(range);
        }

        return merged;
    }

    /// <summary>Вычитает отсортированные диапазоны <paramref name="excluded"/> из <paramref name="ranges"/>.</summary>
    internal static List<(int First, int Last)> Subtract(
        IReadOnlyList<(int First, int Last)> ranges,
        IReadOnlyList<(int First, int Last)> excluded)
    {
        var result = new List<(int First, int Last)>();

        foreach (var range in ranges)
        {
            int cur = range.First;

            foreach (var ex in excluded)
            {
                if (ex.Last < cur)
                    continue;

                if (ex.First > range.Last)
                    break;

                if (ex.First > cur)
                    result.Add((cur, ex.First - 1));

                cur = Math.Max(cur, ex.Last + 1);

                if (cur > range.Last)
                    break;
            }

            if (cur <= range.Last)
                result.Add((cur, range.Last));
        }

        return result;
    }
}

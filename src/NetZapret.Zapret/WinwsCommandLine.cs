using System.Globalization;
using System.Net;
using System.Text;
using NetZapret.Core;

namespace NetZapret.Zapret;

/// <summary>
/// Свой профиль десинка: имена, которым рецепт выбран руками.
/// </summary>
/// <remarks>
/// Нужен затем, что режим <c>desync</c> в правилах до сих пор означал одно —
/// «мимо туннеля». Что с именем сделает winws2, решал пресет, и если имя
/// не попадало ни в один его список, не делалось ничего. Снаружи это
/// неотличимо от неработающего десинка.
/// </remarks>
public sealed record OwnDesyncProfile
{
    public required string Name { get; init; }

    /// <summary>Шаги <c>--lua-desync</c> по порядку, без ключа.</summary>
    public required IReadOnlyList<string> Steps { get; init; }

    /// <summary>Полный путь к списку имён для этого профиля.</summary>
    public required string HostListPath { get; init; }

    /// <summary>
    /// Порты для <c>--filter-tcp</c>; пусто — <see cref="PresetPorts.Default"/>.
    /// </summary>
    /// <remarks>
    /// Берутся у секции пресета, которую профиль подменяет, — см.
    /// <see cref="PresetPorts.ForDomains"/>. Прежде тут стояло зашитое
    /// <c>80,443</c>, и на Discord это значило, что половина его портов
    /// оставалась без обработки вовсе.
    /// </remarks>
    public string? Ports { get; init; }
}

/// <summary>
/// Собирает командную строку winws2 из пресета.
/// </summary>
public static class WinwsCommandLine
{
    /// <summary>
    /// Разворачивает пресет в список аргументов запуска.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Аргументы берутся как есть, включая разделители <c>--new</c>: winws2
    /// разбирает их сам, и полагаться на полноту нашей модели при запуске
    /// нельзя. Незнакомый ключ должен дойти до движка нетронутым, иначе
    /// пресет поедет молча и не так, как задумывал автор.
    /// </para>
    /// <para>
    /// Пути к спискам в пресете относительные (<c>lists/youtube.txt</c>),
    /// поэтому процесс обязан запускаться с рабочим каталогом в корне Zapret.
    /// Переписывать их в абсолютные здесь нельзя: тогда сломается перенос
    /// установки, а winws2 всё равно резолвит их сам.
    /// </para>
    /// </remarks>
    /// <param name="excludeList">
    /// Файл имён, которые десинку трогать нельзя. <c>null</c> либо пустой
    /// путь — ключ не добавляется вовсе, и командная строка остаётся ровно
    /// такой, какой её задумал автор пресета.
    /// </param>
    /// <param name="own">
    /// Свои профили: имена, которым человек выбрал рецепт руками.
    /// </param>
    /// <param name="gameFilter">
    /// Дописать секции game filter (см. <see cref="GameFilter"/>). Выключенный
    /// не меняет в строке ничего — ни секций, ни перехвата.
    /// </param>
    /// <param name="tunnelServers">
    /// Адреса серверов туннеля: их пакеты winws2 не перехватывает вовсе
    /// (см. <see cref="TunnelCapture"/>). Без адресов строка остаётся как была.
    /// </param>
    /// <param name="tunnelFakeRange">
    /// Диапазон подменных адресов туннеля: соединения на них идут в VPN,
    /// и десинк их тоже не перехватывает.
    /// </param>
    /// <param name="udpOff">
    /// Сети, UDP к которым десинк не перехватывает (<see cref="UdpOffDesync"/>).
    /// </param>
    /// <param name="tunAddresses">
    /// Адреса нашего TUN: пакеты по дороге в туннель и из него десинк не видит,
    /// они пройдут через него на выходе из sing-box.
    /// </param>
    /// <param name="capture">
    /// Ширина перехвата поверх пресета (<see cref="PresetCapture"/>). Ставится
    /// до game filter: тот расширяет уже выбранный уровень, а не наоборот.
    /// </param>
    /// <param name="keepList">
    /// Дыры в щите: имена внутри его зон, которым человек оставил десинк
    /// (<see cref="DefaultKeepListPath"/>). Пустой или <c>null</c> — щит как был.
    /// </param>
    /// <param name="lans">
    /// Виртуальные локалки Радмина и Hamachi: десинк их не перехватывает
    /// (<see cref="TunnelCapture"/>). Без сетей строка остаётся как была.
    /// </param>
    /// <param name="zapretRoot">Корень установки Zapret — нужен для проверки сетей и списков пресета.</param>
    /// <param name="processDesync">
    /// Правила десинка по процессам (<c>--applist</c> / <c>--filter-applist</c>):
    /// программы «напрямую» (щит) и программы со своим рецептом.
    /// </param>
    public static IReadOnlyList<string> Build(
        ZapretPreset preset,
        string? excludeList = null,
        IReadOnlyList<OwnDesyncProfile>? own = null,
        bool gameFilter = false,
        IReadOnlyList<IPAddress>? tunnelServers = null,
        string? tunnelFakeRange = null,
        IReadOnlyList<string>? udpOff = null,
        IReadOnlyList<IPAddress>? tunAddresses = null,
        Core.CaptureWidth capture = Core.CaptureWidth.Preset,
        string? keepList = null,
        IReadOnlyList<string>? lans = null,
        string? zapretRoot = null,
        ProcessDesyncConfig? processDesync = null,
        TunnelServerDesyncProfile? tunnelServerDesync = null,
        IpSetDesyncConfig? ipSetDesync = null)
    {
        var arguments = BuildPreset(preset, excludeList, own, keepList, processDesync, zapretRoot, tunnelServerDesync, ipSetDesync);

        // Пересчёт окна — во все секции TCP, и в щит, и в свои профили (ScaleRamp).
        ScaleRamp.Apply(arguments, zapretRoot);

        PresetCapture.Apply(arguments, capture);

        // Авто-десинк прямого DoT (порт 853) и нестандартных портов DoH требует, чтобы WinDivert
        // отдавал эти порты в winws2 даже при узком захвате «Только сайты».
        if (own is { Count: > 0 })
        {
            var extraTcpPorts = own
                .Where(p => !string.IsNullOrWhiteSpace(p.Ports))
                .SelectMany(p => p.Ports!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Select(tok => int.TryParse(tok, NumberStyles.None, CultureInfo.InvariantCulture, out int port) ? port : 0)
                .Where(port => port is > 0 and <= 65535 && port != 80 && port != 443)
                .Distinct()
                .ToList();

            if (extraTcpPorts.Count > 0)
                GameFilter.EnsureTcpPorts(arguments, extraTcpPorts);
        }

        // Десинк TCP-серверов VPN: расширяем --wf-tcp-out на нестандартные порты серверов
        // (например 8443/2053), чтобы WinDivert отдавал их даже при узком захвате «Только сайты».
        if (tunnelServerDesync is { Ports.Count: > 0, Steps.Count: > 0 } && HasEntries(tunnelServerDesync.IpSetPath))
        {
            var serverExtraPorts = tunnelServerDesync.Ports
                .Where(port => port is > 0 and <= 65535 && port != 80 && port != 443)
                .Distinct()
                .ToList();

            if (serverExtraPorts.Count > 0)
                GameFilter.EnsureTcpPorts(arguments, serverExtraPorts);
        }

        // Если у программ или списков адресов включён точечный Game Filter или игровой UDP-рецепт,
        // автоматически расширяем перехват WinDivert на игровые порты 1024-65535
        // (после PresetCapture, чтобы работало даже при узком захвате «Только сайты»).
        bool widenTcp = false;
        bool widenUdp = false;

        if (processDesync is { HasAny: true } && !HasConntrackDisabled(preset))
        {
            widenTcp |= processDesync.UdpProfiles.Any(p => !p.IsPass && p.NeedsWideTcp && HasEntries(p.AppListPath));
            widenUdp |= processDesync.UdpProfiles.Any(p => !p.IsPass && p.NeedsWideUdp && HasEntries(p.AppListPath));
        }

        // Адресные профили (--ipset=) не требуют conntrack и работают даже при --ctrack-disable=1.
        if (ipSetDesync is { HasAny: true })
        {
            widenTcp |= ipSetDesync.UdpProfiles.Any(p => !p.IsPass && p.NeedsWideTcp && HasEntries(p.IpSetPath));
            widenUdp |= ipSetDesync.UdpProfiles.Any(p => !p.IsPass && p.NeedsWideUdp && HasEntries(p.IpSetPath));
        }

        if (widenTcp || widenUdp)
            GameFilter.WidenPorts(arguments, widenTcp, widenUdp);

        if (gameFilter)
            GameFilter.Apply(arguments);

        TunnelCapture.Apply(arguments, tunnelServers, tunnelFakeRange, udpOff, tunAddresses, lans);

        // Порты пробы рецептов — пробному winws2 (27.10): иначе рецепт
        // проверялся бы поверх десинка, а не сам по себе.
        TunnelCapture.KeepProbesOut(arguments);

        return arguments;
    }

    /// <summary>
    /// Выключен ли conntrack в глобальных аргументах пресета (<c>--ctrack-disable</c> / <c>=1</c>).
    /// </summary>
    /// <remarks>
    /// В <c>winws2</c> сочетание <c>--ctrack-disable=1</c> и <c>--filter-applist</c>
    /// завершает процесс с ошибкой на старте (проверено 17.12 на <c>v1.0.9-136</c>).
    /// </remarks>
    public static bool HasConntrackDisabled(ZapretPreset preset) =>
        HasConntrackDisabled(preset.GlobalArguments);

    /// <inheritdoc cref="HasConntrackDisabled(ZapretPreset)"/>
    public static bool HasConntrackDisabled(IReadOnlyList<string> arguments) =>
        arguments.Any(a =>
            a.Equals("--ctrack-disable", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--ctrack-disable=1", StringComparison.OrdinalIgnoreCase));

    private static List<string> BuildPreset(
        ZapretPreset preset,
        string? excludeList,
        IReadOnlyList<OwnDesyncProfile>? own,
        string? keepList = null,
        ProcessDesyncConfig? processDesync = null,
        string? zapretRoot = null,
        TunnelServerDesyncProfile? tunnelServerDesync = null,
        IpSetDesyncConfig? ipSetDesync = null)
    {
        var arguments = new List<string>();

        // Профили по процессам (--applist) несовместимы с --ctrack-disable=1:
        // без conntrack winws2 не запускается вовсе, поэтому при таком стороннем
        // пресете пропускаем программные профили и не роняем десинк.
        bool useProcessDesync = processDesync is { HasAny: true } && !HasConntrackDisabled(preset);
        bool processDirect = useProcessDesync && HasEntries(processDesync!.DirectAppListPath);

        var processPass = new List<(string ListName, ProcessDesyncProfile Profile)>();
        var processActive = new List<(string ListName, ProcessDesyncProfile Profile)>();
        var processUdpPass = new List<(string ListName, ProcessUdpDesyncProfile Profile)>();
        var processUdpActive = new List<(string ListName, ProcessUdpDesyncProfile Profile)>();

        if (useProcessDesync)
        {
            int passIndex = 0;
            int activeIndex = 0;
            int udpPassIndex = 0;
            int udpActiveIndex = 0;

            foreach (var profile in processDesync!.Profiles)
            {
                if (profile.Steps.Count == 0 || !HasEntries(profile.AppListPath))
                    continue;

                if (RecipeCatalog.IsPass(profile.Steps))
                    processPass.Add(($"nz_app_p{passIndex++}", profile));
                else
                    processActive.Add(($"nz_app_r{activeIndex++}", profile));
            }

            foreach (var udpProfile in processDesync.UdpProfiles)
            {
                if (!HasEntries(udpProfile.AppListPath))
                    continue;

                if (udpProfile.IsPass)
                    processUdpPass.Add(($"nz_app_up{udpPassIndex++}", udpProfile));
                else if (udpProfile.IsGameFilterTcp || udpProfile.Steps.Count > 0)
                    processUdpActive.Add(($"nz_app_u{udpActiveIndex++}", udpProfile));
            }
        }

        // Адресные профили (--ipset=): UDP-щит (udp_recipe: pass) идёт в самом верху,
        // а TCP- и активные UDP-/игровые профили встают ПОСЛЕ доменных секций пресета
        // (перед глобальным GameFilter), чтобы не красть сайты на общих облаках у их
        // доменных секций (отмена запрета от 19.10, 23.12). Одноимённые чисто-адресные
        // секции пресета по тому же протоколу уступают выбранному пользователем рецепту.
        var ipSetPass = new List<IpSetDesyncProfile>();
        var ipSetActive = new List<IpSetDesyncProfile>();
        var ipSetUdpPass = new List<IpSetUdpDesyncProfile>();
        var ipSetUdpActive = new List<IpSetUdpDesyncProfile>();
        var overriddenTcpLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overriddenUdpLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (ipSetDesync is { HasAny: true })
        {
            foreach (var profile in ipSetDesync.Profiles)
            {
                if (profile.Steps.Count == 0 || !HasEntries(profile.IpSetPath))
                    continue;

                if (RecipeCatalog.IsPass(profile.Steps))
                    ipSetPass.Add(profile);
                else
                    ipSetActive.Add(profile);

                foreach (var src in profile.SourceLists)
                    overriddenTcpLists.Add(AddressSectionsOff.Bare(src));
            }

            foreach (var udpProfile in ipSetDesync.UdpProfiles)
            {
                if (!HasEntries(udpProfile.IpSetPath))
                    continue;

                if (udpProfile.IsPass)
                {
                    ipSetUdpPass.Add(udpProfile);
                    foreach (var src in udpProfile.SourceLists)
                        overriddenUdpLists.Add(AddressSectionsOff.Bare(src));
                }
                else if (udpProfile.IsGameFilterTcp || udpProfile.Steps.Count > 0)
                {
                    ipSetUdpActive.Add(udpProfile);
                    var targetSet = udpProfile.IsGameFilterTcp ? overriddenTcpLists : overriddenUdpLists;
                    foreach (var src in udpProfile.SourceLists)
                        targetSet.Add(AddressSectionsOff.Bare(src));
                }
            }
        }

        // Щиты «не трогать» — самыми первыми профилями, раньше и пресета, и своих
        // рецептов. Программный щит (--filter-applist без портов и Lua) идёт ещё
        // раньше доменного: так он закрывает весь TCP/UDP/ICMP программы до любого
        // фильтра и не тратит LuaJIT. До первого --new у пресета лежат вперемешку
        // глобальные ключи и его первый профиль; глобальные от места не зависят,
        // поэтому идут вперёд, а первый профиль — после щитов, своим --new.
        // Без щитов и --applist голова остаётся ровно как в файле.
        bool hasTunnelServerDesync = tunnelServerDesync is { Steps.Count: > 0, Ports.Count: > 0 }
            && HasEntries(tunnelServerDesync.IpSetPath);
        bool tunnelServerAppList = hasTunnelServerDesync
            && !HasConntrackDisabled(preset)
            && HasEntries(tunnelServerDesync!.SingBoxAppListPath);

        bool shielded = HasEntries(excludeList);
        bool rewriteHead = shielded || hasTunnelServerDesync || processDirect || processPass.Count > 0
            || processActive.Count > 0 || processUdpPass.Count > 0 || processUdpActive.Count > 0
            || ipSetUdpPass.Count > 0;
        bool emittedProfile = !rewriteHead;

        if (rewriteHead)
        {
            var (globals, firstProfile) = SplitGlobals(preset.GlobalArguments);

            arguments.AddRange(globals);

            if (tunnelServerAppList)
                arguments.Add($"--applist={TunnelServerDesync.AppListName}:@{Forward(tunnelServerDesync!.SingBoxAppListPath!)}");

            if (processDirect)
                arguments.Add($"--applist=nz_app_direct:@{Forward(processDesync!.DirectAppListPath!)}");

            foreach (var (listName, profile) in processPass)
                arguments.Add($"--applist={listName}:@{Forward(profile.AppListPath)}");

            foreach (var (listName, profile) in processUdpPass)
                arguments.Add($"--applist={listName}:@{Forward(profile.AppListPath)}");

            foreach (var (listName, profile) in processActive)
                arguments.Add($"--applist={listName}:@{Forward(profile.AppListPath)}");

            foreach (var (listName, profile) in processUdpActive)
                arguments.Add($"--applist={listName}:@{Forward(profile.AppListPath)}");

            // Десинк TCP-серверов VPN — самым первым профилем (выше щита, чтобы
            // срабатывал даже на REALITY с российским SNI; при --filter-applist=sing-box.exe
            // обычные программы на том же CDN/VPS не затрагиваются).
            if (hasTunnelServerDesync)
            {
                arguments.AddRange(TunnelServerDesync.BuildProfile(tunnelServerDesync!, tunnelServerAppList, leadingNew: false));
                emittedProfile = true;
            }

            if (processDirect)
            {
                if (emittedProfile)
                    arguments.Add("--new");

                arguments.Add("--name=NetZapret: программы напрямую");
                arguments.Add("--filter-applist=nz_app_direct");
                emittedProfile = true;
            }

            foreach (var (listName, profile) in processPass)
            {
                if (emittedProfile)
                    arguments.Add("--new");

                // Щит только на TCP: если у программы одновременно выбран активный UDP-рецепт,
                // он должен получить свой UDP-трафик ниже, не перекрытый полным щитом.
                arguments.Add($"--name=NetZapret: программа ({profile.Name})");
                arguments.Add("--filter-tcp=*");
                arguments.Add($"--filter-applist={listName}");
                emittedProfile = true;
            }

            foreach (var (listName, _) in processUdpPass)
            {
                if (emittedProfile)
                    arguments.Add("--new");

                arguments.Add("--name=NetZapret: программа UDP не трогать");
                arguments.Add("--filter-udp=*");
                arguments.Add($"--filter-applist={listName}");
                emittedProfile = true;
            }

            foreach (var udpPass in ipSetUdpPass)
            {
                if (emittedProfile)
                    arguments.Add("--new");

                arguments.Add("--name=NetZapret: адреса UDP не трогать");
                arguments.Add("--filter-udp=*");
                arguments.Add($"--ipset={Forward(udpPass.IpSetPath)}");
                emittedProfile = true;
            }

            if (shielded)
            {
                if (emittedProfile)
                    arguments.Add("--new");

                arguments.AddRange(Shield(excludeList!, HasEntries(keepList) ? keepList : null));
                emittedProfile = true;
            }

            if (firstProfile.Count > 0)
            {
                if (emittedProfile)
                    arguments.Add("--new");

                arguments.AddRange(firstProfile);
                emittedProfile = true;
            }
        }
        else
        {
            arguments.AddRange(preset.GlobalArguments);
        }

        // Если голова пресета переписывалась, но ни щит, ни первый профиль не выпустились
        // (кастомный пресет начинается с --new), первый идущий ниже профиль обязан встать
        // без ведущего --new, иначе перед ним появится пустой всеядный профиль #0.
        void AppendProfile(List<string> profileArgs)
        {
            if (!emittedProfile && profileArgs.Count > 0 && profileArgs[0] == "--new")
                profileArgs.RemoveAt(0);

            arguments.AddRange(profileArgs);
            emittedProfile = true;
        }

        bool IsOverriddenPresetSection(ZapretSection section)
        {
            if (overriddenTcpLists.Count == 0 && overriddenUdpLists.Count == 0)
                return false;

            bool byAddressOnly = section.IpSetPaths.Count > 0
                && section.HostListPaths.Count == 0
                && section.InlineDomains.Count == 0
                && !section.RawArguments.Any(a => a.StartsWith("--ipset-ip=", StringComparison.OrdinalIgnoreCase));

            if (!byAddressOnly)
                return false;

            bool hasTcp = section.RawArguments.Any(a => a.StartsWith("--filter-tcp=", StringComparison.OrdinalIgnoreCase));
            bool hasUdp = section.RawArguments.Any(a => a.StartsWith("--filter-udp=", StringComparison.OrdinalIgnoreCase));

            if (hasTcp && !hasUdp && overriddenTcpLists.Count > 0
                && section.IpSetPaths.All(p => overriddenTcpLists.Contains(AddressSectionsOff.Bare(p))))
            {
                return true;
            }

            if (hasUdp && !hasTcp && overriddenUdpLists.Count > 0
                && section.IpSetPaths.All(p => overriddenUdpLists.Contains(AddressSectionsOff.Bare(p))))
            {
                return true;
            }

            return false;
        }

        void AppendSection(ZapretSection section)
        {
            if (IsOverriddenPresetSection(section))
                return;

            int start = arguments.Count;
            AddSection(arguments, section, excludeList, shielded);
            if (!emittedProfile && arguments.Count > start && arguments[start] == "--new")
                arguments.RemoveAt(start);
            if (arguments.Count > start)
                emittedProfile = true;
        }

        // Свои профили делятся на два уровня приоритета:
        //   1. Явный «pass» («не трогать») — всегда выше всего (после щита),
        //      чтобы запрет десинка уважали даже секции автонастройки.
        //   2. Обычные свои рецепты — стоят выше секций пресета, НО ниже узких
        //      секций автонастройки YouTube и Discord (AutoTuneOverrides.IsPrioritySection,
        //      отчёт NZ-511935 14.12): иначе старый рецепт из rules.user.yaml на
        //      googlevideo.com или discord.com перехватывал трафик раньше подобранного
        //      автонастройкой рецепта. Доменные рецепты стоят выше программных, чтобы
        //      точечный рецепт на сайт перебивал общий рецепт на всю программу.
        // Когда обычных своих профилей нет, все секции пресета идут подряд в исходном порядке.
        var ownPass = new List<OwnDesyncProfile>();
        var ownActive = new List<OwnDesyncProfile>();

        foreach (var profile in own ?? [])
        {
            if (profile.Steps.Count == 0 || string.IsNullOrWhiteSpace(profile.HostListPath))
                continue;

            if (RecipeCatalog.IsPass(profile.Steps))
                ownPass.Add(profile);
            else
                ownActive.Add(profile);
        }

        foreach (var profile in ownPass)
            AppendProfile(OwnProfile(profile, excludeList, shielded));

        string? ruIpsetRel = ResolveRuIpsetRel(zapretRoot);
        bool useExcludeIpset = string.IsNullOrWhiteSpace(zapretRoot)
            || File.Exists(Path.Combine(zapretRoot, "lists", "ipset-exclude.txt"));

        // Разделяем адресные профили по классам трафика, чтобы одновременно
        // защитить доменные секции пресета и не проигрывать широким адресным
        // секциям пресета (Amazon UDP, Discord UDP, discord.com IP fallback, Все сайты):
        //   1) игровые/UDP-профили на портах 1024-65535 (без 443 и без TCP) не могут
        //      перехватить ни одну доменную секцию — встают выше обычных секций пресета
        //      (исправляет перехват 14/15 сетей Discord Voice в Discord UDP и 11/17 сетей
        //      Roblox в Amazon UDP на полном V14);
        //   2) udp-quic (порт 443) встаёт после доменных QUIC-секций пресета, но раньше
        //      широких адресных/всеобщих UDP-секций (Discord UDP, Amazon UDP, Все сайты UDP);
        //   3) TCP-профили (--ipset=, включая pass и game-filter TCP) встают после всех
        //      доменных секций пресета, RU-исключений и YT FIX, но раньше финальных
        //      резервных TCP-секций (discord.com IP fallback и catch-all «Все сайты»).
        var ipSetUdpGaming = new List<IpSetUdpDesyncProfile>();
        var ipSetUdpQuic = new List<IpSetUdpDesyncProfile>();
        var ipSetTcpGameFilter = new List<IpSetUdpDesyncProfile>();

        foreach (var udpProfile in ipSetUdpActive)
        {
            if (udpProfile.IsGameFilterTcp)
                ipSetTcpGameFilter.Add(udpProfile);
            else if (PortsInclude443(udpProfile.Ports))
                ipSetUdpQuic.Add(udpProfile);
            else
                ipSetUdpGaming.Add(udpProfile);
        }

        bool hasBeforePreset = ownActive.Count > 0
            || processActive.Count > 0
            || processUdpActive.Count > 0
            || ipSetUdpGaming.Count > 0;

        var remainingSections = new List<ZapretSection>(preset.Sections.Count);

        if (hasBeforePreset)
        {
            foreach (var section in preset.Sections)
            {
                if (AutoTuneOverrides.IsPrioritySection(section))
                    AppendSection(section);
                else if (!IsOverriddenPresetSection(section))
                    remainingSections.Add(section);
            }

            foreach (var profile in ownActive)
                AppendProfile(OwnProfile(profile, excludeList, shielded));

            foreach (var (listName, profile) in processActive)
                AppendProfile(ProcessProfile(profile, listName, ruIpsetRel));

            foreach (var (listName, udpProfile) in processUdpActive)
                AppendProfile(ProcessUdpProfile(udpProfile, listName, ruIpsetRel, useExcludeIpset));

            foreach (var udpProfile in ipSetUdpGaming)
                AppendProfile(IpSetUdpProfile(udpProfile, ruIpsetRel, useExcludeIpset));

            if (processUdpActive.Count > 0)
            {
                GameFilter.EnsureModulesAndBlobs(
                    arguments,
                    processUdpActive.SelectMany(p => p.Profile.RequiredBlobs));
            }
        }
        else
        {
            foreach (var section in preset.Sections)
            {
                if (!IsOverriddenPresetSection(section))
                    remainingSections.Add(section);
            }
        }

        bool hasIpSetTcp = ipSetPass.Count > 0 || ipSetActive.Count > 0 || ipSetTcpGameFilter.Count > 0;
        int quicInsertAt = ipSetUdpQuic.Count > 0 ? FindIpSetUdpQuicInsertIndex(remainingSections) : -1;
        int tcpInsertAt = hasIpSetTcp ? FindIpSetTcpInsertIndex(remainingSections) : -1;

        void EmitIpSetUdpQuic()
        {
            foreach (var udpProfile in ipSetUdpQuic)
                AppendProfile(IpSetUdpProfile(udpProfile, ruIpsetRel, useExcludeIpset));
        }

        void EmitIpSetTcp()
        {
            foreach (var profile in ipSetPass)
                AppendProfile(IpSetPassProfile(profile));

            foreach (var profile in ipSetActive)
                AppendProfile(IpSetProfile(profile, ruIpsetRel, useExcludeIpset));

            foreach (var udpProfile in ipSetTcpGameFilter)
                AppendProfile(IpSetUdpProfile(udpProfile, ruIpsetRel, useExcludeIpset));
        }

        for (int i = 0; i < remainingSections.Count; i++)
        {
            if (i == quicInsertAt)
                EmitIpSetUdpQuic();
            if (i == tcpInsertAt)
                EmitIpSetTcp();

            AppendSection(remainingSections[i]);
        }

        if (quicInsertAt == remainingSections.Count)
            EmitIpSetUdpQuic();
        if (tcpInsertAt == remainingSections.Count)
            EmitIpSetTcp();

        if (ipSetUdpActive.Count > 0)
        {
            GameFilter.EnsureModulesAndBlobs(
                arguments,
                ipSetUdpActive.SelectMany(p => p.RequiredBlobs));
        }

        return arguments;
    }

    private static bool PortsInclude443(string ports) =>
        !string.IsNullOrWhiteSpace(ports) && SynSections.PortsInclude(ports, 443);

    private static bool HasHostFilter(ZapretSection section) =>
        section.HostListPaths.Count > 0 || section.InlineDomains.Count > 0;

    private static bool HasUdpFilter(ZapretSection section) =>
        section.RawArguments.Any(a => a.StartsWith("--filter-udp=", StringComparison.OrdinalIgnoreCase));

    private static bool HasTcpFilter(ZapretSection section) =>
        section.RawArguments.Any(a => a.StartsWith("--filter-tcp=", StringComparison.OrdinalIgnoreCase));

    private static bool HasIpFilter(ZapretSection section) =>
        section.IpSetPaths.Count > 0
        || section.RawArguments.Any(a => a.StartsWith("--ipset-ip=", StringComparison.OrdinalIgnoreCase));

    private static bool HasL7Filter(ZapretSection section) =>
        section.RawArguments.Any(a => a.StartsWith("--filter-l7=", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Позиция вставки адресных профилей <c>udp-quic</c> (порт 443): строго после последней
    /// доменной UDP-секции пресета и перед первой широкой не-доменной UDP-секцией после неё
    /// (Discord UDP, Amazon UDP, Все сайты UDP).
    /// </summary>
    private static int FindIpSetUdpQuicInsertIndex(IReadOnlyList<ZapretSection> sections)
    {
        int afterDomainUdp = 0;
        for (int i = 0; i < sections.Count; i++)
        {
            if (HasHostFilter(sections[i]) && HasUdpFilter(sections[i]))
                afterDomainUdp = i + 1;
        }

        for (int i = afterDomainUdp; i < sections.Count; i++)
        {
            if (!HasHostFilter(sections[i]) && HasUdpFilter(sections[i]))
                return i;
        }

        return sections.Count;
    }

    /// <summary>
    /// Позиция вставки адресных TCP-профилей (<c>--ipset=</c>): строго после всех доменных
    /// секций пресета, RU-исключений и <c>nz_first2</c> (YT FIX), но перед финальными
    /// резервными TCP-секциями (<c>discord.com (IP fallback)</c> и catch-all «Все сайты»).
    /// </summary>
    private static int FindIpSetTcpInsertIndex(IReadOnlyList<ZapretSection> sections)
    {
        int minIndex = 0;
        for (int i = 0; i < sections.Count; i++)
        {
            var s = sections[i];
            if (HasHostFilter(s)
                || s.IpSetPaths.Any(p => string.Equals(AddressSectionsOff.Bare(p), "ipset-ru.txt", StringComparison.OrdinalIgnoreCase))
                || s.RawArguments.Any(a => a.Contains("nz_first2:syn", StringComparison.OrdinalIgnoreCase)))
            {
                minIndex = i + 1;
            }
        }

        for (int i = minIndex; i < sections.Count; i++)
        {
            if (IsTailTcpFallbackSection(sections[i]))
                return i;
        }

        return sections.Count;
    }

    private static bool IsTailTcpFallbackSection(ZapretSection section)
    {
        if (!HasTcpFilter(section) || HasUdpFilter(section) || HasHostFilter(section))
            return false;

        // 1) «discord.com (IP fallback)» на ipset-discord.txt (3,4 млн IP Cloudflare/Google/Amazon).
        if (section.IpSetPaths.Count > 0
            && section.IpSetPaths.All(p => string.Equals(AddressSectionsOff.Bare(p), "ipset-discord.txt", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // 2) Всеядная TCP-секция без hostlist, ipset и filter-l7 («Все сайты (айпи)» в circular/ALL).
        return !HasIpFilter(section) && !HasL7Filter(section);
    }

    private static string? ResolveRuIpsetRel(string? zapretRoot)
    {
        if (string.IsNullOrWhiteSpace(zapretRoot))
            return "lists/ipset-ru.txt";

        if (File.Exists(Path.Combine(zapretRoot, "lists", "nz-ipset-ru.txt")))
            return "lists/nz-ipset-ru.txt";

        if (File.Exists(Path.Combine(zapretRoot, "lists", "ipset-ru.txt")))
            return "lists/ipset-ru.txt";

        return null;
    }

    /// <summary>
    /// Профиль программы с выбранным рецептом десинка (<c>--filter-applist</c>).
    /// </summary>
    /// <remarks>
    /// Не ставит <c>--hostlist-exclude</c>: в <c>winws2</c> любой хостлист переводит профиль
    /// в режим <c>!PROFILE_HOSTLISTS_EMPTY</c> и отключает срабатывание на SYN, голых IP и UDP.
    /// От российских сетей защищает <c>--ipset-exclude=lists/ipset-ru.txt</c>, а от исключённых
    /// доменов — стоящий выше щит <c>NetZapret: не трогать</c>.
    /// </remarks>
    private static List<string> ProcessProfile(ProcessDesyncProfile profile, string listName, string? ruIpsetRel)
    {
        var arguments = new List<string>
        {
            "--new",
            $"--name=NetZapret: программа ({profile.Name})",
            "--filter-tcp=*",
            $"--filter-applist={listName}",
        };

        if (!string.IsNullOrWhiteSpace(ruIpsetRel))
            arguments.Add($"--ipset-exclude={ruIpsetRel}");

        arguments.Add(OutRange);

        foreach (var step in profile.Steps)
            arguments.Add($"--lua-desync={step}");

        return arguments;
    }

    /// <summary>
    /// UDP- или игровой профиль отдельной программы (<c>--filter-applist</c>).
    /// </summary>
    /// <remarks>
    /// Исключает локальные/RFC1918 сети (<c>lists/ipset-exclude.txt</c>) и российские подсети
    /// (<c>lists/nz-ipset-ru.txt</c> / <c>lists/ipset-ru.txt</c>), чтобы поддельные UDP-пакеты не ломали локальные игры и российские серверы.
    /// Хостлист-исключения не ставятся (как в <see cref="ProcessProfile"/>: ломают работу по голым IP/UDP).
    /// </remarks>
    private static List<string> ProcessUdpProfile(
        ProcessUdpDesyncProfile profile,
        string listName,
        string? ruIpsetRel,
        bool useExcludeIpset)
    {
        var arguments = new List<string>
        {
            "--new",
            $"--name=NetZapret: программа ({profile.Name})",
            profile.IsGameFilterTcp ? $"--filter-tcp={profile.Ports}" : $"--filter-udp={profile.Ports}",
            $"--filter-applist={listName}",
        };

        if (useExcludeIpset)
            arguments.Add("--ipset-exclude=lists/ipset-exclude.txt");

        if (!string.IsNullOrWhiteSpace(ruIpsetRel))
            arguments.Add($"--ipset-exclude={ruIpsetRel}");

        if (!string.IsNullOrWhiteSpace(profile.OutRange))
            arguments.Add(profile.OutRange);

        if (profile.IsGameFilterTcp)
        {
            arguments.AddRange(GameFilter.TcpSteps);
            return arguments;
        }

        if (!string.IsNullOrWhiteSpace(profile.Payload))
            arguments.Add(profile.Payload);

        foreach (var step in profile.Steps)
            arguments.Add($"--lua-desync={step}");

        return arguments;
    }

    /// <summary>
    /// Пустой TCP-щит для списка адресов (<c>recipe: pass</c>): стоит после доменных секций пресета
    /// и перед глобальным <see cref="GameFilter"/> — не трогает сайты выше и защищает подсети списка от Game Filter.
    /// </summary>
    private static List<string> IpSetPassProfile(IpSetDesyncProfile profile) =>
    [
        "--new",
        $"--name=NetZapret: адреса ({profile.Name})",
        "--filter-tcp=*",
        $"--ipset={Forward(profile.IpSetPath)}",
    ];

    /// <summary>TCP-профиль для списка адресов (<c>--ipset=</c>) со своим рецептом десинка.</summary>
    private static List<string> IpSetProfile(
        IpSetDesyncProfile profile,
        string? ruIpsetRel,
        bool useExcludeIpset)
    {
        var arguments = new List<string>
        {
            "--new",
            $"--name=NetZapret: адреса ({profile.Name})",
            "--filter-tcp=*",
            $"--ipset={Forward(profile.IpSetPath)}",
        };

        if (useExcludeIpset)
            arguments.Add("--ipset-exclude=lists/ipset-exclude.txt");

        if (!string.IsNullOrWhiteSpace(ruIpsetRel))
            arguments.Add($"--ipset-exclude={ruIpsetRel}");

        arguments.Add(OutRange);

        foreach (var step in profile.Steps)
            arguments.Add($"--lua-desync={step}");

        return arguments;
    }

    /// <summary>UDP- или игровой профиль для списка адресов (<c>--ipset=</c>).</summary>
    private static List<string> IpSetUdpProfile(
        IpSetUdpDesyncProfile profile,
        string? ruIpsetRel,
        bool useExcludeIpset)
    {
        var arguments = new List<string>
        {
            "--new",
            $"--name=NetZapret: адреса ({profile.Name})",
            profile.IsGameFilterTcp ? $"--filter-tcp={profile.Ports}" : $"--filter-udp={profile.Ports}",
            $"--ipset={Forward(profile.IpSetPath)}",
        };

        if (useExcludeIpset)
            arguments.Add("--ipset-exclude=lists/ipset-exclude.txt");

        if (!string.IsNullOrWhiteSpace(ruIpsetRel))
            arguments.Add($"--ipset-exclude={ruIpsetRel}");

        if (!string.IsNullOrWhiteSpace(profile.OutRange))
            arguments.Add(profile.OutRange);

        if (profile.IsGameFilterTcp)
        {
            arguments.AddRange(GameFilter.TcpSteps);
            return arguments;
        }

        if (!string.IsNullOrWhiteSpace(profile.Payload))
            arguments.Add(profile.Payload);

        foreach (var step in profile.Steps)
            arguments.Add($"--lua-desync={step}");

        return arguments;
    }
    /// пробы (<see cref="Core.ProbePorts"/>) и профили — один рецепт либо пресет целиком.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Подбор маршрута (27.10) проверяет рецепт, не останавливая десинк: основной
    /// winws2 порты пробы не перехватывает (<see cref="TunnelCapture.KeepProbesOut"/>),
    /// а этот перехватывает только их. Профиль рецепта собирается тем же кодом,
    /// что свой профиль в основной строке, — иначе проверка мерила бы не то,
    /// что потом применится.
    /// </para>
    /// <para>
    /// Без рецепта — пресет целиком, без щита и своих профилей: так проверяется
    /// «десинк по умолчанию» у имени, которое сейчас идёт напрямую.
    /// </para>
    /// </remarks>
    /// <returns><c>null</c> — у пресета свой <c>--wf-raw-filter</c> файлом, и перехват к портам пробы не сузить.</returns>
    public static IReadOnlyList<string>? ProbeLine(ZapretPreset preset, OwnDesyncProfile? recipe, string? zapretRoot = null)
    {
        List<string> arguments;

        if (recipe is null)
        {
            arguments = [.. preset.GlobalArguments];
            AddSections(arguments, preset, excludeList: null, shielded: false);
            ScaleRamp.Apply(arguments, zapretRoot);
        }
        else
        {
            // Без первого профиля пресета: он стоит в голове, до первого --new,
            // и иначе тоже взялся бы за пакеты пробы.
            var (globals, _) = SplitGlobals(preset.GlobalArguments);
            var own = OwnProfile(recipe, excludeList: null, shielded: false);

            // И без своего --new: с ним перед рецептом оставался профиль из
            // одних глобальных ключей. winws2 считает его пользовательским
            // («2 user defined desync profile(s)» в --dry-run), фильтров у него
            // нет — подходит под любой пакет, и пакеты пробы доставались ему,
            // а не рецепту. Так 27.10 на i.ytimg.com, который пресет открывает,
            // «не помог» ни один из 17 рецептов.
            if (own[0] == "--new")
                own.RemoveAt(0);

            arguments = [.. globals, .. own];
        }

        return TunnelCapture.OnlyProbes(arguments) ? arguments : null;
    }

    /// <summary>
    /// Строка пробного winws2 с малым окном TCP (<c>nz_first2:syn:always</c> + <c>nz_first2</c>)
    /// строго на один IP-адрес и порты пробы (<see cref="Core.ProbePorts"/>).
    /// </summary>
    /// <remarks>
    /// Отличает фильтр по первому пакету ответа сервера TLS (<c>16 03 03</c>, октябрь 2026)
    /// от жёсткого бана IP-адреса: если с окном в 2 байта до первых байт ответа сервер открывается,
    /// то сам адрес достижим и блокировка снимается малым окном, а не только VPN.
    /// </remarks>
    public static IReadOnlyList<string>? SmallWindowProbeLine(
        ZapretPreset preset,
        IPAddress targetIp,
        string? zapretRoot = null)
    {
        if (zapretRoot is not null)
        {
            var luaFile = Path.Combine(zapretRoot, "lua", "nz-video.lua");
            if (!File.Exists(luaFile))
                return null;
        }

        var (globals, _) = SplitGlobals(preset.GlobalArguments);

        if (!globals.Contains(YoutubeAddon.LuaInit))
            globals.Add(YoutubeAddon.LuaInit);

        var arguments = new List<string>(globals)
        {
            "--name=NetZapret: проба малого окна",
            "--filter-tcp=443",
            $"--ipset-ip={targetIp}",
            "--lua-desync=nz_first2:syn:always",
            "--lua-desync=nz_first2",
        };

        return TunnelCapture.OnlyProbes(arguments) ? arguments : null;
    }

    /// <summary>Свой профиль — имена, которым выбран рецепт.</summary>
    private static List<string> OwnProfile(OwnDesyncProfile profile, string? excludeList, bool shielded)
    {
        var arguments = new List<string>
        {
            "--new",
            $"--name=NetZapret: {profile.Name}",
        };

        {
            // Порты те же, что у подменяемой секции. Зашитое 80,443 стоило
            // дорого: у Discord секция объявлена на восьми портах, и пять
            // из них — запасные HTTPS у Cloudflare, куда клиент уходит сам,
            // когда сеть ведёт себя плохо. Профиль забирал имя себе, а его
            // трафик на 2053 или 8443 не видел вовсе.
            //
            // Кроме «не трогать»: у него фильтры щита, весь TCP и QUIC. Рецепт
            // чинит то, что чинила бы секция, и её портов ему довольно; pass
            // обещает, что имя не тронет никто, — а соединение на порт вне
            // списка секции и QUIC прошли бы мимо него к пресету.
            if (RecipeCatalog.IsPass(profile.Steps))
            {
                arguments.Add("--filter-tcp=*");
                arguments.Add("--filter-udp=443");
            }
            else
            {
                arguments.Add("--filter-tcp="
                    + (string.IsNullOrWhiteSpace(profile.Ports) ? PresetPorts.Default : profile.Ports));
            }

            // Прямые слэши, а не обратные. winws2 разбирает аргументы по правилам
            // Cygwin (родная сборка с 07.10 их повторяет), и обратный слэш
            // проходит у него как знак экранирования: путь доезжал без
            // разделителей вовсе. Прямые понимают и Windows, и Cygwin.
            arguments.Add($"--hostlist={Forward(profile.HostListPath)}");
            arguments.Add(OutRange);

            // Свой профиль — весь TCP и QUIC, то есть под щитом целиком
            // (NeedsOwnExclude); копия списка нужна, только когда щита нет.
            if (!string.IsNullOrWhiteSpace(excludeList) && !shielded)
                arguments.Add($"--hostlist-exclude={Forward(excludeList)}");

            foreach (var step in profile.Steps)
                arguments.Add($"--lua-desync={step}");
        }

        return arguments;
    }

    /// <summary>Секции пресета по порядку, каждая своим <c>--new</c>.</summary>
    private static void AddSections(List<string> arguments, ZapretPreset preset, string? excludeList, bool shielded)
    {
        foreach (var section in preset.Sections)
            AddSection(arguments, section, excludeList, shielded);
    }

    private static void AddSection(List<string> arguments, ZapretSection section, string? excludeList, bool shielded)
    {
        arguments.Add("--new");

        // Исключение повторяется в каждой секции намеренно: winws2
        // разбирает --hostlist-exclude в пределах профиля, и один ключ
        // в начале накрыл бы только первый из полутора десятков.
        //
        // Ставится сразу после --new, до аргументов секции: так его
        // не перекроет собственный --hostlist-exclude пресета, если тот
        // однажды появится, — последний в профиле побеждает.
        //
        // Но только там, где секция и сама работает по именам. Исключение
        // по имени в профиле, который отбирает трафик по адресам либо
        // по классификатору L7, означать не может ничего: имени в таких
        // пакетах нет. Зато оно превращает профиль в хостлистовый, а такой
        // ждёт разобранного имени — и пакет без имени может ему уже
        // не достаться. Под это попадают ровно голосовые секции Discord:
        // «Голосовые звонки/чаты» отбирает по stun и discord, «Discord UDP»
        // по ipset, и в обеих имени не бывает никогда.
        //
        // Это и оказалось единственным, чем наш запуск отличался от чужих
        // на том же пресете: 51 лишний ключ и ни одной потерянной строки.
        //
        // И не там, где секцию накрывает щит (NeedsOwnExclude, 03.10).
        // Щит стоит первым и забирает имя раньше любой секции, так что
        // копия списка в ней ничего не решает — а стоит дорого: winws2
        // v1.0.3–1.0.5.2 при каждом поиске профиля проверяет время изменения
        // каждого файла списков у подходящих профилей, под Cygwin это
        // ~0,3 мс на файл, и наша копия удваивала число таких проверок
        // в секциях по именам. Замер 03.10: новое соединение стоило
        // winws2 28–38 мс процессора на V10 и 1,6–2 мс на пресете
        // из семи профилей.
        if (!string.IsNullOrWhiteSpace(excludeList) && FiltersByName(section) && NeedsOwnExclude(section, shielded))
            arguments.Add($"--hostlist-exclude={Forward(excludeList)}");

        arguments.AddRange(section.RawArguments);
    }

    /// <summary>
    /// Профиль-щит: имена «не трогать» проходят мимо всего десинка.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Прежде «напрямую» было только <c>--hostlist-exclude</c> в секциях
    /// по именам. Секции по адресам его не видят, и трафик, выпавший из своей
    /// секции, они подбирали. 23.09 так лёг Valorant (VAL 43): Riot поставили
    /// «напрямую», исключение выключило щит <c>pass</c> секции Riot, а платформа
    /// Riot стоит на Cloudflare 104.18.0.0/16 — целиком в <c>ipset-discord</c>,
    /// и её забрала секция «discord.com (IP fallback)» с поддельными пакетами.
    /// </para>
    /// <para>
    /// Теперь то же, что спасало Riot в пресете, — секция <c>pass</c>, — стоит
    /// первой на весь список «не трогать»: пакет с таким именем забирает она,
    /// и дальше по пресету он не идёт вовсе. Исключения в секциях остаются
    /// запасом. Трафик без имени (игровой UDP по голым адресам) щит не узнаёт —
    /// у него нет имени, — но его и прежде вели секции пресета по адресам.
    /// </para>
    /// <para>
    /// Форма та же, что у секции Riot в пресете, под которой Valorant работал:
    /// список имён, <c>--out-range=-d8</c>, <c>pass</c>. Шире только фильтр —
    /// все порты TCP вместо <c>80,443-65535</c> и QUIC. По справке winws2
    /// заданные вместе фильтры TCP и UDP пропускают оба протокола.
    /// </para>
    /// <para>
    /// Дыры (<paramref name="keepList"/>) — <c>--hostlist-exclude</c> того же
    /// профиля: имя из них щит не берёт, и оно идёт дальше, к своему рецепту
    /// или секции пресета (владелец 03.10, см. HostsFile.CollectShieldHoles).
    /// </para>
    /// </remarks>
    private static IReadOnlyList<string> Shield(string excludeList, string? keepList = null)
    {
        var shield = new List<string>
        {
            "--name=NetZapret: не трогать",
            "--filter-tcp=*",
            "--filter-udp=443",
            $"--hostlist={Forward(excludeList)}",
        };

        if (keepList is not null)
            shield.Add($"--hostlist-exclude={Forward(keepList)}");

        shield.Add(OutRange);
        shield.Add("--lua-desync=pass");

        return shield;
    }

    /// <summary>
    /// Есть ли в списке хоть одно имя.
    /// </summary>
    /// <remarks>
    /// Щит ставится только над непустым списком. Как winws2 обходится
    /// с пустым <c>--hostlist</c>, не проверено, и цена ошибки несоразмерна:
    /// прочти он пустой список как «все имена», <c>pass</c> выключил бы
    /// десинк целиком.
    /// </remarks>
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

    /// <summary>
    /// Делит голову пресета (всё до первого --new) на глобальные ключи и первый профиль.
    /// </summary>
    /// <remarks>
    /// Во всех пресетах поставки до первого --new стоят и глобальные
    /// ключи, и первая секция (у V9 — git.zapret.moe). Незнакомый ключ
    /// считается ключом профиля и остаётся при нём на своём месте: так
    /// профиль заведомо не развалится, а глобальный ключ глобален где угодно.
    /// </remarks>
    private static (List<string> Globals, List<string> FirstProfile) SplitGlobals(IReadOnlyList<string> head)
    {
        var globals = new List<string>();
        var profile = new List<string>();

        foreach (var argument in head)
        {
            if (WinwsOptimizer.IsGlobalKey(argument))
                globals.Add(argument);
            else
                profile.Add(argument);
        }

        return (globals, profile);
    }

    /// <summary>
    /// Отбирает ли секция трафик по именам.
    /// </summary>
    /// <remarks>
    /// Только таким есть смысл передавать список исключений: он написан
    /// именами, и сверять его не с чем там, где имя не участвует в отборе.
    /// Секция без хостлиста берёт трафик по адресам, портам либо
    /// классификатору — и это ровно те случаи, где имени в пакете нет.
    /// </remarks>
    public static bool FiltersByName(ZapretSection section) =>
        section.HostListPaths.Count > 0 || section.InlineDomains.Count > 0;

    /// <summary>
    /// Нужна ли секции своя копия списка «не трогать» — или её трафик целиком под щитом.
    /// </summary>
    /// <remarks>
    /// Щит (<see cref="Shield"/>) берёт весь TCP и UDP 443. Секция, чей трафик
    /// в этих пределах, получает имя только после щита, и копия ей не нужна.
    /// Нужна она там, куда щит не дотягивается, — по UDP вне 443, — и всюду,
    /// когда щита нет вовсе: список был пуст при запуске, а «Сайт не
    /// открывается?» дописывает в него имена на ходу, и winws2 перечитывает
    /// файл сам. Тогда только копии в секциях эти имена и увидят.
    /// </remarks>
    internal static bool NeedsOwnExclude(ZapretSection section, bool shielded)
    {
        if (!shielded)
            return true;

        var udp = string.Join(',', section.RawArguments
            .Where(a => a.StartsWith("--filter-udp=", StringComparison.OrdinalIgnoreCase))
            .Select(a => a["--filter-udp=".Length..]));

        // Отрицание (~порт) охватывает все остальные порты UDP (включая порты вне 443),
        // поэтому секция выходит за пределы щита и нуждается в собственном --hostlist-exclude.
        if (udp.Contains('~'))
            return true;

        return PresetCapture.Ranges(udp).Any(r => r.First != 443 || r.Last != 443);
    }

    /// <summary>
    /// Насколько глубоко в соединение пускать рецепт.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Из встроенной справки winws2: <c>d</c> — номер исходящего пакета
    /// <i>с данными</i>, поэтому <c>-d8</c> означает «первые девять, считая
    /// с нуля». Рукопожатие TLS укладывается в них с запасом, а дальше идёт
    /// уже полезная нагрузка, которую корёжить незачем.
    /// </para>
    /// <para>
    /// Пропуск этого ключа стоил дорого и выглядел загадочно. Без него рецепт
    /// применяется к каждому исходящему пакету соединения подряд. Домен при
    /// этом открывался в браузере и curl, но sing-box получал от Cloudflare
    /// <c>tls: handshake failure</c> — мгновенно, не по таймауту. То есть
    /// имя было открыто, а пользоваться им движок не мог, и по симптомам
    /// это неотличимо от нерабочего рецепта.
    /// </para>
    /// <para>
    /// Почему именно восемь: столько стоит у профилей пресета, чинящих
    /// рукопожатие TLS. Там, где рецепт из нескольких шагов и ему нужно окно
    /// шире, автор ставит <c>-d10</c> — но это его решение для его секций,
    /// а не общее правило.
    /// </para>
    /// </remarks>
    private const string OutRange = "--out-range=-d8";

    /// <summary>Где лежит список имён, которые десинку трогать нельзя.</summary>
    public static string DefaultExcludeListPath => AppPaths.RuntimePath("desync-exclude.txt");

    /// <summary>Где лежат дыры в щите: имена внутри его зон, которым оставлен десинк.</summary>
    public static string DefaultKeepListPath => AppPaths.RuntimePath("desync-keep.txt");

    /// <summary>Каталог для списков своих доменных профилей.</summary>
    public static string OwnListsDirectory => AppPaths.RuntimePath("desync");

    /// <summary>Каталог для файлов <c>--applist=@file</c> (отдельно от <see cref="OwnListsDirectory"/>, чтобы чистки не затирали друг друга).</summary>
    public static string ProcessListsDirectory => AppPaths.RuntimePath("desync-apps");

    /// <summary>Каталог для файлов <c>--ipset=</c> пользовательских рецептов по спискам адресов.</summary>
    public static string IpSetListsDirectory => AppPaths.RuntimePath("desync-ipsets");

    /// <summary>
    /// Пишет на диск файлы <c>--ipset=</c> для списков адресов (<see cref="Core.Rules.MatchKind.IpSet"/>)
    /// с выбранными TCP- и/или UDP-/игровыми рецептами.
    /// </summary>
    public static IpSetDesyncConfig WriteIpSetLists(
        IReadOnlyList<(string Name, IReadOnlyList<string> Steps, IReadOnlyList<string> Cidrs, IReadOnlyList<string> SourceLists)> byRecipe,
        string? directory = null,
        IReadOnlyList<(UdpRecipe Recipe, bool IncludeGameFilterTcp, IReadOnlyList<string> Cidrs, IReadOnlyList<string> SourceLists, bool WithQuicUpgrade)>? byUdpRecipe = null)
    {
        var root = directory ?? IpSetListsDirectory;

        var recipeGroups = new List<(string Name, IReadOnlyList<string> Steps, List<string> Cidrs, List<string> SourceLists)>();

        foreach (var (name, steps, cidrs, sourceLists) in byRecipe)
        {
            if (steps.Count == 0 || cidrs.Count == 0)
                continue;

            var cleaned = cidrs
                .Select(c => c.Trim())
                .Where(c => c.Length > 0 && !c.StartsWith('#'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (cleaned.Count > 0)
            {
                recipeGroups.Add((
                    name,
                    steps,
                    cleaned,
                    sourceLists.Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
            }
        }

        var udpMerged = new Dictionary<string, (UdpRecipe Recipe, bool WithQuicUpgrade, List<string> Cidrs, HashSet<string> Seen, HashSet<string> Sources)>(StringComparer.OrdinalIgnoreCase);
        var gfTcpCidrs = new List<string>();
        var gfTcpSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gfTcpSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (recipe, includeGfTcp, cidrs, sourceLists, withQuicUpgrade) in byUdpRecipe ?? [])
        {
            if (cidrs.Count == 0)
                continue;

            if (!udpMerged.TryGetValue(recipe.Id, out var bucket))
            {
                bucket = (recipe, withQuicUpgrade, [], new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                udpMerged[recipe.Id] = bucket;
            }
            else if (withQuicUpgrade && !bucket.WithQuicUpgrade)
            {
                bucket = (bucket.Recipe, true, bucket.Cidrs, bucket.Seen, bucket.Sources);
                udpMerged[recipe.Id] = bucket;
            }

            foreach (var raw in cidrs)
            {
                var entry = raw.Trim();
                if (entry.Length == 0 || entry.StartsWith('#'))
                    continue;

                if (bucket.Seen.Add(entry))
                    bucket.Cidrs.Add(entry);

                if (recipe.IsGameFilter && includeGfTcp && gfTcpSeen.Add(entry))
                    gfTcpCidrs.Add(entry);
            }

            foreach (var src in sourceLists)
            {
                if (string.IsNullOrWhiteSpace(src))
                    continue;

                bucket.Sources.Add(src);
                if (recipe.IsGameFilter && includeGfTcp)
                    gfTcpSources.Add(src);
            }
        }

        var profiles = new List<IpSetDesyncProfile>();
        var udpProfiles = new List<IpSetUdpDesyncProfile>();

        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            Directory.CreateDirectory(root);

            foreach (var (name, steps, cidrs, sourceLists) in recipeGroups)
            {
                var path = Path.GetFullPath(Path.Combine(root, "recipe-" + Sanitize(name) + ".txt"));
                NetZapret.Core.AtomicFile.WriteAllText(
                    path,
                    string.Join(Environment.NewLine, cidrs) + Environment.NewLine);
                written.Add(path);

                profiles.Add(new IpSetDesyncProfile
                {
                    Name = name,
                    Steps = steps,
                    IpSetPath = path,
                    SourceLists = sourceLists,
                });
            }

            if (gfTcpCidrs.Count > 0)
            {
                var path = Path.GetFullPath(Path.Combine(root, "gf-tcp.txt"));
                NetZapret.Core.AtomicFile.WriteAllText(
                    path,
                    string.Join(Environment.NewLine, gfTcpCidrs) + Environment.NewLine);
                written.Add(path);

                udpProfiles.Add(new IpSetUdpDesyncProfile
                {
                    RecipeId = "game-filter-tcp",
                    Name = "Game Filter TCP",
                    Ports = GameFilter.Ports,
                    OutRange = "--out-range=-n4",
                    IpSetPath = path,
                    SourceLists = gfTcpSources.ToList(),
                    IsGameFilterTcp = true,
                    NeedsWideTcp = true,
                    RequiredBlobs =
                    [
                        new(GameFilter.BlobStun, GameFilter.BlobStunFile),
                        new(GameFilter.BlobTls, GameFilter.BlobTlsFile),
                    ],
                });
            }

            foreach (var (_, (recipe, withQuicUpgrade, cidrs, _, sources)) in udpMerged)
            {
                if (cidrs.Count == 0)
                    continue;

                var path = Path.GetFullPath(Path.Combine(root, "udp-" + Sanitize(recipe.Id) + ".txt"));
                NetZapret.Core.AtomicFile.WriteAllText(
                    path,
                    string.Join(Environment.NewLine, cidrs) + Environment.NewLine);
                written.Add(path);

                IReadOnlyList<string> effectiveSteps = recipe.OptionalQuicUpgrade && withQuicUpgrade
                    ? [.. recipe.Steps, UdpRecipeCatalog.QuicUpgradeStep]
                    : recipe.Steps;

                IReadOnlyList<UdpRecipeBlob> blobs = recipe.IsGameFilter
                    ? [new(GameFilter.BlobUdp, GameFilter.BlobUdpFile)]
                    : recipe.RequiredBlobs;

                udpProfiles.Add(new IpSetUdpDesyncProfile
                {
                    RecipeId = recipe.Id,
                    Name = recipe.ShortTitle,
                    Ports = recipe.Ports,
                    OutRange = recipe.OutRange,
                    Payload = recipe.Payload,
                    Steps = effectiveSteps,
                    IpSetPath = path,
                    SourceLists = sources.ToList(),
                    IsPass = recipe.IsPass,
                    NeedsWideTcp = false,
                    NeedsWideUdp = recipe.NeedsWideUdp,
                    RequiredBlobs = blobs,
                });
            }

            DeleteStaleLists(root, written);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new IpSetDesyncConfig();
        }

        return new IpSetDesyncConfig
        {
            Profiles = profiles,
            UdpProfiles = udpProfiles,
        };
    }

    /// <summary>
    /// Пишет на диск файлы <c>--applist=@file</c> для программ «напрямую» и программ со своим рецептом.
    /// </summary>
    /// <remarks>
    /// Всегда использует файловый <c>@file</c>, а не встроенный <c>--applist=name:a,b</c>:
    /// проверено 17.12 на <c>winws2 v1.0.9-136</c>, что встроенный вид ломается на запятых
    /// и ведущем <c>@</c> в имени файла, а <c>@file</c> принимает пробелы, кириллицу, запятые,
    /// <c>@</c>, любой регистр и читается один раз на старте без per-packet <c>stat()</c>.
    /// </remarks>
    public static ProcessDesyncConfig WriteProcessLists(
        IReadOnlyList<string> directPrograms,
        IReadOnlyList<(string Name, IReadOnlyList<string> Steps, IReadOnlyList<string> Programs)> byRecipe,
        string? directory = null,
        IReadOnlyList<(UdpRecipe Recipe, bool IncludeGameFilterTcp, IReadOnlyList<string> Programs, bool WithQuicUpgrade)>? byUdpRecipe = null)
    {
        var root = directory ?? ProcessListsDirectory;
        var directSet = new List<string>();
        var directSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddDirect(string raw)
        {
            var entry = NormalizeAppListEntry(raw);
            if (entry is not null && directSeen.Add(entry))
                directSet.Add(entry);
        }

        foreach (var program in directPrograms)
            AddDirect(program);

        // Программы с активным (не pass) UDP-рецептом: если у них на TCP стоит «Не трогать» (pass),
        // их нельзя склеивать в общий прямой щит (directSet перекрывает и UDP), они должны получить
        // отдельный TCP-щит (--filter-tcp=*).
        var udpActivePrograms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (recipe, _, programs, _) in byUdpRecipe ?? [])
        {
            if (recipe.IsPass)
                continue;

            foreach (var program in programs)
            {
                var entry = NormalizeAppListEntry(program);
                if (entry is not null && !directSeen.Contains(entry))
                    udpActivePrograms.Add(entry);
            }
        }

        var recipeGroups = new List<(string Name, IReadOnlyList<string> Steps, List<string> Programs)>();

        foreach (var (name, steps, programs) in byRecipe)
        {
            if (steps.Count == 0 || programs.Count == 0)
                continue;

            if (RecipeCatalog.IsPass(steps))
            {
                var tcpOnlyPass = new List<string>();
                var tcpOnlySeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var program in programs)
                {
                    var entry = NormalizeAppListEntry(program);
                    if (entry is null || directSeen.Contains(entry))
                        continue;

                    if (udpActivePrograms.Contains(entry))
                    {
                        if (tcpOnlySeen.Add(entry))
                            tcpOnlyPass.Add(entry);
                    }
                    else
                    {
                        // Без активного UDP-рецепта «Не трогать» эквивалентно общему прямому щиту.
                        AddDirect(entry);
                    }
                }

                if (tcpOnlyPass.Count > 0)
                    recipeGroups.Add((name, steps, tcpOnlyPass));

                continue;
            }

            var cleaned = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var program in programs)
            {
                var entry = NormalizeAppListEntry(program);
                if (entry is not null && !directSeen.Contains(entry) && seen.Add(entry))
                    cleaned.Add(entry);
            }

            if (cleaned.Count > 0)
                recipeGroups.Add((name, steps, cleaned));
        }

        // Объединяем UDP-группы по идентификатору рецепта (например, game-filter с TCP и без TCP
        // делят один общий UDP-список, а для TCP-части пишется отдельный файл gf-tcp.txt).
        var udpMerged = new Dictionary<string, (UdpRecipe Recipe, bool WithQuicUpgrade, List<string> Programs, HashSet<string> Seen)>(StringComparer.OrdinalIgnoreCase);
        var gfTcpPrograms = new List<string>();
        var gfTcpSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (recipe, includeGfTcp, programs, withQuicUpgrade) in byUdpRecipe ?? [])
        {
            if (programs.Count == 0)
                continue;

            if (!udpMerged.TryGetValue(recipe.Id, out var bucket))
            {
                bucket = (recipe, withQuicUpgrade, [], new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                udpMerged[recipe.Id] = bucket;
            }
            else if (withQuicUpgrade && !bucket.WithQuicUpgrade)
            {
                bucket = (bucket.Recipe, true, bucket.Programs, bucket.Seen);
                udpMerged[recipe.Id] = bucket;
            }

            foreach (var program in programs)
            {
                var entry = NormalizeAppListEntry(program);
                if (entry is null || directSeen.Contains(entry))
                    continue;

                if (bucket.Seen.Add(entry))
                    bucket.Programs.Add(entry);

                if (recipe.IsGameFilter && includeGfTcp && gfTcpSeen.Add(entry))
                    gfTcpPrograms.Add(entry);
            }
        }

        string? directPath = null;
        var profiles = new List<ProcessDesyncProfile>();
        var udpProfiles = new List<ProcessUdpDesyncProfile>();

        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            Directory.CreateDirectory(root);

            if (directSet.Count > 0)
            {
                var path = Path.GetFullPath(Path.Combine(root, "direct.txt"));
                NetZapret.Core.AtomicFile.WriteAllText(
                    path,
                    string.Join(Environment.NewLine, directSet) + Environment.NewLine);
                written.Add(path);
                directPath = path;
            }

            foreach (var (name, steps, programs) in recipeGroups)
            {
                var path = Path.GetFullPath(Path.Combine(root, "recipe-" + Sanitize(name) + ".txt"));
                NetZapret.Core.AtomicFile.WriteAllText(
                    path,
                    string.Join(Environment.NewLine, programs) + Environment.NewLine);
                written.Add(path);

                profiles.Add(new ProcessDesyncProfile
                {
                    Name = name,
                    Steps = steps,
                    AppListPath = path,
                });
            }

            if (gfTcpPrograms.Count > 0)
            {
                var path = Path.GetFullPath(Path.Combine(root, "gf-tcp.txt"));
                NetZapret.Core.AtomicFile.WriteAllText(
                    path,
                    string.Join(Environment.NewLine, gfTcpPrograms) + Environment.NewLine);
                written.Add(path);

                udpProfiles.Add(new ProcessUdpDesyncProfile
                {
                    RecipeId = "game-filter-tcp",
                    Name = "Game Filter TCP",
                    Ports = GameFilter.Ports,
                    OutRange = "--out-range=-n4",
                    AppListPath = path,
                    IsGameFilterTcp = true,
                    NeedsWideTcp = true,
                    RequiredBlobs =
                    [
                        new(GameFilter.BlobStun, GameFilter.BlobStunFile),
                        new(GameFilter.BlobTls, GameFilter.BlobTlsFile),
                    ],
                });
            }

            foreach (var (_, (recipe, withQuicUpgrade, programs, _)) in udpMerged)
            {
                if (programs.Count == 0)
                    continue;

                var path = Path.GetFullPath(Path.Combine(root, "udp-" + Sanitize(recipe.Id) + ".txt"));
                NetZapret.Core.AtomicFile.WriteAllText(
                    path,
                    string.Join(Environment.NewLine, programs) + Environment.NewLine);
                written.Add(path);

                IReadOnlyList<string> effectiveSteps = recipe.OptionalQuicUpgrade && withQuicUpgrade
                    ? [.. recipe.Steps, UdpRecipeCatalog.QuicUpgradeStep]
                    : recipe.Steps;

                // Для UDP-секции game-filter нужен только BlobUdp (TCP-образцы привязаны к gf-tcp.txt,
                // чтобы при ручном TCP-рецепте не тащить лишние stun2/tls блобы).
                IReadOnlyList<UdpRecipeBlob> blobs = recipe.IsGameFilter
                    ? [new(GameFilter.BlobUdp, GameFilter.BlobUdpFile)]
                    : recipe.RequiredBlobs;

                udpProfiles.Add(new ProcessUdpDesyncProfile
                {
                    RecipeId = recipe.Id,
                    Name = recipe.ShortTitle,
                    Ports = recipe.Ports,
                    OutRange = recipe.OutRange,
                    Payload = recipe.Payload,
                    Steps = effectiveSteps,
                    AppListPath = path,
                    IsPass = recipe.IsPass,
                    NeedsWideTcp = false,
                    NeedsWideUdp = recipe.NeedsWideUdp,
                    RequiredBlobs = blobs,
                });
            }

            DeleteStaleLists(root, written);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ProcessDesyncConfig();
        }

        return new ProcessDesyncConfig
        {
            DirectAppListPath = directPath,
            Profiles = profiles,
            UdpProfiles = udpProfiles,
        };
    }

    /// <summary>
    /// Приводит запись правила процесса к имени файла для <c>winws2 --applist</c>
    /// (<c>applist_fast.c</c> сопоставляет именно имя исполняемого файла без каталога).
    /// </summary>
    public static string? NormalizeAppListEntry(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsControl))
            return null;

        var trimmed = raw.Trim().Trim('"');
        if (trimmed.Length == 0)
            return null;

        // Приводим '\' к '/', чтобы Windows-пути процессов (C:\Apps\app.exe) разбирались и на Linux.
        var name = trimmed.IndexOfAny(['\\', '/']) >= 0
            ? Path.GetFileName(trimmed.Replace('\\', '/'))
            : trimmed;

        return string.IsNullOrWhiteSpace(name) || name.StartsWith('#') || name.Any(char.IsControl) ? null : name;
    }

    /// <summary>
    /// Раскладывает имена по рецептам и пишет их списки на диск.
    /// </summary>
    /// <remarks>
    /// Файл на рецепт, а не на имя: у winws2 профиль принимает один список,
    /// и десять имён с одним рецептом должны попасть в один профиль, иначе
    /// их стало бы десять — с десятикратным разбором каждого пакета.
    /// </remarks>
    /// <param name="byRecipe">Рецепт (имя и шаги) → имена, которые им чинить.</param>
    public static IReadOnlyList<OwnDesyncProfile> WriteOwnLists(
        IReadOnlyList<(
            string Name,
            IReadOnlyList<string> Steps,
            IReadOnlyList<string> Domains,
            string? Ports)> byRecipe,
        string? directory = null)
    {
        var root = directory ?? OwnListsDirectory;
        var profiles = new List<OwnDesyncProfile>();

        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            Directory.CreateDirectory(root);

            foreach (var (name, steps, domains, ports) in byRecipe)
            {
                if (steps.Count == 0 || domains.Count == 0)
                    continue;

                var path = Path.GetFullPath(Path.Combine(root, Sanitize(name) + ".txt"));

                NetZapret.Core.AtomicFile.WriteAllText(
                    path,
                    string.Join(Environment.NewLine, domains) + Environment.NewLine);
                written.Add(path);

                profiles.Add(new OwnDesyncProfile
                {
                    Name = name,
                    Steps = steps,
                    HostListPath = path,
                    Ports = ports,
                });
            }

            // Убираем осиротевшие списки ПОСЛЕ атомарной записи новых:
            // так работающий winws2 не видит пустую папку, а заблокированный старый файл
            // не срывает запись остальных профилей.
            DeleteStaleLists(root, written);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Не записалось — работаем без своих профилей: пресет остаётся
            // как был. Хуже, чем задумано, но не хуже, чем до этой возможности.
        }

        return profiles;
    }

    private static void DeleteStaleLists(string directory, HashSet<string> keep)
    {
        foreach (var stale in Directory.EnumerateFiles(directory, "*.txt"))
        {
            if (keep.Contains(Path.GetFullPath(stale)))
                continue;

            try
            {
                File.Delete(stale);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Занятый антивирусом или winws2 устаревший файл уйдёт при следующей сборке.
            }
        }
    }

    /// <summary>
    /// Путь в том виде, в каком его не испортит разбор аргументов winws2.
    /// </summary>
    /// <remarks>
    /// Он разбирает аргументы по правилам Cygwin, где обратный слэш — знак
    /// экранирования; родная сборка с 07.10 повторяет их дословно. Путь
    /// доезжал до движка без разделителей вовсе: <c>C:UsersrogfaProjects…</c>.
    /// Прямые слэши понимают обе стороны.
    /// </remarks>
    public static string Forward(string path) => path.Replace('\\', '/');

    /// <summary>
    /// Создаёт папку над <c>--writable</c> пресета, считая от корня Zapret.
    /// </summary>
    /// <remarks>
    /// <c>--writable=user/winws2</c> — папка, куда lua пишет своё состояние
    /// (пресет Zapret GUI «white sni (circular)» держит там, какой рецепт
    /// у какого сайта сработал). Саму папку winws2 создаёт, а путь до неё
    /// разбирает <c>realpath_any</c>: когда её ещё нет, родитель обязан быть.
    /// В установке Zapret GUI <c>user</c> есть — там его настройки, — а в нашей
    /// поставке нет, и winws2 падал на старте: «bad file 'user/winws2'», код 1
    /// (08.10, сборка 1 версии 0.14.4).
    /// </remarks>
    /// <param name="arguments">Готовая строка запуска.</param>
    /// <param name="zapretRoot">Рабочий каталог winws2 — от него считается путь.</param>
    public static void PrepareWritable(IEnumerable<string> arguments, string zapretRoot)
    {
        const string key = "--writable=";

        foreach (var argument in arguments)
        {
            if (!argument.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                continue;

            var dir = argument[key.Length..].Trim().Trim('"');

            if (dir.Length == 0)
                continue;

            try
            {
                if (ResolveWritableParent(dir, zapretRoot) is { } parent)
                    Directory.CreateDirectory(parent);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Не вышло — winws2 скажет сам («bad file»), и это будет видно в журнале.
            }
        }
    }

    /// <summary>
    /// Возвращает родительский каталог для <c>--writable=dir</c> строго внутри <paramref name="zapretRoot"/>
    /// (включая случай, когда <paramref name="zapretRoot"/> — корень диска вроде <c>C:\</c>);
    /// при выходе за пределы корня возвращает <c>null</c>.
    /// </summary>
    internal static string? ResolveWritableParent(string dir, string zapretRoot)
    {
        var rootFull = Path.GetFullPath(zapretRoot);
        var rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;

        // Передаём rootPrefix (с завершающим '\'), чтобы корень диска "C:\" не обрезался
        // в относительный "C:" при Path.Combine.
        var targetFull = Path.GetFullPath(Path.Combine(rootPrefix, dir))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!targetFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var parent = Path.GetDirectoryName(targetFull);
        if (string.IsNullOrEmpty(parent))
            return null;

        var parentPrefix = parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent
            : parent + Path.DirectorySeparatorChar;

        return parentPrefix.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
            ? parent
            : null;
    }

    /// <summary>
    /// Имя рецепта в имя файла — строго латиницей и цифрами.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Осторожность не про файловую систему: Windows приняла бы и кириллицу,
    /// и скобки. Их не принимает winws2: путь проходит через разбор аргументов
    /// по правилам Cygwin (у родной сборки с 07.10 — тех же), где обратный
    /// слэш — знак экранирования.
    /// На имени «googlevideo.com-(CDN-сервера).txt» разбор срабатывал, и до
    /// движка доезжало <c>C:UsersrogfaProjects…</c> — без единого разделителя.
    /// В журнале это выглядело как «cannot access hostlist file», а снаружи —
    /// как неработающий рецепт: профиль есть, список к нему не прицеплен,
    /// имя не совпадает ни с чем.
    /// </para>
    /// <para>
    /// Хвост из восьми знаков — чтобы «Голосовые звонки» и «Голосовые чаты»,
    /// от которых после отсева кириллицы не остаётся ничего, не превратились
    /// в один и тот же файл. Считается от полного имени, поэтому у одного
    /// рецепта он всегда один и тот же.
    /// </para>
    /// </remarks>
    public static string Sanitize(string name)
    {
        var safe = new StringBuilder();

        foreach (char c in name.Trim())
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
                safe.Append(c);
            else if (safe.Length > 0 && safe[^1] != '-')
                safe.Append('-');
        }

        var head = safe.ToString().Trim('-', '.');

        // Устойчивый хвост: у одного имени всегда один, у разных — разные.
        uint hash = 2166136261;

        foreach (char c in name)
            hash = (hash ^ c) * 16777619;

        return (head.Length == 0 ? "recipe" : head) + "-" + hash.ToString("x8");
    }

    /// <summary>
    /// Пишет список исключений; <c>null</c> — исключать нечего.
    /// </summary>
    /// <remarks>
    /// Пустой файл не оставляется: winws2 принял бы его молча, а пустой ключ
    /// в командной строке потом читался бы как «исключения настроены» — тогда
    /// как их нет. Отсутствие файла честнее.
    /// </remarks>
    public static string? WriteExcludeList(IReadOnlyList<string> names, string? path = null) =>
        WriteList(names, path ?? DefaultExcludeListPath);

    /// <summary>Пишет дыры в щите; <c>null</c> — дыр нет, и файла тоже.</summary>
    public static string? WriteKeepList(IReadOnlyList<string> names, string? path = null) =>
        WriteList(names, path ?? DefaultKeepListPath);

    private static string? WriteList(IReadOnlyList<string> names, string path)
    {
        var target = Path.GetFullPath(path);

        try
        {
            if (names.Count == 0)
            {
                if (File.Exists(target))
                    File.Delete(target);

                return null;
            }

            NetZapret.Core.AtomicFile.WriteAllLines(target, names);
            return target;
        }
        catch (Exception)
        {
            // Не записалось — запускаемся без исключений: десинк без них
            // работает как прежде, а отказ от запуска стоил бы дороже.
            return null;
        }
    }

    /// <summary>
    /// Проверяет, что все файлы, на которые ссылается пресет, существуют.
    /// </summary>
    /// <returns>Пути, которых не хватает; пустой список — всё на месте.</returns>
    /// <remarks>
    /// Отсутствующий список winws2 переживает молча, просто не сопоставив
    /// ничего в этой секции. Такую поломку лучше увидеть до запуска.
    /// </remarks>
    public static IReadOnlyList<string> FindMissingFiles(ZapretPreset preset, string zapretRoot)
    {
        var missing = new List<string>();

        foreach (var section in preset.Sections)
        {
            foreach (var relative in section.HostListPaths.Concat(section.IpSetPaths))
            {
                var path = Path.Combine(zapretRoot, relative.Replace('/', Path.DirectorySeparatorChar));

                if (!File.Exists(path))
                    missing.Add(relative);
            }
        }

        return missing;
    }

    /// <summary>Куда пишется снимок собранных аргументов winws2 для отчёта.</summary>
    public static string DefaultArgsSnapshotPath => AppPaths.RuntimePath("winws2-args.txt");

    /// <summary>
    /// Форматирует собранную строку запуска winws2 для отчёта, вырезая адреса серверов подписки
    /// из фильтра WinDivert (<c>--wf-raw-filter</c>).
    /// </summary>
    public static string FormatArgsSnapshot(
        string presetName,
        IReadOnlyList<string> arguments,
        IReadOnlyList<IPAddress>? tunnelServers = null,
        DateTime? at = null)
    {
        var serverTokens = (tunnelServers ?? [])
            .Select(ip => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4().ToString() : new IPAddress(ip.GetAddressBytes()).ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(s => s.Length)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"Пресет: {presetName}");
        sb.AppendLine($"Собран: {(at ?? DateTime.Now):dd.MM.yyyy HH:mm:ss}");
        sb.AppendLine($"Аргументов: {arguments.Count}");

        if (serverTokens.Count > 0)
            sb.AppendLine($"Исключённых адресов серверов туннеля: {serverTokens.Count} (заменены на <server-ip>)");

        sb.AppendLine();

        foreach (var raw in arguments)
        {
            var arg = raw;

            foreach (var ip in serverTokens)
                arg = ReplaceAddressToken(arg, ip, "<server-ip>");

            sb.AppendLine(arg);
        }

        return sb.ToString();
    }

    /// <summary>Заменяет адрес только по границам токена (чтобы 1.2.3.4 не портил 1.2.3.40 или 21.2.3.4).</summary>
    private static string ReplaceAddressToken(string text, string ip, string replacement)
    {
        bool isV6 = ip.Contains(':');
        int start = 0;
        StringBuilder? sb = null;

        while (true)
        {
            int idx = text.IndexOf(ip, start, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                break;

            bool leftOk = idx == 0 || !IsAddressChar(text[idx - 1], isV6);
            int end = idx + ip.Length;
            bool rightOk = end == text.Length || !IsAddressChar(text[end], isV6);

            if (leftOk && rightOk)
            {
                sb ??= new StringBuilder(text.Length);
                sb.Append(text, start, idx - start);
                sb.Append(replacement);
                start = end;
            }
            else
            {
                if (sb is not null)
                    sb.Append(text, start, idx - start + 1);
                start = idx + 1;
            }
        }

        if (sb is null)
            return text;

        sb.Append(text, start, text.Length - start);
        return sb.ToString();
    }

    private static bool IsAddressChar(char c, bool isV6) =>
        isV6
            ? char.IsAsciiHexDigit(c) || c == ':'
            : char.IsAsciiDigit(c) || c == '.';

    /// <summary>Сохраняет снимок аргументов winws2 для <c>SupportReport</c>; ошибки записи не мешают запуску.</summary>
    public static void WriteArgsSnapshot(
        string presetName,
        IReadOnlyList<string> arguments,
        IReadOnlyList<IPAddress>? tunnelServers = null,
        string? path = null)
    {
        try
        {
            var target = Path.GetFullPath(path ?? DefaultArgsSnapshotPath);
            NetZapret.Core.AtomicFile.WriteAllText(target, FormatArgsSnapshot(presetName, arguments, tunnelServers));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

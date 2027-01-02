using System.Net;
using System.Net.Sockets;
using NetZapret.Core;

namespace NetZapret.Zapret;

/// <summary>
/// Параметры профиля десинка для TCP-подключений туннеля к серверам VPN.
/// </summary>
public sealed record TunnelServerDesyncProfile
{
    public required string RecipeId { get; init; }
    public required string RecipeTitle { get; init; }
    public required IReadOnlyList<string> Steps { get; init; }
    public required IReadOnlyList<IPAddress> Addresses { get; init; }
    public required IReadOnlyList<int> Ports { get; init; }
    public required string IpSetPath { get; init; }
    public string? SingBoxAppListPath { get; init; }
}

/// <summary>
/// Десинк перед заблокированными TCP-серверами VPN (опция «Настройки туннеля», по умолчанию выкл).
/// </summary>
/// <remarks>
/// <para>
/// По умолчанию <see cref="TunnelCapture"/> выводит IP серверов подписки из перехвата <c>winws2</c>,
/// потому что прогон всего туннеля через WinDivert нагружает CPU (замер 30.09). Когда провайдер
/// режет само TLS/REALITY-рукопожатие к VPN-серверу, пользователь может включить эту опцию:
/// </para>
/// <list type="bullet">
///   <item>
///     в «Гибриде» адреса TCP-серверов VPN не выводятся из перехвата и получают первый профиль
///     <c>NetZapret: серверы VPN</c> (выше щита, чтобы срабатывал даже при REALITY с российским SNI;
///     с <c>--filter-applist=nz_app_tunnel</c> на <c>sing-box.exe</c>, если пресет поддерживает conntrack,
///     чтобы не задевать обычные сайты на том же CDN/VPS);
///   </item>
///   <item>
///     в «Туннеле» поднимается лёгкий <c>winws2</c> строго на IP и TCP-порты серверов VPN — без
///     секций пресета, без UDP и без перехвата остального трафика;
///   </item>
///   <item>
///     в автоподборе рецепта поднимается пробный <c>winws2</c> строго на один <c>(IP, порт)</c>
///     проверяемого сервера и гоняется реальный <c>ProxyProbe</c>.
///   </item>
/// </list>
/// </remarks>
public static class TunnelServerDesync
{
    /// <summary>Безопасный рецепт по умолчанию: чистый разрез без подделок.</summary>
    public const string DefaultRecipeId = "multidisorder";

    /// <summary>Имя секции в командной строке <c>winws2</c>.</summary>
    public const string ProfileNamePrefix = "NetZapret: серверы VPN";

    /// <summary>Имя списка процессов <c>sing-box.exe</c> для <c>--applist</c>.</summary>
    public const string AppListName = "nz_app_tunnel";

    public static string DefaultIpSetPath => Path.GetFullPath(AppPaths.RuntimePath("desync-tunnel-servers.txt"));

    public static string DefaultAppListPath => Path.GetFullPath(AppPaths.RuntimePath("desync-apps", "tunnel-singbox.txt"));

    /// <summary>Рецепты каталога, доступные для десинка серверов VPN (все TCP-рецепты, кроме <c>pass</c>).</summary>
    public static IReadOnlyList<CatalogRecipe> Choices { get; } =
        RecipeCatalog.All
            .Where(r => !r.Id.Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <summary>Порядок перебора рецептов в автоподборе для заблокированного VPN-сервера.</summary>
    public static IReadOnlyList<string> AutoPickOrder { get; } =
    [
        "multidisorder",
        "fake-multidisorder",
        "clone-fake-multidisorder",
        "hostfakesplit",
        "hostfakesplit-multi",
        "fake-fakedsplit",
        "tls-multisplit-sni",
        "seqovl-4pda",
        "syndata",
    ];

    /// <summary>Действующий идентификатор рецепта (пустой, неизвестный или <c>pass</c> → <see cref="DefaultRecipeId"/>).</summary>
    public static string EffectiveRecipeId(string? recipeId)
    {
        if (string.IsNullOrWhiteSpace(recipeId))
            return DefaultRecipeId;

        var found = RecipeCatalog.Find(recipeId.Trim());
        if (found is null || found.Id.Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase))
            return DefaultRecipeId;

        return found.Id;
    }

    /// <summary>Понятное название рецепта по его идентификатору.</summary>
    public static string RecipeTitle(string? recipeId) =>
        RecipeCatalog.Find(EffectiveRecipeId(recipeId))?.Title ?? EffectiveRecipeId(recipeId);

    /// <summary>
    /// Выбирает пригодный для пресета рецепт; если выбранный рецепт требует отсутствующий в пресете
    /// блоб или Lua-модуль, откатывается на <see cref="DefaultRecipeId"/>.
    /// </summary>
    public static (CatalogRecipe Recipe, bool FellBack) ResolveForPreset(
        string? recipeId,
        ZapretPreset preset,
        IReadOnlyDictionary<string, string>? luaProviders = null)
    {
        var requested = RecipeCatalog.Find(EffectiveRecipeId(recipeId))
            ?? RecipeCatalog.Find(DefaultRecipeId)!;

        var providers = luaProviders ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (RecipeCatalog.Check(requested, preset, providers).Runnable)
            return (requested, false);

        var fallback = RecipeCatalog.Find(DefaultRecipeId)!;
        return (fallback, !fallback.Id.Equals(requested.Id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Записывает список IP-адресов TCP-серверов VPN и список процесса <c>sing-box.exe</c>
    /// для <c>--ipset</c> и <c>--applist</c>.
    /// </summary>
    public static (string IpSetPath, string AppListPath) WriteLists(
        IReadOnlyList<IPAddress> addresses,
        string? ipSetPath = null,
        string? appListPath = null)
    {
        var ipTarget = Path.GetFullPath(ipSetPath ?? DefaultIpSetPath);
        var appTarget = Path.GetFullPath(appListPath ?? DefaultAppListPath);

        var lines = NormalizeAddresses(addresses)
            .Select(ip => ip.ToString())
            .ToList();

        AtomicFile.WriteAllText(
            ipTarget,
            lines.Count > 0
                ? string.Join(Environment.NewLine, lines) + Environment.NewLine
                : "# empty" + Environment.NewLine);

        var singBoxProcess = OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box";
        AtomicFile.WriteAllText(appTarget, singBoxProcess + Environment.NewLine);

        return (ipTarget, appTarget);
    }

    /// <summary>
    /// Собирает аргументы одного профиля <c>NetZapret: серверы VPN</c>.
    /// </summary>
    public static List<string> BuildProfile(TunnelServerDesyncProfile profile, bool useAppList, bool leadingNew)
    {
        var args = new List<string>();
        if (leadingNew)
            args.Add("--new");

        args.Add($"--name={ProfileNamePrefix} ({profile.RecipeTitle})");
        args.Add("--filter-tcp=" + FormatPorts(profile.Ports));

        if (useAppList && !string.IsNullOrWhiteSpace(profile.SingBoxAppListPath))
            args.Add($"--filter-applist={AppListName}");

        args.Add($"--ipset={Forward(profile.IpSetPath)}");
        args.Add("--out-range=-d8");

        foreach (var step in profile.Steps)
            args.Add($"--lua-desync={step}");

        return args;
    }

    /// <summary>
    /// Строка запуска лёгкого <c>winws2</c> только для TCP-серверов VPN (для режима «Туннель»,
    /// где основной десинк сайтов выключен): перехватывает строго IP и TCP-порты серверов VPN.
    /// </summary>
    public static IReadOnlyList<string>? BuildTunnelOnlyLine(
        ZapretPreset preset,
        TunnelServerDesyncProfile profile)
    {
        var normalized = NormalizeAddresses(profile.Addresses).Take(TunnelCapture.Limit).ToList();
        var ports = NormalizePorts(profile.Ports);
        if (normalized.Count == 0 || ports.Count == 0 || profile.Steps.Count == 0)
            return null;

        var filter = OnlyServersFilter(normalized);
        if (filter.Length == 0)
            return null;

        // Только --wf-tcp-out без --wf-tcp-in (проверено --dry-run --debug=1, 20.12):
        // winws2 сам добавляет «inbound and (tcp.Syn or tcp.Rst or tcp.Fin)» для ip_autottl и conntrack,
        // а входящий поток данных от VPN-сервера в WinDivert не заходит и не грузит процессор.
        var portList = FormatPorts(ports);
        var args = new List<string>();
        args.AddRange(ExtractLuaAndBlobGlobals(preset));
        args.Add("--ctrack-timeouts=60:43200:60:300");
        args.Add($"--wf-tcp-out={portList}");
        args.Add($"--wf-raw-filter={filter}");

        bool useAppList = !string.IsNullOrWhiteSpace(profile.SingBoxAppListPath)
            && File.Exists(profile.SingBoxAppListPath);

        if (useAppList)
            args.Add($"--applist={AppListName}:@{Forward(profile.SingBoxAppListPath!)}");

        args.AddRange(BuildProfile(profile, useAppList, leadingNew: false));
        return args;
    }

    /// <summary>
    /// Строка пробного <c>winws2</c> строго для одного сервера <c>(targetIp, targetPort)</c> и одного рецепта —
    /// используется в автоподборе рецепта через <see cref="RecipeTrial.StartRawAsync"/> и <c>ProxyProbe</c>.
    /// </summary>
    public static IReadOnlyList<string> BuildProbeLine(
        ZapretPreset preset,
        IPAddress targetIp,
        int targetPort,
        CatalogRecipe recipe)
    {
        var normalized = NormalizeAddress(targetIp);
        var filter = OnlySingleEndpointFilter(normalized, targetPort);

        var args = new List<string>();
        args.AddRange(ExtractLuaAndBlobGlobals(preset));
        args.Add($"--wf-tcp-out={targetPort}");
        args.Add($"--wf-raw-filter={filter}");
        args.Add($"--name={ProfileNamePrefix}: проба ({recipe.Title})");
        args.Add($"--filter-tcp={targetPort}");
        args.Add("--out-range=-d8");

        foreach (var step in recipe.Steps)
            args.Add($"--lua-desync={step}");

        return args;
    }

    /// <summary>Фильтр WinDivert «только пакеты к/от перечисленных адресов серверов».</summary>
    public static string OnlyServersFilter(IReadOnlyList<IPAddress> addresses)
    {
        var clauses = new List<string>();
        foreach (var ip in NormalizeAddresses(addresses).Take(TunnelCapture.Limit))
        {
            var field = ip.AddressFamily == AddressFamily.InterNetwork ? "ip" : "ipv6";
            clauses.Add($"({field}.DstAddr=={ip} or {field}.SrcAddr=={ip})");
        }

        return clauses.Count == 0 ? string.Empty : "(" + string.Join(" or ", clauses) + ")";
    }

    /// <summary>Фильтр WinDivert строго для TCP-соединений к одному серверу (исходящие + входящие для autottl).</summary>
    public static string OnlySingleEndpointFilter(IPAddress ip, int port)
    {
        var normalized = NormalizeAddress(ip);
        var field = normalized.AddressFamily == AddressFamily.InterNetwork ? "ip" : "ipv6";
        return $"((outbound and tcp and {field}.DstAddr=={normalized} and tcp.DstPort=={port})"
            + $" or (inbound and tcp and {field}.SrcAddr=={normalized} and tcp.SrcPort=={port}))";
    }

    /// <summary>
    /// Проверяет по снимку аргументов <c>runtime\winws2-args.txt</c>, запущен ли сейчас основной <c>winws2</c>
    /// с активным профилем десинка серверов VPN.
    /// </summary>
    public static bool IsActiveInArgsSnapshot(string? snapshotPath = null)
    {
        try
        {
            var path = Path.GetFullPath(snapshotPath ?? WinwsCommandLine.DefaultArgsSnapshotPath);
            if (!File.Exists(path))
                return false;

            var text = File.ReadAllText(path);
            return text.Contains($"--name={ProfileNamePrefix}", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static IReadOnlyList<string> ExtractLuaAndBlobGlobals(ZapretPreset preset)
    {
        var result = new List<string>();
        foreach (var arg in preset.GlobalArguments)
        {
            if (arg.StartsWith("--lua-init=", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--blob=", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(arg);
            }
        }

        return result;
    }

    private static List<IPAddress> NormalizeAddresses(IReadOnlyList<IPAddress> addresses)
    {
        var result = new List<IPAddress>();
        var seen = new HashSet<IPAddress>();
        foreach (var raw in addresses)
        {
            var normalized = NormalizeAddress(raw);
            if (seen.Add(normalized))
                result.Add(normalized);
        }

        return result;
    }

    private static IPAddress NormalizeAddress(IPAddress raw) =>
        raw.IsIPv4MappedToIPv6
            ? raw.MapToIPv4()
            : raw.AddressFamily == AddressFamily.InterNetworkV6 && raw.ScopeId != 0
                ? new IPAddress(raw.GetAddressBytes())
                : raw;

    private static List<int> NormalizePorts(IReadOnlyList<int> ports) =>
        ports.Where(p => p is > 0 and <= 65535).Distinct().OrderBy(p => p).ToList();

    internal static string FormatPorts(IReadOnlyList<int> ports) =>
        string.Join(",", NormalizePorts(ports));

    private static string Forward(string path) => path.Replace('\\', '/');
}

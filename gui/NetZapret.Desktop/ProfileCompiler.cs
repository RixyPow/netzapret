using System.Net;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;

namespace NetZapret.Desktop;

internal sealed record CompiledProfile(string Json, int ServerCount, int SkippedCount);

internal sealed record LinuxProfileOptions(
    string Mode = ProfileCompiler.VpnMode,
    bool UseWarp = false,
    string Dns = "Google",
    bool DnsThroughTunnel = false,
    string OutputInterface = "",
    string DesyncDomains = "",
    bool ManageSystemDns = false);

internal static class ProfileCompiler
{
    internal const string VpnMode = "Туннель";
    internal const string DesyncMode = "Десинк";
    internal const string HybridMode = "Гибрид";

    private static readonly DnsProvider[] DnsPresets = DnsSurvey.Providers
        .Where(provider => provider.Choosable && provider.Name is "Google" or "Cloudflare" or "Yandex" or "Quad9" or "AdGuard")
        .ToArray();

    internal static string[] DnsChoices { get; } = DnsPresets.Select(provider => provider.Name).ToArray();

    internal static int ValidateRules(string yaml) => RuleSetLoader.Load(yaml, strict: true).RuleSet.Rules.Count;

    internal static Task<CompiledProfile> CompileLinuxAsync(string yaml, string source, CancellationToken token) =>
        CompileLinuxAsync(yaml, source, new LinuxProfileOptions(), token);

    internal static async Task<CompiledProfile> CompileLinuxAsync(
        string yaml, string source, LinuxProfileOptions profile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var rules = RuleSetLoader.Load(yaml, strict: true).RuleSet;
        ValidateLinuxSupport(rules);
        return await CompileTunnelAsync(rules, source, profile with { ManageSystemDns = false }, TunnelScope.Everything, token);
    }

    internal static async Task<ManagedLinuxProfile> CompileManagedLinuxAsync(
        string yaml, string source, LinuxProfileOptions profile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (profile.Mode is not (VpnMode or DesyncMode or HybridMode))
            throw new RuleConfigurationException("Выберите режим работы Linux-профиля.");

        if (profile.ManageSystemDns && profile.Mode == DesyncMode)
            throw new RuleConfigurationException("Настройка системного DNS требует режима «Туннель» или «Гибрид».");

        var rules = profile.Mode == DesyncMode && string.IsNullOrWhiteSpace(yaml)
            ? RuleSet.Empty
            : RuleSetLoader.Load(yaml, strict: true).RuleSet;

        if (!IsAutomaticServer(rules.DefaultServer))
            throw new RuleConfigurationException("Выбор сервера по умолчанию должен быть автоматическим.");

        if (profile.Mode == VpnMode)
        {
            rules = rules with
            {
                Operating = rules.Operating == OperatingMode.ProxyStrict ? OperatingMode.ProxyStrict
                    : rules.DefaultMode == RoutingMode.Direct ? OperatingMode.Selective : OperatingMode.ProxyAll,
                DefaultMode = rules.DefaultMode == RoutingMode.Direct ? RoutingMode.Direct : RoutingMode.Proxy,
            };
            ValidateLinuxSupport(rules);
            var compiled = await CompileTunnelAsync(rules, source, profile, TunnelScope.Everything, token);
            return new ManagedLinuxProfile
            {
                SingBox = compiled.Json,
                ManageSystemDns = profile.ManageSystemDns,
                StrictTunnel = rules.Operating == OperatingMode.ProxyStrict,
            };
        }

        ValidateRuleFeatures(rules);
        if (rules.Rules.Any(rule => rule.Match == MatchKind.Process && rule.Mode == RoutingMode.Direct))
            throw new RuleConfigurationException("В профиле с Zapret выбирайте для программы VPN или Zapret. Прямые исключения задаются по доменам.");

        var outputInterface = profile.OutputInterface.Trim();
        if (outputInterface.Length is < 1 or > 15 || outputInterface[0] == '-' || outputInterface is "." or ".."
            || outputInterface.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.')))
        {
            throw new RuleConfigurationException("Укажите имя сетевого интерфейса для десинка, например eth0 или enp3s0.");
        }

        bool desyncByProcess = rules.Rules.Any(rule => rule.Match == MatchKind.Process && rule.Mode == RoutingMode.Desync);
        var domains = CollectDesyncDomains(rules, profile.DesyncDomains, desyncByProcess);
        string? tunnel = null;

        if (profile.Mode == HybridMode)
        {
            if (!profile.ManageSystemDns && rules.Rules.Any(rule => rule.Mode == RoutingMode.Proxy && rule.Match == MatchKind.Domain))
            {
                throw new RuleConfigurationException(
                    "VPN по доменным именам в гибридном режиме требует настройки системного DNS. Используйте правила VPN по IP или режим «Туннель».");
            }

            if (!rules.Rules.Any(rule => rule.Mode == RoutingMode.Proxy))
                throw new RuleConfigurationException("Добавьте хотя бы один маршрут VPN в гибридный профиль.");

            rules = rules with
            {
                Operating = OperatingMode.Selective,
                DefaultMode = RoutingMode.Direct,
                Rules = rules.Rules.Where(rule => rule.Mode != RoutingMode.Desync || rule.Match == MatchKind.Process).ToArray(),
            };
            var scope = rules.Rules.Any(rule => rule.Match == MatchKind.Process)
                ? TunnelScope.Everything : TunnelScope.ProxyOnly;
            tunnel = (await CompileTunnelAsync(rules, source, profile, scope, token,
                desyncByProcess: desyncByProcess)).Json;
        }
        else if (rules.Rules.Any(rule => rule.Mode == RoutingMode.Proxy))
        {
            throw new RuleConfigurationException("Для маршрутов VPN выберите «Гибрид» или «Туннель».");
        }

        else if (desyncByProcess)
        {
            rules = rules with
            {
                Operating = OperatingMode.Selective,
                DefaultMode = RoutingMode.Direct,
                Rules = rules.Rules.Where(rule => rule.Match == MatchKind.Process).ToArray(),
            };
            tunnel = (await CompileTunnelAsync(rules, source, profile, TunnelScope.Everything, token,
                desyncByProcess: true, requireVpn: false)).Json;
        }

        return new ManagedLinuxProfile
        {
            SingBox = tunnel,
            OutputInterface = outputInterface,
            DesyncDomains = domains,
            DesyncByProcess = desyncByProcess,
            ManageSystemDns = profile.ManageSystemDns,
        };
    }

    private static async Task<CompiledProfile> CompileTunnelAsync(
        RuleSet rules, string source, LinuxProfileOptions profile, TunnelScope scope, CancellationToken token,
        bool desyncByProcess = false, bool requireVpn = true)
    {
        var provider = DnsPresets.FirstOrDefault(provider => provider.Name == profile.Dns)
            ?? throw new RuleConfigurationException("Выберите доступный DNS-сервер.");
        var (servers, skipped, panel) = !requireVpn
            ? (Array.Empty<ProxyServer>(), 0, null)
            : profile.UseWarp ? (Warp.Exits(), 0, null) : await ReadServersAsync(source, token);
        if (servers.Any(server => server.AllowInsecure))
            throw new InvalidOperationException("VPN-источник отключает проверку TLS. Уберите эту настройку или используйте доверенный профиль.");

        var available = servers.Where(server => server.IsUsableOutbound && server.IsSelfRegistering == profile.UseWarp).ToArray();

        if (requireVpn && available.Length == 0)
            throw new InvalidOperationException("Нет доступных серверов для VPN. Проверьте ключи или подписку.");

        token.ThrowIfCancellationRequested();
        var options = new SingBoxOptions
        {
            TunInterfaceName = "netzapret0",
            LinuxTun = new LinuxTunRouting(4122, 14122),
            Scope = scope,
            DesyncProcessRouting = desyncByProcess,
            Keys = EngineKeys.Generate(),
            PanelHosts = SubscriptionHosts.From([panel]),
            DnsServer = provider.TlsAddress!,
            DnsServerName = provider.TlsName,
            DnsServerPath = provider.DohPath,
            DnsThroughTunnel = profile.DnsThroughTunnel || rules.Operating == OperatingMode.ProxyStrict,
            BootstrapThroughDirectDns = profile.ManageSystemDns || rules.Operating == OperatingMode.ProxyStrict,
            DnsServerAddresses = profile.ManageSystemDns ? ["172.19.0.2/32"] : [],
            CachePath = "/var/lib/netzapret/engine-cache.db",
            CreateCacheDirectory = false,
        };

        if (rules.Operating == OperatingMode.ProxyAll)
        {
            // Полный перехват задаёт Scope. Режим Selective сохраняет порядок всех
            // явных правил, в том числе proxy перед direct на пересекающихся сетях.
            rules = rules with { Operating = OperatingMode.Selective };
        }

        CompilationResult result;
        try
        {
            result = new SingBoxConfigCompiler().Compile(rules, available, options);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
        {
            throw new InvalidOperationException("Не удалось собрать конфигурацию sing-box из этого источника VPN.");
        }

        return new CompiledProfile(result.Json, result.UsedServers.Count, skipped + servers.Count - result.UsedServers.Count);
    }

    private static void ValidateLinuxSupport(RuleSet rules)
    {
        bool selective = rules.Operating == OperatingMode.Selective && rules.DefaultMode == RoutingMode.Direct;
        if (!selective && (rules.Operating is not (OperatingMode.ProxyAll or OperatingMode.ProxyStrict)
            || rules.DefaultMode != RoutingMode.Proxy))
            throw new RuleConfigurationException("Выберите VPN-шаблон или задайте mode: selective с default: { mode: direct }.");

        if (!IsAutomaticServer(rules.DefaultServer))
            throw new RuleConfigurationException("Выбор сервера по умолчанию должен быть автоматическим.");

        if (selective && !rules.Rules.Any(rule => rule.Mode == RoutingMode.Proxy))
            throw new RuleConfigurationException("Добавьте хотя бы один маршрут через VPN.");

        if (rules.Operating == OperatingMode.ProxyStrict && rules.Rules.Count > 0)
            throw new RuleConfigurationException("В режиме vpn_only маршруты не действуют. Для маршрутов укажите mode: vpn.");

        ValidateRuleFeatures(rules);
        if (rules.Rules.Any(rule => rule.Mode == RoutingMode.Desync))
            throw new RuleConfigurationException("Для правил десинка выберите «Десинк» или «Гибрид» и сохраните управляемый профиль.");
    }

    private static void ValidateRuleFeatures(RuleSet rules)
    {
        if (rules.CaptureEntries.Count > 0 || rules.Rules.Any(rule =>
            rule.Match is not (MatchKind.Domain or MatchKind.Ip or MatchKind.Process)
            || (rule.Match == MatchKind.Process && (rule.Value.Contains('\\') || rule.Value.Contains('/') && !Path.IsPathFullyQualified(rule.Value)))
            || rule.Recipe is not null || rule.Special != RouteSpecial.None || rule.Pin is not null
            || rule.PinHosts.Count != 0 || !IsAutomaticServer(rule.Server)))
        {
            throw new RuleConfigurationException("Linux-профиль принимает домены, IP и программы по имени или абсолютному пути. Внешние списки, пины, захват и отдельные рецепты в этом редакторе не поддерживаются.");
        }
    }

    private static string[] CollectDesyncDomains(RuleSet rules, string userDomains, bool desyncByProcess)
    {
        var requested = userDomains.Split(['\r', '\n', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => ParseHost(value, exactByDefault: false))
            .ToList();

        foreach (var rule in rules.Rules.Where(rule => rule.Mode == RoutingMode.Desync))
        {
            if (rule.Match == MatchKind.Process)
                continue;
            if (rule.Match != MatchKind.Domain)
                throw new RuleConfigurationException("Десинк в Linux поддерживает домены и программы.");

            requested.Add(ParseHost(rule.Value, exactByDefault: true));
        }

        if (requested.Count == 0 && !desyncByProcess)
            throw new RuleConfigurationException("Укажите хотя бы один домен для десинка.");

        // Для одного имени движок zapret2 сохраняет только первую запись.
        var unique = requested.GroupBy(host => host.Name)
            .Select(group => new HostName(group.Key, group.All(host => host.Exact)))
            .ToArray();
        if (unique.Length > 4096)
            throw new RuleConfigurationException("Профиль десинка поддерживает до 4096 доменов.");

        var otherDomains = rules.Rules
            .Where(rule => rule.Match == MatchKind.Domain && rule.Mode != RoutingMode.Desync)
            .Select(rule => ParseHost(rule.Value, exactByDefault: true));
        if (otherDomains.Any(other => unique.Any(desync => Overlaps(other, desync))))
            throw new RuleConfigurationException("Домены из списка десинка пересекаются с маршрутами VPN или прямого подключения.");

        return unique.Select(host => host.Exact ? "^" + host.Name : host.Name).ToArray();
    }

    private static bool Overlaps(HostName left, HostName right) => left.Name == right.Name
        || (!left.Exact && right.Name.EndsWith("." + left.Name, StringComparison.Ordinal))
        || (!right.Exact && left.Name.EndsWith("." + right.Name, StringComparison.Ordinal));

    private static HostName ParseHost(string value, bool exactByDefault)
    {
        var name = value.Trim().ToLowerInvariant();
        bool exact = exactByDefault;
        if (name.StartsWith("*.", StringComparison.Ordinal))
        {
            name = name[2..];
            exact = false;
        }
        else if (name.StartsWith('^') && !exactByDefault)
        {
            name = name[1..];
            exact = true;
        }

        if (name.Length is < 3 or > 253 || !name.Contains('.')
            || Uri.CheckHostName(name) != UriHostNameType.Dns
            || name.Split('.').Any(label => label.Length is < 1 or > 63
                || label[0] == '-' || label[^1] == '-'
                || label.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')))
        {
            throw new RuleConfigurationException("Десинк и прямые исключения Linux используют доменные имена или зоны вида *.example.org.");
        }

        return new HostName(name, exact);
    }

    private sealed record HostName(string Name, bool Exact);

    private static bool IsAutomaticServer(string? server) =>
        server is null || server.Equals("auto", StringComparison.OrdinalIgnoreCase);

    private static async Task<(IReadOnlyList<ProxyServer> Servers, int Skipped, string? Panel)> ReadServersAsync(
        string source, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(source))
            throw new InvalidOperationException("Добавьте VPN-ключ, ссылку или файл подписки.");

        if (Encoding.UTF8.GetByteCount(source) > LocalSubscriptions.MaxFileBytes)
            throw new InvalidOperationException("Размер VPN-источника превышает 5 МБ.");

        try
        {
            var found = KeyImport.FromText(source);
            if (found.Keys.Count > 0)
            {
                var (servers, errors) = KeyRing.Parse(found.Keys);
                return (servers.Select(item => item.Server).ToArray(), errors.Count, null);
            }

            if (found.SubscriptionBody is { } body)
            {
                var (servers, errors) = SubscriptionParser.ParseBody(body);
                return (servers, errors.Count, null);
            }

            if (found.SubscriptionUrl is { } url)
            {
                var uri = new Uri(url);
                if (uri.Scheme != Uri.UriSchemeHttps)
                    throw new InsecureSubscriptionException();
                var info = await DownloadAsync(uri, token);
                return (info.Servers, info.Errors.Count, url);
            }

            return ([], 0, null);
        }
        catch (InsecureSubscriptionException)
        {
            throw new InvalidOperationException("Подписки должны загружаться по HTTPS.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
            or IOException or ArgumentException or FormatException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            // Исключения парсеров и HTTP могут содержать ключ или адрес подписки.
            throw new InvalidOperationException("Не удалось прочитать VPN-источник. Проверьте его формат или доступность подписки.");
        }
    }

    private sealed class InsecureSubscriptionException : Exception;

    private static async Task<SubscriptionInfo> DownloadAsync(Uri uri, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = SubscriptionClient.DefaultTimeout,
            MaxResponseContentBufferSize = LocalSubscriptions.MaxFileBytes,
        };

        var temporary = Directory.CreateTempSubdirectory("netzapret-profile-");
        try
        {
            using var client = new SubscriptionClient(http, memoryPath: Path.Combine(temporary.FullName, "agents.json"));
            return await client.FetchAsync(uri, deadline.Token);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }
}

using System.Net;
using System.Text;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;

namespace NetZapret.Desktop;

internal sealed record CompiledProfile(string Json, int ServerCount, int SkippedCount);

internal static class ProfileCompiler
{
    internal static int ValidateRules(string yaml) => RuleSetLoader.Load(yaml, strict: true).RuleSet.Rules.Count;

    internal static async Task<CompiledProfile> CompileLinuxAsync(string yaml, string source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var rules = RuleSetLoader.Load(yaml, strict: true).RuleSet;
        ValidateLinuxSupport(rules);

        var (servers, skipped, panel) = await ReadServersAsync(source, token);
        var available = servers.Where(server => server.IsUsableOutbound && !server.IsSelfRegistering).ToArray();

        if (available.Length == 0)
            throw new InvalidOperationException("Нет доступных серверов для VPN. Проверьте ключи или подписку.");

        token.ThrowIfCancellationRequested();
        var options = new SingBoxOptions
        {
            TunInterfaceName = "netzapret0",
            LinuxTun = new LinuxTunRouting(4122, 14122),
            Scope = TunnelScope.Everything,
            Keys = EngineKeys.Generate(),
            PanelHosts = SubscriptionHosts.From([panel]),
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
        if (rules.Operating is not (OperatingMode.ProxyAll or OperatingMode.ProxyStrict))
            throw new RuleConfigurationException("Для экспорта sing-box укажите mode: vpn или mode: vpn_only.");

        if (rules.DefaultMode != RoutingMode.Proxy || !IsAutomaticServer(rules.DefaultServer))
            throw new RuleConfigurationException("В режиме полного туннеля умолчание должно быть proxy с автоматическим выбором VPN.");

        if (rules.Operating == OperatingMode.ProxyStrict && rules.Rules.Count > 0)
            throw new RuleConfigurationException("В режиме vpn_only маршруты не действуют. Для маршрутов укажите mode: vpn.");

        if (rules.CaptureEntries.Count > 0 || rules.Rules.Any(rule =>
            rule.Match is not (MatchKind.Domain or MatchKind.Ip)
            || rule.Mode is not (RoutingMode.Direct or RoutingMode.Proxy)
            || rule.Recipe is not null || rule.Special != RouteSpecial.None || rule.Pin is not null
            || rule.PinHosts.Count != 0 || !IsAutomaticServer(rule.Server)))
        {
            throw new RuleConfigurationException("Экспорт sing-box поддерживает домены и IP, режимы direct и proxy с автоматическим выбором VPN. Списки, пины, захват, правила приложений и десинк задаются в исходном профиле.");
        }
    }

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
                var info = await DownloadAsync(new Uri(url), token);
                return (info.Servers, info.Errors.Count, url);
            }

            return ([], 0, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
            or IOException or ArgumentException or FormatException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            // Исключения парсеров и HTTP могут содержать ключ или адрес подписки.
            throw new InvalidOperationException("Не удалось прочитать VPN-источник. Проверьте его формат или доступность подписки.");
        }
    }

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

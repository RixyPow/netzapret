using System.Net;
using NetZapret.Core;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>Шаг автоподбора рецепта десинка для VPN-сервера.</summary>
public sealed record TunnelServerPickStep(string Label, bool Works, string Detail);

/// <summary>Итог автоподбора рецепта десинка для TCP-серверов VPN.</summary>
public sealed record TunnelServerPickResult(
    bool Found,
    bool AlreadyWorksWithoutDesync,
    string? RecipeId,
    string? RecipeTitle,
    string? ServerTag,
    double? LatencyMs,
    string Summary,
    IReadOnlyList<TunnelServerPickStep> Steps);

/// <summary>
/// Подбирает рабочий TCP-рецепт десинка <c>winws2</c> для заблокированного VPN-сервера,
/// проверяя каждый рецепт реальным <see cref="ProxyProbe"/> через <c>sing-box.exe</c>.
/// </summary>
public static class TunnelServerDesyncPicker
{
    /// <summary>Подходит ли сервер для TCP-десинка (VLESS, VMess, Trojan, AnyTLS, Shadowsocks, HTTP/SOCKS, кроме UDP-транспортов mKCP/QUIC).</summary>
    public static bool IsTcpServer(ProxyServer server) =>
        server.IsUsableOutbound
        && !server.IsSelfRegistering
        && !server.IsEndpoint
        && server.CustomProtocolScheme is null
        && server.Protocol is ProxyProtocol.Vless or ProxyProtocol.Vmess or ProxyProtocol.Trojan
            or ProxyProtocol.AnyTls or ProxyProtocol.Shadowsocks or ProxyProtocol.Http or ProxyProtocol.Socks
        && !string.Equals(server.Transport, "mkcp", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(server.Transport, "quic", StringComparison.OrdinalIgnoreCase)
        && server.Port > 0
        && !(IPAddress.TryParse(server.Host, out var ip) && IPAddress.IsLoopback(ip));

    /// <summary>
    /// Выбирает целевой TCP-сервер для пробы: закреплённый в настройках (если это TCP-сервер),
    /// иначе первый проблемный по памяти замеров, иначе первый пригодный TCP-сервер.
    /// </summary>
    public static ProxyServer? SelectTargetServer(
        IReadOnlyList<ProxyServer> servers,
        string? preferredTag,
        ServerHealthCache? health = null)
    {
        var tcp = servers.Where(IsTcpServer).ToList();
        if (tcp.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(preferredTag))
        {
            var pinned = tcp.FirstOrDefault(s =>
                string.Equals(s.Tag, preferredTag.Trim(), StringComparison.OrdinalIgnoreCase));
            if (pinned is not null)
                return pinned;
        }

        if (health is not null)
        {
            var dead = health.Dead(times: 1);
            var failing = tcp.FirstOrDefault(s => dead.Contains(s.Tag));
            if (failing is not null)
                return failing;
        }

        return tcp[0];
    }

    /// <summary>
    /// Привязывает копию сервера к конкретному разрешённому IP, сохраняя исходный домен в SNI —
    /// чтобы <see cref="ProxyProbe"/> гарантированно стучался на тот же адрес, что и фильтр пробного <c>winws2</c>.
    /// </summary>
    internal static ProxyServer PinHostToIp(ProxyServer server, IPAddress ip)
    {
        if (IPAddress.TryParse(server.Host, out _))
            return server;

        var sni = string.IsNullOrWhiteSpace(server.Sni) ? server.Host : server.Sni;
        return server with { Host = ip.ToString(), Sni = sni };
    }

    /// <summary>
    /// Проводит автоподбор рецепта десинка на выбранном (или автоматически отобранном) TCP-сервере.
    /// </summary>
    public static async Task<TunnelServerPickResult> PickAsync(
        AppSettings settings,
        IReadOnlyList<ProxyServer> servers,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        string? explicitServerTag = null)
    {
        var steps = new List<TunnelServerPickStep>();

        if (settings.WarpEnabled)
        {
            return new(false, false, null, null, null, null,
                "Сейчас включён WARP — его рукопожатие уже проходит через секцию Cloudflare TCP пресета, "
                + "отдельный десинк серверов подписки ему не нужен.",
                steps);
        }

        if (!Environment.IsPrivilegedProcess)
        {
            return new(false, false, null, null, null, null,
                "Для автоподбора рецепта нужны права администратора (пробный winws2 открывает WinDivert). "
                + "Запустите NetZapret от имени администратора или выберите рецепт вручную.",
                steps);
        }

        var singBox = SingBoxExecutable.Find();
        if (singBox is null)
        {
            return new(false, false, null, null, null, null,
                "Не найден sing-box.exe в папке engines/ — проверить серверы нечем.",
                steps);
        }

        var paths = ZapretPaths.Discover();
        if (paths is null || !File.Exists(paths.ExecutablePath))
        {
            return new(false, false, null, null, null, null,
                "Не найден winws2.exe в папке engines/ — запустить пробный десинк нечем.",
                steps);
        }

        var presetPath = ZapretPaths.FindPreset(settings.PresetName ?? AppSettings.DefaultPresetName)
            ?? ZapretPaths.FindPreset(AppSettings.DefaultPresetName);
        if (presetPath is null)
        {
            return new(false, false, null, null, null, null,
                "Не найден пресет Zapret с Lua-модулями и образцами пакетов.",
                steps);
        }

        var health = ServerHealthCache.Load();
        var target = SelectTargetServer(servers, explicitServerTag ?? settings.PreferredServer, health);
        if (target is null)
        {
            return new(false, false, null, null, null, null,
                "В активных подписках и ключах нет TCP-серверов (VLESS, VMess, Trojan, AnyTLS, Shadowsocks). "
                + "Для UDP-протоколов (Hysteria2, TUIC, WireGuard) TCP-десинк не применяется.",
                steps);
        }

        progress?.Report($"Разрешаю адрес сервера «{target.Tag}»…");

        IPAddress? targetIp = null;
        if (IPAddress.TryParse(target.Host, out var literalIp))
        {
            targetIp = literalIp;
        }
        else
        {
            using var dohHttp = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            }) { Timeout = Timeout.InfiniteTimeSpan };
            using var dohCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            dohCts.CancelAfter(TimeSpan.FromSeconds(5));
            string? resolvedText = null;
            try
            {
                resolvedText = await DohResolver.ResolveAsync(target.Host, dohHttp, dohCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            if (!string.IsNullOrWhiteSpace(resolvedText) && IPAddress.TryParse(resolvedText, out var parsedIp))
                targetIp = parsedIp;
        }

        if (targetIp is null)
        {
            return new(false, false, null, null, target.Tag, null,
                $"Не удалось разрешить адрес сервера «{target.Tag}» — проверьте DNS и сеть.",
                steps);
        }

        var pinnedServer = PinHostToIp(target, targetIp);
        var probe = new ProxyProbe(singBox);
        var defaults = new ProbeOptions();
        var pingUrl = Ping.UrlOf(settings);
        var requestTimeout = TimeSpan.FromSeconds(Math.Clamp(settings.PingTimeoutSeconds, 4, 12));
        var probeOpts = new ProbeOptions
        {
            WorkDirectory = Path.GetFullPath(Path.Combine("runtime", "probe", "tunnel-server-desync")),
            ListenPort = 21160,
            RequestTimeout = requestTimeout,
            // Иначе при PingTimeoutSeconds > 6 с базовый TotalTimeout (8 с) обрывал пробу раньше RequestTimeout.
            TotalTimeout = defaults.StartupTimeout + requestTimeout,
            ConnectivityUrls = [pingUrl, .. defaults.ConnectivityUrls.Where(u => !string.Equals(u, pingUrl, StringComparison.OrdinalIgnoreCase))],
            Fragment = settings.TlsFragment,
            RealityMlkem = settings.RealityMlkem,
            RealityMlkemAuto = settings.RealityMlkemAuto,
            KnownRealityMlkem = health.RealityMlkemTags(),
        };

        var state = SupervisorState.Load(SupervisorState.DefaultPath);
        bool winwsRunning = state is not null
            && state.IsSupervisorAlive()
            && state.Services.Any(s => s.Name == "winws2" && s.Health is ServiceHealth.Healthy or ServiceHealth.Degraded);
        bool mainDesyncsTunnelServers = winwsRunning && TunnelServerDesync.IsActiveInArgsSnapshot();

        // Шаг 1: базовая проверка без пробного winws2.
        progress?.Report(mainDesyncsTunnelServers
            ? $"Проверяю «{target.Tag}» с текущим активным десинком…"
            : $"Проверяю «{target.Tag}» без десинка…");

        var baseline = await probe.RunAsync(pinnedServer, probeOpts, cancellationToken).ConfigureAwait(false);
        if (baseline.Success)
        {
            var ms = baseline.Latency?.TotalMilliseconds;
            var detail = ms is not null ? $"ответил за {ms:0} мс" : "ответил";
            steps.Add(new(mainDesyncsTunnelServers ? "как есть (с текущим десинком)" : "без десинка", true, detail));

            if (mainDesyncsTunnelServers)
            {
                var currentId = TunnelServerDesync.EffectiveRecipeId(settings.TunnelServerDesyncRecipe);
                var currentTitle = TunnelServerDesync.RecipeTitle(currentId);
                return new(true, false, currentId, currentTitle, target.Tag, ms,
                    $"Сервер «{target.Tag}» уже работает с текущим рецептом «{currentTitle}» ({detail}).",
                    steps);
            }

            return new(false, true, null, null, target.Tag, ms,
                $"Сервер «{target.Tag}» отвечает и без десинка ({detail}) — включать десинк для серверов VPN не нужно.",
                steps);
        }

        steps.Add(new(
            mainDesyncsTunnelServers ? "как есть (с текущим десинком)" : "без десинка",
            false,
            baseline.Error ?? "не ответил"));

        // Если работающий winws2 уже перехватывает серверы VPN, второй winws2 поверх него
        // устроит двойной десинк на одних и тех же пакетах.
        if (mainDesyncsTunnelServers)
        {
            return new(false, false, null, null, target.Tag, null,
                "Сейчас десинк для серверов VPN уже активен в работающем winws2 — запустить второй пробный десинк "
                + "поверх него нельзя. Остановите движки на «Главной» (или временно выключите опцию и перезапустите) "
                + "и повторите автоподбор, либо выберите рецепт из списка вручную.",
                steps);
        }

        var preset = new PresetReader().Load(presetPath);
        IReadOnlyDictionary<string, string> luaProviders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            luaProviders = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var candidates = new List<CatalogRecipe>();
        foreach (var id in TunnelServerDesync.AutoPickOrder)
        {
            if (RecipeCatalog.Find(id) is { } recipe && RecipeCatalog.Check(recipe, preset, luaProviders).Runnable)
                candidates.Add(recipe);
        }

        if (candidates.Count == 0)
        {
            return new(false, false, null, null, target.Tag, null,
                $"В пресете «{preset.Name}» нет совместимых рецептов десинка для проверки.",
                steps);
        }

        await RecipeTrial.TrialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var recipe in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report($"Пробую «{recipe.Title}» на «{target.Tag}»…");

                var line = TunnelServerDesync.BuildProbeLine(preset, targetIp, target.Port, recipe);
                var (trial, failure) = await RecipeTrial.StartRawAsync(paths, line, cancellationToken).ConfigureAwait(false);

                if (trial is null)
                {
                    steps.Add(new(recipe.Title, false, failure ?? "пробный winws2 не запустился"));
                    continue;
                }

                ProbeResult result;
                try
                {
                    result = await probe.RunAsync(pinnedServer, probeOpts, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await trial.DisposeAsync().ConfigureAwait(false);
                }

                if (result.Success)
                {
                    var ms = result.Latency?.TotalMilliseconds;
                    var detail = ms is not null ? $"ответил за {ms:0} мс" : "ответил";
                    steps.Add(new(recipe.Title, true, detail));

                    return new(true, false, recipe.Id, recipe.Title, target.Tag, ms,
                        $"Подошёл рецепт «{recipe.Title}»: сервер «{target.Tag}» ответил ({detail}). "
                        + "Применится при следующем запуске движков.",
                        steps);
                }

                steps.Add(new(recipe.Title, false, result.Error ?? "не ответил"));
            }
        }
        finally
        {
            RecipeTrial.TrialGate.Release();
        }

        return new(false, false, null, null, target.Tag, null,
            $"Ни один из {candidates.Count} рецептов не открыл «{target.Tag}» — похоже, сервер заблокирован по IP или недоступен. "
            + "Попробуйте фрагментацию TLS, другой сервер или другой протокол.",
            steps);
    }
}

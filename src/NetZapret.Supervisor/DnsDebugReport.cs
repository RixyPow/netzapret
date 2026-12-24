using System.Text;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>
/// Безопасная диагностическая сводка всей подсистемы DNS (<c>dns.txt</c> в архиве отчёта):
/// настройки Split-DNS, скомпилированный конфиг <c>singbox.json</c> (без секретов и выходов),
/// точечные правила <c>dns:</c>, авто-десинк прямого DoH, параметры сторожа и живой <c>clash_mode</c>.
/// </summary>
public static class DnsDebugReport
{
    /// <summary>Собирает текстовую сводку <c>dns.txt</c> без ключей, паролей и личных DoH-путей.</summary>
    public static string Build(
        AppSettings settings,
        SupervisorState? state,
        string? root,
        string? singBoxJson = null,
        bool machine = false)
    {
        var sb = new StringBuilder();
        var configPath = At(root, EngineKeys.DefaultConfigPath);
        var userRulesPath = At(root, Path.Combine("config", "rules.user.yaml"));
        var dohListPath = At(root, DohDesync.DefaultListPath);
        var winwsArgsPath = At(root, WinwsCommandLine.DefaultArgsSnapshotPath);

        IReadOnlyList<UserRuleEntry> userRules = [];
        try
        {
            if (File.Exists(userRulesPath))
                userRules = UserRulesFile.Load(userRulesPath).Entries;
        }
        catch (Exception)
        {
        }

        // 1. Настройки DNS.
        sb.AppendLine("=== Настройки DNS ===");
        sb.AppendLine($"Режим движков: {settings.Engines.Describe()} (Mode={settings.Mode})");
        sb.AppendLine($"Режим DNS: {DnsModes.Word(settings.EffectiveDnsMode)} (DnsMode={settings.DnsMode?.ToString() ?? "null → миграция из DnsVia=" + settings.DnsVia})");
        sb.AppendLine($"Прямой резолвер: {settings.EffectiveDirectDnsServer}"
            + (string.IsNullOrWhiteSpace(settings.DirectDnsServer) ? " (из общего DnsServer)" : " (задан отдельно)"));
        sb.AppendLine($"Туннельный резолвер: {settings.EffectiveTunnelDnsServer}"
            + (string.IsNullOrWhiteSpace(settings.TunnelDnsServer) ? " (из общего DnsServer)" : " (задан отдельно)"));
        sb.AppendLine($"Запасной резолвер: {settings.SpareDnsServer ?? "авто"}");
        sb.AppendLine($"DNS доменов «Десинк» в Split-DNS: {DnsModes.DesyncWord(settings.DesyncDnsVia)} ({settings.DesyncDnsVia})");
        sb.AppendLine($"DNS-движок в режиме «Десинк»: {YesNo(settings.EffectiveDnsEngineInDesync)}"
            + (settings.NeedsDnsEngine ? " (поднимается движок без VPN)" : string.Empty));
        sb.AppendLine($"Авто-десинк прямого DoH: {YesNo(settings.AutoDesyncDirectDoh)}");
        sb.AppendLine($"Разрешён откат на открытый TCP:53: {YesNo(settings.AllowPlaintextTcpFallback)}");
        sb.AppendLine($"Локальные зоны (.lan/.local/.home.arpa) к роутеру: {YesNo(settings.UseRouterForLocalZones)}");
        sb.AppendLine($"Игнорировать точечный dns: маршрутов: {YesNo(settings.IgnoreRouteDns)}");
        sb.AppendLine($"Защита от утечки DNS (WFP порт 53): настройка={YesNo(settings.DnsLeakGuard)}, активна={YesNo(settings.DnsLeakGuardActive)}");
        sb.AppendLine($"DNS адаптеров Windows (AdapterDns): {settings.AdapterDns}");

        if (settings.Mode == OperatingMode.ProxyStrict && settings.EffectiveDnsMode == DnsMode.Split)
            sb.AppendLine("Примечание: включён «Игнорировать исключения» (ProxyStrict) — Split-DNS свёрнут в чистый туннельный DNS.");

        if (settings.UseRouterDns)
            sb.AppendLine($"Особый апстрим: DNS роутера {settings.RouterDnsAddress}:53 (UDP/LAN)");
        else if (settings.DnsCryptActive is { } crypt)
            sb.AppendLine($"Особый апстрим: {DnsCrypt.Describe(crypt).Title} (dnscrypt-proxy {DnsCrypt.Address}:{DnsCrypt.Port})");
        else if (settings.ModDnsActive is { } modDns)
            sb.AppendLine($"Особый апстрим: мод «{modDns.Name}» ({modDns.ProtocolLabel} {modDns.EndpointDisplay}, loopback={YesNo(modDns.IsLoopback)})");

        // 2. Скомпилированный singbox.json.
        sb.AppendLine();
        sb.AppendLine("=== Скомпилированный конфиг sing-box (DNS и rule_set) ===");
        var rawJson = singBoxJson ?? ReadText(configPath);
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            sb.AppendLine("singbox.json не найден или пуст.");
        }
        else
        {
            AppendCompiledSection(sb, configPath, rawJson, fromMemory: singBoxJson is not null);
        }

        // 3. Точечные правила dns: в rules.user.yaml.
        sb.AppendLine();
        sb.AppendLine("=== Точечный DNS в правилах (config/rules.user.yaml) ===");
        var dnsEntries = userRules
            .Where(e => !e.Off && !string.IsNullOrWhiteSpace(e.Dns))
            .ToList();

        if (dnsEntries.Count == 0)
        {
            sb.AppendLine("Правил с заданным полем dns: нет.");
        }
        else
        {
            var reason = WhyRouteDnsInactive(settings);
            sb.AppendLine($"Правил с полем dns: {dnsEntries.Count}" + (reason is null ? " (активны)" : $" (НЕ применяются: {reason})"));
            foreach (var entry in dnsEntries.Take(40))
            {
                var ignoredForKind = entry.Match is not (MatchKind.Domain or MatchKind.HostList)
                    ? " [игнорируется: только для доменов и списков доменов]"
                    : string.Empty;
                sb.AppendLine($"  - [{entry.Match}] {entry.Value} (путь={entry.Mode}) → dns: {LogSecrets.Scrub(entry.Dns!)}{ignoredForKind}");
            }

            if (dnsEntries.Count > 40)
                sb.AppendLine($"  … и ещё {dnsEntries.Count - 40}");
        }

        // 4. Авто-десинк прямого DoH.
        sb.AppendLine();
        sb.AppendLine("=== Авто-десинк прямого DoH (DohDesync) ===");
        var (expectedDomains, expectedPorts) = DohDesync.CollectTargets(DohDesyncTargets.FromSettings(settings, userRules));
        sb.AppendLine($"Включён в настройках: {YesNo(settings.AutoDesyncDirectDoh)}");
        sb.AppendLine(expectedDomains.Count == 0
            ? "Ожидаемые зарубежные цели: нет (российский, локальный или туннельный резолвер)"
            : $"Ожидаемые зарубежные цели ({expectedDomains.Count}, порты {expectedPorts}): {string.Join(", ", expectedDomains)}");

        var fileDomains = ReadListFile(dohListPath);
        sb.AppendLine(fileDomains is null
            ? "Файл runtime/desync-doh.txt: отсутствует"
            : fileDomains.Count == 0
                ? "Файл runtime/desync-doh.txt: пуст"
                : $"Файл runtime/desync-doh.txt ({fileDomains.Count}): {string.Join(", ", fileDomains)}");

        var winwsArgs = ReadText(winwsArgsPath);
        if (winwsArgs is null)
        {
            sb.AppendLine("Профиль в winws2-args.txt: снимок аргументов отсутствует");
        }
        else
        {
            bool hasProfile = winwsArgs.Contains(DohDesync.ProfileName, StringComparison.OrdinalIgnoreCase)
                || winwsArgs.Contains("desync-doh.txt", StringComparison.OrdinalIgnoreCase);
            sb.AppendLine($"Профиль «{DohDesync.ProfileName}» в winws2-args.txt: {YesNo(hasProfile)}");
        }

        // 5. Сторож и живое состояние.
        sb.AppendLine();
        sb.AppendLine("=== Сторож DNS и живое состояние ===");
        var upstream = !string.IsNullOrWhiteSpace(rawJson) ? DnsUpstream.FromJson(rawJson) : null;
        if (upstream is null)
        {
            sb.AppendLine("DnsUpstream.FromConfig: нет данных (конфиг не содержит прямого DoH/DoT или не найден).");
        }
        else
        {
            bool hasHttpPath = upstream.Type is "https" or "h3";
            sb.AppendLine($"Прямой апстрим сторожа: {upstream.Server} (тип={upstream.Type}"
                + (string.IsNullOrWhiteSpace(upstream.Name) ? string.Empty : $", SNI={upstream.Name}")
                + (hasHttpPath ? $", путь={SanitizeDohPath(upstream.Path)}" : string.Empty)
                + ")");
            sb.AppendLine($"Запасной апстрим сторожа: {(upstream.Spare is { } sp ? $"{sp.Server} ({sp.Type})" : "нет")}");
            sb.AppendLine($"Ступени отказоустойчивости: TCP/53={YesNo(upstream.TcpFallback)}, откат в туннель={YesNo(upstream.TunnelFallback)}, селектор dns-path={YesNo(upstream.HasDnsPath)}");
        }

        var dnsService = state?.Services.FirstOrDefault(s =>
            string.Equals(s.Name, "sing-box", StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.Name, DnsEngine.ServiceName, StringComparison.OrdinalIgnoreCase));

        if (dnsService is not null)
        {
            sb.AppendLine($"Служба «{dnsService.Name}»: {dnsService.Health}"
                + (dnsService.DnsDown ? " [DnsDown]" : string.Empty));
            if (!string.IsNullOrWhiteSpace(dnsService.DnsNotice))
                sb.AppendLine($"Уведомление сторожа: {LogSecrets.Scrub(dnsService.DnsNotice)}");
            if (!string.IsNullOrWhiteSpace(dnsService.Remark))
                sb.AppendLine($"Примечание службы: {LogSecrets.Scrub(dnsService.Remark)}");
        }

        if (machine && state is not null && state.IsSupervisorAlive() && state.EngineAnswersDns())
        {
            AppendLiveClashState(sb, settings, state, configPath, upstream);
        }

        return sb.ToString();
    }

    private static void AppendCompiledSection(StringBuilder sb, string configPath, string rawJson, bool fromMemory)
    {
        try
        {
            var sizeBytes = !fromMemory && File.Exists(configPath)
                ? new FileInfo(configPath).Length
                : Encoding.UTF8.GetByteCount(rawJson);
            sb.AppendLine($"Размер singbox.json: {sizeBytes / 1024.0:0.0} КБ ({sizeBytes} Б)");

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("dns", out var dns) && dns.ValueKind == JsonValueKind.Object)
            {
                var final = Str(dns, "final") ?? "?";
                var strategy = Str(dns, "strategy");
                bool indepCache = dns.TryGetProperty("independent_cache", out var ic) && ic.ValueKind == JsonValueKind.True;
                sb.AppendLine($"dns.final={final}"
                    + (strategy is not null ? $", strategy={strategy}" : string.Empty)
                    + $", independent_cache={YesNo(indepCache)}");

                bool hasRemoteTcp = false;
                var profileTags = new List<string>();

                if (dns.TryGetProperty("servers", out var servers) && servers.ValueKind == JsonValueKind.Array)
                {
                    sb.AppendLine($"Серверы dns.servers ({servers.GetArrayLength()}):");
                    foreach (var s in servers.EnumerateArray())
                    {
                        if (s.ValueKind != JsonValueKind.Object)
                            continue;

                        var tag = Str(s, "tag") ?? "?";
                        var type = Str(s, "type") ?? "?";
                        var addr = Str(s, "server");
                        var port = s.TryGetProperty("server_port", out var p) && p.ValueKind == JsonValueKind.Number
                            ? p.GetInt32().ToString()
                            : null;
                        var detour = Str(s, "detour");
                        var path = Str(s, "path");
                        string? sni = null;
                        if (s.TryGetProperty("tls", out var tls) && tls.ValueKind == JsonValueKind.Object)
                            sni = Str(tls, "server_name");

                        if (string.Equals(tag, SingBoxOptions.DnsTcpTag, StringComparison.OrdinalIgnoreCase))
                            hasRemoteTcp = true;
                        if (tag.StartsWith(SingBoxOptions.DnsProfilePrefix, StringComparison.Ordinal))
                            profileTags.Add(tag);

                        var meta = new List<string>();
                        if (!string.IsNullOrWhiteSpace(addr))
                            meta.Add(port is not null ? $"{addr}:{port}" : addr);
                        if (!string.IsNullOrWhiteSpace(sni))
                            meta.Add($"sni={sni}");
                        if (!string.IsNullOrWhiteSpace(path))
                            meta.Add($"path={SanitizeDohPath(path)}");
                        if (!string.IsNullOrWhiteSpace(detour))
                            meta.Add($"detour={detour}");

                        sb.AppendLine($"  - {tag} [{type}]" + (meta.Count > 0 ? ": " + string.Join(", ", meta) : string.Empty));
                    }
                }

                sb.AppendLine($"Открытый remote-tcp в конфиге: {YesNo(hasRemoteTcp)}; точечных профилей dns-profile-*: {profileTags.Count}");

                if (dns.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array)
                {
                    var byTarget = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    int spareModeRules = 0;
                    int tunnelFallbackRules = 0;
                    int tcpModeRules = 0;

                    foreach (var r in rules.EnumerateArray())
                    {
                        if (r.ValueKind != JsonValueKind.Object)
                            continue;

                        var clashMode = Str(r, "clash_mode");
                        if (string.Equals(clashMode, SingBoxOptions.DnsSpareMode, StringComparison.OrdinalIgnoreCase))
                            spareModeRules++;
                        else if (string.Equals(clashMode, SingBoxOptions.DnsTunnelFallbackMode, StringComparison.OrdinalIgnoreCase))
                            tunnelFallbackRules++;
                        else if (string.Equals(clashMode, SingBoxOptions.DnsTcpMode, StringComparison.OrdinalIgnoreCase))
                            tcpModeRules++;

                        var action = Str(r, "action");
                        var srv = Str(r, "server");
                        string bucket;
                        if (string.Equals(action, "predefined", StringComparison.OrdinalIgnoreCase))
                        {
                            var rcode = Str(r, "rcode") ?? "NOERROR";
                            bucket = $"predefined:{rcode}";
                        }
                        else if (!string.IsNullOrWhiteSpace(srv))
                        {
                            bucket = srv.StartsWith(SingBoxOptions.DnsProfilePrefix, StringComparison.Ordinal)
                                ? "dns-profile-*"
                                : srv;
                        }
                        else
                        {
                            bucket = action ?? "other";
                        }

                        byTarget[bucket] = byTarget.GetValueOrDefault(bucket) + 1;
                    }

                    var breakdown = string.Join(", ", byTarget
                        .OrderByDescending(kv => kv.Value)
                        .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => $"{kv.Key}={kv.Value}"));
                    sb.AppendLine($"Правил dns.rules: {rules.GetArrayLength()} ({breakdown})");
                    sb.AppendLine($"Правил failover по clash_mode: dns-spare={spareModeRules}, dns-tunnel-fallback={tunnelFallbackRules}, dns-tcp={tcpModeRules}");
                }
            }
            else
            {
                sb.AppendLine("Секция dns в singbox.json отсутствует.");
            }

            if (root.TryGetProperty("route", out var route)
                && route.ValueKind == JsonValueKind.Object
                && route.TryGetProperty("rule_set", out var ruleSets)
                && ruleSets.ValueKind == JsonValueKind.Array
                && ruleSets.GetArrayLength() > 0)
            {
                sb.AppendLine($"Наборы route.rule_set ({ruleSets.GetArrayLength()}):");
                foreach (var rs in ruleSets.EnumerateArray())
                {
                    if (rs.ValueKind != JsonValueKind.Object)
                        continue;

                    var tag = Str(rs, "tag") ?? "?";
                    var type = Str(rs, "type") ?? "?";
                    var format = Str(rs, "format");
                    string details = type;

                    if (string.Equals(type, "inline", StringComparison.OrdinalIgnoreCase)
                        && rs.TryGetProperty("rules", out var rsRules)
                        && rsRules.ValueKind == JsonValueKind.Array)
                    {
                        int domains = 0;
                        int suffixes = 0;
                        int cidrs = 0;
                        foreach (var item in rsRules.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object)
                                continue;
                            if (item.TryGetProperty("domain", out var d) && d.ValueKind == JsonValueKind.Array)
                                domains += d.GetArrayLength();
                            if (item.TryGetProperty("domain_suffix", out var ds) && ds.ValueKind == JsonValueKind.Array)
                                suffixes += ds.GetArrayLength();
                            if (item.TryGetProperty("ip_cidr", out var ip) && ip.ValueKind == JsonValueKind.Array)
                                cidrs += ip.GetArrayLength();
                        }

                        var counts = new List<string>();
                        if (domains > 0) counts.Add($"domain={domains}");
                        if (suffixes > 0) counts.Add($"domain_suffix={suffixes}");
                        if (cidrs > 0) counts.Add($"ip_cidr={cidrs}");
                        if (counts.Count > 0)
                            details += " (" + string.Join(", ", counts) + ")";
                    }
                    else if (!string.IsNullOrWhiteSpace(format))
                    {
                        details += $" ({format})";
                    }

                    sb.AppendLine($"  - {tag}: {details}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            sb.AppendLine("Ошибка разбора singbox.json: " + ex.GetBaseException().Message);
        }
    }

    private static void AppendLiveClashState(
        StringBuilder sb,
        AppSettings settings,
        SupervisorState state,
        string configPath,
        DnsUpstream? upstream)
    {
        try
        {
            var clashPort = EnginePorts.CurrentClashPort(configPath);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var api = new ClashApi($"127.0.0.1:{clashPort}", keys: EngineKeys.Current(configPath));

            var mode = Task.Run(() => api.ModeAsync(limit.Token)).GetAwaiter().GetResult();
            sb.AppendLine($"Живой Clash API clash_mode: {mode ?? "не ответил"}");

            if (upstream?.HasDnsPath == true)
            {
                var path = Task.Run(() => api.SelectedAsync(SingBoxOptions.DnsPathTag, limit.Token)).GetAwaiter().GetResult();
                sb.AppendLine($"Живой селектор dns-path: {path ?? "не ответил"}");
            }

            var liveLine = DnsNow.DescribeLive(settings, state, DnsUpstream.ReadLiveConfig(configPath));
            if (!string.IsNullOrWhiteSpace(liveLine))
                sb.AppendLine($"Сводка DnsNow.DescribeLive: {LogSecrets.Scrub(liveLine)}");
        }
        catch (Exception ex)
        {
            sb.AppendLine("Живой Clash API: не прочитался (" + ex.GetBaseException().Message + ")");
        }
    }

    private static string? WhyRouteDnsInactive(AppSettings settings)
    {
        if (!settings.NeedsProxy && !settings.NeedsDnsEngine)
            return "DNS-движок выключен";
        if (settings.Mode == OperatingMode.ProxyStrict)
            return "включён «Игнорировать исключения» (ProxyStrict)";
        if (settings.IgnoreRouteDns)
            return "включён «Игнорировать DNS в маршрутах»";
        if (settings.UseRouterDns)
            return "выбран DNS роутера";
        if (settings.DnsCryptActive is not null)
            return "выбран dnscrypt-proxy";
        if (settings.ModDnsActive is { IsLoopback: true })
            return "выбран локальный DNS-прокси мода";
        return null;
    }

    /// <summary>Извлекает читаемое имя процесса из <c>process_path_regex</c> формата <c>SingBoxConfigCompiler.ProcessPathRegex</c>.</summary>
    internal static string ExtractProcessLabel(string regex)
    {
        var text = regex.Trim();
        if (text.StartsWith("(?i)", StringComparison.Ordinal))
            text = text[4..];
        if (text.EndsWith("$", StringComparison.Ordinal))
            text = text[..^1];

        const string barePrefix = "(^|[/\\\\])";
        if (text.StartsWith(barePrefix, StringComparison.Ordinal))
        {
            text = text[barePrefix.Length..];
        }
        else
        {
            if (text.StartsWith("^", StringComparison.Ordinal))
                text = text[1..];
            text = text.Replace("[/\\\\]", "\\", StringComparison.Ordinal);
        }

        // Снимаем экранирование метасимволов Go RE2 (например, Discord\.exe → Discord.exe).
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                var next = text[i + 1];
                if (next is '\\' or '.' or '+' or '*' or '?' or '(' or ')' or '|' or '[' or ']' or '{' or '}' or '^' or '$')
                {
                    sb.Append(next);
                    i++;
                    continue;
                }
            }

            sb.Append(text[i]);
        }

        return sb.ToString();
    }

    private static string SanitizeDohPath(string? path)
    {
        var trimmed = path?.Trim();
        return string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, "/dns-query", StringComparison.OrdinalIgnoreCase)
            ? "/dns-query"
            : "/<скрыт>";
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static string At(string? root, string relative) =>
        string.IsNullOrEmpty(root) ? relative : Path.Combine(root, relative);

    private static string? ReadText(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static List<string>? ReadListFile(string path)
    {
        var text = ReadText(path);
        if (text is null)
            return null;

        return text.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToList();
    }

    private static string YesNo(bool value) => value ? "да" : "нет";
}

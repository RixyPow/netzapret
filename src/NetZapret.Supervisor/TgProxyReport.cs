using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using NetZapret.Core;
using NetZapret.Proxy;

namespace NetZapret.Supervisor;

/// <summary>Сводная статистика по журналу <c>tg-ws-proxy.log</c> за последний запуск.</summary>
public sealed record TgProxyDcStats(
    string Dc,
    int DirectWs,
    int CfProxy,
    int CooldownSkips,
    int ZeroDownSessions);

/// <summary>Итог разбора журнала <c>tg-ws-proxy.log</c>.</summary>
public sealed record TgProxyLogSummary(
    int TotalLines,
    IReadOnlyList<TgProxyDcStats> ByDc,
    int ErrorLines,
    int WarnLines,
    IReadOnlyList<string> SampleErrors);

/// <summary>
/// Подробная диагностика прокси Telegram (<c>tg-proxy.txt</c>) для отчёта поддержки:
/// настройки, состояние службы, итог автоподбора, статистика по DC из журнала и живая
/// проба локального порта, прямого WS (149.154.167.220) и первого CF-моста.
/// </summary>
/// <remarks>
/// Секрет прокси (<c>TelegramProxySecret</c>) здесь никогда не читается и не выводится.
/// </remarks>
/// <summary>Краткий итог живой пробы прокси Telegram (для отчёта и «Проверки блокировок»).</summary>
public sealed record TgLiveProbeResult(bool Ok, string Summary, IReadOnlyList<string> Lines);

public static class TgProxyReport
{
    private static readonly Regex DcToken = new(
        @"\b(?<dc>DC\d+m?)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(4);

    /// <summary>Собирает текст <c>tg-proxy.txt</c>.</summary>
    public static string Build(
        AppSettings settings,
        SupervisorState? mainState,
        SupervisorState? standaloneState,
        string? logText,
        string? tunePath,
        bool machine)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Прокси Telegram (tg-ws-proxy)");
        sb.AppendLine();

        int effectiveSocksPort = TgWsProxy.SocksPort(settings.TelegramProxySocksPort, settings.TelegramProxyPort);
        sb.AppendLine("Настройки");
        sb.AppendLine($"  включён: {(settings.TelegramProxy ? "да" : "нет")}; отдельно от движков: {(settings.TelegramProxyAlways ? "да" : "нет")}");
        sb.AppendLine($"  порт MTProto: {(settings.TelegramProxyLan ? "0.0.0.0" : "127.0.0.1")}:{settings.TelegramProxyPort}");
        sb.AppendLine($"  SOCKS5: {(settings.TelegramProxySocks ? $"включён (порт {effectiveSocksPort})" : "выключен")}");
        sb.AppendLine($"  автоподбор путей: {(settings.TelegramProxyAuto ? "включён" : "выключен")}; прямой DC2/DC4: {(settings.TelegramProxyDirect ? "да" : "нет")}; прямой DC1/3/5: {(settings.TelegramProxyDirectOther ? "да" : "нет")}; таймаут CF: {settings.TelegramProxyCfTimeout} с; TLS для CF: {TgWsProxy.DescribeCfTls(settings.TelegramProxyCfTls)}");

        if (!string.IsNullOrWhiteSpace(settings.TelegramProxyWorkerDomains))
        {
            var customDomains = settings.TelegramProxyWorkerDomains
                .Split(['\r', '\n', ',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (customDomains.Length > 0)
                sb.AppendLine($"  свои домены CF ({customDomains.Length}): {string.Join(", ", customDomains.Take(8))}");
        }

        sb.AppendLine();

        var svc = mainState?.Services.FirstOrDefault(s => string.Equals(s.Name, "tg-ws-proxy", StringComparison.OrdinalIgnoreCase))
            ?? standaloneState?.Services.FirstOrDefault(s => string.Equals(s.Name, "tg-ws-proxy", StringComparison.OrdinalIgnoreCase));
        bool standalone = mainState?.Services.Any(s => string.Equals(s.Name, "tg-ws-proxy", StringComparison.OrdinalIgnoreCase)) != true
            && svc is not null;

        sb.AppendLine("Служба");
        if (svc is null)
        {
            sb.AppendLine("  не запускалась");
        }
        else
        {
            sb.Append($"  состояние: {svc.Health}");
            if (standalone)
                sb.Append(" (отдельно от движков)");
            if (svc.ProcessId is { } pid)
                sb.Append($", PID {pid}");
            if (svc.RestartCount > 0)
                sb.Append($", перезапусков {svc.RestartCount}");
            if (svc.StartedAt is { } started)
                sb.Append($", поднят {started.ToLocalTime():dd.MM HH:mm:ss}");
            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(svc.LastErrorCode) || !string.IsNullOrWhiteSpace(svc.LastError))
                sb.AppendLine($"  последняя ошибка: [{svc.LastErrorCode ?? "?"}] {(svc.LastError is null ? string.Empty : LogSecrets.Scrub(svc.LastError))}");
        }

        sb.AppendLine();

        TgProxyTuning? tuning = null;
        if (!string.IsNullOrWhiteSpace(tunePath) && File.Exists(tunePath))
        {
            try
            {
                tuning = TgProxyTune.Load(tunePath);
            }
            catch (Exception)
            {
            }
        }

        sb.AppendLine("Последний автоподбор (tg-proxy-tune.json)");
        if (tuning is null)
        {
            sb.AppendLine("  не проводился или файл не найден");
        }
        else
        {
            var directText = tuning.Direct
                ? (tuning.DirectMs is { } dms ? $"ответил за {dms} мс" : "ответил")
                : "не ответил";
            sb.AppendLine($"  снят: {tuning.At.ToLocalTime():dd.MM.yyyy HH:mm:ss}; проверено доменов: {tuning.Tried}; прямой путь (149.154.167.220): {directText}");
            if (tuning.Bridges.Count == 0)
            {
                sb.AppendLine("  живых CF-мостов не найдено");
            }
            else
            {
                foreach (var b in tuning.Bridges.Take(6))
                {
                    var ip = string.IsNullOrWhiteSpace(b.Address) ? string.Empty : $" ({b.Address})";
                    var transport = b.PlainHttp ? " [HTTP:80]" : string.Empty;
                    sb.AppendLine($"  мост: {b.Domain}{ip}{transport} — {b.Ms} мс");
                }
            }
        }

        sb.AppendLine();

        var stats = SummarizeLog(logText);
        sb.AppendLine("Статистика по журналу tg-ws-proxy.log (последний запуск)");
        if (stats.TotalLines == 0)
        {
            sb.AppendLine("  журнал пуст или отсутствует");
        }
        else
        {
            sb.AppendLine($"  строк в запуске: {stats.TotalLines}; ошибок (ERROR): {stats.ErrorLines}; предупреждений (WARN): {stats.WarnLines}");
            if (stats.ByDc.Count == 0)
            {
                sb.AppendLine("  подключений к DC в журнале не зафиксировано (клиент Telegram не подключался к прокси или трафик не дошёл)");
            }
            else
            {
                foreach (var dc in stats.ByDc)
                {
                    var parts = new List<string>();
                    if (dc.DirectWs > 0) parts.Add($"прямой WS: {dc.DirectWs}");
                    if (dc.CfProxy > 0) parts.Add($"через CF: {dc.CfProxy}");
                    if (dc.CooldownSkips > 0) parts.Add($"пропуск/cooldown: {dc.CooldownSkips}");
                    if (dc.ZeroDownSessions > 0) parts.Add($"сессий с ↓0 Б: {dc.ZeroDownSessions}");
                    sb.AppendLine($"  {dc.Dc}: {string.Join(", ", parts)}");
                }
            }

            if (stats.SampleErrors.Count > 0)
            {
                sb.AppendLine("  последние ошибки/предупреждения:");
                foreach (var err in stats.SampleErrors)
                    sb.AppendLine("    " + err);
            }
        }

        if (machine && (settings.TelegramProxy || svc is not null))
        {
            sb.AppendLine();
            sb.Append(RunLiveProbe(settings, tuning));
        }

        return sb.ToString();
    }

    /// <summary>Агрегирует последний запуск из текста <c>tg-ws-proxy.log</c> по DC, типам маршрутов и ошибкам.</summary>
    public static TgProxyLogSummary SummarizeLog(string? logText)
    {
        if (string.IsNullOrWhiteSpace(logText))
            return new TgProxyLogSummary(0, [], 0, 0, []);

        var allLines = logText.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // Берём только последний запуск после последнего баннера супервизора (если он есть).
        int start = 0;
        for (int i = allLines.Length - 1; i >= 0; i--)
        {
            if (allLines[i].Contains("[супервизор] === запуск tg-ws-proxy", StringComparison.OrdinalIgnoreCase))
            {
                start = i;
                break;
            }
        }

        var dcMap = new Dictionary<string, (int Direct, int Cf, int Skip, int ZeroDown)>(StringComparer.OrdinalIgnoreCase);
        int errors = 0;
        int warns = 0;
        var sampleErrors = new List<string>();

        int count = 0;
        for (int i = start; i < allLines.Length; i++)
        {
            var line = allLines[i].Trim();
            if (line.Length == 0)
                continue;

            count++;

            bool isErr = line.Contains(" ERROR ", StringComparison.Ordinal)
                || line.Contains("FATAL", StringComparison.OrdinalIgnoreCase);
            bool isWarn = !isErr && line.Contains(" WARN ", StringComparison.Ordinal);

            if (isErr) errors++;
            else if (isWarn) warns++;

            if (isErr || isWarn)
            {
                // Вычищаем секреты и %USERPROFILE% ДО обрезки на 180 символах, чтобы не разрезать secret=/путь пополам.
                var scrubbed = SupportReport.Redact(line, []);
                var trimmed = scrubbed.Length > 180 ? scrubbed[..180] + "…" : scrubbed;
                if (sampleErrors.Count >= 4)
                    sampleErrors.RemoveAt(0);
                sampleErrors.Add(trimmed);
            }

            if (!line.Contains("DC", StringComparison.Ordinal))
                continue;

            Match m;
            try
            {
                m = DcToken.Match(line);
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }

            if (!m.Success)
                continue;

            var dc = m.Groups["dc"].Value;
            dcMap.TryGetValue(dc, out var cur);

            if (line.Contains("→ WS connected", StringComparison.OrdinalIgnoreCase)
                || line.Contains("→ pool hit via", StringComparison.OrdinalIgnoreCase))
            {
                cur.Direct++;
            }
            else if (line.Contains("CF proxy connected", StringComparison.OrdinalIgnoreCase)
                || line.Contains("CF proxy pool hit", StringComparison.OrdinalIgnoreCase))
            {
                cur.Cf++;
            }
            else if (line.Contains("IP in cooldown", StringComparison.OrdinalIgnoreCase)
                || line.Contains("no reachable --dc-ip target", StringComparison.OrdinalIgnoreCase))
            {
                cur.Skip++;
            }

            if (line.Contains("WS session closed", StringComparison.OrdinalIgnoreCase)
                && (line.Contains("↓0.0B", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("↓0B", StringComparison.OrdinalIgnoreCase)))
            {
                cur.ZeroDown++;
            }

            if (cur.Direct > 0 || cur.Cf > 0 || cur.Skip > 0 || cur.ZeroDown > 0)
                dcMap[dc] = cur;
        }

        var byDc = dcMap
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new TgProxyDcStats(kv.Key, kv.Value.Direct, kv.Value.Cf, kv.Value.Skip, kv.Value.ZeroDown))
            .ToList();

        return new TgProxyLogSummary(count, byDc, errors, warns, sampleErrors);
    }

    /// <summary>
    /// Короткая живая проба Telegram (локальный порт, если прокси включён, плюс прямой WS и лучший CF-мост)
    /// — для карточки в «Проверке блокировок» и консольной проверки.
    /// </summary>
    public static async Task<TgLiveProbeResult> ProbeLiveAsync(
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(ProbeBudget);
        var token = cts.Token;

        TgProxyTuning? tuning = null;
        try
        {
            if (File.Exists(TgProxyTune.StatePath))
                tuning = TgProxyTune.Load(TgProxyTune.StatePath);
        }
        catch (Exception)
        {
        }

        Task<string?> localMtTask = settings.TelegramProxy
            ? ProbeLocalPortAsync(settings.TelegramProxyPort, token)
            : Task.FromResult<string?>(null);

        Task<string?> directWsTask = ProbeWsPathAsync("149.154.167.220", "kws2.web.telegram.org", token);

        TgBridge? topBridge = tuning?.Bridges.FirstOrDefault();
        Task<string?> cfWsTask = topBridge is not null
            ? ProbeCfWsPathAsync(topBridge, settings.TelegramProxyCfTls, token)
            : Task.FromResult<string?>(null);

        await Task.WhenAll(localMtTask, directWsTask, cfWsTask).ConfigureAwait(false);

        var lines = new List<string>();
        bool localOk = !settings.TelegramProxy || (localMtTask.Result?.StartsWith("отвечает", StringComparison.Ordinal) == true);
        bool directOk = directWsTask.Result?.StartsWith("HTTP 101", StringComparison.Ordinal) == true;
        bool cfOk = cfWsTask.Result?.StartsWith("HTTP 101", StringComparison.Ordinal) == true;

        if (localMtTask.Result is not null)
            lines.Add($"локальный порт ({settings.TelegramProxyPort}): {localMtTask.Result}");
        lines.Add($"прямой WS (149.154.167.220): {directWsTask.Result}");
        if (topBridge is not null && cfWsTask.Result is not null)
            lines.Add($"CF-мост ({topBridge.Domain}): {cfWsTask.Result}");

        bool ok = localOk && (directOk || cfOk);
        var summary = !localOk
            ? $"локальный порт {settings.TelegramProxyPort} не отвечает"
            : directOk && cfOk ? "прямой WS и CF-мост отвечают"
            : directOk ? "прямой WS отвечает"
            : cfOk ? $"CF-мост ({topBridge?.Domain}) отвечает, прямой WS закрыт"
            : "ни прямой WS, ни CF-мост не ответили";

        return new TgLiveProbeResult(ok, summary, lines);
    }

    private static string RunLiveProbe(AppSettings settings, TgProxyTuning? tuning)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Живая проба прокси Telegram");

        using var cts = new CancellationTokenSource(ProbeBudget);
        var token = cts.Token;

        int effectiveSocksPort = TgWsProxy.SocksPort(settings.TelegramProxySocksPort, settings.TelegramProxyPort);
        Task<string?> localMtTask = ProbeLocalPortAsync(settings.TelegramProxyPort, token);
        Task<string?> localSocksTask = settings.TelegramProxySocks
            ? ProbeLocalPortAsync(effectiveSocksPort, token)
            : Task.FromResult<string?>(null);

        Task<string?> directWsTask = ProbeWsPathAsync("149.154.167.220", "kws2.web.telegram.org", token);

        TgBridge? topBridge = tuning?.Bridges.FirstOrDefault();
        Task<string?> cfWsTask = topBridge is not null
            ? ProbeCfWsPathAsync(topBridge, settings.TelegramProxyCfTls, token)
            : Task.FromResult<string?>(null);

        Task.WhenAll(localMtTask, localSocksTask, directWsTask, cfWsTask).GetAwaiter().GetResult();

        sb.AppendLine($"  локальный порт MTProto (127.0.0.1:{settings.TelegramProxyPort}): {localMtTask.Result}");
        if (localSocksTask.Result is not null)
            sb.AppendLine($"  локальный порт SOCKS5 (127.0.0.1:{effectiveSocksPort}): {localSocksTask.Result}");
        sb.AppendLine($"  прямой WS (kws2.web.telegram.org @ 149.154.167.220:443): {directWsTask.Result}");
        if (topBridge is not null && cfWsTask.Result is not null)
            sb.AppendLine($"  CF-мост (kws2.{topBridge.Domain}): {cfWsTask.Result}");

        return sb.ToString();
    }

    private static async Task<string?> ProbeLocalPortAsync(int port, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            step.CancelAfter(TimeSpan.FromMilliseconds(1200));
            await client.ConnectAsync(IPAddress.Loopback, port, step.Token).ConfigureAwait(false);
            sw.Stop();
            return $"отвечает ({sw.ElapsedMilliseconds} мс)";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return "таймаут";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return "не отвечает (" + ex.GetBaseException().Message + ")";
        }
    }

    private static async Task<string?> ProbeCfWsPathAsync(
        TgBridge bridge, TgCfTlsMode cfTls, CancellationToken cancellationToken)
    {
        var host = $"kws2.{bridge.Domain}";

        if (cfTls == TgCfTlsMode.NoTls || bridge.PlainHttp)
            return await ProbeWsPathAsync(bridge.Address, host, cancellationToken, plainHttp: true).ConfigureAwait(false);

        var tls = await ProbeWsPathAsync(bridge.Address, host, cancellationToken, plainHttp: false).ConfigureAwait(false);
        if (tls?.StartsWith("HTTP 101", StringComparison.Ordinal) == true || cfTls != TgCfTlsMode.HttpFallback)
            return tls;

        var plain = await ProbeWsPathAsync(bridge.Address, host, cancellationToken, plainHttp: true).ConfigureAwait(false);
        return plain?.StartsWith("HTTP 101", StringComparison.Ordinal) == true ? plain : tls;
    }

    private static async Task<string?> ProbeWsPathAsync(
        string? address, string host, CancellationToken cancellationToken, bool plainHttp = false)
    {
        try
        {
            var ms = await TgProxyTune.UpgradeAsync(address, host, cancellationToken, plainHttp).ConfigureAwait(false);
            var tag = plainHttp ? " [HTTP:80]" : string.Empty;
            return ms is { } elapsed ? $"HTTP 101 WebSocket ок{tag} ({elapsed} мс)" : $"не ответил переходом 101{tag} (таймаут или 503/блокировка)";
        }
        catch (OperationCanceledException)
        {
            return "таймаут";
        }
        catch (Exception ex)
        {
            return "ошибка: " + ex.GetBaseException().Message;
        }
    }
}

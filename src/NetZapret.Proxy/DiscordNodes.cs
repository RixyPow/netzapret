using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Services;

namespace NetZapret.Proxy;

/// <summary>Часть Discord, проверяемая автонастройкой.</summary>
public enum DiscordPartKind
{
    Updates,
    Main,
    Gateway,
    Cdn,
    Media,
    Images,
    VoiceControl443,
    VoiceControl2083,
}

/// <summary>Результат замера одной сетевой цели Discord.</summary>
public sealed record DiscordTargetResult
{
    public required DiscordPartKind Kind { get; init; }

    /// <summary>Понятное название части для таблицы окна и журнала.</summary>
    public required string Label { get; init; }

    /// <summary>DNS-имя, по которому резолвился адрес.</summary>
    public required string DnsHost { get; init; }

    /// <summary>Имя в TLS SNI / QUIC.</summary>
    public required string Sni { get; init; }

    public required int Port { get; init; }

    /// <summary>IPv4-адрес; <c>null</c> — имя не разрешилось.</summary>
    public string? Address { get; init; }

    /// <summary>Адрес подставной (198.18.x.x) — часть уже заведена в VPN, десинк её не трогает.</summary>
    public bool Tunnelled { get; init; }

    public int Tries { get; init; }

    public int TcpOk { get; init; }

    public int TlsOk { get; init; }

    public int? BestTcpMs { get; init; }

    public int? BestTlsMs { get; init; }

    /// <summary>
    /// Встал ли TCP мимо десинка (с портов пробы), если через десинк TCP не встал ни разу.
    /// <c>true</c> доказывает, что SYN глушит секция <c>discord.com (IP fallback)</c> (случай №52);
    /// <c>false</c> — адрес или порт закрыт самим провайдером; <c>null</c> — не проверялось.
    /// </summary>
    public bool? AsideTcpOk { get; init; }

    public int QuicTries { get; init; }

    public int QuicOk { get; init; }

    public string Detail { get; init; } = string.Empty;

    /// <summary>Хост и порт взяты из реального звонка в журнале <c>renderer_js.log</c> (а не синтетические).</summary>
    public bool FromLog { get; init; }

    public bool Measured => Address is not null && !Tunnelled && Tries > 0;

    /// <summary>Цель считается рабочей по TCP/TLS, если хотя бы одна попытка дошла до ответа TLS.</summary>
    public bool Healthy => Measured && TlsOk > 0;

    /// <summary>TCP через десинк не встал, а мимо десинка встал — мешает подделка SYN.</summary>
    public bool BlockedBySynDesync => Measured && TcpOk == 0 && AsideTcpOk == true;

    /// <summary>TCP не встал даже мимо десинка — провайдер закрыл адрес/порт по IP.</summary>
    public bool BlockedByIp => Measured && TcpOk == 0 && AsideTcpOk == false;

    /// <summary>TCP встал, а TLS-рукопожатие не прошло — нужен другой TCP-рецепт.</summary>
    public bool TlsBlocked => Measured && TcpOk > 0 && TlsOk == 0;
}

/// <summary>Факты из журнала самого клиента Discord (<c>renderer_js.log</c>).</summary>
public sealed record DiscordLogInsights
{
    public bool LogFound { get; init; }

    /// <summary>Сколько раз в хвосте журнала встретилось <c>update-failure</c>.</summary>
    public int UpdateFailures { get; init; }

    /// <summary>Последние попытки голосовых звонков.</summary>
    public IReadOnlyList<DiscordVoiceLearn.VoiceAttempt> RecentAttempts { get; init; } = [];

    /// <summary>Самый свежий голосовой сервер <c>ip:port</c> для живой UDP-пробы.</summary>
    public DiscordVoiceLearn.VoiceEndpoint? LatestEndpoint { get; init; }

    /// <summary>Последний реальный управляющий RTC-сервер (<c>wss://*.discord.media:порт</c>) из журнала Discord.</summary>
    public DiscordVoiceLearn.RtcEndpoint? LatestRtc { get; init; }

    /// <summary>Подсети /20 голосовых серверов из журнала, которых ещё нет в <c>discord-voice-net.txt</c>.</summary>
    public IReadOnlyList<string> MissingSubnets { get; init; } = [];

    public int ConnectedCount => RecentAttempts.Count(a => a.Outcome is "CONNECTED" or "RTC_CONNECTED");

    public int NoRouteCount => RecentAttempts.Count(a => a.Outcome == "NO_ROUTE");

    public int CloseErrorCount => RecentAttempts.Count(a => a.Outcome.StartsWith("закрыто (", StringComparison.Ordinal));
}

/// <summary>Сводный отчёт живого замера всех частей Discord.</summary>
public sealed record DiscordProbeReport
{
    public required IReadOnlyList<DiscordTargetResult> Targets { get; init; }

    public VoiceUdpResult? Udp { get; init; }

    public required DiscordLogInsights Log { get; init; }

    /// <summary>Чужие строки в файле <c>hosts</c>, затрагивающие домены Discord.</summary>
    public IReadOnlyList<string> ForeignHosts { get; init; } = [];

    public bool Desync { get; init; }

    public bool Aside { get; init; }

    public string? PresetName { get; init; }

    /// <summary>
    /// Есть ли вообще выход в интернет мимо десинка; <c>null</c> — не проверялось (узлы Discord и так отвечали),
    /// <c>false</c> — контрольные серверы (Яндекс, 1.1.1.1, 8.8.8.8) не ответили по TCP (обрыв сети).
    /// </summary>
    public bool? InternetReachable { get; init; }

    public int HealthyCount => Targets.Count(t => t.Healthy);

    public int MeasuredCount => Targets.Count(t => t.Measured);

    public int TunnelledCount => Targets.Count(t => t.Tunnelled);

    public int QuicOk => Targets.Where(t => t.Measured).Sum(t => t.QuicOk);

    public int QuicTries => Targets.Where(t => t.Measured).Sum(t => t.QuicTries);

    /// <summary>Краткая строка итогов для карточки «Десинка» и журнала.</summary>
    public string Totals
    {
        get
        {
            var parts = new List<string> { $"TCP/TLS {HealthyCount} из {MeasuredCount}" };
            if (TunnelledCount > 0)
                parts.Add($"через VPN {TunnelledCount}");
            if (QuicTries > 0)
                parts.Add($"QUIC {QuicOk} из {QuicTries}");
            if (Udp is not null)
                parts.Add(Udp.Responded ? $"UDP ок ({Udp.ElapsedMs} мс)" : Udp.RouteReachable ? "UDP порт закрыт" : "UDP молчит");
            if (InternetReachable == false)
                parts.Add("нет интернета");
            return string.Join(", ", parts);
        }
    }

    /// <summary>Подробные строки замера для журнала <c>discord-tune.log</c> и <c>nz discord</c>.</summary>
    public IReadOnlyList<string> Details
    {
        get
        {
            var lines = new List<string>();
            foreach (var t in Targets)
            {
                var status = t.Tunnelled
                    ? $"через VPN ({t.Address})"
                    : t.Address is null
                        ? "не разрешилось по DNS"
                        : $"({t.Address}) TCP {t.TcpOk}/{t.Tries}, TLS {t.TlsOk}/{t.Tries}"
                          + (t.BestTlsMs is { } ms ? $" ({ms} мс)" : string.Empty)
                          + (t.AsideTcpOk is { } asideOk ? $", мимо десинка TCP {(asideOk ? "ок" : "нет")}" : string.Empty)
                          + (t.QuicTries > 0 ? $", QUIC {t.QuicOk}/{t.QuicTries}" : string.Empty)
                          + (t.Detail.Length > 0 ? $" — {t.Detail}" : string.Empty);

                lines.Add($"{t.Label} ({t.Sni}:{t.Port}): {status}");
            }

            if (Udp is not null)
                lines.Add($"UDP звука ({Udp.Target}): {Udp.Detail}");
            else
                lines.Add("UDP звука: не проверялся (в журнале Discord нет недавнего звонка)");

            if (InternetReachable == false)
                lines.Add("Проверка интернета: контрольные узлы (Яндекс, 1.1.1.1, 8.8.8.8) не ответили по TCP — сеть недоступна");

            if (ForeignHosts.Count > 0)
                lines.Add("Чужие записи в hosts: " + string.Join(", ", ForeignHosts));

            if (Log.LogFound)
            {
                lines.Add($"Журнал Discord: попыток голоса {Log.RecentAttempts.Count} "
                    + $"(успешных {Log.ConnectedCount}, NO_ROUTE {Log.NoRouteCount}, обрывов {Log.CloseErrorCount}), "
                    + $"ошибок обновления {Log.UpdateFailures}");
                if (Log.MissingSubnets.Count > 0)
                    lines.Add("Новые подсети голоса из журнала: " + string.Join(", ", Log.MissingSubnets));
            }

            return lines;
        }
    }
}

/// <summary>
/// Живой замер всех частей Discord: обновления, сайт/API, шлюз, картинки/CDN (TCP + QUIC),
/// управляющий канал голоса (443 и 2083), UDP IP Discovery, журнал клиента и чужие записи <c>hosts</c>.
/// </summary>
public static class DiscordNodes
{
    public const int TcpTries = 2;
    public const int QuicTries = 3;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan QuicTimeout = TimeSpan.FromSeconds(3);

    public sealed record TargetSpec(
        DiscordPartKind Kind,
        string Label,
        string DnsHost,
        string Sni,
        int Port,
        bool MeasureQuic = false,
        string? FallbackDnsHost = null,
        bool FromLog = false);

    public static IReadOnlyList<TargetSpec> Specs { get; } =
    [
        new(DiscordPartKind.Updates, "Обновления", "updates.discord.com", "updates.discord.com", 443),
        new(DiscordPartKind.Main, "Сайт и API", "discord.com", "discord.com", 443),
        new(DiscordPartKind.Gateway, "Шлюз переписки", "gateway.discord.gg", "gateway.discord.gg", 443),
        new(DiscordPartKind.Cdn, "CDN (аватарки, ассеты)", "cdn.discordapp.com", "cdn.discordapp.com", 443, MeasureQuic: true),
        new(DiscordPartKind.Media, "Медиа и вложения", "media.discordapp.net", "media.discordapp.net", 443, MeasureQuic: true),
        new(DiscordPartKind.Images, "Прокси картинок", "images-ext-1.discordapp.net", "images-ext-1.discordapp.net", 443, MeasureQuic: true),
        new(DiscordPartKind.VoiceControl443, "Управление голосом (443)", DiscordVoiceProbe.ControlHost, DiscordVoiceProbe.ControlSni, 443),
        new(DiscordPartKind.VoiceControl2083, "Управление голосом (2083)", DiscordVoiceProbe.ControlHost, DiscordVoiceProbe.ControlSni, 2083),
    ];

    /// <summary>Зоны Discord, для которых ищем мешающие чужие строки в <c>hosts</c>.</summary>
    private static readonly string[] DiscordZones =
    [
        "discord.com",
        "discordapp.com",
        "discordapp.net",
        "discord.gg",
        "discord.media",
        "discordcdn.com",
        "discordstatus.com",
    ];

    /// <summary>Выполняет полный замер всех частей Discord.</summary>
    public static async Task<DiscordProbeReport> MeasureAsync(
        bool desync,
        bool aside,
        string? appData = null,
        string? root = null,
        string? hostsPath = null,
        string? presetName = null,
        CancellationToken cancellationToken = default)
    {
        var log = ReadLogInsights(appData, root);
        var foreignHosts = FindForeignDiscordHosts(hostsPath);

        // Если в журнале Discord есть реальный RTC-сервер последнего звонка (например, weu.discord.media:443
        // на Google Cloud), проверяем именно его вместо синтетического finland1234.discord.media на Cloudflare.
        var specs = BuildSpecs(log.LatestRtc);

        // Через физический адаптер, как VideoNodes: проба мимо обхода (порты пробы)
        // не должна уходить в TUN, иначе sing-box переоткроет её со своего порта.
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());

        var targetTasks = specs.Select(spec => MeasureTargetAsync(spec, aside, cancellationToken)).ToArray();
        Task<VoiceUdpResult>? udpTask = log.LatestEndpoint is { } ep
            ? DiscordVoiceProbe.ProbeUdpAsync(ep.Address, ep.Port, cancellationToken)
            : null;

        var targets = await Task.WhenAll(targetTasks).ConfigureAwait(false);
        var udp = udpTask is not null ? await udpTask.ConfigureAwait(false) : null;

        // Если ни одна цель мимо VPN не встала даже по TCP (или ни одно имя не разрешилось) и UDP молчит —
        // проверяем контрольные серверы, чтобы отличить обрыв интернета (13.12 01:03) от блокировки Discord.
        bool? internetReachable = null;
        var measured = targets.Where(t => t.Measured).ToList();
        bool allMeasuredDead = measured.Count > 0
            && measured.All(t => t.TcpOk == 0 && t.AsideTcpOk != true)
            && udp is not { Responded: true };
        bool allDnsDead = measured.Count == 0
            && targets.Any(t => !t.Tunnelled)
            && udp is not { Responded: true };

        if (allMeasuredDead || allDnsDead)
            internetReachable = await ProbeInternetAsync(cancellationToken).ConfigureAwait(false);

        return new DiscordProbeReport
        {
            Targets = targets,
            Udp = udp,
            Log = log,
            ForeignHosts = foreignHosts,
            Desync = desync,
            Aside = aside,
            PresetName = presetName,
            InternetReachable = internetReachable,
        };
    }

    /// <summary>
    /// Однократная проба TCP + браузерного TLS ClientHello на конкретный IP и порт.
    /// Используется и основным замером, и подбором рецептов через пробный <c>RecipeTrial</c>.
    /// </summary>
    public static async Task<(bool TcpOk, bool TlsOk, int TcpMs, int TlsMs, string Detail)> ProbeTcpTlsAsync(
        IPAddress address,
        int port,
        string sni,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        bool tcpOk = false;
        int tcpMs = 0;

        try
        {
            using var client = ProbePorts.Client(address.AddressFamily);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);

            await client.ConnectAsync(address, port, limit.Token).ConfigureAwait(false);
            tcpOk = true;
            tcpMs = Math.Max(1, (int)sw.ElapsedMilliseconds);

            var stream = client.GetStream();
            await stream.WriteAsync(BrowserHello.Build(sni), limit.Token).ConfigureAwait(false);

            var answer = await BrowserHello.ReadAnswerAsync(stream, sw, cancellationToken).ConfigureAwait(false);
            bool tlsOk = BlockCheck.Reached(answer);
            int tlsMs = Math.Max(1, (int)answer.Elapsed.TotalMilliseconds);

            return (true, tlsOk, tcpMs, tlsMs, answer.Detail);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (tcpOk, false, tcpMs, (int)sw.ElapsedMilliseconds, tcpOk ? "TLS таймаут" : "TCP таймаут");
        }
        catch (SocketException ex)
        {
            return (tcpOk, false, tcpMs, (int)sw.ElapsedMilliseconds, tcpOk ? $"TLS обрыв ({ex.SocketErrorCode})" : $"TCP отказ ({ex.SocketErrorCode})");
        }
        catch (IOException ex)
        {
            return (tcpOk, false, tcpMs, (int)sw.ElapsedMilliseconds, $"обрыв ({ex.GetBaseException().GetType().Name})");
        }
    }

    /// <summary>Выделяет из чужих строк <c>hosts</c> те, которые попадают в зоны Discord.</summary>
    public static IReadOnlyList<string> FilterForeignDiscordHosts(IEnumerable<string> foreignNames) =>
        foreignNames
            .Where(IsDiscordHost)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    internal static bool IsDiscordHost(string host)
    {
        var clean = host.Trim().TrimEnd('.');
        if (clean.Length == 0)
            return false;

        return DiscordZones.Any(zone =>
            clean.Equals(zone, StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<string> FindForeignDiscordHosts(string? hostsPath)
    {
        try
        {
            return FilterForeignDiscordHosts(HostsEditor.ForeignHostNames(hostsPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Подставляет реальный управляющий RTC-сервер из журнала Discord в соответствующий слот (443 или 2083);
    /// второй порт остаётся запасным через <c>discord.media</c>.
    /// </summary>
    internal static IReadOnlyList<TargetSpec> BuildSpecs(DiscordVoiceLearn.RtcEndpoint? latestRtc)
    {
        if (latestRtc is null)
            return Specs;

        bool on2083 = latestRtc.Port == 2083;
        return Specs.Select(spec =>
        {
            if (on2083 && spec.Kind == DiscordPartKind.VoiceControl2083)
            {
                return spec with
                {
                    DnsHost = latestRtc.Host,
                    Sni = latestRtc.Host,
                    Port = 2083,
                    FallbackDnsHost = DiscordVoiceProbe.ControlHost,
                    FromLog = true,
                };
            }

            if (!on2083 && spec.Kind == DiscordPartKind.VoiceControl443)
            {
                return spec with
                {
                    Label = $"Управление голосом ({latestRtc.Port})",
                    DnsHost = latestRtc.Host,
                    Sni = latestRtc.Host,
                    Port = latestRtc.Port,
                    FallbackDnsHost = DiscordVoiceProbe.ControlHost,
                    FromLog = true,
                };
            }

            return spec;
        }).ToList();
    }

    /// <summary>Читает хвост журналов Discord (обновления, последние звонки и новые подсети звука).</summary>
    public static DiscordLogInsights ReadLogInsights(string? appData = null, string? root = null)
    {
        var logs = DiscordVoiceLearn.LogPaths(appData).Where(File.Exists).ToList();
        if (logs.Count == 0)
            return new DiscordLogInsights { LogFound = false };

        var connLines = new StringBuilder();
        var recentLines = new Queue<string>(400);
        int updateFailures = 0;
        DiscordVoiceLearn.RtcEndpoint? latestRtc = null;

        foreach (var path in logs)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                const long tailBytes = 512 * 1024;
                if (stream.Length > tailBytes)
                    stream.Seek(-tailBytes, SeekOrigin.End);

                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is { } line)
                {
                    if (line.Contains("update-failure", StringComparison.OrdinalIgnoreCase))
                        updateFailures++;

                    bool isConn = line.Contains("Creating connection to ", StringComparison.Ordinal);
                    if (isConn)
                        connLines.AppendLine(line);

                    if (DiscordVoiceLearn.TryParseRtcServer(line) is { } rtc
                        && (latestRtc is null || string.CompareOrdinal(rtc.Time, latestRtc.Time) >= 0))
                    {
                        latestRtc = rtc;
                    }

                    if (DiscordVoiceLearn.IsRelevantVoiceLine(line))
                    {
                        if (recentLines.Count >= 400)
                            recentLines.Dequeue();
                        recentLines.Enqueue(line);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var listPath = string.IsNullOrEmpty(root)
            ? DiscordVoiceLearn.ListPath
            : Path.Combine(root, DiscordVoiceLearn.ListPath);

        string[] listLines = [];
        try
        {
            if (File.Exists(listPath))
                listLines = File.ReadAllLines(listPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var attempts = DiscordVoiceLearn.RecentAttempts(recentLines, listLines, max: 6);
        var addresses = DiscordVoiceLearn.Addresses(connLines.ToString());
        var missing = DiscordVoiceLearn.Missing(addresses, listLines);
        var latest = DiscordVoiceLearn.LatestEndpoint(appData);

        return new DiscordLogInsights
        {
            LogFound = true,
            UpdateFailures = updateFailures,
            RecentAttempts = attempts,
            LatestEndpoint = latest,
            LatestRtc = latestRtc,
            MissingSubnets = missing,
        };
    }

    private static async Task<DiscordTargetResult> MeasureTargetAsync(
        TargetSpec spec,
        bool aside,
        CancellationToken cancellationToken)
    {
        var dnsHost = spec.DnsHost;
        var sni = spec.Sni;
        bool fromLog = spec.FromLog;
        IPAddress? address = await ResolveIpv4Async(dnsHost, cancellationToken).ConfigureAwait(false);

        // Старый региональный хост из журнала мог уже исчезнуть из DNS — откатываемся на discord.media.
        if (address is null && !string.IsNullOrEmpty(spec.FallbackDnsHost))
        {
            dnsHost = spec.FallbackDnsHost;
            sni = DiscordVoiceProbe.ControlSni;
            fromLog = false;
            address = await ResolveIpv4Async(dnsHost, cancellationToken).ConfigureAwait(false);
        }

        if (address is null)
        {
            return new DiscordTargetResult
            {
                Kind = spec.Kind,
                Label = spec.Label,
                DnsHost = dnsHost,
                Sni = sni,
                Port = spec.Port,
                FromLog = fromLog,
                Detail = "имя не разрешилось по DNS",
            };
        }

        if (TunnelHealth.IsFakeIp(address))
        {
            return new DiscordTargetResult
            {
                Kind = spec.Kind,
                Label = spec.Label,
                DnsHost = dnsHost,
                Sni = sni,
                Port = spec.Port,
                Address = address.ToString(),
                Tunnelled = true,
                FromLog = fromLog,
                Detail = fromLog ? $"{sni} — идёт через VPN" : "идёт через VPN — десинк не участвует",
            };
        }

        int tcpOk = 0, tlsOk = 0;
        int? bestTcp = null, bestTls = null;
        string lastDetail = string.Empty;

        for (int i = 0; i < TcpTries; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var probe = await ProbeTcpTlsAsync(address, spec.Port, sni, ConnectTimeout, cancellationToken).ConfigureAwait(false);
            lastDetail = probe.Detail;

            if (probe.TcpOk)
            {
                tcpOk++;
                if (bestTcp is null || probe.TcpMs < bestTcp)
                    bestTcp = probe.TcpMs;
            }

            if (probe.TlsOk)
            {
                tlsOk++;
                if (bestTls is null || probe.TlsMs < bestTls)
                    bestTls = probe.TlsMs;
            }
        }

        // Если через десинк TCP не встал ни разу — проверяем один раз мимо десинка (порты пробы),
        // чтобы отличить глушение SYN секцией IP fallback (№52) от закрытия адреса провайдером.
        bool? asideTcpOk = null;
        if (tcpOk == 0 && aside)
        {
            asideTcpOk = await ProbeTcpConnectAsideAsync(address, spec.Port, cancellationToken).ConfigureAwait(false);
        }

        int quicOk = 0, quicTries = 0;
        if (spec.MeasureQuic)
        {
            for (int i = 0; i < QuicTries; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (await QuicProbe.AskAsync(address, sni, QuicTimeout, cancellationToken).ConfigureAwait(false) is not { } quic)
                    break;

                quicTries++;
                if (quic.Ok)
                    quicOk++;
            }
        }

        var coreDetail = tlsOk > 0
            ? $"отвечает ({bestTls} мс)"
            : asideTcpOk == true
                ? "TCP закрыт под десинком, мимо десинка открыт (мешает IP fallback)"
                : asideTcpOk == false
                    ? "TCP закрыт и мимо десинка (блок по адресу/порту)"
                    : lastDetail;

        return new DiscordTargetResult
        {
            Kind = spec.Kind,
            Label = spec.Label,
            DnsHost = dnsHost,
            Sni = sni,
            Port = spec.Port,
            Address = address.ToString(),
            Tries = TcpTries,
            TcpOk = tcpOk,
            TlsOk = tlsOk,
            BestTcpMs = bestTcp,
            BestTlsMs = bestTls,
            AsideTcpOk = asideTcpOk,
            QuicTries = quicTries,
            QuicOk = quicOk,
            FromLog = fromLog,
            Detail = fromLog ? $"{sni} — {coreDetail}" : coreDetail,
        };
    }

    private static async Task<IPAddress?> ResolveIpv4Async(string host, CancellationToken cancellationToken)
    {
        try
        {
            return (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return null;
        }
    }

    private static readonly IPAddress[] InternetCanaries =
    [
        IPAddress.Parse("77.88.55.242"), // Яндекс (не режется по IP в РФ)
        IPAddress.Parse("1.1.1.1"),
        IPAddress.Parse("8.8.8.8"),
    ];

    /// <summary>Быстрая проверка живого интернета мимо десинка и TUN (достаточно ответа 1 из 3 узлов).</summary>
    private static async Task<bool> ProbeInternetAsync(CancellationToken cancellationToken)
    {
        using var ports = ProbePorts.Use();
        using var stopOthers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        async Task<bool> TryOneAsync(IPAddress ip)
        {
            try
            {
                using var client = ProbePorts.Client(ip.AddressFamily);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopOthers.Token);
                limit.CancelAfter(TimeSpan.FromMilliseconds(2500));
                await client.ConnectAsync(ip, 443, limit.Token).ConfigureAwait(false);
                stopOthers.Cancel();
                return true;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }
        }

        var results = await Task.WhenAll(InternetCanaries.Select(TryOneAsync)).ConfigureAwait(false);
        return results.Any(ok => ok);
    }

    private static async Task<bool> ProbeTcpConnectAsideAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        using var ports = ProbePorts.Use();

        for (int i = 0; i < 2; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var client = ProbePorts.Client(address.AddressFamily);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(ConnectTimeout);

                await client.ConnectAsync(address, port, limit.Token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return false;
    }
}

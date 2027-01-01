using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Services;

namespace NetZapret.Proxy;

/// <summary>Часть Discord, проверяемая автонастройкой.</summary>
public enum DiscordPartKind
{
    Updates,
    UpdateDownload,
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

    /// <summary>
    /// TLS-рукопожатие (<c>ServerHello</c>) прошло, но реальная загрузка HTTPS-ответа замерла,
    /// оборвалась или была замедлена ТСПУ после 16 КБ (отчёт NZ-2DCFFF, 13.12; блок А, 28.12).
    /// </summary>
    public bool HttpStalled { get; init; }

    /// <summary>Поток не встал наглухо, но был замедлен ТСПУ после 16 КБ (ниже 24 КБ/с).</summary>
    public bool HttpThrottled { get; init; }

    /// <summary>Код ответа <c>5xx</c> без проверки на робота (сбой на стороне самого сервера, не блокировка).</summary>
    public int? ServerStatus { get; init; }

    /// <summary>Сервер сам ответил ошибкой <c>5xx</c> — десинк и VPN здесь не помогут.</summary>
    public bool ServerError => ServerStatus is >= 500 and < 600;

    /// <summary>
    /// Контрольная проба QUIC к тому же IP с <c>example.com</c> при молчащем QUIC:
    /// <c>true</c> — <c>example.com</c> ответил (режут QUIC по имени),
    /// <c>false</c> — <c>example.com</c> тоже молчит (закрыт UDP 443 или узел без QUIC),
    /// <c>null</c> — не проверялось.
    /// </summary>
    public bool? QuicBlockedByName { get; init; }

    /// <summary>Честный DoH-резолвер, который отдал рабочий IP при отказе системного DNS / блоке по IP.</summary>
    public string? WorkingDohResolver { get; init; }

    /// <summary>Рабочий IP от честного DoH (<see cref="WorkingDohResolver"/>).</summary>
    public string? WorkingDohAddress { get; init; }

    /// <summary>Сколько различных IPv4-адресов из DNS проверено для этого имени (1+, если имя разрешилось).</summary>
    public int PoolTotal { get; init; }

    /// <summary>Сколько адресов пула DNS ответили на TCP/TLS.</summary>
    public int PoolHealthy { get; init; }

    /// <summary>Адреса пула DNS, на которых TCP не встал даже мимо десинка (частичная блокировка по IP).</summary>
    public IReadOnlyList<string> PoolBlockedByIp { get; init; } = [];

    /// <summary>HTTP-путь, использованный для проверки потока (для повтора в пробном <c>RecipeTrial</c>).</summary>
    public string? HttpProbePath { get; init; }

    /// <summary>Заголовок <c>Range</c>, использованный для проверки потока (если задан).</summary>
    public string? HttpProbeRange { get; init; }

    public bool Measured => Address is not null && !Tunnelled && Tries > 0;

    /// <summary>Первый адрес ответил по TLS, но часть остальных адресов этого имени из DNS закрыта по IP.</summary>
    public bool PartialIpBlock => Measured && TlsOk > 0 && !HttpStalled && !ServerError && PoolBlockedByIp.Count > 0;

    /// <summary>Цель считается рабочей по TCP/TLS, если прошёл TLS, поток HTTPS не замер, нет 5xx и пул DNS не закрыт частично по IP.</summary>
    public bool Healthy => Measured && TlsOk > 0 && !HttpStalled && !ServerError && PoolBlockedByIp.Count == 0;

    /// <summary>TCP через десинк не встал, а мимо десинка встал — мешает подделка SYN.</summary>
    public bool BlockedBySynDesync => Measured && TcpOk == 0 && AsideTcpOk == true;

    /// <summary>TCP не встал даже мимо десинка (или часть пула DNS закрыта по IP).</summary>
    public bool BlockedByIp => Measured && !ServerError && ((TcpOk == 0 && AsideTcpOk == false) || PartialIpBlock);

    /// <summary>TCP встал, а TLS-рукопожатие или загрузка после TLS не прошли — нужен другой TCP-рецепт.</summary>
    public bool TlsBlocked => Measured && !ServerError && ((TcpOk > 0 && TlsOk == 0) || HttpStalled);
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

    /// <summary>Чужие строки Discord в <c>hosts</c> ведут на родные адреса Cloudflare 162.159.128–138.x (почерк hosts от Flowseal).</summary>
    public bool ForeignHostsFromFlowseal { get; init; }

    public bool Desync { get; init; }

    public bool Aside { get; init; }

    public string? PresetName { get; init; }

    /// <summary>
    /// Есть ли вообще выход в интернет мимо десинка; <c>null</c> — не проверялось (узлы Discord и так отвечали),
    /// <c>false</c> — контрольные серверы (Яндекс, ВК, Дзен) не ответили по TCP (обрыв сети) либо сработал captive portal.
    /// </summary>
    public bool? InternetReachable { get; init; }

    /// <summary>Страница входа или оплаты (captive portal), перехватившая контрольный запрос сети; <c>null</c> — не обнаружен.</summary>
    public string? CaptivePortalTarget { get; init; }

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
            if (CaptivePortalTarget is not null)
                parts.Add("captive portal");
            else if (InternetReachable == false)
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
                          + (t.WorkingDohResolver is not null ? $" (через {t.WorkingDohResolver}: {t.WorkingDohAddress})" : string.Empty)
                        : $"({t.Address}) TCP {t.TcpOk}/{t.Tries}, TLS {t.TlsOk}/{t.Tries}"
                          + (t.BestTlsMs is { } ms ? $" ({ms} мс)" : string.Empty)
                          + (t.ServerError ? $", ошибка сервера HTTP {t.ServerStatus}" : string.Empty)
                          + (t.HttpThrottled ? ", HTTP троттлинг" : t.HttpStalled ? ", HTTP заморозка" : string.Empty)
                          + (t.PartialIpBlock ? $", пул {t.PoolHealthy}/{t.PoolTotal} (закрыты: {string.Join(", ", t.PoolBlockedByIp)})" : string.Empty)
                          + (t.AsideTcpOk is { } asideOk ? $", мимо десинка TCP {(asideOk ? "ок" : "нет")}" : string.Empty)
                          + (t.QuicTries > 0
                              ? $", QUIC {t.QuicOk}/{t.QuicTries}"
                                + (t.QuicOk == 0 && t.QuicBlockedByName == true ? " (по имени)"
                                    : t.QuicOk == 0 && t.QuicBlockedByName == false ? " (UDP 443 молчит)" : string.Empty)
                              : string.Empty)
                          + (t.WorkingDohResolver is not null ? $", рабочий DNS {t.WorkingDohResolver} ({t.WorkingDohAddress})" : string.Empty)
                          + (t.Detail.Length > 0 ? $" — {t.Detail}" : string.Empty);

                lines.Add($"{t.Label} ({t.Sni}:{t.Port}): {status}");
            }

            if (Udp is not null)
                lines.Add($"UDP звука ({Udp.Target}): {Udp.Detail}");
            else
                lines.Add("UDP звука: не проверялся (в журнале Discord нет недавнего звонка)");

            if (CaptivePortalTarget is not null)
                lines.Add($"Проверка сети: перехват на страницу входа или оплаты (captive portal): {CaptivePortalTarget}");
            else if (InternetReachable == false)
                lines.Add("Проверка интернета: контрольные узлы (ya.ru, vk.com, dzen.ru) не ответили по TCP — сеть недоступна");

            if (ForeignHosts.Count > 0)
            {
                lines.Add("Чужие записи в hosts: " + string.Join(", ", ForeignHosts)
                    + (ForeignHostsFromFlowseal ? " (похоже на hosts от Flowseal)" : string.Empty));
            }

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
    public const int MaxPoolAddresses = 5;

    /// <summary>Путь манифеста обновлений Discord (~12,5 КБ) — проверяет и реальный ответ, и отсутствие заморозки после TLS.</summary>
    public const string UpdatesManifestPath = "/distributions/app/manifests/latest?channel=stable&platform=win&arch=x64";

    /// <summary>Хост раздачи файлов обновлений Discord (Google Edge Cache, указан внутри манифеста).</summary>
    public const string UpdateDownloadHost = "stable.dl2.discordapp.net";

    /// <summary>Диапазон байт для пробы скачивания файла обновления (48 КБ — перекрывает позднюю заморозку ТСПУ до 40 КБ).</summary>
    public const string UpdateDownloadRange = "bytes=0-49151";

    /// <summary>
    /// Путь официального ассета Discord (~890 КБ, ссылка со страницы <c>discord.com/login</c>) для проверки
    /// реальной загрузки 48 КБ на <c>cdn.discordapp.com</c> и <c>media.discordapp.net</c> (замер 28.12:
    /// оба отдают <c>206 Partial Content</c>, 49 152 Б за 141–184 мс). Ловит заморозку ТСПУ на 16–40 КБ
    /// и троттлинг после 16 КБ после успешного TLS-рукопожатия (отчёт NZ-185557, 20.12; блок А, 28.12).
    /// </summary>
    public const string CdnProbePath = "/assets/og_img_discord_home.png";

    /// <summary>Диапазон байт для пробы CDN и медиа (48 КБ — перекрывает позднюю заморозку до 40 КБ и троттлинг).</summary>
    public const string CdnProbeRange = "bytes=0-49151";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan QuicTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan HttpStallWindow = TimeSpan.FromSeconds(3);
    // 48 КБ перекрывает позднюю заморозку ТСПУ до 40 КБ и даёт достаточный хвост после 16 КБ для замера троттлинга.
    private const int HttpEnoughBodyBytes = 48 * 1024;
    private const int HttpMaxReadBytes = 64 * 1024;

    public sealed record TargetSpec(
        DiscordPartKind Kind,
        string Label,
        string DnsHost,
        string Sni,
        int Port,
        bool MeasureQuic = false,
        string? FallbackDnsHost = null,
        bool FromLog = false,
        string? HttpPath = null,
        string? HttpRange = null);

    public static IReadOnlyList<TargetSpec> Specs { get; } =
    [
        new(DiscordPartKind.Updates, "Обновления", "updates.discord.com", "updates.discord.com", 443, HttpPath: UpdatesManifestPath),
        new(DiscordPartKind.UpdateDownload, "Файлы обновлений", UpdateDownloadHost, UpdateDownloadHost, 443, HttpPath: "/"),
        new(DiscordPartKind.Main, "Сайт и API", "discord.com", "discord.com", 443, HttpPath: "/login"),
        new(DiscordPartKind.Gateway, "Шлюз переписки", "gateway.discord.gg", "gateway.discord.gg", 443),
        new(DiscordPartKind.Cdn, "CDN (аватарки, ассеты)", "cdn.discordapp.com", "cdn.discordapp.com", 443, MeasureQuic: true, HttpPath: CdnProbePath, HttpRange: CdnProbeRange),
        new(DiscordPartKind.Media, "Медиа и вложения", "media.discordapp.net", "media.discordapp.net", 443, MeasureQuic: true, HttpPath: CdnProbePath, HttpRange: CdnProbeRange),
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
        var (foreignHosts, foreignFromFlowseal) = FindForeignDiscordHosts(hostsPath);
        var ownPinnedHosts = FindOwnPinnedDiscordHosts(hostsPath);

        // Если в журнале Discord есть реальный RTC-сервер последнего звонка (например, weu.discord.media:443
        // на Google Cloud), проверяем именно его вместо синтетического finland1234.discord.media на Cloudflare —
        // но только если этот хост не прибит в нашем блоке hosts (иначе пин discord-voice на finland10000..14147
        // маскирует блокировку остальных регионов *.discord.media:443 — отчёт NZ-8EA4C6, 24.12).
        var specs = BuildSpecs(log.LatestRtc, ownPinnedHosts);

        // Через физический адаптер, как VideoNodes: проба мимо обхода (порты пробы)
        // не должна уходить в TUN, иначе sing-box переоткроет её со своего порта.
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());

        // Манифест обновлений отдаёт свежую ссылку на stable.dl2.discordapp.net — если успеет
        // прийти за 4 с, цель «Файлы обновлений» проверит 48 КБ реального файла (Range), иначе GET /.
        var manifestPathReady = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool effectiveAside = desync && aside;
        var quicNeutralCache = new ConcurrentDictionary<IPAddress, Task<bool?>>();

        var targetTasks = specs.Select(spec =>
            MeasureTargetAsync(spec, desync, effectiveAside, manifestPathReady, quicNeutralCache, cancellationToken)).ToArray();
        Task<VoiceUdpResult>? udpTask = log.LatestEndpoint is { } ep
            ? DiscordVoiceProbe.ProbeUdpAsync(ep.Address, ep.Port, cancellationToken)
            : null;

        var targets = (await Task.WhenAll(targetTasks).ConfigureAwait(false)).ToList();
        var udp = udpTask is not null ? await udpTask.ConfigureAwait(false) : null;

        // Если ни одна цель мимо VPN не встала даже по TCP (или ни одно имя не разрешилось) и UDP молчит —
        // опрашиваем свидетелей сети и captive portal (NetworkWitness), чтобы отличить перехват оплаты
        // или обрыв провайдера от блокировки Discord.
        bool? internetReachable = null;
        string? captivePortalTarget = null;
        var measured = targets.Where(t => t.Measured).ToList();
        bool allMeasuredDead = measured.Count > 0
            && measured.All(t => t.TcpOk == 0 && t.AsideTcpOk != true)
            && udp is not { Responded: true };
        bool allDnsDead = measured.Count == 0
            && targets.Any(t => !t.Tunnelled)
            && udp is not { Responded: true };

        if (allMeasuredDead || allDnsDead)
        {
            var witness = await NetworkWitness.CheckAsync(cancellationToken).ConfigureAwait(false);
            if (witness.CaptivePortal.Detected)
            {
                captivePortalTarget = witness.CaptivePortal.RedirectHost
                    ?? witness.CaptivePortal.Detail
                    ?? "страница входа или оплаты провайдера";
                internetReachable = false;
            }
            else
            {
                internetReachable = !witness.LooksLikeProviderOutage;
            }
        }

        // Если сеть жива, а часть целей не разрешилась системным DNS или закрыта по IP — сверяемся с
        // тремя независимыми честными DoH, чтобы подсказать рабочий резолвер вместо слепого совета VPN.
        if (internetReachable != false && captivePortalTarget is null)
        {
            var dohTargets = targets
                .Select((t, idx) => (Target: t, Index: idx))
                .Where(x => !x.Target.Tunnelled
                    && !x.Target.ServerError
                    && (x.Target.Address is null || (x.Target.BlockedByIp && !x.Target.PartialIpBlock)))
                .ToList();

            if (dohTargets.Count > 0)
            {
                var dohChecks = await Task.WhenAll(dohTargets.Select(async item =>
                {
                    var dead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (item.Target.Address is not null)
                        dead.Add(item.Target.Address);
                    foreach (var ip in item.Target.PoolBlockedByIp)
                        dead.Add(ip);

                    var alt = await BlockCheck.FindWorkingAlternativeAsync(item.Target.DnsHost, dead, cancellationToken).ConfigureAwait(false);
                    return (item.Index, Alt: alt);
                })).ConfigureAwait(false);

                foreach (var (idx, alt) in dohChecks)
                {
                    if (alt is not { } found)
                        continue;

                    var t = targets[idx];
                    var suffix = $"через {found.Provider} DNS отвечает {found.Address}";
                    targets[idx] = t with
                    {
                        WorkingDohResolver = found.Provider,
                        WorkingDohAddress = found.Address,
                        Detail = string.IsNullOrEmpty(t.Detail) ? suffix : $"{t.Detail}; {suffix}",
                    };
                }
            }
        }

        return new DiscordProbeReport
        {
            Targets = targets,
            Udp = udp,
            Log = log,
            ForeignHosts = foreignHosts,
            ForeignHostsFromFlowseal = foreignFromFlowseal,
            Desync = desync,
            Aside = aside,
            PresetName = presetName,
            InternetReachable = internetReachable,
            CaptivePortalTarget = captivePortalTarget,
        };
    }

    /// <summary>Подробный итог однократной пробы TCP + TLS с исходным <see cref="HelloAnswer"/> (для детекции дошедшей подделки).</summary>
    public sealed record TcpTlsProbeResult(
        bool TcpOk,
        bool TlsOk,
        int TcpMs,
        int TlsMs,
        HelloAnswer Answer,
        string Detail);

    /// <summary>Подробный итог пробы HTTPS GET с разделением троттлинга после 16 КБ и серверной ошибки <c>5xx</c>.</summary>
    public sealed record HttpsProbeResult(
        bool Ok,
        int Bytes,
        string? Body,
        string Detail,
        bool Throttled = false,
        int? ServerStatus = null)
    {
        public bool ServerError => ServerStatus is >= 500 and < 600;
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
        var r = await ProbeTcpTlsDetailedAsync(address, port, sni, timeout, cancellationToken).ConfigureAwait(false);
        return (r.TcpOk, r.TlsOk, r.TcpMs, r.TlsMs, r.Detail);
    }

    /// <summary>Вариант <see cref="ProbeTcpTlsAsync"/>, сохраняющий <see cref="HelloAnswer"/> для распознавания дошедшей подделки.</summary>
    public static async Task<TcpTlsProbeResult> ProbeTcpTlsDetailedAsync(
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

            var answer = await BrowserHello.ReadAnswerAsync(stream, sw, limit.Token).ConfigureAwait(false);
            bool tlsOk = BlockCheck.Reached(answer);
            int tlsMs = Math.Max(1, (int)answer.Elapsed.TotalMilliseconds);

            return new TcpTlsProbeResult(true, tlsOk, tcpMs, tlsMs, answer.Answer, answer.Detail);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new TcpTlsProbeResult(tcpOk, false, tcpMs, (int)sw.ElapsedMilliseconds, HelloAnswer.Silence, tcpOk ? "TLS таймаут" : "TCP таймаут");
        }
        catch (SocketException ex)
        {
            var ans = ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted
                ? HelloAnswer.Reset
                : HelloAnswer.NoRoute;
            return new TcpTlsProbeResult(tcpOk, false, tcpMs, (int)sw.ElapsedMilliseconds, ans, tcpOk ? $"TLS обрыв ({ex.SocketErrorCode})" : $"TCP отказ ({ex.SocketErrorCode})");
        }
        catch (IOException ex)
        {
            var ans = ex.InnerException is SocketException se && se.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted
                ? HelloAnswer.Reset
                : HelloAnswer.NoRoute;
            return new TcpTlsProbeResult(tcpOk, false, tcpMs, (int)sw.ElapsedMilliseconds, ans, $"обрыв ({ex.GetBaseException().GetType().Name})");
        }
    }

    /// <summary>
    /// Реальная проба HTTPS GET на конкретный IP и порт: ловит заморозку, троттлинг после 16 КБ
    /// или обрыв потока после TLS (на Ростелекоме в NZ-2DCFFF поток замирал на 5 476 Б при успешном ServerHello).
    /// </summary>
    public static async Task<(bool Ok, int Bytes, string? Body, string Detail)> ProbeHttpsAsync(
        IPAddress address,
        int port,
        string sni,
        string path,
        TimeSpan connectTimeout,
        CancellationToken cancellationToken,
        string? rangeHeader = null,
        int maxBytes = HttpMaxReadBytes,
        bool captureBody = false)
    {
        var r = await ProbeHttpsDetailedAsync(
            address, port, sni, path, connectTimeout, cancellationToken, rangeHeader, maxBytes, captureBody)
            .ConfigureAwait(false);
        return (r.Ok, r.Bytes, r.Body, r.Detail);
    }

    public static async Task<HttpsProbeResult> ProbeHttpsDetailedAsync(
        IPAddress address,
        int port,
        string sni,
        string path,
        TimeSpan connectTimeout,
        CancellationToken cancellationToken,
        string? rangeHeader = null,
        int maxBytes = HttpMaxReadBytes,
        bool captureBody = false)
    {
        try
        {
            using var client = ProbePorts.Client(address.AddressFamily);
            using (var connectLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectLimit.CancelAfter(connectTimeout);
                await client.ConnectAsync(address, port, connectLimit.Token).ConfigureAwait(false);
            }

            using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            using (var tlsLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                tlsLimit.CancelAfter(connectTimeout);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = sni,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, tlsLimit.Token).ConfigureAwait(false);
            }

            var reqBuilder = new StringBuilder(256);
            reqBuilder.Append("GET ").Append(path).Append(" HTTP/1.1\r\n");
            reqBuilder.Append("Host: ").Append(sni).Append("\r\n");
            reqBuilder.Append("User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64)\r\n");
            reqBuilder.Append("Accept: */*\r\n");
            reqBuilder.Append("Accept-Encoding: identity\r\n");
            if (!string.IsNullOrWhiteSpace(rangeHeader))
                reqBuilder.Append("Range: ").Append(rangeHeader).Append("\r\n");
            reqBuilder.Append("Connection: close\r\n\r\n");

            var reqBytes = Encoding.ASCII.GetBytes(reqBuilder.ToString());
            using (var writeLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                writeLimit.CancelAfter(HttpStallWindow);
                await ssl.WriteAsync(reqBytes, writeLimit.Token).ConfigureAwait(false);
            }

            return await ReadHttpResponseDetailedAsync(ssl, rangeHeader, maxBytes, captureBody, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new HttpsProbeResult(false, 0, null, "таймаут HTTPS");
        }
        catch (AuthenticationException ex)
        {
            return new HttpsProbeResult(false, 0, null, $"ошибка сертификата/TLS ({ex.Message})");
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return new HttpsProbeResult(false, 0, null, $"обрыв HTTPS ({ex.GetBaseException().GetType().Name})");
        }
    }

    internal static async Task<(bool Ok, int Bytes, string? Body, string Detail)> ReadHttpResponseAsync(
        Stream stream,
        string? rangeHeader,
        int maxBytes,
        bool captureBody,
        CancellationToken cancellationToken)
    {
        var r = await ReadHttpResponseDetailedAsync(stream, rangeHeader, maxBytes, captureBody, cancellationToken)
            .ConfigureAwait(false);
        return (r.Ok, r.Bytes, r.Body, r.Detail);
    }

    internal static async Task<HttpsProbeResult> ReadHttpResponseDetailedAsync(
        Stream stream,
        string? rangeHeader,
        int maxBytes,
        bool captureBody,
        CancellationToken cancellationToken)
    {
        const int HeaderCap = 16 * 1024;
        int total = 0;

        try
        {
            var sw = Stopwatch.StartNew();
            TimeSpan? at16Kb = null;
            int bytesAt16Kb = 0;
            int tailReads = 0;

            var buffer = new byte[8 * 1024];
            var headerAcc = new MemoryStream(2048);
            var bodyAcc = captureBody ? new MemoryStream(Math.Min(maxBytes, 16 * 1024)) : null;

            bool headersParsed = false;
            int interimSkipped = 0;
            int status = 0;
            int headerLen = 0;
            long? contentLength = null;
            bool chunked = false;
            bool hasCfChallenge = false;
            int bodyBytes = 0;
            var tail = new byte[5];
            int tailLen = 0;

            int enoughBodyBytes = !string.IsNullOrWhiteSpace(rangeHeader)
                ? Math.Min(maxBytes, TryParseRangeLength(rangeHeader) ?? maxBytes)
                : Math.Min(maxBytes, HttpEnoughBodyBytes);

            HttpsProbeResult FinishParsed()
            {
                // Ошибка 5xx на стороне самого сервера (кроме 503 с cf-mitigated: challenge) —
                // отделяем от блокировок, чтобы не гонять подбор рецептов против упавшего сервера.
                if (status is >= 500 and < 600 && !hasCfChallenge)
                    return new HttpsProbeResult(false, total, null, $"ошибка сервера (HTTP {status})", ServerStatus: status);

                if (at16Kb is { } t16)
                {
                    var (throttled, kbps) = BlockCheck.EvaluateTailThrottle(total, bytesAt16Kb, sw.Elapsed - t16, tailReads);
                    if (throttled)
                    {
                        var rate = kbps is { } k ? $"~{k:0.#} КБ/с, " : string.Empty;
                        return new HttpsProbeResult(false, total, null, $"троттлинг после 16 КБ ({rate}{total} Б)", Throttled: true);
                    }
                }

                var text = DecodeCapturedBody(bodyAcc, chunked);
                return new HttpsProbeResult(true, total, text, $"HTTP {status}, {total} Б");
            }

            while (bodyBytes < maxBytes)
            {
                using var readLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readLimit.CancelAfter(HttpStallWindow);

                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, readLimit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return new HttpsProbeResult(false, total, null, $"поток замер на {total} Б после TLS");
                }

                if (read == 0)
                    break;

                total += read;

                if (at16Kb is null)
                {
                    if (total >= BlockCheck.ThrottleThresholdBytes)
                    {
                        at16Kb = sw.Elapsed;
                        bytesAt16Kb = total;
                    }
                }
                else
                {
                    tailReads++;
                    var tailElapsed = sw.Elapsed - at16Kb.Value;
                    if (tailElapsed >= BlockCheck.ThrottleEarlyStopTime)
                    {
                        var (slow, kbps) = BlockCheck.EvaluateTailThrottle(total, bytesAt16Kb, tailElapsed, tailReads);
                        if (slow)
                        {
                            var rate = kbps is { } k ? $"~{k:0.#} КБ/с, " : string.Empty;
                            return new HttpsProbeResult(false, total, null, $"троттлинг после 16 КБ ({rate}{total} Б)", Throttled: true);
                        }
                    }
                }

                if (!headersParsed)
                {
                    int toHeader = (int)Math.Min(read, HeaderCap - headerAcc.Length);
                    if (toHeader > 0)
                    {
                        headerAcc.Position = headerAcc.Length;
                        headerAcc.Write(buffer, 0, toHeader);
                    }

                    while (true)
                    {
                        var raw = headerAcc.GetBuffer();
                        int rawLen = (int)headerAcc.Length;
                        int endIdx = FindHeaderEnd(raw.AsSpan(0, rawLen));
                        if (endIdx < 0)
                        {
                            if (rawLen >= HeaderCap)
                                return new HttpsProbeResult(false, total, null, "некорректные заголовки HTTP после TLS");
                            break;
                        }

                        ParseHttpHeaders(raw.AsSpan(0, endIdx), out status, out contentLength, out chunked, out hasCfChallenge);

                        // Пропускаем промежуточные ответы 1xx (например 103 Early Hints / 100 Continue от Cloudflare),
                        // кроме 101 Switching Protocols (после него поток переходит в другой протокол).
                        if (status is >= 100 and < 200 and not 101 && interimSkipped < 4)
                        {
                            interimSkipped++;
                            int rem = rawLen - endIdx;
                            if (rem > 0)
                                Buffer.BlockCopy(raw, endIdx, raw, 0, rem);
                            headerAcc.SetLength(rem);
                            headerAcc.Position = headerAcc.Length;
                            status = 0;
                            contentLength = null;
                            chunked = false;
                            hasCfChallenge = false;

                            // Если текущий read переполнил 16 КБ headerAcc, добираем остаток buffer[toHeader..read]
                            // в освободившееся место, иначе следующий ReadAsync затрёт начало финальных заголовков/тела.
                            if (toHeader < read)
                            {
                                int more = (int)Math.Min(read - toHeader, HeaderCap - headerAcc.Length);
                                if (more > 0)
                                {
                                    headerAcc.Write(buffer, toHeader, more);
                                    toHeader += more;
                                }
                            }

                            continue;
                        }

                        headersParsed = true;
                        headerLen = endIdx;

                        int bodyInAcc = rawLen - headerLen;
                        if (bodyInAcc > 0)
                        {
                            bodyBytes += bodyInAcc;
                            UpdateTail(raw.AsSpan(headerLen, bodyInAcc), tail, ref tailLen);
                            if (bodyAcc is not null)
                            {
                                int keep = Math.Min(bodyInAcc, maxBytes - (int)bodyAcc.Length);
                                if (keep > 0)
                                    bodyAcc.Write(raw, headerLen, keep);
                            }
                        }

                        // Если заголовок закончился в текущем буфере, но часть буфера не влезла в 16 КБ headerAcc,
                        // остаток buffer[toHeader..read] относится к телу и не должен теряться.
                        int leftover = read - toHeader;
                        if (leftover > 0)
                        {
                            bodyBytes += leftover;
                            UpdateTail(buffer.AsSpan(toHeader, leftover), tail, ref tailLen);
                            if (bodyAcc is not null && bodyAcc.Length < maxBytes)
                            {
                                int keep = Math.Min(leftover, maxBytes - (int)bodyAcc.Length);
                                if (keep > 0)
                                    bodyAcc.Write(buffer, toHeader, keep);
                            }
                        }
                        break;
                    }
                }
                else
                {
                    bodyBytes += read;
                    UpdateTail(buffer.AsSpan(0, read), tail, ref tailLen);
                    if (bodyAcc is not null && bodyAcc.Length < maxBytes)
                    {
                        int keep = Math.Min(read, maxBytes - (int)bodyAcc.Length);
                        if (keep > 0)
                            bodyAcc.Write(buffer, 0, keep);
                    }
                }

                if (headersParsed && IsHttpResponseComplete(status, contentLength, chunked, bodyBytes, tail, tailLen, enoughBodyBytes))
                    return FinishParsed();
            }

            if (headersParsed && status is >= 200 and < 600)
            {
                bool completeOnEof = contentLength is null || bodyBytes >= contentLength.Value || bodyBytes >= enoughBodyBytes;
                if (completeOnEof)
                    return FinishParsed();

                return new HttpsProbeResult(false, total, null, $"обрыв после TLS на {bodyBytes} из {contentLength} Б");
            }

            return new HttpsProbeResult(false, total, null, total == 0 ? "пустой ответ после TLS" : $"обрыв после TLS ({total} Б)");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new HttpsProbeResult(false, total, null, total > 0 ? $"поток замер на {total} Б после TLS" : "таймаут HTTPS");
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return new HttpsProbeResult(false, total, null, total > 0 ? $"обрыв после TLS на {total} Б" : $"обрыв HTTPS ({ex.GetBaseException().GetType().Name})");
        }
    }

    private static string? DecodeCapturedBody(MemoryStream? bodyAcc, bool chunked)
    {
        if (bodyAcc is null)
            return null;

        var raw = bodyAcc.ToArray();
        if (chunked && PageAssets.Unchunk(raw) is { } unchunked)
            raw = unchunked;

        return Encoding.UTF8.GetString(raw);
    }

    /// <summary>Извлекает путь файла обновлений на <c>stable.dl2.discordapp.net</c> из JSON-манифеста.</summary>
    internal static string? TryExtractManifestDownloadPath(string? manifestBody)
    {
        if (string.IsNullOrWhiteSpace(manifestBody))
            return null;

        const string prefix = "https://" + UpdateDownloadHost + "/";
        int idx = manifestBody.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return null;

        int pathStart = idx + prefix.Length - 1; // включая ведущий '/'
        int end = manifestBody.IndexOfAny(['"', '\'', '\\', ' ', '\r', '\n'], pathStart);
        if (end <= pathStart)
            return null;

        var path = manifestBody[pathStart..end];
        return path.Length > 1 && path.Length <= 512 ? path : null;
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i + 4;
        }

        return -1;
    }

    private static void ParseHttpHeaders(ReadOnlySpan<byte> headerBytes, out int status, out long? contentLength, out bool chunked, out bool hasCfChallenge)
    {
        status = 0;
        contentLength = null;
        chunked = false;
        hasCfChallenge = false;

        var text = Encoding.ASCII.GetString(headerBytes);
        var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
            return;

        var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            int.TryParse(parts[1], out status);

        for (int i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            int colon = line.IndexOf(':');
            if (colon <= 0)
                continue;

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();

            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && long.TryParse(value, out long cl) && cl >= 0)
                contentLength = cl;
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                     && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                chunked = true;
            else if (name.Equals("cf-mitigated", StringComparison.OrdinalIgnoreCase)
                     && value.Contains("challenge", StringComparison.OrdinalIgnoreCase))
                hasCfChallenge = true;
        }

        // По RFC 9112 §6.3 при Transfer-Encoding: chunked заголовок Content-Length игнорируется.
        if (chunked)
            contentLength = null;
    }

    private static void UpdateTail(ReadOnlySpan<byte> chunk, byte[] tail, ref int tailLen)
    {
        if (chunk.Length >= tail.Length)
        {
            chunk[^tail.Length..].CopyTo(tail);
            tailLen = tail.Length;
            return;
        }

        int keepOld = Math.Min(tailLen, tail.Length - chunk.Length);
        if (keepOld > 0)
            Buffer.BlockCopy(tail, tailLen - keepOld, tail, 0, keepOld);
        chunk.CopyTo(tail.AsSpan(keepOld));
        tailLen = keepOld + chunk.Length;
    }

    /// <summary>Вычисляет запрошенный размер в байтах из заголовка вида <c>bytes=0-36863</c>.</summary>
    internal static int? TryParseRangeLength(string? rangeHeader)
    {
        if (string.IsNullOrWhiteSpace(rangeHeader))
            return null;

        var trimmed = rangeHeader.Trim();
        if (!trimmed.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return null;

        var span = trimmed["bytes=".Length..].Trim();
        int dash = span.IndexOf('-');
        if (dash <= 0 || dash >= span.Length - 1)
            return null;

        if (!long.TryParse(span[..dash], out long from) || !long.TryParse(span[(dash + 1)..], out long to)
            || from < 0 || to < from)
        {
            return null;
        }

        long len = to - from + 1;
        return len is > 0 and <= int.MaxValue ? (int)len : null;
    }

    internal static bool IsHttpResponseComplete(
        int status,
        long? contentLength,
        bool chunked,
        int bodyBytes,
        byte[] tail,
        int tailLen,
        int enoughBodyBytes = HttpEnoughBodyBytes)
    {
        if (status is < 200 or >= 600)
            return false;

        if (status is 204 or 304)
            return true;

        if (contentLength is { } len && bodyBytes >= len)
            return true;

        if (bodyBytes >= enoughBodyBytes)
            return true;

        if (chunked && tailLen == 5
            && tail[0] == '0' && tail[1] == '\r' && tail[2] == '\n' && tail[3] == '\r' && tail[4] == '\n')
            return true;

        return false;
    }

    /// <summary>Выделяет из чужих строк <c>hosts</c> те, которые попадают в зоны Discord.</summary>
    public static IReadOnlyList<string> FilterForeignDiscordHosts(IEnumerable<string> foreignNames) =>
        foreignNames
            .Where(IsDiscordHost)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static bool IsDiscordHost(string host)
    {
        var clean = host.Trim().TrimEnd('.');
        if (clean.Length == 0)
            return false;

        return DiscordZones.Any(zone =>
            clean.Equals(zone, StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsDiscordCloudflareIp(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || !IPAddress.TryParse(address, out var ip)
            || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var b = ip.GetAddressBytes();
        return b[0] == 162 && b[1] == 159 && b[2] >= 128;
    }

    private static (IReadOnlyList<string> Names, bool FromFlowseal) FindForeignDiscordHosts(string? hostsPath)
    {
        try
        {
            var entries = HostsEditor.ForeignHostEntries(hostsPath);
            var discordEntries = entries.Where(e => IsDiscordHost(e.Name)).ToList();
            var names = FilterForeignDiscordHosts(discordEntries.Select(e => e.Name));
            var fromFlowseal = HostsEditor.LooksLikeFlowsealDiscordHosts(discordEntries);
            return (names, fromFlowseal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], false);
        }
    }

    private static HashSet<string> FindOwnPinnedDiscordHosts(string? hostsPath)
    {
        try
        {
            return HostsEditor.Pins(hostsPath).Keys
                .Where(IsDiscordHost)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Подставляет реальный управляющий RTC-сервер из журнала Discord в слот его класса портов:
    /// порт 443 — в <see cref="DiscordPartKind.VoiceControl443"/>, любой нестандартный порт
    /// (2083, 2053, 2087, 2096, 8443 и т. д.) — в <see cref="DiscordPartKind.VoiceControl2083"/>.
    /// Второй слот остаётся на <c>discord.media</c>, поэтому порт 443 никогда не выпадает из
    /// проверки, даже если последний звонок шёл на порт 2053 или 2087 (обсуждение #119, 27.12).
    /// Если реальный хост уже прибит в нашем блоке <c>hosts</c> (например, пином сервиса
    /// <c>discord-voice</c> для <c>finland10000..14147</c>), оставляем неприбитый
    /// <c>discord.media</c>, чтобы честно проверить остальные регионы голоса
    /// (отчёт NZ-8EA4C6, 24.12).
    /// </summary>
    internal static IReadOnlyList<TargetSpec> BuildSpecs(
        DiscordVoiceLearn.RtcEndpoint? latestRtc,
        IReadOnlySet<string>? ownPinnedHosts = null)
    {
        if (latestRtc is null)
            return Specs;

        if (ownPinnedHosts is not null && ownPinnedHosts.Contains(latestRtc.Host))
            return Specs;

        bool on443 = latestRtc.Port == 443;
        return Specs.Select(spec =>
        {
            if (on443 && spec.Kind == DiscordPartKind.VoiceControl443)
            {
                return spec with
                {
                    DnsHost = latestRtc.Host,
                    Sni = latestRtc.Host,
                    Port = 443,
                    FallbackDnsHost = DiscordVoiceProbe.ControlHost,
                    FromLog = true,
                };
            }

            if (!on443 && spec.Kind == DiscordPartKind.VoiceControl2083)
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
        DiscordVoiceLearn.VoiceEndpoint? latest = null;

        foreach (var path in logs)
        {
            try
            {
                // Читаем журнал построчно целиком (как DiscordVoiceLearn.Report): на 7-мегабайтном
                // renderer_js.log обрезка по хвосту 512 КБ теряла звонки 6-часовой давности (NZ-2DCFFF, 13.12).
                // Ошибки update-failure считаем только в последних 512 КБ, чтобы не тащить старые сбои.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                const long updateTailBytes = 512 * 1024;
                long updateCutoff = Math.Max(0, stream.Length - updateTailBytes);

                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is { } line)
                {
                    if (stream.Position >= updateCutoff && line.Contains("update-failure", StringComparison.OrdinalIgnoreCase))
                        updateFailures++;

                    bool isConn = line.Contains("Creating connection to ", StringComparison.Ordinal);
                    if (isConn)
                    {
                        connLines.AppendLine(line);
                        if (DiscordVoiceLearn.TryParseVoiceEndpoint(line) is { } ep
                            && (latest is null || string.CompareOrdinal(ep.Time, latest.Time) >= 0))
                        {
                            latest = ep;
                        }
                    }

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
            ? (DiscordVoiceLearn.ListPath.StartsWith("config/", StringComparison.OrdinalIgnoreCase)
                ? AppPaths.ConfigPath(DiscordVoiceLearn.ListPath["config/".Length..].Split('/'))
                : DiscordVoiceLearn.ListPath)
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
        bool desync,
        bool effectiveAside,
        TaskCompletionSource<string?> manifestPathReady,
        ConcurrentDictionary<IPAddress, Task<bool?>> quicNeutralCache,
        CancellationToken cancellationToken)
    {
        var dnsHost = spec.DnsHost;
        var sni = spec.Sni;
        bool fromLog = spec.FromLog;
        var addresses = await ResolveIpv4AllAsync(dnsHost, cancellationToken).ConfigureAwait(false);

        // Старый региональный хост из журнала мог уже исчезнуть из DNS — откатываемся на discord.media.
        if (addresses.Count == 0 && !string.IsNullOrEmpty(spec.FallbackDnsHost))
        {
            dnsHost = spec.FallbackDnsHost;
            sni = DiscordVoiceProbe.ControlSni;
            fromLog = false;
            addresses = await ResolveIpv4AllAsync(dnsHost, cancellationToken).ConfigureAwait(false);
        }

        if (addresses.Count == 0)
        {
            if (spec.Kind == DiscordPartKind.Updates)
                manifestPathReady.TrySetResult(null);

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

        var fakeIp = addresses.FirstOrDefault(a => TunnelHealth.IsFakeIp(a));
        if (fakeIp is not null)
        {
            if (spec.Kind == DiscordPartKind.Updates)
                manifestPathReady.TrySetResult(null);

            return new DiscordTargetResult
            {
                Kind = spec.Kind,
                Label = spec.Label,
                DnsHost = dnsHost,
                Sni = sni,
                Port = spec.Port,
                Address = fakeIp.ToString(),
                Tunnelled = true,
                FromLog = fromLog,
                Detail = fromLog ? $"{sni} — идёт через VPN" : "идёт через VPN — десинк не участвует",
            };
        }

        var primary = addresses[0];
        int tcpOk = 0, tlsOk = 0;
        int? bestTcp = null, bestTls = null;
        string lastDetail = string.Empty;
        string? lastTlsFailDetail = null;

        for (int i = 0; i < TcpTries; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var probe = await ProbeTcpTlsAsync(primary, spec.Port, sni, ConnectTimeout, cancellationToken).ConfigureAwait(false);
            lastDetail = probe.Detail;

            if (probe.TcpOk)
            {
                tcpOk++;
                if (bestTcp is null || probe.TcpMs < bestTcp)
                    bestTcp = probe.TcpMs;

                if (!probe.TlsOk)
                    lastTlsFailDetail = probe.Detail;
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
        // Когда winws2 не запущен (desync == false), проба мимо десинка бессмысленна (NZ-2DCFFF, 22:16:34).
        bool? asideTcpOk = null;
        if (tcpOk == 0 && effectiveAside)
        {
            asideTcpOk = await ProbeTcpConnectAsideAsync(primary, spec.Port, cancellationToken).ConfigureAwait(false);
        }

        // 1. Проверка HTTPS-ответа после TLS: ловит заморозку потока на 5–40 КБ, троттлинг после 16 КБ
        //    и серверные ошибки 5xx (NZ-2DCFFF, 13.12; NZ-185557, 20.12; блок А, 28.12).
        bool httpStalled = false;
        bool httpThrottled = false;
        int? serverStatus = null;
        string? httpDetail = null;
        string? usedHttpPath = spec.HttpPath;
        string? usedHttpRange = spec.HttpRange;

        if (tlsOk > 0 && !string.IsNullOrEmpty(spec.HttpPath))
        {
            if (spec.Kind == DiscordPartKind.UpdateDownload)
            {
                // Ждём до 4 с живой путь к файлу обновлений из манифеста updates.discord.com
                // (2 с часто не хватало, пока Updates выполнял 2×TCP+TLS и читал манифест).
                string? livePath = null;
                try
                {
                    using var waitLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    waitLimit.CancelAfter(TimeSpan.FromSeconds(4));
                    livePath = await manifestPathReady.Task.WaitAsync(waitLimit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                }

                if (!string.IsNullOrEmpty(livePath))
                {
                    usedHttpPath = livePath;
                    usedHttpRange = UpdateDownloadRange;
                }
            }

            bool wantManifestBody = spec.Kind == DiscordPartKind.Updates;
            bool httpOk = false;
            string? capturedBody = null;
            HttpsProbeResult? lastHttps = null;

            try
            {
                for (int attempt = 0; attempt < 2 && !httpOk; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var res = await ProbeHttpsDetailedAsync(
                        primary,
                        spec.Port,
                        sni,
                        usedHttpPath!,
                        ConnectTimeout,
                        cancellationToken,
                        rangeHeader: usedHttpRange,
                        captureBody: wantManifestBody).ConfigureAwait(false);

                    lastHttps = res;
                    httpOk = res.Ok;
                    httpDetail = res.Detail;
                    if (res.Ok)
                        capturedBody = res.Body;
                    else if (res.ServerError)
                        break;
                }
            }
            finally
            {
                // Гарантируем завершение ожидания UpdateDownload даже при отмене или ошибке.
                if (wantManifestBody)
                    manifestPathReady.TrySetResult(TryExtractManifestDownloadPath(capturedBody));
            }

            if (!httpOk)
            {
                if (lastHttps is { ServerError: true })
                {
                    serverStatus = lastHttps.ServerStatus;
                }
                else
                {
                    httpStalled = true;
                    httpThrottled = lastHttps?.Throttled == true;
                }
            }
        }
        else if (spec.Kind == DiscordPartKind.Updates)
        {
            manifestPathReady.TrySetResult(null);
        }

        // 2. Проверка остальных IP пула DNS (до 5 адресов): на Ростелекоме у cdn.discordapp.com
        //    часть адресов закрыта по IP (162.159.130.233), а часть открыта (162.159.133.233) —
        //    проба одного случайного адреса зависела от рулетки DNS (отчёт NZ-2DCFFF, 13.12).
        int poolTotal = addresses.Count;
        int poolHealthy = tlsOk > 0 && !httpStalled && serverStatus is null ? 1 : 0;
        var poolBlockedByIp = new List<string>();

        if (tlsOk > 0 && !httpStalled && serverStatus is null && addresses.Count > 1 && !fromLog)
        {
            var extraResults = await Task.WhenAll(addresses.Skip(1).Select(async extraIp =>
            {
                var first = await ProbeTcpTlsAsync(extraIp, spec.Port, sni, ConnectTimeout, cancellationToken).ConfigureAwait(false);
                if (first.TlsOk)
                    return (Ip: extraIp, Healthy: true, BlockedByIp: false);

                if (first.TcpOk)
                    return (Ip: extraIp, Healthy: false, BlockedByIp: false);

                // Второй раз, чтобы не принять разовую потерю пакета за блок по IP.
                var second = await ProbeTcpTlsAsync(extraIp, spec.Port, sni, ConnectTimeout, cancellationToken).ConfigureAwait(false);
                if (second.TlsOk)
                    return (Ip: extraIp, Healthy: true, BlockedByIp: false);
                if (second.TcpOk)
                    return (Ip: extraIp, Healthy: false, BlockedByIp: false);

                if (effectiveAside)
                {
                    bool asideOk = await ProbeTcpConnectAsideAsync(extraIp, spec.Port, cancellationToken).ConfigureAwait(false);
                    return (Ip: extraIp, Healthy: false, BlockedByIp: !asideOk);
                }

                return (Ip: extraIp, Healthy: false, BlockedByIp: !desync);
            })).ConfigureAwait(false);

            foreach (var r in extraResults)
            {
                if (r.Healthy)
                    poolHealthy++;
                else if (r.BlockedByIp)
                    poolBlockedByIp.Add(r.Ip.ToString());
            }
        }

        int quicOk = 0, quicTries = 0;
        bool? quicBlockedByName = null;
        if (spec.MeasureQuic)
        {
            for (int i = 0; i < QuicTries; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (await QuicProbe.AskAsync(primary, sni, QuicTimeout, cancellationToken).ConfigureAwait(false) is not { } quic)
                    break;

                quicTries++;
                if (quic.Ok)
                    quicOk++;
            }

            if (quicTries > 0 && quicOk == 0)
                quicBlockedByName = await ProbeQuicNeutralAsync(primary, quicNeutralCache, QuicTimeout, cancellationToken).ConfigureAwait(false);
        }

        string coreDetail;
        if (serverStatus is { } s5xx)
        {
            coreDetail = $"TLS ок ({bestTls} мс), но сервер вернул ошибку HTTP {s5xx}";
        }
        else if (httpStalled)
        {
            coreDetail = $"TLS ок ({bestTls} мс), но {httpDetail ?? "поток замер после TLS"}";
        }
        else if (poolBlockedByIp.Count > 0)
        {
            var sample = string.Join(", ", poolBlockedByIp.Take(2))
                + (poolBlockedByIp.Count > 2 ? $" и ещё {poolBlockedByIp.Count - 2}" : string.Empty);
            coreDetail = $"часть адресов закрыта по IP (ответили {poolHealthy} из {poolTotal}, закрыт {sample})";
        }
        else if (tlsOk > 0)
        {
            coreDetail = $"отвечает ({bestTls} мс)";
        }
        else if (desync && asideTcpOk == true)
        {
            coreDetail = "TCP закрыт под десинком, мимо десинка открыт (мешает IP fallback)";
        }
        else if (asideTcpOk == false)
        {
            coreDetail = "TCP закрыт и мимо десинка (блок по адресу/порту)";
        }
        else
        {
            coreDetail = PickTcpTlsFailureDetail(lastTlsFailDetail, lastDetail, tcpOk);
        }

        return new DiscordTargetResult
        {
            Kind = spec.Kind,
            Label = spec.Label,
            DnsHost = dnsHost,
            Sni = sni,
            Port = spec.Port,
            Address = primary.ToString(),
            Tries = TcpTries,
            TcpOk = tcpOk,
            TlsOk = tlsOk,
            BestTcpMs = bestTcp,
            BestTlsMs = bestTls,
            AsideTcpOk = asideTcpOk,
            QuicTries = quicTries,
            QuicOk = quicOk,
            QuicBlockedByName = quicBlockedByName,
            FromLog = fromLog,
            HttpStalled = httpStalled,
            HttpThrottled = httpThrottled,
            ServerStatus = serverStatus,
            PoolTotal = poolTotal,
            PoolHealthy = poolHealthy,
            PoolBlockedByIp = poolBlockedByIp,
            HttpProbePath = usedHttpPath,
            HttpProbeRange = usedHttpRange,
            Detail = fromLog ? $"{sni} — {coreDetail}" : coreDetail,
        };
    }

    /// <summary>
    /// Контрольная проба QUIC к тому же IP с <c>example.com</c> (кэшируется по IP):
    /// <c>true</c> — UDP 443 отвечает на чужое имя (режут QUIC по SNI),
    /// <c>false</c> — молчит и на чужое имя (закрыт UDP 443 или узел без QUIC).
    /// </summary>
    internal static Task<bool?> ProbeQuicNeutralAsync(
        IPAddress ip,
        ConcurrentDictionary<IPAddress, Task<bool?>> cache,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        cache.GetOrAdd(ip, static (addr, state) => AskNeutralAsync(addr, state.timeout, state.ct), (timeout, ct: cancellationToken));

    private static async Task<bool?> AskNeutralAsync(IPAddress ip, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var answer = await QuicProbe.AskAsync(ip, BlockCheck.NameProbeNeutral, timeout, cancellationToken).ConfigureAwait(false);
        return answer is null ? null : answer.Ok;
    }

    private static async Task<IReadOnlyList<IPAddress>> ResolveIpv4AllAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            return (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false))
                .Distinct()
                .Take(MaxPoolAddresses)
                .ToList();
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return [];
        }
    }

    private static readonly IPAddress[] InternetCanaries =
    [
        IPAddress.Parse("77.88.55.242"), // Яндекс (не режется по IP в РФ)
        IPAddress.Parse("1.1.1.1"),
        IPAddress.Parse("8.8.8.8"),
    ];

    /// <summary>Быстрая проверка живого интернета мимо десинка и TUN (достаточно ответа 1 из 3 узлов).</summary>
    internal static async Task<bool> ProbeInternetAsync(CancellationToken cancellationToken)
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

    internal static async Task<bool> ProbeTcpConnectAsideAsync(IPAddress address, int port, CancellationToken cancellationToken)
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

    /// <summary>
    /// Выбирает точную причину сбоя серии TCP/TLS-проб: если хотя бы одна попытка
    /// соединилась по TCP и сорвалась на TLS, последующий «TCP таймаут» не затирает
    /// причину сбоя TLS (иначе в таблице выходит «TCP 1/2, TLS 0/2» рядом с «TCP таймаут», 21.12).
    /// </summary>
    internal static string PickTcpTlsFailureDetail(string? lastTlsFailDetail, string lastDetail, int tcpOk)
    {
        if (tcpOk > 0 && !string.IsNullOrWhiteSpace(lastTlsFailDetail))
        {
            return string.Equals(lastTlsFailDetail, "ответа нет", StringComparison.Ordinal)
                ? "TLS: ответа нет"
                : lastTlsFailDetail;
        }

        return lastDetail;
    }
}

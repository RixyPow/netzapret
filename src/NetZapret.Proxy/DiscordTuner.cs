using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>Тон строки решения в таблице окна автонастройки Discord.</summary>
public enum DiscordChoiceTone
{
    Muted,
    Accent,
    Warn,
    Danger,
}

/// <summary>Одно решение автонастройки Discord: что, вердикт и почему.</summary>
public sealed record DiscordChoice(
    string What,
    string Verdict,
    string Why,
    bool On,
    DiscordChoiceTone Tone = DiscordChoiceTone.Muted);

/// <summary>Итог подбора TCP-рецепта для одной части Discord через пробный <c>RecipeTrial</c>.</summary>
public sealed record DiscordRecipePick(
    string? RecipeId,
    string? RecipeTitle,
    string Detail,
    int TriedCount = 0,
    string? SkippedReason = null)
{
    public bool Found => !string.IsNullOrWhiteSpace(RecipeId);
}

/// <summary>Итог проверки готового «пина сервиса» из <c>pin-solutions.yaml</c> для упавшей части Discord.</summary>
public sealed record DiscordServicePinPick(
    string SolutionId,
    string SolutionName,
    string RuleList,
    string ProbeHost,
    string? WorkingAddress,
    string? SkippedReason = null,
    string? Note = null)
{
    public bool Found => !string.IsNullOrWhiteSpace(WorkingAddress) && string.IsNullOrWhiteSpace(SkippedReason);
}

/// <summary>Результаты подбора TCP-рецептов и пинов сервиса для всех упавших групп Discord.</summary>
public sealed record DiscordTrialResults
{
    public DiscordRecipePick? Updates { get; init; }

    public bool UpdatesIncludeDownload { get; init; }

    public DiscordRecipePick? Main { get; init; }

    public DiscordRecipePick? Images { get; init; }

    public bool ImagesIncludeCdn { get; init; }

    public DiscordRecipePick? VoiceControl { get; init; }

    /// <summary>Проверенные пины сервиса (<c>discord-images</c>, <c>discord</c>, <c>discord-voice</c>) для частей, не открытых рецептом.</summary>
    public IReadOnlyList<DiscordServicePinPick> ServicePins { get; init; } = [];

    /// <summary>
    /// Пробный десинк без секции <c>discord.com (IP fallback)</c> открыл упавшие по TLS цели на <c>162.159.128.0/17</c>
    /// (подделка SYN в IP fallback ломала TLS на этом операторе — отчёт Mathias Duke, MTS AS8359, 13.12).
    /// </summary>
    public bool IpFallbackBrokeTls { get; init; }

    /// <summary>Группы (<c>updates</c>, <c>main</c>, <c>images</c>, <c>voice</c>), которые открылись просто снятием IP fallback.</summary>
    public IReadOnlyList<string> IpFallbackOpenedGroups { get; init; } = [];

    /// <summary>Подписи целей, открывшихся после снятия IP fallback.</summary>
    public IReadOnlyList<string> IpFallbackOpenedLabels { get; init; } = [];
}

/// <summary>Контекст текущих настроек и пресета, с которым запускалась автонастройка Discord.</summary>
public sealed record DiscordTunerContext
{
    public DiscordTune? CurrentTune { get; init; }

    public bool PresetHasQuic { get; init; }

    public bool PresetHasVoiceIpFallback { get; init; }

    /// <summary>Текущая подделка в голосовой секции (файл .bin или имя blob).</summary>
    public string? CurrentVoiceBlob { get; init; }

    /// <summary>Доступные на диске проверенные подделки для голоса в порядке приоритета.</summary>
    public IReadOnlyList<string> AvailableVoiceBlobs { get; init; } = [];

    public CaptureWidth CaptureWidth { get; init; } = CaptureWidth.Preset;

    /// <summary>Часть «Звук голоса (адреса)» (или весь голос) уже идёт через VPN.</summary>
    public bool VoiceRoutedToVpn { get; init; }

    /// <summary>Пользователь сам выключил «Запасной путь по адресам» (<c>ipset-discord.txt</c>) в «Маршрутах».</summary>
    public bool IpFallbackUserOff { get; init; }

    /// <summary>
    /// Домены Discord, выведенные из-под десинка щитом («напрямую» или «через VPN» без туннеля),
    /// с указанием правила-виновника (например, забытое «*.discord.com → напрямую», отчёт NZ-3929CF, 13.12).
    /// </summary>
    public IReadOnlyList<string> ShieldBypassedDomains { get; init; } = [];

    /// <summary>Включён ли Game filter (его UDP-секция 1024–65535 по ipset-all может мешать голосу).</summary>
    public bool GameFilterEnabled { get; init; }

    /// <summary>
    /// Идентификатор рецепта, вручную назначенного части «Голос» (<c>config/lists/discord-media.txt</c>)
    /// в <c>rules.user.yaml</c> (отчёт NZ-7CC682, 20.12.2026): встаёт выше голосовой секции пресета
    /// и может рвать звонки и демонстрации экрана (1006).
    /// </summary>
    public string? VoiceControlManualRecipe { get; init; }

    /// <summary>
    /// Домены Discord, которым в «Маршрутах» назначено «через VPN» при работающем туннеле —
    /// для выявления конфликта с чужими строками в <c>hosts</c> (отчёт NZ-7CC682, 20.12.2026).
    /// </summary>
    public IReadOnlyList<string> VpnRoutedDomains { get; init; } = [];
}

/// <summary>Полное решение автонастройки Discord.</summary>
public sealed record DiscordDecision
{
    /// <summary>Настройка; <c>null</c> — судить не по чему (ни одна цель не измерена).</summary>
    public DiscordTune? Tune { get; init; }

    public required IReadOnlyList<string> Reasons { get; init; }

    public IReadOnlyList<DiscordChoice> Choices { get; init; } = [];

    /// <summary>Нужно переключить «Перехват» с «Только сайты» на «Как в пресете».</summary>
    public bool SuggestCapturePreset { get; init; }

    /// <summary>Новые подсети /20 голоса из журнала Discord для дописки в <c>discord-voice-net.txt</c>.</summary>
    public IReadOnlyList<string> NewVoiceSubnets { get; init; } = [];

    /// <summary>Готовые «пины сервиса» из <c>pin-solutions.yaml</c>, открывшие упавшие части Discord под десинком.</summary>
    public IReadOnlyList<DiscordServicePinPick> ServicePins { get; init; } = [];

    /// <summary>Есть части, которые десинк не пробил (закрыт IP или ни один рецепт не подошёл) — нужен VPN.</summary>
    public bool NothingLeft { get; init; }

    /// <summary>Звук голоса по UDP не пробился даже после подделок — нужен VPN для голоса.</summary>
    public bool VoiceNeedsVpn { get; init; }
}

/// <summary>
/// Автонастройка Discord: по живому замеру (<see cref="DiscordNodes"/>), симптомам пользователя
/// и результатам проб рецептов (<see cref="DiscordTrialResults"/>) решает, что поменять поверх пресета.
/// </summary>
public static class DiscordTuner
{
    /// <summary>Порог доли QUIC-ответов к CDN Discord, ниже которого QUIC предлагается выбросить.</summary>
    public const double QuicDropFloor = 0.5;

    /// <summary>
    /// Лестница проверенных в сообществе UDP-подделок для голоса Discord (обсуждения №30, №51):
    /// при повторном запуске автонастройки с жалобой на голос выбирается следующая по списку.
    /// </summary>
    public static IReadOnlyList<string> VoiceBlobLadder { get; } =
    [
        "stun2.bin",
        "ACTIVE_DISCORD_UDP.bin",
        "stun.bin",
        "quic_initial_vk_com.bin",
    ];

    /// <summary>Решает, какие изменения нужны десинку для Discord.</summary>
    public static DiscordDecision Decide(
        DiscordProbeReport report,
        DiscordSymptoms symptoms,
        DiscordTrialResults? trials = null,
        DiscordTunerContext? context = null)
    {
        var ctx = context ?? new DiscordTunerContext();
        var tr = trials ?? new DiscordTrialResults();

        // 0. Защита от обрыва интернета / сбоя DNS (поймано вживую 13.12 01:03–01:05):
        // пока сети нет, нельзя предлагать выбрасывать QUIC или менять голосовые подделки.
        if (report.InternetReachable == false)
        {
            return new DiscordDecision
            {
                Reasons = ["нет связи с интернетом — ни один узел Discord и контрольные серверы не ответили по TCP; проверьте подключение к сети и повторите замер"],
                Choices =
                [
                    new DiscordChoice(
                        "Интернет и сеть",
                        "нет связи",
                        "ни один узел Discord и контрольные серверы (Яндекс, 1.1.1.1, 8.8.8.8) не ответили даже по TCP мимо десинка — проверьте подключение к интернету (баланс, роутер, кабель) и повторите замер",
                        On: false,
                        Tone: DiscordChoiceTone.Danger),
                ],
            };
        }

        if (report.MeasuredCount == 0)
        {
            if (report.Targets.Count > 0 && report.Targets.All(t => t.Tunnelled))
            {
                return new DiscordDecision
                {
                    Reasons = ["все части Discord уже идут через VPN — десинку настраивать нечего"],
                    Choices =
                    [
                        new DiscordChoice(
                            "Все части Discord",
                            "через VPN",
                            "все части Discord сейчас направлены через туннель — десинк в них не участвует",
                            On: false,
                            Tone: DiscordChoiceTone.Muted),
                    ],
                };
            }

            return new DiscordDecision
            {
                Reasons = ["ни одно имя Discord мимо VPN не разрешилось по DNS — проверьте интернет и вкладку «DNS»"],
                Choices =
                [
                    new DiscordChoice(
                        "DNS и сеть",
                        "не разрешается",
                        "ни один домен Discord мимо VPN не получил IP-адрес — проверьте интернет и вкладку «DNS»; пока имена не разрешаются, менять десинк нельзя",
                        On: false,
                        Tone: DiscordChoiceTone.Danger),
                ],
            };
        }

        // Дополнительная защита на случай, если часть имён осталась в кэше DNS при пропавшем интернете
        // (например, при ручном/повторном отчёте без проверки контрольных узлов).
        if (report.InternetReachable != true
            && report.MeasuredCount >= 3
            && report.Targets.Where(t => t.Measured).All(t => t.BlockedByIp)
            && report.Targets.Any(t => !t.Tunnelled && t.Address is null)
            && report.Udp is not { Responded: true }
            && !tr.ServicePins.Any(p => p.Found))
        {
            return new DiscordDecision
            {
                Reasons = ["похоже на обрыв интернета или сбой DNS: часть имён не разрешилась, а остальные не отвечают даже по TCP мимо десинка — проверьте подключение к сети и повторите замер"],
                Choices =
                [
                    new DiscordChoice(
                        "Интернет и сеть",
                        "похоже, нет связи",
                        "часть имён Discord не разрешилась по DNS, а остальные (из кэша) не ответили даже по TCP мимо десинка — проверьте подключение к интернету и повторите замер",
                        On: false,
                        Tone: DiscordChoiceTone.Danger),
                ],
            };
        }

        var reasons = new List<string>();
        var choices = new List<DiscordChoice>();

        void Say(string what, string verdict, string why, bool On, DiscordChoiceTone? Tone = null)
        {
            var resolved = Tone ?? (On ? DiscordChoiceTone.Accent : DiscordChoiceTone.Muted);
            choices.Add(new DiscordChoice(what, verdict, why, On, resolved));
            reasons.Add($"{what.ToLowerInvariant()} — {verdict}: {why}");
        }

        bool nothingLeft = false;
        bool voiceNeedsVpn = false;
        var appliedPins = new List<DiscordServicePinPick>();

        // 0. Чужие строки hosts — частая причина, из-за которой десинк бьёт мимо (отчёт NZ-2247AF, NZ-D886CB).
        if (report.ForeignHosts.Count > 0)
        {
            var sample = string.Join(", ", report.ForeignHosts.Take(4))
                + (report.ForeignHosts.Count > 4 ? $" и ещё {report.ForeignHosts.Count - 4}" : string.Empty);
            var hostsWhy = report.ForeignHostsFromFlowseal
                ? $"нашлись сторонние строки для Discord ({sample}) на адреса Cloudflare 162.159.x — похоже на файл hosts от Flowseal (Update Hosts File); NetZapret оставляет для них десинк, но жёсткие адреса из чужого hosts фиксируют узел и мешают DNS/VPN — удалите их на вкладке «Файл hosts» и перезапустите движки"
                : $"нашлись сторонние строки для Discord ({sample}) — они уводят трафик мимо десинка; проверьте вкладку «Файл hosts»";
            Say("Файл hosts", "мешают чужие записи",
                hostsWhy,
                On: false,
                Tone: DiscordChoiceTone.Warn);

            // Если часть Discord переведена «через VPN», а её домен прописан в чужом hosts,
            // Windows берёт прямой IP из hosts вместо FakeIP туннеля — трафик идёт мимо VPN,
            // а щит NetZapret (desync-exclude.txt) при этом выключает для него и десинк (NZ-7CC682, 20.12.2026).
            if (ctx.VpnRoutedDomains.Count > 0)
            {
                var brokenVpn = FindVpnDomainsBrokenByForeignHosts(ctx.VpnRoutedDomains, report.ForeignHosts);
                if (brokenVpn.Count > 0)
                {
                    var vpnSample = string.Join(", ", brokenVpn.Take(4))
                        + (brokenVpn.Count > 4 ? $" и ещё {brokenVpn.Count - 4}" : string.Empty);
                    Say("VPN для Discord и hosts", "hosts ломает VPN",
                        $"для {vpnSample} в «Маршрутах» стоит «через VPN», но чужая запись в файле hosts отдаёт прямой IP вместо подставного адреса туннеля — трафик не попадает в VPN, а щит NetZapret при этом отключает для него и десинк; удалите чужие строки Discord на вкладке «Файл hosts» и перезапустите движки",
                        On: false,
                        Tone: DiscordChoiceTone.Warn);
                }
            }
        }

        // 0б. Щит от правил «напрямую» / старого пина посредника / VPN без туннеля (отчёт NZ-3929CF, 13.12:
        // забытое правило «*.discord.com → напрямую» перебило списки Discord и выключило десинк updates.discord.com).
        if (ctx.ShieldBypassedDomains.Count > 0)
        {
            var sample = string.Join("; ", ctx.ShieldBypassedDomains.Take(4))
                + (ctx.ShieldBypassedDomains.Count > 4 ? $" и ещё {ctx.ShieldBypassedDomains.Count - 4}" : string.Empty);
            Say("Щит (маршруты)", "выключает десинк",
                $"часть адресов Discord выведена из-под десинка: {sample} — удалите лишнее правило «напрямую» (или старый пин) на вкладке «Маршруты» и перезапустите движки",
                On: false,
                Tone: DiscordChoiceTone.Warn);
        }

        var updates = Target(report, DiscordPartKind.Updates);
        var updateDownload = Target(report, DiscordPartKind.UpdateDownload);
        var main = Target(report, DiscordPartKind.Main);
        var gateway = Target(report, DiscordPartKind.Gateway);
        var cdn = Target(report, DiscordPartKind.Cdn);
        var media = Target(report, DiscordPartKind.Media);
        var images = Target(report, DiscordPartKind.Images);
        var vc443 = Target(report, DiscordPartKind.VoiceControl443);
        var vc2083 = Target(report, DiscordPartKind.VoiceControl2083);

        // 1. Проверка: не глушит ли «discord.com (IP fallback)» TCP SYN (случай №52) или TLS после SYN (MTS, 13.12).
        var synBlocked = report.Targets.Where(t => t.BlockedBySynDesync).ToList();
        var ipFallback = DiscordIpFallbackMode.Keep;

        if (synBlocked.Count > 0)
        {
            ipFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare;
            var names = string.Join(", ", synBlocked.Select(t => t.Label).Distinct());
            Say("IP fallback (162.159.128.0/17)", "снять с Discord",
                $"через десинк TCP не вставал ({names}), а мимо десинка встаёт — подделка SYN в IP fallback мешает на этом провайдере",
                On: true);
        }
        else if (tr.IpFallbackBrokeTls)
        {
            ipFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare;
            var names = tr.IpFallbackOpenedLabels.Count > 0
                ? string.Join(", ", tr.IpFallbackOpenedLabels.Distinct())
                : "Discord (162.159.x)";
            Say("IP fallback (162.159.128.0/17)", "снять с Discord",
                $"через основной десинк TLS не проходил ({names}), а без подделки SYN в IP fallback открывается — подделка SYN мешает TLS на этом провайдере",
                On: true);
        }
        else if (ctx.CurrentTune?.IpFallback == DiscordIpFallbackMode.ExcludeDiscordCloudflare && report.HealthyCount > 0)
        {
            // Сохраняем ранее найденное рабочее исключение IP fallback.
            ipFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare;
            Say("IP fallback (162.159.128.0/17)", "оставить снятым",
                "уже исключён прошлой автонастройкой, TCP к Discord проходит",
                On: true);
        }

        bool OpenedWithoutIpFallback(string groupKey) =>
            tr.IpFallbackOpenedGroups.Contains(groupKey, StringComparer.OrdinalIgnoreCase);

        // 2. TCP-часть: Обновления (updates.discord.com и файлы раздачи stable.dl2.discordapp.net).
        var updatesTargets = new[] { updates, updateDownload }.OfType<DiscordTargetResult>().ToList();
        string? updatesRecipeId = ResolveTcpGroup(
            what: "Обновления",
            targets: updatesTargets,
            pick: tr.Updates,
            servicePins: tr.ServicePins,
            appliedPins: appliedPins,
            currentRecipeId: ctx.CurrentTune?.UpdatesRecipeId,
            symptomHint: symptoms.HasFlag(DiscordSymptoms.StartupOrUpdates) && report.Log.UpdateFailures > 0
                ? $"сейчас отвечает, но в журнале клиента было {report.Log.UpdateFailures} ошибок обновления — проверьте перезапуск Discord"
                : null,
            Say,
            ref nothingLeft,
            openedWithoutIpFallback: OpenedWithoutIpFallback("updates"));
        bool updatesIncludeDownload = !string.IsNullOrWhiteSpace(updatesRecipeId)
            && (tr.Updates?.Found == true
                ? tr.UpdatesIncludeDownload
                : ctx.CurrentTune?.UpdatesIncludeDownload ?? (updateDownload is { Measured: true, Healthy: false }));

        // 3. TCP-часть: Сайт, API и шлюз переписки (discord.com, gateway.discord.gg).
        string? mainRecipeId = ResolveTcpGroup(
            what: "Сайт, API и шлюз",
            targets: new[] { main, gateway }.OfType<DiscordTargetResult>().ToList(),
            pick: tr.Main,
            servicePins: tr.ServicePins,
            appliedPins: appliedPins,
            currentRecipeId: ctx.CurrentTune?.MainRecipeId,
            symptomHint: null,
            Say,
            ref nothingLeft,
            openedWithoutIpFallback: OpenedWithoutIpFallback("main"));

        // 4. TCP-часть: Картинки, вложения и CDN (cdn.discordapp.com, media.discordapp.net, images-ext-1).
        string? imagesRecipeId = ResolveTcpGroup(
            what: "Картинки и медиа (TCP)",
            targets: new[] { cdn, media, images }.OfType<DiscordTargetResult>().ToList(),
            pick: tr.Images,
            servicePins: tr.ServicePins,
            appliedPins: appliedPins,
            currentRecipeId: ctx.CurrentTune?.ImagesRecipeId,
            symptomHint: null,
            Say,
            ref nothingLeft,
            openedWithoutIpFallback: OpenedWithoutIpFallback("images"));
        bool imagesIncludeCdn = !string.IsNullOrWhiteSpace(imagesRecipeId)
            && (tr.Images?.Found == true
                ? tr.ImagesIncludeCdn
                : ctx.CurrentTune?.ImagesIncludeCdn ?? (cdn is { Measured: true, Healthy: false }));

        // 5. TCP-часть: Управляющий канал голоса (*.discord.media:443 и :2083).
        var voiceCtrlTargets = new[] { vc443, vc2083 }.OfType<DiscordTargetResult>().ToList();
        var voiceCtrlMeasured = voiceCtrlTargets.Where(t => t.Measured).ToList();
        var voiceCtrlHealthy = voiceCtrlMeasured.Where(t => t.Healthy).ToList();
        var voiceCtrlFailed = voiceCtrlMeasured.Where(t => !t.Healthy).ToList();
        bool voiceCtrlNeedsFix = NeedsVoiceControlFix(report, symptoms);

        string? voiceControlRecipeId;
        if (voiceCtrlFailed.Count > 0 && voiceCtrlHealthy.Count > 0 && !voiceCtrlNeedsFix && tr.VoiceControl is not { Found: true })
        {
            // Один порт управляющего канала работает (например, реальный RTC-сервер из журнала
            // или запасной порт 2083), а второй — синтетический запасной, и жалоб на голос нет:
            // не навязываем лишний TCP-рецепт поверх пресета (поймано вживую 12.12).
            var ok = voiceCtrlHealthy[0];
            var bad = voiceCtrlFailed[0];
            var okTiming = ok.BestTlsMs is { } ms ? $" за {ms} мс" : string.Empty;
            if (!string.IsNullOrWhiteSpace(ctx.CurrentTune?.VoiceControlRecipeId))
            {
                voiceControlRecipeId = ctx.CurrentTune.VoiceControlRecipeId;
                Say("Управление голосом (443, 2083)", "оставить рецепт",
                    $"{ok.Sni}:{ok.Port} отвечает{okTiming}; запасной порт {bad.Port} не отвечает, работает с прошлой автонастройкой",
                    On: true);
            }
            else
            {
                voiceControlRecipeId = null;
                Say("Управление голосом (443, 2083)", $"работает (порт {ok.Port})",
                    $"{ok.Sni}:{ok.Port} отвечает{okTiming}; запасной порт {bad.Port} не отвечает — если голос не подключается, отметьте это на шаге 1",
                    On: false);
            }
        }
        else
        {
            voiceControlRecipeId = ResolveTcpGroup(
                what: "Управление голосом (443, 2083)",
                targets: voiceCtrlTargets,
                pick: tr.VoiceControl,
                servicePins: tr.ServicePins,
                appliedPins: appliedPins,
                currentRecipeId: ctx.CurrentTune?.VoiceControlRecipeId,
                symptomHint: null,
                Say,
                ref nothingLeft,
                openedWithoutIpFallback: OpenedWithoutIpFallback("voice"));
        }

        bool hasVoiceControlWarningBasis = voiceCtrlFailed.Count > 0
            || report.Log.CloseErrorCount > 0
            || symptoms.HasFlag(DiscordSymptoms.VoiceConnect)
            || symptoms.HasFlag(DiscordSymptoms.VoiceUnstable);

        if (ctx.IpFallbackUserOff && !ctx.VoiceRoutedToVpn && hasVoiceControlWarningBasis)
        {
            bool hasControlFix = !string.IsNullOrWhiteSpace(voiceControlRecipeId)
                || appliedPins.Any(p => string.Equals(p.SolutionId, "discord-voice", StringComparison.OrdinalIgnoreCase));

            if (!hasControlFix)
            {
                Say("Запасной путь по адресам", "выключен в «Маршрутах»",
                    "без подделки SYN на ipset-discord.txt управляющий канал *.discord.media (443/2083) может рваться каждые ~19 с (1006/4801) или не отвечать — верните часть в «Маршрутах» → Discord на «десинк»",
                    On: false,
                    Tone: DiscordChoiceTone.Warn);
            }
            else if (report.Log.CloseErrorCount > 0)
            {
                Say("Запасной путь по адресам", "выключен в «Маршрутах»",
                    "управляющему каналу подобрали отдельный рецепт, но в журнале были обрывы голоса — если звонки на Cloudflare (:2083) продолжат рваться (1006/4801), верните «Запасной путь по адресам» в «Маршрутах» → Discord на «десинк»",
                    On: false,
                    Tone: DiscordChoiceTone.Warn);
            }
        }

        // 5б. Ручной рецепт на части «Голос» (discord-media.txt) в rules.user.yaml встаёт выше
        // голосовой секции пресета (discord.media) и перебивает её (отчёт NZ-7CC682, 20.12.2026).
        if (!string.IsNullOrWhiteSpace(ctx.VoiceControlManualRecipe)
            && !ctx.VoiceRoutedToVpn
            && (hasVoiceControlWarningBasis || report.Log.NoRouteCount > 0))
        {
            Say("Рецепт «Голоса» в «Маршрутах»", $"выбран вручную ({ctx.VoiceControlManualRecipe})",
                $"на списке discord-media.txt вручную стоит рецепт «{ctx.VoiceControlManualRecipe}» — он встаёт выше голосовой секции пресета (discord.media) и может рвать звонки и демонстрации экрана (1006); сбросьте рецепт части «Голос» на «Как в пресете» на вкладке «Маршруты» → Discord и перезапустите движки",
                On: false,
                Tone: DiscordChoiceTone.Warn);
        }

        // 6. QUIC (UDP 443) к картинкам/CDN Discord.
        var quicMode = DiscordQuicMode.Keep;
        var quicTargets = new[] { cdn, media, images }.OfType<DiscordTargetResult>().Where(t => t.Measured && t.QuicTries > 0).ToList();

        if (quicTargets.Count == 0)
        {
            Say("QUIC к Discord", "не трогать", "QUIC на этой машине не мерился или CDN идут через VPN", On: false);
        }
        else
        {
            int qOk = quicTargets.Sum(t => t.QuicOk);
            int qTries = quicTargets.Sum(t => t.QuicTries);
            bool hasQuicRule = ctx.PresetHasQuic || ctx.CurrentTune?.QuicMode == DiscordQuicMode.EnsureFake;

            if (ctx.CurrentTune?.QuicMode == DiscordQuicMode.Drop && qOk == 0)
            {
                quicMode = DiscordQuicMode.Drop;
                Say("QUIC к Discord", "оставить выброшенным",
                    "выброшен прошлой автонастройкой — клиент идёт сразу по TCP без пауз", On: true);
            }
            else if (QuicBlockedByForeignOrShield(report, ctx) && qOk < qTries * QuicDropFloor)
            {
                // Если CDN/картинки выведены из-под десинка чужим hosts или щитом, пакеты UDP 443
                // уходят в pass раньше секции «discord.com (QUIC по имени)» — не записываем ложный Drop (NZ-D886CB, 13.12).
                Say("QUIC к Discord", "не трогать (мешает hosts/щит)",
                    $"проходит {qOk} из {qTries}, но CDN/картинки сейчас выведены из-под десинка чужим hosts или щитом — уберите помеху и перемерьте",
                    On: false, Tone: DiscordChoiceTone.Warn);
            }
            else if (!hasQuicRule && qOk < qTries)
            {
                quicMode = DiscordQuicMode.EnsureFake;
                Say("QUIC к Discord", "добавить секцию QUIC",
                    $"проходит {qOk} из {qTries}, в этом пресете нет секции QUIC по имени (как в V14) — добавляем подделку QUIC выше Discord UDP",
                    On: true);
            }
            else if (hasQuicRule && qOk < qTries * QuicDropFloor && (qOk == 0 || symptoms.HasFlag(DiscordSymptoms.MediaOrImages)))
            {
                quicMode = DiscordQuicMode.Drop;
                Say("QUIC к Discord", "выбросить",
                    $"проходит только {qOk} из {qTries} даже с секцией QUIC — выброс уберёт 5–6 с ожидания перед переходом на TCP",
                    On: true);
            }
            else if (ctx.CurrentTune?.QuicMode == DiscordQuicMode.EnsureFake && !ctx.PresetHasQuic && qOk >= qTries * QuicDropFloor)
            {
                quicMode = DiscordQuicMode.EnsureFake;
                Say("QUIC к Discord", "оставить секцию QUIC",
                    $"с добавленной секцией проходит {qOk} из {qTries}", On: true);
            }
            else
            {
                Say("QUIC к Discord", "не трогать",
                    $"проходит {qOk} из {qTries} — картинки и медиа пойдут по HTTP/3", On: false);
            }
        }

        // 7. Звук голоса (UDP) + новые подсети из журнала + ширина перехвата.
        bool voiceIpFallback = false;
        string? voiceFakeBlob = null;
        var newVoiceSubnets = report.Log.MissingSubnets;
        bool suggestCapturePreset = false;

        bool udpResponded = report.Udp is { Responded: true };
        bool udpSilent = report.Udp is { Responded: false, RouteReachable: false };
        bool logVoiceBad = report.Log.NoRouteCount > 0 || report.Log.CloseErrorCount > 0;
        bool userVoiceAsk = symptoms.HasFlag(DiscordSymptoms.VoiceConnect) || symptoms.HasFlag(DiscordSymptoms.VoiceUnstable);

        if (ctx.VoiceRoutedToVpn)
        {
            Say("Звук голоса (UDP)", "идёт через VPN",
                "в «Маршрутах» часть «Звук голоса (адреса)» заведена в VPN — десинк её не трогает",
                On: false);
        }
        else if (udpResponded && !userVoiceAsk)
        {
            // UDP отвечает и жалоб на голос нет — оставляем текущее (сохраняя рабочую автонастройку).
            voiceIpFallback = ctx.CurrentTune?.VoiceIpFallback ?? false;
            voiceFakeBlob = ctx.CurrentTune?.VoiceFakeBlob;

            Say("Звук голоса (UDP)", voiceIpFallback || voiceFakeBlob is not null ? "работает (оставить)" : "не трогать",
                $"живая проба IP Discovery ответила за {report.Udp!.ElapsedMs} мс",
                On: voiceIpFallback || voiceFakeBlob is not null);
        }
        else if (udpSilent || logVoiceBad || userVoiceAsk)
        {
            voiceIpFallback = true;
            bool fromCurrentTune = !string.IsNullOrWhiteSpace(ctx.CurrentTune?.VoiceFakeBlob);
            var currentBlob = fromCurrentTune ? ctx.CurrentTune!.VoiceFakeBlob : ctx.CurrentVoiceBlob;
            var nextBlob = PickNextVoiceBlob(currentBlob, ctx.AvailableVoiceBlobs, out bool exhausted, fromCurrentTune);

            if (exhausted)
            {
                voiceFakeBlob = currentBlob;
                voiceNeedsVpn = true;
                var gfNote = ctx.GameFilterEnabled ? "; также проверьте без Game filter на «Десинке»" : string.Empty;
                Say("Звук голоса (UDP)", "все подделки опробованы",
                    "уже проверены все подделки из набора (stun2, ACTIVE_DISCORD_UDP, stun, quic_vk); "
                    + "попробуйте сменить регион голосового канала вручную (например, на Rotterdam или EU East — автовыбор часто сажает на финские узлы Cloudflare 104.29.x) "
                    + "или переведите «Голос» и «Звук голоса (адреса)» в «Маршрутах» → Discord на «через VPN»"
                    + gfNote,
                    On: false,
                    Tone: DiscordChoiceTone.Danger);
            }
            else
            {
                voiceFakeBlob = nextBlob;

                var basis = new List<string>();
                if (udpSilent)
                    basis.Add("проба IP Discovery молчит (таймаут 2,5 с)");
                else if (udpResponded)
                    basis.Add($"IP Discovery ответил за {report.Udp!.ElapsedMs} мс, но отмечена проблема с голосом");
                if (report.Log.NoRouteCount > 0)
                    basis.Add($"в журнале Discord {report.Log.NoRouteCount}× NO_ROUTE");
                if (report.Log.CloseErrorCount > 0)
                    basis.Add($"в журнале {report.Log.CloseErrorCount} обрывов голоса");
                if (userVoiceAsk)
                    basis.Add(symptoms.HasFlag(DiscordSymptoms.VoiceUnstable) ? "отмечены лаги/обрывы голоса" : "отмечена проблема с подключением к голосу");

                var checkHint = report.Udp is null || report.Udp.RouteReachable
                    ? "; живого звонка сейчас нет — проверьте в голосовом канале, при необходимости откатите кнопкой «Откатить»"
                    : string.Empty;
                if (ctx.GameFilterEnabled)
                    checkHint += "; включён Game filter — если голос не заведётся, проверьте без него";
                if (userVoiceAsk || (report.Udp?.Target.StartsWith("104.29.", StringComparison.Ordinal) == true))
                    checkHint += "; также помогает сменить регион голосового канала вручную (Rotterdam / EU East)";

                var blobLabel = nextBlob is null
                    ? "включить UDP-секцию голоса"
                    : $"UDP-секция + подделка {Path.GetFileNameWithoutExtension(nextBlob)}";

                Say("Звук голоса (UDP)", blobLabel,
                    string.Join(", ", basis) + checkHint,
                    On: true);
            }
        }
        else
        {
            // Сохраняем прошлую голосовую настройку, если человек открыл автонастройку без жалоб на голос.
            voiceIpFallback = ctx.CurrentTune?.VoiceIpFallback ?? false;
            voiceFakeBlob = ctx.CurrentTune?.VoiceFakeBlob;
            Say("Звук голоса (UDP)", voiceIpFallback || voiceFakeBlob is not null ? "оставить как было" : "не трогать",
                report.Udp is { RouteReachable: true }
                    ? $"маршрут UDP жив ({report.Udp.ElapsedMs} мс, старый порт звонка уже закрыт сервером); жалоб на голос нет"
                    : "недавних сбоев голоса в журнале нет; если голос не подключается — отметьте симптом на шаге 1",
                On: voiceIpFallback || voiceFakeBlob is not null);
        }

        if (newVoiceSubnets.Count > 0)
        {
            Say("Новые адреса голоса", $"дописать {newVoiceSubnets.Count}",
                $"в журнале Discord нашлись подсети вне списка ({string.Join(", ", newVoiceSubnets.Take(4))}) — допишем в discord-voice-net.txt",
                On: true);
        }

        // 8. Ширина перехвата «Только сайты» обрезает порт 2083 и UDP-порты голоса 19294–19344, 50000–51000.
        if (ctx.CaptureWidth == CaptureWidth.Sites
            && (voiceIpFallback || userVoiceAsk || logVoiceBad || vc2083 is { Measured: true, Healthy: false }))
        {
            suggestCapturePreset = true;
            Say("Перехват десинка", "переключить на «Как в пресете»",
                "сейчас стоит «Только сайты» (только порты 80 и 443) — порт 2083 и порты голоса 19294–19344, 50000–51000 вообще не доходят до winws2",
                On: true);
        }

        // 9. Если все серверы Discord отвечают, но клиент зависает на запуске/картинках или в журнале
        // накопились ошибки обновления — подсказываем очистку кэша клиента (Flowseal #252).
        if (report.MeasuredCount > 0
            && report.HealthyCount == report.MeasuredCount
            && (symptoms.HasFlag(DiscordSymptoms.StartupOrUpdates)
                || symptoms.HasFlag(DiscordSymptoms.MediaOrImages)
                || report.Log.UpdateFailures > 0))
        {
            Say("Кэш клиента Discord", "можно очистить",
                "все проверенные серверы Discord отвечают, но клиент может зависать на старом кэше (Cache, Code Cache, GPUCache) — закройте Discord в трее и нажмите «Очистить кэш»",
                On: false,
                Tone: DiscordChoiceTone.Muted);
        }

        var tune = new DiscordTune
        {
            MainRecipeId = mainRecipeId,
            UpdatesRecipeId = updatesRecipeId,
            UpdatesIncludeDownload = updatesIncludeDownload,
            ImagesRecipeId = imagesRecipeId,
            ImagesIncludeCdn = imagesIncludeCdn,
            VoiceControlRecipeId = voiceControlRecipeId,
            QuicMode = quicMode,
            IpFallback = ipFallback,
            VoiceIpFallback = voiceIpFallback,
            VoiceFakeBlob = voiceFakeBlob,
            Symptoms = symptoms,
            Measured = DateTime.Now,
            Summary = report.Totals,
        };

        return new DiscordDecision
        {
            Tune = tune,
            Reasons = reasons,
            Choices = choices,
            SuggestCapturePreset = suggestCapturePreset,
            NewVoiceSubnets = newVoiceSubnets,
            ServicePins = appliedPins,
            NothingLeft = nothingLeft,
            VoiceNeedsVpn = voiceNeedsVpn,
        };
    }

    /// <summary>
    /// Нужно ли чинить TCP-канал управления голосом (<c>*.discord.media</c>):
    /// при частичном отказе одного из портов (443/2083) чиним, только если упал реальный сервер из журнала,
    /// пользователь пожаловался на голос или в журнале есть сбои звонков (12.12).
    /// </summary>
    public static bool NeedsVoiceControlFix(DiscordProbeReport report, DiscordSymptoms symptoms)
    {
        var vc = report.Targets
            .Where(t => t.Kind is DiscordPartKind.VoiceControl443 or DiscordPartKind.VoiceControl2083)
            .Where(t => t.Measured)
            .ToList();

        if (vc.Count == 0)
            return false;

        var failed = vc.Where(t => !t.Healthy).ToList();
        if (failed.Count == 0)
            return false;

        if (failed.Count == vc.Count)
            return true;

        if (failed.Any(t => t.FromLog))
            return true;

        return symptoms.HasFlag(DiscordSymptoms.VoiceConnect)
            || symptoms.HasFlag(DiscordSymptoms.VoiceUnstable)
            || report.Log.NoRouteCount > 0
            || report.Log.CloseErrorCount > 0;
    }

    /// <summary>Выбирает следующую подделку голоса из лестницы доступных на диске файлов.</summary>
    /// <remarks>
    /// При первом запуске автонастройки (<paramref name="fromCurrentTune"/> = <c>false</c>)
    /// берём первый отличный от текущего вариант с начала лестницы (<c>stun2.bin</c>), чтобы
    /// штатный <c>stun.bin</c> в секции «Discord voice (IP fallback)» пресета не перескакивал
    /// сразу на конец лестницы (<c>quic_initial_vk_com.bin</c>, отчёт NZ-2DCFFF, 13.12).
    /// </remarks>
    internal static string? PickNextVoiceBlob(
        string? currentBlob,
        IReadOnlyList<string> available,
        out bool exhausted,
        bool fromCurrentTune = false)
    {
        exhausted = false;
        var ladder = VoiceBlobLadder
            .Where(name => available.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (ladder.Count == 0)
            return null;

        if (string.IsNullOrWhiteSpace(currentBlob))
            return ladder[0];

        var currentFile = Path.GetFileName(currentBlob.Trim());

        if (!fromCurrentTune)
        {
            return ladder.FirstOrDefault(b => !string.Equals(b, currentFile, StringComparison.OrdinalIgnoreCase))
                ?? ladder[0];
        }

        int idx = ladder.FindIndex(b => string.Equals(b, currentFile, StringComparison.OrdinalIgnoreCase));

        if (idx < 0)
            return ladder[0];

        if (idx + 1 >= ladder.Count)
        {
            exhausted = true;
            return null;
        }

        return ladder[idx + 1];
    }

    /// <summary>Выведены ли CDN/картинки Discord из-под десинка чужими строками hosts или щитом.</summary>
    internal static bool QuicBlockedByForeignOrShield(DiscordProbeReport report, DiscordTunerContext ctx)
    {
        static bool CoversQuicHost(string text) =>
            text.Contains("cdn.discordapp.com", StringComparison.OrdinalIgnoreCase)
            || text.Contains("media.discordapp.net", StringComparison.OrdinalIgnoreCase)
            || text.Contains("images-ext-1.discordapp.net", StringComparison.OrdinalIgnoreCase)
            || text.Contains("discordapp.com", StringComparison.OrdinalIgnoreCase)
            || text.Contains("discordapp.net", StringComparison.OrdinalIgnoreCase);

        return report.ForeignHosts.Any(CoversQuicHost)
            || ctx.ShieldBypassedDomains.Any(CoversQuicHost);
    }

    /// <summary>Возвращает домены Discord с маршрутом «через VPN», перебитые чужими записями в <c>hosts</c>.</summary>
    internal static IReadOnlyList<string> FindVpnDomainsBrokenByForeignHosts(
        IReadOnlyList<string> vpnRoutedDomains,
        IReadOnlyList<string> foreignHosts)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var vpn in vpnRoutedDomains)
        {
            if (string.IsNullOrWhiteSpace(vpn))
                continue;

            var normalized = vpn.Trim().TrimEnd('.');
            if (normalized.Equals("probe.discord.media", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var foreign in foreignHosts)
                {
                    if ((foreign.Equals("discord.media", StringComparison.OrdinalIgnoreCase)
                            || foreign.EndsWith(".discord.media", StringComparison.OrdinalIgnoreCase))
                        && seen.Add(foreign))
                    {
                        result.Add(foreign);
                    }
                }
            }
            else if (foreignHosts.Any(f => f.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                && seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    /// <summary>Какое готовое решение «пина сервиса» из <c>pin-solutions.yaml</c> покрывает эту цель замера.</summary>
    public static string? ServicePinSolutionFor(DiscordPartKind kind) => kind switch
    {
        DiscordPartKind.Updates or DiscordPartKind.Main or DiscordPartKind.Gateway => "discord",
        DiscordPartKind.Cdn or DiscordPartKind.Media or DiscordPartKind.Images => "discord-images",
        DiscordPartKind.VoiceControl443 or DiscordPartKind.VoiceControl2083 => "discord-voice",
        _ => null,
    };

    private static string? ResolveTcpGroup(
        string what,
        IReadOnlyList<DiscordTargetResult> targets,
        DiscordRecipePick? pick,
        IReadOnlyList<DiscordServicePinPick> servicePins,
        List<DiscordServicePinPick> appliedPins,
        string? currentRecipeId,
        string? symptomHint,
        Action<string, string, string, bool, DiscordChoiceTone?> say,
        ref bool nothingLeft,
        bool openedWithoutIpFallback = false)
    {
        if (targets.Count == 0)
            return currentRecipeId;

        if (targets.All(t => t.Tunnelled))
        {
            say(what, "через VPN", "идёт через туннель — десинк не участвует", false, DiscordChoiceTone.Muted);
            return currentRecipeId;
        }

        var measured = targets.Where(t => t.Measured).ToList();
        if (measured.Count == 0)
        {
            say(what, "нет DNS-адреса", "имя не разрешилось системным DNS — проверьте вкладку «DNS»", false, DiscordChoiceTone.Warn);
            return currentRecipeId;
        }

        var failed = measured.Where(t => !t.Healthy).ToList();
        if (failed.Count == 0)
        {
            var ms = measured.Where(t => t.BestTlsMs is not null).Select(t => t.BestTlsMs!.Value).ToList();
            var timing = ms.Count > 0 ? $"отвечает за {ms.Min()}–{ms.Max()} мс" : "отвечает";
            if (ms.Count > 0 && ms.Min() == ms.Max())
                timing = $"отвечает за {ms[0]} мс";

            if (!string.IsNullOrWhiteSpace(currentRecipeId))
            {
                say(what, "оставить рецепт",
                    $"{timing}; работает с рецептом прошлой автонастройки",
                    true, DiscordChoiceTone.Accent);
                return currentRecipeId;
            }

            say(what, "работает",
                symptomHint ?? $"{timing} — рецепт пресета справляется",
                false, DiscordChoiceTone.Muted);
            return null;
        }

        // Если SYN глушился IP fallback (случай №52), рецепт нужен, только если подбор его всё же нашёл.
        if (!failed.All(t => t.BlockedByIp) && pick is { Found: true })
        {
            say(what, pick.RecipeTitle ?? pick.RecipeId!,
                $"проверено пробным десинком (попыток: {pick.TriedCount}): {pick.Detail}",
                true, DiscordChoiceTone.Accent);
            return pick.RecipeId;
        }

        if (failed.All(t => t.BlockedBySynDesync) && pick is not { TriedCount: > 0 })
        {
            say(what, "снимется исключением IP fallback",
                "мешала подделка SYN — отдельный TCP-рецепт пока не требуется",
                false, DiscordChoiceTone.Accent);
            return null;
        }

        if (openedWithoutIpFallback && pick is null)
        {
            say(what, "снимется исключением IP fallback",
                "без подделки SYN в IP fallback часть открывается пресетом или текущим рецептом — отдельный рецепт не нужен",
                false, DiscordChoiceTone.Accent);
            return currentRecipeId;
        }

        // Проверяем готовые «пины сервиса» из pin-solutions.yaml — они спасают при блокировке IP
        // (например, media.discordapp.net 21.11) или когда рецепты десинка не открыли текущий адрес.
        if (servicePins.Count > 0)
        {
            var usedPins = new List<DiscordServicePinPick>();
            var skippedPins = new List<DiscordServicePinPick>();
            var uncovered = new List<DiscordTargetResult>();

            foreach (var target in failed)
            {
                var solId = ServicePinSolutionFor(target.Kind);
                var pin = solId is null
                    ? null
                    : servicePins.FirstOrDefault(p => string.Equals(p.SolutionId, solId, StringComparison.OrdinalIgnoreCase));

                if (pin is { Found: true })
                {
                    if (!usedPins.Any(p => string.Equals(p.SolutionId, pin.SolutionId, StringComparison.OrdinalIgnoreCase)))
                        usedPins.Add(pin);
                }
                else
                {
                    uncovered.Add(target);
                    if (pin is { SkippedReason.Length: > 0 }
                        && !skippedPins.Any(p => string.Equals(p.SolutionId, pin.SolutionId, StringComparison.OrdinalIgnoreCase)))
                    {
                        skippedPins.Add(pin);
                    }
                }
            }

            if (usedPins.Count > 0)
            {
                foreach (var pin in usedPins)
                {
                    if (!appliedPins.Any(p => string.Equals(p.SolutionId, pin.SolutionId, StringComparison.OrdinalIgnoreCase)))
                        appliedPins.Add(pin);
                }

                var addresses = string.Join(", ", usedPins.Select(p => p.WorkingAddress).Distinct(StringComparer.OrdinalIgnoreCase));
                var pinDetails = string.Join("; ", usedPins.Select(p =>
                    $"адрес {p.WorkingAddress} открыл {p.ProbeHost} под десинком — пропишем «{p.SolutionName}» в hosts и «Маршруты»"
                    + (string.IsNullOrWhiteSpace(p.Note) ? string.Empty : $" ({p.Note})")));

                if (uncovered.Count == 0)
                {
                    say(what, $"пин сервиса ({addresses})", pinDetails, true, DiscordChoiceTone.Accent);
                    return currentRecipeId;
                }

                nothingLeft = true;
                var rest = string.Join(", ", uncovered.Select(t => $"{t.Sni}:{t.Port}"));
                say(what, $"пин сервиса ({addresses}), остальное — VPN",
                    $"{pinDetails}; не пробилось: {rest} — переведите в «Маршрутах» → Discord на «через VPN»",
                    true, DiscordChoiceTone.Warn);
                return currentRecipeId;
            }

            if (skippedPins.Count > 0)
            {
                var skipped = string.Join("; ", skippedPins.Select(p => p.SkippedReason).Distinct(StringComparer.Ordinal));
                say(what, "пин сервиса (не записать)", skipped, false, DiscordChoiceTone.Warn);
                return currentRecipeId;
            }
        }

        // Все упавшие цели заблокированы по IP (полностью или частично по пулу DNS) — рецепт TCP не поможет.
        if (failed.All(t => t.BlockedByIp))
        {
            nothingLeft = true;
            if (failed.All(t => t.PartialIpBlock))
            {
                var blocked = failed
                    .Select(t => $"{t.Sni} ({string.Join(", ", t.PoolBlockedByIp.Take(2))})")
                    .ToList();
                say(what, "часть адресов закрыта по IP",
                    $"у {string.Join("; ", blocked)} часть адресов из DNS не отвечает по TCP — пин сервиса не применился; при зависаниях переведите часть в «Маршрутах» → Discord на «через VPN»",
                    false, DiscordChoiceTone.Warn);
                return currentRecipeId;
            }

            var names = string.Join(", ", failed.Select(t => $"{t.Sni}:{t.Port}"));
            say(what, "закрыт по IP — нужен VPN",
                $"TCP не встаёт даже мимо десинка ({names}); переведите часть в «Маршрутах» → Discord на «через VPN»",
                false, DiscordChoiceTone.Danger);
            return null;
        }

        if (pick is { SkippedReason.Length: > 0 })
        {
            say(what, "подбор не шёл",
                pick.SkippedReason,
                false, DiscordChoiceTone.Warn);
            return currentRecipeId;
        }

        nothingLeft = true;
        var stallNote = failed.Any(t => t.HttpStalled)
            ? "поток замирает или рвётся после TLS-рукопожатия; "
            : string.Empty;
        var triedNote = pick is { TriedCount: > 0 }
            ? $"{stallNote}перебрано {pick.TriedCount} рецептов каталога — ни один не открыл; переведите часть в «Маршрутах» → Discord на «через VPN»"
            : $"{stallNote}десинк не открыл эту часть — переведите её в «Маршрутах» → Discord на «через VPN»";
        say(what, "десинк не пробил — нужен VPN", triedNote, false, DiscordChoiceTone.Danger);
        return null;
    }

    private static DiscordTargetResult? Target(DiscordProbeReport report, DiscordPartKind kind) =>
        report.Targets.FirstOrDefault(t => t.Kind == kind);
}

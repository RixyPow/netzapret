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

    /// <summary>
    /// Пробный десинк без <c>discord.com (IP fallback)</c> на <c>162.159.128.0/17</c> убрал
    /// частичные обрывы TLS или заметно ускорил TLS (случаи NZ-B6C02A / NZ-C10CEF, 21.12).
    /// </summary>
    public bool IpFallbackSlowedTls { get; init; }

    /// <summary>Среднее время TLS по проверенным целям 162.159.x до снятия IP fallback, мс.</summary>
    public int? IpFallbackBeforeMs { get; init; }

    /// <summary>Среднее время TLS по тем же целям без IP fallback, мс.</summary>
    public int? IpFallbackAfterMs { get; init; }

    /// <summary>Были ли частичные обрывы (<c>TlsOk &lt; Tries</c>) на проверенных целях 162.159.x до снятия IP fallback.</summary>
    public bool IpFallbackHadFlaky { get; init; }

    /// <summary>
    /// Возврат секции <c>discord.com (IP fallback)</c> (после отключения пользователем или прошлого исключения)
    /// открыл упавший управляющий канал голоса без поломки остальных частей Discord.
    /// </summary>
    public bool IpFallbackRestoredVoice { get; init; }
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

    /// <summary>Пользовательские правила щита, которые автонастройка может безопасно убрать сама («напрямую» / пустой relay-pin).</summary>
    public IReadOnlyList<TuneRuleFix> ShieldRuleFixes { get; init; } = [];

    /// <summary>Заметки о щите, которые нельзя убрать автоматически (например, «через VPN» при выключенном туннеле).</summary>
    public IReadOnlyList<string> UnfixableShieldDomains { get; init; } = [];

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

    /// <summary>Есть ли права администратора на правку системного файла <c>hosts</c>.</summary>
    public bool CanWriteHosts { get; init; } = true;

    /// <summary>
    /// Включён ли на части «Голос» (<c>config/lists/discord-media.txt</c>) готовый пин сервиса
    /// <c>discord-voice</c> (решение Flowseal, покрывает только <c>finland10000–14147.discord.media</c> —
    /// отчёт NZ-8EA4C6, 24.12: свои финские войсы работали, а чужие серверы в других регионах падали).
    /// </summary>
    public bool VoiceServicePinActive { get; init; }

    /// <summary>Ручные подмены подделок (<see cref="FakeSwap"/>) для текущего пресета.</summary>
    public IReadOnlyList<FakeSwap> PresetFakeSwaps { get; init; } = [];
}

/// <summary>Положение голосовой подделки на лестнице автонастройки (<see cref="DiscordTuner.VoiceBlobLadder"/>).</summary>
/// <param name="Step">Номер подделки в наборе (с 1).</param>
/// <param name="Total">Всего подделок в наборе.</param>
/// <param name="CurrentBlob">Имя файла текущей подделки (например <c>ACTIVE_DISCORD_UDP.bin</c>).</param>
/// <param name="NextBlob">Имя файла следующей подделки; <c>null</c>, если текущая — последняя.</param>
public sealed record VoiceLadderProgress(int Step, int Total, string CurrentBlob, string? NextBlob)
{
    public string CurrentName => Path.GetFileNameWithoutExtension(CurrentBlob);
    public string? NextName => NextBlob is null ? null : Path.GetFileNameWithoutExtension(NextBlob);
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

    /// <summary>Чужие домены Discord в системном <c>hosts</c>, которые автонастройка снимет с резервной копией.</summary>
    public IReadOnlyList<string> RemoveForeignHosts { get; init; } = [];

    /// <summary>Правки правил в <c>rules.user.yaml</c> (вернуть IP fallback, снять мешающие правила щита, сбросить ручной рецепт).</summary>
    public IReadOnlyList<TuneRuleFix> RuleFixes { get; init; } = [];

    /// <summary>Конфликтующие ручные подмены секций (<see cref="FakeSwap"/>), которые автонастройка сбросит на штатные пресета.</summary>
    public IReadOnlyList<TuneFakeSwapFix> ClearFakeSwaps { get; init; } = [];

    /// <summary>Есть ли какие-либо автоматические правки помех (hosts, правила, подмены секций).</summary>
    public bool HasCleanupFixes =>
        RemoveForeignHosts.Count > 0 || RuleFixes.Count > 0 || ClearFakeSwaps.Count > 0;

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
    /// <remarks>
    /// Замер 02.01.2027 (живой A/B/A по 5 STUN-серверам и браузерному Discord WebRTC):
    /// <c>stun2.bin</c> и <c>stun.bin</c> сами несут заголовок STUN (<c>0x2112A442</c>) и на первом
    /// UDP-пакете ломали браузерный STUN (0/6..0/12; также отчёт NZ-0B2CBA 29.12), тогда как
    /// <c>ACTIVE_DISCORD_UDP.bin</c> прошёл 15/15 и 2/2 по IP Discovery. Поэтому не-STUN подделки
    /// стоят первыми, а <c>stun2.bin</c> и <c>stun.bin</c> оставлены запасными в конце лестницы.
    /// </remarks>
    public static IReadOnlyList<string> VoiceBlobLadder { get; } =
    [
        "ACTIVE_DISCORD_UDP.bin",
        "quic_initial_vk_com.bin",
        "stun2.bin",
        "stun.bin",
    ];

    /// <summary>
    /// Возвращает шаг текущей голосовой подделки на лестнице <see cref="VoiceBlobLadder"/>
    /// и следующую подделку (если текущая не последняя); <c>null</c>, если подделка не задана или вне лестницы.
    /// </summary>
    public static VoiceLadderProgress? DescribeVoiceLadder(string? currentBlob, IReadOnlyList<string>? available = null)
    {
        if (string.IsNullOrWhiteSpace(currentBlob))
            return null;

        var ladder = available is { Count: > 0 }
            ? VoiceBlobLadder.Where(name => available.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase))).ToList()
            : VoiceBlobLadder.ToList();

        if (ladder.Count == 0)
            return null;

        var file = Path.GetFileName(currentBlob.Trim());
        int idx = ladder.FindIndex(b => string.Equals(b, file, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            return null;

        string? next = idx + 1 < ladder.Count ? ladder[idx + 1] : null;
        return new VoiceLadderProgress(idx + 1, ladder.Count, ladder[idx], next);
    }

    /// <summary>Решает, какие изменения нужны десинку для Discord.</summary>
    public static DiscordDecision Decide(
        DiscordProbeReport report,
        DiscordSymptoms symptoms,
        DiscordTrialResults? trials = null,
        DiscordTunerContext? context = null)
    {
        var ctx = context ?? new DiscordTunerContext();
        var tr = trials ?? new DiscordTrialResults();

        // 0. Защита от captive portal и обрыва интернета / сбоя DNS (поймано вживую 13.12 01:03–01:05):
        // пока сети нет или стоит страница входа провайдера, нельзя менять десинк или выбрасывать QUIC.
        if (report.CaptivePortalTarget is not null)
        {
            return new DiscordDecision
            {
                Reasons = [$"перехват сети на страницу входа или оплаты (captive portal): {report.CaptivePortalTarget} — откройте браузер, завершите вход и повторите замер"],
                Choices =
                [
                    new DiscordChoice(
                        "Перехват сети (captive portal)",
                        "нужен вход в браузере",
                        $"сеть перенаправляет запросы на страницу входа или оплаты ({report.CaptivePortalTarget}) — откройте браузер, завершите авторизацию и повторите замер; менять десинк не нужно",
                        On: false,
                        Tone: DiscordChoiceTone.Danger),
                ],
            };
        }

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
                        "ни один узел Discord и контрольные серверы (ya.ru, vk.com, dzen.ru) не ответили даже по TCP мимо десинка — проверьте подключение к интернету (баланс, роутер, кабель) и повторите замер",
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
        var removeForeignHosts = new List<string>();
        var ruleFixes = new List<TuneRuleFix>();
        var clearFakeSwaps = new List<TuneFakeSwapFix>();

        // 0. Чужие строки hosts — частая причина, из-за которой десинк бьёт мимо или фиксирует старые IP (NZ-2247AF, NZ-D886CB, NZ-C10CEF).
        if (report.ForeignHosts.Count > 0)
        {
            var sample = string.Join(", ", report.ForeignHosts.Take(4))
                + (report.ForeignHosts.Count > 4 ? $" и ещё {report.ForeignHosts.Count - 4}" : string.Empty);

            if (ctx.CanWriteHosts)
            {
                removeForeignHosts.AddRange(report.ForeignHosts);
                var hostsWhy = report.ForeignHostsFromFlowseal
                    ? $"нашлись сторонние строки для Discord ({sample}) на адреса Cloudflare 162.159.x — похоже на файл hosts от Flowseal (Update Hosts File); уберём их из hosts (с резервной копией и возможностью отката) и сбросим DNS, чтобы не фиксировали старый узел и не мешали VPN"
                    : $"нашлись сторонние строки для Discord ({sample}) — они уводят трафик мимо десинка; уберём их из hosts (с резервной копией и возможностью отката) и сбросим DNS";
                Say("Файл hosts", $"убрать чужие ({report.ForeignHosts.Count})",
                    hostsWhy,
                    On: true,
                    Tone: DiscordChoiceTone.Accent);
            }
            else
            {
                var hostsWhy = report.ForeignHostsFromFlowseal
                    ? $"нашлись сторонние строки для Discord ({sample}) на адреса Cloudflare 162.159.x — похоже на файл hosts от Flowseal (Update Hosts File); перезапустите NetZapret от имени администратора, чтобы автонастройка убрала их сама, либо удалите на вкладке «Файл hosts»"
                    : $"нашлись сторонние строки для Discord ({sample}) — они уводят трафик мимо десинка; перезапустите NetZapret от имени администратора, чтобы автонастройка убрала их сама, либо проверьте вкладку «Файл hosts»";
                Say("Файл hosts", "мешают чужие записи (нужны права адм.)",
                    hostsWhy,
                    On: false,
                    Tone: DiscordChoiceTone.Warn);
            }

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

                    if (ctx.CanWriteHosts)
                    {
                        Say("VPN для Discord и hosts", "вернём VPN очисткой hosts",
                            $"для {vpnSample} в «Маршрутах» стоит «через VPN», но чужая запись в файле hosts отдавала прямой IP вместо подставного адреса туннеля (при этом щит выключал десинк) — снятие чужих строк Discord вернёт работу VPN",
                            On: true,
                            Tone: DiscordChoiceTone.Accent);
                    }
                    else
                    {
                        Say("VPN для Discord и hosts", "hosts ломает VPN",
                            $"для {vpnSample} в «Маршрутах» стоит «через VPN», но чужая запись в файле hosts отдаёт прямой IP вместо подставного адреса туннеля — трафик не попадает в VPN, а щит NetZapret при этом отключает для него и десинк; удалите чужие строки Discord на вкладке «Файл hosts» и перезапустите движки",
                            On: false,
                            Tone: DiscordChoiceTone.Warn);
                    }
                }
            }
        }

        // 0б. Щит от правил «напрямую» / старого пина посредника / VPN без туннеля (отчёт NZ-3929CF, 13.12).
        if (ctx.ShieldRuleFixes.Count > 0)
        {
            ruleFixes.AddRange(ctx.ShieldRuleFixes);
            var verdict = ctx.ShieldRuleFixes.Count == 1
                ? $"убрать «{ctx.ShieldRuleFixes[0].Label}»"
                : $"убрать мешающие правила ({ctx.ShieldRuleFixes.Count})";
            var details = string.Join("; ", ctx.ShieldRuleFixes.Select(f => $"«{f.Label}» ({f.Reason})"));
            Say("Щит (маршруты)", verdict,
                $"{details} — снимем из «Маршрутов» (с возможностью отката), чтобы вернуть десинк",
                On: true,
                Tone: DiscordChoiceTone.Accent);
        }

        var unfixableShield = ctx.UnfixableShieldDomains.Count > 0
            ? ctx.UnfixableShieldDomains
            : (ctx.ShieldRuleFixes.Count == 0 ? ctx.ShieldBypassedDomains : []);
        if (unfixableShield.Count > 0)
        {
            var sample = string.Join("; ", unfixableShield.Take(4))
                + (unfixableShield.Count > 4 ? $" и ещё {unfixableShield.Count - 4}" : string.Empty);
            Say("Щит (маршруты)", "выключает десинк",
                $"часть адресов Discord выведена из-под десинка: {sample} — проверьте на вкладке «Маршруты» и перезапустите движки",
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

        // 1. Проверка: не глушит ли «discord.com (IP fallback)» TCP SYN (№52), TLS после SYN (MTS, 13.12)
        // или не замедляет/роняет ли TLS на 162.159.128.0/17 (NZ-B6C02A / NZ-C10CEF, 21.12).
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
        else if (tr.IpFallbackSlowedTls)
        {
            ipFallback = DiscordIpFallbackMode.ExcludeDiscordCloudflare;
            var names = tr.IpFallbackOpenedLabels.Count > 0
                ? string.Join(", ", tr.IpFallbackOpenedLabels.Distinct())
                : "Discord (162.159.x)";
            string whySlow = tr.IpFallbackHadFlaky && tr.IpFallbackBeforeMs is > 0 && tr.IpFallbackAfterMs is > 0
                ? $"подделка SYN в IP fallback роняла часть попыток и замедляла TLS ({names}): без неё 2/2, {tr.IpFallbackBeforeMs} → {tr.IpFallbackAfterMs} мс"
                : tr.IpFallbackHadFlaky
                    ? $"подделка SYN в IP fallback роняла часть попыток TLS ({names}) — без неё 2/2 без потерь"
                    : $"подделка SYN в IP fallback замедляла TLS ({names}): без неё ускорилось с {tr.IpFallbackBeforeMs} до {tr.IpFallbackAfterMs} мс";
            Say("IP fallback (162.159.128.0/17)", "снять с Discord", whySlow, On: true);
        }
        else if (ctx.CurrentTune?.IpFallback == DiscordIpFallbackMode.ExcludeDiscordCloudflare && tr.IpFallbackRestoredVoice)
        {
            ipFallback = DiscordIpFallbackMode.Keep;
            Say("IP fallback (162.159.128.0/17)", "вернуть на Discord",
                "пробный десинк с возвращённым IP fallback открыл управляющий канал голоса, а сайт и обновления с ним работают",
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

        bool CoveredByRemovedForeignHosts(DiscordTargetResult t) =>
            removeForeignHosts.Count > 0
            && removeForeignHosts.Any(f =>
                f.Equals(t.DnsHost, StringComparison.OrdinalIgnoreCase)
                || f.Equals(t.Sni, StringComparison.OrdinalIgnoreCase));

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
            openedWithoutIpFallback: OpenedWithoutIpFallback("updates"),
            coveredByRemovedForeignHosts: CoveredByRemovedForeignHosts);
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
            openedWithoutIpFallback: OpenedWithoutIpFallback("main"),
            coveredByRemovedForeignHosts: CoveredByRemovedForeignHosts);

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
            openedWithoutIpFallback: OpenedWithoutIpFallback("images"),
            coveredByRemovedForeignHosts: CoveredByRemovedForeignHosts);
        bool imagesIncludeCdn = !string.IsNullOrWhiteSpace(imagesRecipeId)
            && (tr.Images?.Found == true
                ? tr.ImagesIncludeCdn
                : ctx.CurrentTune?.ImagesIncludeCdn ?? (cdn is { Measured: true, Healthy: false }));

        // 5. TCP-часть: Управляющий канал голоса (*.discord.media:443 и нестандартный порт 2083/2053/2087…).
        var voiceCtrlTargets = new[] { vc443, vc2083 }.OfType<DiscordTargetResult>().ToList();
        var voiceCtrlMeasured = voiceCtrlTargets.Where(t => t.Measured).ToList();
        var voiceCtrlHealthy = voiceCtrlMeasured.Where(t => t.Healthy).ToList();
        var voiceCtrlFailed = voiceCtrlMeasured.Where(t => !t.Healthy).ToList();
        bool voiceCtrlNeedsFix = NeedsVoiceControlFix(report, symptoms);
        var voiceCtrlWhat = $"Управление голосом (443, {vc2083?.Port ?? 2083})";

        string? voiceControlRecipeId;
        if (voiceCtrlFailed.Count > 0 && voiceCtrlHealthy.Count > 0 && !voiceCtrlNeedsFix && tr.VoiceControl is not { Found: true })
        {
            // Один порт управляющего канала работает (например, реальный RTC-сервер из журнала
            // или запасной порт 2083), а второй — синтетический, и жалоб на голос нет:
            // не навязываем лишний TCP-рецепт поверх пресета (поймано вживую 12.12).
            var ok = voiceCtrlHealthy[0];
            var bad = voiceCtrlFailed[0];
            var okTiming = ok.BestTlsMs is { } ms ? $" за {ms} мс" : string.Empty;
            var badPortWord = bad.Port == 443 ? "порт 443" : $"запасной порт {bad.Port}";
            if (!string.IsNullOrWhiteSpace(ctx.CurrentTune?.VoiceControlRecipeId))
            {
                voiceControlRecipeId = ctx.CurrentTune.VoiceControlRecipeId;
                Say(voiceCtrlWhat, "оставить рецепт",
                    $"{ok.Sni}:{ok.Port} отвечает{okTiming}; {badPortWord} не отвечает, работает с прошлой автонастройкой",
                    On: true);
            }
            else
            {
                voiceControlRecipeId = null;
                var hint = bad.Port == 443
                    ? "если голос или трансляции не работают, отметьте проблему с голосом на шаге 1"
                    : "если голос не подключается, отметьте это на шаге 1";
                Say(voiceCtrlWhat, $"работает (порт {ok.Port})",
                    $"{ok.Sni}:{ok.Port} отвечает{okTiming}; {badPortWord} не отвечает — {hint}",
                    On: false);
            }
        }
        else
        {
            voiceControlRecipeId = ResolveTcpGroup(
                what: voiceCtrlWhat,
                targets: voiceCtrlTargets,
                pick: tr.VoiceControl,
                servicePins: tr.ServicePins,
                appliedPins: appliedPins,
                currentRecipeId: ctx.CurrentTune?.VoiceControlRecipeId,
                symptomHint: null,
                Say,
                ref nothingLeft,
                openedWithoutIpFallback: OpenedWithoutIpFallback("voice"),
                openedByRestoredIpFallback: tr.IpFallbackRestoredVoice,
                coveredByRemovedForeignHosts: CoveredByRemovedForeignHosts);
        }

        bool hasVoiceControlWarningBasis = voiceCtrlFailed.Count > 0
            || report.Log.CloseErrorCount > 0
            || symptoms.HasFlag(DiscordSymptoms.VoiceConnect)
            || symptoms.HasFlag(DiscordSymptoms.VoiceUnstable);

        if (ctx.IpFallbackUserOff && !ctx.VoiceRoutedToVpn && hasVoiceControlWarningBasis)
        {
            bool hasControlFix = !string.IsNullOrWhiteSpace(voiceControlRecipeId)
                || appliedPins.Any(p => string.Equals(p.SolutionId, "discord-voice", StringComparison.OrdinalIgnoreCase));

            if (!hasControlFix || report.Log.CloseErrorCount > 0 || tr.IpFallbackRestoredVoice)
            {
                ruleFixes.Add(new TuneRuleFix(
                    TuneRuleFixKind.EnableIpFallback,
                    Core.Rules.MatchKind.IpSet,
                    "config/lists/ipset-discord.txt",
                    "Запасной путь по адресам",
                    "вернуть ipset-discord.txt на «десинк» для стабильной работы голоса (1006/4801)"));

                var fallbackWhy = tr.IpFallbackRestoredVoice
                    ? "пробный десинк с включённым ipset-discord.txt открыл управляющий канал голоса — вернём «Запасной путь по адресам» в «Маршрутах» на «десинк» (защищает от обрывов 1006/4801)"
                    : !hasControlFix
                        ? "без подделки SYN на ipset-discord.txt управляющий канал *.discord.media (443/2083) может рваться каждые ~19 с (1006/4801) или не отвечать — вернём «Запасной путь по адресам» в «Маршрутах» на «десинк» (с возможностью отката)"
                        : "в журнале были обрывы голоса (1006/4801) — вернём «Запасной путь по адресам» (ipset-discord.txt) в «Маршрутах» на «десинк» (с возможностью отката)";

                Say("Запасной путь по адресам", "включить («десинк»)",
                    fallbackWhy,
                    On: true,
                    Tone: DiscordChoiceTone.Accent);
            }
        }

        // 5б. Ручной рецепт на части «Голос» (discord-media.txt) в rules.user.yaml встаёт выше
        // голосовой секции пресета (discord.media) и перебивает её (отчёт NZ-7CC682, 20.12.2026).
        if (!string.IsNullOrWhiteSpace(ctx.VoiceControlManualRecipe)
            && !ctx.VoiceRoutedToVpn
            && (hasVoiceControlWarningBasis || report.Log.NoRouteCount > 0))
        {
            ruleFixes.Add(new TuneRuleFix(
                TuneRuleFixKind.ClearManualRecipe,
                Core.Rules.MatchKind.HostList,
                "config/lists/discord-media.txt",
                "Discord — Голос",
                $"сбросить ручной рецепт «{ctx.VoiceControlManualRecipe}» на «Как в пресете»"));

            Say("Рецепт «Голоса» в «Маршрутах»", $"сбросить ({ctx.VoiceControlManualRecipe})",
                $"на списке discord-media.txt вручную стоит рецепт «{ctx.VoiceControlManualRecipe}» — он встаёт выше голосовой секции пресета (discord.media) и может рвать звонки и демонстрации экрана (1006); сбросим на «Как в пресете» (с возможностью отката)",
                On: true,
                Tone: DiscordChoiceTone.Accent);
        }

        // 5в. Готовый пин сервиса «discord-voice» (Flowseal) покрывает только finland10000–14147.discord.media:
        // при проблемах с голосом на чужих серверах (другие регионы: Rotterdam, Frankfurt, Warsaw) честно
        // объясняем ограничение пина (отчёт NZ-8EA4C6, 24.12).
        if (ctx.VoiceServicePinActive
            && !ctx.VoiceRoutedToVpn
            && (hasVoiceControlWarningBasis || report.Log.NoRouteCount > 0))
        {
            var pinHint = !string.IsNullOrWhiteSpace(voiceControlRecipeId)
                ? "в «Маршрутах» стоит пин сервиса discord-voice — он покрывает только узлы finland10000–14147.discord.media; для чужих серверов других регионов сейчас подобран TCP-рецепт, а при необходимости можно снять пин в «Маршрутах» → Discord → «Голос»"
                : "в «Маршрутах» стоит пин сервиса discord-voice (Flowseal) — он прибивает в hosts только узлы finland10000–14147.discord.media, а чужие голосовые серверы других регионов (Rotterdam, Frankfurt, Warsaw и др.) идут мимо него; чтобы голос работал на всех серверах, снимите пин с части «Голос» и переведите «Голос» и «Звук голоса (адреса)» на «через VPN» (либо повторите автонастройку без пина)";
            Say("Пин «Голос Discord»", "только Финляндия",
                pinHint,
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
            bool quicByName = quicTargets.Any(t => t.QuicBlockedByName == true);
            bool quicAllUdpDead = qOk == 0
                && quicTargets.Any(t => t.QuicBlockedByName.HasValue)
                && quicTargets.All(t => t.QuicBlockedByName == false);
            var quicProbeNote = quicByName
                ? " (с example.com QUIC отвечает — режут по имени)"
                : quicAllUdpDead
                    ? " (даже с example.com UDP 443 молчит — закрыт порт)"
                    : string.Empty;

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
                var quicWaitWhy = removeForeignHosts.Count > 0 || ctx.ShieldRuleFixes.Count > 0
                    ? $"проходит {qOk} из {qTries}, но CDN/картинки были выведены из-под десинка чужим hosts или щитом — после их очистки перемерьте, чтобы проверить QUIC честно"
                    : $"проходит {qOk} из {qTries}, но CDN/картинки сейчас выведены из-под десинка чужим hosts или щитом — уберите помеху и перемерьте";
                Say("QUIC к Discord", "не трогать (мешает hosts/щит)",
                    quicWaitWhy,
                    On: false, Tone: DiscordChoiceTone.Warn);
            }
            else if (!hasQuicRule && quicAllUdpDead)
            {
                // UDP 443 молчит даже на контрольном example.com: подделка SNI (EnsureFake) не откроет
                // закрытый порт, поэтому сразу выбрасываем QUIC, чтобы клиент не ждал 5–6 с.
                quicMode = DiscordQuicMode.Drop;
                Say("QUIC к Discord", "выбросить",
                    $"проходит 0 из {qTries} и даже с example.com UDP 443 молчит — подделка имени не поможет, выброс уберёт 5–6 с ожидания перед переходом на TCP",
                    On: true);
            }
            else if (!hasQuicRule && qOk < qTries)
            {
                quicMode = DiscordQuicMode.EnsureFake;
                Say("QUIC к Discord", "добавить секцию QUIC",
                    $"проходит {qOk} из {qTries}{quicProbeNote}, в этом пресете нет секции QUIC по имени (как в V14) — добавляем подделку QUIC выше Discord UDP",
                    On: true);
            }
            else if (hasQuicRule && qOk < qTries * QuicDropFloor && (qOk == 0 || symptoms.HasFlag(DiscordSymptoms.MediaOrImages)))
            {
                quicMode = DiscordQuicMode.Drop;
                Say("QUIC к Discord", "выбросить",
                    $"проходит только {qOk} из {qTries}{quicProbeNote} даже с секцией QUIC — выброс уберёт 5–6 с ожидания перед переходом на TCP",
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
                    "уже проверены все подделки из набора (ACTIVE_DISCORD_UDP, quic_vk, stun2, stun); "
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

                var progress = DescribeVoiceLadder(nextBlob, ctx.AvailableVoiceBlobs);

                string checkHint;
                if (report.Udp is null || report.Udp.RouteReachable)
                {
                    checkHint = progress?.NextName is { } afterNext
                        ? $"; живого звонка сейчас нет — проверьте в голосовом канале; если голос не заведётся, запустите «Настроить» снова без «Снять», чтобы попробовать {afterNext}"
                        : "; живого звонка сейчас нет — проверьте в голосовом канале (последняя подделка в наборе), при необходимости откатите кнопкой «Откатить»";
                }
                else
                {
                    checkHint = progress?.NextName is { } afterNext
                        ? $"; если голос не заведётся — запустите «Настроить» снова без «Снять», чтобы попробовать {afterNext}"
                        : string.Empty;
                }

                if (ctx.GameFilterEnabled)
                    checkHint += "; включён Game filter — если голос не заведётся, проверьте без него";
                if (userVoiceAsk || (report.Udp?.Target.StartsWith("104.29.", StringComparison.Ordinal) == true))
                    checkHint += "; также помогает сменить регион голосового канала вручную (Rotterdam / EU East)";

                var blobLabel = nextBlob is null
                    ? "включить UDP-секцию голоса"
                    : progress is not null
                        ? $"UDP-секция + подделка {progress.CurrentName} ({progress.Step} из {progress.Total})"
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

        // 8б. Ручные подмены подделок (FakeSwaps) применяются ПОСЛЕ DiscordAddon — конфликтующие подмены
        // перебивают и пресет (NZ-C10CEF: fake_default_tls на discord.media), и VoiceFakeBlob автонастройки.
        if (ctx.PresetFakeSwaps.Count > 0)
        {
            bool updatesBad = updatesTargets.Any(t => t.Measured && !t.Healthy)
                || symptoms.HasFlag(DiscordSymptoms.StartupOrUpdates)
                || report.Log.UpdateFailures > 0
                || !string.IsNullOrWhiteSpace(updatesRecipeId);
            bool mainBad = new[] { main, gateway }.OfType<DiscordTargetResult>().Any(t => t.Measured && !t.Healthy)
                || symptoms.HasFlag(DiscordSymptoms.ChatOrGateway)
                || !string.IsNullOrWhiteSpace(mainRecipeId);
            bool imagesBad = new[] { cdn, media, images }.OfType<DiscordTargetResult>().Any(t => t.Measured && !t.Healthy)
                || symptoms.HasFlag(DiscordSymptoms.MediaOrImages)
                || !string.IsNullOrWhiteSpace(imagesRecipeId);
            bool voiceCtrlBad = !ctx.VoiceRoutedToVpn
                && (voiceCtrlFailed.Count > 0 || voiceCtrlNeedsFix || report.Log.CloseErrorCount > 0 || userVoiceAsk || !string.IsNullOrWhiteSpace(voiceControlRecipeId));
            bool voiceUdpConflict = !ctx.VoiceRoutedToVpn
                && (voiceIpFallback || !string.IsNullOrWhiteSpace(voiceFakeBlob) || udpSilent || logVoiceBad || userVoiceAsk);
            bool quicConflict = quicMode != DiscordQuicMode.Keep
                || (quicTargets.Count > 0 && quicTargets.Sum(t => t.QuicOk) < quicTargets.Sum(t => t.QuicTries))
                || symptoms.HasFlag(DiscordSymptoms.MediaOrImages);
            bool ipFallbackConflict = ipFallback == DiscordIpFallbackMode.ExcludeDiscordCloudflare
                || synBlocked.Count > 0
                || tr.IpFallbackBrokeTls
                || tr.IpFallbackSlowedTls;

            foreach (var swap in ctx.PresetFakeSwaps)
            {
                var kind = TuneSwapClassifier.ClassifyDiscord(swap.Section);
                string? conflictReason = kind switch
                {
                    TuneSwapClassifier.DiscordSectionKind.VoiceUdp when voiceUdpConflict => "перебивает подделку голоса автонастройки или пресета",
                    TuneSwapClassifier.DiscordSectionKind.VoiceControl when voiceCtrlBad => "мешает управляющему каналу голоса (discord.media)",
                    TuneSwapClassifier.DiscordSectionKind.Updates when updatesBad => "мешает секции обновлений Discord",
                    TuneSwapClassifier.DiscordSectionKind.Main when mainBad => "мешает основной секции Discord",
                    TuneSwapClassifier.DiscordSectionKind.Images when imagesBad => "мешает секции картинок Discord",
                    TuneSwapClassifier.DiscordSectionKind.Quic when quicConflict => "мешает QUIC-секции Discord",
                    TuneSwapClassifier.DiscordSectionKind.IpFallback when ipFallbackConflict => "конфликтует с настройкой IP fallback",
                    _ => null,
                };

                if (conflictReason is not null)
                    clearFakeSwaps.Add(new TuneFakeSwapFix(swap.Preset, swap.Section, swap.Slot, swap.Blob, conflictReason));
            }

            if (clearFakeSwaps.Count > 0)
            {
                var swapList = string.Join(", ", clearFakeSwaps
                    .Select(s => $"{s.Section} → {Path.GetFileNameWithoutExtension(s.Blob)}")
                    .Distinct());
                Say("Подделки секций",
                    clearFakeSwaps.Count == 1 ? $"сбросить ({clearFakeSwaps[0].Section})" : $"сбросить ({clearFakeSwaps.Count})",
                    $"ручная подмена ({swapList}) применяется поверх пресета и автонастройки — вернём штатную подделку пресета (с возможностью отката)",
                    On: true,
                    Tone: DiscordChoiceTone.Accent);
            }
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
            AppliedServicePins = ctx.CurrentTune?.AppliedServicePins,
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
            RemoveForeignHosts = removeForeignHosts,
            RuleFixes = ruleFixes,
            ClearFakeSwaps = clearFakeSwaps,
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
    /// берём первый отличный от текущего вариант с начала лестницы (<c>ACTIVE_DISCORD_UDP.bin</c>), чтобы
    /// штатный <c>stun.bin</c> в секции «Discord voice (IP fallback)» пресета не перескакивал
    /// сразу в конец лестницы (отчёт NZ-2DCFFF, 13.12).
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
        bool openedWithoutIpFallback = false,
        bool openedByRestoredIpFallback = false,
        Func<DiscordTargetResult, bool>? coveredByRemovedForeignHosts = null)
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
            var dohHit = targets.FirstOrDefault(t => t.WorkingDohResolver is not null);
            var dnsWhy = dohHit is not null
                ? $"имя не разрешилось системным DNS, но {dohHit.WorkingDohResolver} DNS отдаёт рабочий адрес {dohHit.WorkingDohAddress} — смените резолвер на вкладке «DNS»"
                : "имя не разрешилось системным DNS — проверьте вкладку «DNS»";
            say(what, "нет DNS-адреса", dnsWhy, false, DiscordChoiceTone.Warn);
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

        // Если все упавшие цели ответили 5xx на стороне самого Discord/Cloudflare —
        // смена рецепта или перевод на VPN не помогут (аналог ServerUnresponsive в BlockCheck).
        if (failed.All(t => t.ServerError))
        {
            var codes = string.Join(", ", failed.Select(t => $"HTTP {t.ServerStatus}").Distinct());
            var names = string.Join(", ", failed.Select(t => $"{t.Sni}:{t.Port}"));
            say(what, $"ошибка сервера ({codes})",
                $"TLS прошёл, но сервер вернул {codes} ({names}) — похоже, сбой на стороне Discord/Cloudflare; менять десинк не нужно",
                false, DiscordChoiceTone.Warn);
            return currentRecipeId;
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

        if (openedByRestoredIpFallback && pick is null)
        {
            say(what, "откроется возвратом IP fallback",
                "с возвращённой секцией IP fallback часть открывается пресетом — отдельный рецепт не нужен",
                false, DiscordChoiceTone.Accent);
            return null;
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

        // Если упавшие цели сидели на чужой записи hosts, которую мы сейчас снимаем — не пугаем «нужен VPN»:
        // после снятия чужих строк перемерим по настоящему DNS.
        if (coveredByRemovedForeignHosts is not null && failed.All(coveredByRemovedForeignHosts))
        {
            var names = string.Join(", ", failed.Select(t => $"{t.Sni}:{t.Port}"));
            say(what, "перемерим после очистки hosts",
                $"сейчас {names} шли по чужим строкам hosts — после их снятия проверим по настоящему DNS",
                false, DiscordChoiceTone.Warn);
            return currentRecipeId;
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

            var dohWorking = failed.FirstOrDefault(t => t.WorkingDohResolver is not null);
            var names = string.Join(", ", failed.Select(t => $"{t.Sni}:{t.Port}"));
            if (dohWorking is not null)
            {
                say(what, $"нужен другой DNS ({dohWorking.WorkingDohResolver})",
                    $"TCP не встаёт даже мимо десинка ({names}), но {dohWorking.WorkingDohResolver} DNS отдаёт рабочий адрес {dohWorking.WorkingDohAddress} — смените резолвер на вкладке «DNS» либо переведите часть на «через VPN»",
                    false, DiscordChoiceTone.Warn);
                return currentRecipeId;
            }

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
        var stallNote = failed.Any(t => t.HttpThrottled)
            ? "скорость замедлена после 16 КБ (троттлинг ТСПУ); "
            : failed.Any(t => t.HttpStalled)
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

using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>Тон строки решения в таблице окна автонастройки YouTube.</summary>
public enum YoutubeChoiceTone
{
    Muted,
    Accent,
    Warn,
    Danger,
}

/// <summary>Одно решение автонастройки: что, как решено и почему — числами замера.</summary>
/// <param name="What">Что решается: «Страница YouTube», «Превью роликов», «Рецепт узлов видео», «QUIC»…</param>
/// <param name="Verdict">Как решено: «нужен», «вдвое шире», «от 41 мс», «не трогать»…</param>
/// <param name="Why">Почему.</param>
/// <param name="On">Решение что-то включает.</param>
/// <param name="Tone">Визуальный тон строки; <c>null</c> — по <paramref name="On"/> (<c>Accent</c>/<c>Muted</c>).</param>
public sealed record YoutubeChoice(string What, string Verdict, string Why, bool On, YoutubeChoiceTone? Tone = null)
{
    public YoutubeChoiceTone EffectiveTone => Tone ?? (On ? YoutubeChoiceTone.Accent : YoutubeChoiceTone.Muted);
}

/// <summary>Итог живого подбора TCP-рецепта для части YouTube через пробный <c>RecipeTrial</c>.</summary>
public sealed record YoutubeRecipePick(
    string? RecipeId,
    string? RecipeTitle,
    string Detail,
    int TriedCount,
    string? SkippedReason = null)
{
    public bool Found => !string.IsNullOrEmpty(RecipeId);
}

/// <summary>Итог проверки готового «пина сервиса» (<c>pin-solutions.yaml</c>) для страницы YouTube.</summary>
public sealed record YoutubeServicePinPick(
    string SolutionId,
    string SolutionName,
    string RuleList,
    string ProbedHosts,
    string WorkingAddress,
    string? SkippedReason = null)
{
    public bool Found => string.IsNullOrEmpty(SkippedReason);
}

/// <summary>Результаты всех живых проб (TCP-рецепты, доп. подсети малого окна и пин сервиса).</summary>
public sealed record YoutubeTrialResults
{
    public YoutubeRecipePick? Site { get; init; }

    public YoutubeRecipePick? Thumbnails { get; init; }

    public YoutubeRecipePick? Video { get; init; }

    /// <summary>Подсеть <c>/16</c> Google для <c>www.youtube.com</c>, подтверждённая пробным десинком с <c>nz_first2</c>.</summary>
    public string? SiteExtraCidr { get; init; }

    /// <summary>Подсеть <c>/16</c> Google для <c>i.ytimg.com</c>, подтверждённая пробным десинком с <c>nz_first2</c>.</summary>
    public string? ThumbnailsExtraCidr { get; init; }

    /// <summary>Подсеть <c>/16</c> Google для <c>yt3.ggpht.com</c>, подтверждённая пробным десинком с <c>nz_first2</c>.</summary>
    public string? AvatarsExtraCidr { get; init; }

    public YoutubeServicePinPick? SitePin { get; init; }
}

/// <summary>Контекст текущего пресета, правил и браузеров для <see cref="YoutubeTuner.Decide"/>.</summary>
public sealed record YoutubeTunerContext
{
    public YoutubeTune? CurrentTune { get; init; }

    public bool RecipeOn { get; init; }

    public bool PresetHasRecipe { get; init; }

    public bool PresetHasQuicUpgrade { get; init; }

    public int? PresetFarMs { get; init; }

    public bool PresetHasDoubled { get; init; }

    public string? PresetQuicBlob { get; init; }

    public IReadOnlyList<string> AvailableQuicBlobs { get; init; } = [];

    /// <summary>Домены YouTube, выведенные из-под десинка щитом («напрямую» / «через VPN» без туннеля).</summary>
    public IReadOnlyList<string> ShieldBypassedDomains { get; init; } = [];

    /// <summary>Пользовательские правила щита YouTube, которые автонастройка может безопасно убрать сама.</summary>
    public IReadOnlyList<TuneRuleFix> ShieldRuleFixes { get; init; } = [];

    /// <summary>Заметки о щите, которые нельзя убрать автоматически (например, «через VPN» без туннеля).</summary>
    public IReadOnlyList<string> UnfixableShieldDomains { get; init; } = [];

    /// <summary>Свои рецепты YouTube в <c>rules.user.yaml</c>, перекрывающие <c>nz_first2:reset</c>.</summary>
    public IReadOnlyList<string> CustomYoutubeRecipes { get; init; } = [];

    /// <summary>Конкретные пользовательские рецепты YouTube для сброса на «Как в пресете».</summary>
    public IReadOnlyList<TuneRuleFix> CustomYoutubeRecipeFixes { get; init; } = [];

    /// <summary>Браузеры со своим безопасным DNS (DoH), обходящим hosts и маршруты.</summary>
    public IReadOnlyList<string> BrowserDohBrowsers { get; init; } = [];

    /// <summary>Есть ли права администратора на правку системного файла <c>hosts</c>.</summary>
    public bool CanWriteHosts { get; init; } = true;

    /// <summary>Ручные подмены подделок (<see cref="FakeSwap"/>) для текущего пресета.</summary>
    public IReadOnlyList<FakeSwap> PresetFakeSwaps { get; init; } = [];
}

/// <summary>Что автонастройка решила и почему.</summary>
public sealed record YoutubeDecision
{
    /// <summary>Настройка; <c>null</c> — судить не по чему (нет интернета, всё в VPN или узлов с адресом мало).</summary>
    public YoutubeTune? Tune { get; init; }

    /// <summary>По строке на решение: что и почему — числами замера.</summary>
    public required IReadOnlyList<string> Reasons { get; init; }

    /// <summary>Те же решения по частям — для таблицы окна.</summary>
    public IReadOnlyList<YoutubeChoice> Choices { get; init; } = [];

    /// <summary>
    /// Десинку больше нечего предложить для сломанных частей YouTube (страницы или узлов видео): остаётся VPN.
    /// </summary>
    public bool NothingLeft { get; init; }

    /// <summary>Подобранный готовый пин сервиса (<c>youtube</c>) для записи в hosts и <c>rules.user.yaml</c>.</summary>
    public YoutubeServicePinPick? ServicePin { get; init; }

    /// <summary>Чужие домены YouTube в системном <c>hosts</c>, которые автонастройка снимет с резервной копией.</summary>
    public IReadOnlyList<string> RemoveForeignHosts { get; init; } = [];

    /// <summary>Правки правил в <c>rules.user.yaml</c> (снять мешающие правила щита, сбросить ручные рецепты).</summary>
    public IReadOnlyList<TuneRuleFix> RuleFixes { get; init; } = [];

    /// <summary>Конфликтующие ручные подмены секций (<see cref="FakeSwap"/>), которые автонастройка сбросит на штатные пресета.</summary>
    public IReadOnlyList<TuneFakeSwapFix> ClearFakeSwaps { get; init; } = [];

    /// <summary>Есть ли автоматические правки помех (hosts, правила, подмены секций).</summary>
    public bool HasCleanupFixes =>
        RemoveForeignHosts.Count > 0 || RuleFixes.Count > 0 || ClearFakeSwaps.Count > 0;

    /// <summary>Превью (<c>i.ytimg.com</c>) не открылись десинком — совет перевести только их на VPN.</summary>
    public bool SuggestThumbnailsVpn { get; init; }
}

/// <summary>
/// Автонастройка YouTube: по замеру страницы, превью, кэша провайдера и зарубежных узлов видео
/// (<see cref="VideoNodes"/>) — подбирает TCP-рецепты, доп. сети и параметры <c>nz_first2</c>
/// (в том числе поверх V14 / YT FIX), лесенку подделок QUIC и выброс мёртвого QUIC.
/// </summary>
/// <remarks>
/// <para>
/// Пороги — из замеров 09–14.11 и 07–14.12 (подробно — в комментариях к каждому). Цель скорости —
/// <see cref="TargetMbit"/>: столько нужно одному соединению на 1440p; малое окно, которое
/// столько не даёт, стоит прощать на первом срезе (<c>far</c>), а окно, которое не даёт
/// этого и с запасом, — расширять.
/// </para>
/// <para>
/// Чего замер не видит: скорость самого видео (ссылку на поток выдаёт только плеер)
/// и задержку кэша провайдера на редком ролике. Рукопожатия могут проходить, когда данные
/// не идут (пресет loop-uh с wssize, 14.11): поэтому в замер добавлена проба HTTPS
/// <c>/generate_204</c>, а после применения делается перезамер с автооткатом.
/// </para>
/// </remarks>
public static class YoutubeTuner
{
    /// <summary>Сколько нужно одному соединению видео, Мбит/с: 1440p — около 10–15, с запасом.</summary>
    public const double TargetMbit = 25;

    /// <summary>Окно без множителя, байт.</summary>
    private const double Window = 65535;

    /// <summary>Доля ответов QUIC у узлов под фильтром, ниже которой QUIC выбрасывается.</summary>
    /// <remarks>
    /// Обсуждение №63, 13.11: 8 из 30 — плеер ждёт QUIC и идёт по TCP; дом 14.11: 21 из 30 —
    /// видео идёт по h3 на полной скорости, трогать нельзя.
    /// </remarks>
    public const double QuicFloor = 0.5;

    /// <summary>Доля ответов TCP через обход, ниже которой и с рецептом остаётся только VPN.</summary>
    public const double NothingLeftShare = 0.5;

    /// <summary>
    /// Лесенка поддельных QUIC-пакетов (Flowseal 2.0.0 + стандартные из <c>engines/zapret/bin/</c>)
    /// при потерях QUIC поверх пресета, где <c>quic_upgrade</c> уже стоит.
    /// </summary>
    public static IReadOnlyList<string> QuicBlobLadder { get; } =
    [
        "nz-quic_initial_www_google_com_2.bin",
        "nz-quic_initial_www_google_com_3.bin",
        "quic_initial_vk_com.bin",
        "quic_initial_4pda_to.bin",
    ];

    /// <summary>Упрощённая перегрузка без симптомов и контекста (совместимость со старыми вызовами и тестами).</summary>
    public static YoutubeDecision Decide(
        VideoNodesReport report,
        bool recipeOn,
        bool presetHasRecipe = false,
        bool presetHasQuicUpgrade = false) =>
        Decide(
            report,
            YoutubeSymptoms.None,
            trials: null,
            new YoutubeTunerContext
            {
                RecipeOn = recipeOn,
                PresetHasRecipe = presetHasRecipe,
                PresetHasQuicUpgrade = presetHasQuicUpgrade,
            });

    /// <summary>Полное решение автонастройки по замеру, симптомам, живым пробам и контексту пресета.</summary>
    public static YoutubeDecision Decide(
        VideoNodesReport report,
        YoutubeSymptoms symptoms,
        YoutubeTrialResults? trials,
        YoutubeTunerContext? context)
    {
        var ctx = context ?? new YoutubeTunerContext();
        var reasons = new List<string>();
        var choices = new List<YoutubeChoice>();

        void Say(string what, string verdict, string why, bool on, YoutubeChoiceTone? tone = null)
        {
            choices.Add(new YoutubeChoice(what, verdict, why, on, tone));
            reasons.Add($"{what.ToLowerInvariant()} — {verdict}: {why}");
        }

        // 0. Аварийные защиты: captive portal, нет интернета или весь YouTube уже в VPN.
        if (report.CaptivePortalTarget is not null)
        {
            Say(
                "Перехват сети (captive portal)",
                "нужен вход в браузере",
                $"сеть перенаправляет запросы на страницу входа или оплаты ({report.CaptivePortalTarget}) — откройте браузер, завершите вход и повторите замер; менять десинк не нужно",
                false,
                YoutubeChoiceTone.Danger);

            return new YoutubeDecision
            {
                Reasons = reasons,
                Choices = choices,
            };
        }

        if (report.InternetReachable == false)
        {
            Say(
                "Интернет",
                "нет ответа",
                "контрольные серверы (ya.ru, vk.com, dzen.ru) не ответили мимо десинка — проверьте подключение к сети или оплату провайдера",
                false,
                YoutubeChoiceTone.Danger);

            return new YoutubeDecision
            {
                Reasons = reasons,
                Choices = choices,
            };
        }

        var measured = report.Measured;
        var measuredParts = report.Parts.Where(p => p.Measured).ToList();

        bool allNodesTunnelled = report.Nodes.Count > 0 && report.Nodes.All(n => n.Tunnelled);
        bool allPartsTunnelled = report.Parts.Count == 0 || report.Parts.All(p => p.Tunnelled);
        if (allNodesTunnelled && allPartsTunnelled)
        {
            Say(
                "Маршрут YouTube",
                "идёт через VPN",
                "и страница, и узлы видео заведены в туннель — десинк их не трогает, автонастройка не нужна",
                false,
                YoutubeChoiceTone.Muted);

            return new YoutubeDecision
            {
                Reasons = reasons,
                Choices = choices,
            };
        }

        bool hasEnoughNodes = measured.Count >= VideoNodes.NodeFloor;
        bool hasBrokenParts = measuredParts.Any(p => !p.Healthy);

        if (!hasEnoughNodes && !hasBrokenParts)
        {
            return new YoutubeDecision
            {
                Reasons = [report.Summary ?? "узлов видео с адресом слишком мало — судить не по чему"],
            };
        }

        // 1. Внешние помехи: чужие строки hosts, щит десинка, свои рецепты поверх nz_first2, браузерный DoH.
        var removeForeignHosts = new List<string>();
        var ruleFixes = new List<TuneRuleFix>();
        var clearFakeSwaps = new List<TuneFakeSwapFix>();

        if (report.ForeignHosts.Count > 0)
        {
            var sample = string.Join(", ", report.ForeignHosts.Take(4))
                + (report.ForeignHosts.Count > 4 ? $" и ещё {report.ForeignHosts.Count - 4}" : string.Empty);

            if (ctx.CanWriteHosts)
            {
                removeForeignHosts.AddRange(report.ForeignHosts);
                Say(
                    "Чужие строки hosts",
                    $"убрать ({report.ForeignHosts.Count})",
                    $"в системном hosts прописаны чужие адреса для {sample} — уберём их (с резервной копией и возможностью отката) и сбросим DNS, чтобы не перебивали десинк и пины",
                    true,
                    YoutubeChoiceTone.Accent);
            }
            else
            {
                Say(
                    "Чужие строки hosts",
                    "мешают YouTube (нужны права адм.)",
                    $"в системном hosts прописаны чужие адреса для {sample} — перезапустите NetZapret от имени администратора, чтобы автонастройка убрала их сама, либо откройте «Файл hosts»",
                    false,
                    YoutubeChoiceTone.Warn);
            }
        }

        if (ctx.ShieldRuleFixes.Count > 0)
        {
            ruleFixes.AddRange(ctx.ShieldRuleFixes);
            var verdict = ctx.ShieldRuleFixes.Count == 1
                ? $"убрать «{ctx.ShieldRuleFixes[0].Label}»"
                : $"убрать правила ({ctx.ShieldRuleFixes.Count})";
            var details = string.Join("; ", ctx.ShieldRuleFixes.Select(f => $"«{f.Label}» ({f.Reason})"));
            Say(
                "Щит десинка",
                verdict,
                $"{details} — снимем из «Маршрутов» (с возможностью отката), чтобы вернуть десинк",
                true,
                YoutubeChoiceTone.Accent);
        }

        var unfixableShield = ctx.UnfixableShieldDomains.Count > 0
            ? ctx.UnfixableShieldDomains
            : (ctx.ShieldRuleFixes.Count == 0 ? ctx.ShieldBypassedDomains : []);
        if (unfixableShield.Count > 0)
        {
            Say(
                "Щит десинка",
                "выводит YouTube мимо обхода",
                $"{string.Join("; ", unfixableShield)} — проверьте эти части в «Маршрутах»",
                false,
                YoutubeChoiceTone.Warn);
        }

        bool hasYoutubeTrouble = hasBrokenParts
            || symptoms != YoutubeSymptoms.None
            || report.ForeignHttpOk == false
            || report.CacheHttpOk == false
            || (hasEnoughNodes && report.Tries > 0 && report.Tcp < report.Tries * VideoNodes.PassShare)
            || (hasEnoughNodes && measured.Any(n => n.Filter is NodeFilter.GoogleOnly or NodeFilter.Closed));

        if (ctx.CustomYoutubeRecipeFixes.Count > 0 && hasYoutubeTrouble)
        {
            ruleFixes.AddRange(ctx.CustomYoutubeRecipeFixes);
            var verdict = ctx.CustomYoutubeRecipeFixes.Count == 1
                ? $"сбросить «{ctx.CustomYoutubeRecipeFixes[0].Label}»"
                : $"сбросить рецепты ({ctx.CustomYoutubeRecipeFixes.Count})";
            var details = string.Join("; ", ctx.CustomYoutubeRecipeFixes.Select(f => $"«{f.Label}» ({f.Reason})"));
            Say(
                "Свой рецепт в «Маршрутах»",
                verdict,
                $"{details} — вернём «Как в пресете» (с возможностью отката), чтобы работал nz_first2:reset пресета",
                true,
                YoutubeChoiceTone.Accent);
        }
        else if (ctx.CustomYoutubeRecipes.Count > 0)
        {
            Say(
                "Свой рецепт в «Маршрутах»",
                "перекрывает nz_first2",
                $"{string.Join("; ", ctx.CustomYoutubeRecipes)} — свой рецепт из «Маршрутов» перехватывает трафик раньше шага nz_first2:reset пресета; переведите на «десинк по умолчанию»",
                false,
                YoutubeChoiceTone.Warn);
        }

        // 2. Страница, превью и аватарки (www.youtube.com, i.ytimg.com, yt3.ggpht.com).
        string? siteRecipeId = null;
        string? thumbnailsRecipeId = null;
        var extraWindowCidrs = new List<string>();
        YoutubeServicePinPick? servicePin = null;
        bool suggestThumbnailsVpn = false;
        int thumbsVpnChoiceIndex = -1;
        bool siteUnfixed = false;
        bool siteExhausted = false;

        var site = report.Parts.FirstOrDefault(p => p.Kind == YoutubePartKind.Site);
        var thumbs = report.Parts.FirstOrDefault(p => p.Kind == YoutubePartKind.Thumbnails);
        var avatars = report.Parts.FirstOrDefault(p => p.Kind == YoutubePartKind.Avatars);

        if (site is not null)
        {
            if (site.Tunnelled)
            {
                if (symptoms.HasFlag(YoutubeSymptoms.SiteBroken))
                    Say("Страница YouTube", "идёт через VPN", "www.youtube.com заведён в туннель — десинк его не трогает", false, YoutubeChoiceTone.Muted);
            }
            else if (site.Address is null)
            {
                var dnsWhy = site.WorkingDohResolver is not null
                    ? $"www.youtube.com не разрешилось системным DNS, но {site.WorkingDohResolver} DNS отдаёт рабочий адрес {site.WorkingDohAddress} — смените резолвер на вкладке «DNS»"
                    : "www.youtube.com не разрешилось системным DNS — проверьте вкладку «DNS»";
                Say("Страница YouTube", "нет DNS-адреса", dnsWhy, false, YoutubeChoiceTone.Danger);
            }
            else if (site.ServerError)
            {
                Say(
                    "Страница YouTube",
                    $"ошибка сервера (HTTP {site.ServerStatus})",
                    $"www.youtube.com ({site.Address}) прошёл TLS, но сам сервер ответил ошибкой HTTP {site.ServerStatus} — сбой на стороне YouTube, менять десинк или уходить в VPN не нужно",
                    false,
                    YoutubeChoiceTone.Warn);
            }
            else if (site.Healthy)
            {
                if (!string.IsNullOrWhiteSpace(ctx.CurrentTune?.SiteRecipeId))
                {
                    siteRecipeId = ctx.CurrentTune.SiteRecipeId;
                    Say("Страница YouTube", "работает с рецептом", $"www.youtube.com отвечает ({site.BestTlsMs} мс) — текущий рецепт оставляем", false, YoutubeChoiceTone.Muted);
                }
                else if (symptoms.HasFlag(YoutubeSymptoms.SiteBroken))
                {
                    Say("Страница YouTube", "отвечает", $"www.youtube.com: TLS и HTTPS прошли ({site.BestTlsMs} мс), причина может быть в кэше или DoH браузера", false, YoutubeChoiceTone.Muted);
                }
            }
            else if (trials?.Site is { Found: true } sitePick)
            {
                siteRecipeId = sitePick.RecipeId;
                Say(
                    "Страница YouTube",
                    sitePick.RecipeTitle!,
                    $"пробный десинк {sitePick.Detail} (проверено рецептов: {sitePick.TriedCount})",
                    true,
                    YoutubeChoiceTone.Accent);
            }
            else if (!string.IsNullOrWhiteSpace(trials?.SiteExtraCidr))
            {
                extraWindowCidrs.Add(trials.SiteExtraCidr);
                Say(
                    "Страница YouTube",
                    $"малое окно на {trials.SiteExtraCidr}",
                    $"адрес {site.Address} вне базовых сетей nz_first2 — пробный десинк с малым окном открыл www.youtube.com",
                    true,
                    YoutubeChoiceTone.Accent);
            }
            else if (trials?.SitePin is { Found: true } pinPick)
            {
                servicePin = pinPick;
                Say(
                    "Страница YouTube (пин)",
                    $"«{pinPick.SolutionName}»",
                    $"рабочий адрес {pinPick.WorkingAddress} открыл {pinPick.ProbedHosts} под десинком — запишется в hosts и «Маршруты»",
                    true,
                    YoutubeChoiceTone.Accent);
            }
            else if (trials?.SitePin is { SkippedReason: not null } skippedPin)
            {
                Say("Страница YouTube (пин)", "нужны права администратора", skippedPin.SkippedReason, false, YoutubeChoiceTone.Warn);
            }
            else if (removeForeignHosts.Any(f => f.Equals(site.Host, StringComparison.OrdinalIgnoreCase)))
            {
                Say(
                    "Страница YouTube",
                    "перемерим после очистки hosts",
                    $"сейчас {site.Host} задан чужой строкой hosts — после её снятия проверим по настоящему DNS",
                    false,
                    YoutubeChoiceTone.Warn);
            }
            else if (site.BlockedByIp)
            {
                siteUnfixed = true;
                if (site.WorkingDohResolver is not null)
                {
                    Say(
                        "Страница YouTube",
                        $"нужен другой DNS ({site.WorkingDohResolver})",
                        $"TCP на {site.Address} не встаёт даже мимо десинка, но {site.WorkingDohResolver} DNS отдаёт рабочий адрес {site.WorkingDohAddress} — смените резолвер на вкладке «DNS»",
                        false,
                        YoutubeChoiceTone.Warn);
                }
                else
                {
                    siteExhausted = true;
                    Say(
                        "Страница YouTube",
                        "закрыта по IP — нужен VPN",
                        $"TCP на {site.Address} не встаёт даже мимо десинка — переведите «Страницу и поиск» YouTube в «Маршрутах» на «через VPN»",
                        false,
                        YoutubeChoiceTone.Danger);
                }
            }
            else
            {
                siteUnfixed = true;
                siteExhausted = trials?.Site is { Found: false, SkippedReason: null };
                Say(
                    "Страница YouTube",
                    siteExhausted ? "не открылась — нужен VPN" : "не открылась",
                    siteExhausted
                        ? $"{FormatFailedPartWhy(site, trials?.Site)}; перемерьте позже при временном сбое либо переведите YouTube в «Маршрутах» на «через VPN»"
                        : FormatFailedPartWhy(site, trials?.Site),
                    false,
                    YoutubeChoiceTone.Danger);
            }
        }

        if (thumbs is not null)
        {
            if (thumbs.Tunnelled)
            {
                if (symptoms.HasFlag(YoutubeSymptoms.ThumbnailsBroken))
                    Say("Превью роликов", "идут через VPN", "i.ytimg.com заведено в туннель — десинк его не трогает", false, YoutubeChoiceTone.Muted);
            }
            else if (thumbs.Address is null)
            {
                var dnsWhy = thumbs.WorkingDohResolver is not null
                    ? $"i.ytimg.com не разрешилось системным DNS, но {thumbs.WorkingDohResolver} DNS отдаёт рабочий адрес {thumbs.WorkingDohAddress} — смените резолвер на вкладке «DNS»"
                    : "i.ytimg.com не разрешилось системным DNS — проверьте вкладку «DNS»";
                Say("Превью роликов", "нет DNS-адреса", dnsWhy, false, YoutubeChoiceTone.Danger);
            }
            else if (thumbs.ServerError)
            {
                Say(
                    "Превью роликов (i.ytimg.com)",
                    $"ошибка сервера (HTTP {thumbs.ServerStatus})",
                    $"i.ytimg.com ({thumbs.Address}) прошёл TLS, но сервер ответил ошибкой HTTP {thumbs.ServerStatus} — сбой на стороне Google, менять десинк не нужно",
                    false,
                    YoutubeChoiceTone.Warn);
            }
            else if (thumbs.Healthy)
            {
                if (!string.IsNullOrWhiteSpace(ctx.CurrentTune?.ThumbnailsRecipeId))
                {
                    thumbnailsRecipeId = ctx.CurrentTune.ThumbnailsRecipeId;
                    Say("Превью роликов", "работают с рецептом", $"i.ytimg.com отвечает ({thumbs.BestTlsMs} мс) — текущий рецепт оставляем", false, YoutubeChoiceTone.Muted);
                }
                else if (ctx.CurrentTune?.ExtraWindowCidrs is { Count: > 0 } prevCidrs)
                {
                    extraWindowCidrs.AddRange(prevCidrs);
                    Say("Превью роликов", "работают с малым окном", $"i.ytimg.com отвечает ({thumbs.BestTlsMs} мс) — доп. сети {string.Join(", ", prevCidrs)} оставляем", false, YoutubeChoiceTone.Muted);
                }
                else if (symptoms.HasFlag(YoutubeSymptoms.ThumbnailsBroken))
                {
                    Say("Превью роликов", "отвечают", $"i.ytimg.com: TLS и загрузка превью прошли ({thumbs.BestTlsMs} мс)", false, YoutubeChoiceTone.Muted);
                }
            }
            else if (trials?.Thumbnails is { Found: true } thumbPick)
            {
                thumbnailsRecipeId = thumbPick.RecipeId;
                Say(
                    "Превью роликов (i.ytimg.com)",
                    thumbPick.RecipeTitle!,
                    $"пробный десинк {thumbPick.Detail} (проверено рецептов: {thumbPick.TriedCount})",
                    true,
                    YoutubeChoiceTone.Accent);
            }
            else if (!string.IsNullOrWhiteSpace(trials?.ThumbnailsExtraCidr))
            {
                extraWindowCidrs.Add(trials.ThumbnailsExtraCidr);
                Say(
                    "Превью роликов (i.ytimg.com)",
                    $"малое окно на {trials.ThumbnailsExtraCidr}",
                    $"адрес {thumbs.Address} вне базовых сетей nz_first2 — пробный десинк с малым окном открыл превью",
                    true,
                    YoutubeChoiceTone.Accent);
            }
            else if (removeForeignHosts.Any(f => f.Equals(thumbs.Host, StringComparison.OrdinalIgnoreCase)))
            {
                // Превью шли по чужой записи hosts, которую мы сейчас снимаем — не пугаем «нужен VPN»,
                // пока не перемерим по настоящему DNS (по аналогии с веткой www.youtube.com).
                Say(
                    "Превью роликов (i.ytimg.com)",
                    "перемерим после очистки hosts",
                    $"сейчас {thumbs.Host} задано чужой строкой hosts — после её снятия проверим по настоящему DNS",
                    false,
                    YoutubeChoiceTone.Warn);
            }
            else if (siteUnfixed)
            {
                // Не советуем переводить в VPN «только превью, видео останется на десинке»,
                // когда сама страница www.youtube.com тоже не открылась (21.12).
                Say(
                    "Превью роликов (i.ytimg.com)",
                    "не открылись",
                    FormatFailedPartWhy(thumbs, trials?.Thumbnails),
                    false,
                    YoutubeChoiceTone.Danger);
            }
            else if (thumbs.BlockedByIp && thumbs.WorkingDohResolver is not null)
            {
                Say(
                    "Превью роликов (i.ytimg.com)",
                    $"нужен другой DNS ({thumbs.WorkingDohResolver})",
                    $"TCP на {thumbs.Address} не встаёт даже мимо десинка, но {thumbs.WorkingDohResolver} DNS отдаёт рабочий адрес {thumbs.WorkingDohAddress} — смените резолвер на вкладке «DNS»",
                    false,
                    YoutubeChoiceTone.Warn);
            }
            else
            {
                suggestThumbnailsVpn = true;
                thumbsVpnChoiceIndex = choices.Count;
                Say(
                    "Превью роликов (i.ytimg.com)",
                    "не открылись — нужен VPN",
                    $"{FormatFailedPartWhy(thumbs, trials?.Thumbnails)}; переведите только часть «Превью видео» YouTube в «Маршрутах» на «через VPN» — само видео останется на десинке",
                    false,
                    YoutubeChoiceTone.Danger);
            }
        }

        if (avatars is { Measured: true, Healthy: false })
        {
            if (avatars.ServerError)
            {
                Say(
                    "Аватарки (yt3.ggpht.com)",
                    $"ошибка сервера (HTTP {avatars.ServerStatus})",
                    $"{avatars.Address}: сервер вернул HTTP {avatars.ServerStatus} — менять десинк не нужно",
                    false,
                    YoutubeChoiceTone.Warn);
            }
            else if (!string.IsNullOrWhiteSpace(trials?.AvatarsExtraCidr))
            {
                extraWindowCidrs.Add(trials.AvatarsExtraCidr);
                Say(
                    "Аватарки (yt3.ggpht.com)",
                    $"малое окно на {trials.AvatarsExtraCidr}",
                    $"адрес {avatars.Address} вне базовых сетей nz_first2 — пробный десинк с малым окном открыл yt3.ggpht.com",
                    true,
                    YoutubeChoiceTone.Accent);
            }
            else if (siteRecipeId is not null)
            {
                Say(
                    "Аватарки (yt3.ggpht.com)",
                    "подхватит рецепт сайта",
                    $"yt3.ggpht.com ({avatars.Address}) не ответило ({avatars.Detail}), но входит в список youtube.txt и получит подобранный рецепт сайта",
                    false,
                    YoutubeChoiceTone.Muted);
            }
            else
            {
                Say(
                    "Аватарки (yt3.ggpht.com)",
                    "не открылись",
                    $"{avatars.Address}: {avatars.Detail}",
                    false,
                    YoutubeChoiceTone.Warn);
            }
        }

        // Браузерный DoH важен, если есть пин, часть YouTube в VPN или пользователь жалуется на симптомы.
        if (ctx.BrowserDohBrowsers.Count > 0
            && (servicePin is not null
                || report.Parts.Any(p => p.Tunnelled)
                || report.Nodes.Any(n => n.Tunnelled)
                || symptoms != YoutubeSymptoms.None))
        {
            Say(
                "DNS в браузере (DoH)",
                "может обходить пины и VPN",
                $"в {string.Join(", ", ctx.BrowserDohBrowsers)} включён свой шифрованный DNS — он игнорирует hosts и маршруты «через VPN»; при проблемах выключите его в настройках браузера",
                false,
                YoutubeChoiceTone.Warn);
        }

        bool shieldOrHostsBlockVideo = report.ForeignHosts.Any(h =>
                h.Contains("googlevideo", StringComparison.OrdinalIgnoreCase)
                || h.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
            || ctx.ShieldBypassedDomains.Any(s =>
                s.Contains("googlevideo", StringComparison.OrdinalIgnoreCase)
                || s.Contains("youtube.com", StringComparison.OrdinalIgnoreCase));

        // 3. Кэш провайдера (популярное видео и стримы).
        string? dropCacheQuicIp = null;
        if (report.CacheNode is { GoogleSite: false, Measured: true } cache)
        {
            if (report.CacheHttpOk == false)
            {
                Say(
                    "Кэш провайдера (HTTPS)",
                    "поток замер после TLS",
                    $"кэш {cache.Short} ({cache.Address}) отвечает на ServerHello, но HTTPS /generate_204 не прошёл ({report.CacheHttpDetail ?? "таймаут"})",
                    false,
                    YoutubeChoiceTone.Warn);
            }
            else if (cache.Tcp > 0 && cache.QuicTries > 0 && cache.Quic == 0
                     && (string.Equals(ctx.CurrentTune?.DropCacheQuicIp, cache.Address, StringComparison.Ordinal)
                         || (!shieldOrHostsBlockVideo
                             && (symptoms.HasFlag(YoutubeSymptoms.PopularStall)
                                 || symptoms.HasFlag(YoutubeSymptoms.StreamsFreeze)))))
            {
                dropCacheQuicIp = cache.Address;
                var cacheQuicNote = cache.QuicBlockedByName == true
                    ? " (с example.com QUIC отвечает — режут по имени)"
                    : cache.QuicBlockedByName == false
                        ? " (даже с example.com UDP 443 молчит)"
                        : string.Empty;
                Say(
                    "Кэш провайдера (QUIC)",
                    $"выбросить на {cache.Address}",
                    $"кэш {cache.Short} отвечает по TCP ({cache.Tcp} из {cache.Tries}), но молчит по QUIC (0 из {cache.QuicTries}){cacheQuicNote} — выброс QUIC уберёт паузу плеера на популярных видео и стримах",
                    true,
                    YoutubeChoiceTone.Accent);
            }
            else if (cache.Tcp == 0 && cache.Quic > 0)
            {
                Say(
                    "Кэш провайдера",
                    "живёт только на QUIC",
                    $"кэш {cache.Short} ({cache.Address}) молчит по TCP (0 из {cache.Tries}), но отвечает по QUIC ({cache.Quic} из {cache.QuicTries}) — QUIC на адресе кэша трогать нельзя",
                    false,
                    YoutubeChoiceTone.Warn);
            }
            else if (cache.Tcp == 0 && cache.Quic == 0)
            {
                Say(
                    "Кэш провайдера",
                    "не отвечает",
                    $"кэш {cache.Short} ({cache.Address}) молчит по TCP и QUIC — популярное видео и стримы пойдут с зарубежных узлов или будут зависать",
                    false,
                    YoutubeChoiceTone.Warn);
            }
        }
        else if (report.CacheNode is { GoogleSite: true } gsite && symptoms.HasFlag(YoutubeSymptoms.PopularStall))
        {
            Say(
                "Кэш провайдера",
                "нет своего кэша",
                $"сеть приписана к площадке Google {VideoNodes.SiteName(gsite.Short.Replace("rr1---", string.Empty))} — всё видео, включая популярное, идёт с зарубежных узлов",
                false,
                YoutubeChoiceTone.Warn);
        }

        // 4. Зарубежные узлы видео (nz_first2, TCP-рецепт, QUIC).
        bool nodes = false;
        bool doubled = false;
        int far = VideoNodes.FarMs;
        int? overrideFarMs = null;
        bool alwaysSmallWindow = false;
        double? resetAfterSeconds = null;
        bool disableDoubled = false;
        bool dropQuic = false;
        bool quicUpgrade = false;
        string? quicFakeBlob = null;
        string? videoRecipeId = null;
        bool nothingLeft = false;

        if (hasEnoughNodes)
        {
            var filtered = measured.Where(n => n.Filter is NodeFilter.GoogleOnly or NodeFilter.Closed).ToList();
            var closed = measured.Where(n => n.Filter == NodeFilter.Closed).ToList();
            double tcpShare = report.Tries > 0 ? (double)report.Tcp / report.Tries : 0;
            bool noCache = report.CacheNode is { GoogleSite: true };

            if (trials?.Video is { Found: true } videoPick)
            {
                videoRecipeId = videoPick.RecipeId;
                Say(
                    "Узлы видео (TCP-рецепт)",
                    videoPick.RecipeTitle!,
                    $"пробный десинк {videoPick.Detail} (проверено рецептов: {videoPick.TriedCount}); шаг nz_first2:reset сохранён первым",
                    true,
                    YoutubeChoiceTone.Accent);
            }
            else if (!string.IsNullOrWhiteSpace(ctx.CurrentTune?.VideoRecipeId) && tcpShare >= VideoNodes.PassShare && report.ForeignHttpOk != false)
            {
                videoRecipeId = ctx.CurrentTune.VideoRecipeId;
            }

            if (report.ForeignHttpOk == false && videoRecipeId is null)
            {
                Say(
                    "Узлы видео (HTTPS)",
                    "поток замер после TLS",
                    $"зарубежный узел ответил на ServerHello, но HTTPS /generate_204 не прошёл ({report.ForeignHttpDetail ?? "таймаут"}) — проверьте пресет или режим окна",
                    false,
                    YoutubeChoiceTone.Danger);
            }

            // Рецепт узлов: нужен, если фильтр есть или соединения теряются. Без фильтра и без
            // потерь он только тратит процессор и прибавляет срезанным 1 с на сброс.
            nodes = filtered.Count > 0 || tcpShare < VideoNodes.PassShare;

            var pings = measured.Where(n => n.PingMs is not null).Select(n => n.PingMs!.Value).ToList();
            int slow = (int)(Window * 8 / (TargetMbit * 1e6) * 1000);

            if (nodes && ctx.PresetHasRecipe)
            {
                var videoTrialSuffix = videoRecipeId is null && trials?.Video is { Found: false } failedVideo
                    ? FormatVideoTrialSuffix(failedVideo)
                    : string.Empty;
                var recipeTone = tcpShare < NothingLeftShare && videoRecipeId is null
                    ? YoutubeChoiceTone.Warn
                    : YoutubeChoiceTone.Muted;

                Say(
                    "Рецепт узлов видео",
                    "уже в пресете",
                    $"под фильтром {filtered.Count} узлов из {measured.Count}, "
                    + $"TCP через обход {report.Tcp} из {report.Tries}{videoTrialSuffix}; окно и порог далёких задаёт сам пресет",
                    false,
                    recipeTone);
                nodes = false;

                // Поверх V14 / YT FIX: подстраиваем параметры nz_first2, когда есть реальные потери,
                // все узлы закрыты наглухо (но малое окно их открывает — т. е. filteredTcp > 0, как
                // на Метросети 14.11 «нет, нет, прошло») или отмечены соответствующие симптомы.
                bool allFilteredClosed = closed.Count >= 3 && closed.Count == filtered.Count;
                int closedTcp = closed.Sum(n => n.Tcp);
                if (allFilteredClosed
                    && (closedTcp > 0 || !ctx.RecipeOn)
                    && (tcpShare < VideoNodes.PassShare
                        || symptoms.HasFlag(YoutubeSymptoms.RareOrSlow)
                        || symptoms.HasFlag(YoutubeSymptoms.PopularStall)
                        || ctx.CurrentTune?.AlwaysSmallWindow == true))
                {
                    alwaysSmallWindow = true;
                    Say(
                        "Малое окно сразу (always)",
                        "включить поверх пресета",
                        $"все {closed.Count} узлов под фильтром закрыты наглухо — обычное соединение на них не проходит, режим always убирает паузу сброса на каждом узле",
                        true,
                        YoutubeChoiceTone.Accent);
                }
                else if (ctx.CurrentTune?.AlwaysSmallWindow == true && tcpShare >= VideoNodes.PassShare)
                {
                    alwaysSmallWindow = true;
                }

                if (ctx.PresetFarMs is { } presetFar && pings.Count > 0)
                {
                    int optimalFar = (int)(Window * (ctx.PresetHasDoubled ? 2 : 1) * 8 / (TargetMbit * 1e6) * 1000);
                    bool pingsInGap = pings.Any(p => p > Math.Min(presetFar, optimalFar) && p <= Math.Max(presetFar, optimalFar));
                    bool wantFarTune = tcpShare < VideoNodes.PassShare
                        || symptoms.HasFlag(YoutubeSymptoms.RareOrSlow)
                        || symptoms.HasFlag(YoutubeSymptoms.StreamsFreeze);

                    if (wantFarTune && Math.Abs(optimalFar - presetFar) >= 5 && pingsInGap)
                    {
                        overrideFarMs = optimalFar;
                        Say(
                            "Порог далёких узлов",
                            $"сдвинуть с {presetFar} на {optimalFar} мс",
                            $"пинг ваших узлов {Span(pings)} мс; для окна пресета целевые {TargetMbit:0} Мбит/с держатся до {optimalFar} мс",
                            true,
                            YoutubeChoiceTone.Accent);
                    }
                    else if (ctx.CurrentTune?.OverrideFarMs is { } prevFar && tcpShare >= VideoNodes.PassShare)
                    {
                        overrideFarMs = prevFar;
                    }
                }

                bool slowHealthyReplies = measured.Any(n => n.TcpMs.Any(ms => ms is >= 950 and < 1800));
                if ((symptoms.HasFlag(YoutubeSymptoms.RareOrSlow) || symptoms.HasFlag(YoutubeSymptoms.StreamsFreeze))
                    && slowHealthyReplies
                    && pings.Any(p => p >= 80))
                {
                    resetAfterSeconds = 1.6;
                    Say(
                        "Таймер сброса (resetafter)",
                        "увеличить до 1,6 с",
                        $"пинг дальних узлов доходит до {pings.Max()} мс и здоровые ответы идут дольше секунды — стандартный сброс за 1 с может рвать их раньше времени",
                        true,
                        YoutubeChoiceTone.Accent);
                }
                else if (ctx.CurrentTune?.ResetAfterSeconds is { } prevRa && tcpShare >= VideoNodes.PassShare)
                {
                    resetAfterSeconds = prevRa;
                }

                if (ctx.CurrentTune?.DisableDoubled == true && tcpShare >= VideoNodes.PassShare)
                    disableDoubled = true;
            }
            else if (nodes)
            {
                Say(
                    "Рецепт узлов видео",
                    "нужен",
                    $"под фильтром {filtered.Count} узлов из {measured.Count}"
                    + (closed.Count > 0 ? $", закрыты наглухо {closed.Count}" : string.Empty)
                    + $"; TCP через обход {report.Tcp} из {report.Tries}"
                    + (noCache ? "; кэша Google у провайдера нет — с этих узлов идёт всё видео" : string.Empty),
                    true,
                    YoutubeChoiceTone.Accent);

                doubled = pings.Any(p => p > slow);
                if (doubled)
                    Say("Малое окно", "вдвое шире", $"пинг до узлов {Span(pings)} мс, окно 64 КБ даёт меньше {TargetMbit:0} Мбит/с уже от {slow} мс", true, YoutubeChoiceTone.Accent);
                else
                    Say("Малое окно", "обычное", $"пинг до узлов {Span(pings)} мс, 64 КБ хватает на {TargetMbit:0} Мбит/с", false, YoutubeChoiceTone.Muted);

                far = (int)(Window * (doubled ? 2 : 1) * 8 / (TargetMbit * 1e6) * 1000);
                int distant = pings.Count(p => p > far);
                Say(
                    "Далёкие узлы",
                    $"от {far} мс",
                    "им первый срез прощается — повтор идёт обычным соединением"
                    + (distant > 0 ? $"; таких узлов {distant} из {pings.Count}" : "; таких нет"),
                    distant > 0,
                    distant > 0 ? YoutubeChoiceTone.Accent : YoutubeChoiceTone.Muted);

                if (closed.Count >= 3 && closed.Count == filtered.Count && (closed.Sum(n => n.Tcp) > 0 || !ctx.RecipeOn) && tcpShare < VideoNodes.PassShare)
                {
                    alwaysSmallWindow = true;
                    Say(
                        "Малое окно сразу (always)",
                        "включить",
                        $"все {closed.Count} узлов под фильтром закрыты наглухо — режим always убирает паузу сброса на первом соединении",
                        true,
                        YoutubeChoiceTone.Accent);
                }
            }
            else if (!ctx.PresetHasRecipe)
            {
                Say("Рецепт узлов видео", "не нужен", $"фильтра нет, TCP {report.Tcp} из {report.Tries}", false, YoutubeChoiceTone.Muted);
            }

            // QUIC: плеер пробует его первым.
            var quicNodes = (filtered.Count > 0 ? filtered : measured).Where(n => n.QuicTries > 0).ToList();

            if (quicNodes.Count == 0)
            {
                Say("QUIC", "не трогать", "на этой машине он не мерился", false, YoutubeChoiceTone.Muted);
            }
            else
            {
                int quic = quicNodes.Sum(n => n.Quic), quicTries = quicNodes.Sum(n => n.QuicTries);
                bool deadQuic = quic < quicTries * QuicFloor;

                if (deadQuic)
                {
                    if (ctx.CurrentTune?.DropQuic == true)
                    {
                        dropQuic = true;
                        Say("QUIC к узлам видео", "выброшен", $"проходит {quic} из {quicTries} — выброс уже включён автонастройкой, плеер сразу идёт по TCP", true, YoutubeChoiceTone.Muted);
                    }
                    else if (shieldOrHostsBlockVideo)
                    {
                        Say(
                            "QUIC к узлам видео",
                            "не выбрасывать (мешает hosts/щит)",
                            $"проходит {quic} из {quicTries}, но на YouTube действуют чужие строки hosts или щит — сначала уберите их и перемерьте",
                            false,
                            YoutubeChoiceTone.Warn);
                    }
                    else
                    {
                        dropQuic = true;
                        var quicProbeNote = quicNodes.Any(n => n.QuicBlockedByName == true)
                            ? " (с example.com QUIC отвечает — режут по имени)"
                            : quicNodes.Any(n => n.QuicBlockedByName.HasValue) && quicNodes.Where(n => n.Quic == 0 && n.QuicBlockedByName.HasValue).All(n => n.QuicBlockedByName == false)
                                ? " (с example.com UDP 443 тоже молчит — закрыт порт)"
                                : string.Empty;
                        Say("QUIC к узлам видео", "выбросить", $"проходит {quic} из {quicTries}{quicProbeNote}, плеер ждал бы его и потом шёл по TCP", true, YoutubeChoiceTone.Accent);
                    }
                }
                else if (quic < quicTries)
                {
                    if (!ctx.PresetHasQuicUpgrade)
                    {
                        quicUpgrade = true;
                        Say("QUIC к узлам видео", "усилить (quic_upgrade)", $"проходит {quic} из {quicTries} — есть потери; подделка QUIC v2 после fake поднимает прохождение", true, YoutubeChoiceTone.Accent);
                    }
                    else
                    {
                        bool quicNoticeableLoss = quic < quicTries * VideoNodes.PassShare
                            || symptoms.HasFlag(YoutubeSymptoms.StreamsFreeze)
                            || symptoms.HasFlag(YoutubeSymptoms.RareOrSlow)
                            || symptoms.HasFlag(YoutubeSymptoms.PopularStall);

                        var nextBlob = quicNoticeableLoss
                            ? PickNextQuicBlob(ctx.CurrentTune?.QuicFakeBlob ?? ctx.PresetQuicBlob, ctx.AvailableQuicBlobs)
                            : null;

                        if (nextBlob is not null)
                        {
                            quicFakeBlob = nextBlob;
                            Say(
                                "QUIC к узлам видео",
                                $"подделка {Path.GetFileNameWithoutExtension(nextBlob)}",
                                $"проходит {quic} из {quicTries}, шаг quic_upgrade уже в пресете — пробуем другую подделку QUIC Initial",
                                true,
                                YoutubeChoiceTone.Accent);
                        }
                        else
                        {
                            quicFakeBlob = ctx.CurrentTune?.QuicFakeBlob;
                            Say("QUIC к узлам видео", "усилен в пресете", $"проходит {quic} из {quicTries}, шаг quic_upgrade уже есть в пресете", false, YoutubeChoiceTone.Muted);
                        }
                    }
                }
                else
                {
                    quicFakeBlob = ctx.CurrentTune?.QuicFakeBlob;
                    Say("QUIC", "не трогать", $"проходит {quic} из {quicTries}, видео пойдёт по нему", false, YoutubeChoiceTone.Muted);
                }
            }

            // Последний шаг — только когда рецепт уже работал и не помог: узлы под фильтром
            // и через обход отвечают меньше чем в половине случаев, и ни один TCP-рецепт не выручил.
            int filteredTcp = filtered.Sum(n => n.Tcp), filteredTries = filtered.Sum(n => n.Tries);
            bool videoNothingLeft = ctx.RecipeOn
                && filteredTries > 0
                && filteredTcp < filteredTries * NothingLeftShare
                && string.IsNullOrEmpty(videoRecipeId)
                && !alwaysSmallWindow
                && (dropQuic || quicNodes.Count == 0 || quicNodes.Sum(n => n.Quic) < quicNodes.Sum(n => n.QuicTries) * QuicFloor);

            if (videoNothingLeft)
            {
                Say(
                    "Узлы под фильтром",
                    "не открываются и с рецептом",
                    $"TCP {filteredTcp} из {filteredTries} — десинку больше нечего предложить; остаётся YouTube через VPN, и страница, и видео",
                    false,
                    YoutubeChoiceTone.Danger);
            }

            nothingLeft = videoNothingLeft;

            // Если и узлы видео не пробились — не советуем переводить в VPN «только превью, само видео останется на десинке».
            if (videoNothingLeft && suggestThumbnailsVpn && thumbs is not null)
            {
                suggestThumbnailsVpn = false;
                if (thumbsVpnChoiceIndex >= 0 && thumbsVpnChoiceIndex < choices.Count)
                {
                    var plainWhy = FormatFailedPartWhy(thumbs, trials?.Thumbnails);
                    choices[thumbsVpnChoiceIndex] = new YoutubeChoice("Превью роликов (i.ytimg.com)", "не открылись", plainWhy, false, YoutubeChoiceTone.Danger);
                    reasons[thumbsVpnChoiceIndex] = $"превью роликов (i.ytimg.com) — не открылись: {plainWhy}";
                }
            }
        }
        else if (allNodesTunnelled)
        {
            Say(
                "Узлы видео",
                "идут через VPN",
                "googlevideo.com заведён в туннель — настраиваются только части вне VPN",
                false,
                YoutubeChoiceTone.Muted);
        }

        if (siteExhausted)
            nothingLeft = true;

        // Конфликтующие ручные подмены (FakeSwaps) применяются ПОСЛЕ YoutubeAddon — при проблемах
        // или смене подделки QUIC сбрасываем их на штатные пресета с возможностью отката.
        if (ctx.PresetFakeSwaps.Count > 0)
        {
            bool quicLossy = hasEnoughNodes && measured.Sum(n => n.QuicTries) > 0
                && measured.Sum(n => n.Quic) < measured.Sum(n => n.QuicTries);
            bool quicConflict = dropQuic
                || quicUpgrade
                || !string.IsNullOrWhiteSpace(quicFakeBlob)
                || quicLossy
                || symptoms.HasFlag(YoutubeSymptoms.PopularStall)
                || symptoms.HasFlag(YoutubeSymptoms.StreamsFreeze)
                || symptoms.HasFlag(YoutubeSymptoms.RareOrSlow);
            bool videoConflict = !string.IsNullOrWhiteSpace(videoRecipeId)
                || report.ForeignHttpOk == false
                || report.CacheHttpOk == false
                || (hasEnoughNodes && report.Tries > 0 && report.Tcp < report.Tries * VideoNodes.PassShare)
                || symptoms.HasFlag(YoutubeSymptoms.RareOrSlow)
                || symptoms.HasFlag(YoutubeSymptoms.PopularStall)
                || symptoms.HasFlag(YoutubeSymptoms.StreamsFreeze);
            bool siteConflict = !string.IsNullOrWhiteSpace(siteRecipeId)
                || !string.IsNullOrWhiteSpace(thumbnailsRecipeId)
                || site is { Measured: true, Healthy: false }
                || thumbs is { Measured: true, Healthy: false }
                || symptoms.HasFlag(YoutubeSymptoms.SiteBroken)
                || symptoms.HasFlag(YoutubeSymptoms.ThumbnailsBroken);

            foreach (var swap in ctx.PresetFakeSwaps)
            {
                var kind = TuneSwapClassifier.ClassifyYoutube(swap.Section);
                string? conflictReason = kind switch
                {
                    TuneSwapClassifier.YoutubeSectionKind.Quic when quicConflict => "перебивает QUIC-подделку автонастройки или пресета",
                    TuneSwapClassifier.YoutubeSectionKind.Video when videoConflict => "мешает секции узлов видео googlevideo.com",
                    TuneSwapClassifier.YoutubeSectionKind.Site when siteConflict => "мешает секции интерфейса YouTube",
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
                Say(
                    "Подделки секций",
                    clearFakeSwaps.Count == 1 ? $"сбросить ({clearFakeSwaps[0].Section})" : $"сбросить ({clearFakeSwaps.Count})",
                    $"ручная подмена ({swapList}) применяется поверх пресета и автонастройки — вернём штатную подделку пресета (с возможностью отката)",
                    true,
                    YoutubeChoiceTone.Accent);
            }
        }

        return new YoutubeDecision
        {
            Tune = new YoutubeTune
            {
                Nodes = nodes,
                Doubled = doubled,
                FarMs = far,
                DropQuic = dropQuic,
                QuicUpgrade = quicUpgrade,
                Symptoms = symptoms,
                SiteRecipeId = siteRecipeId,
                ThumbnailsRecipeId = thumbnailsRecipeId,
                VideoRecipeId = videoRecipeId,
                QuicFakeBlob = dropQuic ? null : quicFakeBlob,
                DropCacheQuicIp = dropCacheQuicIp,
                OverrideFarMs = overrideFarMs,
                AlwaysSmallWindow = alwaysSmallWindow,
                ResetAfterSeconds = resetAfterSeconds,
                DisableDoubled = disableDoubled,
                ExtraWindowCidrs = extraWindowCidrs.Count > 0 ? extraWindowCidrs.Distinct(StringComparer.Ordinal).ToList() : null,
                AppliedServicePin = servicePin?.SolutionId ?? ctx.CurrentTune?.AppliedServicePin,
                Measured = DateTime.Now,
                Summary = report.Totals,
            },
            Reasons = reasons,
            Choices = choices,
            NothingLeft = nothingLeft,
            ServicePin = servicePin,
            RemoveForeignHosts = removeForeignHosts,
            RuleFixes = ruleFixes,
            ClearFakeSwaps = clearFakeSwaps,
            SuggestThumbnailsVpn = suggestThumbnailsVpn,
        };
    }

    /// <summary>Выбирает следующую подделку QUIC по лесенке <see cref="QuicBlobLadder"/>.</summary>
    internal static string? PickNextQuicBlob(string? currentBlob, IReadOnlyList<string> available)
    {
        if (available.Count == 0)
            return null;

        var availSet = available.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ladder = QuicBlobLadder.Where(b => availSet.Contains(b)).ToList();
        if (ladder.Count == 0)
            return null;

        if (string.IsNullOrWhiteSpace(currentBlob))
            return ladder[0];

        var curName = Path.GetFileName(currentBlob.Trim());
        int idx = ladder.FindIndex(b => string.Equals(b, curName, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            return ladder[0];

        return idx + 1 < ladder.Count ? ladder[idx + 1] : null;
    }

    private static string FormatFailedPartWhy(YoutubePartResult part, YoutubeRecipePick? pick)
    {
        var baseWhy = $"{part.Address}: {part.Detail}";
        if (pick is null)
            return baseWhy;

        if (!string.IsNullOrEmpty(pick.SkippedReason))
            return $"{baseWhy}; {pick.SkippedReason}";

        return pick.TriedCount > 0
            ? $"{baseWhy}; проверено рецептов: {pick.TriedCount} — ни один не открыл"
            : $"{baseWhy}; {pick.Detail}";
    }

    private static string FormatVideoTrialSuffix(YoutubeRecipePick pick)
    {
        if (!string.IsNullOrEmpty(pick.SkippedReason))
            return "; " + pick.SkippedReason;

        if (pick.TriedCount > 0)
            return $"; проверено TCP-рецептов: {pick.TriedCount} — ни один не открыл";

        return !string.IsNullOrEmpty(pick.Detail) ? "; " + pick.Detail : string.Empty;
    }

    private static string Span(IReadOnlyList<int> pings) => pings.Count == 0
        ? "не измерен"
        : pings.Min() == pings.Max() ? $"{pings.Min()}" : $"{pings.Min()}–{pings.Max()}";
}

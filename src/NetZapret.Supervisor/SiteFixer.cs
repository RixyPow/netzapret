using System.Diagnostics;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>Один опробованный путь и чем он кончился.</summary>
/// <param name="Try">Что пробовали (<see cref="RouteTry"/>); <c>null</c> — проверка «как есть».</param>
/// <param name="Recipe">Рецепт каталога — у шага с рецептом.</param>
/// <param name="Report">Полный отчёт пробы «как есть» — чтобы показать цепочку стадий, на какой ступени встало соединение.</param>
public sealed record SiteFixStep(
    string Path,
    bool Works,
    string Detail,
    RouteTry? Try = null,
    string? Recipe = null,
    TargetReport? Report = null);

/// <summary>Итог «Сайт не открывается».</summary>
/// <param name="Applied">Какой маршрут записан; <c>null</c> — ничего не менялось.</param>
/// <param name="NeedsRestart">Маршрут вступит в силу с перезапуском движков (VPN: подменные адреса раздаёт туннель; рецепт: свой профиль winws2).</param>
/// <param name="Recipe">Записанный рецепт десинка — название из каталога; <c>null</c> — без своего рецепта.</param>
/// <param name="Advice">Совет из таблицы «симптом — маршрут» (<see cref="RoutePlan.Advice"/>); <c>null</c> — нечего.</param>
/// <param name="Found">Какой путь открыл имя — и при подборе без записи (<see cref="SiteFixer.PickAsync"/>).</param>
/// <param name="RecipeId">Рецепт открывшего пути — идентификатор каталога, как его пишет правило.</param>
/// <param name="Pinned">Имя прибито в hosts к этому запасному адресу Cloudflare (<see cref="RouteTry.CloudflareSpare"/>).</param>
/// <param name="Ours">Закрывает не провайдер, а секция нашего пресета — её имя (или «секция по адресам», если не найдена).</param>
/// <param name="Special">Открыл особый путь (<see cref="RouteSpecial"/>): пин сервиса, пин посредника, TG Proxy.</param>
/// <param name="PinSource">Чей пин открыл: решение пина сервиса или имя посредника.</param>
/// <param name="PinHosts">Пин посредника: какие имена к какому адресу прибить.</param>
/// <param name="Resources">Итог автоматической проверки сторонних ресурсов страницы (когда главная открылась как есть).</param>
/// <param name="Dns">Подобранное значение поля <c>dns:</c> в правиле (<c>direct</c>, <c>tunnel</c>, <c>router</c>, <c>direct:&lt;ip&gt;</c>).</param>
/// <param name="DnsLabel">Понятное имя подобранного DNS-резолвера для сообщения человеку.</param>
/// <param name="DebugLines">Дополнительные отладочные строки (подробности проб DNS и т. п.) для <c>site-fix.log</c>.</param>
public sealed record SiteFixResult(
    string? Host,
    IReadOnlyList<SiteFixStep> Steps,
    RoutingMode? Applied,
    bool NeedsRestart,
    string Summary,
    string? Recipe = null,
    string? Advice = null,
    RoutingMode? Found = null,
    string? RecipeId = null,
    string? Pinned = null,
    string? Ours = null,
    RouteSpecial Special = RouteSpecial.None,
    string? PinSource = null,
    IReadOnlyDictionary<string, string>? PinHosts = null,
    PageResourcesReport? Resources = null,
    string? Dns = null,
    string? DnsLabel = null,
    IReadOnlyList<string>? DebugLines = null)
{
    /// <summary>Чем кончилось — хвост строки журнала.</summary>
    public string Outcome() =>
        Applied is { } mode
            ? $" → записан маршрут {(Special == RouteSpecial.ServicePin ? "ServicePin" : Special == RouteSpecial.RelayPin ? "RelayPin" : mode.ToString())}"
                + (Dns is { Length: > 0 } d ? $" (dns: {d})" : string.Empty)
        : Pinned is { } spare
            ? CloudflareNet.Contains(spare)
                ? $" → прибит к запасному адресу Cloudflare {spare}"
                : $" → прибит к соседнему адресу {spare}"
        : Ours is { } section ? $" → закрывает наш десинк: {section}, маршрут не менялся"
        : " → маршрут не менялся";
}

/// <summary>
/// «Сайт не открывается»: подбирает маршрут по симптому и сам записывает сработавший.
/// </summary>
/// <remarks>
/// <para>
/// Владелец 29.09: людей бесит ставить «напрямую» на каждый сервис руками.
/// Сайты ломает не блокировка, а десинк: списки пресета держат целые сети
/// Google и Cloudflare (часть — под чужими именами: Google /16 в списке
/// Discord, Cloudflare /16 в списке AnyDesk), и рецепт достаётся сайтам,
/// которые у провайдера и не закрыты, — aternos.org, translate.google.com.
/// </para>
/// <para>
/// С 27.10 — автоподбор (владелец: «прогоняем блокчек на конкретный домен и по
/// симптомам выбираем оптимальный маршрут»): проверка блокировок называет
/// симптом, <see cref="RoutePlan"/> по таблице «симптом — маршрут» — что пробовать
/// и в каком порядке, и каждый шаг пробуется вживую; берётся первый открывший.
/// </para>
/// <para>
/// Путь «напрямую» меряется честно, без перезапуска: имя на время кладётся
/// в щит (<c>runtime\desync-exclude.txt</c>), а winws2 перечитывает списки
/// сам при их изменении (документация bol-van: «перезапуск nfqws2 не нужен»).
/// Рецепты — пробным winws2 на своих портах (<see cref="RecipeTrial"/>), не трогая
/// работающий десинк. Путь через VPN — через вход проверки движка: он ведёт в туннель.
/// </para>
/// </remarks>
public static class SiteFixer
{
    /// <summary>Сколько ждать, пока winws2 перечитает щит после правки.</summary>
    private static readonly TimeSpan ShieldReload = TimeSpan.FromSeconds(2);

    /// <summary>Журнал автоподбора маршрутов («Сайт не открывается» / «Автоподбор») для отчёта.</summary>
    public static string LogPath => Path.Combine("runtime", "site-fix.log");

    private static readonly object LogGate = new();

    /// <summary>Имя из того, что вставил человек: ссылки, имени, маски вида <c>*.site.com</c>, имени с путём.</summary>
    public static string? HostOf(string input)
    {
        var text = input.Trim().Trim('"', '\'', '`');

        if (text.Length == 0)
            return null;

        // Люди копируют маски правил вроде «*.tribute.tg» из «Маршрутов» или чата:
        // как и DomainInput.Normalize, снимаем ведущие «*.» и точки у хоста до Uri.TryCreate.
        int scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            var rest = text[(scheme + 3)..].TrimStart('*', '.');
            if (rest.Length == 0)
                return null;

            text = text[..(scheme + 3)] + rest;
        }
        else
        {
            text = text.TrimStart('*', '.');
            if (text.Length == 0)
                return null;

            text = "https://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.IdnHost))
            return null;

        var host = uri.IdnHost.ToLowerInvariant().TrimEnd('.');

        return host.Contains('.') ? host : null;
    }

    /// <summary>Снимает префикс <c>www.</c> только если в остатке есть точка (чтобы <c>www.ru</c> не превращался в <c>ru</c>).</summary>
    internal static string StripWww(string host)
    {
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            var rest = host[4..];
            if (rest.Contains('.'))
                return rest;
        }

        return host;
    }

    /// <summary>Значение правила: вся зона сайта, без www.</summary>
    public static string RuleValue(string host) => "*." + StripWww(host);

    /// <param name="stepDone">Каждый опробованный шаг — сразу, как кончился: окно показывает ход, а не ждёт минуту.</param>
    /// <param name="checkResources">Проверять ли автоматически сторонние ресурсы страницы, если главная открылась как есть.</param>
    public static async Task<SiteFixResult> FixAsync(
        string input,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        IProgress<SiteFixStep>? stepDone = null,
        bool checkResources = true)
    {
        var sw = Stopwatch.StartNew();
        var result = await RunAsync(input, write: true, recipes: true, progress, cancellationToken, stepDone, checkResources: checkResources)
            .ConfigureAwait(false);
        AppendLog("fix", result, sw.ElapsedMilliseconds);
        return result;
    }

    /// <summary>
    /// Скачивает главную страницу <paramref name="input"/> и проверяет сторонние домены
    /// (скрипты, стили, картинки, фреймы) с учётом текущих правил маршрутизации.
    /// </summary>
    public static async Task<PageResourcesReport> ScanResourcesAsync(
        string input,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        int limit = PageResources.DefaultLimit)
    {
        var host = HostOf(input);
        if (host is null)
        {
            return new PageResourcesReport(
                input.Trim(), input.Trim(), [], 0, 0,
                "Не понял адрес. Укажите имя сайта, например example.com.");
        }

        Func<string, bool>? throughTunnel = null;
        int? healthPort = null;

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var (engine, _) = NetZapret.Zapret.RuleSetExpander.LoadFor(settings);
            throughTunnel = h =>
                settings.Engines.Effective(engine.Evaluate(ConnectionEvent.Describe(h)).Mode, settings.TunnelCarriesRoutes)
                == RoutingMode.Proxy;

            var state = SupervisorState.Load(SupervisorState.DefaultPath);
            if (settings.TunnelCarriesRoutes
                && state is not null
                && state.IsSupervisorAlive()
                && state.Services.Any(s => s.Name == "sing-box" && s.Health == ServiceHealth.Healthy))
            {
                healthPort = EnginePorts.CurrentHealthPort();
            }
        }
        catch (Exception)
        {
            // Без настроек или при их повреждении проверка всё равно работает,
            // просто без отметки ExpectedTunnel.
        }

        var sw = Stopwatch.StartNew();
        var session = new BlockCheck.Session(cancellationToken, healthPort);
        var report = await PageResources.ScanAsync(host, throughTunnel, progress, cancellationToken, limit, session)
            .ConfigureAwait(false);
        AppendResourceScanLog(host, report, sw.ElapsedMilliseconds);
        return report;
    }

    /// <summary>
    /// Тот же подбор, но без записи: какой путь открыл имя — в <see cref="SiteFixResult.Found"/>.
    /// </summary>
    /// <remarks>
    /// Для кнопки «Автоподбор» в окне пути маршрута (владелец 27.10: «я вижу это
    /// как кнопку автоподбор в выборе маршрута»). Записывать там должен сам маршрут,
    /// его список, а не новое правило на имя, — и только по «Готово»: окно отмечает
    /// найденный путь, человек соглашается. Щит после пробы «напрямую» поэтому
    /// возвращается всегда: отменённое окно не должно оставить имя без десинка.
    /// </remarks>
    /// <param name="recipes">Пробовать ли рецепты: у маршрутов-списков адресов своего рецепта нет.</param>
    /// <param name="list">
    /// Список маршрута: по нему — пин сервиса части (<see cref="RouteSpecialPaths.SolutionFor"/>)
    /// и имена для пина посредника; <c>null</c> — пин посредника только самому имени.
    /// </param>
    public static async Task<SiteFixResult> PickAsync(
        string host,
        bool recipes,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        IProgress<SiteFixStep>? stepDone = null,
        string? list = null,
        bool allowDns = true,
        bool allowRelay = true)
    {
        var sw = Stopwatch.StartNew();
        var result = await RunAsync(host, write: false, recipes, progress, cancellationToken, stepDone, list,
                allowDns: allowDns, allowRelay: allowRelay)
            .ConfigureAwait(false);
        AppendLog("pick", result, sw.ElapsedMilliseconds);
        return result;
    }

    /// <summary>
    /// Подбор только рецепта десинка без записи правила (окно «Добавить маршрут → Десинк»):
    /// проверяет имя (если оно сейчас идёт через VPN — мимо туннеля и без десинка),
    /// затем пробует пресет и рецепты каталога пробным <see cref="RecipeTrial"/>.
    /// </summary>
    public static async Task<SiteFixResult> PickDesyncRecipeAsync(
        string input,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        IProgress<SiteFixStep>? stepDone = null)
    {
        var sw = Stopwatch.StartNew();
        var result = await RunDesyncRecipePickAsync(input, progress, cancellationToken, stepDone)
            .ConfigureAwait(false);
        AppendLog("pick-recipe", result, sw.ElapsedMilliseconds);
        return result;
    }

    private static void AppendLog(string kind, SiteFixResult result, long? elapsedMs = null, string? fallbackHost = null)
    {
        var target = !string.IsNullOrWhiteSpace(result.Host) ? result.Host : fallbackHost;
        if (string.IsNullOrWhiteSpace(target))
            return;

        try
        {
            lock (LogGate)
            {
                using var log = new RollingLog(LogPath, maxBytes: 512 * 1024, generations: 2);
                var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                log.AppendLine($"{stamp} [{kind}] {target}{result.Outcome()}"
                    + (result.Found is { } found && result.Applied is null ? $" (найдено: {found})" : string.Empty)
                    + (result.Recipe is not null ? $", рецепт: {result.Recipe}" : string.Empty)
                    + (result.Dns is not null ? $", dns: {result.Dns}" : string.Empty)
                    + (result.PinSource is not null ? $", пин: {result.PinSource}" : string.Empty)
                    + (result.NeedsRestart ? ", нужен перезапуск" : string.Empty)
                    + (elapsedMs is { } ms ? $" ({ms} мс)" : string.Empty));

                foreach (var step in result.Steps)
                    log.AppendLine($"  {(step.Works ? "[ок]" : "[нет]")} {step.Path}: {step.Detail}");

                if (result.DebugLines is { Count: > 0 })
                {
                    foreach (var line in result.DebugLines)
                        log.AppendLine("  [отладка] " + line);
                }

                if (result.Resources is { Items.Count: > 0 } res)
                {
                    foreach (var broken in res.Broken)
                    {
                        log.AppendLine($"  [ресурс] {broken.Host} ({broken.Report.Kind}): {Said(broken.Report)}"
                            + (broken.Report.ExpectedTunnel ? " [через VPN]" : string.Empty));
                    }
                }

                if (!string.IsNullOrWhiteSpace(result.Summary))
                    log.AppendLine("  итог: " + result.Summary);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void AppendResourceScanLog(string host, PageResourcesReport report, long elapsedMs)
    {
        try
        {
            lock (LogGate)
            {
                using var log = new RollingLog(LogPath, maxBytes: 512 * 1024, generations: 2);
                var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                if (report.PageError is { Length: > 0 } err)
                {
                    log.AppendLine($"{stamp} [resources] {host} → ошибка загрузки: {err} ({elapsedMs} мс)");
                    return;
                }

                var broken = report.Broken;
                log.AppendLine($"{stamp} [resources] {host} → проверено {report.Items.Count}, проблемных {broken.Count}, пропущено трекеров {report.SkippedTrackers} ({elapsedMs} мс)");
                foreach (var item in broken)
                {
                    log.AppendLine($"  [нет] {item.Host} ({item.Report.Kind}): {Said(item.Report)}"
                        + (item.Report.ExpectedTunnel ? " [через VPN]" : string.Empty));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Подбор для приложения Telegram: путь «TG Proxy» — тем, чем ходит сам прокси.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Приложение ходит по адресам, без имени, и проба по имени ему не годится.
    /// Проверяется то, что делает прокси (<see cref="TgProxyTune"/>): переход на
    /// WebSocket к Telegram напрямую и через домены Cloudflare. Ответил хоть один
    /// путь — прокси работать будет; дальше нужен один щелчок по ссылке в Telegram.
    /// </para>
    /// <para>
    /// Сам Telegram Desktop не проверяется: собрать соединение MTProto без клиента
    /// нечем (так же и сторож прокси судит только по живости процесса). «Открывается»
    /// здесь значит «прокси дотянется до Telegram», и итог говорит это прямо.
    /// </para>
    /// </remarks>
    public static async Task<SiteFixResult> PickTelegramAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        IProgress<SiteFixStep>? stepDone = null)
    {
        var sw = Stopwatch.StartNew();
        var result = await RunPickTelegramAsync(progress, cancellationToken, stepDone).ConfigureAwait(false);
        AppendLog("pick-tg", result, sw.ElapsedMilliseconds, fallbackHost: "telegram");
        return result;
    }

    private static async Task<SiteFixResult> RunPickTelegramAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        IProgress<SiteFixStep>? stepDone)
    {
        var steps = new StepLog(stepDone);

        if (!RouteSpecialPaths.TgProxyShipped())
            return new(null, steps, null, false, "Прокси Telegram (tg-ws-proxy) нет в поставке — пробовать нечем.");

        progress?.Report("Проверяю пути прокси Telegram: прямой к DC2 и DC4 и домены Cloudflare…");

        var tuning = await TgProxyTune.RunAsync(cancellationToken);

        steps.Add(new("TG Proxy: прямой путь к DC2 и DC4", tuning.Direct,
            tuning.DirectMs is { } ms ? $"переход на WebSocket за {ms} мс" : "переход на WebSocket не ответил",
            RouteTry.TgProxy));

        steps.Add(new("TG Proxy: домены Cloudflare", tuning.Bridges.Count > 0,
            tuning.Bridges.Count > 0
                ? $"ответили {tuning.Bridges.Count} из {tuning.Tried}, первый — {tuning.Bridges[0].Domain} ({tuning.Bridges[0].Ms} мс)"
                : $"не ответил ни один из {tuning.Tried}",
            RouteTry.TgProxy));

        // Итог пригодится и прокси: он берёт рабочие домены первыми при запуске.
        if (tuning.Direct || tuning.Bridges.Count > 0)
            TgProxyTune.Save(tuning);

        if (!tuning.Direct && tuning.Bridges.Count == 0)
        {
            return new(null, steps, null, false,
                "Прокси Telegram не дотянулся ни прямым путём, ни через домены Cloudflare — остаётся VPN.",
                Advice: "Через VPN: путь «Через VPN» у «Приложения» Telegram.");
        }

        return new(null, steps, null, true,
            "Прокси Telegram дотягивается до Telegram"
            + (tuning.Direct ? " прямым путём" : $" через {tuning.Bridges[0].Domain}")
            + ". Сам Telegram Desktop не проверялся: прокси добавляется в нём один раз ссылкой с вкладки «TG Proxy».",
            Found: RoutingMode.Desync, Special: RouteSpecial.TgProxy);
    }

    private static async Task<SiteFixResult> RunAsync(
        string input,
        bool write,
        bool recipes,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        IProgress<SiteFixStep>? stepDone,
        string? list = null,
        bool checkResources = false,
        bool allowDns = true,
        bool allowRelay = true)
    {
        var host = HostOf(input);
        var steps = new StepLog(stepDone);

        if (host is null)
            return new(null, steps, null, false, "Не понял адрес. Вставьте ссылку или имя сайта, например aternos.org.");

        var state = SupervisorState.Load(SupervisorState.DefaultPath);

        if (state is null || !state.IsSupervisorAlive())
        {
            return new(host, steps, null, false,
                "Движки не запущены — проверять нечего: путь «напрямую» меряется через десинк, "
                + "путь через VPN — через туннель. Запустите движки на «Главной» и повторите.");
        }

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var (engine, _) = NetZapret.Zapret.RuleSetExpander.LoadFor(settings);
        var decision = engine.Evaluate(ConnectionEvent.Describe(host));
        var route = settings.Engines.Effective(decision.Mode, settings.TunnelCarriesRoutes);

        // «Десинк» с рецептом pass — это «напрямую»: профиль pass пропускает имя
        // мимо всего десинка. Иначе подбор пробует «напрямую» как другой путь —
        // и сравнивает путь сам с собой. 27.10 seriesgraph.com (часть «десинк, pass»):
        // «как есть» замерло на 27 380 Б, «напрямую» один раз прошло — записалось
        // «напрямую», а через минуту то же «напрямую» замерло на тех же 27 380 Б.
        if (route == RoutingMode.Desync && decision.Rule?.Recipe is { } own
            && own.Trim().Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase))
        {
            route = RoutingMode.Direct;
        }

        // Синтетическая проба каталога (например, probe.discord.media): собственной DNS-записи нет,
        // поэтому берём живой адрес родительской зоны (discord.media) и шлём probe-имя в TLS SNI,
        // как делает окно выбора рецепта (RecipeWindow.AddressForAsync). Обычные несуществующие имена
        // сюда не попадают и по-прежнему честно получают BlockKind.NoAddress.
        bool syntheticProbe = ServiceCatalog.IsSyntheticProbe(host);
        var syntheticIp = syntheticProbe
            ? await ResolveSyntheticProbeIpAsync(host, cancellationToken).ConfigureAwait(false)
            : null;

        // Как есть — она же и называет симптом.
        int? healthPort = settings.TunnelCarriesRoutes
            && state.Services.Any(s => s.Name == "sing-box" && s.Health == ServiceHealth.Healthy)
            ? EnginePorts.CurrentHealthPort()
            : null;
        var checkSession = healthPort is not null ? new BlockCheck.Session(cancellationToken, healthPort) : null;

        progress?.Report($"Проверяю {host} как есть…");
        var now = syntheticIp is not null
            ? await CheckSyntheticAsync(host, syntheticIp, throughTunnel: route == RoutingMode.Proxy, cancellationToken).ConfigureAwait(false)
            : await BlockCheck.CheckAsync(host, null, cancellationToken, throughTunnel: route == RoutingMode.Proxy, session: checkSession);
        steps.Add(new($"как есть ({Word(route)})", now.Opens, Said(now), Report: now));

        // Мёртвый пин в hosts — снять и мерить заново: пока он стоит, ни рецепт,
        // ни VPN до имени не доходят (см. DeadPin).
        if (!syntheticProbe && !now.Opens && now.Kind != BlockKind.None && !now.BehindBotWall && DeadPin(host) is { } dead)
        {
            // Подбор без записи (окно пути) hosts не трогает — только советует.
            var failed = write ? await UnpinAsync(host, dead, cancellationToken) : null;

            if (!write || failed is not null)
            {
                var stuck = PinAdvice(host, dead, failed);
                return new(host, steps, null, false, stuck, Advice: stuck);
            }

            steps.Add(new("пин в hosts", true, $"снят: {PinWho(dead)} не открывал {host}"));

            progress?.Report($"Снял пин, проверяю {host} заново…");
            checkSession = healthPort is not null ? new BlockCheck.Session(cancellationToken, healthPort) : null;
            now = await BlockCheck.CheckAsync(host, null, cancellationToken, throughTunnel: route == RoutingMode.Proxy, session: checkSession);
            steps.Add(new($"как есть без пина ({Word(route)})", now.Opens, Said(now), Report: now));

            if (now.Opens)
            {
                return new(host, steps, null, false,
                    $"Снял мёртвый пин {host} → {PinWho(dead)} в hosts — без него {host} открывается "
                    + $"({Word(route)}). Маршрут не менял.");
            }
        }

        // Разовый обрыв/таймаут на первичной пробе может выглядеть как IP-бан и увести подбор
        // мимо рецептов десинка. Подтверждаем блокировку по адресу одной повторной пробой
        // (обновляя checkSession, чтобы кэш неудачных чужих имён не отравил PageResources.ScanAsync).
        now = await ConfirmIpBlockAsync(
            now,
            ct =>
            {
                if (syntheticIp is not null)
                    return CheckSyntheticAsync(host, syntheticIp, throughTunnel: route == RoutingMode.Proxy, ct);

                checkSession = healthPort is not null ? new BlockCheck.Session(ct, healthPort) : null;
                return BlockCheck.CheckAsync(host, null, ct, throughTunnel: route == RoutingMode.Proxy, session: checkSession);
            },
            steps.Add,
            progress,
            host,
            Word(route),
            cancellationToken).ConfigureAwait(false);

        var trialCtx = new TrialContext(settings);

        if (await OursAsync(host, now, route, state, settings, steps, progress, cancellationToken, syntheticIp, syntheticProbe, trialCtx) is { } ours)
            return ours;

        bool cloudflare = CloudflareNet.Contains(now.Answered ?? now.Addresses.FirstOrDefault());

        // Пин сервиса: у части маршрутов (окно пути) ищем по её списку, а в «Сайт не открывается?»
        // (write == true, list == null) — по самому домену, чтобы Instagram/X/Discord/YouTube могли
        // починиться связкой «пин сервиса + десинк», не уезжая сразу в VPN (18.12).
        var zapretRoot = ZapretPaths.Discover()?.Root;
        string? solutionList = list;
        PinSolution? solution = list is null ? null : RouteSpecialPaths.SolutionFor(list, zapretRoot);
        if (solution is null && write && list is null && recipes && !syntheticProbe
            && RouteSpecialPaths.SolutionForHost(host, zapretRoot) is { } hostSolution)
        {
            solutionList = hostSolution.List;
            solution = hostSolution.Solution;
        }

        bool canSubnetNeighbour = !syntheticProbe && !cloudflare && write
            && System.Net.IPAddress.TryParse(now.Answered ?? now.Addresses.FirstOrDefault(), out var candidateBadIp)
            && candidateBadIp.AddressFamily == AddressFamily.InterNetwork
            && !DnsSpoof.IsPrivate(candidateBadIp)
            && !DnsSpoof.IsSinkhole(candidateBadIp)
            && !TunnelHealth.IsFakeIp(candidateBadIp);

        // Для синтетической пробы (probe.discord.media) DNS/пины в hosts бессмысленны:
        // реальные голосовые серверы выдаются под звонок, а у самой пробы нет DNS-записи.
        // Для маршрутов по IP-списку (recipes == false) и явных запретов DNS и пин посредника тоже не применимы.
        var plan = RoutePlan.For(now, route, settings.NeedsDesync, settings.TunnelCarriesRoutes,
            cloudflare: !syntheticProbe && cloudflare,
            servicePin: !syntheticProbe && solution is not null,
            relay: !syntheticProbe && allowRelay && recipes && settings.Mode != OperatingMode.ProxyStrict,
            dns: !syntheticProbe && allowDns && recipes && settings.Mode != OperatingMode.ProxyStrict,
            subnetNeighbour: canSubnetNeighbour,
            smallWindow: !syntheticProbe && settings.NeedsDesync);

        // Сайт отвечает проверкой на робота, а скриптов своей зоны у неё нет
        // или они малы для заморозки: судить не по чему. Другие пути увидели бы ту же
        // проверку, и подбор записал бы первый попавшийся — маршрут не трогаем.
        // Замёрзший скрипт проверки сюда не доходит: это уже обрыв (Stall).
        if (now.BehindBotWall)
        {
            var wall = $"{host} отвечает проверкой на робота ({Word(route)}) — саму страницу проба не видит "
                + "и судить, открывается ли сайт, ей не по чему. Маршрут не менял. Если в браузере "
                + "страница встаёт на полпути (без стилей и картинок) — поставьте маршрут руками: "
                + "«десинк» или «через VPN».";

            return new(host, steps, null, false, wall, Advice: wall);
        }

        // TLS прошёл, но сам сервер сайта молчит до первого байта или отвечает ошибкой 5xx
        // (например, Cloudflare 522/521/502/503): маршрут и VPN это не починят.
        if (now.ServerUnresponsive)
        {
            var summary = now.Data.StatusCode is { } sc
                ? $"{host} отвечает ошибкой сервера {sc} ({Word(route)}) — соединение и TLS проходят, "
                    + "неполадка на стороне самого сайта. Маршрут не менял."
                : $"{host} прошёл TLS ({Word(route)}), но сервер не ответил на HTTP-запрос — "
                    + "похоже, лежит сам сайт. Маршрут не менял.";
            var serverAdvice = "Соединение до сервера устанавливается, но сам сайт не отдаёт страницу "
                + "(возможен сбой на стороне сервера, например ошибка 522/502/503). "
                + "Смена маршрута и VPN это не починят — попробуйте позже или проверьте сайт в браузере.";

            return new(host, steps, null, false, summary, Advice: serverAdvice);
        }

        if (now.Kind == BlockKind.None)
        {
            PageResourcesReport? scanned = null;

            // В «Сайт не открывается?» человек часто вводит сайт, у которого
            // главная отвечает 200, но картинки, стили или капча лежат на другом
            // домене: проверяем 1-й уровень HTML автоматически.
            if (checkResources && !syntheticProbe)
            {
                progress?.Report($"Главная {host} открывается — проверяю сторонние ресурсы страницы…");

                scanned = await PageResources.ScanAsync(
                    host,
                    h => settings.Engines.Effective(engine.Evaluate(ConnectionEvent.Describe(h)).Mode, settings.TunnelCarriesRoutes)
                        == RoutingMode.Proxy,
                    progress,
                    cancellationToken,
                    PageResources.DefaultLimit,
                    checkSession).ConfigureAwait(false);

                if (scanned.PageError is { Length: > 0 } pageError)
                {
                    steps.Add(new("ресурсы страницы", false, $"не проверял: {pageError}"));
                }
                else if (scanned.Items.Count == 0)
                {
                    steps.Add(new("ресурсы страницы", true, scanned.SkippedTrackers > 0
                        ? $"сторонних ресурсов нет (пропущено счётчиков: {scanned.SkippedTrackers})"
                        : "сторонних ресурсов на странице нет"));
                }
                else if (scanned.HasProblems)
                {
                    var broken = scanned.Broken;
                    var verb = broken.Count % 10 == 1 && broken.Count % 100 != 11 ? "не грузится" : "не грузятся";
                    var sample = string.Join(", ", broken.Take(3).Select(b => b.Host))
                        + (broken.Count > 3 ? "…" : string.Empty);
                    steps.Add(new("ресурсы страницы", false,
                        $"{verb} {broken.Count} из {scanned.Items.Count}: {sample}"));

                    var note = "Главная страница открывается, но часть сторонних доменов не отвечает — "
                        + "из-за них сайт может грузиться без картинок, стилей или висеть. "
                        + "Нажмите «Починить» у нужного домена ниже.";

                    return new(host, steps, null, false,
                        $"{host} открывается, но {verb} {Ru.Count(broken.Count, "сторонний ресурс", "сторонних ресурса", "сторонних ресурсов")}. {note}",
                        Advice: note,
                        Resources: scanned);
                }
                else
                {
                    steps.Add(new("ресурсы страницы", true,
                        $"сторонние ресурсы доступны ({scanned.Items.Count})"));
                }
            }

            var open = plan.Advice
                ?? "Если в браузере не открывается, дело не в маршруте: попробуйте окно инкогнито "
                    + "(браузер держит старые соединения) или другой браузер.";

            return new(host, steps, null, false,
                $"{host} открывается как есть ({Word(route)}) — маршрут менять незачем. {open}",
                Advice: open,
                Resources: scanned);
        }

        // Пин — правка hosts для имени, а подбор без записи (окно пути маршрута)
        // выбирает путь всему маршруту: пину там не место.
        // Проба других DNS не действует для списков адресов (ipset: recipes == false).
        var debug = new List<string>();
        IReadOnlyList<string>? DebugSnapshot() => debug.Count > 0 ? debug : null;
        var plannedSteps = plan.Steps
            .Where(s => (recipes || s.Kind is not (RouteTry.Recipes or RouteTry.Dns))
                && (write || s.Kind is not (RouteTry.CloudflareSpare or RouteTry.SubnetNeighbour)))
            .ToList();
        SiteFixResult? deferredDnsAdvice = null;
        string? smallWindowNote = null;

        for (int stepIndex = 0; stepIndex < plannedSteps.Count; stepIndex++)
        {
            var step = plannedSteps[stepIndex];
            cancellationToken.ThrowIfCancellationRequested();

            switch (step.Kind)
            {
                case RouteTry.SmallWindow:
                {
                    if (await TrySmallWindowAsync(host, now, state, settings, steps, progress, cancellationToken, trialCtx)
                        is { } swNote)
                    {
                        smallWindowNote = swNote;
                    }
                    break;
                }

                case RouteTry.Dns:
                {
                    if (await TryDnsAsync(host, now, route, decision.Rule?.Recipe, decision.Rule?.Dns,
                        state, settings, write, recipes, steps, debug, progress, cancellationToken, trialCtx) is { } dnsResult)
                    {
                        bool unapplied = dnsResult.Applied is null && dnsResult.Found is null && dnsResult.Dns is { Length: > 0 };
                        bool hasMoreSteps = stepIndex + 1 < plannedSteps.Count;
                        if (unapplied && ShouldDeferUnappliedDns(now.Kind, hasMoreSteps))
                        {
                            deferredDnsAdvice = dnsResult;
                            break;
                        }

                        return dnsResult with { DebugLines = DebugSnapshot() };
                    }
                    break;
                }

                case RouteTry.Direct:
                {
                    progress?.Report($"Пробую {host} напрямую, без десинка…");

                    var direct = await TryShieldedAsync(host, keep: write, state, settings, cancellationToken, syntheticIp, syntheticProbe, trialCtx);
                    steps.Add(direct.Step);

                    if (!direct.Step.Works)
                        break;

                    if (!write)
                    {
                        return new(host, steps, null, false, $"{host} открывается напрямую, а десинк ему мешал.",
                            Found: RoutingMode.Direct, DebugLines: DebugSnapshot());
                    }

                    try
                    {
                        Save(host, RoutingMode.Direct);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
                    {
                        // Если rules.user.yaml не записался — откатываем живой щит, чтобы не оставлять скрытое исключение.
                        if (direct.Kept)
                        {
                            try { await ShieldNamesLiveAsync([StripWww(host)], addToShield: false, CancellationToken.None).ConfigureAwait(false); }
                            catch (Exception) { }
                        }

                        var err = "rules.user.yaml не записался: " + ex.GetBaseException().Message;
                        steps.Add(new("сохранение маршрута", false, err, RouteTry.Direct));
                        return new(host, steps, null, false,
                            $"{host} открывается напрямую, но сохранить правило не удалось: {err}",
                            Found: RoutingMode.Direct, DebugLines: DebugSnapshot());
                    }

                    var timing = direct.NeedsRestart
                        ? "заработает после перезапуска движков (домен остался в списке дыр щита или файла щита ещё нет)."
                        : "действует уже сейчас, перезапуск не нужен.";

                    return new(host, steps, RoutingMode.Direct, direct.NeedsRestart,
                        $"{host} открывается напрямую, а десинк ему мешал. Записал маршрут «напрямую» "
                        + $"для {RuleValue(host)} — {timing}",
                        Found: RoutingMode.Direct, DebugLines: DebugSnapshot());
                }

                case RouteTry.Preset or RouteTry.Recipes:
                {
                    var skipRecipe = route == RoutingMode.Desync ? decision.Rule?.Recipe : null;
                    if (await TryDesyncAsync(host, step, state, settings, steps, progress, cancellationToken,
                        skipRecipe: skipRecipe, targetIp: syntheticIp, syntheticProbe: syntheticProbe, trialCtx: trialCtx, baseline: now) is not { } desync)
                    {
                        break;
                    }

                    var opens = $"{host} открывается {(desync.Id is null ? "с десинком пресета" : $"с рецептом «{desync.Title}»")}"
                        + $" ({desync.Detail}).";
                    var title = desync.Id is null ? null : desync.Title;

                    if (!write)
                        return new(host, steps, null, true, opens, title, Found: RoutingMode.Desync, RecipeId: desync.Id, DebugLines: DebugSnapshot());

                    Save(host, RoutingMode.Desync, desync.Id);

                    return new(host, steps, RoutingMode.Desync, true,
                        opens + " Записал маршрут «десинк»"
                        + (desync.Id is null ? string.Empty : $" с этим рецептом")
                        + $" для {RuleValue(host)} — заработает после перезапуска движков.",
                        title, Found: RoutingMode.Desync, RecipeId: desync.Id, DebugLines: DebugSnapshot());
                }

                case RouteTry.CloudflareSpare:
                {
                    var knownIps = now.Addresses
                        .Concat(now.Answered is { Length: > 0 } a ? [a] : Array.Empty<string>())
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    if (await TrySpareAsync(host, knownIps, steps, progress, cancellationToken) is not { } spare)
                        break;

                    if (Pin(host, spare) is { } failed)
                    {
                        steps.Add(new("пин в hosts", false, failed, RouteTry.CloudflareSpare));
                        break;
                    }

                    return new(host, steps, null, false,
                        $"{host} на Cloudflare режут по адресу {now.Answered ?? "сайта"}, а на запасном адресе "
                        + $"Cloudflare {spare} он открывается. Прибил {host} к {spare} в hosts — с десинком, "
                        + "действует уже сейчас. Снять — на вкладке «Файл hosts».",
                        Pinned: spare, DebugLines: DebugSnapshot());
                }

                case RouteTry.SubnetNeighbour:
                {
                    var badIpText = now.Answered ?? now.Addresses.FirstOrDefault();
                    if (!System.Net.IPAddress.TryParse(badIpText, out var badIp))
                        break;

                    var skipIps = now.Addresses
                        .Concat(now.Answered is { Length: > 0 } a ? [a] : Array.Empty<string>())
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    progress?.Report($"Ищу рабочий соседний адрес для {host} в подсети {badIp}/24…");
                    var outcome = await SubnetNeighbourProbe.ProbeAsync(host, badIp, skipIps, cancellationToken).ConfigureAwait(false);
                    if (outcome.Details.Count > 0)
                        debug.AddRange(outcome.Details);

                    if (outcome.Match is not { } hit)
                    {
                        var reason = outcome.TcpAlive == 0
                            ? $"опрошено {outcome.ProbedTcp} соседей в /24 — ни один не ответил на 443"
                            : $"ответили {outcome.TcpAlive} из {outcome.ProbedTcp}, проверено {outcome.VerifiedCandidates} — подходящий сертификат не нашёлся";
                        steps.Add(new("соседи в /24", false, reason, RouteTry.SubnetNeighbour));
                        break;
                    }

                    var neighbourIp = hit.Address.ToString();
                    steps.Add(new($"соседний адрес {neighbourIp}", true,
                        $"сертификат совпал, открывается (TCP {hit.TcpElapsed.TotalMilliseconds:0} мс)", RouteTry.SubnetNeighbour));

                    if (Pin(host, neighbourIp) is { } failed)
                    {
                        steps.Add(new("пин в hosts", false, failed, RouteTry.SubnetNeighbour));
                        break;
                    }

                    return new(host, steps, null, false,
                        $"{host} режут по адресу {badIp}, а соседний адрес {neighbourIp} в той же /24 "
                        + $"предъявляет сертификат {host} и открывается. Прибил {host} к {neighbourIp} в hosts — "
                        + "с десинком, действует уже сейчас. Снять — на вкладке «Файл hosts».",
                        Pinned: neighbourIp, DebugLines: DebugSnapshot());
                }

                case RouteTry.ServicePin when solution is not null:
                {
                    if (await TryServicePinAsync(host, solution, route, decision.Rule?.Recipe, state, settings, recipes, steps, debug, progress, cancellationToken, trialCtx)
                        is not { } at)
                    {
                        break;
                    }

                    string? recipeId;
                    string? recipeTitle;
                    if (at.RecipeId is not null)
                    {
                        recipeId = at.RecipeId;
                        recipeTitle = at.RecipeTitle;
                    }
                    else if (at.UsedPresetTrial)
                    {
                        recipeId = null;
                        recipeTitle = null;
                    }
                    else if (route == RoutingMode.Desync
                        && decision.Rule?.Recipe is { Length: > 0 } currentRecipe
                        && !currentRecipe.Trim().Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase))
                    {
                        recipeId = currentRecipe.Trim();
                        recipeTitle = RecipeCatalog.Find(recipeId)?.Title ?? recipeId;
                    }
                    else
                    {
                        recipeId = null;
                        recipeTitle = null;
                    }

                    var desyncPart = recipeTitle is null ? "десинк поверх" : $"рецепт «{recipeTitle}»";

                    if (!write || solutionList is null)
                    {
                        return new(host, steps, null, true,
                            $"{at.Name} открывается на адресе самого сервиса {at.Address} (пин «{solution.Name}», {desyncPart}).",
                            Recipe: recipeTitle,
                            Found: RoutingMode.Desync,
                            RecipeId: recipeId,
                            Special: RouteSpecial.ServicePin,
                            PinSource: solution.Id,
                            DebugLines: DebugSnapshot());
                    }

                    var (pinFailed, removedShadow) = await SaveServicePinAsync(solutionList, host, solution, recipeId, cancellationToken);
                    if (pinFailed is not null)
                    {
                        steps.Add(new("пин в hosts", false, pinFailed, RouteTry.ServicePin));
                        break;
                    }

                    // Пин сервиса идёт с десинком — если имена лежали в живом щите, убираем их оттуда.
                    bool unshieldedLive = !settings.NeedsDesync
                        || await ShieldNamesLiveAsync(solution.Names, addToShield: false, cancellationToken);
                    bool needsRestart = at.RecipeId is not null || at.UsedPresetTrial
                        || route != RoutingMode.Desync || removedShadow || !unshieldedLive;
                    var timing = needsRestart ? "заработает после перезапуска движков." : "действует уже сейчас.";

                    return new(host, steps, RoutingMode.Desync, needsRestart,
                        $"{at.Name} открывается на адресе самого сервиса {at.Address} (пин «{solution.Name}», {desyncPart}). "
                        + $"Прибил адреса «{solution.Name}» в hosts и записал маршрут «пин сервиса» — {timing}",
                        Recipe: recipeTitle,
                        Found: RoutingMode.Desync,
                        RecipeId: recipeId,
                        Special: RouteSpecial.ServicePin,
                        PinSource: solution.Id,
                        DebugLines: DebugSnapshot());
                }

                case RouteTry.RelayPin:
                {
                    if (await TryRelayAsync(host, steps, progress, cancellationToken) is not { } relay)
                        break;

                    var hosts = RelayHosts(host, list, relay.Address);
                    var opens = $"{host} открывается через посредника {relay.Name} ({relay.Address}, {relay.Detail}).";

                    if (!write)
                    {
                        return new(host, steps, null, false, opens + $" Прибить имён: {hosts.Count}.",
                            Found: RoutingMode.Direct, Special: RouteSpecial.RelayPin, PinSource: relay.Id, PinHosts: hosts, DebugLines: DebugSnapshot());
                    }

                    if (SaveRelay(host, relay.Id, hosts) is { } failed)
                    {
                        steps.Add(new("пин в hosts", false, failed, RouteTry.RelayPin));
                        break;
                    }

                    // Пин посредника под десинком ломается (0/10): если десинк работает,
                    // дописываем прибитые имена прямо в живой щит и убираем из desync-keep.
                    bool shieldedLive = !settings.NeedsDesync
                        || await ShieldNamesLiveAsync(hosts.Keys, addToShield: true, cancellationToken);
                    bool needsRestart = settings.NeedsDesync && !shieldedLive;
                    var timing = needsRestart ? "заработает после перезапуска движков." : "действует уже сейчас.";

                    return new(host, steps, RoutingMode.Direct, needsRestart,
                        opens + $" Прибил {string.Join(", ", hosts.Keys)} к {relay.Address} в hosts и записал маршрут "
                        + $"«пин посредника» для {RuleValue(host)} — {timing}",
                        Found: RoutingMode.Direct, Special: RouteSpecial.RelayPin, PinSource: relay.Id, PinHosts: hosts, DebugLines: DebugSnapshot());
                }

                case RouteTry.Vpn:
                {
                    progress?.Report($"Пробую {host} через VPN…");

                    var vpn = await ThroughTunnelAsync(host, now.Kind, cancellationToken, syntheticIp, syntheticProbe);
                    steps.Add(vpn);

                    if (!vpn.Works)
                        break;

                    if (!write)
                        return new(host, steps, null, true, $"{host} открывается через VPN.", Found: RoutingMode.Proxy, DebugLines: DebugSnapshot());

                    Save(host, RoutingMode.Proxy);

                    return new(host, steps, RoutingMode.Proxy, true, ViaVpnSummary(host, steps), Found: RoutingMode.Proxy, DebugLines: DebugSnapshot());
                }
            }
        }

        if (deferredDnsAdvice is not null)
            return deferredDnsAdvice with { DebugLines = DebugSnapshot() };

        var tried = string.Join("; ", steps.Select(s => $"{s.Path} — {s.Detail}"));
        var advice = smallWindowNote
            ?? plan.Advice
            ?? (settings.TunnelCarriesRoutes ? "Возможно, лежит сам сайт." : "Включите туннель — через VPN он, возможно, откроется.");

        var notOpenedPrefix = smallWindowNote is not null
            ? $"{host} не удалось открыть постоянным маршрутом без малого окна ({tried}), но {smallWindowNote}"
            : $"{host} не открылся ни одним путём ({tried}). Маршрут не менял. {advice}";

        return new(host, steps, null, false,
            notOpenedPrefix,
            Advice: advice,
            DebugLines: debug.Count > 0 ? debug : null);
    }

    /// <summary>Опробованные шаги — и каждый новый сразу наружу (<c>stepDone</c>).</summary>
    private sealed class StepLog(IProgress<SiteFixStep>? done) : List<SiteFixStep>
    {
        public new void Add(SiteFixStep step)
        {
            base.Add(step);
            done?.Report(step);
        }
    }

    /// <summary>Сколько рецептов пробовать за один подбор.</summary>
    /// <remarks>
    /// Неработающий рецепт стоит срока рукопожатия — четыре секунды — и подъёма
    /// winws2; восемь — около минуты. Порядок задан по симптому (<see cref="RoutePlan"/>),
    /// так что вероятные идут первыми.
    /// </remarks>
    public const int RecipeBudget = 8;

    /// <summary>Максимум новых адресов от других DNS или пина сервиса, на которых пробуем связку с рецептами десинка.</summary>
    private const int MaxComboCandidates = 2;

    /// <summary>Сколько рецептов каталога пробовать на одном новом адресе (связка «другой DNS / пин + десинк»).</summary>
    private const int ComboRecipeBudget = 4;

    /// <summary>Вердикт словами — с адресом, на котором он получен.</summary>
    /// <remarks>
    /// Адрес — один раз: «почему» обычно уже называет его с портом, и строка
    /// подбора выходила «DPI по TLS, 31.25.239.132: …, 31.25.239.132:443, 0,2 с».
    /// </remarks>
    private static string Said(TargetReport report)
    {
        var why = !report.Opens ? report.Why : null;
        var answered = report.Answered is { } a && (why is null || !why.Contains(a, StringComparison.Ordinal))
            ? $", {a}"
            : string.Empty;

        return report.Describe() + answered + (why is not null ? $": {why}" : string.Empty);
    }

    /// <summary>
    /// Можно ли пробовать десинк пробным winws2; нельзя — почему.
    /// </summary>
    public static string? WhyNoTrial(SupervisorState state, bool elevated) =>
        !elevated
            ? "не пробовал: пробному winws2 нужны права администратора — запустите nz из терминала администратора"
            : state.Services.FirstOrDefault(s => s.Name == "winws2") is not { } winws
                ? "не пробовал: десинк не запущен"
                : !winws.KeepsProbesOut
                    ? "не пробовал: десинк запущен без портов пробы — перезапустите движки новой сборкой "
                        + "(или у пресета свой фильтр перехвата файлом)"
                    : null;

    private static async Task<SiteFixResult> RunDesyncRecipePickAsync(
        string input,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        IProgress<SiteFixStep>? stepDone)
    {
        var host = HostOf(input);
        var steps = new StepLog(stepDone);

        if (host is null)
            return new(null, steps, null, false, "Не понял адрес. Впишите имя сайта, например example.com.");

        // Подбор рецептов по --hostlist работает только для доменных имён, не для голых IP.
        if (System.Net.IPAddress.TryParse(host, out _))
        {
            return new(host, steps, null, false,
                $"Подбор рецепта десинка работает только для доменных имён (SNI), а не для IP-адреса {host}.",
                Advice: "Укажите домен сайта вместо IP или добавьте маршрут по адресу без рецепта.");
        }

        var state = SupervisorState.Load(SupervisorState.DefaultPath);

        if (state is null || !state.IsSupervisorAlive())
        {
            return new(host, steps, null, false,
                "Движки не запущены — проверить рецепты десинка не на чем. Запустите движки на «Главной» и повторите.");
        }

        if (WhyNoTrial(state, Environment.IsPrivilegedProcess) is { } whyNoTrial)
        {
            var reason = char.ToUpperInvariant(whyNoTrial[0]) + whyNoTrial[1..] + ".";
            return new(host, steps, null, false, reason,
                Advice: "Подбор рецептов работает, когда запущен десинк (режим «Десинк» или «Гибрид»).");
        }

        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var (engine, _) = NetZapret.Zapret.RuleSetExpander.LoadFor(settings);
        var decision = engine.Evaluate(ConnectionEvent.Describe(host));
        var route = settings.Engines.Effective(decision.Mode, settings.TunnelCarriesRoutes);

        if (route == RoutingMode.Desync && decision.Rule?.Recipe is { } own
            && own.Trim().Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase))
        {
            route = RoutingMode.Direct;
        }

        bool syntheticProbe = ServiceCatalog.IsSyntheticProbe(host);
        var syntheticIp = syntheticProbe
            ? await ResolveSyntheticProbeIpAsync(host, cancellationToken).ConfigureAwait(false)
            : null;

        // Если сайт сейчас идёт через VPN, обычная проба уйдёт в туннель и ничего не скажет
        // о блокировке провайдера — проверяем напрямую мимо туннеля и без десинка.
        bool aroundTunnel = route == RoutingMode.Proxy;
        int? healthPort = !aroundTunnel && settings.TunnelCarriesRoutes
            && state.Services.Any(s => s.Name == "sing-box" && s.Health == ServiceHealth.Healthy)
            ? EnginePorts.CurrentHealthPort()
            : null;
        // Общая сессия на серию проб мимо VPN кэширует DoH, чтобы 1 пресет + 8 рецептов
        // не ходили в DoH 9 раз и мерили один и тот же адрес CDN.
        var aroundSession = aroundTunnel ? new BlockCheck.Session(cancellationToken) : null;
        TargetReport now;

        if (aroundTunnel)
        {
            progress?.Report($"Проверяю {host} мимо VPN и без десинка…");
            now = syntheticIp is not null
                ? await ProbeSyntheticAroundTunnelWithClassifyAsync(host, syntheticIp, cancellationToken).ConfigureAwait(false)
                : await ProbeAroundTunnelWithClassifyAsync(host, cancellationToken, aroundSession).ConfigureAwait(false);
            steps.Add(new("без десинка (мимо VPN)", now.Opens, Said(now), Report: now));
        }
        else
        {
            var checkSession = healthPort is not null ? new BlockCheck.Session(cancellationToken, healthPort) : null;

            progress?.Report($"Проверяю {host} как есть…");
            now = syntheticIp is not null
                ? await CheckSyntheticAsync(host, syntheticIp, throughTunnel: false, cancellationToken).ConfigureAwait(false)
                : await BlockCheck.CheckAsync(host, null, cancellationToken, throughTunnel: false, session: checkSession).ConfigureAwait(false);
            steps.Add(new($"как есть ({Word(route)})", now.Opens, Said(now), Report: now));
        }

        if (!syntheticProbe && !now.Opens && now.Kind != BlockKind.None && !now.BehindBotWall && DeadPin(host) is { } dead)
        {
            var stuck = PinAdvice(host, dead, failed: null);
            return new(host, steps, null, false, stuck, Advice: stuck);
        }

        now = await ConfirmIpBlockAsync(
            now,
            ct => syntheticIp is not null
                ? (aroundTunnel
                    ? ProbeSyntheticAroundTunnelWithClassifyAsync(host, syntheticIp, ct)
                    : CheckSyntheticAsync(host, syntheticIp, throughTunnel: false, ct))
                : (aroundTunnel
                    ? ProbeAroundTunnelWithClassifyAsync(host, ct)
                    : BlockCheck.CheckAsync(host, null, ct, throughTunnel: false,
                        session: healthPort is not null ? new BlockCheck.Session(ct, healthPort) : null)),
            steps.Add,
            progress,
            host,
            aroundTunnel ? "мимо VPN" : Word(route),
            cancellationToken).ConfigureAwait(false);

        var trialCtx = new TrialContext(settings);

        if (!aroundTunnel && await OursAsync(host, now, route, state, settings, steps, progress, cancellationToken, syntheticIp, syntheticProbe, trialCtx).ConfigureAwait(false) is { } ours)
            return ours;

        if (now.BehindBotWall)
        {
            var wall = $"{host} отвечает проверкой на робота — саму страницу проба не видит и не может отличить рабочий рецепт.";
            return new(host, steps, null, false, wall,
                Advice: "Выберите рецепт вручную (например, «По пресету» или из списка) и проверьте сайт в браузере.");
        }

        if (now.ServerUnresponsive)
        {
            var msg = now.Data.StatusCode is { } sc
                ? $"{host} отвечает ошибкой сервера ({sc}) — соединение и TLS проходят, рецепт десинка тут не поможет."
                : $"{host} прошёл TLS, но сервер не ответил на HTTP-запрос — похоже, лежит сам сайт, рецепт десинка тут не поможет.";
            return new(host, steps, null, false, msg,
                Advice: "Соединение и TLS проходят, неполадка на стороне самого сайта — попробуйте позже или проверьте сайт в браузере.");
        }

        if (now.Kind == BlockKind.None)
        {
            if (!aroundTunnel && route == RoutingMode.Desync)
            {
                var currentRecipe = decision.Rule?.Recipe?.Trim();
                if (!string.IsNullOrEmpty(currentRecipe)
                    && !currentRecipe.Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase))
                {
                    var title = RecipeCatalog.Find(currentRecipe)?.Title ?? currentRecipe;
                    return new(host, steps, null, false,
                        $"{host} уже открывается с рецептом «{title}».",
                        Recipe: title,
                        Found: RoutingMode.Desync,
                        RecipeId: currentRecipe);
                }

                return new(host, steps, null, false,
                    $"{host} уже открывается с десинком пресета — отдельный рецепт не нужен.",
                    Found: RoutingMode.Desync);
            }

            return new(host, steps, null, false,
                $"{host} открывается напрямую и без десинка — рецепт ему не нужен.",
                Advice: "Можно переключить путь на «Напрямую» или оставить «Десинк» по пресету.",
                Found: RoutingMode.Direct);
        }

        if (IsIpBlock(now.Kind))
        {
            string? swNote = null;
            if (now.Kind == BlockKind.TlsByAddress && settings.NeedsDesync)
            {
                swNote = await TrySmallWindowAsync(host, now, state, settings, steps, progress, cancellationToken, trialCtx)
                    .ConfigureAwait(false);
            }

            DnsProbeOutcome? dnsOutcome = null;
            List<string>? debug = null;

            // При блокировке по адресу сначала проверяем, дают ли другие DNS другие IP:
            // только если другие DNS не помогли, советуем VPN без перебора рецептов десинка.
            if (!syntheticProbe && settings.Mode != OperatingMode.ProxyStrict && !HasEnabledHostsPin(host))
            {
                progress?.Report($"Блокировка по адресу — проверяю, дают ли другие DNS другие IP для {host}…");

                var deadIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var addr in now.Addresses)
                    deadIps.Add(addr);
                if (!string.IsNullOrWhiteSpace(now.Answered))
                    deadIps.Add(now.Answered);

                if (!aroundTunnel)
                {
                    try
                    {
                        foreach (var addr in await System.Net.Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false))
                            deadIps.Add(addr.ToString());
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                    }
                }

                dnsOutcome = await DnsRouteProbe.ProbeAsync(
                    host,
                    now.Kind,
                    deadIps,
                    settings,
                    aroundTunnel ? RoutingMode.Desync : route,
                    null,
                    cancellationToken,
                    decision.Rule?.Dns).ConfigureAwait(false);

                if (dnsOutcome.Details is { Count: > 0 })
                    debug = [.. dnsOutcome.Details];

                RecordIpBlockDnsStep(dnsOutcome, steps.Add);
            }

            var ipResult = BuildIpBlockRecipePickResult(host, now, settings, dnsOutcome, steps, debug);
            if (swNote is not null && ipResult.Dns is null)
            {
                return ipResult with
                {
                    Summary = $"{host}: это не жёсткий бан IP, а фильтр по ответу TLS (16 03 03) — {swNote}",
                    Advice = swNote,
                };
            }

            return ipResult;
        }

        if (now.Kind is BlockKind.GeoBlock or BlockKind.Forbidden)
        {
            return new(host, steps, null, false,
                $"{host} отвечает отказом ({Said(now)}) — десинк страну не меняет.",
                Advice: "Выберите путь «Через VPN» или пин посредника в «Маршрутах».");
        }

        if (now.Kind is not (BlockKind.TlsDpi or BlockKind.Stall or BlockKind.Throttled or BlockKind.TlsWhiteOnly or BlockKind.LongHello))
        {
            var remedy = now.Remedy();
            return new(host, steps, null, false,
                $"Рецепт десинка тут не поможет: {remedy}.",
                Advice: remedy);
        }

        // Если сайт уже идёт под десинком и рвётся на рукопожатии / первых байтах —
        // сначала проверим, не мешает ли ему сам десинк (как в общем подборе RoutePlan).
        if (!aroundTunnel && route == RoutingMode.Desync && now.Kind is BlockKind.TlsDpi or BlockKind.Stall or BlockKind.Throttled)
        {
            progress?.Report($"Пробую {host} напрямую, без десинка…");
            var direct = await TryShieldedAsync(host, keep: false, state, settings, cancellationToken, syntheticIp, syntheticProbe, trialCtx).ConfigureAwait(false);
            steps.Add(direct.Step);

            if (direct.Step.Works)
            {
                return new(host, steps, null, false,
                    $"{host} открывается напрямую, а десинк ему мешал — рецепт не нужен.",
                    Advice: "Переключите путь на «Напрямую» — без десинка сайт работает сам.",
                    Found: RoutingMode.Direct);
            }
        }

        // Если сайт ещё не на десинке, сначала проверим, справится ли сам пресет целиком.
        if (aroundTunnel || route != RoutingMode.Desync)
        {
            var presetStep = new RoutePlanStep(RouteTry.Preset, [], "десинк пресета");
            if (await TryDesyncAsync(host, presetStep, state, settings, steps, progress, cancellationToken, aroundTunnel,
                targetIp: syntheticIp, syntheticProbe: syntheticProbe, trialCtx: trialCtx, aroundSession: aroundSession, baseline: now).ConfigureAwait(false) is { } presetOk)
            {
                return new(host, steps, null, true,
                    $"{host} открывается с десинком пресета ({presetOk.Detail}) — отдельный рецепт не нужен.",
                    Found: RoutingMode.Desync);
            }
        }

        // На LongHello режут длину приветствия браузера, а не SNI: отдельного рецепта каталога
        // под это нет (как и в RoutePlan.For), поэтому 8 рецептов WhiteNameOrder гонять бессмысленно.
        if (now.Kind == BlockKind.LongHello)
        {
            return new(host, steps, null, false,
                $"{host} режут по длине приветствия браузера (постквантовый ключ) — отдельные рецепты каталога это не лечат.",
                Advice: "Попробуйте путь «Через VPN» или подберите запасной адрес / пин в «Маршрутах».");
        }

        var recipeOrder = now.Kind == BlockKind.TlsDpi
            ? RoutePlan.ClientHelloOrder
            : RoutePlan.WhiteNameOrder;
        var recipesStep = new RoutePlanStep(RouteTry.Recipes, recipeOrder, "подбор рецепта десинка");
        var skipRecipe = !aroundTunnel && route == RoutingMode.Desync ? decision.Rule?.Recipe : null;

        if (await TryDesyncAsync(host, recipesStep, state, settings, steps, progress, cancellationToken, aroundTunnel, skipRecipe,
            targetIp: syntheticIp, syntheticProbe: syntheticProbe, trialCtx: trialCtx, aroundSession: aroundSession, baseline: now).ConfigureAwait(false) is { } found)
        {
            return new(host, steps, null, true,
                $"{host} открывается с рецептом «{found.Title}» ({found.Detail}).",
                Recipe: found.Title,
                Found: RoutingMode.Desync,
                RecipeId: found.Id);
        }

        return new(host, steps, null, false,
            $"{host} не открылся ни с одним из опробованных рецептов десинка.",
            Advice: "Попробуйте путь «Через VPN» или подберите пин в «Маршрутах».");
    }

    /// <summary>Пауза перед подтверждающей перепроверкой первичной блокировки по адресу.</summary>
    internal static readonly TimeSpan IpBlockRecheckDelay = TimeSpan.FromMilliseconds(1500);

    /// <summary>Признак блокировки по IP-адресу или порту 443, при которой десинк на том же IP бессмыслен.</summary>
    internal static bool IsIpBlock(BlockKind kind) =>
        kind is BlockKind.TlsByAddress or BlockKind.Full or BlockKind.HttpsPort;

    /// <summary>
    /// Подтверждает первичный вердикт блокировки по IP одной повторной пробой после короткой паузы,
    /// чтобы разовый сетевой таймаут не увёл подбор мимо рецептов десинка.
    /// </summary>
    internal static async Task<TargetReport> ConfirmIpBlockAsync(
        TargetReport primary,
        Func<CancellationToken, Task<TargetReport>> recheckAsync,
        Action<SiteFixStep> addStep,
        IProgress<string>? progress,
        string host,
        string label,
        CancellationToken cancellationToken,
        TimeSpan? delay = null)
    {
        if (primary.Opens || primary.BehindBotWall || primary.ServerUnresponsive || !IsIpBlock(primary.Kind))
            return primary;

        progress?.Report($"Похоже на блокировку по адресу — перепроверяю {host}…");
        var wait = delay ?? IpBlockRecheckDelay;
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);

        var second = await recheckAsync(cancellationToken).ConfigureAwait(false);
        var detail = IsIpBlock(second.Kind)
            ? $"подтверждено: {Said(second)}"
            : Said(second);
        addStep(new($"перепроверка ({label})", second.Opens, detail, Report: second));
        return second;
    }

    // Прямой DoH-клиент мимо системного прокси Windows: мёртвый прокси ОС не должен ломать
    // разрешение родительской зоны для синтетической пробы probe.discord.media (как в NZ-1A360B).
    private static readonly HttpClient SyntheticDohHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = TimeSpan.FromSeconds(4),
    };

    /// <summary>
    /// Разрешает живой IP ближайшей родительской зоны для синтетической пробы каталога
    /// (например, <c>discord.media</c> для <c>probe.discord.media</c>); для обычных имён возвращает <c>null</c>.
    /// </summary>
    internal static async Task<System.Net.IPAddress?> ResolveSyntheticProbeIpAsync(
        string host,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<System.Net.IPAddress[]>>? dnsResolve = null,
        Func<string, CancellationToken, Task<string?>>? dohResolve = null)
    {
        if (!ServiceCatalog.IsSyntheticProbe(host))
            return null;

        foreach (var parentZone in HostNames.ZoneChain(host).Skip(1))
        {
            System.Net.IPAddress? address = null;

            try
            {
                var found = dnsResolve is not null
                    ? await dnsResolve(parentZone, cancellationToken).ConfigureAwait(false)
                    : await System.Net.Dns.GetHostAddressesAsync(parentZone, cancellationToken).ConfigureAwait(false);

                address = found.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? found.FirstOrDefault();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }

            if (address is null || TunnelHealth.IsFakeIp(address))
            {
                try
                {
                    var honest = dohResolve is not null
                        ? await dohResolve(parentZone, cancellationToken).ConfigureAwait(false)
                        : await DohResolver.ResolveAsync(parentZone, SyntheticDohHttp, cancellationToken).ConfigureAwait(false);

                    address = honest is not null && System.Net.IPAddress.TryParse(honest, out var parsed)
                        ? parsed
                        : null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    address = null;
                }
            }

            if (address is not null && !TunnelHealth.IsFakeIp(address))
                return address;
        }

        return null;
    }

    /// <summary>
    /// Для синтетической пробы вроде <c>probe.discord.media</c> ответ HTTP 403 или страница проверки
    /// от Cloudflare поверх валидного TLS (<c>*.discord.media</c>) без геоотказа означает, что DPI пройден:
    /// на выдуманном поддомене реальной веб-страницы нет (замер 20.12: 162.159.137.234 → 403 Attention Required).
    /// </summary>
    internal static TargetReport NormalizeSyntheticProbeReport(TargetReport report)
    {
        if (report.Kind == BlockKind.Forbidden && report.Data.Ok && !report.Data.Refused)
        {
            return report with
            {
                Kind = BlockKind.None,
                Data = report.Data with
                {
                    Forbidden = false,
                    Detail = $"TLS и HTTP прошли (ответ {report.Data.StatusCode}, {report.Data.Received} Б)",
                },
            };
        }

        if (report.BehindBotWall && report.Data.Ok && !report.Data.Refused)
        {
            return report with
            {
                Data = report.Data with
                {
                    BotWall = false,
                    Detail = $"TLS и HTTP прошли (ответ {report.Data.StatusCode}, {report.Data.Received} Б)",
                },
            };
        }

        return report;
    }

    private static async Task<TargetReport> CheckSyntheticAsync(
        string host,
        System.Net.IPAddress targetIp,
        bool throughTunnel,
        CancellationToken cancellationToken)
    {
        if (throughTunnel)
            return await ProbeSyntheticThroughTunnelAsync(host, targetIp, cancellationToken).ConfigureAwait(false);

        var report = NormalizeSyntheticProbeReport(
            await BlockCheck.CheckAtAsync(host, targetIp, cancellationToken).ConfigureAwait(false));

        return await RefineSyntheticTlsAsync(report, targetIp, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<TargetReport> ProbeSyntheticAroundTunnelWithClassifyAsync(
        string host,
        System.Net.IPAddress targetIp,
        CancellationToken cancellationToken)
    {
        var report = NormalizeSyntheticProbeReport(
            await BlockCheck.TrialAtAsync(host, targetIp, cancellationToken).ConfigureAwait(false));

        return await RefineSyntheticTlsAsync(report, targetIp, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<TargetReport> RefineSyntheticTlsAsync(
        TargetReport report,
        System.Net.IPAddress targetIp,
        CancellationToken cancellationToken)
    {
        if (report.Kind != BlockKind.TlsDpi)
            return report;

        var (refinedKind, refinedDetail) = await BlockCheck.ClassifyTlsAtAsync(targetIp, cancellationToken).ConfigureAwait(false);
        if (refinedKind == BlockKind.TlsDpi)
            return report;

        return report with
        {
            Kind = refinedKind,
            Tls = report.Tls with { Detail = refinedDetail },
        };
    }

    private static async Task<TargetReport> ProbeSyntheticThroughTunnelAsync(
        string host,
        System.Net.IPAddress targetIp,
        CancellationToken cancellationToken)
    {
        var probe = await ProbeViaHealthProxyAtIpAsync(host, targetIp, cancellationToken).ConfigureAwait(false);
        var ipText = targetIp.ToString();

        if (!probe.Connected)
        {
            return new TargetReport
            {
                Host = host,
                Tcp = new ProbeOutcome { Ok = false, Elapsed = probe.Elapsed, Detail = probe.Error ?? "туннель не подключился" },
                Tls = new ProbeOutcome { Ok = false },
                Http = new ProbeOutcome { Ok = false },
                Data = new ProbeOutcome { Ok = false },
                Kind = BlockKind.TunnelFailed,
                Addresses = [ipText],
                Tunnelled = true,
                ExpectedTunnel = true,
            };
        }

        if (!probe.TlsOk)
        {
            return new TargetReport
            {
                Host = host,
                Tcp = new ProbeOutcome { Ok = true, Elapsed = probe.Elapsed },
                Tls = new ProbeOutcome { Ok = false, Elapsed = probe.Elapsed, Detail = probe.Error ?? "ошибка TLS через туннель" },
                Http = new ProbeOutcome { Ok = false },
                Data = new ProbeOutcome { Ok = false },
                Kind = BlockKind.TunnelFailed,
                Addresses = [ipText],
                Answered = ipText,
                Tunnelled = true,
                ExpectedTunnel = true,
            };
        }

        if (probe.StatusCode <= 0)
        {
            return new TargetReport
            {
                Host = host,
                Tcp = new ProbeOutcome { Ok = true, Elapsed = probe.Elapsed },
                Tls = new ProbeOutcome { Ok = true, Elapsed = probe.Elapsed },
                Http = new ProbeOutcome { Ok = false },
                Data = new ProbeOutcome { Ok = false, Started = probe.Bytes > 0, Elapsed = probe.Elapsed, Detail = probe.Error ?? "нет HTTP-ответа через туннель" },
                Kind = BlockKind.TunnelFailed,
                Addresses = [ipText],
                Answered = ipText,
                Tunnelled = true,
                ExpectedTunnel = true,
            };
        }

        var geoRefusal = BlockCheck.DetectGeoRefusal(probe.StatusCode, probe.Location, probe.BodyPrefix);
        bool opens = probe.StatusCode < 500 && probe.StatusCode != 451 && geoRefusal is null;

        return new TargetReport
        {
            Host = host,
            Tcp = new ProbeOutcome { Ok = true, Elapsed = probe.Elapsed },
            Tls = new ProbeOutcome { Ok = true, Elapsed = probe.Elapsed },
            Http = new ProbeOutcome { Ok = false },
            Data = new ProbeOutcome
            {
                Ok = opens,
                Refused = geoRefusal is not null || probe.StatusCode == 451,
                Elapsed = probe.Elapsed,
                StatusCode = probe.StatusCode,
                Received = probe.Bytes,
                Detail = geoRefusal ?? $"TLS и HTTP через туннель (ответ {probe.StatusCode}, {probe.Bytes} Б)",
            },
            Kind = opens ? BlockKind.None : (geoRefusal is not null || probe.StatusCode == 451 ? BlockKind.GeoBlock : BlockKind.TunnelFailed),
            Addresses = [ipText],
            Answered = ipText,
            Tunnelled = true,
            ExpectedTunnel = true,
        };
    }

    private static async Task<TargetReport> ProbeAroundTunnelWithClassifyAsync(
        string host,
        CancellationToken cancellationToken,
        BlockCheck.Session? session = null)
    {
        var report = await BlockCheck.ProbeAroundTunnelAsync(host, null, desync: false, cancellationToken, session).ConfigureAwait(false);

        // ProbeAroundTunnelAsync не запускает NamesAsync, поэтому при TlsDpi дополнительно
        // отличаем блок по адресу / белый список / длинное приветствие, чтобы не гонять 8 рецептов впустую.
        if (report.Kind == BlockKind.TlsDpi && System.Net.IPAddress.TryParse(report.Answered, out var probedIp))
        {
            var (refinedKind, refinedDetail) = await BlockCheck.ClassifyTlsAtAsync(probedIp, cancellationToken).ConfigureAwait(false);
            if (refinedKind != BlockKind.TlsDpi)
            {
                report = report with
                {
                    Kind = refinedKind,
                    Tls = report.Tls with { Detail = refinedDetail },
                };
            }
        }

        // Нейросети, закрытые по стране (Gemini и др.), на прямом адресе без пина не считаются
        // открывшимися даже при 200 OK на GET /, иначе подбор рецептов советует «Напрямую».
        if (report.Kind == BlockKind.None && CountryClosed.Covers(host) && !HasEnabledHostsPin(host))
        {
            report = report with
            {
                Kind = BlockKind.GeoBlock,
                PinFirst = true,
                Data = report.Data with
                {
                    Detail = "закрыт для России по стране (по списку): страница может открыться, "
                        + "а отказ придёт на запрос",
                },
            };
        }

        return report;
    }

    private static bool HasEnabledHostsPin(string host)
    {
        try
        {
            return HostsEditor.Parse().Any(e => e.Enabled
                && e.Names.Any(n => string.Equals(n, host, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static void RecordIpBlockDnsStep(DnsProbeOutcome outcome, Action<SiteFixStep> addStep)
    {
        if (outcome.Match is { } match)
        {
            addStep(new($"DNS {match.Label}", true, $"даёт другой адрес {match.Address} — {Said(match.Report)}", RouteTry.Dns));
            return;
        }

        if (outcome.DesyncCandidates is { Count: > 0 } candidates)
        {
            var first = candidates[0];
            addStep(new($"DNS {first.Label}", true,
                $"даёт другой адрес {first.Address} (отвечает по TCP — можно пробовать с десинком)", RouteTry.Dns));
            return;
        }

        var reason = outcome.CandidatesQueried == 0
            ? "нет других резолверов для проверки"
            : outcome.NewAddressesTried == 0
                ? $"опрошено {outcome.CandidatesQueried} — все дали те же адреса"
                : $"проверено новых адресов: {outcome.NewAddressesTried} — ни один не открыл";
        addStep(new("другой DNS", false, reason, RouteTry.Dns));
    }

    /// <summary>
    /// Формирует итог подбора рецепта при подтверждённом IP-бане с учётом пробы других DNS:
    /// если другой DNS дал рабочий или TCP-живой адрес, советует DNS / «Автоподбор», а не VPN;
    /// если другие DNS не помогли — советует VPN без перебора рецептов.
    /// </summary>
    internal static SiteFixResult BuildIpBlockRecipePickResult(
        string host,
        TargetReport now,
        AppSettings settings,
        DnsProbeOutcome? dnsOutcome,
        IReadOnlyList<SiteFixStep> steps,
        IReadOnlyList<string>? debug = null)
    {
        if (dnsOutcome?.Match is { } match)
        {
            var advice = CanApplyRouteDns(settings)
                ? $"Запустите «Автоподбор» для {host} или задайте точечный DNS «{match.Label}» — VPN не нужен."
                : WhyNoRouteDns(settings, match.Label);

            return new(host, steps, null, false,
                $"{host} режут по текущему адресу ({Said(now)}), но другой DNS «{match.Label}» даёт другой адрес ({match.Address}), и на нём сайт открывается.",
                Advice: advice,
                Dns: match.RuleDns,
                DnsLabel: match.Label,
                DebugLines: debug);
        }

        if (dnsOutcome?.DesyncCandidates is { Count: > 0 } candidates)
        {
            var first = candidates[0];
            var advice = CanApplyRouteDns(settings)
                ? $"Запустите «Автоподбор» в «Маршрутах» или «Сайт не открывается?» — он проверит связку DNS «{first.Label}» + рецепт десинка без VPN."
                : WhyNoRouteDns(settings, first.Label);

            return new(host, steps, null, false,
                $"{host} режут по текущему адресу ({Said(now)}), но другой DNS «{first.Label}» даёт другой адрес ({first.Address}), отвечающий по TCP — может открыться связкой с десинком.",
                Advice: advice,
                Dns: first.RuleDns,
                DnsLabel: first.Label,
                DebugLines: debug);
        }

        var summary = dnsOutcome is not null
            ? $"{host} режут по адресу ({Said(now)}), а другие DNS-резолверы не дали рабочего адреса — десинк это не снимет."
            : $"{host} режут по адресу ({Said(now)}) — десинк это не снимет.";

        return new(host, steps, null, false,
            summary,
            Advice: "Выберите путь «Через VPN» (рецепты десинка на заблокированном IP не помогут) или подберите запасной адрес / пин в «Маршрутах».",
            DebugLines: debug);
    }

    /// <summary>
    /// Отбирает годные рецепты для пробы: отбрасывает уже не сработавший текущий рецепт правила
    /// до ограничения <paramref name="budget"/>, чтобы не тратить время и слот бюджета впустую.
    /// </summary>
    internal static IReadOnlyList<CatalogRecipe> SelectRecipesToTry(
        IReadOnlyList<string> recipeIds,
        string? skipRecipe,
        Func<CatalogRecipe, bool>? isRunnable = null,
        int budget = RecipeBudget)
    {
        var skip = string.IsNullOrWhiteSpace(skipRecipe) ? null : skipRecipe.Trim();
        return recipeIds
            .Select(RecipeCatalog.Find)
            .OfType<CatalogRecipe>()
            .Where(r => skip is null || !r.Id.Equals(skip, StringComparison.OrdinalIgnoreCase))
            .Where(r => isRunnable is null || isRunnable(r))
            .Take(budget)
            .ToList();
    }

    /// <summary>
    /// Кэш пресета, Lua-модулей, зон пресета и признака неисправного пробного winws2
    /// на один прогон <see cref="SiteFixer"/>: избавляет от 2–7 повторных чтений пресета
    /// и 37-тысячных списков с диска и повторных 6-секундных попыток запуска сломанного winws2.
    /// </summary>
    private sealed class TrialContext(AppSettings settings)
    {
        private bool _loaded;
        private ZapretPaths? _paths;
        private ZapretPreset? _preset;
        private IReadOnlyDictionary<string, string>? _providers;
        private PresetZones? _zones;

        public string? TrialBrokenReason { get; set; }

        public bool TryLoad(out ZapretPaths paths, out ZapretPreset preset, out IReadOnlyDictionary<string, string>? providers)
        {
            if (!_loaded)
            {
                _loaded = true;
                _paths = ZapretPaths.Discover();
                var presetPath = settings.PresetName is { } name ? ZapretPaths.FindPreset(name) : null;

                if (_paths is not null && presetPath is not null)
                {
                    try
                    {
                        _providers = LuaModules.Providers(LuaModules.Scan(_paths.LuaDirectory));
                    }
                    catch (Exception)
                    {
                        // Не прочиталось — годность рецептов не проверить; winws2 скажет сам.
                    }

                    var loaded = AddressSectionsOff.Strip(new PresetReader().Load(presetPath), AddressSectionsOff.Read(), out _);
                    loaded = YoutubeAddon.Apply(loaded, settings.Youtube, _paths.Root, _providers);
                    _preset = DiscordAddon.Apply(loaded, settings.Discord, _paths.Root, _providers);
                }
            }

            paths = _paths!;
            preset = _preset!;
            providers = _providers;
            return _paths is not null && _preset is not null;
        }

        public PresetZones GetZones()
        {
            if (_zones is null && TryLoad(out var paths, out var preset, out _))
                _zones = PresetZones.Build(preset, paths.Root);

            return _zones!;
        }
    }

    /// <summary>
    /// Признак того, что поддельный пакет рецепта долетел до самого сервера, а не отвалился на DPI:
    /// сервер ответил TLS-ошибкой согласования (<see cref="ProbeOutcome.Unsupported"/> / <see cref="BlockKind.Handshake"/>)
    /// либо мгновенным сбросом там, где без рецепта была тишина. В таком случае стоит сразу
    /// поднять в очереди чистые разрезы без подделок (<c>!recipe.Fakes</c>).
    /// </summary>
    internal static bool FakeLikelyReachedServer(
        CatalogRecipe recipe,
        TargetReport? trial,
        TargetReport? baseline)
    {
        if (!recipe.Fakes || trial is null || trial.Opens || !trial.Tcp.Ok || trial.Tls.Ok)
            return false;

        if (trial.Tls.Unsupported || trial.Kind == BlockKind.Handshake)
            return true;

        bool baselineWasSilent = baseline is { Tcp.Ok: true, Tls.Ok: false, Tls.Reset: false };
        return baselineWasSilent
            && trial.Tls.Reset
            && trial.Tls.Elapsed < TimeSpan.FromMilliseconds(500);
    }

    /// <summary>
    /// Облегчённая проверка дошедшей подделки для проб <c>BrowserHello</c> в автонастройках YouTube и Discord:
    /// сервер ответил TLS-alert либо быстрым RST (&lt; 500 мс) на рецепт с подделками (<see cref="CatalogRecipe.Fakes"/>).
    /// </summary>
    internal static bool FakeLikelyReachedServer(
        CatalogRecipe recipe,
        bool tcpOk,
        bool tlsOk,
        HelloAnswer answer,
        int tlsMs)
    {
        if (!recipe.Fakes || !tcpOk)
            return false;

        if (answer == HelloAnswer.Refused)
            return true;

        return !tlsOk && answer == HelloAnswer.Reset && tlsMs < 500;
    }

    /// <summary>
    /// При заморозке или троттлинге после TLS поднимает в начало очереди рецепты для белых списков
    /// (<see cref="RoutePlan.WhiteNameOrder"/>: <c>seqovl-4pda</c>, <c>hostfakesplit</c> и др.),
    /// сохраняя относительный порядок остальных рецептов.
    /// </summary>
    internal static List<CatalogRecipe> PrioritizeForStall(IReadOnlyList<CatalogRecipe> candidates)
    {
        if (candidates.Count <= 1)
            return candidates.ToList();

        var whiteOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < RoutePlan.WhiteNameOrder.Count; i++)
            whiteOrder.TryAdd(RoutePlan.WhiteNameOrder[i], i);

        var preferred = candidates
            .Where(r => whiteOrder.ContainsKey(r.Id))
            .OrderBy(r => whiteOrder[r.Id])
            .ToList();

        if (preferred.Count == 0 || preferred.Count == candidates.Count)
            return preferred.Count > 0 ? preferred : candidates.ToList();

        var rest = candidates.Where(r => !whiteOrder.ContainsKey(r.Id)).ToList();
        preferred.AddRange(rest);
        return preferred;
    }

    /// <summary>
    /// Признак того, что рецепт с <c>syndata</c> сломал само TCP-соединение (SYN) на живом адресе.
    /// </summary>
    internal static bool SyndataBrokeTcp(
        CatalogRecipe recipe,
        TargetReport? trial,
        TargetReport? baseline) =>
        trial is { Tcp.Ok: false }
        && baseline is { Tcp.Ok: true }
        && recipe.Functions.Any(f => f.Contains("syndata", StringComparison.OrdinalIgnoreCase));

    /// <summary>Облегчённая проверка поломки TCP рецептом <c>syndata</c> на живом по TCP адресе.</summary>
    internal static bool SyndataBrokeTcp(CatalogRecipe recipe, bool trialTcpOk, bool baselineTcpOk) =>
        !trialTcpOk
        && baselineTcpOk
        && recipe.Functions.Any(f => f.Contains("syndata", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Устойчиво переносит оставшиеся чистые рецепты без подделок (<c>!r.Fakes</c>)
    /// в начало хвоста очереди (начиная с <paramref name="nextIndex"/>), сохраняя относительный порядок.
    /// </summary>
    internal static bool PrioritizePlainRecipes(List<CatalogRecipe> queue, int nextIndex)
    {
        if (nextIndex < 0 || nextIndex >= queue.Count)
            return false;

        var plain = new List<CatalogRecipe>();
        var fakes = new List<CatalogRecipe>();

        for (int i = nextIndex; i < queue.Count; i++)
        {
            if (queue[i].Fakes)
                fakes.Add(queue[i]);
            else
                plain.Add(queue[i]);
        }

        if (plain.Count == 0 || fakes.Count == 0)
            return false;

        int pos = nextIndex;
        foreach (var r in plain)
            queue[pos++] = r;
        foreach (var r in fakes)
            queue[pos++] = r;

        return true;
    }

    /// <summary>
    /// Пробует малое окно TCP (<c>nz_first2:syn:always</c> + <c>nz_first2</c>) на IP-адресе,
    /// получившем <see cref="BlockKind.TlsByAddress"/>: отличает фильтр по первому пакету ответа
    /// сервера (<c>16 03 03</c>) от жёсткого бана IP. Возвращает текст вывода при успехе, иначе <c>null</c>.
    /// </summary>
    private static async Task<string?> TrySmallWindowAsync(
        string host,
        TargetReport now,
        SupervisorState state,
        AppSettings settings,
        StepLog steps,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        TrialContext? trialCtx)
    {
        var ipText = now.Answered ?? now.Addresses.FirstOrDefault();
        if (!System.Net.IPAddress.TryParse(ipText, out var ip))
            return null;

        if (trialCtx?.TrialBrokenReason is { Length: > 0 } priorFailure)
        {
            steps.Add(new("малое окно TLS (nz_first2)", false, priorFailure, RouteTry.SmallWindow));
            return null;
        }

        if (WhyNoTrial(state, Environment.IsPrivilegedProcess) is { } why)
        {
            if (trialCtx is not null)
                trialCtx.TrialBrokenReason = why;
            steps.Add(new("малое окно TLS (nz_first2)", false, why, RouteTry.SmallWindow));
            return null;
        }

        var ctx = trialCtx ?? new TrialContext(settings);
        if (!ctx.TryLoad(out var paths, out var preset, out _))
            return null;

        var line = WinwsCommandLine.SmallWindowProbeLine(preset, ip, paths.Root);
        if (line is null)
            return null;

        progress?.Report($"Проверяю {host} ({ip}) с малым окном TCP — вдруг это фильтр по ответу TLS…");

        await RecipeTrial.TrialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (trial, failure) = await RecipeTrial.StartRawAsync(paths, line, cancellationToken).ConfigureAwait(false);
            if (trial is null)
            {
                var err = failure ?? "пробный winws2 не поднялся";
                ctx.TrialBrokenReason = err;
                steps.Add(new("малое окно TLS (nz_first2)", false, err, RouteTry.SmallWindow));
                return null;
            }

            await using (trial)
            {
                var report = await BlockCheck.TrialAtAsync(host, ip, cancellationToken).ConfigureAwait(false);

                if (report.Opens || report.Tls.Ok)
                {
                    bool isYoutube = host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase)
                        || host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
                        || host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase);

                    var detail = report.Opens
                        ? $"открылся с малым окном TCP (2 Б) — фильтр по ответу TLS (16 03 03), а не бан IP ({Said(report)})"
                        : $"рукопожатие TLS прошло с малым окном TCP (2 Б) — фильтр по ответу TLS (16 03 03) ({Said(report)})";

                    steps.Add(new("малое окно TLS (nz_first2)", true, detail, RouteTry.SmallWindow));

                    return isYoutube
                        ? $"на адресе {ip} стоит фильтр по ответу TLS (16 03 03), а не бан IP: с малым окном TCP (2 Б) он открылся. Запустите «Автонастройку YouTube» на вкладке «Десинк» (добавляет подсеть в nz_first2)."
                        : $"на адресе {ip} стоит фильтр по ответу TLS (16 03 03), а не жёсткий бан IP: с малым окном TCP (2 Б) он открылся. Для обычного сайта используйте другой DNS, соседний IP или VPN (либо пресет с малым окном).";
                }

                steps.Add(new("малое окно TLS (nz_first2)", false,
                    $"с малым окном тоже не прошло ({Said(report)}) — подтверждён блок по IP", RouteTry.SmallWindow));
                return null;
            }
        }
        finally
        {
            RecipeTrial.TrialGate.Release();
        }
    }

    /// <summary>
    /// Пробует десинк пробным winws2: пресет целиком либо рецепты по очереди; первый открывший — ответ.
    /// </summary>
    private static async Task<(string? Id, string Title, string Detail)?> TryDesyncAsync(
        string host,
        RoutePlanStep step,
        SupervisorState state,
        AppSettings settings,
        StepLog steps,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        bool aroundTunnel = false,
        string? skipRecipe = null,
        System.Net.IPAddress? targetIp = null,
        string? targetLabel = null,
        int budget = RecipeBudget,
        bool syntheticProbe = false,
        TrialContext? trialCtx = null,
        BlockCheck.Session? aroundSession = null,
        TargetReport? baseline = null)
    {
        string presetLabel = targetLabel is null ? "десинк пресета" : $"{targetLabel} + десинк пресета";
        string label = step.Kind == RouteTry.Preset
            ? presetLabel
            : targetLabel is null ? "рецепты десинка" : $"{targetLabel} + рецепты десинка";

        if (trialCtx?.TrialBrokenReason is { Length: > 0 } priorFailure)
        {
            steps.Add(new(label, false, priorFailure, step.Kind));
            return null;
        }

        if (WhyNoTrial(state, Environment.IsPrivilegedProcess) is { } why)
        {
            if (trialCtx is not null)
                trialCtx.TrialBrokenReason = why;
            steps.Add(new(label, false, why, step.Kind));
            return null;
        }

        var ctx = trialCtx ?? new TrialContext(settings);
        if (!ctx.TryLoad(out var paths, out var preset, out var providers))
        {
            const string missing = "не пробовал: не найден Zapret или выбранный пресет";
            ctx.TrialBrokenReason = missing;
            steps.Add(new(label, false, missing, step.Kind));
            return null;
        }

        var bare = StripWww(host);

        if (step.Kind == RouteTry.Preset)
        {
            progress?.Report(targetLabel is null
                ? $"Пробую {host} с десинком пресета «{preset.Name}»…"
                : $"Пробую {host} через {targetLabel} с десинком пресета «{preset.Name}»…");

            var outcome = await TrialAsync(paths, preset, null, host, cancellationToken, aroundTunnel, targetIp, syntheticProbe, aroundSession);
            steps.Add(new(presetLabel, outcome.Works, outcome.Detail, RouteTry.Preset));

            if (outcome.Broken)
                ctx.TrialBrokenReason = outcome.Detail;

            return outcome.Works ? (null, "десинк пресета", outcome.Detail) : null;
        }

        // Берём всю очередь годных рецептов без ранней обрезки, чтобы при обнаружении
        // «подделка дошла до сервера» поднять чистые разрезы (multidisorder / tls-multisplit-sni)
        // даже из второй половины WhiteNameOrder, сохраняя общий лимит попыток budget.
        var queue = SelectRecipesToTry(
            step.Recipes,
            skipRecipe,
            providers is null ? null : r => RecipeCatalog.Check(r, preset, providers).Runnable,
            budget: int.MaxValue).ToList();

        var presetZones = ctx.GetZones();
        var ports = PresetPorts.ForDomains(presetZones, [bare]);
        var companions = PresetCompanions.ForDomains(presetZones, [bare]);
        int maxTries = Math.Min(budget, queue.Count);
        int tried = 0;
        bool prioritizedPlain = false;

        for (int i = 0; i < queue.Count && tried < maxTries; i++)
        {
            var recipe = queue[i];
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(targetLabel is null
                ? $"Пробую {host} с рецептом «{recipe.Title}» ({++tried} из {maxTries})…"
                : $"Пробую {host} через {targetLabel} с рецептом «{recipe.Title}» ({++tried} из {maxTries})…");

            var profile = new OwnDesyncProfile
            {
                Name = "проба: " + recipe.Id,
                Steps = PresetCompanions.With(companions, recipe.Steps),
                HostListPath = RecipeTrial.ListPath,
                Ports = ports,
            };

            var outcome = await TrialAsync(paths, preset, profile, host, cancellationToken, aroundTunnel, targetIp, syntheticProbe, aroundSession);
            var detail = outcome.Detail;

            if (!outcome.Works && !outcome.Broken)
            {
                if (SyndataBrokeTcp(recipe, outcome.Report, baseline))
                {
                    detail += " (syndata сломала SYN на живом адресе)";
                }
                else if (!prioritizedPlain && FakeLikelyReachedServer(recipe, outcome.Report, baseline))
                {
                    if (PrioritizePlainRecipes(queue, i + 1))
                    {
                        prioritizedPlain = true;
                        detail += "; подделка дошла до сервера — пробую чистые разрезы без подделок";
                    }
                }
            }

            var stepPath = targetLabel is null ? $"рецепт «{recipe.Title}»" : $"{targetLabel} + рецепт «{recipe.Title}»";
            steps.Add(new(stepPath, outcome.Works, detail, RouteTry.Recipes, recipe.Title));

            if (outcome.Works)
                return (recipe.Id, recipe.Title, detail);

            // Пробный winws2 не поднялся вовсе — дальше будет то же самое.
            if (outcome.Broken)
            {
                ctx.TrialBrokenReason = outcome.Detail;
                break;
            }
        }

        return null;
    }

    /// <summary>Одна проба пробным winws2; <c>Broken</c> — сам winws2 не поднялся.</summary>
    private static async Task<(bool Works, string Detail, bool Broken, TargetReport? Report)> TrialAsync(
        ZapretPaths paths,
        ZapretPreset preset,
        OwnDesyncProfile? recipe,
        string host,
        CancellationToken cancellationToken,
        bool aroundTunnel = false,
        System.Net.IPAddress? targetIp = null,
        bool syntheticProbe = false,
        BlockCheck.Session? aroundSession = null)
    {
        var bare = StripWww(host);

        await RecipeTrial.TrialGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RecipeTrial.ListPath)!);
            await File.WriteAllTextAsync(RecipeTrial.ListPath, bare + Environment.NewLine, cancellationToken);

            var (trial, failure) = await RecipeTrial.StartAsync(paths, preset, recipe, cancellationToken);

            if (trial is null)
                return (false, failure ?? "пробный winws2 не поднялся", true, null);

            await using (trial)
            {
                var report = targetIp is not null
                    ? await BlockCheck.TrialAtAsync(host, targetIp, cancellationToken)
                    : aroundTunnel
                        ? await BlockCheck.ProbeAroundTunnelAsync(host, null, desync: false, cancellationToken, aroundSession)
                        : await BlockCheck.TrialAsync(host, cancellationToken);

                if (syntheticProbe)
                    report = NormalizeSyntheticProbeReport(report);

                return (report.Opens, Said(report), false, report);
            }
        }
        finally
        {
            RecipeTrial.TrialGate.Release();
        }
    }

    /// <summary>
    /// Итог, когда открыл только VPN: что опробовано и чего не пробовали.
    /// </summary>
    /// <remarks>
    /// Стояло «открывается только через VPN» — неправда: рецепты десинка этот
    /// путь не перебирает вовсе, а у имени «напрямую» не пробует и десинк
    /// пресета. Владелец 14.10: modrinth.com стоял «напрямую», итог сказал
    /// «только через VPN», а открылся он своим рецептом medium.
    /// </remarks>
    public static string ViaVpnSummary(string host, IReadOnlyList<SiteFixStep> steps)
    {
        var failed = steps.Where(s => !s.Works).Select(s => s.Path).ToList();
        int recipes = steps.Count(s => (s.Try == RouteTry.Recipes && s.Recipe is not null)
            || s.Path.StartsWith("рецепт «", StringComparison.Ordinal));

        return $"{host} не открылся ({string.Join(", ", failed)}), а через VPN открывается. "
            + $"Записал маршрут «через VPN» для {RuleValue(host)} — заработает после перезапуска движков. "
            + (recipes > 0
                ? $"Рецептов десинка перепробовано {recipes} — ни один не открыл."
                : "Другие рецепты десинка я не пробовал: если хотите без VPN, поставьте сайту «десинк» "
                    + "и выберите рецепт в «Маршрутах».");
    }

    /// <summary>
    /// Меряет имя с выключенным для него десинком: на время кладёт его в щит.
    /// </summary>
    /// <remarks>
    /// Щит восстанавливается дословно, если путь не сработал. Сработал — имя
    /// в щите остаётся: правило «напрямую» будет записано, и при следующем
    /// запуске щит соберётся с ним же. Без записи (<paramref name="keep"/> —
    /// <c>false</c>) щит возвращается всегда.
    /// </remarks>
    internal static readonly SemaphoreSlim ShieldGate = new(1, 1);

    private static async Task<(SiteFixStep Step, bool Kept, bool NeedsRestart)> TryShieldedAsync(
        string host,
        bool keep,
        SupervisorState state,
        AppSettings settings,
        CancellationToken cancellationToken,
        System.Net.IPAddress? targetIp = null,
        bool syntheticProbe = false,
        TrialContext? trialCtx = null)
    {
        var excludePath = NetZapret.Zapret.WinwsCommandLine.DefaultExcludeListPath;
        var keepPath = NetZapret.Zapret.WinwsCommandLine.DefaultKeepListPath;

        await ShieldGate.WaitAsync(cancellationToken);

        try
        {
            if (!File.Exists(excludePath))
            {
                // Если desync-exclude.txt ещё не создан (например, в «Десинке» без прямых/VPN-правил),
                // пробуем проверить напрямую мимо winws2 через порты пробы — но только убедившись,
                // что адрес не попадает под адресную SYN-секцию пресета (которую щит по имени не обходит).
                bool canProbeAside = state.Services.Any(s => s.Name == "winws2" && s.KeepsProbesOut);
                if (!canProbeAside)
                    return (new SiteFixStep("напрямую", false, "не пробовал: файл щита desync-exclude.txt не найден", RouteTry.Direct), false, false);

                TargetReport asideReport;
                using (ProbePorts.Through(PhysicalNetwork.Interface()))
                using (ProbePorts.Use())
                {
                    asideReport = targetIp is not null
                        ? await BlockCheck.CheckAtAsync(host, targetIp, cancellationToken).ConfigureAwait(false)
                        : await BlockCheck.CheckDirectOpensAsync(host, cancellationToken).ConfigureAwait(false);
                }

                if (syntheticProbe)
                    asideReport = NormalizeSyntheticProbeReport(asideReport);

                var asideAddr = targetIp?.ToString() ?? asideReport.Answered ?? asideReport.Addresses.FirstOrDefault();
                bool blockedBySynSection = asideReport.Opens
                    && asideAddr is not null
                    && SectionAt(asideAddr, settings, trialCtx) is not null;

                bool asideWorks = asideReport.Opens && !blockedBySynSection;
                var detail = blockedBySynSection
                    ? $"{Said(asideReport)} — но адрес забирает адресная секция пресета на SYN, правило «напрямую» не поможет"
                    : $"{Said(asideReport)} (мимо десинка, файла щита ещё нет)";

                return (new SiteFixStep("напрямую", asideWorks, detail, RouteTry.Direct), false, asideWorks);
            }

            var originalExclude = await File.ReadAllTextAsync(excludePath, cancellationToken);
            bool hasKeepFile = File.Exists(keepPath);
            string? originalKeep = hasKeepFile ? await File.ReadAllTextAsync(keepPath, cancellationToken) : null;
            var bare = StripWww(host);

            bool works = false;
            TargetReport? report = null;
            bool excludeChanged = false;
            bool keepChanged = false;
            bool strippedBroaderParentZone = false;

            try
            {
                bool alreadyExcluded = originalExclude
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Any(line => line.Trim().Equals(bare, StringComparison.OrdinalIgnoreCase));

                if (!alreadyExcluded)
                {
                    var patchedExclude = originalExclude.TrimEnd('\r', '\n') + Environment.NewLine + bare + Environment.NewLine;
                    AtomicFile.WriteAllText(excludePath, patchedExclude);
                    excludeChanged = true;
                }

                // Если домен был в desync-keep.txt (дыры щита, например 37 тыс. доменов реестра РФ),
                // --hostlist-exclude перебивает --hostlist, и проба «напрямую» всё равно шла бы через десинк.
                if (originalKeep is not null)
                {
                    var patchedKeep = StripMatchingZones(originalKeep, [bare], out keepChanged, out strippedBroaderParentZone);
                    if (keepChanged)
                    {
                        var nonEmpty = string.IsNullOrWhiteSpace(patchedKeep) ? "# empty" + Environment.NewLine : patchedKeep;
                        AtomicFile.WriteAllText(keepPath, nonEmpty);
                    }
                }

                if (excludeChanged || keepChanged)
                    await Task.Delay(ShieldReload, cancellationToken);

                // Используем CheckDirectOpensAsync вместо полного CheckAsync: при отказе экономим
                // 7–15 с на порте 80, ECH, QUIC и чужих именах, сохраняя проверку данных, 36 КБ и LongHello.
                report = targetIp is not null
                    ? await BlockCheck.CheckAtAsync(host, targetIp, cancellationToken)
                    : await BlockCheck.CheckDirectOpensAsync(host, cancellationToken);
                if (syntheticProbe)
                    report = NormalizeSyntheticProbeReport(report);
                works = report.Opens;
            }
            finally
            {
                bool restoreKeep = keepChanged && originalKeep is not null && (!works || !keep || strippedBroaderParentZone);
                if (excludeChanged && (!works || !keep))
                {
                    try
                    {
                        AtomicFile.WriteAllText(excludePath, originalExclude);
                    }
                    catch (Exception)
                    {
                    }
                }

                if (restoreKeep)
                {
                    try
                    {
                        AtomicFile.WriteAllText(keepPath, originalKeep!);
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            // Если в desync-keep.txt лежала более широкая родительская зона, finally вернул её обратно —
            // значит до перезапуска движков winws2 всё ещё применяет десинк к этому поддомену.
            // Kept = true только если именно этот вызов добавил запись в desync-exclude.txt (excludeChanged),
            // иначе откат при ошибке Save не должен удалять ранее существовавшее исключение.
            bool needsRestart = works && keep && strippedBroaderParentZone;
            bool kept = works && keep && excludeChanged && !strippedBroaderParentZone;
            return (new SiteFixStep("напрямую", works, report is null ? "не проверилось" : Said(report), RouteTry.Direct), kept, needsRestart);
        }
        finally
        {
            ShieldGate.Release();
        }
    }

    /// <summary>Добавляет или снимает имена в живом щите winws2 (<c>desync-exclude.txt</c> / <c>desync-keep.txt</c>).</summary>
    private static async Task<bool> ShieldNamesLiveAsync(
        IEnumerable<string> rawNames,
        bool addToShield,
        CancellationToken cancellationToken)
    {
        var excludePath = NetZapret.Zapret.WinwsCommandLine.DefaultExcludeListPath;
        var keepPath = NetZapret.Zapret.WinwsCommandLine.DefaultKeepListPath;

        var names = rawNames
            .Select(n => n.Trim().TrimEnd('.').ToLowerInvariant())
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (names.Count == 0)
            return true;

        await ShieldGate.WaitAsync(cancellationToken);

        try
        {
            if (!File.Exists(excludePath))
                return false;

            bool changed = false;
            var originalExclude = await File.ReadAllTextAsync(excludePath, cancellationToken);

            if (addToShield)
            {
                var existing = new HashSet<string>(
                    originalExclude.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()),
                    StringComparer.OrdinalIgnoreCase);

                var toAdd = names.Where(n => !existing.Contains(n)).ToList();
                if (toAdd.Count > 0)
                {
                    var patched = originalExclude.TrimEnd('\r', '\n')
                        + Environment.NewLine
                        + string.Join(Environment.NewLine, toAdd)
                        + Environment.NewLine;
                    AtomicFile.WriteAllText(excludePath, patched);
                    changed = true;
                }

                if (File.Exists(keepPath))
                {
                    var originalKeep = await File.ReadAllTextAsync(keepPath, cancellationToken);
                    var patchedKeep = StripMatchingZones(originalKeep, names, out bool keepModified, out bool strippedBroaderParentZone);
                    if (strippedBroaderParentZone)
                    {
                        // Удалять широкую родительскую зону из живого desync-keep.txt нельзя:
                        // это сняло бы десинк со всех остальных поддоменов этой зоны до перезапуска.
                        return false;
                    }

                    if (keepModified)
                    {
                        var nonEmpty = string.IsNullOrWhiteSpace(patchedKeep) ? "# empty" + Environment.NewLine : patchedKeep;
                        AtomicFile.WriteAllText(keepPath, nonEmpty);
                        changed = true;
                    }
                }
            }
            else
            {
                var nameSet = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
                var lines = originalExclude.Split('\n');
                var kept = new List<string>(lines.Length);
                bool coveredByParentZone = false;

                foreach (var rawLine in lines)
                {
                    var trimmed = rawLine.Trim();
                    if (trimmed.Length > 0 && !trimmed.StartsWith('#'))
                    {
                        if (nameSet.Contains(trimmed))
                        {
                            changed = true;
                            continue;
                        }

                        var zone = trimmed.TrimStart('*', '.');
                        if (zone.Length > 0 && names.Any(n => n.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase)))
                            coveredByParentZone = true;
                    }

                    kept.Add(rawLine.TrimEnd('\r'));
                }

                if (changed)
                {
                    var text = string.Join(Environment.NewLine, kept);
                    if (string.IsNullOrWhiteSpace(text))
                        text = "# empty" + Environment.NewLine;
                    AtomicFile.WriteAllText(excludePath, text);
                }

                if (coveredByParentZone)
                    return false;
            }

            if (changed)
                await Task.Delay(ShieldReload, cancellationToken);

            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            ShieldGate.Release();
        }
    }

    private static string StripMatchingZones(
        string content,
        IReadOnlyCollection<string> targets,
        out bool changed,
        out bool strippedBroaderParentZone)
    {
        changed = false;
        strippedBroaderParentZone = false;
        var lines = content.Split('\n');
        var kept = new List<string>(lines.Length);

        foreach (var rawLine in lines)
        {
            var zone = rawLine.Trim().TrimStart('*', '.');
            bool exactMatch = false;
            bool parentMatch = false;

            if (zone.Length > 0)
            {
                foreach (var t in targets)
                {
                    if (t.Equals(zone, StringComparison.OrdinalIgnoreCase))
                    {
                        exactMatch = true;
                        break;
                    }

                    if (t.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase))
                        parentMatch = true;
                }
            }

            if (exactMatch || parentMatch)
            {
                changed = true;
                if (!exactMatch && parentMatch)
                    strippedBroaderParentZone = true;
                continue;
            }

            kept.Add(rawLine.TrimEnd('\r'));
        }

        return string.Join(Environment.NewLine, kept);
    }

    /// <summary>Открылось ли через VPN: код ответа через туннель и вердикт мимо него.</summary>
    /// <remarks>
    /// 403 через зарубежный выход — почти всегда проверка на робота Cloudflare,
    /// её браузер проходит; 451 — отказ по закону. Но если мимо туннеля сайт уже
    /// ответил 403 без объяснений (<see cref="BlockKind.Forbidden"/>), тот же 403
    /// через VPN — тот же отказ, а не открытие: ns.photonengine.io отвечает
    /// «403 HTTP not supported» откуда угодно, и подбор записал бы ему «через VPN»
    /// на пустом месте (27.10, после того как такой 403 стал своим вердиктом).
    /// </remarks>
    public static bool TunnelOpens(int code, BlockKind here) =>
        code < 500 && code != 451 && code != 429 && !(code == 403 && here == BlockKind.Forbidden);

    /// <summary>
    /// Подтверждает, что ответ 403 через зарубежный выход VPN — это именно проверка на робота
    /// (Cloudflare / CloudFront / DDoS-Guard), а не жёсткий бан IP дата-центра.
    /// </summary>
    internal static bool Tunnel403IsChallenge(HttpResponseMessage response, string? body)
    {
        if (response.Headers.TryGetValues("cf-mitigated", out var cf)
            && cf.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return BlockCheck.LooksLikeBotCheck(body);
    }

    private static bool IsSameSiteHost(string a, string b)
    {
        var left = StripWww(a.TrimEnd('.'));
        var right = StripWww(b.TrimEnd('.'));
        return left.Equals(right, StringComparison.OrdinalIgnoreCase)
            || left.EndsWith("." + right, StringComparison.OrdinalIgnoreCase)
            || right.EndsWith("." + left, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Запрос через вход проверки движка: он ведёт в туннель.</summary>
    /// <remarks>Ответ сайта — путь рабочий: соединение через туннель прошло (<see cref="TunnelOpens"/>),
    /// поток не замёрз на первых 36 КБ, а явный отказ по стране (451, редирект на region-refusal
    /// или 403 со словами о регионе) и голый 403-бан дата-центра отсеиваются.</remarks>
    private static async Task<SiteFixStep> ThroughTunnelAsync(
        string host,
        BlockKind here,
        CancellationToken cancellationToken,
        System.Net.IPAddress? targetIp = null,
        bool syntheticProbe = false)
    {
        if (targetIp is not null)
            return await ThroughTunnelAtIpAsync(host, targetIp, here, syntheticProbe, cancellationToken).ConfigureAwait(false);

        try
        {
            using var handler = new HttpClientHandler
            {
                Proxy = EngineKeys.Loopback(EnginePorts.CurrentHealthPort(), EngineKeys.Current()),
                UseProxy = true,
                AllowAutoRedirect = false,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            };

            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

            static HttpRequestMessage MakeRequest(Uri uri)
            {
                // Без User-Agent защита сайта отказывает роботу откуда угодно, и 403
                // через VPN читался как «тот же отказ, что и мимо туннеля» (№59, game8.co).
                var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                req.Headers.TryAddWithoutValidation("Accept", "text/html");
                return req;
            }

            static Uri? ResolveLocation(HttpResponseMessage resp, Uri? baseUri)
            {
                if (resp.Headers.Location is not { } rawLoc)
                    return null;
                if (rawLoc.IsAbsoluteUri)
                    return rawLoc;
                return baseUri is not null && Uri.TryCreate(baseUri, rawLoc, out var resolved) ? resolved : null;
            }

            var currentUri = new Uri($"https://{host}{BlockCheck.DefaultProbePath(host)}");
            HttpResponseMessage? response = null;

            try
            {
                for (int hop = 0; hop < 2; hop++)
                {
                    using var request = MakeRequest(currentUri);
                    response?.Dispose();
                    response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

                    int code = (int)response.StatusCode;
                    bool works = TunnelOpens(code, here);
                    var location = ResolveLocation(response, request.RequestUri);

                    if (!works)
                    {
                        var reason = code switch
                        {
                            403 => "ответ 403 — тот же отказ, что и мимо туннеля",
                            429 => "ответ 429 — лимит запросов на выходе VPN",
                            _ => $"ответ {code}",
                        };
                        return new("через VPN", false, reason, RouteTry.Vpn);
                    }

                    if (BlockCheck.DetectGeoRefusal(code, location, null) is { } earlyGeo)
                        return new("через VPN", false, $"выход VPN тоже получает отказ по стране: {earlyGeo}", RouteTry.Vpn);

                    // На 3xx делаем 1 шаг по своей зоне: часто редирект на /login или www. ведёт уже на 451/геоблок или заморозку.
                    if (hop == 0
                        && code is 301 or 302 or 303 or 307 or 308
                        && location is not null
                        && location.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                        && IsSameSiteHost(host, location.Host))
                    {
                        currentUri = location;
                        continue;
                    }

                    // Для 200/206/403 вычитываем до 48 КБ со сторожем 3 с, чтобы поймать заморозку 16–40 КБ
                    // на выходе VPN и отличить Cloudflare-капчу на 403 от бана дата-центра.
                    if (code is not (204 or 304) && (code < 300 || code == 403))
                    {
                        var (body, bytes, stalled, readErr) = await ReadTunnelBodyAsync(response.Content, 48 * 1024, cancellationToken).ConfigureAwait(false);
                        if (stalled)
                            return new("через VPN", false, $"поток замер через VPN на {bytes} Б", RouteTry.Vpn);
                        if (readErr is not null)
                            return new("через VPN", false, $"обрыв потока через VPN ({readErr})", RouteTry.Vpn);

                        if (code == 403)
                        {
                            if (BlockCheck.DetectGeoRefusal(code, location, body) is { } geoRefusal)
                                return new("через VPN", false, $"выход VPN тоже получает отказ по стране: {geoRefusal}", RouteTry.Vpn);

                            if (!Tunnel403IsChallenge(response, body))
                                return new("через VPN", false, "ответ 403 — выход VPN заблокирован сайтом", RouteTry.Vpn);
                        }
                    }

                    return new("через VPN", true, $"ответ {code}", RouteTry.Vpn);
                }

                return new("через VPN", false, "слишком много переадресаций через VPN", RouteTry.Vpn);
            }
            finally
            {
                response?.Dispose();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new("через VPN", false, "нет ответа за 10 с", RouteTry.Vpn);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new("через VPN", false, ex.GetBaseException().Message, RouteTry.Vpn);
        }
    }

    private static async Task<SiteFixStep> ThroughTunnelAtIpAsync(
        string host,
        System.Net.IPAddress targetIp,
        BlockKind here,
        bool syntheticProbe,
        CancellationToken cancellationToken)
    {
        var probe = await ProbeViaHealthProxyAtIpAsync(host, targetIp, cancellationToken).ConfigureAwait(false);
        if (!probe.Connected || !probe.TlsOk || probe.StatusCode <= 0)
            return new("через VPN", false, probe.Error ?? "нет ответа через туннель", RouteTry.Vpn);

        int code = probe.StatusCode;
        bool works = syntheticProbe ? (code < 500 && code != 451 && code != 429) : TunnelOpens(code, here);

        if (works && BlockCheck.DetectGeoRefusal(code, probe.Location, probe.BodyPrefix) is { } geoRefusal)
            return new("через VPN", false, $"выход VPN тоже получает отказ по стране: {geoRefusal}", RouteTry.Vpn);

        if (works && code == 403 && !syntheticProbe && !probe.CfMitigated && !BlockCheck.LooksLikeBotCheck(probe.BodyPrefix))
            return new("через VPN", false, "ответ 403 — выход VPN заблокирован сайтом", RouteTry.Vpn);

        var reason = !works && code == 403
            ? "ответ 403 — тот же отказ, что и мимо туннеля"
            : !works && code == 429
                ? "ответ 429 — лимит запросов на выходе VPN"
                : $"ответ {code}";
        return new("через VPN", works, reason, RouteTry.Vpn);
    }

    private sealed record TunnelIpProbe(
        bool Connected,
        bool TlsOk,
        int StatusCode,
        int Bytes,
        Uri? Location,
        string? BodyPrefix,
        string? Error,
        TimeSpan Elapsed,
        bool CfMitigated = false);

    /// <summary>
    /// Открывает соединение до <paramref name="targetIp"/> через служебный вход <c>health-in</c>
    /// и проводит TLS-рукопожатие с SNI <paramref name="host"/> — нужно для синтетических проб
    /// без DNS-записи (<c>probe.discord.media</c>), где CONNECT по имени дал бы NXDOMAIN на выходе VPN.
    /// </summary>
    private static async Task<TunnelIpProbe> ProbeViaHealthProxyAtIpAsync(
        string host,
        System.Net.IPAddress targetIp,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        bool connected = false;
        bool tlsOk = false;

        try
        {
            var connectHost = targetIp.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{targetIp}]"
                : targetIp.ToString();
            using var client = await TunnelProbe.ConnectAsync(
                EnginePorts.CurrentHealthPort(),
                connectHost,
                443,
                TimeSpan.FromSeconds(10),
                cancellationToken).ConfigureAwait(false);
            connected = true;

            using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            using (var tlsLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                tlsLimit.CancelAfter(TimeSpan.FromSeconds(10));
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, tlsLimit.Token).ConfigureAwait(false);
            }
            tlsOk = true;

            var path = BlockCheck.DefaultProbePath(host);
            var reqBytes = Encoding.ASCII.GetBytes(
                $"GET {path} HTTP/1.1\r\n"
                + $"Host: {host}\r\n"
                + "User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64)\r\n"
                + "Accept: text/html\r\n"
                + "Accept-Encoding: identity\r\n"
                + "Connection: close\r\n\r\n");

            using (var writeLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                writeLimit.CancelAfter(TimeSpan.FromSeconds(5));
                await ssl.WriteAsync(reqBytes, writeLimit.Token).ConfigureAwait(false);
            }

            const int maxRead = 32 * 1024;
            var acc = new MemoryStream(4096);
            var buf = new byte[8 * 1024];
            int headerEnd = -1;
            int statusCode = 0;
            Uri? location = null;
            long? contentLength = null;
            bool cfMitigated = false;

            while (acc.Length < maxRead)
            {
                using var readLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readLimit.CancelAfter(TimeSpan.FromSeconds(3));
                int read;
                try
                {
                    read = await ssl.ReadAsync(buf, readLimit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (headerEnd > 0 && statusCode > 0)
                        break;
                    return new TunnelIpProbe(true, true, 0, (int)acc.Length, null, null, "нет ответа за 10 с", sw.Elapsed);
                }

                if (read == 0)
                    break;

                int keep = Math.Min(read, maxRead - (int)acc.Length);
                if (keep > 0)
                    acc.Write(buf, 0, keep);

                if (headerEnd < 0)
                {
                    var raw = acc.GetBuffer();
                    int len = (int)acc.Length;
                    for (int i = 0; i <= len - 4; i++)
                    {
                        if (raw[i] == '\r' && raw[i + 1] == '\n' && raw[i + 2] == '\r' && raw[i + 3] == '\n')
                        {
                            headerEnd = i + 4;
                            break;
                        }
                    }

                    if (headerEnd > 0)
                    {
                        var headText = Encoding.ASCII.GetString(raw, 0, headerEnd);
                        var lines = headText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                        if (lines.Length > 0)
                        {
                            var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 2 && parts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
                                int.TryParse(parts[1], out statusCode);
                        }

                        for (int i = 1; i < lines.Length; i++)
                        {
                            int colon = lines[i].IndexOf(':');
                            if (colon <= 0)
                                continue;
                            var k = lines[i][..colon].Trim();
                            var v = lines[i][(colon + 1)..].Trim();
                            if (k.Equals("Location", StringComparison.OrdinalIgnoreCase))
                            {
                                if (Uri.TryCreate(v, UriKind.Absolute, out var abs))
                                    location = abs;
                                else if (Uri.TryCreate(new Uri($"https://{host}{path}"), v, out var rel))
                                    location = rel;
                            }
                            else if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && long.TryParse(v, out var cl) && cl >= 0)
                            {
                                contentLength = cl;
                            }
                            else if (k.Equals("cf-mitigated", StringComparison.OrdinalIgnoreCase)
                                     && v.Contains("challenge", StringComparison.OrdinalIgnoreCase))
                            {
                                cfMitigated = true;
                            }
                        }

                        if (statusCode is 204 or 304 or (>= 300 and < 400))
                            break;
                    }
                }

                if (headerEnd > 0 && contentLength is { } expected && acc.Length - headerEnd >= expected)
                    break;
            }

            if (headerEnd < 0 || statusCode <= 0)
                return new TunnelIpProbe(true, true, 0, (int)acc.Length, null, null, "некорректный HTTP-ответ через туннель", sw.Elapsed);

            string? bodyPrefix = acc.Length > headerEnd
                ? Encoding.UTF8.GetString(acc.GetBuffer(), headerEnd, (int)acc.Length - headerEnd)
                : null;
            return new TunnelIpProbe(true, true, statusCode, (int)acc.Length, location, bodyPrefix, null, sw.Elapsed, cfMitigated);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new TunnelIpProbe(connected, tlsOk, 0, 0, null, null, "нет ответа за 10 с", sw.Elapsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TunnelIpProbe(connected, tlsOk, 0, 0, null, null, ex.GetBaseException().Message, sw.Elapsed);
        }
    }

    private static async Task<(string? Body, int Bytes, bool Stalled, string? Error)> ReadTunnelBodyAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[maxBytes];
        int total = 0;

        try
        {
            await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            while (total < maxBytes)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readCts.CancelAfter(TimeSpan.FromSeconds(3));
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return (total == 0 ? null : Encoding.UTF8.GetString(buffer, 0, total), total, Stalled: true, Error: null);
                }

                if (read == 0)
                    break;
                total += read;
            }

            return (total == 0 ? null : Encoding.UTF8.GetString(buffer, 0, total), total, Stalled: false, Error: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (total == 0 ? null : Encoding.UTF8.GetString(buffer, 0, total), total, Stalled: false, Error: ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// Пин имени в hosts мимо десинка — его подбор снимает, если имя не открылось.
    /// </summary>
    /// <returns>Строка hosts; <c>null</c> — пина нет или это пин сервиса под десинк.</returns>
    /// <remarks>
    /// <para>
    /// 13.11, снимок владельца: vrv.co прибит к посреднику GeoHide EU (31.25.239.132),
    /// посредник этого имени не везёт — «DPI по TLS». Подбор перебрал рецепт за
    /// рецептом на том же мёртвом адресе: пин сильнее маршрута, щит выводит такое
    /// имя из-под десинка, и ни рецепт, ни VPN до него не доходят. Прежде пин
    /// проверялся только при вердикте «DNS». Владелец решил: подбор снимает
    /// мёртвый пин сам и продолжает с честным адресом.
    /// </para>
    /// <para>
    /// Пин сервиса (<see cref="HostsEditor.DesyncMark"/>) — исключение: его адрес
    /// идёт под десинк, и рецепты к нему как раз применяются.
    /// </para>
    /// </remarks>
    private static HostsEntry? DeadPin(string host)
    {
        try
        {
            var pin = HostsEditor.Parse().FirstOrDefault(e => e.Enabled
                && e.Names.Any(n => string.Equals(n, host, StringComparison.OrdinalIgnoreCase)));

            return pin is null || pin.Note?.Contains(HostsEditor.DesyncMark, StringComparison.OrdinalIgnoreCase) == true
                ? null
                : pin;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Кому прибито: «посредник GeoHide EU (31.25.239.132)» или просто адрес.</summary>
    private static string PinWho(HostsEntry pin) =>
        pin.Note is { } note && HostsEditor.Via("#" + note) is { } key
            ? $"посредник {RoutePins.Relay(key)?.Name ?? key} ({pin.Address})"
            : pin.Address;

    /// <summary>Совет, когда пин снять нельзя (подбор без записи) или не вышло.</summary>
    private static string PinAdvice(string host, HostsEntry pin, string? failed) =>
        $"{host} прибит в hosts к {PinWho(pin)}, а он сайт не открывает. Пока стоит пин, ни десинк, "
        + "ни VPN до имени не доходят — рецепты не пробовал. "
        + (failed is not null ? $"Снять пин не вышло ({failed}): " : string.Empty)
        + "снимите его на вкладке «Файл hosts» и повторите подбор.";

    /// <summary>
    /// Снимает пин имени и его пары с www — свой блок, чужие строки, устаревшее
    /// правило <see cref="RouteSpecial.RelayPin"/> и запись в живом щите; не вышло — почему.
    /// </summary>
    private static async Task<string?> UnpinAsync(string host, HostsEntry pin, CancellationToken cancellationToken)
    {
        var bare = StripWww(host);
        var names = new HashSet<string>([bare, "www." + bare], StringComparer.OrdinalIgnoreCase);

        try
        {
            HostsEditor.Unpin(names);

            // Чужие строки (Zapret GUI и прочие) — по номерам: наш блок их не держит.
            var foreign = HostsEditor.Parse()
                .Where(e => e.Enabled)
                .SelectMany(e => e.Names.Where(names.Contains).Select(n => (e.Line, n)))
                .ToList();

            if (foreign.Count > 0)
                HostsEditor.RemoveNames(foreign);

            HostsEditor.FlushDns();

            if (DeadPin(host) is not null)
                return "строка осталась в hosts";

            // Снимаем устаревшее правило «пин посредника» из rules.user.yaml, если оно
            // относилось к этому домену, чтобы оно не вернуло мёртвый пин при следующем старте.
            try
            {
                var file = UserRulesFile.Load();
                var toRemove = file.Entries
                    .Where(e => e.Special == RouteSpecial.RelayPin
                        && e.Match == MatchKind.Domain
                        && (e.Matches(RuleValue(host)) || e.Matches(bare) || e.Matches("www." + bare)))
                    .Select(e => (e.Match, e.Value))
                    .Distinct()
                    .ToList();

                if (toRemove.Count > 0)
                {
                    foreach (var (match, value) in toRemove)
                        file.Remove(match, value);

                    file.Save();
                }
            }
            catch (Exception)
            {
            }

            // Убираем имя из живого щита winws2: иначе следующая проба «как есть»
            // проверяла бы сайт без десинка, пока он ещё лежит в desync-exclude.txt.
            await ShieldNamesLiveAsync(names, addToShield: false, cancellationToken);

            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "нужны права администратора";
        }
        catch (IOException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Нужно ли отложить неприменимый совет про DNS (когда <see cref="CanApplyRouteDns"/> == <c>false</c>)
    /// и продолжить оставшиеся шаги плана (запасной адрес Cloudflare, пин, VPN).
    /// Для чистых проблем DNS/заглушки совет по смене резолвера возвращается сразу, чтобы не гнать сайт в VPN.
    /// </summary>
    internal static bool ShouldDeferUnappliedDns(BlockKind kind, bool hasMoreSteps) =>
        hasMoreSteps && kind is not (BlockKind.Dns or BlockKind.Sinkhole);

    /// <summary>
    /// Можно ли автоматически записать и применить точечный <c>dns:</c> для правила в текущих настройках.
    /// </summary>
    public static bool CanApplyRouteDns(AppSettings settings) =>
        (settings.NeedsProxy || settings.NeedsDnsEngine)
        && !settings.UseRouterDns
        && settings.DnsCryptActive is null
        && settings.ModDnsActive is not { IsLoopback: true }
        && settings.Mode != OperatingMode.ProxyStrict
        && !settings.IgnoreRouteDns;

    /// <summary>
    /// Пробует другие DNS-резолверы (встроенные роли direct/tunnel/router и чистые DoH без посредников):
    /// если новый IP проходит полную проверку <see cref="BlockCheck.CheckAtAsync"/>, применяет точечный <c>dns:</c>
    /// (или даёт честный совет, если точечный DNS в текущем режиме не действует).
    /// Если новый IP отвечает по TCP, но рвётся по TLS / заморозке — пробует связку «другой DNS + десинк (пресет/рецепты)».
    /// </summary>
    private static async Task<SiteFixResult?> TryDnsAsync(
        string host,
        TargetReport now,
        RoutingMode route,
        string? existingRecipe,
        string? currentRuleDns,
        SupervisorState state,
        AppSettings settings,
        bool write,
        bool recipes,
        StepLog steps,
        List<string> debug,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        TrialContext? trialCtx = null)
    {
        // Если имя прибито в hosts (в т. ч. пином сервиса), смена DNS на него не подействует.
        HostsEntry? pin = null;
        try
        {
            pin = HostsEditor.Parse().FirstOrDefault(e => e.Enabled
                && e.Names.Any(n => string.Equals(n, host, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        if (pin is not null)
        {
            if (now.Kind is BlockKind.Dns or BlockKind.Sinkhole)
            {
                var unpin = $"{host} прибит в hosts к {pin.Address}, а этот адрес не работает. Смена DNS и маршрут тут не помогут — "
                    + "снимите пин на вкладке «Файл hosts» (или подберите новый). Маршрут не менял.";
                return new(host, steps, null, false, unpin, Advice: unpin);
            }

            steps.Add(new("другой DNS", false, $"пропущено: имя прибито в hosts ({pin.Address})", RouteTry.Dns));
            return null;
        }

        progress?.Report($"Пробую другие DNS-резолверы для {host}…");

        // При BlockKind.Dns (без ForeignCertificate) в now.Addresses лежат именно рабочие
        // честные/альтернативные IP из DoH — их нельзя заносить в dead, иначе DnsRouteProbe
        // отбросит их как «(как прежде)». В dead идут только реально мёртвые системные адреса.
        var dead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (now.Kind != BlockKind.Dns || now.Spoof.Verdict == DnsVerdict.ForeignCertificate)
        {
            foreach (var addr in now.Addresses)
                dead.Add(addr);
        }

        if (!string.IsNullOrWhiteSpace(now.Answered))
            dead.Add(now.Answered);

        try
        {
            foreach (var addr in await System.Net.Dns.GetHostAddressesAsync(host, cancellationToken))
                dead.Add(addr.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        string? routerIp = null;
        if (now.Kind == BlockKind.Dns && !settings.UseRouterDns)
        {
            try
            {
                routerIp = RouterDnsConnection.TryFindLocalZonesRouter(settings)?.Address;
            }
            catch (Exception)
            {
            }
        }

        var outcome = await DnsRouteProbe.ProbeAsync(host, now.Kind, dead, settings, route, routerIp, cancellationToken, currentRuleDns)
            .ConfigureAwait(false);

        if (outcome.Details is { Count: > 0 })
            debug.AddRange(outcome.Details);

        if (outcome.Match is not { } match)
        {
            var reason = outcome.CandidatesQueried == 0
                ? "нет других резолверов для проверки"
                : outcome.NewAddressesTried == 0
                    ? $"опрошено {outcome.CandidatesQueried} — все дали те же адреса"
                    : $"проверено новых адресов: {outcome.NewAddressesTried} — ни один не открыл";
            steps.Add(new("другой DNS", false, reason, RouteTry.Dns));

            // Новый адрес от другого DNS может требовать десинк (если маршрут был «напрямую»
            // или пресет не пробивает новый узел CDN — пробуем пресет и верхние рецепты на этом IP).
            if (outcome.DesyncCandidates is { Count: > 0 } candidates
                && settings.NeedsDesync
                && recipes
                && CanApplyRouteDns(settings))
            {
                return await TryDnsWithDesyncAsync(
                    host, candidates, route, existingRecipe, state, settings, write, steps, debug, progress, cancellationToken, trialCtx)
                    .ConfigureAwait(false);
            }

            return null;
        }

        steps.Add(new($"DNS {match.Label}", true, $"даёт {match.Address} — {Said(match.Report)}", RouteTry.Dns));

        if (!CanApplyRouteDns(settings))
        {
            var advice = WhyNoRouteDns(settings, match.Label);
            var msg = $"С текущим DNS {host} не открывается, а через {match.Label} ({match.Address}) открывается. {advice} Маршрут не менял.";
            return new(host, steps, null, false, msg, Advice: advice, Dns: match.RuleDns, DnsLabel: match.Label);
        }

        var keepRecipe = route == RoutingMode.Desync
            && !string.IsNullOrWhiteSpace(existingRecipe)
            && !existingRecipe.Trim().Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase)
                ? existingRecipe.Trim()
                : null;
        var recipeTitle = keepRecipe is null ? null : RecipeCatalog.Find(keepRecipe)?.Title ?? keepRecipe;

        if (!write)
        {
            return new(host, steps, null, true,
                $"{host} открывается с DNS «{match.Label}» ({match.Address}) без смены пути ({Word(route)}).",
                Recipe: recipeTitle,
                Found: route,
                RecipeId: keepRecipe,
                Dns: match.RuleDns,
                DnsLabel: match.Label);
        }

        Save(host, route, keepRecipe, dns: match.RuleDns);

        return new(host, steps, route, true,
            $"{host} не открылся с текущим DNS, а {match.Label} даёт {match.Address}, и сайт на нём открывается. "
            + $"Записал точечный DNS «{match.Label}» для {RuleValue(host)} (маршрут «{Word(route)}») — "
            + "заработает после перезапуска движков.",
            Recipe: recipeTitle,
            Found: route,
            RecipeId: keepRecipe,
            Dns: match.RuleDns,
            DnsLabel: match.Label);
    }

    /// <summary>
    /// Пробует связку «другой DNS + десинк (пресет или верхние рецепты)» на TCP-живых новых адресах.
    /// Перед запуском рецептов отсеивает адреса с блоком по IP (<see cref="BlockCheck.ClassifyTlsAtAsync"/>).
    /// </summary>
    private static async Task<SiteFixResult?> TryDnsWithDesyncAsync(
        string host,
        IReadOnlyList<DnsProbeMatch> candidates,
        RoutingMode route,
        string? existingRecipe,
        SupervisorState state,
        AppSettings settings,
        bool write,
        StepLog steps,
        List<string> debug,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        TrialContext? trialCtx = null)
    {
        if (trialCtx?.TrialBrokenReason is { Length: > 0 } priorFailure)
        {
            debug.Add($"dns+десинк: {priorFailure}");
            return null;
        }

        if (WhyNoTrial(state, Environment.IsPrivilegedProcess) is { } why)
        {
            if (trialCtx is not null)
                trialCtx.TrialBrokenReason = why;
            debug.Add($"dns+десинк: {why}");
            return null;
        }

        bool hasNonPassRecipe = !string.IsNullOrWhiteSpace(existingRecipe)
            && !existingRecipe.Trim().Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase);

        foreach (var cand in candidates.Take(MaxComboCandidates))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (trialCtx?.TrialBrokenReason is not null)
                break;

            if (!System.Net.IPAddress.TryParse(cand.Address, out var ip))
                continue;

            var effectiveKind = cand.Report.Kind;
            if (effectiveKind is not (BlockKind.Stall or BlockKind.Throttled))
            {
                progress?.Report($"Проверяю, режут ли {cand.Address} ({cand.Label}) по адресу или по имени…");
                var (tlsKind, tlsDetail) = await BlockCheck.ClassifyTlsAtAsync(ip, cancellationToken).ConfigureAwait(false);
                debug.Add($"dns+десинк {cand.Label} ({cand.Address}): {tlsKind} — {tlsDetail}");

                if (tlsKind is BlockKind.TlsByAddress or BlockKind.LongHello)
                    continue;

                effectiveKind = tlsKind;
            }
            else
            {
                debug.Add($"dns+десинк {cand.Label} ({cand.Address}): заморозка/замедление после TLS — пробую рецепты");
            }

            var targetLabel = $"DNS {cand.Label} ({cand.Address})";
            (string? Id, string Title, string Detail)? found = null;

            // Если маршрут был «напрямую» (или на десинке стоял чужой рецепт), сперва пробуем десинк пресета.
            if (route != RoutingMode.Desync || hasNonPassRecipe)
            {
                var presetStep = new RoutePlanStep(RouteTry.Preset, [], "десинк пресета");
                found = await TryDesyncAsync(host, presetStep, state, settings, steps, progress, cancellationToken,
                    targetIp: ip, targetLabel: targetLabel, trialCtx: trialCtx).ConfigureAwait(false);
                if (trialCtx?.TrialBrokenReason is not null)
                    break;
            }

            if (found is null)
            {
                var order = effectiveKind == BlockKind.TlsDpi
                    ? RoutePlan.ClientHelloOrder
                    : RoutePlan.WhiteNameOrder;
                var recipesStep = new RoutePlanStep(RouteTry.Recipes, order, "рецепты десинка на адресе другого DNS");
                var skipRecipe = route == RoutingMode.Desync ? existingRecipe : null;
                found = await TryDesyncAsync(host, recipesStep, state, settings, steps, progress, cancellationToken,
                    skipRecipe: skipRecipe, targetIp: ip, targetLabel: targetLabel, budget: ComboRecipeBudget, trialCtx: trialCtx).ConfigureAwait(false);
            }

            if (found is not { } ok)
                continue;

            var recipeTitle = ok.Id is null ? null : ok.Title;
            var withWhat = ok.Id is null ? "десинком пресета" : $"рецептом «{ok.Title}»";

            if (!write)
            {
                return new(host, steps, null, true,
                    $"{host} открывается с DNS «{cand.Label}» ({cand.Address}) и {withWhat} ({ok.Detail}).",
                    Recipe: recipeTitle,
                    Found: RoutingMode.Desync,
                    RecipeId: ok.Id,
                    Dns: cand.RuleDns,
                    DnsLabel: cand.Label);
            }

            Save(host, RoutingMode.Desync, ok.Id, dns: cand.RuleDns);

            return new(host, steps, RoutingMode.Desync, true,
                $"{host} открывается на адресе {cand.Address} от {cand.Label} с {withWhat} ({ok.Detail}). "
                + $"Записал маршрут «десинк»{(ok.Id is null ? string.Empty : $" с рецептом «{ok.Title}»")} "
                + $"и DNS «{cand.Label}» для {RuleValue(host)} — заработает после перезапуска движков.",
                Recipe: recipeTitle,
                Found: RoutingMode.Desync,
                RecipeId: ok.Id,
                Dns: cand.RuleDns,
                DnsLabel: cand.Label);
        }

        return null;
    }

    private static string WhyNoRouteDns(AppSettings settings, string resolverLabel)
    {
        if (!settings.NeedsProxy && !settings.NeedsDnsEngine)
            return $"Включите «DNS-движок NetZapret» на вкладке DNS и выберите {resolverLabel} (или назначьте его этому маршруту).";

        if (settings.IgnoreRouteDns)
            return $"Выключите «Игнорировать DNS в маршрутах» на вкладке DNS (или выберите {resolverLabel} общим резолвером).";

        if (settings.UseRouterDns)
            return $"При включённом «DNS роутера» точечный DNS маршрута не действует — выберите {resolverLabel} резолвером движка на вкладке DNS.";

        if (settings.DnsCryptActive is not null)
            return $"При активном dnscrypt-proxy точечный DNS маршрута не действует — выберите {resolverLabel} на вкладке DNS.";

        if (settings.ModDnsActive is { IsLoopback: true })
            return $"При локальном DNS-прокси мода точечный DNS маршрута не действует — выберите {resolverLabel} на вкладке DNS.";

        return $"Выберите {resolverLabel} резолвером движка на вкладке DNS и перезапустите движки.";
    }

    /// <summary>
    /// Закрыто — кем: провайдером или нашим же десинком? Закрыл десинк — итог с секцией.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Обсуждение №52: на все имена Discord «порт 443 закрыт» и совет VPN, а порт
    /// закрывала секция пресета «discord.com (IP fallback)» подделкой SYN. Проба
    /// «как есть» идёт через весь пресет и не знает, кто закрыл. Здесь тот же
    /// вопрос задаётся с портов пробы, которые основной winws2 не перехватывает
    /// (<see cref="ProbePorts"/>), через Wi-Fi: это путь мимо десинка, и прав
    /// администратора он не требует. Мимо десинка встало то, что через него
    /// не встало (TCP при закрытом порте, рукопожатие при «режут адрес»), — закрыли мы.
    /// </para>
    /// <para>
    /// Тогда ничего не пишется: «напрямую» не поможет (SYN имени не несёт,
    /// щит его не узнаёт), а VPN «открыл» бы и записал бы лишнее. Говорится,
    /// какая секция берёт адрес (<see cref="SynSections"/>) и какой частью
    /// «Маршрутов» её выключить; выключать ли — решать человеку: на той же
    /// секции держится голос Discord. Вживую не проверено — у владельца
    /// с IP fallback всё открывается.
    /// </para>
    /// </remarks>
    private static async Task<SiteFixResult?> OursAsync(
        string host,
        TargetReport now,
        RoutingMode route,
        SupervisorState state,
        AppSettings settings,
        StepLog steps,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        System.Net.IPAddress? targetIp = null,
        bool syntheticProbe = false,
        TrialContext? trialCtx = null)
    {
        if (route == RoutingMode.Proxy || !settings.NeedsDesync
            || now.Kind is not (BlockKind.Full or BlockKind.HttpsPort or BlockKind.TlsByAddress)
            || state.Services.FirstOrDefault(s => s.Name == "winws2") is not { KeepsProbesOut: true })
        {
            return null;
        }

        progress?.Report($"Пробую {host} мимо десинка…");

        var around = targetIp is not null
            ? await BlockCheck.TrialAtAsync(host, targetIp, cancellationToken)
            : await BlockCheck.ProbeAroundTunnelAsync(host, null, desync: false, cancellationToken);
        if (syntheticProbe)
            around = NormalizeSyntheticProbeReport(around);

        // Сравнивается та стадия, на которой закрыто «как есть». Не встал TCP —
        // смотрим TCP: имя, которое провайдер режет по имени, мимо десинка рукопожатие
        // не пройдёт и так (замер 05.11: discord.com мимо десинка — TCP есть, TLS
        // молчит). Так и было в №52: TCP глушила наша секция, имя резал провайдер,
        // а лечила его секция по имени — когда до неё доходило.
        bool tcpStage = now.Kind is BlockKind.Full or BlockKind.HttpsPort;
        bool opens = tcpStage ? around.Tcp.Ok : around.Tls.Ok;

        steps.Add(new("мимо десинка", opens,
            (opens ? (tcpStage ? "соединение встаёт" : "рукопожатие проходит") : "так же закрыто")
                + $" — {Said(around)}",
            RouteTry.Around));

        if (!opens)
            return null;

        var address = now.Answered ?? now.Addresses.FirstOrDefault();
        var section = address is null ? null : SectionAt(address, settings, trialCtx);

        string who = section is null
            ? "секция пресета по адресам (какая — не нашёл)"
            : $"секция пресета «{section.Section}» по списку {section.List}";

        string fix = section?.Part is { } part
            ? $"Выключите в «Маршрутах» часть «{section.Service} — {part.Name}»: с ней гаснет и эта секция "
                + "(после перезапуска движков)." + (part.Note is { } note ? $" Учтите: {note}." : string.Empty)
            : "Части в «Маршрутах» с этим списком нет — секцию убирает только другой пресет.";

        return new(host, steps, null, false,
            $"{host} закрывает наш десинк, а не провайдер: мимо десинка "
            + (tcpStage ? "соединение встаёт" : "рукопожатие проходит") + $", через него — {now.Describe()}. "
            + $"Адрес {address ?? "имени"} забирает {who} ещё на SYN, до имени, — поэтому «напрямую» тут "
            + "не поможет. Без неё имя поведёт секция пресета по имени, если она есть. "
            + fix,
            Advice: fix,
            Ours: section?.Section ?? "секция по адресам");
    }

    /// <summary>Секция выбранного пресета, которая берёт SYN к адресу на 443; уже выключенные «Маршрутами» — не в счёт.</summary>
    private static SynSection? SectionAt(string address, AppSettings settings, TrialContext? trialCtx = null)
    {
        try
        {
            if (!System.Net.IPAddress.TryParse(address, out var ip))
                return null;

            var ctx = trialCtx ?? new TrialContext(settings);
            if (!ctx.TryLoad(out var paths, out var preset, out _))
                return null;

            return SynSections.Find(preset, paths.Root, ip, 443);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Пробует пин сервиса: имя решения на его адресах — сперва под текущим десинком,
    /// а если адрес отвечает по TCP, но рвётся по TLS / заморозке, пробует пресет и верхние рецепты на этом IP.
    /// </summary>
    /// <remarks>
    /// Через основной десинк (<see cref="BlockCheck.CheckAtAsync"/>) — так пин сервиса
    /// и пойдёт после записи: строка с пометкой десинка, рецепт секции по имени.
    /// Имя — само проверяемое (или его пара с/без www), если оно в решении, иначе первое имя решения:
    /// пример маршрута («media.discordapp.net») в решении бывает не всегда.
    /// Только IPv4: адреса IPv6 без IPv6 в сети не годятся, а проверять его
    /// наличие ради трёх проб — лишняя секунда.
    /// </remarks>
    private static async Task<(string Name, string Address, string? RecipeId, string? RecipeTitle, bool UsedPresetTrial)?> TryServicePinAsync(
        string host,
        PinSolution solution,
        RoutingMode route,
        string? existingRecipe,
        SupervisorState state,
        AppSettings settings,
        bool recipes,
        StepLog steps,
        List<string> debug,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        TrialContext? trialCtx = null)
    {
        var entries = PinSolutions.Entries(solution, haveIpV6: false);
        var bare = StripWww(host);

        var name = entries.ContainsKey(host) ? host
            : entries.ContainsKey("www." + bare) ? "www." + bare
            : entries.ContainsKey(bare) ? bare
            : entries.Keys.FirstOrDefault();

        if (name is null)
            return null;

        var desyncCandidates = new List<(string Address, System.Net.IPAddress Ip, TargetReport Report)>();

        foreach (var address in entries[name].Take(3))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!System.Net.IPAddress.TryParse(address, out var ip))
                continue;

            progress?.Report($"Пробую {name} на адресе самого сервиса {address}…");

            TargetReport report;
            using (ProbePorts.Through(PhysicalNetwork.Interface()))
                report = await BlockCheck.CheckAtAsync(name, ip, cancellationToken);
            bool works = report.Opens;

            steps.Add(new($"пин сервиса {address}", works, Said(report), RouteTry.ServicePin));

            // Если текущий маршрут не на десинке, CheckAtAsync прошёл БЕЗ десинка: прежде чем
            // записывать Mode = Desync (nz:desync), убеждаемся пробным winws2, что десинк не ломает этот IP.
            if (works)
            {
                if (route == RoutingMode.Desync || !settings.NeedsDesync || !recipes)
                    return (name, address, null, null, false);

                if (trialCtx?.TrialBrokenReason is null && WhyNoTrial(state, Environment.IsPrivilegedProcess) is null)
                {
                    var presetStep = new RoutePlanStep(RouteTry.Preset, [], "десинк пресета");
                    if (await TryDesyncAsync(name, presetStep, state, settings, steps, progress, cancellationToken,
                        targetIp: ip, targetLabel: $"пин сервиса {address}", trialCtx: trialCtx).ConfigureAwait(false) is not null)
                    {
                        return (name, address, null, null, true);
                    }

                    desyncCandidates.Add((address, ip, report));
                    continue;
                }

                return (name, address, null, null, false);
            }

            if (DnsRouteProbe.CanTryDesyncOn(report))
                desyncCandidates.Add((address, ip, report));
        }

        if (desyncCandidates.Count == 0 || !settings.NeedsDesync || !recipes)
            return null;

        if (trialCtx?.TrialBrokenReason is { Length: > 0 } priorFailure)
        {
            debug.Add($"пин сервиса + десинк: {priorFailure}");
            return null;
        }

        if (WhyNoTrial(state, Environment.IsPrivilegedProcess) is { } why)
        {
            if (trialCtx is not null)
                trialCtx.TrialBrokenReason = why;
            debug.Add($"пин сервиса + десинк: {why}");
            return null;
        }

        bool hasNonPassRecipe = !string.IsNullOrWhiteSpace(existingRecipe)
            && !existingRecipe.Trim().Equals(RecipeCatalog.Pass, StringComparison.OrdinalIgnoreCase);

        foreach (var cand in desyncCandidates.OrderBy(c => c.Report.Kind is BlockKind.Stall or BlockKind.Throttled ? 0 : 1).Take(MaxComboCandidates))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (trialCtx?.TrialBrokenReason is not null)
                break;

            var effectiveKind = cand.Report.Kind;
            if (effectiveKind == BlockKind.None)
            {
                // Адрес уже открылся напрямую без десинка, но пресет его сломал — проверять
                // чужими именами незачем, сразу пробуем рецепты рукопожатия.
                effectiveKind = BlockKind.TlsDpi;
                debug.Add($"пин сервиса {cand.Address}: открывается без десинка — подбираю совместимый рецепт");
            }
            else if (effectiveKind is not (BlockKind.Stall or BlockKind.Throttled))
            {
                progress?.Report($"Проверяю, режут ли адрес пина {cand.Address} по IP или по имени…");
                var (tlsKind, tlsDetail) = await BlockCheck.ClassifyTlsAtAsync(cand.Ip, cancellationToken).ConfigureAwait(false);
                debug.Add($"пин сервиса {cand.Address}: {tlsKind} — {tlsDetail}");

                if (tlsKind is BlockKind.TlsByAddress or BlockKind.LongHello)
                    continue;

                effectiveKind = tlsKind;
            }
            else
            {
                debug.Add($"пин сервиса {cand.Address}: заморозка/замедление после TLS — пробую рецепты");
            }

            var targetLabel = $"пин сервиса {cand.Address}";

            // Если cand.Report.Kind == BlockKind.None, пресет на этом IP уже пробовали выше.
            if (cand.Report.Kind != BlockKind.None && (route != RoutingMode.Desync || hasNonPassRecipe))
            {
                var presetStep = new RoutePlanStep(RouteTry.Preset, [], "десинк пресета");
                if (await TryDesyncAsync(name, presetStep, state, settings, steps, progress, cancellationToken,
                    targetIp: cand.Ip, targetLabel: targetLabel, trialCtx: trialCtx).ConfigureAwait(false) is not null)
                {
                    return (name, cand.Address, null, null, true);
                }

                if (trialCtx?.TrialBrokenReason is not null)
                    break;
            }

            var order = effectiveKind == BlockKind.TlsDpi
                ? RoutePlan.ClientHelloOrder
                : RoutePlan.WhiteNameOrder;
            var recipesStep = new RoutePlanStep(RouteTry.Recipes, order, "рецепты десинка для пина сервиса");
            var skipRecipe = route == RoutingMode.Desync ? existingRecipe : null;

            if (await TryDesyncAsync(name, recipesStep, state, settings, steps, progress, cancellationToken,
                skipRecipe: skipRecipe, targetIp: cand.Ip, targetLabel: targetLabel, budget: ComboRecipeBudget, trialCtx: trialCtx).ConfigureAwait(false)
                is { } found)
            {
                return (name, cand.Address, found.Id, found.Id is null ? null : found.Title, false);
            }
        }

        return null;
    }

    /// <summary>
    /// Записывает пин сервиса в <c>rules.user.yaml</c> на список части и убирает перекрывающие
    /// доменные правила того же сайта, чтобы они не заслонили новое правило списка.
    /// </summary>
    /// <returns>Было ли удалено перекрывающее доменное правило.</returns>
    private static bool DomainRuleCoversHost(UserRuleEntry entry, string host, string bare)
    {
        if (entry.Match != MatchKind.Domain)
            return false;

        if (entry.Matches(RuleValue(host)) || entry.Matches(bare) || entry.Matches("www." + bare))
            return true;

        try
        {
            var glob = GlobMatcher.Compile(entry.Value);
            return glob.IsMatch(host) || glob.IsMatch(bare) || glob.IsMatch("www." + bare);
        }
        catch (RuleConfigurationException)
        {
            return false;
        }
    }

    internal static bool ApplySaveServicePin(
        UserRulesFile file,
        string list,
        string host,
        string solutionId,
        string? recipe = null,
        string? before = null)
    {
        file.SetSpecial(MatchKind.HostList, list, RouteSpecial.ServicePin, recipe: recipe, pin: solutionId, before: before);

        var bare = StripWww(host);
        var shadows = file.Entries
            .Where(e => DomainRuleCoversHost(e, host, bare))
            .Select(e => e.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var shadow in shadows)
            file.Remove(MatchKind.Domain, shadow);

        return shadows.Count > 0;
    }

    /// <summary>Ставит пин сервиса в hosts и записывает правило части; не вышло — почему.</summary>
    private static async Task<(string? Error, bool RemovedShadow)> SaveServicePinAsync(
        string list,
        string host,
        PinSolution solution,
        string? recipe,
        CancellationToken cancellationToken)
    {
        var entry = new UserRuleEntry
        {
            Match = MatchKind.HostList,
            Value = list,
            Mode = RoutingMode.Desync,
            Recipe = recipe,
            Special = RouteSpecial.ServicePin,
            Pin = solution.Id,
        };

        UserRulesFile file;
        try
        {
            file = UserRulesFile.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
        {
            return ("rules.user.yaml не прочитался: " + ex.GetBaseException().Message, false);
        }

        var bare = StripWww(host);
        var oldRelays = file.Entries
            .Where(e => e.Special == RouteSpecial.RelayPin
                && ((e.Match == MatchKind.HostList && e.Matches(list)) || DomainRuleCoversHost(e, host, bare)))
            .ToList();

        var removedOldRelays = new List<UserRuleEntry>();
        foreach (var oldRelay in oldRelays)
        {
            try
            {
                if (RoutePins.Remove(oldRelay).Count > 0)
                    removedOldRelays.Add(oldRelay);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        void RestoreOldRelays()
        {
            foreach (var oldRelay in removedOldRelays)
            {
                try { RoutePins.Apply(oldRelay, haveIpV6: false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        try
        {
            bool haveIpV6 = await HostsEditor.HasIpV6Async(cancellationToken).ConfigureAwait(false);
            var result = RoutePins.Apply(entry, haveIpV6);

            if (result?.Reverted is { } reverted)
            {
                RestoreOldRelays();
                return ("hosts откатили сразу после записи: " + reverted, false);
            }
        }
        catch (UnauthorizedAccessException)
        {
            RestoreOldRelays();
            return ("hosts не записался: нужны права администратора", false);
        }
        catch (IOException ex)
        {
            RestoreOldRelays();
            return ("hosts не записался: " + ex.Message, false);
        }

        var within = NetZapret.Core.Services.ServiceCatalog.All
            .SelectMany(s => s.Parts)
            .FirstOrDefault(p => string.Equals(p.List, list, StringComparison.OrdinalIgnoreCase))?.Within;

        try
        {
            bool removedShadow = ApplySaveServicePin(file, list, host, solution.Id, recipe, within);
            file.Save();
            HostsEditor.FlushDns();
            return (null, removedShadow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
        {
            try { RoutePins.Remove(entry); } catch (Exception) { }
            RestoreOldRelays();
            HostsEditor.FlushDns();
            return ("rules.user.yaml не записался: " + ex.GetBaseException().Message, false);
        }
    }

    /// <summary>
    /// Пробует посредников: что они отдают имени сейчас — и открывается ли через это сайт.
    /// </summary>
    /// <remarks>
    /// Проба мимо десинка (<see cref="PinPicker.ProbeAsync"/>, порты пробы) — тем путём,
    /// каким пин посредника пойдёт после записи: щитом. Проверка на робота засчитана:
    /// сайт ответил сам, а браузер её пройдёт (у Claude через Zapret DNS так и есть).
    /// Не больше шести адресов — посредников восемь, и подбор не должен бить их залпом.
    /// </remarks>
    private static async Task<(string Id, string Name, string Address, string Detail)?> TryRelayAsync(
        string host,
        StepLog steps,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report($"Спрашиваю посредников (Zapret DNS, Comss и других), что они отдают {host}…");

        var candidates = (await IntermediaryDns.AskAsync(host, cancellationToken))
            .DistinctBy(c => c.Address, StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();

        if (candidates.Count == 0)
        {
            steps.Add(new("пин посредника", false, "ни один посредник не отдаёт этому имени свой прокси", RouteTry.RelayPin));
            return null;
        }

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relayObj = RoutePins.Relay(candidate.Via);
            var id = relayObj?.Key ?? candidate.Via ?? candidate.Label;
            var name = relayObj?.Name ?? candidate.Label;
            progress?.Report($"Пробую {host} через посредника {name} ({candidate.Address}) мимо десинка…");

            var probe = await PinPicker.ProbeAsync(candidate, host, cancellationToken);
            bool works = probe.Verdict is PinVerdict.Works or PinVerdict.Challenge;

            steps.Add(new($"посредник {name} {candidate.Address}", works, probe.Detail, RouteTry.RelayPin));

            if (works)
                return (id, name, candidate.Address, probe.Detail);
        }

        return null;
    }

    /// <summary>
    /// Имена для пина посредника: само имя и его www, а у маршрута — зоны его списка.
    /// </summary>
    /// <remarks>
    /// Всем — один адрес (решение 10.10: одному сайту — одни пины, <see cref="PinPicker.OneAddress"/>).
    /// hosts зон не знает: каждое имя прибивается отдельно, и голая зона www не покрывает,
    /// а сайты сплошь переадресуют туда.
    /// </remarks>
    private static IReadOnlyDictionary<string, string> RelayHosts(string host, string? list, string address)
    {
        var names = new List<string> { host };

        if (list is not null)
        {
            try
            {
                names.AddRange(HostListReader.Read(list, ZapretPaths.Discover()?.Root, out _)
                    .Select(d => d.TrimStart('*', '.').ToLowerInvariant())
                    .Where(d => d.Contains('.') && !System.Net.IPAddress.TryParse(d, out _)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Без списка — только само имя.
            }
        }

        var apex = StripWww(host);
        names.Add(apex);

        names.AddRange(names.Where(n => n.Count(c => c == '.') == 1).Select(n => "www." + n).ToList());

        return names
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(n => n, _ => address, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Пин посредника имени: hosts, затем правило; не вышло — почему.</summary>
    private static string? SaveRelay(string host, string relay, IReadOnlyDictionary<string, string> hosts)
    {
        var entry = new UserRuleEntry
        {
            Match = MatchKind.Domain,
            Value = RuleValue(host),
            Mode = RoutingMode.Direct,
            Special = RouteSpecial.RelayPin,
            Pin = relay,
            PinHosts = hosts.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)[p.Value], StringComparer.OrdinalIgnoreCase),
        };

        UserRulesFile file;
        try
        {
            file = UserRulesFile.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
        {
            return "rules.user.yaml не прочитался: " + ex.GetBaseException().Message;
        }

        try
        {
            var result = RoutePins.Apply(entry, haveIpV6: false);

            if (result?.Reverted is { } reverted)
                return reverted;
        }
        catch (UnauthorizedAccessException)
        {
            return "hosts не записался: нужны права администратора";
        }
        catch (IOException ex)
        {
            return "hosts не записался: " + ex.Message;
        }

        try
        {
            file.SetSpecial(entry.Match, entry.Value, RouteSpecial.RelayPin, pin: relay, hosts: entry.PinHosts);
            file.Save();
            HostsEditor.FlushDns();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RuleConfigurationException)
        {
            try { RoutePins.Remove(entry); } catch (Exception) { }
            HostsEditor.FlushDns();
            return "rules.user.yaml не записался: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>Пробует имя на запасных адресах Cloudflare; первый открывший — ответ.</summary>
    /// <remarks>
    /// Открывший — рукопожатие и ответ сайта без стены робота, и браузерное приветствие тоже
    /// (<see cref="BlockCheck.CheckAtAsync"/>). 403 без страны засчитан: на своём
    /// адресе связи не было вовсе, а отказ словами — уже ответ сайта
    /// (www.patreon.com 05.11: свой адрес молчит 8 с, запасной — 403 самого сайта).
    /// </remarks>
    internal static bool SpareOpens(TargetReport report) =>
        report.Opens || report.Kind == BlockKind.Forbidden;

    private static async Task<string?> TrySpareAsync(
        string host,
        IReadOnlySet<string> knownAddresses,
        StepLog steps,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());
        foreach (var spare in CloudflareNet.Spares.Where(a => !knownAddresses.Contains(a)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Пробую {host} на запасном адресе Cloudflare {spare}…");

            var report = await BlockCheck.CheckAtAsync(host, System.Net.IPAddress.Parse(spare), cancellationToken);
            bool works = SpareOpens(report);

            steps.Add(new($"запасной адрес {spare}", works, Said(report), RouteTry.CloudflareSpare));

            if (works)
                return spare;
        }

        return null;
    }

    /// <summary>Прибивает имя к адресу с десинком; не вышло — почему.</summary>
    /// <remarks>
    /// С пометкой десинка (<see cref="HostsEditor.PinWithDesync"/>): адрес — самого
    /// Cloudflare, а не посредника, и щит такой пин брать не должен — рецепт
    /// секции по имени имени по-прежнему нужен.
    /// </remarks>
    private static string? Pin(string host, string address)
    {
        try
        {
            var result = HostsEditor.PinWithDesync(
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) { [host] = [address] });

            if (result.Reverted is { } reverted)
                return reverted;

            HostsEditor.FlushDns();
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "hosts не записался: нужны права администратора";
        }
        catch (IOException ex)
        {
            return "hosts не записался: " + ex.Message;
        }
    }

    internal static void ApplySave(UserRulesFile file, string host, RoutingMode mode, string? recipe = null, string? dns = null)
    {
        // При переводе маршрута на VPN прежний точечный dns: (если не передан явно)
        // снимаем — иначе маршрут «через VPN» останется прибитым к старому прямому резолверу.
        // При Direct/Desync прежний пользовательский dns: сохраняем.
        bool clearDns = mode == RoutingMode.Proxy && string.IsNullOrWhiteSpace(dns);
        file.Set(MatchKind.Domain, RuleValue(host), mode, recipe, dns: dns, clearDns: clearDns);
    }

    private static void Save(string host, RoutingMode mode, string? recipe = null, string? dns = null)
    {
        var file = UserRulesFile.Load();
        ApplySave(file, host, mode, recipe, dns);
        file.Save();
    }

    private static string Word(RoutingMode mode) => mode switch
    {
        RoutingMode.Proxy => "через VPN",
        RoutingMode.Desync => "десинк",
        _ => "напрямую",
    };
}

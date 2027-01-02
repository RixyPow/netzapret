using System.Collections.ObjectModel;
using NetZapret.Core.Rules;

namespace NetZapret.Core;

/// <summary>Раздел программы и его значок из бокового меню (используется как запасной значок переключателей).</summary>
public sealed record QuickSwitchSection(
    string Id,
    string Title,
    string? IconGlyph,
    string? IconShape = null);

/// <summary>Описание одного настраиваемого мини-переключателя для карточки «Быстрые переключатели» на «Главной».</summary>
public sealed record QuickSwitchSpec(
    string Id,
    string Title,
    string ChipLabel,
    string SectionId,
    string Description,
    string? IconGlyph = null,
    string? IconShape = null,
    bool RequiresEngineRestart = true);

/// <summary>Живое окружение окна для расчёта статуса чипов (то, чего нет в файле настроек).</summary>
public sealed record QuickSwitchRuntime(
    bool Running = false,
    bool TgProxyRunning = false,
    bool? AutostartInstalled = null,
    string ThemeId = "dark",
    bool ThemeWideDefault = true);

/// <summary>Вычисленное визуальное состояние чипа-переключателя.</summary>
public sealed record QuickSwitchState(
    bool IsOn,
    string ToneKey,
    string Label,
    string Tooltip);

/// <summary>Дополнительные действия окна после переключения настройки с «Главной».</summary>
[Flags]
public enum QuickSwitchEffect
{
    None = 0,
    OfferRestart = 1 << 0,
    SyncTelegramProxy = 1 << 1,
    RefreshModes = 1 << 2,
    RefreshMotion = 1 << 3,
    ReapplyTheme = 1 << 4,
    RefreshHomeWidth = 1 << 5,
    ToggleRailCompact = 1 << 6,
    ToggleAutostart = 1 << 7,
    ApplyUiAutomation = 1 << 8,
    OpenSection = 1 << 9,
}

/// <summary>Итог нажатия по мини-переключателю.</summary>
public sealed record QuickSwitchToggleOutcome(
    bool Applied,
    string Message,
    string? OfferReason = null,
    QuickSwitchEffect Effects = QuickSwitchEffect.None,
    string? OpenSection = null);

/// <summary>
/// Каталог, порядок, значки и логика переключения для карточки «Быстрые переключатели»
/// продвинутого вида «Главной». Переключатели без собственного значка автоматически
/// наследуют значок вкладки, из которой они взяты.
/// </summary>
public static class HomeQuickSwitches
{
    /// <summary>Ключ векторного значка Telegram из словаря ресурсов окна.</summary>
    public const string TelegramPlaneShape = "TelegramPlane";

    /// <summary>Набор по умолчанию (6 компактных чипов, помещающихся в одну строку на 817 пкс).</summary>
    public static readonly IReadOnlyList<string> DefaultIds =
    [
        "desync.game_filter",
        "tg.enabled",
        "vpn.local_proxy",
        "dns.leak_guard",
        "vpn.kill_switch",
        "vpn.all_traffic",
    ];

    /// <summary>Разделы программы со значками, совпадающими с боковым меню MainWindow.</summary>
    public static readonly IReadOnlyList<QuickSwitchSection> Sections =
    [
        new("vpn", "VPN", "\uE774"),
        new("desync", "Десинк", "\uE9E9"),
        new("tgproxy", "TG Proxy", null, TelegramPlaneShape),
        new("dns", "DNS", "\uE968"),
        new("hosts", "Файл hosts", "\uE8A5"),
        new("routes", "Маршруты", "\uE816"),
        new("look", "Оформление", "\uE790"),
        new("more", "Ещё", "\uE713"),
        new("mods", "Моды", "\uEA86"),
    ];

    private static readonly ReadOnlyDictionary<string, QuickSwitchSection> SectionMap =
        new(Sections.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase));

    /// <summary>Полный каталог встроенных переключателей со всей программы.</summary>
    public static readonly IReadOnlyList<QuickSwitchSpec> All =
    [
        // --- VPN ---
        new("vpn.local_proxy", "Локальный прокси (SOCKS5 / HTTP)", "Прокси :2080", "vpn",
            "Локальный SOCKS5/HTTP-прокси туннеля: приложения с прописанным прокси пойдут через VPN.",
            IconGlyph: "\uE71B"),
        new("vpn.kill_switch", "Kill switch (блокировка утечки)", "Kill switch", "vpn",
            "При падении туннеля закрывает выход в сеть фильтрами WFP, чтобы не раскрыть домашний адрес. Действует в «Туннеле» и с «Всё в VPN».",
            IconGlyph: "\uE72E"),
        new("vpn.all_traffic", "Всё в VPN (без исключений)", "Всё в VPN", "vpn",
            "Временно направляет весь трафик через туннель, включая российские сервисы и десинк.",
            IconGlyph: "\uE774"),
        new("vpn.warp", "Cloudflare WARP вместо подписок", "WARP", "vpn",
            "Переводит туннель на бесплатный выход Cloudflare WARP, ставя подписки на паузу.",
            IconGlyph: "\uE753"),
        new("vpn.foreign_only", "Только зарубежные серверы", "Зарубежные", "vpn",
            "Исключает российские серверы из автоподбора, чтобы зарубежные сервисы не отказывали по стране."),
        new("vpn.stable_first", "Сначала стабильные серверы", "Стабильные", "vpn",
            "Ставит мигающие серверы после стабильных в автоподборе и быстрой смене.",
            IconGlyph: "\uE9D9"),
        new("vpn.hide_ru", "Прятать VPN от российских приложений", "Прятать VPN", "vpn",
            "Пускает проверочные домены российских приложений напрямую, чтобы они видели домашний адрес."),
        new("vpn.local_proxy_lan", "Локальный прокси в локальной сети", "Прокси LAN", "vpn",
            "Открывает локальный прокси для других устройств в домашней сети (телефон, ТВ, консоль).",
            IconGlyph: "\uE701"),
        new("vpn.hybrid_proxy_only", "VPN только через локальный прокси", "Только прокси", "vpn",
            "В «Гибриде» туннель работает только для локального прокси, без перехвата системного TUN.",
            IconGlyph: "\uE71B"),
        new("vpn.bypass_dead", "Обход при падении туннеля", "Обход при сбое", "vpn",
            "Временно уводит трафик напрямую, если все серверы подписки перестали отвечать."),
        new("vpn.replace_silent", "Замена молчащему серверу", "Замена сервера", "vpn",
            "Если выбранный вручную сервер молчит, сторож временно переводит трафик на живой выход.",
            IconGlyph: "\uE8AB"),
        new("vpn.server_desync", "Десинк серверов VPN", "Десинк VPN", "vpn",
            "Пропускает подключения sing-box к TCP-серверам VPN через winws2.",
            IconGlyph: "\uE9E9"),
        new("vpn.fakeip_full", "FakeIP в режиме «Туннель»", "FakeIP", "vpn",
            "Выдаёт подставные адреса 198.18.x.x в полном туннеле (отключайте для игр, не любящих FakeIP)."),
        new("vpn.fakeip_memory", "Память подставных адресов", "Память FakeIP", "vpn",
            "Сохраняет таблицу подставных адресов между перезапусками sing-box."),
        new("vpn.selective", "Selective Routing (пулы)", "Пулы VPN", "vpn",
            "Включает распределение маршрутов по отдельным пулам серверов."),
        new("vpn.measure_on_start", "Замерять серверы при запуске", "Автозамер", "vpn",
            "Автоматически запускает бережный замер задержек серверов при старте окна.",
            IconGlyph: "\uEC4A", RequiresEngineRestart: false),
        new("vpn.verify_traffic", "Проверка прохода трафика при старте", "Проба старта", "vpn",
            "При подъёме туннеля ждёт реального ответа через выход перед отметкой «Работает»."),

        // --- Десинк ---
        new("desync.orchestra", "Оркестратор десинка (автоподбор)", "Оркестратор", "desync",
            "Включает самообучающийся C-оркестратор winws2 вместо статического пресета в режимах «Десинк» и «Гибрид».",
            IconGlyph: "\uE945"),
        new("desync.game_filter", "Game filter (игровые порты)", "Game filter", "desync",
            "Расширяет перехват десинка на игровые TCP/UDP-порты (1024–65535). По умолчанию выключен.",
            IconGlyph: "\uE7FC"),
        new("desync.optimize_winws", "Оптимизация запуска winws2", "Оптимиз. winws", "desync",
            "Переносит мелкие статические списки в память winws2 для быстрого запуска и меньшей нагрузки."),

        // --- TG Proxy ---
        new("tg.enabled", "Прокси Telegram", "TG Proxy", "tgproxy",
            "Локальный прокси Telegram Desktop (tg-ws-proxy) через WebSocket."),
        new("tg.always", "TG Proxy без движков", "TG всегда", "tgproxy",
            "Держит прокси Telegram запущенным окном даже при остановленных движках обхода.",
            RequiresEngineRestart: false),
        new("tg.lan", "TG Proxy из локальной сети", "TG LAN", "tgproxy",
            "Открывает прокси Telegram для телефона и других устройств в домашней сети.",
            IconGlyph: "\uE701"),
        new("tg.socks", "SOCKS5-вход TG Proxy", "TG SOCKS5", "tgproxy",
            "Поднимает дополнительный локальный SOCKS5-порт только для Telegram."),
        new("tg.auto_tune", "Автонастройка путей TG Proxy", "TG автопуть", "tgproxy",
            "Перед запуском проверяет прямой путь к DC Telegram и живые домены Cloudflare."),

        // --- DNS ---
        new("dns.leak_guard", "Защита от утечки DNS (WFP)", "Щит DNS", "dns",
            "Блокирует открытые DNS-запросы (порт 53) мимо движка sing-box фильтрами Windows.",
            IconGlyph: "\uEA18"),
        new("dns.engine_in_desync", "DNS-движок в «Десинке»", "DNS в Десинке", "dns",
            "Поднимает облегчённый sing-box ради шифрованного DNS даже без VPN."),
        new("dns.auto", "Автовыбор резолвера по задержке", "Авто DNS", "dns",
            "Автоматически подбирает самый быстрый рабочий DoH-резолвер."),
        new("dns.router", "Использовать DNS роутера", "DNS роутера", "dns",
            "Направляет DNS-запросы через проверенный домашний роутер."),
        new("dns.auto_desync_doh", "Автодесинк прямого DoH", "Десинк DoH", "dns",
            "Подставляет десинк к прямому DoH-резолверу, если оператор режет его по имени."),
        new("dns.ignore_route_dns", "Игнорировать DNS маршрутов", "Без DNS маршр.", "dns",
            "Отключает индивидуальные DNS-резолверы, назначенные отдельным маршрутам."),

        // --- Файл hosts ---
        new("hosts.auto_repin", "Автозамена пинов раз в 6 часов", "Автопины", "hosts",
            "Периодически проверяет адреса посредников в hosts и подменяет переставшие отвечать.",
            IconGlyph: "\uE718", RequiresEngineRestart: false),

        // --- Маршруты ---
        new("routes.learn_discord", "Автопополнение голоса Discord", "Discord голос", "routes",
            "Автоматически добавляет новые подсети голосовых серверов Discord из его журнала.",
            IconGlyph: "\uE720", RequiresEngineRestart: false),
        new("routes.learn_roblox", "Автопополнение серверов Roblox", "Roblox авто", "routes",
            "Добавляет подсети игровых серверов Roblox из журнала клиента.",
            RequiresEngineRestart: false),
        new("routes.learn_arc", "Автопополнение серверов ARC Raiders", "ARC авто", "routes",
            "Записывает подсети матчей ARC Raiders во время игры через наблюдение.",
            RequiresEngineRestart: false),
        new("routes.discord_restart", "Предлагать перезапуск Discord", "Рестарт Discord", "routes",
            "Показывает подсказку перезапустить клиент Discord после смены маршрута.",
            RequiresEngineRestart: false),

        // --- Оформление ---
        new("look.animations", "Анимации интерфейса", "Анимации", "look",
            "Включает или отключает плавные переходы, волну и анимации элементов окна.",
            IconGlyph: "\uE734", RequiresEngineRestart: false),
        new("look.blur", "Размытие стекла", "Стекло", "look",
            "Включает или выключает матовое размытие фона под карточками темы.",
            RequiresEngineRestart: false),
        new("look.background", "Фоновая картинка темы", "Обои темы", "look",
            "Показывает или скрывает фоновое изображение выбранной темы.",
            IconGlyph: "\uEB9F", RequiresEngineRestart: false),
        new("look.rail_compact", "Свёрнутое боковое меню", "Узкое меню", "look",
            "Сворачивает боковую панель навигации до одних значков.",
            IconGlyph: "\uE700", RequiresEngineRestart: false),
        new("look.home_full_width", "«Главная» на всю ширину", "Широкая Главная", "look",
            "Растягивает карточки «Главной» на всё окно вместо карточки с артом справа.",
            IconGlyph: "\uE740", RequiresEngineRestart: false),

        // --- Ещё ---
        new("more.autostart", "Автозапуск с Windows", "Автозапуск", "more",
            "Задача планировщика Windows с правами администратора — запускает обход при входе без UAC.",
            IconGlyph: "\uE945", RequiresEngineRestart: false),
        new("more.logs", "Вести журналы работы", "Журналы", "more",
            "Записывает журналы движков и супервизора на диск для диагностики.",
            IconGlyph: "\uE8FD"),
        new("more.updates", "Автопроверка обновлений", "Автообновления", "more",
            "Проверяет выход новых версий NetZapret на GitHub при старте окна.",
            IconGlyph: "\uE895", RequiresEngineRestart: false),
        new("more.notices", "Уведомления разработчика", "Уведомления", "more",
            "Проверяет объявления разработчика и ответы по отправленным отчётам.",
            IconGlyph: "\uEA8F", RequiresEngineRestart: false),
        new("more.report_offer", "Предлагать отправку отчёта", "Предлаг. отчёт", "more",
            "Показывает кнопку отправки отчёта разработчику при критических сбоях движков.",
            IconGlyph: "\uE724", RequiresEngineRestart: false),
        new("more.ui_automation", "Дерево доступности (UI Automation)", "Доступность", "more",
            "Открывает дерево окна для программ UI Automation (при экранном дикторе включается само).",
            RequiresEngineRestart: false),
    ];

    private static readonly ReadOnlyDictionary<string, QuickSwitchSpec> SpecMap =
        new(All.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase));

    /// <summary>Находит описание переключателя по его идентификатору.</summary>
    public static QuickSwitchSpec? Find(string? id) =>
        !string.IsNullOrWhiteSpace(id) && SpecMap.TryGetValue(id.Trim(), out var spec) ? spec : null;

    /// <summary>Возвращает метаданные раздела (или раздел «Ещё», если идентификатор неизвестен).</summary>
    public static QuickSwitchSection SectionOf(string? sectionId) =>
        !string.IsNullOrWhiteSpace(sectionId) && SectionMap.TryGetValue(sectionId.Trim(), out var sec)
            ? sec
            : SectionMap["more"];

    /// <summary>
    /// Возвращает итоговый значок переключателя: собственный, если задан,
    /// иначе значок вкладки, к которой переключатель относится.
    /// </summary>
    public static (string? Glyph, string? Shape) EffectiveIcon(QuickSwitchSpec spec)
    {
        if (!string.IsNullOrWhiteSpace(spec.IconGlyph) || !string.IsNullOrWhiteSpace(spec.IconShape))
            return (spec.IconGlyph, spec.IconShape);

        var section = SectionOf(spec.SectionId);
        return (section.IconGlyph, section.IconShape);
    }

    /// <summary>Возвращает действующий список выбранных встроенных переключателей в порядке показа.</summary>
    public static IReadOnlyList<string> ResolveSelected(IReadOnlyList<string>? configured)
    {
        if (configured is null)
            return DefaultIds;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(configured.Count);

        foreach (var raw in configured)
        {
            if (Find(raw) is { } spec && seen.Add(spec.Id))
                result.Add(spec.Id);
        }

        return result;
    }

    /// <summary>Готовит список к записи в <see cref="AppSettings.HomeQuickSwitches"/> (<c>null</c>, если совпадает со стандартным).</summary>
    public static IReadOnlyList<string>? NormalizeForSave(IEnumerable<string> selected)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clean = new List<string>();

        foreach (var raw in selected)
        {
            if (Find(raw) is { } spec && seen.Add(spec.Id))
                clean.Add(spec.Id);
        }

        if (clean.Count == DefaultIds.Count
            && clean.Zip(DefaultIds).All(p => string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return clean;
    }

    /// <summary>Стабильный ключ действия мода для списка скрытых чипов.</summary>
    public static string ModActionKey(string modId, string actionId) => $"mod:{modId}:{actionId}";

    /// <summary>Скрыл ли пользователь чип данного мода с «Главной».</summary>
    public static bool IsModActionHidden(AppSettings settings, string modId, string actionId)
    {
        if (settings.HomeHiddenModActions is not { Count: > 0 } hidden)
            return false;

        var key = ModActionKey(modId, actionId);
        return hidden.Any(h => string.Equals(h, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Вычисляет текущее состояние, цвет акцента, подпись и подсказку мини-переключателя.</summary>
    public static QuickSwitchState Evaluate(string id, AppSettings settings, QuickSwitchRuntime runtime)
    {
        var spec = Find(id);
        string fallbackLabel = spec?.ChipLabel ?? id;
        string fallbackTip = spec?.Description ?? string.Empty;

        switch (id.ToLowerInvariant())
        {
            case "desync.orchestra":
            {
                bool on = settings.DesyncEngine == DesyncEngineMode.Orchestra;
                string tone = !on ? "Muted" : settings.NeedsDesync && settings.OrchestraSupported ? "Accent" : "Warn";
                string tip = on && !settings.OrchestraSupported
                    ? "Нативный C-оркестратор доступен только на Windows."
                    : on && !settings.NeedsDesync
                        ? "Оркестратор включён, но в текущем режиме десинк выключен."
                        : fallbackTip;
                return new(on, tone, fallbackLabel, tip);
            }

            case "desync.game_filter":
            {
                bool on = settings.GameFilter;
                string tone = !on ? "Muted" : settings.NeedsDesync ? "Accent" : "Warn";
                string tip = on && !settings.NeedsDesync
                    ? "Game filter включён, но в текущем режиме десинк не работает."
                    : fallbackTip;
                return new(on, tone, fallbackLabel, tip);
            }

            case "tg.enabled":
            {
                bool on = settings.TelegramProxy;
                bool warn = on && (!settings.NeedsDesync || (runtime.Running && !settings.TelegramProxyAlways && !runtime.TgProxyRunning));
                string tone = !on ? "Muted" : warn ? "Warn" : "Accent";
                string tip = !on
                    ? fallbackTip
                    : runtime.TgProxyRunning
                        ? $"TG Proxy работает на 127.0.0.1:{settings.TelegramProxyPort}."
                        : !settings.NeedsDesync
                            ? "TG Proxy включён, но без десинка его соединения к Cloudflare режет DPI."
                            : "TG Proxy включён — поднимется после запуска/перезапуска движков.";
                return new(on, tone, fallbackLabel, tip);
            }

            case "vpn.local_proxy":
            {
                bool on = settings.LocalProxyOn;
                bool active = settings.LocalProxyActive && settings.NeedsProxy;
                var addr = LocalProxy.Address(settings.LocalProxyPort);
                string label = $"Прокси :{settings.LocalProxyPort}";
                string tone = !on ? "Muted" : active ? "Accent" : "Warn";
                string tip = !on
                    ? $"Локальный SOCKS5/HTTP-прокси ({addr}): приложения с прописанным прокси пойдут через VPN."
                    : active
                        ? $"Локальный прокси активен: socks5://{addr} (и HTTP на том же порту)."
                        : "Локальный прокси включён, но в этом режиме туннель выключен.";
                return new(on, tone, label, tip);
            }

            case "dns.leak_guard":
            {
                bool on = settings.DnsLeakGuard;
                bool active = settings.DnsLeakGuardActive;
                string tone = !on ? "Muted" : active ? "Accent" : "Warn";
                string tip = !on
                    ? fallbackTip
                    : active
                        ? "Щит DNS активен: открытые DNS-запросы мимо sing-box блокируются фильтрами WFP."
                        : "Щит DNS включён, но сейчас неактивен — DNS-движок выключен.";
                return new(on, tone, fallbackLabel, tip);
            }

            case "vpn.kill_switch":
            {
                bool on = settings.KillSwitch;
                bool active = settings.KillSwitchActive;
                string tone = !on ? "Muted" : active ? "Accent" : "Warn";
                string tip = !on
                    ? fallbackTip
                    : active
                        ? "Kill switch активен: при обрыве туннеля трафик в обход блокируется."
                        : "Kill switch включён, но сейчас неактивен — действует только в режиме «Туннель» или при включённом «Всё в VPN».";
                return new(on, tone, fallbackLabel, tip);
            }

            case "vpn.all_traffic":
            {
                bool on = settings.Engines.IgnoreExclusions;
                string tone = on ? "Warn" : "Muted";
                string tip = on
                    ? "Включено «Игнорировать исключения»: весь трафик идёт через VPN, маршруты и десинк на паузе."
                    : fallbackTip;
                return new(on, tone, fallbackLabel, tip);
            }

            case "vpn.warp":
                return Simple(settings.WarpEnabled, fallbackLabel, fallbackTip, warnWhenOn: !settings.NeedsProxy);
            case "vpn.foreign_only":
                return Simple(settings.ForeignExitsOnly, fallbackLabel, fallbackTip);
            case "vpn.stable_first":
                return Simple(settings.StableFirst, fallbackLabel, fallbackTip);
            case "vpn.hide_ru":
                return Simple(settings.HideVpnFromRussianApps, fallbackLabel, fallbackTip);
            case "vpn.local_proxy_lan":
                return Simple(settings.LocalProxyLan, fallbackLabel, fallbackTip, warnWhenOn: !settings.LocalProxyOn);
            case "vpn.hybrid_proxy_only":
                return Simple(settings.HybridProxyOnly, fallbackLabel, fallbackTip, warnWhenOn: !settings.HybridProxyOnlyActive);
            case "vpn.bypass_dead":
                return Simple(settings.BypassWhenTunnelDead, fallbackLabel, fallbackTip);
            case "vpn.replace_silent":
                return Simple(settings.ReplaceSilentServer, fallbackLabel, fallbackTip);
            case "vpn.server_desync":
                return Simple(settings.TunnelServerDesync, fallbackLabel, fallbackTip);
            case "vpn.fakeip_full":
                return Simple(settings.FakeIpInFullTunnel, fallbackLabel, fallbackTip);
            case "vpn.fakeip_memory":
                return Simple(settings.FakeIpMemory, fallbackLabel, fallbackTip);
            case "vpn.selective":
                return Simple(settings.SelectiveRouting == true, fallbackLabel, fallbackTip);
            case "vpn.measure_on_start":
                return Simple(settings.MeasureOnStart, fallbackLabel, fallbackTip);
            case "vpn.verify_traffic":
                return Simple(settings.VerifyTraffic, fallbackLabel, fallbackTip);

            case "desync.optimize_winws":
                return Simple(settings.OptimizeWinws, fallbackLabel, fallbackTip);

            case "tg.always":
                return Simple(settings.TelegramProxyAlways, fallbackLabel, fallbackTip, warnWhenOn: !settings.TelegramProxy);
            case "tg.lan":
                return Simple(settings.TelegramProxyLan, fallbackLabel, fallbackTip, warnWhenOn: !settings.TelegramProxy);
            case "tg.socks":
                return Simple(settings.TelegramProxySocks, fallbackLabel, fallbackTip, warnWhenOn: !settings.TelegramProxy);
            case "tg.auto_tune":
                return Simple(settings.TelegramProxyAuto, fallbackLabel, fallbackTip);

            case "dns.engine_in_desync":
                return Simple(settings.EffectiveDnsEngineInDesync, fallbackLabel, fallbackTip);
            case "dns.auto":
                return Simple(settings.DnsAuto, fallbackLabel, fallbackTip);
            case "dns.router":
                return Simple(settings.UseRouterDns, fallbackLabel, fallbackTip);
            case "dns.auto_desync_doh":
                return Simple(settings.AutoDesyncDirectDoh, fallbackLabel, fallbackTip);
            case "dns.ignore_route_dns":
                return Simple(settings.IgnoreRouteDns, fallbackLabel, fallbackTip, warnWhenOn: true);

            case "hosts.auto_repin":
                return Simple(settings.AutoRepin, fallbackLabel, fallbackTip);

            case "routes.learn_discord":
                return Simple(settings.LearnDiscordVoice, fallbackLabel, fallbackTip);
            case "routes.learn_roblox":
                return Simple(settings.LearnRobloxServers, fallbackLabel, fallbackTip);
            case "routes.learn_arc":
                return Simple(settings.LearnArcRaidersServers, fallbackLabel, fallbackTip);
            case "routes.discord_restart":
                return Simple(settings.OfferDiscordRestart, fallbackLabel, fallbackTip);

            case "look.animations":
                return Simple(settings.Animations, fallbackLabel, fallbackTip);
            case "look.blur":
                return Simple(settings.ThemeBlur, fallbackLabel, fallbackTip, warnWhenOn: !settings.ThemeBackgroundShown);
            case "look.background":
                return Simple(settings.ThemeBackgroundShown, fallbackLabel, fallbackTip);
            case "look.rail_compact":
                return Simple(settings.RailCompact, fallbackLabel, fallbackTip);
            case "look.home_full_width":
                return Simple(settings.HomeWide(runtime.ThemeId, runtime.ThemeWideDefault), fallbackLabel, fallbackTip);

            case "more.autostart":
                return Simple(runtime.AutostartInstalled == true, fallbackLabel,
                    runtime.AutostartInstalled is null ? "Проверяем задачу планировщика Windows…" : fallbackTip);
            case "more.logs":
                return Simple(settings.LogsEnabled, fallbackLabel, fallbackTip);
            case "more.updates":
                return Simple(settings.CheckForUpdates, fallbackLabel, fallbackTip);
            case "more.notices":
                return Simple(settings.CheckNotices, fallbackLabel, fallbackTip);
            case "more.report_offer":
                return Simple(settings.OfferReportSend, fallbackLabel, fallbackTip);
            case "more.ui_automation":
                return Simple(settings.UiAutomation, fallbackLabel, fallbackTip);

            default:
                return new(false, "Muted", fallbackLabel, fallbackTip);
        }
    }

    private static QuickSwitchState Simple(bool on, string label, string tip, bool warnWhenOn = false) =>
        new(on, !on ? "Muted" : warnWhenOn ? "Warn" : "Accent", label, tip);

    /// <summary>
    /// Переключает настройку по её идентификатору и возвращает новую копию настроек и эффекты для окна.
    /// </summary>
    public static bool TryToggle(
        string id,
        AppSettings settings,
        QuickSwitchRuntime runtime,
        out AppSettings next,
        out QuickSwitchToggleOutcome outcome)
    {
        next = settings;
        var key = id.Trim().ToLowerInvariant();

        switch (key)
        {
            case "desync.orchestra":
            {
                if (!settings.OrchestraSupported)
                {
                    outcome = new(false, "Нативный C-оркестратор winws2 доступен только на Windows.");
                    return false;
                }

                bool on = settings.DesyncEngine != DesyncEngineMode.Orchestra;
                next = settings with { DesyncEngine = on ? DesyncEngineMode.Orchestra : DesyncEngineMode.Preset };
                outcome = new(true,
                    on ? "Включён оркестратор десинка (автоподбор)." : $"Возвращён пресет «{next.DescribePreset()}».",
                    on ? "Десинк: включён оркестратор" : "Десинк: возвращён пресет",
                    QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "desync.game_filter":
            {
                bool on = !settings.GameFilter;
                next = settings with { GameFilter = on, GameFilterReset = true };
                outcome = new(true, on ? "Game filter включён." : "Game filter выключен.",
                    on ? "Game filter включён" : "Game filter выключен", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "desync.optimize_winws":
            {
                bool on = !settings.OptimizeWinws;
                next = settings with { OptimizeWinws = on };
                outcome = new(true, on ? "Оптимизация winws2 включена." : "Оптимизация winws2 выключена.",
                    on ? "Оптимизация winws2 включена" : "Оптимизация winws2 выключена", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "tg.enabled":
            {
                bool on = !settings.TelegramProxy;
                next = TgWsProxy.Switch(settings, on);
                var effects = QuickSwitchEffect.SyncTelegramProxy;
                if (!next.TelegramProxyAlways)
                    effects |= QuickSwitchEffect.OfferRestart;
                outcome = new(true,
                    on ? (next.TelegramProxyAlways ? "TG Proxy запускается без движков." : "TG Proxy включён.") : "TG Proxy выключен.",
                    on ? "Прокси Telegram включён" : "Прокси Telegram выключен",
                    effects);
                return true;
            }

            case "tg.always":
            {
                bool on = !settings.TelegramProxyAlways;
                next = settings with { TelegramProxyAlways = on };
                outcome = new(true, on ? "TG Proxy работает без движков." : "TG Proxy поднимается с движками.",
                    on ? "TG Proxy — без движков" : "TG Proxy — с движками",
                    QuickSwitchEffect.SyncTelegramProxy | QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "tg.lan":
            {
                bool on = !settings.TelegramProxyLan;
                next = settings with { TelegramProxyLan = on };
                outcome = new(true, on ? "TG Proxy открыт для локальной сети." : "TG Proxy — только для этого ПК.",
                    "TG Proxy — доступ в локальной сети",
                    QuickSwitchEffect.SyncTelegramProxy | QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "tg.socks":
            {
                bool on = !settings.TelegramProxySocks;
                if (on && TgWsProxy.SocksProblem(settings) is { } problem)
                {
                    outcome = new(false, problem);
                    return false;
                }

                next = settings with { TelegramProxySocks = on };
                outcome = new(true, on ? "SOCKS5-вход TG Proxy включён." : "SOCKS5-вход TG Proxy выключен.",
                    "TG Proxy — SOCKS5",
                    QuickSwitchEffect.SyncTelegramProxy | QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "tg.auto_tune":
            {
                bool on = !settings.TelegramProxyAuto;
                next = settings with { TelegramProxyAuto = on };
                outcome = new(true, on ? "Автонастройка путей TG Proxy включена." : "Автонастройка путей TG Proxy выключена.",
                    "TG Proxy — автонастройка",
                    QuickSwitchEffect.SyncTelegramProxy | QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.local_proxy":
            {
                bool on = !settings.LocalProxyOn;
                next = on
                    ? settings with { LocalProxyOn = true, LocalProxyCard = true }
                    : settings with { LocalProxyOn = false };
                outcome = new(true,
                    on ? $"Локальный прокси :{next.LocalProxyPort} включён." : "Локальный прокси выключен.",
                    on ? $"Локальный прокси :{next.LocalProxyPort} включён" : "Локальный прокси выключен",
                    QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.local_proxy_lan":
            {
                bool on = !settings.LocalProxyLan;
                next = settings with { LocalProxyLan = on };
                outcome = new(true, on ? "Локальный прокси открыт в LAN." : "Локальный прокси — только localhost.",
                    "Локальный прокси — доступ в сети", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.hybrid_proxy_only":
            {
                bool on = !settings.HybridProxyOnly;
                next = on
                    ? settings with { HybridProxyOnly = true, LocalProxyOn = true, LocalProxyCard = true }
                    : settings with { HybridProxyOnly = false };
                outcome = new(true, on ? "VPN только через локальный прокси." : "Системный TUN снова активен.",
                    "VPN только через прокси", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.kill_switch":
            {
                bool on = !settings.KillSwitch;
                next = on
                    ? settings with { KillSwitch = true, KillSwitchCard = true }
                    : settings with { KillSwitch = false };
                outcome = new(true, on ? "Kill switch включён." : "Kill switch выключен.",
                    on ? "Kill switch включён" : "Kill switch выключен", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.all_traffic":
            {
                bool on = !settings.Engines.IgnoreExclusions;
                next = settings.With(settings.Engines with { IgnoreExclusions = on });
                outcome = new(true, on ? "Всё в VPN: исключения отключены." : "Исключения снова действуют.",
                    on ? "Всё в VPN (без исключений)" : "Исключения снова действуют",
                    QuickSwitchEffect.OfferRestart | QuickSwitchEffect.RefreshModes);
                return true;
            }

            case "vpn.warp":
            {
                bool on = !settings.WarpEnabled;
                next = on
                    ? settings with { WarpEnabled = true, WarpCard = true }
                    : settings with { WarpEnabled = false };
                outcome = new(true, on ? "Cloudflare WARP включён." : "Cloudflare WARP выключен.",
                    on ? "Cloudflare WARP включён" : "Cloudflare WARP выключен",
                    QuickSwitchEffect.OfferRestart | QuickSwitchEffect.RefreshModes);
                return true;
            }

            case "vpn.foreign_only":
            {
                bool on = !settings.ForeignExitsOnly;
                next = settings with { ForeignExitsOnly = on };
                outcome = new(true, on ? "Автоподбор: только зарубежные серверы." : "Автоподбор: все страны.",
                    "Фильтр стран серверов", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.stable_first":
            {
                bool on = !settings.StableFirst;
                next = settings with { StableFirst = on };
                outcome = new(true, on ? "Сначала стабильные серверы." : "Порядок серверов только по задержке.",
                    "Приоритет стабильных серверов", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.hide_ru":
            {
                bool on = !settings.HideVpnFromRussianApps;
                next = settings with { HideVpnFromRussianApps = on };
                outcome = new(true, on ? "VPN скрыт от российских приложений." : "Скрытие VPN выключено.",
                    "Прятать VPN от российских приложений", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.bypass_dead":
            {
                bool on = !settings.BypassWhenTunnelDead;
                next = settings with { BypassWhenTunnelDead = on };
                outcome = new(true, on ? "Обход при сбое туннеля включён." : "Обход при сбое туннеля выключен.",
                    "Обход при падении туннеля", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.replace_silent":
            {
                bool on = !settings.ReplaceSilentServer;
                next = settings with { ReplaceSilentServer = on };
                outcome = new(true, on ? "Замена молчащему серверу включена." : "Замена молчащему серверу выключена.",
                    "Замена молчащему серверу", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.server_desync":
            {
                bool on = !settings.TunnelServerDesync;
                next = settings with { TunnelServerDesync = on };
                outcome = new(true, on ? "Десинк серверов VPN включён." : "Десинк серверов VPN выключен.",
                    "Десинк серверов VPN", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.fakeip_full":
            {
                bool on = !settings.FakeIpInFullTunnel;
                next = settings with { FakeIpInFullTunnel = on };
                outcome = new(true, on ? "FakeIP в полном туннеле включён." : "FakeIP в полном туннеле выключен.",
                    "FakeIP в режиме «Туннель»", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.fakeip_memory":
            {
                bool on = !settings.FakeIpMemory;
                next = settings with { FakeIpMemory = on };
                outcome = new(true, on ? "Память FakeIP включена." : "Память FakeIP выключена.",
                    "Память подставных адресов", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.selective":
            {
                bool on = settings.SelectiveRouting != true;
                next = settings with { SelectiveRouting = on };
                outcome = new(true, on ? "Selective Routing (пулы) включён." : "Selective Routing выключен.",
                    "Selective Routing", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "vpn.measure_on_start":
            {
                bool on = !settings.MeasureOnStart;
                next = settings with { MeasureOnStart = on };
                outcome = new(true, on ? "Автозамер серверов при старте включён." : "Автозамер серверов при старте выключен.");
                return true;
            }

            case "vpn.verify_traffic":
            {
                bool on = !settings.VerifyTraffic;
                next = settings with { VerifyTraffic = on };
                outcome = new(true, on ? "Проверка прохода трафика при старте включена." : "Проверка прохода трафика при старте выключена.");
                return true;
            }

            case "dns.leak_guard":
            {
                bool on = !settings.DnsLeakGuard;
                next = settings with { DnsLeakGuard = on };
                outcome = new(true, on ? "Защита от утечки DNS включена." : "Защита от утечки DNS выключена.",
                    on ? "Защита от утечки DNS включена" : "Защита от утечки DNS выключена", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "dns.engine_in_desync":
            {
                bool on = !settings.EffectiveDnsEngineInDesync;
                next = settings with { DnsEngineInDesync = on };
                outcome = new(true, on ? "DNS-движок в «Десинке» включён." : "DNS-движок в «Десинке» выключен.",
                    "DNS-движок в «Десинке»", QuickSwitchEffect.OfferRestart | QuickSwitchEffect.RefreshModes);
                return true;
            }

            case "dns.auto":
            {
                bool on = !settings.DnsAuto;
                next = settings with { DnsAuto = on };
                outcome = new(true, on ? "Автовыбор DNS по задержке включён." : "Автовыбор DNS выключен.",
                    "Автовыбор резолвера DNS", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "dns.router":
            {
                bool on = !settings.UseRouterDns;
                if (on)
                {
                    outcome = new(false, "Включение DNS роутера требует проверки на вкладке DNS.", Effects: QuickSwitchEffect.OpenSection, OpenSection: "dns");
                    return false;
                }

                next = settings with { UseRouterDns = false };
                outcome = new(true, "DNS роутера выключен.", "DNS роутера выключен", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "dns.auto_desync_doh":
            {
                bool on = !settings.AutoDesyncDirectDoh;
                next = settings with { AutoDesyncDirectDoh = on };
                outcome = new(true, on ? "Автодесинк прямого DoH включён." : "Автодесинк прямого DoH выключен.",
                    "Автодесинк прямого DoH", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "dns.ignore_route_dns":
            {
                bool on = !settings.IgnoreRouteDns;
                next = settings with { IgnoreRouteDns = on };
                outcome = new(true, on ? "DNS отдельных маршрутов игнорируется." : "DNS маршрутов снова действует.",
                    "DNS маршрутов", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "hosts.auto_repin":
            {
                bool on = !settings.AutoRepin;
                next = settings with { AutoRepin = on };
                outcome = new(true, on ? "Автозамена пинов включена." : "Автозамена пинов выключена.");
                return true;
            }

            case "routes.learn_discord":
            {
                bool on = !settings.LearnDiscordVoice;
                next = settings with { LearnDiscordVoice = on };
                outcome = new(true, on ? "Автопополнение голоса Discord включено." : "Автопополнение голоса Discord выключено.");
                return true;
            }

            case "routes.learn_roblox":
            {
                bool on = !settings.LearnRobloxServers;
                next = settings with { LearnRobloxServers = on };
                outcome = new(true, on ? "Автопополнение серверов Roblox включено." : "Автопополнение серверов Roblox выключено.");
                return true;
            }

            case "routes.learn_arc":
            {
                bool on = !settings.LearnArcRaidersServers;
                next = settings with { LearnArcRaidersServers = on };
                outcome = new(true, on ? "Автопополнение серверов ARC Raiders включено." : "Автопополнение серверов ARC Raiders выключено.");
                return true;
            }

            case "routes.discord_restart":
            {
                bool on = !settings.OfferDiscordRestart;
                next = settings with { OfferDiscordRestart = on };
                outcome = new(true, on ? "Подсказка перезапуска Discord включена." : "Подсказка перезапуска Discord выключена.");
                return true;
            }

            case "look.animations":
            {
                bool on = !settings.Animations;
                next = settings with { Animations = on };
                outcome = new(true, on ? "Анимации включены." : "Анимации выключены.",
                    Effects: QuickSwitchEffect.RefreshMotion);
                return true;
            }

            case "look.blur":
            {
                bool on = !settings.ThemeBlur;
                next = settings with { ThemeBlur = on };
                outcome = new(true, on ? "Размытие стекла включено." : "Размытие стекла выключено.",
                    Effects: QuickSwitchEffect.ReapplyTheme);
                return true;
            }

            case "look.background":
            {
                bool on = !settings.ThemeBackgroundShown;
                next = settings with { ThemeBackgroundShown = on };
                outcome = new(true, on ? "Обои темы включены." : "Обои темы скрыты.",
                    Effects: QuickSwitchEffect.ReapplyTheme);
                return true;
            }

            case "look.rail_compact":
            {
                bool on = !settings.RailCompact;
                next = settings with { RailCompact = on };
                outcome = new(true, on ? "Боковое меню свёрнуто." : "Боковое меню развёрнуто.",
                    Effects: QuickSwitchEffect.ToggleRailCompact);
                return true;
            }

            case "look.home_full_width":
            {
                bool current = settings.HomeWide(runtime.ThemeId, runtime.ThemeWideDefault);
                bool on = !current;
                next = settings.WithHomeWide(runtime.ThemeId, on, runtime.ThemeWideDefault);
                outcome = new(true, on ? "«Главная» растянута на всю ширину." : "Возвращена карточка с артом справа.",
                    Effects: QuickSwitchEffect.RefreshHomeWidth);
                return true;
            }

            case "more.autostart":
            {
                outcome = new(true, "Переключаю автозапуск…", Effects: QuickSwitchEffect.ToggleAutostart);
                return true;
            }

            case "more.logs":
            {
                bool on = !settings.LogsEnabled;
                next = settings with { LogsEnabled = on };
                outcome = new(true, on ? "Запись журналов включена." : "Запись журналов выключена.",
                    "Запись журналов", QuickSwitchEffect.OfferRestart);
                return true;
            }

            case "more.updates":
            {
                bool on = !settings.CheckForUpdates;
                next = settings with { CheckForUpdates = on };
                outcome = new(true, on ? "Автопроверка обновлений включена." : "Автопроверка обновлений выключена.");
                return true;
            }

            case "more.notices":
            {
                bool on = !settings.CheckNotices;
                next = settings with { CheckNotices = on };
                outcome = new(true, on ? "Уведомления разработчика включены." : "Уведомления разработчика выключены.");
                return true;
            }

            case "more.report_offer":
            {
                bool on = !settings.OfferReportSend;
                next = settings with { OfferReportSend = on };
                outcome = new(true, on ? "Предложение отправки отчёта включено." : "Предложение отправки отчёта выключено.");
                return true;
            }

            case "more.ui_automation":
            {
                bool on = !settings.UiAutomation;
                next = settings with { UiAutomation = on };
                outcome = new(true, on ? "Дерево UI Automation открыто." : "UI Automation выключен.",
                    Effects: QuickSwitchEffect.ApplyUiAutomation);
                return true;
            }

            default:
                outcome = new(false, "Неизвестный переключатель.");
                return false;
        }
    }
}

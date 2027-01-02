namespace NetZapret.Core;

/// <summary>
/// Режим работы движка десинка (<c>winws2</c>) в режимах «Десинк» и «Гибрид».
/// </summary>
public enum DesyncEngineMode
{
    /// <summary>Классический статический пресет (<c>presets/*.txt</c>).</summary>
    Preset,

    /// <summary>
    /// Встроенный нативный C-оркестратор <c>winws2</c> (<c>--lua-desync=orchestra</c>):
    /// самостоятельно подбирает и запоминает рабочую стратегию для каждого сайта и сервиса.
    /// Доступен только на Windows (<c>zapret2-fork</c>).
    /// </summary>
    Orchestra,
}

/// <summary>
/// Ограничение нативного C-оркестратора по программам (аналог «Настройки оркестратора → Программы» в Zapret GUI).
/// Действует поверх пулов оркестратора (после щитов VPN/<c>sing-box</c>, WARP и явных правил «Маршрутов»).
/// </summary>
public enum OrchestraProgramsMode
{
    /// <summary>Обрабатывать все программы (кроме щитов VPN и списка «Напрямую»).</summary>
    All,

    /// <summary>Обрабатывать только указанные программы (остальные и неузнанные идут мимо оркестратора).</summary>
    Only,

    /// <summary>Обрабатывать все программы, кроме указанных (античиты, банки, торренты).</summary>
    Skip,
}

/// <summary>Пути и параметры по умолчанию для встроенного оркестратора <c>winws2</c>.</summary>
public static class OrchestraDefaults
{
    /// <summary>Имя секции в снимке аргументов и заголовках логов.</summary>
    public const string DisplayName = "Оркестратор";

    /// <summary>Число успехов подряд для закрепления стратегии (оптимум по замеру A/B 02.01.2027).</summary>
    public const int DefaultLockSuccesses = 2;

    /// <summary>Число неудач подряд для снятия автозакрепления стратегии.</summary>
    public const int DefaultUnlockFails = 3;

    /// <summary>
    /// Уровень домена для группировки знаний (<c>nld=2</c> как в Zapret GUI: <c>youtube.com</c>
    /// покрывает <c>www.youtube.com</c>, а двухуровневые зоны вроде <c>bbc.co.uk</c> остаются целыми).
    /// </summary>
    public const int DefaultNld = 2;

    /// <summary>Постоянный каталог базы обучения (переживает очистку <c>runtime/</c> и обновления).</summary>
    public static string ConfigDirectory => AppPaths.ConfigPath("orchestra");

    /// <summary>Файл SQLite WAL с выученными стратегиями, статистикой и ручными закреплениями.</summary>
    public static string DatabasePath => AppPaths.ConfigPath("orchestra", "orchestra.db");

    /// <summary>Локальный файл подсказок порядка проб (<c>hints.tsv</c>, без телеметрии; формат <c>winws2</c>).</summary>
    public static string HintsPath => AppPaths.ConfigPath("orchestra", "hints.tsv");

    /// <summary>Проверенные пары подмены закрытых IPv4 (<c>WN_REDIRECT</c>, TTL 24 ч, без правки <c>hosts</c>).</summary>
    public static string RedirectsPath => AppPaths.ConfigPath("orchestra", "redirects.json");

    /// <summary>Журнал программ, открывавших каждый изученный сайт (<c>site-apps.json</c>).</summary>
    public static string SiteAppsPath => AppPaths.ConfigPath("orchestra", "site-apps.json");

    /// <summary>
    /// Каталог резервных копий знаний перед сбросом или импортом (вне корня <c>config/orchestra</c>,
    /// на который <c>winws2</c> выставляет ACL). Хранятся три последние копии.
    /// </summary>
    public static string KnowledgeBackupsDirectory => AppPaths.ConfigPath("orchestra-copies");

    /// <summary>Временный каталог списков и живых событий текущего запуска оркестратора.</summary>
    public static string RuntimeDirectory => AppPaths.RuntimePath("orchestra");

    /// <summary>Журнал последних JSONL-событий из named pipe для чтения окном и <c>nz</c>.</summary>
    public static string LiveEventsPath => AppPaths.RuntimePath("orchestra", "live-events.jsonl");

    /// <summary>Снимок живого состояния оркестратора (статус, 4 KPI, бары за час, провайдер) для окна и <c>nz</c>.</summary>
    public static string LiveStatusPath => AppPaths.RuntimePath("orchestra", "live-status.json");

    /// <summary>Сгенерированный список заведомо заблокированных доменов (<c>skip_pass</c>).</summary>
    public static string SkipPassPath => AppPaths.RuntimePath("orchestra", "skip-pass.txt");

    /// <summary>Список адресов, закрытых по IP (<c>closed_ips</c>, перечитывается <c>winws2</c> на лету).</summary>
    public static string ClosedIpsPath => AppPaths.RuntimePath("orchestra", "closed-ips.txt");

    /// <summary>Часть фильтра WinDivert для <c>WN_REDIRECT</c> (<c>--wf-raw-part=@...</c>).</summary>
    public static string RedirectFilterPath => AppPaths.RuntimePath("orchestra", "redirect.filter.txt");

    /// <summary>Список процесса <c>sing-box.exe</c> для щита поверх оркестратора в «Гибриде».</summary>
    public static string SingBoxShieldAppListPath => AppPaths.RuntimePath("orchestra", "singbox-shield.txt");

    /// <summary>Временный файл <c>--applist</c> для правила «Программы оркестратора».</summary>
    public static string ProgramsAppListPath => AppPaths.RuntimePath("orchestra", "programs-rule.txt");

    /// <summary>Служебные программы NetZapret, чей трафик не должен влиять на обучение оркестратора.</summary>
    public static IReadOnlyList<string> QuietApps { get; } =
    [
        "NetZapret.exe",
        "nz.exe",
        "sing-box.exe",
    ];

    /// <summary>
    /// Популярные торрент-клиенты Windows, чьи безымянные соединения к пирам раздач
    /// движок оставляет без обхода (полный паритет с <c>TORRENT_APPS</c> в Zapret GUI).
    /// </summary>
    public static IReadOnlyList<string> DefaultTorrentApps { get; } =
    [
        "qbittorrent.exe",
        "utorrent.exe",
        "bittorrent.exe",
        "btweb.exe",
        "bitcomet.exe",
        "biglybt.exe",
        "azureus.exe",
        "transmission-qt.exe",
        "transmission-daemon.exe",
        "deluge.exe",
        "deluged.exe",
        "deluge-gtk.exe",
        "tixati.exe",
        "ktorrent.exe",
        "picotorrent.exe",
        "webtorrent.exe",
        "mediaget.exe",
        "zona.exe",
        "aria2c.exe",
        "torrserver.exe",
        "torrserver-windows-amd64.exe",
        "torrserver-windows-386.exe",
        "ace_engine.exe",
        "stremio-runtime.exe",
    ];

    /// <summary>Имя Windows Named Pipe для потока событий оркестратора текущего супервизора.</summary>
    public static string PipeName(int supervisorPid) => $"nz-orchestra-{supervisorPid}";

    /// <summary>Полный путь Windows Named Pipe для параметра <c>events=</c> оркестратора.</summary>
    public static string PipePath(int supervisorPid) => $@"\\.\pipe\{PipeName(supervisorPid)}";

    /// <summary>Ограничивает число успехов для закрепления диапазоном 1–10.</summary>
    public static int ClampLockSuccesses(int value) => Math.Clamp(value <= 0 ? DefaultLockSuccesses : value, 1, 10);

    /// <summary>Ограничивает число неудач для снятия закрепления диапазоном 1–10.</summary>
    public static int ClampUnlockFails(int value) => Math.Clamp(value <= 0 ? DefaultUnlockFails : value, 1, 10);

    /// <summary>Короткое русское название режима десинка.</summary>
    public static string Word(DesyncEngineMode mode) => mode switch
    {
        DesyncEngineMode.Orchestra => DisplayName,
        _ => "Пресет",
    };

    /// <summary>Русское название правила программ оркестратора.</summary>
    public static string ProgramsModeWord(OrchestraProgramsMode mode) => mode switch
    {
        OrchestraProgramsMode.Only => "Только выбранные",
        OrchestraProgramsMode.Skip => "Все, кроме выбранных",
        _ => "Все программы",
    };

    /// <summary>Нормализует список имён процессов из многострочного текста или списка.</summary>
    public static IReadOnlyList<string> NormalizeProgramNames(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        return NormalizeProgramNames(text.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Нормализует список имён процессов, убирая пустые и недопустимые символы.</summary>
    public static IReadOnlyList<string> NormalizeProgramNames(IEnumerable<string>? configured) =>
        configured is null
            ? []
            : configured
                .Select(a => a?.Trim() ?? string.Empty)
                .Where(a => a.Length > 0 && a.IndexOfAny([':', ',', ';', '+', '\r', '\n', '"', '\'']) < 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    /// <summary>Действующий список торрент-клиентов (с откатом на стандартный при <c>null</c>).</summary>
    public static IReadOnlyList<string> EffectiveTorrentApps(IReadOnlyList<string>? configured) =>
        configured is null ? DefaultTorrentApps : NormalizeProgramNames(configured);
}

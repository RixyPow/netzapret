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

/// <summary>Пути и параметры по умолчанию для встроенного оркестратора <c>winws2</c>.</summary>
public static class OrchestraDefaults
{
    /// <summary>Имя секции в снимке аргументов и заголовках логов.</summary>
    public const string DisplayName = "Оркестратор";

    /// <summary>Постоянный каталог базы обучения (переживает очистку <c>runtime/</c> и обновления).</summary>
    public static string ConfigDirectory => AppPaths.ConfigPath("orchestra");

    /// <summary>Файл SQLite WAL с выученными стратегиями, статистикой и ручными закреплениями.</summary>
    public static string DatabasePath => AppPaths.ConfigPath("orchestra", "orchestra.db");

    /// <summary>Временный каталог списков и живых событий текущего запуска оркестратора.</summary>
    public static string RuntimeDirectory => AppPaths.RuntimePath("orchestra");

    /// <summary>Журнал последних JSONL-событий из named pipe для чтения окном и <c>nz</c>.</summary>
    public static string LiveEventsPath => AppPaths.RuntimePath("orchestra", "live-events.jsonl");

    /// <summary>Сгенерированный список заведомо заблокированных доменов (<c>skip_pass</c>).</summary>
    public static string SkipPassPath => AppPaths.RuntimePath("orchestra", "skip-pass.txt");

    /// <summary>Список адресов, закрытых по IP (<c>closed_ips</c>, перечитывается <c>winws2</c> на лету).</summary>
    public static string ClosedIpsPath => AppPaths.RuntimePath("orchestra", "closed-ips.txt");

    /// <summary>Список процесса <c>sing-box.exe</c> для щита поверх оркестратора в «Гибриде».</summary>
    public static string SingBoxShieldAppListPath => AppPaths.RuntimePath("orchestra", "singbox-shield.txt");

    /// <summary>Служебные программы NetZapret, чей трафик не должен влиять на обучение оркестратора.</summary>
    public static IReadOnlyList<string> QuietApps { get; } =
    [
        "NetZapret.exe",
        "nz.exe",
        "sing-box.exe",
    ];

    /// <summary>Популярные торрент-клиенты, исключаемые из обучения оркестратора по умолчанию.</summary>
    public static IReadOnlyList<string> DefaultTorrentApps { get; } =
    [
        "qbittorrent.exe",
        "utorrent.exe",
        "bittorrent.exe",
        "transmission-qt.exe",
        "deluge.exe",
        "tixati.exe",
        "aria2c.exe",
        "mediaget.exe",
    ];

    /// <summary>Имя Windows Named Pipe для потока событий оркестратора текущего супервизора.</summary>
    public static string PipeName(int supervisorPid) => $"nz-orchestra-{supervisorPid}";

    /// <summary>Полный путь Windows Named Pipe для параметра <c>events=</c> оркестратора.</summary>
    public static string PipePath(int supervisorPid) => $@"\\.\pipe\{PipeName(supervisorPid)}";

    /// <summary>Короткое русское название режима десинка.</summary>
    public static string Word(DesyncEngineMode mode) => mode switch
    {
        DesyncEngineMode.Orchestra => DisplayName,
        _ => "Пресет",
    };

    /// <summary>Действующий список торрент-клиентов (с откатом на стандартный при <c>null</c>).</summary>
    public static IReadOnlyList<string> EffectiveTorrentApps(IReadOnlyList<string>? configured) =>
        configured is null
            ? DefaultTorrentApps
            : configured
                .Select(a => a?.Trim() ?? string.Empty)
                .Where(a => a.Length > 0 && a.IndexOfAny([':', ',', ';', '\r', '\n', '"', '\'']) < 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
}

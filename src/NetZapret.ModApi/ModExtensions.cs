using System.Text.Json.Nodes;

namespace NetZapret.ModApi;

/// <summary>С какой стороны от якорного раздела вставлять вкладку мода.</summary>
public enum ModTabPosition
{
    /// <summary>Сразу после указанного раздела.</summary>
    After,

    /// <summary>Сразу перед указанным разделом.</summary>
    Before,
}

/// <summary>
/// Позиция вкладки мода в боковом меню NetZapret.
/// </summary>
/// <remarks>
/// Если <see cref="AnchorSection"/> задан (например, <c>"routes"</c>, <c>"vpn"</c>,
/// <c>"status"</c>, <c>"doctor"</c>, <c>"mods"</c> или ключ вкладки другого мода),
/// вкладка вставляется прямо рядом с этим разделом — в том числе между
/// существующими встроенными пунктами. Если не задан — попадает в группу
/// <see cref="GroupTitle"/> (по умолчанию «Вкладки модов» внизу меню).
/// </remarks>
public sealed record ModTabPlacement(
    string? AnchorSection = null,
    ModTabPosition Position = ModTabPosition.After,
    string? GroupTitle = null,
    int Order = 0);

/// <summary>Компактная кнопка-действие от мода в боковом меню.</summary>
/// <param name="Id">Идентификатор кнопки в пределах мода.</param>
/// <param name="Title">Подпись кнопки (в свёрнутом меню уходит во всплывающую подсказку).</param>
/// <param name="Icon">Значок кнопки (глиф, векторный путь или картинка).</param>
/// <param name="OnClick">Действие при нажатии (в потоке окна).</param>
/// <param name="Placement">Где расположить кнопку в меню; <c>null</c> — внизу боковой полосы.</param>
/// <param name="Tooltip">Необязательная всплывающая подсказка.</param>
public sealed record ModRailButton(
    string Id,
    string Title,
    ModIcon Icon,
    Action OnClick,
    ModTabPlacement? Placement = null,
    string? Tooltip = null);

/// <summary>Плитка быстрого действия от мода на вкладке «Главная».</summary>
public sealed record ModHomeAction(
    string Id,
    string Title,
    string Note,
    ModIcon Icon,
    Action OnClick,
    string? Tooltip = null);

/// <summary>Пункт меню мода в контекстном меню значка в трее.</summary>
public sealed record ModTrayItem(
    string Id,
    string Title,
    Action OnClick,
    ModIcon? Icon = null,
    bool IsDanger = false);

/// <summary>Строка задачи мода в поиске «Что сделать?» (<c>Ctrl+K</c>).</summary>
public sealed record ModSearchTask(
    string Id,
    string Title,
    string Keywords,
    Action OnSelect,
    string? SectionLabel = null,
    ModIcon? Icon = null);

/// <summary>Уровень строки проверки мода в «Диагностике».</summary>
public enum ModDoctorLevel
{
    /// <summary>Всё в порядке.</summary>
    Ok,

    /// <summary>Есть оговорка, но работа возможна.</summary>
    Warn,

    /// <summary>Критическая поломка.</summary>
    Bad,
}

/// <summary>Одна строка проверки мода в «Диагностике».</summary>
public sealed record ModDoctorItem(string Text, ModDoctorLevel Level);

/// <summary>
/// Контекст правки собранного JSON-конфига <c>sing-box</c> перед его записью на диск.
/// </summary>
public sealed class SingBoxHookContext
{
    /// <summary>Создаёт контекст правки JSON-конфига <c>sing-box</c>.</summary>
    public SingBoxHookContext(JsonObject config, string mode, bool dnsOnly, Action<string> log)
    {
        Config = config;
        Mode = mode;
        DnsOnly = dnsOnly;
        Log = log;
    }

    /// <summary>Изменяемое дерево JSON будущего <c>runtime\singbox.json</c>.</summary>
    public JsonObject Config { get; }

    /// <summary>Режим работы (например, <c>Selective</c>, <c>ProxyAll</c>, <c>ProxyStrict</c>, <c>DesyncOnly</c>).</summary>
    public string Mode { get; }

    /// <summary><c>true</c>, если движок поднимается только ради DNS при одном десинке.</summary>
    public bool DnsOnly { get; }

    /// <summary>Запись сообщения в журнал NetZapret.</summary>
    public Action<string> Log { get; }
}

/// <summary>
/// Контекст правки командной строки <c>winws2</c> перед запуском десинка.
/// </summary>
public sealed class WinwsHookContext
{
    /// <summary>Создаёт контекст правки аргументов запуска <c>winws2</c>.</summary>
    public WinwsHookContext(IList<string> arguments, string presetName, string zapretRoot, Action<string> log)
    {
        Arguments = arguments;
        PresetName = presetName;
        ZapretRoot = zapretRoot;
        Log = log;
    }

    /// <summary>Изменяемый список аргументов запуска <c>winws2.exe</c>.</summary>
    public IList<string> Arguments { get; }

    /// <summary>Название активного пресета.</summary>
    public string PresetName { get; }

    /// <summary>Корневая папка движка Zapret (рабочий каталог <c>winws2.exe</c>).</summary>
    public string ZapretRoot { get; }

    /// <summary>Запись сообщения в журнал супервизора.</summary>
    public Action<string> Log { get; }
}

/// <summary>
/// Описание внешнего фонового процесса, запускаемого и контролируемого супервизором
/// (<c>NetZapret.exe --supervisor</c>) вместе с движками.
/// </summary>
public sealed record ModProcessServiceSpec
{
    /// <summary>Уникальное имя службы (отображается в журнале и состоянии супервизора).</summary>
    public required string Name { get; init; }

    /// <summary>Путь к исполняемому файлу (абсолютный или относительно папки мода).</summary>
    public required string ExecutablePath { get; init; }

    /// <summary>Аргументы командной строки процесса.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Рабочий каталог процесса; <c>null</c> — папка мода.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Дополнительные переменные окружения.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>
    /// Необязательный локальный TCP-порт (<c>127.0.0.1:port</c>): если задан,
    /// супервизор проверяет готовность и здоровье службы по открытому порту.
    /// </summary>
    public int? ReadyTcpPort { get; init; }

    /// <summary>Сколько секунд ждать готовности при запуске.</summary>
    public int ReadyTimeoutSeconds { get; init; } = 10;

    /// <summary>
    /// Запустить эту службу до <c>sing-box</c> (нужно модам, которые поднимают
    /// локальный SOCKS5-выход для туннеля, например собственным протоколам).
    /// </summary>
    public bool StartBeforeEngines { get; init; }

    /// <summary>
    /// Разрешить исполняемому файлу этой службы прямой выход через фильтры WFP
    /// при включённом Kill Switch (чтобы клиентский процесс мода мог дойти до своего сервера).
    /// </summary>
    public bool AllowThroughKillSwitch { get; init; }
}

/// <summary>
/// Локальный SOCKS5-выход туннеля, предоставляемый модом для <c>sing-box</c>.
/// Позволяет добавлять собственные протоколы обхода и пользоваться режимами
/// «Туннель» и «Гибрид» даже без сторонней подписки и без WARP.
/// </summary>
public sealed record ModTunnelExit
{
    /// <summary>Уникальный тег исходящего подключения в <c>sing-box</c> (например, <c>"molt"</c>).</summary>
    public required string Tag { get; init; }

    /// <summary>Читаемое название выхода для интерфейса и журналов.</summary>
    public required string Name { get; init; }

    /// <summary>Адрес локального SOCKS5-прокси мода (по умолчанию <c>"127.0.0.1"</c>).</summary>
    public string Host { get; init; } = "127.0.0.1";

    /// <summary>Порт локального SOCKS5-прокси мода (1..65535).</summary>
    public required int Port { get; init; }

    /// <summary>Необязательный логин SOCKS5.</summary>
    public string? Username { get; init; }

    /// <summary>Необязательный пароль SOCKS5.</summary>
    public string? Password { get; init; }

    /// <summary>Сделать этот выход предпочтительным по умолчанию, если пользователь не закрепил другой сервер.</summary>
    public bool PreferByDefault { get; init; }

    /// <summary>
    /// Имена процессов мода (например, <c>"molt.exe"</c>), чей собственный исходящий
    /// трафик должен идти напрямую мимо TUN во избежание петли маршрутизации.
    /// </summary>
    public IReadOnlyList<string> BypassProcessNames { get; init; } = [];

    /// <summary>
    /// Домены или IP серверов мода (VPS, CDN/Edge, ретранслятор), которые должны
    /// идти мимо TUN и разрешаться напрямую через bootstrap DNS.
    /// </summary>
    public IReadOnlyList<string> BypassHosts { get; init; } = [];
}

/// <summary>Контекст для части мода, работающей внутри процесса супервизора (<c>--supervisor</c>).</summary>
public interface ISupervisorModContext
{
    /// <summary>Версия API модов.</summary>
    int ApiVersion { get; }

    /// <summary>Метаданные и папки мода.</summary>
    ModMetadata Mod { get; }

    /// <summary>Запись строки в журнал супервизора.</summary>
    void Log(string message);
}

/// <summary>
/// Необязательный интерфейс для модов, которым нужно исполняться внутри
/// фонового супервизора (<c>NetZapret.exe --supervisor</c>) даже при закрытом окне.
/// </summary>
/// <remarks>
/// Чтобы супервизор загружал мод, в его <c>mod.json</c> должно быть указано
/// <c>"runInSupervisor": true</c>. Класс может реализовывать как оба интерфейса
/// (<see cref="IMod"/> и <see cref="ISupervisorMod"/>), так и только один из них.
/// </remarks>
public interface ISupervisorMod
{
    /// <summary>Позволяет изменить аргументы <c>winws2</c> перед его запуском.</summary>
    void ConfigureWinws(ISupervisorModContext context, WinwsHookContext winws)
    {
    }

    /// <summary>Возвращает дополнительные внешние процессы-службы под присмотр супервизора.</summary>
    IReadOnlyList<ModProcessServiceSpec> CreateServices(ISupervisorModContext context) => [];

    /// <summary>
    /// Фоновая задача мода, живущая всё время работы супервизора до отмены
    /// <paramref name="cancellationToken"/> при остановке движков.
    /// </summary>
    Task RunBackgroundAsync(ISupervisorModContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

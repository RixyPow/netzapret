using System.Net;

namespace NetZapret.Core.Platform;

/// <summary>
/// Платформенная защита от утечек трафика и DNS поверх туннеля (kill-switch и DNS guard).
/// </summary>
/// <remarks>
/// На Windows реализовано через WFP в отдельном слое; на Linux эту роль возьмёт
/// <c>NetZapret.Platform.Linux</c> (nftables/netfilter), не меняя логику ядра и надзора.
/// </remarks>
public interface IPlatformFirewall
{
    /// <summary>Поддерживается ли фаервол на текущей платформе и с текущими правами.</summary>
    bool IsSupported { get; }

    /// <summary>
    /// Включает kill-switch: разрешает выход мимо TUN только перечисленным приложениям
    /// и трафику внутри туннеля (<paramref name="tunV4"/> / <paramref name="tunV6"/>).
    /// Освобождение возвращённого дескриптора снимает правила.
    /// </summary>
    IDisposable? EngageKillSwitch(IReadOnlyList<string> allowedApps, IPAddress tunV4, IPAddress? tunV6);

    /// <summary>
    /// Включает защиту от утечек DNS мимо туннеля, оставляя исключения для перечисленных приложений.
    /// Освобождение возвращённого дескриптора снимает правила.
    /// </summary>
    IDisposable? EngageDnsGuard(IReadOnlyList<string> allowedApps, IPAddress tunV4, IPAddress? tunV6);
}

/// <summary>
/// Платформенный фаервол перехвата десинка (на Linux — атомарная таблица <c>nftables</c>
/// для очереди NFQUEUE <c>nfqws2</c>).
/// </summary>
public interface IPlatformDesyncFirewall
{
    /// <summary>Доступен ли механизм перехвата пакетов (например, системный <c>nft</c>) на текущей ОС.</summary>
    bool IsSupported { get; }

    /// <summary>Применяет атомарный сценарий фаервола (например, <c>nft -f -</c>).</summary>
    bool ApplyScript(string script, out string? error);

    /// <summary>Снимает таблицу перехвата десинка (идемпотентно, безопасно при отсутствии таблицы).</summary>
    void ClearDesync();

    /// <summary>Аварийно снимает все таблицы фаервола NetZapret (десинк, kill-switch, DNS guard).</summary>
    void ClearAll();
}

/// <summary>
/// Обнаружение системных DNS-резолверов текущей ОС (только чтение).
/// </summary>
/// <remarks>
/// На Linux системный DNS может жить в <c>/etc/resolv.conf</c>, <c>systemd-resolved</c>
/// или <c>NetworkManager</c>, поэтому чтение вынесено за платформенный контракт.
/// </remarks>
public interface IPlatformDns
{
    /// <summary>Возвращает адреса системных DNS-резолверов в порядке предпочтения ОС.</summary>
    IReadOnlyList<string> DiscoverSystemResolvers();

    /// <summary>Сбрасывает системный кэш DNS (например, <c>resolvectl flush-caches</c> на Linux).</summary>
    bool FlushCache() => false;
}

/// <summary>
/// Платформенный поставщик списка процессов, путей исполняемых файлов и командных строк.
/// </summary>
/// <remarks>
/// Позволяет хосту или тестам переопределить чтение процессов в <see cref="ProcessSnapshot"/>
/// без привязки к Win32 Toolhelp32 или <c>/proc</c>.
/// </remarks>
public interface IPlatformProcess
{
    /// <summary>Снимает список запущенных процессов (PID и имя без расширения).</summary>
    IReadOnlyList<ProcessSnapshot.ProcessEntry> ListProcesses();

    /// <summary>Возвращает полный путь к исполняемому файлу процесса либо <c>null</c>.</summary>
    string? TryGetExecutablePath(int pid);

    /// <summary>Возвращает командную строку процесса либо <c>null</c>.</summary>
    string? TryGetCommandLine(int pid);
}

/// <summary>
/// Управление автозапуском программы или фоновой службы на текущей ОС.
/// </summary>
/// <remarks>
/// На Windows автозапуск — задача планировщика, на Linux — systemd-юнит;
/// общий интерфейс позволяет коду управления не знать деталей конкретной ОС.
/// </remarks>
public interface IPlatformAutostart
{
    /// <summary>Установлен ли сейчас автозапуск.</summary>
    bool IsInstalled();

    /// <summary>Включает автозапуск указанного исполняемого файла с аргументами и рабочим каталогом.</summary>
    Task<bool> EnableAsync(string executablePath, string arguments, string workingDirectory, CancellationToken ct);

    /// <summary>Отключает и удаляет ранее установленный автозапуск.</summary>
    Task<bool> DisableAsync(CancellationToken ct);
}

/// <summary>
/// Точка регистрации платформенных реализаций для ядра.
/// </summary>
/// <remarks>
/// Все свойства по умолчанию равны <c>null</c>, пока хост (например, <c>netzapretd</c>
/// на Linux) явно не подставит свою реализацию. Пока свойство не задано, ядро без
/// регрессий использует встроенную штатную логику (Win32 на Windows, базовые механизмы на Linux).
/// </remarks>
public static class PlatformServices
{
    private static volatile IPlatformFirewall? _firewall;
    private static volatile IPlatformDesyncFirewall? _desyncFirewall;
    private static volatile IPlatformDns? _dns;
    private static volatile IPlatformProcess? _process;
    private static volatile IPlatformAutostart? _autostart;

    /// <summary>Платформенный фаервол (kill-switch и DNS guard); <c>null</c> — штатное поведение.</summary>
    public static IPlatformFirewall? Firewall
    {
        get => _firewall;
        set => _firewall = value;
    }

    /// <summary>Платформенный фаервол перехвата десинка (<c>nftables</c> на Linux); <c>null</c> — не задан.</summary>
    public static IPlatformDesyncFirewall? DesyncFirewall
    {
        get => _desyncFirewall;
        set => _desyncFirewall = value;
    }

    /// <summary>Платформенное чтение системных DNS-резолверов; <c>null</c> — штатное поведение.</summary>
    public static IPlatformDns? Dns
    {
        get => _dns;
        set => _dns = value;
    }

    /// <summary>Платформенный снимок процессов для <see cref="ProcessSnapshot"/>; <c>null</c> — штатное поведение.</summary>
    public static IPlatformProcess? Process
    {
        get => _process;
        set => _process = value;
    }

    /// <summary>Платформенное управление автозапуском; <c>null</c> — штатное поведение.</summary>
    public static IPlatformAutostart? Autostart
    {
        get => _autostart;
        set => _autostart = value;
    }
}

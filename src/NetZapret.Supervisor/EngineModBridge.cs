using NetZapret.Core;
using NetZapret.Core.Rules;

namespace NetZapret.Supervisor;

/// <summary>Выход туннеля (локальный SOCKS5), предоставляемый транспортным модом.</summary>
public sealed record EngineModTunnelExit
{
    public required string Tag { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Host { get; init; } = "127.0.0.1";
    public required int Port { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public bool PreferByDefault { get; init; }
    public IReadOnlyList<string>? BypassProcessNames { get; init; }
    public IReadOnlyList<string>? BypassHosts { get; init; }
}

/// <summary>Выбранный ключ пользовательского протокола мода с назначенным локальным портом.</summary>
public sealed record EngineModActiveKey(
    string Tag,
    string RawKey,
    int LocalPort,
    string? LocalUsername = null,
    string? LocalPassword = null);

/// <summary>Дополнительные свойства фоновой службы мода под присмотром <see cref="ProcessSupervisor"/>.</summary>
public interface IEngineBackgroundService
{
    /// <summary>Запускать эту службу до <c>sing-box</c> (локальные транспортные и DNS-прокси модов).</summary>
    bool StartBeforeEngines { get; }

    /// <summary>Локальный TCP-порт готовности службы, если задан модом.</summary>
    int? ReadyTcpPort { get; }

    /// <summary>Разрешать процессу прямой выход через фильтры при включённом Kill Switch.</summary>
    bool AllowThroughKillSwitch { get; }

    /// <summary>Полный путь к исполняемому файлу службы.</summary>
    string ExecutableFullPath { get; }
}

/// <summary>Сессия модов внутри фонового процесса супервизора (<c>--supervisor</c>).</summary>
public interface ISupervisorModSession
{
    void Load(bool noMods);
    IReadOnlyList<SupervisedService> CreateServices(bool noMods);
    void ConfigureWinws(IList<string> arguments, string presetName, string zapretRoot);
    void StartBackground(CancellationToken cancellationToken);
    Task StopBackgroundAsync(TimeSpan timeout);
}

/// <summary>
/// Мост от ядра запуска движков и супервизора к подсистеме модов хоста
/// без прямой зависимости <c>NetZapret.Supervisor</c> от <c>NetZapret.ModApi</c> или UI.
/// </summary>
public interface IEngineModBridge
{
    bool SafeMode { get; }
    string? LastStagedServicesSha256 { get; }
    IReadOnlyList<EngineModTunnelExit> GetTunnelExits();
    bool IsProtocolIncludedInAutoPick(string scheme);
    void PrepareActiveProtocolKeys(IReadOnlyDictionary<string, IReadOnlyList<EngineModActiveKey>> activeByScheme);
    void PrepareActiveDnsResolver(string? activeFullId);
    string ApplySingBoxHooks(string json, OperatingMode mode, bool dnsOnly);
    ISupervisorModSession CreateSupervisorSession();
}

/// <summary>Точка подключения подсистемы модов к движкам и супервизору.</summary>
public static class EngineModBridge
{
    /// <summary>Ключ командной строки безопасного запуска без модов.</summary>
    public const string NoModsSwitch = "--no-mods";

    /// <summary>
    /// Переменная окружения с SHA-256 актуального <c>mods-services.json</c>,
    /// передаваемая хостом процессу супервизора.
    /// </summary>
    public const string StagedServicesHashEnv = "NETZAPRET_MOD_SERVICES_SHA256";

    private static volatile IEngineModBridge _current = NullEngineModBridge.Instance;

    public static IEngineModBridge Current
    {
        get => _current;
        set => _current = value ?? NullEngineModBridge.Instance;
    }

    private sealed class NullEngineModBridge : IEngineModBridge
    {
        public static NullEngineModBridge Instance { get; } = new();

        public bool SafeMode => false;
        public string? LastStagedServicesSha256 => null;
        public IReadOnlyList<EngineModTunnelExit> GetTunnelExits() => [];
        public bool IsProtocolIncludedInAutoPick(string scheme) => false;
        public void PrepareActiveProtocolKeys(IReadOnlyDictionary<string, IReadOnlyList<EngineModActiveKey>> activeByScheme) { }
        public void PrepareActiveDnsResolver(string? activeFullId) { }
        public string ApplySingBoxHooks(string json, OperatingMode mode, bool dnsOnly) => json;
        public ISupervisorModSession CreateSupervisorSession() => NullSupervisorModSession.Instance;
    }

    private sealed class NullSupervisorModSession : ISupervisorModSession
    {
        public static NullSupervisorModSession Instance { get; } = new();

        public void Load(bool noMods) { }
        public IReadOnlyList<SupervisedService> CreateServices(bool noMods) => [];
        public void ConfigureWinws(IList<string> arguments, string presetName, string zapretRoot) { }
        public void StartBackground(CancellationToken cancellationToken) { }
        public Task StopBackgroundAsync(TimeSpan timeout) => Task.CompletedTask;
    }
}

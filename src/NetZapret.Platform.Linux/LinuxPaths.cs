using NetZapret.Core;

namespace NetZapret.Platform.Linux;

/// <summary>
/// Рассчитанная раскладка каталогов NetZapret на Linux (FHS или переносная).
/// </summary>
/// <param name="Portable">Включён ли переносной режим (<c>NETZAPRET_PORTABLE=1</c> или явный <c>portableRoot</c>).</param>
/// <param name="ProgramDirectory">Каталог установки программы (<see cref="AppPaths.ProgramDirectory"/>).</param>
/// <param name="ConfigDirectory">Каталог настроек (<c>null</c> — относительный <c>config</c>).</param>
/// <param name="RuntimeDirectory">Каталог временных и runtime-файлов (<c>null</c> — относительный <c>runtime</c>).</param>
/// <param name="LogsDirectory">Каталог журналов (<c>null</c> — относительный <c>logs</c>).</param>
/// <param name="ModsDirectory">Каталог модов (<c>null</c> — относительный <c>mods</c>).</param>
public sealed record LinuxPathLayout(
    bool Portable,
    string ProgramDirectory,
    string? ConfigDirectory,
    string? RuntimeDirectory,
    string? LogsDirectory,
    string? ModsDirectory);

/// <summary>
/// Настройка каталогов <see cref="AppPaths"/> на Linux по стандарту FHS с поддержкой
/// переносного режима и переопределения через переменные среды.
/// </summary>
/// <remarks>
/// В пакетной установке Linux корень программы (<c>/opt/netzapret</c>) может быть
/// смонтирован только для чтения, поэтому настройки, состояние, журналы и моды
/// разносятся по стандартным каталогам FHS. Для разработки и портативных сборок
/// достаточно выставить <c>NETZAPRET_PORTABLE=1</c> или передать <c>portableRoot</c>.
/// </remarks>
public static class LinuxPaths
{
    public const string DefaultProgramDirectory = "/opt/netzapret";
    public const string DefaultConfigDirectory = "/etc/netzapret";
    public const string DefaultRuntimeDirectory = "/run/netzapret";
    public const string DefaultLogsDirectory = "/var/log/netzapret";
    public const string DefaultModsDirectory = "/var/lib/netzapret/mods";

    public const string PortableEnvVar = "NETZAPRET_PORTABLE";
    public const string ProgramDirEnvVar = "NETZAPRET_PROGRAM_DIR";
    public const string ConfigDirEnvVar = "NETZAPRET_CONFIG_DIR";
    public const string RuntimeDirEnvVar = "NETZAPRET_RUNTIME_DIR";
    public const string LogsDirEnvVar = "NETZAPRET_LOGS_DIR";
    public const string ModsDirEnvVar = "NETZAPRET_MODS_DIR";

    /// <summary>
    /// Вычисляет раскладку каталогов без побочных эффектов — подходит для модульных тестов
    /// на любой ОС без изменения переменных среды и глобального <see cref="AppPaths"/>.
    /// </summary>
    /// <param name="getEnv">Функция чтения переменной среды по имени.</param>
    /// <param name="fallbackProgramDir">
    /// Запасной каталог программы для переносного режима (<c>NETZAPRET_PORTABLE=1</c>),
    /// если <c>NETZAPRET_PROGRAM_DIR</c> не задан; по умолчанию <see cref="AppContext.BaseDirectory"/>.
    /// </param>
    /// <param name="portableRoot">
    /// Явный корень переносной установки: включает переносную раскладку и размещает
    /// <c>config</c>/<c>runtime</c>/<c>logs</c>/<c>mods</c> внутри этого каталога
    /// (если соответствующие переменные среды не переопределены).
    /// </param>
    public static LinuxPathLayout Resolve(
        Func<string, string?> getEnv,
        string? fallbackProgramDir = null,
        string? portableRoot = null)
    {
        ArgumentNullException.ThrowIfNull(getEnv);

        var envProgram = Clean(getEnv(ProgramDirEnvVar));
        var envConfig = Clean(getEnv(ConfigDirEnvVar));
        var envRuntime = Clean(getEnv(RuntimeDirEnvVar));
        var envLogs = Clean(getEnv(LogsDirEnvVar));
        var envMods = Clean(getEnv(ModsDirEnvVar));

        var cleanedPortableRoot = Clean(portableRoot);
        bool portable = cleanedPortableRoot is not null || IsTruthy(getEnv(PortableEnvVar));

        if (portable)
        {
            if (cleanedPortableRoot is not null)
            {
                return new LinuxPathLayout(
                    Portable: true,
                    ProgramDirectory: envProgram ?? cleanedPortableRoot,
                    ConfigDirectory: envConfig ?? JoinChild(cleanedPortableRoot, "config"),
                    RuntimeDirectory: envRuntime ?? JoinChild(cleanedPortableRoot, "runtime"),
                    LogsDirectory: envLogs ?? JoinChild(cleanedPortableRoot, "logs"),
                    ModsDirectory: envMods ?? JoinChild(cleanedPortableRoot, "mods"));
            }

            // При NETZAPRET_PORTABLE=1 без явного корня оставляем null в каталогах данных,
            // чтобы AppPaths работал с относительными config/, runtime/, logs/, mods/ (как на Windows).
            return new LinuxPathLayout(
                Portable: true,
                ProgramDirectory: envProgram ?? Clean(fallbackProgramDir) ?? AppContext.BaseDirectory,
                ConfigDirectory: envConfig,
                RuntimeDirectory: envRuntime,
                LogsDirectory: envLogs,
                ModsDirectory: envMods);
        }

        return new LinuxPathLayout(
            Portable: false,
            ProgramDirectory: envProgram ?? DefaultProgramDirectory,
            ConfigDirectory: envConfig ?? DefaultConfigDirectory,
            RuntimeDirectory: envRuntime ?? DefaultRuntimeDirectory,
            LogsDirectory: envLogs ?? DefaultLogsDirectory,
            ModsDirectory: envMods ?? DefaultModsDirectory);
    }

    /// <summary>Вычисляет раскладку и применяет её к <see cref="AppPaths"/>.</summary>
    public static LinuxPathLayout Apply(string? portableRoot = null, Func<string, string?>? getEnv = null)
    {
        var layout = Resolve(getEnv ?? Environment.GetEnvironmentVariable, AppContext.BaseDirectory, portableRoot);
        Apply(layout);
        return layout;
    }

    /// <summary>Применяет готовую раскладку <paramref name="layout"/> к <see cref="AppPaths"/>.</summary>
    public static void Apply(LinuxPathLayout layout) =>
        Apply(
            layout,
            v => AppPaths.ProgramDirectory = v,
            v => AppPaths.ConfigDirectory = v,
            v => AppPaths.RuntimeDirectory = v,
            v => AppPaths.LogsDirectory = v,
            v => AppPaths.ModsDirectory = v);

    internal static void Apply(
        LinuxPathLayout layout,
        Action<string> setProgram,
        Action<string?> setConfig,
        Action<string?> setRuntime,
        Action<string?> setLogs,
        Action<string?> setMods)
    {
        ArgumentNullException.ThrowIfNull(layout);

        setProgram(layout.ProgramDirectory);
        setConfig(layout.ConfigDirectory);
        setRuntime(layout.RuntimeDirectory);
        setLogs(layout.LogsDirectory);
        setMods(layout.ModsDirectory);
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return value.Trim();
    }

    private static bool IsTruthy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        return value.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
    }

    private static string JoinChild(string root, string child)
    {
        // При передаче POSIX-пути на Windows в тестах сохраняем прямой разделитель '/'.
        if (root.Contains('/') && !root.Contains('\\'))
            return root.TrimEnd('/') + "/" + child;

        return Path.Combine(root, child);
    }
}

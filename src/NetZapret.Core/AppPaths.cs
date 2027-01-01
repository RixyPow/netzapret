namespace NetZapret.Core;

/// <summary>
/// Базовые каталоги программы: установка (только чтение), конфиги, runtime и журналы.
/// </summary>
/// <remarks>
/// <para>
/// На Windows по умолчанию действует переносная раскладка: <see cref="ProgramDirectory"/>
/// указывает на каталог сборки (<see cref="AppContext.BaseDirectory"/>), а <see cref="ConfigDirectory"/>,
/// <see cref="RuntimeDirectory"/> и <see cref="LogsDirectory"/> не переопределены — пути
/// остаются относительными к рабочему каталогу (<c>config/</c>, <c>runtime/</c>, <c>logs/</c>).
/// </para>
/// <para>
/// На Linux в пакетной установке (FHS) и на Android точка входа задаёт каталоги явно
/// (например, <c>/usr/lib/netzapret</c>, <c>/etc/netzapret</c>, <c>/run/netzapret</c>,
/// <c>/var/log/netzapret</c>) до первого обращения к библиотекам.
/// </para>
/// </remarks>
public static class AppPaths
{
    private sealed record ScopeState(
        string? ProgramDirectory,
        string? ConfigDirectory,
        string? RuntimeDirectory,
        string? LogsDirectory,
        string? ModsDirectory);

    private static readonly AsyncLocal<ScopeState?> Scoped = new();

    private static string _programDirectory = AppContext.BaseDirectory;
    private static string? _configDirectory;
    private static string? _runtimeDirectory;
    private static string? _logsDirectory;
    private static string? _modsDirectory;

    /// <summary>Каталог программы (движки <c>engines/</c>, встроенные пресеты и ассеты; может быть read-only).</summary>
    public static string ProgramDirectory
    {
        get => Scoped.Value?.ProgramDirectory ?? _programDirectory;
        set => _programDirectory = value;
    }

    /// <summary>Корень пользовательских настроек (<c>null</c> — относительный каталог <c>config</c>).</summary>
    public static string? ConfigDirectory
    {
        get => Scoped.Value is { } s ? s.ConfigDirectory : _configDirectory;
        set => _configDirectory = value;
    }

    /// <summary>Корень файлов состояния и кэшей (<c>null</c> — относительный каталог <c>runtime</c>).</summary>
    public static string? RuntimeDirectory
    {
        get => Scoped.Value is { } s ? s.RuntimeDirectory : _runtimeDirectory;
        set => _runtimeDirectory = value;
    }

    /// <summary>Корень журналов (<c>null</c> — относительный каталог <c>logs</c>).</summary>
    public static string? LogsDirectory
    {
        get => Scoped.Value is { } s ? s.LogsDirectory : _logsDirectory;
        set => _logsDirectory = value;
    }

    /// <summary>Корень каталога модов (<c>null</c> — относительный каталог <c>mods</c>).</summary>
    public static string? ModsDirectory
    {
        get => Scoped.Value is { } s ? s.ModsDirectory : _modsDirectory;
        set => _modsDirectory = value;
    }

    /// <summary>Путь внутри каталога программы (<see cref="ProgramDirectory"/>).</summary>
    public static string ProgramPath(params string[] parts) => Combine(ProgramDirectory, parts);

    /// <summary>Путь внутри каталога настроек (<see cref="ConfigDirectory"/> или <c>config</c>).</summary>
    public static string ConfigPath(params string[] parts) => Combine(ConfigDirectory ?? "config", parts);

    /// <summary>Путь внутри каталога состояния (<see cref="RuntimeDirectory"/> или <c>runtime</c>).</summary>
    public static string RuntimePath(params string[] parts) => Combine(RuntimeDirectory ?? "runtime", parts);

    /// <summary>Путь внутри каталога журналов (<see cref="LogsDirectory"/> или <c>logs</c>).</summary>
    public static string LogPath(params string[] parts) => Combine(LogsDirectory ?? "logs", parts);

    /// <summary>Путь внутри каталога модов (<see cref="ModsDirectory"/> или <c>mods</c>).</summary>
    public static string ModsPath(params string[] parts) => Combine(ModsDirectory ?? "mods", parts);

    /// <summary>Сбрасывает пути к переносным значениям по умолчанию (для тестов).</summary>
    public static void Reset()
    {
        Scoped.Value = null;
        _programDirectory = AppContext.BaseDirectory;
        _configDirectory = null;
        _runtimeDirectory = null;
        _logsDirectory = null;
        _modsDirectory = null;
    }

    /// <summary>
    /// Временное переопределение путей в рамках текущего асинхронного контекста
    /// (безопасно для параллельных тестов — не затрагивает соседние потоки).
    /// </summary>
    internal static IDisposable UseScope(
        string? programDirectory = null,
        string? configDirectory = null,
        string? runtimeDirectory = null,
        string? logsDirectory = null,
        string? modsDirectory = null)
    {
        var previous = Scoped.Value;
        Scoped.Value = new ScopeState(programDirectory, configDirectory, runtimeDirectory, logsDirectory, modsDirectory);
        return new ScopeRestore(previous);
    }

    private sealed class ScopeRestore(ScopeState? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Scoped.Value = previous;
        }
    }

    private static string Combine(string root, string[] parts)
    {
        if (parts.Length == 0)
            return root;

        var all = new string[parts.Length + 1];
        all[0] = root;
        Array.Copy(parts, 0, all, 1, parts.Length);
        return Path.Combine(all);
    }
}

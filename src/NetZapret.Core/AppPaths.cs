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
    /// <summary>Каталог программы (движки <c>engines/</c>, встроенные пресеты и ассеты; может быть read-only).</summary>
    public static string ProgramDirectory { get; set; } = AppContext.BaseDirectory;

    /// <summary>Корень пользовательских настроек (<c>null</c> — относительный каталог <c>config</c>).</summary>
    public static string? ConfigDirectory { get; set; }

    /// <summary>Корень файлов состояния и кэшей (<c>null</c> — относительный каталог <c>runtime</c>).</summary>
    public static string? RuntimeDirectory { get; set; }

    /// <summary>Корень журналов (<c>null</c> — относительный каталог <c>logs</c>).</summary>
    public static string? LogsDirectory { get; set; }

    /// <summary>Путь внутри каталога программы (<see cref="ProgramDirectory"/>).</summary>
    public static string ProgramPath(params string[] parts) => Combine(ProgramDirectory, parts);

    /// <summary>Путь внутри каталога настроек (<see cref="ConfigDirectory"/> или <c>config</c>).</summary>
    public static string ConfigPath(params string[] parts) => Combine(ConfigDirectory ?? "config", parts);

    /// <summary>Путь внутри каталога состояния (<see cref="RuntimeDirectory"/> или <c>runtime</c>).</summary>
    public static string RuntimePath(params string[] parts) => Combine(RuntimeDirectory ?? "runtime", parts);

    /// <summary>Путь внутри каталога журналов (<see cref="LogsDirectory"/> или <c>logs</c>).</summary>
    public static string LogPath(params string[] parts) => Combine(LogsDirectory ?? "logs", parts);

    /// <summary>Сбрасывает пути к переносным значениям по умолчанию (для тестов).</summary>
    public static void Reset()
    {
        ProgramDirectory = AppContext.BaseDirectory;
        ConfigDirectory = null;
        RuntimeDirectory = null;
        LogsDirectory = null;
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

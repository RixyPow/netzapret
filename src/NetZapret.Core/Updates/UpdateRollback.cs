namespace NetZapret.Core.Updates;

/// <summary>
/// Подготовка настроек к откату на прошлую версию: резервная копия и защита от
/// немедленного автообновления обратно.
/// </summary>
/// <remarks>
/// Старая версия прочитает <c>netzapret.json</c> от новой без ошибок, но при первом
/// сохранении отбросит неизвестные ей поля. Резервная копия <c>.bak</c> рядом сохраняет
/// исходный файл целиком, выключение <see cref="AppSettings.AutoInstallUpdates"/> и
/// отметка <see cref="AppSettings.DismissedUpdate"/> не дают программе молча обновиться
/// обратно при следующем запуске, а запись <see cref="AppSettings.LastRunVersion"/>
/// убирает ложное уведомление «обновлён до …» в старом исполняемом файле.
/// </remarks>
public static class UpdateRollback
{
    /// <summary>Является ли переход с <paramref name="fromVersion"/> на <paramref name="toVersion"/> откатом.</summary>
    public static bool IsDowngrade(string fromVersion, string toVersion) =>
        UpdateCheck.IsOlder(toVersion, fromVersion);

    /// <summary>
    /// Возвращает настройки для безопасного отката: автообновление выключено,
    /// откаченная версия отмечена как пропущенная, а целевая записана в <c>LastRunVersion</c>.
    /// </summary>
    public static AppSettings PrepareSettings(AppSettings settings, string fromVersion, string toVersion) =>
        settings with
        {
            AutoInstallUpdates = false,
            DismissedUpdate = fromVersion,
            LastRunVersion = toVersion,
        };

    /// <summary>
    /// Делает резервную копию файла настроек рядом с расширением <c>.bak</c>,
    /// оставляя сам исходный файл на месте.
    /// </summary>
    /// <returns>Путь к копии или <c>null</c>, если исходного файла нет.</returns>
    public static string? BackupSettingsFile(string settingsPath)
    {
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
            return null;

        var backup = settingsPath + ".bak";
        File.Copy(settingsPath, backup, overwrite: true);
        return backup;
    }
}

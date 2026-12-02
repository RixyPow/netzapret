using System.Text;

namespace NetZapret.Core.Mods;

/// <summary>
/// Предохранитель от падения при загрузке модов.
/// </summary>
/// <remarks>
/// Если сторонняя сборка вызывает неуправляемое падение или переполнение стека,
/// обычный <c>try/catch</c> его не поймает — процесс завершится аварийно.
/// Перед загрузкой каждого мода сюда пишется его идентификатор; после удачной
/// загрузки всех модов файл удаляется. Если на следующем запуске файл всё ещё
/// лежит на диске, программа автоматически стартует без модов и называет виновника.
/// </remarks>
public static class ModCrashGuard
{
    public static string DefaultLockPath => Path.Combine("runtime", "mods-loading.lock");

    /// <summary>
    /// Проверяет, не оборвался ли прошлый запуск на загрузке мода.
    /// Возвращает идентификатор мода (или пустую строку, если файл пустой),
    /// либо <c>null</c>, если прошлый запуск прошёл штатно.
    /// </summary>
    public static string? ConsumePreviousCrash(string? lockPath = null)
    {
        var path = lockPath ?? DefaultLockPath;

        if (!File.Exists(path))
            return null;

        string culprit = string.Empty;

        try
        {
            culprit = File.ReadAllText(path, Encoding.UTF8).Trim();
        }
        catch (Exception)
        {
            // Даже если файл не прочитался, сам факт его наличия говорит о незавершённой загрузке.
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // Не удалось удалить — следующий запуск попробует снова.
        }

        return culprit;
    }

    /// <summary>Отмечает начало загрузки конкретного мода.</summary>
    public static void BeginMod(string modId, string? lockPath = null)
    {
        var path = lockPath ?? DefaultLockPath;

        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));

            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(path, modId, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception)
        {
            // Запись маркера не должна мешать запуску.
        }
    }

    /// <summary>Снимает маркер после завершения загрузки всех модов.</summary>
    public static void FinishAll(string? lockPath = null)
    {
        var path = lockPath ?? DefaultLockPath;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
            // Не критично.
        }
    }
}

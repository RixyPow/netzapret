using System.IO;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>
/// Строка в общий журнал.
/// </summary>
/// <remarks>
/// Тот же файл, что у супервизора, и тот же, что показывает окно
/// «Журнал»: у окна консоли нет, а заводить второй журнал ради одной
/// строки значило бы разложить историю одного запуска по двум файлам.
/// Писать в него из двух процессов разом безопасно —
/// <see cref="SharedLogWriter"/> для того и заведён.
/// </remarks>
internal static class Journal
{
    private static readonly object Gate = new();
    private static string? _path;
    private static SharedLogWriter? _writer;

    /// <param name="source">Кто пишет: «конфиг», «подписка».</param>
    public static void Write(string source, string message)
    {
        try
        {
            var full = Path.GetFullPath(Path.Combine("runtime", "supervisor.log"));
            SharedLogWriter? writer;

            lock (Gate)
            {
                // Храним один писатель на путь: создавать именованный Mutex и проверять
                // размер файла на каждую строку журнала дорого. Если сменилась рабочая
                // папка (в тестах), переоткрываем.
                if (_writer is null || !string.Equals(_path, full, StringComparison.OrdinalIgnoreCase))
                {
                    _writer?.Dispose();
                    _writer = SharedLogWriter.TryOpen(full);
                    _path = _writer is null ? null : full;
                }

                writer = _writer;
            }

            writer?.WriteLine($"[{DateTime.Now:HH:mm:ss}] {source}: {message}");
        }
        catch (Exception)
        {
            // Потеря строки журнала не должна ронять то, о чём она.
        }
    }
}

using NetZapret.Core;

namespace NetZapret.Supervisor;

/// <summary>
/// Запись строк в общий журнал супервизора (<c>runtime/supervisor.log</c>) из любого процесса.
/// </summary>
/// <remarks>
/// Использует <see cref="SharedLogWriter"/>, поэтому безопасна при одновременной записи
/// из супервизора и клиентского окна/CLI. Подключается к <see cref="AppJournal.Sink"/>
/// через <see cref="Attach"/>.
/// </remarks>
public static class SupervisorJournal
{
    private static readonly object Gate = new();
    private static string? _path;
    private static SharedLogWriter? _writer;

    /// <summary>Подключает <see cref="Write"/> к общему <see cref="AppJournal.Sink"/>.</summary>
    public static void Attach()
    {
        AppJournal.Sink ??= Write;
    }

    /// <param name="source">Кто пишет: «конфиг», «подписка», «движки».</param>
    public static void Write(string source, string message)
    {
        try
        {
            var full = Path.GetFullPath(AppPaths.RuntimePath("supervisor.log"));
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

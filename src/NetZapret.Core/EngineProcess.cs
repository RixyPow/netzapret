using System.Diagnostics;

namespace NetZapret.Core;

/// <summary>
/// Запущенный движок глазами надзора и замера серверов: минимальный контракт процесса.
/// </summary>
/// <remarks>
/// На Windows и Linux каждый движок — отдельный процесс (<see cref="OsEngineProcess"/>);
/// абстракция также позволяет подменять запуск в тестах и в альтернативных хостах
/// (например, libbox / привилегированный демон).
/// </remarks>
public interface IEngineProcess : IDisposable
{
    /// <summary>Номер процесса — для журнала, «Диагностики» и замера нагрузки.</summary>
    int Id { get; }

    bool HasExited { get; }

    /// <summary>Код выхода; читается только после <see cref="HasExited"/>.</summary>
    int ExitCode { get; }

    /// <summary>Стандартный вывод движка; обязан вычитываться, иначе процесс встанет на записи.</summary>
    StreamReader StandardOutput { get; }

    /// <summary>Поток ошибок движка.</summary>
    StreamReader StandardError { get; }

    void Kill(bool entireProcessTree);

    Task WaitForExitAsync(CancellationToken cancellationToken);
}

/// <summary>Движок — обычный процесс ОС.</summary>
public sealed class OsEngineProcess(Process process) : IEngineProcess
{
    public Process Process { get; } = process;

    public int Id => Process.Id;

    public bool HasExited => Process.HasExited;

    public int ExitCode => Process.ExitCode;

    public StreamReader StandardOutput => Process.StandardOutput;

    public StreamReader StandardError => Process.StandardError;

    public void Kill(bool entireProcessTree) => Process.Kill(entireProcessTree);

    public Task WaitForExitAsync(CancellationToken cancellationToken) => Process.WaitForExitAsync(cancellationToken);

    public void Dispose() => Process.Dispose();
}

/// <summary>Как поднимается движок по описанию запуска.</summary>
public static class EngineLauncher
{
    private static readonly AsyncLocal<Func<object, ProcessStartInfo, IEngineProcess?>?> Scoped = new();
    private static Func<object, ProcessStartInfo, IEngineProcess?> _start = StartProcess;

    /// <summary>Запуск движка; <c>null</c> — не запустился. По умолчанию — процесс ОС.</summary>
    public static Func<object, ProcessStartInfo, IEngineProcess?> Start
    {
        get => Scoped.Value ?? _start;
        set => _start = value ?? StartProcess;
    }

    /// <summary>Штатный запуск процессом ОС.</summary>
    public static IEngineProcess? StartProcess(object owner, ProcessStartInfo startInfo) =>
        Process.Start(startInfo) is { } process ? new OsEngineProcess(process) : null;

    /// <summary>
    /// Временная подмена запуска движков в рамках текущего асинхронного контекста
    /// (безопасно для параллельных тестов).
    /// </summary>
    internal static IDisposable UseScope(Func<object, ProcessStartInfo, IEngineProcess?> start)
    {
        var previous = Scoped.Value;
        Scoped.Value = start;
        return new ScopeRestore(previous);
    }

    private sealed class ScopeRestore(Func<object, ProcessStartInfo, IEngineProcess?>? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Scoped.Value = previous;
        }
    }
}

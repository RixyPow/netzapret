using System.Diagnostics;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Diagnostics;

namespace NetZapret.Zapret;

/// <summary>
/// Пробный winws2: один рецепт (или пресет целиком) — только на портах пробы,
/// рядом с работающим десинком.
/// </summary>
/// <remarks>
/// <para>
/// Окно рецептов поднимало такой же winws2, но требовало остановить движки:
/// второй экземпляр обрабатывал бы те же пакеты поверх первого. С 27.10
/// основной winws2 порты пробы не перехватывает (<see cref="TunnelCapture.KeepProbesOut"/>),
/// а этот перехватывает только их (<see cref="WinwsCommandLine.ProbeLine"/>), —
/// подбор маршрута проверяет рецепт, не трогая соединений человека
/// (владелец: «отдельный winws2»).
/// </para>
/// <para>
/// Нужны права администратора: winws2 открывает WinDivert. Окно их имеет.
/// </para>
/// </remarks>
public sealed class RecipeTrial : IAsyncDisposable
{
    /// <summary>Строка winws2 о начатом перехвате — раньше неё пакеты не снимаются.</summary>
    private const string CaptureStarted = "capture is started";

    /// <summary>Сколько ждать начала перехвата.</summary>
    private static readonly TimeSpan Ready = TimeSpan.FromSeconds(6);

    /// <summary>
    /// Доводка после начала перехвата: между разбором настроек и первым
    /// перехваченным пакетом драйвер успевает не всегда (окно рецептов, 21.09).
    /// </summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(250);

    /// <summary>Сколько ждать ухода снятого процесса: следующий не поднимется, пока WinDivert занят.</summary>
    private static readonly TimeSpan Leaves = TimeSpan.FromMilliseconds(3000);

    /// <summary>Пауза перед однократным повтором, если драйвер WinDivert ещё освобождает фильтр прошлого запуска.</summary>
    private static readonly TimeSpan FilterBusyRetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly Process _process;
    private readonly int _registeredPid;
    private int _disposed;

    private RecipeTrial(Process process, int registeredPid)
    {
        _process = process;
        _registeredPid = registeredPid;
    }

    /// <summary>Сериализует запись <see cref="ListPath"/> и запуск пробного winws2 на общих портах пробы.</summary>
    public static readonly SemaphoreSlim TrialGate = new(1, 1);

    /// <summary>Файл имён пробного профиля.</summary>
    public static string ListPath => Path.GetFullPath(AppPaths.RuntimePath("probe", "recipe.txt"));

    /// <summary>
    /// Поднимает пробный winws2 с рецептом <paramref name="recipe"/>, а без него — с пресетом целиком.
    /// </summary>
    /// <returns>Поднятый пробный winws2 либо причина, по которой он не поднялся.</returns>
    public static async Task<(RecipeTrial? Trial, string? Failure)> StartAsync(
        ZapretPaths paths,
        ZapretPreset preset,
        OwnDesyncProfile? recipe,
        CancellationToken cancellationToken)
    {
        var line = WinwsCommandLine.ProbeLine(preset, recipe, paths.Root);

        if (line is null)
            return (null, "у пресета свой фильтр перехвата файлом — сузить его до портов пробы нечем");

        return await StartRawAsync(paths, line, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Поднимает пробный winws2 с готовой строкой аргументов (например, точечная проба рецепта для VPN-сервера).
    /// </summary>
    public static async Task<(RecipeTrial? Trial, string? Failure)> StartRawAsync(
        ZapretPaths paths,
        IReadOnlyList<string> line,
        CancellationToken cancellationToken)
    {
        var first = await StartRawOnceAsync(paths, line, cancellationToken).ConfigureAwait(false);
        if (first.Trial is not null || !IsFilterBusyFailure(first.Failure))
            return first;

        // Предыдущий пробный winws2 мог ещё закрывать хэндл WinDivert — даём драйверу 500 мс и пробуем один раз повторно.
        await Task.Delay(FilterBusyRetryDelay, cancellationToken).ConfigureAwait(false);
        return await StartRawOnceAsync(paths, line, cancellationToken).ConfigureAwait(false);
    }

    public static bool IsFilterBusyFailure(string? failure) =>
        failure is not null
        && failure.Contains("already running with the same filter", StringComparison.OrdinalIgnoreCase);

    private static async Task<(RecipeTrial? Trial, string? Failure)> StartRawOnceAsync(
        ZapretPaths paths,
        IReadOnlyList<string> line,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(paths.ExecutablePath))
            return (null, "winws2 не найден рядом с программой");

        WinwsCommandLine.PrepareWritable(line, paths.Root);

        var start = new ProcessStartInfo(paths.ExecutablePath)
        {
            WorkingDirectory = paths.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        foreach (var argument in line)
            start.ArgumentList.Add(argument);

        var said = new List<string>();
        var capturing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outEof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errEof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Heard(string? text, TaskCompletionSource eof)
        {
            if (text is null)
            {
                eof.TrySetResult();
                return;
            }

            lock (said)
            {
                if (said.Count < 40)
                    said.Add(text);
            }

            if (text.Contains(CaptureStarted, StringComparison.OrdinalIgnoreCase))
                capturing.TrySetResult();
        }

        Process process;

        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("процесс не создан");
        }
        catch (Exception ex)
        {
            return (null, "winws2 не запустился: " + ex.GetBaseException().Message);
        }

        // Регистрируем пробный winws2 сразу после запуска, чтобы Doctor.Orphans и
        // OtherBypassScan не приняли его за зависший процесс во время автонастроек
        // YouTube/Discord или подбора маршрута (отчёт NZ-43BC6A, 29.12).
        int registeredPid = 0;
        try
        {
            registeredPid = process.Id;
            EphemeralProcesses.Register(registeredPid);
        }
        catch (InvalidOperationException)
        {
        }

        var trial = new RecipeTrial(process, registeredPid);

        try
        {
            process.OutputDataReceived += (_, e) => Heard(e.Data, outEof);
            process.ErrorDataReceived += (_, e) => Heard(e.Data, errEof);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var exited = process.WaitForExitAsync(readyCts.Token);
            var first = await Task.WhenAny(capturing.Task, exited, Task.Delay(Ready, readyCts.Token)).ConfigureAwait(false);
            readyCts.Cancel();

            // Если WaitForExitAsync завершился с исключением после отмены или гонки,
            // наблюдаем задачу, чтобы не оставить UnobservedTaskException.
            _ = exited.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            if (first != capturing.Task)
            {
                // HasExited и ExitCode читаются до DisposeAsync: после него
                // процесс закрыт, и обращение к свойствам бросит ObjectDisposedException.
                bool exitedEarly = process.HasExited;
                int exitCode = exitedEarly ? process.ExitCode : 0;

                // При быстром выходе WaitForExitAsync может завершиться до прихода последних строк
                // из асинхронных колбэков stdout/stderr — ждём EOF до 500 мс.
                if (exitedEarly)
                {
                    await Task.WhenAny(
                        Task.WhenAll(outEof.Task, errEof.Task),
                        Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None)).ConfigureAwait(false);
                }

                string tail;

                lock (said)
                    tail = string.Join(" | ", said.Where(s => s.Length > 0).TakeLast(3));

                await trial.DisposeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                return (null, exitedEarly
                    ? $"winws2 завершился с кодом {exitCode}" + (tail.Length > 0 ? $": {tail}" : string.Empty)
                    : "winws2 не начал перехват за 6 с");
            }

            await Task.Delay(Settle, cancellationToken).ConfigureAwait(false);
            return (trial, null);
        }
        catch
        {
            await trial.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);

                using var leave = new CancellationTokenSource(Leaves);
                await _process.WaitForExitAsync(leave.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Ушёл сам или не дождались — следующий запуск это покажет.
        }

        _process.Dispose();
        if (_registeredPid > 0)
            EphemeralProcesses.Unregister(_registeredPid);
    }
}

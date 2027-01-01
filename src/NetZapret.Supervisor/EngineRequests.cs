using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetZapret.Core;

namespace NetZapret.Supervisor;

/// <summary>Что просят сделать с движками.</summary>
public enum EngineVerb
{
    Start,
    Stop,
    Restart,
}

/// <summary>Просьба к окну о движках.</summary>
public sealed record EngineRequest
{
    public required string Id { get; init; }

    public required EngineVerb Verb { get; init; }

    /// <summary>Кто просит — уходит в журнал окна.</summary>
    public required string From { get; init; }

    public required DateTimeOffset At { get; init; }
}

/// <summary>Ответ окна на просьбу.</summary>
public sealed record EngineReply
{
    public required string Id { get; init; }

    public required bool Ok { get; init; }

    public required string Message { get; init; }
}

/// <summary>Чем кончилась просьба для просившего.</summary>
/// <param name="Taken">Окно просьбу забрало.</param>
/// <param name="Reply">Что окно ответило; <c>null</c> — не ответило в срок.</param>
public sealed record EngineAsked(bool Taken, EngineReply? Reply);

/// <summary>
/// Просьба к открытому окну — запустить, погасить или перезапустить движки — файлом в <c>runtime\</c>.
/// </summary>
/// <remarks>
/// <para>
/// Заведено 11.11. <c>nz</c> прав администратора не просит намеренно, а движкам они нужны:
/// поднять и погасить их могло только окно — кнопкой либо ключами <c>--start</c> и <c>--stop</c>,
/// то есть через UAC. Проверка правки пресета или модуля lua вживую упиралась в человека:
/// вечером 10.11 каждую из трёх правок модуля владельцу пришлось запускать руками. Теперь
/// <c>nz</c> оставляет просьбу, а окно, у которого права есть, делает то же, что его кнопка
/// (<c>EngineControl</c>), и отвечает теми же словами.
/// </para>
/// <para>
/// Файлом, а не именованным событием, как <see cref="SupervisorStop"/>: объекты окна созданы
/// от администратора, и программе без прав их не поднять, а просьбе нужен ещё и ответ словами.
/// </para>
/// <para>
/// В просьбе только глагол — ни путей, ни ключей: окно запускает движки со своими настройками.
/// Новых прав она не даёт: кто может писать в папку программы, тот и так правит её настройки,
/// пресеты и модули, которые движки прочтут при следующем запуске.
/// </para>
/// </remarks>
public static class EngineRequests
{
    public static string RequestPath => AppPaths.RuntimePath("engines.request.json");

    public static string ReplyPath => AppPaths.RuntimePath("engines.reply.json");

    /// <summary>
    /// Просьба старше этого не исполняется.
    /// </summary>
    /// <remarks>
    /// Окно смотрит раз в секунду, так что свежая просьба лежит недолго. Старая — значит,
    /// окна тогда не было: исполнить её при следующем запуске значило бы погасить движки
    /// через час после того, как человек об этом и думать забыл.
    /// </remarks>
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(20);

    /// <summary>Сколько знаков имени просившего уходит в журнал окна.</summary>
    private const int FromLimit = 24;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Состояние ожидающей просьбы для <see cref="SendAsync"/>.</summary>
    internal enum PendingState
    {
        /// <summary>Файл всё ещё содержит нашу просьбу.</summary>
        Waiting,

        /// <summary>Файл удалён — окно забрало просьбу.</summary>
        Taken,

        /// <summary>Файл перезаписан другим вызовом с другим идентификатором — наша просьба не дойдёт.</summary>
        Superseded,
    }

    private static readonly ConcurrentDictionary<string, string> MutexNames = new(StringComparer.OrdinalIgnoreCase);

    private static string MutexNameFor(string path)
    {
        var full = Path.GetFullPath(path);
        if (MutexNames.TryGetValue(full, out var cached))
            return cached;

        // В работе путь всегда один (RequestPath), в тестах — временные; сбрасываем при разрастании.
        if (MutexNames.Count > 64)
            MutexNames.Clear();

        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..16];
        var name = @"Local\NetZapret.EngineRequests." + hash;
        MutexNames[full] = name;
        return name;
    }

    private static T WithRequestLock<T>(string path, Func<T> action)
    {
        var mutexName = MutexNameFor(path);

        Mutex? mutex = null;
        bool acquired = false;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name: mutexName);
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(2));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            mutex?.Dispose();
            mutex = null;
        }

        try
        {
            return action();
        }
        finally
        {
            if (acquired && mutex is not null)
            {
                try { mutex.ReleaseMutex(); }
                catch (ApplicationException) { }
            }

            mutex?.Dispose();
        }
    }

    /// <summary>Оставляет просьбу; прежняя, которую окно не забрало, заменяется.</summary>
    public static EngineRequest Ask(EngineVerb verb, string from, DateTimeOffset now, string? path = null)
    {
        var target = path ?? RequestPath;
        var request = new EngineRequest
        {
            Id = Guid.NewGuid().ToString("N"),
            Verb = verb,
            From = from,
            At = now,
        };

        WithRequestLock(target, () =>
        {
            Write(target, JsonSerializer.Serialize(request, Options));
            return 0;
        });

        return request;
    }

    /// <summary>
    /// Забирает просьбу: файл удаляется, чтобы она не исполнилась дважды.
    /// </summary>
    /// <returns>
    /// <c>null</c> — просьбы нет, она не читается, устарела либо файл не удалился (тогда она
    /// осталась бы лежать и исполнялась бы на каждом круге).
    /// </returns>
    public static EngineRequest? Take(DateTimeOffset now, string? path = null)
    {
        path ??= RequestPath;

        // Быстрая проверка без системного мьютекса и SHA-256: EngineRequestWatch опрашивает
        // раз в секунду, и в 99,99 % тиков файла просьбы нет (иначе 86 400 создания Mutex в сутки).
        // Повторная проверка под замком ниже сохраняет атомарность, когда файл появился.
        if (!File.Exists(path))
            return null;

        return WithRequestLock(path, () =>
        {
            if (!File.Exists(path))
                return (EngineRequest?)null;

            EngineRequest? request = null;

            try
            {
                var raw = Core.AtomicFile.ReadAllTextWithRetry(path, attempts: 4, delayMs: 20);
                request = JsonSerializer.Deserialize<EngineRequest>(raw, Options);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (SupervisorState.IsBusy(ex))
            {
                // Файл занят в момент атомарной замены (AtomicFile.WriteAllText): не удаляем
                // исправную просьбу, иначе отправитель решит, что её забрали, и зависнет на 3 минуты.
                return null;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                // Не просьба — мусор: убрать и забыть.
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (SupervisorState.IsBusy(ex))
            {
                return null;
            }

            if (request is null || string.IsNullOrWhiteSpace(request.Id) || !Enum.IsDefined(request.Verb))
                return null;

            // Из будущего — тоже не свежая: часы у просившего и у окна одни.
            var age = now - request.At;

            if (age > Fresh || age < -Fresh)
                return null;

            return request with { From = Plain(request.From) };
        });
    }

    /// <summary>Лежит ли ещё просьба с этим номером — окно её не забрало.</summary>
    public static bool Pending(string id, string? path = null) =>
        CheckPending(id, path) == PendingState.Waiting;

    internal static PendingState CheckPending(string id, string? path = null)
    {
        path ??= RequestPath;

        try
        {
            if (!File.Exists(path))
                return PendingState.Taken;

            var raw = Core.AtomicFile.ReadAllTextWithRetry(path, attempts: 4, delayMs: 20);
            var parsed = JsonSerializer.Deserialize<EngineRequest>(raw, Options);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Id))
                return PendingState.Taken;

            return parsed.Id == id ? PendingState.Waiting : PendingState.Superseded;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or NotSupportedException)
        {
            return PendingState.Taken;
        }
        catch (Exception ex) when (SupervisorState.IsBusy(ex))
        {
            // Временная блокировка чтения не доказывает, что просьбу уже забрали:
            // пока файл существует, ждём следующего опроса вместо ложного «принято».
            return File.Exists(path) ? PendingState.Waiting : PendingState.Taken;
        }
    }

    /// <summary>Убирает свою просьбу, которую никто не забрал; чужую не трогает.</summary>
    public static void Withdraw(string id, string? path = null)
    {
        path ??= RequestPath;

        WithRequestLock(path, () =>
        {
            if (!Pending(id, path))
                return 0;

            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (SupervisorState.IsBusy(ex))
            {
                // Устареет сама: Take её не исполнит.
            }

            return 0;
        });
    }

    /// <summary>Ответ окна — просившему.</summary>
    public static void Answer(EngineReply reply, string? path = null) =>
        Write(path ?? ReplyPath, JsonSerializer.Serialize(reply, Options));

    /// <summary>Ответ на просьбу с этим номером; <c>null</c> — его ещё нет.</summary>
    public static EngineReply? Answered(string id, string? path = null)
    {
        path ??= ReplyPath;

        try
        {
            if (!File.Exists(path))
                return null;

            var raw = Core.AtomicFile.ReadAllTextWithRetry(path, attempts: 4, delayMs: 20);
            var reply = JsonSerializer.Deserialize<EngineReply>(raw, Options);

            return reply?.Id == id ? reply : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Оставляет просьбу и ждёт: сперва — что окно её заберёт, потом — что ответит.
    /// </summary>
    /// <param name="take">Сколько ждать, пока окно заберёт просьбу; не забрало — она убирается.</param>
    /// <param name="answer">Сколько ждать ответа: перезапуск — это остановка, пауза и сборка конфига.</param>
    /// <param name="taken">Зовётся, когда окно просьбу забрало.</param>
    public static async Task<EngineAsked> SendAsync(
        EngineVerb verb,
        string from,
        TimeSpan take,
        TimeSpan answer,
        Action? taken,
        CancellationToken cancellationToken,
        string? requestPath = null,
        string? replyPath = null)
    {
        var step = TimeSpan.FromMilliseconds(200);
        var request = Ask(verb, from, DateTimeOffset.Now, requestPath);

        try
        {
            var takeSw = Stopwatch.StartNew();
            while (true)
            {
                var state = CheckPending(request.Id, requestPath);
                if (state == PendingState.Taken)
                    break;

                if (state == PendingState.Superseded)
                {
                    // Другой процесс успел переписать файл просьбы. Если окно всё же успело
                    // забрать и ответить на нашу до перезаписи — вернём ответ, иначе не висим 3 минуты.
                    if (Answered(request.Id, replyPath) is { } earlyReply)
                        return new EngineAsked(true, earlyReply);

                    return new EngineAsked(false, null);
                }

                if (takeSw.Elapsed >= take)
                {
                    Withdraw(request.Id, requestPath);
                    return new EngineAsked(false, null);
                }

                await Task.Delay(step, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            Withdraw(request.Id, requestPath);
            throw;
        }

        taken?.Invoke();

        var answerSw = Stopwatch.StartNew();
        while (answerSw.Elapsed < answer)
        {
            if (Answered(request.Id, replyPath) is { } reply)
                return new EngineAsked(true, reply);

            await Task.Delay(step, cancellationToken).ConfigureAwait(false);
        }

        return new EngineAsked(true, Answered(request.Id, replyPath));
    }

    /// <summary>
    /// Ждёт, пока движки поднимутся (<see cref="EngineHealth.Running"/>) либо пока надзор уйдёт.
    /// </summary>
    /// <param name="up"><c>true</c> — ждать поднятых движков, <c>false</c> — остановленных.</param>
    public static async Task<bool> WaitAsync(bool up, TimeSpan limit, CancellationToken cancellationToken, string? statePath = null)
    {
        var step = TimeSpan.FromMilliseconds(500);
        var sw = Stopwatch.StartNew();

        while (true)
        {
            var state = SupervisorState.Load(statePath ?? SupervisorState.DefaultPath);
            bool there = up ? EngineHealth.Running(state) : state is null || !state.IsSupervisorAlive();

            if (there)
                return true;

            if (sw.Elapsed >= limit)
                return false;

            await Task.Delay(step, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Имя просившего для журнала: одна строка, без управляющих знаков, не длиннее <see cref="FromLimit"/>.
    /// </summary>
    /// <remarks>Файл просьбы пишет кто угодно — в журнал окна идёт только безобидное.</remarks>
    private static string Plain(string? from)
    {
        var plain = new string((from ?? string.Empty).Where(c => !char.IsControl(c)).Take(FromLimit).ToArray()).Trim();

        return plain.Length == 0 ? "без имени" : plain;
    }

    /// <summary>Запись через временный файл: читающий не должен застать половину.</summary>
    private static void Write(string path, string json)
    {
        Core.AtomicFile.WriteAllText(path, json);
    }
}

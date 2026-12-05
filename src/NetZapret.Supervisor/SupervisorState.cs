using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetZapret.Supervisor;

/// <summary>
/// Снимок состояния для команды <c>status</c>.
/// </summary>
/// <remarks>
/// Пишется на диск, потому что <c>start</c>, <c>status</c> и <c>stop</c> —
/// три отдельных запуска программы. Другого способа рассказать одному
/// процессу о состоянии другого без службы Windows или именованного канала нет,
/// а файл проще и переживает перезагрузку.
/// </remarks>
public sealed record SupervisorState
{
    public required int SupervisorProcessId { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public required IReadOnlyList<ServiceState> Services { get; init; }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string DefaultPath => Path.Combine("runtime", "supervisor.state.json");

    public void Save(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var json = JsonSerializer.Serialize(this with { UpdatedAt = DateTimeOffset.Now }, Options);

        // Запись через уникальный временный файл: status может читать состояние
        // ровно в момент обновления и получить обрезанный JSON.
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        var moved = false;

        try
        {
            File.WriteAllText(temporary, json, new UTF8Encoding(false));

            // Замена занятого файла — не редкость, а обычное дело: окно читает
            // состояние каждые пару секунд, и чтение держит файл без права
            // на удаление. Windows отвечает на это «Access denied» — не IOException,
            // а UnauthorizedAccessException. 19.09 он и уронил супервизор, а с ним
            // движки. Чтение длится миллисекунды, так что короткий повтор
            // закрывает почти всё; не вышло — решает вызывающий.
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temporary, path, overwrite: true);
                    moved = true;
                    return;
                }
                catch (Exception ex) when (IsBusy(ex) && attempt < 5)
                {
                    Thread.Sleep(20 * attempt);
                }
            }
        }
        finally
        {
            if (!moved)
            {
                try { File.Delete(temporary); }
                catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// Занят ли файл кем-то другим: так Windows отвечает и тем, и другим.
    /// </summary>
    public static bool IsBusy(Exception ex) => ex is IOException or UnauthorizedAccessException;

    public static SupervisorState? Load(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            // Читающий держит файл, и замена в этот миг получает «Access denied».
            // Разрешение FileShare.Delete тут не спасает — замерено 23.09:
            // File.Move с перезаписью открытого файла отказывает и с ним.
            // Поэтому столкновение переживает пишущий, см. Save.
            return JsonSerializer.Deserialize<SupervisorState>(File.ReadAllText(path), Options);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static void Clear(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (IsBusy(ex))
        {
            // Файл состояния — вспомогательный; невозможность удалить не критична.
        }
    }

    /// <summary>
    /// Отвечает ли на DNS Windows наш движок — туннель либо движок только ради DNS.
    /// </summary>
    /// <remarks>
    /// Вопрос «поднят ли туннель» на это не отвечает с 03.10: при одном десинке
    /// sing-box может работать без выхода, ради DNS (<see cref="Proxy.DnsEngine"/>).
    /// </remarks>
    public bool EngineAnswersDns() =>
        IsSupervisorAlive()
        && Services.Any(s => s.Name is "sing-box" or Proxy.DnsEngine.ServiceName);

    /// <summary>Жив ли процесс супервизора, записавший это состояние.</summary>
    public bool IsSupervisorAlive()
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(SupervisorProcessId);
            if (process.HasExited)
                return false;

            // Если процесс с этим PID стартовал заметно позже последнего снимка состояния,
            // ОС уже переиспользовала номер PID после смерти супервизора или перезагрузки.
            var reference = UpdatedAt != default ? UpdatedAt : StartedAt;
            if (reference != default && process.StartTime.ToUniversalTime() > reference.UtcDateTime.AddSeconds(5))
                return false;

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}

public sealed record ServiceState
{
    public required string Name { get; init; }

    public required ServiceHealth Health { get; init; }

    public int? ProcessId { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public int RestartCount { get; init; }

    public string? LastError { get; init; }

    /// <summary>Короткий стабильный код последней ошибки (<see cref="EngineErrors"/>), например <c>NZ-WD-433</c>.</summary>
    public string? LastErrorCode { get; init; }

    /// <summary>Код выхода процесса при последнем падении на старте; <c>null</c>, если процесс не падал.</summary>
    public int? LastExitCode { get; init; }

    /// <summary>Что стоит знать о работающей службе (SupervisedService.Remark); <c>null</c> — нечего.</summary>
    public string? Remark { get; init; }

    /// <summary>Что с резолвером движка (SupervisedService.DnsNotice); <c>null</c> — отвечает.</summary>
    public string? DnsNotice { get; init; }

    /// <summary>Имена не разрешаются вовсе (SupervisedService.DnsDown).</summary>
    public bool DnsDown { get; init; }

    /// <summary>
    /// Десинк не перехватывает порты пробы рецептов (SupervisedService.KeepsProbesOut):
    /// подбор маршрута может поднять рядом пробный winws2.
    /// </summary>
    public bool KeepsProbesOut { get; init; }

    /// <summary>С какого момента держится нынешнее <see cref="Health"/>; <c>null</c> — неизвестно.</summary>
    public DateTimeOffset? HealthSince { get; init; }
}

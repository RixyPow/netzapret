using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetZapret.Core.Ipc;

/// <summary>Имена команд IPC-протокола демона <c>netzapretd</c>.</summary>
public static class DaemonMethods
{
    public const string Ping = "ping";
    public const string Status = "status";
    public const string Start = "start";
    public const string Stop = "stop";
    public const string Restart = "restart";
    public const string Shutdown = "shutdown";
}

/// <summary>Запрос клиента к демону в формате одной JSON-строки (NDJSON).</summary>
public sealed record DaemonRequest(string Id, string Method, JsonElement? Params = null);

/// <summary>Ответ демона клиенту в формате одной JSON-строки (NDJSON).</summary>
public sealed record DaemonResponse(string Id, bool Ok, JsonElement? Result = null, string? Error = null);

/// <summary>Результат команды <see cref="DaemonMethods.Ping"/>: версия, процесс, платформа и версия протокола.</summary>
public sealed record DaemonPingResult(string Version, int ProcessId, string Platform, string ProtocolVersion);

/// <summary>Результат команды <see cref="DaemonMethods.Status"/>: состояние супервизора, режима и служб.</summary>
public sealed record DaemonStatusResult(
    bool Running,
    int? SupervisorPid,
    string Mode,
    string? PresetName,
    IReadOnlyList<DaemonServiceStatus> Services);

/// <summary>Краткий снимок состояния одной службы под присмотром супервизора.</summary>
public sealed record DaemonServiceStatus(
    string Name,
    string Health,
    int? ProcessId,
    string? Remark,
    string? LastError);

/// <summary>Результат управляющей команды (<c>start</c>, <c>stop</c>, <c>restart</c>, <c>shutdown</c>).</summary>
public sealed record DaemonActionResult(bool Ok, string Message);

/// <summary>Параметры команд управления движками (<c>start</c>, <c>stop</c>, <c>restart</c>).</summary>
public sealed record DaemonEngineParams(string? Who = null, bool? UnloadDriver = null);

/// <summary>
/// Общие параметры и кодирование NDJSON-протокола (UTF-8, разделитель <c>'\n'</c>) поверх Unix Domain Socket.
/// </summary>
public static class DaemonProtocol
{
    /// <summary>Текущая версия IPC-протокола для сверки совместимости клиента и демона.</summary>
    public const string ProtocolVersion = "1";

    /// <summary>
    /// Максимальный размер одного сообщения в байтах (256 КиБ).
    /// Ограничивает память на соединение, чтобы неисправный или враждебный клиент не вызвал OOM.
    /// </summary>
    public const int MaxMessageBytes = 256 * 1024;

    /// <summary>Переменная среды для явного переопределения пути Unix-сокета демона.</summary>
    public const string SocketEnvVar = "NETZAPRET_SOCKET";

    /// <summary>
    /// Путь к Unix-сокету по умолчанию: сначала переменная <c>NETZAPRET_SOCKET</c>,
    /// затем динамический путь <c>netzapretd.sock</c> в <see cref="AppPaths.RuntimeDirectory"/>.
    /// </summary>
    public static string DefaultSocketPath
    {
        get
        {
            var fromEnv = Environment.GetEnvironmentVariable(SocketEnvVar);
            return !string.IsNullOrWhiteSpace(fromEnv)
                ? fromEnv.Trim()
                : AppPaths.RuntimePath("netzapretd.sock");
        }
    }

    /// <summary>
    /// Единые настройки JSON для клиента и сервера: <c>camelCase</c>, пропуск <c>null</c>
    /// и строго однострочный вывод без экранирования кириллицы.
    /// </summary>
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>Строгий декодер UTF-8 без BOM: битые последовательности байт отвергаются явно.</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Формирует успешный ответ с сериализованным телом <paramref name="result"/>.</summary>
    public static DaemonResponse Success<T>(string id, T result) =>
        new(id, true, JsonSerializer.SerializeToElement(result, JsonOptions), null);

    /// <summary>Формирует ответ об ошибке без полезной нагрузки.</summary>
    public static DaemonResponse Failure(string id, string error) =>
        new(id, false, null, error);

    /// <summary>Сериализует объект параметров в <see cref="JsonElement"/> едиными настройками протокола.</summary>
    public static JsonElement ToParams<T>(T value) =>
        JsonSerializer.SerializeToElement(value, JsonOptions);

    /// <summary>Кодирует сообщение в UTF-8 без BOM с завершающим символом перевода строки <c>'\n'</c>.</summary>
    public static byte[] SerializeLine<T>(T value)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        var line = new byte[json.Length + 1];
        Buffer.BlockCopy(json, 0, line, 0, json.Length);
        line[json.Length] = (byte)'\n';
        return line;
    }

    internal enum LineReadStatus
    {
        Ok,
        EndOfStream,
        TooLarge,
    }

    internal readonly record struct LineReadResult(LineReadStatus Status, string? Line);

    /// <summary>
    /// Читает одну строку UTF-8 до <c>'\n'</c> или конца потока с жёстким потолком <paramref name="maxBytes"/>.
    /// Прекращает чтение сразу при превышении лимита, не вычитывая остаток потока в память.
    /// </summary>
    internal static async Task<LineReadResult> ReadUtf8LineAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[Math.Min(4096, Math.Max(256, maxBytes))];
        using var payload = new MemoryStream();
        int totalRead = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (totalRead == 0)
                    return new LineReadResult(LineReadStatus.EndOfStream, null);

                return new LineReadResult(LineReadStatus.Ok, DecodeLine(payload));
            }

            int newlineIndex = Array.IndexOf(buffer, (byte)'\n', 0, read);
            int chunkLength = newlineIndex >= 0 ? newlineIndex : read;

            if (totalRead + chunkLength > maxBytes)
                return new LineReadResult(LineReadStatus.TooLarge, null);

            if (chunkLength > 0)
            {
                payload.Write(buffer, 0, chunkLength);
                totalRead += chunkLength;
            }

            if (newlineIndex >= 0)
                return new LineReadResult(LineReadStatus.Ok, DecodeLine(payload));
        }
    }

    private static string DecodeLine(MemoryStream payload)
    {
        byte[] bytes;
        int offset;
        int count;

        if (payload.TryGetBuffer(out var segment) && segment.Array is { } backing)
        {
            bytes = backing;
            offset = segment.Offset;
            count = segment.Count;
        }
        else
        {
            bytes = payload.ToArray();
            offset = 0;
            count = bytes.Length;
        }

        // Принимаем CRLF наравне с LF, чтобы клиенты на Windows не ломались о '\r'.
        if (count > 0 && bytes[offset + count - 1] == (byte)'\r')
            count--;

        // Срезаем UTF-8 BOM, если сторонний клиент случайно приписал его в начало строки.
        if (count >= 3 && bytes[offset] == 0xEF && bytes[offset + 1] == 0xBB && bytes[offset + 2] == 0xBF)
        {
            offset += 3;
            count -= 3;
        }

        return count == 0 ? string.Empty : StrictUtf8.GetString(bytes, offset, count);
    }
}

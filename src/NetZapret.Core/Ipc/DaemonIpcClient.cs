using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;

namespace NetZapret.Core.Ipc;

/// <summary>Ошибка, возвращённая демоном по IPC в ответ на запрос.</summary>
public sealed class DaemonIpcException(string message) : InvalidOperationException(message);

/// <summary>
/// Клиент IPC-протокола демона <c>netzapretd</c> поверх Unix Domain Socket.
/// Каждая команда отправляется отдельным коротким подключением, чтобы не держать
/// полузакрытые сокеты между перезапусками демона.
/// </summary>
public sealed class DaemonIpcClient
{
    /// <summary>Таймаут быстрых запросов (<c>ping</c>, <c>status</c>, <c>shutdown</c>) по умолчанию.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Таймаут управляющих команд (<c>start</c>, <c>stop</c>, <c>restart</c>) по умолчанию:
    /// сборка конфига, мягкая остановка sing-box и ожидание регистрации супервизора занимают десятки секунд.
    /// </summary>
    public static readonly TimeSpan DefaultEngineActionTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(500);

    private long _requestCounter;

    /// <summary>Абсолютный путь к Unix-сокету демона.</summary>
    public string SocketPath { get; }

    public DaemonIpcClient(string? socketPath = null)
    {
        var resolved = string.IsNullOrWhiteSpace(socketPath)
            ? DaemonProtocol.DefaultSocketPath
            : socketPath;
        SocketPath = Path.GetFullPath(resolved);
    }

    /// <summary>Отправляет произвольный запрос по Unix Domain Socket и возвращает разобранный ответ.</summary>
    public async Task<DaemonResponse> SendAsync(
        DaemonRequest request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var effectiveTimeout = timeout ?? DefaultTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (effectiveTimeout > TimeSpan.Zero && effectiveTimeout != Timeout.InfiniteTimeSpan)
            timeoutCts.CancelAfter(effectiveTimeout);

        var ct = timeoutCts.Token;

        var payload = DaemonProtocol.SerializeLine(request);
        if (payload.Length - 1 > DaemonProtocol.MaxMessageBytes)
            throw new InvalidOperationException($"Размер запроса превышает лимит протокола ({DaemonProtocol.MaxMessageBytes} байт).");

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), ct).ConfigureAwait(false);

        using var stream = new NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        var lineResult = await DaemonProtocol.ReadUtf8LineAsync(
            stream,
            DaemonProtocol.MaxMessageBytes,
            ct).ConfigureAwait(false);

        if (lineResult.Status == DaemonProtocol.LineReadStatus.TooLarge)
            throw new InvalidDataException("Ответ демона превышает допустимый размер сообщения.");

        if (lineResult.Status == DaemonProtocol.LineReadStatus.EndOfStream || string.IsNullOrWhiteSpace(lineResult.Line))
            throw new EndOfStreamException("Демон закрыл соединение, не прислав ответ.");

        return JsonSerializer.Deserialize<DaemonResponse>(lineResult.Line, DaemonProtocol.JsonOptions)
            ?? throw new InvalidDataException("Демон вернул пустой JSON вместо ответа.");
    }

    /// <summary>Проверяет доступность демона и возвращает версию, PID, платформу и версию протокола.</summary>
    public async Task<DaemonPingResult> PingAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new DaemonRequest(NextId(), DaemonMethods.Ping),
            timeout,
            cancellationToken).ConfigureAwait(false);

        return UnwrapResult<DaemonPingResult>(response);
    }

    /// <summary>Запрашивает текущее состояние супервизора, режима, пресета и служб.</summary>
    public async Task<DaemonStatusResult> GetStatusAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new DaemonRequest(NextId(), DaemonMethods.Status),
            timeout,
            cancellationToken).ConfigureAwait(false);

        return UnwrapResult<DaemonStatusResult>(response);
    }

    /// <summary>Запрашивает запуск движков с указанием инициатора <paramref name="who"/> для журнала.</summary>
    public async Task<DaemonActionResult> StartAsync(
        string who,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(who);

        var response = await SendAsync(
            new DaemonRequest(NextId(), DaemonMethods.Start, DaemonProtocol.ToParams(new DaemonEngineParams(who))),
            timeout ?? DefaultEngineActionTimeout,
            cancellationToken).ConfigureAwait(false);

        return UnwrapActionResult(response);
    }

    /// <summary>Запрашивает остановку движков с указанием инициатора <paramref name="who"/> для журнала.</summary>
    public async Task<DaemonActionResult> StopAsync(
        string who,
        bool unloadDriver = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(who);

        var response = await SendAsync(
            new DaemonRequest(
                NextId(),
                DaemonMethods.Stop,
                DaemonProtocol.ToParams(new DaemonEngineParams(who, unloadDriver))),
            timeout ?? DefaultEngineActionTimeout,
            cancellationToken).ConfigureAwait(false);

        return UnwrapActionResult(response);
    }

    /// <summary>Запрашивает перезапуск движков с указанием инициатора <paramref name="who"/> для журнала.</summary>
    public async Task<DaemonActionResult> RestartAsync(
        string who,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(who);

        var response = await SendAsync(
            new DaemonRequest(NextId(), DaemonMethods.Restart, DaemonProtocol.ToParams(new DaemonEngineParams(who))),
            timeout ?? DefaultEngineActionTimeout,
            cancellationToken).ConfigureAwait(false);

        return UnwrapActionResult(response);
    }

    /// <summary>Запрашивает мягкое завершение самого процесса демона.</summary>
    public async Task<DaemonActionResult> ShutdownAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new DaemonRequest(NextId(), DaemonMethods.Shutdown),
            timeout,
            cancellationToken).ConfigureAwait(false);

        return UnwrapActionResult(response);
    }

    /// <summary>
    /// Быстрая проверка, слушает ли живой демон по указанному пути сокета.
    /// Устаревший файл сокета или недоступный путь возвращают <c>false</c>.
    /// </summary>
    public static async Task<bool> IsListeningAsync(string socketPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(socketPath) || !Path.Exists(socketPath) || Directory.Exists(socketPath))
            return false;

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCts.CancelAfter(ProbeTimeout);

        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.GetFullPath(socketPath)), probeCts.Token)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private string NextId() =>
        Interlocked.Increment(ref _requestCounter).ToString(CultureInfo.InvariantCulture);

    private static T UnwrapResult<T>(DaemonResponse response)
    {
        if (!response.Ok)
            throw new DaemonIpcException(response.Error ?? "Демон вернул ошибку без описания.");

        if (response.Result is not { } element)
            throw new InvalidDataException("Демон вернул успешный ответ без поля result.");

        return element.Deserialize<T>(DaemonProtocol.JsonOptions)
            ?? throw new InvalidDataException($"Не удалось разобрать ответ демона как {typeof(T).Name}.");
    }

    private static DaemonActionResult UnwrapActionResult(DaemonResponse response)
    {
        if (response.Result is { ValueKind: JsonValueKind.Object } element)
        {
            var parsed = element.Deserialize<DaemonActionResult>(DaemonProtocol.JsonOptions);
            if (parsed is not null)
                return parsed;
        }

        var message = response.Error ?? (response.Ok ? "Готово." : "Неизвестная ошибка демона.");
        return new DaemonActionResult(response.Ok, message);
    }
}

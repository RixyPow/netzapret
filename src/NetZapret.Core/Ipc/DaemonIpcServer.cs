using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace NetZapret.Core.Ipc;

/// <summary>
/// Кроссплатформенный IPC-сервер демона поверх Unix Domain Socket (<see cref="UnixDomainSocketEndPoint"/>).
/// Работает одинаково на Linux и на Windows 10/11 без привязки к Win32 Named Pipes.
/// </summary>
public sealed class DaemonIpcServer : IAsyncDisposable
{
    /// <summary>Ограничение одновременных клиентов по умолчанию, чтобы всплеск подключений не исчерпал пул потоков.</summary>
    public const int DefaultMaxConcurrentClients = 32;

    /// <summary>Предельное время ожидания строки запроса, чтобы молчащий клиент не держал слот бесконечно.</summary>
    public static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Таймаут записи готового ответа клиенту перед закрытием сокета.</summary>
    public static readonly TimeSpan DefaultWriteTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<DaemonRequest, CancellationToken, Task<DaemonResponse>> _handler;
    private readonly SemaphoreSlim _concurrency;
    private readonly TimeSpan _readTimeout;
    private readonly Action<string>? _onLog;
    private readonly object _clientsGate = new();
    private readonly Dictionary<long, Task> _activeClients = new();

    private Socket? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private long _nextClientId;
    private bool _bound;
    private int _started;
    private int _disposed;

    /// <summary>Абсолютный путь к файлу Unix-сокета, на котором слушает сервер.</summary>
    public string SocketPath { get; }

    /// <summary>Слушает ли сервер входящие подключения прямо сейчас.</summary>
    public bool IsListening => Volatile.Read(ref _started) != 0 && Volatile.Read(ref _disposed) == 0 && _bound;

    public DaemonIpcServer(
        string socketPath,
        Func<DaemonRequest, CancellationToken, Task<DaemonResponse>> handler,
        int maxConcurrentClients = DefaultMaxConcurrentClients,
        TimeSpan? readTimeout = null,
        Action<string>? onLog = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentClients, 1);

        var timeout = readTimeout ?? DefaultReadTimeout;
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(readTimeout), "Таймаут чтения должен быть положительным.");

        SocketPath = Path.GetFullPath(socketPath);
        _handler = handler;
        _concurrency = new SemaphoreSlim(maxConcurrentClients, maxConcurrentClients);
        _readTimeout = timeout;
        _onLog = onLog;
    }

    /// <summary>
    /// Подготавливает путь сокета, привязывает слушатель и запускает фоновый цикл приёма подключений.
    /// После возврата метода сокет уже принимает соединения.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            throw new InvalidOperationException("IPC-сервер уже запущен.");

        Socket? listener = null;
        try
        {
            await PrepareSocketPathAsync(cancellationToken).ConfigureAwait(false);

            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            // Права файла сокета на Linux намеренно не перебиваются жёстким chmod:
            // системная служба управляет ими через UMask и группу юнита systemd.
            listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
            _bound = true;
            listener.Listen(backlog: 64);

            var cts = new CancellationTokenSource();
            _listener = listener;
            _cts = cts;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, cts.Token), CancellationToken.None);
        }
        catch
        {
            SafeDispose(listener);
            if (_bound)
            {
                TryDeleteSocketFile();
                _bound = false;
            }

            Interlocked.Exchange(ref _started, 0);
            throw;
        }
    }

    private async Task PrepareSocketPathAsync(CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(SocketPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // Path.Exists корректно распознаёт и Unix-сокет на Linux, и AF_UNIX reparse point на Windows.
        if (!Path.Exists(SocketPath))
            return;

        if (Directory.Exists(SocketPath))
            throw new IOException($"По пути сокета расположен каталог: {SocketPath}");

        // Перед удалением убеждаемся, что сокет не держит другой живой экземпляр демона:
        // удалять файл работающего процесса нельзя, а устаревший после аварийного выхода мешает Bind.
        if (await DaemonIpcClient.IsListeningAsync(SocketPath, cancellationToken).ConfigureAwait(false))
            throw new IOException($"Сокет уже занят работающим демоном: {SocketPath}");

        try
        {
            File.Delete(SocketPath);
        }
        catch (FileNotFoundException)
        {
        }
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex) when (ct.IsCancellationRequested
                || ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"ошибка приёма подключения IPC: {ex.GetBaseException().Message}");
                try { await Task.Delay(50, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            try
            {
                await _concurrency.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                SafeDispose(client);
                break;
            }
            catch (ObjectDisposedException)
            {
                SafeDispose(client);
                break;
            }

            long clientId = Interlocked.Increment(ref _nextClientId);
            lock (_clientsGate)
            {
                _activeClients[clientId] = Task.Run(
                    () => HandleClientWrapperAsync(clientId, client, ct),
                    CancellationToken.None);
            }
        }
    }

    private async Task HandleClientWrapperAsync(long clientId, Socket client, CancellationToken serverCt)
    {
        try
        {
            await HandleClientAsync(client, serverCt).ConfigureAwait(false);
        }
        finally
        {
            lock (_clientsGate)
            {
                _activeClients.Remove(clientId);
            }

            try { _concurrency.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken serverCt)
    {
        try
        {
            using (client)
            using (var stream = new NetworkStream(client, ownsSocket: false))
            {
                DaemonResponse? response = null;
                bool shouldRespond = true;

                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt))
                {
                    readCts.CancelAfter(_readTimeout);
                    try
                    {
                        var lineResult = await DaemonProtocol.ReadUtf8LineAsync(
                            stream,
                            DaemonProtocol.MaxMessageBytes,
                            readCts.Token).ConfigureAwait(false);

                        switch (lineResult.Status)
                        {
                            case DaemonProtocol.LineReadStatus.EndOfStream:
                                // Клиент подключился и сразу закрыл сокет (например, проверка IsListeningAsync).
                                shouldRespond = false;
                                break;

                            case DaemonProtocol.LineReadStatus.TooLarge:
                                response = DaemonProtocol.Failure(string.Empty, "request too large");
                                break;

                            case DaemonProtocol.LineReadStatus.Ok:
                                response = await DispatchLineAsync(lineResult.Line ?? string.Empty, serverCt)
                                    .ConfigureAwait(false);
                                break;
                        }
                    }
                    catch (OperationCanceledException) when (!serverCt.IsCancellationRequested)
                    {
                        response = DaemonProtocol.Failure(string.Empty, "read timeout");
                    }
                    catch (OperationCanceledException)
                    {
                        shouldRespond = false;
                    }
                    catch (DecoderFallbackException)
                    {
                        response = DaemonProtocol.Failure(string.Empty, "invalid utf-8");
                    }
                    catch (IOException)
                    {
                        shouldRespond = false;
                    }
                    catch (SocketException)
                    {
                        shouldRespond = false;
                    }
                }

                if (shouldRespond && response is not null)
                {
                    // Запись ответа не привязана к serverCt: при команде shutdown сервер начинает
                    // остановку, но текущий клиент обязан успеть получить подтверждение.
                    using var writeCts = new CancellationTokenSource(DefaultWriteTimeout);
                    try
                    {
                        var bytes = DaemonProtocol.SerializeLine(response);
                        await stream.WriteAsync(bytes, writeCts.Token).ConfigureAwait(false);
                        await stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
                        try { client.Shutdown(SocketShutdown.Send); }
                        catch (Exception) { }
                    }
                    catch (Exception)
                    {
                        // Клиент успел закрыть соединение со своей стороны — сервер продолжает работу.
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log($"ошибка обработки клиента IPC: {ex.GetBaseException().Message}");
        }
    }

    private async Task<DaemonResponse> DispatchLineAsync(string line, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(line))
            return DaemonProtocol.Failure(string.Empty, "empty request");

        DaemonRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<DaemonRequest>(line, DaemonProtocol.JsonOptions);
        }
        catch (JsonException ex)
        {
            return DaemonProtocol.Failure(string.Empty, $"invalid json: {ex.Message}");
        }

        if (request is null)
            return DaemonProtocol.Failure(string.Empty, "invalid request");

        var id = request.Id ?? string.Empty;
        if (string.IsNullOrWhiteSpace(request.Method))
            return DaemonProtocol.Failure(id, "method is required");

        var normalized = request.Id is null ? request with { Id = id } : request;

        try
        {
            var response = await _handler(normalized, ct).ConfigureAwait(false);
            return response ?? DaemonProtocol.Failure(id, "empty response");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return DaemonProtocol.Failure(id, "server shutting down");
        }
        catch (Exception ex)
        {
            var message = ex.GetBaseException().Message;
            Log($"ошибка команды «{normalized.Method}»: {message}");
            return DaemonProtocol.Failure(id, message);
        }
    }

    /// <summary>Останавливает приём подключений, ждёт завершения цикла приёма и активных ответов, удаляет файл сокета.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_cts is { } cts)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        SafeDispose(_listener);
        _listener = null;

        if (_acceptLoop is { } acceptLoop)
        {
            try { await acceptLoop.ConfigureAwait(false); }
            catch (Exception) { }
        }

        Task[] pendingClients;
        lock (_clientsGate)
        {
            pendingClients = _activeClients.Values.ToArray();
        }

        if (pendingClients.Length > 0)
        {
            try
            {
                await Task.WhenAll(pendingClients).WaitAsync(ShutdownDrainTimeout).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        // Удаляем сокет только если именно этот экземпляр привязал его, чтобы неудачный
        // повторный запуск не стёр файл живого демона.
        if (_bound)
        {
            TryDeleteSocketFile();
            _bound = false;
        }

        _cts?.Dispose();
        _cts = null;
        _concurrency.Dispose();
    }

    private void TryDeleteSocketFile()
    {
        try
        {
            if (Path.Exists(SocketPath) && !Directory.Exists(SocketPath))
                File.Delete(SocketPath);
        }
        catch (Exception)
        {
        }
    }

    private static void SafeDispose(Socket? socket)
    {
        if (socket is null)
            return;

        try { socket.Dispose(); }
        catch (Exception) { }
    }

    private void Log(string message)
    {
        try { _onLog?.Invoke(message); }
        catch (Exception) { }
    }
}

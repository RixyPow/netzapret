using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace NetZapret.McpMod;

/// <summary>
/// Лёгкий локальный Streamable HTTP сервер MCP строго на <c>127.0.0.1:&lt;port&gt;/mcp</c>.
/// </summary>
/// <remarks>
/// Защищён Bearer-токеном (сравнение за постоянное время), проверкой заголовков <c>Host</c>
/// и <c>Origin</c> (против CSRF и DNS rebinding из браузера) и ограничением размера тела запроса.
/// </remarks>
public sealed class McpHttpServer : IDisposable
{
    private const int MaxBodyBytes = 1024 * 1024;

    private readonly McpProtocolHandler _protocol;
    private readonly Func<McpSettings> _getSettings;
    private readonly Action<string> _log;

    private readonly object _sync = new();
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _boundPort;
    private string? _lastError;

    public McpHttpServer(
        McpProtocolHandler protocol,
        Func<McpSettings> getSettings,
        Action<string> log)
    {
        _protocol = protocol;
        _getSettings = getSettings;
        _log = log;
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
                return _listener is { IsListening: true };
        }
    }

    public int BoundPort
    {
        get
        {
            lock (_sync)
                return _boundPort;
        }
    }

    public string? LastError
    {
        get
        {
            lock (_sync)
                return _lastError;
        }
    }

    public string EndpointUrl => $"http://127.0.0.1:{(BoundPort > 0 ? BoundPort : _getSettings().Port)}/mcp";

    private readonly SemaphoreSlim _concurrency = new(16, 16);

    /// <summary>Таймаут чтения тела HTTP-запроса (не распространяется на выполнение самого инструмента).</summary>
    internal TimeSpan BodyReadTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Таймаут записи HTTP-ответа (защищает слоты _concurrency от зависших клиентов).</summary>
    internal TimeSpan BodyWriteTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public bool Start(int port, out string? error)
    {
        HttpListener? prevListener;
        CancellationTokenSource? prevCts;
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");

        lock (_sync)
        {
            prevListener = _listener;
            prevCts = _cts;
            _listener = null;
            _cts = null;
            _boundPort = 0;

            CloseQuietly(prevListener, prevCts, logStop: false);

            try
            {
                listener.Start();
            }
            catch (Exception ex)
            {
                try { listener.Close(); } catch (Exception) { }
                error = $"Не удалось открыть http://127.0.0.1:{port}/: {ex.GetBaseException().Message}";
                _lastError = error;
                _log(error);
                return false;
            }

            var cts = new CancellationTokenSource();
            _listener = listener;
            _cts = cts;
            _boundPort = port;
            _lastError = null;
            _loop = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
        }

        _log($"MCP-сервер запущен на http://127.0.0.1:{port}/mcp");
        error = null;
        return true;
    }

    public void Stop()
    {
        HttpListener? listener;
        CancellationTokenSource? cts;

        lock (_sync)
        {
            listener = _listener;
            cts = _cts;
            _listener = null;
            _cts = null;
            _boundPort = 0;
        }

        CloseQuietly(listener, cts, logStop: true);
    }

    private void CloseQuietly(HttpListener? listener, CancellationTokenSource? cts, bool logStop)
    {
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }

        if (listener is not null)
        {
            try { listener.Stop(); } catch (Exception) { }
            try { listener.Close(); } catch (Exception) { }
            if (logStop)
                _log("MCP-сервер остановлен");
        }
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log("ошибка приёма соединения MCP: " + ex.GetBaseException().Message);
                continue;
            }

            // Не передаём cancellationToken вторым аргументом Task.Run, чтобы HandleContextAsync
            // всегда закрыл/прервал ctx.Response даже при одновременной остановке сервера.
            _ = Task.Run(() => HandleContextAsync(ctx, cancellationToken));
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken cancellationToken)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        bool slotTaken = false;
        bool closed = false;

        try
        {
            res.Headers["Cache-Control"] = "no-store";
            res.Headers["X-Content-Type-Options"] = "nosniff";

            if (!_concurrency.Wait(0))
            {
                await WriteTextAsync(res, 429, "Too many concurrent requests.").ConfigureAwait(false);
                closed = true;
                return;
            }
            slotTaken = true;

            // 1. Защита от DNS rebinding: разрешён только локальный Host.
            if (!IsAllowedHost(req.UserHostName))
            {
                await WriteTextAsync(res, 403, "Forbidden host.").ConfigureAwait(false);
                closed = true;
                return;
            }

            // 2. Защита от запросов с веб-страниц (CSRF / Origin check).
            // Проверяем каждый заголовок Origin (если клиент прислал несколько).
            var origins = req.Headers.GetValues("Origin");
            if (origins is not null)
            {
                foreach (var origin in origins)
                {
                    if (!string.IsNullOrEmpty(origin) && !IsAllowedOrigin(origin))
                    {
                        await WriteTextAsync(res, 403, "Forbidden origin.").ConfigureAwait(false);
                        closed = true;
                        return;
                    }
                }
            }

            // 3. Проверка пути.
            var path = req.Url?.AbsolutePath ?? "/";
            if (!string.Equals(path, "/mcp", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(path, "/", StringComparison.OrdinalIgnoreCase))
            {
                await WriteTextAsync(res, 404, "Not found. Use POST /mcp.").ConfigureAwait(false);
                closed = true;
                return;
            }

            // 4. Авторизация по Bearer-токену за постоянное время.
            var settings = _getSettings();
            if (!IsAuthorized(req.Headers["Authorization"], settings.AuthToken))
            {
                res.Headers["WWW-Authenticate"] = "Bearer realm=\"netzapret-mcp\"";
                await WriteTextAsync(res, 401, "Unauthorized.").ConfigureAwait(false);
                closed = true;
                return;
            }

            // 5. Разбор HTTP-методов Streamable HTTP MCP.
            if (string.Equals(req.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 200;
                res.Close();
                closed = true;
                return;
            }

            if (string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                res.StatusCode = 405;
                res.Headers["Allow"] = "POST, DELETE";
                res.Close();
                closed = true;
                return;
            }

            if (req.ContentLength64 > MaxBodyBytes)
            {
                await WriteTextAsync(res, 413, "Payload too large.").ConfigureAwait(false);
                closed = true;
                return;
            }

            string? body;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                readCts.CancelAfter(BodyReadTimeout);
                // HttpListenerRequest.InputStream.ReadAsync на Windows HTTP.sys может игнорировать
                // CancellationToken при зависшем клиенте — принудительно рвём соединение по таймауту,
                // чтобы медленный клиент не удерживал слот _concurrency навсегда.
                // Регистрацию и readCts обязательно освобождаем ДО _protocol.HandleJsonAsync:
                // долгие инструменты (aba_test, capture_watch >= 30 с, сборка/отправка отчёта)
                // идут дольше BodyReadTimeout (отчёт 17.12).
                using (readCts.Token.Register(() =>
                {
                    try { res.Abort(); } catch (Exception) { }
                }))
                {
                    try
                    {
                        body = await ReadBodyLimitedAsync(req.InputStream, MaxBodyBytes, readCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (
                        readCts.IsCancellationRequested
                        && !cancellationToken.IsCancellationRequested
                        && (ex is OperationCanceledException or HttpListenerException or IOException or ObjectDisposedException))
                    {
                        closed = true;
                        return;
                    }
                }

                if (readCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    closed = true;
                    return;
                }
            }

            if (body is null)
            {
                await WriteTextAsync(res, 413, "Payload too large.").ConfigureAwait(false);
                closed = true;
                return;
            }

            var responseJson = await _protocol.HandleJsonAsync(body, cancellationToken).ConfigureAwait(false);

            if (responseJson is null)
            {
                res.StatusCode = 202;
                res.Close();
                closed = true;
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(responseJson);
            res.StatusCode = 200;
            res.ContentType = "application/json; charset=utf-8";
            res.ContentLength64 = bytes.Length;
            await WriteBytesWithTimeoutAsync(res, bytes, BodyWriteTimeout, cancellationToken).ConfigureAwait(false);
            res.Close();
            closed = true;
        }
        catch (Exception ex)
        {
            try
            {
                if (!closed)
                {
                    await WriteTextAsync(res, 500, "Internal error: " + McpProtocolHandler.ScrubSecretText(ex.GetBaseException().Message)).ConfigureAwait(false);
                    closed = true;
                }
            }
            catch (Exception)
            {
            }
        }
        finally
        {
            if (!closed)
            {
                try { res.Abort(); } catch (Exception) { }
            }

            if (slotTaken)
                _concurrency.Release();
        }
    }

    internal static bool IsAllowedHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var h = host.Trim();
        string? portPart = null;

        if (h.StartsWith('['))
        {
            int endBracket = h.IndexOf(']');
            if (endBracket <= 0)
                return false;

            var tail = h[(endBracket + 1)..];
            if (tail.Length > 0)
            {
                if (!tail.StartsWith(':') || tail.Length == 1)
                    return false;

                portPart = tail[1..];
            }

            h = h[..(endBracket + 1)];
        }
        else
        {
            int colon = h.IndexOf(':');
            if (colon >= 0)
            {
                // Больше одного двоеточия без скобок — невалидный Host.
                if (h.IndexOf(':', colon + 1) >= 0)
                    return false;

                portPart = h[(colon + 1)..];
                h = h[..colon];
            }
        }

        if (portPart is not null && (!ushort.TryParse(portPart, out var port) || port == 0))
            return false;

        return string.Equals(h, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(h, "[::1]", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAllowedOrigin(string origin)
    {
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri))
            return false;

        return uri.Scheme is "http" or "https"
            && (string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Host, "::1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Host, "[::1]", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsAuthorized(string? authHeader, string expectedToken)
    {
        if (string.IsNullOrWhiteSpace(authHeader) || string.IsNullOrWhiteSpace(expectedToken))
            return false;

        const string prefix = "Bearer ";
        if (!authHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var provided = authHeader[prefix.Length..].Trim();
        var a = Encoding.UTF8.GetBytes(provided);
        var b = Encoding.UTF8.GetBytes(expectedToken);

        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static async Task<string?> ReadBodyLimitedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
                return null;

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private async Task WriteTextAsync(HttpListenerResponse res, int statusCode, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        res.StatusCode = statusCode;
        res.ContentType = "text/plain; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await WriteBytesWithTimeoutAsync(res, bytes, BodyWriteTimeout, CancellationToken.None).ConfigureAwait(false);
        res.Close();
    }

    private static async Task WriteBytesWithTimeoutAsync(
        HttpListenerResponse res,
        byte[] bytes,
        TimeSpan timeout,
        CancellationToken outerToken)
    {
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        writeCts.CancelAfter(timeout);
        using var abortReg = writeCts.Token.Register(() =>
        {
            try { res.Abort(); } catch (Exception) { }
        });

        await res.OutputStream.WriteAsync(bytes, writeCts.Token).ConfigureAwait(false);
    }

    public void Dispose() => Stop();
}

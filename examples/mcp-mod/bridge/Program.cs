using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Лёгкий stdio-мостик для MCP-мода NetZapret.
// Не требует прав администратора и не хранит секреты в командной строке:
// читает порт и Bearer-токен из mods\mcp\data\mcp-settings.json.

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);

string settingsPath = ResolveSettingsPath(args);
// Явно отключаем системный прокси: локальный 127.0.0.1 с Bearer-токеном
// не должен уходить в корпоративный прокси или сторонний отладчик.
using var handler = new SocketsHttpHandler
{
    UseProxy = false,
    AllowAutoRedirect = false,
    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
};
using var http = new HttpClient(handler)
{
    Timeout = TimeSpan.FromMinutes(10),
    MaxResponseContentBufferSize = 16 * 1024 * 1024,
};

var writeLock = new SemaphoreSlim(1, 1);
var inFlight = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
var activeTasks = new ConcurrentDictionary<int, Task>();
int taskSeq = 0;

string? line;
while ((line = await Console.In.ReadLineAsync()) is not null)
{
    if (string.IsNullOrWhiteSpace(line))
        continue;

    if (TryHandleCancelNotification(line, inFlight))
        continue;

    var captured = line;
    string? requestKey = TryExtractRequestIdKey(captured);
    CancellationTokenSource? requestCts = null;
    if (requestKey is not null)
    {
        requestCts = new CancellationTokenSource();
        if (inFlight.TryGetValue(requestKey, out var previousCts))
        {
            try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        inFlight[requestKey] = requestCts;
    }

    int seq = Interlocked.Increment(ref taskSeq);
    var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var task = Task.Run(async () =>
    {
        try
        {
            await registered.Task.ConfigureAwait(false);
            await ForwardAsync(captured, requestKey, requestCts, settingsPath, http, writeLock, inFlight).ConfigureAwait(false);
        }
        finally
        {
            activeTasks.TryRemove(seq, out _);
        }
    });
    activeTasks[seq] = task;
    registered.TrySetResult();
}

if (!activeTasks.IsEmpty)
{
    try { await Task.WhenAll(activeTasks.Values).ConfigureAwait(false); } catch (Exception) { }
}

static async Task ForwardAsync(
    string line,
    string? requestKey,
    CancellationTokenSource? cts,
    string settingsPath,
    HttpClient http,
    SemaphoreSlim writeLock,
    ConcurrentDictionary<string, CancellationTokenSource> inFlight)
{
    try
    {
        if (!TryReadEndpoint(settingsPath, out var url, out var token, out var err))
        {
            await WriteJsonRpcErrorAsync(line, -32001, err, writeLock).ConfigureAwait(false);
            return;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(line, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await http.SendAsync(req, cts?.Token ?? CancellationToken.None).ConfigureAwait(false);

            if ((int)resp.StatusCode == 202)
                return;

            var body = await resp.Content.ReadAsStringAsync(cts?.Token ?? CancellationToken.None).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                await WriteJsonRpcErrorAsync(line, -32002, $"NetZapret MCP вернул HTTP {(int)resp.StatusCode}: {body}", writeLock).ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrWhiteSpace(body))
            {
                var singleLine = body.Replace("\r", string.Empty).Replace("\n", string.Empty);
                await WriteLineLockedAsync(singleLine, writeLock).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cts?.IsCancellationRequested == true)
        {
            // Запрос отменён клиентом через notifications/cancelled.
        }
        catch (Exception ex)
        {
            await WriteJsonRpcErrorAsync(
                line,
                -32003,
                $"Не удалось подключиться к NetZapret MCP ({url}). Убедитесь, что NetZapret запущен и MCP-сервер включён. ({ex.GetBaseException().Message})",
                writeLock).ConfigureAwait(false);
        }
    }
    finally
    {
        if (requestKey is not null && cts is not null)
            inFlight.TryRemove(KeyValuePair.Create(requestKey, cts));
        cts?.Dispose();
    }
}

static bool TryHandleCancelNotification(string line, ConcurrentDictionary<string, CancellationTokenSource> inFlight)
{
    try
    {
        using var doc = JsonDocument.Parse(line);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return false;

        if (!doc.RootElement.TryGetProperty("method", out var method) ||
            method.ValueKind != JsonValueKind.String ||
            !string.Equals(method.GetString(), "notifications/cancelled", StringComparison.Ordinal))
        {
            return false;
        }

        if (doc.RootElement.TryGetProperty("params", out var p) &&
            p.ValueKind == JsonValueKind.Object &&
            p.TryGetProperty("requestId", out var reqId))
        {
            var key = reqId.GetRawText();
            if (inFlight.TryGetValue(key, out var cts))
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        return true;
    }
    catch (JsonException)
    {
        return false;
    }
}

static string? TryExtractRequestIdKey(string line)
{
    try
    {
        using var doc = JsonDocument.Parse(line);
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("id", out var id) &&
            id.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            return id.GetRawText();
        }
    }
    catch (JsonException)
    {
    }

    return null;
}

static string ResolveSettingsPath(string[] args)
{
    for (int i = 0; i + 1 < args.Length; i++)
    {
        if (string.Equals(args[i], "--settings", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(args[i + 1]);
    }

    return Path.Combine(AppContext.BaseDirectory, "data", "mcp-settings.json");
}

static bool TryReadEndpoint(string path, out string url, out string token, out string error)
{
    url = string.Empty;
    token = string.Empty;
    error = string.Empty;

    if (!File.Exists(path))
    {
        error = $"Файл настроек MCP не найден ({path}). Откройте NetZapret → вкладка «MCP (ИИ)» и включите сервер.";
        return false;
    }

    for (int attempt = 0; ; attempt++)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            bool enabled = root.TryGetProperty("Enabled", out var en) && en.ValueKind == JsonValueKind.True;
            int port = root.TryGetProperty("Port", out var p) && p.TryGetInt32(out var pv) ? pv : 21095;
            token = root.TryGetProperty("AuthToken", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? string.Empty) : string.Empty;

            if (!enabled)
            {
                error = "MCP-сервер выключен в NetZapret. Включите его на вкладке «MCP (ИИ)».";
                return false;
            }

            if (port is < 1024 or > 65535)
            {
                error = $"Некорректный порт MCP ({port}) в настройках.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                error = "В настройках MCP отсутствует AuthToken.";
                return false;
            }

            url = $"http://127.0.0.1:{port}/mcp";
            return true;
        }
        catch (Exception ex) when (attempt < 4 && ex is IOException or UnauthorizedAccessException)
        {
            Thread.Sleep(30 * (attempt + 1));
        }
        catch (Exception ex)
        {
            error = "Не удалось прочитать настройки MCP: " + ex.GetBaseException().Message;
            return false;
        }
    }
}

static async Task WriteJsonRpcErrorAsync(string requestLine, int code, string message, SemaphoreSlim writeLock)
{
    JsonNode? parsedNode;
    try
    {
        parsedNode = JsonNode.Parse(requestLine);
    }
    catch (JsonException)
    {
        return;
    }

    if (parsedNode is JsonArray batch)
    {
        var responses = new JsonArray();
        foreach (var item in batch)
        {
            if (item is JsonObject obj && obj.ContainsKey("id"))
                responses.Add(BuildErrorObject(obj["id"]?.DeepClone(), code, message));
        }

        if (responses.Count > 0)
            await WriteLineLockedAsync(responses.ToJsonString(), writeLock).ConfigureAwait(false);
        return;
    }

    if (parsedNode is not JsonObject parsed || !parsed.ContainsKey("id"))
        return;

    var payload = BuildErrorObject(parsed["id"]?.DeepClone(), code, message);
    await WriteLineLockedAsync(payload.ToJsonString(), writeLock).ConfigureAwait(false);
}

static JsonObject BuildErrorObject(JsonNode? id, int code, string message) => new()
{
    ["jsonrpc"] = "2.0",
    ["id"] = id,
    ["error"] = new JsonObject
    {
        ["code"] = code,
        ["message"] = message,
    },
};

static async Task WriteLineLockedAsync(string text, SemaphoreSlim writeLock)
{
    await writeLock.WaitAsync().ConfigureAwait(false);
    try
    {
        await Console.Out.WriteLineAsync(text).ConfigureAwait(false);
        await Console.Out.FlushAsync().ConfigureAwait(false);
    }
    finally
    {
        writeLock.Release();
    }
}

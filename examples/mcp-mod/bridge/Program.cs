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
using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

string? line;
while ((line = await Console.In.ReadLineAsync()) is not null)
{
    if (string.IsNullOrWhiteSpace(line))
        continue;

    if (!TryReadEndpoint(settingsPath, out var url, out var token, out var err))
    {
        WriteJsonRpcError(line, -32001, err);
        continue;
    }

    try
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(line, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await http.SendAsync(req);

        if ((int)resp.StatusCode == 202)
            continue;

        var body = await resp.Content.ReadAsStringAsync();

        if (!resp.IsSuccessStatusCode)
        {
            WriteJsonRpcError(line, -32002, $"NetZapret MCP вернул HTTP {(int)resp.StatusCode}: {body}");
            continue;
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            await Console.Out.WriteLineAsync(body.Replace("\r", string.Empty).Replace("\n", string.Empty));
            await Console.Out.FlushAsync();
        }
    }
    catch (Exception ex)
    {
        WriteJsonRpcError(line, -32003, $"Не удалось подключиться к NetZapret MCP ({url}). Убедитесь, что NetZapret запущен и MCP-сервер включён. ({ex.GetBaseException().Message})");
    }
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

    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        var root = doc.RootElement;
        bool enabled = root.TryGetProperty("Enabled", out var en) && en.GetBoolean();
        int port = root.TryGetProperty("Port", out var p) && p.TryGetInt32(out var pv) ? pv : 21095;
        token = root.TryGetProperty("AuthToken", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;

        if (!enabled)
        {
            error = "MCP-сервер выключен в NetZapret. Включите его на вкладке «MCP (ИИ)».";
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
    catch (Exception ex)
    {
        error = "Не удалось прочитать настройки MCP: " + ex.GetBaseException().Message;
        return false;
    }
}

static void WriteJsonRpcError(string requestLine, int code, string message)
{
    JsonNode? id;
    try
    {
        var parsed = JsonNode.Parse(requestLine) as JsonObject;
        if (parsed is null || !parsed.ContainsKey("id"))
            return;

        id = parsed["id"]?.DeepClone();
    }
    catch (JsonException)
    {
        return;
    }

    var payload = new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    Console.Out.WriteLine(payload.ToJsonString());
    Console.Out.Flush();
}

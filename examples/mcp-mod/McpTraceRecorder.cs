using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace NetZapret.McpMod;

/// <summary>
/// Опциональный отладочный регистратор сессий MCP в формате JSONL (<c>traces\raw\*.jsonl</c>).
/// </summary>
/// <remarks>
/// <para>
/// По умолчанию выключен (<see cref="McpSettings.RecordTraces"/> = <c>false</c>).
/// При включении записывает каждую сессию (<c>initialize</c>), вызовы инструментов
/// (<c>tools/call</c>) с очищенными аргументами и усечёнными ответами, а также
/// маркеры <c>confirm</c> / <c>rollback</c>.
/// </para>
/// <para>
/// Перед записью на диск все строковые значения рекурсивно очищаются от секретов
/// (ссылки подписок, ключи VPN, токены Bearer/Basic/MCP, <c>tg://proxy</c>, чувствительные
/// параметры URL и путь профиля Windows). Сбой диска никогда не прерывает работу MCP.
/// </para>
/// </remarks>
public sealed class McpTraceRecorder
{
    public const int SchemaVersion = 1;
    public const long DefaultMaxFileBytes = 2L * 1024 * 1024;
    public const int DefaultMaxFiles = 25;
    public const int DefaultMaxPayloadChars = 8192;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions LineJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private static readonly Regex SensitiveQueryRegex = new(
        @"([?&;]\s*(?:token|access_token|auth|api_?key|key|secret|password|passwd|pass|sig)=)([^&\s""'<>]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(150));

    private static readonly Regex WindowsProfileRegex = new(
        @"[A-Za-z]:\\Users\\[^\\/\s""'<>]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(150));

    private static readonly Regex DohSecretPathRegex = new(
        @"(/dns-query/)([^/\s?""'<>]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(150));

    private static readonly HashSet<string> SensitivePropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "authToken",
        "token",
        "accessToken",
        "secret",
        "password",
        "passwd",
        "subscriptionUrl",
        "apiKey",
        "api_key",
        "authorization",
        "telegramProxySecret",
    };

    private readonly string _rawDirectory;
    private readonly Func<McpSettings> _getSettings;
    private readonly string _hostVersion;
    private readonly string _modVersion;
    private readonly Action<string>? _log;
    private readonly long _maxFileBytes;
    private readonly int _maxFiles;
    private readonly int _maxPayloadChars;
    private readonly string? _userProfileDir;

    private readonly object _sync = new();
    private string _sessionId = NewSessionId();
    private string? _currentFilePath;
    private DateTime _lastErrorLogUtc = DateTime.MinValue;

    public McpTraceRecorder(
        string dataDirectory,
        Func<McpSettings> getSettings,
        string hostVersion,
        string modVersion,
        Action<string>? log = null,
        long maxFileBytes = DefaultMaxFileBytes,
        int maxFiles = DefaultMaxFiles,
        int maxPayloadChars = DefaultMaxPayloadChars)
    {
        _rawDirectory = Path.Combine(dataDirectory, "traces", "raw");
        _getSettings = getSettings;
        _hostVersion = hostVersion;
        _modVersion = modVersion;
        _log = log;
        _maxFileBytes = Math.Max(4096, maxFileBytes);
        _maxFiles = Math.Max(1, maxFiles);
        _maxPayloadChars = Math.Max(256, maxPayloadChars);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _userProfileDir = string.IsNullOrWhiteSpace(profile) ? null : profile.TrimEnd('\\', '/');
    }

    /// <summary>Каталог сырых файлов трасс (<c>mods\mcp\data\traces\raw</c>).</summary>
    public string RawDirectory => _rawDirectory;

    /// <summary>Открывает новую сессию при вызове <c>initialize</c> и при включённой опции пишет маркер старта.</summary>
    public void StartSession(string? clientName, string? clientVersion)
    {
        var settings = _getSettings();
        string sessionId = NewSessionId();

        lock (_sync)
        {
            _sessionId = sessionId;
            _currentFilePath = null;
        }

        if (!settings.RecordTraces)
            return;

        var entry = new JsonObject
        {
            ["schema"] = SchemaVersion,
            ["ts"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["sessionId"] = sessionId,
            ["event"] = "session_start",
            ["hostVersion"] = _hostVersion,
            ["modVersion"] = _modVersion,
        };

        if (!string.IsNullOrWhiteSpace(clientName) || !string.IsNullOrWhiteSpace(clientVersion))
        {
            var client = new JsonObject();
            if (!string.IsNullOrWhiteSpace(clientName))
                client["name"] = ScrubForTrace(clientName.Trim(), settings.AuthToken);
            if (!string.IsNullOrWhiteSpace(clientVersion))
                client["version"] = ScrubForTrace(clientVersion.Trim(), settings.AuthToken);
            entry["client"] = client;
        }

        AppendEntry(entry, sessionId);
    }

    /// <summary>Записывает один вызов инструмента MCP (<c>tools/call</c>) с очищенными аргументами и ответом.</summary>
    public void RecordToolCall(
        string toolName,
        McpScope scope,
        JsonObject? args,
        string? resultJson,
        bool ok,
        long durationMs,
        string? error = null)
    {
        var settings = _getSettings();
        if (!settings.RecordTraces)
            return;

        string sessionId;
        lock (_sync)
            sessionId = _sessionId;

        bool truncated = false;
        var safeArgs = PrepareJsonPayload(args, settings.AuthToken, ref truncated);
        var safeResult = PrepareSerializedPayload(resultJson, settings.AuthToken, ref truncated);

        var entry = new JsonObject
        {
            ["schema"] = SchemaVersion,
            ["ts"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["sessionId"] = sessionId,
            ["event"] = "tool_call",
            ["tool"] = toolName,
            ["scope"] = scope.ToString(),
            ["ok"] = ok,
            ["durationMs"] = durationMs,
            ["args"] = safeArgs,
        };

        if (safeResult is not null)
            entry["result"] = safeResult;

        if (!string.IsNullOrWhiteSpace(error))
            entry["error"] = TruncateString(ScrubForTrace(error, settings.AuthToken), 1024, ref truncated);

        if (truncated)
            entry["truncated"] = true;

        AppendEntry(entry, sessionId);
    }

    /// <summary>Записывает итог сессии (<c>confirm</c> или <c>rollback</c>) из MCP или интерфейса окна.</summary>
    public void RecordOutcome(string outcome, string source, string? detail = null)
    {
        var settings = _getSettings();
        if (!settings.RecordTraces)
            return;

        string sessionId;
        lock (_sync)
            sessionId = _sessionId;

        var entry = new JsonObject
        {
            ["schema"] = SchemaVersion,
            ["ts"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["sessionId"] = sessionId,
            ["event"] = outcome,
            ["source"] = source,
        };

        if (!string.IsNullOrWhiteSpace(detail))
            entry["detail"] = ScrubForTrace(detail, settings.AuthToken);

        AppendEntry(entry, sessionId);
    }

    /// <summary>Количество файлов трасс и их суммарный размер на диске.</summary>
    public (int FileCount, long TotalBytes) GetStats()
    {
        try
        {
            if (!Directory.Exists(_rawDirectory))
                return (0, 0);

            int count = 0;
            long bytes = 0;
            foreach (var file in Directory.EnumerateFiles(_rawDirectory, "*.jsonl"))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.Exists)
                    {
                        count++;
                        bytes += info.Length;
                    }
                }
                catch (Exception)
                {
                }
            }

            return (count, bytes);
        }
        catch (Exception)
        {
            return (0, 0);
        }
    }

    /// <summary>Удаляет все записанные файлы трасс из <see cref="RawDirectory"/>.</summary>
    public int ClearAll()
    {
        int removed = 0;
        lock (_sync)
        {
            _currentFilePath = null;
            if (!Directory.Exists(_rawDirectory))
                return 0;

            foreach (var file in Directory.GetFiles(_rawDirectory, "*.jsonl"))
            {
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (Exception)
                {
                }
            }
        }

        return removed;
    }

    /// <summary>Очищает строку от секретов, токенов и пути профиля Windows.</summary>
    internal string ScrubForTrace(string? text, string? authToken = null)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var cleaned = McpProtocolHandler.ScrubSecretText(text);

        if (!string.IsNullOrWhiteSpace(authToken) && authToken.Length >= 8)
            cleaned = cleaned.Replace(authToken, "[токен скрыт]", StringComparison.Ordinal);

        if (!string.IsNullOrEmpty(_userProfileDir))
            cleaned = cleaned.Replace(_userProfileDir, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);

        cleaned = SafeRegexReplace(WindowsProfileRegex, cleaned, "%USERPROFILE%");
        cleaned = SafeRegexReplace(SensitiveQueryRegex, cleaned, "$1[скрыто]");
        cleaned = SafeRegexReplace(DohSecretPathRegex, cleaned, "$1[скрыто]");

        return cleaned;
    }

    private JsonNode? PrepareJsonPayload(JsonNode? node, string? authToken, ref bool truncated)
    {
        if (node is null)
            return new JsonObject();

        var sanitized = SanitizeNode(node, authToken, propertyName: null);
        var serialized = sanitized?.ToJsonString(LineJsonOptions) ?? "null";
        if (serialized.Length <= _maxPayloadChars)
            return sanitized;

        truncated = true;
        return BuildTruncatedEnvelope(serialized);
    }

    private JsonNode? PrepareSerializedPayload(string? jsonText, string? authToken, ref bool truncated)
    {
        if (string.IsNullOrWhiteSpace(jsonText))
            return null;

        try
        {
            var parsed = JsonNode.Parse(jsonText);
            var sanitized = SanitizeNode(parsed, authToken, propertyName: null);
            var serialized = sanitized?.ToJsonString(LineJsonOptions) ?? "null";
            if (serialized.Length <= _maxPayloadChars)
                return sanitized;

            truncated = true;
            return BuildTruncatedEnvelope(serialized);
        }
        catch (JsonException)
        {
            var cleaned = ScrubForTrace(jsonText, authToken);
            if (cleaned.Length <= _maxPayloadChars)
                return JsonValue.Create(cleaned);

            truncated = true;
            return BuildTruncatedEnvelope(cleaned);
        }
    }

    private JsonObject BuildTruncatedEnvelope(string serialized) => new()
    {
        ["_truncated"] = true,
        ["length"] = serialized.Length,
        ["preview"] = serialized[.._maxPayloadChars] + "…",
    };

    private JsonNode? SanitizeNode(JsonNode? node, string? authToken, string? propertyName)
    {
        if (node is null)
            return null;

        if (node is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var kv in obj)
            {
                var safeKey = ScrubForTrace(kv.Key, authToken);
                if (SensitivePropertyNames.Contains(kv.Key))
                {
                    copy[safeKey] = "[скрыто]";
                    continue;
                }

                if (string.Equals(kv.Key, "dohPath", StringComparison.OrdinalIgnoreCase)
                    && kv.Value?.GetValueKind() == JsonValueKind.String)
                {
                    var path = kv.Value.GetValue<string>().Trim();
                    copy[safeKey] = string.Equals(path, "/dns-query", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(path)
                        ? path
                        : "/[скрыто]";
                    continue;
                }

                copy[safeKey] = SanitizeNode(kv.Value, authToken, kv.Key);
            }
            return copy;
        }

        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr)
                copy.Add(SanitizeNode(item, authToken, propertyName));
            return copy;
        }

        if (node.GetValueKind() == JsonValueKind.String)
            return JsonValue.Create(ScrubForTrace(node.GetValue<string>(), authToken));

        return node.DeepClone();
    }

    private static string TruncateString(string text, int maxChars, ref bool truncated)
    {
        if (text.Length <= maxChars)
            return text;

        truncated = true;
        return text[..maxChars] + "…";
    }

    private void AppendEntry(JsonObject entry, string sessionId)
    {
        var line = entry.ToJsonString(LineJsonOptions) + "\n";

        lock (_sync)
        {
            try
            {
                Directory.CreateDirectory(_rawDirectory);
                var target = ResolveTargetFileLocked(sessionId, Utf8NoBom.GetByteCount(line));
                File.AppendAllText(target, line, Utf8NoBom);
                PruneOldFilesLocked();
            }
            catch (Exception ex)
            {
                // Сбой диска не должен влиять на ответы MCP; в журнал пишем не чаще раза в минуту.
                var now = DateTime.UtcNow;
                if (now - _lastErrorLogUtc > TimeSpan.FromMinutes(1))
                {
                    _lastErrorLogUtc = now;
                    _log?.Invoke("ошибка записи трассы MCP: " + ex.GetBaseException().Message);
                }
            }
        }
    }

    private string ResolveTargetFileLocked(string sessionId, int incomingBytes)
    {
        if (!string.IsNullOrEmpty(_currentFilePath) && File.Exists(_currentFilePath))
        {
            var info = new FileInfo(_currentFilePath);
            if (info.Length + incomingBytes <= _maxFileBytes)
                return _currentFilePath;
        }

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var suffix = NewShortSuffix();
        var fileName = $"session-{stamp}-{sessionId}-{suffix}.jsonl";
        _currentFilePath = Path.Combine(_rawDirectory, fileName);
        return _currentFilePath;
    }

    private void PruneOldFilesLocked()
    {
        var files = Directory.GetFiles(_rawDirectory, "*.jsonl");
        if (files.Length <= _maxFiles)
            return;

        Array.Sort(files, (a, b) =>
        {
            var cmp = File.GetLastWriteTimeUtc(a).CompareTo(File.GetLastWriteTimeUtc(b));
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a, b);
        });

        int toDelete = files.Length - _maxFiles;
        for (int i = 0; i < toDelete; i++)
        {
            if (string.Equals(files[i], _currentFilePath, StringComparison.OrdinalIgnoreCase))
                continue;

            try { File.Delete(files[i]); }
            catch (Exception) { }
        }
    }

    private static string SafeRegexReplace(Regex regex, string input, string replacement)
    {
        try
        {
            return regex.Replace(input, replacement);
        }
        catch (RegexMatchTimeoutException)
        {
            return input;
        }
    }

    private static string NewSessionId() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    private static string NewShortSuffix() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant();
}

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace NetZapret.McpMod;

/// <summary>Настройки MCP-мода, хранимые в <c>mods\mcp\data\mcp-settings.json</c>.</summary>
public sealed record McpSettings
{
    /// <summary>Порт по умолчанию на <c>127.0.0.1</c>.</summary>
    public const int DefaultPort = 21095;

    /// <summary>Включён ли локальный MCP-сервер (по умолчанию выключен до явного включения пользователем).</summary>
    public bool Enabled { get; init; }

    /// <summary>Локальный порт на 127.0.0.1.</summary>
    public int Port { get; init; } = DefaultPort;

    /// <summary>Секретный Bearer-токен для авторизации ИИ-клиентов.</summary>
    public string AuthToken { get; init; } = GenerateToken();

    /// <summary>Разрешить агенту чтение состояния, логов, маршрутов, «Наблюдения» и диагностику.</summary>
    public bool AllowReadAndDiagnostics { get; init; } = true;

    /// <summary>Разрешить агенту сетевые пробы, замер скорости и атомарные A/B/A-тесты.</summary>
    public bool AllowNetworkTestsAndAba { get; init; } = true;

    /// <summary>Разрешить агенту менять настройки, правила, программы, Game Filter и перезапускать движки.</summary>
    public bool AllowControlAndEdits { get; init; }

    /// <summary>
    /// Взводить таймер автоотката при рискованных правках (смена режима, пресета, DNS, сервера,
    /// перезапуск движков), чтобы при обрыве связи с ИИ NetZapret сам вернул прежние настройки.
    /// </summary>
    public bool AutoRollbackGuard { get; init; } = true;

    /// <summary>Через сколько секунд без подтверждения откатывать рискованные изменения.</summary>
    public int AutoRollbackSeconds { get; init; } = 90;

    /// <summary>
    /// Записывать отладочные трассы вызовов MCP в <c>mods\mcp\data\traces\raw\*.jsonl</c>
    /// (с автовырезанием секретов, усечением больших ответов и ротацией файлов).
    /// По умолчанию выключено.
    /// </summary>
    public bool RecordTraces { get; init; }

    /// <summary>Скрыта ли пользователем партнёрская карточка на вкладке «MCP (ИИ)».</summary>
    public bool HidePartnerCard { get; init; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public static string GenerateToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public static string SettingsPath(string dataDirectory) =>
        Path.Combine(dataDirectory, "mcp-settings.json");

    public static McpSettings Load(string dataDirectory)
    {
        var path = SettingsPath(dataDirectory);

        if (!File.Exists(path))
        {
            var fresh = new McpSettings();
            fresh.Save(dataDirectory);
            return fresh;
        }

        string raw;
        try
        {
            raw = ReadAllTextShared(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Файл временно занят (например, NetZapret.McpBridge.exe или антивирусом) —
            // ни в коем случае не затираем токен и настройки на диске.
            return new McpSettings { Enabled = false };
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<McpSettings>(raw, JsonOptions) ?? new McpSettings();
            bool needSave = false;

            if (string.IsNullOrWhiteSpace(parsed.AuthToken) || parsed.AuthToken.Length < 16)
            {
                parsed = parsed with { AuthToken = GenerateToken() };
                needSave = true;
            }

            if (parsed.Port is < 1024 or > 65535)
            {
                parsed = parsed with { Port = DefaultPort };
                needSave = true;
            }

            if (parsed.AutoRollbackSeconds is < 15 or > 600)
            {
                parsed = parsed with { AutoRollbackSeconds = 90 };
                needSave = true;
            }

            if (needSave)
                parsed.Save(dataDirectory);

            return parsed;
        }
        catch (JsonException)
        {
            TryBackupCorruptFile(path);
            var fresh = new McpSettings();
            fresh.Save(dataDirectory);
            return fresh;
        }
    }

    public void Save(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = SettingsPath(dataDirectory);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions), new UTF8Encoding(false));
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    break;
                }
                catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(30 * (attempt + 1));
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception)
            {
            }
        }
    }

    private static string ReadAllTextShared(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (attempt < 4 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(30 * (attempt + 1));
            }
        }
    }

    private static void TryBackupCorruptFile(string path)
    {
        try
        {
            File.Copy(path, path + ".bak", overwrite: true);
        }
        catch (Exception)
        {
        }
    }
}

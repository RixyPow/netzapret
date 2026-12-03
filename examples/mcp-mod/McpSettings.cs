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

        try
        {
            var raw = File.ReadAllText(path, Encoding.UTF8);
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
        catch (Exception)
        {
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
            File.Move(temp, path, overwrite: true);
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
}

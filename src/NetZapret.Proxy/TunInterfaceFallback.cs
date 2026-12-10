using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NetZapret.Proxy;

/// <summary>
/// Запасное имя адаптера Wintun при залипании <c>netzapret0</c> на перезапуске.
/// </summary>
/// <remarks>
/// <para>
/// По четырём отчётам 10.12 (NZ-2C6516, NZ-105F4C, NZ-463EED, NZ-907D76) sing-box 1.14.6
/// после штатной работы и перезапуска с тем же <c>interface_name: netzapret0</c> ровно на
/// 15-й секунде падает с <c>configure tun interface: The system cannot find the file specified</c>
/// (либо <c>already exists</c> / <c>Element not found</c>), когда Windows PnP не успел убрать
/// прежний экземпляр Wintun.
/// </para>
/// <para>
/// Один раз за запуск надзор подменяет <c>interface_name</c> в рабочем <c>singbox.json</c>
/// на <see cref="FallbackName"/> и повторяет старт. Если имя уже запасное — возвращает
/// <c>null</c>, чтобы не зацикливать перезапуск при реальной блокировке драйвера.
/// </para>
/// </remarks>
public static class TunInterfaceFallback
{
    public const string DefaultName = "netzapret0";
    public const string FallbackName = "netzapret1";

    private static readonly JsonSerializerOptions Written = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Принадлежит ли имя адаптера нашему движку (основное или запасное при <see cref="DefaultName"/>).
    /// </summary>
    public static bool IsOwnName(string? name, string primary = DefaultName)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        if (string.Equals(name, primary, StringComparison.OrdinalIgnoreCase))
            return true;

        return string.Equals(primary, DefaultName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(name, FallbackName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Имя TUN-интерфейса из конфига sing-box; <c>null</c>, если входа tun нет.</summary>
    public static string? CurrentInterfaceName(string config)
    {
        if (string.IsNullOrWhiteSpace(config))
            return null;

        try
        {
            if (JsonNode.Parse(config) is not JsonObject root
                || root["inbounds"] is not JsonArray inbounds)
            {
                return null;
            }

            foreach (var item in inbounds.OfType<JsonObject>())
            {
                if (!string.Equals((string?)item["type"], "tun", StringComparison.OrdinalIgnoreCase))
                    continue;

                var name = (string?)item["interface_name"];
                return string.IsNullOrWhiteSpace(name) ? null : name;
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Указывает ли строка отказа sing-box на залипание адаптера TUN (Wintun).</summary>
    public static bool IsTunConfigureError(string? fatal)
    {
        if (string.IsNullOrWhiteSpace(fatal)
            || !fatal.Contains("configure tun interface", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return fatal.Contains("The system cannot find the file specified", StringComparison.OrdinalIgnoreCase)
            || fatal.Contains("Cannot create a file when that file already exists", StringComparison.OrdinalIgnoreCase)
            || fatal.Contains("Element not found", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Меняет <c>interface_name</c> у входа <c>tun</c> на <paramref name="fallbackName"/>.
    /// </summary>
    /// <returns>
    /// Новый текст конфига, прежнее и новое имя; <c>null</c>, если ошибка не про TUN,
    /// конфиг не разбирается или имя уже заменено на запасное.
    /// </returns>
    public static (string Config, string Previous, string Current)? SwitchToFallback(
        string config,
        string? fatal,
        string fallbackName = FallbackName)
    {
        if (!IsTunConfigureError(fatal) || string.IsNullOrWhiteSpace(config) || string.IsNullOrWhiteSpace(fallbackName))
            return null;

        JsonObject root;

        try
        {
            root = JsonNode.Parse(config) as JsonObject ?? throw new JsonException();
        }
        catch (JsonException)
        {
            return null;
        }

        if (root["inbounds"] is not JsonArray inbounds)
            return null;

        foreach (var item in inbounds.OfType<JsonObject>())
        {
            if (!string.Equals((string?)item["type"], "tun", StringComparison.OrdinalIgnoreCase))
                continue;

            var current = (string?)item["interface_name"];
            if (string.Equals(current, fallbackName, StringComparison.OrdinalIgnoreCase))
                return null;

            var previous = string.IsNullOrWhiteSpace(current) ? DefaultName : current;
            item["interface_name"] = fallbackName;
            return (root.ToJsonString(Written), previous, fallbackName);
        }

        return null;
    }
}

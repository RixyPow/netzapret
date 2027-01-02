using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NetZapret.Proxy;

/// <summary>
/// Запасные имена адаптера Wintun при залипании <c>netzapret0</c> или прежнего имени на перезапуске.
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
/// По отчёту NZ-7685D9 (02.01.2027) <c>netzapret0</c> уже был залипшим, движок проработал
/// полтора часа на <c>netzapret1</c> и резко завершился — при перезапуске <c>netzapret1</c>
/// ещё освобождался Windows PnP, а переключения дальше не было. Теперь запасные имена идут
/// по ограниченной цепочке <c>netzapret0 → netzapret1 → netzapret2 → netzapret3</c>
/// (и не больше одного шага за одну попытку старта в <c>SingBoxService</c>), а на
/// <c>netzapret3</c> возвращается <c>null</c>, чтобы не зацикливать перезапуск при реальной
/// блокировке драйвера.
/// </para>
/// </remarks>
public static class TunInterfaceFallback
{
    public const string DefaultName = "netzapret0";
    public const string FallbackName = "netzapret1";

    /// <summary>Ограниченная цепочка собственных имён адаптера TUN: основное и три запасных.</summary>
    public static readonly IReadOnlyList<string> Names =
    [
        DefaultName,
        FallbackName,
        "netzapret2",
        "netzapret3",
    ];

    private static readonly JsonSerializerOptions Written = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Принадлежит ли имя адаптера нашему движку (основное или любое запасное из <see cref="Names"/>).
    /// </summary>
    public static bool IsOwnName(string? name, string primary = DefaultName)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        if (string.Equals(name, primary, StringComparison.OrdinalIgnoreCase))
            return true;

        return IndexOfKnown(primary) >= 0 && IndexOfKnown(name) >= 0;
    }

    private static int IndexOfKnown(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return -1;

        for (int i = 0; i < Names.Count; i++)
        {
            if (string.Equals(Names[i], name, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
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
    /// Меняет <c>interface_name</c> у входа <c>tun</c> на следующее запасное имя из <see cref="Names"/>
    /// (либо на явно переданное <paramref name="fallbackName"/>).
    /// </summary>
    /// <returns>
    /// Новый текст конфига, прежнее и новое имя; <c>null</c>, если ошибка не про TUN,
    /// конфиг не разбирается или запасные имена исчерпаны.
    /// </returns>
    public static (string Config, string Previous, string Current)? SwitchToFallback(
        string config,
        string? fatal,
        string? fallbackName = null)
    {
        if (!IsTunConfigureError(fatal) || string.IsNullOrWhiteSpace(config))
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
            var previous = string.IsNullOrWhiteSpace(current) ? DefaultName : current;

            string? target;
            if (!string.IsNullOrWhiteSpace(fallbackName))
            {
                target = string.Equals(previous, fallbackName, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : fallbackName;
            }
            else
            {
                int index = IndexOfKnown(previous);
                target = index >= 0
                    ? (index + 1 < Names.Count ? Names[index + 1] : null)
                    : FallbackName;
            }

            if (target is null)
                return null;

            item["interface_name"] = target;
            return (root.ToJsonString(Written), previous, target);
        }

        return null;
    }
}

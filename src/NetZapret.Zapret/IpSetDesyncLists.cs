using System.Text.Json;
using System.Text.Json.Serialization;
using NetZapret.Core;

namespace NetZapret.Zapret;

/// <summary>
/// Профиль десинка по списку адресов (<see cref="Core.Rules.MatchKind.IpSet"/>):
/// подсети с выбранным руками TCP-рецептом (<c>--ipset=</c>).
/// </summary>
public sealed record IpSetDesyncProfile
{
    public required string Name { get; init; }

    /// <summary>Шаги <c>--lua-desync</c> по порядку, без ключа.</summary>
    public required IReadOnlyList<string> Steps { get; init; }

    /// <summary>Полный путь к файлу списка подсетей (<c>--ipset=</c>).</summary>
    public required string IpSetPath { get; init; }

    /// <summary>Имена исходных файлов списков (например <c>ipset-discord.txt</c>) для подмены одноимённых адресных секций пресета.</summary>
    public IReadOnlyList<string> SourceLists { get; init; } = [];
}

/// <summary>
/// UDP- или игровой профиль десинка по списку адресов (<c>--ipset=</c>).
/// </summary>
public sealed record IpSetUdpDesyncProfile
{
    public required string RecipeId { get; init; }

    public required string Name { get; init; }

    /// <summary>Порты для <c>--filter-udp=</c> (или <c>--filter-tcp=</c> при <see cref="IsGameFilterTcp"/>).</summary>
    public required string Ports { get; init; }

    public string? OutRange { get; init; }

    public string? Payload { get; init; }

    /// <summary>Шаги <c>--lua-desync</c> по порядку, без ключа; пусто для щита и <see cref="IsGameFilterTcp"/>.</summary>
    public IReadOnlyList<string> Steps { get; init; } = [];

    /// <summary>Полный путь к файлу списка подсетей (<c>--ipset=</c>).</summary>
    public required string IpSetPath { get; init; }

    /// <summary>Имена исходных файлов списков для подмены одноимённых адресных UDP/TCP-секций пресета.</summary>
    public IReadOnlyList<string> SourceLists { get; init; } = [];

    /// <summary>Точечный TCP-профиль Game Filter (Flowseal ALT11, порты <c>1024-65535</c>).</summary>
    public bool IsGameFilterTcp { get; init; }

    /// <summary>Пустой щит «Не трогать UDP» без Lua (<c>--filter-udp=*</c>).</summary>
    public bool IsPass { get; init; }

    public bool NeedsWideTcp { get; init; }

    public bool NeedsWideUdp { get; init; }

    /// <summary>Образцы <c>--blob=</c>, необходимые этому профилю.</summary>
    public IReadOnlyList<UdpRecipeBlob> RequiredBlobs { get; init; } = [];
}

/// <summary>
/// Набор списков адресов для <c>winws2 --ipset</c>: профили TCP-рецептов и UDP-/игровые профили.
/// </summary>
public sealed record IpSetDesyncConfig
{
    /// <summary>Профили списков адресов с выбранным TCP-рецептом десинка.</summary>
    public IReadOnlyList<IpSetDesyncProfile> Profiles { get; init; } = [];

    /// <summary>UDP- и игровые профили списков адресов (включая точечный Game Filter и щит «Не трогать UDP»).</summary>
    public IReadOnlyList<IpSetUdpDesyncProfile> UdpProfiles { get; init; } = [];

    /// <summary>Есть ли хоть одно адресное правило десинка со своим рецептом.</summary>
    [JsonIgnore]
    public bool HasAny => Profiles.Count > 0 || UdpProfiles.Count > 0;
}

/// <summary>
/// Передаёт адресные рецепты десинка (<c>--ipset</c>) от сборки конфига в окне к запуску <c>winws2</c> в супервизоре.
/// </summary>
/// <remarks>
/// Тот же мост между процессами, что у <see cref="ProcessDesyncLists"/>: окно разбирает правила
/// <see cref="Core.Rules.MatchKind.IpSet"/> и записывает объединённые файлы CIDR в <c>runtime/desync-ipsets/</c>,
/// а супервизор читает готовый снимок при построении командной строки <c>winws2</c>.
/// </remarks>
public static class IpSetDesyncLists
{
    public static string DefaultPath => AppPaths.RuntimePath("desync-ipsets.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static void Write(IpSetDesyncConfig config, string? path = null)
    {
        var target = path ?? DefaultPath;

        try
        {
            // Пустой снимок тоже пишется: иначе снятый адресный рецепт продолжал бы
            // действовать из вчерашнего файла до ручной очистки runtime/.
            NetZapret.Core.AtomicFile.WriteAllText(target, JsonSerializer.Serialize(config, Options));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static IpSetDesyncConfig Read(string? path = null)
    {
        var target = path ?? DefaultPath;

        if (!File.Exists(target))
            return new IpSetDesyncConfig();

        try
        {
            var config = JsonSerializer.Deserialize<IpSetDesyncConfig>(
                NetZapret.Core.AtomicFile.ReadAllTextWithRetry(target));

            if (config is null)
                return new IpSetDesyncConfig();

            var profiles = (config.Profiles ?? [])
                .Where(p => p.Steps.Count > 0
                    && !string.IsNullOrWhiteSpace(p.IpSetPath)
                    && File.Exists(p.IpSetPath))
                .ToList();

            var udpProfiles = (config.UdpProfiles ?? [])
                .Where(p => !string.IsNullOrWhiteSpace(p.IpSetPath)
                    && File.Exists(p.IpSetPath)
                    && (p.IsPass || p.IsGameFilterTcp || p.Steps.Count > 0))
                .ToList();

            return new IpSetDesyncConfig
            {
                Profiles = profiles,
                UdpProfiles = udpProfiles,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new IpSetDesyncConfig();
        }
    }
}

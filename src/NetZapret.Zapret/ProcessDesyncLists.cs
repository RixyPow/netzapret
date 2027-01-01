using System.Text.Json;
using System.Text.Json.Serialization;
using NetZapret.Core;

namespace NetZapret.Zapret;

/// <summary>
/// Профиль десинка по процессам: программы с выбранным руками рецептом (<c>--filter-applist</c>).
/// </summary>
public sealed record ProcessDesyncProfile
{
    public required string Name { get; init; }

    /// <summary>Шаги <c>--lua-desync</c> по порядку, без ключа.</summary>
    public required IReadOnlyList<string> Steps { get; init; }

    /// <summary>Полный путь к файлу списка программ (<c>@file</c> для <c>--applist</c>).</summary>
    public required string AppListPath { get; init; }
}

/// <summary>
/// UDP- или игровой профиль десинка по процессам (<c>--filter-applist</c>).
/// </summary>
public sealed record ProcessUdpDesyncProfile
{
    public required string RecipeId { get; init; }

    public required string Name { get; init; }

    /// <summary>Порты для <c>--filter-udp=</c> (или <c>--filter-tcp=</c> при <see cref="IsGameFilterTcp"/>).</summary>
    public required string Ports { get; init; }

    public string? OutRange { get; init; }

    public string? Payload { get; init; }

    /// <summary>Шаги <c>--lua-desync</c> по порядку, без ключа; пусто для щита и <see cref="IsGameFilterTcp"/>.</summary>
    public IReadOnlyList<string> Steps { get; init; } = [];

    /// <summary>Полный путь к файлу списка программ (<c>@file</c> для <c>--applist</c>).</summary>
    public required string AppListPath { get; init; }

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
/// Набор списков программ для <c>winws2 --applist</c>: программы «напрямую» (щит),
/// профили TCP-рецептов и UDP-/игровые профили.
/// </summary>
public sealed record ProcessDesyncConfig
{
    /// <summary>Полный путь к файлу программ, которые десинк не трогает вовсе (весь TCP/UDP/ICMP).</summary>
    public string? DirectAppListPath { get; init; }

    /// <summary>Профили программ с выбранным TCP-рецептом десинка.</summary>
    public IReadOnlyList<ProcessDesyncProfile> Profiles { get; init; } = [];

    /// <summary>UDP- и игровые профили программ (включая точечный Game Filter и щит «Не трогать UDP»).</summary>
    public IReadOnlyList<ProcessUdpDesyncProfile> UdpProfiles { get; init; } = [];

    /// <summary>Есть ли непустой путь к списку программ «напрямую».</summary>
    [JsonIgnore]
    public bool HasDirect => !string.IsNullOrWhiteSpace(DirectAppListPath);

    /// <summary>Есть ли хоть одно правило десинка по процессам.</summary>
    [JsonIgnore]
    public bool HasAny => HasDirect || Profiles.Count > 0 || UdpProfiles.Count > 0;
}

/// <summary>
/// Передаёт настройки <c>--applist</c> от сборки конфига в окне к запуску <c>winws2</c> в супервизоре.
/// </summary>
/// <remarks>
/// Тот же мост между процессами, что у <see cref="OwnDesyncLists"/>: окно разбирает правила
/// и раскладывает списки программ в <c>runtime/desync-apps/</c>, а супервизор читает готовый
/// снимок при построении командной строки <c>winws2</c>.
/// </remarks>
public static class ProcessDesyncLists
{
    public static string DefaultPath => AppPaths.RuntimePath("desync-apps.json");

    /// <summary>Итоговый список программ «напрямую» с учётом служебных исключений (например транспортных модов).</summary>
    public static string DefaultEffectiveDirectPath => AppPaths.RuntimePath("desync-apps", "direct-effective.txt");

    /// <summary>
    /// Возвращает конфиг, дополненный обязательными исключениями <paramref name="extraApps"/> в <c>nz_app_direct</c>
    /// (например исполняемые файлы транспортных служб модов с <c>AllowThroughKillSwitch</c>, чтобы <c>winws2</c>
    /// не применял десинк к внешнему трафику туннеля мода — отчёт 20.12.2026).
    /// </summary>
    public static ProcessDesyncConfig WithExtraDirect(
        ProcessDesyncConfig config,
        IEnumerable<string> extraApps,
        string? effectiveDirectPath = null)
    {
        var extras = new List<string>();
        var extraSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in extraApps)
        {
            var entry = WinwsCommandLine.NormalizeAppListEntry(raw);
            if (entry is not null && extraSeen.Add(entry))
                extras.Add(entry);
        }

        if (extras.Count == 0)
            return config;

        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(config.DirectAppListPath) && File.Exists(config.DirectAppListPath))
        {
            try
            {
                foreach (var line in File.ReadLines(config.DirectAppListPath))
                {
                    var text = line.Trim();
                    if (text.Length == 0 || text.StartsWith('#'))
                        continue;

                    if (seen.Add(text))
                        merged.Add(text);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        int before = merged.Count;
        foreach (var app in extras)
        {
            if (seen.Add(app))
                merged.Add(app);
        }

        if (merged.Count == before && !string.IsNullOrWhiteSpace(config.DirectAppListPath))
            return config;

        try
        {
            var target = Path.GetFullPath(effectiveDirectPath ?? DefaultEffectiveDirectPath);
            NetZapret.Core.AtomicFile.WriteAllLines(target, merged);
            return config with { DirectAppListPath = target };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return config;
        }
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static void Write(ProcessDesyncConfig config, string? path = null)
    {
        var target = path ?? DefaultPath;

        try
        {
            // Пустой снимок тоже пишется: иначе снятое правило программы продолжало бы
            // действовать из вчерашнего файла до ручной очистки runtime/.
            NetZapret.Core.AtomicFile.WriteAllText(target, JsonSerializer.Serialize(config, Options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Не записалось — движок поднимется без программных профилей, как до реворка.
        }
    }

    public static ProcessDesyncConfig Read(string? path = null)
    {
        var target = path ?? DefaultPath;

        try
        {
            if (!File.Exists(target))
                return new ProcessDesyncConfig();

            var config = JsonSerializer.Deserialize<ProcessDesyncConfig>(
                NetZapret.Core.AtomicFile.ReadAllTextWithRetry(target, attempts: 4, delayMs: 30), Options);

            if (config is null)
                return new ProcessDesyncConfig();

            var direct = !string.IsNullOrWhiteSpace(config.DirectAppListPath)
                && File.Exists(config.DirectAppListPath)
                    ? config.DirectAppListPath
                    : null;

            var profiles = (config.Profiles ?? [])
                .Where(p => p.Steps.Count > 0 && !string.IsNullOrWhiteSpace(p.AppListPath) && File.Exists(p.AppListPath))
                .ToList();

            var udpProfiles = (config.UdpProfiles ?? [])
                .Where(p => !string.IsNullOrWhiteSpace(p.AppListPath)
                    && File.Exists(p.AppListPath)
                    && (p.IsPass || p.IsGameFilterTcp || p.Steps.Count > 0))
                .ToList();

            return new ProcessDesyncConfig
            {
                DirectAppListPath = direct,
                Profiles = profiles,
                UdpProfiles = udpProfiles,
            };
        }
        catch (Exception)
        {
            return new ProcessDesyncConfig();
        }
    }
}

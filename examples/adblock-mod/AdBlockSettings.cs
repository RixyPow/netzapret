using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace NetZapret.AdBlockMod;

/// <summary>Источник списка фильтрации (встроенный или добавленный пользователем по HTTPS).</summary>
internal sealed record AdBlockSource
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Url { get; init; }

    /// <summary>Необязательные резервные HTTPS-адреса того же списка (на случай блокировки основного хоста).</summary>
    public List<string>? FallbackUrls { get; init; }

    public string? Note { get; init; }

    public bool Enabled { get; init; }

    public bool BuiltIn { get; init; }

    public int LastDomainCount { get; init; }

    public DateTimeOffset? LastFetchedUtc { get; init; }

    public string? LastError { get; init; }
}

/// <summary>Настройки мода AdBlock, хранятся строго в <c>mods\adblock\data\settings.json</c>.</summary>
internal sealed record AdBlockSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public bool Enabled { get; init; } = true;

    public bool AutoUpdate { get; init; } = true;

    public int UpdateIntervalHours { get; init; } = 24;

    /// <summary>
    /// Дополнительно добавлять правило reject в route.rules (после hijack-dns/sniff),
    /// чтобы отсекать соединения по уже закэшированным FakeIP-адресам.
    /// </summary>
    public bool BlockInRoute { get; init; }

    public List<AdBlockSource> Sources { get; init; } = DefaultSources();

    /// <summary>Исключения для сайтов (белый список): домен и все его поддомены никогда не блокируются.</summary>
    public List<string> Exceptions { get; init; } = [];

    /// <summary>Дополнительные домены для блокировки вручную (чёрный список).</summary>
    public List<string> CustomBlocked { get; init; } = [];

    public DateTimeOffset? LastUpdatedUtc { get; init; }

    public int CompiledBlockedCount { get; init; }

    public int CompiledListAllowedCount { get; init; }

    public string? LastError { get; init; }

    public static List<AdBlockSource> DefaultSources() =>
    [
        new()
        {
            Id = "adguard-dns",
            Name = "AdGuard DNS filter",
            Url = "https://adguardteam.github.io/AdGuardSDNSFilter/Filters/filter.txt",
            FallbackUrls =
            [
                "https://cdn.jsdelivr.net/gh/AdguardTeam/AdGuardSDNSFilter@gh-pages/Filters/filter.txt",
            ],
            Note = "Реклама и трекеры (включая RU-сегмент), оптимальный баланс",
            Enabled = true,
            BuiltIn = true,
        },
        new()
        {
            Id = "oisd-small",
            Name = "OISD Small",
            Url = "https://raw.githubusercontent.com/sjhgvr/oisd/main/domainswild2_small.txt",
            FallbackUrls =
            [
                "https://cdn.jsdelivr.net/gh/sjhgvr/oisd@main/domainswild2_small.txt",
                "https://small.oisd.nl/domainswild2",
            ],
            Note = "Лёгкий список с минимумом ложных срабатываний",
            Enabled = false,
            BuiltIn = true,
        },
        new()
        {
            Id = "hagezi-light",
            Name = "HaGeZi Multi Light",
            Url = "https://raw.githubusercontent.com/hagezi/dns-blocklists/main/wildcard/light-onlydomains.txt",
            FallbackUrls =
            [
                "https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@main/wildcard/light-onlydomains.txt",
            ],
            Note = "Аккуратная базовая фильтрация рекламы и телеметрии",
            Enabled = false,
            BuiltIn = true,
        },
        new()
        {
            Id = "stevenblack",
            Name = "StevenBlack Hosts",
            Url = "https://raw.githubusercontent.com/StevenBlack/hosts/master/hosts",
            FallbackUrls =
            [
                "https://cdn.jsdelivr.net/gh/StevenBlack/hosts@master/hosts",
            ],
            Note = "Классический hosts-список рекламы и вредоносных доменов",
            Enabled = false,
            BuiltIn = true,
        },
    ];

    public static string FilePath(string dataDirectory) =>
        Path.Combine(dataDirectory, "settings.json");

    public static AdBlockSettings Load(string dataDirectory)
    {
        try
        {
            var path = FilePath(dataDirectory);
            if (!File.Exists(path))
                return new AdBlockSettings();

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var raw = reader.ReadToEnd();
            var loaded = JsonSerializer.Deserialize<AdBlockSettings>(raw, JsonOptions);
            if (loaded is null)
                return new AdBlockSettings();

            return loaded.Normalize();
        }
        catch (Exception)
        {
            return new AdBlockSettings();
        }
    }

    public void Save(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = FilePath(dataDirectory);
        var json = JsonSerializer.Serialize(Normalize(), JsonOptions);
        AdBlockCompiler.WriteTextAtomic(path, json);
    }

    private static readonly Dictionary<string, string> MigratedSourceUrls = new(StringComparer.OrdinalIgnoreCase)
    {
        ["https://small.oisd.nl/domainswild2"] = "https://raw.githubusercontent.com/sjhgvr/oisd/main/domainswild2_small.txt",
        ["https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/domains/light.txt"] = "https://raw.githubusercontent.com/hagezi/dns-blocklists/main/wildcard/light-onlydomains.txt",
    };

    public AdBlockSettings Normalize()
    {
        var sources = Sources is { Count: > 0 } ? Sources : DefaultSources();
        var cleanSources = new List<AdBlockSource>(sources.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var defaultFallbacks = DefaultSources()
            .Where(s => s.FallbackUrls is { Count: > 0 })
            .ToDictionary(s => s.Id, s => s.FallbackUrls!, StringComparer.OrdinalIgnoreCase);

        foreach (var src in sources)
        {
            if (string.IsNullOrWhiteSpace(src.Id) || string.IsNullOrWhiteSpace(src.Url))
                continue;
            if (!seenIds.Add(src.Id))
                continue;

            var normalized = src;

            if (MigratedSourceUrls.TryGetValue(normalized.Url.Trim(), out var updatedUrl))
            {
                normalized = normalized with
                {
                    Url = updatedUrl,
                    LastError = null,
                };
            }

            if (normalized.BuiltIn
                && (normalized.FallbackUrls is null || normalized.FallbackUrls.Count == 0)
                && defaultFallbacks.TryGetValue(normalized.Id, out var fallbackList))
            {
                normalized = normalized with { FallbackUrls = [.. fallbackList] };
            }

            cleanSources.Add(normalized);
        }

        if (cleanSources.Count == 0)
            cleanSources = DefaultSources();

        return this with
        {
            UpdateIntervalHours = Math.Clamp(UpdateIntervalHours, 1, 168),
            Sources = cleanSources,
            Exceptions = NormalizeDomainList(Exceptions),
            CustomBlocked = NormalizeDomainList(CustomBlocked),
        };
    }

    private static List<string> NormalizeDomainList(IEnumerable<string>? items)
    {
        if (items is null)
            return [];

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        foreach (var raw in items)
        {
            if (AdBlockListParser.TryNormalizeDomain(raw, out var domain) && set.Add(domain))
                result.Add(domain);
        }

        result.Sort(StringComparer.Ordinal);
        return result;
    }
}

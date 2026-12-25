using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NetZapret.CollectorMod;

/// <summary>Источник конфигураций для коллектора (URL или локальный файл).</summary>
public sealed record CollectorSource
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    /// <summary>HTTPS/HTTP URL публичного списка либо абсолютный путь к локальному файлу.</summary>
    public string Location { get; init; } = string.Empty;

    public bool Enabled { get; init; } = true;

    public bool BuiltIn { get; init; }

    public int LastCount { get; init; }

    public string? LastError { get; init; }
}

/// <summary>Безопасный снимок живого узла последнего поиска (без паролей и ссылок).</summary>
public sealed record CollectorAliveItem
{
    public string Identity { get; init; } = string.Empty;

    public string Tag { get; init; } = string.Empty;

    public string Protocol { get; init; } = string.Empty;

    public string Security { get; init; } = string.Empty;

    public string Host { get; init; } = string.Empty;

    public int Port { get; init; }

    public string? CountryCode { get; init; }

    public int LatencyMs { get; init; }

    public double? DownloadMbps { get; init; }
}

/// <summary>Настройки и состояние последнего прогона мода «Коллектор бесплатных VPN».</summary>
public sealed record CollectorSettings
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly IReadOnlyList<string> AllProtocols =
    [
        "vless",
        "trojan",
        "hysteria2",
        "tuic",
        "anytls",
        "shadowsocks",
        "vmess",
        "wireguard",
    ];

    public string SubscriptionName { get; init; } = "Бесплатные (Коллектор)";

    public List<CollectorSource> Sources { get; init; } = DefaultSources();

    public List<string> AllowedProtocols { get; init; } =
    [
        "vless",
        "trojan",
        "hysteria2",
        "tuic",
        "anytls",
        "shadowsocks",
        "vmess",
    ];

    /// <summary>Отсекать незашифрованные узлы VLESS/VMess (<c>security=none</c>).</summary>
    public bool RequireTlsOrReality { get; init; } = true;

    /// <summary>Отсекать узлы, у которых реальная страна выхода определилась как РФ (<c>RU</c>).</summary>
    public bool ExcludeRussia { get; init; } = true;

    /// <summary>Максимум уникальных кандидатов на проверку за один прогон (10..300).</summary>
    public int MaxCandidatesPerRun { get; init; } = 60;

    /// <summary>Максимум лучших живых серверов в итоговой локальной подписке (5..100).</summary>
    public int MaxAliveToKeep { get; init; } = 20;

    /// <summary>Потолок отклика на этапе 1, мс (500..8000).</summary>
    public int MaxLatencyMs { get; init; } = 2500;

    /// <summary>Одновременных проб sing-box (1..10).</summary>
    public int Parallelism { get; init; } = 6;

    /// <summary>Определять реальную страну выхода через Cloudflare trace и ставить флаг в имя.</summary>
    public bool DetectCountry { get; init; } = true;

    /// <summary>Этап 2: лёгкий тест скачивания 512 КБ для лучших выживших после пинга.</summary>
    public bool MeasureSpeed { get; init; }

    /// <summary>Минимальная скорость скачивания в Мбит/с при включённом этапе 2.</summary>
    public double MinDownloadMbps { get; init; } = 1.0;

    /// <summary>
    /// Включать ли локальную подписку коллектора сразу в рабочий пул вкладки «VPN»,
    /// когда пользователь нажимает «+ В VPN» или «Добавить все». По умолчанию включено,
    /// так как добавление всегда выполняется вручную пользователем.
    /// </summary>
    public bool EnableInVpnPool { get; init; } = true;

    /// <summary>Интервал фонового автообновления в часах; 0 — выключено.</summary>
    public int AutoRefreshHours { get; init; }

    public DateTimeOffset? LastRunAt { get; init; }

    public int LastParsedCount { get; init; }

    public int LastProbedCount { get; init; }

    public int LastAliveCount { get; init; }

    public int LastSavedCount { get; init; }

    public int LastRejectedByCheckCount { get; init; }

    public string? LastSummary { get; init; }

    public List<CollectorAliveItem> LastAliveItems { get; init; } = [];

    /// <summary>
    /// Открытые сторонние списки по умолчанию (только для примера и старта;
    /// сбор и публикация никогда не запускаются автоматически до действия пользователя).
    /// </summary>
    public static List<CollectorSource> DefaultSources() =>
    [
        new CollectorSource
        {
            Id = "barry-far-sub1",
            Name = "barry-far / V2ray-Config (Sub1)",
            Location = "https://raw.githubusercontent.com/barry-far/V2ray-Config/main/Sub1.txt",
            Enabled = true,
            BuiltIn = true,
        },
        new CollectorSource
        {
            Id = "epodonios-all",
            Name = "Epodonios / v2ray-configs",
            Location = "https://raw.githubusercontent.com/Epodonios/v2ray-configs/main/All_Configs_Sub.txt",
            Enabled = true,
            BuiltIn = true,
        },
        new CollectorSource
        {
            Id = "mahdibland-merge",
            Name = "mahdibland / V2RayAggregator",
            Location = "https://raw.githubusercontent.com/mahdibland/V2RayAggregator/master/sub/sub_merge.txt",
            Enabled = false,
            BuiltIn = true,
        },
        new CollectorSource
        {
            Id = "solispirit-all",
            Name = "SoliSpirit / v2ray-configs",
            Location = "https://raw.githubusercontent.com/SoliSpirit/v2ray-configs/main/all_configs.txt",
            Enabled = false,
            BuiltIn = true,
        },
    ];

    public CollectorSettings Normalize()
    {
        var name = string.IsNullOrWhiteSpace(SubscriptionName) ? "Бесплатные (Коллектор)" : SubscriptionName.Trim();
        if (name.Length > 64)
            name = name[..64];

        var sources = (Sources ?? [])
            .Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Location))
            .Select(s => s with
            {
                Id = string.IsNullOrWhiteSpace(s.Id) ? Guid.NewGuid().ToString("N")[..10] : s.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(s.Name) ? ShortNameFromLocation(s.Location) : s.Name.Trim(),
                Location = s.Location.Trim(),
            })
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var protocols = (AllowedProtocols ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().ToLowerInvariant())
            .Where(p => AllProtocols.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (protocols.Count == 0)
            protocols = ["vless", "trojan", "hysteria2", "shadowsocks"];

        int refresh = AutoRefreshHours is 0 or 6 or 12 or 24 ? AutoRefreshHours : 0;

        return this with
        {
            SubscriptionName = name,
            Sources = sources,
            AllowedProtocols = protocols,
            MaxCandidatesPerRun = Math.Clamp(MaxCandidatesPerRun, 10, 300),
            MaxAliveToKeep = Math.Clamp(MaxAliveToKeep, 5, 100),
            MaxLatencyMs = Math.Clamp(MaxLatencyMs, 500, 8000),
            Parallelism = Math.Clamp(Parallelism, 1, 10),
            MinDownloadMbps = double.IsFinite(MinDownloadMbps) ? Math.Clamp(MinDownloadMbps, 0.1, 100.0) : 1.0,
            AutoRefreshHours = refresh,
            LastAliveItems = (LastAliveItems ?? []).Take(100).ToList(),
        };
    }

    public static string ShortNameFromLocation(string location)
    {
        var trimmed = location.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var seg = uri.Segments.LastOrDefault()?.Trim('/');
            return string.IsNullOrEmpty(seg) ? uri.Host : $"{uri.Host}/{seg}";
        }

        try
        {
            var file = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(file) ? "Локальный файл" : file;
        }
        catch
        {
            return "Источник";
        }
    }

    public static string FilePath(string dataDirectory) => Path.Combine(dataDirectory, "settings.json");

    public static CollectorSettings Load(string dataDirectory)
    {
        var path = FilePath(dataDirectory);
        if (!File.Exists(path))
            return new CollectorSettings().Normalize();

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<CollectorSettings>(json, JsonOptions);
            return (loaded ?? new CollectorSettings()).Normalize();
        }
        catch
        {
            return new CollectorSettings().Normalize();
        }
    }

    public void Save(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = FilePath(dataDirectory);
        var tmp = path + ".tmp";
        var json = JsonSerializer.Serialize(Normalize(), JsonOptions);
        File.WriteAllText(tmp, json, Utf8NoBom);
        File.Move(tmp, path, overwrite: true);
    }
}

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
    public const int CurrentSchemaVersion = 2;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<string> LegacyBuiltInSourceIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "barry-far-sub1",
        "epodonios-all",
        "mahdibland-merge",
        "solispirit-all",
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

    /// <summary>Версия схемы настроек на диске (0 у старых файлов до 1.0.3 — запускает миграцию источников и лимитов).</summary>
    public int SchemaVersion { get; init; }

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

    /// <summary>
    /// Отсекать голый Shadowsocks: на живом замере 25.12 ТСПУ замораживал прямые SS-потоки на ~32 КБ
    /// при живом <c>generate_204</c>, и 55/60 проб из шапок старых агрегаторов тратились на них впустую.
    /// </summary>
    public bool SkipPlainShadowsocks { get; init; } = true;

    /// <summary>
    /// Обязательная проверка скачивания 256 КБ реальных данных в одном проходе с пингом:
    /// отсекает узлы с заморозкой ТСПУ 16–32 КБ и сразу даёт оценку скорости без перезапуска <c>sing-box</c>.
    /// </summary>
    public bool VerifyRealTraffic { get; init; } = true;

    /// <summary>Отсекать узлы, у которых реальная страна выхода определилась как РФ (<c>RU</c>).</summary>
    public bool ExcludeRussia { get; init; } = true;

    /// <summary>Максимум уникальных кандидатов на проверку за один прогон (10..1000).</summary>
    public int MaxCandidatesPerRun { get; init; } = 350;

    /// <summary>Максимум лучших живых серверов в итоговой локальной подписке (5..100).</summary>
    public int MaxAliveToKeep { get; init; } = 20;

    /// <summary>Потолок отклика на этапе 1, мс (500..8000).</summary>
    public int MaxLatencyMs { get; init; } = 2500;

    /// <summary>Одновременных проверок внутри пакетного <c>sing-box</c> (1..32).</summary>
    public int Parallelism { get; init; } = 24;

    /// <summary>Определять реальную страну выхода через Cloudflare trace и ставить флаг в имя.</summary>
    public bool DetectCountry { get; init; } = true;

    /// <summary>Этап 2: дополнительный строгий отсев по скорости скачивания 512 КБ (≥ MinDownloadMbps).</summary>
    public bool MeasureSpeed { get; init; }

    /// <summary>Минимальная скорость скачивания в Мбит/с при включённом этапе 2.</summary>
    public double MinDownloadMbps { get; init; } = 0.5;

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
    /// Открытые сторонние списки по умолчанию (проверены вживую 25.12.2026:
    /// мёртвый Epodonios 404 убран, в приоритете РФ-подборки и протокольные VLESS/Trojan-списки;
    /// сбор никогда не запускается автоматически до действия пользователя).
    /// </summary>
    public static List<CollectorSource> DefaultSources() =>
    [
        new CollectorSource
        {
            Id = "igareck-black-vless",
            Name = "igareck / BLACK VLESS (РФ)",
            Location = "https://raw.githubusercontent.com/igareck/vpn-configs-for-russia/main/BLACK_VLESS_RUS.txt",
            Enabled = true,
            BuiltIn = true,
        },
        new CollectorSource
        {
            Id = "igareck-wl-mobile",
            Name = "igareck / White Lists Mobile (РФ)",
            Location = "https://raw.githubusercontent.com/igareck/vpn-configs-for-russia/main/Vless-Reality-White-Lists-Rus-Mobile.txt",
            Enabled = true,
            BuiltIn = true,
        },
        new CollectorSource
        {
            Id = "barry-far-vless",
            Name = "barry-far / VLESS",
            Location = "https://raw.githubusercontent.com/barry-far/V2ray-Config/main/Splitted-By-Protocol/vless.txt",
            Enabled = true,
            BuiltIn = true,
        },
        new CollectorSource
        {
            Id = "solispirit-vless",
            Name = "SoliSpirit / VLESS",
            Location = "https://raw.githubusercontent.com/SoliSpirit/v2ray-configs/main/Protocols/vless.txt",
            Enabled = true,
            BuiltIn = true,
        },
        new CollectorSource
        {
            Id = "solispirit-trojan",
            Name = "SoliSpirit / Trojan",
            Location = "https://raw.githubusercontent.com/SoliSpirit/v2ray-configs/main/Protocols/trojan.txt",
            Enabled = false,
            BuiltIn = true,
        },
        new CollectorSource
        {
            Id = "zieng2-wl",
            Name = "zieng2 / White Lists (РФ)",
            Location = "https://raw.githubusercontent.com/zieng2/wl/main/vless_universal.txt",
            Enabled = false,
            BuiltIn = true,
        },
        new CollectorSource
        {
            Id = "kort0881-vless",
            Name = "kort0881 / VLESS (РФ)",
            Location = "https://raw.githubusercontent.com/kort0881/vpn-vless-configs-russia/main/output/vless.txt",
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
            MaxCandidatesPerRun = Math.Clamp(MaxCandidatesPerRun, 10, 1000),
            MaxAliveToKeep = Math.Clamp(MaxAliveToKeep, 5, 100),
            MaxLatencyMs = Math.Clamp(MaxLatencyMs, 500, 8000),
            Parallelism = Math.Clamp(Parallelism, 1, 32),
            MinDownloadMbps = double.IsFinite(MinDownloadMbps) ? Math.Clamp(MinDownloadMbps, 0.1, 100.0) : 0.5,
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
            return (new CollectorSettings { SchemaVersion = CurrentSchemaVersion }).Normalize();

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<CollectorSettings>(json, JsonOptions);
            if (loaded is null)
                return (new CollectorSettings { SchemaVersion = CurrentSchemaVersion }).Normalize();

            if (loaded.SchemaVersion < CurrentSchemaVersion)
            {
                var migrated = MigrateToV2(loaded).Normalize();
                try { migrated.Save(dataDirectory); } catch { }
                return migrated;
            }

            return loaded.Normalize();
        }
        catch
        {
            return (new CollectorSettings { SchemaVersion = CurrentSchemaVersion }).Normalize();
        }
    }

    /// <summary>
    /// Переводит старые файлы настроек (до 1.0.3): убирает мёртвый Epodonios 404 и
    /// перегруженные Shadowsocks-списки среди встроенных, сохраняя все пользовательские источники,
    /// и включает пакетные лимиты и защиту от обрыва ТСПУ 32 КБ.
    /// </summary>
    internal static CollectorSettings MigrateToV2(CollectorSettings old)
    {
        var userSources = (old.Sources ?? [])
            .Where(s => s is not null && !s.BuiltIn && !LegacyBuiltInSourceIds.Contains(s.Id))
            .ToList();

        var freshSources = DefaultSources();
        freshSources.AddRange(userSources);

        return old with
        {
            SchemaVersion = CurrentSchemaVersion,
            Sources = freshSources,
            SkipPlainShadowsocks = true,
            VerifyRealTraffic = true,
            MaxCandidatesPerRun = old.MaxCandidatesPerRun <= 60 ? 350 : old.MaxCandidatesPerRun,
            Parallelism = old.Parallelism <= 6 ? 24 : old.Parallelism,
        };
    }

    public void Save(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = FilePath(dataDirectory);
        var tmp = path + ".tmp";
        var toWrite = Normalize() with { SchemaVersion = CurrentSchemaVersion };
        var json = JsonSerializer.Serialize(toWrite, JsonOptions);
        File.WriteAllText(tmp, json, Utf8NoBom);
        File.Move(tmp, path, overwrite: true);
    }
}

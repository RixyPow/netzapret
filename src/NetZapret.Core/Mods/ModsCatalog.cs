using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetZapret.Core.Updates;

namespace NetZapret.Core.Mods;

/// <summary>Откуда получен список официального каталога модов.</summary>
public enum ModCatalogSource
{
    Empty,
    Local,
    Cache,
    Online,
}

/// <summary>Запись одобренного или авторского мода в официальном каталоге.</summary>
public sealed record CatalogMod
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Author { get; init; }

    public required ModTrust Trust { get; init; }

    public required string Version { get; init; }

    public required int ApiVersion { get; init; }

    public string Description { get; init; } = string.Empty;

    public required string DownloadUrl { get; init; }

    public long Size { get; init; }

    /// <summary>Обязательный SHA-256 архива (64 строчных шестнадцатеричных знака).</summary>
    public required string Sha256 { get; init; }

    /// <summary>Ссылка на исходный код или страницу мода (только HTTPS).</summary>
    public string? SourceUrl { get; init; }

    /// <summary>Необязательный значок мода в каталоге (символ системного шрифта значков Windows).</summary>
    public string? Icon { get; init; }

    public bool IsCompatibleApi => ApiVersion == ModManifest.CurrentApiVersion;
}

/// <summary>Результат загрузки официального каталога модов.</summary>
public sealed record ModsCatalogResult(
    IReadOnlyList<CatalogMod> Mods,
    ModCatalogSource Source,
    string? Warning = null);

/// <summary>
/// Официальный каталог авторских и одобренных модов NetZapret.
/// </summary>
/// <remarks>
/// Каталог хранится файлом <c>mods/catalog.json</c> в основном репозитории
/// <c>RixyPow/netzapret</c>. Каждая запись обязана содержать SHA-256 архива:
/// даже если сам файл лежит во внешнем релизе, его нельзя тихо подменить
/// после одобрения без правки каталога.
/// </remarks>
public static class ModsCatalog
{
    public const string CatalogUrl =
        $"https://raw.githubusercontent.com/{UpdateCheck.Repository}/master/mods/catalog.json";

    public static string LocalPath => Path.Combine("mods", "catalog.json");

    public static string CachePath => Path.Combine("runtime", "mods-catalog.json");

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    /// <summary>
    /// Загружает актуальный каталог с GitHub; при сбое сети использует кэш
    /// или локальную копию из папки установки.
    /// </summary>
    public static async Task<ModsCatalogResult> FetchAsync(
        CancellationToken cancellationToken,
        string? url = null,
        string? cachePath = null,
        string? localPath = null,
        HttpClient? httpClient = null)
    {
        var remoteUrl = url ?? CatalogUrl;
        var cache = cachePath ?? CachePath;
        var local = localPath ?? LocalPath;

        string? networkError = null;

        try
        {
            var client = httpClient ?? SharedHttp;

            using var request = new HttpRequestMessage(HttpMethod.Get, remoteUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", "NetZapret");

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = Parse(json);

            TryWriteCache(cache, json);
            return new ModsCatalogResult(parsed, ModCatalogSource.Online);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            networkError = ex.GetBaseException().Message;
        }

        if (TryReadFile(cache) is { } cached)
        {
            return new ModsCatalogResult(
                cached,
                ModCatalogSource.Cache,
                $"Каталог с GitHub не загрузился ({networkError}) — показана сохранённая копия.");
        }

        if (TryReadFile(local) is { } shipped)
        {
            return new ModsCatalogResult(
                shipped,
                ModCatalogSource.Local,
                $"Каталог с GitHub не загрузился ({networkError}) — показан локальный список.");
        }

        return new ModsCatalogResult(
            [],
            ModCatalogSource.Empty,
            $"Не удалось загрузить каталог модов: {networkError}");
    }

    /// <summary>Читает кэш или локальную копию каталога без обращения в сеть.</summary>
    public static ModsCatalogResult LoadOffline(string? cachePath = null, string? localPath = null)
    {
        if (TryReadFile(cachePath ?? CachePath) is { } cached)
            return new ModsCatalogResult(cached, ModCatalogSource.Cache);

        if (TryReadFile(localPath ?? LocalPath) is { } local)
            return new ModsCatalogResult(local, ModCatalogSource.Local);

        return new ModsCatalogResult([], ModCatalogSource.Empty);
    }

    /// <summary>
    /// Разбирает JSON каталога. Неполные, неподписанные SHA-256 или небезопасные
    /// записи отбрасываются молча — одна битая строка не ломает весь каталог.
    /// </summary>
    public static IReadOnlyList<CatalogMod> Parse(string json)
    {
        var doc = JsonSerializer.Deserialize<CatalogDocument>(json, ModManifest.JsonOptions);

        if (doc is null || doc.Format != 1 || doc.Mods is null)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<CatalogMod>();

        foreach (var raw in doc.Mods)
        {
            if (!ModManifest.IsValidId(raw.Id))
                continue;

            var id = raw.Id.Trim();

            if (!seen.Add(id))
                continue;

            if (string.IsNullOrWhiteSpace(raw.Name)
                || string.IsNullOrWhiteSpace(raw.Author)
                || string.IsNullOrWhiteSpace(raw.Version)
                || raw.ApiVersion <= 0)
            {
                continue;
            }

            var downloadUrl = ModManifest.SafeHttpsUrl(raw.DownloadUrl);
            var sha256 = NormalizeSha256(raw.Sha256);

            if (downloadUrl is null || sha256 is null)
                continue;

            var trust = ParseTrust(raw.Trust);

            if (trust == ModTrust.Unverified)
                continue;

            list.Add(new CatalogMod
            {
                Id = id,
                Name = raw.Name.Trim(),
                Author = raw.Author.Trim(),
                Trust = trust,
                Version = raw.Version.Trim(),
                ApiVersion = raw.ApiVersion,
                Description = raw.Description?.Trim() ?? string.Empty,
                DownloadUrl = downloadUrl,
                Size = Math.Max(0, raw.Size),
                Sha256 = sha256,
                SourceUrl = ModManifest.SafeHttpsUrl(raw.SourceUrl),
                Icon = string.IsNullOrWhiteSpace(raw.Icon) ? null : raw.Icon.Trim(),
            });
        }

        // Авторские моды всегда выше одобренных, внутри группы — по названию.
        return list
            .OrderByDescending(m => m.Trust)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Проверяет 64-значный шестнадцатеричный SHA-256 и приводит к нижнему регистру.</summary>
    public static string? NormalizeSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var hex = value.Trim().ToLowerInvariant();
        return hex.Length == 64 && hex.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? hex : null;
    }

    private static ModTrust ParseTrust(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "official" => ModTrust.Official,
            "approved" => ModTrust.Approved,
            _ => ModTrust.Unverified,
        };

    private static IReadOnlyList<CatalogMod>? TryReadFile(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            return Parse(File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void TryWriteCache(string path, string json)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(full);

            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(full, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception)
        {
            // Кэш — удобство на случай работы без сети.
        }
    }

    private sealed class CatalogDocument
    {
        [JsonPropertyName("format")]
        public int Format { get; init; }

        [JsonPropertyName("mods")]
        public List<RawCatalogMod>? Mods { get; init; }
    }

    private sealed class RawCatalogMod
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("author")]
        public string? Author { get; init; }

        [JsonPropertyName("trust")]
        public string? Trust { get; init; }

        [JsonPropertyName("version")]
        public string? Version { get; init; }

        [JsonPropertyName("apiVersion")]
        public int ApiVersion { get; init; }

        [JsonPropertyName("description")]
        public string? Description { get; init; }

        [JsonPropertyName("downloadUrl")]
        public string? DownloadUrl { get; init; }

        [JsonPropertyName("size")]
        public long Size { get; init; }

        [JsonPropertyName("sha256")]
        public string? Sha256 { get; init; }

        [JsonPropertyName("sourceUrl")]
        public string? SourceUrl { get; init; }

        [JsonPropertyName("icon")]
        public string? Icon { get; init; }
    }
}

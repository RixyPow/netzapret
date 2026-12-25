using System.Net;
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

    /// <summary>Необязательная минимальная требуемая версия NetZapret (например, <c>"1.14.0"</c>).</summary>
    public string? MinAppVersion { get; init; }

    public string Description { get; init; } = string.Empty;

    public required string DownloadUrl { get; init; }

    /// <summary>Необязательные запасные HTTPS-ссылки на тот же архив (сверяются тем же SHA-256).</summary>
    public IReadOnlyList<string> MirrorUrls { get; init; } = [];

    public long Size { get; init; }

    /// <summary>Обязательный SHA-256 архива (64 строчных шестнадцатеричных знака).</summary>
    public required string Sha256 { get; init; }

    /// <summary>Ссылка на исходный код или страницу мода (только HTTPS).</summary>
    public string? SourceUrl { get; init; }

    /// <summary>Необязательный значок мода в каталоге (символ системного шрифта значков Windows).</summary>
    public string? Icon { get; init; }

    public bool IsCompatibleApi => ModManifest.IsApiSupported(ApiVersion);

    public bool IsCompatibleAppVersion => ModManifest.IsAppVersionCompatible(MinAppVersion);

    public bool IsCompatible => IsCompatibleApi && IsCompatibleAppVersion;

    public string? CompatibilityProblem(string? currentAppVersion = null) =>
        ModManifest.CompatibilityProblem(ApiVersion, MinAppVersion, currentAppVersion);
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

    private static readonly HttpClient SharedHttp = CreateHttpClient(proxy: null);

    private static HttpClient CreateHttpClient(IWebProxy? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = proxy is null ? ModInstaller.SafeDirectConnectAsync : null,
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(proxy is null ? 10 : 15),
            MaxResponseContentBufferSize = 4 * 1024 * 1024,
        };
    }

    /// <summary>
    /// Строит ссылку на <c>cdn.jsdelivr.net</c> для файла в публичном репозитории на
    /// <c>raw.githubusercontent.com</c>; для прочих адресов возвращает <c>null</c>.
    /// </summary>
    public static string? TryBuildJsDelivrMirror(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)
            || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4)
            return null;

        var owner = segments[0];
        var repo = segments[1];
        string gitRef;
        int pathStart;

        // Поддерживаем и короткий путь /{owner}/{repo}/{branch}/..., и /{owner}/{repo}/refs/heads|tags/{ref}/...
        if (segments.Length >= 6
            && string.Equals(segments[2], "refs", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(segments[3], "heads", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[3], "tags", StringComparison.OrdinalIgnoreCase)))
        {
            gitRef = segments[4];
            pathStart = 5;
        }
        else
        {
            gitRef = segments[2];
            pathStart = 3;
        }

        if (pathStart >= segments.Length)
            return null;

        var filePath = string.Join('/', segments.Skip(pathStart));
        return $"https://cdn.jsdelivr.net/gh/{owner}/{repo}@{gitRef}/{filePath}";
    }

    /// <summary>
    /// Строит ссылку на зеркало Codeberg для файла из нашего репозитория
    /// (<see cref="UpdateCheck.Repository"/>) на <c>raw.githubusercontent.com</c>;
    /// для сторонних репозиториев и прочих адресов возвращает <c>null</c>.
    /// </summary>
    public static string? TryBuildCodebergMirror(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)
            || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4)
            return null;

        var repoKey = $"{segments[0]}/{segments[1]}";
        if (!string.Equals(repoKey, UpdateCheck.Repository, StringComparison.OrdinalIgnoreCase))
            return null;

        string refKind = "branch";
        string gitRef;
        int pathStart;

        if (segments.Length >= 6
            && string.Equals(segments[2], "refs", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(segments[3], "heads", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[3], "tags", StringComparison.OrdinalIgnoreCase)))
        {
            refKind = string.Equals(segments[3], "tags", StringComparison.OrdinalIgnoreCase) ? "tag" : "branch";
            gitRef = segments[4];
            pathStart = 5;
        }
        else
        {
            gitRef = segments[2];
            pathStart = 3;
        }

        if (pathStart >= segments.Length)
            return null;

        var filePath = string.Join('/', segments.Skip(pathStart));
        return $"https://{UpdateCheck.MirrorHost}/{UpdateCheck.MirrorRepository}/raw/{refKind}/{gitRef}/{filePath}";
    }

    /// <summary>
    /// Загружает актуальный каталог с GitHub (с автоматическим откатом на jsDelivr и через
    /// работающий туннель <paramref name="tunnelProvider"/>); при сбое сети использует кэш
    /// или локальную копию из папки установки.
    /// </summary>
    public static Task<ModsCatalogResult> FetchAsync(
        CancellationToken cancellationToken,
        string? url = null,
        string? cachePath = null,
        string? localPath = null,
        HttpClient? httpClient = null,
        Func<IWebProxy?>? tunnelProvider = null) =>
        FetchCoreAsync(
            cancellationToken,
            url,
            cachePath,
            localPath,
            clientFactory: proxy => proxy is null ? (httpClient ?? SharedHttp) : CreateHttpClient(proxy),
            ownsClient: proxy => proxy is not null,
            tunnelProvider: httpClient is null ? tunnelProvider : null);

    internal static async Task<ModsCatalogResult> FetchCoreAsync(
        CancellationToken cancellationToken,
        string? url,
        string? cachePath,
        string? localPath,
        Func<IWebProxy?, HttpClient> clientFactory,
        Func<IWebProxy?, bool> ownsClient,
        Func<IWebProxy?>? tunnelProvider)
    {
        var remoteUrl = url ?? CatalogUrl;
        var cache = cachePath ?? CachePath;
        var local = localPath ?? LocalPath;

        var candidates = new List<string> { remoteUrl };
        if (TryBuildJsDelivrMirror(remoteUrl) is { } mirror
            && !candidates.Contains(mirror, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add(mirror);
        }

        if (TryBuildCodebergMirror(remoteUrl) is { } codeberg
            && !candidates.Contains(codeberg, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add(codeberg);
        }

        string? networkError = null;

        // 1. Сначала пробуем напрямую (GitHub -> jsDelivr).
        var (directResult, directError) = await TryFetchCandidatesAsync(
            candidates, proxy: null, clientFactory, ownsClient, cache, cancellationToken).ConfigureAwait(false);

        if (directResult is not null)
            return directResult;

        networkError = directError;

        // 2. Если напрямую не дотянулись и поднят туннель — повторяем через health-in.
        var tunnel = UpdateCheck.SafeResolveTunnel(tunnelProvider);
        if (tunnel is not null)
        {
            var (tunnelResult, tunnelError) = await TryFetchCandidatesAsync(
                candidates, tunnel, clientFactory, ownsClient, cache, cancellationToken).ConfigureAwait(false);

            if (tunnelResult is not null)
                return tunnelResult;

            networkError = tunnelError ?? networkError;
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

    private static async Task<(ModsCatalogResult? Result, string? Error)> TryFetchCandidatesAsync(
        IReadOnlyList<string> candidates,
        IWebProxy? proxy,
        Func<IWebProxy?, HttpClient> clientFactory,
        Func<IWebProxy?, bool> ownsClient,
        string cache,
        CancellationToken cancellationToken)
    {
        var client = clientFactory(proxy);
        bool dispose = ownsClient(proxy);
        string? lastError = null;

        try
        {
            foreach (var candidateUrl in candidates)
            {
                try
                {
                    using var response = await ModInstaller.SendWithSafeRedirectsAsync(
                        client,
                        candidateUrl,
                        HttpCompletionOption.ResponseContentRead,
                        enforceHttpsAndPublic: true,
                        stallTimeout: null,
                        cancellationToken).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (!TryParse(json, out var parsed))
                        throw new InvalidDataException("Ответ сервера не содержит корректный каталог модов (format=1).");

                    TryWriteCache(cache, json);
                    return (new ModsCatalogResult(parsed, ModCatalogSource.Online), null);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.GetBaseException().Message;
                }
            }

            return (null, lastError);
        }
        finally
        {
            if (dispose)
                client.Dispose();
        }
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
    public static IReadOnlyList<CatalogMod> Parse(string json) =>
        TryParse(json, out var mods) ? mods : [];

    internal static bool TryParse(string json, out IReadOnlyList<CatalogMod> mods)
    {
        mods = [];
        var doc = JsonSerializer.Deserialize<CatalogDocument>(json, ModManifest.JsonOptions);

        if (doc is null || doc.Format != 1 || doc.Mods is null)
            return false;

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
                || raw.ApiVersion <= 0
                || !ModManifest.IsValidMinAppVersion(raw.MinAppVersion))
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

            var mirrors = raw.MirrorUrls?
                .Select(ModManifest.SafeHttpsUrl)
                .Where(u => u is not null && !string.Equals(u, downloadUrl, StringComparison.OrdinalIgnoreCase))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList() ?? [];

            list.Add(new CatalogMod
            {
                Id = id,
                Name = raw.Name.Trim(),
                Author = raw.Author.Trim(),
                Trust = trust,
                Version = raw.Version.Trim(),
                ApiVersion = raw.ApiVersion,
                MinAppVersion = ModManifest.FormatMinAppVersion(raw.MinAppVersion),
                Description = raw.Description?.Trim() ?? string.Empty,
                DownloadUrl = downloadUrl,
                MirrorUrls = mirrors,
                Size = Math.Max(0, raw.Size),
                Sha256 = sha256,
                SourceUrl = ModManifest.SafeHttpsUrl(raw.SourceUrl),
                Icon = string.IsNullOrWhiteSpace(raw.Icon) ? null : raw.Icon.Trim(),
            });
        }

        // Авторские моды всегда выше одобренных, внутри группы — по названию.
        mods = list
            .OrderByDescending(m => m.Trust)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return true;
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
            AtomicFile.WriteAllText(Path.GetFullPath(path), json);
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

        [JsonPropertyName("minAppVersion")]
        public string? MinAppVersion { get; init; }

        [JsonPropertyName("description")]
        public string? Description { get; init; }

        [JsonPropertyName("downloadUrl")]
        public string? DownloadUrl { get; init; }

        [JsonPropertyName("mirrorUrls")]
        public List<string>? MirrorUrls { get; init; }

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

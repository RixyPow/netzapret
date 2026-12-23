using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NetZapret.Installer.Logic
{
    /// <summary>Сведения о последнем стабильном выпуске NetZapret (с GitHub или зеркала Codeberg).</summary>
    public sealed class LatestRelease
    {
        public string Tag { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string ArchiveName { get; set; } = string.Empty;
        public string ArchiveUrl { get; set; } = string.Empty;
        public List<string> FallbackArchiveUrls { get; set; } = new List<string>();
        public long ArchiveSize { get; set; }
        public string? Sha256 { get; set; }
        public string HtmlUrl { get; set; } = string.Empty;
        public string Source { get; set; } = "GitHub";
    }

    /// <summary>
    /// Узнаёт актуальный стабильный выпуск NetZapret: сначала с GitHub (REST API,
    /// затем 302-редирект <c>/releases/latest</c> без API-лимита), а при отказе GitHub —
    /// с зеркала Codeberg (Forgejo API, затем 303-редирект).
    /// </summary>
    public static class ReleaseResolver
    {
        public const string Repository = "RixyPow/netzapret";
        public const string MirrorHost = "codeberg.org";
        public const string MirrorRepository = "RixyPow/netzapret";
        public const string UserAgent = "NetZapret-Setup/1.0";

        public static string BuildGitHubArchiveUrl(string tag, string archiveName)
        {
            return $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(archiveName)}";
        }

        public static string BuildCodebergArchiveUrl(string tag, string archiveName)
        {
            return $"https://{MirrorHost}/{MirrorRepository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(archiveName)}";
        }

        private static readonly Regex Sha256Hex = new Regex(
            @"\b([0-9a-fA-F]{64})\b",
            RegexOptions.Compiled);

        private static readonly Regex TagFromUrl = new Regex(
            @"/releases/tag/([^/?#\s]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SafeVersionPattern = new Regex(
            @"^\d+\.\d+(?:\.\d+)?(?:\.\d+)?(?:-[0-9A-Za-z.-]+)?$",
            RegexOptions.Compiled);

        private const int MaxRedirects = 5;

        /// <summary>Запрашивает последний стабильный релиз и ссылку на архив.</summary>
        public static async Task<LatestRelease> ResolveAsync(CancellationToken cancellationToken)
        {
            using var apiHttp = CreateHttpClient(allowAutoRedirect: false, timeoutSeconds: 15);
            using var noRedirect = CreateHttpClient(allowAutoRedirect: false, timeoutSeconds: 15);
            return await ResolveCoreAsync(apiHttp, noRedirect, cancellationToken).ConfigureAwait(false);
        }

        internal static async Task<LatestRelease> ResolveCoreAsync(
            HttpClient apiHttp,
            HttpClient noRedirect,
            CancellationToken cancellationToken)
        {
            // 1. Основной путь — GitHub REST API.
            var viaGitHubApi = await TryResolveViaApiAsync(
                apiHttp,
                $"https://api.github.com/repos/{Repository}/releases/latest",
                source: "GitHub",
                acceptHeader: "application/vnd.github+json",
                cancellationToken).ConfigureAwait(false);
            if (viaGitHubApi != null)
                return viaGitHubApi;

            // 2. Резерв без api.github.com — 302-редирект github.com/.../releases/latest.
            var viaGitHubRedirect = await TryResolveViaRedirectAsync(
                apiHttp,
                noRedirect,
                host: "github.com",
                repo: Repository,
                source: "GitHub",
                cancellationToken).ConfigureAwait(false);
            if (viaGitHubRedirect != null)
                return viaGitHubRedirect;

            // 3. Зеркало Codeberg REST API (обращение только если GitHub не ответил).
            var viaCodebergApi = await TryResolveViaApiAsync(
                apiHttp,
                $"https://{MirrorHost}/api/v1/repos/{MirrorRepository}/releases/latest",
                source: "Codeberg",
                acceptHeader: "application/json",
                cancellationToken).ConfigureAwait(false);
            if (viaCodebergApi != null)
                return viaCodebergApi;

            // 4. Резерв на Codeberg без API — 303-редирект /releases/latest.
            var viaCodebergRedirect = await TryResolveViaRedirectAsync(
                apiHttp,
                noRedirect,
                host: MirrorHost,
                repo: MirrorRepository,
                source: "Codeberg",
                cancellationToken).ConfigureAwait(false);
            if (viaCodebergRedirect != null)
                return viaCodebergRedirect;

            throw new InvalidOperationException(
                "Не удалось получить список релизов ни с GitHub, ни с зеркала Codeberg. Проверьте интернет-соединение или скачайте архив .zip в Telegram (@netzapret23) и выберите его вручную.");
        }

        private static async Task<LatestRelease?> TryResolveViaApiAsync(
            HttpClient http,
            string url,
            string source,
            string acceptHeader,
            CancellationToken cancellationToken)
        {
            try
            {
                using var response = await SendSafeHttpsAsync(http, url, acceptHeader, cancellationToken)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var parsed = ParseApiJson(json, source);
                    if (parsed != null)
                        return parsed;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Переходим к следующему источнику.
            }

            return null;
        }

        private static async Task<HttpResponseMessage> SendSafeHttpsAsync(
            HttpClient http,
            string url,
            string? acceptHeader,
            CancellationToken cancellationToken)
        {
            var current = new Uri(url, UriKind.Absolute);
            if (!IsSafeExternalHttpsUri(current))
                throw new InvalidDataException("Допускаются только внешние адреса HTTPS.");

            var expectedHost = current.IdnHost;

            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, current);
                if (!string.IsNullOrEmpty(acceptHeader))
                    req.Headers.TryAddWithoutValidation("Accept", acceptHeader);

                var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);

                int code = (int)resp.StatusCode;
                if ((code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                    && resp.Headers.Location != null)
                {
                    if (hop == MaxRedirects)
                    {
                        resp.Dispose();
                        throw new HttpRequestException("Слишком много перенаправлений.");
                    }

                    var next = resp.Headers.Location.IsAbsoluteUri
                        ? resp.Headers.Location
                        : new Uri(current, resp.Headers.Location);
                    resp.Dispose();

                    // Запросы API и страницы тега релизов не имеют права уходить на сторонний домен.
                    if (!IsSafeExternalHttpsUri(next)
                        || !string.Equals(next.IdnHost, expectedHost, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("Перенаправление на небезопасный или сторонний адрес запрещено.");
                    }

                    current = next;
                    continue;
                }

                if (resp.RequestMessage?.RequestUri is { } finalUri
                    && (!IsSafeExternalHttpsUri(finalUri)
                        || !string.Equals(finalUri.IdnHost, expectedHost, StringComparison.OrdinalIgnoreCase)))
                {
                    resp.Dispose();
                    throw new InvalidDataException("Перенаправление на небезопасный или сторонний адрес запрещено.");
                }

                return resp;
            }

            throw new HttpRequestException("Слишком много перенаправлений.");
        }

        internal static bool IsSafeExternalHttpsUri(Uri uri)
        {
            if (uri.Scheme != Uri.UriSchemeHttps)
                return false;

            return IsPublicHost(uri);
        }

        internal static bool IsPublicHost(Uri uri)
        {
            var host = uri.IdnHost;
            if (string.IsNullOrWhiteSpace(host))
                return false;

            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (IPAddress.TryParse(host, out var ip))
            {
                if (ip.IsIPv4MappedToIPv6)
                    ip = ip.MapToIPv4();

                if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
                    return false;

                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    var b = ip.GetAddressBytes();
                    if (b[0] == 0 || b[0] == 10 || b[0] == 127
                        || (b[0] == 100 && (b[1] & 0xC0) == 64)
                        || (b[0] == 169 && b[1] == 254)
                        || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                        || (b[0] == 192 && b[1] == 168)
                        || b[0] >= 224)
                    {
                        return false;
                    }
                }
                else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                {
                    var b = ip.GetAddressBytes();
                    if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (b[0] & 0xFE) == 0xFC)
                        return false;
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Резервный способ без обращения к REST API: узнаёт тег по 302/303-редиректу
        /// страницы <c>/releases/latest</c> и пробует вытащить SHA-256 со страницы тега.
        /// </summary>
        private static async Task<LatestRelease?> TryResolveViaRedirectAsync(
            HttpClient pageHttp,
            HttpClient noRedirect,
            string host,
            string repo,
            string source,
            CancellationToken cancellationToken)
        {
            string? tag = null;
            try
            {
                var latestUri = new Uri($"https://{host}/{repo}/releases/latest", UriKind.Absolute);
                using var resp = await noRedirect.GetAsync(
                    latestUri,
                    cancellationToken).ConfigureAwait(false);

                var location = resp.Headers.Location;
                if (location != null)
                {
                    var resolved = location.IsAbsoluteUri
                        ? location
                        : new Uri(latestUri, location);

                    if (resolved.Scheme == Uri.UriSchemeHttps
                        && string.Equals(resolved.Host, host, StringComparison.OrdinalIgnoreCase)
                        && resolved.AbsolutePath.StartsWith($"/{repo}/releases/tag/", StringComparison.OrdinalIgnoreCase))
                    {
                        var m = TagFromUrl.Match(resolved.AbsolutePath);
                        if (m.Success)
                            tag = Uri.UnescapeDataString(m.Groups[1].Value);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(tag))
                return null;

            var version = tag!.TrimStart('v', 'V');
            if (!SafeVersionPattern.IsMatch(version))
                return null;

            var archiveName = $"NetZapret-{version}.zip";
            var archiveUrl = $"https://{host}/{repo}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(archiveName)}";
            var htmlUrl = $"https://{host}/{repo}/releases/tag/{Uri.EscapeDataString(tag)}";

            string? sha256 = null;
            try
            {
                using var pageResp = await SendSafeHttpsAsync(pageHttp, htmlUrl, acceptHeader: null, cancellationToken)
                    .ConfigureAwait(false);
                if (pageResp.IsSuccessStatusCode)
                {
                    var html = await pageResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    sha256 = ExtractSha256FromText(html, archiveName);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Не критично: если страница тега не отдалась, архив всё равно проверим по структуре.
            }

            bool isCodeberg = string.Equals(source, "Codeberg", StringComparison.OrdinalIgnoreCase);
            var fallbacks = new List<string>
            {
                isCodeberg ? BuildGitHubArchiveUrl(tag, archiveName) : BuildCodebergArchiveUrl(tag, archiveName),
            };

            return new LatestRelease
            {
                Tag = tag,
                Version = version,
                ArchiveName = archiveName,
                ArchiveUrl = archiveUrl,
                FallbackArchiveUrls = fallbacks,
                ArchiveSize = 0,
                Sha256 = sha256,
                HtmlUrl = htmlUrl,
                Source = isCodeberg ? "Codeberg" : "GitHub",
            };
        }

        /// <summary>Разбирает JSON-ответ GitHub или Codeberg <c>/releases/latest</c>.</summary>
        public static LatestRelease? ParseApiJson(string json)
        {
            return ParseApiJson(json, "GitHub");
        }

        /// <summary>Разбирает JSON-ответ GitHub или Codeberg <c>/releases/latest</c> с указанием площадки.</summary>
        public static LatestRelease? ParseApiJson(string json, string source)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            GitHubReleaseDto? dto;
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                var serializer = new DataContractJsonSerializer(typeof(GitHubReleaseDto));
                dto = serializer.ReadObject(ms) as GitHubReleaseDto;
            }

            if (dto == null || dto.Draft || dto.Prerelease || string.IsNullOrWhiteSpace(dto.TagName) || dto.Assets == null)
                return null;

            GitHubAssetDto? chosen = null;
            foreach (var asset in dto.Assets)
            {
                if (asset == null || string.IsNullOrWhiteSpace(asset.Name))
                    continue;

                if (asset.Name!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    && asset.Name.StartsWith("NetZapret", StringComparison.OrdinalIgnoreCase))
                {
                    chosen = asset;
                    break;
                }
            }

            if (chosen == null || string.IsNullOrWhiteSpace(chosen.BrowserDownloadUrl))
                return null;

            if (!IsHttpsUrl(chosen.BrowserDownloadUrl!))
                return null;

            var tag = dto.TagName!;
            bool isCodeberg = string.Equals(source, "Codeberg", StringComparison.OrdinalIgnoreCase);
            var host = isCodeberg ? MirrorHost : "github.com";
            var repo = isCodeberg ? MirrorRepository : Repository;
            var expectedPrefix = $"https://{host}/{repo}/";
            var htmlUrl = !string.IsNullOrWhiteSpace(dto.HtmlUrl)
                && dto.HtmlUrl!.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)
                ? dto.HtmlUrl!
                : $"https://{host}/{repo}/releases/tag/{Uri.EscapeDataString(tag)}";

            var archiveName = chosen.Name!;
            var sha256 = NormalizeDigest(chosen.Digest)
                ?? ExtractSha256FromText(dto.Body, archiveName);

            var fallbacks = new List<string>
            {
                isCodeberg ? BuildGitHubArchiveUrl(tag, archiveName) : BuildCodebergArchiveUrl(tag, archiveName),
            };

            return new LatestRelease
            {
                Tag = tag,
                Version = tag.TrimStart('v', 'V'),
                ArchiveName = archiveName,
                ArchiveUrl = chosen.BrowserDownloadUrl!,
                FallbackArchiveUrls = fallbacks,
                ArchiveSize = chosen.Size,
                Sha256 = sha256,
                HtmlUrl = htmlUrl,
                Source = isCodeberg ? "Codeberg" : "GitHub",
            };
        }

        [DataContract]
        private sealed class GitHubReleaseDto
        {
            [DataMember(Name = "tag_name")]
            public string? TagName { get; set; }

            [DataMember(Name = "html_url")]
            public string? HtmlUrl { get; set; }

            [DataMember(Name = "body")]
            public string? Body { get; set; }

            [DataMember(Name = "draft")]
            public bool Draft { get; set; }

            [DataMember(Name = "prerelease")]
            public bool Prerelease { get; set; }

            [DataMember(Name = "assets")]
            public List<GitHubAssetDto>? Assets { get; set; }
        }

        [DataContract]
        private sealed class GitHubAssetDto
        {
            [DataMember(Name = "name")]
            public string? Name { get; set; }

            [DataMember(Name = "size")]
            public long Size { get; set; }

            [DataMember(Name = "digest")]
            public string? Digest { get; set; }

            [DataMember(Name = "browser_download_url")]
            public string? BrowserDownloadUrl { get; set; }
        }

        /// <summary>
        /// Извлекает SHA-256 архива из текста примечаний к выпуску (или HTML страницы релиза),
        /// где в подвале указана строка вида <c>NetZapret-1.9.1.zip   &lt;64 hex&gt;</c>.
        /// </summary>
        public static string? ExtractSha256FromText(string? text, string archiveName)
        {
            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(archiveName))
                return null;

            int idx = text!.IndexOf(archiveName, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                int start = idx + archiveName.Length;
                int len = Math.Min(120, text.Length - start);
                if (len > 0)
                {
                    var slice = text.Substring(start, len);
                    var m = Sha256Hex.Match(slice);
                    if (m.Success)
                        return m.Groups[1].Value.ToLowerInvariant();
                }

                idx = text.IndexOf(archiveName, start, StringComparison.OrdinalIgnoreCase);
            }

            return null;
        }

        public static string? NormalizeDigest(string? digest)
        {
            if (string.IsNullOrWhiteSpace(digest))
                return null;

            var trimmed = digest!.Trim();
            if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring("sha256:".Length).Trim();

            return trimmed.Length == 64 && Sha256Hex.IsMatch(trimmed)
                ? trimmed.ToLowerInvariant()
                : null;
        }

        public static bool IsHttpsUrl(string? url)
        {
            return !string.IsNullOrWhiteSpace(url)
                && Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps;
        }

        internal static HttpClient CreateHttpClient(bool allowAutoRedirect, int timeoutSeconds)
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = allowAutoRedirect,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };

            var http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                MaxResponseContentBufferSize = 4 * 1024 * 1024,
            };

            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            return http;
        }
    }
}

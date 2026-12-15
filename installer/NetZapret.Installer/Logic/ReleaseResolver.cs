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
    /// <summary>Сведения о последнем стабильном выпуске NetZapret на GitHub.</summary>
    public sealed class LatestRelease
    {
        public string Tag { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string ArchiveName { get; set; } = string.Empty;
        public string ArchiveUrl { get; set; } = string.Empty;
        public long ArchiveSize { get; set; }
        public string? Sha256 { get; set; }
        public string HtmlUrl { get; set; } = string.Empty;
    }

    /// <summary>
    /// Узнаёт актуальный стабильный выпуск NetZapret с GitHub.
    /// Основной путь — REST API; при 403 rate-limit (частый случай на общих IP операторов)
    /// автоматически переключается на разбор 302-редиректа <c>/releases/latest</c>.
    /// </summary>
    public static class ReleaseResolver
    {
        public const string Repository = "RixyPow/netzapret";
        public const string UserAgent = "NetZapret-Setup/1.0";

        private static readonly Regex Sha256Hex = new Regex(
            @"\b([0-9a-fA-F]{64})\b",
            RegexOptions.Compiled);

        private static readonly Regex TagFromUrl = new Regex(
            @"/releases/tag/([^/?#\s]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Запрашивает последний стабильный релиз и ссылку на архив.</summary>
        public static async Task<LatestRelease> ResolveAsync(CancellationToken cancellationToken)
        {
            using var apiHttp = CreateHttpClient(allowAutoRedirect: true, timeoutSeconds: 15);
            try
            {
                using var response = await apiHttp.GetAsync(
                    $"https://api.github.com/repos/{Repository}/releases/latest",
                    cancellationToken).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var parsed = ParseApiJson(json);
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
                // Переходим на резервный путь без API-лимита.
            }

            return await ResolveViaRedirectAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Резервный способ без обращения к api.github.com: узнаёт тег по 302-редиректу
        /// страницы <c>/releases/latest</c> и пробует вытащить SHA-256 со страницы тега.
        /// </summary>
        private static async Task<LatestRelease> ResolveViaRedirectAsync(CancellationToken cancellationToken)
        {
            string? tag = null;
            using (var noRedirect = CreateHttpClient(allowAutoRedirect: false, timeoutSeconds: 15))
            {
                using var resp = await noRedirect.GetAsync(
                    $"https://github.com/{Repository}/releases/latest",
                    cancellationToken).ConfigureAwait(false);

                var location = resp.Headers.Location?.ToString();
                if (!string.IsNullOrWhiteSpace(location))
                {
                    var m = TagFromUrl.Match(location);
                    if (m.Success)
                        tag = Uri.UnescapeDataString(m.Groups[1].Value);
                }
            }

            if (string.IsNullOrWhiteSpace(tag))
            {
                throw new InvalidOperationException(
                    "Не удалось получить список релизов с GitHub. Проверьте интернет-соединение или выберите уже скачанный .zip вручную.");
            }

            var version = tag!.TrimStart('v', 'V');
            var archiveName = $"NetZapret-{version}.zip";
            var archiveUrl = $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(archiveName)}";
            var htmlUrl = $"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(tag)}";

            string? sha256 = null;
            try
            {
                using var pageHttp = CreateHttpClient(allowAutoRedirect: true, timeoutSeconds: 15);
                var html = await pageHttp.GetStringAsync(htmlUrl).ConfigureAwait(false);
                sha256 = ExtractSha256FromText(html, archiveName);
            }
            catch
            {
                // Не критично: если страница тега не отдалась, архив всё равно проверим по структуре.
            }

            return new LatestRelease
            {
                Tag = tag,
                Version = version,
                ArchiveName = archiveName,
                ArchiveUrl = archiveUrl,
                ArchiveSize = 0,
                Sha256 = sha256,
                HtmlUrl = htmlUrl,
            };
        }

        /// <summary>Разбирает JSON-ответ GitHub <c>/releases/latest</c>.</summary>
        public static LatestRelease? ParseApiJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            GitHubReleaseDto? dto;
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                var serializer = new DataContractJsonSerializer(typeof(GitHubReleaseDto));
                dto = serializer.ReadObject(ms) as GitHubReleaseDto;
            }

            if (dto == null || string.IsNullOrWhiteSpace(dto.TagName) || dto.Assets == null)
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
            var expectedPrefix = $"https://github.com/{Repository}/";
            var htmlUrl = !string.IsNullOrWhiteSpace(dto.HtmlUrl)
                && dto.HtmlUrl!.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)
                ? dto.HtmlUrl!
                : $"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(tag)}";

            var archiveName = chosen.Name!;
            var sha256 = NormalizeDigest(chosen.Digest)
                ?? ExtractSha256FromText(dto.Body, archiveName);

            return new LatestRelease
            {
                Tag = tag,
                Version = tag.TrimStart('v', 'V'),
                ArchiveName = archiveName,
                ArchiveUrl = chosen.BrowserDownloadUrl!,
                ArchiveSize = chosen.Size,
                Sha256 = sha256,
                HtmlUrl = htmlUrl,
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
            };

            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            return http;
        }
    }
}

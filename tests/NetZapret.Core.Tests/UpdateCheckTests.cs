using System.Net;
using System.Text;
using NetZapret.Core.Updates;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Сравнение версий.
/// </summary>
/// <remarks>
/// Сеть здесь не участвует: запрос к GitHub проверяется живым запуском,
/// а разбор номера — вот этим. Ошибка тут дороже, чем кажется: неверное
/// сравнение либо не покажет вышедшую починку, либо предложит откат.
/// </remarks>
public class UpdateCheckTests
{
    [Theory]
    [InlineData("0.3.2", "0.3.1", true)]
    [InlineData("0.4.0", "0.3.9", true)]
    [InlineData("1.0.0", "0.9.9", true)]
    [InlineData("0.3.1", "0.3.1", false)]
    [InlineData("0.3.0", "0.3.1", false)]
    public void ComparesByNumber(string candidate, string current, bool expected)
    {
        Assert.Equal(expected, UpdateCheck.IsNewer(candidate, current));
    }

    /// <summary>Числами, а не строками.</summary>
    /// <remarks>
    /// Как строка «0.10.0» меньше «0.9.0», и посимвольное сравнение спрятало бы
    /// от человека десятый выпуск подряд — ровно тогда, когда накопится больше
    /// всего починок.
    /// </remarks>
    /// <summary>Предварительные версии (19.10, 1.0.0-pre.1) — по SemVer.</summary>
    [Theory]
    [InlineData("1.0.0", "1.0.0-pre.1", true)]
    [InlineData("1.0.0-pre.1", "1.0.0", false)]
    [InlineData("1.0.0-pre.2", "1.0.0-pre.1", true)]
    [InlineData("1.0.0-pre.10", "1.0.0-pre.9", true)]
    [InlineData("1.0.0-pre.1", "0.17.1", true)]
    [InlineData("v1.0.0-pre.1", "1.0.0-pre.1", false)]
    [InlineData("1.0.1", "1.0.0-pre.1+abc123", true)]
    [InlineData("1.0.0-rc.1", "1.0.0-pre.3", true)]
    public void PrereleasesCompareLikeSemVer(string candidate, string current, bool expected)
    {
        Assert.Equal(expected, UpdateCheck.IsNewer(candidate, current));
    }

    [Fact]
    public void TheOrderPutsTheFinalAfterItsPrereleases()
    {
        string[] sorted = ["1.0.0", "0.17.1", "1.0.0-pre.2", "1.0.0-pre.1"];

        Assert.Equal(["0.17.1", "1.0.0-pre.1", "1.0.0-pre.2", "1.0.0"], sorted.Order(UpdateCheck.Order));
    }

    [Fact]
    public void TenIsNewerThanNine()
    {
        Assert.True(UpdateCheck.IsNewer("0.10.0", "0.9.0"));
        Assert.False(UpdateCheck.IsNewer("0.9.0", "0.10.0"));
    }

    [Fact]
    public void LeadingVeeIsAccepted()
    {
        Assert.True(UpdateCheck.IsNewer("v0.3.2", "0.3.1"));
        Assert.True(UpdateCheck.IsNewer("0.3.2", "v0.3.1"));
    }

    /// <summary>Мусор не считается новее.</summary>
    /// <remarks>
    /// Ошибиться в эту сторону безопаснее: не показать обновление досадно,
    /// а предложить установить неизвестно что — уже опасно.
    /// </remarks>
    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("не версия")]
    public void UnparsableIsNotNewer(string candidate)
    {
        Assert.False(UpdateCheck.IsNewer(candidate, "0.3.1"));
    }

    /// <summary>Настройки и правила не перезаписываются обновлением.</summary>
    /// <remarks>
    /// Перечислены поимённо, а не оставлены на усмотрение сборщика архива:
    /// обновление, стирающее подписку, хуже отсутствия обновления, и связывать
    /// два сценария молчаливым уговором значит однажды его нарушить.
    /// </remarks>
    [Fact]
    public void SettingsAreNeverOverwritten()
    {
        var names = UpdateInstaller.Preserved.Select(Path.GetFileName).ToList();

        Assert.Contains("netzapret.json", names);
        Assert.Contains("rules.user.yaml", names);
        Assert.Contains("addresses.yaml", names);

        // Каталог адресов забыли при его появлении, и обновление стёрло бы
        // ровно тот файл, в который мы сами зовём дописывать найденные
        // рабочие адреса. Здесь он назван поимённо по той же причине,
        // что и остальные: список должен меняться осознанно.
        Assert.Contains("catalog.yaml", names);
    }

    /// <summary>Каждый сохраняемый файл лежит в config.</summary>
    /// <remarks>
    /// Обновление заменяет всё, кроме перечисленного, и путь вне config
    /// означал бы, что мы обходим стороной часть самой программы.
    /// </remarks>
    [Fact]
    public void PreservedFilesAllLiveInConfig()
    {
        Assert.All(
            UpdateInstaller.Preserved,
            path => Assert.Equal("config", Path.GetDirectoryName(path)));
    }

    [Fact]
    public async Task LatestFallsBackToRedirectWhenApiFails()
    {
        var expectedSha = new string('c', 64);

        using var handler = new RouteStubHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.Forbidden);

            if (url.EndsWith("/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Redirect);
                resp.Headers.Location = new Uri("https://github.com/RixyPow/netzapret/releases/tag/v1.12.0");
                return resp;
            }

            if (url.EndsWith("/releases/tag/v1.12.0", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"NetZapret-1.12.0.zip   {expectedSha}", Encoding.UTF8),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new HttpClient(handler);
        var release = await UpdateCheck.LatestCoreAsync(
            (_, _) => client,
            ownsClient: _ => false,
            tunnelProvider: null,
            CancellationToken.None);

        Assert.NotNull(release);
        Assert.Equal("1.12.0", release.Version);
        Assert.Equal("v1.12.0", release.Tag);
        Assert.Equal("https://github.com/RixyPow/netzapret/releases/download/v1.12.0/NetZapret-1.12.0.zip", release.ArchiveUrl);
        Assert.Equal(expectedSha, release.ArchiveSha256);
    }

    [Fact]
    public async Task LatestFallsBackToTunnelWhenDirectFails()
    {
        var apiJson = """
        {
          "tag_name": "v1.12.1",
          "body": "Примечания",
          "assets": [
            {
              "name": "NetZapret-1.12.1.zip",
              "size": 123456,
              "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "browser_download_url": "https://github.com/RixyPow/netzapret/releases/download/v1.12.1/NetZapret-1.12.1.zip"
            }
          ]
        }
        """;

        using var directClient = new HttpClient(new RouteStubHandler(_ => throw new HttpRequestException("blocked")));
        using var tunnelClient = new HttpClient(new RouteStubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(apiJson, Encoding.UTF8, "application/json"),
        }));

        bool tunnelRequested = false;
        var release = await UpdateCheck.LatestCoreAsync(
            (proxy, _) => proxy is null ? directClient : tunnelClient,
            ownsClient: _ => false,
            tunnelProvider: () =>
            {
                tunnelRequested = true;
                return new WebProxy("http://127.0.0.1:10808");
            },
            CancellationToken.None);

        Assert.True(tunnelRequested);
        Assert.NotNull(release);
        Assert.Equal("1.12.1", release.Version);
        Assert.Equal(123456, release.ArchiveSize);
    }

    [Fact]
    public async Task ReleasesAndStatsFallBackToTunnelWhenDirectFails()
    {
        var releasesJson = """
        [
          {
            "tag_name": "v1.11.0",
            "draft": false,
            "prerelease": false,
            "assets": [
              {
                "name": "NetZapret-1.11.0.zip",
                "size": 1000,
                "download_count": 42,
                "browser_download_url": "https://github.com/RixyPow/netzapret/releases/download/v1.11.0/NetZapret-1.11.0.zip"
              }
            ]
          }
        ]
        """;

        using var directClient = new HttpClient(new RouteStubHandler(_ => throw new HttpRequestException("blocked")));
        using var tunnelClient = new HttpClient(new RouteStubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(releasesJson, Encoding.UTF8, "application/json"),
        }));

        Func<IWebProxy?> tunnel = () => new WebProxy("http://127.0.0.1:10808");

        var releases = await UpdateCheck.ReleasesCoreAsync(
            proxy => proxy is null ? directClient : tunnelClient,
            ownsClient: _ => false,
            tunnel,
            CancellationToken.None);

        Assert.Single(releases);
        Assert.Equal("1.11.0", releases[0].Version);

        var total = await DownloadStats.TotalCoreAsync(
            proxy => proxy is null ? directClient : tunnelClient,
            ownsClient: _ => false,
            tunnel,
            CancellationToken.None);

        Assert.Equal(42, total);
    }

    [Fact]
    public async Task LatestFallsBackToCodebergApiWhenGitHubFails()
    {
        var expectedSha = new string('d', 64);
        var codebergJson = $$"""
        {
          "tag_name": "v1.12.0",
          "html_url": "https://codeberg.org/RixyPow/netzapret/releases/tag/v1.12.0",
          "body": "## Чем это собрано\nNetZapret-1.12.0.zip   {{expectedSha}}",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "NetZapret-1.12.0.zip",
              "size": 120000000,
              "browser_download_url": "https://codeberg.org/RixyPow/netzapret/releases/download/v1.12.0/NetZapret-1.12.0.zip"
            }
          ]
        }
        """;

        using var handler = new RouteStubHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("github.com", StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("github blocked");

            if (url.StartsWith("https://codeberg.org/api/v1/repos/RixyPow/netzapret/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(codebergJson, Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new HttpClient(handler);
        var release = await UpdateCheck.LatestCoreAsync(
            (_, _) => client,
            ownsClient: _ => false,
            tunnelProvider: null,
            CancellationToken.None);

        Assert.NotNull(release);
        Assert.Equal("1.12.0", release.Version);
        Assert.Equal("Codeberg", release.Source);
        Assert.Equal(expectedSha, release.ArchiveSha256);
        Assert.Equal("https://codeberg.org/RixyPow/netzapret/releases/download/v1.12.0/NetZapret-1.12.0.zip", release.ArchiveUrl);
        Assert.Equal("https://codeberg.org/RixyPow/netzapret/releases/tag/v1.12.0", UpdateNotice.PageOf(release));
        Assert.Contains("https://github.com/RixyPow/netzapret/releases/download/v1.12.0/NetZapret-1.12.0.zip", release.FallbackArchiveUrls);
    }

    [Fact]
    public async Task LatestFallsBackToCodebergRedirectWhenCodebergApiFails()
    {
        var expectedSha = new string('e', 64);

        using var handler = new RouteStubHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("github.com", StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("github blocked");

            if (url.Contains("/api/v1/", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);

            if (url.Equals("https://codeberg.org/RixyPow/netzapret/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.SeeOther);
                resp.Headers.Location = new Uri("https://codeberg.org/RixyPow/netzapret/releases/tag/v1.12.0");
                return resp;
            }

            if (url.Equals("https://codeberg.org/RixyPow/netzapret/releases/tag/v1.12.0", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"NetZapret-1.12.0.zip   {expectedSha}", Encoding.UTF8),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new HttpClient(handler);
        var release = await UpdateCheck.LatestCoreAsync(
            (_, _) => client,
            ownsClient: _ => false,
            tunnelProvider: null,
            CancellationToken.None);

        Assert.NotNull(release);
        Assert.Equal("1.12.0", release.Version);
        Assert.Equal("Codeberg", release.Source);
        Assert.Equal(expectedSha, release.ArchiveSha256);
        Assert.Equal("https://codeberg.org/RixyPow/netzapret/releases/download/v1.12.0/NetZapret-1.12.0.zip", release.ArchiveUrl);
    }

    [Fact]
    public async Task LatestDoesNotTouchCodebergWhenGitHubSucceeds()
    {
        bool touchedCodeberg = false;
        var apiJson = """
        {
          "tag_name": "v1.12.0",
          "body": "Примечания",
          "assets": [
            {
              "name": "NetZapret-1.12.0.zip",
              "size": 1000,
              "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "browser_download_url": "https://github.com/RixyPow/netzapret/releases/download/v1.12.0/NetZapret-1.12.0.zip"
            }
          ]
        }
        """;

        using var handler = new RouteStubHandler(req =>
        {
            if (req.RequestUri!.Host.Contains("codeberg", StringComparison.OrdinalIgnoreCase))
                touchedCodeberg = true;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(apiJson, Encoding.UTF8, "application/json"),
            };
        });

        using var client = new HttpClient(handler);
        var release = await UpdateCheck.LatestCoreAsync(
            (_, _) => client,
            ownsClient: _ => false,
            tunnelProvider: null,
            CancellationToken.None);

        Assert.NotNull(release);
        Assert.False(touchedCodeberg);
        Assert.Equal("GitHub", release.Source);
        Assert.Contains("https://codeberg.org/RixyPow/netzapret/releases/download/v1.12.0/NetZapret-1.12.0.zip", release.FallbackArchiveUrls);
    }

    [Fact]
    public async Task ReleasesFallsBackToCodebergWhenGitHubFails()
    {
        var codebergJson = """
        [
          {
            "tag_name": "v1.11.2",
            "draft": false,
            "prerelease": false,
            "body": "Примечания",
            "assets": [
              {
                "name": "NetZapret-1.11.2.zip",
                "size": 1000,
                "browser_download_url": "https://codeberg.org/RixyPow/netzapret/releases/download/v1.11.2/NetZapret-1.11.2.zip"
              }
            ]
          }
        ]
        """;

        using var handler = new RouteStubHandler(req =>
        {
            if (req.RequestUri!.Host.Contains("github", StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("github blocked");

            if (req.RequestUri.AbsoluteUri.Contains("codeberg.org/api/v1/repos/RixyPow/netzapret/releases?limit=30", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(codebergJson, Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new HttpClient(handler);
        var releases = await UpdateCheck.ReleasesCoreAsync(
            _ => client,
            ownsClient: _ => false,
            tunnelProvider: null,
            CancellationToken.None);

        Assert.Single(releases);
        Assert.Equal("1.11.2", releases[0].Version);
        Assert.Equal("Codeberg", releases[0].Source);
    }

    private sealed class RouteStubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

/// <summary>
/// Отсев отечественных выходов из автоподбора.
/// </summary>
/// <remarks>
/// Автоподбор идёт по задержке, а меньше всего она у ближайшего сервера —
/// своего же. Наблюдалось вживую: селектор раз за разом возвращался
/// на российский сервер, и ChatGPT отвечал тем же отказом, что и без
/// туннеля, — адрес-то оставался российским.
/// </remarks>
public class ForeignExitTests
{
    [Theory]
    [InlineData("🇷🇺 Hysteria2 | Россия", true)]
    [InlineData("🇷🇺 Россия", true)]
    [InlineData("Russia VLESS", true)]
    [InlineData("🇸🇪 Hysteria2 | Швеция", false)]
    [InlineData("🇳🇱 Нидерланды", false)]
    [InlineData("🇭🇰 Trojan | Гонконг", false)]
    public void DomesticServersAreRecognisedByName(string tag, bool expected)
    {
        Assert.Equal(expected, NetZapret.Proxy.SingBoxConfigCompiler.LooksDomestic(tag));
    }

    /// <summary>Названный американским, а выходящий дома, отсевом не ловится.</summary>
    /// <remarks>
    /// Признаётся вслух: «США (вход РФ)» по замерам выходит в России, но зовётся
    /// американским, и по названию его не отличить. Отсев — не гарантия,
    /// а отбрасывание очевидного; страну выхода проверка спрашивает отдельно.
    /// </remarks>
    [Fact]
    public void NamingCannotCatchEverything()
    {
        Assert.False(NetZapret.Proxy.SingBoxConfigCompiler.LooksDomestic("🇺🇸 Hysteria2 | США (вход РФ)"));
    }
}

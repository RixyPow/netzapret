using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Извлечение сторонних доменов 1-го уровня HTML (<see cref="PageResources"/>):
/// приоритет ресурсов, дедупликация, отсев трекеров и самой страницы.
/// </summary>
public sealed class PageResourcesTests
{
    [Fact]
    public void Extract_collects_third_party_resources_by_priority_and_skips_page_and_trackers()
    {
        const string html = """
            <!doctype html>
            <html>
            <head>
              <link rel="preconnect" href="https://api.partner.example/">
              <link rel="stylesheet" href="https://fonts.googleapis.com/css2?family=Inter">
              <link rel="modulepreload" href="https://cdn.site.example/app.js">
              <script src="/local.js"></script>
              <script src="https://www.site.example/same.js"></script>
              <script src="https://challenges.cloudflare.com/turnstile/v0/api.js"></script>
              <script src="https://www.googletagmanager.com/gtag/js?id=G-1"></script>
              <script src="https://mc.yandex.ru/metrika/tag.js"></script>
            </head>
            <body>
              <iframe src="https://www.youtube.com/embed/abc"></iframe>
              <img src="https://image.tmdb.org/t/p/w500/1.jpg">
              <img srcset="https://image.tmdb.org/t/p/w780/2.jpg 2x, //i1.ytimg.com/vi/a/hq.jpg 1x">
              <img src="https://i2.ytimg.com/vi/b/hq.jpg">
              <img src="data:image/png;base64,AAA">
              <img src="https://192.168.1.1/local.png">
              <a href="https://external-article.org/should-not-be-followed">ссылка</a>
            </body>
            </html>
            """;

        var list = PageResources.Extract("site.example", html);

        // Обычные ссылки <a href>, data:, IP, сама страница и www-пара не берутся.
        Assert.DoesNotContain(list.Resources, r => r.Host.Contains("external-article", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(list.Resources, r => r.Host == "site.example" || r.Host == "www.site.example");
        Assert.DoesNotContain(list.Resources, r => r.Host == "192.168.1.1");

        // Трекеры пропущены и посчитаны.
        Assert.DoesNotContain(list.Resources, r => r.Host.Contains("googletagmanager", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(list.Resources, r => r.Host.Contains("yandex", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, list.SkippedTrackers);

        // Поддомен той же зоны (cdn.site.example) и сторонние домены включены.
        Assert.Contains(list.Resources, r => r.Host == "cdn.site.example" && r.Kind == PageResourceKind.Script);
        Assert.Contains(list.Resources, r => r.Host == "challenges.cloudflare.com" && r.Kind == PageResourceKind.Script);
        Assert.Contains(list.Resources, r => r.Host == "fonts.googleapis.com" && r.Kind == PageResourceKind.Style);
        Assert.Contains(list.Resources, r => r.Host == "www.youtube.com" && r.Kind == PageResourceKind.Frame);

        // Шарды ytimg.com (i1 и i2) дедуплицируются в один пункт с 2 вхождениями.
        var ytimg = Assert.Single(list.Resources, r => r.Host.EndsWith("ytimg.com", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, ytimg.Occurrences);

        // tmdb.org учтён с 2 картинками.
        var tmdb = Assert.Single(list.Resources, r => r.Host == "image.tmdb.org");
        Assert.Equal(2, tmdb.Occurrences);

        // Скрипты идут раньше стилей, стили раньше фреймов, фреймы раньше медиа, медиа раньше preconnect.
        var kinds = list.Resources.Select(r => (int)r.Kind).ToList();
        Assert.Equal(kinds.OrderBy(k => k), kinds);
    }

    [Fact]
    public void Shared_cloud_hosts_are_not_merged_across_different_subdomains()
    {
        const string html = """
            <script src="https://challenges.cloudflare.com/api.js"></script>
            <script src="https://cdnjs.cloudflare.com/ajax/libs/x.js"></script>
            <link rel="stylesheet" href="https://fonts.googleapis.com/css">
            <script src="https://ajax.googleapis.com/ajax/libs/jquery.js"></script>
            """;

        var list = PageResources.Extract("example.org", html);

        Assert.Equal(4, list.Resources.Count);
        Assert.Contains(list.Resources, r => r.Host == "challenges.cloudflare.com");
        Assert.Contains(list.Resources, r => r.Host == "cdnjs.cloudflare.com");
        Assert.Contains(list.Resources, r => r.Host == "fonts.googleapis.com");
        Assert.Contains(list.Resources, r => r.Host == "ajax.googleapis.com");
    }

    [Fact]
    public void Extract_respects_limit_while_reporting_total_found()
    {
        var html = string.Join('\n', Enumerable.Range(1, 20)
            .Select(i => $"<img src=\"https://cdn{i}.example{i}.org/a.png\">"));

        var list = PageResources.Extract("site.test", html, limit: 5);

        Assert.Equal(5, list.Resources.Count);
        Assert.Equal(20, list.TotalFound);
    }

    [Theory]
    [InlineData("www.google-analytics.com", true)]
    [InlineData("doubleclick.net", true)]
    [InlineData("mc.yandex.ru", true)]
    [InlineData("static.cloudflareinsights.com", true)]
    [InlineData("cdn.skcrtxr.com", true)]
    [InlineData("fonts.gstatic.com", false)]
    [InlineData("challenges.cloudflare.com", false)]
    [InlineData("image.tmdb.org", false)]
    public void Tracker_filter_catches_analytics_and_keeps_real_assets(string host, bool expected)
    {
        Assert.Equal(expected, PageResources.IsTracker(host));
    }

    [Fact]
    public void Extract_keeps_sample_asset_url_only_for_non_root_paths()
    {
        const string html = """
            <link rel="preconnect" href="https://github-cloud.s3.amazonaws.com/">
            <link rel="preconnect" href="https://static.itch.io">
            <link rel="stylesheet" href="https://static.itch.io/main.css?v=1">
            """;

        var list = PageResources.Extract("example.com", html);

        var s3 = Assert.Single(list.Resources, r => r.Host == "github-cloud.s3.amazonaws.com");
        Assert.Null(s3.SampleUrl);

        var itch = Assert.Single(list.Resources, r => r.Host == "static.itch.io");
        Assert.Equal("https://static.itch.io/main.css?v=1", itch.SampleUrl);
    }

    [Fact]
    public void Root_403_forbidden_on_cdn_is_not_marked_broken()
    {
        var cdn403 = new TargetReport
        {
            Host = "github-cloud.s3.amazonaws.com",
            Tcp = new() { Ok = true },
            Tls = new() { Ok = true },
            Http = new() { Ok = false },
            Data = new() { Ok = false, StatusCode = 403 },
            Kind = BlockKind.Forbidden,
        };
        var check = new PageResourceCheck("github-cloud.s3.amazonaws.com", PageResourceKind.Hint, 1, cdn403);

        Assert.False(check.Broken);
    }

    [Fact]
    public void Bot_challenge_detector_catches_cloudflare_interstitial()
    {
        Assert.True(PageResources.LooksLikeBotChallenge("<!DOCTYPE html><html><head><title>Just a moment...</title></head></html>"));
        Assert.False(PageResources.LooksLikeBotChallenge("<!DOCTYPE html><html><head><title>GitHub</title></head></html>"));
    }

    [Fact]
    public void Report_counts_open_and_broken_resources()
    {
        var ok = new TargetReport
        {
            Host = "fonts.gstatic.com",
            Tcp = new() { Ok = true },
            Tls = new() { Ok = true },
            Http = new() { Ok = false },
            Data = new() { Ok = true, StatusCode = 200 },
            Kind = BlockKind.None,
        };
        var dpi = new TargetReport
        {
            Host = "image.tmdb.org",
            Tcp = new() { Ok = true },
            Tls = new() { Ok = false, Reset = true },
            Http = new() { Ok = false },
            Data = new() { Ok = false },
            Kind = BlockKind.TlsDpi,
        };
        var report = new PageResourcesReport("seriesgraph.com", "seriesgraph.com",
        [
            new("image.tmdb.org", PageResourceKind.Media, 149, dpi),
            new("fonts.gstatic.com", PageResourceKind.Style, 2, ok),
        ], 2, 1);

        Assert.True(report.HasProblems);
        Assert.Equal(1, report.OpenCount);
        Assert.Single(report.Broken);
        Assert.Equal("image.tmdb.org", report.Broken[0].Host);
    }

    [Fact]
    public void Extract_skips_html_comments_and_handles_invalid_page_host()
    {
        const string html = """
            <!-- <script src="https://dead-old-cdn.example/app.js"></script> -->
            <!--[if lt IE 9]>
              <script src="https://oss.maxcdn.com/html5shiv/3.7.3/html5shiv.min.js"></script>
            <![endif]-->
            <script src="https://live-cdn.example/app.js"></script>
            """;

        var list = PageResources.Extract("site.example", html);
        var only = Assert.Single(list.Resources);
        Assert.Equal("live-cdn.example", only.Host);

        var invalid = PageResources.Extract("bad host name", html);
        Assert.Empty(invalid.Resources);
        Assert.Equal(0, invalid.TotalFound);
    }

    [Fact]
    public void Steam_fastly_cdn_adds_akamai_mirrors_without_merging_subdomains()
    {
        const string html = """
            <!doctype html>
            <html>
            <head>
              <link rel="stylesheet" href="https://store.fastly.steamstatic.com/public/shared/css/motiva_sans.css?v=1&amp;_cdn=fastly">
            </head>
            <body>
              <img src="https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/1365720/header.jpg">
            </body>
            </html>
            """;

        var list = PageResources.Extract("store.steampowered.com", html);

        Assert.Contains(list.Resources, r => r.Host == "store.fastly.steamstatic.com");
        Assert.Contains(list.Resources, r => r.Host == "shared.fastly.steamstatic.com");

        var storeAkamai = Assert.Single(list.Resources, r => r.Host == "store.akamai.steamstatic.com");
        Assert.Equal(PageResourceKind.Style, storeAkamai.Kind);
        Assert.Equal(
            "https://store.akamai.steamstatic.com/public/shared/css/motiva_sans.css?v=1&_cdn=akamai",
            storeAkamai.SampleUrl);

        var sharedAkamai = Assert.Single(list.Resources, r => r.Host == "shared.akamai.steamstatic.com");
        Assert.Equal(PageResourceKind.Media, sharedAkamai.Kind);
        Assert.Equal(
            "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/1365720/header.jpg",
            sharedAkamai.SampleUrl);
    }
}

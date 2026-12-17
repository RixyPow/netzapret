using NetZapret.Core;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class GitHubProbeTests
{
    [Fact]
    public void ParsesHttpStatusAndRateLimitHeader()
    {
        var (status200, rem200) = GitHubProbe.ParseHttpHeaders(
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nX-RateLimit-Remaining: 58\r\n\r\n");
        Assert.Equal(200, status200);
        Assert.Equal("58", rem200);

        var (status403, rem403) = GitHubProbe.ParseHttpHeaders(
            "HTTP/1.1 403 Forbidden\r\nx-ratelimit-remaining: 0\r\n\r\n");
        Assert.Equal(403, status403);
        Assert.Equal("0", rem403);

        var (emptyStatus, emptyRem) = GitHubProbe.ParseHttpHeaders(string.Empty);
        Assert.Null(emptyStatus);
        Assert.Null(emptyRem);
    }

    [Fact]
    public void DiagnosesDirectBlockedWithWorkingTunnel()
    {
        var hosts = new List<GitHubHostProbe>
        {
            new("github.com", "сайт", "140.82.121.4", false, false, true, false, null, null, null, 3500, "TLS таймаут"),
            new("api.github.com", "API", "140.82.121.6", false, false, true, false, null, null, null, 3500, "TLS таймаут"),
            new("cdn.jsdelivr.net", "CDN", "104.16.88.20", false, false, true, true, "TLS 1.3", 200, null, 90, "ок", IsMirror: true),
        };
        var tunnel = new GitHubTunnelProbe(Ok: true, HttpStatus: 200, RateLimitRemaining: "59", ElapsedMs: 320, Detail: "HTTP 200 за 320 мс");

        var verdict = GitHubProbe.Diagnose(hosts, tunnel);

        Assert.Contains("ни один узел GitHub", verdict);
        Assert.Contains("через туннель health-in отвечает (HTTP 200)", verdict);
        Assert.Contains("cdn.jsdelivr.net доступен", verdict);

        var formatted = new GitHubProbeResult(hosts, tunnel, verdict).Format("Маршрут по правилам NetZapret\n  github.com → десинк (рецепт «pass»)");
        Assert.Contains("github.com [сайт]", formatted);
        Assert.Contains("api.github.com через health-in: HTTP 200 за 320 мс", formatted);
    }

    [Fact]
    public void DiagnosesAllHealthyWithRateLimitNote()
    {
        var hosts = new List<GitHubHostProbe>
        {
            new("github.com", "сайт", "140.82.121.4", false, false, true, true, "TLS 1.3", 302, null, 120, "ок"),
            new("api.github.com", "API", "140.82.121.6", false, false, true, true, "TLS 1.3", 403, "0", 110, "лимит"),
            new("cdn.jsdelivr.net", "CDN", "104.16.88.20", false, false, true, true, "TLS 1.3", 200, null, 80, "ок", IsMirror: true),
        };

        var verdict = GitHubProbe.Diagnose(hosts, tunnel: null);

        Assert.Contains("все узлы GitHub (2 из 2) отвечают", verdict);
        Assert.Contains("302-резерв", verdict);
    }

    [Fact]
    public void TargetsIncludeCodebergMirrorAndDiagnosesMultipleMirrors()
    {
        Assert.Contains(GitHubProbe.Targets, t => t.Host == "codeberg.org" && t.IsMirror);

        var hosts = new List<GitHubHostProbe>
        {
            new("github.com", "сайт", "140.82.121.4", false, false, true, false, null, null, null, 3500, "TLS таймаут"),
            new("cdn.jsdelivr.net", "CDN", "104.16.88.20", false, false, true, true, "TLS 1.3", 200, null, 90, "ок", IsMirror: true),
            new("codeberg.org", "Codeberg", "217.197.84.140", false, false, true, true, "TLS 1.3", 303, null, 180, "ок", IsMirror: true),
        };

        var bothOk = GitHubProbe.Diagnose(hosts, tunnel: null);
        Assert.Contains("cdn.jsdelivr.net и codeberg.org доступны", bothOk);

        hosts[1] = hosts[1] with { TlsOk = false };
        var oneOk = GitHubProbe.Diagnose(hosts, tunnel: null);
        Assert.Contains("codeberg.org доступен", oneOk);
        Assert.Contains("cdn.jsdelivr.net недоступен", oneOk);
    }

    [Fact]
    public void DescribeGitHubRoutesReflectsDefaultPassRule()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "NetZapret.sln")))
            dir = dir.Parent;

        Assert.NotNull(dir);

        // Чистая копия заводских правил без личного rules.user.yaml машины разработчика.
        var tempRoot = Path.Combine(Path.GetTempPath(), "nz-gh-routes-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "config", "lists"));
            File.Copy(Path.Combine(dir!.FullName, "config", "rules.yaml"), Path.Combine(tempRoot, "config", "rules.yaml"));
            File.Copy(Path.Combine(dir.FullName, "config", "lists", "github.txt"), Path.Combine(tempRoot, "config", "lists", "github.txt"));

            var text = SupportReport.DescribeGitHubRoutes(new AppSettings(), tempRoot);

            Assert.Contains("github.com → десинк (рецепт «pass»)", text);
            Assert.Contains("raw.githubusercontent.com → десинк (рецепт «pass»)", text);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}

using NetZapret.Core.Rules;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Разбор вписанного в поле «Маршрутов»: поиск это или имя сайта.
/// </summary>
public sealed class DomainInputTests
{
    [Theory]
    [InlineData("example.com", "example.com")]
    [InlineData("  Example.COM ", "example.com")]
    [InlineData("https://example.com/page?x=1", "example.com")]
    [InlineData("http://cdn.example.com:8443/a", "cdn.example.com")]
    [InlineData("*.example.com", "example.com")]
    [InlineData("example.com/", "example.com")]
    public void ANameIsTakenFromWhatPeopleType(string text, string expected) =>
        Assert.Equal(expected, DomainInput.Normalize(text));

    /// <summary>Без точки — это поиск по сервису, а не сайт.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("дискорд")]
    [InlineData("youtube")]
    [InlineData("my site.com")]
    [InlineData("example.")]
    [InlineData(null)]
    public void ASearchIsNotAName(string? text) =>
        Assert.Null(DomainInput.Normalize(text));

    [Theory]
    [InlineData("https://open.spotify.com/desktop/auth/success", "open.spotify.com")]
    [InlineData("https://www.example.com/page?x=1#top", "example.com")]
    [InlineData("https://www.ru/news", "www.ru")]
    [InlineData("http://cdn.example.com:8443/a", "cdn.example.com")]
    [InlineData("*.example.com", "example.com")]
    [InlineData("www.example.org", "example.org")]
    [InlineData("http://1.2.3.4:8080/health", "1.2.3.4")]
    [InlineData("203.0.113.5/24", "203.0.113.0/24")]
    [InlineData("203.0.113.0/24", "203.0.113.0/24")]
    [InlineData("дискорд", "дискорд")]
    [InlineData("spotify", "spotify")]
    [InlineData("game-filter", "game-filter")]
    [InlineData("KLETKA.exe", "KLETKA.exe")]
    [InlineData("203.0.113", "203.0.113")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void SearchNeedle_extracts_host_from_urls_without_breaking_plain_queries(string? text, string expected) =>
        Assert.Equal(expected, DomainInput.SearchNeedle(text));

    [Theory]
    [InlineData("президент.рф", "xn--d1abbgf6aiiy.xn--p1ai")]
    [InlineData("https://Президент.РФ:8443/news?a=1", "xn--d1abbgf6aiiy.xn--p1ai")]
    [InlineData("*.президент.рф", "xn--d1abbgf6aiiy.xn--p1ai")]
    [InlineData("xn--d1abbgf6aiiy.xn--p1ai", "xn--d1abbgf6aiiy.xn--p1ai")]
    public void Normalize_converts_idn_to_ascii_punycode(string text, string expected) =>
        Assert.Equal(expected, DomainInput.Normalize(text));

    [Fact]
    public void ToAsciiPattern_and_loaders_normalize_idn_and_reject_invalid_labels()
    {
        Assert.Equal("*.xn--d1abbgf6aiiy.xn--p1ai", DomainInput.ToAsciiPattern("*.президент.рф"));
        Assert.Null(DomainInput.ToAsciiHost("а..рф"));
        Assert.Null(DomainInput.ToAsciiHost(new string('а', 70) + ".рф"));

        // Дубликат в списке (кириллица + punycode) схлопывается в одну запись.
        var parsed = HostListReader.Parse(["президент.рф", "xn--d1abbgf6aiiy.xn--p1ai", "example.com"]);
        Assert.Equal(["xn--d1abbgf6aiiy.xn--p1ai", "example.com"], parsed);

        // Ручное IDN-правило в YAML тоже приводится к punycode для sing-box и RuleEngine.
        var loaded = RuleSetLoader.Load("""
            mode: selective
            rules:
              - match: domain
                value: "*.президент.рф"
                mode: direct
            """);
        Assert.Equal("*.xn--d1abbgf6aiiy.xn--p1ai", loaded.RuleSet.Rules[0].Value);
    }
}

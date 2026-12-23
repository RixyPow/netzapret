using NetZapret.Core.Services;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Что снято с проверки — и что при этом осталось в маршрутах.
/// </summary>
/// <remarks>
/// Набор общий для консоли и окна. Держать его двумя копиями уже пробовали:
/// у окна лежал голый перечень имён, у консоли — тот же перечень с разбором,
/// и совпадать они были обязаны молча.
/// </remarks>
public sealed class NotWorthCheckingTests
{
    /// <summary>
    /// Зеркала сняты с проверки, но не из списков.
    /// </summary>
    /// <remarks>
    /// Список служит двум делам разом — правилам маршрутизации и выбору целей
    /// проверки. Вычеркнуть имя из файла ради тишины в отчёте значило бы
    /// сломать работающий маршрут: по protonmail.com до сих пор ходят почтовые
    /// клиенты, настроенные годы назад, и proton.txt прямо об этом говорит.
    /// </remarks>
    [Theory]
    [InlineData("protonmail.com")]
    [InlineData("whatsapp.com")]
    [InlineData("riotgames.es")]
    [InlineData("itch.zone")]
    [InlineData("rutor.info")]
    [InlineData("nflxvideo.net")]
    [InlineData("sndcdn.com")]
    public void A_mirror_is_dropped_from_the_check(string host)
    {
        Assert.True(NotWorthChecking.Contains(host));
    }

    /// <summary>
    /// То, ради чего зеркала и снимались, проверяться обязано.
    /// </summary>
    /// <remarks>
    /// Смысл был в том, чтобы убрать вторую строку об одном и том же, а не
    /// обе. Снять заодно и настоящее имя значило бы перестать замечать
    /// поломку вовсе — тише, но слепее.
    /// </remarks>
    [Theory]
    [InlineData("proton.me")]
    [InlineData("whatsapp.net")]
    [InlineData("riotgames.com")]
    [InlineData("itch.io")]
    [InlineData("rutracker.org")]
    [InlineData("speedtest.net")]
    [InlineData("netflix.com")]
    public void The_name_it_mirrors_is_still_checked(string host)
    {
        Assert.False(NotWorthChecking.Contains(host));
    }

    /// <summary>Сравнение без оглядки на регистр: имена приходят из файлов.</summary>
    [Fact]
    public void Case_does_not_matter()
    {
        Assert.True(NotWorthChecking.Contains("ProtonMail.COM"));
    }

    /// <summary>
    /// Апекс <c>steamstatic.com</c> пропущен (нет записи A), но конкретные Akamai-поддомены
    /// Steam закреплены в <see cref="ServicePart.ExtraCheckHosts"/> и идут в проверку блокировок.
    /// </summary>
    [Fact]
    public void Steam_extra_check_hosts_cover_akamai_cdn_subdomains()
    {
        Assert.True(NotWorthChecking.Contains("steamstatic.com"));

        var extras = ServiceCatalog.ExtraCheckHostsFor("config/lists/steam.txt");

        Assert.Contains("store.akamai.steamstatic.com", extras);
        Assert.Contains("shared.akamai.steamstatic.com", extras);
        Assert.All(extras, host => Assert.False(NotWorthChecking.Contains(host)));
    }

    /// <summary>
    /// Игровые UDP-зоны и античиты без HTTPS на порту 443 отсекаются целиком с поддоменами
    /// (в том числе из кэша DNS Windows в <c>RecentNodes</c>, issue #114), тогда как реальные
    /// HTTPS-хосты Albion Online (<c>albiononline.com</c>, <c>live.albiononline.com</c>) и
    /// поддомены API-зон (<c>ns.photonengine.io</c>, <c>api.minecraftservices.com</c>) проверяются.
    /// </summary>
    [Fact]
    public void Non_web_game_zones_drop_subdomains_while_real_https_hosts_stay()
    {
        Assert.True(NotWorthChecking.Contains("albion.zone"));
        Assert.True(NotWorthChecking.Contains("live03-loginserver.ams.albion.zone"));
        Assert.True(NotWorthChecking.IsNonWebHost("live03-loginserver.ams.albion.zone"));
        Assert.True(NotWorthChecking.Contains("battleye.com"));
        Assert.True(NotWorthChecking.Contains("albion1.battleye.com"));
        Assert.True(NotWorthChecking.IsNonWebHost("albion1.battleye.com"));

        // Голые апексы без записи A пропущены, но их поддомены с HTTPS проверяются.
        Assert.True(NotWorthChecking.Contains("photonengine.io"));
        Assert.False(NotWorthChecking.Contains("ns.photonengine.io"));
        Assert.True(NotWorthChecking.Contains("minecraftservices.com"));
        Assert.False(NotWorthChecking.Contains("api.minecraftservices.com"));

        Assert.False(NotWorthChecking.Contains("albiononline.com"));
        Assert.False(NotWorthChecking.Contains("live.albiononline.com"));
        Assert.Contains("live.albiononline.com", ServiceCatalog.ExtraCheckHostsFor("config/lists/albion.txt"));
    }
}

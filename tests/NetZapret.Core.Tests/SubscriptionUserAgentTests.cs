using System.Net;
using System.Text;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Пресеты User-Agent на подписке, заголовки Mikan/Kabosu, разворот обёрток ссылок
/// и инвалидация запаса при смене User-Agent.
/// </summary>
public sealed class SubscriptionUserAgentTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nz-ua-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void PresetsResolveExpectedUserAgentAndExtraHeaders()
    {
        var auto = SubscriptionUserAgent.Resolve(null);
        Assert.True(auto.IsAuto);
        Assert.Null(auto.FixedUserAgent);
        Assert.Empty(auto.ExtraHeaders);

        var v2 = SubscriptionUserAgent.Resolve(new SubscriptionFetchProfile(SubscriptionUserAgent.V2RayN));
        Assert.False(v2.IsAuto);
        Assert.Equal("v2rayN/7.10.0", v2.FixedUserAgent);
        Assert.Empty(v2.ExtraHeaders);

        var kabosu = SubscriptionUserAgent.Resolve(new SubscriptionFetchProfile(SubscriptionUserAgent.Kabosu));
        Assert.False(kabosu.IsAuto);
        Assert.Equal("kabosu://", kabosu.FixedUserAgent);
        Assert.Equal("kabosu/1.0.0", kabosu.ExtraHeaders["X-Mikan-App"]);
        Assert.Equal("groups,conn,sections", kabosu.ExtraHeaders["X-Mikan-Features"]);

        var custom = SubscriptionUserAgent.Resolve(new SubscriptionFetchProfile(
            SubscriptionUserAgent.Custom,
            "MyClient/2.0\r\nX-Evil: 1 кириллица"));
        Assert.False(custom.IsAuto);
        Assert.Equal("MyClient/2.0X-Evil: 1", custom.FixedUserAgent);

        // Пустой custom безопасно откатывается в Авто.
        Assert.True(SubscriptionUserAgent.Resolve(new SubscriptionFetchProfile(SubscriptionUserAgent.Custom, "  \r\n ")).IsAuto);
    }

    [Fact]
    public async Task FixedPresetSendsExactUserAgentWithoutFallingBackToHapp()
    {
        var seen = new List<(string? Ua, string? MikanApp, string? MikanFeatures)>();
        var handler = new StubHandler(req =>
        {
            var ua = req.Headers.TryGetValues("User-Agent", out var uas) ? string.Join(" ", uas) : null;
            var app = req.Headers.TryGetValues("X-Mikan-App", out var apps) ? apps.FirstOrDefault() : null;
            var feat = req.Headers.TryGetValues("X-Mikan-Features", out var feats) ? feats.FirstOrDefault() : null;
            seen.Add((ua, app, feat));

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("trojan://secret@a.example:443#NL\n", Encoding.UTF8),
            };
        });

        using var http = new HttpClient(handler);
        var memory = Path.Combine(_folder, "agents.json");

        using (var client = SubscriptionClient.Create(new SubscriptionFetchProfile(SubscriptionUserAgent.Kabosu), http, memory))
        {
            var info = await client.FetchAsync(new Uri("https://panel.example/sub/tok"), CancellationToken.None);
            Assert.Single(info.Servers);
        }

        var first = Assert.Single(seen);
        Assert.Equal("kabosu://", first.Ua);
        Assert.Equal("kabosu/1.0.0", first.MikanApp);
        Assert.Equal("groups,conn,sections", first.MikanFeatures);
        Assert.False(File.Exists(memory));
    }

    [Fact]
    public async Task FixedPresetDoesNotSilentlyRetryWithHappOn404()
    {
        var seen = new List<string?>();
        var handler = new StubHandler(req =>
        {
            var ua = req.Headers.TryGetValues("User-Agent", out var uas) ? string.Join(" ", uas) : null;
            seen.Add(ua);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = SubscriptionClient.Create(
            new SubscriptionFetchProfile(SubscriptionUserAgent.V2RayN),
            http,
            Path.Combine(_folder, "agents.json"));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.FetchAsync(new Uri("https://panel.example/sub/tok"), CancellationToken.None));

        var only = Assert.Single(seen);
        Assert.Equal("v2rayN/7.10.0", only);
    }

    [Theory]
    [InlineData("kabosu://https://panel.example/sub/abc?x=1", "https://panel.example/sub/abc?x=1")]
    [InlineData("kabosu://add/https://panel.example/sub/abc", "https://panel.example/sub/abc")]
    [InlineData("kabosu://panel.example/sub/abc", "https://panel.example/sub/abc")]
    [InlineData("kabosu://import?url=https%3A%2F%2Fpanel.example%2Fsub%2Fabc", "https://panel.example/sub/abc")]
    [InlineData("v2raytun://import/https://panel.example/sub/abc?k=2", "https://panel.example/sub/abc?k=2")]
    [InlineData("sing-box://import-remote-profile?url=https%3A%2F%2Fpanel.example%2Fsub%2Fabc", "https://panel.example/sub/abc")]
    [InlineData("happ://add/https://panel.example/sub/abc?a=1&b=2", "https://panel.example/sub/abc?a=1&b=2")]
    public void TryUnwrapSupportsClientDeeplinks(string input, string expected)
    {
        Assert.True(SubscriptionClient.TryUnwrap(input, out var uri));
        Assert.Equal(expected, uri!.AbsoluteUri);

        var imported = KeyImport.FromText(input);
        Assert.Equal(expected, imported.SubscriptionUrl);

        var hosts = SubscriptionHosts.From([input]);
        Assert.Equal(["panel.example"], hosts);
    }

    [Theory]
    [InlineData("kabosu://javascript:alert(1)")]
    [InlineData("v2raytun://import/file:///C:/Windows/win.ini")]
    [InlineData("clash://install-config?url=ftp%3A%2F%2Fexample.com%2Fa")]
    public void TryUnwrapRejectsUnsafeSchemes(string input)
    {
        Assert.False(SubscriptionClient.TryUnwrap(input, out _));
    }

    [Fact]
    public void BookPersistsUserAgentAndClearsOnAuto()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "subscriptions.json");
        const string url = "https://panel.example/sub/tok";

        var book = new SubscriptionBook
        {
            Entries = [new SubscriptionEntry { Name = "Основная", Url = url, InPool = true }],
        };
        book.Save(path);

        Assert.True(SubscriptionBook.SetUserAgent(url, SubscriptionUserAgent.V2RayN, null, path));
        var loaded = SubscriptionBook.Load(path, mergeSettingsUrl: false);
        Assert.Equal(SubscriptionUserAgent.V2RayN, loaded.Entries[0].UserAgentPreset);
        Assert.Equal(SubscriptionUserAgent.V2RayN, loaded.Entries[0].FetchProfile?.PresetId);

        Assert.True(SubscriptionBook.SetUserAgent(url, SubscriptionUserAgent.Custom, "CustomUA/1.0", path));
        loaded = SubscriptionBook.Load(path, mergeSettingsUrl: false);
        Assert.Equal(SubscriptionUserAgent.Custom, loaded.Entries[0].UserAgentPreset);
        Assert.Equal("CustomUA/1.0", loaded.Entries[0].CustomUserAgent);

        Assert.True(SubscriptionBook.SetUserAgent(url, SubscriptionUserAgent.Auto, null, path));
        loaded = SubscriptionBook.Load(path, mergeSettingsUrl: false);
        Assert.Null(loaded.Entries[0].UserAgentPreset);
        Assert.Null(loaded.Entries[0].CustomUserAgent);
        Assert.Null(loaded.Entries[0].FetchProfile);
    }

    [Fact]
    public void ChangingFetchProfileInvalidatesFreshReserveAndDeferredStart()
    {
        Directory.CreateDirectory(_folder);
        const string url = "https://panel.example/sub/tok";

        SubscriptionPool.SaveReserve(
            _folder,
            url,
            "trojan://secret@a.example:443#NL\n",
            SubscriptionInfo.Empty,
            fetchKey: SubscriptionUserAgent.Auto);

        // При том же профиле (Auto) запас свежий, KeptWhileAsking возвращает null (сеть не нужна).
        Assert.Null(SubscriptionPool.KeptWhileAsking(url, force: false, DateTimeOffset.Now, _folder, fetch: null));

        // После смены профиля на v2rayN запас от Auto больше не считается свежим —
        // KeptWhileAsking возвращает его как временный показ до ответа панели.
        var v2Profile = new SubscriptionFetchProfile(SubscriptionUserAgent.V2RayN);
        var shownWhileAsking = SubscriptionPool.KeptWhileAsking(url, force: false, DateTimeOffset.Now, _folder, fetch: v2Profile);
        Assert.NotNull(shownWhileAsking);

        // А Deferred при запуске движков тоже не откладывает опрос, если UA сменился.
        var aged = DateTimeOffset.Now.AddHours(2);
        Assert.NotNull(SubscriptionPool.Deferred(new PoolSource("Sub", url, null), _folder, aged));
        Assert.Null(SubscriptionPool.Deferred(new PoolSource("Sub", url, v2Profile), _folder, aged));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

using System.Net;
using System.Text;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Заглушка панели для нелюбимого клиента (подписка Trust, 28.09).
/// </summary>
public sealed class SubscriptionStubTests
{
    private static ProxyServer Server(string host, string security, ushort port = 443) => new()
    {
        Protocol = ProxyProtocol.Vless,
        Tag = host,
        Host = host,
        Port = port,
        Credential = "PLACEHOLDER",
        Transport = "tcp",
        Security = security,
    };

    private static SubscriptionInfo Info(params ProxyServer[] servers) => new() { Servers = servers };

    [Fact]
    public void Many_servers_on_one_address_without_encryption_is_a_stub()
    {
        Assert.True(SubscriptionClient.LooksLikeStub(Info(
            Server("convert-flow.net", "none"), Server("convert-flow.net", "none"), Server("convert-flow.net", ""))));
    }

    [Fact]
    public void Real_subscriptions_are_not()
    {
        // Разные адреса.
        Assert.False(SubscriptionClient.LooksLikeStub(Info(Server("a.example", "none"), Server("b.example", "none"))));

        // Один адрес, но с Reality — так бывает у настоящих: один вход, много выходов.
        Assert.False(SubscriptionClient.LooksLikeStub(Info(Server("gw.example", "reality"), Server("gw.example", "reality"))));

        // Подписка из одного сервера.
        Assert.False(SubscriptionClient.LooksLikeStub(Info(Server("one.example", "none"))));
    }

    /// <summary>
    /// Обсуждение №69: при лимите устройств панель отдаёт записи на 0.0.0.0:1 с текстом
    /// причины в имени — StubNotice собирает этот текст, а UnsupportedCount не считает их
    /// неподдерживаемыми протоколами.
    /// </summary>
    [Fact]
    public void ZeroAddressStubsBecomeAPanelNoticeInsteadOfUnsupported()
    {
        var stubs = Info(
            Server("0.0.0.0", "none", 1) with { Tag = "Вы достигли лимита устройств" },
            Server("0.0.0.0", "none", 1) with { Tag = "У нас есть тарифы" },
            Server("0.0.0.0", "none", 1) with { Tag = "на 5, 10, 50 устройств." });

        Assert.Equal(0, stubs.UnsupportedCount);
        Assert.Equal("Вы достигли лимита устройств · У нас есть тарифы · на 5, 10, 50 устройств.", stubs.StubNotice());

        // Когда рядом есть рабочий сервер, заглушка-разделитель предупреждением не становится.
        var mixed = Info(
            Server("0.0.0.0", "none", 1) with { Tag = "── Европа ──" },
            Server("de.example", "tls", 443) with { Tag = "Германия" });

        Assert.Equal(0, mixed.UnsupportedCount);
        Assert.Null(mixed.StubNotice());
    }

    /// <summary>
    /// Отчёт NZ-771601 (28.12): панель вернула две заглушки на <c>0.0.0.0:443</c> с разными
    /// именами («⬆️ Информация выше ⬆️» и «❌ Достигнут лимит устройств»), причём подписка была
    /// добавлена дважды. <see cref="SubscriptionPool.Tag"/> и <see cref="SubscriptionPool.Merge"/>
    /// должны сохранять оба разных сообщения панели и схлопывать только повторы с тем же текстом.
    /// </summary>
    [Fact]
    public void PoolTagAndMergeKeepDistinctZeroAddressStubMessagesAndDeduplicateRepeats()
    {
        var header = Server("0.0.0.0", "none", 443) with { Tag = "⬆️ Информация выше ⬆️" };
        var limit = Server("0.0.0.0", "none", 443) with { Tag = "❌ Достигнут лимит устройств" };

        var tags = SubscriptionPool.Tag(
        [
            ("Подписка 1", [header, limit]),
            ("Подписка 2", [header, limit]),
        ]);

        Assert.Equal(["⬆️ Информация выше ⬆️", "❌ Достигнут лимит устройств"], tags[0]);
        Assert.Equal(["⬆️ Информация выше ⬆️", "❌ Достигнут лимит устройств"], tags[1]);

        var copies = SubscriptionPool.Copies([("Подписка 1", [header, limit])]);
        Assert.Equal([null, null], copies[0]);

        var merged = SubscriptionPool.Merge(
        [
            new PoolPart(new PoolSource("Подписка 1", "https://a.example"), [header, limit], false, null, null, null),
            new PoolPart(new PoolSource("Подписка 2", "https://b.example"), [header, limit], false, null, null, null),
        ]);

        Assert.Equal(2, merged.Count);
        Assert.Equal("⬆️ Информация выше ⬆️", merged[0].Tag);
        Assert.Equal("❌ Достигнут лимит устройств", merged[1].Tag);

        // Настоящие серверы с тем же подключением под разными именами по-прежнему считаются одним узлом.
        var realA = Server("203.0.113.10", "tls", 443) with { Tag = "Германия" };
        var realB = Server("203.0.113.10", "tls", 443) with { Tag = "Франция" };
        var mergedReal = SubscriptionPool.Merge(
        [
            new PoolPart(new PoolSource("Подписка 1", "https://a.example"), [realA, realB], false, null, null, null),
        ]);
        Assert.Single(mergedReal);
        Assert.Equal("Германия", mergedReal[0].Tag);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Agents { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Agents.Add(request.Headers.UserAgent.ToString());
            return Task.FromResult(respond(request));
        }
    }

    /// <summary>
    /// Обсуждение №80: панель на User-Agent sing-box отдала 200 OK с HTML-страницей
    /// (0 серверов), а под Happ отдаёт настоящую подписку — клиент должен переспросить.
    /// </summary>
    [Fact]
    public async Task Unparseable_200_under_default_agent_retries_as_Happ_and_remembers_it()
    {
        var memory = Path.Combine(Path.GetTempPath(), $"nz-agent-{Guid.NewGuid():N}.json");
        var url = new Uri("https://panel.example.test/sub/token");

        try
        {
            var handler = new StubHandler(req =>
            {
                var ua = req.Headers.UserAgent.ToString();
                var body = ua.StartsWith("Happ/", StringComparison.OrdinalIgnoreCase)
                    ? "vless://11111111-1111-1111-1111-111111111111@de.example:443?security=tls&type=tcp#DE"
                    : "<html><body>Open in Happ</body></html>";

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "text/plain"),
                };
            });

            using var http = new HttpClient(handler);
            using var client = new SubscriptionClient(http, memoryPath: memory);

            var info = await client.FetchAsync(url, CancellationToken.None);

            Assert.Single(info.Servers);
            Assert.Equal("DE", info.Servers[0].Tag);
            Assert.Equal(2, handler.Agents.Count);
            Assert.Equal(SubscriptionClient.FallbackUserAgent, AgentMemory.Get(url, memory));
        }
        finally
        {
            if (File.Exists(memory))
                File.Delete(memory);
        }
    }

    [Fact]
    public async Task Unparseable_200_under_all_agents_keeps_first_error_without_remembering_Happ()
    {
        var memory = Path.Combine(Path.GetTempPath(), $"nz-agent-{Guid.NewGuid():N}.json");
        var url = new Uri("https://panel.example.test/sub/broken");

        try
        {
            var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>broken</html>", Encoding.UTF8, "text/html"),
            });

            using var http = new HttpClient(handler);
            using var client = new SubscriptionClient(http, memoryPath: memory);

            var info = await client.FetchAsync(url, CancellationToken.None);

            Assert.Empty(info.Servers);
            Assert.NotEmpty(info.Errors);
            Assert.Equal(2, handler.Agents.Count);
            Assert.Null(AgentMemory.Get(url, memory));
        }
        finally
        {
            if (File.Exists(memory))
                File.Delete(memory);
        }
    }

    /// <summary>
    /// Обсуждение №80: многострочный base64 (переносы каждые 76 знаков) и UTF-8 BOM
    /// раньше ломали подсчёт остатка Length % 4 и падали с «ни корректного base64».
    /// </summary>
    [Fact]
    public void Multiline_base64_and_bom_decode_into_servers()
    {
        var link = "vless://11111111-1111-1111-1111-111111111111@de.example:443?security=tls&type=tcp#DE\n"
            + "vless://22222222-2222-2222-2222-222222222222@nl.example:443?security=tls&type=tcp#NL";
        var raw = Convert.ToBase64String(Encoding.UTF8.GetBytes(link));

        // Переносы каждые 76 знаков + BOM в начале.
        var wrapped = "\uFEFF" + string.Join("\r\n", Enumerable.Range(0, (raw.Length + 75) / 76)
            .Select(i => raw.Substring(i * 76, Math.Min(76, raw.Length - i * 76))));

        var (servers, errors) = SubscriptionParser.ParseBody(wrapped);

        Assert.Empty(errors);
        Assert.Equal(2, servers.Count);
        Assert.Equal("DE", servers[0].Tag);
        Assert.Equal("NL", servers[1].Tag);
    }

    [Fact]
    public void Encrypted_happ_link_explains_why_it_cannot_be_imported()
    {
        Assert.True(SubscriptionClient.IsEncryptedHapp("happ://crypt4/abc123"));
        Assert.False(SubscriptionClient.IsEncryptedHapp("happ://add/https://panel.example/sub"));

        var found = KeyImport.FromText("happ://crypt4/abc123");
        Assert.Null(found.SubscriptionUrl);
        Assert.Equal(SubscriptionClient.EncryptedHappMessage, found.Problem);
    }

    /// <summary>
    /// Отчёт NZ-B990A9 (12.12): HTML-страница редиректа с «https://» внутри атрибутов тегов
    /// должна давать короткую понятную ошибку без сырого HTML и без утечки адреса редиректа.
    /// </summary>
    [Fact]
    public void Html_redirect_page_returns_clean_error_without_leaking_html_or_url()
    {
        const string html = """
            <meta name="referrer" content="origin" id="meta_referrer" /><input id="redir" type="hidden" value="https://secret.panel.example/token123" />
            """;

        var (servers, errors) = SubscriptionParser.ParseBody(html);

        Assert.Empty(servers);
        var err = Assert.Single(errors);
        Assert.Equal(SubscriptionParser.HtmlBodyError, err);
        Assert.DoesNotContain("secret.panel.example", err);
        Assert.DoesNotContain("<meta", err);

        var (docServers, docErrors) = SubscriptionParser.ParseBody("<!DOCTYPE html><html><body>Hello https://example.com</body></html>");
        Assert.Empty(docServers);
        Assert.Equal([SubscriptionParser.HtmlBodyError], docErrors);
    }
}

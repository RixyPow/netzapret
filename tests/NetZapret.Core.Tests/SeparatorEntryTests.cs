using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Разделители списка, которые поставщики кладут в подписку.
/// </summary>
/// <remarks>
/// <para>
/// Строки вида «🛜 Wi-FI сервера» и «📶 Обходы ниже» — заголовки групп для
/// чужого клиента, а не серверы. По виду ссылки они неотличимы от настоящих:
/// те же <c>vless://</c> и тот же набор полей, только адрес нулевой.
/// </para>
/// <para>
/// Замер 2026-09-16: две такие записи попали в группу автоподбора —
/// одиннадцать выходов из пятнадцати, — и когда выбор падал на них,
/// соединение обрывалось мгновенно: «dial tcp 0.0.0.0:1337: connectex:
/// No connection could be made». В отчёте это выглядело как «туннель
/// не доставил» у четырёх имён при работающих сайтах.
/// </para>
/// </remarks>
public sealed class SeparatorEntryTests
{
    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("")]
    [InlineData("   ")]
    public void An_entry_without_an_address_is_not_an_outbound(string host)
    {
        var separator = Server(host, 1337);

        Assert.False(separator.HasDialableAddress);
        Assert.False(separator.IsUsableOutbound);
    }

    /// <summary>Нулевой порт — то же самое: соединяться некуда.</summary>
    [Fact]
    public void A_zero_port_is_not_an_outbound()
    {
        Assert.False(Server("203.0.113.7", 0).HasDialableAddress);
    }

    /// <summary>Настоящие серверы отсевом не задеты.</summary>
    [Theory]
    [InlineData("203.0.113.7")]
    [InlineData("95.85.227.62")]
    [InlineData("2001:db8::1")]
    [InlineData("est.example.website")]
    public void A_real_server_stays(string host)
    {
        var server = Server(host, 443);

        Assert.True(server.HasDialableAddress);
        Assert.True(server.IsUsableOutbound);
    }

    /// <summary>
    /// WARP отсев переживает.
    /// </summary>
    /// <remarks>
    /// У MASQUE адрес условный — движок выбирает узел сам и полей для него
    /// не принимает, — но он не нулевой, и отсечь запасной выход заодно
    /// с разделителями было бы тихой поломкой: список просто стал бы короче.
    /// </remarks>
    [Fact]
    public void The_spare_exit_survives()
    {
        var warp = Warp.MasqueServer();

        Assert.True(warp.HasDialableAddress);
        Assert.True(warp.IsUsableOutbound);
    }

    /// <summary>
    /// Имя не разрешается на месте: живое оно или нет, покажет замер.
    /// </summary>
    /// <remarks>
    /// Отсев отвечает на вопрос «есть ли куда звонить», а не «отвечают ли
    /// там». Смешав их, мы выбрасывали бы из списка сервер, у которого
    /// в эту минуту не отвечает DNS, — и человек не понял бы, куда он делся.
    /// </remarks>
    [Fact]
    public void A_name_is_taken_on_trust()
    {
        Assert.True(Server("this-name-does-not-resolve.invalid", 443).HasDialableAddress);
    }

    /// <summary>
    /// Отчёт NZ-26E47D (29.12): истёкшая подписка отдала 498 записей <c>vless://…@127.0.0.1:1</c>
    /// («Подписка закончилась…»). Для VPN-протоколов адреса петли (<c>127.0.0.0/8</c>, <c>::1</c>,
    /// <c>localhost</c>) являются заглушками панели и не должны считаться рабочими серверами.
    /// </summary>
    [Theory]
    [InlineData(ProxyProtocol.Vless, "127.0.0.1", 1)]
    [InlineData(ProxyProtocol.Vless, "127.10.20.30", 443)]
    [InlineData(ProxyProtocol.Vless, "::1", 443)]
    [InlineData(ProxyProtocol.Vless, "[::1]", 443)]
    [InlineData(ProxyProtocol.Vless, "::ffff:127.0.0.1", 443)]
    [InlineData(ProxyProtocol.Vless, "localhost", 443)]
    [InlineData(ProxyProtocol.Vmess, "127.0.0.1", 1)]
    [InlineData(ProxyProtocol.Trojan, "127.0.0.1", 1)]
    [InlineData(ProxyProtocol.Shadowsocks, "127.0.0.1", 1)]
    [InlineData(ProxyProtocol.Hysteria2, "127.0.0.1", 1)]
    [InlineData(ProxyProtocol.Tuic, "127.0.0.1", 443)]
    [InlineData(ProxyProtocol.AnyTls, "127.0.0.1", 443)]
    [InlineData(ProxyProtocol.Wireguard, "127.0.0.1", 51820)]
    public void Loopback_vpn_entries_are_rejected_as_stubs(ProxyProtocol protocol, string host, ushort port)
    {
        var stub = new ProxyServer
        {
            Protocol = protocol,
            Tag = "Подписка закончилась",
            Host = host,
            Port = port,
            Credential = "00000000-0000-0000-0000-000000000000",
        };

        Assert.False(stub.HasDialableAddress);
        Assert.False(stub.IsUsableOutbound);
        Assert.Contains("заглушка", stub.Unusable);
    }

    /// <summary>
    /// Локальные прокси SOCKS/HTTP (обсуждение №35) и выходы транспортных модов на
    /// <c>127.0.0.1</c>/<c>::1</c>/<c>localhost</c> обязаны оставаться годными,
    /// при этом неопределённые адреса (<c>0.0.0.0/8</c>, <c>::</c>) отсекаются и у них.
    /// </summary>
    [Theory]
    [InlineData(ProxyProtocol.Socks, "127.0.0.1", 2080, null, true)]
    [InlineData(ProxyProtocol.Socks, "::1", 10808, null, true)]
    [InlineData(ProxyProtocol.Socks, "localhost", 1080, null, true)]
    [InlineData(ProxyProtocol.Http, "127.0.0.1", 8080, null, true)]
    [InlineData(ProxyProtocol.Http, "localhost", 8080, null, true)]
    [InlineData(ProxyProtocol.Socks, "127.0.0.1", 10808, "molt", true)]
    [InlineData(ProxyProtocol.Socks, "0.0.0.0", 1080, null, false)]
    [InlineData(ProxyProtocol.Socks, "0.1.2.3", 1080, null, false)]
    [InlineData(ProxyProtocol.Http, "::", 8080, null, false)]
    public void Local_socks_http_and_mod_exits_stay_usable_on_loopback(
        ProxyProtocol protocol,
        string host,
        ushort port,
        string? customScheme,
        bool expected)
    {
        var server = new ProxyServer
        {
            Protocol = protocol,
            Tag = "Локальный прокси",
            Host = host,
            Port = port,
            Credential = string.Empty,
            SocksVersion = protocol == ProxyProtocol.Socks ? "5" : null,
            CustomProtocolScheme = customScheme,
        };

        Assert.Equal(expected, server.HasDialableAddress);
        Assert.Equal(expected, server.IsUsableOutbound);
    }

    /// <summary>
    /// Истёкшая подписка из одних записей <c>127.0.0.1:1</c> даёт уведомление панели,
    /// не считается неподдерживаемым протоколом и даёт понятную подсказку при сборке конфига.
    /// </summary>
    [Fact]
    public void Expired_loopback_subscription_surfaces_notice_and_hint()
    {
        const string body =
            "vless://11111111-1111-1111-1111-111111111111@127.0.0.1:1?type=tcp#Подписка%20закончилась,%20продлите%20в%20боте\n"
            + "vless://11111111-1111-1111-1111-111111111111@127.0.0.1:1?type=tcp#DE%20Stub";

        var (servers, errors) = SubscriptionParser.ParseBody(body);

        Assert.Empty(errors);
        Assert.Equal(2, servers.Count);
        Assert.All(servers, s => Assert.False(s.IsUsableOutbound));
        Assert.Contains("отброшен: адреса нет", SubscriptionDigest.Line(servers[0]));

        var info = new SubscriptionInfo { Servers = servers };
        Assert.Equal(0, info.UnsupportedCount);
        Assert.Contains("Подписка закончилась", info.StubNotice());

        var msg = SingBoxConfigCompiler.DescribeNoUsableServers(servers);
        Assert.Contains(SingBoxConfigCompiler.PanelStubsErrorMarker, msg);
        Assert.Contains("срок действия подписки закончился", msg);
    }

    private static ProxyServer Server(string host, ushort port) => new()
    {
        Protocol = ProxyProtocol.Vless,
        Tag = "проверка",
        Host = host,
        Port = port,
        Credential = "00000000-0000-0000-0000-000000000000",
    };
}

using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Сторож DNS без тихого отката на открытый TCP:53:
/// цепочка «основной DoH → запасной DoH → туннель → честная ошибка».
/// </summary>
public sealed class DnsWatchdogEncryptedFailoverTests
{
    [Fact]
    public void Without_tcp_fallback_ladder_goes_direct_to_spare_then_tunnel_then_none()
    {
        Assert.Equal(DnsLadder.Step.Direct, DnsLadder.Choose(direct: true, tcp: false, spare: false, tunnel: false));
        Assert.Equal(DnsLadder.Step.Spare, DnsLadder.Choose(direct: false, tcp: false, spare: true, tunnel: true));
        Assert.Equal(DnsLadder.Step.Tunnel, DnsLadder.Choose(direct: false, tcp: false, spare: false, tunnel: true));
        Assert.Equal(DnsLadder.Step.None, DnsLadder.Choose(direct: false, tcp: false, spare: false, tunnel: false));
    }

    [Fact]
    public void When_all_encrypted_resolvers_fail_notice_warns_user_honestly()
    {
        var notice = DnsLadder.Notice(DnsLadder.Step.None, "AdGuard Семейный (94.140.15.16)", "Google (8.8.4.4)");

        Assert.NotNull(notice);
        Assert.Contains("AdGuard Семейный", notice);
        Assert.Contains("Google", notice);
        Assert.DoesNotContain("TCP", notice);
    }
}

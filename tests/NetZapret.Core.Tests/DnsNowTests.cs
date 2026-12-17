using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Строка «Сейчас» на вкладке DNS (обсуждение №55): куда имена идут на деле,
/// а не что выбрано.
/// </summary>
public sealed class DnsNowTests
{
    private static readonly AppSettings Quad9 = new() { DnsServer = "9.9.9.10", DnsVia = DnsRoute.Auto };

    /// <summary>Состояние живого надзора — с номером этого процесса, чтобы «жив» было правдой.</summary>
    private static SupervisorState Alive(params ServiceState[] services) => new()
    {
        SupervisorProcessId = Environment.ProcessId,
        StartedAt = DateTimeOffset.Now,
        Services = services,
    };

    private static ServiceState Engine(string name = "sing-box", string? notice = null) =>
        new() { Name = name, Health = ServiceHealth.Healthy, DnsNotice = notice };

    [Fact]
    public void WithoutEnginesWindowsAnswersItself() =>
        Assert.Contains("движки не запущены", DnsNow.Describe(Quad9, null, null));

    /// <summary>«Десинк» без движка ради DNS: выбранный резолвер не спрашивается вовсе.</summary>
    [Fact]
    public void DesyncWithoutTheDnsEngineSaysTheResolverIsUnused()
    {
        var said = DnsNow.Describe(Quad9, Alive(new ServiceState { Name = "winws2", Health = ServiceHealth.Healthy }), null);

        Assert.Contains("сама Windows", said);
        Assert.Contains("DNS-движок выключен", said);
    }

    [Fact]
    public void SplitDnsShowsDirectAndTunnelResolvers()
    {
        var split = AppSettings.Fresh.WithDnsMode(DnsMode.Split) with
        {
            DirectDnsServer = "77.88.8.8",
            TunnelDnsServer = "1.1.1.1",
        };

        var said = DnsNow.Describe(split, Alive(Engine()), "77.88.8.8");
        Assert.Contains("Yandex (77.88.8.8)", said);
        Assert.Contains("Cloudflare (1.1.1.1)", said);
        Assert.Contains("Split-DNS", said);
    }

    [Fact]
    public void AHealthyEngineNamesTheResolverAndThePath()
    {
        // DnsVia = Auto при DnsMode = null по обратной миграции означает Split-DNS.
        Assert.Equal("Сейчас: Quad9 без фильтра (9.9.9.10), раздельный (Split-DNS).", DnsNow.Describe(Quad9, Alive(Engine()), "9.9.9.10"));
        Assert.Equal("Сейчас: Quad9 без фильтра (9.9.9.10), напрямую.", DnsNow.Describe(Quad9 with { DnsVia = DnsRoute.Direct }, Alive(Engine()), "9.9.9.10"));
        Assert.EndsWith("через туннель.", DnsNow.Describe(Quad9 with { DnsVia = DnsRoute.Tunnel }, Alive(Engine()), "9.9.9.10"));
        Assert.EndsWith("движком, напрямую.", DnsNow.Describe(Quad9, Alive(Engine(NetZapret.Proxy.DnsEngine.ServiceName)), "9.9.9.10"));
    }

    /// <summary>Надзор ушёл на ступень — строка говорит его словами.</summary>
    [Fact]
    public void TheSupervisorsStepIsShown()
    {
        var notice = "резолвер Quad9 без фильтра (9.9.9.10) не отвечает — имена спрашиваются у запасного Google (8.8.4.4)";

        Assert.Equal("Сейчас: " + notice + ".", DnsNow.Describe(Quad9, Alive(Engine(notice: notice)), "9.9.9.10"));
    }

    /// <summary>Выбран другой, а движок ещё со старым — назван тот, кого спрашивают на деле.</summary>
    [Fact]
    public void ANotYetAppliedChoiceIsNotPassedOffAsCurrent()
    {
        var said = DnsNow.Describe(Quad9, Alive(Engine()), "8.8.4.4");

        Assert.StartsWith("Сейчас: Google (8.8.4.4)", said);
        Assert.Contains("после перезапуска", said);
    }

    [Fact]
    public void LiveConfig_shows_honest_running_state_and_pending_restart_delta()
    {
        var liveSplit = new NetZapret.Proxy.DnsLiveConfig(
            IsSplit: true,
            IsTunnel: false,
            IsRouter: false,
            IsLocalProxy: false,
            DirectServer: "1.1.1.1",
            TunnelServer: "9.9.9.10",
            RemoteServer: null,
            RemotePort: null);

        var matching = new AppSettings
        {
            PresetName = "Universal V14 Lite",
            WarpEnabled = true,
            DirectDnsServer = "1.1.1.1",
            TunnelDnsServer = "9.9.9.10",
        }.With(new NetZapret.Core.Rules.EngineChoice { Desync = true, Tunnel = true }).WithDnsMode(DnsMode.Split);

        var same = DnsNow.DescribeLive(matching, Alive(Engine()), liveSplit);
        Assert.StartsWith("Сейчас: прямой Cloudflare (1.1.1.1), туннель Quad9 без фильтра (9.9.9.10), раздельный.", same);
        Assert.DoesNotContain("после перезапуска", same);

        // Пользователь переключил на «Через туннель» + AdGuard, но движки ещё не перезапустил:
        // строка обязана показать реально работающий Split и «→ после перезапуска: …».
        var changed = matching.WithDnsMode(DnsMode.Tunnel) with { TunnelDnsServer = "94.140.14.14" };
        var pending = DnsNow.DescribeLive(changed, Alive(Engine()), liveSplit);
        Assert.StartsWith("Сейчас: прямой Cloudflare (1.1.1.1), туннель Quad9 без фильтра (9.9.9.10), раздельный", pending);
        Assert.Contains("→ после перезапуска:", pending);
        Assert.Contains("94.140.14.14", pending);
        Assert.Contains("через туннель", pending);
    }

    [Fact]
    public void ProxyStrictWithSplitDnsDescribesAndMatchesCompiledTunnelDns()
    {
        var strict = new AppSettings
        {
            PresetName = "Universal V14 Lite",
            WarpEnabled = true,
            DirectDnsServer = "77.88.8.8",
            TunnelDnsServer = "1.1.1.1",
        }.With(new NetZapret.Core.Rules.EngineChoice { Desync = false, Tunnel = true, IgnoreExclusions = true })
         .WithDnsMode(DnsMode.Split);

        var described = DnsNow.Describe(strict, Alive(Engine()), "1.1.1.1");
        Assert.Contains("Cloudflare (1.1.1.1)", described);
        Assert.EndsWith("через туннель.", described);

        var liveTunnel = new NetZapret.Proxy.DnsLiveConfig(
            IsSplit: false,
            IsTunnel: true,
            IsRouter: false,
            IsLocalProxy: false,
            DirectServer: null,
            TunnelServer: "1.1.1.1",
            RemoteServer: "1.1.1.1",
            RemotePort: null);

        var liveText = DnsNow.DescribeLive(strict, Alive(Engine()), liveTunnel);
        Assert.Equal("Сейчас: Cloudflare (1.1.1.1), через туннель.", liveText);
        Assert.DoesNotContain("после перезапуска", liveText);
    }
}

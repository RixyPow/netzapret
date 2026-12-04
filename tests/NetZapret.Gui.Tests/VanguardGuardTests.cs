using NetZapret.Core;
using NetZapret.Core.Diagnostics;
using NetZapret.Core.Rules;
using Xunit;

namespace NetZapret.Gui.Tests;

/// <summary>Предупреждение перед перезапуском движков при активном Riot Vanguard (04.12).</summary>
public sealed class VanguardGuardTests
{
    private static readonly VanguardState Playing = new(true, "VALORANT-Win64-Shipping", true, true);
    private static readonly VanguardState ServiceOnly = new(false, null, true, true);
    private static readonly VanguardState InstalledIdle = new(false, null, false, true);

    [Fact]
    public void WarnsOnlyWhenEnginesWithTunnelAreRunningAndVanguardIsActive()
    {
        var hybrid = new AppSettings
        {
            Mode = OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            SubscriptionUrl = "https://example.test/sub",
        };
        var hybridNoExit = new AppSettings { Mode = OperatingMode.Selective, DesyncEnabled = true, TunnelEnabled = true };
        var desyncOnly = new AppSettings { Mode = OperatingMode.DesyncOnly, DesyncEnabled = true, TunnelEnabled = false, DnsVia = DnsRoute.Direct };
        var desyncWithDnsEngine = new AppSettings { Mode = OperatingMode.DesyncOnly, DesyncEnabled = true, TunnelEnabled = false, DnsVia = DnsRoute.Tunnel };

        Assert.True(VanguardGuard.ShouldWarn(hybrid, enginesRunning: true, Playing));
        Assert.True(VanguardGuard.ShouldWarn(hybrid, enginesRunning: true, ServiceOnly));
        Assert.True(VanguardGuard.ShouldWarn(desyncWithDnsEngine, enginesRunning: true, Playing));

        // Без выхода туннеля или в «Только десинк» без DNS-движка sing-box не запущен, а Monkey на перезапуске не выгружается.
        Assert.False(VanguardGuard.ShouldWarn(hybridNoExit, enginesRunning: true, Playing));
        Assert.False(VanguardGuard.ShouldWarn(desyncOnly, enginesRunning: true, Playing));

        // Остановленные движки и просто установленный драйвер vgk без игры/vgc — без предупреждения.
        Assert.False(VanguardGuard.ShouldWarn(hybrid, enginesRunning: false, Playing));
        Assert.False(VanguardGuard.ShouldWarn(hybrid, enginesRunning: true, InstalledIdle));
    }

    [Fact]
    public void WarningTextNamesGameOrService()
    {
        var gameText = VanguardGuard.WarningText(Playing);
        Assert.NotNull(gameText);
        Assert.Contains("VALORANT-Win64-Shipping", gameText);
        Assert.Contains("перезагрузки", gameText);

        var serviceText = VanguardGuard.WarningText(ServiceOnly);
        Assert.NotNull(serviceText);
        Assert.Contains("vgc.exe", serviceText);

        Assert.Null(VanguardGuard.WarningText(InstalledIdle));
    }
}

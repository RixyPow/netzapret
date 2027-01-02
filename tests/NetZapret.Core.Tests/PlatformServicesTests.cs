using System.Text;
using NetZapret.Core;
using NetZapret.Core.Platform;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class PlatformServicesTests
{
    [Fact]
    public void ParseProcCmdline_joins_nul_separated_args_and_quotes_spaces()
    {
        var raw = Encoding.UTF8.GetBytes("/usr/bin/sing-box\0run\0-c\0/etc/netzapret/my config.json\0");
        Assert.Equal("/usr/bin/sing-box run -c \"/etc/netzapret/my config.json\"", ProcessSnapshot.ParseProcCmdline(raw));

        Assert.Null(ProcessSnapshot.ParseProcCmdline([]));
        Assert.Null(ProcessSnapshot.ParseProcCmdline([0, 0]));
    }

    [Fact]
    public void DeviceIdentity_SanitizeModel_filters_non_ascii_and_falls_back()
    {
        Assert.Equal("ThinkPad X1", DeviceIdentity.SanitizeModel("  ThinkPad X1 \n", "Linux PC"));
        Assert.Equal("Linux PC", DeviceIdentity.SanitizeModel("Модель ПК", "Linux PC"));
        Assert.Equal("Windows PC", DeviceIdentity.SanitizeModel("   ", "Windows PC"));
        Assert.Equal("Linux PC", DeviceIdentity.SanitizeModel(null, "Linux PC"));
    }

    [Fact]
    public void Engine_executables_and_hosts_match_current_os_convention()
    {
        var expectedExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;

        Assert.EndsWith("sing-box" + expectedExt, SingBoxExecutable.Shipped("/opt/nz"), StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("tg-ws-proxy" + expectedExt, TgWsProxy.Executable("/opt/nz"), StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("dnscrypt-proxy" + expectedExt, DnsCrypt.Executable("/opt/nz"), StringComparison.OrdinalIgnoreCase);

        if (OperatingSystem.IsWindows())
            Assert.EndsWith(Path.Combine("drivers", "etc", "hosts"), HostsFile.DefaultPath, StringComparison.OrdinalIgnoreCase);
        else
            Assert.Equal("/etc/hosts", HostsFile.DefaultPath);
    }

    [Fact]
    public void PlatformServices_contracts_have_safe_null_defaults()
    {
        Assert.Null(PlatformServices.Firewall);
        Assert.Null(PlatformServices.Dns);
        Assert.Null(PlatformServices.Process);
        Assert.Null(PlatformServices.Autostart);
    }
}

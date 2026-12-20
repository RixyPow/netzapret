using NetZapret.Core.Diagnostics;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>Чей обход запускает служба — по её командной строке.</summary>
public sealed class OtherBypassTests
{
    [Theory]
    [InlineData(@"""C:\zapret-discord-youtube\bin\winws.exe"" --wf-tcp=80,443 --filter-udp=443", "Zapret (winws)")]
    [InlineData(@"C:\Zapret\winws2.exe --lua-init=@lua\zapret-lib.lua", "Zapret 2 (winws2)")]
    [InlineData(@"""C:\Program Files\GoodbyeDPI\x86_64\goodbyedpi.exe"" -5 --blacklist russia.txt", "GoodbyeDPI")]
    public void Bypass_services_are_recognised(string image, string expected)
    {
        Assert.Equal(expected, OtherBypassScan.Classify(image));
    }

    [Theory]
    [InlineData(@"C:\Windows\system32\svchost.exe -k netsvcs -p")]
    [InlineData(@"\SystemRoot\System32\drivers\WinDivert64.sys")]
    [InlineData(@"""C:\Program Files\winwsreport\agent.exe""")]
    public void Other_services_are_not(string image)
    {
        Assert.Null(OtherBypassScan.Classify(image));
    }

    /// <summary>
    /// Наш собственный winws2 внутри папки установки не должен попадать в «Другие обходы»
    /// даже во время перезапуска с новым PID (отчёт NZ-1A360B, 20.12), а чужой winws2 рядом — должен.
    /// </summary>
    [Fact]
    public void Own_winws_inside_install_root_is_distinguished_from_foreign()
    {
        const string root = @"C:\NetZapret";

        Assert.True(OtherBypassScan.IsOwnWinws("winws2", @"C:\NetZapret\engines\zapret\exe\winws2.exe", root));
        Assert.True(OtherBypassScan.IsOwnWinws("WINWS", @"c:\netzapret\engines\zapret\exe\winws.exe", root + @"\"));
        Assert.False(OtherBypassScan.IsOwnWinws("winws2", @"C:\NetZapret2\engines\zapret\exe\winws2.exe", root));
        Assert.False(OtherBypassScan.IsOwnWinws("winws2", @"C:\Zapret\bin\winws2.exe", root));
        Assert.False(OtherBypassScan.IsOwnWinws("goodbyedpi", @"C:\NetZapret\goodbyedpi.exe", root));
        Assert.False(OtherBypassScan.IsOwnWinws("winws2", null, root));
    }
}

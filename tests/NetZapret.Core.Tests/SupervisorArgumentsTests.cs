using System.Runtime.InteropServices;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Командная строка супервизора: собранная и прочитанная обратно.
/// </summary>
public sealed class SupervisorArgumentsTests
{
    /// <summary>
    /// На Windows расщепляет строку через <c>CommandLineToArgvW</c> — ту же функцию,
    /// которой пользуется ОС; на Linux/macOS использует совместимый разборщик кавычек.
    /// </summary>
    private static string[] SplitLikeOs(string commandLine)
    {
        if (!OperatingSystem.IsWindows())
            return SplitQuotedPortable(commandLine);

        var handle = CommandLineToArgvW("nz.exe " + commandLine, out int count);

        Assert.NotEqual(IntPtr.Zero, handle);

        try
        {
            var parts = new string[count];

            for (int i = 0; i < count; i++)
                parts[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(handle, i * IntPtr.Size))!;

            // Нулевой — имя программы, его супервизору не передают.
            return parts[1..];
        }
        finally
        {
            LocalFree(handle);
        }
    }

    private static string[] SplitQuotedPortable(string commandLine)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        bool hasToken = false;

        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
        }

        if (hasToken)
            result.Add(current.ToString());

        return result.ToArray();
    }

    [DllImport("shell32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CommandLineToArgvW(
        [MarshalAs(UnmanagedType.LPWStr)] string commandLine, out int count);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr handle);

    private static SupervisorHost.Options RoundTrip(AppSettings settings) =>
        SupervisorHost.Parse(SplitLikeOs(SupervisorHost.BuildArguments(settings)));

    [Fact]
    public void A_preset_name_with_a_space_survives()
    {
        var read = RoundTrip(new AppSettings { PresetName = "Universal V8" });

        Assert.Equal("Universal V8", read.Preset);
    }

    [Fact]
    public void A_path_with_spaces_and_cyrillic_survives()
    {
        var settings = new AppSettings
        {
            SubscriptionUrl = "https://panel.example/sub",
            ProxyConfigPath = Path.Combine("Мои документы", "конфиг движка", "singbox.json"),
        };

        var read = RoundTrip(settings);

        Assert.EndsWith(Path.Combine("Мои документы", "конфиг движка", "singbox.json"), read.ProxyConfig);
        Assert.True(Path.IsPathFullyQualified(read.ProxyConfig));
    }

    [Fact]
    public void Desync_turned_off_sends_no_preset()
    {
        var read = RoundTrip(new AppSettings { Mode = OperatingMode.Off });

        Assert.Null(read.Preset);
    }

    [Fact]
    public void Without_a_tunnel_no_proxy_is_sent()
    {
        var read = RoundTrip(new AppSettings { Mode = OperatingMode.DesyncOnly });

        Assert.True(read.NoProxy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Traffic_verification_follows_the_setting(bool asked)
    {
        Assert.Equal(asked, RoundTrip(new AppSettings { VerifyTraffic = asked }).VerifyTraffic);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_log_path_follows_the_setting(bool enabled)
    {
        var read = RoundTrip(new AppSettings { LogsEnabled = enabled });

        Assert.Equal(enabled, read.LogPath is { Length: > 0 });
    }

    [Fact]
    public void A_whole_realistic_setting_survives_the_round_trip()
    {
        var settings = new AppSettings
        {
            SubscriptionUrl = "https://panel.example/sub",
            PresetName = "Universal V8",
            ProxyConfigPath = Path.Combine("runtime", "singbox.json"),
            VerifyTraffic = true,
            LogsEnabled = true,
        };

        var read = RoundTrip(settings);

        Assert.Equal("Universal V8", read.Preset);
        Assert.True(read.VerifyTraffic);
        Assert.False(read.NoProxy);
        Assert.False(read.DnsOnly);
        Assert.EndsWith("singbox.json", read.ProxyConfig);
        Assert.EndsWith("supervisor.log", read.LogPath);
    }

    [Fact]
    public void Desync_alone_with_DNS_through_the_tunnel_asks_for_the_DNS_engine()
    {
        var settings = new AppSettings
        {
            PresetName = "Universal V10",
            ProxyConfigPath = Path.Combine("Мои документы", "конфиг движка", "singbox.json"),
            DnsVia = DnsRoute.Tunnel,
        }.With(new EngineChoice { Desync = true, Tunnel = false });

        var read = RoundTrip(settings);

        Assert.True(read.DnsOnly);
        Assert.False(read.NoProxy);
        Assert.Equal(Path.GetFullPath(settings.ProxyConfigPath), read.ProxyConfig);
        Assert.Equal("Universal V10", read.Preset);
    }

    [Fact]
    public void A_DNS_config_that_did_not_build_leaves_desync_alone()
    {
        var settings = new AppSettings { PresetName = "Universal V10", DnsVia = DnsRoute.Tunnel }
            .With(new EngineChoice { Desync = true, Tunnel = false });

        var read = SupervisorHost.Parse(SplitLikeOs(SupervisorHost.BuildArguments(settings, dnsEngine: false)));

        Assert.True(read.NoProxy);
        Assert.False(read.DnsOnly);
    }

    [Theory]
    [InlineData(DnsRoute.Auto, true)]
    [InlineData(DnsRoute.Direct, false)]
    [InlineData(DnsRoute.Tunnel, false)]
    public void Auto_DNS_reaches_the_supervisor_with_a_tunnel(DnsRoute route, bool expected)
    {
        var settings = new AppSettings
        {
            SubscriptionUrl = "https://example.invalid/sub",
            PresetName = "Universal V10",
            DnsVia = route,
        }.With(new EngineChoice { Desync = true, Tunnel = true });

        Assert.Equal(expected, RoundTrip(settings).DnsViaAuto);
    }

    [Fact]
    public void Encrypted_DNS_reaches_the_supervisor_and_drops_auto()
    {
        var settings = new AppSettings
        {
            SubscriptionUrl = "https://example.invalid/sub",
            PresetName = "Universal V10",
            DnsVia = DnsRoute.Auto,
            DnsCrypt = "anonymized",
        }.With(new EngineChoice { Desync = true, Tunnel = true });

        var read = RoundTrip(settings);

        Assert.Equal(DnsCryptMode.Anonymized, read.DnsCrypt);
        Assert.False(read.DnsViaAuto);
    }

    [Fact]
    public void Encrypted_DNS_without_a_tunnel_runs_the_DNS_engine()
    {
        var settings = new AppSettings { PresetName = "Universal V10", DnsVia = DnsRoute.Direct, DnsCrypt = "dnscrypt" }
            .With(new EngineChoice { Desync = true, Tunnel = false });

        var read = RoundTrip(settings);

        Assert.True(read.DnsOnly);
        Assert.Equal(DnsCryptMode.DnsCrypt, read.DnsCrypt);
    }

    [Fact]
    public void No_encrypted_DNS_no_proxy_for_it()
    {
        var settings = new AppSettings { PresetName = "Universal V10", DnsVia = DnsRoute.Direct }
            .With(new EngineChoice { Desync = true, Tunnel = false });

        Assert.Null(RoundTrip(settings).DnsCrypt);
    }

    [Fact]
    public void Auto_DNS_without_a_tunnel_has_no_switch()
    {
        var settings = new AppSettings { PresetName = "Universal V10", DnsVia = DnsRoute.Auto }
            .With(new EngineChoice { Desync = true, Tunnel = false });

        Assert.False(RoundTrip(settings).DnsViaAuto);
    }

    [Fact]
    public void Telegram_proxy_travels_as_a_switch_without_its_secret()
    {
        var secret = NetZapret.Core.TgWsProxy.NewSecret();
        var settings = new AppSettings { TelegramProxy = true, TelegramProxySecret = secret };

        var arguments = SupervisorHost.BuildArguments(settings);

        Assert.True(RoundTrip(settings).TelegramProxy);
        Assert.DoesNotContain(secret, arguments);
        Assert.False(RoundTrip(new AppSettings()).TelegramProxy);
    }

    [Fact]
    public void Telegram_proxy_kept_by_the_window_is_not_given_to_the_engines()
    {
        var settings = new AppSettings
        {
            TelegramProxy = true,
            TelegramProxyAlways = true,
            TelegramProxySecret = NetZapret.Core.TgWsProxy.NewSecret(),
        };

        Assert.False(RoundTrip(settings).TelegramProxy);
        Assert.True(RoundTrip(settings with { TelegramProxyAlways = false }).TelegramProxy);
    }
}

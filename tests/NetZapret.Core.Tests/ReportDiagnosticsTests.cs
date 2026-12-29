using System.Net;
using NetZapret.Core;
using NetZapret.Core.Diagnostics;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class ReportDiagnosticsTests
{
    [Fact]
    public void WindowsCrashLog_parses_only_netzapret_events_and_formats_details()
    {
        const string xml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System>
                <EventID>1000</EventID>
                <TimeCreated SystemTime="2026-12-10T14:43:46.000Z" />
              </System>
              <EventData>
                <Data Name="AppName">winws2.exe</Data>
                <Data Name="AppVersion">0.0.0.0</Data>
                <Data Name="AppTimeStamp">67540000</Data>
                <Data Name="ModuleName">winws2.exe</Data>
                <Data Name="ModuleVersion">0.0.0.0</Data>
                <Data Name="ModuleTimeStamp">67540000</Data>
                <Data Name="ExceptionCode">c0000005</Data>
                <Data Name="FaultingOffset">0000000000012345</Data>
              </EventData>
            </Event>
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System>
                <EventID>1000</EventID>
                <TimeCreated SystemTime="2026-12-10T14:40:00.000Z" />
              </System>
              <EventData>
                <Data Name="AppName">chrome.exe</Data>
                <Data Name="ModuleName">chrome.dll</Data>
              </EventData>
            </Event>
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System>
                <EventID>1026</EventID>
                <TimeCreated SystemTime="2026-12-10T14:30:00.000Z" />
              </System>
              <EventData>
                <Data>Application: NetZapret.exe
            Exception Info: System.InvalidOperationException</Data>
              </EventData>
            </Event>
            """;

        var entries = WindowsCrashLog.ParseXml(xml);

        Assert.Equal(2, entries.Count);
        Assert.Equal("winws2.exe", entries[0].AppName);
        Assert.Equal("0xc0000005", entries[0].ExceptionCode);
        Assert.Equal("winws2.exe", entries[0].ModuleName);
        Assert.Equal("NetZapret.exe", entries[1].AppName);

        var formatted = WindowsCrashLog.Format(entries);
        Assert.Contains("winws2.exe", formatted);
        Assert.Contains("0xc0000005", formatted);
        Assert.Contains("NetZapret.exe", formatted);
        Assert.DoesNotContain("chrome.exe", formatted);
    }

    [Fact]
    public void ParsePnpTunDevices_extracts_wintun_and_sing_tun_in_ru_and_en()
    {
        const string sample = """
            ИД экземпляра:             PCI\VEN_10EC&DEV_8168
            Описание устройства:       Realtek PCIe GbE Family Controller
            Состояние:                 Запущено

            ИД экземпляра:             SWD\WINTUN\{1111}
            Описание устройства:       Wintun Userspace Tunnel
            Состояние:                 Проблема
            Код проблемы:              38 (0x26)
            Состояние проблемы:        0xC0000365

            Instance ID:               SWD\WINTUN\{2222}
            Device Description:        sing-tun Tunnel
            Status:                    Disconnected
            """;

        var parsed = NetworkSnapshot.ParsePnpTunDevices(sample);

        Assert.Equal(2, parsed.Count);
        Assert.Contains("Wintun Userspace Tunnel", parsed[0]);
        Assert.Contains("38 (0x26)", parsed[0]);
        Assert.Contains("sing-tun Tunnel", parsed[1]);
        Assert.Contains("Disconnected", parsed[1]);
        Assert.All(parsed, l => Assert.DoesNotContain("Realtek", l));
    }

    [Fact]
    public void TgProxyReport_summarizes_last_run_and_never_leaks_secret()
    {
        const string log = """
            [супервизор] === запуск tg-ws-proxy (PID 100, 2026-12-09 01:00:00) ===
            2026-12-09T01:00:01Z  ERROR tg_ws_proxy_rs::proxy: old error from previous run
            [супервизор] === запуск tg-ws-proxy (PID 200, 2026-12-10 15:00:00) ===
            2026-12-10T15:00:01Z  INFO tg_ws_proxy_rs::proxy: [127.0.0.1:49384] DC2m → WS connected via 149.154.167.220
            2026-12-10T15:00:02Z  INFO tg_ws_proxy_rs::proxy: [127.0.0.1:49385] DC2m → pool hit via 149.154.167.220
            2026-12-10T15:00:03Z  INFO tg_ws_proxy_rs::proxy: [127.0.0.1:52811] DC4m WS session closed by client: ↑172.0B  ↓0.0B  0.1s
            2026-12-10T15:00:04Z  INFO tg_ws_proxy_rs::proxy: [127.0.0.1:52836] DC4m IP in cooldown → skipping direct WS to 149.154.167.220
            2026-12-10T15:00:05Z  INFO tg_ws_proxy_rs::proxy: [127.0.0.1:52836] DC4m IP in cooldown → CF proxy pool hit (kws4.ebally.co.uk)
            2026-12-10T15:00:06Z  WARN tg_ws_proxy_rs::proxy: [127.0.0.1:52836] DC4m direct timeout
            """;

        var summary = TgProxyReport.SummarizeLog(log);

        Assert.Equal(0, summary.ErrorLines);
        Assert.Equal(1, summary.WarnLines);
        Assert.Equal(2, summary.ByDc.Count);

        var dc2m = Assert.Single(summary.ByDc, d => d.Dc == "DC2m");
        Assert.Equal(2, dc2m.DirectWs);

        var dc4m = Assert.Single(summary.ByDc, d => d.Dc == "DC4m");
        Assert.Equal(1, dc4m.CfProxy);
        Assert.Equal(1, dc4m.CooldownSkips);
        Assert.Equal(1, dc4m.ZeroDownSessions);

        var settings = new AppSettings
        {
            TelegramProxy = true,
            TelegramProxySecret = "deadbeef0123456789abcdef01234567",
        };
        var text = TgProxyReport.Build(settings, null, null, log, null, machine: false);
        Assert.Contains("DC2m", text);
        Assert.Contains("DC4m", text);
        Assert.DoesNotContain("deadbeef0123456789abcdef01234567", text);
    }

    [Fact]
    public void DiscordVoiceProbe_diagnoses_partial_port_failure_and_gateway_block()
    {
        var ip = IPAddress.Parse("162.159.128.235");
        var controls = new[]
        {
            new VoiceControlResult(443, TcpOk: true, TlsOk: false, null, 2500, "TCP ок, TLS таймаут"),
            new VoiceControlResult(2083, TcpOk: true, TlsOk: true, "TLS 1.2", 1200, "TCP ок, TLS 1.2 ок"),
        };
        var gw = new VoiceControlResult(443, TcpOk: true, TlsOk: false, null, 2500, "TCP ок, TLS таймаут");

        var verdict = DiscordVoiceProbe.Diagnose(ip, controls, udp: null, gateway: gw);

        Assert.Contains("частично: не прошёл порт 443", verdict);
        Assert.Contains("gateway.discord.gg режется на TLS", verdict);
    }

    [Fact]
    public void FormatUptime_formats_days_hours_and_minutes()
    {
        Assert.Equal("2 д 3 ч 15 мин", SupportReport.FormatUptime(new TimeSpan(2, 3, 15, 0)));
        Assert.Equal("5 ч 4 мин", SupportReport.FormatUptime(new TimeSpan(0, 5, 4, 0)));
        Assert.Equal("12 мин", SupportReport.FormatUptime(new TimeSpan(0, 0, 12, 0)));
    }

    [Theory]
    [InlineData("dnscrypt-proxy", @"C:\Program Files\Simple DNSCrypt\dnscrypt-proxy.exe", @"D:\NetZapret", true)]
    [InlineData("dnscrypt-proxy", null, @"D:\NetZapret", true)]
    [InlineData("dnscrypt-proxy", @"D:\NetZapret\engines\dnscrypt-proxy\dnscrypt-proxy.exe", @"D:\NetZapret", false)]
    [InlineData("sing-box", @"C:\Other\sing-box.exe", @"D:\NetZapret", false)]
    [InlineData("winws2", null, @"D:\NetZapret", false)]
    public void IsForeignDnscrypt_distinguishes_external_dnscrypt_from_own(
        string name,
        string? exePath,
        string installRoot,
        bool expectedForeign)
    {
        Assert.Equal(expectedForeign, Doctor.IsForeignDnscrypt(name, exePath, installRoot));
    }

    /// <summary>
    /// Отчёт NZ-31F204 (18.12): чужой winws2.exe / sing-box.exe из другой папки не должен
    /// попадать в «Движки без присмотра» и сниматься супервизором как наш осиротевший движок.
    /// </summary>
    [Theory]
    [InlineData("winws2", @"C:\Zapret\bin\winws2.exe", @"D:\NetZapret", true)]
    [InlineData("winws2", @"D:\NetZapret-old\engines\zapret\exe\winws2.exe", @"D:\NetZapret", true)]
    [InlineData("winws2", @"D:\NetZapret\engines\zapret\exe\winws2.exe", @"D:\NetZapret", false)]
    [InlineData("winws2", null, @"D:\NetZapret", false)]
    [InlineData("sing-box", @"C:\Program Files\v2rayN\bin\sing-box\sing-box.exe", @"D:\NetZapret", true)]
    [InlineData("sing-box", @"D:\NetZapret\engines\sing-box\sing-box.exe", @"D:\NetZapret", false)]
    [InlineData("tg-ws-proxy", @"C:\Other\tg-ws-proxy.exe", @"D:\NetZapret", true)]
    [InlineData("tg-ws-proxy", @"D:\NetZapret\engines\tg-ws-proxy\tg-ws-proxy.exe", @"D:\NetZapret", false)]
    [InlineData("dnscrypt-proxy", null, @"D:\NetZapret", true)]
    [InlineData("dnscrypt-proxy", @"D:\NetZapret\engines\dnscrypt-proxy\dnscrypt-proxy.exe", @"D:\NetZapret", false)]
    public void IsForeignEngineProcess_distinguishes_external_engines_from_own(
        string name,
        string? exePath,
        string installRoot,
        bool expectedForeign)
    {
        Assert.Equal(expectedForeign, Doctor.IsForeignEngineProcess(name, exePath, installRoot));
    }

    [Theory]
    [InlineData("cannot bind 127.0.0.1:1443: os error 10048", 1443)]
    [InlineData("listen tcp 0.0.0.0:1080: bind: address already in use", 1080)]
    [InlineData("cannot bind [::1]:1443: address already in use", 1443)]
    [InlineData("unrelated error without port", null)]
    public void TryExtractBindPort_extracts_local_port(string line, int? expected) =>
        Assert.Equal(expected, EngineErrors.TryExtractBindPort(line));

    [Fact]
    public void DiagnoseAuxService_marks_port_inuse_permanent_and_names_occupier()
    {
        const string fatal = "cannot bind 127.0.0.1:1443: Only one usage of each socket address (os error 10048)";

        var named = EngineErrors.DiagnoseAuxService(
            TgWsProxyService.ServiceName, 1, fatal, "TgWsProxy_windows (PID 11188)");

        Assert.NotNull(named);
        Assert.Equal("NZ-PORT-INUSE", named.Code);
        Assert.True(named.Permanent);
        Assert.Contains("TgWsProxy_windows (PID 11188)", named.Advice);

        var generic = EngineErrors.DiagnoseAuxService(TgWsProxyService.ServiceName, 1, fatal);
        Assert.NotNull(generic);
        Assert.True(generic.Permanent);
        Assert.Contains("другой программой", generic.Advice);
    }

    [Fact]
    public void TryGetExecutablePath_resolves_current_process_on_windows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var path = ProcessSnapshot.TryGetExecutablePath(Environment.ProcessId);
        Assert.False(string.IsNullOrWhiteSpace(path));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void ForeignHostNamesFromLines_extracts_foreign_entries_and_ignores_own_loopback_and_sinkhole()
    {
        string[] lines =
        [
            "# >>> netzapret begin >>>",
            "149.154.167.220 telegram.org",
            "# >>> zapret-gui begin >>>",
            "162.159.138.232 discord.com",
            "# <<< zapret-gui end <<<",
            "# <<< netzapret end <<<",
            "127.0.0.1 localhost",
            "0.0.0.0 ads.example.com",
            "::1 ipv6.local.test",
            "# 142.251.154.13 commented.ytimg.com",
            "162.159.138.232 cdn.discordapp.com",
            "142.251.154.13 i.ytimg.com",
        ];

        var foreign = HostsEditor.ForeignHostNamesFromLines(lines);

        Assert.Contains("discord.com", foreign);
        Assert.Contains("cdn.discordapp.com", foreign);
        Assert.Contains("i.ytimg.com", foreign);
        Assert.DoesNotContain("telegram.org", foreign);
        Assert.DoesNotContain("localhost", foreign);
        Assert.DoesNotContain("ads.example.com", foreign);
        Assert.DoesNotContain("ipv6.local.test", foreign);
        Assert.DoesNotContain("commented.ytimg.com", foreign);
    }

    [Fact]
    public void Doctor_CheckForeignHosts_warns_when_foreign_hosts_override_active_desync_rules()
    {
        var ruleSet = new NetZapret.Core.Rules.RuleSet
        {
            Operating = NetZapret.Core.Rules.OperatingMode.DesyncOnly,
            DefaultMode = NetZapret.Core.Rules.RoutingMode.Desync,
            Rules =
            [
                new NetZapret.Core.Rules.RoutingRule
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "discord.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Desync,
                    Source = NetZapret.Core.Rules.RuleSource.Base,
                },
                new NetZapret.Core.Rules.RoutingRule
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "*.ytimg.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Desync,
                    Source = NetZapret.Core.Rules.RuleSource.Base,
                },
                new NetZapret.Core.Rules.RoutingRule
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "steampowered.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Direct,
                    Source = NetZapret.Core.Rules.RuleSource.Base,
                },
            ],
        };
        foreach (var r in ruleSet.Rules)
            r.Compile();
        var engine = new NetZapret.Core.Rules.RuleEngine(ruleSet);
        var settings = new AppSettings { DesyncEnabled = true, TunnelEnabled = false };

        var warn = Doctor.CheckForeignHosts(
            settings,
            engine,
            ["discord.com", "i.ytimg.com", "steampowered.com", "unrelated.example.org"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "telegram.org" });

        Assert.NotNull(warn);
        Assert.Equal(DoctorLevel.Warn, warn.Level);
        Assert.Contains("discord.com", warn.Text);
        Assert.Contains("i.ytimg.com", warn.Text);
        Assert.DoesNotContain("steampowered.com", warn.Text);
        Assert.DoesNotContain("unrelated.example.org", warn.Text);

        // Если имя уже прибито в нашем блоке или десинк выключен — лишней оговорки нет.
        var coveredByOwn = Doctor.CheckForeignHosts(
            settings,
            engine,
            ["discord.com"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "discord.com" });
        Assert.Null(coveredByOwn);

        var desyncOff = Doctor.CheckForeignHosts(
            new AppSettings { DesyncEnabled = false, TunnelEnabled = true },
            engine,
            ["discord.com"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.Null(desyncOff);

        var flowsealWarn = Doctor.CheckForeignHosts(
            settings,
            engine,
            ["discord.com"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            fromFlowseal: true);
        Assert.NotNull(flowsealWarn);
        Assert.Contains("Flowseal", flowsealWarn.Text);
    }

    [Fact]
    public void Doctor_CheckForeignHosts_catches_default_desync_domains_covered_by_preset_zones()
    {
        // Сценарий NZ-511935 (14.12): в базовом rules.yaml Discord идёт через default: desync
        // (без явного правила), а чужие записи Flowseal в hosts выводят его в desync-exclude.txt.
        var ruleSet = new NetZapret.Core.Rules.RuleSet
        {
            Operating = NetZapret.Core.Rules.OperatingMode.DesyncOnly,
            DefaultMode = NetZapret.Core.Rules.RoutingMode.Desync,
            Rules =
            [
                new NetZapret.Core.Rules.RoutingRule
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "steampowered.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Direct,
                    Source = NetZapret.Core.Rules.RuleSource.Base,
                },
            ],
        };
        foreach (var r in ruleSet.Rules)
            r.Compile();
        var engine = new NetZapret.Core.Rules.RuleEngine(ruleSet);
        var settings = new AppSettings { DesyncEnabled = true, TunnelEnabled = false };

        var presetPath = Path.Combine(Path.GetTempPath(), $"nz-foreign-hosts-{Guid.NewGuid():N}.txt");
        NetZapret.Zapret.ZapretPreset preset;
        try
        {
            File.WriteAllText(presetPath, """
                --wf-tcp-out=443
                --new
                --name=Исключения (RU сайты)
                --filter-tcp=443
                --hostlist-domains=ru
                --lua-desync=pass
                --new
                --name=discord.com
                --filter-tcp=443
                --hostlist-domains=discord.com,discordapp.com,discordapp.net
                --lua-desync=multidisorder:pos=1,midsld
                """);
            preset = new NetZapret.Zapret.PresetReader().Load(presetPath);
        }
        finally
        {
            if (File.Exists(presetPath))
                File.Delete(presetPath);
        }
        var zones = NetZapret.Zapret.PresetZones.Build(preset, zapretRoot: null);

        var warn = Doctor.CheckForeignHosts(
            settings,
            engine,
            ["discord.com", "cdn.discordapp.com", "media.discordapp.net", "steampowered.com", "example.ru", "myapp.local"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            fromFlowseal: true,
            presetZones: zones);

        Assert.NotNull(warn);
        Assert.Equal(DoctorLevel.Warn, warn.Level);
        Assert.Contains("discord.com", warn.Text);
        Assert.Contains("cdn.discordapp.com", warn.Text);
        Assert.Contains("media.discordapp.net", warn.Text);
        Assert.Contains("Flowseal", warn.Text);
        Assert.DoesNotContain("steampowered.com", warn.Text);
        Assert.DoesNotContain("example.ru", warn.Text);
        Assert.DoesNotContain("myapp.local", warn.Text);
    }

    [Fact]
    public void Doctor_CheckForeignHosts_skips_pass_rules_and_prioritizes_key_services()
    {
        // Сценарий NZ-BEFD6F и NZ-0A5577 (15.12): github.txt имеет mode: desync, recipe: pass —
        // 19 доменов GitHub не должны вытеснять discord.com / telegram.org в хвост «и ещё N».
        var ruleSet = new NetZapret.Core.Rules.RuleSet
        {
            Operating = NetZapret.Core.Rules.OperatingMode.Selective,
            DefaultMode = NetZapret.Core.Rules.RoutingMode.Desync,
            Rules =
            [
                new NetZapret.Core.Rules.RoutingRule
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "*.github.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Desync,
                    Recipe = "pass",
                    Source = NetZapret.Core.Rules.RuleSource.Base,
                },
                new NetZapret.Core.Rules.RoutingRule
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "*.githubusercontent.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Desync,
                    Recipe = "pass",
                    Source = NetZapret.Core.Rules.RuleSource.Base,
                },
                new NetZapret.Core.Rules.RoutingRule
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "*.telesco.pe",
                    Mode = NetZapret.Core.Rules.RoutingMode.Desync,
                    Source = NetZapret.Core.Rules.RuleSource.Base,
                },
                new NetZapret.Core.Rules.RoutingRule
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "*.telegram.org",
                    Mode = NetZapret.Core.Rules.RoutingMode.Desync,
                    Source = NetZapret.Core.Rules.RuleSource.Base,
                },
                new NetZapret.Core.Rules.RoutingRule
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "*.discord.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Desync,
                    Source = NetZapret.Core.Rules.RuleSource.Base,
                },
            ],
        };
        foreach (var r in ruleSet.Rules)
            r.Compile();
        var engine = new NetZapret.Core.Rules.RuleEngine(ruleSet);
        var settings = new AppSettings { DesyncEnabled = true, TunnelEnabled = true };

        var foreign = new[]
        {
            "github.com",
            "raw.githubusercontent.com",
            "objects.githubusercontent.com",
            "cdn1.telesco.pe",
            "cdn2.telesco.pe",
            "cdn3.telesco.pe",
            "cdn4.telesco.pe",
            "cdn5.telesco.pe",
            "cdn6.telesco.pe",
            "telegram.org",
            "discord.com",
            "updates.discord.com",
        };

        var warn = Doctor.CheckForeignHosts(
            settings,
            engine,
            foreign,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            fromFlowseal: true);

        Assert.NotNull(warn);
        Assert.DoesNotContain("github.com", warn.Text);
        Assert.DoesNotContain("githubusercontent.com", warn.Text);
        Assert.Contains("discord.com", warn.Text);
        Assert.Contains("updates.discord.com", warn.Text);
        Assert.Contains("telegram.org", warn.Text);
        Assert.True(warn.Text.IndexOf("discord.com", StringComparison.Ordinal) < warn.Text.IndexOf("telegram.org", StringComparison.Ordinal));
    }

    [Fact]
    public void Doctor_CheckForeignHosts_warns_when_foreign_hosts_override_vpn_routed_domains_in_hybrid()
    {
        // Сценарий NZ-6A71C6 (20.12.2026): в «Гибриде» discord.com стоит «через VPN» (discord-api.txt),
        // а updates.discord.com — «десинк». Чужие строки hosts подменяют FakeIP прямым IP и ломают VPN.
        var ruleSet = new NetZapret.Core.Rules.RuleSet
        {
            Operating = NetZapret.Core.Rules.OperatingMode.Selective,
            DefaultMode = NetZapret.Core.Rules.RoutingMode.Desync,
            Rules =
            [
                new NetZapret.Core.Rules.RoutingRule
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "updates.discord.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Desync,
                    Source = NetZapret.Core.Rules.RuleSource.Base,
                },
                new NetZapret.Core.Rules.RoutingRule
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "discord.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Proxy,
                    Source = NetZapret.Core.Rules.RuleSource.User,
                },
            ],
        };
        foreach (var r in ruleSet.Rules)
            r.Compile();
        var engine = new NetZapret.Core.Rules.RuleEngine(ruleSet);
        var hybrid = new AppSettings
        {
            Mode = NetZapret.Core.Rules.OperatingMode.Selective,
            DesyncEnabled = true,
            TunnelEnabled = true,
            WarpEnabled = true,
        };

        // 1) Только VPN-домен в чужом hosts.
        var vpnOnly = Doctor.CheckForeignHosts(
            hybrid,
            engine,
            ["discord.com"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            fromFlowseal: true);

        Assert.NotNull(vpnOnly);
        Assert.Equal(DoctorLevel.Warn, vpnOnly.Level);
        Assert.Contains("через VPN", vpnOnly.Text);
        Assert.Contains("discord.com", vpnOnly.Text);
        Assert.Contains("мимо VPN", vpnOnly.Text);
        Assert.Contains("Flowseal", vpnOnly.Text);

        // 2) Одновременно VPN-домен и десинк-домен (точный кейс NZ-6A71C6).
        var both = Doctor.CheckForeignHosts(
            hybrid,
            engine,
            ["discord.com", "updates.discord.com"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            fromFlowseal: true);

        Assert.NotNull(both);
        Assert.Contains("правил VPN (discord.com)", both.Text);
        Assert.Contains("десинка (updates.discord.com)", both.Text);
        Assert.Contains("мимо VPN", both.Text);

        // 3) Если туннель без выхода (TunnelCarriesRoutes == false), правило Proxy идёт напрямую (Direct):
        //    для одного discord.com ложной оговорки про VPN нет, а updates.discord.com ловится как десинк.
        var noTunnelSettings = hybrid with { WarpEnabled = false, SubscriptionUrl = null };
        Assert.Null(Doctor.CheckForeignHosts(
            noTunnelSettings,
            engine,
            ["discord.com"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)));

        var noTunnelDesync = Doctor.CheckForeignHosts(
            noTunnelSettings,
            engine,
            ["discord.com", "updates.discord.com"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.NotNull(noTunnelDesync);
        Assert.DoesNotContain("мимо VPN", noTunnelDesync.Text);
        Assert.DoesNotContain("discord.com,", noTunnelDesync.Text);
        Assert.Contains("updates.discord.com", noTunnelDesync.Text);
        Assert.Contains("правил десинка", noTunnelDesync.Text);
    }

    [Fact]
    public void Doctor_CheckDeadSpecialPins_flags_orphaned_relay_pin_as_bad_and_service_pin_as_warn()
    {
        // Сценарий NZ-306BA7 (15.12): осиротевшее правило *.discord.com (special: relay-pin, mode: direct)
        // при 0 из 4 строк в hosts молча отключает и десинк, и VPN для Discord.
        var hostsPath = Path.Combine(Path.GetTempPath(), $"nz-dead-pins-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(hostsPath, "127.0.0.1 localhost\n87.228.47.204 alive.example.com\n9.9.9.9 moved.example.com\n");

            var entries = new List<NetZapret.Core.Rules.UserRuleEntry>
            {
                new()
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "*.discord.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Direct,
                    Special = NetZapret.Core.Rules.RouteSpecial.RelayPin,
                    Pin = "автоподбор",
                    PinHosts = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["discord.com"] = ["162.159.136.232"],
                        ["updates.discord.com"] = ["162.159.128.233"],
                    },
                },
                new()
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "*.alive.example.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Direct,
                    Special = NetZapret.Core.Rules.RouteSpecial.RelayPin,
                    Pin = "Comss",
                    PinHosts = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["alive.example.com"] = ["87.228.47.204"],
                    },
                },
                new()
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "*.moved.example.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Direct,
                    Special = NetZapret.Core.Rules.RouteSpecial.RelayPin,
                    Pin = "Comss",
                    PinHosts = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["moved.example.com"] = ["1.2.3.4"],
                    },
                },
                new()
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "*.disabled.example.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Direct,
                    Enabled = false,
                    Special = NetZapret.Core.Rules.RouteSpecial.RelayPin,
                    Pin = "автоподбор",
                    PinHosts = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["disabled.example.com"] = ["1.2.3.4"],
                    },
                },
                new()
                {
                    Match = NetZapret.Core.Rules.MatchKind.Domain,
                    Value = "*.svc.example.com",
                    Mode = NetZapret.Core.Rules.RoutingMode.Desync,
                    Special = NetZapret.Core.Rules.RouteSpecial.ServicePin,
                    Pin = "svc-test",
                },
            };

            var solutions = new List<NetZapret.Proxy.PinSolution>
            {
                new()
                {
                    Id = "svc-test",
                    Name = "Тест сервиса",
                    Pins = [new NetZapret.Proxy.PinSolutionGroup(["162.159.137.232"], ["svc.example.com"])],
                },
            };

            var checks = Doctor.CheckDeadSpecialPins(entries, hostsPath, solutions);
            Assert.Equal(2, checks.Count);

            var bad = Assert.Single(checks, c => c.Level == DoctorLevel.Bad);
            Assert.False(bad.OfferReport);
            Assert.Contains("discord.com", bad.Text);
            Assert.Contains("0 из 2", bad.Text);
            Assert.DoesNotContain("alive.example.com", bad.Text);
            Assert.DoesNotContain("moved.example.com", bad.Text);
            Assert.DoesNotContain("disabled.example.com", bad.Text);

            var svcWarn = Assert.Single(checks, c => c.Level == DoctorLevel.Warn);
            Assert.Contains("svc.example.com", svcWarn.Text);
            Assert.Contains("0 из 1", svcWarn.Text);
        }
        finally
        {
            if (File.Exists(hostsPath))
                File.Delete(hostsPath);
        }
    }

    [Fact]
    public void Doctor_CheckStaleShield_warns_about_leftover_excluded_domains()
    {
        Assert.Null(Doctor.CheckStaleShield([]));

        var warn = Doctor.CheckStaleShield(["cdn.discordapp.com", "media.discordapp.net"]);
        Assert.NotNull(warn);
        Assert.Equal(DoctorLevel.Warn, warn.Level);
        Assert.Contains("desync-exclude.txt", warn.Text);
        Assert.Contains("cdn.discordapp.com", warn.Text);
    }

    [Fact]
    public void SecuritySoftware_Match_detects_network_accelerators_and_checkpoint()
    {
        var found = SecuritySoftware.Match(
        [
            "explorer",
            "KillerNetworkService",
            "RivetDynamicBandwidthManagement",
            "SmartByteNetworkService",
            "epwd",
            "tracSrvWrapper",
        ]);

        var names = found.Select(f => f.Name).ToList();
        Assert.Equal(3, names.Count);
        Assert.Contains("Killer Network Service", names);
        Assert.Contains("SmartByte", names);
        Assert.Contains("Check Point", names);
    }

    [Fact]
    public void EphemeralProcesses_tracks_registered_probe_pids()
    {
        const int fakePid = 999_881;
        try
        {
            Assert.False(EphemeralProcesses.IsRegistered(fakePid));
            EphemeralProcesses.Register(fakePid);
            Assert.True(EphemeralProcesses.IsRegistered(fakePid));
            Assert.Contains(fakePid, EphemeralProcesses.Snapshot());
        }
        finally
        {
            EphemeralProcesses.Unregister(fakePid);
        }

        Assert.False(EphemeralProcesses.IsRegistered(fakePid));
    }

    [Fact]
    public void WinwsRuntimeStats_captures_current_process_and_flags_elevated_load()
    {
        var live = WinwsRuntimeStats.TryCapture(Environment.ProcessId);
        Assert.NotNull(live);
        Assert.Equal(Environment.ProcessId, live.ProcessId);
        Assert.True(live.TotalCpuSeconds >= 0);
        Assert.Contains($"PID {Environment.ProcessId}", live.FormatSummaryLine());

        var calm = new WinwsRuntimeStats
        {
            ProcessId = 42,
            Uptime = TimeSpan.FromMinutes(10),
            KernelSeconds = 12.0,
            UserSeconds = 2.0,
            OtherOps = 60_000,
            OtherTransferBytes = 6_000_000,
            ReadOps = 700,
            WriteOps = 30,
            WorkingSetMb = 32,
        };
        Assert.False(calm.LooksElevated);
        Assert.DoesNotContain("[!]", calm.FormatSummaryLine());
        Assert.Contains("OtherOps 60000 (100/с, 100 Б/оп)", calm.FormatSummaryLine());

        var storm = calm with { OtherOps = 2_400_000, KernelSeconds = 180.0 };
        Assert.True(storm.LooksElevated);
        Assert.Contains("[!]", storm.FormatSummaryLine());

        // На первых 30 с после старта (чтение russia-blacklist.txt) ложного предупреждения нет.
        var starting = storm with { Uptime = TimeSpan.FromSeconds(10) };
        Assert.False(starting.LooksElevated);
    }

    [Fact]
    public void NetworkSnapshot_defender_exclusion_and_wfp_filter_helpers_work()
    {
        Assert.True(NetworkSnapshot.IsCoveredByDefenderExclusion([@"C:\Tools\NetZapret"], @"C:\Tools\NetZapret"));
        Assert.True(NetworkSnapshot.IsCoveredByDefenderExclusion([@"C:\Tools\"], @"C:\Tools\NetZapret"));
        Assert.False(NetworkSnapshot.IsCoveredByDefenderExclusion([@"C:\Tools\NetZapret"], @"C:\Tools\NetZapret2"));
        Assert.False(NetworkSnapshot.IsCoveredByDefenderExclusion([@"D:\Games"], @"C:\Tools\NetZapret"));

        Assert.True(NetworkSnapshot.IsBuiltInWfpProvider("Microsoft Corporation", null));
        Assert.True(NetworkSnapshot.IsBuiltInWfpProvider("Windows Firewall", "mpssvc"));
        Assert.False(NetworkSnapshot.IsBuiltInWfpProvider("Cloudflare WARP WFP Provider", "CloudflareWARP"));
        Assert.False(NetworkSnapshot.IsBuiltInWfpProvider("Kaspersky WFP Filter", "AVP"));

        if (OperatingSystem.IsWindows())
        {
            var privs = NetworkSnapshot.ProcessPrivileges().ToList();
            Assert.Contains(privs, l => l.StartsWith("права администратора:", StringComparison.Ordinal));
            Assert.Contains(privs, l => l.StartsWith("SeLoadDriverPrivilege:", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void SupportReport_ExtractWintunSetupApiSections_keeps_only_last_wintun_blocks()
    {
        const string sample = """
            >>>  [Device Install (Hardware initiated) - USB\VID_0001]
            >>>  Section start 2026/12/01 10:00:00.000
                 dvi: unrelated usb device
            <<<  [Exit status: SUCCESS]

            >>>  [Device Install (DiInstallDevice) - SWD\WINTUN\1]
            >>>  Section start 2026/12/10 10:00:00.000
                 dvi: Wintun block 1
            <<<  [Exit status: FAILURE(0x00000522)]

            >>>  [Device Install (DiInstallDevice) - SWD\WINTUN\2]
            >>>  Section start 2026/12/11 10:00:00.000
                 dvi: Wintun block 2
            <<<  [Exit status: SUCCESS]

            >>>  [Device Install (DiInstallDevice) - SWD\WINTUN\3]
            >>>  Section start 2026/12/12 10:00:00.000
                 dvi: netzapret0 adapter
            <<<  [Exit status: FAILURE(0x00000002)]

            >>>  [Device Install (DiInstallDevice) - SWD\WINTUN\4]
            >>>  Section start 2026/12/15 10:00:00.000
                 dvi: Wintun block 4
            <<<  [Exit status: FAILURE(0x00000522)]
            """;

        var extracted = SupportReport.ExtractWintunSetupApiSections(sample, maxSections: 2);
        Assert.NotNull(extracted);
        Assert.DoesNotContain("unrelated usb", extracted);
        Assert.DoesNotContain("Wintun block 1", extracted);
        Assert.DoesNotContain("Wintun block 2", extracted);
        Assert.Contains("netzapret0 adapter", extracted);
        Assert.Contains("Wintun block 4", extracted);
        Assert.Null(SupportReport.ExtractWintunSetupApiSections(">>>  [USB]\n<<<  [Exit status: SUCCESS]"));
    }

    [Fact]
    public void SupportReport_SingBoxSummary_includes_dns_and_tun_address_without_secrets()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"nz-sb-summary-{Guid.NewGuid():N}.json");
        try
        {
            const string json = """
                {
                  "inbounds": [
                    {
                      "type": "tun",
                      "tag": "tun-in",
                      "interface_name": "netzapret0",
                      "address": ["172.19.0.1/30"],
                      "mtu": 1400,
                      "auto_route": true,
                      "stack": "gvisor",
                      "route_address": ["172.19.0.2/32", "198.18.0.0/15"]
                    }
                  ],
                  "dns": {
                    "servers": [
                      { "tag": "remote", "type": "https", "server": "8.8.4.4" },
                      { "tag": "fakeip", "type": "fakeip" }
                    ],
                    "rules": [{ "outbound": "any", "server": "local" }],
                    "final": "remote"
                  },
                  "outbounds": [
                    { "type": "vless", "tag": "secret-node", "uuid": "11111111-2222-3333-4444-555555555555" },
                    { "type": "direct", "tag": "direct" }
                  ],
                  "route": {
                    "final": "direct",
                    "auto_detect_interface": true,
                    "default_domain_resolver": "local",
                    "rules": []
                  }
                }
                """;
            File.WriteAllText(tmp, json);
            var summary = SupportReport.SingBoxSummary(tmp, tmp + ".missing", json);

            Assert.Contains("addr=172.19.0.1/30", summary);
            Assert.Contains("route_address=2", summary);
            Assert.Contains("DNS: серверы [remote:https, fakeip:fakeip], правил 1, final=remote", summary);
            Assert.Contains("default_domain_resolver=local", summary);
            Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", summary);
            Assert.DoesNotContain("secret-node", summary);
        }
        finally
        {
            if (File.Exists(tmp))
                File.Delete(tmp);
        }
    }

    [Fact]
    public void FindOrphanProcesses_eliminates_startup_and_shutdown_races_while_keeping_real_orphans()
    {
        var root = @"C:\!Soft\NetZapret";
        var ownWinws = @"C:\!Soft\NetZapret\engines\zapret\exe\winws2.exe";

        // 1. Порядок: listProcesses вызывается ДО readKnownPids; если кандидатов нет, паузы нет.
        var order = new List<string>();
        bool delayed = false;
        var healthy = Doctor.FindOrphanProcesses(
            () => { order.Add("list"); return [new ProcessSnapshot.ProcessEntry(380, "winws2")]; },
            () => { order.Add("state"); return new HashSet<int> { 380 }; },
            _ => ownWinws,
            _ => false,
            root,
            () => delayed = true,
            out _);
        Assert.Empty(healthy);
        Assert.False(delayed);
        Assert.Equal(["list", "state"], order);

        // 2. Гонка старта (NZ-777856): на 1-м проходе PID 380 ещё не записался в state,
        // после короткой паузы на 2-м проходе он уже в state — ложной «сироты» нет.
        int statePass = 0;
        delayed = false;
        var startupRace = Doctor.FindOrphanProcesses(
            () => [new ProcessSnapshot.ProcessEntry(380, "winws2")],
            () => ++statePass == 1 ? new HashSet<int>() : new HashSet<int> { 380 },
            _ => ownWinws,
            _ => false,
            root,
            () => delayed = true,
            out _);
        Assert.Empty(startupRace);
        Assert.True(delayed);

        // 3. Гонка остановки: на 1-м проходе winws2 ещё дозавершается, к 2-му вышел сам.
        int listPass = 0;
        var shutdownRace = Doctor.FindOrphanProcesses(
            () => ++listPass == 1 ? [new ProcessSnapshot.ProcessEntry(380, "winws2")] : [],
            () => new HashSet<int>(),
            _ => ownWinws,
            _ => false,
            root,
            () => { },
            out _);
        Assert.Empty(shutdownRace);

        // 4. Настоящая сирота переживает перепроверку и попадает в список.
        var realOrphan = Doctor.FindOrphanProcesses(
            () => [new ProcessSnapshot.ProcessEntry(777, "winws2")],
            () => new HashSet<int>(),
            _ => ownWinws,
            _ => false,
            root,
            () => { },
            out _);
        Assert.Equal(["winws2 (PID 777)"], realOrphan);
    }

    [Fact]
    public async Task DohResolver_CandidatesIpFirstAsync_queries_ip_endpoints_first_and_skips_stubs()
    {
        var visited = new List<string>();
        using var handler1 = new StubHttpHandler(req =>
        {
            var host = req.RequestUri!.Host;
            visited.Add(host);
            if (host == "1.1.1.1")
                return JsonResponse("""{"Status":0,"Answer":[{"type":1,"data":"127.0.0.1"}]}""");
            if (host == "8.8.4.4")
                return JsonResponse("""{"Status":0,"Answer":[{"type":1,"data":"142.250.185.46"}]}""");
            throw new InvalidOperationException("Доменный DoH не должен опрашиваться после чистого ответа по IP");
        });
        using var http1 = new HttpClient(handler1);

        var first = await NetZapret.Proxy.DohResolver.CandidatesIpFirstAsync(
            "youtube.com", http1, includeTcpFallback: false, CancellationToken.None);

        Assert.Equal(["142.250.185.46"], first);
        Assert.Equal(["1.1.1.1", "8.8.4.4"], visited);

        // Если 1.1.1.1 и 8.8.4.4 оба недоступны, срабатывает резервный IP-резолвер AdGuard (94.140.14.14)
        // без обращения к системному DNS.
        var visitedAdGuard = new List<string>();
        using var handlerAdGuard = new StubHttpHandler(req =>
        {
            var host = req.RequestUri!.Host;
            visitedAdGuard.Add(host);
            if (host is "1.1.1.1" or "8.8.4.4")
                throw new HttpRequestException("simulated block of 1.1.1.1 and 8.8.4.4");
            if (host == "94.140.14.14")
                return JsonResponse("""{"Status":0,"Answer":[{"type":1,"data":"93.184.216.34"}]}""");
            throw new InvalidOperationException("После ответа 94.140.14.14 дальнейшие узлы не должны опрашиваться");
        });
        using var httpAdGuard = new HttpClient(handlerAdGuard);

        var viaAdGuard = await NetZapret.Proxy.DohResolver.CandidatesIpFirstAsync(
            "example.com", httpAdGuard, includeTcpFallback: false, CancellationToken.None);

        Assert.Equal(["93.184.216.34"], viaAdGuard);
        Assert.Equal(["1.1.1.1", "8.8.4.4", "94.140.14.14"], visitedAdGuard);

        var visitedResolveByIp = new List<string>();
        using var handlerResolveByIp = new StubHttpHandler(req =>
        {
            var host = req.RequestUri!.Host;
            visitedResolveByIp.Add(host);
            if (host is "1.1.1.1" or "8.8.4.4" or "94.140.14.14")
                throw new HttpRequestException("simulated timeout");
            if (host == "1.0.0.1")
                return JsonResponse("""{"Status":0,"Answer":[{"type":1,"data":"203.0.113.55"}]}""");
            throw new InvalidOperationException("Неожиданный узел в ResolveByIpAsync: " + host);
        });
        using var httpResolveByIp = new HttpClient(handlerResolveByIp);

        var resolvedByIp = await NetZapret.Proxy.DohResolver.ResolveByIpAsync(
            "example.com", httpResolveByIp, CancellationToken.None);

        Assert.Equal("203.0.113.55", resolvedByIp);
        Assert.Equal(["1.1.1.1", "8.8.4.4", "94.140.14.14", "1.0.0.1"], visitedResolveByIp);

        // Если все IP-эндпоинты недоступны, срабатывает запасной переход на доменный DoH.
        var visitedFallback = new List<string>();
        using var handler2 = new StubHttpHandler(req =>
        {
            var host = req.RequestUri!.Host;
            visitedFallback.Add(host);
            if (host is "1.1.1.1" or "8.8.4.4" or "94.140.14.14" or "1.0.0.1")
                throw new HttpRequestException("simulated timeout");
            return JsonResponse("""{"Status":0,"Answer":[{"type":1,"data":"93.184.216.34"}]}""");
        });
        using var http2 = new HttpClient(handler2);

        var second = await NetZapret.Proxy.DohResolver.CandidatesIpFirstAsync(
            "example.com", http2, includeTcpFallback: false, CancellationToken.None);

        Assert.Equal(["93.184.216.34"], second);
        Assert.Equal(["1.1.1.1", "8.8.4.4", "94.140.14.14", "1.0.0.1", "cloudflare-dns.com"], visitedFallback);
    }

    /// <summary>
    /// Отчёт NZ-1A360B (20.12): «Диагностика» предупреждает о стороннем или мёртвом системном
    /// прокси Windows (например 127.0.0.1:9697 без слушателя), но не ругается на наш включённый LocalProxy.
    /// </summary>
    [Fact]
    public void Doctor_CheckSystemProxy_warns_on_dead_or_foreign_proxy_and_skips_own_local_proxy()
    {
        var baseSettings = new AppSettings { LocalProxyOn = false, LocalProxyPort = 2080 };
        var ownProxySettings = new AppSettings { LocalProxyOn = true, LocalProxyPort = 2080 };

        Assert.Null(Doctor.CheckSystemProxy(baseSettings, enabled: false, "127.0.0.1:9697", _ => false));
        Assert.Null(Doctor.CheckSystemProxy(baseSettings, enabled: true, "   ", _ => false));
        Assert.Null(Doctor.CheckSystemProxy(ownProxySettings, enabled: true, "127.0.0.1:2080", _ => false));
        Assert.Null(Doctor.CheckSystemProxy(ownProxySettings, enabled: true, "http=127.0.0.1:2080;https=localhost:2080", _ => false));

        var dead = Doctor.CheckSystemProxy(baseSettings, enabled: true, "127.0.0.1:9697", _ => false);
        Assert.NotNull(dead);
        Assert.Equal(DoctorLevel.Warn, dead.Level);
        Assert.Contains("127.0.0.1:9697", dead.Text);
        Assert.Contains("9697", dead.Text);
        Assert.Contains("никто не слушает", dead.Text);
        Assert.Equal("ms-settings:network-proxy", dead.Open);

        var activeForeign = Doctor.CheckSystemProxy(
            baseSettings,
            enabled: true,
            "http=user:topsecret@127.0.0.1:9697;https=user:topsecret@127.0.0.1:9697",
            _ => true);
        Assert.NotNull(activeForeign);
        Assert.Equal(DoctorLevel.Warn, activeForeign.Level);
        Assert.Contains("сторонний системный прокси", activeForeign.Text);
        Assert.DoesNotContain("topsecret", activeForeign.Text);
        Assert.Contains("<учётка скрыта>", activeForeign.Text);
        Assert.Equal("ms-settings:network-proxy", activeForeign.Open);

        var remote = Doctor.CheckSystemProxy(baseSettings, enabled: true, "10.0.0.1:3128", _ => false);
        Assert.NotNull(remote);
        Assert.Equal(DoctorLevel.Warn, remote.Level);
        Assert.Contains("сторонний системный прокси", remote.Text);
        Assert.DoesNotContain("никто не слушает", remote.Text);
    }

    /// <summary>
    /// Личный отчёт 20.12: при запуске <c>pnputil.exe</c> из GUI без консоли русская Windows
    /// отдаёт вывод в CP1251, а не в OEM CP866 — декодер обязан узнавать обе кодировки и не терять Wintun/sing-tun.
    /// </summary>
    [Fact]
    public void DecodePnpUtilOutput_recognises_cp1251_cp866_and_ascii_wintun_devices()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

        const string russianSample =
            "Служебная программа PnP (Майкрософт)\r\n\r\n" +
            "ИД экземпляра:                SWD\\Wintun\\{11111111-2222-3333-4444-555555555555}\r\n" +
            "Описание устройства:         sing-tun Tunnel\r\n" +
            "Имя класса:                 Net\r\n" +
            "Состояние:                     Запущено\r\n\r\n" +
            "ИД экземпляра:                ROOT\\WINTUN\\0000\r\n" +
            "Описание устройства:         Wintun Userspace Tunnel\r\n" +
            "Состояние:                     Отключено\r\n";

        var cp1251Bytes = System.Text.Encoding.GetEncoding(1251).GetBytes(russianSample);
        var cp866Bytes = System.Text.Encoding.GetEncoding(866).GetBytes(russianSample);

        var from1251 = NetworkSnapshot.ParsePnpTunDevices(NetworkSnapshot.DecodePnpUtilOutput(cp1251Bytes));
        var from866 = NetworkSnapshot.ParsePnpTunDevices(NetworkSnapshot.DecodePnpUtilOutput(cp866Bytes));

        Assert.Equal(2, from1251.Count);
        Assert.Contains(from1251, l => l.Contains("sing-tun Tunnel") && l.Contains("Запущено"));
        Assert.Contains(from1251, l => l.Contains("Wintun Userspace Tunnel") && l.Contains("Отключено"));
        Assert.Equal(from1251, from866);
    }

    [Fact]
    public void IsBuiltInWfpProvider_filters_russian_microsoft_corporation_and_keeps_third_party()
    {
        Assert.True(NetworkSnapshot.IsBuiltInWfpProvider("Корпорация Майкрософт", null));
        Assert.True(NetworkSnapshot.IsBuiltInWfpProvider("Корпорация Майкрософт (IKEEXT)", "IKEEXT"));
        Assert.False(NetworkSnapshot.IsBuiltInWfpProvider("WinDivert", null));
        Assert.False(NetworkSnapshot.IsBuiltInWfpProvider("Kaspersky Endpoint", "AVP"));
    }

    [Theory]
    [InlineData(0, "0 МБ")]
    [InlineData(512 * 1024, "<1 МБ")]
    [InlineData(1012 * 1024, "<1 МБ")]
    [InlineData(1024 * 1024, "1 МБ")]
    [InlineData(55L * 1024 * 1024, "55 МБ")]
    public void FormatProcessMemory_shows_less_than_1mb_for_lightweight_processes(long bytes, string expected) =>
        Assert.Equal(expected, SupportReport.FormatProcessMemory(bytes));

    [Theory]
    [InlineData("sing-box", @"""C:\Users\User Name\NetZapret\engines\sing-box\sing-box.exe"" run -c ""C:\Users\User Name\NetZapret\runtime\probe\probe-de-19001.json""", @"C:\Users\User Name\NetZapret", true)]
    [InlineData("sing-box", @"C:\nz\engines\sing-box\sing-box.exe run -c C:\nz\runtime\probe\tunnel-server-desync\probe-1.json", @"C:\nz", true)]
    [InlineData("sing-box", @"C:\nz\engines\sing-box\sing-box.exe run -c C:\nz\runtime\reach\reach-24081.json", @"C:\nz", true)]
    [InlineData("sing-box", @"sing-box.exe run -c runtime/probe/probe-1.json", @"C:\nz", true)]
    [InlineData("sing-box", @"sing-box.exe run --config=C:\nz\runtime\probe\probe-2.json", @"C:\nz", true)]
    [InlineData("sing-box", @"C:\nz\engines\sing-box\sing-box.exe run -c C:\nz\runtime\singbox.json", @"C:\nz", false)]
    [InlineData("sing-box", @"C:\nz\engines\sing-box\sing-box.exe run -c C:\nz\runtime\probe\..\singbox.json", @"C:\nz", false)]
    [InlineData("sing-box", null, @"C:\nz", false)]
    [InlineData("winws2", @"winws2.exe -c C:\nz\runtime\probe\probe-1.json", @"C:\nz", false)]
    public void IsEphemeralProbeProcess_distinguishes_probe_and_reach_singbox_from_main_and_other_engines(
        string name,
        string? commandLine,
        string installRoot,
        bool expectedEphemeral) =>
        Assert.Equal(expectedEphemeral, Doctor.IsEphemeralProbeProcess(name, commandLine, installRoot));

    [Fact]
    public void ProcessSupervisor_ShouldTreatAsOrphan_skips_ephemeral_registry_and_probe_commandline_but_keeps_main_singbox()
    {
        const string root = @"C:\nz";
        const string ownExe = @"C:\nz\engines\sing-box\sing-box.exe";
        const string foreignExe = @"D:\OtherApp\sing-box.exe";

        // Зарегистрированный в текущем процессе временный sing-box не трогаем.
        Assert.False(ProcessSupervisor.ShouldTreatAsOrphan(
            "sing-box", 5001, ownExe, commandLine: null, root, pid => pid == 5001));

        // Временный sing-box из другого процесса (SupervisorHost не видит EphemeralProcesses окна)
        // защищён проверкой командной строки runtime/probe/ и runtime/reach/ (NZ-341F9D).
        Assert.False(ProcessSupervisor.ShouldTreatAsOrphan(
            "sing-box", 5002, ownExe, @"C:\nz\engines\sing-box\sing-box.exe run -c C:\nz\runtime\probe\probe-srv-19001.json", root, _ => false));
        Assert.False(ProcessSupervisor.ShouldTreatAsOrphan(
            "sing-box", 5003, ownExe, @"C:\nz\engines\sing-box\sing-box.exe run -c C:\nz\runtime\reach\reach-24081.json", root, _ => false));

        // Чужой sing-box из другой папки тоже не трогаем.
        Assert.False(ProcessSupervisor.ShouldTreatAsOrphan(
            "sing-box", 5004, foreignExe, @"D:\OtherApp\sing-box.exe run -c D:\OtherApp\config.json", root, _ => false));

        // Настоящий осиротевший основной sing-box с runtime/singbox.json обязан определяться как сирота.
        Assert.True(ProcessSupervisor.ShouldTreatAsOrphan(
            "sing-box", 5005, ownExe, @"C:\nz\engines\sing-box\sing-box.exe run -c C:\nz\runtime\singbox.json", root, _ => false));
    }

    [Fact]
    public void FindOrphanProcesses_skips_cross_process_probe_singbox_by_command_line()
    {
        const string root = @"C:\nz";
        const string ownExe = @"C:\nz\engines\sing-box\sing-box.exe";

        var onlyProbe = Doctor.FindOrphanProcesses(
            () => [new ProcessSnapshot.ProcessEntry(6001, "sing-box")],
            () => new HashSet<int>(),
            _ => ownExe,
            _ => false,
            root,
            settleDelay: null,
            out bool anySingBoxProbe,
            getCommandLine: _ => @"C:\nz\engines\sing-box\sing-box.exe run -c C:\nz\runtime\probe\probe-1.json");

        Assert.Empty(onlyProbe);
        Assert.False(anySingBoxProbe);

        var probeAndMain = Doctor.FindOrphanProcesses(
            () =>
            [
                new ProcessSnapshot.ProcessEntry(6001, "sing-box"),
                new ProcessSnapshot.ProcessEntry(6002, "sing-box"),
            ],
            () => new HashSet<int>(),
            _ => ownExe,
            _ => false,
            root,
            settleDelay: null,
            out bool anySingBoxMixed,
            getCommandLine: pid => pid == 6001
                ? @"C:\nz\engines\sing-box\sing-box.exe run -c C:\nz\runtime\probe\probe-1.json"
                : @"C:\nz\engines\sing-box\sing-box.exe run -c C:\nz\runtime\singbox.json");

        Assert.Equal(["sing-box (PID 6002)"], probeAndMain);
        Assert.True(anySingBoxMixed);
    }

    /// <summary>
    /// Отчёт NZ-43BC6A (29.12): временные пробные <c>winws2</c> (<c>RecipeTrial</c> в автонастройках
    /// YouTube/Discord, подбор рецепта для серверов VPN и <c>--dry-run</c>) и <c>dnscrypt-proxy</c>
    /// (<c>DnsCryptProbe</c>) не должны попадать в «Движки без присмотра» и под снятие супервизором,
    /// тогда как настоящие осиротевшие основные движки обязаны по-прежнему обнаруживаться.
    /// </summary>
    [Theory]
    [InlineData("winws2", @"""C:\nz\engines\zapret\exe\winws2.exe"" ""--wf-raw-filter=((tcp.SrcPort>=39100 and tcp.SrcPort<=39199) or (tcp.DstPort>=39100 and tcp.DstPort<=39199))"" --filter-tcp=443", @"C:\nz", true)]
    [InlineData("winws2", @"winws2.exe ""--wf-raw-filter=((!tcp or tcp.Syn) and ((tcp.SrcPort>=39100 and tcp.SrcPort<=39199) or (tcp.DstPort>=39100 and tcp.DstPort<=39199)))""", @"C:\nz", true)]
    [InlineData("winws2", @"winws2.exe --wf-tcp-out=443 ""--name=NetZapret: серверы VPN: проба (Разрез)""", @"C:\nz", true)]
    [InlineData("winws2", @"winws2.exe --wf-tcp-out=443 ""--name=NetZapret: серверы VPN (Разрез)""", @"C:\nz", false)]
    [InlineData("winws2", @"""C:\nz\engines\zapret\exe\winws2.exe"" --dry-run --wf-tcp-out=443", @"C:\nz", true)]
    [InlineData("winws2", @"""C:\nz\engines\zapret\exe\winws2.exe"" ""--wf-raw-filter=((!tcp or tcp.Syn) and ((tcp.SrcPort>=39100 and tcp.SrcPort<=39199) or (tcp.DstPort>=39100 and tcp.DstPort<=39199) ? false : true))""", @"C:\nz", false)]
    [InlineData("winws2", @"""C:\nz\engines\zapret\exe\winws2.exe"" @C:\nz\runtime\winws2-args.rsp", @"C:\nz", false)]
    [InlineData("winws2", null, @"C:\nz", false)]
    [InlineData("dnscrypt-proxy", @"""C:\nz\engines\dnscrypt\dnscrypt-proxy.exe"" -config ""C:\nz\runtime\dnscrypt-probe\dnscrypt\dnscrypt-proxy.toml""", @"C:\nz", true)]
    [InlineData("dnscrypt-proxy", @"dnscrypt-proxy.exe --config=runtime/dnscrypt-probe/odoh/dnscrypt-proxy.toml", @"C:\nz", true)]
    [InlineData("dnscrypt-proxy", @"""C:\nz\engines\dnscrypt\dnscrypt-proxy.exe"" -config ""C:\nz\runtime\dnscrypt\dnscrypt-proxy.toml""", @"C:\nz", false)]
    [InlineData("dnscrypt-proxy", @"dnscrypt-proxy.exe -config C:\nz\runtime\dnscrypt-probe\..\dnscrypt\dnscrypt-proxy.toml", @"C:\nz", false)]
    public void IsEphemeralProbeProcess_recognizes_probe_winws2_and_dnscrypt_without_hiding_main_engines(
        string name,
        string? commandLine,
        string installRoot,
        bool expectedEphemeral) =>
        Assert.Equal(expectedEphemeral, Doctor.IsEphemeralProbeProcess(name, commandLine, installRoot));

    [Fact]
    public void FindOrphanProcesses_and_Supervisor_skip_probe_winws2_and_dnscrypt_while_catching_main_orphans()
    {
        const string root = @"C:\nz";
        const string winwsExe = @"C:\nz\engines\zapret\exe\winws2.exe";
        const string dnsCryptExe = @"C:\nz\engines\dnscrypt\dnscrypt-proxy.exe";

        const string probeWinwsCmd = @"""C:\nz\engines\zapret\exe\winws2.exe"" ""--wf-raw-filter=((tcp.SrcPort>=39100 and tcp.SrcPort<=39199) or (tcp.DstPort>=39100 and tcp.DstPort<=39199))"" --filter-tcp=443";
        const string mainWinwsCmd = @"""C:\nz\engines\zapret\exe\winws2.exe"" ""--wf-raw-filter=((!tcp or tcp.Syn) and ((tcp.SrcPort>=39100 and tcp.SrcPort<=39199) or (tcp.DstPort>=39100 and tcp.DstPort<=39199) ? false : true))""";
        const string probeDnsCryptCmd = @"""C:\nz\engines\dnscrypt\dnscrypt-proxy.exe"" -config ""C:\nz\runtime\dnscrypt-probe\dnscrypt\dnscrypt-proxy.toml""";
        const string mainDnsCryptCmd = @"""C:\nz\engines\dnscrypt\dnscrypt-proxy.exe"" -config ""C:\nz\runtime\dnscrypt\dnscrypt-proxy.toml""";

        // Сценарий NZ-43BC6A: основной winws2 (9948) под присмотром, пробный RecipeTrial (11456)
        // и пробный dnscrypt-proxy (11457) не должны попадать в «Движки без присмотра».
        var healthy = Doctor.FindOrphanProcesses(
            () =>
            [
                new ProcessSnapshot.ProcessEntry(9948, "winws2"),
                new ProcessSnapshot.ProcessEntry(11456, "winws2"),
                new ProcessSnapshot.ProcessEntry(11457, "dnscrypt-proxy"),
            ],
            () => new HashSet<int>([9948]),
            pid => pid == 11457 ? dnsCryptExe : winwsExe,
            _ => false,
            root,
            settleDelay: null,
            out _,
            getCommandLine: pid => pid switch
            {
                9948 => mainWinwsCmd,
                11456 => probeWinwsCmd,
                _ => probeDnsCryptCmd,
            });
        Assert.Empty(healthy);

        // Настоящие осиротевшие winws2 и dnscrypt-proxy (не в supervisor.state.json) по-прежнему ловятся.
        var realOrphans = Doctor.FindOrphanProcesses(
            () =>
            [
                new ProcessSnapshot.ProcessEntry(11456, "winws2"),
                new ProcessSnapshot.ProcessEntry(11458, "winws2"),
                new ProcessSnapshot.ProcessEntry(11459, "dnscrypt-proxy"),
            ],
            () => new HashSet<int>(),
            pid => pid == 11459 ? dnsCryptExe : winwsExe,
            _ => false,
            root,
            settleDelay: null,
            out _,
            getCommandLine: pid => pid switch
            {
                11456 => probeWinwsCmd,
                11458 => mainWinwsCmd,
                _ => mainDnsCryptCmd,
            });
        Assert.Equal(["winws2 (PID 11458)", "dnscrypt-proxy (PID 11459)"], realOrphans);

        // Межпроцессная защита супервизора: пробные не трогаем, основные сироты снимаем.
        Assert.False(ProcessSupervisor.ShouldTreatAsOrphan("winws2", 11456, winwsExe, probeWinwsCmd, root, _ => false));
        Assert.False(ProcessSupervisor.ShouldTreatAsOrphan("dnscrypt-proxy", 11457, dnsCryptExe, probeDnsCryptCmd, root, _ => false));
        Assert.True(ProcessSupervisor.ShouldTreatAsOrphan("winws2", 11458, winwsExe, mainWinwsCmd, root, _ => false));
        Assert.True(ProcessSupervisor.ShouldTreatAsOrphan("dnscrypt-proxy", 11459, dnsCryptExe, mainDnsCryptCmd, root, _ => false));
    }

    [Fact]
    public void ProcessSnapshot_TryGetCommandLine_reads_current_process_command_line()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var cmdLine = ProcessSnapshot.TryGetCommandLine(Environment.ProcessId);
        Assert.False(string.IsNullOrWhiteSpace(cmdLine));
    }

    /// <summary>
    /// Отчёт NZ-31E66E (23.12): выбор активного маршрута для системных DNS по самому длинному
    /// префиксу и наименьшей метрике сразу показывает, попадают ли запросы в <c>netzapret0</c>.
    /// </summary>
    [Fact]
    public void NetworkSnapshot_system_dns_route_matching_prefers_longest_prefix_and_lowest_metric()
    {
        Assert.True(NetworkSnapshot.MatchesPrefix(IPAddress.Parse("192.168.1.1"), IPAddress.Parse("192.168.1.0"), 24));
        Assert.False(NetworkSnapshot.MatchesPrefix(IPAddress.Parse("192.168.2.1"), IPAddress.Parse("192.168.1.0"), 24));
        Assert.True(NetworkSnapshot.MatchesPrefix(IPAddress.Parse("10.0.15.20"), IPAddress.Parse("10.0.0.0"), 20));
        Assert.False(NetworkSnapshot.MatchesPrefix(IPAddress.Parse("10.0.16.1"), IPAddress.Parse("10.0.0.0"), 20));
        Assert.True(NetworkSnapshot.MatchesPrefix(IPAddress.Parse("2001:4860:4860::8888"), IPAddress.Parse("2001:4860:4860::"), 48));
        Assert.False(NetworkSnapshot.MatchesPrefix(IPAddress.Parse("192.168.1.1"), IPAddress.IPv6Any, 0));

        var adapters = new Dictionary<uint, string>
        {
            [5] = "Ethernet",
            [27] = "netzapret0",
        };
        var routes = new List<NetworkSnapshot.ForwardRouteRow>
        {
            new(System.Net.Sockets.AddressFamily.InterNetwork, IPAddress.Any, 0, IPAddress.Parse("192.168.1.1"), 5, 25),
            new(System.Net.Sockets.AddressFamily.InterNetwork, IPAddress.Parse("192.168.1.0"), 24, IPAddress.Any, 5, 256),
            new(System.Net.Sockets.AddressFamily.InterNetwork, IPAddress.Parse("192.168.1.1"), 32, IPAddress.Any, 27, 0),
            new(System.Net.Sockets.AddressFamily.InterNetwork, IPAddress.Parse("192.168.50.0"), 24, IPAddress.Any, 5, 256),
        };

        var lines = NetworkSnapshot.FormatSystemDnsRoutes(
            [IPAddress.Parse("192.168.1.1"), IPAddress.Parse("192.168.50.1"), IPAddress.Parse("fe80::1")],
            routes,
            adapters);

        Assert.Equal(3, lines.Count);
        Assert.Contains("192.168.1.1 → netzapret0 (192.168.1.1/32, on-link, метрика 0)", lines[0]);
        Assert.Contains("192.168.50.1 → Ethernet (192.168.50.0/24, on-link, метрика 256)", lines[1]);
        Assert.Contains("link-local IPv6", lines[2]);
    }

    /// <summary>
    /// Отчёт NZ-31E66E (23.12): санитизация DoH-шаблона не раскрывает персональные токены,
    /// флаги DoH и правила NRPT форматируются читаемо, а чтение веток Windows не падает.
    /// </summary>
    [Fact]
    public void NetworkSnapshot_doh_template_flags_and_nrpt_formatting_work_and_hide_tokens()
    {
        Assert.Equal("https://dns.google/dns-query", NetworkSnapshot.SanitizeDohTemplate("https://dns.google/dns-query"));
        Assert.Equal("https://dns.nextdns.io/…", NetworkSnapshot.SanitizeDohTemplate("https://dns.nextdns.io/abc123/my-laptop"));
        Assert.Equal("https://dns.example/…", NetworkSnapshot.SanitizeDohTemplate("https://user:secret@dns.example/dns-query?key=1"));

        Assert.Equal("вкл (с откатом на UDP)", NetworkSnapshot.DescribeDohFlags(6));
        Assert.Equal("вкл (только DoH)", NetworkSnapshot.DescribeDohFlags(2));
        Assert.Equal("авто (с откатом на UDP)", NetworkSnapshot.DescribeDohFlags(5));
        Assert.Equal("выкл", NetworkSnapshot.DescribeDohFlags(0));

        Assert.Contains("выключен", NetworkSnapshot.DescribeAutoDohValue(0));
        Assert.Contains("принудительно", NetworkSnapshot.DescribeAutoDohValue(2));
        Assert.Contains("обязательный", NetworkSnapshot.DescribeDohGroupPolicy(3));

        var nrpt = NetworkSnapshot.FormatNrptRule("политика", [".", ".corp.local"], "1.1.1.1;8.8.8.8", 0x8);
        Assert.Contains("NRPT (политика): ., .corp.local", nrpt);
        Assert.Contains("DNS 1.1.1.1, 8.8.8.8", nrpt);
        Assert.Contains("опции 0x8", nrpt);

        if (OperatingSystem.IsWindows())
        {
            var live = NetworkSnapshot.WindowsDnsEncryptionAndNrpt().ToList();
            Assert.NotEmpty(live);
            Assert.Contains(live, l => l.StartsWith("EnableAutoDoh", StringComparison.Ordinal));
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(System.Net.HttpStatusCode.OK)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/dns-json"),
    };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

using System.Net;
using NetZapret.Core.Platform;
using NetZapret.Platform.Linux;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Модульные тесты Linux-слоя <c>NetZapret.Platform.Linux</c>: пути FHS/portable,
/// <see cref="NftablesFirewall"/> с заглушкой <see cref="INftExecutor"/>, разбор DNS Linux
/// и генерация/управление systemd unit-файлом (выполняются на Windows и Linux без root).
/// </summary>
public sealed class LinuxPlatformTests
{
    private sealed class FakeNftExecutor(bool available = true, bool failNext = false, string error = "") : INftExecutor
    {
        public List<string> Scripts { get; } = [];
        public bool FailNext { get; set; } = failNext;
        public string Error { get; set; } = error;

        public bool IsAvailable { get; } = available;

        public NftExecutionResult Execute(string script)
        {
            Scripts.Add(script);
            if (FailNext)
                return new NftExecutionResult(false, 1, string.Empty, Error);

            return new NftExecutionResult(true, 0, string.Empty, string.Empty);
        }
    }

    [Fact]
    public void LinuxPaths_Resolve_defaults_to_FHS_layout()
    {
        var layout = LinuxPaths.Resolve(_ => null, fallbackProgramDir: "/tmp/ignored-in-fhs");

        Assert.False(layout.Portable);
        Assert.Equal("/opt/netzapret", layout.ProgramDirectory);
        Assert.Equal("/etc/netzapret", layout.ConfigDirectory);
        Assert.Equal("/run/netzapret", layout.RuntimeDirectory);
        Assert.Equal("/var/log/netzapret", layout.LogsDirectory);
        Assert.Equal("/var/lib/netzapret/mods", layout.ModsDirectory);
    }

    [Fact]
    public void LinuxPaths_Resolve_supports_portable_env_and_explicit_portable_root()
    {
        var env = new Dictionary<string, string?>
        {
            [LinuxPaths.PortableEnvVar] = "1",
        };

        var portableByEnv = LinuxPaths.Resolve(k => env.GetValueOrDefault(k), fallbackProgramDir: "/home/dev/nz");

        Assert.True(portableByEnv.Portable);
        Assert.Equal("/home/dev/nz", portableByEnv.ProgramDirectory);
        Assert.Null(portableByEnv.ConfigDirectory);
        Assert.Null(portableByEnv.RuntimeDirectory);
        Assert.Null(portableByEnv.LogsDirectory);
        Assert.Null(portableByEnv.ModsDirectory);

        var portableByRoot = LinuxPaths.Resolve(_ => null, portableRoot: "/home/dev/portable/");

        Assert.True(portableByRoot.Portable);
        Assert.Equal("/home/dev/portable/", portableByRoot.ProgramDirectory);
        Assert.Equal("/home/dev/portable/config", portableByRoot.ConfigDirectory);
        Assert.Equal("/home/dev/portable/runtime", portableByRoot.RuntimeDirectory);
        Assert.Equal("/home/dev/portable/logs", portableByRoot.LogsDirectory);
        Assert.Equal("/home/dev/portable/mods", portableByRoot.ModsDirectory);
    }

    [Fact]
    public void LinuxPaths_Resolve_overrides_individual_directories_and_applies_via_setters()
    {
        var env = new Dictionary<string, string?>
        {
            [LinuxPaths.ProgramDirEnvVar] = "/srv/nz/app",
            [LinuxPaths.ConfigDirEnvVar] = "/srv/nz/etc",
            [LinuxPaths.RuntimeDirEnvVar] = "/srv/nz/run",
            [LinuxPaths.LogsDirEnvVar] = "/srv/nz/log",
            [LinuxPaths.ModsDirEnvVar] = "/srv/nz/mods",
        };

        var layout = LinuxPaths.Resolve(k => env.GetValueOrDefault(k));

        Assert.False(layout.Portable);
        Assert.Equal("/srv/nz/app", layout.ProgramDirectory);
        Assert.Equal("/srv/nz/etc", layout.ConfigDirectory);
        Assert.Equal("/srv/nz/run", layout.RuntimeDirectory);
        Assert.Equal("/srv/nz/log", layout.LogsDirectory);
        Assert.Equal("/srv/nz/mods", layout.ModsDirectory);

        // Проверяем перенос всех пяти путей без мутации глобального AppPaths (исключает гонки с параллельными тестами).
        string? p = null, c = null, r = null, l = null, m = null;
        LinuxPaths.Apply(layout, v => p = v, v => c = v, v => r = v, v => l = v, v => m = v);

        Assert.Equal("/srv/nz/app", p);
        Assert.Equal("/srv/nz/etc", c);
        Assert.Equal("/srv/nz/run", r);
        Assert.Equal("/srv/nz/log", l);
        Assert.Equal("/srv/nz/mods", m);
    }

    [Fact]
    public void NftablesFirewall_KillSwitch_engages_with_all_allows_and_deletes_table_on_dispose()
    {
        var executor = new FakeNftExecutor(available: true);
        var options = new NftablesFirewallOptions
        {
            AllowedUids = [998u, 0u],
            AllowedCgroupV2 = "/system.slice/netzapret.service/",
            AllowedMarks = [0x40000000u],
            TunnelInterfaces = ["tun*", "netzapret*"],
            AllowedDnsServers = ["1.1.1.1", "2606:4700:4700::1111"],
        };

        var firewall = new NftablesFirewall(executor, options);
        Assert.True(firewall.IsSupported);

        var tunV4 = IPAddress.Parse("172.19.0.1");
        var tunV6 = IPAddress.Parse("fdfe:dcba:9876::1");

        var lease = firewall.EngageKillSwitch(["/opt/netzapret/sing-box", "/opt/netzapret/netzapretd"], tunV4, tunV6);
        Assert.NotNull(lease);
        Assert.Single(executor.Scripts);

        var script = executor.Scripts[0];
        Assert.DoesNotContain("\r", script, StringComparison.Ordinal);
        Assert.Contains("table inet netzapret_killswitch\nflush table inet netzapret_killswitch\ndelete table inet netzapret_killswitch\n", script, StringComparison.Ordinal);
        Assert.Contains("type filter hook output priority filter - 5; policy drop;", script, StringComparison.Ordinal);
        Assert.Contains("oifname \"lo\" accept", script, StringComparison.Ordinal);
        Assert.Contains("oifname { \"tun*\", \"netzapret*\" } accept", script, StringComparison.Ordinal);
        Assert.Contains("ip saddr 172.19.0.1 accept", script, StringComparison.Ordinal);
        Assert.Contains("ip6 saddr fdfe:dcba:9876::1 accept", script, StringComparison.Ordinal);
        Assert.Contains("meta skuid { 0, 998 } accept", script, StringComparison.Ordinal);
        Assert.Contains("socket cgroupv2 level 2 \"system.slice/netzapret.service\" accept", script, StringComparison.Ordinal);
        Assert.Contains("meta mark and 0x40000000 != 0 accept", script, StringComparison.Ordinal);
        Assert.Contains("meta l4proto { tcp, udp } th dport 53 ip daddr 1.1.1.1 accept", script, StringComparison.Ordinal);
        Assert.Contains("meta l4proto { tcp, udp } th dport 53 ip6 daddr 2606:4700:4700::1111 accept", script, StringComparison.Ordinal);

        // Запрет порта 53 обязан стоять ВЫШЕ разрешения локальных сетей (иначе роутер получит DNS при падении TUN).
        int dnsDropIdx = script.IndexOf("meta l4proto { tcp, udp } th dport 53 drop", StringComparison.Ordinal);
        int lanAllowIdx = script.IndexOf("192.168.0.0/16", StringComparison.Ordinal);
        Assert.True(dnsDropIdx > 0 && lanAllowIdx > dnsDropIdx, "Блокировка DNS должна идти выше разрешения локальной сети.");

        // Освобождение атомарно удаляет таблицу ровно один раз.
        lease!.Dispose();
        lease.Dispose();

        Assert.Equal(2, executor.Scripts.Count);
        Assert.Equal("table inet netzapret_killswitch\ndelete table inet netzapret_killswitch\n", executor.Scripts[1]);
    }

    [Fact]
    public void NftablesFirewall_DnsGuard_handles_errors_cleanup_and_injection_guards()
    {
        var executor = new FakeNftExecutor(available: true);
        var firewall = new NftablesFirewall(executor, new NftablesFirewallOptions
        {
            AllowedUids = [998u],
            AllowedDnsServers = ["77.88.8.8"],
        });

        using (var lease = firewall.EngageDnsGuard(["/opt/netzapret/sing-box"], IPAddress.Parse("172.19.0.1"), tunV6: null))
        {
            Assert.NotNull(lease);
            var script = executor.Scripts[0];
            Assert.Contains("table inet netzapret_dnsguard {", script, StringComparison.Ordinal);
            Assert.Contains("type filter hook output priority filter - 5; policy accept;", script, StringComparison.Ordinal);
            Assert.Contains("meta l4proto { tcp, udp } th dport 53 jump dns_filter", script, StringComparison.Ordinal);
            Assert.Contains("chain dns_filter {", script, StringComparison.Ordinal);
            Assert.Contains("ip saddr 172.19.0.1 accept", script, StringComparison.Ordinal);
            Assert.Contains("meta skuid 998 accept", script, StringComparison.Ordinal);
            Assert.Contains("ip daddr 77.88.8.8 accept", script, StringComparison.Ordinal);
            Assert.Contains("        drop\n", script, StringComparison.Ordinal);
        }

        Assert.Equal(2, executor.Scripts.Count);
        Assert.Equal("table inet netzapret_dnsguard\ndelete table inet netzapret_dnsguard\n", executor.Scripts[1]);

        // Сбой nft -f - должен приводить к информативному исключению.
        var failing = new NftablesFirewall(new FakeNftExecutor(available: true, failNext: true, error: "Operation not permitted"));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            failing.EngageKillSwitch([], IPAddress.Parse("172.19.0.1"), null));
        Assert.Contains("Operation not permitted", ex.Message, StringComparison.Ordinal);

        // Инъекция в пути cgroup v2 отвергается.
        Assert.Throws<ArgumentException>(() =>
            NftablesFirewall.BuildKillSwitchScript(
                [],
                IPAddress.Parse("172.19.0.1"),
                null,
                new NftablesFirewallOptions { AllowedCgroupV2 = "system.slice/bad\"; drop" }));

        // Аварийная очистка снимает все три таблицы NetZapret.
        var emergency = NftablesFirewall.BuildEmergencyCleanupScript();
        Assert.Contains("delete table inet netzapret_desync", emergency, StringComparison.Ordinal);
        Assert.Contains("delete table inet netzapret_killswitch", emergency, StringComparison.Ordinal);
        Assert.Contains("delete table inet netzapret_dnsguard", emergency, StringComparison.Ordinal);
    }

    [Fact]
    public void LinuxDns_ParseResolvConf_filters_stub_when_upstream_present_and_keeps_stub_when_alone()
    {
        const string mixed = """
            # Generated by NetworkManager
            ; legacy semicolon comment
            search lan
            nameserver 127.0.0.53
            nameserver 127.0.0.1
            nameserver ::1
            nameserver 0.0.0.0
            nameserver 1.1.1.1 # cloudflare
            nameserver 1.1.1.1
            nameserver 2606:4700:4700::1111
            nameserver fe80::1%eth0
            nameserver ::ffff:8.8.8.8
            """;

        var parsed = LinuxDns.ParseResolvConf(mixed);
        Assert.Equal(
            ["1.1.1.1/32", "2606:4700:4700::1111/128", "fe80::1/128", "8.8.8.8/32"],
            parsed);

        const string stubOnly = """
            # systemd-resolved stub
            nameserver 127.0.0.53
            options edns0 trust-ad
            """;

        Assert.Equal(["127.0.0.53/32"], LinuxDns.ParseResolvConf(stubOnly));
        Assert.Empty(LinuxDns.ParseResolvConf(string.Empty));
    }

    [Fact]
    public void LinuxDns_ParseResolvectlStatus_parses_links_sni_ports_multiline_ipv6_and_skips_tunnel_and_fallback()
    {
        const string output = """
            Global
                     Protocols: +LLMNR +mDNS -DNSOverTLS DNSSEC=no/unsupported
              resolv.conf mode: stub
              Fallback DNS Servers: 9.9.9.9 149.112.112.112

            Link 2 (enp3s0)
                Current Scopes: DNS LLMNR/IPv4 LLMNR/IPv6
                     Protocols: +DefaultRoute +LLMNR -mDNS -DNSOverTLS DNSSEC=no/unsupported
            Current DNS Server: 192.168.1.1
                   DNS Servers: 192.168.1.1 1.1.1.1#cloudflare-dns.com 8.8.8.8:53
                                [2606:4700:4700::1111]:853#cloudflare-dns.com
                                2001:4860:4860::8888
                                fe80::1%2
                    DNS Domain: lan

            Link 5 (netzapret0)
                Current Scopes: DNS
            Current DNS Server: 172.19.0.2
                   DNS Servers: 172.19.0.2

            Link 6 (tun0)
                   DNS Servers: 10.10.0.1
            """;

        var resolvers = LinuxDns.ParseResolvectlStatus(output);

        Assert.Equal(
            [
                "192.168.1.1/32",
                "1.1.1.1/32",
                "8.8.8.8/32",
                "2606:4700:4700::1111/128",
                "2001:4860:4860::8888/128",
                "fe80::1/128",
            ],
            resolvers);
    }

    [Fact]
    public void LinuxDns_DiscoverSystemResolvers_uses_resolvectl_for_stub_and_skips_it_for_direct_resolv_conf()
    {
        // Если /etc/resolv.conf указывает на 127.0.0.53, читаем реальные upstream из resolvectl status.
        var withStub = new LinuxDns(
            readResolvConf: () => "nameserver 127.0.0.53\n",
            runResolvectl: () => "Link 2 (eth0)\n  DNS Servers: 192.168.1.1 77.88.8.8\n",
            readUpstreamResolvConf: () => null);

        Assert.Equal(["192.168.1.1/32", "77.88.8.8/32"], withStub.DiscoverSystemResolvers());

        // Если resolvectl и /run/systemd/resolve/resolv.conf недоступны — сохраняем 127.0.0.53/32.
        var stubFallback = new LinuxDns(
            readResolvConf: () => "nameserver 127.0.0.53\n",
            runResolvectl: () => null,
            readUpstreamResolvConf: () => null);

        Assert.Equal(["127.0.0.53/32"], stubFallback.DiscoverSystemResolvers());

        // Если в /etc/resolv.conf уже есть прямые upstream без stub — resolvectl не дёргаем.
        bool calledResolvectl = false;
        var direct = new LinuxDns(
            readResolvConf: () => "nameserver 77.88.8.8\n",
            runResolvectl: () =>
            {
                calledResolvectl = true;
                return null;
            },
            readUpstreamResolvConf: () => null);

        Assert.Equal(["77.88.8.8/32"], direct.DiscoverSystemResolvers());
        Assert.False(calledResolvectl);
    }

    [Fact]
    public void SystemdAutostart_BuildUnitFile_emits_required_directives_and_guards_input()
    {
        var unit = SystemdAutostart.BuildUnitFile(new SystemdUnitOptions
        {
            ExecutablePath = "/opt/netzapret/netzapretd",
            Arguments = "start --daemon",
            WorkingDirectory = "/opt/netzapret",
        });

        Assert.DoesNotContain("\r", unit, StringComparison.Ordinal);
        Assert.Contains("[Unit]\n", unit, StringComparison.Ordinal);
        Assert.Contains("After=network-online.target\n", unit, StringComparison.Ordinal);
        Assert.Contains("Wants=network-online.target\n", unit, StringComparison.Ordinal);
        Assert.Contains("[Service]\n", unit, StringComparison.Ordinal);
        Assert.Contains("Type=simple\n", unit, StringComparison.Ordinal);
        Assert.Contains("WorkingDirectory=/opt/netzapret\n", unit, StringComparison.Ordinal);
        Assert.Contains("ExecStart=/opt/netzapret/netzapretd start --daemon\n", unit, StringComparison.Ordinal);
        Assert.Contains("ExecStopPost=-/usr/sbin/nft delete table inet netzapret_desync\n", unit, StringComparison.Ordinal);
        Assert.Contains("ExecStopPost=-/usr/sbin/nft delete table inet netzapret_killswitch\n", unit, StringComparison.Ordinal);
        Assert.Contains("ExecStopPost=-/usr/sbin/nft delete table inet netzapret_dnsguard\n", unit, StringComparison.Ordinal);
        Assert.Contains("KillMode=control-group\n", unit, StringComparison.Ordinal);
        Assert.Contains("Restart=on-failure\n", unit, StringComparison.Ordinal);
        Assert.Contains("AmbientCapabilities=CAP_NET_ADMIN CAP_NET_RAW CAP_DAC_READ_SEARCH\n", unit, StringComparison.Ordinal);
        Assert.Contains("CapabilityBoundingSet=CAP_NET_ADMIN CAP_NET_RAW CAP_DAC_READ_SEARCH CAP_SETUID CAP_SETGID\n", unit, StringComparison.Ordinal);
        Assert.Contains("RuntimeDirectory=netzapret\n", unit, StringComparison.Ordinal);
        Assert.Contains("RuntimeDirectoryMode=0750\n", unit, StringComparison.Ordinal);
        Assert.Contains("Group=netzapret\n", unit, StringComparison.Ordinal);
        Assert.Contains("[Install]\n", unit, StringComparison.Ordinal);
        Assert.Contains("WantedBy=multi-user.target\n", unit, StringComparison.Ordinal);

        // Путь с пробелами берётся в кавычки, перенос строки в полях запрещён.
        var quoted = SystemdAutostart.BuildUnitFile(new SystemdUnitOptions
        {
            ExecutablePath = "/opt/my apps/netzapretd",
            WorkingDirectory = "/opt/my apps",
        });
        Assert.Contains("ExecStart=\"/opt/my apps/netzapretd\"\n", quoted, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => SystemdAutostart.BuildUnitFile(new SystemdUnitOptions
        {
            ExecutablePath = "/opt/netzapret/netzapretd\nExecStartPost=/bin/evil",
            WorkingDirectory = "/opt/netzapret",
        }));
    }

    [Fact]
    public async Task SystemdAutostart_Enable_and_Disable_manage_unit_file_and_systemctl()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var commands = new List<string>();

        var autostart = new SystemdAutostart(
            serviceName: "netzapret",
            unitDirectory: "/etc/systemd/system",
            runSystemctl: (args, _) =>
            {
                commands.Add(string.Join(' ', args));
                return Task.FromResult(true);
            },
            fileExists: p => files.ContainsKey(p),
            writeUnitFile: (p, content) => files[p] = content,
            deleteUnitFile: p => files.Remove(p),
            isLinuxOverride: true);

        Assert.Equal("/etc/systemd/system/netzapret.service", autostart.UnitFilePath);
        Assert.False(autostart.IsInstalled());

        bool enabled = await autostart.EnableAsync("/opt/netzapret/netzapretd", "start", "/opt/netzapret", CancellationToken.None);
        Assert.True(enabled);
        Assert.True(autostart.IsInstalled());
        Assert.Contains("ExecStart=/opt/netzapret/netzapretd start\n", files[autostart.UnitFilePath], StringComparison.Ordinal);
        Assert.Equal(["daemon-reload", "enable netzapret.service"], commands);

        commands.Clear();
        bool disabled = await autostart.DisableAsync(CancellationToken.None);
        Assert.True(disabled);
        Assert.False(autostart.IsInstalled());
        Assert.Equal(["disable netzapret.service", "daemon-reload"], commands);
    }

    [Fact]
    public void LinuxPlatform_Register_wires_firewall_dns_and_autostart()
    {
        IPlatformFirewall? firewall = null;
        IPlatformDns? dns = null;
        IPlatformAutostart? autostart = null;

        var fakeExecutor = new FakeNftExecutor(available: true);

        LinuxPlatform.Register(
            fw => firewall = fw,
            d => dns = d,
            a => autostart = a,
            nftExecutor: fakeExecutor);

        Assert.IsType<NftablesFirewall>(firewall);
        Assert.True(firewall!.IsSupported);
        Assert.IsType<LinuxDns>(dns);
        Assert.IsType<SystemdAutostart>(autostart);

        // Проверяем доступность публичной сигнатуры без мутации глобального PlatformServices.
        Action publicEntryPoint = () => LinuxPlatform.Register();
        Assert.NotNull(publicEntryPoint);
    }

    [Fact]
    public void Linux_Ipv6_detection_DnsFlush_and_SingBoxDefaultMark_behave_safely()
    {
        Assert.False(NetZapret.Core.Diagnostics.WindowsIpv6.IsRoutableLinuxIpv6(IPAddress.Parse("fe80::a00:27ff:fe26:4d8")));
        Assert.False(NetZapret.Core.Diagnostics.WindowsIpv6.IsRoutableLinuxIpv6(IPAddress.IPv6Loopback));
        Assert.False(NetZapret.Core.Diagnostics.WindowsIpv6.IsRoutableLinuxIpv6(IPAddress.Parse("fdfe:dcba:9876::1")));
        Assert.False(NetZapret.Core.Diagnostics.WindowsIpv6.IsRoutableLinuxIpv6(IPAddress.Parse("172.26.31.49")));
        Assert.True(NetZapret.Core.Diagnostics.WindowsIpv6.IsRoutableLinuxIpv6(IPAddress.Parse("2001:4860:4860::8888")));

        var defaultMarks = new NftablesFirewallOptions().AllowedMarks;
        Assert.Contains(NetZapret.Zapret.Nfqws2CommandLine.DefaultMark, defaultMarks);
        Assert.Contains(NetZapret.Proxy.SingBoxOptions.LinuxDefaultMark, defaultMarks);

        var called = new List<string>();
        Assert.True(LinuxDns.TryFlushSystemCaches((exe, args) =>
        {
            called.Add(exe + " " + string.Join(' ', args));
            return exe == "resolvectl";
        }));
        Assert.Equal(["resolvectl flush-caches"], called);

        called.Clear();
        Assert.True(LinuxDns.TryFlushSystemCaches((exe, args) =>
        {
            called.Add(exe);
            return exe == "nscd";
        }));
        Assert.Equal(["resolvectl", "systemd-resolve", "nscd"], called);

        // Зомби-процессы Linux (/proc/<pid>/stat с состоянием Z/X) не считаются живыми/зависшими.
        Assert.True(NetZapret.Supervisor.SupervisedService.IsZombieStatLine("18021 (sing-box) Z 18019 18019 0 0 -1 4194304"));
        Assert.True(NetZapret.Supervisor.SupervisedService.IsZombieStatLine("99 (my (weird) proc) X 1 1 0 0"));
        Assert.False(NetZapret.Supervisor.SupervisedService.IsZombieStatLine("18021 (sing-box) S 18019 18019 0 0"));
        Assert.False(NetZapret.Supervisor.SupervisedService.IsZombieStatLine("18021 (sing-box) R 18019 18019 0 0"));

        Assert.True(NetZapret.Core.ProcessSnapshot.TryParseProcStatEntry("18021 (sing-box) Z 18019 18019", out var zComm, out var zFlag));
        Assert.Equal("sing-box", zComm);
        Assert.True(zFlag);
        Assert.True(NetZapret.Core.ProcessSnapshot.TryParseProcStatEntry("42 (my (app)) S 1 1", out var sComm, out var sFlag));
        Assert.Equal("my (app)", sComm);
        Assert.False(sFlag);
    }

    [Fact]
    public void Linux_PhysicalNetwork_PowerResume_DesktopApps_Watch_and_Doctor_work_cross_platform()
    {
        // 1. Виртуальные туннели Linux (tun0, wg0, tailscale0) не попадают в физические адаптеры.
        Assert.True(NetZapret.Core.PhysicalNetwork.IsLinuxVirtualTunnelName("tun0"));
        Assert.True(NetZapret.Core.PhysicalNetwork.IsLinuxVirtualTunnelName("wg0"));
        Assert.True(NetZapret.Core.PhysicalNetwork.IsLinuxVirtualTunnelName("tailscale0"));
        Assert.False(NetZapret.Core.PhysicalNetwork.IsLinuxVirtualTunnelName("enp0s3"));
        Assert.False(NetZapret.Core.PhysicalNetwork.IsLinuxVirtualTunnelName("wlp2s0"));

        // 2. Разбор сигналов D-Bus PrepareForSleep (gdbus monitor и dbus-monitor).
        bool awaiting = false;
        Assert.Equal(
            NetZapret.Supervisor.PowerResumeWatcher.PbtApmSuspend,
            NetZapret.Supervisor.PowerResumeWatcher.ParseLinuxDbusLine(
                "/org/freedesktop/login1: org.freedesktop.login1.Manager.PrepareForSleep (true,)",
                ref awaiting));
        Assert.Equal(
            NetZapret.Supervisor.PowerResumeWatcher.PbtApmResumeAutomatic,
            NetZapret.Supervisor.PowerResumeWatcher.ParseLinuxDbusLine(
                "/org/freedesktop/login1: org.freedesktop.login1.Manager.PrepareForSleep (false,)",
                ref awaiting));

        Assert.Null(NetZapret.Supervisor.PowerResumeWatcher.ParseLinuxDbusLine(
            "signal time=1700.1 sender=:1.3 -> destination=(null destination) path=/org/freedesktop/login1; interface=org.freedesktop.login1.Manager; member=PrepareForSleep",
            ref awaiting));
        Assert.True(awaiting);
        Assert.Equal(
            NetZapret.Supervisor.PowerResumeWatcher.PbtApmSuspend,
            NetZapret.Supervisor.PowerResumeWatcher.ParseLinuxDbusLine("   boolean true", ref awaiting));
        Assert.False(awaiting);

        // 3. Парсер .desktop приложений (включая env и flatpak run).
        var firefox = NetZapret.Core.Programs.InstalledPrograms.ParseLinuxDesktopEntry(
            "[Desktop Entry]\nType=Application\nName=Firefox\nName[ru]=Браузер Firefox\nExec=env MOZ_ENABLE_WAYLAND=1 /usr/bin/firefox %u\n",
            "Система");
        Assert.NotNull(firefox);
        Assert.Equal("Браузер Firefox", firefox!.DisplayName);
        Assert.Equal("firefox", firefox.ExeName);
        Assert.Equal("/usr/bin/firefox", firefox.Path);

        var flatpakTg = NetZapret.Core.Programs.InstalledPrograms.ParseLinuxDesktopEntry(
            "[Desktop Entry]\nType=Application\nName=Telegram\nExec=/usr/bin/flatpak run --branch=stable org.telegram.desktop -- %u\n",
            "Flatpak");
        Assert.NotNull(flatpakTg);
        Assert.Equal("desktop", flatpakTg!.ExeName);

        Assert.Null(NetZapret.Core.Programs.InstalledPrograms.ParseLinuxDesktopEntry(
            "[Desktop Entry]\nType=Application\nName=Hidden\nNoDisplay=true\nExec=/usr/bin/foo\n"));

        // 4. Разбор Clash API /connections и /proc/net/tcp для наблюдения на Linux.
        const string clashJson = """
            {
              "connections": [
                {
                  "id": "conn-1",
                  "start": "2027-01-02T12:00:00Z",
                  "metadata": {
                    "network": "tcp",
                    "sourceIP": "172.19.0.1",
                    "sourcePort": "54321",
                    "destinationIP": "198.18.0.5",
                    "destinationPort": "443",
                    "host": "chatgpt.com.",
                    "processPath": "/usr/bin/firefox"
                  }
                },
                {
                  "id": "conn-loop",
                  "metadata": {
                    "network": "tcp",
                    "destinationIP": "127.0.0.1",
                    "destinationPort": "9090"
                  }
                }
              ]
            }
            """;
        var parsedClash = NetZapret.Supervisor.LinuxConnectionSource.ParseClashConnectionsJson(clashJson, skipLoopback: true);
        var clashItem = Assert.Single(parsedClash);
        Assert.Equal("conn-1", clashItem.Id);
        Assert.Equal("chatgpt.com", clashItem.Event.Hostname);
        Assert.Equal(IPAddress.Parse("198.18.0.5"), clashItem.Event.RemoteAddress);
        Assert.Equal((ushort)443, clashItem.Event.RemotePort);
        Assert.Equal("firefox", clashItem.Event.ExecutableName);

        const string procTcp =
            "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
            "   0: 311F1AAC:C100 01010101:01BB 01 00000000:00000000 00:00000000 00000000  1000        0 54321\n";
        var procRows = NetZapret.Supervisor.LinuxConnectionSource.ParseProcNetTcp(procTcp, ipv6: false);
        var procRow = Assert.Single(procRows);
        Assert.Equal(IPAddress.Parse("172.26.31.49"), procRow.LocalAddress);
        Assert.Equal((ushort)0xC100, procRow.LocalPort);
        Assert.Equal(IPAddress.Parse("1.1.1.1"), procRow.RemoteAddress);
        Assert.Equal((ushort)443, procRow.RemotePort);
        Assert.Equal(NetZapret.Supervisor.LinuxConnectionSource.ProcTcpEstablished, procRow.State);
        Assert.Equal(54321, procRow.Inode);

        // 5. Doctor на Linux: доступный netzapretd без root — Ok; без демона и без root — UserBad.
        var okDaemon = Assert.Single(NetZapret.Supervisor.Doctor.FormatLinuxElevation(isRoot: false, daemonReachable: true, "/run/netzapret/netzapretd.sock"));
        Assert.Equal(NetZapret.Supervisor.DoctorLevel.Ok, okDaemon.Level);

        var badNoDaemon = Assert.Single(NetZapret.Supervisor.Doctor.FormatLinuxElevation(isRoot: false, daemonReachable: false, "/run/netzapret/netzapretd.sock"));
        Assert.Equal(NetZapret.Supervisor.DoctorLevel.Bad, badNoDaemon.Level);
        Assert.False(badNoDaemon.OfferReport);

        // 6. OtherBypassScan и OtherVpnScan распознают Linux-обходы и wg0/tailscale0.
        Assert.True(NetZapret.Core.Diagnostics.OtherBypassScan.IsOwnWinws("nfqws2", "/opt/netzapret/engines/zapret/exe/nfqws2", "/opt/netzapret"));
        Assert.False(NetZapret.Core.Diagnostics.OtherBypassScan.IsOwnWinws("nfqws2", "/usr/local/bin/nfqws2", "/opt/netzapret"));
        Assert.True(NetZapret.Core.Diagnostics.OtherVpnScan.IsTunnel("wg0", System.Net.NetworkInformation.NetworkInterfaceType.Unknown));
        Assert.True(NetZapret.Core.Diagnostics.OtherVpnScan.IsTunnel("tailscale0", System.Net.NetworkInformation.NetworkInterfaceType.Unknown));
    }
}

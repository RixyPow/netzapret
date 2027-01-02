using System.Net;
using NetZapret.Core;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Проверка перевода командной строки <c>winws2</c> в <c>nfqws2</c> (<see cref="Nfqws2CommandLine"/>)
/// и генерации атомарной таблицы <c>nftables</c> (<see cref="NftablesDesyncFirewall"/>).
/// </summary>
public sealed class Nfqws2NftablesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"nz-nfqws2-{Guid.NewGuid():N}");

    public Nfqws2NftablesTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Translate_strips_windows_only_keys_and_preserves_modern_winws_and_optimizer_flags()
    {
        var winws = new List<string>
        {
            "--lua-init=@lua/zapret-lib.lua",
            "--blob=tls_google:@bin/tls_clienthello_www_google_com.bin",
            "--ctrack-disable=0",
            "--ctrack-timeouts=60:43200:60:300",
            "--applist=nz_app_direct:@/etc/netzapret/direct.txt",
            "--wf-tcp-out=80,443-65535",
            "--wf-udp-out=443,19294-19344",
            "--wf-tcp-in=443",
            "--wf-udp-in=443,50000-50099",
            "--wf-raw-part=@windivert.filter/windivert_part.stun.txt",
            "--wf-raw-part=@windivert.filter/windivert_part.discord_media.txt",
            "--wf-raw-part=@windivert.filter/windivert_part.wireguard.txt",
            "--wf-tcp-empty=1",
            "--wf-filter-lan=0",
            "--wf-filter-loopback=0",
            "--wf-l3=ipv4",
            "--wf-save=dump.txt",
            "--wf-dup-check",
            "--ssid-filter=HomeWifi",
            "--ssid-filter-neg=GuestWifi",
            "--nlm-filter=lan",
            "--nlm-list",
            "--name=NetZapret: программы напрямую",
            "--filter-applist=nz_app_direct",
            "--new",
            "--name=Site",
            "--filter-tcp=80,443",
            "--filter-ssid=HomeWifi",
            "--hostlist=lists/youtube.txt",
            "--hostlist-domains=example.com,test.org",
            "--hostlist-exclude=desync-exclude.txt",
            "--ipset=lists/ipset-ru.txt",
            "--ipset-ip=1.1.1.1,8.8.8.0/24",
            "--payload=tls_client_hello",
            "--out-range=-d10",
            "--in-range=-n6",
            "--lua-desync=multidisorder:pos=1,host+2",
        };

        var (args, plan) = Nfqws2CommandLine.Translate(winws);

        // Windows-only ключи удалены полностью, включая --applist и профиль --filter-applist.
        Assert.DoesNotContain(args, a => a.StartsWith("--wf-", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(args, a => a.StartsWith("--ssid-filter", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(args, a => a.StartsWith("--nlm-", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(args, a => a.StartsWith("--applist", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(args, a => a.StartsWith("--filter-applist", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("--name=NetZapret: программы напрямую", args);
        Assert.DoesNotContain("--new", args);

        // Актуальные ключи WinwsCommandLine и WinwsOptimizer сохранены.
        Assert.Contains("--lua-init=@lua/zapret-lib.lua", args);
        Assert.Contains("--blob=tls_google:@bin/tls_clienthello_www_google_com.bin", args);
        Assert.Contains("--ctrack-timeouts=60:43200:60:300", args);
        Assert.Contains("--name=Site", args);
        Assert.Contains("--filter-ssid=HomeWifi", args);
        Assert.Contains("--hostlist=lists/youtube.txt", args);
        Assert.Contains("--hostlist-domains=example.com,test.org", args);
        Assert.Contains("--hostlist-exclude=desync-exclude.txt", args);
        Assert.Contains("--ipset=lists/ipset-ru.txt", args);
        Assert.Contains("--ipset-ip=1.1.1.1,8.8.8.0/24", args);
        Assert.Contains("--payload=tls_client_hello", args);
        Assert.Contains("--out-range=-d10", args);
        Assert.Contains("--in-range=-n6", args);
        Assert.Contains("--lua-desync=multidisorder:pos=1,host+2", args);

        Assert.Equal([(80, 80), (443, 65535)], plan.TcpOut);
        Assert.Equal([(443, 443), (19294, 19344)], plan.UdpOut);
        Assert.Equal([(443, 443)], plan.TcpIn);
        Assert.Equal([(443, 443), (50000, 50099)], plan.UdpIn);
        Assert.Equal(3, plan.RawParts.Count);
        Assert.Contains(RawPart.Stun, plan.RawParts);
        Assert.Contains(RawPart.DiscordMedia, plan.RawParts);
        Assert.Contains(RawPart.WireGuard, plan.RawParts);
        Assert.False(plan.FilterLan);
        Assert.False(plan.FilterLoopback);
        Assert.True(plan.Ipv4);
        Assert.False(plan.Ipv6);
        Assert.Equal(22, plan.Budget.TcpOut); // -d10 по TCP => 2*10+2 = 22
        Assert.Contains(plan.Dropped, d => d.Contains("--ssid-filter", StringComparison.Ordinal));
        Assert.Contains(plan.Dropped, d => d.Contains("--nlm-filter", StringComparison.Ordinal));
    }

    [Fact]
    public void Translate_extracts_excluded_probe_ports_from_raw_filter_and_negated_ranges()
    {
        // Вариант 1: штатный ProbeFilter из TunnelCapture.KeepProbesOut — переносится без лишних предупреждений.
        var fromRawFilter = new List<string>
        {
            "--wf-tcp-out=80,443-65535",
            $"--wf-raw-filter={TunnelCapture.ProbeFilter}",
            "--filter-tcp=443",
            "--lua-desync=pass",
        };

        var (_, plan1) = Nfqws2CommandLine.Translate(fromRawFilter);

        Assert.Equal([(ProbePorts.First, ProbePorts.Last)], plan1.ExcludedProbePorts);
        Assert.Empty(plan1.Dropped);

        // Вариант 2: явное вычитание диапазона пробы в --wf-tcp-out.
        var fromNegatedPorts = new List<string>
        {
            $"--wf-tcp-out=80,443-65535,~{ProbePorts.First}-{ProbePorts.Last}",
            "--filter-tcp=443",
            "--lua-desync=pass",
        };

        var (_, plan2) = Nfqws2CommandLine.Translate(fromNegatedPorts);

        Assert.Equal(
            [(80, 80), (443, ProbePorts.First - 1), (ProbePorts.Last + 1, 65535)],
            plan2.TcpOut);
        Assert.Equal([(ProbePorts.First, ProbePorts.Last)], plan2.ExcludedProbePorts);

        // Вариант 3: пользовательский диапазон портов пробы в --wf-raw-filter.
        var customProbe = new List<string>
        {
            "--wf-tcp-out=443",
            "--wf-raw-filter=((tcp.SrcPort>=40100 and tcp.SrcPort<=40150) or (tcp.DstPort>=40100 and tcp.DstPort<=40150) ? false : true)",
            "--filter-tcp=443",
            "--lua-desync=pass",
        };

        var (_, plan3) = Nfqws2CommandLine.Translate(customProbe);
        Assert.Equal([(40100, 40150)], plan3.ExcludedProbePorts);
        Assert.Empty(plan3.Dropped);
    }

    [Fact]
    public void Translate_falls_back_on_wf_raw_and_missing_ports()
    {
        var (_, rawPlan) = Nfqws2CommandLine.Translate(
        [
            "--wf-raw=@custom.filter",
            "--filter-tcp=443",
            "--lua-desync=pass",
        ]);

        Assert.Equal([(80, 80), (443, 65535)], rawPlan.TcpOut);
        Assert.Equal([(443, 65535)], rawPlan.UdpOut);
        Assert.Contains(rawPlan.Dropped, d => d.Contains("--wf-raw", StringComparison.Ordinal));

        var (_, emptyPlan) = Nfqws2CommandLine.Translate(["--filter-tcp=443", "--lua-desync=pass"]);
        Assert.Equal([(80, 80), (443, 443)], emptyPlan.TcpOut);
        Assert.Equal([(443, 443)], emptyPlan.UdpOut);
        Assert.NotEmpty(emptyPlan.Dropped);
    }

    [Fact]
    public void Translate_and_Build_handle_real_Universal_V15_Lite_and_V15_with_applist_and_optimizer()
    {
        var repo = FindRepositoryRoot();
        Assert.NotNull(repo);

        var v15LitePath = Path.Combine(repo!, "presets", "Universal V15 Lite.txt");
        var v15Path = Path.Combine(repo!, "presets", "Universal V15.txt");
        Assert.True(File.Exists(v15LitePath), $"Не найден пресет {v15LitePath}");
        Assert.True(File.Exists(v15Path), $"Не найден пресет {v15Path}");

        var directAppsFile = Path.Combine(_tempDir, "direct.txt");
        var recipeAppsFile = Path.Combine(_tempDir, "recipe-game.txt");
        File.WriteAllLines(directAppsFile, ["steam", "firefox"]);
        File.WriteAllLines(recipeAppsFile, ["discord"]);

        var processDesync = new ProcessDesyncConfig
        {
            DirectAppListPath = directAppsFile,
            Profiles =
            [
                new ProcessDesyncProfile
                {
                    Name = "Discord app",
                    Steps = ["multidisorder:pos=1,host+2"],
                    AppListPath = recipeAppsFile,
                },
            ],
        };

        var host = new Nfqws2DesktopHost
        {
            Uid = 998,
            Gid = 998,
            PidFile = "/run/netzapret/nfqws2.pid",
            QueueNumber = Nfqws2CommandLine.DefaultQueue,
            DesyncMark = Nfqws2CommandLine.DefaultMark,
            BindFix = true,
        };

        var reader = new PresetReader();
        var v15Lite = reader.Load(v15LitePath);
        var v15 = reader.Load(v15Path);

        // Полный пайплайн: WinwsCommandLine.Build -> WinwsOptimizer.Apply -> Nfqws2CommandLine.Build.
        var liteWinws = WinwsCommandLine.Build(v15Lite, processDesync: processDesync).ToList();
        WinwsOptimizer.Apply(liteWinws, zapretRoot: null);
        var liteLaunch = Nfqws2CommandLine.Build(liteWinws, host);

        Assert.DoesNotContain(liteLaunch.Arguments, a => a.StartsWith("--wf-", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("--qnum=1717", liteLaunch.Arguments);
        Assert.Contains("--fwmark=0x40000000", liteLaunch.Arguments);
        Assert.Contains("--uid=998:998", liteLaunch.Arguments);
        Assert.Contains("--pidfile=/run/netzapret/nfqws2.pid", liteLaunch.Arguments);
        Assert.Contains("--bind-fix4", liteLaunch.Arguments);
        Assert.Contains("--bind-fix6", liteLaunch.Arguments);
        Assert.Contains($"--ctrack-timeouts={WinwsOptimizer.DefaultConntrackTimeouts}", liteLaunch.Arguments);
        // Апстримный Linux nfqws2 v1.0.9 не поддерживает --applist: профили по процессам вырезаны целиком
        // и отмечены в CapturePlan.Dropped, чтобы nfqws2 не падал с unrecognized option.
        Assert.DoesNotContain(liteLaunch.Arguments, a => a.StartsWith("--applist=", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(liteLaunch.Arguments, a => a.StartsWith("--filter-applist=", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(liteLaunch.Capture.Dropped, d => d.Contains("--applist", StringComparison.Ordinal));
        Assert.Contains("--lua-init=@lua/nz-video.lua", liteLaunch.Arguments);
        Assert.Equal([(80, 80), (443, 65535)], liteLaunch.Capture.TcpOut);
        Assert.Equal([(443, 443), (6568, 6568), (19294, 19344), (50000, 51000)], liteLaunch.Capture.UdpOut);
        Assert.Contains(RawPart.Stun, liteLaunch.Capture.RawParts);
        Assert.Contains(RawPart.DiscordMedia, liteLaunch.Capture.RawParts);
        Assert.Contains(RawPart.WireGuard, liteLaunch.Capture.RawParts);
        Assert.Equal([(ProbePorts.First, ProbePorts.Last)], liteLaunch.Capture.ExcludedProbePorts);
        Assert.True(liteLaunch.Capture.Budget.TcpOut >= 22);
        Assert.Contains(liteLaunch.Capture.BeyondBudget, name => name.Contains("Discord UDP", StringComparison.Ordinal));

        // Прямая перегрузка Nfqws2CommandLine.Build(ZapretPreset, host, ...) для Universal V15.
        var fullLaunch = Nfqws2CommandLine.Build(v15, host, processDesync: processDesync, optimize: true);

        Assert.DoesNotContain(fullLaunch.Arguments, a => a.StartsWith("--wf-", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(fullLaunch.Arguments, a => a.StartsWith("--applist=", StringComparison.OrdinalIgnoreCase));
        Assert.Equal([(80, 80), (443, 65535)], fullLaunch.Capture.TcpOut);
        Assert.Equal([(443, 65535)], fullLaunch.Capture.UdpOut);
        Assert.Equal([(ProbePorts.First, ProbePorts.Last)], fullLaunch.Capture.ExcludedProbePorts);

        // Профиль TunnelServerDesync (nz_app_tunnel) переводится на нативный --filter-mark=0x20000000 (метка sing-box).
        var tunnelTranslated = Nfqws2CommandLine.Translate([
            "--lua-init=@lua/zapret-lib.lua",
            "--applist=nz_app_tunnel:@/tmp/tunnel-singbox.txt",
            "--wf-tcp-out=443",
            "--name=NetZapret: серверы VPN",
            "--filter-tcp=443",
            "--filter-applist=nz_app_tunnel",
            "--ipset=/tmp/servers.txt",
            "--lua-desync=multisplit",
        ]);
        Assert.DoesNotContain(tunnelTranslated.Arguments, a => a.Contains("applist", StringComparison.OrdinalIgnoreCase));
        Assert.Contains($"--filter-mark={Nfqws2CommandLine.Mark(Nfqws2CommandLine.SingBoxLinuxMark)}", tunnelTranslated.Arguments);
        Assert.Contains("--name=NetZapret: серверы VPN", tunnelTranslated.Arguments);
    }

    [Fact]
    public void LinuxGlobals_and_diagnostics_helpers_respect_optional_host_fields()
    {
        var minimal = Nfqws2CommandLine.LinuxGlobals(new Nfqws2DesktopHost());
        Assert.Equal(["--qnum=1717", "--fwmark=0x40000000", "--bind-fix4", "--bind-fix6"], minimal);

        var uidOnly = Nfqws2CommandLine.LinuxGlobals(new Nfqws2DesktopHost { Uid = 1000, BindFix = false });
        Assert.Equal(["--qnum=1717", "--fwmark=0x40000000", "--uid=1000"], uidOnly);

        var full = Nfqws2CommandLine.LinuxGlobals(new Nfqws2DesktopHost
        {
            QueueNumber = 2020,
            DesyncMark = 0x20000000,
            Uid = 998,
            Gid = 997,
            PidFile = "/run/netzapret/nfqws2.pid",
            BindFix = false,
            Debug = "syslog",
        });

        Assert.Equal(
            ["--qnum=2020", "--fwmark=0x20000000", "--uid=998:997", "--pidfile=/run/netzapret/nfqws2.pid", "--debug=syslog"],
            full);

        var dryRun = Nfqws2CommandLine.DryRun(full);
        Assert.DoesNotContain(dryRun, a => a.StartsWith("--uid=", StringComparison.Ordinal));
        Assert.DoesNotContain(dryRun, a => a.StartsWith("--pidfile=", StringComparison.Ordinal));
        Assert.Equal("--dry-run", dryRun[^1]);

        var dryRunPrivileged = Nfqws2CommandLine.DryRun(full, keepUid: true);
        Assert.Contains("--uid=998:997", dryRunPrivileged);
        Assert.DoesNotContain(dryRunPrivileged, a => a.StartsWith("--pidfile=", StringComparison.Ordinal));
        Assert.Equal("--dry-run", dryRunPrivileged[^1]);

        // Проверка подбора --uid/--gid для root и непривилегированного запуска на Linux.
        Assert.Equal((null, null), Nfqws2DesktopHost.ResolveDropUidGid(isLinux: true, isPrivileged: false, "/home/u/nz", "/home/u/nz/runtime", _ => (1000, 1000)));
        Assert.Equal((1000, 1000), Nfqws2DesktopHost.ResolveDropUidGid(isLinux: true, isPrivileged: true, "/home/u/nz", "/home/u/nz/runtime", _ => (1000, 1000)));
        Assert.Equal((65534, 995), Nfqws2DesktopHost.ResolveDropUidGid(isLinux: true, isPrivileged: true, "/opt/nz", "/var/lib/nz", p => p == "/opt/nz" ? (0, 0) : (0, 995)));
        Assert.Equal((null, null), Nfqws2DesktopHost.ResolveDropUidGid(isLinux: true, isPrivileged: true, "/opt/nz", "/var/lib/nz", _ => (0, 0)));
        Assert.Equal((1000, 1000), Nfqws2DesktopHost.TryParseUnixOwner("1000:1000\n"));
        Assert.Null(Nfqws2DesktopHost.TryParseUnixOwner("bad"));

        var luaCheck = Nfqws2CommandLine.LuaCheck(full);
        Assert.Contains("--uid=998:997", luaCheck);
        Assert.DoesNotContain(luaCheck, a => a.StartsWith("--pidfile=", StringComparison.Ordinal));
        Assert.Equal("--intercept=0", luaCheck[^1]);
    }

    [Fact]
    public void NftablesDesyncFirewall_generates_atomic_script_with_exclusions_budget_bypass_and_icmp()
    {
        var plan = new CapturePlan
        {
            TcpOut = [(80, 80), (443, 65535)],
            UdpOut = [(443, 443), (50000, 51000)],
            TcpIn = [(443, 443)],
            UdpIn = [(443, 443)],
            RawParts = new HashSet<RawPart> { RawPart.Stun, RawPart.DiscordMedia, RawPart.WireGuard },
            ExcludedProbePorts = [(ProbePorts.First, ProbePorts.Last)],
            Budget = new CaptureBudget(TcpOut: 24, UdpOut: 18, TcpIn: 12, UdpIn: 8),
            FilterLan = true,
            FilterLoopback = true,
            Ipv4 = true,
            Ipv6 = true,
        };

        var v6WithScope = IPAddress.Parse("fe80::1234%5");
        var v4Mapped = IPAddress.Parse("198.51.100.7").MapToIPv6();

        var exclusions = new FirewallExclusions
        {
            Servers =
            [
                IPAddress.Parse("203.0.113.10"),
                v4Mapped,
                IPAddress.Parse("2001:db8::42"),
                v6WithScope,
            ],
            FakeRange = "198.18.0.0/15",
            UdpOff = ["162.249.72.5/21", "2001:db8:abcd::1/48"],
            Lans = ["25.0.0.0/8", "26.0.0.0/8", "2620:9b::/96"],
            TunnelInterfaces = ["tun*", "wg*", "netzapret*", "bad\"; drop"],
        };

        var script = NftablesDesyncFirewall.BuildApplyScript(plan, exclusions, queue: 1717, mark: 0x40000000, dropTtlExpiredIcmp: true);

        Assert.DoesNotContain("\r", script, StringComparison.Ordinal);

        // Идемпотентная атомарная замена таблицы.
        Assert.Contains(
            "table inet netzapret_desync\nflush table inet netzapret_desync\ndelete table inet netzapret_desync\n",
            script,
            StringComparison.Ordinal);
        Assert.Contains("table inet netzapret_desync {\n", script, StringComparison.Ordinal);

        // Анти-петля и интерфейсы (небезопасное имя отфильтровано).
        Assert.Contains("meta mark and 0x40000000 != 0 ct mark set ct mark or 0x40000000\n", script, StringComparison.Ordinal);
        Assert.Contains("meta mark and 0x40000000 != 0 return\n", script, StringComparison.Ordinal);
        Assert.Contains("oifname { \"lo\", \"tun*\", \"wg*\", \"netzapret*\" } return\n", script, StringComparison.Ordinal);
        Assert.Contains("iifname { \"lo\", \"tun*\", \"wg*\", \"netzapret*\" } return\n", script, StringComparison.Ordinal);
        Assert.DoesNotContain("bad\"; drop", script, StringComparison.Ordinal);

        // Исключённые порты проб (локальный порт: sport на выходе, dport на входе).
        Assert.Contains($"tcp sport {ProbePorts.First}-{ProbePorts.Last} return\n", script, StringComparison.Ordinal);
        Assert.Contains($"tcp dport {ProbePorts.First}-{ProbePorts.Last} return\n", script, StringComparison.Ordinal);

        // Бюджет и TCP-флаги на выходе и входе.
        Assert.Contains("tcp dport { 80, 443-65535 } ct original packets 1-24 jump out_queue\n", script, StringComparison.Ordinal);
        Assert.Contains("tcp dport { 80, 443-65535 } tcp flags & (fin|rst) != 0 jump out_queue\n", script, StringComparison.Ordinal);
        Assert.Contains("udp dport { 443, 50000-51000 } ct original packets 1-18 jump out_queue\n", script, StringComparison.Ordinal);
        Assert.Contains("tcp sport { 80, 443-65535 } tcp flags & (syn|ack) == (syn|ack) jump in_queue\n", script, StringComparison.Ordinal);
        Assert.Contains("tcp sport { 80, 443-65535 } tcp flags & (fin|rst) != 0 jump in_queue\n", script, StringComparison.Ordinal);
        Assert.Contains("tcp sport 443 ct reply packets 1-12 jump in_queue\n", script, StringComparison.Ordinal);
        Assert.Contains("udp sport 443 ct reply packets 1-8 jump in_queue\n", script, StringComparison.Ordinal);

        // Части фильтра STUN / DiscordMedia / WireGuard.
        Assert.Contains("0x2112a442", script, StringComparison.Ordinal);
        Assert.Contains("0x00010046", script, StringComparison.Ordinal);
        Assert.Contains("0x01000000", script, StringComparison.Ordinal);
        Assert.Contains("0x02000000", script, StringComparison.Ordinal);
        Assert.Contains("0x03000000", script, StringComparison.Ordinal);

        // Исключения нормализованы (выровнены подсети, убрана зона IPv6, развёрнут IPv4-mapped).
        Assert.Contains("set bypass_v4", script, StringComparison.Ordinal);
        Assert.Contains("198.18.0.0/15", script, StringComparison.Ordinal);
        Assert.Contains("203.0.113.10", script, StringComparison.Ordinal);
        Assert.Contains("198.51.100.7", script, StringComparison.Ordinal);
        Assert.Contains("25.0.0.0/8", script, StringComparison.Ordinal);
        Assert.Contains("set bypass_v6", script, StringComparison.Ordinal);
        Assert.Contains("2001:db8::42", script, StringComparison.Ordinal);
        Assert.Contains("fe80::1234", script, StringComparison.Ordinal);
        Assert.DoesNotContain("%5", script, StringComparison.Ordinal);
        Assert.Contains("set udp_off_v4", script, StringComparison.Ordinal);
        Assert.Contains("162.249.72.0/21", script, StringComparison.Ordinal);
        Assert.Contains("set udp_off_v6", script, StringComparison.Ordinal);
        Assert.Contains("2001:db8:abcd::/48", script, StringComparison.Ordinal);

        // Очередь строго с bypass — падение nfqws2 не вешает сеть.
        Assert.Equal(2, CountOccurrences(script, "queue num 1717 bypass"));

        // Отбрасывание ICMP time-exceeded только по помеченным соединениям.
        Assert.Contains("chain input_icmp", script, StringComparison.Ordinal);
        Assert.Contains("icmp type time-exceeded ct mark and 0x40000000 != 0 drop", script, StringComparison.Ordinal);
        Assert.Contains("icmpv6 type time-exceeded ct mark and 0x40000000 != 0 drop", script, StringComparison.Ordinal);
    }

    [Fact]
    public void NftablesDesyncFirewall_supports_ipv4_only_disabled_icmp_and_teardown()
    {
        var ipv4OnlyPlan = new CapturePlan
        {
            TcpOut = [(443, 443)],
            Ipv4 = true,
            Ipv6 = false,
            FilterLan = false,
            FilterLoopback = false,
        };

        var script = NftablesDesyncFirewall.BuildApplyScript(
            ipv4OnlyPlan,
            new FirewallExclusions { TunnelInterfaces = ["tun*"] },
            queue: 1800,
            mark: 0x10000000,
            dropTtlExpiredIcmp: false);

        Assert.Contains("meta nfproto != ipv4 return", script, StringComparison.Ordinal);
        Assert.Contains("oifname \"tun*\" return", script, StringComparison.Ordinal);
        Assert.DoesNotContain("\"lo\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("bypass_v6", script, StringComparison.Ordinal);
        Assert.DoesNotContain("input_icmp", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ct mark set", script, StringComparison.Ordinal);
        Assert.Contains("queue num 1800 bypass", script, StringComparison.Ordinal);

        var teardown = NftablesDesyncFirewall.BuildTeardownScript();
        Assert.Contains("table inet netzapret_desync\ndelete table inet netzapret_desync\n", teardown, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", teardown, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string pattern)
    {
        int count = 0;
        int idx = 0;

        while ((idx = text.IndexOf(pattern, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += pattern.Length;
        }

        return count;
    }

    private static string? FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NetZapret.sln")))
                return dir.FullName;

            dir = dir.Parent;
        }

        return null;
    }
}

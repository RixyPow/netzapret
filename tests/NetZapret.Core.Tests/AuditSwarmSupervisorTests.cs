using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Регрессионные тесты исправлений и ускорений надзора, прокси-конфигурации, DNS, hosts и кэшей.
/// </summary>
public sealed class AuditSwarmSupervisorTests : IDisposable
{
    private readonly string _tempDir;

    public AuditSwarmSupervisorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nz-audit-sup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void ExitWatch_replaces_dead_fallback_when_pinned_server_is_missing_from_subscription()
    {
        var watch = new ExitWatch("🇪🇪 Эстония", replacePinned: false);

        // Пока закреплённый сервер присутствует, без replacePinned он не подменяется.
        Assert.False(watch.MayLeaveBypassElsewhere);
        Assert.Equal(ExitAction.Keep, watch.OnCurrent(false));
        Assert.Equal(ExitAction.Keep, watch.OnCurrent(false));

        // Закреплённый сервер пропал из подписки — прогрев поставил запасной выход.
        // Если запасной выход умер, сторож обязан заменить его, а не зависать навечно.
        watch.SetPinnedPresent(false);
        Assert.True(watch.MayLeaveBypassElsewhere);
        Assert.False(watch.Replaced("🇩🇪 Германия"));
        Assert.Equal(ExitAction.Keep, watch.OnCurrent(false));
        Assert.Equal(ExitAction.Replace, watch.OnCurrent(false));

        // После перезапуска состояние сбрасывается до нового OnReadyAsync.
        watch.Forget();
        Assert.False(watch.MayLeaveBypassElsewhere);
    }

    [Fact]
    public async Task SupervisedService_StartAsync_wakes_immediately_on_SignalReady()
    {
        // Большой интервал опроса (5 с) делает тест независимым от задержки старта ping.exe на загруженном CI:
        // без пробуждения по SignalReady пауза между первой и второй проверкой длилась бы полные 5 000 мс.
        using var service = new FastSignalService
        {
            ReadinessPollInterval = TimeSpan.FromSeconds(5),
        };

        bool ok = await service.StartAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

        try
        {
            Assert.True(ok);
            Assert.True(service.Checks >= 2, $"Ожидалось >= 2 проверок готовности, было {service.Checks}");
            Assert.NotNull(service.WakeElapsed);
            Assert.True(
                service.WakeElapsed < TimeSpan.FromMilliseconds(2500),
                $"Пробуждение по SignalReady заняло {service.WakeElapsed!.Value.TotalMilliseconds:F0} мс при интервале опроса 5000 мс");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SupervisedService_StartAsync_aborts_slow_check_when_process_exits_fast()
    {
        using var service = new FastCrashService();
        var sw = Stopwatch.StartNew();

        bool ok = await service.StartAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
        sw.Stop();

        Assert.False(ok);
        Assert.Equal(7, service.LastExitCode);
        // Без отмены attemptCts по выходу процесса CheckFunctionalAsync висела бы все 10 секунд.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Быстрое падение детектировалось {sw.ElapsedMilliseconds} мс");
    }

    [Fact]
    public async Task EngineGate_does_not_deadlock_when_queued_caller_cancels_or_disposes_token()
    {
        var gate = new EngineGate();
        var first = await gate.StartAsync(CancellationToken.None);

        using var cancelCts = new CancellationTokenSource();
        var cancelledTask = gate.StartAsync(cancelCts.Token);
        await Task.Delay(30);
        cancelCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledTask.WaitAsync(TimeSpan.FromSeconds(3)));

        var disposedCts = new CancellationTokenSource();
        var disposedToken = disposedCts.Token;
        var secondTask = gate.StartAsync(disposedToken);
        await Task.Delay(30);
        disposedCts.Dispose();
        first.Dispose();

        // Освобождение CTS после WaitAsync либо возвращает валидный Turn, либо бросает,
        // но ни при каком исходе не должно оставлять семафор захваченным.
        try
        {
            using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (ObjectDisposedException)
        {
        }

        using var third = await gate.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(third.Superseded);
    }

    [Fact]
    public void EngineRequests_Take_does_not_delete_temporarily_locked_request()
    {
        var reqPath = Path.Combine(_tempDir, "engines.request.json");
        var now = new DateTimeOffset(2026, 12, 24, 1, 0, 0, TimeSpan.FromHours(3));
        var asked = EngineRequests.Ask(EngineVerb.Restart, "nz", now, reqPath);

        using (new FileStream(reqPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // Пока файл временно занят — Take не имеет права его удалять, а Pending обязан считать его ожидающим.
            Assert.Null(EngineRequests.Take(now.AddSeconds(1), reqPath));
            Assert.True(File.Exists(reqPath));
            Assert.True(EngineRequests.Pending(asked.Id, reqPath));
        }

        // После снятия блокировки просьба забирается штатно.
        var taken = EngineRequests.Take(now.AddSeconds(2), reqPath);
        Assert.NotNull(taken);
        Assert.Equal(asked.Id, taken!.Id);
        Assert.Equal(EngineVerb.Restart, taken.Verb);
        Assert.False(File.Exists(reqPath));
    }

    [Fact]
    public async Task ConfigSnapshotStore_rapid_rearm_and_confirm_never_throws_ObjectDisposedException()
    {
        var settingsPath = Path.Combine(_tempDir, "netzapret.json");
        var rulesPath = Path.Combine(_tempDir, "rules.user.yaml");
        var ownRoot = Path.Combine(_tempDir, "own");
        File.WriteAllText(settingsPath, "{}");

        var unobserved = new List<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            lock (unobserved)
                unobserved.Add(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            using (var store = new ConfigSnapshotStore(settingsPath, rulesPath, ownRoot))
            {
                var snap = store.Create("base");
                for (int i = 0; i < 40; i++)
                {
                    store.ArmAutoRollback(snap.Id, "test", TimeSpan.FromSeconds(10));
                    if (i % 2 == 0)
                        store.Confirm(out _);
                    else
                        store.CancelPending();
                }

                store.ArmAutoRollback(snap.Id, "final", TimeSpan.FromSeconds(10));
            }

            await Task.Delay(80);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            lock (unobserved)
                Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [Fact]
    public void SingBoxConfigCompiler_ignores_disabled_and_off_rules_and_keeps_hostlist_cidrs_in_ProxyAll()
    {
        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = "NL",
            Host = "nl.example.com",
            Port = 443,
            Credential = "b7f3c1d2-4a5e-4c11-9f2b-8e7d6a1c0f33",
            Transport = "tcp",
            Security = "tls",
            Sni = "nl.example.com",
        };
        var extraServer = server with { Tag = "DE", Host = "de.example.com", Sni = "de.example.com" };

        var selectiveRuleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Direct,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Domain, Value = "active.example.com", Mode = RoutingMode.Proxy, Enabled = true, Off = false },
                new RoutingRule { Match = MatchKind.Domain, Value = "disabled.example.com", Mode = RoutingMode.Proxy, Enabled = false, Off = false },
                new RoutingRule { Match = MatchKind.Domain, Value = "off.example.com", Mode = RoutingMode.Proxy, Enabled = true, Off = true },
                new RoutingRule { Match = MatchKind.Ip, Value = "198.51.100.10/32", Mode = RoutingMode.Proxy, Enabled = true, Off = false },
                new RoutingRule { Match = MatchKind.Ip, Value = "198.51.100.20/32", Mode = RoutingMode.Proxy, Enabled = false, Off = false },
                new RoutingRule { Match = MatchKind.Ip, Value = "198.51.100.30/32", Mode = RoutingMode.Proxy, Enabled = true, Off = true },
            ],
        };

        var selectiveJson = new SingBoxConfigCompiler().Compile(selectiveRuleSet, [server], new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
        }).Json;

        Assert.Contains("active.example.com", selectiveJson);
        Assert.DoesNotContain("disabled.example.com", selectiveJson);
        Assert.DoesNotContain("off.example.com", selectiveJson);
        Assert.Contains("198.51.100.10/32", selectiveJson);
        Assert.DoesNotContain("198.51.100.20/32", selectiveJson);
        Assert.DoesNotContain("198.51.100.30/32", selectiveJson);

        // В ProxyAll выключенные direct-правила не должны попадать в route.rules,
        // а HostList с доменами И подсетями при отдельном выходе или правиле ниже сохраняет ip_cidr.
        var mixedList = new RoutingRule
        {
            Match = MatchKind.HostList,
            Value = "config/lists/mixed.txt",
            Mode = RoutingMode.Proxy,
            Server = "DE",
            Enabled = true,
            Off = false,
        };
        mixedList.LoadHostList(["voice.example.net"]);
        mixedList.LoadHostListAddresses(["203.0.113.0/24"]);

        var desyncAboveDirect = new RoutingRule
        {
            Match = MatchKind.HostList,
            Value = "config/lists/desync-mixed.txt",
            Mode = RoutingMode.Desync,
            Dns = "direct:77.88.8.8",
            Enabled = true,
            Off = false,
        };
        desyncAboveDirect.LoadHostList(["sub.ru"]);
        desyncAboveDirect.LoadHostListAddresses(["198.51.100.0/24"]);

        var proxyAllRuleSet = new RuleSet
        {
            Operating = OperatingMode.ProxyAll,
            DefaultMode = RoutingMode.Proxy,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Domain, Value = "disabled-direct.ru", Mode = RoutingMode.Direct, Enabled = false },
                new RoutingRule { Match = MatchKind.Domain, Value = "off-direct.ru", Mode = RoutingMode.Direct, Off = true },
                mixedList,
                desyncAboveDirect,
                new RoutingRule { Match = MatchKind.Domain, Value = "*.ru", Mode = RoutingMode.Direct, Enabled = true },
                new RoutingRule { Match = MatchKind.Ip, Value = "198.51.100.1/32", Mode = RoutingMode.Direct, Enabled = true },
            ],
        };

        var proxyAllJson = new SingBoxConfigCompiler().Compile(proxyAllRuleSet, [server, extraServer], new SingBoxOptions
        {
            DnsMode = DnsMode.Split,
        }).Json;

        Assert.DoesNotContain("disabled-direct.ru", proxyAllJson);
        Assert.DoesNotContain("off-direct.ru", proxyAllJson);
        Assert.Contains("voice.example.net", proxyAllJson);
        Assert.Contains("203.0.113.0/24", proxyAllJson);
        Assert.Contains("sub.ru", proxyAllJson);
        Assert.Contains("198.51.100.0/24", proxyAllJson);
    }

    [Fact]
    public void SingBoxConfigCompiler_GlobToRegex_emits_Go_RE2_safe_escaping()
    {
        var server = new ProxyServer
        {
            Protocol = ProxyProtocol.Vless,
            Tag = "NL",
            Host = "nl.example.com",
            Port = 443,
            Credential = "b7f3c1d2-4a5e-4c11-9f2b-8e7d6a1c0f33",
            Transport = "tcp",
            Security = "tls",
            Sni = "nl.example.com",
        };

        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Direct,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Domain, Value = "*cdn#1.example.org", Mode = RoutingMode.Proxy },
            ],
        };

        var json = new SingBoxConfigCompiler().Compile(ruleSet, [server], new SingBoxOptions
        {
            Scope = TunnelScope.ProxyOnly,
        }).Json;

        // .NET Regex.Escape превращал '#' в '\#' — недопустимую escape-последовательность в Go RE2.
        using var doc = JsonDocument.Parse(json);
        var regexes = doc.RootElement.GetProperty("route").GetProperty("rules")
            .EnumerateArray()
            .Where(r => r.TryGetProperty("domain_regex", out _))
            .SelectMany(r => r.GetProperty("domain_regex").EnumerateArray())
            .Select(x => x.GetString()!)
            .ToList();

        Assert.Contains("(?i)^.*cdn#1\\.example\\.org$", regexes);
        Assert.DoesNotContain(regexes, r => r.Contains("\\#", StringComparison.Ordinal));

        if (SingBoxCheck.Find() is not null)
        {
            var (ok, said) = SingBoxCheck.Run(json);
            Assert.True(ok, $"sing-box check не принял скомпилированный RE2 regex: {said}");
        }
    }

    [Fact]
    public void ServerHealthCache_does_not_wipe_history_when_file_is_locked_or_has_duplicate_tags()
    {
        var path = Path.Combine(_tempDir, "server-health.json");
        var now = DateTimeOffset.Now;

        var seed = ServerHealthCache.Load(path);
        seed.Set(new ServerHealth { Tag = "NL", Success = true, LatencyMs = 50, CheckedAt = now });
        seed.Set(new ServerHealth { Tag = "DE", Success = true, LatencyMs = 70, CheckedAt = now });
        seed.Save(path);

        var writer = ServerHealthCache.Load(path);
        writer.Set(new ServerHealth { Tag = "FI", Success = true, LatencyMs = 40, CheckedAt = now });

        // Имитируем кратковременную блокировку файла: Save, Prune и Forget не должны затирать историю.
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            writer.Save(path);
            Assert.Equal(0, ServerHealthCache.Prune(now.AddHours(1), path));
            Assert.Equal(0, ServerHealthCache.Forget(["NL"], path));
        }

        var afterLock = ServerHealthCache.Load(path);
        Assert.NotNull(afterLock.Find("NL"));
        Assert.NotNull(afterLock.Find("DE"));

        // После снятия блокировки отложенная запись FI сохраняется поверх существующей истории.
        writer.Save(path);
        var merged = ServerHealthCache.Load(path);
        Assert.NotNull(merged.Find("NL"));
        Assert.NotNull(merged.Find("DE"));
        Assert.NotNull(merged.Find("FI"));

        // Дубли тегов в JSON не должны ронять чтение и обнулять весь кэш.
        File.WriteAllText(path, """
            [
              { "Tag": "NL", "Success": false, "CheckedAt": "2026-12-23T10:00:00+03:00" },
              { "Tag": "NL", "Success": true, "LatencyMs": 45, "CheckedAt": "2026-12-23T10:05:00+03:00" }
            ]
            """);
        var deduped = ServerHealthCache.Load(path);
        Assert.Equal(1, deduped.Count);
        Assert.True(deduped.Find("NL")!.Success);
    }

    [Fact]
    public void DnsPath_skips_process_path_regex_rules_without_domain_filter()
    {
        var dns = JsonNode.Parse("""
            {
              "servers": [
                { "tag": "dns-direct", "type": "https", "server": "1.1.1.1" },
                { "tag": "dns-tunnel", "type": "https", "server": "8.8.8.8", "detour": "auto" },
                { "tag": "fakeip", "type": "fakeip" }
              ],
              "rules": [
                { "process_path_regex": ["(?i)(^|[/\\\\])telegram\\.exe$"], "server": "dns-direct" },
                { "process_path": ["C:\\Apps\\app.exe"], "server": "dns-direct" },
                { "domain_suffix": ["rutracker.org"], "server": "fakeip" },
                { "domain_suffix": ["rutracker.org"], "server": "dns-tunnel" }
              ],
              "final": "dns-direct"
            }
            """)!;

        var (tag, _) = DnsPath.Match(dns, "forum.rutracker.org");
        Assert.Equal("fakeip", tag);

        var realTag = DnsPath.MatchRealUpstreamTag(dns, "forum.rutracker.org");
        Assert.Equal("dns-tunnel", realTag);
    }

    [Fact]
    public void HostsFile_RuleOrder_ignores_disabled_and_off_rules()
    {
        var ruleSet = new RuleSet
        {
            Operating = OperatingMode.Selective,
            DefaultMode = RoutingMode.Direct,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Domain, Value = "disabled.example.com", Mode = RoutingMode.Proxy, Enabled = false },
                new RoutingRule { Match = MatchKind.Domain, Value = "off.example.com", Mode = RoutingMode.Proxy, Off = true },
                new RoutingRule { Match = MatchKind.Domain, Value = "active.example.com", Mode = RoutingMode.Proxy, Enabled = true },
            ],
        };

        var hostsPath = Path.Combine(_tempDir, "hosts");
        File.WriteAllLines(hostsPath,
        [
            "198.51.100.1 disabled.example.com",
            "198.51.100.2 off.example.com",
            "198.51.100.3 active.example.com",
        ]);

        var pinned = HostsFile.CollectPinnedProxy(ruleSet, out _, hostsPath);

        Assert.Contains("198.51.100.3/32", pinned.Addresses);
        Assert.DoesNotContain("198.51.100.1/32", pinned.Addresses);
        Assert.DoesNotContain("198.51.100.2/32", pinned.Addresses);
    }

    [Fact]
    public async Task HostsEditor_AnswersAsync_supports_IPv6_and_CheckAsync_skips_IPv6_probe_without_IPv6_entries()
    {
        // Для файла только с заглушками (без IPv6) CheckAsync не должен ждать 3-секундный таймаут IPv6.
        var sw = Stopwatch.StartNew();
        var entries = new[]
        {
            new HostsEntry { Line = 0, Enabled = true, Address = "127.0.0.1", Names = ["localhost"] },
            new HostsEntry { Line = 1, Enabled = true, Address = "::1", Names = ["localhost"] },
        };
        var results = await HostsEditor.CheckAsync(entries, CancellationToken.None);
        sw.Stop();

        Assert.Empty(results);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"CheckAsync без реальных IPv6 занял {sw.ElapsedMilliseconds} мс");

        // Если IPv6 loopback включён в ОС, поднимаем локальный слушатель IPv6 и проверяем,
        // что AnswersAsync подключается по IPv6 (раньше new TcpClient() создавал IPv4-сокет и всегда падал).
        if (Socket.OSSupportsIPv6)
        {
            var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                bool alive = await HostsEditor.AnswersAsync("::1", cts.Token, port);
                Assert.True(alive);
            }
            finally
            {
                listener.Stop();
            }
        }
    }

    [Fact]
    public void EngineKeys_and_EnginePorts_invalidate_cache_on_length_change_with_same_timestamp()
    {
        var path = Path.Combine(_tempDir, "singbox.json");
        var fixedStamp = new DateTime(2026, 12, 24, 1, 0, 0, DateTimeKind.Utc);

        File.WriteAllText(path, """
            {
              "experimental": { "clash_api": { "external_controller": "127.0.0.1:9090", "secret": "s1" } },
              "inbounds": [{ "tag": "health-in", "listen_port": 21090, "users": [{ "username": "u1", "password": "p1" }] }]
            }
            """);
        File.SetLastWriteTimeUtc(path, fixedStamp);

        var k1 = EngineKeys.Current(path);
        var p1 = EnginePorts.Current(path);
        Assert.Equal("s1", k1?.ClashSecret);
        Assert.Equal(9090, p1.ClashPort);
        Assert.Equal(21090, p1.HealthPort);

        // Перезаписываем другим размером, но с тем же LastWriteTimeUtc.
        File.WriteAllText(path, """
            {
              "experimental": { "clash_api": { "external_controller": "127.0.0.1:19091", "secret": "secret-longer-2" } },
              "inbounds": [{ "tag": "health-in", "listen_port": 21099, "users": [{ "username": "user-2", "password": "password-2" }] }]
            }
            """);
        File.SetLastWriteTimeUtc(path, fixedStamp);

        var k2 = EngineKeys.Current(path);
        var p2 = EnginePorts.Current(path);
        Assert.Equal("secret-longer-2", k2?.ClashSecret);
        Assert.Equal(19091, p2.ClashPort);
        Assert.Equal(21099, p2.HealthPort);

        // После удаления файла кэш не должен отдавать старые ключи.
        File.Delete(path);
        Assert.Null(EngineKeys.Current(path));
        Assert.Equal(TunnelStatus.DefaultClashPort, EnginePorts.Current(path).ClashPort);
    }

    [Fact]
    public async Task SingBoxRunner_WaitForReadyAsync_exits_immediately_when_process_dies()
    {
        bool alive = true;
        var sw = Stopwatch.StartNew();

        bool ready = await SingBoxRunner.WaitForReadyAsync(
            isAlive: () => alive,
            isPortAccepting: _ =>
            {
                alive = false;
                return Task.FromResult(false);
            },
            timeout: TimeSpan.FromSeconds(10),
            pollInterval: TimeSpan.FromSeconds(5),
            cancellationToken: CancellationToken.None);

        sw.Stop();

        Assert.False(ready);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"WaitForReadyAsync ждал {sw.ElapsedMilliseconds} мс после смерти процесса");
    }

    private sealed class FastSignalService : SupervisedService
    {
        private volatile bool _ready;
        private int _checks;
        private Stopwatch? _wakeSw;

        public int Checks => Volatile.Read(ref _checks);
        public TimeSpan? WakeElapsed => _wakeSw?.Elapsed;

        public override string Name => "fast-signal";
        public override IReadOnlyList<string> EngineProcessNames => [];
        public override string? ValidatePrerequisites() => null;

        protected override ProcessStartInfo BuildStartInfo()
        {
            // На Windows ждём через ping.exe, на Unix — через нативный /bin/sleep (процесс-заглушка).
            if (!OperatingSystem.IsWindows())
            {
                var unix = new ProcessStartInfo("/bin/sleep")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                unix.ArgumentList.Add("60");
                return unix;
            }

            var psi = new ProcessStartInfo("ping.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("60");
            psi.ArgumentList.Add("127.0.0.1");
            return psi;
        }

        public override Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _checks) == 1)
            {
                _wakeSw = Stopwatch.StartNew();
                _ = Task.Run(async () =>
                {
                    await Task.Delay(30);
                    _ready = true;
                    SignalReady();
                });
                return Task.FromResult(ServiceCheck.Broken);
            }

            _wakeSw?.Stop();
            return Task.FromResult(_ready ? ServiceCheck.Healthy : ServiceCheck.Broken);
        }
    }

    private sealed class FastCrashService : SupervisedService
    {
        public override string Name => "fast-crash";
        public override IReadOnlyList<string> EngineProcessNames => [];
        public override string? ValidatePrerequisites() => null;

        protected override ProcessStartInfo BuildStartInfo()
        {
            // Код выхода 7 укладывается в 8 бит POSIX, поэтому на Unix используем /bin/sh.
            if (!OperatingSystem.IsWindows())
            {
                var unix = new ProcessStartInfo("/bin/sh")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                unix.ArgumentList.Add("-c");
                unix.ArgumentList.Add("exit 7");
                return unix;
            }

            var psi = new ProcessStartInfo("cmd.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("exit 7");
            return psi;
        }

        public override async Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return ServiceCheck.Broken;
        }
    }
}

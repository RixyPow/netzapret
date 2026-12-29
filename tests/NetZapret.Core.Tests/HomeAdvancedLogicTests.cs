using System.Text;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

public sealed class HomeAdvancedLogicTests
{
    private sealed class ChunkedMemoryStream(byte[] bytes, int maxChunk) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= bytes.Length)
                return 0;

            int n = Math.Min(Math.Min(count, maxChunk), bytes.Length - _pos);
            Buffer.BlockCopy(bytes, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= bytes.Length)
                return ValueTask.FromResult(0);

            int n = Math.Min(Math.Min(buffer.Length, maxChunk), bytes.Length - _pos);
            bytes.AsSpan(_pos, n).CopyTo(buffer.Span);
            _pos += n;
            return ValueTask.FromResult(n);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ClashApi_ReadTrafficSnapshot_counts_top_level_connections_and_totals()
    {
        const string json = """
        {
          "downloadTotal": 987654,
          "uploadTotal": 123456,
          "connections": [
            {"id":"1","metadata":{"host":"a.example","nested":{"x":1}},"chains":["auto"]},
            {"id":"2","metadata":{"host":"b.example"}},
            {"id":"3","metadata":{"host":"c.example"}}
          ],
          "memory": 42000
        }
        """;

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var snap = await ClashApi.ReadTrafficSnapshotStreamAsync(ms, CancellationToken.None);

        Assert.NotNull(snap);
        Assert.Equal(123456, snap.Value.Up);
        Assert.Equal(987654, snap.Value.Down);
        Assert.Equal(3, snap.Value.ActiveConnections);
    }

    [Fact]
    public async Task ClashApi_ReadTrafficSnapshot_handles_bom_reverse_order_null_and_1byte_chunks()
    {
        const string json = """{"connections":null,"uploadTotal":50,"downloadTotal":70}""";
        var payload = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(json)).ToArray();

        using var stream = new ChunkedMemoryStream(payload, maxChunk: 1);
        var snap = await ClashApi.ReadTrafficSnapshotStreamAsync(stream, CancellationToken.None);

        Assert.NotNull(snap);
        Assert.Equal(50, snap.Value.Up);
        Assert.Equal(70, snap.Value.Down);
        Assert.Equal(0, snap.Value.ActiveConnections);
    }

    [Fact]
    public async Task ClashApi_ReadTrafficSnapshot_handles_connections_before_totals()
    {
        const string json = """{"connections":[{"id":"a"},{"id":"b"}],"uploadTotal":11,"downloadTotal":22}""";
        using var stream = new ChunkedMemoryStream(Encoding.UTF8.GetBytes(json), maxChunk: 7);
        var snap = await ClashApi.ReadTrafficSnapshotStreamAsync(stream, CancellationToken.None);

        Assert.NotNull(snap);
        Assert.Equal(11, snap.Value.Up);
        Assert.Equal(22, snap.Value.Down);
        Assert.Equal(2, snap.Value.ActiveConnections);
    }

    [Fact]
    public void TrafficRate_computes_and_formats_rates_safely()
    {
        var t0 = new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddSeconds(2);

        var r = TrafficRate.Compute(1000, 2000, t0, 5000, 2_099_152, t1);
        Assert.NotNull(r);
        Assert.Equal(2000, r.Value.UpBytesPerSec, 1);
        Assert.Equal(1_048_576, r.Value.DownBytesPerSec, 1);

        // Сброс счётчика при перезапуске движка даёт null.
        Assert.Null(TrafficRate.Compute(5000, 5000, t0, 100, 5000, t1));
        Assert.Null(TrafficRate.Compute(1000, 1000, t0, 2000, 2000, t0.AddMilliseconds(10)));

        Assert.Equal("0 Б/с", TrafficRate.Format(0));
        Assert.Equal("512 Б/с", TrafficRate.Format(512));
        Assert.Equal("1.5 КБ/с", TrafficRate.Format(1536));
        Assert.Equal("2.5 МБ/с", TrafficRate.Format(2.5 * 1024 * 1024));
        Assert.Equal("1.25 ГБ/с", TrafficRate.Format(1.25 * 1024 * 1024 * 1024));
    }

    [Fact]
    public void ServerQuickPick_orders_current_recent_then_fastest_and_skips_service_tags()
    {
        var candidates = new[] { "auto-latency", "direct", "🇩🇪 Германия", "🇫🇮 Финляндия", "🇳🇱 Нидерланды", "🇵🇱 Польша" };
        var liveHistory = new Dictionary<string, (double Ms, DateTimeOffset At)>(StringComparer.Ordinal)
        {
            ["🇩🇪 Германия"] = (85, DateTimeOffset.UtcNow),
            ["🇳🇱 Нидерланды"] = (42, DateTimeOffset.UtcNow),
        };
        var cachedHealth = new Dictionary<string, ServerHealth>(StringComparer.Ordinal)
        {
            ["🇫🇮 Финляндия"] = new() { Tag = "🇫🇮 Финляндия", Success = true, LatencyMs = 31, CheckedAt = DateTimeOffset.UtcNow },
            ["🇵🇱 Польша"] = new() { Tag = "🇵🇱 Польша", Success = false, LatencyMs = 15, CheckedAt = DateTimeOffset.UtcNow },
        };
        var recent = new[] { new ExitSeen("🇩🇪 Германия", DateTimeOffset.UtcNow) };

        Assert.True(ServerQuickPick.SupportsAutoLatency(candidates));
        Assert.Equal(31, ServerQuickPick.LatencyOf("🇫🇮 Финляндия", liveHistory, cachedHealth));
        Assert.Null(ServerQuickPick.LatencyOf("🇵🇱 Польша", liveHistory, cachedHealth));

        var list = ServerQuickPick.Build(candidates, liveHistory, recent, cachedHealth, currentExit: "🇳🇱 Нидерланды");

        Assert.Equal(4, list.Count);
        Assert.Equal("🇳🇱 Нидерланды", list[0].Tag);
        Assert.True(list[0].IsCurrent);
        Assert.Equal(42, list[0].LatencyMs);

        Assert.Equal("🇩🇪 Германия", list[1].Tag);
        Assert.True(list[1].IsRecent);

        Assert.Equal("🇫🇮 Финляндия", list[2].Tag);
        Assert.Equal(31, list[2].LatencyMs);

        Assert.Equal("🇵🇱 Польша", list[3].Tag);
        Assert.Null(list[3].LatencyMs);

        Assert.Equal("Accent", ServerQuickPick.LatencyColorKey(80));
        Assert.Equal("Warn", ServerQuickPick.LatencyColorKey(220));
        Assert.Equal("Danger", ServerQuickPick.LatencyColorKey(480));
    }

    [Fact]
    public void SubscriptionAlerts_detects_expiry_and_quota_exhaustion()
    {
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

        var okInfo = new SubscriptionInfo
        {
            Servers = [new ProxyServer { Tag = "FI", Protocol = ProxyProtocol.Vless, Host = "1.2.3.4", Port = 443, Credential = "u" }],
            ExpiresAt = now.AddDays(30),
            TotalBytes = 100L << 30,
            DownloadBytes = 10L << 30,
        };
        Assert.Null(SubscriptionAlerts.Evaluate([("Основная", "https://sub/ok")], _ => okInfo, _ => [], now));

        var soonInfo = okInfo with { ExpiresAt = now.AddHours(30) };
        var soon = SubscriptionAlerts.Evaluate([("Основная", "https://sub/soon")], _ => soonInfo, _ => [], now);
        Assert.NotNull(soon);
        Assert.False(soon.IsDanger);
        Assert.Equal("скоро истечёт", soon.ShortBadge);

        var expiredInfo = okInfo with { ExpiresAt = now.AddHours(-2) };
        var expired = SubscriptionAlerts.Evaluate([("Основная", "https://sub/exp")], _ => expiredInfo, _ => [], now);
        Assert.NotNull(expired);
        Assert.True(expired.IsDanger);
        Assert.Equal("истекла", expired.ShortBadge);

        var emptyQuota = okInfo with { DownloadBytes = 100L << 30 };
        var quota = SubscriptionAlerts.Evaluate([("Лимитная", "https://sub/q")], _ => emptyQuota, _ => [], now);
        Assert.NotNull(quota);
        Assert.True(quota.IsDanger);
        Assert.Equal("лимит исчерпан", quota.ShortBadge);
    }

    [Fact]
    public void EngineHealth_ExtraHomeServices_and_PidSummary_handle_extra_processes_and_restarts()
    {
        var state = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = DateTimeOffset.Now,
            Services =
            [
                new ServiceState { Name = "winws2", Health = ServiceHealth.Healthy, ProcessId = 101, RestartCount = 2 },
                new ServiceState { Name = "sing-box", Health = ServiceHealth.Healthy, ProcessId = 202, RestartCount = 0 },
                new ServiceState { Name = TgWsProxyService.ServiceName, Health = ServiceHealth.Healthy, ProcessId = 303 },
                new ServiceState { Name = "mod:molt:client", Health = ServiceHealth.Healthy, ProcessId = 404, RestartCount = 1 },
            ],
        };

        Assert.Equal("№101 · перез. 2", EngineHealth.EnginePidSummary(101, 2, advanced: true));
        Assert.Equal("№202", EngineHealth.EnginePidSummary(202, 0, advanced: true));
        Assert.Equal(string.Empty, EngineHealth.EnginePidSummary(101, 2, advanced: false));
        Assert.Contains("Перезапускался за сеанс: 2", EngineHealth.EnginePidTooltip(101, 2, advanced: true));

        var extras = EngineHealth.ExtraHomeServices(state, running: true, tgProxyKeeperRunning: true,
            modId => modId == "molt" ? "Molt" : null);

        Assert.Equal(2, extras.Count);
        Assert.Equal("TG Proxy", extras[0].Label);
        Assert.Equal("tgproxy", extras[0].TargetSection);
        Assert.Equal("Molt", extras[1].Label);
        Assert.Equal("mod:molt", extras[1].TargetSection);
        Assert.Equal(1, extras[1].RestartCount);

        // При остановленных движках, но живом TG Proxy окна — остаётся только он.
        var keeperOnly = EngineHealth.ExtraHomeServices(null, running: false, tgProxyKeeperRunning: true);
        var single = Assert.Single(keeperOnly);
        Assert.Equal("TG Proxy", single.Label);
    }

    [Fact]
    public void HomeFooterSummary_builds_non_redundant_telemetry()
    {
        var hybrid = new AppSettings
        {
            Mode = OperatingMode.Selective,
            SubscriptionUrl = "https://example.invalid/sub",
            PresetName = "Universal V15",
            DnsLeakGuard = true,
            GameFilter = true,
            LocalProxyOn = true,
            LocalProxyPort = 2080,
        };

        var text = HomeFooterSummary.Build(running: true, tunnelRunning: true, activeConnections: 19, hybrid, tgProxyRunning: true);
        Assert.Contains("Соединений: 19", text);
        Assert.Contains("Щит DNS", text);
        Assert.Contains("Game filter", text);
        Assert.Contains("Прокси :2080", text);
        Assert.Contains("TG Proxy", text);
        Assert.DoesNotContain("Universal V15", text);

        var tunnelKs = hybrid with { Mode = OperatingMode.ProxyAll, KillSwitch = true };
        var ksText = HomeFooterSummary.Build(running: true, tunnelRunning: true, activeConnections: 5, tunnelKs, tgProxyRunning: false);
        Assert.Contains("Kill switch", ksText);

        var stopped = HomeFooterSummary.Build(running: false, tunnelRunning: false, activeConnections: null, new AppSettings(), tgProxyRunning: false);
        Assert.StartsWith("Движки остановлены", stopped);
    }

    [Fact]
    public void HomeQuickSwitches_catalog_icons_inherit_from_parent_tab_when_missing()
    {
        Assert.NotEmpty(HomeQuickSwitches.All);
        Assert.Equal(HomeQuickSwitches.All.Count, HomeQuickSwitches.All.Select(s => s.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Переключатели с собственным значком возвращают его.
        var gf = HomeQuickSwitches.Find("desync.game_filter")!;
        Assert.Equal(("\uE7FC", (string?)null), HomeQuickSwitches.EffectiveIcon(gf));

        // Переключатели без собственного значка берут значок своей вкладки.
        var foreign = HomeQuickSwitches.Find("vpn.foreign_only")!;
        Assert.Null(foreign.IconGlyph);
        Assert.Equal(("\uE774", (string?)null), HomeQuickSwitches.EffectiveIcon(foreign));

        var tg = HomeQuickSwitches.Find("tg.enabled")!;
        Assert.Equal(((string?)null, HomeQuickSwitches.TelegramPlaneShape), HomeQuickSwitches.EffectiveIcon(tg));

        var autoDns = HomeQuickSwitches.Find("dns.auto")!;
        Assert.Equal(("\uE968", (string?)null), HomeQuickSwitches.EffectiveIcon(autoDns));

        // У каждого переключателя в каталоге обязательно разрешается хотя бы глиф или векторная форма.
        foreach (var spec in HomeQuickSwitches.All)
        {
            var (glyph, shape) = HomeQuickSwitches.EffectiveIcon(spec);
            Assert.True(!string.IsNullOrWhiteSpace(glyph) || !string.IsNullOrWhiteSpace(shape),
                $"У переключателя {spec.Id} не определился значок.");
        }
    }

    [Fact]
    public void HomeQuickSwitches_resolve_normalize_and_toggle_cover_all_tabs()
    {
        // По умолчанию null даёт 6 стандартных переключателей, а NormalizeForSave возвращает null.
        Assert.Equal(HomeQuickSwitches.DefaultIds, HomeQuickSwitches.ResolveSelected(null));
        Assert.Null(HomeQuickSwitches.NormalizeForSave(HomeQuickSwitches.DefaultIds));

        // Пользовательский набор сохраняет порядок и убирает дубли и неизвестные ключи.
        var custom = HomeQuickSwitches.ResolveSelected(["look.animations", "unknown.id", "vpn.warp", "LOOK.ANIMATIONS"]);
        Assert.Equal(["look.animations", "vpn.warp"], custom);
        Assert.Equal(["look.animations", "vpn.warp"], HomeQuickSwitches.NormalizeForSave(custom));

        // Пустой список разрешён (пользователь скрыл все встроенные чипы).
        Assert.Empty(HomeQuickSwitches.ResolveSelected([]));
        Assert.Empty(HomeQuickSwitches.NormalizeForSave([])!);

        var baseSettings = new AppSettings
        {
            Mode = OperatingMode.Selective,
            SubscriptionUrl = "https://example.invalid/sub",
            PresetName = "Universal V15",
        };
        var runtime = new QuickSwitchRuntime(Running: true, TgProxyRunning: false, ThemeId: "dark", ThemeWideDefault: true);

        // Тумблер оформления меняет настройку сразу без предложения перезапуска движков.
        Assert.True(HomeQuickSwitches.TryToggle("look.animations", baseSettings, runtime, out var animOff, out var animOut));
        Assert.False(animOff.Animations);
        Assert.True(animOut.Effects.HasFlag(QuickSwitchEffect.RefreshMotion));
        Assert.False(animOut.Effects.HasFlag(QuickSwitchEffect.OfferRestart));

        // WARP включает карточку и предлагает перезапуск.
        Assert.True(HomeQuickSwitches.TryToggle("vpn.warp", baseSettings, runtime, out var warpOn, out var warpOut));
        Assert.True(warpOn.WarpEnabled);
        Assert.True(warpOn.WarpCard == true);
        Assert.True(warpOut.Effects.HasFlag(QuickSwitchEffect.OfferRestart));

        // DNS роутера без предварительной проверки роутера не включается вслепую, а ведёт на вкладку DNS.
        Assert.False(HomeQuickSwitches.TryToggle("dns.router", baseSettings, runtime, out _, out var routerOut));
        Assert.Equal("dns", routerOut.OpenSection);

        // Скрытые чипы модов определяются по ключу mod:<id>:<actionId>.
        var withHidden = baseSettings with { HomeHiddenModActions = [HomeQuickSwitches.ModActionKey("adblock", "toggle-adblock")] };
        Assert.True(HomeQuickSwitches.IsModActionHidden(withHidden, "adblock", "toggle-adblock"));
        Assert.False(HomeQuickSwitches.IsModActionHidden(withHidden, "sample-mod", "open-sample"));
    }
}

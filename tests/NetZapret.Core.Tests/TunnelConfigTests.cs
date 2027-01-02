using System.Net;
using System.Text;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Сборка конфига туннеля — из настроек, правил и подписки.
/// </summary>
public sealed class TunnelConfigTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"netzapret-tunnel-{Guid.NewGuid():N}");

    private readonly IDisposable _pathsScope;

    private const string Subscription = """
        vless://b7f3c1d2-4a5e-4c11-9f2b-8e7d6a1c0f33@us.example.com:443?security=reality&encryption=none&flow=xtls-rprx-vision&fp=chrome&pbk=jNXHt1yRo0vDuchQlIP6Z0ZvjT3KtzVI-T4E7RoLJS0&sid=0123456789abcdef&sni=www.microsoft.com&type=tcp#USA
        vless://00000000-0000-0000-0000-000000000000@0.0.0.0:1337?type=tcp#---%20%D0%B4%D0%BE%20%D0%BA%D0%BE%D0%BD%D1%86%D0%B0%20---
        """;

    public TunnelConfigTests()
    {
        var configDir = Path.Combine(_root, "config");
        var runtimeDir = Path.Combine(_root, "runtime");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(runtimeDir);

        File.WriteAllText(Path.Combine(configDir, "rules.yaml"), """
            mode: selective
            rules:
              - match: domain
                value: "*.rutracker.org"
                mode: proxy
              - match: domain
                value: "*.youtube.com"
                mode: desync
            default:
              mode: direct
            """);

        // Изолируем пути через AppPaths.UseScope без смены глобального CurrentDirectory
        // (безопасно для параллельного запуска в NetZapret.Core.Tests и на Linux).
        _pathsScope = AppPaths.UseScope(
            configDirectory: configDir,
            runtimeDirectory: runtimeDir);
    }

    public void Dispose()
    {
        _pathsScope.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (Exception) { }
    }

    private sealed class Panel : IDisposable
    {
        private readonly HttpListener _listener = new();

        public string Url { get; }

        public Panel(string body)
        {
            int port = FreePort();
            Url = $"http://127.0.0.1:{port}/sub";

            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();

            _ = Task.Run(async () =>
            {
                try
                {
                    var context = await _listener.GetContextAsync();
                    var bytes = Encoding.ASCII.GetBytes(
                        Convert.ToBase64String(Encoding.UTF8.GetBytes(body)));

                    context.Response.Headers.Add("profile-title", "Тестовая панель");
                    context.Response.ContentLength64 = bytes.Length;

                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
                catch (Exception)
                {
                }
            });
        }

        private static int FreePort()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            return port;
        }

        public void Dispose() => _listener.Close();
    }

    private async Task<JsonElement> BuildAsync(Func<AppSettings, AppSettings>? tweak = null)
    {
        using var panel = new Panel(Subscription);

        var configPath = AppPaths.RuntimePath("singbox.json");
        var settings = new AppSettings
        {
            SubscriptionUrl = panel.Url,
            RulesPath = AppPaths.ConfigPath("rules.yaml"),
            ProxyConfigPath = configPath,
        };

        var outcome = await TunnelConfig.BuildAsync(
            tweak is null ? settings : tweak(settings), CancellationToken.None);

        Assert.True(outcome.Ok, outcome.Message);

        return JsonDocument.Parse(File.ReadAllText(configPath)).RootElement;
    }

    [Fact]
    public async Task A_config_is_written()
    {
        var root = await BuildAsync();

        Assert.True(root.TryGetProperty("outbounds", out _));
        Assert.True(root.TryGetProperty("inbounds", out _));
        Assert.True(root.TryGetProperty("route", out _));
    }

    [Fact]
    public async Task A_subscription_separator_never_becomes_an_exit()
    {
        var root = await BuildAsync();

        var tags = root.GetProperty("outbounds")
            .EnumerateArray()
            .Select(o => o.GetProperty("tag").GetString())
            .ToList();

        Assert.Contains(tags, t => t is not null && t.Contains("USA", StringComparison.Ordinal));
        Assert.DoesNotContain(tags, t => t is not null && t.Contains("до конца", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_health_inbound_is_always_there(bool asked)
    {
        var root = await BuildAsync(s => s with { VerifyTraffic = asked });

        var inbounds = root.GetProperty("inbounds")
            .EnumerateArray()
            .Select(i => i.GetProperty("tag").GetString())
            .ToList();

        Assert.Contains("health-in", inbounds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Warp_and_the_subscription_are_one_or_the_other(bool warp)
    {
        var root = await BuildAsync(s => s with { WarpEnabled = warp });

        var tags = root.GetProperty("outbounds")
            .EnumerateArray()
            .Select(o => o.GetProperty("tag").GetString() ?? string.Empty)
            .ToList();

        Assert.Equal(!warp, tags.Any(t => t.Contains("USA", StringComparison.Ordinal)));
        Assert.Equal(warp, tags.Any(t => t.Contains("WARP", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task The_engine_cache_path_is_absolute()
    {
        var root = await BuildAsync(s => s with { WarpEnabled = true });

        var cache = root.GetProperty("experimental").GetProperty("cache_file");

        Assert.True(cache.GetProperty("enabled").GetBoolean());

        var path = cache.GetProperty("path").GetString();

        Assert.False(string.IsNullOrWhiteSpace(path));
        Assert.True(
            Path.IsPathFullyQualified(path!),
            $"путь к кэшу «{path}» не полный — движок разрешит его от своего каталога");
    }

    [Fact]
    public async Task The_fake_ip_memory_follows_the_setting()
    {
        var on = await BuildAsync();
        var cache = on.GetProperty("experimental").GetProperty("cache_file");

        Assert.True(cache.GetProperty("enabled").GetBoolean());
        Assert.True(cache.GetProperty("store_fakeip").GetBoolean());
        Assert.False(cache.TryGetProperty("store_masque_config", out _));

        var off = await BuildAsync(s => s with { FakeIpMemory = false });

        Assert.False(off.GetProperty("experimental").TryGetProperty("cache_file", out _));
    }

    [Fact]
    public async Task Without_a_subscription_it_refuses_out_loud()
    {
        var outcome = await TunnelConfig.BuildAsync(
            new AppSettings { SubscriptionUrl = null }, CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Contains("одписк", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreachable_panel_is_reported_not_thrown()
    {
        var outcome = await TunnelConfig.BuildAsync(
            new AppSettings
            {
                SubscriptionUrl = "http://127.0.0.1:1/sub",
                RulesPath = AppPaths.ConfigPath("rules.yaml"),
            },
            CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Contains("не собрался", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chosen_spare_dns_reaches_the_tunnel_config()
    {
        var root = await BuildAsync(s => s with { DnsServer = "8.8.4.4", SpareDnsServer = "9.9.9.10" });

        var spare = root.GetProperty("dns").GetProperty("servers").EnumerateArray()
            .First(s => s.GetProperty("tag").GetString() == NetZapret.Proxy.SingBoxOptions.DnsSpareTag);

        Assert.Equal("9.9.9.10", spare.GetProperty("server").GetString());
        Assert.Equal("dns10.quad9.net", spare.GetProperty("tls").GetProperty("server_name").GetString());
    }

    [Fact]
    public async Task Reality_mlkem_follows_the_setting()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.RealityMlkem);
        Assert.True(defaults.RealityMlkemAuto);

        var auto = await BuildAsync();
        var autoUsa = auto.GetProperty("outbounds").EnumerateArray()
            .Single(o => (o.GetProperty("tag").GetString() ?? string.Empty).Contains("USA", StringComparison.Ordinal));
        Assert.False(autoUsa.GetProperty("tls").GetProperty("reality").TryGetProperty("support_x25519mlkem768", out _));

        var cache = NetZapret.Proxy.ServerHealthCache.Load();
        cache.Set(new NetZapret.Proxy.ServerHealth
        {
            Tag = autoUsa.GetProperty("tag").GetString()!,
            Success = true,
            LatencyMs = 200,
            CheckedAt = DateTimeOffset.Now,
            RealityMlkem = true,
        });
        cache.Save();

        var autoPicked = await BuildAsync();
        var autoPickedUsa = autoPicked.GetProperty("outbounds").EnumerateArray()
            .Single(o => (o.GetProperty("tag").GetString() ?? string.Empty).Contains("USA", StringComparison.Ordinal));
        Assert.True(autoPickedUsa.GetProperty("tls").GetProperty("reality").GetProperty("support_x25519mlkem768").GetBoolean());

        var on = await BuildAsync(s => s with { RealityMlkem = true, RealityMlkemAuto = false });
        var onUsa = on.GetProperty("outbounds").EnumerateArray()
            .Single(o => (o.GetProperty("tag").GetString() ?? string.Empty).Contains("USA", StringComparison.Ordinal));
        var onReality = onUsa.GetProperty("tls").GetProperty("reality");

        Assert.True(onReality.GetProperty("support_x25519mlkem768").GetBoolean());
        Assert.Equal("chrome", onUsa.GetProperty("tls").GetProperty("utls").GetProperty("fingerprint").GetString());

        var off = await BuildAsync(s => s with { RealityMlkem = false, RealityMlkemAuto = false });
        var offUsa = off.GetProperty("outbounds").EnumerateArray()
            .Single(o => (o.GetProperty("tag").GetString() ?? string.Empty).Contains("USA", StringComparison.Ordinal));
        var offReality = offUsa.GetProperty("tls").GetProperty("reality");

        Assert.False(offReality.TryGetProperty("support_x25519mlkem768", out _));
    }

    [Fact]
    public void MissingTunnelExit_blocks_full_tunnel_without_exit_and_allows_desync_or_warp()
    {
        var fullTunnelNoExit = new AppSettings
        {
            Mode = NetZapret.Core.Rules.OperatingMode.ProxyAll,
            DesyncEnabled = false,
            TunnelEnabled = true,
            SubscriptionUrl = null,
            WarpEnabled = false,
            KeysEnabled = false,
        };
        var msg = TunnelConfig.MissingTunnelExit(fullTunnelNoExit);
        Assert.Equal(TunnelConfig.NoTunnelExitMessage, msg);
        Assert.True(NetZapret.Supervisor.ProblemDetector.IsMissingTunnelExitMessage(msg));

        var desyncOnly = fullTunnelNoExit with
        {
            Mode = NetZapret.Core.Rules.OperatingMode.DesyncOnly,
            DesyncEnabled = true,
            TunnelEnabled = false,
        };
        Assert.Null(TunnelConfig.MissingTunnelExit(desyncOnly));

        var fullTunnelWithWarp = fullTunnelNoExit with { WarpEnabled = true };
        Assert.Null(TunnelConfig.MissingTunnelExit(fullTunnelWithWarp));
    }
}

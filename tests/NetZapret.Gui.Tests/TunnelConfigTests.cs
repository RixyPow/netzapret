using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using NetZapret.Core;
using Xunit;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Tests;

/// <summary>
/// Сборка конфига туннеля — из настроек, правил и подписки.
/// </summary>
/// <remarks>
/// <para>
/// Самое дорогое место окна. Вечер 16.09 дал четыре поломки, и все четыре
/// жили здесь: путь со списком, где кириллица ломала разбор аргументов
/// Cygwin; относительный путь к кэшу, роняющий движок на старте; нулевой
/// байт в разделителе, из-за которого каждый рецепт выходил одношаговым;
/// порядок профилей winws2. Ни одну из них не поймал бы ни один
/// из пятисот тестов — они не доставали до <c>gui\</c>.
/// </para>
/// <para>
/// Подписка отдаётся своим сервером на петле, а не подкладывается объектом.
/// Разница существенная: так проверяется и <c>SubscriptionClient</c>, и разбор
/// base64, и заголовки панели — то есть весь путь, а не его середина. Сеть
/// при этом не нужна: слушатель поднимается на 127.0.0.1.
/// </para>
/// </remarks>
public sealed class TunnelConfigTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"netzapret-gui-{Guid.NewGuid():N}");

    private readonly string _was = Directory.GetCurrentDirectory();

    /// <summary>Два сервера: один настоящий, один заведомо негодный.</summary>
    /// <remarks>
    /// Негодный — разделитель подписки: панели вставляют такие строки ради
    /// подписи в списке, а адреса у них нет. Попав в конфиг, они становились
    /// выходом, который не набирается никогда, и группа автоподбора оседала
    /// на нём.
    /// </remarks>
    private const string Subscription = """
        vless://b7f3c1d2-4a5e-4c11-9f2b-8e7d6a1c0f33@us.example.com:443?security=reality&encryption=none&flow=xtls-rprx-vision&fp=chrome&pbk=jNXHt1yRo0vDuchQlIP6Z0ZvjT3KtzVI-T4E7RoLJS0&sid=0123456789abcdef&sni=www.microsoft.com&type=tcp#USA
        vless://00000000-0000-0000-0000-000000000000@0.0.0.0:1337?type=tcp#---%20%D0%B4%D0%BE%20%D0%BA%D0%BE%D0%BD%D1%86%D0%B0%20---
        """;

    public TunnelConfigTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        Directory.CreateDirectory(Path.Combine(_root, "runtime"));

        File.WriteAllText(Path.Combine(_root, "config", "rules.yaml"), """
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

        // Конфиг собирается по относительным путям — так его пишет и окно.
        Directory.SetCurrentDirectory(_root);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_was);

        try { Directory.Delete(_root, recursive: true); } catch (Exception) { }
    }

    /// <summary>Отдаёт подписку с петли, пока идёт проверка.</summary>
    /// <remarks>
    /// Порт берётся у системы: зашитый однажды столкнётся с чужим слушателем,
    /// и тест начнёт падать у одного человека из десяти без всякой причины.
    /// </remarks>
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
                    // Слушатель закрыт раньше запроса — обычный конец теста.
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

        var settings = new AppSettings
        {
            SubscriptionUrl = panel.Url,
            RulesPath = Path.Combine("config", "rules.yaml"),
            ProxyConfigPath = Path.Combine("runtime", "singbox.json"),
        };

        var outcome = await TunnelConfig.BuildAsync(
            tweak is null ? settings : tweak(settings), CancellationToken.None);

        Assert.True(outcome.Ok, outcome.Message);

        return JsonDocument.Parse(
            File.ReadAllText(Path.Combine("runtime", "singbox.json"))).RootElement;
    }

    /// <summary>Конфиг собирается и оказывается на диске.</summary>
    [Fact]
    public async Task A_config_is_written()
    {
        var root = await BuildAsync();

        Assert.True(root.TryGetProperty("outbounds", out _));
        Assert.True(root.TryGetProperty("inbounds", out _));
        Assert.True(root.TryGetProperty("route", out _));
    }

    /// <summary>
    /// Разделитель подписки в выходы не попадает.
    /// </summary>
    /// <remarks>
    /// Строка без набираемого адреса — <c>0.0.0.0:1337</c> — есть почти
    /// в каждой панели: ею подписывают разделы списка. Попав в группу
    /// автоподбора, она становилась выходом, который не отвечает никогда,
    /// и весь туннель молчал при живых серверах.
    /// </remarks>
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

    /// <summary>
    /// Служебный вход поднимается всегда, а не только под «Проверку прохода трафика».
    /// </summary>
    /// <remarks>
    /// Через него идут замер скорости и проверка блокировок через туннель.
    /// До 0.10.3 он шёл за настройкой, по умолчанию выключенной, и у большинства
    /// замер через туннель падал с «конечный компьютер отверг запрос» (01.10).
    /// Стучится ли в него супервизор, по-прежнему решает настройка.
    /// </remarks>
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

    /// <summary>
    /// WARP — одно из двух с подписками (владелец, 01.10): включён — в конфиге
    /// только он, выключен — только подписки.
    /// </summary>
    /// <remarks>
    /// До 01.10 WARP подмешивался к серверам подписки запасным, и этот тест
    /// требовал обратного.
    /// </remarks>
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

    /// <summary>
    /// Путь к кэшу движка — полный, а не относительный.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Поломка 0.5.4, стоившая вечера: движок запускается со своим текущим
    /// каталогом, и относительный путь уводил его в никуда. Падало на старте,
    /// а выглядело как неисправная подписка.
    /// </para>
    /// <para>
    /// Кэш появляется вместе с WARP и только с ним: хранится там учётная
    /// запись Cloudflare, которую движок заводит себе сам. Поэтому и проверка
    /// здесь, а не в общем случае — в общем случае секции просто нет, и тест
    /// «все пути полные» был бы зелёным, не проверив ничего.
    /// </para>
    /// <para>
    /// Проверяется именно <c>cache_file</c>, а не всякое поле с именем
    /// <c>path</c>: у транспорта это адрес внутри HTTP, вроде <c>/ws</c>,
    /// и требовать от него полного пути значило бы требовать бессмыслицы.
    /// </para>
    /// </remarks>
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

    /// <summary>
    /// Память подставных адресов — настройка: по умолчанию включена и даёт
    /// кэш с <c>store_fakeip</c>, выключенная — кэша без MASQUE не оставляет.
    /// </summary>
    /// <remarks>
    /// Владелец 20.10: «сделай, только чтобы это можно было выключить
    /// в настройках VPN, потом сравним работу». Сравнивать есть что, только
    /// если выключатель и правда убирает поле из конфига.
    /// </remarks>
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

    /// <summary>Без подписки конфиг не собирается, и об этом говорят словами.</summary>
    /// <remarks>
    /// Молчаливый отказ здесь означал бы запуск движков со вчерашним конфигом:
    /// настройка показывается новая, а туннель ведёт себя по-старому.
    /// </remarks>
    [Fact]
    public async Task Without_a_subscription_it_refuses_out_loud()
    {
        var outcome = await TunnelConfig.BuildAsync(
            new AppSettings { SubscriptionUrl = null }, CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Contains("одписк", outcome.Message, StringComparison.Ordinal);
    }

    /// <summary>Недоступная панель — тоже отказ, а не падение.</summary>
    [Fact]
    public async Task An_unreachable_panel_is_reported_not_thrown()
    {
        var outcome = await TunnelConfig.BuildAsync(
            new AppSettings
            {
                SubscriptionUrl = "http://127.0.0.1:1/sub",
                RulesPath = Path.Combine("config", "rules.yaml"),
            },
            CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Contains("не собрался", outcome.Message, StringComparison.Ordinal);
    }

    /// <summary>Выбранный запасной резолвер попадает в конфиг туннеля как remote-spare.</summary>
    [Fact]
    public async Task Chosen_spare_dns_reaches_the_tunnel_config()
    {
        var root = await BuildAsync(s => s with { DnsServer = "8.8.4.4", SpareDnsServer = "9.9.9.10" });

        var spare = root.GetProperty("dns").GetProperty("servers").EnumerateArray()
            .First(s => s.GetProperty("tag").GetString() == NetZapret.Proxy.SingBoxOptions.DnsSpareTag);

        Assert.Equal("9.9.9.10", spare.GetProperty("server").GetString());
        Assert.Equal("dns10.quad9.net", spare.GetProperty("tls").GetProperty("server_name").GetString());
    }

    /// <summary>
    /// Постквантовый REALITY: по умолчанию включён взаимоисключающий автовыбор (без ML-KEM,
    /// пока автоподбор не пометил сервер в <c>server-health.json</c>); принудительный режим
    /// добавляет <c>support_x25519mlkem768: true</c> всем серверам REALITY.
    /// </summary>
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

        // Пометка автоподбора в server-health.json включает ML-KEM точечно в режиме автовыбора.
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

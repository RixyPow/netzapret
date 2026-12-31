using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Поставляемые файлы правил разбираются.
/// </summary>
/// <remarks>
/// <para>
/// Опечатка в YAML не ломает компиляцию, но делает программу неработоспособной
/// у всех, кто её скачал. Прежде это проверял шаг CI, гонявший консольную
/// команду rules по каждому config/*.yaml. Консоль уходит, и проверка
/// переехала сюда — тем же вызовом, которым rules и читала файл.
/// </para>
/// <para>
/// Здесь она вдобавок гоняется локально, до сборки, а не только в CI.
/// </para>
/// </remarks>
public sealed class ShippedRulesTests
{
    private static string? Config()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "NetZapret.sln")))
                return Path.Combine(directory.FullName, "config");
        }

        return null;
    }

    [Fact]
    public void Every_shipped_yaml_parses()
    {
        var config = Config();
        if (config is null)
            return;

        // rules.user.yaml — личный файл владельца, в репозиторий не входит
        // и проверке не подлежит: у каждого он свой.
        var files = Directory.GetFiles(config, "*.yaml")
            .Where(f => !Path.GetFileName(f).Equals("rules.user.yaml", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.NotEmpty(files);

        var broken = new List<string>();

        foreach (var file in files)
        {
            try
            {
                RuleSetLoader.LoadFromFile(file);
            }
            catch (Exception ex)
            {
                broken.Add($"{Path.GetFileName(file)}: {ex.GetBaseException().Message}");
            }
        }

        Assert.True(broken.Count == 0, string.Join("\n", broken));
    }

    [Fact]
    public void The_base_rules_are_not_empty()
    {
        // Разобраться в ноль правил — тоже поломка, и молчаливая:
        // программа работает, только ничего никуда не ведёт.
        var config = Config();
        if (config is null)
            return;

        Assert.NotEmpty(RuleSetLoader.LoadFromFile(Path.Combine(config, "rules.yaml")).RuleSet.Rules);
    }

    /// <summary>
    /// Twitch — напрямую по умолчанию: под секцией «Twitch» пресета эфиры не играют
    /// (ошибка #2000, жалоба и замер 03.10).
    /// </summary>
    [Fact]
    public void Twitch_goes_around_the_desync_by_default()
    {
        var config = Config();
        if (config is null)
            return;

        var engine = RuleSetLoader.LoadFromFile(Path.Combine(config, "rules.yaml"));
        NetZapret.Zapret.RuleSetExpander.Expand(engine.RuleSet, Path.GetDirectoryName(config));

        var shield = NetZapret.Proxy.HostsFile.DescribeDesyncExclusions(
            engine.RuleSet, hostsPath: Path.Combine(Path.GetTempPath(), $"no-hosts-{Guid.NewGuid():N}"));

        foreach (var host in new[] { "www.twitch.tv", "usher.ttvnw.net", "eun12.playlist.ttvnw.net", "static-cdn.jtvnw.net" })
            Assert.Equal(NetZapret.Proxy.DesyncBypass.Direct, NetZapret.Proxy.HostsFile.BypassFor(shield, host));
    }

    /// <summary>
    /// «Эфиры» на «десинке», сайт — как был: видео и hermes под десинк, сайт в щите
    /// (03.10: у пользователя с #2000 Amazon напрямую не доходит, сайт на Fastly — да).
    /// </summary>
    [Fact]
    public void Twitch_streams_can_take_their_own_path()
    {
        var config = Config();
        if (config is null)
            return;

        var user = Path.Combine(Path.GetTempPath(), $"rules-user-{Guid.NewGuid():N}.yaml");

        try
        {
            File.WriteAllText(user, """
                rules:
                  - match: hostlist
                    value: "config/lists/twitch-video.txt"
                    mode: desync
                """);

            var engine = RuleSetLoader.LoadLayered(Path.Combine(config, "rules.yaml"), user);
            NetZapret.Zapret.RuleSetExpander.Expand(engine.RuleSet, Path.GetDirectoryName(config));

            static Connections.ConnectionEvent To(string host) => new()
            {
                Timestamp = DateTimeOffset.UnixEpoch,
                Protocol = Connections.ProtocolKind.Tcp,
                RemoteAddress = System.Net.IPAddress.Parse("203.0.113.7"),
                RemotePort = 443,
                Hostname = host,
            };

            Assert.Equal(RoutingMode.Desync, engine.Evaluate(To("usher.ttvnw.net")).Mode);
            Assert.Equal(RoutingMode.Desync, engine.Evaluate(To("hermes.twitch.tv")).Mode);
            Assert.Equal(RoutingMode.Direct, engine.Evaluate(To("www.twitch.tv")).Mode);

            var shield = NetZapret.Proxy.HostsFile.DescribeDesyncExclusions(
                engine.RuleSet, hostsPath: Path.Combine(Path.GetTempPath(), $"no-hosts-{Guid.NewGuid():N}"));
            var holes = NetZapret.Proxy.HostsFile.CollectShieldHoles(engine.RuleSet, shield);

            Assert.Equal(NetZapret.Proxy.DesyncBypass.None, NetZapret.Proxy.HostsFile.BypassFor(shield, "usher.ttvnw.net", holes));
            Assert.Equal(NetZapret.Proxy.DesyncBypass.None, NetZapret.Proxy.HostsFile.BypassFor(shield, "hermes.twitch.tv", holes));
            Assert.Equal(NetZapret.Proxy.DesyncBypass.Direct, NetZapret.Proxy.HostsFile.BypassFor(shield, "www.twitch.tv", holes));
        }
        finally
        {
            File.Delete(user);
        }
    }

    /// <summary>
    /// Зоны Akamai — в щите «напрямую», а имена Spotify и TikTok на них —
    /// за своими частями (03.10, картинки Battle.net под приёмом секции Fortnite).
    /// </summary>
    [Fact]
    public void Akamai_zones_are_shielded_but_named_services_keep_their_parts()
    {
        var config = Config();
        if (config is null)
            return;

        var engine = RuleSetLoader.LoadFromFile(Path.Combine(config, "rules.yaml"));
        NetZapret.Zapret.RuleSetExpander.Expand(engine.RuleSet, Path.GetDirectoryName(config));

        var shield = NetZapret.Proxy.HostsFile.DescribeDesyncExclusions(
            engine.RuleSet, hostsPath: Path.Combine(Path.GetTempPath(), $"no-hosts-{Guid.NewGuid():N}"));

        Assert.Contains(shield, each => each.Name == "akamaized.net" && each.Why == NetZapret.Proxy.DesyncBypass.Direct);
        Assert.Contains(shield, each => each.Name == "akamaihd.net" && each.Why == NetZapret.Proxy.DesyncBypass.Direct);

        static Connections.ConnectionEvent To(string host) => new()
        {
            Timestamp = DateTimeOffset.UnixEpoch,
            Protocol = Connections.ProtocolKind.Tcp,
            RemoteAddress = System.Net.IPAddress.Parse("203.0.113.7"),
            RemotePort = 443,
            Hostname = host,
        };

        Assert.Equal(RoutingMode.Direct, engine.Evaluate(To("blz-contentstack-images.akamaized.net")).Mode);
        Assert.Equal(RoutingMode.Direct, engine.Evaluate(To("bnetcmsus-a.akamaihd.net")).Mode);

        // Путь, выбранный человеком части со своими именами на Akamai, бьёт зону:
        // слой человека проверяется раньше базового.
        var user = Path.Combine(Path.GetTempPath(), $"rules-user-{Guid.NewGuid():N}.yaml");

        try
        {
            File.WriteAllText(user, """
                rules:
                  - match: hostlist
                    value: "config/lists/spotify-cdn.txt"
                    mode: proxy
                """);

            var layered = RuleSetLoader.LoadLayered(Path.Combine(config, "rules.yaml"), user);
            NetZapret.Zapret.RuleSetExpander.Expand(layered.RuleSet, Path.GetDirectoryName(config));

            Assert.Equal(RoutingMode.Proxy, layered.Evaluate(To("audio-ak-spotify-com.akamaized.net")).Mode);
            Assert.Equal(RoutingMode.Direct, layered.Evaluate(To("blz-contentstack-images.akamaized.net")).Mode);

            // «Десинк», выбранный человеком, — дыра в щите зоны: приём к нему вернётся.
            File.WriteAllText(user, """
                rules:
                  - match: hostlist
                    value: "config/lists/spotify-cdn.txt"
                    mode: desync
                """);

            var kept = RuleSetLoader.LoadLayered(Path.Combine(config, "rules.yaml"), user);
            NetZapret.Zapret.RuleSetExpander.Expand(kept.RuleSet, Path.GetDirectoryName(config));

            var exclusions = NetZapret.Proxy.HostsFile.DescribeDesyncExclusions(
                kept.RuleSet, hostsPath: Path.Combine(Path.GetTempPath(), $"no-hosts-{Guid.NewGuid():N}"));
            var holes = NetZapret.Proxy.HostsFile.CollectShieldHoles(kept.RuleSet, exclusions);

            Assert.Contains("audio-ak-spotify-com.akamaized.net", holes);
            Assert.Equal(NetZapret.Proxy.DesyncBypass.None,
                NetZapret.Proxy.HostsFile.BypassFor(exclusions, "audio-ak-spotify-com.akamaized.net", holes));
            Assert.Equal(NetZapret.Proxy.DesyncBypass.Direct,
                NetZapret.Proxy.HostsFile.BypassFor(exclusions, "blz-contentstack-images.akamaized.net", holes));
        }
        finally
        {
            File.Delete(user);
        }
    }

    /// <summary>
    /// Нейросети, закрытые по стране, — через VPN по умолчанию; не закрытые
    /// остаются на десинке (владелец 21.10, обсуждение №31; замер API того же дня).
    /// </summary>
    [Fact]
    public void Country_locked_ai_goes_through_the_tunnel_by_default()
    {
        var config = Config();
        if (config is null)
            return;

        static Connections.ConnectionEvent To(string host) => new()
        {
            Timestamp = DateTimeOffset.UnixEpoch,
            Protocol = Connections.ProtocolKind.Tcp,
            RemoteAddress = System.Net.IPAddress.Parse("203.0.113.7"),
            RemotePort = 443,
            Hostname = host,
        };

        var engine = RuleSetLoader.LoadFromFile(Path.Combine(config, "rules.yaml"));
        NetZapret.Zapret.RuleSetExpander.Expand(engine.RuleSet, Path.GetDirectoryName(config));

        foreach (var host in new[]
        {
            "chatgpt.com", "ab.chatgpt.com", "api.openai.com", "cdn.oaistatic.com", "files.oaiusercontent.com", "sora.com",
            "claude.ai", "api.anthropic.com", "www.claudeusercontent.com",
            "gemini.google.com", "aistudio.google.com", "generativelanguage.googleapis.com",
            "antigravity.google", "cloudcode-pa.googleapis.com", "daily-cloudcode-pa.googleapis.com", "antigravity-unleash.goog",
            "grok.com", "api.x.ai",
        })
            Assert.True(engine.Evaluate(To(host)).Mode == RoutingMode.Proxy, host);

        foreach (var host in new[] { "chat.mistral.ai", "www.perplexity.ai", "chat.deepseek.com", "huggingface.co", "www.google.com" })
            Assert.True(engine.Evaluate(To(host)).Mode == RoutingMode.Desync, host);

        // Путь, выбранный человеком, сильнее заводского.
        var user = Path.Combine(Path.GetTempPath(), $"rules-user-{Guid.NewGuid():N}.yaml");

        try
        {
            File.WriteAllText(user, """
                rules:
                  - match: hostlist
                    value: "config/lists/claude.txt"
                    mode: desync
                  - match: hostlist
                    value: "config/lists/gemini.txt"
                    mode: desync
                """);

            var layered = RuleSetLoader.LoadLayered(Path.Combine(config, "rules.yaml"), user);
            NetZapret.Zapret.RuleSetExpander.Expand(layered.RuleSet, Path.GetDirectoryName(config));

            Assert.Equal(RoutingMode.Desync, layered.Evaluate(To("claude.ai")).Mode);
            Assert.Equal(RoutingMode.Desync, layered.Evaluate(To("gemini.google.com")).Mode);
            Assert.Equal(RoutingMode.Proxy, layered.Evaluate(To("antigravity.google")).Mode);
            Assert.Equal(RoutingMode.Proxy, layered.Evaluate(To("cloudcode-pa.googleapis.com")).Mode);
            Assert.Equal(RoutingMode.Proxy, layered.Evaluate(To("grok.com")).Mode);
        }
        finally
        {
            File.Delete(user);
        }
    }

    [Fact]
    public void Gemini_and_Antigravity_share_their_own_folder()
    {
        var folder = Assert.Single(ServiceCatalog.All, s => s.Name == "Gemini и Antigravity");
        Assert.False(folder.Grouping);
        Assert.Equal(["config/lists/gemini.txt", "config/lists/antigravity.txt"], folder.Parts.Select(p => p.List));

        var ai = Assert.Single(ServiceCatalog.All, s => s.Name == "Нейросети");
        Assert.DoesNotContain(ai.Parts, p => p.List is "config/lists/gemini.txt" or "config/lists/antigravity.txt");
    }

    /// <summary>
    /// Новые игровые сервисы (08.12) лежат в полке «Игры» выключенными по умолчанию,
    /// а их списки существуют и непусты; дополнение EA покрывает rtm.tnt-ea.com и Apex CDN.
    /// </summary>
    [Fact]
    public void Added_game_services_are_default_off_and_ea_covers_tnt_and_apex_cdn()
    {
        var config = Config();
        if (config is null)
            return;

        var root = Path.GetDirectoryName(config)!;
        var gamesCatalog = Assert.Single(ServiceCatalog.All, s => s.Name == "Каталог игр");
        Assert.False(gamesCatalog.Grouping);
        Assert.All(gamesCatalog.Parts, p => Assert.True(p.DefaultOff, $"{p.Name} обязан быть выключен по умолчанию"));

        var extraServices = Assert.Single(ServiceCatalog.All, s => s.Name == "Дополнительные сервисы");
        Assert.False(extraServices.Grouping);
        Assert.All(extraServices.Parts, p => Assert.True(p.DefaultOff, $"{p.Name} обязан быть выключен по умолчанию"));

        foreach (var list in new[]
        {
            "config/lists/aion-plaync.txt",
            "config/lists/easyanticheat.txt",
            "config/lists/anticheatexpert.txt",
            "config/lists/dbd.txt",
            "config/lists/goose-goose-duck.txt",
            "config/lists/nexon.txt",
            "config/lists/arknights.txt",
            "config/lists/arknights-endfield.txt",
            "config/lists/mtg-arena.txt",
            "config/lists/vrchat.txt",
            "config/lists/vrchat-vcc.txt",
            "config/lists/poe.txt",
            "config/lists/minecraft-mods.txt",
            "config/lists/faceit.txt",
            "config/lists/nexusmods.txt",
            "config/lists/warface-voice.txt",
            "config/lists/arma-reforger.txt",
            "config/lists/supercell.txt",
            "config/lists/wuthering-waves.txt",
            "config/lists/warframe.txt",
            "config/lists/osu.txt",
        })
        {
            var part = Assert.Single(gamesCatalog.Parts, p => p.List == list);
            Assert.True(part.DefaultOff, $"{part.Name} обязан быть выключен по умолчанию");

            var full = Path.Combine(root, list);
            Assert.True(File.Exists(full), $"нет {list}");
            var entries = File.ReadAllLines(full).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
            Assert.NotEmpty(entries);
        }

        foreach (var list in new[]
        {
            "config/lists/stream-addons.txt",
            "config/lists/fluxer.txt",
            "config/lists/image-hosts.txt",
            "config/lists/canva.txt",
            "config/lists/patreon.txt",
            "config/lists/chess.txt",
            "config/lists/lastfm.txt",
            "config/lists/art-portfolios.txt",
        })
        {
            var part = Assert.Single(extraServices.Parts, p => p.List == list);
            Assert.True(part.DefaultOff, $"{part.Name} обязан быть выключен по умолчанию");

            var full = Path.Combine(root, list);
            Assert.True(File.Exists(full), $"нет {list}");
            var entries = File.ReadAllLines(full).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
            Assert.NotEmpty(entries);
        }

        var sc = File.ReadAllLines(Path.Combine(root, "config/lists/soundcloud.txt")).Select(l => l.Trim()).ToList();
        Assert.Contains("soundcloud.cloud", sc);

        var steam = File.ReadAllLines(Path.Combine(root, "config/lists/steam.txt")).Select(l => l.Trim()).ToList();
        Assert.Contains("steampipe.akamaized.net", steam);
        Assert.Contains("steamcommunity-a.akamaihd.net", steam);
        Assert.Contains("steamcdn-a.akamaihd.net", steam);

        // При явном выборе пути «EA и Origin» правило бьёт базовое *.akamaihd.net и берёт tnt-ea.com.
        var user = Path.Combine(Path.GetTempPath(), $"rules-ea-{Guid.NewGuid():N}.yaml");

        try
        {
            File.WriteAllText(user, """
                rules:
                  - match: hostlist
                    value: "config/lists/ea.txt"
                    mode: proxy
                """);

            var layered = RuleSetLoader.LoadLayered(Path.Combine(config, "rules.yaml"), user);
            NetZapret.Zapret.RuleSetExpander.Expand(layered.RuleSet, root);

            static Connections.ConnectionEvent To(string host) => new()
            {
                Timestamp = DateTimeOffset.UnixEpoch,
                Protocol = Connections.ProtocolKind.Tcp,
                RemoteAddress = System.Net.IPAddress.Parse("203.0.113.7"),
                RemotePort = 443,
                Hostname = host,
            };

            Assert.Equal(RoutingMode.Proxy, layered.Evaluate(To("rtm.tnt-ea.com")).Mode);
            Assert.Equal(RoutingMode.Proxy, layered.Evaluate(To("battlefield.com")).Mode);
            Assert.Equal(RoutingMode.Proxy, layered.Evaluate(To("apexlegends-a.akamaihd.net")).Mode);
            Assert.Equal(RoutingMode.Direct, layered.Evaluate(To("other-site.akamaihd.net")).Mode);
        }
        finally
        {
            File.Delete(user);
        }
    }

    /// <summary>
    /// Tribute (config/lists/tribute.txt, часть «Telegram → Tribute») идёт через VPN
    /// по умолчанию: app.tribute.tg на DigitalOcean морозится/таймаутит под десинком
    /// (замеры 27.12.2026 и 01.01.2027), а выбор пользователя перекрывает заводское правило.
    /// </summary>
    [Fact]
    public void Tribute_goes_through_the_tunnel_by_default()
    {
        var config = Config();
        if (config is null)
            return;

        var root = Path.GetDirectoryName(config)!;
        var telegram = Assert.Single(ServiceCatalog.All, s => s.Name == "Telegram");
        var tribute = Assert.Single(telegram.Parts, p => p.List == "config/lists/tribute.txt");
        Assert.Equal("Tribute", tribute.Name);
        Assert.Equal("app.tribute.tg", tribute.Probe);

        static Connections.ConnectionEvent To(string host) => new()
        {
            Timestamp = DateTimeOffset.UnixEpoch,
            Protocol = Connections.ProtocolKind.Tcp,
            RemoteAddress = System.Net.IPAddress.Parse("178.128.142.124"),
            RemotePort = 443,
            Hostname = host,
        };

        var engine = RuleSetLoader.LoadFromFile(Path.Combine(config, "rules.yaml"));
        NetZapret.Zapret.RuleSetExpander.Expand(engine.RuleSet, root);

        foreach (var host in new[] { "tribute.tg", "app.tribute.tg", "proxy.tribute.tg", "web.tribute.tg" })
            Assert.Equal(RoutingMode.Proxy, engine.Evaluate(To(host)).Mode);

        Assert.Equal(RoutingMode.Desync, engine.Evaluate(To("nottribute.tg")).Mode);

        var user = Path.Combine(Path.GetTempPath(), $"rules-tribute-{Guid.NewGuid():N}.yaml");

        try
        {
            File.WriteAllText(user, """
                rules:
                  - match: hostlist
                    value: "config/lists/tribute.txt"
                    mode: direct
                """);

            var layered = RuleSetLoader.LoadLayered(Path.Combine(config, "rules.yaml"), user);
            NetZapret.Zapret.RuleSetExpander.Expand(layered.RuleSet, root);
            Assert.Equal(RoutingMode.Direct, layered.Evaluate(To("app.tribute.tg")).Mode);
        }
        finally
        {
            File.Delete(user);
        }
    }
}

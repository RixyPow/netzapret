using System.Net;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Zapret;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Вид по сервисам: Discord, YouTube и прочее так, как о них думает человек.
/// </summary>
/// <remarks>
/// Ценность появляется там, где части сервиса расходятся: у Discord голос
/// ломается иначе, чем переписка, и лечится иначе.
/// </remarks>
public sealed class ServiceRoutingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"netzapret-svc-{Guid.NewGuid():N}");

    public ServiceRoutingTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config", "lists"));

        Write("discord-media.txt", "discord.media");
        Write("discord.txt", "discord.com", "discord.gg", "discordapp.com");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private void Write(string name, params string[] lines) =>
        File.WriteAllLines(Path.Combine(_root, "config", "lists", name), lines);

    private static ServiceDefinition Discord => new()
    {
        Name = "Discord",
        Parts =
        [
            new ServicePart { Name = "Голос", List = "config/lists/discord-media.txt" },
            new ServicePart { Name = "Текст", List = "config/lists/discord.txt" },
        ],
    };

    private RuleEngine Load(string yaml)
    {
        var engine = RuleSetLoader.Load(yaml);
        RuleSetExpander.Expand(engine.RuleSet, _root);
        return engine;
    }

    private static ConnectionEvent Connection(string host) => new()
    {
        Timestamp = DateTimeOffset.UnixEpoch,
        Protocol = ProtocolKind.Tcp,
        RemoteAddress = IPAddress.Parse("203.0.113.7"),
        RemotePort = 443,
        Hostname = host,
    };

    [Fact]
    public void AHostListRuleCoversEveryDomainInTheFile()
    {
        var engine = Load("""
            mode: selective
            rules:
              - match: hostlist
                value: "config/lists/discord.txt"
                mode: proxy
            default:
              mode: desync
            """);

        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Connection("discord.com")).Mode);
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Connection("discord.gg")).Mode);
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Connection("discordapp.com")).Mode);
    }

    [Fact]
    public void EntriesInAListAreZonesNotExactNames()
    {
        // В списках Zapret пишут discord.media, подразумевая и поддомены:
        // голосовые серверы называются russia1234.discord.media. Толковать
        // записи буквально значило бы не поймать ровно то, ради чего список нужен.
        var engine = Load("""
            mode: selective
            rules:
              - match: hostlist
                value: "config/lists/discord-media.txt"
                mode: proxy
            default:
              mode: desync
            """);

        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Connection("russia1234.discord.media")).Mode);
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(Connection("discord.media")).Mode);
    }

    [Fact]
    public void PartsOfOneServiceCanGoDifferentWays()
    {
        // Ровно то, ради чего затевалось разделение.
        var engine = Load("""
            mode: selective
            rules:
              - match: hostlist
                value: "config/lists/discord-media.txt"
                mode: proxy
            default:
              mode: desync
            """);

        var parts = ServiceRouting.Describe(Discord, engine, _root, EmptyUserRules());

        Assert.Equal(RoutingMode.Proxy, parts[0].Mode);
        Assert.Equal(RoutingMode.Desync, parts[1].Mode);
    }

    /// <summary>
    /// Узкая часть через VPN не перекрашивает широкую: её путь — по своему имени.
    /// </summary>
    /// <remarks>
    /// 05.11: «Квесты и API» (discord.com) через VPN, и «Сайт и переписка», чьё
    /// первое имя тоже discord.com, показывалась «через VPN» при своём «десинке».
    /// </remarks>
    [Fact]
    public void ANarrowPartDoesNotRepaintItsWidePart()
    {
        Write("discord-api.txt", "discord.com");

        var engine = Load("""
            mode: selective
            rules:
              - match: hostlist
                value: "config/lists/discord-api.txt"
                mode: proxy
              - match: hostlist
                value: "config/lists/discord.txt"
                mode: desync
            default:
              mode: direct
            """);

        var service = new ServiceDefinition
        {
            Name = "Discord",
            Parts =
            [
                new ServicePart { Name = "Сайт и переписка", List = "config/lists/discord.txt" },
                new ServicePart { Name = "Квесты и API", List = "config/lists/discord-api.txt", Within = "config/lists/discord.txt" },
            ],
        };

        var parts = ServiceRouting.Describe(service, engine, _root, EmptyUserRules());

        Assert.Equal(RoutingMode.Desync, parts[0].Mode);
        Assert.Equal("discord.gg", parts[0].Example);
        Assert.Equal(RoutingMode.Proxy, parts[1].Mode);
    }

    [Fact]
    public void AddressRulesDoNotDecideTheModeOfADomain()
    {
        // Регрессия. Показ подставлял выдуманный адрес, а IPAddress.None —
        // это 255.255.255.255, и он попадал в список российских подсетей.
        // Из-за этого все сервисы показывались идущими напрямую, хотя шли
        // через десинк; верным оставался лишь RuTracker, у которого доменное
        // правило проверяется раньше адресных.
        File.WriteAllLines(Path.Combine(_root, "config", "lists", "все-адреса.txt"), ["0.0.0.0/0"]);

        var engine = Load("""
            mode: selective
            rules:
              - match: ipset
                value: "config/lists/все-адреса.txt"
                mode: direct
            default:
              mode: desync
            """);

        var parts = ServiceRouting.Describe(Discord, engine, _root, EmptyUserRules());

        Assert.All(parts, p => Assert.Equal(RoutingMode.Desync, p.Mode));
    }

    [Fact]
    public void AnAddressBasedPartIsAskedAboutByAddress()
    {
        // Так устроен Telegram: доменной секции у него нет вовсе, клиент ходит
        // по адресам мимо DNS. Спросив про домен, мы получали ответ про другой
        // трафик — и приложение показывалось идущим через десинк, хотя шло
        // через VPN.
        File.WriteAllLines(Path.Combine(_root, "config", "lists", "ipset-telegram.txt"), ["91.108.56.0/22"]);
        Write("telegram.txt", "telegram.org");

        var engine = Load("""
            mode: selective
            rules:
              - match: ipset
                value: "config/lists/ipset-telegram.txt"
                mode: proxy
            default:
              mode: desync
            """);

        var telegram = new ServiceDefinition
        {
            Name = "Telegram",
            Parts =
            [
                new ServicePart { Name = "Приложение", List = "config/lists/ipset-telegram.txt", ByAddress = true },
                new ServicePart { Name = "Сайт", List = "config/lists/telegram.txt" },
            ],
        };

        var parts = ServiceRouting.Describe(telegram, engine, _root, EmptyUserRules());

        Assert.Equal(RoutingMode.Proxy, parts[0].Mode);
        Assert.Equal(RoutingMode.Desync, parts[1].Mode);
    }

    [Fact]
    public void AnAddressPartRemembersItsOwnChoice()
    {
        // Правило пишется того же вида, каким часть задана; пометка «ваш выбор»
        // должна узнавать именно его, а не искать доменное.
        File.WriteAllLines(Path.Combine(_root, "config", "lists", "ipset-telegram.txt"), ["91.108.56.0/22"]);

        var users = Path.Combine(_root, "rules.user.yaml");
        var file = UserRulesFile.Load(users);
        file.Set(MatchKind.IpSet, "config/lists/ipset-telegram.txt", RoutingMode.Proxy);
        file.Save();

        var service = new ServiceDefinition
        {
            Name = "Telegram",
            Parts = [new ServicePart { Name = "Приложение", List = "config/lists/ipset-telegram.txt", ByAddress = true }],
        };

        var parts = ServiceRouting.Describe(service, Load("mode: selective"), _root, UserRulesFile.Load(users));

        Assert.True(parts[0].Explicit);
    }

    /// <summary>
    /// Часть, выключенная по умолчанию, показана «выключено», пока человек не выбрал режим.
    /// </summary>
    /// <remarks>
    /// Владелец 06.10 о запасном пути Discord: 3,4 млн адресов, из них ~791 тыс.
    /// Cloudflare и ~664 тыс. Google — «вот это выключи». Прежде показывался режим,
    /// которым движок решает первый адрес списка, хотя части не действовало ничего.
    /// </remarks>
    [Fact]
    public void ADefaultOffPartIsOffUntilChosen()
    {
        File.WriteAllLines(Path.Combine(_root, "config", "lists", "ipset-discord.txt"), ["34.0.48.0/24"]);

        var service = new ServiceDefinition
        {
            Name = "Discord",
            Parts = [new ServicePart { Name = "Запасной путь", List = "config/lists/ipset-discord.txt", ByAddress = true, DefaultOff = true }],
        };

        var off = ServiceRouting.Describe(service, Load("mode: selective"), _root, EmptyUserRules());

        Assert.True(off[0].Off);
        Assert.False(off[0].Explicit);
        Assert.Equal("выключено", off[0].DescribeMode());

        var users = Path.Combine(_root, "rules.user.yaml");
        var file = UserRulesFile.Load(users);
        file.Set(MatchKind.IpSet, "config/lists/ipset-discord.txt", RoutingMode.Proxy);
        file.Save();

        var chosen = ServiceRouting.Describe(service, Load("mode: selective"), _root, UserRulesFile.Load(users));

        Assert.False(chosen[0].Off);
        Assert.True(chosen[0].Explicit);
    }

    /// <summary>
    /// Часть, чей список берёт секция пресета, показана «десинк», пока человек её не выключит.
    /// </summary>
    /// <remarks>
    /// Запасной путь Discord (04.11): окно показывало «выключено», а секция
    /// «discord.com (IP fallback)» работала у всех, и на ней держался голос.
    /// Без winws2 («кроме РФ») — ответ движка, как у любой части.
    /// </remarks>
    [Fact]
    public void APresetDesyncPartShowsDesyncUntilTurnedOff()
    {
        File.WriteAllLines(Path.Combine(_root, "config", "lists", "ipset-discord.txt"), ["34.0.48.0/24"]);

        var service = new ServiceDefinition
        {
            Name = "Discord",
            Parts = [new ServicePart { Name = "Запасной путь", List = "config/lists/ipset-discord.txt", ByAddress = true, PresetDesync = true }],
        };

        var plain = ServiceRouting.Describe(service, Load("mode: selective"), _root, EmptyUserRules());

        Assert.False(plain[0].Off);
        Assert.False(plain[0].Explicit);
        Assert.Equal("десинк", plain[0].DescribeMode());
        Assert.Equal("десинк", plain[0].DescribeDefault());

        var users = Path.Combine(_root, "rules.user.yaml");
        var file = UserRulesFile.Load(users);
        file.SetOff(MatchKind.IpSet, "config/lists/ipset-discord.txt");
        file.Save();

        var off = ServiceRouting.Describe(service, Load("mode: selective"), _root, UserRulesFile.Load(users));

        Assert.True(off[0].Off);
        Assert.Equal("десинк", off[0].DescribeDefault());

        var tunnel = ServiceRouting.Describe(service, Load("mode: proxy"), _root, EmptyUserRules());

        Assert.Equal(RoutingMode.Proxy, tunnel[0].Mode);
    }

    /// <summary>
    /// У частей, выключенных по умолчанию или отданных секции пресета, нет заводского правила.
    /// </summary>
    /// <remarks>
    /// Иначе «Маршруты» показывали бы «выключено», а правило действовало:
    /// заводское гасит только «выключено», выбранное человеком (mode: off).
    /// Списку секции пресета правило движка и не нужно: запасной путь Discord —
    /// 3,4 млн адресов, оно перебило бы голос Discord, YouTube QUIC и X.
    /// </remarks>
    [Fact]
    public void DefaultOffPartsHaveNoFactoryRule()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var rules = Path.Combine(d.FullName, "config", "rules.yaml");

            if (!File.Exists(rules))
                continue;

            var factory = RuleSetLoader.LoadRawRules(rules).Select(r => r.Value.Replace('\\', '/')).ToList();
            var off = ServiceCatalog.All.SelectMany(s => s.Parts).Where(p => p.DefaultOff || p.PresetDesync).ToList();

            Assert.NotEmpty(off);
            Assert.All(off, p => Assert.DoesNotContain(p.List, factory, StringComparer.OrdinalIgnoreCase));
            return;
        }

        Assert.Fail("config/rules.yaml не найден");
    }

    [Fact]
    public void ARuleWrittenByHandIsRecognisedInTheService()
    {
        // Иначе список начнёт врать: человек направил домен вручную,
        // а сервис показывает прежнее.
        var engine = Load("""
            mode: selective
            rules:
              - match: domain
                value: "*.discord.media"
                mode: direct
            default:
              mode: desync
            """);

        var parts = ServiceRouting.Describe(Discord, engine, _root, EmptyUserRules());

        Assert.Equal(RoutingMode.Direct, parts[0].Mode);
    }

    [Fact]
    public void AMissingListIsReportedRatherThanMatchingEverything()
    {
        var service = new ServiceDefinition
        {
            Name = "Нет такого",
            Parts = [new ServicePart { Name = "Всё", List = "config/lists/нет-файла.txt" }],
        };

        var parts = ServiceRouting.Describe(service, Load("mode: selective"), _root, EmptyUserRules());

        Assert.Equal(0, parts[0].DomainCount);
    }

    [Fact]
    public void AnUnloadedListMatchesNothingAtAll()
    {
        // Правило, чей файл не нашёлся, не должно совпасть со всем подряд:
        // это увело бы в туннель весь трафик вместо одного сервиса.
        var engine = RuleSetLoader.Load("""
            mode: selective
            rules:
              - match: hostlist
                value: "config/lists/нет-файла.txt"
                mode: proxy
            default:
              mode: desync
            """);

        Assert.Equal(RoutingMode.Desync, engine.Evaluate(Connection("example.com")).Mode);
    }

    [Fact]
    public void EveryServiceInTheCatalogHasParts()
    {
        Assert.NotEmpty(ServiceCatalog.All);

        Assert.All(ServiceCatalog.All, s =>
        {
            Assert.False(string.IsNullOrWhiteSpace(s.Name));
            Assert.NotEmpty(s.Parts);

            Assert.All(s.Parts, p =>
            {
                Assert.False(string.IsNullOrWhiteSpace(p.Name));

                // Только наши файлы, без исключений. Раньше здесь допускался
                // и путь lists/... — список установки Zapret, — и это выходило
                // боком: без установки правило молча не совпадало ни с чем,
                // а состав задавал не тот, кто отвечает за последствия.
                Assert.StartsWith("config/lists/", p.List, StringComparison.Ordinal);
            });
        });
    }

    [Fact]
    public void ServiceNamesAreUnique()
    {
        // Иначе Find вернёт первый попавшийся, а человек выберет другой.
        var names = ServiceCatalog.All.Select(s => s.Name).ToList();

        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void NoListBelongsToTwoServicesUnlessSaidSo()
    {
        // Один список в двух местах означает, что человек направит его
        // в одном разделе, а другой покажет изменение как своё — и оба
        // будут выглядеть так, будто настройка живёт где-то ещё.
        //
        // Исключение одно и намеренное (02.10): видео Amazon IVS у Twitch
        // и Kick — одно имя, и два разных пути для него рвали оба сервиса.
        // Тогда общая часть обязана сказать об этом сама, в обоих местах.
        var shared = ServiceCatalog.All
            .SelectMany(s => s.Parts)
            .GroupBy(p => p.List, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToList();

        Assert.Equal(["config/lists/kick-video.txt"], shared.Select(g => g.Key));
        Assert.All(shared.SelectMany(g => g), p => Assert.StartsWith("общая с ", p.Note));
    }

    /// <summary>
    /// «По умолчанию» в меню пути — то, чем станет маршрут без своего правила
    /// (владелец 13.10): базовое правило, а не умолчание режима и не нынешний путь.
    /// </summary>
    [Fact]
    public void TheDefaultIsWhatTheRouteBecomesWithoutMyRule()
    {
        var basePath = Path.Combine(_root, "rules.yaml");
        File.WriteAllText(basePath, """
            mode: selective
            rules:
              - match: hostlist
                value: "config/lists/discord.txt"
                mode: desync
            default:
              mode: direct
            """);

        var userPath = Path.Combine(_root, "rules.user.yaml");
        var user = UserRulesFile.Load(userPath);
        user.Set(MatchKind.HostList, "config/lists/discord.txt", RoutingMode.Proxy);
        user.SetOff(MatchKind.HostList, "config/lists/discord-media.txt");
        user.Save();

        var engine = RuleSetLoader.LoadLayered(basePath, userPath);
        RuleSetExpander.Expand(engine.RuleSet, _root);

        var parts = ServiceRouting.Describe(Discord, engine, _root, UserRulesFile.Load(userPath));
        var (voice, text) = (parts[0], parts[1]);

        Assert.True(text.Explicit);
        Assert.Equal(RoutingMode.Proxy, text.Mode);
        Assert.Equal(RoutingMode.Desync, text.DefaultMode);
        Assert.Equal("десинк", text.DescribeDefault());

        // Выключенная своим правилом часть по умолчанию не выключена — идёт умолчанием режима.
        Assert.True(voice.Off);
        Assert.False(voice.DefaultOff);
        Assert.Equal(RoutingMode.Direct, voice.DefaultMode);

        // Без своего правила «по умолчанию» — то же, что сейчас.
        var plain = ServiceRouting.Describe(Discord, engine, _root, EmptyUserRules());
        Assert.All(plain, part => Assert.Equal(part.Mode, part.DefaultMode));
    }

    /// <summary>
    /// «По умолчанию» у «Обновлений» при своём правиле — путь «Сайта и переписки»,
    /// а не «Квестов и API» через VPN (10.11, жалоба владельца).
    /// </summary>
    [Fact]
    public void TheDefaultOfUpdatesIsTheSiteEvenWithQuestsThroughVpn()
    {
        Write("discord-updates.txt", "updates.discord.com");
        Write("discord-api.txt", "discord.com", "hcaptcha.com");

        var basePath = Path.Combine(_root, "rules.yaml");
        File.WriteAllText(basePath, "mode: selective\nrules: []\ndefault:\n  mode: desync\n");

        var userPath = Path.Combine(_root, "rules.user.yaml");
        var user = UserRulesFile.Load(userPath);
        user.Set(MatchKind.HostList, "config/lists/discord.txt", RoutingMode.Desync);
        user.Set(MatchKind.HostList, "config/lists/discord-api.txt", RoutingMode.Proxy);
        user.Set(MatchKind.HostList, "config/lists/discord-updates.txt", RoutingMode.Direct);
        user.Save();

        var engine = RuleSetLoader.LoadLayered(basePath, userPath);
        RuleSetExpander.Expand(engine.RuleSet, _root);

        var service = Core.Services.ServiceCatalog.All.Single(s => s.Name == "Discord");
        var parts = ServiceRouting.Describe(service, engine, _root, UserRulesFile.Load(userPath));
        var updates = parts.Single(p => p.Part.List == "config/lists/discord-updates.txt");

        Assert.True(updates.Explicit);
        Assert.Equal(RoutingMode.Direct, updates.Mode);
        Assert.Equal(RoutingMode.Desync, updates.DefaultMode);
        Assert.Equal(RoutingMode.Proxy, parts.Single(p => p.Part.List == "config/lists/discord-api.txt").Mode);
    }

    [Fact]
    public void IsActiveForGlobalCheck_skips_inactive_default_off_parts_until_enabled()
    {
        var activePart = new ServicePart { Name = "Discord", List = "config/lists/discord.txt" };
        var offPart = new ServicePart { Name = "VRChat", List = "config/lists/vrchat.txt", DefaultOff = true };

        Assert.True(ServiceRouting.IsActiveForGlobalCheck(activePart, null));
        Assert.False(ServiceRouting.IsActiveForGlobalCheck(offPart, null));

        var userPath = Path.Combine(_root, "rules-global-check.user.yaml");
        var user = UserRulesFile.Load(userPath);
        Assert.False(ServiceRouting.IsActiveForGlobalCheck(offPart, user));

        user.SetOff(MatchKind.HostList, offPart.List);
        Assert.False(ServiceRouting.IsActiveForGlobalCheck(offPart, user));

        user.Set(MatchKind.HostList, offPart.List, RoutingMode.Desync);
        Assert.True(ServiceRouting.IsActiveForGlobalCheck(offPart, user));

        user.Set(MatchKind.HostList, offPart.List, RoutingMode.Proxy);
        Assert.True(ServiceRouting.IsActiveForGlobalCheck(offPart, user));

        user.SetOff(MatchKind.HostList, offPart.List);
        Assert.False(ServiceRouting.IsActiveForGlobalCheck(offPart, user));
    }

    private static UserRulesFile EmptyUserRules() =>
        UserRulesFile.Load(Path.Combine(Path.GetTempPath(), $"netzapret-none-{Guid.NewGuid():N}.yaml"));
}

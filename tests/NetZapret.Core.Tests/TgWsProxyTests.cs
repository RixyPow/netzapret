using NetZapret.Core;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Прокси для Telegram Desktop — tg-ws-proxy-rs третьим движком (вкладка «TG Proxy», 07.10).
/// </summary>
public sealed class TgWsProxyTests
{
    [Fact]
    public void SecretIsThirtyTwoHexDigitsAndFresh()
    {
        var one = TgWsProxy.NewSecret();

        Assert.True(TgWsProxy.IsSecret(one));
        Assert.Equal(32, one.Length);
        Assert.NotEqual(one, TgWsProxy.NewSecret());

        Assert.False(TgWsProxy.IsSecret(null));
        Assert.False(TgWsProxy.IsSecret("dd" + one));
        Assert.False(TgWsProxy.IsSecret(new string('z', 32)));
    }

    [Fact]
    public void LinkPointsAtThisMachineInPaddedMode()
    {
        var secret = new string('a', 32);

        Assert.Equal($"tg://proxy?server=127.0.0.1&port=1443&secret=dd{secret}", TgWsProxy.Link(1443, secret));
    }

    [Fact]
    public void ArgumentsKeepTheProxyOnThisMachine()
    {
        var arguments = TgWsProxy.Arguments(1443);

        // Без --host прокси слушает все адреса, если видит локальную сеть;
        // без --link-ip в ссылку попадал адрес нашего TUN (замер 07.10).
        Assert.Equal("127.0.0.1", arguments[arguments.ToList().IndexOf("--host") + 1]);
        Assert.Equal("127.0.0.1", arguments[arguments.ToList().IndexOf("--link-ip") + 1]);
        Assert.Equal("1443", arguments[arguments.ToList().IndexOf("--port") + 1]);

        // Медиа (DC203) без доменов за Cloudflare не грузилось — тот же замер.
        Assert.Contains("--default-domains", arguments);
        Assert.DoesNotContain("--secret", arguments);

        // Медиа через Cloudflare по HTTP/2 (2.7.0) висли, картинки не грузились
        // (05.11) — только WebSocket.
        Assert.Contains("--no-h2", arguments);
    }

    /// <summary>
    /// Доступ из локальной сети (обсуждение №70): слушает все адреса, но ссылка
    /// прокси — по-прежнему с 127.0.0.1; ссылку для телефона собирает окно.
    /// </summary>
    [Fact]
    public void LanSwitchOpensTheProxyToTheNetworkOnlyWhenOn()
    {
        Assert.False(new AppSettings().TelegramProxyLan);

        var lan = TgWsProxy.Arguments(1443, TgWsProxyRoutes.From(new AppSettings { TelegramProxyLan = true }));
        Assert.Equal("0.0.0.0", lan[lan.ToList().IndexOf("--host") + 1]);
        Assert.Equal("127.0.0.1", lan[lan.ToList().IndexOf("--link-ip") + 1]);

        // Автонастройка правит пути, но не доступ.
        var tuned = NetZapret.Proxy.TgProxyTune.Apply(TgWsProxyRoutes.From(new AppSettings { TelegramProxyLan = true }),
            new NetZapret.Proxy.TgProxyTuning(DateTimeOffset.Now, true, 100, [], 1));
        Assert.True(tuned.Lan);

        var secret = TgWsProxy.NewSecret();
        Assert.Equal($"tg://proxy?server=192.168.1.5&port=1443&secret=dd{secret}", TgWsProxy.Link(1443, secret, "192.168.1.5"));
    }

    /// <summary>
    /// Вход SOCKS5 у прокси Telegram (обсуждение №70): выключен по умолчанию,
    /// при включении слушает 127.0.0.1 или 0.0.0.0 вслед за Lan, переживает
    /// автонастройку и ловит пересечение с локальным прокси VPN.
    /// </summary>
    [Fact]
    public void SocksSwitchAddsSocksKeysAndFollowsLanSetting()
    {
        Assert.False(new AppSettings().TelegramProxySocks);
        Assert.DoesNotContain("--socks-enabled", TgWsProxy.Arguments(1443));

        var local = TgWsProxy.Arguments(1443, TgWsProxyRoutes.From(new AppSettings { TelegramProxySocks = true }));
        Assert.Contains("--socks-enabled", local);
        Assert.Equal("127.0.0.1", local[local.ToList().IndexOf("--socks-host") + 1]);
        Assert.Equal("1080", local[local.ToList().IndexOf("--socks-port") + 1]);

        var lan = TgWsProxy.Arguments(1443, TgWsProxyRoutes.From(new AppSettings
        {
            TelegramProxySocks = true,
            TelegramProxyLan = true,
            TelegramProxySocksPort = 1085,
        }));
        Assert.Contains("--socks-enabled", lan);
        Assert.Equal("0.0.0.0", lan[lan.ToList().IndexOf("--socks-host") + 1]);
        Assert.Equal("1085", lan[lan.ToList().IndexOf("--socks-port") + 1]);

        var tuned = NetZapret.Proxy.TgProxyTune.Apply(
            TgWsProxyRoutes.From(new AppSettings { TelegramProxySocks = true, TelegramProxyLan = true, TelegramProxySocksPort = 1085 }),
            new NetZapret.Proxy.TgProxyTuning(DateTimeOffset.Now, true, 100, [], 1));
        Assert.True(tuned.Socks);
        Assert.True(tuned.Lan);
        Assert.Equal(1085, tuned.SocksPort);

        Assert.Equal(TgWsProxy.DefaultSocksPort, TgWsProxy.SocksPort(0, 1443));
        Assert.NotEqual(1443, TgWsProxy.SocksPort(1443, 1443));

        var clash = new AppSettings { LocalProxyOn = true, LocalProxyCard = true, LocalProxyPort = 1080 };
        Assert.NotNull(TgWsProxy.SocksProblem(clash));
        Assert.Null(TgWsProxy.SocksProblem(clash with { LocalProxyOn = false }));
    }

    /// <summary>Все значения ключа: «--dc-ip 2:… --dc-ip 4:…» → [2:…, 4:…].</summary>
    private static List<string> Values(IReadOnlyList<string> arguments, string key) =>
        [.. arguments.Select((a, i) => (a, i)).Where(p => p.a == key).Select(p => arguments[p.i + 1])];

    /// <summary>
    /// --default-domains снимает у прокси прямые адреса по умолчанию; задаём их
    /// явно только выключателем — по умолчанию он выключен (владелец 21.10).
    /// </summary>
    [Fact]
    public void DirectPathToDc2AndDc4IsOffByDefault()
    {
        var arguments = TgWsProxy.Arguments(1443);

        Assert.Empty(Values(arguments, "--dc-ip"));
        Assert.Contains("--default-domains", arguments);
        Assert.DoesNotContain("--cf-connect-timeout", arguments);

        // Так же и из настроек, записанных до этих выключателей.
        Assert.Equal(new TgWsProxyRoutes(), TgWsProxyRoutes.From(new AppSettings()));
    }

    [Fact]
    public void RoutesFromTheTabBecomeKeys()
    {
        var main = TgWsProxy.Arguments(1443, new TgWsProxyRoutes(DirectMain: true));
        Assert.Equal(["2:149.154.167.220", "4:149.154.167.220"], Values(main, "--dc-ip"));
        Assert.Contains("--default-domains", main);

        var all = TgWsProxy.Arguments(1443, new TgWsProxyRoutes(DirectMain: true, DirectOther: true));
        Assert.Equal(
            ["2:149.154.167.220", "4:149.154.167.220", "1:149.154.174.100", "3:149.154.174.100", "5:149.154.170.100"],
            Values(all, "--dc-ip"));

        var quick = TgWsProxy.Arguments(1443, new TgWsProxyRoutes(CfConnectTimeout: 3));
        Assert.Equal(["3"], Values(quick, "--cf-connect-timeout"));

        // Мусор в настройках — ожидание прокси по умолчанию, а не ключ, на котором он упадёт.
        Assert.DoesNotContain("--cf-connect-timeout", TgWsProxy.Arguments(1443, new TgWsProxyRoutes(CfConnectTimeout: 0)));
        Assert.DoesNotContain("--cf-connect-timeout", TgWsProxy.Arguments(1443, new TgWsProxyRoutes(CfConnectTimeout: 600)));
    }

    /// <summary>
    /// Свой воркер Cloudflare (24.10): общие домены упираются в рейтлимит
    /// Cloudflare и отвечают 503 (Flowseal на ntc.party 22.10), свой — нет.
    /// Домен берётся как скопирован из панели: со схемой, чертой, пробелами.
    /// </summary>
    [Fact]
    public void WorkerDomainsBecomeOneKeyAndAreCleaned()
    {
        var routes = new TgWsProxyRoutes(WorkerDomains: " https://Random-1234.user.workers.dev/ , second.workers.dev;second.workers.dev\n");

        Assert.Equal(["random-1234.user.workers.dev", "second.workers.dev"], TgWsProxy.WorkerDomains(routes.WorkerDomains));
        Assert.Equal(["random-1234.user.workers.dev,second.workers.dev"], Values(TgWsProxy.Arguments(1443, routes), "--cf-worker-domain"));

        // Пусто и мусор — без ключа: прокси с пустым доменом не поднимется.
        Assert.DoesNotContain("--cf-worker-domain", TgWsProxy.Arguments(1443, new TgWsProxyRoutes(WorkerDomains: "   ")));
        Assert.DoesNotContain("--cf-worker-domain", TgWsProxy.Arguments(1443, new TgWsProxyRoutes(WorkerDomains: "не домен, /// , localhost")));
        Assert.Empty(TgWsProxy.WorkerDomains(null));
    }

    [Fact]
    public void RouteSettingsSurviveTheSettingsFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"netzapret-tgroutes-{Guid.NewGuid():N}.json");

        try
        {
            File.WriteAllText(path, """{ "TelegramProxy": true }""");
            var old = AppSettings.Load(path);
            Assert.False(old.TelegramProxyDirect);
            Assert.False(old.TelegramProxyDirectOther);
            Assert.Equal(TgWsProxy.DefaultCfConnectTimeout, old.TelegramProxyCfTimeout);

            (old with { TelegramProxyDirect = true, TelegramProxyDirectOther = true, TelegramProxyCfTimeout = 3, TelegramProxyWorkerDomains = "w.workers.dev" }).Save(path);
            var read = AppSettings.Load(path);

            Assert.Equal(new TgWsProxyRoutes(true, true, 3, "w.workers.dev"), TgWsProxyRoutes.From(read));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ServiceRefusesWithoutExecutableOrSecret()
    {
        var missing = new TgWsProxyService(@"C:\нет\tg-ws-proxy.exe", 1443, TgWsProxy.NewSecret(), ".");
        Assert.Contains("не найден", missing.ValidatePrerequisites());

        var here = typeof(TgWsProxyTests).Assembly.Location;
        var noSecret = new TgWsProxyService(here, 1443, "", ".");
        Assert.Contains("секрета", noSecret.ValidatePrerequisites());

        Assert.Null(new TgWsProxyService(here, 1443, TgWsProxy.NewSecret(), ".").ValidatePrerequisites());
    }

    [Fact]
    public void ReportHidesTheSecret()
    {
        var secret = TgWsProxy.NewSecret();
        var log = $"INFO server:   Secret:        {secret}\nINFO server:     tg://proxy?server=127.0.0.1&port=1443&secret=dd{secret}";

        var redacted = SupportReport.Redact(log, []);

        Assert.DoesNotContain(secret, redacted);
        // Строку «Secret: …» закрывает и общее правило полей-ключей (KeyField).
        Assert.DoesNotContain("Secret:        " + secret[..4], redacted);
        Assert.Contains("tg://proxy?server=127.0.0.1&port=1443&secret=", redacted);
    }

    [Fact]
    public void DoctorNamesWhatIsMissing()
    {
        var settings = new AppSettings { TelegramProxy = true, TelegramProxySecret = TgWsProxy.NewSecret() };

        var noFile = Assert.Single(Doctor.TelegramProxy(settings, executable: @"C:\нет\tg-ws-proxy.exe"));
        Assert.Equal(DoctorLevel.Bad, noFile.Level);

        var here = typeof(TgWsProxyTests).Assembly.Location;

        var noSecret = Assert.Single(Doctor.TelegramProxy(settings with { TelegramProxySecret = null }, executable: here));
        Assert.Equal(DoctorLevel.Bad, noSecret.Level);

        // Движки стоят — прокси поднимется с ними, жаловаться не на что.
        var stopped = new SupervisorState { SupervisorProcessId = -1, StartedAt = DateTimeOffset.Now, Services = [] };
        Assert.Equal(DoctorLevel.Ok, Assert.Single(Doctor.TelegramProxy(settings, executable: here, state: stopped)).Level);
    }

    /// <summary>
    /// «Всегда» (с 0.15.2): прокси держит окно, своим файлом состояния, и надзор
    /// движков его не знает. До 20.10 «Диагностика» при живом прокси звала
    /// перезапускать движки.
    /// </summary>
    [Fact]
    public void DoctorSeesTheProxyTheWindowHolds()
    {
        var settings = new AppSettings { TelegramProxy = true, TelegramProxyAlways = true, TelegramProxySecret = TgWsProxy.NewSecret() };
        var here = typeof(TgWsProxyTests).Assembly.Location;
        var proxy = new ServiceState { Name = TgWsProxyService.ServiceName, Health = ServiceHealth.Healthy };

        // Движки работают без прокси (так и задумано), прокси у окна — живой и здоровый.
        var engines = new SupervisorState { SupervisorProcessId = Environment.ProcessId, StartedAt = DateTimeOffset.Now, Services = [] };
        var window = new SupervisorState { SupervisorProcessId = Environment.ProcessId, StartedAt = DateTimeOffset.Now, Services = [proxy] };

        var held = Assert.Single(Doctor.TelegramProxy(settings, executable: here, state: engines, kept: window));
        Assert.Equal(DoctorLevel.Ok, held.Level);
        Assert.Contains("Работает", held.Text);

        // Окно закрыто — прокси поднимется вместе с ним, а не с движками.
        var gone = window with { SupervisorProcessId = -1 };
        var later = Assert.Single(Doctor.TelegramProxy(settings, executable: here, state: engines, kept: gone));
        Assert.Equal(DoctorLevel.Ok, later.Level);
        Assert.Contains("окном", later.Text);

        // Надзор, поднятый до включения «всегда», держит свой — тоже в счёт.
        var byEngines = engines with { Services = [proxy] };
        Assert.Equal(DoctorLevel.Ok, Assert.Single(Doctor.TelegramProxy(settings, executable: here, state: byEngines, kept: gone)).Level);

        // Без «всегда» прежняя проверка: движки без прокси — оговорка.
        var withEngines = settings with { TelegramProxyAlways = false };
        Assert.Equal(DoctorLevel.Warn, Assert.Single(Doctor.TelegramProxy(withEngines, executable: here, state: engines, kept: window)).Level);

        // Упавший прокси указывает путь к журналу без табуляции (\t вместо \tg-ws-proxy.log).
        var dead = new ServiceState { Name = TgWsProxyService.ServiceName, Health = ServiceHealth.Dead };
        var deadCheck = Assert.Single(Doctor.TelegramProxy(withEngines, executable: here, state: engines with { Services = [dead] }, kept: gone));
        Assert.Contains(@"runtime\tg-ws-proxy.log", deadCheck.Text);
    }

    /// <summary>
    /// Секрет — при первом включении и навсегда: Telegram помнит прокси с ним.
    /// Так включают и вкладка «TG Proxy», и мастер (07.10).
    /// </summary>
    [Fact]
    public void TheSecretIsMadeOnceAndKept()
    {
        var on = TgWsProxy.Switch(new AppSettings(), on: true);

        Assert.True(on.TelegramProxy);
        Assert.True(TgWsProxy.IsSecret(on.TelegramProxySecret));

        var off = TgWsProxy.Switch(on, on: false);
        var again = TgWsProxy.Switch(off, on: true);

        Assert.False(off.TelegramProxy);
        Assert.Equal(on.TelegramProxySecret, off.TelegramProxySecret);
        Assert.Equal(on.TelegramProxySecret, again.TelegramProxySecret);

        // Выключенный ни разу не включённый секрета не заводит.
        Assert.Null(TgWsProxy.Switch(new AppSettings(), on: false).TelegramProxySecret);
    }

    [Fact]
    public void CfTlsModesMapToExpectedProxyFlagsAndSurviveSettings()
    {
        var defaultArgs = TgWsProxy.Arguments(1443);
        Assert.DoesNotContain("--cf-disable-tls", defaultArgs);
        Assert.DoesNotContain("--cf-http-fallback", defaultArgs);

        var fallbackArgs = TgWsProxy.Arguments(1443, new TgWsProxyRoutes(CfTls: TgCfTlsMode.HttpFallback));
        Assert.Contains("--cf-http-fallback", fallbackArgs);
        Assert.DoesNotContain("--cf-disable-tls", fallbackArgs);

        var noTlsArgs = TgWsProxy.Arguments(1443, new TgWsProxyRoutes(CfTls: TgCfTlsMode.NoTls));
        Assert.Contains("--cf-disable-tls", noTlsArgs);
        Assert.DoesNotContain("--cf-http-fallback", noTlsArgs);

        var tuned = NetZapret.Proxy.TgProxyTune.Apply(
            TgWsProxyRoutes.From(new AppSettings { TelegramProxyCfTls = TgCfTlsMode.NoTls }),
            new NetZapret.Proxy.TgProxyTuning(DateTimeOffset.Now, false, null, [new("d1.co.uk", 85, "104.21.10.1", PlainHttp: true)], 10, TgCfTlsMode.NoTls));
        Assert.Equal(TgCfTlsMode.NoTls, tuned.CfTls);

        var path = Path.Combine(Path.GetTempPath(), $"netzapret-tgcftls-{Guid.NewGuid():N}.json");
        try
        {
            var saved = new AppSettings { TelegramProxy = true, TelegramProxyCfTls = TgCfTlsMode.NoTls };
            saved.Save(path);
            var loaded = AppSettings.Load(path);
            Assert.Equal(TgCfTlsMode.NoTls, loaded.TelegramProxyCfTls);
            Assert.Equal(TgCfTlsMode.NoTls, TgWsProxyRoutes.From(loaded).CfTls);

            var baseline = new NetZapret.Core.PendingChanges.ConfigSnapshot
            {
                Settings = new AppSettings { TelegramProxy = true, TelegramProxyCfTls = TgCfTlsMode.Tls },
            };
            var pending = new NetZapret.Core.PendingChanges.ConfigSnapshot { Settings = loaded };
            var diff = NetZapret.Core.PendingChanges.PendingChangesDiff.Compute(baseline, pending);
            Assert.Contains(diff, c => c.Key == "tgproxy.cf_tls" && c.NewValue.Contains("порт 80", StringComparison.Ordinal));

            var reverted = NetZapret.Core.PendingChanges.PendingChangesDiff.RevertOne(baseline, pending, "tgproxy.cf_tls");
            Assert.Equal(TgCfTlsMode.Tls, reverted.Settings.TelegramProxyCfTls);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }

        var report = TgProxyReport.Build(
            new AppSettings { TelegramProxy = true, TelegramProxyCfTls = TgCfTlsMode.NoTls },
            mainState: null,
            standaloneState: null,
            logText: null,
            tunePath: null,
            machine: false);
        Assert.Contains("TLS для CF: без TLS (порт 80)", report);
    }
}

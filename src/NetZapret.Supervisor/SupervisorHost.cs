using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Platform;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>
/// Супервизор внутри самого окна.
/// </summary>
/// <remarks>
/// <para>
/// Окно поднимает движки, перезапуская само себя с ключом
/// <see cref="Switch"/>, а не отдельной консольной программой. Отдельный
/// процесс всё равно нужен — супервизор обязан пережить закрытие окна, —
/// меняется лишь то, чей это процесс. Взамен в дистрибутиве остаётся один
/// исполняемый файл: два файла рядом, из которых правильный для двойного
/// щелчка менее очевиден, — выбор, который никто не должен делать.
/// </para>
/// <para>
/// Консольная копия этой логики ушла вместе с консолью 23.09; эта —
/// единственная.
/// </para>
/// </remarks>
public static class SupervisorHost
{
    /// <summary>Ключ, по которому окно узнаёт себя в роли супервизора.</summary>
    public const string Switch = "--supervisor";

    /// <summary>
    /// Ключ остановки без окна.
    /// </summary>
    /// <remarks>
    /// Нужен скрипту удаления: тот обязан погасить движки перед тем, как
    /// стирать папку, а открывать ради этого окно и просить человека нажать
    /// кнопку — не то, чего ждут от удаления.
    /// </remarks>
    public const string StopSwitch = "--stop";

    /// <summary>
    /// Разобранная командная строка супервизора.
    /// </summary>
    /// <remarks>
    /// Видна тестам, а не наружу. Между <see cref="BuildArguments"/>
    /// и <see cref="Parse"/> лежит шов, где строку расщепляет система,
    /// и проверять надо ровно то, что этот шов переживает.
    /// </remarks>
    /// <summary>Ключ: движок туннеля поднимается только ради DNS (<see cref="DnsEngine"/>).</summary>
    public const string DnsOnlySwitch = "--dns-only";

    /// <summary>Ключ: запустить десинк в режиме нативного C-оркестратора <c>winws2</c>.</summary>
    public const string OrchestraSwitch = "--orchestra";

    internal sealed record Options
    {
        public bool NoProxy { get; init; }

        /// <summary>Движок без выхода, только ради DNS — см. <see cref="DnsOnlySwitch"/>.</summary>
        public bool DnsOnly { get; init; }

        public string ProxyConfig { get; init; } = AppPaths.RuntimePath("singbox.json");

        public string? Preset { get; init; }

        /// <summary>Поднять десинк в режиме нативного C-оркестратора (только Windows).</summary>
        public bool Orchestra { get; init; }

        public bool VerifyTraffic { get; init; }

        /// <summary>DNS «авто» — путь резолвера ставит надзор (SingBoxService).</summary>
        public bool DnsViaAuto { get; init; }

        /// <summary>Поднять прокси Telegram (<see cref="TgWsProxyService"/>).</summary>
        public bool TelegramProxy { get; init; }

        /// <summary>Поднять dnscrypt-proxy в этом режиме (<see cref="DnsCryptService"/>).</summary>
        public DnsCryptMode? DnsCrypt { get; init; }

        /// <summary>Не загружать моды и их контент в супервизоре (<c>--no-mods</c>).</summary>
        public bool NoMods { get; init; }

        public string? LogPath { get; init; }

        /// <summary>Замороженный снимок настроек на момент запуска/перезапуска (<c>--settings</c>).</summary>
        public string? SettingsPath { get; init; }
    }

    /// <summary>Ключ: путь к снимку настроек, с которым должен стартовать супервизор.</summary>
    public const string SettingsSwitch = "--settings";

    /// <summary>Ключ: поднять dnscrypt-proxy (режим — следующим словом, <see cref="NetZapret.Core.DnsCrypt.Key"/>).</summary>
    public const string DnsCryptSwitch = "--dnscrypt";

    /// <summary>Ключ: поднять прокси Telegram. Порт и секрет надзор берёт из настроек.</summary>
    /// <remarks>
    /// Секрет в командную строку надзора не идёт: её пишут журналы и показывает
    /// диспетчер задач. Надзор читает его из config\netzapret.json сам —
    /// рабочая папка у него корень установки.
    /// </remarks>
    public const string TelegramProxySwitch = "--telegram-proxy";

    /// <summary>
    /// Собирает командную строку для себя же.
    /// </summary>
    /// <remarks>
    /// Имена ключей те же, что у консоли, намеренно: журнал супервизора
    /// читают рядом с консольным, и расхождение в словах стоило бы лишнего
    /// вопроса при первом же разборе.
    /// </remarks>
    /// <param name="dnsEngine">
    /// Поднять движок только ради DNS (<see cref="AppSettings.NeedsDnsEngine"/>);
    /// <c>null</c> — по настройке. Окно передаёт, собрался ли его конфиг:
    /// не собрался — движок не поднимается.
    /// </param>
    public static string BuildArguments(AppSettings settings, bool? dnsEngine = null, string? settingsPath = null)
    {
        var arguments = Switch;

        if (!string.IsNullOrWhiteSpace(settingsPath))
            arguments += $" {SettingsSwitch} \"{Path.GetFullPath(settingsPath)}\"";

        if (settings.LogsEnabled)
            arguments += $" --log \"{Path.GetFullPath(AppPaths.RuntimePath("supervisor.log"))}\"";

        if (settings.NeedsProxy)
            arguments += $" --proxy-config \"{Path.GetFullPath(settings.ProxyConfigPath)}\"";
        else if (dnsEngine ?? settings.NeedsDnsEngine)
            arguments += $" --proxy-config \"{Path.GetFullPath(settings.ProxyConfigPath)}\" {DnsOnlySwitch}";
        else
            arguments += " --no-proxy";

        if (settings.NeedsDesync)
        {
            if (settings.OrchestraActive)
                arguments += " " + OrchestraSwitch;
            else
                arguments += $" --preset \"{settings.PresetName}\"";
        }

        if (settings.NeedsProxy && settings.Mode != NetZapret.Core.Rules.OperatingMode.ProxyStrict
            && !settings.UseRouterDns && settings.DnsCryptActive is null
            && settings.ModDnsActive is not { IsLoopback: true } && settings.EffectiveDnsMode == DnsMode.Split)
            arguments += " --dns-via-auto";

        // Резолвер движка — dnscrypt-proxy на петле: без движка он не нужен никому.
        if (settings.DnsCryptActive is { } crypt && (settings.NeedsProxy || (dnsEngine ?? settings.NeedsDnsEngine)))
            arguments += $" {DnsCryptSwitch} {DnsCrypt.Key(crypt)}";

        if (settings.VerifyTraffic)
            arguments += " --verify-traffic";

        // Прокси, который держит само окно (TelegramProxyAlways), надзор
        // не поднимает: два прокси дрались бы за один порт.
        if (settings.TelegramProxyWithEngines)
            arguments += " " + TelegramProxySwitch;

        if (EngineModBridge.Current.SafeMode)
            arguments += " " + EngineModBridge.NoModsSwitch;

        return arguments;
    }

    /// <summary>
    /// Ставит kill switch, если он включён и режим «Туннель»; иначе <c>null</c>.
    /// </summary>
    /// <remarks>
    /// Не поставился — движки всё равно поднимаются, а отказ пишется в журнал:
    /// запереть человеку сеть из-за сбоя WFP хуже, чем работать без защиты,
    /// которую он к тому же увидит в журнале.
    /// </remarks>
    private static List<string> WfpAllowedApps(string singBox, IReadOnlyList<string>? extraAllowedApps = null)
    {
        var apps = new List<string> { singBox };

        // Сам NetZapret ходит мимо туннеля за подпиской, обновлением и прямыми
        // проверками DNS — без этого при мёртвом выходе не прочесть даже подписку.
        if (Environment.ProcessPath is { } self)
            apps.Add(self);

        // dnscrypt-proxy на старте спрашивает бутстрап-резолверы на порт 53.
        if (NetZapret.Core.DnsCrypt.Executable() is var crypt && File.Exists(crypt))
            apps.Add(crypt);

        // Консольная утилита рядом с окном (nz dns, nz doctor).
        var nzName = OperatingSystem.IsWindows() ? "nz.exe" : "nz";
        if (Path.Combine(AppPaths.ProgramDirectory, nzName) is var nz && File.Exists(nz))
            apps.Add(nz);

        if (extraAllowedApps is not null)
        {
            foreach (var extra in extraAllowedApps)
            {
                if (!string.IsNullOrWhiteSpace(extra)
                    && !extra.StartsWith(@"\\", StringComparison.Ordinal)
                    && !extra.StartsWith("//", StringComparison.Ordinal)
                    && File.Exists(extra)
                    && !NetZapret.Core.Mods.ModDiscovery.IsReparsePoint(extra)
                    && !apps.Contains(extra, StringComparer.OrdinalIgnoreCase))
                {
                    apps.Add(extra);
                }
            }
        }

        return apps;
    }

    private static (System.Net.IPAddress V4, System.Net.IPAddress? V6) TunAddresses(AppSettings settings, string? configPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            var actual = TunnelEndpoints.TunAddresses(configPath);
            var actualV4 = actual.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
            if (actualV4 is not null)
            {
                var actualV6 = actual.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6);
                return (actualV4, actualV6);
            }
        }

        var tun = new SingBoxOptions();
        var v4 = System.Net.IPAddress.Parse(tun.TunAddress.Split('/')[0]);
        var v6 = NetZapret.Core.Diagnostics.WindowsIpv6.Effective(settings.TunnelIpv6)
            ? System.Net.IPAddress.Parse(tun.TunAddressV6.Split('/')[0])
            : null;
        return (v4, v6);
    }

    private static IDisposable? EngageKillSwitch(Options options, AppSettings settings, IReadOnlyList<string>? extraAllowedApps = null)
    {
        if (!settings.KillSwitchActive)
            return null;

        // Туннеля нет — защищать нечем: без выхода VPN при kill switch
        // не было бы сети вовсе.
        if (options.NoProxy || options.DnsOnly)
        {
            Console.WriteLine("Kill switch: туннель не поднимается (нет выхода VPN) — фильтры не ставлю.");
            return null;
        }

        if (SingBoxExecutable.Find() is not { } singBox)
            return null;

        var allowed = WfpAllowedApps(singBox, extraAllowedApps);
        var (v4, v6) = TunAddresses(settings, options.ProxyConfig);

        if (PlatformServices.Firewall is { IsSupported: true } platformFirewall)
        {
            try
            {
                var engaged = platformFirewall.EngageKillSwitch(allowed, v4, v6);
                if (engaged is not null)
                    Console.WriteLine("Kill switch: трафик мимо туннеля заблокирован платформенным фаерволом, снимется с остановкой движков.");
                return engaged;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Kill switch не включился ({ex.GetBaseException().Message}) — движки поднимаются без него.");
                return null;
            }
        }

        // Штатный kill switch на Windows работает через Windows Filtering Platform (WFP).
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("Kill switch: платформенный фаервол не зарегистрирован — движки поднимаются без него.");
            return null;
        }

        try
        {
            var engaged = KillSwitch.Engage(KillSwitch.Plan(allowed, v4, v6));
            Console.WriteLine($"Kill switch: трафик мимо туннеля заблокирован ({engaged.RuleCount} правил WFP), снимется с остановкой движков.");
            return engaged;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Kill switch не включился ({ex.GetBaseException().Message}) — движки поднимаются без него.");
            return null;
        }
    }

    /// <summary>
    /// Управляет фильтрами на порт 53 мимо TUN (<see cref="AppSettings.DnsLeakGuard"/>):
    /// держит их, пока поднимается или работает sing-box, и снимает, если он упал,
    /// чтобы в «Гибриде» и «Десинке» оставшийся десинк не потерял разрешение имён.
    /// </summary>
    private sealed class DnsGuardKeeper : IDisposable
    {
        private readonly object _sync = new();
        private readonly Func<(IDisposable? Handle, string? Detail)> _engage;
        private IDisposable? _active;
        private bool _desired;
        private bool _reconciling;
        private Task? _worker;
        private bool _disposed;
        private string _lastService = "sing-box";

        private DnsGuardKeeper(Func<(IDisposable? Handle, string? Detail)> engage) => _engage = engage;

        public static DnsGuardKeeper? TryStart(Options options, AppSettings settings, IReadOnlyList<string>? extraAllowedApps = null)
        {
            if (options.NoProxy)
            {
                if (settings.DnsLeakGuard)
                    Console.WriteLine("Защита DNS: в режиме «Десинк» без DNS-движка не включается (порт 53 остаётся у Windows).");
                return null;
            }

            if (!settings.DnsLeakGuard || settings.KillSwitchActive)
                return null;

            if (SingBoxExecutable.Find() is not { } singBox)
                return null;

            var allowed = WfpAllowedApps(singBox, extraAllowedApps);
            var (v4, v6) = TunAddresses(settings, options.ProxyConfig);

            if (PlatformServices.Firewall is { IsSupported: true } platformFirewall)
            {
                var customKeeper = new DnsGuardKeeper(() =>
                    (platformFirewall.EngageDnsGuard(allowed, v4, v6), "платформенный фаервол"));
                customKeeper.EngageInitial();
                return customKeeper;
            }

            // Штатная защита от утечки DNS на Windows использует фильтры WFP.
            if (!OperatingSystem.IsWindows())
            {
                Console.WriteLine("Защита DNS: платформенный фаервол не зарегистрирован — движки работают без неё.");
                return null;
            }

            var rules = KillSwitch.PlanDns(allowed, v4, v6);
            var keeper = new DnsGuardKeeper(() =>
            {
                var ks = KillSwitch.EngageDns(rules);
                return (ks, $"{ks.RuleCount} правил WFP");
            });
            keeper.EngageInitial();
            return keeper;
        }

        public void OnHealthChanged(SupervisedService service, ServiceHealth health)
        {
            if (service.Name != "sing-box" && service.Name != DnsEngine.ServiceName)
                return;

            bool want;
            if (health is ServiceHealth.Dead or ServiceHealth.Faulted or ServiceHealth.Stopped)
                want = false;
            else if (health is ServiceHealth.Healthy or ServiceHealth.Degraded)
                want = true;
            else
                return;

            lock (_sync)
            {
                if (_disposed || _desired == want)
                    return;

                _desired = want;
                _lastService = service.Name;

                if (!_reconciling)
                {
                    _reconciling = true;
                    // Блокирующие вызовы фаервола выполняются в фоне вне колбэка ProcessSupervisor.SetHealth
                    // и вне блокировки _sync; задачу сохраняем под _sync, чтобы Dispose() дождался её завершения.
                    _worker = Task.Run(ReconcileLoop);
                }
            }
        }

        private void EngageInitial()
        {
            IDisposable? engaged;
            try
            {
                var (handle, detail) = _engage();
                engaged = handle;
                if (engaged is null)
                    return;
                Console.WriteLine($"Защита DNS: порт 53 мимо туннеля заблокирован ({detail}), снимется с остановкой движков.");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Защита DNS не включилась ({ex.GetBaseException().Message}) — движки работают без неё.");
                return;
            }

            bool discard = false;
            lock (_sync)
            {
                if (_disposed)
                    discard = true;
                else
                {
                    _active = engaged;
                    _desired = true;
                }
            }

            if (discard)
                engaged.Dispose();
        }

        private void ReconcileLoop()
        {
            while (true)
            {
                bool want;
                IDisposable? toDispose = null;
                string serviceName;

                lock (_sync)
                {
                    if (_disposed || _desired == (_active is not null))
                    {
                        _reconciling = false;
                        _worker = null;
                        return;
                    }

                    want = _desired;
                    serviceName = _lastService;

                    if (!want)
                    {
                        toDispose = _active;
                        _active = null;
                    }
                }

                if (!want)
                {
                    try
                    {
                        toDispose?.Dispose();
                        Console.WriteLine($"Защита DNS: {serviceName} не работает — блок порта 53 снят, чтобы не запирать сеть.");
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Защита DNS: ошибка снятия фильтров ({ex.GetBaseException().Message}).");
                    }

                    continue;
                }

                IDisposable? engaged = null;
                try
                {
                    engaged = _engage().Handle;
                    if (engaged is not null)
                        Console.WriteLine("Защита DNS: движок снова работает — блок порта 53 возвращён.");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Защита DNS не включилась ({ex.GetBaseException().Message}) — движки работают без неё.");
                    // Не уходим в бесконечный цикл попыток при отказе фаервола до следующего события здоровья.
                    lock (_sync)
                    {
                        if (_desired)
                            _desired = false;
                        _reconciling = false;
                        _worker = null;
                    }
                    return;
                }

                bool discard = false;
                lock (_sync)
                {
                    if (_disposed || !_desired)
                        discard = true;
                    else
                        _active = engaged;
                }

                if (discard)
                    engaged?.Dispose();
            }
        }

        public void Dispose()
        {
            IDisposable? toDispose;
            Task? worker;
            lock (_sync)
            {
                _disposed = true;
                _desired = false;
                toDispose = _active;
                _active = null;
                worker = _worker;
            }

            toDispose?.Dispose();

            // Дожидаемся уже запущенного фонового шага WFP RPC, чтобы он не писал
            // в закрытый SharedLogWriter и не оставил незавершённый вызов WFP после остановки.
            if (worker is not null)
            {
                try
                {
                    worker.Wait(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                }
            }
        }
    }

    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var options = Parse(args);

        // Весь вывод уходит в файл: у окна консоли нет, и писать ему некуда.
        // Окно «Журнал» (из «Диагностики») показывает этот файл отдельным пунктом.
        SharedLogWriter? log = null;

        if (!string.IsNullOrWhiteSpace(options.LogPath))
        {
            log = SharedLogWriter.TryOpen(options.LogPath);

            if (log is not null)
            {
                Console.SetOut(log);
                Console.SetError(log);
            }
        }

        try
        {
            var statePath = SupervisorState.DefaultPath;
            var existing = SupervisorState.Load(statePath);
            bool tookOver = false;

            // Живой супервизор — не повод отказаться, а повод его сменить.
            //
            // Прежде здесь стоял отказ с кодом 2. У консоли это читалось:
            // человек видел строку и понимал, что делать. У окна консоли нет,
            // сообщение уходило в журнал, и снаружи выглядело так, будто
            // «Запустить» не работает вовсе — та самая жалоба про кнопку.
            //
            // Снимаем именно СУПЕРВИЗОР, а не его движки. Он погасит их сам,
            // своим же порядком: движки включены в объект задания и уходят
            // вместе с ним. Убивать чужие движки напрямую мы однажды уже
            // пробовали, и это гасило исправный sing-box — см. ниже.
            if (existing is not null && SupervisorLock.IsOurs(existing.SupervisorProcessId))
            {
                Console.WriteLine(
                    $"Перенимаю у супервизора PID {existing.SupervisorProcessId}: "
                    + "двум сразу нельзя, они дерутся за TUN и WinDivert.");

                // При перехвате следом сразу запускается наш winws2 — драйвер WinDivert
                // не выгружаем (unloadDriver: false), чтобы под Riot Vanguard не словить код 2.
                await StopAsync(CancellationToken.None, unloadDriver: false);
                tookOver = true;

                // Ждём, пока он вправду уйдёт: стартовать поверх умирающего
                // значит получить обоих сразу, чего мы и избегаем.
                for (int i = 0; i < 20 && SupervisorState.Load(statePath) is { } left && SupervisorLock.IsOurs(left.SupervisorProcessId); i++)
                    await Task.Delay(250, CancellationToken.None);

                existing = SupervisorState.Load(statePath);
            }

            // Замок — на всю жизнь супервизора (SupervisorLock). Файл состояния
            // появляется, лишь когда движки подняты, и супервизор, стартовавший
            // секундой раньше, по нему не виден; замок он берёт первым делом.
            using var held = await TakeLockAsync(tookOver);

            if (held is null)
            {
                Console.Error.WriteLine("Прежний супервизор не уступил замок за 15 с — второй не запускаю.");
                return 2;
            }

            // Состояние от убитого процесса чистим строго ПОСЛЕ захвата замка:
            // иначе отклонённый второй супервизор стёр бы state живого владельца.
            if (existing is not null || File.Exists(statePath))
                SupervisorState.Clear(statePath);

            NetZapret.Core.Mods.ModContent.Disabled = options.NoMods;
            var modHost = EngineModBridge.Current.CreateSupervisorSession();
            modHost.Load(options.NoMods);

            // Читаем настройки один раз из замороженного снимка (или штатного файла),
            // чтобы правки пользователя во время перезапуска не создали «половинный» конфиг.
            var startupSettings = AppSettings.Load(
                !string.IsNullOrWhiteSpace(options.SettingsPath) && File.Exists(options.SettingsPath)
                    ? options.SettingsPath
                    : AppSettings.DefaultPath);
            TryCleanupStagedLaunchSettings(options.SettingsPath);

            var services = new List<SupervisedService>();

            // Внешние службы от включённых модов (ISupervisorMod + mods-services.json) собираем до AddWinws:
            // 1) транспортные службы с AllowThroughKillSwitch (например molt.exe) нужно исключить из десинка
            //    winws2 через --applist=nz_app_direct, иначе их внешний трафик попадает под секции пресета
            //    (singbox.json знает только их локальный 127.0.0.1-порт, а не внешние адреса серверов — 20.12.2026);
            // 2) до sing-box поднимаются только службы с явным StartBeforeEngines = true либо
            //    локальные DNS-апстримы из dns.servers конфига singbox.json.
            // Транспортные прокси из outbounds с StartBeforeEngines = false (например mod:molt:client)
            // НЕ выносятся до sing-box: DnsGuard/KillSwitch блокируют системный Dnscache до подъёма
            // netzapret0, и клиент с доменным адресом сервера уходит в 20-секундный [NZ-START-TIMEOUT]
            // (подтверждено вживую 03.12 и повторно 20.12 на build\NetZapret.exe).
            var modServices = modHost.CreateServices(options.NoMods);
            var modWfpApps = modServices
                .Where(s => s is IEngineBackgroundService { AllowThroughKillSwitch: true } && s.ValidatePrerequisites() is null)
                .Select(s => ((IEngineBackgroundService)s).ExecutableFullPath)
                .ToList();
            var modDirectApps = modWfpApps
                .Select(Path.GetFileName)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            Orchestra.OrchestraRuntimeCoordinator? orchestraCoordinator = null;
            if (options.Orchestra && OperatingSystem.IsWindows())
            {
                var zapretPaths = ZapretPaths.Discover();
                orchestraCoordinator = new Orchestra.OrchestraRuntimeCoordinator(
                    pipeName: OrchestraDefaults.PipeName(Environment.ProcessId),
                    zapretRoot: zapretPaths?.Root,
                    enableRedirects: startupSettings.OrchestraRedirectClosedIps);
                orchestraCoordinator.Start();
            }

            try
            {
                // Десинк — первым: надзор поднимает службы по порядку и ждёт
                // готовности каждой, а готов winws2, когда начал перехват
                // (WinwsService.Ready). Всё, что туннель откроет следом, — уже
                // под десинком. Прежде sing-box шёл первым, и первое соединение
                // WARP уходило мимо десинка и замерзало (01.10).
                AddWinws(options, services, modHost, startupSettings, modDirectApps, orchestraCoordinator?.PipePath);

            var singBoxDnsLoopbackPorts = !options.NoProxy && modServices.Count > 0
                ? ReadSingBoxLoopbackPorts(options.ProxyConfig)
                : [];

            if (modServices.Count > 0)
            {
                var summary = string.Join(", ", modServices.Select(s =>
                    s is IEngineBackgroundService modSvc && ShouldStartBeforeSingBox(modSvc, singBoxDnsLoopbackPorts)
                        ? $"{s.Name} (до sing-box)"
                        : s.Name));
                Console.WriteLine($"Службы модов: {summary}.");
            }

            // dnscrypt-proxy — до sing-box: его резолвер на первом же запросе
            // спросит 127.0.0.1, и до готовности прокси имена не разрешались бы.
            if (options.DnsCrypt is { } crypt)
                AddDnsCrypt(services, crypt);

            foreach (var svc in modServices)
            {
                if (svc is IEngineBackgroundService modSvc && ShouldStartBeforeSingBox(modSvc, singBoxDnsLoopbackPorts))
                    services.Add(svc);
            }

            if (!options.NoProxy && !TryAddSingBox(options, services, startupSettings))
                return 2;

            // Прокси Telegram — последним: его соединения к Telegram и доменам
            // за Cloudflare идут по правилам, и десинку с туннелем лучше
            // уже стоять. Не поднялся — это не повод не поднимать остальное.
            if (options.TelegramProxy)
                AddTelegramProxy(services, startupSettings);

            foreach (var svc in modServices)
            {
                if (svc is not IEngineBackgroundService modSvc || !ShouldStartBeforeSingBox(modSvc, singBoxDnsLoopbackPorts))
                    services.Add(svc);
            }

            if (services.Count == 0)
            {
                Console.Error.WriteLine("Нечего запускать.");
                return 2;
            }

            // Осиротевшие движки от прошлых запусков ломают старт неочевидно:
            // старый sing-box держит TUN-адаптер, старый winws2 — WinDivert.
            //
            // Раньше мы тут отказывались стартовать и предлагали человеку
            // снять их самому. Причина была уважительная: однажды мы убивали
            // движки не глядя и погасили исправный sing-box, которым владел
            // живой супервизор. Но отказ лечил это слишком широко — у окна
            // консоли нет, и «остановите их и повторите» не читал никто:
            // движки просто не поднимались.
            //
            // Теперь узкое лекарство. Живого супервизора мы уже сменили выше,
            // по-хорошему, и он забрал свои движки с собой. Всё, что дожило
            // до этой строки, не принадлежит никому: владельца нет, а TUN
            // и WinDivert они держат. Такое снимаем — иначе не поднимется
            // ничего, и человек опять останется с кнопкой, которая не работает.
            var orphans = ProcessSupervisor.FindOrphans(services);

            if (orphans.Count > 0)
            {
                Console.WriteLine($"Движки от прошлого запуска без хозяина: {orphans.Count}, снимаю");
                var stuckOrphans = new List<(string Name, int Pid)>();

                foreach (var orphan in orphans)
                {
                    int orphanPid = 0;
                    string orphanName = string.Empty;
                    try
                    {
                        orphanPid = orphan.Id;
                        orphanName = orphan.ProcessName;
                        Console.WriteLine($"  {orphanName} (PID {orphanPid})");
                        orphan.Kill(entireProcessTree: true);
                        if (!orphan.WaitForExit(5000) && !orphan.HasExited && !SupervisedService.IsLinuxZombie(orphanPid))
                        {
                            Console.WriteLine($"  [{EngineErrors.ProcessStuckInKernel}] {orphanName} (PID {orphanPid}) пережил принудительное завершение (Kill)");
                            stuckOrphans.Add((orphanName, orphanPid));
                        }
                    }
                    catch (System.ComponentModel.Win32Exception ex) when (orphanPid > 0)
                    {
                        Console.WriteLine($"  [{EngineErrors.ProcessStuckInKernel}] {orphanName} (PID {orphanPid}) не снялся (Win32 {ex.NativeErrorCode}: {ex.Message}) — возможно, застрял в драйвере ядра Windows");
                        stuckOrphans.Add((orphanName, orphanPid));
                    }
                    catch (Exception ex)
                    {
                        // Мог уйти сам между поиском и снятием — обычное дело.
                        // А мог и не даться: тогда движок не поднимется,
                        // и супервизор скажет об этом своим порядком.
                        Console.WriteLine($"  не снялся: {ex.GetBaseException().Message}");
                    }
                    finally
                    {
                        orphan.Dispose();
                    }
                }

                foreach (var (stuckName, stuckPid) in stuckOrphans)
                {
                    foreach (var service in services)
                    {
                        if (service.EngineProcessNames.Any(n => string.Equals(n, stuckName, StringComparison.OrdinalIgnoreCase)))
                            service.MarkStuckProcess(stuckPid, stuckName);
                    }
                }

                // Драйверу нужно мгновение, чтобы отпустить фильтр.
                await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
            }

            // Kill switch и защита DNS — после сборки командной строки winws2,
            // но строго до запуска движков в supervisor.RunAsync. В AddWinws
            // вызывается TunnelEndpoints.Read, который разрешает доменные адреса
            // серверов через системный резолвер; стоящий раньше блок порта 53
            // закрывал Dnscache дорогу, и 0 из 9 доменных серверов не попадали
            // в исключения winws2 (02.12). Живут, пока жив надзор (динамические
            // сессии WFP), — см. KillSwitch.
            if (modWfpApps.Count > 0)
            {
                Console.WriteLine("Исключения WFP для транспортных служб модов: "
                    + string.Join(", ", modDirectApps) + ".");
            }

            using var killSwitch = EngageKillSwitch(options, startupSettings, modWfpApps);
            using var dnsGuard = killSwitch is null ? DnsGuardKeeper.TryStart(options, startupSettings, modWfpApps) : null;

            // Журнал supervisor.log уже ведёт SharedLogWriter через Console.SetOut:
            // свой RollingLog в ProcessSupervisor открывал бы тот же файл вторым
            // писателем без мьютекса и перезаписывал строки окна поверх UTF-8 (02.12).
            var supervisor = new ProcessSupervisor(services, new SupervisorOptions
            {
                StatePath = statePath,
                LogPath = null,
            })
            {
                OnEvent = Console.WriteLine,
                OnHealthChanged = dnsGuard is null ? null : dnsGuard.OnHealthChanged,
            };

            Console.WriteLine(
                $"Служб под присмотром: {services.Count} " +
                $"({string.Join(", ", services.Select(s => s.Name))})");

            using var modStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            modHost.StartBackground(modStop.Token);

            try
            {
                await supervisor.RunAsync(cancellationToken);
            }
            finally
            {
                modStop.Cancel();
                await modHost.StopBackgroundAsync(TimeSpan.FromSeconds(3));
            }

            return 0;
            }
            finally
            {
                if (orchestraCoordinator is not null)
                    await orchestraCoordinator.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Супервизор сорвался: " + ex);
            return 1;
        }
        finally
        {
            if (log is not null)
            {
                // Снимаем Console.Out/Error до Dispose, иначе запоздалые записи
                // из фоновых потоков попадут в уже освобождённый SharedLogWriter.
                Console.SetOut(TextWriter.Null);
                Console.SetError(TextWriter.Null);
                log.Dispose();
            }
        }
    }

    /// <summary>
    /// Берёт замок супервизора, снимая прежнего держателя.
    /// </summary>
    /// <remarks>
    /// Держатель снимается так же, как остановкой, — целиком, с движками.
    /// После снятия — те же три секунды, что у перезапуска (EngineControl):
    /// TUN освобождается не мгновенно, и sing-box, начатый сразу, падает
    /// с «Cannot create a file when that file already exists».
    /// </remarks>
    /// <param name="removed">Прежний уже снят — по файлу состояния.</param>
    private static async Task<SupervisorLock?> TakeLockAsync(bool removed)
    {

        for (int attempt = 0; attempt < 60; attempt++)
        {
            if (SupervisorLock.TryAcquire() is { } held)
            {
                if (removed)
                    await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None);

                return held;
            }

            if (SupervisorLock.Holder() is { } holder && SupervisorLock.IsOurs(holder))
            {
                Console.WriteLine($"Перенимаю у супервизора PID {holder}: двум сразу нельзя, они дерутся за TUN и WinDivert.");
                await KillAsync(holder, CancellationToken.None);
                removed = true;
                continue;
            }

            // Замок в руках у того, кто в этот миг проверяет, свободен ли он, —
            // окно спрашивает об этом при запуске. Отпустит через мгновение.
            await Task.Delay(250, CancellationToken.None);
        }

        return null;
    }

    /// <summary>
    /// Нужно ли запускать службу мода до <c>sing-box</c> (и останавливать после него):
    /// либо мод сам запросил <see cref="IEngineBackgroundService.StartBeforeEngines"/>,
    /// либо <c>singbox.json</c> ходит на её локальный <see cref="IEngineBackgroundService.ReadyTcpPort"/>
    /// в <c>dns.servers</c> (локальный DNS-апстрим).
    /// Транспортные <c>outbounds</c> с <c>StartBeforeEngines = false</c> сюда не попадают:
    /// под <c>DnsGuard</c>/<c>KillSwitch</c> системный <c>Dnscache</c> закрыт до подъёма
    /// <c>netzapret0</c>, и старт клиента до <c>sing-box</c> вешает его на 20 с (<c>NZ-START-TIMEOUT</c>).
    /// </summary>
    internal static bool ShouldStartBeforeSingBox(IEngineBackgroundService svc, IReadOnlySet<int> singBoxDnsLoopbackPorts) =>
        svc.StartBeforeEngines
        || (svc.ReadyTcpPort is { } port and > 0 and <= 65535 && singBoxDnsLoopbackPorts.Contains(port));

    private static HashSet<int> ReadSingBoxLoopbackPorts(string? configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
            return [];

        try
        {
            return ReadSingBoxLoopbackPortsFromJson(File.ReadAllText(configPath));
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// Извлекает локальные порты петли (<c>127.0.0.1</c> / <c>localhost</c> / <c>::1</c>),
    /// на которые ссылается раздел <c>dns.servers</c> в конфиге <c>sing-box</c>.
    /// </summary>
    internal static HashSet<int> ReadSingBoxLoopbackPortsFromJson(string json)
    {
        var ports = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(json))
            return ports;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("dns", out var dns)
                && dns.ValueKind == JsonValueKind.Object
                && dns.TryGetProperty("servers", out var servers)
                && servers.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in servers.EnumerateArray())
                    CollectLoopbackPort(entry, ports);
            }
        }
        catch (Exception)
        {
        }

        return ports;
    }

    private static void CollectLoopbackPort(JsonElement entry, HashSet<int> ports)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            return;

        if (entry.TryGetProperty("server", out var serverProp)
            && serverProp.ValueKind == JsonValueKind.String
            && IsLoopbackHost(serverProp.GetString())
            && entry.TryGetProperty("server_port", out var portProp)
            && portProp.ValueKind == JsonValueKind.Number
            && portProp.TryGetInt32(out int port)
            && port is > 0 and <= 65535)
        {
            ports.Add(port);
        }

        if (entry.TryGetProperty("address", out var addrProp)
            && addrProp.ValueKind == JsonValueKind.String
            && addrProp.GetString() is { Length: > 0 } address
            && Uri.TryCreate(address.Contains("://", StringComparison.Ordinal) ? address : "tcp://" + address, UriKind.Absolute, out var uri)
            && IsLoopbackHost(uri.Host)
            && uri.Port is > 0 and <= 65535)
        {
            ports.Add(uri.Port);
        }
    }

    private static bool IsLoopbackHost(string? host) =>
        !string.IsNullOrWhiteSpace(host)
        && (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip)));

    /// <summary>
    /// Жив ли супервизор — по файлу состояния, по замку и по запущенному окном процессу.
    /// </summary>
    public static bool IsRunning(int? spawned = null) =>
        Supervisors(spawned).Count > 0;

    /// <summary>
    /// Ждёт, пока запущенный супервизор возьмёт замок, — не дольше срока.
    /// </summary>
    /// <remarks>
    /// Запуск окна считается законченным, когда супервизор виден остальным:
    /// остановка, пришедшая следом, иначе не нашла бы его и сказала бы
    /// «не запущен» — так в отчёте reaass и остался жить супервизор без окна.
    /// </remarks>
    public static async Task<bool> WaitRegisteredAsync(int processId, TimeSpan limit, CancellationToken cancellationToken)
    {
        var until = DateTime.UtcNow + limit;

        while (DateTime.UtcNow < until)
        {
            if (SupervisorLock.Holder() == processId)
                return true;

            if (!SupervisorLock.IsOurs(processId))
                return false;

            await Task.Delay(100, cancellationToken);
        }

        return false;
    }

    /// <summary>
    /// Гасит супервизор вместе со службами.
    /// </summary>
    /// <remarks>
    /// <para>
    /// По файлу состояния и замку, а не по имени процесса: имя теперь то же
    /// самое, что у окна, и поиск по нему закрыл бы и само окно.
    /// </para>
    /// <para>
    /// Замок и номер, запущенный окном (<paramref name="spawned"/>), — с 01.10:
    /// файл состояния пишется, только когда движки подняты, и остановка
    /// посреди подъёма его не находила.
    /// </para>
    /// </remarks>
    /// <param name="unloadDriver">
    /// Выгружать ли драйвер перехвата WinDivert (<c>sc stop Monkey</c>).
    /// При выходе из программы, <c>--stop</c>/<c>--quit</c> и обновлении <c>Monkey64.sys</c> —
    /// <c>true</c>, чтобы освободить файл драйвера (жалоба 23.09). При перезапуске и обычной
    /// кнопке «Остановить» при открытом окне — <c>false</c>: новый winws2 откроет уже
    /// загруженный <c>\Device\WinDivert</c> без повторного <c>sc stop</c>/<c>StartService</c>,
    /// что защищает от залипания <c>Monkey</c> в <c>STOP_PENDING</c> (код 433 на Win 11 26300,
    /// отчёт NZ-221A3F, 20.12) и кода 2 под Riot Vanguard (04.12).
    /// </param>
    public static async Task<string> StopAsync(
        CancellationToken cancellationToken, int? spawned = null, bool unloadDriver = true)
    {
        var statePath = SupervisorState.DefaultPath;
        var targets = Supervisors(spawned);

        foreach (var target in targets)
            await KillAsync(target, cancellationToken);

        SupervisorState.Clear(statePath);

        var head = targets.Count == 0 ? "Супервизор не запущен." : "Остановлено.";

        // На Linux гарантированно снимаем таблицы nftables при остановке, даже если
        // прежний супервизор был снят аварийно и не успел выполнить OnStopped().
        if (OperatingSystem.IsLinux())
        {
            if (unloadDriver)
                PlatformServices.DesyncFirewall?.ClearAll();
            else
                PlatformServices.DesyncFirewall?.ClearDesync();
            return head;
        }

        // Драйвер перехвата WinDivert (служба Monkey) существует только на Windows.
        if (!unloadDriver || !OperatingSystem.IsWindows())
            return head;

        // Драйвер выгружается и без супервизора: WinDivert от прошлого
        // запуска может держать файл до перезагрузки. Замер 23.09: движки
        // опущены, служба Monkey — RUNNING. Без этого папку программы нельзя
        // было удалить до перезагрузки (жалоба 23.09).
        var driver = await WinDivertDriver.TryUnloadAsync(cancellationToken);
        SupervisorJournal.Write("драйвер", driver);

        return head + " " + driver;
    }

    /// <summary>Живые супервизоры: из файла состояния, из замка, запущенный окном.</summary>
    private static List<int> Supervisors(int? spawned)
    {
        var found = new List<int>();

        if (SupervisorState.Load(SupervisorState.DefaultPath) is { } state && state.IsSupervisorAlive())
            found.Add(state.SupervisorProcessId);

        if (SupervisorLock.Holder() is { } holder)
            found.Add(holder);

        if (spawned is { } own)
            found.Add(own);

        return found.Distinct().Where(SupervisorLock.IsOurs).ToList();
    }

    private static async Task KillAsync(int processId, CancellationToken cancellationToken)
    {
        try
        {
            using var process = Process.GetProcessById(processId);

            // Сперва по-хорошему: супервизор гасит службы сам, sing-box — штатно,
            // с файлом кэша (SupervisorStop). Срок — с запасом на восемь секунд
            // мягкой остановки sing-box (NZ-9B362D), принудительный Kill (до 5 с)
            // и остановку остальных служб.
            if (SupervisorStop.Ask(processId))
            {
                try
                {
                    await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(18), cancellationToken);
                    return;
                }
                catch (TimeoutException)
                {
                }
            }

            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        catch (Exception)
        {
            // Мог завершиться сам между проверкой и вызовом.
        }
    }

    private static bool TryAddSingBox(Options options, List<SupervisedService> services, AppSettings settings)
    {
        var singBox = SingBoxExecutable.Find();

        if (singBox is null)
        {
            Console.Error.WriteLine("sing-box.exe не найден в engines/.");
            return false;
        }

        if (!File.Exists(options.ProxyConfig))
        {
            Console.Error.WriteLine($"Конфиг прокси не найден: {options.ProxyConfig}");
            return false;
        }

        var ports = EnginePorts.Current(options.ProxyConfig);

        // Только ради DNS: выхода нет, так что ни проверки трафика, ни обхода,
        // ни сторожа выхода — им нечего мерить (DnsEngine).
        if (options.DnsOnly)
        {
            Console.WriteLine("Движок туннеля — только ради DNS: запросы Windows к её резолверам уходят на DoH, выхода VPN нет.");

            services.Add(new SingBoxService(
                singBox, options.ProxyConfig, ports.ClashPort,
                trafficPort: null,
                bypassWhenDead: false,
                exitCheckSeconds: 0,
                dnsOnly: true)
            {
                OutputLogPath = AppPaths.RuntimePath("sing-box.log"),
            });

            return true;
        }

        // Порт берётся из собранного конфига (EnginePorts): при Hyper-V / WinNAT
        // порт по умолчанию может попасть в резерв и быть сдвинут (#85).
        int? trafficPort = options.VerifyTraffic ? ports.HealthPort : null;

        // Обход при мёртвых выходах берётся из замороженного снимка запуска.
        // Если сервер не закреплён вручную, но транспортный мод задал выход по умолчанию
        // (PreferByDefault), уважаем default селектора auto из конфига, чтобы OnReadyAsync
        // не перетёр его обратно на auto-latency и тёплый подбор подписок.
        var preferredExit = Warp.PreferredExit(settings) ?? ReadSelectorDefault(options.ProxyConfig, "auto");

        var service = new SingBoxService(
            singBox, options.ProxyConfig, ports.ClashPort, trafficPort,
            // При kill switch обхода нет: он вёл бы трафик напрямую через сам
            // sing-box, а движку фильтры мимо туннеля пропускают.
            bypassWhenDead: settings.BypassWhenTunnelDead && !settings.KillSwitchActive,
            preferredExit: preferredExit,
            exitCheckSeconds: settings.ExitCheckSeconds,
            replacePinned: settings.ReplaceSilentServer,
            dnsViaAuto: options.DnsViaAuto,
            watchUrl: Ping.UrlOf(settings),
            pools: settings.EnginePools,
            deadPoolToDefault: settings.DeadPoolToDefault,
            stableFirst: settings.StableFirst)
        {
            OutputLogPath = AppPaths.RuntimePath("sing-box.log"),
        };
        var refresher = new NetZapret.Subscriptions.NoLiveSubscriptionRefresh(
            AppPaths.RuntimePath("no-live-subscription-refresh.state.json"));
        service.NoLiveExitsAsync = async ct =>
        {
            // Уважаем замороженные настройки запуска, чтобы неприменённые правки на диске
            // (WarpEnabled, RefreshSubscriptionWhenNoLiveExits, SubscriptionUrl) не срабатывали до перезапуска.
            if (!settings.RefreshSubscriptionWhenNoLiveExits || settings.WarpEnabled) return;
            var urls = SubscriptionBook.Load().Pool.Select(entry => entry.Url).ToList();
            if (urls.Count == 0 && !string.IsNullOrWhiteSpace(settings.SubscriptionUrl)) urls.Add(settings.SubscriptionUrl);
            var result = await refresher.TryAsync(urls, ct);
            if (!result.Attempted) return;
            Console.WriteLine(result.Downloaded
                ? "[подписки] после отказа всех выходов перечитана одна подписка; проверки и обход сохранены"
                : "[подписки] панель недоступна; старый список сохранён, повтор с увеличенной паузой");
            if (result.Changed)
            {
                SubscriptionRefreshNotice.Write(Environment.ProcessId);
                Console.WriteLine("[подписки] список изменился; применится через штатный перезапуск, не из надзора");
            }
        };
        services.Add(service);

        return true;
    }

    /// <summary>
    /// Читает поле <c>default</c> у селектора в собранном конфиге sing-box.
    /// Нужно для выходов транспортных модов с <c>PreferByDefault</c>:
    /// они задают <c>default</c> без записи в <c>AppSettings.PreferredServer</c>.
    /// </summary>
    internal static string? ReadSelectorDefault(string configPath, string selectorTag)
    {
        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
            return null;

        try
        {
            using var stream = File.OpenRead(configPath);
            using var doc = System.Text.Json.JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("outbounds", out var outbounds)
                || outbounds.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return null;
            }

            foreach (var item in outbounds.EnumerateArray())
            {
                if (item.ValueKind != System.Text.Json.JsonValueKind.Object)
                    continue;
                if (!item.TryGetProperty("type", out var typeProp)
                    || !string.Equals(typeProp.GetString(), "selector", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!item.TryGetProperty("tag", out var tagProp)
                    || !string.Equals(tagProp.GetString(), selectorTag, StringComparison.Ordinal))
                    continue;
                if (!item.TryGetProperty("default", out var defaultProp)
                    || defaultProp.ValueKind != System.Text.Json.JsonValueKind.String)
                    return null;

                var value = defaultProp.GetString();
                if (string.IsNullOrWhiteSpace(value)
                    || string.Equals(value, "auto-latency", StringComparison.Ordinal)
                    || string.Equals(value, TunnelBypass.DirectTag, StringComparison.Ordinal)
                    || string.Equals(value, selectorTag, StringComparison.Ordinal))
                {
                    return null;
                }

                return value;
            }
        }
        catch (Exception)
        {
            // Конфиг не читается или повреждён — движок сообщит сам, здесь возвращаем null.
        }

        return null;
    }

    private static void AddWinws(
        Options options,
        List<SupervisedService> services,
        ISupervisorModSession modHost,
        AppSettings settings,
        IReadOnlyList<string> modDirectApps,
        string? orchestraPipePath = null)
    {
        if (options.Orchestra && OperatingSystem.IsWindows())
        {
            AddWinwsOrchestra(options, services, modHost, settings, modDirectApps, orchestraPipePath);
            return;
        }

        if (options.Preset is null)
        {
            if (settings.TunnelServerDesync && !options.NoProxy && !options.DnsOnly && !settings.WarpEnabled)
                AddTunnelServerOnlyWinws(options, services, settings);
            return;
        }

        var paths = ZapretPaths.Discover();

        if (paths is null)
        {
            Console.Error.WriteLine("Установка Zapret не найдена, десинк не будет запущен.");
            return;
        }

        // Синхронизируем списки, подделки и Lua активных модов в папки Zapret (mod-<id>-*).
        var syncedAssets = NetZapret.Core.Mods.ModContent.SyncZapretAssets(paths.Root);
        if (syncedAssets.Count > 0)
            Console.WriteLine($"Файлы модов для десинка: {syncedAssets.Count} ({string.Join(", ", syncedAssets.Take(5))}).");

        var presetPath = ZapretPaths.FindPreset(options.Preset);

        if (presetPath is null)
        {
            Console.Error.WriteLine($"Пресет «{options.Preset}» не найден, десинк не будет запущен.");
            return;
        }

        if (ZapretPaths.IsFromMod(presetPath)
            && NetZapret.Core.Mods.ModDiscovery.FindDangerousWinwsFlag(presetPath) is { } forbiddenFlag)
        {
            Console.Error.WriteLine($"Пресет мода «{options.Preset}» отклонён: содержит запрещённый ключ {forbiddenFlag}.");
            return;
        }

        // Секции только по спискам адресов, выключенным в «Маршрутах» (AddressSectionsOff, №52):
        // выключатель части гасит и секцию, а не одно правило движка.
        var preset = AddressSectionsOff.Strip(new PresetReader().Load(presetPath), AddressSectionsOff.Read(), out var sectionsOff);

        // Синхронизируем список адресов голоса Discord (если в config/lists дописались новые подсети).
        DiscordTuneRun.SyncVoiceListToZapret(zapretRoot: paths.Root);

        // Автонастройка YouTube и Discord «Десинка» — поверх пресета (YoutubeAddon, DiscordAddon).
        var youtube = settings.Youtube;
        var discord = settings.Discord;

        IReadOnlyDictionary<string, string>? luaProviders = null;
        if (youtube is { Active: true } || discord is { Active: true } || settings.TunnelServerDesync)
        {
            try { luaProviders = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        preset = YoutubeAddon.Apply(preset, youtube, paths.Root, luaProviders);
        preset = DiscordAddon.Apply(preset, discord, paths.Root, luaProviders);

        if (youtube is { Active: true })
            Console.WriteLine($"YouTube: {YoutubeAddon.Describe(youtube)}.");

        if (discord is { Active: true })
            Console.WriteLine($"Discord: {DiscordAddon.Describe(discord)}.");

        foreach (var name in sectionsOff)
        {
            // Если автонастройка (например, DiscordAddon) вернула секцию обратно поверх пресета,
            // не печатаем вводящую в заблуждение строку «не запущена» (отчёт NZ-2DCFFF, 13.12).
            if (!preset.Sections.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
                Console.WriteLine($"Секция «{name}» не запущена: в «Маршрутах» её список не на десинке.");
        }

        // Список исключений пишется при сборке конфига; если его нет —
        // исключать нечего, и командная строка остаётся нетронутой.
        var exclude = File.Exists(WinwsCommandLine.DefaultExcludeListPath)
            ? Path.GetFullPath(WinwsCommandLine.DefaultExcludeListPath)
            : null;

        // Дыры в щите — тем же порядком: пишет сборка конфига, здесь подбирают.
        var keep = File.Exists(WinwsCommandLine.DefaultKeepListPath)
            ? Path.GetFullPath(WinwsCommandLine.DefaultKeepListPath)
            : null;

        // Свои профили: имена, которым рецепт выбран руками в «Маршрутах».
        // Списки под них пишет сборка конфига — здесь их только подбирают,
        // потому что правила читаются там, а запуск живёт тут.
        var own = OwnDesyncLists.Read();

        // Профили по процессам (--applist): программы «напрямую» и программы со своим рецептом.
        var processDesync = ProcessDesyncLists.Read();

        // Профили по спискам адресов (--ipset): выбранные руками TCP- и UDP-/игровые рецепты.
        var ipSetDesync = IpSetDesyncLists.Read();
        if (modDirectApps.Count > 0)
        {
            var merged = ProcessDesyncLists.WithExtraDirect(processDesync, modDirectApps);
            if (!ReferenceEquals(merged, processDesync))
            {
                processDesync = merged;
                Console.WriteLine("Исключения десинка (--applist) для транспортных служб модов: "
                    + string.Join(", ", modDirectApps) + ".");
            }
        }

        bool gameFilter = settings.GameFilter;

        // Соединения туннеля с его серверами десинку не нужны, а стоят дорого
        // (замер 30.09 — в TunnelEndpoints). Без туннеля выводить нечего.
        var priorityTags = ServerPools.CaptureFirst(Warp.PreferredExit(settings), settings.EnginePools);
        IReadOnlyList<System.Net.IPAddress> allServers = options.NoProxy
            ? []
            : TunnelEndpoints.Read(options.ProxyConfig, priorityTags);

        IReadOnlyList<System.Net.IPAddress> servers = allServers;
        TunnelServerDesyncProfile? tunnelServerDesync = null;

        if (settings.TunnelServerDesync && !options.NoProxy && !options.DnsOnly && !settings.WarpEnabled)
        {
            var tcpTargets = TunnelEndpoints.ReadTcpTargets(options.ProxyConfig, priorityTags);
            if (tcpTargets.Addresses.Count > 0 && tcpTargets.Ports.Count > 0)
            {
                var (recipe, fellBack) = TunnelServerDesync.ResolveForPreset(settings.TunnelServerDesyncRecipe, preset, luaProviders);
                var (ipSetPath, appListPath) = TunnelServerDesync.WriteLists(tcpTargets.Addresses);

                tunnelServerDesync = new TunnelServerDesyncProfile
                {
                    RecipeId = recipe.Id,
                    RecipeTitle = recipe.Title,
                    Steps = recipe.Steps,
                    Addresses = tcpTargets.Addresses,
                    Ports = tcpTargets.Ports,
                    IpSetPath = ipSetPath,
                    SingBoxAppListPath = appListPath,
                };

                // Из перехвата выводим только серверы, не входящие в TCP-десинк (например, Hysteria2 / WireGuard).
                var desynced = tcpTargets.Addresses.ToHashSet();
                servers = allServers.Where(ip => !desynced.Contains(ip)).ToList();

                Console.WriteLine($"Десинк для серверов VPN: рецепт «{recipe.Title}»"
                    + (fellBack ? " (откат с несовместимого для пресета рецепта)" : string.Empty)
                    + $", TCP-адресов — {tcpTargets.Addresses.Count}, порты — {string.Join(",", tcpTargets.Ports)}.");
            }
            else
            {
                Console.WriteLine("Десинк для серверов VPN включён, но в конфиге нет внешних TCP-серверов.");
            }
        }

        // И соединения, которые уходят в туннель по подменным адресам.
        var fakeRange = options.NoProxy ? null : TunnelEndpoints.FakeRange(options.ProxyConfig);

        // Игровой UDP Riot, пока его часть не на «десинке» (UdpOffDesync, 30.09).
        // Сети выбирает сборка списков по правилам, здесь их только подбирают.
        var udpOff = UdpOffDesync.Read();

        // Пакеты по дороге в наш TUN и из него (TunnelEndpoints.TunAddresses, 01.10).
        IReadOnlyList<System.Net.IPAddress> tun = options.NoProxy
            ? []
            : TunnelEndpoints.TunAddresses(options.ProxyConfig);

        // Виртуальные локалки Радмина и Hamachi — всегда, и без туннеля тоже:
        // это расшифрованная игра на их адаптере (LocalNetworks.VirtualLans, 14.10).
        var lans = NetZapret.Core.Rules.LocalNetworks.VirtualLans;

        var built = WinwsCommandLine.Build(preset, exclude, own, gameFilter, servers, fakeRange, udpOff, tun, settings.Capture, keep, lans, paths.Root, processDesync, tunnelServerDesync, ipSetDesync).ToList();

        if (ipSetDesync.HasAny)
        {
            Console.WriteLine($"Списки адресов со своими рецептами (--ipset): "
                + $"TCP-профилей — {ipSetDesync.Profiles.Count}, "
                + $"UDP/игровых профилей — {ipSetDesync.UdpProfiles.Count}.");
        }

        if (processDesync.HasAny)
        {
            if (WinwsCommandLine.HasConntrackDisabled(preset))
            {
                Console.WriteLine($"Программные правила десинка (--applist) не применены: в пресете «{preset.Name}» выключен conntrack (--ctrack-disable).");
            }
            else
            {
                Console.WriteLine($"Программы в десинке (--applist): напрямую — {(processDesync.HasDirect ? "есть" : "нет")}, "
                    + $"TCP-профилей — {processDesync.Profiles.Count}, "
                    + $"UDP/игровых профилей — {processDesync.UdpProfiles.Count}.");
            }
        }

        // Подделки, выбранные у секций в «Десинке» (FakeChoice, №51): пресет по имени
        // файла — так же его называет выбор пресета (ZapretPaths.FindPreset).
        int swapped = FakeChoice.Apply(built, Path.GetFileNameWithoutExtension(presetPath), settings.FakeSwaps, paths.Root);

        // Хуки аргументов winws2 от модов (ISupervisorMod.ConfigureWinws).
        modHost.ConfigureWinws(built, preset.Name, paths.Root);

        // Системная оптимизация строки запуска (12.12): --ctrack-timeouts, снятие лишних
        // nz_first2:ramp с непересекающихся адресных секций, вырезка неиспользуемых --blob=,
        // слияние однотипных доменных профилей и перенос статических списков в память
        // (--hostlist-domains= / --ipset-ip=), чтобы убрать шторм stat() на dp_find().
        WinwsOptimizationSummary? optimized = null;
        string? optimizeError = null;

        if (settings.OptimizeWinws)
        {
            var backup = built.ToList();

            try
            {
                // Файл IP серверов VPN оставляем файлом (не инлайним в командную строку),
                // чтобы адреса серверов подписки не светились в командной строке процесса.
                var dynamicLists = new[] { exclude, keep, tunnelServerDesync?.IpSetPath }
                    .OfType<string>()
                    .Where(p => !string.IsNullOrWhiteSpace(p));
                // Передаём потолок для файла ответов: WinwsService автоматически уводит строку
                // свыше 31 000 знаков в @runtime\winws2-launch.args.
                optimized = WinwsOptimizer.Apply(
                    built,
                    paths.Root,
                    dynamicLists,
                    WinwsOptimizer.ResponseFileMaxCommandLineLength);
            }
            catch (Exception ex)
            {
                // Ошибка оптимизатора никогда не должна ронять запуск winws2:
                // откатываем строку к исходной и фиксируем сбой в журнале и отчёте.
                built = backup;
                optimized = null;
                optimizeError = $"{ex.GetType().Name}: {ex.GetBaseException().Message}";
            }
        }

        IReadOnlyList<string> arguments = built;

        if (swapped > 0)
            Console.WriteLine($"Подделки секций заменены выбором из «Десинка»: мест — {swapped}.");

        if (optimizeError is not null)
        {
            Console.WriteLine($"Оптимизация winws2: ошибка ({optimizeError}), запускаю пресет без оптимизации.");
        }
        else if (optimized is { Changed: true })
        {
            Console.WriteLine(optimized.FormatLogLine());

            var remainingLine = optimized.FormatRemainingFilesLine();
            if (remainingLine.Length > 0)
                Console.WriteLine(remainingLine);
        }
        else if (!settings.OptimizeWinws)
        {
            Console.WriteLine("Оптимизация winws2: выключена в настройках.");
        }

        WinwsOptimizer.WriteReport(preset.Name, settings.OptimizeWinws, optimized, optimizeError);

        // Ширина перехвата (PresetCapture): в журнал — что вышло на деле,
        // а не что выбрано: пресет с полным фильтром уровню не поддаётся.
        if (settings.Capture != CaptureWidth.Preset)
        {
            Console.WriteLine(PresetCapture.Applies(preset.GlobalArguments)
                ? $"Перехват: {PresetCapture.Word(settings.Capture)} — TCP {PresetCapture.PortsOf(settings.Capture)!.Value.Tcp}, UDP {PresetCapture.PortsOf(settings.Capture)!.Value.Udp}."
                : "Перехват: у пресета полный фильтр (--wf-raw), уровень не применён.");
        }

        bool carried = TunnelCapture.Carries(arguments, servers, fakeRange, udpOff, tun, lans);

        if (carried)
            Console.WriteLine($"Десинк не перехватывает виртуальные локалки Радмина и Hamachi: {string.Join(", ", lans)}.");

        if (fakeRange is not null && carried)
            Console.WriteLine($"Десинк не перехватывает трафик в туннель: подменные адреса {fakeRange}.");

        if (tun.Count > 0 && carried)
            Console.WriteLine($"Десинк не перехватывает пакеты на пути в TUN и из него: {string.Join(", ", tun)}.");

        if (udpOff.Count > 0)
        {
            Console.WriteLine(carried
                ? $"Десинк не перехватывает игровой UDP Riot: сетей — {udpOff.Count}."
                : "Игровой UDP Riot остался в перехвате десинка: у пресета свой --wf-raw-filter файлом.");
        }

        if (servers.Count > 0)
        {
            int skipped = TunnelCapture.Applied(arguments, servers, fakeRange, udpOff, tun, lans);

            Console.WriteLine(skipped == 0
                ? "Серверы туннеля остались в перехвате десинка: у пресета свой --wf-raw-filter файлом."
                : skipped < servers.Count
                    ? $"Десинк не перехватывает соединения туннеля: {skipped} адресов серверов из {servers.Count}, остальные в фильтр не поместились."
                    : $"Десинк не перехватывает соединения туннеля: адресов серверов — {skipped}.");
        }

        if (gameFilter)
            Console.WriteLine($"Game filter: секции игр по ipset-all на портах {GameFilter.Ports}");

        if (exclude is not null)
            Console.WriteLine($"Десинк не трогает прибитые имена: {exclude}");

        if (exclude is not null && keep is not null)
            Console.WriteLine($"Десинк оставлен именам внутри «напрямую»: {keep}");

        foreach (var profile in own)
            Console.WriteLine($"Свой рецепт «{profile.Name}»: {profile.HostListPath}");

        var missing = WinwsCommandLine.FindMissingFiles(preset, paths.Root);

        if (missing.Count > 0)
        {
            Console.WriteLine(
                $"Предупреждение: пресет ссылается на {missing.Count} отсутствующих файлов, " +
                $"например {missing[0]}. Соответствующие секции ничего не сопоставят.");
        }

        Console.WriteLine($"Пресет: {preset.Name} ({arguments.Count} аргументов)");

        // Снимок аргументов без IP серверов подписки — для разбора отчётов по десинку.
        WinwsCommandLine.WriteArgsSnapshot(preset.Name, arguments, allServers);

        // Пресет с --writable (Zapret GUI «white sni») требует родительскую
        // папку — у нас её нет, и без неё winws2 не поднимается (08.10).
        WinwsCommandLine.PrepareWritable(arguments, paths.Root);

        if (OperatingSystem.IsLinux())
        {
            AddLinuxNfqws2(services, paths, preset.Name, arguments, servers, fakeRange, udpOff, lans);
            return;
        }

        services.Add(new WinwsService(paths.ExecutablePath, arguments, paths.Root)
        {
            OutputLogPath = AppPaths.RuntimePath("winws2.log"),
        });
    }

    /// <summary>
    /// Запускает <c>winws2.exe</c> в режиме нативного C-оркестратора с сохранением всех слоёв
    /// маршрутизации NetZapret (щиты VPN/sing-box, WARP, прямой DoH, программы и ручные рецепты).
    /// </summary>
    private static void AddWinwsOrchestra(
        Options options,
        List<SupervisedService> services,
        ISupervisorModSession modHost,
        AppSettings settings,
        IReadOnlyList<string> modDirectApps,
        string? orchestraPipePath)
    {
        var paths = ZapretPaths.Discover();

        if (paths is null || !File.Exists(paths.ExecutablePath))
        {
            Console.Error.WriteLine("Установка Zapret не найдена, оркестратор десинка не будет запущен.");
            return;
        }

        var syncedAssets = NetZapret.Core.Mods.ModContent.SyncZapretAssets(paths.Root);
        if (syncedAssets.Count > 0)
            Console.WriteLine($"Файлы модов для десинка: {syncedAssets.Count} ({string.Join(", ", syncedAssets.Take(5))}).");

        var (dbPath, singBoxShieldPath, skipPassPath, closedIpsPath) =
            NetZapret.Zapret.Orchestra.OrchestraCommandLine.PrepareFiles();

        var exclude = File.Exists(WinwsCommandLine.DefaultExcludeListPath)
            ? Path.GetFullPath(WinwsCommandLine.DefaultExcludeListPath)
            : null;
        var keep = File.Exists(WinwsCommandLine.DefaultKeepListPath)
            ? Path.GetFullPath(WinwsCommandLine.DefaultKeepListPath)
            : null;
        var own = OwnDesyncLists.Read();
        var processDesync = ProcessDesyncLists.Read();
        var ipSetDesync = IpSetDesyncLists.Read();

        if (modDirectApps.Count > 0)
        {
            var merged = ProcessDesyncLists.WithExtraDirect(processDesync, modDirectApps);
            if (!ReferenceEquals(merged, processDesync))
            {
                processDesync = merged;
                Console.WriteLine("Исключения оркестратора (--applist) для транспортных служб модов: "
                    + string.Join(", ", modDirectApps) + ".");
            }
        }

        var priorityTags = ServerPools.CaptureFirst(Warp.PreferredExit(settings), settings.EnginePools);
        IReadOnlyList<IPAddress> allServers = options.NoProxy
            ? []
            : TunnelEndpoints.Read(options.ProxyConfig, priorityTags);

        IReadOnlyList<IPAddress> servers = allServers;
        TunnelServerDesyncProfile? tunnelServerDesync = null;

        if (settings.TunnelServerDesync && !options.NoProxy && !options.DnsOnly && !settings.WarpEnabled)
        {
            var tcpTargets = TunnelEndpoints.ReadTcpTargets(options.ProxyConfig, priorityTags);
            if (tcpTargets.Addresses.Count > 0 && tcpTargets.Ports.Count > 0)
            {
                IReadOnlyDictionary<string, string>? luaProviders = null;
                try { luaProviders = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

                var synthPreset = NetZapret.Zapret.Orchestra.OrchestraCommandLine.CreateSyntheticPreset(paths.Root);
                var (recipe, fellBack) = TunnelServerDesync.ResolveForPreset(settings.TunnelServerDesyncRecipe, synthPreset, luaProviders);
                var (ipSetPath, appListPath) = TunnelServerDesync.WriteLists(tcpTargets.Addresses);

                tunnelServerDesync = new TunnelServerDesyncProfile
                {
                    RecipeId = recipe.Id,
                    RecipeTitle = recipe.Title,
                    Steps = recipe.Steps,
                    Addresses = tcpTargets.Addresses,
                    Ports = tcpTargets.Ports,
                    IpSetPath = ipSetPath,
                    SingBoxAppListPath = appListPath,
                };

                var desynced = tcpTargets.Addresses.ToHashSet();
                servers = allServers.Where(ip => !desynced.Contains(ip)).ToList();

                Console.WriteLine($"Десинк для серверов VPN (над оркестратором): рецепт «{recipe.Title}»"
                    + (fellBack ? " (откат)" : string.Empty)
                    + $", TCP-адресов — {tcpTargets.Addresses.Count}, порты — {string.Join(",", tcpTargets.Ports)}.");
            }
        }

        var fakeRange = options.NoProxy ? null : TunnelEndpoints.FakeRange(options.ProxyConfig);
        var udpOff = UdpOffDesync.Read();
        IReadOnlyList<IPAddress> tun = options.NoProxy ? [] : TunnelEndpoints.TunAddresses(options.ProxyConfig);
        var lans = NetZapret.Core.Rules.LocalNetworks.VirtualLans;

        bool hasSingBox = !options.NoProxy;
        bool includeDnsPool = !hasSingBox && !settings.UseRouterDns;

        // Проверенные пары подмены закрытых по IP адресов (WN_REDIRECT, без правки hosts).
        // При большом числе серверов VPN в TunnelCapture ужимаем лимит пар ради запаса BPF WinDivert.
        int redirectLimit = servers.Count > 15 || settings.OrchestraGameUdp ? 6 : NetZapret.Zapret.Orchestra.OrchestraRedirects.MaxPairs;
        var redirectPairs = settings.OrchestraRedirectClosedIps
            ? NetZapret.Zapret.Orchestra.OrchestraRedirects.ReadActive(limit: redirectLimit)
            : [];
        var redirectFilterPath = NetZapret.Zapret.Orchestra.OrchestraRedirects.WriteFilterFile(redirectPairs);

        var built = NetZapret.Zapret.Orchestra.OrchestraCommandLine.Build(new NetZapret.Zapret.Orchestra.OrchestraBuildOptions
        {
            ZapretRoot = paths.Root,
            DatabasePath = dbPath,
            EventsPipePath = orchestraPipePath,
            SkipPassPath = skipPassPath,
            ClosedIpsPath = closedIpsPath,
            HintsPath = OrchestraDefaults.HintsPath,
            RedirectFilterPath = redirectFilterPath,
            LockSuccesses = settings.OrchestraLockSuccesses,
            UnlockFails = settings.OrchestraUnlockFails,
            ProgramsMode = settings.OrchestraProgramsMode,
            Programs = settings.OrchestraPrograms,
            ProgramsAppListPath = OrchestraDefaults.ProgramsAppListPath,
            HasSingBox = hasSingBox,
            SingBoxShieldAppListPath = singBoxShieldPath,
            WarpEnabled = settings.WarpEnabled,
            IncludeGameUdp = settings.OrchestraGameUdp,
            PinMediaUdp = settings.OrchestraPinMediaUdp,
            IncludeDnsPool = includeDnsPool,
            TorrentApps = settings.OrchestraTorrentApps,
            ExcludeList = exclude,
            KeepList = keep,
            OwnProfiles = own,
            ProcessDesync = processDesync,
            IpSetDesync = ipSetDesync,
            TunnelServerDesync = tunnelServerDesync,
            TunnelServers = servers,
            TunnelFakeRange = fakeRange,
            UdpOff = udpOff,
            TunAddresses = tun,
            VirtualLans = lans,
        });

        modHost.ConfigureWinws(built, "Оркестратор", paths.Root);

        Console.WriteLine(
            $"Оркестратор десинка: база {dbPath}, аргументов {built.Count}, "
            + $"закрепление={OrchestraDefaults.ClampLockSuccesses(settings.OrchestraLockSuccesses)}/{OrchestraDefaults.ClampUnlockFails(settings.OrchestraUnlockFails)}, "
            + $"быстрый QUIC/голос={(settings.OrchestraPinMediaUdp ? "да" : "нет")}, "
            + $"игровой UDP={(settings.OrchestraGameUdp ? "да" : "нет")}, "
            + $"DNS 53={(includeDnsPool ? "да" : "нет")}, "
            + $"WN_DIRECT={(settings.OrchestraDirectBypass ? "1" : "0")}, "
            + $"WN_WINDOW={(settings.OrchestraWindowRestore ? "1" : "0")}"
            + (redirectPairs.Count > 0 ? $", WN_REDIRECT={redirectPairs.Count}" : string.Empty)
            + (hasSingBox ? ", щит sing-box.exe=да" : string.Empty));

        WinwsCommandLine.WriteArgsSnapshot("Оркестратор", built, allServers);
        WinwsCommandLine.PrepareWritable(built, paths.Root);

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["WN_WINDOW"] = settings.OrchestraWindowRestore ? "1" : "0",
            ["WN_DIRECT"] = settings.OrchestraDirectBypass ? "1" : "0",
        };
        if (redirectPairs.Count > 0 && redirectFilterPath is not null)
            env["WN_REDIRECT"] = NetZapret.Zapret.Orchestra.OrchestraRedirects.BuildEnvValue(redirectPairs);

        services.Add(new WinwsService(paths.ExecutablePath, built, paths.Root)
        {
            OutputLogPath = AppPaths.RuntimePath("winws2.log"),
            EnvironmentVariables = env,
            UseNativeTermSignal = true,
        });
    }

    private static void AddLinuxNfqws2(
        List<SupervisedService> services,
        ZapretPaths paths,
        string presetName,
        IReadOnlyList<string> winwsArguments,
        IReadOnlyList<IPAddress> servers,
        string? fakeRange,
        IReadOnlyList<string> udpOff,
        IReadOnlyList<string> lans)
    {
        var host = Nfqws2DesktopHost.ForCurrentHost(paths.Root, paths.Nfqws2ExecutablePath);

        var launch = Nfqws2CommandLine.Build(winwsArguments, host);
        var exclusions = new FirewallExclusions
        {
            Servers = servers,
            FakeRange = fakeRange,
            UdpOff = udpOff,
            Lans = lans,
        };

        foreach (var dropped in launch.Capture.Dropped)
            Console.WriteLine($"nfqws2 ({presetName}): {dropped}");

        if (launch.Capture.BeyondBudget.Count > 0)
        {
            Console.WriteLine($"nfqws2: секции с окном шире бюджета nftables ({Nfqws2CommandLine.BudgetCeiling}): "
                + string.Join(", ", launch.Capture.BeyondBudget));
        }

        Console.WriteLine($"Десинк Linux (nfqws2 + nftables): очередь {host.QueueNumber}, метка {Nfqws2CommandLine.Mark(host.DesyncMark)}, аргументов {launch.Arguments.Count}");

        services.Add(new Nfqws2Service(paths.Nfqws2ExecutablePath, launch, paths.Root, exclusions, host)
        {
            OutputLogPath = AppPaths.RuntimePath("nfqws2.log"),
        });
    }

    /// <summary>
    /// Лёгкий winws2 строго на IP и TCP-порты серверов VPN — для режима «Туннель»,
    /// где обычный десинк сайтов выключен, но включена опция «Десинк для серверов VPN».
    /// </summary>
    private static void AddTunnelServerOnlyWinws(Options options, List<SupervisedService> services, AppSettings settings)
    {
        var paths = ZapretPaths.Discover();
        if (paths is null || !File.Exists(paths.ExecutablePath))
        {
            Console.Error.WriteLine("Десинк для серверов VPN: winws2.exe не найден, туннель поднимется без десинка серверов.");
            return;
        }

        var presetPath = ZapretPaths.FindPreset(settings.PresetName ?? AppSettings.DefaultPresetName)
            ?? ZapretPaths.FindPreset(AppSettings.DefaultPresetName);
        if (presetPath is null)
        {
            Console.Error.WriteLine("Десинк для серверов VPN: не найден пресет с Lua-модулями и образцами пакетов.");
            return;
        }

        var priorityTags = ServerPools.CaptureFirst(Warp.PreferredExit(settings), settings.EnginePools);
        var tcpTargets = TunnelEndpoints.ReadTcpTargets(options.ProxyConfig, priorityTags);
        if (tcpTargets.Addresses.Count == 0 || tcpTargets.Ports.Count == 0)
        {
            Console.WriteLine("Десинк для серверов VPN включён, но в конфиге нет внешних TCP-серверов.");
            return;
        }

        var preset = new PresetReader().Load(presetPath);
        IReadOnlyDictionary<string, string>? luaProviders = null;
        try { luaProviders = LuaModules.Providers(LuaModules.Scan(paths.LuaDirectory)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var (recipe, fellBack) = TunnelServerDesync.ResolveForPreset(settings.TunnelServerDesyncRecipe, preset, luaProviders);
        var (ipSetPath, appListPath) = TunnelServerDesync.WriteLists(tcpTargets.Addresses);

        var profile = new TunnelServerDesyncProfile
        {
            RecipeId = recipe.Id,
            RecipeTitle = recipe.Title,
            Steps = recipe.Steps,
            Addresses = tcpTargets.Addresses,
            Ports = tcpTargets.Ports,
            IpSetPath = ipSetPath,
            SingBoxAppListPath = appListPath,
        };

        var line = TunnelServerDesync.BuildTunnelOnlyLine(preset, profile);
        if (line is null)
            return;

        Console.WriteLine($"Десинк для серверов VPN (только серверы туннеля): рецепт «{recipe.Title}»"
            + (fellBack ? " (откат с несовместимого для пресета рецепта)" : string.Empty)
            + $", TCP-адресов — {tcpTargets.Addresses.Count}, порты — {string.Join(",", tcpTargets.Ports)}.");

        WinwsCommandLine.WriteArgsSnapshot("Серверы VPN (только туннель)", line, tcpTargets.Addresses);

        if (OperatingSystem.IsLinux())
        {
            AddLinuxNfqws2(services, paths, "Серверы VPN (только туннель)", line, [], null, [], []);
            return;
        }

        services.Add(new WinwsService(paths.ExecutablePath, line, paths.Root)
        {
            OutputLogPath = AppPaths.RuntimePath("winws2.log"),
        });
    }

    /// <summary>Прокси Telegram — с портом и секретом из настроек.</summary>
    private static void AddDnsCrypt(List<SupervisedService> services, DnsCryptMode mode)
    {
        var executable = DnsCrypt.Executable();

        Console.WriteLine($"dnscrypt-proxy: {DnsCrypt.Describe(mode).Title}, {DnsCrypt.Address}:{DnsCrypt.Port}, {executable}");

        services.Add(new DnsCryptService(executable, mode, DnsCrypt.ShippedDirectory(), DnsCrypt.RuntimeDirectory)
        {
            OutputLogPath = AppPaths.RuntimePath("dnscrypt-proxy.log"),
        });
    }

    private static void AddTelegramProxy(List<SupervisedService> services, AppSettings settings)
    {
        var executable = TgWsProxy.Executable();

        Console.WriteLine($"Прокси Telegram: 127.0.0.1:{settings.TelegramProxyPort}, {executable}");

        services.Add(new TgWsProxyService(
            executable,
            settings.TelegramProxyPort,
            settings.TelegramProxySecret ?? string.Empty,
            Path.GetFullPath("."),
            TgWsProxyRoutes.From(settings))
        {
            OutputLogPath = AppPaths.RuntimePath("tg-ws-proxy.log"),
            // Пути — замером перед каждым запуском (автонастройка, 03.11), но параметры
            // берутся из замороженного снимка запуска (settings), чтобы не подмешать черновик с диска.
            Routes = ct => NetZapret.Proxy.TgProxyTune.RoutesAsync(settings, ct),
        });
    }

    /// <summary>
    /// Удаляет временный замороженный файл <c>runtime\launch-settings-*.json</c> сразу после чтения,
    /// чтобы не оставлять на диске лишнюю копию настроек и секретов после запуска супервизора.
    /// </summary>
    internal static void TryCleanupStagedLaunchSettings(string? settingsPath)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
            return;

        try
        {
            var full = Path.GetFullPath(settingsPath);
            var runtimeFull = Path.GetFullPath(AppPaths.RuntimePath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var fileName = Path.GetFileName(full);

            bool isStaged = full.StartsWith(runtimeFull, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(fileName, "launch-settings.json", StringComparison.OrdinalIgnoreCase)
                    || (fileName.StartsWith("launch-settings-", StringComparison.OrdinalIgnoreCase)
                        && fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)));

            if (isStaged && File.Exists(full))
                File.Delete(full);
        }
        catch (Exception)
        {
            // Файл вспомогательный: сбой удаления не мешает запуску супервизора.
        }
    }

    /// <summary>Читает то, что собрал <see cref="BuildArguments"/>.</summary>
    internal static Options Parse(string[] args)
    {
        var options = new Options();

        for (int i = 0; i < args.Length; i++)
        {
            string? next = i + 1 < args.Length ? args[i + 1] : null;

            switch (args[i])
            {
                case "--no-proxy":
                    options = options with { NoProxy = true };
                    break;

                case DnsOnlySwitch:
                    options = options with { DnsOnly = true };
                    break;

                case "--dns-via-auto":
                    options = options with { DnsViaAuto = true };
                    break;

                case "--verify-traffic":
                    options = options with { VerifyTraffic = true };
                    break;

                case TelegramProxySwitch:
                    options = options with { TelegramProxy = true };
                    break;

                case EngineModBridge.NoModsSwitch:
                    options = options with { NoMods = true };
                    break;

                case DnsCryptSwitch when next is not null:
                    options = options with { DnsCrypt = DnsCrypt.Parse(next) };
                    i++;
                    break;

                case "--proxy-config" when next is not null:
                    options = options with { ProxyConfig = next };
                    i++;
                    break;

                case "--preset" when next is not null:
                    options = options with { Preset = next };
                    i++;
                    break;

                case OrchestraSwitch:
                    options = options with { Orchestra = true };
                    break;

                case "--log" when next is not null:
                    options = options with { LogPath = next };
                    i++;
                    break;

                case SettingsSwitch when next is not null:
                    options = options with { SettingsPath = next };
                    i++;
                    break;
            }
        }

        return options;
    }
}

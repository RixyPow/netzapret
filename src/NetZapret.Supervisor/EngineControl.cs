using System.Diagnostics;
using System.IO;
using NetZapret.Core;

namespace NetZapret.Supervisor;

/// <summary>Чем закончилось управление движками.</summary>
public sealed record EngineOutcome(bool Ok, string Message);

/// <summary>Текущая стадия операции запуска, остановки или перезапуска движков.</summary>
public enum EnginePhase
{
    Idle,
    Stopping,
    Building,
    Starting,
}

/// <summary>
/// Запуск, остановка и перезапуск движков — одним путём для всего окна.
/// </summary>
/// <remarks>
/// Прежде это лежало в трёх местах: на «Главной», в «VPN» и в уведомлении
/// главного окна. Каждое звало консольную программу само, и когда сборка
/// конфига появилась перед запуском, добавить её пришлось бы во все три —
/// то есть однажды забыть в одном и получить движки со старым конфигом
/// ровно там, где настройку только что и меняли.
/// </remarks>
public static class EngineControl
{
    /// <summary>
    /// По одной операции за раз (отчёт reaass, 01.10) — см. <see cref="EngineGate"/>.
    /// </summary>
    private static readonly EngineGate Gate = new();

    /// <summary>
    /// Супервизор, поднятый последним запуском окна.
    /// </summary>
    /// <remarks>
    /// Остановка находит его и тогда, когда он ещё не взял замок и не записал
    /// состояние: иначе выход посреди запуска оставлял его жить без окна.
    /// </remarks>
    private static int _spawned;

    private static int? Spawned => Volatile.Read(ref _spawned) is var id and > 0 ? id : null;

    /// <summary>Жив ли супервизор — в том числе поднимающийся, ещё без файла состояния.</summary>
    public static bool IsRunning => SupervisorHost.IsRunning(Spawned);

    /// <summary>Идёт ли сейчас запуск, остановка или перезапуск движков (из любого места окна).</summary>
    public static bool IsBusy => Volatile.Read(ref _starting) > 0 || Volatile.Read(ref _stopping) > 0;

    private static int _starting;
    private static int _stopping;
    private static long _manualGeneration;
    private static int _phase = (int)EnginePhase.Idle;

    /// <summary>Человекочитаемая подпись текущей стадии для UI.</summary>
    public static string PhaseLabel(EnginePhase phase) => phase switch
    {
        EnginePhase.Stopping => "Останавливаю…",
        EnginePhase.Building => "Собираю конфиг…",
        EnginePhase.Starting => "Запускается…",
        _ => string.Empty,
    };

    /// <summary>Событие смены стадии операции с движками (вызывается из любого потока).</summary>
    public static event Action<EnginePhase, string>? PhaseChanged;

    private static void SetPhase(EnginePhase phase)
    {
        if (Interlocked.Exchange(ref _phase, (int)phase) == (int)phase)
            return;

        PhaseChanged?.Invoke(phase, PhaseLabel(phase));
    }

    /// <summary>
    /// Счётчик ручных операций с движками (всё, кроме автозапуска).
    /// Автозапуск сверяет его и сразу уступает управление, если пользователь сам нажал
    /// «Запустить», «Перезапустить» или «Остановить» (отчёт NZ-C86DAE, 16.12).
    /// </summary>
    public static long ManualGeneration => Volatile.Read(ref _manualGeneration);

    internal static bool IsAutostartCaller(string who) =>
        who.StartsWith("автозапуск", StringComparison.OrdinalIgnoreCase);

    internal static void MarkIfManual(string who)
    {
        if (!IsAutostartCaller(who))
            Interlocked.Increment(ref _manualGeneration);
    }

    /// <summary>
    /// Движки поднимаются: идёт запуск или перезапуск, либо супервизор жив,
    /// а состояния ещё не написал.
    /// </summary>
    /// <remarks>
    /// «Главная» судила по файлу состояния, а он появляется, когда подняты
    /// все службы. Перезапуск из всплывающего сообщения шёл без неё, и всё
    /// это время на ней горело «Запустить»: 11.10 в 21:46 владелец нажал его
    /// через пять секунд после перезапуска — второй супервизор сменил первый,
    /// и движки поднимались заново.
    /// </remarks>
    public static bool Coming =>
        Volatile.Read(ref _stopping) == 0
        && (Volatile.Read(ref _starting) > 0 || IsRunning);

    /// <summary>
    /// Поднять или погасить прокси Telegram, который окно держит без движков
    /// (<see cref="TgWsProxyKeeper"/>), — в пуле, не в потоке окна.
    /// </summary>
    /// <remarks>
    /// Зовётся при запуске окна, с выключателя вкладки и после каждого запуска
    /// и остановки движков: надзор, поднятый до включения настройки, держит свой
    /// прокси, и пока он жив, второй на тот же порт не встанет.
    /// </remarks>
    public static void SyncTelegramProxy() => _ = Task.Run(() =>
    {
        // Выход гасит движки той же остановкой — поднимать прокси посреди
        // выхода незачем: объект задания всё равно унесёт его с окном.
        if (EngineHostHooks.IsHostExiting())
            return;

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var state = SupervisorState.Load(SupervisorState.DefaultPath);

            bool enginesHoldIt = state is not null && state.IsSupervisorAlive()
                && state.Services.Any(s => s.Name == TgWsProxyService.ServiceName);

            TgWsProxyKeeper.Sync(settings, enginesHoldIt);
        }
        catch (Exception ex)
        {
            SupervisorJournal.Write("TG Proxy", "без движков не поднялся: " + ex.GetBaseException().Message);
        }
    });

    /// <summary>Сколько ждать, пока поднятый супервизор станет виден остальным.</summary>
    private static readonly TimeSpan RegisterLimit = TimeSpan.FromSeconds(15);

    /// <param name="who">
    /// Кто позвал — пишется в журнал. Обязательный: 22:16 25.09 поднялись два
    /// супервизора подряд, и по журналу не понять было, откуда второй — кнопка,
    /// трей, всплывающее сообщение или автозапуск (26.09).
    /// </param>
    public static async Task<EngineOutcome> StartAsync(string who, CancellationToken cancellationToken)
    {
        MarkIfManual(who);
        SupervisorJournal.Write("движки", $"запуск — {who}");
        Interlocked.Increment(ref _starting);

        try
        {
            using var turn = await Gate.StartAsync(cancellationToken);

            // Пока ждали очереди, движки поднял другой запуск: второй супервизор
            // сменил бы первый, погасив только что поднятые движки, — а человек
            // просто нажал кнопку, пока первый ждал подписку.
            if (turn.Superseded && SupervisorHost.IsRunning(Spawned))
            {
                SupervisorJournal.Write("движки", $"запуск — {who}: движки уже поднимает запуск перед ним, второй не нужен");
                return new EngineOutcome(true, "Движки уже поднимаются.");
            }

            var outcome = await StartTurnAsync(who, turn.Token, cancellationToken);

            // На промежуточных попытках автозапуска (пока сеть ещё поднимается)
            // уведомление не показываем — StartOnLogonAsync сообщит, если сорвутся все попытки.
            if (!outcome.Ok && !IsAutostartCaller(who))
            {
                EngineHostHooks.NotifyProblem?.Invoke(
                    ProblemDetector.FromEngineStartFailure("Не удалось запустить движки", outcome.Message),
                    true);
            }

            return outcome;
        }
        finally
        {
            if (Interlocked.Decrement(ref _starting) == 0 && Volatile.Read(ref _stopping) == 0)
                SetPhase(EnginePhase.Idle);
        }
    }

    /// <summary>Сам запуск — внутри своей очереди.</summary>
    private static async Task<EngineOutcome> StartTurnAsync(string who, CancellationToken turn, CancellationToken caller, NetZapret.Core.PendingChanges.ConfigSnapshot? frozenLaunch = null)
    {
        try
        {
            // В пуле, а не в потоке окна. Разбор правил идёт дважды (конфиг
            // и списки десинка), по 43–143 мс, исключения десинка — 31–60 мс,
            // и после ответа подписки продолжение возвращалось в поток окна
            // вместе со сборкой конфига (замер 01.10). Сторож подвисаний
            // писал в миг «Запустить» «поток окна был занят 400 мс» при
            // стольких же мс процессора.
            var outcome = await Task.Run(() => StartCoreAsync(turn, frozenLaunch), turn);
            SyncTelegramProxy();
            return outcome;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            SupervisorJournal.Write("движки", $"запуск — {who}: отменён остановкой");
            return new EngineOutcome(false, "Запуск отменён: движки остановили.");
        }
    }

    private static async Task<EngineOutcome> StartCoreAsync(CancellationToken cancellationToken, NetZapret.Core.PendingChanges.ConfigSnapshot? frozenLaunch = null)
    {
        SetPhase(EnginePhase.Building);
        var settings = frozenLaunch?.Settings ?? AppSettings.Load(AppSettings.DefaultPath);
        IReadOnlyList<NetZapret.Core.Rules.UserRuleEntry> capturedRules;
        if (frozenLaunch is not null)
            capturedRules = frozenLaunch.UserRules;
        else
        {
            try
            {
                capturedRules = NetZapret.Core.Rules.UserRulesFile.Load(NetZapret.Core.Rules.UserRulesFile.DefaultPath).Entries.ToList();
            }
            catch (Exception)
            {
                capturedRules = [];
            }
        }

        // Проверяем целостность папки установки и наличие выхода VPN ДО мутации адаптеров Windows
        // и записи временных файлов (отчёты NZ-DA0A32 и NZ-749961).
        // На Linux при FHS-раскладке базовый rules.yaml может лежать в AppPaths.ConfigPath (/etc/netzapret/rules.yaml).
        var installDir = Path.GetFullPath(".");
        bool hasRules = !InstallRoot.IsIncomplete(installDir)
            || File.Exists(AppPaths.ConfigPath("rules.yaml"))
            || InstallRoot.Is(AppPaths.ProgramDirectory);
        if (!hasRules)
            return new EngineOutcome(false, InstallRoot.DescribeIncomplete(installDir));

        if (TunnelConfig.MissingTunnelExit(settings) is { } missingExit)
            return new EngineOutcome(false, missingExit);

        // Замороженные копии конфига на время перезапуска: правки, внесённые
        // в фазе Building/Starting, не должны подмешаться в запуск на диске —
        // движки поднимаются ровно тем снимком, что зафиксирован до остановки.
        string? launchSettingsPath = null;
        string? launchRulesPath = null;
        bool supervisorSpawned = false;

        try
        {
        if (frozenLaunch is not null)
        {
            var stamp = Guid.NewGuid().ToString("N")[..8];
            launchSettingsPath = StageFrozenSettings(settings, stamp);
            launchRulesPath = StageFrozenRules(capturedRules, stamp);
        }

        // DNS адаптеров Windows применяем перед сборкой конфига, чтобы SystemResolvers.Discover()
        // сразу увидел обновлённые адреса и завёл их в TUN синхронно с перезапуском.
        if (OperatingSystem.IsWindows() && settings.AdapterDns != AdapterDnsMode.Keep)
        {
            try
            {
                var dnsResult = await NetZapret.Proxy.AdapterDns.ApplyAsync(settings, cancellationToken);
                if (dnsResult.Changed.Count > 0 || dnsResult.Failed.Count > 0)
                    SupervisorJournal.Write("DNS", "адаптеры перед запуском: " + dnsResult.Describe(settings.AdapterDns));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SupervisorJournal.Write("DNS", "адаптеры перед запуском не записались: " + ex.GetBaseException().Message);
            }
        }

        var note = string.Empty;

        // Правила и пресет разбираются один раз, если поднимаются оба движка:
        // раньше BuildAsync и WriteDesyncLists читали YAML и списки дважды подряд.
        (NetZapret.Core.Rules.RuleSet RuleSet, string? ZapretRoot)? preloaded = null;
        if (settings.NeedsProxy && settings.NeedsDesync && settings.HasTunnelExit)
        {
            try { preloaded = TunnelConfig.LoadRules(settings, launchRulesPath); }
            catch (Exception) { }
        }

        // Конфиг собирается при каждом запуске: иначе смена сервера, правки
        // маршрутов и переключение режима показываются новыми, а до туннеля
        // не доходят.
        if (settings.NeedsProxy)
        {
            var built = await TunnelConfig.BuildAsync(settings, cancellationToken, preloaded, launchRulesPath);

            if (built.Warning is not null) note += built.Warning + " ";
            if (!built.Ok)
            {
                // Прежний конфиг — не повод не запуститься, если подвела панель подписки;
                // но когда выхода VPN нет в настройках вовсе (ни подписки, ни WARP), старый
                // singbox.json (в т. ч. DNS-only) поднимать нельзя.
                if (!File.Exists(settings.ProxyConfigPath)
                    || ProblemDetector.IsMissingTunnelExitMessage(built.Message))
                {
                    return new EngineOutcome(false, built.Message);
                }

                note = built.Message + " Запускаю с ранее собранным конфигом. ";
            }
        }
        else
        {
            // В режиме без туннеля («Десинк») клиентские процессы модов-протоколов не нужны.
            EngineModBridge.Current.PrepareActiveProtocolKeys(
                new Dictionary<string, IReadOnlyList<EngineModActiveKey>>(StringComparer.OrdinalIgnoreCase));
        }

        // При одном десинке и DNS «через туннель» — движок только ради DNS
        // (AppSettings.NeedsDnsEngine). Не собрался — десинк поднимается без
        // него, как до 03.10: хуже задуманного, но не хуже прежнего.
        bool dnsEngine = false;

        if (settings.NeedsDnsEngine)
        {
            var built = TunnelConfig.BuildDnsOnly(settings, launchRulesPath);
            dnsEngine = built.Ok;
            if (built.Warning is not null) note += built.Warning + " ";

            if (!built.Ok)
                note += built.Message + " ";
        }
        else if (!settings.NeedsProxy)
        {
            // Ни туннель, ни DNS-движок не поднимаются — DNS-моды не должны держать фоновый процесс.
            EngineModBridge.Current.PrepareActiveDnsResolver(null);
        }

        // Списки десинка — при каждом его запуске, с туннелем или без.
        // Прежде они писались одной сборкой туннеля, и с выключенным
        // туннелем winws2 брал вчерашние (issue #1).
        if (settings.NeedsDesync)
        {
            var lists = TunnelConfig.WriteDesyncLists(settings, preloaded, launchRulesPath);

            if (!lists.Ok)
                note += lists.Message + " ";
        }

        var exe = EngineHostHooks.SupervisorExecutablePath();

        if (exe is null)
            return new EngineOutcome(false, "Не удалось определить путь к программе.");

        // Последняя точка, где запуск ещё можно отменить: дальше супервизор
        // поднят, и снимать его будет уже остановка.
        cancellationToken.ThrowIfCancellationRequested();
        SetPhase(EnginePhase.Starting);

        int spawned;

        try
        {
            // Та же программа с ключом супервизора, а не консольная рядом:
            // окно обязано работать и там, где её нет вовсе. Без повышения —
            // окно и так запущено от администратора, а движкам нужны
            // именно его права.
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = SupervisorHost.BuildArguments(settings, dnsEngine, launchSettingsPath),
                WorkingDirectory = Directory.GetCurrentDirectory(),
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            // Передаём супервизору SHA-256 актуального mods-services.json через окружение,
            // чтобы сторонний процесс не мог подложить свою службу в файл на диске.
            psi.Environment[EngineModBridge.StagedServicesHashEnv] =
                EngineModBridge.Current.LastStagedServicesSha256 ?? string.Empty;

            using var started = Process.Start(psi);

            if (started is null)
                return new EngineOutcome(false, "Не удалось запустить: процесс не создан.");

            spawned = started.Id;
            supervisorSpawned = true;
        }
        catch (Exception ex)
        {
            return new EngineOutcome(false, "Не удалось запустить: " + ex.GetBaseException().Message);
        }

        Volatile.Write(ref _spawned, spawned);
        Gate.Started();

        // Очередь отпускается, когда супервизор виден остальным: запуск или
        // остановка следом должны его найти. Остановка, пришедшая раньше,
        // ожидание прерывает — снимет она его по номеру.
        try
        {
            await SupervisorHost.WaitRegisteredAsync(spawned, RegisterLimit, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }

        // Фиксируем точный снимок конфига, с которым реально поднялись движки,
        // чтобы правки, сделанные пользователем во время запуска, не потерялись из diff.
        PendingChangesService.Current.OnEnginesStarted(new NetZapret.Core.PendingChanges.ConfigSnapshot
        {
            Settings = settings,
            UserRules = capturedRules,
            SupervisorProcessId = spawned,
        });

        return new EngineOutcome(true, note + "Движки поднимаются.");
        }
        finally
        {
            TryDeleteFile(launchRulesPath);
            if (!supervisorSpawned)
                TryDeleteFile(launchSettingsPath);
        }
    }

    /// <summary>Каталог для замороженных копий конфига на время перезапуска движков.</summary>
    private static string RuntimeDir => AppPaths.RuntimePath();

    /// <summary>
    /// Кладёт замороженный снимок настроек во временный файл <c>runtime/launch-settings-*.json</c>.
    /// При сбое ввода-вывода возвращает null — запуск тогда берёт конфиг с DefaultPath.
    /// Супервизор удаляет файл сразу после чтения; при отмене запуска файл удаляется в finally.
    /// </summary>
    private static string? StageFrozenSettings(AppSettings settings, string stamp)
    {
        try
        {
            Directory.CreateDirectory(RuntimeDir);
            var path = Path.Combine(RuntimeDir, $"launch-settings-{stamp}.json");
            settings.Save(path);
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Кладёт замороженные правила во временный файл <c>runtime/launch-rules-*.yaml</c>.
    /// Удаляется в finally сразу после сборки конфига и списков десинка.
    /// </summary>
    private static string? StageFrozenRules(IReadOnlyList<NetZapret.Core.Rules.UserRuleEntry> rules, string stamp)
    {
        try
        {
            Directory.CreateDirectory(RuntimeDir);
            var path = Path.Combine(RuntimeDir, $"launch-rules-{stamp}.yaml");
            var file = NetZapret.Core.Rules.UserRulesFile.Empty(path);
            file.ReplaceAll(rules);
            file.Save();
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Подчищает осиротевшие временные файлы <c>runtime/launch-*</c> после аварийного завершения.</summary>
    private static void CleanupStaleLaunchFiles()
    {
        try
        {
            if (!Directory.Exists(RuntimeDir))
                return;

            foreach (var pattern in new[] { "launch-settings*.json", "launch-rules*.yaml" })
            {
                foreach (var file in Directory.GetFiles(RuntimeDir, pattern))
                    TryDeleteFile(file);
            }
        }
        catch (Exception)
        {
        }
    }

    /// <remarks>
    /// Запуски, попросившие очереди раньше, отменяются (<see cref="EngineGate"/>):
    /// «Выход» посреди перезапуска гасил прежний супервизор, а запуск,
    /// дождавшись подписки, поднимал новый уже после выхода.
    /// </remarks>
    public static async Task<string> StopAsync(
        string who, CancellationToken cancellationToken, bool unloadDriver = true)
    {
        MarkIfManual(who);
        SupervisorJournal.Write("движки", $"остановка — {who}");
        Interlocked.Increment(ref _stopping);

        try
        {
            using var turn = await Gate.StopAsync(cancellationToken);
            SetPhase(EnginePhase.Stopping);

            var result = await Task.Run(
                () => SupervisorHost.StopAsync(cancellationToken, Spawned, unloadDriver), cancellationToken);
            Volatile.Write(ref _spawned, 0);
            CleanupStaleLaunchFiles();
            PendingChangesService.Current.OnEnginesStopped(explicitStop: true);

            // Остановленный надзор мог держать прокси — теперь его место свободно.
            SyncTelegramProxy();
            return result;
        }
        finally
        {
            if (Interlocked.Decrement(ref _stopping) == 0 && Volatile.Read(ref _starting) == 0)
                SetPhase(EnginePhase.Idle);
        }
    }

    public static async Task<EngineOutcome> RestartAsync(string who, CancellationToken cancellationToken, NetZapret.Core.PendingChanges.ConfigSnapshot? frozenLaunch = null)
    {
        MarkIfManual(who);
        SupervisorJournal.Write("движки", $"перезапуск — {who}");
        Interlocked.Increment(ref _starting);

        try
        {
            var outcome = await RestartTurnAsync(who, cancellationToken, frozenLaunch);

            if (!outcome.Ok && !IsAutostartCaller(who))
            {
                EngineHostHooks.NotifyProblem?.Invoke(
                    ProblemDetector.FromEngineStartFailure("Перезапустить движки не вышло", outcome.Message),
                    true);
            }

            return outcome;
        }
        finally
        {
            if (Interlocked.Decrement(ref _starting) == 0 && Volatile.Read(ref _stopping) == 0)
                SetPhase(EnginePhase.Idle);
        }
    }

    private static async Task<EngineOutcome> RestartTurnAsync(string who, CancellationToken cancellationToken, NetZapret.Core.PendingChanges.ConfigSnapshot? frozenLaunch = null)
    {
        using var turn = await Gate.RestartAsync(cancellationToken);

        // Снимок конфига фиксируем до остановки и трёхсекундной паузы: правки,
        // внесённые за время охлаждения или в фазах Building/Starting, не должны
        // подмешиваться в текущий запуск — они останутся в diff до следующего.
        var launch = frozenLaunch
            ?? NetZapret.Core.PendingChanges.ConfigSnapshot.TryCaptureFromDisk(
                AppSettings.DefaultPath, NetZapret.Core.Rules.UserRulesFile.DefaultPath, supervisorProcessId: null);

        // Не гасим работающий обход, если для нового режима вообще не задан выход VPN
        // (отчёт NZ-DA0A32, 18.12: переключение на «Туннель» без подписки и WARP зря
        // останавливало рабочий десинк и оставляло пользователя без обхода).
        if (TunnelConfig.MissingTunnelExit(launch?.Settings ?? AppSettings.Load(AppSettings.DefaultPath)) is { } missingExit)
        {
            SupervisorJournal.Write("движки", $"перезапуск — {who}: отменён до остановки — нет выхода VPN");
            return new EngineOutcome(false, missingExit);
        }

        PendingChangesService.Current.OnExternalRestartStarted();
        bool restartedOk = false;

        try
        {
            try
            {
                SetPhase(EnginePhase.Stopping);
                // На перезапуске драйвер Monkey не выгружаем: через секунды его снова
                // откроет новый winws2, а лишний цикл sc stop → StartService под Riot
                // Vanguard способен запереть Monkey64.sys до перезагрузки ПК (отчёт 04.12).
                await Task.Run(
                    () => SupervisorHost.StopAsync(cancellationToken, Spawned, unloadDriver: false), cancellationToken);
                Volatile.Write(ref _spawned, 0);

                // Пауза, а не гонка: супервизор освобождает TUN и снимает фильтр
                // не мгновенно, и запуск, начатый сразу, наткнулся бы на ещё живой
                // адаптер — sing-box падает с «Cannot create a file when that file
                // already exists» и не поднимается ни разу из трёх попыток.
                await Task.Delay(TimeSpan.FromSeconds(3), turn.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                SupervisorJournal.Write("движки", $"перезапуск — {who}: отменён остановкой");
                return new EngineOutcome(false, "Перезапуск отменён: движки остановили.");
            }

            SupervisorJournal.Write("движки", $"запуск — {who}");
            var outcome = await StartTurnAsync(who, turn.Token, cancellationToken, launch);
            restartedOk = outcome.Ok;
            return outcome;
        }
        finally
        {
            PendingChangesService.Current.OnExternalRestartFinished(restartedOk);
        }
    }
}

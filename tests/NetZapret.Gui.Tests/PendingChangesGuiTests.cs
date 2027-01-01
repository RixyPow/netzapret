using System.IO;
using System.Windows;
using NetZapret.Core;
using NetZapret.Core.PendingChanges;
using NetZapret.Core.Rules;
using NetZapret.Gui.Views;
using Xunit;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Tests;

public sealed class PendingChangesGuiTests
{
    private sealed class TempWorkspace : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "nz-pending-gui-" + Guid.NewGuid().ToString("N"));
        public string SettingsPath => Path.Combine(Dir, "netzapret.json");
        public string RulesPath => Path.Combine(Dir, "rules.user.yaml");
        public string SnapshotPath => Path.Combine(Dir, "running-snapshot.json");

        public TempWorkspace() => Directory.CreateDirectory(Dir);

        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); }
            catch (Exception) { }
        }
    }

    [Fact]
    public async Task StateMachineTransitionsHiddenDirtyRestartingSuccessExitingHidden()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { DnsServer = "1.1.1.1", DirectDnsServer = "1.1.1.1" };
        initial.Save(ws.SettingsPath);

        int? pid = 777;
        var restartGate = new TaskCompletionSource<EngineOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => pid,
            restartAsync: _ => restartGate.Task,
            successHold: TimeSpan.FromMilliseconds(80));

        service.InitializeOnStartup();
        Assert.Equal(PendingWidgetPhase.Hidden, service.Phase);

        // Hot-applied UI edit must not show the widget.
        (initial with { Theme = "light", UiScale = 1.25 }).Save(ws.SettingsPath);
        service.Refresh(force: true);
        Assert.Equal(PendingWidgetPhase.Hidden, service.Phase);

        // Tracked DNS change moves Hidden -> Dirty.
        (initial with { Theme = "light", UiScale = 1.25, DirectDnsServer = "9.9.9.9" }).Save(ws.SettingsPath);
        service.Refresh(force: true);
        Assert.Equal(PendingWidgetPhase.Dirty, service.Phase);
        Assert.Single(service.Changes);
        Assert.Equal("splitdns.direct", service.Changes[0].Key);

        // Restart moves Dirty -> Restarting -> Success -> Exiting -> Hidden.
        var phases = new List<PendingWidgetPhase>();
        service.StateChanged += () => phases.Add(service.Phase);

        var restartTask = service.RestartAsync();
        Assert.Equal(PendingWidgetPhase.Restarting, service.Phase);

        restartGate.SetResult(new EngineOutcome(true, "ok"));
        var outcome = await restartTask;

        Assert.True(outcome.Ok);
        Assert.Contains(PendingWidgetPhase.Success, phases);
        Assert.Equal(PendingWidgetPhase.Exiting, service.Phase);

        service.CompleteExit();
        Assert.Equal(PendingWidgetPhase.Hidden, service.Phase);
        Assert.Empty(service.Changes);
    }

    [Fact]
    public async Task FailedRestartReturnsToDirtyWithoutClearingChanges()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { TelegramProxy = false };
        initial.Save(ws.SettingsPath);

        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => 555,
            restartAsync: _ => Task.FromResult(new EngineOutcome(false, "boom")),
            successHold: TimeSpan.FromMilliseconds(50));

        service.InitializeOnStartup();
        (initial with { TelegramProxy = true }).Save(ws.SettingsPath);
        service.Refresh(force: true);
        Assert.Equal(PendingWidgetPhase.Dirty, service.Phase);

        var outcome = await service.RestartAsync();
        Assert.False(outcome.Ok);
        Assert.Equal(PendingWidgetPhase.Dirty, service.Phase);
        Assert.Single(service.Changes);
    }

    [Fact]
    public void StoppedEnginesKeepWidgetHidden()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { GameFilter = false };
        initial.Save(ws.SettingsPath);

        int? pid = null;
        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => pid,
            restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")));

        service.InitializeOnStartup();
        (initial with { GameFilter = true }).Save(ws.SettingsPath);
        service.Refresh(force: true);

        Assert.Equal(PendingWidgetPhase.Hidden, service.Phase);
        Assert.Empty(service.Changes);
    }

    [Fact]
    public void UnreadableSettingsDuringRefreshDoesNotProduceFalseDiff()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { DnsServer = "1.1.1.1", GameFilter = true };
        initial.Save(ws.SettingsPath);

        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => 888,
            restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")));

        service.InitializeOnStartup();
        Assert.Equal(PendingWidgetPhase.Hidden, service.Phase);

        // Имитируем повреждённый/нечитаемый JSON во время гонки перезагрузки (аудит 18.12 п. 3.4).
        File.WriteAllText(ws.SettingsPath, "{ invalid json");
        service.Refresh(force: true);

        Assert.Equal(PendingWidgetPhase.Hidden, service.Phase);
        Assert.Empty(service.Changes);
    }

    [Fact]
    public void RevertChangeAndRevertAllRestoreFilesAndFireConfigReverted()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { DirectDnsServer = "1.1.1.1", GameFilter = false, Theme = "dark" };
        initial.Save(ws.SettingsPath);

        var rulesFile = UserRulesFile.Empty(ws.RulesPath);
        rulesFile.Set(MatchKind.Domain, "*.example.com", RoutingMode.Direct);
        rulesFile.Save();

        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => 999,
            restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")));

        service.InitializeOnStartup();

        int revertedEvents = 0;
        service.ConfigReverted += () => revertedEvents++;

        // Меняем 2 отслеживаемые настройки, 1 UI-настройку и 1 маршрут.
        (initial with { DirectDnsServer = "9.9.9.9", GameFilter = true, Theme = "light" }).Save(ws.SettingsPath);
        rulesFile.Set(MatchKind.Domain, "*.example.com", RoutingMode.Proxy);
        rulesFile.Save();

        service.Refresh(force: true);
        Assert.Equal(3, service.Count);

        Assert.True(service.RevertChange("desync.game_filter"));
        Assert.Equal(1, revertedEvents);
        Assert.Equal(2, service.Count);
        Assert.False(AppSettings.Load(ws.SettingsPath).GameFilter);

        Assert.True(service.RevertAll());
        Assert.Equal(2, revertedEvents);
        Assert.Equal(0, service.Count);
        Assert.Equal(PendingWidgetPhase.Exiting, service.Phase);

        var finalSettings = AppSettings.Load(ws.SettingsPath);
        Assert.Equal("1.1.1.1", finalSettings.DirectDnsServer);
        Assert.Equal("light", finalSettings.Theme);
        Assert.Equal(RoutingMode.Direct, UserRulesFile.Load(ws.RulesPath).Entries[0].Mode);
    }

    [Fact]
    public void PendingChangesBarRendersExpandedCollapsedAndHoverHoldInSta()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { DirectDnsServer = "1.1.1.1" };
        initial.Save(ws.SettingsPath);

        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => 1234,
            restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")));

        service.InitializeOnStartup();
        (initial with { DirectDnsServer = "9.9.9.9" }).Save(ws.SettingsPath);
        service.Refresh(force: true);

        Sta.Run(() =>
        {
            var bar = new PendingChangesBar();
            bar.BindService(service);

            Assert.Equal(Visibility.Visible, bar.Visibility);
            Assert.Equal("1", bar.ExpandedCountText.Text);
            Assert.Equal("1", bar.CollapsedCountText.Text);
            Assert.Equal("Изменения (1)", bar.PopupHeaderText.Text);
            Assert.Equal("Изменения, ожидающие перезапуск движка (1)", bar.ExpandedStatusButton.ToolTip);
            Assert.Equal("Изменения, ожидающие перезапуск движка (1)", bar.CollapsedListButton.ToolTip);
            Assert.Equal("Перезапуск оборвёт активные соединения на пару секунд.", bar.ExpandedRestartButton.ToolTip);
            Assert.Equal("Перезапуск оборвёт активные соединения на пару секунд.", bar.CollapsedRestartButton.ToolTip);
            Assert.Equal("Настройки уже сохранены. Перезапустите движки, чтобы они заработали.", bar.FooterNoticeText.Text);
            Assert.Equal(Visibility.Visible, bar.ExpandedPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, bar.CollapsedPanel.Visibility);

            bar.SetCompact(true);
            Assert.Equal(Visibility.Collapsed, bar.ExpandedPanel.Visibility);
            Assert.Equal(Visibility.Visible, bar.CollapsedPanel.Visibility);
            Assert.Equal("Изменения (1)", bar.PopupHeaderText.Text);

            bar.EnterHoverHold();
            Assert.True(bar.IsHoverHoldActive);
            Assert.Equal("Изменения (0)", bar.PopupHeaderText.Text);
            Assert.Equal(Visibility.Visible, bar.EmptyNoticePanel.Visibility);
            Assert.Equal(Visibility.Collapsed, bar.CancelAllButton.Visibility);
            Assert.Equal(Visibility.Visible, bar.FooterWarning.Visibility);
            Assert.Equal("Все изменения отменены", bar.FooterDoneText.Text);
            Assert.Equal(Visibility.Visible, bar.FooterDonePanel.Visibility);
            Assert.Equal(Visibility.Collapsed, bar.FooterNoticeText.Visibility);
        });
    }

    [Fact]
    public void MainWindowSyncsRailCompactAndDetachesTrackedOfferFromOldToast()
    {
        Sta.Run(() =>
        {
            var main = new MainWindow();
            Assert.NotNull(main.PendingBar);
            Assert.Equal(Visibility.Collapsed, main.Toast.Visibility);

            main.ShowRailParts(compact: true);
            Assert.Equal(Visibility.Visible, main.PendingBar.CollapsedPanel.Visibility);

            main.ShowRailParts(compact: false);
            Assert.Equal(Visibility.Visible, main.PendingBar.ExpandedPanel.Visibility);

            // RestartOffer.Offer больше не поднимает старый Toast.
            var view = new StatusView();
            view.Offer("Тест настройки");
            Assert.Equal(Visibility.Collapsed, main.Toast.Visibility);
        });
    }

    [Fact]
    public async Task RefreshWithDeadSupervisorDuringRestartDoesNotStallSuccessTransition()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { DirectDnsServer = "1.1.1.1" };
        initial.Save(ws.SettingsPath);

        int? pid = 777;
        var restartGate = new TaskCompletionSource<EngineOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => pid,
            restartAsync: _ => restartGate.Task,
            successHold: TimeSpan.FromMilliseconds(50));

        service.InitializeOnStartup();

        var edited = initial with { DirectDnsServer = "9.9.9.9" };
        edited.Save(ws.SettingsPath);
        service.Refresh(force: true);
        Assert.Equal(PendingWidgetPhase.Dirty, service.Phase);
        Assert.Single(service.Changes);

        var phases = new List<PendingWidgetPhase>();
        service.StateChanged += () => phases.Add(service.Phase);

        var restartTask = service.RestartAsync();
        Assert.Equal(PendingWidgetPhase.Restarting, service.Phase);

        // Имитируем 2-секундный опрос MainWindow во время 3-секундной паузы между StopAsync и StartAsync:
        // супервизор временно отсутствует, но перезапуск ещё идёт.
        pid = null;
        service.Refresh(force: false);
        service.Refresh(force: true);

        Assert.Equal(PendingWidgetPhase.Restarting, service.Phase);
        Assert.Single(service.Changes);

        // Новый супервизор поднялся с обновлённым конфигом.
        pid = 888;
        service.OnEnginesStarted(new ConfigSnapshot
        {
            Settings = edited,
            UserRules = [],
            SupervisorProcessId = 888,
        });
        restartGate.SetResult(new EngineOutcome(true, "ok"));

        var outcome = await restartTask;
        Assert.True(outcome.Ok);
        Assert.Contains(PendingWidgetPhase.Success, phases);
        Assert.Equal(PendingWidgetPhase.Exiting, service.Phase);

        service.CompleteExit();
        Assert.Equal(PendingWidgetPhase.Hidden, service.Phase);

        // После завершения перезапуска новая правка снова нормально переводит виджет в Dirty.
        (edited with { DirectDnsServer = "8.8.8.8" }).Save(ws.SettingsPath);
        service.Refresh(force: true);
        Assert.Equal(PendingWidgetPhase.Dirty, service.Phase);
        Assert.Single(service.Changes);
    }

    [Fact]
    public async Task RestartWithNoUiSubscribersCompletesToHiddenWithoutStallingInExiting()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { GameFilter = false };
        initial.Save(ws.SettingsPath);

        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => 444,
            restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")),
            successHold: TimeSpan.FromMilliseconds(40));

        service.InitializeOnStartup();
        (initial with { GameFilter = true }).Save(ws.SettingsPath);
        service.Refresh(force: true);
        Assert.Equal(PendingWidgetPhase.Dirty, service.Phase);

        var outcome = await service.RestartAsync();
        Assert.True(outcome.Ok);
        Assert.Equal(PendingWidgetPhase.Hidden, service.Phase);
    }

    [Fact]
    public void ListButtonIsDisabledDuringRestartingAndSuccess()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { DirectDnsServer = "1.1.1.1" };
        initial.Save(ws.SettingsPath);

        var restartGate = new TaskCompletionSource<EngineOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => 1234,
            restartAsync: _ => restartGate.Task,
            successHold: TimeSpan.FromMilliseconds(500));

        service.InitializeOnStartup();
        (initial with { DirectDnsServer = "9.9.9.9" }).Save(ws.SettingsPath);
        service.Refresh(force: true);

        Sta.Run(() =>
        {
            var bar = new PendingChangesBar();
            bar.BindService(service);

            Assert.True(bar.ExpandedStatusButton.IsEnabled);
            Assert.True(bar.CollapsedListButton.IsEnabled);
            Assert.True(bar.ExpandedRestartButton.IsEnabled);

            var restartTask = service.RestartAsync();
            bar.SyncFromService();

            Assert.False(bar.ExpandedRestartButton.IsEnabled);
            Assert.False(bar.CollapsedRestartButton.IsEnabled);
            Assert.False(bar.ExpandedStatusButton.IsEnabled);
            Assert.False(bar.CollapsedListButton.IsEnabled);

            restartGate.SetResult(new EngineOutcome(true, "ok"));
            // Дожидаемся входа в Success.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (service.Phase == PendingWidgetPhase.Restarting && sw.ElapsedMilliseconds < 2000)
                Thread.Sleep(5);

            bar.SyncFromService();
            Assert.Equal("Применено", bar.ExpandedRestartLabel.Text);
            Assert.False(bar.ExpandedStatusButton.IsEnabled);
            Assert.False(bar.CollapsedListButton.IsEnabled);
            Assert.False(bar.ExpandedRestartButton.IsEnabled);
            Assert.Equal(Visibility.Collapsed, bar.ExpandedBadge.Visibility);
            Assert.Equal(Visibility.Collapsed, bar.CollapsedBadge.Visibility);

            // Дожидаемся завершения RestartAsync, чтобы фоновый Task не остался висеть.
            restartTask.GetAwaiter().GetResult();
        });
    }

    [Fact]
    public async Task EditMadeDuringRestartIsNotSwallowedAndReappearsAfterExit()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { DirectDnsServer = "1.1.1.1", GameFilter = false };
        initial.Save(ws.SettingsPath);

        int? pid = 777;
        ConfigSnapshot? launchedSnapshot = null;
        var restartStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restartGate = new TaskCompletionSource<EngineOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => pid,
            restartWithSnapshotAsync: (snap, _) =>
            {
                launchedSnapshot = snap;
                restartStarted.TrySetResult();
                return restartGate.Task;
            },
            successHold: TimeSpan.FromMilliseconds(40));

        service.InitializeOnStartup();

        var firstEdit = initial with { DirectDnsServer = "9.9.9.9" };
        firstEdit.Save(ws.SettingsPath);
        service.Refresh(force: true);
        Assert.Equal(PendingWidgetPhase.Dirty, service.Phase);
        Assert.Single(service.Changes);

        service.StateChanged += () => { };
        var restartTask = service.RestartAsync();
        await restartStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // На момент клика в перезапуск ушёл замороженный снимок с DirectDnsServer=9.9.9.9, GameFilter=false.
        Assert.NotNull(launchedSnapshot);
        Assert.Equal("9.9.9.9", launchedSnapshot!.Settings.DirectDnsServer);
        Assert.False(launchedSnapshot.Settings.GameFilter);

        // Пока идёт перезапуск, пользователь меняет ещё одну настройку — она не должна потеряться.
        (firstEdit with { GameFilter = true }).Save(ws.SettingsPath);

        pid = 888;
        service.OnEnginesStarted(launchedSnapshot with { SupervisorProcessId = 888 });
        restartGate.SetResult(new EngineOutcome(true, "ok"));

        var outcome = await restartTask;
        Assert.True(outcome.Ok);
        Assert.Equal(PendingWidgetPhase.Exiting, service.Phase);

        service.CompleteExit();
        service.Refresh(force: true);

        // Вторая правка честно появляется в diff и откатывается к состоянию после перезапуска (не стирая первую).
        Assert.Equal(PendingWidgetPhase.Dirty, service.Phase);
        Assert.Single(service.Changes);
        Assert.Equal("desync.game_filter", service.Changes[0].Key);

        Assert.True(service.RevertChange("desync.game_filter"));
        var finalSettings = AppSettings.Load(ws.SettingsPath);
        Assert.Equal("9.9.9.9", finalSettings.DirectDnsServer);
        Assert.False(finalSettings.GameFilter);
        Assert.Empty(service.Changes);
    }

    [Fact]
    public void SupervisorArgumentsRoundTripSettingsPath()
    {
        var settings = AppSettings.Fresh;
        var defaultArgs = SupervisorHost.BuildArguments(settings);
        var defaultParsed = SupervisorHost.Parse(defaultArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Null(defaultParsed.SettingsPath);

        var frozenPath = Path.Combine(Path.GetTempPath(), "nz-launch-settings.json");
        var withFrozen = SupervisorHost.BuildArguments(settings, settingsPath: frozenPath);
        Assert.Contains(SupervisorHost.SettingsSwitch, withFrozen);

        // Разбираем аргументы с учётом кавычек, как это делает Windows.
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        foreach (var ch in withFrozen)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > 0)
            tokens.Add(current.ToString());

        var parsed = SupervisorHost.Parse([.. tokens]);
        Assert.Equal(Path.GetFullPath(frozenPath), parsed.SettingsPath);
    }

    [Fact]
    public void ManualToggleBackClearsStaleStatusHintWithoutWipingUnrelatedStatus()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { GameFilter = false };
        initial.Save(ws.SettingsPath);

        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => 900,
            restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")));

        service.InitializeOnStartup();

        int staleSignals = 0;
        service.SettingHintsStale += () => staleSignals++;

        Sta.Run(() =>
        {
            var view = new DesyncView();
            var status = Assert.IsType<System.Windows.Controls.TextBlock>(view.FindName("Status"));

            // 1. Включили Game filter — подсказка должна остаться.
            (initial with { GameFilter = true }).Save(ws.SettingsPath);
            status.Text = "Game filter включён. Проверьте игру после перезапуска.";
            RestartOffer.RememberSettingHint(view);
            service.Refresh(force: true);

            Assert.Equal(0, staleSignals);
            Assert.NotEmpty(status.Text);

            // 2. Вернули Game filter обратно вручную — SettingHintsStale очищает ровно запомненную подсказку.
            initial.Save(ws.SettingsPath);
            status.Text = "Game filter выключен.";
            RestartOffer.RememberSettingHint(view);
            service.Refresh(force: true);

            Assert.Equal(1, staleSignals);
            RestartOffer.ClearStaleSettingHint();
            Assert.Equal(string.Empty, status.Text);

            // 3. Если Status уже показывает ошибку или статус другой операции — он не затирается.
            (initial with { GameFilter = true }).Save(ws.SettingsPath);
            status.Text = "Game filter включён.";
            RestartOffer.RememberSettingHint(view);
            service.Refresh(force: true);

            status.Text = "Не удалось записать выбор: доступ запрещён";
            initial.Save(ws.SettingsPath);
            service.Refresh(force: true);
            RestartOffer.ClearStaleSettingHint();

            Assert.Equal("Не удалось записать выбор: доступ запрещён", status.Text);
        });
    }

    [Fact]
    public async Task ExternalRestartMovesDirtyWidgetToRestartingAndIgnoresPollGap()
    {
        using var ws = new TempWorkspace();
        var initial = AppSettings.Fresh with { DirectDnsServer = "1.1.1.1" };
        initial.Save(ws.SettingsPath);

        int? pid = 1001;
        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => pid,
            restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")),
            successHold: TimeSpan.FromMilliseconds(50));

        service.InitializeOnStartup();
        var edited = initial with { DirectDnsServer = "9.9.9.9" };
        edited.Save(ws.SettingsPath);
        service.Refresh(force: true);
        Assert.Equal(PendingWidgetPhase.Dirty, service.Phase);

        // Внешний перезапуск (например с «Главной» или из трея) переводит видимый виджет в Restarting.
        service.OnExternalRestartStarted();
        Assert.Equal(PendingWidgetPhase.Restarting, service.Phase);

        // Повторный запуск из виджета в этот момент отклоняется.
        var duplicate = await service.RestartAsync();
        Assert.False(duplicate.Ok);

        // В паузе стоп → старт супервизор отсутствует: опрос не должен сбрасывать состояние.
        pid = null;
        service.Refresh(force: true);
        Assert.Equal(PendingWidgetPhase.Restarting, service.Phase);

        // Новый супервизор поднялся, внешний перезапуск завершился успешно.
        pid = 1002;
        service.OnEnginesStarted(new ConfigSnapshot { Settings = edited, UserRules = [], SupervisorProcessId = 1002 });
        service.OnExternalRestartFinished(ok: true);

        Assert.Equal(PendingWidgetPhase.Success, service.Phase);
        await Task.Delay(150);
        Assert.Equal(PendingWidgetPhase.Hidden, service.Phase);
        Assert.Empty(service.Changes);
    }

    [Fact]
    public void RevertSyncsRoutePinsAndAbortsRulesSaveWhenHostsUpdateFails()
    {
        using var ws = new TempWorkspace();
        AppSettings.Fresh.Save(ws.SettingsPath);

        var pinRule = new UserRuleEntry
        {
            Match = MatchKind.Domain,
            Value = "*.example.com",
            Mode = RoutingMode.Direct,
            Special = RouteSpecial.RelayPin,
            Pin = "zapret",
            PinHosts = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["example.com"] = ["1.2.3.4"],
            },
        };

        var rulesFile = UserRulesFile.Empty(ws.RulesPath);
        rulesFile.Save();

        bool allowHostsSync = false;
        int pinSyncCalls = 0;
        int shieldSyncCalls = 0;

        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => 2222,
            restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")),
            syncRoutePins: (_, _) =>
            {
                pinSyncCalls++;
                return allowHostsSync;
            },
            syncLiveShield: _ => shieldSyncCalls++);

        service.InitializeOnStartup();

        rulesFile.ReplaceAll([pinRule]);
        rulesFile.Save();
        service.Refresh(force: true);
        Assert.Single(service.Changes);

        // Если hosts не удалось обновить — откат прерывается, rules.user.yaml не расходится с hosts.
        Assert.False(service.RevertChange("route:domain:*.example.com"));
        Assert.Equal(1, pinSyncCalls);
        Assert.Equal(0, shieldSyncCalls);
        Assert.Single(UserRulesFile.Load(ws.RulesPath).Entries);

        // После успешной синхронизации hosts откатываются и правила, и живой щит.
        allowHostsSync = true;
        Assert.True(service.RevertChange("route:domain:*.example.com"));
        Assert.Equal(2, pinSyncCalls);
        Assert.Equal(1, shieldSyncCalls);
        Assert.Empty(UserRulesFile.Load(ws.RulesPath).Entries);
    }

    [Fact]
    public void EffectiveAdapterDnsSettingsDefersPendingAdapterChangeWhileEnginesRun()
    {
        using var ws = new TempWorkspace();
        var running = AppSettings.Fresh with { AdapterDns = AdapterDnsMode.Keep, DnsServer = "1.1.1.1" };
        running.Save(ws.SettingsPath);

        var service = new PendingChangesService(
            ws.SettingsPath,
            ws.RulesPath,
            ws.SnapshotPath,
            liveSupervisorPid: () => 3333,
            restartAsync: _ => Task.FromResult(new EngineOutcome(true, "ok")));

        service.InitializeOnStartup();

        var draft = running with { AdapterDns = AdapterDnsMode.Resolver, DnsServer = "9.9.9.9" };
        draft.Save(ws.SettingsPath);
        service.Refresh(force: true);

        var effective = service.EffectiveAdapterDnsSettings(draft);
        Assert.NotNull(effective);
        Assert.Equal(AdapterDnsMode.Keep, effective!.AdapterDns);
    }

    [Fact]
    public void TryCleanupStagedLaunchSettingsDeletesOnlyStagedRuntimeFiles()
    {
        var runtimeDir = Path.GetFullPath("runtime");
        Directory.CreateDirectory(runtimeDir);
        var staged = Path.Combine(runtimeDir, $"launch-settings-test-{Guid.NewGuid():N}.json");
        var external = Path.Combine(Path.GetTempPath(), $"launch-settings-keep-{Guid.NewGuid():N}.json");

        try
        {
            File.WriteAllText(staged, "{}");
            File.WriteAllText(external, "{}");

            SupervisorHost.TryCleanupStagedLaunchSettings(staged);
            SupervisorHost.TryCleanupStagedLaunchSettings(external);

            Assert.False(File.Exists(staged));
            Assert.True(File.Exists(external));
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
            if (File.Exists(external)) File.Delete(external);
        }
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;
using NetZapret.Supervisor.Orchestra;
using NetZapret.Zapret;
using NetZapret.Zapret.Orchestra;

namespace NetZapret.Gui.Views;

/// <summary>Строка изученного или заблокированного по IP сайта для списка оркестратора.</summary>
public sealed record OrchestraHostRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public required string Pool { get; init; }
    public required string Host { get; init; }
    public required string PoolLabel { get; init; }
    public string? LockedStrategy { get; init; }
    public bool IsUserLocked { get; init; }
    public bool IsBlockedByIp { get; init; }
    public required string StrategyLine { get; init; }
    public required string MetricsLine { get; init; }
    public bool CanSendToVpn { get; init; }
    public string AppsLine { get; init; } = string.Empty;
    public string RedirectLine { get; init; } = string.Empty;
    public IReadOnlyList<string> BannedStrategies { get; init; } = [];

    public Visibility ManualShown => IsUserLocked ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BlockedIpShown => IsBlockedByIp ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MetricsShown => MetricsLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SendVpnShown => CanSendToVpn ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AppsShown => AppsLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RedirectShown => RedirectLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Brush Edge => (Brush)Application.Current.FindResource(
        IsBlockedByIp ? "Danger" : IsUserLocked ? "Accent" : "Border");

    public Brush MetricsBrush => (Brush)Application.Current.FindResource(
        IsBlockedByIp ? "Danger" : "Muted");

    internal void RefreshTheme()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Edge)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MetricsBrush)));
    }
}

/// <summary>Строка запрещённой стратегии для вкладки «Запреты».</summary>
public sealed record OrchestraBanRow
{
    public required string Pool { get; init; }
    public required string Host { get; init; }
    public required string PoolLabel { get; init; }
    public required string StrategyId { get; init; }
    public required string StrategyLine { get; init; }
}

/// <summary>Строка живого события оркестратора.</summary>
public sealed record OrchestraEventRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public required string Time { get; init; }
    public required string Badge { get; init; }
    public required string Text { get; init; }
    public required string ToneKey { get; init; }
    public string Pool { get; init; } = string.Empty;
    public string Host { get; init; } = string.Empty;
    public string Strategy { get; init; } = string.Empty;
    public bool IsImportant { get; init; }

    public Brush Accent => (Brush)Application.Current.FindResource(ToneKey);

    internal void RefreshTheme() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Accent)));
}

/// <summary>Один двухминутный столбик активности для графика последнего часа.</summary>
public sealed record OrchestraBarRow(double OpenedHeight, double FailedHeight, string Tooltip);

/// <summary>Компактная строка для блоков «Часто открываете» / «С проблемами».</summary>
public sealed record OrchestraSessionSiteRow(string LeftText, string RightText, string ToneKey) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public Brush ToneBrush => (Brush)Application.Current.FindResource(ToneKey);

    internal void RefreshTheme() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToneBrush)));
}

public partial class DesyncView
{
    private const int OrchestraMaxVisibleHosts = 200;
    private const double OrchestraParamsSideBySide = 760;
    private const double OrchestraKpiWide = 720;

    private readonly DispatcherTimer _orchTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _orchVisible;
    private bool _orchOnScreen;
    private bool _orchRefreshing;
    private int _orchActiveTab; // 0=Сайты, 1=Запреты, 2=Обзор и лента, 3=Настройки
    private bool? _lastOrchParamsSide;
    private bool? _lastOrchKpiWide;
    private string _orchPoolFilter = string.Empty;
    private IReadOnlyList<OrchestraHostEntry> _orchHosts = [];
    private IReadOnlyList<OrchestraBanEntry> _orchBans = [];
    private IReadOnlyList<OrchestraEvent> _orchRawEvents = [];
    private IReadOnlyList<OrchestraBlockedHost> _orchBlocked = [];
    private IReadOnlyDictionary<(string Pool, string Host), IReadOnlyList<string>> _orchSiteApps =
        new Dictionary<(string, string), IReadOnlyList<string>>();
    private IReadOnlyList<OrchestraRedirectPair> _orchRedirects = [];
    private OrchestraKnowledgeCopy? _orchLastBackup;
    private OrchestraHomeSummary? _orchHomeSummary;
    private IReadOnlyList<OrchestraHostRow> _orchShownRows = [];
    private IReadOnlyList<OrchestraEventRow> _orchShownEvents = [];
    private IReadOnlyList<OrchestraSessionSiteRow> _orchShownSessionSites = [];
    private bool _orchHasTunnelExit;

    private void InitializeOrchestra()
    {
        _orchTimer.Tick += (_, _) => _ = RefreshOrchestraAsync(onlyLive: _orchActiveTab == 2);

        OnScreen.Watch(this, seen =>
        {
            _orchOnScreen = seen;
            UpdateOrchestraTimer();
            if (seen && _orchVisible)
                _ = RefreshOrchestraAsync(onlyLive: false);
        });
    }

    private void DetachOrchestra()
    {
        _orchOnScreen = false;
        _orchTimer.Stop();
    }

    private void UpdateOrchestraTimer()
    {
        if (_orchOnScreen && _orchVisible && IsLoaded)
            _orchTimer.Start();
        else
            _orchTimer.Stop();
    }

    private void RefreshOrchestraTheme()
    {
        foreach (var row in _orchShownRows)
            row.RefreshTheme();

        foreach (var ev in _orchShownEvents)
            ev.RefreshTheme();

        foreach (var s in _orchShownSessionSites)
            s.RefreshTheme();
    }

    /// <summary>Синхронизирует режим («Пресет» / «Оркестратор») и переключатели с настройками.</summary>
    internal void SyncOrchestraView(AppSettings settings)
    {
        bool orch = settings.DesyncEngine == DesyncEngineMode.Orchestra && settings.OrchestraSupported;
        _orchVisible = orch;
        _orchHasTunnelExit = settings.HasTunnelExit || settings.Engines.Tunnel;

        ModePresetRadio.IsChecked = !orch;
        ModeOrchestraRadio.IsChecked = orch;
        ModeOrchestraRadio.IsEnabled = settings.OrchestraSupported;

        OrchestraPanel.Visibility = orch ? Visibility.Visible : Visibility.Collapsed;
        PresetPanel.Visibility = orch ? Visibility.Collapsed : Visibility.Visible;
        OpenPresetsFolderButton.Visibility = orch ? Visibility.Collapsed : Visibility.Visible;

        OrchDirectSwitch.IsChecked = settings.OrchestraDirectBypass;
        OrchWindowSwitch.IsChecked = settings.OrchestraWindowRestore;
        OrchMediaUdpSwitch.IsChecked = settings.OrchestraPinMediaUdp;
        OrchGameUdpSwitch.IsChecked = settings.OrchestraGameUdp;
        OrchRedirectSwitch.IsChecked = settings.OrchestraRedirectClosedIps;

        OrchLockSuccessesBox.Text = OrchestraDefaults.ClampLockSuccesses(settings.OrchestraLockSuccesses).ToString(CultureInfo.InvariantCulture);
        OrchUnlockFailsBox.Text = OrchestraDefaults.ClampUnlockFails(settings.OrchestraUnlockFails).ToString(CultureInfo.InvariantCulture);

        OrchProgsAll.IsChecked = settings.OrchestraProgramsMode == OrchestraProgramsMode.All;
        OrchProgsOnly.IsChecked = settings.OrchestraProgramsMode == OrchestraProgramsMode.Only;
        OrchProgsSkip.IsChecked = settings.OrchestraProgramsMode == OrchestraProgramsMode.Skip;
        OrchProgsBox.Text = string.Join(Environment.NewLine, OrchestraDefaults.NormalizeProgramNames(settings.OrchestraPrograms));

        UpdateOrchestraTimer();

        if (orch)
            _ = RefreshOrchestraAsync(onlyLive: false);
    }

    private void OnEngineModeClick(object sender, RoutedEventArgs e)
    {
        var wantOrchestra = ReferenceEquals(sender, ModeOrchestraRadio);

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var target = wantOrchestra ? DesyncEngineMode.Orchestra : DesyncEngineMode.Preset;

            if (settings.DesyncEngine == target)
                return;

            var next = settings with { DesyncEngine = target };
            next.Save(AppSettings.DefaultPath);

            SyncOrchestraView(next);
            Journal.Write("десинк", $"движок десинка: {OrchestraDefaults.Word(target)}");

            if (wantOrchestra)
            {
                OrchestraStatus.Text = next.Engines.DesyncRuns
                    ? "Включён оркестратор. Применится после перезапуска движков."
                    : "Оркестратор выбран, но в текущем режиме десинк выключен — включите «Десинк» или «Гибрид» на «Главной».";
            }
            else
            {
                Status.Text = $"Включён режим пресета («{next.DescribePreset()}»). Применится после перезапуска движков.";
            }

            this.Offer(wantOrchestra ? "Включён оркестратор десинка" : $"Включён пресет «{next.DescribePreset()}»");
        }
        catch (Exception ex)
        {
            var msg = "Не удалось записать выбор: " + ex.GetBaseException().Message;
            if (wantOrchestra) OrchestraStatus.Text = msg;
            else Status.Text = msg;
        }
    }

    private void OnOrchestraSaveRules(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(OrchLockSuccessesBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int lockSucc)
            || lockSucc is < 1 or > 10)
        {
            OrchestraStatus.Text = "Число успехов для закрепления должно быть целым от 1 до 10.";
            return;
        }

        if (!int.TryParse(OrchUnlockFailsBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int unlockFails)
            || unlockFails is < 1 or > 10)
        {
            OrchestraStatus.Text = "Число неудач для снятия закрепления должно быть целым от 1 до 10.";
            return;
        }

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings with
            {
                OrchestraLockSuccesses = lockSucc,
                OrchestraUnlockFails = unlockFails,
            };
            next.Save(AppSettings.DefaultPath);
            Journal.Write("оркестратор", $"правила закрепления: {lockSucc} успехов / {unlockFails} неудач");
            OrchestraStatus.Text = $"Правила закрепления сохранены ({lockSucc} усп. / {unlockFails} неуд.). Действуют со следующего запуска движков.";
            this.Offer("Изменены правила закрепления оркестратора");
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось сохранить правила: " + ex.GetBaseException().Message;
        }
    }

    private void OnOrchestraSavePrograms(object sender, RoutedEventArgs e)
    {
        var mode = OrchProgsOnly.IsChecked == true
            ? OrchestraProgramsMode.Only
            : OrchProgsSkip.IsChecked == true
                ? OrchestraProgramsMode.Skip
                : OrchestraProgramsMode.All;
        var programs = OrchestraDefaults.NormalizeProgramNames(OrchProgsBox.Text);

        if (mode != OrchestraProgramsMode.All && programs.Count == 0)
        {
            OrchestraStatus.Text = "Впишите хотя бы одну программу (например steam.exe) либо выберите «Все программы».";
            return;
        }

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings with
            {
                OrchestraProgramsMode = mode,
                OrchestraPrograms = programs.Count > 0 ? programs : null,
            };
            next.Save(AppSettings.DefaultPath);
            OrchProgsBox.Text = string.Join(Environment.NewLine, programs);
            Journal.Write("оркестратор", $"правило программ: {OrchestraDefaults.ProgramsModeWord(mode)} ({programs.Count})");
            OrchestraStatus.Text = $"Правило программ сохранено ({OrchestraDefaults.ProgramsModeWord(mode)}). Действует со следующего запуска движков.";
            this.Offer("Изменено правило программ оркестратора");
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось сохранить правило программ: " + ex.GetBaseException().Message;
        }
    }

    private void OnOrchestraDirectToggle(object sender, RoutedEventArgs e) =>
        ToggleOrchestraBool(
            s => s with { OrchestraDirectBypass = !s.OrchestraDirectBypass },
            s => s.OrchestraDirectBypass,
            OrchDirectSwitch,
            "Прямой обход загрузок (WN_DIRECT) включён",
            "Прямой обход загрузок (WN_DIRECT) выключен",
            "WN_DIRECT включён",
            "WN_DIRECT выключен");

    private void OnOrchestraWindowToggle(object sender, RoutedEventArgs e) =>
        ToggleOrchestraBool(
            s => s with { OrchestraWindowRestore = !s.OrchestraWindowRestore },
            s => s.OrchestraWindowRestore,
            OrchWindowSwitch,
            "Возврат TCP-окна (WN_WINDOW) включён",
            "Возврат TCP-окна (WN_WINDOW) выключен",
            "WN_WINDOW включён",
            "WN_WINDOW выключен");

    private void OnOrchestraMediaUdpToggle(object sender, RoutedEventArgs e) =>
        ToggleOrchestraBool(
            s => s with { OrchestraPinMediaUdp = !s.OrchestraPinMediaUdp },
            s => s.OrchestraPinMediaUdp,
            OrchMediaUdpSwitch,
            "Быстрый старт YouTube QUIC и голоса Discord включён",
            "Быстрый старт YouTube QUIC и голоса Discord выключен — голос и QUIC подберёт сам оркестратор",
            "Быстрый QUIC/голос оркестратора включён",
            "Быстрый QUIC/голос оркестратора выключен");

    private void OnOrchestraGameUdpToggle(object sender, RoutedEventArgs e) =>
        ToggleOrchestraBool(
            s => s with { OrchestraGameUdp = !s.OrchestraGameUdp },
            s => s.OrchestraGameUdp,
            OrchGameUdpSwitch,
            "Игровой UDP, WireGuard и прочий TCP включены",
            "Игровой UDP, WireGuard и прочий TCP выключены",
            "Игровой UDP оркестратора включён",
            "Игровой UDP оркестратора выключен");

    private void OnOrchestraRedirectToggle(object sender, RoutedEventArgs e) =>
        ToggleOrchestraBool(
            s => s with { OrchestraRedirectClosedIps = !s.OrchestraRedirectClosedIps },
            s => s.OrchestraRedirectClosedIps,
            OrchRedirectSwitch,
            "Автоподмена закрытых IP (WN_REDIRECT) включена",
            "Автоподмена закрытых IP (WN_REDIRECT) выключена",
            "WN_REDIRECT включён",
            "WN_REDIRECT выключен");

    private void ToggleOrchestraBool(
        Func<AppSettings, AppSettings> mutate,
        Func<AppSettings, bool> read,
        System.Windows.Controls.Primitives.ToggleButton toggle,
        string onStatus,
        string offStatus,
        string onOffer,
        string offOffer)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = mutate(settings);
            next.Save(AppSettings.DefaultPath);
            bool val = read(next);
            toggle.IsChecked = val;
            OrchestraStatus.Text = (val ? onStatus : offStatus) + ". Действует со следующего запуска движков.";
            this.Offer(val ? onOffer : offOffer);
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    private void OnOrchestraKpiSize(object sender, SizeChangedEventArgs e)
    {
        bool wide = OrchKpiGrid.ActualWidth >= OrchestraKpiWide;
        if (_lastOrchKpiWide == wide)
            return;

        _lastOrchKpiWide = wide;
        OrchKpiGrid.Columns = wide ? 4 : 2;
        OrchKpiGrid.Rows = wide ? 1 : 2;
    }

    private void OnOrchestraParamsSize(object sender, SizeChangedEventArgs e)
    {
        bool side = OrchestraParamsGrid.ActualWidth >= OrchestraParamsSideBySide;
        if (_lastOrchParamsSide == side)
            return;

        _lastOrchParamsSide = side;

        Grid.SetRow(OrchDirectTile, 0);
        Grid.SetColumn(OrchDirectTile, 0);
        Grid.SetColumnSpan(OrchDirectTile, side ? 1 : 3);

        Grid.SetRow(OrchWindowTile, side ? 0 : 1);
        Grid.SetColumn(OrchWindowTile, side ? 2 : 0);
        Grid.SetColumnSpan(OrchWindowTile, side ? 1 : 3);
        OrchWindowTile.Margin = new Thickness(0, side ? 0 : 12, 0, 0);

        Grid.SetRow(OrchMediaUdpTile, side ? 1 : 2);
        Grid.SetColumn(OrchMediaUdpTile, 0);
        Grid.SetColumnSpan(OrchMediaUdpTile, side ? 1 : 3);
        OrchMediaUdpTile.Margin = new Thickness(0, 12, 0, 0);

        Grid.SetRow(OrchGameUdpTile, side ? 1 : 3);
        Grid.SetColumn(OrchGameUdpTile, side ? 2 : 0);
        Grid.SetColumnSpan(OrchGameUdpTile, side ? 1 : 3);
        OrchGameUdpTile.Margin = new Thickness(0, 12, 0, 0);

        Grid.SetRow(OrchRedirectTile, side ? 2 : 4);
        Grid.SetColumn(OrchRedirectTile, 0);
        Grid.SetColumnSpan(OrchRedirectTile, side ? 1 : 3);
        OrchRedirectTile.Margin = new Thickness(0, 12, 0, 0);
    }

    private void OnOrchestraRefresh(object sender, RoutedEventArgs e) =>
        _ = RefreshOrchestraAsync(onlyLive: false);

    private void OnOrchestraSubTabClick(object sender, RoutedEventArgs e)
    {
        _orchActiveTab = ReferenceEquals(sender, OrchTabBans) ? 1
            : ReferenceEquals(sender, OrchTabEvents) ? 2
            : ReferenceEquals(sender, OrchTabSettings) ? 3
            : 0;

        OrchestraHostsTab.Visibility = _orchActiveTab == 0 ? Visibility.Visible : Visibility.Collapsed;
        OrchestraBansTab.Visibility = _orchActiveTab == 1 ? Visibility.Visible : Visibility.Collapsed;
        OrchestraEventsTab.Visibility = _orchActiveTab == 2 ? Visibility.Visible : Visibility.Collapsed;
        OrchestraSettingsTab.Visibility = _orchActiveTab == 3 ? Visibility.Visible : Visibility.Collapsed;

        bool showSearch = _orchActiveTab is 0 or 2;
        OrchestraHostSearch.Visibility = showSearch ? Visibility.Visible : Visibility.Collapsed;
        Hint.SetText(OrchestraHostSearch, _orchActiveTab == 2 ? "Фильтр событий по сайту или стратегии…" : "Поиск сайта или стратегии…");

        if (_orchActiveTab == 0)
            RedrawOrchestraHosts();
        else if (_orchActiveTab == 1)
            RedrawOrchestraBans();
        else if (_orchActiveTab == 2)
            RedrawOrchestraEvents();

        _ = RefreshOrchestraAsync(onlyLive: _orchActiveTab == 2);
    }

    private void OnOrchestraPoolFilter(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag })
        {
            _orchPoolFilter = tag;
            RedrawOrchestraHosts();
        }
    }

    private void OnOrchestraHostSearch(object sender, TextChangedEventArgs e)
    {
        if (_orchActiveTab == 0)
            RedrawOrchestraHosts();
        else if (_orchActiveTab == 2)
            RedrawOrchestraEvents();
    }

    private void OnOrchestraFeedFilterChanged(object sender, RoutedEventArgs e) =>
        RedrawOrchestraEvents();

    private void OnOrchestraCopyFeed(object sender, RoutedEventArgs e)
    {
        if (_orchShownEvents.Count == 0)
        {
            OrchestraStatus.Text = "Лента событий пуста — копировать нечего.";
            return;
        }

        try
        {
            var text = string.Join(Environment.NewLine, _orchShownEvents.Select(r => $"{r.Time} [{r.Badge}] {r.Text}"));
            Clipboard.SetText(text);
            OrchestraStatus.Text = $"Скопировано строк ленты: {_orchShownEvents.Count}.";
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось скопировать в буфер: " + ex.GetBaseException().Message;
        }
    }

    private async void OnOrchestraHomeCheck(object sender, RoutedEventArgs e)
    {
        var query = OrchHomeCheckBox.Text.Trim();
        if (query.Length == 0)
        {
            OrchHomeCheckResult.Text = "Введите адрес сайта или IP для проверки.";
            OrchHomeCheckResult.Visibility = Visibility.Visible;
            return;
        }

        OrchHomeCheckButton.IsEnabled = false;
        OrchHomeCheckResult.Text = "Проверяю…";
        OrchHomeCheckResult.Visibility = Visibility.Visible;

        try
        {
            var results = await Task.Run(async () =>
            {
                var path = OrchestraHomeNetworks.ResolvePath();
                var set = OrchestraHomeNetworks.Load(path);
                return await set.CheckAsync(query).ConfigureAwait(false);
            });

            if (!IsLoaded)
                return;

            OrchHomeCheckResult.Text = results.Count == 0
                ? $"Не удалось разрешить «{query}»."
                : string.Join(Environment.NewLine, results.Select(r =>
                    $"{r.Address} — {(r.IsHome ? "в списке российских сетей (сначала без обхода)" : "вне российских сетей (обычный подбор)")}"));
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                OrchHomeCheckResult.Text = "Ошибка проверки: " + ex.GetBaseException().Message;
        }
        finally
        {
            if (IsLoaded)
                OrchHomeCheckButton.IsEnabled = true;
        }
    }

    private async Task RefreshOrchestraAsync(bool onlyLive)
    {
        if (_orchRefreshing)
            return;

        _orchRefreshing = true;

        try
        {
            var data = await Task.Run(() =>
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                var state = SupervisorState.Load(SupervisorState.DefaultPath);
                var winwsSvc = state?.Services.FirstOrDefault(s => s.Name == "winws2");
                bool running = state is not null && state.IsSupervisorAlive()
                    && winwsSvc is { Health: ServiceHealth.Healthy or ServiceHealth.Degraded };
                string? startError = !running && !string.IsNullOrWhiteSpace(winwsSvc?.LastError)
                    ? winwsSvc.LastError
                    : null;

                var summary = OrchestraStore.ReadSummary();
                var live = OrchestraLiveStatus.Load();
                var events = OrchestraPipeListener.ReadRecentEvents(200);
                var blocked = OrchestraPipeListener.ReadBlockedHosts();

                IReadOnlyList<OrchestraHostEntry>? hosts = null;
                IReadOnlyList<OrchestraBanEntry>? bans = null;
                IReadOnlyDictionary<(string Pool, string Host), IReadOnlyList<string>>? siteApps = null;
                IReadOnlyList<OrchestraRedirectPair>? redirects = null;
                OrchestraKnowledgeCopy? backup = null;
                OrchestraHomeSummary? homeSummary = null;

                if (!onlyLive)
                {
                    hosts = OrchestraStore.ReadHosts();
                    bans = OrchestraStore.ReadUserBlocks();
                    siteApps = OrchestraSiteApps.ReadAll();
                    redirects = OrchestraRedirects.ReadActive();
                    backup = OrchestraStore.GetLastBackup();
                    homeSummary = _orchHomeSummary ?? OrchestraHomeNetworks.ReadSummary(OrchestraHomeNetworks.ResolvePath());
                }

                return (settings, running, startError, summary, live, events, blocked, hosts, bans, siteApps, redirects, backup, homeSummary);
            });

            if (!IsLoaded)
                return;

            _orchHasTunnelExit = data.settings.HasTunnelExit || data.settings.Engines.Tunnel;
            _orchBlocked = data.blocked;
            _orchRawEvents = data.events;

            if (data.hosts is not null) _orchHosts = data.hosts;
            if (data.bans is not null) _orchBans = data.bans;
            if (data.siteApps is not null) _orchSiteApps = data.siteApps;
            if (data.redirects is not null) _orchRedirects = data.redirects;
            if (!onlyLive) _orchLastBackup = data.backup;
            if (data.homeSummary is not null) _orchHomeSummary = data.homeSummary;

            RenderOrchestraSummary(data.settings, data.running, data.startError, data.summary, data.live, data.blocked.Count);
            RenderOrchestraSession(data.live);
            RedrawOrchestraEvents();

            if (!onlyLive)
            {
                RedrawOrchestraHosts();
                RedrawOrchestraBans();
                RenderOrchestraSettingsMeta();
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                OrchestraStatus.Text = "Не удалось прочитать базу оркестратора: " + ex.GetBaseException().Message;
        }
        finally
        {
            _orchRefreshing = false;
        }
    }

    private void RenderOrchestraSummary(
        AppSettings settings,
        bool winwsRunning,
        string? startError,
        OrchestraSummary summary,
        OrchestraLiveStatus? live,
        int blockedCount)
    {
        bool activeRun = winwsRunning && settings.OrchestraActive;
        var status = NetZapret.Zapret.Orchestra.OrchestraStatus.Evaluate(new OrchestraStatusFacts
        {
            Running = activeRun,
            DesyncDisabledByMode = !settings.Engines.DesyncRuns,
            StartError = startError,
            EventsTotal = live?.EventsTotal ?? 0,
            Successes = live?.Successes ?? 0,
            Failures = live?.Failures ?? 0,
            LocksSession = live?.LocksSession ?? 0,
            LockedSites = summary.LockedHosts,
            LastDpiChangeAt = live?.LastDpiChangeAt,
            LastUnlockAt = live?.LastUnlockAt,
            ActiveTunnel = live?.ActiveTunnel,
            ProviderDownSince = activeRun ? live?.ProviderDownSince : null,
            ProviderPage = activeRun ? live?.ProviderPage : null,
        });

        OrchestraStateText.Text = status.Title;
        OrchestraStateText.SetResourceReference(TextBlock.ForegroundProperty, status.ToneKey);
        OrchestraStateBadge.SetResourceReference(Border.BorderBrushProperty, status.ToneKey == "Muted" ? "Border" : status.ToneKey);
        OrchestraStatusDetail.Text = status.Detail;

        var summaryLine = $"Изучено: {summary.TotalHosts} · Закреплено: {summary.LockedHosts}";
        if (summary.UserLockedHosts > 0)
            summaryLine += $" (вручную: {summary.UserLockedHosts})";
        if (summary.UserBlockedCount > 0)
            summaryLine += $" · Запрещено: {summary.UserBlockedCount}";
        if (blockedCount > 0)
            summaryLine += $" · Блок по IP: {blockedCount}";
        if (_orchRedirects.Count > 0)
            summaryLine += $" · Подмен IP: {_orchRedirects.Count}";

        OrchestraSummaryText.Text = summaryLine;

        if (summary.LastRun is { } run && (run.Chooses > 0 || run.Locks > 0))
        {
            OrchestraLastRunText.Text = $"Последний сеанс: выборов {run.Chooses}, успехов {run.Successes}, промахов {run.Fails}, закреплений {run.Locks}"
                + (run.DpiChanges > 0 ? $", смен DPI {run.DpiChanges}" : string.Empty);
            OrchestraLastRunText.Visibility = Visibility.Visible;
        }
        else
        {
            OrchestraLastRunText.Visibility = Visibility.Collapsed;
        }

        // 4 KPI-плитки (как в Zapret GUI ui_page.py).
        var session = live?.Session;
        bool hasSessionTotals = session is not null && session.Opened + session.Failed > 0;
        OrchKpiShareValue.Text = hasSessionTotals ? $"{session!.SuccessPercent} %" : "—";
        OrchKpiShareValue.SetResourceReference(TextBlock.ForegroundProperty,
            !hasSessionTotals ? "Muted" : session!.SuccessPercent >= 80 ? "Accent" : session.SuccessPercent >= 50 ? "Warn" : "Danger");

        OrchKpiAnswerValue.Text = session is { MedianAnswerMs: > 0 }
            ? (session.MedianAnswerMs < 1000 ? $"{session.MedianAnswerMs} мс" : $"{session.MedianAnswerMs / 1000.0:0.0} с")
            : "—";

        OrchKpiSitesValue.Text = summary.TotalHosts.ToString(CultureInfo.InvariantCulture);
        OrchKpiSitesCaption.Text = summary.LockedHosts > 0
            ? $"сайтов знает · {summary.LockedHosts} закр."
            : "сайтов знает";

        string provState = activeRun ? (live?.ProviderState ?? string.Empty) : string.Empty;
        OrchKpiProviderValue.Text = provState switch
        {
            "bad" => "сбой",
            "good" => "в порядке",
            _ => activeRun ? "наблюдает" : "нет данных",
        };
        OrchKpiProviderValue.SetResourceReference(TextBlock.ForegroundProperty, provState switch
        {
            "bad" => "Danger",
            "good" => "Accent",
            _ => "Muted",
        });

        OrchPoolBlocked.Content = blockedCount > 0 ? $"Блок по IP ({blockedCount})" : "Блок по IP";
        OrchTabBans.Content = _orchBans.Count > 0 ? $"Запреты ({_orchBans.Count})" : "Запреты";
    }

    private void RenderOrchestraSession(OrchestraLiveStatus? live)
    {
        var session = live?.Session;
        if (session is null || session.Bars.Count == 0)
        {
            OrchSessionMeta.Text = "нет данных за запуск";
            OrchSessionBars.ItemsSource = Enumerable.Repeat(new OrchestraBarRow(0, 0, "Нет соединений"), 30).ToList();
            OrchSessionListsGrid.Visibility = Visibility.Collapsed;
            return;
        }

        OrchSessionMeta.Text = $"успехов {session.Opened} · неудач {session.Failed} · с обходом {session.Bypassed} из {session.Sites}";

        int maxTotal = Math.Max(1, session.Bars.Max(b => b.Opened + b.Failed));
        var bars = new List<OrchestraBarRow>(session.Bars.Count);
        foreach (var b in session.Bars)
        {
            int total = b.Opened + b.Failed;
            double totalHeight = total == 0 ? 0 : Math.Max(4, 38.0 * total / maxTotal);
            double openedH = total == 0 ? 0 : Math.Round(totalHeight * b.Opened / total, 1);
            double failedH = total == 0 ? 0 : Math.Round(totalHeight - openedH, 1);
            var localTime = DateTimeOffset.FromUnixTimeSeconds(b.StartUnixSeconds).ToLocalTime().ToString("HH:mm");
            bars.Add(new OrchestraBarRow(openedH, failedH, $"{localTime} — успехов {b.Opened}, неудач {b.Failed}"));
        }
        OrchSessionBars.ItemsSource = bars;

        var favRows = session.Favourites.Select(s => new OrchestraSessionSiteRow(
            LeftText: string.IsNullOrEmpty(s.App) ? s.Host : $"{s.Host} ({s.App})",
            RightText: s.LatencyMs > 0 ? $"{s.Count}× · {s.LatencyMs} мс" : $"{s.Count}×",
            ToneKey: s.UsesBypass ? "Accent" : "Muted")).ToList();

        var badRows = session.Troubled.Select(s => new OrchestraSessionSiteRow(
            LeftText: string.IsNullOrEmpty(s.App) ? s.Host : $"{s.Host} ({s.App})",
            RightText: $"{s.ShortReason} ({s.Count}×)",
            ToneKey: "Danger")).ToList();

        _orchShownSessionSites = favRows.Concat(badRows).ToList();
        OrchFavouritesList.ItemsSource = favRows;
        OrchTroubledList.ItemsSource = badRows;
        OrchSessionListsGrid.Visibility = favRows.Count > 0 || badRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderOrchestraSettingsMeta()
    {
        if (_orchHomeSummary is { Found: true } hs)
        {
            var upd = string.IsNullOrWhiteSpace(hs.Updated) ? string.Empty : $" · обновлён {hs.Updated}";
            OrchHomeSummaryText.Text = $"В списке: IPv4 {hs.IPv4Count}, IPv6 {hs.IPv6Count}{upd}. Сайты в этих сетях оркестратор сначала пробует без обхода (pass).";
        }
        else
        {
            OrchHomeSummaryText.Text = "Файл ipset-ru-white.txt не найден — российские сайты будут обучаться на общих основаниях.";
        }

        if (_orchLastBackup is { } copy)
        {
            OrchBackupText.Text = $"Прежние знания сохранены: {copy.SummaryText}";
            OrchBackupPanel.Visibility = Visibility.Visible;
        }
        else
        {
            OrchBackupPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void RedrawOrchestraHosts()
    {
        var needle = _orchActiveTab == 0 ? OrchestraHostSearch.Text.Trim() : string.Empty;
        bool blockedOnly = string.Equals(_orchPoolFilter, "__blocked__", StringComparison.Ordinal);

        var blockedByHost = _orchBlocked.ToDictionary(b => b.Host, StringComparer.OrdinalIgnoreCase);
        var redirectByHost = _orchRedirects
            .Where(r => !string.IsNullOrWhiteSpace(r.Host))
            .GroupBy(r => r.Host!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var rows = new List<OrchestraHostRow>();

        if (blockedOnly)
        {
            foreach (var b in _orchBlocked)
            {
                if (needle.Length > 0 && !b.Host.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    continue;

                var redirectText = !string.IsNullOrWhiteSpace(b.RedirectGoodIp)
                    ? $"→ {b.RedirectGoodIp}"
                    : redirectByHost.TryGetValue(b.Host, out var rd) ? $"→ {rd.GoodIp}" : string.Empty;

                rows.Add(new OrchestraHostRow
                {
                    Pool = string.IsNullOrEmpty(b.Pool) ? OrchestraCatalog.PoolTls : b.Pool,
                    Host = b.Host,
                    PoolLabel = string.IsNullOrEmpty(b.Pool) ? "IP" : OrchestraCatalog.PoolShortTitle(b.Pool),
                    IsBlockedByIp = true,
                    StrategyLine = b.Verdict == "tls_silent"
                        ? "TLS к адресу режут целиком — нужен VPN или другой адрес"
                        : "Десинк не помогает — возможна блокировка по IP-адресу",
                    MetricsLine = $"Зафиксировано {b.Count}× · IP {b.Ip ?? "?"} · {b.LastSeen.ToLocalTime():HH:mm:ss}",
                    RedirectLine = redirectText,
                    CanSendToVpn = true,
                });
            }
        }
        else
        {
            var seenBlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var h in _orchHosts)
            {
                if (_orchPoolFilter.Length > 0 && !string.Equals(h.Pool, _orchPoolFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                var stratTitle = h.LockedStrategy is not null
                    ? OrchestraCatalog.StrategyTitle(h.Pool, h.LockedStrategy)
                    : "Идёт обучение (стратегия ещё не закреплена)";

                _orchSiteApps.TryGetValue((h.Pool.ToLowerInvariant(), h.Host.ToLowerInvariant()), out var apps);
                var appsLine = apps is { Count: > 0 } ? string.Join(", ", apps.Take(3)) : string.Empty;

                if (needle.Length > 0
                    && !h.Host.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    && !(h.LockedStrategy?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true)
                    && !stratTitle.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    && !appsLine.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isBlocked = blockedByHost.TryGetValue(h.Host, out var blk);
                if (isBlocked)
                    seenBlocked.Add(h.Host);

                var redirectText = redirectByHost.TryGetValue(h.Host, out var rd)
                    ? $"→ {rd.GoodIp}"
                    : string.Empty;

                var metrics = new List<string>();
                if (h.Ok > 0 || h.Fail > 0)
                {
                    var pct = h.SuccessRatePercent is { } p ? $" ({p:0.#}%)" : string.Empty;
                    metrics.Add($"успехов {h.Ok:0.#}, промахов {h.Fail:0.#}{pct}");
                }
                if (h.LatencyMs is { } ms)
                    metrics.Add($"{ms:0} мс");
                if (h.SpeedKbs is { } kbs)
                    metrics.Add(kbs >= 1024 ? $"{kbs / 1024.0:0.0} МБ/с" : $"{kbs:0} КБ/с");
                if (h.BlockedStrategies.Count > 0)
                    metrics.Add($"запрещено стратегий: {h.BlockedStrategies.Count}");
                if (isBlocked)
                    metrics.Add($"блок по IP ({blk!.Ip ?? "?"})");

                rows.Add(new OrchestraHostRow
                {
                    Pool = h.Pool,
                    Host = h.Host,
                    PoolLabel = OrchestraCatalog.PoolShortTitle(h.Pool),
                    LockedStrategy = h.LockedStrategy,
                    IsUserLocked = h.IsUserLocked,
                    IsBlockedByIp = isBlocked,
                    StrategyLine = h.LockedStrategy is not null ? $"{stratTitle} ({h.LockedStrategy})" : stratTitle,
                    MetricsLine = string.Join(" · ", metrics),
                    AppsLine = appsLine,
                    RedirectLine = redirectText,
                    BannedStrategies = h.BlockedStrategies,
                    CanSendToVpn = isBlocked || _orchHasTunnelExit,
                });
            }

            if (_orchPoolFilter.Length == 0)
            {
                foreach (var b in _orchBlocked)
                {
                    if (seenBlocked.Contains(b.Host))
                        continue;
                    if (needle.Length > 0 && !b.Host.Contains(needle, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var redirectText = !string.IsNullOrWhiteSpace(b.RedirectGoodIp)
                        ? $"→ {b.RedirectGoodIp}"
                        : redirectByHost.TryGetValue(b.Host, out var rd) ? $"→ {rd.GoodIp}" : string.Empty;

                    rows.Insert(0, new OrchestraHostRow
                    {
                        Pool = string.IsNullOrEmpty(b.Pool) ? OrchestraCatalog.PoolTls : b.Pool,
                        Host = b.Host,
                        PoolLabel = string.IsNullOrEmpty(b.Pool) ? "IP" : OrchestraCatalog.PoolShortTitle(b.Pool),
                        IsBlockedByIp = true,
                        StrategyLine = "Возможна блокировка по IP-адресу — нужен VPN",
                        MetricsLine = $"Зафиксировано {b.Count}× · IP {b.Ip ?? "?"}",
                        RedirectLine = redirectText,
                        CanSendToVpn = true,
                    });
                }
            }
        }

        int total = rows.Count;
        var visible = total > OrchestraMaxVisibleHosts ? rows.Take(OrchestraMaxVisibleHosts).ToList() : rows;

        _orchShownRows = visible;
        OrchestraHostsList.ItemsSource = visible;
        OrchestraHostsEmpty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        OrchestraHostsEmpty.Text = _orchHosts.Count == 0 && _orchBlocked.Count == 0
            ? "База обучения пока пуста. Запустите движки в режиме оркестратора и откройте нужные сайты — стратегии подберутся автоматически."
            : "По фильтру ничего не нашлось.";

        if (total > OrchestraMaxVisibleHosts)
        {
            OrchestraHostsTruncated.Text = $"Показаны первые {OrchestraMaxVisibleHosts} из {total}. Уточните фильтром или поиском.";
            OrchestraHostsTruncated.Visibility = Visibility.Visible;
        }
        else
        {
            OrchestraHostsTruncated.Visibility = Visibility.Collapsed;
        }
    }

    private void RedrawOrchestraBans()
    {
        var rows = _orchBans.Select(b => new OrchestraBanRow
        {
            Pool = b.Pool,
            Host = b.Host,
            PoolLabel = OrchestraCatalog.PoolShortTitle(b.Pool),
            StrategyId = b.StrategyId,
            StrategyLine = $"{b.StrategyTitle} ({b.StrategyId})",
        }).ToList();

        OrchestraBansList.ItemsSource = rows;
        bool hasAny = rows.Count > 0;
        OrchBansHeader.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
        OrchestraBansEmpty.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
        if (hasAny)
            OrchBansCountText.Text = Ru.Count(rows.Count, "запрещённая стратегия", "запрещённые стратегии", "запрещённых стратегий");
    }

    private void RedrawOrchestraEvents()
    {
        bool onlyImportant = OrchFeedImportant.IsChecked == true;
        var needle = _orchActiveTab == 2 ? OrchestraHostSearch.Text.Trim() : string.Empty;

        var rows = new List<OrchestraEventRow>();
        foreach (var ev in _orchRawEvents)
        {
            if (!ev.IsFeedVisible)
                continue;
            if (onlyImportant && !ev.IsImportant)
                continue;

            var text = ev.Describe();
            if (needle.Length > 0
                && !text.Contains(needle, StringComparison.OrdinalIgnoreCase)
                && !ev.Host.Contains(needle, StringComparison.OrdinalIgnoreCase)
                && !ev.Strategy.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            rows.Add(new OrchestraEventRow
            {
                Time = ev.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
                Badge = ev.Event,
                Text = text,
                Pool = ev.Pool,
                Host = ev.Host,
                Strategy = ev.Strategy,
                IsImportant = ev.IsImportant,
                ToneKey = ev.Severity switch
                {
                    "ok" => "Accent",
                    "danger" => "Danger",
                    "warn" => "Warn",
                    _ => "Muted",
                },
            });
        }

        _orchShownEvents = rows;
        OrchestraEventsList.ItemsSource = rows;
        OrchestraEventsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        OrchestraEventsEmpty.Text = _orchRawEvents.Count == 0
            ? "Живых событий пока нет. Запустите движки в режиме оркестратора — здесь будут появляться решения по сайтам в реальном времени."
            : "Нет событий под текущий фильтр.";
    }

    private void OnOrchestraEventRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: OrchestraEventRow row } anchor || string.IsNullOrWhiteSpace(row.Host))
            return;

        var host = row.Host.EndsWith("#6", StringComparison.Ordinal) ? row.Host[..^2] : row.Host;
        var pool = string.IsNullOrWhiteSpace(row.Pool) ? OrchestraCatalog.PoolTls : row.Pool;

        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };

        if (!string.IsNullOrWhiteSpace(row.Strategy))
        {
            menu.Items.Add(MenuEntry("\uE711", $"Запретить «{OrchestraCatalog.StrategyTitle(pool, row.Strategy)}» для {host}", () =>
            {
                OrchestraStore.AddUserBlock(pool, host, row.Strategy);
                Journal.Write("оркестратор", $"запрещена стратегия {row.Strategy} для [{pool}] {host}");
                OrchestraStatus.Text = $"Стратегия запрещена для {host}. Применится после перезапуска движков.";
                this.Offer($"Запрещена стратегия для {host}");
                _ = RefreshOrchestraAsync(onlyLive: false);
            }));
        }

        menu.Items.Add(MenuEntry("\uE72C", $"Забыть {host} (подобрать заново)", () =>
        {
            OrchestraStore.ForgetHost(pool, host);
            Journal.Write("оркестратор", $"сброшено обучение для [{pool}] {host}");
            OrchestraStatus.Text = $"Обучение сброшено для {host}. Применится после перезапуска движков.";
            this.Offer($"Сброшено обучение для {host}");
            _ = RefreshOrchestraAsync(onlyLive: false);
        }));

        menu.Items.Add(MenuEntry("\uE774", $"Перевести {host} в VPN", () => SendOrchestraHostToVpn(host)));
        menu.Items.Add(MenuEntry("\uE8C8", "Копировать имя сайта", () => TryCopyText(host)));

        menu.IsOpen = true;
        e.Handled = true;
    }

    private void OnOrchestraSendToVpn(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: OrchestraHostRow row })
            return;

        SendOrchestraHostToVpn(row.Host);
    }

    private void SendOrchestraHostToVpn(string host) =>
        AddOrchestraRoute(host, RoutingMode.Proxy, "через VPN");

    private void AddOrchestraDirectRule(string host) =>
        AddOrchestraRoute(host, RoutingMode.Direct, "напрямую (не трогать)");

    private void AddOrchestraRoute(string host, RoutingMode mode, string label)
    {
        try
        {
            var clean = host.EndsWith("#6", StringComparison.Ordinal) ? host[..^2] : host;
            if (DomainInput.Normalize(clean) is not { } normalized)
            {
                OrchestraStatus.Text = $"«{clean}» не похоже на доменное имя.";
                return;
            }

            if (normalized.StartsWith("www.", StringComparison.Ordinal) && normalized.IndexOf('.', 4) > 0)
                normalized = normalized[4..];

            var ruleValue = "*." + normalized;
            var rules = UserRulesFile.Load();
            rules.Set(MatchKind.Domain, ruleValue, mode, recipe: null, prepend: true);
            rules.Save();

            Journal.Write("оркестратор", $"сайт {ruleValue} → {label}");
            OrchestraStatus.Text = $"Правило «{ruleValue} → {label}» добавлено в «Маршруты». Применится после перезапуска движков.";
            this.Offer($"Сайт {normalized}: {label}");
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось добавить правило: " + ex.GetBaseException().Message;
        }
    }

    private void OnOrchestraUnbanClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: OrchestraBanRow row })
            return;

        try
        {
            OrchestraStore.RemoveUserBlock(row.Pool, row.Host, row.StrategyId);
            Journal.Write("оркестратор", $"разрешена стратегия {row.StrategyId} для [{row.Pool}] {row.Host}");
            OrchestraStatus.Text = $"Стратегия «{row.StrategyLine}» снова разрешена для {row.Host}. Применится после перезапуска движков.";
            this.Offer($"Разрешена стратегия для {row.Host}");
            _ = RefreshOrchestraAsync(onlyLive: false);
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось снять запрет: " + ex.GetBaseException().Message;
        }
    }

    private void OnOrchestraClearBans(object sender, RoutedEventArgs e)
    {
        if (_orchBans.Count == 0)
            return;

        if (!ConfirmDialog.Ask(
                this,
                "Снять все запреты?",
                $"Запрещено стратегий: {_orchBans.Count}. Оркестратор снова сможет пробовать их на этих сайтах.\n\nДействует со следующего запуска движков.",
                "Снять все",
                "Отмена",
                ConfirmTone.Danger))
        {
            return;
        }

        try
        {
            int removed = OrchestraStore.ClearAllUserBlocks();
            Journal.Write("оркестратор", $"сняты все запреты ({removed})");
            OrchestraStatus.Text = $"Снято запретов: {removed}. Применится после перезапуска движков.";
            this.Offer("Сняты все запреты оркестратора");
            _ = RefreshOrchestraAsync(onlyLive: false);
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось снять запреты: " + ex.GetBaseException().Message;
        }
    }

    private void OnOrchestraHostMenu(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: OrchestraHostRow row } anchor)
            return;

        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        // Подменю «Закрепить стратегию» со статистикой опробованных стратегий (опробованные сверху).
        var lockSub = new MenuItem { Header = "Закрепить стратегию вручную" };
        var statsById = OrchestraStore.ReadHostStrategies(row.Pool, row.Host)
            .ToDictionary(s => s.StrategyId, StringComparer.OrdinalIgnoreCase);

        var strategies = OrchestraCatalog.ForPool(row.Pool)
            .OrderByDescending(s => statsById.ContainsKey(s.Id))
            .ThenByDescending(s => statsById.TryGetValue(s.Id, out var st) ? st.Ok : -1)
            .ToList();

        foreach (var strategy in strategies)
        {
            var captured = strategy;
            var label = captured.Title;
            if (statsById.TryGetValue(captured.Id, out var st))
            {
                var extra = $"{st.Ok:0.#}/{st.Fail:0.#}";
                if (st.LatencyMs is { } ms)
                    extra += $", {ms:0} мс";
                if (st.IsUserBlocked)
                    extra += ", запрещена";
                label += $"  [{extra}]";
            }

            var item = new MenuItem { Header = label };
            if (string.Equals(row.LockedStrategy, captured.Id, StringComparison.OrdinalIgnoreCase))
            {
                item.Icon = new TextBlock
                {
                    Text = "\uE73E",
                    FontFamily = (FontFamily)FindResource("IconFont"),
                    Foreground = (Brush)FindResource("Accent"),
                };
            }

            item.Click += (_, _) =>
            {
                try
                {
                    OrchestraStore.SetUserLock(row.Pool, row.Host, captured.Id);
                    Journal.Write("оркестратор", $"вручную закреплено [{row.Pool}] {row.Host} → {captured.Id}");
                    OrchestraStatus.Text = $"Закреплено: {row.Host} → {captured.Title}. Применится после перезапуска движков.";
                    this.Offer($"Закреплена стратегия для {row.Host}");
                    _ = RefreshOrchestraAsync(onlyLive: false);
                }
                catch (Exception ex)
                {
                    OrchestraStatus.Text = "Не удалось закрепить: " + ex.GetBaseException().Message;
                }
            };
            lockSub.Items.Add(item);
        }

        if (lockSub.Items.Count > 0)
            menu.Items.Add(lockSub);

        if (row.IsUserLocked || !string.IsNullOrWhiteSpace(row.LockedStrategy))
        {
            menu.Items.Add(MenuEntry("\uE785", "Снять закрепление", () =>
            {
                OrchestraStore.ClearUserLock(row.Pool, row.Host);
                Journal.Write("оркестратор", $"снято закрепление [{row.Pool}] {row.Host}");
                OrchestraStatus.Text = $"Закрепление снято для {row.Host}. Применится после перезапуска движков.";
                this.Offer($"Снято закрепление для {row.Host}");
                _ = RefreshOrchestraAsync(onlyLive: false);
            }));
        }

        if (!string.IsNullOrWhiteSpace(row.LockedStrategy))
        {
            menu.Items.Add(MenuEntry("\uE711", $"Запретить {row.LockedStrategy}", () =>
            {
                OrchestraStore.AddUserBlock(row.Pool, row.Host, row.LockedStrategy!);
                Journal.Write("оркестратор", $"запрещена стратегия {row.LockedStrategy} для [{row.Pool}] {row.Host}");
                OrchestraStatus.Text = $"Стратегия «{OrchestraCatalog.StrategyTitle(row.Pool, row.LockedStrategy)}» запрещена для {row.Host}. Применится после перезапуска движков.";
                this.Offer($"Запрещена стратегия для {row.Host}");
                _ = RefreshOrchestraAsync(onlyLive: false);
            }));
        }

        foreach (var banned in row.BannedStrategies)
        {
            var captured = banned;
            menu.Items.Add(MenuEntry("\uE73E", $"Разрешить {captured}", () =>
            {
                OrchestraStore.RemoveUserBlock(row.Pool, row.Host, captured);
                Journal.Write("оркестратор", $"разрешена стратегия {captured} для [{row.Pool}] {row.Host}");
                OrchestraStatus.Text = $"Стратегия «{captured}» снова разрешена для {row.Host}. Применится после перезапуска движков.";
                this.Offer($"Разрешена стратегия для {row.Host}");
                _ = RefreshOrchestraAsync(onlyLive: false);
            }));
        }

        menu.Items.Add(MenuEntry("\uE72C", "Забыть сайт (подобрать заново)", () =>
        {
            OrchestraStore.ForgetHost(row.Pool, row.Host);
            Journal.Write("оркестратор", $"сброшено обучение для [{row.Pool}] {row.Host}");
            OrchestraStatus.Text = $"Обучение сброшено для {row.Host} (ручные запреты сохранены). Применится после перезапуска движков.";
            this.Offer($"Сброшено обучение для {row.Host}");
            _ = RefreshOrchestraAsync(onlyLive: false);
        }));

        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });

        menu.Items.Add(MenuEntry("\uE730", "Не трогать сайт (Напрямую в «Маршрутах»)", () =>
            AddOrchestraDirectRule(row.Host)));

        menu.Items.Add(MenuEntry("\uE774", "Перевести сайт в VPN (в «Маршруты»)", () =>
            SendOrchestraHostToVpn(row.Host)));

        menu.Items.Add(MenuEntry("\uE8C8", "Копировать имя сайта", () =>
            TryCopyText(row.Host.EndsWith("#6", StringComparison.Ordinal) ? row.Host[..^2] : row.Host)));

        menu.IsOpen = true;
    }

    private void OnOrchestraDbMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor)
            return;

        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        menu.Items.Add(MenuEntry("\uEDE1", "Экспортировать базу знаний…", ExportOrchestraDb));
        menu.Items.Add(MenuEntry("\uE8B5", "Импортировать базу знаний…", ImportOrchestraDb));

        if (_orchLastBackup is { } copy)
            menu.Items.Add(MenuEntry("\uE81C", $"Вернуть прежние знания ({copy.CreatedAt.ToLocalTime():dd.MM HH:mm})…", RestoreOrchestraBackup));

        menu.Items.Add(MenuEntry("\uE838", "Показать файл базы в папке", () =>
        {
            var dbPath = Path.GetFullPath(OrchestraDefaults.DatabasePath);
            var folder = Path.GetDirectoryName(dbPath)!;
            Directory.CreateDirectory(folder);
            _ = Task.Run(() =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = File.Exists(dbPath) ? $"/select,\"{dbPath}\"" : $"\"{folder}\"",
                        UseShellExecute = false,
                    })?.Dispose();
                }
                catch (Exception)
                {
                }
            });
        }));

        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });

        menu.Items.Add(MenuEntry("\uE74D", "Сбросить обучение…", ResetOrchestraDb));

        menu.IsOpen = true;
    }

    private void OnOrchestraExportClick(object sender, RoutedEventArgs e) => ExportOrchestraDb();
    private void OnOrchestraImportClick(object sender, RoutedEventArgs e) => ImportOrchestraDb();
    private void OnOrchestraResetClick(object sender, RoutedEventArgs e) => ResetOrchestraDb();
    private void OnOrchestraRestoreBackup(object sender, RoutedEventArgs e) => RestoreOrchestraBackup();

    private void ExportOrchestraDb()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Экспорт базы знаний оркестратора",
            Filter = "JSON (*.json)|*.json",
            FileName = $"netzapret-orchestra-{DateTime.Now:yyyyMMdd}.json",
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        var snap = OrchestraStore.ExportJson(dialog.FileName);
        OrchestraStatus.Text = $"Экспортировано: ручных закреплений {snap.UserLocks.Count}, авто {snap.HostLocks.Count}, запретов {snap.UserBlocks.Count}.";
    }

    private void ImportOrchestraDb()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Импорт базы знаний оркестратора",
            Filter = "JSON (*.json)|*.json",
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        var (locks, blocks) = OrchestraStore.ImportJson(dialog.FileName);
        Journal.Write("оркестратор", $"импорт базы: закреплений {locks}, запретов {blocks}");
        OrchestraStatus.Text = $"Импортировано: закреплений {locks}, запретов {blocks} (прежние знания сохранены в копии). Применится после перезапуска движков.";
        this.Offer("База знаний оркестратора импортирована");
        _ = RefreshOrchestraAsync(onlyLive: false);
    }

    private void RestoreOrchestraBackup()
    {
        var copy = _orchLastBackup ?? OrchestraStore.GetLastBackup();
        if (copy is null)
        {
            OrchestraStatus.Text = "Сохранённой копии прежних знаний нет.";
            return;
        }

        if (!ConfirmDialog.Ask(
                this,
                "Вернуть прежние знания?",
                $"Оркестратор снова будет знать то, что знал на момент копии:\n{copy.SummaryText}\n\nВсё выученное после этого забудется. Действует со следующего запуска движков.",
                "Вернуть",
                "Отмена"))
        {
            return;
        }

        try
        {
            var restored = OrchestraStore.RestoreLastBackup();
            Journal.Write("оркестратор", $"возвращены прежние знания ({restored.SummaryText})");
            OrchestraStatus.Text = $"Прежние знания возвращены ({restored.SummaryText}). Применится после перезапуска движков.";
            this.Offer("Возвращены прежние знания оркестратора");
            _ = RefreshOrchestraAsync(onlyLive: false);
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось вернуть знания: " + ex.GetBaseException().Message;
        }
    }

    private void ResetOrchestraDb()
    {
        if (!ConfirmDialog.Ask(
                this,
                "Сбросить обучение оркестратора?",
                "Оркестратор забудет подобранные стратегии и снимет закрепления. Ручные запреты стратегий останутся, а прежние знания сохранятся в копии — их можно вернуть одной кнопкой.\n\nДействует со следующего запуска движков.",
                "Сбросить",
                "Отмена",
                ConfirmTone.Danger))
        {
            return;
        }

        var backup = OrchestraStore.ClearLearned();
        Journal.Write("оркестратор", "обучение сброшено (запреты сохранены)");
        OrchestraStatus.Text = backup is null
            ? "База обучения уже была пуста."
            : "Обучение сброшено, запреты и резервная копия сохранены. Применится после перезапуска движков.";
        this.Offer("Обучение оркестратора сброшено");
        _ = RefreshOrchestraAsync(onlyLive: false);
    }

    private void TryCopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось скопировать: " + ex.GetBaseException().Message;
        }
    }
}

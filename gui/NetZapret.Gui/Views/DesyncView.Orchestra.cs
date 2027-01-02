using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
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

    public Visibility ManualShown => IsUserLocked ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BlockedIpShown => IsBlockedByIp ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MetricsShown => MetricsLine.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SendVpnShown => CanSendToVpn ? Visibility.Visible : Visibility.Collapsed;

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

/// <summary>Строка живого события оркестратора.</summary>
public sealed record OrchestraEventRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public required string Time { get; init; }
    public required string Badge { get; init; }
    public required string Text { get; init; }
    public required string ToneKey { get; init; }

    public Brush Accent => (Brush)Application.Current.FindResource(ToneKey);

    internal void RefreshTheme() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Accent)));
}

public partial class DesyncView
{
    private const int OrchestraMaxVisibleHosts = 200;
    private const double OrchestraParamsSideBySide = 760;

    private readonly DispatcherTimer _orchTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _orchVisible;
    private bool _orchOnScreen;
    private bool _orchRefreshing;
    private bool _orchEventsTabActive;
    private bool? _lastOrchParamsSide;
    private string _orchPoolFilter = string.Empty;
    private IReadOnlyList<OrchestraHostEntry> _orchHosts = [];
    private IReadOnlyList<OrchestraBlockedHost> _orchBlocked = [];
    private IReadOnlyList<OrchestraHostRow> _orchShownRows = [];
    private IReadOnlyList<OrchestraEventRow> _orchShownEvents = [];
    private bool _orchHasTunnelExit;

    private void InitializeOrchestra()
    {
        _orchTimer.Tick += (_, _) => _ = RefreshOrchestraAsync(onlyLive: _orchEventsTabActive);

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

    private void OnOrchestraDirectToggle(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings with { OrchestraDirectBypass = !settings.OrchestraDirectBypass };
            next.Save(AppSettings.DefaultPath);
            OrchDirectSwitch.IsChecked = next.OrchestraDirectBypass;
            OrchestraStatus.Text = next.OrchestraDirectBypass
                ? "Прямой обход загрузок (WN_DIRECT) включён. Действует со следующего запуска движков."
                : "Прямой обход загрузок (WN_DIRECT) выключен. Действует со следующего запуска движков.";
            this.Offer(next.OrchestraDirectBypass ? "WN_DIRECT включён" : "WN_DIRECT выключен");
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    private void OnOrchestraWindowToggle(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings with { OrchestraWindowRestore = !settings.OrchestraWindowRestore };
            next.Save(AppSettings.DefaultPath);
            OrchWindowSwitch.IsChecked = next.OrchestraWindowRestore;
            OrchestraStatus.Text = next.OrchestraWindowRestore
                ? "Возврат TCP-окна (WN_WINDOW) включён. Действует со следующего запуска движков."
                : "Возврат TCP-окна (WN_WINDOW) выключен. Действует со следующего запуска движков.";
            this.Offer(next.OrchestraWindowRestore ? "WN_WINDOW включён" : "WN_WINDOW выключен");
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    private void OnOrchestraMediaUdpToggle(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings with { OrchestraPinMediaUdp = !settings.OrchestraPinMediaUdp };
            next.Save(AppSettings.DefaultPath);
            OrchMediaUdpSwitch.IsChecked = next.OrchestraPinMediaUdp;
            OrchestraStatus.Text = next.OrchestraPinMediaUdp
                ? "Быстрый старт YouTube QUIC и голоса Discord включён. Действует со следующего запуска движков."
                : "Быстрый старт YouTube QUIC и голоса Discord выключен — голос и QUIC подберёт сам оркестратор. Действует со следующего запуска движков.";
            this.Offer(next.OrchestraPinMediaUdp
                ? "Быстрый QUIC/голос оркестратора включён"
                : "Быстрый QUIC/голос оркестратора выключен");
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    private void OnOrchestraGameUdpToggle(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings with { OrchestraGameUdp = !settings.OrchestraGameUdp };
            next.Save(AppSettings.DefaultPath);
            OrchGameUdpSwitch.IsChecked = next.OrchestraGameUdp;
            OrchestraStatus.Text = next.OrchestraGameUdp
                ? "Игровой UDP и прочий TCP включены. Действует со следующего запуска движков."
                : "Игровой UDP и прочий TCP выключены. Действует со следующего запуска движков.";
            this.Offer(next.OrchestraGameUdp ? "Игровой UDP оркестратора включён" : "Игровой UDP оркестратора выключен");
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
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
    }

    private void OnOrchestraRefresh(object sender, RoutedEventArgs e) =>
        _ = RefreshOrchestraAsync(onlyLive: false);

    private void OnOrchestraSubTabClick(object sender, RoutedEventArgs e)
    {
        _orchEventsTabActive = ReferenceEquals(sender, OrchTabEvents);
        OrchestraHostsTab.Visibility = _orchEventsTabActive ? Visibility.Collapsed : Visibility.Visible;
        OrchestraEventsTab.Visibility = _orchEventsTabActive ? Visibility.Visible : Visibility.Collapsed;
        OrchestraHostSearch.Visibility = _orchEventsTabActive ? Visibility.Collapsed : Visibility.Visible;

        if (_orchEventsTabActive)
            _ = RefreshOrchestraAsync(onlyLive: true);
    }

    private void OnOrchestraPoolFilter(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag })
        {
            _orchPoolFilter = tag;
            RedrawOrchestraHosts();
        }
    }

    private void OnOrchestraHostSearch(object sender, TextChangedEventArgs e) =>
        RedrawOrchestraHosts();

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
                bool running = state is not null && state.IsSupervisorAlive()
                    && state.Services.Any(s => s.Name == "winws2" && s.Health is ServiceHealth.Healthy or ServiceHealth.Degraded);

                var summary = OrchestraStore.ReadSummary();
                var hosts = onlyLive ? null : OrchestraStore.ReadHosts();
                var events = OrchestraPipeListener.ReadRecentEvents(150);
                var blocked = OrchestraPipeListener.ReadBlockedHosts();

                return (settings, running, summary, hosts, events, blocked);
            });

            if (!IsLoaded)
                return;

            _orchHasTunnelExit = data.settings.HasTunnelExit || data.settings.Engines.Tunnel;
            _orchBlocked = data.blocked;
            if (data.hosts is not null)
                _orchHosts = data.hosts;

            RenderOrchestraSummary(data.settings, data.running, data.summary, data.blocked.Count);
            RenderOrchestraEvents(data.events);

            if (!onlyLive)
                RedrawOrchestraHosts();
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

    private void RenderOrchestraSummary(AppSettings settings, bool winwsRunning, OrchestraSummary summary, int blockedCount)
    {
        string badgeText;
        string badgeBrush;

        if (!settings.Engines.DesyncRuns)
        {
            badgeText = "Десинк выключен режимом";
            badgeBrush = "Warn";
        }
        else if (winwsRunning && settings.OrchestraActive)
        {
            badgeText = "Работает";
            badgeBrush = "Accent";
        }
        else
        {
            badgeText = "Остановлен";
            badgeBrush = "Muted";
        }

        OrchestraStateText.Text = badgeText;
        OrchestraStateText.SetResourceReference(TextBlock.ForegroundProperty, badgeBrush);
        OrchestraStateBadge.SetResourceReference(Border.BorderBrushProperty, badgeBrush == "Muted" ? "Border" : badgeBrush);

        var summaryLine = $"Изучено: {summary.TotalHosts} · Закреплено: {summary.LockedHosts}";
        if (summary.UserLockedHosts > 0)
            summaryLine += $" (вручную: {summary.UserLockedHosts})";
        if (summary.UserBlockedCount > 0)
            summaryLine += $" · Запрещено: {summary.UserBlockedCount}";
        if (blockedCount > 0)
            summaryLine += $" · Блок по IP: {blockedCount}";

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

        OrchPoolBlocked.Content = blockedCount > 0 ? $"Блок по IP ({blockedCount})" : "Блок по IP";
    }

    private void RedrawOrchestraHosts()
    {
        var needle = OrchestraHostSearch.Text.Trim();
        bool blockedOnly = string.Equals(_orchPoolFilter, "__blocked__", StringComparison.Ordinal);

        var blockedByHost = _orchBlocked.ToDictionary(b => b.Host, StringComparer.OrdinalIgnoreCase);
        var rows = new List<OrchestraHostRow>();

        if (blockedOnly)
        {
            foreach (var b in _orchBlocked)
            {
                if (needle.Length > 0 && !b.Host.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    continue;

                rows.Add(new OrchestraHostRow
                {
                    Pool = string.IsNullOrEmpty(b.Pool) ? OrchestraCatalog.PoolTls : b.Pool,
                    Host = b.Host,
                    PoolLabel = string.IsNullOrEmpty(b.Pool) ? "IP" : OrchestraCatalog.PoolShortTitle(b.Pool),
                    IsBlockedByIp = true,
                    StrategyLine = "Десинк не помогает — возможна блокировка по IP-адресу",
                    MetricsLine = $"Зафиксировано {b.Count}× · IP {b.Ip ?? "?"} · {b.LastSeen.ToLocalTime():HH:mm:ss}",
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

                if (needle.Length > 0
                    && !h.Host.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    && !(h.LockedStrategy?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true)
                    && !stratTitle.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isBlocked = blockedByHost.TryGetValue(h.Host, out var blk);
                if (isBlocked)
                    seenBlocked.Add(h.Host);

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
                    CanSendToVpn = isBlocked || _orchHasTunnelExit,
                });
            }

            // Показываем также свежие addr_blocked, которых ещё нет в host_lock/host_stat.
            if (_orchPoolFilter.Length == 0)
            {
                foreach (var b in _orchBlocked)
                {
                    if (seenBlocked.Contains(b.Host))
                        continue;
                    if (needle.Length > 0 && !b.Host.Contains(needle, StringComparison.OrdinalIgnoreCase))
                        continue;

                    rows.Insert(0, new OrchestraHostRow
                    {
                        Pool = string.IsNullOrEmpty(b.Pool) ? OrchestraCatalog.PoolTls : b.Pool,
                        Host = b.Host,
                        PoolLabel = string.IsNullOrEmpty(b.Pool) ? "IP" : OrchestraCatalog.PoolShortTitle(b.Pool),
                        IsBlockedByIp = true,
                        StrategyLine = "Возможна блокировка по IP-адресу — нужен VPN",
                        MetricsLine = $"Зафиксировано {b.Count}× · IP {b.Ip ?? "?"}",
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

    private void RenderOrchestraEvents(IReadOnlyList<OrchestraEvent> events)
    {
        var rows = events.Select(ev => new OrchestraEventRow
        {
            Time = ev.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
            Badge = ev.Event,
            Text = ev.Describe(),
            ToneKey = ev.Severity switch
            {
                "ok" => "Accent",
                "danger" => "Danger",
                "warn" => "Warn",
                _ => "Muted",
            },
        }).ToList();

        _orchShownEvents = rows;
        OrchestraEventsList.ItemsSource = rows;
        OrchestraEventsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOrchestraSendToVpn(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: OrchestraHostRow row })
            return;

        SendOrchestraHostToVpn(row.Host);
    }

    private void SendOrchestraHostToVpn(string host)
    {
        try
        {
            if (DomainInput.Normalize(host) is not { } normalized)
            {
                OrchestraStatus.Text = $"«{host}» не похоже на доменное имя.";
                return;
            }

            if (normalized.StartsWith("www.", StringComparison.Ordinal) && normalized.IndexOf('.', 4) > 0)
                normalized = normalized[4..];

            var ruleValue = "*." + normalized;
            var rules = UserRulesFile.Load();
            rules.Set(MatchKind.Domain, ruleValue, RoutingMode.Proxy, recipe: null, prepend: true);
            rules.Save();

            Journal.Write("оркестратор", $"сайт {ruleValue} переведён в VPN");
            OrchestraStatus.Text = $"Правило «{ruleValue} → через VPN» добавлено в «Маршруты». Применится после перезапуска движков.";
            this.Offer($"Сайт {normalized} переведён в VPN");
        }
        catch (Exception ex)
        {
            OrchestraStatus.Text = "Не удалось добавить правило: " + ex.GetBaseException().Message;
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

        // Подменю «Закрепить стратегию» со статистикой опробованных стратегий.
        var lockSub = new MenuItem { Header = "Закрепить стратегию вручную" };
        var statsById = OrchestraStore.ReadHostStrategies(row.Pool, row.Host)
            .ToDictionary(s => s.StrategyId, StringComparer.OrdinalIgnoreCase);

        foreach (var strategy in OrchestraCatalog.ForPool(row.Pool))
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

        if (row.IsUserLocked)
        {
            menu.Items.Add(MenuEntry("\uE785", "Снять ручное закрепление", () =>
            {
                OrchestraStore.ClearUserLock(row.Pool, row.Host);
                Journal.Write("оркестратор", $"снято ручное закрепление [{row.Pool}] {row.Host}");
                OrchestraStatus.Text = $"Ручное закрепление снято для {row.Host}.";
                this.Offer($"Снято закрепление для {row.Host}");
                _ = RefreshOrchestraAsync(onlyLive: false);
            }));
        }

        if (!string.IsNullOrWhiteSpace(row.LockedStrategy))
        {
            menu.Items.Add(MenuEntry("\uE711", "Запретить текущую стратегию", () =>
            {
                OrchestraStore.AddUserBlock(row.Pool, row.Host, row.LockedStrategy!);
                Journal.Write("оркестратор", $"запрещена стратегия {row.LockedStrategy} для [{row.Pool}] {row.Host}");
                OrchestraStatus.Text = $"Стратегия «{OrchestraCatalog.StrategyTitle(row.Pool, row.LockedStrategy)}» запрещена для {row.Host}.";
                this.Offer($"Запрещена стратегия для {row.Host}");
                _ = RefreshOrchestraAsync(onlyLive: false);
            }));
        }

        menu.Items.Add(MenuEntry("\uE72C", "Переобучить сайт с нуля", () =>
        {
            OrchestraStore.ForgetHost(row.Pool, row.Host);
            Journal.Write("оркестратор", $"сброшено обучение для [{row.Pool}] {row.Host}");
            OrchestraStatus.Text = $"Обучение сброшено для {row.Host}. Применится после перезапуска движков.";
            this.Offer($"Сброшено обучение для {row.Host}");
            _ = RefreshOrchestraAsync(onlyLive: false);
        }));

        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });

        menu.Items.Add(MenuEntry("\uE774", "Перевести сайт в VPN (в «Маршруты»)", () =>
            SendOrchestraHostToVpn(row.Host)));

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

        menu.Items.Add(MenuEntry("\uE74D", "Сбросить всё обучение…", ResetOrchestraDb));

        menu.IsOpen = true;
    }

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
        OrchestraStatus.Text = $"Импортировано: закреплений {locks}, запретов {blocks}. Применится после перезапуска движков.";
        this.Offer("База знаний оркестратора импортирована");
        _ = RefreshOrchestraAsync(onlyLive: false);
    }

    private void ResetOrchestraDb()
    {
        if (!ConfirmDialog.Ask(
                this,
                "Сбросить обучение оркестратора?",
                "Все подобранные и закреплённые вручную стратегии будут очищены. Перед сбросом рядом с базой сохранится резервная копия orchestra.db.bak.\n\nДействует со следующего запуска движков.",
                "Сбросить",
                "Отмена",
                ConfirmTone.Danger))
        {
            return;
        }

        var backup = OrchestraStore.ResetAll();
        Journal.Write("оркестратор", "база обучения очищена");
        OrchestraStatus.Text = backup is null
            ? "База обучения уже была пуста."
            : "База обучения очищена (резервная копия сохранена). Применится после перезапуска движков.";
        this.Offer("Обучение оркестратора сброшено");
        _ = RefreshOrchestraAsync(onlyLive: false);
    }
}

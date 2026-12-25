using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using NetZapret.ModApi;

namespace NetZapret.CollectorMod;

/// <summary>
/// Точка входа мода «Коллектор бесплатных VPN» для NetZapret.
/// Находит и проверяет публичные серверы через единый парсер и пробник хоста
/// (<see cref="IModProxyTools"/>), показывает живой список прямо на странице мода
/// и позволяет в один клик добавлять выбранные серверы (или сразу все) на вкладку «VPN».
/// </summary>
public sealed class CollectorModEntry : IMod
{
    private const string TabId = "collector";

    // Векторная воронка/фильтр — перекрашивается под активную тему NetZapret.
    private const string FunnelSvg =
        "M 3,4 H 21 L 14.5,12.2 V 19 L 9.5,21 V 12.2 Z";

    private readonly CollectorEngine _engine = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly SemaphoreSlim _vpnEditGate = new(1, 1);
    private readonly object _stateSync = new();

    private IModContext? _context;
    private CollectorSettings _settings = new();
    private HttpClient? _http;
    private CancellationTokenSource? _lifetimeCts;
    private CancellationTokenSource? _activeRunCts;
    private volatile bool _disposed;
    private bool _running;
    private bool _savingVpn;
    private enum CollectorUiRefresh
    {
        ProgressOnly = 1,
        Live = 2,
        Sources = 4,
        All = Live | Sources,
    }

    private CollectorProgress? _progress;
    private string _pastedTextDraft = string.Empty;
    private string _addUrlDraft = string.Empty;
    private bool _pasteExpanded;
    private bool _optionsExpanded;
    private string? _countryFilter;
    private string? _actionNotice;
    private List<CollectorFoundNode> _foundNodes = [];

    private event Action<CollectorUiRefresh>? UiRefreshRequested;

    /// <summary>Отключает фоновый таймер автообновления (для модульных тестов).</summary>
    internal bool DisableAutoUpdateLoop { get; set; }

    public void Initialize(IModContext context)
    {
        _disposed = false;
        _context = context;
        _settings = CollectorSettings.Load(context.Mod.DataDirectory);
        _http = CollectorEngine.CreateDirectHttpClient();
        _lifetimeCts = new CancellationTokenSource();

        var icon = ModIcon.FromGeometry(FunnelSvg);

        context.RegisterTab(new ModTab(
            Id: TabId,
            Title: "Коллектор",
            Glyph: "\uE774",
            CreateView: BuildView)
        {
            Icon = icon,
            Placement = new ModTabPlacement(AnchorSection: "vpn", Position: ModTabPosition.After),
            Tooltip = "Поиск и проверка бесплатных серверов VPN с добавлением на вкладку «VPN» в один клик",
        });

        context.RegisterSearchTask(new ModSearchTask(
            Id: "open-collector",
            Title: "Коллектор бесплатных VPN — найти живые серверы",
            Keywords: "коллектор бесплатные vpn vless vair подписка публичные серверы найти добавить",
            OnSelect: () => context.OpenSection($"mod:{context.Mod.Id}:{TabId}"),
            SectionLabel: "Коллектор",
            Icon: icon));

        context.RegisterDoctorCheck("Коллектор бесплатных VPN", RunDoctorCheck);
        TryRegisterAutomationActions(context);

        if (!DisableAutoUpdateLoop)
            StartAutoRefreshLoop(_lifetimeCts.Token);

        var toolsAvailable = TryGetProxyTools(context) is not null;
        context.Log($"загружен (источников={_settings.Sources.Count}, ProxyTools={(toolsAvailable ? "да" : "нет")})");
    }

    public void Shutdown()
    {
        _disposed = true;
        UiRefreshRequested = null;

        try { _activeRunCts?.Cancel(); } catch { }
        var life = _lifetimeCts;
        try { life?.Cancel(); } catch { }

        if (_runGate.Wait(500))
        {
            try
            {
                _lifetimeCts = null;
                try { life?.Dispose(); } catch { }
                var http = Interlocked.Exchange(ref _http, null);
                try { http?.Dispose(); } catch { }
            }
            finally
            {
                _runGate.Release();
            }
        }
        else
        {
            _lifetimeCts = null;
            var http = Interlocked.Exchange(ref _http, null);
            try { http?.CancelPendingRequests(); } catch { }
        }
    }

    public FrameworkElement CreateSettingsView() => BuildView();

    internal Task<CollectorRunResult> RunCollectionAsync(
        string? pastedText = null,
        bool autoSaveToVpn = false,
        CancellationToken externalCt = default) =>
        RunCollectionCoreAsync(pastedText, autoSaveToVpn, externalCt);

    private async Task<CollectorRunResult> RunCollectionCoreAsync(
        string? pastedText,
        bool autoSaveToVpn,
        CancellationToken externalCt)
    {
        var context = _context;
        if (_disposed || context is null)
            return new CollectorRunResult { Ok = false, Summary = "Мод не инициализирован." };

        var tools = TryGetProxyTools(context);
        if (tools is null)
            return new CollectorRunResult { Ok = false, Summary = "Эта версия NetZapret не поддерживает фасад ProxyTools — обновите программу." };

        if (!await _runGate.WaitAsync(0, externalCt).ConfigureAwait(false))
            return new CollectorRunResult { Ok = false, Summary = "Поиск уже выполняется." };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCts?.Token ?? CancellationToken.None,
            externalCt);

        lock (_stateSync)
        {
            _activeRunCts = linked;
            _running = true;
            _actionNotice = null;
            _countryFilter = null;
            _foundNodes = [];
            _progress = new CollectorProgress("fetch", "Запуск поиска…", 0, 1, 0);
        }

        NotifyUi(CollectorUiRefresh.Live);

        try
        {
            var http = _http ?? CollectorEngine.CreateDirectHttpClient();
            var tunnelProxy = TryGetTunnelProxy(context);
            var snapshot = _settings;

            var result = await _engine.RunAsync(
                snapshot,
                tools,
                http,
                tunnelProxy,
                pastedText,
                prog =>
                {
                    lock (_stateSync)
                        _progress = prog;
                    NotifyUi(CollectorUiRefresh.ProgressOnly);
                },
                linked.Token,
                autoSaveToVpn: autoSaveToVpn,
                onLiveNodes: liveNodes =>
                {
                    lock (_stateSync)
                        _foundNodes = liveNodes.ToList();
                    NotifyUi(CollectorUiRefresh.Live);
                }).ConfigureAwait(false);

            var outcomeById = result.SourceOutcomes.ToDictionary(o => o.SourceId, StringComparer.OrdinalIgnoreCase);
            var updatedSources = _settings.Sources.Select(s =>
                outcomeById.TryGetValue(s.Id, out var o)
                    ? s with { LastCount = o.ParsedCount, LastError = o.Error }
                    : s).ToList();

            lock (_stateSync)
            {
                if (result.Ok || result.FoundNodes.Count > 0)
                {
                    _foundNodes = result.FoundNodes.ToList();
                    _countryFilter = null;
                }
            }

            var updated = _settings with
            {
                Sources = updatedSources,
                LastRunAt = DateTimeOffset.Now,
                LastParsedCount = result.TotalParsed,
                LastProbedCount = result.TotalProbed,
                LastAliveCount = result.TotalAlive,
                LastSavedCount = autoSaveToVpn && !result.Cancelled ? result.SavedCount : tools.GetOwnSubscription().ServerCount,
                LastRejectedByCheckCount = result.RejectedBySingBoxCount,
                LastSummary = result.Summary,
                LastAliveItems = result.Ok || result.FoundNodes.Count > 0 ? result.AliveItems.ToList() : _settings.LastAliveItems,
            };

            SaveSettings(updated);
            context.Log(result.Summary);

            if (result.Ok && !result.Cancelled && autoSaveToVpn && updated.EnableInVpnPool)
                context.OfferEnginesRestart("добавлены серверы коллектора");

            return result;
        }
        catch (OperationCanceledException)
        {
            List<CollectorFoundNode> partial;
            lock (_stateSync)
                partial = _foundNodes.ToList();

            var msg = partial.Count > 0
                ? $"Поиск остановлен: найдено {partial.Count} живых. Нажмите «+ В VPN» у нужного сервера или «Добавить все»."
                : "Поиск остановлен.";
            SaveSettings(_settings with
            {
                LastSummary = msg,
                LastAliveCount = partial.Count,
                LastAliveItems = partial.Count > 0 ? partial.Select(n => n.Item).ToList() : _settings.LastAliveItems,
            });
            return new CollectorRunResult
            {
                Ok = partial.Count > 0,
                Cancelled = true,
                Summary = msg,
                TotalAlive = partial.Count,
                FoundNodes = partial,
                AliveItems = partial.Select(n => n.Item).ToList(),
            };
        }
        catch (Exception ex)
        {
            var msg = "Ошибка поиска: " + ex.GetType().Name;
            context.Log(msg);
            SaveSettings(_settings with { LastSummary = msg });
            return new CollectorRunResult { Ok = false, Summary = msg };
        }
        finally
        {
            lock (_stateSync)
            {
                _activeRunCts = null;
                _running = false;
                _progress = null;
            }

            _runGate.Release();
            NotifyUi(CollectorUiRefresh.All);
        }
    }

    private async Task AddSingleNodeAsync(CollectorFoundNode node)
    {
        var context = _context;
        var tools = context is not null ? TryGetProxyTools(context) : null;
        if (_disposed || context is null || tools is null)
            return;

        if (!await _vpnEditGate.WaitAsync(0).ConfigureAwait(false))
            return;

        lock (_stateSync)
            _savingVpn = true;
        NotifyUi(CollectorUiRefresh.Live);

        try
        {
            var res = await CollectorEngine.AddOneToVpnAsync(
                tools,
                _settings,
                node.Candidate,
                node.Item.Tag,
                _lifetimeCts?.Token ?? CancellationToken.None).ConfigureAwait(false);

            lock (_stateSync)
                _actionNotice = res.Message;

            if (res.Ok)
            {
                SaveSettings(_settings with { LastSavedCount = res.SavedCount });
                if (_settings.EnableInVpnPool)
                    context.OfferEnginesRestart($"добавлен сервер «{node.Item.Tag}»");
            }
        }
        catch (Exception ex)
        {
            lock (_stateSync)
                _actionNotice = "Не удалось добавить сервер: " + ex.GetType().Name;
        }
        finally
        {
            lock (_stateSync)
                _savingVpn = false;
            _vpnEditGate.Release();
            NotifyUi(CollectorUiRefresh.Live);
        }
    }

    private async Task AddAllFoundAsync(IReadOnlyList<CollectorFoundNode> nodes)
    {
        var context = _context;
        var tools = context is not null ? TryGetProxyTools(context) : null;
        if (_disposed || context is null || tools is null || nodes.Count == 0)
            return;

        if (!await _vpnEditGate.WaitAsync(0).ConfigureAwait(false))
            return;

        lock (_stateSync)
            _savingVpn = true;
        NotifyUi(CollectorUiRefresh.Live);

        try
        {
            var pairs = nodes.Select(n => (n.Candidate, n.Item.Tag)).ToList();
            var res = await CollectorEngine.AddManyToVpnAsync(
                tools,
                _settings,
                pairs,
                _lifetimeCts?.Token ?? CancellationToken.None).ConfigureAwait(false);

            lock (_stateSync)
                _actionNotice = res.Message;

            if (res.Ok)
            {
                SaveSettings(_settings with { LastSavedCount = res.SavedCount });
                if (_settings.EnableInVpnPool)
                    context.OfferEnginesRestart("добавлены серверы коллектора");
            }
        }
        catch (Exception ex)
        {
            lock (_stateSync)
                _actionNotice = "Не удалось добавить серверы: " + ex.GetType().Name;
        }
        finally
        {
            lock (_stateSync)
                _savingVpn = false;
            _vpnEditGate.Release();
            NotifyUi(CollectorUiRefresh.Live);
        }
    }

    private async Task RemoveSingleByIdentityAsync(string identity)
    {
        var context = _context;
        var tools = context is not null ? TryGetProxyTools(context) : null;
        if (_disposed || context is null || tools is null || string.IsNullOrWhiteSpace(identity))
            return;

        if (!await _vpnEditGate.WaitAsync(0).ConfigureAwait(false))
            return;

        lock (_stateSync)
            _savingVpn = true;
        NotifyUi(CollectorUiRefresh.Live);

        try
        {
            var res = await CollectorEngine.RemoveOneFromVpnAsync(
                tools,
                _settings,
                identity,
                _lifetimeCts?.Token ?? CancellationToken.None).ConfigureAwait(false);

            lock (_stateSync)
                _actionNotice = res.Message;

            if (res.Ok)
                SaveSettings(_settings with { LastSavedCount = res.RemainingCount });
        }
        catch (Exception ex)
        {
            lock (_stateSync)
                _actionNotice = "Не удалось убрать сервер: " + ex.GetType().Name;
        }
        finally
        {
            lock (_stateSync)
                _savingVpn = false;
            _vpnEditGate.Release();
            NotifyUi(CollectorUiRefresh.Live);
        }
    }

    private void StopCollection()
    {
        lock (_stateSync)
        {
            try { _activeRunCts?.Cancel(); } catch { }
        }
    }

    private void StartAutoRefreshLoop(CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    if (_disposed)
                        return;

                    var s = _settings;
                    if (s.AutoRefreshHours <= 0 || s.LastRunAt is null)
                        continue;

                    if (DateTimeOffset.Now - s.LastRunAt.Value < TimeSpan.FromHours(s.AutoRefreshHours))
                        continue;

                    await RunCollectionCoreAsync(null, autoSaveToVpn: false, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, ct);
    }

    private IReadOnlyList<ModDoctorItem> RunDoctorCheck()
    {
        var context = _context;
        if (context is null)
            return [];

        var tools = TryGetProxyTools(context);
        if (tools is null)
            return [new ModDoctorItem("Коллектор: требуется более новая версия NetZapret (нет ProxyTools).", ModDoctorLevel.Warn)];

        var sub = tools.GetOwnSubscription();
        if (!sub.Exists)
            return [new ModDoctorItem("Коллектор: в «VPN» пока ничего не добавлено (поиск запускается вручную на вкладке «Коллектор»).", ModDoctorLevel.Ok)];

        var state = sub.InPool ? "включена в пул VPN" : "выключена в пуле VPN";
        return [new ModDoctorItem($"Коллектор: «{sub.Name}» — серверов {sub.ServerCount}, {state}.", ModDoctorLevel.Ok)];
    }

    private void TryRegisterAutomationActions(IModContext context)
    {
        try
        {
            RegisterAutomationActionsCore(context);
        }
        catch (MissingMethodException) { }
        catch (TypeLoadException) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RegisterAutomationActionsCore(IModContext context)
    {
        context.RegisterAutomationAction(new ModAutomationAction(
            Id: "status",
            Title: "Состояние коллектора бесплатных VPN",
            Description: "Возвращает число источников, найденных в текущем сеансе серверов и добавленных на вкладку «VPN».",
            RequiresControl: false,
            Execute: (_, _) =>
            {
                var sub = TryGetProxyTools(context)?.GetOwnSubscription();
                int foundCount;
                lock (_stateSync)
                    foundCount = _foundNodes.Count;

                var data = JsonSerializer.Serialize(new
                {
                    running = _running,
                    sourcesTotal = _settings.Sources.Count,
                    sourcesEnabled = _settings.Sources.Count(s => s.Enabled),
                    foundInSession = foundCount,
                    lastRunAt = _settings.LastRunAt,
                    lastSummary = _settings.LastSummary,
                    subscriptionExists = sub?.Exists ?? false,
                    subscriptionInPool = sub?.InPool ?? false,
                    subscriptionServers = sub?.ServerCount ?? 0,
                });
                return Task.FromResult(new ModAutomationActionResult(
                    true,
                    _settings.LastSummary ?? "Поиск ещё не запускался.",
                    data));
            }));

        context.RegisterAutomationAction(new ModAutomationAction(
            Id: "run",
            Title: "Найти живые бесплатные серверы VPN",
            Description: "Собирает конфигурации из включённых источников и проверяет через sing-box; при add_all=true сразу добавляет найденные на вкладку «VPN».",
            RequiresControl: true,
            Execute: async (args, ct) =>
            {
                bool addAll = args.TryGetValue("add_all", out var v)
                    && (string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) || v == "1");
                var res = await RunCollectionCoreAsync(null, autoSaveToVpn: addAll, ct).ConfigureAwait(false);
                return new ModAutomationActionResult(res.Ok, res.Summary);
            },
            Parameters:
            [
                new ModAutomationParam("add_all", "boolean", "Сразу добавить все найденные живые серверы на вкладку «VPN» (true/false)", Required: false),
            ]));

        context.RegisterAutomationAction(new ModAutomationAction(
            Id: "clear",
            Title: "Очистить серверы коллектора на вкладке «VPN»",
            Description: "Удаляет собственную локальную подписку коллектора из вкладки «VPN» и с диска.",
            RequiresControl: true,
            Execute: (_, _) =>
            {
                bool removed = TryGetProxyTools(context)?.RemoveOwnSubscription() == true;
                SaveSettings(_settings with { LastSavedCount = 0 });
                lock (_stateSync)
                    _actionNotice = removed ? "Серверы коллектора убраны с вкладки «VPN»." : "На вкладке «VPN» серверов коллектора не было.";
                NotifyUi();
                return Task.FromResult(new ModAutomationActionResult(
                    true,
                    removed ? "Подписка коллектора удалена." : "Собственной подписки не было."));
            }));
    }

    internal FrameworkElement BuildViewForTesting() => BuildView();

    internal void SimulateProgressTickForTesting(CollectorProgress progress)
    {
        lock (_stateSync)
        {
            _running = true;
            _progress = progress;
        }
        NotifyUi(CollectorUiRefresh.ProgressOnly);
    }

    private FrameworkElement BuildView()
    {
        var context = _context;
        var tools = context is not null ? TryGetProxyTools(context) : null;

        var root = new StackPanel { MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Left };

        root.Children.Add(ModUi.Title("Коллектор бесплатных VPN"));

        var subCaption = ModUi.Caption(
            "Находит и проверяет публичные серверы через sing-box, а понравившиеся добавляет на вкладку «VPN» по одному нажатию.");
        subCaption.Margin = new Thickness(0, 4, 0, 14);
        root.Children.Add(subCaption);

        // Предупреждение о сторонних бесплатных узлах (docs/ideas.md №32).
        // Grid с Auto + * вместо горизонтального StackPanel, чтобы текст переносился и не обрезался справа.
        var warnGrid = new Grid();
        warnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        warnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var warnBadge = ModUi.Badge("Сторонние узлы", ModBadgeTone.Warn);
        warnBadge.VerticalAlignment = VerticalAlignment.Top;
        warnBadge.Margin = new Thickness(0, 1, 12, 0);
        Grid.SetColumn(warnBadge, 0);
        warnGrid.Children.Add(warnBadge);

        var warnText = ModUi.Caption(
            "Бесплатные публичные серверы принадлежат неизвестным третьим лицам, часто умирают и могут попадать под капчи. "
            + "Не вводите через них чувствительные данные без HTTPS; серверы попадают на вкладку «VPN» только после вашего нажатия.");
        warnText.TextWrapping = TextWrapping.Wrap;
        Grid.SetColumn(warnText, 1);
        warnGrid.Children.Add(warnText);

        var warnCard = ModUi.Card(warnGrid, borderBrushKey: "Warn", padding: new Thickness(14, 12, 14, 12));
        warnCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(warnCard);

        if (tools is null)
        {
            var compatCard = ModUi.Card(
                ModUi.Caption("Для работы коллектора нужен NetZapret 1.14.0 или новее (с фасадом ProxyTools). Обновите программу."),
                borderBrushKey: "Danger");
            root.Children.Add(compatCard);
            return ModUi.PageScroll(root);
        }

        // Разделяем страницу на живую верхнюю зону (статус + найденные серверы), зону источников
        // и постоянные сворачиваемые секции (текст и параметры): тики прогресса обновляют только
        // ProgressBar и подпись на месте и никогда не сворачивают открытые Expander-ы.
        var liveHost = new StackPanel();
        var sourcesHost = new StackPanel();
        root.Children.Add(liveHost);
        root.Children.Add(sourcesHost);

        // Постоянные секции внизу — создаются один раз на страницу и запоминают IsExpanded.
        var pasteExp = BuildPasteExpander();
        pasteExp.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(pasteExp);

        var optsExp = BuildOptionsExpander();
        optsExp.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(optsExp);

        ProgressBar? activeProgressBar = null;
        TextBlock? activeProgressCaption = null;
        int pendingRefreshMask = 0;

        void ApplyRefresh(CollectorUiRefresh kind)
        {
            if (_disposed)
                return;

            if (kind == CollectorUiRefresh.ProgressOnly)
            {
                CollectorProgress? prog;
                bool isRunning;
                lock (_stateSync)
                {
                    isRunning = _running;
                    prog = _progress;
                }

                if (isRunning && prog is not null && activeProgressBar is not null && activeProgressCaption is not null)
                {
                    activeProgressBar.IsIndeterminate = prog.Total <= 0;
                    if (prog.Total > 0)
                    {
                        activeProgressBar.Maximum = prog.Total;
                        activeProgressBar.Value = Math.Min(prog.Done, prog.Total);
                    }
                    activeProgressCaption.Text = prog.Message;
                    return;
                }

                kind = CollectorUiRefresh.Live;
            }

            if ((kind & CollectorUiRefresh.Live) != 0)
            {
                liveHost.Children.Clear();
                PopulateLiveSection(liveHost, context, tools, out activeProgressBar, out activeProgressCaption);
            }

            if ((kind & CollectorUiRefresh.Sources) != 0)
            {
                sourcesHost.Children.Clear();
                PopulateSourcesSection(sourcesHost);
            }
        }

        void OnRefresh(CollectorUiRefresh kind)
        {
            if (_disposed)
                return;

            int prev = Interlocked.Or(ref pendingRefreshMask, (int)kind);
            if (prev != 0)
                return;

            try
            {
                root.Dispatcher.BeginInvoke(() =>
                {
                    int mask = Interlocked.Exchange(ref pendingRefreshMask, 0);
                    if (mask != 0)
                        ApplyRefresh((CollectorUiRefresh)mask);
                });
            }
            catch
            {
                Interlocked.Exchange(ref pendingRefreshMask, 0);
            }
        }

        root.Loaded += (_, _) =>
        {
            UiRefreshRequested += OnRefresh;
            ApplyRefresh(CollectorUiRefresh.All);
        };
        root.Unloaded += (_, _) => UiRefreshRequested -= OnRefresh;

        ApplyRefresh(CollectorUiRefresh.All);
        return ModUi.PageScroll(root);
    }

    private void PopulateLiveSection(
        StackPanel host,
        IModContext? context,
        IModProxyTools tools,
        out ProgressBar? progressBar,
        out TextBlock? progressCaption)
    {
        progressBar = null;
        progressCaption = null;

        var s = _settings;

        bool isRunning;
        bool isSaving;
        CollectorProgress? progress;
        string? countryFilter;
        string? actionNotice;
        List<CollectorFoundNode> foundNodes;

        lock (_stateSync)
        {
            isRunning = _running;
            isSaving = _savingVpn;
            progress = _progress;
            countryFilter = _countryFilter;
            actionNotice = _actionNotice;
            foundNodes = _foundNodes.ToList();
        }

        var subInfo = tools.GetOwnSubscription();
        var addedInVpn = TryReadOwnSubscription(tools);
        var addedIdentities = addedInVpn.Select(c => c.Identity).ToHashSet(StringComparer.Ordinal);
        var notYetAdded = foundNodes.Where(n => !addedIdentities.Contains(n.Item.Identity)).ToList();

        // Карточка управления и статуса.
        var statusStack = new StackPanel();
        var topRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };

        if (isRunning)
        {
            var stopBtn = ModUi.DangerButton("Остановить", StopCollection, ModIcon.FromGlyph("\uE71A"));
            stopBtn.Margin = new Thickness(0, 0, 8, 6);
            topRow.Children.Add(stopBtn);
        }
        else
        {
            var runBtn = ModUi.PrimaryButton(
                "Найти живые серверы",
                () => _ = RunCollectionCoreAsync(
                    string.IsNullOrWhiteSpace(_pastedTextDraft) ? null : _pastedTextDraft,
                    autoSaveToVpn: false,
                    CancellationToken.None),
                ModIcon.FromGlyph("\uE721"));
            runBtn.Margin = new Thickness(0, 0, 8, 6);
            topRow.Children.Add(runBtn);

            if (notYetAdded.Count > 0)
            {
                var addAllBtn = ModUi.GhostButton(
                    $"Добавить все в VPN ({notYetAdded.Count})",
                    () => _ = AddAllFoundAsync(notYetAdded),
                    ModIcon.FromGlyph("\uE710"));
                addAllBtn.IsEnabled = !isSaving;
                addAllBtn.Margin = new Thickness(0, 0, 8, 6);
                topRow.Children.Add(addAllBtn);
            }
        }

        var openVpnBtn = ModUi.GhostButton(
            "Открыть «VPN»",
            () => context?.OpenSection("vpn"),
            ModIcon.FromGlyph("\uE705"));
        openVpnBtn.Margin = new Thickness(0, 0, 8, 6);
        topRow.Children.Add(openVpnBtn);

        if (subInfo.Exists && !isRunning)
        {
            var clearBtn = ModUi.DangerButton(
                "Убрать все из VPN",
                () =>
                {
                    tools.RemoveOwnSubscription();
                    SaveSettings(_settings with { LastSavedCount = 0 });
                    lock (_stateSync)
                        _actionNotice = "Все серверы коллектора убраны с вкладки «VPN».";
                    NotifyUi(CollectorUiRefresh.Live);
                },
                ModIcon.FromGlyph("\uE74D"));
            clearBtn.IsEnabled = !isSaving;
            clearBtn.Margin = new Thickness(0, 0, 8, 6);
            topRow.Children.Add(clearBtn);
        }

        statusStack.Children.Add(topRow);

        if (isRunning && progress is not null)
        {
            var bar = ModUi.ProgressBar(isIndeterminate: progress.Total <= 0);
            if (progress.Total > 0)
            {
                bar.Maximum = progress.Total;
                bar.Value = Math.Min(progress.Done, progress.Total);
            }
            bar.Margin = new Thickness(0, 0, 0, 8);
            statusStack.Children.Add(bar);
            var cap = ModUi.Caption(progress.Message);
            statusStack.Children.Add(cap);
            progressBar = bar;
            progressCaption = cap;
        }
        else
        {
            var badgeLine = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };

            var foundBadge = ModUi.Badge(
                foundNodes.Count > 0 ? $"Найдено живых: {foundNodes.Count}" : "Поиск ещё не запускался в этом сеансе",
                foundNodes.Count > 0 ? ModBadgeTone.Accent : ModBadgeTone.Neutral);
            foundBadge.Margin = new Thickness(0, 0, 8, 4);
            badgeLine.Children.Add(foundBadge);

            var vpnBadge = subInfo.Exists
                ? ModUi.Badge(
                    $"На вкладке «VPN»: {subInfo.ServerCount} · {(subInfo.InPool ? "в пуле" : "выключена")}",
                    subInfo.InPool ? ModBadgeTone.Accent : ModBadgeTone.Neutral)
                : ModUi.Badge("На вкладке «VPN»: 0", ModBadgeTone.Neutral);
            vpnBadge.Margin = new Thickness(0, 0, 8, 4);
            badgeLine.Children.Add(vpnBadge);

            if (s.LastRunAt is { } when)
            {
                var timeBadge = ModUi.Badge($"Поиск: {when.ToLocalTime():dd.MM HH:mm}", ModBadgeTone.Neutral);
                timeBadge.Margin = new Thickness(0, 0, 8, 4);
                badgeLine.Children.Add(timeBadge);
            }

            statusStack.Children.Add(badgeLine);

            var note = !string.IsNullOrWhiteSpace(actionNotice) ? actionNotice : s.LastSummary;
            if (!string.IsNullOrWhiteSpace(note))
                statusStack.Children.Add(ModUi.Caption(note));
        }

        var statusCard = ModUi.Card(statusStack);
        statusCard.Margin = new Thickness(0, 0, 0, 14);
        host.Children.Add(statusCard);

        // Найденные живые серверы текущего сеанса — появляются сразу по ходу поиска
        // и сохраняются при остановке; кнопка «+ В VPN» / «Убрать» у каждого.
        if (foundNodes.Count > 0)
        {
            var countries = foundNodes
                .Select(n => string.IsNullOrWhiteSpace(n.Item.CountryCode) ? "??" : n.Item.CountryCode!.ToUpperInvariant())
                .GroupBy(c => c, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .ToList();

            var filtered = string.IsNullOrWhiteSpace(countryFilter)
                ? foundNodes
                : foundNodes.Where(n => string.Equals(
                    string.IsNullOrWhiteSpace(n.Item.CountryCode) ? "??" : n.Item.CountryCode,
                    countryFilter,
                    StringComparison.OrdinalIgnoreCase)).ToList();

            var heading = ModUi.SectionHeading($"Найденные живые серверы ({filtered.Count} из {foundNodes.Count})");
            heading.Margin = new Thickness(0, 4, 0, 8);
            host.Children.Add(heading);

            if (countries.Count > 1)
            {
                var filterBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
                var allBtn = ModUi.Button(
                    $"Все ({foundNodes.Count})",
                    () =>
                    {
                        lock (_stateSync)
                            _countryFilter = null;
                        NotifyUi(CollectorUiRefresh.Live);
                    },
                    kind: string.IsNullOrWhiteSpace(countryFilter) ? ModButtonKind.Primary : ModButtonKind.Ghost);
                allBtn.Padding = new Thickness(10, 4, 10, 4);
                allBtn.Margin = new Thickness(0, 0, 6, 6);
                filterBar.Children.Add(allBtn);

                foreach (var g in countries.Take(12))
                {
                    var code = g.Key;
                    bool active = string.Equals(countryFilter, code, StringComparison.OrdinalIgnoreCase);
                    var btn = ModUi.Button(
                        string.Empty,
                        () =>
                        {
                            lock (_stateSync)
                                _countryFilter = code;
                            NotifyUi(CollectorUiRefresh.Live);
                        },
                        kind: active ? ModButtonKind.Primary : ModButtonKind.Ghost);
                    btn.Content = BuildCountryFilterContent(tools, code, g.Count(), active);
                    btn.Padding = new Thickness(10, 4, 10, 4);
                    btn.Margin = new Thickness(0, 0, 6, 6);
                    filterBar.Children.Add(btn);
                }

                host.Children.Add(filterBar);
            }

            var listStack = new StackPanel();
            int shown = 0;
            foreach (var node in filtered)
            {
                if (shown++ > 0)
                    listStack.Children.Add(ModUi.RowLine());

                var item = node.Item;
                bool inVpn = addedIdentities.Contains(item.Identity);
                var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

                var latTone = item.LatencyMs <= 400 ? ModBadgeTone.Accent : item.LatencyMs <= 1200 ? ModBadgeTone.Neutral : ModBadgeTone.Warn;
                var latBadge = ModUi.Badge($"{item.LatencyMs} мс", latTone);
                right.Children.Add(latBadge);

                if (item.DownloadMbps is { } mbps)
                {
                    var spBadge = ModUi.Badge(string.Create(CultureInfo.InvariantCulture, $"{mbps:0.#} Мбит/с"), ModBadgeTone.Accent);
                    spBadge.Margin = new Thickness(6, 0, 0, 0);
                    right.Children.Add(spBadge);
                }

                if (inVpn)
                {
                    var inVpnBadge = ModUi.Badge("В VPN", ModBadgeTone.Accent);
                    inVpnBadge.Margin = new Thickness(8, 0, 0, 0);
                    right.Children.Add(inVpnBadge);

                    var removeBtn = ModUi.GhostButton(
                        "Убрать",
                        () => _ = RemoveSingleByIdentityAsync(item.Identity));
                    removeBtn.Padding = new Thickness(10, 5, 10, 5);
                    removeBtn.Margin = new Thickness(6, 0, 0, 0);
                    removeBtn.IsEnabled = !isSaving;
                    right.Children.Add(removeBtn);
                }
                else
                {
                    var addBtn = ModUi.GhostButton(
                        "+ В VPN",
                        () => _ = AddSingleNodeAsync(node));
                    addBtn.Padding = new Thickness(12, 5, 12, 5);
                    addBtn.Margin = new Thickness(8, 0, 0, 0);
                    addBtn.IsEnabled = !isSaving;
                    right.Children.Add(addBtn);
                }

                var (countryCode, cleanTitle) = CollectorEngine.SplitCountryAndCleanTitle(item.Tag, item.CountryCode);
                listStack.Children.Add(BuildServerRow(
                    tools,
                    countryCode,
                    cleanTitle,
                    $"{item.Protocol.ToUpperInvariant()} · {item.Security} · {item.Host}:{item.Port}",
                    right));
            }

            var aliveCard = ModUi.Card(listStack);
            aliveCard.Margin = new Thickness(0, 0, 0, 14);
            host.Children.Add(aliveCard);
        }

        // Серверы, уже добавленные на вкладку «VPN» (видны и после перезапуска NetZapret).
        var foundIds = foundNodes.Select(n => n.Item.Identity).ToHashSet(StringComparer.Ordinal);
        var extraInVpn = addedInVpn.Where(c => !foundIds.Contains(c.Identity)).ToList();
        if (extraInVpn.Count > 0)
        {
            var addedHeading = ModUi.SectionHeading($"Уже добавлены на вкладку «VPN» ({extraInVpn.Count})");
            addedHeading.Margin = new Thickness(0, 4, 0, 8);
            host.Children.Add(addedHeading);

            var addedStack = new StackPanel();
            for (int i = 0; i < extraInVpn.Count; i++)
            {
                if (i > 0)
                    addedStack.Children.Add(ModUi.RowLine());

                var srv = extraInVpn[i];
                var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var badge = ModUi.Badge("В VPN", ModBadgeTone.Accent);
                right.Children.Add(badge);

                var removeBtn = ModUi.GhostButton(
                    "Убрать",
                    () => _ = RemoveSingleByIdentityAsync(srv.Identity));
                removeBtn.Padding = new Thickness(10, 5, 10, 5);
                removeBtn.Margin = new Thickness(6, 0, 0, 0);
                removeBtn.IsEnabled = !isSaving;
                right.Children.Add(removeBtn);

                var (countryCode, cleanTitle) = CollectorEngine.SplitCountryAndCleanTitle(srv.Tag);
                addedStack.Children.Add(BuildServerRow(
                    tools,
                    countryCode,
                    cleanTitle,
                    $"{srv.Protocol.ToUpperInvariant()} · {srv.Security} · {srv.Host}:{srv.Port}",
                    right));
            }

            var addedCard = ModUi.Card(addedStack);
            addedCard.Margin = new Thickness(0, 0, 0, 14);
            host.Children.Add(addedCard);
        }
    }

    private void PopulateSourcesSection(StackPanel host)
    {
        var s = _settings;

        // Карточка источников.
        var srcHeading = ModUi.SectionHeading($"Источники ({s.Sources.Count(x => x.Enabled)} из {s.Sources.Count} вкл.)");
        srcHeading.Margin = new Thickness(0, 4, 0, 8);
        host.Children.Add(srcHeading);

        var srcStack = new StackPanel();
        for (int i = 0; i < s.Sources.Count; i++)
        {
            var src = s.Sources[i];
            if (i > 0)
                srcStack.Children.Add(ModUi.RowLine());

            var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var sw = ModUi.Switch(src.Enabled, on =>
            {
                var list = _settings.Sources.Select(x => x.Id == src.Id ? x with { Enabled = on } : x).ToList();
                SaveSettings(_settings with { Sources = list });
                NotifyUi(CollectorUiRefresh.Sources);
            });
            controls.Children.Add(sw);

            if (!src.BuiltIn)
            {
                var del = ModUi.IconButton(ModIcon.FromGlyph("\uE74D"), () =>
                {
                    var list = _settings.Sources.Where(x => x.Id != src.Id).ToList();
                    SaveSettings(_settings with { Sources = list });
                    NotifyUi(CollectorUiRefresh.Sources);
                }, "Удалить источник");
                del.Margin = new Thickness(8, 0, 0, 0);
                controls.Children.Add(del);
            }

            var subtitle = src.LastError is not null
                ? $"Ошибка: {src.LastError} · {src.Location}"
                : src.LastCount > 0
                    ? $"Найдено {src.LastCount} · {src.Location}"
                    : src.Location;

            srcStack.Children.Add(ModUi.Row(src.Name, controls, subtitle: subtitle));
        }

        srcStack.Children.Add(ModUi.RowLine());

        var addBox = ModUi.TextBoxWithHint(
            _addUrlDraft,
            "https://… ссылка на список или путь к локальному файлу",
            clearable: true,
            onChanged: text => _addUrlDraft = text);
        addBox.Margin = new Thickness(0, 0, 0, 8);
        srcStack.Children.Add(addBox);

        var addRow = new StackPanel { Orientation = Orientation.Horizontal };
        var addUrlBtn = ModUi.GhostButton("Добавить URL", () =>
        {
            var loc = addBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(loc))
                return;

            var entry = new CollectorSource
            {
                Id = "user-" + Guid.NewGuid().ToString("N")[..8],
                Name = CollectorSettings.ShortNameFromLocation(loc),
                Location = loc,
                Enabled = true,
                BuiltIn = false,
            };
            _addUrlDraft = string.Empty;
            SaveSettings(_settings with { Sources = [.. _settings.Sources, entry] });
            NotifyUi(CollectorUiRefresh.Sources);
        }, ModIcon.FromGlyph("\uE710"));
        addUrlBtn.Margin = new Thickness(0, 0, 8, 0);
        addRow.Children.Add(addUrlBtn);

        var addFileBtn = ModUi.GhostButton("Выбрать файл…", () =>
        {
            var dlg = new OpenFileDialog
            {
                Title = "Выберите файл со ссылками или конфигом (txt, yaml, json)",
                Filter = "Списки и конфиги|*.txt;*.yaml;*.yml;*.json;*.conf|Все файлы|*.*",
            };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FileName))
            {
                var entry = new CollectorSource
                {
                    Id = "file-" + Guid.NewGuid().ToString("N")[..8],
                    Name = Path.GetFileName(dlg.FileName),
                    Location = dlg.FileName,
                    Enabled = true,
                    BuiltIn = false,
                };
                SaveSettings(_settings with { Sources = [.. _settings.Sources, entry] });
                NotifyUi(CollectorUiRefresh.Sources);
            }
        }, ModIcon.FromGlyph("\uE8E5"));
        addRow.Children.Add(addFileBtn);

        srcStack.Children.Add(addRow);

        var srcCard = ModUi.Card(srcStack);
        srcCard.Margin = new Thickness(0, 0, 0, 14);
        host.Children.Add(srcCard);
    }

    private Expander BuildPasteExpander()
    {
        var pasteBox = ModUi.TextBox(
            _pastedTextDraft,
            "Вставьте сюда пост Telegram, Markdown или список ссылок — они проверятся при нажатии «Найти живые серверы»",
            text => _pastedTextDraft = text);
        pasteBox.AcceptsReturn = true;
        pasteBox.TextWrapping = TextWrapping.Wrap;
        pasteBox.MinHeight = 76;
        pasteBox.MaxHeight = 160;
        pasteBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

        var pasteExp = ModUi.Expander(
            "Просеять вставленный текст или пост Telegram",
            pasteBox,
            isExpanded: _pasteExpanded || !string.IsNullOrWhiteSpace(_pastedTextDraft),
            info: "Ссылки извлекаются автоматически из любого текста, Markdown и склеенных строк, а затем проходят ту же проверку через sing-box.");
        pasteExp.Expanded += (_, _) => _pasteExpanded = true;
        pasteExp.Collapsed += (_, _) => _pasteExpanded = false;
        return pasteExp;
    }

    private Expander BuildOptionsExpander()
    {
        var s = _settings;

        // Настройки отбора и лимитов.
        var optsStack = new StackPanel();

        optsStack.Children.Add(ModUi.Row(
            "Сразу включать папку в пул VPN при добавлении",
            ModUi.Switch(s.EnableInVpnPool, on =>
            {
                SaveSettings(_settings with { EnableInVpnPool = on });
            }),
            subtitle: null,
            info: "При нажатии «+ В VPN» или «Добавить все» папка «Бесплатные (Коллектор)» сразу включается в работу на вкладке «VPN»."));
        optsStack.Children.Add(ModUi.RowLine());

        optsStack.Children.Add(ModUi.Row(
            "Исключать выход в РФ (RU)",
            ModUi.Switch(s.ExcludeRussia, on => SaveSettings(_settings with { ExcludeRussia = on })),
            subtitle: null,
            info: "Отбрасывает узлы, у которых реальная страна выхода по проверке оказалась RU."));
        optsStack.Children.Add(ModUi.RowLine());

        optsStack.Children.Add(ModUi.Row(
            "Проверять передачу данных (256 КБ, защита от ТСПУ 32 КБ)",
            ModUi.Switch(s.VerifyRealTraffic, on => SaveSettings(_settings with { VerifyRealTraffic = on })),
            subtitle: null,
            info: "Обязательно скачивает 256 КБ в том же проходе: отсекает узлы, которые отвечают на пинг, но зависают на ~16–32 КБ на ТСПУ, и сразу показывает скорость."));
        optsStack.Children.Add(ModUi.RowLine());

        optsStack.Children.Add(ModUi.Row(
            "Отсекать голый Shadowsocks",
            ModUi.Switch(s.SkipPlainShadowsocks, on => SaveSettings(_settings with { SkipPlainShadowsocks = on })),
            subtitle: null,
            info: "Прямой Shadowsocks на зарубежных хостингах ТСПУ часто замораживает на 32 КБ, поэтому по умолчанию приоритет отдаётся VLESS REALITY / TLS, Trojan и Hysteria2."));
        optsStack.Children.Add(ModUi.RowLine());

        optsStack.Children.Add(ModUi.Row(
            "Только с TLS или REALITY (для VLESS/VMess)",
            ModUi.Switch(s.RequireTlsOrReality, on => SaveSettings(_settings with { RequireTlsOrReality = on })),
            subtitle: null,
            info: "Отсекает незашифрованные узлы VLESS/VMess с security=none."));
        optsStack.Children.Add(ModUi.RowLine());

        optsStack.Children.Add(ModUi.Row(
            "Определять страну выхода и ставить флаг",
            ModUi.Switch(s.DetectCountry, on => SaveSettings(_settings with { DetectCountry = on })),
            subtitle: null,
            info: "После пинга узнаёт код страны через cloudflare.com/cdn-cgi/trace и переименовывает сервер."));
        optsStack.Children.Add(ModUi.RowLine());

        optsStack.Children.Add(ModUi.Row(
            "Этап 2: строгий отбор по скорости (512 КБ)",
            ModUi.Switch(s.MeasureSpeed, on => SaveSettings(_settings with { MeasureSpeed = on })),
            subtitle: null,
            info: "Дополнительно скачивает 512 КБ для лучших выживших и отбрасывает серверы медленнее заданного порога."));
        optsStack.Children.Add(ModUi.RowLine());

        int[] candidateChoices = [100, 200, 350, 500, 750];
        int candIdx = Array.IndexOf(candidateChoices, s.MaxCandidatesPerRun);
        if (candIdx < 0) candIdx = 2;
        optsStack.Children.Add(ModUi.Row(
            "Максимум кандидатов за один поиск",
            ModUi.ComboBox(
                candidateChoices.Select(v => v.ToString(CultureInfo.InvariantCulture)),
                candIdx,
                idx => SaveSettings(_settings with { MaxCandidatesPerRun = candidateChoices[idx] })),
            subtitle: null,
            info: "Быстрый TCP-предфильтр за пару секунд отсеивает мёртвые порты, а выжившие проверяются пачками по 80 серверов внутри одного sing-box."));
        optsStack.Children.Add(ModUi.RowLine());

        int[] keepChoices = [10, 20, 35, 50];
        int keepIdx = Array.IndexOf(keepChoices, s.MaxAliveToKeep);
        if (keepIdx < 0) keepIdx = 1;
        optsStack.Children.Add(ModUi.Row(
            "Сколько лучших серверов показывать",
            ModUi.ComboBox(
                keepChoices.Select(v => v.ToString(CultureInfo.InvariantCulture)),
                keepIdx,
                idx => SaveSettings(_settings with { MaxAliveToKeep = keepChoices[idx] }))));
        optsStack.Children.Add(ModUi.RowLine());

        int[] parChoices = [8, 16, 24, 32];
        int parIdx = Array.IndexOf(parChoices, s.Parallelism);
        if (parIdx < 0) parIdx = 2;
        optsStack.Children.Add(ModUi.Row(
            "Параллельных проверок (пакетный sing-box)",
            ModUi.ComboBox(
                parChoices.Select(v => v.ToString(CultureInfo.InvariantCulture)),
                parIdx,
                idx => SaveSettings(_settings with { Parallelism = parChoices[idx] }))));
        optsStack.Children.Add(ModUi.RowLine());

        int[] refreshHours = [0, 6, 12, 24];
        string[] refreshLabels = ["Выключено (вручную)", "Каждые 6 часов", "Каждые 12 часов", "Раз в сутки"];
        int refIdx = Array.IndexOf(refreshHours, s.AutoRefreshHours);
        if (refIdx < 0) refIdx = 0;
        optsStack.Children.Add(ModUi.Row(
            "Фоновое обновление списка",
            ModUi.ComboBox(
                refreshLabels,
                refIdx,
                idx => SaveSettings(_settings with { AutoRefreshHours = refreshHours[idx] })),
            subtitle: null,
            info: "Перепроверяет источники в фоне и обновляет список на странице мода; добавление на вкладку «VPN» остаётся за вами."));

        var optsExp = ModUi.Expander("Фильтры и лимиты проверки", optsStack, isExpanded: _optionsExpanded);
        optsExp.Expanded += (_, _) => _optionsExpanded = true;
        optsExp.Collapsed += (_, _) => _optionsExpanded = false;
        return optsExp;
    }

    /// <summary>
    /// Строка сервера с нативной плиткой флага страны слева (как на вкладке «VPN»),
    /// чистым названием без сырых эмодзи и блоком бейджей/кнопок справа.
    /// </summary>
    private static Grid BuildServerRow(
        IModProxyTools tools,
        string? countryCode,
        string title,
        string subtitle,
        UIElement rightControl)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var flagTile = BuildFlagTile(tools, countryCode, width: 32, height: 22);
        flagTile.Margin = new Thickness(0, 0, 12, 0);
        Grid.SetColumn(flagTile, 0);
        grid.Children.Add(flagTile);

        var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        center.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var cap = ModUi.Caption(subtitle);
        cap.Margin = new Thickness(0, 3, 0, 0);
        center.Children.Add(cap);
        Grid.SetColumn(center, 1);
        grid.Children.Add(center);

        if (rightControl is FrameworkElement fe)
            fe.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(rightControl, 2);
        grid.Children.Add(rightControl);

        return grid;
    }

    private static StackPanel BuildCountryFilterContent(IModProxyTools tools, string code, int count, bool active)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var fgKey = active ? "OnAccent" : "Text";

        if (code == "??")
        {
            var globe = ModUi.Icon(ModIcon.FromGlyph("\uE774"), size: 13, brushKey: fgKey);
            globe.Margin = new Thickness(0, 0, 6, 0);
            row.Children.Add(globe);

            var label = new TextBlock { Text = $"Другие ({count})", VerticalAlignment = VerticalAlignment.Center };
            label.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
            row.Children.Add(label);
            return row;
        }

        var flagIcon = TryGetCountryFlagIcon(tools, code);
        if (flagIcon?.Image is not null)
        {
            var tile = BuildFlagTile(tools, code, width: 20, height: 14);
            tile.Margin = new Thickness(0, 0, 6, 0);
            row.Children.Add(tile);
        }

        var text = new TextBlock
        {
            Text = $"{CollectorEngine.CountryDisplayName(code)} ({count})",
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        row.Children.Add(text);
        return row;
    }

    /// <summary>
    /// Рисует плитку флага точно в стиле <c>VpnView</c> (картинка из <c>Assets\flags\</c>
    /// в рамке 1,5), а при отсутствии картинки — компактный код страны либо иконку глобуса
    /// из системного шрифта значков Windows (без сырых эмодзи, которые Windows не рисует).
    /// </summary>
    private static FrameworkElement BuildFlagTile(IModProxyTools tools, string? countryCode, double width, double height)
    {
        var flagIcon = TryGetCountryFlagIcon(tools, countryCode);
        if (flagIcon?.Image is { } bmp)
        {
            var host = new Grid { Width = width, Height = height, VerticalAlignment = VerticalAlignment.Center };
            var fill = new Border
            {
                Margin = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Background = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill },
            };
            RenderOptions.SetBitmapScalingMode(fill, BitmapScalingMode.HighQuality);

            var edge = new Border
            {
                CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(1.5),
            };
            edge.SetResourceReference(Border.BorderBrushProperty, "Border");

            host.Children.Add(fill);
            host.Children.Add(edge);
            return host;
        }

        var fallback = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1.5),
            VerticalAlignment = VerticalAlignment.Center,
        };
        fallback.SetResourceReference(Border.BackgroundProperty, "Raised");
        fallback.SetResourceReference(Border.BorderBrushProperty, "Border");

        if (!string.IsNullOrWhiteSpace(countryCode) && countryCode.Length == 2 && countryCode != "??")
        {
            var codeText = new TextBlock
            {
                Text = countryCode.ToUpperInvariant(),
                FontSize = height <= 16 ? 9 : 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            codeText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            fallback.Child = codeText;
        }
        else
        {
            fallback.Child = ModUi.Icon(ModIcon.FromGlyph("\uE774"), size: height <= 16 ? 10 : 13, brushKey: "Muted");
        }

        return fallback;
    }

    private static ModIcon? TryGetCountryFlagIcon(IModProxyTools tools, string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode) || countryCode.Length != 2 || countryCode == "??")
            return null;

        try
        {
            return GetCountryFlagIconCore(tools, countryCode);
        }
        catch (MissingMethodException) { return null; }
        catch (TypeLoadException) { return null; }
        catch { return null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModIcon? GetCountryFlagIconCore(IModProxyTools tools, string countryCode) =>
        tools.GetCountryFlagIcon(countryCode);

    private void SaveSettings(CollectorSettings next)
    {
        var normalized = next.Normalize();
        _settings = normalized;
        if (_context is not null)
        {
            try { normalized.Save(_context.Mod.DataDirectory); }
            catch { }
        }
    }

    private void NotifyUi(CollectorUiRefresh kind = CollectorUiRefresh.All)
    {
        try { UiRefreshRequested?.Invoke(kind); } catch { }
    }

    private static IModProxyTools? TryGetProxyTools(IModContext context)
    {
        try
        {
            return GetProxyToolsCore(context);
        }
        catch (MissingMethodException) { return null; }
        catch (TypeLoadException) { return null; }
        catch { return null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IModProxyTools? GetProxyToolsCore(IModContext context) => context.ProxyTools;

    private static IReadOnlyList<ModProxyCandidate> TryReadOwnSubscription(IModProxyTools tools)
    {
        try
        {
            return ReadOwnSubscriptionCore(tools);
        }
        catch (MissingMethodException) { return []; }
        catch (TypeLoadException) { return []; }
        catch { return []; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IReadOnlyList<ModProxyCandidate> ReadOwnSubscriptionCore(IModProxyTools tools) =>
        tools.ReadOwnSubscription();

    private static IWebProxy? TryGetTunnelProxy(IModContext context)
    {
        try
        {
            return GetTunnelProxyCore(context);
        }
        catch (MissingMethodException) { return null; }
        catch (TypeLoadException) { return null; }
        catch { return null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IWebProxy? GetTunnelProxyCore(IModContext context) => context.GetTunnelProxy();
}

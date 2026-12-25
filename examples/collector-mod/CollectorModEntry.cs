using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NetZapret.ModApi;

namespace NetZapret.CollectorMod;

/// <summary>
/// Точка входа мода «Коллектор бесплатных VPN» для NetZapret.
/// Собирает и просеивает публичные конфигурации через единый парсер и пробник хоста
/// (<see cref="IModProxyTools"/>), сохраняя очищенный список как собственную локальную
/// подписку на вкладке «VPN».
/// </summary>
public sealed class CollectorModEntry : IMod
{
    private const string TabId = "collector";

    // Векторная воронка/фильтр с узлами — перекрашивается под активную тему NetZapret.
    private const string FunnelSvg =
        "M 3,4 H 21 L 14.5,12.2 V 19 L 9.5,21 V 12.2 Z";

    private readonly CollectorEngine _engine = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly object _stateSync = new();

    private IModContext? _context;
    private CollectorSettings _settings = new();
    private HttpClient? _http;
    private CancellationTokenSource? _lifetimeCts;
    private CancellationTokenSource? _activeRunCts;
    private volatile bool _disposed;
    private bool _running;
    private CollectorProgress? _progress;
    private string _pastedTextDraft = string.Empty;

    private event Action? UiRefreshRequested;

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
            Tooltip = "Сбор, проверка и фильтрация бесплатных конфигураций VPN в локальную подписку",
        });

        context.RegisterSearchTask(new ModSearchTask(
            Id: "open-collector",
            Title: "Коллектор бесплатных VPN — сбор и проверка живых серверов",
            Keywords: "коллектор бесплатные vpn vless vair подписка публичные серверы просеять",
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

    internal Task<CollectorRunResult> RunCollectionAsync(string? pastedText = null, CancellationToken externalCt = default) =>
        RunCollectionCoreAsync(pastedText, externalCt);

    private async Task<CollectorRunResult> RunCollectionCoreAsync(string? pastedText, CancellationToken externalCt)
    {
        var context = _context;
        if (_disposed || context is null)
            return new CollectorRunResult { Ok = false, Summary = "Мод не инициализирован." };

        var tools = TryGetProxyTools(context);
        if (tools is null)
            return new CollectorRunResult { Ok = false, Summary = "Эта версия NetZapret не поддерживает фасад ProxyTools — обновите программу." };

        if (!await _runGate.WaitAsync(0, externalCt).ConfigureAwait(false))
            return new CollectorRunResult { Ok = false, Summary = "Сбор уже выполняется." };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCts?.Token ?? CancellationToken.None,
            externalCt);

        lock (_stateSync)
        {
            _activeRunCts = linked;
            _running = true;
            _progress = new CollectorProgress("fetch", "Запуск сбора…", 0, 1, 0);
        }

        NotifyUi();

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
                    NotifyUi();
                },
                linked.Token).ConfigureAwait(false);

            var outcomeById = result.SourceOutcomes.ToDictionary(o => o.SourceId, StringComparer.OrdinalIgnoreCase);
            var updatedSources = _settings.Sources.Select(s =>
                outcomeById.TryGetValue(s.Id, out var o)
                    ? s with { LastCount = o.ParsedCount, LastError = o.Error }
                    : s).ToList();

            var updated = _settings with
            {
                Sources = updatedSources,
                LastRunAt = DateTimeOffset.Now,
                LastParsedCount = result.TotalParsed,
                LastProbedCount = result.TotalProbed,
                LastAliveCount = result.TotalAlive,
                LastSavedCount = result.SavedCount,
                LastRejectedByCheckCount = result.RejectedBySingBoxCount,
                LastSummary = result.Summary,
                LastAliveItems = result.Ok ? result.AliveItems.ToList() : _settings.LastAliveItems,
            };

            SaveSettings(updated);
            context.Log(result.Summary);

            if (result.Ok && updated.EnableInVpnPool)
                context.OfferEnginesRestart("обновлён список серверов коллектора");

            return result;
        }
        catch (OperationCanceledException)
        {
            var msg = "Сбор остановлен.";
            SaveSettings(_settings with { LastSummary = msg });
            return new CollectorRunResult { Ok = false, Summary = msg };
        }
        catch (Exception ex)
        {
            var msg = "Ошибка сбора: " + ex.GetType().Name;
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
            NotifyUi();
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

                    await RunCollectionCoreAsync(null, ct).ConfigureAwait(false);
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
            return [new ModDoctorItem("Коллектор: подписка ещё не собиралась (запустите вручную во вкладке «Коллектор»).", ModDoctorLevel.Ok)];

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
            Description: "Возвращает число источников, итог последнего сбора и состояние собственной локальной подписки.",
            RequiresControl: false,
            Execute: (_, _) =>
            {
                var sub = TryGetProxyTools(context)?.GetOwnSubscription();
                var data = JsonSerializer.Serialize(new
                {
                    running = _running,
                    sourcesTotal = _settings.Sources.Count,
                    sourcesEnabled = _settings.Sources.Count(s => s.Enabled),
                    lastRunAt = _settings.LastRunAt,
                    lastSavedCount = _settings.LastSavedCount,
                    lastSummary = _settings.LastSummary,
                    subscriptionExists = sub?.Exists ?? false,
                    subscriptionInPool = sub?.InPool ?? false,
                    subscriptionServers = sub?.ServerCount ?? 0,
                });
                return Task.FromResult(new ModAutomationActionResult(
                    true,
                    _settings.LastSummary ?? "Сбор ещё не запускался.",
                    data));
            }));

        context.RegisterAutomationAction(new ModAutomationAction(
            Id: "run",
            Title: "Запустить сбор и проверку бесплатных VPN",
            Description: "Собирает конфигурации из включённых источников, проверяет через sing-box и обновляет локальную подписку коллектора.",
            RequiresControl: true,
            Execute: async (_, ct) =>
            {
                var res = await RunCollectionCoreAsync(null, ct).ConfigureAwait(false);
                return new ModAutomationActionResult(res.Ok, res.Summary);
            }));

        context.RegisterAutomationAction(new ModAutomationAction(
            Id: "clear",
            Title: "Удалить подписку коллектора",
            Description: "Удаляет собственную локальную подписку коллектора из вкладки «VPN» и с диска.",
            RequiresControl: true,
            Execute: (_, _) =>
            {
                bool removed = TryGetProxyTools(context)?.RemoveOwnSubscription() == true;
                SaveSettings(_settings with { LastAliveItems = [], LastSavedCount = 0, LastSummary = "Подписка коллектора удалена." });
                NotifyUi();
                return Task.FromResult(new ModAutomationActionResult(
                    true,
                    removed ? "Подписка коллектора удалена." : "Собственной подписки не было."));
            }));
    }

    private FrameworkElement BuildView()
    {
        var root = new StackPanel { MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Left };

        void Rebuild()
        {
            if (_disposed)
                return;

            root.Children.Clear();
            PopulateView(root);
        }

        void OnRefresh()
        {
            if (_disposed)
                return;
            try
            {
                root.Dispatcher.BeginInvoke(Rebuild);
            }
            catch
            {
            }
        }

        root.Loaded += (_, _) =>
        {
            UiRefreshRequested += OnRefresh;
            Rebuild();
        };
        root.Unloaded += (_, _) => UiRefreshRequested -= OnRefresh;

        PopulateView(root);
        return ModUi.PageScroll(root);
    }

    private void PopulateView(StackPanel root)
    {
        var context = _context;
        var tools = context is not null ? TryGetProxyTools(context) : null;
        var s = _settings;

        bool isRunning;
        CollectorProgress? progress;
        lock (_stateSync)
        {
            isRunning = _running;
            progress = _progress;
        }

        root.Children.Add(ModUi.Title("Коллектор бесплатных VPN"));

        var subCaption = ModUi.Caption(
            "Собирает публичные списки конфигураций, отсеивает мёртвые реальным пингом через sing-box и сохраняет чистую локальную подписку на вкладку «VPN».");
        subCaption.Margin = new Thickness(0, 4, 0, 14);
        root.Children.Add(subCaption);

        // Предупреждение о сторонних бесплатных узлах (docs/ideas.md №32).
        var warnPanel = new StackPanel { Orientation = Orientation.Horizontal };
        var warnBadge = ModUi.Badge("Сторонние узлы", ModBadgeTone.Warn);
        warnBadge.Margin = new Thickness(0, 0, 12, 0);
        warnPanel.Children.Add(warnBadge);
        var warnText = ModUi.Caption(
            "Публичные бесплатные серверы принадлежат неизвестным третьим лицам, часто меняются и могут попадать под капчи. "
            + "Не вводите через них чувствительные пароли и банковские данные без HTTPS; по умолчанию собранная подписка не включается в пул сама.");
        warnPanel.Children.Add(warnText);
        var warnCard = ModUi.Card(warnPanel, borderBrushKey: "Warn", padding: new Thickness(14, 12, 14, 12));
        warnCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(warnCard);

        if (tools is null)
        {
            var compatCard = ModUi.Card(
                ModUi.Caption("Эта версия NetZapret ещё не предоставляет фасад ProxyTools. Обновите NetZapret для работы коллектора."),
                borderBrushKey: "Danger");
            root.Children.Add(compatCard);
            return;
        }

        // Карточка статуса и действий.
        var statusStack = new StackPanel();
        var subInfo = tools.GetOwnSubscription();

        var topRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        if (isRunning)
        {
            var stopBtn = ModUi.DangerButton("Остановить", StopCollection, ModIcon.FromGlyph("\uE71A"));
            stopBtn.Margin = new Thickness(0, 0, 10, 0);
            topRow.Children.Add(stopBtn);
        }
        else
        {
            var runBtn = ModUi.PrimaryButton(
                "Собрать и проверить",
                () => _ = RunCollectionCoreAsync(string.IsNullOrWhiteSpace(_pastedTextDraft) ? null : _pastedTextDraft, CancellationToken.None),
                ModIcon.FromGlyph("\uE72C"));
            runBtn.Margin = new Thickness(0, 0, 10, 0);
            topRow.Children.Add(runBtn);
        }

        var openVpnBtn = ModUi.GhostButton(
            "Открыть «VPN»",
            () => context?.OpenSection("vpn"),
            ModIcon.FromGlyph("\uE705"));
        openVpnBtn.Margin = new Thickness(0, 0, 10, 0);
        topRow.Children.Add(openVpnBtn);

        if (subInfo.Exists && !isRunning)
        {
            var clearBtn = ModUi.DangerButton(
                "Удалить подписку",
                () =>
                {
                    tools.RemoveOwnSubscription();
                    SaveSettings(_settings with
                    {
                        LastAliveItems = [],
                        LastSavedCount = 0,
                        LastSummary = "Локальная подписка коллектора удалена.",
                    });
                    NotifyUi();
                },
                ModIcon.FromGlyph("\uE74D"));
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
            statusStack.Children.Add(ModUi.Caption(progress.Message));
        }
        else
        {
            var badgeLine = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            var subBadge = subInfo.Exists
                ? ModUi.Badge(
                    $"Подписка «{subInfo.Name}»: {subInfo.ServerCount} серв. · {(subInfo.InPool ? "в пуле" : "выключена")}",
                    subInfo.InPool ? ModBadgeTone.Accent : ModBadgeTone.Neutral)
                : ModUi.Badge("Подписка ещё не создана", ModBadgeTone.Neutral);
            subBadge.Margin = new Thickness(0, 0, 8, 4);
            badgeLine.Children.Add(subBadge);

            if (s.LastRunAt is { } when)
            {
                var timeBadge = ModUi.Badge($"Последний сбор: {when.ToLocalTime():dd.MM HH:mm}", ModBadgeTone.Neutral);
                timeBadge.Margin = new Thickness(0, 0, 8, 4);
                badgeLine.Children.Add(timeBadge);
            }

            statusStack.Children.Add(badgeLine);

            if (!string.IsNullOrWhiteSpace(s.LastSummary))
                statusStack.Children.Add(ModUi.Caption(s.LastSummary));
        }

        var statusCard = ModUi.Card(statusStack);
        statusCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(statusCard);

        // Последние найденные живые серверы (без секретов).
        if (s.LastAliveItems.Count > 0)
        {
            var heading = ModUi.SectionHeading($"Живые серверы ({s.LastAliveItems.Count})");
            heading.Margin = new Thickness(0, 4, 0, 8);
            root.Children.Add(heading);

            var listStack = new StackPanel();
            int shown = 0;
            foreach (var item in s.LastAliveItems.Take(25))
            {
                if (shown++ > 0)
                    listStack.Children.Add(ModUi.RowLine());

                var right = new StackPanel { Orientation = Orientation.Horizontal };
                var latTone = item.LatencyMs <= 400 ? ModBadgeTone.Accent : item.LatencyMs <= 1200 ? ModBadgeTone.Neutral : ModBadgeTone.Warn;
                var latBadge = ModUi.Badge($"{item.LatencyMs} мс", latTone);
                right.Children.Add(latBadge);

                if (item.DownloadMbps is { } mbps)
                {
                    var spBadge = ModUi.Badge(string.Create(CultureInfo.InvariantCulture, $"{mbps:0.#} Мбит/с"), ModBadgeTone.Accent);
                    spBadge.Margin = new Thickness(6, 0, 0, 0);
                    right.Children.Add(spBadge);
                }

                listStack.Children.Add(ModUi.Row(
                    item.Tag,
                    right,
                    subtitle: $"{item.Protocol.ToUpperInvariant()} · {item.Security} · {item.Host}:{item.Port}"));
            }

            if (s.LastAliveItems.Count > 25)
            {
                var more = ModUi.Caption($"Показано 25 из {s.LastAliveItems.Count}. Полный список — на вкладке «VPN».");
                more.Margin = new Thickness(0, 10, 0, 0);
                listStack.Children.Add(more);
            }

            var aliveCard = ModUi.Card(listStack);
            aliveCard.Margin = new Thickness(0, 0, 0, 14);
            root.Children.Add(aliveCard);
        }

        // Карточка источников.
        var srcHeading = ModUi.SectionHeading($"Источники ({s.Sources.Count(x => x.Enabled)} из {s.Sources.Count} вкл.)");
        srcHeading.Margin = new Thickness(0, 4, 0, 8);
        root.Children.Add(srcHeading);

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
                NotifyUi();
            });
            controls.Children.Add(sw);

            if (!src.BuiltIn)
            {
                var del = ModUi.IconButton(ModIcon.FromGlyph("\uE74D"), () =>
                {
                    var list = _settings.Sources.Where(x => x.Id != src.Id).ToList();
                    SaveSettings(_settings with { Sources = list });
                    NotifyUi();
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
            string.Empty,
            "https://… ссылка на список или путь к локальному файлу",
            clearable: true);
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
            SaveSettings(_settings with { Sources = [.. _settings.Sources, entry] });
            NotifyUi();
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
                NotifyUi();
            }
        }, ModIcon.FromGlyph("\uE8E5"));
        addRow.Children.Add(addFileBtn);

        srcStack.Children.Add(addRow);

        var srcCard = ModUi.Card(srcStack);
        srcCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(srcCard);

        // Вставка произвольного текста/поста Telegram для быстрого просеивания.
        var pasteBox = ModUi.TextBox(
            _pastedTextDraft,
            "Вставьте сюда пост Telegram, Markdown или список ссылок — они проверятся при нажатии «Собрать и проверить»",
            text => _pastedTextDraft = text);
        pasteBox.AcceptsReturn = true;
        pasteBox.TextWrapping = TextWrapping.Wrap;
        pasteBox.MinHeight = 76;
        pasteBox.MaxHeight = 160;
        pasteBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

        var pasteExp = ModUi.Expander(
            "Просеять вставленный текст или пост Telegram",
            pasteBox,
            isExpanded: !string.IsNullOrWhiteSpace(_pastedTextDraft),
            info: "Ссылки извлекаются автоматически из любого текста, Markdown и склеенных строк, а затем проходят ту же проверку через sing-box.");
        pasteExp.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(pasteExp);

        // Настройки отбора и лимитов.
        var optsStack = new StackPanel();

        optsStack.Children.Add(ModUi.Row(
            "Сразу включать подписку в пул VPN",
            ModUi.Switch(s.EnableInVpnPool, on =>
            {
                SaveSettings(_settings with { EnableInVpnPool = on });
            }),
            subtitle: null,
            info: "Если выключено (по умолчанию), подписка появится на вкладке «VPN» выключенной — её можно включить вручную."));
        optsStack.Children.Add(ModUi.RowLine());

        optsStack.Children.Add(ModUi.Row(
            "Исключать выход в РФ (RU)",
            ModUi.Switch(s.ExcludeRussia, on => SaveSettings(_settings with { ExcludeRussia = on })),
            subtitle: null,
            info: "Отбрасывает узлы, у которых реальная страна выхода по проверке оказалась RU."));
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
            "Этап 2: лёгкий замер скорости (512 КБ)",
            ModUi.Switch(s.MeasureSpeed, on => SaveSettings(_settings with { MeasureSpeed = on })),
            subtitle: null,
            info: "Для лучших по пингу серверов скачивает 512 КБ через прокси и отбирает те, что быстрее порога."));
        optsStack.Children.Add(ModUi.RowLine());

        int[] candidateChoices = [30, 60, 100, 200];
        int candIdx = Array.IndexOf(candidateChoices, s.MaxCandidatesPerRun);
        if (candIdx < 0) candIdx = 1;
        optsStack.Children.Add(ModUi.Row(
            "Максимум кандидатов за один прогон",
            ModUi.ComboBox(
                candidateChoices.Select(v => v.ToString(CultureInfo.InvariantCulture)),
                candIdx,
                idx => SaveSettings(_settings with { MaxCandidatesPerRun = candidateChoices[idx] })),
            subtitle: null,
            info: "Кандидаты берутся равномерно из всех включённых источников, чтобы не перегружать домашний канал."));
        optsStack.Children.Add(ModUi.RowLine());

        int[] keepChoices = [10, 20, 35, 50];
        int keepIdx = Array.IndexOf(keepChoices, s.MaxAliveToKeep);
        if (keepIdx < 0) keepIdx = 1;
        optsStack.Children.Add(ModUi.Row(
            "Сколько лучших серверов сохранить",
            ModUi.ComboBox(
                keepChoices.Select(v => v.ToString(CultureInfo.InvariantCulture)),
                keepIdx,
                idx => SaveSettings(_settings with { MaxAliveToKeep = keepChoices[idx] }))));
        optsStack.Children.Add(ModUi.RowLine());

        int[] parChoices = [2, 4, 6, 8, 10];
        int parIdx = Array.IndexOf(parChoices, s.Parallelism);
        if (parIdx < 0) parIdx = 2;
        optsStack.Children.Add(ModUi.Row(
            "Параллельных проверок sing-box",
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
            "Фоновое автообновление",
            ModUi.ComboBox(
                refreshLabels,
                refIdx,
                idx => SaveSettings(_settings with { AutoRefreshHours = refreshHours[idx] })),
            subtitle: null,
            info: "Запускается только если до этого сбор уже запускался вручную и окно активно."));

        var optsExp = ModUi.Expander("Фильтры и лимиты проверки", optsStack, isExpanded: false);
        optsExp.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(optsExp);
    }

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

    private void NotifyUi()
    {
        try { UiRefreshRequested?.Invoke(); } catch { }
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

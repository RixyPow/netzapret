using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NetZapret.ModApi;

namespace NetZapret.AdBlockMod;

/// <summary>
/// Точка входа официального мода AdBlock (DNS) для NetZapret.
/// Блокирует рекламу и трекеры на уровне DNS внутри <c>sing-box</c> через локальные
/// бинарные <c>rule_set</c> с поддержкой исключений для сайтов и горячей перезагрузки без разрыва VPN.
/// </summary>
public sealed class AdBlockModEntry : IMod
{
    private const string TabId = "adblock";

    // Векторный щит с перечёркнутым кругом — перекрашивается под активную тему NetZapret.
    private const string ShieldSvg =
        "M 12,2 L 4,5.2 V 11.4 C 4,16.5 7.4,21 12,22.4 C 16.6,21 20,16.5 20,11.4 V 5.2 Z " +
        "M 12,7.2 A 4.8,4.8 0 1 0 12,16.8 A 4.8,4.8 0 1 0 12,7.2 Z " +
        "M 9.1,10.2 L 13.8,14.9 A 3.3,3.3 0 0 1 9.1,10.2 Z " +
        "M 14.9,13.8 L 10.2,9.1 A 3.3,3.3 0 0 1 14.9,13.8 Z";

    private readonly AdBlockCompiler _compiler = new();
    private readonly SemaphoreSlim _workGate = new(1, 1);
    private readonly object _stateSync = new();

    private IModContext? _context;
    private AdBlockSettings _settings = new();
    private HttpClient? _http;
    private CancellationTokenSource? _lifetimeCts;
    private EngineRuntimeState _cachedEngineState;
    private volatile bool _disposed;
    private bool _isUpdating;
    private bool _hostSupportsNeedsDnsEngine;
    private int _browserDohChecked;
    private int _engineStateRefreshing;
    private string? _lastStatusNote;
    private string? _browserDohWarning;

    private event Action? UiRefreshRequested;

    /// <summary>Отключает фоновый таймер автообновления (используется в модульных тестах).</summary>
    internal bool DisableAutoUpdateLoop { get; set; }

    public void Initialize(IModContext context)
    {
        _disposed = false;
        _context = context;
        _settings = AdBlockSettings.Load(context.Mod.DataDirectory);
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        _lifetimeCts = new CancellationTokenSource();

        // Мгновенно гарантируем валидные файлы rule_set на диске, чтобы хук sing-box
        // мог подключить их сразу, не замораживая поток окна при запуске (App.OnStartup).
        // Проверка актуальности, прогрев индекса и (при необходимости) перекомпиляция .srs
        // выполняются в фоне под _workGate.
        _compiler.EnsureHookFiles(context.Mod.DataDirectory, _settings.BlockInRoute);

        context.RegisterSingBoxHook(hook =>
        {
            var files = _compiler.EnsureHookFiles(context.Mod.DataDirectory, _settings.BlockInRoute);
            AdBlockSingBoxHook.Apply(hook, files);
        });

        var shieldIcon = ModIcon.FromGeometry(ShieldSvg);

        context.RegisterTab(new ModTab(
            Id: TabId,
            Title: "AdBlock",
            Glyph: "\uEA18",
            CreateView: BuildView)
        {
            Icon = shieldIcon,
            Placement = new ModTabPlacement(AnchorSection: "dns", Position: ModTabPosition.After),
            Tooltip = "DNS-блокировка рекламы и трекеров внутри sing-box с исключениями для сайтов",
        });

        context.RegisterSearchTask(new ModSearchTask(
            Id: "open-adblock",
            Title: "AdBlock (DNS) — списки и исключения для сайтов",
            Keywords: "adblock реклама блокировка dns исключения белый список adguard oisd",
            OnSelect: () => context.OpenSection($"mod:{context.Mod.Id}:{TabId}"),
            SectionLabel: "AdBlock",
            Icon: shieldIcon));

        context.RegisterTrayItem(new ModTrayItem(
            Id: "open-adblock",
            Title: "Открыть AdBlock (DNS)",
            OnClick: () => context.OpenSection($"mod:{context.Mod.Id}:{TabId}"),
            Icon: shieldIcon));

        context.RegisterTrayItem(new ModTrayItem(
            Id: "toggle-adblock",
            Title: "Вкл / выкл AdBlock",
            OnClick: () => _ = ToggleEnabledAsync(!_settings.Enabled),
            Icon: ModIcon.FromGlyph("\uE7E8")));

        context.RegisterDoctorCheck("AdBlock (DNS)", RunDoctorCheck);
        TrySetNeedsDnsEngine(context, _settings.Enabled);
        TryRegisterAutomationActions(context);
        UpdateBadge();

        var lifeToken = _lifetimeCts.Token;
        // Обязательно через Task.Run: _workGate на старте свободен, и прямой вызов
        // продолжил бы EnsureUpToDate синхронно на потоке окна после мгновенного WaitAsync
        // (живой замер 09.12: фриз запуска окна 7 715 мс).
        _ = Task.Run(() => StartInitialSyncAsync(context, lifeToken), lifeToken);

        if (!DisableAutoUpdateLoop)
            StartBackgroundAutoUpdateLoop(lifeToken);

        context.Log($"загружен (вкл={_settings.Enabled}, доменов={_settings.CompiledBlockedCount}, исключений={_settings.Exceptions.Count})");
    }

    private async Task StartInitialSyncAsync(IModContext context, CancellationToken ct)
    {
        bool entered = false;
        try
        {
            await WaitWorkGateOnPoolAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed || ct.IsCancellationRequested)
                return;

            var built = _compiler.EnsureUpToDate(context.Mod.DataDirectory, _settings, log: context.Log);
            if (_disposed || ct.IsCancellationRequested)
                return;

            if (built.Ok)
            {
                _settings = _settings with
                {
                    CompiledBlockedCount = built.BlockedCount,
                    CompiledListAllowedCount = built.ListAllowedCount,
                };
            }

            var engineState = EvaluateAndCacheEngineState();
            if (!_disposed && _settings.Enabled && engineState.SupervisorAlive && (!engineState.DnsEngineRunning || !engineState.HookInConfig))
                context.OfferEnginesRestart("подключение AdBlock (DNS) в движок sing-box");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
                context.Log($"ошибка фоновой подготовки: {ex.GetBaseException().Message}");
        }
        finally
        {
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }
    }

    public void Shutdown()
    {
        _disposed = true;
        UiRefreshRequested = null;

        var cts = _lifetimeCts;
        try { cts?.Cancel(); } catch (Exception) { }

        // Освобождаем CTS и HttpClient, если фоновых операций под _workGate нет;
        // если фоновая операция не успела отмениться за 500 мс — обнуляем ссылки,
        // чтобы не провоцировать ObjectDisposedException в отменяемой задаче.
        if (_workGate.Wait(500))
        {
            try
            {
                _lifetimeCts = null;
                try { cts?.Dispose(); } catch (Exception) { }

                var http = Interlocked.Exchange(ref _http, null);
                try { http?.Dispose(); } catch (Exception) { }
            }
            finally
            {
                _workGate.Release();
            }
        }
        else
        {
            _lifetimeCts = null;
            var http = Interlocked.Exchange(ref _http, null);
            try { http?.CancelPendingRequests(); } catch (Exception) { }
        }
    }

    public FrameworkElement CreateSettingsView() => BuildView();

    // Изолированный метод с NoInlining нужен для обратной совместимости с NetZapret 1.7–1.11.0,
    // где метода GetTunnelProxy ещё нет в IModContext.
    private IWebProxy? TryGetTunnelProxy()
    {
        var context = _context;
        if (context is null)
            return null;

        try
        {
            return GetTunnelProxyCore(context);
        }
        catch (MissingMethodException)
        {
            return null;
        }
        catch (TypeLoadException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IWebProxy? GetTunnelProxyCore(IModContext context) => context.GetTunnelProxy();

    // Изолированный метод с NoInlining нужен для обратной совместимости с NetZapret 1.7.1,
    // где RegisterAutomationAction ещё нет в IModContext.
    private void TryRegisterAutomationActions(IModContext context)
    {
        try
        {
            RegisterAutomationActionsCore(context);
        }
        catch (MissingMethodException)
        {
        }
        catch (TypeLoadException)
        {
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RegisterAutomationActionsCore(IModContext context)
    {
        var jsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };

        context.RegisterAutomationAction(new ModAutomationAction(
            Id: "status",
            Title: "Состояние AdBlock (DNS)",
            Description: "Возвращает статус DNS-блокировщика: включён ли, активен ли хук в singbox.json, запущен ли DNS-движок, число правил, исключения и чёрный список.",
            RequiresControl: false,
            Execute: (_, _) =>
            {
                var engine = EvaluateEngineState();
                var payload = new
                {
                    enabled = _settings.Enabled,
                    supervisorAlive = engine.SupervisorAlive,
                    dnsEngineRunning = engine.DnsEngineRunning,
                    hookActive = engine.HookInConfig,
                    compiledBlockedCount = _settings.CompiledBlockedCount,
                    compiledListAllowedCount = _settings.CompiledListAllowedCount,
                    exceptionsCount = _settings.Exceptions.Count,
                    customBlockedCount = _settings.CustomBlocked.Count,
                    exceptions = _settings.Exceptions,
                    customBlocked = _settings.CustomBlocked,
                    lastUpdatedUtc = _settings.LastUpdatedUtc,
                    lastError = _settings.LastError,
                };
                return Task.FromResult(new ModAutomationActionResult(
                    true,
                    $"AdBlock {(_settings.Enabled ? "включён" : "выключен")}: правил {_settings.CompiledBlockedCount:N0}, исключений {_settings.Exceptions.Count}, DNS-движок {(engine.DnsEngineRunning ? "работает" : "не запущен")}.",
                    JsonSerializer.Serialize(payload, jsonOpts)));
            }));

        context.RegisterAutomationAction(new ModAutomationAction(
            Id: "check_domain",
            Title: "Проверить домен в AdBlock",
            Description: "Проверяет, блокирует ли AdBlock (DNS) указанный домен или URL и какое правило срабатывает.",
            RequiresControl: false,
            Parameters: [new ModAutomationParam("domain", "string", "Домен или URL для проверки.", Required: true)],
            Execute: (args, _) =>
            {
                args.TryGetValue("domain", out var raw);
                var check = _compiler.CheckDomain(raw ?? string.Empty);
                var payload = new
                {
                    verdict = check.Verdict.ToString(),
                    domain = check.NormalizedDomain,
                    matchedRule = check.MatchedRule,
                    description = check.Description,
                };
                return Task.FromResult(new ModAutomationActionResult(
                    check.Verdict != AdBlockVerdict.Invalid,
                    check.Description,
                    JsonSerializer.Serialize(payload, jsonOpts)));
            }));

        context.RegisterAutomationAction(new ModAutomationAction(
            Id: "allow_domain",
            Title: "Добавить домен в исключения AdBlock",
            Description: "Добавляет домен (или несколько через запятую/пробел) в белый список AdBlock с горячей перезагрузкой без перезапуска VPN.",
            RequiresControl: true,
            Parameters: [new ModAutomationParam("domain", "string", "Домен, поддомен или URL для добавления в исключения.", Required: true)],
            Execute: async (args, _) =>
            {
                args.TryGetValue("domain", out var raw);
                if (string.IsNullOrWhiteSpace(raw) || AdBlockListParser.ParseUserInput(raw).Count == 0)
                    return new ModAutomationActionResult(false, "Не удалось распознать домен для добавления в исключения.");

                var (ok, message) = await AddExceptionsAsync(raw).ConfigureAwait(false);
                return new ModAutomationActionResult(ok, message);
            }));

        context.RegisterAutomationAction(new ModAutomationAction(
            Id: "remove_allowed",
            Title: "Удалить домен из исключений AdBlock",
            Description: "Убирает домен из пользовательского белого списка AdBlock (горячо без перезапуска VPN).",
            RequiresControl: true,
            Parameters: [new ModAutomationParam("domain", "string", "Домен для удаления из исключений.", Required: true)],
            Execute: async (args, _) =>
            {
                args.TryGetValue("domain", out var raw);
                var parsed = AdBlockListParser.ParseUserInput(raw ?? string.Empty);
                var target = parsed.Count > 0 ? parsed[0] : (raw?.Trim() ?? string.Empty);
                if (string.IsNullOrWhiteSpace(target))
                    return new ModAutomationActionResult(false, "Укажите домен для удаления из исключений.");

                var (ok, message) = await RemoveExceptionAsync(target).ConfigureAwait(false);
                return new ModAutomationActionResult(ok, message);
            }));

        context.RegisterAutomationAction(new ModAutomationAction(
            Id: "set_enabled",
            Title: "Включить или выключить AdBlock (DNS)",
            Description: "Горячо включает или временно отключает блокировку AdBlock без разрыва VPN.",
            RequiresControl: true,
            Parameters: [new ModAutomationParam("enabled", "boolean", "true — включить, false — выключить.", Required: true)],
            Execute: async (args, _) =>
            {
                args.TryGetValue("enabled", out var raw);
                if (!bool.TryParse(raw?.Trim(), out bool enabled))
                    return new ModAutomationActionResult(false, "Параметр enabled должен быть true или false.");

                var (ok, message) = await ToggleEnabledAsync(enabled).ConfigureAwait(false);
                bool needsRestart = ok && enabled && !IsHookActiveInCurrentConfig();
                return new ModAutomationActionResult(ok, message, NeedsRestart: needsRestart);
            }));
    }

    private void TrySetNeedsDnsEngine(IModContext context, bool required)
    {
        try
        {
            SetNeedsDnsEngineCore(context, required);
            _hostSupportsNeedsDnsEngine = true;
        }
        catch (MissingMethodException)
        {
        }
        catch (TypeLoadException)
        {
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetNeedsDnsEngineCore(IModContext context, bool required) =>
        context.SetNeedsDnsEngine(required);

    private readonly record struct EngineRuntimeState(
        bool HasAutomation,
        bool SupervisorAlive,
        bool DnsEngineRunning,
        bool HookInConfig);

    private EngineRuntimeState EvaluateAndCacheEngineState()
    {
        var state = EvaluateEngineState();
        lock (_stateSync)
            _cachedEngineState = state;
        return state;
    }

    private EngineRuntimeState GetCachedEngineState()
    {
        lock (_stateSync)
            return _cachedEngineState;
    }

    private void RefreshEngineStateInBackground()
    {
        if (_disposed || _context is null)
            return;

        if (Interlocked.CompareExchange(ref _engineStateRefreshing, 1, 0) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                if (_disposed)
                    return;

                EvaluateAndCacheEngineState();
                if (!_disposed)
                    UiRefreshRequested?.Invoke();
            }
            catch (Exception)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _engineStateRefreshing, 0);
            }
        });
    }

    private EngineRuntimeState EvaluateEngineState()
    {
        bool hookInConfig = IsHookActiveInCurrentConfig();
        var (hasAutomation, supervisorAlive, dnsEngineRunning) = TryReadAutomationEngineState(_context);
        return new EngineRuntimeState(hasAutomation, supervisorAlive, dnsEngineRunning, hookInConfig);
    }

    private static (bool HasAutomation, bool SupervisorAlive, bool DnsEngineRunning) TryReadAutomationEngineState(IModContext? context)
    {
        if (context is null)
            return default;

        try
        {
            return ReadAutomationEngineStateCore(context);
        }
        catch (MissingMethodException)
        {
            return default;
        }
        catch (TypeLoadException)
        {
            return default;
        }
    }

    // Изоляция NoInlining защищает от сбоя JIT/загрузки типов на NetZapret 1.7.0,
    // где свойства IModContext.Automation ещё нет в контракте.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool HasAutomation, bool SupervisorAlive, bool DnsEngineRunning) ReadAutomationEngineStateCore(IModContext context)
    {
        var status = context.Automation?.GetStatus();
        if (status is null)
            return default;

        bool dnsEngineRunning = status.SupervisorAlive && status.Services.Any(s =>
            (string.Equals(s.Name, "sing-box", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(s.Name, "DNS", StringComparison.OrdinalIgnoreCase)) &&
            s.ProcessId is > 0 &&
            !s.Status.StartsWith("остановлен", StringComparison.OrdinalIgnoreCase) &&
            !s.Status.StartsWith("процесс умер", StringComparison.OrdinalIgnoreCase) &&
            !s.Status.StartsWith("не поднимается", StringComparison.OrdinalIgnoreCase));

        return (true, status.SupervisorAlive, dnsEngineRunning);
    }

    private IReadOnlyList<ModDoctorItem> RunDoctorCheck()
    {
        var items = new List<ModDoctorItem>();

        if (!_settings.Enabled)
        {
            items.Add(new("AdBlock (DNS) выключен.", ModDoctorLevel.Ok));
            return items;
        }

        if (_settings.CompiledBlockedCount == 0)
        {
            items.Add(new("AdBlock включён, но списки фильтров ещё не загружены — нажмите «Обновить списки» на вкладке AdBlock.", ModDoctorLevel.Warn));
        }
        else
        {
            items.Add(new(
                $"Активно правил блокировки: {_settings.CompiledBlockedCount:N0}, пользовательских исключений: {_settings.Exceptions.Count}.",
                ModDoctorLevel.Ok));
        }

        var engine = EvaluateEngineState();
        if (engine.HasAutomation && !engine.SupervisorAlive)
        {
            items.Add(new("Движки NetZapret остановлены — запустите обход на «Главной», чтобы работала DNS-блокировка.", ModDoctorLevel.Warn));
        }
        else if (engine.HasAutomation && !engine.DnsEngineRunning)
        {
            items.Add(new("В режиме «Десинк» DNS-движок sing-box не запущен — AdBlock не видит запросы. Нажмите «Включить DNS-движок и перезапустить» на вкладке AdBlock.", ModDoctorLevel.Warn));
        }
        else if (!engine.HookInConfig)
        {
            items.Add(new(
                "Текущий runtime\\singbox.json собран без AdBlock — перезапустите движки один раз (дальнейшие правки применяются горячо).",
                ModDoctorLevel.Warn));
        }
        else
        {
            items.Add(new("DNS-движок работает и хук AdBlock подключён в runtime\\singbox.json (горячее обновление активно).", ModDoctorLevel.Ok));
        }

        if (!string.IsNullOrWhiteSpace(_settings.LastError))
            items.Add(new($"Последняя ошибка обновления: {_settings.LastError}", ModDoctorLevel.Warn));

        return items;
    }

    private void StartBackgroundAutoUpdateLoop(CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // Небольшая задержка после старта окна, чтобы движки успели подняться.
                await Task.Delay(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);

                while (!ct.IsCancellationRequested)
                {
                    if (_settings.Enabled && _settings.AutoUpdate && IsUpdateDue())
                        await UpdateListsAsync(ct).ConfigureAwait(false);

                    await Task.Delay(TimeSpan.FromMinutes(30), ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _context?.Log("ошибка цикла автообновления: " + ex.GetBaseException().Message);
            }
        }, ct);
    }

    private bool IsUpdateDue()
    {
        if (!_settings.Sources.Any(s => s.Enabled))
            return false;

        if (_settings.LastUpdatedUtc is null || _settings.CompiledBlockedCount == 0)
            return true;

        return DateTimeOffset.UtcNow - _settings.LastUpdatedUtc.Value >= TimeSpan.FromHours(_settings.UpdateIntervalHours);
    }

    private async Task<(bool Ok, string Message)> ToggleEnabledAsync(bool enabled)
    {
        if (_disposed || _context is null)
            return (false, "Мод AdBlock остановлен.");

        var ct = GetLifeToken();
        bool entered = false;
        try
        {
            await WaitWorkGateOnPoolAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed || ct.IsCancellationRequested)
                return (false, "Мод AdBlock остановлен.");

            TrySetNeedsDnsEngine(_context, enabled);
            var next = _settings with { Enabled = enabled };
            var built = _compiler.RebuildAll(_context.Mod.DataDirectory, next, log: _context.Log);
            _settings = next with
            {
                CompiledBlockedCount = built.BlockedCount,
                CompiledListAllowedCount = built.ListAllowedCount,
                LastError = built.Ok ? next.LastError : built.Error,
            };
            _settings.Save(_context.Mod.DataDirectory);

            var engine = EvaluateAndCacheEngineState();
            var note = !built.Ok
                ? $"Ошибка пересборки AdBlock: {built.Error}"
                : enabled
                    ? (engine.DnsEngineRunning && engine.HookInConfig
                        ? "AdBlock включён горячо (sing-box подхватит за 1–2 с без разрыва VPN)."
                        : "AdBlock включён. Перезапустите движки один раз, чтобы подключить DNS-движок и sing-box.")
                    : "AdBlock временно выключен (без перезапуска движков).";
            _lastStatusNote = note;

            if (built.Ok)
                FlushDnsCacheQuietInBackground();

            if (!_disposed && enabled && (!engine.DnsEngineRunning || !engine.HookInConfig))
                _context.OfferEnginesRestart("включение AdBlock (DNS)");

            return (built.Ok, note);
        }
        catch (OperationCanceledException)
        {
            return (false, "Операция отменена.");
        }
        finally
        {
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }
    }

    private async Task UpdateListsAsync(CancellationToken ct = default)
    {
        if (_disposed || _context is null || _http is null)
            return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, GetLifeToken());
        var token = linked.Token;
        bool entered = false;

        try
        {
            await WaitWorkGateOnPoolAsync(token).ConfigureAwait(false);
            entered = true;
            if (_disposed || token.IsCancellationRequested)
                return;

            _isUpdating = true;
            _lastStatusNote = "Загружаются списки фильтров…";
            NotifyUi();

            var (fetchedSettings, _, _, summary, preParsed) = await _compiler
                .FetchSourcesAsync(_context.Mod.DataDirectory, _settings, _http, _context.Log, token, TryGetTunnelProxy)
                .ConfigureAwait(false);

            if (_disposed || token.IsCancellationRequested)
                return;

            var built = _compiler.RebuildAll(_context.Mod.DataDirectory, fetchedSettings, log: _context.Log, preParsed: preParsed);
            _settings = fetchedSettings with
            {
                CompiledBlockedCount = built.BlockedCount,
                CompiledListAllowedCount = built.ListAllowedCount,
                LastError = built.Ok ? fetchedSettings.LastError : built.Error,
            };
            _settings.Save(_context.Mod.DataDirectory);

            var engine = EvaluateAndCacheEngineState();
            _lastStatusNote = built.Ok
                ? summary + (engine.DnsEngineRunning && engine.HookInConfig
                    ? $" Загружено {built.BlockedCount:N0} правил (применено горячо без перезапуска VPN)."
                    : $" Загружено {built.BlockedCount:N0} правил. Перезапустите движки один раз.")
                : $"Ошибка сборки: {built.Error}";

            if (built.Ok)
                FlushDnsCacheQuietInBackground();

            if (!_disposed && built.Ok && engine.SupervisorAlive && (!engine.DnsEngineRunning || !engine.HookInConfig))
                _context.OfferEnginesRestart("подключение обновлённых списков AdBlock");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _lastStatusNote = "Ошибка обновления: " + ex.GetBaseException().Message;
                _context.Log(_lastStatusNote);
            }
        }
        finally
        {
            _isUpdating = false;
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }
    }

    private async Task<(bool Ok, string Message)> AddExceptionsAsync(string rawInput)
    {
        if (_disposed || _context is null)
            return (false, "Мод AdBlock остановлен.");

        var domains = AdBlockListParser.ParseUserInput(rawInput);
        if (domains.Count == 0)
        {
            const string invalid = "Не удалось распознать домен. Пример: example.com или https://site.ru/page";
            _lastStatusNote = invalid;
            NotifyUi();
            return (false, invalid);
        }

        var ct = GetLifeToken();
        bool entered = false;
        try
        {
            await WaitWorkGateOnPoolAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed || ct.IsCancellationRequested)
                return (false, "Мод AdBlock остановлен.");

            var merged = new List<string>(_settings.Exceptions);
            int added = 0;

            foreach (var d in domains)
            {
                if (!merged.Contains(d, StringComparer.OrdinalIgnoreCase))
                {
                    merged.Add(d);
                    added++;
                }
            }

            if (added == 0)
            {
                const string already = "Указанные домены уже есть в исключениях.";
                _lastStatusNote = already;
                return (true, already);
            }

            var next = (_settings with { Exceptions = merged }).Normalize();
            var built = _compiler.RebuildAllowlistOnly(_context.Mod.DataDirectory, next, log: _context.Log);
            _settings = next;
            _settings.Save(_context.Mod.DataDirectory);

            var note = built.Ok
                ? $"Добавлено в исключения: {string.Join(", ", domains.Select(AdBlockListParser.FormatForDisplay))} (применено горячо без перезапуска VPN)."
                : $"Сохранено, но не удалось пересобрать исключения: {built.Error}";
            _lastStatusNote = note;

            if (built.Ok)
                FlushDnsCacheQuietInBackground();

            return (built.Ok, note);
        }
        catch (OperationCanceledException)
        {
            return (false, "Операция отменена.");
        }
        finally
        {
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }
    }

    private async Task<(bool Ok, string Message)> RemoveExceptionAsync(string domain)
    {
        if (_disposed || _context is null)
            return (false, "Мод AdBlock остановлен.");

        var ct = GetLifeToken();
        bool entered = false;
        try
        {
            await WaitWorkGateOnPoolAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed || ct.IsCancellationRequested)
                return (false, "Мод AdBlock остановлен.");

            var nextList = _settings.Exceptions
                .Where(d => !string.Equals(d, domain, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var next = (_settings with { Exceptions = nextList }).Normalize();
            var built = _compiler.RebuildAllowlistOnly(_context.Mod.DataDirectory, next, log: _context.Log);
            _settings = next;
            _settings.Save(_context.Mod.DataDirectory);

            var note = built.Ok
                ? $"Исключение «{AdBlockListParser.FormatForDisplay(domain)}» удалено (применено горячо)."
                : $"Ошибка пересборки исключений: {built.Error}";
            _lastStatusNote = note;

            if (built.Ok)
                FlushDnsCacheQuietInBackground();

            return (built.Ok, note);
        }
        catch (OperationCanceledException)
        {
            return (false, "Операция отменена.");
        }
        finally
        {
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }
    }

    private async Task ClearExceptionsAsync()
    {
        if (_disposed || _context is null || _settings.Exceptions.Count == 0)
            return;

        var ct = GetLifeToken();
        bool entered = false;
        try
        {
            await WaitWorkGateOnPoolAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed || ct.IsCancellationRequested)
                return;

            var next = (_settings with { Exceptions = [] }).Normalize();
            var built = _compiler.RebuildAllowlistOnly(_context.Mod.DataDirectory, next, log: _context.Log);
            _settings = next;
            _settings.Save(_context.Mod.DataDirectory);
            _lastStatusNote = "Все пользовательские исключения очищены (применено горячо).";

            if (built.Ok)
                FlushDnsCacheQuietInBackground();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _lastStatusNote = "Ошибка очистки исключений: " + ex.GetBaseException().Message;
                _context.Log(_lastStatusNote);
            }
        }
        finally
        {
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }
    }

    private async Task AddCustomBlockedAsync(string rawInput)
    {
        if (_disposed || _context is null)
            return;

        var domains = AdBlockListParser.ParseUserInput(rawInput);
        if (domains.Count == 0)
        {
            _lastStatusNote = "Не удалось распознать домен для блокировки.";
            NotifyUi();
            return;
        }

        var ct = GetLifeToken();
        bool entered = false;
        try
        {
            await WaitWorkGateOnPoolAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed || ct.IsCancellationRequested)
                return;

            var merged = new List<string>(_settings.CustomBlocked);
            int added = 0;

            foreach (var d in domains)
            {
                if (!merged.Contains(d, StringComparer.OrdinalIgnoreCase))
                {
                    merged.Add(d);
                    added++;
                }
            }

            if (added == 0)
            {
                _lastStatusNote = "Указанные домены уже в чёрном списке.";
                return;
            }

            var next = (_settings with { CustomBlocked = merged }).Normalize();
            var built = _compiler.RebuildAll(_context.Mod.DataDirectory, next, log: _context.Log);
            _settings = next with
            {
                CompiledBlockedCount = built.BlockedCount,
                CompiledListAllowedCount = built.ListAllowedCount,
            };
            _settings.Save(_context.Mod.DataDirectory);

            _lastStatusNote = built.Ok
                ? $"Добавлено в чёрный список: {string.Join(", ", domains.Select(AdBlockListParser.FormatForDisplay))} (применено горячо)."
                : $"Ошибка сборки: {built.Error}";

            if (built.Ok)
                FlushDnsCacheQuietInBackground();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _lastStatusNote = "Ошибка добавления в чёрный список: " + ex.GetBaseException().Message;
                _context.Log(_lastStatusNote);
            }
        }
        finally
        {
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }
    }

    private async Task RemoveCustomBlockedAsync(string domain)
    {
        if (_disposed || _context is null)
            return;

        var ct = GetLifeToken();
        bool entered = false;
        try
        {
            await WaitWorkGateOnPoolAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed || ct.IsCancellationRequested)
                return;

            var nextList = _settings.CustomBlocked
                .Where(d => !string.Equals(d, domain, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var next = (_settings with { CustomBlocked = nextList }).Normalize();
            var built = _compiler.RebuildAll(_context.Mod.DataDirectory, next, log: _context.Log);
            _settings = next with
            {
                CompiledBlockedCount = built.BlockedCount,
                CompiledListAllowedCount = built.ListAllowedCount,
            };
            _settings.Save(_context.Mod.DataDirectory);

            _lastStatusNote = $"Домен «{AdBlockListParser.FormatForDisplay(domain)}» удалён из чёрного списка (применено горячо).";

            if (built.Ok)
                FlushDnsCacheQuietInBackground();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _lastStatusNote = "Ошибка удаления из чёрного списка: " + ex.GetBaseException().Message;
                _context.Log(_lastStatusNote);
            }
        }
        finally
        {
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }
    }

    private async Task ToggleSourceAsync(string sourceId, bool enabled)
    {
        if (_disposed || _context is null)
            return;

        var ct = GetLifeToken();
        bool needsDownload = false;
        bool entered = false;
        try
        {
            await WaitWorkGateOnPoolAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed || ct.IsCancellationRequested)
                return;

            var nextSources = _settings.Sources
                .Select(s => string.Equals(s.Id, sourceId, StringComparison.OrdinalIgnoreCase)
                    ? s with { Enabled = enabled }
                    : s)
                .ToList();

            var next = (_settings with { Sources = nextSources }).Normalize();
            needsDownload = enabled && !File.Exists(AdBlockCompiler.SourceCachePath(_context.Mod.DataDirectory, sourceId));

            var built = _compiler.RebuildAll(_context.Mod.DataDirectory, next, log: _context.Log);
            _settings = next with
            {
                CompiledBlockedCount = built.BlockedCount,
                CompiledListAllowedCount = built.ListAllowedCount,
            };
            _settings.Save(_context.Mod.DataDirectory);

            _lastStatusNote = needsDownload
                ? "Список включён — идёт загрузка…"
                : $"Списки пересобраны ({built.BlockedCount:N0} правил, применено горячо).";

            if (!needsDownload && built.Ok)
                FlushDnsCacheQuietInBackground();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _lastStatusNote = "Ошибка переключения источника: " + ex.GetBaseException().Message;
                _context.Log(_lastStatusNote);
            }
            return;
        }
        finally
        {
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }

        if (needsDownload && !_disposed)
            await UpdateListsAsync().ConfigureAwait(false);
    }

    private async Task AddCustomSourceAsync(string name, string url)
    {
        if (_disposed || _context is null)
            return;

        var trimmedUrl = url.Trim();
        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri) || !AdBlockCompiler.IsSafeRemoteHttpsUri(uri))
        {
            _lastStatusNote = "Ссылка на список должна быть внешним адресом https://";
            NotifyUi();
            return;
        }

        var displayName = string.IsNullOrWhiteSpace(name) ? uri.Host : name.Trim();
        var id = "custom-" + Guid.NewGuid().ToString("N")[..8];

        var ct = GetLifeToken();
        bool entered = false;
        try
        {
            await WaitWorkGateOnPoolAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed || ct.IsCancellationRequested)
                return;

            var nextSources = new List<AdBlockSource>(_settings.Sources)
            {
                new()
                {
                    Id = id,
                    Name = displayName,
                    Url = trimmedUrl,
                    Note = trimmedUrl,
                    Enabled = true,
                    BuiltIn = false,
                },
            };

            _settings = (_settings with { Sources = nextSources }).Normalize();
            _settings.Save(_context.Mod.DataDirectory);
            _lastStatusNote = $"Добавлен источник «{displayName}» — загружаю…";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _lastStatusNote = "Ошибка добавления источника: " + ex.GetBaseException().Message;
                _context.Log(_lastStatusNote);
            }
            return;
        }
        finally
        {
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }

        if (!_disposed)
            await UpdateListsAsync().ConfigureAwait(false);
    }

    private async Task RemoveCustomSourceAsync(string sourceId)
    {
        if (_disposed || _context is null)
            return;

        var ct = GetLifeToken();
        bool entered = false;
        try
        {
            await WaitWorkGateOnPoolAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed || ct.IsCancellationRequested)
                return;

            var nextSources = _settings.Sources
                .Where(s => !string.Equals(s.Id, sourceId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var cachePath = AdBlockCompiler.SourceCachePath(_context.Mod.DataDirectory, sourceId);
            try
            {
                if (File.Exists(cachePath))
                    File.Delete(cachePath);
            }
            catch (Exception)
            {
            }

            var next = (_settings with { Sources = nextSources }).Normalize();
            var built = _compiler.RebuildAll(_context.Mod.DataDirectory, next, log: _context.Log);
            _settings = next with
            {
                CompiledBlockedCount = built.BlockedCount,
                CompiledListAllowedCount = built.ListAllowedCount,
            };
            _settings.Save(_context.Mod.DataDirectory);
            _lastStatusNote = $"Источник удалён ({built.BlockedCount:N0} правил, применено горячо).";

            if (built.Ok)
                FlushDnsCacheQuietInBackground();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _lastStatusNote = "Ошибка удаления источника: " + ex.GetBaseException().Message;
                _context.Log(_lastStatusNote);
            }
        }
        finally
        {
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }
    }

    /// <summary>
    /// Захватывает <see cref="_workGate"/> гарантированно в пуле потоков:
    /// незанятый <c>SemaphoreSlim.WaitAsync</c> завершается синхронно на вызывающем потоке
    /// и при вызове с потока окна уводил бы сборку .srs / разбор 200 тыс. доменов в UI-поток.
    /// </summary>
    private Task WaitWorkGateOnPoolAsync(CancellationToken ct = default) =>
        Task.Run(() => _workGate.WaitAsync(ct), ct);

    private CancellationToken GetLifeToken()
    {
        var cts = _lifetimeCts;
        if (cts is null || _disposed)
            return new CancellationToken(canceled: true);

        try
        {
            return cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return new CancellationToken(canceled: true);
        }
    }

    private async Task SaveToggleOnlyAsync(Func<AdBlockSettings, AdBlockSettings> update, bool offerRestart = false, string? restartReason = null)
    {
        if (_disposed || _context is null)
            return;

        var ct = GetLifeToken();
        bool entered = false;
        try
        {
            await WaitWorkGateOnPoolAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed || ct.IsCancellationRequested)
                return;

            _settings = update(_settings).Normalize();
            _settings.Save(_context.Mod.DataDirectory);

            if (offerRestart && !string.IsNullOrEmpty(restartReason))
                _context.OfferEnginesRestart(restartReason);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (entered)
                _workGate.Release();
            if (!_disposed)
                NotifyUi();
        }
    }

    private void UpdateBadge()
    {
        if (_context is null)
            return;

        bool attention = _settings.Enabled && (_settings.CompiledBlockedCount == 0 || !string.IsNullOrWhiteSpace(_settings.LastError));
        _context.SetTabBadge(TabId, attention);
    }

    private void NotifyUi()
    {
        UpdateBadge();
        UiRefreshRequested?.Invoke();
    }

    private static bool IsHookActiveInCurrentConfig()
    {
        string[] candidates =
        [
            Path.Combine(Directory.GetCurrentDirectory(), "runtime", "singbox.json"),
            Path.Combine(AppContext.BaseDirectory, "runtime", "singbox.json"),
        ];

        foreach (var path in candidates)
        {
            if (AdBlockSingBoxHook.IsActiveInConfigFile(path))
                return true;
        }

        return false;
    }

    private async Task EnableDnsEngineAndRestartAsync()
    {
        if (_context is null)
            return;

        if (!TryHasAutomation(_context))
        {
            _context.OfferEnginesRestart("подключение DNS-движка для AdBlock");
            return;
        }

        _lastStatusNote = "Запускаю DNS-движок sing-box…";
        NotifyUi();

        try
        {
            var (handled, note) = await TryEnableDnsAndRestartViaAutomationAsync(_context, applyDnsViaTunnel: !_hostSupportsNeedsDnsEngine).ConfigureAwait(false);
            if (!handled)
            {
                _lastStatusNote = null;
                _context.OfferEnginesRestart("подключение DNS-движка для AdBlock");
                return;
            }

            _lastStatusNote = note;
        }
        catch (Exception ex)
        {
            _lastStatusNote = "Не удалось перезапустить движки: " + ex.GetBaseException().Message;
        }
        finally
        {
            if (!_disposed)
            {
                EvaluateAndCacheEngineState();
                NotifyUi();
            }
        }
    }

    private async Task TryRestartEnginesAsync(string reason)
    {
        if (_disposed || _context is null)
            return;

        if (!TryHasAutomation(_context))
        {
            _context.OfferEnginesRestart(reason);
            return;
        }

        _lastStatusNote = "Перезапуск движков…";
        NotifyUi();

        try
        {
            var (handled, note) = await TryRestartEnginesViaAutomationAsync(_context, reason).ConfigureAwait(false);
            if (!handled)
            {
                _lastStatusNote = null;
                _context.OfferEnginesRestart(reason);
                return;
            }

            _lastStatusNote = note;
        }
        catch (Exception ex)
        {
            _lastStatusNote = "Не удалось перезапустить движки: " + ex.GetBaseException().Message;
        }
        finally
        {
            if (!_disposed)
            {
                EvaluateAndCacheEngineState();
                NotifyUi();
            }
        }
    }

    private static bool TryHasAutomation(IModContext? context)
    {
        if (context is null)
            return false;

        try
        {
            return HasAutomationCore(context);
        }
        catch (MissingMethodException)
        {
            return false;
        }
        catch (TypeLoadException)
        {
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool HasAutomationCore(IModContext context) => context.Automation is not null;

    private static async Task<(bool Handled, string? Note)> TryEnableDnsAndRestartViaAutomationAsync(IModContext context, bool applyDnsViaTunnel)
    {
        try
        {
            return await EnableDnsAndRestartViaAutomationCoreAsync(context, applyDnsViaTunnel).ConfigureAwait(false);
        }
        catch (MissingMethodException)
        {
            return (false, null);
        }
        catch (TypeLoadException)
        {
            return (false, null);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(bool Handled, string? Note)> EnableDnsAndRestartViaAutomationCoreAsync(IModContext context, bool applyDnsViaTunnel)
    {
        if (context.Automation is not { } auto)
            return (false, null);

        if (applyDnsViaTunnel)
        {
            // На NetZapret 1.7.1–1.7.2 без SetNeedsDnsEngine переводим DNS в движок штатным параметром.
            var patchResult = await Task.Run(() => auto.UpdateSettings(new ModSettingsPatch { DnsVia = "Tunnel" })).ConfigureAwait(false);
            if (!patchResult.Ok)
                return (true, patchResult.Message);
        }

        var res = await auto.RestartEnginesAsync("подключение DNS-движка для AdBlock").ConfigureAwait(false);
        return (true, res.Message);
    }

    private static async Task<(bool Handled, string? Note)> TryRestartEnginesViaAutomationAsync(IModContext context, string reason)
    {
        try
        {
            return await RestartEnginesViaAutomationCoreAsync(context, reason).ConfigureAwait(false);
        }
        catch (MissingMethodException)
        {
            return (false, null);
        }
        catch (TypeLoadException)
        {
            return (false, null);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(bool Handled, string? Note)> RestartEnginesViaAutomationCoreAsync(IModContext context, string reason)
    {
        if (context.Automation is not { } auto)
            return (false, null);

        var res = await auto.RestartEnginesAsync(reason).ConfigureAwait(false);
        return (true, res.Message);
    }

    private async Task FlushWindowsDnsCacheAsync()
    {
        if (_disposed)
            return;

        _lastStatusNote = "Сбрасываю кэш DNS Windows…";
        NotifyUi();

        try
        {
            var (ok, detail) = await Task.Run(RunIpconfigFlushDns).ConfigureAwait(false);
            if (_disposed)
                return;

            _lastStatusNote = detail;
            _context?.Log(ok ? "кэш DNS Windows сброшен" : detail);
        }
        catch (Exception ex)
        {
            if (!_disposed)
                _lastStatusNote = "Не удалось сбросить кэш DNS: " + ex.GetBaseException().Message;
        }
        finally
        {
            if (!_disposed)
                NotifyUi();
        }
    }

    private void FlushDnsCacheQuietInBackground()
    {
        if (DisableAutoUpdateLoop || _disposed)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                var (ok, detail) = RunIpconfigFlushDns();
                if (!_disposed)
                    _context?.Log(ok ? "кэш DNS Windows сброшен автоматически" : detail);
            }
            catch (Exception)
            {
            }
        });
    }

    private static (bool Ok, string Message) RunIpconfigFlushDns()
    {
        var ipconfig = Path.Combine(Environment.SystemDirectory, "ipconfig.exe");
        var psi = new ProcessStartInfo
        {
            FileName = File.Exists(ipconfig) ? ipconfig : "ipconfig.exe",
            Arguments = "/flushdns",
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi);
        if (proc is null)
            return (false, "Не удалось запустить ipconfig.exe.");

        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(entireProcessTree: true); } catch (Exception) { }
            return (false, "ipconfig /flushdns превысил таймаут 5 с.");
        }

        return proc.ExitCode == 0
            ? (true, "Кэш DNS Windows сброшен. Если реклама осталась на открытой вкладке — перезапустите браузер.")
            : (false, $"ipconfig /flushdns вернул код {proc.ExitCode}.");
    }

    private void StartBrowserDohCheckOnce()
    {
        if (DisableAutoUpdateLoop || _disposed || _context is null)
            return;

        // Проверяем DoH браузера один раз за сессию, а не прогоняем полный Doctor при каждом открытии вкладки.
        if (Interlocked.Exchange(ref _browserDohChecked, 1) != 0)
            return;

        var ctx = _context;
        _ = Task.Run(() =>
        {
            if (_disposed)
                return;

            _browserDohWarning = TryReadBrowserDohWarning(ctx);
            if (!_disposed)
                UiRefreshRequested?.Invoke();
        });
    }

    private static string? TryReadBrowserDohWarning(IModContext context)
    {
        try
        {
            return ReadBrowserDohWarningCore(context);
        }
        catch (MissingMethodException)
        {
            return null;
        }
        catch (TypeLoadException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? ReadBrowserDohWarningCore(IModContext context)
    {
        if (context.Automation is not { } auto)
            return null;

        var report = auto.RunDoctor();
        var dohLines = report.Sections
            .SelectMany(s => s.Lines)
            .Where(l => string.Equals(l.Level, "Warn", StringComparison.OrdinalIgnoreCase)
                && l.Text.Contains("резолвит имена сам, через свой DNS", StringComparison.OrdinalIgnoreCase))
            .Select(l => l.Text)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return dohLines.Count > 0 ? string.Join("\n", dohLines) : null;
    }

    // -------------------------------------------------------------------------
    // Пользовательский интерфейс (WPF + ModUi)
    // -------------------------------------------------------------------------

    private FrameworkElement BuildView()
    {
        var root = new StackPanel();

        // Шапка страницы.
        var header = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var icon = ModUi.Icon(ModIcon.FromGeometry(ShieldSvg), 22, "Accent");
        icon.Margin = new Thickness(0, 0, 12, 0);
        header.Children.Add(icon);
        header.Children.Add(ModUi.Title("AdBlock (DNS)"));
        root.Children.Add(header);

        var subtitle = ModUi.Caption(
            "Блокирует рекламные и трекерные домены на уровне DNS внутри sing-box (ответ NXDOMAIN до fakeip). " +
            "Работает по всей системе, но не убирает рекламу с домена самого сайта (например, проксированную рекламу Яндекса на сайте, внутри ya.ru/dzen.ru/YouTube) и пустые HTML-блоки — для них в браузере нужен uBlock Origin / расширение AdGuard.");
        subtitle.Margin = new Thickness(0, 4, 0, 14);
        root.Children.Add(subtitle);

        // Предупреждение о собственном DoH в браузере (скрыто, если всё в порядке).
        var dohWarnText = ModUi.Caption(string.Empty);
        var dohWarnCard = ModUi.Card(dohWarnText, borderBrushKey: "Warn");
        dohWarnCard.Margin = new Thickness(0, 0, 0, 14);
        dohWarnCard.Visibility = Visibility.Collapsed;
        root.Children.Add(dohWarnCard);

        // --- Карточка 1: Статус и управление ---
        var statusBody = new StackPanel();
        var statusHeader = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var statusBadgeHost = new ContentControl { Margin = new Thickness(0, 0, 10, 4) };
        var statsText = ModUi.Caption(string.Empty);
        statsText.VerticalAlignment = VerticalAlignment.Center;
        statsText.Margin = new Thickness(0, 0, 0, 4);
        statusHeader.Children.Add(statusBadgeHost);
        statusHeader.Children.Add(statsText);
        statusBody.Children.Add(statusHeader);

        var noteText = ModUi.Caption(string.Empty);
        noteText.Margin = new Thickness(0, 0, 0, 10);
        noteText.Visibility = Visibility.Collapsed;
        statusBody.Children.Add(noteText);

        var enableSwitch = ModUi.Switch(_settings.Enabled, on => _ = ToggleEnabledAsync(on));
        statusBody.Children.Add(ModUi.Row(
            "Включить AdBlock (DNS)",
            enableSwitch,
            "Отвечает NXDOMAIN на домены из фильтров (A, AAAA, HTTPS, SVCB)."));

        var autoUpdateSwitch = ModUi.Switch(_settings.AutoUpdate, on =>
            _ = SaveToggleOnlyAsync(s => s with { AutoUpdate = on }));
        var autoRow = ModUi.Row(
            "Автообновление списков",
            autoUpdateSwitch,
            $"Раз в {_settings.UpdateIntervalHours} ч в фоне — без перезапуска движков.");
        autoRow.Margin = new Thickness(0, 12, 0, 0);
        statusBody.Children.Add(autoRow);

        var routeBlockSwitch = ModUi.Switch(_settings.BlockInRoute, on =>
            _ = SaveToggleOnlyAsync(s => s with { BlockInRoute = on }, offerRestart: true, restartReason: "правило AdBlock в route.rules"));
        var routeRow = ModUi.Row(
            "Дополнительно резать кэшированные FakeIP (route.rules)",
            routeBlockSwitch,
            "Опционально: добавляет reject в route.rules для уже закэшированных браузером адресов 198.18.x.y.");
        routeRow.Margin = new Thickness(0, 12, 0, 0);
        statusBody.Children.Add(routeRow);

        var actionBtns = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        var updateBtn = ModUi.PrimaryButton("Обновить списки сейчас", () => _ = UpdateListsAsync(), ModIcon.FromGlyph("\uE72C"));
        updateBtn.Margin = new Thickness(0, 0, 8, 6);
        actionBtns.Children.Add(updateBtn);

        var flushBtn = ModUi.GhostButton("Сбросить кэш DNS", () => _ = FlushWindowsDnsCacheAsync(), ModIcon.FromGlyph("\uE74D"),
            "Сбросить системный кэш DNS (ipconfig /flushdns), чтобы старые ответы не обходили AdBlock");
        flushBtn.Margin = new Thickness(0, 0, 8, 6);
        actionBtns.Children.Add(flushBtn);

        var enableDnsBtn = ModUi.PrimaryButton("Включить DNS-движок и перезапустить", () => _ = EnableDnsEngineAndRestartAsync(),
            ModIcon.FromGlyph("\uE777"), "В режиме «Десинк» поднимает sing-box только ради DNS и применяет AdBlock");
        enableDnsBtn.Margin = new Thickness(0, 0, 8, 6);
        actionBtns.Children.Add(enableDnsBtn);

        var restartBtn = ModUi.GhostButton("Перезапустить движки", () =>
            _ = TryRestartEnginesAsync("подключение AdBlock (DNS)"),
            ModIcon.FromGlyph("\uE777"), "Нужно один раз после первой установки, если движки уже были запущены");
        restartBtn.Margin = new Thickness(0, 0, 8, 6);
        actionBtns.Children.Add(restartBtn);
        statusBody.Children.Add(actionBtns);

        var statusCard = ModUi.Card(statusBody);
        statusCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(statusCard);

        // --- Карточка 2: Исключения для сайтов (белый список) ---
        var exBody = new StackPanel();
        var exHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var clearExBtn = ModUi.DangerButton("Очистить все", () => _ = ClearExceptionsAsync());
        DockPanel.SetDock(clearExBtn, Dock.Right);
        exHeader.Children.Add(clearExBtn);

        var exTitle = new TextBlock
        {
            Text = "Исключения для сайтов (белый список)",
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        exHeader.Children.Add(exTitle);
        exBody.Children.Add(exHeader);

        exBody.Children.Add(ModUi.Caption(
            "Укажите домен, поддомен или полную ссылку (можно несколько через пробел или запятую). " +
            "Исключение распространяется на сам домен и его поддомены, сохраняя обычный маршрут NetZapret (VPN или напрямую)."));

        var exInputRow = new Grid { Margin = new Thickness(0, 10, 0, 10) };
        exInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        exInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var exInput = ModUi.TextBox(string.Empty, "Например: yandex.ru, pubads.g.doubleclick.net или https://site.com/page");
        exInput.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(exInput, 0);
        exInputRow.Children.Add(exInput);

        void SubmitException()
        {
            var text = exInput.Text;
            exInput.Text = string.Empty;
            _ = AddExceptionsAsync(text);
        }

        exInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SubmitException();
            }
        };

        var addExBtn = ModUi.PrimaryButton("Добавить", SubmitException, ModIcon.FromGlyph("\uE710"));
        Grid.SetColumn(addExBtn, 1);
        exInputRow.Children.Add(addExBtn);
        exBody.Children.Add(exInputRow);

        var exListPanel = new StackPanel();
        exBody.Children.Add(exListPanel);

        var exCard = ModUi.Card(exBody);
        exCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(exCard);

        // --- Карточка 3: Быстрая проверка домена ---
        var checkBody = new StackPanel();
        checkBody.Children.Add(new TextBlock
        {
            Text = "Проверка домена",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4),
        });
        checkBody.Children.Add(ModUi.Caption(
            "Проверьте, блокируется ли нужный домен, и при необходимости сразу добавьте его в исключения."));

        var checkInputRow = new Grid { Margin = new Thickness(0, 10, 0, 8) };
        checkInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        checkInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var checkInput = ModUi.TextBox(string.Empty, "Введите домен или ссылку для проверки");
        checkInput.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(checkInput, 0);
        checkInputRow.Children.Add(checkInput);

        var checkResultPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
        var checkBadgeHost = new ContentControl { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 6) };
        var checkDesc = ModUi.Caption(string.Empty);
        var checkQuickActionHost = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        checkResultPanel.Children.Add(checkBadgeHost);
        checkResultPanel.Children.Add(checkDesc);
        checkResultPanel.Children.Add(checkQuickActionHost);

        void RunCheck()
        {
            var res = _compiler.CheckDomain(checkInput.Text);
            checkResultPanel.Visibility = Visibility.Visible;
            checkDesc.Text = res.Description;
            checkQuickActionHost.Children.Clear();

            var (badgeText, tone) = res.Verdict switch
            {
                AdBlockVerdict.BlockedByFilterList or AdBlockVerdict.BlockedByCustomRule => ("Заблокирован", ModBadgeTone.Danger),
                AdBlockVerdict.AllowedByUserException or AdBlockVerdict.AllowedByListException => ("В исключениях", ModBadgeTone.Accent),
                AdBlockVerdict.NotMatched => ("Разрешён", ModBadgeTone.Neutral),
                AdBlockVerdict.Disabled => ("AdBlock выключен", ModBadgeTone.Warn),
                _ => ("Некорректный ввод", ModBadgeTone.Warn),
            };
            checkBadgeHost.Content = ModUi.Badge(badgeText, tone);

            if (res.Verdict is AdBlockVerdict.BlockedByFilterList or AdBlockVerdict.BlockedByCustomRule)
            {
                var target = res.NormalizedDomain;
                var display = AdBlockListParser.FormatForDisplay(target);
                checkQuickActionHost.Children.Add(ModUi.GhostButton(
                    $"Добавить «{display}» в исключения",
                    () => _ = AddExceptionsAsync(target).ContinueWith(_ => root.Dispatcher.BeginInvoke(RunCheck))));
            }
            else if (res.Verdict == AdBlockVerdict.AllowedByUserException && res.MatchedRule is { } matched)
            {
                var display = AdBlockListParser.FormatForDisplay(matched);
                checkQuickActionHost.Children.Add(ModUi.GhostButton(
                    $"Убрать «{display}» из исключений",
                    () => _ = RemoveExceptionAsync(matched).ContinueWith(_ => root.Dispatcher.BeginInvoke(RunCheck))));
            }
        }

        checkInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                RunCheck();
            }
        };

        var checkBtn = ModUi.GhostButton("Проверить", RunCheck, ModIcon.FromGlyph("\uE721"));
        Grid.SetColumn(checkBtn, 1);
        checkInputRow.Children.Add(checkBtn);
        checkBody.Children.Add(checkInputRow);
        checkBody.Children.Add(checkResultPanel);

        var checkCard = ModUi.Card(checkBody);
        checkCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(checkCard);

        // --- Карточка 4: Списки фильтров ---
        var srcBody = new StackPanel();
        srcBody.Children.Add(new TextBlock
        {
            Text = "Списки фильтров",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4),
        });
        srcBody.Children.Add(ModUi.Caption(
            "Поддерживаются форматы AdGuard/ABP (||domain^, @@||...^), hosts (0.0.0.0) и списки доменов по строкам."));

        var srcListPanel = new StackPanel { Margin = new Thickness(0, 10, 0, 10) };
        srcBody.Children.Add(srcListPanel);

        // Добавление своего HTTPS-источника.
        var customSrcGrid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        customSrcGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        customSrcGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        customSrcGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var srcNameBox = ModUi.TextBox(string.Empty, "Название своего списка (необязательно)");
        srcNameBox.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(srcNameBox, 0);
        customSrcGrid.Children.Add(srcNameBox);

        var srcUrlBox = ModUi.TextBox(string.Empty, "https://... (ссылка на текстовый фильтр)");
        srcUrlBox.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(srcUrlBox, 1);
        customSrcGrid.Children.Add(srcUrlBox);

        var addSrcBtn = ModUi.GhostButton("Добавить URL", () =>
        {
            var n = srcNameBox.Text;
            var u = srcUrlBox.Text;
            srcNameBox.Text = string.Empty;
            srcUrlBox.Text = string.Empty;
            _ = AddCustomSourceAsync(n, u);
        }, ModIcon.FromGlyph("\uE710"));
        Grid.SetColumn(addSrcBtn, 2);
        customSrcGrid.Children.Add(addSrcBtn);
        srcBody.Children.Add(customSrcGrid);

        var srcCard = ModUi.Card(srcBody);
        srcCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(srcCard);

        // --- Карточка 5: Свои заблокированные домены ---
        var blkBody = new StackPanel();
        blkBody.Children.Add(new TextBlock
        {
            Text = "Свои заблокированные домены",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4),
        });
        blkBody.Children.Add(ModUi.Caption(
            "Дополнительные домены, которые нужно заблокировать сверх общих фильтров."));

        var blkInputRow = new Grid { Margin = new Thickness(0, 10, 0, 10) };
        blkInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        blkInputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var blkInput = ModUi.TextBox(string.Empty, "Например: tracker.example.com");
        blkInput.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(blkInput, 0);
        blkInputRow.Children.Add(blkInput);

        void SubmitBlocked()
        {
            var text = blkInput.Text;
            blkInput.Text = string.Empty;
            _ = AddCustomBlockedAsync(text);
        }

        blkInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SubmitBlocked();
            }
        };

        var addBlkBtn = ModUi.GhostButton("Заблокировать", SubmitBlocked, ModIcon.FromGlyph("\uE710"));
        Grid.SetColumn(addBlkBtn, 1);
        blkInputRow.Children.Add(addBlkBtn);
        blkBody.Children.Add(blkInputRow);

        var blkListPanel = new StackPanel();
        blkBody.Children.Add(blkListPanel);

        var blkCard = ModUi.Card(blkBody);
        root.Children.Add(blkCard);

        void Refresh()
        {
            var engine = GetCachedEngineState();

            enableSwitch.IsChecked = _settings.Enabled;
            autoUpdateSwitch.IsChecked = _settings.AutoUpdate;
            routeBlockSwitch.IsChecked = _settings.BlockInRoute;
            updateBtn.IsEnabled = !_isUpdating;

            bool needEnableDnsBtn = _settings.Enabled && engine.HasAutomation && engine.SupervisorAlive && !engine.DnsEngineRunning;
            bool needRestartBtn = _settings.Enabled && !needEnableDnsBtn && !engine.HookInConfig;
            enableDnsBtn.Visibility = needEnableDnsBtn ? Visibility.Visible : Visibility.Collapsed;
            restartBtn.Visibility = needRestartBtn ? Visibility.Visible : Visibility.Collapsed;

            string? engineHint = null;
            if (_isUpdating)
            {
                statusBadgeHost.Content = ModUi.Badge("Обновление…", ModBadgeTone.Warn);
            }
            else if (!_settings.Enabled)
            {
                statusBadgeHost.Content = ModUi.Badge("Выключен", ModBadgeTone.Neutral);
            }
            else if (_settings.CompiledBlockedCount == 0)
            {
                statusBadgeHost.Content = ModUi.Badge("Списки не загружены", ModBadgeTone.Warn);
            }
            else if (engine.HasAutomation && !engine.SupervisorAlive)
            {
                statusBadgeHost.Content = ModUi.Badge("Движки остановлены", ModBadgeTone.Warn);
                engineHint = "Запустите обход на вкладке «Главная», чтобы DNS-блокировка заработала.";
            }
            else if (engine.HasAutomation && !engine.DnsEngineRunning)
            {
                statusBadgeHost.Content = ModUi.Badge("Движок DNS не запущен", ModBadgeTone.Warn);
                engineHint = "В режиме «Десинк» sing-box не запущен, поэтому AdBlock не видит DNS-запросы. Нажмите кнопку ниже, чтобы поднять DNS-движок без VPN.";
            }
            else if (!engine.HookInConfig)
            {
                statusBadgeHost.Content = ModUi.Badge("Нужен перезапуск движков", ModBadgeTone.Warn);
                engineHint = "Конфиг sing-box собран без AdBlock — перезапустите движки один раз.";
            }
            else
            {
                statusBadgeHost.Content = ModUi.Badge("Активен", ModBadgeTone.Accent);
            }

            if (!string.IsNullOrWhiteSpace(_browserDohWarning))
            {
                dohWarnText.Text = _browserDohWarning + "\nОтключите «Безопасный DNS» (DoH) в браузере — иначе он отправляет запросы мимо sing-box и AdBlock их не видит.";
                dohWarnCard.Visibility = Visibility.Visible;
            }
            else
            {
                dohWarnCard.Visibility = Visibility.Collapsed;
            }

            var updatedStr = _settings.LastUpdatedUtc is { } dt
                ? $"обновлено {dt.ToLocalTime():dd.MM HH:mm}"
                : "списки ещё не скачивались";
            statsText.Text =
                $"Правил: {_settings.CompiledBlockedCount:N0} · Исключений: {_settings.Exceptions.Count} · {updatedStr}";

            var shownNote = !string.IsNullOrWhiteSpace(_lastStatusNote)
                ? _lastStatusNote
                : engineHint ?? _settings.LastError;
            if (!string.IsNullOrWhiteSpace(shownNote))
            {
                noteText.Text = shownNote;
                noteText.Visibility = Visibility.Visible;
            }
            else
            {
                noteText.Visibility = Visibility.Collapsed;
            }

            // Перерисовываем список исключений.
            clearExBtn.Visibility = _settings.Exceptions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            exListPanel.Children.Clear();
            if (_settings.Exceptions.Count == 0)
            {
                exListPanel.Children.Add(ModUi.Caption("Исключений пока нет. Если AdBlock сломал нужный сайт — добавьте его домен выше."));
            }
            else
            {
                foreach (var domain in _settings.Exceptions)
                {
                    var captured = domain;
                    var display = AdBlockListParser.FormatForDisplay(captured);
                    var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
                    var removeBtn = ModUi.GhostButton("Убрать", () => _ = RemoveExceptionAsync(captured));
                    removeBtn.Padding = new Thickness(10, 4, 10, 4);
                    DockPanel.SetDock(removeBtn, Dock.Right);
                    row.Children.Add(removeBtn);

                    var label = ModUi.Mono(display);
                    label.VerticalAlignment = VerticalAlignment.Center;
                    if (!string.Equals(display, captured, StringComparison.Ordinal))
                        label.ToolTip = $"DNS (Punycode): {captured}";
                    row.Children.Add(label);
                    exListPanel.Children.Add(row);
                }
            }

            // Перерисовываем список источников.
            srcListPanel.Children.Clear();
            foreach (var src in _settings.Sources)
            {
                var captured = src;
                var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

                if (!captured.BuiltIn)
                {
                    var delBtn = ModUi.DangerButton("Удалить", () => _ = RemoveCustomSourceAsync(captured.Id));
                    delBtn.Padding = new Thickness(10, 4, 10, 4);
                    delBtn.Margin = new Thickness(0, 0, 10, 0);
                    right.Children.Add(delBtn);
                }

                right.Children.Add(ModUi.Switch(captured.Enabled, on => _ = ToggleSourceAsync(captured.Id, on)));

                var subParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(captured.Note))
                    subParts.Add(captured.Note);
                if (captured.LastDomainCount > 0)
                    subParts.Add($"{captured.LastDomainCount:N0} доменов");
                if (!string.IsNullOrWhiteSpace(captured.LastError))
                    subParts.Add("ошибка: " + captured.LastError);

                var row = ModUi.Row(captured.Name, right, string.Join(" · ", subParts));
                row.Margin = new Thickness(0, 0, 0, 10);
                srcListPanel.Children.Add(row);
            }

            // Перерисовываем свой чёрный список.
            blkListPanel.Children.Clear();
            if (_settings.CustomBlocked.Count == 0)
            {
                blkListPanel.Children.Add(ModUi.Caption("Своих правил блокировки нет."));
            }
            else
            {
                foreach (var domain in _settings.CustomBlocked)
                {
                    var captured = domain;
                    var display = AdBlockListParser.FormatForDisplay(captured);
                    var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
                    var removeBtn = ModUi.GhostButton("Убрать", () => _ = RemoveCustomBlockedAsync(captured));
                    removeBtn.Padding = new Thickness(10, 4, 10, 4);
                    DockPanel.SetDock(removeBtn, Dock.Right);
                    row.Children.Add(removeBtn);

                    var label = ModUi.Mono(display);
                    label.VerticalAlignment = VerticalAlignment.Center;
                    if (!string.Equals(display, captured, StringComparison.Ordinal))
                        label.ToolTip = $"DNS (Punycode): {captured}";
                    row.Children.Add(label);
                    blkListPanel.Children.Add(row);
                }
            }
        }

        void OnRefresh() => root.Dispatcher.BeginInvoke(Refresh);
        root.Loaded += (_, _) =>
        {
            UiRefreshRequested -= OnRefresh;
            UiRefreshRequested += OnRefresh;
            Refresh();
            RefreshEngineStateInBackground();
            StartBrowserDohCheckOnce();
        };
        root.Unloaded += (_, _) => UiRefreshRequested -= OnRefresh;

        Refresh();
        RefreshEngineStateInBackground();
        return ModUi.PageScroll(root);
    }
}

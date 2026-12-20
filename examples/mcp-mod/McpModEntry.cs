using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Windows;
using System.Windows.Controls;
using NetZapret.ModApi;

namespace NetZapret.McpMod;

/// <summary>
/// Точка входа официального мода MCP для NetZapret.
/// </summary>
public sealed class McpModEntry : IMod
{
    private const string TabId = "mcp";
    private const int MaxCallLog = 80;

    private IModContext? _context;
    private IModAutomation? _api;
    private McpSettings _settings = new();
    private McpTraceRecorder? _traces;
    private McpProtocolHandler? _protocol;
    private McpHttpServer? _server;

    private readonly object _logSync = new();
    private readonly List<McpCallRecord> _calls = [];
    private int _totalCalls;
    private int _errorCalls;
    private event Action? UiRefreshRequested;

    public void Initialize(IModContext context)
    {
        _context = context;
        _api = context.Automation;
        _settings = McpSettings.Load(context.Mod.DataDirectory);

        if (_api is not null)
        {
            _traces = new McpTraceRecorder(context.Mod.DataDirectory, () => _settings, context.HostVersion, McpProtocolHandler.ModVersion, context.Log);
            _protocol = new McpProtocolHandler(_api, () => _settings, context.HostVersion, RecordCall, _traces);
            _server = new McpHttpServer(_protocol, () => _settings, context.Log);

            if (_settings.Enabled)
                _server.Start(_settings.Port, out _);
        }

        context.RegisterTab(new ModTab(
            Id: TabId,
            Title: "MCP (ИИ)",
            Glyph: "\uE99A",
            CreateView: BuildView)
        {
            Placement = new ModTabPlacement(AnchorSection: "mods", Position: ModTabPosition.Before),
            Tooltip = "MCP-сервер для подключения ИИ-агентов (диагностика, A/B/A-тесты, управление)",
        });

        context.RegisterSearchTask(new ModSearchTask(
            Id: "open-mcp",
            Title: "MCP-сервер для ИИ-агентов",
            Keywords: "mcp ai агент ии claude cursor codex aba",
            OnSelect: () => context.OpenSection($"mod:{context.Mod.Id}:{TabId}"),
            SectionLabel: "MCP (ИИ)"));

        context.RegisterTrayItem(new ModTrayItem(
            Id: "toggle-mcp",
            Title: "Открыть MCP (ИИ)",
            OnClick: () => context.OpenSection($"mod:{context.Mod.Id}:{TabId}")));

        context.RegisterDoctorCheck("MCP для ИИ-агентов", RunDoctorCheck);
        UpdateBadge();
    }

    public void Shutdown()
    {
        UiRefreshRequested = null;
        _server?.Dispose();
        _server = null;
    }

    public FrameworkElement CreateSettingsView() => BuildView();

    private IReadOnlyList<ModDoctorItem> RunDoctorCheck()
    {
        if (_api is null)
            return [new("Текущая версия NetZapret не предоставляет IModAutomation — обновите программу.", ModDoctorLevel.Bad)];

        if (!_settings.Enabled)
            return [new("MCP-сервер выключен (включается на вкладке «MCP (ИИ)»).", ModDoctorLevel.Ok)];

        if (_server?.IsRunning == true)
        {
            var perms = _settings.AllowControlAndEdits
                ? "чтение + тесты + управление"
                : (_settings.AllowNetworkTestsAndAba ? "чтение + тесты (без правок)" : "только чтение");
            return [new($"MCP-сервер работает на {_server.EndpointUrl} ({perms}).", ModDoctorLevel.Ok)];
        }

        return [new($"MCP-сервер включён, но не запустился: {_server?.LastError ?? "неизвестная ошибка"}", ModDoctorLevel.Warn)];
    }

    private void RecordCall(McpCallRecord record)
    {
        lock (_logSync)
        {
            _totalCalls++;
            if (!record.Ok)
                _errorCalls++;
            _calls.Insert(0, record);
            if (_calls.Count > MaxCallLog)
                _calls.RemoveAt(_calls.Count - 1);
        }

        NotifyUi();
    }

    private void UpdateBadge()
    {
        if (_context is null)
            return;

        bool pending = _api?.GetPendingConfirmation() is not null;
        _context.SetTabBadge(TabId, pending);
    }

    private void NotifyUi()
    {
        UpdateBadge();
        UiRefreshRequested?.Invoke();
    }

    private void SaveSettings(McpSettings next, bool restartServerIfNeeded = false)
    {
        _settings = next;
        if (_context is not null)
            _settings.Save(_context.Mod.DataDirectory);

        if (_server is not null)
        {
            if (!_settings.Enabled)
            {
                _server.Stop();
            }
            else if (restartServerIfNeeded || !_server.IsRunning || _server.BoundPort != _settings.Port)
            {
                _server.Start(_settings.Port, out _);
            }
        }

        NotifyUi();
    }

    private FrameworkElement BuildView()
    {
        var root = new StackPanel();
        root.Children.Add(ModUi.Title("MCP-сервер для ИИ-агентов"));

        var subtitle = ModUi.Caption(
            "Позволяет подключать Claude Desktop, Cursor, Codex, Antigravity и других ИИ-агентов для диагностики, " +
            "сетевых тестов, A/B/A-сравнений и автоматической починки сервисов в NetZapret. " +
            "Ссылки подписок и ключи VPN агенту никогда не передаются.");
        subtitle.Margin = new Thickness(0, 4, 0, 16);
        root.Children.Add(subtitle);

        if (_api is null)
        {
            root.Children.Add(ModUi.Card(ModUi.Caption(
                "Эта версия NetZapret не поддерживает IModAutomation. Обновите NetZapret до актуальной сборки."), "Danger"));
            return ModUi.PageScroll(root);
        }

        // --- Статус и запуск ---
        var statusCardBody = new StackPanel();
        var statusHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        var statusBadgeHost = new ContentControl();
        var endpointText = ModUi.Mono(_server?.EndpointUrl ?? $"http://127.0.0.1:{_settings.Port}/mcp");
        endpointText.Margin = new Thickness(12, 0, 0, 0);
        endpointText.VerticalAlignment = VerticalAlignment.Center;
        statusHeader.Children.Add(statusBadgeHost);
        statusHeader.Children.Add(endpointText);
        statusCardBody.Children.Add(statusHeader);

        var errorCaption = ModUi.Caption(string.Empty);
        errorCaption.Margin = new Thickness(0, 0, 0, 8);
        errorCaption.Visibility = Visibility.Collapsed;
        statusCardBody.Children.Add(errorCaption);

        var enabledSwitch = ModUi.Switch(_settings.Enabled, on => SaveSettings(_settings with { Enabled = on }, restartServerIfNeeded: true));
        statusCardBody.Children.Add(ModUi.Row(
            "Включить локальный MCP-сервер",
            enabledSwitch,
            "Слушает только 127.0.0.1 с проверкой Bearer-токена и заголовков Host/Origin."));

        var portBox = ModUi.TextBox(_settings.Port.ToString(), "Порт 1024..65535");
        portBox.Width = 96;
        var portPanel = new StackPanel { Orientation = Orientation.Horizontal };
        portPanel.Children.Add(portBox);
        var applyPortBtn = ModUi.GhostButton("Применить", () =>
        {
            if (int.TryParse(portBox.Text.Trim(), out int p) && p is >= 1024 and <= 65535)
                SaveSettings(_settings with { Port = p }, restartServerIfNeeded: true);
        });
        applyPortBtn.Margin = new Thickness(8, 0, 0, 0);
        portPanel.Children.Add(applyPortBtn);

        var portRow = ModUi.Row("Порт на 127.0.0.1", portPanel, "По умолчанию 21095.");
        portRow.Margin = new Thickness(0, 12, 0, 0);
        statusCardBody.Children.Add(portRow);

        var tokenButtons = new StackPanel { Orientation = Orientation.Horizontal };
        var copyNote = ModUi.Caption(string.Empty);
        copyNote.Margin = new Thickness(0, 8, 0, 0);

        tokenButtons.Children.Add(ModUi.GhostButton("Скопировать токен", () =>
        {
            CopyText(_settings.AuthToken);
            copyNote.Text = "Токен скопирован в буфер обмена (храните его в тайне от посторонних).";
        }));
        var regenBtn = ModUi.GhostButton("Новый токен", () =>
        {
            SaveSettings(_settings with { AuthToken = McpSettings.GenerateToken() });
            copyNote.Text = "Сгенерирован новый Bearer-токен. Обновите конфиг ИИ-клиента.";
        });
        regenBtn.Margin = new Thickness(8, 0, 0, 0);
        tokenButtons.Children.Add(regenBtn);

        var tokenRow = ModUi.Row("Токен доступа (Bearer)", tokenButtons, "Обязателен для всех запросов к /mcp.");
        tokenRow.Margin = new Thickness(0, 12, 0, 0);
        statusCardBody.Children.Add(tokenRow);
        statusCardBody.Children.Add(copyNote);

        var statusCard = ModUi.Card(statusCardBody);
        statusCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(statusCard);

        // --- Права доступа и предохранители ---
        var permsBody = new StackPanel();
        var readSwitch = ModUi.Switch(_settings.AllowReadAndDiagnostics, on => SaveSettings(_settings with { AllowReadAndDiagnostics = on }));
        permsBody.Children.Add(ModUi.Row(
            "1. Чтение и диагностика",
            readSwitch,
            "Статус, настройки (без ключей), Doctor, where, маршруты, очищенные логи и «Наблюдение»."));

        var netSwitch = ModUi.Switch(_settings.AllowNetworkTestsAndAba, on => SaveSettings(_settings with { AllowNetworkTestsAndAba = on }));
        var netRow = ModUi.Row(
            "2. Тестирование сети и A/B/A-тесты",
            netSwitch,
            "Пробы сайтов, DNS, YouTube, SpeedTest и атомарные A/B/A-тесты с автооткатом (кратко перезапускают движки).");
        netRow.Margin = new Thickness(0, 12, 0, 0);
        permsBody.Children.Add(netRow);

        var ctrlSwitch = ModUi.Switch(_settings.AllowControlAndEdits, on => SaveSettings(_settings with { AllowControlAndEdits = on }));
        var ctrlRow = ModUi.Row(
            "3. Управление и правки (автопочинка)",
            ctrlSwitch,
            "Добавление правил (в т. ч. по программам), настройки туннеля и обхода по программам, Game Filter, пресеты, фейки, DNS, серверы, отправка отчётов разработчику, перезапуск движков.");
        ctrlRow.Margin = new Thickness(0, 12, 0, 0);
        permsBody.Children.Add(ctrlRow);

        var guardSwitch = ModUi.Switch(_settings.AutoRollbackGuard, on => SaveSettings(_settings with { AutoRollbackGuard = on }));
        var guardRow = ModUi.Row(
            "Автооткат при потере связи с ИИ",
            guardSwitch,
            $"Если после рискованной правки агент не подтвердит связь за {_settings.AutoRollbackSeconds} с, NetZapret сам вернёт прежние настройки.");
        guardRow.Margin = new Thickness(0, 12, 0, 0);
        permsBody.Children.Add(guardRow);

        var pendingPanel = new StackPanel { Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
        var pendingText = ModUi.Caption(string.Empty);
        pendingPanel.Children.Add(pendingText);
        var pendingBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        pendingBtns.Children.Add(ModUi.PrimaryButton("Подтвердить изменения", () =>
        {
            var r = _api.ConfirmPendingChange();
            if (r.Ok)
                _traces?.RecordOutcome("confirm", "ui", r.Message);
            NotifyUi();
        }));
        var rollbackNowBtn = ModUi.DangerButton("Откатить сейчас", () =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var r = await _api.RollbackSnapshotAsync(null, restartEngines: true);
                    if (r.Ok)
                        _traces?.RecordOutcome("rollback", "ui", r.Message);
                }
                catch (Exception ex)
                {
                    _context?.Log("ошибка отката снимка: " + ex.GetBaseException().Message);
                }
                finally
                {
                    NotifyUi();
                }
            });
        });
        rollbackNowBtn.Margin = new Thickness(8, 0, 0, 0);
        pendingBtns.Children.Add(rollbackNowBtn);
        pendingPanel.Children.Add(pendingBtns);
        permsBody.Children.Add(pendingPanel);

        var permsCard = ModUi.Card(permsBody);
        permsCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(permsCard);

        // --- Быстрое подключение ИИ-клиентов ---
        var connectBody = new StackPanel();
        connectBody.Children.Add(new TextBlock { Text = "Подключение ИИ-клиентов", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        connectBody.Children.Add(ModUi.Caption(
            "Скопируйте готовый блок JSON в настройки MCP вашего клиента (Cursor, Claude Desktop, Codex, Antigravity и др.). " +
            "Для клиентов без HTTP MCP используйте stdio-мостик (не требует прав администратора)."));

        var copyRow = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var copyStatus = ModUi.Caption(string.Empty);
        copyStatus.Margin = new Thickness(0, 8, 0, 0);

        var httpBtn = ModUi.PrimaryButton("Скопировать HTTP конфиг", () =>
        {
            CopyText(BuildHttpClientConfigJson());
            copyStatus.Text = "Конфиг Streamable HTTP скопирован в буфер обмена.";
        });
        httpBtn.Margin = new Thickness(0, 0, 8, 8);
        copyRow.Children.Add(httpBtn);

        var stdioBtn = ModUi.GhostButton("Скопировать stdio-мостик конфиг", () =>
        {
            CopyText(BuildStdioClientConfigJson());
            copyStatus.Text = "Конфиг stdio-мостика скопирован в буфер обмена.";
        });
        stdioBtn.Margin = new Thickness(0, 0, 8, 8);
        copyRow.Children.Add(stdioBtn);

        var claudeCliBtn = ModUi.GhostButton("Команда Claude Code", () =>
        {
            CopyText(BuildClaudeCodeCliCommand());
            copyStatus.Text = "Команда подключения для Claude Code CLI скопирована в буфер обмена.";
        });
        claudeCliBtn.Margin = new Thickness(0, 0, 8, 8);
        copyRow.Children.Add(claudeCliBtn);

        var codexCliBtn = ModUi.GhostButton("Команда Codex CLI", () =>
        {
            CopyText(BuildCodexCliCommand());
            copyStatus.Text = "Команда подключения для Codex CLI скопирована в буфер обмена.";
        });
        codexCliBtn.Margin = new Thickness(0, 0, 8, 8);
        copyRow.Children.Add(codexCliBtn);

        var rollbackLastBtn = ModUi.DangerButton("Откатить последний снимок", () =>
        {
            copyStatus.Text = "Выполняется откат к последнему снимку…";
            _ = Task.Run(async () =>
            {
                try
                {
                    var r = await _api.RollbackSnapshotAsync(null, restartEngines: true);
                    if (r.Ok)
                        _traces?.RecordOutcome("rollback", "ui", r.Message);
                    _ = root.Dispatcher.BeginInvoke(() => copyStatus.Text = r.Message);
                }
                catch (Exception ex)
                {
                    var msg = "Ошибка отката: " + ex.GetBaseException().Message;
                    _ = root.Dispatcher.BeginInvoke(() => copyStatus.Text = msg);
                }
                finally
                {
                    NotifyUi();
                }
            });
        });
        rollbackLastBtn.Margin = new Thickness(0, 0, 0, 8);
        copyRow.Children.Add(rollbackLastBtn);

        connectBody.Children.Add(copyRow);
        connectBody.Children.Add(copyStatus);

        var connectCard = ModUi.Card(connectBody);
        connectCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(connectCard);

        // --- Журнал вызовов ИИ-агента и опциональные отладочные трассы ---
        var logBody = new StackPanel();
        var traceSwitch = ModUi.Switch(_settings.RecordTraces, on => SaveSettings(_settings with { RecordTraces = on }));
        var traceRow = ModUi.Row(
            "Записывать отладочные трассы (JSONL)",
            traceSwitch,
            "Выключено по умолчанию. Пишет сессии, вызовы инструментов и очищенные ответы (без ключей и подписок) в mods\\mcp\\data\\traces\\raw\\*.jsonl с ротацией до 25 файлов по 2 МБ.");
        traceRow.Margin = new Thickness(0, 0, 0, 10);
        logBody.Children.Add(traceRow);

        var traceActions = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var traceButtons = new StackPanel { Orientation = Orientation.Horizontal };
        var openTracesBtn = ModUi.GhostButton("Папка трасс", () => OpenTracesFolder());
        var clearTracesBtn = ModUi.GhostButton("Очистить трассы", () =>
        {
            _traces?.ClearAll();
            NotifyUi();
        });
        clearTracesBtn.Margin = new Thickness(8, 0, 0, 0);
        traceButtons.Children.Add(openTracesBtn);
        traceButtons.Children.Add(clearTracesBtn);
        DockPanel.SetDock(traceButtons, Dock.Right);
        traceActions.Children.Add(traceButtons);
        var traceStatsText = ModUi.Caption(string.Empty);
        traceStatsText.VerticalAlignment = VerticalAlignment.Center;
        traceActions.Children.Add(traceStatsText);
        logBody.Children.Add(traceActions);

        var logHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var clearLogBtn = ModUi.GhostButton("Очистить журнал", () =>
        {
            lock (_logSync)
            {
                _calls.Clear();
                _totalCalls = 0;
                _errorCalls = 0;
            }
            NotifyUi();
        });
        DockPanel.SetDock(clearLogBtn, Dock.Right);
        logHeader.Children.Add(clearLogBtn);
        var logHeaderTitle = new TextBlock { Text = "Последние вызовы ИИ-агента", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        logHeader.Children.Add(logHeaderTitle);
        logBody.Children.Add(logHeader);

        var logText = ModUi.Mono("Вызовов пока не было.");
        logBody.Children.Add(logText);

        var logCard = ModUi.Card(logBody);
        root.Children.Add(logCard);

        void Refresh()
        {
            enabledSwitch.IsChecked = _settings.Enabled;
            readSwitch.IsChecked = _settings.AllowReadAndDiagnostics;
            netSwitch.IsChecked = _settings.AllowNetworkTestsAndAba;
            ctrlSwitch.IsChecked = _settings.AllowControlAndEdits;
            guardSwitch.IsChecked = _settings.AutoRollbackGuard;
            traceSwitch.IsChecked = _settings.RecordTraces;
            if (!portBox.IsKeyboardFocusWithin)
                portBox.Text = _settings.Port.ToString();

            var (traceFiles, traceBytes) = _traces?.GetStats() ?? (0, 0);
            traceStatsText.Text = traceFiles == 0
                ? (_settings.RecordTraces ? "Файлов трасс пока нет — запись начнётся с первого вызова." : "Запись трасс выключена.")
                : $"Файлов трасс: {traceFiles} ({FormatSize(traceBytes)}).";
            clearTracesBtn.IsEnabled = traceFiles > 0;

            bool running = _server?.IsRunning == true;
            statusBadgeHost.Content = running
                ? ModUi.Badge("Работает", ModBadgeTone.Accent)
                : (_settings.Enabled ? ModUi.Badge("Ошибка запуска", ModBadgeTone.Danger) : ModUi.Badge("Выключен", ModBadgeTone.Neutral));

            endpointText.Text = _server?.EndpointUrl ?? $"http://127.0.0.1:{_settings.Port}/mcp";

            if (!string.IsNullOrWhiteSpace(_server?.LastError))
            {
                errorCaption.Text = _server.LastError;
                errorCaption.Visibility = Visibility.Visible;
            }
            else
            {
                errorCaption.Visibility = Visibility.Collapsed;
            }

            var pending = _api.GetPendingConfirmation();
            if (pending is not null)
            {
                pendingText.Text = $"Ожидается подтверждение: «{pending.Reason}» (автооткат через ~{pending.SecondsRemaining} с).";
                pendingPanel.Visibility = Visibility.Visible;
            }
            else
            {
                pendingPanel.Visibility = Visibility.Collapsed;
            }

            List<McpCallRecord> snap;
            int totalCalls;
            int errorCalls;
            lock (_logSync)
            {
                snap = [.. _calls];
                totalCalls = _totalCalls;
                errorCalls = _errorCalls;
            }

            logHeaderTitle.Text = totalCalls == 0
                ? "Последние вызовы ИИ-агента"
                : $"Последние вызовы ИИ-агента · всего {totalCalls}, ошибок {errorCalls}";

            logText.Text = snap.Count == 0
                ? "Вызовов пока не было."
                : string.Join("\n", snap.Take(25).Select(c =>
                    $"{c.Timestamp:HH:mm:ss}  {(c.Ok ? "OK " : "ERR")}  {c.ToolName ?? c.Method,-26}  {c.DurationMs,4} мс  {c.Summary}"));
        }

        void OnRefresh() => root.Dispatcher.BeginInvoke(Refresh);
        root.Loaded += (_, _) =>
        {
            UiRefreshRequested -= OnRefresh;
            UiRefreshRequested += OnRefresh;
            Refresh();
        };
        root.Unloaded += (_, _) => UiRefreshRequested -= OnRefresh;

        Refresh();
        return ModUi.PageScroll(root);
    }

    private string BuildHttpClientConfigJson()
    {
        var payload = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["netzapret"] = new
                {
                    url = _server?.EndpointUrl ?? $"http://127.0.0.1:{_settings.Port}/mcp",
                    headers = new Dictionary<string, string>
                    {
                        ["Authorization"] = $"Bearer {_settings.AuthToken}",
                    },
                },
            },
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        });
    }

    private string BuildStdioClientConfigJson()
    {
        var bridgePath = Path.Combine(_context?.Mod.Directory ?? ".", "NetZapret.McpBridge.exe");
        var settingsPath = McpSettings.SettingsPath(_context?.Mod.DataDirectory ?? ".");

        var payload = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["netzapret"] = new
                {
                    command = bridgePath,
                    args = new[] { "--settings", settingsPath },
                },
            },
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        });
    }

    private string BuildClaudeCodeCliCommand()
    {
        var url = _server?.EndpointUrl ?? $"http://127.0.0.1:{_settings.Port}/mcp";
        return $"claude mcp add --transport http netzapret \"{url}\" --header \"Authorization: Bearer {_settings.AuthToken}\"";
    }

    private string BuildCodexCliCommand()
    {
        var bridgePath = Path.Combine(_context?.Mod.Directory ?? ".", "NetZapret.McpBridge.exe");
        var settingsPath = McpSettings.SettingsPath(_context?.Mod.DataDirectory ?? ".");
        return $"codex mcp add netzapret -- \"{bridgePath}\" --settings \"{settingsPath}\"";
    }

    private void OpenTracesFolder()
    {
        var dir = _traces?.RawDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            return;

        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _context?.Log("не удалось открыть папку трасс: " + ex.GetBaseException().Message);
            }
        });
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} Б",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} КБ",
        _ => $"{bytes / (1024.0 * 1024.0):0.##} МБ",
    };

    private static void CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception)
        {
        }
    }
}

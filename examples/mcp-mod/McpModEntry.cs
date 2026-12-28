using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NetZapret.ModApi;

namespace NetZapret.McpMod;

/// <summary>
/// Точка входа официального мода MCP для NetZapret.
/// </summary>
public sealed class McpModEntry : IMod
{
    private const string TabId = "mcp";
    private const int MaxCallLog = 80;
    internal const string PartnerUrl = "https://claude-hub.ru/?ref=8g7w6csz";
    internal const string PartnerPromoCode = "TRY-8G7W6C";

    // Официальный векторный знак Claude (viewBox 0 0 24 24, #D97757) — заморожен один раз.
    private static readonly Geometry ClaudeLogoGeometry = Freeze(Geometry.Parse(
        "M11.376 24L10.776 23.544L10.44 22.8L10.776 21.312L11.16 19.392L11.472 17.856L11.76 15.96L11.928 15.336L11.904 15.288L11.784 15.312L10.344 17.28L8.16 20.232L6.432 22.056L6.024 22.224L5.304 21.864L5.376 21.192L5.784 20.616L8.16 17.568L9.6 15.672L10.536 14.592L10.512 14.448H10.464L4.128 18.576L3 18.72L2.496 18.264L2.568 17.52L2.808 17.28L4.704 15.96L9.432 13.32L9.504 13.08L9.432 12.96H9.192L8.4 12.912L5.712 12.84L3.384 12.744L1.104 12.624L0.528 12.504L0 11.784L0.048 11.424L0.528 11.112L1.224 11.16L2.736 11.28L5.016 11.424L6.672 11.52L9.12 11.784H9.504L9.552 11.616L9.432 11.52L9.336 11.424L6.96 9.84L4.416 8.16L3.072 7.176L2.352 6.672L1.992 6.216L1.848 5.208L2.496 4.488L3.384 4.56L3.6 4.608L4.488 5.304L6.384 6.768L8.88 8.616L9.24 8.904L9.408 8.808V8.736L9.24 8.472L7.896 6.024L6.456 3.528L5.808 2.496L5.64 1.872C5.576 1.656 5.544 1.416 5.544 1.152L6.288 0.144001L6.696 0L7.704 0.144001L8.112 0.504001L8.736 1.92L9.72 4.152L11.28 7.176L11.736 8.088L11.976 8.904L12.072 9.168H12.24V9.024L12.36 7.296L12.6 5.208L12.84 2.52L12.912 1.752L13.296 0.840001L14.04 0.360001L14.616 0.624001L15.096 1.32L15.024 1.752L14.76 3.6L14.184 6.504L13.824 8.472H14.04L14.28 8.208L15.264 6.912L16.92 4.848L17.64 4.032L18.504 3.12L19.056 2.688H20.088L20.832 3.816L20.496 4.992L19.44 6.336L18.552 7.464L17.28 9.168L16.512 10.536L16.584 10.632H16.752L19.608 10.008L21.168 9.744L22.992 9.432L23.832 9.816L23.928 10.2L23.592 11.016L21.624 11.496L19.32 11.952L15.888 12.768L15.84 12.792L15.888 12.864L17.424 13.008L18.096 13.056H19.728L22.752 13.272L23.544 13.8L24 14.424L23.928 14.928L22.704 15.528L21.072 15.144L17.232 14.232L15.936 13.92H15.744V14.016L16.848 15.096L18.84 16.896L21.36 19.224L21.48 19.8L21.168 20.28L20.832 20.232L18.624 18.552L17.76 17.808L15.84 16.2H15.72V16.368L16.152 17.016L18.504 20.544L18.624 21.624L18.456 21.96L17.832 22.176L17.184 22.056L15.792 20.136L14.376 17.952L13.224 16.008L13.104 16.104L12.408 23.352L12.096 23.712L11.376 24Z"));

    private static readonly SolidColorBrush ClaudeLogoBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x57)));

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }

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
            SectionLabel: "MCP (ИИ)",
            Icon: ModIcon.FromGlyph("\uE99A")));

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

        // Шапка страницы: единый вид со встроенными вкладками, вводный текст убран в «i».
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 16) };
        titleRow.Children.Add(ModUi.Title("MCP (ИИ)"));
        titleRow.Children.Add(ModUi.Info(
            "Локальный MCP-сервер для подключения Claude Desktop, Cursor, Codex, Antigravity и других ИИ-агентов: диагностика, сетевые тесты, A/B/A-сравнения и автопочинка.\n\n" +
            "Ссылки подписок и ключи VPN агенту никогда не передаются."));
        root.Children.Add(titleRow);

        if (_api is null)
        {
            root.Children.Add(ModUi.Card(ModUi.Caption(
                "Эта версия NetZapret не поддерживает IModAutomation. Обновите NetZapret до актуальной сборки."), "Danger"));
            return ModUi.PageScroll(root);
        }

        // --- Партнёрская карточка наверху вкладки: в родном стиле NetZapret, закрывается навсегда ---
        var partnerGrid = new Grid();
        partnerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        partnerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var partnerLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        var partnerHead = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };

        var partnerMark = new System.Windows.Shapes.Path
        {
            Name = "PartnerLogo",
            Data = ClaudeLogoGeometry,
            Fill = ClaudeLogoBrush,
            Width = 22,
            Height = 22,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 10, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var partnerTitle = new TextBlock
        {
            Text = "ClaudeHub — Claude Code и Codex без VPN",
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 2),
        };
        var partnerBadge = ModUi.Badge("партнёр", ModBadgeTone.Neutral);
        partnerBadge.Margin = new Thickness(0, 0, 0, 2);

        partnerHead.Children.Add(partnerMark);
        partnerHead.Children.Add(partnerTitle);
        partnerHead.Children.Add(partnerBadge);
        partnerLeft.Children.Add(partnerHead);

        var partnerDesc = ModUi.Caption("Личный выбор автора: облачные подписки из РФ, локальный MCP NetZapret подключается напрямую.");
        partnerDesc.Margin = new Thickness(0, 6, 0, 0);
        partnerLeft.Children.Add(partnerDesc);

        var partnerNote = ModUi.Caption(string.Empty);
        partnerNote.Margin = new Thickness(0, 6, 0, 0);
        partnerNote.Visibility = Visibility.Collapsed;
        partnerLeft.Children.Add(partnerNote);

        Grid.SetColumn(partnerLeft, 0);
        partnerGrid.Children.Add(partnerLeft);

        var partnerActions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var copyPromoBtn = ModUi.GhostButton($"Триал: {PartnerPromoCode}", () =>
        {
            var ok = CopyText(PartnerPromoCode);
            partnerNote.Text = ok
                ? $"Промокод {PartnerPromoCode} скопирован в буфер обмена."
                : "Не удалось скопировать промокод в буфер обмена.";
            partnerNote.SetResourceReference(TextBlock.ForegroundProperty, ok ? "Accent" : "Danger");
            partnerNote.Visibility = Visibility.Visible;
        }, ModIcon.FromGlyph("\uE8C8"), "Скопировать промокод на бесплатный триал в ClaudeHub");
        copyPromoBtn.Name = "CopyPartnerPromoButton";
        copyPromoBtn.Margin = new Thickness(0, 0, 8, 0);
        partnerActions.Children.Add(copyPromoBtn);

        var openPartnerBtn = ModUi.GhostButton("Открыть", OpenPartnerUrl, ModIcon.FromGlyph("\uE8A7"), "Открыть ClaudeHub в браузере (партнёрская ссылка)");
        openPartnerBtn.Name = "OpenPartnerButton";
        openPartnerBtn.Margin = new Thickness(0, 0, 8, 0);
        partnerActions.Children.Add(openPartnerBtn);

        Border partnerCard = null!;
        var dismissPartnerBtn = ModUi.IconButton(ModIcon.FromGlyph("\uE711"), () =>
        {
            partnerCard.Visibility = Visibility.Collapsed;
            SaveSettings(_settings with { HidePartnerCard = true });
        }, "Скрыть карточку");
        dismissPartnerBtn.Name = "DismissPartnerButton";
        partnerActions.Children.Add(dismissPartnerBtn);

        Grid.SetColumn(partnerActions, 1);
        partnerGrid.Children.Add(partnerActions);

        partnerCard = ModUi.Card(partnerGrid);
        partnerCard.Name = "PartnerCard";
        partnerCard.Margin = new Thickness(0, 0, 0, 14);
        partnerCard.Visibility = _settings.HidePartnerCard ? Visibility.Collapsed : Visibility.Visible;
        root.Children.Add(partnerCard);

        // --- Карточка 1: Сервер ---
        var statusCardBody = new StackPanel();
        var statusHeader = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var statusBadge = ModUi.Badge("Выключен", ModBadgeTone.Neutral);
        statusBadge.Margin = new Thickness(0, 0, 10, 4);
        var endpointText = ModUi.Mono(_server?.EndpointUrl ?? $"http://127.0.0.1:{_settings.Port}/mcp");
        endpointText.VerticalAlignment = VerticalAlignment.Center;
        endpointText.Margin = new Thickness(0, 0, 0, 4);
        statusHeader.Children.Add(statusBadge);
        statusHeader.Children.Add(endpointText);
        statusCardBody.Children.Add(statusHeader);

        var errorCaption = ModUi.Caption(string.Empty);
        errorCaption.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        errorCaption.Margin = new Thickness(0, 0, 0, 8);
        errorCaption.Visibility = Visibility.Collapsed;
        statusCardBody.Children.Add(errorCaption);

        statusCardBody.Children.Add(ModUi.RowLine());

        var enabledCtrl = ModUi.SwitchWithLabel(
            _settings.Enabled,
            on => SaveSettings(_settings with { Enabled = on }, restartServerIfNeeded: true),
            out var enabledSwitch,
            out var enabledWord);
        statusCardBody.Children.Add(ModUi.Row(
            "Включить локальный MCP-сервер",
            enabledCtrl,
            subtitle: null,
            info: "Слушает только 127.0.0.1 с проверкой Bearer-токена и заголовков Host/Origin."));

        statusCardBody.Children.Add(ModUi.RowLine());

        var copyNote = ModUi.Caption(string.Empty);
        copyNote.Margin = new Thickness(0, 8, 0, 0);
        copyNote.Visibility = Visibility.Collapsed;

        void SetServerNote(string text, string brushKey = "Muted")
        {
            copyNote.Text = text;
            copyNote.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
            copyNote.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        var portBox = ModUi.TextBoxWithHint(_settings.Port.ToString(), "21095", clearable: false, tooltip: "Порт 1024..65535 (по умолчанию 21095)");
        portBox.Width = 96;

        void ApplyPort()
        {
            if (int.TryParse(portBox.Text.Trim(), out int p) && p is >= 1024 and <= 65535)
            {
                SetServerNote(string.Empty);
                SaveSettings(_settings with { Port = p }, restartServerIfNeeded: true);
            }
            else
            {
                SetServerNote("Порт должен быть числом от 1024 до 65535.", "Danger");
            }
        }

        portBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                ApplyPort();
            }
        };

        var portPanel = new StackPanel { Orientation = Orientation.Horizontal };
        portPanel.Children.Add(portBox);
        var applyPortBtn = ModUi.GhostButton("Применить", ApplyPort);
        applyPortBtn.Margin = new Thickness(8, 0, 0, 0);
        portPanel.Children.Add(applyPortBtn);

        statusCardBody.Children.Add(ModUi.Row("Порт на 127.0.0.1", portPanel, subtitle: null, info: "По умолчанию 21095."));

        statusCardBody.Children.Add(ModUi.RowLine());

        var tokenButtons = new WrapPanel { Orientation = Orientation.Horizontal };
        var copyTokenBtn = ModUi.GhostButton("Скопировать", () =>
        {
            if (CopyText(_settings.AuthToken))
                SetServerNote("Bearer-токен скопирован в буфер обмена.");
            else
                SetServerNote("Не удалось записать токен в буфер обмена.", "Danger");
        }, ModIcon.FromGlyph("\uE8C8"), "Скопировать Bearer-токен");
        copyTokenBtn.Margin = new Thickness(0, 0, 8, 0);
        tokenButtons.Children.Add(copyTokenBtn);

        var regenBtn = ModUi.GhostButton("Обновить", () =>
        {
            SaveSettings(_settings with { AuthToken = McpSettings.GenerateToken() });
            SetServerNote("Сгенерирован новый Bearer-токен — обновите конфиг ИИ-клиента.", "Warn");
        }, ModIcon.FromGlyph("\uE72C"), "Сгенерировать новый Bearer-токен");
        tokenButtons.Children.Add(regenBtn);

        statusCardBody.Children.Add(ModUi.Row("Токен доступа (Bearer)", tokenButtons, subtitle: null, info: "Обязателен для всех HTTP-запросов к /mcp."));
        statusCardBody.Children.Add(copyNote);

        var statusCard = ModUi.Card(statusCardBody);
        statusCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(statusCard);

        // --- Карточка 2: Права и безопасность ---
        var permsBody = new StackPanel();
        var permsHead = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var permsTitle = new TextBlock { Text = "Права и безопасность", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var toolsBadge = ModUi.Badge("Инструментов: 62", ModBadgeTone.Neutral);
        var dangerBadge = ModUi.Badge("Правки открыты", ModBadgeTone.Warn);
        dangerBadge.Margin = new Thickness(8, 0, 0, 0);
        dangerBadge.Visibility = Visibility.Collapsed;
        permsHead.Children.Add(permsTitle);
        permsHead.Children.Add(toolsBadge);
        permsHead.Children.Add(dangerBadge);
        permsBody.Children.Add(permsHead);

        var readCtrl = ModUi.SwitchWithLabel(
            _settings.AllowReadAndDiagnostics,
            on => SaveSettings(_settings with { AllowReadAndDiagnostics = on }),
            out var readSwitch,
            out var readWord);
        permsBody.Children.Add(ModUi.Row(
            "1. Чтение и диагностика",
            readCtrl,
            subtitle: null,
            info: "Статус, настройки (без ключей), Doctor, where, маршруты, очищенные логи и «Наблюдение»."));

        permsBody.Children.Add(ModUi.RowLine());

        var netCtrl = ModUi.SwitchWithLabel(
            _settings.AllowNetworkTestsAndAba,
            on => SaveSettings(_settings with { AllowNetworkTestsAndAba = on }),
            out var netSwitch,
            out var netWord);
        permsBody.Children.Add(ModUi.Row(
            "2. Тестирование сети и A/B/A-тесты",
            netCtrl,
            subtitle: null,
            info: "Пробы сайтов, DNS, YouTube, SpeedTest и атомарные A/B/A-тесты с автооткатом (кратко перезапускают движки)."));

        permsBody.Children.Add(ModUi.RowLine());

        var ctrlCtrl = ModUi.SwitchWithLabel(
            _settings.AllowControlAndEdits,
            on => SaveSettings(_settings with { AllowControlAndEdits = on }),
            out var ctrlSwitch,
            out var ctrlWord);
        permsBody.Children.Add(ModUi.Row(
            "3. Управление и правки (автопочинка)",
            ctrlCtrl,
            subtitle: null,
            info: "Добавление правил (в т. ч. по программам), настройки туннеля, Game Filter, пресеты, фейки, DNS, серверы, отправка отчётов разработчику, перезапуск движков."));

        permsBody.Children.Add(ModUi.RowLine());

        int[] rollbackChoices = [30, 60, 90, 180, 300];
        int initialTimeoutIdx = Array.IndexOf(rollbackChoices, _settings.AutoRollbackSeconds);
        if (initialTimeoutIdx < 0) initialTimeoutIdx = 2;

        var guardRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var timeoutCombo = ModUi.ComboBox(
            rollbackChoices.Select(s => $"{s} с"),
            initialTimeoutIdx,
            idx => SaveSettings(_settings with { AutoRollbackSeconds = rollbackChoices[idx] }),
            "Время ожидания подтверждения перед автооткатом");
        timeoutCombo.Width = 84;
        timeoutCombo.Margin = new Thickness(0, 0, 12, 0);
        guardRight.Children.Add(timeoutCombo);
        guardRight.Children.Add(ModUi.SwitchWithLabel(
            _settings.AutoRollbackGuard,
            on => SaveSettings(_settings with { AutoRollbackGuard = on }),
            out var guardSwitch,
            out var guardWord));

        permsBody.Children.Add(ModUi.Row(
            "Автооткат при потере связи с ИИ",
            guardRight,
            subtitle: null,
            info: "Если после рискованной правки агент не подтвердит связь за выбранное время, NetZapret сам вернёт прежние настройки."));

        permsBody.Children.Add(ModUi.RowLine());

        var rollbackStatus = ModUi.Caption(string.Empty);
        rollbackStatus.Margin = new Thickness(0, 8, 0, 0);
        rollbackStatus.Visibility = Visibility.Collapsed;

        var rollbackLastBtn = ModUi.DangerButton("Откатить последний снимок", () =>
        {
            if (!ConfirmDestructive(
                    "Откат снимка",
                    "Откатить настройки к последнему снимку перед правками ИИ и перезапустить движки?",
                    "Откатить"))
                return;

            rollbackStatus.Text = "Выполняется откат к последнему снимку…";
            rollbackStatus.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            rollbackStatus.Visibility = Visibility.Visible;
            _ = Task.Run(async () =>
            {
                try
                {
                    var r = await _api.RollbackSnapshotAsync(null, restartEngines: true);
                    if (r.Ok)
                        _traces?.RecordOutcome("rollback", "ui", r.Message);
                    _ = root.Dispatcher.BeginInvoke(() =>
                    {
                        rollbackStatus.Text = r.Message;
                        rollbackStatus.SetResourceReference(TextBlock.ForegroundProperty, r.Ok ? "Accent" : "Danger");
                        rollbackStatus.Visibility = Visibility.Visible;
                    });
                }
                catch (Exception ex)
                {
                    var msg = "Ошибка отката: " + ex.GetBaseException().Message;
                    _ = root.Dispatcher.BeginInvoke(() =>
                    {
                        rollbackStatus.Text = msg;
                        rollbackStatus.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
                        rollbackStatus.Visibility = Visibility.Visible;
                    });
                }
                finally
                {
                    NotifyUi();
                }
            });
        }, ModIcon.FromGlyph("\uE7A7"));

        permsBody.Children.Add(ModUi.Row(
            "Аварийный откат снимка",
            rollbackLastBtn,
            subtitle: null,
            info: "Возвращает настройки из последнего снимка, сделанного перед правками ИИ-агента, и перезапускает движки."));
        permsBody.Children.Add(rollbackStatus);

        // Выделенный баннер активного ожидания подтверждения с живым таймером.
        var pendingInner = new StackPanel();
        var pendingText = ModUi.Caption(string.Empty);
        pendingText.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
        pendingInner.Children.Add(pendingText);
        var pendingBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        pendingBtns.Children.Add(ModUi.PrimaryButton("Подтвердить изменения", () =>
        {
            var r = _api.ConfirmPendingChange();
            if (r.Ok)
                _traces?.RecordOutcome("confirm", "ui", r.Message);
            NotifyUi();
        }, ModIcon.FromGlyph("\uE73E")));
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
        }, ModIcon.FromGlyph("\uE7A7"));
        rollbackNowBtn.Margin = new Thickness(8, 0, 0, 0);
        pendingBtns.Children.Add(rollbackNowBtn);
        pendingInner.Children.Add(pendingBtns);

        var pendingPanel = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 12, 0, 0),
            Child = pendingInner,
            Visibility = Visibility.Collapsed,
        };
        pendingPanel.SetResourceReference(Border.BackgroundProperty, "Raised");
        pendingPanel.SetResourceReference(Border.BorderBrushProperty, "Warn");
        permsBody.Children.Add(pendingPanel);

        var permsCard = ModUi.Card(permsBody);
        permsCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(permsCard);

        // --- Карточка 3: Подключение ИИ-клиентов (Segment + предпросмотр с маскировкой токена) ---
        int connectIdx = 0;
        bool revealToken = false;
        var connectBody = new StackPanel();
        var connectHead = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        connectHead.Inlines.Add(new Run("Подключение ИИ-клиентов"));
        connectHead.Inlines.Add(new InlineUIContainer(ModUi.Info(
            "Выберите формат вашего ИИ-клиента и скопируйте готовый блок конфигурации или команду CLI. " +
            "Для клиентов без HTTP MCP используйте stdio-мостик (не требует прав администратора).")) { BaselineAlignment = BaselineAlignment.Center });
        connectBody.Children.Add(connectHead);

        var snippetBox = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 112,
            Margin = new Thickness(0, 10, 0, 0),
        };
        snippetBox.SetResourceReference(TextBox.FontFamilyProperty, "MonoFont");
        snippetBox.FontSize = 11.5;

        string CurrentSnippet(bool masked) => connectIdx switch
        {
            1 => BuildStdioClientConfigJson(),
            2 => BuildClaudeCodeCliCommand(masked),
            3 => BuildCodexCliCommand(),
            _ => BuildHttpClientConfigJson(masked),
        };

        var copyStatus = ModUi.Caption(string.Empty);
        copyStatus.Margin = new Thickness(0, 8, 0, 0);
        copyStatus.Visibility = Visibility.Collapsed;

        Button? revealTokenBtn = null;
        void UpdateSnippetDisplay()
        {
            bool hasToken = connectIdx is 0 or 2;
            if (revealTokenBtn is not null)
            {
                revealTokenBtn.Visibility = hasToken ? Visibility.Visible : Visibility.Collapsed;
                revealTokenBtn.Content = revealToken ? "Скрыть токен" : "Показать токен";
            }

            snippetBox.Text = CurrentSnippet(masked: !revealToken);
        }

        var connectBar = new WrapPanel { Orientation = Orientation.Horizontal };
        var (clientSegBox, _) = ModUi.SegmentGroup(["HTTP JSON", "stdio-мостик", "Claude Code", "Codex CLI"], 0, idx =>
        {
            connectIdx = idx;
            UpdateSnippetDisplay();
        });
        clientSegBox.Margin = new Thickness(0, 0, 10, 4);
        connectBar.Children.Add(clientSegBox);

        revealTokenBtn = ModUi.GhostButton("Показать токен", () =>
        {
            revealToken = !revealToken;
            UpdateSnippetDisplay();
        }, ModIcon.FromGlyph("\uE7B3"), "Показать или скрыть Bearer-токен в предпросмотре (при копировании всегда копируется настоящий токен)");
        revealTokenBtn.Margin = new Thickness(0, 0, 8, 4);
        connectBar.Children.Add(revealTokenBtn);

        var copyConfigBtn = ModUi.PrimaryButton("Скопировать", () =>
        {
            var ok = CopyText(CurrentSnippet(masked: false));
            copyStatus.Text = ok
                ? "Конфигурация скопирована в буфер обмена."
                : "Не удалось записать в буфер обмена.";
            copyStatus.SetResourceReference(TextBlock.ForegroundProperty, ok ? "Accent" : "Danger");
            copyStatus.Visibility = Visibility.Visible;
        }, ModIcon.FromGlyph("\uE8C8"));
        copyConfigBtn.Margin = new Thickness(0, 0, 0, 4);
        connectBar.Children.Add(copyConfigBtn);

        connectBody.Children.Add(connectBar);
        connectBody.Children.Add(snippetBox);
        connectBody.Children.Add(copyStatus);

        var connectCard = ModUi.Card(connectBody);
        connectCard.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(connectCard);

        // --- Карточка 4: Трассировка и журнал вызовов ---
        var logBody = new StackPanel();
        var traceCtrl = ModUi.SwitchWithLabel(
            _settings.RecordTraces,
            on => SaveSettings(_settings with { RecordTraces = on }),
            out var traceSwitch,
            out var traceWord);
        logBody.Children.Add(ModUi.Row(
            "Записывать отладочные трассы (JSONL)",
            traceCtrl,
            subtitle: null,
            info: "Пишет сессии, вызовы инструментов и очищенные ответы (без ключей и подписок) в mods\\mcp\\data\\traces\\raw\\*.jsonl с ротацией до 25 файлов по 2 МБ."));

        var traceActions = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        traceActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        traceActions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var traceStatsText = ModUi.Caption(string.Empty);
        traceStatsText.VerticalAlignment = VerticalAlignment.Center;
        traceStatsText.Margin = new Thickness(0, 0, 12, 0);
        Grid.SetColumn(traceStatsText, 0);
        traceActions.Children.Add(traceStatsText);

        var traceButtons = new StackPanel { Orientation = Orientation.Horizontal };
        var openTracesBtn = ModUi.GhostButton("Папка трасс", () => OpenTracesFolder(), ModIcon.FromGlyph("\uE8B7"));
        var clearTracesBtn = ModUi.GhostButton("Очистить трассы", () =>
        {
            _traces?.ClearAll();
            NotifyUi();
        }, ModIcon.FromGlyph("\uE74D"));
        clearTracesBtn.Margin = new Thickness(8, 0, 0, 0);
        traceButtons.Children.Add(openTracesBtn);
        traceButtons.Children.Add(clearTracesBtn);
        Grid.SetColumn(traceButtons, 1);
        traceActions.Children.Add(traceButtons);
        logBody.Children.Add(traceActions);

        logBody.Children.Add(ModUi.RowLine());

        var logHeader = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        logHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        logHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var logHeaderTitle = new TextBlock
        {
            Text = "Последние вызовы ИИ-агента",
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 12, 0),
        };
        Grid.SetColumn(logHeaderTitle, 0);
        logHeader.Children.Add(logHeaderTitle);

        var clearLogBtn = ModUi.GhostButton("Очистить", () =>
        {
            lock (_logSync)
            {
                _calls.Clear();
                _totalCalls = 0;
                _errorCalls = 0;
            }
            NotifyUi();
        }, ModIcon.FromGlyph("\uE74D"));
        Grid.SetColumn(clearLogBtn, 1);
        logHeader.Children.Add(clearLogBtn);
        logBody.Children.Add(logHeader);

        var logText = ModUi.Mono("Вызовов пока не было.");
        logText.TextWrapping = TextWrapping.NoWrap;
        var logScroll = new ScrollViewer
        {
            MaxHeight = 220,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(0, 0, 16, 4),
            Content = logText,
        };
        logScroll.SetResourceReference(FrameworkElement.StyleProperty, "PageScroll");
        logBody.Children.Add(logScroll);

        var logCard = ModUi.Card(logBody);
        root.Children.Add(logCard);

        // Живой 1-секундный таймер тикает только пока окно видно и открыта плашка подтверждения.
        var pendingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        Window? hostWindow = null;

        bool IsWindowShown() =>
            root.IsLoaded
            && (hostWindow is null || (hostWindow.IsVisible && hostWindow.WindowState != WindowState.Minimized));

        void SyncPendingTimer()
        {
            bool shouldRun = pendingPanel.Visibility == Visibility.Visible && IsWindowShown();
            if (shouldRun && !pendingTimer.IsEnabled)
                pendingTimer.Start();
            else if (!shouldRun && pendingTimer.IsEnabled)
                pendingTimer.Stop();
        }

        void Refresh()
        {
            enabledSwitch.IsChecked = _settings.Enabled;
            enabledWord.Text = _settings.Enabled ? "вкл." : "выкл.";
            readSwitch.IsChecked = _settings.AllowReadAndDiagnostics;
            readWord.Text = _settings.AllowReadAndDiagnostics ? "вкл." : "выкл.";
            netSwitch.IsChecked = _settings.AllowNetworkTestsAndAba;
            netWord.Text = _settings.AllowNetworkTestsAndAba ? "вкл." : "выкл.";
            ctrlSwitch.IsChecked = _settings.AllowControlAndEdits;
            ctrlWord.Text = _settings.AllowControlAndEdits ? "вкл." : "выкл.";
            dangerBadge.Visibility = _settings.AllowControlAndEdits ? Visibility.Visible : Visibility.Collapsed;
            guardSwitch.IsChecked = _settings.AutoRollbackGuard;
            guardWord.Text = _settings.AutoRollbackGuard ? "вкл." : "выкл.";
            timeoutCombo.IsEnabled = _settings.AutoRollbackGuard;
            traceSwitch.IsChecked = _settings.RecordTraces;
            traceWord.Text = _settings.RecordTraces ? "вкл." : "выкл.";
            partnerCard.Visibility = _settings.HidePartnerCard ? Visibility.Collapsed : Visibility.Visible;

            if (!portBox.IsKeyboardFocusWithin)
                portBox.Text = _settings.Port.ToString();

            UpdateSnippetDisplay();

            var (traceFiles, traceBytes) = _traces?.GetStats() ?? (0, 0);
            traceStatsText.Text = traceFiles == 0
                ? (_settings.RecordTraces ? "Файлов трасс пока нет." : "Запись трасс выключена.")
                : $"Файлов трасс: {traceFiles} ({FormatSize(traceBytes)}).";
            clearTracesBtn.IsEnabled = traceFiles > 0;

            bool running = _server?.IsRunning == true;
            if (running)
                ModUi.SetBadge(statusBadge, "Работает", ModBadgeTone.Accent);
            else if (_settings.Enabled)
                ModUi.SetBadge(statusBadge, "Ошибка запуска", ModBadgeTone.Danger);
            else
                ModUi.SetBadge(statusBadge, "Выключен", ModBadgeTone.Neutral);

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
                // Пока открыта плашка подтверждения с главной кнопкой, понижаем «Скопировать» до Ghost,
                // чтобы на экране всегда оставалась одна Primary-кнопка.
                copyConfigBtn.SetResourceReference(FrameworkElement.StyleProperty, "Ghost");
            }
            else
            {
                pendingPanel.Visibility = Visibility.Collapsed;
                copyConfigBtn.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            }

            SyncPendingTimer();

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
                : $"Последние вызовы · всего {totalCalls}, ошибок {errorCalls}";
            clearLogBtn.IsEnabled = totalCalls > 0;

            logText.Text = snap.Count == 0
                ? "Вызовов пока не было."
                : string.Join("\n", snap.Take(25).Select(c =>
                    $"{c.Timestamp:HH:mm:ss}  {(c.Ok ? "OK " : "ERR")}  {c.ToolName ?? c.Method,-26}  {c.DurationMs,4} мс  {c.Summary}"));
        }

        pendingTimer.Tick += (_, _) =>
        {
            if (IsWindowShown())
                Refresh();
            else
                pendingTimer.Stop();
        };

        void OnWindowVisibilityChanged(object? sender, DependencyPropertyChangedEventArgs e) => SyncPendingTimer();
        void OnWindowStateChanged(object? sender, EventArgs e) => SyncPendingTimer();

        void OnRefresh() => root.Dispatcher.BeginInvoke(() =>
        {
            if (root.IsLoaded)
                Refresh();
        });

        root.Loaded += (_, _) =>
        {
            UiRefreshRequested -= OnRefresh;
            UiRefreshRequested += OnRefresh;

            var nextWindow = Window.GetWindow(root);
            if (!ReferenceEquals(hostWindow, nextWindow))
            {
                if (hostWindow is not null)
                {
                    hostWindow.IsVisibleChanged -= OnWindowVisibilityChanged;
                    hostWindow.StateChanged -= OnWindowStateChanged;
                }
                hostWindow = nextWindow;
                if (hostWindow is not null)
                {
                    hostWindow.IsVisibleChanged += OnWindowVisibilityChanged;
                    hostWindow.StateChanged += OnWindowStateChanged;
                }
            }

            Refresh();
        };
        root.Unloaded += (_, _) =>
        {
            UiRefreshRequested -= OnRefresh;
            if (hostWindow is not null)
            {
                hostWindow.IsVisibleChanged -= OnWindowVisibilityChanged;
                hostWindow.StateChanged -= OnWindowStateChanged;
                hostWindow = null;
            }
            pendingTimer.Stop();
        };

        Refresh();
        return ModUi.PageScroll(root);
    }

    private string DisplayToken(bool masked) =>
        masked ? "••••••••••••••••" : _settings.AuthToken;

    private string BuildHttpClientConfigJson(bool masked = false)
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
                        ["Authorization"] = $"Bearer {DisplayToken(masked)}",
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

    private string BuildClaudeCodeCliCommand(bool masked = false)
    {
        var url = _server?.EndpointUrl ?? $"http://127.0.0.1:{_settings.Port}/mcp";
        return $"claude mcp add --transport http netzapret \"{url}\" --header \"Authorization: Bearer {DisplayToken(masked)}\"";
    }

    // Изолированный вызов NoInlining сохраняет совместимость со старыми версиями NetZapret без ModUi.Confirm.
    private static bool ConfirmDestructive(string title, string message, string confirmLabel)
    {
        try
        {
            return ConfirmDestructiveCore(title, message, confirmLabel);
        }
        catch (MissingMethodException)
        {
            return MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
        }
        catch (TypeLoadException)
        {
            return MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ConfirmDestructiveCore(string title, string message, string confirmLabel) =>
        ModUi.Confirm(title, message, confirmLabel, "Отмена", destructive: true);

    private string BuildCodexCliCommand()
    {
        var bridgePath = Path.Combine(_context?.Mod.Directory ?? ".", "NetZapret.McpBridge.exe");
        var settingsPath = McpSettings.SettingsPath(_context?.Mod.DataDirectory ?? ".");
        return $"codex mcp add netzapret -- \"{bridgePath}\" --settings \"{settingsPath}\"";
    }

    private void OpenPartnerUrl()
    {
        if (!Uri.TryCreate(PartnerUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _context?.Log("не удалось открыть ссылку партнёра: " + ex.GetBaseException().Message);
            }
        });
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

    private static bool CopyText(string text)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (Exception)
            {
                Thread.Sleep(25);
            }
        }

        return false;
    }
}
